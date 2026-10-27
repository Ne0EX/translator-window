using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Translumo.Local;

internal sealed record FaceMatch(string Family, int Weight, string? FileSha256, double? Distance,
    string? RunnerUp, double? RunnerUpDistance, string? AbstainReason, string Fit,
    LetteringRole Role, string? RoleCue, string? BestCandidate, double? BestCandidateDistance, double? Margin);

internal static class ThaiFaceMatcher
{
    private static readonly string[] DecorationOrder = { "Kanit", "Mitr", "Chakra Petch", "Trirong", "Fahkwang", "Sriracha" };

    internal static CaptionStyleProfile Match(CaptionStyleProfile selected, SourceStyleEvidence? source, string? target)
    {
        if (!selected.AutoStyling) return selected;
        var role = source?.Role ?? LetteringRole.Body;
        (ThaiFace? Face, double Distance) best = default;
        (ThaiFace? Face, double Distance) runner = default;
        if (selected.TypefaceExplicit)
        {
            var explicitFace = NearestWeight(selected.Typeface, false);
            return Apply(selected.Typeface, explicitFace?.Weight ?? selected.Weight.ToOpenTypeWeight(),
                explicitFace?.Sha256, null, "explicit-family", "explicit");
        }
        if (role is LetteringRole.Body or LetteringRole.Aside)
            return Apply("Leelawadee UI", selected.Weight.ToOpenTypeWeight(), null, null,
                source?.Role is null ? "unknown-role" : "role-gate", "body");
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
        if (reason is null)
        {
            for (int i = 0; i < Math.Min(2, candidates.Count); i++)
            {
                var candidate = candidates[i];
                if (candidate.Distance < .45 && Fits(candidate.Face, target, source!, selected.WeightExplicit ? selected.Weight : null,
                    selected.Paint, !selected.ForegroundExplicit && !selected.EffectExplicit))
                {
                    return Apply(candidate.Face.Family, candidate.Face.Weight, candidate.Face.Sha256, candidate.Distance,
                        null, i == 0 ? "first-fit" : "second-fit");
                }
            }
            reason = "top-two-unfit";
        }
        bool displayDefault = role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit;
        bool small = source?.LetterHeight is < 18;
        string fallback = displayDefault || small ? "Kanit" : "Leelawadee UI";
        var defaultFace = ThaiFonts.Faces.FirstOrDefault(face => face.Family == fallback && face.Weight == 700);
        return Apply(fallback, fallback == "Kanit" ? 700 : selected.Weight.ToOpenTypeWeight(), defaultFace?.Sha256,
            null, reason, "role-default");

        ThaiFace? NearestWeight(string family, bool gate)
        {
            ThaiFace? face = null;
            double weightError = double.PositiveInfinity;
            foreach (var offered in ThaiFonts.Faces)
            {
                if (!offered.Family.Equals(family, StringComparison.OrdinalIgnoreCase) || gate && (!offered.AllowedRoles.Contains(role)
                    || (source?.LetterHeight ?? 0) < offered.MinimumPixelSize)) continue;
                double error = selected.WeightExplicit ? Math.Abs(offered.Weight - selected.Weight.ToOpenTypeWeight())
                    : source?.Weight is { } weight && offered.Vector.Weight is { } measured
                        ? Math.Abs(measured - (source.WeightIsRelative ? weight * ThaiFonts.BodyWeight : weight))
                        : Math.Abs(offered.Weight - (selected.TypefaceExplicit ? selected.Weight.ToOpenTypeWeight() : 700));
                if (error < weightError || error == weightError && StringComparer.Ordinal.Compare(offered.Id, face?.Id) < 0)
                { face = offered; weightError = error; }
            }
            return face;
        }

        CaptionStyleProfile Apply(string family, int weight, string? sha, double? distance, string? abstain, string fit)
        {
            int chosenWeight = selected.WeightExplicit ? selected.Weight.ToOpenTypeWeight() : weight;
            if (ThaiFonts.IsBundled(family))
                sha = ThaiFonts.Faces.FirstOrDefault(face => face.Family.Equals(family, StringComparison.OrdinalIgnoreCase) && face.Weight == chosenWeight)?.Sha256 ?? sha;
            return selected with { Typeface = family, Weight = FontWeight.FromOpenTypeWeight(chosenWeight),
                Match = new FaceMatch(family, chosenWeight, sha, distance, runner.Face?.Family,
                    runner.Face is null ? null : runner.Distance, abstain, fit, role, source?.RoleCue,
                    best.Face?.Family, best.Face is null ? null : best.Distance,
                    runner.Face is null ? null : runner.Distance - best.Distance) };
        }
    }

    internal static int Compare((ThaiFace Face, double Distance) a, (ThaiFace Face, double Distance) b)
    {
        int distance = a.Distance.CompareTo(b.Distance);
        if (distance != 0) return distance;
        int decoration = Array.IndexOf(DecorationOrder, a.Face.Family).CompareTo(Array.IndexOf(DecorationOrder, b.Face.Family));
        return decoration != 0 ? decoration : StringComparer.Ordinal.Compare(a.Face.Id, b.Face.Id);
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
        CaptionPaint? paint = null, bool reserveReadability = false)
    {
        if (string.IsNullOrWhiteSpace(target) || target.Length > 8192 || source.Footprint is not { } footprint
            || footprint.IsEmpty || !ThaiTypefaces.Covers(face.Family, explicitWeight ?? FontWeight.FromOpenTypeWeight(face.Weight), target)) return false;
        double floor = face.MinimumPixelSize;
        var text = new FormattedText(target, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
            new Typeface(ThaiFonts.Family(face.Family), FontStyles.Normal,
                explicitWeight ?? FontWeight.FromOpenTypeWeight(face.Weight), FontStretches.Normal), floor, Brushes.Black, 1);
        Rect ink = text.BuildGeometry(new Point()).Bounds;
        Thickness padding = paint?.Padding(floor, reserveReadability) ?? default;
        // Actual shaped mark bounds, including overhang, must fit at the readable floor.
        return !ink.IsEmpty && Math.Max(text.WidthIncludingTrailingWhitespace, ink.Right) - Math.Min(0, ink.Left) + padding.Left + padding.Right <= footprint.Width
            && Math.Max(text.Height, ink.Bottom) - Math.Min(0, ink.Top) + padding.Top + padding.Bottom <= footprint.Height;
    }
}

internal sealed record ThaiFace(string Id, string Family, int Weight, string Sha256, FaceVector Vector,
    LetteringRole[] AllowedRoles, double MinimumPixelSize, double MarkHeightPerEm);
