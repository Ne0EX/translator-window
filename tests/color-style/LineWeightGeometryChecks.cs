using System;
using System.Linq;
using Translumo.Local;

internal static class LineWeightGeometryChecks
{
    internal static void Run()
    {
        foreach (bool vertical in new[] { false, true })
        foreach (int crossbarWidth in new[] { 2, 3, 5 })
        {
            const int originalWidth = 180, originalHeight = 90;
            int width = vertical ? originalHeight : originalWidth;
            int height = vertical ? originalWidth : originalHeight;
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            var clean = pixels.ToArray();
            var excluded = new bool[width * height];
            for (int glyph = 0; glyph < 4; glyph++)
            {
                int x0 = 20 + glyph * 35, top = glyph == 0 ? 20 : 38;
                for (int y = top; y < 70; y++) for (int x = x0; x < x0 + 20; x++)
                {
                    if (x >= x0 + 3 && x < x0 + 17 && (y < 49 || y >= 49 + crossbarWidth)) continue;
                    int i = vertical ? x * width + y : y * width + x;
                    pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = 0;
                    excluded[i] = true;
                }
            }
            System.Drawing.Rectangle Box(int top, int bottom) => vertical
                ? new(top, 15, bottom - top, 140) : new(15, top, 140, bottom - top);
            double? Read(System.Drawing.Rectangle line, bool[]? exclusion = null)
                => SourceStyleMeasurements.MeasureLineWeight(pixels, clean, width, height, line, vertical,
                    out _, excluded: exclusion, characterCount: 4);
            var complete = Read(Box(15, 75));
            var tight = Read(Box(22, 68));
            if (crossbarWidth == 5)
            {
                if (complete is not null || tight is not null)
                    throw new InvalidOperationException($"Resolved thick crossbars and thin upright strokes must abstain on conflicting weight classes: {complete}/{tight}, vertical={vertical}");
                continue;
            }
            if (complete is not > 0 || Math.Abs(complete.Value - 3d / 50) > .001
                || tight != complete)
                throw new InvalidOperationException($"Complete mixed-height glyphs retain their actual font height across OCR clipping and unresolved crossbars: {complete}/{tight}, vertical={vertical}, crossbar={crossbarWidth}");
            if (Read(Box(15, 75), exclusion: excluded) is not null
                || SourceStyleMeasurements.MeasureLineWeight(pixels, pixels, width, height, Box(15, 75), vertical,
                    out _, characterCount: 4) is not null)
                throw new InvalidOperationException("Excluded or unchanged source art cannot establish line weight.");
        }
        Console.WriteLine("PASS complete line glyphs: mixed height, tight OCR bounds, both axes, quantized crossbars, resolved weight contradictions, exclusion and source-clean provenance.");
    }
}
