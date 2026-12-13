using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using Color = System.Windows.Media.Color;

namespace Translumo.Local;

// Lettering over artwork, tone or gradients: the background under the text is rebuilt from the surrounding ring, only the
// pixels that differ from it (the lettering and its outline) are replaced, and the lettering's own fill and outline colors
// are read back so the translation can be lettered the same way. Coordinates are capture-local.
// FlatBackground: original ring pixels support a constant fill or a gentle smooth band, without texture.
internal sealed record ErasedLettering(Rectangle Bounds, byte[] Patch, Color Fill, Color? Outline, Color Background, bool FlatBackground)
{
    internal byte[]? BackgroundRows { get; init; }
    internal int PaperNoise { get; init; }
    internal bool[]? ProtectedInk { get; init; }
}

internal static class LetteringEraser
{
    internal const int MaxPixels = 600_000;

    private static int GroundAt(ErasedLettering reference, int y, int channel) => reference.BackgroundRows is { } rows
        ? rows[Math.Clamp(y - reference.Bounds.Top, 0, reference.Bounds.Height - 1) * 3 + channel]
        : channel == 0 ? reference.Background.B : channel == 1 ? reference.Background.G : reference.Background.R;

    /// <summary>Whether a reconstruction shows the reference paper under most of the lettering. Only then is the ring's
    /// paper the lettering's ground: around a plate smaller than the box the ring is the page, and the reconstruction
    /// shows the plate.</summary>
    internal static bool ShowsPaper(byte[] source, int width, Rectangle lettering, Rectangle patchBounds, byte[] patch,
        ErasedLettering reference)
    {
        var area = Rectangle.Intersect(Rectangle.Intersect(lettering, reference.Bounds), patchBounds);
        int paper = 0;
        for (int y = area.Top; y < area.Bottom; y++)
            for (int x = area.Left; x < area.Right; x++)
            {
                int target = ((y - patchBounds.Y) * patchBounds.Width + x - patchBounds.X) * 4, original = (y * width + x) * 4;
                bool near = true;
                // The same eight levels that qualify the ring as flat paper.
                for (int c = 0; c < 3 && near; c++)
                    near = Math.Abs((patch[target + 3] == 0 ? source[original + c] : patch[target + c]) - GroundAt(reference, y, c)) <= 8;
                if (near) paper++;
            }
        return paper * 2 >= area.Width * area.Height;
    }

