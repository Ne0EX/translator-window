using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static partial class Program
{
    private sealed record MeasuredRaster(byte[] Pixels, byte[] Labels, int Width, int Height);

    private static void CheckMeasurements()
    {
        CheckPatchMeasurements();
        Require(Math.Abs(SourceStyleMeasurements.DeltaE((50d, 2.6772, -79.7751), (50d, 0d, -82.7485)) - 2.0425) < .0001,
            "CIEDE2000 matches the published 2.0425 reference pair.");
        Require(SourceStyleMeasurements.DeltaE(Colors.Orange, Colors.Orange) == 0,
            "Identical colors have zero perceptual distance.");
        var colorErrors = new List<double>();
        SourceStyleEvidence Read(MeasuredRaster raster, int stride = 1, bool? vertical = null, double? rotation = null)
            => SourceStyleMeasurements.Measure(raster.Pixels, raster.Width, raster.Height, raster.Labels, stride, vertical, rotation);
        void ColorGate(Color actual, Color expected, string description)
        {
            double error = SourceStyleMeasurements.DeltaE(actual, expected); colorErrors.Add(error);
            Require(error <= 6, description + ": individual color error must stay within DeltaE00 6.");
        }
        var solid = Read(MeasurementRaster());
        var inkRaster = MeasurementRaster();
        var ink = SourceStyleMeasurements.Measure(inkRaster.Pixels, inkRaster.Width, inkRaster.Height, inkRaster.Labels, maskKind: "ink");
        Require(ink.StrokeEm is > 0 && ink.WeightSource == "ink" && ink.Outlines is null && ink.Effects is null && ink.Terminals is null,
            "A qualified ink plane measures weight without claiming outline, effect or terminal evidence.");
        var inkOutline = MeasurementRaster(outline: 3);
        for (int i = 0; i < inkOutline.Labels.Length; i++) if (inkOutline.Labels[i] == 2) inkOutline.Labels[i] = 1;
        var inner = SourceStyleMeasurements.Measure(inkOutline.Pixels, inkOutline.Width, inkOutline.Height, inkOutline.Labels, maskKind: "ink");
        Require(inner.WeightSource == "ink-inner" && inner.StrokeEm is { } innerWeight
            && Math.Abs(innerWeight / ink.StrokeEm!.Value - 1) < .05,
            "A surrounding color is excluded from the stroke measurement of its enclosed fill.");
        var accents = MeasurementRaster();
        PaintOwned(accents, 1, (x, _) => x < 120 ? Colors.Red : Colors.Blue);
        var sideBySide = SourceStyleMeasurements.Measure(accents.Pixels, accents.Width, accents.Height, accents.Labels, maskKind: "ink");
        Require(sideBySide.WeightSource == "ink", "Side-by-side colors remain one ink layer, not an outline.");
        const int multiWidth = 240, multiHeight = 200;
        var multiPixels = new byte[multiWidth * multiHeight * 4]; Array.Fill(multiPixels, (byte)255);
        var multiLabels = new byte[multiWidth * multiHeight];
        for (int row = 0; row < 2; row++) for (int glyph = 0; glyph < 4; glyph++)
            for (int y = 15 + row * 100; y < 65 + row * 100; y++) for (int x = 20 + glyph * 50; x < 28 + glyph * 50; x++)
            { int i = y * multiWidth + x; multiLabels[i] = 1; multiPixels[i * 4] = multiPixels[i * 4 + 1] = multiPixels[i * 4 + 2] = 0; }
        var multi = SourceStyleMeasurements.Measure(multiPixels, multiWidth, multiHeight, multiLabels, rotation: 0, maskKind: "ink");
        Require(multi.StrokeEm is null && multi.UnknownReasons!.Contains("weight:multiple-lines"),
            "Two distinct lines abstain rather than combining their glyphs into incorrect cells.");
        Require(solid.Fill is { Stops.Length: 1 }, "A known ownership core establishes a solid fill.");
        ColorGate(solid.Fill!.Stops[0], Color.FromRgb(220, 35, 45), "Solid fill");
        Require(solid.Outlines is { Length: 0 } && solid.Effects is { Length: 0 },
            "Known absence is an empty outline/effect array, not Unknown.");
        Require(solid.LetterHeight == 48 && solid.Weight is { } weight && Math.Abs(weight - 1d / 6) < .015,
            "Eight-pixel fill strokes over 48-pixel letters measure weight 1/6.");
        Require(solid.Contrast is { } contrast && Math.Abs(contrast - 1) <= .15,
            "A uniform-width skeleton with at least 200 pixels has contrast 1.");
        Require(solid.Irregularity is { } irregularity && irregularity < .2,
            "Equal-height, equal-baseline, equal-width glyphs have low irregularity.");
        Require(solid.Footprint == new Rect(18, 32, 186, 48) && solid.RotationDeg == 0,
            "Hard lettering has the literal footprint [18,32,186,48] and a horizontal long axis.");
        foreach (double angle in new[] { 0d, 45d, 90d, 135d })
        {
            var gradient = Read(MeasurementRaster(gradientAngle: angle));
            Require(gradient.Fill is { Stops.Length: >= 2 and <= 3 } && Math.Abs(gradient.Fill.AngleDeg - angle) <= 10,
                $"A known {angle}-degree linear fill keeps its axis within 10 degrees.");
            ColorGate(gradient.Fill!.Stops[0], Color.FromRgb(220, 35, 45), "Gradient start");
            ColorGate(gradient.Fill.Stops[^1], Color.FromRgb(35, 80, 230), "Gradient end");
        }
        var threeStops = Read(MeasurementRaster(gradientAngle: 90, threeStops: true));
        Require(threeStops.Fill is { Stops.Length: 3 } && threeStops.Fill.AngleDeg == 90,
            "A curved color trajectory needs its independently known third stop.");
        ColorGate(threeStops.Fill!.Stops[0], Color.FromRgb(220, 35, 45), "Three-stop start");
        ColorGate(threeStops.Fill.Stops[1], Color.FromRgb(235, 190, 40), "Three-stop middle");
        ColorGate(threeStops.Fill.Stops[2], Color.FromRgb(35, 80, 230), "Three-stop end");
        var outlinedGradient = Read(MeasurementRaster(outline: 3, outer: 4, gradientAngle: 90));
        Require(outlinedGradient.Fill is { Stops.Length: 2 } && outlinedGradient.Outlines is { Length: 2 },
            "Two outlines preserve an independent two-stop gradient.");
        ColorGate(outlinedGradient.Fill!.Stops[0], Color.FromRgb(220, 35, 45), "Outlined gradient start");
        ColorGate(outlinedGradient.Fill.Stops[1], Color.FromRgb(35, 80, 230), "Outlined gradient end");
        foreach (int band in new[] { 2, 3, 4 })
        {
            var outlined = Read(MeasurementRaster(outline: band));
            Require(outlined.Outlines is { Length: 1 }, $"A {band}-pixel nested band is one outline.");
            double native = outlined.Outlines![0].Width * outlined.LetterHeight!.Value;
            Require(Math.Abs(native - band) <= Math.Max(.5, band * .15),
                $"A {band}-pixel outline meets max(0.5px,15%) width error, including odd/even widths.");
            ColorGate(outlined.Outlines[0].Color, Color.FromRgb(235, 140, 25), "Outline");
            Require(outlined.Weight is { } outlinedWeight && Math.Abs(outlinedWeight - 1d / 6) < .015,
                "Outline thickness cannot increase measured fill weight.");
        }
        var twoBands = Read(MeasurementRaster(outline: 3, outer: 4));
        Require(twoBands.Outlines is { Length: 2 }, "Two nested, distinctly colored hard bands are preserved inner to outer.");
        ColorGate(twoBands.Outlines![0].Color, Color.FromRgb(235, 140, 25), "Inner outline");
        ColorGate(twoBands.Outlines[1].Color, Color.FromRgb(25, 100, 220), "Outer outline");
        Require(Math.Abs(twoBands.Outlines[0].Width * 48 - 3) <= .5 && Math.Abs(twoBands.Outlines[1].Width * 48 - 4) <= .6,
            "A 3px inner and 4px outer outline retain their separate outward widths.");
        Require(Read(MeasurementRaster(outline: 3, outer: 1)).Outlines is null,
            "A second outline below 1.5 native pixels remains Unknown.");
        var closeBands = MeasurementRaster(outline: 3, outer: 3);
        PaintOwned(closeBands, 3, (_, _) => Color.FromRgb(237, 142, 27));
        Require(Read(closeBands).Outlines is null, "A second band within DeltaE00 20 cannot qualify independently.");
        var missingBand = MeasurementRaster(outline: 3);
        for (int y = 0; y < missingBand.Height; y++) for (int x = 0; x < missingBand.Width; x++)
            if (missingBand.Labels[y * missingBand.Width + x] == 2 && (x - 18 + 54) % 54 >= 20)
                missingBand.Labels[y * missingBand.Width + x] = 0;
        Require(Read(missingBand).Outlines is null, "An outline missing on more than 30% of each glyph perimeter remains Unknown.");
        foreach (int missing in new[] { 1, 2 })
        {
            var partialRing = MeasurementRaster(outline: 3);
            for (int i = 0; i < partialRing.Labels.Length; i++)
                if (partialRing.Labels[i] == 2 && i % partialRing.Width < 18 + missing * 54 - 10) partialRing.Labels[i] = 0;
            Require((Read(partialRing).Outlines is { Length: 1 }) == (missing == 1),
                "A consistent ring must surround a strict majority of at least three glyph components.");
        }
        var mixedRing = MeasurementRaster(outline: 3);
        PaintOwned(mixedRing, 2, (x, _) => x < 120 ? Colors.Blue : Colors.Red);
        Require(Read(mixedRing).Outlines is null, "A multi-coloured ring cannot establish one outline colour.");
        var invisibleRing = MeasurementRaster(outline: 3);
        var sameGround = (byte[])invisibleRing.Pixels.Clone();
        Require(SourceStyleMeasurements.Measure(invisibleRing.Pixels, invisibleRing.Width, invisibleRing.Height,
                invisibleRing.Labels, clean: sameGround).Outlines is null,
            "A ring identical to the cleaned artwork is not source outline evidence.");
        var glow = Read(MeasurementRaster(effect: "glow"));
        Require(glow.Effects is { Length: 1 } && glow.Effects[0].Dx == 0 && glow.Effects[0].Dy == 0,
            "A symmetric monotone halo is detected as glow.");
        var shadow = Read(MeasurementRaster(effect: "shadow"));
        Require(shadow.Effects is { Length: 1 } && Math.Sqrt(shadow.Effects[0].Dx * shadow.Effects[0].Dx
            + shadow.Effects[0].Dy * shadow.Effects[0].Dy) >= 1.5,
            "An offset halo with over twice the alpha on its forward side is detected as shadow.");
        Require(Read(MeasurementRaster(effect: "glow", background: "gradient")).Effects is { Length: 1 },
            "A locally linear ground supports a monotone glow.");
        Require(Read(MeasurementRaster(effect: "glow", background: "texture")).Effects is null,
            "Textured ground makes effects Unknown.");
        var risingHalo = MeasurementRaster(effect: "glow");
        PaintOwned(risingHalo, 4, (x, y) => Color.FromRgb((byte)(100 + y % 2 * 65), (byte)(100 + y % 2 * 65), (byte)(100 + y % 2 * 65)));
        Require(Read(risingHalo).Effects is null, "A nonmonotone halo must not qualify as a glow.");
        var backgroundOnly = Read(MeasurementRaster(background: "gradient"));
        Require(backgroundOnly.Fill is { Stops.Length: 1 }, "A gradient outside the ownership core is not a text gradient.");
        ColorGate(backgroundOnly.Fill!.Stops[0], Color.FromRgb(220, 35, 45), "Fill above gradient art");
        var noise = MeasurementRaster(); var random = new Random(31);
        PaintOwned(noise, 1, (_, _) => Color.FromRgb((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));
        var noisy = Read(noise);
        Require(noisy.Fill is null && noisy.Weight is not null && noisy.Footprint is not null,
            "Noisy fill abstains without removing independently qualified geometry and stroke weight.");
        var art = MeasurementRaster(); Array.Clear(art.Labels);
        Require(Read(art).Fill is null && Read(art).Outlines is null && Read(art).Footprint is null,
            "Art without glyph ownership cannot become style evidence.");
        var clipped = MeasurementRaster(); clipped.Labels[32 * clipped.Width] = 1;
        Require(Read(clipped).Fill is null && Read(clipped).Footprint is null,
            "A hard layer touching the crop edge invalidates the ownership measurement.");
        var tooFew = MeasurementRaster(glyphCount: 2);
        Require(Read(tooFew).Fill is null && Read(tooFew).Weight is null,
            "Two components cannot qualify three-glyph measurements.");
        foreach (int width in new[] { 1, 2 })
        {
            var thin = Read(MeasurementRaster(stroke: width));
            Require(thin.StrokeEm is null && thin.UnknownReasons!.Contains("weight:resolution"),
                $"A {width}-pixel measured stroke abstains at the resolution limit.");
        }
        var small = MeasurementRaster(stroke: 2);
        for (int glyph = 0; glyph < 4; glyph++) for (int y = 50; y < 62; y++) for (int x = 24 + glyph * 54; x < 36 + glyph * 54; x++)
        { int i = y * small.Width + x; small.Labels[i] = 1; SetMeasuredPixel(small.Pixels, i, Color.FromRgb(220, 35, 45)); }
        var sampled = Read(small, stride: 3);
        Require(sampled.Fill is { Stops.Length: 1 } && sampled.Weight is null && sampled.Outlines is { Length: 0 }
            && sampled.Contrast is null && sampled.SlantDeg is null && sampled.Terminals is null && sampled.SampleStride == 3,
            "A recorded coarse sample keeps fill but abstains from unresolved stroke and terminal features.");
        var upright = Read(MeasurementRaster(shape: "u"));
        Require(upright.SlantDeg is { } straight && Math.Abs(straight) < .1,
            "Eight long vertical segments on four glyphs establish zero slant.");
        Require(upright.Terminals == Terminal.Square,
            "Eight flat-ended strokes agree on square terminals.");
        var slanted = Read(MeasurementRaster(shape: "u", slant: 12));
        Require(slanted.SlantDeg is { } lean && Math.Abs(lean - 12) <= 2,
            "Long stem segments measure a literal 12-degree lean within two degrees.");
        var supplied = Read(MeasurementRaster(), vertical: true, rotation: 14);
        Require(supplied.Vertical == true && supplied.RotationDeg == 14,
            "Validated worker orientation is retained independently of the glyph aspect.");
        var protectedPixels = MeasurementRaster();
        for (int y = 10; y < 20; y++) for (int x = 8; x < 220; x++)
        { int i = y * protectedPixels.Width + x; protectedPixels.Labels[i] = 5; SetMeasuredPixel(protectedPixels.Pixels, i, Colors.Lime); }
        Require(Read(protectedPixels).Fill!.Stops[0] == Color.FromRgb(220, 35, 45),
            "Protected pixels cannot vote on foreground or hard footprint.");
        foreach (string family in new[] { "Yu Gothic", "Yu Mincho", "Meiryo" })
        {
            foreach (bool outlined in new[] { false, true })
            {
                var japanese = Read(JapaneseMeasurementRaster(family, outlined));
                Require(japanese.Fill is { Stops.Length: 1 }, $"Actual {family} Japanese glyphs establish their known fill.");
                ColorGate(japanese.Fill!.Stops[0], Color.FromRgb(40, 160, 205), family + " fill");
                if (outlined)
                {
                    Require(japanese.Outlines is { Length: 1 }, $"Actual {family} Japanese glyphs recover their single outline.");
                    ColorGate(japanese.Outlines![0].Color, Color.FromRgb(245, 175, 30), family + " outline");
                    Require(Math.Abs(japanese.Outlines[0].Width * japanese.LetterHeight!.Value - 3) <= .5,
                        $"Actual {family} 3px outline meets the literal 0.5px width gate.");
                }
            }
        }
        colorErrors.Sort();
        Require(colorErrors[colorErrors.Count / 2] <= 3 && colorErrors[(int)Math.Ceiling(colorErrors.Count * .95) - 1] <= 6,
            "Synthetic fill/outline errors meet median DeltaE00 3 and p95 DeltaE00 6.");
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        bool sawCancellation = false;
        try { SourceStyleMeasurements.Measure(small.Pixels, small.Width, small.Height, small.Labels, token: canceled.Token); }
        catch (OperationCanceledException) { sawCancellation = true; }
        Require(sawCancellation, "Measurement checks cancellation before inspecting or publishing evidence.");
        Console.WriteLine($"PASS check-measure: fill/outline median DeltaE00={colorErrors[colorErrors.Count / 2]:F3}, p95={colorErrors[(int)Math.Ceiling(colorErrors.Count * .95) - 1]:F3}; width/axis/effects/Unknown/stroke/footprint controls.");
    }

    private static MeasuredRaster MeasurementRaster(int outline = 0, int outer = 0, double? gradientAngle = null,
        bool threeStops = false, string? effect = null, string? background = null, int glyphCount = 4,
        int stroke = 8, string shape = "h", double slant = 0)
    {
        const int width = 248, height = 128;
        var rectangles = new List<Rect>();
        for (int glyph = 0; glyph < glyphCount; glyph++)
        {
            int x = 18 + glyph * 54, top = shape == "u" ? 18 : 32, letterHeight = shape == "u" ? 80 : 48;
            rectangles.Add(new Rect(x, top, stroke, letterHeight));
            rectangles.Add(new Rect(x + 24 - stroke, top, stroke, letterHeight));
            rectangles.Add(new Rect(x, shape == "u" ? top : top + (letterHeight - stroke) / 2, 24, stroke));
        }
        var pixels = new byte[width * height * 4]; var labels = new byte[width * height];
        double tangent = Math.Tan(slant * Math.PI / 180);
        double GlyphDistance(double x, double y)
        {
            x -= tangent * (y - 18);
            return rectangles.Min(rectangle => Math.Sqrt(Math.Pow(Math.Max(Math.Max(rectangle.Left - x, x - rectangle.Right), 0), 2)
                + Math.Pow(Math.Max(Math.Max(rectangle.Top - y, y - rectangle.Bottom), 0), 2)));
        }
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int i = y * width + x; double distance = GlyphDistance(x + .5, y + .5);
            labels[i] = distance == 0 ? (byte)1 : distance <= outline ? (byte)2 : distance <= outline + outer ? (byte)3 : (byte)0;
        }
        double radians = (gradientAngle ?? 0) * Math.PI / 180, dx = Math.Cos(radians), dy = Math.Sin(radians);
        var fillPoints = Enumerable.Range(0, labels.Length).Where(i => labels[i] == 1).Select(i => (i % width + .5) * dx + (i / width + .5) * dy).ToArray();
        double minimum = fillPoints.Min(), maximum = fillPoints.Max();
        Color start = Color.FromRgb(220, 35, 45), middle = Color.FromRgb(235, 190, 40), end = Color.FromRgb(35, 80, 230);
        var random = new Random(17);
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int i = y * width + x;
            Color ground = background == "texture" ? Color.FromRgb((byte)random.Next(75, 235), (byte)random.Next(75, 235), (byte)random.Next(75, 235))
                : background == "gradient" ? Color.FromRgb((byte)(150 + x / 4), (byte)(165 + y / 3), 180) : Color.FromRgb(185, 185, 185);
            Color paint = ground;
            if (effect is not null && labels[i] == 0)
            {
                double distance = GlyphDistance(x + .5 - (effect == "shadow" ? 5 : 0), y + .5 - (effect == "shadow" ? 3 : 0));
                if (distance <= 7)
                {
                    labels[i] = 4;
                    double alpha = .85 * Math.Exp(-distance / 2);
                    paint = BlendMeasured(ground, Colors.Black, alpha);
                }
            }
            if (labels[i] == 1)
            {
                double t = ((x + .5) * dx + (y + .5) * dy - minimum) / (maximum - minimum);
                paint = gradientAngle is null ? start : threeStops
                    ? t <= .5 ? BlendMeasured(start, middle, t * 2) : BlendMeasured(middle, end, t * 2 - 1)
                    : BlendMeasured(start, end, t);
            }
            else if (labels[i] == 2) paint = Color.FromRgb(235, 140, 25);
            else if (labels[i] == 3) paint = Color.FromRgb(25, 100, 220);
            SetMeasuredPixel(pixels, i, paint);
        }
        return new(pixels, labels, width, height);
    }

    private static MeasuredRaster JapaneseMeasurementRaster(string family, bool outlined)
    {
        const int width = 512, height = 128;
        var text = new FormattedText("日 日 日 日", CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight,
            new Typeface(family), 96, Brushes.White, 1);
        Geometry geometry = text.BuildGeometry(new Point(12, 6));
        byte[] Render(Brush ground, Brush fill, Brush? outline)
        {
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawRectangle(ground, null, new Rect(0, 0, width, height));
                if (outline is not null) drawing.DrawGeometry(null, new Pen(outline, 6), geometry);
                drawing.DrawGeometry(fill, null, geometry);
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
            var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0); return pixels;
        }
        var core = Render(Brushes.Black, Brushes.White, null);
        var all = outlined ? Render(Brushes.Black, Brushes.White, Brushes.White) : core;
        var labels = new byte[width * height];
        for (int i = 0; i < labels.Length; i++) labels[i] = core[i * 4] >= 250 ? (byte)1 : outlined && all[i * 4] >= 250 ? (byte)2 : (byte)0;
        return new(Render(new SolidColorBrush(Color.FromRgb(185, 185, 185)), new SolidColorBrush(Color.FromRgb(40, 160, 205)),
            outlined ? new SolidColorBrush(Color.FromRgb(245, 175, 30)) : null), labels, width, height);
    }

    private static void PaintOwned(MeasuredRaster raster, byte label, Func<int, int, Color> color)
    {
        for (int i = 0; i < raster.Labels.Length; i++) if (raster.Labels[i] == label)
            SetMeasuredPixel(raster.Pixels, i, color(i % raster.Width, i / raster.Width));
    }

    private static void SetMeasuredPixel(byte[] pixels, int i, Color color)
    { pixels[i * 4] = color.B; pixels[i * 4 + 1] = color.G; pixels[i * 4 + 2] = color.R; pixels[i * 4 + 3] = 255; }

    private static Color BlendMeasured(Color a, Color b, double t) => Color.FromRgb((byte)Math.Round(a.R + (b.R - a.R) * t),
        (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));
}
