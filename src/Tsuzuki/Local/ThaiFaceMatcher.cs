using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Tsuzuki.Local;

internal sealed record FaceMatch(string Family, int Weight, string? FileSha256, double? Distance,
    string? RunnerUp, double? RunnerUpDistance, string? AbstainReason, string Fit,
    LetteringRole Role, string? RoleCue, string? BestCandidate, double? BestCandidateDistance, double? Margin,
    double? StrokeEm = null, bool WeightGap = false);

internal static class ThaiFaceMatcher
{
    private static readonly string[] DecorationOrder = { "Kanit", "Mitr", "Chakra Petch", "Trirong", "Fahkwang", "Sriracha" };

    internal static bool MeasuredEmphasis(SourceStyleEvidence? source) => source is { WeightSource: "patch-body", StrokeEm: { } stroke }
        && source.Role is null or LetteringRole.Body or LetteringRole.Aside
        && ThaiFonts.ClassifyWeight(stroke) is WeightClass.Bold or WeightClass.Black;

    internal static CaptionStyleProfile Match(CaptionStyleProfile selected, SourceStyleEvidence? source, string? target, double scale = 1, Rect? fallbackBounds = null)
    {
        if (!selected.AutoStyling) return selected;
        var role = source?.Role ?? LetteringRole.Body;
        bool emphasis = MeasuredEmphasis(source);
        int? lineWeight = role is LetteringRole.Display or LetteringRole.Heading or LetteringRole.Title or LetteringRole.Credit or LetteringRole.Banner
            && source?.StrokeEm is null && source?.LineRidgeRatios is { } ratios
            ? LineRidgeWeight(ratios) : null;
        (ThaiFace? Face, double Distance) best = default;
        (ThaiFace? Face, double Distance) runner = default;
        if (selected.TypefaceExplicit)
        {
            var explicitFace = NearestWeight(selected.Typeface, false);
            return Apply(selected.Typeface, explicitFace?.Weight ?? selected.Weight.ToOpenTypeWeight(),
                explicitFace?.Sha256, null, "explicit-family", "explicit");
        }
        if (role is LetteringRole.Body or LetteringRole.Aside && !emphasis)
            return Apply("Leelawadee UI", selected.Weight.ToOpenTypeWeight(), null, null,
                source?.Role is null ? "unknown-role" : "role-gate", "body");
        var fitSource = source is { Footprint: null } && fallbackBounds is { IsEmpty: false } bounds
            ? source with { Footprint = bounds } : source;
        var candidates = new List<(ThaiFace Face, double Distance)>();
        foreach (string family in DecorationOrder)
        {
            ThaiFace? face = NearestWeight(family, true);
            if (face is not null) candidates.Add((face, Distance(source, face.Vector)));
        }
        candidates.Sort(Compare);
        best = candidates.Count > 0 ? candidates[0] : default;
        runner = candidates.Count > 1 ? candidates[1] : default;
        string? reason = KnownDimensions(source) < 2 ? "insufficient-dimensions"
            : candidates.Count == 0 ? "size-role-gate"
            : best.Distance >= .45 ? "distance-floor"
            : candidates.Count > 1 && runner.Distance - best.Distance < .08 ? "margin-floor" : null;
        if (reason == "insufficient-dimensions" && KnownDimensions(source) == 1
            && FaceVector.FromEvidence(source!).Contrast is { } contrast)
        {
            var kanit = candidates.FirstOrDefault(item => item.Face.Family == "Kanit").Face;
            var trirong = candidates.FirstOrDefault(item => item.Face.Family == "Trirong").Face;
            if (kanit?.Vector.Contrast is { } gothic && trirong?.Vector.Contrast is { } mincho
                && Math.Abs(contrast - gothic) - Math.Abs(contrast - mincho) >= .15
                && Fits(trirong, target, fitSource!, selected.WeightExplicit ? selected.Weight : null,
                    selected.Paint, !selected.ForegroundExplicit && !selected.EffectExplicit, scale))
                return Apply(trirong.Family, trirong.Weight, trirong.Sha256, Distance(source, trirong.Vector), null, "contrast-only");
        }
        if (reason is null)
        {
            for (int i = 0; i < Math.Min(2, candidates.Count); i++)
            {
                var candidate = candidates[i];
                if (candidate.Distance < .45 && Fits(candidate.Face, target, fitSource!, selected.WeightExplicit ? selected.Weight : null,
                    selected.Paint, !selected.ForegroundExplicit && !selected.EffectExplicit, scale))
                {
                    return Apply(candidate.Face.Family, candidate.Face.Weight, candidate.Face.Sha256, candidate.Distance,
                        null, i == 0 ? "first-fit" : "second-fit");
                }
            }
            reason = "top-two-unfit";
        }
        bool displayDefault = emphasis || role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit;
        bool small = source?.LetterHeight * scale is < 18;
        string fallback = displayDefault || small ? "Kanit" : "Leelawadee UI";
        var defaultFace = NearestWeight(fallback, false);
        if (fallback == "Kanit" && defaultFace is not null
            && !Fits(defaultFace, target, fitSource!, selected.WeightExplicit ? selected.Weight : null,
                selected.Paint, !selected.ForegroundExplicit && !selected.EffectExplicit, scale))
        {
            if (fitSource?.Footprint is not { Width: > 0, Height: > 0 } || string.IsNullOrWhiteSpace(target)
                || target.Length > 8192 || !double.IsFinite(scale) || scale <= 0)
                return Apply("Leelawadee UI", selected.Weight.ToOpenTypeWeight(), null, null, reason, "role-default-unfit");
            double high = defaultFace.MinimumPixelSize / scale;
            for (int i = 0; i < 24 && double.IsFinite(high) && high > 0; i++)
            {
                double size = high / 2;
                if (Fits(defaultFace, target, fitSource!, selected.WeightExplicit ? selected.Weight : null,
                    selected.Paint, !selected.ForegroundExplicit && !selected.EffectExplicit, scale, size))
                    return Apply(fallback, defaultFace.Weight, defaultFace.Sha256, null, reason, "role-default-limited");
                high = size;
            }
            return Apply("Leelawadee UI", selected.Weight.ToOpenTypeWeight(), null, null, reason, "role-default-unfit");
        }
        return Apply(fallback, defaultFace?.Weight ?? selected.Weight.ToOpenTypeWeight(), defaultFace?.Sha256,
            null, reason, "role-default");

        ThaiFace? NearestWeight(string family, bool gate)
        {
            ThaiFace? face = null;
            double weightError = double.PositiveInfinity;
            foreach (var offered in ThaiFonts.Faces)
            {
                if (!selected.WeightExplicit && source?.WeightClass is WeightClass.Bold or WeightClass.Black
                    && offered.Weight < 700) continue;
                if (!offered.Family.Equals(family, StringComparison.OrdinalIgnoreCase) || gate && (!offered.AllowedRoles.Contains(emphasis ? LetteringRole.Display : role)
                    || (source?.LetterHeight ?? (emphasis && fallbackBounds is { } area ? Math.Min(area.Width, area.Height) : 0)) * scale < offered.MinimumPixelSize
                    || source?.StrokeEm is null && (source?.LetterHeight ?? 0) * scale < 18)) continue;
                double error = selected.WeightExplicit ? Math.Abs(offered.Weight - selected.Weight.ToOpenTypeWeight())
                    : lineWeight is { } calibrated ? Math.Abs(offered.Weight - calibrated)
                    : source?.StrokeEm is double stroke && stroke > 0 && ThaiFonts.CrossScriptFactor is double factor && factor > 0
                        && offered.StrokeEm is double measured && measured > 0
                        ? Math.Abs(Math.Log(measured / (stroke * factor)))
                        : source?.LineRidgeRatios is null && source?.UnknownReasons?.Contains("weight:resolution") != true
                            && (gate || selected.TypefaceExplicit)
                            && source?.Weight is { } weight && offered.Vector.Weight is { } prior
                            ? Math.Abs(prior - (source.WeightIsRelative ? weight * ThaiFonts.BodyWeight : weight))
                            : Math.Abs(offered.Weight - selected.Weight.ToOpenTypeWeight());
                if (error < weightError || error == weightError && StringComparer.Ordinal.Compare(offered.Id, face?.Id) < 0)
                { face = offered; weightError = error; }
            }
            return face;
        }

        CaptionStyleProfile Apply(string family, int weight, string? sha, double? distance, string? abstain, string fit)
        {
            int chosenWeight = selected.WeightExplicit ? selected.Weight.ToOpenTypeWeight() : weight;
            ThaiFace? chosenFace = null;
            if (ThaiFonts.IsBundled(family))
            {
                chosenFace = ThaiFonts.Faces.FirstOrDefault(face => face.Family.Equals(family, StringComparison.OrdinalIgnoreCase) && face.Weight == chosenWeight);
                sha = chosenFace?.Sha256;
            }
            bool gap = !selected.WeightExplicit && WeightGap(source, chosenFace);
            return selected with { Typeface = family, Weight = FontWeight.FromOpenTypeWeight(chosenWeight),
                Match = new FaceMatch(family, chosenWeight, sha, distance, runner.Face?.Family,
                    runner.Face is null ? null : runner.Distance, abstain, fit, role, source?.RoleCue,
                    best.Face?.Family, best.Face is null ? null : best.Distance,
                    runner.Face is null ? null : runner.Distance - best.Distance, chosenFace?.StrokeEm, gap) };
        }
    }

