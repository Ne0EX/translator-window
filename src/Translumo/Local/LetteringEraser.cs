using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using Color = System.Windows.Media.Color;

namespace Translumo.Local;

// Lettering over artwork, tone or gradients: the background under the text is rebuilt from the surrounding ring, only the
// pixels that differ from it (the lettering and its outline) are replaced, and the lettering's own fill and outline colors
// are read back so the translation can be lettered the same way. Coordinates are capture-local.
// FlatBackground: the ring is plain paper, where the paper-style analysis already applies and its "unknown" stands.
internal sealed record ErasedLettering(Rectangle Bounds, byte[] Patch, Color Fill, Color? Outline, Color Background, bool FlatBackground);

internal static class LetteringEraser
{
    internal const int MaxPixels = 600_000;

    internal static ErasedLettering? Erase(byte[] pixels, int width, int height, Rectangle text, CancellationToken token)
    {
        int margin = Math.Max(3, Math.Min(text.Width, text.Height) / 10);
        var bounds = Rectangle.Intersect(Rectangle.Inflate(text, margin, margin), new Rectangle(1, 1, width - 2, height - 2));
        if (bounds.Width < 6 || bounds.Height < 6 || (long)bounds.Width * bounds.Height > MaxPixels) return null;
        int w = bounds.Width, h = bounds.Height;
        int At(int x, int y) => (y * width + x) * 4;

        // Each edge is the median of a 3-pixel band just outside the box, then median-smoothed along the edge so a stroke
        // crossing the edge does not leak into the reconstruction.
        double[,] Edge(int count, Func<int, int, (int X, int Y)> position)
        {
            var values = new double[count, 3];
            var band = new List<int>[3] { new(), new(), new() };
            for (int i = 0; i < count; i++)
            {
                for (int c = 0; c < 3; c++) band[c].Clear();
                for (int d = 1; d <= 3; d++)
                {
                    var (x, y) = position(i, d);
                    x = Math.Clamp(x, 0, width - 1); y = Math.Clamp(y, 0, height - 1);
                    int at = At(x, y);
                    for (int c = 0; c < 3; c++) band[c].Add(pixels[at + c]);
                }
                for (int c = 0; c < 3; c++) { band[c].Sort(); values[i, c] = band[c][1]; }
            }
            var smoothed = new double[count, 3];
            var window = new List<double>(31);
            for (int i = 0; i < count; i++)
                for (int c = 0; c < 3; c++)
                {
                    window.Clear();
                    for (int j = Math.Max(0, i - 15); j <= Math.Min(count - 1, i + 15); j++) window.Add(values[j, c]);
                    window.Sort();
                    smoothed[i, c] = window[window.Count / 2];
                }
            return smoothed;
        }
        var top = Edge(w, (i, d) => (bounds.Left + i, bounds.Top - d));
        var bottom = Edge(w, (i, d) => (bounds.Left + i, bounds.Bottom - 1 + d));
        var left = Edge(h, (i, d) => (bounds.Left - d, bounds.Top + i));
        var right = Edge(h, (i, d) => (bounds.Right - 1 + d, bounds.Top + i));
        token.ThrowIfCancellationRequested();

        // Paper: when most of the ring is one color, a panel border or a stroke along an edge must not tint the rebuild.
        var ring = new List<(double B, double G, double R)>(2 * (w + h));
        for (int x = 0; x < w; x++) { ring.Add((top[x, 0], top[x, 1], top[x, 2])); ring.Add((bottom[x, 0], bottom[x, 1], bottom[x, 2])); }
        for (int y = 0; y < h; y++) { ring.Add((left[y, 0], left[y, 1], left[y, 2])); ring.Add((right[y, 0], right[y, 1], right[y, 2])); }
        double Median(Func<(double B, double G, double R), double> channel)
        { var values = ring.ConvertAll(item => channel(item)); values.Sort(); return values[values.Count / 2]; }
        var paper = (B: Median(item => item.B), G: Median(item => item.G), R: Median(item => item.R));
        bool flat = ring.FindAll(item => Math.Max(Math.Abs(item.B - paper.B), Math.Max(Math.Abs(item.G - paper.G), Math.Abs(item.R - paper.R))) <= 24)
            .Count >= ring.Count * 0.6;
        var background = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (flat)
                {
                    int flatAt = (y * w + x) * 3;
                    background[flatAt] = (byte)paper.B; background[flatAt + 1] = (byte)paper.G; background[flatAt + 2] = (byte)paper.R;
                    continue;
                }
                double u = w == 1 ? 0 : x / (double)(w - 1), v = h == 1 ? 0 : y / (double)(h - 1);
                for (int c = 0; c < 3; c++)
                {
                    // Coons patch: blend the four edges, minus the bilinear corner term.
                    double value = (1 - v) * top[x, c] + v * bottom[x, c] + (1 - u) * left[y, c] + u * right[y, c]
                        - ((1 - u) * (1 - v) * top[0, c] + u * (1 - v) * top[w - 1, c]
                           + (1 - u) * v * bottom[0, c] + u * v * bottom[w - 1, c]);
                    background[(y * w + x) * 3 + c] = (byte)Math.Clamp(Math.Round(value), 0, 255);
                }
            }

