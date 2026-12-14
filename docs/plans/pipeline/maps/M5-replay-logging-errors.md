# M5 map: replay harness, logging and errors

Checkout read: `.cache/implement-spec/qa/latte-tune-20261123/wt-v24-split`, branch `v24-split`, HEAD `b1fea0d502eb29ec5b0ab85d28070bc707d3416e`.
Read-only. Nothing was built or run. Every path below is relative to that checkout.
Labels: MEASURED = read in the code or doc; INFERRED = follows from cited code; GUESS = not proven.
Short names: `LTS` = `src/Translumo/Local/LiveTranslationSession.cs`, `SO` = `src/Translumo/Local/SubtitleOverlay.cs`, `OCR` = `src/Translumo/Local/SpatialOcr.cs`, `LT` = `src/Translumo/Local/LocalTranslator.cs`, `R` = `tests/replay/`.

---

## 1. Units of work

### 1.1 Harness entry points (one view = one "trial")

| Mode | Entry | Input | Output | Lifetime |
|---|---|---|---|---|
| Single scene, sequential (the default) | `R/Program.cs:155-160` → `RunProcessing` `R/Program.cs:1980` | `ProcessingInput` scene JSON (`ReadProcessingInput` `R/Program.ProcessingSequence.cs:28-37`) + captured PNG | `ReplayResult` + `report.json` + diagnostics files | One process. Fresh `SpatialOcr`/`LocalTranslator` unless shared (`R/Program.cs:1991-2001`). MEASURED |
| Sequence | `--processing-sequence` `R/Program.cs:153-154` → `RunProcessingSequence` `R/Program.ProcessingSequence.cs:58` | `ProcessingSequence{SchemaVersion, ProcessingTrial[]}` (`:11-12`). The first trial must be `warmup`, new fixtures `warm-uncached`, repeats `cached-revisit` (`:51-53`) | One `report.json` for all trials | The same OCR/translator wrappers serve every trial (`:97-99`). Each trial calls `RunProcessing` with the shared wrappers (`:83-84`). MEASURED |
| Progressive (production pipeline) | `--processing-progressive` sets `_progressiveProcessing` (`R/Program.cs:121`) → `ProcessProgressively` `R/Program.ProgressiveProcessing.cs:18` | Same | `(TranslatedFrame, ReplayResult)` | New hidden `SubtitleOverlay` + new `LiveTranslationSession` per view (`:23-25`). MEASURED |
| Frozen cleaning | `RunCleaningReplay` `R/Program.CleaningReplay.cs:18` | `CleaningReplayInput{Views[]}` with saved OCR (`:13-14`) | report + `<id>.cleaning-worker.json` | Shared wrappers. The adapter worker replaces `local-ocr/worker.py` (`:44-46`). MEASURED |
| Fixed-text performance | `--performance` + `--performance-report` (`R/Program.cs:128-136`) | Synthetic fixtures | Performance report (`R/Program.Performance.cs:113-164`) | No OCR or translation: `mode = "fixed-text-renderer"`, `model = "not-used"` (`:41-43`). MEASURED |

`docs/agents/reading-qa/replay.md:82-89` says: "The default processing path remains sequential", and progressive is opt-in for "saved-frame pipeline timing". MEASURED

### 1.2 Data shapes the harness touches
- `TextRegion[]` / `IReadOnlyList<TextRegion>`. The OCR result is `RecognizeTextFrameAsync(...).Regions` (`R/Program.cs:2040-2044`). It lives for the whole view. MEASURED
- `ImmutableArray<CanonicalPassageResult>` from `translator.TranslatePassagesAsync` (`R/Program.cs:2061-2065`). It is redistributed with `ThaiPassageDistribution.Lobes` (`:2066`). Per-region `string[] translations` hold only single-block passages; joined members get `""` (`:2067-2070`). MEASURED
- `PreparedCaptionStyles` (style evidence, profiles, targets, `PendingInpaint`) comes from `PrepareStyleEvidenceAsync` → `PrepareCaptionStylesAsync` (`R/Program.RenderComplete.cs:27-29`). MEASURED
- `LiveTranslationSession.TranslatedFrame` is the production result record (`LTS:1739-1742`). MEASURED
- `ReplayResult(Items, hash, rendered, Outcomes, PreparedStyling)` is built from the WPF canvas (`R/Program.ProgressiveProcessing.cs:89-100`). MEASURED

---

## 2. Concurrency today

### 2.1 (a) Call order for one view: harness vs live

**Harness, sequential default (`R/Program.cs:1980-2195`).** Every step blocks on `.GetAwaiter().GetResult()`, so nothing overlaps. MEASURED
1. `source-input` record. Load the bitmap. `chromeEvidence.Resolve(bitmap, previous)` (`:1986-1988`). MEASURED
2. `ocr-call`: `RecognizeTextFrameAsync(bitmap, src, token, knownRegions: empty, progress: record-only, chromeBands)` (`:2037-2044`). There is no reading scope, no `TitleLettering.Group` and no `RecoverLetteringAsync`. Those calls exist only in `LTS:1390,1449,1532,1602,1656` (grep across `src` and `tests` found no other callers). MEASURED
3. `Inventory("ocr-ready")` starts PowerShell `Get-CimInstance` with a 2 s cap (`R/Program.ProcessingMeasurement.cs:98-104`). It runs inside the `processing` span (`:135` limitation text). MEASURED
4. `translation-call`: `CanonicalPassages.Bind`, then `TranslatePassagesAsync` over all regions. The first callback runs `Inventory("first-translation-ready")` inside the translation span (`R/Program.cs:2055-2065`). Then `Lobes` (`:2066`). MEASURED
5. If inpainting is on, `inpaint-call` → `ReconstructAfterRender` (`R/Program.Reconstruction.cs:12-31`): new hidden overlay → `RenderComplete` (style evidence → preparation → `RenderPrepared`) → `UnusedInpainting` → record `inpainting-gate` → `InpaintFrameAsync(unused)`. MEASURED
6. `replay-call`: `Replay` (`R/Program.cs:2235`) creates **another** new overlay (`:2249`) and runs `RenderComplete` again: style evidence → preparation → `MapPreparedEmphasisAsync` → `RenderPrepared` (`R/Program.RenderComplete.cs:27-34`; `R/Program.cs:2316-2319`). MEASURED
7. `processing-end`, then `Verify` (`R/Program.cs:2156-2192`). MEASURED

