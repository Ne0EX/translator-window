using System;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Threading;
using Tsuzuki.Local;
using Drawing = System.Drawing;
using EventLog = Tsuzuki.Local.EventLog;
using PageFrame = Tsuzuki.Local.LiveTranslationSession.TranslatedFrame;

internal static partial class Program
{
    // The app's capture loop runs on its dispatcher and resumes there after every await. Only the pass itself runs on the
    // thread pool. This thread has no synchronization context before PushFrame, and without one the steps around a pass
    // would resume on the thread pool too, where they may not touch the window.
    private static T RunOnDispatcher<T>(Dispatcher dispatcher, Func<Task<T>> pass)
    {
        var outer = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        Task<T> task;
        try { task = pass(); }
        finally { SynchronizationContext.SetSynchronizationContext(outer); }
        // The stop is queued on the dispatcher, so it also ends a pump that starts after the task is over.
        var pump = new DispatcherFrame();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => pump.Continue = false)),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        Dispatcher.PushFrame(pump);
        return task.GetAwaiter().GetResult();
    }

    // The app's own pass on the app's own view of the window. The page is drawn a last time from what the pass returns, as
    // the capture loop does.
    private static (PageFrame Frame, ReplayResult Rendered) ProcessPage(Drawing.Bitmap bitmap, ProcessingInput input, SpatialOcr ocr,
        LocalTranslator translator, CancellationToken token, Drawing.Bitmap? previous, ScrollAlignment.ChromeEvidence? chromeEvidence,
        ProcessingTrial? trial = null, Action<PageFrame?>? reached = null, Action<string>? placementTrace = null, string? coverOnlyPath = null)
    {
        var overlay = new SubtitleOverlay { Opacity = 0, ShowInTaskbar = false, PlacementTrace = placementTrace };
        new WindowInteropHelper(overlay).EnsureHandle();
        var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(
            _reading is not null || input.AutoStyle ? CaptionRole.Auto : CaptionRole.Dialogue))
            with { AutoStyling = ocr.Reading.AutoStyling };
        var bounds = new Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height);
        bool japaneseToThai = input.SourceLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase) && input.TargetLanguage == "th";
        int generation = 0;
        void Trace(string stage, object? data) => _processingMeasurement?.Record(stage, data);
        async Task<PageFrame?> PassAsync(Drawing.Bitmap image, Drawing.Bitmap? before, PageFrame? shown, CancellationToken passToken)
        {
            var page = new PagePass.Page(image, new Drawing.Rectangle(0, 0, image.Width, image.Height), generation, input.SourceLanguage,
                input.TargetLanguage, HideOriginals: true, Overwrite: true, Provisional: true,
                translator.StartAsync(passToken), CaptureMs: 0,
                LiveTranslationSession.Fingerprint(image), Stopwatch.GetTimestamp(), chromeEvidence ?? new ScrollAlignment.ChromeEvidence(),
                before is null ? null : new Drawing.Bitmap(before), shown);
            var trace = new PassTrace(generation, Trace);
            using var view = new OverlayPageView(overlay, _ => { }, () => generation, page, SubtitleStyle.Overwrite, 6, profile, trace) {
                Published = image == bitmap ? reached : null, Holds = _ => trial?.Pass != "held" };
            return await new PagePass(ocr, translator, view, page, trace).RunAsync(passToken);
        }
        void Draw(PageFrame page)
        {
            Require(page.CaptionStyles is { PendingInpaint: false } styles
                && styles.Targets.SequenceEqual(SubtitleOverlay.CaptionTargets(page.Regions, page.Translations, page.CanonicalPassages)),
                "The last draw requires completed art preparation for its exact caption targets.");
            long started = Stopwatch.GetTimestamp();
            overlay.RenderPrepared(bounds, page.Regions, page.Translations, SubtitleStyle.Overwrite, page.PreparedStyles, 6, page.Frame, japaneseToThai,
                allowMissingTranslations: page.UntranslatedBlocks.Length > 0, captionStyle: profile, cancellationToken: token,
                canonicalPassages: page.CanonicalPassages, preparedCaptions: page.CaptionStyles);
            overlay.ConfirmRender();
            Trace("render-final", new { milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                regions = page.Regions.Count, translated = page.TranslatedBlockCount });
        }
        // It stays in memory until the trial ends: a cancelled reader leaves its last callback behind, and that may still copy pixels.
        using var left = trial?.TurnFrom is { } leaving ? new Drawing.Bitmap(ViewPath(leaving)) : null;
        // The capture loop's page turn: the work on the page before is cancelled, and the next pass starts when it has stopped.
        async Task LeaveAsync(Drawing.Bitmap page, int afterMs)
        {
            using var turn = CancellationTokenSource.CreateLinkedTokenSource(token);
            var old = PassAsync(page, null, null, turn.Token);
            if (await Task.WhenAny(old, Task.Delay(afterMs, token)) == old)
            {
                await old;   // its own failure, if it has one
                throw new InvalidOperationException("The page to leave was finished before the turn: take a denser one or a shorter time.");
            }
            generation++; turn.Cancel();
            overlay.Clear();
            EventLog.Write("app", "trial.turn", new { afterMs });
            Trace("page-turn", new { afterMs });
            try { await old; } catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        async Task<PageFrame?> CompleteAsync()
        {
            if (left is not null) await LeaveAsync(left, trial!.TurnAfterMs);
            var first = await PassAsync(bitmap, previous, null, token);
            if (trial?.Pass != "rescan" || first is null) return first;
            Draw(first);
            reached?.Invoke(null);   // if the second look fails, the first one's state does not say how far it got
            generation++;
            return await PassAsync(bitmap, bitmap, first, token);
        }
        Trace("pipeline-profile", new { role = profile.Role.ToString(), autoStyling = profile.AutoStyling });
        _processingMeasurement?.Begin("progressive-pipeline");
        try
        {
            var result = RunOnDispatcher(overlay.Dispatcher, CompleteAsync)
                ?? throw new InvalidOperationException("The pass found nothing readable on the page.");
            Draw(result);
            _processingMeasurement?.End("progressive-pipeline", true);
            var fixture = new ReplayCase(input.Id, "complete-processing", bitmap.Width, bitmap.Height, input.Dpi,
                input.Zoom, input.SourceLanguage, input.TargetLanguage, "local-capture",
                result.Regions.Select((region, index) => new RegionFixture(index.ToString(), Box.From(region.Bounds),
                    region.Text, result.Translations[index])).ToArray(), Array.Empty<ContainerFixture>(),
                Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>());
            overlay.UpdateLayout();
            var transform = HwndSource.FromHwnd(new WindowInteropHelper(overlay).Handle)!.CompositionTarget!.TransformFromDevice;
            var visuals = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            var items = visuals.Select(border => SceneItem.From(border, fixture, bounds,
                System.Windows.Forms.SystemInformation.VirtualScreen, transform)).ToArray();
            if (coverOnlyPath is not null)
            {
                var covers = Enumerable.Range(0, items.Length).Where(index => items[index].Kind == "cover").ToArray();
                SavePng(RenderCapturedView(result.Frame!, covers.Select(index => visuals[index]).ToArray(),
                    covers.Select(index => items[index]).ToArray(), bitmap.Width, bitmap.Height), coverOnlyPath);
            }
            var rendered = RenderCapturedView(result.Frame!, visuals, items, bitmap.Width, bitmap.Height);
            return (result, new ReplayResult(items, Convert.ToHexString(SHA256.HashData(Pixels(rendered))),
                rendered, overlay.Outcomes.ToArray(), PreparedStyling: result.CaptionStyles?.Export(result.Regions)));
        }
        catch { _processingMeasurement?.End("progressive-pipeline", false); throw; }
        finally { overlay.Close(); }
    }

    private static void VerifyDispatcherRun()
    {
        const string Failure = "intentional pass failure";
        var dispatcher = Dispatcher.CurrentDispatcher;
        var outer = SynchronizationContext.Current;
        int thread = Environment.CurrentManagedThreadId;
        void RequireDispatcher() => Require(Environment.CurrentManagedThreadId == thread
            && SynchronizationContext.Current is DispatcherSynchronizationContext, "The steps around a pass must run on the dispatcher, also after an await.");
        async Task<int> Pass(bool fails)
        {
            RequireDispatcher();
            await Task.Yield();
            RequireDispatcher();
            await Task.Delay(1);
            RequireDispatcher();
            return fails ? throw new InvalidOperationException(Failure) : 1;
        }
        Require(RunOnDispatcher(dispatcher, () => Pass(false)) == 1 && RunOnDispatcher(dispatcher, () => Task.FromResult(2)) == 2,
            "A pass must return its result, also when it is over before the pump starts.");
        foreach (var failing in new Func<Task<int>>[] { () => Pass(true),
            () => Task.FromException<int>(new InvalidOperationException(Failure)), () => throw new InvalidOperationException(Failure) })
        {
            string? caught = null;
            try { RunOnDispatcher(dispatcher, failing); } catch (InvalidOperationException error) { caught = error.Message; }
            Require(caught == Failure, "A failed pass must end the pump and keep its own error.");
        }
        Require(ReferenceEquals(SynchronizationContext.Current, outer), "The context from before the pass must come back.");
        Console.WriteLine("PASS dispatcher run: the steps around a pass resume on the dispatcher; synchronous results and early or late failures end the pump; no models.");
    }
}
