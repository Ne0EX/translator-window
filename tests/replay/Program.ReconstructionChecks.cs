using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void CheckReconstruction(string[] args)
    {
        string root = Path.GetFullPath(Value(args, "--root") ?? Directory.GetCurrentDirectory());
        string output = Path.GetFullPath(Value(args, "--diagnostics") ?? Path.Combine(Path.GetTempPath(), "replay-reconstruction-" + Guid.NewGuid()));
        Directory.CreateDirectory(output);
        string worker = Path.Combine(AppContext.BaseDirectory, "fixtures", "reconstruction-worker.py");
        string model = Path.Combine(output, "fake-model"); File.WriteAllText(model, "no model");
        string requests = Path.Combine(output, "requests.jsonl"); File.WriteAllText(requests, "");
        bool memory = args.Contains("--reconstruction-memory-check");
        int width = memory ? 3840 : 600, height = memory ? 2088 : 300;
        var source = new byte[width * height * 4];
        var clean = new byte[source.Length];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            bool art = x is >= 200 and < 400 && y is >= 40 and < 260;
            byte ground = !art ? (byte)255 : (byte)(40 + (y - 40) * 4 / 5);
            bool diagonal = art && Math.Abs(x - (250 + y / 3)) < 4;
            bool ink = x is >= 288 and < 312 && y is >= 96 and < 200 && (y - 96) % 22 < 4
                || art && x is >= 283 and < 285
                || x is >= 85 and < 101 && y is >= 100 and < 200 && y % 22 < 10
                || x is 45 or 145 && y is >= 65 and <= 235
                || y is 65 or 235 && x is >= 45 and <= 145
                || x is >= 267 and < 283 && y is >= 100 and < 200 && y % 14 < 5;
            byte shade = ink || diagonal ? (byte)0 : ground;
            Set(source, width, x, y, shade, shade, shade);
            byte rebuilt = diagonal ? (byte)0 : ground;
            Set(clean, width, x, y, rebuilt, rebuilt, rebuilt);
        }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, source, width * 4); frame.Freeze();
        SavePng(frame, Path.Combine(output, "source.png"));
        using var bitmap = new Drawing.Bitmap(Path.Combine(output, "source.png"));
        var cleanFrame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, clean, width * 4);
        using var png = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(new CroppedBitmap(cleanFrame, new System.Windows.Int32Rect(275, 85, 50, 130))));
        encoder.Save(png);
        File.WriteAllText(Path.Combine(output, "patch.json"), JsonSerializer.Serialize(new { x = 275, y = 85, png = Convert.ToBase64String(png.ToArray()) }));
        var regions = TextRegion.ClassifySourceText(new[] {
            new TextRegion("本文", new Drawing.Rectangle(70, 90, 50, 120)),
            new TextRegion("文字", new Drawing.Rectangle(280, 90, 40, 120)),
            new TextRegion("Browser", new Drawing.Rectangle(265, 90, 20, 120))
        }.Select((region, index) => region with {
            TextCompleteness = SourceCompleteness.Complete,
            MembershipEvidence = PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence = PassageMembershipConfidence.Confirmed,
            Cover = RegionCover.Single(new CoverPart(
            new Drawing.Rectangle(Drawing.Point.Empty, region.Bounds.Size),
            index == 1 ? new Drawing.Rectangle(-5, -5, 50, 130) : new Drawing.Rectangle(Drawing.Point.Empty, region.Bounds.Size),
            index == 2 ? new PatchState.Pending() : new PatchState.NotNeeded(), new string((char)('a' + index), 64))) }).ToArray(), "ja-comic");
        var translations = new[] { "ดี", "ดี", "" };
        var input = new ProcessingInput("reconstruction", "source.png", 96, 1, "ja-comic", "th", [], []);
        var fixtures = regions.Select((region, index) => new RegionFixture(index.ToString(), Box.From(region.Bounds),
            region.Text, translations[index])).ToArray();
        var fixture = new ReplayCase(input.Id, "reconstruction", width, height, 96, 1, "ja-comic", "th", "private", fixtures, [], [], []);
        using var ocr = new SpatialOcr(Path.Combine(root, "models/tessdata"), Path.Combine(root, ".venv/Scripts/python.exe"),
            worker, model, new ReadingSessionOptions(true, false));
        if (memory)
        {
            CheckReconstructionMemory(args, output, source, regions, translations, input, fixture, ocr);
            return;
        }
        string? response = null; ocr.CleaningDiagnostics = value => response = value;
        var legacy = ocr.InpaintFrameAsync(bitmap, regions, default).GetAwaiter().GetResult();
        var before = Replay(fixture, frame, observedRegions: legacy, reading: ocr.Reading);
        // Without the render gate nothing asks the worker again. A rejected "no patch needed" cover over art is not
        // proof of paper, so the product paints no unchecked white square there: the artwork pixel stays as captured.
        Require(File.ReadAllLines(requests).Length == 0 && before.Outcomes[1].CoverKind != "fallback-square"
            && Pixels(before.Rendered)[(88 * width + 290) * 4] == source[(88 * width + 290) * 4],
            $"The no-gate path must make no worker request and paint no unchecked white square over art (got requests={File.ReadAllLines(requests).Length}, cover={before.Outcomes[1].CoverKind}/{before.Outcomes[1].CoverReason}, probe={Pixels(before.Rendered)[(88 * width + 290) * 4]}, source={source[(88 * width + 290) * 4]}).");
        Console.WriteLine("BEFORE reconstruction: requested=0, rejected-cover=unpainted, probe=source.");
        var pending = regions.Take(2).Select(region => region with { Cover = new RegionCover(region.Cover.Parts
            .Select(part => part with { Patch = new PatchState.Pending() }).ToArray()) }).ToArray();
        var skipped = new System.Collections.Generic.HashSet<int> { 0 };
        Require(ReconstructionRegionCount(pending, skipped) == 1, "The report must exclude accepted isolated pending owners.");
        pending[1] = pending[1] with { Bounds = new Drawing.Rectangle(100, 90, 40, 120) };
        Require(ReconstructionRegionCount(pending, skipped) == 2, "Overlapping pending owners must retain the worker's protection exception.");
        pending[1] = pending[1] with { Cover = new RegionCover([pending[1].Cover.Parts[0], pending[1].Cover.Parts[0]]) };
        Require(ReconstructionRegionCount(pending, skipped) == 2, "Multipart requests count owners, not patches.");
        foreach (string mode in new[] { "deliver", "fail" })
        {
            InpaintedArt.Clear(); File.WriteAllText(Path.Combine(output, "mode.txt"), mode);
            var (completed, count) = ReconstructAfterRender(bitmap, frame, regions, translations, [], input, ocr, default);
            Require(count == 1, "Only the rejected cover should request reconstruction; accepted erasure and kept Latin must skip.");
            using var request = JsonDocument.Parse(File.ReadAllLines(requests).Last());
            var known = request.RootElement.GetProperty("known").EnumerateArray().ToArray();
            Require(known.Length == 1 && known[0].GetProperty("x").GetInt32() == 280
                && known[0].GetProperty("text").GetString() == regions[1].Text,
                "The reconstruction request must contain precisely the rejected owner.");
            var protectedBoxes = request.RootElement.GetProperty("protectedRegions").EnumerateArray()
                .Select(row => string.Join(",", row.EnumerateArray().Select(value => value.GetInt32()))).ToArray();
            Require(protectedBoxes.Contains("70,90,50,120") && protectedBoxes.Contains("265,90,20,120"),
                "Accepted cover and pending Latin neighbor must remain protected in the worker request.");
            Require(completed[0] == regions[0] && completed[2] == regions[2], "Skipped owners must remain unchanged.");
            var rendered = Replay(fixture, frame, observedRegions: completed, reading: ocr.Reading);
            Require(rendered.Items.Count(item => item.Kind == "caption") == 2
                && rendered.Outcomes.Take(2).All(outcome => outcome.Placement == "local")
                && rendered.Items.Where(item => item.Kind == "caption").All(item => CaptionText(item.Text).Replace("\n", "").Replace("\r", "") == "ดี"),
                "Both translations must survive locally through successful and failed reconstruction.");
            var finalPixels = Pixels(rendered.Rendered);
            for (int y = 90; y < 210; y++)
                Require(finalPixels.AsSpan((y * width + 265) * 4, 20 * 4).SequenceEqual(source.AsSpan((y * width + 265) * 4, 20 * 4)),
                    "The pending Latin neighbor must retain every pixel after final rerender.");
            int probe = (88 * width + 290) * 4;
            Require(finalPixels[probe] == (mode == "deliver" ? clean[probe] : 255),
                "Final pixels must use delivered reconstruction or the product's terminal white fallback.");
            Require(rendered.Outcomes[1].CoverKind == (mode == "deliver" ? "inpainted" : "fallback-square"),
                "Final cover evidence must match the actual worker outcome.");
            SavePng(rendered.Rendered, Path.Combine(output, mode + ".png"));
            if (mode == "deliver")
            {
                var saved = fixtures.Select((region, index) => region with { CoverParts = completed[index].Cover.Parts.Select(part =>
                    new CoverPartFixture(Box.From(part.Core), Box.From(part.Lettering), part.Patch.GetType().Name,
                        null, part.CleaningMaskRef, part.Cleaning)).ToArray() }).ToArray();
                using var document = JsonDocument.Parse(response!);
                InpaintedArt.Clear();
                var restored = RestoreSavedRegions(saved, bitmap, input.SourceLanguage, document.RootElement);
                var rerender = Replay(fixture, frame, observedRegions: restored, reading: ocr.Reading);
                Require(rerender.RenderHash == rendered.RenderHash && restored[2].Cover.Parts[0].Patch is PatchState.Pending,
                    "Saved delivered patches and pending Latin must rerender pixel-identically.");
                Require(RestoreSavedRegions(saved, bitmap, input.SourceLanguage, null)[1].Cover.Parts[0].Patch
                    is PatchState.Missing { Reason: PatchFailure.ArtUnavailable }, "Absent saved patches remain explicitly unavailable.");
                bool rejected = false;
                try { RestoreSavedRegions(saved.Select((region, index) => index == 1 ? region with { RecognizedText = "別" } : region).ToArray(),
                    bitmap, input.SourceLanguage, document.RootElement); }
                catch (InvalidOperationException) { rejected = true; }
                Require(rejected, "Saved patches must not silently bind to changed recognized text.");
                rejected = false;
                try { RestoreSavedRegions(saved.Select((region, index) => index == 2 ? region with { RecognizedText = "未訳" } : region).ToArray(),
                    bitmap, input.SourceLanguage, document.RootElement); }
                catch (InvalidDataException) { rejected = true; }
                Require(rejected, "Pending translatable parts must not masquerade as final saved evidence.");
            }
            Console.WriteLine($"PASS reconstruction {mode}: requested={count}, accepted-skipped=1, protected-neighbor-pixels=2400, captions=2, probe={finalPixels[probe]}.");
        }
    }
}
