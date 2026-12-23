using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Media = System.Windows.Media;

namespace Tsuzuki.Local;

/// <summary>One active frame and one inference. Obsolete results never reach the overlay.</summary>
public sealed partial class LiveTranslationSession
{
    private readonly SpatialOcr _ocr;
    private readonly LocalTranslator _translator;

    private readonly SubtitleOverlay _overlay;
    private readonly Action<string> _status;
    private readonly NavigationInputObserver? _navigation;
    private readonly string? _diagnosticsDirectory;
    private Task _progressWrites = Task.CompletedTask;
    // Only the UI thread writes it; a pass reads it from any thread.
    private volatile int _version;
    // Saves what the reader sees, pixels and text included. Only a QA build has a body for it (LiveTranslationSession.Evidence.cs);
    // in every other build the calls compile to nothing.
    partial void TryWriteLiveEvidence(Rectangle capture, int generation, string phase, CancellationToken token,
        TranslatedFrame? accepted = null, bool rendered = true);
    /// <summary>Source content within each capture; text outside it is browser or website UI and is not translated.</summary>
    internal IReadingScopeProvider? Scope { get; init; }

    public LiveTranslationSession(LocalTranslator translator, SubtitleOverlay overlay, Action<string> status, SpatialOcr? ocr = null)
        : this(translator, overlay, status, ocr, null) { }

    internal LiveTranslationSession(LocalTranslator translator, SubtitleOverlay overlay, Action<string> status,
        SpatialOcr? ocr, NavigationInputObserver? navigation, string? diagnosticsDirectory = null)
        => (_translator, _overlay, _status, _ocr, _navigation, _diagnosticsDirectory)
            = (translator, overlay, status, ocr ?? new SpatialOcr(), navigation, diagnosticsDirectory);

    internal static async Task<PreparedCaptionStyles?> RefreshDisplayFitsAsync(PreparedCaptionStyles? prepared,
        Func<PreparedCaptionStyles?, bool> current, Func<PreparedCaptionStyles?, Task<PreparedCaptionStyles>> prepare,
        Func<bool> valid, CancellationToken token)
    {
        while (valid() && !current(prepared))
        {
            token.ThrowIfCancellationRequested();
            prepared = await prepare(prepared);
        }
        token.ThrowIfCancellationRequested();
        return valid() ? prepared : null;
    }

