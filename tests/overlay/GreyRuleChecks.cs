using System;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Threading;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void CheckGreyRuleEvidence(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        string prefix = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        var frame = new BitmapImage(new Uri(prefix + ".captured-view.png")); frame.Freeze();
        var regions = json.RootElement.GetProperty("regions").EnumerateArray().Skip(32).Take(2).ToArray();
        Drawing.Rectangle Bounds(JsonElement r) { var a = r.EnumerateArray().Select(v => v.GetInt32()).ToArray(); return new(a[0], a[1], a[2], a[3]); }
        var texts = regions.Select(r => r.GetProperty("translation").GetString()!).ToArray();
        var inputs = regions.Select(r => new TextRegion(r.GetProperty("recognizedText").GetString()!, Bounds(r.GetProperty("bounds")),
            TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.IndependentDetection,
            MembershipConfidence: PassageMembershipConfidence.Confirmed, SourceEvidenceBounds: Bounds(r.GetProperty("sourceEvidenceBounds")))).ToArray();
        var overlay = new SubtitleOverlay();
        try
        {
            var storage = (JsonSerializerOptions)typeof(PreparedCaptionStyles).GetField("StorageOptions", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            var saved = json.RootElement.GetProperty("preparedStyling").GetProperty("Prepared").Deserialize<PreparedCaptionStyles>(storage)!;
            var prepared = new PreparedCaptionStyles(saved.Evidence.Skip(32).Take(2).ToArray(), saved.Profiles.Skip(32).Take(2).ToArray(),
                saved.Notes.Skip(32).Take(2).ToArray(), saved.Hierarchies.Skip(32).Take(2).ToArray(), texts)
                { LayoutProfiles = saved.LayoutProfiles?.Skip(32).Take(2).ToArray() };
            overlay.RenderPrepared(new Drawing.Rectangle(0, 0, frame.PixelWidth, frame.PixelHeight), inputs, texts,
                SubtitleStyle.Overwrite, prepared.Evidence, 6, frame, japaneseToThai: true,
                captionStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)), preparedCaptions: prepared, schedulePreparation: false);
            var canvas = (Canvas)overlay.Content;
            canvas.Measure(new Size(frame.PixelWidth, frame.PixelHeight));
            canvas.Arrange(new Rect(0, 0, frame.PixelWidth, frame.PixelHeight)); canvas.UpdateLayout();
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawImage(new BitmapImage(new Uri(prefix + ".cover-only.png")), new Rect(0, 0, frame.PixelWidth, frame.PixelHeight));
                var dpi = VisualTreeHelper.GetDpi(overlay);
                dc.PushTransform(new ScaleTransform(dpi.DpiScaleX, dpi.DpiScaleY));
                foreach (var border in canvas.Children.OfType<Border>().Where(b => b.Child is TextBlock))
                {
                    Console.WriteLine($"caption {border.Tag}: {border.Uid} {Canvas.GetLeft(border)},{Canvas.GetTop(border)} {border.ActualWidth}x{border.ActualHeight}");
                    dc.DrawRectangle(new VisualBrush(border), null, new Rect(Canvas.GetLeft(border), Canvas.GetTop(border), border.ActualWidth, border.ActualHeight));
                }
                dc.Pop();
            }
            var rendered = new RenderTargetBitmap(frame.PixelWidth, frame.PixelHeight, 96, 96, PixelFormats.Pbgra32); rendered.Render(visual);
            byte[] Pixels(BitmapSource image) { var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0); var p = new byte[frame.PixelWidth * frame.PixelHeight * 4]; converted.CopyPixels(p, frame.PixelWidth * 4, 0); return p; }
            var original = Pixels(frame); var before = Pixels(new BitmapImage(new Uri(prefix + ".rendered.png"))); var after = Pixels(rendered);
