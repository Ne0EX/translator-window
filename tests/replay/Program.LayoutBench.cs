using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static partial class Program
{
    private sealed record CaptionDigest(string? RegionId, double FontSize, string[] Lines);
    private sealed record LayoutSample(string Id, double[] Milliseconds, double MedianMilliseconds,
        CaptionDigest[] Captions, string Digest, bool MatchesSavedCaptions, SubtitleOverlay.LayoutWork Work, string?[] Lost, string?[] Gained);

    private static (string?[] Lost, string?[] Gained) LayoutCoverage(CaptionDigest[] saved, CaptionDigest[] captions)
    {
        var before = saved.Select(caption => caption.RegionId).ToHashSet();
        var placed = captions.Select(caption => caption.RegionId).ToHashSet();
        return (before.Except(placed).Order(StringComparer.Ordinal).ToArray(),
            placed.Except(before).Order(StringComparer.Ordinal).ToArray());
    }

    private static void CheckLayoutCoverage()
    {
        CaptionDigest[] saved = [new("a", 18, ["text"])];
        var gain = LayoutCoverage(saved, [saved[0], new("b", 18, ["new"])]);
        var loss = LayoutCoverage(saved, []);
        var swap = LayoutCoverage(saved, [new("b", 18, ["new"])]);
        Require(gain.Lost.Length == 0 && gain.Gained.SequenceEqual(new[] { "b" })
            && loss.Lost.SequenceEqual(new[] { "a" }) && swap.Lost.SequenceEqual(new[] { "a" })
            && swap.Gained.SequenceEqual(new[] { "b" }), "Coverage distinguishes gains, losses and equal-count replacements.");
        Require(JsonSerializer.Serialize(saved) != JsonSerializer.Serialize(new[] { saved[0] with { FontSize = 19 } })
            && JsonSerializer.Serialize(saved) != JsonSerializer.Serialize(new[] { saved[0] with { Lines = ["changed"] } }),
            "The deterministic digest includes size and text, not just region IDs.");
    }

    // Saved exports omit canonical translations and patch bytes. Freeze each published lobe's text;
    // delivered patches remain unavailable. This measures placement, not distribution or inpainting.
    private static void RunLayoutBench(string[] args, string savedViews)
    {
        string sceneRoot = Value(args, "--layout-scenes") ?? throw new ArgumentException("--layout-scenes is required.");
        string reportPath = Value(args, "--layout-report") ?? throw new ArgumentException("--layout-report is required.");
        int samples = int.Parse(Value(args, "--layout-samples") ?? "3");
        Require(samples is >= 1 and <= 20, "Use 1..20 layout samples.");
        var scenes = Directory.GetFiles(sceneRoot, "scene.json", SearchOption.AllDirectories)
            .Select(path => (Path: path, Scene: Read<ProcessingInput>(path))).ToDictionary(item => item.Scene.Id);
        var paths = Directory.GetFiles(savedViews, "*.json", SearchOption.AllDirectories).Where(path => {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var view = document.RootElement;
            return view.ValueKind == JsonValueKind.Object && view.TryGetProperty("capturedViewEvidence", out var image)
                && image.ValueKind == JsonValueKind.String && view.TryGetProperty("regions", out _)
                && view.TryGetProperty("captions", out _);
        }).Order().ToArray();
        Require(paths.Length > 0, "No saved views found.");
        CheckLayoutCoverage();
        var results = new List<LayoutSample>();
        var coverageFailures = new List<string>();
        var assembly = AssemblyIdentity(typeof(SubtitleOverlay).Assembly);
        string commit = Commit();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        void WriteReport(bool succeeded, string? failure) => File.WriteAllText(reportPath, JsonSerializer.Serialize(new {
            schemaVersion = 1, commit, assembly, reading = _reading,
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            inputs = paths.Select(ProcessingFileIdentity), samples, warmupsPerView = 1, profilesPerView = 1,
            limitations = "Fixed published lobe text; no canonical redistribution or saved inpainting patches. New overlay per iteration; no raster export. Cleanup and profiling outside timing.",
            views = results, coverageFailures, qualityAssessmentRequired = results.Any(view => view.Gained.Length > 0), succeeded, failure
        }, _jsonOptions));
        WriteReport(false, "Incomplete benchmark");
        foreach (string path in paths)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var root = json.RootElement;
            string id = root.GetProperty("id").GetString()!;
            var scene = scenes[id].Scene;
            var saved = root.GetProperty("captions").Deserialize<SceneItem[]>(_jsonOptions)!;
            var regions = root.GetProperty("regions").Deserialize<RegionFixture[]>(_jsonOptions)!;
            regions = regions.Select(region => TextRegion.ClassifySourceText(region.RecognizedText, scene.SourceLanguage) == SourceTextDisposition.LatinKept
                ? region with { Translation = "" } : string.IsNullOrWhiteSpace(region.Translation)
                ? region with { Translation = CaptionText(saved.SingleOrDefault(item => item.Kind == "caption" && item.RegionId == region.Id)?.Text)
                    .Replace("\r", "").Replace("\n", "") } : region).ToArray();
            string image = Path.Combine(Path.GetDirectoryName(path)!, root.GetProperty("capturedViewEvidence").GetString()!);
            var decoded = new FormatConvertedBitmap(new BitmapImage(new Uri(Path.GetFullPath(image))), PixelFormats.Bgra32, null, 0);
            var frame = BitmapSource.Create(decoded.PixelWidth, decoded.PixelHeight, scene.Dpi, scene.Dpi,
                PixelFormats.Bgra32, null, Pixels(decoded), decoded.PixelWidth * 4);
            frame.Freeze();
            Require(root.GetProperty("dpi").GetDouble() == scene.Dpi, "Saved view and scene DPI differ.");
            var observed = TextRegion.ClassifySourceText(regions.Select(region => new TextRegion(region.RecognizedText, region.Bounds.Drawing,
                region.PassageId, region.PassageOrder, region.PassageCount, region.TextCompleteness, region.ContainerCompleteness,
                region.MembershipEvidence, region.MembershipConfidence, region.SourceAssociationId, region.SourceEvidenceBounds?.Drawing) {
                Cover = new RegionCover((region.CoverParts ?? Array.Empty<CoverPartFixture>()).Select(part => new CoverPart(
                    part.Core.Drawing, part.Lettering.Drawing, part.PatchState switch {
                        "NotNeeded" => (PatchState)new PatchState.NotNeeded(),
                        "Missing" => new PatchState.Missing(Enum.Parse<PatchFailure>(part.Failure!)),
                        "Delivered" => new PatchState.Missing(PatchFailure.ArtUnavailable),
                        _ => throw new InvalidDataException("A saved final view must have completed patch states.")
                    })).ToArray())
            }).ToArray(), scene.SourceLanguage).ToArray();
            regions = regions.Select((region, index) => region with {
                PassageId = observed[index].PassageId, PassageOrder = observed[index].PassageOrder,
                PassageCount = observed[index].PassageCount, MembershipEvidence = observed[index].MembershipEvidence,
                LatinDisposition = observed[index].LatinDisposition
            }).ToArray();
            var fixture = new ReplayCase(id, "saved-layout", frame.PixelWidth, frame.PixelHeight, scene.Dpi, scene.Zoom,
                scene.SourceLanguage, scene.TargetLanguage, "local-capture", regions, Array.Empty<ContainerFixture>(),
                scene.ProtectedArtwork, scene.IntendedPassages, AutoStyle: scene.AutoStyle);
            CaptionDigest[] Digest(IEnumerable<SceneItem> items) => items.Where(item => item.Kind == "caption")
                .OrderBy(item => item.RegionId, StringComparer.Ordinal).Select(item => new CaptionDigest(item.RegionId, item.FontSize, item.Lines)).ToArray();
            string Encode(CaptionDigest[] captions) => JsonSerializer.Serialize(captions, _jsonOptions);
            string? expected = null;
            CaptionDigest[] captions = Array.Empty<CaptionDigest>();
            string?[] lost = [], gained = [];
            var elapsed = new List<double>();
            var work = new SubtitleOverlay.LayoutWork();
            try
            {
                // Each iteration owns a new overlay: warm code/fonts, never a repeated-frame layout-cache hit.
                for (int iteration = -1; iteration <= samples; iteration++)
                {
                    // Closed WPF windows release native resources on the dispatcher; keep long batches bounded.
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { },
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    SubtitleOverlay.MeasuredWork = iteration == samples ? work = new() : null;
                    double milliseconds = 0;
                    var result = Replay(fixture, frame, observedRegions: observed, layoutMeasured: value => milliseconds = value);
                    captions = Digest(result.Items);
                    string digest = Encode(captions);
                    Require(expected is null || expected == digest, id + ": caption digest changed between iterations.");
                    expected = digest;
                    (lost, gained) = LayoutCoverage(Digest(saved), captions);
                    if (iteration >= 0 && iteration < samples) elapsed.Add(milliseconds);
                }
            }
            finally { SubtitleOverlay.MeasuredWork = null; }
            if (Value(args, "--diagnostics") is { } diagnostics)
            {
                var trace = new List<string>();
                WriteDiagnostics(diagnostics, fixture, frame, Replay(fixture, frame, observedRegions: observed,
                    placementTrace: trace.Add), "saved-layout");
                File.WriteAllLines(Path.Combine(diagnostics, id + ".placement-trace.txt"), trace);
            }
            var ordered = elapsed.Order().ToArray();
            double median = (ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2;
            bool matches = expected == Encode(Digest(saved));
            results.Add(new(id, elapsed.ToArray(), median, captions,
                Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(expected!))), matches, work, lost, gained));
            if (lost.Length > 0) coverageFailures.Add($"{id}: lost [{string.Join(",", lost)}]");
            WriteReport(false, "Incomplete benchmark");
            Console.WriteLine($"LAYOUT {id}: {median:F2} ms; saved digest {(matches ? "same" : "differs")}; fits={work.CandidateFits}, pixels={work.BackgroundPixels}, wraps={work.WrapCalls}, thai={work.ThaiWordCalls}");
        }
        string? failure = coverageFailures.Count == 0 ? null : string.Join("; ", coverageFailures);
        foreach (string option in new[] { "--layout-baseline", "--layout-expect" })
            if (Value(args, option) is { } comparison)
            {
                using var baseline = JsonDocument.Parse(File.ReadAllText(comparison));
                var before = baseline.RootElement.GetProperty("views").Deserialize<LayoutSample[]>(_jsonOptions)!.ToDictionary(view => view.Id);
                Require(before.Count == results.Count, "Layout comparisons must contain the same views.");
                foreach (var view in results)
                    if (option == "--layout-expect" ? view.Digest != before[view.Id].Digest
                        : view.MedianMilliseconds > before[view.Id].MedianMilliseconds * 1.2)
                        failure = (failure ?? "") + $"{view.Id} failed {option}; ";
            }
        WriteReport(failure is null, failure);
        Require(failure is null, failure ?? "");
    }
}
