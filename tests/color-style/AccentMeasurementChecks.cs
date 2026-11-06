using System;
using System.Diagnostics;
using System.Linq;
using System.Windows.Media;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckAccentMeasurements()
    {
        Require(SourceStyleMeasurements.MedianColor(Array.Empty<Color>()) == Colors.Black &&
            SourceStyleMeasurements.MedianColor(new[] { Color.FromRgb(10, 20, 30), Color.FromRgb(11, 23, 35) }) ==
                Color.FromRgb(10, 22, 32), "Channel medians preserve empty and even-count rounding semantics.");
        var medianSamples = Enumerable.Range(0, 10240).Select(i => Color.FromRgb((byte)(i % 256),
            (byte)((i * 73) % 256), (byte)(i % 2 == 0 ? 0 : 255))).ToArray();
        _ = SourceStyleMeasurements.MedianColor(medianSamples);
        long medianAllocation = GC.GetAllocatedBytesForCurrentThread();
        var medianColor = SourceStyleMeasurements.MedianColor(medianSamples);
        medianAllocation = GC.GetAllocatedBytesForCurrentThread() - medianAllocation;
        Require(medianColor == Color.FromRgb(128, 128, 128) && medianAllocation <= 4096,
            "Byte-channel medians must not allocate or sort input-sized channel arrays.");
        const int width = 160, height = 160;
        var clean = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        byte[] Glyphs(bool vertical, Color[] colors)
        {
            var pixels = (byte[])clean.Clone();
            for (int glyph = 0; glyph < colors.Length; glyph++)
                for (int y = 12; y < 30; y++) for (int x = 12 + glyph * 30; x < 24 + glyph * 30; x++)
                {
                    int index = (vertical ? x * width + y : y * width + x) * 4;
                    pixels[index] = colors[glyph].B; pixels[index + 1] = colors[glyph].G; pixels[index + 2] = colors[glyph].R;
                }
            return pixels;
        }
        var fills = new[] { Colors.Black, Colors.HotPink, Colors.Black, Colors.Purple };
        foreach (bool vertical in new[] { false, true })
        {
            var line = vertical ? new Rectangle(5, 5, 35, 120) : new Rectangle(5, 5, 120, 35);
            var pixels = Glyphs(vertical, fills);
            var plainCells = SourceStyleMeasurements.MeasureAccentCells(pixels, width, height, line, "ABCD", vertical,
                clean: clean, recoverOutline: false);
            var scan = new SourceStyleMeasurements.AccentScan();
            for (int repeat = 0; repeat < 2; repeat++)
                Require(SourceStyleMeasurements.MeasureAccentCells(pixels, width, height, line, "ABCD", vertical,
                    clean: clean, recoverOutline: false, scan: scan)!.SequenceEqual(plainCells!),
                    "Sharing a source-minus-cleaned scan across lines must preserve every accent cell.");
            Require(SourceStyleMeasurements.MeasureAccentCells(pixels, width, height, line, "ABCD", vertical,
                clean: pixels, recoverOutline: false, scan: scan) is null,
                "An accent scan must not carry changed-ink ownership into different cleaned pixels.");
            Require(SourceStyleMeasurements.ClassifyAccents(plainCells, out _, out _, Colors.Black).Length == 2,
                "Plain body colour uses its changed glyphs without searching for unobserved outline families.");
            var measured = SourceStyleMeasurements.MeasureAccents(pixels, width, height, line, "ABCD", vertical,
                Colors.Black, clean: clean);
            Require(measured.Length == 2 && measured[0].SourceText == "B" && measured[1].SourceText == "D",
                "Complete lettering cells locate accents in either reading axis.");
            Require(SourceStyleMeasurements.MeasureAccents(pixels, width, height, line, "ABC", vertical,
                Colors.Black, clean: clean).Length == 0, "A cell count mismatch cannot assign source characters.");
            Require(SourceStyleMeasurements.MeasureAccents(pixels, width, height, line, "ABCD", vertical,
                Colors.Black, clean: pixels).Length == 0, "Unchanged saturated art cannot become lettering.");
            Require(SourceStyleMeasurements.MeasureAccents(pixels, width, height, line, "ABCD", vertical,
                Colors.Black).Length == 0, "Raw source pixels alone prove no accent ownership.");
            var excluded = Enumerable.Repeat(true, width * height).ToArray();
            Require(SourceStyleMeasurements.MeasureAccents(pixels, width, height, line, "ABCD", vertical,
                Colors.Black, clean: clean, excluded: excluded).Length == 0,
                "Protected lettering cannot provide accent evidence.");
            Require(SourceStyleMeasurements.MeasureAccents(pixels, width, height, line, "A B C D", vertical,
                Colors.Black, clean: clean).Length == 2, "Spaces do not consume source glyph cells.");
        }

        foreach (bool vertical in new[] { false, true })
        foreach (string mark in new[] { "\u30e3", "\u30fc", "\u3002" })
        {
            var pixels = Glyphs(vertical, new[] { Colors.Black, Colors.Black, Colors.HotPink, Colors.Black });
            void Put(int x, int y, byte shade)
            {
                int i = (vertical ? x * width + y : y * width + x) * 4;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = shade;
            }
            for (int y = 12; y < 30; y++) for (int x = 42; x < 54; x++) Put(x, y, 255);
            int markWidth = mark == "\u3002" ? 4 : 9, markHeight = mark == "\u30fc" ? 3 : 7;
            for (int y = 20; y < 20 + markHeight; y++)
                for (int x = 43; x < 43 + markWidth; x++) Put(x, y, 0);
            // Two detached voiced-sound dots belong to the preceding full-size glyph.
            for (int y = 8; y < 10; y++) for (int x = 20; x < 22; x++) Put(x, y, 0);
            for (int y = 8; y < 10; y++) for (int x = 24; x < 26; x++) Put(x, y, 0);
            var line = vertical ? new Rectangle(5, 5, 35, 120) : new Rectangle(5, 5, 120, 35);
            var cells = SourceStyleMeasurements.MeasureAccentCells(pixels, width, height, line,
                "A" + mark + "BC", vertical, clean: clean);
            Require(cells is { Length: 4 } && cells[1].Text == mark && cells[2].Text == "B",
                "Small kana, vowel marks and punctuation retain their own source cell; detached marks join their glyph.");
            var accents = SourceStyleMeasurements.ClassifyAccents(cells, out _, out _);
            Require(accents.Length == 1 && accents[0].SourceText == "B",
                "A below-support small cell cannot drop or shift a later proven accent.");
        }
        var accentWatch = Stopwatch.StartNew();
        var timedPixels = Glyphs(false, fills);
        for (int i = 0; i < 25; i++)
            SourceStyleMeasurements.MeasureAccentCells(timedPixels, width, height, new Rectangle(5, 5, 120, 35),
                "ABCD", false, clean: clean);
        accentWatch.Stop();
        Require(accentWatch.ElapsedMilliseconds < 1000,
            $"25 bounded accent measurements exceeded 1000ms: {accentWatch.Elapsed.TotalMilliseconds:F1}ms.");

        foreach (bool vertical in new[] { false, true })
        {
            var ground = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            const byte groundShade = 100;
            Require(SourceStyleMeasurements.DeltaE(Colors.Black, Color.FromRgb(groundShade, groundShade, groundShade)) >= 20,
                "The reconstructed ground must expose the synthetic black fill to the changed-lettering mask.");
            for (int i = 0; i < width * height; i++)
                ground[i * 4] = ground[i * 4 + 1] = ground[i * 4 + 2] = groundShade;
            var source = (byte[])ground.Clone();
            void Put(byte[] target, int x, int y, Color color)
            {
                int i = (vertical ? x * width + y : y * width + x) * 4;
                target[i] = color.B; target[i + 1] = color.G; target[i + 2] = color.R;
            }
            // Reconstructed art joins the white outlines into one changed component.
            for (int x = 10; x < 146; x++) for (int y = 20; y < 22; y++) Put(source, x, y, Colors.White);
            for (int glyph = 0; glyph < 5; glyph++)
            {
                int left = 12 + glyph * 30;
                for (int x = left - 2; x < left + 14; x++) for (int y = 10; y < 32; y++) Put(source, x, y, Colors.White);
                for (int x = left; x < left + 12; x++) for (int y = 12; y < 30; y++)
                {
                    Put(source, x, y, glyph == 2 ? Colors.HotPink : Colors.Black);
                    if (glyph == 1 && (x < left + 4 || x >= left + 7)) Put(ground, x, y, Colors.Black);
                }
            }
            var line = vertical ? new Rectangle(5, 5, 35, 150) : new Rectangle(5, 5, 150, 35);
            var observed = SourceStyleMeasurements.MeasureAccentCells(source, width, height, line, "ABCDE", vertical,
                scope: new Rectangle(0, 0, width, height), clean: ground);
            Require(observed is { Length: 5 } && !observed[1].Known && observed[2].Text == "C",
                $"Outlined source components retain an observed low-core cell on either axis without inventing or shifting cells; vertical={vertical}, cells={string.Join(",", observed?.Select(cell => $"{cell.Text}:{cell.Known}:{cell.Color}") ?? Array.Empty<string>())}.");
            var accents = SourceStyleMeasurements.ClassifyAccents(observed, out var fill, out _);
            Require(accents.Length == 1 && accents[0].SourceText == "C" && accents[0].Foreground == Colors.HotPink && fill == Colors.Black,
                "Changed outline/art connections do not merge a later flat source accent into its neighbours.");
        }

        // Changed outlines can dominate a cell even when the component count is already correct.
        foreach (bool vertical in new[] { false, true })
        {
            var ground = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            for (int i = 0; i < width * height; i++)
                ground[i * 4] = ground[i * 4 + 1] = ground[i * 4 + 2] = 100;
            var source = (byte[])ground.Clone();
            void Put(int x, int y, Color color)
            {
                int i = (vertical ? x * width + y : y * width + x) * 4;
                source[i] = color.B; source[i + 1] = color.G; source[i + 2] = color.R;
            }
            for (int glyph = 0; glyph < 5; glyph++)
            {
                int left = 12 + glyph * 30;
                for (int x = left - 5; x < left + 17; x++)
                    for (int y = 7; y < 35; y++) Put(x, y, Colors.White);
                for (int x = left; x < left + 12; x++)
                    for (int y = 12; y < 30; y++) Put(x, y, glyph == 2 ? Colors.HotPink : Colors.Black);
            }
            var line = vertical ? new Rectangle(5, 5, 35, 150) : new Rectangle(5, 5, 150, 35);
            var cells = SourceStyleMeasurements.MeasureAccentCells(source, width, height, line, "ABCDE", vertical,
                scope: new Rectangle(0, 0, width, height), clean: ground);
            var accents = SourceStyleMeasurements.ClassifyAccents(cells, out var fill, out _);
            Require(cells is { Length: 5 } && accents.Length == 1 && accents[0].SourceText == "C"
                && accents[0].Foreground == Colors.HotPink && fill == Colors.Black,
                "A matching changed-component count cannot let a thick outline replace the glyph fill or hide its accent.");
        }

        SourceStyleMeasurements.AccentCell[] Cells(params Color[] colors) => colors.Select((color, index) =>
            new SourceStyleMeasurements.AccentCell(((char)('A' + index)).ToString(), color, 0)).ToArray();
        var emphasizedBody = Cells(Colors.Black,Colors.Black,Colors.Red,Colors.Red,Colors.Red);
        var bodyRuns = SourceStyleMeasurements.ClassifyAccents(emphasizedBody, out var bodyFill, out _, Colors.Black);
        Require(bodyFill == Colors.Black && bodyRuns.Length == 1 && bodyRuns[0].SourceText == "CDE",
            "Measured body ink anchors emphasis even when a coloured phrase spans most of the balloon.");
        Require(SourceStyleMeasurements.ClassifyAccents(emphasizedBody, out _, out _, Colors.Blue).Length == 0,
            "An absent reference colour cannot anchor body emphasis.");
        foreach (int count in new[] { 2, 3, 4 })
        {
            var shortTitle = Enumerable.Repeat(Colors.Black, count).ToArray();
            shortTitle[1] = Colors.HotPink;
            var shortRuns = SourceStyleMeasurements.ClassifyAccents(Cells(shortTitle), out _, out var shortReason);
            Require(shortRuns.Length == 1 && shortRuns[0].SourceText == "B" && shortReason == "accents",
                "A short title with one flat accent does not prove a gradient.");
        }
        var uniform = SourceStyleMeasurements.ClassifyAccents(Cells(Colors.Black, Colors.Black, Colors.Black),
            out var baseFill, out var reason);
        Require(uniform.Length == 0 && baseFill == Colors.Black && reason == "uniform", "Uniform comes before accent classification.");
        var forwardRamp = Enumerable.Range(0, 9).Select(i => Color.FromRgb((byte)(55 + 25 * i), 0, 0)).ToArray();
        var rampSteps = forwardRamp.Zip(forwardRamp.Skip(1), SourceStyleMeasurements.DeltaE).Order().ToArray();
        Require(rampSteps[^1] <= rampSteps[3] + rampSteps[4], "The gradient fixture meets T20's perceptual step limit.");
        foreach (bool reverse in new[] { false, true })
        {
            var ramp = reverse ? forwardRamp.Reverse().ToArray() : forwardRamp;
            Require(SourceStyleMeasurements.ClassifyAccents(Cells(ramp), out _, out reason).Length == 0 && reason == "gradient",
                "Smooth ramps in either direction never become accent runs.");
        }
        var sparseRamp = Cells(Enumerable.Range(0, 6)
            .Select(i => Color.FromRgb((byte)(18 * i), (byte)(18 * i), (byte)(18 * i))).ToArray());
        sparseRamp[3] = sparseRamp[3] with { Known = false };
        sparseRamp[4] = sparseRamp[4] with { Known = false };
        foreach (bool reverse in new[] { false, true })
        {
            var ramp = reverse ? sparseRamp.Reverse().ToArray() : sparseRamp;
            Require(SourceStyleMeasurements.ClassifyAccents(ramp, out _, out reason).Length == 0 && reason == "gradient",
                "Unknown cells retain their positions and cannot turn a smooth ramp into an accent.");
        }
        var runs = SourceStyleMeasurements.ClassifyAccents(Cells(Colors.Black, Colors.Black, Colors.HotPink,
            Colors.HotPink, Colors.Black, Colors.Black, Colors.Purple, Colors.Black), out baseFill, out reason);
        Require(runs.Length == 2 && runs[0].SourceText == "CD" && runs[1].SourceText == "G" && baseFill == Colors.Black,
            "Adjacent flat accent cells merge and the majority supplies the base.");
        var many = Enumerable.Range(0, 15).Select(i => i % 3 == 1 ? Colors.HotPink : Colors.Black).ToArray();
        Require(SourceStyleMeasurements.ClassifyAccents(Cells(many.Take(12).ToArray()), out _, out reason).Length == 4,
            "Exactly four runs are allowed across the complete region.");
        Require(SourceStyleMeasurements.ClassifyAccents(Cells(many), out _, out reason).Length == 0 && reason == "too-many-runs",
            "A complete region has at most four runs even when spread across many lines.");
        Require(SourceStyleMeasurements.ClassifyAccents(Cells(Colors.Black, Colors.HotPink, Colors.Black, Colors.Purple,
            Colors.Black, Colors.Green, Colors.Black), out _, out reason).Length == 3,
            "Exactly three distinct accent colours are allowed.");
        Require(SourceStyleMeasurements.ClassifyAccents(Cells(Colors.Black, Colors.HotPink, Colors.Black, Colors.Purple,
            Colors.Black, Colors.Green, Colors.Black, Colors.Blue, Colors.Black), out _, out reason).Length == 0 && reason == "too-many-runs",
            "A complete region has at most three distinct accent colours.");
        Require(SourceStyleMeasurements.ClassifyAccents(Cells(Colors.Black, Colors.HotPink, Colors.Black, Colors.HotPink),
            out _, out reason).Length == 2, "Accents may cover exactly half of the complete region.");
        Require(SourceStyleMeasurements.ClassifyAccents(Cells(Colors.Black, Colors.HotPink, Colors.Purple),
            out baseFill, out reason).Length == 0 && baseFill is null,
            "No base majority means no accent assignment or guessed base paint.");
        var unknown = Cells(Colors.Black, Colors.HotPink, Colors.Black, Colors.Black, Colors.Purple, Colors.Black);
        unknown[1] = unknown[1] with { Known = false };
        var afterUnknown = SourceStyleMeasurements.ClassifyAccents(unknown, out baseFill, out reason);
        Require(afterUnknown.Length == 1 && afterUnknown[0].SourceText == "E" && baseFill == Colors.Black,
            "An unknown cell neither starts an accent nor shifts later source text.");
        unknown[0] = unknown[2] = unknown[3] = unknown[5] = unknown[1];
        Require(SourceStyleMeasurements.ClassifyAccents(unknown, out baseFill, out reason).Length == 0 && baseFill is null,
            "The base majority counts unknown cells in the complete region denominator.");
        var textured = Cells(Colors.Black, Colors.Black, Colors.HotPink, Colors.Black);
        textured[2] = textured[2] with { Spread = 13 };
        Require(SourceStyleMeasurements.ClassifyAccents(textured, out _, out reason).Length == 0 && reason == "mixed",
            "An internally graded cell cannot become a flat accent.");
    }
}
