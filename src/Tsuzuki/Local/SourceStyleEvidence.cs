using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace Tsuzuki.Local;

internal enum SourceStyleConfidence { Unknown, Qualified }
internal sealed record Paint(Color[] Stops, double AngleDeg);
internal sealed record Stroke(Color Color, double Width);
internal sealed record Halo(Color Color, double Radius, double Opacity, double Dx, double Dy);
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<Terminal>))]
internal enum Terminal { Rounded, Square, Pointed, Brush }
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<LetteringRole>))]
internal enum LetteringRole { Body, Aside, Display, Heading, Title, Credit, Banner }
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<WeightClass>))]
internal enum WeightClass { Thin, Light, Regular, Bold, Black }

internal static class TitleLettering
{
    internal static IReadOnlyList<TextRegion> TranslationCandidates(IReadOnlyList<TextRegion> regions,
        IReadOnlyList<SourceStyleEvidence?> evidence)
    {
        var unread = regions.Where(region => !region.KeepOriginal && string.IsNullOrWhiteSpace(region.Text)).ToArray();
        if (unread.Length == 0) return regions;
        TextRegion[]? pending = null;
        for (int i = 0; i < regions.Count; i++)
            if (evidence[i] is { Role: LetteringRole.Title or LetteringRole.Heading,
                    Footprint: { } footprint, LetterHeight: > 0 } source
                && unread.Any(region => Math.Min(region.Bounds.Width, region.Bounds.Height) is var scale
                    && scale >= source.LetterHeight / 1.8 && scale <= source.LetterHeight * 1.8
                    && AdjacentLines(footprint, new System.Windows.Rect(region.Bounds.X, region.Bounds.Y,
                        region.Bounds.Width, region.Bounds.Height))))
            {
                pending ??= regions.ToArray();
                pending[i] = regions[i] with { TextCompleteness = SourceCompleteness.Unknown };
            }
        return pending ?? regions;
    }

    /// <summary>The list with everything that can be part of a title held back.</summary>
    internal static IReadOnlyList<TextRegion> WithoutTitles(IReadOnlyList<TextRegion> regions, IReadOnlyList<SourceStyleEvidence?> evidence)
        => regions.Select((region, i) => evidence[i]?.Role is LetteringRole.Title or LetteringRole.Heading or LetteringRole.Display or LetteringRole.Banner
            ? region with { TextCompleteness = SourceCompleteness.Unknown } : region).ToArray();

    // UNSURE_READING in local-ocr/worker.py, for the parts of a title, which are joined only here. Change both together.
    internal const double UnsureReading = -.55;

    /// <summary>How sure the reader was of a whole: the mean over all letters of its parts. Null when it told no score.</summary>
    internal static double? Sureness(IEnumerable<TextRegion> parts)
    {
        var read = parts.Where(part => part.RecognitionScore is not null)
            .Select(part => (Score: part.RecognitionScore!.Value, Letters: part.Text.Count(char.IsLetterOrDigit))).ToArray();
        int letters = read.Sum(part => part.Letters);
        return letters == 0 ? null : Math.Round(read.Sum(part => part.Score * part.Letters) / letters, 4);
    }

    internal static bool NeedsColourRecovery(SourceStyleEvidence? source)
        => source is { GlyphOwnership: false, Fill: null, Foreground: { } colour, Outline: not null,
                Role: LetteringRole.Title or LetteringRole.Heading or LetteringRole.Display or LetteringRole.Banner }
            && Math.Max(colour.R, Math.Max(colour.G, colour.B)) - Math.Min(colour.R, Math.Min(colour.G, colour.B)) >= 64;

    internal static string? ReplacementFailure(TextRegion region, SourceStyleEvidence? source, string? translation = null,
        DisplayFit? fit = null)
    {
        if (source?.Role == LetteringRole.Credit && region.Disposition == SourceTextDisposition.LatinMixed
            && !string.IsNullOrWhiteSpace(translation) && !CleanThaiName(translation)) return "credit-unclean-name";
        if (region.TitleSubstitution?.Source == "glyph-components"
            && (source?.GlyphOwnership != true || region.Cover.Parts.Count == 0
                || region.Cover.Parts.Any(part => part.Patch is not PatchState.Delivered))) return "title-erase-unproven";
        if (region.TitleSubstitution?.Source == "glyph-components" && translation is { Length: > 0 }
            && (fit?.Fits != true || (fit.LineHeight is > 0 ? fit.FontSize < fit.BodySize
                || fit.Text.Contains('\n') && !(fit.MinRowInkGap >= Math.Max(2, fit.FontSize * .1) - .001)
                : (source?.Vertical == true ? fit.PaintedExtent.Height / fit.Footprint.Height
                    : fit.PaintedExtent.Width / fit.Footprint.Width) < .8))) return "title-unfit-span";
        if (source is { Role: LetteringRole.Heading, Footprint: { } heading }
            && heading.Height > heading.Width * 2.5 && region.AccentLines is { Length: 1 } headingLines
            && headingLines[0].Vertical && fit?.Fits != true) return "title-unfit-heading-span";
        if (source is not { Role: LetteringRole.Title, Footprint: { } footprint, LetterHeight: > 0 }
            || footprint.IsEmpty || region.Cover.Parts.Count == 0) return null;
        var parts = region.Cover.Parts.Select(part => new System.Windows.Rect(
            region.Bounds.X + part.Lettering.X, region.Bounds.Y + part.Lettering.Y,
            part.Lettering.Width, part.Lettering.Height)).ToArray();
        var covered = parts.Aggregate(System.Windows.Rect.Union);
        covered.Inflate(source.SampleStride, source.SampleStride);
        if (!covered.Contains(footprint)) return "title-incomplete-footprint";
        if (!source.GlyphOwnership && region.AccentLines is { Length: 1 } lines && !lines[0].Vertical
            && footprint.Width >= 2.5 * footprint.Height
            && lines[0].Bounds.Height <= source.LetterHeight * 1.8
            && lines[0].Bounds.Width >= 2 * lines[0].Bounds.Height)
        {
            var line = lines[0].Bounds;
            double margin = source.LetterHeight.Value / 4;
            if (footprint.Left > region.Bounds.X + line.Left + margin
                || footprint.Right < region.Bounds.X + line.Right - margin) return "title-incomplete-span";
        }
        if (region.MembershipEvidence == PassageMembershipEvidence.SharedLettering && !source.GlyphOwnership)
            return "title-unproven-group-mask";
        return null;
    }

