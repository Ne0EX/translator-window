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
internal sealed record Paint(Color[] Stops, double AngleDeg);
internal sealed record Stroke(Color Color, double Width);
internal sealed record Halo(Color Color, double Radius, double Opacity, double Dx, double Dy);
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<Terminal>))]
internal enum Terminal { Rounded, Square, Pointed, Brush }
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<LetteringRole>))]
internal enum LetteringRole { Body, Aside, Display, Heading, Title, Credit, Banner }

// Source observations, not a caption preset. Unknown properties never acquire confidence
// from the other properties or from translation, geometry, paper brightness or emotion.
internal sealed record SourceStyleEvidence(Color? Foreground = null, Color? Outline = null,
    double? LetterHeight = null, double? NormalizedStroke = null,
    (Color Top, Color Bottom)? ForegroundGradient = null, double? OutlineRatio = null, ThaiTypefaceCategory? FontCategory = null,
    Paint? Fill = null, Stroke[]? Outlines = null, Halo[]? Effects = null, double? Weight = null,
    double? Contrast = null, double? SlantDeg = null, Terminal? Terminals = null, double? Irregularity = null,
    double? RotationDeg = null, bool? Vertical = null, System.Windows.Rect? Footprint = null, LetteringRole? Role = null,
    string[]? UnknownReasons = null, int SampleStride = 1, string? RoleCue = null,
    bool WeightIsRelative = false, bool GlyphOwnership = false, FaceVector? FaceVector = null, bool ScaleIsEstimate = false)
{
    internal SourceStyleConfidence GradientConfidence => ForegroundGradient is null ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    internal SourceStyleConfidence ForegroundConfidence => Foreground is null ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    internal SourceStyleConfidence OutlineConfidence => Outline is null ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    internal SourceStyleConfidence ScaleConfidence => LetterHeight is null || ScaleIsEstimate ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    // The legacy perimeter ratio is not the fill-ridge measurement used for weight.
    internal SourceStyleConfidence WeightConfidence => Weight is null ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    // The analyzer never reports a category; only a caller holding independent category evidence sets it.
    internal SourceStyleConfidence TypefaceConfidence => FontCategory is null ? SourceStyleConfidence.Unknown : SourceStyleConfidence.Qualified;
    internal SourceStyleConfidence EffectConfidence => OutlineConfidence;
    internal static readonly SourceStyleEvidence Unknown = new();
}

internal sealed class SourceStyleCache
{
    internal static readonly System.Text.RegularExpressions.Regex ChapterHeading = new(
        @"^[\s「『【]*(第\s*[0-9０-９一二三四五六七八九十百]+\s*[話章回巻部幕]|[0-9０-９]+\s*[話章回]\s*(?=[「『\s]|$)|その[一二三四五六七八九十壱弐参]+)");
    private static readonly System.Text.RegularExpressions.Regex Credit = new(@"^\s*(原作|作画|著|漫画|イラスト|脚本)");
    internal const int MaxRegionPixels = 65_536;
    internal const int MaxFramePixels = 1_048_576;
    internal const int MaxEntries = 256;
    private object? frame;
    private readonly Dictionary<(Rectangle Identity, Rectangle Source, OwnershipMask? Ownership), SourceStyleEvidence> current = new();
    private readonly Dictionary<string, SourceStyleEvidence> proofs = new();
    private readonly Queue<string> order = new();
    private int remaining;
    internal int AnalysisCount { get; private set; }
    internal int AnalysisThreadId { get; private set; }
    internal long AnalyzedPixels { get; private set; }
    internal int ProofCount => proofs.Count;
    // Only fixed-size hashes and scalar/color evidence survive an analysis; no masks/pixels.
    // Payload estimate excludes managed Dictionary/Queue/record/string/object overhead.
    internal int EstimatedProofPayloadBytes => proofs.Sum(item => item.Key.Length * sizeof(char) + 193
        + (item.Value.FaceVector is null ? 0 : 9 * sizeof(double))
        + (item.Value.Fill?.Stops.Length ?? 0) * 4 + (item.Value.Outlines?.Length ?? 0) * 12
        + (item.Value.Effects?.Length ?? 0) * 36 + (item.Value.UnknownReasons?.Sum(reason => reason.Length * sizeof(char)) ?? 0));

    internal void BeginFrame(object? revision)
    {
        if (revision is not null && ReferenceEquals(frame, revision)) return;
        frame = revision; current.Clear(); remaining = MaxFramePixels;
    }
    internal void Clear() { frame = null; current.Clear(); proofs.Clear(); order.Clear(); }

