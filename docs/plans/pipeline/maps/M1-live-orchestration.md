# M1. Live orchestration: map of one page pass

- Checkout read: `D:\Codingspace\translater-window\.cache\implement-spec\qa\latte-tune-20261123\wt-v24-split`, branch `v24-split`, HEAD `b1fea0d502eb29ec5b0ab85d28070bc707d3416e`.
- Files read whole: `src/Translumo/Local/LiveTranslationSession.cs` (1945 lines), `LocalWindow.cs`, `ScreenCapture.cs`, `NavigationInputObserver.cs`, `ReadingScope.cs`, `ReadingSessionOptions.cs`. `DesktopDuplicationCapture.cs` lines 12-271 (threading, acquire, hand-off). For thread facts only: `SubtitleOverlay.cs` 395-470, 595-615, 660-830, 830-940, 1801-1849; `SpatialOcr.cs` 56-270 plus grep of its gates; `LocalTranslator.cs` 38-142; `LocalTranslator.Canonical.cs` 90-276.
- Path prefix below: `LTS` = `src/Translumo/Local/LiveTranslationSession.cs`, `LW` = `LocalWindow.cs`, `SC` = `ScreenCapture.cs`, `DDC` = `DesktopDuplicationCapture.cs`, `NIO` = `NavigationInputObserver.cs`, `RS` = `ReadingScope.cs`, `SO` = `SubtitleOverlay.cs`, `OCR` = `SpatialOcr.cs`, `LT` = `LocalTranslator.cs`, `LTC` = `LocalTranslator.Canonical.cs` (all under `src/Translumo/Local/`).
- Labels: MEASURED = read in code; INFERRED = follows from cited code; GUESS = not verified.

## 0. Thread model in one paragraph (read this first)

- `RunAsync` is awaited from the Start button handler on the WPF UI thread (`LW:115`, `LW:321`). No `ConfigureAwait(false)` appears in `RunAsync` or `TranslateFrameAsync` (only 2 uses in the whole LTS file, both inside `MapPreparedEmphasisAsync`, `LTS:91`, `LTS:133`). MEASURED.
- So every continuation after an `await` in the capture loop and in `TranslateFrameAsync` resumes on the UI dispatcher thread. INFERRED (DispatcherSynchronizationContext is captured because the caller is a click handler, `LW:115`).
- Only the consumer side of `PumpProgressAsync` leaves the UI thread: it is started with `Task.Run` (`LTS:60`), so `RecognizedProgressAsync` and the passage-arrival loop of `TranslateAvailableAsync` run on thread-pool threads and hop back with explicit `_overlay.Dispatcher.InvokeAsync` (`LTS:1489`, `LTS:1510`, `LTS:1545`). MEASURED.
- Pixel work done synchronously after a resume (full-frame `MeaningfullyDifferent`, `RegionsMatch`/`FingerprintRegions`, `BitmapFromSnapshot`, `PageReplaced`, `ValidateOcrProofs`, `FingerprintOcrInputs`) therefore runs on the UI thread. INFERRED from `LTS:379-399`, `LTS:426`, `LTS:505`, `LTS:524-525`, `LTS:533`, `LTS:1355-1357`, `LTS:1615`, `LTS:1518`, `LTS:1568-1569` sitting after awaits in UI-context methods.

## 1. Units of work

| # | Step | Input | Output (type) | Where | Lifetime |
|---|---|---|---|---|---|
| U1 | Bounds poll | `Func<Rectangle?> getBounds` | `Rectangle?` | `LTS:321`; window bounds via DWM `SC:153-165`; area/screen lambdas `LW:283`, `LW:294` | one loop iteration. MEASURED |
| U2 | Capture + hash + change pre-check | bounds, `previousFrame`, `previousHash`, `lastScanFrame`, `lastScanHash` | tuple `(Bitmap, byte[] Hash, long ElapsedMs, bool? ChangedFromPrevious, bool? ChangedFromScan)` | `LTS:1131-1158` (Task.Run); `SC:23-68`; `DDC:78-142` | Bitmap becomes `previousFrame` if changed (`LTS:869-876`) else disposed (`LTS:880`) or moved to the scan (`LTS:853-854`). MEASURED |
| U3 | Change classification | current Bitmap, `stableRegions` (`RegionFingerprint[]`), `recognizedFrame`/`stableTranslation` (`TranslatedFrame`) | booleans `frameChanged`, `textChanged`, `smallChange`, `boundsChanged`, `scanDue`, `motionQuiet` | `LTS:371-410`, `LTS:506-511` | per iteration. MEASURED |
| U4 | Display-fit refresh of shown captions | `TranslatedFrame` shown | `TranslatedFrame` with new `PreparedCaptionStyles` | `LTS:220-232`, `LTS:163-174`, `LTS:424-446` | replaces `stableTranslation`. MEASURED |
| U5 | Motion suspend + scroll analysis | reusable `TranslatedFrame.Frame` (`BitmapSource`), current Bitmap, regions, `OcrRegionProof[]` | `ScrollAnalysis` record (`LTS:1930-1932`) → `TranslatedFrame` via `TryApplyScroll` (`LTS:1231-1313`) | `LTS:459-501`, `LTS:1160-1192` | replaces `stableTranslation` or `recognizedFrame`. MEASURED |
| U6 | Restore after motion | `motionTranslation`, current Bitmap | restored `TranslatedFrame`, overlay render | `LTS:512-603` | becomes `stableTranslation`. MEASURED |
| U7 | Scan start (page pass) | `pendingFrame` Bitmap (clone or owned), bounds, `_version`, `stableTranslation` (reuse), `priorScan` clone, `ChromeEvidence` | `Task<TranslatedFrame?> pending` | `LTS:842-868`; body `LTS:1329-1743` | one in flight at most (`pending is null` gate, `LTS:842`). MEASURED |
| U8 | Reading scope (UIA) | window handle, capture bounds | `Rectangle[]?` desktop rectangles | `RS:120-140` (LongRunning task, 400 ms budget `RS:111`); resolve `RS:31-68`; filter `RS:71-82` | per scan. MEASURED |
| U9 | Chrome bands | Bitmap, previous scan Bitmap | `(int Top, int Bottom)?` | `LTS:1590-1591` (Task.Run, only when no scope) | per scan. MEASURED |
| U10 | OCR (with optional progress) | Bitmap, source lang, `knownRegions`, scope, chrome bands | `(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)`; progress snapshots `TextRegion[]` through `Channel` bounded(1) DropOldest | `LTS:1592-1602`; `OCR:108-112`, `OCR:263-391` | per scan. MEASURED |
| U11 | Progress handling per snapshot | `TextRegion[]` snapshot | `styles` (`SourceStyleEvidence?[]`), `preparedCaptions` (`PreparedCaptionStyles`), `progressiveRegions`, `recognized(...)` callback publishing a `TranslatedFrame` with empty translations, then non-final translation | `LTS:1530-1584` | captured locals of the scan. MEASURED |
| U12 | Style evidence + caption preparation | `BitmapSource frame`, regions, targets | `SourceStyleEvidence?[]`, `PreparedCaptionStyles` | `SO:877-912`, `SO:914+` (both `Task.Run` under `lock(preparation)`) | per call; cached in overlay `stylePreparation` (`SO:890-907`). MEASURED |
| U13 | Title grouping | regions + `preparedCaptions.Evidence` | regenerated regions; drops affected passages | `LTS:1387-1397` | per call. MEASURED |
| U14 | Lettering recovery (Japanese + AutoStyling only) | Bitmap, regions, evidence | regions (changed ContentRevision/Bounds) | `LTS:1654-1676`; `OCR:114-162` (OCR gate) | per scan. MEASURED |
| U15 | Provisional mask render (non-progressive mode only) | regions with "" or "…" | overlay children | `LTS:1682-1698` | until next render. MEASURED |
| U16 | Passage translation + per-passage publication | regions, `string[] translations`, retained passages | `CanonicalPassageResult` stream through unbounded `Channel` → `canonicalPassages` list, `translations[]` | `LTS:1444-1528`; `LTC:108-143` | list lives for the scan; copied into results. MEASURED |
| U17 | Progressive render of arrivals | current regions/translations/passages, `preparedCaptions` | overlay render + `accepted(TranslatedFrame)` | `LTS:1399-1442` | `acceptedLayer` in loop (`LTS:867`). MEASURED |
| U18 | Deferred cleaning (inpainting) | Bitmap, regions, `unused` set | regions with patch state | `LTS:1718-1734`; `SO:833-875`; `OCR:164-261` | per scan. MEASURED |
| U19 | Emphasis mapping | `PreparedCaptionStyles`, passages | `PreparedCaptionStyles` with `Emphasis`, `AccentMappings` | `LTS:67-144`, called `LTS:1735-1737` | per scan. MEASURED |
| U20 | Frame result | all above | `TranslatedFrame` record (`LTS:1934-1944`) | `LTS:1738-1742` | held as `stableTranslation`/`acceptedLayer` until replaced. MEASURED |
| U21 | Result acceptance + final render | `pending` result, current Bitmap | overlay render, `stableTranslation`, evidence write | `LTS:655-840` | per result. MEASURED |
| U22 | Overlay deferred re-render | regions/translations held by value | second `RenderPrepared` via `FinishDeferredRender` | `SO:1828-1842`, `SO:730-735` | dropped when `renderGeneration` moved (`SO:1837`). MEASURED |
| U23 | Live evidence | overlay canvas, accepted frame | PNG + JSON files, `progress-layers.jsonl` | `LTS:931-1121` | files on disk. MEASURED |

