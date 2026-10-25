using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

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
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), view.Regions,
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

        var preferred = SubtitleLayout.PlanGroup(new[] { 0, 1 }, 16,
            (_, size) => size == 15 ? "clean" : "penalised", preferred: fit => fit == "clean");
        Require(preferred is not null && preferred.All(fit => fit == "clean"), "A shared group must try bounded reduction before a penalised fit.");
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
        if (diagnostics is not null) File.WriteAllLines(Path.Combine(diagnostics, "placement-trace.txt"), trace);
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
