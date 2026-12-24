using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using PageFrame = Tsuzuki.Local.LiveTranslationSession.TranslatedFrame;

namespace Tsuzuki.Local;

/// <summary>What a pass asks of the window. Members may be called from any thread. "Still the page on screen" is tested on
/// the UI thread, in the same item as the change it guards.</summary>
internal interface IPageView
{
    /// <summary>The page generation on screen. A pass of another generation stops.</summary>
    int Generation { get; }
    void Status(string text);
    Task<SourceStyleEvidence?[]> EvidenceAsync(BitmapSource frame, IReadOnlyList<TextRegion> regions, CancellationToken token, bool recovered = false);
    Task<PreparedCaptionStyles> PrepareAsync(BitmapSource frame, IReadOnlyList<TextRegion> regions, IReadOnlyList<string> targets,
        IReadOnlyList<SourceStyleEvidence?> evidence, CancellationToken token, IReadOnlyList<TextRegion>? retainedRegions = null,
        PreparedCaptionStyles? retained = null);
    /// <summary>Whether a preparation was measured for the display the captions are on now.</summary>
    bool Fits(PreparedCaptionStyles? prepared);
    Task KeepCalibrationAsync(BitmapSource previous, BitmapSource frame, IReadOnlyList<TextRegion> regions, CancellationToken token);
    /// <summary>Hands a page state to the capture loop.</summary>
    Task PublishAsync(PageFrame page, CancellationToken token);
    /// <summary>Hands a page state over and draws it. True when a draw was tried.</summary>
    Task<bool> PresentAsync(PageFrame page, bool publish, CancellationToken token);
    /// <summary>Marks the regions still to be translated, for the styles that do not hide the source.</summary>
    Task PresentPendingAsync(PageFrame page, CancellationToken token);
    /// <summary>The regions whose rebuilt art the last draw would not use. Draws the page first if it is told to, in the same
    /// item, because it reads what that draw left.</summary>
    Task<IReadOnlySet<int>> UnusedCleaningAsync(PageFrame page, bool draw, CancellationToken token);
    Task ClearAsync(string reason, CancellationToken token);
    /// <summary>How busy the UI thread was since the pass began, for the log.</summary>
    object? UiTime();
}

/// <summary>What a pass knows about its page at one moment. A change makes a new one, so any thread may read the one it holds.</summary>
internal sealed record PageState(IReadOnlyList<TextRegion> Regions, IReadOnlyList<string> Translations,
    IReadOnlyList<CanonicalPassageResult> Passages, IReadOnlyList<SourceStyleEvidence?> Styles, PreparedCaptionStyles? Captions)
{
    internal static readonly PageState Unread = new(Array.Empty<TextRegion>(), Array.Empty<string>(),
        Array.Empty<CanonicalPassageResult>(), Array.Empty<SourceStyleEvidence?>(), null);

    /// <summary>Rises with every change of the region list; 0 until the first list.</summary>
    internal int Revision { get; private init; }
    /// <summary>The revision that last gave the regions new indices.</summary>
    internal int Numbered { get; private init; }

    internal int Translated => Passages.SelectMany(passage => passage.RegionIndices).Distinct().Count();
    internal string[] Targets() => SubtitleOverlay.CaptionTargets(Regions, Translations, Passages);

    private PageState List(IReadOnlyList<TextRegion> regions) => this with { Regions = regions, Revision = Revision + 1 };
    private PageState Restart(IReadOnlyList<TextRegion> regions) => Unread with {
        Regions = regions, Translations = new string[regions.Count], Revision = Revision + 1, Numbered = Revision + 1 };

    /// <summary>One snapshot of the reader: the same regions, more of them with text.</summary>
    internal PageState Read(IReadOnlyList<TextRegion> regions)
    {
        if (Revision == 0) return Restart(regions);
        if (Regions.Count != regions.Count) throw new InvalidOperationException("Progressive OCR changed the detected region count.");
        for (int index = 0; index < regions.Count; index++)
            if (Regions[index].Bounds != regions[index].Bounds)
                throw new InvalidOperationException("Progressive OCR changed detected region geometry.");
        return List(regions);
    }

    /// <summary>The reader's final list. Reads of one column merged after progress (duplicates) shorten it: its indices no
    /// longer match the progressive ones, so everything is translated afresh (the translator's cache makes repeats cheap).</summary>
    internal PageState Finish(IReadOnlyList<TextRegion> regions)
        => Revision > 0 && Regions.Count == regions.Count ? List(regions) : Restart(regions);

    /// <summary>Joins the parts of one title.</summary>
    internal PageState Group() => Captions is null ? this : Amend(TitleLettering.Group(Regions, Captions.Evidence));

    /// <summary>The same regions, some of them joined or read again. A held passage stays only while this list would send it as it was
    /// sent: the renderer refuses a page that holds any other.</summary>
    internal PageState Amend(IReadOnlyList<TextRegion> regions)
    {
        var now = CanonicalPassages.Bind(regions, Passages);
        var gone = Passages.Where(held => !now.Any(passage => passage.Source == held.Translation.Source && passage.AssociationId == held.AssociationId
            && passage.RegionIndices.SequenceEqual(held.RegionIndices) && passage.SourceOrders.SequenceEqual(held.SourceOrders))).ToArray();
        if (gone.Length == 0) return ReferenceEquals(regions, Regions) ? this : List(regions);
        var cleared = gone.SelectMany(passage => passage.RegionIndices).ToHashSet();
        return List(regions) with { Passages = Passages.Except(gone).ToArray(),
            Translations = Translations.Select((text, index) => cleared.Contains(index) ? "" : text).ToArray() };
    }

    /// <summary>The same regions with their rebuilt art, and the styles measured on it.</summary>
    internal PageState Clean(IReadOnlyList<TextRegion> regions, PreparedCaptionStyles captions) => List(regions) with { Captions = captions };

    /// <summary>Takes the translations of passages sent from earlier states, except those that no longer stand here.</summary>
    internal PageState Deliver(IEnumerable<(CanonicalPassageResult Passage, PageState Sent)> arrived, out int taken)
    {
        var passages = Passages.ToList();
        var translations = Translations.ToArray();
        taken = 0;
        foreach (var (passage, sent) in arrived)
        {
            if (passages.Contains(passage) || !Stands(passage, sent)) continue;
            passages.RemoveAll(old => old.RegionIndices.Intersect(passage.RegionIndices).Any());
            passages.Add(passage);
            foreach (int index in passage.RegionIndices)
                translations[index] = passage.Translation.Source.Blocks.Length == 1 ? passage.Translation.Text : "";
            taken++;
        }
        return taken == 0 ? this : this with { Passages = passages.ToArray(), Translations = translations };
    }

    // The regions keep their numbers, and each of the passage's regions its place, text and membership.
    private bool Stands(CanonicalPassageResult passage, PageState sent)
        => sent.Revision >= Numbered && passage.RegionIndices.All(index =>
        {
            TextRegion then = sent.Regions[index], now = Regions[index];
            return then.Bounds == now.Bounds && then.ContentRevision == now.ContentRevision && then.PassageId == now.PassageId
                && then.PassageOrder == now.PassageOrder && then.PassageCount == now.PassageCount;
        });
}

