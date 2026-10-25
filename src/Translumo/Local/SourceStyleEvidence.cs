using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace Translumo.Local;

internal enum SourceStyleConfidence { Unknown, Qualified }

// Source observations, not a caption preset. Unknown properties never acquire confidence
// from the other properties or from translation, geometry, paper brightness or emotion.
internal sealed record SourceStyleEvidence(Color? Foreground = null, Color? Outline = null,
    double? LetterHeight = null, double? NormalizedStroke = null,
    (Color Top, Color Bottom)? ForegroundGradient = null, double? OutlineRatio = null, ThaiTypefaceCategory? FontCategory = null)
{
    internal SourceStyleConfidence GradientConfidence => ForegroundGradient is null ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    internal SourceStyleConfidence ForegroundConfidence => Foreground is null ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    internal SourceStyleConfidence OutlineConfidence => Outline is null ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    internal SourceStyleConfidence ScaleConfidence => LetterHeight is null ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    // A stroke measurement without a qualified font category does not identify a font weight.
    internal SourceStyleConfidence WeightConfidence => SourceStyleConfidence.Unknown;
    // The analyzer never reports a category; only a caller holding independent category evidence sets it.
    internal SourceStyleConfidence TypefaceConfidence => FontCategory is null ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    internal SourceStyleConfidence EffectConfidence => OutlineConfidence;
    internal static readonly SourceStyleEvidence Unknown = new();
}

internal sealed class SourceStyleCache
{
    internal const int MaxRegionPixels = 65_536;
    internal const int MaxFramePixels = 1_048_576;
    internal const int MaxEntries = 256;
    private object? frame;
    private readonly Dictionary<Rectangle, SourceStyleEvidence> current = new();
    private readonly Dictionary<string, SourceStyleEvidence> proofs = new();
    private readonly Queue<string> order = new();
    private int remaining;
    internal int AnalysisCount { get; private set; }
    internal long AnalyzedPixels { get; private set; }
    // Only fixed-size hashes and scalar/color evidence survive an analysis; no masks/pixels.
    // Payload estimate excludes managed Dictionary/Queue/record/string/object overhead.
    internal int EstimatedProofPayloadBytes => proofs.Count * (64 * sizeof(char) + 64);

    internal void BeginFrame(object? revision)
    {
        if (revision is not null && ReferenceEquals(frame, revision)) return;
        frame = revision; current.Clear(); remaining = MaxFramePixels;
    }
    internal void Clear() { frame = null; current.Clear(); proofs.Clear(); order.Clear(); }

    internal SourceStyleEvidence Get(byte[] pixels, int width, int height, Rectangle source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (current.TryGetValue(source, out var cached)) return cached;
        var image = new Rectangle(0, 0, width, height);
        if (source.Width <= 0 || source.Height <= 0 || !image.Contains(source)) return Remember(SourceStyleEvidence.Unknown);
        var crop = Rectangle.Intersect(image, Rectangle.Inflate(source, 6, 6));
        long area = (long)crop.Width * crop.Height;
        if (area > MaxRegionPixels || area > remaining || pixels.LongLength < (long)width * height * 4)
            return Remember(SourceStyleEvidence.Unknown);
        remaining -= (int)area;
        var copy = new byte[(int)area * 4];
        for (int y = 0; y < crop.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            Array.Copy(pixels, ((crop.Top + y) * width + crop.Left) * 4, copy, y * crop.Width * 4, crop.Width * 4);
        }
        // Complete source/context bytes prove scroll reuse; coordinates and readiness are absent.
        string key = crop.Width + ":" + crop.Height + ":" + Convert.ToHexString(SHA256.HashData(copy));
        if (!proofs.TryGetValue(key, out var evidence))
        {
            evidence = Analyze(copy, crop.Width, crop.Height, token);
            var glyphs = MeasureGlyphs(copy, crop.Width, crop.Height, token);
            // Ambiguous cores on qualified paper stay unknown; an unqualified ground can still contain isolated glyphs.
            if (evidence == SourceStyleEvidence.Unknown) evidence = glyphs;
            evidence = evidence with { LetterHeight = glyphs.LetterHeight ?? evidence.LetterHeight };
            AnalysisCount++; AnalyzedPixels += area;
            while (proofs.Count >= MaxEntries) proofs.Remove(order.Dequeue());
            proofs.Add(key, evidence); order.Enqueue(key);
        }
        return Remember(evidence);
        SourceStyleEvidence Remember(SourceStyleEvidence value)
        {
            if (current.Count < MaxEntries) current[source] = value;
            return value;
        }
    }