So in sequential mode the timed span between `inpaint-call-start` and `inpainting-gate` holds a complete caption render: overlay creation + `PrepareStyleEvidenceAsync` + `PrepareCaptionStylesAsync` + `RenderPrepared` + `UnusedInpainting` (`R/Program.Reconstruction.cs:16-28`). INFERRED. This likely explains much of the 536 ms median that M2 was asked about, if those events come from sequential reports. GUESS: the source report mode is not known to me.

**Harness, progressive (`R/Program.ProgressiveProcessing.cs:36-80`).** MEASURED
1. `session.TranslateFrameAsync(...)` with `hideOriginals = true`, `Overwrite`, `reusableTranslation = null`, `renderProvisionalMasks = true`. `translatorReady` is a fresh `translator.TranslateAsync([])` started at this call, `provisionalCurrent = _ => true`, `recognized = no-op`, and `traceFlicker = Trace` (writes into `report.json`) (`:38-43`).
2. While `PendingInpaint` is true, loop `overlay.PrepareCaptionStylesAsync(...)` and record `final-art-preparation` (`:46-56`).
3. If any art pass ran, run `MapPreparedEmphasisAsync` again (`:57-60`).
4. `RenderPrepared(..., schedulePreparation: false)` + `ConfirmRender` → `render-final` (`:73-80`).

The async chain runs on the replay main thread's dispatcher, pumped by `Dispatcher.PushFrame` until the task ends (`:63-67`). INFERRED

**Live (`LTS:1329-1743`, called from `RunAsync` `LTS:858-867`).** MEASURED unless marked
1. `Scope?.ScopeAsync` starts immediately (`:1353`) and is awaited before OCR (`:1586`). Chrome bands are computed on `Task.Run` only when no scope exists (`:1590-1591`).
2. `PumpProgressAsync` (`:1595-1601`; implementation `:30-65`). The producer runs OCR on the calling context. The consumer runs on `Task.Run` (`:60`) and reads a `BoundedChannel(1, DropOldest)` (`:1592-1594`).
3. For each OCR snapshot, the consumer calls `RecognizedProgressAsync` (`:1530-1584`): `ReadingScope.Keep` → `Snapshot` (Task.Run) → **gate** → `style-evidence` + `preparation` → `GroupTitles` → dispatcher hop (publish `recognized`) → release gate → `TranslateAvailableAsync(finalPass: false)` (`:1583`).
4. `TranslateAvailableAsync` (`:1444-1528`) waits for `translatorReady` once (`:1455-1460`), then runs a nested `PumpProgressAsync`. Its producer is `_translator.TranslatePassagesAsync(candidates, …, publish, retained)` (`:1466`). Its consumer waits until 100 ms have passed since the last render (`:1473-1477`), then takes the **gate**, drains arrivals, applies `Lobes` (`:1484`), adds passages on the dispatcher (`:1489-1499`), runs `preparation` + `RefreshDisplayFitsAsync` (`:1503-1508`), and on the dispatcher publishes `recognized` and calls `RenderProgress` (`:1510-1521`). Each passage batch can therefore produce a render (`RenderProgress` `:1399-1442`).
5. After OCR ends: `ReadingScope.Keep`. If the region count changed, clear the canonical passages (`:1602-1610`). Then gate → full `style-evidence` + `preparation` again (`:1639-1647`) → `GroupTitles` (`:1648`) → `lettering-recovery` (an OCR-worker call), and if regions changed, re-prepare (`:1654-1676`) → `RetainSizeCalibration` (`:1677-1681`) → provisional render only when not progressive manga (`:1682-1698`) → publish `recognized` (`:1699-1711`).
6. `TranslateAvailableAsync(regions, finalPass: true)` (`:1715`). It re-requests every passage; earlier ones are served from `retained` or the cache (`:1461`, comment `:1603-1604`).
7. If inpainting is on: `UnusedInpainting` on the dispatcher (`:1721`) → `inpainting-gate` (`:1722`) → `InpaintFrameAsync` (`:1723`) → gate → `preparation` (`:1725-1732`).
8. `MapPreparedEmphasisAsync` (`:1735-1737`) → `frame-ready` (`:1738`).
9. Back in `RunAsync`, after `pending` completes: optional `AnalyzeScrollAsync` (`:686-702`), then `RefreshFrameFitsAsync` (`:703-710`), then the `UnderlyingVisualPixelsMatchAsync` check (`:719-721`), then `RenderPrepared(..., reveal: true, preparedCaptions: result.CaptionStyles)` (`:741-747`). `schedulePreparation` keeps its default `true` here. If `PendingInpaint` is set, the overlay itself schedules `PrepareCaptionStylesAsync` and `FinishDeferredRender` (`SO:1828-1841`).