    internal static int? LineRidgeWeight(double?[] ratios)
    {
        if (ratios.Any(value => value is { } known && (!double.IsFinite(known) || known <= 0))) return null;
        // Each qualified line already has at least three components and 30 ridge samples.
        var values = ratios.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        if (values.Length == 0) return null;
        double mean = values.Average();
        if ((values.Max() - values.Min()) / mean > .20) return null;
        // Rendered Japanese ink height / em converts the production stroke / ink-height input.
        // Centers/support use only >2px strokes from the 16..96 DIP, 96/144/192 DPI grid.
        const double inkHeightPerEm = 0.917724609375;
        const double margin = 0.0036657225347251424; // Half the smallest gap between observed class supports.
        var classes = new[] { (Weight: 300, Center: 0.034722222222222224, Low: 0.034722222222222224, High: 0.034722222222222224),
            (Weight: 400, Center: 0.0546875, Low: 0.04861111111111111, High: 0.055168554930549715),
            (Weight: 700, Center: 0.09126483072035382, Low: 0.0625, High: 0.09722222222222222) };
        int? selected = null;
        foreach (double ratio in values)
        {
            double em = ratio * inkHeightPerEm;
            var nearest = classes.OrderBy(item => Math.Abs(item.Center - em)).ToArray();
            var best = nearest[0];
            if (em < best.Low - margin || em > best.High + margin
                || Math.Abs(nearest[1].Center - em) - Math.Abs(best.Center - em) < margin
                || selected is not null && selected != best.Weight) return null;
            selected = best.Weight;
        }
        return selected;
    }

    internal static bool WeightGap(SourceStyleEvidence? source, ThaiFace? face)
        => source?.StrokeEm is double stroke && stroke > 0 && ThaiFonts.CrossScriptFactor is double factor && factor > 0
            && face?.StrokeEm is double measured && measured > 0 && Math.Abs(measured / (stroke * factor) - 1) > .3;

    internal static int Compare((ThaiFace Face, double Distance) a, (ThaiFace Face, double Distance) b)
    {
        int distance = a.Distance.CompareTo(b.Distance);
        if (distance != 0) return distance;
        int decoration = Array.IndexOf(DecorationOrder, a.Face.Family).CompareTo(Array.IndexOf(DecorationOrder, b.Face.Family));
        return decoration != 0 ? decoration : StringComparer.Ordinal.Compare(a.Face.Id, b.Face.Id);
    }

    internal static ThaiFace? ReadabilityStep(CaptionStyleProfile profile, double deviceSize)
    {
        if (profile.WeightExplicit || !double.IsFinite(deviceSize) || deviceSize <= 0) return null;
        var face = ThaiFonts.Faces.FirstOrDefault(f => f.Family == profile.Typeface && f.Weight == profile.Weight.ToOpenTypeWeight());
        if (face?.StrokeEm is not { } stroke || stroke * deviceSize >= 1) return null;
        return ThaiFonts.Faces.Where(f => f.Family == profile.Typeface && f.Weight > face.Weight)
            .OrderBy(f => f.Weight).FirstOrDefault();
    }

    internal static int KnownDimensions(SourceStyleEvidence? source)
    {
        var vector = FaceVector.FromEvidence(source ?? SourceStyleEvidence.Unknown);
        return (vector.Contrast is not null ? 1 : 0) + (vector.HasTerminalEvidence ? 1 : 0)
            + (vector.Irregularity is not null ? 1 : 0) + (vector.Slant is not null ? 1 : 0);
    }

    internal static double Distance(SourceStyleEvidence? source, FaceVector face)
    {
        double total = 0;
        var vector = FaceVector.FromEvidence(source ?? SourceStyleEvidence.Unknown);
        void Add(double a, double? b, double weight) { total += b is { } known ? (a - known) * (a - known) * weight : weight; }
        if (vector.Contrast is { } contrast) Add(contrast, face.Contrast, 2);
        if (vector.Rounded is { } rounded) Add(rounded, face.Rounded, 1.5);
        if (vector.Pointed is { } pointed) Add(pointed, face.Pointed, 1.5);
        if (vector.Square is { } square) Add(square, face.Square, 1.5);
        if (vector.Brush is { } brush) Add(brush, face.Brush, 1.5);
        if (vector.Irregularity is { } irregularity) Add(irregularity, face.Irregularity, 1.5);
        if (vector.Slant is { } slant) Add(slant, face.Slant, 1);
        return KnownDimensions(source) == 0 ? 1 : Math.Sqrt(total);
    }

