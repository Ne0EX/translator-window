using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Media = System.Windows.Media;

namespace Translumo.Local;

/// <summary>One active frame and one inference. Obsolete results never reach the overlay.</summary>
public sealed class LiveTranslationSession
{
    private readonly SpatialOcr _ocr;
    private readonly LocalTranslator _translator;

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
        var handled = new HashSet<int>();
        foreach (var passage in passages)
        {
            var indices = passage.RegionIndices;
            if (indices.Any(i => prepared.Evidence[i]?.Role is not (null or LetteringRole.Body or LetteringRole.Aside)
                || prepared.Hierarchies[i] == CaptionHierarchy.Title || string.IsNullOrWhiteSpace(prepared.Targets[i]))
                || indices.Length == 1 && prepared.Targets[indices[0]] != passage.Translation.Text) continue;
            var accents = indices.Where(i => !prepared.Profiles[i].ForegroundExplicit)
                .SelectMany(i => prepared.Evidence[i]?.Accents ?? Array.Empty<SourceAccent>()).ToArray();
            if (accents.Length == 0) continue;
            IReadOnlyList<EmphasisSpan>? spans = null; string reason = "marker-unavailable";
            try
            {
                (spans, reason) = await InlineEmphasis.MapTaggedAsync(passage.Translation.Source.SourceText,
                    passage.Translation.Text, accents, async (sentence, cancellation) => (await translator.TranslateCanonicalAsync(
                        new CanonicalSourcePassage(ImmutableArray.Create(sentence), "independent") { NoSheet = true },
                        source, target, cancellation).ConfigureAwait(false)).Text, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { Trace.TraceWarning("Accent translation unavailable: {0}", error.Message); }
            foreach (int i in indices)
            {
                handled.Add(i);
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
        for (int i = 0; i < regions.Count; i++)
        {
            if (handled.Contains(i)) continue;
            if (prepared.Evidence[i]?.Accents is not { Length: > 0 } accents || prepared.Profiles[i].ForegroundExplicit) continue;
            var passage = passages.FirstOrDefault(item => item.RegionIndices.Length == 1 && item.RegionIndices[0] == i
                && item.Translation.Source.Blocks.Length == 1 && item.Translation.Text == prepared.Targets[i]);
            if (passage is null)
            {
                mappings[i] = accents.Select(accent => new AccentMappingResult(accent.SourceText,null,null,
                    regions[i].PassageCount > 1 ? "grouped-passage" : "unavailable")).ToArray();
                continue;
            }
            var translations = new Dictionary<string, string>();
            try
            {
                mapped[i] = await InlineEmphasis.MapAsync(passage.Translation.Source.SourceText, passage.Translation.Text, accents,
                    async (span, cancellation) => translations[span] = (await translator.TranslateCanonicalAsync(
                        new CanonicalSourcePassage(System.Collections.Immutable.ImmutableArray.Create(span), "independent") { NoSheet = true },
                        source, target, cancellation).ConfigureAwait(false)).Text, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Accent translation unavailable: {0}", error.Message); }
            mappings[i] = accents.Select(accent => {
                var span = mapped[i]?.FirstOrDefault(item => item.SourceText == accent.SourceText);
                return new AccentMappingResult(accent.SourceText, translations.GetValueOrDefault(accent.SourceText), span,
                    span is not null ? "span-translation" : translations.ContainsKey(accent.SourceText) ? "unmapped" : "unavailable");
            }).ToArray();
        }
        return prepared with { Emphasis = mapped, AccentMappings = mappings };
    }
    private readonly SubtitleOverlay _overlay;
    private readonly Action<string> _status;
    private readonly NavigationInputObserver? _navigation;
    private readonly string? _diagnosticsDirectory;
    private Task _progressWrites = Task.CompletedTask;
    private Task _fullEvidenceWrite = Task.CompletedTask;
    private int _version;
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
        using var captureSession = new ScreenCapture.Session();
        // Art rebuilt in an earlier session belongs to that session's options and pages.
        InpaintedArt.Clear();
        var captionProfile = CaptionStyles.ResolveInstalled(captionStyle ?? new CaptionStyleOptions())
            with { AutoStyling = _ocr.Reading.AutoStyling };
        bool progressiveManga = hideOriginals && style == SubtitleStyle.Overwrite;
        var warmup = _translator.TranslateAsync(Array.Empty<string>(), source, target, token);
        // The manga worker loads alongside the translator; the first page then only waits for real work.
        if (source.EndsWith("-comic", StringComparison.OrdinalIgnoreCase) || source.EndsWith("-vert", StringComparison.OrdinalIgnoreCase))
            _ = _ocr.WarmAsync(token).ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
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
        BitmapSource? retryLimitFrame = null;
        bool outputLimitFrame = false;
        Rectangle[] retryLimitRegions = Array.Empty<Rectangle>();
        Rectangle[] retryLimitTextRegions = Array.Empty<Rectangle>();
        Task<TranslatedFrame?>? pending = null;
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
        // DEBUG-flicker-1012: temporary, opt-in transition trace; no text/images or per-frame writes.
        int traceEvents = 0;
        string? tracePath = _diagnosticsDirectory is null ? null : Path.Combine(_diagnosticsDirectory,
            $"flicker-trace-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.jsonl");
        bool? traceFrameChanged = null, traceTextChanged = null, traceBoundsChanged = null, traceScanDue = null;
        void TraceFlicker(string reason, object? detail = null)
        {
            if (tracePath is null) return;
            if (!_overlay.Dispatcher.CheckAccess())
            {
                _overlay.Dispatcher.BeginInvoke(new Action(() => TraceFlicker(reason, detail)));
                return;
            }
            try
            {
                // Progressive video needs every hide/clear through the end of the recording.
                bool progress = File.Exists(Path.Combine(_diagnosticsDirectory!, "progress-request"));
                if (!progress && (traceEvents >= 512 || !File.Exists(Path.Combine(_diagnosticsDirectory!, "trace-request")))) return;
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
        void NavigationStarted()
        {
            // Input can precede the source application's page turn by several seconds.
            navigationResponseDeadline = previousFrame is null ? 0 : Environment.TickCount64 + 4000;
            if (navigationEpisodeActive) return;
            navigationEpisodeActive = true;
            resultMismatchRetries = 0;
            if (!outputLimitFrame) retryLimitFrame = null;
            _version++;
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
                        catch (LocalTranslator.OutputLimitException) when (!token.IsCancellationRequested) { }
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
                                    source.Split('-', 2)[0] == "ja" && target == "th", captionStyle: captionProfile,
                                    cancellationToken: token, canonicalPassages: refreshed.CanonicalPassages,
                                    preparedCaptions: refreshed.CaptionStyles);
                                _overlay.ConfirmRender();
                                stableTranslation = refreshed;
                                acceptedLayer = refreshed;
                            }
                            catch (SubtitleLayoutException) { _overlay.RestorePrevious(); }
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
                                // DEBUG-flicker-1012: opt-in frame pair for an input-free suspension; at most six pairs.
                                if (tracePath is not null && traceEvents < 512 && _navigation?.Generation == navigationGeneration
                                    && File.Exists(Path.Combine(_diagnosticsDirectory!, "trace-request"))
                                    && Directory.GetFiles(_diagnosticsDirectory!, "suspend-*.png").Length < 12)
                                {
                                    string stem = Path.Combine(_diagnosticsDirectory!, $"suspend-{traceEvents:D3}");
                                    bitmap.Save(stem + "-current.png", ImageFormat.Png);
                                    previousFrame?.Save(stem + "-previous.png", ImageFormat.Png);
                                }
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
                            // Stop obsolete page preparation/queuing; dispatched worker replies drain without a reload.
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
                            catch (LocalTranslator.OutputLimitException error) when (!token.IsCancellationRequested)
                            {
                                if (processedVersion == _version)
                                {
                                    // Block this source until it changes; never retain partial request publication.
                                    retryLimitFrame = pendingFrame is null ? Snapshot(bitmap) : Snapshot(pendingFrame);
                                    outputLimitFrame = true;
                                    retryLimitRegions = new[] { new Rectangle(0, 0, retryLimitFrame.PixelWidth, retryLimitFrame.PixelHeight) };
                                    retryLimitTextRegions = retryLimitRegions;
                                    stableTranslation = motionTranslation = recognizedFrame = acceptedLayer = null;
                                    stableRegions = null;
                                    captionFrameHashes.Clear();
                                    _overlay.Clear();
                                    TraceFlicker("translation-output-limit");
                                    _status(error.Message + " Watching for source changes.");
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
                                    if (!captionsUnchanged)
                                        _overlay.RenderPrepared(result.Bounds, result.Regions, result.Translations, style, result.PreparedStyles, padding,
                                            result.Frame, source.Split('-', 2)[0] == "ja" && target == "th",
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
                                    int pendingCaptions = _overlay.Outcomes.Count(outcome => outcome.Placement == "pending");
                                    if (pendingCaptions > 0) layoutStatus += $" · {pendingCaptions} pending captions";
                                    int partlyVisible = _overlay.Outcomes.Count(outcome => outcome.Placement == "incomplete-source");
                                    if (partlyVisible > 0) layoutStatus += $" · {partlyVisible} partly visible; scroll to read";
                                    int translatedCount = result.TranslatedBlockCount;
                                    _status($"{translatedCount} translated blocks{headingStatus} · local model · capture {result.CaptureMs:N0} ms · {processing} · layout {layoutTimer.ElapsedMilliseconds:N0} ms{unreadable}{layoutStatus}");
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
                                                captionStyle: captionProfile, cancellationToken: token, canonicalPassages: result.CanonicalPassages,
                                                preparedCaptions: result.CaptionStyles);
                                            _overlay.ConfirmRender();
                                            acceptedLayer = result;
                                        }
                                        stableTranslation = result;
                                        stableRegions = FingerprintRegions(bitmap, result.Regions);
                                    }
                                    catch (SubtitleLayoutException) { _overlay.RestorePrevious(); }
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
                            outputLimitFrame = false;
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
                            pending = TranslateFrameAsync(pendingFrame, bounds.Value, _version,
                                source, target, style, padding, pendingCancellation.Token, hideOriginals,
                                stableTranslation, progressiveManga || stableTranslation is null,
                                capture.ElapsedMs, hash, lastScanStarted, frame => {
                                    if (scanScrollRevision == scrollRevision) recognizedFrame = frame;
                                },
                                frame => recognizedFrame is { } current && current.Version == _version
                                    && scanScrollRevision == scrollRevision
                                    && ReferenceEquals(current.Frame, frame) && !captionsSuppressedForMotion,
                                warmup, captionProfile, TraceFlicker, priorScan, chromeEvidence, frame => acceptedLayer = frame);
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
                await Task.Delay(100, token);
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
                    catch (LocalTranslator.OutputLimitException) { }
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

    private void TryWriteLiveEvidence(Rectangle capture, int generation, string phase, CancellationToken token,
        TranslatedFrame? accepted = null, bool rendered = true)
    {
        if (_diagnosticsDirectory is null) return;
        try
        {
            string request = Path.Combine(_diagnosticsDirectory, "request");
            bool fullEvidence = accepted?.Frame is not null && _fullEvidenceWrite.IsCompleted && File.Exists(request);
            bool progressEvidence = rendered && File.Exists(Path.Combine(_diagnosticsDirectory, "progress-request"));
            if ((!fullEvidence && !progressEvidence) || token.IsCancellationRequested || generation != _version
                || _navigation?.IsActive == true || !_overlay.IsVisible) return;
            var utc = DateTime.UtcNow;
            long tickMs = Environment.TickCount64;
            _overlay.Dispatcher.VerifyAccess();
            var canvas = (Canvas)_overlay.Content;
            var desktop = System.Windows.Forms.SystemInformation.VirtualScreen;
            var layerBounds = fullEvidence ? desktop : Rectangle.Intersect(desktop, capture);
            const long maximumPixels = 16_000_000;
            if (canvas.Children.Count == 0 || (long)desktop.Width * desktop.Height > maximumPixels
                || capture.Width <= 0 || capture.Height <= 0 || layerBounds.Width <= 0 || layerBounds.Height <= 0
                || (long)capture.Width * capture.Height > maximumPixels
                || fullEvidence && (accepted!.Frame!.PixelWidth != capture.Width || accepted.Frame.PixelHeight != capture.Height)) return;
            _overlay.UpdateLayout();
            if (token.IsCancellationRequested || generation != _version || _navigation?.IsActive == true
                || !_overlay.IsVisible) return;
            var transform = System.Windows.PresentationSource.FromVisual(_overlay)?.CompositionTarget?.TransformFromDevice
                ?? throw new InvalidOperationException("The live caption display transform is unavailable.");
            double scaleX = transform.M11, scaleY = transform.M22;
            if (!double.IsFinite(scaleX) || !double.IsFinite(scaleY) || scaleX <= 0 || scaleY <= 0) return;
            var layer = new RenderTargetBitmap(desktop.Width, desktop.Height, 96 / scaleX, 96 / scaleY,
                Media.PixelFormats.Pbgra32);
            _overlay.RenderSettledLayer(layer);
            layer.Freeze();
            if (token.IsCancellationRequested || generation != _version || _navigation?.IsActive == true) return;
            string id = utc.ToString("yyyyMMdd-HHmmssfff", System.Globalization.CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N")[..8];
            string prefix = Path.Combine(_diagnosticsDirectory, id);
            string? progressLine = null;
            if (progressEvidence)
            {
                progressLine = JsonSerializer.Serialize(new {
                    id, phase, utc, tickMs, generation, revealMs = _overlay.LastRevealDurationMs,
                    staggerMs = _overlay.LastRevealDurationMs == 0 ? 0 : SubtitleOverlay.RevealStaggerMs,
                    newCaptions = RevealEvidence(),
                    captureBounds = new[] { capture.X, capture.Y, capture.Width, capture.Height },
                    virtualScreen = new[] { desktop.X, desktop.Y, desktop.Width, desktop.Height },
                    layerBounds = new[] { layerBounds.X, layerBounds.Y, layerBounds.Width, layerBounds.Height }
                });
            }
            if (!fullEvidence)
            {
                // A copy owns only the crop's pixels; a CroppedBitmap would keep the whole desktop render alive while queued.
                var cropped = new WriteableBitmap(new CroppedBitmap(layer, new System.Windows.Int32Rect(layerBounds.X - desktop.X,
                    layerBounds.Y - desktop.Y, layerBounds.Width, layerBounds.Height)));
                cropped.Freeze();
                QueueProgressEvidence(cropped, prefix + ".layer.png", progressLine!);
                return;
            }
            var frame = accepted!.Frame!;
            var compositeDrawing = new Media.DrawingVisual();
            using (var drawing = compositeDrawing.RenderOpen())
            {
                drawing.DrawImage(frame, new System.Windows.Rect(0, 0, capture.Width, capture.Height));
                drawing.DrawImage(layer, new System.Windows.Rect(desktop.X - capture.X, desktop.Y - capture.Y,
                    desktop.Width, desktop.Height));
            }
            var composite = new RenderTargetBitmap(capture.Width, capture.Height, 96, 96, Media.PixelFormats.Pbgra32);
            composite.Render(compositeDrawing);
            composite.Freeze();
            if (token.IsCancellationRequested || generation != _version || _navigation?.IsActive == true) return;
            var assembly = typeof(LiveTranslationSession).Assembly;
            var borders = canvas.Children.OfType<Border>().ToArray();
            var contexts = TextRegion.Contexts(accepted.Regions);
            var ready = TextRegion.TranslationReady(accepted.Regions);
            var report = new {
                schemaVersion = 1, id, capturedUtc = DateTime.UtcNow, phase, acceptedGeneration = generation,
                sourceGeneration = accepted.Version,
                preparedStyling = accepted.CaptionStyles?.Export(accepted.Regions),
                // Unset ImmutableArray members (BlockTexts, ProtectedTargetUnits) throw when serialized directly.
                canonicalPassages = accepted.CanonicalPassages?.Select(passage => new {
                    passage.Translation, passage.RegionIndices, passage.SourceOrders, passage.AssociationId,
                    protectedTargetUnits = passage.ProtectedTargetUnits.IsDefault ? null : passage.ProtectedTargetUnits.ToArray(),
                    passage.LayoutEvidenceIdentity,
                    blockTexts = passage.BlockTexts.IsDefault ? null : passage.BlockTexts.ToArray() }).ToArray(),
                assemblyInformationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                assemblyModuleVersionId = assembly.ManifestModule.ModuleVersionId,
                source = id + ".source.png", layer = id + ".layer.png", rendered = id + ".rendered.png",
                sourceSha256 = (string?)null,
                captureBounds = new[] { capture.X, capture.Y, capture.Width, capture.Height },
                virtualScreen = new[] { desktop.X, desktop.Y, desktop.Width, desktop.Height },
                dpi = new[] { 96 / scaleX, 96 / scaleY },
                transformFromDevice = new[] { transform.M11, transform.M12, transform.M21, transform.M22, transform.OffsetX, transform.OffsetY },
                overlayVisible = _overlay.IsVisible, overlayOpacity = _overlay.Opacity,
                canvasClip = canvas.Clip?.GetFlattenedPathGeometry().ToString(System.Globalization.CultureInfo.InvariantCulture),
                regions = accepted.Regions.Select((region, index) => new {
                    id = index.ToString(), bounds = new[] { region.Bounds.X, region.Bounds.Y, region.Bounds.Width, region.Bounds.Height },
                    recognizedText = region.Text, translation = accepted.Translations[index],
                    titleSubstitution = region.TitleSubstitution, titleUnreadable = region.TitleUnreadable, recognitionScore = region.RecognitionScore,
                    latinDisposition = region.LatinDisposition,
                    scriptEvidence = region.ScriptEvidence,
                    cleaning = region.Cover.Parts.Select(part => part.Cleaning).ToArray(),
                    passageId = region.PassageId, passageOrder = region.PassageOrder, passageCount = region.PassageCount,
                    textCompleteness = region.TextCompleteness.ToString(), containerCompleteness = region.ContainerCompleteness.ToString(),
                    membershipEvidence = region.MembershipEvidence.ToString(), membershipConfidence = region.MembershipConfidence.ToString(),
                    sourceAssociationId = region.SourceAssociationId, contentRevision = region.ContentRevision,
                    sourceEvidenceBounds = region.SourceEvidenceBounds is { } evidence
                        ? new[] { evidence.X, evidence.Y, evidence.Width, evidence.Height } : null,
                    coverOutcome = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].Cover : "unreviewed",
                    coverKind = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].CoverKind : "unreviewed",
                    coverReason = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].CoverReason : null,
                    coverComplete = index >= _overlay.Outcomes.Count || _overlay.Outcomes[index].CoverComplete,
                    captionBranch = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].CaptionBranch : "none",
                    styleEvidence = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].StyleEvidence : null,
                    maskKind = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].MaskKind : region.MaskKind,
                    ownershipKind = region.Ownership?.Kind, ownershipReason = region.OwnershipReason,
                    measuredStyle = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].MeasuredStyle : null,
                    faceMatch = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].FaceMatch : null,
                    displayFit = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].DisplayFit : null,
                    placementOutcome = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].Placement : "unreviewed",
                    passageContext = contexts[index], semanticAccuracy = "unreviewed",
                    groupingOutcome = region.TitleUnreadable ? "title-unreadable" : region.KeepOriginal ? "latin-kept" : !ready[index] ? "unresolved-passage" : region.PassageId is null ? "independent"
                        : contexts[index].Length == 0 ? "incomplete-passage" : "ordered-passage"
                }).ToArray(),
                captions = borders.Select(border => {
                    var text = border.Child as TextBlock;
                    var drawn = text is null ? (System.Windows.Rect?)null : SubtitleOverlay.DrawnCaptionBounds(border);
                    int index = border.Tag is int value ? value : -1;
                    return new {
                        kind = border.Uid == "association-badge" ? "association-badge" : text is null ? "cover" : "caption",
                        regionId = index >= 0 && index < accepted.Regions.Count ? index.ToString() : null, uid = border.Uid,
                        bounds = new[] { (int)Math.Round(Canvas.GetLeft(border) / scaleX) + desktop.X - capture.X,
                            (int)Math.Round(Canvas.GetTop(border) / scaleY) + desktop.Y - capture.Y,
                            (int)Math.Round(border.Width / scaleX), (int)Math.Round(border.Height / scaleY) },
                        drawnBounds = drawn is { } actual ? new[] {
                            (int)Math.Round(actual.X / scaleX) + desktop.X - capture.X,
                            (int)Math.Round(actual.Y / scaleY) + desktop.Y - capture.Y,
                            (int)Math.Round(actual.Width / scaleX), (int)Math.Round(actual.Height / scaleY) } : null,
                        text = text?.Text, typeface = text?.FontFamily.Source, fontSize = text?.FontSize,
                        fontWeight = text?.FontWeight.ToString(),
                        fallbackReason = text is not null && border.Uid != "association-badge"
                            && borders.Any(other => other.Uid == "association-badge" && Equals(other.Tag, border.Tag))
                            ? "readable-margin" : null
                    };
                }).ToArray()
            };
            // Snapshot UI-owned metadata before encoding frozen pixels on the ordered evidence queue.
            var snapshot = JsonSerializer.SerializeToNode(report)!;
            _fullEvidenceWrite = _progressWrites = _progressWrites.ContinueWith(_ =>
            {
                try
                {
                    SaveEvidenceImage(frame, prefix + ".source.png");
                    SaveEvidenceImage(layer, prefix + ".layer.png");
                    SaveEvidenceImage(composite, prefix + ".rendered.png");
                    using var sourceFile = File.OpenRead(prefix + ".source.png");
                    snapshot["sourceSha256"] = Convert.ToHexString(SHA256.HashData(sourceFile));
                    File.WriteAllText(prefix + ".json", snapshot.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                    File.Delete(request);
                    if (progressLine is not null)
                        File.AppendAllText(Path.Combine(_diagnosticsDirectory, "progress-layers.jsonl"), progressLine + Environment.NewLine);
                }
                catch (Exception error) { Debug.WriteLine("Live caption evidence was not saved: " + error.Message); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        catch (Exception error)
        {
            // Optional diagnostics must never end translation or consume a failed request.
            Debug.WriteLine("Live caption evidence was not saved: " + error.Message);
        }
    }

    private object[] RevealEvidence() => _overlay.NewCaptions.Select(caption => (object)new {
        index = caption.Index,
        bounds = new[] { caption.Bounds.X, caption.Bounds.Y, caption.Bounds.Width, caption.Bounds.Height },
        center = new[] { caption.Bounds.X + caption.Bounds.Width / 2.0, caption.Bounds.Y + caption.Bounds.Height / 2.0 }
    }).ToArray();

    private void QueueProgressEvidence(BitmapSource? image, string path, string line)
    {
        string log = Path.Combine(_diagnosticsDirectory!, "progress-layers.jsonl");
        // Keep render order even when an earlier PNG takes longer to encode.
        _progressWrites = _progressWrites.ContinueWith(_ =>
        {
            try
            {
                if (image is not null) SaveEvidenceImage(image, path);
                File.AppendAllText(log, line + Environment.NewLine);
            }
            catch (Exception error) { Debug.WriteLine("Progressive caption evidence was not saved: " + error.Message); }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static void SaveEvidenceImage(BitmapSource image, string path)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(file);
    }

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
            CanonicalPassages = RemapCanonical(source.CanonicalPassages, regions),
            UnreadableCount = regions.Count(region => string.IsNullOrWhiteSpace(region.Text)),
            RegionFingerprints = analysis.Fingerprints, OcrProofs = analysis.OcrProofs,
            FrameHash = analysis.FrameHash };
        _overlay.RetainSizeCalibration(source.Frame, analysis.Frame,
            analysis.Indices.Select(index => source.Regions[index]).ToArray(), regions);
        return true;
    }

    private IReadOnlyList<CanonicalPassageResult> RemapCanonical(IReadOnlyList<CanonicalPassageResult>? prior, IReadOnlyList<TextRegion> regions)
    {
        if (prior is null) return Array.Empty<CanonicalPassageResult>();
        var result = new List<CanonicalPassageResult>();
        foreach (var binding in CanonicalPassages.Bind(regions, prior))
        {
            var old = prior.FirstOrDefault(passage => passage.AssociationId == binding.AssociationId
                && passage.Translation.Source == binding.Source
                && _translator.SeriesMatches(binding.Source, passage.Translation.Series));
            if (old is not null) result.Add(old with { RegionIndices = binding.RegionIndices, SourceOrders = binding.SourceOrders });
        }
        return result.ToArray();
    }

    internal async Task<TranslatedFrame?> TranslateFrameAsync(Bitmap bitmap, Rectangle bounds, int version,
        string source, string target, SubtitleStyle style, int padding, CancellationToken token,
        bool hideOriginals, TranslatedFrame? reusableTranslation, bool renderProvisionalMasks,
        long captureMs, byte[] frameHash, long scanStarted,
        Action<TranslatedFrame> recognized, Func<BitmapSource?, bool> provisionalCurrent, Task translatorReady,
        CaptionStyleProfile captionProfile, Action<string, object?> traceFlicker, Bitmap? priorScan,
        ScrollAlignment.ChromeEvidence chromeEvidence, Action<TranslatedFrame?>? accepted = null)
    {
        using var previousScan = priorScan;
        long frameStarted = Stopwatch.GetTimestamp();
        void Stage(string stage, object? detail) => traceFlicker("pipeline-" + stage,
            new { version, utc = DateTime.UtcNow, elapsedMs = Stopwatch.GetElapsedTime(frameStarted).TotalMilliseconds, detail });
        async Task<T> Timed<T>(string stage, Func<Task<T>> work)
        {
            long start = Stopwatch.GetTimestamp();
            Stage(stage + "-start", null);
            try { return await work(); }
            finally { Stage(stage + "-end", new { milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds }); }
        }
        _ocr.StageTrace = Stage;
        _translator.StageTrace = Stage;
        _status("Recognizing text on this computer\u2026");
        var ocrTimer = Stopwatch.StartNew();
        // Read after this capture: a later scroll changes the frame and rescans with a fresh scope.
        var scope = Scope?.ScopeAsync(bounds, token) ?? Task.FromResult<Rectangle[]?>(null);
        bool progressiveManga = hideOriginals && style == SubtitleStyle.Overwrite;
        var knownRegions = progressiveManga && reusableTranslation is not null
            ? ScrollAlignment.ValidateOcrProofs(bitmap, reusableTranslation.Regions, reusableTranslation.OcrProofs)
            : Array.Empty<TextRegion>();
        var verifiedStyleIndices = reusableTranslation?.Regions.Select((region, index) => (region, index))
            .Where(item => knownRegions.Any(known => known.Bounds == item.region.Bounds && known.ContentRevision == item.region.ContentRevision))
            .Select(item => item.index).ToArray() ?? Array.Empty<int>();
        var verifiedStyleRegions = verifiedStyleIndices.Select(index => reusableTranslation!.Regions[index]).ToArray();
        var verifiedStyles = reusableTranslation?.CaptionStyles is { } retainedStyles
            ? new PreparedCaptionStyles(verifiedStyleIndices.Select(index => retainedStyles.Evidence[index]).ToArray(),
                verifiedStyleIndices.Select(index => retainedStyles.Profiles[index]).ToArray(),
                verifiedStyleIndices.Select(index => retainedStyles.Notes[index]).ToArray(),
                verifiedStyleIndices.Select(index => retainedStyles.Hierarchies[index]).ToArray(),
                verifiedStyleIndices.Select(index => retainedStyles.Targets[index]).ToArray()) {
                    AbstainedDisplayFits = retainedStyles.AbstainedDisplayFits is { } abstentions
                        ? verifiedStyleIndices.Select(index => abstentions[index]).ToArray() : null,
                    PendingInpaint = retainedStyles.PendingInpaint,
                    LayoutProfiles = retainedStyles.LayoutProfiles is { } layout
                        ? verifiedStyleIndices.Select(index => layout[index]).ToArray() : null } : null;
        bool progressiveOcr = progressiveManga && renderProvisionalMasks && reusableTranslation is null
            && source.Equals("ja-comic", StringComparison.OrdinalIgnoreCase);
        BitmapSource? frame = null;
        IReadOnlyList<SourceStyleEvidence?> styles = Array.Empty<SourceStyleEvidence?>();
        PreparedCaptionStyles? preparedCaptions = null;
        using var captionPreparationGate = new SemaphoreSlim(1, 1);
        TextRegion[]? progressiveRegions = null;
        string[]? progressiveTranslations = null;
        var canonicalPassages = new List<CanonicalPassageResult>();
        bool progressFramePublished = false;
        bool translatorReadyObserved = false;
        long lastProvisionalRender = 0;
        int lastRenderedCount = 0;

        IReadOnlyList<TextRegion> GroupTitles(IReadOnlyList<TextRegion> current)
        {
            if (preparedCaptions is null) return current;
            var grouped = TitleLettering.Group(current, preparedCaptions.Evidence);
            if (ReferenceEquals(grouped, current)) return current;
            canonicalPassages.RemoveAll(passage => passage.RegionIndices.Any(index =>
                passage.AssociationId != grouped[index].PassageId));
            for (int i = 0; progressiveTranslations is not null && i < grouped.Count; i++)
                if (current[i].PassageId != grouped[i].PassageId) progressiveTranslations[i] = "";
            return grouped;
        }

        void RenderProgress(IReadOnlyList<TextRegion> currentRegions, string[] currentTranslations, bool force, CancellationToken workToken)
        {
            if (!renderProvisionalMasks || frame is null || version != _version || workToken.IsCancellationRequested
                || !provisionalCurrent(frame) || !_overlay.DisplayFitsCurrent(preparedCaptions)) return;
            // A rescan repaints provisionally only for passages the displayed result does not already hold.
            if (reusableTranslation?.CanonicalPassages is { } displayed && canonicalPassages.All(displayed.Contains)) return;
            // Keep the restored layer until all held passages are ready; changed recognition waits for the final render.
            if (reusableTranslation?.CanonicalPassages is { } held)
            {
                var remapped = RemapCanonical(held, currentRegions);
                if (remapped.Count != held.Count || held.Any(old => !remapped.Any(current =>
                        current.Translation == old.Translation && current.AssociationId == old.AssociationId))
                    || remapped.Any(passage => !canonicalPassages.Contains(passage))) return;
            }
            int ready = canonicalPassages.SelectMany(passage => passage.RegionIndices).Distinct().Count();
            if (!force && ready == lastRenderedCount) return;
            try
            {
                long renderStarted = Stopwatch.GetTimestamp();
                _overlay.RenderPrepared(bounds, currentRegions, currentTranslations, style, styles, padding, frame,
                    source.Split('-', 2)[0] == "ja" && target == "th", allowMissingTranslations: true,
                    captionStyle: captionProfile, cancellationToken: workToken, canonicalPassages: canonicalPassages.ToArray(),
                    reveal: true, preparedCaptions: preparedCaptions);
                _overlay.ConfirmRender();
                Stage("render", new { milliseconds = Stopwatch.GetElapsedTime(renderStarted).TotalMilliseconds, ready, regions = currentRegions.Count });
                accepted?.Invoke(RetainPlacedCaptions(new(version, bounds, currentRegions.ToArray(), currentTranslations.ToArray(),
                    captureMs, ocrTimer.ElapsedMilliseconds, 0, frame,
                    currentRegions.Count(region => string.IsNullOrWhiteSpace(region.Text)),
                    FingerprintRegions(bitmap, currentRegions), ScrollAlignment.FingerprintOcrInputs(bitmap, currentRegions),
                    frameHash, scanStarted, canonicalPassages.ToArray(), styles, preparedCaptions), _overlay.Outcomes));
                traceFlicker("render-progressive", new { newCaptions = RevealEvidence() });
                TryWriteLiveEvidence(bounds, version, "progressive", workToken);
            }
            catch (SubtitleLayoutException error)
            {
                if (version == _version && !workToken.IsCancellationRequested && provisionalCurrent(frame))
                {
                    _overlay.RestorePrevious();
                    traceFlicker("rollback-progressive-layout-failed", new { limit = error.Limit });
                }
            }
            lastProvisionalRender = Stopwatch.GetTimestamp();
            lastRenderedCount = ready;
        }

        async Task TranslateAvailableAsync(IReadOnlyList<TextRegion> currentRegions,
            string[] currentTranslations, bool finalPass, CancellationToken workToken)
        {
            if (version != _version || workToken.IsCancellationRequested) return;
            var candidates = !finalPass && preparedCaptions is not null
                ? TitleLettering.TranslationCandidates(currentRegions, preparedCaptions.Evidence) : currentRegions;
            if (!TextRegion.TranslationReady(candidates).Any(ready => ready))
            {
                if (finalPass) await _overlay.Dispatcher.InvokeAsync(() => RenderProgress(currentRegions, currentTranslations, true, workToken));
                return;
            }
            if (!translatorReadyObserved)
            {
                await translatorReady.WaitAsync(workToken);
                if (version != _version || workToken.IsCancellationRequested) return;
                translatorReadyObserved = true;
            }
            var retained = canonicalPassages.Concat(reusableTranslation?.CanonicalPassages ?? Array.Empty<CanonicalPassageResult>()).ToArray();
            var arrivals = Channel.CreateUnbounded<CanonicalPassageResult>(new UnboundedChannelOptions {
                SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
            await PumpProgressAsync<CanonicalPassageResult, bool>(arrivals, async (publish, deliveryToken) =>
            {
                await _translator.TranslatePassagesAsync(candidates, source, target, deliveryToken, publish, retained);
                return true;
            }, async (reader, deliveryToken) =>
            {
                while (await reader.WaitToReadAsync(deliveryToken))
                {
                // Batch within the render cadence instead of dropping its last arrival until another reply comes.
                if (lastProvisionalRender != 0)
                {
                    var delay = TimeSpan.FromMilliseconds(100) - Stopwatch.GetElapsedTime(lastProvisionalRender);
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, deliveryToken);
                }
                await captionPreparationGate.WaitAsync(deliveryToken);
                try
                {
                var batch = new List<CanonicalPassageResult>();
                while (reader.TryRead(out var whole))
                {
                    var passage = ThaiPassageDistribution.Lobes(whole, deliveryToken);
                    if (canonicalPassages.Contains(passage) || batch.Contains(passage)) continue;
                    batch.Add(passage);
                }
                if (batch.Count == 0) continue;
                await _overlay.Dispatcher.InvokeAsync(() =>
                {
                    if (version != _version || deliveryToken.IsCancellationRequested) return;
                    foreach (var passage in batch)
                    {
                    canonicalPassages.RemoveAll(old => old.RegionIndices.Intersect(passage.RegionIndices).Any());
                    canonicalPassages.Add(passage);
                    foreach (int index in passage.RegionIndices)
                        currentTranslations[index] = passage.Translation.Source.Blocks.Length == 1 ? passage.Translation.Text : "";
                    }
                });
                if (version != _version || deliveryToken.IsCancellationRequested) continue;
                Stage("passage-batch", new { passages = batch.Count });
                var targets = SubtitleOverlay.CaptionTargets(currentRegions, currentTranslations, canonicalPassages);
                preparedCaptions = await Timed("preparation", () => _overlay.PrepareCaptionStylesAsync(frame, currentRegions, targets,
                    styles, captionProfile, deliveryToken, verifiedStyleRegions, verifiedStyles));
                preparedCaptions = await RefreshDisplayFitsAsync(preparedCaptions, _overlay.DisplayFitsCurrent,
                    held => Timed("preparation", () => _overlay.PrepareCaptionStylesAsync(frame, currentRegions, targets,
                        styles, captionProfile, deliveryToken, currentRegions, held)),
                    () => version == _version && !deliveryToken.IsCancellationRequested, deliveryToken);
                if (preparedCaptions is null) continue;
                await _overlay.Dispatcher.InvokeAsync(() =>
                {
                    if (version != _version || deliveryToken.IsCancellationRequested || !_overlay.DisplayFitsCurrent(preparedCaptions)) return;
                    int completed = canonicalPassages.SelectMany(value => value.RegionIndices).Distinct().Count();
                    _status($"Translated {completed} of {currentRegions.Count(region => !region.KeepOriginal)} source-associated blocks on this computer…");
                    recognized(new(version, bounds, currentRegions.ToArray(), currentTranslations.ToArray(), captureMs,
                        ocrTimer.ElapsedMilliseconds, 0, frame,
                        currentRegions.Count(region => string.IsNullOrWhiteSpace(region.Text)),
                        FingerprintRegions(bitmap, currentRegions), ScrollAlignment.FingerprintOcrInputs(bitmap, currentRegions),
                        frameHash, scanStarted, canonicalPassages.ToArray(), styles, preparedCaptions));
                    RenderProgress(currentRegions, currentTranslations, false, deliveryToken);
                });
                }
                finally { captionPreparationGate.Release(); }
                }
            }, workToken);
            if (finalPass && version == _version && !workToken.IsCancellationRequested)
                await _overlay.Dispatcher.InvokeAsync(() => RenderProgress(currentRegions, currentTranslations, true, workToken));
        }

        async Task RecognizedProgressAsync(IReadOnlyList<TextRegion> currentRegions, CancellationToken workToken)
        {
            currentRegions = ReadingScope.Keep(currentRegions, await scope, bounds);
            if (version != _version || workToken.IsCancellationRequested) return;
            frame ??= await Task.Run(() => Snapshot(bitmap), workToken);
            string[]? translations = null;
            TextRegion[]? stableRegions = null;
            await captionPreparationGate.WaitAsync(workToken);
            try
            {
                styles = await Timed("style-evidence", () => _overlay.PrepareStyleEvidenceAsync(frame, currentRegions, captionProfile.AutoStyling, workToken));
                preparedCaptions = await Timed("preparation", () => _overlay.PrepareCaptionStylesAsync(frame, currentRegions,
                    SubtitleOverlay.CaptionTargets(currentRegions, progressiveTranslations ?? new string[currentRegions.Count], canonicalPassages),
                    styles, captionProfile, workToken));
                currentRegions = GroupTitles(currentRegions);
                await _overlay.Dispatcher.InvokeAsync(() =>
                {
                    if (version != _version || workToken.IsCancellationRequested) return;
                    if (progressiveRegions is null)
                    {
                        progressiveRegions = currentRegions.ToArray();
                        progressiveTranslations = new string[currentRegions.Count];
                    }
                    else
                    {
                        if (progressiveRegions.Length != currentRegions.Count)
                            throw new InvalidOperationException("Progressive OCR changed the detected region count.");
                        for (int index = 0; index < currentRegions.Count; index++)
                        {
                            if (progressiveRegions[index].Bounds != currentRegions[index].Bounds)
                                throw new InvalidOperationException("Progressive OCR changed detected region geometry.");
                            progressiveRegions[index] = currentRegions[index];
                        }
                    }
                    stableRegions = progressiveRegions;
                    translations = progressiveTranslations;
                    if (!progressFramePublished)
                    {
                        var fingerprints = FingerprintRegions(bitmap, stableRegions);
                        var proofs = ScrollAlignment.FingerprintOcrInputs(bitmap, stableRegions);
                        progressFramePublished = true;
                        recognized(new(version, bounds, stableRegions, translations!, captureMs,
                            ocrTimer.ElapsedMilliseconds, 0, frame,
                            stableRegions.Count(region => string.IsNullOrWhiteSpace(region.Text)),
                            fingerprints, proofs, frameHash, scanStarted, Styles: styles, CaptionStyles: preparedCaptions));
                    }
                    int pending = stableRegions.Count(region => !region.KeepOriginal && !string.IsNullOrWhiteSpace(region.Text))
                        - translations!.Count(value => !string.IsNullOrWhiteSpace(value));
                    _status($"Translating {Math.Max(0, pending)} recognized text blocks while reading the page…");
                });
            }
            finally { captionPreparationGate.Release(); }
            if (stableRegions is not null && translations is not null)
                await TranslateAvailableAsync(stableRegions, translations, false, workToken);
        }

        var desktopScope = await scope;
        var localScope = desktopScope?.Select(area => Rectangle.Intersect(bounds, area))
            .Where(area => area.Width > 0 && area.Height > 0)
            .Select(area => new Rectangle(area.X - bounds.X, area.Y - bounds.Y, area.Width, area.Height)).ToArray();
        var chromeBands = localScope is null
            ? await Task.Run(() => chromeEvidence.Resolve(bitmap, previousScan), token) : null;
        var snapshots = Channel.CreateBounded<TextRegion[]>(new BoundedChannelOptions(1) {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true,
            AllowSynchronousContinuations = false });
        var ocrResult = await PumpProgressAsync<TextRegion[], (IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)>(snapshots,
            (publish, readToken) => Timed("ocr", () => _ocr.RecognizeTextFrameAsync(bitmap, source, readToken, knownRegions,
                progressiveOcr ? current => publish(current.ToArray()) : null, localScope, chromeBands)),
            async (reader, readToken) => {
                while (await reader.WaitToReadAsync(readToken))
                    if (reader.TryRead(out var current)) await RecognizedProgressAsync(current, readToken);
            }, token);
        ocrResult = (ReadingScope.Keep(ocrResult.Regions, await scope, bounds), ocrResult.HasOcrInputProof);
        // Reads of one column merged after progress (duplicates) shorten the final list: its indices no longer match the
        // progressive ones, so the final regions are translated afresh (the translator's cache makes repeats cheap).
        if (progressiveRegions is not null && progressiveRegions.Length != ocrResult.Regions.Count)
        {
            await _overlay.Dispatcher.InvokeAsync(() => canonicalPassages.Clear());
            progressiveRegions = null;
            progressiveTranslations = null;
        }
        IReadOnlyList<TextRegion> regions = progressiveRegions ?? ocrResult.Regions;
        if (progressiveRegions is not null)
            for (int index = 0; index < progressiveRegions.Length; index++)
                progressiveRegions[index] = ocrResult.Regions[index];
        var ocrProofs = ScrollAlignment.FingerprintOcrInputs(bitmap, regions);
        if (!ocrResult.HasOcrInputProof)
            ocrProofs = ocrProofs.Select(proof => proof with { Hash = Array.Empty<byte>() }).ToArray();
        ocrTimer.Stop();
        if (version != _version || token.IsCancellationRequested) return null;
        int unreadable = regions.Count(region => string.IsNullOrWhiteSpace(region.Text));
        if (regions.Count == 0 || (hideOriginals && unreadable == regions.Count))
        {
            if (hideOriginals)
            {
                await _overlay.Dispatcher.InvokeAsync(() => {
                    _overlay.Clear(); accepted?.Invoke(null);
                    traceFlicker("clear-ocr-no-readable-text", null);
                });
                _status(regions.Count == 0
                    ? "No text detected on the changed view; watching for text."
                    : "Detected text could not be read on the changed view; try zooming in.");
                return null;
            }
            _status("Watching for text\u2026");
            return new(version, bounds, regions, Array.Empty<string>(), captureMs, ocrTimer.ElapsedMilliseconds,
                0, null, 0, FingerprintRegions(bitmap, regions), ocrProofs, frameHash, scanStarted);
        }
        frame ??= await Task.Run(() => Snapshot(bitmap));
        await captionPreparationGate.WaitAsync(token);
        try
        {
            styles = await Timed("style-evidence", () => _overlay.PrepareStyleEvidenceAsync(frame, regions, captionProfile.AutoStyling, token));
            preparedCaptions = await Timed("preparation", () => _overlay.PrepareCaptionStylesAsync(frame, regions,
                SubtitleOverlay.CaptionTargets(regions, progressiveTranslations ?? new string[regions.Count], canonicalPassages),
                styles, captionProfile, token));
        }
        finally { captionPreparationGate.Release(); }
        var groupedTitles = GroupTitles(regions);
        if (!ReferenceEquals(groupedTitles, regions))
        {
            regions = groupedTitles;
            if (ocrResult.HasOcrInputProof) ocrProofs = ScrollAlignment.FingerprintOcrInputs(bitmap, regions);
        }
        if (captionProfile.AutoStyling && TextRegion.IsJapanese(source) && preparedCaptions is not null)
        {
            var recovered = await Timed("lettering-recovery", () => _ocr.RecoverLetteringAsync(bitmap, regions, preparedCaptions.Evidence, token));
            if (!ReferenceEquals(recovered, regions))
            {
                var changed = Enumerable.Range(0, regions.Count).Where(i => regions[i].ContentRevision != recovered[i].ContentRevision
                    || regions[i].Bounds != recovered[i].Bounds).ToHashSet();
                canonicalPassages.RemoveAll(passage => passage.RegionIndices.Any(changed.Contains));
                foreach (int i in changed) if (progressiveTranslations is not null) progressiveTranslations[i] = "";
                regions = recovered;
                int[] refreshedIndices = changed.Order().ToArray();
                var refreshedEvidence = await Timed("style-evidence", () => _overlay.PrepareRecoveredStyleEvidenceAsync(frame,
                    refreshedIndices.Select(i => regions[i]).ToArray(), token));
                var refreshedStyles = styles.ToArray();
                for (int n = 0; n < refreshedIndices.Length; n++) refreshedStyles[refreshedIndices[n]] = refreshedEvidence[n];
                styles = refreshedStyles;
                preparedCaptions = await Timed("preparation", () => _overlay.PrepareCaptionStylesAsync(frame, regions,
                    SubtitleOverlay.CaptionTargets(regions, progressiveTranslations ?? new string[regions.Count], canonicalPassages),
                    styles, captionProfile, token));
                regions = GroupTitles(regions);
                if (ocrResult.HasOcrInputProof) ocrProofs = ScrollAlignment.FingerprintOcrInputs(bitmap, regions);
            }
        }
        if (reusableTranslation?.Frame is { } previousFrame && knownRegions.Length > 0)
            await _overlay.Dispatcher.InvokeAsync(() => {
                if (version == _version && !token.IsCancellationRequested)
                    _overlay.RetainSizeCalibration(previousFrame, frame, knownRegions, knownRegions);
            });
        if (!progressiveManga && renderProvisionalMasks)
        {
            await _overlay.Dispatcher.InvokeAsync(() =>
            {
                if (version != _version || token.IsCancellationRequested || _navigation?.IsActive == true
                    || !_overlay.DisplayFitsCurrent(preparedCaptions)) return;
                try
                {
                    bool overwrite = style == SubtitleStyle.Overwrite;
                    _overlay.RenderPrepared(bounds, regions, regions.Select(_ => overwrite ? "" : "…").ToArray(),
                        style, styles, padding, frame, allowMissingTranslations: overwrite, captionStyle: captionProfile, cancellationToken: token,
                        preparedCaptions: preparedCaptions);
                    traceFlicker("render-provisional", null);
                }
                catch (SubtitleLayoutException) { /* Continue translating; the final caption may fit differently. */ }
            });
        }
        if (!progressFramePublished)
        {
            await _overlay.Dispatcher.InvokeAsync(() =>
            {
                if (version == _version && !token.IsCancellationRequested && !progressFramePublished)
                {
                    progressFramePublished = true;
                    recognized(new(version, bounds, regions, regions.Select(_ => "").ToArray(), captureMs,
                        ocrTimer.ElapsedMilliseconds, 0, frame, unreadable, FingerprintRegions(bitmap, regions),
                        ocrProofs, frameHash, scanStarted, Styles: styles, CaptionStyles: preparedCaptions));
                }
            });
        }
        var translationTimer = Stopwatch.StartNew();
        var translations = progressiveTranslations ?? new string[regions.Count];
        _status($"Translating complete source passages on this computer…");
        await TranslateAvailableAsync(regions, translations, true, token);
        if (version != _version || token.IsCancellationRequested) return null;
        translationTimer.Stop();
        if (_ocr.Reading.Inpainting)
        {
            // Complete captions already use the Fast cover while optional reconstruction runs.
            var unused = await _overlay.Dispatcher.InvokeAsync(() => _overlay.UnusedInpainting(frame, regions, preparedCaptions, token));
            Stage("inpainting-gate", new { regions = regions.Count, unused = unused.Count });
            regions = await Timed("inpainting", () => _ocr.InpaintFrameAsync(bitmap, regions, token, unused));
            if (version != _version || token.IsCancellationRequested) return null;
            await captionPreparationGate.WaitAsync(token);
            try
            {
                preparedCaptions = await Timed("preparation", () => _overlay.PrepareCaptionStylesAsync(frame, regions,
                    SubtitleOverlay.CaptionTargets(regions, translations, canonicalPassages),
                    styles, captionProfile, token, verifiedStyleRegions, verifiedStyles));
            }
            finally { captionPreparationGate.Release(); }
            if (version != _version || token.IsCancellationRequested) return null;
        }
        if (preparedCaptions is not null)
            preparedCaptions = await MapPreparedEmphasisAsync(preparedCaptions, regions, canonicalPassages,
                _translator, source, target, token);
        Stage("frame-ready", new { regions = regions.Count, translated = canonicalPassages.SelectMany(passage => passage.RegionIndices).Distinct().Count() });
        return new(version, bounds, regions, translations, captureMs, ocrTimer.ElapsedMilliseconds,
            translationTimer.ElapsedMilliseconds,
            frame, unreadable, FingerprintRegions(bitmap, regions), ocrProofs,
            frameHash, scanStarted, canonicalPassages.ToArray(), styles, preparedCaptions);
    }

    private static BitmapSource Snapshot(Bitmap bitmap)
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

    private static TranslatedFrame RetainPlacedCaptions(TranslatedFrame frame, IReadOnlyList<CaptionOutcome> outcomes)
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
        internal int TranslatedBlockCount => Enumerable.Range(0, Translations.Count)
            .Where(index => !string.IsNullOrWhiteSpace(Translations[index]))
            .Union(CanonicalPassages?.SelectMany(passage => passage.RegionIndices) ?? Enumerable.Empty<int>()).Count();
    }
}
