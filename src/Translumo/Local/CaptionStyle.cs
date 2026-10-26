using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Translumo.Local;

public enum CaptionRole { Auto, Dialogue, Narration, Emphasis }
public enum CaptionWeight { Normal, SemiBold, Bold }
public enum CaptionEffect { None, Outline, Shadow }

public sealed record CaptionStyleOptions(
    CaptionRole Role = CaptionRole.Dialogue,
    string? Typeface = null,
    CaptionWeight? Weight = null,
    string? Foreground = null,
    CaptionEffect? Effect = null);

public sealed record CaptionStyleProfile(
    CaptionRole Role,
    string Typeface,
    FontWeight Weight,
    Color Foreground,
    CaptionEffect Effect,
    Color EffectColor,
    CaptionStyleOptions? Choices = null,
    bool SourceForegroundQualified = false,
    (Color Top, Color Bottom)? Gradient = null,
    double EffectRatio = 0,
    bool AutoStyling = false)
{
    public bool ForegroundExplicit => Choices is null || CaptionStyles.TryParseColor(Choices.Foreground, out _);
    public bool WeightExplicit => Choices is null || Choices.Weight is not null;
    public bool EffectExplicit => Choices is null || Choices.Effect is not null;
    public bool TypefaceExplicit => Choices is null || !string.IsNullOrWhiteSpace(Choices.Typeface);
}

