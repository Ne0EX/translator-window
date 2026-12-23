using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tsuzuki.Local;

internal static partial class Program
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ProcessingSequence(int SchemaVersion, ProcessingTrial[] Trials);
    /// <param name="Pass">"rescan" looks at the page a second time with its captions up, "held" draws nothing until the end, as
    /// while the page moves.</param>
    /// <param name="TurnFrom">The fixture of a page that is left for this one <paramref name="TurnAfterMs"/> after its pass began.</param>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ProcessingTrial(string FixturePath, string TrialClass, string? CaptureIdentity = null, string? Pass = null,
        string? TurnFrom = null, int TurnAfterMs = 0);

    private static SpatialOcr CreateProcessingOcr(string root) => new(Path.Combine(root, "models", "tessdata"),
        Path.Combine(root, ".venv", "Scripts", "python.exe"), Path.Combine(root, "local-ocr", "worker.py"),
        Path.Combine(root, "models", "comic-text-detector", "comictextdetector.onnx"), reading: _reading);

    private static LocalTranslator CreateProcessingTranslator(string root)
    {
        ValidateRecordingEnvironment();
        return new(Path.Combine(root, ".venv", "Scripts", "python.exe"),
        // REPLAY_WORKER swaps in a protocol-compatible worker (e.g. a QA-only API model) for one QA round.
        Environment.GetEnvironmentVariable("REPLAY_WORKER") ?? Path.Combine(root, "local-model", "worker.py"),
        // REPLAY_MODEL_DIR swaps the translation model for benchmarks (e.g. another GGUF) without touching models/.
        Environment.GetEnvironmentVariable("REPLAY_MODEL_DIR") ?? Path.Combine(root, "models", "hy-mt2"));
    }

    private static ProcessingInput ReadProcessingInput(string path)
    {
        var input = Read<ProcessingInput>(path);
        string[] stages = { "caption-complete", "caption-placement-failure", "unresolved-before-recognized-text",
            "detection-miss", "region-grouping-error", "recognition-error", "unreadable-region", "translation-failure" };
        Require(input.IntendedPassages is not null && input.IntendedPassages.All(passage =>
            passage is not null && stages.Contains(passage.ExpectedStage, StringComparer.Ordinal)),
            "Every intended passage needs a known expectedStage from frozen source expectations; missing/unknown oracles cannot be measured as quality failures.");
        return input;
    }

    private static string ViewPath(string manifest)
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(manifest))!, ReadProcessingInput(manifest).CapturedView));

    private static ProcessingTrial[] ReadProcessingSequence(string path)
    {
        var sequence = Read<ProcessingSequence>(path);
        Require(sequence.SchemaVersion == 1 && sequence.Trials is { Length: >= 2 },
            "Processing sequence requires schemaVersion 1, a warmup and subsequent trials.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Fixture(string name)
        {
            string fixture = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, name));
            Require(File.Exists(fixture), "Each processing trial must reference an existing frozen development fixture.");
            return fixture;
        }
        var trials = sequence.Trials.Select((trial, index) => {
            ArgumentNullException.ThrowIfNull(trial);
            Require(!string.IsNullOrWhiteSpace(trial.FixturePath), "Each trial needs a fixturePath.");
            Require(trial.Pass is null or "rescan" or "held", "A trial's pass is rescan, held or left out.");
            Require(trial.TurnFrom is null == (trial.TurnAfterMs <= 0), "A page turn needs both turnFrom and a positive turnAfterMs.");
            string fixture = Fixture(trial.FixturePath);
            bool revisit = !seen.Add(fixture);
            Require(index == 0 ? trial.TrialClass == "warmup"
                : trial.TrialClass == (revisit ? "cached-revisit" : "warm-uncached"),
                "Declare first trial warmup, new fixtures warm-uncached, and repeated fixtures cached-revisit.");
            return trial with { FixturePath = fixture, TurnFrom = trial.TurnFrom is null ? null : Fixture(trial.TurnFrom) };
        }).ToArray();
        Require(trials.All(trial => trial.TurnFrom is null || seen.Add(trial.TurnFrom)),
            "A page to leave must be read by no trial and left only once, or the translator already knows its text.");
        return trials;
    }

    private static void RunProcessingSequence(string[] args, string path, string root, string? diagnostics)
    {
        var trials = ReadProcessingSequence(path);
        StartProcessingMeasurement(args, path, root, sequence: true);
        _processingMeasurement!.Record("sequence-inputs", new {
            fixtures = trials.SelectMany(trial => new[] { trial.TurnFrom, trial.FixturePath }).OfType<string>().Distinct().Select(ProcessingFileIdentity).ToArray(),
            workerLifetime = "Same OCR/translation wrapper instances across trials; both see the app's made-up page before the trials; observed owner points, not assumed PID continuity.",
            ocrCache = "OCR reads each view anew; only the second look of a rescan is given the regions of the first. No OCR-result or live-caption cache reuse between trials.",
            translationCache = "The app's cache may serve previously completed matching keys; the event log says which passages were sent and when a worker started."
        });
        System.Drawing.Bitmap? previous = null;
        string? previousCapture = null;
        var chromeEvidence = new ScrollAlignment.ChromeEvidence();
        try
        {
            RunProcessingTrials(trials, root, _processingMeasurement,
                (ocr, translator) => {
                    // What the app does before Start, so the first trial is the first page of a session.
                    using var warmDeadline = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(5));
                    ocr.WarmAsync(warmDeadline.Token).GetAwaiter().GetResult();
                    Rehearsal.RunAsync(ocr, translator, "ja-comic", "th", overwrite: true, new CaptionStyleOptions(CaptionRole.Auto), warmDeadline.Token).GetAwaiter().GetResult();
                },
                (trial, index, ocr, translator) => {
                bool sameCapture = !string.IsNullOrWhiteSpace(trial.CaptureIdentity)
                    && trial.CaptureIdentity == previousCapture;
                if (!sameCapture) chromeEvidence = new ScrollAlignment.ChromeEvidence();
                RunProcessing(trial.FixturePath, root, diagnostics is null ? null : Path.Combine(diagnostics, $"trial-{index + 1:D2}"),
                    ocr, translator, sameCapture ? previous : null, chromeEvidence, trial);
                previous?.Dispose();
                previous = new System.Drawing.Bitmap(ViewPath(trial.FixturePath));
                previousCapture = trial.CaptureIdentity;
            });
        }
        finally { previous?.Dispose(); }
    }

    private sealed class UntranslatedException(int blocks) : Exception($"The translator gave up {blocks} blocks of the page; the event log says why.");

    // Shared boundary also supports a bounded model-free control: constructors start no workers.
    private static void RunProcessingTrials(ProcessingTrial[] trials, string root, ProcessingMeasurement measurement,
        Action<SpatialOcr, LocalTranslator> warm, Action<ProcessingTrial, int, SpatialOcr, LocalTranslator> run)
    {
        using var ocr = CreateProcessingOcr(root);
        using var translator = CreateProcessingTranslator(root);
        warm(ocr, translator);
        var failures = new List<Exception>();
        for (int index = 0; index < trials.Length; index++)
        {
            measurement.Trial = new { order = index + 1, trials[index].TrialClass, trials[index].FixturePath, trials[index].Pass,
                trials[index].TurnFrom, trials[index].TurnAfterMs,
                rendererLifetime = "fresh Replay window per trial", workerLifetime = "shared wrapper instances" };
            measurement.SampleCount++;
            measurement.ProcessingCompleted = false;
            measurement.NativeChildObserved = false;
            measurement.Begin("processing");
            string? failure = null;
            bool recoverable = false;
            try { LogTrial(index + 1, trials[index].TrialClass, () => run(trials[index], index, ocr, translator)); }
            catch (UntranslatedException error) { failure = error.ToString(); failures.Add(error); recoverable = true; }
            catch (Exception error) { failure = error.ToString(); failures.Add(error); }
            finally {
                measurement.End("processing", failure is null);
                measurement.Record("trial-end", new { succeeded = failure is null, processingCompleted = measurement.ProcessingCompleted,
                    recoverable, failureCode = recoverable ? "untranslated" : null, failure });
            }
            // A passage that could not be translated fails its page only; other incomplete processing still stops the sequence.
            if (failure is not null && !measurement.ProcessingCompleted && !recoverable) break;
        }
        measurement.Record("sequence-end", new { attemptedTrials = measurement.SampleCount, declaredTrials = trials.Length,
            unattemptedTrials = trials.Length - measurement.SampleCount });
        if (failures.Count > 0) throw new AggregateException("Processing sequence retained failed trials.", failures);
    }

    // The event log never says what was read, so the fixture path stays out of it.
    private static void LogTrial(int order, string trialClass, Action run)
    {
        EventLog.Write("app", "trial.start", new { order, trialClass }, scope: new(0, 0));
        bool succeeded = false;
        try { run(); succeeded = true; }
        finally { EventLog.Write("app", "trial.end", new { succeeded }, scope: new(0, 0)); }
    }

    private static void VerifyProcessingSequence()
    {
        string folder = Path.Combine(Path.GetTempPath(), "replay-sequence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var saved = _processingMeasurement;
        try
        {
            var frame = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, new byte[4], 4);
            var kept = new ReplayCase("kept", "test", 1, 1, 96, 1, "ja", "th", "test",
                new[] { new RegionFixture("latin", new Box(0, 0, 1, 1), "Latin", "", LatinDisposition: "latin-kept") },
                Array.Empty<ContainerFixture>(), Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>());
            var keptResult = new ReplayResult(Array.Empty<SceneItem>(), "", frame, Array.Empty<CaptionOutcome>());
            Verify(kept, keptResult);
            bool keptCoverRejected = false;
            try { Verify(kept, keptResult with { Items = new[] { new SceneItem("cover", "latin", new Box(0, 0, 1, 1),
                null, Array.Empty<string>(), "", "", 12, "", "", null) } }); }
            catch (InvalidOperationException) { keptCoverRejected = true; }
            Require(keptCoverRejected, "A kept Latin region must reject a source cover.");
            string coverPath = Path.Combine(folder, "new-cover-trial", "view.cover-only.png");
            SavePng(frame, coverPath);
            Require(File.ReadAllBytes(coverPath).Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
                "Cover-only export must write a PNG to a fresh trial diagnostics directory.");
            string traceDirectory = Path.Combine(folder, "new-trial");
            WritePlacementTrace(traceDirectory, "view.placement-trace.txt", new[] { "placement" });
            Require(File.ReadAllText(Path.Combine(traceDirectory, "view.placement-trace.txt")).Trim() == "placement",
                "Placement trace must create a fresh trial diagnostics directory and retain its contents.");
            File.Delete(Path.Combine(traceDirectory, "view.placement-trace.txt"));
            Directory.Delete(traceDirectory);
            string first = Path.Combine(folder, "first.json"), second = Path.Combine(folder, "second.json");
            File.WriteAllText(first, "{}"); File.WriteAllText(second, "{}");
            string manifest = Path.Combine(folder, "sequence.json");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new ProcessingSequence(1, new[] {
                new ProcessingTrial("first.json", "warmup"), new ProcessingTrial("second.json", "warm-uncached"),
                new ProcessingTrial("first.json", "cached-revisit"), new ProcessingTrial("second.json", "cached-revisit") }), _jsonOptions));
            var trials = ReadProcessingSequence(manifest);
            foreach (Exception failure in new Exception[] { new UntranslatedException(1),
                new InvalidOperationException("fatal worker"), new OperationCanceledException("canceled") })
            {
                var control = new ProcessingMeasurement(new { mode = "recovery-control" }, folder) { IsSequence = true, SampleCount = 0 };
                int attempted = 0;
                try {
                    RunProcessingTrials(trials.Take(3).ToArray(), folder, control, (_, _) => { }, (_, index, _, _) => {
                        attempted++;
                        if (index == 1) throw failure;
                        control.End("processing", true);
                    });
                    throw new InvalidOperationException("Sequence must retain its failure.");
                } catch (AggregateException error) { Require(error.InnerExceptions.Single() == failure, "Original failure must be retained."); }
                Require(attempted == (failure is UntranslatedException ? 3 : 2),
                    "Only a passage without its translation may let the sequence go on after incomplete processing.");
                string controlReport = Path.Combine(folder, "control.json");
                control.Write(controlReport, failure.Message);
                using var controlJson = JsonDocument.Parse(File.ReadAllText(controlReport));
                var failedTrial = controlJson.RootElement.GetProperty("events").EnumerateArray()
                    .Where(item => item.GetProperty("stage").GetString() == "trial-end").ElementAt(1).GetProperty("data");
                Require(!failedTrial.GetProperty("succeeded").GetBoolean()
                    && failedTrial.GetProperty("recoverable").GetBoolean() == (failure is UntranslatedException),
                    "A page without one of its translations must remain a failed trial in the report.");
            }
            var measurement = new ProcessingMeasurement(new { mode = "sequence-self-check" }, folder) { IsSequence = true, SampleCount = 0 };
            SpatialOcr? firstOcr = null; LocalTranslator? firstTranslator = null;
            int calls = 0, warmCalls = 0;
            EventLog.Open(Path.Combine(folder, "log"));
            string log = EventLog.FilePath ?? throw new InvalidOperationException("This check needs the event log; unset " + EventLog.Switch + ".");
            try {
                RunProcessingTrials(trials, folder, measurement, (ocr, _) => {
                    warmCalls++;
                    firstOcr = ocr;
                }, (_, index, ocr, translator) => {
                    firstOcr ??= ocr; firstTranslator ??= translator;
                    Require(ReferenceEquals(ocr, firstOcr) && ReferenceEquals(translator, firstTranslator), "Sequence must retain the same worker wrappers.");
                    calls++;
                    measurement.TranslationRequest(new[] { index == 1 ? "second" : "first" }, new[] { "" }, "ja-comic", "th");
                    if (index == 2) throw new OperationCanceledException("intentional canceled trial");
                    measurement.TranslationCompleted();
                    measurement.End("processing", true);
                    if (index == 0) throw new InvalidOperationException("intentional post-processing assertion");
                });
            } catch (AggregateException) { }
            EventLog.Close();
            Require(File.ReadLines(log).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                .Where(item => item.GetProperty("ev").GetString()!.StartsWith("trial.", StringComparison.Ordinal))
                .Select(item => $"{item.GetProperty("ev")} {item.GetProperty("gen")}/{item.GetProperty("pass")} {item.GetProperty("data").GetRawText()}")
                .SequenceEqual(new[] {
                    """trial.start 0/0 {"order":1,"trialClass":"warmup"}""", """trial.end 0/0 {"succeeded":false}""",
                    """trial.start 0/0 {"order":2,"trialClass":"warm-uncached"}""", """trial.end 0/0 {"succeeded":true}""",
                    """trial.start 0/0 {"order":3,"trialClass":"cached-revisit"}""", """trial.end 0/0 {"succeeded":false}""" }),
                "The event log must frame each attempted trial with its order, class and outcome, and nothing else.");
            string report = Path.Combine(folder, "report.json"); measurement.Write(report, "intentional retained failures");
            using var document = JsonDocument.Parse(File.ReadAllText(report));
            var events = document.RootElement.GetProperty("events").EnumerateArray().ToArray();
            var ended = events.Where(item => item.GetProperty("stage").GetString() == "trial-end").ToArray();
            var cache = events.Where(item => item.GetProperty("stage").GetString() == "translation-cache-condition").ToArray();
            Require(cache[0].GetProperty("data").GetProperty("previouslyCompletedDistinctKeys").GetInt32() == 0
                && cache[1].GetProperty("data").GetProperty("previouslyCompletedDistinctKeys").GetInt32() == 0
                && cache[2].GetProperty("data").GetProperty("previouslyCompletedDistinctKeys").GetInt32() == 1
                && cache[2].GetProperty("data").GetProperty("cacheHits").ValueKind == JsonValueKind.Null,
                "Completed request-key history must distinguish new/revisited keys without fabricating cache-hit telemetry.");
            Require(warmCalls == 1 && calls == 3 && ended.Length == 3 && ended[0].GetProperty("data").GetProperty("processingCompleted").GetBoolean()
                && !ended[0].GetProperty("data").GetProperty("succeeded").GetBoolean()
                && !ended[2].GetProperty("data").GetProperty("processingCompleted").GetBoolean()
                && ended.Select(item => item.GetProperty("trial").GetProperty("trialClass").GetString())
                    .SequenceEqual(new[] { "warmup", "warm-uncached", "cached-revisit" })
                && events.Single(item => item.GetProperty("stage").GetString() == "sequence-end").GetProperty("data").GetProperty("unattemptedTrials").GetInt32() == 1
                && !document.RootElement.GetProperty("succeeded").GetBoolean(),
                "Sequence must preserve ordered classes, completed-phase assertion failures and canceled trial evidence.");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new ProcessingSequence(1, new[] {
                new ProcessingTrial("first.json", "warmup"), new ProcessingTrial("first.json", "warm-uncached") }), _jsonOptions));
            bool rejected = false;
            try { ReadProcessingSequence(manifest); } catch (InvalidOperationException) { rejected = true; }
            Require(rejected, "A revisit must not be relabeled as warm-uncached.");
            foreach (string name in new[] { "third.json", "left.json" }) File.WriteAllText(Path.Combine(folder, name), "{}");
            string Sequence(params ProcessingTrial[] added)
                => JsonSerializer.Serialize(new ProcessingSequence(1, added.Prepend(new("first.json", "warmup")).ToArray()), _jsonOptions);
            bool Accepts(string json)
            {
                File.WriteAllText(manifest, json);
                try { return ReadProcessingSequence(manifest)[1].TurnFrom is not { } from || Path.IsPathRooted(from); }
                catch (Exception error) when (error is InvalidOperationException or JsonException) { return false; }
            }
            ProcessingTrial rescan = new("second.json", "warm-uncached", Pass: "rescan"), turn = new("second.json", "warm-uncached", TurnFrom: "left.json", TurnAfterMs: 500),
                third = new("third.json", "warm-uncached");
            foreach (var (valid, json) in new[] { (true, Sequence(rescan)), (true, Sequence(turn)), (false, Sequence(rescan with { Pass = "again" })),
                (false, Sequence(turn with { TurnAfterMs = 0 })), (false, Sequence(turn with { TurnFrom = "missing.json" })),
                // The page to leave is read before the turn, by it, after it, or it is left twice.
                (false, Sequence(turn with { TurnFrom = "first.json" })), (false, Sequence(turn with { TurnFrom = "second.json" })),
                (false, Sequence(turn with { TurnFrom = "third.json" }, third)), (false, Sequence(turn, turn with { FixturePath = "third.json" })),
                (false, Sequence(rescan).Replace("\"pass\"", "\"pas\": null, \"pass\"")), (false, Sequence(rescan).Replace("\"trials\"", "\"trial\": null, \"trials\"")) })
                Require(Accepts(json) == valid, $"This sequence must be {(valid ? "accepted" : "rejected")}: {json}");
            File.WriteAllText(first, "{\"intendedPassages\":[{\"id\":\"oracle\",\"sourceText\":\"independent\"}]}");
            rejected = false;
            try { ReadProcessingInput(first); } catch (InvalidOperationException) { rejected = true; }
            Require(rejected, "Missing expectedStage must reject before worker processing.");
            Console.WriteLine("PASS processing sequence: shared lazy worker lifetime, ordered classes, retained assertion/cancellation failures and invalid revisit label; no models.");
        }
        finally { EventLog.Close(); _processingMeasurement = saved; Directory.Delete(folder, recursive: true); }
    }
}
