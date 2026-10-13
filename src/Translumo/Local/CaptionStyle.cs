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
    bool SourceForegroundQualified = false)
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
        string typeface = installed.FirstOrDefault(name => name.Equals(requested, StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(name => name.Equals("Leelawadee UI", StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(name => name.Equals("Segoe UI", StringComparison.OrdinalIgnoreCase))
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
        if (selected.Role != CaptionRole.Auto || evidence is null) return selected;
        var foreground = !selected.ForegroundExplicit && evidence.Foreground is { } ink ? ink : selected.Foreground;
        var effect = !selected.EffectExplicit && evidence.Outline is not null ? CaptionEffect.Outline : selected.Effect;
        return selected with { Foreground = foreground, Effect = effect,
            SourceForegroundQualified = !selected.ForegroundExplicit && evidence.Foreground is not null,
            EffectColor = !selected.EffectExplicit && evidence.Outline is { } outline ? outline : Contrast(foreground) };
    }

    internal static CaptionStyleProfile OnBackground(CaptionStyleProfile selected, Color? background)
    {
        // An explicit black/no-effect choice remains black; use an opaque readable backing at placement.
        if (!selected.ForegroundExplicit && (!selected.SourceForegroundQualified || selected.Effect == CaptionEffect.None)
            && background is { A: 255 } fill)
            return selected with { Foreground = Contrast(fill), EffectColor = Contrast(Contrast(fill)) };
        return selected;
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