**Differences between harness and live** (each INFERRED from the cited lines):
- Sequential replay is not the production order. It translates only after OCR finishes, renders captions twice on two fresh overlays, and skips scope, title grouping, lettering recovery and the size calibration (`R/Program.cs:2037-2139` vs `LTS:1530-1681`). Its translation input can therefore differ from live: different `PassageId` grouping and different recovered text.
- Progressive replay always starts with `reusableTranslation = null` (`R/Program.ProgressiveProcessing.cs:39`). Live passes `stableTranslation` (`LTS:860`), which turns off progressive OCR (`LTS:1373`) and supplies `knownRegions` (`:1355-1357`). Replay never exercises revisit or rescan paths.
- `provisionalCurrent` is always true and `_version` stays at 0 in replay, so no staleness drop ever fires (`R/Program.ProgressiveProcessing.cs:40`; `LTS:1401-1402`).
- Final art preparation: the harness waits for all art passes, re-maps emphasis, then renders once (`R/Program.ProgressiveProcessing.cs:46-76`). Live renders first and re-renders later through the overlay's deferred path. That path passes `task.Result` directly and does not re-run `MapPreparedEmphasisAsync` (`SO:1832-1839`). Whether `PrepareCaptionStylesAsync` keeps emphasis was not checked (M4). GUESS: live deferred re-renders may lose the inline emphasis that replay shows.
- Translator warm-up: live starts it once at session start (`LTS:186`). The harness starts a new one per view (`R/Program.ProgressiveProcessing.cs:41`), which is cheap when the wrappers are shared.
- Reading scope: live uses `UiaReadingScope` when a window is selected (`src/Translumo/Local/LocalWindow.cs:320`). The harness has none, so it always runs `chromeEvidence.Resolve` (`LTS:1590-1591`).
- Live also runs scroll analysis, a pixel-equality proof and display-fit refresh after the frame (`LTS:686-721`). The harness has no equivalent.

### 2.2 Serialization primitives seen from this slice
- `captionPreparationGate = new SemaphoreSlim(1, 1)` is created per page (`LTS:1378`). Every style-evidence or preparation call takes it: OCR-progress consumer `:1537`, passage consumer `:1478`, final `:1639`, post-inpaint `:1725`. Lettering recovery (`:1656`) and its re-prepare (`:1665-1672`) run after the gate is released at `:1647`. MEASURED
- The translator admits one request at a time: `_gate = new SemaphoreSlim(1, 1)` (`LT:21`), taken at `LT:70`, released at `LT:140`. MEASURED
- OCR, lettering and inpainting share `recognitionGate = new SemaphoreSlim(1, 1)` (`OCR:32`), taken at `OCR:144` (lettering) and `:269` (OCR). Details are in M2. MEASURED
- The OCR-progress consumer awaits the whole `TranslateAvailableAsync` for each snapshot (`LTS:1582-1583`, `:1599-1600`). New snapshots that arrive meanwhile overwrite each other in the `DropOldest(1)` channel (`:1592-1594`). Translation of snapshot *k* overlaps OCR of later regions, but newly ready regions wait until the whole earlier translation batch has finished. INFERRED
- Replay is single-threaded by construction: blocking `GetResult()` calls (`R/Program.cs:2044, 2065`; `R/Program.Reconstruction.cs:29`), and trials run in a plain `for` loop (`R/Program.ProcessingSequence.cs:101-122`). MEASURED

---

## 3. Waits that are not data dependencies

| Wait | Where | Real dependency | Label |
|---|---|---|---|
| Inventory PowerShell (≤2 s cap) inside the `processing` and `translation-call` timing | `R/Program.cs:2054, 2063`; `R/Program.ProcessingMeasurement.cs:98-104` | None. It is a measurement artefact; the limitation text admits it (`:135`) | MEASURED |
| A full caption render before inpainting in sequential replay, then a second full render on a new overlay | `R/Program.Reconstruction.cs:22-26`; `R/Program.cs:2137` | `UnusedInpainting` needs prepared captions (`R/Program.Reconstruction.cs:26`). The second render repeats the same work on a cold overlay | INFERRED |
| All translation finishes before OCR's next progress snapshot is consumed | `LTS:1582-1583, 1599-1600` | Translation of new regions does not need the earlier batch's completion; only `canonicalPassages` and `retained` are shared | INFERRED |
| The 100 ms render cadence delay before taking the gate | `LTS:1473-1477` | None. It batches renders on purpose (comment `:1472`) | MEASURED |
| `translatorReady` warm-up awaited before the first translation | `LTS:1455-1460` | Real on a cold start. In replay sequences the wrapper is already warm | INFERRED |
| Inpainting starts only after the final translation pass | `LTS:1715-1723` | `UnusedInpainting(frame, regions, preparedCaptions)` needs the placed captions (`LTS:1721`; comment `:1720` "Complete captions already use the Fast cover while optional reconstruction runs") | MEASURED dependency; per-passage early start not evaluated |
| Lettering recovery is serial after OCR and before final translation | `LTS:1656` | Real: recovered text invalidates translations (`:1659-1662`) | MEASURED |
| Progressive harness: final render waits for every art pass | `R/Program.ProgressiveProcessing.cs:46-76` | The harness asserts exact final targets (`:69-71`). Live does not wait (`SO:1828-1841`) | MEASURED |
| Frozen cleaning: inpaint waits for translation although it receives only `regions` | `R/Program.CleaningReplay.cs:109-117` | `InpaintFrameAsync(bitmap, regions, token)` takes no translations or unused set, so the order is habit here | INFERRED |

---

## 4. Shared resources

- One OCR worker process with one `recognitionGate` (`OCR:32`), and one translator worker with one `_gate` (`LT:21`). The harness shares both across trials (`R/Program.ProcessingSequence.cs:97-99`). MEASURED
- The harness lists owners by walking the process tree for `python.exe` and its `llama-server.exe` children (`R/Program.ProcessingMeasurement.cs:102`). Roles come from the command-line path (`:108-111`). MEASURED
- UI thread: replay pumps its own dispatcher (`R/Program.ProgressiveProcessing.cs:64-67`). In live, all trace writes are marshalled to the UI thread (`LTS:257-260`, see §7). MEASURED
- Files: `.cache/live-qa` is shared by live evidence, trace and request flags (`src/Translumo/Local/LocalWindow.cs:320`). `live-qa.ps1` deletes every file in it at start (`tests/live-qa.ps1:39`). MEASURED
- `InpaintedArt` is a static cache. `RunAsync` clears it at session start (`LTS:182`). The harness clears it only in self-checks (`R/Program.Performance.cs:393,397`), so art can carry across sequence trials. INFERRED
- Environment variables select the runtime and record or replay the translator: `REPLAY_WORKER`, `REPLAY_MODEL_DIR` (`R/Program.ProcessingSequence.cs:22-25`); `REPLAY_RECORDING_MODE`/`STORE` (`R/Program.RecordedTranslation.cs:10-19`). MEASURED

