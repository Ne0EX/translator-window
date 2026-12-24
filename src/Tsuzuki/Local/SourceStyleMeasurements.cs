using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;

namespace Tsuzuki.Local;

internal static class SourceStyleMeasurements
{
    // T19/T20 colour tolerances: DeltaE00 10 is one flat colour, 12 is its
    // permitted core spread, 18 separates accents, and 20 proves changed ink.
    // The smaller DeltaE00 3 ring/ground test rejects merely reconstructed art.
    internal sealed record Glyph(int Id, int[] Pixels, Rect Bounds);
    internal sealed class AccentScan
    {
        internal (byte[] Source, byte[] Clean, bool[]? Excluded, System.Drawing.Rectangle Scope)? Key;
        internal bool[]? Ink;
        internal Glyph[]? Components;
    }
    private readonly record struct Sample(int Index, int Glyph, double X, double Y, Color Color);
    private sealed record Gradient(Paint Paint, double Error, double R2);
    private static readonly (int X, int Y)[] Neighbors = { (-1, -1), (0, -1), (1, -1), (-1, 0), (1, 0), (-1, 1), (0, 1), (1, 1) };

    internal sealed record AccentCell(string Text, Color Color, double Spread, bool Known = true);

    // Component recovery supplies actual core/rim ownership; detector support never enters this path.
    internal static SourceStyleEvidence RecoveredPaint(byte[] pixels, int width, int height, byte[] labels,
        int stride, string text, bool vertical, SourceStyleEvidence measured, CancellationToken token)
    {
        var core = labels.Select(value => value == 1).ToArray();
        var owned = Enumerable.Range(0, labels.Length).Where(i => core[i]).ToArray();
        if (owned.Length == 0) return measured;
        var mode = owned.GroupBy(i => { var c = At(pixels, i); return (c.R >> 4, c.G >> 4, c.B >> 4); })
            .MaxBy(group => group.Count())!;
        Color fill = MedianColor(mode.Select(i => At(pixels, i)));
        var rim = labels.Select(value => value == 2).ToArray();
        var rimPixels = Enumerable.Range(0, labels.Length).Where(i => rim[i]).ToArray();
        Stroke[] outlines = Array.Empty<Stroke>();
        if (rimPixels.Length > 0 && measured.LetterHeight is > 0)
        {
            var distance = Distance(rim, width, height, token);
            var ridges = RidgeWidths(distance, Thin(rim, width, height, token), width, height);
            if (ridges.Length > 0) outlines = new[] { new Stroke(MedianColor(rimPixels.Select(i => At(pixels, i))),
                Median(ridges) * stride / measured.LetterHeight.Value) };
        }
        var footprint = Bounds(owned, width);
        int[] starts = System.Globalization.StringInfo.ParseCombiningCharacters(text);
        double pitch = (vertical ? footprint.Height : footprint.Width) / Math.Max(1, starts.Length);
        var cells = new List<List<Glyph>>();
        double Along(Glyph g) => vertical ? g.Bounds.Top + g.Bounds.Height / 2 : g.Bounds.Left + g.Bounds.Width / 2;
        foreach (var glyph in Components(core, width, height, token).OrderBy(Along))
        {
            if (cells.Count == 0 || Along(glyph) - cells[^1].Average(Along) > .6 * pitch) cells.Add(new());
            cells[^1].Add(glyph);
        }
        var observations = cells.Count == starts.Length ? cells.Select((cell, i) => {
            var colors = cell.SelectMany(g => g.Pixels).Where(j => j % width > 0 && j % width < width - 1
                && j >= width && j < labels.Length - width && Neighbors.All(n => core[j + n.Y * width + n.X]))
                .Select(j => At(pixels, j)).ToArray();
            if (colors.Length == 0) return new AccentCell(text[starts[i]..(i + 1 < starts.Length ? starts[i + 1] : text.Length)],
                fill, 0, Known: false);
            var median = MedianColor(colors);
            return new AccentCell(text[starts[i]..(i + 1 < starts.Length ? starts[i + 1] : text.Length)], median,
                Quantile(colors.Select(c => DeltaE(c, median)).Order().ToArray(), .9));
        }).ToArray() : null;
        var accents = ClassifyAccents(observations, out var baseFill, out var reason);
        fill = baseFill ?? fill;
        return measured with { Foreground = fill, Fill = new Paint(new[] { fill }, 0), ForegroundGradient = null,
            Outline = outlines.FirstOrDefault()?.Color, OutlineRatio = outlines.FirstOrDefault()?.Width, Outlines = outlines,
            Accents = accents, UnknownReasons = (measured.UnknownReasons ?? Array.Empty<string>())
                .Where(r => !r.StartsWith("fill:") && !r.StartsWith("outlines:")).Append("recovered-runs:" + reason).ToArray() };
    }

    internal static SourceAccent[] MeasureAccents(byte[] pixels, int width, int height, System.Drawing.Rectangle line,
        string text, bool vertical, Color dominant, CancellationToken token = default,
        System.Drawing.Rectangle? scope = null, byte[]? clean = null, bool[]? excluded = null)
        => ClassifyAccents(MeasureAccentCells(pixels, width, height, line, text, vertical, token, scope, clean, excluded),
            out _, out _);

    // Only the source-minus-cleaned lettering supplies colour; unchanged art cannot become an accent.
    internal static AccentCell[]? MeasureAccentCells(byte[] pixels, int width, int height, System.Drawing.Rectangle line,
        string text, bool vertical, CancellationToken token = default,
        System.Drawing.Rectangle? scope = null, byte[]? clean = null, bool[]? excluded = null, bool recoverOutline = true,
        AccentScan? scan = null)
    {
        var sample = scope ?? line;
        var image = new System.Drawing.Rectangle(0, 0, width, height);
        if (width <= 0 || height <= 0 || pixels.LongLength != (long)width * height * 4
            || line.Width <= 0 || line.Height <= 0 || !image.Contains(line) || !sample.Contains(line) || !image.Contains(sample)
            || (long)sample.Width * sample.Height > SourceStyleCache.MaxRegionPixels || string.IsNullOrWhiteSpace(text)
            || clean is null || clean.LongLength != pixels.LongLength
            || excluded is not null && excluded.LongLength != (long)width * height) return null;
        int[] elements = System.Globalization.StringInfo.ParseCombiningCharacters(text);
        int[] starts = elements.Where(i => !char.IsWhiteSpace(text[i])).ToArray();
        if (starts.Length < 1 || starts.Length > 128) return null;
        int extent = vertical ? line.Height : line.Width;
        double em = extent / (double)starts.Length;
        scan ??= new AccentScan();
        if (scan.Key != (pixels, clean, excluded, sample))
        { scan.Key = (pixels, clean, excluded, sample); scan.Ink = null; scan.Components = null; }
        var ink = scan.Ink ?? new bool[sample.Width * sample.Height];
        if (scan.Ink is null)
        {
        for (int y = sample.Top; y < sample.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = sample.Left; x < sample.Right; x++)
            {
                int index = y * width + x;
                if (pixels[index * 4 + 3] != 255 || clean[index * 4 + 3] != 255) return null;
                int at = index * 4;
                if (excluded?[index] != true
                    && (pixels[at] != clean[at] || pixels[at + 1] != clean[at + 1] || pixels[at + 2] != clean[at + 2])
                    && Separated(At(pixels, index), At(clean, index), 20))
                    ink[(y - sample.Top) * sample.Width + x - sample.Left] = true;
            }
        }
        scan.Ink = ink;
        }
        double Along(Glyph g) => vertical ? g.Bounds.Top + g.Bounds.Height / 2 : g.Bounds.Left + g.Bounds.Width / 2;
        double Across(Glyph g) => vertical ? g.Bounds.Width : g.Bounds.Height;
        var components = (scan.Components ??= Components(ink, sample.Width, sample.Height, token).ToArray()).Where(g =>
            g.Bounds.Left > 0 && g.Bounds.Top > 0 && g.Bounds.Right < sample.Width && g.Bounds.Bottom < sample.Height
            && line.Contains(sample.Left + (int)(g.Bounds.Left + g.Bounds.Width / 2),
                sample.Top + (int)(g.Bounds.Top + g.Bounds.Height / 2))).ToArray();

        // A character cell can contain small kana, a long-vowel mark, or detached dots.
        // Keep every owned component; nearby pieces share the same character cell.
        var cells = new List<List<Glyph>>();
        foreach (var component in components.OrderBy(Along))
        {
            // T20 section 2 groups component centres within 0.6 em along the reading axis.
            if (cells.Count == 0 || Along(component) - cells[^1].Average(Along) > .6 * em)
                cells.Add(new List<Glyph>());
            cells[^1].Add(component);
        }
        // Matching component counts do not prove fill ownership when outlines include reconstructed art.
        if (recoverOutline)
        {
            int SourceIndex(int i) => (sample.Top + i / sample.Width) * width + sample.Left + i % sample.Width;
            var colors = Enumerable.Range(0, ink.Length).Select(i => At(pixels, SourceIndex(i))).ToArray();
            var palette = new List<Color>();
            var pieces = new List<Glyph>();
            var modes = Enumerable.Range(0, ink.Length).Where(i => ink[i]
                && line.Contains(sample.Left + i % sample.Width, sample.Top + i / sample.Width))
                .GroupBy(i => (colors[i].R >> 4, colors[i].G >> 4, colors[i].B >> 4))
                // T20 section 2 requires 48 core pixels before a colour is reliable.
                .Where(group => group.Count() >= 48).OrderByDescending(group => group.Count());
            foreach (var mode in modes)
            {
                token.ThrowIfCancellationRequested();
                Color color = MedianColor(mode.Select(i => colors[i]));
                if (palette.Any(prior => DeltaE(prior, color) <= 10)) continue;
                palette.Add(color);
                var fill = colors.Select(c => Within(c, color, 12)).ToArray();
                var family = new List<(Glyph Glyph, bool Outline)>();
                foreach (var glyph in Components(fill, sample.Width, sample.Height, token))
                {
                    var b = glyph.Bounds;
                    if (b.Left <= 0 || b.Top <= 0 || b.Right >= sample.Width || b.Bottom >= sample.Height
                        || (vertical ? b.Height : b.Width) > em * 1.5
                        || Across(glyph) < (vertical ? line.Width : line.Height) * .5
                        || Across(glyph) > (vertical ? line.Width : line.Height) * 1.5
                        || !line.Contains(sample.Left + (int)(b.Left + b.Width / 2), sample.Top + (int)(b.Top + b.Height / 2))
                        || glyph.Pixels.Any(i => excluded?[SourceIndex(i)] == true)
                        || !glyph.Pixels.Any(i => ink[i])) continue;
                    var normals = new List<int[]>();
                    foreach (int i in glyph.Pixels)
                    {
                        int x = i % sample.Width, y = i / sample.Width;
                        double nx = 0, ny = 0;
                        foreach (var offset in Neighbors)
                            if (!fill[i + offset.Y * sample.Width + offset.X]) { nx += offset.X; ny += offset.Y; }
                        double norm = Math.Sqrt(nx * nx + ny * ny);
                        if (norm < .1) continue;
                        nx /= norm; ny /= norm;
                        var ray = new List<int>();
                        // The existing two-pixel contour reach plus one antialias transition pixel.
                        for (double step = .5; step <= 3; step += .5)
                        {
                            int sx = (int)Math.Floor(x + .5 + nx * step), sy = (int)Math.Floor(y + .5 + ny * step);
                            if (sx < 0 || sx >= sample.Width || sy < 0 || sy >= sample.Height) break;
                            int next = sy * sample.Width + sx;
                            if (Separated(colors[next], color, 20)) ray.Add(next);
                        }
                        normals.Add(ray.Distinct().ToArray());
                    }
                    var ring = normals.SelectMany(ray => ray).Distinct().ToArray();
                    bool outlined = false;
                    if (ring.Length > 0)
                    {
                        var ringModes = ring.GroupBy(i => (colors[i].R >> 4, colors[i].G >> 4, colors[i].B >> 4));
                        foreach (var ringMode in ringModes)
                        {
                            Color outer = MedianColor(ringMode.Select(i => colors[i]));
                            // A supermajority of contour normals must see the same ring, allowing
                            // counters, sharp corners and occlusion on the remaining boundary.
                            if (normals.Count(ray => ray.Any(i => DeltaE(colors[i], outer) <= 10)) < normals.Count * .7) continue;
                            var same = ring.Where(i => DeltaE(colors[i], outer) <= 10).ToArray();
                            if (same.Count(i => DeltaE(colors[i], At(clean, SourceIndex(i))) >= 3) < same.Length * .9) continue;
                            outlined = true; break;
                        }
                    }
                    family.Add((glyph, outlined));
                }
                // A matching fill family can include a weakly sampled glyph on similar-coloured art.
                if (family.Count(item => item.Outline) * 2 > family.Count)
                    pieces.AddRange(family.Select(item => item.Glyph));
            }
            var outlinedCells = new List<List<Glyph>>();
            foreach (var component in pieces.OrderBy(Along))
            {
                if (outlinedCells.Count == 0 || Along(component) - outlinedCells[^1].Average(Along) > .6 * em)
                    outlinedCells.Add(new List<Glyph>());
                outlinedCells[^1].Add(component);
            }
            if (outlinedCells.Count == starts.Length) cells = outlinedCells;
        }


