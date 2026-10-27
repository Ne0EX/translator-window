using System;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckUncertainHeadingFallback()
    {
        const int width = 800, height = 600;
        var regions = new[] {
            new TextRegion("\u898b\u51fa\u3057", new Rectangle(610, 110, 30, 90)),
            new TextRegion("\u672c\u6587", new Rectangle(400, 180, 30, 200)),
            new TextRegion("\u672c\u6587", new Rectangle(300, 180, 30, 200)),
            new TextRegion("\u672c\u6587", new Rectangle(200, 180, 30, 200)) };
        regions = Array.ConvertAll(regions, region => region with {
            TextCompleteness = SourceCompleteness.Complete,
            MembershipEvidence = PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence = PassageMembershipConfidence.Confirmed });
        var evidence = new SourceStyleEvidence?[] { new(LetterHeight: 30), new(LetterHeight: 20),
            new(LetterHeight: 20), new(LetterHeight: 20) };
        var targets = new[] { "heading", "body", "body", "body" };
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
            with { AutoStyling = true };
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            byte shade = x >= 80 && x < 720 && y >= 60 && y < 560 ? (byte)255 : (byte)80;
            int at = (y * width + x) * 4;
            pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; pixels[at + 3] = 255;
        }
        foreach (var region in regions) for (int glyph = 0; glyph < 3; glyph++)
        {
            var bounds = region.Bounds; int top = bounds.Top + glyph * (bounds.Height / 3) + 3;
            for (int y = top; y < Math.Min(top + 14, bounds.Bottom); y++)
                for (int x = bounds.Left + 5; x < bounds.Right - 5; x++)
                { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
        }
        Require(SourceStyleCache.MeasureHeadingContext(pixels, width, height, regions, 0, evidence[0]!, 20).Heading,
            "The framed cue is present before container qualification.");
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        var reference = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var actual = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            var baseline = reference.PrepareCaptionStylesAsync(null, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(overlay.StyleRoleContainerChecks > 0 && actual.Evidence[0]?.Role == LetteringRole.Display
                && actual.Hierarchies[0] == baseline.Hierarchies[0] && actual.Profiles[0] == baseline.Profiles[0],
                "An unqualified container keeps the pre-context role treatment and profile.");
            (double Size, double X, double Y, double Width, double Height) Render(SubtitleOverlay layer, PreparedCaptionStyles prepared)
            {
                layer.RenderPrepared(new Rectangle(0, 0, width, height), regions, targets, SubtitleStyle.Overwrite,
                    prepared.Evidence, 6, frame, japaneseToThai: true, captionStyle: profile,
                    preparedCaptions: prepared, schedulePreparation: false);
                var caption = ((Canvas)layer.Content).Children.OfType<Border>().Single(item => item.Tag is int index && index == 0
                    && item.Child is TextBlock && item.Uid != "association-badge");
                return (((TextBlock)caption.Child).FontSize, Canvas.GetLeft(caption), Canvas.GetTop(caption), caption.Width, caption.Height);
            }
            Require(Render(overlay, actual) == Render(reference, baseline),
                "An uncertain framed cue preserves the pre-context caption font size and bounds.");
            var chapter = (TextRegion[])regions.Clone();
            chapter[0] = chapter[0] with { Text = "\u7b2c1\u8a71" };
            var confirmed = overlay.PrepareCaptionStylesAsync(frame, chapter, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(confirmed.Evidence[0] is { Role: LetteringRole.Heading, RoleCue: "chapter-heading" },
                "An explicit chapter remains a heading even when its container is uncertain.");
        }
        finally { overlay.Close(); reference.Close(); }
    }
}