    internal static bool Fits(ThaiFace face, string? target, SourceStyleEvidence source, FontWeight? explicitWeight = null,
        CaptionPaint? paint = null, bool reserveReadability = false, double scale = 1, double? pixelSize = null)
    {
        if (source is null || !double.IsFinite(scale) || scale <= 0 || string.IsNullOrWhiteSpace(target) || target.Length > 8192 || source.Footprint is not { } footprint
            || footprint.IsEmpty || !ThaiTypefaces.Covers(face.Family, explicitWeight ?? FontWeight.FromOpenTypeWeight(face.Weight), target)) return false;
        double floor = pixelSize ?? face.MinimumPixelSize / scale;
        if (!double.IsFinite(floor) || floor <= 0) return false;
        var text = new FormattedText(target, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
            new Typeface(ThaiFonts.Family(face.Family), FontStyles.Normal,
                explicitWeight ?? FontWeight.FromOpenTypeWeight(face.Weight), FontStretches.Normal), floor, Brushes.Black, 1);
        Thickness padding = paint?.Padding(floor, reserveReadability) ?? default;
        double availableWidth = footprint.Width - padding.Left - padding.Right;
        if (availableWidth <= 0) return false;
        // Captions wrap inside their fixed footprint; an unwrapped translation is not a face rejection.
        text.MaxTextWidth = availableWidth;
        Rect ink = text.BuildGeometry(new Point()).Bounds;
        // Actual shaped mark bounds, including overhang, must fit at the readable floor.
        return !ink.IsEmpty && Math.Max(text.WidthIncludingTrailingWhitespace, ink.Right) - Math.Min(0, ink.Left) + padding.Left + padding.Right <= footprint.Width
            && Math.Max(text.Height, ink.Bottom) - Math.Min(0, ink.Top) + padding.Top + padding.Bottom <= footprint.Height;
    }
}

internal sealed record ThaiFace(string Id, string Family, int Weight, string Sha256, FaceVector Vector,
    LetteringRole[] AllowedRoles, double MinimumPixelSize, double MarkHeightPerEm, double? StrokeEm = null);

// Capture-pixel measurements; the renderer applies the desktop scale once.
internal sealed record DisplayFit(string Text, double FontSize, double Compression, double Rotation, double Skew,
    string Steps, Rect Footprint, Rect Ink, double LetterHeight, double Width, double Height,
    double PadLeft, double PadTop, double PadRight, double PadBottom, double BodySize, bool Fits)
{
    [System.Text.Json.Serialization.JsonInclude] internal Rect PaintedExtent { get; init; }
    [System.Text.Json.Serialization.JsonInclude] internal bool BodyFallback { get; init; }
    [System.Text.Json.Serialization.JsonInclude] internal double PixelsPerDip { get; init; } = 1;
    [System.Text.Json.Serialization.JsonInclude] internal double? LineHeight { get; init; }
    [System.Text.Json.Serialization.JsonInclude] internal double? MinRowInkGap { get; init; }
}

internal static class DisplayFootprint
{
    internal static DisplayFit[]? FitColumns(SourceStyleEvidence[] sources, CaptionStyleProfile style,
        string[][] words, Rect[] boxes, double bodySize, double scale, double pixelsPerDip,
        System.Threading.CancellationToken token)
    {
        if (sources.Length is < 2 or > 16 || words.Length != sources.Length || boxes.Length != sources.Length
            || !(scale > 0) || !(pixelsPerDip > 0) || !(bodySize > 0)
            || sources.Any(source => source.Vertical != true || source.LetterHeight is not > 0)
            || boxes.Any(box => box.IsEmpty || box.Width <= 0 || box.Height <= 0)) return null;
        var members = words.Select(member => member.Where(word => !string.IsNullOrWhiteSpace(word)).ToArray()).ToArray();
        if (members.Any(member => member.Length is < 1 or > 24)) return null;
        var face = ThaiFonts.Faces.FirstOrDefault(face => face.Family == style.Typeface && face.Weight == style.Weight.ToOpenTypeWeight());
        double minimum = Math.Max(bodySize, (face?.MinimumPixelSize ?? 0) / scale);
        double maximum = Math.Min(160 / scale, sources.Min(source => source.LetterHeight!.Value) * (face?.MarkHeightPerEm ?? 1));
        if (maximum < minimum) return null;
        var typeface = new Typeface(ThaiFonts.Family(style.Typeface), FontStyles.Normal, style.Weight, FontStretches.Normal);
        DisplayFit[] Measure(double size)
        {
            FormattedText Format(string value) => new(value, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                typeface, size / pixelsPerDip, Brushes.Black, pixelsPerDip);
            var shapes = new Dictionary<string, (double Advance, Rect Ink)>(StringComparer.Ordinal);
            (double Advance, Rect Ink) Shape(string value)
            {
                if (shapes.TryGetValue(value, out var found)) return found;
                var text = Format(value);
                var raw = text.BuildGeometry(new Point()).Bounds;
                if (!raw.IsEmpty) raw = new Rect(raw.X * pixelsPerDip, raw.Y * pixelsPerDip,
                    raw.Width * pixelsPerDip, raw.Height * pixelsPerDip);
                return shapes[value] = (text.WidthIncludingTrailingWhitespace * pixelsPerDip + 1, raw);
            }
            double clearance = Math.Max(2, size * .1);
            var result = new DisplayFit[sources.Length];
            for (int i = 0; i < result.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                Thickness pad = style.Paint?.Padding(size)
                    ?? new Thickness(style.Effect == CaptionEffect.None ? 0 : Math.Ceiling(size * .09));
                bool RowFits(string value)
                {
                    var shaped = Shape(value);
                    return !shaped.Ink.IsEmpty && Math.Max(shaped.Advance, shaped.Ink.Right)
                        + pad.Left - Math.Min(0, shaped.Ink.Left) + pad.Right <= boxes[i].Width;
                }
                var rows = new List<string>();
                string row = "";
                foreach (string word in members[i])
                {
                    string candidate = row + word;
                    if (row.Length > 0 && !RowFits(candidate.Trim()))
                    {
                        rows.Add(row.Trim()); row = word.TrimStart();
                    }
                    else row = candidate;
                }
                rows.Add(row.Trim());
                var rowShapes = rows.Select(Shape).ToArray();
                if (rowShapes.Any(shape => shape.Ink.IsEmpty)) return Array.Empty<DisplayFit>();
                // Measured ascent/descent includes the marks actually drawn, without unused font line-box space.
                double lineHeight = Math.Ceiling(rowShapes.Max(shape => shape.Ink.Bottom) - rowShapes.Min(shape => shape.Ink.Top)
                    + pad.Top + pad.Bottom + clearance);
                double? minGap = rows.Count < 2 ? null : rowShapes.Zip(rowShapes.Skip(1), (above, below) =>
                    lineHeight + below.Ink.Top - above.Ink.Bottom - pad.Top - pad.Bottom).Min();
                string value = string.Join("\n", rows);
                var text = Format(value);
                text.LineHeight = lineHeight / pixelsPerDip;
                double advance = text.WidthIncludingTrailingWhitespace + 1 / pixelsPerDip;
                text.MaxTextWidth = Math.Max(1, advance); text.TextAlignment = TextAlignment.Center;
                Rect Raw() { var box = text.BuildGeometry(new Point()).Bounds;
                    return box.IsEmpty ? box : new Rect(box.X * pixelsPerDip, box.Y * pixelsPerDip, box.Width * pixelsPerDip, box.Height * pixelsPerDip); }
                var raw = Raw();
                if (raw.IsEmpty) return Array.Empty<DisplayFit>();
                double left = pad.Left - Math.Min(0, raw.Left), top = pad.Top - Math.Min(0, raw.Top);
                var ink = raw; ink.Offset(left, top);
                double width = Math.Max(advance * pixelsPerDip, raw.Right) + left + pad.Right;
                double height = Math.Max(text.Height * pixelsPerDip, raw.Bottom) + top + pad.Bottom;
                double paintedWidth = raw.Width + 2 * Math.Max(pad.Left, pad.Right);
                double paintedHeight = raw.Height + 2 * Math.Max(pad.Top, pad.Bottom);
                result[i] = new(value, size, 1, 0, 0, "source-columns;packed-rows;shared-size", boxes[i], ink,
                    raw.Height - (rows.Count - 1) * text.LineHeight * pixelsPerDip, width, height, left, top,
                    pad.Right + Math.Max(0, raw.Right - advance * pixelsPerDip),
                    pad.Bottom + Math.Max(0, raw.Bottom - text.Height * pixelsPerDip), bodySize,
                    width <= boxes[i].Width && paintedHeight <= boxes[i].Height + .001
                        && (minGap is null || minGap >= clearance - .001))
                {
                    PaintedExtent = new Rect(-paintedWidth / 2, -paintedHeight / 2, paintedWidth, paintedHeight),
                    PixelsPerDip = pixelsPerDip, LineHeight = text.LineHeight * pixelsPerDip, MinRowInkGap = minGap
                };
            }
            return result;
        }
        bool Fits(DisplayFit[] value) => value.Length == sources.Length && value.All(fit => fit.Fits);
        var best = Measure(minimum);
        if (!Fits(best)) return null;
        double low = minimum, high = maximum;
        for (int step = 0; step < 20; step++)
        {
            double middle = (low + high) / 2;
            var candidate = Measure(middle);
            if (Fits(candidate)) { low = middle; best = candidate; } else high = middle;
        }
        return best;
    }

