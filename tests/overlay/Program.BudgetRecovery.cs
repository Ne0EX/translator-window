using System;
using System.Collections.Immutable;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void CheckBudgetRecovery()
    {
        var bounds = new Drawing.Rectangle(0, 0, 1000, 700);
        var regions = Enumerable.Range(0, 3).Select(i => new TextRegion("source", new Drawing.Rectangle(60 + i * 300, 80, 220, 180),
            TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(bounds, regions, new[] { "First", new string('W', 1025), "Last" }, SubtitleStyle.Overlay);
            var canvas = (Canvas)overlay.Content;
            int[] Captions() => canvas.Children.OfType<Border>().Where(border => border.Child is TextBlock)
                .Select(border => (int)border.Tag).OrderBy(index => index).ToArray();
            Require(Captions().SequenceEqual(new[] { 0, 2 }) && overlay.Outcomes[1].Placement == "layout-failed",
                "Only the overlength caption is withheld, leaving the other captions and its original source visible.");
            Require(overlay.Outcomes[1].CoverReason == "caption-length",
                "The withheld caption must preserve its actual limit in exported outcome evidence.");

            regions[1] = regions[1] with { PassageId = "joined", PassageOrder = 0, PassageCount = 2 };
            regions[2] = regions[2] with { PassageId = "joined", PassageOrder = 1, PassageCount = 2 };
            overlay.Render(bounds, regions, new[] { "First", new string('W', 1025), "Last" }, SubtitleStyle.Overlay);
            Require(Captions().SequenceEqual(new[] { 0 }) && overlay.Outcomes.Skip(1).All(outcome => outcome.Placement == "layout-failed"),
                "A failed passage is withheld atomically, including its otherwise short companion caption.");
            Require(overlay.Outcomes.Skip(1).All(outcome => outcome.CoverReason == "caption-length"),
                "Every withheld passage member must preserve the limit that rejected its passage.");

            var canonicalSource = new CanonicalSourcePassage(ImmutableArray.Create("source", "source"), "budget-check");
            var canonical = new CanonicalPassageResult(new CanonicalTranslation(canonicalSource, "ja", "en", "test", "test",
                "none", "stop", new string('W', 1025)), ImmutableArray.Create(1, 2), ImmutableArray.Create(0, 1), "joined");
            overlay.Render(bounds, regions, new[] { "First", "", "" }, SubtitleStyle.Overlay, canonicalPassages: new[] { canonical });
            Require(Captions().SequenceEqual(new[] { 0 })
                && overlay.Outcomes.Skip(1).All(outcome => outcome.CoverReason == "caption-length")
                && overlay.CanonicalOutcomes.Single().Reason == "caption-length",
                "Canonical overlength rejection must preserve the same named limit for the passage and each member.");

            try
            {
                overlay.Render(bounds, regions, new[] { new string('W', 750), new string('W', 750), "Last" }, SubtitleStyle.Overlay);
                throw new Exception("The cumulative text-work limit must still reject the render.");
            }
            catch (SubtitleLayoutException failure)
            {
                Require(failure.Limit == "text-layout-work" && failure.RegionIndex is null,
                    "A global limit must name its cause without blaming whichever caption was visited last.");
                Require(Captions().SequenceEqual(new[] { 0 }), "A global limit must leave the last good layer available for session rollback.");
            }
            Console.WriteLine("PASS: caption failures retain other passages; global text-work failures preserve the last good layer.");
        }
        finally { overlay.Close(); }
        CheckMarginFailureRecovery();
        CheckLongWordInSmallLobe();
    }

    // A small lobe whose longest word is wider than its safe room: the text stays over its own lobe, on narrow lines,
    // and does not run across the opening into the neighbouring lobe.
    private static void CheckLongWordInSmallLobe()
    {
        const int width = 700, height = 520;
        var page = new DrawingVisual();
        using (var dc = page.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            var balloon = Geometry.Combine(new EllipseGeometry(new Point(450, 200), 200, 160), new EllipseGeometry(new Point(278, 340), 46, 80),
                GeometryCombineMode.Union, null);
            dc.DrawGeometry(null, new Pen(Brushes.Black, 3), balloon);
            foreach (var (left, top, count) in new[] { (470, 120, 6), (430, 120, 6), (268, 300, 3) })
                for (int at = 0; at < count; at++) dc.DrawRectangle(Brushes.Black, null, new Rect(left, top + at * 26, 20, 20));
        }
        var frame = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); frame.Render(page); frame.Freeze();
        var regions = new[] { new Drawing.Rectangle(430, 120, 60, 150), new Drawing.Rectangle(268, 300, 20, 72) }.Select((bounds, order) =>
            new TextRegion("本文", bounds, "joined", order, 2, SourceCompleteness.Complete, SourceCompleteness.Complete,
                PassageMembershipEvidence.ObservedContainerConnection, PassageMembershipConfidence.Confirmed, null,
                new Drawing.Rectangle(200, 40, 450, 395))
            { Cover = RegionCover.Single(new CoverPart(new(0, 0, bounds.Width, bounds.Height), new(0, 0, bounds.Width, bounds.Height), new PatchState.NotNeeded())) }).ToArray();
        const string Many = "แต่ถ้าเธอไม่มาที่นี่กับฉันในวันนี้ก็ไม่เป็นไรนะ เพราะเรายังมีเวลาอีกมาก และฉันจะรอเธอที่นี่ทุกวันจนกว่าจะได้พบกันอีก";
        foreach (string piece in new[] { "และคณะศิลปกรรมศาสตร์...", Many })
        {
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            try
            {
                overlay.Render(new Drawing.Rectangle(0, 0, width, height), regions, new[] { "มีคณะวิชาต่างๆ เช่น", piece },
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
                var caption = ((Canvas)overlay.Content).Children.OfType<Border>().Single(border => border.Child is TextBlock && Equals(border.Tag, 1));
                var text = (TextBlock)caption.Child;
                double scale = VisualTreeHelper.GetDpi(overlay).DpiScaleX, wide = caption.ActualWidth * scale, tall = caption.ActualHeight * scale;
                Console.WriteLine($"small lobe: {wide:n0}x{tall:n0} px size={text.FontSize} {overlay.Outcomes[1].Style} lines={text.Text.Split('\n').Length}");
                Require(overlay.Outcomes[1].Style.Contains("local-overflow") && text.FontSize == 12,
                    "The picture must reach the last placement of a small lobe, at the smallest size.");
                Require(wide <= 170 && tall <= 220, $"The text of a small lobe must keep near its lettering, neither one line nor one thin column: {wide:n0}x{tall:n0}");
            }
            finally { overlay.Close(); }
        }
    }

    private static void CheckMarginFailureRecovery()
    {
        const int width = 600, height = 400;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int at = (y * width + x) * 4;
                byte shade = x < 120 || x >= 480 ? (byte)112 : (byte)((x + y) % 2 == 0 ? 170 : 230);
                pixels[at] = pixels[at + 1] = pixels[at + 2] = shade;
                pixels[at + 3] = 255;
            }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var regions = new[] { new Drawing.Rectangle(330, 50, 20, 20), new Drawing.Rectangle(250, 120, 20, 20) }
            .Select(bounds => new TextRegion("source", bounds, TextCompleteness: SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
        string Translation(int repeats) => string.Join(" ", Enumerable.Repeat("\u0e2a\u0e27\u0e31\u0e2a\u0e14\u0e35", repeats));
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), regions,
                new[] { Translation(15), Translation(140) }, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            Require(overlay.Outcomes[0].Placement == "margin"
                && overlay.Outcomes[1] is { Placement: "layout-failed", CoverReason: "readable-placement" },
                "The earlier fitting margin caption must survive when the later caption cannot fit at any allowed size: "
                + string.Join("; ", overlay.Outcomes.Select(outcome => $"{outcome.Placement}/{outcome.CoverReason}")));
            Require(((Canvas)overlay.Content).Children.OfType<Border>().All(border => !Equals(border.Tag, 1)),
                "Retry must leave the rejected caption's source visible, without a borrowed cover or badge.");
            Console.WriteLine("PASS: an unfit later margin caption does not discard the earlier fitting caption.");
        }
        finally { overlay.Close(); }
    }
}
