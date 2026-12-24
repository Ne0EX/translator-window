using System.Drawing;
using System.Linq;
using Tsuzuki.Local;

internal static partial class Program
{
    private static void CheckTitleReplacement()
    {
        CheckTitlePlateBackground();
        var markerAccent = new[] { new SourceAccent("one", System.Windows.Media.Colors.Red) };
        Require(InlineEmphasis.FromTagged("one", "Alpha.", "<em>Alpha</em>", markerAccent, out _) is { Count: 1 },
            "Tagged accents may ignore punctuation but must preserve every lexical character.");
        Require(InlineEmphasis.FromTagged("one", "Alpha", "<em>Beta</em>", markerAccent, out _) is null
            && InlineEmphasis.FromTagged("one", "Alpha", "Alpha", markerAccent, out _) is null
            && InlineEmphasis.FromTagged("one", "Alpha", "<em>Al</em><em>pha</em>", markerAccent, out _) is null,
            "Changed words, missing tags and duplicate tags must abstain.");
        Require(InlineEmphasis.FromTagged("one", "Alpha-1", "<em>Alpha1</em>", markerAccent, out _) is null,
            "Marker validation cannot discard a meaning-carrying sign as punctuation.");
        Require(InlineEmphasis.FromTagged("one two", "Alpha, Beta", "<em>Alpha</em>, <em>Beta</em>",
            new[] { markerAccent[0], new SourceAccent("two", System.Windows.Media.Colors.Blue) }, out _) is null,
            "Unnumbered markers cannot prove identities after a multi-accent sentence reorders its words.");
        var plate = new TitlePlate(new System.Windows.Rect(20, 20, 80, 30),
            new System.Windows.Rect(16, 16, 88, 38), System.Windows.Media.Colors.Navy,
            System.Windows.Media.Colors.Teal, 4, "title-erase-unproven");
        Require(TitlePlate.Required("title-erase-unproven") && TitlePlate.Required("title-unreadable")
            && !TitlePlate.Required("title-unfit-span") && !TitlePlate.Required(null),
            "A pending layout fit is not evidence that a successful glyph erase needs a plate.");
        var platePixels = Enumerable.Repeat((byte)255, 120 * 80 * 4).ToArray();
        var glowPixels = (byte[])platePixels.Clone();
        for (int y = 24; y < 46; y++) for (int x = 24; x < 96; x++)
        {
            var color = y >= 28 && y < 42 && (x - 24) % 24 >= 4 && (x - 24) % 24 < 14
                ? System.Windows.Media.Colors.Yellow : System.Windows.Media.Colors.DeepPink;
            int at = (y * 120 + x) * 4; glowPixels[at] = color.B; glowPixels[at + 1] = color.G; glowPixels[at + 2] = color.R;
        }
        Require(DisplayLettering.MeasureBandRadius(glowPixels,120,80,new Rectangle(20,20,80,30),System.Windows.Media.Colors.Yellow) > 0
            && DisplayLettering.MeasureBandRadius(platePixels,120,80,new Rectangle(20,20,80,30),System.Windows.Media.Colors.Yellow) == 0,
            "A title's coloured support radius must come from core-to-band pixels; blank pixels cannot supply a ring.");
        var platePlan = plate.Cover(platePixels, 120, 80);
        var plateOwner = new TextRegion("title",new Rectangle(20,20,80,30));
        var neighbor = new TextRegion("dialogue",new Rectangle(90,5,20,16));
        Require(plate.CaptionSpan(new[] { plateOwner, neighbor },plateOwner).Top == neighbor.Bounds.Bottom,
            "Title fitting must account for a neighboring source before selecting its large display size.");
        Require(platePlan.CoversRow(20, 20, 80) && platePlan.CoversRow(20, 49, 80)
            && !platePlan.Covers(15, 20), "A title plate must replace its entire source span and stop at its soft edge.");
        var platePatch = platePlan.CreatePatch(default);
        Require(platePatch[(4 * 88 + 4) * 4 + 2] < 100 && platePatch[2] == 255,
            "A title plate must be opaque over lettering and fade into original pixels outside it.");
        Require(SubtitleOverlay.TitleReplacementComplete(new[] {
            new CaptionOutcome("plate", "local", CoverKind: "plate") }),
            "A full measured title plate is an atomic replacement, not an erase claim.");
        var pagePixels = Enumerable.Repeat((byte)255, 400 * 300 * 4).ToArray();
        for (int y = 100; y < 200; y++) for (int x = 280; x < 288; x++)
        {
            int at = (y * 400 + x) * 4;
            pagePixels[at] = 100; pagePixels[at + 1] = 140; pagePixels[at + 2] = 80;
        }
        Require(!ReadablePlacement.OffPageColumns(pagePixels, 400, 300)[280 / 4]
            && ReadablePlacement.OffPageColumns(pagePixels, 400, 300, new Rectangle(0, 100, 400, 100))[280 / 4]
            && !ReadablePlacement.OffPageColumns(pagePixels, 400, 300, new Rectangle(0, 100, 400, 100))[240 / 4],
            "Display-column widening must stop at a flat non-paper page edge within the title's own vertical span.");
        var region = new TextRegion("source", new Rectangle(80, 60, 60, 180)) {
            Cover = RegionCover.Single(new CoverPart(new Rectangle(0, 0, 60, 180),
                new Rectangle(-8, -8, 76, 196), new PatchState.Delivered("unneeded-test-key"))) };
        var source = new SourceStyleEvidence(Role: LetteringRole.Title, LetterHeight: 50,
            Footprint: new System.Windows.Rect(82, 15, 55, 240));
        Require(TitleLettering.ReplacementFailure(region, source) == "title-incomplete-footprint",
            "A recovered title extending past the cleaning request must remain whole and original.");
        var complete = source with { Footprint = new System.Windows.Rect(82, 65, 55, 170) };
        var coloured = complete with { Role = LetteringRole.Banner, Foreground = System.Windows.Media.Colors.Yellow,
            Outline = System.Windows.Media.Colors.DeepPink, Fill = null, Outlines = null };
        Require(TitleLettering.NeedsColourRecovery(coloured),
            "Unresolved coloured banner lettering must enter glyph recovery before replacement, regardless of role name.");
        Require(!TitleLettering.NeedsColourRecovery(coloured with { Fill = new Paint(new[] { System.Windows.Media.Colors.Yellow }, 0),
            Outlines = new[] { new Stroke(System.Windows.Media.Colors.DeepPink, .05) } }),
            "Already qualified banner paint keeps its accepted path.");
        Require(TitleLettering.ReplacementFailure(region, complete) is null,
            "A complete title footprint must not be rejected as an incomplete request.");
        Require(TitleLettering.ReplacementFailure(region, source with { Role = LetteringRole.Body }) is null,
            "Title completeness must not change ordinary dialogue.");
        var line = new TextRegion("source", new Rectangle(80, 60, 420, 60)) {
            Cover = RegionCover.Single(new CoverPart(new Rectangle(0, 0, 420, 60),
                new Rectangle(-8, -8, 436, 76), new PatchState.Delivered("unneeded-test-key"))),
            AccentLines = new[] { new SourceTextLine("source", new Rectangle(0, 0, 420, 60), false) } };
        var fragment = source with { LetterHeight = 50, Footprint = new System.Windows.Rect(270, 60, 220, 60) };
        Require(TitleLettering.ReplacementFailure(line, fragment) == "title-incomplete-span",
            "A partial measured title cannot replace a complete horizontal source line.");
        var fullLine = fragment with { Footprint = new System.Windows.Rect(85, 62, 410, 56) };
        Require(TitleLettering.ReplacementFailure(line, fullLine) is null,
            "Normal glyph margins must not reject a complete title line.");
        Require(TitleLettering.ReplacementFailure(line, fullLine with {
                Footprint = new System.Windows.Rect(71, 62, 424, 56) }) is null,
            "A one-sample footprint overhang is measurement precision, not an omitted glyph.");
        Require(TitleLettering.ReplacementFailure(line, fragment with {
                Footprint = new System.Windows.Rect(270, 60, 70, 60) }) is null,
            "A compact sound effect does not prove that the remainder of its box is missing title text.");
        Require(TitleLettering.ReplacementFailure(line, fragment with { LetterHeight = 25 }) is null,
            "An OCR box tall enough for multiple rows must not use a single-row completeness rule.");
        var independent = region with { TextCompleteness = SourceCompleteness.Complete,
            MembershipEvidence = PassageMembershipEvidence.IndependentDetection, MembershipConfidence = PassageMembershipConfidence.Confirmed };
        var columns = new[] { independent, independent with { Bounds = new Rectangle(240, 60, 60, 180) } };
        var matching = new[] { complete with { GroupingColor = System.Windows.Media.Colors.Magenta,
            GroupingStrokeMin = .06, GroupingStrokeMax = .08 },
            complete with { Footprint = new System.Windows.Rect(242, 65, 55, 170),
                GroupingColor = System.Windows.Media.Colors.Magenta, GroupingStrokeMin = .07, GroupingStrokeMax = .09 } };
        // The full title spans one enclosing source extent; its columns share all independent style evidence.
        columns[1] = columns[1] with { Bounds = new Rectangle(180, 60, 60, 180) };
        matching[1] = matching[1] with { Footprint = new System.Windows.Rect(182, 65, 55, 170) };
        var grouped = TitleLettering.Group(columns, matching);
        Require(grouped[0].PassageId is not null && grouped[0].PassageId == grouped[1].PassageId
            && grouped[1].PassageOrder == 0 && TextRegion.TranslationReady(grouped).All(value => value),
            "Matched title columns must translate once in source reading order.");
        Require(TitleLettering.Group(columns, new[] { matching[0], matching[1] with { GroupingColor = System.Windows.Media.Colors.Green } })
            .All(value => value.PassageId is null), "Different lettering colours do not prove a shared title.");
        Require(TitleLettering.Group(columns, new[] { matching[0], matching[1] with { GroupingStrokeMin = .15, GroupingStrokeMax = .2 } })
            .All(value => value.PassageId is null), "Different source stroke evidence must not group titles.");
        // The reader judges each column alone. A joined title is held back whole or not at all, by the mean over all its letters.
        TextRegion Column(int i, int letters, double score, bool held = false) => columns[i] with { Text = new string('字', letters), RecognitionScore = score, TitleUnreadable = held };
        foreach (var (parts, held) in new[] { (new[] { Column(0, 4, -.9, true), Column(1, 2, -.3) }, true), (new[] { Column(0, 2, -.9, true), Column(1, 8, -.1) }, false) })
        {
            var title = TitleLettering.Group(parts, matching);
            Require(title.All(part => part.PassageCount == 2 && part.TitleUnreadable == held), "Half a title was held back, or not by all its letters.");
            Require(TitleLettering.Group(title.Select(part => part with { PassageId = null, PassageOrder = 0, PassageCount = 1 }).ToArray(), matching)
                .All(part => part.PassageCount == 2 && part.TitleUnreadable == held), "The next scan reads the parts back and must decide the same.");
        }
        Require(TitleLettering.Group(new[] { Column(0, 4, -.9, true) with { TitleSubstitution = new TitleSubstitution("字", "字", 0, 0, "page:7") }, Column(1, 2, -.3) }, matching)
            .All(part => part.PassageCount == 2 && !part.TitleUnreadable), "A title with a name found elsewhere is not held back.");
        Require(TitleLettering.Group(new[] { Column(0, 4, -.9, true) with { SecondLookFailed = true }, Column(1, 2, -.3) }, matching).All(part => part.PassageId is null),
            "A column whose second look failed is not joined.");
        var scrolled = grouped.Select(value => value with { Bounds = new Rectangle(value.Bounds.X, value.Bounds.Y + 20,
            value.Bounds.Width, value.Bounds.Height) }).ToArray();
        Require(TitleLettering.Group(scrolled, matching).Select(value => value.PassageId).SequenceEqual(grouped.Select(value => value.PassageId)),
            "Verified movement must retain a complete lettering passage identity.");
        var waiting = columns.ToArray(); waiting[1] = waiting[1] with { Text = "" };
        Require(!TextRegion.TranslationReady(TitleLettering.TranslationCandidates(waiting, matching)).Any(value => value),
            "A first title column must wait for the remaining OCR context before translation.");
        Require(TextRegion.TranslationReady(TitleLettering.TranslationCandidates(columns, matching)).All(value => value),
            "A complete page must release all proven title passages.");
        Require(TextRegion.TranslationReady(TitleLettering.TranslationCandidates(new[] { waiting[0],
                waiting[1] with { Bounds = new Rectangle(1000, 60, 60, 180) } }, matching))[0],
            "An unrelated unread block must not delay a title's translation.");
        Require(TextRegion.TranslationReady(TitleLettering.TranslationCandidates(waiting,
                new[] { matching[0] with { Role = LetteringRole.Body }, matching[1] }))[0],
            "Waiting for a title must not delay already recognized body dialogue.");
        var replaced = new CaptionOutcome("qualified-lettering-covered", "local", CoverKind: "inpainted");
        Require(SubtitleOverlay.TitleReplacementComplete(new[] { replaced, replaced }), "Complete title members publish together.");
        Require(!SubtitleOverlay.TitleReplacementComplete(new[] { replaced, replaced with { CoverComplete = false } }),
            "A partial erase must withhold the entire title.");
        Require(!SubtitleOverlay.TitleReplacementComplete(new[] { replaced, replaced with { Placement = "passage-fallback" } }),
            "A title cannot publish one translated column and leave the other original.");
        Require(TitleLettering.ReplacementFailure(grouped[0], complete) == "title-unproven-group-mask",
            "Grouping colour is not permission to erase art with a rectangle.");
        var credit = region with { Disposition = SourceTextDisposition.LatinMixed };
        Require(TitleLettering.ReplacementFailure(credit, source with { Role = LetteringRole.Credit }, "NAME...") == "credit-unclean-name",
            "A bilingual credit cannot be overwritten by an untranslated or truncated name.");
        Require(TitleLettering.ReplacementFailure(credit, source with { Role = LetteringRole.Body }, "NAME...") is null,
            "Name validation must not reject ordinary dialogue containing Latin text.");
        Require(TitleLettering.ReplacementFailure(region with { AccentLines = new[] {
                new SourceTextLine("chapter heading", new Rectangle(0, 0, 60, 180), true) } },
            source with { Role = LetteringRole.Heading }) == "title-unfit-heading-span",
            "An unfitted vertical heading must not become a tiny horizontal block.");
    }
}
