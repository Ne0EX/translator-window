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
        var thai = ThaiFonts.Faces.Select(face => (face.Family, face.Weight,
            new Typeface(ThaiFonts.Family(face.Family), FontStyles.Normal,
                FontWeight.FromOpenTypeWeight(face.Weight), FontStretches.Normal), Probe)).ToArray();
        var japanese = new[] { ("Yu Gothic UI", 300), ("Yu Gothic UI", 400), ("Yu Gothic UI", 700),
            ("Yu Mincho", 300), ("Yu Mincho", 400), ("Yu Mincho", 600) }.Select(item =>
                (item.Item1, item.Item2, new Typeface(new FontFamily(item.Item1), FontStyles.Normal,
                    FontWeight.FromOpenTypeWeight(item.Item2), FontStretches.Normal),
                    "\u6625\u590f\u79cb\u51ac\u5c71\u5ddd\u8349\u6728\u5929\u5730\u81ea\u7136")).ToArray();
        var observed = new List<(string Script, string Family, int Weight, double Ratio)>();
        foreach (var (script, faces) in new[] { ("TH", thai), ("JA", japanese) })
            foreach (var (family, weight, typeface, probe) in faces)
            {
                if (!typeface.TryGetGlyphTypeface(out var glyph) || glyph.Weight.ToOpenTypeWeight() != weight
                    || script == "TH" && !ThaiFonts.IsBundleGlyph(family, glyph)
                    || script == "JA" && !glyph.FamilyNames.Values.Contains(family))
                    throw new InvalidOperationException($"Substituted face: {family}/{weight}");
                var inkHeights = probe.Select(character => new FormattedText(character.ToString(),
                    CultureInfo.GetCultureInfo(script == "TH" ? "th-TH" : "ja-JP"), FlowDirection.LeftToRight,
                    typeface, 1000, Brushes.Black, 1).BuildGeometry(new Point()).Bounds.Height / 1000).Order().ToArray();
                Console.WriteLine($"INKEM|{script}|{family}|{weight}|{inkHeights[inkHeights.Length / 2]:R}|{inkHeights.Max():R}");
                foreach (int size in new[] { 16, 24, 32, 48, 64, 96 })
                    foreach (double dpi in new[] { 1d, 1.5, 2d })
                    {
                        var ratio = Measure(typeface, probe, size, dpi, out int maxPixels, out int overBudget);
                        Console.WriteLine($"EM|{script}|{family}|{weight}|{size}|{dpi}|{ratio?.ToString("R", CultureInfo.InvariantCulture) ?? "unknown"}|{maxPixels}|{overBudget}");
                        if (ratio is { } value) observed.Add((script, family, weight < 400 ? 300 : weight == 400 ? 400 : 700, value));
                    }
            }
        foreach (var group in observed.GroupBy(item => (item.Script, item.Weight)))
        {
            var values = group.Select(item => item.Ratio).Order().ToArray();
            Console.WriteLine($"CLASS|{group.Key.Script}|{group.Key.Weight}|{values[values.Length / 2]:R}|{values.Min():R}|{values.Max():R}|{values.Length}");
        }
        Console.WriteLine("Calibration measurements use known render em; unknown samples failed the production resolution/ownership checks.");
    }

    private static double? Measure(Typeface typeface, string probe, int size, double dpi, out int maxPixels, out int overBudget)
    {
        const int count = 3, padding = 3;
        maxPixels = 0; overBudget = 0;
        var measurements = new List<double>();
        for (int start = 0; start + count <= probe.Length; start += count)
        {
            var text = Enumerable.Range(start, count).Select(i => new FormattedText(probe[i].ToString(),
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
                new System.Drawing.Rectangle(0, 0, width, height), false, out _, characterCount: count, referenceEmPixels: size * dpi);
            if (ratio is { } value) measurements.Add(value);
        }
        return measurements.Count >= 2 ? measurements.OrderBy(value => value).ElementAt(measurements.Count / 2) : null;
    }
}