`TranslatedFrame` (`LTS:1934-1938`) carries: Version, Bounds, Regions, Translations, CaptureMs, OcrMs, TranslationMs, Frame (`BitmapSource`), UnreadableCount, RegionFingerprints, OcrProofs, FrameHash, ScanStarted, CanonicalPassages, Styles, CaptionStyles. MEASURED. It is the single unit passed from the scan to the loop, both for partial publication (`recognized`, `accepted` callbacks, `LTS:1515-1519`, `LTS:1571-1574`, `LTS:1424-1428`) and for the final result (`LTS:1739-1742`). MEASURED.

Session-level state (all locals of `RunAsync`, `LTS:191-235`): `previousHash/previousFrame`, `lastScanHash/lastScanFrame`, `captionFrameHashes` (≤8, `LTS:759`), `stableRegions`, `stableTranslation`, `motionTranslation`, `recognizedFrame`, `acceptedLayer`, `pending`, `pendingCancellation`, `pendingFrame`, `scrollRevision`, retry-limit fields. MEASURED. Field `_version` (`LTS:151`) is the page generation. MEASURED.

Model lifetime: models are prepared by `LocalWindow.PrepareModelsAsync` on window load and on every setting change (`LW:117-127`, `LW:186-228`), warmed with an empty translation plus OCR `WarmAsync` in parallel (`LW:204-205`); `StartAsync` hands the prepared OCR to the session (`LW:306-307`) and disposes translator and OCR when the session ends (`LW:338-341`). MEASURED. So each Start after a Stop reloads both models. INFERRED (`LW:341` disposes `translator`; `LW:299` re-prepares).

## 2. Concurrency today

### 2.1 Primitives

| Primitive | Scope | Serializes | Cite |
|---|---|---|---|
| UI dispatcher (single thread) | capture loop body, all `TranslateFrameAsync` continuations, every `RenderPrepared`, `Clear`, `Suspend`, `RestorePrevious`, `UnusedInpainting`, `TraceFlicker` file writes | everything listed | `SO:450`, `SO:664`, `SO:696`, `SO:836` (`Dispatcher.VerifyAccess`); `LTS:257-259` (trace marshals to UI). MEASURED |
| `pending is null` gate | one scan (`TranslateFrameAsync`) per session at a time | scans | `LTS:842`, `LTS:507`. MEASURED |
| `captionPreparationGate` `SemaphoreSlim(1,1)` | inside one scan | style evidence/preparation between progress consumer, arrival batches and final phase | `LTS:1378`, `LTS:1478`, `LTS:1537`, `LTS:1639`, `LTS:1725`. MEASURED |
| `lock(preparation)` on overlay `stylePreparation` | process-wide per overlay | every `PrepareStyleEvidenceAsync`/`PrepareCaptionStylesAsync` (scan, loop refit, deferred re-render) | `SO:890-894`, `SO:919-924`. MEASURED |
| `SpatialOcr.recognitionGate` `SemaphoreSlim(1,1)` | OCR worker | OCR, lettering recovery, inpainting, warm-up, shutdown | `OCR:32`, `OCR:144`, `OCR:205`, `OCR:269`, `OCR:469`, `OCR:1441`. MEASURED |
| `LocalTranslator._gate` `SemaphoreSlim(1,1)` | translator worker stdin/stdout protocol | every translation request (page batches, emphasis span requests, warm-up) | `LT:21`, `LT:70`, `LT:140`. MEASURED |
| `_pendingResponse` drain | translator | a new request waits for the reply of a canceled earlier one | `LT:75-81`. Comment: "Keep the JSON-lines protocol aligned: a canceled caller leaves its remaining replies to drain." MEASURED |
| `DesktopDuplicationCapture._gate` lock | DXGI device/context | capture, resize, dispose | `DDC:71`, `DDC:80`, `DDC:146`, `DDC:170`. MEASURED |
| `UiaReadingScope._gate` + "one read in flight" | UIA | a second scope request while one overruns returns null (whole capture) | `RS:123-129`. Comment: "A cross-process call cannot be aborted; while one overruns, frames keep the whole capture instead of queuing more." MEASURED |
| `PumpProgressAsync` | producer (caller context) + consumer (`Task.Run`) via a `Channel` | producer and consumer overlap; consumer is single reader | `LTS:30-65`. MEASURED |
| Snapshot channel bounded(1), DropOldest | OCR progress | consumer sees only the newest snapshot | `LTS:1592-1594`. MEASURED |
| Arrival channel unbounded, single reader | passage arrivals | none dropped | `LTS:1462-1463`. MEASURED |
| `_progressWrites` continuation chain | evidence PNG/JSON writes | ordered on thread pool | `LTS:1078-1093`, `LTS:1111-1120`. Comment: "Keep render order even when an earlier PNG takes longer to encode." MEASURED |

