using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Translumo.Local;

internal static partial class Program
{
    private static string? RecordingMode => Environment.GetEnvironmentVariable("REPLAY_RECORDING_MODE");

    private static void ValidateRecordingEnvironment()
    {
        bool wrapper = Path.GetFileName(Environment.GetEnvironmentVariable("REPLAY_WORKER")) == "recorded-translation-worker.py";
        Require(wrapper == (RecordingMode is not null), "Recorded worker and REPLAY_RECORDING_MODE must be configured together.");
        if (!wrapper) return;
        Require(RecordingMode is "record" or "replay", "REPLAY_RECORDING_MODE must be record or replay.");
        Require(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("REPLAY_RECORDING_STORE")), "Recording requires an explicit private store path.");
    }

    private static object RecordingRuntime() => new {
        kind = RecordingMode == "replay" ? "recorded" : RecordingMode == "record" ? "recording-live" : "live",
        mode = RecordingMode,
        store = Environment.GetEnvironmentVariable("REPLAY_RECORDING_STORE") is { } path ? ProcessingFileIdentity(path) : null,
        performanceEligible = RecordingMode is null
    };

    private static void RecordTranslationRuntime(LocalTranslator translator) =>
        _processingMeasurement?.Record("translation-runtime", new {
            runtime = RecordingMode == "replay" ? "recorded" : "live",
            observedParallelism = RecordingMode == "replay" ? 1 : translator.Parallelism,
            nativeModeObserved = RecordingMode == "replay" ? (bool?)false
                : translator.Parallelism == 4 && _processingMeasurement.NativeChildObserved ? (bool?)true : null,
            performanceEligible = RecordingMode is null
        });

    private static void VerifyRecordedTranslation(string[] args)
    {
        string root = Path.GetFullPath(Value(args, "--root") ?? Directory.GetCurrentDirectory());
        string folder = Path.Combine(Path.GetTempPath(), "recorded-translation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string python = Path.Combine(root, ".venv/Scripts/python.exe");
        string worker = Path.Combine(AppContext.BaseDirectory, "fixtures/recorded-translation-worker.py");
        string[] variables = { "REPLAY_WORKER", "REPLAY_RECORDING_MODE", "REPLAY_RECORDING_STORE", "REPLAY_REAL_WORKER", "REPLAY_RECORDING_REVERSE" };
        var saved = variables.Select(Environment.GetEnvironmentVariable).ToArray();
        var measurement = _processingMeasurement;
        try
        {
            var start = new ProcessStartInfo(python) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "fixtures/check-recorded-translation.py"));
            start.ArgumentList.Add("--fixture"); start.ArgumentList.Add(folder);
            using var check = Process.Start(start) ?? throw new InvalidOperationException("Cannot start recorded-worker self-check.");
            check.WaitForExit(); Require(check.ExitCode == 0, "Recorded-worker Python self-check failed.");
            Environment.SetEnvironmentVariable("REPLAY_WORKER", worker);
            Environment.SetEnvironmentVariable("REPLAY_RECORDING_MODE", "replay");
            Environment.SetEnvironmentVariable("REPLAY_RECORDING_STORE", Path.Combine(folder, "test.translation-recording.jsonl"));
            Environment.SetEnvironmentVariable("REPLAY_REAL_WORKER", Path.Combine(folder, "worker.py"));
            ValidateRecordingEnvironment();
            var regions = new[] {
                new TextRegion("前半", new System.Drawing.Rectangle(0, 0, 40, 80)) { PassageId = "joined", PassageOrder = 0, PassageCount = 2 },
                new TextRegion("後半", new System.Drawing.Rectangle(0, 90, 40, 80)) { PassageId = "joined", PassageOrder = 1, PassageCount = 2 },
                new TextRegion("別", new System.Drawing.Rectangle(200, 0, 40, 80))
            }.Select(region => region with {
                TextCompleteness = SourceCompleteness.Complete, ContainerCompleteness = SourceCompleteness.Complete,
                MembershipEvidence = PassageMembershipEvidence.SourceAnnotation,
                MembershipConfidence = PassageMembershipConfidence.Confirmed
            }).ToArray();
            CanonicalPassageResult[]? baseline = null;
            foreach (string order in new[] { "0", "1" })
            {
                Environment.SetEnvironmentVariable("REPLAY_RECORDING_REVERSE", order);
                using var translator = new LocalTranslator(python, worker, folder);
                Require(translator.TranslateAsync(Array.Empty<string>(), "ja-comic", "th", default).GetAwaiter().GetResult().Length == 0,
                    "Progressive empty warmup must not request a model response.");
                var values = translator.TranslatePassagesAsync(regions, "ja-comic", "th", default).GetAwaiter().GetResult();
                Require(values.Length == 2 && values[0].RegionIndices.SequenceEqual(new[] { 0, 1 })
                    && values[0].AssociationId == "joined" && values[0].Translation.Source.Blocks.Length == 2
                    && values[1].RegionIndices.SequenceEqual(new[] { 2 }), "Replay must bind whole canonical passages to current source regions.");
                var actual = values.Select(value => ThaiPassageDistribution.Lobes(value)).ToArray();
                Require(!actual[0].BlockTexts.IsDefaultOrEmpty && actual[0].BlockTexts.Length == 2,
                    "Recorded whole passage must still exercise lobe distribution.");
                baseline ??= actual;
                Require(actual.SequenceEqual(baseline) && translator.Parallelism == 1, "Shuffled replay completion must preserve canonical text, metadata, lobe distribution and associations; no four-slot claim.");
                _processingMeasurement = new ProcessingMeasurement(new { mode = "recorded-self-check" }, root);
                RecordTranslationRuntime(translator);
                string report = Path.Combine(folder, "reports", "report.json"); _processingMeasurement.Write(report, null);
                using var document = JsonDocument.Parse(File.ReadAllText(report));
                Require(!document.RootElement.GetProperty("performanceEligible").GetBoolean()
                    && document.RootElement.GetProperty("translationRuntime").GetProperty("kind").GetString() == "recorded"
                    && document.RootElement.GetProperty("events")[0].GetProperty("data").GetProperty("observedParallelism").GetInt32() == 1,
                    "Recorded reports must identify the store and exclude performance claims.");
                bool missed = false;
                try { translator.TranslateCanonicalAsync(new(System.Collections.Immutable.ImmutableArray.Create("changed"), "independent"), "ja-comic", "th", default).GetAwaiter().GetResult(); }
                catch (InvalidOperationException error) { missed = error.Message.Contains("lookup miss", StringComparison.Ordinal); }
                Require(missed, "Changed source must fail loudly through LocalTranslator.");
            }
            Console.WriteLine("PASS recorded translation: 2 completion orders, 2 canonical passages/3 regions, identical associations and lobe distribution; misses fail; recorded report parallelism=1, performanceEligible=false; no models.");
        }
        finally
        {
            for (int index = 0; index < variables.Length; index++) Environment.SetEnvironmentVariable(variables[index], saved[index]);
            _processingMeasurement = measurement;
            Directory.Delete(folder, recursive: true);
        }
    }
}