    internal static byte[] RepairResidue(byte[] source, int width, Rectangle lettering,
        Rectangle patchBounds, byte[] patch, ErasedLettering reference, bool preserveUnchanged,
        IReadOnlyList<Rectangle> protectedAreas, CancellationToken token, bool includeOuterHalo = false,
        bool[]? ownedLettering = null)
    {
        if (!reference.FlatBackground) return patch;
        var qualified = Rectangle.Intersect(lettering, reference.Bounds);
        var area = Rectangle.Intersect(qualified, patchBounds);
        if (area.Width <= 0 || area.Height <= 0) return patch;
        token.ThrowIfCancellationRequested();
        // Context must extend beyond the halo to distinguish crossing strokes from noise bridges.
        var support = Rectangle.Intersect(Rectangle.Inflate(reference.Bounds, 16, 16),
            new Rectangle(0, 0, width, source.Length / 4 / width));
        int Ground(int y, int channel) => GroundAt(reference, y, channel);
        int length = checked(support.Width * support.Height);
        var contrast = new int[length];
        var distance = new int[length];
        var strokeWidths = new List<int>();
        for (int y = 0; y < support.Height; y++) for (int x = 0; x < support.Width; x++)
        {
            int i = y * support.Width + x, original = ((y + support.Top) * width + x + support.Left) * 4;
            for (int c = 0; c < 3; c++) contrast[i] = Math.Max(contrast[i], Math.Abs(source[original + c] - Ground(y + support.Top, c)));
            distance[i] = lettering.Contains(x + support.Left, y + support.Top) && contrast[i] >= 40 ? 0 : length;
        }
        var widths = new int[length];
        for (int axis = 0; axis < 2; axis++)
        {
            int lines = axis == 0 ? support.Height : support.Width, count = axis == 0 ? support.Width : support.Height;
            for (int line = 0; line < lines; line++)
            {
                token.ThrowIfCancellationRequested();
                int Index(int position) => axis == 0 ? line * support.Width + position : position * support.Width + line;
                for (int start = 0; start < count; start++)
                {
                    if (distance[Index(start)] != 0) continue;
                    int end = start + 1;
                    while (end < count && distance[Index(end)] == 0) end++;
                    for (int p = start; p < end; p++)
                        if (axis == 0) widths[Index(p)] = end - start;
                        else strokeWidths.Add(Math.Min(widths[Index(p)], end - start));
                    start = end - 1;
                }
            }
        }
        if (strokeWidths.Count == 0) return patch;
        strokeWidths.Sort();
        int radius = Math.Clamp(strokeWidths[strokeWidths.Count / 2] * 2, 3, 8);
        // Chessboard distance bounds cleanup by measured glyph support, including detached antialiasing.
        for (int pass = 0; pass < 2; pass++)
            for (int n = 0; n < length; n++)
            {
                if ((n & 1023) == 0) token.ThrowIfCancellationRequested();
                int i = pass == 0 ? n : length - 1 - n, x = i % support.Width, y = i / support.Width;
                for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                    if (x + dx >= 0 && x + dx < support.Width && y + dy >= 0 && y + dy < support.Height)
                        distance[i] = Math.Min(distance[i], distance[(y + dy) * support.Width + x + dx] + 1);
            }
        var crossing = new bool[length];
        // A noise bridge ending at a halo is not a stroke continuing through it on both sides.
        for (int axis = 0; axis < 2; axis++)
        {
            int lines = axis == 0 ? support.Height : support.Width, count = axis == 0 ? support.Width : support.Height;
            for (int line = 0; line < lines; line++)
            {
                token.ThrowIfCancellationRequested();
                int Index(int position) => axis == 0 ? line * support.Width + position : position * support.Width + line;
                for (int start = 0; start < count; start++)
                {
                    if (contrast[Index(start)] <= reference.PaperNoise) continue;
                    int end = start + 1;
                    while (end < count && contrast[Index(end)] > reference.PaperNoise) end++;
                    int first = axis == 0 ? lettering.Left - support.Left : lettering.Top - support.Top;
                    int last = axis == 0 ? lettering.Right - support.Left : lettering.Bottom - support.Top;
                    if (start <= first - radius && end >= last + radius)
                    {
                        int before = 0, after = 0;
                        for (int p = start; p < first; p++) before += contrast[Index(p)];
                        for (int p = last; p < end; p++) after += contrast[Index(p)];
                        int continuation = Math.Min(40, Math.Min(before / (first - start), after / (end - last)));
                        bool continuous = continuation > reference.PaperNoise;
                        if (continuation < 40) continuation = reference.PaperNoise + 1;
                        for (int p = first; p < last && continuous; p++) continuous &= contrast[Index(p)] >= continuation;
                        if (continuous) for (int p = start; p < end; p++)
                            crossing[Index(p)] = ownedLettering is null || continuation >= 40 || contrast[Index(p)] < 40;
                    }
                    start = end - 1;
                }
            }
        }
        if (includeOuterHalo) area = Rectangle.Intersect(Rectangle.Intersect(Rectangle.Inflate(lettering, radius, radius), reference.Bounds), patchBounds);
        var boundaryConnected = new bool[checked(support.Width * support.Height)];
        var pending = new Queue<int>();
        // A cropped patch edge is not contour evidence; trace transparent openings into the surrounding source.
        var open = new bool[length];
        var patchContext = Rectangle.Intersect(patchBounds, support);
        void Open(int x, int y)
        {
            if (!support.Contains(x, y)) return;
            int index = (y - support.Top) * support.Width + x - support.Left;
            if (open[index] || contrast[index] <= reference.PaperNoise
                || patchContext.Contains(x, y) && patch[((y - patchBounds.Top) * patchBounds.Width + x - patchBounds.Left) * 4 + 3] != 0) return;
            open[index] = true; pending.Enqueue(index);
        }
        for (int x = support.Left; x < support.Right; x++)
        { Open(x, support.Top); Open(x, support.Bottom - 1); }
        for (int y = support.Top; y < support.Bottom; y++)
        { Open(support.Left, y); Open(support.Right - 1, y); }
        int openVisited = 0;
        while (pending.Count > 0)
        {
            if ((openVisited++ & 255) == 0) token.ThrowIfCancellationRequested();
            int index = pending.Dequeue(), x = index % support.Width + support.Left, y = index / support.Width + support.Top;
            Open(x - 1, y); Open(x + 1, y); Open(x, y - 1); Open(x, y + 1);
        }
        void Protect(int x, int y)
        {
            int index = (y - support.Y) * support.Width + x - support.X;
            if (boundaryConnected[index]) return;
            if (contrast[index] < 40) return;
            boundaryConnected[index] = true;
            pending.Enqueue(index);
        }
        for (int x = reference.Bounds.Left; x < reference.Bounds.Right; x++)
        { Protect(x, reference.Bounds.Top); Protect(x, reference.Bounds.Bottom - 1); }
        for (int y = reference.Bounds.Top; y < reference.Bounds.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            Protect(reference.Bounds.Left, y); Protect(reference.Bounds.Right - 1, y);
        }
        int visited = 0;
        while (pending.Count > 0)
        {
            if ((visited++ & 255) == 0) token.ThrowIfCancellationRequested();
            int index = pending.Dequeue();
            int x = index % support.Width + support.X, y = index / support.Width + support.Y;
            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                if (support.Contains(x + dx, y + dy)) Protect(x + dx, y + dy);
        }
        byte[]? repaired = null;
        for (int y = area.Top; y < area.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = area.Left; x < area.Right; x++)
            {
                int index = (y - support.Y) * support.Width + x - support.X;
                int target = ((y - patchBounds.Y) * patchBounds.Width + x - patchBounds.X) * 4;
                bool owned = ownedLettering?[target / 4] == true;
                bool contour = boundaryConnected[index] && (!owned || reference.ProtectedInk is not { } protectedInk
                    || protectedInk[(y - reference.Bounds.Top) * reference.Bounds.Width + x - reference.Bounds.Left]);
                // Refine accepted ownership only with independently continuous artwork, never a halo difference.
                if ((crossing[index] || contour) && ownedLettering is not null) ownedLettering[target / 4] = false;
                if (distance[index] > radius || contour || !owned && open[index] || crossing[index]) continue;
                bool protectedPixel = false;
                foreach (var bounds in protectedAreas) if (bounds.Contains(x, y)) { protectedPixel = true; break; }
                if (protectedPixel) continue;
                int original = (y * width + x) * 4;
                if (patch[target + 3] is not (0 or 255)) continue;
                bool residual = false, changed = false, matchesSource = true;
                int sourceContrast = 0;
                for (int channel = 0; channel < 3; channel++)
                {
                    int ground = Ground(y, channel);
                    int ink = source[original + channel] - ground;
                    int clean = (patch[target + 3] == 0 ? source[original + channel] : patch[target + channel]) - ground;
                    sourceContrast = Math.Max(sourceContrast, Math.Abs(ink));
                    residual |= clean != 0;
                    changed |= clean != ink;
                    // Only an attenuated original colour is residue; unrelated reconstructed detail remains intact.
                    if (ink == 0 ? clean != 0 : ink * clean < 0 || Math.Abs(clean) > Math.Abs(ink)) matchesSource = false;
                }
                // Inpaint protection is transported as unchanged source pixels, so those must remain untouched.
                // Ring noise cannot distinguish faint artwork from paper; only source ink above it is repairable.
                if (!residual || !matchesSource || !owned && sourceContrast <= reference.PaperNoise || preserveUnchanged && !changed) continue;
                repaired ??= (byte[])patch.Clone();
                for (int c = 0; c < 3; c++) repaired[target + c] = (byte)Ground(y, c);
                repaired[target + 3] = 255;
            }
        }
        return repaired ?? patch;
    }

    internal static ErasedLettering? Erase(byte[] pixels, int width, int height, Rectangle text, CancellationToken token, bool requireFlat = false)
    {
        int margin = Math.Max(3, Math.Min(text.Width, text.Height) / 10);
        var bounds = Rectangle.Intersect(Rectangle.Inflate(text, margin, margin), new Rectangle(0, 0, width, height));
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
        int rawCount = 0, flatCount = 0;
        for (int y = bounds.Top; y < bounds.Bottom; y++)
            for (int x = bounds.Left; x < bounds.Right; x++)
            {
                if (text.Contains(x, y)) continue;
                int at = At(x, y);
                rawCount++;
                if (Math.Max(Math.Abs(pixels[at] - paper.B), Math.Max(Math.Abs(pixels[at + 1] - paper.G),
                    Math.Abs(pixels[at + 2] - paper.R))) <= 8) flatCount++;
            }
        // Smoothed edges hide screentone and pale art; only the original paper samples can qualify a flat erase.
        bool uniform = rawCount > 0 && flatCount >= rawCount * .9;
        var ramp = uniform ? null : SmoothBand();
        bool flat = uniform || ramp is not null;
        if (requireFlat && !flat) return null;
        var background = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (uniform || ramp is not null)
                {
                    int flatAt = (y * w + x) * 3;
                    background[flatAt] = ramp is null ? (byte)paper.B : ramp[y * 3];
                    background[flatAt + 1] = ramp is null ? (byte)paper.G : ramp[y * 3 + 1];
                    background[flatAt + 2] = ramp is null ? (byte)paper.R : ramp[y * 3 + 2];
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

        byte[]? SmoothBand()
        {
            var rows = new double[h, 3];
            var samples = new List<byte>();
            for (int y = 0; y < h; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int c = 0; c < 3; c++)
                {
                    samples.Clear();
                    for (int x = 0; x < w; x++)
                        if (!text.Contains(bounds.Left + x, bounds.Top + y)) samples.Add(pixels[At(bounds.Left + x, bounds.Top + y) + c]);
                    if (samples.Count == 0) return null;
                    samples.Sort(); rows[y, c] = samples[samples.Count / 2];
                }
            }
            int first = h / 4, last = h * 3 / 4, radius = Math.Max(1, h / 16);
            var result = new byte[h * 3];
            var band = new List<double>();
            double Sample(int row, int channel)
            {
                band.Clear();
                for (int y = Math.Max(0, row - radius); y <= Math.Min(h - 1, row + radius); y++) band.Add(rows[y, channel]);
                band.Sort(); return band[band.Count / 2];
            }
            double change = 0;
            for (int c = 0; c < 3; c++)
            {
                double start = Sample(first, c), end = Sample(last, c), slope = (end - start) / (last - first);
                change = Math.Max(change, Math.Abs(slope) * (h - 1));
                for (int y = 0; y < h; y++) result[y * 3 + c] = (byte)Math.Clamp(Math.Round(start + (y - first) * slope), 0, 255);
            }
            if (change < 8 || change > 64) return null;
            int supported = 0;
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
            {
                if (text.Contains(bounds.Left + x, bounds.Top + y)) continue;
                int at = At(bounds.Left + x, bounds.Top + y), row = y * 3;
                if (Math.Max(Math.Abs(pixels[at] - result[row]), Math.Max(Math.Abs(pixels[at + 1] - result[row + 1]),
                    Math.Abs(pixels[at + 2] - result[row + 2]))) <= 8) supported++;
            }
            // Small border/outline intrusions may cross the ring; screentone must still fail on its original pixels.
            return rawCount > 0 && supported >= rawCount * .85 ? result : null;
        }

        int paperNoise = 0;
        if (flat)
        {
            var deviations = new int[256];
            for (int y = 0; y < h; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < w; x++)
                {
                    if (text.Contains(bounds.Left + x, bounds.Top + y)) continue;
                    int at = At(bounds.Left + x, bounds.Top + y), bg = (y * w + x) * 3;
                    deviations[Math.Max(Math.Abs(pixels[at] - background[bg]), Math.Max(Math.Abs(pixels[at + 1] - background[bg + 1]),
                        Math.Abs(pixels[at + 2] - background[bg + 2]))) ]++;
                }
            }
            // Use the same supporting fraction as the paper qualification, excluding its permitted art intrusions.
            int needed = (rawCount * (uniform ? 90 : 85) + 99) / 100, supported = deviations[0];
            while (supported < needed) supported += deviations[++paperNoise];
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
        // A box that is mostly lighter than its ring overlaps a balloon (merged lobes and a sound effect on screentone);
        // that is not light lettering, and rebuilding it from the ring would bury the balloon in tone.
        // Light tone is close to white paper, so this counts every pixel clearly lighter than the rebuilt ground.
        int lighter = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int at = At(bounds.Left + x, bounds.Top + y), bg = (y * w + x) * 3;
                if (Luma(pixels[at], pixels[at + 1], pixels[at + 2]) > Luma(background[bg], background[bg + 1], background[bg + 2]) + 15) lighter++;
            }
        if (lighter * 20 > w * h * 9 && !Halo()) return null;
        // Dark glyphs ringed in a light outline over art are mostly lighter than their ring too, but every light pixel
        // hugs dark ink; a balloon's light interior lies far from it.
        bool Halo()
        {
            int reach = Math.Max(4, Math.Min(w, h) / 8);
            var dark = new int[(w + 1) * (h + 1)];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    dark[(y + 1) * (w + 1) + x + 1] = (ink[y * w + x] < 0 ? 1 : 0)
                        + dark[y * (w + 1) + x + 1] + dark[(y + 1) * (w + 1) + x] - dark[y * (w + 1) + x];
            int near = 0;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int at = At(bounds.Left + x, bounds.Top + y), bg = (y * w + x) * 3;
                    if (Luma(pixels[at], pixels[at + 1], pixels[at + 2]) <= Luma(background[bg], background[bg + 1], background[bg + 2]) + 15) continue;
                    int x0 = Math.Max(0, x - reach), y0 = Math.Max(0, y - reach), x1 = Math.Min(w, x + reach + 1), y1 = Math.Min(h, y + reach + 1);
                    if (dark[y1 * (w + 1) + x1] - dark[y0 * (w + 1) + x1] - dark[y1 * (w + 1) + x0] + dark[y0 * (w + 1) + x0] > 0) near++;
                }
            return near * 10 >= lighter * 9;
        }
        int InkInsideText()
        {
            int count = 0;
            for (int y = Math.Max(0, text.Top - bounds.Top); y < Math.Min(h, text.Bottom - bounds.Top); y++)
                for (int x = Math.Max(0, text.Left - bounds.Left); x < Math.Min(w, text.Right - bounds.Left); x++)
                    if (ink[y * w + x] != 0) count++;
            return count;
        }
        int insideBefore = InkInsideText();
        // Ink connected to the box edge runs past the lettering (a balloon outline, a panel border, art): keep it.
        var edgeQueue = new Queue<int>();
        var protectedArt = new bool[w * h];
        var releasedInk = flat ? new sbyte[w * h] : null;
        int releasedPolarities = 0;
        void Release(int i)
        {
            if (ink[i] == 0) return;
            if (releasedInk is not null) { releasedInk[i] = ink[i]; releasedPolarities |= ink[i] < 0 ? 1 : 2; }
            ink[i] = 0; protectedArt[i] = true; inkCount--; edgeQueue.Enqueue(i);
        }
        for (int x = 0; x < w; x++) { Release(x); Release((h - 1) * w + x); }
        for (int y = 0; y < h; y++) { Release(y * w); Release(y * w + w - 1); }
        while (edgeQueue.Count > 0)
        {
            int i = edgeQueue.Dequeue(), x = i % w, y = i / w;
            if (x > 0) Release(i - 1); if (x + 1 < w) Release(i + 1);
            if (y > 0) Release(i - w); if (y + 1 < h) Release(i + w);
        }
        if (flat)
        {
            if (inkCount >= 12 && releasedPolarities == 3)
            {
                int dark = 0, light = 0;
                foreach (sbyte sign in ink) { if (sign < 0) dark++; else if (sign > 0) light++; }
                int polarity = dark >= light ? -1 : 1;
                var seen = new bool[w * h];
                for (int seed = 0; seed < seen.Length; seed++)
                {
                    if (seed % w == 0) token.ThrowIfCancellationRequested();
                    if (seen[seed] || !protectedArt[seed] || releasedInk![seed] != polarity) continue;
                    int count = 0; bool edge = false, inText = false;
                    Visit(seed);
                    while (edgeQueue.Count > 0)
                    {
                        if ((count++ & 255) == 0) token.ThrowIfCancellationRequested();
                        int i = edgeQueue.Dequeue(), x = i % w, y = i / w;
                        edge |= x == 0 || x + 1 == w || y == 0 || y + 1 == h;
                        inText |= text.Contains(bounds.Left + x, bounds.Top + y);
                        if (x > 0) Visit(i - 1); if (x + 1 < w) Visit(i + 1);
                        if (y > 0) Visit(i - w); if (y + 1 < h) Visit(i + w);
                    }
                    // A trapped core matching the other glyphs makes its edge-connected surround a halo, not art.
                    if (edge || !inText || count < 4) continue;
                    Unprotect(seed);
                    while (edgeQueue.Count > 0)
                    {
                        if ((count++ & 255) == 0) token.ThrowIfCancellationRequested();
                        int i = edgeQueue.Dequeue(), x = i % w, y = i / w;
                        if (x > 0) Unprotect(i - 1); if (x + 1 < w) Unprotect(i + 1);
                        if (y > 0) Unprotect(i - w); if (y + 1 < h) Unprotect(i + w);
                    }
                }
                void Visit(int i)
                { if (!seen[i] && releasedInk![i] == polarity) { seen[i] = true; edgeQueue.Enqueue(i); } }
                void Unprotect(int i)
                { if (protectedArt[i]) { protectedArt[i] = false; edgeQueue.Enqueue(i); } }
            }
            var fringe = (bool[])protectedArt.Clone();
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
                if (protectedArt[y * w + x])
                    for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++)
                        if (x + dx >= 0 && x + dx < w && y + dy >= 0 && y + dy < h) fringe[(y + dy) * w + x + dx] = true;
            protectedArt = fringe;
            int protectedInk = 0;
            int tx0 = Math.Max(0, text.Left - bounds.Left), tx1 = Math.Min(w, text.Right - bounds.Left);
            int ty0 = Math.Max(0, text.Top - bounds.Top), ty1 = Math.Min(h, text.Bottom - bounds.Top);
            bool Held(int x, int y) => protectedArt[y * w + x] && (ink[y * w + x] != 0 || releasedInk![y * w + x] != 0);
            // A straight stroke that enters the text box on one side and leaves it on the other is a drawn line (frame,
            // rule, post), not a glyph: only protected ink that ends inside the box counts as absorbed lettering.
            var crossing = new bool[w * h];
            var topReach = new int[w]; var bottomReach = new int[w];
            for (int x = 0; x < w; x++)
            {
                while (topReach[x] < h && Held(x, topReach[x])) topReach[x]++;
                bottomReach[x] = h;
                while (bottomReach[x] > 0 && Held(x, bottomReach[x] - 1)) bottomReach[x]--;
            }
            for (int y = ty0; y < ty1; y++)
                for (int x = 0, start = 0; x <= w; x++)
                    if (x == w || !Held(x, y))
                    {
                        if (start < tx0 && x > tx1) for (int k = tx0; k < tx1; k++) crossing[y * w + k] = true;
                        // A frame corner can enter and leave adjacent sides; its dangling glyph branches remain unresolved.
                        for (int corner = Math.Max(start, tx0); (start == 0) != (x == w) && corner < Math.Min(x, tx1); corner++)
                        {
                            if (y >= topReach[corner] && y < bottomReach[corner]) continue;
                            for (int k = Math.Max(start == 0 ? start : corner, tx0); k < Math.Min(x == w ? x : corner + 1, tx1); k++)
                                crossing[y * w + k] = true;
                            int from = y < topReach[corner] ? 0 : y, to = y >= bottomReach[corner] ? h : y + 1;
                            for (int k = Math.Max(from, ty0); k < Math.Min(to, ty1); k++) crossing[k * w + corner] = true;
                        }
                        start = x + 1;
                    }
            for (int x = tx0; x < tx1; x++)
            {
                token.ThrowIfCancellationRequested();
                for (int y = 0, start = 0; y <= h; y++)
                    if (y == h || !Held(x, y))
                    {
                        if (start < ty0 && y > ty1)
                            for (int k = ty0; k < ty1; k++) crossing[k * w + x] = true;
                        start = y + 1;
                    }
            }
            // Removing independently continued rules can detach complete glyphs previously fused to those rules.
            var separators = (bool[])crossing.Clone();
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
                if (crossing[y * w + x])
                    for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++)
                        if (x + dx >= 0 && y + dy >= 0 && x + dx < w && y + dy < h)
                            separators[(y + dy) * w + x + dx] = true;
            var remaining = new bool[w * h];
            var component = new List<int>();
            bool independentLettering = InkInsideText() * 2 >= insideBefore && inkCount >= 12;
            for (int seed = 0; seed < remaining.Length; seed++)
            {
                if (remaining[seed] || !Held(seed % w, seed / w) || separators[seed]) continue;
                component.Clear(); edgeQueue.Enqueue(seed); remaining[seed] = true;
                int x0 = w, y0 = h, x1 = 0, y1 = 0;
                while (edgeQueue.Count > 0)
                {
                    int i = edgeQueue.Dequeue(), x = i % w, y = i / w;
                    component.Add(i); x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                    if (x > 0) Add(i - 1); if (x + 1 < w) Add(i + 1);
                    if (y > 0) Add(i - w); if (y + 1 < h) Add(i + w);
                }
                token.ThrowIfCancellationRequested();
                var glyph = new Rectangle(bounds.Left + x0, bounds.Top + y0, x1 - x0 + 1, y1 - y0 + 1);
                bool clipped = inkCount >= 12 && text.Height > text.Width && x0 > 0 && x1 + 1 < w
                    && (y0 == 0 && bounds.Top == 0 || y1 + 1 == h && bounds.Bottom == height);
                if (!independentLettering && !clipped || x0 == 0 || x1 + 1 == w || !clipped && (y0 == 0 || y1 + 1 == h) || !text.IntersectsWith(glyph)
                    || !Rectangle.Inflate(text, margin, margin).Contains(glyph)
                    || Math.Max(glyph.Width, glyph.Height) > Math.Min(text.Width, text.Height) * (clipped ? 1.5 : 1)
                    || component.Count < 4 || component.Count > glyph.Width * glyph.Height * .75) continue;
                foreach (int i in component)
                {
                    for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++)
                    {
                        int x = i % w + dx, y = i / w + dy;
                        if (x < 0 || y < 0 || x >= w || y >= h || crossing[y * w + x]) continue;
                        int at = y * w + x;
                        protectedArt[at] = false;
                        if (ink[at] == 0 && releasedInk![at] != 0) { ink[at] = releasedInk[at]; inkCount++; }
                    }
                }
                void Add(int i)
                {
                    if (remaining[i] || separators[i] || !Held(i % w, i / w)) return;
                    remaining[i] = true; edgeQueue.Enqueue(i);
                }
            }
            for (int y = ty0; y < ty1; y++) for (int x = tx0; x < tx1; x++)
                if (Held(x, y) && !crossing[y * w + x]) protectedInk++;
            // Flat paper is not proof of removal when edge protection retains substantial lettering support.
            if (protectedInk >= 24 && protectedInk * 4 > insideBefore) return null;
        }
        // Busy background (speed lines, hatching, tone through the lettering): the glyphs cannot be separated from the art.
        // Clean the whole text box with the smooth background rebuilt from its ring instead, so no Japanese survives
        // under the Thai; the panel keeps its art everywhere else.
        // Glyphs fused with lines that run off the box (speed lines) leave almost nothing inside; an outline leaves glyphs.
        bool busy = inkCount > w * h * 0.55 || insideBefore >= 24 && InkInsideText() < insideBefore / 8;
        if (!busy && inkCount < 12) return null;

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
        static int Distance(Color a, Color b) => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
        static Color Contrast(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B < 145 ? Color.FromRgb(255, 255, 255) : Color.FromRgb(0, 0, 0);
        Color fill; Color? outline = null;
        bool both = darkCount >= inkCount * .15 && lightCount >= inkCount * .15;
        if (busy || inkCount == 0) fill = Contrast(surround);
        else if (both && darkEdge * lightCount > lightEdge * darkCount)
        { fill = Core(lightPixels, false); outline = Core(darkPixels, true); }
        else if (both)
        { fill = Core(darkPixels, true); outline = Core(lightPixels, false); }
        else fill = darkCount >= lightCount ? Core(darkPixels, true) : Core(lightPixels, false);
        // Reading comes first: a fill that would vanish into its background, or an outline that does not separate from
        // its fill, is replaced by black or white with the opposite outline.
        if (Distance(fill, surround) < 110) { fill = Contrast(surround); outline = Contrast(fill); }
        else if (outline is { } edgeInk && Distance(fill, edgeInk) < 90) outline = null;
        if (busy)
        {
            outline = Contrast(fill);
            return Whole();
        }
        ErasedLettering Whole()
        {
            var whole = new byte[w * h * 4];
            // Feather the rebuilt box into the art over a few pixels so the clean area reads as toned, not as a plate.
            int feather = Math.Max(2, Math.Min(w, h) / 24);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x, at = At(bounds.Left + x, bounds.Top + y);
                    double edge = Math.Min(Math.Min(x, w - 1 - x), Math.Min(y, h - 1 - y));
                    double t = flat && protectedArt[i] ? 0 : Math.Clamp(edge / feather, 0, 1);
                    for (int c = 0; c < 3; c++)
                        whole[i * 4 + c] = (byte)Math.Round(background[i * 3 + c] * t + pixels[at + c] * (1 - t));
                    whole[i * 4 + 3] = 255;
                }
            return new(bounds, whole, fill, outline, surround, flat) { BackgroundRows = ramp, PaperNoise = paperNoise, ProtectedInk = protectedArt };
        }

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
        // Strokes joined to art or a frame at the box edge are kept as art. Where that keeps more than a trace of the text
        // box's own ink (outlined lettering whose halo meets the art), the Japanese would show around the Thai: clean the
        // whole box as for busy art.
        bool Kept(int x, int y)
        {
            int i = y * w + x, at = At(bounds.Left + x, bounds.Top + y), bg = i * 3;
            return !(flat && protectedArt[i]) && !covered[i] && Math.Max(Math.Abs(pixels[at] - background[bg]),
                Math.Max(Math.Abs(pixels[at + 1] - background[bg + 1]), Math.Abs(pixels[at + 2] - background[bg + 2]))) >= 40;
        }
        int kept = 0;
        for (int y = Math.Max(0, text.Top - bounds.Top); y < Math.Min(h, text.Bottom - bounds.Top); y++)
            for (int x = Math.Max(0, text.Left - bounds.Left); x < Math.Min(w, text.Right - bounds.Left); x++)
                if (Kept(x, y)) kept++;
        if (kept * 20 > insideBefore) return Whole();
        var patch = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x, at = At(bounds.Left + x, bounds.Top + y);
                if (flat && protectedArt[i]) covered[i] = false;
                for (int c = 0; c < 3; c++) patch[i * 4 + c] = covered[i] ? background[i * 3 + c] : pixels[at + c];
                patch[i * 4 + 3] = 255;
            }
        return new(bounds, patch, fill, outline, surround, flat) { BackgroundRows = ramp, PaperNoise = paperNoise, ProtectedInk = protectedArt };
    }
}