    // Ruby and disconnected strokes must not vote down the scale of repeated full-size glyphs.
    // Scale is independent of the separate, unanimous core-colour check below.
    internal static double? MeasureLetterHeight(byte[] pixels, int width, int height, CancellationToken token = default)
        => MeasureGlyphs(pixels, width, height, token).LetterHeight;

    internal static SourceStyleEvidence MeasureGlyphs(byte[] pixels, int width, int height, CancellationToken token = default)
    {
        int length = checked(width * height);
        if (length > MaxRegionPixels || pixels.Length != length * 4) return SourceStyleEvidence.Unknown;
        for (int i = 0; i < length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (pixels[i * 4 + 3] != 255) return SourceStyleEvidence.Unknown;
        }
        double? measured = null;
        var candidates = new List<(bool Light, Rectangle Bounds, int Area, Color Ink)>();
        foreach (bool light in new[] { false, true })
        {
            var seen = new bool[length]; var queue = new int[length];
            var glyphs = new List<(int Height, int Area)>();
            bool Ink(int i) => light ? Math.Min(pixels[i * 4], Math.Min(pixels[i * 4 + 1], pixels[i * 4 + 2])) >= 224
                : Math.Max(pixels[i * 4], Math.Max(pixels[i * 4 + 1], pixels[i * 4 + 2])) < 128;
            for (int seed = 0; seed < length; seed++)
            {
                if ((seed & 4095) == 0) token.ThrowIfCancellationRequested();
                if (seen[seed] || !Ink(seed)) continue;
                int head = 0, tail = 0, left = width, right = 0, top = height, bottom = 0;
                void Visit(int i) { if (!seen[i] && Ink(i)) { seen[i] = true; queue[tail++] = i; } }
                Visit(seed);
                while (head < tail)
                {
                    int i = queue[head++], x = i % width, y = i / width;
                    left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                    for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                        if (x + dx >= 0 && x + dx < width && y + dy >= 0 && y + dy < height) Visit(i + dy * width + dx);
                }
                int w = right - left + 1, h = bottom - top + 1;
                if (left == 0 || top == 0 || right == width - 1 || bottom == height - 1 || tail < 16 || Math.Min(w, h) < 6
                    || w > h * 2 || h > w * 2.5 || Math.Max(w, h) >= Math.Max(width, height) * .8 || tail < w * h * .12) continue;
                glyphs.Add((h, tail));
                long r = 0, g = 0, b = 0;
                int coreCount = Math.Max(1, tail / 3);
                foreach (int i in queue.Take(tail).OrderBy(i => (light ? -1 : 1)
                             * (pixels[i * 4] + pixels[i * 4 + 1] + pixels[i * 4 + 2])).Take(coreCount))
                { int at = i * 4; b += pixels[at]; g += pixels[at + 1]; r += pixels[at + 2]; }
                candidates.Add((light, new Rectangle(left, top, w, h), tail,
                    Color.FromRgb((byte)(r / coreCount), (byte)(g / coreCount), (byte)(b / coreCount))));
            }
            if (glyphs.Count < 3) continue;
            int largest = glyphs.Max(g => g.Area);
            var substantial = glyphs.Where(g => g.Area >= largest / 4.0).ToArray();
            int tallest = substantial.Max(g => g.Height);
            var heights = substantial.Where(g => g.Height >= tallest / 1.8).Select(g => g.Height).Order().ToArray();
            if (heights.Length >= 3)
                measured = Math.Max(measured ?? 0, heights[heights.Length * 4 / 5]);
        }
        if (candidates.Count > 128) return new(LetterHeight: measured);
        // Nested opposite components are halos/counters, not independent votes for the glyph's fill.
        var cores = candidates.Where(c => !candidates.Any(other => other.Light != c.Light
            && c.Bounds.Contains(other.Bounds))).ToArray();
        bool nestedCounters = candidates.Any(c => candidates.Any(inner => inner.Light != c.Light && c.Bounds.Contains(inner.Bounds)
            && candidates.Any(outer => outer.Light != c.Light && outer.Bounds.Contains(c.Bounds))));
        Color? foreground = null;
        if (!nestedCounters && cores.Length >= 3)
        {
            int largest = cores.Max(c => c.Area);
            var substantial = cores.Where(c => c.Area >= largest / 4.0).ToArray();
            int tallest = substantial.Max(c => c.Bounds.Height);
            var repeated = substantial.Where(c => c.Bounds.Height >= tallest / 1.8).ToArray();
            // shortcut: isolated dark/light cores only; other colours over texture need a separately qualified glyph mask.
            if (repeated.Length >= 3 && repeated.All(c => c.Light == repeated[0].Light
                && Math.Abs(c.Ink.R - repeated[0].Ink.R) <= 24 && Math.Abs(c.Ink.G - repeated[0].Ink.G) <= 24
                && Math.Abs(c.Ink.B - repeated[0].Ink.B) <= 24))
                foreground = Color.FromRgb((byte)repeated.Average(c => c.Ink.R),
                    (byte)repeated.Average(c => c.Ink.G), (byte)repeated.Average(c => c.Ink.B));
        }
        return new(Foreground: foreground, LetterHeight: measured);
    }

