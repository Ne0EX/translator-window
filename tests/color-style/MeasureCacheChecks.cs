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
        var inkCache = new SourceStyleCache(); inkCache.BeginFrame(new object());
        var inkRegion = region with { Ownership = new OwnershipMask(ownership.Bounds, (byte[])labels.Clone(), kind: "ink") };
        var ink = inkCache.Get(pixels, 600, 400, inkRegion, default);
        for (int i = 0; i < 20; i++)
            Require(ReferenceEquals(ink, inkCache.Get(pixels, 600, 400, inkRegion, default)),
                "Repeated ink callbacks reuse evidence without exhausting the frame budget.");
        Require(inkCache.AnalysisCount == 1 && inkCache.AnalyzedPixels == 60_000,
            "Repeated ink callbacks sample the crop only once.");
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
        Require(resolved[0]!.Weight == 1 && resolved[3]!.Weight == 2
            && resolved[0]!.WeightIsRelative && resolved[3]!.WeightIsRelative && !resolved[4]!.WeightIsRelative,
            "Three measured body samples normalize fill weight independently of outlines.");
        var twice = SourceStyleCache.ForPage(resolved, regions, balloons, bands, 600);
        Require(twice[0]!.Weight == 1 && twice[3]!.Weight == 2 && twice[3]!.WeightIsRelative,
            "Already relative page weights remain relative without being normalized a second time.");
        var absolute = SourceStyleCache.ForPage(new SourceStyleEvidence?[] { new(LetterHeight: 20, Weight: .125) },
            regions.Take(1).ToArray(), new[] { true }, new[] { false }, 600);
        Require(absolute[0]!.Weight == .125 && !absolute[0]!.WeightIsRelative,
            "Without three body weights, 0.125 remains an explicitly absolute stroke-to-height ratio.");
        evidence[4] = new SourceStyleEvidence(LetterHeight: 30);
        Require(SourceStyleCache.ForPage(evidence, regions, balloons, bands, 600)[4]!.Role == LetteringRole.Display,
            "A 1.5-times sample cannot claim Title from scale alone when balloons are present.");
        Require(SourceStyleCache.ForPage(evidence, regions, new bool[8], bands, 600)[4]!.Role == LetteringRole.Display,
            "Missing container analysis is not evidence that a page has no balloons.");
        Require(SourceStyleCache.ForPage(evidence, regions, new bool[8], bands, 600, containersKnown: true)[4]!.Role == LetteringRole.Title,
            "Top third and no balloons supplies the second title cue.");
        CheckMeasureCacheRecovery();
        CheckScaledOwnershipAlignment();
        Console.WriteLine("PASS: check-measure cache: stride 2/60000 samples, transient masks, immutable callbacks, complete proofs, 256 entries; independent source roles, relative weight, legacy stroke isolation and mask recovery.");
    }

    private static void CheckScaledOwnershipAlignment()
    {
        var raster = MeasurementRaster();
        const int width = 600, height = 340, scale = 2;
        var bounds = new Rectangle(31, 27, raster.Width * scale, raster.Height * scale);
        var pixels = Enumerable.Repeat((byte)185, width * height * 4).ToArray();
        for (int at = 3; at < pixels.Length; at += 4) pixels[at] = 255;
        for (int y = 0; y < raster.Height; y++) for (int x = 0; x < raster.Width; x++)
            Array.Copy(raster.Pixels, (y * raster.Width + x) * 4, pixels,
                ((bounds.Top + y * scale) * width + bounds.Left + x * scale) * 4, 4);
        var region = new TextRegion("display", bounds) {
            Ownership = new OwnershipMask(bounds, raster.Labels, scale: scale) };
        var cache = new SourceStyleCache(); cache.BeginFrame(new object());
        var result = cache.Get(pixels, width, height, region, default);
        Require(result.GlyphOwnership && result.SampleStride == 2
            && result.Fill?.Stops[0] == System.Windows.Media.Color.FromRgb(220, 35, 45),
            $"Scale-2 labels at odd x/y origins sample the literal red glyphs on the same grid as their pixels: ownership={result.GlyphOwnership}, stride={result.SampleStride}, fill={result.Fill?.Stops[0]}, reasons={string.Join(',', result.UnknownReasons ?? Array.Empty<string>())}.");
        pixels[0] = 186;
        cache.BeginFrame(new object()); cache.Get(pixels, width, height, region, default);
        Require(cache.AnalysisCount == 2, "Changing the clipped image corner invalidates the scale-2 crop proof.");
        pixels[2 * width * 4] = 186;
        cache.BeginFrame(new object()); cache.Get(pixels, width, height, region, default);
        Require(cache.AnalysisCount == 3, "Changing the clipped left edge below the first row invalidates the scale-2 crop proof.");
    }

    private static void CheckMeasureCacheRecovery()
    {
        var raster = MeasurementRaster(background: "gradient");
        var bounds = new Rectangle(0, 0, raster.Width, raster.Height);
        TextRegion Region() => new("display", bounds) { Ownership = new OwnershipMask(bounds, (byte[])raster.Labels.Clone()) };

        var cache = new SourceStyleCache(); cache.BeginFrame(new object());
        var clipped = Region();
        Require(cache.Get(raster.Pixels, raster.Width - 1, raster.Height, clipped, default) == SourceStyleEvidence.Unknown
            && cache.AnalysisCount == 0 && cache.ProofCount == 0,
            "An out-of-frame crop publishes Unknown without a cached proof.");
        var recovered = cache.Get(raster.Pixels, raster.Width, raster.Height, clipped, default);
        Require(recovered.GlyphOwnership && recovered.Fill?.Stops[0] == System.Windows.Media.Color.FromRgb(220, 35, 45),
            "A corrected crop in the same frame still has its unconsumed labels and recovers the literal red fill.");
        Require(recovered.NormalizedStroke is null && recovered.Weight is > .15 and < .18 && !recovered.WeightIsRelative,
            "Gradient-ground lettering has no legacy perimeter ratio; its independent ridge weight remains absolute 1/6.");
        var hierarchy = CaptionStyles.Hierarchies(new SourceStyleEvidence?[] {
            new(LetterHeight: 20, NormalizedStroke: .05), new(LetterHeight: 20, NormalizedStroke: .05),
            new(LetterHeight: 20, NormalizedStroke: .05), recovered });
        Require(hierarchy[3] == CaptionHierarchy.Title,
            "A 48px display with ridge weight 1/6 cannot become Shout against 20px bodies with legacy ratio 0.05.");

        cache = new SourceStyleCache(); cache.BeginFrame(new object());
        var shortPixels = Region();
        Require(cache.Get(Array.Empty<byte>(), raster.Width, raster.Height, shortPixels, default) == SourceStyleEvidence.Unknown,
            "An incomplete pixel buffer abstains before consuming ownership.");
        Require(cache.Get(raster.Pixels, raster.Width, raster.Height, shortPixels, default).GlyphOwnership,
            "A complete replacement pixel buffer can measure the retained labels in the same frame.");

        cache = new SourceStyleCache(); cache.BeginFrame(new object());
        var consumed = Region(); consumed.Ownership!.TakeLabels();
        var fallback = cache.Get(raster.Pixels, raster.Width, raster.Height, consumed, default);
        Require(!fallback.GlyphOwnership && fallback.Weight is null && cache.ProofCount == 1,
            "A discarded ownership plane gives flat-only evidence and cannot claim a glyph mask.");
        var fresh = cache.Get(raster.Pixels, raster.Width, raster.Height, Region(), default);
        Require(fresh.GlyphOwnership && fresh.Weight is > .15 and < .18 && cache.AnalysisCount == 2 && cache.ProofCount == 2,
            "Fresh labels with the same mask hash replace the flat-only fallback instead of hitting a poisoned mask proof.");
        cache.BeginFrame(new object());
        var proved = cache.Get(raster.Pixels, raster.Width, raster.Height, consumed, default);
        Require(proved.GlyphOwnership && proved.Fill?.Stops[0] == System.Windows.Media.Color.FromRgb(220, 35, 45)
            && cache.AnalysisCount == 2,
            "A consumed plane can reuse the exact glyph proof when the source pixels and mask hash are unchanged.");

        cache = new SourceStyleCache(); cache.BeginFrame(new object());
        var consumedInk = new TextRegion("display", bounds) { Ownership = new OwnershipMask(bounds, (byte[])raster.Labels.Clone(), kind: "ink") };
        consumedInk.Ownership.TakeLabels();
        cache.Get(raster.Pixels, raster.Width, raster.Height, consumedInk, default);
        var freshInk = consumedInk with { Ownership = new OwnershipMask(bounds, (byte[])raster.Labels.Clone(), kind: "ink") };
        cache.Get(raster.Pixels, raster.Width, raster.Height, freshInk, default);
        Require(cache.AnalysisCount == 2 && cache.ProofCount == 2,
            "A consumed ink fallback does not prevent fresh labels from being measured in the same frame.");

        cache = new SourceStyleCache(); cache.BeginFrame(new object());
        var white = Enumerable.Repeat((byte)255, 256 * 256 * 4).ToArray();
        for (int index = 0; index < 16; index++)
            cache.Get(white, 256, 256, new TextRegion("budget", new Rectangle(index, 0, 1, 1))
                { SourceEvidenceBounds = new Rectangle(0, 0, 256, 256) }, default);
        var deferred = Region();
        Require(cache.Get(raster.Pixels, raster.Width, raster.Height, deferred, default) == SourceStyleEvidence.Unknown,
            "Sixteen 65536px samples exhaust the literal 1048576px frame budget.");
        cache.BeginFrame(new object());
        var nextFrame = cache.Get(raster.Pixels, raster.Width, raster.Height, deferred, default);
        Require(nextFrame.GlyphOwnership && nextFrame.Fill?.Stops[0] == System.Windows.Media.Color.FromRgb(220, 35, 45),
            "A fresh frame budget measures the labels retained by the previous budget early return.");

        var page = Enumerable.Repeat((byte)255, 600 * 400 * 4).ToArray();
        void Box(int left, int top, int boxWidth, int boxHeight, byte b, byte g, byte r)
        {
            for (int y = top; y < top + boxHeight; y++) for (int x = left; x < left + boxWidth; x++)
            { int at = (y * 600 + x) * 4; page[at] = b; page[at + 1] = g; page[at + 2] = r; }
        }
        for (int glyph = 0; glyph < 8; glyph++) Box(40 + glyph % 4 * 60, 40 + glyph / 4 * 120, 40, 80, 10, 10, 10);
        // The plate bleeds off the page edge like a banner, so the page context is unqualified ground measured by glyph cores.
        Box(360, 100, 240, 140, 127, 135, 230);
        for (int glyph = 0; glyph < 4; glyph++) Box(400 + glyph * 24, 150, 12, 24, 255, 255, 255);
        var whole = new Rectangle(0, 0, 600, 400);
        cache = new SourceStyleCache(); cache.BeginFrame(new object());
        var context = cache.Get(page, 600, 400, whole, default);
        var plate = cache.Get(page, 600, 400, new TextRegion("白", new Rectangle(394, 144, 96, 36)) { SourceEvidenceBounds = whole }, default);
        var paper = cache.Get(page, 600, 400, new TextRegion("黒", new Rectangle(30, 30, 240, 220)) { SourceEvidenceBounds = whole }, default);
        Require(context.Foreground is { R: < 64 } && plate.Foreground is { R: > 224 } && paper.Foreground == context.Foreground,
            $"Light cores in a region's own box overrule the dark ink its wider context measured; agreeing regions keep the context ({context.Foreground}, {plate.Foreground}, {paper.Foreground}).");
        // Three 60000-sample page crops are charged so far; the two own-box probes (5184 + 21584) must not be. Fill the primary
        // budget with page crops until 28576 samples remain, then a 16900-sample crop fits only if the probes were not charged.
        for (int k = 1; k <= (SourceStyleCache.MaxFramePixels - 180_000) / 60_000; k++)
            cache.Get(page, 600, 400, new Rectangle(0, 0, 600, 400 - k), default);
        Require(cache.Get(page, 600, 400, new Rectangle(40, 40, 100, 100), default) != SourceStyleEvidence.Unknown,
            "Own-box polarity probes draw on their own allowance, never on the frame's primary measurement budget.");
    }
}
