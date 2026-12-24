using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckStyleGeometry()
    {
        CheckTitleReplacement();
        CheckRegionalWorkGate();
        const int width = 480, height = 240;
        var regions = new[] {
            new TextRegion("\u5927\u6587\u5b57", new Rectangle(20, 20, 180, 60)),
            new TextRegion("\u672c\u6587", new Rectangle(20, 150, 80, 50)),
            new TextRegion("\u672c\u6587", new Rectangle(160, 150, 80, 50)),
            new TextRegion("\u672c\u6587", new Rectangle(300, 150, 80, 50))
        }.Select(region => region with { TextCompleteness = SourceCompleteness.Complete,
            MembershipEvidence = PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence = PassageMembershipConfidence.Confirmed }).ToArray();
        var targets = new[] { "TITLE", "body", "body", "body" };
        var evidence = new SourceStyleEvidence?[] { new(LetterHeight: 60, ScaleIsEstimate: true),
            new(LetterHeight: 20), new(LetterHeight: 20), new(LetterHeight: 20) };
        var pixels = new byte[width * height * 4];
        for (int at = 0; at < pixels.Length; at += 4)
        { pixels[at] = pixels[at + 1] = pixels[at + 2] = 100; pixels[at + 3] = 255; }
        for (int region = 0; region < regions.Length; region++)
            for (int glyph = 0; glyph < 3; glyph++)
                for (int y = regions[region].Bounds.Y + 6; y < regions[region].Bounds.Y + 6 + (region == 0 ? 40 : 20); y++)
                    for (int x = regions[region].Bounds.X + 6 + glyph * 22; x < regions[region].Bounds.X + 16 + glyph * 22; x++)
                    { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();

        string Digest(bool enabled, bool measure)
        {
            var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
                with { AutoStyling = enabled };
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            try
            {
                var input = measure ? overlay.PrepareStyleEvidenceAsync(frame, regions, enabled, default).GetAwaiter().GetResult() : evidence;
                var prepared = overlay.PrepareCaptionStylesAsync(frame, regions, targets, input, profile, default).GetAwaiter().GetResult();
                overlay.RenderPrepared(new Rectangle(0, 0, width, height), regions, targets, SubtitleStyle.Overwrite,
                    prepared.Evidence, 6, frame, japaneseToThai: true, captionStyle: profile, preparedCaptions: prepared,
                    schedulePreparation: false);
                var visuals = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                var captions = visuals
                    .Where(border => border.Child is TextBlock && border.Uid != "association-badge")
                    .OrderBy(border => (int)border.Tag).ToArray();
                Require(captions.Length == regions.Length, $"Expected {regions.Length} captions with styling={enabled}, got {captions.Length}.");
                var captionDigest = string.Join(" | ", captions.Select(border => {
                    var text = (TextBlock)border.Child;
                    int index = (int)border.Tag;
                    return $"{index}:{Canvas.GetLeft(border)},{Canvas.GetTop(border)},{border.Width},{border.Height};" +
                        $"size={text.FontSize};layout={CharacterLayout(text)};" +
                        $"transform={text.RenderTransform.Value};placement={overlay.Outcomes[index].Placement};" +
                        $"role={prepared.Evidence[index]?.Role};footprint={prepared.Evidence[index]?.Footprint}";
                }));
                var coverDigest = string.Join(" | ", visuals.Where(border => border.Child is null || border.Uid == "association-badge")
                    .OrderBy(border => (int)border.Tag).ThenBy(border => border.Child is null ? 0 : 1)
                    .Select(border => $"{border.Tag}:{(border.Child is null ? "cover" : "badge")}:" +
                        $"{Canvas.GetLeft(border)},{Canvas.GetTop(border)},{border.Width},{border.Height}"));
                return captionDigest + " / " + coverDigest;
            }
            finally { overlay.Close(); }
        }
        string off = Digest(false, false), on = Digest(true, false);
        string fast = Digest(false, true), styled = Digest(true, true);
        Require(off == on && fast == styled, $"Auto-styling must leave full-layout geometry unchanged.\n" +
            $"Shared evidence, off: {off}\nShared evidence, on:  {on}\n" +
            $"Measured evidence, off: {fast}\nMeasured evidence, on:  {styled}");
        Console.WriteLine("PASS: auto-styling on/off full-layout geometry digests match.");
        CheckProvisionalStyleGeometry();
        CheckPatchedBrushes();
        CheckBaseBareOutline();
        CheckOverflowFillFallback();
        CheckPlacedStyleCache();
        CheckPlacedStyleGeometry();
        CheckClippedDisplayWeight();
        CheckHeavyReferenceFallback();
        CheckStyledBodyClip();
        CheckParentedStyleGeometry();
        CheckUnownedPatchReadability();
        CheckPaintBudgetAndRing();
    }

    private static void CheckRegionalWorkGate()
    {
        const int width = 480, height = 240;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        var regions = new[] { new TextRegion("ordinary", new Rectangle(90, 75, 50, 90)),
            new TextRegion("another", new Rectangle(330, 75, 50, 90)) }.Select(region => region with {
                TextCompleteness = SourceCompleteness.Complete, MembershipEvidence = PassageMembershipEvidence.IndependentDetection,
                MembershipConfidence = PassageMembershipConfidence.Confirmed,
                Cover = RegionCover.Single(new CoverPart(new Rectangle(0, 0, 50, 90),
                    new Rectangle(0, 0, 50, 90), new PatchState.Pending())) }).ToArray();
        void Ink(int x, int y) { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
        foreach (var region in regions)
        {
            for (int y = 50; y <= 190; y++) { Ink(region.Bounds.X - 25, y); Ink(region.Bounds.X + 75, y); }
            for (int x = region.Bounds.X - 25; x <= region.Bounds.X + 75; x++) { Ink(x, 50); Ink(x, 190); }
            for (int y = 80; y < 160; y += 20) for (int yy = y; yy < y + 10; yy++)
                for (int x = region.Bounds.X + 15; x < region.Bounds.X + 31; x++) Ink(x, yy);
        }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4); frame.Freeze();
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" }) with { AutoStyling = true };
        var targets = new[] { "sample", "sample" };
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        var cold = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            PreparedCaptionStyles Prepare(SubtitleOverlay owner, TextRegion[] source)
            {
                var evidence = owner.PrepareStyleEvidenceAsync(frame, source, true, default).GetAwaiter().GetResult();
                return owner.PrepareCaptionStylesAsync(frame, source, targets, evidence, profile, default).GetAwaiter().GetResult();
            }
            var initial = Prepare(overlay, regions);
            var changed = regions.ToArray(); changed[1] = changed[1] with { Text = "changed" };
            var reused = Prepare(overlay, changed);
            var measured = Prepare(cold, changed);
            Require(ReferenceEquals(initial.Evidence[0], reused.Evidence[0]), "Unchanged body ink must skip resampling when another recognition arrives.");
            Require(System.Text.Json.JsonSerializer.Serialize(reused.Evidence) == System.Text.Json.JsonSerializer.Serialize(measured.Evidence),
                "Regional reuse must equal a cold measurement, including budget and abstention reasons.");
            overlay.RenderPrepared(new Rectangle(0, 0, width, height), changed, targets, SubtitleStyle.Overwrite,
                reused.Evidence, 5, frame, captionStyle: profile, preparedCaptions: reused, schedulePreparation: false);
            Require(overlay.UnusedInpainting(frame, changed, reused, default).Count == 0,
                "Unknown paint must retain the patch-dependent readability treatment even when its background is unused.");
            var ordinary = reused with { Evidence = reused.Evidence.Select(value => value! with { Role = LetteringRole.Body }).ToArray() };
            Require(overlay.UnusedInpainting(frame, changed, ordinary, default).SetEquals(new[] { 0, 1 }),
                "Complete closed white body covers must not request art the renderer cannot consume: "
                    + System.Text.Json.JsonSerializer.Serialize(new { roles = reused.Evidence.Select(value => value?.Role),
                        weights = reused.Profiles.Select(value => value.Weight.ToOpenTypeWeight()), overlay.Outcomes }));
            var display = reused with { Evidence = reused.Evidence.Select(value => value! with { Role = LetteringRole.Title }).ToArray() };
            Require(overlay.UnusedInpainting(frame, changed, display, default).Count == 0, "Titles retain the full inpaint path.");
            var heavy = ordinary with { Profiles = ordinary.Profiles.Select(value => value with { Weight = FontWeights.Bold }).ToArray() };
            Require(overlay.UnusedInpainting(frame, changed, heavy, default).Count == 0, "Heavy lettering retains the full inpaint path.");
            var otherFrame = frame.Clone(); otherFrame.Freeze();
            Require(overlay.UnusedInpainting(otherFrame, changed, ordinary, default).Count == 0, "A cover proof cannot authorize another frame.");
            var noPatch = changed.Select(region => region with { Cover = new RegionCover(region.Cover.Parts
                .Select(part => part with { Patch = new PatchState.NotNeeded() }).ToArray()) }).ToArray();
            var qualified = Prepare(overlay, noPatch);
            overlay.RenderPrepared(new Rectangle(0, 0, width, height), noPatch, targets, SubtitleStyle.Overwrite,
                qualified.Evidence, 5, frame, captionStyle: profile, preparedCaptions: qualified, schedulePreparation: false);
            Require(overlay.UnusedInpainting(frame, noPatch, qualified, default).SetEquals(new[] { 0, 1 }),
                "Renderer-qualified NotNeeded covers must retain their no-reconstruction classification.");
            var overlapping = noPatch.ToArray();
            overlapping[1] = overlapping[1] with { Bounds = new Rectangle(115, 75, 50, 90) };
            var rejected = Prepare(overlay, overlapping);
            overlay.RenderPrepared(new Rectangle(0, 0, width, height), overlapping, targets, SubtitleStyle.Overwrite,
                rejected.Evidence, 5, frame, captionStyle: profile, preparedCaptions: rejected, schedulePreparation: false);
            Require(!overlay.UnusedInpainting(frame, overlapping, rejected, default).Contains(0),
                "An overlapping neighbor rejecting the renderer's erase must escalate NotNeeded to reconstruction.");
            Require(overlay.Outcomes[0].Placement != "local" || overlay.Outcomes[0].CoverKind != "none",
                "An overlap rejection must never publish a successful bare local overwrite.");
            var cut = reused with { Evidence = new[] { reused.Evidence[0]! with { Role = LetteringRole.Title, LetterHeight = 40,
                Footprint = new Rect(90, 20, 50, 200) }, ordinary.Evidence[1] } };
            overlay.RenderPrepared(new Rectangle(0, 0, width, height), changed, targets, SubtitleStyle.Overwrite,
                cut.Evidence, 5, frame, captionStyle: profile, preparedCaptions: cut, schedulePreparation: false);
            Require(overlay.Outcomes[0].CoverReason == "title-incomplete-footprint" && overlay.UnusedInpainting(frame, changed, cut, default).SetEquals(new[] { 0, 1 }),
                "A title that stays in the source needs no rebuilt art.");
            overlay.RestorePrevious();
            Require(overlay.UnusedInpainting(frame, changed, cut, default).SetEquals(new[] { 0, 1 }),
                "What needs no rebuilt art is the same when the draw is taken back.");
            var moved = changed.ToArray(); moved[1] = moved[1] with { Bounds = new Rectangle(329, 75, 50, 90) };
            var freshNeighbors = Prepare(overlay, moved);
            Require(!ReferenceEquals(freshNeighbors.Evidence[0], reused.Evidence[0]), "A changed neighbour must invalidate the exclusion proof.");
        }
        finally { overlay.Close(); cold.Close(); }
    }

    private static void CheckHeavyReferenceFallback()
    {
        const string value = "ทดสอบข้อความตัวหนา";
        const double size = 24;
        var reference = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
            with { AutoStyling = true, Typeface = "Leelawadee UI", Weight = FontWeights.Normal, Effect = CaptionEffect.None };
        double Width(FontFamily family, FontWeight weight) => new FormattedText(value,
            System.Globalization.CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal), size, Brushes.Black, 1)
            .BuildGeometry(new Point()).Bounds.Width;
        var referenceFont = new FontFamily(reference.Typeface);
        double boldWidth = Width(referenceFont, FontWeights.Bold);
        string wider = new[] { "Kanit", "Trirong", "Fahkwang", "Mitr" }
            .First(family => Width(ThaiFonts.Family(family), FontWeights.Bold) > boldWidth + 8);
        var slot = new Size(boldWidth + 4, 100);
        var text = new OutlinedTextBlock { Text = value, FontFamily = referenceFont, FontWeight = FontWeights.Normal,
            FontSize = size, Foreground = Brushes.Black, TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Center,
            Width = slot.Width, Height = slot.Height };
        var border = new Border { Width = slot.Width, Height = slot.Height, Child = text };
        border.Measure(slot); border.Arrange(new Rect(new Point(), slot)); border.UpdateLayout();
        var requested = reference with { Typeface = wider, Weight = FontWeights.Bold };
        object[] args = { border, text, requested, reference, slot, false };
        var applied = (CaptionStyleProfile)typeof(SubtitleOverlay).GetMethod("ApplyPlacedStyle",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, args)!;
        Require((bool)args[5] && applied.Typeface == reference.Typeface && applied.Weight == FontWeights.Bold
            && text.FontSize == size && border.Width == slot.Width && border.Height == slot.Height,
            "When a heavy display face is too wide, a fitting heavy reference face must preserve emphasis inside the unchanged slot.");
    }

    private static void CheckStyledBodyClip()
    {
        const string value = "ทดสอบ\nข้อความตัวหนา\nหลายบรรทัด";
        var reference = new CaptionStyleProfile(CaptionRole.Auto, "Kanit", FontWeights.Normal,
            Colors.Black, CaptionEffect.None, Colors.White) { AutoStyling = true };
        foreach (var weight in new[] { FontWeights.Bold, FontWeights.Black })
        foreach (double size in new[] { 18d, 25d, 36d })
        foreach (bool narrow in new[] { false, true })
        foreach (bool explicitSize in new[] { false, true })
        {
            var family = ThaiFonts.Family("Kanit");
            double widest = value.Split('\n').Max(line => new FormattedText(line,
                System.Globalization.CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal), size, Brushes.Black, 1)
                .BuildGeometry(new Point()).Bounds.Width);
            var slot = new Size(widest + (narrow ? -1 : 6), size * 6);
            var text = new OutlinedTextBlock { Text = value, FontFamily = family, FontWeight = FontWeights.Normal,
                FontSize = size, Foreground = Brushes.Black, TextWrapping = TextWrapping.NoWrap,
                TextAlignment = TextAlignment.Center, ClipToBounds = explicitSize };
            var border = new Border { Width = explicitSize ? slot.Width : double.NaN,
                Height = explicitSize ? slot.Height : double.NaN, Padding = new Thickness(4), Child = text };
            border.Measure(slot); border.Arrange(new Rect(new Point(), slot)); border.UpdateLayout();
            object[] args = { border, text, reference with { Weight = weight }, reference, slot, false };
            typeof(SubtitleOverlay).GetMethod("ApplyPlacedStyle",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, args);
            Require((bool)args[5] && text.FontWeight.ToOpenTypeWeight() >= 700
                && (narrow || text.FontWeight == weight && text.FontSize == size)
                && text.FontSize >= Math.Min(size, Math.Max(12, Math.Max(Math.Ceiling(size * .8), size - 2))),
                "The heavy body fixture must fit its outer caption bounds without losing emphasis or readability.");
            var ink = text.BuildTextGeometry();
            var placed = new GeometryGroup { Transform = (Transform)text.TransformToAncestor(border) };
            placed.Children.Add(ink);
            Require(Geometry.Combine(placed, new RectangleGeometry(new Rect(new Point(),slot)),
                GeometryCombineMode.Exclude, null).GetArea(.001,ToleranceType.Absolute) <= .001,
                "Every heavy body line must fit inside its drawn bounds.");
            var clip = VisualTreeHelper.GetClip(text);
            Require(clip is null || Geometry.Combine(ink,clip,GeometryCombineMode.Exclude,null)
                .GetArea(.001,ToleranceType.Absolute) <= .001,
                "A heavy body line fitting its caption must lose zero glyph area to the inner layout clip.");
        }
        Console.WriteLine("PASS: multiline Bold/Black body captions retain complete glyphs inside padded caption bounds.");
    }

    private static string CharacterLayout(TextBlock text)
    {
        var positions = new System.Collections.Generic.List<string>();
        var cursor = text.ContentStart;
        while (cursor is not null && cursor.CompareTo(text.ContentEnd) < 0)
        {
            if (cursor.GetPointerContext(System.Windows.Documents.LogicalDirection.Forward)
                == System.Windows.Documents.TextPointerContext.Text)
            {
                string run = cursor.GetTextInRun(System.Windows.Documents.LogicalDirection.Forward);
                for (int i = 0; i < run.Length; i++)
                    if (run[i] is not ('\r' or '\n'))
                    {
                        var at = cursor.GetPositionAtOffset(i)!;
                        var box = at.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward);
                        // Face changes may alter glyph advances; line assignment and vertical placement belong to layout.
                        positions.Add($"{run[i]}:{box.Y:F3}");
                    }
                cursor = cursor.GetPositionAtOffset(run.Length);
            }
            else cursor = cursor.GetNextContextPosition(System.Windows.Documents.LogicalDirection.Forward);
        }
        return string.Join(";", positions);
    }

    private static void CheckProvisionalStyleGeometry()
    {
        const int width = 480, height = 320;
        const string thai = "\u0e01\u0e32\u0e23\u0e2d\u0e48\u0e32\u0e19\u0e2b\u0e19\u0e31\u0e07\u0e2a\u0e37\u0e2d \u0e17\u0e33\u0e43\u0e2b\u0e49\u0e40\u0e23\u0e32 \u0e21\u0e35\u0e04\u0e27\u0e32\u0e21\u0e2a\u0e38\u0e02";
        var targets = new[] { thai + " " + thai, thai, thai, thai };
        var regions = new[] { new Rectangle(20, 20, 190, 90), new Rectangle(265, 20, 170, 90),
            new Rectangle(20, 180, 190, 100), new Rectangle(265, 180, 170, 100) }
            .Select(bounds => new TextRegion("\u672c\u6587", bounds, TextCompleteness: SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
        var evidence = regions.Select((region, i) => (SourceStyleEvidence?)new SourceStyleEvidence(
            LetterHeight: i == 0 ? 60 : 20, Role: i == 0 ? LetteringRole.Title : LetteringRole.Body,
            Footprint: new Rect(region.Bounds.X, region.Bounds.Y, region.Bounds.Width, region.Bounds.Height),
            Foreground: Colors.Magenta, FontCategory: ThaiTypefaceCategory.Rounded, Weight: .3,
            Fill: new Paint(new[] { Colors.Yellow, Colors.Red }, 90), Outline: Colors.Blue, OutlineRatio: .2,
            Accents: new[] { new SourceAccent("\u672c", Colors.Pink) }, PatchEvidence: true)).ToArray();
        var bytes = new byte[width * height * 4];
        for (int at = 0; at < bytes.Length; at += 4)
        { bytes[at] = bytes[at + 1] = bytes[at + 2] = 100; bytes[at + 3] = 255; }
        // Source ink lets the cover and scale checks qualify this as text rather than an empty art rectangle.
        for (int region = 0; region < regions.Length; region++)
            for (int glyph = 0; glyph < 3; glyph++)
                for (int y = regions[region].Bounds.Y + 6; y < regions[region].Bounds.Y + 6 + (region == 0 ? 40 : 20); y++)
                    for (int x = regions[region].Bounds.X + 6 + glyph * 22; x < regions[region].Bounds.X + 16 + glyph * 22; x++)
                    { int at = (y * width + x) * 4; bytes[at] = bytes[at + 1] = bytes[at + 2] = 0; }

        string Digest(bool enabled, bool patches)
        {
            var selected = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
                with { AutoStyling = enabled };
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            try
            {
                var results = new System.Collections.Generic.List<string>();
                // Reuse the overlay so identical source pixels at a new DPI exercise cached geometry invalidation.
                foreach (double dpi in new[] { 96d, 144d })
                {
                    var frame = BitmapSource.Create(width, height, dpi, dpi, PixelFormats.Bgra32, null, bytes, width * 4);
                    frame.Freeze();
                    // The first partial result and subsequent arrivals exercise RenderPrepared's provisional path.
                    foreach (int count in new[] { 1, regions.Length })
                    {
                        var translations = targets.Select((target, i) => i < count ? target : "").ToArray();
                        var current = patches ? regions.Select(region => region with {
                            Cover = RegionCover.Single(new CoverPart(new Rectangle(0, 0, region.Bounds.Width, region.Bounds.Height),
                                new Rectangle(0, 0, region.Bounds.Width, region.Bounds.Height),
                                new PatchState.Missing(PatchFailure.Disabled))) }).ToArray() : regions;
                        overlay.RenderPrepared(new Rectangle(0, 0, width, height), current, translations,
                            SubtitleStyle.Overwrite, evidence, 6, frame, japaneseToThai: true,
                            allowMissingTranslations: true, captionStyle: selected, schedulePreparation: false);
                        overlay.UpdateLayout();
                        var visuals = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                        var captions = visuals.Where(border => border.Child is TextBlock && border.Uid != "association-badge").ToArray();
                        Require(captions.Length == count, $"Provisional render lost a translated caption: {captions.Length}/{count}; {string.Join(" | ", overlay.Outcomes.Select(item => item.ToString()))}.");
                        results.Add(string.Join("|", visuals.Select(border => {
                            var text = border.Child as TextBlock;
                            return $"{border.Tag}:{border.Uid}:{Canvas.GetLeft(border)},{Canvas.GetTop(border)},{border.Width},{border.Height};" +
                                $"{(text is null ? "" : CharacterLayout(text))};{text?.FontSize};{text?.RenderTransform.Value}";
                        })));
                    }
                }
                return string.Join(" / ", results);
            }
            finally { overlay.Close(); }
        }
        foreach (bool patches in new[] { false, true })
        {
            string off = Digest(false, patches), on = Digest(true, patches);
            Require(off == on,
                $"Provisional/progressive Thai geometry and covers must ignore styling across DPI changes, patches={patches}.\nOff: {off}\nOn: {on}");
        }
        Console.WriteLine("PASS: provisional/progressive Thai wraps and cover geometry ignore face, paint and accent evidence at 96/144 DPI.");
    }


    private static void CheckPaintBudgetAndRing()
    {
        var selected = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
            with { AutoStyling = true, Foreground = Colors.White, SourceForegroundQualified = true };
        var paint = new CaptionPaint(Colors.White, null, null, 0,
            new Stroke(Colors.Black, .07), null, null, null, null);
        Require(CaptionStyles.OnCover(selected with { Paint = paint }, Colors.White).Foreground == Colors.White,
            "An opaque body-scale ring may carry low-contrast fill.");
        foreach (var ring in new[] { new Stroke(Colors.Black, .001), new Stroke(Color.FromArgb(128, 0, 0, 0), .07) })
            Require(CaptionStyles.OnCover(selected with { Paint = paint with { Inner = ring } }, Colors.White).Foreground == Colors.Black,
                "Hairline or translucent rings cannot carry white fill on white ground.");
        foreach (var role in new[] { LetteringRole.Display, LetteringRole.Credit, LetteringRole.Body })
        {
            var resolved = CaptionStyles.ForHierarchy(selected, CaptionHierarchy.Title,
                new SourceStyleEvidence(Role: role, FontCategory: ThaiTypefaceCategory.Rounded),
                new[] { "Leelawadee UI", "Mitr" }, "ทดสอบ", matchFaces: true);
            Require(resolved.Typeface == selected.Typeface, "Only Title/Banner/Heading may select decorative matched faces.");
        }
        var reference = selected with { Typeface = "Kanit", Weight = FontWeights.Normal,
            Foreground = Colors.Black, SourceForegroundQualified = false, Paint = null };
        var requested = reference with { Typeface = "Mitr", Paint = paint with { Start = Colors.Blue, Inner = null } };
        var apply = typeof(SubtitleOverlay).GetMethod("ApplyPlacedStyle",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var slot = new Size(480, 400);
        var captions = Enumerable.Range(0, 25).Select(_ => {
            var text = new OutlinedTextBlock { Text = string.Join("\n", Enumerable.Repeat(new string('\u0e01', 20), 4)),
                FontFamily = ThaiFonts.Family("Kanit"), FontWeight = FontWeights.Normal, FontSize = 24,
                Foreground = Brushes.Black, LineHeight = 30, TextWrapping = TextWrapping.NoWrap,
                Width = slot.Width, Height = slot.Height, Padding = new Thickness(8),
                TextEffects = new TextEffectCollection(Enumerable.Range(0, 4).Select(line => new TextEffect {
                    PositionStart = line * 21, PositionCount = 20, Transform = new TranslateTransform(line % 2 == 0 ? 3 : -3, 0) })) };
            var border = new Border { Width = slot.Width, Height = slot.Height, Child = text };
            border.Measure(slot); border.Arrange(new Rect(new Point(), slot)); border.UpdateLayout();
            return (border, text);
        }).ToArray();
        void Render()
        {
            foreach (var (border, text) in captions)
            {
                object[] args = { border, text, requested, reference, slot, false };
                apply.Invoke(null, args);
                Require((bool)args[5], "The timing caption must fit its slot.");
            }
        }
        Render();
        Require(captions.All(caption => caption.text.FontFamily.Source == ThaiFonts.Family("Mitr").Source
            && caption.text.GlyphOffset != default), "Timing must exercise a changed face with nonzero centering.");
        var elapsed = new double[20];
        for (int frame = 0; frame < elapsed.Length; frame++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew(); Render();
            elapsed[frame] = watch.Elapsed.TotalMilliseconds;
        }
        Array.Sort(elapsed);
        // T20's per-frame rescore allowance is 30 ms; this exercises 25 cached 80-character captions.
        Require(elapsed[18] <= 30, $"25 x 80 styled-caption redraw p95 must be <=30 ms, observed {elapsed[18]:F2} ms.");
        foreach (var (_, text) in captions)
        {
            var first = text.BuildTextGeometry();
            Require(ReferenceEquals(first, text.BuildTextGeometry()), "An unchanged caption must reuse its geometry.");
            var offset = text.GlyphOffset;
            text.GlyphOffset = default;
            var unshifted = text.BuildTextGeometry();
            text.GlyphOffset = offset;
            Require(ReferenceEquals(first, text.BuildTextGeometry()), "Centering must reuse the shifted paths after measuring unshifted ink.");
            text.TextEffects[0].Transform = new TranslateTransform(6, 0);
            Require(!ReferenceEquals(first, text.BuildTextGeometry()), "Changed line transforms must invalidate cached geometry.");
            first = text.BuildTextGeometry();
            text.FontSize += 1;
            Require(!ReferenceEquals(first, text.BuildTextGeometry()), "Changed font metrics must invalidate cached geometry.");
        }
        {
            var (border, text) = captions[0];
            // The preceding path-cache checks mutate metrics; restore this caption's accepted footprint.
            text.FontSize = 24;
            text.TextEffects[0].Transform = new TranslateTransform(3, 0);
            CaptionStyleProfile Apply(CaptionStyleProfile profile, Size selectedSlot)
            {
                object[] args = { border, text, profile, reference, selectedSlot, false };
                var result = (CaptionStyleProfile)apply.Invoke(null, args)!;
                Require((bool)args[5], "Changed cache inputs must still fit the timing caption.");
                return result;
            }
            var previous = Apply(requested, slot);
            Require(ReferenceEquals(previous, Apply(requested, slot)), "An unchanged placement must reuse its applied profile.");
            var accent = new TextEffect { PositionStart = 0, PositionCount = 1, Foreground = Brushes.HotPink };
            text.TextEffects.Add(accent);
            Require(ReferenceEquals(previous, Apply(requested, slot)) && text.TextEffects.Contains(accent),
                "Changed accents must redraw without losing the cached placement or their colours.");
            text.Text = text.Text[..^1];
            var changed = Apply(requested, slot);
            Require(!ReferenceEquals(previous, changed), "Changed text must invalidate completed placement.");
            previous = changed;
            text.FontSize -= 1;
            changed = Apply(requested, slot);
            Require(!ReferenceEquals(previous, changed), "Changed font metrics must invalidate completed placement.");
            previous = changed;
            text.TextEffects[0].Transform = new TranslateTransform(2, 0);
            changed = Apply(requested, slot);
            Require(!ReferenceEquals(previous, changed), "Changed line transforms must invalidate completed placement.");
            previous = changed;
            changed = Apply(requested, new Size(slot.Width + 1, slot.Height));
            Require(!ReferenceEquals(previous, changed), "A changed slot must invalidate completed placement.");
            var recoloured = requested with { Paint = requested.Paint! with { Start = Colors.Green } };
            changed = Apply(recoloured, slot);
            Require(!ReferenceEquals(previous, changed) && text.Paint?.Start == Colors.Green,
                "Changed paint must replace the cached treatment.");
        }
        Console.WriteLine($"PASS: opaque ring floor; decorative role restriction; 25 x 80 caption p95={elapsed[18]:F2}ms.");
    }

    private static void CheckPatchedBrushes()
    {
        const int width = 12, height = 8;
        var capture = new Rectangle(100, 200, width, height);
        var area = new Rectangle(103, 201, 6, 6);
        var white = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var patched = typeof(SubtitleOverlay).GetMethod("Patched", flags)!;
        var composite = typeof(SubtitleOverlay).GetMethod("CompositeBrush", flags)!;
        BitmapSource Image(int w, int h, Func<int, int, Color> color)
        {
            var bytes = new byte[w * h * 4];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
            {
                var c = color(x, y); int at = (y * w + x) * 4;
                bytes[at] = c.B; bytes[at + 1] = c.G; bytes[at + 2] = c.R; bytes[at + 3] = c.A;
            }
            var image = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bytes, w * 4);
            image.Freeze(); return image;
        }
        var dark = new ImageBrush(Image(1, 1, (_, _) => Color.FromRgb(40, 40, 40))) { Stretch = Stretch.Fill };
        var translucent = new ImageBrush(Image(1, 1, (_, _) => Color.FromArgb(128, 80, 80, 80))) { Stretch = Stretch.Fill };
        var union = new Rectangle(102, 202, 8, 4);
        var fills = new System.Collections.Generic.List<(Brush Brush, Rectangle Bounds)> {
            (dark, new Rectangle(102, 202, 3, 4)), (translucent, new Rectangle(107, 202, 3, 4)) };
        var drawing = (Brush)composite.Invoke(null, new object[] { fills, union })!;
        Require(drawing is DrawingBrush, "The fixture exercises the actual composite patch brush.");
        Check(drawing, union, (x, y) => y >= 202 && y < 206 ? x < 105 ? 40 : x >= 107 ? 167 : 255 : 255);

        var texture = Image(10, 6, (x, y) => x >= 2 && x < 8 && y >= 1 && y < 5
            ? Color.FromArgb(128, 80, 80, 80) : Colors.White);
        var absolute = new ImageBrush(texture) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(2, 1, 6, 4) };
        Check(absolute, new Rectangle(102, 202, 6, 4),
            (x, y) => x < 108 && y >= 202 && y < 206 ? 167 : 255);
        Console.WriteLine("PASS: underlay sampling includes composite and cropped image patches, transparency, clipped overlap and stopAt order.");

        void Check(Brush brush, Rectangle bounds, Func<int, int, int> expected)
        {
            var cover = new Border { Background = brush };
            var caption = new Border { Child = new TextBlock() };
            var later = new Border { Background = Brushes.White };
            var visuals = new System.Collections.Generic.List<(Border Border, Rectangle Bounds)> {
                (cover, bounds), (caption, area), (later, capture) };
            var pixels = (byte[])patched.Invoke(null, new object?[] { visuals, white, capture, area, caption })!;
            for (int y = 0; y < area.Height; y++) for (int x = 0; x < area.Width; x++)
            {
                int value = expected(area.X + x, area.Y + y), at = (y * area.Width + x) * 4;
                Require(Math.Abs(pixels[at] - value) <= 1 && Math.Abs(pixels[at + 1] - value) <= 1
                    && Math.Abs(pixels[at + 2] - value) <= 1 && pixels[at + 3] == 255,
                    $"Actual patch RGB/alpha must survive underlay sampling at {x},{y}: expected {value}, actual {pixels[at]}/{pixels[at + 1]}/{pixels[at + 2]}/{pixels[at + 3]}.");
            }
            var all = (byte[])patched.Invoke(null, new object?[] { visuals, white, capture, area, null })!;
            Require(all.All(value => value == 255), "A later opaque cover is sampled only when it precedes stopAt.");
        }
    }

    private static void CheckBaseBareOutline()
    {
        const double size = 32;
        var slot = new Size(300, 100);
        var reference = new CaptionStyleProfile(CaptionRole.Auto, "Kanit", FontWeights.Normal,
            Colors.White, CaptionEffect.Outline, Colors.Black);
        var text = new OutlinedTextBlock { Text = "test", FontFamily = ThaiFonts.Family("Kanit"),
            FontWeight = FontWeights.Normal, FontSize = size, Width = 280, Height = 80,
            Padding = new Thickness(20), TextWrapping = TextWrapping.NoWrap };
        var border = new Border { Width = slot.Width, Height = slot.Height, Child = text };
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        typeof(SubtitleOverlay).GetMethod("BaseBare", flags)!.Invoke(null, new object[] { border, text, reference });
        border.Measure(slot); border.Arrange(new Rect(new Point(), slot)); border.UpdateLayout();
        Require(text.Paint is null && Math.Abs(text.StrokeWidth / size - .25) < .000001,
            "BaseBare supplies a native outline with full width .25em before late styling.");
        var requested = reference with { Foreground = Colors.Blue, EffectColor = Colors.Yellow };
        object[] args = { border, text, requested, reference, slot, false };
        var applied = (CaptionStyleProfile)typeof(SubtitleOverlay).GetMethod("ApplyPlacedStyle", flags)!.Invoke(null, args)!;
        double radius = text.Paint?.Inner?.Width ?? text.StrokeWidth / size / 2;
        var ink = text.Paint?.Start ?? ((SolidColorBrush)text.Foreground).Color;
        var edge = text.Paint?.Inner?.Color ?? (text.Stroke as SolidColorBrush)?.Color;
        Require((bool)args[5] && Math.Abs(radius - .125) < .000001 && ink == Colors.Blue && edge == Colors.Yellow,
            $"Unmeasured late paint retains the reference .125em outline radius while applying colour: radius={radius}, ink={ink}, edge={edge}, reason={applied.Match?.AbstainReason}.");
        Console.WriteLine("PASS: unmeasured late colour keeps the readable BaseBare outline width.");
    }

    private static void CheckOverflowFillFallback()
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var apply = typeof(SubtitleOverlay).GetMethod("ApplyPlacedStyle", flags)!;
        var paintBounds = typeof(SubtitleOverlay).GetMethod("PlacedPaintBounds", flags)!;
        var slot = new Size(30, 40);
        var original = new CaptionPaint(Colors.Black, null, null, 0,
            new Stroke(Colors.White, .125), null, null, null, null);
        var reference = new CaptionStyleProfile(CaptionRole.Auto, "Kanit", FontWeights.Normal,
            Colors.Black, CaptionEffect.Outline, Colors.White, new CaptionStyleOptions(CaptionRole.Auto),
            AutoStyling: true) { Paint = original };
        foreach (var control in new[] { (Fill: Colors.Red, Qualified: true, Explicit: false),
            (Fill: Colors.White, Qualified: true, Explicit: false),
            (Fill: Colors.Red, Qualified: false, Explicit: false),
            (Fill: Colors.Red, Qualified: true, Explicit: true) })
        {
            var text = new OutlinedTextBlock { Text = "glyph", FontFamily = ThaiFonts.Family("Kanit"),
                FontWeight = FontWeights.Normal, FontSize = 32, Width = 120, Height = 40,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Foreground = Brushes.Black, TextWrapping = TextWrapping.NoWrap }.WithPaint(reference);
            var border = new Border { Width = slot.Width, Height = slot.Height, Child = text };
            border.Measure(slot); border.Arrange(new Rect(new Point(), slot)); border.UpdateLayout();
            Rect Bounds() => text.TransformToAncestor(border).TransformBounds((Rect)paintBounds.Invoke(null, new object[] { text })!);
            var before = Bounds();
            var arrangedSize = new Size(text.ActualWidth, text.ActualHeight);
            var accepted = new Rect(new Point(), slot); accepted.Inflate(1, 1);
            Require(!accepted.Contains(before), "The reference paint must already overflow this fixed slot.");
            var requested = reference with { Foreground = control.Fill, SourceForegroundQualified = control.Qualified,
                Choices = new CaptionStyleOptions(CaptionRole.Auto, Foreground: control.Explicit ? control.Fill.ToString() : null),
                Paint = original with { Start = control.Fill,
                    Inner = new Stroke(Colors.White, .5), Glow = new Halo(Colors.White, 1, 1, 0, 0) },
                Match = new FaceMatch("Kanit", 400, null, .1, null, null, null, "synthetic",
                    LetteringRole.Body, null, "Kanit", .1, null) };
            object[] args = { border, text, requested, reference, slot, false };
            var applied = (CaptionStyleProfile)apply.Invoke(null, args)!;
            var expected = control.Fill == Colors.Red && control.Qualified && !control.Explicit ? Colors.Red : Colors.Black;
            Require(!(bool)args[5] && applied.Match?.AbstainReason == "reference-paint-outside-slot"
                && applied.Paint == original with { Start = expected } && text.Paint == applied.Paint
                && applied.Foreground == expected,
                "Overflow fallback keeps only qualified contrasting flat ink; white-on-white, unqualified and explicit controls retain the reference.");
            Require(Bounds() == before && text.FontSize == 32 && text.Width == arrangedSize.Width && text.Height == arrangedSize.Height
                && border.Width == slot.Width && border.Height == slot.Height && text.FontWeight == reference.Weight,
                $"Retaining a source colour must preserve the exact reference painted extent, font and fixed slot: before={before}, after={Bounds()}, text={text.Width}x{text.Height}, font={text.FontSize}/{text.FontWeight}, border={border.Width}x{border.Height}.");
        }
        Console.WriteLine("PASS: existing paint overflow retains qualified contrasting source fill without expanding reference paint or claiming containment.");
    }

    private static void CheckUnownedPatchReadability()
    {
        const int width = 480, height = 240;
        BitmapSource Frame(byte shade)
        {
            var pixels = new byte[width * height * 4];
            for (int at = 0; at < pixels.Length; at += 4)
            { pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; pixels[at + 3] = 255; }
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            frame.Freeze();
            return frame;
        }
        var regions = new[] { new TextRegion("source", new Rectangle(180, 80, 120, 80),
            TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence: PassageMembershipConfidence.Confirmed) };
        // Keep this colour-policy fixture inside its slot; overflow rollback has a separate check.
        var targets = new[] { "test" };
        var selected = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
            with { AutoStyling = true };
        var uncertain = new SourceStyleEvidence(Foreground: Colors.Gray, PatchEvidence: true);
        (Color Ink, Color? Edge, string Geometry) Render(SourceStyleEvidence? source, byte shade = 0, bool explicitInk = false)
        {
            var profile = explicitInk ? selected with { Choices = new CaptionStyleOptions(CaptionRole.Auto, Foreground: "#FF0080FF"),
                Foreground = Color.FromRgb(0, 128, 255) } : selected;
            var frame = Frame(shade);
            var evidence = new[] { source };
            var prepared = new PreparedCaptionStyles(evidence, new[] { CaptionStyles.FromSource(profile, source) },
                new[] { "body" }, new[] { CaptionHierarchy.Body }, targets)
                { LayoutProfiles = new[] { profile with { AutoStyling = false } } };
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            try
            {
                overlay.RenderPrepared(new Rectangle(0, 0, width, height), regions, targets, SubtitleStyle.Overwrite,
                    evidence, 6, frame, japaneseToThai: true, captionStyle: profile, preparedCaptions: prepared,
                    schedulePreparation: false);
                overlay.UpdateLayout();
                var border = ((Canvas)overlay.Content).Children.OfType<Border>()
                    .Single(item => item.Child is OutlinedTextBlock && item.Uid != "association-badge");
                var text = (OutlinedTextBlock)border.Child;
                var painted = text.TransformToAncestor(border).TransformBounds(text.PaintedBounds);
                Require(!painted.IsEmpty && new Rect(0, 0, border.Width, border.Height).Contains(painted),
                    $"The colour-policy fixture must fit before testing paint selection: {painted} inside {border.Width}x{border.Height}.");
                var ink = text.Paint?.Start ?? ((SolidColorBrush)text.Foreground).Color;
                var edge = text.Paint?.Inner?.Color ?? (text.Stroke as SolidColorBrush)?.Color;
                return (ink, edge, $"{Canvas.GetLeft(border)},{Canvas.GetTop(border)},{border.Width},{border.Height};" +
                    $"{text.FontSize};{text.Text};{text.RenderTransform.Value}");
            }
            finally { overlay.Close(); }
        }
        var reference = Render(null);
        Require(reference.Ink == Colors.White && reference.Edge == Colors.Black,
            $"The dark-ground fixture must establish readable white/black paint before styling ({reference}).");
        foreach (byte shade in new byte[] { 0, 90 })
        {
            var placed = Render(null, shade);
            var unowned = Render(uncertain, shade);
            Require(placed.Ink == (shade == 0 ? Colors.White : Colors.Black),
                $"The fixture must exercise both existing placement colours (shade={shade}, placed={placed}).");
            Require(unowned.Ink == Colors.White && unowned.Edge == Colors.Black && unowned.Geometry == placed.Geometry,
                $"An unowned roleless patch must use neutral contrasting paint against the actual underlay without moving: " +
                $"shade={shade}; actual={unowned}; placed={placed}.");
        }
        // Keep the qualified Title paint inside the body-sized test slot; oversize rejection is tested separately.
        var title = uncertain with { Role = LetteringRole.Title, Outline = Colors.Black, OutlineRatio = .02 };
        Require(CaptionStyles.FromSource(selected, title).Paint?.Inner is { Width: .02, Color: var titleEdge }
            && titleEdge == Colors.Black, "The positive Title must have a measured thin outline.");
        foreach (var qualified in new[] { uncertain with { GlyphOwnership = true }, title })
        {
            var result = Render(qualified);
            Require(result.Ink == Colors.Gray && result.Geometry == reference.Geometry,
                $"Independently owned or role-qualified source colour must still apply inside the fixed placement: " +
                $"source={qualified}; actual={result}; reference={reference}.");
        }
        // On a middle grey both sides can be read, and the source decides; on white paper a white label cannot stay white.
        SourceStyleEvidence light = uncertain with { Foreground = Colors.White }, dark = uncertain with { Foreground = Colors.Black };
        var kept = (Light: Render(light, 150).Ink, Dark: Render(dark, 140).Ink, Turned: Render(light, 240).Ink);
        Require(kept == (Colors.White, Colors.Black, Colors.Black), $"Neutral ink stays on the source's side where that can be read: {kept}.");
        Require(Render(uncertain, explicitInk: true).Ink == Color.FromRgb(0, 128, 255),
            "Uncertain patch evidence must never override explicit foreground choices.");
        Console.WriteLine("PASS: unowned roleless patch paint follows actual-underlay contrast without moving; qualified and explicit colours still apply.");
    }

    private static void CheckPlacedStyleCache()
    {
        var reference = new CaptionStyleProfile(CaptionRole.Auto, "Kanit", FontWeights.Normal,
            Colors.Black, CaptionEffect.None, Colors.White);
        var accepted = reference with { Foreground = Colors.Blue };
        var unfit = reference with { Paint = new CaptionPaint(Colors.Red, null, null, 0,
            new Stroke(Colors.White, 10), null, null, null, null) };
        var method = typeof(SubtitleOverlay).GetMethod("ApplyPlacedStyle",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var slot = new Size(300, 100);

        (Border Border, OutlinedTextBlock Text) NewCaption()
        {
            var text = new OutlinedTextBlock { Text = "body", FontFamily = ThaiFonts.Family("Kanit"),
                FontWeight = FontWeights.Normal, FontSize = 32, Foreground = Brushes.Black,
                TextWrapping = TextWrapping.NoWrap, Width = 280, Height = 80 };
            var border = new Border { Width = slot.Width, Height = slot.Height, Child = text };
            border.Measure(slot); border.Arrange(new Rect(new Point(), slot)); border.UpdateLayout();
            return (border, text);
        }
        CaptionStyleProfile Apply((Border Border, OutlinedTextBlock Text) caption, CaptionStyleProfile requested)
        {
            object[] args = { caption.Border, caption.Text, requested, reference, slot, false };
            var applied = (CaptionStyleProfile)method.Invoke(null, args)!;
            Require((bool)args[5], "The reference paint must fit after the rejected style is rolled back.");
            return applied;
        }

        var cached = NewCaption();
        Require(Apply(cached, accepted).Paint?.Start == Colors.Blue,
            "The first cached render must apply the distinct requested paint.");
        var reused = Apply(cached, unfit);
        var fresh = Apply(NewCaption(), unfit);
        Require(reused.Paint == fresh.Paint && reused.Paint?.Start == Colors.Black,
            "Repainting a cached caption must roll back to its layout reference, not its last applied paint.");
        Console.WriteLine("PASS: cached caption repaint retains its original layout reference.");
    }
    private static void CheckParentedStyleGeometry()
    {
        // Recorded local side-text geometry: repainting an attached caption must retain its canvas slot.
        var placed = new Rect(1327, 862, 206, 217);
        var slot = placed.Size;
        const string value = "ขนาดของพื้นที่นั้น\nไม่สูงเท่ากับ\nพีระมิด แต่ขนาด\nของพื้นที่ก็ยังเป็น\nใหญ่ที่สุดในโลก";
        var reference = new CaptionStyleProfile(CaptionRole.Auto, "Leelawadee UI", FontWeights.Normal,
            Colors.Black, CaptionEffect.Outline, Colors.White) {
            AutoStyling = true,
            Paint = new CaptionPaint(Colors.Black, null, null, 0,
                new Stroke(Colors.White, .035), null, null, null, null) };
        var text = new OutlinedTextBlock {
            Text = value, FontFamily = ThaiFonts.Family(reference.Typeface), FontWeight = reference.Weight,
            FontSize = 19, Foreground = Brushes.Black, Width = slot.Width, Height = slot.Height,
            TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Center,
            LineHeight = 27, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Language = System.Windows.Markup.XmlLanguage.GetLanguage("th-TH")
        }.WithPaint(reference);
        var border = new Border { Width = slot.Width, Height = slot.Height, Child = text };
        var canvas = new Canvas { Width = 1600, Height = 1200 };
        Canvas.SetLeft(border, placed.X); Canvas.SetTop(border, placed.Y); canvas.Children.Add(border);
        canvas.Measure(new Size(canvas.Width, canvas.Height));
        canvas.Arrange(new Rect(0, 0, canvas.Width, canvas.Height)); canvas.UpdateLayout();
        var apply = typeof(SubtitleOverlay).GetMethod("ApplyPlacedStyle",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        foreach (byte shade in new byte[] { 24, 32 })
        {
            var color = Color.FromRgb(shade, shade, shade);
            var requested = reference with { Foreground = color, SourceForegroundQualified = true,
                Paint = reference.Paint! with { Start = color } };
            object?[] args = { border, text, requested, reference, slot, false };
            apply.Invoke(null, args);
            Require((bool)args[5]!, "The recorded five-line local caption must remain contained after source paint.");
            Require(new Rect((Point)VisualTreeHelper.GetOffset(border), border.RenderSize) == placed,
                "Final paint must keep an already-parented caption at its recorded local canvas bounds.");
            Require(Canvas.GetLeft(border) == placed.X && Canvas.GetTop(border) == placed.Y
                && border.Width == placed.Width && border.Height == placed.Height
                && text.FontSize == 19 && text.Text == value,
                "Source paint must preserve the local slot, accepted Thai lines and 19 px size.");
        }
        Console.WriteLine("PASS: repeated source paint preserves the recorded local bounds of an already-parented Thai caption.");
    }

    private static void CheckClippedDisplayWeight()
    {
        var reference = new CaptionStyleProfile(CaptionRole.Auto, "Kanit", FontWeights.Bold,
            Colors.Black, CaptionEffect.None, Colors.White) { AutoStyling = true };
        const string value = "\u0e01\u0e02\u0e04\u0e07\u0e08\u0e09\u0e0a\u0e0b \u0e14\u0e15\u0e16\u0e17\u0e18\u0e19 1234567890";
        var footprint = new Rect(0, 0, 800, 48);
        var evidence = new SourceStyleEvidence(LetterHeight: 36, Footprint: footprint, Role: LetteringRole.Heading);
        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var create = typeof(SubtitleOverlay).GetMethod("DisplayCaption", flags)!;
        var apply = typeof(SubtitleOverlay).GetMethod("ApplyPlacedStyle", flags)!;
        foreach (double dpi in new[] { 1d, 1.5, 2d })
        foreach (var weight in new[] { FontWeights.Bold, FontWeights.Black })
        {
            var fit = DisplayFootprint.Fit(evidence, reference, value, footprint, 20, dpi,
                new[] { value }, default)!;
            Require(fit.Fits, "The generic heading must fit before its heavier paint is applied.");
            var slot = new Size(footprint.Width / dpi, footprint.Height / dpi);
            var border = (Border)create.Invoke(null, new object[] { 0, reference, fit,
                new Rectangle(0, 0, (int)footprint.Width, (int)footprint.Height), 1 / dpi, 1 / dpi, true })!;
            border.Width = slot.Width; border.Height = slot.Height;
            var text = (OutlinedTextBlock)border.Child;
            border.Measure(slot); border.Arrange(new Rect(new Point(), slot)); border.UpdateLayout();
            object?[] arguments = { border, text, reference with { Weight = weight }, reference, slot, false };
            apply.Invoke(null, arguments);
            Require((bool)arguments[5]! && text.FontWeight == weight,
                "The heavier heading fits its placed footprint and must retain the requested weight.");
            var ink = text.BuildTextGeometry();
            var clip = VisualTreeHelper.GetClip(text);
            Require(clip is not null && clip.FillContainsWithDetail(ink, .01, ToleranceType.Absolute) == IntersectionDetail.FullyContains,
                $"A contained {weight} heading must not lose either end to its pre-style text clip (dpi={dpi}, ink={ink.Bounds}, clip={clip?.Bounds}).");
            int width = (int)Math.Ceiling(slot.Width) + 40, height = (int)Math.Ceiling(slot.Height) + 40;
            var canvas = new Canvas { Width = width, Height = height };
            Canvas.SetLeft(border, 20); Canvas.SetTop(border, 20); canvas.Children.Add(border);
            canvas.Measure(new Size(width, height)); canvas.Arrange(new Rect(0, 0, width, height)); canvas.UpdateLayout();
            var clipped = RasterLayer(canvas, width, height);
            text.ClipToBounds = false;
            canvas.UpdateLayout();
            Require(clipped.Where((_, index) => index % 4 == 3).Any(alpha => alpha > 0)
                && clipped.SequenceEqual(RasterLayer(canvas, width, height)),
                "A fitted heavy heading must render the same complete pixels with its boundary clip enabled or disabled.");
        }
        Console.WriteLine("PASS: fitted Bold/Black headings retain complete glyphs inside their effective clip across DPI scales.");
    }

    private static void CheckPlacedStyleGeometry()
    {
        const string value = "\u0e01\u0e48\u0e33\u0e01\u0e34\u0e49\u0e07\u0e23\u0e31\u0e01\n\u0e2a\u0e32\u0e23\u0e1a\u0e31\u0e0d";
        const double fontSize = 32;
        var slot = new Size(600, 240);
        var plain = new CaptionPaint(Colors.Black, null, null, 90, null, null, null, null, null);
        var reference = new CaptionStyleProfile(CaptionRole.Auto, "Kanit", FontWeights.Normal,
            Colors.Black, CaptionEffect.None, Colors.White) { Paint = plain };
        var requested = reference with { Typeface = "Mitr", Weight = FontWeights.SemiBold,
            Paint = new CaptionPaint(Colors.Red, null, Colors.Yellow, 90,
                new Stroke(Colors.White, .03), new Stroke(Colors.Blue, .03), null,
                new Halo(Colors.Black, .04, .6, .08, .06), Terminal.Rounded),
            Match = new FaceMatch("Mitr", 600, null, .1, null, null, null, "synthetic",
                LetteringRole.Title, null, "Mitr", .1, null) };
        foreach (var profile in new[] { reference, requested })
            Require(new Typeface(ThaiFonts.Family(profile.Typeface), FontStyles.Normal, profile.Weight, FontStretches.Normal)
                .TryGetGlyphTypeface(out var glyph) && ThaiFonts.IsBundleGlyph(profile.Typeface, glyph) && glyph.Weight == profile.Weight,
                "The fixed-placement fixture requires the exact bundled faces and weights, without font substitution.");
        var apply = typeof(SubtitleOverlay).GetMethod("ApplyPlacedStyle",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing final fixed-placement style boundary.");

        foreach (bool oversized in new[] { false, true })
        {
            var transform = new ScaleTransform(.85, 1);
            var origin = new Point(.5, .5);
            var text = new OutlinedTextBlock {
                Text = value, FontFamily = ThaiFonts.Family(reference.Typeface), FontWeight = reference.Weight,
                FontSize = fontSize, Foreground = Brushes.Black, Width = slot.Width, Height = slot.Height,
                TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Center,
                LineHeight = 48, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Language = System.Windows.Markup.XmlLanguage.GetLanguage("th-TH"),
                RenderTransform = transform, RenderTransformOrigin = origin,
                Tag = new DisplayFit(value, fontSize, .85, 0, 0, "synthetic", new Rect(new Point(), slot),
                    new Rect(new Point(), slot), fontSize, slot.Width, slot.Height, 0, 0, 0, 0, 24, true)
            }.WithPaint(reference);
            text.Padding = new Thickness(40, 32, 40, 32);
            var padding = text.Padding;
            var border = new Border { Width = slot.Width, Height = slot.Height, Child = text };
            border.Measure(slot); border.Arrange(new Rect(new Point(), slot)); border.UpdateLayout();
            var before = text.TransformToAncestor(border).TransformBounds(text.BuildTextGeometry().Bounds);
            var wanted = oversized ? requested with { Paint = requested.Paint! with {
                Inner = new Stroke(Colors.White, 10) } } : requested;
            object?[] arguments = { border, text, wanted, reference, slot, false };
            var applied = (CaptionStyleProfile)apply.Invoke(null, arguments)!;
            Require((bool)arguments[5]!, "The fixture must finish with a contained readable caption.");
            Require(text.FontSize == fontSize && ReferenceEquals(text.RenderTransform, transform)
                && transform.Value == new ScaleTransform(.85, 1).Value && text.RenderTransformOrigin == origin
                && text.Padding == padding && border.Width == slot.Width && border.Height == slot.Height
                && text.Text == value && text.TextWrapping == TextWrapping.NoWrap && text.LineHeight == 48,
                "Final styling must preserve the accepted size, transform, padding, slot and explicit Thai lines.");
            var ink = text.TransformToAncestor(border).TransformBounds(text.BuildTextGeometry().Bounds);
            Require(Math.Abs((before.Left + before.Right) - (ink.Left + ink.Right)) < .002
                && Math.Abs((before.Top + before.Bottom) - (ink.Top + ink.Bottom)) < .002,
                "Changing face and weight must retain the placed reference ink center through GlyphOffset.");
            if (oversized)
                Require(applied.Typeface == reference.Typeface && applied.Weight == reference.Weight
                    && text.FontWeight == reference.Weight && applied.Paint == plain && text.Paint == plain
                    && applied.Match?.AbstainReason == "paint-outside-slot",
                    "An impossible explicit outline must fall back to the reference face and paint and report it.");
            else
                Require(applied.Typeface == requested.Typeface && text.FontWeight == requested.Weight
                    && text.FontFamily.Source == ThaiFonts.Family(requested.Typeface).Source
                    && applied.Paint == requested.Paint && text.Paint == requested.Paint && text.GlyphOffset.Length > .01
                    && applied.Match?.AbstainReason is null,
                    "A fitting alternate bundled face, weight and paint must survive, with a real glyph-only offset.");

            const int margin = 60, width = 720, height = 360;
            var canvas = new Canvas { Width = width, Height = height };
            Canvas.SetLeft(border, margin); Canvas.SetTop(border, margin); canvas.Children.Add(border);
            canvas.Measure(new Size(width, height)); canvas.Arrange(new Rect(0, 0, width, height)); canvas.UpdateLayout();
            var pixels = RasterLayer(canvas, width, height);
            Require(VisualTreeHelper.GetClip(text) is null && VisualTreeHelper.GetClip(border) is null,
                "Paint containment must be demonstrated without an implicit or explicit clip hiding overflow.");
            var accepted = new Rect(new Point(), slot); accepted.Inflate(1, 1);
            Require(accepted.Contains(ink) && !text.PaintedBounds.IsEmpty
                && accepted.Contains(text.TransformToAncestor(border).TransformBounds(text.PaintedBounds)),
                "The final transformed glyph and rendered paint extents must stay inside the accepted slot.");
            int visible = 0, outside = 0;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    if (pixels[(y * width + x) * 4 + 3] > 0)
                    {
                        visible++;
                        if (x < margin - 1 || x >= margin + slot.Width + 1
                            || y < margin - 1 || y >= margin + slot.Height + 1) outside++;
                    }
            Require(visible > 100 && outside == 0,
                $"The unclipped Thai raster must be visible and contained (oversized={oversized}, pixels={visible}, outside={outside}).");
        }
        Console.WriteLine("PASS: multiline Thai keeps its slot, size, transform and ink center across bundled face/paint changes; oversized paint falls back with no raster overflow.");
    }
}
