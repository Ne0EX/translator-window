using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckJapaneseMeasurementMatrix()
    {
        var errors = new List<double>();
        foreach (string family in new[] { "Yu Gothic", "Yu Mincho", "Meiryo" })
        {
            var face = new Typeface(family);
            Require(face.TryGetGlyphTypeface(out var glyphs) && glyphs.FamilyNames.Values.Any(name => name == family || name.StartsWith(family + " ", StringComparison.Ordinal))
                && glyphs.CharacterToGlyphMap.ContainsKey(0x65e5),
                $"The requested {family} must resolve its own Japanese glyphs, without a substituted system family.");
            foreach (var treatment in new[] { "gradient2", "gradient3-outlines2", "glow-gradient-ground", "shadow", "glow-texture-ground" })
            {
                var raster = JapanesePaintRaster(face, treatment);
                var measured = SourceStyleMeasurements.Measure(raster.Pixels, raster.Width, raster.Height, raster.Labels);
                int expectedStops = treatment == "gradient2" ? 2 : treatment == "gradient3-outlines2" ? 3 : 1;
                Require(measured.Fill?.Stops.Length == expectedStops,
                    $"{family}/{treatment}: the independently rendered WPF fill has {expectedStops} stops, observed {measured.Fill?.Stops.Length}; {string.Join(',', measured.UnknownReasons ?? Array.Empty<string>())}.");
                if (expectedStops > 1)
                {
                    Require(Math.Abs(measured.Fill!.AngleDeg - 90) <= 10, $"{family}/{treatment}: the gradient axis is 90 degrees, within 10 degrees.");
                    ColorCheck(measured.Fill.Stops[0], Color.FromRgb(220, 35, 45), family + "/" + treatment + " start");
                    ColorCheck(measured.Fill.Stops[^1], Color.FromRgb(35, 80, 230), family + "/" + treatment + " end");
                    if (expectedStops == 3) ColorCheck(measured.Fill.Stops[1], Color.FromRgb(235, 190, 40), family + "/" + treatment + " middle");
                }
                else ColorCheck(measured.Fill!.Stops[0], Color.FromRgb(40, 160, 205), family + "/" + treatment + " fill");
                if (treatment == "gradient3-outlines2")
                {
                    Require(measured.Outlines is { Length: 2 }, $"{family}: the known two-outline stack retains both bands.");
                    ColorCheck(measured.Outlines![0].Color, Color.FromRgb(245, 175, 30), family + " inner outline");
                    ColorCheck(measured.Outlines[1].Color, Color.FromRgb(100, 35, 200), family + " outer outline");
                    Require(measured.Outlines.All(outline => Math.Abs(outline.Width * measured.LetterHeight!.Value - 3) <= .5),
                        $"{family}: both known 3px outline radii meet the 0.5px width gate.");
                }
                if (treatment == "glow-gradient-ground")
                    Require(measured.Effects is { Length: 1 } && measured.Effects[0].Dx == 0 && measured.Effects[0].Dy == 0,
                        $"{family}: a WPF-blurred glow is detected on independently rendered linear ground; {string.Join(',', measured.UnknownReasons ?? Array.Empty<string>())}; {string.Join(';', measured.Effects?.Select(item => item.ToString()) ?? Array.Empty<string>())}.");
                if (treatment == "shadow")
                    Require(measured.Effects is { Length: 1 } && Math.Abs(measured.Effects[0].Dx - 5) <= 1 && Math.Abs(measured.Effects[0].Dy - 3) <= 1,
                        $"{family}: a WPF-blurred shadow offset by (5,3) pixels is recovered within one pixel per axis; {string.Join(',', measured.UnknownReasons ?? Array.Empty<string>())}; {string.Join(';', measured.Effects?.Select(item => item.ToString()) ?? Array.Empty<string>())}.");
                if (treatment == "glow-texture-ground")
                    Require(measured.Effects is null, $"{family}: a glow on textured ground abstains independently of its known fill.");
            }
        }
        errors.Sort();
        Require(errors[errors.Count / 2] <= 3 && errors[(int)Math.Ceiling(errors.Count * .95) - 1] <= 6,
            "The WPF Japanese paint matrix meets median DeltaE00 3 and p95 DeltaE00 6.");
        var protectedNeighbor = JapanesePaintRaster(new Typeface("Yu Gothic"), "shadow");
        for (int y = 0; y < protectedNeighbor.Height; y++) for (int x = 370; x < protectedNeighbor.Width; x++)
        {
            int i = y * protectedNeighbor.Width + x; protectedNeighbor.Labels[i] = 5;
            SetMeasuredPixel(protectedNeighbor.Pixels, i, Color.FromRgb(235, 20, 210));
        }
        var protectedEffect = SourceStyleMeasurements.Measure(protectedNeighbor.Pixels, protectedNeighbor.Width, protectedNeighbor.Height, protectedNeighbor.Labels);
        Require(protectedEffect.Effects is { Length: 1 } && Math.Abs(protectedEffect.Effects[0].Dx - 5) <= 1 && Math.Abs(protectedEffect.Effects[0].Dy - 3) <= 1,
            "Protected neighboring paint is missing effect evidence; the three remaining Japanese glyphs retain their known (5,3) shadow within one pixel per axis.");
        var insufficientNormals = SparseContourNormalRaster();
        var rejected = SourceStyleMeasurements.Measure(insufficientNormals.Pixels, insufficientNormals.Width, insufficientNormals.Height, insufficientNormals.Labels);
        Require(rejected.Outlines is null && rejected.UnknownReasons!.Contains("outlines:normal-support"),
            "Outline evidence with fewer than 60% usable normals rejects the small surviving normal subset.");
        Array.Clear(insufficientNormals.Labels);
        var orientation = SourceStyleMeasurements.Measure(insufficientNormals.Pixels, insufficientNormals.Width, insufficientNormals.Height,
            insufficientNormals.Labels, vertical: true, rotation: 17);
        Require(orientation.Fill is null && orientation.RotationDeg == 17 && orientation.Vertical == true,
            "Missing glyph ownership cannot discard independent worker orientation of 17 degrees and vertical=true.");
        Require(SourceStyleMeasurements.Measure(insufficientNormals.Pixels, insufficientNormals.Width, insufficientNormals.Height,
            insufficientNormals.Labels, rotation: double.NaN).RotationDeg is null,
            "A non-finite worker angle never survives validation as evidence.");
        int unknown = 0, probes = 0;
        foreach (string family in new[] { "Yu Gothic", "Yu Mincho", "Meiryo" })
            foreach (string text in new[] { "日本語ー゛、文学", "春夏秋冬山川草木天地自然" })
            {
                var raster = JapanesePaintRaster(new Typeface(family), "solid", text, 800, 64, 80);
                var measured = SourceStyleMeasurements.Measure(raster.Pixels, raster.Width, raster.Height, raster.Labels);
                probes++; if (measured.Fill is null) unknown++;
                Require(measured.Fill is { Stops.Length: 1 } && measured.Fill.Stops[0] == Color.FromRgb(40, 160, 205)
                    && measured.Outlines is { Length: 0 },
                    $"{family}/{text}: punctuation and a long multi-kanji line retain their literal cyan fill with no outline; {string.Join(',', measured.UnknownReasons ?? Array.Empty<string>())}.");
            }
        Require(unknown == 0 && probes == 6, "The six Japanese punctuation/long-line probes have a literal 0/6 Unknown fill rate.");
        Console.WriteLine($"PASS check-measure: Japanese punctuation/long-line Unknown fill rate {unknown}/{probes} ({100d * unknown / probes:F1}%).");
        Console.WriteLine($"PASS check-measure: 15 independent WPF Japanese paint/ground cases, median DeltaE00={errors[errors.Count / 2]:F3}, p95={errors[(int)Math.Ceiling(errors.Count * .95) - 1]:F3}; insufficient contour normals abstain.");

        void ColorCheck(Color actual, Color expected, string description)
        {
            double error = SourceStyleMeasurements.DeltaE(actual, expected); errors.Add(error);
            Require(error <= 6, description + ": known paint must remain within DeltaE00 6.");
        }
    }

    private static MeasuredRaster JapanesePaintRaster(Typeface face, string treatment, string content = "日 日 日 日", int width = 512, double fontSize = 96, int height = 128)
    {
        var text = new FormattedText(content, CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight,
            face, fontSize, Brushes.White, 1);
        Geometry geometry = text.BuildGeometry(new Point(12, -6));
        bool outlines = treatment == "gradient3-outlines2", effect = treatment.StartsWith("glow", StringComparison.Ordinal) || treatment == "shadow";
        BitmapSource Render(Action<DrawingContext> paint)
        {
            var visual = new DrawingVisual(); using (var drawing = visual.RenderOpen()) paint(drawing);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual); return bitmap;
        }
        byte[] Bytes(BitmapSource image) { var bytes = new byte[width * height * 4]; image.CopyPixels(bytes, width * 4, 0); return bytes; }
        byte[] Mask(double pen) => Bytes(Render(drawing => {
            drawing.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width, height));
            if (pen != 0) drawing.DrawGeometry(null, new Pen(Brushes.White, pen), geometry);
            drawing.DrawGeometry(Brushes.White, null, geometry);
        }));
        byte[] core = Mask(0), inner = outlines ? Mask(6) : core, outer = outlines ? Mask(12) : core;
        BitmapSource? blurred = null; byte[]? blur = null;
        if (effect)
        {
            var source = Render(drawing => drawing.DrawGeometry(Brushes.Black, null, geometry));
            var image = new Image { Source = source, Width = width, Height = height, Effect = new BlurEffect { Radius = 8, KernelType = KernelType.Gaussian } };
            image.Measure(new Size(width, height)); image.Arrange(new Rect(0, 0, width, height)); image.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(image);
            blurred = bitmap; blur = Bytes(bitmap);
        }
        BitmapSource? texture = null;
        if (treatment == "glow-texture-ground")
        {
            var noise = new byte[width * height * 4]; var random = new Random(91);
            for (int i = 0; i < width * height; i++) SetMeasuredPixel(noise, i,
                Color.FromRgb((byte)random.Next(60, 240), (byte)random.Next(60, 240), (byte)random.Next(60, 240)));
            texture = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, noise, width * 4);
        }
        int offsetX = treatment == "shadow" ? 5 : 0, offsetY = treatment == "shadow" ? 3 : 0;
        var labels = new byte[width * height];
        for (int i = 0; i < labels.Length; i++)
        {
            labels[i] = core[i * 4] >= 250 ? (byte)1 : outlines && inner[i * 4] >= 250 ? (byte)2 : outlines && outer[i * 4] >= 250 ? (byte)3 : (byte)0;
            int x = i % width - offsetX, y = i / width - offsetY;
            if (labels[i] == 0 && outer[i * 4] <= 5 && blur is not null && x >= 0 && y >= 0 && x < width && y < height && blur[(y * width + x) * 4 + 3] >= 5)
                labels[i] = 4;
        }
        var painted = Render(drawing => {
            if (texture is not null) drawing.DrawImage(texture, new Rect(0, 0, width, height));
            else drawing.DrawRectangle(treatment == "glow-gradient-ground"
                ? new LinearGradientBrush(Color.FromRgb(140, 160, 180), Color.FromRgb(220, 205, 190), 0)
                : new SolidColorBrush(Color.FromRgb(185, 185, 185)), null, new Rect(0, 0, width, height));
            if (blurred is not null) drawing.DrawImage(blurred, new Rect(offsetX, offsetY, width, height));
            if (outlines)
            {
                drawing.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(100, 35, 200)), 12), geometry);
                drawing.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(245, 175, 30)), 6), geometry);
            }
            Brush fill = new SolidColorBrush(Color.FromRgb(40, 160, 205));
            if (treatment.StartsWith("gradient", StringComparison.Ordinal))
            {
                var gradient = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute,
                    StartPoint = new Point(0, geometry.Bounds.Top), EndPoint = new Point(0, geometry.Bounds.Bottom),
                    ColorInterpolationMode = ColorInterpolationMode.SRgbLinearInterpolation };
                gradient.GradientStops.Add(new GradientStop(Color.FromRgb(220, 35, 45), 0));
                if (outlines) gradient.GradientStops.Add(new GradientStop(Color.FromRgb(235, 190, 40), .5));
                gradient.GradientStops.Add(new GradientStop(Color.FromRgb(35, 80, 230), 1)); fill = gradient;
            }
            drawing.DrawGeometry(fill, null, geometry);
        });
        return new(Bytes(painted), labels, width, height);
    }

    private static MeasuredRaster SparseContourNormalRaster()
    {
        const int width = 248, height = 100;
        var pixels = new byte[width * height * 4]; var labels = new byte[width * height];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            byte label = 0;
            for (int glyph = 0; glyph < 4; glyph++)
            {
                int left = 18 + glyph * 54;
                if (x >= left - 2 && x < left + 26 && y >= 18 && y < 70) label = 2;
                if (x >= left && x < left + 24 && y >= 20 && y < 68 && (x + y) % 2 == 0) label = 1;
            }
            int i = y * width + x; labels[i] = label;
            SetMeasuredPixel(pixels, i, label == 1 ? Color.FromRgb(40, 160, 205) : label == 2 ? Color.FromRgb(245, 175, 30) : Color.FromRgb(185, 185, 185));
        }
        return new(pixels, labels, width, height);
    }
}
