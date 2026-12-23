using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tsuzuki.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private sealed record CleaningReplayInput(int SchemaVersion, CleaningReplayView[] Views);
    private sealed record CleaningReplayView(string ScenePath, string SavedView, string SourceSha256, string SavedSha256);

    // QA boundary: only the recorded recognized text/cores enter translation. The adapter
    // refreshes segmentation/ownership, never recognition, and otherwise uses worker.main.
    private static void RunCleaningReplay(string[] args, string manifestPath)
    {
        string root = Path.GetFullPath(Value(args, "--root") ?? Directory.GetCurrentDirectory());
        string output = Path.GetFullPath(Value(args, "--diagnostics") ?? throw new ArgumentException("--diagnostics is required."));
        string report = Path.GetFullPath(Value(args, "--processing-report") ?? throw new ArgumentException("--processing-report is required."));
        string adapter = Path.GetFullPath(Value(args, "--cleaning-worker") ?? throw new ArgumentException("--cleaning-worker is required."));
        Require(_reading is { Inpainting: true, AutoStyling: true }, "Frozen cleaning replay requires --reading best.");
        Require(!args.Contains("--processing-progressive"), "--cleaning-replay starts from frozen text and runs step by step only; leave out --processing-progressive.");
        Require(File.Exists(adapter), "Frozen cleaning adapter is missing.");
        var manifest = Read<CleaningReplayInput>(manifestPath);
        Require(manifest.SchemaVersion == 1 && manifest.Views is { Length: > 0 }, "Frozen cleaning manifest needs views.");
        Require(!Directory.Exists(output) || !Directory.EnumerateFileSystemEntries(output).Any(), "Use an empty diagnostics directory.");
        Directory.CreateDirectory(output);
        string? failure = null;
        string? oldProductRoot = Environment.GetEnvironmentVariable("T19_CLEANING_PRODUCT_ROOT");
        Environment.SetEnvironmentVariable("T19_CLEANING_PRODUCT_ROOT", root);
        try
        {
            StartProcessingMeasurement(args, manifestPath, root, sequence: true);
            _processingMeasurement!.Record("frozen-cleaning-contract", new {
                adapter = ProcessingFileIdentity(adapter),
                recognition = "Frozen saved text/cores; source recognition is disabled. WarmAsync recognizer call uses a blank64 image only.",
                ownership = "Actual source segmentation and production ownership on frozen regions; fresh detections discarded.",
                translation = "Real canonical translator on frozen source text; shared worker wrappers across views.",
                comparison = "Frozen OCR cleaning replay: source recognition time excluded; total is not directly comparable to full fresh-OCR baseline.",
                diagnostics = "Raw worker JSON is buffered until measured processing ends. Cover-only raster/file export remains inside replay-call."
            });
            using var ocr = new SpatialOcr(Path.Combine(root, "models", "tessdata"),
                Path.Combine(root, ".venv", "Scripts", "python.exe"), adapter,
                Path.Combine(root, "models", "comic-text-detector", "comictextdetector.onnx"), reading: _reading);
            using var translator = CreateProcessingTranslator(root);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            _processingMeasurement.Begin("full-stack-warmup");
            ocr.WarmAsync(cancellation.Token).GetAwaiter().GetResult();
            // A real short translation establishes translator/native-server residency. It is
            // explicitly outside view timings and does not change any saved recognized text.
            translator.TranslateCanonicalAsync(new(System.Collections.Immutable.ImmutableArray.Create("\u3053\u3093\u306b\u3061\u306f"), "independent"),
                "ja-comic", "th", cancellation.Token).GetAwaiter().GetResult();
            _processingMeasurement.End("full-stack-warmup", true);
            _processingMeasurement.Inventory("full-stack-warmup-ready");
            foreach (var view in manifest.Views)
            {
                _processingMeasurement.SampleCount++;
                _processingMeasurement.Trial = new { order = _processingMeasurement.SampleCount, view.ScenePath, view.SavedView, trialClass = "frozen-ocr-warm" };
                LogTrial(_processingMeasurement.SampleCount, "frozen-ocr-warm", () => RunFrozenCleaningView(view, root, output, ocr, translator, cancellation.Token));
            }
        }
        catch (Exception error) { failure = error.ToString(); throw; }
        finally
        {
            Environment.SetEnvironmentVariable("T19_CLEANING_PRODUCT_ROOT", oldProductRoot);
            _processingMeasurement?.Write(report, failure);
        }
    }

    private static void RunFrozenCleaningView(CleaningReplayView view, string root, string output,
        SpatialOcr ocr, LocalTranslator translator, CancellationToken token)
    {
        string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        Require(Hash(view.SavedView).Equals(view.SavedSha256, StringComparison.OrdinalIgnoreCase), "Frozen saved OCR changed.");
        var input = ReadProcessingInput(view.ScenePath);
        string source = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(view.ScenePath))!, input.CapturedView));
        Require(Hash(source).Equals(view.SourceSha256, StringComparison.OrdinalIgnoreCase), "Frozen source image changed.");
        using var saved = JsonDocument.Parse(File.ReadAllText(view.SavedView));
        Require(saved.RootElement.GetProperty("dpi").GetDouble() == input.Dpi, "Frozen view/scene DPI differ.");
        var fixtures = saved.RootElement.GetProperty("regions").Deserialize<RegionFixture[]>(_jsonOptions)!;
        Require(fixtures.Length > 0 && fixtures.All(region => !string.IsNullOrWhiteSpace(region.RecognizedText)),
            "Frozen cleaning replay needs nonempty saved text; do not invent recognition for unreadable regions.");
        var frozen = TextRegion.ClassifySourceText(fixtures.Select(region => new TextRegion(region.RecognizedText,
            region.Bounds.Drawing, region.PassageId, region.PassageOrder, region.PassageCount,
            region.TextCompleteness, region.ContainerCompleteness, region.MembershipEvidence, region.MembershipConfidence,
            region.SourceAssociationId, region.SourceEvidenceBounds?.Drawing)).ToArray(), input.SourceLanguage).ToArray();
        Require(fixtures.All(region => (region.CoverParts?.Length ?? 0) <= 1), "Frozen replay must not silently split a saved region.");
        using var bitmap = new Drawing.Bitmap(source);
        var frame = ToBitmapSource(bitmap);
        var responses = new List<string>();
        ocr.CleaningDiagnostics = response => {
            if (responses.Count >= 4 || response.Length > 96 * 1024 * 1024) throw new InvalidDataException("Cleaning diagnostics exceed the bounded replay sink.");
            responses.Add(response);
        };
        _processingMeasurement!.Record("frozen-source-input", new { input.Id,
            source = ProcessingFileIdentity(source), saved = ProcessingFileIdentity(view.SavedView),
            regions = frozen.Select((region, index) => new { id = fixtures[index].Id, region.Text, bounds = Box.From(region.Bounds), region.LatinDisposition }).ToArray() });
        _processingMeasurement.Begin("processing");
        try
        {
            _processingMeasurement.Begin("source-ownership-call");
            // English transport avoids C#'s secondary Japanese vertical-OCR recovery. The
            // adapter permits only known text, and the original source classification follows.
            var measured = ocr.RecognizeTextFrameAsync(bitmap, "en-comic", token, frozen).GetAwaiter().GetResult().Regions;
            RequireFrozenCleaningIdentity(frozen, measured);
            var regions = TextRegion.ClassifySourceText(measured, input.SourceLanguage);
            _processingMeasurement.End("source-ownership-call", true);
            _processingMeasurement.Begin("translation-call");
            var canonical = translator.TranslatePassagesAsync(regions, input.SourceLanguage, input.TargetLanguage, token)
                .GetAwaiter().GetResult().Select(passage => ThaiPassageDistribution.Lobes(passage)).ToArray();
            _processingMeasurement.End("translation-call", true);
            var translations = new string[regions.Count]; Array.Fill(translations, "");
            foreach (var passage in canonical.Where(passage => passage.Translation.Source.Blocks.Length == 1))
                translations[passage.RegionIndices[0]] = passage.Translation.Text;
            _processingMeasurement.Begin("inpaint-call");
            regions = ocr.InpaintFrameAsync(bitmap, regions, token).GetAwaiter().GetResult();
            RequireFrozenCleaningIdentity(frozen, regions);
            _processingMeasurement.End("inpaint-call", true);
            var updated = regions.Select((region, index) => fixtures[index] with {
                Translation = translations[index], PassageId = region.PassageId, PassageOrder = region.PassageOrder,
                PassageCount = region.PassageCount, MembershipEvidence = region.MembershipEvidence,
                MembershipConfidence = region.MembershipConfidence, LatinDisposition = region.LatinDisposition,
                CoverParts = region.Cover.Parts.Select(part => new CoverPartFixture(Box.From(part.Core), Box.From(part.Lettering),
                    part.Patch.GetType().Name, part.Patch is PatchState.Missing missing ? missing.Reason.ToString() : null,
                    part.CleaningMaskRef, part.Cleaning)).ToArray()
            }).ToArray();
            var fixture = new ReplayCase(input.Id, "frozen-ocr-cleaning", bitmap.Width, bitmap.Height, input.Dpi, input.Zoom,
                input.SourceLanguage, input.TargetLanguage, "local-capture", updated, Array.Empty<ContainerFixture>(),
                input.ProtectedArtwork, input.IntendedPassages.Select(passage => passage.RegionId is not null ? passage : passage with {
                    RegionId = updated.FirstOrDefault(region => SameSourceText(region.RecognizedText, passage.SourceText))?.Id
                }).ToArray(), AutoStyle: input.AutoStyle);
            var trace = new List<string>();
            _coverOnlyPath = Path.Combine(output, input.Id + ".cover-only.png");
            _processingMeasurement.Begin("replay-call");
            var result = Replay(fixture, frame, canonical: canonical, observedRegions: regions, placementTrace: trace.Add);
            _processingMeasurement.End("replay-call", true);
            _processingMeasurement.End("processing", true);
            WriteDiagnostics(output, fixture, frame, result, "frozen-ocr-cleaning");
            File.WriteAllLines(Path.Combine(output, input.Id + ".placement-trace.txt"), trace);
            Require(result.Items.Count(item => item.Kind == "caption") == regions.Count(region => !region.KeepOriginal),
                input.Id + ": a frozen translatable region did not reach a caption.");
            Require(responses.Count == 1, "Expected exactly one final deferred-cleaning response per frozen view.");
            var kept = regions.Select((region, index) => (region, index)).Where(item => item.region.KeepOriginal)
                .Select(item => fixtures[item.index].Id).ToHashSet();
            Require(result.Items.All(item => item.RegionId is null || !kept.Contains(item.RegionId)),
                "A kept frozen region received a cover, caption or association badge.");
            var joined = canonical.Where(passage => passage.RegionIndices.Length > 1).ToArray();
            string Squash(string text) => string.Concat(text.Where(character => !char.IsWhiteSpace(character)
                && !char.IsPunctuation(character) && character is not ('~' or '\u301c' or '\uff65')));
            foreach (var passage in joined)
            {
                var pieces = passage.RegionIndices.Select(index => result.Items.SingleOrDefault(item =>
                    item.Kind == "caption" && item.RegionId == fixtures[index].Id)).ToArray();
                Require(pieces.All(piece => piece is not null && piece.FontSize >= 12), "Frozen joined passage lost a readable caption.");
                Require(Squash(string.Concat(pieces.Select(piece => CaptionText(piece!.Text))))
                    == Squash(ThaiPassageDistribution.LayoutText(passage.Translation.Text)), "Frozen joined passage translation changed at placement.");
            }
            var joinedIds = joined.SelectMany(passage => passage.RegionIndices).Select(index => fixtures[index].Id).ToHashSet();
            // Existing frozen scene expectations remain authoritative and unmodified. The
            // per-region caption checks do not apply to intentionally kept/joined regions.
            Verify(fixture with { Regions = fixture.Regions.Where(region => !kept.Contains(region.Id) && !joinedIds.Contains(region.Id)).ToArray() }, result);
            Console.WriteLine($"PASS frozen OCR cleaning: {input.Id}, {regions.Count} regions; source text/cores unchanged.");
        }
        finally
        {
            _coverOnlyPath = null; ocr.CleaningDiagnostics = null;
            _processingMeasurement.End("processing", false);
            for (int index = 0; index < responses.Count; index++)
                File.WriteAllText(Path.Combine(output, input.Id + (responses.Count == 1 ? "" : "." + index) + ".cleaning-worker.json"), responses[index]);
        }
    }

    private static void RequireFrozenCleaningIdentity(IReadOnlyList<TextRegion> frozen, IReadOnlyList<TextRegion> actual)
    {
        Require(frozen.Count == actual.Count, "Frozen cleaning changed the source region count.");
        for (int index = 0; index < frozen.Count; index++)
            Require(frozen[index].Text == actual[index].Text && frozen[index].Bounds == actual[index].Bounds,
                "Frozen cleaning changed recognized text, order or source bounds.");
    }

    private static void VerifyFrozenCleaningIdentity()
    {
        var region = new TextRegion("\u6587\u5b57", new Drawing.Rectangle(4, 6, 20, 30));
        RequireFrozenCleaningIdentity(new[] { region }, new[] { region with { } });
        foreach (var bad in new[] { Array.Empty<TextRegion>(), new[] { region with { Text = "\u5225" } },
            new[] { region with { Bounds = new Drawing.Rectangle(5, 6, 20, 30) } } })
        {
            bool rejected = false;
            try { RequireFrozenCleaningIdentity(new[] { region }, bad); } catch (InvalidOperationException) { rejected = true; }
            Require(rejected, "Frozen replay must reject changed count/text/coordinates literally.");
        }
        Console.WriteLine("PASS frozen cleaning identity: literal count, recognized text and coordinate guards.");
    }
}
