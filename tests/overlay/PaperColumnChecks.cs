using System;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void CheckPaperColumnOverlay()
    {
        const int width = 180, height = 260;
        var source = new Drawing.Rectangle(70, 40, 24, 180);
        var capture = new Drawing.Rectangle(0, 0, width, height);
        foreach (string scenario in new[] { "faint-fringe", "detached-ruby", "overlapping-ruby", "contaminated-edge", "neighbor" })
        {
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            void Paint(int x0, int y0, int w, int h, byte value)
            {
                for (int y = y0; y < y0 + h; y++) for (int x = x0; x < x0 + w; x++)
                    for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = value;
            }
            int rubyX = scenario == "overlapping-ruby" ? 93 : scenario == "contaminated-edge" ? 95 : 98;
            for (int y = 44; y < 210; y += 24)
            {
                Paint(69, y - 3, 24, 19, 249);
                Paint(75, y, 12, 12, 20);
                if (scenario != "faint-fringe") Paint(rubyX, y, 9, 12, 30);
            }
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
                    SourceCoverPlan? Plan, bool Complete, ResolvedCover Resolved, Drawing.Rectangle PaintBounds))result!;
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                    dc.DrawRectangle(cover.Patch, null, new Rect(cover.Bounds.X, cover.Bounds.Y, cover.Bounds.Width, cover.Bounds.Height));
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var output = new byte[pixels.Length]; bitmap.CopyPixels(output, width * 4, 0);
                for (int y = 41; y < 216; y++) for (int x = 69; x < (scenario == "faint-fringe" ? 94 : rubyX + 9); x++)
                {
                    int at = (y * width + x) * 4;
                    if (scenario == "neighbor" && neighbor.Contains(x, y))
                        Require(output[at + 3] == 0, "Neighbor lettering remains excluded from the cover.");
                    else
                        Require(output[at] == 255 && output[at + 1] == 255 && output[at + 2] == 255 && output[at + 3] == 255,
                            scenario + $": no ghost or interpolated smear at {x},{y}.");
                }
                Require(output[3] == 0, "The paper cover must remain bounded.");
                Console.WriteLine("PASS no-coverParts paper-column pixels: " + scenario);
            }
            finally { overlay.Close(); }
        }
    }
}
