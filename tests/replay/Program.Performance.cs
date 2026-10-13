using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static partial class Program
{
    private const int RepeatedSampleCount = 9;
    private const double RepeatedMedianBudgetMilliseconds = 1000d / 60;

    private static object? _performanceIdentity;
    private static readonly List<PerformanceMeasurement> _performanceMeasurements = new();

    private static void StartPerformanceReport(string[] args, string fixturePath)
    {
        _performanceIdentity = new {
            startedUtc = DateTimeOffset.UtcNow,
            commit = Commit(),
            commandArguments = args,
            fixtureManifest = Path.GetFullPath(fixturePath),
            fixtureManifestSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixturePath))),
            replayAssembly = AssemblyIdentity(typeof(Program).Assembly),
            applicationAssembly = AssemblyIdentity(typeof(SubtitleOverlay).Assembly),
            runtime = RuntimeInformation.FrameworkDescription,
            operatingSystem = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            machine = Environment.MachineName,
            processId = Environment.ProcessId,
            stopwatchFrequency = Stopwatch.Frequency,
            stopwatchHighResolution = Stopwatch.IsHighResolution,
            processorCount = Environment.ProcessorCount,
            mode = "fixed-text-renderer",
            model = "not-used",
            prompt = "not-used"
        };
    }

    private static object AssemblyIdentity(Assembly assembly) => new {
        path = assembly.Location,
        assemblyName = assembly.FullName,
        informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        moduleId = assembly.ManifestModule.ModuleVersionId,
        sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location)))
    };

    private static PerformanceMeasurement? BeginPerformanceMeasurement(ReplayCase fixture,
        BitmapSource frame, CaptionStyleProfile? style, int? pendingRegionIndex)
    {
        if (_performanceIdentity is null) return null;
        var measurement = new PerformanceMeasurement {
            Context = new {
                fixture.Id,
                invocation = _performanceMeasurements.Count(item => item.CaseId == fixture.Id) + 1,
                capturedViewPixelsSha256 = Convert.ToHexString(SHA256.HashData(Pixels(frame))),
                fixture.Width, fixture.Height, fixture.Dpi, fixture.Zoom,
                fixture.SourceLanguage, fixture.TargetLanguage,
                regionCount = fixture.Regions.Length,
                initialPhase = pendingRegionIndex is null ? "fresh-renderer-layout" : "progressive-completion",
                style = style is null ? null : new {
                    role = style.Role.ToString(), style.Typeface, weight = style.Weight.ToString(),
                    foreground = style.Foreground.ToString(), effect = style.Effect.ToString(),
                    effectColor = style.EffectColor.ToString()
                },
                subtitleStyle = "overwrite",
                fontSizeSetting = 6
            },
            CaseId = fixture.Id,
            Before = ProcessResources()
        };
        _performanceMeasurements.Add(measurement);
        return measurement;
    }

    private static void RecordPerformanceMeasurement(PerformanceMeasurement? measurement)
    {
        if (measurement is not null) measurement.After = ProcessResources();
    }

    private static ResourceSample ProcessResources()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return new ResourceSample(DateTimeOffset.UtcNow, process.WorkingSet64,
            process.PrivateMemorySize64, process.PeakWorkingSet64, GC.GetTotalAllocatedBytes(),
            GC.GetTotalMemory(false), new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) });
    }

    private static double Percentile(IReadOnlyList<double> sorted, double percentile)
        => sorted[Math.Max(0, (int)Math.Ceiling(sorted.Count * percentile) - 1)];

    private static object? Summarize(IReadOnlyList<double> samples)
    {
        if (samples.Count == 0) return null;
        var sorted = samples.OrderBy(value => value).ToArray();
        return new {
            sampleCount = sorted.Length,
            medianMilliseconds = sorted.Length % 2 == 0
                ? (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2 : sorted[sorted.Length / 2],
            p95Milliseconds = Percentile(sorted, 0.95),
            worstMilliseconds = sorted[^1]
        };
    }

    private static void WritePerformanceReport(string path, string? failure)
    {
        var report = new {
            schemaVersion = 1,
            identity = _performanceIdentity,
            finishedUtc = DateTimeOffset.UtcNow,
            succeeded = failure is null,
            failure,
            protocol = new {
                predeclaredRepeatedSamplesPerInvocation = RepeatedSampleCount,
                initialSamplesPerInvocation = 1,
                percentileMethod = "nearest-rank",
                repeatedMedianBudgetMilliseconds = RepeatedMedianBudgetMilliseconds,
                comparisonNoiseMargin = "not-declared; declare before paired baseline/candidate comparisons",
                interval = "SubtitleOverlay.Render plus UpdateLayout",
                excluded = new[] { "frame clone/freeze", "process samples", "diagnostic PNG/file export", "rendered-view verification" },
                firstLayoutIsColdStartup = false,
                repeatedViews = "same renderer, newly allocated frozen copies; renderer-cache reuse; not live captured-view reuse"
            },
            measurements = _performanceMeasurements.Select(item => new {
                item.Context,
                item.EffectiveFonts,
                initialMilliseconds = item.FirstRenderMilliseconds,
                repeatedMilliseconds = item.RepeatedMilliseconds,
                repeatedSummary = Summarize(item.RepeatedMilliseconds),
                complete = item.FirstRenderMilliseconds is not null && item.RepeatedMilliseconds.Count == RepeatedSampleCount && item.After is not null,
                processBefore = item.Before,
                processAfter = item.After,
                allocatedBytesBetweenSamples = item.After is null ? (long?)null
                    : item.After.TotalAllocatedBytes - item.Before.TotalAllocatedBytes,
                gcCollectionsBetweenSamples = item.After is null ? null
                    : item.After.GcCollections.Zip(item.Before.GcCollections, (after, before) => after - before).ToArray()
            }),
            limitations = new[] {
                "Synthetic/fixed-text replay only; no recognition, translation, navigation-end or visible compositor latency.",
                "One first-layout sample per invocation is not a cold application/model startup distribution.",
                "Nine repeated samples give nearest-rank p95 equal to the worst sample; collect more independent runs for tails.",
                "Working set/private bytes/managed heap are before/after point samples; OS peak working set spans the whole replay process lifetime.",
                "Allocation and GC deltas span the measurement block including cloning and sampling, not only timed render intervals.",
                "No OCR/translation-process, whole-machine memory, GPU, paging, retained-buffer or source-app-off/on measurement.",
                "Configured style may resolve per region; detailed rendered font size/weight/geometry remain in the separate diagnostics reports.",
                "No feasible live timing/resource budget or ten-chapter reading acceptance is established by this report."
            }
        };
        string destination = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, JsonSerializer.Serialize(report, _jsonOptions));
        Console.WriteLine($"PERFORMANCE report: {destination}");
    }

    private static void VerifyPerformanceReporting()
    {
        VerifyProcessingMeasurement();
        VerifyProcessingSequence();
        Require(Summarize(Array.Empty<double>()) is null, "Empty samples must not fabricate a baseline.");
        var nine = Enumerable.Range(1, RepeatedSampleCount).Select(value => (double)value).ToArray();
        Require(Percentile(nine, 0.5) == (RepeatedSampleCount + 1) / 2 && Percentile(nine, 0.95) == RepeatedSampleCount,
            "Nearest-rank percentiles must retain the nine-sample tail.");
        using var summary = JsonDocument.Parse(JsonSerializer.Serialize(Summarize(new double[] { 4, 1, 3, 2 }), _jsonOptions));
        Require(summary.RootElement.GetProperty("sampleCount").GetInt32() == 4
            && summary.RootElement.GetProperty("medianMilliseconds").GetDouble() == 2.5
            && summary.RootElement.GetProperty("p95Milliseconds").GetDouble() == 4,
            "Reporting must preserve counts and compute the median without changing ordered raw samples.");
        string path = Path.GetTempFileName();
        try
        {
            _performanceIdentity = new { mode = "self-check" };
            var partial = new PerformanceMeasurement {
                Context = new { id = "failed-case", invocation = 1 }, CaseId = "failed-case",
                Before = new ResourceSample(DateTimeOffset.UtcNow, 1, 2, 3, 4, 5, new[] { 0, 0, 0 }),
                FirstRenderMilliseconds = 7
            };
            partial.RepeatedMilliseconds.Add(8);
            _performanceMeasurements.Add(partial);
            WritePerformanceReport(path, "intentional assertion failure");
            using var failed = JsonDocument.Parse(File.ReadAllText(path));
            var root = failed.RootElement;
            var retained = root.GetProperty("measurements")[0];
            Require(root.GetProperty("protocol").GetProperty("predeclaredRepeatedSamplesPerInvocation").GetInt32() == RepeatedSampleCount
                && root.GetProperty("protocol").GetProperty("repeatedMedianBudgetMilliseconds").GetDouble() == RepeatedMedianBudgetMilliseconds
                && !root.GetProperty("succeeded").GetBoolean()
                && root.GetProperty("failure").GetString() == "intentional assertion failure"
                && retained.GetProperty("context").GetProperty("id").GetString() == "failed-case"
                && retained.GetProperty("repeatedMilliseconds")[0].GetDouble() == 8
                && !retained.GetProperty("complete").GetBoolean(),
                "Failed runs must retain their identity and partial ordered samples without claiming completion.");
        }
        finally
        {
            _performanceIdentity = null;
            _performanceMeasurements.Clear();
            File.Delete(path);
        }
        Console.WriteLine("PASS performance reporting: empty, even-median, nearest-rank tail and failed partial report checks.");
    }

    private sealed class PerformanceMeasurement
    {
        public required object Context { get; init; }
        public required string CaseId { get; init; }
        public required ResourceSample Before { get; init; }
        public ResourceSample? After { get; set; }
        public double? FirstRenderMilliseconds { get; set; }
        public string[]? EffectiveFonts { get; set; }
        public List<double> RepeatedMilliseconds { get; } = new();
    }

    private sealed record ResourceSample(DateTimeOffset SampledUtc, long WorkingSetBytes,
        long PrivateBytes, long ProcessLifetimePeakWorkingSetBytes, long TotalAllocatedBytes,
        long ManagedHeapBytes, int[] GcCollections);
}
