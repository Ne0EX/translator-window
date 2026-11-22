using System;
using System.Windows;
using System.Windows.Media;

namespace Translumo.Local;

// Fixed slots keep caption equality independent of the arrays held by source evidence.
internal sealed record CaptionPaint(Color Start, Color? Middle, Color? End, double Angle,
    Stroke? Inner, Stroke? Outer, Halo? Glow, Halo? Shadow, Terminal? Terminals, bool FollowForeground = false)
{
    internal static bool Agree(CaptionPaint? a, CaptionPaint? b)
    {
        if (a is null || b is null) return a == b;
        bool ColorAgrees(Color? x, Color? y) => x is { } first && y is { } second
            ? SourceStyleMeasurements.DeltaE(first, second) < 6 : x == y;
        bool StrokeAgrees(Stroke? x, Stroke? y) => x is not null && y is not null
            ? ColorAgrees(x.Color, y.Color) && Math.Abs(x.Width - y.Width) <= Math.Max(x.Width, y.Width) * .2 : x == y;
        return ColorAgrees(a.Start, b.Start) && ColorAgrees(a.Middle, b.Middle) && ColorAgrees(a.End, b.End)
            && Math.Abs(a.Angle - b.Angle) < 10 && StrokeAgrees(a.Inner, b.Inner) && StrokeAgrees(a.Outer, b.Outer);
    }

    internal static CaptionPaint? FromSource(CaptionStyleProfile style, SourceStyleEvidence evidence)
    {
        if (!style.AutoStyling) return null;
        // The legacy band path owns its stroke/glow until lettering layers are independently measured.
        if (evidence.RoleCue == "display-band" && !evidence.GlyphOwnership && !evidence.PatchEvidence) return null;
        if (evidence.Role is not (LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit))
            return null;
        var fill = !style.ForegroundExplicit ? evidence.Fill : null;
        Color start = fill is { Stops.Length: > 0 } ? fill.Stops[0] : style.Gradient?.Top ?? style.Foreground;
        Color? middle = fill is { Stops.Length: 3 } ? fill.Stops[1] : null;
        Color? end = fill is { Stops.Length: > 1 } ? fill.Stops[^1] : style.Gradient?.Bottom;
        double angle = fill?.AngleDeg ?? 90;
        Stroke? inner = style.Effect == CaptionEffect.Outline
            ? new Stroke(style.EffectColor, style.EffectRatio > 0 ? style.EffectRatio : .07) : null;
        Stroke? outer = null;
        Halo? glow = null, shadow = null;
        if (!style.EffectExplicit)
        {
            if (evidence.Outlines is { } strokes)
            {
                inner = strokes.Length > 0 ? strokes[0] : null;
                outer = strokes.Length > 1 ? strokes[1] : null;
            }
            if (evidence.Effects is { } effects && evidence.LetterHeight is > 0)
                foreach (var effect in effects)
                {
                    double height = evidence.LetterHeight.Value;
                    var scaled = effect with { Radius = effect.Radius / height, Dx = effect.Dx / height, Dy = effect.Dy / height };
                    if (effect.Dx == 0 && effect.Dy == 0) glow = scaled; else shadow = scaled;
                }
        }
        if (style.EffectExplicit && style.Effect == CaptionEffect.Shadow)
            shadow = new Halo(style.EffectColor, .06, 1, .02, .02);
        return new CaptionPaint(start, middle, end, angle, inner, outer, glow, shadow, evidence.Terminals,
            fill is null && style.Gradient is null);
    }

    internal Thickness Padding(double size, bool reserveReadability = false)
    {
        double hard = ((Inner?.Width ?? 0) + (Outer?.Width ?? 0)) * size;
        // Miter joins can extend farther than the nominal outward radius.
        if (Terminals is Terminal.Pointed or Terminal.Square) hard *= 2.5;
        double left = hard, top = hard, right = hard, bottom = hard;
        Extend(Glow, hard); Extend(Shadow, 0);
        if (reserveReadability)
        {
            double corrected = hard + 4;
            left = Math.Max(left, corrected); top = Math.Max(top, corrected);
            right = Math.Max(right, corrected); bottom = Math.Max(bottom, corrected);
        }
        return new Thickness(Math.Ceiling(left), Math.Ceiling(top), Math.Ceiling(right), Math.Ceiling(bottom));
        void Extend(Halo? halo, double stroke)
        {
            if (halo is null || halo.Opacity <= 0) return;
            double radius = stroke + halo.Radius * size, dx = halo.Dx * size, dy = halo.Dy * size;
            left = Math.Max(left, radius - dx); right = Math.Max(right, radius + dx);
            top = Math.Max(top, radius - dy); bottom = Math.Max(bottom, radius + dy);
        }
    }

    internal Brush Brush(Rect bounds)
    {
        if (End is not { } end) { var solid = new SolidColorBrush(Start); solid.Freeze(); return solid; }
        double radians = Angle * Math.PI / 180, x = Math.Cos(radians), y = Math.Sin(radians);
        double span = Math.Abs(bounds.Width * x) + Math.Abs(bounds.Height * y);
        var centre = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        var gradient = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(centre.X - x * span / 2, centre.Y - y * span / 2),
            EndPoint = new Point(centre.X + x * span / 2, centre.Y + y * span / 2),
            ColorInterpolationMode = ColorInterpolationMode.SRgbLinearInterpolation };
        gradient.GradientStops.Add(new GradientStop(Start, 0));
        if (Middle is { } middle) gradient.GradientStops.Add(new GradientStop(middle, .5));
        gradient.GradientStops.Add(new GradientStop(end, 1));
        gradient.Freeze(); return gradient;
    }
}
