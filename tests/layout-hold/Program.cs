using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Tsuzuki.Local;

internal static class Program
{
    [STAThread] static void Main(string[] args)
    {
        SetProcessDpiAwarenessContext(new nint(-4));
        ThaiFontChecks.Run();
        if (args.Contains("--check-fonts")) return;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) => {
            try
            {
                if (args.Contains("--style-scroll-only")) StyleScrollChecks.Run();
                else if (args.Contains("--failed-pass-only")) { await CheckFailedPass(); await CheckLostReader(); }
                else if (args.Contains("--accent-mapping-only")) await AccentMappingChecks.Run();
                else if (args.Contains("--preparation-targets-only")) await CheckPreparationTargets();
                else if (args.Contains("--repeated-preparation-only")) await CheckRepeatedPassagePreparation();
                else if (args.Contains("--atomic-publication-only")) await CheckAtomicPublication();
                else if (args.Contains("--frame-validation-only")) await CheckFrameValidation();
                else if (args.Contains("--deferred-inpaint-only")) await CheckDeferredInpainting();
                else if (args.Contains("--incomplete-passage-only")) await CheckIncompleteFinalPassages();
                else if (args.Contains("--restored-progress-only")) await CheckRestoredProgress();
                else if (args.Contains("--progress-evidence-only")) await CheckProgressEvidence();
                else if (args.Contains("--reading-scope-only")) await CheckReadingScope();
                else if (args.Contains("--model-warmup-only")) await ModelWarmupChecks.Run();
                else if (args.Contains("--show-window")) await ModelWarmupChecks.Show();
                else if (args.Contains("--delayed-navigation-only")) await CheckDelayedNavigation();
                else if (args.Contains("--pending-navigation-only")) await CheckPendingNavigation();
                else if (args.Contains("--progress-queue-only")) await ProgressQueueChecks.Run();
                else if (args.Contains("--final-layout-rollback-only")) await CheckFinalLayoutRollback();
                else if (args.Contains("--cleared-layout-rollback-only")) await CheckClearedLayoutRollback();
                else if (args.Contains("--page-view-only")) await PageViewChecks.Run();
                else await Check();
            }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            finally { app.Shutdown(); }
        };
        app.Run();
    }
    // What a pass that fails costs the session (docs/plans/pipeline/run-structure.md, section 4.11).
    static async Task CheckFailedPass()
    {
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        using var cancellation = new CancellationTokenSource();
        using var navigation = new NavigationInputObserver();
        // Only a page without earlier captions is drawn before it is finished, so the pass that fails is the first.
        ScreenCapture.Marker = 2;
        int requests = LocalTranslator.RequestBatches.Count;
        LocalTranslator.Failure = new InvalidOperationException("The pass broke.");
        LocalTranslator.FailureGate = new();
        var start = LocalTranslator.WarmupGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new LocalTranslator();
        var reader = new SpatialOcr();
        var run = new LiveTranslationSession(translator, overlay, statuses.Add, reader, navigation)
            .RunAsync(() => new Rectangle(80, 60, 600, 300), "ja", "th",
                SubtitleStyle.Overwrite, 6, cancellation.Token, hideOriginals: true);
        try
        {
            // A fault of the pass itself: the page is read again, twice, and then left alone until it changes. What it shows stays.
            string Shown() => string.Join(" | ", ((Canvas)overlay.Content).Children.OfType<Border>()
                .Select(border => string.Join(' ', ((border.Child as TextBlock)?.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));
            // The page waits for the translator's start. That one is lost, a later one is not.
            await Until(() => statuses.Any(status => status.StartsWith("Translating complete source passages", StringComparison.Ordinal)), run);
            LocalTranslator.WarmupGate = null;
            translator.Lost!(true);
            start.SetException(new WorkerException("stopped", "The worker stopped."));
            await Until(() => Shown().Contains("Earlier completed"), run);
            LocalTranslator.FailureGate.SetResult();
            await Until(() => statuses.Any(status => status.Contains("could not be processed")), run);
            await Task.Delay(1400);
            Require(!run.IsCompleted && LocalTranslator.RequestBatches.Count == requests + 3 && Shown().Contains("Earlier completed"),
                $"A failed pass must be tried three times and keep its captions; it was asked {LocalTranslator.RequestBatches.Count - requests} times, and shows: {Shown()}.");

            // A worker's fault has been tried again before the session hears of it.
            requests = LocalTranslator.RequestBatches.Count; statuses.Clear();
            LocalTranslator.Failure = new WorkerException("failed", "The worker broke.");
            ScreenCapture.Marker = 3;
            await Until(() => statuses.Any(status => status.Contains("could not be processed")), run);
            await Task.Delay(1400);
            Require(!run.IsCompleted && LocalTranslator.RequestBatches.Count == requests + 1, "A page whose worker failed was read again unchanged.");

            // Input lifts the block, and so does another page.
            LocalTranslator.Failure = null;
            navigation.SignalForTest();
            navigation.ReleaseForTest();
            await Until(() => ((Canvas)overlay.Content).Children.OfType<Border>()
                .Any(border => border.Child is TextBlock text && text.Text.Contains("Recovered caption")), run);
            Require(!run.IsCompleted, "A failed pass ended the session.");

            // What a worker does the slow way is said with the page, and new processes try for the better way right after it. The next try has to wait.
            (translator.Slow, reader.Slow) = (["translation"], ["detection"]);
            ScreenCapture.Marker = 1;
            await Until(() => statuses.Any(status => status.Contains("translated blocks") && status.Contains("limited after an error: detection, translation")), run);
            Require(translator is { Restarts: 1, Starts: 3 } && reader.Restarts == 1, "Nobody tried for the better way after the page.");
            ScreenCapture.Marker = 3;
            await Until(() => statuses.Count(status => status.Contains("limited after")) >= 2, run);
            Require(translator is { Restarts: 1, Starts: 3 } && reader.Restarts == 1, "The better way was tried again within ten minutes.");
            (translator.Slow, reader.Slow) = ([], []);
            translator.Lost!(false);
            translator.Lost!(true);
            reader.Lost!(true);
            await Until(() => statuses.Count(status => status.Contains("being started again")) == 2 && statuses.Count(status => status.Contains("is running again")) == 2, run);
            Require(translator.Starts == 4, "A lost worker was not warmed, or one that is given up was.");
            statuses.Clear();
            ScreenCapture.Marker = 1;
            await Until(() => statuses.Any(status => status.Contains("translated blocks")), run);
            Require(!statuses.Any(status => status.Contains("limited")), "The status still speaks of an error that is over.");

            LocalTranslator.Failure = new WorkerException("lost", "The worker is gone.");
            ScreenCapture.Marker = 2;
            try { await run.WaitAsync(TimeSpan.FromSeconds(20)); throw new Exception("The session went on without a worker."); }
            catch (WorkerException error) { Require(error.Code == "lost" && ((Canvas)overlay.Content).Children.Count == 0, "A session without a worker left its captions."); }
            Console.WriteLine("PASS failed pass: tried again twice, then left until the page changes; a worker's own failure is not tried again; only a lost worker ends the session.");
        }
        finally
        {
            (LocalTranslator.Failure, LocalTranslator.WarmupGate) = (null, null);
            cancellation.Cancel();
            try { await run; } catch (Exception error) when (error is OperationCanceledException or WorkerException { Code: "lost" }) { }
            overlay.Close();
        }
    }
    // A reader that is given up while no page waits for it: only the last request to load hears of it.
    static async Task CheckLostReader()
    {
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        var reader = new SpatialOcr();
        ScreenCapture.Marker = 3;
        var run = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add, reader)
            .RunAsync(() => new Rectangle(80, 60, 600, 300), "ja-comic", "th", SubtitleStyle.Overwrite, 6, default, hideOriginals: true);
        try
        {
            await Until(() => statuses.Any(status => status.Contains("translated blocks")), run);
            var start = SpatialOcr.WarmupGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            reader.Lost!(true);
            start.SetException(new WorkerException("lost", "The reader is gone."));
            await run.WaitAsync(TimeSpan.FromSeconds(20));
            throw new Exception("The session went on without a reader.");
        }
        catch (WorkerException error) { Require(error.Code == "lost" && ((Canvas)overlay.Content).Children.Count == 0, "A session without a reader left its captions."); }
        finally { SpatialOcr.WarmupGate = null; overlay.Close(); }
        Console.WriteLine("PASS lost reader: the session ends when the reader is given up, also between two pages.");
    }

    static async Task Check()
    {
        await CheckFailedPass();
        await CheckLostReader();
        await ModelWarmupChecks.Run();
        StyleScrollChecks.Run();
        await AccentMappingChecks.Run();
        await CheckPreparationTargets();
        await CheckRepeatedPassagePreparation();
        await PageViewChecks.Run();
        await CheckFrameValidation();
        await CheckDeferredInpainting();
        await ProgressQueueChecks.Run();
        using (var still = new Bitmap(100, 100))
        using (var jitter = (Bitmap)still.Clone())
        using (var changed = (Bitmap)still.Clone())
        {
            using var jitterInk = Graphics.FromImage(jitter);
            jitterInk.FillRectangle(Brushes.White, 0, 0, 10, 10);
            using var changedInk = Graphics.FromImage(changed);
            changedInk.FillRectangle(Brushes.White, 0, 0, 12, 12);
            byte[] stillHash = LiveTranslationSession.Fingerprint(still);
            byte[] changedHash = LiveTranslationSession.Fingerprint(changed);
            Require(!LiveTranslationSession.MeaningfullyDifferent(still, jitter)
                && LiveTranslationSession.MeaningfullyDifferent(still, changed)
                && stillHash.AsSpan().SequenceEqual(LegacyFingerprint(still))
                && changedHash.AsSpan().SequenceEqual(LegacyFingerprint(changed))
                && !stillHash.AsSpan().SequenceEqual(changedHash)
                && NegativeStrideFingerprintMatches(),
                "Row hashing must preserve positive-stride digests, changed pixels, and logical negative-stride rows.");
            // 100 and 144 changed pixels of 10,000: under a tenth, so a still page restores; a turned page does not.
            using var turned = (Bitmap)still.Clone();
            using (var page = Graphics.FromImage(turned)) page.FillRectangle(Brushes.White, 0, 0, 40, 40);
            Require(LiveTranslationSession.PageReplaced(still, turned, 0) && !LiveTranslationSession.PageReplaced(still, turned, 24)
                && !LiveTranslationSession.PageReplaced(still, changed, 0),
                "A turned page under unmoved held text must rescan; a scroll or a small change must still restore.");
        }
        using (var regionBitmap = new Bitmap(1200, 800, PixelFormat.Format32bppArgb))
        {
            using (var drawing = Graphics.FromImage(regionBitmap))
            {
                drawing.Clear(Color.White);
                for (int y = 0; y < regionBitmap.Height; y += 17)
                    drawing.DrawLine(Pens.Black, 0, y, regionBitmap.Width, (y * 11) % regionBitmap.Height);
            }
            var regions = new[] {
                new TextRegion("", new Rectangle(20, 30, 1000, 600), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed),
                new TextRegion("", new Rectangle(-40, 650, 300, 200), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed),
                new TextRegion("", new Rectangle(1300, 900, 20, 20), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)
            };
            byte[][] expected = regions.Select(region => LegacyRegionFingerprint(regionBitmap, region.Bounds)).ToArray();
            _ = RegionFingerprints(regionBitmap, regions);
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            byte[][] actual = RegionFingerprints(regionBitmap, regions);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            Require(actual.Length == expected.Length
                && expected.Zip(actual).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second))
                && allocated < 100_000,
                $"Region hashing must preserve clipped digests without per-region pixel arrays; allocated {allocated:N0} bytes.");
            Console.WriteLine("PASS: region hashing preserves clipped digests without per-region pixel arrays.");
        }
        const string thaiSample = "ภาษาไทย";
        string[] thaiWords = SubtitleOverlay.ThaiWords(thaiSample);
        var warmupOverlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false, Topmost = false };
        try
        {
            nint foreground = GetForegroundWindow();
            Task layoutWarmup = warmupOverlay.PrepareThaiLayoutAsync();
            Require(!warmupOverlay.IsVisible && !warmupOverlay.IsActive
                && ((Canvas)warmupOverlay.Content).Children.Count == 0,
                "Thai layout warmup must keep its empty overlay hidden and inactive.");
            await layoutWarmup;
            Require(!warmupOverlay.IsVisible && !warmupOverlay.IsActive
                && ((Canvas)warmupOverlay.Content).Children.Count == 0
                && GetForegroundWindow() == foreground
                && SubtitleOverlay.ThaiWords(thaiSample).SequenceEqual(thaiWords),
                "Thai layout warmup must preserve focus, visibility, content, and word segmentation.");
            warmupOverlay.Render(new Rectangle(80, 60, 600, 300),
                new[] { new TextRegion("日本語", new Rectangle(120, 100, 100, 48), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                new[] { thaiSample }, SubtitleStyle.Overwrite, japaneseToThai: true);
            Require(((Canvas)warmupOverlay.Content).Children.OfType<Border>()
                    .Any(border => border.Child is TextBlock text
                        && text.Text.Replace("\r", "", StringComparison.Ordinal)
                            .Replace("\n", "", StringComparison.Ordinal) == thaiSample),
                "Thai layout warmup must not change the rendered caption text.");
            Console.WriteLine("PASS: Thai layout warmup stays hidden, preserves focus, and leaves caption output unchanged.");
        }
        finally
        {
            warmupOverlay.Clear();
            warmupOverlay.Close();
        }
        var captureOverlay = new SubtitleOverlay();
        var captureStatuses = new List<string>();
        using var captureCancellation = new CancellationTokenSource();
        var captureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captureStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ScreenCapture.CaptureGate = captureGate;
        ScreenCapture.CaptureStarted = captureStarted;
        ScreenCapture.CapturedOffDispatcher = false;
        int captureSessionsCreatedBefore = ScreenCapture.SessionCreated;
        int captureSessionsDisposedBefore = ScreenCapture.SessionDisposed;
        bool boundsOffDispatcher = false;
        ScreenCapture.Marker = 1;
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            captureGate.TrySetResult();
        });
        var captureRun = new LiveTranslationSession(new LocalTranslator(), captureOverlay, captureStatuses.Add)
            .RunAsync(() =>
            {
                boundsOffDispatcher |= !captureOverlay.Dispatcher.CheckAccess();
                return new Rectangle(80, 60, 600, 300);
            }, "ja", "th", SubtitleStyle.Overwrite, 6, captureCancellation.Token, hideOriginals: true);
        bool yieldedBeforeCaptureFinished = !captureGate.Task.IsCompleted;
        try
        {
            await captureStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            bool dispatcherResponded = false;
            await captureOverlay.Dispatcher.InvokeAsync(() => dispatcherResponded = true, DispatcherPriority.ApplicationIdle);
            captureCancellation.Cancel();
            captureGate.TrySetResult();
            try { await captureRun; } catch (OperationCanceledException) { }
            Require(yieldedBeforeCaptureFinished && dispatcherResponded && ScreenCapture.CapturedOffDispatcher
                && !boundsOffDispatcher && !captureOverlay.IsVisible
                && ScreenCapture.SessionCreated == captureSessionsCreatedBefore + 1
                && ScreenCapture.SessionDisposed == captureSessionsDisposedBefore + 1
                && !captureStatuses.Any(status => status.Contains("translated blocks", StringComparison.Ordinal)),
                "Capture must use one disposed session, yield the UI, and prevent late captions after cancellation.");
            Console.WriteLine("PASS: one capture session yields the UI, stops without late captions, and is disposed.");
        }
        finally
        {
            captureCancellation.Cancel();
            captureGate.TrySetResult();
            try { await captureRun; } catch (OperationCanceledException) { }
            captureOverlay.Close();
            ScreenCapture.CaptureGate = null;
            ScreenCapture.CaptureStarted = null;
        }
        var ownershipOverlay = new SubtitleOverlay();
        using var ownershipCancellation = new CancellationTokenSource();
        var firstOwnedCapture = new TaskCompletionSource<Bitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextOwnershipCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ownershipCaptureCount = 0;
        ScreenCapture.Marker = 1;
        ScreenCapture.CaptureObserver = bitmap =>
        {
            int count = Interlocked.Increment(ref ownershipCaptureCount);
            if (count == 1) firstOwnedCapture.TrySetResult(bitmap);
            else if (count == 2) nextOwnershipCapture.TrySetResult();
        };
        SpatialOcr.DisposeAsyncCalls = SpatialOcr.DisposeCalls = 0;
        using var seededPage = new Bitmap(40, 30, PixelFormat.Format32bppArgb);
        using (var paint = Graphics.FromImage(seededPage)) paint.Clear(Color.FromArgb(255, 90, 60, 30));
        using var seededArt = new Bitmap(14, 12, PixelFormat.Format32bppArgb);
        using var seededPng = new System.IO.MemoryStream();
        seededArt.Save(seededPng, ImageFormat.Png);
        using var seededPatch = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
            new { x = 8, y = 6, png = Convert.ToBase64String(seededPng.ToArray()) }));
        byte[] seededPixels = Enumerable.Repeat(new byte[] { 30, 60, 90, 255 }, 40 * 30).SelectMany(pixel => pixel).ToArray();
        var seededLettering = new Rectangle(9, 7, 12, 10);
        var seeded = InpaintedArt.Accept(seededPage, seededLettering, seededPatch.RootElement) as PatchState.Delivered;
        Require(seeded is not null && InpaintedArt.Find(seeded.ArtKey, seededPixels, 40, 30, seededLettering) is not null,
            "An earlier Best quality session's inpainted art must be findable before the next session starts.");
        var ownershipRun = new LiveTranslationSession(new LocalTranslator(), ownershipOverlay, _ => { })
            .RunAsync(() => new Rectangle(80, 60, 600, 300), "ja", "th",
                SubtitleStyle.Overwrite, 6, ownershipCancellation.Token, hideOriginals: true);
        Bitmap ownedCapture = await firstOwnedCapture.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Require(InpaintedArt.Find(seeded!.ArtKey, seededPixels, 40, 30, seededLettering) is null,
            "A Fast session on the same pixels must not reuse inpainted art from an earlier session.");
        try
        {
            await nextOwnershipCapture.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await ownershipOverlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(BitmapReadable(ownedCapture),
                "The unchanged captured frame must remain owned as the next comparison frame.");
            ownershipCancellation.Cancel();
            try { await ownershipRun; } catch (OperationCanceledException) { }
            Require(!BitmapReadable(ownedCapture),
                "Stopping the session must dispose the captured comparison frame it owns.");
            ownershipCancellation.Cancel();
            try { await ownershipRun; } catch (OperationCanceledException) { }
            Require(SpatialOcr.DisposeAsyncCalls == 1 && SpatialOcr.DisposeCalls == 0,
                $"Stop must shut the OCR worker down once through DisposeAsync, never the emergency Dispose ({SpatialOcr.DisposeAsyncCalls}/{SpatialOcr.DisposeCalls}).");
            Console.WriteLine("PASS: captured comparison-frame ownership transfers once and is disposed on Stop; the OCR worker shuts down once, acknowledged.");
        }
        finally
        {
            ScreenCapture.CaptureObserver = null;
            ownershipCancellation.Cancel();
            try { await ownershipRun; } catch (OperationCanceledException) { }
            ownershipOverlay.Close();
        }
        var motionOverlay = new SubtitleOverlay();
        using var motionCancellation = new CancellationTokenSource();
        int motionCapture = 0;
        bool moving = true;
        ScreenCapture.Marker = 3;
        ScreenCapture.MarkerProvider = () => Volatile.Read(ref moving)
            ? Interlocked.Increment(ref motionCapture) % 2 == 0 ? 1 : 3
            : 3;
        SpatialOcr.RecognizeCalls = 0;
        var motionRun = new LiveTranslationSession(new LocalTranslator(), motionOverlay, _ => { })
            .RunAsync(() => new Rectangle(80, 60, 600, 300), "ja", "th",
                SubtitleStyle.Overwrite, 6, motionCancellation.Token, hideOriginals: true);
        try
        {
            await Task.Delay(800);
            Require(SpatialOcr.RecognizeCalls == 0 && !motionOverlay.IsVisible,
                "Continuously changing text frames must not start OCR before the view becomes quiet.");
            Volatile.Write(ref moving, false);
            ScreenCapture.MarkerProvider = null;
            await Until(() => Volatile.Read(ref SpatialOcr.RecognizeCalls) > 0, motionRun);
            Console.WriteLine("PASS: continuous text motion defers OCR until the captured view becomes quiet.");
        }
        finally
        {
            Volatile.Write(ref moving, false);
            ScreenCapture.MarkerProvider = null;
            motionCancellation.Cancel();
            try { await motionRun; } catch (OperationCanceledException) { }
            motionOverlay.Close();
        }
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        var bounds = new Rectangle(80, 60, 600, 300);
        using var cancellation = new CancellationTokenSource();
        var session = new LiveTranslationSession(new LocalTranslator(), overlay, message => { statuses.Add(message); Console.WriteLine(message); });
        ScreenCapture.Marker = 1;
        var running = session.RunAsync(() => bounds, "ja", "th", SubtitleStyle.Overwrite, 6,
            cancellation.Token, hideOriginals: true);
        try
        {
            Require(!overlay.IsVisible, "The manga page must remain visible while its text is being recognized.");
            await Until(() => statuses.Any(s => s.Contains("translated blocks")), running);
            await overlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var originalVisuals = ((Canvas)overlay.Content).Children.Cast<object>().ToArray();
            Require(originalVisuals.Length == 2 && overlay.IsVisible
                && originalVisuals.Count(visual => visual is Border) == 2
                && originalVisuals.All(visual => visual is not System.Windows.Controls.Image),
                "Manga overwrite must draw captions over the live page, without a captured page image.");
            ScreenCapture.Marker = 6;
            await Until(() => statuses.Any(s => s.StartsWith("No text detected")), running);
            Require(!overlay.IsVisible,
                "A no-text page must remain visible without stale translated artwork.");
            ScreenCapture.Marker = 2;
            await Until(() => statuses.Any(s => s.Contains("1 unplaced")), running);
            await overlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(!running.IsCompleted, "A layout failure must leave the live session running.");
            var failedVisuals = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            Require(!overlay.IsVisible && failedVisuals.Length == 0,
                "A failed layout must leave the live manga visible without stale captions.");
            Require(overlay.Outcomes.Single().Placement == "layout-failed",
                "An over-budget caption must be reported as its own passage layout failure.");
            int completed = statuses.Count(s => s.Contains("translated blocks"));
            ScreenCapture.Marker = 3;
            await Until(() => statuses.Count(s => s.Contains("translated blocks")) > completed, running);
            Require(((Canvas)overlay.Content).Children.OfType<Border>().Any(b => b.Child is TextBlock t && CaptionText(t) == "Recovered caption"),
                "The next changed readable frame must replace the held page; actual captions: "
                + string.Join(" | ", ((Canvas)overlay.Content).Children.OfType<Border>()
                    .Select(b => b.Child is TextBlock t ? System.Text.Json.JsonSerializer.Serialize(t.Text) : b.Child?.GetType().Name)));
            ScreenCapture.Marker = 4;
            await Until(() => statuses.Any(s => s.Contains("1 could not be translated")), running);
            Require(!running.IsCompleted && !overlay.IsVisible, "A passage without a translation must cost its caption, not the session.");
            Console.WriteLine("PASS: live manga stays visible through OCR and layout failure; the next frame recovers, a passage without a translation costs only its caption.");
        }
        finally
        {
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            overlay.Close();
        }

        var fallbackOverlay = new SubtitleOverlay();
        var fallbackStatuses = new List<string>();
        using var fallbackCancellation = new CancellationTokenSource();
        ScreenCapture.Marker = 5;
        var fallbackSession = new LiveTranslationSession(new LocalTranslator(), fallbackOverlay, fallbackStatuses.Add);
        var fallbackRun = fallbackSession.RunAsync(() => bounds, "ja", "th", SubtitleStyle.Overwrite, 6,
            fallbackCancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => fallbackStatuses.Any(s => s.Contains("1 unplaced", StringComparison.Ordinal)), fallbackRun);
            Require(!fallbackOverlay.IsVisible && ((Canvas)fallbackOverlay.Content).Children.Count == 0,
                "A textured page without a qualified 12-DIP fit must leave source visible.");
            Require(fallbackOverlay.Outcomes.Single().Placement == "layout-failed"
                && fallbackOverlay.Outcomes.Single().CoverReason == "readable-placement",
                "The unfit textured caption must retain its readable-placement failure evidence.");
            Console.WriteLine("PASS: textured overwrite does not bypass the readable floor.");
        }
        finally
        {
            fallbackCancellation.Cancel();
            try { await fallbackRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            fallbackOverlay.Close();
        }

        var backgroundOverlay = new SubtitleOverlay();
        SpatialOcr.FreshOwnership = true;
        SpatialOcr.OwnershipMasksCreated = 0;
        var backgroundStatuses = new List<string>();
        using var backgroundCancellation = new CancellationTokenSource();
        ScreenCapture.Marker = 1;
        SpatialOcr.RecognizeCalls = 0;
        var backgroundRun = new LiveTranslationSession(new LocalTranslator(), backgroundOverlay, backgroundStatuses.Add)
            .RunAsync(() => bounds, "ja", "th", SubtitleStyle.Overwrite, 6,
                backgroundCancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => backgroundStatuses.Any(status => status.Contains("translated blocks")), backgroundRun);
            var stableVisuals = ((Canvas)backgroundOverlay.Content).Children.Cast<UIElement>().ToArray();
            int completedBeforeAnimation = backgroundStatuses.Count(status => status.Contains("translated blocks"));
            bool hiddenDuringBackgroundAnimation = false;
            backgroundOverlay.IsVisibleChanged += (_, _) => hiddenDuringBackgroundAnimation |= !backgroundOverlay.IsVisible;
            int callsBeforeAnimation = Volatile.Read(ref SpatialOcr.RecognizeCalls);
            int backgroundFrame = 0;
            ScreenCapture.BackgroundProvider = () => Interlocked.Increment(ref backgroundFrame) % 2 == 0 ? 30 : 220;
            await Until(() => Volatile.Read(ref SpatialOcr.RecognizeCalls) > callsBeforeAnimation
                && backgroundStatuses.Count(status => status.Contains("translated blocks")) > completedBeforeAnimation,
                backgroundRun);
            await backgroundOverlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var visualsAfterRescan = ((Canvas)backgroundOverlay.Content).Children.Cast<UIElement>().ToArray();
            Require(backgroundOverlay.IsVisible && !hiddenDuringBackgroundAnimation,
                "Animation outside known text must keep captions visible while periodic rescans remain possible.");
            Require(stableVisuals.Length == visualsAfterRescan.Length
                && stableVisuals.Zip(visualsAfterRescan).All(pair => ReferenceEquals(pair.First, pair.Second)),
                "A background-only rescan must not repaint an unchanged caption layer.");
            Require(SpatialOcr.OwnershipMasksCreated >= 2,
                "The unchanged-caption check must compare independently delivered ownership planes across OCR cycles.");
            completedBeforeAnimation = backgroundStatuses.Count(status => status.Contains("translated blocks"));
            callsBeforeAnimation = Volatile.Read(ref SpatialOcr.RecognizeCalls);
            ScreenCapture.BackgroundBounds = new Rectangle(180, 110, 12, 12);
            await Until(() => Volatile.Read(ref SpatialOcr.RecognizeCalls) > callsBeforeAnimation, backgroundRun);
            completedBeforeAnimation = backgroundStatuses.Count(status => status.Contains("translated blocks"));
            await Until(() => backgroundStatuses.Count(status => status.Contains("translated blocks")) > completedBeforeAnimation,
                backgroundRun);
            await backgroundOverlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var visualsAfterCoveredPixelsChanged = ((Canvas)backgroundOverlay.Content).Children.Cast<UIElement>().ToArray();
            Require(visualsAfterRescan.Length != visualsAfterCoveredPixelsChanged.Length
                || visualsAfterRescan.Zip(visualsAfterCoveredPixelsChanged)
                    .Any(pair => !ReferenceEquals(pair.First, pair.Second)),
                "Changing pixels used by a source cover must refresh the caption layer.");
            Console.WriteLine("PASS: unrelated animation keeps captions stable while changed cover pixels repaint them.");
        }
        finally
        {
            ScreenCapture.BackgroundProvider = null;
            ScreenCapture.BackgroundBounds = new Rectangle(10, 10, 12, 12);
            backgroundCancellation.Cancel();
            SpatialOcr.FreshOwnership = false;
            try { await backgroundRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            backgroundOverlay.Close();
        }

        var bounceOverlay = new SubtitleOverlay();
        var bounceStatuses = new List<string>();
        using var bounceCancellation = new CancellationTokenSource();
        ScreenCapture.Marker = 8;
        ScreenCapture.ScrollOffset = 0;
        SpatialOcr.RecognizeCalls = 0;
        var bounceRun = new LiveTranslationSession(new LocalTranslator(), bounceOverlay, bounceStatuses.Add)
            .RunAsync(() => new Rectangle(80, 60, 640, 480), "ja", "th",
                SubtitleStyle.Overwrite, 6, bounceCancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => bounceStatuses.Any(status => status.Contains("2 translated blocks")), bounceRun);
            int callsBeforeMotion = Volatile.Read(ref SpatialOcr.RecognizeCalls);
            int[] offsets = { 120, 60, 0, 0, 60, 120, 120, 60 };
            int offsetIndex = -1;
            int corruptionCapture = 0;
            bool shownDuringMotion = false;
            ScreenCapture.CaptureDelayMs = 80;
            ScreenCapture.ScrollOffsetProvider = () => offsets[Interlocked.Increment(ref offsetIndex) % offsets.Length];
            ScreenCapture.ScrollCorruptionProvider = () => Interlocked.Increment(ref corruptionCapture) == 1;
            bounceOverlay.IsVisibleChanged += (_, _) => shownDuringMotion |= bounceOverlay.IsVisible;
            await Until(() => bounceStatuses.Any(status => status.StartsWith("Scrolling detected", StringComparison.Ordinal)), bounceRun);
            shownDuringMotion = false;
            await Task.Delay(1100);
            Require(!bounceOverlay.IsVisible && !shownDuringMotion
                && Volatile.Read(ref SpatialOcr.RecognizeCalls) == callsBeforeMotion,
                "One repeated sampled position during continuous motion must not restore captions or start OCR.");
            ScreenCapture.ScrollOffsetProvider = null;
            ScreenCapture.ScrollCorruptionProvider = null;
            ScreenCapture.CaptureDelayMs = 0;
            ScreenCapture.ScrollOffset = 120;
            int statusBeforeSettle = bounceStatuses.Count;
            await Until(() => bounceOverlay.IsVisible
                && bounceStatuses.Any(status => status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal)), bounceRun);
            int restored = bounceStatuses.FindIndex(statusBeforeSettle,
                status => status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal));
            int rescan = bounceStatuses.FindIndex(statusBeforeSettle,
                status => status.StartsWith("Recognizing text", StringComparison.Ordinal));
            Require(restored >= 0 && (rescan < 0 || restored < rescan),
                "The original trusted frame must restore before a post-scroll rescan starts.");
            Console.WriteLine("PASS: a failed intermediate motion proof keeps one hidden trusted frame, then restores it only after two quiet observations.");
        }
        finally
        {
            ScreenCapture.ScrollOffsetProvider = null;
            ScreenCapture.ScrollCorruptionProvider = null;
            ScreenCapture.CaptureDelayMs = 0;
            ScreenCapture.ScrollOffset = 0;
            bounceCancellation.Cancel();
            try { await bounceRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            bounceOverlay.Close();
        }

        var rejectedCandidateOverlay = new SubtitleOverlay();
        var rejectedCandidateStatuses = new List<string>();
        using var rejectedCandidateCancellation = new CancellationTokenSource();
        ScreenCapture.Marker = 8;
        ScreenCapture.ScrollOffset = 0;
        ScreenCapture.ScrollPaddingChanged = false;
        ScreenCapture.ScrollReplacementPage = false;
        SpatialOcr.RecognizeCalls = 0;
        var rejectedCandidateRun = new LiveTranslationSession(new LocalTranslator(), rejectedCandidateOverlay,
            rejectedCandidateStatuses.Add).RunAsync(() => new Rectangle(80, 60, 640, 480), "ja", "th",
                SubtitleStyle.Overwrite, 6, rejectedCandidateCancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => rejectedCandidateStatuses.Any(status => status.Contains("2 translated blocks")),
                rejectedCandidateRun);
            int initialCalls = Volatile.Read(ref SpatialOcr.RecognizeCalls);
            int corruptionCapture = 0;
            ScreenCapture.ScrollOffset = 60;
            ScreenCapture.ScrollCorruptionProvider = () => Interlocked.Increment(ref corruptionCapture) == 1;
            await Until(() => rejectedCandidateStatuses.Any(status => status.StartsWith("Scrolling detected",
                StringComparison.Ordinal)), rejectedCandidateRun);
            ScreenCapture.ScrollCorruptionProvider = null;
            ScreenCapture.ScrollOffset = 120;
            ScreenCapture.ScrollPaddingChanged = true;
            int paddingPhase = rejectedCandidateStatuses.Count;
            await Until(() => Volatile.Read(ref SpatialOcr.RecognizeCalls) > initialCalls, rejectedCandidateRun);
            Require(!rejectedCandidateStatuses.Skip(paddingPhase).Any(status =>
                    status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal)),
                "A changed pixel in the recognizer padding must reject the hidden caption candidate.");

            await Until(() => rejectedCandidateOverlay.IsVisible
                && rejectedCandidateStatuses.Skip(paddingPhase).Any(status => status.Contains("translated blocks")),
                rejectedCandidateRun);
            int callsBeforePage = Volatile.Read(ref SpatialOcr.RecognizeCalls);
            int pagePhase = rejectedCandidateStatuses.Count;
            ScreenCapture.ScrollReplacementPage = true;
            await Until(() => Volatile.Read(ref SpatialOcr.RecognizeCalls) > callsBeforePage, rejectedCandidateRun);
            Require(!rejectedCandidateStatuses.Skip(pagePhase).Any(status =>
                    status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal)),
                "An unrelated page must reject the hidden caption candidate and use fresh OCR.");
            Console.WriteLine("PASS: changed OCR padding and an unrelated page reject the hidden motion candidate.");
        }
        finally
        {
            ScreenCapture.ScrollCorruptionProvider = null;
            ScreenCapture.ScrollPaddingChanged = false;
            ScreenCapture.ScrollReplacementPage = false;
            ScreenCapture.ScrollOffset = 0;
            rejectedCandidateCancellation.Cancel();
            try { await rejectedCandidateRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            rejectedCandidateOverlay.Close();
        }

        foreach (bool rejectIntermediate in new[] { false, true })
        {
            string? progressiveTrace = rejectIntermediate
                ? Path.Combine(Path.GetTempPath(), "tsuzuki-progress-rollback-" + Guid.NewGuid().ToString("N")) : null;
            if (progressiveTrace is not null)
            {
                Directory.CreateDirectory(progressiveTrace);
                File.WriteAllText(Path.Combine(progressiveTrace, "trace-request"), "");
            }
            var progressiveOverlay = new SubtitleOverlay();
            using var progressiveCancellation = new CancellationTokenSource();
            var progressiveTranslator = new LocalTranslator();
            var progressiveStatuses = new List<string>();
            LocalTranslator.WarmupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LocalTranslator.ProgressiveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LocalTranslator.FirstProgressDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LocalTranslator.FailedProgressDelivered = rejectIntermediate
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            LocalTranslator.ResumeAfterFailedProgress = rejectIntermediate
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            LocalTranslator.RequestBatches.Clear();
            bool progressiveStatusOffDispatcher = false;
            ScreenCapture.Marker = 7;
            var progressiveRun = new LiveTranslationSession(progressiveTranslator, progressiveOverlay, status =>
            {
                progressiveStatuses.Add(status);
                progressiveStatusOffDispatcher |= !progressiveOverlay.Dispatcher.CheckAccess();
            }, null, null, progressiveTrace)
                .RunAsync(() => bounds, "ja", "th", SubtitleStyle.Overwrite, 6,
                    progressiveCancellation.Token, hideOriginals: true);
            try
            {
                await Until(() => progressiveStatuses.Any(status => status.StartsWith("Translating complete source passages", StringComparison.Ordinal)),
                    progressiveRun);
                Require(progressiveTranslator.Parallelism == 1 && LocalTranslator.RequestBatches.Count == 0,
                    "Translation must wait for warmup capability before choosing its first batch size.");
                LocalTranslator.WarmupGate.SetResult();
                await Until(() => LocalTranslator.FirstProgressDelivered.Task.IsCompleted && progressiveOverlay.IsVisible,
                    progressiveRun);
                await progressiveOverlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var partial = ((Canvas)progressiveOverlay.Content).Children;
                var firstProgressiveCaption = partial.OfType<Border>().Single(border => border.Child is TextBlock);
                double firstProgressiveLeft = Canvas.GetLeft(firstProgressiveCaption);
                double firstProgressiveTop = Canvas.GetTop(firstProgressiveCaption);
                double firstProgressiveFont = ((TextBlock)firstProgressiveCaption.Child).FontSize;
                Require(partial.OfType<System.Windows.Controls.Image>().Count() == 0
                    && partial.OfType<Border>().Count(border => border.Child is null) == 1
                    && partial.OfType<Border>().Count(border => border.Child is TextBlock) == 1
                    && progressiveTranslator.Parallelism == 4
                    && LocalTranslator.RequestBatches.FirstOrDefault()?.SequenceEqual(
                        new[] { "7-0", "7-1", "7-2", "7-3" }) == true
                    && !progressiveStatusOffDispatcher,
                    "Warmup capability must select a four-region first batch before its first caption appears.");
                LocalTranslator.ProgressiveGate.SetResult();
                if (rejectIntermediate)
                {
                    await Until(() => LocalTranslator.FailedProgressDelivered!.Task.IsCompleted
                        && progressiveStatuses.Any(status => status.StartsWith("Translated 2 of 5", StringComparison.Ordinal)),
                        progressiveRun);
                    var progressReasons = Directory.GetFiles(progressiveTrace!, "flicker-trace-*.jsonl")
                        .SelectMany(File.ReadAllLines).Select(line => JsonSerializer.Deserialize<JsonElement>(line)
                            .GetProperty("reason").GetString()).ToArray();
                    Require(progressReasons.Contains("rollback-progressive-layout-failed"),
                        "The rejected-progress fixture must exercise a render rollback before checking retained captions; saw "
                        + string.Join(", ", progressReasons));
                    Require(progressiveOverlay.IsVisible
                        && ((Canvas)progressiveOverlay.Content).Children.OfType<Border>()
                            .SingleOrDefault(border => border.Child is TextBlock) == firstProgressiveCaption
                        && Canvas.GetLeft(firstProgressiveCaption) == firstProgressiveLeft
                        && Canvas.GetTop(firstProgressiveCaption) == firstProgressiveTop,
                        "A rejected later progressive render must retain the last accepted visible caption, not restore the initial empty layer.");
                    LocalTranslator.ResumeAfterFailedProgress!.SetResult();
                }
                await Until(() => ((Canvas)progressiveOverlay.Content).Children.OfType<Border>()
                    .Count(border => border.Child is TextBlock) == 5, progressiveRun);
                var completedFirstCaption = ((Canvas)progressiveOverlay.Content).Children.OfType<Border>()
                    .Single(border => border.Tag is 0 && border.Child is TextBlock);
                Require((rejectIntermediate || ReferenceEquals(firstProgressiveCaption, completedFirstCaption))
                    && Canvas.GetLeft(completedFirstCaption) == firstProgressiveLeft
                    && Canvas.GetTop(completedFirstCaption) == firstProgressiveTop
                    && ((TextBlock)completedFirstCaption.Child).FontSize == firstProgressiveFont,
                    "Later progressive results must not reflow or replace an earlier matching caption.");
                Console.WriteLine(rejectIntermediate
                    ? "PASS: an accepted progressive caption survives a later rejected render and keeps its geometry through recovery."
                    : "PASS: the first manga caption appears over the live page before the next region finishes.");
            }
            finally
            {
                LocalTranslator.WarmupGate?.TrySetResult();
                LocalTranslator.ProgressiveGate.TrySetResult();
                LocalTranslator.ResumeAfterFailedProgress?.TrySetResult();
                progressiveCancellation.Cancel();
                try { await progressiveRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
                progressiveOverlay.Close();
                LocalTranslator.WarmupGate = null;
                LocalTranslator.ProgressiveGate = null;
                LocalTranslator.FirstProgressDelivered = null;
                LocalTranslator.FailedProgressDelivered = null;
                LocalTranslator.ResumeAfterFailedProgress = null;
                LocalTranslator.RequestBatches.Clear();
                if (progressiveTrace is not null)
                {
                    foreach (string file in Directory.GetFiles(progressiveTrace)) File.Delete(file);
                    Directory.Delete(progressiveTrace);
                }
            }
        }

        var navigationOverlay = new SubtitleOverlay();
        var navigationStatuses = new List<string>();
        using var navigationCancellation = new CancellationTokenSource();
        using var navigation = new NavigationInputObserver();
        var navigationProgressGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var navigationFirstProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool visibleWhileNavigating = false;
        Bitmap? discardedCapture = null;
        LocalTranslator.ProgressiveGate = navigationProgressGate;
        LocalTranslator.FirstProgressDelivered = navigationFirstProgress;
        ScreenCapture.Marker = 7;
        ScreenCapture.CaptureCalls = 0;
        var navigationRun = new LiveTranslationSession(new LocalTranslator(), navigationOverlay,
            navigationStatuses.Add, null, navigation).RunAsync(() => bounds, "ja", "th",
                SubtitleStyle.Overwrite, 6, navigationCancellation.Token, hideOriginals: true);
        navigationOverlay.IsVisibleChanged += (_, _) =>
        {
            if (navigation.IsActive && navigationOverlay.IsVisible) visibleWhileNavigating = true;
        };
        try
        {
            await Until(() => navigationFirstProgress.Task.IsCompleted && navigationOverlay.IsVisible, navigationRun);
            await navigationOverlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(navigationOverlay.IsVisible,
                "The navigation gate fixture must begin with a visible progressive caption.");

            ScreenCapture.CaptureStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ScreenCapture.CaptureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ScreenCapture.CaptureObserver = bitmap => discardedCapture = bitmap;
            await ScreenCapture.CaptureStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            int callsAtNavigation = Volatile.Read(ref ScreenCapture.CaptureCalls);

            navigation.SignalForTest();
            Require(!navigationOverlay.IsVisible,
                "Navigation input must immediately suspend captions before the captured page is analyzed.");
            navigationProgressGate.SetResult();
            ScreenCapture.CaptureGate.SetResult();
            await Task.Delay(250);
            Require(!navigationOverlay.IsVisible && !visibleWhileNavigating
                && Volatile.Read(ref ScreenCapture.CaptureCalls) == callsAtNavigation
                && discardedCapture is not null && !BitmapReadable(discardedCapture),
                "Navigation must discard an in-flight capture and block new capture and stale progress publication.");

            int completedBeforeRelease = navigationStatuses.Count(status => status.Contains("5 translated blocks"));
            ScreenCapture.CaptureGate = null;
            ScreenCapture.CaptureObserver = null;
            navigation.ReleaseForTest();
            await Until(() => navigationStatuses.Count(status => status.Contains("5 translated blocks"))
                    > completedBeforeRelease && navigationOverlay.IsVisible,
                navigationRun);
            Require(!visibleWhileNavigating,
                "Only fresh post-navigation captures may publish captions.");
            Console.WriteLine("PASS: navigation suspends captions, discards the active capture, and blocks stale progress until fresh captures settle.");
        }
        finally
        {
            ScreenCapture.CaptureGate?.TrySetResult();
            ScreenCapture.CaptureGate = null;
            ScreenCapture.CaptureStarted = null;
            ScreenCapture.CaptureObserver = null;
            LocalTranslator.ProgressiveGate?.TrySetResult();
            LocalTranslator.ProgressiveGate = null;
            LocalTranslator.FirstProgressDelivered = null;
            navigationCancellation.Cancel();
            try { await navigationRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            navigationOverlay.Close();
        }
        Require(!navigation.HasSubscribers,
            "Stopping a reading session must detach its navigation callback.");

        var staleOverlay = new SubtitleOverlay();
        using var staleCancellation = new CancellationTokenSource();
        bool cancellationQueued = false;
        bool visibleAfterCancellation = false;
        staleOverlay.IsVisibleChanged += (_, _) =>
        {
            if (staleOverlay.IsVisible && staleCancellation.IsCancellationRequested)
                visibleAfterCancellation = true;
        };
        ScreenCapture.Marker = 7;
        LocalTranslator.ProgressiveGate = new();   // after its first caption the page waits, so that the cancel finds it unfinished
        var staleRun = new LiveTranslationSession(new LocalTranslator(), staleOverlay, status =>
        {
            if (!cancellationQueued && status.StartsWith("Translated ", StringComparison.Ordinal))
            {
                cancellationQueued = true;
                staleOverlay.Dispatcher.BeginInvoke(staleCancellation.Cancel, DispatcherPriority.Normal);
            }
        }).RunAsync(() => bounds, "ja", "th", SubtitleStyle.Overwrite, 6,
            staleCancellation.Token, hideOriginals: true);
        try
        {
            try { await staleRun.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
            await staleOverlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(cancellationQueued && !visibleAfterCancellation,
                "A queued partial render must not show a stale caption after cancellation.");
            Console.WriteLine("PASS: queued partial render observes cancellation before touching the overlay.");
        }
        finally
        {
            staleCancellation.Cancel();
            try { await staleRun; } catch (OperationCanceledException) { }
            LocalTranslator.ProgressiveGate = null;
            staleOverlay.Close();
        }

        var recognitionScrollOverlay = new SubtitleOverlay();
        var recognitionScrollStatuses = new List<string>();
        var recognitionScrollBounds = new Rectangle(80, 60, 640, 480);
        using var recognitionScrollCancellation = new CancellationTokenSource();
        ScreenCapture.Marker = 9;
        ScreenCapture.ScrollOffset = 0;
        SpatialOcr.FirstProgressiveChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SpatialOcr.NextProgressiveChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SpatialOcr.SecondProgressiveChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SpatialOcr.ProgressiveFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recognitionScrollRun = new LiveTranslationSession(new LocalTranslator(), recognitionScrollOverlay,
            recognitionScrollStatuses.Add).RunAsync(() => recognitionScrollBounds, "ja-comic", "th",
                SubtitleStyle.Overwrite, 6, recognitionScrollCancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => SpatialOcr.FirstProgressiveChunk.Task.IsCompleted
                && recognitionScrollOverlay.IsVisible
                && ((Canvas)recognitionScrollOverlay.Content).Children.OfType<Border>()
                    .Any(border => border.Child is TextBlock text && CaptionText(text) == "Progress 1"), recognitionScrollRun);
            Require(((Canvas)recognitionScrollOverlay.Content).Children.OfType<Border>()
                    .Any(border => border.Child is TextBlock text && CaptionText(text) == "Progress 1"),
                "A recognized OCR chunk must render a caption before final OCR completes.");
            ScreenCapture.ScrollOffset = 120;
            await Until(() => recognitionScrollStatuses.Any(status => status.StartsWith("Scrolling detected", StringComparison.Ordinal)),
                recognitionScrollRun);
            Require(!recognitionScrollOverlay.IsVisible,
                "Recognized captions must be hidden while their source geometry is moving.");
            SpatialOcr.NextProgressiveChunk.SetResult();
            await Until(() => SpatialOcr.SecondProgressiveChunk.Task.IsCompleted
                && recognitionScrollStatuses.Any(status => status.StartsWith("Translated 5 of 5", StringComparison.Ordinal)),
                recognitionScrollRun);
            Require(!recognitionScrollOverlay.IsVisible
                && !((Canvas)recognitionScrollOverlay.Content).Children.OfType<Border>()
                    .Any(border => border.Child is TextBlock text && CaptionText(text) == "Progress 5"),
                "A later OCR chunk must not show or republish the original frame during motion.");
            SpatialOcr.ProgressiveFinal.SetResult();
            await Until(() => recognitionScrollStatuses.Any(status => status.Contains("5 translated blocks")), recognitionScrollRun);
            Require(((Canvas)recognitionScrollOverlay.Content).Children.OfType<Border>()
                    .Count(border => border.Child is TextBlock) == 5,
                "Final progressive OCR must align and publish all captions after the scroll.");
            Console.WriteLine("PASS: OCR progress renders before final OCR and stays aligned across a mid-recognition scroll.");
        }
        finally
        {
            SpatialOcr.NextProgressiveChunk?.TrySetResult();
            SpatialOcr.ProgressiveFinal?.TrySetResult();
            recognitionScrollCancellation.Cancel();
            try { await recognitionScrollRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            recognitionScrollOverlay.Close();
            SpatialOcr.FirstProgressiveChunk = null;
            SpatialOcr.NextProgressiveChunk = null;
            SpatialOcr.SecondProgressiveChunk = null;
            SpatialOcr.ProgressiveFinal = null;
            ScreenCapture.ScrollOffset = 0;
        }

        var scanOverlay = new SubtitleOverlay();
        var scanStatuses = new List<string>();
        var scanCaptures = new System.Collections.Concurrent.ConcurrentQueue<Bitmap>();
        using var scanCancellation = new CancellationTokenSource();
        ScreenCapture.Marker = 1;
        ScreenCapture.CaptureObserver = scanCaptures.Enqueue;
        SpatialOcr.LastBitmap = null;
        var scanRun = new LiveTranslationSession(new LocalTranslator(), scanOverlay, scanStatuses.Add)
            .RunAsync(() => new Rectangle(80, 60, 600, 300), "ja", "th",
                SubtitleStyle.Overwrite, 6, scanCancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => scanStatuses.Any(status => status.Contains("translated blocks", StringComparison.Ordinal)), scanRun);
            var scanned = SpatialOcr.LastBitmap;
            Require(scanned is not null && scanCaptures.Any(capture => ReferenceEquals(capture, scanned)) && BitmapReadable(scanned),
                "An unchanged capture must be scanned without a copy and stay owned as the rescan comparison frame.");
            scanCancellation.Cancel();
            try { await scanRun; } catch (OperationCanceledException) { }
            Require(!BitmapReadable(scanned), "Stopping the session must dispose the retained scan frame.");
        }
        finally
        {
            ScreenCapture.CaptureObserver = null;
            scanCancellation.Cancel();
            try { await scanRun; } catch (OperationCanceledException) { }
            scanOverlay.Close();
        }
        var borrowedOverlay = new SubtitleOverlay();
        var borrowedStatuses = new List<string>();
        using var borrowedCancellation = new CancellationTokenSource();
        bool targetAvailable = true;
        ScreenCapture.Marker = 9;
        SpatialOcr.LastBitmap = null;
        SpatialOcr.FirstProgressiveChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SpatialOcr.NextProgressiveChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var borrowedRun = new LiveTranslationSession(new LocalTranslator(), borrowedOverlay, borrowedStatuses.Add)
            .RunAsync(() => targetAvailable ? new Rectangle(80, 60, 640, 480) : null, "ja-comic", "th",
                SubtitleStyle.Overwrite, 6, borrowedCancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => SpatialOcr.FirstProgressiveChunk.Task.IsCompleted, borrowedRun);
            var borrowed = SpatialOcr.LastBitmap!;
            targetAvailable = false;
            await Until(() => borrowedStatuses.Any(status => status.StartsWith("Waiting for the selected window", StringComparison.Ordinal)), borrowedRun);
            Require(BitmapReadable(borrowed), "A frame still held by in-flight OCR must outlive a target change.");
            SpatialOcr.NextProgressiveChunk.SetResult();
            await Until(() => !BitmapReadable(borrowed), borrowedRun);
            Require(!borrowedOverlay.IsVisible, "The superseded scan must not publish after the target disappeared.");
            Console.WriteLine("PASS: scans borrow the unchanged capture without a copy, keep it for rescans, and release it after in-flight OCR or Stop.");
        }
        finally
        {
            SpatialOcr.NextProgressiveChunk?.TrySetResult();
            borrowedCancellation.Cancel();
            try { await borrowedRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            borrowedOverlay.Close();
            SpatialOcr.FirstProgressiveChunk = null;
            SpatialOcr.NextProgressiveChunk = null;
        }

        var equivalentOverlay = new SubtitleOverlay();
        var equivalentStatuses = new List<string>();
        var equivalentRestored = new List<string[]>();
        using var equivalentCancellation = new CancellationTokenSource();
        ScreenCapture.Marker = 8;
        ScreenCapture.ScrollOffset = 0;
        ScreenCapture.ScrollRegionPixelChanged = false;
        SpatialOcr.RecognizeCalls = 0;
        LocalTranslator.RescanGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LocalTranslator.RescanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var equivalentRun = new LiveTranslationSession(new LocalTranslator(), equivalentOverlay,
            status => {
                equivalentStatuses.Add(status);
                if (status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal))
                    equivalentRestored.Add(((Canvas)equivalentOverlay.Content).Children.OfType<Border>()
                        .Select(border => (border.Child as TextBlock)?.Text).OfType<string>().ToArray());
            }).RunAsync(() => new Rectangle(80, 60, 640, 480), "ja", "th",
                SubtitleStyle.Overwrite, 6, equivalentCancellation.Token, hideOriginals: true);
        try
        {
            await LocalTranslator.RescanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            int initialCalls = Volatile.Read(ref SpatialOcr.RecognizeCalls);
            ScreenCapture.ScrollOffset = 120;
            await Until(() => equivalentStatuses.Any(status => status.StartsWith("Scrolling detected",
                StringComparison.Ordinal)), equivalentRun);

            var exactZeroCaptured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var changedZeroCaptured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ScreenCapture.ScrollCaptured = (offset, changed) =>
            {
                if (offset == 0 && changed) changedZeroCaptured.TrySetResult();
                else if (offset == 0) exactZeroCaptured.TrySetResult();
            };
            ScreenCapture.ScrollOffset = 0;
            await exactZeroCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ScreenCapture.ScrollRegionPixelChanged = true;
            await changedZeroCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
            int changedPhase = equivalentStatuses.Count;
            LocalTranslator.RescanGate.SetResult();

            await Until(() => Volatile.Read(ref SpatialOcr.RecognizeCalls) > initialCalls
                && equivalentOverlay.IsVisible, equivalentRun);
            int freshRecognition = equivalentStatuses.FindIndex(changedPhase,
                status => status.StartsWith("Recognizing text", StringComparison.Ordinal));
            int restored = equivalentStatuses.FindIndex(changedPhase,
                status => status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal));
            Require(freshRecognition >= 0 && (restored < 0 || freshRecognition < restored
                    || equivalentRestored.All(captions => captions.SequenceEqual(new[] { "Known B" }))),
                "A changed region must start fresh OCR; only independently verified B may return before that scan.");
            Console.WriteLine("PASS: a sub-threshold region change rejects a pending stale result and cannot strand the hidden overlay.");
        }
        finally
        {
            LocalTranslator.RescanGate?.TrySetResult();
            LocalTranslator.RescanGate = null;
            LocalTranslator.RescanStarted = null;
            ScreenCapture.ScrollCaptured = null;
            ScreenCapture.ScrollRegionPixelChanged = false;
            ScreenCapture.ScrollOffset = 0;
            equivalentCancellation.Cancel();
            try { await equivalentRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            equivalentOverlay.Close();
        }

        var scrollOverlay = new SubtitleOverlay();
        var scrollStatuses = new List<string>();
        var scrollBounds = new Rectangle(80, 60, 640, 480);
        using var scrollCancellation = new CancellationTokenSource();
        ScreenCapture.Marker = 8;
        ScreenCapture.ScrollOffset = 0;
        SpatialOcr.KnownRequests.Clear();
        using (var beforeScroll = ScreenCapture.Capture(scrollBounds))
        {
            ScreenCapture.ScrollOffset = 120;
            using var afterScroll = ScreenCapture.Capture(scrollBounds);
            Require(ScrollAlignment.TryEstimateVerticalShift(beforeScroll, afterScroll, out int shift) && shift == 120,
                $"Synthetic scroll fixture did not align; detected {shift} pixels.");
            Require(ScrollAlignment.ScrolledFixedBands(beforeScroll, beforeScroll) is null,
                "An unchanged frame must not invent fixed chrome bands.");
            using (var beforeDrawing = Graphics.FromImage(beforeScroll)) beforeDrawing.FillRectangle(Brushes.Black, 0, 0, 640, 30);
            using (var afterDrawing = Graphics.FromImage(afterScroll)) afterDrawing.FillRectangle(Brushes.Black, 0, 0, 640, 30);
            var chrome = new ScrollAlignment.ChromeEvidence();
            Require(chrome.Resolve(beforeScroll, null) is null, "A first frame cannot establish chrome.");
            var bands = chrome.Resolve(afterScroll, beforeScroll);
            Require(bands is { Top: >= 30 } && chrome.Resolve(afterScroll, null) == bands,
                "A scroll-proven band must survive an unchanged rescan.");
            using var changedChrome = (Bitmap)afterScroll.Clone();
            changedChrome.SetPixel(0, 0, Color.Red);
            Require(chrome.Resolve(changedChrome, null) is null,
                "Changed chrome pixels must invalidate the band without another proven scroll.");
            ScreenCapture.ScrollOffset = 0;
        }
        LocalTranslator.Requests.Clear();
        var scrollRun = new LiveTranslationSession(new LocalTranslator(), scrollOverlay, scrollStatuses.Add)
            .RunAsync(() => scrollBounds, "ja", "th", SubtitleStyle.Overwrite, 6,
                scrollCancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => scrollStatuses.Any(status => status.Contains("2 translated blocks")), scrollRun);
            LocalTranslator.Requests.Clear();
            LocalTranslator.RescanGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LocalTranslator.RescanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LocalTranslator.RescanProgressDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LocalTranslator.RescanFinalGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ScreenCapture.ScrollOffset = 120;
            await Until(() => LocalTranslator.RescanStarted.Task.IsCompleted, scrollRun);
            await Until(() => scrollStatuses.Any(status => status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal)), scrollRun);
            await scrollOverlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var retained = ((Canvas)scrollOverlay.Content).Children.OfType<Border>().ToArray();
            var retainedTexts = retained.Select(border => border.Child).OfType<TextBlock>()
                .Select(CaptionText).OrderBy(text => text).ToArray();
            Require(scrollOverlay.IsVisible
                && retained.Count(border => border.Child is null) == 2
                && retained.OfType<Border>().Count(border => border.Child is TextBlock) == 2
                && retainedTexts.SequenceEqual(new[] { "Known A", "Known B" })
                && SpatialOcr.KnownRequests.Any(request => request.SequenceEqual(new[] { "8-A", "8-B" }))
                && LocalTranslator.Requests.SequenceEqual(new[] { "8-C" }),
                $"A scroll rescan must reuse known OCR and captions, then translate only newly revealed text; saw captions [{string.Join(", ", retainedTexts)}], OCR reuse [{string.Join("; ", SpatialOcr.KnownRequests.Select(request => string.Join(",", request)))}], requests [{string.Join(", ", LocalTranslator.Requests)}], statuses [{string.Join(" | ", scrollStatuses)}].");
            int detectedScrolls = scrollStatuses.Count(status => status.StartsWith("Scrolling detected", StringComparison.Ordinal));
            int restoredScrolls = scrollStatuses.Count(status => status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal));
            ScreenCapture.ScrollOffset = 140;
            await Until(() => scrollStatuses.Count(status => status.StartsWith("Scrolling detected", StringComparison.Ordinal)) > detectedScrolls, scrollRun);
            Require(!scrollOverlay.IsVisible, "Cached captions must stay hidden while a later scroll is moving them.");
            await Until(() => scrollStatuses.Count(status => status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal)) > restoredScrolls, scrollRun);
            Require(scrollOverlay.IsVisible,
                "Cached captions must return after scrolling settles even while the older rescan is still pending.");
            LocalTranslator.RescanGate.SetResult();
            await Until(() => LocalTranslator.RescanProgressDelivered.Task.IsCompleted
                && scrollStatuses.Any(status => status.StartsWith("Translated 3 of 3", StringComparison.Ordinal)), scrollRun);
            Require(!((Canvas)scrollOverlay.Content).Children.OfType<Border>()
                    .Any(border => border.Child is TextBlock text && CaptionText(text) == "New C"),
                "Progress from the pre-scroll frame must not redraw captions at stale coordinates.");
            detectedScrolls = scrollStatuses.Count(status => status.StartsWith("Scrolling detected", StringComparison.Ordinal));
            restoredScrolls = scrollStatuses.Count(status => status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal));
            int staleHashCorruption = 0;
            ScreenCapture.ScrollCorruptionProvider = () => Interlocked.Increment(ref staleHashCorruption) == 1;
            ScreenCapture.ScrollOffset = 160;
            await Until(() => scrollStatuses.Count(status => status.StartsWith("Scrolling detected", StringComparison.Ordinal)) > detectedScrolls, scrollRun);
            ScreenCapture.ScrollCorruptionProvider = null;
            ScreenCapture.ScrollOffset = 140;
            await Until(() => scrollStatuses.Count(status => status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal)) > restoredScrolls, scrollRun);
            Require(scrollOverlay.IsVisible,
                "A trusted shifted snapshot must restore at zero relative shift even when its retained scan hash is older.");
            LocalTranslator.RescanFinalGate.SetResult();
            await Until(() => scrollStatuses.Any(status => status.Contains("3 translated blocks"))
                && ((Canvas)scrollOverlay.Content).Children.OfType<Border>()
                .Any(border => border.Child is TextBlock text && CaptionText(text) == "New C"), scrollRun);
            Console.WriteLine("PASS: scroll rescans preserve known captions and translate only newly revealed text.");
        }
        finally
        {
            LocalTranslator.RescanGate?.TrySetResult();
            LocalTranslator.RescanFinalGate?.TrySetResult();
            scrollCancellation.Cancel();
            try { await scrollRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            scrollOverlay.Close();
            LocalTranslator.RescanGate = null;
            LocalTranslator.RescanStarted = null;
            LocalTranslator.RescanProgressDelivered = null;
            LocalTranslator.RescanFinalGate = null;
            LocalTranslator.Requests.Clear();
            SpatialOcr.KnownRequests.Clear();
            ScreenCapture.ScrollCorruptionProvider = null;
            ScreenCapture.ScrollOffset = 0;
        }

        var stopOverlay = new SubtitleOverlay();
        var stopStatuses = new List<string>();
        using var stopCancellation = new CancellationTokenSource();
        var alignmentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool visibleAfterStop = false;
        stopOverlay.IsVisibleChanged += (_, _) =>
        {
            if (stopOverlay.IsVisible && stopCancellation.IsCancellationRequested) visibleAfterStop = true;
        };
        ScreenCapture.Marker = 8;
        ScreenCapture.ScrollOffset = 0;
        var stopRun = new LiveTranslationSession(new LocalTranslator(), stopOverlay, status =>
        {
            stopStatuses.Add(status);
            if (status.StartsWith("Scrolling detected", StringComparison.Ordinal))
            {
                alignmentStarted.TrySetResult();
                _ = Task.Run(async () => { await Task.Delay(5); stopCancellation.Cancel(); });
            }
        }).RunAsync(() => new Rectangle(0, 0, 3840, 2088), "ja", "th",
            SubtitleStyle.Overwrite, 6, stopCancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => stopStatuses.Any(status => status.Contains("2 translated blocks")), stopRun);
            ScreenCapture.ScrollOffset = 120;
            await alignmentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool dispatcherResponded = false;
            await stopOverlay.Dispatcher.InvokeAsync(() => dispatcherResponded = true, DispatcherPriority.ApplicationIdle);
            try { await stopRun.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
            await stopOverlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(dispatcherResponded && !stopOverlay.IsVisible && !visibleAfterStop,
                "Stopping during background scroll analysis must keep the UI responsive and prevent late captions.");
            Console.WriteLine("PASS: stop during background scroll analysis publishes no late overlay state.");
        }
        finally
        {
            stopCancellation.Cancel();
            try { await stopRun; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            stopOverlay.Close();
            ScreenCapture.ScrollOffset = 0;
        }
        await CheckRestoredProgress();
        await CheckIncompleteFinalPassages();
        await CheckProgressEvidence();
        await CheckDelayedNavigation();
        await CheckPendingNavigation();
        await CheckFinalLayoutRollback();
        await CheckClearedLayoutRollback();
    }

    static async Task CheckDelayedNavigation()
    {
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        using var cancellation = new CancellationTokenSource();
        using var navigation = new NavigationInputObserver();
        ScreenCapture.Marker = 8;
        ScreenCapture.ScrollReplacementPage = false;
        SpatialOcr.RecognizeCalls = 0;
        var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add, null, navigation)
            .RunAsync(() => new Rectangle(80, 60, 640, 480), "ja", "th", SubtitleStyle.Overwrite, 6,
                cancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => statuses.Any(status => status.Contains("2 translated blocks")), running);
            int initialCalls = SpatialOcr.RecognizeCalls;
            int phase = statuses.Count;
            navigation.SignalForTest();
            navigation.ReleaseForTest();
            // Browser chrome responds immediately even when the manga pixels do not.
            ScreenCapture.CaptureObserver = bitmap => {
                using var drawing = Graphics.FromImage(bitmap);
                drawing.FillRectangle(Brushes.Black, 10, 5, 120, 20);
            };
            // live-t20-best-ty2: input 01:16:39.245; old page restored at 40.726; new pixels only at 42.304.
            await Task.Delay(3059);
            Require(!overlay.IsVisible && SpatialOcr.RecognizeCalls == initialCalls
                && !statuses.Skip(phase).Any(status => status.StartsWith("Captions restored", StringComparison.Ordinal)),
                "Delayed page turns must not restore or start inference on the unchanged old page.");
            ScreenCapture.ScrollReplacementPage = true;
            await Until(() => SpatialOcr.RecognizeCalls > initialCalls && overlay.IsVisible, running);
            Require(!statuses.Skip(phase).Any(status => status.StartsWith("Captions restored", StringComparison.Ordinal)),
                "The changed page must use fresh recognition rather than old-page restoration.");
            int noOpPhase = statuses.Count;
            navigation.SignalForTest();
            navigation.ReleaseForTest();
            await Until(() => overlay.IsVisible && statuses.Skip(noOpPhase).Any(status =>
                status.StartsWith("Captions restored", StringComparison.Ordinal)), running);
            Console.WriteLine("PASS: the recorded 3.059 s delayed page turn starts no stale scan or restore; a no-op input has a bounded recovery.");
        }
        finally
        {
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            overlay.Close();
            ScreenCapture.CaptureObserver = null;
            ScreenCapture.ScrollReplacementPage = false;
            ScreenCapture.Marker = 1;
        }
    }

    static async Task CheckPendingNavigation()
    {
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        using var cancellation = new CancellationTokenSource();
        using var navigation = new NavigationInputObserver();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LocalTranslator.ProgressiveGate = held;
        LocalTranslator.FirstProgressDelivered = first;
        ScreenCapture.Marker = 7;
        SpatialOcr.RecognizeCalls = 0;
        var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add, null, navigation)
            .RunAsync(() => new Rectangle(80, 60, 640, 480), "ja", "th", SubtitleStyle.Overwrite, 6,
                cancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => first.Task.IsCompleted && overlay.IsVisible, running);
            int calls = SpatialOcr.RecognizeCalls;
            navigation.SignalForTest();
            navigation.ReleaseForTest();
            Require(LocalTranslator.LastToken.IsCancellationRequested, "The scan of a page that is being left must end at once, not only when the next page is seen.");
            // ty2: input 07:12:43.846, changed source at 44.780, obsolete scan ended only at 07:13:03.361.
            await Task.Delay(934);
            Require(!overlay.IsVisible && SpatialOcr.RecognizeCalls == calls,
                "A pending scan must not restore or rescan the old page before the source responds.");
            ScreenCapture.Marker = 8;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            _ = Task.Delay(18581).ContinueWith(_ => held.TrySetResult());
            while (SpatialOcr.RecognizeCalls == calls && watch.ElapsedMilliseconds < 2500 && !running.IsCompleted)
                await Task.Delay(20);
            Require(SpatialOcr.RecognizeCalls > calls && !held.Task.IsCompleted,
                "A stable new page must start recognition without waiting for the recorded 18.581 s obsolete tail.");
            await Until(() => overlay.IsVisible && statuses.Any(status => status.Contains("2 translated blocks")), running);
            Console.WriteLine($"PASS: pending navigation starts the changed page in {watch.ElapsedMilliseconds} ms; the 18.581 s old-page tail cannot gate it.");
        }
        finally
        {
            held.TrySetResult();
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            overlay.Close();
            LocalTranslator.ProgressiveGate = LocalTranslator.FirstProgressDelivered = null;
            ScreenCapture.Marker = 1;
        }
    }

    static async Task CheckFinalLayoutRollback()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsuzuki-final-layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "progress-request"), "");
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        using var cancellation = new CancellationTokenSource();
        using var navigation = new NavigationInputObserver();
        LocalTranslator.RejectFinalCaption = true;
        LocalTranslator.ProgressiveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LocalTranslator.FirstProgressDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ScreenCapture.Marker = 7;
        SpatialOcr.RecognizeCalls = 0;
        var session = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add, null, navigation, directory);
        var running = session.RunAsync(() => new Rectangle(80, 60, 600, 300), "ja", "th",
            SubtitleStyle.Overwrite, 6, cancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => LocalTranslator.FirstProgressDelivered.Task.IsCompleted && overlay.IsVisible, running);
            LocalTranslator.ProgressiveGate.TrySetResult();
            await Until(() => statuses.Any(status => status.Contains("Verified captions remain", StringComparison.Ordinal)
                || status.Contains("1 unplaced", StringComparison.Ordinal)), running);
            Require(statuses.Any(status => status.Contains("text-layout-work", StringComparison.Ordinal)),
                "The regression must exercise the final whole-render work limit, not only oversized-passage withholding.");
            bool HasAcceptedCaption() => overlay.IsVisible && ((Canvas)overlay.Content).Children.OfType<Border>()
                .Any(border => border.Child is TextBlock text && text.Text == "Read 0");
            Require(HasAcceptedCaption(), "A final layout rejection must keep accepted captions instead of clearing the page.");
            int calls = SpatialOcr.RecognizeCalls;
            await Task.Delay(1200);
            Require(SpatialOcr.RecognizeCalls == calls && overlay.IsVisible,
                "A verified partial layout must commit its source hashes instead of triggering mismatch rescans.");
            int phase = statuses.Count;
            navigation.SignalForTest();
            navigation.ReleaseForTest();
            await Until(() => statuses.Skip(phase).Any(status => status.StartsWith("Captions restored", StringComparison.Ordinal)), running);
            Require(HasAcceptedCaption(), "Restoring a committed partial layer must not retry its rejected caption and clear the accepted captions.");
            await (Task)typeof(LiveTranslationSession).GetField("_progressWrites", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
            Require(File.ReadAllLines(Path.Combine(directory, "progress-layers.jsonl")).Any(line =>
                JsonSerializer.Deserialize<JsonElement>(line).GetProperty("phase").GetString() == "verified-partial"),
                "The retained final layer must export verified-partial evidence.");
            Console.WriteLine("PASS: final layout rejection retains accepted captions, commits source identity and exports verified-partial without a rescan.");
        }
        finally
        {
            LocalTranslator.ProgressiveGate.TrySetResult();
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            overlay.Close();
            LocalTranslator.RejectFinalCaption = false;
            LocalTranslator.ProgressiveGate = LocalTranslator.FirstProgressDelivered = null;
            ScreenCapture.Marker = 1;
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    static async Task CheckClearedLayoutRollback()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsuzuki-cleared-layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "progress-request"), "");
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        using var cancellation = new CancellationTokenSource();
        bool available = true;
        ScreenCapture.Marker = 7;
        var session = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add, null, null, directory);
        var running = session.RunAsync(() => available ? new Rectangle(80, 60, 600, 300) : null, "ja", "th",
            SubtitleStyle.Overwrite, 6, cancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => statuses.Any(status => status.StartsWith("5 translated blocks", StringComparison.Ordinal)), running);
            Require(overlay.IsVisible && ((Canvas)overlay.Content).Children.Count > 0,
                "The cleared-layer regression must first publish an accepted caption layer.");
            available = false;
            await Until(() => statuses.Any(status => status.StartsWith("Waiting for the selected window", StringComparison.Ordinal)), running);
            Require(((Canvas)overlay.Content).Children.Count == 0,
                "Losing the capture target must clear the previously accepted canvas.");
            int phase = statuses.Count;
            LocalTranslator.DeliverPassage = (passage, publish) => publish(passage.Translation.Source.SourceText == "7-0"
                ? passage with { Translation = passage.Translation with { Text = new string('W', 1001) } } : passage);
            available = true;
            await Until(() => statuses.Skip(phase).Any(status => status.Contains("watching for changes", StringComparison.Ordinal)), running);
            Require(statuses.Skip(phase).Any(status => status.Contains("text-layout-work", StringComparison.Ordinal)
                    && status.Contains("No captions fit", StringComparison.Ordinal))
                && !statuses.Skip(phase).Any(status => status.Contains("Verified captions remain", StringComparison.Ordinal))
                && ((Canvas)overlay.Content).Children.Count == 0,
                "A final render failure after target loss must not claim that the erased layer was retained.");
            var rejected = Directory.GetFiles(directory, "flicker-trace-*.jsonl")
                .SelectMany(File.ReadAllLines).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                .Last(item => item.GetProperty("reason").GetString() == "clear-final-layout-failed");
            Require(rejected.GetProperty("translatedCount").GetInt32() == 0
                && rejected.GetProperty("visualCount").GetInt32() == 0,
                "A cleared caption canvas must not retain translated-caption metadata after final rollback.");
            Console.WriteLine("PASS: target loss invalidates the accepted layer before a final render failure on identical source pixels.");
        }
        finally
        {
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            overlay.Close();
            LocalTranslator.DeliverPassage = null;
            ScreenCapture.Marker = 1;
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    static async Task CheckProgressEvidence()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsuzuki-emerge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var overlay = new SubtitleOverlay { ShowActivated = false, Topmost = false };
        var session = new LiveTranslationSession(new LocalTranslator(), overlay, _ => { }, null, null, directory);
        var export = typeof(LiveTranslationSession).GetMethod("TryWriteLiveEvidence", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var writes = typeof(LiveTranslationSession).GetField("_progressWrites", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var bounds = new Rectangle(80, 60, 600, 300);
        var regions = new[] { new TextRegion("source", new Rectangle(120, 100, 180, 80),
            TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence: PassageMembershipConfidence.Confirmed) };
        void Export(string phase, int generation = 0, CancellationToken token = default, bool rendered = true, object? accepted = null)
            => export.Invoke(session, new object?[] { bounds, generation, phase, token, accepted, rendered });
        Task Flush() => (Task)writes.GetValue(session)!;
        try
        {
            overlay.Render(bounds, regions, new[] { "Readable caption" }, SubtitleStyle.Overwrite);
            Export("progressive");
            await Flush();
            Require(Directory.GetFiles(directory).Length == 0, "Progress exports must be opt-in.");

            File.WriteAllText(Path.Combine(directory, "progress-request"), "");
            overlay.Clear();
            overlay.Render(bounds, regions, new[] { "Readable caption" }, SubtitleStyle.Overwrite, reveal: true);
            int expectedRevealMs = overlay.LastRevealDurationMs;
            Export("progressive");
            overlay.Render(bounds, regions, new[] { "Readable caption" }, SubtitleStyle.Overwrite);
            Export("restored");
            Export("complete");
            Export("progressive", generation: 1);
            Export("progressive", token: new CancellationToken(canceled: true));
            Export("complete", rendered: false);
            await Flush();
            var rows = File.ReadAllLines(Path.Combine(directory, "progress-layers.jsonl"))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Require(rows.Select(row => row.GetProperty("phase").GetString()).SequenceEqual(new[] { "progressive", "restored", "complete" })
                && rows.Select(row => row.GetProperty("id").GetString()).Distinct().Count() == 3
                && rows.Zip(rows.Skip(1)).All(pair => pair.First.GetProperty("tickMs").GetInt64() <= pair.Second.GetProperty("tickMs").GetInt64())
                && rows[0].GetProperty("revealMs").GetInt32() == expectedRevealMs
                && rows.Skip(1).All(row => row.GetProperty("revealMs").GetInt32() == 0)
                && rows[0].GetProperty("newCaptions").GetArrayLength() == 1,
                "Progress evidence must retain render order, unique IDs, new captions and motion settings, and reject stale or canceled renders.");
            byte[][] pixels = rows.Select(row => {
                string id = row.GetProperty("id").GetString()!;
                using var file = File.OpenRead(Path.Combine(directory, id + ".layer.png"));
                var image = BitmapDecoder.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                Require(image.PixelWidth == bounds.Width && image.PixelHeight == bounds.Height
                    && row.GetProperty("layerBounds").EnumerateArray().Select(value => value.GetInt32())
                        .SequenceEqual(new[] { bounds.X, bounds.Y, bounds.Width, bounds.Height }),
                    "Progress PNGs must be cropped to their logged desktop bounds.");
                var pixelBytes = new byte[image.PixelWidth * image.PixelHeight * 4];
                image.CopyPixels(pixelBytes, image.PixelWidth * 4, 0);
                return pixelBytes;
            }).ToArray();
            Require(pixels[0].Any(value => value != 0) && pixels.Skip(1).All(value => pixels[0].AsSpan().SequenceEqual(value))
                && Directory.GetFiles(directory, "*.png").Length == 3 && Directory.GetFiles(directory, "*.json").Length == 0
                && File.Exists(Path.Combine(directory, "progress-request")),
                "Progress-only exports must contain settled pixels, omit full evidence and keep the persistent request.");

            var frame = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96, System.Windows.Media.PixelFormats.Bgra32,
                null, new byte[bounds.Width * bounds.Height * 4], bounds.Width * 4);
            frame.Freeze();
            var frameType = typeof(LiveTranslationSession).GetNestedType("TranslatedFrame", BindingFlags.NonPublic)!;
            var fingerprintType = typeof(LiveTranslationSession).GetNestedType("RegionFingerprint", BindingFlags.NonPublic)!;
            var accepted = Activator.CreateInstance(frameType, new object?[] { 0, bounds, regions, new[] { "Readable caption" },
                0L, 0L, 0L, frame, 0, Array.CreateInstance(fingerprintType, 0), Array.Empty<OcrRegionProof>(),
                Array.Empty<byte>(), 0L, null, null, null })!;
            File.WriteAllText(Path.Combine(directory, "request"), "");
            var writerGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            writes.SetValue(session, writerGate.Task);
            bool queued;
            try
            {
                Export("verified-partial", accepted: accepted);
                queued = !Flush().IsCompleted && Directory.GetFiles(directory, "*.source.png").Length == 0
                    && File.Exists(Path.Combine(directory, "request"));
                Export("complete", accepted: accepted, rendered: false);
                overlay.Render(bounds, regions, new[] { "Later caption" }, SubtitleStyle.Overwrite);
            }
            finally { writerGate.SetResult(); }
            await Flush();
            Require(queued, "Full evidence encoding must wait on the ordered background queue, never block the render thread.");
            var full = JsonSerializer.Deserialize<JsonElement>(File.ReadAllLines(Path.Combine(directory, "progress-layers.jsonl")).Last());
            string fullId = full.GetProperty("id").GetString()!;
            var report = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(directory, fullId + ".json")));
            Require(full.GetProperty("layerBounds").GetRawText() == full.GetProperty("virtualScreen").GetRawText()
                && report.GetProperty("id").GetString() == fullId
                && full.GetProperty("phase").GetString() == "verified-partial"
                && report.GetProperty("phase").GetString() == "verified-partial"
                && Directory.GetFiles(directory, "*.layer.png").Length == 4
                && File.Exists(Path.Combine(directory, fullId + ".source.png"))
                && File.Exists(Path.Combine(directory, fullId + ".rendered.png"))
                && !File.Exists(Path.Combine(directory, "request")) && File.Exists(Path.Combine(directory, "progress-request")),
                "A full evidence request must reuse its desktop layer and ID in the progress log without a duplicate PNG.");
            Require(report.GetProperty("captions").EnumerateArray().Any(caption =>
                    caption.GetProperty("text").GetString() == "Readable caption")
                && !report.GetProperty("captions").EnumerateArray().Any(caption =>
                    caption.GetProperty("text").GetString() == "Later caption"),
                "A queued export must retain the accepted caption snapshot even after the live canvas changes.");
            using (var file = File.OpenRead(Path.Combine(directory, fullId + ".rendered.png")))
            {
                var image = BitmapDecoder.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                var captured = new byte[bounds.Width * bounds.Height * 4];
                image.CopyPixels(captured, bounds.Width * 4, 0);
                Require(captured.AsSpan().SequenceEqual(pixels[2]), "Queued pixels must retain the captured canvas, including after navigation.");
            }
            Require(report.GetProperty("sourceSha256").GetString() == Convert.ToHexString(
                SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, fullId + ".source.png")))),
                "Queued evidence must hash the exact saved source PNG.");
            Console.WriteLine("PASS: opt-in progress evidence exports ordered, settled cropped layers with render-time reveal metadata.");
        }
        finally
        {
            await Flush();
            overlay.Close();
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    static async Task CheckDeferredInpainting()
    {
        foreach (var mode in new[] { (Inpainting: true, Source: "ja-comic"), (Inpainting: true, Source: "ja-vert"),
                     (Inpainting: false, Source: "ja-comic") })
        {
            var overlay = new SubtitleOverlay();
            var statuses = new List<string>();
            using var cancellation = new CancellationTokenSource();
            var translationPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var translationGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ScreenCapture.Marker = 5;
            SpatialOcr.DeferredPatchScenario = true;
            SpatialOcr.InpaintCalls = 0;
            SpatialOcr.InpaintStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SpatialOcr.InpaintGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LocalTranslator.Requests.Clear();
            LocalTranslator.DeliverPassage = async (passage, publish) => {
                await publish(passage);
                translationPending.TrySetResult();
                await translationGate.Task.WaitAsync(cancellation.Token);
            };
            var ocr = new SpatialOcr { Reading = new ReadingSessionOptions(mode.Inpainting, false) };
            var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add, ocr)
                .RunAsync(() => new Rectangle(80, 60, 600, 300), mode.Source, "th", SubtitleStyle.Overwrite, 6,
                    cancellation.Token, hideOriginals: true);
            string[] Captions() => ((Canvas)overlay.Content).Children.OfType<Border>()
                .Select(border => border.Child).OfType<TextBlock>()
                .Select(text => string.Concat(text.Text.Where(character => !char.IsWhiteSpace(character)))).ToArray();
            bool HasFallback() => ((Canvas)overlay.Content).Children.OfType<Border>().Any(border => border.Uid == "cover-fallback");
            try
            {
                await Until(() => translationPending.Task.IsCompleted, running);
                Require(SpatialOcr.InpaintCalls == 0, "Optional inpainting must wait for the entire translation call to finish.");
                translationGate.TrySetResult();
                if (mode.Inpainting)
                {
                    await Until(() => SpatialOcr.InpaintStarted.Task.IsCompleted, running);
                    Require(overlay.IsVisible && Captions().SequenceEqual(new[] { "Coloredcaption" }) && HasFallback(),
                        $"Complete captions and the fitted Fast cover must be visible while optional patches are pending ({mode.Source}; visible={overlay.IsVisible}; captions={string.Join("|", Captions())}; covers={string.Join("|", overlay.Outcomes.Select(outcome => outcome.CoverKind + ":" + outcome.CoverReason))}; visuals={string.Join("|", ((Canvas)overlay.Content).Children.OfType<Border>().Select(border => border.Uid))}).");
                    SpatialOcr.InpaintGate.TrySetResult();
                }
                await Until(() => statuses.Any(status => status.Contains("1 translated blocks", StringComparison.Ordinal)), running);
                Require(Captions().SequenceEqual(new[] { "Coloredcaption" }) && LocalTranslator.Requests.SequenceEqual(new[] { "5" }),
                    "A cover-only completion must preserve captions and translate the source once.");
                Require(mode.Inpainting ? SpatialOcr.InpaintCalls == 1 && !HasFallback() : SpatialOcr.InpaintCalls == 0 && HasFallback(),
                    "Best must upgrade the cover once after translation; Fast must keep its fallback without requesting inpainting.");
                Require(overlay.StyleMatchingThreadId != 0
                    && overlay.StyleMatchingThreadId != Environment.CurrentManagedThreadId,
                    "Final caption and delivered-patch preparation must stay off the WPF dispatcher.");
                var preparedFrame = (BitmapSource?)typeof(SubtitleOverlay)
                    .GetField("maskFrame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(overlay);
                Require(InpaintedArt.PreparedRevision(preparedFrame) == (mode.Inpainting ? 1 : 0),
                    "The final rendered frame must prove its one delivered patch before Best upgrades the cover; Fast has none.");
            }
            finally
            {
                translationGate.TrySetResult();
                SpatialOcr.InpaintGate?.TrySetResult();
                cancellation.Cancel();
                try { await running; } catch (OperationCanceledException) { }
                overlay.Close();
                LocalTranslator.DeliverPassage = null;
                LocalTranslator.Requests.Clear();
                SpatialOcr.DeferredPatchScenario = false;
                SpatialOcr.InpaintStarted = SpatialOcr.InpaintGate = null;
                ScreenCapture.Marker = 1;
            }
        }
        Console.WriteLine("PASS: progressive and final OCR finish translation before inpainting, show fallback captions during patches, upgrade without retranslating, and Fast skips patches.");
    }

    static async Task CheckRestoredProgress(bool redetected = false)
    {
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        UIElement[]? restoredVisuals = null;
        var firstReuse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remainingReuse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        ScreenCapture.Marker = 8;
        ScreenCapture.ScrollOffset = 0;
        var running = new LiveTranslationSession(new LocalTranslator(), overlay, status => {
            statuses.Add(status);
            if (status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal))
                restoredVisuals = ((Canvas)overlay.Content).Children.Cast<UIElement>().ToArray();
        }).RunAsync(() => new Rectangle(80, 60, 640, 480), "ja", "th", SubtitleStyle.Overwrite, 6,
            cancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => statuses.Any(status => status.Contains("2 translated blocks")), running);
            LocalTranslator.RescanProgressDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LocalTranslator.RescanFinalGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SpatialOcr.RedetectScrollRegion = redetected;
            LocalTranslator.DeliverPassage = async (passage, publish) => {
                if (passage.Translation.Source.SourceText == "8-C") await Task.Delay(120, cancellation.Token);
                await publish(passage);
                if (passage.Translation.Source.SourceText == "8-A")
                {
                    Require(passage.RegionIndices.SequenceEqual(new[] { 1 }),
                        "The rescan fixture must remap a restored passage after newly detected text.");
                    firstReuse.TrySetResult();
                    await remainingReuse.Task.WaitAsync(cancellation.Token);
                }
            };
            ScreenCapture.ScrollOffset = 120;
            await Until(() => firstReuse.Task.IsCompleted
                && statuses.Any(status => status.StartsWith("Translated 1 of 3", StringComparison.Ordinal)), running);
            var partial = ((Canvas)overlay.Content).Children.Cast<UIElement>().ToArray();
            Require(overlay.IsVisible && restoredVisuals is { Length: 4 }
                && partial.SequenceEqual(restoredVisuals),
                "A partial rescan reuse callback must keep both restored captions and covers visible until their replacements are ready.");
            remainingReuse.TrySetResult();
            await Until(() => LocalTranslator.RescanProgressDelivered.Task.IsCompleted
                && statuses.Any(status => status.StartsWith(redetected ? "Translated 2 of 3" : "Translated 3 of 3",
                    StringComparison.Ordinal)), running);
            var captions = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Child is TextBlock).Select(border => CaptionText((TextBlock)border.Child)).OrderBy(text => text).ToArray();
            Require(captions.SequenceEqual(redetected ? new[] { "Known A", "Known B" } : new[] { "Known A", "Known B", "New C" }),
                $"A rescan must retain every held caption until its replacement is ready, including when source recognition changes (redetected={redetected}, captions={string.Join("|", captions)}).");
            LocalTranslator.RescanFinalGate.TrySetResult();
            await Until(() => statuses.Any(status => status.Contains("3 translated blocks")), running);
            var final = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Child is TextBlock).Select(border => CaptionText((TextBlock)border.Child)).OrderBy(text => text).ToArray();
            Require(final.SequenceEqual(redetected ? new[] { "Known A", "New B", "New C" } : new[] { "Known A", "Known B", "New C" }),
                "Final rescan publication must replace any redetected passage and include the newly translated caption.");
            Console.WriteLine(redetected
                ? "PASS: a redetected held passage stays visible until final replacement, alongside newly translated text."
                : "PASS: remapped rescan progress preserves both restored captions/covers until replacement and publishes newly translated text before completion.");
        }
        finally
        {
            remainingReuse.TrySetResult();
            LocalTranslator.RescanFinalGate?.TrySetResult();
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            overlay.Close();
            LocalTranslator.DeliverPassage = null;
            LocalTranslator.RescanProgressDelivered = null;
            LocalTranslator.RescanFinalGate = null;
            SpatialOcr.RedetectScrollRegion = false;
            ScreenCapture.Marker = 1;
            ScreenCapture.ScrollOffset = 0;
        }
        if (!redetected) await CheckRestoredProgress(redetected: true);
    }

    static async Task CheckIncompleteFinalPassages()
    {
        var failures = new List<string>();
        foreach (var control in new (int Marker, string Name, bool Complete, bool Manga)[] {
            (Marker: 10, Name: "missing sibling", Complete: false, Manga: true),
            (11, "blank sibling", false, true), (12, "complete text inside clipped border", true, true),
            (13, "clipped lettering", false, true), (14, "unknown text", false, true),
            (15, "unconfirmed group", false, true), (16, "unknown independent membership", false, true),
            (10, "non-manga missing sibling", false, false), (11, "non-manga blank sibling", false, false)
        })
        {
            string scenario = control.Name;
            var overlay = new SubtitleOverlay();
            var statuses = new List<string>();
            using var cancellation = new CancellationTokenSource();
            LocalTranslator.Requests.Clear();
            LocalTranslator.RequestBatches.Clear();
            ScreenCapture.Marker = control.Marker;
            var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add)
                .RunAsync(() => new Rectangle(80, 60, 600, 300), control.Manga ? "ja-comic" : "en", "th",
                    control.Manga ? SubtitleStyle.Overwrite : SubtitleStyle.Overlay, 6, cancellation.Token, hideOriginals: control.Manga);
            try
            {
                await Until(() => statuses.Any(status => status.Contains("translated blocks")), running);
                await overlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var canvas = (Canvas)overlay.Content;
                canvas.UpdateLayout();
                string[] requests = LocalTranslator.Requests.ToArray();
                string[] captions = canvas.Children.OfType<Border>()
                    .Where(border => border.Child is TextBlock)
                    .Select(border => CaptionText((TextBlock)border.Child)).ToArray();
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(overlay);
                var unresolvedSource = new System.Windows.Rect(200 / dpi.DpiScaleX, 100 / dpi.DpiScaleY,
                    150 / dpi.DpiScaleX, 60 / dpi.DpiScaleY);
                bool sourceCovered = canvas.Children.OfType<FrameworkElement>().Any(visual =>
                    !double.IsNaN(Canvas.GetLeft(visual)) && !double.IsNaN(Canvas.GetTop(visual))
                    && new System.Windows.Rect(Canvas.GetLeft(visual), Canvas.GetTop(visual),
                        visual.ActualWidth, visual.ActualHeight).IntersectsWith(unresolvedSource));
                Console.WriteLine($"OBSERVED final {scenario}: requests=[{string.Join(",", requests)}]; captions=[{string.Join("|", captions)}]; unresolved source covered={sourceCovered}; outcomes=[{string.Join(",", overlay.Outcomes)}]; canonical=[{string.Join(",", overlay.CanonicalOutcomes)}].");
                string[] expectedRequests = control.Complete ? new[] { "7-0\n7-1", "3" } : control.Marker == 16 ? Array.Empty<string>() : new[] { "3" };
                string[] expectedCaptions = control.Complete ? new[] { "Read 0", "Read 1", "Recovered caption" } : control.Marker == 16 ? Array.Empty<string>() : new[] { "Recovered caption" };
                if (!requests.SequenceEqual(expectedRequests) || !captions.SequenceEqual(expectedCaptions)
                    || !control.Complete && sourceCovered)
                    failures.Add($"Final OCR with {scenario} must keep exactly its confirmed complete passages eligible and unresolved source visible.");
            }
            finally
            {
                cancellation.Cancel();
                try { await running; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
                overlay.Close();
                ScreenCapture.Marker = 1;
            }
        }
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures));
        Console.WriteLine("PASS: progressive/final/non-manga dispatch distinguishes missing/blank/unknown/clipped source from complete text in clipped borders.");
        await CheckInvalidPassageMembership();
        await CheckPassageSourceChange();
        await CheckMergedProgressiveReads();
        await CheckVerifiedClippedPassage();
        await CheckFreshZoomPassage();
        await CheckAtomicPublication();
        await CheckReadingScope();
    }

    sealed class FixedScope(Rectangle[] scope) : IReadingScopeProvider
    {
        public Task<Rectangle[]?> ScopeAsync(Rectangle captureBounds, CancellationToken token) => Task.FromResult<Rectangle[]?>(scope);
    }

    // Website text outside the reading scope never reaches translation or captions, on final and progressive OCR.
    static async Task CheckReadingScope()
    {
        foreach (var (marker, source, kept, origin) in new[] { (7, "ja", new[] { "7-0", "7-1" }, new System.Drawing.Point(80, 60)),
                     (9, "ja-comic", new[] { "9-A", "9-B" }, new System.Drawing.Point(-1920, 100)) })
        {
            var overlay = new SubtitleOverlay();
            var statuses = new List<string>();
            using var cancellation = new CancellationTokenSource();
            LocalTranslator.Requests.Clear();
            ScreenCapture.Marker = marker;
            var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add)
                { Scope = new FixedScope(new[] { new Rectangle(origin.X - 30, origin.Y - 40, 270, 340),
                    new Rectangle(origin.X + 600, origin.Y + 10, 100, 50) }) }
                .RunAsync(() => new Rectangle(origin.X, origin.Y, 600, 300), source, "th", SubtitleStyle.Overwrite, 6,
                    cancellation.Token, hideOriginals: true);
            try
            {
                await Until(() => statuses.Any(status => status.Contains(" translated blocks")), running);
                Require(statuses.Any(status => status.StartsWith("2 translated blocks")) && LocalTranslator.Requests.Distinct().SequenceEqual(kept)
                    && ((Canvas)overlay.Content).Children.OfType<Border>().Count(border => border.Child is TextBlock) == 2
                    && SpatialOcr.LastReadingScope is { } actual && actual.SequenceEqual(new[] { new Rectangle(0, 0, 240, 300) }),
                    $"Marker {marker}: only in-scope regions may be translated and captioned ({string.Join(", ", LocalTranslator.Requests)}).");
            }
            finally
            {
                cancellation.Cancel();
                try { await running; } catch (OperationCanceledException) { }
                overlay.Close();
                ScreenCapture.Marker = 1;
            }
        }
        Console.WriteLine("PASS: reading scope removes out-of-scope regions before translation and captions.");
    }

    static async Task CheckRepeatedPassagePreparation()
    {
        foreach (bool rebuild in new[] { false, true })
        {
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            using var bitmap = new Bitmap(600, 300);
            using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.White);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ScreenCapture.Marker = rebuild ? 23 : 19;
            SpatialOcr.ReorderMergedProgressiveReads = rebuild;
            int preparations = 0, duplicateDeliveries = 0;
            var published = new List<LiveTranslationSession.TranslatedFrame>();
            try
            {
                LocalTranslator.DeliverPassage = async (passage, progress) => {
                    if (passage.Translation.Source.Blocks.Length == 2)
                        passage = passage with { Translation = passage.Translation with { Text = "Alpha\nBeta" } };
                    await progress(passage);
                    Interlocked.Increment(ref duplicateDeliveries);
                    await progress(passage with {
                        RegionIndices = ImmutableArray.CreateRange(passage.RegionIndices.ToArray()),
                        SourceOrders = ImmutableArray.CreateRange(passage.SourceOrders.ToArray()) });
                };
                var session = new LiveTranslationSession(new LocalTranslator(), overlay, _ => { });
                var final = await session.RunPassAsync(new(bitmap, new Rectangle(0, 0, 600, 300), 0, "ja-comic", "th",
                        HideOriginals: true, Overwrite: true, Provisional: true, Task.CompletedTask, 0, new byte[32], 0, new ScrollAlignment.ChromeEvidence()),
                    SubtitleStyle.Overwrite, 6, CaptionStyles.ResolveInstalled(new CaptionStyleOptions()), (stage, _) => {
                        if (stage == "pipeline-preparation-start") Interlocked.Increment(ref preparations);
                    }, published.Add, _ => true, null, cancellation.Token);
                string[] expected = rebuild ? new[] { "Read B", "Read A" }
                    : new[] { "Alpha", "Beta", "Recovered caption" };
                Require(duplicateDeliveries > 0 && final?.CaptionStyles is { } styles
                    && styles.Targets.SequenceEqual(expected) && final.CanonicalPassages?.Count == 2,
                    "Repeated passage delivery changed the final canonical captions or their targets.");
                // One preparation per new passage plus the initial/final view; batching may do fewer.
                Require(preparations > 0 && preparations <= (rebuild ? 7 : 4),
                    $"Repeated passage callbacks performed redundant full-view preparation ({preparations}, rebuild={rebuild}).");
                if (rebuild)
                {
                    Require(final!.CanonicalPassages!.OrderBy(passage => passage.RegionIndices[0])
                            .Select(passage => passage.Translation.Source.SourceText).SequenceEqual(new[] { "7-B", "7-A" })
                        && published.Any(frame => frame.Regions.Count == 2 && frame.CanonicalPassages?.Count == 2
                            && frame.CaptionStyles?.Targets.SequenceEqual(expected) == true),
                        "Final OCR index rebuilding failed to republish both retained translations at their new indices.");
                }
            }
            finally
            {
                LocalTranslator.DeliverPassage = null;
                SpatialOcr.ReorderMergedProgressiveReads = false;
                ScreenCapture.Marker = 1;
                overlay.Close();
            }
        }
        Console.WriteLine("PASS: repeated canonical callbacks skip full-view preparation; rebuilt OCR indices republish complete mapped captions.");
    }

    static async Task CheckPreparationTargets()
    {
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        using var bitmap = new Bitmap(600, 300);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.White);
        ScreenCapture.Marker = 19;
        var published = new List<string[]>();
        try
        {
            var delivered = new HashSet<string>();
            LocalTranslator.DeliverPassage = async (passage, progress) => {
                if (passage.Translation.Source.Blocks.Length == 2)
                    passage = passage with { Translation = passage.Translation with { Text = "Alpha\nBeta" } };
                if (delivered.Add(passage.Translation.Source.SourceRevision)) await progress(passage);
            };
            var session = new LiveTranslationSession(new LocalTranslator(), overlay, _ => { });
            var title = new TextRegion("title", new Rectangle(0, 0, 100, 40), TextCompleteness: SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)
                { TitleSubstitution = new TitleSubstitution("other", "title", -4, -5, "page") };
            var binding = CanonicalPassages.Bind(new[] { title }).Single();
            var translation = new CanonicalTranslation(binding.Source, "ja", "th", "config", "prompt", "glossary", "stop", "translated");
            var retained = new[] { new CanonicalPassageResult(translation, binding.RegionIndices, binding.SourceOrders, binding.AssociationId) };
            var translator = new LocalTranslator();
            int Remapped(TextRegion region, CanonicalPassageResult[] prior) => LiveTranslationSession.RemapCanonical(translator, prior, new[] { region }).Count;
            Require(Remapped(title, retained) == 1 && Remapped(title with { TitleSubstitution = null }, retained) == 0
                && Remapped(title, new[] { retained[0] with { Translation = translation with { Series = "different" } } }) == 0,
                "Remapping must retain title proof and series identity.");
            var final = await session.RunPassAsync(new(bitmap, new Rectangle(0, 0, 600, 300), 0, "ja-comic", "th",
                    HideOriginals: true, Overwrite: true, Provisional: true, Task.CompletedTask, 0, new byte[32], 0, new ScrollAlignment.ChromeEvidence()),
                SubtitleStyle.Overwrite, 6, CaptionStyles.ResolveInstalled(new CaptionStyleOptions()), (_, _) => { }, frame => {
                    if (frame.CanonicalPassages!.Any(item => item.Translation.Source.Blocks.Length == 2)) published.Add(frame.CaptionStyles!.Targets.ToArray());
                }, _ => true, null, CancellationToken.None);
            var finalStyles = final!.CaptionStyles!;
            Require(published.Count > 0 && published.All(targets => targets[0] == "Alpha" && targets[1] == "Beta")
                && finalStyles.Targets.SequenceEqual(new[] { "Alpha", "Beta", "Recovered caption" }),
                "Progress and final preparation must retain the two literal canonical targets and the independent translation.");
            Console.WriteLine("PASS: session progress and final styles retain Alpha, Beta and Recovered caption targets.");
        }
        finally
        {
            LocalTranslator.DeliverPassage = null;
            ScreenCapture.Marker = 1;
            overlay.Close();
        }
    }

    sealed record PublishedVisual(int? Tag, string Uid, bool Cover, string? Text);

    static async Task CheckAtomicPublication()
    {
        var failures = new List<string>();
        foreach (string scenario in new[] { "out-of-order slow passage", "duplicate completion", "layout failure",
                     "sibling recognition failure", "source change at same coordinates", "cancellation", "stop before commit" })
        {
            var overlay = new SubtitleOverlay();
            var statuses = new List<string>();
            var delivered = new HashSet<string>();
            var violations = new List<string>();
            using var stop = new CancellationTokenSource();
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool boundsAvailable = true, mustStayEmpty = false, stopRequested = false;
            int states = 0;
            CanonicalPassageResult? deferred = null;
            static string Norm(string value) => string.Concat(value.Where(character => !char.IsWhiteSpace(character)));
            LocalTranslator.DeliverPassage = async (value, progress) =>
            {
                bool joined = value.Translation.Source.Blocks.Length > 1;
                if (joined && scenario == "layout failure")
                    value = value with { Translation = value.Translation with { Text = new string('W', 2000) } };
                if (joined && !release.Task.IsCompleted)
                {
                    if (scenario == "out-of-order slow passage") { deferred = value; held.TrySetResult(); return; }
                    if (scenario is "source change at same coordinates" or "cancellation") { held.TrySetResult(); await release.Task; }
                    if (scenario == "stop before commit") { stopRequested = true; stop.Cancel(); }
                }
                lock (delivered) delivered.Add(Norm(value.Translation.Text));
                await progress(value);
                if (scenario == "duplicate completion" && joined) await progress(value);
                if (!joined && deferred is { } late)
                {
                    held.TrySetResult();
                    await release.Task;
                    deferred = null;
                    lock (delivered) delivered.Add(Norm(late.Translation.Text));
                    await progress(late);
                }
            };
            string[] Captions() => ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Child is TextBlock && border.Uid != "association-badge")
                .OrderBy(border => border.Tag as int? ?? -1).Select(border => CaptionText((TextBlock)border.Child)).ToArray();
            void Observe()
            {
                if (!overlay.Dispatcher.CheckAccess()) return;
                var state = ((Canvas)overlay.Content).Children.OfType<Border>().Select(border => new PublishedVisual(
                    border.Tag as int?, border.Uid ?? "", border.Child is null, (border.Child as TextBlock)?.Text)).ToArray();
                states++;
                var captions = state.Where(visual => visual.Text is not null && visual.Uid != "association-badge").ToArray();
                string joinedText = Norm(string.Concat(captions.Where(caption => caption.Tag is 0 or 1)
                    .OrderBy(caption => caption.Tag).Select(caption => caption.Text)));
                bool known;
                lock (delivered) known = delivered.Contains(joinedText);
                string? problem = joinedText.Length > 0 && !known ? $"partial or mixed passage '{joinedText}'"
                    : state.Any(visual => visual.Cover && visual.Tag is 0 or 1) && joinedText.Length == 0 ? "passage cover without its caption"
                    : state.Any(visual => visual.Cover && visual.Tag is 2) && !captions.Any(caption => caption.Tag == 2) ? "independent cover without its caption"
                    : (mustStayEmpty || stopRequested) && state.Length > 0 ? "publication after cancellation or Stop"
                    : scenario == "source change at same coordinates" && joinedText.Contains("Read0") ? "stale source passage published"
                    : null;
                if (problem is not null && violations.Count < 8)
                    violations.Add(problem + $" in [{string.Join("|", captions.Select(caption => caption.Text))}]");
            }
            DispatcherHookEventHandler hook = (_, _) => Observe();
            overlay.Dispatcher.Hooks.OperationCompleted += hook;
            ScreenCapture.Marker = scenario == "sibling recognition failure" ? 11 : 19;
            var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add)
                .RunAsync(() => boundsAvailable ? new Rectangle(80, 60, 600, 300) : null, "ja-comic", "th",
                    SubtitleStyle.Overwrite, 6, stop.Token, hideOriginals: true);
            string[] expected = scenario switch {
                "layout failure" or "sibling recognition failure" => new[] { "Recovered caption" },
                "source change at same coordinates" => new[] { "Read 2", "Read 1", "Recovered caption" },
                "stop before commit" => Array.Empty<string>(),
                _ => new[] { "Read 0", "Read 1", "Recovered caption" }
            };
            try
            {
                bool Settled() => statuses.Any(status => status.Contains("translated blocks") || status.Contains("Watching for changes"));
                if (scenario == "out-of-order slow passage")
                {
                    await Until(() => held.Task.IsCompleted && Captions().SequenceEqual(new[] { "Recovered caption" }), running);
                    await overlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Require(Captions().SequenceEqual(new[] { "Recovered caption" }) && overlay.IsVisible,
                        "A ready independent passage must publish while the joined passage is still pending.");
                    release.TrySetResult();
                }
                else if (scenario == "source change at same coordinates")
                {
                    await Until(() => held.Task.IsCompleted, running);
                    int captures = ScreenCapture.CaptureCalls;
                    ScreenCapture.SourceInk = true;
                    await Until(() => ScreenCapture.CaptureCalls >= captures + 3, running);
                    release.TrySetResult();
                }
                else if (scenario == "cancellation")
                {
                    await Until(() => held.Task.IsCompleted, running);
                    boundsAvailable = false;
                    await Until(() => statuses.Any(status => status.StartsWith("Waiting for the selected window", StringComparison.Ordinal)), running);
                    await overlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    mustStayEmpty = true;
                    release.TrySetResult();
                    await Task.Delay(400);
                    mustStayEmpty = false;
                    statuses.Clear();
                    boundsAvailable = true;
                }
                if (scenario == "stop before commit")
                {
                    try { await running.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
                }
                else
                {
                    await Until(Settled, running);
                    await Until(() => Captions().SequenceEqual(expected), running).ContinueWith(_ => { });
                }
                await overlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var final = Captions();
                Console.WriteLine($"OBSERVED atomic {scenario}: states={states}; captions=[{string.Join("|", final)}]; outcomes=[{string.Join(",", overlay.Outcomes)}]; canonical=[{string.Join(",", overlay.CanonicalOutcomes.Select(outcome => $"{outcome.AssociationId}:{outcome.Placement}:{outcome.Reason}"))}].");
                if (!final.SequenceEqual(expected)) violations.Add($"final captions [{string.Join("|", final)}]");
                if (scenario == "layout failure" && !(overlay.Outcomes.Take(2).All(outcome => outcome.Placement == "layout-failed")
                        && overlay.CanonicalOutcomes.Any(outcome => outcome.Placement == "layout-failed")))
                    violations.Add("layout failure lacks its bounded passage outcome");
                if (violations.Count > 0) failures.Add($"{scenario}: {string.Join("; ", violations)}");
            }
            finally
            {
                release.TrySetResult();
                overlay.Dispatcher.Hooks.OperationCompleted -= hook;
                stop.Cancel();
                try { await running; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
                overlay.Close();
                LocalTranslator.DeliverPassage = null;
                ScreenCapture.SourceInk = false;
                ScreenCapture.Marker = 1;
            }
        }
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures));
        Console.WriteLine("PASS: every observed publication holds a joined passage absent or complete; ready independent passages, stale, canceled, duplicate, failed and post-Stop results publish atomically.");
    }

    static async Task CheckInvalidPassageMembership()
    {
        foreach (int marker in new[] { 17, 18 })
        {
            var overlay = new SubtitleOverlay();
            var statuses = new List<string>();
            using var cancellation = new CancellationTokenSource();
            LocalTranslator.Requests.Clear();
            ScreenCapture.Marker = marker;
            var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add)
                .RunAsync(() => new Rectangle(80, 60, 600, 300), "ja-comic", "th", SubtitleStyle.Overwrite, 6,
                    cancellation.Token, hideOriginals: true);
            try
            {
                await Until(() => statuses.Any(status => status.Contains("could not be processed") && status.Contains("passage membership")), running);
                Require(LocalTranslator.Requests.Count == 0 && !overlay.IsVisible,
                    "Invalid counts/order must fail explicitly without partial translation or source covers.");
            }
            finally
            {
                cancellation.Cancel();
                try { await running; } catch (OperationCanceledException) { }
                overlay.Close();
                ScreenCapture.Marker = 1;
            }
        }
        Console.WriteLine("PASS: over16 blocks and duplicate order give the page up without partial captions, and the session goes on.");
    }

    static async Task CheckMergedProgressiveReads()
    {
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        using var cancellation = new CancellationTokenSource();
        ScreenCapture.Marker = 23;
        var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add)
            .RunAsync(() => new Rectangle(80, 60, 600, 300), "ja-comic", "th", SubtitleStyle.Overwrite, 6,
                cancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => statuses.Any(status => status.Contains("2 translated blocks")), running);
            Require(!running.IsFaulted, "A duplicate read merged after progress must not end the session.");
        }
        finally
        {
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            overlay.Close();
            ScreenCapture.Marker = 1;
        }
        Console.WriteLine("PASS: a duplicate read merged after progressive OCR is translated from the final regions.");
    }

    static async Task CheckPassageSourceChange()
    {
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        using var cancellation = new CancellationTokenSource();
        LocalTranslator.Requests.Clear();
        ScreenCapture.Marker = 19;
        var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add)
            .RunAsync(() => new Rectangle(80, 60, 600, 300), "ja-comic", "th", SubtitleStyle.Overwrite, 6,
                cancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => statuses.Any(status => status.Contains("3 translated blocks")), running);
            int completed = statuses.Count(status => status.Contains("translated blocks"));
            int requested = LocalTranslator.Requests.Count;
            ScreenCapture.Marker = 20;
            await Until(() => statuses.Count(status => status.Contains("translated blocks")) > completed, running);
            var captions = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Child is TextBlock).Select(border => CaptionText((TextBlock)border.Child)).ToArray();
            Console.WriteLine($"OBSERVED changed source: requests=[{string.Join(",", LocalTranslator.Requests.Skip(requested))}]; captions=[{string.Join("|", captions)}].");
            Require(captions.Contains("Read 2") && !captions.Contains("Read 0")
                && captions.Contains("Recovered caption")
                && LocalTranslator.Requests.Skip(requested).Where(text => text.StartsWith("7-", StringComparison.Ordinal)).SequenceEqual(new[] { "7-2\n7-1" }),
                "Changed source at the same coordinates must replace the whole passage context and preserve the independent caption.");
        }
        finally
        {
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            overlay.Close();
            ScreenCapture.Marker = 1;
        }
        Console.WriteLine("PASS: a changed source block invalidates sibling context and caption reuse at unchanged coordinates.");
    }

    static async Task CheckVerifiedClippedPassage()
    {
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        using var cancellation = new CancellationTokenSource();
        LocalTranslator.Requests.Clear();
        ScreenCapture.Marker = 21;
        ScreenCapture.ScrollOffset = 0;
        var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add)
            .RunAsync(() => new Rectangle(80, 60, 640, 480), "ja-comic", "th", SubtitleStyle.Overwrite, 6,
                cancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => statuses.Any(status => status.Contains("3 translated blocks")), running);
            int requested = LocalTranslator.Requests.Count;
            ScreenCapture.ScrollOffset = -120;
            await Until(() => statuses.Any(status => status.StartsWith("Captions restored after scrolling", StringComparison.Ordinal)), running);
            await overlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var captions = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Child is TextBlock).Select(border => CaptionText((TextBlock)border.Child)).ToArray();
            Require(captions.Contains("Read 1") && captions.Contains("Recovered caption") && !captions.Contains("Read 0")
                && LocalTranslator.Requests.Count == requested,
                "Verified source scrolling may retain an already complete passage when its first sibling leaves the view, without a fresh partial translation.");
        }
        finally
        {
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
            overlay.Close();
            ScreenCapture.Marker = 1;
            ScreenCapture.ScrollOffset = 0;
        }
        Console.WriteLine("PASS: source-verified clipped passage reuse keeps its complete canonical context and visible caption without new inference.");
    }

    static async Task CheckFreshZoomPassage()
    {
        var overlay = new SubtitleOverlay();
        var statuses = new List<string>();
        using var cancellation = new CancellationTokenSource();
        LocalTranslator.Requests.Clear();
        ScreenCapture.Marker = 22;
        ScreenCapture.ZoomScale = 1;
        var running = new LiveTranslationSession(new LocalTranslator(), overlay, statuses.Add)
            .RunAsync(() => new Rectangle(80, 60, 1280, 800), "ja-comic", "th", SubtitleStyle.Overwrite, 6,
                cancellation.Token, hideOriginals: true);
        try
        {
            await Until(() => statuses.Any(status => status.Contains("3 translated blocks")), running);
            foreach (double scale in new[] { 1.5, 2.0, 1.0 })
            {
                int completed = statuses.Count(status => status.Contains("3 translated blocks"));
                int scans = SpatialOcr.RecognizeCalls;
                int batches = LocalTranslator.PassageBatches.Count;
                ScreenCapture.ZoomScale = scale;
                await Until(() => statuses.Count(status => status.Contains("3 translated blocks")) > completed, running);
                var captions = ((Canvas)overlay.Content).Children.OfType<Border>()
                    .Where(border => border.Child is TextBlock).Select(border => CaptionText((TextBlock)border.Child)).ToArray();
                Require(SpatialOcr.RecognizeCalls > scans && captions.Contains("Read 0") && captions.Contains("Read 1") && captions.Contains("Recovered caption"),
                    "Changed zoom pixels must be freshly observed before publishing the same confirmed passage.");
                var passages = LocalTranslator.PassageBatches.Skip(batches).SelectMany(batch => batch).Where(text => text.Contains('\n')).Distinct().ToArray();
                Console.WriteLine($"OBSERVED zoom {scale}: scans={SpatialOcr.RecognizeCalls-scans}; passages=[{string.Join("|", passages)}].");
                Require(passages.SequenceEqual(new[] { "7-0\n7-1" }),
                    "Fresh zoom observations must preserve the annotated membership and reading order.");
            }
        }
        finally
        {
            cancellation.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            overlay.Close();
            ScreenCapture.Marker = 1;
            ScreenCapture.ZoomScale = 1;
        }
        Console.WriteLine("PASS: captured zoom 1/1.5/2/1 invalidates pixel proof, freshly observes membership/order and publishes only qualified captions.");
    }

    private static async Task CheckFrameValidation()
    {
        using (var frozen = new Bitmap(640, 360, PixelFormat.Format32bppArgb))
        {
            using (var paint = Graphics.FromImage(frozen)) paint.Clear(Color.White);
            var snapshot = (BitmapSource)typeof(LiveTranslationSession).GetMethod("Snapshot", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, new object[] { frozen })!;
            var evidence = new[] { new Rectangle(0, 0, 400, 190) };
            var lettering = new[] { new Rectangle(200, 100, 150, 60) };
            foreach (var (change, expected) in new[] {
                (new Rectangle(10, 10, 12, 12), false), // Animation inside the large container.
                (new Rectangle(500, 300, 12, 12), true), // New text outside all rejected evidence.
                (new Rectangle(230, 130, 12, 12), true),
                (new Rectangle(230, 130, 1, 1), false) })
            {
                using var current = (Bitmap)frozen.Clone();
                using (var paint = Graphics.FromImage(current)) paint.FillRectangle(Brushes.Black, change);
                Require(LiveTranslationSession.RetryLimitChanged(snapshot, current, evidence, lettering) == expected,
                    $"Frozen-page change at {change} must release={expected}.");
            }
            using var newText = (Bitmap)frozen.Clone();
            using (var paint = Graphics.FromImage(newText)) paint.FillRectangle(Brushes.Black, 500, 300, 12, 12);
            Require(!LiveTranslationSession.RetryLimitChanged(snapshot, frozen, Array.Empty<Rectangle>(), Array.Empty<Rectangle>())
                && LiveTranslationSession.RetryLimitChanged(snapshot, newText, Array.Empty<Rectangle>(), Array.Empty<Rectangle>()),
                "An empty rejected result must stay frozen only until the frame meaningfully changes.");
        }
        foreach (var (glyphChanged, independent) in new[] { (false, true), (true, true), (true, false) })
        {
            var overlay = new SubtitleOverlay();
            var statuses = new List<string>();
            using var cancellation = new CancellationTokenSource();
            int phase = 0;
            bool outsideText = false;
            TaskCompletionSource? captured = null;
            ScreenCapture.Marker = independent ? 19 : 1;
            SpatialOcr.FrameValidationEvidence = new Rectangle(0, 0, 400, 190);
            SpatialOcr.RecognizeCalls = 0;
            int scans = 0;
            int backgroundFrame = 0;
            ScreenCapture.CaptureObserver = bitmap => {
                if (Volatile.Read(ref phase) % 2 != 0)
                    bitmap.SetPixel(230, 130, glyphChanged ? Color.Black : Color.FromArgb(127, 254, 254, 254));
                if (outsideText)
                    using (var paint = Graphics.FromImage(bitmap)) paint.FillRectangle(Brushes.Black, 500, 300, 12, 12);
                captured?.TrySetResult();
            };
            LocalTranslator.DeliverPassage = async (passage, progress) => {
                await progress(passage);
                if (passage.Translation.Source.SourceText != (independent ? "3" : "1")) return;
                Interlocked.Increment(ref scans);
                if (glyphChanged && !independent && scans == 1)
                {
                    ScreenCapture.BackgroundBounds = new Rectangle(10, 10, 80, 60);
                    ScreenCapture.BackgroundProvider = () => Interlocked.Increment(ref backgroundFrame) % 2 == 0 ? 30 : 220;
                }
                var nextCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                captured = nextCapture;
                Interlocked.Increment(ref phase);
                await nextCapture.Task.WaitAsync(cancellation.Token);
            };
            var running = new LiveTranslationSession(new LocalTranslator(), overlay, status => { statuses.Add(status); Console.WriteLine(status); })
                .RunAsync(() => new Rectangle(80, 60, 640, 360), "ja", "th", SubtitleStyle.Overwrite, 6,
                    cancellation.Token, hideOriginals: true);
            try
            {
                if (!glyphChanged)
                {
                    await Until(() => statuses.Any(status => status.StartsWith("3 translated blocks")), running);
                    await Task.Delay(1400);
                    Require(scans == 1 && overlay.IsVisible,
                        "A completed near-identical RGB/alpha frame pair must finish once without a clear/rescan loop.");
                    Console.WriteLine("PASS: near-identical RGB/alpha frames commit once and keep all completed captions.");
                }
                else
                {
                    await Until(() => statuses.Any(status => status.Contains("retry limit")), running);
                    int stopped = scans;
                    ScreenCapture.BackgroundProvider = () => Interlocked.Increment(ref backgroundFrame) % 2 == 0 ? 30 : 220;
                    await Task.Delay(1400);
                    var captions = ((Canvas)overlay.Content).Children.OfType<Border>()
                        .Select(border => (border.Child as TextBlock)?.Text.Replace("\r", "").Replace("\n", ""))
                        .Where(text => text is not null).ToArray();
                    Require(stopped == 3 && scans == stopped && SpatialOcr.RecognizeCalls == 3 && overlay.IsVisible
                        && captions.SequenceEqual(independent ? new[] { "Recovered caption" } : new[] { "First translated caption" }),
                        $"Container animation during processing must still stop after three scans and retain verified captions or the last complete result; independent={independent}, stopped={stopped}, scans={scans}, OCR={SpatialOcr.RecognizeCalls}, visible={overlay.IsVisible}, captions=[{string.Join("|", captions)}].");
                    Require(statuses.Last() == (independent
                        ? "Source pixels changed during processing; retry limit reached. Verified captions remain; watching for changes."
                        : "Source pixels changed during processing; retry limit reached. Last complete result shown; current pixels are unverified. Watching for changes."),
                        "The retry-limit status must distinguish verified captions from the unverified last complete result.");
                    ScreenCapture.BackgroundProvider = null;
                    LocalTranslator.DeliverPassage = null;
                    if (independent) ScreenCapture.IndependentSourceChanged = true;
                    else outsideText = true;
                    await Until(() => statuses.Any(status => status.StartsWith(independent ? "3 translated blocks" : "1 translated blocks")), running);
                    if (independent)
                        Require(((Canvas)overlay.Content).Children.OfType<Border>()
                            .Any(border => border.Child is TextBlock text && text.Text.Replace("\r", "").Replace("\n", "") == "Read new"),
                            "A changed retained passage must release the retry cap, run fresh OCR, and replace its stale caption.");
                    else Require(SpatialOcr.RecognizeCalls == 4,
                        "New text outside frozen evidence must release the cap and trigger exactly one fresh scan.");
                    Console.WriteLine($"PASS: changed glyph rejects its passage (independent={independent}), retains captions with truthful status, caps container animation, then rescans changed lettering or new outside text.");
                }
            }
            finally
            {
                cancellation.Cancel();
                try { await running; } catch (OperationCanceledException) { }
                LocalTranslator.DeliverPassage = null;
                ScreenCapture.CaptureObserver = null;
                ScreenCapture.BackgroundProvider = null;
                ScreenCapture.BackgroundBounds = new Rectangle(10, 10, 12, 12);
                ScreenCapture.IndependentSourceChanged = false;
                SpatialOcr.FrameValidationEvidence = null;
                ScreenCapture.Marker = 1;
                overlay.Close();
            }
        }
    }

    // Session content assertions allow renderer-inserted wrapping without discarding word spaces.
    private static string CaptionText(TextBlock caption) => caption.Text.Replace("\r", "").Replace("\n", "");

    private static byte[][] RegionFingerprints(Bitmap bitmap, IReadOnlyList<TextRegion> regions)
    {
        var method = typeof(LiveTranslationSession).GetMethod("FingerprintRegions",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var output = (Array)method.Invoke(null, new object[] { bitmap, regions })!;
        return output.Cast<object>().Select(item => (byte[])item.GetType().GetProperty("Hash")!.GetValue(item)!).ToArray();
    }

    private static byte[] LegacyRegionFingerprint(Bitmap bitmap, Rectangle region)
    {
        var bounds = Rectangle.Intersect(new Rectangle(0, 0, bitmap.Width, bitmap.Height), region);
        if (bounds.Width <= 0 || bounds.Height <= 0) return SHA256.HashData(Array.Empty<byte>());
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var pixels = new byte[bounds.Width * bounds.Height * 4];
            for (int y = 0; y < bounds.Height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, (bounds.Y + y) * data.Stride + bounds.X * 4),
                    pixels, y * bounds.Width * 4, bounds.Width * 4);
            return SHA256.HashData(pixels);
        }
        finally { bitmap.UnlockBits(data); }
    }
    static async Task Until(Func<bool> ready, Task running)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!ready())
        {
            if (running.IsCompleted) { await running; throw new Exception("Session ended too early."); }
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Expected live-session state was not reached.");
            await Task.Delay(20);
        }
    }
    static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
    static bool BitmapReadable(Bitmap bitmap)
    {
        try { _ = bitmap.GetPixel(0, 0); return true; }
        catch (ArgumentException) { return false; }
        catch (ExternalException) { return false; }
    }
    static byte[] LegacyFingerprint(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[Math.Abs(data.Stride) * data.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            return SHA256.HashData(bytes);
        }
        finally { bitmap.UnlockBits(data); }
    }
    static bool NegativeStrideFingerprintMatches()
    {
        const int width = 7, height = 4, stride = width * 4;
        nint pixels = Marshal.AllocHGlobal(stride * height);
        try
        {
            using var positive = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            nint topRow = IntPtr.Add(pixels, stride * (height - 1));
            for (int y = 0; y < height; y++)
            {
                var row = new byte[stride];
                for (int x = 0; x < width; x++)
                {
                    Color color = Color.FromArgb(255, 20 + x * 9, 30 + y * 17, 40 + x + y);
                    positive.SetPixel(x, y, color);
                    int offset = x * 4;
                    row[offset] = color.B;
                    row[offset + 1] = color.G;
                    row[offset + 2] = color.R;
                    row[offset + 3] = color.A;
                }
                Marshal.Copy(row, 0, IntPtr.Add(topRow, -y * stride), stride);
            }
            using var negative = new Bitmap(width, height, -stride, PixelFormat.Format32bppArgb, topRow);
            var data = negative.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            bool signedStride;
            try { signedStride = data.Stride < 0; }
            finally { negative.UnlockBits(data); }
            return signedStride && LiveTranslationSession.Fingerprint(positive).AsSpan()
                .SequenceEqual(LiveTranslationSession.Fingerprint(negative));
        }
        finally { Marshal.FreeHGlobal(pixels); }
    }
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
}