        if (cells.Count != starts.Length) return null;
        var distance = Distance(ink, sample.Width, sample.Height, token);
        var result = new AccentCell[cells.Count];
        for (int cell = 0; cell < cells.Count; cell++)
        {
            var colors = cells[cell].SelectMany(g => g.Pixels).Distinct().Where(i => distance[i] > 1)
                .Select(i => At(pixels, (sample.Top + i / sample.Width) * width + sample.Left + i % sample.Width)).ToArray();
            // T20 core support and spread: a few pixels or an internally graded glyph cannot prove flat paint.
            bool known = colors.Length >= 48;
            Color color = known ? MedianColor(colors) : default;
            double spread = known ? Quantile(colors.Select(c => DeltaE(c, color)).Order().ToArray(), .9) : 0;
            int start = starts[cell], element = Array.IndexOf(elements, start);
            int end = element + 1 == elements.Length ? text.Length : elements[element + 1];
            result[cell] = new AccentCell(text[start..end].TrimEnd(), color, spread, known);
        }
        return result;
    }

    internal static SourceAccent[] ClassifyAccents(IReadOnlyList<AccentCell>? cells, out Color? baseFill, out string reason,
        Color? reference = null)
    {
        baseFill = null; reason = "cell-count-mismatch";
        var empty = Array.Empty<SourceAccent>();
        if (cells is null || cells.Count == 0) return empty;
        var known = cells.Where(c => c.Known).ToArray();
        if (known.Length == 0) { reason = "unknown"; return empty; }
        Color median = MedianColor(known.Select(c => c.Color));
        // T20 section 2, in order: uniform, smooth gradient, then sparse flat accents.
        if (known.Length == cells.Count && cells.All(c => c.Spread <= 12 && DeltaE(c.Color, median) <= 10))
        { baseFill = median; reason = "uniform"; return empty; }
        // Missing colours retain their positions, so a gap cannot turn a smooth ramp into an accent.
        var samples = cells.Select((c, i) => new Sample(i, i, i, 0, c.Color)).Where(c => cells[c.Index].Known).ToArray();
        var steps = samples.Zip(samples.Skip(1), (a, b) => DeltaE(a.Color, b.Color) / (b.X - a.X)).ToArray();
        // Two or three colours can fit a line without proving a progression.
        // Four samples provide two residual degrees of freedom for the fitted ramp.
        if (samples.Length >= 4 && steps.Max() <= 2 * Median(steps))
        {
            var gradient = BestGradient(samples, samples.Select(c => new Point(c.X, c.Y)).ToArray());
            if (gradient is { R2: >= .8 }) { reason = "gradient"; return empty; }
        }
        var group = reference is { } body ? known.Where(c => c.Spread <= 12 && DeltaE(c.Color, body) <= 10).ToArray()
            : known.Select(c => known.Where(other => DeltaE(c.Color, other.Color) <= 10).ToArray())
                .OrderByDescending(items => items.Length).First();
        if (group.Length == 0 || reference is null && group.Length * 2 < cells.Count) { reason = "mixed"; return empty; }
        baseFill = MedianColor(group.Select(c => c.Color));
        Color dominant = baseFill.Value;
        var candidates = cells.Select(c => c.Known && DeltaE(c.Color, dominant) >= 18).ToArray();
        if (cells.Where((c, i) => c.Known && !candidates[i]).Any(c => DeltaE(c.Color, dominant) > 10)
            || cells.Where((c, i) => candidates[i]).Any(c => c.Spread > 12))
        { reason = "mixed"; return empty; }
        var runs = new List<SourceAccent>();
        var colors = new List<Color>();
        for (int start = 0; start < cells.Count;)
        {
            if (!candidates[start]) { start++; continue; }
            int end = start + 1;
            while (end < cells.Count && candidates[end] && DeltaE(cells[start].Color, cells[end].Color) <= 8) end++;
            Color before = start > 0 && cells[start - 1].Known ? cells[start - 1].Color : dominant;
            Color after = end < cells.Count && cells[end].Known ? cells[end].Color : dominant;
            if (Enumerable.Range(start, end - start).Any(i => DeltaE(cells[i].Color,
                Interpolate(new[] { before, after }, (i - start + 1d) / (end - start + 1))) < 12))
            { reason = "mixed"; return empty; }
            Color color = MedianColor(cells.Skip(start).Take(end - start).Select(c => c.Color));
            runs.Add(new SourceAccent(string.Concat(cells.Skip(start).Take(end - start).Select(c => c.Text)), color));
            if (colors.All(c => DeltaE(c, color) > 8)) colors.Add(color);
            start = end;
        }
        if (runs.Count > 4 || colors.Count > 3 || reference is null && candidates.Count(value => value) * 2 > cells.Count)
        { reason = "too-many-runs"; return empty; }
        reason = runs.Count == 0 ? "mixed" : "accents";
        return runs.ToArray();
    }

    // Group disconnected components by character cell before measuring lettering height.
    internal static double? MeasureLineWeight(byte[] source, byte[] clean, int width, int height,
        System.Drawing.Rectangle line, bool vertical, out Color? baseInk, CancellationToken token = default, bool[]? excluded = null,
        int characterCount = 0, double? referenceEmPixels = null)
        => MeasureLineTraits(source, clean, width, height, line, vertical, out baseInk, token, excluded,
            characterCount, referenceEmPixels)?.NormalizedStroke;

    internal static SourceStyleEvidence? MeasureLineTraits(byte[] source, byte[] clean, int width, int height,
        System.Drawing.Rectangle line, bool vertical, out Color? baseInk, CancellationToken token = default, bool[]? excluded = null,
        int characterCount = 0, double? referenceEmPixels = null, Paint? knownFill = null, double? referenceCellPixels = null,
        bool measureOutlineAbsence = true, bool recoverFragmentedCells = false)
    {
        var measured = MeasureLineTraitsCore(source, clean, width, height, line, vertical, out baseInk, token, excluded,
            characterCount, referenceEmPixels, knownFill, referenceCellPixels, measureOutlineAbsence, recoverFragmentedCells, false, false);
        if (referenceEmPixels is not null || measured?.StrokeEm is not null
            || measured?.LineRidgeRatios is { } ratios && ThaiFaceMatcher.LineRidgeWeight(ratios) is not null) return measured;
        if (measured?.UnknownReasons?.Any(reason => reason is "weight:resolution" or "weight:unstable" or "patch-line:cells" or "patch-line:components") != true)
            return measured;
        foreach (bool enclosed in new[] { false, true })
        {
            if (enclosed && knownFill is not null) break;
            var recovered = MeasureLineTraitsCore(source, clean, width, height, line, vertical, out _, token, excluded,
                characterCount, referenceEmPixels, knownFill, referenceCellPixels, false, recoverFragmentedCells, true, enclosed);
            if (recovered?.StrokeEm is not { } stroke) continue;
            return measured! with { StrokeEm = stroke, Contrast = recovered.Contrast, LetterHeight = recovered.LetterHeight,
                WeightClass = ThaiFonts.ClassifyWeight(stroke),
                WeightSource = enclosed ? "patch-enclosed" : "patch-coverage",
                UnknownReasons = measured.UnknownReasons!.Where(reason => !reason.StartsWith("weight:", StringComparison.Ordinal)
                    && reason is not ("patch-line:cells" or "patch-line:components")).ToArray() };
        }
        return measured;
    }

    internal static SourceStyleEvidence? MeasureDisplayTraits(byte[] source, byte[] clean, int width, int height,
        System.Drawing.Rectangle bounds, bool vertical, CancellationToken token, bool[] excluded,
        int characterCount, Paint? knownFill, double? referenceCellPixels, bool measureOutlineAbsence, bool recoverFragmentedCells)
    {
        var paint = MeasureLineTraits(source, clean, width, height, bounds, vertical, out _, token, excluded,
            characterCount, knownFill: knownFill, referenceCellPixels: referenceCellPixels,
            measureOutlineAbsence: measureOutlineAbsence, recoverFragmentedCells: recoverFragmentedCells);
        // Paint ownership cannot establish weight across merged columns or unresolved sampled strokes.
        var weight = MeasureBodyTraits(source, clean, width, height, bounds, vertical, token, excluded, display: true);
        // Weight does not depend on the OCR's reading-axis hint being correct either; mirror the paint retry.
        if (weight is null && vertical != (bounds.Height > bounds.Width))
            weight = MeasureBodyTraits(source, clean, width, height, bounds, !vertical, token, excluded, display: true);
        // A multi-row title fails the whole-box paint cells; its rows still measure the rim it shares.
        var rimmed = paint?.Outlines is null && weight?.Outline is not null ? weight : paint;
        return (paint ?? SourceStyleEvidence.Unknown) with {
            Outline = rimmed?.Outline, OutlineRatio = rimmed?.OutlineRatio, Outlines = rimmed?.Outlines,
            StrokeEm = weight?.StrokeEm, NormalizedStroke = null, LineRidgeRatios = new double?[] { null },
            WeightClass = weight?.StrokeEm is { } stroke ? ThaiFonts.ClassifyWeight(stroke) : null,
            WeightSource = weight?.StrokeEm is not null ? "patch-columns" : null,
            Contrast = weight?.Contrast ?? paint?.Contrast,
            UnknownReasons = (paint?.UnknownReasons ?? Array.Empty<string>())
                .Where(reason => !reason.StartsWith("weight:", StringComparison.Ordinal))
                .Concat(weight is null ? new[] { "weight:columns-unresolved" } : Array.Empty<string>()).ToArray() };
    }

    /// <summary>
    /// The clean ground for a display region's paint difference: the flat fill of the region's closed container, which is
    /// exact where a painted patch is a shade off and hides a rim of nearly its colour. Without one the delivered patch when it
    /// reproduces the source outside every lettering box, otherwise null.
    /// </summary>
    internal static (System.Drawing.Rectangle Bounds, byte[] Bgra)? DisplayGround(byte[] pixels, int width, int height,
        System.Drawing.Rectangle source, System.Drawing.Rectangle lettering, IReadOnlyList<System.Drawing.Rectangle> boxes,
        (System.Drawing.Rectangle Bounds, byte[] Bgra) delivered, Func<int, bool> reserveFlood, CancellationToken token)
    {
        var crop = System.Drawing.Rectangle.Intersect(delivered.Bounds, System.Drawing.Rectangle.Inflate(lettering, 6, 6));
        int stride = 1;
        while ((long)((crop.Width + stride - 1) / stride) * ((crop.Height + stride - 1) / stride) > SourceStyleCache.MaxRegionPixels) stride++;
        var others = boxes.Where(box => box != source && box.IntersectsWith(crop)).ToArray();
        long margin = 0, marginInk = 0, inside = 0, insideInk = 0;
        for (int y = crop.Top; y < crop.Bottom; y += stride)
        {
            token.ThrowIfCancellationRequested();
            for (int x = crop.Left; x < crop.Right; x += stride)
            {
                if (others.Any(box => box.Contains(x, y))) continue;
                bool ink = Separated(At(pixels, y * width + x),
                    At(delivered.Bgra, (y - delivered.Bounds.Y) * delivered.Bounds.Width + x - delivered.Bounds.X), 20);
                if (source.Contains(x, y)) { inside++; if (ink) insideInk++; }
                else { margin++; if (ink) marginInk++; }
            }
        }
        // The measurement counts every separated pixel as ink: false ink over half as common as claimed ink makes the mask mostly false.
        bool faithful = marginInk == 0 || inside == 0 || (double)marginInk / margin < .5 * insideInk / inside;
        var fallback = faithful ? delivered : ((System.Drawing.Rectangle, byte[])?)null;
        var image = new System.Drawing.Rectangle(0, 0, width, height);
        if (!image.Contains(source) || !SourceCover.IsWithinBudget(source)) return fallback;
        // The same closed-container flood the cover pass and role preparation use, with their search window.
        var footprint = SourceCover.TryCreate(pixels, width, height, width * 4, source,
            System.Drawing.Rectangle.Intersect(image, System.Drawing.Rectangle.Inflate(source, 6, 6)), token);
        int searchX = Math.Max(96, Math.Max(source.Width, source.Height)), searchY = Math.Max(96, source.Height);
        System.Drawing.Rectangle search;
        do
        {
            search = System.Drawing.Rectangle.Intersect(image, System.Drawing.Rectangle.Inflate(source, searchX, searchY));
            if (SourceCover.IsWithinBudget(search) || searchX == 0 && searchY == 0) break;
            searchX /= 2; searchY /= 2;
        } while (true);
        var plan = SourceCover.TryCreateBubble(pixels, width, height, source, search, footprint, boxes, reserveFlood, token);
        return plan is { Classification: SourceCoverClass.Plain } ? (crop, plan.Ground(pixels, width, crop)) : fallback;
    }

    internal static SourceStyleEvidence? MeasureBodyTraits(byte[] source, byte[] clean, int width, int height,
        System.Drawing.Rectangle bounds, bool vertical, CancellationToken token, bool[] excluded, bool display = false)
    {
        long area = (long)width * height;
        if (width < 3 || height < 3 || area > SourceStyleCache.MaxRegionPixels || source.LongLength != area * 4
            || clean.LongLength != source.LongLength || excluded.LongLength != area || bounds.Width < 3 || bounds.Height < 3
            || !new System.Drawing.Rectangle(0, 0, width, height).Contains(bounds)) return null;
        // Whitespace separates text columns and furigana before character pitch is measured.
        int cross = vertical ? bounds.Width : bounds.Height;
        var occupied = new bool[cross];
        for (int y = bounds.Top; y < bounds.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = bounds.Left; x < bounds.Right; x++)
            {
                int i = y * width + x;
                int at = i * 4;
                if (source[at] == clean[at] && source[at + 1] == clean[at + 1] && source[at + 2] == clean[at + 2]) continue;
                if (!excluded[i] && Separated(At(source, i), At(clean, i), 20))
                    occupied[vertical ? x - bounds.Left : y - bounds.Top] = true;
            }
        }
        var strips = new List<(int Start, int End)>();
        for (int i = 0; i < cross; i++)
        {
            if (!occupied[i]) continue;
            int start = i;
            while (i + 1 < cross && (occupied[i + 1] || i + 2 < cross && occupied[i + 2])) i++;
            strips.Add((start, i + 1));
        }
        if (strips.Count == 0) return null;
        int largest = strips.Max(strip => strip.End - strip.Start);
        var measured = new List<SourceStyleEvidence>();
        int unresolved = 0;
        foreach (var strip in strips.Where(strip => strip.End - strip.Start >= largest * .5))
        {
            var line = vertical ? new System.Drawing.Rectangle(bounds.Left + strip.Start, bounds.Top, strip.End - strip.Start, bounds.Height)
                : new System.Drawing.Rectangle(bounds.Left, bounds.Top + strip.Start, bounds.Width, strip.End - strip.Start);
            double cell = strip.End - strip.Start;
            int count = Math.Max(3, (int)Math.Ceiling((vertical ? line.Height : line.Width) / cell));
            // Body has no display-role cue: unresolved opaque cores must not promote ordinary small dialogue.
            var core = MeasureLineTraitsCore(source, clean, width, height, line, vertical, out _, token, excluded,
                count, null, null, cell, false, true, false, false);
            if (core is null || core.UnknownReasons?.Any(reason => reason is "weight:resolution" or "weight:unstable"
                || reason.StartsWith("patch-line:", StringComparison.Ordinal)) == true)
            {
                if (!display) return null;
                unresolved++; continue;
            }
            var traits = MeasureLineTraitsCore(source, clean, width, height, line, vertical, out _, token, excluded,
                count, null, null, cell, true, true, true, false);
            if (traits?.StrokeEm is null) { if (!display) return null; unresolved++; continue; }
            measured.Add(traits);
        }
        // A title's unmeasurable minority line (a smaller subtitle row) cannot erase its agreeing majority; a tie is not agreement.
        if (measured.Count <= unresolved || measured.Any(item => ThaiFonts.ClassifyWeight(item.StrokeEm!.Value) != ThaiFonts.ClassifyWeight(measured[0].StrokeEm!.Value))
            || (measured.Max(item => item.StrokeEm!.Value) - measured.Min(item => item.StrokeEm!.Value)) / measured.Max(item => item.StrokeEm!.Value) > .2) return null;
        // A display title's rows share one rim: every measured row must find it in one colour.
        var rim = display && measured.All(item => item.Outlines is [_] && DeltaE(item.Outline!.Value, measured[0].Outline!.Value) <= 10)
            ? measured[0].Outlines![0] with { Width = Median(measured.Select(item => item.OutlineRatio!.Value)) } : null;
        return new SourceStyleEvidence(StrokeEm: Median(measured.Select(item => item.StrokeEm!.Value)),
            Outline: rim?.Color, OutlineRatio: rim?.Width,
            Contrast: measured.All(item => item.Contrast is not null) ? Median(measured.Select(item => item.Contrast!.Value)) : null,
            Foreground: measured.All(item => item.Foreground is { } color && DeltaE(color, measured[0].Foreground!.Value) <= 10) ? measured[0].Foreground : null,
            Outlines: measured.All(item => item.Outlines is { Length: 0 }) ? Array.Empty<Stroke>() : rim is not null ? new[] { rim } : null,
            WeightSource: "patch-body");
    }

    private static SourceStyleEvidence? MeasureLineTraitsCore(byte[] source, byte[] clean, int width, int height,
        System.Drawing.Rectangle line, bool vertical, out Color? baseInk, CancellationToken token, bool[]? excluded,
        int characterCount, double? referenceEmPixels, Paint? knownFill, double? referenceCellPixels,
        bool measureOutlineAbsence, bool recoverFragmentedCells, bool recoverEdges, bool enclosedInk)
    {
        static SourceStyleEvidence Unknown(string reason) => new(UnknownReasons: new[] { "patch-line:" + reason });
        baseInk = null;
        long area = (long)width * height;
        if (width < 3 || height < 3 || area > SourceStyleCache.MaxRegionPixels || source.LongLength != area * 4
            || clean.LongLength != area * 4 || excluded is not null && excluded.LongLength != area
            || line.Width < 3 || line.Height < 3
            || !(new System.Drawing.Rectangle(0, 0, width, height)).Contains(line)) return Unknown("dimensions");
        var candidates = new List<int>();
        var inkCandidates = new List<int>();
        bool unusableBoundary = false;
        for (int y = line.Top; y < line.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = line.Left; x < line.Right; x++)
            {
                int i = y * width + x;
                if (excluded?[i] == true) continue;
                bool boundary = x == 0 || y == 0 || x == width - 1 || y == height - 1;
                if (source[i * 4 + 3] != 255 || clean[i * 4 + 3] != 255)
                {
                    if (!boundary) return Unknown("nonopaque");
                    unusableBoundary = true;
                    continue;
                }
                int offset = i * 4;
                if (source[offset] == clean[offset] && source[offset + 1] == clean[offset + 1] && source[offset + 2] == clean[offset + 2]) continue;
                Color color = At(source, i);
                if (Separated(color, At(clean, i), 20))
                {
                    candidates.Add(i);
                    if (!boundary) inkCandidates.Add(i);
                }
            }
        }
        if (inkCandidates.Count < 30 || referenceCellPixels is null && knownFill is null && inkCandidates.Count > line.Width * line.Height * .5) return Unknown("changed-support");
        var changedInk = new bool[(int)area];
        foreach (int i in candidates) changedInk[i] = true;
        var innerInk = InkInner(source, changedInk, width, requireCore: referenceCellPixels is not null)?.Fill;
        var mode = inkCandidates.Where(i => knownFill is { } paint
                ? paint.Stops.Any(color => Within(At(source, i), color, 12)) : innerInk is null || innerInk[i])
            .GroupBy(i => { var c = At(source, i); return (c.R >> 4, c.G >> 4, c.B >> 4); })
            .OrderByDescending(group => group.Count()).FirstOrDefault();
        if (mode is null || mode.Count() < 20) return Unknown("fill-mode");
        Color ink = MedianColor(mode.Select(i => At(source, i)));
        Color? edgeGround = null;
        if (recoverEdges)
        {
            var other = Enumerable.Range(line.Top, line.Height).SelectMany(y => Enumerable.Range(line.Left, line.Width).Select(x => y * width + x))
                .Where(i => excluded?[i] != true && !Within(At(source, i), ink, 12)).Select(i => At(source, i)).ToArray();
            if (other.Length < 30) return Unknown("edge-ground");
            edgeGround = MedianColor(other);
            ink = inkCandidates.GroupBy(i => { var c = At(source, i); return (c.R >> 4, c.G >> 4, c.B >> 4); })
                .Where(group => group.Count() >= 20).Select(group => MedianColor(group.Select(i => At(source, i))))
                .OrderByDescending(color => DeltaE(color, edgeGround.Value)).First();
            if (DeltaE(ink, edgeGround.Value) < 20) return Unknown("edge-contrast");
            if (enclosedInk) { var outer = ink; ink = edgeGround.Value; edgeGround = outer; }
        }
        baseInk = ink;
        var mask = new bool[(int)area];
        // Resolve whole source-color components before applying the OCR/support bounds.
        var palette = new Dictionary<int, bool>();
        for (int i = 0; i < area; i++)
        {
            int offset = i * 4;
            if (source[offset + 3] != 255) continue;
            int rgb = source[offset] | source[offset + 1] << 8 | source[offset + 2] << 16;
            if (!palette.TryGetValue(rgb, out bool matches))
            {
                Color color = At(source, i);
                matches = Within(color, ink, 12);
                if (edgeGround is { } ground)
                {
                    double dr = ink.R - ground.R, dg = ink.G - ground.G, db = ink.B - ground.B;
                    double alpha = Math.Clamp(((color.R - ground.R) * dr + (color.G - ground.G) * dg + (color.B - ground.B) * db)
                        / (dr * dr + dg * dg + db * db), 0, 1);
                    var blend = Color.FromRgb((byte)Math.Round(ground.R + alpha * dr), (byte)Math.Round(ground.G + alpha * dg), (byte)Math.Round(ground.B + alpha * db));
                    // The half-coverage contour includes antialiasing without treating a nearby art colour as ink.
                    matches = alpha >= .5 && Within(color, blend, 12);
                }
                palette[rgb] = matches;
            }
            mask[i] = matches;
        }
        if (unusableBoundary || characterCount < 2 || characterCount > 128) return Unknown("line-evidence");
        double cell = referenceCellPixels is > 0 && double.IsFinite(referenceCellPixels.Value)
            ? referenceCellPixels.Value : (vertical ? line.Height : line.Width) / (double)characterCount;
        var components = Components(mask, width, height, token).Where(component =>
        {
            var bounds = component.Bounds;
            if (bounds.Left <= 0 || bounds.Top <= 0 || bounds.Right >= width || bounds.Bottom >= height
                || (bounds.Left + bounds.Width / 2 < line.Left || bounds.Left + bounds.Width / 2 >= line.Right || bounds.Top + bounds.Height / 2 < line.Top || bounds.Top + bounds.Height / 2 >= line.Bottom)
                || (vertical ? bounds.Height : bounds.Width) > cell * 1.5
                || (vertical ? bounds.Width : bounds.Height) > (vertical ? line.Width : line.Height) * 1.5
                || component.Pixels.Any(i => excluded?[i] == true || clean[i * 4 + 3] != 255)) return false;
            var core = component.Pixels.Where(i => mask[i - 1] && mask[i + 1]
                && mask[i - width] && mask[i + width]).ToArray();
            if (enclosedInk)
            {
                var edge = component.Pixels.Where(i => Neighbors.Any(offset => !mask[i + offset.Y * width + offset.X])).ToArray();
                return core.Length > 0 && edge.Length > 0 && edge.Count(i => Neighbors.Any(offset =>
                    changedInk[i + offset.Y * width + offset.X])) >= edge.Length * .9;
            }
            return core.Length > 0 && core.Count(i => Separated(At(source, i), At(clean, i), 20)) >= core.Length * .9;
        }).ToArray();
        // Tall narrow strokes need a turn across the line axis to establish a glyph, not a rail.
        if (components.Any(component => (vertical ? component.Bounds.Width : component.Bounds.Height) > cell * 1.5))
        {
            var componentSkeleton = Thin(mask, width, height, token);
            var adjacent = new int[8];
            components = components.Where(component =>
            {
                if ((vertical ? component.Bounds.Width : component.Bounds.Height) <= cell * 1.5) return true;
                foreach (int i in component.Pixels)
                {
                    if (!componentSkeleton[i] || SkeletonNeighbors(i, componentSkeleton, width, adjacent) != 2) continue;
                    int dx = Math.Abs(adjacent[0] % width - adjacent[1] % width);
                    int dy = Math.Abs(adjacent[0] / width - adjacent[1] / width);
                    if (vertical ? dy > dx : dx > dy) return true;
                }
                return false;
            }).ToArray();
        }
        if (components.Length < 3) return Unknown("components");
        if (referenceCellPixels is not null)
        {
            // Detached Mincho strokes belong to their character cell, not a lighter font or a subtitle.
            var pieces = components;
            double Along(Glyph glyph) => vertical ? glyph.Bounds.Top + glyph.Bounds.Height / 2 : glyph.Bounds.Left + glyph.Bounds.Width / 2;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var cells = new List<List<Glyph>>();
                foreach (var component in pieces.OrderBy(Along))
                {
                    // Recover failed grouping without letting tiny detached strokes drag a complete character's centre.
                    double center = cells.Count == 0 ? 0 : attempt == 0 ? cells[^1].Average(Along)
                        : cells[^1].Sum(g => Along(g) * g.Pixels.Length) / cells[^1].Sum(g => g.Pixels.Length);
                    if (cells.Count == 0 || Along(component) - center > .6 * cell) cells.Add(new List<Glyph>());
                    cells[^1].Add(component);
                }
                components = cells.Select((group, id) => {
                    var indices = group.SelectMany(glyph => glyph.Pixels).ToArray();
                    return new Glyph(id, indices, Bounds(indices, width));
                }).ToArray();
                if (!recoverFragmentedCells) break;
                int largestCell = components.Max(component => component.Pixels.Length);
                if (components.Count(component => component.Pixels.Length >= largestCell / 5d) >= 3) break;
            }
        }
        int largest = components.Max(component => component.Pixels.Length);
        var lettering = components.Where(component => component.Pixels.Length >= largest / 5d).ToArray();
        if (lettering.Length < 3) return Unknown("cells");
        Array.Clear(mask);
        foreach (var component in lettering)
            foreach (int index in component.Pixels) mask[index] = true;
        if (referenceCellPixels is not null && mask.Count(value => value) > line.Width * line.Height * .5) return Unknown("support-area");
        var distance = Distance(mask, width, height, token);
        var skeleton = Thin(mask, width, height, token);
        var widths = RidgeWidths(distance, skeleton, width, height);
        if (widths.Length < 30) return Unknown("skeleton-count");
        double strokeWidth = Median(widths);
        // One- and two-pixel strokes are too quantized to classify reliably.
        bool unresolvedStroke = strokeWidth <= 2;
        var low = Enumerable.Repeat(int.MaxValue, characterCount).ToArray();
        var high = Enumerable.Repeat(int.MinValue, characterCount).ToArray();
        foreach (var component in lettering) foreach (int i in component.Pixels)
        {
            int x = i % width, y = i / width;
            int along = vertical ? y - line.Top : x - line.Left;
            int across = vertical ? x : y;
            int group = Math.Clamp((int)(along / cell), 0, characterCount - 1);
            low[group] = Math.Min(low[group], across);
            high[group] = Math.Max(high[group], across);
        }
        var heights = Enumerable.Range(0, characterCount).Where(i => high[i] >= low[i])
            .Select(i => high[i] - low[i] + 1).OrderBy(value => value).ToArray();
        if (heights.Length < Math.Max(3, characterCount / 2)) return Unknown("cell-count");
        // Mixed full-height ideographs and shorter kana share the same font scale.
        double letterHeight = heights[^1];
        if (letterHeight < 8 || letterHeight > Median(heights.Select(value => (double)value)) * 2) return Unknown("letter-height");
        if (referenceEmPixels is { } em && (!double.IsFinite(em) || em <= 0)) return Unknown("em");
        double ratio = strokeWidth / (referenceEmPixels ?? letterHeight);
        // Calibration supplies the actual rendered em and cannot depend on the classifier being calibrated.
        if (referenceEmPixels.HasValue) return new SourceStyleEvidence(NormalizedStroke: unresolvedStroke ? null : ratio);
        var horizontalWidths = new List<double>(); var verticalWidths = new List<double>();
        Span<int> adjacentRidges = stackalloc int[8];
        for (int i = width + 1; i < mask.Length - width - 1; i++)
        {
            if (!skeleton[i] || SkeletonNeighbors(i, skeleton, width, adjacentRidges) != 2) continue;
            int dx = Math.Abs(adjacentRidges[0] % width - adjacentRidges[1] % width);
            int dy = Math.Abs(adjacentRidges[0] / width - adjacentRidges[1] / width);
            if (dx > dy) horizontalWidths.Add(RidgeWidth(i, distance, width));
            if (dy > dx) verticalWidths.Add(RidgeWidth(i, distance, width));
        }
        // Directional medians reject intersections and antialiased tips that mimic serif contrast.
        double? contrast = null;
        bool resolvedStems = false;
        if (horizontalWidths.Count >= 30 && verticalWidths.Count >= 30)
        {
            double horizontal = Median(horizontalWidths), upright = Median(verticalWidths);
            contrast = Math.Max(horizontal, upright) / Math.Max(2, Math.Min(horizontal, upright));
            // Both widths carry one-pixel raster uncertainty; their separation must exceed that combined error.
            resolvedStems = Math.Abs(horizontal - upright) > 2;
        }
        var reasons = new List<string>();
        if (unresolvedStroke && !resolvedStems) reasons.Add("weight:resolution");
        var labels = mask.Select(value => value ? (byte)1 : (byte)0).ToArray();
        // Serif hairlines may be quantized while the independently sampled stems still resolve weight.
        double? strokeEm = unresolvedStroke && !resolvedStems ? null : MeasureStrokeEm(source, labels, mask, distance, skeleton, lettering, width, height,
            1, vertical, 0, letterHeight, token, reasons, reference: enclosedInk ? edgeGround : null,
            clean: enclosedInk ? null : clean, resolvedStems: resolvedStems, recoverRidges: recoverEdges);
        bool absentOutline = false;
        Stroke? rim = null;
        if (measureOutlineAbsence)
        {
            var outside = Distance(mask.Select(value => !value).ToArray(), width, height, token);
            // Absence needs the near transition as well as the far ground; a connected halo is not proof.
            absentOutline = true;
            foreach (int band in new[] { 1, 2, 3 })
            {
                var ring = Enumerable.Range(0, mask.Length)
                    .Where(i => outside[i] >= band - .5 && outside[i] < band + .5 && excluded?[i] != true).ToArray();
                absentOutline &= ring.Length >= 64 && ring.Count(i => ResolvedTransition(i, band)) >= ring.Length * .9;
            }
            bool ResolvedTransition(int index, int band)
            {
                var actual = At(source, index); var ground = At(clean, index);
                if (Within(actual, ground, 3)) return true;
                double dr = ink.R - ground.R, dg = ink.G - ground.G, db = ink.B - ground.B;
                double span = dr * dr + dg * dg + db * db;
                if (span == 0 || DeltaE(ink, ground) < 20) return false;
                double alpha = ((actual.R - ground.R) * dr + (actual.G - ground.G) * dg + (actual.B - ground.B) * db) / span;
                // Antialiasing must approach ground, not overshoot it as a contrasting halo does.
                if (alpha < -.05 || alpha > (band == 1 ? .9 : band == 2 ? .3 : .15)) return false;
                alpha = Math.Clamp(alpha, 0, 1);
                var blend = Color.FromRgb((byte)Math.Round(ground.R + alpha * dr),
                    (byte)Math.Round(ground.G + alpha * dg), (byte)Math.Round(ground.B + alpha * db));
                return Within(actual, blend, 12);
            }
            if (!absentOutline) rim = MeasureRim(outside);
        }
        // Presence on the same rings, with the T19 criteria MeasureOutlines applies to layered outlines.
        Stroke? MeasureRim(double[] outside)
        {
            int[] Ring(int band) => Enumerable.Range(0, mask.Length)
                .Where(i => outside[i] >= band - .5 && outside[i] < band + .5 && excluded?[i] != true).ToArray();
            bool OffGround(int[] ring) => ring.Count(i => DeltaE(At(source, i), At(clean, i)) >= 3) >= ring.Length * .9;
            (Color Colour, bool Solid, Color Ground)? Band(int band)
            {
                var ring = Ring(band);
                if (ring.Length < 64) return null;
                var colour = MedianColor(ring.Select(i => At(source, i)));
                return (colour, Quantile(ring.Select(i => DeltaE(At(source, i), colour)).Order().ToArray(), .9) <= 10 && OffGround(ring),
                    MedianColor(ring.Select(i => At(clean, i))));
            }
            // The first band may be the fill's antialiasing, as the absence test allows.
            int start = Band(1) is { Solid: true } ? 1 : 2;
            if (Band(start) is not { Solid: true } first || DeltaE(first.Colour, ink) < 20) return null;
            // A colour on the fill-to-ground blend line is antialiasing or a soft halo, not a separate paint.
            double dr = ink.R - first.Ground.R, dg = ink.G - first.Ground.G, db = ink.B - first.Ground.B, span = dr * dr + dg * dg + db * db;
            double alpha = span == 0 ? 0 : Math.Clamp(((first.Colour.R - first.Ground.R) * dr + (first.Colour.G - first.Ground.G) * dg
                + (first.Colour.B - first.Ground.B) * db) / span, 0, 1);
            if (Within(first.Colour, Color.FromRgb((byte)Math.Round(first.Ground.R + alpha * dr), (byte)Math.Round(first.Ground.G + alpha * dg),
                (byte)Math.Round(first.Ground.B + alpha * db)), 12)) return null;
            int end = start;
            while (Band(end + 1) is { Solid: true } next && DeltaE(next.Colour, first.Colour) <= 10) end++;
            // A rim separates fill from ground: one of the next two bands (one may be the rim's outer antialiasing) is ground again.
            return new[] { end + 1, end + 2 }.Any(band => Ring(band) is { Length: >= 64 } ring && !OffGround(ring))
                ? new Stroke(first.Colour, end / letterHeight) : null;
        }
        var traits = new SourceStyleEvidence(Foreground: ink, Fill: new Paint(new[] { ink }, 0),
            Outline: rim?.Color, OutlineRatio: rim?.Width,
            Outlines: absentOutline ? Array.Empty<Stroke>() : rim is not null ? new[] { rim } : null,
            NormalizedStroke: unresolvedStroke ? null : ratio, Contrast: contrast,
            // The continuous patch measurement is not the calibration raster used by the categorical bins.
            StrokeEm: strokeEm, LetterHeight: letterHeight,
            WeightSource: strokeEm is not null ? "patch-ink" : unresolvedStroke ? null : "patch-line-ridge",
            LineRidgeRatios: new double?[] { unresolvedStroke ? null : ratio },
            UnknownReasons: reasons.ToArray());
        // Qualified horizontal and vertical strokes must agree; <=2px strokes remain quantized.
        var selected = ThaiFaceMatcher.LineRidgeWeight(new[] { (double?)ratio });
        if (selected is not null)
        {
            foreach (var population in new[] { horizontalWidths, verticalWidths })
                if (population.Count >= 30 && Median(population) > 2 && ThaiFaceMatcher.LineRidgeWeight(new[] { (double?)(Median(population) / letterHeight) }) != selected)
                    return traits with { NormalizedStroke = null, LineRidgeRatios = null,
                        WeightSource = strokeEm is not null ? "patch-ink" : null };
        }
        return traits;
    }

    internal static SourceStyleEvidence? MeasurePatch(byte[] source, byte[] clean, int width, int height,
        bool? vertical = null, double? rotation = null, CancellationToken token = default, int stride = 1,
        bool[]? support = null, bool[]? excluded = null)
        => MeasurePatchAtDifference(source, clean, width, height, vertical, rotation, token, stride, support, excluded, 20)
            ?? MeasurePatchAtDifference(source, clean, width, height, vertical, rotation, token, stride, support, excluded, 40);

    internal static bool[]? ExpandedSupport(bool[] support, int width, int height, int stride, CancellationToken token)
    {
        var depth = Distance(support, width, height, token);
        var values = Enumerable.Range(0, support.Length).Where(i => support[i]).Select(i => depth[i]).Order().ToArray();
        if (values.Length == 0) return null;
        double radius = Math.Clamp(2 * Quantile(values, .75), 1, Math.Max(1, 12d / stride));
        var distance = Distance(support.Select(value => !value).ToArray(), width, height, token);
        return distance.Select(value => value <= radius).ToArray();
    }

    private static SourceStyleEvidence? MeasurePatchAtDifference(byte[] source, byte[] clean, int width, int height,
        bool? vertical, double? rotation, CancellationToken token, int stride, bool[]? support, bool[]? excluded, double minimumDifference)
    {
        long area = (long)width * height;
        if (width < 3 || height < 3 || stride < 1 || area > SourceStyleCache.MaxRegionPixels
            || source.LongLength != area * 4 || clean.LongLength != area * 4
            || support is not null && support.LongLength != area || excluded is not null && excluded.LongLength != area) return null;
        var difference = new double[(int)area]; var changed = new bool[(int)area];
        for (int i = 0; i < area; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (source[i * 4 + 3] != 255 || clean[i * 4 + 3] != 255) return null;
            difference[i] = DeltaE(At(source, i), At(clean, i));
            changed[i] = difference[i] >= minimumDifference;
        }
        var discarded = new bool[(int)area]; bool[]? supported = null;
        if (support is not null)
        {
            supported = ExpandedSupport(support, width, height, stride, token);
            if (supported is null) return null;
            for (int i = 0; i < area; i++) if (!supported[i] || excluded?[i] == true)
            { discarded[i] = changed[i] || excluded?[i] == true; changed[i] = false; }
            else supported[i] = true;
        }
        if (excluded is not null) for (int i = 0; i < area; i++)
            if (excluded[i]) { discarded[i] = true; changed[i] = false; }
        foreach (var component in Components(changed, width, height, token))
        {
            if (component.Bounds.Left != 0 && component.Bounds.Top != 0
                && component.Bounds.Right != width && component.Bounds.Bottom != height) continue;
            foreach (int i in component.Pixels) { changed[i] = false; discarded[i] = true; }
        }
        int count = changed.Count(value => value);
        if (count < 64 || count > area * .5) return null;
        var distance = Distance(changed, width, height, token);
        var depths = Enumerable.Range(0, (int)area).Where(i => changed[i]).Select(i => distance[i]).Order().ToArray();
        double deep = Quantile(depths, .75);
        var core = Enumerable.Range(0, (int)area).Where(i => changed[i] && distance[i] >= deep).ToArray();
        if (core.Length < 16) return null;
        Color Mode(IEnumerable<int> samples)
        {
            var groups = samples.GroupBy(i => { var c = At(source, i); return (c.R >> 4, c.G >> 4, c.B >> 4); });
            return MedianColor(groups.OrderByDescending(group => group.Count()).First().Select(i => At(source, i)));
        }
        Color fill = Mode(core);
        var edge = Enumerable.Range(0, (int)area).Where(i => changed[i] && distance[i] <= 1.5
            && DeltaE(At(source, i), fill) >= 15).ToArray();
        Color? outline = edge.Length >= 16 ? Mode(edge) : null;
        var labels = new byte[(int)area];
        for (int i = 0; i < area; i++) if (changed[i])
        {
            Color color = At(source, i);
            if (Within(color, fill, 15)) labels[i] = 1;
            else if (outline is { } outer && Within(color, outer, 15)) labels[i] = 2;
            else labels[i] = 4;
        }
        var near = Distance(changed.Select(value => !value).ToArray(), width, height, token);
        for (int i = 0; i < area; i++)
            if (discarded[i]) labels[i] = 5;
            else if (!changed[i] && (supported is null || supported[i]) && i / width > 0 && i / width < height - 1 && i % width > 0 && i % width < width - 1
                && difference[i] >= 3 && near[i] <= 8) labels[i] = 4;
        var measured = Measure(source, width, height, labels, stride, vertical, rotation, token, clean: clean);
        if (measured.Fill is null || measured.LetterHeight is null) return null;
        foreach (var color in measured.Fill.Stops)
        {
            var sourceColour = Enumerable.Range(0, (int)area).Select(i => Within(At(source, i), color, 15)).ToArray();
            int claimed = Enumerable.Range(0, (int)area).Count(i => changed[i] && sourceColour[i]);
            int exterior = Components(sourceColour, width, height, token)
                .Where(component => component.Bounds.Left == 0 || component.Bounds.Top == 0
                    || component.Bounds.Right == width || component.Bounds.Bottom == height)
                .Sum(component => component.Pixels.Count(i => changed[i]));
            // A colour connected to the crop exterior belongs to surrounding art, not contained lettering.
            if (claimed > 0 && exterior > claimed / 2) return null;
        }
        var ring = Enumerable.Range(0, (int)area).Where(i => !changed[i] && !discarded[i] && near[i] >= 3 && near[i] <= 6).ToArray();
        if (ring.Length >= 24 && measured.Fill is { } paint)
        {
            var ground = MedianColor(ring.Select(i => At(source, i)));
            if (paint.Stops.Any(color => DeltaE(color, ground) < 20
                || ring.Count(i => DeltaE(At(source, i), color) < 20) > ring.Length * .1))
                return null;
        }
        return measured with { WeightSource = measured.StrokeEm is null ? null : "patch-core", PatchEvidence = true };
    }

    internal static SourceStyleEvidence Measure(byte[] pixels, int width, int height, byte[] labels, int stride = 1,
        bool? vertical = null, double? rotation = null, CancellationToken token = default, string maskKind = "glyph", byte[]? clean = null)
    {
        token.ThrowIfCancellationRequested();
        long area = (long)width * height;
        var reasons = new List<string>();
        SourceStyleEvidence Unknown(string reason) => new(Vertical: vertical,
            RotationDeg: rotation is { } supplied && double.IsFinite(supplied) ? supplied : null,
            SampleStride: stride, UnknownReasons: new[] { reason });
        if (width < 3 || height < 3 || stride < 1 || area > SourceStyleCache.MaxRegionPixels || labels.LongLength != area
            || pixels.LongLength != area * 4 || rotation is { } angle && !double.IsFinite(angle)) return Unknown("mask-dimensions");
        int length = (int)area, owned = 0;
        for (int i = 0; i < length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (labels[i] > 5 || pixels[i * 4 + 3] != 255) return Unknown("mask-pixels");
            if (labels[i] is < 1 or > 4) continue;
            owned++;
            int x = i % width, y = i / width;
            if (x == 0 || y == 0 || x == width - 1 || y == height - 1) return Unknown("clipped-layer");
        }
        if (owned > area * .7) return Unknown("support-area");
        var hard = labels.Select(label => label is >= 1 and <= 3).ToArray();
        var glyphs = Components(hard, width, height, token);
        if (glyphs.Any(glyph => glyph.Pixels.Length < 6 || glyph.Bounds.Height < 3))
        {
            labels = (byte[])labels.Clone();
            foreach (var glyph in glyphs)
                if (glyph.Pixels.Length < 6 || glyph.Bounds.Height < 3)
                    foreach (int i in glyph.Pixels) { hard[i] = false; labels[i] = 5; }
            glyphs = glyphs.Where(glyph => glyph.Pixels.Length >= 6 && glyph.Bounds.Height >= 3).ToArray();
        }
        if (glyphs.Length < 3 || glyphs.Length > 128)
            return Unknown("glyph-support");
        var glyphIds = new int[length]; Array.Fill(glyphIds, -1);
        foreach (var glyph in glyphs) foreach (int i in glyph.Pixels) glyphIds[i] = glyph.Id;
        var fill = labels.Select(label => label == 1).ToArray();
        var fillDistance = Distance(fill, width, height, token);
        var skeleton = Thin(fill, width, height, token);
        var fillRidges = RidgeWidths(fillDistance, skeleton, width, height);
        var fillBounds = glyphs.Select(glyph => Bounds(glyph.Pixels.Where(i => labels[i] == 1), width)).Where(bounds => !bounds.IsEmpty).ToArray();
        double letterHeight = Median(fillBounds.Select(bounds => bounds.Height)) * stride;
        if (!(letterHeight > 0)) return Unknown("fill-support");
        var inner = maskKind == "ink" ? InkInner(pixels, fill, width) : null;
        var weightFill = inner?.Fill ?? fill;
        double? strokeEm = MeasureStrokeEm(pixels, labels, weightFill,
            inner is null ? fillDistance : Distance(weightFill, width, height, token),
            inner is null ? skeleton : Thin(weightFill, width, height, token), glyphs, width, height,
            stride, vertical == true, rotation ?? 0, letterHeight / stride, token, reasons, inner?.Outer, clean);
        var (footprint, measuredRotation) = Footprint(hard, width, height, rotation);
        if (measuredRotation is null) reasons.Add("rotation:no-qualified-axis");
        if (vertical is null) reasons.Add("vertical:missing-worker-flag");
        double lineRotation = measuredRotation ?? 0;
        var core = new List<Sample>();
        for (int i = 0; i < length; i++)
        {
            if (!fill[i]) continue;
            bool interior = true;
            foreach (var offset in Neighbors) if (!fill[i + offset.Y * width + offset.X]) { interior = false; break; }
            if (interior) core.Add(new Sample(i, glyphIds[i], i % width + .5, i / width + .5, At(pixels, i)));
        }
        var paint = maskKind == "ink" ? null : MeasureFill(core.ToArray(), fill, width, reasons);
        var outlines = maskKind == "ink" ? null : MeasureOutlines(pixels, labels, glyphs, width, height, stride, letterHeight, token, reasons, clean);
        var effects = maskKind == "ink" ? null : MeasureEffects(pixels, labels, hard, width, height, stride, token, reasons, clean);
        double? weight = fillRidges.Length == 0 ? null : Median(fillRidges) * stride / letterHeight;
        bool sampledThin = stride > 1 && (weight is null || stride > weight.Value * letterHeight / 3);
        var brush = sampledThin ? null : BrushDescriptor.Measure(fill, skeleton, fillDistance, glyphIds,
            width, height, letterHeight / stride, token);
        if (brush?.Score is null) reasons.Add(sampledThin ? "brush:sample-stride" : "brush:interior-support");
        if (sampledThin) { weight = null; reasons.Add("weight:sample-stride"); }
        else if (weight is null) reasons.Add("weight:no-ridge");
        var simpleSkeleton = Enumerable.Range(0, length).Where(i => skeleton[i] && SkeletonNeighbors(i, skeleton, width) == 2).ToArray();
        double? contrast = null;
        if (!sampledThin && simpleSkeleton.Length >= 200)
        {
            var widths = simpleSkeleton.Select(i => RidgeWidth(i, fillDistance, width)).Where(value => value > 0).Order().ToArray();
            if (widths.Length >= 200 && Quantile(widths, .1) > 0) contrast = Quantile(widths, .9) / Quantile(widths, .1);
        }
        if (contrast is null) reasons.Add(sampledThin ? "contrast:sample-stride" : "contrast:skeleton-count");
        double? slant = sampledThin ? null : MeasureSlant(skeleton, glyphIds, width, letterHeight / stride, lineRotation);
        if (slant is null) reasons.Add(sampledThin ? "slant:sample-stride" : "slant:segment-agreement");
        (double Rounded, double Pointed, double Square, double Brush)? distribution = null;
        double? pointed = null;
        Terminal? terminals = sampledThin || maskKind == "ink" ? null : MeasureTerminals(fill, skeleton, fillDistance, glyphIds, width, height, out distribution, out pointed);
        if (terminals is null) reasons.Add(sampledThin ? "terminals:sample-stride" : "terminals:endpoint-agreement");
        double? irregularity = null;
        if (!sampledThin && glyphs.Length >= 4 && fillRidges.Length != 0)
            irregularity = MeasureIrregularity(glyphs, labels, width, lineRotation, vertical == true, fillRidges);
        if (irregularity is null) reasons.Add(sampledThin ? "irregularity:sample-stride" : "irregularity:glyph-count");
        (Color Top, Color Bottom)? oldGradient = paint is { Stops.Length: 2 } && Math.Abs(paint.AngleDeg - 90) < .01
            ? (paint.Stops[0], paint.Stops[1]) : null;
        var evidence = new SourceStyleEvidence(Foreground: paint is { Stops.Length: 1 } ? paint.Stops[0] : null,
            Outline: outlines is { Length: > 0 } ? outlines[0].Color : null, LetterHeight: letterHeight,
            ForegroundGradient: oldGradient, OutlineRatio: outlines is { Length: > 0 } ? outlines[0].Width : null,
            Fill: paint, Outlines: outlines, Effects: effects, Weight: weight, Contrast: contrast, SlantDeg: slant,
            Terminals: terminals, Irregularity: irregularity, RotationDeg: measuredRotation, Vertical: vertical,
            Footprint: new Rect(footprint.X * stride, footprint.Y * stride, footprint.Width * stride, footprint.Height * stride),
            UnknownReasons: reasons.ToArray(), SampleStride: stride, StrokeEm: strokeEm,
            WeightClass: strokeEm is { } value ? ThaiFonts.ClassifyWeight(value) : null,
            WeightSource: strokeEm is null ? null : inner is not null ? "ink-inner" : maskKind == "ink" ? "ink" : "fill-layer");
        var vector = FaceVector.FromEvidence(evidence);
        return evidence with { FaceVector = vector with { Rounded = distribution?.Rounded, Pointed = pointed,
            Square = distribution?.Square, Brush = brush?.Score } };
    }

    private static double? MeasureStrokeEm(byte[] pixels, byte[] labels, bool[] fill, double[] distance, bool[] skeleton,
        Glyph[] glyphs, int width, int height, int stride, bool vertical, double rotation, double letterHeight, CancellationToken token, List<string> reasons, Color? reference = null, byte[]? clean = null, bool lineCore = false, bool resolvedStems = false, bool recoverRidges = false)
    {
        token.ThrowIfCancellationRequested();
        double angle = rotation * Math.PI / 180, cosine = Math.Cos(angle), sine = Math.Sin(angle);
        double Along(Glyph g) => vertical ? -(g.Bounds.Left + g.Bounds.Width / 2) * sine + (g.Bounds.Top + g.Bounds.Height / 2) * cosine
            : (g.Bounds.Left + g.Bounds.Width / 2) * cosine + (g.Bounds.Top + g.Bounds.Height / 2) * sine;
        double Across(Glyph g) => vertical ? (g.Bounds.Left + g.Bounds.Width / 2) * cosine + (g.Bounds.Top + g.Bounds.Height / 2) * sine
            : -(g.Bounds.Left + g.Bounds.Width / 2) * sine + (g.Bounds.Top + g.Bounds.Height / 2) * cosine;
        if (glyphs.Max(Across) - glyphs.Min(Across) > letterHeight * 1.5)
        {
            if (clean is null) { reasons.Add("weight:multiple-lines"); return null; }
            var lines = new List<List<Glyph>>();
            foreach (var glyph in glyphs.OrderBy(Across))
            {
                if (lines.Count == 0 || Across(glyph) - Across(lines[^1][^1]) > letterHeight * .75)
                    lines.Add(new List<Glyph>());
                lines[^1].Add(glyph);
            }
            var lineHeights = lines.Select(line => line.Select(g => Bounds(g.Pixels.Where(i => fill[i]), width))
                .Where(bounds => !bounds.IsEmpty).Select(bounds => vertical ? bounds.Width : bounds.Height).ToArray()).ToArray();
            if (lines.Count < 2 || lines.Where((line, i) => line.Count < 3
                || line.Max(Across) - line.Min(Across) > letterHeight * 1.5
                || lineHeights[i].Length == 0 || Median(lineHeights[i]) < letterHeight * .7).Any())
            { reasons.Add("weight:multiple-lines"); return null; }
            for (int i = 1; i < lines.Count; i++)
            {
                double Extent(Glyph g) => (vertical ? Math.Abs(cosine) * g.Bounds.Width + Math.Abs(sine) * g.Bounds.Height
                    : Math.Abs(sine) * g.Bounds.Width + Math.Abs(cosine) * g.Bounds.Height) / 2;
                double previousEnd = lines[i - 1].Max(g => Across(g) + Extent(g));
                double nextStart = lines[i].Min(g => Across(g) - Extent(g));
                if (nextStart - previousEnd < letterHeight * .15)
                { reasons.Add("weight:multiple-lines"); return null; }
            }
            var weights = new List<double>();
            for (int i = 0; i < lines.Count; i++)
            {
                var lineReasons = new List<string>();
                var value = MeasureStrokeEm(pixels, labels, fill, distance, skeleton, lines[i].ToArray(), width, height,
                    stride, vertical, rotation, Median(lineHeights[i]), token, lineReasons, reference, clean, true);
                if (value is null)
                {
                    if (lineReasons.Contains("weight:resolution")) reasons.Add("weight:resolution");
                    reasons.Add("weight:multiple-lines"); return null;
                }
                weights.Add(value.Value);
            }
            if ((weights.Max() - weights.Min()) / weights.Max() > .2)
            { reasons.Add("weight:unstable-lines"); return null; }
            return Median(weights);
        }
        var ordered = glyphs.OrderBy(Along).ToArray();
        var cells = new List<List<Glyph>>();
        foreach (var glyph in ordered)
        {
            double center = Along(glyph);
            if (cells.Count == 0 || Math.Abs(center - cells[^1].Average(Along)) > letterHeight * .6)
                cells.Add(new List<Glyph>());
            cells[^1].Add(glyph);
        }
        if (cells.Count < 3) { reasons.Add("weight:cell-count"); return null; }
        var centers = cells.Select(cell => cell.Average(Along)).ToArray();
        var pitches = centers.Zip(centers.Skip(1), (a, b) => b - a).Where(p => p > letterHeight * .5 && p < letterHeight * 2).ToArray();
        double em = pitches.Length > 0 ? Median(pitches) : letterHeight / .92;
        Color ground = reference ?? Colors.Transparent;
        if (clean is null && reference is null)
        {
            var outside = Distance(fill.Select(value => !value).ToArray(), width, height, token);
            var groundPixels = Enumerable.Range(0, labels.Length).Where(i => labels[i] == 0 && outside[i] >= 2.5 && outside[i] <= 6).ToArray();
            if (groundPixels.Length < 24) { reasons.Add("weight:ground-support"); return null; }
            ground = MedianColor(groundPixels.Select(i => At(pixels, i)));
        }
        double Difference(int i) => DeltaE(At(pixels, i), clean is null ? ground : At(clean, i));
        var linePixels = lineCore ? glyphs.SelectMany(g => g.Pixels).ToHashSet() : null;
        var ridges = Enumerable.Range(width + 1, (height - 2) * width - 2)
            .Where(i => skeleton[i] && distance[i] > 0 && SkeletonNeighbors(i, skeleton, width) == 2
                && (linePixels is null || linePixels.Contains(i)))
            .Select(i => RidgeWidth(i, distance, width)).ToArray();
        if (!resolvedStems && ridges.Length > 0 && Median(ridges) <= 2) { reasons.Add("weight:resolution"); return null; }
        var corePixels = Enumerable.Range(0, labels.Length).Where(i => fill[i] && distance[i] >= 1.5 && (linePixels is null || linePixels.Contains(i))).ToArray();
        if (corePixels.Length == 0) corePixels = Enumerable.Range(0, labels.Length).Where(i => fill[i] && (linePixels is null || linePixels.Contains(i))).ToArray();
        double core = Median(corePixels.Select(Difference));
        if (core < 1) { reasons.Add("weight:contrast"); return null; }
        double[] areas = new double[2]; int[] lengths = new int[2];
        var stems = new[] { new List<double>(), new List<double>() };
        for (int c = 0; c < cells.Count; c++) foreach (var glyph in cells[c]) foreach (int i in glyph.Pixels)
        {
            if (!fill[i]) continue;
            areas[c % 2] += Math.Clamp(Difference(i) / core, 0, 1);
            if (skeleton[i] && SkeletonNeighbors(i, skeleton, width) == 2)
            {
                lengths[c % 2]++;
                if ((resolvedStems || recoverRidges) && RidgeWidth(i, distance, width) is > 2 and var stem) stems[c % 2].Add(stem);
            }
        }
        if (lengths[0] + lengths[1] < 100 || lengths[0] == 0 || lengths[1] == 0)
        { reasons.Add("weight:skeleton-count"); return null; }
        double a = areas[0] / lengths[0], b = areas[1] / lengths[1], stroke = (areas[0] + areas[1]) / (lengths[0] + lengths[1]);
        if (Math.Abs(a - b) / Math.Max(a, b) > .2)
        {
            // Different kanji have different hairline density; agreeing resolved stems still establish one weight.
            bool sameHeavyClass = recoverRidges && Math.Min(a, b) > 2
                && ThaiFonts.ClassifyWeight(a / em) is WeightClass.Bold or WeightClass.Black
                && ThaiFonts.ClassifyWeight(a / em) == ThaiFonts.ClassifyWeight(b / em);
            if (!sameHeavyClass && (!(resolvedStems || recoverRidges) || stems.Any(group => group.Count < 30)
                || Math.Abs(Median(stems[0]) - Median(stems[1])) / Math.Max(Median(stems[0]), Median(stems[1])) > .2))
            { reasons.Add("weight:unstable"); return null; }
        }
        if (stride > 1 && stroke < 1.5) { reasons.Add("weight:sample-stride"); return null; }
        return stroke / em;
    }

    private static (bool[] Fill, Color Outer)? InkInner(byte[] pixels, bool[] fill, int width, bool requireCore = false)
    {
        var histogram = new Dictionary<int, int>();
        for (int i = 0; i < fill.Length; i++) if (fill[i])
        {
            Color c = At(pixels, i); int key = (c.R >> 4) << 8 | (c.G >> 4) << 4 | c.B >> 4;
            histogram[key] = histogram.GetValueOrDefault(key) + 1;
        }
        if (histogram.Count < 2) return null;
        Color Bin(int key) => Color.FromRgb((byte)(((key >> 8) & 15) * 16 + 7), (byte)(((key >> 4) & 15) * 16 + 7), (byte)((key & 15) * 16 + 7));
        var modes = histogram.OrderByDescending(pair => pair.Value).ToArray();
        Color first = Bin(modes[0].Key);
        var second = modes.FirstOrDefault(pair => pair.Value >= modes[0].Value * .05 && DeltaE(first, Bin(pair.Key)) >= 20);
        if (second.Value == 0) return null;
        Color other = Bin(second.Key); var group = new bool[fill.Length];
        for (int i = 0; i < fill.Length; i++) if (fill[i])
            group[i] = DeltaE(At(pixels, i), first) <= DeltaE(At(pixels, i), other);
        for (int candidate = 0; candidate < 2; candidate++)
        {
            int boundary = 0, enclosed = 0;
            for (int i = width + 1; i < fill.Length - width - 1; i++)
            {
                if (!fill[i] || group[i] != (candidate == 0)) continue;
                bool edge = false, touchesOuter = false;
                foreach (var offset in Neighbors)
                {
                    int n = i + offset.Y * width + offset.X;
                    if (!fill[n] || group[n] != group[i]) { edge = true; if (fill[n]) touchesOuter = true; }
                }
                if (edge) { boundary++; if (touchesOuter) enclosed++; }
            }
            if (boundary > 0 && enclosed >= boundary * .9)
            {
                var inner = Enumerable.Range(0, fill.Length).Select(i => fill[i] && group[i] == (candidate == 0)).ToArray();
                // Antialias shades can be enclosed too; a real fill needs the existing 64-pixel core proof.
                if (requireCore && Enumerable.Range(width + 1, fill.Length - 2 * width - 2).Count(i => inner[i]
                    && Neighbors.All(offset => inner[i + offset.Y * width + offset.X])) < 64) continue;
                var outer = Enumerable.Range(0, fill.Length).Where(i => fill[i] && !inner[i]).Select(i => At(pixels, i));
                return (inner, MedianColor(outer));
            }
        }
        return null;
    }

    private static Paint? MeasureFill(Sample[] core, bool[] fill, int width, List<string> reasons)
    {
        if (core.Length < 64 || core.Select(sample => sample.Glyph).Distinct().Count() < 3)
        { reasons.Add("fill:core-count"); return null; }
        Color median = MedianColor(core.Select(sample => sample.Color));
        if (core.Count(sample => DeltaE(sample.Color, median) <= 10) >= core.Length * .9)
            return new Paint(new[] { median }, 0);
        var fillPoints = Enumerable.Range(0, fill.Length).Where(i => fill[i]).Select(i => new Point(i % width + .5, i / width + .5)).ToArray();
        // shortcut: fit at most 2048 core pixels and eight leave-outs; use sufficient statistics if larger fits are needed.
        int sampleStep = Math.Max(1, (core.Length + 2047) / 2048);
        var samples = core.Where((_, index) => index % sampleStep == 0).ToArray();
        var fit = BestGradient(samples, fillPoints);
        double solidError = samples.Sum(sample => ColorSquare(sample.Color, median));
        if (fit is null || fit.R2 < .8 || fit.Error > solidError * .7 || DeltaE(fit.Paint.Stops[0], fit.Paint.Stops[^1]) < 15)
        { reasons.Add("fill:linear-fit"); return null; }
        var glyphIds = samples.Select(sample => sample.Glyph).Distinct().ToArray();
        int glyphStep = Math.Max(1, (glyphIds.Length + 7) / 8);
        for (int glyphAt = 0; glyphAt < glyphIds.Length; glyphAt += glyphStep)
        {
            var leaveOut = BestGradient(samples, fillPoints, glyphIds[glyphAt]);
            if (leaveOut is null || AxisDifference(fit.Paint.AngleDeg, leaveOut.Paint.AngleDeg) > 10)
            { reasons.Add("fill:unstable-axis"); return null; }
        }
        return fit.Paint;
    }

    private static Gradient? BestGradient(Sample[] samples, Point[] extent, int excludedGlyph = -1)
    {
        Gradient? best = null;
        double sumR = 0, sumG = 0, sumB = 0, squares = 0; int sampleCount = 0;
        foreach (var sample in samples)
        {
            if (sample.Glyph == excludedGlyph) continue;
            sumR += sample.Color.R; sumG += sample.Color.G; sumB += sample.Color.B;
            squares += Square(sample.Color.R) + Square(sample.Color.G) + Square(sample.Color.B); sampleCount++;
        }
        if (sampleCount < 2) return null;
        double total = squares - (Square(sumR) + Square(sumG) + Square(sumB)) / sampleCount;
        Span<double> basis = stackalloc double[3];
        var positions = new double[samples.Length];
        for (int direction = 0; direction < 8; direction++)
        {
            double angle = direction * 22.5, radians = angle * Math.PI / 180, dx = Math.Cos(radians), dy = Math.Sin(radians);
            double start = extent.Min(point => point.X * dx + point.Y * dy), end = extent.Max(point => point.X * dx + point.Y * dy);
            if (end - start < 1) continue;
            for (int i = 0; i < samples.Length; i++) positions[i] = (samples[i].X * dx + samples[i].Y * dy - start) / (end - start);
            for (int count = 2; count <= 3; count++)
            {
                var matrix = new double[count, count]; var channels = new double[3, count];
                for (int i = 0; i < samples.Length; i++)
                {
                    if (samples[i].Glyph == excludedGlyph) continue;
                    double t = positions[i]; Color color = samples[i].Color;
                    basis[0] = count == 2 ? 1 - t : Math.Max(0, 1 - 2 * t);
                    basis[1] = count == 2 ? t : t <= .5 ? 2 * t : 2 - 2 * t;
                    basis[2] = Math.Max(0, 2 * t - 1);
                    for (int a = 0; a < count; a++)
                    {
                        for (int b = 0; b < count; b++) matrix[a, b] += basis[a] * basis[b];
                        channels[0, a] += basis[a] * color.R; channels[1, a] += basis[a] * color.G; channels[2, a] += basis[a] * color.B;
                    }
                }
                var red = Solve(matrix, Enumerable.Range(0, count).Select(i => channels[0, i]).ToArray());
                var green = Solve(matrix, Enumerable.Range(0, count).Select(i => channels[1, i]).ToArray());
                var blue = Solve(matrix, Enumerable.Range(0, count).Select(i => channels[2, i]).ToArray());
                if (red is null || green is null || blue is null) continue;
                var stops = Enumerable.Range(0, count).Select(i => Rgb(red[i], green[i], blue[i])).ToArray();
                if (count == 3 && DeltaE(stops[1], Interpolate(new[] { stops[0], stops[2] }, .5)) <= 3) continue;
                double error = 0;
                for (int i = 0; i < samples.Length; i++)
                    if (samples[i].Glyph != excludedGlyph) error += ColorSquare(samples[i].Color, Interpolate(stops, positions[i]));
                // A third stop has to explain curvature rather than rounding noise.
                if (best is null || error < best.Error - Math.Max(1, sampleCount * .25))
                    best = new(new Paint(stops, angle), error, total == 0 ? 0 : 1 - error / total);
            }
        }
        return best;
    }

    private static Color Interpolate(Color[] stops, double t)
    {
        t = Math.Clamp(t, 0, 1) * (stops.Length - 1);
        int lower = Math.Min(stops.Length - 2, (int)t); double fraction = t - lower;
        Color a = stops[lower], b = stops[lower + 1];
        return Rgb(a.R + (b.R - a.R) * fraction, a.G + (b.G - a.G) * fraction, a.B + (b.B - a.B) * fraction);
    }

    private static Stroke[]? MeasureOutlines(byte[] pixels, byte[] labels, Glyph[] glyphs, int width, int height,
        int stride, double letterHeight, CancellationToken token, List<string> reasons, byte[]? clean = null)
    {
        var strokes = new List<Stroke>();
        for (byte label = 2; label <= 3; label++)
        {
            if (!labels.Contains(label))
            {
                if (label == 2 && labels.Contains((byte)3)) { reasons.Add("outlines:missing-inner"); return null; }
                continue;
            }
            int totalBoundary = 0, usable = 0, covered = 0, supportingGlyphs = 0, eligibleGlyphs = 0;
            foreach (var glyph in glyphs)
            {
                int contour = 0, present = 0;
                foreach (int i in glyph.Pixels)
                {
                    if (labels[i] < 1 || labels[i] >= label) continue;
                    int x = i % width, y = i / width;
                    bool boundary = false;
                    foreach (var offset in Neighbors)
                    {
                        byte neighbor = labels[i + offset.Y * width + offset.X];
                        if (neighbor is 0 or 4 or 5 || neighbor >= label) { boundary = true; break; }
                    }
                    if (!boundary) continue;
                    totalBoundary++;
                    double nx = 0, ny = 0;
                    foreach (var offset in Neighbors)
                    {
                        int neighbor = i + offset.Y * width + offset.X;
                        if (labels[neighbor] >= 1 && labels[neighbor] < label) continue;
                        nx += offset.X; ny += offset.Y;
                    }
                    double norm = Math.Sqrt(nx * nx + ny * ny);
                    if (norm < .1) continue;
                    contour++; nx /= norm; ny /= norm;
                    bool found = false;
                    for (double step = .5; step <= 2; step += .5)
                    {
                        int sx = (int)Math.Floor(x + .5 + nx * step), sy = (int)Math.Floor(y + .5 + ny * step);
                        if (sx < 0 || sx >= width || sy < 0 || sy >= height) break;
                        byte next = labels[sy * width + sx];
                        if (next == label) { found = true; break; }
                        if (next == 0 || next > label) break;
                    }
                    if (found) present++;
                }
                if (contour == 0) continue;
                eligibleGlyphs++;
                if (present >= contour * .7) supportingGlyphs++;
                usable += contour; covered += present;
            }
            if (supportingGlyphs < 3 || supportingGlyphs * 2 <= eligibleGlyphs || usable == 0 || covered < usable * .6)
            { reasons.Add("outlines:contour-support"); return null; }
            if (usable < totalBoundary * .6) { reasons.Add("outlines:normal-support"); return null; }
            var layer = labels.Select(value => value == label).ToArray();
            var distance = Distance(layer, width, height, token);
            var skeleton = Thin(layer, width, height, token);
            var ridges = RidgeWidths(distance, skeleton, width, height);
            if (ridges.Length == 0) { reasons.Add("outlines:no-ridge"); return null; }
            double bandWidth = Median(ridges), mad = Median(ridges.Select(value => Math.Abs(value - bandWidth)));
            if (mad / bandWidth > .25) { reasons.Add("outlines:ridge-spread"); return null; }
            if (stride > 1 && stride > bandWidth * stride / 3) { reasons.Add("outlines:sample-stride"); return null; }
            var ring = Enumerable.Range(0, labels.Length).Where(i => labels[i] == label).ToArray();
            // Edge antialiasing blends outline paint with fill/background; each glyph votes with its ring interior.
            var colorRing = glyphs.SelectMany(glyph =>
            {
                var band = glyph.Pixels.Where(i => labels[i] == label).ToArray();
                var core = band.Where(i => distance[i] > 1).ToArray();
                return core.Length == 0 ? band : core;
            }).ToArray();
            Color color = MedianColor(colorRing.Select(i => At(pixels, i)));
            // T19's solid-colour criterion; the ring must also differ visibly from reconstructed art.
            if (Quantile(colorRing.Select(i => DeltaE(At(pixels, i), color)).Order().ToArray(), .9) > 10)
            { reasons.Add("outlines:color-spread"); return null; }
            if (clean is not null && ring.Count(i => DeltaE(At(pixels, i), At(clean, i)) >= 3) < ring.Length * .9)
            { reasons.Add("outlines:ground-contrast"); return null; }
            if (label == 3 && (strokes.Count != 1 || DeltaE(strokes[0].Color, color) < 20 || bandWidth * stride < 1.5))
            { reasons.Add("outlines:second-band"); return null; }
            strokes.Add(new Stroke(color, bandWidth * stride / letterHeight));
        }
        return strokes.ToArray();
    }

    private static Halo[]? MeasureEffects(byte[] pixels, byte[] labels, bool[] hard, int width, int height, int stride,
        CancellationToken token, List<string> reasons, byte[]? clean = null)
    {
        var haloIndices = Enumerable.Range(0, labels.Length).Where(i => labels[i] == 4).ToArray();
        if (haloIndices.Length == 0) return Array.Empty<Halo>();
        var halo = labels.Select(label => label == 4).ToArray();
        var outsideHalo = Distance(halo.Select(value => !value).ToArray(), width, height, token);
        var toHard = Distance(hard.Select(value => !value).ToArray(), width, height, token);
        var exterior = Exterior(hard, width, height);
        var groundIndices = Enumerable.Range(0, labels.Length).Where(i => labels[i] == 0 && exterior[i] && outsideHalo[i] <= 4 && toHard[i] >= 2).ToArray();
        if (groundIndices.Length < 24) { reasons.Add("effects:ground-support"); return null; }
        var matrix = new double[3, 3]; var channels = new double[3, 3];
        Span<double> basis = stackalloc double[3];
        foreach (int i in groundIndices)
        {
            basis[0] = 1; basis[1] = (double)(i % width) / width; basis[2] = (double)(i / width) / height; Color color = At(clean ?? pixels, i);
            for (int a = 0; a < 3; a++)
            {
                for (int b = 0; b < 3; b++) matrix[a, b] += basis[a] * basis[b];
                channels[0, a] += basis[a] * color.R; channels[1, a] += basis[a] * color.G; channels[2, a] += basis[a] * color.B;
            }
        }
        var ground = Enumerable.Range(0, 3).Select(channel => Solve(matrix, Enumerable.Range(0, 3).Select(i => channels[channel, i]).ToArray())).ToArray();
        if (ground.Any(channel => channel is null)) { reasons.Add("effects:ground-fit"); return null; }
        Color Ground(int i) => Rgb(ground[0]![0] + ground[0]![1] * (i % width) / width + ground[0]![2] * (i / width) / height,
            ground[1]![0] + ground[1]![1] * (i % width) / width + ground[1]![2] * (i / width) / height,
            ground[2]![0] + ground[2]![1] * (i % width) / width + ground[2]![2] * (i / width) / height);
        if (groundIndices.Count(i => DeltaE(At(clean ?? pixels, i), Ground(i)) < 8) < groundIndices.Length * .9)
        { reasons.Add("effects:textured-ground"); return null; }
        var rays = haloIndices.Select(i => {
            Color a = At(pixels, i), b = Ground(i);
            double r = a.R - b.R, g = a.G - b.G, blue = a.B - b.B, norm = Math.Sqrt(r * r + g * g + blue * blue);
            return (Index: i, R: r / Math.Max(1, norm), G: g / Math.Max(1, norm), B: blue / Math.Max(1, norm), Norm: norm);
        }).Where(ray => ray.Norm >= 8).ToArray();
        if (rays.Length < 12) { reasons.Add("effects:alpha-support"); return null; }
        var seed = rays.MaxBy(ray => ray.Norm);
        var farthest = rays.MaxBy(ray => Square(ray.R - seed.R) + Square(ray.G - seed.G) + Square(ray.B - seed.B));
        bool split = Square(farthest.R - seed.R) + Square(farthest.G - seed.G) + Square(farthest.B - seed.B) > .25;
        if (split) seed = rays.MaxBy(ray => Square(ray.R - farthest.R) + Square(ray.G - farthest.G) + Square(ray.B - farthest.B));
        var colors = (split ? new[] { seed, farthest } : new[] { seed }).Select(direction =>
        {
            var representative = rays.Where(ray => Square(ray.R - direction.R) + Square(ray.G - direction.G) + Square(ray.B - direction.B) <= .005)
                .MaxBy(ray => ray.Norm); int peak = representative.Index;
            Color backdrop = Ground(peak), observed = At(pixels, peak);
            double r = observed.R - backdrop.R, g = observed.G - backdrop.G, b = observed.B - backdrop.B;
            double gamut = Math.Min(Limit(backdrop.R, r), Math.Min(Limit(backdrop.G, g), Limit(backdrop.B, b)));
            return Rgb(backdrop.R + r * gamut, backdrop.G + g * gamut, backdrop.B + b * gamut);
        }).ToArray();
        var planes = colors.Select(_ => new double[labels.Length]).ToArray(); int residuals = 0;
        foreach (var ray in rays)
        {
            int i = ray.Index; Color source = At(pixels, i), localGround = Ground(i);
            double r1 = colors[0].R - localGround.R, g1 = colors[0].G - localGround.G, b1 = colors[0].B - localGround.B;
            double r2 = 0, g2 = 0, b2 = 0;
            double dr = source.R - localGround.R, dg = source.G - localGround.G, db = source.B - localGround.B;
            double firstSquare = Square(r1) + Square(g1) + Square(b1);
            double firstDot = dr * r1 + dg * g1 + db * b1;
            double first = Math.Clamp(firstDot / Math.Max(1, firstSquare), 0, 1), second = 0;
            if (colors.Length == 2)
            {
                r2 = colors[1].R - localGround.R; g2 = colors[1].G - localGround.G; b2 = colors[1].B - localGround.B;
                double secondSquare = Square(r2) + Square(g2) + Square(b2);
                double secondDot = dr * r2 + dg * g2 + db * b2;
                double cross = r1 * r2 + g1 * g2 + b1 * b2;
                double determinant = firstSquare * secondSquare - cross * cross;
                if (determinant <= 1) { reasons.Add("effects:indistinguishable-layers"); return null; }
                first = (firstDot * secondSquare - secondDot * cross) / determinant;
                second = (secondDot * firstSquare - firstDot * cross) / determinant;
                if (first < 0) { first = 0; second = secondDot / Math.Max(1, secondSquare); }
                if (second < 0) { second = 0; first = firstDot / Math.Max(1, firstSquare); }
                first = Math.Clamp(first, 0, 1); second = Math.Clamp(second, 0, 1);
                if (first + second > 1) { double total = first + second; first /= total; second /= total; }
                planes[1][i] = second;
            }
            planes[0][i] = first;
            Color rebuilt = Rgb(localGround.R + r1 * first + r2 * second,
                localGround.G + g1 * first + g2 * second, localGround.B + b1 * first + b2 * second);
            if (DeltaE(source, rebuilt) < 8) residuals++;
        }
        if (residuals < rays.Length * .9) { reasons.Add("effects:blend-residual"); return null; }
        var effects = new List<Halo>(); bool recoveredBack = false;
        for (int layer = 0; layer < colors.Length; layer++)
        {
            Color color = colors[layer]; var alpha = planes[layer];
            bool qualified = false;
            for (int attempt = 0; attempt < (colors.Length == 2 && !recoveredBack ? 2 : 1); attempt++)
            {
                // A front effect attenuates the back effect's observed alpha.
                if (attempt == 1) alpha = Enumerable.Range(0, labels.Length)
                    .Select(i => Math.Clamp(planes[layer][i] / Math.Max(.02, 1 - planes[1 - layer][i]), 0, 1)).ToArray();
                var group = rays.Where(ray => alpha[ray.Index] >= .02).ToArray();
                if (group.Length < 12) { reasons.Add("effects:layer-support"); return null; }
                double radius = group.Max(ray => toHard[ray.Index]) + .5;
                var offset = CorrelationOffset(alpha, labels, hard, toHard, width, height, radius, token);
                double offsetLength = Math.Sqrt(offset.X * offset.X + offset.Y * offset.Y);
                double forward = 0, backward = 0;
                foreach (var ray in group)
                {
                    int i = ray.Index;
                    double side = (toHard[i + 1] - toHard[i - 1]) * offset.X + (toHard[i + width] - toHard[i - width]) * offset.Y;
                    if (side >= 0) forward += alpha[ray.Index]; else backward += alpha[ray.Index];
                }
                bool shadow = offsetLength * stride >= 1.5 && forward > backward * 2;
                if (!shadow) offset = new Point(0, 0);
                var bins = new SortedDictionary<int, List<double>>();
                foreach (var ray in group)
                {
                    int sx = ray.Index % width - (int)offset.X, sy = ray.Index / width - (int)offset.Y;
                    if (sx < 0 || sx >= width || sy < 0 || sy >= height) continue;
                    // Opposing strokes combine inside counters, so they cannot establish one contour's decay.
                    if (!exterior[sy * width + sx]) continue;
                    int distance = (int)Math.Floor(toHard[sy * width + sx] + .5);
                    if (distance < 1) continue;
                    if (!bins.TryGetValue(distance, out var values)) bins[distance] = values = new List<double>();
                    values.Add(alpha[ray.Index]);
                }
                var decay = bins.Where(bin => bin.Value.Count >= 3).Select(bin => (Distance: bin.Key, Alpha: Median(bin.Value))).ToArray();
                if (decay.Length < 3 || (decay[^1].Distance - decay[0].Distance + 1) * stride < 3
                    || decay.Zip(decay.Skip(1), (a, next) => next.Alpha > a.Alpha + 1d / 255).Any(value => value)
                    || decay[^1].Alpha >= decay[0].Alpha)
                    continue;
                effects.Add(new Halo(color, (decay[^1].Distance + .5) * stride, alpha.Max(), offset.X * stride, offset.Y * stride));
                qualified = true; recoveredBack |= attempt == 1; break;
            }
            if (!qualified) { reasons.Add("effects:nonmonotone-alpha"); return null; }
        }
        return effects.OrderBy(effect => effect.Dx == 0 && effect.Dy == 0 ? 0 : 1).ToArray();

        static double Limit(double origin, double direction) => Math.Abs(direction) < .001 ? double.PositiveInfinity
            : direction > 0 ? (255 - origin) / direction : -origin / direction;
    }

    private static Point CorrelationOffset(double[] alpha, byte[] labels, bool[] hard, double[] distance, int width, int height, double radius, CancellationToken token)
    {
        // Unowned antialias pixels beside the hard contour are missing alpha, not zero alpha.
        int count = 0;
        for (int i = 0; i < hard.Length; i++) if (!hard[i] && labels[i] != 5 && distance[i] >= 2 && distance[i] <= radius + 3) count++;
        int step = Math.Max(1, (count + 4095) / 4096), limit = Math.Min(16, Math.Max(2, (int)Math.Ceiling(radius)));
        var sample = new (int X, int Y, double Alpha)[(count + step - 1) / step];
        int eligible = 0, next = 0;
        for (int i = 0; i < hard.Length; i++)
            if (!hard[i] && labels[i] != 5 && distance[i] >= 2 && distance[i] <= radius + 3 && eligible++ % step == 0)
                sample[next++] = (i % width, i / width, alpha[i]);
        double best = double.NegativeInfinity; Point winner = new(0, 0);
        var template = distance.Select(value => Math.Exp(-value / Math.Max(1, radius / 3))).ToArray();
        for (int dy = -limit; dy <= limit; dy++) for (int dx = -limit; dx <= limit; dx++)
        {
            token.ThrowIfCancellationRequested();
            double dot = 0, square = 0;
            for (int at = 0; at < sample.Length; at++)
            {
                var point = sample[at]; int x = point.X - dx, y = point.Y - dy;
                if (x < 0 || x >= width || y < 0 || y >= height) continue;
                double predicted = template[y * width + x];
                dot += point.Alpha * predicted; square += predicted * predicted;
            }
            double score = dot / Math.Sqrt(Math.Max(1e-9, square));
            if (score > best + 1e-8 || Math.Abs(score - best) <= 1e-8 && dx * dx + dy * dy < winner.X * winner.X + winner.Y * winner.Y)
            { best = score; winner = new Point(dx, dy); }
        }
        return winner;
    }

    private static double? MeasureSlant(bool[] skeleton, int[] glyphIds, int width, double letterHeight, double rotation)
    {
        var seen = new HashSet<(int, int)>(); var segments = new List<(double Angle, double Length, int Glyph)>();
        Span<int> neighbors = stackalloc int[8]; Span<int> next = stackalloc int[8];
        var pending = new Stack<(int First, int Last)>();
        foreach (int start in Enumerable.Range(0, skeleton.Length).Where(i => skeleton[i])
                     .OrderBy(i => SkeletonNeighbors(i, skeleton, width) == 2 ? 1 : 0))
        {
            int neighborCount = SkeletonNeighbors(start, skeleton, width, neighbors);
            for (int neighborAt = 0; neighborAt < neighborCount; neighborAt++)
            {
                int neighbor = neighbors[neighborAt];
                if (!seen.Add((Math.Min(start, neighbor), Math.Max(start, neighbor)))) continue;
                int previous = start, current = neighbor; var path = new List<int> { start, neighbor };
                while (true)
                {
                    if (SkeletonNeighbors(current, skeleton, width, next) != 2) break;
                    int following = next[0] == previous ? next[1] : next[0];
                    if (!seen.Add((Math.Min(current, following), Math.Max(current, following)))) break;
                    previous = current; current = following; path.Add(current);
                }
                pending.Push((0, path.Count - 1));
                while (pending.Count != 0)
                {
                    var (first, last) = pending.Pop();
                    if (last <= first) continue;
                    int a = path[first], b = path[last];
                    double dx = b % width - a % width, dy = b / width - a / width, chord = Math.Sqrt(dx * dx + dy * dy);
                    int corner = first; double deviation = 0, length = 0;
                    for (int at = first + 1; at <= last; at++)
                    {
                        length += StepLength(path[at - 1], path[at], width);
                        if (at == last) continue;
                        double distance = chord == 0 ? StepLength(a, path[at], width)
                            : Math.Abs((path[at] % width - a % width) * dy - (path[at] / width - a / width) * dx) / chord;
                        if (distance > deviation) { deviation = distance; corner = at; }
                    }
                    if (deviation > 1) { pending.Push((corner, last)); pending.Push((first, corner)); continue; }
                    int trim = last - first > 8 ? 2 : 0, centerCount = last - first + 1 - trim * 2;
                    double mx = 0, my = 0;
                    for (int at = first + trim; at <= last - trim; at++) { mx += path[at] % width; my += path[at] / width; }
                    mx /= centerCount; my /= centerCount;
                    double xx = 0, yy = 0, xy = 0;
                    for (int at = first + trim; at <= last - trim; at++)
                    {
                        double x = path[at] % width - mx, y = path[at] / width - my;
                        xx += x * x; yy += y * y; xy += x * y;
                    }
                    double angle = .5 * Math.Atan2(2 * xy, yy - xx) * 180 / Math.PI + rotation;
                    while (angle > 90) angle -= 180; while (angle < -90) angle += 180;
                    if (length > .4 * letterHeight && Math.Abs(angle) <= 30 && chord >= length * .8)
                        segments.Add((angle, length, glyphIds[a]));
                }
            }
        }
        if (segments.Count < 6 || segments.Select(segment => segment.Glyph).Distinct().Count() < 3) return null;
        segments.Sort((a, b) => a.Angle.CompareTo(b.Angle));
        double Weighted(double fraction)
        {
            double target = segments.Sum(segment => segment.Length) * fraction, sum = 0;
            foreach (var segment in segments) { sum += segment.Length; if (sum >= target) return segment.Angle; }
            return segments[^1].Angle;
        }
        return Weighted(.75) - Weighted(.25) < 8 ? Weighted(.5) : null;
    }

    private static double? MeasureIrregularity(Glyph[] components, byte[] labels, int width, double rotation,
        bool vertical, double[] ridges)
    {
        double radians = rotation * Math.PI / 180, sin = Math.Sin(radians), cos = Math.Cos(radians);
        var bounds = new Rect[components.Length]; var parents = new int[components.Length]; var heights = new List<double>();
        double crossStart = double.PositiveInfinity, crossEnd = double.NegativeInfinity;
        for (int g = 0; g < components.Length; g++)
        {
            parents[g] = g; double left = double.PositiveInfinity, right = double.NegativeInfinity;
            double top = double.PositiveInfinity, bottom = double.NegativeInfinity;
            foreach (int i in components[g].Pixels)
            {
                if (labels[i] != 1) continue;
                double x = (i % width + .5) * cos + (i / width + .5) * sin;
                double y = -(i % width + .5) * sin + (i / width + .5) * cos;
                if (vertical) (x, y) = (y, -x);
                left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y);
            }
            bounds[g] = double.IsFinite(left) ? new Rect(left, top, right - left + 1, bottom - top + 1) : Rect.Empty;
            if (bounds[g].IsEmpty) continue;
            heights.Add(bounds[g].Height); crossStart = Math.Min(crossStart, top); crossEnd = Math.Max(crossEnd, bottom + 1);
        }
        if (heights.Count < 4) return null;
        heights.Sort(); double bodyHeight = heights[heights.Count * 4 / 5];
        // Separate lines do not provide a common baseline; their component positions are not font irregularity.
        if (crossEnd - crossStart > bodyHeight * 1.8) return null;
        int Root(int i) { while (parents[i] != i) { parents[i] = parents[parents[i]]; i = parents[i]; } return i; }
        for (int a = 0; a < bounds.Length; a++) for (int b = a + 1; b < bounds.Length; b++)
        {
            if (bounds[a].IsEmpty || bounds[b].IsEmpty) continue;
            double overlap = Math.Min(bounds[a].Right, bounds[b].Right) - Math.Max(bounds[a].Left, bounds[b].Left);
            double gap = Math.Max(0, Math.Max(bounds[a].Top, bounds[b].Top) - Math.Min(bounds[a].Bottom, bounds[b].Bottom));
            if (overlap >= Math.Max(1, Math.Min(bounds[a].Width, bounds[b].Width) * .2) && gap <= bodyHeight * .65)
                parents[Root(b)] = Root(a);
        }
        var groups = new Rect[bounds.Length]; Array.Fill(groups, Rect.Empty);
        for (int i = 0; i < bounds.Length; i++) if (!bounds[i].IsEmpty) { int root = Root(i); groups[root].Union(bounds[i]); }
        heights.Clear(); var baselines = new List<double>();
        foreach (var group in groups) if (!group.IsEmpty && group.Height >= bodyHeight * .5)
        { heights.Add(group.Height); baselines.Add(group.Bottom); }
        if (heights.Count < 4) return null;
        return Cv(ridges) + Cv(heights) + StandardDeviation(baselines) / Median(heights);
    }

    internal static Terminal? CurvedTerminal(bool[] fill, int width, int height, int[] path, double[] lengths,
        int count, double stroke, out bool profileSupported)
    {
        profileSupported = false;
        if (count < 3) return null;
        Point At(double arc)
        {
            int segment = 1;
            while (segment < count - 1 && lengths[segment] < arc) segment++;
            double fraction = (arc - lengths[segment - 1]) / (lengths[segment] - lengths[segment - 1]);
            int a = path[segment - 1], b = path[segment];
            return new Point(a % width + .5 + (b % width - a % width) * fraction,
                a / width + .5 + (b / width - a / width) * fraction);
        }
        bool Inside(double x, double y) => x >= 0 && y >= 0 && x < width && y < height && fill[(int)y * width + (int)x];
        var start = At(0); var ahead = At(Math.Min(stroke * .5, lengths[count - 1]));
        double tx = start.X - ahead.X, ty = start.Y - ahead.Y, norm = Math.Sqrt(tx * tx + ty * ty);
        if (norm < 1e-6) return null;
        tx /= norm; ty /= norm; double extension = 0;
        while (extension < stroke * 2 && Inside(start.X + tx * extension, start.Y + ty * extension)) extension += .25;
        // Every profile center and tangent sample must lie on the observed endpoint path. A junction ends support;
        // extending its last segment through nearby ink would manufacture a terminal profile.
        if (Inside(start.X + tx * extension, start.Y + ty * extension)
            || lengths[count - 1] < 2.25 * stroke - extension) return null;
        Span<double> depths = stackalloc double[] { .1, .25, .5, .75, 1, 1.5, 2 };
        Span<double> profile = stackalloc double[7]; int asymmetric = 0;
        for (int d = 0; d < depths.Length; d++)
        {
            double arc = depths[d] * stroke - extension;
            Point center;
            double nx, ny;
            if (arc < 0) { center = new Point(start.X - tx * arc, start.Y - ty * arc); nx = ty; ny = -tx; }
            else
            {
                center = At(arc); var before = At(Math.Max(0, arc - stroke * .25)); var after = At(arc + stroke * .25);
                nx = -(after.Y - before.Y); ny = after.X - before.X; double length = Math.Sqrt(nx * nx + ny * ny);
                if (length < 1e-6) return null; nx /= length; ny /= length;
            }
            double left = 0, right = 0;
            while (left < stroke * 2 && Inside(center.X + nx * left, center.Y + ny * left)) left += .25;
            while (right < stroke * 2 && Inside(center.X - nx * right, center.Y - ny * right)) right += .25;
            profile[d] = (left + right) / stroke;
            if (Math.Abs(left - right) / stroke >= .3) asymmetric++;
        }
        profileSupported = true;
        if (profile[5] < .6 || profile[5] > 1.6 || profile[6] < .6 || profile[6] > 1.6) return null;
        if (asymmetric >= 3) return Terminal.Brush;
        if (profile[0] >= .8 && profile[1] >= .8 && profile[2] >= .8 && profile[3] >= .8) return Terminal.Square;
        if (profile[0] <= .3 && profile[2] <= .7 && profile[3] <= .95) return Terminal.Pointed;
        double circleError = 0;
        for (int d = 0; d < depths.Length; d++) circleError += Square(profile[d]
            - (depths[d] >= .5 ? 1 : 2 * Math.Sqrt(Math.Max(0, .25 - Square(.5 - depths[d])))));
        return Math.Sqrt(circleError / depths.Length) <= .18 ? Terminal.Rounded : null;
    }

    private static Terminal? MeasureTerminals(bool[] fill, bool[] skeleton, double[] distance, int[] componentIds, int width, int height,
        out (double Rounded, double Pointed, double Square, double Brush)? distribution, out double? pointed)
    {
        distribution = null; pointed = null; double pointedSum = 0; int pointedCount = 0;
        var votes = new List<Terminal>(); var descriptorVotes = new List<Terminal>(); int endpoints = 0;
        Span<int> neighbors = stackalloc int[8];
        Span<double> depths = stackalloc double[] { .1, .25, .5, .75, 1, 1.5, 2 };
        Span<double> profile = stackalloc double[7]; Span<double> asymmetry = stackalloc double[7];
        var path = new int[skeleton.Length]; var lengths = new double[skeleton.Length];
        for (int endpoint = 0; endpoint < fill.Length; endpoint++)
        {
            if (!skeleton[endpoint] || SkeletonNeighbors(endpoint, skeleton, width) != 1) continue;
            endpoints++;
            double stroke = RidgeWidth(endpoint, distance, width);
            int previous = -1, current = endpoint, pathCount = 1; double walked = 0;
            int descriptorCount = 0; double descriptorStroke = stroke;
            path[0] = endpoint; lengths[0] = 0;
            while (walked < Math.Max(6, stroke * 3))
            {
                int count = SkeletonNeighbors(current, skeleton, width, neighbors), following = -1, candidates = 0;
                for (int at = 0; at < count; at++) if (neighbors[at] != previous) { following = neighbors[at]; candidates++; }
                if (candidates != 1) break;
                walked += StepLength(current, following, width); previous = current; current = following;
                path[pathCount] = current; lengths[pathCount++] = walked;
                stroke = Math.Max(stroke, RidgeWidth(current, distance, width));
                // The local profile only needs two widths plus its tangent lookahead. A later junction cannot
                // enlarge that descriptor's nominal stem width; the legacy chord keeps its original longer trace.
                if (descriptorCount == 0 && walked >= Math.Max(6, stroke * 2.25))
                { descriptorCount = pathCount; descriptorStroke = stroke; }
            }
            if (stroke < 2 || walked < 2) continue;
            bool majorityEligible = walked >= stroke * 1.5;
            int descriptorIndex = descriptorVotes.Count;
            if (descriptorCount == 0) { descriptorCount = pathCount; descriptorStroke = stroke; }
            if (PointedTerminalMeasurements.Measure(fill, componentIds, width, height, path, lengths, descriptorCount, descriptorStroke) is { } point)
            { pointedSum += point; pointedCount++; }
            if (CurvedTerminal(fill, width, height, path, lengths, descriptorCount, descriptorStroke, out bool profileSupported) is { } descriptor)
                descriptorVotes.Add(descriptor);
            double tx = endpoint % width - current % width, ty = endpoint / width - current / width, norm = Math.Sqrt(tx * tx + ty * ty);
            if (norm == 0) continue;
            tx /= norm; ty /= norm;
            double ex = endpoint % width + .5, ey = endpoint / width + .5, extension = 0;
            while (extension < stroke * 2 && Inside(ex + tx * extension, ey + ty * extension)) extension += .25;
            double tipX = ex + tx * extension, tipY = ey + ty * extension;
            for (int depthAt = 0; depthAt < depths.Length; depthAt++)
            {
                double depth = depths[depthAt];
                double x = tipX - tx * depth * stroke, y = tipY - ty * depth * stroke, left = 0, right = 0;
                while (left < stroke * 2 && Inside(x + ty * left, y - tx * left)) left += .25;
                while (right < stroke * 2 && Inside(x - ty * right, y + tx * right)) right += .25;
                profile[depthAt] = (left + right) / stroke; asymmetry[depthAt] = Math.Abs(left - right) / stroke;
            }
            if (profile[5] < .6 || profile[5] > 1.6 || profile[6] < .6 || profile[6] > 1.6) continue;
            int asymmetric = 0; for (int at = 0; at < asymmetry.Length; at++) if (asymmetry[at] >= .3) asymmetric++;
            if (asymmetric >= 3) { Vote(Terminal.Brush); continue; }
            if (profile[0] >= .8 && profile[1] >= .8 && profile[2] >= .8 && profile[3] >= .8) { Vote(Terminal.Square); continue; }
            if (profile[0] <= .3 && profile[2] <= .7 && profile[3] <= .95) { Vote(Terminal.Pointed); continue; }
            double circleError = 0;
            for (int at = 0; at < depths.Length; at++) circleError += Square(profile[at]
                - (depths[at] >= .5 ? 1 : 2 * Math.Sqrt(Math.Max(0, .25 - Square(.5 - depths[at])))));
            if (Math.Sqrt(circleError / depths.Length) <= .18) Vote(Terminal.Rounded);

            void Vote(Terminal value)
            {
                // A chisel cut bends its medial axis; following that bend cannot erase measured tip asymmetry.
                if (value == Terminal.Brush && profileSupported)
                {
                    if (descriptorVotes.Count == descriptorIndex) descriptorVotes.Add(value);
                    else descriptorVotes[descriptorIndex] = value;
                }
                if (majorityEligible) votes.Add(value);
            }
        }
        if (pointedCount >= 8) pointed = pointedSum / pointedCount;
        if (endpoints >= 8 && descriptorVotes.Count >= 8)
            // Unclassified profiles are Unknown, not four measured zero-valued terminal shapes.
            distribution = (descriptorVotes.Count(value => value == Terminal.Rounded) / (double)descriptorVotes.Count,
                descriptorVotes.Count(value => value == Terminal.Pointed) / (double)descriptorVotes.Count,
                descriptorVotes.Count(value => value == Terminal.Square) / (double)descriptorVotes.Count,
                descriptorVotes.Count(value => value == Terminal.Brush) / (double)descriptorVotes.Count);
        if (endpoints < 8 || votes.Count == 0) return null;
        var majority = votes.GroupBy(value => value).OrderByDescending(group => group.Count()).First();
        return majority.Count() >= endpoints * .6 ? majority.Key : null;

        bool Inside(double x, double y) => x >= 0 && y >= 0 && x < width && y < height && fill[(int)y * width + (int)x];
    }

    private static (Rect Bounds, double? Rotation) Footprint(bool[] hard, int width, int height, double? rotation)
    {
        var points = new List<Point>();
        for (int y = 0; y < height; y++)
        {
            int left = width, right = -1;
            for (int x = 0; x < width; x++) if (hard[y * width + x]) { left = Math.Min(left, x); right = x; }
            if (right < 0) continue;
            points.Add(new Point(left, y)); points.Add(new Point(right + 1, y));
            points.Add(new Point(left, y + 1)); points.Add(new Point(right + 1, y + 1));
        }
        var sorted = points.Distinct().OrderBy(point => point.X).ThenBy(point => point.Y).ToArray();
        var hull = new List<Point>();
        foreach (var point in sorted) { while (hull.Count >= 2 && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1); hull.Add(point); }
        int lower = hull.Count;
        foreach (var point in sorted.Reverse().Skip(1)) { while (hull.Count > lower && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1); hull.Add(point); }
        if (hull.Count > 1) hull.RemoveAt(hull.Count - 1);
        Rect AtAngle(double angle)
        {
            double radians = angle * Math.PI / 180, cos = Math.Cos(radians), sin = Math.Sin(radians);
            var xs = hull.Select(point => point.X * cos + point.Y * sin).ToArray();
            var ys = hull.Select(point => -point.X * sin + point.Y * cos).ToArray();
            double left = xs.Min(), right = xs.Max(), top = ys.Min(), bottom = ys.Max();
            double cx = (left + right) / 2, cy = (top + bottom) / 2, w = right - left, h = bottom - top;
            return new Rect(cx * cos - cy * sin - w / 2, cx * sin + cy * cos - h / 2, w, h);
        }
        if (rotation is { } supplied) return (AtAngle(supplied), supplied);
        double bestAngle = 0; Rect best = AtAngle(0);
        for (int i = 0; i < hull.Count; i++)
        {
            Point a = hull[i], b = hull[(i + 1) % hull.Count];
            double angle = Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI;
            while (angle > 45) angle -= 90; while (angle < -45) angle += 90;
            Rect candidate = AtAngle(angle);
            if (candidate.Width * candidate.Height < best.Width * best.Height - 1e-6)
            { best = candidate; bestAngle = angle; }
        }
        return Math.Max(best.Width / best.Height, best.Height / best.Width) > 2.5 ? (best, bestAngle) : (AtAngle(0), null);
    }

    private static Glyph[] Components(bool[] mask, int width, int height, CancellationToken token)
    {
        var seen = new bool[mask.Length]; var queue = new int[mask.Length]; var glyphs = new List<Glyph>();
        for (int seed = 0; seed < mask.Length; seed++)
        {
            if ((seed & 4095) == 0) token.ThrowIfCancellationRequested();
            if (!mask[seed] || seen[seed]) continue;
            int head = 0, tail = 1; queue[0] = seed; seen[seed] = true;
            while (head < tail)
            {
                int i = queue[head++], x = i % width, y = i / width;
                foreach (var offset in Neighbors)
                {
                    int nx = x + offset.X, ny = y + offset.Y;
                    if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                    int next = ny * width + nx;
                    if (!mask[next] || seen[next]) continue;
                    seen[next] = true; queue[tail++] = next;
                }
            }
            int[] component = queue.Take(tail).ToArray(); glyphs.Add(new Glyph(glyphs.Count, component, Bounds(component, width)));
        }
        return glyphs.ToArray();
    }

    private static bool[] Exterior(bool[] hard, int width, int height)
    {
        var outside = new bool[hard.Length]; var queue = new int[hard.Length]; int head = 0, tail = 0;
        void Visit(int i) { if (!hard[i] && !outside[i]) { outside[i] = true; queue[tail++] = i; } }
        for (int x = 0; x < width; x++) { Visit(x); Visit((height - 1) * width + x); }
        for (int y = 1; y < height - 1; y++) { Visit(y * width); Visit(y * width + width - 1); }
        while (head < tail)
        {
            int i = queue[head++], x = i % width, y = i / width;
            if (x > 0) Visit(i - 1); if (x + 1 < width) Visit(i + 1);
            if (y > 0) Visit(i - width); if (y + 1 < height) Visit(i + width);
        }
        return outside;
    }

    private static Rect Bounds(IEnumerable<int> pixels, int width)
    {
        int left = int.MaxValue, right = -1, top = int.MaxValue, bottom = -1;
        foreach (int i in pixels) { left = Math.Min(left, i % width); right = Math.Max(right, i % width); top = Math.Min(top, i / width); bottom = Math.Max(bottom, i / width); }
        return right < 0 ? Rect.Empty : new Rect(left, top, right - left + 1, bottom - top + 1);
    }

    internal static double[] Distance(bool[] mask, int width, int height, CancellationToken token)
    {
        const double infinity = 1e12;
        int maximum = Math.Max(width, height); var input = new double[maximum]; var output = new double[maximum];
        var sites = new int[maximum]; var limits = new double[maximum + 1]; var distance = new double[mask.Length];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++) input[x] = mask[y * width + x] ? infinity : 0;
            Transform(width); for (int x = 0; x < width; x++) distance[y * width + x] = output[x];
        }
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++) input[y] = distance[y * width + x];
            Transform(height); for (int y = 0; y < height; y++) distance[y * width + x] = mask[y * width + x] ? Math.Max(0, Math.Sqrt(output[y]) - .5) : 0;
        }
        return distance;

        void Transform(int count)
        {
            int k = 0; sites[0] = 0; limits[0] = double.NegativeInfinity; limits[1] = double.PositiveInfinity;
            for (int q = 1; q < count; q++)
            {
                double crossing;
                while (true)
                {
                    int site = sites[k]; crossing = ((input[q] + q * q) - (input[site] + site * site)) / (2 * (q - site));
                    if (crossing > limits[k] || k == 0) break;
                    k--;
                }
                k++; sites[k] = q; limits[k] = crossing; limits[k + 1] = double.PositiveInfinity;
            }
            k = 0;
            for (int q = 0; q < count; q++) { while (limits[k + 1] < q) k++; output[q] = Square(q - sites[k]) + input[sites[k]]; }
        }
    }

    private static bool[] Thin(bool[] mask, int width, int height, CancellationToken token)
    {
        var skeleton = (bool[])mask.Clone(); var remove = new List<int>(); bool changed;
        var active = Enumerable.Range(width + 1, Math.Max(0, (height - 2) * width - 2))
            .Where(i => mask[i] && i % width > 0 && i % width < width - 1).ToList();
        Span<bool> p = stackalloc bool[8];
        do
        {
            token.ThrowIfCancellationRequested(); changed = false;
            for (int pass = 0; pass < 2; pass++)
            {
                remove.Clear();
                foreach (int i in active)
                {
                    if (!skeleton[i]) continue;
                    p[0] = skeleton[i - width]; p[1] = skeleton[i - width + 1]; p[2] = skeleton[i + 1]; p[3] = skeleton[i + width + 1];
                    p[4] = skeleton[i + width]; p[5] = skeleton[i + width - 1]; p[6] = skeleton[i - 1]; p[7] = skeleton[i - width - 1];
                    int count = 0, transitions = 0;
                    for (int n = 0; n < 8; n++) { if (p[n]) count++; else if (p[(n + 1) % 8]) transitions++; }
                    if (count < 2 || count > 6 || transitions != 1) continue;
                    if (pass == 0 ? p[0] && p[2] && p[4] || p[2] && p[4] && p[6]
                        : p[0] && p[2] && p[6] || p[0] && p[4] && p[6]) continue;
                    remove.Add(i);
                }
                foreach (int i in remove) skeleton[i] = false;
                changed |= remove.Count > 0;
            }
            // Thinning only removes ink; blank pixels can never become candidates in a later pass.
            active.RemoveAll(i => !skeleton[i]);
        } while (changed);
        return skeleton;
    }

    private static int SkeletonNeighbors(int i, bool[] skeleton, int width, Span<int> result = default)
    {
        int count = 0;
        foreach (var offset in Neighbors)
        {
            int next = i + offset.Y * width + offset.X;
            if ((uint)next >= (uint)skeleton.Length || Math.Abs(next % width - i % width) > 1 || !skeleton[next]) continue;
            if (offset.X != 0 && offset.Y != 0 && (skeleton[i + offset.X] || skeleton[i + offset.Y * width])) continue;
            if (!result.IsEmpty) result[count] = next;
            count++;
        }
        return count;
    }

    private static double[] RidgeWidths(double[] distance, bool[] skeleton, int width, int height)
        => Enumerable.Range(width + 1, (height - 2) * width - 2).Where(i => skeleton[i] && distance[i] > 0
            && SkeletonNeighbors(i, skeleton, width) == 2).Select(i => RidgeWidth(i, distance, width)).ToArray();

    private static double RidgeWidth(int i, double[] distance, int width)
    {
        double radius = distance[i], correction = 0;
        // Adjacent equal ridges straddle the center of an even-width stroke.
        for (int at = 0; at < 4; at++)
        {
            int offset = at == 0 ? 1 : at == 1 ? width : at == 2 ? width - 1 : width + 1;
            if (i - offset < 0 || i + offset >= distance.Length) continue;
            double a = distance[i - offset], b = distance[i + offset];
            if (Math.Abs(a - radius) < 1e-8 && b < radius - .1 || Math.Abs(b - radius) < 1e-8 && a < radius - .1)
                correction = .5;
        }
        return 2 * (radius + correction);
    }

    [ThreadStatic] private static (ulong Key, double Value)[]? colorDistances;

    internal static double DeltaE(Color first, Color second)
    {
        uint a = (uint)(first.R << 16 | first.G << 8 | first.B), b = (uint)(second.R << 16 | second.G << 8 | second.B);
        if (a == b) return 0;
        // Exact bounded memoization avoids repeating CIEDE2000 for flat ink and ground colours.
        ulong key = ((ulong)a << 24) | b;
        var cache = colorDistances ??= new (ulong, double)[4096];
        ref var entry = ref cache[(int)((key ^ (key >> 12) ^ (key >> 24) ^ (key >> 36)) & 4095)];
        if (entry.Key == key) return entry.Value;
        double value = DeltaE(Lab(first), Lab(second));
        entry = (key, value);
        return value;
    }

    internal static double DeltaE((double L, double A, double B) first, (double L, double A, double B) second)
    {
        double c1 = Math.Sqrt(first.A * first.A + first.B * first.B), c2 = Math.Sqrt(second.A * second.A + second.B * second.B);
        double average = (c1 + c2) / 2, seventh = Math.Pow(average, 7);
        double g = .5 * (1 - Math.Sqrt(seventh / (seventh + Math.Pow(25, 7))));
        double a1 = (1 + g) * first.A, a2 = (1 + g) * second.A;
        c1 = Math.Sqrt(a1 * a1 + first.B * first.B); c2 = Math.Sqrt(a2 * a2 + second.B * second.B);
        double h1 = Hue(a1, first.B), h2 = Hue(a2, second.B), dl = second.L - first.L, dc = c2 - c1, dh = h2 - h1;
        if (c1 * c2 == 0) dh = 0; else if (dh > 180) dh -= 360; else if (dh < -180) dh += 360;
        double dH = 2 * Math.Sqrt(c1 * c2) * Math.Sin(dh * Math.PI / 360), l = (first.L + second.L) / 2, c = (c1 + c2) / 2;
        double h = c1 * c2 == 0 ? h1 + h2 : Math.Abs(h1 - h2) <= 180 ? (h1 + h2) / 2 : (h1 + h2 + (h1 + h2 < 360 ? 360 : -360)) / 2;
        double t = 1 - .17 * Cos(h - 30) + .24 * Cos(2 * h) + .32 * Cos(3 * h + 6) - .20 * Cos(4 * h - 63);
        double sl = 1 + .015 * Square(l - 50) / Math.Sqrt(20 + Square(l - 50)), sc = 1 + .045 * c, sh = 1 + .015 * c * t;
        double rc = 2 * Math.Sqrt(Math.Pow(c, 7) / (Math.Pow(c, 7) + Math.Pow(25, 7)));
        double rt = -rc * Math.Sin(60 * Math.Exp(-Square((h - 275) / 25)) * Math.PI / 180);
        return Math.Sqrt(Square(dl / sl) + Square(dc / sc) + Square(dH / sh) + rt * dc / sc * dH / sh);

        static double Hue(double a, double b) { double degrees = Math.Atan2(b, a) * 180 / Math.PI; return degrees < 0 ? degrees + 360 : degrees; }
        static double Cos(double degrees) => Math.Cos(degrees * Math.PI / 180);
    }

    internal static bool Within(Color first, Color second, double limit)
    {
        if (first.R == second.R && first.G == second.G && first.B == second.B) return limit >= 0;
        var a = Lab(first); var b = Lab(second);
        double middle = (a.L + b.L) / 2, square = Square(middle - 50);
        double lightnessScale = 1 + .015 * square / Math.Sqrt(20 + square);
        return Math.Abs(a.L - b.L) <= limit * lightnessScale && DeltaE(first, second) <= limit;
    }

    internal static bool Separated(Color first, Color second, double limit)
    {
        var a = Lab(first); var b = Lab(second);
        double middle = (a.L + b.L) / 2, square = Square(middle - 50);
        double lightnessScale = 1 + .015 * square / Math.Sqrt(20 + square);
        return Math.Abs(a.L - b.L) >= limit * lightnessScale || DeltaE(first, second) >= limit;
    }

    [ThreadStatic] private static (uint Key, double L, double A, double B)[]? labColors;
    private static readonly double[] LinearChannels = Enumerable.Range(0, 256).Select(channel => {
        double value = channel / 255d;
        return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
    }).ToArray();

    private static (double L, double A, double B) Lab(Color color)
    {
        uint key = (uint)(color.R << 16 | color.G << 8 | color.B) + 1;
        var cache = labColors ??= new (uint, double, double, double)[4096];
        ref var entry = ref cache[unchecked(key * 2654435761u) >> 20];
        if (entry.Key == key) return (entry.L, entry.A, entry.B);
        static double Linear(byte channel) => LinearChannels[channel];
        static double F(double value) => value > 216d / 24389 ? Math.Cbrt(value) : value * 841 / 108 + 4d / 29;
        double r = Linear(color.R), g = Linear(color.G), b = Linear(color.B);
        double x = F((r * .4124564 + g * .3575761 + b * .1804375) / .95047);
        double y = F(r * .2126729 + g * .7151522 + b * .0721750);
        double z = F((r * .0193339 + g * .1191920 + b * .9503041) / 1.08883);
        entry = (key, 116 * y - 16, 500 * (x - y), 200 * (y - z));
        return (entry.L, entry.A, entry.B);
    }

    private static double[]? Solve(double[,] coefficients, double[] values)
    {
        int count = values.Length; var matrix = (double[,])coefficients.Clone(); var result = (double[])values.Clone();
        for (int pivot = 0; pivot < count; pivot++)
        {
            int row = Enumerable.Range(pivot, count - pivot).MaxBy(i => Math.Abs(matrix[i, pivot]));
            if (Math.Abs(matrix[row, pivot]) < 1e-8) return null;
            for (int column = 0; column < count; column++) (matrix[row, column], matrix[pivot, column]) = (matrix[pivot, column], matrix[row, column]);
            (result[row], result[pivot]) = (result[pivot], result[row]);
            double scale = matrix[pivot, pivot];
            for (int column = pivot; column < count; column++) matrix[pivot, column] /= scale;
            result[pivot] /= scale;
            for (int other = 0; other < count; other++)
            {
                if (other == pivot) continue;
                double factor = matrix[other, pivot];
                for (int column = pivot; column < count; column++) matrix[other, column] -= factor * matrix[pivot, column];
                result[other] -= factor * result[pivot];
            }
        }
        return result;
    }

    [ThreadStatic] private static (uint Key, Color Value)[]? pixelColors;
    private static Color At(byte[] pixels, int i)
    {
        int offset = i * 4;
        uint key = (uint)(pixels[offset + 2] << 16 | pixels[offset + 1] << 8 | pixels[offset]) + 1;
        var cache = pixelColors ??= new (uint, Color)[4096];
        ref var entry = ref cache[unchecked(key * 2654435761u) >> 20];
        if (entry.Key != key) entry = (key, Color.FromRgb(pixels[offset + 2], pixels[offset + 1], pixels[offset]));
        return entry.Value;
    }
    private static Color Rgb(double r, double g, double b) => Color.FromRgb((byte)Math.Clamp(Math.Round(r), 0, 255), (byte)Math.Clamp(Math.Round(g), 0, 255), (byte)Math.Clamp(Math.Round(b), 0, 255));
    internal static Color MedianColor(IEnumerable<Color> values)
    {
        Span<int> channels = stackalloc int[3 * 256];
        channels.Clear();
        int count = 0;
        foreach (Color color in values)
        {
            channels[color.R]++; channels[256 + color.G]++; channels[512 + color.B]++;
            count++;
        }
        return Rgb(Channel(channels[..256]), Channel(channels[256..512]), Channel(channels[512..]));

        double Channel(ReadOnlySpan<int> bins)
        {
            if (count == 0) return 0;
            int lower = (count - 1) / 2, upper = count / 2, seen = 0, low = -1;
            for (int value = 0; value < bins.Length; value++)
            {
                seen += bins[value];
                if (low < 0 && seen > lower) low = value;
                if (seen > upper) return (low + value) / 2.0;
            }
            throw new InvalidOperationException("Incomplete colour histogram.");
        }
    }
    private static double Median(IEnumerable<double> values) { double[] sorted = values.Order().ToArray(); return sorted.Length == 0 ? 0 : Quantile(sorted, .5); }
    private static double Quantile(double[] sorted, double fraction) { double at = (sorted.Length - 1) * fraction; int low = (int)at; return sorted[low] + (sorted[Math.Min(sorted.Length - 1, low + 1)] - sorted[low]) * (at - low); }
    private static double StandardDeviation(IEnumerable<double> values) { var numbers = values.ToArray(); double mean = numbers.Average(); return Math.Sqrt(numbers.Average(value => Square(value - mean))); }
    private static double Cv(IEnumerable<double> values) { var numbers = values.ToArray(); return StandardDeviation(numbers) / Math.Max(1e-9, Math.Abs(numbers.Average())); }
    private static double Square(double value) => value * value;
    private static double ColorSquare(Color a, Color b) => Square(a.R - b.R) + Square(a.G - b.G) + Square(a.B - b.B);
    private static double Cross(Point a, Point b, Point c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
    private static double AxisDifference(double a, double b) { double difference = Math.Abs(a - b) % 180; return Math.Min(difference, 180 - difference); }
    private static double StepLength(int a, int b, int width) => Math.Sqrt(Square(a % width - b % width) + Square(a / width - b / width));
}
