using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static class LineWeightCalibration
{
    private const string Probe = "\u0e01\u0e02\u0e04\u0e07\u0e08\u0e14\u0e15\u0e19\u0e1a\u0e21\u0e22\u0e23\u0e25\u0e27\u0e2a";

    internal static void Run()
    {
        int measured = 0, selected = 0, light = 0, bold = 0;
        var errors = new List<string>();
        var observed = new List<(int Weight, double Ratio)>();
        foreach (var face in ThaiFonts.Faces)
        {
            var typeface = new Typeface(ThaiFonts.Family(face.Family), FontStyles.Normal,
                FontWeight.FromOpenTypeWeight(face.Weight), FontStretches.Normal);
            if (!typeface.TryGetGlyphTypeface(out var glyph) || !ThaiFonts.IsBundleGlyph(face.Family, glyph)
                || !System.IO.Path.GetFileName(glyph.FontUri.LocalPath).Equals(System.IO.Path.GetFileName(face.Id), StringComparison.OrdinalIgnoreCase)
                || glyph.Weight.ToOpenTypeWeight() != face.Weight)
                throw new InvalidOperationException($"Substituted face: {face.Id}");
            foreach (int size in new[] { 16, 24, 32, 48, 64, 96 })
                foreach (double dpi in new[] { 1d, 1.5, 2d })
                {
                    var ratio = Measure(typeface, size, dpi, out int maxPixels, out int overBudget);
                    Console.WriteLine($"{face.Family}|{face.Weight}|{size}|{dpi}|{ratio?.ToString("R", CultureInfo.InvariantCulture) ?? "unknown"}");
                    Console.WriteLine($"RASTER|{face.Family}|{face.Weight}|{size}|{dpi}|{maxPixels}|{overBudget}");
                    if (overBudget != 0) errors.Add($"Fixture exceeds production pixel budget: {face.Id} {size} DIP {dpi}x ({maxPixels} pixels)");
                    if (ratio is null) continue;
                    measured++;
                    int expected = face.Weight < 400 ? 300 : face.Weight == 400 ? 400 : 700;
                    observed.Add((expected, ratio.Value));
                    int? weight = ThaiFaceMatcher.LineRidgeWeight(new[] { ratio, ratio });
                    if (weight is null) continue;
                    if (weight != expected)
                    {
                        errors.Add($"Wrong class: {face.Id} {size} DIP {dpi}x = {ratio}, selected {weight}");
                        continue;
                    }
                    selected++;
                    if (weight == 300) light++;
                    if (weight == 700) bold++;
                }
        }
        foreach (var group in observed.GroupBy(item => item.Weight).OrderBy(group => group.Key))
            Console.WriteLine($"RANGE|{group.Key}|{group.Min(item => item.Ratio).ToString("R", CultureInfo.InvariantCulture)}|{group.Max(item => item.Ratio).ToString("R", CultureInfo.InvariantCulture)}|{group.Count()}");
        Console.WriteLine($"Calibration: {selected}/{measured} classified correctly; {light} Light, {bold} Bold; {errors.Count} errors.");
        if (light == 0 || bold == 0) errors.Add("Calibration must exercise both selected extremes.");
        if (errors.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        Console.WriteLine("PASS calibration: every selected class is correct; overlapping or quantized probes abstained.");
    }

    private static double? Measure(Typeface typeface, int size, double dpi, out int maxPixels, out int overBudget)
    {
        const int count = 3, padding = 3;
        maxPixels = 0; overBudget = 0;
        var measurements = new List<double>();
        for (int start = 0; start + count <= Probe.Length; start += count)
        {
            var text = Enumerable.Range(start, count).Select(i => new FormattedText(Probe[i].ToString(),
                CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight, typeface, size, Brushes.Black, dpi)).ToArray();
            var glyphs = text.Select(item => item.BuildGeometry(new Point())).ToArray();
            // Three complete glyphs are the production minimum; ink bounds avoid empty em-sized squares.
            int inkHeight = (int)Math.Ceiling(glyphs.Max(g => g.Bounds.Height) * dpi);
            int cell = (int)Math.Ceiling(Math.Max(text.Max(item => item.WidthIncludingTrailingWhitespace),
                glyphs.Max(g => g.Bounds.Width)) * dpi) + 2 * padding;
            int height = inkHeight + 2 * padding, width = cell * count;
            int pixelsCount = checked(width * height);
            maxPixels = Math.Max(maxPixels, pixelsCount);
            if (pixelsCount > SourceStyleCache.MaxRegionPixels) { overBudget++; continue; }
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width / dpi, height / dpi));
                for (int i = 0; i < count; i++)
                {
                    var geometry = glyphs[i]; var bounds = geometry.Bounds;
                    drawing.PushTransform(new TranslateTransform(
                        (i * cell + Math.Floor((cell - bounds.Width * dpi) / 2)) / dpi - bounds.Left,
                        Math.Floor((height - bounds.Height * dpi) / 2) / dpi - bounds.Top));
                    drawing.DrawGeometry(Brushes.Black, null, geometry);
                    drawing.Pop();
                }
            }
            var bitmap = new RenderTargetBitmap(width, height, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[pixelsCount * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
            var clean = new byte[pixels.Length]; Array.Fill(clean, (byte)255);
            var ratio = SourceStyleMeasurements.MeasureLineWeight(pixels, clean, width, height,
                new System.Drawing.Rectangle(0, 0, width, height), false, out _, characterCount: count);
            if (ratio is { } value) measurements.Add(value);
        }
        return measurements.Count >= 2 ? measurements.OrderBy(value => value).ElementAt(measurements.Count / 2) : null;
    }
}
