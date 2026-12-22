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

internal static partial class Program
{
    private static bool _progressiveProcessing;

    // The app's own page order is the default. The step-by-step order is the control: it never runs the app's pass, so it
    // has no title grouping and no lettering recovery.
    private static bool AppOrder(string[] args)
    {
        bool stepByStep = args.Contains("--processing-step-by-step");
        Require(!stepByStep || !args.Contains("--processing-progressive"),
            "--processing-step-by-step (the control order) excludes --processing-progressive (the app's order, the default).");
        return !stepByStep;
    }

    // The app starts a pass on its dispatcher, so the pass resumes there after every await. This thread has no
    // synchronization context before PushFrame, and a pass started without one resumes on the thread pool.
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

    // Run the production progressive pipeline: sequential OCR-then-translation hides its queueing costs.
    private static (LiveTranslationSession.TranslatedFrame Frame, ReplayResult Rendered) ProcessProgressively(Drawing.Bitmap bitmap,
        ProcessingInput input, SpatialOcr ocr, LocalTranslator translator, CancellationToken token,
        Drawing.Bitmap? previous, ScrollAlignment.ChromeEvidence? chromeEvidence, string? pass = null,
        Action<string>? placementTrace = null, string? coverOnlyPath = null)
    {
        var overlay = new SubtitleOverlay { Opacity = 0, ShowInTaskbar = false, PlacementTrace = placementTrace };
        new WindowInteropHelper(overlay).EnsureHandle();
        var session = new LiveTranslationSession(translator, overlay, _ => { }, ocr);
        var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(
            _reading is not null || input.AutoStyle ? CaptionRole.Auto : CaptionRole.Dialogue))
            with { AutoStyling = ocr.Reading.AutoStyling };
        var bounds = new Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height);
        void Trace(string stage, object? data) => _processingMeasurement?.Record(stage, data);
        Trace("pipeline-profile", new { role = profile.Role.ToString(), autoStyling = profile.AutoStyling });
        _processingMeasurement?.Begin("progressive-pipeline");
        try
        {
            int artPreparationPasses = 0;
            async Task<LiveTranslationSession.TranslatedFrame?> CompleteAsync(Drawing.Bitmap? before, LiveTranslationSession.TranslatedFrame? shown)
            {
                var completed = await session.TranslateFrameAsync(bitmap, bounds, 0, input.SourceLanguage, input.TargetLanguage,
                    SubtitleStyle.Overwrite, 6, token, true, shown, true, 0, LiveTranslationSession.Fingerprint(bitmap),
                    Stopwatch.GetTimestamp(), _ => { }, _ => pass != "held",
                    translator.TranslateAsync(Array.Empty<string>(), input.SourceLanguage, input.TargetLanguage, token),
                    profile, Trace, before is null ? null : new Drawing.Bitmap(before),
                    chromeEvidence ?? new ScrollAlignment.ChromeEvidence());
                if (completed is null) return null;
                var prepared = completed.CaptionStyles;
                while (prepared is { PendingInpaint: true })
                {
                    token.ThrowIfCancellationRequested();
                    long preparationStarted = Stopwatch.GetTimestamp();
                    prepared = await overlay.PrepareCaptionStylesAsync(completed.Frame, completed.Regions,
                        SubtitleOverlay.CaptionTargets(completed.Regions, completed.Translations, completed.CanonicalPassages),
                        completed.PreparedStyles, profile, token, completed.Regions, prepared);
                    artPreparationPasses++;
                    Trace("final-art-preparation", new { milliseconds = Stopwatch.GetElapsedTime(preparationStarted).TotalMilliseconds,
                        pass = artPreparationPasses, pendingInpaint = prepared.PendingInpaint });
                }
                if (artPreparationPasses > 0 && prepared is not null)
                    prepared = await LiveTranslationSession.MapPreparedEmphasisAsync(prepared, completed.Regions,
                        completed.CanonicalPassages ?? Array.Empty<CanonicalPassageResult>(), translator,
                        input.SourceLanguage, input.TargetLanguage, token);
                return completed with { CaptionStyles = prepared };
            }
            LiveTranslationSession.TranslatedFrame Show(Drawing.Bitmap? before, LiveTranslationSession.TranslatedFrame? shown)
            {
                var page = RunOnDispatcher(overlay.Dispatcher, () => CompleteAsync(before, shown))
                    ?? throw new InvalidOperationException("Progressive replay produced no readable frame.");
                Require(page.CaptionStyles is { PendingInpaint: false } finalStyles
                    && finalStyles.Targets.SequenceEqual(SubtitleOverlay.CaptionTargets(page.Regions, page.Translations, page.CanonicalPassages)),
                    "The final progressive export requires completed art preparation for its exact caption targets.");
                long renderStart = Stopwatch.GetTimestamp();
                overlay.RenderPrepared(bounds, page.Regions, page.Translations, SubtitleStyle.Overwrite,
                    page.PreparedStyles, 6, page.Frame, input.SourceLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
                        && input.TargetLanguage == "th", captionStyle: profile, cancellationToken: token,
                    canonicalPassages: page.CanonicalPassages, preparedCaptions: page.CaptionStyles, schedulePreparation: false);
                overlay.ConfirmRender();
                Trace("render-final", new { milliseconds = Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds,
                    regions = page.Regions.Count, translated = page.TranslatedBlockCount,
                    pendingInpaint = page.CaptionStyles!.PendingInpaint, artPreparationPasses });
                return page;
            }
            var result = Show(previous, null);
            if (pass == "rescan") result = Show(bitmap, result);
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
            && SynchronizationContext.Current is DispatcherSynchronizationContext, "The pass must run on the dispatcher, also after an await.");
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
        Console.WriteLine("PASS dispatcher run: the pass resumes on the dispatcher; synchronous results and early or late failures end the pump; no models.");
    }
}
