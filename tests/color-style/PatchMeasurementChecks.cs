using System;
using System.Windows.Media;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckPatchMeasurements()
    {
        double? LineWeight(int stroke, bool vertical = false, bool unchanged = false, bool art = false,
            bool cropEdge = false, bool tallArt = false, Color? ink = null, Color? paper = null)
        {
            const int width = 152, height = 152;
            var source = new byte[width * height * 4]; Array.Fill(source, (byte)255);
            if (paper is { } background) for (int i = 0; i < width * height; i++) SetMeasuredPixel(source, i, background);
            var clean = (byte[])source.Clone();
            var line = vertical ? new System.Drawing.Rectangle(20, 10, 40, 120)
                : new System.Drawing.Rectangle(cropEdge ? 0 : 10, 20, 120, tallArt ? 80 : 40);
            for (int glyph = 0; glyph < 4; glyph++)
                for (int along = 0; along < 20; along++)
                    for (int across = 0; across < 20; across++)
                    {
                        if (along >= stroke && across >= stroke) continue;
                        int x = vertical ? line.X + 10 + across : line.X + 2 + glyph * 28 + along;
                        int y = vertical ? line.Y + 2 + glyph * 28 + along : line.Y + 10 + across;
                        SetMeasuredPixel(source, y * width + x, ink ?? Colors.Black);
                        if (unchanged) SetMeasuredPixel(clean, y * width + x, ink ?? Colors.Black);
                    }
            if (art && !vertical)
            {
                for (int y = line.Top; y < line.Top + 6; y++) for (int x = line.Left + 5; x < line.Right - 5; x++)
                    SetMeasuredPixel(source, y * width + x, Colors.Black);
                for (int y = line.Bottom - 8; y < line.Bottom - 2; y++) for (int x = line.Left + 15; x < line.Right - 15; x++)
                    SetMeasuredPixel(source, y * width + x, Colors.Black);
            }
            if (cropEdge)
                for (int y = line.Top; y < line.Bottom; y++) SetMeasuredPixel(source, y * width + line.Left, Colors.Black);
            if (tallArt)
                for (int glyph = 0; glyph < 4; glyph++)
                    for (int y = line.Top + 1; y < line.Top + 61; y++)
                        for (int x = line.Left + 24 + glyph * 28; x < line.Left + 28 + glyph * 28; x++)
                            SetMeasuredPixel(source, y * width + x, Colors.Black);
            var weight = SourceStyleMeasurements.MeasureLineWeight(source, clean, width, height, line, vertical, out var baseInk, characterCount: 4);
            Require(unchanged ? baseInk is null : baseInk == (ink ?? Colors.Black), "The changed lettering cluster supplies base ink independently of polarity.");
            return weight;
        }
        Require(LineWeight(1) is null && LineWeight(2) is null,
            "One- and two-pixel strokes abstain at the measurement resolution limit while retaining base ink.");
        Require(LineWeight(3) is { } regular && Math.Abs(regular - 3d / 20) < .02
            && LineWeight(6) is { } heavy && heavy > regular * 1.7,
            "Thicker dark strokes measure heavier without changing glyph height.");
        Require(LineWeight(3, vertical: true) is { } column && Math.Abs(column - 3d / 20) < .02,
            "Vertical lines use glyph width for their height scale.");
        foreach (var color in new[] { Colors.White, Colors.Cyan, Colors.Yellow })
            Require(LineWeight(3, ink: color, paper: Colors.Black) is { } colored && Math.Abs(colored - 3d / 20) < .02,
                "White and coloured lettering use the same cleaned-patch stroke measurement as dark lettering.");
        Require(LineWeight(3, unchanged: true) is null,
            "Unchanged dark artwork is not evidence removed by cleaning.");
        Require(LineWeight(3, art: true) is { } cleanWeight && LineWeight(3) is { } baseline
            && Math.Abs(cleanWeight - baseline) < .001,
            "Edge-touching and oversized changed artwork cannot change the lettering ridge estimate.");
        Require(LineWeight(3, cropEdge: true) is { } edgeWeight && LineWeight(3) is { } interiorWeight
            && Math.Abs(edgeWeight - interiorWeight) < .001,
            "A line at the crop edge retains interior lettering while discarding edge-connected art.");
        Require(LineWeight(3, tallArt: true) is { } tallWeight && Math.Abs(tallWeight - 3d / 20) < .02,
            "Components much taller than a character cell cannot dominate the line ridge estimate.");
        {
            const int width = 48, height = 48;
            var source = new byte[width * height * 4]; Array.Fill(source, (byte)255);
            var clean = (byte[])source.Clone(); var excluded = new bool[width * height];
            for (int y = 12; y < 32; y++) for (int x = 12; x < 32; x++)
            {
                int i = y * width + x;
                SetMeasuredPixel(source, i, Colors.Black); excluded[i] = true;
            }
            Require(SourceStyleMeasurements.MeasureLineWeight(source, clean, width, height,
                    new System.Drawing.Rectangle(4, 4, 40, 40), false, out var ink, excluded: excluded) is null && ink is null,
                "Excluded neighbouring artwork cannot provide line weight or base ink.");
        }
        var ground = Color.FromRgb(125, 15, 100);
        var outline = Color.FromRgb(245, 90, 170);
        var glow = Color.FromRgb(255, 190, 220);
        (MeasuredRaster Raster, byte[] Clean) Fixture(bool layered, Color? fill = null, int stroke = 8)
        {
            var raster = MeasurementRaster(outline: layered ? 3 : 0, effect: layered ? "glow" : null, stroke: stroke);
            var clean = new byte[raster.Pixels.Length];
            for (int i = 0; i < raster.Labels.Length; i++)
            {
                double alpha = (185d - raster.Pixels[i * 4]) / 185;
                Color source = raster.Labels[i] switch
                {
                    1 => fill ?? Colors.White,
                    2 => outline,
                    4 => BlendMeasured(ground, glow, alpha),
                    _ => ground
                };
                SetMeasuredPixel(raster.Pixels, i, source);
                SetMeasuredPixel(clean, i, ground);
            }
            return (raster, clean);
        }
        var plain = Fixture(false);
        var white = SourceStyleMeasurements.MeasurePatch(plain.Raster.Pixels, plain.Clean, plain.Raster.Width, plain.Raster.Height);
        Require(white?.Fill is { Stops.Length: 1 } && SourceStyleMeasurements.DeltaE(white.Fill.Stops[0], Colors.White) <= 6,
            "Patch difference recovers white lettering on magenta as white, not the ground color.");
        Require(white!.StrokeEm is > 0, "A patch difference core with four glyphs measures stroke weight.");
        (MeasuredRaster Raster, byte[] Clean) Lines(int secondStroke, bool bridge = false, bool subtitle = false)
        {
            const int width = 248, height = 248, spacing = 110;
            var pixels = new byte[width * height * 4]; Array.Fill(pixels, (byte)255);
            var clean = (byte[])pixels.Clone(); var labels = new byte[width * height];
            for (int row = 0; row < 2; row++)
            {
                var original = MeasurementRaster(stroke: row == 0 ? 8 : secondStroke);
                for (int i = 0; i < original.Labels.Length; i++) if (original.Labels[i] == 1)
                {
                    int target = i + row * spacing * width;
                    labels[target] = 1; SetMeasuredPixel(pixels, target, Colors.Black);
                }
            }
            if (bridge) for (int y = 80; y < 142; y++)
            { int i = y * width + 18; labels[i] = 1; SetMeasuredPixel(pixels, i, Colors.Black); }
            if (subtitle) for (int glyph = 0; glyph < 4; glyph++)
                for (int y = 105; y < 113; y++) for (int x = 50 + glyph * 20; x < 53 + glyph * 20; x++)
                { int i = y * width + x; labels[i] = 1; SetMeasuredPixel(pixels, i, Colors.Black); }
            return (new MeasuredRaster(pixels, labels, width, height), clean);
        }
        SourceStyleEvidence ReadLines((MeasuredRaster Raster, byte[] Clean) sample) => SourceStyleMeasurements.Measure(
            sample.Raster.Pixels, sample.Raster.Width, sample.Raster.Height, sample.Raster.Labels,
            rotation: 0, clean: sample.Clean);
        var sameLines = ReadLines(Lines(8));
        Require(sameLines.StrokeEm is { } lineWeight && Math.Abs(lineWeight / white.StrokeEm!.Value - 1) < .05,
            "Two separated patch lines with the same strokes retain the single-line weight.");
        Require(ReadLines(Lines(16)).StrokeEm is null,
            "Patch lines with conflicting stroke weights abstain.");
        Require(ReadLines(Lines(8, bridge: true)).StrokeEm is null,
            "A component bridging patch lines makes their assignment ambiguous.");
        Require(ReadLines(Lines(8, subtitle: true)).StrokeEm is null,
            "An unsupported small adjacent line cannot set the patch weight.");
        var layers = Fixture(true);
        var measured = SourceStyleMeasurements.MeasurePatch(layers.Raster.Pixels, layers.Clean, layers.Raster.Width, layers.Raster.Height);
        Require(measured?.Fill is { Stops.Length: 1 } && SourceStyleMeasurements.DeltaE(measured.Fill.Stops[0], Colors.White) <= 6,
            "Layered patch difference keeps the innermost white fill.");
        Require(measured!.Outlines is { Length: > 0 } && SourceStyleMeasurements.DeltaE(measured.Outlines[0].Color, outline) <= 6,
            "Layered patch difference recovers the surrounding pink outline.");
        Require(measured.Effects is not { Length: > 0 },
            "A faint halo without three visible decay bands cannot establish a glow.");
        var yellowLayers = Fixture(true, Colors.Yellow);
        var yellow = SourceStyleMeasurements.MeasurePatch(yellowLayers.Raster.Pixels, yellowLayers.Clean,
            yellowLayers.Raster.Width, yellowLayers.Raster.Height);
        Require(yellow?.Fill is { Stops.Length: 1 } && SourceStyleMeasurements.DeltaE(yellow.Fill.Stops[0], Colors.Yellow) <= 6
            && yellow.Outlines is { Length: > 0 } && SourceStyleMeasurements.DeltaE(yellow.Outlines[0].Color, outline) <= 6,
            "The inner yellow core is fill and the surrounding pink ring is outline.");
        Require(measured.StrokeEm is > 0 && Math.Abs(measured.StrokeEm.Value / white.StrokeEm!.Value - 1) < .2,
            "Outline and glow do not make the same white glyph strokes bold.");
        SourceStyleEvidence? PatchLines(int secondStroke, bool layered)
        {
            const int width = 248, height = 248, spacing = 110;
            var pixels = new byte[width * height * 4]; var clean = new byte[pixels.Length];
            var support = new bool[width * height];
            for (int i = 0; i < support.Length; i++)
            { SetMeasuredPixel(pixels, i, ground); SetMeasuredPixel(clean, i, ground); }
            for (int row = 0; row < 2; row++)
            {
                var fixture = Fixture(layered, stroke: row == 0 ? 8 : secondStroke).Raster;
                for (int i = 0; i < fixture.Labels.Length; i++)
                {
                    int target = i + row * spacing * width;
                    if (fixture.Labels[i] == 1) support[target] = true;
                    if (fixture.Labels[i] is >= 1 and <= 4)
                        Array.Copy(fixture.Pixels, i * 4, pixels, target * 4, 4);
                }
            }
            return SourceStyleMeasurements.MeasurePatch(pixels, clean, width, height, rotation: 0, support: support);
        }
        var plainLines = PatchLines(8, false);
        var layeredLines = PatchLines(8, true);
        Require(plainLines?.StrokeEm is > 0 && layeredLines?.StrokeEm is > 0
            && Math.Abs(layeredLines.StrokeEm.Value / plainLines.StrokeEm.Value - 1) < .2,
            "Supported patch lines keep fill weight through their surrounding outline and glow.");
        Require(PatchLines(16, true)?.StrokeEm is null,
            "Supported layered patch lines with conflicting stroke widths abstain.");
        var support = Array.ConvertAll(layers.Raster.Labels, label => label == 1);
        var supported = SourceStyleMeasurements.MeasurePatch(layers.Raster.Pixels, layers.Clean,
            layers.Raster.Width, layers.Raster.Height, support: support);
        Require(supported?.Fill is { Stops.Length: 1 }
            && SourceStyleMeasurements.DeltaE(supported.Fill.Stops[0], Colors.White) <= 6
            && supported.Outlines is { Length: > 0 }
            && SourceStyleMeasurements.DeltaE(supported.Outlines[0].Color, outline) <= 6
            && supported.Effects is not { Length: > 0 },
            "Detector support keeps fill and outline without supplying missing visible halo decay.");
        var art = (byte[])layers.Raster.Pixels.Clone();
        for (int y = 101; y < 120; y++) for (int x = 50; x < 195; x++)
            SetMeasuredPixel(art, y * layers.Raster.Width + x, Colors.Yellow);
        var withoutArt = SourceStyleMeasurements.MeasurePatch(art, layers.Clean,
            layers.Raster.Width, layers.Raster.Height, support: support);
        Require(withoutArt?.Fill is { Stops.Length: 1 }
            && SourceStyleMeasurements.DeltaE(withoutArt.Fill.Stops[0], Colors.White) <= 6
            && withoutArt.Outlines is { Length: > 0 }
            && SourceStyleMeasurements.DeltaE(withoutArt.Outlines[0].Color, outline) <= 6,
            "Detached reconstructed-art differences outside detector support cannot override the lettering.");
        Require(SourceStyleMeasurements.MeasurePatch(layers.Raster.Pixels, layers.Clean,
            layers.Raster.Width, layers.Raster.Height, support: new bool[support.Length]) is null,
            "An empty detector support cannot claim patch differences as lettering.");
        Require(SourceStyleMeasurements.MeasurePatch(plain.Clean, plain.Clean, plain.Raster.Width, plain.Raster.Height) is null,
            "An unchanged patch cannot claim lettering or paint.");
        var edgeNoise = (byte[])plain.Raster.Pixels.Clone();
        SetMeasuredPixel(edgeNoise, 0, Colors.White);
        var withoutNoise = SourceStyleMeasurements.MeasurePatch(edgeNoise, plain.Clean, plain.Raster.Width, plain.Raster.Height);
        Require(withoutNoise?.Fill is { Stops.Length: 1 }
            && SourceStyleMeasurements.DeltaE(withoutNoise.Fill.Stops[0], Colors.White) <= 6,
            "An isolated changed edge pixel does not discard otherwise complete lettering.");
        var clipped = (byte[])plain.Raster.Pixels.Clone();
        int glyph = Array.FindIndex(plain.Raster.Labels, label => label == 1);
        for (int i = glyph; i >= 0; i -= plain.Raster.Width) SetMeasuredPixel(clipped, i, Colors.White);
        var remaining = SourceStyleMeasurements.MeasurePatch(clipped, plain.Clean, plain.Raster.Width, plain.Raster.Height);
        Require(remaining?.Fill is { Stops.Length: 1 }
            && SourceStyleMeasurements.DeltaE(remaining.Fill.Stops[0], Colors.White) <= 6
            && remaining.LetterHeight == white.LetterHeight,
            "Only the lettering component connected to the crop edge is discarded; other glyphs remain measurable.");
        var bridged = (byte[])plain.Raster.Pixels.Clone();
        var reconstructed = BlendMeasured(ground, Colors.White, .5);
        Require(SourceStyleMeasurements.DeltaE(reconstructed, ground) is >= 20 and < 40,
            "Reconstructed-art bridge has a lower difference than the lettering core.");
        for (int i = 0; i < plain.Raster.Labels.Length; i++)
            if (plain.Raster.Labels[i] == 0) SetMeasuredPixel(bridged, i, reconstructed);
        var isolated = SourceStyleMeasurements.MeasurePatch(bridged, plain.Clean, plain.Raster.Width, plain.Raster.Height);
        Require(isolated?.Fill is { Stops.Length: 1 }
            && SourceStyleMeasurements.DeltaE(isolated.Fill.Stops[0], Colors.White) <= 6,
            "A lower-contrast reconstruction bridge at the crop edge does not discard the lettering core.");
        var broad = (byte[])plain.Clean.Clone();
        for (int i = 0; i < plain.Raster.Labels.Length; i++) SetMeasuredPixel(broad, i, Colors.White);
        Require(SourceStyleMeasurements.MeasurePatch(broad, plain.Clean, plain.Raster.Width, plain.Raster.Height) is null,
            "A broad changed patch is ambiguous artwork, not lettering ownership.");
        Console.WriteLine("PASS check-measure: cleaned-patch white fill, outline, glow, weight and ambiguous differences.");
    }
}