    internal static Rect[] ColumnBoxes(Rect[] columns, Rect[] otherRegions, Rect image)
    {
        return columns.Select((column, index) => {
            // Borrow at most one source-column width on each side before shrinking below the readable floor.
            double margin = Math.Max(0, Math.Min(column.Width, Math.Min(column.Left - image.Left, image.Right - column.Right)));
            foreach (var (other, shared) in columns.Where((_, i) => i != index).Select(box => (box, true))
                         .Concat(otherRegions.Select(box => (box, false))))
            {
                if (other.Bottom <= column.Top || other.Top >= column.Bottom) continue;
                double gap = Math.Max(other.Left - column.Right, column.Left - other.Right);
                margin = Math.Min(margin, Math.Max(0, gap / (shared ? 2 : 1)));
            }
            return new Rect(column.Left - margin, column.Top, column.Width + 2 * margin, column.Height);
        }).ToArray();
    }

    // Prepared off dispatcher. A failed display fit keeps its source anchor and exact
    // page body size; ordinary placement must still reject unsafe painted extents.
    internal static DisplayFit FitBodyFallback(DisplayFit failed, CaptionStyleProfile style, string value,
        string[] words, System.Threading.CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (failed.Fits || !double.IsFinite(failed.BodySize) || failed.BodySize <= 0
            || failed.Footprint.IsEmpty || failed.Footprint.Width <= 0 || failed.Footprint.Height <= 0
            || string.IsNullOrWhiteSpace(value) || string.Concat(words) != value)
            throw new ArgumentException("A body fallback needs a failed fit and a lossless legal word partition.");
        double size = failed.BodySize;
        double pixelsPerDip = failed.PixelsPerDip;
        var centeredSource = new Rect(-failed.Footprint.Width / 2, -failed.Footprint.Height / 2,
            failed.Footprint.Width, failed.Footprint.Height);
        int lanes = words.Length >= 6 ? 6 : 2;
        if (words.Length < 4 || words.Length > 16) return Search(-1).Fit;
        var results = new (DisplayFit Fit, bool Contained, double Overlap, int Order)[lanes];
        try
        {
            System.Threading.Tasks.Parallel.For(0, lanes, new System.Threading.Tasks.ParallelOptions {
                MaxDegreeOfParallelism = lanes, CancellationToken = token }, lane => results[lane] = Search(lane));
        }
        catch (AggregateException error) when (error.InnerExceptions.Count == 1)
        { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw(); }
        var winner = results[0];
        foreach (var candidate in results.Skip(1))
            if (candidate.Contained && !winner.Contained
                || candidate.Contained == winner.Contained && (candidate.Overlap > winner.Overlap
                    || candidate.Overlap == winner.Overlap && candidate.Order < winner.Order)) winner = candidate;
        return winner.Fit;

        (DisplayFit Fit, bool Contained, double Overlap, int Order) Search(int lane)
        {
        var typeface = new Typeface(ThaiFonts.Family(style.Typeface), FontStyles.Normal, style.Weight, FontStretches.Normal);
        var skew = new SkewTransform(failed.Skew, 0);
        DisplayFit? best = null;
        bool bestContained = false;
        double bestOverlap = -1;
        int order = 0, bestOrder = 0;
        var rowHeights = new Dictionary<string, double?>(StringComparer.Ordinal);
        Consider(value, 0);
        for (int first = 1; first < words.Length; first++)
        {
            string leading = string.Join("", words, 0, first);
            string trailing = string.Join("", words, first, words.Length - first);
            if (!string.IsNullOrWhiteSpace(leading) && !string.IsNullOrWhiteSpace(trailing))
                ConsiderLane(leading + "\n" + trailing);
            for (int second = first + 1; second < words.Length; second++)
            {
                token.ThrowIfCancellationRequested();
                string middle = string.Join("", words, first, second - first);
                trailing = string.Join("", words, second, words.Length - second);
                if (!string.IsNullOrWhiteSpace(leading) && !string.IsNullOrWhiteSpace(middle)
                    && !string.IsNullOrWhiteSpace(trailing)) ConsiderLane(leading + "\n" + middle + "\n" + trailing);
            }
        }
        return (best ?? failed, bestContained, bestOverlap, bestOrder);

        void ConsiderLane(string text)
        {
            int current = ++order;
            if (lane < 0 || current % lanes == lane) Consider(text, current);
        }

        double? RowHeight(string line)
        {
            if (rowHeights.TryGetValue(line, out double? height)) return height;
            Rect row = new FormattedText(line, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                typeface, size / pixelsPerDip, Brushes.Black, pixelsPerDip).BuildGeometry(new Point()).Bounds;
            return rowHeights[line] = row.IsEmpty ? null : row.Height * pixelsPerDip;
        }

        void Consider(string text, int currentOrder)
        {
            token.ThrowIfCancellationRequested();
            var formatted = new FormattedText(text, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                typeface, size / pixelsPerDip, Brushes.Black, pixelsPerDip) { LineHeight = size / pixelsPerDip * 1.05 };
            double advance = formatted.WidthIncludingTrailingWhitespace * pixelsPerDip;
            formatted.MaxTextWidth = Math.Max(1, (advance + 1) / pixelsPerDip);
            formatted.TextAlignment = TextAlignment.Center;
            if (best is not null && bestOverlap > 0)
            {
                // WPF's extent includes empty edge lines; qualify both edges before using it.
                double inkWidth = Math.Max(0, formatted.Width - formatted.OverhangLeading - formatted.OverhangTrailing - 4) * pixelsPerDip;
                double inkHeight = Math.Max(0, formatted.Extent - 4) * pixelsPerDip;
                double minimumArea = inkWidth * inkHeight;
                double sourceArea = centeredSource.Width * centeredSource.Height;
                if (minimumArea > sourceArea && sourceArea / minimumArea + 1e-12 < bestOverlap)
                {
                    var lines = text.Split('\n');
                    if (RowHeight(lines[0]) is not null && RowHeight(lines[^1]) is not null)
                        return;
                }
            }
            Geometry paragraph = formatted.BuildGeometry(new Point());
            paragraph.Transform = new ScaleTransform(pixelsPerDip, pixelsPerDip);
            Rect raw = paragraph.Bounds;
            if (raw.IsEmpty) return;
            Thickness pad = style.Paint?.Padding(size)
                ?? new Thickness(style.Effect == CaptionEffect.None ? 0 : Math.Ceiling(size * .09));
            double left = pad.Left - Math.Min(0, raw.Left), top = pad.Top - Math.Min(0, raw.Top);
            var ink = raw; ink.Offset(left, top);
            double width = Math.Max(advance, raw.Right) + left + pad.Right;
            double height = Math.Max(formatted.Height * pixelsPerDip, raw.Bottom) + top + pad.Bottom;
            var extent = skew.TransformBounds(new Rect(-raw.Width / 2 - pad.Left, -raw.Height / 2 - pad.Top,
                raw.Width + pad.Left + pad.Right, raw.Height + pad.Top + pad.Bottom));
            bool contained = centeredSource.Contains(extent);
            if (bestContained && !contained) return;
            if (best is not null && bestContained == contained && bestOverlap > 0)
            {
                var minimum = skew.TransformBounds(new Rect(-raw.Width / 2, -raw.Height / 2, raw.Width, raw.Height));
                double minimumArea = minimum.Width * minimum.Height;
                double sourceArea = centeredSource.Width * centeredSource.Height;
                // Stroked bounds contain the ink, so their IoU cannot exceed source area / ink area.
                if (minimumArea > sourceArea && sourceArea / minimumArea + 1e-12 < bestOverlap)
                    return;
            }
            double radius = style.Paint is { } paint ? ((paint.Inner?.Width ?? 0) + (paint.Outer?.Width ?? 0)) * size
                : style.Effect == CaptionEffect.Outline ? Math.Max(.6, size * .035) : 0;
            Rect hard = radius == 0 ? raw : paragraph.GetRenderBounds(new Pen(Brushes.Black, radius * 2) {
                LineJoin = style.Paint?.Terminals is Terminal.Pointed or Terminal.Square ? PenLineJoin.Miter : PenLineJoin.Round,
                MiterLimit = 2.5 });
            hard.Offset(-raw.X - raw.Width / 2, -raw.Y - raw.Height / 2);
            hard = skew.TransformBounds(hard);
            Rect intersection = Rect.Intersect(centeredSource, hard);
            double intersectionArea = intersection.IsEmpty ? 0 : intersection.Width * intersection.Height;
            double overlap = intersectionArea / (centeredSource.Width * centeredSource.Height
                + hard.Width * hard.Height - intersectionArea);
            if (best is not null && (bestContained && !contained || bestContained == contained && overlap <= bestOverlap)) return;
            var heights = new List<double>();
            foreach (string line in text.Split('\n'))
            {
                if (RowHeight(line) is { } rowHeight) heights.Add(rowHeight);
            }
            heights.Sort();
            string steps = failed.Steps.Contains("display-unfit", StringComparison.Ordinal)
                ? failed.Steps : failed.Steps + ";display-unfit";
            if (!steps.Contains("fit-limited:body-floor", StringComparison.Ordinal)) steps += ";fit-limited:body-floor";
            best = new(text, size, 1, failed.Rotation, failed.Skew, steps, failed.Footprint, ink,
                heights.Count == 0 ? 0 : heights[heights.Count / 2], width, height, left, top,
                pad.Right + Math.Max(0, raw.Right - advance), pad.Bottom + Math.Max(0, raw.Bottom - formatted.Height * pixelsPerDip),
                size, false) { BodyFallback = true, PaintedExtent = extent, PixelsPerDip = failed.PixelsPerDip };
            bestContained = contained; bestOverlap = overlap; bestOrder = currentOrder;
        }
        }
    }

