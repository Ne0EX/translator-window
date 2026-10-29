using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckFaceMatches()
    {
        var selected = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" }) with { AutoStyling = true };
        const string target = "เวทมนตร์และดาบ";
        SourceStyleEvidence Probe(string family, FontWeight weight)
        {
            var face = new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal);
            Require(face.TryGetGlyphTypeface(out var glyph) && glyph.CharacterToGlyphMap.ContainsKey(0x65e5), family + " needs real Japanese glyphs.");
            var measured = FaceVectorChecks.Measure(face, new[] { "春夏秋冬山川草木天地自然" }).Vector;
            return new SourceStyleEvidence(Weight: measured.Weight, FaceVector: measured, Role: LetteringRole.Title,
                RoleCue: "double-body-scale", LetterHeight: 64, Footprint: new Rect(0, 0, 640, 160));
        }
        var mincho = Probe("Yu Mincho", FontWeights.Normal);
        var gothic = Probe("Yu Gothic", FontWeights.Bold);
        var failures = new System.Collections.Generic.List<string>();
        var minchoMatch = ThaiFaceMatcher.Match(selected, mincho, target);
        Console.WriteLine($"MATCH Yu Mincho: {minchoMatch.Match}");
        if (!(minchoMatch.Typeface == "Trirong" && minchoMatch.Match is
            { AbstainReason: null, FileSha256.Length: 64, Distance: < .45, Margin: >= .08 }))
            failures.Add("Yu Mincho must match Trirong with the literal distance/margin gates, not its role default.");
        var gothicMatch = ThaiFaceMatcher.Match(selected, gothic, target);
        Console.WriteLine($"MATCH Yu Gothic Bold: {gothicMatch.Match}");
        if (!(gothicMatch.Typeface == "Kanit" && gothicMatch.Weight == FontWeights.Bold && gothicMatch.Match is
            { Family: "Kanit", Weight: 700, AbstainReason: "margin-floor", Fit: "role-default", Distance: null,
                FileSha256.Length: 64, BestCandidateDistance: < .45, RunnerUpDistance: not null, Margin: >= 0 and < .08 }
            && ThaiFaceMatcher.KnownDimensions(gothic) >= 2))
            failures.Add("Yu Gothic Bold's measured separation below .08 must abstain at the margin floor to the Kanit Bold role default.");
        var noisePixels = new byte[128 * 128 * 4]; var noiseLabels = new byte[128 * 128];
        var random = new Random(711);
        for (int i = 0; i < noiseLabels.Length; i++)
        { noisePixels[i * 4] = (byte)random.Next(256); noisePixels[i * 4 + 1] = (byte)random.Next(256); noisePixels[i * 4 + 2] = (byte)random.Next(256); noisePixels[i * 4 + 3] = 255; }
        var noise = SourceStyleMeasurements.Measure(noisePixels, 128, 128, noiseLabels) with { Role = LetteringRole.Title, LetterHeight = 64, Footprint = new Rect(0, 0, 640, 160) };
        var abstained = ThaiFaceMatcher.Match(selected, noise, target);
        Require(abstained is { Typeface: "Kanit", Match.AbstainReason: "insufficient-dimensions" } && abstained.Weight == FontWeights.Bold,
            "Unowned noise must abstain to Kanit Bold with its actual reason.");
        const double inkHeightPerEm = .917724609375;
        double?[] Ratios(params double[] em) => em.Select(value => (double?)(value / inkHeightPerEm)).ToArray();
        var withRidges = noise with { LineRidgeRatios = Ratios(.043) };
        var ridgedMatch = ThaiFaceMatcher.Match(selected, withRidges, target);
        Require(withRidges.Role == noise.Role && withRidges.Footprint == noise.Footprint && withRidges.StrokeEm == noise.StrokeEm
            && ridgedMatch.Typeface == abstained.Typeface && ridgedMatch.Weight == abstained.Weight,
            "Ambiguous line-ridge evidence cannot alter the role, footprint, weight or chosen face.");
        Require(ThaiFaceMatcher.LineRidgeWeight(Ratios(.034722222222222224)) == 300
            && ThaiFaceMatcher.LineRidgeWeight(Ratios(.0546875)) == 400
            && ThaiFaceMatcher.LineRidgeWeight(Ratios(.09126483072035382)) == 700,
            "Measured Japanese class centers select Light, Regular and Bold.");
        Require(ThaiFaceMatcher.LineRidgeWeight(Ratios((.034722222222222224 + .0546875) / 2)) is null
            && ThaiFaceMatcher.LineRidgeWeight(Ratios((.0546875 + .09126483072035382) / 2)) is null
            && ThaiFaceMatcher.LineRidgeWeight(Ratios(.0546875, .09126483072035382)) is null
            && ThaiFaceMatcher.LineRidgeWeight(new double?[] { null, null }) is null
            && ThaiFaceMatcher.LineRidgeWeight(Ratios(.5)) is null
            && ThaiFaceMatcher.LineRidgeWeight(new double?[] { .06, double.NaN }) is null,
            "Class ties, inconsistent, absent, unsupported and invalid measurements abstain.");
        Require(ThaiFaceMatcher.LineRidgeWeight(new double?[] { .0546875 / inkHeightPerEm, null }) == 400,
            "An independently qualified line remains usable when another line is below measurement resolution.");
        var measuredLines = noise with { LineRidgeRatios = Ratios(.0546875, .0546875) };
        var regularMatch = ThaiFaceMatcher.Match(selected, measuredLines, target);
        Require(regularMatch.Weight == FontWeights.Normal && regularMatch.Typeface == "Kanit"
            && measuredLines.Role == noise.Role && measuredLines.Footprint == noise.Footprint,
            "Regular source line measurements select bundled Regular without changing role or footprint.");
        var lockedWeight = selected with { Weight = FontWeights.Bold,
            Choices = new CaptionStyleOptions(CaptionRole.Auto, Weight: CaptionWeight.Bold) };
        Require(ThaiFaceMatcher.Match(lockedWeight, measuredLines, target).Weight == FontWeights.Bold,
            "Explicit weight wins over the line estimate.");
        var thinFace = ThaiFonts.Faces.Where(face => face.Family == "Kanit" && face.StrokeEm is > 0).OrderBy(face => face.Weight).First();
        var thinEvidence = noise with { StrokeEm = thinFace.StrokeEm / ThaiFonts.CrossScriptFactor };
        var independentlyMeasured = measuredLines with { StrokeEm = thinEvidence.StrokeEm };
        Require(ThaiFaceMatcher.Match(selected, independentlyMeasured, target).Weight.ToOpenTypeWeight() == thinFace.Weight,
            "A qualified stroke measurement takes precedence over the line-ridge estimate.");
        // Forcing every candidate to 700 also changes the measured family separation.
        var unresolved = mincho with { Weight = .01, StrokeEm = null, LineRidgeRatios = new double?[] { null, null } };
        var unresolvedMatch = ThaiFaceMatcher.Match(selected, unresolved, target);
        Console.WriteLine($"MATCH unresolved: {unresolvedMatch.Match}");
        Require(unresolvedMatch.Typeface == "Kanit" && unresolvedMatch.Weight == FontWeights.Bold
            && unresolvedMatch.Match is { AbstainReason: "margin-floor", Fit: "role-default", Margin: >= 0 and < .08 },
            "Unresolved Mincho line weight keeps the role-default weight and respects the family margin floor.");
        var trirongBold = ThaiFonts.Faces.Single(face => face.Family == "Trirong" && face.Weight == 700);
        var unresolvedKnownFace = unresolved with { FaceVector = trirongBold.Vector };
        var unresolvedKnownMatch = ThaiFaceMatcher.Match(selected, unresolvedKnownFace, target);
        Require(unresolvedKnownMatch.Typeface == "Trirong" && unresolvedKnownMatch.Weight == FontWeights.Bold
            && unresolvedKnownMatch.Match is { Weight: 700, Distance: 0, Margin: >= .08, AbstainReason: null, Fit: "first-fit" },
            "Known Trirong Bold descriptors keep their face and role-default weight when line weight abstains, ignoring the low legacy weight prior.");
        Require(ThaiFaceMatcher.Match(lockedWeight, unresolvedKnownFace, target).Weight == FontWeights.Bold
            && ThaiFaceMatcher.Match(selected, unresolvedKnownFace with { StrokeEm = thinEvidence.StrokeEm }, target).Weight != FontWeights.Bold,
            "Explicit and independently measured weights still take precedence when line weight abstains.");
        var bodyLines = measuredLines with { Role = LetteringRole.Body };
        var bodyWithoutLines = noise with { Role = LetteringRole.Body };
        var measuredBody = ThaiFaceMatcher.Match(selected, bodyLines, target);
        var defaultBody = ThaiFaceMatcher.Match(selected, bodyWithoutLines, target);
        Require(measuredBody.Typeface == defaultBody.Typeface && measuredBody.Weight == defaultBody.Weight
            && measuredBody.Match?.AbstainReason == "role-gate" && bodyLines.Footprint == noise.Footprint,
            "Line-ridge evidence preserves the Body role, its default face and weight, and its footprint.");
        var thinDefault = ThaiFaceMatcher.Match(selected, thinEvidence, target);
        Require(thinDefault.Weight.ToOpenTypeWeight() == thinFace.Weight && thinDefault.Match?.AbstainReason == "insufficient-dimensions",
            "Abstention retains independently measured thin weight in the default family.");
        Require(thinDefault.Match is { WeightGap: false } && thinDefault.Match.StrokeEm == thinFace.StrokeEm,
            "An exact measured weight reports its chosen stroke and no gap.");
        var gap = ThaiFaceMatcher.Match(selected, thinEvidence with { StrokeEm = thinEvidence.StrokeEm / 3 }, target);
        Require(gap.Match is { WeightGap: true, StrokeEm: > 0 },
            "A target more than 30 percent thinner than the nearest bundled face records its weight gap.");
        var smallThin = selected with { Typeface = thinFace.Family, Weight = FontWeight.FromOpenTypeWeight(thinFace.Weight) };
        Require(ThaiFaceMatcher.ReadabilityStep(smallThin, .5 / thinFace.StrokeEm!.Value)?.Weight > thinFace.Weight
            && ThaiFaceMatcher.ReadabilityStep(smallThin, 2 / thinFace.StrokeEm.Value) is null
            && ThaiFaceMatcher.ReadabilityStep(smallThin with { Choices = new CaptionStyleOptions(Weight: CaptionWeight.Normal) }, .5) is null,
            "The device-pixel floor steps up only when needed and never changes explicit weight.");
        var floorFace = ThaiFaceMatcher.ReadabilityStep(smallThin, .5 / thinFace.StrokeEm.Value)!;
        Require(ThaiFaceMatcher.WeightGap(thinEvidence, floorFace) && !ThaiFaceMatcher.WeightGap(noise, floorFace),
            "The floor's final face reports its own weight gap, and unknown source weight reports none.");
        Console.WriteLine($"MATCH noise: {abstained.Match}");
        foreach (var role in new[] { LetteringRole.Body, LetteringRole.Aside })
            Require(ThaiFaceMatcher.Match(selected, mincho with { Role = role }, target) is { Typeface: "Leelawadee UI", Match.AbstainReason: "role-gate" },
                "Body and Aside keep the body face even with strong display evidence.");
        var explicitFamily = selected with { Typeface = "Kanit", Choices = new CaptionStyleOptions(CaptionRole.Auto, Typeface: "Kanit") };
        var heavy = ThaiFaceMatcher.Match(explicitFamily, mincho with { Weight = .9 }, target);
        Require(heavy.Typeface == "Kanit" && heavy.Weight == FontWeights.Black && heavy.Match is { AbstainReason: "explicit-family", FileSha256.Length: 64 },
            "An explicit family still permits the independent measured weight to choose Kanit Black.");
        var explicitBoth = explicitFamily with { Choices = explicitFamily.Choices! with { Weight = CaptionWeight.Normal }, Weight = FontWeights.Normal };
        Require(ThaiFaceMatcher.Match(explicitBoth, mincho with { Weight = .9 }, target).Weight == FontWeights.Normal,
            "Explicit Normal wins independently of the source's heavy weight.");
        var synthesized = explicitBoth with { Typeface = "Sriracha", Weight = FontWeights.Bold,
            Choices = new CaptionStyleOptions(CaptionRole.Auto, Typeface: "Sriracha", Weight: CaptionWeight.Bold) };
        Require(ThaiFaceMatcher.Match(synthesized, mincho, target).Match is { Family: "Sriracha", Weight: 700, FileSha256: null },
            "Synthesized Sriracha Bold must not claim the shipped 400-weight file's hash.");
        var noEffects = selected with { Choices = new CaptionStyleOptions(CaptionRole.Auto, Foreground: "#008000", Effect: CaptionEffect.None),
            Foreground = Colors.Green, Effect = CaptionEffect.None };
        var untouched = ThaiFaceMatcher.Match(noEffects, mincho, target);
        Require(untouched.Foreground == Colors.Green && untouched.Effect == CaptionEffect.None,
            "Face matching cannot change explicit foreground or no-effect.");
        var kanit = ThaiFonts.Faces.Single(face => face.Family == "Kanit" && face.Weight == 700);
        var mitr = ThaiFonts.Faces.First(face => face.Family == "Mitr");
        Require(ThaiFaceMatcher.Compare((kanit, .2), (mitr, .2)) < 0
            && ThaiFaceMatcher.Compare((kanit with { Id = "a" }, .2), (kanit with { Id = "b" }, .2)) < 0,
            "An exact tie prefers less decoration, then the stable face id.");
        var contrast = new SourceStyleEvidence(Contrast: 4);
        var known = new FaceVector(null, .25, null, null, null, null, null, null, null);
        Require(Math.Abs(ThaiFaceMatcher.Distance(contrast, known) - Math.Sqrt(.5)) < 1e-12,
            "Weighted L2 uses the literal contrast weight 2, and ignores unknown dimensions.");
        var independent = new SourceStyleEvidence(FaceVector: new FaceVector(null, .4, null, .75, null, null, null, null, null));
        var independentFace = new FaceVector(null, .4, 1, .25, 1, 1, null, null, null);
        Require(ThaiFaceMatcher.KnownDimensions(independent) == 2
            && Math.Abs(ThaiFaceMatcher.Distance(independent, independentFace) - Math.Sqrt(.375)) < 1e-12,
            "A known pointed channel contributes literal 1.5*(.75-.25)^2; unknown round, square and brush channels contribute nothing.");
        var allTerminals = new SourceStyleEvidence(FaceVector: new FaceVector(null, null, 1, 1, 1, 1, null, null, null));
        var opposite = new FaceVector(null, null, 0, 0, 0, 0, null, null, null);
        Require(Math.Abs(ThaiFaceMatcher.Distance(allTerminals, opposite) - Math.Sqrt(6)) < 1e-12,
            "Four terminal channels each contribute the literal 1.5 weight.");
        Require(ThaiFaceMatcher.KnownDimensions(independent with { FaceVector = independent.FaceVector! with { Contrast = null, Brush = .5 } }) == 1,
            "Independent terminal channels remain one dimension group for the two-dimension confidence floor.");
        Console.WriteLine("PASS check-match independent channels: per-channel weights; terminal evidence counts once for confidence.");
        Require(ThaiFaceMatcher.Fits(kanit, "กิ้ กึ๋ กุ่", mincho)
            && !ThaiFaceMatcher.Fits(kanit, "กิ้ กึ๋ กุ่", mincho with { Footprint = new Rect(0, 0, 1, 1) })
            && !ThaiFaceMatcher.Fits(kanit, "กิ้ กึ๋ กุ่", mincho, paint: new CaptionPaint(Colors.Black, null, null, 0,
                new Stroke(Colors.White, 20), null, null, null, null)),
            "Real Thai shaping fits stacked marks and rejects both undersized footprints and paint extending outside them.");
        Require(ThaiFaceMatcher.Match(selected, mincho with { LetterHeight = 17 }, target) is { Typeface: "Kanit", Match.AbstainReason: "size-role-gate" },
            "An effective height below 18px steps down to Kanit with a size-gate reason.");
        Require(ThaiFaceMatcher.Fits(kanit, "\u0e01\u0e34\u0e49", mincho with { Footprint = new Rect(0, 0, 30, 32) }, scale: 1)
            && !ThaiFaceMatcher.Fits(kanit, "\u0e01\u0e34\u0e49", mincho with { Footprint = new Rect(0, 0, 30, 32) }, scale: .5),
            "The same capture-pixel footprint fits at 96 DPI but fails at 192 DPI after converting the floor to capture pixels.");
        Require(ThaiFaceMatcher.Match(selected, mincho with { LetterHeight = 30 }, target, scale: .5).Match?.AbstainReason == "size-role-gate",
            "A 30-capture-pixel letter at 192 DPI is below the literal 18-pixel effective gate.");
        Require(ThaiFaceMatcher.Match(selected, mincho, target, scale: 0).Match?.Fit == "role-default-unfit",
            "An invalid zero display scale cannot start a role-default size search.");
        var kanitTypeface = new Typeface(ThaiFonts.Family("Kanit"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        Require(kanitTypeface.TryGetGlyphTypeface(out var kanitGlyph) && ThaiFonts.IsBundleGlyph("Kanit", kanitGlyph)
            && kanitGlyph.Weight == FontWeights.Bold && kanitGlyph.CharacterToGlyphMap.ContainsKey(0x0e01),
            "The exemplar must render the bundled Kanit Bold Thai glyphs, without font substitution.");
        var measuredKanit = FaceVectorChecks.Measure(kanitTypeface).Vector;
        Require(measuredKanit is { Weight: > .3, Contrast: > .3, Square: > .3 },
            "Rendered Kanit Bold must supply non-default measured stroke, contrast and terminal evidence.");
        var exemplar = mincho with { Weight = measuredKanit.Weight, FaceVector = measuredKanit };
        var exemplarMatch = ThaiFaceMatcher.Match(selected, exemplar, target);
        Console.WriteLine($"MATCH rendered Kanit Bold: {exemplarMatch.Match}");
        Require(exemplarMatch is { Typeface: "Kanit", Match: { Weight: 700, Fit: "first-fit", Distance: 0,
            AbstainReason: null, FileSha256.Length: 64, Margin: >= .08 } } && exemplarMatch.Weight == FontWeights.Bold,
            "Kanit Bold rendered through the measurement path must match Kanit Bold without abstention and complete actual shaping.");
        var unfit = ThaiFaceMatcher.Match(selected, exemplar with { Footprint = new Rect(0, 0, 1, 1) }, target);
        Require(unfit.Typeface == "Kanit" && unfit.Match is { Fit: "role-default-limited", AbstainReason: "top-two-unfit", Distance: null,
            BestCandidate: "Kanit", BestCandidateDistance: 0, Margin: >= .08 },
            "A positive proven fit below the role-default floor keeps Kanit and records the ranked candidate separately.");
        var impossibleDefault = ThaiFaceMatcher.Match(selected, exemplar with { Footprint = new Rect(0, 0, 0, 0) }, target);
        Require(impossibleDefault.Typeface == "Leelawadee UI" && impossibleDefault.Match?.Fit == "role-default-unfit",
            "A zero-area footprint admits no positive shaped fit and keeps the body face.");
        var fahkwang = ThaiFonts.Faces.Single(face => face.Family == "Fahkwang" && face.Weight == 400);
        foreach (string fitFamily in new[] { "Fahkwang", "Trirong" })
        {
            var fitText = new FormattedText("กิ้", System.Globalization.CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                new Typeface(ThaiFonts.Family(fitFamily), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                fitFamily == "Fahkwang" ? 24 : 18, Brushes.Black, 1);
            Console.WriteLine($"FIT METRICS {fitFamily}: line={fitText.Height}, ink={fitText.BuildGeometry(new Point()).Bounds}");
        }
        var shortTitle = exemplar with { Weight = fahkwang.Vector.Weight, FaceVector = fahkwang.Vector, Footprint = new Rect(0, 0, 640, 32) };
        var secondFit = ThaiFaceMatcher.Match(selected, shortTitle, "กิ้");
        Console.WriteLine($"MATCH second-fit: {secondFit.Match}");
        Require(secondFit is { Typeface: "Trirong", Match: { Fit: "second-fit", AbstainReason: null, BestCandidate: "Fahkwang",
                BestCandidateDistance: 0, Distance: > 0 and < .45, Margin: >= .08 } },
            "Fahkwang's stacked mark fails the 32px footprint at its 24px floor; the real Trirong runner-up fits at its 18px floor.");
        var passage = CaptionStyles.ForPassages(selected,
            new[] { exemplar, exemplar with { Foreground = Colors.Red } }, new[] { "one", "one" },
            new[] { target, target }, new[] { "Leelawadee UI" }, out var passageNotes, matchFaces: true);
        Require(passage.All(style => style is { Typeface: "Leelawadee UI", Match: { Family: "Leelawadee UI",
                Distance: null, BestCandidate: "Kanit", AbstainReason: "passage-style-disagreement", Fit: "uniform-fallback" } })
            && passageNotes.All(note => note == "body;emphasis-unreproduced"),
            "A passage treatment disagreement keeps uniform body treatment and preserves the ranked face provenance.");
        var timer = Stopwatch.StartNew();
        for (int repeat = 0; repeat < 10; repeat++)
            for (int caption = 0; caption < 8; caption++)
                Require(ThaiFaceMatcher.Match(selected, exemplar, target).Match?.Fit == "first-fit", "The timing workload must perform real fits.");
        timer.Stop();
        Require(timer.Elapsed.TotalMilliseconds / 10 < 100, "Eight real face matches must stay under 100ms per frame after warmup.");
        Console.WriteLine($"check-match: eight-caption matching {timer.Elapsed.TotalMilliseconds / 10:F2} ms / 100ms; overrides, gates, tie and real mark/paint fits passed.");
        Require(failures.Count == 0, string.Join("\n", failures));
        Console.WriteLine("PASS check-match: literal named cases and matching contract.");
    }
}