    internal static SourceStyleEvidence?[] ForPage(IReadOnlyList<SourceStyleEvidence?> evidence,
        IReadOnlyList<TextRegion> regions, IReadOnlyList<bool> balloons, IReadOnlyList<bool> bands, int height,
        bool containersKnown = false)
    {
        var heights = evidence.Where(value => value is { LetterHeight: > 0, ScaleIsEstimate: false })
            .Select(value => value!.LetterHeight!.Value).Order().ToArray();
        double? body = heights.Length >= 3 ? heights[heights.Length / 2] : null;
        var roles = new LetteringRole?[evidence.Count];
        var cues = new string?[evidence.Count];
        for (int i = 0; i < evidence.Count; i++)
        {
            if (evidence[i] is not { } measured) continue;
            double? scale = measured.ScaleIsEstimate ? null : measured.LetterHeight / body;
            if (scale is { } ratio)
            {
                roles[i] = ratio >= 1.5 ? LetteringRole.Display : ratio <= .7 ? LetteringRole.Aside : LetteringRole.Body;
                cues[i] = "body-scale";
                if (ratio >= 1.5 && (ratio >= 2 || containersKnown && !balloons.Any(value => value) && regions[i].Bounds.Top < height / 3.0))
                { roles[i] = LetteringRole.Title; cues[i] = ratio >= 2 ? "double-body-scale" : "top-third-no-balloons"; }
            }
            if (ChapterHeading.IsMatch(regions[i].Text)) { roles[i] = LetteringRole.Heading; cues[i] = "chapter-heading"; }
            var credit = Credit.Match(regions[i].Text);
            bool Name(string value)
            {
                string run = value.Trim(' ', '\t', '：', ':', '・', '　');
                return run.Length <= 30 && run.Count(char.IsLetter) >= 2
                    && run.All(character => char.IsLetter(character) || char.IsWhiteSpace(character) || character is '・' or 'ー');
            }
            bool nearbyName = credit.Success && (Name(regions[i].Text[(credit.Index + credit.Length)..])
                || regions.Where((_, index) => index != i).Any(other => Name(other.Text) && !Credit.IsMatch(other.Text)
                    && Rectangle.Inflate(regions[i].Bounds, regions[i].Bounds.Height * 2, regions[i].Bounds.Height * 2).IntersectsWith(other.Bounds)));
            if (nearbyName) { roles[i] = LetteringRole.Credit; cues[i] = "credit-and-name"; }
            bool wideStack = measured.Fill is not null && measured.Effects is { Length: > 0 }
                && measured.Footprint is { } footprint
                && footprint.Width + measured.Effects.Max(effect => 2 * effect.Radius + Math.Abs(effect.Dx)) > regions[i].Bounds.Width * .7;
            if (bands[i] || wideStack) { roles[i] = LetteringRole.Banner; cues[i] = bands[i] ? "display-band" : "wide-fill-halo-stack"; }
        }
        var weights = evidence.Where((value, index) => roles[index] == LetteringRole.Body && value is { Weight: > 0, WeightIsRelative: false })
            .Select(value => value!.Weight!.Value).Order().ToArray();
        double? bodyWeight = weights.Length >= 3 ? weights[weights.Length / 2] : null;
        return evidence.Select((value, index) => value is null ? null : value with {
            Role = roles[index], RoleCue = cues[index],
            Weight = !value.WeightIsRelative && bodyWeight is { } reference ? value.Weight / reference : value.Weight,
            WeightIsRelative = value.WeightIsRelative || value.Weight is not null && bodyWeight is not null,
            UnknownReasons = roles[index] is null ? (value.UnknownReasons ?? Array.Empty<string>()).Append("role:no-source-cue").ToArray() : value.UnknownReasons
        }).ToArray();
    }

    internal SourceStyleEvidence Get(byte[] pixels, int width, int height, Rectangle source, CancellationToken token)
        => Get(pixels, width, height, source, source, null, token);

    internal SourceStyleEvidence Get(byte[] pixels, int width, int height, TextRegion region, CancellationToken token)
        => Get(pixels, width, height, region.Bounds, region.SourceEvidenceBounds ?? region.Bounds, region.Ownership, token);

