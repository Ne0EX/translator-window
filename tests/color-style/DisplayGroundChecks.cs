using System;
using System.Linq;
using System.Threading;
using System.Windows.Media;
using Tsuzuki.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    // Heavy white title lettering with a coloured rim on a coloured plate inside a white page. The delivered patch is a
    // pale wash (an inpainter that only saw the page around the plate) and the reading-axis hint says vertical.
    private static void CheckDisplayGround()
    {
        const int width = 320, height = 200;
        var page = Color.FromRgb(255, 255, 255);
        var plateColour = Color.FromRgb(230, 135, 127);
        var rim = Color.FromRgb(220, 84, 72);
        var frameColour = Color.FromRgb(120, 50, 45);
        var stems = Enumerable.Range(0, 2).SelectMany(row => Enumerable.Range(0, 4).SelectMany(column =>
        {
            int x = 72 + column * 46, y = 58 + row * 50;
            return new[] { new Rectangle(x, y, 8, 34), new Rectangle(x + 24, y, 8, 34), new Rectangle(x, y + 13, 32, 8) };
        })).ToArray();
        var source = new Rectangle(66, 52, 196, 92);
        var lettering = Rectangle.Inflate(source, 16, 16);
        var others = new[] { new Rectangle(8, 8, 40, 14) };
        var boxes = others.Append(source).ToArray();
        byte[] Frame(bool flatPlate)
        {
            var pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    bool frame = x is >= 36 and < 284 && y is >= 26 and < 174;
                    bool plate = x is >= 40 and < 280 && y is >= 30 and < 170;
                    // Without a flat plate the ground is textured art: no closed container and no flat eraser ground.
                    var ground = flatPlate ? plateColour : Color.FromRgb((byte)(200 + (x * 7 + y * 13) % 50), (byte)(90 + (x * 11) % 70), (byte)(100 + (y * 5) % 60));
                    SetMeasuredPixel(pixels, y * width + x, plate ? ground : frame ? frameColour : page);
                }
            void Fill(Rectangle area, Color colour)
            {
                for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++) SetMeasuredPixel(pixels, y * width + x, colour);
            }
            foreach (var stem in stems) Fill(Rectangle.Inflate(stem, 3, 3), rim);
            foreach (var stem in stems) Fill(stem, page);
            return pixels;
        }
        (Rectangle Bounds, byte[] Bgra) Patch(Func<int, int, Color> colour)
        {
            var bgra = new byte[lettering.Width * lettering.Height * 4];
            for (int y = 0; y < lettering.Height; y++)
                for (int x = 0; x < lettering.Width; x++) SetMeasuredPixel(bgra, y * lettering.Width + x, colour(lettering.X + x, lettering.Y + y));
            return (lettering, bgra);
        }
        SourceStyleEvidence? Measure(byte[] pixels, (Rectangle Bounds, byte[] Bgra) ground, bool vertical = true)
        {
            var crop = Rectangle.Intersect(ground.Bounds, Rectangle.Inflate(lettering, 6, 6));
            var original = new byte[crop.Width * crop.Height * 4];
            for (int y = 0; y < crop.Height; y++)
                Array.Copy(pixels, ((crop.Y + y) * width + crop.X) * 4, original, y * crop.Width * 4, crop.Width * 4);
            var box = source; box.Offset(-crop.X, -crop.Y);
            return SourceStyleMeasurements.MeasureDisplayTraits(original, ground.Bgra, crop.Width, crop.Height, box,
                vertical, default, new bool[crop.Width * crop.Height], 8, null, null, true, false);
        }
        var pale = Patch((_, y) => Color.FromRgb(237, (byte)Math.Min(255, 201 + Math.Max(0, 60 - y) / 2), 193));

        var flat = Frame(flatPlate: true);
        // Close to the plate, but a shade nearer to the rim, as a painted patch is.
        var shade = Patch((x, y) => { int at = (y * width + x) * 4; return x is >= 40 and < 280 && y is >= 30 and < 170 ? Color.FromRgb(224, 96, 85) : Color.FromRgb(flat[at + 2], flat[at + 1], flat[at]); });
        Require(Measure(flat, shade, vertical: false)?.Outline is null
            && SourceStyleMeasurements.DisplayGround(flat, width, height, source, lettering, boxes, shade, _ => true, CancellationToken.None) is { } exact
            && Measure(flat, exact, vertical: false)?.Outline is { } found && SourceStyleMeasurements.DeltaE(found, rim) <= 10,
            "A rim that a painted patch hides is measured on the container's own ground.");
        var ground = SourceStyleMeasurements.DisplayGround(flat, width, height, source, lettering, boxes, pale, _ => true, CancellationToken.None);
        var heavy = Measure(flat, ground ?? pale);
        Require(heavy?.WeightClass is WeightClass.Bold or WeightClass.Black,
            $"Heavy rimmed title lettering measures heavy on its container ground despite a vertical hint: {heavy?.StrokeEm} {heavy?.WeightClass} "
                + string.Join(',', heavy?.UnknownReasons ?? Array.Empty<string>()));
        Require(ground is { } container && !ReferenceEquals(container.Bgra, pale.Bgra),
            "A pale patch that changes the plate around the lettering is not the clean ground.");

        var textured = Frame(flatPlate: false);
        var faithful = Patch((x, y) => { int at = (y * width + x) * 4; return Color.FromRgb(textured[at + 2], textured[at + 1], textured[at]); });
        Require(SourceStyleMeasurements.DisplayGround(textured, width, height, source, lettering, boxes, faithful, _ => true, CancellationToken.None) is { } same
            && ReferenceEquals(same.Bgra, faithful.Bgra),
            "On art a delivered patch that reproduces the source outside every lettering box is the measurement ground.");
        Require(SourceStyleMeasurements.DisplayGround(textured, width, height, source, lettering, boxes, pale, _ => true, CancellationToken.None) is null
            && LetteringEraser.Erase(textured, width, height, lettering, CancellationToken.None, requireFlat: true) is not { FlatBackground: true },
            "Without a flat container or eraser ground the rejected patch leaves the weight unmeasured.");
        Console.WriteLine($"PASS: display ground gate, container ground and axis retry (strokeEm={heavy!.StrokeEm:0.000}, {heavy.WeightClass}).");

        // Paint is measured on the reading axis the caller retries when the hint disagrees with the box shape.
        var rimmed = Measure(flat, ground ?? pale, vertical: false);
        Require(rimmed?.Outline is { } outline && SourceStyleMeasurements.DeltaE(outline, rim) <= 10
                && rimmed.OutlineRatio is > 0 and < .2 && rimmed.Outlines is [{ } stroke] && stroke.Color == outline,
            $"A solid rim between the fill and the container ground is the measured outline: {rimmed?.Outline} {rimmed?.OutlineRatio} "
                + string.Join(',', rimmed?.UnknownReasons ?? Array.Empty<string>()));
        var washed = Measure(flat, pale, vertical: false);
        Require(washed?.Outline is null && washed?.Outlines is not { Length: > 0 },
            $"Against a pale wash the plate never returns to ground beyond the rim: no outline ({washed?.Outline}).");
        CheckDisplayHaloIsNotRim();
        Console.WriteLine($"PASS: display rim colour measured on the container ground (outline={rimmed!.Outline}, ratio={rimmed.OutlineRatio:0.000}); "
            + "a wash ground and a pale halo give none.");
        CheckDisplayMinorityLine();
    }

    // Black lettering on white paper with a pale grey halo too strong for the absence test: a blend, not a rim.
    private static void CheckDisplayHaloIsNotRim()
    {
        const int width = 260, height = 90;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        var stems = Enumerable.Range(0, 5).SelectMany(n => new[] { new Rectangle(14 + n * 46, 24, 6, 40),
            new Rectangle(38 + n * 46, 24, 6, 40), new Rectangle(14 + n * 46, 41, 30, 6) }).ToArray();
        void Fill(Rectangle area, Color colour)
        {
            for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++) SetMeasuredPixel(pixels, y * width + x, colour);
        }
        foreach (var stem in stems) Fill(Rectangle.Inflate(stem, 3, 3), Color.FromRgb(215, 215, 215));
        foreach (var stem in stems) Fill(stem, Colors.Black);
        var measured = SourceStyleMeasurements.MeasureDisplayTraits(pixels, Enumerable.Repeat((byte)255, pixels.Length).ToArray(),
            width, height, new Rectangle(6, 16, width - 12, height - 32), false, default, new bool[width * height], 5, null, null, true, false);
        Require(measured is { Foreground: { } ink } && ink.R < 40 && measured.Outline is null && measured.Outlines is null,
            $"A pale halo around black lettering keeps today's unmeasured outline: {measured?.Foreground} {measured?.Outline} "
                + (measured?.Outlines is null ? "null" : measured.Outlines.Length.ToString()));
    }

    // A title's short trailing row (two glyphs in a box sized for six) fails the line's cell count, like a subtitle row.
    private static void CheckDisplayMinorityLine()
    {
        const int width = 260;
        (byte[] Pixels, int Height, Rectangle Box) Title(params int[] glyphsPerRow)
        {
            int height = 8 + glyphsPerRow.Length * 56;
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            void Bar(int x, int y, int w, int h)
            {
                for (int row = y; row < y + h; row++) for (int column = x; column < x + w; column++)
                    SetMeasuredPixel(pixels, row * width + column, Colors.Black);
            }
            for (int r = 0; r < glyphsPerRow.Length; r++)
                for (int n = 0; n < glyphsPerRow[r]; n++)
                {
                    int x = 10 + n * 40, y = 12 + r * 56;
                    Bar(x, y, 5, 32); Bar(x + 24, y, 5, 32); Bar(x, y + 14, 29, 5);
                }
            return (pixels, height, new Rectangle(4, 4, width - 8, height - 8));
        }
        SourceStyleEvidence? Display((byte[] Pixels, int Height, Rectangle Box) title) => SourceStyleMeasurements.MeasureDisplayTraits(
            title.Pixels, Enumerable.Repeat((byte)255, title.Pixels.Length).ToArray(), width, title.Height, title.Box, false, default,
            new bool[width * title.Height], 8, null, null, true, false);
        var majority = Title(6, 6, 6, 2);
        Require(Display(majority)?.WeightClass is WeightClass.Bold or WeightClass.Black,
            $"Three agreeing heavy rows keep their weight beside one unmeasurable short row: {Display(majority)?.StrokeEm}.");
        Require(Display(Title(6, 2))?.StrokeEm is null,
            "One measurable row against one unmeasurable row is a tie, not agreement: display weight abstains.");
        Require(SourceStyleMeasurements.MeasureBodyTraits(majority.Pixels, Enumerable.Repeat((byte)255, majority.Pixels.Length).ToArray(),
                width, majority.Height, majority.Box, false, default, new bool[width * majority.Height]) is null,
            "Body measurement still abstains when any row is unmeasurable.");
        Console.WriteLine("PASS: display weight keeps an agreeing majority of rows; a tie and the body path abstain.");
    }
}