    private static bool CleanThaiName(string value) => value.Any(character => character is >= '\u0e01' and <= '\u0e2e')
        && value.All(character => character is >= '\u0e01' and <= '\u0e3a' or >= '\u0e40' and <= '\u0e4e'
            || char.IsWhiteSpace(character) || character is '-' or '\'');

    internal static IReadOnlyList<TextRegion> Group(IReadOnlyList<TextRegion> regions, IReadOnlyList<SourceStyleEvidence?> evidence)
    {
        if (regions.Count != evidence.Count) throw new ArgumentException("Every title needs source evidence.");
        var candidates = Enumerable.Range(0, regions.Count).Where(i => regions[i].Disposition != SourceTextDisposition.LatinKept && !regions[i].SecondLookFailed
            && (regions[i].PassageId is null || regions[i].PassageId!.StartsWith("lettering:", StringComparison.Ordinal))
            && !string.IsNullOrWhiteSpace(regions[i].Text) && regions[i].TextCompleteness == SourceCompleteness.Complete
            && evidence[i] is { Role: LetteringRole.Title or LetteringRole.Heading or LetteringRole.Banner, GroupingColor: not null,
                GroupingStrokeMin: > 0, GroupingStrokeMax: > 0, Footprint: not null, LetterHeight: > 0 }).ToArray();
        TextRegion[]? grouped = null;
        var used = new HashSet<int>();
        foreach (int first in candidates)
        {
            if (used.Contains(first)) continue;
            var members = new List<int> { first };
            foreach (int other in candidates)
                if (other != first && !used.Contains(other) && members.All(member => Match(member, other))) members.Add(other);
            if (members.Count is < 2 or > 16) continue;
            bool vertical = evidence[first]!.Footprint!.Value.Height > evidence[first]!.Footprint!.Value.Width;
            members = (vertical ? members.OrderByDescending(i => regions[i].Bounds.X).ThenBy(i => regions[i].Bounds.Y)
                : members.OrderBy(i => regions[i].Bounds.Y).ThenBy(i => regions[i].Bounds.X)).ToList();
            string? existing = regions[members[0]].PassageId;
            string identity = existing is not null && members.All(i => regions[i].PassageId == existing
                && regions[i].PassageCount == members.Count) ? existing
                : "lettering:" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                    string.Join(";", members.Select(i => regions[i].Bounds.ToString())))));
            grouped ??= regions.ToArray();
            // Held back whole or not at all, and not when a name found elsewhere has replaced the reading of a part.
            bool unsure = members.Any(i => regions[i].TitleUnreadable) && members.All(i => regions[i].TitleSubstitution is null)
                && Sureness(members.Select(i => regions[i])) <= UnsureReading;
            for (int order = 0; order < members.Count; order++)
            {
                int i = members[order]; used.Add(i);
                grouped[i] = regions[i] with { PassageId = identity, PassageOrder = order, PassageCount = members.Count, TitleUnreadable = unsure,
                    MembershipEvidence = PassageMembershipEvidence.SharedLettering, MembershipConfidence = PassageMembershipConfidence.Confirmed };
            }
        }
        return grouped is null || grouped.SequenceEqual(regions) ? regions : grouped;

        bool Match(int first, int second)
        {
            var a = evidence[first]!; var b = evidence[second]!;
            if (a.Role != b.Role || SourceStyleMeasurements.DeltaE(a.GroupingColor!.Value, b.GroupingColor!.Value) > 10
                || a.GroupingStrokeMin > b.GroupingStrokeMax || b.GroupingStrokeMin > a.GroupingStrokeMax
                || Math.Max(a.LetterHeight!.Value, b.LetterHeight!.Value) > Math.Min(a.LetterHeight.Value, b.LetterHeight.Value) * 1.8) return false;
            return AdjacentLines(a.Footprint!.Value, b.Footprint!.Value);
        }
    }

    private static bool AdjacentLines(System.Windows.Rect x, System.Windows.Rect y)
    {
        bool vertical = x.Height > x.Width * 2.5 && y.Height > y.Width * 2.5;
        bool horizontal = x.Width > x.Height * 2.5 && y.Width > y.Height * 2.5;
        if (!vertical && !horizontal || x.IntersectsWith(y)) return false;
        double overlap = vertical ? Math.Min(x.Bottom, y.Bottom) - Math.Max(x.Top, y.Top)
            : Math.Min(x.Right, y.Right) - Math.Max(x.Left, y.Left);
        double smaller = vertical ? Math.Min(x.Height, y.Height) : Math.Min(x.Width, y.Width);
        var union = System.Windows.Rect.Union(x, y);
        return overlap >= smaller / 2 && (vertical ? union.Width <= Math.Max(x.Height, y.Height)
            : union.Height <= Math.Max(x.Width, y.Width));
    }
}

