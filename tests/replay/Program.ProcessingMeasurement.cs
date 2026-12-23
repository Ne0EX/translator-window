using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Tsuzuki.Local;
using EventLog = Tsuzuki.Local.EventLog;

internal static partial class Program
{
    private static ProcessingMeasurement? _processingMeasurement;
    private static object ProcessingFileIdentity(string path)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) return new { path, sha256 = (string?)null, status = "missing" };
        using var stream = File.OpenRead(path);
        return new { path, sha256 = Convert.ToHexString(SHA256.HashData(stream)), bytes = stream.Length, status = "available" };
    }
    private static void StartProcessingMeasurement(string[] args, string manifest, string root, bool sequence = false)
    {
        ValidateRecordingEnvironment();
        // Before any worker starts: a worker writes its timing lines only when the log was on at its start.
        EventLog.Open(Path.GetDirectoryName(Path.GetFullPath(Value(args, "--processing-report")!))!);
        root = Path.GetFullPath(root);
        _processingMeasurement = new ProcessingMeasurement(new {
            commit = Commit(), commandArguments = args, root,
            replayAssembly = AssemblyIdentity(typeof(Program).Assembly), applicationAssembly = AssemblyIdentity(typeof(SubtitleOverlay).Assembly),
            runtime = RuntimeInformation.FrameworkDescription, operatingSystem = RuntimeInformation.OSDescription,
            machine = Environment.MachineName, replayProcessId = Environment.ProcessId,
            stopwatchFrequency = Stopwatch.Frequency, stopwatchHighResolution = Stopwatch.IsHighResolution
        }, root) { IsSequence = sequence, SampleCount = sequence ? 0 : 1 };
        var files = new[] { manifest, ".venv/Scripts/python.exe", ".venv/pyvenv.cfg", "local-ocr/worker.py", "local-ocr/ownership.py", "local-ocr/manga_recognizer.py", "local-ocr/onnx_recognizer.py", "local-model/worker.py", "local-model/native_server.py", ".tools/llama-server/llama-server.exe" }
            .Select(path => Path.GetFullPath(Path.Combine(root, path))).ToList();
        foreach (string folder in new[] { "models/comic-text-detector", "models/manga-ocr", "models/hy-mt2" })
        {
            string directory = Path.Combine(root, folder);
            if (Directory.Exists(directory)) files.AddRange(Directory.GetFiles(directory).Where(path => new[] { ".gguf", ".bin", ".onnx", ".json", ".txt" }.Contains(Path.GetExtension(path).ToLowerInvariant())));
        }
        _processingMeasurement.Record("configured-assets", new {
            files = files.OrderBy(path => path, StringComparer.Ordinal).Select(ProcessingFileIdentity).ToArray(),
            pythonBinaryVersion = File.Exists(Path.Combine(root, ".venv/Scripts/python.exe")) ? FileVersionInfo.GetVersionInfo(Path.Combine(root, ".venv/Scripts/python.exe")).ProductVersion : null,
            ocrDeviceEnvironment = Environment.GetEnvironmentVariable("LOCAL_OCR_DEVICE"), detectorDeviceEnvironment = Environment.GetEnvironmentVariable("LOCAL_OCR_DETECTOR_DEVICE"), translatorDeviceEnvironment = Environment.GetEnvironmentVariable("LOCAL_TRANSLATOR_DEVICE"),
            selection = "Asset hashes identify the configured input/runtime candidates. Actual OCR provider/precision, fallback choice and effective expanded prompt are not exposed by the worker API. Worker/native source hashes pin their settings and prompt implementation."
        });
        if (!sequence) _processingMeasurement.Begin("processing");
    }
    private sealed class ProcessingMeasurement
    {
        private readonly object identity;
        private readonly string root;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly ConcurrentQueue<object> events = new();
        private readonly Dictionary<string, long> active = new();
        public bool IsSequence { get; set; }
        public int SampleCount { get; set; } = 1;
        public object? Trial { get; set; }
        public bool ProcessingCompleted { get; set; }
        public bool NativeChildObserved { get; set; }
        public ProcessingMeasurement(object identity, string root) { this.identity = identity; this.root = root; }
        public void Record(string stage, object? data = null)
        {
            var entry = new { stage, trial = Trial, elapsedTicks = clock.ElapsedTicks, elapsedMilliseconds = clock.Elapsed.TotalMilliseconds, observedUtc = DateTimeOffset.UtcNow, data };
            events.Enqueue(entry);
            Console.WriteLine("TIMING " + JsonSerializer.Serialize(entry));
        }
        public void Begin(string stage) { active[stage] = clock.ElapsedTicks; Record(stage + "-start"); }
        public void End(string stage, bool succeeded)
        {
            if (!active.Remove(stage, out long start)) return;
            long ticks = clock.ElapsedTicks - start;
            if (stage == "processing") ProcessingCompleted = succeeded;
            Record(stage + "-end", new { succeeded, durationTicks = ticks, durationMilliseconds = ticks * 1000d / Stopwatch.Frequency });
        }
        private readonly HashSet<string> completedTranslationKeys = new(StringComparer.Ordinal);
        private string[] translationKeys = Array.Empty<string>();
        public void TranslationRequest(string[] texts, string[] contexts, string source, string target)
        {
            string normalizedSource = source.Split('-')[0].ToLowerInvariant(), normalizedTarget = target.Split('-')[0].ToLowerInvariant();
            bool comic = source.EndsWith("-comic", StringComparison.OrdinalIgnoreCase) || source.EndsWith("-vert", StringComparison.OrdinalIgnoreCase);
            translationKeys = texts.Select((text, index) => new { text, context = contexts[index] })
                .Where(item => !string.IsNullOrWhiteSpace(item.text) && normalizedSource != normalizedTarget)
                .Select(item => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new { source = normalizedSource, target = normalizedTarget, comic, item.context, item.text }, _jsonOptions))))
                .Distinct().ToArray();
            Record("translation-cache-condition", new { requestKeysSha256 = translationKeys,
                eligibleDistinctKeys = translationKeys.Length, previouslyCompletedDistinctKeys = translationKeys.Count(completedTranslationKeys.Contains),
                cacheHits = (int?)null, condition = "Matching keys from completed calls in this sequence; worker cache hit/eviction/restart not exposed. Not live caption restoration." });
        }
        public void TranslationCompleted() { foreach (string key in translationKeys) completedTranslationKeys.Add(key); }
        public void Inventory(string stage)
        {
            // This takes about half a second and at most two.
            Require(active.Count == 0, "The process inventory must run outside every timed span.");
            var watch = Stopwatch.StartNew();
            try
            {
                var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell/v1.0/powershell.exe")) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-Command");
                start.ArgumentList.Add("$p=@(Get-CimInstance Win32_Process -ErrorAction Stop); $c=@($p|Where-Object { $_.ParentProcessId -eq " + Environment.ProcessId + " -and $_.Name -eq 'python.exe' }); $ids=@($c.ProcessId); $owned=@($c)+@($p|Where-Object { $_.ParentProcessId -in $ids -and $_.Name -eq 'llama-server.exe' }); ConvertTo-Json -InputObject @($owned|Select-Object Name,ProcessId,ParentProcessId,ExecutablePath,CommandLine) -Compress");
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start process inventory.");
                if (!process.WaitForExit(2000)) { process.Kill(); throw new TimeoutException("Process inventory exceeded two seconds."); }
                if (process.ExitCode != 0) throw new InvalidOperationException(process.StandardError.ReadToEnd());
                using var document = JsonDocument.Parse(process.StandardOutput.ReadToEnd());
                var owners = document.RootElement.EnumerateArray().Select(item => {
                    string command = (item.GetProperty("CommandLine").GetString() ?? "").Replace('\\', '/');
                    string owner = item.GetProperty("Name").GetString() == "llama-server.exe" ? "translation-native"
                        : command.Contains(Path.Combine(root, "local-ocr/worker.py").Replace('\\', '/'), StringComparison.OrdinalIgnoreCase) ? "ocr"
                        : command.Contains(Path.Combine(root, "local-model/worker.py").Replace('\\', '/'), StringComparison.OrdinalIgnoreCase) ? "translation" : "unclassified";
                    return new { owner, processId = item.GetProperty("ProcessId").GetInt32(), parentProcessId = item.GetProperty("ParentProcessId").GetInt32(), executable = item.GetProperty("ExecutablePath").GetString() };
                }).ToArray();
                NativeChildObserved |= owners.Any(owner => owner.owner == "translation-native");
                Record("owner-point/" + stage, new { owners, observerMilliseconds = watch.Elapsed.TotalMilliseconds, scope = "Observed replay children/grandchildren; Python role from exact worker path. No transient/lifetime peak claim." });
                Console.WriteLine("PROCESSING OWNERS " + stage + ": " + JsonSerializer.Serialize(owners, _jsonOptions));
            }
            catch (Exception error) { Record("owner-point/" + stage, new { owners = (object?)null, observerMilliseconds = watch.Elapsed.TotalMilliseconds, error = error.Message }); }
        }
        public void Write(string path, string? failure)
        {
            End("processing", failure is null);
            string destination = Path.GetFullPath(path); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, JsonSerializer.Serialize(new {
                schemaVersion = 1, mode = IsSequence ? "complete-processing-sequence-measurement" : "complete-processing-measurement", identity, succeeded = failure is null, failure,
                translationRuntime = RecordingRuntime(), performanceEligible = RecordingMode is null,
                timingUse = RecordingMode is null ? "See measurement limitations" : "Diagnostic only: recorded transport, excluded from inference and end-to-end performance claims",
                sampleCount = SampleCount, events = events.ToArray(), unfinishedStages = active.Keys.ToArray(),
                unmeasured = new { detectionOnlyMilliseconds = (double?)null, quieting = (double?)null, liveCapture = (double?)null, comparison = (double?)null, scrollVerification = (double?)null, navigationEndToFirstCaption = (double?)null, livePublication = (double?)null, compositorPresentation = (double?)null },
                limitations = new[] {
                    IsSequence ? "Ordered offline sequence with shared worker wrappers; PID continuity/cache hits are only evidenced where exposed. Renderer window is fresh each trial; no live caption restoration or live-navigation budget evidence." : "Fresh replay process/worker instances; OCR remains resident during translation. No warm/cache/live-navigation evidence.",
                    "The pipeline-* events are the app's own stages, stamped as its pass reports them; the event log beside this report has the workers' own timings. pipeline-ocr covers worker start, transport, detection and recognition. pipeline-translation-passage-received is an arrival after shared, concurrent jobs, not one passage's inference time. --cleaning-replay times its own calls instead.",
                    "The process inventory runs after processing-end, outside every span.",
                    "In a trial with turnFrom the spans processing and progressive-pipeline and the pipeline-* events also cover the page that was left. The event log tells its pass from the one of this page.",
                    "render-final is the WPF layout and render of the last page state, as the capture loop draws it. It is not live publication or compositor visibility.",
                    "Configured asset hashing warms OS file caches and precedes processing-start. Processing duration excludes the process inventory, diagnostic file exports and final quality Verify; it includes setup and replay-internal assertions. Event/report clock continues through diagnostics.",
                    "One sample has no independently sampled median/p95 distribution. Pair/count/noise declaration and sustained resource sampling remain separate.",
                    "Configured assets/source settings are hashed; actual loaded provider/precision/effective expanded prompt and worker runtime versions remain unobserved where worker APIs do not expose them."
                }
            }, _jsonOptions));
            Console.WriteLine("PROCESSING report: " + destination);
        }
    }
    private static void VerifyProcessingMeasurement()
    {
        string path = Path.GetTempFileName();
        try
        {
            var measurement = new ProcessingMeasurement(new { mode = "self-check" }, Directory.GetCurrentDirectory());
            measurement.Begin("processing"); measurement.Begin("ocr-call"); Thread.Sleep(1);
            measurement.Record("recognition-progress", new { recognizedIndices = new[] { 0 } }); measurement.End("ocr-call", false);
            bool rejected = false;
            try { measurement.Inventory("inside-processing"); } catch (InvalidOperationException) { rejected = true; }
            Require(rejected, "The process inventory must not run while a span is open.");
            measurement.Write(path, "intentional processing failure");
            using var report = JsonDocument.Parse(File.ReadAllText(path)); var root = report.RootElement;
            Require(root.GetProperty("schemaVersion").GetInt32() == 1 && !root.GetProperty("succeeded").GetBoolean()
                && root.GetProperty("failure").GetString() == "intentional processing failure"
                && root.GetProperty("events").EnumerateArray().Any(item => item.GetProperty("stage").GetString() == "ocr-call-end" && item.GetProperty("data").GetProperty("durationTicks").GetInt64() > 0)
                && root.GetProperty("unmeasured").GetProperty("detectionOnlyMilliseconds").ValueKind == JsonValueKind.Null,
                "Processing measurements must preserve positive raw timing, failed-run schema and unmeasured detection boundaries.");
            Console.WriteLine("PASS processing measurement: raw timing, failed stage/report and explicit unmeasured boundaries; no workers.");
        }
        finally { File.Delete(path); }
    }
}
