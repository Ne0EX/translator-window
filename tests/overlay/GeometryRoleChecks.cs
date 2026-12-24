using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckGeometryRoleIsolation()
    {
        var scaleRegions = Enumerable.Range(0, 4).Select(i => new TextRegion("lettering", new Rectangle(i * 100, 20, 80, 50))).ToArray();
        var scaleEvidence = new[] { 12d, 18d, 24d, 42d }.Select(value => (SourceStyleEvidence?)new SourceStyleEvidence(LetterHeight: value)).ToArray();
        var scaleRoles = SourceStyleCache.ForPage(scaleEvidence, scaleRegions, new bool[4], new bool[4], 800);
        Require(scaleRoles[3]?.Role == LetteringRole.Title,
            "An even page sample uses the middle pair's mean: 42px lettering is twice the 21px median, independent of sample parity.");
        CheckHeavyDisplayWeights();
        var control = new Rectangle(40, 40, 213, 43);
        byte[] ControlPixels(bool icon, bool secondLarge)
        {
            var pixels = new byte[320 * 130 * 4];
            Array.Fill(pixels, (byte)255);
            void Fill(int x, int y, int width, int height, byte shade)
            {
                for (int row = y; row < y + height; row++) for (int column = x; column < x + width; column++)
                { int at = (row * 320 + column) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; }
            }
            Fill(48, 42, 38, 38, icon ? (byte)100 : (byte)0);
            Fill(100, 50, 20, 23, 0);
            Fill(130, 50, 20, 22, 0);
            if (secondLarge) Fill(170, 42, 38, 38, 0);
            return pixels;
        }
        var ambiguous = SourceStyleCache.MeasureRegionGeometry(ControlPixels(true, false), 320, 130, control, control).Evidence;
        Require(ambiguous is { LetterHeight: 23, Footprint: { } smallFootprint } && smallFootprint == new Rect(100, 50, 50, 23),
            "A 38px icon among 22–23px lettering in the control's 213x43 geometry must retain the repeated lettering scale and exclude the icon.");
        var mixedTitle = SourceStyleCache.MeasureRegionGeometry(ControlPixels(false, true), 320, 130, control, control).Evidence;
        Require(mixedTitle is { LetterHeight: 38, Footprint: not null },
            "Two large and two small glyphs on one line retain their real mixed-scale title geometry.");
        var column = new Rectangle(50, 40, 45, 179);
        byte[] ColumnPixels(params Rectangle[] shapes)
        {
            var pixels = new byte[160 * 260 * 4];
            Array.Fill(pixels, (byte)255);
            foreach (var shape in shapes)
                for (int y = shape.Top; y < shape.Bottom; y++) for (int x = shape.Left; x < shape.Right; x++)
                { int at = (y * 160 + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
            return pixels;
        }
        SourceStyleEvidence Column(params Rectangle[] shapes)
            => SourceStyleCache.MeasureRegionGeometry(ColumnPixels(shapes), 160, 260, column, column).Evidence;
        var joined = Column(new(55, 50, 35, 20), new(55, 90, 35, 20), new(55, 140, 35, 20),
            new(55, 190, 35, 20), new(92, 50, 1, 55));
        Require(joined.LetterHeight == 20,
            "A solitary graphic joining row runs in the control's column geometry must not inflate glyph height.");
        var fragments = Column(new(55, 50, 35, 12), new(55, 64, 35, 12),
            new(55, 110, 35, 12), new(55, 124, 35, 12));
        Require(fragments.LetterHeight == 26,
            "Repeated disconnected radicals still complete into taller glyphs.");
        var mixedFragments = Column(new(52, 50, 40, 9), new(52, 61, 40, 9),
            new(52, 110, 40, 14), new(52, 126, 40, 14));
        Require(mixedFragments.LetterHeight == 30,
            "Two fragmented glyphs with different heights retain their completed mixed-size geometry.");
        var elongated = Column(new(55, 50, 35, 40), new(55, 120, 35, 40));
        Require(elongated.LetterHeight == 40,
            "Repeated elongated glyphs retain their qualified height.");
        const int width = 480, height = 240;
        var regions = new[] {
            new TextRegion("大文字", new Rectangle(20, 20, 180, 60)),
            new TextRegion("本文", new Rectangle(20, 150, 80, 50)),
            new TextRegion("本文", new Rectangle(160, 150, 80, 50)),
            new TextRegion("本文", new Rectangle(300, 150, 80, 50))
        };
        var evidence = new SourceStyleEvidence?[] { new(LetterHeight: 60, ScaleIsEstimate: true),
            new(LetterHeight: 20), new(LetterHeight: 20), new(LetterHeight: 20) };
        var targets = new[] { "คำใหญ่", "คำ", "คำ", "คำ" };
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
            with { AutoStyling = true };
        BitmapSource Frame(int displayHeight)
        {
            var pixels = new byte[width * height * 4];
            for (int at = 0; at < pixels.Length; at += 4)
            { pixels[at] = pixels[at + 1] = pixels[at + 2] = 100; pixels[at + 3] = 255; }
            for (int region = 0; region < regions.Length; region++)
                for (int glyph = 0; glyph < 3; glyph++)
                    for (int y = regions[region].Bounds.Y + 6; y < regions[region].Bounds.Y + 6 + (region == 0 ? displayHeight : 20); y++)
                        for (int x = regions[region].Bounds.X + 6 + glyph * 22; x < regions[region].Bounds.X + 16 + glyph * 22; x++)
                        { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            frame.Freeze(); return frame;
        }
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        var reference = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        void SamePlacement(BitmapSource? frame, TextRegion[] sourceRegions, SourceStyleEvidence?[] sourceEvidence,
            PreparedCaptionStyles actual)
        {
            var geometryOnly = sourceEvidence.Select(value => value is null ? null : new SourceStyleEvidence(
                LetterHeight: value.LetterHeight, Footprint: value.Footprint, ScaleIsEstimate: value.ScaleIsEstimate)).ToArray();
            var baseline = reference.PrepareCaptionStylesAsync(frame, sourceRegions, targets, geometryOnly,
                profile with { AutoStyling = false }, default).GetAwaiter().GetResult();
            Require(actual.Hierarchies.SequenceEqual(baseline.Hierarchies)
                && actual.LayoutProfiles!.SequenceEqual(baseline.LayoutProfiles!)
                && actual.AbstainedDisplayFits!.SequenceEqual(baseline.AbstainedDisplayFits!),
                "Optional stroke and face evidence cannot change placement hierarchy, fixed profiles or rejected display fits.");
        }
        try
        {
            var flatPixels = new byte[width * height * 4];
            Array.Fill(flatPixels, (byte)255);
            var heavyRegions = new[] { regions[0] with { Bounds = new Rectangle(20, 90, 180, 60) }, regions[1], regions[2], regions[3] };
            for (int region = 0; region < heavyRegions.Length; region++)
                for (int glyph = 0; glyph < 3; glyph++)
                    for (int y = heavyRegions[region].Bounds.Y + 6; y < heavyRegions[region].Bounds.Y + 6 + (region == 0 ? 30 : 20); y++)
                        for (int x = heavyRegions[region].Bounds.X + 6 + glyph * 22; x < heavyRegions[region].Bounds.X + 16 + glyph * 22; x++)
                        { int at = (y * width + x) * 4; flatPixels[at] = flatPixels[at + 1] = flatPixels[at + 2] = 0; }
            var flat = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, flatPixels, width * 4);
            flat.Freeze();
            var heavyEvidence = new SourceStyleEvidence?[] { new(LetterHeight: 30, NormalizedStroke: .09),
                new(LetterHeight: 20, NormalizedStroke: .05), new(LetterHeight: 20, NormalizedStroke: .05),
                new(LetterHeight: 20, NormalizedStroke: .05) };
            var shout = overlay.PrepareCaptionStylesAsync(flat, heavyRegions, targets, heavyEvidence, profile, default).GetAwaiter().GetResult();
            Require(shout.Hierarchies[0] == CaptionHierarchy.Body && shout.Profiles[0].DisplayFit is null,
                "Optional heavy-stroke evidence cannot promote an ordinary 30/20px observation to a layout shout.");
            SamePlacement(flat, heavyRegions, heavyEvidence, shout);
            foreach (var (role, expected) in new[] { (CaptionRole.Narration, FontWeights.SemiBold), (CaptionRole.Emphasis, FontWeights.Bold) })
            {
                var preset = CaptionStyles.Resolve(new CaptionStyleOptions(role), new[] { "Leelawadee UI" }) with { AutoStyling = true };
                var body = overlay.PrepareCaptionStylesAsync(flat, heavyRegions, targets, heavyEvidence, preset, default).GetAwaiter().GetResult();
                Require(body.Profiles[1].Typeface == "Leelawadee UI" && body.Profiles[1].Weight == expected,
                    $"{role} body captions retain the literal preset weight through preparation.");
            }
            var displayFrame = Frame(30);
            var displayPixels = new byte[width * height * 4]; displayFrame.CopyPixels(displayPixels, width * 4, 0);
            Require(regions.Select(region => SourceStyleCache.MeasureRegionGeometry(displayPixels, width, height,
                region.Bounds, region.Bounds).Evidence.LetterHeight).SequenceEqual(new double?[] { 30, 20, 20, 20 }),
                "The frame establishes 30/20px glyphs independently of the supplied 60px context estimate.");
            var display = overlay.PrepareCaptionStylesAsync(displayFrame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(display.Evidence[0] is not null
                && display.Evidence[0]?.Role is not (LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit)
                && display.Hierarchies[0] == CaptionHierarchy.Body && display.Profiles[0].DisplayFit is null
                && display.Notes[0] == "body",
                "An ordinary 30/20px observation cannot acquire rich fitting or layout scale from an optional 60px estimate.");
            SamePlacement(displayFrame, regions, evidence, display);
            for (int i = 1; i < regions.Length; i++)
                Require(display.Evidence[i] is not null && display.Hierarchies[i] == CaptionHierarchy.Body
                    && display.Profiles[i].DisplayFit is null && display.Notes[i] == "body",
                    "Ordinary sibling captions retain body hierarchy and do not acquire display fits.");

            var renderRegions = Array.ConvertAll(regions, region => region with {
                TextCompleteness = SourceCompleteness.Complete, MembershipEvidence = PassageMembershipEvidence.SourceAnnotation,
                MembershipConfidence = PassageMembershipConfidence.Confirmed });
            overlay.RenderPrepared(new Rectangle(0, 0, width, height), renderRegions, targets, SubtitleStyle.Overwrite,
                display.Evidence, 6, displayFrame, japaneseToThai: true, captionStyle: profile, preparedCaptions: display);
            Require(overlay.Outcomes[0].CaptionBranch != "auto:display"
                && !(overlay.Outcomes[0].StyleEvidence?.Contains("display-scale") ?? false),
                "An unqualified 60px context estimate must render as body, without display-scale promotion.");

            var unknownFootprint = new SourceStyleEvidence?[] { new(LetterHeight: 40),
                new(LetterHeight: 20), new(LetterHeight: 20), new(LetterHeight: 20) };
            var unknownHeightRegions = (TextRegion[])regions.Clone();
            unknownHeightRegions[0] = unknownHeightRegions[0] with { Text = "\u7b2c1\u8a71" };
            var unknownHeight = (SourceStyleEvidence?[])unknownFootprint.Clone();
            unknownHeight[0] = new SourceStyleEvidence();
            var headingWithoutHeight = overlay.PrepareCaptionStylesAsync(null, unknownHeightRegions, targets, unknownHeight, profile, default).GetAwaiter().GetResult();
            Require(headingWithoutHeight.Evidence[0]?.Role == LetteringRole.Heading && headingWithoutHeight.Profiles[0].DisplayFit is null,
                "A chapter heading with unknown height leaves its display fit unknown without crashing.");
            var wide = overlay.PrepareCaptionStylesAsync(null, regions, targets, unknownFootprint, profile, default).GetAwaiter().GetResult();
            Require(wide.Evidence[0] is { Role: LetteringRole.Title, Footprint: null }
                && wide.Profiles[0] is { Typeface: "Kanit", Weight: var fallbackWeight, Match.Fit: "role-default" }
                && fallbackWeight == profile.Weight,
                "An unknown footprint uses the 180x60 OCR box to fit Kanit at the selected body weight without claiming measured geometry.");
            var tinyRegions = (TextRegion[])regions.Clone();
            tinyRegions[0] = tinyRegions[0] with { Bounds = new Rectangle(20, 20, 12, 12) };
            var tiny = overlay.PrepareCaptionStylesAsync(null, tinyRegions, targets, unknownFootprint, profile, default).GetAwaiter().GetResult();
            Require(tiny.Evidence[0] is { Role: LetteringRole.Title, Footprint: null }
                && tiny.Profiles[0] is { Typeface: "Kanit", Match.Fit: "role-default-limited" },
                "A literal 12x12 OCR box keeps Kanit only after proving a positive limited fit.");
            tinyRegions[0] = tinyRegions[0] with { Bounds = new Rectangle(20, 20, 1, 1) };
            var empty = overlay.PrepareCaptionStylesAsync(null, tinyRegions, targets, unknownFootprint, profile, default).GetAwaiter().GetResult();
            Require(empty.Profiles[0] is { Typeface: "Leelawadee UI", Match.Fit: "role-default-unfit" },
                "A literal 1x1 OCR box cannot contain the minimum painted padding and keeps the body face.");
            var kanit = ThaiFonts.Faces.Single(face => face.Family == "Kanit" && face.Weight == 700);
            var strongDisplay = new SourceStyleEvidence?[] { new(LetterHeight: 30, NormalizedStroke: .09,
                    Weight: kanit.Vector.Weight, FaceVector: kanit.Vector, Footprint: new Rect(20, 20, 180, 60)),
                new(LetterHeight: 20, NormalizedStroke: .05), new(LetterHeight: 20, NormalizedStroke: .05),
                new(LetterHeight: 20, NormalizedStroke: .05) };
            var matchedDisplay = overlay.PrepareCaptionStylesAsync(null, regions, targets, strongDisplay, profile, default).GetAwaiter().GetResult();
            var directMatch = ThaiFaceMatcher.Match(profile, matchedDisplay.Evidence[0], targets[0]);
            Require(directMatch is { Typeface: "Kanit", Match: { AbstainReason: null, Fit: "first-fit" } }
                && directMatch.Weight == FontWeights.Bold && matchedDisplay.Evidence[0]?.Role == LetteringRole.Display
                && matchedDisplay.Hierarchies[0] == CaptionHierarchy.Title
                && matchedDisplay.Profiles[0] is { Typeface: "Leelawadee UI", Match: null }
                && matchedDisplay.Profiles[0].Weight == FontWeights.Normal
                && matchedDisplay.LayoutProfiles![0].Typeface == "Leelawadee UI"
                && matchedDisplay.LayoutProfiles[0].Weight == FontWeights.Normal,
                "Display excludes decorative matching while retaining its regular reference face and independent Title placement hierarchy.");
            SamePlacement(null, regions, strongDisplay, matchedDisplay);
            var shoutTitleRegions = (TextRegion[])regions.Clone();
            shoutTitleRegions[0] = shoutTitleRegions[0] with { Bounds = new Rectangle(21, 20, 180, 60) };
            var shoutTitleEvidence = (SourceStyleEvidence?[])strongDisplay.Clone();
            shoutTitleEvidence[0] = strongDisplay[0]! with { LetterHeight = 40, Footprint = new Rect(21, 20, 180, 60) };
            var shoutTitle = overlay.PrepareCaptionStylesAsync(null, shoutTitleRegions, targets, shoutTitleEvidence, profile, default).GetAwaiter().GetResult();
            Require(ThaiFaceMatcher.Match(profile, shoutTitle.Evidence[0], targets[0]) is { Typeface: "Kanit", Match.AbstainReason: null }
                && shoutTitle.Evidence[0]?.Role == LetteringRole.Title && shoutTitle.Hierarchies[0] == CaptionHierarchy.Title
                && shoutTitle.Profiles[0].Typeface == "Kanit" && shoutTitle.Profiles[0].Weight == FontWeights.Bold,
                "A rich title can retain its matched bold appearance while keeping the independent Title placement hierarchy.");
            SamePlacement(null, shoutTitleRegions, shoutTitleEvidence, shoutTitle);
            var titleFrame = Frame(40);
            var title = overlay.PrepareCaptionStylesAsync(titleFrame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(title.Evidence[0] is { LetterHeight: 40, ScaleIsEstimate: false, Role: LetteringRole.Title,
                RoleCue: "double-body-scale", Footprint: { } footprint }
                && footprint == new Rect(26, 26, 54, 40) && title.Profiles[0].DisplayFit is null
                && title.AbstainedDisplayFits?[0] is { Fits: false, Steps: var steps }
                && steps.Contains("display-abstain:unfit", StringComparison.Ordinal),
                "A measured 40/20px Title publishes its literal footprint but records rejection when the fixed paint reserve does not fit.");
            int titleFits = overlay.StyleDisplayFitCount;
            var titleAgain = overlay.PrepareCaptionStylesAsync(titleFrame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(overlay.StyleDisplayFitCount == titleFits
                && titleAgain.AbstainedDisplayFits!.SequenceEqual(title.AbstainedDisplayFits!)
                && titleAgain.LayoutProfiles!.SequenceEqual(title.LayoutProfiles!),
                "A rejected heading fit is cached without losing its abstention or changing body fallback geometry.");
            SamePlacement(Frame(40), regions, evidence, title);
            var heldBack = regions.Select((region, index) => region with { TitleUnreadable = index == 0 }).ToArray();
            Require(overlay.PrepareCaptionStylesAsync(Frame(40), heldBack, targets, evidence, profile, default).GetAwaiter().GetResult().Evidence.SequenceEqual(title.Evidence),
                "A title that is held back is measured like any other: its second look needs the measure, and its neighbours their size.");
            for (int i = 1; i < regions.Length; i++)
                Require(title.Evidence[i] is not null && title.Hierarchies[i] == CaptionHierarchy.Body
                    && title.Profiles[i].DisplayFit is null && title.Evidence[i] == display.Evidence[i],
                    "Publishing a measured Title cannot change sibling body evidence or hierarchy.");
            var sentenceRegions = (TextRegion[])regions.Clone();
            sentenceRegions[0] = sentenceRegions[0] with { Text = "\u307e\u305f\u541b\u3068\u3061\u3083\u3093\u3068\u8a71\u3057\u305f\u3044\u3002" };
            var sentenceEvidence = (SourceStyleEvidence?[])evidence.Clone();
            sentenceEvidence[0] = new SourceStyleEvidence(LetterHeight: 40);
            var sentence = overlay.PrepareCaptionStylesAsync(Frame(40), sentenceRegions, targets, sentenceEvidence, profile, default).GetAwaiter().GetResult();
            Require(sentence.Evidence[0]?.Role is not (LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit)
                && sentence.Hierarchies[0] == CaptionHierarchy.Body && sentence.Profiles[0].DisplayFit is null,
                "A large sentence retains body placement and does not enter rich display fitting.");
            var punctuation = (TextRegion[])regions.Clone();
            punctuation[0] = punctuation[0] with { Text = "!?" };
            var reaction = overlay.PrepareCaptionStylesAsync(Frame(40), punctuation, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(reaction.Evidence[0] is { Role: null, Footprint: null }
                && reaction.Hierarchies[0] == CaptionHierarchy.Body && reaction.Profiles[0].DisplayFit is null,
                "Punctuation-only reactions cannot gain title placement from geometry or an optional context estimate.");
            // The fit of a title of several columns takes the length of every target.
            Require(SubtitleOverlay.CaptionTargets(regions, new string[regions.Length], null).All(target => target == ""),
                "A page that is read again has nothing translated yet, and its caption targets are empty texts.");
            Console.WriteLine("PASS geometry role isolation: independent source geometry, style-invariant placement, rich-title fit abstention and body controls.");
        }
        finally { overlay.Close(); reference.Close(); }
    }

    private static void CheckHeavyDisplayWeights()
    {
        var failures = new System.Collections.Generic.List<string>();
        foreach (var (serif, title) in new[] { (false, ""), (true, "春夏秋"), (true, "古事記") })
        {
            int width = serif ? 600 : 800, height = serif ? 760 : 300;
            var visual = new DrawingVisual();
            var ink = serif ? Brushes.White : Brushes.Black;
            var ground = serif ? new SolidColorBrush(Color.FromRgb(170, 25, 85)) : Brushes.White;
            var lines = new System.Collections.Generic.List<(string Text, Rect Bounds, bool Vertical)>();
            Rect Draw(System.Windows.Media.DrawingContext drawing, string content, string family, int weight, double size, Point origin, bool vertical)
            {
                var face = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeight.FromOpenTypeWeight(weight), FontStretches.Normal);
                Require(face.TryGetGlyphTypeface(out var glyph) && glyph.FamilyNames.Values.Contains(family)
                    && glyph.Weight.ToOpenTypeWeight() == weight, "Weight regressions require the exact Japanese source face.");
                var group = new GeometryGroup();
                foreach (var (text, index) in (vertical ? content.Select(character => character.ToString()) : new[] { content }).Select((text, index) => (text, index)))
                    group.Children.Add(new FormattedText(text, System.Globalization.CultureInfo.GetCultureInfo("ja-JP"),
                        FlowDirection.LeftToRight, face, size, ink, 1).BuildGeometry(new Point(origin.X, origin.Y + index * size)));
                drawing.DrawGeometry(ink, null, group);
                return group.Bounds;
            }
            Rect bounds;
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawRectangle(ground, null, new Rect(0, 0, width, height));
                if (serif)
                {
                    bounds = Draw(drawing, title, "Yu Mincho", 600, 180, new Point(220, 20), true);
                    bounds.Union(Draw(drawing, "日本文学", "Yu Mincho", 400, 36, new Point(170, 20), true));
                    lines.Add((title + "日本文学", bounds, true));
                }
                else
                {
                    var heading = Draw(drawing, "第2話「春夏秋冬」", "Yu Gothic UI", 700, 36, new Point(40, 30), false);
                    var date = Draw(drawing, "2026年10月31日", "Yu Gothic UI", 400, 16, new Point(40, 85), false);
                    bounds = heading; bounds.Union(date);
                    lines.Add(("第2話「春夏秋冬」", heading, false)); lines.Add(("2026年10月31日", date, false));
                }
                for (int i = 0; i < 3; i++) Draw(drawing, "本文", "Yu Gothic UI", 400, 20, new Point(40 + i * 160, height - 70), false);
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
            var frame = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0); frame.Freeze();
            bounds.Inflate(6, 6);
            var box = Rectangle.FromLTRB((int)Math.Floor(bounds.Left), (int)Math.Floor(bounds.Top), (int)Math.Ceiling(bounds.Right), (int)Math.Ceiling(bounds.Bottom));
            var region = new TextRegion(serif ? title + "日本文学" : "第2話「春夏秋冬」2026年10月31日", box) {
                Cover = RegionCover.Single(new CoverPart(new Rectangle(0,0,box.Width,box.Height),
                    Rectangle.Inflate(new Rectangle(0,0,box.Width,box.Height), serif ? 90 : 0, serif ? 90 : 0), new PatchState.NotNeeded())),
                AccentLines = lines.Select(line => new SourceTextLine(line.Text,
                    Rectangle.FromLTRB((int)Math.Floor(line.Bounds.Left)-box.Left-3, (int)Math.Floor(line.Bounds.Top)-box.Top-3,
                        (int)Math.Ceiling(line.Bounds.Right)-box.Left+3, (int)Math.Ceiling(line.Bounds.Bottom)-box.Top+3), line.Vertical)).ToArray() };
            var regions = new[] { region }.Concat(Enumerable.Range(0,3).Select(i => new TextRegion("本文", new Rectangle(35+i*160,height-75,55,45)))).ToArray();
            var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)) with { AutoStyling = true };
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            try
            {
                var evidence = overlay.PrepareStyleEvidenceAsync(frame, regions, true, default).GetAwaiter().GetResult();
                var prepared = overlay.PrepareCaptionStylesAsync(frame, regions, new[] { "บทใหม่", "คำ", "คำ", "คำ" }, evidence, profile, default).GetAwaiter().GetResult();
                int analyses = overlay.StyleLineAnalysisCount;
                var sameFrame = frame.Clone(); sameFrame.Freeze();
                var sameEvidence = overlay.PrepareStyleEvidenceAsync(sameFrame, regions, true, default).GetAwaiter().GetResult();
                var repeated = overlay.PrepareCaptionStylesAsync(sameFrame, regions, prepared.Targets, sameEvidence, profile, default).GetAwaiter().GetResult();
                Require(analyses > 0 && overlay.StyleLineAnalysisCount == analyses
                    && repeated.Evidence[0]?.StrokeEm == prepared.Evidence[0]?.StrokeEm,
                    "An identical new capture reuses only pixel-proven line measurements.");
                var changedPixels = new byte[width * height * 4]; frame.CopyPixels(changedPixels, width * 4, 0);
                for (int y = box.Y + box.Height / 2; y < box.Y + box.Height / 2 + 4; y++)
                    for (int x = box.X + box.Width / 2; x < box.X + box.Width / 2 + 4; x++) changedPixels[(y * width + x) * 4] ^= 1;
                var changedFrame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, changedPixels, width * 4);
                changedFrame.Freeze();
                var changedEvidence = overlay.PrepareStyleEvidenceAsync(changedFrame, regions, true, default).GetAwaiter().GetResult();
                overlay.PrepareCaptionStylesAsync(changedFrame, regions, prepared.Targets, changedEvidence, profile, default).GetAwaiter().GetResult();
                Require(overlay.StyleLineAnalysisCount > analyses, "Changed sampled source pixels invalidate cached line evidence.");
                var actual = prepared.Profiles[0];
                string name = serif ? "heavy serif title " + title : "bold heading with small date";
                Console.WriteLine($"Weight regression {name}: {actual.Typeface}/{actual.Weight.ToOpenTypeWeight()}, stroke={prepared.Evidence[0]?.StrokeEm}, reasons={string.Join(',', prepared.Evidence[0]?.UnknownReasons ?? Array.Empty<string>())}");
                if (actual.Weight.ToOpenTypeWeight() < 700 || serif && actual.Typeface != "Trirong") failures.Add(name);
            }
            finally { overlay.Close(); }
        }
        Require(failures.Count == 0, "Source-heavy display weights must survive preparation: " + string.Join(", ", failures));
    }
}
