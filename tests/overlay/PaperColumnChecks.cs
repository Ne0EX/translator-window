using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    // Black text on paper whose last letters stand on black art: the box's mean is light, the letters are lost without an outline.
    private static void CheckRowEndOverDarkArt()
    {
        const int width = 240, height = 80;
        var method = typeof(SubtitleOverlay).GetMethod("EnsureReadable", BindingFlags.NonPublic | BindingFlags.Static)!;
        Func<int, Drawing.Rectangle, bool> automatic = (_, _) => true;
        var text = new OutlinedTextBlock { Text = "ของฉันเองค่ะ", FontFamily = new FontFamily("Leelawadee UI"), FontSize = 32, Foreground = Brushes.Black,
            TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var border = new Border { Tag = 0, Uid = "caption-paper", Background = Brushes.Transparent, Child = text };
        var visuals = new List<(Border Border, Drawing.Rectangle Bounds)> { (border, new Drawing.Rectangle(0, 0, width, height)) };
        // The dark art under the row's end, in the corner beyond every letter, and gone.
        foreach (var (left, top, crosses) in new[] { (175, 0, true), (225, 60, false), (width, 0, false) })
        {
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            for (int y = top; y < height; y++) for (int x = left; x < width; x++)
                for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = 0;
            method.Invoke(null, new object[] { visuals, pixels, new Drawing.Rectangle(0, 0, width, height), 1d, 1d, automatic, default(System.Threading.CancellationToken) });
            Require(text.StrokeWidth > 0 == crosses && (!crosses || text.Stroke is SolidColorBrush { Color: var edge } && edge == Colors.White)
                && text.Foreground is SolidColorBrush { Color: var ink } && ink == Colors.Black,
                $"Art from {left},{top}: only a row that crosses it gets a white outline, got {text.Stroke} {text.StrokeWidth}.");
        }
        Console.WriteLine("PASS paper captions: a row that ends on dark art is outlined; text clear of it is not.");
    }

    private static void CheckPaperColumnOverlay()
    {
        const int width = 180, height = 260;
        var source = new Drawing.Rectangle(70, 40, 24, 180);
        var capture = new Drawing.Rectangle(0, 0, width, height);
        foreach (string scenario in new[] { "connected-ruby", "lateral-ruby", "exterior-fringe", "sampled-shortcut", "faint-fringe", "detached-ruby", "overlapping-ruby", "contaminated-edge", "neighbor" })
        {
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            void Paint(int x0, int y0, int w, int h, byte value)
            {
                for (int y = y0; y < y0 + h; y++) for (int x = x0; x < x0 + w; x++)
                    for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = value;
            }
            int rubyX = scenario is "overlapping-ruby" or "connected-ruby" ? 93 : scenario == "lateral-ruby" ? 102 : scenario == "contaminated-edge" ? 95 : 98;
            for (int y = 44; y < 210; y += 24)
            {
                Paint(69, y - 3, 24, 19, 249);
                Paint(75, y, 12, 12, 20);
                if (scenario != "faint-fringe") Paint(rubyX, y, 9, 12, 30);
            }
            if (scenario == "connected-ruby") Paint(93, 80, 9, 40, 30);
            if (scenario == "lateral-ruby") Paint(102, 80, 9, 12, 30);
            if (scenario == "exterior-fringe") Paint(65, 80, 12, 12, 243);
            if (scenario == "sampled-shortcut") Paint(98, 44, 9, 168, 255);
            var neighbor = new Drawing.Rectangle(98, 44, 9, 12);
            var sources = scenario == "neighbor" ? new[] { source, neighbor } : new[] { source };
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            frame.Freeze();
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            try
            {
                var method = typeof(SubtitleOverlay).GetMethod("SourceCoverForFrame", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var result = method.Invoke(overlay, new object?[] { new TextRegion("ordinary", source), source,
                    Drawing.Rectangle.Inflate(source, 4, 4), capture, pixels, frame, sources,
                    new DisplayLettering?[sources.Length], new DisplayLettering?[sources.Length],
                    Activator.CreateInstance(typeof(SubtitleOverlay).GetNestedType("RenderWorkBudget", BindingFlags.NonPublic)!,
                        new object[] { (long)width * height, sources.Length }), default(System.Threading.CancellationToken), null, null, null, null });
                Require(result is not null, scenario + ": native OCR must produce a cover without worker parts.");
                var cover = ((Brush Patch, Drawing.Rectangle Bounds, Brush Caption, Color Background,
                    SourceCoverPlan? Plan, bool Complete, ResolvedCover Resolved, Drawing.Rectangle PaintBounds, bool ClosedContainer))result!;
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                    dc.DrawRectangle(cover.Patch, null, new Rect(cover.Bounds.X, cover.Bounds.Y, cover.Bounds.Width, cover.Bounds.Height));
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var output = new byte[pixels.Length]; bitmap.CopyPixels(output, width * 4, 0);
                for (int y = 41; y < 216; y++) for (int x = 69; x < (scenario is "faint-fringe" or "sampled-shortcut" ? 94 : rubyX + 9); x++)
                {
                    int at = (y * width + x) * 4;
                    if (scenario == "neighbor" && neighbor.Contains(x, y))
                        Require(output[at + 3] == 0, "Neighbor lettering remains excluded from the cover.");
                    else if (scenario == "lateral-ruby" && output[at + 3] == 0)
                        Require(pixels[at] == 255 && pixels[at + 1] == 255 && pixels[at + 2] == 255,
                            "Transparent padding beyond the caption area may expose only unchanged white paper.");
                    else
                        Require(output[at] == 255 && output[at + 1] == 255 && output[at + 2] == 255 && output[at + 3] == 255,
                            scenario + $": no ghost or interpolated smear at {x},{y}.");
                }
                if (scenario == "connected-ruby" || scenario == "lateral-ruby" || scenario == "exterior-fringe")
                {
                    int x = scenario == "connected-ruby" ? 100 : scenario == "lateral-ruby" ? 110 : 65;
                    Require(output[(85 * width + x) * 4] == 255, scenario + ": composed cover must erase the complete owned extent.");
                }
                Require(output[3] == 0, "The paper cover must remain bounded.");
                if (scenario != "neighbor")
                {
                    overlay.Render(capture, new[] { new TextRegion("ordinary", source,
                        TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                        MembershipConfidence: PassageMembershipConfidence.Confirmed) }, new[] { "\u0e41\u0e1a\u0e1a\u0e19\u0e31\u0e49\u0e19\u0e40\u0e2b\u0e23\u0e2d" },
                        SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
                    var children = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                    var caption = children.Single(child => child.Child is TextBlock && child.Uid != "association-badge");
                    var text = (TextBlock)caption.Child;
                    Require(!children.Any(child => child.Uid == "association-badge"), scenario + ": keep source association on-page.");
                    Require(text.FontSize >= 16 && caption.Width >= 80 && text.Text.Split('\n').Select(line => line.Trim()).SequenceEqual(new[] { "\u0e41\u0e1a\u0e1a\u0e19\u0e31\u0e49\u0e19", "\u0e40\u0e2b\u0e23\u0e2d" }),
                        scenario + $": clean paper must retain practical caption size/width/breaks: {text.FontSize}, {caption.Width}, {text.Text}.");
                    Require(Canvas.GetLeft(caption) >= 0 && Canvas.GetTop(caption) >= 0
                        && Canvas.GetLeft(caption) + caption.Width <= width && Canvas.GetTop(caption) + caption.Height <= height,
                        scenario + ": the composed caption stays in-page.");
                }
                Console.WriteLine("PASS no-coverParts paper-column pixels: " + scenario);
            }
            finally { overlay.Close(); }
        }
    }
}
