using System.Collections.Generic;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void CloseReplayOverlay(SubtitleOverlay overlay)
    {
        overlay.Close();
        // The synchronous replay has no message loop to release WPF's queued PostContentRendered window reference.
        overlay.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    // Offline replays inspect the completed layout, including worker-side preparation.
    private static PreparedCaptionStyles RenderComplete(SubtitleOverlay overlay, Drawing.Rectangle captureBounds,
        IReadOnlyList<TextRegion> regions, IReadOnlyList<string> translations, SubtitleStyle style,
        int padding = 6, BitmapSource? frame = null, bool japaneseToThai = false,
        bool allowMissingTranslations = false, CaptionStyleProfile? captionStyle = null,
        CancellationToken cancellationToken = default, IReadOnlyList<CanonicalPassageResult>? canonicalPassages = null,
        bool reveal = false, LocalTranslator? emphasisTranslator = null, string source = "ja", string target = "th")
    {
        new WindowInteropHelper(overlay).EnsureHandle();
        var profile = captionStyle ?? CaptionStyles.ResolveInstalled(new CaptionStyleOptions());
        var evidence = overlay.PrepareStyleEvidenceAsync(frame, regions, profile.AutoStyling, cancellationToken).GetAwaiter().GetResult();
        var targets = SubtitleOverlay.CaptionTargets(regions, translations, canonicalPassages);
        var prepared = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, cancellationToken).GetAwaiter().GetResult();
        if (emphasisTranslator is not null && canonicalPassages is not null)
            prepared = LiveTranslationSession.MapPreparedEmphasisAsync(prepared, regions, canonicalPassages,
                emphasisTranslator, source, target, cancellationToken).GetAwaiter().GetResult();
        overlay.RenderPrepared(captureBounds, regions, translations, style, evidence, padding, frame,
            japaneseToThai, allowMissingTranslations, profile, cancellationToken, canonicalPassages, reveal, prepared);
        return prepared;
    }
}
