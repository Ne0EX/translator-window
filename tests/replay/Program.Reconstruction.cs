using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    // Match the live handoff: prepare and render Fast covers before asking which patches are unused.
    private static (IReadOnlyList<TextRegion> Regions, int ReconstructionRegions) ReconstructAfterRender(
        Drawing.Bitmap bitmap, BitmapSource frame, IReadOnlyList<TextRegion> regions, IReadOnlyList<string> translations,
        IReadOnlyList<CanonicalPassageResult> canonical, ProcessingInput input, SpatialOcr ocr, CancellationToken token)
    {
        var overlay = new SubtitleOverlay { Opacity = 0, ShowInTaskbar = false };
        try
        {
            var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(
                _reading is not null || input.AutoStyle ? CaptionRole.Auto : CaptionRole.Dialogue))
                with { AutoStyling = ocr.Reading.AutoStyling };
            var prepared = RenderComplete(overlay, new Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height),
                regions, translations, SubtitleStyle.Overwrite, frame: frame,
                japaneseToThai: TextRegion.IsJapanese(input.SourceLanguage) && input.TargetLanguage == "th",
                captionStyle: profile, cancellationToken: token, canonicalPassages: canonical);
            var unused = overlay.UnusedInpainting(frame, regions, prepared, token);
            int count = ReconstructionRegionCount(regions, unused);
            _processingMeasurement?.Record("inpainting-gate", new { regions = regions.Count, unused = unused.Count });
            return (ocr.InpaintFrameAsync(bitmap, regions, token, unused).GetAwaiter().GetResult(), count);
        }
        finally { CloseReplayOverlay(overlay); }
    }

    // Report the same owner count as SpatialOcr's multipart/overlap gate, including terminal failures.
    private static int ReconstructionRegionCount(IReadOnlyList<TextRegion> regions, IReadOnlySet<int> unused)
    {
        var pending = regions.SelectMany((region, owner) => region.Cover.Parts.Select((part, index) =>
            (Region: region, Owner: owner, Part: part, Index: index)))
            .Where(item => !item.Region.KeepOriginal && !string.IsNullOrWhiteSpace(item.Region.Text)
                && (item.Part.Patch is PatchState.Pending or PatchState.Missing
                    || item.Part.Patch is PatchState.NotNeeded && !unused.Contains(item.Owner))).ToArray();
        Drawing.Rectangle Absolute(Drawing.Rectangle box, Drawing.Rectangle owner)
            => new(box.X + owner.X, box.Y + owner.Y, box.Width, box.Height);
        return pending.Where(item => !unused.Contains(item.Owner) || pending.Any(other =>
                (other.Owner != item.Owner || other.Index != item.Index)
                && Absolute(item.Part.Core, item.Region.Bounds).IntersectsWith(Absolute(other.Part.Core, other.Region.Bounds))))
            .Select(item => item.Owner).Distinct().Count();
    }
}