### 2.2 What runs at the same time

- The capture loop keeps iterating while a scan is pending: the scan is started and stored, not awaited (`LTS:858-867`); the loop awaits capture (`LTS:359`) and `Task.Delay(100)` (`LTS:883`) each iteration. MEASURED. Both share the UI thread for their synchronous parts. INFERRED (section 0).
- Capture pixel conversion, SHA-256 and the two `MeaningfullyDifferent` comparisons run on a thread-pool thread (`LTS:1133-1158`). Comment: "The loop awaits capture, so the background comparison has exclusive use of these frames." (`LTS:358`). MEASURED.
- In progressive OCR (first scan of a page with no reusable translation, ja-comic, overwrite+hide originals: `LTS:1373-1374`, `LTS:860`), OCR (producer) and progress handling + translation of ready passages (consumer) overlap (`LTS:1595-1601`). MEASURED. That is the only place where OCR and translation overlap. INFERRED (the non-progressive path passes `null` progress, `LTS:1597`, and translation starts only after `PumpProgressAsync` returns, `LTS:1715`).
- During translation, the translator producer and the arrival consumer overlap: arrivals are batched, prepared and rendered while further passages are still being generated (`LTS:1464-1525`). MEASURED. Comment at `LTC:128-129`: "One request per group lets the worker refill its slots as passages finish, and each passage is published as it arrives instead of waiting for the slowest of its group." MEASURED.
- Batches of passages are issued one after another, not concurrently: `foreach ... await TranslateCanonicalBatchAsync(...)` (`LTC:130-139`). MEASURED. Batch size `CanonicalPendingLimit / 4` (`LTC:131`). MEASURED (value of the constant not read here; M3).
- The overlay may run a deferred caption preparation (`Task.Run`, `SO:1832`) and later re-render (`Dispatcher.BeginInvoke`, `SO:1836-1840`) concurrently with the scan, contending on `lock(preparation)`. INFERRED from `SO:922-924`.
- The OCR worker and the translator worker are separate processes with separate gates; the C# side never makes one wait for the other except by `await` order. INFERRED from `OCR:32` vs `LT:21` and `LTS:1715-1723`.
- Thai layout warm-up runs on its own STA thread (`SO:426-442`); translator warm-up and OCR warm-up start at session begin without being awaited (`LTS:186-189`). MEASURED. The first translation awaits the translator warm-up (`LTS:1455-1460`); the OCR warm-up holds the OCR gate (`OCR:469-474`) so the first OCR queues behind it. INFERRED.

## 3. Task graph of one page pass (sequence)

Legend: `[UI]` dispatcher thread, `[TP]` thread pool, `[STA]` own thread, `[OCRp]` OCR worker process, `[LLM]` translator worker process, `[UIA]` LongRunning UIA thread. `=>` await. "Overlaps" states what else may run concurrently during the edge.

### 3.1 Capture loop iteration (`RunAsync`, `LTS:310-884`)

```
L0  [UI]  warmup/layoutWarmup faulted? => rethrow                         LTS:312-313
L1  [UI]  navigation active? => Task.Delay(≤100)  continue                LTS:314-318
L2  [UI]  bounds = getBounds()                                            LTS:321
L3  [UI]  => CaptureFrameAsync ── Task.Run ──► [TP] Session.Capture       LTS:359-362, 1133-1158
                [TP] DDC lock; AcquireNextFrame(0 ms if pixels held);       DDC:80-141
                     CopySubresourceRegion; Map; FP16→BGRA convert;          DDC:206-269
                     QueryDisplayConfig (SDR white) every capture            DDC:127,138,503+
                [TP] SHA-256 of full frame; MeaningfullyDifferent vs        LTS:1142-1149
                     previous and vs lastScan (only when hashes differ)
          ◄── resume [UI]
          Overlaps: pending scan's OCR/LLM work in other processes; scan's [TP] consumer;
                    nothing else on [UI] (loop is parked).
L4  [UI]  navigation generation changed? continue                         LTS:368-369
L5  [UI]  retry-limit check (BitmapFromSnapshot + MeaningfullyDifferent)   LTS:372-378, 1908-1917
L6  [UI]  frameChanged / textChanged (RegionsMatch → FingerprintRegions,   LTS:379-409
          FrameRegionsMatch → BitmapFromSnapshot), per-region and
          full-frame MeaningfullyDifferent (smallChange)
L7  [UI]  navigation response wait: => Task.Delay(100) continue            LTS:410-423
L8  [UI]  display-fit refresh of shown captions:                          LTS:424-446
          => RefreshFrameFitsAsync → PrepareCaptionStylesAsync Task.Run [TP] (lock preparation)
          ◄ [UI] RenderPrepared; ConfirmRender
L9  [UI]  textChanged && reusable: Suspend (Hide)                          LTS:459-466
          => AnalyzeScrollAsync Task.Run [TP]: BitmapFromSnapshot, shift    LTS:480-481, 1160-1192
             estimate, region match, FingerprintRegions, ShiftOcrProofs, Snapshot, Fingerprint
          ◄ [UI] TryApplyScroll (+ overlay.RetainSizeCalibration)           LTS:486-500, 1231-1313
          Overlaps: pending scan; the loop does not capture meanwhile.
L10 [UI]  restore when quiet (≥2 quiet captures and ≥160 ms):             LTS:506, 512-603
          => AnalyzeScrollAsync(tryExactShift) [TP]
          ◄ [UI] PageReplaced (BitmapFromSnapshot + full-frame diff, threshold 1/10 of pixels) LTS:523-525, 1806-1807
             HasCompleteOcrProofs (ValidateOcrProofs)                      LTS:533, 1224-1229
          => RefreshFrameFitsAsync [TP] ◄ [UI] RenderPrepared(allowMissing) ConfirmRender
             TryWriteLiveEvidence("restored")                              LTS:569-581
          or: reject → _version++, Clear                                   LTS:542-554
L11 [UI]  boundsChanged/textChanged/scanDue: _version++;                   LTS:604-653
          pendingCancellation.Cancel() only for bounds/text change        LTS:613
L12 [UI]  pending completed? (polled, see 3.3)                            LTS:655-840
L13 [UI]  start scan if pending==null && processedVersion!=_version &&     LTS:842-868
          quietCapturedFrames>=2 && ≥160 ms since change: clone frame, call
          TranslateFrameAsync (runs synchronously on [UI] to its first await)
L14 [UI]  => Task.Delay(100)                                               LTS:883
```