// Source observations, not a caption preset. Unknown properties never acquire confidence
// from the other properties or from translation, geometry, paper brightness or emotion.
internal sealed record SourceStyleEvidence(Color? Foreground = null, Color? Outline = null,
    double? LetterHeight = null, double? NormalizedStroke = null,
    (Color Top, Color Bottom)? ForegroundGradient = null, double? OutlineRatio = null, ThaiTypefaceCategory? FontCategory = null,
    Paint? Fill = null, Stroke[]? Outlines = null, Halo[]? Effects = null, double? Weight = null,
    double? Contrast = null, double? SlantDeg = null, Terminal? Terminals = null, double? Irregularity = null,
    double? RotationDeg = null, bool? Vertical = null, System.Windows.Rect? Footprint = null, LetteringRole? Role = null,
    string[]? UnknownReasons = null, int SampleStride = 1, string? RoleCue = null,
    bool WeightIsRelative = false, bool GlyphOwnership = false, FaceVector? FaceVector = null, bool ScaleIsEstimate = false,
    double? StrokeEm = null, WeightClass? WeightClass = null, string? WeightSource = null, bool PatchEvidence = false,
    SourceAccent[]? Accents = null, double?[]? LineRidgeRatios = null,
    Color? GroupingColor = null, double? GroupingStrokeMin = null, double? GroupingStrokeMax = null)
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
    // A label is set off from the name, or no hiragana follows it: speech that opens with the word manga runs on.
    private static readonly System.Text.RegularExpressions.Regex Credit = new(
        @"^\s*(原作|作画|著|漫画|イラスト|脚本)(?=\s*[:：・/／\s]|[^\p{IsHiragana}]*$)");
    private static bool EndsSentence(string text) => text.TrimEnd().TrimEnd('」', '』', '）', ')', '"').TrimEnd().EndsWith('。');
    internal const int MaxRegionPixels = 65_536;
    internal const int MaxEntries = 256;
    private object? frame;
    private readonly Dictionary<(Rectangle Identity, Rectangle Source, OwnershipMask? Ownership, string? RecoveredText), SourceStyleEvidence> current = new();
    private readonly Dictionary<string, SourceStyleEvidence> proofs = new();
    private readonly Queue<string> order = new();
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
        frame = revision; current.Clear();
    }
    internal void Clear() { frame = null; current.Clear(); proofs.Clear(); order.Clear(); }

    // Own-box geometry never establishes paint, a face, a role, or the worker's vertical flag.
    internal static (SourceStyleEvidence Evidence, int SampledPixels) MeasureRegionGeometry(byte[] pixels, int width, int height,
        Rectangle source, Rectangle context, int pixelBudget = MaxRegionPixels, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var image = new Rectangle(0, 0, width, height);
        if (source.Width <= 0 || source.Height <= 0 || !image.Contains(source)
            || pixels.LongLength != (long)width * height * 4 || pixelBudget < 64) return (SourceStyleEvidence.Unknown, 0);
        pixelBudget = Math.Min(pixelBudget, MaxRegionPixels);
        int sampledPixels = 0;
        int margin = Math.Max(6, (int)Math.Ceiling(Math.Min(source.Width, source.Height) * .15));
        var own = Rectangle.Intersect(image, Rectangle.Inflate(source, margin, margin));
        int ownStride = Stride(own, pixelBudget / 2);
        var ownPixels = Sample(own, ownStride);
        int ownWidth = (own.Width + ownStride - 1) / ownStride, ownHeight = (own.Height + ownStride - 1) / ownStride;
        var modes = new List<(int R, int G, int B)> { (-1, 0, 0), (-2, 0, 0), (-3, 0, 0) };
        var histogram = new int[4096];
        for (int i = 0; i < ownWidth * ownHeight; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int at = i * 4;
            if (ownPixels[at + 3] != 255) return (SourceStyleEvidence.Unknown, sampledPixels);
            histogram[(ownPixels[at + 2] >> 4) * 256 + (ownPixels[at + 1] >> 4) * 16 + (ownPixels[at] >> 4)]++;
        }
        for (int pick = 0; pick < 6; pick++)
        {
            int best = -1;
            for (int k = 0; k < histogram.Length; k++)
            {
                int r = (k / 256) * 16 + 7, g = (k / 16 % 16) * 16 + 7, b = (k % 16) * 16 + 7;
                if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) < 64) continue;
                if (histogram[k] >= 16 && (best < 0 || histogram[k] > histogram[best])) best = k;
            }
            if (best < 0) break;
            var color = ((best / 256) * 16 + 7, (best / 16 % 16) * 16 + 7, (best % 16) * 16 + 7);
            modes.Add(color);
            for (int k = 0; k < histogram.Length; k++)
                if (Math.Abs((k / 256) * 16 + 7 - color.Item1) <= 32
                    && Math.Abs((k / 16 % 16) * 16 + 7 - color.Item2) <= 32
                    && Math.Abs((k % 16) * 16 + 7 - color.Item3) <= 32) histogram[k] = 0;
        }
        var bestOwn = Measure(ownPixels, ownWidth, ownHeight, own, ownStride, modes);
        bestOwn = (CompleteColumnFragments(bestOwn.Evidence, bestOwn.Color), bestOwn.Color);
        if (bestOwn.Evidence.Footprint is null || bestOwn.Color.R < 0) return (bestOwn.Evidence, sampledPixels);

        // A repeated chromatic run can continue beyond an incomplete OCR box. The seed colour
        // and transverse alignment must still come from the region's own pixels.
        int contextMargin = Math.Max(6, (int)Math.Ceiling(context.Height * .15));
        var broad = Rectangle.Intersect(image, Rectangle.Inflate(context, contextMargin, contextMargin));
        int remainingPixels = pixelBudget - ownWidth * ownHeight;
        if (broad.IsEmpty || broad == own || remainingPixels < 64) return (bestOwn.Evidence, sampledPixels);
        int broadStride = Stride(broad, remainingPixels);
        var broadPixels = Sample(broad, broadStride);
        var extended = Measure(broadPixels, (broad.Width + broadStride - 1) / broadStride,
            (broad.Height + broadStride - 1) / broadStride, broad, broadStride, new[] { bestOwn.Color });
        return (extended.Evidence.Footprint is not null ? extended.Evidence : bestOwn.Evidence, sampledPixels);

        // Complete disconnected radicals only inside an already qualified narrow column.
        // The dominant core and column alignment remain the seed; geometry does not claim
        // worker Vertical, ownership or paint. Broad/multiple-column OCR boxes abstain.
        SourceStyleEvidence CompleteColumnFragments(SourceStyleEvidence candidate, (int R, int G, int B) color)
        {
            if (candidate.Footprint is not { } footprint || candidate.LetterHeight is not { } measuredHeight
                || source.Height <= source.Width * 2.5 || source.Width > footprint.Width * 1.35
                || footprint.Height < source.Height * .45) return candidate;
            int minor = Math.Max(1, source.Width / ownStride);
            int bridge = Math.Max(1, minor / 12);
            int transverse = Math.Min(margin, (int)Math.Ceiling(footprint.Width * .25));
            int fromX = Math.Max(0, (int)Math.Floor((footprint.Left - transverse - own.Left) / ownStride));
            int toX = Math.Min(ownWidth, (int)Math.Ceiling((footprint.Right + transverse - own.Left) / ownStride));
            var lefts = new int[ownHeight]; var rights = new int[ownHeight]; var counts = new int[ownHeight];
            Array.Fill(lefts, int.MaxValue);
            int total = 0;
            for (int y = 0; y < ownHeight; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = fromX; x < toX; x++)
                {
                    int at = (y * ownWidth + x) * 4, b = ownPixels[at], g = ownPixels[at + 1], r = ownPixels[at + 2];
                    bool ink = color.R == -1 ? Math.Max(r, Math.Max(g, b)) <= 64
                        : color.R == -2 ? Math.Min(r, Math.Min(g, b)) >= 224
                        : color.R == -3 ? Math.Max(r, Math.Max(g, b)) < 128
                        : Math.Abs(r - color.R) <= 24 && Math.Abs(g - color.G) <= 24 && Math.Abs(b - color.B) <= 24;
                    if (!ink) continue;
                    lefts[y] = Math.Min(lefts[y], x); rights[y] = Math.Max(rights[y], x); counts[y]++; total++;
                }
            }
            var heights = new int[64];
            int count = 0, support = 0, left = ownWidth, right = 0, top = ownHeight, bottom = 0;
            for (int row = 0; row < ownHeight;)
            {
                if (counts[row] == 0) { row++; continue; }
                int start = row, end = row, runLeft = ownWidth, runRight = 0, area = 0;
                for (; row < ownHeight; row++)
                {
                    if (counts[row] == 0)
                    {
                        if (row - end > bridge) break;
                        continue;
                    }
                    end = row; runLeft = Math.Min(runLeft, lefts[row]); runRight = Math.Max(runRight, rights[row]); area += counts[row];
                }
                int extent = end - start + 1;
                if (extent < Math.Max(3, minor * .4) || extent > minor * 1.5) continue;
                if (count == heights.Length) return candidate;
                heights[count++] = extent; support += area;
                left = Math.Min(left, runLeft); right = Math.Max(right, runRight);
                top = Math.Min(top, start); bottom = Math.Max(bottom, end);
            }
            if (count < 2 || support < total * .8) return candidate;
            Array.Sort(heights, 0, count);
            // A lone tall run can join adjacent glyphs through nearby art or small gaps.
            if (count >= 3 && count * 4 / 5 == count - 1 && heights[count - 1] >= heights[count - 2] * 1.5) return candidate;
            double glyphHeight = heights[count * 4 / 5] * ownStride;
            var completed = new System.Windows.Rect(own.Left + left * ownStride, own.Top + top * ownStride,
                (right - left + 1) * ownStride, (bottom - top + 1) * ownStride);
            if (!completed.Contains(footprint) || completed.Width > footprint.Width * 1.35
                || completed.Height > footprint.Height * 1.15 || glyphHeight < measuredHeight
                || Math.Abs(completed.X + completed.Width / 2 - footprint.X - footprint.Width / 2) > footprint.Width * .15)
                return candidate;
            return candidate with { LetterHeight = glyphHeight, Footprint = completed };
        }

        static int Stride(Rectangle crop, int budget)
        {
            int stride = 1;
            while ((long)((crop.Width + stride - 1) / stride) * ((crop.Height + stride - 1) / stride) > budget) stride++;
            return stride;
        }
        byte[] Sample(Rectangle crop, int stride)
        {
            int sw = (crop.Width + stride - 1) / stride, sh = (crop.Height + stride - 1) / stride;
            sampledPixels += sw * sh;
            var copy = new byte[sw * sh * 4];
            for (int y = 0; y < sh; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < sw; x++)
                {
                    int from = ((crop.Top + y * stride) * width + crop.Left + x * stride) * 4, to = (y * sw + x) * 4;
                    copy[to] = pixels[from]; copy[to + 1] = pixels[from + 1];
                    copy[to + 2] = pixels[from + 2]; copy[to + 3] = pixels[from + 3];
                }
            }
            return copy;
        }
        (SourceStyleEvidence Evidence, (int R, int G, int B) Color) Measure(byte[] copy, int sw, int sh,
            Rectangle crop, int stride, IReadOnlyList<(int R, int G, int B)> colors)
        {
            int length = sw * sh;
            var seen = new byte[length]; var queue = new int[length];
            var components = new List<(Rectangle Bounds, int Area, double Seed, int Perimeter)>();
            var monochrome = new List<(Rectangle Bounds, int Area, double Seed, int Perimeter)>();
            double fx = (source.Left - crop.Left) / (double)stride, fy = (source.Top - crop.Top) / (double)stride;
            double fw = source.Width / (double)stride, fh = source.Height / (double)stride;
            double bestScore = 0;
            SourceStyleEvidence best = SourceStyleEvidence.Unknown;
            (int R, int G, int B) bestColor = default;
            foreach (var color in colors.Append((R: -4, G: 0, B: 0)))
            {
                components.Clear();
                if (color.R == -4 && fw < fh) continue;
                bool Ink(int i)
                {
                    int at = i * 4, b = copy[at], g = copy[at + 1], r = copy[at + 2];
                    return color.R == -1 ? Math.Max(r, Math.Max(g, b)) <= 64
                        : color.R == -2 ? Math.Min(r, Math.Min(g, b)) >= 224
                        : color.R == -3 ? Math.Max(r, Math.Max(g, b)) < 128
                        : Math.Abs(r - color.R) <= 24 && Math.Abs(g - color.G) <= 24 && Math.Abs(b - color.B) <= 24;
                }
                // Reuse isolated components; combining black/white pixel masks would join the paper.
                if (color.R == -4) components.AddRange(monochrome);
                else
                {
                    for (int i = 0; i < length; i++)
                    {
                        if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                        seen[i] = Ink(i) ? (byte)0 : (byte)1;
                    }
                    for (int seed = 0; seed < length; seed++)
                    {
                        if ((seed & 4095) == 0) token.ThrowIfCancellationRequested();
                        if (seen[seed] != 0) continue;
                        int head = 0, tail = 1, left = sw, top = sh, right = 0, bottom = 0, perimeter = 0;
                        queue[0] = seed; seen[seed] = 2;
                        while (head < tail)
                        {
                            if ((head & 4095) == 0) token.ThrowIfCancellationRequested();
                            int i = queue[head++], x = i % sw, y = i / sw;
                            left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                            {
                                int nx = x + dx, ny = y + dy;
                                if ((uint)nx >= sw || (uint)ny >= sh)
                                { if (Math.Abs(dx) + Math.Abs(dy) == 1) perimeter++; continue; }
                                int n = ny * sw + nx;
                                if (seen[n] == 1 && Math.Abs(dx) + Math.Abs(dy) == 1) perimeter++;
                                if (seen[n] == 0) { seen[n] = 2; queue[tail++] = n; }
                            }
                        }
                        int w = right - left + 1, h = bottom - top + 1;
                        if (left == 0 || top == 0 || right == sw - 1 || bottom == sh - 1 || tail < 9
                            || Math.Min(w, h) < 3 || w > h * 6 || h > w * 6
                            || w > Math.Max(fw, fh) * .9 || h > Math.Max(fw, fh) * .9) continue;
                        if (fh > fw * 1.5 && Math.Abs(left + w / 2.0 - fx - fw / 2) > fw * .8
                            || fw > fh * 1.5 && Math.Abs(top + h / 2.0 - fy - fh / 2) > fh * .8) continue;
                        double overlap = Math.Max(0, Math.Min(right + 1, fx + fw) - Math.Max(left, fx))
                            * Math.Max(0, Math.Min(bottom + 1, fy + fh) - Math.Max(top, fy));
                        components.Add((new Rectangle(left, top, w, h), tail, overlap, perimeter));
                        if (components.Count > 128) break;
                    }
                }
                if (color.R is -1 or -2 or -3 && components.Count <= 128)
                    foreach (var component in components)
                        if (!monochrome.Any(other => other.Bounds.IntersectsWith(component.Bounds))) monochrome.Add(component);
                if (components.Count is < 2 or > 128) continue;
                var heights = new int[components.Count];
                foreach (var reference in components)
                {
                    int count = 0; double score = 0; Rectangle bounds = Rectangle.Empty;
                    bool Eligible((Rectangle Bounds, int Area, double Seed, int Perimeter) component) => component.Bounds.Height >= reference.Bounds.Height / 1.8
                        && component.Bounds.Height <= reference.Bounds.Height && component.Area >= reference.Area / 4.0;
                    var connected = new bool[components.Count];
                    var pending = new int[components.Count];
                    int head = 0, tail = 0;
                    for (int i = 0; i < components.Count; i++)
                        if (Eligible(components[i]) && components[i].Seed > 0)
                        { connected[i] = true; pending[tail++] = i; }
                    while (head < tail)
                    {
                        var seedBounds = components[pending[head++]].Bounds;
                        for (int i = 0; i < components.Count; i++)
                        {
                            if (connected[i] || !Eligible(components[i])) continue;
                            var candidate = components[i].Bounds;
                            bool aligned = fw >= fh
                                ? seedBounds.Top < candidate.Bottom && candidate.Top < seedBounds.Bottom
                                    && Math.Max(seedBounds.Left, candidate.Left) - Math.Min(seedBounds.Right, candidate.Right) <= reference.Bounds.Height * 2
                                : seedBounds.Left < candidate.Right && candidate.Left < seedBounds.Right
                                    && Math.Max(seedBounds.Top, candidate.Top) - Math.Min(seedBounds.Bottom, candidate.Bottom) <= reference.Bounds.Height * 2;
                            if (aligned) { connected[i] = true; pending[tail++] = i; }
                        }
                    }
                    for (int i = 0; i < components.Count; i++)
                    {
                        if (!connected[i]) continue;
                        var component = components[i]; var candidate = component.Bounds;
                        bounds = count == 0 ? candidate : Rectangle.Union(bounds, candidate);
                        heights[count++] = candidate.Height; score += component.Seed;
                    }
                    if (count < 2 || score <= bestScore) continue;
                    Array.Sort(heights, 0, count);
                    double letterHeight = heights[count * 4 / 5] * stride;
                    if (bounds.Width > bounds.Height * 2.5 && bounds.Height > letterHeight * 1.8
                        || bounds.Height > bounds.Width * 2.5 && bounds.Width > letterHeight * 1.8) continue;
                    // A single display-scale icon cannot enter a repeated-letter cluster's footprint.
                    if (count >= 3 && heights[count - 1] >= heights[count - 2] * 1.5)
                        continue;
                    bestScore = score; bestColor = color;
                    var strokes = Enumerable.Range(0, components.Count).Where(i => connected[i] && components[i].Perimeter > 0)
                        .Select(i => 2.0 * components[i].Area / components[i].Perimeter / components[i].Bounds.Height).Order().ToArray();
                    Color? groupingColor = color.R >= 0 ? Color.FromRgb((byte)color.R, (byte)color.G, (byte)color.B)
                        : color.R == -1 ? Colors.Black : color.R == -2 ? Colors.White : null;
                    best = new SourceStyleEvidence(LetterHeight: letterHeight, SampleStride: stride,
                        Footprint: new System.Windows.Rect(crop.X + bounds.X * stride, crop.Y + bounds.Y * stride,
                            bounds.Width * stride, bounds.Height * stride), GroupingColor: groupingColor,
                        GroupingStrokeMin: strokes.Length > 0 ? strokes[strokes.Length / 4] : null,
                        GroupingStrokeMax: strokes.Length > 0 ? strokes[Math.Min(strokes.Length - 1, strokes.Length * 3 / 4)] : null);
                }
            }
            // Multiple omitted aligned pieces suggest fragmented glyphs; a lone ornament does not void repeated lettering.
            if (fw >= fh && bestColor.R is -1 or -2 or -3 && best.Footprint is { } footprint && best.LetterHeight is { } height)
            {
                int omitted = 0;
                foreach (var component in monochrome)
                {
                    var bounds = new System.Windows.Rect(crop.X + component.Bounds.X * stride,
                        crop.Y + component.Bounds.Y * stride, component.Bounds.Width * stride, component.Bounds.Height * stride);
                    // Smaller prefixes and larger ornaments do not belong to this scale cluster.
                    if (component.Seed <= 0 || footprint.Contains(bounds)
                        || bounds.Height < height / 1.8 || bounds.Height > height * 1.8) continue;
                    bool aligned = footprint.Top < bounds.Bottom && bounds.Top < footprint.Bottom
                        && Math.Max(footprint.Left, bounds.Left) - Math.Min(footprint.Right, bounds.Right) <= height * 2;
                    if (aligned && ++omitted >= 2) { best = SourceStyleEvidence.Unknown; break; }
                }
            }
            return (best, bestColor);
        }
    }

    // A short isolated line can be a source heading without naming its words. A nearby
    // page/panel corner supplies two long straight ground boundaries; a curved balloon
    // supplies neither. This measures context only, never paint, scale or glyph ownership.
    internal static (bool Heading, int SampledPixels) MeasureHeadingContext(byte[] pixels, int width, int height,
        IReadOnlyList<TextRegion> regions, int index, SourceStyleEvidence evidence, double bodyHeight,
        int pixelBudget = 16_384, CancellationToken token = default, bool knownBalloon = false)
    {
        token.ThrowIfCancellationRequested();
        if ((uint)index >= regions.Count || knownBalloon || regions[index].Disposition == SourceTextDisposition.LatinKept
            || EndsSentence(regions[index].Text)
            || evidence is not { LetterHeight: > 0, ScaleIsEstimate: false }
            || !double.IsFinite(evidence.LetterHeight.Value) || !double.IsFinite(bodyHeight) || bodyHeight <= 0
            || evidence.LetterHeight.Value <= bodyHeight * 1.15
            || pixels.LongLength != (long)width * height * 4 || pixelBudget <= 0) return (false, 0);
        var source = regions[index].Bounds;
        var image = new Rectangle(0, 0, width, height);
        double letterHeight = evidence.LetterHeight.Value;
        if (!image.Contains(Rectangle.Inflate(source, 6, 6))
            || Math.Min(source.Width, source.Height) > letterHeight * 2
            || Math.Max(source.Width, source.Height) > letterHeight * 14) return (false, 0);
        int characters = 0;
        foreach (char character in regions[index].Text)
        {
            if (character is '\r' or '\n') return (false, 0);
            if (!char.IsWhiteSpace(character) && !char.IsLowSurrogate(character)) characters++;
        }
        if (characters is < 2 or > 14) return (false, 0);
        var isolated = Rectangle.Inflate(source, Math.Max(4, (int)Math.Ceiling(bodyHeight * .5)),
            Math.Max(4, (int)Math.Ceiling(bodyHeight * .5)));
        for (int i = 0; i < regions.Count; i++)
            if (i != index && regions[i].Disposition != SourceTextDisposition.LatinKept && isolated.IntersectsWith(regions[i].Bounds)) return (false, 0);

        int sampled = 0;
        bool exhausted = false;
        pixelBudget = Math.Min(pixelBudget, 16_384);
        Span<int> samples = stackalloc int[12];
        for (int i = 0; i < samples.Length; i++)
        {
            int fraction = i % 3 + 1;
            int x = (i / 3) switch { 0 => source.Left - 3, 1 => source.Right + 2,
                _ => source.Left + source.Width * fraction / 4 };
            int y = (i / 3) switch { 2 => source.Top - 3, 3 => source.Bottom + 2,
                _ => source.Top + source.Height * fraction / 4 };
            samples[i] = Read(x, y);
        }
        int ground = -1, support = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            int count = 0;
            for (int j = 0; j < samples.Length; j++) if (Same(samples[i], samples[j])) count++;
            if (count > support) { ground = samples[i]; support = count; }
        }
        if (exhausted || support < 8) return (false, sampled);
        bool horizontal = Boundary(0, -1, source.Left + source.Width / 2, source.Top - 3);
        bool vertical = Boundary(1, 0, source.Right + 2, source.Top + source.Height / 2);
        if (!vertical) vertical = Boundary(-1, 0, source.Left - 3, source.Top + source.Height / 2);
        return (!exhausted && horizontal && vertical, sampled);

        int Read(int x, int y)
        {
            if (exhausted || sampled == pixelBudget) { exhausted = true; return -1; }
            if ((sampled++ & 127) == 0) token.ThrowIfCancellationRequested();
            int at = (y * width + x) * 4;
            return pixels[at + 3] == 255 ? pixels[at] | pixels[at + 1] << 8 | pixels[at + 2] << 16 : -1;
        }
        static bool Same(int a, int b) => a >= 0 && b >= 0
            && Math.Abs((a & 255) - (b & 255)) <= 24
            && Math.Abs((a >> 8 & 255) - (b >> 8 & 255)) <= 24
            && Math.Abs((a >> 16 & 255) - (b >> 16 & 255)) <= 24;
        bool Boundary(int dx, int dy, int startX, int startY)
        {
            if (exhausted || !Same(Read(startX, startY), ground)) return false;
            int reach = (int)Math.Min(Math.Max(width, height), Math.Ceiling(letterHeight * 8));
            for (int distance = 1; distance <= reach && !exhausted; distance++)
            {
                int x = startX + dx * distance, y = startY + dy * distance;
                if (x < 6 || y < 6 || x >= width - 6 || y >= height - 6) return false;
                if (Same(Read(x, y), ground)) continue;
                if (distance < letterHeight * .75) return false;
                int half = (int)Math.Ceiling(letterHeight * 3), step = Math.Max(1, (2 * half + 127) / 128);
                int total = 0, straight = 0;
                for (int along = -half; along <= half && !exhausted; along += step)
                {
                    int px = x + (dy == 0 ? 0 : along), py = y + (dx == 0 ? 0 : along);
                    if (px < 6 || py < 6 || px >= width - 6 || py >= height - 6) continue;
                    total++;
                    for (int offset = -2; offset <= 2; offset++)
                        if (!Same(Read(px + dx * offset, py + dy * offset), ground)
                            && Same(Read(px + dx * (offset - 3), py + dy * (offset - 3)), ground))
                        { straight++; break; }
                }
                return !exhausted && total >= 32 && straight >= total * .85;
            }
            return false;
        }
    }

    internal static SourceStyleEvidence?[] ForPage(IReadOnlyList<SourceStyleEvidence?> evidence,
        IReadOnlyList<TextRegion> regions, IReadOnlyList<bool> balloons, IReadOnlyList<bool> bands, int height,
        bool containersKnown = false, double? bodyReference = null)
    {
        var heights = evidence.Where(value => value is { LetterHeight: > 0, ScaleIsEstimate: false })
            .Select(value => value!.LetterHeight!.Value).Order().ToArray();
        double? body = heights.Length >= 3 ? (heights[(heights.Length - 1) / 2] + heights[heights.Length / 2]) / 2
            : bodyReference is > 0 && double.IsFinite(bodyReference.Value) ? bodyReference : null;
        var roles = new LetteringRole?[evidence.Count];
        var cues = new string?[evidence.Count];
        for (int i = 0; i < evidence.Count; i++)
        {
            if (evidence[i] is not { } measured) continue;
            double? scale = measured.ScaleIsEstimate ? null : measured.LetterHeight / body;
            bool sentence = EndsSentence(regions[i].Text);
            if (scale is { } ratio)
            {
                roles[i] = ratio <= .7 ? LetteringRole.Aside
                    : ratio >= 1.5 && !sentence ? LetteringRole.Display : LetteringRole.Body;
                cues[i] = "body-scale";
                if (ratio >= 1.5 && !sentence
                    && (ratio >= 2 || containersKnown && !balloons.Any(value => value) && regions[i].Bounds.Top < height / 3.0))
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
        // A short mixed-script line beside display lettering is a credit candidate, not ordinary dialogue.
        for (int i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            if (balloons[i] || region.Disposition != SourceTextDisposition.LatinMixed || region.Text.Any(char.IsDigit)
                || region.Text.Count(char.IsLetter) is < 2 or > 30 || region.Bounds.Width < region.Bounds.Height * 2) continue;
            if (Enumerable.Range(0, regions.Count).Any(other => other != i && roles[other] == LetteringRole.Title
                && evidence[other]?.LetterHeight is > 0 && region.Bounds.Height < evidence[other]!.LetterHeight
                && Rectangle.Inflate(region.Bounds, (int)Math.Ceiling(evidence[other]!.LetterHeight!.Value),
                    (int)Math.Ceiling(evidence[other]!.LetterHeight!.Value)).IntersectsWith(regions[other].Bounds)))
            { roles[i] = LetteringRole.Credit; cues[i] = "bilingual-credit-near-title"; }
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
    {
        var evidence = Get(pixels, width, height, region.Bounds, region.SourceEvidenceBounds ?? region.Bounds, region.Ownership, token,
            region.TitleSubstitution?.Source == "glyph-components" ? region.Text : null);
        // With no ownership mask, wider evidence bounds let other lettering vote on this region's paint. Glyph cores of
        // the opposite polarity inside the region's own box prove that it did; then the own box decides.
        if (region.Ownership is not null || region.TitleSubstitution is not null || evidence.Foreground is not { } context
            || region.SourceEvidenceBounds is not { } wide || wide == region.Bounds) return evidence;
        var own = Get(pixels, width, height, region.Bounds, region.Bounds, null, token);
        return own.Foreground is { } inside && Light(inside) != Light(context) ? own : evidence;
        static bool Light(Color color) => color.R + color.G + color.B >= 384;
    }

    private SourceStyleEvidence Get(byte[] pixels, int width, int height, Rectangle identity, Rectangle source,
        OwnershipMask? ownership, CancellationToken token, string? recoveredText = null)
    {
        token.ThrowIfCancellationRequested();
        var currentKey = (identity, source, ownership, recoveredText);
        if (current.TryGetValue(currentKey, out var cached)) { ownership?.TakeLabels(); return cached; }
        var image = new Rectangle(0, 0, width, height);
        if (source.Width <= 0 || source.Height <= 0 || !image.Contains(source)) return SourceStyleEvidence.Unknown;
        int margin = recoveredText is not null ? 2 : Math.Max(6, (int)Math.Ceiling(source.Height * .15));
        var crop = Rectangle.Intersect(image, Rectangle.Inflate(source, margin, margin));
        var proofCrop = crop;
        int stride = ownership?.Scale ?? 1;
        if (ownership is { Scale: > 1 })
        {
            int left = crop.Left - (crop.Left - ownership.Bounds.Left % stride + stride) % stride;
            int top = crop.Top - (crop.Top - ownership.Bounds.Top % stride + stride) % stride;
            if (left < 0) left += stride;
            if (top < 0) top += stride;
            crop = Rectangle.FromLTRB(left, top, crop.Right, crop.Bottom);
        }
        while ((long)((crop.Width + stride - 1) / stride) * ((crop.Height + stride - 1) / stride) > MaxRegionPixels)
            stride += ownership?.Scale ?? 1;
        int sampledWidth = (crop.Width + stride - 1) / stride, sampledHeight = (crop.Height + stride - 1) / stride;
        int area = sampledWidth * sampledHeight;
        if (pixels.LongLength < (long)width * height * 4) return SourceStyleEvidence.Unknown;
        var copy = new byte[area * 4];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int y = proofCrop.Top; y < crop.Top; y++)
            hash.AppendData(pixels, (y * width + proofCrop.Left) * 4, proofCrop.Width * 4);
        if (crop.Left > proofCrop.Left)
            for (int y = Math.Max(proofCrop.Top, crop.Top); y < proofCrop.Bottom; y++)
                hash.AppendData(pixels, (y * width + proofCrop.Left) * 4, (crop.Left - proofCrop.Left) * 4);
        for (int y = 0; y < crop.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int sourceRow = ((crop.Top + y) * width + crop.Left) * 4;
            hash.AppendData(pixels, sourceRow, crop.Width * 4);
            if (y % stride != 0) continue;
            int targetRow = y / stride * sampledWidth * 4;
            if (stride == 1)
            {
                Array.Copy(pixels, sourceRow, copy, targetRow, crop.Width * 4);
                continue;
            }
            for (int x = 0; x < sampledWidth; x++)
            {
                int from = sourceRow + x * stride * 4, to = targetRow + x * 4;
                copy[to] = pixels[from]; copy[to + 1] = pixels[from + 1];
                copy[to + 2] = pixels[from + 2]; copy[to + 3] = pixels[from + 3];
            }
        }
        // Complete source/context bytes prove scroll reuse; coordinates and readiness are absent.
        string pixelsKey = crop.Width + ":" + crop.Height + ":" + Convert.ToHexString(hash.GetHashAndReset())
            + (recoveredText is null ? "" : ":reading:" + recoveredText);
        string key = pixelsKey + (ownership is null ? "" : $":{ownership.Hash}:{ownership.Kind}:{ownership.Bounds.X - crop.X}:{ownership.Bounds.Y - crop.Y}:{ownership.Bounds.Width}:{ownership.Bounds.Height}:{ownership.Scale}:{ownership.Vertical}:{ownership.RotationDeg}");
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
                    ownership.Vertical, ownership.RotationDeg, token, ownership.Kind);
                evidence = measured with {
                    Foreground = flat.Foreground ?? measured.Foreground,
                    Outline = ownership.Kind == "ink" ? null : flat.Outline ?? measured.Outline,
                    LetterHeight = measured.LetterHeight ?? flat.LetterHeight * stride,
                    NormalizedStroke = flat.NormalizedStroke,
                    ForegroundGradient = flat.ForegroundGradient ?? measured.ForegroundGradient,
                    OutlineRatio = ownership.Kind == "ink" ? null : flat.OutlineRatio ?? measured.OutlineRatio,
                    GlyphOwnership = ownership.Kind == "glyph"
                };
                if (recoveredText is not null && ownership.Kind == "glyph")
                    evidence = SourceStyleMeasurements.RecoveredPaint(copy, sampledWidth, sampledHeight, sampled,
                        stride, recoveredText, ownership.Vertical == true, measured, token) with { GlyphOwnership = true };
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
            if (ownership is null || key != pixelsKey) current[currentKey] = value;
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
        var brightnessCounts = new int[766];
        foreach (bool light in new[] { false, true })
        {
            var seen = new bool[length]; var queue = new int[length];
            var glyphs = new List<(int Height, int Area)>();
            bool Ink(int i) => light ? Math.Min(pixels[i * 4], Math.Min(pixels[i * 4 + 1], pixels[i * 4 + 2])) >= 224
                : Math.Max(pixels[i * 4], Math.Max(pixels[i * 4 + 1], pixels[i * 4 + 2])) < 128;
            for (int i = 0; i < length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                seen[i] = !Ink(i);
            }
            for (int seed = 0; seed < length; seed++)
            {
                if ((seed & 4095) == 0) token.ThrowIfCancellationRequested();
                if (seen[seed]) continue;
                int head = 0, tail = 0, left = width, right = 0, top = height, bottom = 0;
                void Visit(int i) { if (!seen[i]) { seen[i] = true; queue[tail++] = i; } }
                Visit(seed);
                while (head < tail)
                {
                    int i = queue[head++], x = i % width, y = i / width;
                    left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                    if (y > 0)
                    {
                        if (x > 0) Visit(i - width - 1); Visit(i - width);
                        if (x + 1 < width) Visit(i - width + 1);
                    }
                    if (x > 0) Visit(i - 1); if (x + 1 < width) Visit(i + 1);
                    if (y + 1 < height)
                    {
                        if (x > 0) Visit(i + width - 1); Visit(i + width);
                        if (x + 1 < width) Visit(i + width + 1);
                    }
                }
                int w = right - left + 1, h = bottom - top + 1;
                if (left == 0 || top == 0 || right == width - 1 || bottom == height - 1 || tail < 16 || Math.Min(w, h) < 6
                    || w > h * 2 || h > w * 2.5 || Math.Max(w, h) >= Math.Max(width, height) * .8 || tail < w * h * .12) continue;
                glyphs.Add((h, tail));
                long r = 0, g = 0, b = 0;
                int coreCount = Math.Max(1, tail / 3);
                Array.Clear(brightnessCounts);
                for (int n = 0; n < tail; n++)
                {
                    if ((n & 4095) == 0) token.ThrowIfCancellationRequested();
                    int at = queue[n] * 4;
                    brightnessCounts[pixels[at] + pixels[at + 1] + pixels[at + 2]]++;
                }
                int cutoff = light ? 765 : 0, remaining = coreCount;
                while (remaining > brightnessCounts[cutoff])
                {
                    remaining -= brightnessCounts[cutoff];
                    cutoff += light ? -1 : 1;
                }
                for (int n = 0; n < tail; n++)
                {
                    if ((n & 4095) == 0) token.ThrowIfCancellationRequested();
                    int at = queue[n] * 4, brightness = pixels[at] + pixels[at + 1] + pixels[at + 2];
                    if (light ? brightness < cutoff : brightness > cutoff) continue;
                    if (brightness == cutoff)
                    {
                        if (remaining == 0) continue;
                        remaining--;
                    }
                    b += pixels[at]; g += pixels[at + 1]; r += pixels[at + 2];
                }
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
            int at = i * 4;
            material[i] = Math.Max(Math.Abs(pixels[at + 2] - paper.R),
                Math.Max(Math.Abs(pixels[at + 1] - paper.G), Math.Abs(pixels[at] - paper.B))) >= 48;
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