namespace Tsuzuki.Local
{
    internal sealed class NavigationInputObserver : IDisposable
    {
        internal NavigationInputObserver() { }
        internal NavigationInputObserver(System.Windows.Interop.HwndSource source, Func<Rectangle?> getBounds,
            nint targetWindow, nint controlsWindow, nint overlayWindow) { }
        private bool _active;
        private bool _disposed;
        private long _generation;

        internal event Action? Navigation;
        internal event Action<bool>? Lift { add { } remove { } }
        internal event Action<bool>? Backlight { add { } remove { } }
        internal long Generation => Interlocked.Read(ref _generation);
        internal bool IsActive => _active;
        internal int RemainingQuietMilliseconds => _active ? 20 : 0;
        internal bool HasSubscribers => Navigation is not null;

        internal void SignalForTest()
        {
            if (_disposed) return;
            _active = true;
            Interlocked.Increment(ref _generation);
            Navigation?.Invoke();
        }

        internal void ReleaseForTest() => _active = false;

        public void Dispose()
        {
            _disposed = true;
            _active = false;
            Navigation = null;
        }
    }

    public sealed class LocalTranslator
    {
        public static Exception? Failure;
        public static TaskCompletionSource FailureGate = new();
        internal Action<bool>? Lost { get; set; }
        internal string[] Slow = [];
        internal int Starts, Restarts;
        internal void Restart() => Restarts++;
        internal IDisposable? Limit(int jobs) => null;
        public LocalTranslator() { }
        public LocalTranslator(string pythonPath, string workerPath, string modelPath) { }
        internal bool Disposed;
        public void Dispose() => Disposed = true;
        internal Func<CanonicalSourcePassage, string>? AccentTranslation;
        public Task<CanonicalTranslation> TranslateCanonicalAsync(CanonicalSourcePassage passage, string source,
            string target, CancellationToken token) => Task.FromResult(new CanonicalTranslation(passage, source, target,
                "test", "test", "test", "stop", AccentTranslation?.Invoke(passage) ?? passage.SourceText));
        public static TaskCompletionSource? WarmupGate;
        public static TaskCompletionSource? ProgressiveGate;
        public static TaskCompletionSource? FirstProgressDelivered;
        public static bool RejectFinalCaption;
        public static TaskCompletionSource? FailedProgressDelivered;
        public static TaskCompletionSource? ResumeAfterFailedProgress;
        public static TaskCompletionSource? RescanGate;
        public static TaskCompletionSource? RescanStarted;
        public static TaskCompletionSource? RescanProgressDelivered;
        public static TaskCompletionSource? RescanFinalGate;
        public static List<string> Requests { get; } = new();
        public static List<string[]> RequestBatches { get; } = new();
        private int _parallelism = 1;
        internal int Parallelism => _parallelism;
        public async Task StartAsync(CancellationToken token)
        {
            Starts++;
            if (WarmupGate is { } warmupGate) await warmupGate.Task.WaitAsync(token);
            _parallelism = 4;
        }
        private static async Task DeliverTextsAsync(string[] texts, Func<int, string, Task> progress, CancellationToken token)
        {
            Requests.AddRange(texts);
            RequestBatches.Add(texts);
            var translations = texts.Select(text => text.Contains('\n') ? string.Join(" ", text.Split('\n').Select(Fake))
                : Fake(text)).ToArray();
            static string Fake(string text) => RejectFinalCaption && text == "7-4" ? new string('W', 1000)
                : text.StartsWith("7-", StringComparison.Ordinal) ? $"Read {text[2..]}"
                : text switch {
                    "1" => "First translated caption", "2" => new string('W', 5000),
                    "3" => "Recovered caption", "5" => "Colored caption",
                    "8-A" => "Known A", "8-B" => "Known B", "8-B-new" => "New B", "8-C" => "New C",
                    "9-A" => "Progress 1", "9-B" => "Progress 2", "9-C" => "Progress 3",
                    "9-D" => "Progress 4", "9-E" => "Progress 5", _ => ""
                };
            if (texts.Any(text => text is "8-B" or "8-C") && RescanGate is { } rescanGate)
            {
                RescanStarted?.TrySetResult();
                await rescanGate.Task;
            }
            for (int index = 0; index < translations.Length; index++)
            {
                if (Failure is { } failure)
                {
                    await progress(index, "Earlier completed passage");
                    await FailureGate.Task.WaitAsync(token);
                    throw failure;
                }
                if (index == 1 && texts[0] == "7-0" && ResumeAfterFailedProgress is { } retryGate)
                {
                    await Task.Delay(120, token); // Pass the session's 100 ms progressive-render throttle.
                    // Below the per-caption limit, but with Read 0 exceeds the whole-render work budget.
                    await Task.Run(() => progress(index, new string('W', 1000)));
                    FailedProgressDelivered?.TrySetResult();
                    await retryGate.Task.WaitAsync(token);
                }
                await Task.Run(() => progress(index, translations[index]));
                if (texts[index] == "8-C")
                {
                    RescanProgressDelivered?.TrySetResult();
                    if (RescanFinalGate is { } finalGate) await finalGate.Task.WaitAsync(token);
                }
                if (index == 0 && texts.Any(text => text.StartsWith("7-", StringComparison.Ordinal)))
                {
                    FirstProgressDelivered?.TrySetResult();
                    if (ProgressiveGate is { } gate) await gate.Task.WaitAsync(token);
                }
            }
        }
        public static List<string[]> PassageBatches { get; } = new();
        public static CancellationToken LastToken;
        internal bool SeriesMatches(CanonicalSourcePassage passage, string? series) => series is null;
        public static Func<CanonicalPassageResult, Func<CanonicalPassageResult, Task>, Task>? DeliverPassage;
        private static Task Deliver(CanonicalPassageResult value, Func<CanonicalPassageResult, Task> progress)
            => DeliverPassage?.Invoke(value, progress) ?? progress(value);
        internal async Task<ImmutableArray<CanonicalPassageResult>> TranslatePassagesAsync(IReadOnlyList<TextRegion> regions,
            string source, string target, CancellationToken token,
            Func<CanonicalPassageResult, Task>? progress = null, IReadOnlyList<CanonicalPassageResult>? retained = null)
        {
            LastToken = token;
            var reusedResults = new List<CanonicalPassageResult>();
            var bindings = new List<CanonicalPassageBinding>();
            var bound = CanonicalPassages.Bind(regions, retained);
            PassageBatches.Add(bound.Select(binding => binding.Source.SourceText).ToArray());
            foreach (var binding in bound)
            {
                if (CanonicalPassages.Reuse(binding, retained, source, target) is not { } reused) { bindings.Add(binding); continue; }
                reusedResults.Add(reused);
                if (progress is not null) await Deliver(reused, progress);
            }
            var results = new CanonicalPassageResult?[bindings.Count];
            for (int offset = 0; offset < bindings.Count;)
            {
                int count = Math.Min(Math.Clamp(Parallelism, 1, 4), bindings.Count - offset), start = offset;
                await JoinAsync(bindings.Skip(start).Take(count).Select(binding => binding.Source).ToArray(),
                async (index, text) => {
                    if (string.IsNullOrWhiteSpace(text)) return;
                    var binding = bindings[start + index];
                    var value = new CanonicalPassageResult(new CanonicalTranslation(binding.Source, source, target,
                        "layout-hold", "canonical-passage-v5", "none", "stop", text),
                        binding.RegionIndices, binding.SourceOrders, binding.AssociationId);
                    results[start + index] = value;
                    if (progress is not null) await Deliver(value, progress);
                }, token);
                offset += count;
            }
            return reusedResults.Concat(results.OfType<CanonicalPassageResult>()).ToImmutableArray();
        }

