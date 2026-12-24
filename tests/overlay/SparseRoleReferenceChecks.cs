using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckSparseRoleReference()
    {
        var regions = new[] { new TextRegion("????", new Rectangle(80, 50, 116, 376)) };
        SourceStyleEvidence? Classify(double height, bool estimate = false, double? reference = null)
            => SourceStyleCache.ForPage(new SourceStyleEvidence?[] {
                new SourceStyleEvidence(LetterHeight: height, ScaleIsEstimate: estimate) },
                regions, new bool[1], new bool[1], 600, bodyReference: reference)[0];
        Require(Classify(116, reference: 24) is { Role: LetteringRole.Title, RoleCue: "double-body-scale" },
            "A qualified lone 116px title versus independent 24px body reference meets the existing double-scale Title cue.");
        var speech = new[] { new TextRegion("\u307e\u305f\u541b\u3068\u3061\u3083\u3093\u3068\u8a71\u3057\u305f\u3044\u3002", new Rectangle(1557, 752, 140, 428)) };
        SourceStyleEvidence? SpeechRole(string text) => SourceStyleCache.ForPage(
            new SourceStyleEvidence?[] { new(LetterHeight: 44) }, new[] { speech[0] with { Text = text } },
            new bool[1], new bool[1], 2088, bodyReference: 20)[0];
        Require(SpeechRole(speech[0].Text)?.Role == LetteringRole.Body,
            "A complete sentence with the control region's two-column geometry is not scale-only display lettering.");
        Require(SourceStyleCache.ForPage(new SourceStyleEvidence?[] { new(LetterHeight: 14) }, speech,
            new bool[1], new bool[1], 2088, bodyReference: 20)[0]?.Role == LetteringRole.Aside,
            "A small sentence retains its scale-based Aside role.");
        Require(SpeechRole("\u5927\u898b\u51fa\u3057")?.Role == LetteringRole.Title,
            "A non-sentence title with the same geometry retains its scale cue.");
        Require(SpeechRole("\u7b2c1\u8a71\u300c\u898b\u51fa\u3057\u3002\u300d")?.Role == LetteringRole.Heading,
            "An explicit chapter heading retains its cue even when it ends with a full stop inside quotation marks.");
        Require(SourceStyleCache.ForPage(new SourceStyleEvidence?[] { new(LetterHeight: 44) }, speech,
            new bool[1], new[] { true }, 2088, bodyReference: 20)[0]?.Role == LetteringRole.Banner,
            "An independently observed display band overrides the sentence scale veto.");
        var credits = new[] { new TextRegion("\u539f\u4f5c\u3002", new Rectangle(10, 10, 40, 20)),
            new TextRegion("\u592a\u90ce", new Rectangle(55, 10, 40, 20)) };
        Require(SourceStyleCache.ForPage(new SourceStyleEvidence?[] { new(LetterHeight: 40), new(LetterHeight: 20) }, credits,
            new bool[2], new bool[2], 200, bodyReference: 20)[0]?.Role == LetteringRole.Credit,
            "An independently observed credit and nearby name override the sentence scale veto.");
        Require(Classify(116) is { Role: null }, "No supplied body reference preserves the sparse baseline role.");
        Require(Classify(35, reference: 24) is { Role: LetteringRole.Body, RoleCue: "body-scale" },
            "35px against 24px body does not reach the literal 1.5x display threshold.");
        Require(Classify(40, reference: 24) is { Role: LetteringRole.Display, RoleCue: "body-scale" },
            "40px against 24px body remains Display without an independent second Title cue.");
        Require(Classify(116, true, 24) is { Role: null }, "An estimated 116px height does not gain a Title role from fallback calibration.");
        Require(Classify(116, reference: double.NaN) is { Role: null }
            && Classify(116, reference: double.PositiveInfinity) is { Role: null }
            && Classify(116, reference: -1) is { Role: null }, "Non-finite or nonpositive body references are Unknown.");
        var dense = SourceStyleCache.ForPage(new SourceStyleEvidence?[] {
            new(LetterHeight: 30), new(LetterHeight: 20), new(LetterHeight: 20), new(LetterHeight: 20) },
            new[] { regions[0], new TextRegion("??", new Rectangle(20, 400, 20, 80)),
                new TextRegion("??", new Rectangle(250, 400, 20, 80)), new TextRegion("??", new Rectangle(300, 400, 20, 80)) },
            new bool[4], new bool[4], 600, bodyReference: 12);
        Require(dense[0] is { Role: LetteringRole.Display, RoleCue: "body-scale" }
            && dense[1]?.Role == LetteringRole.Body && dense[2]?.Role == LetteringRole.Body && dense[3]?.Role == LetteringRole.Body,
            "An independent supplied 12px fallback cannot replace an existing qualified 20px page median.");
    }

    // The first passages of a page can make body lettering look like a title; its face must not outlive that.
    private static void CheckHeldFaceFollowsRole()
    {
        const int width = 1700, height = 400;
        var heights = new[] { 44, 18, 20, 22, 44, 44, 44, 44, 44 };
        var regions = heights.Select((_, i) => new TextRegion(i == 0 ? "見出し" : "本文" + i, i < 4 ? new Rectangle(20 + i * 180, 20, 150, 90)
            : new Rectangle(20 + (i - 4) * 180, 250, 150, 90))).ToArray();
        var pixels = new byte[width * height * 4]; Array.Fill(pixels, (byte)255);
        for (int i = 0; i < regions.Length; i++)
            for (int glyph = 0; glyph < 3; glyph++)
                for (int y = regions[i].Bounds.Top + 10; y < regions[i].Bounds.Top + 10 + heights[i]; y++)
                    for (int x = regions[i].Bounds.Left + 10 + glyph * 45; x < regions[i].Bounds.Left + 20 + glyph * 45; x++)
                    { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
        var frame = BitmapSource.Create(width, height, 144, 144, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto));
        PreparedCaptionStyles Prepare(SubtitleOverlay overlay, int count) => overlay.PrepareCaptionStylesAsync(frame, regions.Take(count).ToArray(),
            Enumerable.Repeat("คำ", count).ToArray(), heights.Take(count).Select(value => (SourceStyleEvidence?)new SourceStyleEvidence(LetterHeight: value)).ToArray(),
            profile, default).GetAwaiter().GetResult();
        var filling = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        var whole = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var early = Prepare(filling, 4);
            var (held, fresh) = (Prepare(filling, regions.Length), Prepare(whole, regions.Length));
            Require(early.Evidence[0]?.Role != fresh.Evidence[0]?.Role, "The first line must change its role when the rest of the page arrives.");
            Require(held.Profiles[0].Match?.Role == fresh.Profiles[0].Match?.Role && held.Profiles[0].Typeface == fresh.Profiles[0].Typeface
                && held.Profiles[0].Weight == fresh.Profiles[0].Weight,
                $"A face chosen for {early.Evidence[0]?.Role} must not stay on {fresh.Evidence[0]?.Role} lettering: {held.Profiles[0].Typeface} {held.Profiles[0].Weight}, "
                + $"a page prepared at once has {fresh.Profiles[0].Typeface} {fresh.Profiles[0].Weight}.");
        }
        finally { filling.Close(); whole.Close(); }
    }

    private static void CheckPreparedBodyReference()
    {
        CheckHeldFaceFollowsRole();
        const int width = 800, height = 400;
        var regions = new[] { new TextRegion("大見出し", new Rectangle(20, 20, 400, 120)),
            new TextRegion("本文", new Rectangle(20, 250, 140, 70)),
            new TextRegion("本文", new Rectangle(250, 250, 140, 70)),
            new TextRegion("本文", new Rectangle(500, 250, 140, 70)) };
        var heights = new[] { 60, 18, 20, 22 };
        var evidence = new SourceStyleEvidence?[4];
        var pixels = new byte[width * height * 4]; Array.Fill(pixels, (byte)255);
        for (int region = 0; region < regions.Length; region++)
        {
            evidence[region] = new SourceStyleEvidence(LetterHeight: heights[region]);
            for (int glyph = 0; glyph < 3; glyph++)
                for (int y = regions[region].Bounds.Top + 10; y < regions[region].Bounds.Top + 10 + heights[region]; y++)
                    for (int x = regions[region].Bounds.Left + 10 + glyph * (region == 0 ? 80 : 35);
                        x < regions[region].Bounds.Left + 10 + glyph * (region == 0 ? 80 : 35) + (region == 0 ? 20 : 8); x++)
                    { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
        }
        Require(regions.Select(region => SourceStyleCache.MeasureRegionGeometry(pixels, width, height,
            region.Bounds, region.Bounds).Evidence.LetterHeight).SequenceEqual(heights.Select(value => (double?)value)),
            "The source pixels independently establish 60/18/20/22px glyphs before page-role preparation.");
        var frame = BitmapSource.Create(width, height, 144, 144, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var targets = new[] { "คำใหญ่", "คำ", "คำ", "คำ" };
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
            with { AutoStyling = true };
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        var reference = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var cold = Stopwatch.StartNew();
            var prepared = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            cold.Stop();
            Require(prepared.Profiles[0].DisplayFit is { BodySize: 19.5 },
                "18/20/22px plain-white body glyphs at 144 DPI calibrate 13 DIP = 19.5 capture pixels; the 60px display is excluded.");
            for (int i = 1; i < regions.Length; i++)
                Require(prepared.Evidence[i] is not null
                    && prepared.Evidence[i]?.Role is not (LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit)
                    && prepared.Hierarchies[i] == CaptionHierarchy.Body && prepared.Profiles[i].DisplayFit is null,
                    "Independent body-floor calibration leaves ordinary body captions outside rich display fitting.");
            Require(overlay.StyleMatchingThreadId != Environment.CurrentManagedThreadId && cold.ElapsedMilliseconds < 3000,
                $"Body calibration stays off dispatcher within 3000ms; got {cold.Elapsed.TotalMilliseconds:F1}ms.");
            int fitCount = overlay.StyleDisplayFitCount;
            var reused = Stopwatch.StartNew();
            var again = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            reused.Stop();
            Require(again.Profiles[0].DisplayFit is { BodySize: 19.5 }
                && fitCount > 0 && overlay.StyleDisplayFitCount == fitCount
                && ReferenceEquals(prepared.Profiles[0].DisplayFit, again.Profiles[0].DisplayFit)
                && prepared.LayoutProfiles!.SequenceEqual(again.LayoutProfiles!)
                && reused.ElapsedMilliseconds < 300,
                $"A repeated callback reuses body measurements within 300ms; got {reused.Elapsed.TotalMilliseconds:F1}ms.");
            var unstyled = reference.PrepareCaptionStylesAsync(frame, regions, targets,
                new SourceStyleEvidence?[regions.Length], profile with { AutoStyling = false }, default).GetAwaiter().GetResult();
            Require(unstyled.Profiles[0].DisplayFit is { BodySize: 19.5 }
                && prepared.Hierarchies.SequenceEqual(unstyled.Hierarchies)
                && prepared.LayoutProfiles!.SequenceEqual(unstyled.LayoutProfiles!),
                "The independently calibrated body reference and placement profiles are identical with source styling on or off.");
            var chapters = regions.ToArray();
            chapters[0] = chapters[0] with { Text = "第1話" };
            var chapter = overlay.PrepareCaptionStylesAsync(frame, chapters, targets, evidence, profile, default).GetAwaiter().GetResult();
            DisplayFit FitOf(PreparedCaptionStyles value) => value.Profiles[0].DisplayFit ?? value.AbstainedDisplayFits![0]!;
            fitCount = overlay.StyleDisplayFitCount;
            var changedTargets = targets.ToArray(); changedTargets[0] = "ชื่อบทใหม่";
            var changedTarget = overlay.PrepareCaptionStylesAsync(frame, chapters, changedTargets, evidence, profile, default).GetAwaiter().GetResult();
            Require(overlay.StyleDisplayFitCount == fitCount + 1 && !Equals(FitOf(chapter), FitOf(changedTarget)),
                "A changed Thai target must not reuse the old heading fit.");
            var revised = chapters.ToArray(); revised[0] = revised[0] with { Text = "第2話" };
            fitCount = overlay.StyleDisplayFitCount;
            overlay.PrepareCaptionStylesAsync(frame, revised, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(overlay.StyleDisplayFitCount == fitCount + 1,
                "A changed source revision invalidates a fit even with the same chapter role, bounds and Thai.");
            fitCount = overlay.StyleDisplayFitCount;
            var fewer = overlay.PrepareCaptionStylesAsync(frame, new[] { chapters[0], chapters[3] },
                new[] { targets[0], targets[3] }, new[] { evidence[0], evidence[3] }, profile, default).GetAwaiter().GetResult();
            Require(overlay.StyleDisplayFitCount == fitCount + 1
                && fewer.Evidence[0]?.Role == chapter.Evidence[0]?.Role
                && fewer.Evidence[0]?.Footprint == chapter.Evidence[0]?.Footprint
                && FitOf(fewer).BodySize > FitOf(chapter).BodySize,
                "A changed page body calibration invalidates an otherwise identical chapter fit.");
            var dpiField = typeof(SubtitleOverlay).GetField("displayPixelsPerDip", BindingFlags.Instance | BindingFlags.NonPublic)!;
            double oldDpi = (double)dpiField.GetValue(overlay)!;
            try
            {
                dpiField.SetValue(overlay, oldDpi + .5);
                fitCount = overlay.StyleDisplayFitCount;
                var dpiFit = overlay.PrepareCaptionStylesAsync(frame, chapters, targets, evidence, profile, default).GetAwaiter().GetResult();
                Require(overlay.StyleDisplayFitCount == fitCount + 1 && FitOf(dpiFit).PixelsPerDip == oldDpi + .5,
                    "A host DPI change rebuilds the heading fit with the current pixel scale.");
            }
            finally { dpiField.SetValue(overlay, oldDpi); }
            overlay.PrepareCaptionStylesAsync(frame, chapters, targets, evidence, profile, default).GetAwaiter().GetResult();
            var nextFrame = frame.Clone(); nextFrame.Freeze();
            fitCount = overlay.StyleDisplayFitCount;
            var next = overlay.PrepareCaptionStylesAsync(nextFrame, chapters, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(overlay.StyleDisplayFitCount == fitCount + 1 && Equals(FitOf(next), FitOf(chapter)),
                "A new captured frame invalidates the fit cache while identical pixels retain deterministic geometry.");
            Console.WriteLine($"body-reference: literalCapturePx=19.5 coldMs={cold.Elapsed.TotalMilliseconds:F1} reusedMs={reused.Elapsed.TotalMilliseconds:F1}");
        }
        finally { overlay.Close(); reference.Close(); }
    }
}