    private SourceStyleEvidence Get(byte[] pixels, int width, int height, Rectangle identity, Rectangle source,
        OwnershipMask? ownership, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var currentKey = (identity, source, ownership);
        if (current.TryGetValue(currentKey, out var cached)) { ownership?.TakeLabels(); return cached; }
        var image = new Rectangle(0, 0, width, height);
        if (source.Width <= 0 || source.Height <= 0 || !image.Contains(source)) return SourceStyleEvidence.Unknown;
        int margin = Math.Max(6, (int)Math.Ceiling(source.Height * .15));
        var crop = Rectangle.Intersect(image, Rectangle.Inflate(source, margin, margin));
        int stride = ownership?.Scale ?? 1;
        while ((long)((crop.Width + stride - 1) / stride) * ((crop.Height + stride - 1) / stride) > MaxRegionPixels) stride++;
        int sampledWidth = (crop.Width + stride - 1) / stride, sampledHeight = (crop.Height + stride - 1) / stride;
        int area = sampledWidth * sampledHeight;
        if (area > remaining || pixels.LongLength < (long)width * height * 4)
            return SourceStyleEvidence.Unknown;
        remaining -= area;
        var copy = new byte[area * 4];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int y = 0; y < crop.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(pixels, ((crop.Top + y) * width + crop.Left) * 4, crop.Width * 4);
            if (y % stride != 0) continue;
            for (int x = 0; x < sampledWidth; x++)
                Array.Copy(pixels, ((crop.Top + y) * width + crop.Left + x * stride) * 4, copy,
                    (y / stride * sampledWidth + x) * 4, 4);
        }
        // Complete source/context bytes prove scroll reuse; coordinates and readiness are absent.
        string pixelsKey = crop.Width + ":" + crop.Height + ":" + Convert.ToHexString(hash.GetHashAndReset());
        string key = pixelsKey + (ownership is null ? "" : $":{ownership.Hash}:{ownership.Bounds.X - crop.X}:{ownership.Bounds.Y - crop.Y}:{ownership.Bounds.Width}:{ownership.Bounds.Height}:{ownership.Scale}:{ownership.Vertical}:{ownership.RotationDeg}");
        byte[]? labels = ownership?.TakeLabels();
        bool hasProof = proofs.TryGetValue(key, out var evidence);
        if (!hasProof && ownership is not null && labels is null)
        {
            key = pixelsKey;
            hasProof = proofs.TryGetValue(key, out evidence);
        }
        if (!hasProof)
        {
            var flat = Analyze(copy, sampledWidth, sampledHeight, token);
            evidence = flat;
            var glyphs = MeasureGlyphs(copy, sampledWidth, sampledHeight, token);
            // Ambiguous cores on qualified paper stay unknown; an unqualified ground can still contain isolated glyphs.
            if (evidence == SourceStyleEvidence.Unknown) evidence = glyphs;
            evidence = evidence with { LetterHeight = glyphs.LetterHeight ?? evidence.LetterHeight };
            // Broad context components can guide legacy layout without proving that the lettering has that scale.
            evidence = evidence with { ScaleIsEstimate = evidence.LetterHeight is not null && evidence.LetterHeight != flat.LetterHeight };
            if (stride > 1) evidence = evidence with { LetterHeight = evidence.LetterHeight * stride, SampleStride = stride };
            if (labels is not null && ownership is not null)
            {
                var sampled = new byte[area];
                for (int y = 0; y < sampledHeight; y++) for (int x = 0; x < sampledWidth; x++)
                {
                    int mx = crop.Left + x * stride - ownership.Bounds.Left, my = crop.Top + y * stride - ownership.Bounds.Top;
                    if ((uint)mx < ownership.Bounds.Width && (uint)my < ownership.Bounds.Height)
                        sampled[y * sampledWidth + x] = ownership.LabelAt(labels, mx, my);
                }
                var measured = SourceStyleMeasurements.Measure(copy, sampledWidth, sampledHeight, sampled, stride,
                    ownership.Vertical, ownership.RotationDeg, token);
                evidence = measured with {
                    Foreground = flat.Foreground ?? measured.Foreground,
                    Outline = flat.Outline ?? measured.Outline,
                    LetterHeight = measured.LetterHeight ?? flat.LetterHeight * stride,
                    NormalizedStroke = flat.NormalizedStroke,
                    ForegroundGradient = flat.ForegroundGradient ?? measured.ForegroundGradient,
                    OutlineRatio = flat.OutlineRatio ?? measured.OutlineRatio,
                    GlyphOwnership = true
                };
            }
            else evidence = evidence with { Fill = evidence.Foreground is { } color ? new Paint(new[] { color }, 0)
                    : evidence.ForegroundGradient is { } gradient ? new Paint(new[] { gradient.Top, gradient.Bottom }, 90) : null,
                Outlines = evidence.Outline is { } outline && evidence.OutlineRatio is { } ratio ? new[] { new Stroke(outline, ratio) } : null,
                UnknownReasons = new[] { ownership is null ? "ownership:unknown" : "ownership:consumed" } };
            AnalysisCount++; AnalyzedPixels += area; AnalysisThreadId = Environment.CurrentManagedThreadId;
            while (proofs.Count >= MaxEntries) proofs.Remove(order.Dequeue());
            proofs.Add(key, evidence); order.Enqueue(key);
        }
        return Remember(evidence!.Footprint is { } footprint ? evidence with {
            Footprint = new System.Windows.Rect(footprint.X + crop.Left, footprint.Y + crop.Top, footprint.Width, footprint.Height)
        } : evidence);
        SourceStyleEvidence Remember(SourceStyleEvidence value)
        {
            if (current.Count < MaxEntries && (ownership is null || value.GlyphOwnership)) current[currentKey] = value;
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
