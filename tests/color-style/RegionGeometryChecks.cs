using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckRegionGeometry()
    {
        const int width = 260, height = 260;
        byte[] Frame()
        {
            var pixels = new byte[width * height * 4];
            for (int i = 0; i < width * height; i++)
            {
                int at = i * 4;
                pixels[at] = pixels[at + 1] = pixels[at + 2] = 100;
                pixels[at + 3] = 255;
            }
            return pixels;
        }
        void Fill(byte[] pixels, Rectangle box, Color color)
        {
            for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
            {
                int at = (y * width + x) * 4;
                pixels[at] = color.B; pixels[at + 1] = color.G; pixels[at + 2] = color.R;
            }
        }
        var source = new Rectangle(45, 45, 130, 50);
        var pixels = Frame();
        for (int x = 50; x <= 150; x += 50) Fill(pixels, new Rectangle(x, 50, 20, 40), Colors.Black);
        var measured = SourceStyleCache.MeasureRegionGeometry(pixels, width, height, source, source);
        Require(measured.Evidence.LetterHeight == 40 && measured.Evidence.Footprint == new Rect(50, 50, 120, 40),
            "Own-box geometry measures the literal three40px components and120x40 hard bounds.");
        Require(measured.Evidence.Fill is null && measured.Evidence.Foreground is null && measured.Evidence.Role is null
            && measured.Evidence.Vertical is null && measured.Evidence.RotationDeg is null && !measured.Evidence.GlyphOwnership,
            "Geometry alone must not invent paint, role, rotation, ownership or the worker's vertical flag.");
        Require(measured.Evidence == SourceStyleCache.MeasureRegionGeometry((byte[])pixels.Clone(), width, height, source, source).Evidence,
            "Region geometry compares by scalar value across identical buffers.");

        var prefixed = (byte[])pixels.Clone();
        Fill(prefixed, new Rectangle(30, 65, 10, 12), Colors.Black);
        var prefixSource = new Rectangle(25, 45, 150, 50);
        var prefixGeometry = SourceStyleCache.MeasureRegionGeometry(prefixed, width, height, prefixSource, prefixSource).Evidence;
        Require(prefixGeometry.LetterHeight == 40 && prefixGeometry.Footprint == new Rect(50, 50, 120, 40),
            "A smaller aligned chapter prefix does not void the title scale or enter its footprint.");
        var adorned = (byte[])pixels.Clone();
        Fill(adorned, new Rectangle(185, 25, 20, 80), Colors.Black);
        var ornamentSource = new Rectangle(45, 20, 170, 90);
        var ornamentGeometry = SourceStyleCache.MeasureRegionGeometry(adorned, width, height, ornamentSource, ornamentSource).Evidence;
        Require(ornamentGeometry.LetterHeight == 40 && ornamentGeometry.Footprint == new Rect(50, 50, 120, 40),
            "A larger aligned ornament does not void the repeated title scale or enter its footprint.");

        var nearScaleOrnament = (byte[])pixels.Clone();
        Fill(nearScaleOrnament, new Rectangle(185, 35, 20, 65), Colors.Black);
        var nearScaleGeometry = SourceStyleCache.MeasureRegionGeometry(nearScaleOrnament, width, height,
            ornamentSource, ornamentSource).Evidence;
        Require(nearScaleGeometry.LetterHeight == 40 && nearScaleGeometry.Footprint == new Rect(50, 50, 120, 40),
            "One aligned ornament inside the 1.8-height grouping window cannot erase the repeated title scale.");

        var longerAdorned = Frame();
        foreach (int x in new[] { 30, 65, 100, 135, 170 })
            Fill(longerAdorned, new Rectangle(x, 60, 20, 40), Colors.Black);
        Fill(longerAdorned, new Rectangle(205, 45, 20, 65), Colors.Black);
        var longerSource = new Rectangle(25, 40, 205, 75);
        var longerGeometry = SourceStyleCache.MeasureRegionGeometry(longerAdorned, width, height,
            longerSource, longerSource).Evidence;
        Require(longerGeometry.LetterHeight == 40 && longerGeometry.Footprint == new Rect(30, 60, 160, 40),
            "An aligned ornament outside the letter-height percentile still stays outside a five-glyph footprint.");

        var diagonal = Frame();
        var separated = Frame();
        foreach (int x in new[] { 50, 100, 150 })
        {
            Fill(diagonal, new Rectangle(x, 50, 10, 20), Colors.Black);
            Fill(diagonal, new Rectangle(x + 10, 70, 10, 20), Colors.Black);
            Fill(separated, new Rectangle(x, 50, 10, 20), Colors.Black);
            Fill(separated, new Rectangle(x + 11, 71, 10, 20), Colors.Black);
        }
        var connected = SourceStyleCache.MeasureRegionGeometry(diagonal, width, height, source, source).Evidence;
        Require(connected.LetterHeight == 40 && connected.Footprint == new Rect(50, 50, 120, 40),
            "Corner-connected ink joins each of three literal glyphs under eight-neighbor connectivity.");
        Require(SourceStyleCache.MeasureRegionGeometry(separated, width, height, source, source).Evidence.Footprint is null,
            "One-pixel gaps between the two pieces of each glyph must not join diagonally.");

        const int glyphWidth = 200, glyphHeight = 200;
        void FillGlyph(byte[] target, Rectangle box, Color color)
        {
            for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
            {
                int at = (y * glyphWidth + x) * 4;
                target[at] = color.B; target[at + 1] = color.G; target[at + 2] = color.R; target[at + 3] = 255;
            }
        }
        byte[] GlyphFrame(Color background)
        {
            var target = new byte[glyphWidth * glyphHeight * 4];
            FillGlyph(target, new Rectangle(0, 0, glyphWidth, glyphHeight), background);
            return target;
        }
        var darkTie = GlyphFrame(Colors.White);
        var darkOutlier = GlyphFrame(Colors.White);
        var lightTie = GlyphFrame(Colors.Black);
        var lightOutlier = GlyphFrame(Colors.Black);
        foreach (int x in new[] { 50, 100, 150 })
        {
            FillGlyph(darkTie, new Rectangle(x, 50, 6, 6), Color.FromRgb(60, 0, 0));
            FillGlyph(darkTie, new Rectangle(x, 50, 1, 1), Color.FromRgb(0, 60, 0));
            FillGlyph(darkOutlier, new Rectangle(x, 50, 6, 6), Color.FromRgb(60, 0, 0));
            FillGlyph(darkOutlier, new Rectangle(x, 50, 1, 1), Color.FromRgb(0, 61, 0));
            FillGlyph(lightTie, new Rectangle(x, 50, 6, 6), Color.FromRgb(224, 224, 250));
            FillGlyph(lightTie, new Rectangle(x, 50, 1, 1), Color.FromRgb(224, 250, 224));
            FillGlyph(lightOutlier, new Rectangle(x, 50, 6, 6), Color.FromRgb(224, 224, 250));
            FillGlyph(lightOutlier, new Rectangle(x, 50, 1, 1), Color.FromRgb(224, 249, 224));
        }
        Require(SourceStyleCache.MeasureGlyphs(darkTie, glyphWidth, glyphHeight).Foreground == Color.FromRgb(55, 5, 0),
            "Dark equal-brightness cores select the earliest BFS pixels at the cutoff.");
        Require(SourceStyleCache.MeasureGlyphs(darkOutlier, glyphWidth, glyphHeight).Foreground == Color.FromRgb(60, 0, 0),
            "A brighter dark-core pixel is excluded before equal-brightness pixels.");
        Require(SourceStyleCache.MeasureGlyphs(lightTie, glyphWidth, glyphHeight).Foreground == Color.FromRgb(224, 226, 247),
            "Light equal-brightness cores select the earliest BFS pixels at the cutoff.");
        Require(SourceStyleCache.MeasureGlyphs(lightOutlier, glyphWidth, glyphHeight).Foreground == Color.FromRgb(224, 224, 250),
            "A darker light-core pixel is excluded before equal-brightness pixels.");

        byte[] SampleFrame(int side)
        {
            var frame = new byte[side * side * 4];
            Array.Fill(frame, (byte)255);
            foreach (int left in new[] { 40, 100, 160 })
                for (int y = 40; y < 64; y++) for (int x = left; x < left + 24; x++)
                {
                    int at = (y * side + x) * 4;
                    frame[at] = 96; frame[at + 1] = 64; frame[at + 2] = 32;
                }
            return frame;
        }
        var smallSample = SampleFrame(240); var largeSample = SampleFrame(512);
        var smallCache = new SourceStyleCache(); smallCache.BeginFrame(new object());
        var smallEvidence = smallCache.Get(smallSample, 240, 240, new Rectangle(0, 0, 240, 240), default);
        Require(smallEvidence.SampleStride == 1 && smallCache.AnalyzedPixels == 57_600
            && smallEvidence.LetterHeight == 24 && smallEvidence.Foreground == Color.FromRgb(32, 64, 96),
            "A stride-one row copy preserves the literal24px colored glyphs and all BGRA channels.");
        var largeCache = new SourceStyleCache(); largeCache.BeginFrame(new object());
        var largeEvidence = largeCache.Get(largeSample, 512, 512, new Rectangle(0, 0, 512, 512), default);
        Require(largeEvidence.SampleStride == 2 && largeCache.AnalyzedPixels == 65_536
            && largeEvidence.LetterHeight == 24 && largeEvidence.Foreground == Color.FromRgb(32, 64, 96),
            "A stride-two sample preserves the same literal24px colored glyphs and all BGRA channels.");
        largeSample[(512 + 1) * 4] = 254;
        largeCache.BeginFrame(new object());
        largeCache.Get(largeSample, 512, 512, new Rectangle(0, 0, 512, 512), default);
        Require(largeCache.AnalysisCount == 2, "An unsampled pixel still invalidates the full-context hash.");
        var sampleWatch = Stopwatch.StartNew();
        for (int i = 0; i < 2; i++)
        {
            var sampleCache = new SourceStyleCache(); sampleCache.BeginFrame(new object());
            sampleCache.Get(smallSample, 240, 240, new Rectangle(0, 0, 240, 240), default);
            sampleCache.Get(largeSample, 512, 512, new Rectangle(0, 0, 512, 512), default);
        }
        sampleWatch.Stop();
        Require(sampleWatch.ElapsedMilliseconds < 3000,
            $"Four cold bounded source measurements exceeded3000ms: {sampleWatch.Elapsed.TotalMilliseconds:F1}ms.");
        Console.WriteLine($"PASS source sampling: stride1 and stride2 literal BGRA/height, unsampled hash, four cold measurements {sampleWatch.Elapsed.TotalMilliseconds:F1}ms (<3000ms).");

        var fragments = Frame();
        var columnSource = new Rectangle(50, 20, 30, 160);
        // The repeated 24px main pieces qualify the seed; disconnected 12px radicals
        // complete each actual 30px glyph. Neither word text nor OCR character count is used.
        foreach (int y in new[] { 24, 124 })
        {
            Fill(fragments, new Rectangle(56, y, 24, 24), Colors.Black);
            Fill(fragments, new Rectangle(50, y + 18, 4, 12), Colors.Black);
        }
        var complete = SourceStyleCache.MeasureRegionGeometry(fragments, width, height, columnSource, columnSource).Evidence;
        Require(complete.LetterHeight == 30 && complete.Footprint == new Rect(50, 24, 30, 130)
            && complete.Vertical is null && complete.Role is null && !complete.GlyphOwnership,
            "Disconnected same-core radicals complete literal 30px glyphs / 30x130 bounds without inventing a vertical flag, role or ownership.");

        var multicolor = Frame();
        Fill(multicolor, new Rectangle(50, 50, 20, 40), Colors.Black);
        Fill(multicolor, new Rectangle(100, 50, 20, 40), Colors.White);
        Fill(multicolor, new Rectangle(150, 50, 20, 40), Colors.White);
        var multicolorLine = SourceStyleCache.MeasureRegionGeometry(multicolor, width, height, source, source).Evidence;
        Require(multicolorLine.LetterHeight == 40 && multicolorLine.Footprint == new Rect(50, 50, 120, 40),
            "Mixed black/white lettering recovers all three literal40px glyphs, excluding the5px OCR padding.");
        var inverseMulticolor = (byte[])multicolor.Clone();
        Fill(inverseMulticolor, new Rectangle(50, 50, 20, 40), Colors.White);
        Fill(inverseMulticolor, new Rectangle(100, 50, 20, 40), Colors.Black);
        Fill(inverseMulticolor, new Rectangle(150, 50, 20, 40), Colors.Black);
        var inverseLine = SourceStyleCache.MeasureRegionGeometry(inverseMulticolor, width, height, source, source).Evidence;
        Require(inverseLine.LetterHeight == 40 && inverseLine.Footprint == new Rect(50, 50, 120, 40),
            "Mixed-polarity completion also retains a lone white glyph alongside repeated black glyphs.");
        Fill(multicolor, new Rectangle(185, 35, 20, 65), Colors.Black);
        var mixedOrnament = SourceStyleCache.MeasureRegionGeometry(multicolor, width, height, ornamentSource, ornamentSource).Evidence;
        Require(mixedOrnament.LetterHeight == 40 && mixedOrnament.Footprint == new Rect(50, 50, 120, 40),
            "A larger ornament stays outside the complete mixed-polarity lettering footprint.");
        var greyInk = Frame(); Fill(greyInk, new Rectangle(0, 0, width, height), Colors.White);
        for (int x = 50; x <= 150; x += 50)
            Fill(greyInk, new Rectangle(x, 50, 20, 40), Color.FromRgb(96, 96, 96));
        Require(SourceStyleCache.MeasureRegionGeometry(greyInk, width, height, source, source).Evidence.Footprint
            == new Rect(50, 50, 120, 40), "Repeated grey ink on white paper is geometry; the same grey as a crop-edge ground is not.");

        var chromatic = Frame();
        var pink = Color.FromRgb(231, 87, 151);
        for (int y = 50; y <= 170; y += 60) Fill(chromatic, new Rectangle(50, y, 20, 40), pink);
        Fill(chromatic, new Rectangle(110, 60, 20, 40), pink);
        var incomplete = new Rectangle(45, 105, 30, 110);
        var context = new Rectangle(20, 20, 130, 220);
        var extended = SourceStyleCache.MeasureRegionGeometry(chromatic, width, height, incomplete, context);
        Require(extended.Evidence.LetterHeight == 40 && extended.Evidence.Footprint == new Rect(50, 50, 20, 160),
            "A same-colour column continues past an incomplete OCR seed; off-column art is excluded.");
        var unrelated = (byte[])chromatic.Clone();
        Fill(unrelated, new Rectangle(110, 120, 20, 40), pink);
        var isolatedArt = SourceStyleCache.MeasureRegionGeometry(unrelated, width, height, incomplete, context).Evidence;
        Require(isolatedArt.Footprint == new Rect(50, 50, 20, 160),
            "Same-height off-column art with no connected seed must not extend the lettering footprint.");
        var distant = Frame();
        foreach (int y in new[] { 55, 90, 195 }) Fill(distant, new Rectangle(50, y, 20, 20), pink);
        var seed = new Rectangle(45, 50, 30, 75);
        var seededOnly = SourceStyleCache.MeasureRegionGeometry(distant, width, height, seed, context).Evidence;
        Require(seededOnly.Footprint == new Rect(50, 55, 20, 55),
            "A distant same-height component aligned with the seed but separated by more than two glyph heights is not lettering.");
        var between = Frame();
        foreach (int y in new[] { 30, 210 }) Fill(between, new Rectangle(76, y, 20, 20), pink);
        Fill(between, new Rectangle(70, 120, 10, 20), pink);
        var longSeed = new Rectangle(80, 20, 20, 220);
        var separatedArt = SourceStyleCache.MeasureRegionGeometry(between, width, height, longSeed,
            new Rectangle(40, 20, 100, 220)).Evidence;
        Require(separatedArt.Footprint == new Rect(76, 30, 20, 200),
            "An unseeded component between distant seeds must connect to a seed, not just their combined bounds.");
        Require(extended.SampledPixels <= 65_536, "Both geometry passes share the65,536-pixel region budget.");
        var bounded = SourceStyleCache.MeasureRegionGeometry(chromatic, width, height, incomplete, context, 1024);
        Require(bounded.SampledPixels <= 1024, "A caller's remaining frame budget bounds both passes before allocation.");
        Require(SourceStyleCache.MeasureRegionGeometry(chromatic, width, height, incomplete, context, 63).SampledPixels == 0,
            "An exhausted frame budget does no pixel work.");

        var art = Frame(); Fill(art, new Rectangle(50, 50, 120, 40), Colors.Black);
        Require(SourceStyleCache.MeasureRegionGeometry(art, width, height, source, source).Evidence.Footprint is null,
            "A single solid art block is not repeated lettering.");
        var transparent = (byte[])pixels.Clone(); transparent[(45 * width + 45) * 4 + 3] = 0;
        Require(SourceStyleCache.MeasureRegionGeometry(transparent, width, height, source, source).Evidence.Footprint is null,
            "Transparent source pixels cannot qualify geometry.");
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        bool cancelled = false;
        try { SourceStyleCache.MeasureRegionGeometry(pixels, width, height, source, source, token: cancellation.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        Require(cancelled, "Region geometry observes cancellation before pixel work.");
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 32; i++) SourceStyleCache.MeasureRegionGeometry(chromatic, width, height, incomplete, context);
        watch.Stop();
        Require(watch.ElapsedMilliseconds < 3000, $"32bounded geometry measurements exceeded3000ms: {watch.Elapsed.TotalMilliseconds:F1}ms.");
        Console.WriteLine($"PASS own-region geometry: literal40px/120x40, chromatic seed extension, art/value/budget/cancellation;32 measurements {watch.Elapsed.TotalMilliseconds:F1}ms (<3000ms).");
        watch.Restart();
        for (int i = 0; i < 3; i++)
        {
            SourceStyleCache.MeasureRegionGeometry(pixels, width, height, source, source);
            SourceStyleCache.MeasureRegionGeometry(greyInk, width, height, source, source);
            SourceStyleCache.MeasureRegionGeometry(art, width, height, source, source);
            SourceStyleCache.MeasureRegionGeometry(chromatic, width, height, incomplete, context);
        }
        watch.Stop();
        Require(watch.ElapsedMilliseconds < 1000, $"12 mixed region geometry probes exceeded1000ms: {watch.Elapsed.TotalMilliseconds:F1}ms.");
        Console.WriteLine($"PASS region geometry frame budget: 12 mixed probes {watch.Elapsed.TotalMilliseconds:F1}ms (<1000ms).");
        watch.Restart();
        for (int i = 0; i < 3; i++)
        {
            SourceStyleCache.MeasureGlyphs(darkTie, glyphWidth, glyphHeight);
            SourceStyleCache.MeasureGlyphs(darkOutlier, glyphWidth, glyphHeight);
            SourceStyleCache.MeasureGlyphs(lightTie, glyphWidth, glyphHeight);
            SourceStyleCache.MeasureGlyphs(lightOutlier, glyphWidth, glyphHeight);
        }
        watch.Stop();
        Require(watch.ElapsedMilliseconds < 1000, $"12 mixed glyph measurements exceeded1000ms: {watch.Elapsed.TotalMilliseconds:F1}ms.");
        Console.WriteLine($"PASS glyph measurement frame budget: 12 mixed probes {watch.Elapsed.TotalMilliseconds:F1}ms (<1000ms).");
    }
}