        double Luma(byte b, byte g, byte r) => 0.299 * r + 0.587 * g + 0.114 * b;
        var ink = new sbyte[w * h]; // -1 darker than the background, +1 lighter, 0 background
        int inkCount = 0;
        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) token.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                int at = At(bounds.Left + x, bounds.Top + y), bg = (y * w + x) * 3;
                int distance = Math.Max(Math.Abs(pixels[at] - background[bg]), Math.Max(Math.Abs(pixels[at + 1] - background[bg + 1]),
                    Math.Abs(pixels[at + 2] - background[bg + 2])));
                if (distance < 40) continue;
                ink[y * w + x] = (sbyte)(Luma(pixels[at], pixels[at + 1], pixels[at + 2])
                    < Luma(background[bg], background[bg + 1], background[bg + 2]) ? -1 : 1);
                inkCount++;
            }
        }
        // Ink connected to the box edge runs past the lettering (a balloon outline, a panel border, art): keep it.
        var edgeQueue = new Queue<int>();
        void Release(int i) { if (ink[i] != 0) { ink[i] = 0; inkCount--; edgeQueue.Enqueue(i); } }
        for (int x = 0; x < w; x++) { Release(x); Release((h - 1) * w + x); }
        for (int y = 0; y < h; y++) { Release(y * w); Release(y * w + w - 1); }
        while (edgeQueue.Count > 0)
        {
            int i = edgeQueue.Dequeue(), x = i % w, y = i / w;
            if (x > 0) Release(i - 1); if (x + 1 < w) Release(i + 1);
            if (y > 0) Release(i - w); if (y + 1 < h) Release(i + w);
        }
        // Mostly "ink" means the rebuild does not describe this background; leave it to the established covers.
        if (inkCount < 12 || inkCount > w * h * 0.55) return null;

        // The outline is the ink that meets the background; the other ink is the fill. Single-ink lettering has no outline.
        long darkCount = 0, lightCount = 0, darkEdge = 0, lightEdge = 0;
        long[] backgroundSum = new long[3];
        var darkPixels = new List<(double Luma, int At)>(); var lightPixels = new List<(double Luma, int At)>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x, at = At(bounds.Left + x, bounds.Top + y);
                for (int c = 0; c < 3; c++) backgroundSum[c] += background[i * 3 + c];
                if (ink[i] == 0) continue;
                bool edge = x > 0 && ink[i - 1] == 0 || x + 1 < w && ink[i + 1] == 0 || y > 0 && ink[i - w] == 0 || y + 1 < h && ink[i + w] == 0;
                (ink[i] < 0 ? darkPixels : lightPixels).Add((Luma(pixels[at], pixels[at + 1], pixels[at + 2]), at));
                if (ink[i] < 0) { darkCount++; if (edge) darkEdge++; } else { lightCount++; if (edge) lightEdge++; }
            }
        Color Mean(long[] sum, long count) => Color.FromRgb((byte)(sum[2] / count), (byte)(sum[1] / count), (byte)(sum[0] / count));
        // The ink's own color is its most extreme third; antialiased edges blend toward the background.
        Color Core(List<(double Luma, int At)> values, bool dark)
        {
            values.Sort((a, b) => dark ? a.Luma.CompareTo(b.Luma) : b.Luma.CompareTo(a.Luma));
            int take = Math.Max(1, values.Count / 3);
            long[] sum = new long[3];
            for (int n = 0; n < take; n++) for (int c = 0; c < 3; c++) sum[c] += pixels[values[n].At + c];
            return Mean(sum, take);
        }
        var surround = Mean(backgroundSum, (long)w * h);
        Color fill; Color? outline = null;
        bool both = darkCount >= inkCount * .15 && lightCount >= inkCount * .15;
        if (both && darkEdge * lightCount > lightEdge * darkCount)
        { fill = Core(lightPixels, false); outline = Core(darkPixels, true); }
        else if (both)
        { fill = Core(darkPixels, true); outline = Core(lightPixels, false); }
        else fill = darkCount >= lightCount ? Core(darkPixels, true) : Core(lightPixels, false);

        // Replace the lettering and a 2-pixel antialias fringe; every other pixel keeps the source.
        var covered = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (ink[y * w + x] == 0) continue;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx >= 0 && ny >= 0 && nx < w && ny < h) covered[ny * w + nx] = true;
                    }
            }
        // Pixels the box border cannot reach without crossing lettering are glyph interiors (the white fill of outlined
        // lettering on light art, counters): they belong to the lettering too.
        var reached = new bool[w * h];
        var queue = new Queue<int>();
        void Reach(int i) { if (!covered[i] && !reached[i]) { reached[i] = true; queue.Enqueue(i); } }
        for (int x = 0; x < w; x++) { Reach(x); Reach((h - 1) * w + x); }
        for (int y = 0; y < h; y++) { Reach(y * w); Reach(y * w + w - 1); }
        while (queue.Count > 0)
        {
            int i = queue.Dequeue(), x = i % w, y = i / w;
            if (x > 0) Reach(i - 1); if (x + 1 < w) Reach(i + 1);
            if (y > 0) Reach(i - w); if (y + 1 < h) Reach(i + w);
        }
        for (int i = 0; i < covered.Length; i++) covered[i] |= !reached[i];
        // Lettering on plain background with a soft glow or a fill close to the paper: when the text rectangle is
        // otherwise just background, rebuild all of it so no faint glyph ghost survives.
        var residual = new List<int>();
        for (int y = text.Top - bounds.Top; y < text.Bottom - bounds.Top; y++)
            for (int x = text.Left - bounds.Left; x < text.Right - bounds.Left; x++)
            {
                if (x < 0 || y < 0 || x >= w || y >= h || ink[y * w + x] != 0) continue;
                int at = At(bounds.Left + x, bounds.Top + y), bg = (y * w + x) * 3;
                residual.Add(Math.Max(Math.Abs(pixels[at] - background[bg]), Math.Max(Math.Abs(pixels[at + 1] - background[bg + 1]),
                    Math.Abs(pixels[at + 2] - background[bg + 2]))));
            }
        residual.Sort();
        if (residual.Count > 0 && residual[residual.Count * 3 / 4] <= 30)
            for (int y = Math.Max(0, text.Top - bounds.Top); y < Math.Min(h, text.Bottom - bounds.Top); y++)
                for (int x = Math.Max(0, text.Left - bounds.Left); x < Math.Min(w, text.Right - bounds.Left); x++) covered[y * w + x] = true;
        var patch = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x, at = At(bounds.Left + x, bounds.Top + y);
                for (int c = 0; c < 3; c++) patch[i * 4 + c] = covered[i] ? background[i * 3 + c] : pixels[at + c];
                patch[i * 4 + 3] = 255;
            }
        return new(bounds, patch, fill, outline, surround, flat);
    }
}