        // The real client's rule: a passage two calls name is one job, a finished one is remembered, and jobs end when no call waits for them.
        private sealed class Job
        {
            internal readonly List<Func<string, Task>> Listeners = new();
            internal string? Text;
            internal Task Run = Task.CompletedTask;
            internal CancellationTokenSource Stop = null!;
        }
        private readonly Dictionary<string, Job> jobs = new();
        private async Task JoinAsync(CanonicalSourcePassage[] passages, Func<int, string, Task> progress, CancellationToken token)
        {
            var named = new List<(Job Job, Func<string, Task> Listener)>();
            var known = new List<Func<Task>>();
            lock (jobs)
            {
                var stop = new CancellationTokenSource();
                var started = new List<(Job Job, string Text)>();
                for (int index = 0; index < passages.Length; index++)
                {
                    int at = index;
                    Func<string, Task> listener = text => progress(at, text);
                    if (!jobs.TryGetValue(passages[at].SourceRevision, out var job))
                    {
                        jobs.Add(passages[at].SourceRevision, job = new Job { Stop = stop });
                        started.Add((job, passages[at].SourceText));
                    }
                    else if (job.Text is { } text) known.Add(() => listener(text));
                    job.Listeners.Add(listener);
                    named.Add((job, listener));
                }
                if (started.Count > 0)
                {
                    var run = RunAsync(started.ToArray(), stop.Token);
                    foreach (var (job, _) in started) job.Run = run;
                }
            }
            try
            {
                foreach (var deliver in known) await deliver();
                await Task.WhenAll(named.Select(item => item.Job.Run).Distinct()).WaitAsync(token);
            }
            finally
            {
                lock (jobs)
                {
                    foreach (var (job, listener) in named) job.Listeners.Remove(listener);
                    foreach (var batch in jobs.Where(item => !item.Value.Run.IsCompletedSuccessfully).GroupBy(item => item.Value.Stop).ToArray())
                        if (batch.All(item => item.Value.Listeners.Count == 0))
                        {
                            foreach (var item in batch) jobs.Remove(item.Key);
                            batch.Key.Cancel();
                        }
                }
            }
        }
        private async Task RunAsync((Job Job, string Text)[] started, CancellationToken stop)
        {
            await Task.Yield();
            await DeliverTextsAsync(started.Select(item => item.Text).ToArray(), async (index, text) => {
                Func<string, Task>[] listeners;
                lock (jobs) { started[index].Job.Text = text; listeners = started[index].Job.Listeners.ToArray(); }
                foreach (var listener in listeners) await listener(text);
            }, stop);
        }
    }
    public sealed record WorkerShutdown(string Outcome, bool ModelReleased = false,
        long? ReservedBytesBefore = null, long? ReservedBytesAfter = null, string? Failure = null, TimeSpan Elapsed = default);
    public sealed class SpatialOcr : IDisposable, IAsyncDisposable
    {
        public SpatialOcr(string? dataPath = null, string? pythonPath = null, string? workerPath = null,
            string? modelPath = null, ReadingSessionOptions? reading = null) => Reading = reading ?? ReadingSessionOptions.Fast;
        internal Func<IReadOnlyList<string>>? TitleCandidates { get; set; }
        internal static int[] UnsureLettering(IReadOnlyList<TextRegion> regions, IReadOnlyList<SourceStyleEvidence?> evidence) => Array.Empty<int>();
        internal Task<IReadOnlyList<TextRegion>> RecoverLetteringAsync(Bitmap bitmap, IReadOnlyList<TextRegion> regions,
            IReadOnlyList<SourceStyleEvidence?> evidence, int[] ordered, CancellationToken token) => Task.FromResult(regions);
        internal Action<bool>? Lost { get; set; }
        internal string[] Slow = [];
        internal int Restarts;
        internal void Restart() => Restarts++;
        internal static List<SpatialOcr> Warmed { get; } = new();
        internal static TaskCompletionSource? WarmupGate;
        public static int DisposeAsyncCalls, DisposeCalls;
        public ReadingSessionOptions Reading { get; init; } = ReadingSessionOptions.Fast;
        public WorkerShutdown? Shutdown { get; private set; }
        public static List<string[]> KnownRequests { get; } = new();
        public static int RecognizeCalls;
        public static Rectangle? FrameValidationEvidence;
        public static bool RedetectScrollRegion;
        public static bool ReorderMergedProgressiveReads;
        public static TaskCompletionSource? FirstProgressiveChunk;
        public static TaskCompletionSource? NextProgressiveChunk;
        public static TaskCompletionSource? SecondProgressiveChunk;
        public static TaskCompletionSource? ProgressiveFinal;
        public static Bitmap? LastBitmap;
        public static Rectangle[]? LastReadingScope;
        public static bool DeferredPatchScenario;
        public static int InpaintCalls;
        public static bool FreshOwnership;
        public static bool InputProof = true;
        public static int OwnershipMasksCreated;
        public static TaskCompletionSource? InpaintStarted, InpaintGate;
        public async Task WarmAsync(CancellationToken token)
        {
            Warmed.Add(this);
            if (WarmupGate is { } gate) await gate.Task.WaitAsync(token);
        }
        public Task<IReadOnlyList<TextRegion>> RecognizeAsync(Bitmap bitmap, string language, CancellationToken token)
            => Task.FromResult(Regions(bitmap));
        internal async Task<(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)> RecognizeTextFrameAsync(
            Bitmap bitmap, string language, CancellationToken token, IReadOnlyList<TextRegion> knownRegions,
            Func<IReadOnlyList<TextRegion>, Task>? progress = null, Rectangle[]? readingScope = null,
            (int Top, int Bottom)? chromeBands = null)
        {
            LastReadingScope = readingScope;
            if (!DeferredPatchScenario)
                return progress is null ? await RecognizeFrameAsync(bitmap, language, token, knownRegions)
                    : await RecognizeFrameProgressiveAsync(bitmap, language, token, knownRegions, progress);
            var result = await RecognizeFrameAsync(bitmap, language, token, knownRegions);
            TextRegion[] WithPatch(PatchState patch) => result.Regions.Select(region => region with {
                Bounds = new Rectangle(region.Bounds.X, region.Bounds.Y, 150, 60)
            }).Select(region => region with {
                Cover = RegionCover.Single(new CoverPart(new Rectangle(System.Drawing.Point.Empty, region.Bounds.Size),
                    Rectangle.Inflate(new Rectangle(System.Drawing.Point.Empty, region.Bounds.Size), 5, 5), patch))
            }).ToArray();
            if (progress is not null) await progress(WithPatch(new PatchState.Pending()));
            return (WithPatch(new PatchState.Missing(PatchFailure.Disabled)), result.HasOcrInputProof);
        }
        internal async Task<IReadOnlyList<TextRegion>> InpaintFrameAsync(Bitmap bitmap, IReadOnlyList<TextRegion> regions,
            CancellationToken token, IReadOnlySet<int>? unused = null)
        {
            Interlocked.Increment(ref InpaintCalls);
            if (!DeferredPatchScenario) return regions;
            InpaintStarted?.TrySetResult();
            if (InpaintGate is { } gate) await gate.Task.WaitAsync(token);
            return regions.Select(region => region with { Cover = new RegionCover(region.Cover.Parts.Select(part => {
                var lettering = part.Lettering;
                lettering.Offset(region.Bounds.Location);
                using var patch = new Bitmap(lettering.Width, lettering.Height, PixelFormat.Format32bppArgb);
                using (var paint = Graphics.FromImage(patch)) paint.Clear(Color.White);
                using var png = new System.IO.MemoryStream();
                patch.Save(png, ImageFormat.Png);
                using var reply = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
                    new { x = lettering.X, y = lettering.Y, png = Convert.ToBase64String(png.ToArray()) }));
                return part with { Patch = InpaintedArt.Accept(bitmap, lettering, reply.RootElement) };
            }).ToArray()) }).ToArray();
        }
        internal Task<(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)> RecognizeFrameAsync(Bitmap bitmap,
            string language, CancellationToken token, IReadOnlyList<TextRegion> knownRegions)
        {
            LastBitmap = bitmap;
            Interlocked.Increment(ref RecognizeCalls);
            KnownRequests.Add(knownRegions.Select(region => region.Text).ToArray());
            var regions = Regions(bitmap).Select(region => FrameValidationEvidence is { } evidence && region.Bounds.Top < 180
                ? region with { SourceEvidenceBounds = evidence } : region).ToArray();
            if (FreshOwnership) regions = regions.Select(region => {
                Interlocked.Increment(ref OwnershipMasksCreated);
                return region with { Ownership = new OwnershipMask(region.Bounds, new byte[region.Bounds.Width * region.Bounds.Height]) };
            }).ToArray();
            return Task.FromResult(((IReadOnlyList<TextRegion>)TextRegion.RetainVerifiedAssociations(regions, knownRegions), InputProof));
        }
        internal async Task<(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)> RecognizeFrameProgressiveAsync(
            Bitmap bitmap, string language, CancellationToken token, IReadOnlyList<TextRegion> knownRegions,
            Func<IReadOnlyList<TextRegion>, Task> progress)
        {
            LastBitmap = bitmap;
            if (ScreenCapture.Marker == 23)
            {
                // One column read twice: progress reports both reads, the final result merges them into one.
                TextRegion Read(string text, int x) => new(text, new Rectangle(x, 100, 85, 45), TextCompleteness: SourceCompleteness.Complete,
                    MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed);
                var reads = new[] { Read("7-A", 30), Read("7-B", 160), Read("7-B2", 170) };
                await progress(reads);
                return (ReorderMergedProgressiveReads ? new[] { reads[1], reads[0] } : reads.Take(2).ToArray(), true);
            }
            if (ScreenCapture.Marker is >= 10 and <= 20)
            {
                var incomplete = Regions(bitmap);
                await progress(incomplete);
                return (incomplete, true);
            }
            if (ScreenCapture.Marker != 9)
                return await RecognizeFrameAsync(bitmap, language, token, knownRegions);
            var regions = Enumerable.Range(0, 5)
                .Select(index => new TextRegion("", new Rectangle(30 + index * 115, 100, 85, 45), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
            await progress(regions);
            for (int index = 0; index < 4; index++) regions[index] = regions[index] with { Text = $"9-{(char)('A' + index)}" };
            await progress(regions);
            FirstProgressiveChunk?.TrySetResult();
            if (NextProgressiveChunk is { } next) await next.Task;   // a request in flight still reads its frame after a cancel
            regions[4] = regions[4] with { Text = "9-E" };
            await progress(regions);
            SecondProgressiveChunk?.TrySetResult();
            if (ProgressiveFinal is { } final) await final.Task.WaitAsync(token);
            return (regions, true);
        }
        private static IReadOnlyList<TextRegion> Regions(Bitmap bitmap)
            => ScreenCapture.Marker is >= 10 and <= 22 ? PassageRegions(ScreenCapture.Marker)                : ScreenCapture.Marker == 6 ? Array.Empty<TextRegion>()
                : ScreenCapture.Marker == 7
                    ? Enumerable.Range(0, 5).Select(i => new TextRegion($"7-{i}", new Rectangle(25 + i * 110, 100, 80, 40), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray()
                    : ScreenCapture.Marker == 8
                        ? (ScreenCapture.ScrollOffset == 0 ? Array.Empty<TextRegion>()
                            : new[] { new TextRegion("8-C", new Rectangle(420, 250, 80, 40), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) }).Concat(new[] {
                            new TextRegion("8-A", new Rectangle(50, 50 + ScreenCapture.ScrollOffset, 80, 40), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed),
                            new TextRegion(RedetectScrollRegion ? "8-B-new" : "8-B", new Rectangle(250, 120 + ScreenCapture.ScrollOffset, 80, 40), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)
                        }).ToArray()
                    : new[] { new TextRegion(bitmap.GetPixel(0, 0).R.ToString(),
                        new Rectangle(200, 100, ScreenCapture.Marker == 5 ? 40 : 150, 60), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) };
        private static TextRegion[] PassageRegions(int marker)
        {
            TextRegion Annotated(string text, Rectangle bounds, string? passage = null, int order = 0, int count = 1)
                => new(text, bounds, passage, order, count, SourceCompleteness.Complete, SourceCompleteness.Unknown,
                    PassageMembershipEvidence.SourceAnnotation, PassageMembershipConfidence.Confirmed);
            var first = Annotated(marker == 20 || ScreenCapture.SourceInk ? "7-2" : "7-0", new Rectangle(200, 100, 150, 60), "unresolved", 0, marker == 17 ? 17 : 2);
            var second = Annotated(marker == 11 ? "" : "7-1", new Rectangle(30, 100, 150, 60), "unresolved", marker == 18 ? 0 : 1, marker == 17 ? 17 : 2);
            var independent = Annotated(ScreenCapture.IndependentSourceChanged ? "7-new" : "3", new Rectangle(420, 200, 150, 60));
            if (marker == 12) { first = first with { ContainerCompleteness = SourceCompleteness.Incomplete }; second = second with { ContainerCompleteness = SourceCompleteness.Incomplete }; }
            if (marker == 13) first = first with { TextCompleteness = SourceCompleteness.Incomplete };
            if (marker == 14) first = first with { TextCompleteness = SourceCompleteness.Unknown };
            if (marker == 15) first = first with { MembershipConfidence = PassageMembershipConfidence.Unknown };
            if (marker == 16) independent = independent with { MembershipConfidence = PassageMembershipConfidence.Unknown };
            if (marker == 22)
            {
                double scale = ScreenCapture.ZoomScale;
                return new[] { first, second, independent }.Select(region => region with {
                    Bounds = new Rectangle((int)(region.Bounds.X*scale), (int)(region.Bounds.Y*scale), (int)(region.Bounds.Width*scale), (int)(region.Bounds.Height*scale)),
                    PassageId = region.PassageId is null ? null : $"zoom:{scale}",
                    SourceAssociationId = $"fresh-source-scale:{scale}" }).ToArray();
            }
            if (marker == 21)
            {
                first = first with { Bounds = new Rectangle(250, 50 + ScreenCapture.ScrollOffset, 80, 40) };
                second = second with { Bounds = new Rectangle(50, 360 + ScreenCapture.ScrollOffset, 80, 40) };
                independent = independent with { Bounds = new Rectangle(420, 200 + ScreenCapture.ScrollOffset, 80, 40) };
                return new[] { first, second, independent }.Where(region => region.Bounds.Top >= 0 && region.Bounds.Bottom <= 480).ToArray();
            }
            return marker is 10 or 16 ? new[] { first, independent } : new[] { first, second, independent };
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeAsyncCalls);
            Shutdown = new WorkerShutdown("unloaded");
            return ValueTask.CompletedTask;
        }
        public void Dispose() => Interlocked.Increment(ref DisposeCalls);
    }
    public static class ScreenCapture
    {
        public static Rectangle VirtualBounds => new(0, 0, 3840, 2160);
        public static bool ExcludeFromCapture(nint handle) => true;
        // TSUZUKI_SHOW_LONG_TEXT (screenshots only): a second, very long window title in front, to see how the picker trims it.
        public static IReadOnlyList<WindowTarget> ListWindows() => Environment.GetEnvironmentVariable("TSUZUKI_SHOW_LONG_TEXT") is { Length: > 0 }
            ? new[] { new WindowTarget(0x7FFF0002, "Chapter 41: The Long Way Back to the Village Beyond the Eastern Mountains (Part 2 of 3) - Reader"), new WindowTarget(0x7FFF0001, "Local manga source viewer") }
            : new[] { new WindowTarget(0x7FFF0001, "Local manga source viewer") };
        public static Rectangle? GetWindowBounds(nint handle) => VirtualBounds;
        public static string WindowTitle(nint handle) => "Test";
        internal sealed class Session : IDisposable
        {
            private bool _disposed;

            public Session() => Interlocked.Increment(ref SessionCreated);

            public Bitmap Capture(Rectangle bounds, CancellationToken token)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref CaptureCalls);
                Bitmap bitmap = ScreenCapture.Capture(bounds);
                try
                {
                    token.ThrowIfCancellationRequested();
                    CaptureObserver?.Invoke(bitmap);
                    return bitmap;
                }
                catch
                {
                    bitmap.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                Interlocked.Increment(ref SessionDisposed);
            }
        }

        public static int SessionCreated;
        public static int SessionDisposed;
        public static int CaptureCalls;
        public static int Marker;
        public static int ScrollOffset;
        public static double ZoomScale = 1;
        public static Func<int>? ScrollOffsetProvider;
        public static Func<bool>? ScrollCorruptionProvider;
        public static bool ScrollPaddingChanged;
        public static bool ScrollReplacementPage;
        public static bool ScrollRegionPixelChanged;
        public static Action<int, bool>? ScrollCaptured;
        public static int CaptureDelayMs;
        public static bool SourceInk;
        public static bool IndependentSourceChanged;
        public static Func<int>? MarkerProvider;
        public static Func<int>? BackgroundProvider;
        public static Rectangle BackgroundBounds = new(10, 10, 12, 12);
        public static TaskCompletionSource? CaptureGate;
        public static TaskCompletionSource? CaptureStarted;
        public static Action<Bitmap>? CaptureObserver;
        public static bool CapturedOffDispatcher;
        public static Bitmap Capture(Rectangle bounds)
        {
            int markerValue = MarkerProvider?.Invoke() ?? Marker;
            int scrollOffset = ScrollOffsetProvider?.Invoke() ?? ScrollOffset;
            CapturedOffDispatcher |= Application.Current is { } app && !app.Dispatcher.CheckAccess();
            CaptureStarted?.TrySetResult();
            CaptureGate?.Task.GetAwaiter().GetResult();
            if (CaptureDelayMs > 0) Thread.Sleep(CaptureDelayMs);
            var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            if (markerValue is 8 or 9 or 21 or 22)
            {
                var pixels = new byte[bitmap.Width * bitmap.Height * 4];
                var random = new Random(ScrollReplacementPage ? 43 : 17);
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    byte shade = random.Next(2) == 0 ? (byte)20 : (byte)235;
                    pixels[i] = pixels[i + 1] = pixels[i + 2] = shade;
                    pixels[i + 3] = 255;
                }
                var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                    ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try { Marshal.Copy(pixels, 0, data.Scan0, pixels.Length); }
                finally { bitmap.UnlockBits(data); }
                using (var drawing = Graphics.FromImage(bitmap))
                {
                    if (markerValue == 8)
                    {
                        drawing.FillRectangle(Brushes.White, 40, 40, 100, 60);
                        drawing.FillRectangle(Brushes.White, 240, 110, 100, 60);
                    }
                    else if (markerValue == 22)
                    {
                        drawing.FillRectangle(Brushes.White, 190, 90, 170, 80);
                        drawing.FillRectangle(Brushes.White, 20, 90, 170, 80);
                        drawing.FillRectangle(Brushes.White, 410, 190, 170, 80);
                    }
                    else if (markerValue == 21)
                    {
                        drawing.FillRectangle(Brushes.White, 240, 40, 100, 60);
                        drawing.FillRectangle(Brushes.White, 40, 350, 100, 60);
                        drawing.FillRectangle(Brushes.White, 410, 190, 100, 60);
                    }
                    else
                        for (int index = 0; index < 5; index++)
                            drawing.FillRectangle(Brushes.White, 24 + index * 115, 94, 97, 57);
                }
                if (markerValue == 22)
                {
                    var zoomed = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
                    using (var drawing = Graphics.FromImage(zoomed))
                    {
                        drawing.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                        drawing.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                        drawing.DrawImage(bitmap, new Rectangle(0, 0, (int)(bounds.Width*ZoomScale), (int)(bounds.Height*ZoomScale)));
                    }
                    bitmap.Dispose();
                    return zoomed;
                }
                if (scrollOffset == 0)
                {
                    if (ScrollRegionPixelChanged) bitmap.SetPixel(60, 55, Color.Red);
                    ScrollCaptured?.Invoke(scrollOffset, ScrollRegionPixelChanged);
                    return bitmap;
                }
                var scrolled = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
                using (var drawing = Graphics.FromImage(scrolled))
                {
                    drawing.Clear(Color.White);
                    drawing.DrawImageUnscaled(bitmap, 0, scrollOffset);
                    drawing.FillRectangle(Brushes.White, 410, 240, 100, 60);
                }
                if (ScrollCorruptionProvider?.Invoke() == true)
                    scrolled.SetPixel(60, 55 + scrollOffset, Color.Red);
                if (ScrollPaddingChanged)
                    scrolled.SetPixel(134, 55 + scrollOffset, Color.Blue);
                if (ScrollRegionPixelChanged)
                    scrolled.SetPixel(60, 55 + scrollOffset, Color.Red);
                ScrollCaptured?.Invoke(scrollOffset, ScrollRegionPixelChanged);
                bitmap.Dispose();
                return scrolled;
            }
            using (var drawing = Graphics.FromImage(bitmap))
            {
                drawing.Clear(markerValue == 5 ? Color.FromArgb(176, 32, 81) : Color.White);
                if (markerValue is 19 or 20) drawing.FillRectangle(markerValue == 19 ? Brushes.Red : Brushes.Blue, 0, 0, bounds.Width, 10);
                if (SourceInk) drawing.FillRectangle(Brushes.Black, 260, 120, 20, 20);
                if (IndependentSourceChanged) drawing.FillRectangle(Brushes.Black, 460, 220, 24, 24);
                if (markerValue == 5)
                    for (int x = 0; x < bounds.Width; x += 12)
                        drawing.FillRectangle(Brushes.Black, x, 0, 6, bounds.Height);
                if (BackgroundProvider is { } background)
                {
                    using var animation = new SolidBrush(Color.FromArgb(background(), 0, 0));
                    drawing.FillRectangle(animation, BackgroundBounds);
                }
                using var marker = new SolidBrush(Color.FromArgb(Math.Min(255, markerValue * 30), 0, 0));
                // Keep marker 7 inside its declared OCR region; adjacent artwork must remain protected.
                drawing.FillRectangle(marker, markerValue == 7 ? 180 : 210, 110, 12, 12);
            }
            bitmap.SetPixel(0, 0, Color.FromArgb(markerValue, 0, 0));
            bitmap.SetPixel(210, 110, Color.FromArgb(markerValue, 0, 0));
            return bitmap;
        }
    }
}