public static class CaptionStyles
{
    public static CaptionStyleProfile Resolve(CaptionStyleOptions options, IEnumerable<string> installedFamilies)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(installedFamilies);
        var installed = installedFamilies.Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var preset = options.Role switch
        {
            CaptionRole.Auto => new CaptionStyleProfile(options.Role, "Leelawadee UI", FontWeights.Normal,
                Colors.Black, CaptionEffect.Outline, Colors.White),
            CaptionRole.Narration => new CaptionStyleProfile(options.Role, "Leelawadee UI", FontWeights.SemiBold,
                Colors.Black, CaptionEffect.Outline, Colors.White),
            CaptionRole.Emphasis => new CaptionStyleProfile(options.Role, "Leelawadee UI", FontWeights.Bold,
                Colors.White, CaptionEffect.Shadow, Colors.Black),
            _ => new CaptionStyleProfile(CaptionRole.Dialogue, "Leelawadee UI", FontWeights.Normal,
                Colors.Black, CaptionEffect.Outline, Colors.White)
        };
        string requested = string.IsNullOrWhiteSpace(options.Typeface) ? preset.Typeface : options.Typeface.Trim();
        string typeface = ThaiFonts.IsBundled(requested) ? requested : installed.FirstOrDefault(name => name.Equals(requested, StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(name => name.Equals("Leelawadee UI", StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(name => name.Equals("Tahoma", StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(name => name.Equals("Microsoft Sans Serif", StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault() ?? preset.Typeface;
        var foreground = TryParseColor(options.Foreground, out var color) ? color : preset.Foreground;
        var effect = options.Effect ?? preset.Effect;
        return preset with
        {
            Choices = options,
            Typeface = typeface,
            Weight = options.Weight switch
            {
                CaptionWeight.Bold => FontWeights.Bold,
                CaptionWeight.SemiBold => FontWeights.SemiBold,
                CaptionWeight.Normal => FontWeights.Normal,
                _ => preset.Weight
            },
            Foreground = foreground,
            Effect = effect,
            EffectColor = Contrast(foreground)
        };
    }

    public static CaptionStyleProfile ResolveInstalled(CaptionStyleOptions options)
        => Resolve(options, Fonts.SystemFontFamilies.Select(font => font.Source));

    public static CaptionStyleProfile ForRegion(CaptionStyleProfile selected, TextRegion region, bool narration = false)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(region);
        if (selected.Role != CaptionRole.Auto) return selected;

        // Geometry, paper brightness and translated words do not establish a source role.
        return selected;
    }

    internal static CaptionStyleProfile FromSource(CaptionStyleProfile selected, SourceStyleEvidence? evidence)
    {
        if (!selected.AutoStyling || evidence is null) return selected;
        var gradient = !selected.ForegroundExplicit ? evidence.ForegroundGradient : null;
        var foreground = !selected.ForegroundExplicit && evidence.Foreground is { } ink ? ink
            : gradient is { } pair ? Color.FromRgb((byte)((pair.Top.R + pair.Bottom.R) / 2), (byte)((pair.Top.G + pair.Bottom.G) / 2),
                (byte)((pair.Top.B + pair.Bottom.B) / 2)) : selected.Foreground;
        var effect = !selected.EffectExplicit && evidence.Outline is not null ? CaptionEffect.Outline : selected.Effect;
        bool outlined = !selected.EffectExplicit && evidence.Outline is not null;
        return selected with { Foreground = foreground, Effect = effect, Gradient = gradient,
            SourceForegroundQualified = !selected.ForegroundExplicit && (evidence.Foreground is not null || gradient is not null),
            EffectRatio = outlined ? evidence.OutlineRatio ?? 0 : 0,
            EffectColor = outlined ? evidence.Outline!.Value : Contrast(foreground) };
    }

    // Hierarchy needs a measured body: fewer than three scale samples, or a sample without reliable scale, stays Body.
    // Only the measured region changes; unmeasured siblings never inherit a role. Halo thickness never counts as weight.
    internal static CaptionHierarchy[] Hierarchies(IReadOnlyList<SourceStyleEvidence?> evidence)
    {
        var result = new CaptionHierarchy[evidence.Count];
        var heights = evidence.Where(item => item?.LetterHeight is not null).Select(item => item!.LetterHeight!.Value).Order().ToArray();
        if (heights.Length < 3) return result;
        double body = heights[heights.Length / 2];
        var strokes = evidence.Where(item => item is { NormalizedStroke: not null, Outline: null }).Select(item => item!.NormalizedStroke!.Value).Order().ToArray();
        double? bodyStroke = strokes.Length >= 3 ? strokes[strokes.Length / 2] : null;
        for (int i = 0; i < result.Length; i++)
        {
            if (evidence[i]?.LetterHeight is not { } height) continue;
            double ratio = height / body;
            bool heavy = bodyStroke is { } reference && evidence[i] is { NormalizedStroke: { } stroke, Outline: null } && stroke >= reference * 1.5;
            result[i] = ratio >= 1.5 ? heavy ? CaptionHierarchy.Shout : CaptionHierarchy.Title
                : ratio <= 0.7 ? CaptionHierarchy.Aside : CaptionHierarchy.Body;
        }
        return result;
    }

    // Explicit family and weight always win. Aside keeps the readable body face (size floor is the placer's).
    internal static CaptionStyleProfile ForHierarchy(CaptionStyleProfile style, CaptionHierarchy hierarchy, SourceStyleEvidence? evidence,
        IEnumerable<string> installed, string? targetText = null)
    {
        if (!style.AutoStyling) return style;
        var category = evidence?.FontCategory ?? (hierarchy == CaptionHierarchy.Shout ? ThaiTypefaceCategory.Heavy : ThaiTypefaceCategory.Regular);
        if (category == ThaiTypefaceCategory.Regular && style.TypefaceExplicit) return style;
        var (family, weight, _) = ThaiTypefaces.Pick(category, installed, targetText);
        return style with
        {
            Typeface = style.TypefaceExplicit ? style.Typeface : family,
            Weight = style.WeightExplicit ? style.Weight : weight
        };
    }

    // Each passage keeps one readable treatment: differing per-block source treatment is emphasis this path cannot place
    // phrase-by-phrase, so the passage falls back to the shared style and reports it.
    internal static CaptionStyleProfile[] ForPassages(CaptionStyleProfile selected, IReadOnlyList<SourceStyleEvidence?> evidence,
        IReadOnlyList<string?> passages, IReadOnlyList<string?> targets, IReadOnlyCollection<string> installed, out string[] notes)
    {
        var hierarchies = Hierarchies(evidence);
        var styles = new CaptionStyleProfile[evidence.Count];
        notes = new string[evidence.Count];
        for (int i = 0; i < styles.Length; i++)
        {
            styles[i] = ForHierarchy(FromSource(selected, evidence[i]), hierarchies[i], evidence[i], installed, targets[i]);
            notes[i] = hierarchies[i] == CaptionHierarchy.Body ? "body" : "hierarchy:" + hierarchies[i].ToString().ToLowerInvariant();
        }
        foreach (var group in Enumerable.Range(0, styles.Length).Where(i => passages[i] is not null).GroupBy(i => passages[i]))
        {
            var members = group.ToArray();
            if (members.Length < 2 || members.All(i => styles[i] == styles[members[0]])) continue;
            foreach (int i in members) { styles[i] = selected; notes[i] = "body;emphasis-unreproduced"; }
        }
        return styles;
    }

    internal static CaptionStyleProfile OnBackground(CaptionStyleProfile selected, Color? background)
    {
        // An explicit black/no-effect choice remains black; use an opaque readable backing at placement.
        if (!selected.ForegroundExplicit && (!selected.SourceForegroundQualified || selected.Effect == CaptionEffect.None)
            && background is { A: 255 } fill)
            return selected with { Foreground = Contrast(fill), EffectColor = Contrast(Contrast(fill)) };
        return selected;
    }

    internal static CaptionStyleProfile OnCover(CaptionStyleProfile selected, Color background)
    {
        if (!selected.AutoStyling || !selected.SourceForegroundQualified || selected.ForegroundExplicit) return selected;
        static double Luma(Color c) => .299 * c.R + .587 * c.G + .114 * c.B;
        bool vanishes = Math.Abs(Luma(selected.Foreground) - Luma(background)) < 60
            || selected.Gradient is { } gradient && (Math.Abs(Luma(gradient.Top) - Luma(background)) < 60
                || Math.Abs(Luma(gradient.Bottom) - Luma(background)) < 60);
        if (vanishes)
        {
            var ink = Contrast(background);
            return selected with { Foreground = ink, Gradient = null,
                EffectColor = selected.EffectExplicit ? selected.EffectColor
                    : Math.Abs(Luma(ink) - Luma(selected.Foreground)) >= 90 ? selected.Foreground : Contrast(ink) };
        }
        return !selected.EffectExplicit && Math.Abs(Luma(selected.Foreground) - Luma(selected.EffectColor)) < 90
            ? selected with { EffectColor = Contrast(selected.Foreground) } : selected;
    }

    private static Color Contrast(Color foreground)
        => 0.299 * foreground.R + 0.587 * foreground.G + 0.114 * foreground.B < 145
            ? Colors.White : Colors.Black;

    internal static bool TryParseColor(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string hex = value.Trim().TrimStart('#');
        if (hex.Length is not 6 and not 8 || !uint.TryParse(hex, NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out uint packed)) return false;
        color = hex.Length == 6
            ? Color.FromRgb((byte)(packed >> 16), (byte)(packed >> 8), (byte)packed)
            : Color.FromArgb((byte)(packed >> 24), (byte)(packed >> 16), (byte)(packed >> 8), (byte)packed);
        return color.A >= 128;
    }
}