---

## 5. Cancellation and staleness

- Harness: each view gets a `CancellationTokenSource(5 min)` (`R/Program.cs:1990`); warm-up gets 5 min (`R/Program.ProcessingSequence.cs:75`); frozen cleaning gets 10 min (`R/Program.CleaningReplay.cs:48`). Nothing else cancels, and `_version` is never bumped, so the harness exercises no staleness path. MEASURED / INFERRED
- Live staleness checks are `version != _version || token.IsCancellationRequested` at almost every await or dispatcher hop (`LTS:1401, 1447, 1458, 1491, 1500, 1512, 1533, 1547, 1619, 1716, 1724, 1733`). `_version++` happens on navigation (`:296`), on target loss (`:329`) and on a mismatch retry (`:822`). MEASURED
- `PumpProgressAsync` cancels both sides on the first failure and rethrows the first non-cancel exception (`LTS:36-41, 62-63`). MEASURED
- Harness recovery policy: `LocalTranslator.OutputLimitException` counts as `recoverable` and the sequence continues. Any other failure with incomplete processing stops the sequence (`R/Program.ProcessingSequence.cs:113-121`). The policy is self-checked for output-limit, fatal and cancel cases (`:164-187`). MEASURED

---

## 6. Failure modes

### 6.1 Harness
- Each stage failure writes `<id>.captured-view.png` + `<id>.json` with `failureStage` ∈ {`text-recognition`, `translation`, `inpainting`, `caption-placement`} and `stageOutcomes` for each intended passage (`R/Program.cs:2050, 2076, 2102, 2144`; writer `:2203-2233`). MEASURED
- A trial failure records `trial-end{succeeded, processingCompleted, recoverable, failureCode, failure=ToString()}` (`R/Program.ProcessingSequence.cs:116-118`). All failures are collected into an `AggregateException` (`:125`). MEASURED
- `Main` catches, prints to stderr and returns 1. Its `finally` always writes the report with `failure` (`R/Program.cs:166-178`). MEASURED
- Frozen cleaning gets one buffered `cleaning-worker.json` per view and fails if the count differs (`R/Program.CleaningReplay.cs:92-95, 143, 169-170`). MEASURED

### 6.2 (c) `catch` inventory, `src/Translumo/Local/*.cs` (top-level files only)

There are **95 `catch` clauses in 19 files** (grep `\bcatch\b`). Per file: LTS 26, OCR 17, SO 12, LT 7, `LocalWindow` 6, `ScreenCapture` 4, `DesktopDuplicationCapture` 4, `NavigationInputObserver` 3, `LocalTranslator.Canonical` 3, `InpaintedArt` 3, `InlineEmphasis` 2, and one each in `ThaiWordSegmenter`, `ThaiTypefaces`, `ThaiFaceMatcher`, `TextRegion`, `SubtitleLayout`, `ReadingScope`, `OwnershipMask`, `LocalWindowSettings`. MEASURED

| Group | Count | Sites (file:line) |
|---|---:|---|
| Rethrows (directly, after cleanup, unwrapped, or deferred as a captured error rethrown later) | 31 | DDC 62, 258, 372, 405; LTS 52, 58, 63, 93, 135, 1153, 1779; LT 127, 133, 134, 201→124, 234→124; Canonical 220, 261 (`TrySetException` to waiters); ScreenCapture 56, 177; OCR 625, 630, 639, 731, 1054/1055 (error returned to the caller); SO 439 (`SetException`), 771, 1490; ThaiFaceMatcher 403; TextRegion 39 |
| Records a reason (status, trace, `PatchState.Missing` reason, `LoadFailure`, `WorkerShutdown` outcome) | 25 | LTS 94, 136 (`Trace.TraceWarning`), 582, 660, 778 (status + trace), 1092, 1095, 1119 (`Debug.WriteLine` only), 1432 (trace); LT 245 (`Debug.WriteLine`); LocalWindow 209, 325, 330, 403, 428 (status text); OCR 238, 242 (`PatchFailure.DeadlineExceeded` / `InferenceFailed` + message), 1462-1464 (`Failed("timeout" / "worker-exited" / "malformed-ack")`); SO 1912 (`Trace.TraceWarning` + withheld reason); InpaintedArt 60, 85, 129 (`Rejected(detail)`); ThaiWordSegmenter 61 (`LoadFailure`) |
| Returns a fallback silently | 23 | InlineEmphasis 193, 194; SO 733, 734 (`RestorePrevious` on deferred-render failure), 5379, 5380, 5396, 5404, 5428, 5429; ThaiTypefaces 52; OwnershipMask 139; ReadingScope 136 ("keep the whole capture"); LocalWindowSettings 57; NavigationInputObserver 69, 151; ScreenCapture 43, 60 (native capture → GDI fallback; `RecordFailure` keeps only the target and a retry time, `ScreenCapture.cs:97-101`); OCR 1107 (cancel failure → stop the worker); LTS 445, 816 (`RestorePrevious`), 1696; Canonical 162 |
| Empty / discard | 14 | LTS 285, 350, 351, 659, 900, 901, 909; LocalWindow 208; LT 311; NavigationInputObserver 110; OCR 1143, 1148, 1163, 1458 |
| In-source self-check expectations | 2 | OCR 1368; SubtitleLayout 555 |

All MEASURED from the lines cited. The grouping is my reading of each body.

