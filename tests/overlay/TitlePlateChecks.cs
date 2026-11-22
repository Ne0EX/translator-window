using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckTitlePlateBackground()
    {
        const int width = 260, height = 130;
        var pixels = new byte[width * height * 4];
        var source = new Rectangle(30, 35, 200, 60);
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            var color = y >= 40 && y < 94 ? Colors.DeepPink : Color.FromRgb((byte)(180 + x / 4), 210, 200);
            int at = (y * width + x) * 4;
            pixels[at] = color.B; pixels[at + 1] = color.G; pixels[at + 2] = color.R; pixels[at + 3] = 255;
        }
        var ground = (byte[])pixels.Clone();
        for (int y = 43; y < 88; y++) for (int x = 50; x < 210; x++)
            if ((x - 50) % 50 < 20)
            { int at = (y * width + x) * 4; pixels[at] = 0; pixels[at + 1] = pixels[at + 2] = 255; }
        var evidence = new SourceStyleEvidence(Role: LetteringRole.Title, LetterHeight: 45,
            Footprint: new Rect(50, 43, 162, 45), Foreground: Colors.Yellow);
        Require(DisplayLettering.MeasureBand(pixels, width, height, source, default, true) is { LetterHeight: 45 },
            "The synthetic source must independently qualify as repeated band lettering.");
        var plate = TitlePlate.Measure(pixels, width, height, source, evidence, "title-erase-unproven",
            new[] { new TextRegion("ABCD", source) })!;
        var result = plate.Cover(pixels, width, height);
        var patch = result.CreatePatch(default); var area = result.FootprintBounds;
        Require(area.Width <= source.Width + 4 + 2 * plate.Feather && area.Height <= source.Height + 4 + 2 * plate.Feather,
            "Plate bounds must reserve the measured glow once, with only the two-pixel antialias margin around the source envelope.");
        int atPatch = ((60 - area.Top) * area.Width + 55 - area.Left) * 4;
        int atGround = (60 * width + 55) * 4;
        Require(Enumerable.Range(0, 3).All(c => Math.Abs(patch[atPatch + c] - ground[atGround + c]) <= 2),
            "A title plate must continue the measured horizontal background band through the lettering, not average it into a pale sticker.");
        var cleanBounds = new Rectangle(30, 35, 90, 60);
        var clean = new byte[cleanBounds.Width * cleanBounds.Height * 4];
        for (int y = 0; y < cleanBounds.Height; y++)
            Array.Copy(ground, ((cleanBounds.Y + y) * width + cleanBounds.X) * 4, clean, y * cleanBounds.Width * 4, cleanBounds.Width * 4);
        clean[((60 - cleanBounds.Y) * cleanBounds.Width + 55 - cleanBounds.X) * 4] = 119;
        var mixed = TitlePlate.Measure(pixels, width, height, source, evidence, "title-incomplete-footprint",
            new[] { new TextRegion("ABCD", source) }, (cleanBounds, clean))!;
        Require(mixed.RetainedErasePixels > 0 && mixed.Cover(pixels, width, height).CreatePatch(default)[atPatch] == 119,
            "A locally accepted glyph erase keeps its exact texture while only the uncovered extent uses a plate.");
        var glow = new OutlinedTextBlock { Text = "H", FontFamily = ThaiFonts.Family("Kanit"),
            FontWeight = FontWeights.Bold, FontSize = 48, Width = 160, Height = 100, Foreground = Brushes.Yellow };
        glow.WithPaint(new CaptionStyleProfile(CaptionRole.Auto, "Kanit", FontWeights.Bold, Colors.Yellow,
            CaptionEffect.None, Colors.DeepPink) { Plate = plate,
            Paint = new CaptionPaint(Colors.Yellow, null, null, 0, null, null,
                new Halo(Colors.DeepPink, .15, 1, 0, 0), null, null) });
        var glowPixels = RenderLayerElement(glow, 160, 100, Colors.White);
        var ink = glow.BuildTextGeometry();
        var nearCore = ink.GetWidenedPathGeometry(new Pen(Brushes.Black, 48 * .15 / 2));
        Require(Enumerable.Range(0, 160 * 100).Any(i => !ink.FillContains(new Point(i % 160 + .5, i / 160 + .5))
            && !nearCore.FillContains(new Point(i % 160 + .5, i / 160 + .5))
            && glowPixels[i * 4 + 2] > 230 && glowPixels[i * 4 + 1] < 138 && glowPixels[i * 4] > 100),
            "Measured soft band support must retain half-opacity colour outside a thin caption core without inventing a solid outline.");
        Console.WriteLine("PASS: title plate preserves a measured band and spatial background gradient.");
    }
}
