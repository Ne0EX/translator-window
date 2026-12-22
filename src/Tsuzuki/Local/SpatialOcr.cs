using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Drawing;
using System.Drawing.Imaging;
using ImageFormat = System.Drawing.Imaging.ImageFormat;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Tesseract;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Tsuzuki.Local;

public sealed class SpatialOcr : IDisposable, IAsyncDisposable
{
    private readonly Dictionary<string, OcrEngine> engines = new();
    private readonly Dictionary<string, (IReadOnlyList<TextRegion> Japanese, IReadOnlyList<TextRegion> English, string? Witness, bool Context)> scriptCache = new();
    private TesseractEngine? fallbackEngine;
    private string? fallbackLanguage;
    private readonly string dataPath;
    private readonly SemaphoreSlim recognitionGate = new(1, 1);

    private readonly string? detectorPython, detectorWorker, detectorModel;
    private readonly object detectorLock = new();
    private Process? detectorProcess;
    private Task<string>? detectorErrors;
    private Task<ComicReply?>? pendingDetectorReply;
    private long stageRequestId;
    private bool disposed, shuttingDown;
    private Task<WorkerShutdown>? shutdownTask;

    public SpatialOcr(string? dataPath = null, string? pythonPath = null, string? detectorWorkerPath = null,
        string? detectorModelPath = null, ReadingSessionOptions? reading = null)
    {
        this.dataPath = dataPath ?? Path.Combine(AppContext.BaseDirectory, "tessdata");
        detectorPython = pythonPath;
        detectorWorker = detectorWorkerPath;
        detectorModel = detectorModelPath;
        Reading = reading ?? ReadingSessionOptions.Fast;
    }