**Worst examples**
1. `LTS:351`: `catch (LocalTranslator.OutputLimitException) when (!token.IsCancellationRequested) { }` on the target-unavailable path. The same exception at `LTS:660-676` blocks the source, sets status and traces `translation-output-limit`; here it vanishes. MEASURED
2. `LTS:659`: `catch (OperationCanceledException) when (!token.IsCancellationRequested) { }`. A cancel not caused by the session token (page cancel, or a worker-internal deadline that surfaces as OCE) yields `result = null` with no trace or status. INFERRED
3. `SO:1834` (and `SO:807`): a faulted deferred caption preparation is reported only through `Trace.TraceError` and then `return`. The deferred re-render (deferred cleaning) never happens. `SO:733-734`: a failure inside `FinishDeferredRender` silently restores the previous layer. No listener is configured (see 7.2), so the reader keeps the Fast cover and no record of the failure exists. INFERRED
4. `LTS:189`: `_ = _ocr.WarmAsync(token).ContinueWith(task => _ = task.Exception, OnlyOnFaulted)` discards a failed OCR warm-up; it shows up only on the first page as a slow or failed OCR call. MEASURED (fire-and-forget, not a `catch`). The same pattern appears at `ReadingScope.cs:130` and `LT:320-321`. MEASURED
5. `OCR:1148`: `try { await reply; } catch (Exception) { }` after killing the worker drops the reply error. MEASURED
6. `src/Translumo/Local/LocalWindow.cs:330`: any session exception becomes `status.Text = error.Message`. No stack trace or file is kept; `finally` clears the overlay (`:333`). This is the reader's whole view of a fatal error. MEASURED
7. Worker death: `"Local translation worker stopped. " + stderr[..1000]` (`LT:270-274`) and `"Local manga detector stopped. " + stderr` (`OCR:502, 562`). Python stderr is buffered by `ReadToEndAsync` (`LT:303`; `OCR:524`) and surfaces only in this message. MEASURED
8. `LT:134-138`: any non-cancel failure before the response completes calls `StopWorker()` (kills the process and invalidates the canonical cache, `LT:314-330`) and rethrows. The worker restarts lazily on the next request (`StartWorker` `LT:276`). MEASURED / INFERRED

### 6.3 What the reader finally sees (live)
- A layout failure restores the previous layer or clears it, sets status and traces (`LTS:582-600, 778-795`). MEASURED
- An output limit blocks the source until it changes and sets the status text (`LTS:660-676`). MEASURED
- Pixels changed during processing: retried twice, then retry-limit status (`LTS:797-838`). MEASURED
- A fatal exception ends `RunAsync` and leaves a status message only (`src/Translumo/Local/LocalWindow.cs:330`). MEASURED

---

## 7. Logging and telemetry today

### 7.1 Sinks

| Sink | Writer | Format | Correlation | Label |
|---|---|---|---|---|
| `report.json` (replay) | `ProcessingMeasurement.Write` `R/Program.ProcessingMeasurement.cs:120-141` | JSON. Events in a `ConcurrentQueue` (`:54`) | Each event carries `trial` (the current `Trial` object at record time, `:65`), `elapsedTicks` from one `Stopwatch` (`:53`) and `observedUtc`. Pipeline events add `version` (always 0 in replay) and OCR/translator `requestId` from separate counters (`OCR:66`; `LT:68`) | MEASURED |
| Console `TIMING {json}` (progressive only), `PROCESSING OWNERS`, `PASS …`, stderr exception | `R/Program.ProcessingMeasurement.cs:67, 116`; `R/Program.cs:169, 2194` | Text lines | none | MEASURED |
| Diagnostics folder: `<id>.json`/`.captured-view.png` on failure, `.placement-trace.txt`, `.cleaning-worker.json`, `.cover-only.png`, `.style-support.json` | `R/Program.cs:1994-1997, 2110, 2197-2233`; `R/Program.CleaningReplay.cs:140, 169-170` | JSON / PNG / text | file name = scene id | MEASURED |
| Fixed-text performance report | `R/Program.Performance.cs:113-164` | JSON | `context.id` + `invocation` | MEASURED |
| Live `flicker-trace-<utc>.jsonl` in `.cache/live-qa` | `TraceFlicker` `LTS:250-287` | One JSON line: `tag, utc, tickMs, sequence, reason, version, processedVersion, navigationGeneration, …, detail` (`:268-283`) | `version` = page generation; `sequence` counts within the file. Pipeline stages are nested as `reason="pipeline-<stage>"`, `detail={version, utc, elapsedMs, detail}` (`LTS:1339-1340`) | MEASURED |
| Live evidence `<prefix>.source/.layer/.rendered.png` + `.json` (with `phase`), `progress-layers.jsonl` | `LTS:931-1121` | PNG + JSON | phase + generation | MEASURED |
| UI status text | `_status(...)` throughout `LTS` | Text, not persisted. `live-qa.ps1` scrapes it into `driver.log` through UIA (`tests/live-qa.ps1:96-99, 160`) | none | MEASURED |
| `driver.log`, `metrics.csv` (live-qa) | `tests/live-qa.ps1:100-101, 123-136, 237` | `HH:mm:ss.fff text` local time; CSV `utc,app_mb,translator_mb,ocr_mb,gpu_util,gpu_mem_mb` every 1 s | wall clock only | MEASURED |
| `live-metrics.json` | `tests/live-metrics.py:22-93` | JSON per view + summary | Joins `driver.log` (local time minus the current UTC offset, `:24, 29`) with trace `utc[11:23]` (`:36`), modulo 86400 | MEASURED |
| `Debug.WriteLine` | `LTS:1092, 1098, 1119`; `LT:245` | Debug output | none. `Debug.WriteLine` is `[Conditional("DEBUG")]`, and live-qa launches the Release build (`tests/live-qa.ps1:122`) | INFERRED (from .NET semantics) |
| `Trace.TraceWarning` / `TraceError` | `LTS:94, 136`; `SO:807, 1834, 1923` | `DefaultTraceListener` → `OutputDebugString` | none. No listener is configured (grep for `TraceListener`/`Trace.Listeners` found nothing in `src`) | INFERRED |
| Python worker stderr | `local-ocr/worker.py:139, 186, 191, 195, 215, 638, 1796, 3198, 3487`; `local-model/worker.py:85, 110, 136, 361, 412` | Text | Buffered in C# memory and seen only if the worker dies (§6.2 item 7). The `llama-server` stderr keeps its last 100 lines (`local-model/native_server.py:38, 92-96, 112`). So a CPU fallback such as "CUDA detector unavailable; continuing with local CPU inference" (`local-ocr/worker.py:139`) is invisible in a healthy run | INFERRED |

