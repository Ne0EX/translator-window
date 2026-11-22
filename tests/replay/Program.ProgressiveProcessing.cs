using System;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Threading;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static bool _progressiveProcessing;

    // Run the production progressive pipeline: sequential OCR-then-translation hides its queueing costs.
    private static (LiveTranslationSession.TranslatedFrame Frame, ReplayResult Rendered) ProcessProgressively(Drawing.Bitmap bitmap,
        ProcessingInput input, SpatialOcr ocr, LocalTranslator translator, CancellationToken token,
        Drawing.Bitmap? previous, ScrollAlignment.ChromeEvidence? chromeEvidence,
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
            async Task<LiveTranslationSession.TranslatedFrame?> CompleteAsync()
            {
                var completed = await session.TranslateFrameAsync(bitmap, bounds, 0, input.SourceLanguage, input.TargetLanguage,
                    SubtitleStyle.Overwrite, 6, token, true, null, true, 0, LiveTranslationSession.Fingerprint(bitmap),
                    Stopwatch.GetTimestamp(), _ => { }, _ => true,
                    translator.TranslateAsync(Array.Empty<string>(), input.SourceLanguage, input.TargetLanguage, token),
                    profile, Trace, previous is null ? null : new Drawing.Bitmap(previous),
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
            var task = CompleteAsync();
            var pump = new DispatcherFrame();
            _ = task.ContinueWith(_ => overlay.Dispatcher.BeginInvoke(new Action(() => pump.Continue = false)),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            Dispatcher.PushFrame(pump);
            var result = task.GetAwaiter().GetResult() ?? throw new InvalidOperationException("Progressive replay produced no readable frame.");
            Require(result.CaptionStyles is { PendingInpaint: false } finalStyles
                && finalStyles.Targets.SequenceEqual(SubtitleOverlay.CaptionTargets(result.Regions, result.Translations, result.CanonicalPassages)),
                "The final progressive export requires completed art preparation for its exact caption targets.");
            long renderStart = Stopwatch.GetTimestamp();
            overlay.RenderPrepared(bounds, result.Regions, result.Translations, SubtitleStyle.Overwrite,
                result.PreparedStyles, 6, result.Frame, input.SourceLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
                    && input.TargetLanguage == "th", captionStyle: profile, cancellationToken: token,
                canonicalPassages: result.CanonicalPassages, preparedCaptions: result.CaptionStyles, schedulePreparation: false);
            overlay.ConfirmRender();
            Trace("render-final", new { milliseconds = Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds,
                regions = result.Regions.Count, translated = result.TranslatedBlockCount,
                pendingInpaint = result.CaptionStyles!.PendingInpaint, artPreparationPasses });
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
}
