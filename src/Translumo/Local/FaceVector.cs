using System;

namespace Translumo.Local;

// Nullable channels retain Unknown; all known channels share the same 0..1 normalization.
internal sealed record FaceVector(double? Weight, double? Contrast, double? Rounded, double? Pointed,
    double? Square, double? Brush, double? Slant, double? Width, double? Irregularity)
{
    internal static double NormalizeContrast(double value) => Math.Clamp(1 - 1 / Math.Max(1, value), 0, 1);
    internal static double NormalizeIrregularity(double value) => Math.Clamp(value, 0, 1);
    internal bool HasTerminalEvidence => Rounded is not null || Pointed is not null || Square is not null || Brush is not null;
    internal static FaceVector FromEvidence(SourceStyleEvidence evidence) => evidence.FaceVector ?? new(
        evidence.Weight is { } weight ? Math.Clamp(weight, 0, 1) : null,
        evidence.Contrast is { } contrast ? NormalizeContrast(contrast) : null,
        // Rendering categories do not measure independent cap geometry or interior brush pressure.
        null, null, null, null,
        evidence.SlantDeg is { } slant ? Math.Clamp(Math.Abs(slant) / 20, 0, 1) : null, null,
        evidence.Irregularity is { } irregularity ? NormalizeIrregularity(irregularity) : null);
}