### 7.2 (d) Global exception hook or app log file
- There is none. `App.OnStartup` only takes a mutex and shows `LocalWindow` (`src/Translumo/App.xaml.cs:10-21`). A grep of `src` for `DispatcherUnhandledException|UnhandledException|UnobservedTaskException|TraceListener|Trace.Listeners|FirstChanceException|ThreadException` returned nothing. MEASURED
- There is no app log file. The only files the running app writes are the opt-in `.cache/live-qa` trace and evidence (`src/Translumo/Local/LocalWindow.cs:320`; `LTS:251-252, 937-939`). MEASURED
- Legacy Translumo files use `ILogger` (for example `src/Translumo/Services/ScreenCapturerFactory.cs`), but the app starts `LocalWindow` directly (`src/Translumo/App.xaml.cs:19`). Whether any `ILogger` is wired was not checked. GUESS: unused on the live path.

### 7.3 Trace behaviour that affects measurement
- The trace is written only when a request file exists. With `trace-request` alone it stops after 512 written events; with `progress-request` it is unbounded (`LTS:264-266`). `live-qa.ps1` creates only `request` and `trace-request` (`tests/live-qa.ps1:151`). Pipeline stage events share the same counter (`LTS:1339`). INFERRED: long live-qa reads lose all later trace events, including the `render-*` events `live-metrics.py` needs (`tests/live-metrics.py:13, 50-55`). It was not checked whether the `live-read-qa` skill creates `progress-request`.
- Every trace event is marshalled to the UI thread with `BeginInvoke`, then does two `File.Exists` calls and a synchronous `File.AppendAllText` (`LTS:257-268`). Each OCR and translator stage event therefore costs UI-thread file I/O while captions are rendering. INFERRED
- `_ocr.StageTrace` and `_translator.StageTrace` are overwritten for each frame and never cleared (`LTS:1348-1349`). Events from an older frame's in-flight worker request use the newer frame's closure. INFERRED: those events carry the wrong `version`/`elapsedMs` base.
- Nothing ties a C# page to a Python request: the protocol payload carries no page id (`OCR:538`; M2/M3 own the protocol). GUESS: no correlation in worker stderr either.

### 7.4 (b) `report.json` schema
Top level (`R/Program.ProcessingMeasurement.cs:124-139`), MEASURED:
- `schemaVersion: 1`
- `mode`: `"complete-processing-sequence-measurement"` or `"complete-processing-measurement"`
- `identity`: `{commit, commandArguments, root, replayAssembly, applicationAssembly, runtime, operatingSystem, machine, replayProcessId, stopwatchFrequency, stopwatchHighResolution}` (`:27-33`)
- `succeeded`, `failure`
- `translationRuntime`: `{kind: recorded | recording-live | live, mode, store, performanceEligible}` (`R/Program.RecordedTranslation.cs:21-26`)
- `performanceEligible`
- `timingUse`: `"See measurement limitations"`, or when recording: `"Diagnostic only: recorded transport, excluded from inference and end-to-end performance claims"` (`:127`)
- `sampleCount`, `events[]`, `unfinishedStages[]`
- `unmeasured`: `{detectionOnlyMilliseconds, quieting, liveCapture, comparison, scrollVerification, navigationEndToFirstCaption, livePublication, compositorPresentation}`, all null (`:129`)
- `limitations` (verbatim, `:131-137`):
  1. Sequence: "Ordered offline sequence with shared worker wrappers; PID continuity/cache hits are only evidenced where exposed. Renderer window is fresh each trial; no live caption restoration or live-navigation budget evidence." Single scene: "Fresh replay process/worker instances; OCR remains resident during translation. No warm/cache/live-navigation evidence."
  2. "OCR call includes worker/model initialization, transport, detection and recognition. Optional inpainting is timed separately after translation; older reports included it in OCR. Recognition progress does not expose detection-only completion."
  3. "Translation callback times are region arrivals after shared/concurrent jobs, not isolated per-region inference duration. Callback inventory overhead remains in the translation call and is reported separately."
  4. "WPF render/layout completion is measured; replay-call also includes renderer setup, snapshot generation and assertions. Neither is live publication or compositor visibility."
  5. "Configured asset hashing warms OS file caches and precedes processing-start. Processing duration excludes diagnostic file exports and final quality Verify; it includes inventory/setup and replay-internal assertions. Event/report clock continues through diagnostics."
  6. "One sample has no independently sampled median/p95 distribution. Pair/count/noise declaration and sustained resource sampling remain separate."
  7. "Configured assets/source settings are hashed; actual loaded provider/precision/effective expanded prompt and worker runtime versions remain unobserved where worker APIs do not expose them."

Event entry: `{stage, trial, elapsedTicks, elapsedMilliseconds, observedUtc, data}` (`:65`). `Begin(x)` writes `x-start` with no data. `End(x)` writes `x-end{succeeded, durationTicks, durationMilliseconds}` (`:69-76`). `End` on a stage that is not active is a no-op (`:72`). MEASURED

