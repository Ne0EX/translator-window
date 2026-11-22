using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static class BrushDescriptorChecks
{
    private sealed record Raster(bool[] Fill, int Width, int Height, double LetterHeight);
    private sealed record Input(bool[] Fill, bool[] Skeleton, double[] Distance, int[] GlyphIds,
        int Width, int Height, double LetterHeight);
    private static readonly List<string> Failures = new();

    internal static void Run()
    {
        Failures.Clear();
        {
            // These assertions define the non-Thai contract before any Thai font is measured.
            foreach (var control in new[] {
                (Name: "latin-serif", Family: "Times New Roman", Text: "IIII", Positive: false),
                (Name: "latin-serif-curves", Family: "Times New Roman", Text: "COCO", Positive: false),
                (Name: "latin-sans", Family: "Arial", Text: "IIII", Positive: false),
                (Name: "japanese-serif", Family: "Yu Mincho", Text: "\u5ddd\u5ddd\u5ddd", Positive: false),
                (Name: "japanese-sans", Family: "Yu Gothic", Text: "\u5ddd\u5ddd\u5ddd", Positive: false),
                (Name: "latin-pressure", Family: "Arial", Text: "IIII", Positive: true),
                (Name: "japanese-pressure", Family: "Yu Gothic", Text: "\u5ddd\u5ddd\u5ddd", Positive: true) })
            {
                double? first = null;
                foreach (int size in new[] { 48, 96 })
                {
                    var raster = Render(control.Family, control.Text, size, control.Positive, control.Name == "latin-serif-curves");
                    var input = Prepare(raster);
                    var measured = Measure(input);
                    Console.WriteLine($"CONTROL {control.Name} {size}: {JsonSerializer.Serialize(measured)}");
                    if (control.Name == "latin-pressure" || control.Name == "latin-sans" && size == 48)
                    {
                        Check(measured is null, $"{control.Name}/{size}:two-width terminal exclusion leaves insufficient interior.");
                        continue;
                    }
                    if (control.Name == "latin-sans" && size == 96)
                    {
                        Check(measured is { Score: null, Pressure: 0, Roughness: null, Samples: >= 24, Components: 4 },
                            "Short clean I strokes observe zero pressure but lack independent roughness support; aggregate stays Unknown.");
                        continue;
                    }
                    Check(measured is { Samples: >= 24, Components: >= 3, Chains: >= 3 },
                        $"{control.Name}/{size} must produce observed support, not an Unknown/default pass.");
                    if (measured is not { } value) continue;
                    Check(control.Positive ? value.Score >= .12 : value.Score <= .10,
                        $"{control.Name}/{size}: expected {(control.Positive ? "brush >=0.12" : "clean <=0.10")}, got {value.Score:F6}.");
                    double scalar = value.Score ?? double.NaN;
                    if (first is { } baseline) Check(Math.Abs(scalar - baseline) <= .08,
                        $"{control.Name} must remain within 0.08 between 48px and 96px, got {baseline:F6}/{scalar:F6}.");
                    first = scalar;
                }
            }
            var cycle = Render("Times New Roman", "OOOO", 96, false, true);
            var cycleValue = Measure(Prepare(cycle));
            var rotated = new bool[cycle.Fill.Length];
            for (int i = 0; i < rotated.Length; i++) rotated[i] = cycle.Fill[rotated.Length - 1 - i];
            var rotatedValue = Measure(Prepare(cycle with { Fill = rotated }));
            Console.WriteLine($"CYCLE: {JsonSerializer.Serialize(cycleValue)} rotated={JsonSerializer.Serialize(rotatedValue)}");
            Check(cycleValue is { Score: <= .10 } && rotatedValue is { Score: <= .10 },
                "Clean closed serif loops must produce observed low brush evidence across an arbitrary chain cut.");
            if (cycleValue is { } cv && rotatedValue is { } rv)
                Check(cv.Score is { } cs && rv.Score is { } rs && Math.Abs(cs - rs) <= .03, "Loop-cut rotation must stay within 0.03.");
            var singleStroke = Prepare(Render("Arial", "I", 96, false));
            Check(Measure(singleStroke) is null, "A single clean stroke has insufficient independent support, not observed brush=0.");
            var partialClean = Measure(Prepare(Render("Times New Roman", "I O I O", 96, false, true)));
            Check(partialClean is { Score: null, Roughness: null, Pressure: <= .10, Samples: >= 24, Components: 4 },
                "Observed low pressure plus unsupported roughness must preserve aggregate Unknown.");
            var thinSerif = Prepare(Render("Times New Roman", "COCO", 48, false));
            Check(Measure(thinSerif) is null, "Sub-three-pixel high-contrast curves cannot establish brush absence.");
            var invalid = Prepare(Render("Arial", "IIII", 96, false));
            Check(Measure(invalid with { LetterHeight = double.NaN }) is null, "Nonfinite letter height must be rejected.");
            Check(Measure(invalid with { Width = 0 }) is null, "Invalid dimensions must be rejected.");
            var clippedFill = (bool[])invalid.Fill.Clone(); clippedFill[0] = true;
            Check(Measure(invalid with { Fill = clippedFill }) is null, "A clipped edge cannot count as a measured stroke boundary.");
            var pointedCaps = Measure(Prepare(PointedCaps()));
            Console.WriteLine($"POINTED-CAP NEGATIVE: {JsonSerializer.Serialize(pointedCaps)}");
            Check(pointedCaps is { Score: 0, Pressure: 0, Roughness: 0, Samples: >= 24, Components: 4 },
                "Two-width pointed caps on uniform long stems must not become brush pressure.");
            foreach (var item in new[] { (Name: "curved-serif", Family: "Times New Roman", Text: "COCO", Pressure: false),
                (Name: "curved-pressure", Family: "Arial", Text: "C C C C", Pressure: true),
                (Name: "curved-sans", Family: "Arial", Text: "C C C C", Pressure: false),
                (Name: "repeated-direction-pressure", Family: "Arial", Text: "S S S S", Pressure: true),
                (Name: "phase-shifted-pressure", Family: "Arial", Text: "S S S S", Pressure: true),
                (Name: "repeated-direction-clean", Family: "Arial", Text: "S S S S", Pressure: false),
                (Name: "mixed-direction-clean", Family: "Times New Roman", Text: "I O I O I O", Pressure: false) })
            {
                double? first = null;
                foreach (int size in new[] { 48, 96 })
                {
                var raster = Render(item.Family, item.Text, size, item.Pressure,
                    item.Name is "curved-serif" or "mixed-direction-clean", item.Name == "phase-shifted-pressure");
                var value = Measure(Prepare(raster));
                Console.WriteLine($"TANGENT-STEM {item.Name}/{size}: {JsonSerializer.Serialize(value)}");
                Check(value is not null, $"{item.Name}/{size} must be observed, not pass with Unknown.");
                if (value is { } v && item.Name is not ("curved-pressure" or "repeated-direction-pressure")) Check(item.Pressure ? v.Score >= .12 : v.Score <= .10,
                    $"{item.Name}/{size} failed the unchanged positive>=.12 / negative<=.10 contract: {v.Score:F6}.");
                if (value?.Score is { } scalar)
                {
                    if (first is { } baseline) Check(Math.Abs(scalar - baseline) <= .08, $"{item.Name}:48/96 difference must remain<=.08.");
                    first = scalar;
                }
            }
            }
            double? roughAt48 = null;
            foreach (int size in new[] { 48, 96 })
            foreach (bool rough in new[] { false, true })
            {
                var raster = Curves(size, rough);
                var value = Measure(Prepare(raster));
                Console.WriteLine($"ROUGH-CONTROL rough={rough}/{size}: {JsonSerializer.Serialize(value)}");
                Check(value is not null, $"rough={rough}/{size} must be observed.");
                if (value is { } v) Check(rough ? v.Roughness >= .02 : v.Roughness <= .01,
                    $"rough={rough}/{size} expected isolated roughness {(rough ? ">=.02" : "<=.01")}: {v.Roughness}.");
                if (rough && value is { Roughness: { } observed })
                {
                    if (roughAt48 is { } low) Check(Math.Abs(observed - low) <= .08, "Observed roughness must stay within 0.08 at 48/96.");
                    roughAt48 = observed;
                }
            }
            var workload = Prepare(Render("Yu Gothic", "\u5ddd\u5ddd\u5ddd", 96, true));
            var pipelinePositive = ThroughSource(Render("Yu Gothic", "\u5ddd\u5ddd\u5ddd", 96, true));
            var pipelineNegative = ThroughSource(Render("Times New Roman", "COCO", 96, false, true));
            Console.WriteLine($"SOURCE PIPELINE positive={pipelinePositive.FaceVector?.Brush} negative={pipelineNegative.FaceVector?.Brush}");
            Check(pipelinePositive.FaceVector is { Brush: >= .12 }, "Measured brush must reach FaceVector through SourceStyleMeasurements.");
            Check(pipelineNegative.FaceVector is { Brush: <= .10 }, "Clean high-contrast serif must remain observed low brush through source pipeline.");
            Measure(workload);
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 8; i++) Check(Measure(workload) is { Score: >= .12 }, "Timing samples must measure positive brush evidence.");
            watch.Stop(); allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Console.WriteLine($"BUDGET 8 captions: {watch.Elapsed.TotalMilliseconds:F3}ms, {allocated} allocated bytes, area={workload.Fill.Length}.");
            Check(allocated <= 1_000_000, "Eight brush descriptors must allocate at most 1MB of temporary buffers.");
            Check(watch.Elapsed.TotalMilliseconds <= 100, "Eight brush descriptors must stay within the 100ms per-frame guard.");
            if (Failures.Count != 0) throw new InvalidOperationException(string.Join("\n", Failures));
            Console.WriteLine("PASS: non-Thai brush contract; fixed-scale pressure/roughness, independent of terminal class and serif contrast.");
        }
    }

    private static BrushDescriptor.Observation? Measure(Input input) => BrushDescriptor.Measure(input.Fill,
        input.Skeleton, input.Distance, input.GlyphIds, input.Width, input.Height, input.LetterHeight);

    private static SourceStyleEvidence ThroughSource(Raster raster)
    {
        var pixels = new byte[raster.Fill.Length * 4];
        var labels = new byte[raster.Fill.Length];
        for (int i = 0; i < raster.Fill.Length; i++)
        {
            pixels[i * 4 + 3] = 255;
            if (!raster.Fill[i]) continue;
            labels[i] = 1;
            pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = 255;
        }
        return SourceStyleMeasurements.Measure(pixels, raster.Width, raster.Height, labels);
    }

    private static Input Prepare(Raster raster)
    {
        var distance = Distance(raster.Fill, raster.Width, raster.Height);
        var thin = typeof(SourceStyleMeasurements).GetMethod("Thin", BindingFlags.Static | BindingFlags.NonPublic)!;
        var skeleton = (bool[])thin.Invoke(null, new object[] { raster.Fill, raster.Width, raster.Height, CancellationToken.None })!;
        var ids = new int[raster.Fill.Length]; Array.Fill(ids, -1);
        var queue = new int[ids.Length]; int id = 0;
        for (int seed = 0; seed < ids.Length; seed++)
        {
            if (!raster.Fill[seed] || ids[seed] >= 0) continue;
            int head = 0, tail = 1; queue[0] = seed; ids[seed] = id;
            while (head < tail)
            {
                int at = queue[head++], x = at % raster.Width, y = at / raster.Width;
                for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if ((uint)nx >= raster.Width || (uint)ny >= raster.Height) continue;
                    int next = ny * raster.Width + nx;
                    if (!raster.Fill[next] || ids[next] >= 0) continue;
                    ids[next] = id; queue[tail++] = next;
                }
            }
            id++;
        }
        return new Input(raster.Fill, skeleton, distance, ids, raster.Width, raster.Height, raster.LetterHeight);
    }

    private static double[] Distance(bool[] fill, int width, int height)
        => (double[])typeof(SourceStyleMeasurements).GetMethod("Distance", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { fill, width, height, CancellationToken.None })!;

    private static Raster Render(string family, string text, int size, bool pressure, bool bold = false, bool phases = false)
    {
        const int supersample = 4;
        var fontFamily = new FontFamily(family);
        var face = new Typeface(fontFamily, FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        if (!face.TryGetGlyphTypeface(out var glyph)) throw new InvalidOperationException("Missing control face: " + family);
        foreach (char character in text) if (!glyph.CharacterToGlyphMap.ContainsKey(character))
            throw new InvalidOperationException("Substituted control glyph: " + family + "/" + character);
        var formatted = new FormattedText(text, CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight,
            face, size, Brushes.White, 1);
        var geometry = formatted.BuildGeometry(new Point());
        var bounds = geometry.Bounds;
        const int margin = 12;
        int width = (int)Math.Ceiling(bounds.Width) + margin * 2, height = (int)Math.Ceiling(bounds.Height) + margin * 2;
        int highWidth = width * supersample, highHeight = height * supersample;
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(Brushes.Black, null, new Rect(0, 0, highWidth, highHeight));
            draw.PushTransform(new ScaleTransform(supersample, supersample));
            draw.PushTransform(new TranslateTransform(margin - bounds.X, margin - bounds.Y));
            draw.DrawGeometry(Brushes.White, null, geometry); draw.Pop(); draw.Pop();
        }
        var bitmap = new RenderTargetBitmap(highWidth, highHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
        var bytes = new byte[highWidth * highHeight * 4]; bitmap.CopyPixels(bytes, highWidth * 4, 0);
        var highFill = new bool[highWidth * highHeight];
        for (int at = 0; at < highFill.Length; at++) highFill[at] = bytes[at * 4] >= 128;
        if (pressure)
        {
            var phaseByColumn = new double[highWidth];
            if (phases)
            {
                var centers = new List<double>();
                for (int i = 0; i < text.Length; i++)
                {
                    if (char.IsWhiteSpace(text[i])) continue;
                    var prefix = new FormattedText(text[..i], CultureInfo.GetCultureInfo("ja-JP"),
                        FlowDirection.LeftToRight, face, size, Brushes.White, 1);
                    double advance = glyph.AdvanceWidths[glyph.CharacterToGlyphMap[text[i]]] * size;
                    centers.Add(margin - bounds.X + prefix.WidthIncludingTrailingWhitespace + advance / 2);
                }
                for (int x = 0; x < highWidth; x++)
                {
                    int closest = 0;
                    for (int i = 1; i < centers.Count; i++)
                        if (Math.Abs(x / (double)supersample - centers[i]) < Math.Abs(x / (double)supersample - centers[closest])) closest = i;
                    phaseByColumn[x] = closest * Math.PI / 2;
                }
            }
            var outside = new bool[highFill.Length];
            for (int at = 0; at < outside.Length; at++) outside[at] = !highFill[at];
            var distance = Distance(outside, highWidth, highHeight);
            // Smooth signed-distance dilation changes stroke pressure on the rendered geometry.
            // Supersampling and one final reduction avoid manufacturing staircase roughness.
            for (int y = 0; y < highHeight; y++)
            {
                double t = (y / (double)supersample - margin) / size;
                for (int x = 0; x < highWidth; x++)
                {
                    double radius = size * supersample * .035 * (1 + Math.Sin(t * Math.PI * 2 / .45 + phaseByColumn[x]));
                    int at = y * highWidth + x;
                    if (!highFill[at] && distance[at] <= radius) highFill[at] = true;
                }
            }
        }
        var fill = new bool[width * height];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int ink = 0;
            for (int dy = 0; dy < supersample; dy++) for (int dx = 0; dx < supersample; dx++)
                if (highFill[(y * supersample + dy) * highWidth + x * supersample + dx]) ink++;
            fill[y * width + x] = ink >= supersample * supersample / 2;
        }
        return new Raster(fill, width, height, bounds.Height);
    }

    private static Raster Curves(int size, bool rough)
    {
        const int ss = 4;
        int width = 3 * size + 24, height = size + 24;
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width * ss, height * ss));
            draw.PushTransform(new ScaleTransform(ss, ss));
            for (int copy = 0; copy < 3; copy++)
            {
                var geometry = new StreamGeometry();
                using (var path = geometry.Open())
                {
                    for (int i = 0; i <= 512; i++)
                    {
                        double t = i / 512d;
                        double x = 12 + size * (copy + .3 + .08 * Math.Sin(Math.PI * t)
                            + (rough ? .016 * Math.Sin(2 * Math.PI * 6 * t) : 0));
                        var point = new Point(x, 12 + size * t);
                        if (i == 0) path.BeginFigure(point, false, false); else path.LineTo(point, true, false);
                    }
                }
                draw.DrawGeometry(null, new Pen(Brushes.White, size * .08), geometry);
            }
            draw.Pop();
        }
        var bitmap = new RenderTargetBitmap(width * ss, height * ss, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
        var pixels = new byte[width * height * ss * ss * 4]; bitmap.CopyPixels(pixels, width * ss * 4, 0);
        var fill = new bool[width * height];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int ink = 0;
            for (int dy = 0; dy < ss; dy++) for (int dx = 0; dx < ss; dx++)
                if (pixels[((y * ss + dy) * width * ss + x * ss + dx) * 4] >= 128) ink++;
            fill[y * width + x] = ink >= 8;
        }
        return new Raster(fill, width, height, size);
    }

    private static Raster PointedCaps()
    {
        const int width = 144, height = 124, stemHeight = 100;
        var fill = new bool[width * height];
        for (int copy = 0; copy < 4; copy++)
        for (int y = 12; y < 112; y++)
        {
            double fromEnd = Math.Min(y + .5 - 12, 112 - y - .5);
            double halfWidth = 5 * Math.Min(1, fromEnd / 20);
            double center = 24 + copy * 30;
            for (int x = 0; x < width; x++)
                if (Math.Abs(x + .5 - center) <= halfWidth) fill[y * width + x] = true;
        }
        return new Raster(fill, width, height, stemHeight);
    }

    private static void Check(bool condition, string message) { if (!condition) Failures.Add(message); }
}




