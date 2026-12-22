using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;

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
                frameComparisons = item.FrameComparisons,
                frameComparisonSummary = Summarize(item.FrameComparisons.Where(sample => sample.Equal is not null).Select(sample => sample.DurationMilliseconds).ToArray()),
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
                "Comparator samples cover rent, BGRA conversion/copy, exact equality and pool return; callback/report storage is outside their timer. Logical copied bytes differ from actual rented capacity. Owned scratch peak counts only the single leased comparison array, excluding retained layout pixels, native bitmap storage and unknown ArrayPool/process retention.",
                "No feasible live timing/resource budget or ten-chapter reading acceptance is established by this report."
            }
        };
        string destination = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, JsonSerializer.Serialize(report, _jsonOptions));
        Console.WriteLine($"PERFORMANCE report: {destination}");
    }

    private static void VerifyFrameComparisonReporting()
    {
        const int width = 2048, height = 35; // Candidate strip work must include a short final chunk.
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        BitmapSource Frame(byte[] source)
        {
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, source, width * 4);
            frame.Freeze(); return frame;
        }
        var samples = new List<SubtitleOverlay.FrameComparisonMeasurement>();
        Require(SubtitleOverlay.FrozenFramePixelsEqual(Frame(pixels), pixels, CancellationToken.None, samples.Add),
            "Exact frozen source equality must retain the full source proof.");
        var changed = (byte[])pixels.Clone(); changed[^4] = 254;
        Require(!SubtitleOverlay.FrozenFramePixelsEqual(Frame(changed), pixels, CancellationToken.None, samples.Add),
            "A changed final source pixel must invalidate equality, including the final partial chunk.");
        var alphaChanged = (byte[])pixels.Clone(); alphaChanged[^1] = 254;
        Require(!SubtitleOverlay.FrozenFramePixelsEqual(Frame(alphaChanged), pixels, CancellationToken.None, samples.Add),
            "A changed final alpha pixel must also invalidate exact source equality.");
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        bool rejected = false;
        try { SubtitleOverlay.FrozenFramePixelsEqual(Frame(pixels), pixels, canceled.Token, samples.Add); }
        catch (OperationCanceledException) { rejected = true; }
        Require(rejected && samples.Count == 4 && samples[0].DurationTicks > 0
            && samples[0].LogicalCopiedBytes == pixels.Length && samples[1].Equal == false && samples[2].Equal == false
            && samples[0].OwnedScratchPeakBytes < pixels.Length
            && samples.All(sample => sample.OwnedScratchPeakBytes == sample.RentedCapacityBytes && sample.RentedCapacityBytes > 0)
            && samples[3].Canceled && samples[3].Equal is null && samples[3].LogicalCopiedBytes == 0,
            "Comparator samples must preserve raw duration, copied bytes, actual scratch capacity and canceled proof failure.");
        Console.WriteLine("PASS frame comparison: exact equality, changed final color/alpha pixels, partial strip, cancellation and bounded owned scratch; no models/window.");
    }

    private static void VerifyScRgbConversion()
    {
        const int width = 1021, height = 70, pitch = width * 8 + 24; // Odd width, padded source rows.
        var lookup = Enumerable.Range(0, 65536).Select(value => (byte)(value * 31 ^ value >> 8)).ToArray();
        var source = new ushort[pitch / 2 * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int pixel = y * width + x, at = y * (pitch / 2) + x * 4;
                source[at] = (ushort)pixel; source[at + 1] = (ushort)(pixel * 7 + 1);
                source[at + 2] = (ushort)(pixel * 13 + 5); source[at + 3] = (ushort)(pixel * 3);
            }
        var output = new byte[width * 4 * height];
        var sourceHandle = GCHandle.Alloc(source, GCHandleType.Pinned);
        var outputHandle = GCHandle.Alloc(output, GCHandleType.Pinned);
        try
        {
            nint input = sourceHandle.AddrOfPinnedObject(), bottomRow = outputHandle.AddrOfPinnedObject() + (height - 1) * width * 4;
            DesktopDuplicationCapture.ConvertScRgbToBgra(input, pitch, bottomRow, -width * 4, width, height, lookup, CancellationToken.None);
            var seen = new bool[3, 65536];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int at = y * (pitch / 2) + x * 4, pixel = ((height - 1 - y) * width + x) * 4;
                    for (int channel = 0; channel < 3; channel++) seen[channel, source[at + channel]] = true;
                    Require(output[pixel] == lookup[source[at + 2]] && output[pixel + 1] == lookup[source[at + 1]]
                        && output[pixel + 2] == lookup[source[at]] && output[pixel + 3] == 255,
                        $"scRGB conversion changed BGRA output at {x},{y}.");
                }
            for (int channel = 0; channel < 3; channel++)
                for (int value = 0; value < 65536; value++)
                    Require(seen[channel, value], "scRGB parity input must cover every half value in every channel.");
            Array.Clear(output);
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            bool rejected = false;
            try { DesktopDuplicationCapture.ConvertScRgbToBgra(input, pitch, bottomRow, -width * 4, width, height, lookup, canceled.Token); }
            catch (OperationCanceledException) { rejected = true; }
            Require(rejected && output.All(value => value == 0), "Canceled scRGB conversion must stop before writing pixels.");
            foreach (var (rowPitch, table) in new[] { (width * 8 - 1, lookup), (pitch, new byte[65535]) })
            {
                rejected = false;
                try { DesktopDuplicationCapture.ConvertScRgbToBgra(input, rowPitch, bottomRow, -width * 4, width, height, table, CancellationToken.None); }
                catch (ArgumentOutOfRangeException) { rejected = true; }
                Require(rejected && output.All(value => value == 0), "Malformed scRGB layouts must be rejected before access.");
            }
        }
        finally { sourceHandle.Free(); outputHandle.Free(); }
        Console.WriteLine("PASS scRGB conversion: every half value per channel, padded source, signed destination stride, opaque alpha, cancellation and malformed layouts.");
    }

    private static void VerifyPerformanceReporting()
    {
        VerifyStylePreparationReuse();
        VerifyScRgbConversion();
        VerifyFrameComparisonReporting();
        VerifyProcessingMeasurement();
        VerifyProcessingSequence();
        VerifyDispatcherRun();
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
            partial.FrameComparisons.Add(new SubtitleOverlay.FrameComparisonMeasurement(1, 1, 0, 16, 16, null, true));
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
                && !retained.GetProperty("complete").GetBoolean()
                && retained.GetProperty("frameComparisons")[0].GetProperty("canceled").GetBoolean()
                && retained.GetProperty("frameComparisons")[0].GetProperty("equal").ValueKind == JsonValueKind.Null,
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

    private static void VerifyStylePreparationReuse()
    {
        const int width = 400, height = 160;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        for (int y = 40; y < 80; y++) for (int x = 40; x < 340; x++)
            if (x % 50 < 8 || y is >= 55 and < 63)
                for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = 0;
        BitmapSource Frame()
        {
            var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            result.Freeze(); return result;
        }
        var bounds = new System.Drawing.Rectangle(30, 30, 320, 60);
        var regions = new[] { new TextRegion("\u7b2c2\u8a71\u300c\u6625\u590f\u79cb\u51ac\u300d", bounds) {
            Cover = RegionCover.Single(new CoverPart(new System.Drawing.Rectangle(0, 0, bounds.Width, bounds.Height),
                new System.Drawing.Rectangle(0, 0, bounds.Width, bounds.Height), new PatchState.NotNeeded())) } };
        var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)) with { AutoStyling = true };
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            PreparedCaptionStyles Prepare()
            {
                var frame = Frame();
                var evidence = overlay.PrepareStyleEvidenceAsync(frame, regions, true, default).GetAwaiter().GetResult();
                return overlay.PrepareCaptionStylesAsync(frame, regions, new[] { "\u0e1a\u0e17\u0e43\u0e2b\u0e21\u0e48" }, evidence, profile, default).GetAwaiter().GetResult();
            }
            var first = Prepare(); int analyses = overlay.StyleLineAnalysisCount;
            var repeated = Prepare();
            Require(analyses > 0 && overlay.StyleLineAnalysisCount == analyses
                && first.Evidence[0]?.StrokeEm == repeated.Evidence[0]?.StrokeEm,
                "Repeated capture preparation must perform zero new difference analyses and retain its measured weight.");
            void CheckBatches(BitmapSource heldFrame)
            {
                var heldEvidence = overlay.PrepareStyleEvidenceAsync(heldFrame, regions, true, default).GetAwaiter().GetResult();
                for (int batch = 0; batch < 3; batch++)
                {
                    var work = new SubtitleOverlay.LayoutWork();
                    SubtitleOverlay.MeasuredWork = work;
                    try
                    {
                        overlay.PrepareCaptionStylesAsync(heldFrame, regions, new[] { batch == 0 ? "" : "next " + batch },
                            heldEvidence, profile, default).GetAwaiter().GetResult();
                    }
                    finally { SubtitleOverlay.MeasuredWork = null; }
                    Require(work.Milliseconds.ContainsKey("prepareDifferencePatch") == (batch == 0)
                        && (batch == 0 || !work.Milliseconds.ContainsKey("prepareSourceLettering")),
                        "Progressive targets on one frozen frame must reuse completed source lettering, including abstentions.");
                }
            }
            CheckBatches(Frame());
            var textured = (byte[])pixels.Clone();
            for (int at = 0; at < textured.Length; at += 4)
                textured[at] = textured[at + 1] = textured[at + 2] = (byte)((uint)at * 2654435761u >> 24);
            Require(LetteringEraser.Erase(textured, width, height, bounds, default, requireFlat: true) is null,
                "The texture control must reject flat-paper erasure.");
            var texturedFrame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, textured, width * 4);
            texturedFrame.Freeze();
            CheckBatches(texturedFrame);
            CheckBatches(Frame()); // Returning to another frame must invalidate even a cached abstention.
            var invalidationFrame = Frame();
            var invalidationEvidence = overlay.PrepareStyleEvidenceAsync(invalidationFrame, regions, true, default).GetAwaiter().GetResult();
            void CheckInputs(TextRegion[] source, SourceStyleEvidence?[] observations)
            {
                for (int call = 0; call < 2; call++)
                {
                    var work = new SubtitleOverlay.LayoutWork();
                    SubtitleOverlay.MeasuredWork = work;
                    try { overlay.PrepareCaptionStylesAsync(invalidationFrame, source, source.Select(_ => "next").ToArray(),
                        observations, profile, default).GetAwaiter().GetResult(); }
                    finally { SubtitleOverlay.MeasuredWork = null; }
                    Require(work.Milliseconds.ContainsKey("prepareSourceLettering") == (call == 0),
                        "Source, neighbor, support, cleaning or evidence changes must invalidate lettering; identical inputs must reuse it.");
                }
            }
            CheckInputs(regions, invalidationEvidence);
            CheckInputs(new[] { regions[0] with { Text = regions[0].Text + "!" } }, invalidationEvidence);
            CheckInputs(new[] { regions[0] with { Cover = RegionCover.Single(regions[0].Cover.Parts[0] with {
                Patch = new PatchState.Missing(PatchFailure.NotProduced) }) } }, invalidationEvidence);
            CheckInputs(new[] { regions[0] with { StyleSupport = new OwnershipMask(bounds, new byte[bounds.Width * bounds.Height]) } }, invalidationEvidence);
            CheckInputs(regions, new[] { invalidationEvidence[0]! with { StrokeEm = .12 } });
            CheckInputs(new[] { regions[0], new TextRegion("neighbor", new System.Drawing.Rectangle(200, 30, 40, 40)) },
                new[] { invalidationEvidence[0], SourceStyleEvidence.Unknown });
            using var sourceStream = new MemoryStream();
            var encoder = new BmpBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(invalidationFrame)); encoder.Save(sourceStream);
            sourceStream.Position = 0;
            using var sourceBitmap = new System.Drawing.Bitmap(sourceStream);
            using var cleanBitmap = new System.Drawing.Bitmap(width, height);
            using (var drawing = System.Drawing.Graphics.FromImage(cleanBitmap)) drawing.Clear(System.Drawing.Color.White);
            using var cleanStream = new MemoryStream(); cleanBitmap.Save(cleanStream, System.Drawing.Imaging.ImageFormat.Png);
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 0, y = 0, png = Convert.ToBase64String(cleanStream.ToArray()) }));
            var delivered = InpaintedArt.Accept(sourceBitmap, bounds, payload.RootElement);
            Require(delivered is PatchState.Delivered, "The cache control must deliver real cleaned pixels.");
            var deliveredRegions = new[] { regions[0] with { Cover = RegionCover.Single(regions[0].Cover.Parts[0] with { Patch = delivered }) } };
            CheckInputs(deliveredRegions, invalidationEvidence);
            InpaintedArt.Clear();
            CheckInputs(deliveredRegions, invalidationEvidence); // Same region metadata, but the patch is no longer available.
            Require(InpaintedArt.Accept(sourceBitmap, bounds, payload.RootElement) == delivered, "Redelivery preserves the art key.");
            CheckInputs(deliveredRegions, invalidationEvidence); // Same art key, newly available pixel buffer.
            InpaintedArt.Clear();
            analyses = overlay.StyleLineAnalysisCount;
            pixels[(60 * width + 60) * 4] ^= 1;
            Prepare();
            Require(overlay.StyleLineAnalysisCount > analyses, "A changed source pixel must invalidate the preparation proof.");
        }
        finally { overlay.Close(); }
        Console.WriteLine("PASS preparation performance: unchanged captures reuse evidence; changed pixels invalidate it.");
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
        public List<SubtitleOverlay.FrameComparisonMeasurement> FrameComparisons { get; } = new();
    }

    private sealed record ResourceSample(DateTimeOffset SampledUtc, long WorkingSetBytes,
        long PrivateBytes, long ProcessLifetimePeakWorkingSetBytes, long TotalAllocatedBytes,
        long ManagedHeapBytes, int[] GcCollections);
}