    public async Task RunAsync(Func<Rectangle?> getBounds, string source, string target,
        SubtitleStyle style, int padding, CancellationToken token, bool hideOriginals = false,
        CaptionStyleOptions? captionStyle = null)
    {
        EventLog.BeginSession();
        EventLog.Write("app", "session.settings", new { source, target, style = style.ToString(), padding, hideOriginals,
            _ocr.Reading.Inpainting, _ocr.Reading.AutoStyling });
        using var captureSession = new ScreenCapture.Session();
        // Art rebuilt in an earlier session belongs to that session's options and pages.
        InpaintedArt.Clear();
        var captionProfile = CaptionStyles.ResolveInstalled(captionStyle ?? new CaptionStyleOptions())
            with { AutoStyling = _ocr.Reading.AutoStyling };
        bool progressiveManga = hideOriginals && style == SubtitleStyle.Overwrite;
        Task<TranslatedFrame?>? pending = null;
        Task warmup, reading = Task.CompletedTask;
        // Nobody looks at a start that failed when a later one has taken its place.
        static Task Observed(Task start)
        {
            _ = start.ContinueWith(ended => _ = ended.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return start;
        }
        Task WarmTranslator() => warmup = Observed(_translator.StartAsync(token));
        Task WarmReader() => reading = source.EndsWith("-comic", StringComparison.OrdinalIgnoreCase) || source.EndsWith("-vert", StringComparison.OrdinalIgnoreCase)
            ? Observed(_ocr.WarmAsync(token)) : Task.CompletedTask;
        void Restarting(string worker, bool again, Func<Task> warm)
        {
            if (!again || token.IsCancellationRequested) return;
            var ready = warm();
            _overlay.Dispatcher.BeginInvoke(async () =>
            {
                if (token.IsCancellationRequested) return;
                _status($"The {worker} stopped and is being started again\u2026");
                if (pending is not null) return;   // a page in work says itself how it goes on
                await ready.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                if (pending is null && ready.IsCompletedSuccessfully && !token.IsCancellationRequested) _status($"The {worker} is running again.");
            });
        }
        _translator.Lost = again => Restarting("translator", again, WarmTranslator);
        _ocr.Lost = again => Restarting("text recognizer", again, WarmReader);
        _ = WarmTranslator();
        // The manga worker loads alongside the translator; the first page then only waits for real work.
        _ = WarmReader();
        Task layoutWarmup = Task.CompletedTask;
        byte[]? previousHash = null;
        byte[]? lastScanHash = null;
        // Frames already scanned to the captions now shown; a flashing tab title or blinking cursor alternates between
        // such frames and must not trigger a full OCR pass on every flip.
        var captionFrameHashes = new List<byte[]>();
        bool scanChangeDeferred = false;
        Bitmap? previousFrame = null;
        Bitmap? lastScanFrame = null;
        var chromeEvidence = new ScrollAlignment.ChromeEvidence();
        RegionFingerprint[]? stableRegions = null;
        TranslatedFrame? stableTranslation = null;
        TranslatedFrame? motionTranslation = null;
        TranslatedFrame? recognizedFrame = null;
        TranslatedFrame? acceptedLayer = null;
        long lastScanStarted = 0;
        Rectangle previousBounds = default;
        long changedAt = 0;
        bool captionsSuppressedForMotion = false;
        bool navigationEpisodeActive = false;
        long navigationResponseDeadline = 0;
        int quietCapturedFrames = 0;
        int processedVersion = -1;
        int resultMismatchRetries = 0;
        string[] slow = [];
        int fasterTries = 0;
        long fasterTried = 0;
        // Right after a page nothing is open, so a worker that lost its better way in a failure can start anew to have it again: three times
        // in a session, ten minutes apart. Returns what the reader of the status must know.
        string SlowWay()
        {
            string[] now = [.. _ocr.Slow, .. _translator.Slow];
            if (!now.SequenceEqual(slow)) EventLog.Write("app", "session.slow", new { slow = now }, level: EventLog.Level.Warn, scope: new(_version, 0));
            slow = now;
            if (slow.Length == 0) return "";
            if (fasterTries < 3 && (fasterTries == 0 || Environment.TickCount64 - fasterTried >= 600_000))
            {
                fasterTries++;
                fasterTried = Environment.TickCount64;
                TraceFlicker("restart-for-fast-way");
                if (_ocr.Slow.Length > 0) { _ocr.Restart(); WarmReader(); }
                if (_translator.Slow.Length > 0) { _translator.Restart(); WarmTranslator(); }
            }
            return $" \u00b7 limited after an error: {string.Join(", ", slow)}";
        }
        BitmapSource? retryLimitFrame = null;
        Rectangle[] retryLimitRegions = Array.Empty<Rectangle>();
        Rectangle[] retryLimitTextRegions = Array.Empty<Rectangle>();
        CancellationTokenSource? pendingCancellation = null;
        async Task<TranslatedFrame?> RefreshFrameFitsAsync(TranslatedFrame frame, int expectedVersion)
        {
            if (_overlay.DisplayFitsCurrent(frame.CaptionStyles)) return frame;
            var refreshed = await RefreshDisplayFitsAsync(frame.CaptionStyles, _overlay.DisplayFitsCurrent,
                held => _overlay.PrepareCaptionStylesAsync(frame.Frame, frame.Regions,
                    SubtitleOverlay.CaptionTargets(frame.Regions, frame.Translations, frame.CanonicalPassages),
                    frame.PreparedStyles, captionProfile, token, frame.Regions, held),
                () => expectedVersion == _version && !token.IsCancellationRequested, token);
            if (refreshed is null) return null;
            if (frame.CaptionStyles?.Emphasis is { } emphasis && refreshed.Targets.SequenceEqual(frame.CaptionStyles.Targets))
                refreshed = refreshed with { Emphasis = emphasis, AccentMappings = frame.CaptionStyles.AccentMappings };
            return frame with { CaptionStyles = refreshed };
        }
        // The pending scan borrows its frame; it stays lastScanFrame afterwards unless that was replaced meanwhile.
        Bitmap? pendingFrame = null;
        int scrollRevision = 0;
        void DropScanFrame()
        {
            if (!ReferenceEquals(lastScanFrame, pendingFrame)) lastScanFrame?.Dispose();
            lastScanFrame = null;
        }
        void EndPending()
        {
            pending = null;
            pendingCancellation?.Dispose();
            pendingCancellation = null;
            if (!ReferenceEquals(pendingFrame, lastScanFrame)) pendingFrame?.Dispose();
            pendingFrame = null;
        }
        bool? traceFrameChanged = null, traceTextChanged = null, traceBoundsChanged = null, traceScanDue = null;
#if QA
        // DEBUG-flicker-1012: opt-in transition trace; no text/images or per-frame writes.
        int traceEvents = 0;
        string? tracePath = _diagnosticsDirectory is null ? null : Path.Combine(_diagnosticsDirectory,
            $"flicker-trace-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.jsonl");
        void QaTrace(string reason, object? detail)
        {
            if (tracePath is null) return;
            if (!_overlay.Dispatcher.CheckAccess())
            {
                _overlay.Dispatcher.BeginInvoke(new Action(() => QaTrace(reason, detail)));
                return;
            }
            try
            {
                // Progressive video needs every hide/clear through the end of the recording.
                if (!File.Exists(Path.Combine(_diagnosticsDirectory!, "progress-request"))
                    && !File.Exists(Path.Combine(_diagnosticsDirectory!, "trace-request"))) return;
                var current = stableTranslation ?? recognizedFrame;
                File.AppendAllText(tracePath, JsonSerializer.Serialize(new {
                    tag = "DEBUG-flicker-1012", utc = DateTime.UtcNow, tickMs = Environment.TickCount64,
                    sequence = ++traceEvents, reason, version = _version, processedVersion,
                    navigationGeneration = _navigation?.Generation ?? 0,
                    navigationActive = _navigation?.IsActive ?? false, navigationEpisodeActive,
                    captionsSuppressedForMotion, quietCapturedFrames,
                    quietAgeMs = changedAt == 0 ? (long?)null : Environment.TickCount64 - changedAt,
                    frameChanged = traceFrameChanged, textChanged = traceTextChanged,
                    boundsChanged = traceBoundsChanged, scanDue = traceScanDue,
                    regionCount = current?.Regions.Count ?? 0,
                    translatedCount = current?.TranslatedBlockCount ?? 0,
                    hasMotionTranslation = motionTranslation is not null,
                    pending = pending is not null, pendingCompleted = pending?.IsCompleted,
                    overlayVisible = _overlay.IsVisible, visualCount = ((Canvas)_overlay.Content).Children.Count,
                    canceled = token.IsCancellationRequested, detail
                }) + Environment.NewLine);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or System.Security.SecurityException) { /* Optional tracing must not interrupt translation. */ }
        }
#else
        static void QaTrace(string reason, object? detail) { }
#endif
        void TraceFlicker(string reason, object? detail = null)
        {
            var shown = stableTranslation ?? recognizedFrame;
            EventLog.Write("ui", "session." + reason, new { regions = shown?.Regions.Count ?? 0, translated = shown?.TranslatedBlockCount ?? 0,
                frameChanged = traceFrameChanged, textChanged = traceTextChanged, boundsChanged = traceBoundsChanged, scanDue = traceScanDue, detail },
                scope: new(_version, 0));
            QaTrace(reason, detail);
        }
        void NavigationStarted()
        {
            // Input can precede the source application's page turn by several seconds.
            navigationResponseDeadline = previousFrame is null ? 0 : Environment.TickCount64 + 4000;
            if (navigationEpisodeActive) return;
            navigationEpisodeActive = true;
            resultMismatchRetries = 0;
            retryLimitFrame = null;
            _version++;
            // Nobody takes the running pass up any more, and the next page waits until it has ended.
            pendingCancellation?.Cancel();
            changedAt = Environment.TickCount64;
            quietCapturedFrames = 0;
            if (stableTranslation?.Frame is not null) motionTranslation ??= stableTranslation;
            captionsSuppressedForMotion = true;
            _overlay.Suspend();
            TraceFlicker("suspend-navigation");
        }
        if (_navigation is not null) _navigation.Navigation += NavigationStarted;
        try
        {
            TraceFlicker("session-start");
            layoutWarmup = target.Split('-', 2)[0] == "th"
                ? _overlay.PrepareThaiLayoutAsync() : Task.CompletedTask;
            while (!token.IsCancellationRequested)
            {
                if (warmup.IsFaulted) await warmup;
                if (reading.IsFaulted && WorkerException.Cost(reading.Exception!.InnerException!) == Fault.Fatal) await reading;
                if (layoutWarmup.IsFaulted) await layoutWarmup;
                if (_navigation is { IsActive: true } activeNavigation)
                {
                    await Task.Delay(Math.Max(1, Math.Min(100, activeNavigation.RemainingQuietMilliseconds)), token);
                    continue;
                }
                if (navigationEpisodeActive) TraceFlicker("navigation-input-quiet");
                navigationEpisodeActive = false;
                var bounds = getBounds();
                if (bounds is null || bounds.Value.Width < 4 || bounds.Value.Height < 4)
                {
                    if (previousHash is not null)
                    {
                        pendingCancellation?.Cancel();
                        resultMismatchRetries = 0;
                        retryLimitFrame = null;
                        _version++;
                        previousHash = null;
                        chromeEvidence = new ScrollAlignment.ChromeEvidence();
                        previousFrame?.Dispose();
                        previousFrame = null;
                        stableRegions = null;
                        stableTranslation = null;
                        motionTranslation = null;
                        recognizedFrame = null;
                        lastScanHash = null;
                        captionFrameHashes.Clear();
                        DropScanFrame();
                        captionsSuppressedForMotion = false;
                        quietCapturedFrames = 0;
                        _overlay.Clear(); acceptedLayer = null;
                        TraceFlicker("clear-target-unavailable");
                    }
                    _status("Waiting for the selected window to be visible\u2026");
                    if (pending is { IsCompleted: true })
                    {
                        try { await pending; }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                        catch (Exception error) when (!token.IsCancellationRequested && WorkerException.Cost(error) != Fault.Fatal)
                        { TraceFlicker("pass-failed-out-of-sight"); }
                        finally { EndPending(); }
                    }
                }
                else
                {
                    long navigationGeneration = _navigation?.Generation ?? 0;
                    // The loop awaits capture, so the background comparison has exclusive use of these frames.
                    var capture = await CaptureFrameAsync(captureSession, bounds.Value,
                        previousHash is not null && bounds.Value == previousBounds ? previousFrame : null, previousHash,
                        pending is null && stableRegions is not null && Environment.TickCount64 - lastScanStarted >= 1000
                            ? lastScanFrame : null, lastScanHash, token);
                    var bitmap = capture.Bitmap;
                    bool bitmapTransferred = false;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (_navigation is { } navigationAfterCapture
                            && (navigationAfterCapture.Generation != navigationGeneration || navigationAfterCapture.IsActive)) continue;
                        var hash = capture.Hash;
                        bool boundsChanged = previousHash is not null && bounds.Value != previousBounds;
                        if (retryLimitFrame is not null && (boundsChanged || RetryLimitChanged(retryLimitFrame, bitmap,
                                retryLimitRegions, retryLimitTextRegions)))
                        {
                            retryLimitFrame = null;
                            resultMismatchRetries = 0;
                            _version++;
                        }
                        bool frameChanged = previousHash is null || boundsChanged
                            || !hash.AsSpan().SequenceEqual(previousHash)
                                && (previousFrame is null || (capture.ChangedFromPrevious ?? MeaningfullyDifferent(previousFrame, bitmap)));
                        long now = Environment.TickCount64;
                        bool textChanged = frameChanged && (stableRegions is not null
                            ? stableRegions.Length == 0 || !RegionsMatch(bitmap, stableRegions, stableTranslation?.Frame)
                            : recognizedFrame is not null ? !RegionsMatch(bitmap, recognizedFrame.RegionFingerprints, recognizedFrame.Frame)
                            : pending is null || lastScanHash is not null && !hash.AsSpan().SequenceEqual(lastScanHash));
                        var observedText = stableRegions ?? recognizedFrame?.RegionFingerprints;
                        // Background animation must not turn a sub-threshold lettering change into navigation.
                        if (textChanged && !boundsChanged && previousFrame is not null && observedText is { Length: > 0 }
                            && !observedText.Any(region => MeaningfullyDifferent(previousFrame, bitmap,
                                region: Rectangle.Intersect(new Rectangle(0, 0, bitmap.Width, bitmap.Height), region.Bounds))))
                            textChanged = false;
                        if (retryLimitFrame is not null) textChanged = false;
                        // A small change (a flashing tab title, a blinking cursor) is not motion: scrolling or a page turn
                        // shifts the whole page. Shown captions stay; the background rescan picks up any real text change,
                        // and a scan in flight lands first, then the deferred change is scanned.
                        bool smallChange = textChanged && previousFrame is not null && !boundsChanged
                            && !MeaningfullyDifferent(previousFrame, bitmap, Math.Max(128, bitmap.Width * bitmap.Height / 500));
                        if (smallChange && (stableRegions is not null || recognizedFrame is not null)) textChanged = false;
                        else if (smallChange && pending is not null && stableRegions is null && recognizedFrame is null)
                        {
                            textChanged = false;
                            scanChangeDeferred = true;
                        }
                        else if (pending is null && scanChangeDeferred && stableRegions is null && recognizedFrame is null)
                        {
                            scanChangeDeferred = false;
                            textChanged = lastScanHash is null || !hash.AsSpan().SequenceEqual(lastScanHash);
                        }
                        if (navigationResponseDeadline != 0)
                        {
                            bool sourceResponded = boundsChanged || textChanged
                                || frameChanged && previousFrame is not null && PageReplaced(previousFrame, bitmap, 0);
                            if (!sourceResponded && now < navigationResponseDeadline)
                            {
                                await Task.Delay(100, token);
                                continue;
                            }
                            TraceFlicker(sourceResponded ? "navigation-source-response" : "navigation-no-change-timeout");
                            navigationResponseDeadline = 0;
                            changedAt = now;
                            quietCapturedFrames = 0;
                        }
                        if (!captionsSuppressedForMotion && !textChanged && stableTranslation is { } shown
                            && shown.Bounds == bounds.Value && !_overlay.DisplayFitsCurrent(shown.CaptionStyles)
                            && RegionsMatch(bitmap, shown.RegionFingerprints, shown.Frame))
                        {
                            int expectedVersion = _version;
                            var refreshed = await RefreshFrameFitsAsync(shown, expectedVersion);
                            if (refreshed is null || expectedVersion != _version || !ReferenceEquals(stableTranslation, shown)
                                || _navigation is { } navigationAfterFit
                                    && (navigationAfterFit.Generation != navigationGeneration || navigationAfterFit.IsActive))
                                continue;
                            try
                            {
                                _overlay.RenderPrepared(refreshed.Bounds, refreshed.Regions, refreshed.Translations, style,
                                    refreshed.PreparedStyles, padding, refreshed.Frame,
                                    source.Split('-', 2)[0] == "ja" && target == "th", allowMissingTranslations: refreshed.UntranslatedBlocks.Length > 0,
                                    captionStyle: captionProfile, cancellationToken: token, canonicalPassages: refreshed.CanonicalPassages,
                                    preparedCaptions: refreshed.CaptionStyles);
                                _overlay.ConfirmRender();
                                stableTranslation = refreshed;
                                acceptedLayer = refreshed;
                            }
                            catch (SubtitleLayoutException error)
                            {
                                _overlay.RestorePrevious();
                                TraceFlicker("rollback-refreshed-layout-failed", new { limit = error.Limit });
                            }
                        }
                        traceFrameChanged = frameChanged;
                        traceTextChanged = textChanged;
                        traceBoundsChanged = boundsChanged;
                        traceScanDue = null;
                        bool preAlignmentMotion = previousHash is null || boundsChanged || textChanged;
                        if (preAlignmentMotion)
                        {
                            changedAt = now;
                            quietCapturedFrames = 0;
                        }
                        else quietCapturedFrames = Math.Min(2, quietCapturedFrames + 1);
                        var reusable = stableTranslation ?? recognizedFrame;
                        if (textChanged && reusable?.Frame is not null)
                        {
                            if (!captionsSuppressedForMotion)
                            {
                                motionTranslation = stableTranslation?.Frame is not null ? stableTranslation : null;
                                captionsSuppressedForMotion = true;
                                _overlay.Suspend();
                                TraceFlicker("suspend-pixel-text-change");
#if QA
                                // DEBUG-flicker-1012: opt-in frame pair for an input-free suspension; at most six pairs.
                                if (tracePath is not null && _navigation?.Generation == navigationGeneration
                                    && File.Exists(Path.Combine(_diagnosticsDirectory!, "trace-request"))
                                    && Directory.GetFiles(_diagnosticsDirectory!, "suspend-*.png").Length < 12)
                                {
                                    string stem = Path.Combine(_diagnosticsDirectory!, $"suspend-{traceEvents:D3}");
                                    bitmap.Save(stem + "-current.png", ImageFormat.Png);
                                    previousFrame?.Save(stem + "-previous.png", ImageFormat.Png);
                                }
#endif
                                _status("Scrolling detected; captions will return when the page stops.");
                            }
                            int expectedVersion = _version;
                            var expectedFrame = reusable.Frame;
                            var analysis = await AnalyzeScrollAsync(expectedFrame, bitmap, reusable.Regions,
                                reusable.OcrProofs, checkEquivalent: false, token);
                            token.ThrowIfCancellationRequested();
                            if (_navigation is { } navigationAfterMotionAnalysis
                                && (navigationAfterMotionAnalysis.Generation != navigationGeneration
                                    || navigationAfterMotionAnalysis.IsActive)) continue;
                            var currentReusable = stableTranslation ?? recognizedFrame;
                            if (analysis is not null && expectedVersion == _version && currentReusable?.Frame is not null
                                && ReferenceEquals(currentReusable.Frame, expectedFrame)
                                && TryApplyScroll(currentReusable, analysis, out var updated))
                            {
                                if (analysis.Shift != 0) scrollRevision++;
                                if (stableTranslation is not null)
                                {
                                    stableTranslation = updated;
                                    stableRegions = updated.RegionFingerprints;
                                    recognizedFrame = null;
                                }
                                else recognizedFrame = updated;
                                textChanged = false;
                            }
                        }
                        var heldForMotion = stableTranslation ?? recognizedFrame;
                        bool heldMatchesCurrent = captionsSuppressedForMotion && heldForMotion is not null
                            && (stableTranslation is not null || heldForMotion.Version == _version)
                            && RegionsMatch(bitmap, heldForMotion.RegionFingerprints, heldForMotion.Frame);
                        bool motionQuiet = quietCapturedFrames >= 2 && now - changedAt >= 160;
                        bool scanDue = retryLimitFrame is null && pending is null && stableRegions is not null && lastScanHash is not null
                            && !hash.AsSpan().SequenceEqual(lastScanHash) && now - lastScanStarted >= 1000
                            && !captionFrameHashes.Any(known => hash.AsSpan().SequenceEqual(known))
                            && motionQuiet && (lastScanFrame is null || (capture.ChangedFromScan ?? MeaningfullyDifferent(lastScanFrame, bitmap)));
                        traceScanDue = scanDue;
                        if (captionsSuppressedForMotion && motionQuiet && !textChanged)
                        {
                            var held = heldForMotion;
                            if (motionTranslation?.Frame is { } motionFrame)
                            {
                                var candidate = motionTranslation;
                                int expectedVersion = _version;
                                var analysis = await AnalyzeScrollAsync(motionFrame, bitmap, candidate.Regions,
                                    candidate.OcrProofs, checkEquivalent: false, token, tryExactShift: true);
                                token.ThrowIfCancellationRequested();
                                bool pageReplaced = false;
                                if (analysis is { Shift: 0 })
                                    using (var before = BitmapFromSnapshot(motionFrame))
                                        pageReplaced = PageReplaced(before, bitmap, 0);
                                if (_navigation is { } navigationAfterRestoreAnalysis
                                    && (navigationAfterRestoreAnalysis.Generation != navigationGeneration
                                        || navigationAfterRestoreAnalysis.IsActive)) continue;
                                if (expectedVersion == _version && ReferenceEquals(motionTranslation, candidate)
                                    && candidate.Bounds == bounds.Value && analysis is not null
                                    && !pageReplaced
                                    && TryApplyScroll(candidate, analysis, out var restored)
                                    && HasCompleteOcrProofs(bitmap, restored))
                                {
                                    if (analysis.Shift != 0) scrollRevision++;
                                    held = restored;
                                    heldMatchesCurrent = true;
                                    stableTranslation = restored;
                                    stableRegions = restored.RegionFingerprints;
                                    recognizedFrame = null;
                                }
                                else if (expectedVersion == _version && ReferenceEquals(motionTranslation, candidate))
                                {
                                    motionTranslation = null;
                                    stableRegions = null;
                                    stableTranslation = null;
                                    recognizedFrame = null;
                                    captionsSuppressedForMotion = false;
                                    _version++;
                                    _overlay.Clear(); acceptedLayer = null;
                                    TraceFlicker("clear-restore-proof-rejected");
                                    held = null;
                                    heldMatchesCurrent = false;
                                }
                            }
                            if (captionsSuppressedForMotion && held is not null && heldMatchesCurrent)
                            {
                                int expectedVersion = _version;
                                var refreshed = await RefreshFrameFitsAsync(held, expectedVersion);
                                if (refreshed is null || expectedVersion != _version
                                    || _navigation is { } navigationAfterFit
                                        && (navigationAfterFit.Generation != navigationGeneration || navigationAfterFit.IsActive))
                                    continue;
                                if (ReferenceEquals(stableTranslation, held)) stableTranslation = refreshed;
                                if (ReferenceEquals(recognizedFrame, held)) recognizedFrame = refreshed;
                                held = refreshed;
                                captionsSuppressedForMotion = false;
                                motionTranslation = null;
                                try
                                {
                                    _overlay.RenderPrepared(held.Bounds, held.Regions, held.Translations, style, held.PreparedStyles, padding,
                                        held.Frame, source.Split('-', 2)[0] == "ja" && target == "th",
                                        allowMissingTranslations: true, captionStyle: captionProfile,
                                        cancellationToken: token, canonicalPassages: held.CanonicalPassages, preparedCaptions: held.CaptionStyles);
                                    _overlay.ConfirmRender();
                                    acceptedLayer = held;
                                    TraceFlicker("render-restored");
                                    TryWriteLiveEvidence(held.Bounds, _version, "restored", token, held);
                                    int translated = held.TranslatedBlockCount;
                                    _status($"Captions restored after scrolling · {translated} translated blocks.");
                                }
                                catch (SubtitleLayoutException error)
                                {
                                    if (acceptedLayer is { } accepted && accepted.Bounds == bounds.Value
                                        && RegionsMatch(bitmap, accepted.RegionFingerprints, accepted.Frame))
                                    {
                                        _overlay.RestorePrevious();
                                        if (((Canvas)_overlay.Content).Children.Count > 0) _overlay.Show();
                                        stableTranslation = accepted;
                                        stableRegions = accepted.RegionFingerprints;
                                        TryWriteLiveEvidence(accepted.Bounds, _version, "verified-partial", token, accepted);
                                        TraceFlicker("rollback-restore-layout-failed", new { limit = error.Limit });
                                        _status(error.Message + " Verified captions remain; watching for changes.");
                                    }
                                    else
                                    {
                                        _overlay.Clear(); acceptedLayer = null;
                                        TraceFlicker("clear-restore-layout-failed", new { limit = error.Limit });
                                        _status(error.Message + " Watching for changes.");
                                    }
                                }
                            }
                        }
                        if (previousHash is null || boundsChanged || textChanged || scanDue)
                        {
                            if (boundsChanged || textChanged)
                            {
                                resultMismatchRetries = 0;
                                retryLimitFrame = null;
                            }
                            _version++;
                            // Stop obsolete page preparation/queuing; what a worker still has of it is canceled there, without a reload.
                            if (boundsChanged || textChanged) pendingCancellation?.Cancel();
                            if (scanDue)
                            {
                                lastScanStarted = now;
                                TraceFlicker("rescan-background-change");
                                _status("Checking for new or moved text\u2026");
                            }
                            if (boundsChanged)
                            {
                                chromeEvidence = new ScrollAlignment.ChromeEvidence();
                                stableRegions = null;
                                stableTranslation = null;
                                motionTranslation = null;
                                recognizedFrame = null;
                                lastScanHash = null;
                                captionFrameHashes.Clear();
                                DropScanFrame();
                                captionsSuppressedForMotion = false;
                                quietCapturedFrames = 0;
                                _overlay.Clear(); acceptedLayer = null;
                                TraceFlicker("clear-bounds-changed");
                            }
                            else if (textChanged && (stableRegions is not null || recognizedFrame is not null))
                            {
                                stableRegions = null;
                                stableTranslation = null;
                                recognizedFrame = null;
                                if (motionTranslation is null)
                                {
                                    captionsSuppressedForMotion = false;
                                    _overlay.Clear(); acceptedLayer = null;
                                    TraceFlicker("clear-source-changed");
                                }
                                else
                                {
                                    captionsSuppressedForMotion = true;
                                    _overlay.Suspend();
                                    TraceFlicker("suspend-retained-motion-frame");
                                }
                            }
                        }
                        previousBounds = bounds.Value;
                        if (pending is { IsCompleted: true })
                        {
                            TranslatedFrame? result = null;
                            try { result = await pending; }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                            catch (Exception error) when (!token.IsCancellationRequested && WorkerException.Cost(error) != Fault.Fatal)
                            {
                                // The page keeps what it shows and is read again, twice at most. A worker has tried again by itself.
                                if (processedVersion == _version && error is not WorkerException && resultMismatchRetries++ < 2)
                                {
                                    _version++;
                                    changedAt = now;
                                    quietCapturedFrames = 0;
                                    TraceFlicker("retry-pass-failed");
                                }
                                else if (processedVersion == _version)
                                {
                                    retryLimitFrame = Snapshot(pendingFrame ?? bitmap);
                                    retryLimitRegions = retryLimitTextRegions = new[] { new Rectangle(0, 0, retryLimitFrame.PixelWidth, retryLimitFrame.PixelHeight) };
                                    TraceFlicker("pass-retry-limit");
                                    _status("This page could not be processed. Watching for changes. " + error.Message);
                                }
                            }
                            finally { EndPending(); }
                            bool resultMatches = result is not null && result.Version == _version
                                && RegionsMatch(bitmap, result.RegionFingerprints);
                            bool resultPartial = false;
                            Rectangle[] resultEvidenceBounds = result?.Regions.Select((region, index) => {
                                var evidence = Rectangle.Union(region.Bounds, region.SourceEvidenceBounds ?? region.Bounds);
                                return index < result.OcrProofs.Length ? Rectangle.Union(evidence, result.OcrProofs[index].CropBounds) : evidence;
                            }).ToArray() ?? Array.Empty<Rectangle>();
                            var resultTextBounds = result?.Regions.Select(region => region.Bounds).ToArray() ?? Array.Empty<Rectangle>();
                            if (result is not null && result.Version == _version && !resultMatches && result.Frame is not null)
                            {
                                int expectedVersion = _version;
                                var analysis = await AnalyzeScrollAsync(result.Frame, bitmap, result.Regions,
                                    result.OcrProofs, checkEquivalent: true, token);
                                token.ThrowIfCancellationRequested();
                                if (_navigation is { } navigationAfterResultAnalysis
                                    && (navigationAfterResultAnalysis.Generation != navigationGeneration
                                        || navigationAfterResultAnalysis.IsActive)) continue;
                                if (expectedVersion == _version && analysis is not null
                                    && TryApplyScroll(result, analysis, out var aligned))
                                {
                                    resultPartial = aligned.Regions.Count < result.Regions.Count && analysis.Shift == 0;
                                    result = aligned;
                                    resultMatches = true;
                                }
                            }
                            if (result is not null && result.Version == _version)
                            {
                                result = await RefreshFrameFitsAsync(result, _version);
                                if (result is null || result.Version != _version
                                    || _navigation is { } navigationAfterFit
                                        && (navigationAfterFit.Generation != navigationGeneration || navigationAfterFit.IsActive))
                                    continue;
                            }
                            if (result is not null && result.Version == _version && resultMatches)
                            {
                                if (!resultPartial) resultMismatchRetries = 0;
                                bool captionsUnchanged = stableTranslation is not null
                                    && stableTranslation.Bounds == result.Bounds
                                    && stableTranslation.Regions.SequenceEqual(result.Regions)
                                    && stableTranslation.Translations.SequenceEqual(result.Translations, StringComparer.Ordinal)
                                    && (stableTranslation.CanonicalPassages ?? Array.Empty<CanonicalPassageResult>()).SequenceEqual(result.CanonicalPassages ?? Array.Empty<CanonicalPassageResult>());
                                if (captionsUnchanged)
                                    captionsUnchanged = await _overlay.UnderlyingVisualPixelsMatchAsync(result.Bounds,
                                        stableTranslation!.Frame, result.Frame, token);
                                if (token.IsCancellationRequested || result.Version != _version
                                    || _navigation is { } navigationAfterPixelCheck
                                    && (navigationAfterPixelCheck.Generation != navigationGeneration
                                        || navigationAfterPixelCheck.IsActive))
                                    continue;
                                if (captionsSuppressedForMotion)
                                {
                                    motionTranslation = null;
                                    stableRegions = result.RegionFingerprints;
                                    stableTranslation = result;
                                    recognizedFrame = null;
                                    lastScanHash = result.FrameHash;
                                    lastScanStarted = result.ScanStarted;
                                    TraceFlicker("result-held-during-motion");
                                }
                                else try
                                {
                                    motionTranslation = null;
                                    var layoutTimer = Stopwatch.StartNew();
                                    int untranslated = result.UntranslatedBlocks.Length;   // before those without a place count as such
                                    if (!captionsUnchanged)
                                        _overlay.RenderPrepared(result.Bounds, result.Regions, result.Translations, style, result.PreparedStyles, padding,
                                            result.Frame, source.Split('-', 2)[0] == "ja" && target == "th", allowMissingTranslations: untranslated > 0,
                                            captionStyle: captionProfile, cancellationToken: token, canonicalPassages: result.CanonicalPassages,
                                            reveal: true, preparedCaptions: result.CaptionStyles);
                                    layoutTimer.Stop();
                                    _overlay.ConfirmRender();
                                    bool layoutPartial = _overlay.Outcomes.Any(outcome => outcome.Placement is "unresolved" or "layout-failed");
                                    if (layoutPartial) result = RetainPlacedCaptions(result, _overlay.Outcomes);
                                    acceptedLayer = result;
                                    TryWriteLiveEvidence(result.Bounds, _version, resultPartial || layoutPartial ? "verified-partial" : "complete",
                                        token, result, !captionsUnchanged);
                                    stableRegions = result.RegionFingerprints;
                                    stableTranslation = result;
                                    recognizedFrame = null;
                                    lastScanHash = result.FrameHash;
                                    lastScanStarted = result.ScanStarted;
                                    if (!captionsUnchanged) captionFrameHashes.Clear();
                                    if (result.FrameHash is { } scanned && captionFrameHashes.Count < 8) captionFrameHashes.Add(scanned);
                                    TraceFlicker(resultPartial || layoutPartial ? "render-verified-partial" : captionsUnchanged ? "accepted-without-render" : "render-complete",
                                        layoutPartial ? new { limits = _overlay.Outcomes.Where(outcome => outcome.Placement == "layout-failed").Select(outcome => outcome.CoverReason).Distinct().ToArray() } : null);
                                    var unreadable = result.UnreadableCount > 0 ? $" \u00b7 {result.UnreadableCount} unreadable blocks; try zooming in" : "";
                                    string processing = progressiveManga
                                        ? $"processing {result.OcrMs + result.TranslationMs:N0} ms"
                                        : $"OCR {result.OcrMs:N0} ms · translation {result.TranslationMs:N0} ms";
                                    var headingStatus = captionProfile.Role == CaptionRole.Auto ? $", {_overlay.StyledHeadingCount} styled headings" : "";
                                    int unresolved = _overlay.Outcomes.Count(outcome => outcome.Placement is "unresolved" or "layout-failed");
                                    int incomplete = _overlay.Outcomes.Count(outcome => outcome.Cover is "unresolved" or "incomplete-footprint");
                                    string layoutStatus = unresolved > 0 || incomplete > 0
                                        ? $" · {unresolved} unplaced, {incomplete} incomplete source covers" : "";
                                    int pendingCaptions = _overlay.Outcomes.Count(outcome => outcome.Placement == "pending") - untranslated;
                                    if (pendingCaptions > 0) layoutStatus += $" · {pendingCaptions} pending captions";
                                    if (untranslated > 0) layoutStatus += $" · {untranslated} could not be translated";
                                    int partlyVisible = _overlay.Outcomes.Count(outcome => outcome.Placement == "incomplete-source");
                                    if (partlyVisible > 0) layoutStatus += $" · {partlyVisible} partly visible; scroll to read";
                                    int translatedCount = result.TranslatedBlockCount;
                                    _status($"{translatedCount} translated blocks{headingStatus} · local model · capture {result.CaptureMs:N0} ms · {processing} · layout {layoutTimer.ElapsedMilliseconds:N0} ms{unreadable}{layoutStatus}{SlowWay()}");
                                }
                                catch (SubtitleLayoutException error)
                                {
                                    bool retained = acceptedLayer is { } accepted && accepted.Bounds == bounds.Value
                                        && RegionsMatch(bitmap, accepted.RegionFingerprints, accepted.Frame);
                                    if (retained) _overlay.RestorePrevious();
                                    else { _overlay.Clear(); acceptedLayer = null; }
                                    stableTranslation = retained ? acceptedLayer : result with {
                                        Translations = new string[result.Regions.Count], CanonicalPassages = Array.Empty<CanonicalPassageResult>() };
                                    stableRegions = stableTranslation!.RegionFingerprints;
                                    recognizedFrame = null;
                                    lastScanHash = result.FrameHash;
                                    lastScanStarted = result.ScanStarted;
                                    captionFrameHashes.Clear();
                                    if (result.FrameHash is { } scanned) captionFrameHashes.Add(scanned);
                                    TryWriteLiveEvidence(result.Bounds, _version, "verified-partial", token, stableTranslation);
                                    TraceFlicker(retained ? "rollback-final-layout-failed" : "clear-final-layout-failed", new { limit = error.Limit });
                                    _status(error.Message + (retained ? " Verified captions remain; watching for changes." : " No captions fit; watching for changes."));
                                }
                            }
                            if (result is not null && result.Version == _version && (!resultMatches || resultPartial))
                            {
                                if (!resultMatches)
                                {
                                    // Keep the completed page visible while retrying; its original proofs stay unverified.
                                    try
                                    {
                                        if (!captionsSuppressedForMotion)
                                        {
                                            _overlay.RenderPrepared(result.Bounds, result.Regions, result.Translations, style, result.PreparedStyles, padding,
                                                result.Frame, source.Split('-', 2)[0] == "ja" && target == "th",
                                                allowMissingTranslations: result.UntranslatedBlocks.Length > 0,
                                                captionStyle: captionProfile, cancellationToken: token, canonicalPassages: result.CanonicalPassages,
                                                preparedCaptions: result.CaptionStyles);
                                            _overlay.ConfirmRender();
                                            acceptedLayer = result;
                                        }
                                        stableTranslation = result;
                                        stableRegions = FingerprintRegions(bitmap, result.Regions);
                                    }
                                    catch (SubtitleLayoutException error)
                                    {
                                        _overlay.RestorePrevious();
                                        TraceFlicker("rollback-unmatched-layout-failed", new { limit = error.Limit });
                                    }
                                }
                                if (!captionsSuppressedForMotion) motionTranslation = null;
                                recognizedFrame = null;
                                if (resultMismatchRetries++ < 2)
                                {
                                    _version++;
                                    changedAt = now;
                                    quietCapturedFrames = 0;
                                    TraceFlicker("retry-result-pixels-mismatch");
                                }
                                else
                                {
                                    retryLimitFrame = Snapshot(bitmap);
                                    retryLimitRegions = resultEvidenceBounds;
                                    retryLimitTextRegions = resultTextBounds;
                                    TraceFlicker("result-pixels-retry-limit");
                                    _status("Source pixels changed during processing; retry limit reached. "
                                        + (stableTranslation?.TranslatedBlockCount > 0 && _overlay.IsVisible
                                            ? resultMatches ? "Verified captions remain; watching for changes."
                                                : "Last complete result shown; current pixels are unverified. Watching for changes."
                                            : "No captions available; watching for changes."));
                                }
                            }
                        }
                        // Background-only animation keeps the current captions; scan changed pages once the worker is free.
                        if (retryLimitFrame is null && pending is null && processedVersion != _version && quietCapturedFrames >= 2
                            && Environment.TickCount64 - changedAt >= 160)
                        {
                            processedVersion = _version;
                            pendingCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                            lastScanStarted = Environment.TickCount64;
                            lastScanHash = hash;
                            var priorScan = lastScanFrame is null ? null : (Bitmap)lastScanFrame.Clone();
                            DropScanFrame();
                            // An unchanged capture is not kept as previousFrame, so the scan can take it without a copy.
                            lastScanFrame = frameChanged ? (Bitmap)bitmap.Clone() : bitmap;
                            bitmapTransferred |= !frameChanged;
                            pendingFrame = lastScanFrame;
                            int scanScrollRevision = scrollRevision;
                            TraceFlicker("inference-start");
                            pending = RunPassAsync(new(pendingFrame, bounds.Value, _version, source, target, hideOriginals,
                                style == SubtitleStyle.Overwrite, progressiveManga || stableTranslation is null,
                                warmup, capture.ElapsedMs, hash, lastScanStarted, chromeEvidence, priorScan, stableTranslation, Scope),
                                style, padding, captionProfile, QaTrace, frame => {
                                    if (scanScrollRevision == scrollRevision) recognizedFrame = frame;
                                },
                                frame => recognizedFrame is { } current && current.Version == _version
                                    && scanScrollRevision == scrollRevision
                                    && ReferenceEquals(current.Frame, frame) && !captionsSuppressedForMotion,
                                frame => acceptedLayer = frame, pendingCancellation.Token);
                        }
                        if (frameChanged)
                        {
                            var oldPreviousFrame = previousFrame;
                            previousFrame = bitmap;
                            previousHash = hash;
                            bitmapTransferred = true;
                            oldPreviousFrame?.Dispose();
                        }
                    }
                    finally
                    {
                        if (!bitmapTransferred) bitmap.Dispose();
                    }
                }
                // A finished pass is taken up at once, against a fresh capture.
                var pause = Task.Delay(100, token);
                if (pending is not { IsCompleted: false } || await Task.WhenAny(pending, pause) == pause) await pause;
            }
        }
        finally
        {
            if (_navigation is not null) _navigation.Navigation -= NavigationStarted;
            previousFrame?.Dispose();
            DropScanFrame();
            _version++;
            _overlay.Clear(); acceptedLayer = null;
            TraceFlicker("clear-session-ended");
            pendingCancellation?.Cancel();
            try
            {
                if (pending is not null)
                {
                    try { await pending; }
                    catch (OperationCanceledException) when (token.IsCancellationRequested || pendingCancellation?.IsCancellationRequested == true) { }
                    catch (Exception error) when (WorkerException.Cost(error) != Fault.Fatal) { TraceFlicker("pass-failed-at-end"); }
                }
            }
            finally
            {
                pendingCancellation?.Dispose();
                pendingFrame?.Dispose();
                try { await warmup; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                finally
                {
                    try { await layoutWarmup; }
                    finally
                    {
                        await _progressWrites;
                        await _ocr.DisposeAsync();
                        TraceFlicker("worker-shutdown", _ocr.Shutdown);
                        if (ShutdownText(_ocr.Shutdown) is { } text) _status(text);
                    }
                }
            }
        }
    }

    private static string? ShutdownText(WorkerShutdown? shutdown) => shutdown switch
    {
        { Outcome: "failed" } => $"The OCR worker did not confirm releasing its models ({shutdown.Failure}); it was stopped.",
        _ => null
    };

    private static Task<(Bitmap Bitmap, byte[] Hash, long ElapsedMs, bool? ChangedFromPrevious, bool? ChangedFromScan)> CaptureFrameAsync(
        ScreenCapture.Session session, Rectangle bounds, Bitmap? previous, byte[]? previousHash,
        Bitmap? lastScan, byte[]? lastScanHash, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        Bitmap? bitmap = null;
        try
        {
            bitmap = session.Capture(bounds, token);
            token.ThrowIfCancellationRequested();
            var hash = Fingerprint(bitmap);
            token.ThrowIfCancellationRequested();
            timer.Stop();
            bool? Changed(Bitmap? compared, byte[]? comparedHash) => compared is null || comparedHash is null
                || hash.AsSpan().SequenceEqual(comparedHash) ? null : MeaningfullyDifferent(compared, bitmap);
            bool? changedFromPrevious = Changed(previous, previousHash);
            token.ThrowIfCancellationRequested();
            bool? changedFromScan = Changed(lastScan, lastScanHash);
            token.ThrowIfCancellationRequested();
            return (bitmap, hash, timer.ElapsedMilliseconds, changedFromPrevious, changedFromScan);
        }
        catch
        {
            bitmap?.Dispose();
            throw;
        }
    }, token);