### 3.2 Scan (`TranslateFrameAsync`, `LTS:1329-1743`)

```
S1  [UI]  set StageTrace sinks on OCR and translator; _status              LTS:1348-1350
S2  [UI]  scope = Scope.ScopeAsync → [UIA] Task.Factory.StartNew LongRunning   LTS:1353, RS:127-128
          (WaitAsync budget 400 ms)                                        RS:111, RS:133
S3  [UI]  knownRegions = ValidateOcrProofs(bitmap, reusable regions)       LTS:1355-1357
S4  [UI]  => await scope        (≤400 ms; OCR has not started yet)         LTS:1586
S5  [UI]  chromeBands: => Task.Run chromeEvidence.Resolve [TP] (only when no scope)  LTS:1590-1591
S6  [UI]  PumpProgressAsync(snapshots):                                    LTS:1595-1601
            consumer: Task.Run [TP] loop over snapshot reader              LTS:60, 1598-1600
            producer: on [UI] → Timed("ocr") → RecognizeTextFrameAsync     LTS:61, 1596-1597
                      OCR gate wait → request to [OCRp]                    OCR:268-269
          [OCRp] detection + recognition; progress callback (TP) → publish → channel TryWrite  LTS:46-49, OCR:1053
          [TP] consumer per newest snapshot (DropOldest): RecognizedProgressAsync   LTS:1530-1584
               ReadingScope.Keep(await scope)                              LTS:1532
               frame ??= => Task.Run Snapshot [TP]                         LTS:1534
               => captionPreparationGate
               => PrepareStyleEvidenceAsync [TP lock preparation]          LTS:1540
               => PrepareCaptionStylesAsync [TP lock preparation]          LTS:1541-1543
               GroupTitles                                                 LTS:1544
               => Dispatcher.InvokeAsync [UI]: merge progressive regions (throws if   LTS:1545-1579
                  count/geometry changed), FingerprintRegions + FingerprintOcrInputs on [UI],
                  recognized(TranslatedFrame) once, _status
               release gate
               => TranslateAvailableAsync(nonFinal) (see T1-T6)            LTS:1582-1583
          Overlaps: [OCRp] keeps recognizing while [TP] consumer prepares and [LLM] translates.
          ◄ resume [UI] only after BOTH producer and consumer finished       LTS:62
S7  [UI]  ReadingScope.Keep(final regions, await scope)                    LTS:1602
S8  [UI]  progressive count mismatch → Dispatcher clear passages            LTS:1605-1610
S9  [UI]  FingerprintOcrInputs(bitmap, regions)                            LTS:1615
S10 [UI]  stale? return null                                               LTS:1619
S11 [UI]  no readable text → Dispatcher: Clear + accepted(null); return     LTS:1621-1637
S12 [UI]  frame ??= => Task.Run Snapshot [TP]                              LTS:1638
S13 [UI]  => captionPreparationGate; => PrepareStyleEvidenceAsync [TP];     LTS:1639-1647
          => PrepareCaptionStylesAsync [TP]; release
S14 [UI]  GroupTitles; FingerprintOcrInputs again if grouped              LTS:1648-1653
S15 [UI]  ja + AutoStyling: => Timed("lettering-recovery") RecoverLetteringAsync   LTS:1654-1676
          (OCR gate → [OCRp]); if changed: drop passages, => PrepareRecoveredStyleEvidenceAsync [TP],
          => PrepareCaptionStylesAsync [TP], GroupTitles
S16 [UI]  reuse: => Dispatcher.InvokeAsync RetainSizeCalibration           LTS:1677-1681
S17 [UI]  non-progressive mode: => Dispatcher.InvokeAsync RenderPrepared   LTS:1682-1698
          provisional masks ("" or "…")
S18 [UI]  progress frame not yet published: => Dispatcher.InvokeAsync recognized(...)  LTS:1699-1711
S19 [UI]  => TranslateAvailableAsync(final)                                LTS:1712-1715
T1          first use: => translatorReady.WaitAsync                       LTS:1455-1460
T2          PumpProgressAsync(arrivals):                                   LTS:1464-1525
              producer [caller ctx]: TranslatePassagesAsync → batches sequential   LTC:108-143
                 each batch: _gate → stdin request → [LLM]; replies staged    LT:70-125, LTC:200-215
                 staged callback (TP, ConfigureAwait(false)) → publish → channel   LTC:132-139, 210-213
              consumer Task.Run [TP]:
T3            wait until ≥100 ms since last provisional render             LTS:1473-1477
T4            => captionPreparationGate; drain all arrivals; ThaiPassageDistribution.Lobes   LTS:1478-1488
T5            => Dispatcher.InvokeAsync [UI]: merge into canonicalPassages, translations[]  LTS:1489-1499
T6            => PrepareCaptionStylesAsync [TP lock]; => RefreshDisplayFitsAsync loop  LTS:1502-1509
T7            => Dispatcher.InvokeAsync [UI]: _status, recognized(...), RenderProgress  LTS:1510-1521
                 RenderProgress: RenderPrepared(reveal) + ConfirmRender, accepted(...),   LTS:1399-1442
                 FingerprintRegions + FingerprintOcrInputs on [UI], TryWriteLiveEvidence("progressive")
                 (RenderPrepared may schedule a deferred preparation, see R1)
              release gate
            Overlaps: [LLM] generates later passages while T3-T7 handle earlier ones.
T8          final pass: => Dispatcher.InvokeAsync RenderProgress(force)    LTS:1526-1527
S20 [UI]  stale? return null                                               LTS:1716
S21 [UI]  Inpainting enabled:                                              LTS:1718-1734
          => Dispatcher.InvokeAsync UnusedInpainting [UI]                  LTS:1721, SO:833-875
          Stage("inpainting-gate")                                         LTS:1722
          => Timed("inpainting") InpaintFrameAsync (OCR gate → [OCRp], 8 s deadline)  LTS:1723, OCR:204-254, OCR:59
          => captionPreparationGate; => PrepareCaptionStylesAsync [TP]; release      LTS:1725-1732
S22 [UI]  => MapPreparedEmphasisAsync: per passage, sequential translator   LTS:1735-1737, 76-142
          requests (_gate → [LLM]) for accent spans
S23 [UI]  Stage("frame-ready"); return TranslatedFrame                     LTS:1738-1742
```

### 3.3 Result acceptance (`RunAsync`, `LTS:655-840`)