/// <summary>One pass's events. The log gets each one; the QA trace and the replay report get the same stamp and values in
/// the shape their readers expect.</summary>
internal sealed class PassTrace(int version, Action<string, object?> sink)
{
    private readonly long started = Stopwatch.GetTimestamp();

    internal void Stage(string stage, object? detail, double? ms = null)
        => Repeat(stage, detail, EventLog.Write("app", "pass." + stage, detail, ms));

    internal void Repeat(string stage, object? detail, DateTime utc) => sink("pipeline-" + stage,
        new { version, utc, elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds, detail });

    internal void Shown(string reason, object? detail)
    {
        EventLog.Write("ui", "session." + reason, detail);
        sink(reason, detail);
    }

    // Which passages have all their text, by source revision. Beside the translator's own events this tells how long a
    // passage waited while a slot was free.
    internal void Passages(string stage, IReadOnlyList<TextRegion> regions) => EventLog.Write("app", "passage." + stage, (Func<object?>)(() =>
        new { passages = CanonicalPassages.Bind(regions).Select(passage => passage.Source.SourceRevision).ToArray() }));

    internal async Task<T> Timed<T>(string stage, Func<Task<T>> work)
    {
        long start = Stopwatch.GetTimestamp();
        Stage(stage + "-start", null);
        try { return await work(); }
        finally
        {
            double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Stage(stage + "-end", new { milliseconds }, milliseconds);
        }
    }
}

/// <summary>One pass over one captured frame: read it, translate it, lay the captions out as they arrive, rebuild the art. The
/// app and the replay harness run this same code. It holds no window, no dispatcher and no visual
/// (docs/plans/pipeline/run-structure.md, section 4.8).</summary>
internal sealed class PagePass(SpatialOcr ocr, LocalTranslator translator, IPageView view, PagePass.Page page, PassTrace trace)
{
    /// <summary>What a pass starts from. Only the reader uses the bitmap, one request at a time; everything else reads the
    /// frozen copy the pass makes of it.</summary>
    internal sealed record Page(Bitmap Bitmap, Rectangle Bounds, int Generation, string Source, string Target, bool HideOriginals,
        bool Overwrite, bool Provisional, Task TranslatorReady, long CaptureMs, byte[] FrameHash, long ScanStarted,
        ScrollAlignment.ChromeEvidence Chrome, Bitmap? PriorScan = null, PageFrame? Shown = null, IReadingScopeProvider? Scope = null);

