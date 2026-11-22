using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static class FaceVectorChecks
{
    internal static readonly string[] Probes = {
        "กขฃคฅฆงจฉชซฌญฎฏฐฑฒณดตถทธนบปผฝพฟภมยรลวศษสหฬอฮ",
        "อะอาอิอีอึอือุอูเอแอโอใอไออำฤฦๅ",
        "ก็ก่ำ กิ้ กี๊ กึ๋ กื๋ กุ่ กู้ กั๋ ก์",
        "ๆฯ ่ ้ ๊ ๋ ์ ํ ๎ ฿ .,!?:;…“”‘’()-~",
        "๐๑๒๓๔๕๖๗๘๙ 0123456789",
        "Ryu Hidari ABCabc"
    };
    internal static (FaceVector Vector, double MarkHeightPerEm, double? StrokeEm) Measure(Typeface typeface, string[]? probes = null, int[]? sizes = null)
    {
        var values = new List<FaceVector>(); var strokes = new List<double>(); double markHeight = 0, widthSum = 0; int widths = 0;
        foreach (int size in sizes ?? new[] { 48, 96 }) foreach (string probe in probes ?? Probes)
        {
            var crops = new List<FaceVector>(); var cropStrokes = new List<double>();
            var text = new FormattedText(probe, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                typeface, size, Brushes.Black, 1);
            Geometry geometry = text.BuildGeometry(new Point());
            Rect bounds = geometry.Bounds;
            markHeight = Math.Max(markHeight, bounds.Height / size);
            widthSum += text.WidthIncludingTrailingWhitespace / (size * StringInfo.ParseCombiningCharacters(probe).Length); widths++;
            int width = (int)Math.Ceiling(bounds.Width) + 12, height = (int)Math.Ceiling(bounds.Height) + 12;
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
                drawing.PushTransform(new TranslateTransform(6 - bounds.Left, 6 - bounds.Top));
                drawing.DrawGeometry(Brushes.Black, null, geometry); drawing.Pop();
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
            var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
            var columns = new bool[width];
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) if (pixels[(y * width + x) * 4] < 128) columns[x] = true;
            int maximum = Math.Min(width, SourceStyleCache.MaxRegionPixels / height - 12);
            for (int left = 0; left < width;)
            {
                int right = Math.Min(width, left + maximum);
                if (right != width) { while (right > left + maximum / 2 && columns[right]) right--; }
                if (right <= left) throw new InvalidOperationException("A probe glyph cannot fit the bounded measurement crop.");
                int cropWidth = right - left + 12;
                var crop = new byte[cropWidth * height * 4]; Array.Fill(crop, (byte)255);
                var labels = new byte[cropWidth * height]; var strokeLabels = new byte[cropWidth * height];
                for (int y = 0; y < height; y++) for (int x = left; x < right; x++)
                {
                    int source = (y * width + x) * 4, target = (y * cropWidth + x - left + 6) * 4;
                    crop[target] = pixels[source]; crop[target + 1] = pixels[source + 1]; crop[target + 2] = pixels[source + 2];
                    if (pixels[source] < 128) labels[target / 4] = 1;
                    if (pixels[source] < 250) strokeLabels[target / 4] = 1;
                }
                var evidence = SourceStyleMeasurements.Measure(crop, cropWidth, height, labels);
                var vector = FaceVector.FromEvidence(evidence);
                if (vector.Weight is not null) crops.Add(vector);
                if (SourceStyleMeasurements.Measure(crop, cropWidth, height, strokeLabels).StrokeEm is { } stroke) cropStrokes.Add(stroke);
                left = right;
            }
            // A wider face needs more bounded crops, but each fixed probe/size remains one equal observation.
            values.Add(MeanVectors(crops));
            if (cropStrokes.Count > 0) strokes.Add(cropStrokes.Average());
        }
        if (!values.Any(value => value.Weight is not null)) throw new InvalidOperationException("No measured glyph groups in the six probes.");
        return (MeanVectors(values) with { Width = Math.Clamp(widthSum / widths, 0, 1) }, markHeight, strokes.Count == 0 ? null : strokes.Average());
    }

    private static FaceVector MeanVectors(IReadOnlyList<FaceVector> values)
    {
        double? Mean(Func<FaceVector, double?> selector)
        {
            double sum = 0; int count = 0;
            foreach (var value in values) if (selector(value) is { } number) { sum += number; count++; }
            return count == 0 ? null : sum / count;
        }
        return new FaceVector(Mean(value => value.Weight), Mean(value => value.Contrast), Mean(value => value.Rounded),
            Mean(value => value.Pointed), Mean(value => value.Square), Mean(value => value.Brush), Mean(value => value.Slant),
            Mean(value => value.Width), Mean(value => value.Irregularity));
    }

    internal static void Write(string path)
    {
        CheckGeometryDescriptors();
        JsonObject manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        foreach (var node in manifest["faces"]!.AsArray())
        {
            var face = node!.AsObject(); string family = face["family"]!.GetValue<string>(); int weight = face["weight"]!.GetValue<int>();
            var typeface = new Typeface(ThaiFonts.Family(family), FontStyles.Normal, FontWeight.FromOpenTypeWeight(weight), FontStretches.Normal);
            string expectedPath = Path.GetFullPath(Path.Combine(ThaiFonts.BundleDirectory, face["file"]!.GetValue<string>()));
            if (!typeface.TryGetGlyphTypeface(out var glyph) || !ThaiFonts.IsBundleGlyph(family, glyph)
                || !Path.GetFullPath(glyph.FontUri.LocalPath).Equals(expectedPath, StringComparison.OrdinalIgnoreCase)
                || glyph.Weight.ToOpenTypeWeight() != weight)
                throw new InvalidOperationException($"Substitute: {family}/{weight}, expected {expectedPath}.");
            var measured = Measure(typeface);
            face["measuredVector"] = JsonSerializer.SerializeToNode(measured.Vector, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            face["markHeightPerEm"] = measured.MarkHeightPerEm;
            double stroke = measured.StrokeEm ?? throw new InvalidOperationException($"No accepted stroke measurements: {family}/{weight}.");
            face["strokeEm"] = stroke;
            if (weight <= 300) face["minimumPixelSize"] = Math.Ceiling(1 / stroke);
            Console.WriteLine($"{family} {weight}: {JsonSerializer.Serialize(measured.Vector)} mark={measured.MarkHeightPerEm:F6}");
        }
        var japanese = new Dictionary<(string Family, int Weight), double>();
        string[] japaneseProbe = { "\u6625\u590f\u79cb\u51ac\u5c71\u5ddd\u8349\u6728\u5929\u5730\u81ea\u7136" };
        foreach (string family in new[] { "Yu Gothic UI", "Yu Mincho" })
            foreach (int weight in family == "Yu Gothic UI" ? new[] { 300, 400, 700 } : new[] { 300, 400, 600 })
            {
                var typeface = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeight.FromOpenTypeWeight(weight), FontStretches.Normal);
                if (!typeface.TryGetGlyphTypeface(out var glyph) || !glyph.FamilyNames.Values.Contains(family) || glyph.Weight.ToOpenTypeWeight() != weight)
                    throw new InvalidOperationException($"Japanese calibration face unavailable: {family}/{weight}.");
                japanese[(family, weight)] = Measure(typeface, japaneseProbe, new[] { 24, 48, 96 }).StrokeEm
                    ?? throw new InvalidOperationException($"No accepted Japanese stroke measurements: {family}/{weight}.");
            }
        double light = (japanese[("Yu Gothic UI", 300)] + japanese[("Yu Mincho", 300)]) / 2;
        double regular = (japanese[("Yu Gothic UI", 400)] + japanese[("Yu Mincho", 400)]) / 2;
        double bold = (japanese[("Yu Gothic UI", 700)] + japanese[("Yu Mincho", 600)]) / 2;
        if (!(light < regular && regular < bold)) throw new InvalidOperationException("Japanese calibration weights are not ordered.");
        var ratios = new List<double>();
        foreach (var (thai, ja, weights) in new[] { ("Kanit", "Yu Gothic UI", new[] { 300, 400, 700 }), ("Trirong", "Yu Mincho", new[] { 300, 400 }) })
            foreach (int weight in weights)
            {
                var face = manifest["faces"]!.AsArray().Single(node => node!["family"]!.GetValue<string>() == thai && node["weight"]!.GetValue<int>() == weight)!;
                ratios.Add(face["strokeEm"]!.GetValue<double>() / japanese[(ja, weight)]);
            }
        ratios.Sort();
        manifest["weightCalibration"] = new JsonObject {
            ["light"] = light, ["regular"] = regular, ["bold"] = bold,
            ["thinBelow"] = light / 1.25, ["lightRegular"] = Math.Sqrt(light * regular),
            ["regularBold"] = Math.Sqrt(regular * bold), ["blackAbove"] = bold * 1.25,
            ["crossScriptFactor"] = ratios[ratios.Count / 2],
            ["japaneseProbe"] = japaneseProbe[0], ["sizes"] = new JsonArray(24, 48, 96),
            ["japanese"] = new JsonArray(japanese.Select(pair => (JsonNode?)new JsonObject {
                ["family"] = pair.Key.Family, ["weight"] = pair.Key.Weight, ["strokeEm"] = pair.Value }).ToArray()),
            ["pairs"] = "Kanit/Yu Gothic UI 300,400,700; Trirong/Yu Mincho 300,400"
        };
        manifest["measurementStatus"] = "Measured by T19 check-match: WPF 48/96px, six fixed probes";
        manifest["bodyWeight"] = Measure(new Typeface(new FontFamily("Leelawadee UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal)).Vector.Weight;
        manifest["vectorMeasurement"] = new JsonObject {
            ["method"] = "SourceStyleMeasurements-v7-contour-taper-interior-strokes", ["sizes"] = new JsonArray(48, 96),
            ["aggregation"] = "mean of bounded crops within each probe/size, then equal mean of the twelve probe/size cases; unknown channels stay unknown",
            ["probes"] = new JsonArray(Probes.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["contrast"] = "clamp(1 - 1 / max(1, p90/p10), 0, 1)",
            ["terminals"] = "rounded/square retain supported local cap incidence; categorical rendering terminals are unchanged; independent coordinates need not sum to one",
            ["pointed"] = "fraction of at least 8 supported same-component end contours with acute converging edges and local-normal taper over 2 stroke widths; flares and cuts are rejected; insufficient support remains unknown",
            ["brush"] = "interior width residual after a shared direction-contrast model with per-chain baselines, combined with fixed-scale edge roughness; excludes 2-width true terminals; both components must be observed",
            ["irregularity"] = "clamp(stroke-width CV + grouped glyph-height CV + grouped baseline CV, 0, 1)"
        };
        File.WriteAllText(path, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n");
        foreach (string family in new[] { "Yu Mincho", "Yu Gothic", "Meiryo" })
            foreach (var weight in new[] { FontWeights.Normal, FontWeights.Bold })
            {
                Console.WriteLine($"SOURCE {family} {weight}: {JsonSerializer.Serialize(Measure(new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal), new[] { "春夏秋冬山川草木天地自然" }).Vector)}");
            }
    }

    internal static void Run()
    {
        CheckGeometryDescriptors();
        Require(FaceVector.NormalizeContrast(4) == .75 && FaceVector.NormalizeIrregularity(.25) == .25,
            "The shared normalizers retain literal contrast=.75 and irregularity=.25; no default return can pass.");
        var unknown = FaceVector.FromEvidence(SourceStyleEvidence.Unknown);
        Require(unknown.Weight is null && unknown.Contrast is null && !unknown.HasTerminalEvidence && unknown.Irregularity is null,
            "Unknown evidence cannot become zero-valued measured features.");
        var categorical = FaceVector.FromEvidence(new SourceStyleEvidence(Terminals: Terminal.Pointed));
        Require(categorical.Rounded is null && categorical.Pointed is null && categorical.Square is null && categorical.Brush is null,
            "A legacy rendering category cannot manufacture continuous descriptors or imply absent brush pressure.");
        var equal = new FaceVector(.2, .3, .4, .1, .2, .3, .1, .5, .2);
        Require(equal == new FaceVector(.2, .3, .4, .1, .2, .3, .1, .5, .2)
            && equal.GetHashCode() == new FaceVector(.2, .3, .4, .1, .2, .3, .1, .5, .2).GetHashCode(),
            "Face vectors compare scalar values, including when region evidence is recreated.");
        var groups = new Dictionary<string, List<FaceVector>>();
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(ThaiFonts.BundleDirectory, "manifest.json")));
        var faces = document.RootElement.GetProperty("faces").EnumerateArray().ToArray();
        Require(faces.Length == 21, "Twenty-one face vectors must be measured.");
        foreach (var face in faces)
        {
            string family = face.GetProperty("family").GetString()!; int weight = face.GetProperty("weight").GetInt32();
            var typeface = new Typeface(ThaiFonts.Family(family), FontStyles.Normal, FontWeight.FromOpenTypeWeight(weight), FontStretches.Normal);
            var measured = Measure(typeface);
            Require(measured.StrokeEm is { } stroke && Math.Abs(stroke / face.GetProperty("strokeEm").GetDouble() - 1) <= .02,
                $"{family}/{weight}: strokeEm reproduces within 2%.");
            var saved = JsonSerializer.Deserialize<FaceVector>(face.GetProperty("measuredVector").GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            double?[] actual = Channels(measured.Vector), expected = Channels(saved);
            for (int i = 0; i < actual.Length; i++)
                Require(actual[i] is { } number && double.IsFinite(number) && number >= 0 && number <= 1
                    && expected[i] is { } previous && Math.Abs(number - previous) <= 1e-10,
                    $"{family}/{weight}: measured channel {i} is known, bounded and reproduces its manifest value within 1e-10.");
            Require(measured.Vector.Weight is > .05 && measured.Vector.Width is > .1 && measured.MarkHeightPerEm is > .5 and < 2
                && Math.Abs(measured.MarkHeightPerEm - face.GetProperty("markHeightPerEm").GetDouble()) <= 1e-10,
                $"{family}/{weight}: non-default weight, advance and marked height reproduce from the six probes.");
            if (!groups.TryGetValue(family, out var vectors)) groups[family] = vectors = new List<FaceVector>();
            vectors.Add(measured.Vector);
            Console.WriteLine($"FACE {family}/{weight}: {JsonSerializer.Serialize(measured.Vector)} markHeightPerEm={measured.MarkHeightPerEm:F6}");
        }
        var calibration = document.RootElement.GetProperty("weightCalibration");
        var japaneseValues = new Dictionary<(string Family, int Weight), double>();
        foreach (var sample in calibration.GetProperty("japanese").EnumerateArray())
        {
            string family = sample.GetProperty("family").GetString()!; int weight = sample.GetProperty("weight").GetInt32();
            var typeface = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeight.FromOpenTypeWeight(weight), FontStretches.Normal);
            Require(typeface.TryGetGlyphTypeface(out var glyph) && glyph.FamilyNames.Values.Contains(family)
                && glyph.Weight.ToOpenTypeWeight() == weight, $"Exact Japanese calibration face {family}/{weight} must exist.");
            double value = Measure(typeface, new[] { calibration.GetProperty("japaneseProbe").GetString()! }, new[] { 24, 48, 96 }).StrokeEm
                ?? throw new InvalidOperationException($"No accepted Japanese stroke measurements: {family}/{weight}.");
            Require(Math.Abs(value / sample.GetProperty("strokeEm").GetDouble() - 1) <= .02,
                $"{family}/{weight}: Japanese strokeEm reproduces within 2%.");
            japaneseValues.Add((family, weight), value);
        }
        Require(japaneseValues.Count == 6, "Six Japanese calibration weights must reproduce.");
        double light = (japaneseValues[("Yu Gothic UI", 300)] + japaneseValues[("Yu Mincho", 300)]) / 2;
        double regular = (japaneseValues[("Yu Gothic UI", 400)] + japaneseValues[("Yu Mincho", 400)]) / 2;
        double bold = (japaneseValues[("Yu Gothic UI", 700)] + japaneseValues[("Yu Mincho", 600)]) / 2;
        foreach (var (name, value) in new[] { ("thinBelow", light / 1.25), ("lightRegular", Math.Sqrt(light * regular)),
            ("regularBold", Math.Sqrt(regular * bold)), ("blackAbove", bold * 1.25) })
            Require(Math.Abs(value / calibration.GetProperty(name).GetDouble() - 1) <= .02, $"{name} reproduces within 2%.");
        var ratios = new List<double>();
        foreach (var (thai, ja, weights) in new[] { ("Kanit", "Yu Gothic UI", new[] { 300, 400, 700 }), ("Trirong", "Yu Mincho", new[] { 300, 400 }) })
            foreach (int weight in weights)
            {
                var face = faces.Single(item => item.GetProperty("family").GetString() == thai && item.GetProperty("weight").GetInt32() == weight);
                ratios.Add(face.GetProperty("strokeEm").GetDouble() / japaneseValues[(ja, weight)]);
            }
        ratios.Sort();
        Require(Math.Abs(ratios[ratios.Count / 2] / calibration.GetProperty("crossScriptFactor").GetDouble() - 1) <= .02,
            "Equal-weight cross-script factor reproduces within 2%.");
        double Mean(string family, Func<FaceVector, double?> value) => groups[family].Average(item => value(item)!.Value);
        var priorFailures = new List<string>();
        void Prior(bool condition, string message)
        {
            Console.WriteLine((condition ? "PASS prior: " : "FAIL prior: ") + message);
            if (!condition) priorFailures.Add(message);
        }
        Prior(Mean("Trirong", value => value.Contrast) > Mean("Kanit", value => value.Contrast)
            && Mean("Fahkwang", value => value.Contrast) > Mean("Kanit", value => value.Contrast),
            "Measured family contrast: Trirong and Fahkwang exceed Kanit.");
        Prior(Mean("Mitr", value => value.Rounded) > Mean("Chakra Petch", value => value.Rounded),
            "Measured family terminal shape: Mitr is rounder than Chakra Petch.");
        Require(priorFailures.Count == 0, string.Join("\n", priorFailures));
        Console.WriteLine("PASS check-match vectors: all 21 reproduce at 48/96px; contrast/rounded priors; all pointed/brush values reported without ranking.");
    }

    private static double?[] Channels(FaceVector value) => new[] { value.Weight, value.Contrast, value.Rounded, value.Pointed,
        value.Square, value.Brush, value.Slant, value.Width, value.Irregularity };
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    internal static void CheckGeometryDescriptors()
    {
        PointedDescriptorChecks.Run();
        BrushDescriptorChecks.Run();
        TerminalJunctionChecks.Run();
        {
            var a = new FaceVector(.2, .4, null, null, null, null, null, null, null);
            var b = new FaceVector(.4, null, null, null, null, null, null, null, null);
            var c = new FaceVector(.8, .8, null, null, null, null, null, null, null);
            var measured = MeanVectors(new[] { MeanVectors(new[] { a, b }), MeanVectors(new[] { c }) });
            Require(Math.Abs(measured.Weight!.Value - .55) < 1e-12 && Math.Abs(measured.Contrast!.Value - .6) < 1e-12
                && !measured.HasTerminalEvidence && measured.Irregularity is null,
                "Two fixed probes contribute equally despite 2 versus 1 crops: literal weight=.55, contrast=.6, unknown shapes remain unknown.");
        }
        {
            const int width = 64, height = 144;
            var fill = new bool[width * height];
            for (int y = 20; y < 120; y++) for (int x = 26; x < 38; x++) fill[y * width + x] = true;
            var path = new int[73]; var lengths = new double[73];
            for (int i = 0; i < path.Length; i++) { path[i] = (25 + i) * width + 31; lengths[i] = i; }
            var full = SourceStyleMeasurements.CurvedTerminal(fill, width, height, path, lengths, path.Length, 12, out bool fullSupported);
            var prefix = SourceStyleMeasurements.CurvedTerminal(fill, width, height, path, lengths, 9, 12, out bool prefixSupported);
            Require(full == Terminal.Square && fullSupported,
                "A literal 12px square-ended bar with a fully observed centerline yields Square, not default evidence.");
            Require(prefix is null && !prefixSupported,
                "The same bar with only an 8px observed centerline abstains instead of extrapolating beyond a junction.");
            for (int i = 0; i < path.Length; i++) path[i] = (60 + i) * width + 31;
            var missingCap = SourceStyleMeasurements.CurvedTerminal(fill, width, height, path, lengths, path.Length, 12, out bool capSupported);
            Require(missingCap is null && !capSupported,
                "A purported endpoint still inside the stroke at the outward search cap cannot supply a terminal profile.");
        }
        foreach (var terminal in new[] { Terminal.Square, Terminal.Rounded, Terminal.Pointed, Terminal.Brush })
        {
            const int width = 248, height = 140;
            var pixels = new byte[width * height * 4]; Array.Fill(pixels, (byte)255); var labels = new byte[width * height];
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            {
                bool inside = false;
                for (int glyph = 0; glyph < 4 && !inside; glyph++)
                {
                    double dx = x + .5 - (36 + glyph * 54), py = y + .5;
                    if (Math.Abs(dx) >= 6 || py < 20 || py >= 120) continue;
                    inside = terminal switch {
                        Terminal.Square => true,
                        Terminal.Rounded => py >= 26 && py <= 114 || dx * dx + Math.Pow(py - (py < 26 ? 26 : 114), 2) <= 36,
                        Terminal.Pointed => Math.Abs(dx) <= Math.Min(6, Math.Min(py - 20, 120 - py) / 4),
                        _ => py >= 20 + (dx + 6) * 1.5 && py <= 120 - (dx + 6) * 1.5
                    };
                }
                if (!inside) continue;
                int i = y * width + x; labels[i] = 1; pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = 0;
            }
            var result = SourceStyleMeasurements.Measure(pixels, width, height, labels, rotation: 0);
            var vector = result.FaceVector!;
            Require(result.Terminals == terminal, $"Eight literal {terminal} endpoints retain their rendering category.");
            if (terminal == Terminal.Brush)
                Require(vector.Brush == 0, "An oblique terminal cut has a constant-width interior: observed brush pressure/roughness=0.");
            else
            {
                double? value = terminal switch { Terminal.Rounded => vector.Rounded, Terminal.Pointed => vector.Pointed,
                    _ => vector.Square };
                Require(value == 1, $"Eight literal {terminal} endpoints have measured {terminal}=1, got {value}.");
            }
        }
        {
            const int width = 440, height = 140;
            var pixels = new byte[width * height * 4]; Array.Fill(pixels, (byte)255); var labels = new byte[width * height];
            for (int glyph = 0; glyph < 8; glyph++)
                for (int y = glyph < 4 ? 20 : 60; y < (glyph < 4 ? 120 : 80); y++)
                    for (int x = 20 + glyph * 54; x < 32 + glyph * 54; x++)
                    { int i = y * width + x; labels[i] = 1; pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = 0; }
            var measured = SourceStyleMeasurements.Measure(pixels, width, height, labels, rotation: 0);
            Require(measured.Weight is > .1 && measured.Terminals is null,
                "Eight supported long-bar tips plus eight unsupported short-bar tips leave the 60% categorical vote Unknown.");
            Require(measured.FaceVector is { Square: 1, Rounded: 0, Pointed: 0, Brush: 0 },
                "Unsupported profiles cannot dilute eight measured square tips: continuous Square=1, other shapes=0.");
        }
        foreach (int glyphCount in new[] { 2, 4 })
        {
            const int width = 248, height = 128;
            var pixels = new byte[width * height * 4]; Array.Fill(pixels, (byte)255); var labels = new byte[width * height];
            for (int glyph = 0; glyph < glyphCount; glyph++)
            {
                int offset = glyph % 2 * 10;
                foreach (var interval in new[] { (Top: 18, Bottom: 26), (Top: 30, Bottom: 78) })
                    for (int y = interval.Top + offset; y < interval.Bottom + offset; y++) for (int x = 20 + glyph * 54; x < 28 + glyph * 54; x++)
                    { int i = y * width + x; labels[i] = 1; pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = 0; }
            }
            var measured = SourceStyleMeasurements.Measure(pixels, width, height, labels, rotation: 0);
            Require(measured.Weight is > .1, "The detached-mark fixture contains measured 8px strokes, not empty/default evidence.");
            Require(glyphCount == 2 ? measured.Irregularity is null : measured.Irregularity is { } variation && Math.Abs(variation - 1d / 12) < .000001,
                $"{glyphCount} grouped glyphs: two groups abstain; four 60px groups with alternating 10px baseline offsets have literal CV=1/12, got {measured.Irregularity}.");
        }
        Console.WriteLine("PASS check-match geometry: rendering categories and independent descriptors; grouped detached marks and insufficient-group abstention.");
    }

}
