using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckSourceBridgedRules()
    {
        const int width = 360, height = 340;
        var source = new Rectangle(110, 60, 24, 210);
        var caption = new Rectangle(50, 130, 144, 70);
        byte[] Grid()
        {
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            foreach (int x in new[] { 80, 160, 240 }) Paint(pixels, new Rectangle(x, 0, 2, height), 150);
            foreach (int y in new[] { 30, 100, 170, 240, 310 }) Paint(pixels, new Rectangle(0, y, width, 2), 150);
            Paint(pixels, source, 255);
            return pixels;
        }
        void Paint(byte[] pixels, Rectangle area, byte value)
        {
            for (int y = area.Top; y < area.Bottom; y++)
                for (int x = area.Left; x < area.Right; x++)
                {
                    int at = (y * width + x) * 4;
                    pixels[at] = pixels[at + 1] = pixels[at + 2] = value;
                }
        }
        bool Bridges(byte[] pixels, Rectangle origin, Rectangle candidate)
            => ReadablePlacement.SourceBridgesRule(pixels, width, height, origin, candidate, _ => { }, CancellationToken.None);

        var grid = Grid();
        Require(ReadablePlacement.RuleThrough(grid, width, height, new Rectangle(50, 130, 60, 70)),
            "The centered caption crosses a thin local rule on the original source's left flank.");
        Require(Bridges(grid, source, caption),
            "The original tall heading bridges matching gray grid rules on both flanks of its centered caption.");
        var shifted = caption; shifted.Offset(12, 0);
        Require(!Bridges(grid, source, shifted), "Source-rule evidence must never authorize an off-center caption.");
        Require(!Bridges(grid, new Rectangle(110, 120, 24, 30), new Rectangle(50, 100, 144, 70)),
            "A centered source confined to one grid cell has no source-spanning rule evidence.");
        var oneFlank = Grid();
        Paint(oneFlank, new Rectangle(source.Right, source.Top, caption.Right - source.Right, source.Height), 255);
        Require(!Bridges(oneFlank, source, caption), "One-sided linework must not establish a source-crossing rule.");
        var unaligned = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        Paint(unaligned, new Rectangle(caption.Left, 100, source.Left - caption.Left, 2), 150);
        Paint(unaligned, new Rectangle(source.Right, 170, caption.Right - source.Right, 2), 150);
        Require(!Bridges(unaligned, source, caption), "Rules on different rows do not prove a shared crossing.");

        var transposed = new byte[grid.Length];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                Array.Copy(grid, (y * width + x) * 4, transposed, (x * height + y) * 4, 4);
        Require(ReadablePlacement.SourceBridgesRule(transposed, height, width,
                new Rectangle(source.Top, source.Left, source.Height, source.Width),
                new Rectangle(caption.Top, caption.Left, caption.Height, caption.Width), _ => { }, CancellationToken.None),
            "The same geometric source evidence works for a horizontal heading across vertical rules.");

        var gutter = Grid();
        Paint(gutter, new Rectangle(64, 0, 28, height), 255);
        Paint(gutter, new Rectangle(64, 0, 4, height), 0);
        Paint(gutter, new Rectangle(88, 0, 4, height), 0);
        Require(!ReadablePlacement.PageArea(gutter, width, height, source).Contains(caption),
            "A genuine paired-rule white gutter still excludes the centered candidate from the source's page area.");

        var framed = Grid();
        Paint(framed, Rectangle.FromLTRB(100, 50, 144, 280), 255);
        foreach (var side in new[] { new Rectangle(100, 50, 44, 2), new Rectangle(100, 278, 44, 2),
                     new Rectangle(100, 50, 2, 230), new Rectangle(142, 50, 2, 230) }) Paint(framed, side, 0);
        var frame = ReadablePlacement.RectangleFrame(framed, width, height, Rectangle.Inflate(source, 3, 3), 16);
        Require(frame is not null && ReadablePlacement.IsGenuineFrame(framed, width, height, frame.Value, source, Array.Empty<Rectangle>()),
            "The enclosed note is classified as a genuine frame; the caller must abstain before requesting a source-rule exception.");

        int sampled = 0;
        Require(ReadablePlacement.SourceBridgesRule(grid, width, height, source, caption,
                count => sampled += count, CancellationToken.None) && sampled > 0,
            "Source-rule scanning is charged to the render's pixel work budget.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        bool stopped = false;
        try { ReadablePlacement.SourceBridgesRule(grid, width, height, source, caption, _ => { }, cancelled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        Require(stopped, "Source-rule scanning obeys render cancellation.");

    }
}