```
A0  The scan's completion is not awaited by a continuation; the loop sees it at L12 on its next
    iteration, i.e. after up to one capture + up to Task.Delay(100).          LTS:655, 883 (INFERRED)
A1  [UI] await pending (already complete); OutputLimit / cancel handling       LTS:657-677
A2  [UI] RegionsMatch(current bitmap, result fingerprints)                     LTS:678-679
A3  [UI] mismatch: => AnalyzeScrollAsync(checkEquivalent) [TP] ◄ [UI] TryApplyScroll   LTS:686-702
A4  [UI] => RefreshFrameFitsAsync [TP] ◄ [UI]                                  LTS:703-710
A5  [UI] captions unchanged? => UnderlyingVisualPixelsMatchAsync              LTS:714-721, SO:597-615
A6  [UI] RenderPrepared(reveal:true) + ConfirmRender; RetainPlacedCaptions;    LTS:737-777
         TryWriteLiveEvidence("complete"/"verified-partial"); _status
A7  [UI] mismatch retry: render anyway, _version++ (≤2 retries) else retry-limit freeze  LTS:797-839
```

### 3.4 Overlay deferred re-render (`SO:1828-1842`)

```
R1  [UI] RenderPrepared: if prepared targets differ or PendingInpaint → PrepareCaptionStylesAsync Task.Run [TP]
R2  [TP] ContinueWith (TaskScheduler.Default) → Dispatcher.BeginInvoke [UI]
R3  [UI] if renderGeneration unchanged: FinishDeferredRender(RenderPrepared(..., task.Result)) → ConfirmRender or RestorePrevious
    Overlaps: everything; it competes for lock(preparation) and the UI thread.   SO:922-924 (INFERRED)
```

### 3.5 Overlap summary per edge

| Edge | Overlaps in time with | Serialized against |
|---|---|---|
| L3 capture | scan OCR/LLM/[TP] work | other loop steps (loop awaits it) |
| L6, L10 pixel checks | [OCRp], [LLM], [TP] consumer | every [UI] step of the scan (same thread) |
| L8/A4 refits, R1 | scan [TP] preparation only if the lock is free | `lock(preparation)` |
| S2-S4 UIA scope | nothing in this scan (OCR waits for it) | OCR start |
| S6 OCR ‖ progress consumer ‖ progressive translation | each other (progressive mode only) | final phase S7+ waits for consumer drain |
| S13-S15 final preparation, lettering recovery | nothing in this scan | translation start S19 |
| T2 LLM ‖ T3-T7 render of earlier arrivals | each other | next batch waits for previous batch (`LTC:130-139`) |
| S21 inpainting | deferred re-renders, loop | waits for all translation (S19) |
| S22 emphasis | loop | waits for inpainting (S21); `_gate` on translator |
| A0-A6 acceptance | [OCRp]/[LLM] idle for this session (no new scan until accepted) | next scan start (L13 requires `pending is null`) |

## 4. Waits that are not data dependencies (overlap candidates)

1. **OCR start waits for UIA scope** (`LTS:1586` before `LTS:1595`). The scope is a request field (`OCR:717-719`) and is re-applied after OCR anyway (`LTS:1602`). Real dependency: the worker uses the scope inside its request. Cost: up to 400 ms (`RS:111`). INFERRED. Whether the worker needs the scope before detection (or could crop after) is M2's question.
2. **Final phase waits for the progressive consumer to drain** (`LTS:62` inside `PumpProgressAsync`, and `RecognizedProgressAsync` awaits `TranslateAvailableAsync` for each snapshot, `LTS:1582-1583`). After the OCR producer finishes, style evidence of the final regions (S13), lettering recovery on the OCR worker (S15) and inpainting cannot start until the last snapshot's translations have arrived. Lettering recovery and inpainting do not consume those translations. INFERRED from `LTS:1595-1601`, `LTS:1656`, `LTS:1723`.
3. **Lettering recovery waits for final caption preparation** (`LTS:1654-1656` after `LTS:1639-1647`). Real dependency: it needs `preparedCaptions.Evidence` (roles, footprints) (`OCR:117-122`). It does not need translations. MEASURED dependency, so not a candidate by itself, but it runs serialized before the final translation (S19) even for passages it does not touch. Only changed indices drop their passages (`LTS:1659-1662`). INFERRED: translation of untouched passages could start before recovery.
4. **Inpainting waits for all translation** (`LTS:1715` before `LTS:1718`). Comment: "Complete captions already use the Fast cover while optional reconstruction runs." (`LTS:1720`). Real dependencies: `InpaintFrameAsync` needs regions and cover parts (`OCR:168-172`); the `unused` set reads overlay state from rendered captions (`SO:838-863`: `captionSources`, `captionPassages`, `Outcomes`, `sourceCoverCache`, prepared `Profiles`/`Hierarchies`). So the skip optimisation needs a render of the page; the patch itself does not need Thai text. INFERRED. The OCR worker sits idle during translation in the non-progressive path, and the LLM sits idle during inpainting. INFERRED from S19 → S21 order.
5. **Emphasis mapping waits for inpainting** (`LTS:1735` after `LTS:1718-1734`). It reads `prepared.Evidence/Profiles/Hierarchies/Targets` and passage translations (`LTS:79-83`). Whether the post-inpaint preparation changes any of those fields is not determined here (M4). It is a translator call and could overlap with the OCR worker's inpainting. INFERRED.
6. **Final render waits for emphasis** (`LTS:1735-1742`; render at `LTS:742`). Captions are already shown progressively (T7), so the reader-visible effect is a delayed final pass, not a delayed first caption. INFERRED.
7. **Result is polled, not continued** (A0): the loop sees a finished scan only after its current capture and `Task.Delay(100)` (`LTS:655`, `LTS:883`). Up to about 100 ms plus capture time per page. INFERRED.
8. **Next scan cannot start until the previous result is accepted** (`LTS:842` needs `pending is null`, which happens in `EndPending` at `LTS:677`). Pre-scan work for a new page (capture, scope, OCR) cannot overlap the previous page's inpainting/emphasis tail. INFERRED.
9. **Arrival batching delay** (`LTS:1473-1477`): each batch waits until 100 ms after the last provisional render. Comment: "Batch within the render cadence instead of dropping its last arrival until another reply comes." Habit/UX pacing, not data. MEASURED.
10. **Translation batches are sequential** (`LTC:130-139`): batch N+1 is submitted only after batch N fully completes (`LTC:217`). With one group and chunk size `CanonicalPendingLimit/4`, pages with more passages than one chunk wait. INFERRED (constant value not read).
11. **Scan start needs two quiet captures and 160 ms** (`LTS:842-843`, `LTS:457`): at least two loop iterations (each ≥100 ms delay plus capture) after the last change. Design choice for motion, not data. INFERRED.
12. **First OCR of a session queues behind the OCR warm-up** (`LTS:189`, `OCR:469`), and the first translation waits for the translator warm-up (`LTS:1457`) although `LocalWindow` already warmed both before Start (`LW:204-205`). The second warm-up is likely cheap. GUESS on its cost.
13. **New translation request waits for the previous page's canceled reply to drain** (`LT:76-81`). After a page change cancels a scan (`LTS:613`), the next page's first translation queues behind the old in-flight batch's remaining output. INFERRED; M3 owns the worker side.

