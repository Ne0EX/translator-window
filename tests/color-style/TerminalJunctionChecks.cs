using System;
using System.Text.Json;
using Translumo.Local;

internal static class TerminalJunctionChecks
{
    internal static void Run()
    {
        SourceStyleEvidence Measure(bool crossbar)
        {
            const int width = 336, height = 128;
            var pixels = new byte[width * height * 4]; Array.Fill(pixels, (byte)255);
            var labels = new byte[width * height];
            for (int glyph = 0; glyph < 4; glyph++)
                for (int y = 20; y < 104; y++) for (int x = 0; x < width; x++)
                {
                    double dx = Math.Abs(x + .5 - (40 + glyph * 80));
                    if (dx >= 6 && !(crossbar && dx < 24 && y >= 56 && y < 68)) continue;
                    int i = y * width + x; labels[i] = 1; pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = 0;
                }
            return SourceStyleMeasurements.Measure(pixels, width, height, labels, rotation: 0);
        }
        var plain = Measure(false); var joined = Measure(true);
        Console.WriteLine("LOCALITY plain: " + JsonSerializer.Serialize(plain.FaceVector));
        Console.WriteLine("LOCALITY remote crossbar: " + JsonSerializer.Serialize(joined.FaceVector));
        if (plain.Weight is not > .1 || plain.FaceVector is not { Square: 1 })
            throw new Exception("The literal control has eight measured square terminals.");
        if (joined.Weight is not > .1 || joined.FaceVector is not { Square: 1 })
            throw new Exception("Crossbars beyond each original cap's 24px neighborhood cannot erase its square-terminal evidence.");
        Console.WriteLine("PASS terminal-locality: unchanged 24px cap neighborhoods remain Square.");
    }
}
