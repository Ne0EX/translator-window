using System;
namespace Translumo.Local;

internal sealed record LocalWindowSettings(string Source, string Target, string Python, string Model, bool Overwrite,
    int Padding, bool Comics = true, string CaptionRole = "Dialogue", string CaptionTypeface = "Leelawadee UI",
    string CaptionWeight = "Normal", string CaptionForeground = "#FF000000", string CaptionEffect = "Outline", int CaptionStyleVersion = 0)
{
    internal CaptionStyleOptions CaptionChoices()
    {
        var role = Enum.TryParse<CaptionRole>(CaptionRole, true, out var parsedRole) ? parsedRole : global::Translumo.Local.CaptionRole.Dialogue;
        bool legacyAuto = CaptionStyleVersion == 0 && role == global::Translumo.Local.CaptionRole.Auto;
        return new(role,
            CaptionTypeface == "Auto" ? null : CaptionTypeface,
            Enum.TryParse<global::Translumo.Local.CaptionWeight>(CaptionWeight, true, out var weight)
                && !(legacyAuto && weight == global::Translumo.Local.CaptionWeight.Normal) ? weight : null,
            CaptionForeground == "Auto" || legacyAuto && CaptionStyles.TryParseColor(CaptionForeground, out var ink)
                && ink == System.Windows.Media.Colors.Black ? null : CaptionForeground,
            Enum.TryParse<global::Translumo.Local.CaptionEffect>(CaptionEffect, true, out var effect)
                && !(legacyAuto && effect == global::Translumo.Local.CaptionEffect.Outline) ? effect : null);
    }
}