    internal static DisplayFit? Fit(SourceStyleEvidence? source, CaptionStyleProfile style, string value,
        Rect bounds, double bodySize, double scale, string[] words, System.Threading.CancellationToken token,
        double pixelsPerDip = 1, bool preserveSourceSpan = false, IReadOnlyList<double>? boundaryCosts = null)
    {
        if (!style.AutoStyling || source?.Role is not (LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit)
            || source.LetterHeight is not > 0
            || string.IsNullOrWhiteSpace(value)) return null;
        Rect footprint = source.Footprint is { IsEmpty: false } measured ? measured : bounds;
        double letter = source.LetterHeight.Value;
        var face = ThaiFonts.Faces.FirstOrDefault(face => face.Family == style.Typeface && face.Weight == style.Weight.ToOpenTypeWeight());
        double start = Math.Min(source.Role is LetteringRole.Title or LetteringRole.Banner ? 160 / scale : 72 / scale,
            letter * (face?.MarkHeightPerEm ?? 1));
        double preferredFloor = Math.Max(bodySize, .75 * letter), floor = Math.Max(bodySize, .6 * letter);
        double rotation = source.RotationDeg is >= -30 and <= 30 ? source.RotationDeg.Value : 0;
        double skew = source.SlantDeg is { } slant && Math.Abs(slant) is >= 6 and <= 20 ? slant : 0;
        var typeface = new Typeface(ThaiFonts.Family(style.Typeface), FontStyles.Normal, style.Weight, FontStretches.Normal);
        if (typeface.Style != FontStyles.Normal) skew = 0;
        string steps = source.Footprint is null ? "footprint-estimate" : "";
        if (source.RotationDeg is < -30 or > 30) steps = Join(steps, "rotation-out-of-range");
        var shapes = new Dictionary<string, (Rect Ink, double Width, double Height)>(StringComparer.Ordinal);
        var rowHeights = new Dictionary<string, double?>(StringComparer.Ordinal);

        (Rect Ink, double Width, double Height) Shape(string text)
        {
            if (shapes.TryGetValue(text, out var found)) return found;
            token.ThrowIfCancellationRequested();
            var formatted = new FormattedText(text, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                typeface, 100, Brushes.Black, 1) { LineHeight = 105 };
            double width = formatted.WidthIncludingTrailingWhitespace;
            formatted.MaxTextWidth = Math.Max(1, width + .001);
            formatted.TextAlignment = TextAlignment.Center;
            Rect ink = formatted.BuildGeometry(new Point()).Bounds;
            return shapes[text] = (ink, width, formatted.Height);
        }

        double LetterHeight(string text)
        {
            var heights = new List<double>();
            foreach (string line in text.Split('\n'))
            {
                if (!rowHeights.TryGetValue(line, out double? height))
                {
                    var row = new FormattedText(line, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                        typeface, 100, Brushes.Black, 1).BuildGeometry(new Point()).Bounds;
                    rowHeights[line] = height = row.IsEmpty ? null : row.Height;
                }
                if (height is { } rowHeight) heights.Add(rowHeight);
            }
            heights.Sort();
            return heights.Count == 0 ? 0 : heights[heights.Count / 2];
        }

        DisplayFit Candidate(string text, double size, double compression, string taken, bool measureLetter = false)
        {
            var shape = Shape(text);
            if (shape.Ink.IsEmpty) return new(text, size, compression, rotation, skew, taken, footprint,
                Rect.Empty, 0, 0, 0, 0, 0, 0, 0, bodySize, false);
            double ratio = size / 100;
            var ink = new Rect(shape.Ink.X * ratio, shape.Ink.Y * ratio, shape.Ink.Width * ratio, shape.Ink.Height * ratio);
            // Display captions keep their source effects; their contrast correction changes colours only.
            Thickness pad = style.Paint?.Padding(size)
                ?? new Thickness(style.Effect == CaptionEffect.None ? 0 : Math.Ceiling(size * .09));
            double left = pad.Left - Math.Min(0, ink.Left), top = pad.Top - Math.Min(0, ink.Top);
            ink.Offset(left, top);
            double width = Math.Max(shape.Width * ratio, shape.Ink.Right * ratio) + left + pad.Right;
            double height = Math.Max(shape.Height * ratio, shape.Ink.Bottom * ratio) + top + pad.Bottom;
            double paintedWidth = (shape.Ink.Width * ratio + 2 * Math.Max(pad.Left, pad.Right)) * compression
                + Math.Abs(Math.Tan(skew * Math.PI / 180)) * (shape.Ink.Height * ratio + 2 * Math.Max(pad.Top, pad.Bottom));
            double paintedHeight = shape.Ink.Height * ratio + 2 * Math.Max(pad.Top, pad.Bottom);
            var rotatedExtent = new RotateTransform(rotation).TransformBounds(new Rect(-paintedWidth / 2, -paintedHeight / 2, paintedWidth, paintedHeight));
            bool fits = size >= bodySize && rotatedExtent.Width <= footprint.Width && rotatedExtent.Height <= footprint.Height;
            double heightOfLetter = fits || measureLetter ? LetterHeight(text) * ratio : 0;
            if (fits && heightOfLetter < .75 * letter && !taken.Contains("fit-limited", StringComparison.Ordinal))
                taken = Join(taken, "fit-limited");
            return new(text, size, compression, rotation, skew, taken, footprint, ink, heightOfLetter,
                width, height, left, top, pad.Right + Math.Max(0, shape.Ink.Right - shape.Width) * ratio,
                pad.Bottom + Math.Max(0, shape.Ink.Bottom - shape.Height) * ratio, bodySize, fits) {
                    PaintedExtent = new Rect(-paintedWidth / 2, -paintedHeight / 2, paintedWidth, paintedHeight) };
        }

        DisplayFit? Sized(string text, double maximum, double minimum, double compression, string taken)
        {
            if (maximum < minimum || !Candidate(text, minimum, compression, taken).Fits) return null;
            double low = minimum, high = maximum;
            // Geometry scales linearly; only the rounded effect padding needs this bounded numeric search.
            for (int iteration = 0; iteration < 32; iteration++)
            {
                double middle = (low + high) / 2;
                if (Candidate(text, middle, compression, taken).Fits) low = middle; else high = middle;
            }
            return Candidate(text, low, compression, Join(taken, low < start - .01 ? "shrink" : ""));
        }

        DisplayFit Widen(DisplayFit fit)
        {
            // Rounded paint padding can leave width available after the largest size is found.
            double low = fit.Compression, high = 1;
            if (Candidate(fit.Text, fit.FontSize, high, fit.Steps) is { Fits: true } whole) return whole;
            for (int iteration = 0; iteration < 32; iteration++)
            {
                double middle = (low + high) / 2;
                if (Candidate(fit.Text, fit.FontSize, middle, fit.Steps).Fits) low = middle; else high = middle;
            }
            return Candidate(fit.Text, fit.FontSize, low, fit.Steps);
        }

        DisplayFit Complete(DisplayFit nominal)
        {
            if (!double.IsFinite(pixelsPerDip) || pixelsPerDip <= 0) throw new ArgumentOutOfRangeException(nameof(pixelsPerDip));
            var actuals = new Dictionary<double, DisplayFit>();
            DisplayFit Actual(double size, bool measureRows = false)
            {
                token.ThrowIfCancellationRequested();
                double em = size / pixelsPerDip;
                if (actuals.TryGetValue(size, out var cached))
                    return measureRows ? MeasureRows(cached, em) : cached;
                var text = new FormattedText(nominal.Text, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                    typeface, em, Brushes.Black, pixelsPerDip) { LineHeight = em * 1.05 };
                double advance = text.WidthIncludingTrailingWhitespace + 1 / pixelsPerDip;
                text.MaxTextWidth = Math.Max(1, advance);
                text.TextAlignment = TextAlignment.Center;
                Rect raw = text.BuildGeometry(new Point()).Bounds;
                if (raw.IsEmpty) return nominal with { Fits = false, PixelsPerDip = pixelsPerDip };
                raw = new Rect(raw.X * pixelsPerDip, raw.Y * pixelsPerDip, raw.Width * pixelsPerDip, raw.Height * pixelsPerDip);
                double textWidth = advance * pixelsPerDip, textHeight = text.Height * pixelsPerDip;
                Thickness pad = style.Paint?.Padding(size)
                    ?? new Thickness(style.Effect == CaptionEffect.None ? 0 : Math.Ceiling(size * .09));
                double left = pad.Left - Math.Min(0, raw.Left), top = pad.Top - Math.Min(0, raw.Top);
                var ink = raw; ink.Offset(left, top);
                double width = Math.Max(textWidth, raw.Right) + left + pad.Right;
                double height = Math.Max(textHeight, raw.Bottom) + top + pad.Bottom;
                double paintHeight = raw.Height + 2 * Math.Max(pad.Top, pad.Bottom);
                double paintWidth = (raw.Width + 2 * Math.Max(pad.Left, pad.Right)) * nominal.Compression
                    + Math.Abs(Math.Tan(skew * Math.PI / 180)) * paintHeight;
                var result = nominal with { FontSize = size, Ink = ink, Width = width, Height = height,
                    PadLeft = left, PadTop = top, PadRight = pad.Right + Math.Max(0, raw.Right - textWidth),
                    PadBottom = pad.Bottom + Math.Max(0, raw.Bottom - textHeight),
                    Fits = size >= bodySize && new RotateTransform(rotation).TransformBounds(
                        new Rect(-paintWidth / 2, -paintHeight / 2, paintWidth, paintHeight)) is var rotated
                        && rotated.Width <= footprint.Width && rotated.Height <= footprint.Height,
                    PaintedExtent = new Rect(-paintWidth / 2, -paintHeight / 2, paintWidth, paintHeight),
                    PixelsPerDip = pixelsPerDip };
                actuals[size] = result;
                return measureRows ? MeasureRows(result, em) : result;
            }
            DisplayFit MeasureRows(DisplayFit measured, double em)
            {
                var heights = new List<double>();
                foreach (string row in nominal.Text.Split('\n'))
                {
                    Rect line = new FormattedText(row, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                        typeface, em, Brushes.Black, pixelsPerDip).BuildGeometry(new Point()).Bounds;
                    if (!line.IsEmpty) heights.Add(line.Height * pixelsPerDip);
                }
                heights.Sort();
                return measured with { LetterHeight = heights.Count == 0 ? 0 : heights[heights.Count / 2] };
            }
            double maximum = nominal.Steps.Contains("fit-limited", StringComparison.Ordinal) ? start : nominal.FontSize;
            var minimum = Actual(bodySize);
            if (!minimum.Fits) return Actual(bodySize, true) with { Steps = Join(minimum.Steps, "display-unfit") };
            var upper = Actual(maximum);
            if (upper.Fits) return Actual(maximum, true);
            var near = Actual(nominal.FontSize);
            double low = bodySize, high = maximum, span = 1;
            var best = minimum;
            if (near.Fits)
            {
                low = nominal.FontSize; best = near;
                while (low + span < maximum)
                {
                    var trial = Actual(low + span);
                    if (!trial.Fits) { high = low + span; break; }
                    low += span; best = trial; span *= 2;
                }
            }
            else
            {
                high = nominal.FontSize;
                while (high - span > bodySize)
                {
                    var trial = Actual(high - span);
                    if (trial.Fits) { low = high - span; best = trial; break; }
                    high -= span; span *= 2;
                }
            }
            bool ApproxFits(double size)
            {
                token.ThrowIfCancellationRequested();
                double em = size / pixelsPerDip;
                var text = new FormattedText(nominal.Text, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                    typeface, em, Brushes.Black, pixelsPerDip) { LineHeight = em * 1.05 };
                text.MaxTextWidth = Math.Max(1, text.WidthIncludingTrailingWhitespace + 1 / pixelsPerDip);
                text.TextAlignment = TextAlignment.Center;
                double inkWidth = Math.Max(0, text.Width - text.OverhangLeading - text.OverhangTrailing - 2) * pixelsPerDip;
                double inkHeight = Math.Max(0, text.Extent - 2) * pixelsPerDip;
                Thickness pad = style.Paint?.Padding(size)
                    ?? new Thickness(style.Effect == CaptionEffect.None ? 0 : Math.Ceiling(size * .09));
                double paintHeight = inkHeight + 2 * Math.Max(pad.Top, pad.Bottom);
                double paintWidth = (inkWidth + 2 * Math.Max(pad.Left, pad.Right)) * nominal.Compression
                    + Math.Abs(Math.Tan(skew * Math.PI / 180)) * paintHeight;
                return size >= bodySize && paintWidth <= footprint.Width && paintHeight <= footprint.Height;
            }
            double originalLow = low, originalHigh = high;
            for (int iteration = 0; iteration < 18; iteration++)
            {
                double middle = (low + high) / 2;
                if (ApproxFits(middle)) low = middle; else high = middle;
            }
            var lowerProof = Actual(low);
            if (lowerProof.Fits && !Actual(high).Fits) best = lowerProof;
            else { low = originalLow; high = originalHigh; }
            int remaining = low == originalLow && high == originalHigh ? 24 : 6;
            for (int iteration = 0; iteration < remaining; iteration++)
            {
                double middle = (low + high) / 2;
                var measured = Actual(middle);
                if (measured.Fits) { low = middle; best = measured; } else high = middle;
            }
            return Actual(best.FontSize, true);
        }

        string Join(string first, string next) => first.Length == 0 ? next : next.Length == 0 ? first : first + ";" + next;
        bool vertical = source.Vertical == true || source.Vertical is null
            && footprint.Height > footprint.Width * 2.5 && bounds.Height > bounds.Width * 1.5;
        if (preserveSourceSpan && !vertical)
        {
            var row = Sized(value, start, bodySize, 1, "source-row")
                ?? Sized(value, start, bodySize, .85, "source-row;compress");
            if (row is not null) return Complete(row);
            return Candidate(value, bodySize, 1, "source-row;unfit") with { Fits = false, PixelsPerDip = pixelsPerDip };
        }
        bool singleLine = !vertical || words.Length < 2;
        if (singleLine && Sized(value, start, preferredFloor, 1, steps) is { } plain) return Complete(plain);
        if (singleLine && preferredFloor <= start && Candidate(value, preferredFloor, .85, steps).Fits)
        {
            double low = .85, high = 1;
            for (int iteration = 0; iteration < 32; iteration++)
            {
                double middle = (low + high) / 2;
                if (Candidate(value, preferredFloor, middle, steps).Fits) low = middle; else high = middle;
            }
            return Complete(Candidate(value, preferredFloor, low, Join(steps, "shrink;compress")));
        }
        DisplayFit? Wrapped(double minimum, string taken)
        {
            DisplayFit? best2 = null, best3 = null;
            int class2 = int.MaxValue, class3 = int.MaxValue;
            double cost2 = double.MaxValue, cost3 = double.MaxValue;
            for (int split = 1; split < words.Length; split++)
            {
                token.ThrowIfCancellationRequested();
                string first = string.Concat(words.Take(split)).TrimEnd();
                string last = string.Concat(words.Skip(split)).TrimStart();
                double cost = boundaryCosts?[split - 1] ?? 0;
                Consider(first + "\n" + last, "wrap2", cost, cost, ref best2, ref class2, ref cost2);
            }
            // A landscape footprint three source letters tall held three rows of the source; it may hold three Thai rows.
            if (!vertical && footprint.Height <= footprint.Width && footprint.Height < 3 * letter) return best2;
            // Nonvertical wrap3 is returned only over a best2 of no lower class, so without best2 it is never used.
            if (!vertical && best2 is null) return null;
            for (int split = 1; split < words.Length; split++)
            {
                string first = string.Concat(words.Take(split)).TrimEnd();
                double cost = boundaryCosts?[split - 1] ?? 0;
                for (int third = split + 1; third < words.Length; third++)
                {
                    double other = boundaryCosts?[third - 1] ?? 0;
                    // Nonvertical Better ranks class first, so a higher class can neither replace best3 nor be
                    // returned over best2; skipping it leaves the selected fit unchanged.
                    if (!vertical && Material(Math.Max(cost, other)) > Math.Min(class2, class3)) continue;
                    Consider(first + "\n" + string.Concat(words.Skip(split).Take(third - split)).Trim()
                        + "\n" + string.Concat(words.Skip(third)).TrimStart(), "wrap3", Math.Max(cost, other),
                        cost + other, ref best3, ref class3, ref cost3);
                }
            }
            // Nonvertical wrap3 improves a successful legacy wrap; it must not replace an abstention.
            if (!vertical)
                return best3 is not null && best2 is not null && best3.FontSize > best2.FontSize && class3 <= class2
                    ? Fourth(best3, class3) : best2;
            return best3 is not null && (best2 is null || Better(best3, class3, cost3, best2, class2, cost2)) ? best3 : best2;

            // Three rows that fill the width of a title and leave a row of its height free: four rows, split so that the longest is shortest.
            DisplayFit Fourth(DisplayFit three, int material)
            {
                if (three.FontSize >= start - .01 || three.PaintedExtent.Height + 1.05 * three.FontSize > footprint.Height) return three;
                string Row(int from, int to) => string.Concat(words[from..to]).Trim();
                double Boundary(int at) => boundaryCosts?[at - 1] ?? 0;
                (string Text, double Width, double Cost)? found = null;
                for (int one = 1; one < words.Length - 2; one++)
                    for (int two = one + 1; two < words.Length - 1; two++)
                        for (int last = two + 1; last < words.Length; last++)
                        {
                            double cost = Math.Max(Boundary(one), Math.Max(Boundary(two), Boundary(last)));
                            if (Material(cost) > material) continue;
                            var rows = new[] { Row(0, one), Row(one, two), Row(two, last), Row(last, words.Length) };
                            double width = rows.Max(row => Shape(row).Ink.Width);
                            if (found is null || width < found.Value.Width) found = (string.Join("\n", rows), width, cost);
                        }
                DisplayFit? four = null; int fourClass = 0; double fourCost = 0;
                if (found is { } split) Consider(split.Text, "wrap4", split.Cost, split.Cost, ref four, ref fourClass, ref fourCost);
                return four is not null && four.FontSize > three.FontSize ? four : three;
            }

            void Consider(string text, string wrap, double maximumCost, double cost,
                ref DisplayFit? best, ref int bestClass, ref double bestCost)
            {
                token.ThrowIfCancellationRequested();
                if (Sized(text, start, minimum, .85, Join(taken, "compress;" + wrap)) is not { } nominal) return;
                var fit = Complete(Widen(nominal));
                if (!fit.Fits) return;
                int material = Material(maximumCost);
                if (best is null || Better(fit, material, cost, best, bestClass, bestCost))
                { best = fit; bestClass = material; bestCost = cost; }
            }
            static int Material(double maximumCost) => maximumCost >= .5 ? 2 : maximumCost >= .2 ? 1 : 0;
            bool Better(DisplayFit fit, int material, double cost, DisplayFit best, int bestClass, double bestCost) =>
                vertical ? fit.LetterHeight > best.LetterHeight
                    || fit.LetterHeight == best.LetterHeight && (fit.FontSize > best.FontSize
                        || fit.FontSize == best.FontSize && (material < bestClass || material == bestClass && cost < bestCost))
                : material < bestClass || material == bestClass && (fit.LetterHeight > best.LetterHeight
                    || fit.LetterHeight == best.LetterHeight && (fit.FontSize > best.FontSize
                        || fit.FontSize == best.FontSize && cost < bestCost));
        }
        if (Wrapped(preferredFloor, steps) is { } wrapped) return wrapped;
        if (singleLine && Sized(value, Math.Min(start, preferredFloor), floor, .85, Join(steps, "compress;floor")) is { } shrunk)
            return Complete(shrunk);
        if (Wrapped(floor, Join(steps, "floor")) is { } floorWrap) return floorWrap;
        // Physical fit limits may lower the source-size target, but never the page body floor.
        var limitedNominal = singleLine ? Sized(value, start, bodySize, .85, Join(steps, "compress;fit-limited")) : null;
        var limitedLine = limitedNominal is null ? null : Complete(limitedNominal);
        var limitedWrap = Wrapped(bodySize, Join(steps, "fit-limited"));
        var limited = limitedWrap is not null && (limitedLine is null || limitedWrap.LetterHeight > limitedLine.LetterHeight)
            ? limitedWrap : limitedLine;
        if (limited is not null) return limited;
        return Candidate(value, bodySize, 1, Join(steps, "display-unfit"), measureLetter: true) with { Fits = false, PixelsPerDip = pixelsPerDip };
    }
}