Stage catalogue, MEASURED from the cited lines:
- Setup: `configured-assets{files[{path,sha256,bytes,status}], pythonBinaryVersion, ocrDeviceEnvironment, detectorDeviceEnvironment, translatorDeviceEnvironment, selection}` (`R/Program.ProcessingMeasurement.cs:41-46`); `sequence-inputs{fixtures, workerLifetime, ocrCache, translationCache}` (`R/Program.ProcessingSequence.cs:62-67`).
- Per trial: `processing-start/-end`; `trial-end{succeeded, processingCompleted, recoverable, failureCode, failure}`; `sequence-end{attemptedTrials, declaredTrials, unattemptedTrials}` (`R/Program.ProcessingSequence.cs:109-124`); `source-input{Id, Dpi, Zoom, AutoStyle, reading, SourceLanguage, TargetLanguage, image, settingsSha256}` (`R/Program.cs:1986`).
- Sequential: `ocr-call-*`; `recognition-progress{detectedCount, recognizedIndices}` (`R/Program.cs:2042`); `owner-point/<ocr-ready | first-translation-ready | progressive-complete | full-stack-warmup-ready>{owners[{owner, processId, parentProcessId, executable}] | null, observerMilliseconds, scope | error}` (`R/Program.ProcessingMeasurement.cs:115-118`); `translation-call-*`; `translation-cache-condition{requestKeysSha256, eligibleDistinctKeys, previouslyCompletedDistinctKeys, cacheHits: null, condition}` (`:88-90`); `translation-region-ready{index, characterCount}` (`R/Program.cs:2062`); `translation-runtime{runtime, observedParallelism, nativeModeObserved, performanceEligible}` (`R/Program.RecordedTranslation.cs:29-35`); `inpaint-call-*`; `inpainting-gate{regions, unused}` (`R/Program.Reconstruction.cs:28`); `inpaint-outcomes{reconstructionRegions, delivered, missing[{reason, count}]}` (`R/Program.cs:2091-2096`); `replay-call-*`; `wpf-render-layout-complete{durationTicks, durationMilliseconds}` (`R/Program.cs:2330`); `source-coverage` (shape not read); `renderer-result{captionCount, fonts}` (`R/Program.cs:2157-2158`).
- Progressive: `pipeline-profile{role, autoStyling}`; `progressive-pipeline-*`; `final-art-preparation{milliseconds, pass, pendingInpaint}`; `render-final{milliseconds, regions, translated, pendingInpaint, artPreparationPasses}` (`R/Program.ProgressiveProcessing.cs:31-80`). Plus everything the session emits through `traceFlicker = Trace`:
  - `pipeline-<ocr|style-evidence|preparation|lettering-recovery|inpainting>-start/-end{version, utc, elapsedMs, detail{milliseconds}}` (`LTS:1341-1347`)
  - `pipeline-render`, `pipeline-passage-batch`, `pipeline-inpainting-gate`, `pipeline-frame-ready` (`LTS:1423, 1501, 1722, 1738`)
  - OCR inner events `pipeline-<enqueued|dispatched|detected|recognized|final|inpaint-start|inpaint-end|script-check|warm>` with `detail{requestId, kind, startedUtc, elapsedMs, detail}` (`OCR:62-72, 371, 540-541, 803-804, 822, 857`)
  - Translator events `pipeline-translation-request-<enqueued|dispatched|complete|canceled>` and `pipeline-translation-passage-received` (`LT:69, 95, 113, 129, 225`)
  - Raw `render-progressive{newCaptions}`, `render-provisional`, `rollback-progressive-layout-failed`, `clear-ocr-no-readable-text` (`LTS:1429, 1694, 1437, 1627`)
- Frozen cleaning: `frozen-cleaning-contract`, `full-stack-warmup-*`, `frozen-source-input`, `source-ownership-call-*` (`R/Program.CleaningReplay.cs:36-43, 49-55, 96-102`).
- In sequential mode the wrappers' `StageTrace` is never set, so no `pipeline-*` events appear. INFERRED from `LTS:1348-1349` being the only setter.

### 7.5 What `live-qa.ps1` and `live-metrics.py` measure
- `live-qa.ps1` (MEASURED):
  - Drives the Release app through UIA (`:122, 137-152`).
  - Samples working set for the app, translator (`llama-server` or `local-model`) and OCR (`local-ocr`), plus `nvidia-smi` GPU utilisation and memory, once per second (`:123-136`).
  - Polls the status text every 250 ms (`:160`).
  - For `flow:` steps, polls evidence JSON for `phase` `complete|verified-partial` every 100 ms; the per-screen wait is 40 s (75 s for the first screen) or `LIVE_QA_SCREEN_WAIT` (`:184-199`).
  - Takes screenshots on `shot` (`:163-173`).
