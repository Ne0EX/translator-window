using System;
using System.Linq;
using System.Windows.Media;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckMeasurementTerminalsAndEffects()
    {
        foreach (var terminal in new[] { Terminal.Square, Terminal.Rounded, Terminal.Pointed, Terminal.Brush })
        {
            var raster = TerminalMeasurementRaster(terminal);
            var measured = SourceStyleMeasurements.Measure(raster.Pixels, raster.Width, raster.Height, raster.Labels);
            Require(measured.Terminals == terminal,
                $"Eight independently drawn {terminal} endpoints must positively classify as {terminal}, observed {measured.Terminals}.");
        }
        var stack = StackedEffectMeasurementRaster();
        var evidence = SourceStyleMeasurements.Measure(stack.Pixels, stack.Width, stack.Height, stack.Labels);
        var effects = evidence.Effects;
        Require(effects is { Length: 2 } && effects.Count(effect => effect.Dx == 0 && effect.Dy == 0) == 1
            && effects.Count(effect => Math.Sqrt(effect.Dx * effect.Dx + effect.Dy * effect.Dy) >= 1.5) == 1,
            "A known orange glow plus a displaced blue shadow must preserve both effects.");
        Console.WriteLine("PASS check-measure: positive square/rounded/pointed/brush endpoints and concurrent glow/shadow.");
        CheckMeasurementRegressionsAndTiming();
    }

    private static MeasuredRaster TerminalMeasurementRaster(Terminal terminal)
    {
        const int width = 248, height = 140;
        var pixels = new byte[width * height * 4]; var labels = new byte[width * height];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            bool inside = false;
            for (int glyph = 0; glyph < 4 && !inside; glyph++)
            {
                double dx = x + .5 - (36 + glyph * 54), py = y + .5;
                if (Math.Abs(dx) >= 6 || py < 20 || py >= 120) continue;
                inside = terminal switch
                {
                    Terminal.Square => true,
                    Terminal.Rounded => py >= 26 && py <= 114 || dx * dx + Math.Pow(py - (py < 26 ? 26 : 114), 2) <= 36,
                    Terminal.Pointed => Math.Abs(dx) <= Math.Min(6, Math.Min(py - 20, 120 - py) / 4),
                    Terminal.Brush => py >= 20 + (dx + 6) * 1.5 && py <= 120 - (dx + 6) * 1.5,
                    _ => false
                };
            }
            int i = y * width + x; labels[i] = inside ? (byte)1 : (byte)0;
            SetMeasuredPixel(pixels, i, inside ? Color.FromRgb(220, 35, 45) : Color.FromRgb(185, 185, 185));
        }
        return new(pixels, labels, width, height);
    }

    private static MeasuredRaster StackedEffectMeasurementRaster()
    {
        var raster = MeasurementRaster();
        for (int y = 0; y < raster.Height; y++) for (int x = 0; x < raster.Width; x++)
        {
            int i = y * raster.Width + x;
            if (raster.Labels[i] != 0) continue;
            double glowDistance = Distance(x + .5, y + .5), shadowDistance = Distance(x + .5 - 8, y + .5 - 4);
            double glow = glowDistance <= 7 ? .7 * Math.Exp(-glowDistance / 2) : 0;
            double shadow = shadowDistance <= 6 ? .8 * Math.Exp(-shadowDistance / 2) : 0;
            if (glow == 0 && shadow == 0) continue;
            raster.Labels[i] = 4;
            SetMeasuredPixel(raster.Pixels, i, BlendMeasured(BlendMeasured(Color.FromRgb(185, 185, 185), Color.FromRgb(255, 80, 0), glow),
                Color.FromRgb(0, 65, 255), shadow));
        }
        return raster;

        static double Distance(double x, double y)
        {
            double distance = double.PositiveInfinity;
            for (int glyph = 0; glyph < 4; glyph++)
            {
                int left = 18 + glyph * 54;
                foreach (var rectangle in new[] { (Left: left, Top: 32, Right: left + 8, Bottom: 80),
                             (Left: left + 16, Top: 32, Right: left + 24, Bottom: 80), (Left: left, Top: 52, Right: left + 24, Bottom: 60) })
                {
                    double dx = Math.Max(Math.Max(rectangle.Left - x, x - rectangle.Right), 0);
                    double dy = Math.Max(Math.Max(rectangle.Top - y, y - rectangle.Bottom), 0);
                    distance = Math.Min(distance, Math.Sqrt(dx * dx + dy * dy));
                }
            }
            return distance;
        }
    }
}
