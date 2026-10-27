using System;
using System.Linq;
using System.Windows.Media;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckAccentMeasurements()
    {
        const int width = 80, height = 80;
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
            pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = pixels[i * 4 + 3] = 255;
        void Paint(int x, int y, int w, int h, Color color)
        {
            for (int yy = y; yy < y + h; yy++) for (int xx = x; xx < x + w; xx++)
            {
                int p = (yy * width + xx) * 4;
                pixels[p] = color.B; pixels[p + 1] = color.G; pixels[p + 2] = color.R;
            }
        }
        Paint(25, 5, 4, 8, Colors.HotPink);
        Paint(45, 5, 4, 8, Colors.Purple);
        var horizontal = SourceStyleMeasurements.MeasureAccents(pixels, width, height,
            new Rectangle(0, 0, 80, 20), "まだ君を", false, Colors.Black);
        Require(horizontal.Length == 2 && horizontal[0].SourceText == "だ" && horizontal[1].SourceText == "君"
            && SourceStyleMeasurements.DeltaE(horizontal[0].Foreground, Colors.HotPink) < 1,
            "Horizontal accents map their position to distinct source characters.");
        Array.Fill(pixels, (byte)255);
        Paint(5, 25, 8, 4, Colors.HotPink);
        var vertical = SourceStyleMeasurements.MeasureAccents(pixels, width, height,
            new Rectangle(0, 0, 20, 80), "まだ君を", true, Colors.Black);
        Require(vertical.Length == 1 && vertical[0].SourceText == "だ", "Vertical reading maps top to bottom.");
        Array.Fill(pixels, (byte)255);
        Paint(0, 0, 80, 20, Colors.HotPink);
        Require(SourceStyleMeasurements.MeasureAccents(pixels, width, height,
            new Rectangle(0, 0, 80, 20), "まだ君を", false, Colors.Black).Length == 0,
            "A broad saturated background is not an accent.");
        Array.Fill(pixels, (byte)255);
        Paint(25, 5, 2, 2, Colors.HotPink);
        Require(SourceStyleMeasurements.MeasureAccents(pixels, width, height,
            new Rectangle(0, 0, 80, 20), "まだ君を", false, Colors.Black).Length == 0,
            "A few saturated pixels are not an accent.");
        Array.Fill(pixels, (byte)255);
        Paint(5, 5, 2, 2, Colors.HotPink);
        Paint(25, 5, 2, 2, Colors.HotPink);
        Paint(45, 5, 2, 2, Colors.HotPink);
        Require(SourceStyleMeasurements.MeasureAccents(pixels, width, height,
            new Rectangle(0, 0, 80, 20), "まだ君を", false, Colors.Black).Length == 0,
            "Scattered same-hue pixels cannot pool across character cells.");
        Array.Fill(pixels, (byte)255);
        Paint(0, 0, 15, 22, Colors.Gold);
        Paint(23, 14, 3, 4, Colors.Cyan);
        Paint(38, 12, 5, 12, Colors.HotPink);
        var scope = new Rectangle(0, 0, 80, 80);
        var line = new Rectangle(0, 10, 80, 20);
        var clean = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        var separated = SourceStyleMeasurements.MeasureAccents(pixels, width, height, line, "ABCD", false,
            Colors.Black, scope: scope, clean: clean);
        Require(separated.Length == 1 && separated[0].SourceText == "C"
            && SourceStyleMeasurements.DeltaE(separated[0].Foreground, Colors.HotPink) < 1,
            "Crop-edge art and short fragments abstain; a cluster crossing a cell boundary maps by its centre.");
        Array.Copy(pixels, clean, pixels.Length);
        Require(SourceStyleMeasurements.MeasureAccents(pixels, width, height, line, "ABCD", false,
            Colors.Black, scope: scope, clean: clean).Length == 0,
            "Unchanged saturated artwork is not lettering evidence.");
    }
}