    public ReadingSessionOptions Reading { get; }
    // QA-only sink: absent in the product settings, no diagnostic arrays retained in regions.
    internal Action<string>? CleaningDiagnostics { get; set; }
    internal Action<string, object?>? StageTrace { get; set; }
    internal Func<IReadOnlyList<string>>? TitleCandidates { get; set; }
    internal TimeSpan ShutdownDeadline { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan InpaintDeadline { get; init; } = TimeSpan.FromSeconds(8);
    public WorkerShutdown? Shutdown { get; private set; }

    // One worker request, in the log and in the sink its caller had when it was made.
    private sealed class RequestTrace(long id, string kind, Action<string, object?>? sink)
    {
        private readonly DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        private readonly Stopwatch timer = Stopwatch.StartNew();
        internal long Id => id;
        internal void Invoke(string stage, object? detail)
        {
            double elapsedMs = timer.Elapsed.TotalMilliseconds;
            EventLog.Write("app", $"{kind}.{stage}", detail, elapsedMs, id);
            sink?.Invoke(stage, new { requestId = id, kind, startedUtc, elapsedMs, detail });
        }
    }

    private RequestTrace BeginStageTrace(string kind)
    {
        var trace = new RequestTrace(Interlocked.Increment(ref stageRequestId), kind, StageTrace);
        trace.Invoke("enqueued", null);
        return trace;
    }

    public static IReadOnlyList<OcrLanguage> AvailableLanguages => OcrEngine.AvailableRecognizerLanguages
        .Select(language => new OcrLanguage(language.LanguageTag, language.DisplayName)).ToArray();

    public async Task<IReadOnlyList<TextRegion>> RecognizeAsync(Bitmap bitmap, string language, CancellationToken token)
        => (await RecognizeFrameAsync(bitmap, language, token, Array.Empty<TextRegion>())).Regions;

    public async Task<IReadOnlyList<TextRegion>> RecognizeProgressiveAsync(Bitmap bitmap, string language,
        CancellationToken token, Func<IReadOnlyList<TextRegion>, Task> progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return (await RecognizeFrameProgressiveAsync(bitmap, language, token,
            Array.Empty<TextRegion>(), progress)).Regions;
    }

    internal async Task<(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)> RecognizeFrameAsync(
        Bitmap bitmap, string language, CancellationToken token, IReadOnlyList<TextRegion> knownRegions)
    {
        bool classifyBeforeCleaning = TextRegion.IsJapanese(language);
        var result = await RecognizeFrameCoreAsync(bitmap, language, token, knownRegions, null,
            deferInpainting: classifyBeforeCleaning);
        return classifyBeforeCleaning ? (await InpaintFrameAsync(bitmap, result.Regions, token), result.HasOcrInputProof) : result;
    }

    internal async Task<(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)> RecognizeFrameProgressiveAsync(
        Bitmap bitmap, string language, CancellationToken token, IReadOnlyList<TextRegion> knownRegions,
        Func<IReadOnlyList<TextRegion>, Task> progress)
    {
        bool classifyBeforeCleaning = TextRegion.IsJapanese(language);
        var result = await RecognizeFrameCoreAsync(bitmap, language, token, knownRegions,
            progress ?? throw new ArgumentNullException(nameof(progress)), deferInpainting: classifyBeforeCleaning);
        return classifyBeforeCleaning ? (await InpaintFrameAsync(bitmap, result.Regions, token), result.HasOcrInputProof) : result;
    }

    internal Task<(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)> RecognizeTextFrameAsync(
        Bitmap bitmap, string language, CancellationToken token, IReadOnlyList<TextRegion> knownRegions,
        Func<IReadOnlyList<TextRegion>, Task>? progress = null, Rectangle[]? readingScope = null,
        (int Top, int Bottom)? chromeBands = null)
        => RecognizeFrameCoreAsync(bitmap, language, token, knownRegions, progress, deferInpainting: true, readingScope: readingScope, chromeBands: chromeBands);

    internal async Task<IReadOnlyList<TextRegion>> RecoverLetteringAsync(Bitmap bitmap, IReadOnlyList<TextRegion> regions,
        IReadOnlyList<SourceStyleEvidence?> evidence, CancellationToken token)
    {
        bool Eligible(int i) => !regions[i].KeepOriginal && regions[i].Text.Length is >= 2 and <= 24
            && regions[i].TitleSubstitution is null
            && evidence[i] is { Role: LetteringRole.Title or LetteringRole.Heading or LetteringRole.Display or LetteringRole.Banner,
                Footprint: not null, LetterHeight: > 0 }
            && (evidence[i] is { GroupingColor: not null, GroupingStrokeMin: > 0, GroupingStrokeMax: > 0 }
                || TitleLettering.NeedsColourRecovery(evidence[i]));
        var indices = Enumerable.Range(0, regions.Count).Where(i => Eligible(i)
            && (TitleLettering.NeedsColourRecovery(evidence[i])
                || TitleLettering.ReplacementFailure(regions[i], evidence[i]) is "title-incomplete-footprint" or "title-incomplete-span")).ToHashSet();
        foreach (var group in regions.Select((region, index) => (region, index)).Where(item => item.region.PassageId is not null)
                     .GroupBy(item => item.region.PassageId))
            if (group.Any(item => indices.Contains(item.index)))
            {
                if (group.All(item => Eligible(item.index))) indices.UnionWith(group.Select(item => item.index));
                else indices.ExceptWith(group.Select(item => item.index));
            }
        if (indices.Count is 0 or > 16) return regions;
        int[] ordered = indices.Order().ToArray();
        var hints = ordered.Select(i => {
            var item = evidence[i]!; var footprint = item.Footprint!.Value; var color = (item.GroupingColor ?? item.Foreground)!.Value;
            var extent = Rectangle.Intersect(new Rectangle(0, 0, bitmap.Width, bitmap.Height), Rectangle.FromLTRB(
                (int)Math.Floor(footprint.Left), (int)Math.Floor(footprint.Top), (int)Math.Ceiling(footprint.Right), (int)Math.Ceiling(footprint.Bottom)));
            return (object)new { role = item.Role.ToString(), height = item.LetterHeight,
                extent = new[] { extent.X, extent.Y, extent.Width, extent.Height }, colour = new[] { (int)color.B, color.G, color.R },
                stroke = item.GroupingStrokeMin is > 0 && item.GroupingStrokeMax is > 0
                    ? new[] { item.GroupingStrokeMin, item.GroupingStrokeMax } : null };
        }).ToArray();
        await recognitionGate.WaitAsync(token);
        try
        {
            var reply = await RecognizeComicAsync(bitmap, "ja", false, token, ordered.Select(i => regions[i]).ToArray(),
                null, deferInpainting: true, stageTrace: BeginStageTrace("lettering"), letteringRecovery: hints);
            if (reply.Regions.Count != ordered.Length) throw new InvalidOperationException("Lettering recovery changed the member count.");
            var result = regions.ToArray();
            for (int n = 0; n < ordered.Length; n++)
            {
                int i = ordered[n];
                result[i] = reply.Regions[n].TitleUnreadable && TitleLettering.NeedsColourRecovery(evidence[i])
                    ? regions[i] with { TitleSubstitution = new TitleSubstitution(regions[i].Text, regions[i].Text, 0, 0,
                        "plate-title-unreadable") }
                    : reply.Regions[n] with { SourceAssociationId = null };
            }
            return TextRegion.ClassifySourceText(result, "ja-comic");
        }
        finally { recognitionGate.Release(); }
    }

    internal async Task<IReadOnlyList<TextRegion>> InpaintFrameAsync(Bitmap bitmap,
        IReadOnlyList<TextRegion> regions, CancellationToken token, IReadOnlySet<int>? unused = null)
    {
        if (!Reading.Inpainting) return regions;
        var pending = regions.SelectMany((region, owner) => region.Cover.Parts.Select((part, index) =>
            (Region: region, Owner: owner, Part: part, Index: index)))
            .Where(item => !item.Region.KeepOriginal && !string.IsNullOrWhiteSpace(item.Region.Text)
                && (item.Part.Patch is PatchState.Pending or PatchState.Missing
                    || item.Part.Patch is PatchState.NotNeeded && unused is not null && !unused.Contains(item.Owner))).ToArray();
        if (pending.Length == 0) return regions;
        Rectangle Absolute(Rectangle box, Rectangle owner) => new(box.X + owner.X, box.Y + owner.Y, box.Width, box.Height);
        // Overlapping requests can have text-based protection exceptions in the worker; keep those requests intact.
        var skipped = pending.Where(item => unused?.Contains(item.Owner) == true
            && !pending.Any(other => (other.Owner != item.Owner || other.Index != item.Index)
                && Absolute(item.Part.Core, item.Region.Bounds).IntersectsWith(Absolute(other.Part.Core, other.Region.Bounds))))
            .ToArray();
        var work = pending.Except(skipped).ToArray();
        var covers = regions.Select(region => region.Cover.Parts.ToArray()).ToArray();
        foreach (var item in skipped) covers[item.Owner][item.Index] = item.Part with { Patch = new PatchState.NotNeeded() };
        IReadOnlyList<TextRegion> Result() => regions.Select((region, index) => region with { Cover = new RegionCover(covers[index]) }).ToArray();
        if (work.Length == 0) return Result();
        // A merged OCR region can own several original cores; only those cores request patches.
        var requests = work.Select(item => {
            var core = Absolute(item.Part.Core, item.Region.Bounds);
            var lettering = Absolute(item.Part.Lettering, item.Region.Bounds);
            lettering.Offset(-core.X, -core.Y);
            return new TextRegion(item.Region.Text, core) { Cover = RegionCover.Single(
                new CoverPart(new Rectangle(Point.Empty, core.Size), lettering, item.Part.Patch, item.Part.CleaningMaskRef)),
                TitleSubstitution = item.Region.TitleSubstitution };
        }).ToArray();
        var protectedRegions = new List<Rectangle>();
        protectedRegions.AddRange(skipped.Select(item => Absolute(item.Part.Core, item.Region.Bounds)));
        foreach (var (region, owner) in regions.Select((region, owner) => (region, owner)))
        {
            if (region.KeepOriginal || region.Cover.Parts.Count == 0 || string.IsNullOrWhiteSpace(region.Text))
                protectedRegions.Add(region.Bounds);
            else foreach (var (part, index) in region.Cover.Parts.Select((part, index) => (part, index)))
                if (!work.Any(item => item.Owner == owner && item.Index == index))
                    protectedRegions.Add(Absolute(part.Lettering, region.Bounds));
        }
        var stageTrace = BeginStageTrace("inpaint");
        await recognitionGate.WaitAsync(token);
        try
        {
            using var deadline = new CancellationTokenSource(InpaintDeadline);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            try
            {
                var reply = await RecognizeComicAsync(bitmap, "en", false, bounded.Token, requests,
                    null, inpaintOnly: true, protectedRegions: protectedRegions, pageCancellation: token, stageTrace: stageTrace);
                if (reply.Regions.Count != work.Length)
                    throw new InvalidOperationException("Inpainting changed the requested region count.");
                for (int index = 0; index < work.Length; index++)
                {
                    var item = work[index]; var result = reply.Regions[index];
                    if (result.Bounds != requests[index].Bounds || result.Text != requests[index].Text
                        || result.Cover.Parts.Count != 1
                        || result.Cover.Parts[0].Core != new Rectangle(Point.Empty, requests[index].Bounds.Size))
                        throw new InvalidOperationException("Inpainting changed the requested region.");
                    // The request carries no lettering box, so the worker recomputes its own; a box holding ours is the
                    // geometry its patch was cut to. Any other box costs only this item.
                    var returned = Absolute(result.Cover.Parts[0].Lettering, result.Bounds);
                    // The worker's contract (worker.py patch_box): the core widened by max(4, min(w, h) // 8), clipped to the image.
                    var core = requests[index].Bounds;
                    int margin = Math.Max(4, Math.Min(core.Width, core.Height) / 8);
                    var contract = Rectangle.Intersect(Rectangle.Inflate(core, margin, margin), new Rectangle(Point.Empty, bitmap.Size));
                    if (returned.Contains(Absolute(item.Part.Lettering, item.Region.Bounds)) && contract.Contains(returned))
                        covers[item.Owner][item.Index] = item.Part with { Patch = result.Cover.Parts[0].Patch,
                            Cleaning = result.Cover.Parts[0].Cleaning, Lettering = new Rectangle(returned.X - item.Region.Bounds.X,
                                returned.Y - item.Region.Bounds.Y, returned.Width, returned.Height) };
                    else covers[item.Owner][item.Index] = item.Part with {
                        Patch = new PatchState.Missing(PatchFailure.InferenceFailed, "lettering-geometry") };
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                Missing(PatchFailure.DeadlineExceeded);
            }
            catch (Exception error) when (error is Win32Exception or ObjectDisposedException
                or InvalidOperationException or IOException or JsonException
                or KeyNotFoundException or FormatException or ArgumentException)
            {
                token.ThrowIfCancellationRequested();
                // Optional art failure must retain the already translated page and its fitted cover.
                await StopDetectorAsync();
                Missing(PatchFailure.InferenceFailed, error.Message);
            }
            token.ThrowIfCancellationRequested();
            return Result();
        }
        finally { recognitionGate.Release(); }

        void Missing(PatchFailure reason, string? detail = null)
        {
            foreach (var item in work)
                covers[item.Owner][item.Index] = item.Part with { Patch = new PatchState.Missing(reason, detail) };
        }
    }

    private async Task<(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)> RecognizeFrameCoreAsync(
        Bitmap bitmap, string language, CancellationToken token, IReadOnlyList<TextRegion> knownRegions,
        Func<IReadOnlyList<TextRegion>, Task>? progress, bool deferInpainting = false, Rectangle[]? readingScope = null,
        (int Top, int Bottom)? chromeBands = null)
    {
        var stageTrace = BeginStageTrace("ocr");
        await recognitionGate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var vertical = language.Equals("ja-vert", StringComparison.OrdinalIgnoreCase);
            var baseLanguage = language.Split('-')[0];
            var ocrLanguage = new Language(baseLanguage);
            if (vertical || language.EndsWith("-comic", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<Rectangle, IReadOnlyList<TextRegion>>? scriptRegions = null;
                async Task<IReadOnlyList<TextRegion>> ScriptChecked(IReadOnlyList<TextRegion> current)
                {
                    if (baseLanguage != "ja" || vertical || !OcrEngine.IsLanguageSupported(new Language("ja"))
                        || !OcrEngine.IsLanguageSupported(new Language("en"))) return current;
                    if (scriptRegions is null)
                    {
                        scriptRegions = new();
                        var watch = Stopwatch.StartNew(); int candidates = 0, requested = 0, reused = 0;
                        byte[] Pixels(Bitmap image)
                        {
                            int width = image.Width, height = image.Height;
                            var bytes = new byte[checked(width * height * 4)];
                            var data = image.LockBits(new Rectangle(0,0,width,height),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
                            try { for (int y=0;y<height;y++) Marshal.Copy(data.Scan0+y*data.Stride,bytes,y*width*4,width*4); }
                            finally { image.UnlockBits(data); }
                            return bytes;
                        }
                        byte[]? framePixels = null;
                        int frameWidth=bitmap.Width, frameHeight=bitmap.Height;
                        float dpiX=bitmap.HorizontalResolution, dpiY=bitmap.VerticalResolution;
                        // Cloning a decoded full frame repeatedly converts the whole image for each tiny crop.
                        Bitmap Crop(Rectangle bounds) => SourceScriptCrossCheck.CropPixels(framePixels ??= Pixels(bitmap),
                            frameWidth,frameHeight,bounds,dpiX,dpiY);
                        foreach (var region in current)
                        {
                            if (region.PassageId is not null || region.ContainerCompleteness == SourceCompleteness.Complete
                                || region.Bounds.Width < 2.5 * region.Bounds.Height || region.Bounds.Height < 12
                                || region.KeepOriginal) continue;
                            var cropBounds = Rectangle.Intersect(new Rectangle(0,0,bitmap.Width,bitmap.Height),
                                Rectangle.Inflate(region.Bounds, ScrollAlignment.ComicCropPadding,ScrollAlignment.ComicCropPadding));
                            using var originalCrop = Crop(cropBounds);
                            candidates++;
                            var cropPixels = Pixels(originalCrop);
                            if (!SourceScriptCrossCheck.PossibleLatin(cropPixels,originalCrop.Width,originalCrop.Height)
                                && region.Text.Count(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z') < 4) continue;
                            var trim = SourceScriptCrossCheck.TrimPlainBorder(cropPixels, originalCrop.Width, originalCrop.Height,
                                ScrollAlignment.ComicCropPadding);
                            using var crop = originalCrop.Clone(trim, PixelFormat.Format32bppArgb);
                            cropBounds = new Rectangle(cropBounds.X+trim.X,cropBounds.Y+trim.Y,trim.Width,trim.Height);
                            cropPixels = Pixels(crop);
                            var contextBounds = Rectangle.Intersect(new Rectangle(0,0,bitmap.Width,bitmap.Height),
                                Rectangle.Inflate(region.Bounds,region.Bounds.Height,region.Bounds.Height));
                            using var proof = Crop(contextBounds);
                            string contextKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Pixels(proof)))
                                + $":{contextBounds.Width}:{contextBounds.Height}:{region.Bounds.X-contextBounds.X}:{region.Bounds.Y-contextBounds.Y}:{region.Bounds.Width}:{region.Bounds.Height}";
                            string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cropPixels))
                                + $":{cropBounds.Width}:{cropBounds.Height}";
                            IReadOnlyList<TextRegion> Local(IReadOnlyList<TextRegion> lines) => lines.Where(line =>
                                region.Bounds.Contains(cropBounds.X+line.Bounds.X+line.Bounds.Width/2,
                                    cropBounds.Y+line.Bounds.Y+line.Bounds.Height/2)).Select(line => {
                                var box = line.Bounds; box.Offset(cropBounds.X-region.Bounds.X,cropBounds.Y-region.Bounds.Y);
                                box.Intersect(new Rectangle(Point.Empty,region.Bounds.Size));
                                return line with { Bounds = box };
                            }).Where(line => line.Bounds.Width>0 && line.Bounds.Height>0).ToArray();
                            if (!scriptCache.TryGetValue(key,out var reads) && !scriptCache.TryGetValue(contextKey,out reads))
                            {
                                requested++;
                                async Task<IReadOnlyList<TextRegion>[]> Pair(Bitmap image)
                                {
                                    using var other = (Bitmap)image.Clone();
                                    return await Task.WhenAll(RecognizeWindowsAsync(image,"ja",token,separateScripts:true),
                                        RecognizeWindowsAsync(other,"en",token,separateScripts:true));
                                }
                                var pair = await Pair(crop);
                                var native = pair[0]; var english = pair[1]; bool context = false;
                                if (native.Count == 0 && english.Count == 0)
                                {
                                    cropBounds = contextBounds; context = true;
                                    key = contextKey; pair = await Pair(proof); native = pair[0]; english = pair[1];
                                }
                                string? witnessRead = null;
                                var initial = SourceScriptCrossCheck.Apply(region,Local(native),Local(english));
                                if (initial.Count == 1 && initial[0] == region
                                    && SourceScriptCrossCheck.NeedsLatinWitness(Local(native),Local(english))
                                    && File.Exists(Path.Combine(dataPath,"eng.traineddata")))
                                {
                                    var witness = RecognizeTesseract(context ? proof : crop,"en",false,token);
                                    witnessRead = string.Join(" | ",native.Select(line=>line.Text))
                                        + " | Latin witness: " + string.Join(" | ",witness.Select(line=>line.Text));
                                    native = witness;
                                }
                                reads = (native,english,witnessRead,context);
                                if (scriptCache.Count >= SourceStyleCache.MaxEntries) scriptCache.Clear();
                                scriptCache[key] = reads;
                            }
                            else reused++;
                            if (reads.Context) cropBounds = contextBounds;
                            var checkedRegions = SourceScriptCrossCheck.Apply(region,Local(reads.Japanese),Local(reads.English))
                                .Select(item => reads.Witness is { } witness && item.ScriptEvidence is { } evidence
                                    ? item with { ScriptEvidence = evidence with { JapaneseRead = witness } } : item).ToArray();
                            if (checkedRegions.Length != 1 || checkedRegions[0] != region) scriptRegions[region.Bounds] = checkedRegions;
                        }
                        stageTrace?.Invoke("script-check",new { candidates,requested,reused,milliseconds=watch.Elapsed.TotalMilliseconds });
                    }
                    if (scriptRegions.Count == 0) return current;
                    // Build the mapping before first publication; every progressive batch keeps identical geometry.
                    return current.SelectMany(region => scriptRegions.TryGetValue(region.Bounds, out var replacements)
                        ? replacements.Select(item => item with { ScriptEvidence = item.ScriptEvidence! with { OriginalText = region.Text } })
                        : new[] { region }).ToArray();
                }
                Func<IReadOnlyList<TextRegion>, Task>? classifiedProgress = progress is null ? null
                    : async current => await progress(TextRegion.ClassifySourceText(await ScriptChecked(current), language));
                var comic = await RecognizeComicAsync(bitmap, baseLanguage, vertical, token, knownRegions, classifiedProgress,
                    deferInpainting: deferInpainting, readingScope: readingScope, chromeBands: chromeBands, stageTrace: stageTrace);
                return (TextRegion.ClassifySourceText(WithoutContainedDuplicates(await ScriptChecked(comic.Regions)), language), comic.HasOcrInputProof);
            }
            if (!OcrEngine.IsLanguageSupported(ocrLanguage))
                return (TextRegion.ClassifySourceText(ObservedIndependentRegions(bitmap,
                    await Task.Run(() => RecognizeTesseract(bitmap, language, vertical, token), token)), language), false);
            return (TextRegion.ClassifySourceText(ObservedIndependentRegions(bitmap,
                await RecognizeWindowsAsync(bitmap, language, token)), language), false);
        }
        finally { recognitionGate.Release(); }
    }

    // The detector can return one narration twice: a paragraph and, again, one of its columns, or two overlapping
    // fragments that share a column. Keeping both makes two captions fight over one piece of lettering, so a contained
    // repeat is dropped and fragments sharing their boundary text are joined.
    internal static IReadOnlyList<TextRegion> WithoutContainedDuplicates(IReadOnlyList<TextRegion> regions)
    {
        static string Letters(string text) => new(text.Where(char.IsLetterOrDigit).ToArray());
        static long Area(System.Drawing.Rectangle box) => (long)box.Width * box.Height;
        static int SharedBoundary(string first, string second)
        {
            for (int length = Math.Min(first.Length, second.Length); length >= 3; length--)
                if (first.EndsWith(second[..length], StringComparison.Ordinal)) return length;
            return 0;
        }
        var list = regions.ToList();
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int a = 0; a < list.Count && !changed; a++)
                for (int b = 0; b < list.Count && !changed; b++)
                {
                    var first = list[a]; var second = list[b];
                    if (a == b || first.PassageId is not null || second.PassageId is not null) continue;
                    // The kept region inherits the dropped one's cover evidence, so its lettering is still covered.
                    TextRegion Kept(System.Drawing.Rectangle bounds) => first with { Bounds = bounds,
                        Cover = RegionCover.Merge(first.Cover, first.Bounds, second.Cover, second.Bounds, bounds),
                        StripOnly = first.StripOnly && second.StripOnly };
                    long overlap = Area(System.Drawing.Rectangle.Intersect(first.Bounds, second.Bounds));
                    long smaller = Math.Min(Area(first.Bounds), Area(second.Bounds));
                    if (overlap == 0 || overlap < smaller / 4) continue;
                    string own = Letters(second.Text);
                    if (Area(first.Bounds) > Area(second.Bounds) && overlap >= Area(second.Bounds) * 4 / 5 && own.Length >= 2
                        && Letters(first.Text).Contains(own, StringComparison.Ordinal))
                    {
                        list[a] = Kept(first.Bounds); list.RemoveAt(b); changed = true; continue;
                    }
                    // One column read twice, once misread (夢も諦めてメックニュー / 夢も諦めてみじめに出戻り): the boxes
                    // overlap by half and open with the same words. Two captions would block each other into the margin.
                    string theirs = Letters(first.Text);
                    int prefix = 0;
                    while (prefix < Math.Min(theirs.Length, own.Length) && theirs[prefix] == own[prefix]) prefix++;
                    if (prefix >= 3 && overlap * 2 >= smaller && Area(first.Bounds) >= Area(second.Bounds))
                    {
                        list[a] = Kept(first.Bounds); list.RemoveAt(b); changed = true; continue;
                    }
                    if (first.Text == second.Text) continue;
                    int shared = SharedBoundary(first.Text, second.Text);
                    if (shared == 0) continue;
                    var bounds = System.Drawing.Rectangle.Union(first.Bounds, second.Bounds);
                    var evidence = first.SourceEvidenceBounds is { } one && second.SourceEvidenceBounds is { } two
                        ? System.Drawing.Rectangle.Union(System.Drawing.Rectangle.Union(one, two), bounds) : (System.Drawing.Rectangle?)null;
                    first.Ownership?.TakeLabels(); second.Ownership?.TakeLabels();
                    list[a] = Kept(bounds) with { Text = first.Text + second.Text[shared..], SourceEvidenceBounds = evidence, Ownership = null };
                    list.RemoveAt(b); changed = true;
                }
        }
        return list.Count == regions.Count ? regions : list;
    }

    internal static TextRegion[] ObservedIndependentRegions(Bitmap bitmap, IReadOnlyList<TextRegion> regions)
        => regions.Select(region => region with {
            TextCompleteness = region.Bounds.Left <= 0 || region.Bounds.Top <= 0 || region.Bounds.Right >= bitmap.Width || region.Bounds.Bottom >= bitmap.Height
                ? SourceCompleteness.Incomplete : SourceCompleteness.Complete,
            ContainerCompleteness = SourceCompleteness.Unknown,
            MembershipEvidence = region.MembershipEvidence,
            MembershipConfidence = region.MembershipConfidence,
            SourceAssociationId = Convert.ToHexString(ScrollAlignment.FingerprintOcrInputs(bitmap, new[] { region })[0].Hash)
        }).ToArray();

    // Load the session's models before the first page, including Best's inpainter outside the patch deadline.
    public async Task WarmAsync(CancellationToken token)
    {
        using var blank = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(blank)) graphics.Clear(Color.White);
        ThrowIfStopping();
        var stageTrace = BeginStageTrace("warm");
        await recognitionGate.WaitAsync(token);
        try
        {
            await RecognizeComicAsync(blank, "ja", false, token, Array.Empty<TextRegion>(), null, warm: true, stageTrace: stageTrace);
        }
        finally { recognitionGate.Release(); }
    }

    private async Task<(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)> RecognizeComicAsync(Bitmap bitmap,
        string language, bool verticalJapanese, CancellationToken token, IReadOnlyList<TextRegion> knownRegions,
        Func<IReadOnlyList<TextRegion>, Task>? progress, bool warm = false, bool deferInpainting = false,
        bool inpaintOnly = false, IReadOnlyList<Rectangle>? protectedRegions = null, Rectangle[]? readingScope = null,
        (int Top, int Bottom)? chromeBands = null, CancellationToken pageCancellation = default,
        RequestTrace? stageTrace = null, IReadOnlyList<object>? letteringRecovery = null)
    {
        ThrowIfStopping();
        if (!File.Exists(detectorPython) || !File.Exists(detectorWorker) || !File.Exists(detectorModel))
            throw new InvalidOperationException("Local manga detector is missing. Run local-ocr/setup.ps1, then select the installed Python runtime.");
        var imageBounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        if (knownRegions.Count > 4096 || knownRegions.Any(region => region.Bounds.Width <= 0 || region.Bounds.Height <= 0
            || region.Bounds.X < 0 || region.Bounds.Y < 0
            || (long)region.Bounds.X + region.Bounds.Width > imageBounds.Width
            || (long)region.Bounds.Y + region.Bounds.Height > imageBounds.Height
            || string.IsNullOrWhiteSpace(region.Text) || region.Text.Length > 4096))
            throw new ArgumentException("Known OCR regions must have valid image bounds and nonempty text.", nameof(knownRegions));
        bool sentRequest = false;
        try
        {
            // Keep the one-line protocol aligned: a canceled caller leaves its reply for the next request to drain.
            if (pendingDetectorReply is not null)
            {
                var abandoned = pendingDetectorReply;
                if (await abandoned.WaitAsync(token) is null)
                    throw new InvalidOperationException("Local manga detector stopped. " + await detectorErrors!);
                if (ReferenceEquals(pendingDetectorReply, abandoned)) pendingDetectorReply = null;
            }
            token.ThrowIfCancellationRequested();
            Process process;
            lock (detectorLock)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (detectorProcess is null || detectorProcess.HasExited)
                {
                    detectorProcess?.Dispose();
                    var info = new ProcessStartInfo(detectorPython!)
                    {
                        UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                        StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    info.ArgumentList.Add("-u"); info.ArgumentList.Add(detectorWorker!);
                    info.ArgumentList.Add("--model"); info.ArgumentList.Add(detectorModel!);
                    info.Environment[EventLog.Switch] = EventLog.WorkerSwitch;
                    detectorProcess = Process.Start(info) ?? throw new InvalidOperationException("Could not start local manga detector.");
                    ChildProcessJob.Add(detectorProcess);
                    detectorErrors = EventLog.ForwardAsync("ocr", detectorProcess.StandardError);
                    EventLog.Write("app", "ocr.worker-start", new { processId = detectorProcess.Id });
                }
                process = detectorProcess;
            }
            ComicRequest? request = await Task.Run(() => EncodeLetteringRequest(bitmap, language, knownRegions,
                progress is not null, warm, Reading.Inpainting && !deferInpainting, inpaintOnly,
                !warm && !inpaintOnly && Reading.AutoStyling,
                !warm && !inpaintOnly && Reading.Inpainting && CleaningDiagnostics is not null, protectedRegions,
                CleaningDiagnostics is not null && Reading.Inpainting && !deferInpainting, readingScope, chromeBands, letteringRecovery, stageTrace?.Id), token);
            ComicReply? response;
            try
            {
                token.ThrowIfCancellationRequested();
                // A page cancellation must never leave half a JSON line on the warm worker's stdin.
                await process.StandardInput.WriteLineAsync(request.Payload.AsMemory(), CancellationToken.None);
                await process.StandardInput.FlushAsync(CancellationToken.None);
                stageTrace?.Invoke("dispatched", new { inpaintOnly });
                if (inpaintOnly) stageTrace?.Invoke("inpaint-start", null);
                Task<ComicReply?> replyTask;
                lock (detectorLock)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    var ownedRequest = request;
                    var replyImageSize = imageBounds.Size;
                    replyTask = Task.Run(() => ReadDetectorReplyAsync(process, ownedRequest, replyImageSize,
                        !inpaintOnly && !verticalJapanese && language == "ja" && OcrEngine.IsLanguageSupported(new Language("ja")),
                        progress, token, Reading.AutoStyling, stageTrace, inpaintOnly));
                    pendingDetectorReply = replyTask;
                    sentRequest = true;
                    request = null; // The response task owns the mapping until this protocol reply is drained.
                }
                response = await replyTask.WaitAsync(token);
                // Cancellation can win before this continuation runs even when the reader has since
                // completed. Retain that reply so the next request still observes its validation fault.
                if (ReferenceEquals(pendingDetectorReply, replyTask)) pendingDetectorReply = null;
            }
            finally { request?.Dispose(); }
            if (response is null)
                throw new InvalidOperationException("Local manga detector stopped. " + await detectorErrors!);
            if (response.CallbackError is not null)
                throw new ComicProgressCallbackException(response.CallbackError);
            return await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                using var document = JsonDocument.Parse(response.FinalLine);
                if (document.RootElement.TryGetProperty("error", out var error))
                    throw new InvalidOperationException("Local manga detector: " + error.GetString());
                var result = new List<TextRegion>();
                int remainingMaskPixels = response.RemainingMaskPixels;
                int remainingSupportPixels = response.RemainingSupportPixels;
                foreach (var item in document.RootElement.GetProperty("regions").EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    var detected = new Rectangle(item.GetProperty("x").GetInt32(), item.GetProperty("y").GetInt32(),
                        item.GetProperty("width").GetInt32(), item.GetProperty("height").GetInt32());
                    if (detected.Width <= 0 || detected.Height <= 0 || detected.X < 0 || detected.Y < 0
                        || (long)detected.X + detected.Width > imageBounds.Width
                        || (long)detected.Y + detected.Height > imageBounds.Height)
                        throw new InvalidOperationException("Manga detector returned invalid image coordinates.");
                    if (item.TryGetProperty("text", out var recognized))
                    {
                        var recognizedText = recognized.GetString();
                        if (string.IsNullOrWhiteSpace(recognizedText))
                            throw new InvalidOperationException("Local manga recognizer returned empty text.");
                        var parsed = ParseProgressRegion(item, imageBounds.Size, false);
                        var local = parsed.Cover.Parts.SingleOrDefault()?.Lettering;
                        var lettering = local is { } box ? new Rectangle(box.X + detected.X, box.Y + detected.Y, box.Width, box.Height)
                            : (Rectangle?)null;
                        result.Add(parsed with { Cover = ParseCover(item, detected, imageBounds.Size, bitmap),
                            Ownership = response.Ownership is { } masks ? masks[result.Count]
                                : lettering is { } expected ? OwnershipMask.Parse(item, imageBounds.Size, ref remainingMaskPixels,
                                    Reading.AutoStyling, expected, parsed.Bounds, parsed.SourceEvidenceBounds) : null,
                            StyleSupport = response.StyleSupport is { } supports ? supports[result.Count]
                                : lettering is { } expectedSupport ? OwnershipMask.Parse(item, imageBounds.Size, ref remainingSupportPixels,
                                    Reading.AutoStyling, expectedSupport, parsed.Bounds, parsed.SourceEvidenceBounds, "styleSupport") : null });
                        continue;
                    }
                    if (inpaintOnly) throw new InvalidOperationException("Inpainting omitted the requested source text.");
                    var cropBounds = Rectangle.Intersect(imageBounds, Rectangle.Inflate(detected, 8, 8));
                    using var crop = bitmap.Clone(cropBounds, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    var vertical = verticalJapanese && item.GetProperty("vertical").GetBoolean();
                    var words = vertical || !OcrEngine.IsLanguageSupported(new Language(language))
                        ? await Task.Run(() => RecognizeTesseract(crop, language, vertical, token), token)
                        : await RecognizeWindowsAsync(crop, language, token);
                    var text = string.Join(Joiner(language), words.Select(word => word.Text));
                    // Preserve detected blocks even when OCR cannot read them, so overwrite
                    // can keep their source covered instead of exposing an untranslated gap.
                    result.Add(ParseProgressRegion(item, imageBounds.Size, false) with { Text = text, Cover = ParseCover(item, detected, imageBounds.Size, bitmap) });
                }
                TextRegion.ValidatePassages(result);
                if (!inpaintOnly && letteringRecovery is null && !verticalJapanese && language == "ja" && ShouldTryVerticalComicColumns(result, imageBounds.Size)
                    && OcrEngine.IsLanguageSupported(new Language("ja")))
                {
                    var columns = VerticalComicColumns(await RecognizeWindowsAsync(bitmap, "ja", token), imageBounds.Size);
                    if (columns.Length >= 12) return (ObservedIndependentRegions(bitmap, columns), false);
                }
                if (CleaningDiagnostics is not null && Reading.Inpainting && !deferInpainting)
                    CleaningDiagnostics(response.FinalLine);
                return (TextRegion.RetainVerifiedAssociations(result, knownRegions), true);
            }, token);
        }
        catch (ComicProgressCallbackException error)
        {
            ExceptionDispatchInfo.Capture(error.InnerException!).Throw();
            throw;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (inpaintOnly)
            {
                if (sentRequest) await CancelInpaintingAsync(waitForStop: !pageCancellation.IsCancellationRequested);
                else if (!pageCancellation.IsCancellationRequested) await StopDetectorAsync();
            }
            throw;
        }
        catch
        {
            if (inpaintOnly) await StopDetectorAsync(); else StopDetector();
            token.ThrowIfCancellationRequested();
            throw;
        }
    }

    private ComicRequest EncodeComicRequest(Bitmap bitmap, string language,
        IReadOnlyList<TextRegion> knownRegions, bool progressive, bool warm = false, bool inpaint = false,
        bool inpaintOnly = false, bool ownership = false, bool cleaningMasks = false,
        IReadOnlyList<Rectangle>? protectedRegions = null, bool cleaningDiagnostics = false, Rectangle[]? readingScope = null,
        (int Top, int Bottom)? chromeBands = null)
        => EncodeLetteringRequest(bitmap, language, knownRegions, progressive, warm, inpaint, inpaintOnly, ownership,
            cleaningMasks, protectedRegions, cleaningDiagnostics, readingScope, chromeBands);

    private ComicRequest EncodeLetteringRequest(Bitmap bitmap, string language,
        IReadOnlyList<TextRegion> knownRegions, bool progressive, bool warm = false, bool inpaint = false,
        bool inpaintOnly = false, bool ownership = false, bool cleaningMasks = false,
        IReadOnlyList<Rectangle>? protectedRegions = null, bool cleaningDiagnostics = false, Rectangle[]? readingScope = null,
        (int Top, int Bottom)? chromeBands = null, IReadOnlyList<object>? lettering = null, long? id = null)
    {
        if (bitmap.Width < 4 || bitmap.Height < 4 || bitmap.Width > 20000 || bitmap.Height > 20000
            || (long)bitmap.Width * bitmap.Height > 100_000_000)
            throw new ArgumentOutOfRangeException(nameof(bitmap), "Image dimensions must be 4..20000 pixels and at most 100 megapixels.");
        int stride = checked(bitmap.Width * 4);
        long length = checked((long)stride * bitmap.Height);
        string name = "Local\\TsuzukiOcr-" + Guid.NewGuid().ToString("N");
        var mapped = MemoryMappedFile.CreateNew(name, length, MemoryMappedFileAccess.ReadWrite);
        try
        {
            using var view = mapped.CreateViewStream(0, length, MemoryMappedFileAccess.Write);
            var pixels = ArrayPool<byte>.Shared.Rent(stride);
            BitmapData? data = null;
            try
            {
                data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                // LockBits exposes BGRA. Copy logical rows into a packed positive-stride mapping,
                // including alpha, even if the source bitmap has a negative stride.
                for (int y = 0; y < bitmap.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, 0, stride);
                    view.Write(pixels, 0, stride);
                }
                view.Flush();
            }
            finally
            {
                if (data is not null) bitmap.UnlockBits(data);
                ArrayPool<byte>.Shared.Return(pixels);
            }
            var known = knownRegions.Select(region => new { x = region.Bounds.X, y = region.Bounds.Y,
                width = region.Bounds.Width, height = region.Bounds.Height, text = region.Text,
                passageId = region.PassageId, passageOrder = region.PassageOrder, passageCount = region.PassageCount,
                textCompleteness = region.TextCompleteness.ToString(), containerCompleteness = region.ContainerCompleteness.ToString(),
                membershipEvidence = region.MembershipEvidence.ToString(), membershipConfidence = region.MembershipConfidence.ToString(),
                sourceAssociationId = region.SourceAssociationId, stripOnly = region.StripOnly,
                titleSubstitution = region.TitleSubstitution is { } title ? new { from = title.From, to = title.To, score = title.Score, beamScore = title.BeamScore, source = title.Source } : null,
                titleUnreadable = region.TitleUnreadable, recognitionScore = region.RecognitionScore,
                accentLines = region.AccentLines?.Select(line => new { text = line.Text, vertical = line.Vertical,
                    bounds = new[] { line.Bounds.X, line.Bounds.Y, line.Bounds.Width, line.Bounds.Height } }).ToArray(),
                sourceEvidenceBounds = region.SourceEvidenceBounds is { } proof
                    ? new[] { Math.Max(0, proof.X), Math.Max(0, proof.Y), Math.Min(bitmap.Width, proof.Right) - Math.Max(0, proof.X), Math.Min(bitmap.Height, proof.Bottom) - Math.Max(0, proof.Y) } : null }).ToArray();
            var mapping = new { name, width = bitmap.Width, height = bitmap.Height, stride, length,
                pixelFormat = "bgra32" };
            object shape = warm ? new { mapping, language, known, warm = true }
                : progressive ? new { mapping, language, known, progress = true } : new { mapping, language, known };
            var body = JsonSerializer.SerializeToNode(shape)!.AsObject();
            // The worker repeats these on its timing lines, so its work can be matched to the page that asked for it.
            if (id is not null) body["id"] = id;
            if (EventLog.Context is { } owner) { body["gen"] = owner.Gen; body["pass"] = owner.Pass; }
            if (lettering is not null) body["lettering"] = JsonSerializer.SerializeToNode(lettering);
            if (!inpaintOnly && TitleCandidates?.Invoke() is { } titleCandidates)
                body["titleCandidates"] = JsonSerializer.SerializeToNode(titleCandidates.Where(value => value is { Length: >= 2 and <= 24 }).Distinct(StringComparer.Ordinal).Take(8).ToArray());
            // The session asked the worker to rebuild the art under lettering over art.
            if (inpaint) body["inpaint"] = true;
            if (inpaintOnly) body["inpaintOnly"] = true;
            if (ownership) body["ownership"] = true;
            if (cleaningMasks) body["cleaningMasks"] = true;
            if (cleaningDiagnostics) body["cleaningDiagnostics"] = true;
            if (readingScope is not null)
                body["readingScope"] = JsonSerializer.SerializeToNode(readingScope.Select(area =>
                    new[] { area.X, area.Y, area.Width, area.Height }).ToArray());
            if (readingScope is null && chromeBands is { } bands)
                body["chromeBands"] = JsonSerializer.SerializeToNode(new[] { bands.Top, bands.Bottom });
            for (int index = 0; index < knownRegions.Count; index++)
                if (knownRegions[index].Cover.Parts is { Count: 1 } parts && parts[0].CleaningMaskRef is { } maskRef)
                    body["known"]![index]!["cleaningMaskRef"] = maskRef;
            if (protectedRegions is { Count: > 0 })
                body["protectedRegions"] = JsonSerializer.SerializeToNode(protectedRegions.Select(area =>
                    new[] { area.X, area.Y, area.Width, area.Height }).ToArray());
            string payload = body.ToJsonString();
            return new ComicRequest(payload, mapped);
        }
        catch
        {
            mapped.Dispose();
            throw;
        }
    }

    private static async Task<ComicReply?> ReadDetectorReplyAsync(Process process, ComicRequest request, Size image,
        bool suppressGiantProgress, Func<IReadOnlyList<TextRegion>, Task>? progress, CancellationToken callerToken,
        bool retainOwnership, RequestTrace? stageTrace, bool inpaintOnly)
    {
        try
        {
            TextRegion[]? detected = null;
            bool[]? recognized = null;
            int initialReused = 0;
            bool suppressProgress = false;
            Exception? callbackError = null;
            int remainingMaskPixels = OwnershipMask.MaxFramePixels;
            int remainingSupportPixels = OwnershipMask.MaxFramePixels;
            OwnershipMask? Ownership(JsonElement item, TextRegion region)
            {
                if (region.Cover.Parts.SingleOrDefault()?.Lettering is not { } local) return null;
                var lettering = new Rectangle(local.X + region.Bounds.X, local.Y + region.Bounds.Y, local.Width, local.Height);
                return OwnershipMask.Parse(item, image, ref remainingMaskPixels, retainOwnership, lettering,
                    region.Bounds, region.SourceEvidenceBounds);
            }
            OwnershipMask? Support(JsonElement item, TextRegion region)
            {
                if (region.Cover.Parts.SingleOrDefault()?.Lettering is not { } local) return null;
                var lettering = new Rectangle(local.X + region.Bounds.X, local.Y + region.Bounds.Y, local.Width, local.Height);
                return OwnershipMask.Parse(item, image, ref remainingSupportPixels, retainOwnership, lettering,
                    region.Bounds, region.SourceEvidenceBounds, "styleSupport");
            }
            while (true)
            {
                string? line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line is null) return null;
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("Local manga detector returned a malformed response.");
                bool hasRegions = root.TryGetProperty("regions", out var finalRegions);
                bool hasError = root.TryGetProperty("error", out var error);
                bool hasDetected = root.TryGetProperty("detected", out var header);
                bool hasRecognized = root.TryGetProperty("recognized", out var chunk);
                if ((hasRegions ? 1 : 0) + (hasError ? 1 : 0) + (hasDetected ? 1 : 0) + (hasRecognized ? 1 : 0) != 1)
                    throw new InvalidOperationException("Local manga detector returned an ambiguous response.");
                if (hasRegions || hasError)
                {
                    if (hasError)
                    {
                        if (error.ValueKind != JsonValueKind.String || root.EnumerateObject().Count() != 1)
                            throw new InvalidOperationException("Local manga detector returned invalid error metadata.");
                    }
                    else
                    {
                        if (root.EnumerateObject().Any(property => property.Name is not ("regions" or "reused"))
                            || finalRegions.ValueKind != JsonValueKind.Array || finalRegions.GetArrayLength() > 4096)
                            throw new InvalidOperationException("Local manga detector returned invalid final metadata.");
                        if (root.TryGetProperty("reused", out var reused)
                            && (!reused.TryGetInt32(out int reusedCount) || reusedCount < 0
                                || reusedCount > finalRegions.GetArrayLength()))
                            throw new InvalidOperationException("Local manga detector returned invalid reuse metadata.");
                    }
                    if (hasRegions && detected is not null)
                    {
                        if (!root.TryGetProperty("reused", out var reused)
                            || reused.GetInt32() != initialReused)
                            throw new InvalidOperationException("Local manga detector final reuse count did not match detection progress.");
                        ValidateFinalProgress(finalRegions, detected, recognized!, image);
                    }
                    stageTrace?.Invoke("final", new { error = hasError, regions = hasRegions ? finalRegions.GetArrayLength() : 0 });
                    if (inpaintOnly) stageTrace?.Invoke("inpaint-end", new { error = hasError });
                    return new ComicReply(line, callbackError, detected?.Select(region => region.Ownership).ToArray(),
                        detected?.Select(region => region.StyleSupport).ToArray(), remainingMaskPixels, remainingSupportPixels);
                }
                if (progress is null)
                    throw new InvalidOperationException("Local manga detector returned unexpected progress.");
                if (hasDetected)
                {
                    if (root.EnumerateObject().Count() != 1 || detected is not null || header.ValueKind != JsonValueKind.Array
                        || header.GetArrayLength() > 4096)
                        throw new InvalidOperationException("Local manga detector returned invalid detection progress.");
                    detected = header.EnumerateArray().Select(item => {
                        var region = ParseProgressRegion(item, image, true);
                        return region with { Ownership = Ownership(item, region), StyleSupport = Support(item, region) };
                    }).ToArray();
                    TextRegion.ValidatePassages(detected);
                    recognized = detected.Select(region => !string.IsNullOrWhiteSpace(region.Text)).ToArray();
                    initialReused = recognized.Count(value => value);
                    stageTrace?.Invoke("detected", new { regions = detected.Length, reused = initialReused });
                    suppressProgress = suppressGiantProgress && ShouldTryVerticalComicColumns(detected, image);
                    if (!suppressProgress && recognized.Any(value => value))
                        callbackError = await InvokeComicProgressAsync(progress, detected, callerToken, callbackError);
                    continue;
                }
                if (!hasRecognized || root.EnumerateObject().Count() != 1 || detected is null
                    || chunk.ValueKind != JsonValueKind.Array || chunk.GetArrayLength() is < 1 or > 8)
                    throw new InvalidOperationException("Local manga detector returned invalid recognition progress.");
                foreach (var item in chunk.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("index", out var indexValue)
                        || !indexValue.TryGetInt32(out int index) || index < 0 || index >= detected.Length
                        || recognized![index] || !item.TryGetProperty("text", out var textValue)
                        || textValue.ValueKind != JsonValueKind.String)
                        throw new InvalidOperationException("Local manga detector returned an invalid recognition index.");
                    string? text = textValue.GetString();
                    if (string.IsNullOrWhiteSpace(text) || text.Length > 4096)
                        throw new InvalidOperationException("Local manga detector returned invalid recognition text.");
                    var cover = detected[index].Cover;
                    if (item.TryGetProperty("cleaningMaskRef", out var cleaningReference))
                    {
                        string? reference = cleaningReference.ValueKind == JsonValueKind.String
                            && InpaintedArt.IsSha256(cleaningReference.GetString()) ? cleaningReference.GetString() : null;
                        cover = new RegionCover(cover.Parts.Select(part => part with { CleaningMaskRef = reference }).ToArray());
                    }
                    detected[index] = detected[index] with { Text = text, Cover = cover,
                        TitleSubstitution = ParseTitleSubstitution(item, text),
                        AccentLines = ParseAccentLines(item, text, detected[index].Bounds),
                        TitleUnreadable = ParseTitleUnreadable(item), RecognitionScore = ParseRecognitionScore(item),
                        OwnershipReason = OwnershipReason(item) ?? detected[index].OwnershipReason,
                        Ownership = Ownership(item, detected[index]) ?? detected[index].Ownership,
                        StyleSupport = Support(item, detected[index]) ?? detected[index].StyleSupport };
                    recognized[index] = true;
                }
                stageTrace?.Invoke("recognized", new { chunk = chunk.GetArrayLength(), completed = recognized!.Count(value => value), regions = detected.Length });
                if (!suppressProgress)
                    callbackError = await InvokeComicProgressAsync(progress, detected, callerToken, callbackError);
            }
        }
        finally { request.Dispose(); }
    }

    private static string? OwnershipReason(JsonElement item)
    {
        if (!item.TryGetProperty("ownershipReason", out var reason) || reason.ValueKind == JsonValueKind.Null) return null;
        return reason.ValueKind == JsonValueKind.String && reason.GetString() is { Length: <= 128 } value ? value : null;
    }

    internal static TitleSubstitution? ParseTitleSubstitution(JsonElement item, string text)
    {
        if (!item.TryGetProperty("titleSubstitution", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("from", out var from) || from.ValueKind != JsonValueKind.String
            || !value.TryGetProperty("to", out var to) || to.ValueKind != JsonValueKind.String
            || !value.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.String
            || !value.TryGetProperty("score", out var score) || !score.TryGetDouble(out double scoreValue) || !double.IsFinite(scoreValue)
            || !value.TryGetProperty("beamScore", out var beam) || !beam.TryGetDouble(out double beamValue) || !double.IsFinite(beamValue)
            || from.GetString() is not { Length: >= 2 and <= 24 } oldText
            || to.GetString() is not { Length: >= 2 and <= 24 } newText || newText != text
            || source.GetString() is not { Length: >= 1 and <= 128 } origin)
            throw new InvalidOperationException("Invalid title substitution evidence.");
        return new(oldText, newText, scoreValue, beamValue, origin);
    }

    internal static SourceTextLine[]? ParseAccentLines(JsonElement item, string text, Rectangle bounds)
    {
        if (!item.TryGetProperty("accentLines", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 16)
            throw new InvalidOperationException("Invalid accent lines.");
        var lines = new List<SourceTextLine>();
        foreach (var line in value.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.Object || !line.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(t.GetString()) || !line.TryGetProperty("vertical", out var v)
                || v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !line.TryGetProperty("bounds", out var b) || b.ValueKind != JsonValueKind.Array || b.GetArrayLength() != 4
                || b.EnumerateArray().Any(n => !n.TryGetInt32(out _))) throw new InvalidOperationException("Invalid accent line.");
            var coordinates = b.EnumerateArray().Select(n => n.GetInt32()).ToArray();
            var local = new Rectangle(coordinates[0], coordinates[1], coordinates[2], coordinates[3]);
            if (local.X < 0 || local.Y < 0 || local.Width <= 0 || local.Height <= 0
                || (long)local.X + local.Width > bounds.Width || (long)local.Y + local.Height > bounds.Height)
                throw new InvalidOperationException("Accent line outside region.");
            lines.Add(new SourceTextLine(t.GetString()!, local, v.GetBoolean()));
        }
        if (string.Concat(lines.Select(line => line.Text)) != text) throw new InvalidOperationException("Accent lines do not match text.");
        return lines.ToArray();
    }

    internal static bool ParseTitleUnreadable(JsonElement item)
    {
        if (!item.TryGetProperty("titleUnreadable", out var value)) return false;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidOperationException("Invalid title unreadable evidence.");
        return value.GetBoolean();
    }

    internal static double? ParseRecognitionScore(JsonElement item)
    {
        if (!item.TryGetProperty("recognitionScore", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (!value.TryGetDouble(out double score) || !double.IsFinite(score))
            throw new InvalidOperationException("Invalid recognition score.");
        return score;
    }

    private static TextRegion ParseProgressRegion(JsonElement item, Size image, bool requireVertical)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("x", out var xValue)
            || !item.TryGetProperty("y", out var yValue) || !item.TryGetProperty("width", out var widthValue)
            || !item.TryGetProperty("height", out var heightValue)
            || !xValue.TryGetInt32(out int x) || !yValue.TryGetInt32(out int y)
            || !widthValue.TryGetInt32(out int width) || !heightValue.TryGetInt32(out int height))
            throw new InvalidOperationException("Local manga detector returned invalid detection progress metadata.");
        var bounds = new Rectangle(x, y, width, height);
        if (width <= 0 || height <= 0 || x < 0 || y < 0
            || (long)x + width > image.Width || (long)y + height > image.Height)
            throw new InvalidOperationException("Local manga detector returned invalid detection progress coordinates.");
        string text = "";
        if (item.TryGetProperty("text", out var textValue))
        {
            if (textValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(textValue.GetString())
                || textValue.GetString()!.Length > 4096)
                throw new InvalidOperationException("Local manga detector returned invalid reused progress text.");
            text = textValue.GetString()!;
        }
        if (item.TryGetProperty("vertical", out var vertical))
        {
            if (vertical.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException("Local manga detector returned invalid vertical progress metadata.");
        }
        else if (requireVertical && string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("Local manga detector omitted vertical progress metadata.");
        string? passage = null;
        int order = 0, count = 1;
        if (item.TryGetProperty("passageId", out var passageValue))
        {
            if (passageValue.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(passageValue.GetString()) || passageValue.GetString()!.Length > 128)
                throw new InvalidOperationException("Local manga detector returned invalid passage identity.");
            passage = passageValue.GetString();
        }
        if (item.TryGetProperty("passageOrder", out var orderValue) && !orderValue.TryGetInt32(out order)
            || item.TryGetProperty("passageCount", out var countValue) && !countValue.TryGetInt32(out count)
            || count is < 1 or > 16 || order < 0 || order >= count || passage is null && (order != 0 || count != 1))
            throw new InvalidOperationException("Local manga detector returned invalid passage membership.");
        T Evidence<T>(string key) where T : struct, Enum
        {
            if (!item.TryGetProperty(key, out var value)) return default;
            if (value.ValueKind != JsonValueKind.String || !Enum.TryParse<T>(value.GetString(), out var parsed)
                || !Enum.IsDefined(parsed) || value.GetString() != parsed.ToString()) throw new InvalidOperationException("Invalid passage source evidence.");
            return parsed;
        }
        string? association = null;
        if (item.TryGetProperty("sourceAssociationId", out var associationValue) && associationValue.ValueKind != JsonValueKind.Null)
        {
            if (associationValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(associationValue.GetString())
                || associationValue.GetString()!.Length > 128) throw new InvalidOperationException("Invalid source association.");
            association = associationValue.GetString();
        }
        Rectangle? evidenceBounds = null;
        if (item.TryGetProperty("sourceEvidenceBounds", out var evidenceValue) && evidenceValue.ValueKind != JsonValueKind.Null)
        {
            if (evidenceValue.ValueKind != JsonValueKind.Array || evidenceValue.GetArrayLength() != 4
                || evidenceValue.EnumerateArray().Any(value => !value.TryGetInt32(out _)))
                throw new InvalidOperationException("Invalid source evidence bounds.");
            int[] values = evidenceValue.EnumerateArray().Select(value => value.GetInt32()).ToArray();
            var proof = new Rectangle(values[0], values[1], values[2], values[3]);
            if (proof.X < 0 || proof.Y < 0 || proof.Width <= 0 || proof.Height <= 0
                || (long)proof.X + proof.Width > image.Width || (long)proof.Y + proof.Height > image.Height
                || (long)proof.Width * proof.Height > 2_000_000 || !proof.Contains(bounds))
                throw new InvalidOperationException("Invalid source evidence bounds.");
            evidenceBounds = proof;
        }
        bool stripOnly = false;
        if (item.TryGetProperty("stripOnly", out var stripValue))
        {
            if (stripValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException("Invalid strip detection provenance.");
            stripOnly = stripValue.GetBoolean();
        }
        return new TextRegion(text, bounds, passage, order, count,
            Evidence<SourceCompleteness>("textCompleteness"), Evidence<SourceCompleteness>("containerCompleteness"),
            Evidence<PassageMembershipEvidence>("membershipEvidence"), Evidence<PassageMembershipConfidence>("membershipConfidence"),
            association, evidenceBounds) { Cover = ParseCover(item, bounds, image, null), StripOnly = stripOnly,
                OwnershipReason = OwnershipReason(item), TitleSubstitution = ParseTitleSubstitution(item, text),
                TitleUnreadable = ParseTitleUnreadable(item), RecognitionScore = ParseRecognitionScore(item),
                AccentLines = ParseAccentLines(item, text, bounds) };
    }

    // Progress (art null) only says whether a patch is needed; a final reply must end each needed patch delivered or
    // missing. A patch that fails validation is that region's missing art, never a protocol error.
    private static RegionCover ParseCover(JsonElement item, Rectangle bounds, Size image, Bitmap? art)
    {
        if (!item.TryGetProperty("needsPatch", out var needsPatch)) return RegionCover.Unassessed;
        static InvalidOperationException Invalid() => new("Local manga detector returned invalid patch evidence.");
        if (needsPatch.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !item.TryGetProperty("letteringBounds", out var letteringValue) || letteringValue.ValueKind != JsonValueKind.Array
            || letteringValue.GetArrayLength() != 4 || letteringValue.EnumerateArray().Any(value => !value.TryGetInt32(out _)))
            throw Invalid();
        int[] values = letteringValue.EnumerateArray().Select(value => value.GetInt32()).ToArray();
        var lettering = new Rectangle(values[0], values[1], values[2], values[3]);
        if (!lettering.Contains(bounds) || !new Rectangle(Point.Empty, image).Contains(lettering)) throw Invalid();
        bool hasArt = item.TryGetProperty("inpaint", out var payload);
        bool hasMissing = item.TryGetProperty("patchMissing", out var missing);
        string? maskRef = item.TryGetProperty("cleaningMaskRef", out var reference)
            && reference.ValueKind == JsonValueKind.String && InpaintedArt.IsSha256(reference.GetString()) ? reference.GetString() : null;
        JsonElement? cleaning = item.TryGetProperty("cleaning", out var cleaningValue) ? cleaningValue : null;
        CleaningInfo? info = InpaintedArt.ReadCleaningInfo(cleaning);
        PatchState patch;
        if (art is null) patch = needsPatch.GetBoolean() ? new PatchState.Pending() : new PatchState.NotNeeded();
        else if (!needsPatch.GetBoolean()) patch = hasArt || hasMissing ? throw Invalid() : new PatchState.NotNeeded();
        else if (hasArt == hasMissing) throw Invalid();
        else if (hasArt) patch = InpaintedArt.Accept(art, lettering, payload, cleaning, maskRef);
        else patch = new PatchState.Missing((missing.ValueKind == JsonValueKind.String ? missing.GetString() : null) switch
        {
            "disabled" => PatchFailure.Disabled,
            "weights-missing" => PatchFailure.WeightsMissing,
            "load-failed" => PatchFailure.LoadFailed,
            "not-produced" => PatchFailure.NotProduced,
            "inference-failed" => PatchFailure.InferenceFailed,
            _ => throw Invalid()
        });
        if (patch is PatchState.Missing { Reason: PatchFailure.Rejected }) info = null;
        return RegionCover.Single(new CoverPart(new Rectangle(Point.Empty, bounds.Size),
            new Rectangle(lettering.X - bounds.X, lettering.Y - bounds.Y, lettering.Width, lettering.Height), patch, maskRef, info));
    }

    private static async Task<Exception?> InvokeComicProgressAsync(Func<IReadOnlyList<TextRegion>, Task> progress,
        TextRegion[] detected, CancellationToken callerToken, Exception? previousError)
    {
        if (previousError is not null || callerToken.IsCancellationRequested) return previousError;
        try { await progress(detected.ToArray()).ConfigureAwait(false); }
        catch (Exception) when (callerToken.IsCancellationRequested) { return previousError; }
        catch (Exception error) { return error; }
        return null;
    }

    private static void ValidateFinalProgress(JsonElement finalRegions, TextRegion[] detected, bool[] recognized, Size image)
    {
        if (finalRegions.ValueKind != JsonValueKind.Array || finalRegions.GetArrayLength() != detected.Length)
            throw new InvalidOperationException("Local manga detector final response did not match detection progress.");
        int index = 0;
        foreach (var item in finalRegions.EnumerateArray())
        {
            var final = ParseProgressRegion(item, image, false);
            bool finalRecognized = !string.IsNullOrWhiteSpace(final.Text);
            if (final.Bounds != detected[index].Bounds || final.PassageId != detected[index].PassageId
                || final.PassageOrder != detected[index].PassageOrder || final.PassageCount != detected[index].PassageCount
                || final.TextCompleteness != detected[index].TextCompleteness || final.ContainerCompleteness != detected[index].ContainerCompleteness
                || final.MembershipEvidence != detected[index].MembershipEvidence || final.MembershipConfidence != detected[index].MembershipConfidence
                || final.SourceAssociationId != detected[index].SourceAssociationId || final.SourceEvidenceBounds != detected[index].SourceEvidenceBounds
                || final.StripOnly != detected[index].StripOnly
                || final.TitleSubstitution != detected[index].TitleSubstitution
                || final.TitleUnreadable != detected[index].TitleUnreadable || final.RecognitionScore != detected[index].RecognitionScore
                || !(final.AccentLines ?? Array.Empty<SourceTextLine>()).SequenceEqual(detected[index].AccentLines ?? Array.Empty<SourceTextLine>())
                || !final.Cover.Parts.Select(part => part.Lettering).SequenceEqual(detected[index].Cover.Parts.Select(part => part.Lettering))
                || recognized[index] != finalRecognized
                || recognized[index] && final.Text != detected[index].Text)
                throw new InvalidOperationException("Local manga detector final response did not match recognition progress.");
            index++;
        }
    }

    internal static bool ShouldTryVerticalComicColumns(IReadOnlyList<TextRegion> regions, Size image)
        => regions.Count == 0 || regions.Any(region => region.Bounds.Width > image.Width / 6
            && region.Bounds.Height > image.Height / 6);

    private async Task CancelInpaintingAsync(bool waitForStop)
    {
        Process? process;
        Task<ComicReply?>? reply;
        lock (detectorLock) { process = detectorProcess; reply = pendingDetectorReply; }
        if (process is null || reply is null) return;
        try
        {
            await process.StandardInput.WriteLineAsync("{\"cancel\":true}".AsMemory(), CancellationToken.None);
            await process.StandardInput.FlushAsync(CancellationToken.None);
            var drain = DrainAsync();
            pendingDetectorReply = drain;
            // Navigation releases the page immediately; the next OCR request drains both protocol replies.
            if (!waitForStop) return;
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await drain.WaitAsync(grace.Token);
            if (ReferenceEquals(pendingDetectorReply, drain)) pendingDetectorReply = null;
        }
        catch (Exception error) when (error is OperationCanceledException or IOException
            or InvalidOperationException or Win32Exception or JsonException)
        {
            await StopDetectorAsync();
        }

        async Task<ComicReply?> DrainAsync()
        {
            var response = await reply;
            if (response is null)
                throw new IOException("Local manga detector stopped before canceling inpainting.");
            string? line = await process.StandardOutput.ReadLineAsync();
            using var ack = JsonDocument.Parse(line ?? "null");
            if (ack.RootElement.ValueKind != JsonValueKind.Object
                || ack.RootElement.EnumerateObject().Count() != 1
                || !ack.RootElement.TryGetProperty("canceled", out var canceled)
                || canceled.ValueKind != JsonValueKind.True)
                throw new InvalidOperationException("Local manga detector did not acknowledge canceled inpainting.");
            return response;
        }
    }

    private async Task StopDetectorAsync()
    {
        Process? process;
        Task<ComicReply?>? reply;
        lock (detectorLock)
        {
            process = detectorProcess; reply = pendingDetectorReply;
            detectorProcess = null; pendingDetectorReply = null;
        }
        try
        {
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
            // The reader owns the mapped capture. Drain it before the next page can use the GPU.
            if (reply is not null)
                try { await reply; } catch (Exception) { }
        }
        finally { process?.Dispose(); }
    }

    private void StopDetector()
    {
        lock (detectorLock)
        {
            if (detectorProcess is null)
            {
                pendingDetectorReply = null;
                return;
            }
            try { if (!detectorProcess.HasExited) detectorProcess.Kill(true); }
            catch (InvalidOperationException) { }
            detectorProcess.Dispose();
            detectorProcess = null;
            pendingDetectorReply = null;
        }
    }
    private async Task<IReadOnlyList<TextRegion>> RecognizeWindowsAsync(Bitmap bitmap, string language, CancellationToken token,
        bool separateScripts = false)
    {
        if (!engines.TryGetValue(language, out var engine))
        {
            engine = OcrEngine.TryCreateFromLanguage(new Language(language))
                ?? throw new InvalidOperationException($"Windows OCR for '{language}' is not installed.");
            engines[language] = engine;
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Bmp);
        stream.Position = 0;
        using var randomStream = stream.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(randomStream).AsTask(token);
        var scale = Math.Min(1, OcrEngine.MaxImageDimension / (double)Math.Max(bitmap.Width, bitmap.Height));
        var width = Math.Max(1, (uint)Math.Floor(bitmap.Width * scale));
        var height = Math.Max(1, (uint)Math.Floor(bitmap.Height * scale));
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform { ScaledWidth = width, ScaledHeight = height },
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(token);
        var result = await engine!.RecognizeAsync(softwareBitmap).AsTask(token);


        var lines = new List<TextRegion>();
        var joiner = Joiner(language);
        var imageBounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        foreach (var line in result.Lines)
        {
            TextRegion? segment = null;
            foreach (var word in line.Words)
            {
                bool nativeWord = TextRegion.ClassifySourceText(word.Text, "ja") != SourceTextDisposition.LatinKept;
                if (separateScripts && segment is not null
                    && (TextRegion.ClassifySourceText(segment.Text, "ja") != SourceTextDisposition.LatinKept) != nativeWord)
                { lines.Add(segment); segment = null; }
                var rect = word.BoundingRect;
                var bounds = OcrGeometry.ToSourceBounds(new System.Windows.Rect(rect.X, rect.Y, rect.Width, rect.Height),
                    new Size((int)width, (int)height), bitmap.Size, result.TextAngle ?? 0);
                AppendWord(lines, ref segment, new TextRegion(word.Text, bounds, MembershipEvidence: PassageMembershipEvidence.IndependentDetection, MembershipConfidence: PassageMembershipConfidence.Confirmed), separateScripts && !nativeWord ? " " : joiner, false);
            }
            if (segment is not null)
                lines.Add(segment);
        }
        token.ThrowIfCancellationRequested();
        return separateScripts ? lines : GroupLines(lines, joiner);
    }

    private IReadOnlyList<TextRegion> RecognizeTesseract(Bitmap bitmap, string language, bool vertical, CancellationToken token)
    {
        var model = language.ToLowerInvariant().Split('-')[0] switch
        {
            "ja" => vertical ? "jpn_vert" : "jpn",
            "ko" => "kor",
            "th" => "tha",
            "en" => "eng",
            _ => throw new InvalidOperationException($"No local OCR model is configured for '{language}'.")
        };
        if (!File.Exists(Path.Combine(dataPath, model + ".traineddata")))
            throw new InvalidOperationException($"Local OCR model '{model}' is missing. Run scripts/setup-ocr.ps1, then rebuild, or copy {model}.traineddata into {dataPath}.");
        if (fallbackLanguage != model)
        {
            fallbackEngine?.Dispose();
            fallbackEngine = null;
            fallbackLanguage = null;
            fallbackEngine = new TesseractEngine(dataPath, model, EngineMode.LstmOnly);
            fallbackLanguage = model;
        }
        token.ThrowIfCancellationRequested();
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Bmp);
        using var pix = Pix.LoadFromMemory(stream.ToArray());
        // Explicit vertical layout preserves top-to-bottom glyph order. Spatial grouping below separates bubbles.
        using var page = fallbackEngine!.Process(pix, vertical ? PageSegMode.SingleBlockVertText : PageSegMode.SparseText);
        using var iterator = page.GetIterator();
        var lines = new List<TextRegion>();
        var joiner = Joiner(language);
        var imageBounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        TextRegion? segment = null;
        iterator.Begin();
        do
        {
            token.ThrowIfCancellationRequested();
            if (iterator.IsAtBeginningOf(PageIteratorLevel.TextLine) && segment is not null)
            {
                lines.Add(segment);
                segment = null;
            }
            var text = iterator.GetText(PageIteratorLevel.Word)?.Trim();
            if (!string.IsNullOrWhiteSpace(text) && iterator.TryGetBoundingBox(PageIteratorLevel.Word, out var rect))
            {
                var bounds = Rectangle.Intersect(imageBounds, new Rectangle(rect.X1, rect.Y1, rect.Width, rect.Height));
                AppendWord(lines, ref segment, new TextRegion(text, bounds, MembershipEvidence: PassageMembershipEvidence.IndependentDetection, MembershipConfidence: PassageMembershipConfidence.Confirmed), joiner, vertical);
            }
        } while (iterator.Next(PageIteratorLevel.Word));
        if (segment is not null)
            lines.Add(segment);
        token.ThrowIfCancellationRequested();
        return GroupLines(lines, joiner, vertical);
    }

    private static string Joiner(string language) => language.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
        || language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
        || language.StartsWith("th", StringComparison.OrdinalIgnoreCase) ? "" : " ";

    internal static TextRegion[] VerticalComicColumns(IReadOnlyList<TextRegion> regions, Size image)
        => regions.Where(region => region.Bounds.Width >= image.Width / 110
                && region.Bounds.Width <= image.Width / 35
                && region.Bounds.Height >= Math.Max(image.Height / 18, region.Bounds.Width * 2)
                && region.Text.Count(character => character is >= '\u3040' and <= '\u30ff'
                    or >= '\u3400' and <= '\u9fff') >= 2)
            .OrderByDescending(region => region.Bounds.Left).ToArray();

    private static void AppendWord(List<TextRegion> lines, ref TextRegion? segment, TextRegion word, string joiner, bool vertical)
    {
        var bounds = word.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0 || string.IsNullOrWhiteSpace(word.Text))
            return;
        // Both engines can emit two speech bubbles as one line. Split large whitespace gaps.
        if (segment is not null)
        {
            var previous = segment.Bounds;
            var gap = vertical ? Math.Max(bounds.Top - previous.Bottom, previous.Top - bounds.Bottom)
                : Math.Max(bounds.Left - previous.Right, previous.Left - bounds.Right);
            var thickness = vertical ? Math.Max(previous.Width, bounds.Width) : Math.Max(previous.Height, bounds.Height);
            if (gap > 1.5 * thickness)
            {
                lines.Add(segment);
                segment = null;
            }
        }
        segment = segment is null ? word : segment with { Text = segment.Text + joiner + word.Text, Bounds = Rectangle.Union(segment.Bounds, bounds) };
    }

    public static IReadOnlyList<TextRegion> GroupLines(IEnumerable<TextRegion> lines, string joiner = " ", bool vertical = false)
    {
        // Rotate geometry for right-to-left vertical columns, then restore physical image bounds.
        if (vertical)
            return GroupLines(lines.Select(line => line with { Bounds =
                    new Rectangle(line.Bounds.Top, -line.Bounds.Right, line.Bounds.Height, line.Bounds.Width) }), joiner)
                .Select(block => block with { Bounds =
                    new Rectangle(-block.Bounds.Bottom, block.Bounds.Left, block.Bounds.Height, block.Bounds.Width) }).ToArray();
        var blocks = new List<TextRegion>();
        var lastLines = new List<Rectangle>();
        // ponytail: conservative O(n^2) geometry handles separated text; touching speech bubbles need image-based bubble segmentation.
        foreach (var line in lines.Where(line => !string.IsNullOrWhiteSpace(line.Text)
                     && line.Bounds.Width > 0 && line.Bounds.Height > 0).OrderBy(line => line.Bounds.Top).ThenBy(line => line.Bounds.Left))
        {
            var match = -1;
            var closestGap = double.MaxValue;
            for (var i = 0; i < blocks.Count; i++)
            {
                var previous = lastLines[i];
                var gap = line.Bounds.Top - previous.Bottom;
                var minHeight = Math.Min(previous.Height, line.Bounds.Height);
                var overlap = Math.Min(previous.Right, line.Bounds.Right) - Math.Max(previous.Left, line.Bounds.Left);
                var centerDifference = Math.Abs((previous.Left + previous.Width / 2.0) - (line.Bounds.Left + line.Bounds.Width / 2.0));
                if (gap >= -0.15 * minHeight && gap <= 0.8 * minHeight && gap < closestGap
                    && Math.Max(previous.Height, line.Bounds.Height) <= minHeight * 1.6
                    && overlap >= Math.Min(previous.Width, line.Bounds.Width) * 0.55
                    && (centerDifference <= Math.Max(minHeight * 0.8, Math.Max(previous.Width, line.Bounds.Width) * 0.25)
                        || Math.Abs(previous.Left - line.Bounds.Left) <= minHeight * 0.5
                        || Math.Abs(previous.Right - line.Bounds.Right) <= minHeight * 0.5))
                {
                    match = i;
                    closestGap = gap;
                }
            }
            if (match < 0)
            {
                blocks.Add(line);
                lastLines.Add(line.Bounds);
            }
            else
            {
                var block = blocks[match];
                blocks[match] = block with { Text = block.Text + joiner + line.Text, Bounds = Rectangle.Union(block.Bounds, line.Bounds),
                    MembershipConfidence = PassageMembershipConfidence.Confirmed, MembershipEvidence = PassageMembershipEvidence.NativeParagraph };
                lastLines[match] = line.Bounds;
            }
        }
        return blocks;
    }

    public static void SelfCheck()
    {
        OcrGeometry.SelfCheck();
        const string passageJson = "[{\"x\":1,\"y\":1,\"width\":10,\"height\":10,\"text\":\"first\",\"passageId\":\"chain\",\"passageOrder\":0,\"passageCount\":2},{\"x\":1,\"y\":21,\"width\":10,\"height\":10,\"text\":\"second\",\"passageId\":\"chain\",\"passageOrder\":1,\"passageCount\":2}]";
        using (var passage = JsonDocument.Parse(passageJson))
        {
            var parts = passage.RootElement.EnumerateArray().Select(item => ParseProgressRegion(item, new Size(50, 50), false)).ToArray();
            TextRegion.ValidatePassages(parts);
            ValidateFinalProgress(passage.RootElement, parts, new[] { true, true }, new Size(50, 50));
            try
            {
                ValidateFinalProgress(passage.RootElement, new[] { parts[0] with { PassageOrder = 1 }, parts[1] },
                    new[] { true, true }, new Size(50, 50));
                throw new Exception("Changed final passage membership was accepted.");
            }
            catch (InvalidOperationException) { }
        }
        var indexColumns = Enumerable.Range(0, 13)
            .Select(i => new TextRegion("目次", new Rectangle(100 + i * 50, 100, 48, 300)))
            .Concat(Enumerable.Range(0, 13).Select(i => new TextRegion("ふりがな", new Rectangle(110 + i * 50, 100, 12, 180))))
            .ToArray();
        if (VerticalComicColumns(indexColumns, new Size(3840, 2088)).Length != 13)
            throw new InvalidOperationException("Vertical index fallback must exclude ruby annotations.");
        var grouped = GroupLines(new[]
        {
            new TextRegion("left one", new Rectangle(20, 20, 120, 20)),
            new TextRegion("right one", new Rectangle(250, 20, 120, 20)),
            new TextRegion("left two", new Rectangle(30, 48, 100, 20)),
            new TextRegion("right two", new Rectangle(260, 48, 100, 20)),
            new TextRegion("separate below", new Rectangle(20, 150, 120, 20)),
            new TextRegion("", new Rectangle(20, 70, 120, 20))
        });
        if (grouped.Count != 3 || grouped[0].Text != "left one left two"
            || grouped[1].Text != "right one right two" || grouped[0].Bounds != new Rectangle(20, 20, 120, 48))
            throw new InvalidOperationException("OCR grouping mixed separate bubbles or lost text bounds.");
        var japanese = GroupLines(new[]
        {
            new TextRegion("\u3053\u3093\u306b\u3061\u306f", new Rectangle(-100, 20, 100, 20)),
            new TextRegion("\u4e16\u754c", new Rectangle(-90, 45, 80, 20))
        }, "");
        if (japanese.Count != 1 || japanese[0].Text != "\u3053\u3093\u306b\u3061\u306f\u4e16\u754c" || japanese[0].Bounds.Left != -100)
            throw new InvalidOperationException("OCR grouping corrupted Japanese spacing or negative coordinates.");
        var vertical = GroupLines(new[]
        {
            new TextRegion("second", new Rectangle(70, 20, 20, 100)),
            new TextRegion("first", new Rectangle(100, 20, 20, 100)),
            new TextRegion("other bubble", new Rectangle(250, 200, 20, 100))
        }, "", true);
        if (!vertical.Any(region => region.Text == "firstsecond" && region.Bounds == new Rectangle(70, 20, 50, 100))
            || vertical.Count != 2)
            throw new InvalidOperationException("Vertical OCR grouping lost right-to-left reading order.");
        var split = new List<TextRegion>();
        TextRegion? segment = null;
        AppendWord(split, ref segment, new TextRegion("one", new Rectangle(10, 10, 30, 20)), " ", false);
        AppendWord(split, ref segment, new TextRegion("two", new Rectangle(200, 10, 30, 20)), " ", false);
        if (split.Count != 1 || split[0].Text != "one" || segment?.Text != "two")
            throw new InvalidOperationException("OCR word segmentation joined separate bubbles.");
    }

    private void ThrowIfStopping()
    {
        lock (detectorLock) ObjectDisposedException.ThrowIf(disposed || shuttingDown, this);
    }

    // The acknowledged stop: the worker ends the abandoned page, releases its models and says so before stdin closes.
    public async ValueTask DisposeAsync()
    {
        Task<WorkerShutdown> shutdown;
        lock (detectorLock)
        {
            shuttingDown = true;
            shutdown = shutdownTask ??= ShutdownAsync();
        }
        Shutdown = await shutdown;
    }

    private async Task<WorkerShutdown> ShutdownAsync()
    {
        var watch = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(ShutdownDeadline);
        bool gated = false;
        WorkerShutdown Failed(string failure)
        {
            StopDetector();
            return new WorkerShutdown("failed", Failure: failure, Elapsed: watch.Elapsed);
        }
        try
        {
            await recognitionGate.WaitAsync(deadline.Token);
            gated = true;
            Process? process;
            lock (detectorLock) process = disposed ? null : detectorProcess;
            if (process is null) return new WorkerShutdown("not-started", Elapsed: watch.Elapsed);
            if (process.HasExited) return Failed("worker-exited");
            await process.StandardInput.WriteLineAsync("{\"unload\":true}").WaitAsync(deadline.Token);
            await process.StandardInput.FlushAsync().WaitAsync(deadline.Token);
            if (pendingDetectorReply is { } abandoned && await abandoned.WaitAsync(deadline.Token) is null)
                return Failed("worker-exited");
            pendingDetectorReply = null;
            string? line = await process.StandardOutput.ReadLineAsync().WaitAsync(deadline.Token);
            if (line is null) return Failed("worker-exited");
            if (ParseUnloaded(line) is not { } unloaded) return Failed("malformed-ack");
            process.StandardInput.Close();
            using (var exit = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                try { await process.WaitForExitAsync(exit.Token); }
                catch (OperationCanceledException) { }
            StopDetector();
            return unloaded with { Elapsed = watch.Elapsed };
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return Failed("timeout"); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { return Failed("worker-exited"); }
        catch (Exception error) when (error is InvalidOperationException or JsonException) { return Failed("malformed-ack"); }
        finally
        {
            lock (detectorLock) disposed = true;
            fallbackEngine?.Dispose();
            fallbackEngine = null;
            if (gated) recognitionGate.Release();
        }
    }

    // Only this parser accepts "unloaded"; during a page it stays a protocol error.
    private static WorkerShutdown? ParseUnloaded(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1
            || !root.TryGetProperty("unloaded", out var ack) || ack.ValueKind != JsonValueKind.Object
            || !ack.TryGetProperty("modelReleased", out var released)
            || released.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return null;
        bool Bytes(string key, out long? value)
        {
            value = null;
            if (!ack.TryGetProperty(key, out var element)) return false;
            if (element.ValueKind == JsonValueKind.Null) return true;
            if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out long bytes) || bytes < 0) return false;
            value = bytes;
            return true;
        }
        return Bytes("reservedBytesBefore", out var before) && Bytes("reservedBytesAfter", out var after)
            ? new WorkerShutdown("unloaded", released.GetBoolean(), before, after) : null;
    }

    // Emergency stop: kills the worker without asking it to release anything.
    public void Dispose()
    {
        lock (detectorLock)
        {
            if (disposed) return;
            disposed = true;
        }
        StopDetector();
        fallbackEngine?.Dispose();
        fallbackEngine = null;
    }

    private sealed record ComicRequest(string Payload, MemoryMappedFile Mapping) : IDisposable
    {
        public void Dispose() => Mapping.Dispose();
    }

    private sealed record ComicReply(string FinalLine, Exception? CallbackError, OwnershipMask?[]? Ownership,
        OwnershipMask?[]? StyleSupport, int RemainingMaskPixels, int RemainingSupportPixels);

    private sealed class ComicProgressCallbackException(Exception innerException) : Exception(null, innerException);
}

/// <summary>How the OCR worker stopped. Outcome: "unloaded" | "not-started" | "failed"; Failure: "timeout" |
/// "malformed-ack" | "worker-exited". Only "unloaded" means the worker acknowledged releasing its models.</summary>
public sealed record WorkerShutdown(string Outcome, bool ModelReleased = false,
    long? ReservedBytesBefore = null, long? ReservedBytesAfter = null, string? Failure = null, TimeSpan Elapsed = default);


