using System;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void CheckBackgroundBudget()
    {
        // Many wrap alternatives, four Fast fallback covers and one overflow passage exhausted 32M samples
        // when margin discovery and TryRenderThaiMargin both scanned the same two 360x2088 margins.
        const int width = 3840, height = 2088;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            byte shade = x < 400 || x >= width - 400 ? (byte)112 : (byte)255;
            int at = (y * width + x) * 4;
            pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; pixels[at + 3] = 255;
        }
        var regions = Enumerable.Range(0, 33).Select(i => {
            var core = new Drawing.Rectangle(600 + i % 6 * 440, 100 + i / 6 * 320, 80, 180);
            var art = i >= 29 ? Drawing.Rectangle.Inflate(core, 40, 60) : core;
            for (int y = art.Top; y < art.Bottom; y++) for (int x = art.Left; x < art.Right; x++)
            {
                int at = (y * width + x) * 4;
                byte shade = i >= 29 && x == core.Left + 3 ? (byte)0 : (byte)(40 + (y - art.Top) / 2);
                pixels[at] = pixels[at + 1] = pixels[at + 2] = shade;
            }
            return new TextRegion("source", core, TextCompleteness: SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)
                { Cover = RegionCover.Single(new CoverPart(new(0, 0, core.Width, core.Height),
                    new(-5, -5, core.Width + 10, core.Height + 10), new PatchState.Missing(PatchFailure.Disabled))) };
        }).ToArray();
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), regions,
                regions.Select((_, i) => i == 32 ? string.Join(" ", Enumerable.Repeat("สวัสดี", 140)) : "วันนี้ก็ต้องทำให้สำเร็จแล้วล่ะ").ToArray(), SubtitleStyle.Overwrite, 6,
                frame, japaneseToThai: true, captionStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto))
                    with { AutoStyling = false });
            Require(overlay.Outcomes.Count == regions.Length
                && overlay.Outcomes.Count(o => o.CoverKind == "fallback-square") == 4
                && overlay.Outcomes.Count(o => o.Placement == "margin") == 1
                && overlay.Outcomes.Take(regions.Length - 1).All(o => o.Placement == "local"),
                "The dense Fast page must retain four fallback covers and render every passage, with only the long passage in the margin.");
            Require(((Canvas)overlay.Content).Children.OfType<Border>()
                    .Count(b => b.Child is TextBlock && b.Uid != "association-badge") == regions.Length,
                "Staying within the background budget must publish all captions, not discard them.");
            Console.WriteLine("PASS: 33-region Fast page with four fallback covers and one margin caption stays within the background budget.");
        }
        finally { overlay.Close(); }
    }
}