- `live-metrics.py` (MEASURED):
  - Per view (from the driver's `started` / `key:` / `flow: scroll` marks): `first_caption_s` (first `render-progressive|render-complete`), `all_shown_s` (`translatedCount == regionCount`), `complete_s`, `restored_s`, `ocr_passes` (count of `inference-start`), rescans and interruptions after completion, region count, peak MB, mean GPU utilisation, peak GPU memory (`:47-77`).
  - Summary medians skip the first view (`:78-80`).
  - Clocks: driver time is logged after `SendWait` returns (`tests/live-qa.ps1:220-221`), and trace time is when the UI thread wrote the line. INFERRED

---

## 8. Quality-critical ordering

**Output changes if broken**
- Translation input depends on title grouping, which needs style evidence (`LTS:1387-1397, 1449`), and on lettering recovery, which rewrites region text and drops affected translations (`LTS:1654-1676`). The harness's sequential path does neither, so its translation input can differ from live. INFERRED
- `Lobes` distribution runs after each canonical passage arrives (`LTS:1484`; `R/Program.cs:2066`). Captions depend on it. MEASURED
- `UnusedInpainting` needs the prepared captions of all regions (`LTS:1721`; `R/Program.Reconstruction.cs:26`), so inpainting follows translation and layout. MEASURED
- Emphasis mapping uses `prepared.Targets` and so follows final preparation (`LTS:67-81, 1735`). MEASURED
- A final OCR region count that differs from the progressive count drops all earlier passages (`LTS:1605-1610`). MEASURED
- Harness: `previous` bitmap and `ChromeEvidence` are carried only across trials with the same `CaptureIdentity` (`R/Program.ProcessingSequence.cs:80-87`). They feed `chromeBands` into OCR (`R/Program.cs:1988, 2044`), so trial order can change OCR output. INFERRED
- Harness: a `cached-revisit` assumes the worker cache holds keys from earlier completed trials (`R/Program.ProcessingMeasurement.cs:79-92`), so trial order matters for cache conditions. MEASURED

**Habit only**
- Inventory runs inside the timed spans (`R/Program.cs:2054, 2063`). MEASURED
- Sequential replay renders twice on fresh overlays (`R/Program.Reconstruction.cs:16-26`; `R/Program.cs:2249`). MEASURED
- Frozen cleaning inpaints after translation without needing it (`R/Program.CleaningReplay.cs:109-117`). INFERRED
- The 100 ms render cadence (`LTS:1473-1477`). MEASURED

---

## 9. (e) What the plan documents already decided or measured about speed

`docs/plans/reading-quality-performance.md` (dated 2026-10-13):
- Decisions 18-22 (`:109-113`), MEASURED:
  - Profile quieting, capture, comparison, scroll verification, detection, recognition, translation, layout and publication.
  - Keep cold, warm-uncached, cached and dense scenarios separate, and run exports outside timing.
  - Move only proven pure CPU work off the UI thread.
  - Compare one-slot and four-slot modes; fewer requests do not reclaim four-slot KV.
  - Avoid unloading models on every scroll.
  - Consider Rust only after optimized C#.
  - Run heavy experiments one at a time.
- Decision 9 (`:100`): commit all captions of a passage together; other passages stay progressive. Story 14 (`:58`): one difficult passage must not delay the rest. MEASURED
- Proposed targets, which are not measured results (`:185-194`), MEASURED:
  - Cached scroll: p95 restoration within 500 ms after motion ends.
  - Warm ordinary view: p95 first caption within 1 s and complete captions within 3 s, for 1-8 regions.
  - Dense views: 25% lower warm p95 completion.
  - Renderer: 16.67 ms median.
  - Memory: no growth over 30 minutes.
  - Reserve: 1 GiB RAM and 512 MiB GPU memory free.
- The doc refers to an "existing 450 ms quiet gate" (`:185`). Current code starts a scan after `quietCapturedFrames >= 2` and 160 ms since change (`LTS:842-843`). INFERRED: the doc is stale on this value.
- No timing numbers are recorded in this doc. MEASURED

`docs/plans/rust-performance-feasibility.md`:
- Decision (`:144-147`): keep the C# conversion; no Rust port. MEASURED
- Synthetic 4K FP16 conversion, two processes (`:160-165`): original C# 30.5 / 36.6 ms p50; optimized C# 15.2 / 18.0; Rust 13.3 / 17.8; floor 11.3 / 15.1. MEASURED (the doc's own numbers)
- The SHA-256 frame hash adds 18.8-19.4 ms p50. CPU frame preparation is about 49 ms before and about 34 ms after the C# change (`:167-169`). MEASURED
- "Capture and scroll analysis already use `Task.Run`" (`:63`). One 4K BGRA buffer is 31.64 MiB (`:76`). MEASURED
- Not measured there (`:184-186`): GPU acquire/copy, `Map` latency, OCR/translation co-residency, and stutter the reader can see. MEASURED

Neither doc measures OCR, translation or end-to-end page time, or overlap. MEASURED (absence in both files)

---

## 10. What blocks overlap here

1. The default replay path is strictly sequential and blocking (`R/Program.cs:2037-2139`). It puts Inventory inside timing and renders twice. It cannot measure or validate any overlapped design. Only `--processing-progressive` runs the production queues, and even that never exercises revisit, rescan or staleness (`R/Program.ProgressiveProcessing.cs:39-40`).
2. The progressive harness waits for every art pass before one final render (`R/Program.ProgressiveProcessing.cs:46-76`), unlike live (`SO:1828-1841`). The time the reader sees captions without cleaning is therefore unmeasured offline.
3. In live, the OCR-progress consumer awaits the whole translation batch for each snapshot through a `DropOldest(1)` channel (`LTS:1582-1583, 1592-1600`).
4. One per-page `captionPreparationGate(1, 1)` serializes all style-evidence and preparation work, for OCR progress and passage batches alike (`LTS:1378, 1478, 1537, 1639, 1725`).
5. Each worker admits one request at a time: translator `_gate` (`LT:21, 70`); OCR/lettering/inpaint `recognitionGate` (`OCR:32, 144, 269`). Lettering recovery and inpainting queue behind the same OCR gate.
6. Inpainting waits for the final full translation pass (`LTS:1715-1723`).
7. `PumpProgressAsync` fails the whole page on the first producer or consumer error (`LTS:36-41, 62-63`), so one failed passage cannot stay isolated.
8. Logging serializes onto the UI thread with synchronous file appends (`LTS:257-268`). It is capped at 512 events without `progress-request` (`:266`). It has no page id shared between C# and Python, and the stage-trace closures are overwritten per frame (`LTS:1348-1349`). Overlapped pages would interleave in the trace with wrong attribution.
9. There is no global exception hook and no log file (`src/Translumo/App.xaml.cs:10-21`). Failures in deferred or background work go to `Trace`/`Debug` with no listener (`SO:1834`; `LTS:1092`), so failures under concurrency would go unseen.

## Could not determine
- Which report mode produced the 536 ms `inpainting-gate` median. The trace format suggests the sequential `ReconstructAfterRender` path (GUESS).
- Whether the `live-read-qa` skill creates `progress-request`, which would lift the 512-event cap.
- Whether `PrepareCaptionStylesAsync` keeps `Emphasis` on the live deferred re-render (M4).
- The shape of `SourceCoverage(fixture)` and the outputs of `WriteDiagnostics` (not read).
- Any real timings: nothing was run.
