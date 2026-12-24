using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    private const string StackRegressionText = "เอาล่ะ วันนี้ก็คงต้องทำมันให้สำเร็จแล้วล่ะ…!";

    private static void VerifySizeContinuity()
    {
        foreach (int length in new[] { 0, 1, 7, 8, 9, 17, 65 })
        {
            var common = Enumerable.Range(0, length).Select(x => x % 3 != 0).ToArray();
            var row = Enumerable.Range(0, length).Select(x => x % 2 == 0).ToArray();
            var expected = common.Zip(row, (left, right) => left && right).ToArray();
            SubtitleOverlay.IntersectContourRows(common, row);
            Require(common.SequenceEqual(expected), "Contour intersection must preserve partial words and false pixels.");
        }
        const int width = 1200, height = 700;
        (TextRegion[] Regions, BitmapSource Frame) View(int[] heights, int shift = 0, double dpi = 144)
        {
            var regions = heights.Select((_, i) => new TextRegion(i < 2 ? "同じ" + i : "別" + i,
                new Drawing.Rectangle(100 + i * 180, 240 + shift, 80, 120), i < 2 ? "passage" : null,
                i < 2 ? i : 0, i < 2 ? 2 : 1, SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
            var pixels = new byte[width * height * 4];
            Paint(pixels, width, height, new Drawing.Rectangle(0, 0, width, height), (_, _) => ((byte)100, (byte)120, (byte)140));
            foreach (var (region, i) in regions.Select((region, i) => (region, i)))
            {
                Paint(pixels, width, height, Drawing.Rectangle.Inflate(region.Bounds, 35, 60), (_, _) => ((byte)255, (byte)255, (byte)255));
                for (int glyph = 0; glyph < 3; glyph++)
                    Paint(pixels, width, height, new Drawing.Rectangle(region.Bounds.X + 8 + glyph * 19, region.Bounds.Y + 30,
                        8, heights[i]), (_, _) => ((byte)18, (byte)18, (byte)18));
            }
            var frame = BitmapSource.Create(width, height, dpi, dpi, PixelFormats.Bgra32, null, pixels, width * 4);
            frame.Freeze();
            return (regions, frame);
        }
        var first = View(new[] { 19, 21, 25, 27, 28, 29 });
        var overlap = View(new[] { 19, 21, 20, 26 }, -60);
        var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto));
        var overlay = new SubtitleOverlay();
        double[] Render((TextRegion[] Regions, BitmapSource Frame) view)
        {
            RenderComplete(overlay, new Drawing.Rectangle(0, 0, width, height), view.Regions,
                view.Regions.Select(_ => "ข้อความ").ToArray(), SubtitleStyle.Overwrite, frame: view.Frame,
                japaneseToThai: true, captionStyle: profile);
            overlay.ConfirmRender();
            return ((Canvas)overlay.Content).Children.OfType<Border>().Where(border => border.Child is TextBlock)
                .OrderBy(border => (int)border.Tag).Select(border => ((TextBlock)border.Child).FontSize).ToArray();
        }
        try
        {
            var original = Render(first);
            overlay.RetainSizeCalibration(first.Frame, overlap.Frame, first.Regions.Take(2).ToArray(), overlap.Regions.Take(2).ToArray());
            var retained = Render(overlap);
            Require(original.Length == 6 && retained.Length == 4 && retained.Take(2).SequenceEqual(original.Take(2)),
                "Verified overlapping passages must retain their accepted shared size when unrelated calibration samples change.");
            var replacement = View(new[] { 19, 21, 20, 26 }, -60);
            // Equal text/coordinates alone do not establish continuity: different page pixels must reset calibration.
            var changed = Pixels(replacement.Frame); changed[0] = 220;
            replacement.Frame = BitmapSource.Create(width, height, 144, 144, PixelFormats.Bgra32, null, changed, width * 4);
            replacement.Frame.Freeze();
            var reset = Render(replacement);
            Require(reset[0] < retained[0] && reset[0] == reset[1], "A replacement page must not inherit an earlier page's cluster size.");
            Render(first);
            var dpiChange = View(new[] { 19, 21, 20, 26 }, -60, 192);
            overlay.RetainSizeCalibration(first.Frame, dpiChange.Frame, first.Regions.Take(2).ToArray(), dpiChange.Regions.Take(2).ToArray());
            Require(Render(dpiChange)[0] == reset[0], "A DPI change must discard retained calibration even with matching source associations.");
            Console.WriteLine($"PASS size continuity: {original[0]} -> {retained[0]}; replacement/DPI -> {reset[0]}.");
        }
        finally { overlay.Close(); }
        VerifyDrawOrder(profile);
        VerifyRescan(profile);

        var preferred = SubtitleLayout.PlanGroup(new[] { 0, 1 }, 16,
            (_, size) => size == 15 ? "clean" : "penalised", preferred: fit => fit == "clean");
        Require(preferred is not null && preferred.All(fit => fit == "clean"), "A shared group must try bounded reduction before a penalised fit.");
        var far = SubtitleLayout.PlanGroup(new[] { 0, 1 }, 16,
            (_, size) => size == 13 ? "clean" : "penalised", preferred: fit => fit == "clean", worth: (_, _) => false);
        Require(far is not null && far.All(fit => fit == "penalised"), "A clean break the caller finds too dear is not bought with three sizes of the text.");
        var near = SubtitleLayout.PlanGroup(new[] { 0, 1 }, 16,
            (_, size) => size == 14 ? "clean" : "penalised", preferred: fit => fit == "clean", worth: (_, _) => false);
        Require(near is not null && near.All(fit => fit == "clean"), "A clean break two sizes down is taken.");
        var narrow = SubtitleLayout.PlanGroup(new[] { 0, 1 }, 16, (_, _) => "penalised", preferred: _ => false);
        Require(narrow is not null && narrow.Length == 2, "Truly narrow geometry must retain a finite-penalty shared fallback.");
        var text = new TextBlock { Text = StackRegressionText, FontFamily = new FontFamily("Leelawadee UI"), FontSize = 16,
            Language = System.Windows.Markup.XmlLanguage.GetLanguage("th-TH") };
        Require(SubtitleOverlay.WrapWords(text, SubtitleOverlay.ThaiWords(StackRegressionText), 49,
            new System.Collections.Generic.Dictionary<string, double>(), default)
            && SubtitleOverlay.LineBreakPenalty(StackRegressionText, text.Text) >= 1,
            "A genuinely narrow 49-DIP column must still wrap at finite penalised boundaries.");
        Console.WriteLine("PASS narrow negative: penalised wrapping remains available after bounded shared fitting.");
        var narrowFixture = new ReplayCase("narrow-paper-stack-control", "layout-regression", 500, 600, 144, 1,
            "ja", "th", "private", new[] { new RegionFixture("narrow", new Box(211, 205, 77, 183), "狭い", StackRegressionText) },
            new[] { new ContainerFixture("narrow", new Box(202, 70, 96, 460), true) },
            Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>(), AutoStyle: true);
        var narrowPixels = new byte[500 * 600 * 4];
        Paint(narrowPixels, 500, 600, new Drawing.Rectangle(0, 0, 500, 600), (x, y) => {
            double radius = Math.Pow((x - 250d) / 48, 2) + Math.Pow((y - 300d) / 230, 2);
            return radius < .94 ? ((byte)255, (byte)255, (byte)255) : ((byte)40, (byte)40, (byte)40);
        });
        for (int glyph = 0; glyph < 3; glyph++)
            Paint(narrowPixels, 500, 600, new Drawing.Rectangle(220 + glyph * 19, 260, 8, 24), (_, _) => ((byte)18, (byte)18, (byte)18));
        var narrowFrame = BitmapSource.Create(500, 600, 144, 144, PixelFormats.Bgra32, null, narrowPixels, 2000);
        narrowFrame.Freeze();
        var narrowResult = Replay(narrowFixture, narrowFrame);
        Verify(narrowFixture, narrowResult);
        var narrowCaption = narrowResult.Items.Single(item => item.Kind == "caption");
        Require(narrowCaption.FallbackReason is null && narrowCaption.Lines.Length >= 5
            && SubtitleOverlay.LineBreakPenalty(StackRegressionText, narrowCaption.Text!) >= .5,
            "A truly narrow paper interior must keep a local penalised wrap when safe wider placement cannot fit.");
        Console.WriteLine($"PASS narrow renderer: fs{narrowCaption.FontSize}, {narrowCaption.Lines.Length} local lines, finite penalty retained.");
        VerifyOpenPaperArtwork();
    }

    // A page is drawn again as it fills in. Whatever the order, the last draw must be the one a whole page gets at once.
    private static void VerifyDrawOrder(CaptionStyleProfile profile)
    {
        const int width = 1200, height = 700;
        var heights = new[] { 19, 21, 25, 27, 28, 29 };
        var pair = new Box(100, 40, 190, 300);
        var fixture = new ReplayCase("draw-order", "layout-regression", width, height, 144, 1, "ja", "th", "private",
            heights.Select((_, i) => i < 2
                ? new RegionFixture("line-" + i, new Box(100 + i * 110, 40, 80, 300), "同じ" + i, "ข้อความ", "passage", i, 2, SourceEvidenceBounds: pair)
                : new RegionFixture("line-" + i, new Box(100 + i * 180, 240, 80, 120), "別" + i, "ข้อความ")).ToArray(),
            Array.Empty<ContainerFixture>(), Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>());
        var pixels = new byte[width * height * 4];
        Paint(pixels, width, height, new Drawing.Rectangle(0, 0, width, height), (_, _) => ((byte)100, (byte)120, (byte)140));
        // The connected pair stands high in its balloon: one centring step cannot take its captions to the middle.
        Paint(pixels, width, height, new Drawing.Rectangle(75, 25, 240, 610), (_, _) => ((byte)255, (byte)255, (byte)255));
        for (int i = 0; i < heights.Length; i++)
        {
            var box = fixture.Regions[i].Bounds.Drawing;
            if (i > 1) Paint(pixels, width, height, Drawing.Rectangle.Inflate(box, 35, 60), (_, _) => ((byte)255, (byte)255, (byte)255));
            for (int glyph = 0; glyph < 3; glyph++)
                Paint(pixels, width, height, new Drawing.Rectangle(box.X + 8 + glyph * 19, box.Y + 30, 8, heights[i]),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
        }
        var frame = BitmapSource.Create(width, height, 144, 144, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var capture = new Drawing.Rectangle(Forms.Screen.PrimaryScreen!.Bounds.Location, new Drawing.Size(width, height));
        (SceneItem[] Captions, byte[] Page) Last(params int[][] draws)
        {
            var overlay = new SubtitleOverlay();
            try
            {
                foreach (var done in draws)
                {
                    RenderComplete(overlay, capture, fixture.Regions.Select((region, i) => new TextRegion(done.Contains(i) ? region.RecognizedText : "",
                            region.Bounds.Drawing, region.PassageId, region.PassageOrder, region.PassageCount, region.TextCompleteness,
                            MembershipEvidence: region.MembershipEvidence, MembershipConfidence: region.MembershipConfidence,
                            SourceEvidenceBounds: region.SourceEvidenceBounds?.Drawing)).ToArray(),
                        fixture.Regions.Select((region, i) => done.Contains(i) ? region.Translation : "").ToArray(), SubtitleStyle.Overwrite,
                        frame: frame, japaneseToThai: true, allowMissingTranslations: true, captionStyle: profile);
                    overlay.ConfirmRender();
                }
                overlay.UpdateLayout();
                var transform = HwndSource.FromHwnd(new WindowInteropHelper(overlay).Handle)!.CompositionTarget!.TransformFromDevice;
                var visuals = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                var items = visuals.Select(border => SceneItem.From(border, fixture, capture, Forms.SystemInformation.VirtualScreen, transform)).ToArray();
                return (items.Where(item => item.Kind == "caption").OrderBy(item => item.RegionId).ToArray(),
                    Pixels(RenderCapturedView(frame, visuals, items, width, height)));
            }
            finally { overlay.Close(); }
        }
        int[] all = { 0, 1, 2, 3, 4, 5 };
        int[][] passages = { new[] { 0, 1 }, new[] { 2 }, new[] { 3 }, new[] { 4 }, new[] { 5 } };
        int[][] Growing(params int[] order) => order.Select((_, at) => order.Take(at + 1).SelectMany(passage => passages[passage]).ToArray()).ToArray();
        var whole = Last(all);
        Require(whole.Captions.Length == 6 && whole.Captions[0].Bounds.Y > pair.Y + pair.Height / 2,
            "The draw-order page must place every caption and move its connected pair.");
        foreach (var (name, draws) in new[] { ("finished page twice", new[] { all, all }), ("passage by passage", Growing(0, 1, 2, 3, 4)),
            ("first shuffle", Growing(3, 0, 4, 2, 1)), ("second shuffle", Growing(4, 1, 0, 3, 2)) })
        {
            var last = Last(draws);
            string Places(SceneItem[] captions) => string.Join("; ", captions.Select(item => $"{item.RegionId} {item.FontSize} at {item.Bounds.X},{item.Bounds.Y}"));
            Require(JsonSerializer.Serialize(last.Captions) == JsonSerializer.Serialize(whole.Captions),
                $"Draw order ({name}) changed the finished page: {Places(last.Captions)} instead of {Places(whole.Captions)}.");
            Require(last.Page.AsSpan().SequenceEqual(whole.Page), $"Draw order ({name}) changed the finished page's pixels.");
        }
        Console.WriteLine($"PASS draw order: {string.Join(", ", whole.Captions.Select(item => item.FontSize))} however the page fills in.");
    }

    // A rescan of the same page carries the sizes over. They are where a caption aims, not where it ended, or it aims lower each time.
    private static void VerifyRescan(CaptionStyleProfile profile)
    {
        VerifyRescan(profile, "วันนี้ฝนตกหนักมากเลยมาช้าไปหน่อย", 530, i => i == 8 ? 24 : 27);
        // Some captions reach the page's size only by growing into the room of their balloon.
        VerifyRescan(profile, "พรุ่งนี้ไปตลาดด้วยกันไหม", 360, i => i % 3 == 2 ? 14 : 20);
    }

    private static void VerifyRescan(CaptionStyleProfile profile, string text, int bottom, Func<int, int> letters)
    {
        const int width = 1500, height = 560;
        // Balloons with room below their lettering, one step wider each: some break the text into short rows at the page's size.
        var regions = Enumerable.Range(0, 9).Select(i => new TextRegion("別" + i, new Drawing.Rectangle(40 + i * 160, 60, 40, 150),
            TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
        BitmapSource Frame()
        {
            var pixels = new byte[width * height * 4];
            Paint(pixels, width, height, new Drawing.Rectangle(0, 0, width, height), (_, _) => ((byte)100, (byte)120, (byte)140));
            for (int i = 0; i < regions.Length; i++)
            {
                var box = regions[i].Bounds;
                Paint(pixels, width, height, Drawing.Rectangle.FromLTRB(box.Left - 14 - i * 4, 30, box.Right + 14 + i * 4, bottom), (_, _) => ((byte)255, (byte)255, (byte)255));
                for (int glyph = 0; glyph < 4; glyph++)
                    Paint(pixels, width, height, new Drawing.Rectangle(box.X + 8, box.Y + 6 + glyph * 36, 24, letters(i)), (_, _) => ((byte)18, (byte)18, (byte)18));
            }
            var frame = BitmapSource.Create(width, height, 144, 144, PixelFormats.Bgra32, null, pixels, width * 4);
            frame.Freeze();
            return frame;
        }
        var overlay = new SubtitleOverlay();
        try
        {
            double[] Render(BitmapSource frame)
            {
                RenderComplete(overlay, new Drawing.Rectangle(0, 0, width, height), regions, regions.Select(_ => text).ToArray(),
                    SubtitleStyle.Overwrite, frame: frame, japaneseToThai: true, captionStyle: profile);
                overlay.ConfirmRender();
                return ((Canvas)overlay.Content).Children.OfType<Border>().Where(border => border.Child is TextBlock)
                    .OrderBy(border => (int)border.Tag).Select(border => ((TextBlock)border.Child).FontSize).ToArray();
            }
            var page = Frame();
            var first = Render(page);
            for (int scan = 0; scan < 2; scan++)
            {
                var again = Frame();
                overlay.RetainSizeCalibration(page, again, regions, regions);
                var sizes = Render(page = again);
                Require(first.Length == regions.Length && sizes.SequenceEqual(first),
                    $"A rescan of an unchanged page must keep its sizes: {string.Join(", ", sizes)} instead of {string.Join(", ", first)}.");
            }
            Console.WriteLine($"PASS rescan: {string.Join(", ", first)} on every scan of the same page.");
        }
        finally { overlay.Close(); }
    }

    private static void VerifyOpenPaperArtwork()
    {
        const int width = 500, height = 420;
        var source = new Drawing.Rectangle(238, 140, 24, 140);
        var fixture = new ReplayCase("open-paper-expansion", "layout-regression", width, height, 144, 1,
            "ja", "th", "private", new[] { new RegionFixture("open", Box.From(source), "今日は必ずやり遂げる", StackRegressionText) },
            Array.Empty<ContainerFixture>(), Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>(), AutoStyle: true);
        byte[] Page(bool dark = false)
        {
            var pixels = new byte[width * height * 4];
            Array.Fill(pixels, (byte)255);
            if (!dark) Paint(pixels, width, height, new Drawing.Rectangle(0, 0, width, height), (x, y) => {
                byte paper = (x + y) % 2 == 0 ? (byte)255 : (byte)230;
                return (paper, paper, paper);
            });
            if (dark) Paint(pixels, width, height, new Drawing.Rectangle(120, 40, 260, 340),
                (_, _) => ((byte)96, (byte)96, (byte)96));
            for (int glyph = 0; glyph < 5; glyph++)
                Paint(pixels, width, height, new Drawing.Rectangle(source.X + 4, source.Y + 8 + glyph * 25, 16, 18),
                    (_, _) => dark ? ((byte)245, (byte)245, (byte)245) : ((byte)18, (byte)18, (byte)18));
            return pixels;
        }
        ReplayResult Render(byte[] pixels, string id, out string[] trace)
        {
            var frame = BitmapSource.Create(width, height, 144, 144, PixelFormats.Bgra32, null, pixels, width * 4);
            frame.Freeze();
            var events = new System.Collections.Generic.List<string>();
            // A delivered patch follows the same free-lettering placement path as an open balloon whose flood failed.
            using var sourceStream = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            encoder.Save(sourceStream);
            sourceStream.Position = 0;
            using var page = new Drawing.Bitmap(sourceStream);
            var patchBounds = Drawing.Rectangle.Inflate(source, 6, 6);
            using var patch = new Drawing.Bitmap(patchBounds.Width, patchBounds.Height);
            using (var graphics = Drawing.Graphics.FromImage(patch))
                graphics.Clear(Drawing.Color.FromArgb(pixels[(source.Y * width + source.X) * 4],
                    pixels[(source.Y * width + source.X) * 4 + 1], pixels[(source.Y * width + source.X) * 4 + 2]));
            using var patchStream = new MemoryStream();
            patch.Save(patchStream, System.Drawing.Imaging.ImageFormat.Png);
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new {
                x = patchBounds.X, y = patchBounds.Y, png = Convert.ToBase64String(patchStream.ToArray()) }));
            InpaintedArt.Clear();
            var delivered = InpaintedArt.Accept(page, patchBounds, payload.RootElement);
            Require(delivered is PatchState.Delivered, "The open-paper fixture must supply a valid delivered patch.");
            var observed = new TextRegion(fixture.Regions[0].RecognizedText, source,
                TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                MembershipConfidence: PassageMembershipConfidence.Confirmed) {
                Cover = RegionCover.Single(new CoverPart(new(0, 0, source.Width, source.Height),
                    new(-6, -6, patchBounds.Width, patchBounds.Height), delivered)) };
            var result = Replay(fixture with { Id = id }, frame, placementTrace: events.Add,
                observedRegions: new[] { observed }, reading: new ReadingSessionOptions(true, true));
            Verify(fixture with { Id = id }, result);
            if (pixels[(source.Y * width + source.X) * 4] >= 200)
                Require(result.Outcomes.Single().CoverKind == "inpainted",
                    "Light-paper regression must exercise placement over a delivered patch.");
            InpaintedArt.Clear();
            trace = events.ToArray();
            return result;
        }
        var clean = Page();
        Require(!ReadablePlacement.OnPaper(clean, width, height, source, out int paper, out _) && paper == 255,
            "The open-paper regression must exercise failed balloon qualification on light paper.");
        Require(LetteringEraser.Erase(clean, width, height, source, default) is not { FlatBackground: true },
            "Textured paper must use the delivered patch rather than a flat-paper cover plan.");
        var expanded = Render(clean, "clean-open-paper", out var cleanTrace);
        var cleanCaption = expanded.Items.Single(item => item.Kind == "caption");
        Require(cleanCaption.FallbackReason is null && cleanCaption.Bounds.Width > source.Width + 24
            && cleanTrace.Any(line => line.Contains("wider selected")),
            $"Clear open paper must retain a local wider caption: {cleanCaption.Bounds}.");
        // Place rounded artwork where the clean caption would expand, leaving the original lettering untouched.
        var art = Drawing.Rectangle.FromLTRB(cleanCaption.Bounds.X, cleanCaption.Bounds.Y,
            source.Left - 8, cleanCaption.Bounds.Y + cleanCaption.Bounds.Height);
        Require(art.Width >= 8 && art.Height >= 24, "The expansion must expose enough paper beside the source to exercise artwork protection.");
        bool Artwork(int x, int y) => Math.Pow((x - (art.Left + art.Width / 2d)) / (art.Width / 2d), 2)
            + Math.Pow((y - (art.Top + art.Height / 2d)) / (art.Height / 2d), 2) <= 1;
        var illustrated = (byte[])clean.Clone();
        Paint(illustrated, width, height, art, (x, y) => Artwork(x, y)
            ? ((byte)160, (byte)160, (byte)160) : ((byte)255, (byte)255, (byte)255));
        var guarded = Render(illustrated, "open-paper-neighbor-art", out var artTrace);
        var guardedCaption = guarded.Items.Single(item => item.Kind == "caption");
        Require(guardedCaption.FallbackReason is null && guardedCaption.Bounds.Drawing.IntersectsWith(source),
            "Light paper must keep the translation beside its source.");
        var rendered = Pixels(guarded.Rendered);
        for (int y = art.Top; y < art.Bottom; y++)
        for (int x = art.Left; x < art.Right; x++)
            if (Artwork(x, y))
            {
                int offset = (y * width + x) * 4;
                Require(illustrated.AsSpan(offset, 4).SequenceEqual(rendered.AsSpan(offset, 4)),
                    $"Wider open-paper lettering changed neighboring artwork at {x},{y}.");
            }
        Require(artTrace.Any(line => line.Contains("rejected=artwork")),
            "Light paper must reject wider candidates across artwork.");
        var dark = Page(dark: true);
        Require(!ReadablePlacement.OnPaper(dark, width, height, source, out paper, out _) && paper < 200,
            "The dark control must remain outside light-paper eligibility.");
        var darkResult = Render(dark, "dark-open-paper-control", out var darkTrace);
        Require(darkResult.Items.Single(item => item.Kind == "caption").FallbackReason is null
            && !darkTrace.Any(line => line.Contains("rejected=artwork")),
            "Dark free lettering must retain its local placement without the light-paper row restriction.");
        var mixed = (byte[])dark.Clone();
        Paint(mixed, width, height, new Drawing.Rectangle(source.Right, 40, 118, 340),
            (_, _) => ((byte)255, (byte)255, (byte)255));
        Require(!ReadablePlacement.OnPaper(mixed, width, height, source, out paper, out var interior)
            && paper >= 200 && interior == source,
            "One bright neighboring sample must not qualify mixed artwork as a paper margin.");
        var mixedResult = Render(mixed, "mixed-artwork-control", out var mixedTrace);
        var mixedCaption = mixedResult.Items.Single(item => item.Kind == "caption");
        Require(mixedCaption.FallbackReason is null && mixedCaption.Bounds.Drawing.IntersectsWith(source)
            && !mixedTrace.Any(line => line.Contains("rejected=artwork")),
            "Mixed light/dark free lettering must retain local placement without the light-paper row restriction.");
        Console.WriteLine("PASS open-paper renderer: clean expansion, neighboring artwork preserved, dark and mixed-art controls retained.");
    }

    // Private pixels stay outside Git; this fixed-text check accepts the saved export and its captured scene explicitly.
    private static void VerifySavedStack(string export, string source, string? diagnostics)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(export));
        Box Bounds(JsonElement item) { var b = item.EnumerateArray().Select(v => v.GetInt32()).ToArray(); return new(b[0], b[1], b[2], b[3]); }
        var regions = json.RootElement.GetProperty("regions").EnumerateArray().Select(region => new RegionFixture(
            region.GetProperty("id").GetString()!, Bounds(region.GetProperty("bounds")), region.GetProperty("recognizedText").GetString()!,
            region.GetProperty("translation").GetString()!, region.GetProperty("passageId").GetString(),
            region.GetProperty("passageOrder").GetInt32(), region.GetProperty("passageCount").GetInt32())).ToArray();
        var frozen = regions.Single(region => region.Translation == StackRegressionText);
        Require(frozen.Bounds == new Box(1672, 1235, 77, 183), "Frozen stack source geometry changed.");
        var old = json.RootElement.GetProperty("captions").EnumerateArray().Where(c => c.GetProperty("regionId").GetString() == frozen.Id).ToArray();
        Require(old.Single(c => c.GetProperty("kind").GetString() == "caption").GetProperty("lines").GetArrayLength() == 8
            && Bounds(old.Single(c => c.GetProperty("kind").GetString() == "cover").GetProperty("bounds")) == new Box(1544, 1235, 217, 270),
            "Frozen stack cover/line evidence changed.");
        var frame = new FormatConvertedBitmap(new BitmapImage(new Uri(Path.GetFullPath(source))), PixelFormats.Bgra32, null, 0);
        frame.Freeze();
        var fixture = new ReplayCase("fixed-eight-line-stack", "layout-regression", frame.PixelWidth, frame.PixelHeight, 144, 1,
            "ja", "th", "private", regions, Array.Empty<ContainerFixture>(), Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>(), AutoStyle: true);
        var trace = new System.Collections.Generic.List<string>();
        var result = Replay(fixture, frame, placementTrace: trace.Add);
        if (diagnostics is not null) WritePlacementTrace(diagnostics, "placement-trace.txt", trace);
        if (diagnostics is not null) WriteDiagnostics(diagnostics, fixture, frame, result, "fixed-text");
        var caption = result.Items.Single(item => item.Kind == "caption" && item.RegionId == frozen.Id);
        Console.WriteLine($"Frozen stack: fs{caption.FontSize}, {caption.Lines.Length} lines [{string.Join(" / ", caption.Lines)}], {caption.Bounds}, penalty {SubtitleOverlay.LineBreakPenalty(StackRegressionText, caption.Text!)}.");
        Require(caption.FontSize == 16 && caption.Lines.Length < 8 && !caption.Lines.Any(line => line.Trim() is "ให้" or "แล้ว" or "ล่ะ…!"),
            "The exact eight-line translation must fit at fs16 with fewer lines and no one-word/particle stack.");
        Require(caption.FallbackReason is null && caption.Bounds.Drawing.Contains(frozen.Bounds.X + frozen.Bounds.Width / 2, frozen.Bounds.Y + frozen.Bounds.Height / 2),
            "Wider placement must remain on its source, without a margin caption.");
        Require(new Drawing.Rectangle(1544, 1235, 217, 270).Contains(caption.Bounds.Drawing),
            "The fixed-text improvement must fit inside the original 217x270 cover bounds.");
        var originalPixels = Pixels(frame);
        var renderedPixels = Pixels(result.Rendered);
        // Match the renderer's six-pixel lettering mask, which includes the punctuation tail below the OCR box.
        var lettering = Drawing.Rectangle.Inflate(frozen.Bounds.Drawing, 6, 6);
        for (int y = caption.Bounds.Y; y < caption.Bounds.Y + caption.Bounds.Height; y++)
        for (int x = caption.Bounds.X; x < caption.Bounds.X + caption.Bounds.Width; x++)
        {
            int offset = (y * fixture.Width + x) * 4;
            if (!lettering.Contains(x, y) && originalPixels[offset] < 200)
                Require(originalPixels.AsSpan(offset, 4).SequenceEqual(renderedPixels.AsSpan(offset, 4)),
                    $"Wider fixed-text placement touched artwork outside its source at {x},{y}.");
        }
        Verify(fixture, result);
    }
}