    internal static SourceStyleEvidence Analyze(byte[] pixels, int width, int height, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        int length = checked(width * height);
        if (width < 8 || height < 8 || length > MaxRegionPixels || pixels.Length != length * 4) return SourceStyleEvidence.Unknown;
        Color At(int i) => Color.FromRgb(pixels[i * 4 + 2], pixels[i * 4 + 1], pixels[i * 4]);
        static int Distance(Color a, Color b) => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
        var border = new List<Color>(width * 2 + height * 2);
        for (int x = 0; x < width; x++) { border.Add(At(x)); border.Add(At((height - 1) * width + x)); }
        for (int y = 1; y < height - 1; y++) { border.Add(At(y * width)); border.Add(At(y * width + width - 1)); }
        var paper = Color.FromRgb(border.Select(c => c.R).Order().ElementAt(border.Count / 2),
            border.Select(c => c.G).Order().ElementAt(border.Count / 2), border.Select(c => c.B).Order().ElementAt(border.Count / 2));
        if (border.Count(c => Distance(c, paper) > 24) > border.Count / 20) return SourceStyleEvidence.Unknown;
        var material = new bool[length]; var exterior = new bool[length]; var queue = new int[length];
        for (int i = 0; i < length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (pixels[i * 4 + 3] != 255) return SourceStyleEvidence.Unknown;
            material[i] = Distance(At(i), paper) >= 48;
        }
        int head = 0, tail = 0;
        void Exterior(int i) { if (!material[i] && !exterior[i]) { exterior[i] = true; queue[tail++] = i; } }
        for (int x = 0; x < width; x++) { Exterior(x); Exterior((height - 1) * width + x); }
        for (int y = 1; y < height - 1; y++) { Exterior(y * width); Exterior(y * width + width - 1); }
        while (head < tail)
        {
            if ((head & 4095) == 0) token.ThrowIfCancellationRequested();
            int i = queue[head++], x = i % width, y = i / width;
            if (x > 0) Exterior(i - 1); if (x + 1 < width) Exterior(i + 1);
            if (y > 0) Exterior(i - width); if (y + 1 < height) Exterior(i + width);
        }
        // Enclosed paper-colored pixels can be glyph cores or counters. Keep their topology;
        // they are never admitted as foreground just because white dominates the rectangle.
        var seen = new bool[length];
        var cores = new List<Color>(); var halos = new List<Color>(); var heights = new List<int>();
        var strokeWidths = new List<double>(); var gradients = new List<(Color Top, Color Bottom)>(); var haloRatios = new List<double>(); int used = 0, unexplained = 0; bool ambiguousInk = false;
        for (int seed = 0; seed < length; seed++)
        {
            if ((seed & 4095) == 0) token.ThrowIfCancellationRequested();
            if (exterior[seed] || seen[seed]) continue;
            head = tail = 0;
            int left = width, right = 0, top = height, bottom = 0;
            void Visit(int i) { if (!exterior[i] && !seen[i]) { seen[i] = true; queue[tail++] = i; } }
            Visit(seed);
            while (head < tail)
            {
                if ((head & 4095) == 0) token.ThrowIfCancellationRequested();
                int i = queue[head++], x = i % width, y = i / width;
                left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                if (x > 0) Visit(i - 1); if (x + 1 < width) Visit(i + 1);
                if (y > 0) Visit(i - width); if (y + 1 < height) Visit(i + width);
            }
            int h = bottom - top + 1, w = right - left + 1;
            if (tail >= 4 && (left == 0 || top == 0 || right == width - 1 || bottom == height - 1))
                return SourceStyleEvidence.Unknown;
            if (tail < 12 || h < 6 || w < 3) { unexplained += tail; continue; }
            if (left == 0 || top == 0 || right == width - 1 || bottom == height - 1
                || h > height * .8 || w > width * .8 || h > w * 6 || w > h * 6)
                return SourceStyleEvidence.Unknown; // border, large artwork or clipped shape
            var interior = new List<Color>(); var edge = new List<Color>(); var interiorRows = new List<int>();
            for (int n = 0; n < tail; n++)
            {
                int i = queue[n], x = i % width, y = i / width;
                bool boundary = x == 0 || y == 0 || x == width - 1 || y == height - 1
                    || exterior[i - 1] || exterior[i + 1] || exterior[i - width] || exterior[i + width];
                (boundary ? edge : interior).Add(At(i));
                if (!boundary) interiorRows.Add(y);
            }
            Color? Dominant(List<Color> values, double fraction)
            {
                if (values.Count == 0) return null;
                var group = values.GroupBy(c => (c.R >> 5, c.G >> 5, c.B >> 5)).OrderByDescending(g => g.Count()).First();
                var center = Color.FromRgb((byte)group.Average(c => c.R), (byte)group.Average(c => c.G), (byte)group.Average(c => c.B));
                if (values.Count(c => Distance(c, center) <= 32) < values.Count * fraction) return null;
                return center;
            }
            Color? Endpoint(List<Color> values, Color backgroundColor, double minimumFraction)
            {
                var endpoint = values.GroupBy(c => c).Where(group => group.Count() >= Math.Max(4, values.Count * minimumFraction))
                    .OrderByDescending(group => Distance(group.Key, backgroundColor)).Select(group => (Color?)group.Key).FirstOrDefault();
                if (endpoint is not { } endpointColor) return null;
                double r = endpointColor.R - backgroundColor.R, g = endpointColor.G - backgroundColor.G, b = endpointColor.B - backgroundColor.B;
                double square = r * r + g * g + b * b;
                if (square == 0) return endpointColor;
                bool Blend(Color c)
                {
                    double t = Math.Clamp(((c.R - backgroundColor.R) * r + (c.G - backgroundColor.G) * g + (c.B - backgroundColor.B) * b) / square, 0, 1);
                    return Math.Abs(c.R - backgroundColor.R - r * t) <= 24 && Math.Abs(c.G - backgroundColor.G - g * t) <= 24
                        && Math.Abs(c.B - backgroundColor.B - b * t) <= 24;
                }
                return values.Count(Blend) >= values.Count * .85 ? endpointColor : null;
            }
            // Edge samples qualify a repeated halo endpoint and its anti-alias blend
            // with paper; the independent interior samples then qualify the glyph core.
            var outer = Dominant(edge, .8) ?? Endpoint(edge, paper, .15);
            var innerColors = outer is { } boundaryColor
                ? interior.Where(c => Distance(c, boundaryColor) >= 48 && Distance(c, paper) >= 48).ToList()
                : new List<Color>();
            var inner = outer is { } edgeColor && innerColors.Count >= interior.Count * .1
                ? Endpoint(innerColors, edgeColor, .05) : Dominant(interior, .7);
            heights.Add(h); used += tail;
            var blend = VerticalBlend(interior, interiorRows, top, h, outer);
            if (blend is { } colors && (outer is null || Distance(outer.Value, colors.Top) >= 48 && Distance(outer.Value, colors.Bottom) >= 48))
            {
                gradients.Add(colors);
                if (outer is { } gradientHalo)
                {
                    halos.Add(gradientHalo);
                    haloRatios.Add((edge.Count(c => Distance(c, gradientHalo) <= 24) + interior.Count(c => Distance(c, gradientHalo) <= 24))
                        / (double)Math.Max(1, edge.Count) / h);
                }
                continue;
            }
            if (outer is null || inner is null || Distance(inner.Value, paper) < 48)
                { ambiguousInk = true; continue; }
            // A small enclosed counter does not establish a second ink. Ambiguous large
            // counters/thick halos fall back rather than choosing a brighter or darker bin.
            if (Distance(outer.Value, inner.Value) < 48
                && interior.Count(c => Distance(c, inner.Value) >= 48) > interior.Count * .03)
                { ambiguousInk = true; continue; }
            cores.Add(inner.Value);
            if (Distance(outer.Value, inner.Value) >= 48)
            {
                halos.Add(outer.Value);
                haloRatios.Add((edge.Count(c => Distance(c, outer.Value) <= 24) + interior.Count(c => Distance(c, outer.Value) <= 24))
                    / (double)Math.Max(1, edge.Count) / h);
            }
            else if (Distance(inner.Value, paper) < 48) { ambiguousInk = true; continue; }
            strokeWidths.Add(interior.Count / (double)Math.Max(1, edge.Count) / h);
        }
        if (heights.Count < 3 || unexplained > Math.Max(12, used / 10) || used > length * .7) return SourceStyleEvidence.Unknown;
        heights.Sort();
        (Color Top, Color Bottom)? gradient = !ambiguousInk && cores.Count == 0 && gradients.Count >= 3
            && gradients.All(g => Distance(gradients[0].Top, g.Top) <= 32 && Distance(gradients[0].Bottom, g.Bottom) <= 32)
            ? (Mean(gradients.Select(g => g.Top)), Mean(gradients.Select(g => g.Bottom))) : null;
        Color? ink = gradients.Count == 0 && !ambiguousInk && cores.Count >= 3 && cores.All(c => Distance(cores[0], c) <= 24)
            ? Color.FromRgb((byte)cores.Average(c => c.R), (byte)cores.Average(c => c.G), (byte)cores.Average(c => c.B)) : null;
        Color? outline = (ink is not null || gradient is not null) && halos.Count == cores.Count + gradients.Count
            && halos.Count > 0 && halos.All(c => Distance(halos[0], c) <= 24) ? halos[0] : null;
        double? ratio = outline is null ? null : haloRatios.Order().ElementAt(haloRatios.Count / 2);
        double? scale = heights.Last() <= heights.First() * 1.8 ? heights[heights.Count * 4 / 5] : null;
        return new(ink, outline, scale, ink is null || strokeWidths.Count == 0 ? null : strokeWidths.Order().ElementAt(strokeWidths.Count / 2),
            gradient, ratio);

        static Color Mean(IEnumerable<Color> values) => Color.FromRgb((byte)values.Average(c => c.R), (byte)values.Average(c => c.G), (byte)values.Average(c => c.B));

        // Two endpoint colors (top/bottom quarter of the glyph, halo pixels excluded) that most core pixels lie between.
        (Color Top, Color Bottom)? VerticalBlend(List<Color> colors, List<int> rows, int top, int h, Color? halo)
        {
            var pool = Enumerable.Range(0, colors.Count).Where(i => halo is null || Distance(colors[i], halo.Value) > 24).ToArray();
            var upper = pool.Where(i => rows[i] - top < h / 4.0).ToArray(); var lower = pool.Where(i => rows[i] - top >= h * .75).ToArray();
            if (pool.Length < 12 || upper.Length < 4 || lower.Length < 4) return null;
            var a = Mean(upper.Select(i => colors[i])); var b = Mean(lower.Select(i => colors[i]));
            if (Distance(a, b) < 64 || Distance(a, paper) < 48 || Distance(b, paper) < 48) return null;
            int fit = pool.Count(i =>
            {
                double t = Math.Clamp((rows[i] - top - h / 8.0) / (h * .75), 0, 1);
                var c = colors[i];
                return Math.Abs(c.R - (a.R + (b.R - a.R) * t)) <= 28 && Math.Abs(c.G - (a.G + (b.G - a.G) * t)) <= 28
                    && Math.Abs(c.B - (a.B + (b.B - a.B) * t)) <= 28;
            });
            return fit >= pool.Length * .85 ? (a, b) : null;
        }
    }
}