    private sealed record Proofs(IReadOnlyList<TextRegion> Regions, LiveTranslationSession.RegionFingerprint[] Lettering, OcrRegionProof[] Inputs);

    private readonly Stopwatch reading = new(), translating = new();
    private readonly SemaphoreSlim changing = new(1, 1);
    private volatile PageState state = PageState.Unread;
    private readonly Channel<(CanonicalPassageResult Passage, PageState Sent)> arrivals = Channel.CreateUnbounded<(CanonicalPassageResult, PageState)>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
    // The newest request to the translator. It names every passage of its list, also those already on their way.
    private Task asked = Task.CompletedTask;
    private CancellationTokenSource? asking;
    // Done when every translation of the page has been handed over.
    private readonly TaskCompletionSource answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Held while the reader is at work, when fewer translations than the translator could take may run beside it.
    private IDisposable? places;
    private volatile Proofs? proofs;
    private BitmapSource frame = null!;
    // Styles proved on the page shown before, for the regions whose pixels are still the same.
    private TextRegion[] verifiedRegions = Array.Empty<TextRegion>();
    private PreparedCaptionStyles? verifiedStyles;
    private bool published;
    private long drawnAt;
    private IReadOnlyList<CanonicalPassageResult> drawn = Array.Empty<CanonicalPassageResult>();

    private bool Current(CancellationToken token) => view.Generation == page.Generation && !token.IsCancellationRequested;

    // The only writer of the state. One change at a time, each made from the state the last one left and finished with the
    // styles for it: the loop that takes readings and the loop that takes translations run side by side.
    private async Task<PageState> ChangeAsync(string reason, Func<PageState, Task<PageState>> change, CancellationToken token)
    {
        await changing.WaitAsync(token);
        try
        {
            var next = await change(state);
            if (next.Revision != state.Revision)
                EventLog.Write("app", "pass.regions", new { reason, rev = next.Revision, regions = next.Regions.Count, held = next.Passages.Count });
            return state = next;
        }
        finally { changing.Release(); }
    }

    private Task<PreparedCaptionStyles> PrepareAsync(PageState now, CancellationToken token, IReadOnlyList<TextRegion>? retainedRegions = null,
        PreparedCaptionStyles? retained = null)
        => trace.Timed("preparation", () => view.PrepareAsync(frame, now.Regions, now.Targets(), now.Styles, token, retainedRegions, retained));

    /// <summary>Runs the pass on the thread pool; only what it asks of the window runs on the UI thread. Null when nothing on
    /// the page could be read or the page is gone.</summary>
    internal Task<PageFrame?> RunAsync(CancellationToken token) => Task.Run(() => RecordAsync(token));