    private static Task<ScrollAnalysis?> AnalyzeScrollAsync(BitmapSource previousFrame, Bitmap currentFrame,
        IReadOnlyList<TextRegion> regions, IReadOnlyList<OcrRegionProof> proofs,
        bool checkEquivalent, CancellationToken token, bool tryExactShift = false)
    {
        var sourceRegions = regions.ToArray();
        var sourceProofs = proofs.ToArray();
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            using var previous = BitmapFromSnapshot(previousFrame);
            if (checkEquivalent && !MeaningfullyDifferent(previous, currentFrame))
                return VerifyStationaryRegions(previous, currentFrame, sourceRegions, sourceProofs);
            int shift = 0;
            TextRegion[] shifted;
            int[] retainedIndices;
            if (!tryExactShift || !ScrollAlignment.TryMatchRegionsAfterShift(previous, currentFrame,
                    sourceRegions, 0, out shifted, out retainedIndices))
            {
                if (!ScrollAlignment.TryEstimateVerticalShift(previous, currentFrame, out shift)
                    || !ScrollAlignment.TryMatchRegionsAfterShift(previous, currentFrame, sourceRegions, shift,
                        out shifted, out retainedIndices))
                    return checkEquivalent ? VerifyStationaryRegions(previous, currentFrame, sourceRegions, sourceProofs) : null;
            }
            token.ThrowIfCancellationRequested();
            var fingerprints = FingerprintRegions(currentFrame, shifted);
            var shiftedProofs = ScrollAlignment.ShiftOcrProofs(previous, currentFrame, sourceRegions,
                sourceProofs, retainedIndices, shifted);
            var frame = Snapshot(currentFrame);
            token.ThrowIfCancellationRequested();
            return new ScrollAnalysis(false, shift, retainedIndices.Select(index => sourceRegions[index].Bounds).ToArray(),
                shifted.Select(region => region.Bounds).ToArray(), retainedIndices, frame, fingerprints, shiftedProofs, Fingerprint(currentFrame));
        }, token);
    }

    private static ScrollAnalysis? VerifyStationaryRegions(Bitmap previous, Bitmap current,
        TextRegion[] regions, OcrRegionProof[] proofs)
    {
        if (previous.Size != current.Size) return null;
        var image = new Rectangle(0, 0, current.Width, current.Height);
        var matching = regions.Select((region, index) => {
            var evidence = Rectangle.Union(region.Bounds, region.SourceEvidenceBounds ?? region.Bounds);
            if (index < proofs.Length) evidence = Rectangle.Union(evidence, proofs[index].CropBounds);
            return image.Contains(region.Bounds) && !MeaningfullyDifferent(previous, current, 1,
                Rectangle.Intersect(image, evidence));
        }).ToArray();
        foreach (var group in regions.Select((region, index) => (region, index)).GroupBy(item =>
                     (item.region.PassageId, Evidence: item.region.PassageId is null ? item.region.SourceEvidenceBounds : null,
                         Single: item.region.PassageId is null && item.region.SourceEvidenceBounds is null ? item.index : -1)))
            if (group.Any(item => !matching[item.index]))
                foreach (var item in group) matching[item.index] = false;
        bool equivalent = matching.All(value => value);
        bool[] ready = TextRegion.TranslationReady(regions);
        int[] indices = Enumerable.Range(0, regions.Length)
            .Where(index => matching[index] && (equivalent || ready[index] || regions[index].KeepOriginal)).ToArray();
        if (indices.Length == 0) return null;
        var retained = indices.Select(index => regions[index]).ToArray();
        var verified = ScrollAlignment.ValidateOcrProofs(previous, regions, proofs).ToHashSet();
        var refreshedProofs = ScrollAlignment.FingerprintOcrInputs(current, retained);
        for (int i = 0; i < retained.Length; i++)
            if (!verified.Contains(retained[i])) refreshedProofs[i] = refreshedProofs[i] with { Hash = Array.Empty<byte>() };
        var bounds = retained.Select(region => region.Bounds).ToArray();
        return new(equivalent, 0, bounds, bounds, indices, Snapshot(current), FingerprintRegions(current, retained), refreshedProofs, Fingerprint(current));
    }

    private static bool HasCompleteOcrProofs(Bitmap bitmap, TranslatedFrame frame)
    {
        int expected = frame.Regions.Count(region => !string.IsNullOrWhiteSpace(region.Text));
        return expected > 0
            && ScrollAlignment.ValidateOcrProofs(bitmap, frame.Regions, frame.OcrProofs).Length == expected;
    }

    private bool TryApplyScroll(TranslatedFrame source, ScrollAnalysis analysis,
        out TranslatedFrame updated)
    {
        updated = source;
        if (analysis.Frame is null
            || analysis.Indices.Length != analysis.SourceBounds.Length
            || analysis.Indices.Length != analysis.ShiftedBounds.Length
            || analysis.Indices.Length != analysis.Fingerprints.Length
            || analysis.Indices.Length != analysis.OcrProofs.Length) return false;
        bool[] sourceReady = TextRegion.TranslationReady(source.Regions);
        string[] sourceContexts = TextRegion.Contexts(source.Regions);
        var regions = new TextRegion[analysis.Indices.Length];
        var translations = new string[analysis.Indices.Length];
        var styles = new SourceStyleEvidence?[analysis.Indices.Length];
        var pageStyles = source.CaptionStyles is null ? null : new SourceStyleEvidence?[analysis.Indices.Length];
        var profiles = source.CaptionStyles is null ? null : new CaptionStyleProfile[analysis.Indices.Length];
        var abstainedFits = source.CaptionStyles?.AbstainedDisplayFits is null ? null : new DisplayFit?[analysis.Indices.Length];
        var sourceStyles = source.PreparedStyles;
        for (int i = 0; i < analysis.Indices.Length; i++)
        {
            int index = analysis.Indices[i];
            if ((uint)index >= (uint)source.Regions.Count || (uint)index >= (uint)source.Translations.Count
                || source.Regions[index].Bounds != analysis.SourceBounds[i]) return false;
            Rectangle? evidenceBounds = source.Regions[index].SourceEvidenceBounds;
            if (evidenceBounds is { } proofBounds)
            {
                proofBounds.Offset(analysis.ShiftedBounds[i].X - source.Regions[index].Bounds.X, analysis.ShiftedBounds[i].Y - source.Regions[index].Bounds.Y);
                evidenceBounds = proofBounds;
            }
            string? verifiedContext = source.Regions[index].VerifiedPassageContext;
            if (sourceReady[index] && source.Regions[index].PassageId is not null && analysis.OcrProofs[i].Hash.Length > 0)
                verifiedContext = sourceContexts[index][(sourceContexts[index].IndexOf('\n') + 1)..];
            regions[i] = source.Regions[index] with { Bounds = analysis.ShiftedBounds[i],
                SourceEvidenceBounds = evidenceBounds, VerifiedPassageContext = verifiedContext,
                Ownership = source.Regions[index].Ownership?.Shift(analysis.ShiftedBounds[i].X - source.Regions[index].Bounds.X,
                    analysis.ShiftedBounds[i].Y - source.Regions[index].Bounds.Y),
                StyleSupport = source.Regions[index].StyleSupport?.Shift(analysis.ShiftedBounds[i].X - source.Regions[index].Bounds.X,
                    analysis.ShiftedBounds[i].Y - source.Regions[index].Bounds.Y) };
            translations[i] = source.Translations[index];
            styles[i] = sourceStyles[index];
            if (styles[i]?.Footprint is { } footprint)
                styles[i] = styles[i]! with { Footprint = new System.Windows.Rect(
                    footprint.X + analysis.ShiftedBounds[i].X - source.Regions[index].Bounds.X,
                    footprint.Y + analysis.ShiftedBounds[i].Y - source.Regions[index].Bounds.Y, footprint.Width, footprint.Height) };
            if (pageStyles is not null)
            {
                pageStyles[i] = source.CaptionStyles!.Evidence[index];
                if (pageStyles[i]?.Footprint is { } pageFootprint)
                    pageStyles[i] = pageStyles[i]! with { Footprint = new System.Windows.Rect(
                        pageFootprint.X + analysis.ShiftedBounds[i].X - source.Regions[index].Bounds.X,
                        pageFootprint.Y + analysis.ShiftedBounds[i].Y - source.Regions[index].Bounds.Y, pageFootprint.Width, pageFootprint.Height) };
                profiles![i] = source.CaptionStyles.Profiles[index];
                if (profiles[i].DisplayFit is { } fit)
                    profiles[i] = profiles[i] with { DisplayFit = fit with { Footprint = new System.Windows.Rect(
                        fit.Footprint.X + analysis.ShiftedBounds[i].X - source.Regions[index].Bounds.X,
                        fit.Footprint.Y + analysis.ShiftedBounds[i].Y - source.Regions[index].Bounds.Y,
                        fit.Footprint.Width, fit.Footprint.Height) } };
                if (abstainedFits is not null && source.CaptionStyles.AbstainedDisplayFits![index] is { } abstained)
                    abstainedFits[i] = abstained with { Footprint = new System.Windows.Rect(
                        abstained.Footprint.X + analysis.ShiftedBounds[i].X - source.Regions[index].Bounds.X,
                        abstained.Footprint.Y + analysis.ShiftedBounds[i].Y - source.Regions[index].Bounds.Y,
                        abstained.Footprint.Width, abstained.Footprint.Height) };
            }
        }
        updated = source with { Regions = regions, Translations = translations, Frame = analysis.Frame, Styles = styles,
            CaptionStyles = source.CaptionStyles is { } prepared ? new PreparedCaptionStyles(pageStyles!,
                profiles!,
                analysis.Indices.Select(index => prepared.Notes[index]).ToArray(),
                analysis.Indices.Select(index => prepared.Hierarchies[index]).ToArray(),
                analysis.Indices.Select(index => prepared.Targets[index]).ToArray())
                { Emphasis = prepared.Emphasis is { } emphasis ? analysis.Indices.Select(index => emphasis[index]).ToArray() : null,
                    AccentMappings = prepared.AccentMappings is { } mappings ? analysis.Indices.Select(index => mappings[index]).ToArray() : null,
                    AbstainedDisplayFits = abstainedFits, PendingInpaint = prepared.PendingInpaint,
                    LayoutProfiles = prepared.LayoutProfiles is { } layout ? analysis.Indices.Select((index, i) =>
                        layout[index] with { DisplayFit = profiles![i].DisplayFit }).ToArray() : null } : null,
            CanonicalPassages = RemapCanonical(_translator, source.CanonicalPassages, regions),
            UnreadableCount = regions.Count(region => string.IsNullOrWhiteSpace(region.Text)),
            RegionFingerprints = analysis.Fingerprints, OcrProofs = analysis.OcrProofs,
            FrameHash = analysis.FrameHash };
        _overlay.RetainSizeCalibration(source.Frame, analysis.Frame,
            analysis.Indices.Select(index => source.Regions[index]).ToArray(), regions);
        return true;
    }

    internal static IReadOnlyList<CanonicalPassageResult> RemapCanonical(LocalTranslator translator,
        IReadOnlyList<CanonicalPassageResult>? prior, IReadOnlyList<TextRegion> regions)
    {
        if (prior is null) return Array.Empty<CanonicalPassageResult>();
        var result = new List<CanonicalPassageResult>();
        foreach (var binding in CanonicalPassages.Bind(regions, prior))
        {
            var old = prior.FirstOrDefault(passage => passage.AssociationId == binding.AssociationId
                && passage.Translation.Source == binding.Source
                && translator.SeriesMatches(binding.Source, passage.Translation.Series));
            if (old is not null) result.Add(old with { RegionIndices = binding.RegionIndices, SourceOrders = binding.SourceOrders });
        }
        return result.ToArray();
    }

    /// <summary>Runs one pass against the caption window. The replay harness starts its passes here too.</summary>
    internal async Task<TranslatedFrame?> RunPassAsync(PagePass.Page page, SubtitleStyle style, int padding, CaptionStyleProfile captionProfile,
        Action<string, object?> trace, Action<TranslatedFrame> published, Func<BitmapSource?, bool> holds, Action<TranslatedFrame?>? accepted,
        CancellationToken token)
    {
        var events = new PassTrace(page.Generation, trace);
        using var view = new OverlayPageView(_overlay, _status, () => _version, page, style, padding, captionProfile, events) {
            Published = published, Holds = holds, Accepted = accepted,
            Drawn = drawToken => TryWriteLiveEvidence(page.Bounds, page.Generation, "progressive", drawToken) };
        return await new PagePass(_ocr, _translator, view, page, events).RunAsync(token);
    }

    internal static BitmapSource Snapshot(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var image = BitmapSource.Create(bitmap.Width, bitmap.Height, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, data.Scan0, Math.Abs(data.Stride) * data.Height, data.Stride);
            image.Freeze();
            return image;
        }
        finally { bitmap.UnlockBits(data); }
    }

    private static Bitmap BitmapFromSnapshot(BitmapSource frame)
    {
        var bitmap = new Bitmap(frame.PixelWidth, frame.PixelHeight, PixelFormat.Format32bppArgb);
        try
        {
            BitmapData? data = null;
            try
            {
                data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.WriteOnly,
                    PixelFormat.Format32bppArgb);
                if (data.Stride <= 0) throw new InvalidOperationException("The bitmap has an unsupported scanline order.");
                frame.CopyPixels(new System.Windows.Int32Rect(0, 0, bitmap.Width, bitmap.Height), data.Scan0,
                    checked(data.Stride * bitmap.Height), data.Stride);
            }
            finally
            {
                if (data is not null) bitmap.UnlockBits(data);
            }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }
    internal static byte[] Fingerprint(Bitmap bitmap)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        int stride = Math.Abs(data.Stride);
        var bytes = ArrayPool<byte>.Shared.Rent(stride);
        try
        {
            for (int row = 0; row < bitmap.Height; row++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), bytes, 0, stride);
                hash.AppendData(bytes.AsSpan(0, stride));
            }
            return hash.GetHashAndReset();
        }
        finally { bitmap.UnlockBits(data); ArrayPool<byte>.Shared.Return(bytes); }
    }

    // A page turn leaves the held regions (web text around the reader) in place but swaps the page: a restore with no
    // scroll while over a tenth of the frame changed is a new page and needs a fresh scan.
    internal static bool PageReplaced(Bitmap before, Bitmap after, int shift) => shift == 0 && before.Size == after.Size
        && MeaningfullyDifferent(before, after, after.Width * after.Height / 10);

    // ponytail: Ignore fewer than 128 visibly changed pixels; lower this if tiny readable glyph edits are missed.
    internal static bool MeaningfullyDifferent(Bitmap first, Bitmap second, int threshold = 128, Rectangle? region = null,
        IReadOnlyList<Rectangle>? excluded = null)
    {
        if (first.Size != second.Size) return true;
        var bounds = region ?? new Rectangle(0, 0, first.Width, first.Height);
        if (bounds.Width <= 0 || bounds.Height <= 0) return false;
        int width = bounds.Width;
        int height = bounds.Height;
        int rowLength = width * 4;
        var a = first.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData? b = null;
        var left = ArrayPool<byte>.Shared.Rent(rowLength);
        var right = ArrayPool<byte>.Shared.Rent(rowLength);
        try
        {
            b = second.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            int changed = 0;
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(a.Scan0, y * a.Stride), left, 0, rowLength);
                Marshal.Copy(IntPtr.Add(b.Scan0, y * b.Stride), right, 0, rowLength);
                if (excluded is not null)
                    foreach (var rectangle in excluded)
                    {
                        if (bounds.Y + y < rectangle.Top || bounds.Y + y >= rectangle.Bottom) continue;
                        int start = Math.Max(bounds.Left, rectangle.Left) - bounds.Left;
                        int end = Math.Min(bounds.Right, rectangle.Right) - bounds.Left;
                        if (end <= start) continue;
                        left.AsSpan(start * 4, (end - start) * 4).Clear();
                        right.AsSpan(start * 4, (end - start) * 4).Clear();
                    }
                for (int x = 0; x < rowLength; x += 4)
                    if (Math.Abs(left[x] - right[x]) >= 16 || Math.Abs(left[x + 1] - right[x + 1]) >= 16
                        || Math.Abs(left[x + 2] - right[x + 2]) >= 16)
                        if (++changed >= threshold) return true;
            }
            return false;
        }
        finally
        {
            first.UnlockBits(a);
            if (b is not null) second.UnlockBits(b);
            ArrayPool<byte>.Shared.Return(left);
            ArrayPool<byte>.Shared.Return(right);
        }
    }

    private static RegionFingerprint[] FingerprintRegions(Bitmap bitmap, IReadOnlyList<TextRegion> regions)
    {
        var image = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        int maxRowLength = 1;
        foreach (var region in regions)
            maxRowLength = Math.Max(maxRowLength, Rectangle.Intersect(image, region.Bounds).Width * 4);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var pixels = ArrayPool<byte>.Shared.Rent(maxRowLength);
        BitmapData? data = null;
        try
        {
            data = bitmap.LockBits(image, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var fingerprints = new RegionFingerprint[regions.Count];
            for (int index = 0; index < regions.Count; index++)
            {
                var region = regions[index];
                var bounds = Rectangle.Intersect(image, region.Bounds);
                int rowLength = bounds.Width * 4;
                for (int y = 0; y < bounds.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, (bounds.Y + y) * data.Stride + bounds.X * 4),
                        pixels, 0, rowLength);
                    hash.AppendData(pixels.AsSpan(0, rowLength));
                }
                fingerprints[index] = new RegionFingerprint(region.Bounds, hash.GetHashAndReset());
            }
            return fingerprints;
        }
        finally
        {
            if (data is not null) bitmap.UnlockBits(data);
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }

    private static bool RegionsMatch(Bitmap bitmap, IReadOnlyList<RegionFingerprint> fingerprints, BitmapSource? previous = null)
    {
        var current = FingerprintRegions(bitmap, fingerprints.Select(item => new TextRegion("", item.Bounds)).ToArray());
        if (current.Length == fingerprints.Count && current.Zip(fingerprints)
            .All(pair => pair.First.Bounds == pair.Second.Bounds && pair.First.Hash.AsSpan().SequenceEqual(pair.Second.Hash))) return true;
        return previous is not null && FrameRegionsMatch(previous, bitmap, fingerprints.Select(item => item.Bounds));
    }

    private static bool FrameRegionsMatch(BitmapSource previous, Bitmap current, IEnumerable<Rectangle> regions)
    {
        using var before = BitmapFromSnapshot(previous);
        var image = new Rectangle(0, 0, current.Width, current.Height);
        return before.Size == current.Size && regions.All(region =>
            !MeaningfullyDifferent(before, current, 1, Rectangle.Intersect(image, region)));
    }

    internal static bool RetryLimitChanged(BitmapSource previous, Bitmap current,
        IReadOnlyList<Rectangle> evidence, IReadOnlyList<Rectangle> lettering)
    {
        using var before = BitmapFromSnapshot(previous);
        if (before.Size != current.Size) return true;
        var image = new Rectangle(0, 0, current.Width, current.Height);
        // Container animation cannot restart a frozen page; new lettering or content outside it can.
        return lettering.Any(region => MeaningfullyDifferent(before, current, region: Rectangle.Intersect(image, region)))
            || MeaningfullyDifferent(before, current, excluded: evidence);
    }

    internal static TranslatedFrame RetainPlacedCaptions(TranslatedFrame frame, IReadOnlyList<CaptionOutcome> outcomes)
    {
        var withheld = Enumerable.Range(0, Math.Min(frame.Regions.Count, outcomes.Count))
            .Where(index => outcomes[index].Placement is "unresolved" or "layout-failed").ToHashSet();
        if (withheld.Count == 0) return frame;
        return frame with {
            Translations = frame.Translations.Select((text, index) => withheld.Contains(index) ? "" : text).ToArray(),
            CanonicalPassages = frame.CanonicalPassages?.Where(passage => !passage.RegionIndices.Any(withheld.Contains)).ToArray()
        };
    }

    private sealed record ScrollAnalysis(bool Equivalent, int Shift, Rectangle[] SourceBounds,
        Rectangle[] ShiftedBounds, int[] Indices, BitmapSource? Frame,
        RegionFingerprint[] Fingerprints, OcrRegionProof[] OcrProofs, byte[] FrameHash);
    internal sealed record RegionFingerprint(Rectangle Bounds, byte[] Hash);
    internal sealed record TranslatedFrame(int Version, Rectangle Bounds, IReadOnlyList<TextRegion> Regions,
        IReadOnlyList<string> Translations, long CaptureMs, long OcrMs, long TranslationMs, BitmapSource? Frame,
        int UnreadableCount, RegionFingerprint[] RegionFingerprints, OcrRegionProof[] OcrProofs,
        byte[] FrameHash, long ScanStarted, IReadOnlyList<CanonicalPassageResult>? CanonicalPassages = null,
        IReadOnlyList<SourceStyleEvidence?>? Styles = null, PreparedCaptionStyles? CaptionStyles = null)
    {
        internal IReadOnlyList<SourceStyleEvidence?> PreparedStyles => Styles ?? new SourceStyleEvidence?[Regions.Count];
        private IEnumerable<int> Translated => Enumerable.Range(0, Translations.Count).Where(index => !string.IsNullOrWhiteSpace(Translations[index]))
            .Union(CanonicalPassages?.SelectMany(passage => passage.RegionIndices) ?? Enumerable.Empty<int>());
        internal int TranslatedBlockCount => Translated.Count();
        /// <summary>The blocks of complete passages without a translation. On a finished page the translator has given these up.</summary>
        internal int[] UntranslatedBlocks => Local.CanonicalPassages.Bind(Regions).SelectMany(passage => passage.RegionIndices).Except(Translated).ToArray();
    }
}