#if !BASELINE
            foreach (var record in json.RootElement.GetProperty("captions").EnumerateArray()
                .Where(c => c.GetProperty("kind").GetString() == "caption" && c.GetProperty("regionId").GetString() is "32" or "33"))
            {
                int index = int.Parse(record.GetProperty("regionId").GetString()!) - 32;
                Require(SubtitleOverlay.CrossesGreyRule(original, frame.PixelWidth, frame.PixelHeight,
                    Bounds(record.GetProperty("bounds")), inputs[index].Bounds, _ => { }, CancellationToken.None),
                    "The saved collision must be recognized as a grey-rule obstacle.");
            }
            var captions = canvas.Children.OfType<Border>().Where(b => b.Child is TextBlock && b.Uid != "association-badge").ToArray();
            Require(captions.Length == 2, "Both translations must publish locally.");
            foreach (var caption in captions)
            {
                int index = (int)caption.Tag;
                string Compact(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
                Require(Compact(((TextBlock)caption.Child).Text) == Compact(texts[index]), "Reflow must keep the whole translation.");
                var dpi = VisualTreeHelper.GetDpi(overlay);
                var box = new Rect(Math.Round(Canvas.GetLeft(caption) * dpi.DpiScaleX, 6), Math.Round(Canvas.GetTop(caption) * dpi.DpiScaleY, 6),
                    Math.Round(caption.ActualWidth * dpi.DpiScaleX, 6), Math.Round(caption.ActualHeight * dpi.DpiScaleY, 6));
                var cover = json.RootElement.GetProperty("captions").EnumerateArray().First(c =>
                    c.GetProperty("kind").GetString() == "cover" && c.GetProperty("regionId").GetString() == (index + 32).ToString());
                var enclosure = Bounds(cover.GetProperty("bounds"));
                Require(new Rect(enclosure.X, enclosure.Y, enclosure.Width, enclosure.Height).Contains(box),
                    "The whole caption must stay inside its source enclosure, with no margin relocation.");
            }
#endif
            foreach (int x in new[] { 1654, 1717, 1727, 1788 })
            {
                int Lost(byte[] p) => Enumerable.Range(1420, 185).Count(y => { int at = (y * frame.PixelWidth + x) * 4; return original[at] <= 215 && p[at] >= 240; });
                Console.WriteLine($"F05 x={x}, y=1420..1604 dark<=215 to pale>=240: saved={Lost(before)}, reconstructed={Lost(after)}");
#if !BASELINE
                Require(Lost(after) == 0, "Caption paint must preserve the sampled grey rule.");
#endif
            }
        }
        finally { overlay.Close(); }
    }

    private static void CheckGreyRules()
    {
#if !BASELINE
        const int width = 240, height = 260;
        var source = new Drawing.Rectangle(100, 70, 30, 120);
        var caption = new Drawing.Rectangle(70, 60, 100, 140);
        byte[] Page() => Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        void Paint(byte[] pixels, int x, int y, byte value)
        {
            int at = (y * width + x) * 4;
            pixels[at] = pixels[at + 1] = pixels[at + 2] = value;
        }
        bool Crosses(byte[] pixels) => SubtitleOverlay.CrossesGreyRule(pixels, width, height, caption, source, _ => { }, CancellationToken.None);
        foreach (int gap in new[] { 0, 2, 3 })
        {
            var pixels = Page();
            for (int y = 35; y < 225; y++)
            {
                if (y % 40 < gap) continue;
                Paint(pixels, 80, y, 205);
                Paint(pixels, 81, y, (byte)(117 + y % 22));
                Paint(pixels, 82, y, 190);
            }
            Require(Crosses(pixels), $"A grey antialiased rule with {gap}-pixel gaps blocks the caption extent.");
            var transposed = new byte[pixels.Length];
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
                Array.Copy(pixels, (y * width + x) * 4, transposed, (x * height + y) * 4, 4);
            Require(SubtitleOverlay.CrossesGreyRule(transposed, height, width,
                new Drawing.Rectangle(caption.Y, caption.X, caption.Height, caption.Width),
                new Drawing.Rectangle(source.Y, source.X, source.Height, source.Width), _ => { }, CancellationToken.None),
                "Horizontal rules use the same stroke measurement.");
        }
        var glyph = Page();
        // A nearby printed stem and its crossbars, rather than an isolated artificial dot.
        for (int y = 95; y < 130; y++) for (int x = 80; x < 83; x++) Paint(glyph, x, y, 125);
        foreach (int y in new[] { 95, 111, 128 })
            for (int x = 72; x < 92; x++) Paint(glyph, x, y, 125);
        Require(!Crosses(glyph), "A nearby glyph stem and crossbars must not become a frame obstacle.");
        var printed = new DrawingVisual();
        using (var dc = printed.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            dc.DrawText(new FormattedText("中", System.Globalization.CultureInfo.GetCultureInfo("ja-JP"),
                FlowDirection.LeftToRight, new Typeface("Yu Gothic"), 36, Brushes.Gray, 1), new Point(65, 90));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(printed);
        var printedPixels = new byte[width * height * 4]; bitmap.CopyPixels(printedPixels, width * 4, 0);
        Require(printedPixels.Count(value => value < 200) > 30 && !Crosses(printedPixels),
            "An actual nearby Japanese glyph, including its vertical stem, is not a frame obstacle.");
        var broken = Page();
        for (int y = 35; y < 225; y++) if (y % 20 >= 5) Paint(broken, 81, y, 125);
        Require(!Crosses(broken), "Repeated separated glyph-sized strokes are not a coherent rule.");
        Require(!Crosses(Page()), "Plain paper has no rule.");
        Console.WriteLine("PASS grey antialiased rules, short gaps, horizontal rules and nearby glyph controls.");
#endif
    }
}