## 5. Shared resources

- **UI thread.** Loop logic and pixel checks, every scan continuation, every render, trace writes (`LTS:257-268` does `File.Exists` ×1-2 and `File.AppendAllText` on the UI thread per event), live evidence `RenderTargetBitmap` of the whole virtual desktop (`LTS:960-962`, only when request files exist). MEASURED. Stage events from OCR/translator threads hop to the UI thread via `BeginInvoke` (`LTS:257-259`). MEASURED.
- **GPU.** One device for the OCR worker (detector, recognizer, LaMa) and the translator's llama-server; no C# arbitration between the two processes. INFERRED from separate gates (`OCR:32`, `LT:21`). The DXGI capture uses its own D3D11 device and a CPU-side FP16 conversion (`DDC:237-269`). MEASURED.
- **OCR worker process**: one request at a time through `recognitionGate` covering OCR, lettering recovery, inpainting and warm-up. MEASURED (`OCR:144`, `OCR:205`, `OCR:269`, `OCR:469`).
- **Translator worker process**: one request at a time through `_gate`; page batches and emphasis span requests share it. MEASURED (`LT:70`, `LTS:89-91`, `LTS:131-133`).
- **Overlay preparation state** `stylePreparation` (frame pixels copy, evidence cache) locked per call (`SO:890-907`, `SO:919-924`); replaced on `Clear` (`SO:468`). MEASURED.
- **Overlay render state**: canvas, `Outcomes`, caches cleared on `Clear` (`SO:448-469`) and on `RestorePrevious` (`SO:704-706`). MEASURED.
- **Static `InpaintedArt` cache**: cleared at session start (`LTS:182`). Comment: "Art rebuilt in an earlier session belongs to that session's options and pages." MEASURED. Filled during `PrepareCaptionStylesAsync` (`SO:930`). MEASURED.
- **Translator canonical cache**: reused passages are returned before any request (`LTC:116-127`, `LTC:179-184`); the final-pass retranslation after a region-count change relies on it. Comment `LTS:1603-1604`: "...so the final regions are translated afresh (the translator's cache makes repeats cheap)." MEASURED.
- **Frames in memory per scan**: clone for the scan (`LTS:853`), clone of the prior scan (`LTS:850`), frozen `BitmapSource` snapshot (`LTS:1534`/`LTS:1638`), overlay BGRA copy (`SO:901`), plus `previousFrame`. INFERRED.
- **Files**: `.cache/live-qa` under the repo root (`LW:320`): `flicker-trace-*.jsonl`, `suspend-*.png`, `<id>.source/.layer/.rendered.png`, `<id>.json`, `progress-layers.jsonl`; trigger files `trace-request`, `progress-request`, `request`. MEASURED (`LTS:251-252`, `LTS:265-266`, `LTS:472-474`, `LTS:937-939`, `LTS:1082-1090`, `LTS:1110`).
- **UIA**: one cross-process read at a time (`RS:126`). MEASURED.
- **Raw input**: `NavigationInputObserver` hooks the controls window's `HwndSource` with `RIDEV_INPUTSINK` (`NIO:58-67`); `Navigation` event fires on the UI thread from `WndProc` (`NIO:89-116`, `NIO:194-199`). MEASURED (UI thread INFERRED from `HwndSource` hook).

## 6. Cancellation and staleness

Counters and tokens:

| Mechanism | Bumped / triggered at | Checked at | Cite |
|---|---|---|---|
| `_version` (int, written on UI only) | navigation input (`LTS:296`), target lost (`LTS:329`), retry-limit change (`LTS:377`), restore rejected (`LTS:549`), any bounds/text change or scanDue (`LTS:611`), mismatch retry (`LTS:822`), session end (`LTS:891`) | scan checkpoints `LTS:1401`, `1434`, `1447`, `1458`, `1491`, `1500`, `1508`, `1512`, `1533`, `1547`, `1619`, `1679`, `1686`, `1703`, `1716`, `1724`, `1733`; loop `LTS:678`, `686`, `703-711`, `722`, `797`; evidence `LTS:940`, `954`, `964`, `1000` | MEASURED. The thread-pool reads of `_version` are plain field reads (no `Volatile`). MEASURED (`LTS:151`). |
| `processedVersion` | set when a scan starts | prevents re-scanning the same version (`LTS:842`); output-limit attribution (`LTS:662`) | MEASURED |
| `pendingCancellation` (linked to session token) | `Cancel()` on bounds/text change (`LTS:613`), target lost (`LTS:326`), session end (`LTS:894`) | OCR, translator, preparation tokens via `token` param (`LTS:858-859`) | MEASURED. **Not** cancelled on navigation input (`LTS:288-303`) or on `scanDue` rescans (`LTS:613` condition). MEASURED. Comment `LTS:612`: "Stop obsolete page preparation/queuing; dispatched worker replies drain without a reload." |
| `PumpProgressAsync.stopped` | consumer/producer failure | both sides (`LTS:34-41`) | MEASURED |
| Navigation `Generation` (Interlocked) + `IsActive` (450 ms quiet) | each scoped wheel/click/drag/navigation key (`NIO:194-199`, `NIO:33`) | loop after each await: `LTS:368-369`, `483-485`, `526-528`, `561-563`, `692-694`, `707-709`, `723-726` | MEASURED |
| `navigationResponseDeadline` 4 s | navigation start (`LTS:291`) | `LTS:410-423`. Comment: "Input can precede the source application's page turn by several seconds." | MEASURED |
| `scrollRevision` | applied shifts (`LTS:491`, `LTS:535`) | `recognized` and `provisionalCurrent` callbacks ignore a scan started before a shift (`LTS:861-866`) | MEASURED |
| `provisionalCurrent(frame)` | - | RenderProgress refuses unless `recognizedFrame` is this scan's frame and captions are not suppressed (`LTS:864-866`, `LTS:1402`) | MEASURED |
| Overlay `renderGeneration` | each `RenderPrepared`, `Clear`, `RestorePrevious` (`SO:1810`, `SO:451`, `SO:697`) | deferred re-render dropped if moved (`SO:1837`) | MEASURED |
| `DisplayFitsCurrent` (DPI) | DPI change (`SO:413-417`) | many renders refuse or refit (`LTS:425`, `LTS:1402`, `LTS:1512`, `LTS:1687`) | MEASURED |
| Fingerprint match | - | result accepted only if region pixels still match (`LTS:678-679`), else scroll-align or retry ≤2 then freeze (`LTS:820-838`) | MEASURED |
| `captionFrameHashes` | accepted frames (≤8) | blinking UI must not trigger full rescans (`LTS:193-195`, `LTS:509`) | MEASURED |

