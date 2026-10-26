using System;
using System.Drawing;
using System.Linq;
using System.Windows.Media;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckMeasureCacheAndRoles()
    {
        var pixels = new byte[600 * 400 * 4];
        for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 70; pixels[i + 1] = 90; pixels[i + 2] = 110; pixels[i + 3] = 255; }
        var labels = new byte[580 * 380];
        for (int glyph = 0; glyph < 4; glyph++)
            for (int y = 100; y < 180; y++) for (int x = 60 + glyph * 120; x < 90 + glyph * 120; x++)
            {
                labels[(y - 10) * 580 + x - 10] = 1;
                int at = (y * 600 + x) * 4; pixels[at] = 45; pixels[at + 1] = 35; pixels[at + 2] = 220;
            }
        var ownership = new OwnershipMask(new Rectangle(10, 10, 580, 380), labels);
        var region = new TextRegion("日本語", new Rectangle(10, 10, 580, 380)) { Ownership = ownership };
        var cache = new SourceStyleCache(); object frame = new(); cache.BeginFrame(frame);
        var first = cache.Get(pixels, 600, 400, region, default);
        Require(first.SampleStride == 2 && cache.AnalyzedPixels == 60_000 && ownership.TakeLabels() is null,
            "A large crop samples at stride 2 within 65536 pixels and discards the ownership plane.");
        Require(ReferenceEquals(first, cache.Get(pixels, 600, 400, region, default)) && cache.AnalysisCount == 1,
            "Repeated readiness callbacks preserve measured evidence.");
        cache.BeginFrame(new object());
        var reused = cache.Get(pixels, 600, 400, region, default);
        Require(cache.AnalysisCount == 1 && reused.Fill?.Stops[0] == System.Windows.Media.Color.FromRgb(220, 35, 45),
            "An unchanged capture reuses scalar evidence after the transient mask is gone.");
        pixels[4 * (11 * 600 + 11)]++;
        cache.BeginFrame(new object()); cache.Get(pixels, 600, 400, region, default);
        Require(cache.AnalysisCount == 2, "Even an unsampled changed source pixel must invalidate the complete crop proof.");

        var small = Enumerable.Repeat((byte)255, 12 * 12 * 4).ToArray();
        for (int index = 0; index < 270; index++)
        {
            small[0] = (byte)index; small[1] = (byte)(index >> 8);
            cache.BeginFrame(new object()); cache.Get(small, 12, 12, new Rectangle(2, 2, 8, 8), default);
        }
        Require(cache.ProofCount == 256, "The scalar proof cache retains at most 256 entries.");

        var regions = new[] {
            new TextRegion("本文", new Rectangle(0, 200, 50, 50)), new TextRegion("本文", new Rectangle(60, 200, 50, 50)),
            new TextRegion("本文", new Rectangle(120, 200, 50, 50)), new TextRegion("大文字", new Rectangle(0, 350, 160, 50)),
            new TextRegion("大題", new Rectangle(0, 50, 160, 50)), new TextRegion("第3話", new Rectangle(0, 250, 160, 50)),
            new TextRegion("原作：山田太郎", new Rectangle(0, 400, 160, 50)), new TextRegion("広告", new Rectangle(0, 450, 160, 50))
        };
        var evidence = new SourceStyleEvidence?[] { new(LetterHeight: 20, Weight: .1), new(LetterHeight: 20, Weight: .1),
            new(LetterHeight: 20, Weight: .1), new(LetterHeight: 30, Weight: .2), new(LetterHeight: 40),
            new(LetterHeight: 20), new(LetterHeight: 20), new(LetterHeight: 20) };
        var balloons = new[] { true, true, true, false, false, false, false, false };
        var bands = new[] { false, false, false, false, false, false, false, true };
        var resolved = SourceStyleCache.ForPage(evidence, regions, balloons, bands, 600);
        Require(resolved.Select(value => value!.Role).SequenceEqual(new LetteringRole?[] { LetteringRole.Body, LetteringRole.Body,
            LetteringRole.Body, LetteringRole.Display, LetteringRole.Title, LetteringRole.Heading, LetteringRole.Credit, LetteringRole.Banner }),
            "Source cues distinguish body, display, title, chapter heading, named credit and band.");
        Require(resolved[0]!.Weight == 1 && resolved[3]!.Weight == 2,
            "Three measured body samples normalize fill weight independently of outlines.");
        evidence[4] = new SourceStyleEvidence(LetterHeight: 30);
        Require(SourceStyleCache.ForPage(evidence, regions, balloons, bands, 600)[4]!.Role == LetteringRole.Display,
            "A 1.5-times sample cannot claim Title from scale alone when balloons are present.");
        Require(SourceStyleCache.ForPage(evidence, regions, new bool[8], bands, 600)[4]!.Role == LetteringRole.Display,
            "Missing container analysis is not evidence that a page has no balloons.");
        Require(SourceStyleCache.ForPage(evidence, regions, new bool[8], bands, 600, containersKnown: true)[4]!.Role == LetteringRole.Title,
            "Top third and no balloons supplies the second title cue.");
        Console.WriteLine("PASS: check-measure cache: stride 2/60000 samples, transient masks, immutable callbacks, complete proofs, 256 entries; independent source roles and relative weight.");
    }
}
