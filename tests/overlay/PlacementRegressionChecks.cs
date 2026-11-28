using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

// Build with -p:StartupObject=PlacementRegressionChecks -p:DefineConstants=PLACE_REGRESSION.
internal static class PlacementRegressionChecks
{
#if PLACE_REGRESSION
    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            SetProcessDpiAwarenessContext(new nint(-4));
            if (args.Length == 0) Synthetic();
            else Saved(args[0], args[1], args.Skip(2).Select(value => {
                var pair = value.Split(':'); return (Index: int.Parse(pair[0]), Minimum: pair.Length == 2 ? double.Parse(pair[1]) : 12d);
            }).ToArray());
        }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    }
#endif
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    private static void Require(bool value, string message) { if (!value) throw new Exception(message); }
    private static Drawing.Rectangle Bounds(JsonElement value)
    {
        int[] a = value.EnumerateArray().Select(v => v.GetInt32()).ToArray();
        return new(a[0], a[1], a[2], a[3]);
    }
    private static string Compact(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
    private static byte[] Pixels(BitmapSource image)
    {
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var bytes = new byte[image.PixelWidth * image.PixelHeight * 4];
        converted.CopyPixels(bytes, image.PixelWidth * 4, 0); return bytes;
    }
    private static BitmapSource Render(SubtitleOverlay overlay, BitmapSource frame, bool source)
    {
        var canvas = (Canvas)overlay.Content;
        canvas.Measure(new Size(frame.PixelWidth, frame.PixelHeight));
        canvas.Arrange(new Rect(0, 0, frame.PixelWidth, frame.PixelHeight)); canvas.UpdateLayout();
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            if (source) dc.DrawImage(frame, new Rect(0, 0, frame.PixelWidth, frame.PixelHeight));
            var dpi = VisualTreeHelper.GetDpi(overlay);
            dc.PushTransform(new ScaleTransform(dpi.DpiScaleX, dpi.DpiScaleY));
            foreach (var border in canvas.Children.OfType<Border>())
                dc.DrawRectangle(new VisualBrush(border), null,
                    new Rect(Canvas.GetLeft(border), Canvas.GetTop(border), border.ActualWidth, border.ActualHeight));
            dc.Pop();
        }
        var result = new RenderTargetBitmap(frame.PixelWidth, frame.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual); return result;
    }
    private static void Saved(string path, string output, (int Index, double Minimum)[] targets)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        string prefix = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        using var worker = JsonDocument.Parse(File.Exists(prefix + ".cleaning-worker.json")
            ? File.ReadAllText(prefix + ".cleaning-worker.json") : "{\"regions\":[]}");
        var frame = new BitmapImage(new Uri(prefix + ".captured-view.png")); frame.Freeze();
        using var bitmap = new Drawing.Bitmap(prefix + ".captured-view.png");
        var records = json.RootElement.GetProperty("regions").EnumerateArray().ToArray();
        var replies = worker.RootElement.GetProperty("regions").EnumerateArray().ToArray();
        var texts = records.Select(r => r.GetProperty("translation").GetString() ?? "").ToArray();
        var inputs = records.Select(r => new TextRegion(r.GetProperty("recognizedText").GetString()!, Bounds(r.GetProperty("bounds")),
            r.GetProperty("passageId").GetString(), r.GetProperty("passageOrder").GetInt32(), r.GetProperty("passageCount").GetInt32(),
            (SourceCompleteness)r.GetProperty("textCompleteness").GetInt32(), (SourceCompleteness)r.GetProperty("containerCompleteness").GetInt32(),
            (PassageMembershipEvidence)r.GetProperty("membershipEvidence").GetInt32(),
            (PassageMembershipConfidence)r.GetProperty("membershipConfidence").GetInt32(),
            r.GetProperty("sourceAssociationId").GetString(),
            r.GetProperty("sourceEvidenceBounds").ValueKind == JsonValueKind.Array ? Bounds(r.GetProperty("sourceEvidenceBounds")) : null)
        {
            Cover = new RegionCover(r.GetProperty("coverParts").EnumerateArray().Select(part =>
            {
                PatchState patch = part.GetProperty("patchState").GetString() switch {
                    "NotNeeded" => new PatchState.NotNeeded(),
                    "Pending" => new PatchState.Pending(),
                    "Missing" => new PatchState.Missing(Enum.Parse<PatchFailure>(part.GetProperty("failure").GetString()!)),
                    "Delivered" => Restore(part, r),
                    _ => throw new Exception("Unknown saved patch state") };
                return new CoverPart(Bounds(part.GetProperty("core")), Bounds(part.GetProperty("lettering")), patch);
            }).ToArray())
        }).ToArray();
        PatchState Restore(JsonElement part, JsonElement region)
        {
            string? mask = part.GetProperty("cleaningMaskRef").GetString();
            var reply = replies.Single(r => r.TryGetProperty("cleaningMaskRef", out var key) && key.GetString() == mask);
            var lettering = Bounds(part.GetProperty("lettering")); lettering.Offset(Bounds(region.GetProperty("bounds")).Location);
            var patch = InpaintedArt.Accept(bitmap, lettering, reply.GetProperty("inpaint"),
                reply.TryGetProperty("cleaning", out var cleaning) ? cleaning : null, mask);
            Require(patch is PatchState.Delivered, "Saved delivered patch failed validation: " + patch);
            return patch;
        }
        var overlay = new SubtitleOverlay { PlacementTrace = Console.WriteLine };
        try
        {
            InpaintedArt.Prepare(frame, inputs, default);
            var storage = (JsonSerializerOptions)typeof(PreparedCaptionStyles).GetField("StorageOptions", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var saved = json.RootElement.GetProperty("preparedStyling").GetProperty("Prepared").Deserialize<PreparedCaptionStyles>(storage)!;
            var prepared = new PreparedCaptionStyles(saved.Evidence, saved.Profiles, saved.Notes, saved.Hierarchies, texts)
                { LayoutProfiles = saved.LayoutProfiles };
            overlay.RenderPrepared(new Drawing.Rectangle(0, 0, frame.PixelWidth, frame.PixelHeight), inputs, texts,
                SubtitleStyle.Overwrite, prepared.Evidence, 6, frame, japaneseToThai: true, allowMissingTranslations: true,
                captionStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)), preparedCaptions: prepared, schedulePreparation: false);
            var rendered = Render(overlay, frame, true);
            Directory.CreateDirectory(output);
            using (var stream = File.Create(Path.Combine(output, "rendered.png")))
            {
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(rendered)); encoder.Save(stream);
            }
            var captions = ((Canvas)overlay.Content).Children.OfType<Border>().Where(b => b.Child is TextBlock && b.Uid != "association-badge").ToArray();
            var badges = ((Canvas)overlay.Content).Children.OfType<Border>().Where(b => b.Uid == "association-badge")
                .Select(b => new Rect(Canvas.GetLeft(b), Canvas.GetTop(b), b.ActualWidth, b.ActualHeight)).ToArray();
            for (int i = 0; i < badges.Length; i++) for (int j = i + 1; j < badges.Length; j++)
                Require(!badges[i].IntersectsWith(badges[j]), "Association badges must not overlap");
            Console.WriteLine($"Nonoverlapping badges: {badges.Length}");
            var layer = Pixels(Render(overlay, frame, false));
            foreach (var (index, minimum) in targets)
            {
                var caption = captions.SingleOrDefault(b => Equals(b.Tag, index));
                Console.WriteLine($"r{index}: {overlay.Outcomes[index]} size={(caption?.Child as TextBlock)?.FontSize} bounds={(caption is null ? "missing" : $"{Canvas.GetLeft(caption)},{Canvas.GetTop(caption)},{caption.ActualWidth},{caption.ActualHeight}")}");
                Require(caption is not null && overlay.Outcomes[index].Placement == "local", $"r{index}: complete translation must remain local");
                Require(Compact(((TextBlock)caption!.Child).Text) == Compact(texts[index]), $"r{index}: complete translation");
                Require(((TextBlock)caption.Child).FontSize >= minimum, $"r{index}: font must remain at least {minimum}");
                if (!overlay.Outcomes[index].CoverComplete)
                {
                    var dpi = VisualTreeHelper.GetDpi(overlay);
                    int left = (int)Math.Ceiling(Canvas.GetLeft(caption) * dpi.DpiScaleX) + 1;
                    int top = (int)Math.Ceiling(Canvas.GetTop(caption) * dpi.DpiScaleY) + 1;
                    int right = (int)Math.Floor((Canvas.GetLeft(caption) + caption.ActualWidth) * dpi.DpiScaleX) - 1;
                    int bottom = (int)Math.Floor((Canvas.GetTop(caption) + caption.ActualHeight) * dpi.DpiScaleY) - 1;
                    for (int y = top; y < bottom; y++) for (int x = left; x < right; x++)
                        // WPF's antialiased glyph composition can round an opaque backing to alpha 254.
                        Require(layer[(y * frame.PixelWidth + x) * 4 + 3] >= 254,
                            $"r{index}: final styled caption has bare pixels at {x},{y}: alpha={layer[(y * frame.PixelWidth + x) * 4 + 3]}");
                    Console.WriteLine($"r{index}: opaque final caption pixels {(right-left)*(bottom-top)}");
                }
            }
        }
        finally { overlay.Close(); InpaintedArt.Clear(); }
    }

    private static void Synthetic()
    {
        const int width = 600, height = 400;
        var source = new Drawing.Rectangle(260, 130, 80, 140);
        foreach (bool missing in new[] { false, true })
        {
            var page = new DrawingVisual();
            using (var dc = page.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
                dc.DrawEllipse(null, new Pen(Brushes.Black, 3), new Point(280, 200), 120, 130);
                dc.DrawLine(new Pen(Brushes.Gray, 1), new Point(200, 70), new Point(255, 300));
                dc.DrawRectangle(Brushes.Green, null, new Rect(240, 115, 18, 25));
                for (int y = 140; y < 265; y += 24)
                    dc.DrawText(new FormattedText("日", System.Globalization.CultureInfo.GetCultureInfo("ja-JP"),
                        FlowDirection.LeftToRight, new Typeface("Yu Gothic"), 20, Brushes.Black, 1), new Point(285, y));
            }
            var frame = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); frame.Render(page); frame.Freeze();
            var region = new TextRegion("本文", source, TextCompleteness: SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.IndependentDetection, MembershipConfidence: PassageMembershipConfidence.Confirmed)
            {
                Cover = RegionCover.Single(new CoverPart(new(0, 0, 80, 140), new(-60, -50, 220, 220),
                    missing ? new PatchState.Missing(PatchFailure.Rejected) : new PatchState.NotNeeded()))
            };
            var overlay = new SubtitleOverlay { PlacementTrace = Console.WriteLine };
            try
            {
                overlay.RenderPrepared(new(0, 0, width, height), new[] { region }, new[] { "ข้อความภาษาไทย" },
                    SubtitleStyle.Overwrite, new SourceStyleEvidence?[] { null }, 6, frame, japaneseToThai: true,
                    captionStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)), schedulePreparation: false);
                var rendered = Pixels(Render(overlay, frame, true));
                var original = Pixels(frame);
                foreach (var point in new[] { new Drawing.Point(250, 125), new Drawing.Point(209, 108), new Drawing.Point(400, 200) })
                {
                    int at = (point.Y * width + point.X) * 4;
                    Require(original.AsSpan(at, 4).SequenceEqual(rendered.AsSpan(at, 4)), "Rejected fallback damaged icon, diagonal or balloon contour");
                }
                Console.WriteLine(overlay.Outcomes[0]);
                var caption = ((Canvas)overlay.Content).Children.OfType<Border>().Single(b => b.Child is TextBlock && b.Uid != "association-badge");
                Require(overlay.Outcomes[0].Placement == "local", "An unsafe cover must not send readable Thai to the margin");
                if (!overlay.Outcomes[0].CoverComplete)
                {
                    var layer = Pixels(Render(overlay, frame, false));
                    int x = (int)Canvas.GetLeft(caption) + 2, y = (int)Canvas.GetTop(caption) + 2;
                    Require(layer[(y * width + x) * 4 + 3] == 255, "Final styled caption pixels must have opaque backing when coverage is unresolved");
                }
                Console.WriteLine($"PASS contour/diagonal/icon and final backing; missing={missing}: {overlay.Outcomes[0]}");
            }
            finally { overlay.Close(); }
        }
    }
}