Behaviour on a newer page:
- Pixel/text change: overlay cleared or suspended (`LTS:635-651`), `_version++`, pending cancelled (`LTS:613`). The scan exits at its next checkpoint or by `OperationCanceledException`, which the loop swallows when the session token is alive (`LTS:659`). MEASURED.
- Navigation input: `_version++`, overlay suspended, `motionTranslation` kept for restore (`LTS:296-302`); the in-flight scan is not cancelled and keeps the OCR/LLM workers busy until its next `_version` checkpoint. INFERRED from `LTS:288-303` (no cancel) and the checkpoint list.
- In-flight worker work after cancellation: the translator drains abandoned replies (`LT:75-81`); canceled canonical work with no waiters cancels its batch (`LTC:223-231`). MEASURED. OCR side: M2.

## 7. Failure modes

| Failure | Raised at | Handling | Reader sees | Recorded |
|---|---|---|---|---|
| Translator or layout warm-up faults | `LTS:312-313` | rethrown, session ends | `status.Text = error.Message` (`LW:330`), overlay cleared (`LW:333`, `LTS:892`) | status only. MEASURED |
| Any non-cancel, non-OutputLimit exception from the scan (OCR worker error, translator error, invalid reply, `InvalidOperationException` from progressive geometry change `LTS:1556`/`LTS:1560`, inflight budget `LTC:174-175`) | `await pending` `LTS:658` has no general catch | propagates out of `RunAsync`; session ends; workers disposed in `finally` (`LTS:886-922`) | status shows message (`LW:330`); all captions cleared | status only; trace event `clear-session-ended` if tracing (`LTS:893`). INFERRED from catch list `LTS:659-660`. Comment `LTC:216`: "The whole request must still finish and validate; a late failure ends the session as before." Whether `LTS:1556` is reachable: GUESS (depends on OCR progress contract, M2) |
| Translator process error | `LT:134-139` | `StopWorker()` then rethrow | as above (session ends) | none beyond status. MEASURED |
| `OutputLimitException` | from scan | page frozen until source changes; overlay cleared (`LTS:660-676`) | status `error.Message + " Watching for source changes."` | trace `translation-output-limit`. MEASURED |
| Inpainting deadline (8 s) or worker error | `OCR:238-250` | parts marked `PatchState.Missing`; worker stopped on error (`OCR:248`) | page keeps Fast cover; comment `OCR:247`: "Optional art failure must retain the already translated page and its fitted cover." | in region cleaning/patch state (exported in evidence `LTS:1031`). MEASURED |
| `SubtitleLayoutException` (progressive) | `LTS:1432-1439` | `RestorePrevious` | previous captions | trace `rollback-progressive-layout-failed`. MEASURED |
| `SubtitleLayoutException` (final, restore, refit, provisional) | `LTS:778-795`, `LTS:582-601`, `LTS:445`, `LTS:816`, `LTS:1696` | rollback to verified layer or clear; provisional is ignored | status with `error.Message` | trace events. MEASURED |
| Deferred re-render failure | `SO:730-735` | `RestorePrevious` | previous captions | none. MEASURED. Preparation fault: `Trace.TraceError` (`SO:1834`). MEASURED |
| Result pixels changed during processing | `LTS:797-838` | show anyway, retry ≤2, then freeze | status "retry limit reached..." | trace. MEASURED |
| Accent translation failure | `LTS:94`, `LTS:136` | `Trace.TraceWarning`, mapping marked unavailable | captions without emphasis | `AccentMappingResult` reason in evidence. MEASURED |
| DXGI capture failure (expected kinds) | `SC:43-46`, `SC:60-63` | fall back to GDI `CopyFromScreen`, retry native after 10 s | nothing | none. MEASURED |
| DXGI first frame timeout 250 ms | `DDC:124-125` | treated as expected → GDI fallback | nothing | none. INFERRED (`SC:110` lists `TimeoutException`) |
| Other capture exception | `LTS:1140` | propagates through `await CaptureFrameAsync` → session ends | status message | none. INFERRED |
| Target window not visible | `LTS:322-354` | clear, wait | status "Waiting for the selected window to be visible…" | trace. MEASURED |
| UIA slow/failed | `RS:136-139` | null scope (whole capture) | nothing | none. MEASURED |
| Raw input registration failure | `NIO:69-77` | observer silently inactive; pixel comparison only | nothing | none. MEASURED |
| No text / unreadable | `LTS:1621-1637` | clear | status "No text detected…"/"…try zooming in." | trace. MEASURED |
| OCR worker did not confirm release at shutdown | `LTS:925-929`, `LTS:918` | status text | status | none. MEASURED |
| Model preparation error | `LW:209-216` | stored; surfaced at Start (`LW:305`) | status | none. MEASURED |
| Evidence write failure | `LTS:1092`, `LTS:1095-1099`, `LTS:1119` | `Debug.WriteLine` | nothing | debug output only. MEASURED |

## 8. Logging and telemetry today

| Sink | Format | Enabled when | Correlation | Cite |
|---|---|---|---|---|
| Status line (`TextBlock`) | free text, latest only | always | none | `LW:319`, many `_status(...)`. MEASURED |
| `flicker-trace-<utc>.jsonl` | one JSON object per line: `tag="DEBUG-flicker-1012"`, `utc`, `tickMs`, `sequence`, `reason`, `version`, `processedVersion`, navigation fields, change flags, counts, `detail` | diagnostics dir set (always in the app, `LW:320`) **and** file `trace-request` or `progress-request` exists; capped at 512 events unless `progress-request` | `version` (page generation) on every line; pipeline events carry `detail.version`, `utc`, `elapsedMs` | `LTS:249-287`. Comment `LTS:249`: "DEBUG-flicker-1012: temporary, opt-in transition trace; no text/images or per-frame writes." MEASURED |
| Pipeline stage events inside the same trace | `reason = "pipeline-" + stage`; stages from LTS: `ocr-start/-end`, `style-evidence-*`, `preparation-*`, `lettering-recovery-*`, `inpainting-*`, `passage-batch`, `render`, `inpainting-gate`, `frame-ready`; from OCR sink: `{requestId, kind, startedUtc, elapsedMs, detail}` with `enqueued` first; from translator: `translation-request-enqueued/-dispatched/-complete/-canceled` with `requestId` | same as above | scan `version` + per-worker `requestId` (separate counters `OCR:66`, `LT:68`); no shared page id across OCR and translator beyond the wrapping `version` | `LTS:1339-1349`, `OCR:62-73`, `LT:67-69`, `LT:95-97`, `LT:113-114`, `LT:129-130`. MEASURED |
| `suspend-NNN-current/previous.png` | frame pairs, ≤6 pairs | `trace-request` | trace `sequence` | `LTS:467-475`. MEASURED |
| Full evidence `<id>.json` + `.source/.layer/.rendered.png` | `schemaVersion=1`, `acceptedGeneration`, `sourceGeneration`, regions with outcomes, captions, styling, passages, assembly version | `request` file exists; one-shot (request deleted after write `LTS:1088`) | `id` = utc + 8 hex; generation numbers | `LTS:931-1094`. MEASURED |
| `progress-layers.jsonl` + `<id>.layer.png` | `{id, phase, utc, tickMs, generation, revealMs, staggerMs, newCaptions, captureBounds, virtualScreen, layerBounds}` | `progress-request` exists | `generation` | `LTS:969-987`, `LTS:1108-1121`. MEASURED |
| `Trace.TraceWarning/TraceError` | .NET trace listeners | always called; destination depends on listener config (not set in these files) | none | `LTS:94`, `LTS:136`, `SO:1834`. MEASURED (listener setup not found in slice files) |
| `Debug.WriteLine` | debug output | debug builds/attached debugger | none | `LTS:1092`, `LTS:1098`, `LTS:1119`. MEASURED |
| `TranslatedFrame` timings | `CaptureMs`, `OcrMs`, `TranslationMs` shown in status | always | per frame | `LTS:763-776`. MEASURED |

