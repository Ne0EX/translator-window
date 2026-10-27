using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static class PointedDescriptorChecks
{
    // These controls are frozen before measuring any Thai face. Cap replacements retain the actual
    // thresholded WPF central-stem component between the two edited endpoint neighbourhoods.
    internal static void Run()
    {
        {
            var failures = new List<string>();
            CheckSupport();
            foreach (var sample in new[] { (Family: "Arial", Text: "I I I I"), (Family: "Yu Gothic", Text: "川川川川"),
                (Family: "Times New Roman", Text: "I I I I"), (Family: "Yu Mincho", Text: "工工工工") })
                foreach (int size in new[] { 48, 96 })
                {
                    var actual = RenderFull(sample.Family, sample.Text, size);
                    if (actual.Weight is not > 0 || actual.FaceVector?.Pointed is > .1)
                        failures.Add("A full rendered blunt/serif control cannot acquire positive taper evidence: " + sample.Family + "/" + size);
                }
            foreach (var sample in new[] { (Family: "Arial", Text: "I"), (Family: "Yu Gothic", Text: "川") })
                foreach (int size in new[] { 48, 96 })
                {
                    var stem = RenderedStem(sample.Family, sample.Text, size); int stroke = stem.Stroke;
                    foreach (string cap in new[] { "square", "round", "pointed", "oblique-point", "quadratic-point", "curved-center-point", "bracketed", "flared", "chisel" })
                    {
                        var measured = Control(stem, cap);
                        bool positive = cap is "pointed" or "oblique-point" or "quadratic-point" or "curved-center-point";
                        double? score = measured.FaceVector?.Pointed;
                        bool needsKnown = cap is "square" or "round" || positive;
                        if (measured.Weight is not > .03 || needsKnown && score is null || (positive ? score < .5 : score > .1))
                            failures.Add($"Frozen rendered-control expectation failed: {sample.Family}/{size}/{cap} requires pointed {(positive ? ">= .5" : "<= .1")}, got {score}.");
                        if (cap is "chisel" or "oblique-point" && (measured.FaceVector?.Rounded is > .1 || measured.FaceVector?.Square is > .1))
                            failures.Add("An asymmetric cap must not fabricate round/square evidence: " + sample.Family + "/" + size + "/" + cap);
                    }
                }
            if (failures.Count != 0) throw new Exception(string.Join(Environment.NewLine, failures));
            CheckPreparedCost();
            Console.WriteLine("PASS pointed controls: fixed Latin/Japanese rendered components, two sizes, nine cap anatomies, full glyph context and support guards.");
        }
    }

    private static SourceStyleEvidence RenderFull(string family, string glyphs, int size)
    {
        var face = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        if (!face.TryGetGlyphTypeface(out var resolved)) throw new Exception("Unresolved control face: " + family);
        foreach (char letter in glyphs) if (!char.IsWhiteSpace(letter) && !resolved.CharacterToGlyphMap.ContainsKey(letter))
            throw new Exception("A full control must not use substitute glyphs: " + family);
        var text = new FormattedText(glyphs, CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight, face, size, Brushes.Black, 1);
        Geometry shape = text.BuildGeometry(new Point()); Rect bounds = shape.Bounds;
        int width = (int)Math.Ceiling(bounds.Width) + 12, height = (int)Math.Ceiling(bounds.Height) + 12;
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            draw.PushTransform(new TranslateTransform(6 - bounds.Left, 6 - bounds.Top)); draw.DrawGeometry(Brushes.Black, null, shape);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
        var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0); var labels = new byte[width * height];
        for (int i = 0; i < labels.Length; i++) if (pixels[i * 4] < 128) labels[i] = 1;
        return SourceStyleMeasurements.Measure(pixels, width, height, labels, rotation: 0);
    }

    private sealed record Stem(int Stroke, int Width, int Height, double Center, bool[] Ink);

    private static Stem RenderedStem(string family, string glyph, int size)
    {
        var face = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        if (!face.TryGetGlyphTypeface(out var resolved) || !resolved.CharacterToGlyphMap.ContainsKey(glyph[0]))
            throw new Exception("The rendered control needs its actual installed glyph: " + family);
        var text = new FormattedText(glyph, CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight, face, size, Brushes.Black, 1);
        Geometry shape = text.BuildGeometry(new Point()); Rect bounds = shape.Bounds;
        int width = (int)Math.Ceiling(bounds.Width) + 12, height = (int)Math.Ceiling(bounds.Height) + 12;
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            draw.PushTransform(new TranslateTransform(6 - bounds.Left, 6 - bounds.Top)); draw.DrawGeometry(Brushes.Black, null, shape);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
        var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
        int row = height / 2, bestWidth = 0, seed = -1; double bestOffset = double.PositiveInfinity, center = 0;
        for (int x = 0; x < width;)
        {
            if (pixels[(row * width + x) * 4] >= 128) { x++; continue; }
            int left = x; while (x < width && pixels[(row * width + x) * 4] < 128) x++;
            double offset = Math.Abs((left + x) / 2.0 - width / 2.0);
            if (offset < bestOffset) { bestOffset = offset; bestWidth = x - left; seed = row * width + left; center = (left + x) / 2.0; }
        }
        if (bestWidth < 3) throw new Exception("No supported central rendered stem: " + family);
        var ink = new bool[width * height]; var queue = new int[ink.Length];
        int first = 0, last = 0, minY = row, maxY = row; queue[last++] = seed; ink[seed] = true;
        while (first < last)
        {
            int i = queue[first++], x = i % width, y = i / width; minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                int n = ny * width + nx; if (ink[n] || pixels[n * 4] >= 128) continue;
                ink[n] = true; queue[last++] = n;
            }
        }
        int cropHeight = maxY - minY + 1; var cropped = new bool[width * cropHeight];
        Array.Copy(ink, minY * width, cropped, 0, cropped.Length);
        if (cropHeight <= 4 * bestWidth) throw new Exception("Rendered stem has no untouched middle after cap replacement.");
        return new Stem(bestWidth, width, cropHeight, center, cropped);
    }

    private static SourceStyleEvidence Control(Stem stem, string cap)
    {
        int stroke = stem.Stroke, gap = Math.Max(stroke * 5, stem.Width), width = gap * 4 + 16, height = stem.Height + 16;
        var pixels = new byte[width * height * 4]; Array.Fill(pixels, (byte)255); var labels = new byte[width * height];
        int preserved = 0;
        for (int glyph = 0; glyph < 4; glyph++)
            for (int y = 8; y < height - 8; y++) for (int x = 0; x < width; x++)
            {
                double depth = Math.Min(y + .5 - 8, height - 8 - y - .5) / stroke;
                // Preserve the rendered component's pixel phase. A fractional translation would change
                // a five-pixel trunk into a six-pixel synthetic cap and truncate the intended sharp apex.
                double center = stem.Center + Math.Floor(8 + gap * glyph + gap / 2.0 - stem.Center);
                if (depth >= 2)
                {
                    int sx = (int)Math.Floor(x + .5 - center + stem.Center), sy = y - 8;
                    if (sx < 0 || sx >= stem.Width || !stem.Ink[sy * stem.Width + sx]) continue;
                    preserved++;
                    int original = y * width + x; labels[original] = 1;
                    pixels[original * 4] = pixels[original * 4 + 1] = pixels[original * 4 + 2] = 0;
                    continue;
                }
                double half = .5, offset = 0;
                switch (cap)
                {
                    case "round": half = depth < .5 ? Math.Sqrt(Math.Max(0, .25 - Math.Pow(.5 - depth, 2))) : .5; break;
                    case "pointed": half = Math.Min(.5, depth / 3); break;
                    case "oblique-point": half = Math.Min(.5, depth / 3); offset = .35 * Math.Max(0, 1 - depth / 1.5); break;
                    // Concave quadratic edges open from a sharp apex into a stem-tangent base at1.5 widths.
                    case "quadratic-point": { double u = Math.Min(1, depth / 1.5); half = .5 * (2 * u - u * u); break; }
                    // Keep the existing acute taper's width, but curve its centerline smoothly into the trunk.
                    case "curved-center-point": half = Math.Min(.5, depth / 3); offset = .35 * Math.Pow(Math.Max(0, 1 - depth / 1.5), 2); break;
                    case "bracketed": half = depth < .25 ? 1.25 : depth < 1.25 ? .5 + .75 * Math.Pow(1.25 - depth, 2) : .5; break;
                    case "flared": half = Math.Max(.5, 1.25 - depth * .75); break;
                }
                if (cap == "chisel" && depth < 1.5 * ((x + .5 - center) / stroke + .5)) continue;
                if (Math.Abs((x + .5 - center) / stroke - offset) > half) continue;
                int i = y * width + x; labels[i] = 1; pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = 0;
            }
        if (preserved == 0) throw new Exception("Cap edits must retain actual rendered trunk pixels.");
        return SourceStyleMeasurements.Measure(pixels, width, height, labels, rotation: 0);
    }

    private static void CheckSupport()
    {
        const int width = 48, height = 64, stroke = 8;
        var fill = new bool[width * height]; var ids = new int[fill.Length];
        for (int y = 8; y < 56; y++) for (int x = 16; x < 24; x++) { fill[y * width + x] = true; ids[y * width + x] = 1; }
        var path = new int[25]; var lengths = new double[25];
        for (int i = 0; i < path.Length; i++) { path[i] = (12 + i) * width + 20; lengths[i] = i; }
        double? full = PointedTerminalMeasurements.Measure(fill, ids, width, height, path, lengths, path.Length, stroke);
        double? shortPath = PointedTerminalMeasurements.Measure(fill, ids, width, height, path, lengths, 3, stroke);
        if (full != 0 || shortPath is not null) throw new Exception("Literal square requires supported zero; incomplete prefix requires Unknown.");
        // A foreign component occupying every contour slice cannot supply evidence for this endpoint.
        for (int i = 0; i < ids.Length; i++) if (fill[i]) ids[i] = 2;
        ids[path[0]] = 1;
        if (PointedTerminalMeasurements.Measure(fill, ids, width, height, path, lengths, path.Length, stroke) is not null)
            throw new Exception("Disconnected neighbour must not supply a contour profile.");
        Console.WriteLine("SUPPORT square=0, short prefix=Unknown, foreign component=Unknown");
    }

    private static void CheckPreparedCost()
    {
        const int width = 80, height = 100, stroke = 16, endpointsPerFrame = 8 * 8, frames = 200;
        var fill = new bool[width * height]; var ids = new int[fill.Length];
        for (int y = 8; y < 92; y++) for (int x = 0; x < width; x++)
            if (Math.Abs(x + .5 - 32.5) <= Math.Min(8, (y + .5 - 8) / 3))
            { fill[y * width + x] = true; ids[y * width + x] = 1; }
        var path = new int[41]; var lengths = new double[41];
        for (int i = 0; i < path.Length; i++) { path[i] = (8 + i) * width + 32; lengths[i] = i; }
        double Read() => PointedTerminalMeasurements.Measure(fill, ids, width, height, path, lengths, path.Length, stroke) ?? -1;
        if (Read() != 1) throw new Exception("The prepared benchmark must exercise a literal supported sharp tip.");
        for (int warm = 0; warm < endpointsPerFrame * 16; warm++) _ = Read();
        var timer = new Stopwatch(); long before = GC.GetAllocatedBytesForCurrentThread(); double sum = 0;
        timer.Start();
        for (int frame = 0; frame < frames; frame++) for (int endpoint = 0; endpoint < endpointsPerFrame; endpoint++) sum += Read();
        timer.Stop(); long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        double milliseconds = timer.Elapsed.TotalMilliseconds / frames;
        if (sum != frames * endpointsPerFrame || bytes != 0 || milliseconds > 5)
            throw new Exception($"Prepared pointed work exceeded its gate: sum={sum}, {milliseconds:F3}ms/frame (limit5), {bytes} allocated bytes (limit0).");
        Console.WriteLine($"POINTED timing: {endpointsPerFrame} prepared endpoints/frame, {milliseconds:F3}ms/frame <=5, {bytes} hot-loop allocated bytes.");
    }
}