    // On record from start to end, whatever the outcome.
    private async Task<PageFrame?> RecordAsync(CancellationToken token)
    {
        EventLog.BeginPass(page.Generation, (stage, detail) => trace.Repeat(stage, detail, DateTime.UtcNow));
        long started = Stopwatch.GetTimestamp();
        EventLog.Write("app", "pass.start", new { page.Bounds.Width, page.Bounds.Height, captureMs = page.CaptureMs, rescan = page.Shown is not null,
            llmJobsWhileOcrActive = ocr.Reading.LlmJobsWhileOcrActive });
        using var resources = ResourceProbe.Start();
        string outcome = "failed";
        try
        {
            var result = await ReadPageAsync(token);
            outcome = result is null ? "dropped" : "ready";
            return result;
        }
        catch (OperationCanceledException) { outcome = "canceled"; throw; }
        catch (Exception error)
        {
            if (WorkerException.Cost(error) != Fault.Fatal) EventLog.WriteFault("pass", error);   // whoever ends the session writes what ended it
            throw;
        }
        finally
        {
            places?.Dispose();
            EventLog.Write("ui", "ui.busy", view.UiTime());
            EventLog.Write("app", "pass.end", new { outcome }, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            EventLog.WriteCost();
        }
    }

    private async Task<PageFrame?> ReadPageAsync(CancellationToken token)
    {
        using var priorScan = page.PriorScan;
        view.Status("Recognizing text on this computer\u2026");
        reading.Start();
        if (ocr.Reading.LlmJobsWhileOcrActive is int jobs and > 0 and < 4) places = translator.Limit(jobs);
        // Read after this capture: a later scroll changes the frame and rescans with a fresh scope.
        var scope = page.Scope?.ScopeAsync(page.Bounds, token) ?? Task.FromResult<Rectangle[]?>(null);
        frame = LiveTranslationSession.Snapshot(page.Bitmap);
        bool manga = page.HideOriginals && page.Overwrite;
        var known = manga && page.Shown is { } shown
            ? ScrollAlignment.ValidateOcrProofs(Extent, PixelHash, shown.Regions, shown.OcrProofs) : Array.Empty<TextRegion>();
        KeepVerifiedStyles(known);
        var area = await scope;
        var reach = area?.Select(part => Rectangle.Intersect(page.Bounds, part)).Where(part => part.Width > 0 && part.Height > 0)
            .Select(part => new Rectangle(part.X - page.Bounds.X, part.Y - page.Bounds.Y, part.Width, part.Height)).ToArray();
        var bands = reach is null ? await Task.Run(() => page.Chrome.Resolve(page.Bitmap, priorScan), token) : null;
        bool progressive = manga && page.Provisional && page.Shown is null && page.Source.Equals("ja-comic", StringComparison.OrdinalIgnoreCase);
        // Only the newest snapshot matters: it holds everything the ones before it did.
        var snapshots = Channel.CreateBounded<TextRegion[]>(new BoundedChannelOptions(1) {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false });
        // More of a title may be in view now than when its second look failed.
        var readBefore = known.Where(region => !region.SecondLookFailed).ToArray();
        bool readable = false, proved = false;
        // On one side the page is read and its passages are asked for, on the other their translations are taken and drawn.
        // Neither waits for the other, and a failure of one stops both.
        var regions = await PumpProgressAsync<(CanonicalPassageResult, PageState), IReadOnlyList<TextRegion>>(arrivals, async (_, stop) =>
        {
            var read = await PumpProgressAsync<TextRegion[], (IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)>(snapshots,
                (publish, readToken) => trace.Timed("ocr", () => ocr.RecognizeTextFrameAsync(page.Bitmap, page.Source, readToken, readBefore,
                    progressive ? current => { trace.Passages("read", current); return publish(current.ToArray()); } : null, reach, bands)),
                async (reader, readToken) => {
                    while (await reader.WaitToReadAsync(readToken))
                        if (reader.TryRead(out var current)) await TakeSnapshotAsync(ReadingScope.Keep(current, area, page.Bounds), stop, readToken);
                }, stop);
            var whole = ReadingScope.Keep(read.Regions, area, page.Bounds);
            trace.Passages("read", whole);
            reading.Stop();
            proved = read.HasOcrInputProof;
            readable = whole.Count > 0 && !(page.HideOriginals && whole.All(region => string.IsNullOrWhiteSpace(region.Text)));
            if (readable && Current(stop)) await TakeWholeAsync(whole, known, manga, proved, stop);
            else asking?.Cancel();
            answered.SetResult();
            return whole;
        }, TakeTranslationsAsync, token);
        if (!Current(token)) return null;
        if (!readable)
        {
            if (!page.HideOriginals)
            {
                view.Status("Watching for text\u2026");
                return Shot(PageState.Unread) with { Frame = null };
            }
            await view.ClearAsync("clear-ocr-no-readable-text", token);
            view.Status(regions.Count == 0 ? "No text detected on the changed view; watching for text."
                : "Detected text could not be read on the changed view; try zooming in.");
            return null;
        }
        if (!Current(token)) return null;
        translating.Stop();
        var now = state;
        // Complete captions already use the fast cover while the art is rebuilt.
        bool draw = page.Provisional && AddsToShown(now);
        using var beside = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task early = Task.CompletedTask;
        try
        {
            if (ocr.Reading.Inpainting)
            {
                var cleaned = CleanAsync(now, draw, token);
                // A head start for the words in colour. Only the mapping below counts, because some of them are measured on the
                // rebuilt art: it takes over what it needs of this one, and the rest ends with it.
                early = EmphasisAsync(now, beside.Token);
                now = await cleaned;
            }
            else if (draw) await view.PresentAsync(Shot(now), publish: false, token);
            if (!Current(token)) return null;
            var captions = await EmphasisAsync(now, token);
            now = await ChangeAsync("emphasis", held => Task.FromResult(held with { Captions = captions }), token);
        }
        finally
        {
            beside.Cancel();
            await early.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        trace.Stage("frame-ready", new { regions = now.Regions.Count, translated = now.Translated });
        return Unproved(Shot(now), proved) with { TranslationMs = translating.ElapsedMilliseconds };
    }

    private static PageFrame Unproved(PageFrame shot, bool proved) => proved ? shot
        : shot with { OcrProofs = shot.OcrProofs.Select(proof => proof with { Hash = Array.Empty<byte>() }).ToArray() };

    private void KeepVerifiedStyles(TextRegion[] known)
    {
        if (page.Shown is not { } shown) return;
        int[] kept = Enumerable.Range(0, shown.Regions.Count).Where(index => known.Any(region => region.Bounds == shown.Regions[index].Bounds
            && region.ContentRevision == shown.Regions[index].ContentRevision)).ToArray();
        T[] Of<T>(IReadOnlyList<T> values) => kept.Select(index => values[index]).ToArray();
        verifiedRegions = Of(shown.Regions);
        if (shown.CaptionStyles is { } styles)
            verifiedStyles = new PreparedCaptionStyles(Of(styles.Evidence), Of(styles.Profiles), Of(styles.Notes), Of(styles.Hierarchies), Of(styles.Targets)) {
                AbstainedDisplayFits = styles.AbstainedDisplayFits is { } abstentions ? Of(abstentions) : null,
                PendingInpaint = styles.PendingInpaint,
                LayoutProfiles = styles.LayoutProfiles is { } layout ? Of(layout) : null };
    }

    private async Task TakeSnapshotAsync(IReadOnlyList<TextRegion> regions, CancellationToken pass, CancellationToken token)
    {
        if (!Current(token)) return;
        var now = await LookAsync("progress", regions, held => held.Read(regions), token);
        if (!published) { published = true; await view.PublishAsync(Shot(now), token); }
        if (ocr.Reading.LlmJobsWhileOcrActive == 0) return;
        int waiting = now.Regions.Count(region => !region.KeepOriginal && !string.IsNullOrWhiteSpace(region.Text))
            - now.Translations.Count(text => !string.IsNullOrWhiteSpace(text));
        view.Status($"Translating {Math.Max(0, waiting)} recognized text blocks while reading the page\u2026");
        Ask(TitleLettering.TranslationCandidates(now.Regions, now.Captions!.Evidence), pass);
    }

    // The final list. When this returns, every passage of the page has been handed over.
    private async Task TakeWholeAsync(IReadOnlyList<TextRegion> regions, TextRegion[] known, bool manga, bool proved, CancellationToken token)
    {
        var now = await LookAsync("final", regions, held => held.Finish(regions), token);
        // All of this before the first request of this list: from then on a caption can be drawn at any time.
        if (page.Shown?.Frame is { } before && known.Length > 0) await view.KeepCalibrationAsync(before, frame, known, token);
        if (!published) await view.PublishAsync(Unproved(Shot(now), proved), token);
        if (!manga && page.Provisional) await view.PresentPendingAsync(Shot(now), token);
        translating.Start();
        view.Status("Translating complete source passages on this computer\u2026");
        // What was held back on the page before had its second look there. It gets another when more parts of it are in view.
        var unseen = now.Captions!.Evidence.Select((item, index) => now.Regions[index] is { TitleUnreadable: true } held && verifiedRegions.Any(region =>
            region is { TitleUnreadable: true, SecondLookFailed: false } && region.Bounds == held.Bounds && region.PassageCount >= held.PassageCount) ? null : item).ToArray();
        if (ocr.Reading.AutoStyling && TextRegion.IsJapanese(page.Source)
            && SpatialOcr.UnsureLettering(now.Regions, unseen) is { Length: > 0 } unsure)
        {
            // Titles wait: reading a part again can change what it is joined with. Nothing else depends on it. One that was asked
            // for during the reading stays on its way until the list below, which names it or drops it.
            if (ocr.Reading.LlmJobsWhileOcrActive != 0) Ask(TitleLettering.WithoutTitles(now.Regions, now.Captions.Evidence), token, beside: true);
            now = await RecoverAsync(now, unsure, token);
        }
        places?.Dispose();
        Ask(now.Regions, token);
        await asked;
        token.ThrowIfCancellationRequested();
    }

    // The styles of the whole page are measured before the parts of a title are joined, and joined before a title is translated.
    private async Task<PageState> LookAsync(string reason, IReadOnlyList<TextRegion> regions, Func<PageState, PageState> join, CancellationToken token)
    {
        var styles = await trace.Timed("style-evidence", () => view.EvidenceAsync(frame, regions, token));
        return await StyleAsync(reason, held => join(held) with { Styles = styles }, token);
    }

    private Task<PageState> StyleAsync(string reason, Func<PageState, PageState> join, CancellationToken token) => ChangeAsync(reason, async held => {
        var next = join(held);
        next = next with { Captions = await PrepareAsync(next, token) };
        var grouped = next.Group();
        // The reader's list does not know the title that was joined before, so its captions were prepared part by part.
        return grouped.Targets().SequenceEqual(next.Targets()) ? grouped : grouped with { Captions = await PrepareAsync(grouped, token) };
    }, token);

    private async Task<PageState> RecoverAsync(PageState now, int[] unsure, CancellationToken token)
    {
        IReadOnlyList<TextRegion> regions;
        try { regions = await trace.Timed("lettering-recovery", () => ocr.RecoverLetteringAsync(page.Bitmap, now.Regions, now.Captions!.Evidence, unsure, token)); }
        catch (Exception error) when (error is not OperationCanceledException && WorkerException.Cost(error) != Fault.Fatal)
        {
            // The first reading stands. What it holds back has not had its second look, so the next scan reads it again.
            EventLog.WriteFault("item", error);
            return await ChangeAsync("recovery", held => Task.FromResult(held.Amend(held.Regions.Select((region, index) =>
                region.TitleUnreadable && unsure.Contains(index) ? region with { SecondLookFailed = true } : region).ToArray())), token);
        }
        if (ReferenceEquals(regions, now.Regions)) return now;
        int[] changed = Enumerable.Range(0, regions.Count).Where(index => regions[index].ContentRevision != now.Regions[index].ContentRevision
            || regions[index].Bounds != now.Regions[index].Bounds).ToArray();
        var again = await trace.Timed("style-evidence", () => view.EvidenceAsync(frame, changed.Select(index => regions[index]).ToArray(), token, recovered: true));
        var styles = now.Styles.ToArray();
        for (int n = 0; n < changed.Length; n++) styles[changed[n]] = again[n];
        return await StyleAsync("recovery", held => held.Amend(regions) with { Styles = styles }, token);
    }

    // Asks for every passage of the newest list that has all its text. The request before it ends only afterwards: a passage
    // both name goes on as one job, and one that no longer stands is cancelled. A request beside the last one ends with it.
    private void Ask(IReadOnlyList<TextRegion> offered, CancellationToken token, bool beside = false)
    {
        if (!Current(token)) return;
        var before = beside ? null : asking;
        if (!beside || asking is null) asking = CancellationTokenSource.CreateLinkedTokenSource(token);
        asked = AskAsync(offered, state, asking.Token);
        before?.Cancel();
    }

    private async Task AskAsync(IReadOnlyList<TextRegion> offered, PageState sent, CancellationToken token)
    {
        try
        {
            if (!TextRegion.TranslationReady(offered).Any(ready => ready)) return;
            // Only the wait counts: a newer start may have succeeded, and what is wrong with the translator its passages say.
            await page.TranslatorReady.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            token.ThrowIfCancellationRequested();
            trace.Passages("offered", offered);
            await translator.TranslatePassagesAsync(offered, page.Source, page.Target, token,
                passage => { arrivals.Writer.TryWrite((passage, sent)); return Task.CompletedTask; },
                sent.Passages.Concat(page.Shown?.CanonicalPassages ?? Array.Empty<CanonicalPassageResult>()).ToArray());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }   // a newer list has asked, or the page is gone
        catch (Exception error) { arrivals.Writer.TryComplete(error); }   // the loop that takes translations fails with it, and with that the pass
    }

    private async Task TakeTranslationsAsync(ChannelReader<(CanonicalPassageResult Passage, PageState Sent)> reader, CancellationToken token)
    {
        while (await reader.WaitToReadAsync(token))
        {
            // Batch within the render cadence instead of dropping its last arrival until another reply comes. When none can come any
            // more there is nothing to batch, and the cleaner waits for this draw.
            if (drawnAt != 0 && TimeSpan.FromMilliseconds(100) - Stopwatch.GetElapsedTime(drawnAt) is { Ticks: > 0 } left)
                await answered.Task.WaitAsync(left, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            var arrived = new List<(CanonicalPassageResult, PageState)>();
            while (reader.TryRead(out var next)) arrived.Add((ThaiPassageDistribution.Lobes(next.Passage, token), next.Sent));
            if (!Current(token)) continue;
            bool styled = false;
            await ChangeAsync("delivery", async held => {
                var next = held.Deliver(arrived, out int taken);
                if (taken == 0) return held;
                trace.Stage("passage-batch", new { passages = taken });
                var captions = await LiveTranslationSession.RefreshDisplayFitsAsync(await PrepareAsync(next, token, verifiedRegions, verifiedStyles),
                    view.Fits, measured => PrepareAsync(next, token, next.Regions, measured), () => Current(token), token);
                styled = captions is not null;
                return styled ? next with { Captions = captions } : held;
            }, token);
            if (!styled) continue;
            var now = state;   // a reading may have come in between
            if (!page.Provisional || !AddsToShown(now) || now.Passages.SequenceEqual(drawn))
            {
                if (view.Fits(now.Captions)) await view.PublishAsync(Shot(now), token);
            }
            else if (await view.PresentAsync(Shot(now), publish: true, token))
            {
                drawnAt = Stopwatch.GetTimestamp();
                drawn = now.Passages;
            }
            // Last: whoever sees this line sees the captions it counts.
            view.Status($"Translated {now.Translated} of {now.Regions.Count(region => !region.KeepOriginal)} source-associated blocks on this computer\u2026");
        }
    }

    private bool AddsToShown(PageState now)
    {
        if (page.Shown?.CanonicalPassages is not { } held) return true;
        // A rescan repaints provisionally only for passages the displayed result does not already hold.
        if (now.Passages.All(held.Contains)) return false;
        // Keep the restored layer until all held passages are ready; changed recognition waits for the final render.
        var remapped = LiveTranslationSession.RemapCanonical(translator, held, now.Regions);
        return remapped.Count == held.Count && remapped.All(now.Passages.Contains)
            && held.All(old => remapped.Any(current => current.Translation == old.Translation && current.AssociationId == old.AssociationId));
    }

    private Task<PreparedCaptionStyles> EmphasisAsync(PageState now, CancellationToken token)
        => MapPreparedEmphasisAsync(now.Captions!, now.Regions, now.Passages, translator, page.Source, page.Target, token);

    private async Task<PageState> CleanAsync(PageState now, bool draw, CancellationToken token)
    {
        var unused = await view.UnusedCleaningAsync(Shot(now), draw, token);
        if (!Current(token)) return now;
        trace.Stage("inpainting-gate", new { regions = now.Regions.Count, unused = unused.Count });
        var regions = await trace.Timed("inpainting", () => ocr.InpaintFrameAsync(page.Bitmap, now.Regions, token, unused));
        if (!Current(token)) return now;
        string[] targets = (now with { Regions = regions }).Targets();
        var captions = await trace.Timed("preparation", () => view.PrepareAsync(frame, regions, targets, now.Styles, token, verifiedRegions, verifiedStyles));
        // One preparation proves a bounded amount of rebuilt art. The last draw and the accents wait for all of it.
        while (captions.PendingInpaint && Current(token))
        {
            var held = captions;
            captions = await trace.Timed("preparation", () => view.PrepareAsync(frame, regions, targets, now.Styles, token, regions, held));
        }
        return await ChangeAsync("cleaning", held => Task.FromResult(held.Clean(regions, captions)), token);
    }

    private Size Extent => new(frame.PixelWidth, frame.PixelHeight);
    private byte[] PixelHash(Rectangle area)
    {
        var bytes = new byte[area.Width * area.Height * 4];
        if (bytes.Length > 0) frame.CopyPixels(new System.Windows.Int32Rect(area.X, area.Y, area.Width, area.Height), bytes, area.Width * 4, 0);
        return SHA256.HashData(bytes);
    }

    // The page as others hold it: one state, with the pixels it was read from proved.
    private PageFrame Shot(PageState now)
    {
        if (proofs is not { } known || !ReferenceEquals(known.Regions, now.Regions))
        {
            proofs = known = new(now.Regions, now.Regions.Select(region =>
                    new LiveTranslationSession.RegionFingerprint(region.Bounds, PixelHash(Rectangle.Intersect(new(Point.Empty, Extent), region.Bounds)))).ToArray(),
                ScrollAlignment.FingerprintOcrInputs(Extent, PixelHash, now.Regions));
        }
        return new(page.Generation, page.Bounds, now.Regions, now.Translations, page.CaptureMs, reading.ElapsedMilliseconds, 0, frame,
            now.Regions.Count(region => string.IsNullOrWhiteSpace(region.Text)), known.Lettering, known.Inputs, page.FrameHash, page.ScanStarted,
            now.Passages, now.Styles, now.Captions);
    }

    internal static async Task<TResult> PumpProgressAsync<TProgress, TResult>(Channel<TProgress> queue,
        Func<Func<TProgress, Task>, CancellationToken, Task<TResult>> produce,
        Func<ChannelReader<TProgress>, CancellationToken, Task> consume, CancellationToken token)
    {
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(token);
        ExceptionDispatchInfo? failure = null;
        void Failed(Exception error)
        {
            if (error is not OperationCanceledException || !stopped.IsCancellationRequested)
                Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
            stopped.Cancel();
        }
        async Task<TResult> ProduceAsync()
        {
            try
            {
                return await produce(update => {
                    stopped.Token.ThrowIfCancellationRequested();
                    if (!queue.Writer.TryWrite(update)) throw new InvalidOperationException("The page progress queue is closed.");
                    return Task.CompletedTask;
                }, stopped.Token);
            }
            catch (Exception error) { Failed(error); throw; }
            finally { queue.Writer.TryComplete(); }
        }
        async Task ConsumeAsync()
        {
            try { await consume(queue.Reader, stopped.Token); }
            catch (Exception error) { Failed(error); throw; }
        }
        var consumer = Task.Run(ConsumeAsync);
        var producer = ProduceAsync();
        try { await Task.WhenAll(producer, consumer); }
        catch { failure?.Throw(); throw; }
        return await producer;
    }

    internal static async Task<PreparedCaptionStyles> MapPreparedEmphasisAsync(PreparedCaptionStyles prepared,
        IReadOnlyList<TextRegion> regions, IReadOnlyList<CanonicalPassageResult> passages,
        LocalTranslator translator, string source, string target, CancellationToken token)
    {
        if (!source.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
            || !target.StartsWith("th", StringComparison.OrdinalIgnoreCase)) return prepared;
        var mapped = new IReadOnlyList<EmphasisSpan>?[regions.Count];
        var mappings = Enumerable.Range(0, regions.Count).Select(_ => Array.Empty<AccentMappingResult>()).ToArray();
        var handled = new bool[regions.Count];
        // The translator takes several at a time. Each writes only what belongs to its own regions.
        await Task.WhenAll(passages.Select(MapPassageAsync));
        await Task.WhenAll(Enumerable.Range(0, regions.Count).Where(i => !handled[i]).Select(MapRegionAsync));
        return prepared with { Emphasis = mapped, AccentMappings = mappings };

        async Task MapPassageAsync(CanonicalPassageResult passage)
        {
            var indices = passage.RegionIndices;
            if (indices.Any(i => prepared.Evidence[i]?.Role is not (null or LetteringRole.Body or LetteringRole.Aside)
                || prepared.Hierarchies[i] == CaptionHierarchy.Title || string.IsNullOrWhiteSpace(prepared.Targets[i]))
                || indices.Length == 1 && prepared.Targets[indices[0]] != passage.Translation.Text) return;
            var accents = indices.Where(i => !prepared.Profiles[i].ForegroundExplicit)
                .SelectMany(i => prepared.Evidence[i]?.Accents ?? Array.Empty<SourceAccent>()).ToArray();
            if (accents.Length == 0) return;
            IReadOnlyList<EmphasisSpan>? spans = null; string reason = "marker-unavailable";
            try
            {
                (spans, reason) = await InlineEmphasis.MapTaggedAsync(passage.Translation.Source.SourceText,
                    passage.Translation.Text, accents, async (sentence, cancellation) => (await translator.TranslateCanonicalAsync(
                        new CanonicalSourcePassage(ImmutableArray.Create(sentence), "independent") { NoSheet = true },
                        source, target, cancellation).ConfigureAwait(false)).Text, token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested && WorkerException.Cost(error) != Fault.Fatal) { if (error is not WorkerException) EventLog.WriteFault("item", error); }
            foreach (int i in indices)
            {
                handled[i] = true;
                var local = new List<EmphasisSpan>();
                foreach (var span in spans ?? Array.Empty<EmphasisSpan>())
                {
                    int at = prepared.Targets[i].IndexOf(span.TargetText, StringComparison.Ordinal);
                    if (at < 0 || prepared.Targets[i].IndexOf(span.TargetText, at + 1, StringComparison.Ordinal) >= 0
                        || indices.Count(other => prepared.Targets[other].Contains(span.TargetText, StringComparison.Ordinal)) != 1) continue;
                    var projected = span with { TargetStart = at };
                    if (InlineEmphasis.Verify(regions[i].Text, prepared.Targets[i], new[] { projected }) is not null) local.Add(projected);
                }
                mapped[i] = InlineEmphasis.Verify(regions[i].Text, prepared.Targets[i], local.OrderBy(span => span.TargetStart).ToArray());
                mappings[i] = (prepared.Evidence[i]?.Accents ?? Array.Empty<SourceAccent>()).Select(accent => {
                    var span = mapped[i]?.FirstOrDefault(value => value.SourceText == accent.SourceText);
                    return new AccentMappingResult(accent.SourceText, span?.TargetText, span,
                        span is not null ? "sentence-markers" : spans is not null ? "marker-passage-projection" : reason);
                }).ToArray();
            }
        }
        async Task MapRegionAsync(int i)
        {
            if (prepared.Evidence[i]?.Accents is not { Length: > 0 } accents || prepared.Profiles[i].ForegroundExplicit) return;
            var passage = passages.FirstOrDefault(item => item.RegionIndices.Length == 1 && item.RegionIndices[0] == i
                && item.Translation.Source.Blocks.Length == 1 && item.Translation.Text == prepared.Targets[i]);
            if (passage is null)
            {
                mappings[i] = accents.Select(accent => new AccentMappingResult(accent.SourceText,null,null,
                    regions[i].PassageCount > 1 ? "grouped-passage" : "unavailable")).ToArray();
                return;
            }
            var translations = new Dictionary<string, string>();
            try
            {
                mapped[i] = await InlineEmphasis.MapAsync(passage.Translation.Source.SourceText, passage.Translation.Text, accents,
                    async (span, cancellation) => translations[span] = (await translator.TranslateCanonicalAsync(
                        new CanonicalSourcePassage(System.Collections.Immutable.ImmutableArray.Create(span), "independent") { NoSheet = true },
                        source, target, cancellation).ConfigureAwait(false)).Text, token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested && WorkerException.Cost(error) != Fault.Fatal) { if (error is not WorkerException) EventLog.WriteFault("item", error); }
            mappings[i] = accents.Select(accent => {
                var span = mapped[i]?.FirstOrDefault(item => item.SourceText == accent.SourceText);
                return new AccentMappingResult(accent.SourceText, translations.GetValueOrDefault(accent.SourceText), span,
                    span is not null ? "span-translation" : translations.ContainsKey(accent.SourceText) ? "unmapped" : "unavailable");
            }).ToArray();
        }
    }
}