No global exception handler or persistent app log is set up in the slice files. MEASURED for these files only; app-wide check belongs to M5.

## 9. Quality-critical ordering

Orderings that change output:
1. **Style evidence + preparation before title grouping, grouping before translation.** `GroupTitles` needs `preparedCaptions.Evidence` (`LTS:1389-1390`) and changes `PassageId`s, which changes what is translated as one passage (`LTS:1392-1395`). Non-final passes translate only `TitleLettering.TranslationCandidates` (`LTS:1448-1449`). MEASURED.
2. **Lettering recovery before translating the recovered regions.** Changed regions drop their passages and translations (`LTS:1659-1662`) so they are retranslated in the final pass. MEASURED.
3. **Final OCR list replaces progressive indices.** If the count changed, all progressive passages are cleared and retranslated (`LTS:1603-1610`). MEASURED.
4. **Retained passages passed into translation.** `retained` = this scan's passages + reusable frame's passages (`LTS:1461`) so reuse binds identical passages (`LTC:112-127`). MEASURED. What context a passage needs from others: M3.
5. **Merging arrivals into `canonicalPassages` happens only on the UI thread** (`LTS:1489-1499`); a newer passage overlapping region indices replaces the old one (`LTS:1494`). Single-writer by habit for thread safety; the replace rule changes output if reordered. INFERRED.
6. **`captionPreparationGate` keeps `preparedCaptions` last-writer consistent**: preparation for progress snapshots, arrival batches and the final phase run one at a time so a stale preparation cannot overwrite a newer one. INFERRED from `LTS:1478-1523`, `LTS:1537-1581`, `LTS:1639-1647`, `LTS:1725-1732`.
7. **Inpainting before the final preparation.** The final `PrepareCaptionStylesAsync` uses the patched regions (`LTS:1728-1730`); patches feed cover and style (InpaintedArt, `SO:930`). MEASURED.
8. **Emphasis mapping after final targets.** It projects spans onto `prepared.Targets` (`LTS:101-107`) and is kept across refits only when targets are equal (`LTS:229-230`). MEASURED.
9. **Restore needs complete OCR proofs and no page replacement** (`LTS:529-533`); scroll shift moves every geometric field consistently (`LTS:1249-1309`). MEASURED.
10. **Result acceptance requires matching pixels** (`LTS:678-702`). MEASURED.

Orderings that exist by habit (or for UX pacing), not output:
- 100 ms render cadence for arrivals (`LTS:1473-1477`). MEASURED.
- Loop `Task.Delay(100)` and polling of `pending` (`LTS:883`, `LTS:655`). MEASURED.
- Sequential translation batches (`LTC:130-139`). INFERRED (cache and staging do not require it).
- Inpainting after translation (`LTS:1715-1718`) except for the `unused` skip set, which reads rendered overlay state. INFERRED.
- Emphasis after inpainting (`LTS:1735`). INFERRED (see section 4, item 5; not proven).
- UIA scope before OCR start (`LTS:1586`). INFERRED (scope is a request field; post-filter exists at `LTS:1602`).

## 10. What blocks overlap here

1. **The UI thread carries the pipeline.** All scan continuations and the loop's pixel checks resume on the dispatcher (section 0), sharing it with renders and trace file I/O. Any new overlap of stages still funnels through this one thread unless the scan is moved off the dispatcher context.
2. **One scan at a time, polled.** `pending is null` (`LTS:842`) plus polling (`LTS:655`, `LTS:883`) means page N+1 cannot start capture-to-OCR while page N's tail (inpainting, emphasis, final render) runs.
3. **Strict stage order inside a scan**: scope → OCR → (progress consumer drain) → preparation → lettering recovery → all translation → inpainting → re-preparation → emphasis → return (`LTS:1586-1742`). Only OCR‖translation (progressive mode) and LLM‖render (arrivals) overlap.
4. **Single-request gates on both workers** (`OCR:32`, `LT:21`) and one global `lock(preparation)` (`SO:894`, `SO:924`): lettering recovery, inpainting and OCR cannot overlap each other; emphasis requests queue behind page batches.
5. **Navigation does not cancel the in-flight scan** (`LTS:288-303`), and canceled translator replies must drain (`LT:75-81`), so stale work occupies the workers after a page turn.
6. **Errors end the session.** Any unexpected exception in the scan propagates out of `RunAsync` (`LTS:658-660`), so a speculative or overlapped stage that fails would currently stop reading entirely.
7. **Telemetry is opt-in and UI-bound.** Stage events exist only when a trigger file is present and are written synchronously on the UI thread (`LTS:257-268`); there is no always-on page id spanning capture → OCR → translation → render outside `version`.

## Not determined in this slice

- Value of `CanonicalPendingLimit` and llama-server slot count (M3).
- Whether the OCR worker needs `readingScope` before detection, how progress snapshots are produced, and whether a progressive snapshot can change region count or geometry (which would hit `LTS:1556`) (M2).
- Whether the post-inpaint preparation changes `Targets`, `Evidence`, `Profiles` or `Hierarchies` (decides whether emphasis can run in parallel with inpainting) (M4).
- Where the 536 ms before `inpainting-gate` goes: in this code it covers the final `RenderProgress` hop (`LTS:1527`) plus the `UnusedInpainting` dispatcher hop and its body (`LTS:1721`, `SO:833-875`), including UI-queue wait. Split not measured here. INFERRED.
- Real durations of UI-thread pixel checks at 4K. Not measured; no timer wraps them except `CaptureMs` (`LTS:1136-1144`, which stops before the comparisons).
- `.NET` trace listener configuration (app-wide; M5).
