using System;
using System.Diagnostics;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckPreparedRoleCues(bool bandOnly = false)
    {
        const int width = 480, height = 360;
        var regions = new[] {
            new TextRegion("大文字", new Rectangle(60, 40, 150, 30)),
            new TextRegion("本文", new Rectangle(50, 190, 40, 60)),
            new TextRegion("本文", new Rectangle(180, 190, 40, 60)),
            new TextRegion("本文", new Rectangle(320, 190, 40, 60))
        };
        var evidence = new SourceStyleEvidence?[] { new(LetterHeight: 30), new(LetterHeight: 20),
            new(LetterHeight: 20), new(LetterHeight: 20) };
        var targets = new[] { "ตัวอักษร", "คำ", "คำ", "คำ" };
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
            with { AutoStyling = true };
        var estimated = new SourceStyleEvidence?[] { new(LetterHeight: 84, ScaleIsEstimate: true),
            new(LetterHeight: 20), new(LetterHeight: 20), new(LetterHeight: 20) };
        var estimatedRoles = SourceStyleCache.ForPage(estimated, regions, new bool[4], new bool[4], height);
        Require(estimatedRoles[0] is { Role: null, LetterHeight: 84, ScaleConfidence: SourceStyleConfidence.Unknown }
            && estimatedRoles.Skip(1).All(item => item?.Role == LetteringRole.Body)
            && CaptionStyles.Hierarchies(estimated)[0] == CaptionHierarchy.Title,
            "An 84px context estimate retains legacy layout scale, but cannot promote a role or distort the qualified 20px body median.");
        var independent = SourceStyleCache.ForPage(new SourceStyleEvidence?[] { new(LetterHeight: 40),
            new(LetterHeight: 20), new(LetterHeight: 20), new(LetterHeight: 20) }, regions, new bool[4], new bool[4], height);
        Require(independent[0] is { Role: LetteringRole.Title, Foreground: null, ScaleConfidence: SourceStyleConfidence.Qualified }
            && new SourceStyleEvidence(LetterHeight: 84, ScaleIsEstimate: true) == estimated[0]
            && new SourceStyleEvidence(LetterHeight: 84) != estimated[0],
            "Qualified scale remains independent of fill, and scale-estimate provenance participates in value equality.");
        byte[] Paper(byte shade = 255)
        {
            var pixels = new byte[width * height * 4];
            for (int at = 0; at < pixels.Length; at += 4)
            { pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; pixels[at + 3] = 255; }
            return pixels;
        }
        void Fill(byte[] pixels, Rectangle bounds, Color color)
        {
            for (int y = bounds.Top; y < bounds.Bottom; y++) for (int x = bounds.Left; x < bounds.Right; x++)
            {
                int at = (y * width + x) * 4;
                pixels[at] = color.B; pixels[at + 1] = color.G; pixels[at + 2] = color.R; pixels[at + 3] = 255;
            }
        }
        void Glyphs(byte[] pixels, TextRegion[]? sources = null, int displayHeight = 30)
        {
            var sourceRegions = sources ?? regions;
            for (int index = 0; index < sourceRegions.Length; index++)
            {
                var bounds = sourceRegions[index].Bounds;
                int glyphHeight = index == 0 ? displayHeight : 20;
                for (int glyph = 0; glyph < 3; glyph++)
                    Fill(pixels, new Rectangle(bounds.Left + 4 + glyph * (bounds.Width / 4),
                        bounds.Top + (bounds.Height - glyphHeight) / 2, 8, glyphHeight), Colors.Black);
            }
        }
        BitmapSource Frame(byte[] pixels)
        {
            var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            result.Freeze(); return result;
        }
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var paper = Paper(); Glyphs(paper);
            var measured = regions.Select(region => SourceStyleCache.MeasureRegionGeometry(paper, width, height,
                region.Bounds, region.Bounds).Evidence).ToArray();
            Require(measured.Select(value => value.LetterHeight).SequenceEqual(new double?[] { 30, 20, 20, 20 })
                && SourceStyleCache.ForPage(measured, regions, new bool[4], new bool[4], height)[0]?.Role == LetteringRole.Display,
                "The source pixels establish 30/20px scale and a Display candidate before any container cue.");
            var frame = Frame(paper);
            var cold = Stopwatch.StartNew();
            var prepared = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            cold.Stop();
            Require(prepared.Evidence[0] is { Role: LetteringRole.Title, RoleCue: "top-third-no-balloons" }
                && overlay.StyleRoleContainerChecks == 4 && overlay.StyleRoleBandPixels == 4500
                && overlay.StyleRoleOpenPaperPerimeter == true && overlay.StyleRolePerimeterPixels == 1676,
                "A 1.5x top-third title requires four qualified open-paper witnesses, not four failed/unknown contours.");
            Require(overlay.StyleMatchingThreadId != Environment.CurrentManagedThreadId && cold.ElapsedMilliseconds < 3000,
                $"Role cues and matching must run off-dispatcher within 3000 ms; got {cold.Elapsed.TotalMilliseconds:F1} ms.");
            var reused = Stopwatch.StartNew();
            var again = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            reused.Stop();
            Require(again.Evidence[0] is { Role: LetteringRole.Title, RoleCue: "top-third-no-balloons" }
                && overlay.StyleRoleContainerChecks == 4 && overlay.StyleRoleBandPixels == 4500
                && overlay.StyleRolePerimeterPixels == 1676
                && prepared.Profiles[0].Match is not null
                && ReferenceEquals(again.Profiles[0].Match, prepared.Profiles[0].Match)
                && again.Profiles[0] == prepared.Profiles[0]
                && again.LayoutProfiles![0] == prepared.LayoutProfiles![0]
                && again.AbstainedDisplayFits![0] == prepared.AbstainedDisplayFits![0]
                && reused.ElapsedMilliseconds < 300,
                $"Repeated callbacks reuse scalar cues and the held face match while retaining equal appearance and independent geometry within 300 ms; got {reused.Elapsed.TotalMilliseconds:F1} ms, matchSame={ReferenceEquals(again.Profiles[0].Match, prepared.Profiles[0].Match)}, appearanceSame={again.Profiles[0] == prepared.Profiles[0]}, layoutSame={again.LayoutProfiles![0] == prepared.LayoutProfiles![0]}, abstentionSame={again.AbstainedDisplayFits![0] == prepared.AbstainedDisplayFits![0]}.");

            var closed = Paper();
            for (int y = 175; y < 265; y++) for (int x = 35; x < 105; x++)
            {
                double outer = Math.Pow((x - 70) / 35.0, 2) + Math.Pow((y - 220) / 45.0, 2);
                double inner = Math.Pow((x - 70) / 31.0, 2) + Math.Pow((y - 220) / 41.0, 2);
                if (outer <= 1 && inner >= 1) Fill(closed, new Rectangle(x, y, 1, 1), Colors.Black);
            }
            Glyphs(closed);
            var balloon = overlay.PrepareCaptionStylesAsync(Frame(closed), regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(balloon.Evidence[0] is { Role: null, RoleCue: null }
                && overlay.StyleRoleContainerChecks >= 2 && overlay.StyleRoleOpenPaperPerimeter == true,
                "One measured closed balloon vetoes the top-third no-balloons cue and withholds unqualified display geometry.");

            var narrationRegions = (TextRegion[])regions.Clone();
            narrationRegions[0] = new TextRegion("\u77ed\u3044\u6587", new Rectangle(80, 65, 78, 26));
            var narrationEvidence = (SourceStyleEvidence?[])evidence.Clone();
            narrationEvidence[0] = new SourceStyleEvidence(LetterHeight: 26);
            var narration = Paper();
            Fill(narration, new Rectangle(60, 45, 120, 2), Colors.Black);
            Fill(narration, new Rectangle(60, 110, 120, 2), Colors.Black);
            Fill(narration, new Rectangle(60, 45, 2, 67), Colors.Black);
            Fill(narration, new Rectangle(178, 45, 2, 67), Colors.Black);
            Glyphs(narration, narrationRegions, displayHeight: 26);
            var boxed = overlay.PrepareCaptionStylesAsync(Frame(narration), narrationRegions, targets, narrationEvidence, profile, default).GetAwaiter().GetResult();
            Require(boxed.Evidence[0]?.Role != LetteringRole.Heading,
                "A short isolated 1.3x line in a rectangular narration box is not a heading.");

            var wideRegions = (TextRegion[])regions.Clone();
            wideRegions[1] = new TextRegion(regions[1].Text, new Rectangle(50, 200, 80, 20));
            var wide = Paper();
            for (int y = 185; y <= 235; y++) for (int x = 40; x <= 140; x++)
            {
                double outer = Math.Pow((x - 90) / 50.0, 2) + Math.Pow((y - 210) / 25.0, 2);
                double inner = Math.Pow((x - 90) / 46.0, 2) + Math.Pow((y - 210) / 21.0, 2);
                if (outer <= 1 && inner >= 1) Fill(wide, new Rectangle(x, y, 1, 1), Colors.Black);
            }
            Glyphs(wide, wideRegions);
            var wideContainer = overlay.PrepareCaptionStylesAsync(Frame(wide), wideRegions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(wideContainer.Evidence[0] is { Role: null, RoleCue: null }
                && overlay.StyleRoleOpenPaperPerimeter == true && overlay.StyleRoleContainerChecks >= 2,
                "A measured closed container that misses the balloon aspect gate remains unknown, never proof of no balloons.");

            var clippedRegions = (TextRegion[])regions.Clone();
            clippedRegions[1] = new TextRegion(regions[1].Text, new Rectangle(12, 190, 40, 60));
            var clipped = Paper();
            for (int y = 165; y <= 275; y++) for (int x = 0; x <= 80; x++)
            {
                double outer = Math.Pow((x - 25) / 55.0, 2) + Math.Pow((y - 220) / 55.0, 2);
                double inner = Math.Pow((x - 25) / 51.0, 2) + Math.Pow((y - 220) / 51.0, 2);
                if (outer <= 1 && inner >= 1) Fill(clipped, new Rectangle(x, y, 1, 1), Colors.Black);
            }
            Glyphs(clipped, clippedRegions);
            Require(clipped[172 * width * 4] == 0 && clipped[220 * width * 4] == 255,
                "The clipped ellipse has literal black outline and open white interior on the capture's left edge.");
            var clippedFrame = Frame(clipped);
            var clippedWatch = Stopwatch.StartNew();
            var clippedBalloon = overlay.PrepareCaptionStylesAsync(clippedFrame, clippedRegions, targets, evidence, profile, default).GetAwaiter().GetResult();
            clippedWatch.Stop();
            Require(clippedBalloon.Evidence[0] is { Role: null, RoleCue: null }
                && overlay.StyleRoleOpenPaperPerimeter == false && overlay.StyleRolePerimeterPixels == 1676
                && overlay.StyleRoleContainerChecks == 0 && clippedWatch.ElapsedMilliseconds < 3000,
                $"A clipped balloon's contrasting perimeter vetoes absence after exactly 1676 samples and zero floods within 3000 ms; got {clippedWatch.Elapsed.TotalMilliseconds:F1} ms.");
            var clippedAgain = overlay.PrepareCaptionStylesAsync(clippedFrame, clippedRegions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(clippedAgain.Evidence[0] is { Role: null, RoleCue: null }
                && overlay.StyleRoleOpenPaperPerimeter == false && overlay.StyleRolePerimeterPixels == 1676
                && overlay.StyleRoleContainerChecks == 0,
                "Repeated callbacks retain the cached perimeter veto without rescanning or flooding.");
            var unknownPixels = Paper(80); Glyphs(unknownPixels);
            var unknown = overlay.PrepareCaptionStylesAsync(Frame(unknownPixels), regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(unknown.Evidence[0] is { Role: null, RoleCue: null }
                && overlay.StyleRoleOpenPaperPerimeter == false && overlay.StyleRolePerimeterPixels == 1676
                && overlay.StyleRoleContainerChecks == 0,
                "Unknown/dark unbounded contours do not count as observed open white paper.");
            var twice = (SourceStyleEvidence?[])evidence.Clone(); twice[0] = new SourceStyleEvidence(LetterHeight: 40);
            var tallPixels = Paper(); Glyphs(tallPixels, displayHeight: 40);
            Require(SourceStyleCache.MeasureRegionGeometry(tallPixels, width, height,
                regions[0].Bounds, regions[0].Bounds).Evidence.LetterHeight == 40,
                "The double-body fixture has complete 40px glyphs inside its expanded measurement envelope.");
            var tall = overlay.PrepareCaptionStylesAsync(Frame(tallPixels), regions, targets, twice, profile, default).GetAwaiter().GetResult();
            Require(tall.Evidence[0] is { Role: LetteringRole.Title, RoleCue: "double-body-scale" }
                && overlay.StyleRoleContainerChecks == 0,
                "A 2x title already has its second cue and must do zero container work.");
            var body = new SourceStyleEvidence?[] { new(LetterHeight: 20), new(LetterHeight: 20),
                new(LetterHeight: 20), new(LetterHeight: 20) };
            var bodyPixels = Paper(); Glyphs(bodyPixels, displayHeight: 20);
            Require(regions.All(region => SourceStyleCache.MeasureRegionGeometry(bodyPixels, width, height,
                region.Bounds, region.Bounds).Evidence.LetterHeight == 20),
                "The body-only fixture contains four actual 20px glyph groups.");
            var bodyOnly = overlay.PrepareCaptionStylesAsync(Frame(bodyPixels), regions, targets, body, profile, default).GetAwaiter().GetResult();
            Require(bodyOnly.Evidence.All(item => item?.Role is null)
                && bodyOnly.Hierarchies.All(value => value == CaptionHierarchy.Body) && overlay.StyleRoleContainerChecks == 0
                && overlay.StyleRolePerimeterPixels == 0 && overlay.StyleRoleOpenPaperPerimeter is null,
                "Body-only frames must do zero container work.");

            var bandPixels = Paper();
            var bandRegions = (TextRegion[])regions.Clone();
            bandRegions[0] = new TextRegion("大文字", new Rectangle(60, 40, 300, 60));
            Fill(bandPixels, new Rectangle(60, 55, 300, 30), Color.FromRgb(230, 40, 60));
            for (int x = 100; x <= 240; x += 70)
            {
                Fill(bandPixels, new Rectangle(x, 60, 20, 8), Color.FromRgb(255, 230, 30));
                Fill(bandPixels, new Rectangle(x, 72, 20, 8), Color.FromRgb(255, 205, 50));
            }
            var band = overlay.PrepareCaptionStylesAsync(Frame(bandPixels), bandRegions, targets, body, profile, default).GetAwaiter().GetResult();
            var legacy = DisplayLettering.TryCreate(bandPixels, width, height, bandRegions[0].Bounds, default);
            Require(legacy is not null && band.Evidence[0] is { Role: LetteringRole.Banner, RoleCue: "display-band" }
                && band.Profiles[0].Foreground == Color.FromRgb(255, 230, 30)
                && band.Profiles[0].Gradient == (Color.FromRgb(255, 230, 30), Color.FromRgb(255, 205, 50))
                && band.Profiles[0].Paint is null && band.Profiles[0].EffectColor == Color.FromRgb(230, 40, 60)
                && legacy.Ink == Color.FromRgb(255, 230, 30) && legacy.Highlight == Color.FromRgb(255, 205, 50),
                "A real red/yellow band prepares its literal legacy colours, gradient and Banner cue before rendering.");
            Require(overlay.StyleRoleBandPixels == 18_000 && overlay.StyleRoleContainerChecks == 0,
                "Band qualification visits only its bounded 18000 pixels and does no container work.");
            var coloredEvidence = (SourceStyleEvidence?[])body.Clone();
            coloredEvidence[0] = new SourceStyleEvidence(LetterHeight: 20,
                Fill: new Paint(new[] { Colors.Blue, Colors.Cyan }, 90));
            var coloredBand = overlay.PrepareCaptionStylesAsync(Frame(bandPixels), bandRegions, targets, coloredEvidence, profile, default).GetAwaiter().GetResult();
            Require(coloredBand.Profiles[0].Foreground == Color.FromRgb(255, 230, 30)
                && coloredBand.Profiles[0].Gradient == (Color.FromRgb(255, 230, 30), Color.FromRgb(255, 205, 50)),
                "A display band's sampled ink and highlight take precedence over an unrelated measured fill midpoint.");
            var renderBand = bandRegions[0] with { TextCompleteness = SourceCompleteness.Complete,
                MembershipEvidence = PassageMembershipEvidence.SourceAnnotation, MembershipConfidence = PassageMembershipConfidence.Confirmed };
            overlay.RenderPrepared(new Rectangle(0, 0, width, height), new[] { renderBand }, new[] { "คำ" },
                SubtitleStyle.Overwrite, new SourceStyleEvidence?[] { null }, 6, Frame(bandPixels),
                japaneseToThai: true, captionStyle: profile);
            var bandText = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Uid == "caption-display").Select(border => (TextBlock)border.Child).Single();
            Require(bandText.Foreground is LinearGradientBrush { GradientStops.Count: 2 } bandFill
                && bandFill.GradientStops[0].Color == Color.FromRgb(255, 230, 30)
                && bandFill.GradientStops[1].Color == Color.FromRgb(255, 205, 50),
                "A rendered display band with no prepared evidence retains its sampled yellow ink and highlight.");
            var crowded = Enumerable.Range(1, 58).Select(offset => renderBand with {
                Bounds = new Rectangle(60 + offset, 40, 300, 60) }).Append(renderBand).ToArray();
            var crowdedTargets = Enumerable.Repeat("คำ", crowded.Length).ToArray();
            var crowdedEvidence = Enumerable.Repeat<SourceStyleEvidence?>(new SourceStyleEvidence(LetterHeight: 20), crowded.Length).ToArray();
            var crowdedFrame = Frame(bandPixels);
            var budgeted = overlay.PrepareCaptionStylesAsync(crowdedFrame, crowded, crowdedTargets, crowdedEvidence, profile, default).GetAwaiter().GetResult();
            Require(overlay.StyleRoleBandPixels == 1_044_000 && budgeted.Evidence[^1]?.RoleCue != "display-band",
                "Fifty-eight 18000px scans exhaust the band budget before the final source.");
            var finalStyle = new PreparedCaptionStyles(new[] { budgeted.Evidence[^1] }, new[] { budgeted.Profiles[^1] },
                new[] { budgeted.Notes[^1] }, new[] { budgeted.Hierarchies[^1] }, new[] { "คำ" });
            overlay.RenderPrepared(new Rectangle(0, 0, width, height), new[] { renderBand }, new[] { "คำ" },
                SubtitleStyle.Overwrite, new[] { crowdedEvidence[^1] }, 6, crowdedFrame,
                japaneseToThai: true, captionStyle: profile, preparedCaptions: finalStyle);
            var deferredBand = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Uid == "caption-display").Select(border => (TextBlock)border.Child).Single();
            Require(deferredBand.Foreground is LinearGradientBrush { GradientStops.Count: 2 } deferredFill
                && deferredFill.GradientStops[0].Color == Color.FromRgb(255, 230, 30)
                && deferredFill.GradientStops[1].Color == Color.FromRgb(255, 205, 50),
                "A display band deferred by the preparation budget still renders its sampled ink and highlight.");
            if (bandOnly) return;

            var fullRegions = new TextRegion[256];
            var fullEvidence = new SourceStyleEvidence?[256];
            var fullTargets = new string[256];
            for (int i = 0; i < 256; i++)
            {
                fullRegions[i] = new TextRegion("本文", new Rectangle(1 + i % 16 * 24, 1 + i / 16 * 20, 12, 12));
                fullEvidence[i] = new SourceStyleEvidence(LetterHeight: i == 255 ? 40 : 20); fullTargets[i] = "คำ";
            }
            // This checks identity-cache pruning without a source raster overriding the supplied scale.
            BitmapSource? mergeFrame = null;
            var full = overlay.PrepareCaptionStylesAsync(mergeFrame, fullRegions, fullTargets, fullEvidence, profile, default).GetAwaiter().GetResult();
            Require(full.Profiles[^1].Typeface == "Kanit", "The final published source starts as the literal Kanit role default.");
            var mergedRegions = new TextRegion[255];
            var mergedEvidence = new SourceStyleEvidence?[255];
            var mergedTargets = new string[255];
            mergedRegions[0] = new TextRegion("本文本文", Rectangle.Union(fullRegions[0].Bounds, fullRegions[1].Bounds));
            mergedEvidence[0] = new SourceStyleEvidence(LetterHeight: 40); mergedTargets[0] = "คำคำ";
            for (int i = 1; i < 255; i++)
            { mergedRegions[i] = fullRegions[i + 1]; mergedEvidence[i] = new SourceStyleEvidence(LetterHeight: 20); mergedTargets[i] = "คำ"; }
            overlay.PrepareCaptionStylesAsync(mergeFrame, mergedRegions, mergedTargets, mergedEvidence, profile, default).GetAwaiter().GetResult();
            var afterMerge = overlay.PrepareCaptionStylesAsync(mergeFrame, mergedRegions, mergedTargets, mergedEvidence, profile, default).GetAwaiter().GetResult();
            Require(afterMerge.Profiles[^1].Typeface == "Kanit" && ReferenceEquals(afterMerge.Profiles[^1], full.Profiles[^1]),
                "Merging two regions at the 256-entry limit prunes stale identities without clearing other published face choices.");
            Console.WriteLine($"PASS: prepared role cues: real band/legacy paint, open-paper Title, balloon/unknown veto, clipped-balloon perimeter veto (1676 samples, zero floods), off-dispatcher cache; {cold.Elapsed.TotalMilliseconds:F1} ms cold / {reused.Elapsed.TotalMilliseconds:F1} ms reused / {clippedWatch.Elapsed.TotalMilliseconds:F1} ms clipped (3000 / 300 / 3000 ms budgets).");
        }
        finally { overlay.Clear(); overlay.Close(); }
    }
}
