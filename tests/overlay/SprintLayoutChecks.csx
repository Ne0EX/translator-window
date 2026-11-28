using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static class SprintLayoutChecks
{
    [STAThread]
    private static void Main(string[] args)
    {
        try { Program.CheckSavedLayout(args); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    }
}

internal static partial class Program
{
    // Private captures stay outside the repository; restore and validate their real patches with the replay harness.
    internal static void CheckSavedLayout(string[] args)
    {
        if (args.Length == 1 && args[0] == "--check-word-obstruction") { CheckWordObstruction(); return; }
        if (args.Length == 2 && args[0] == "--check-open-bubble") { CheckOpenBubble(args[1]); return; }
        string path = args[0], scenePath = args[1], output = args[2];
        var scene = Read<ProcessingInput>(scenePath);
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var root = json.RootElement;
        var regions = root.GetProperty("regions").Deserialize<RegionFixture[]>(_jsonOptions)!;
        var targets = root.GetProperty("preparedStyling").GetProperty("Prepared").GetProperty("Targets")
            .EnumerateArray().Select(value => value.GetString() ?? "").ToArray();
        regions = regions.Select((region, index) => region with { Translation =
            TextRegion.ClassifySourceText(region.RecognizedText, scene.SourceLanguage) == SourceTextDisposition.LatinKept
                ? "" : string.IsNullOrWhiteSpace(region.Translation) ? targets[index] : region.Translation }).ToArray();
        foreach (string requirement in args.Skip(3))
        {
            var fields = requirement.Split(':', 3);
            if (fields.Length == 3)
            {
                int index = int.Parse(fields[0]);
                regions[index] = regions[index] with { Translation = fields[2] };
            }
        }
        string imagePath = Path.Combine(Path.GetDirectoryName(path)!, root.GetProperty("capturedViewEvidence").GetString()!);
        var decoded = new FormatConvertedBitmap(new BitmapImage(new Uri(Path.GetFullPath(imagePath))), PixelFormats.Bgra32, null, 0);
        var frame = BitmapSource.Create(decoded.PixelWidth, decoded.PixelHeight, scene.Dpi, scene.Dpi,
            PixelFormats.Bgra32, null, Pixels(decoded), decoded.PixelWidth * 4);
        frame.Freeze();
        using var bitmap = new System.Drawing.Bitmap(imagePath);
        string cleaningPath = Path.ChangeExtension(path, ".cleaning-worker.json");
        using var cleaning = File.Exists(cleaningPath) ? JsonDocument.Parse(File.ReadAllText(cleaningPath)) : null;
        var observed = RestoreSavedRegions(regions, bitmap, scene.SourceLanguage, cleaning?.RootElement);
        var fixture = new ReplayCase(scene.Id, "frozen-overlay", frame.PixelWidth, frame.PixelHeight, scene.Dpi, scene.Zoom,
            scene.SourceLanguage, scene.TargetLanguage, "local-capture", regions, Array.Empty<ContainerFixture>(),
            scene.ProtectedArtwork, scene.IntendedPassages, AutoStyle: scene.AutoStyle);
        var trace = new System.Collections.Generic.List<string>();
        _reading = ParseReading("best");
        var result = Replay(fixture, frame, observedRegions: observed, placementTrace: trace.Add);
        Directory.CreateDirectory(output);
        WriteDiagnostics(output, fixture, frame, result, "frozen-overlay");
        File.WriteAllLines(Path.Combine(output, "placement.txt"), trace);
        foreach (string requirement in args.Skip(3))
        {
            string[] pair = requirement.Split(':');
            int index = int.Parse(pair[0]);
            double minimum = double.Parse(pair[1], System.Globalization.CultureInfo.InvariantCulture);
            var caption = result.Items.SingleOrDefault(item => item.Kind == "caption" && item.RegionId == regions[index].Id);
            Console.WriteLine($"r{index}: size={caption?.FontSize}; bounds={caption?.Bounds}; placement={result.Outcomes[index].Placement}; cover={result.Outcomes[index].CoverKind}");
            Require(caption is not null && result.Outcomes[index].Placement == "local", $"r{index}: caption must publish locally.");
            string Compact(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
            Require(Compact(caption!.Text ?? "") == Compact(regions[index].Translation), $"r{index}: whole frozen text must publish.");
            Require(caption.FontSize >= minimum, $"r{index}: readable font must be >= {minimum}, got {caption.FontSize}.");
            Require(new System.Drawing.Rectangle(0, 0, frame.PixelWidth, frame.PixelHeight).Contains(caption.Bounds.Drawing),
                $"r{index}: caption must stay within the capture.");
        }
        Console.WriteLine("PASS frozen overlay coverage, text, readable size and capture containment.");
    }

    private static void CheckWordObstruction()
    {
        const int width = 400, height = 300;
        var source = new Box(180, 110, 40, 62);
        var left = new Box(132, 100, 45, 90);
        var right = new Box(223, 100, 45, 90);
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new System.Windows.Rect(0, 0, width, height));
            foreach (var (text, bounds) in new[] { ("ホッ", source), ("KEEP", left), ("KEEP", right) })
                dc.DrawText(new FormattedText(text, System.Globalization.CultureInfo.GetCultureInfo("ja-JP"),
                    System.Windows.FlowDirection.LeftToRight, new Typeface("Yu Gothic"), 12, Brushes.Black, 1),
                    new System.Windows.Point(bounds.X, bounds.Y));
        }
        var frame = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        frame.Render(visual); frame.Freeze();
        var regions = new[] {
            new RegionFixture("0", source, "ホッ", "สบายใจแล้ว", TextCompleteness: SourceCompleteness.Complete),
            new RegionFixture("1", left, "KEEP", ""), new RegionFixture("2", right, "KEEP", "") };
        var fixture = new ReplayCase("word-obstruction", "frozen-overlay", width, height, 96, 1,
            "ja-comic", "th", "local-capture", regions, Array.Empty<ContainerFixture>(),
            Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>(), AutoStyle: true);
        var observed = TextRegion.ClassifySourceText(regions.Select(region => new TextRegion(region.RecognizedText,
            region.Bounds.Drawing, TextCompleteness: region.TextCompleteness)).ToArray(), "ja-comic");
        var result = Replay(fixture, frame, observedRegions: observed, reading: ParseReading("best"), allowLayoutRejection: true);
        foreach (var caption in result.Items.Where(item => item.Kind == "caption"))
            Require(!caption.Bounds.Drawing.IntersectsWith(left.Drawing) && !caption.Bounds.Drawing.IntersectsWith(right.Drawing),
                "The minimum-word fallback must not cross adjacent retained lettering.");
        var before = Pixels(frame); var after = Pixels(result.Rendered);
        foreach (var box in new[] { left, right })
            for (int y = box.Y; y < box.Y + box.Height; y++)
                Require(before.AsSpan((y * width + box.X) * 4, box.Width * 4)
                    .SequenceEqual(after.AsSpan((y * width + box.X) * 4, box.Width * 4)),
                    "Retained neighboring lettering must remain pixel-identical.");
        Console.WriteLine("PASS measured-word obstruction: neighboring source ink stays unchanged.");
    }

    private static void CheckOpenBubble(string output)
    {
        var original = Read<ReplaySuite>("tests/replay/fixtures/cases.json").Cases.Single(item => item.Id == "enclosed-bubble-coverage");
        var fixture = original with { Id = "open-offset-sticker", Background = "offset-bubble",
            Regions = new[] { original.Regions[0] with { Bounds = new Box(277, 132, 66, 122) } } };
        var pixels = Pixels(BuildFrame(fixture));
        bool Inside(int x, int y) => Math.Pow((x - 326d) / 34, 2) + Math.Pow((y - 152d) / 45, 2) <= 1
            || Math.Pow((x - 285d) / 58, 2) + Math.Pow((y - 240d) / 62, 2) <= 1;
        Paint(pixels, fixture.Width, fixture.Height, new System.Drawing.Rectangle(155, 10, 310, 366), (x, y) => {
            if (Inside(x, y))
                for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++)
                    if (!Inside(x + dx, y + dy)) return ((byte)18, (byte)18, (byte)18);
            return ((byte)248, (byte)248, (byte)248);
        });
        foreach (var ink in new[] { new System.Drawing.Rectangle(320, 136, 4, 12), new System.Drawing.Rectangle(277, 232, 4, 12) })
            Paint(pixels, fixture.Width, fixture.Height, ink, (_, _) => ((byte)18, (byte)18, (byte)18));
        Paint(pixels, fixture.Width, fixture.Height, new System.Drawing.Rectangle(225, 238, 12, 5), (_, _) => ((byte)248, (byte)248, (byte)248));
        var frame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
            PixelFormats.Bgra32, null, pixels, fixture.Width * 4); frame.Freeze();
        var result = Replay(fixture, frame, allowLayoutRejection: true, placementTrace: Console.WriteLine);
        WriteDiagnostics(output, fixture, frame, result, "open-bubble");
        var rendered = Pixels(result.Rendered);
        int changed = 0;
        for (int y = 105; y < 310; y++) for (int x = 220; x < 375; x++)
            if (pixels[(y * fixture.Width + x) * 4] == 18 && !fixture.Regions[0].Bounds.Drawing.Contains(x, y)
                && !pixels.AsSpan((y * fixture.Width + x) * 4, 4).SequenceEqual(rendered.AsSpan((y * fixture.Width + x) * 4, 4))) changed++;
        foreach (var caption in result.Items.Where(item => item.Kind == "caption")) Console.WriteLine($"CHOSEN {caption}");
        Require(changed == 0, $"An open bubble must retain its remaining outline: {changed} pixels changed.");
        Console.WriteLine("PASS open-bubble painted clearance.");
    }
}
