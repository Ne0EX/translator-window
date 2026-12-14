# M2 map: OCR and cleaning side

Checkout read: `D:\Codingspace\translater-window\.cache\implement-spec\qa\latte-tune-20261123\wt-v24-split`, branch `v24-split`, HEAD `b1fea0d502eb29ec5b0ab85d28070bc707d3416e`.
Read in full: `src/Translumo/Local/SpatialOcr.cs`, `InpaintedArt.cs`, `OwnershipMask.cs`, `ChildProcessJob.cs`, `local-ocr/cleaning.py`; `TextRegion.cs` lines 180-409 (types); `local-ocr/worker.py` lines 1-270, 620-640, 938-1125, 1404-1420, 2970-3741 (model maths skimmed by grep only). Outside the slice, read only to answer the assignment's questions: `LiveTranslationSession.cs` 25-64, 1330-1377, 1560-1743, 885-929; `tests/replay/Program.Reconstruction.cs`, `Program.RenderComplete.cs`, `Program.cs` 1985-2110, `Program.CleaningReplay.cs` 95-130, `Program.ProcessingMeasurement.cs` 69-76; `SubtitleOverlay.cs` 825-905; `local-ocr/manga_recognizer.py` 40-86; `local-ocr/inpainter.py` 118-159.
All paths below are relative to the checkout. "SO" = `src/Translumo/Local/SpatialOcr.cs`, "W" = `local-ocr/worker.py`, "LTS" = `src/Translumo/Local/LiveTranslationSession.cs`.

## 1. Units of work

### 1.1 C# entry points on `SpatialOcr` (one instance per session; owns one Python worker)

| Entry | In | Out | Worker request kind | Cite |
|---|---|---|---|---|
| `WarmAsync` | none (64x64 white bitmap) | nothing | `warm` (ja) | SO:463-475 MEASURED |
| `RecognizeTextFrameAsync` (the live path) | `Bitmap`, language, `knownRegions`, optional progress callback, reading scope, chrome bands | `(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)` | OCR, `deferInpainting: true` | SO:108-112 MEASURED; called at LTS:1596 MEASURED |
| `RecognizeFrameAsync` / `RecognizeFrameProgressiveAsync` / `RecognizeAsync` / `RecognizeProgressiveAsync` | same | same; for Japanese they call OCR deferred then `InpaintFrameAsync` back to back | OCR then inpaint-only | SO:78-106 MEASURED |
| `RecoverLetteringAsync` | regions + `SourceStyleEvidence?[]` from the overlay | regions with recovered title text/geometry, re-classified | `lettering` (at most 16 regions; returns unchanged if 0 or >16 eligible) | SO:114-162 MEASURED; called at LTS:1656 MEASURED |
| `InpaintFrameAsync` | `Bitmap`, regions, optional `unused` set (indices the renderer covered itself) | regions with `CoverPart.Patch` set to `Delivered(ArtKey)` / `Missing(reason)` / `NotNeeded` | `inpaintOnly` | SO:164-261 MEASURED; called at LTS:1723 MEASURED |
| `DisposeAsync` / `Dispose` | none | `WorkerShutdown` record | `unload` / kill | SO:1418-1508 MEASURED |

Non-Japanese or vertical languages without `-comic` go to Windows OCR or Tesseract in-process, not the worker (SO:385-389) MEASURED.

### 1.2 Data shapes

- `TextRegion` (immutable `record`): text, bounds, passage id/order/count, completeness and membership evidence, `SourceAssociationId`, `SourceEvidenceBounds`; init-only `TitleSubstitution`, `TitleUnreadable`, `RecognitionScore`, `AccentLines`, `ScriptEvidence`, `VerifiedPassageContext`, `StripOnly`, `Cover`, `Ownership`, `StyleSupport`, `OwnershipReason`, `Disposition` (TextRegion.cs:218-244) MEASURED. `ContentRevision` hashes text and passage fields but not `Cover` ("a patch arriving never retranslates", TextRegion.cs:235-257) MEASURED.
- `RegionCover(IReadOnlyList<CoverPart>)`; `CoverPart(Core, Lettering, PatchState Patch, CleaningMaskRef, CleaningInfo)`; boxes relative to the region origin (TextRegion.cs:191-216) MEASURED.
- `PatchState` = `NotNeeded | Pending | Delivered(ArtKey) | Missing(PatchFailure, Detail)`; `Pending` exists only during progress (TextRegion.cs:180-189) MEASURED. `PatchFailure` = Disabled, WeightsMissing, LoadFailed, NotProduced, InferenceFailed, Rejected, ArtUnavailable, DeadlineExceeded (TextRegion.cs:16) MEASURED.
- `OwnershipMask`: label plane (bytes 0..5), bounds, scale, kind `glyph|ink`, SHA-256 hash; labels can be dropped with `TakeLabels()` (OwnershipMask.cs:14-47) MEASURED. Per-region cap 262,144 px, per-frame budget 1,048,576 px (OwnershipMask.cs:16-17) MEASURED.
- `ComicRequest(Payload, MemoryMappedFile)` and `ComicReply(FinalLine, CallbackError, Ownership[], StyleSupport[], remaining mask budgets)` (SO:1510-1516) MEASURED.
- Worker side: plain dicts per region (`x,y,width,height,text,vertical,passageId,...,needsPatch,letteringBounds,ownership,styleSupport,inpaint,patchMissing,cleaning,cleaningMaskRef`) (W:3000-3006, 3189, 3279-3284, 3329-3330) MEASURED. `cleaning.Plan` dataclass (box, context, hole, alpha, kind, tiles, fallback, ..., mask_sha256) (cleaning.py:108-121) MEASURED.

### 1.3 Lifetimes

- Frame pixels: copied per request into a new named `MemoryMappedFile` `Local\TranslumoOcr-<guid>` (SO:666-684) MEASURED; the reply reader owns and disposes it when the reply is drained (SO:553, 862) MEASURED. The worker maps it read-only, converts to a new BGR array and closes the map (W:963-965) MEASURED. So the worker keeps no frame between requests and the inpaint request re-sends the whole frame INFERRED (from SO:666 being in every `EncodeLetteringRequest` and W:941-965).
- `InpaintedArt.Patches`: process-static, session lifetime, capacity 512 entries / 128 MiB, clears ALL on overflow (InpaintedArt.cs:25-29, 132-140) MEASURED; cleared at session start (LTS:182) MEASURED. Per-frame proof table `Prepared` is a `ConditionalWeakTable<BitmapSource,...>` (InpaintedArt.cs:42) MEASURED.
- `scriptCache` (C#): keyed by crop SHA-256 + size, clear-all at `SourceStyleCache.MaxEntries` (SO:28, 324-325, 361-362) MEASURED.
- Worker caches (all live on the long-lived `Detector`/`Inpainting` objects, i.e. worker-process lifetime): ownership cache (128 entries or FRAME_PIXELS, clear-all; W:3021-3023, 3130-3131) MEASURED; verified title cache (128, FIFO; W:3452-3454, 3650-3651) MEASURED; inpaint patch cache (512 entries or 64 MiB encoded, clear-all; cleared on unload; W:3264-3266, 3338) MEASURED; `MaskCache` LRU (128 entries, 1 M px, 8 M chars; cleaning.py:221-252) MEASURED.
- `Detector` also keeps per-request state on itself: `frame_segmentation`, `segmentation_span`, `last_blocks`, `strip_scope` (W:147-151, 213, 220) MEASURED; `attach_ownership` reads `frame_segmentation` from the last `detect` (W:3085-3088) MEASURED.

### 1.4 Steps inside one OCR request (worker, `process_image`, W:3435-3657)

1. Decode mapped frame (W:3704, 941-965) MEASURED.
2. `detector.detect` (ONNX comic-text-detector; one pass or full frame + 2048-px strips; refine, outline, narrow-container recovery) (W:143-196) MEASURED.
3. Japanese: `sibling_boxes` (if ownership), `split_chart_regions`, `visual_regions`, `reconcile_lettering_owners`, `part_shared_bands` (W:3498-3505) MEASURED; strip filtering and `annotate_source_evidence` (W:3506-3510) MEASURED.
4. Merge `known` regions from C# and cached verified titles (`reconcile_known_regions`), validate passages, `classify_patch_need` (W:3515-3528) MEASURED.
5. Ownership masks for regions that already have text (W:3533-3534) MEASURED.
6. If progress: emit `{"detected":[...]}` (W:3535-3541) MEASURED.
7. Recognition in batches of 8 regions (32 without progress), crops in chunks of 64; per batch emit `{"recognized":[...]}`; ownership attached per recognized region (W:3542-3621) MEASURED. Inside the recognizer the GPU batch is 8 crops (4 on CPU or after OOM) (manga_recognizer.py:46-63) MEASURED.
8. Held title candidates verified after all batches, each emitted as its own `recognized` line (W:3622-3656) MEASURED.
9. `complete()` calls `finish` = `Inpainting.finish` (does nothing unless `inpaint:true`), prints ownership timing to stderr, returns `{"regions":..., "reused":n}` (W:3480-3488, 3722-3723) MEASURED.

### 1.5 Steps inside one inpaint-only request

C# (SO:164-235): pick pending cover parts, drop `unused` ones not overlapping others, build one synthetic `TextRegion` per part (core-only, lettering relative), build `protectedRegions` (kept-source regions, untouched parts) MEASURED. Then gate, deadline, `RecognizeComicAsync(... inpaintOnly: true)` MEASURED.
Worker: `reconcile_known_regions` on the supplied boxes, `classify_patch_need`, then force `needsPatch=True` for every region (W:3529-3532) MEASURED; no detection, no recognition (W:3491, 3542) MEASURED; `finish` -> `attach_inpainting`: per region `plan` (rect) or `glyph_plan` (only for `titleSubstitution.source == 'glyph-components'`), cache key = SHA over version, geometry and context pixels, LaMa `clean_patch` on a miss, PNG base64 encode (W:3205-3292; cleaning.py:123-131, 148-218) MEASURED.
C# after reply: parse each region in `Task.Run`, `ParseCover` -> `InpaintedArt.Accept` (decode PNG, read context pixels from the bitmap, flat-paper residue repair, SHA-256 key, frozen `BitmapSource`, store in the static cache) (SO:565-611, 1013-1047; InpaintedArt.cs:47-142) MEASURED; then validate geometry against the `patch_box` contract (SO:216-235; W:2992-2996) MEASURED.

## 2. Concurrency today

- **One request at a time per `SpatialOcr`.** `recognitionGate = new SemaphoreSlim(1, 1)` (SO:32) MEASURED is held for the whole of: OCR (SO:269-391), lettering recovery (SO:144-161), inpainting (SO:205-254), warm (SO:469-474) and shutdown (SO:1441-1470) MEASURED. Held time includes C# work done after the worker replied: the final JSON parse in `Task.Run` (SO:565-623), the Windows-OCR script cross-check (SO:279-378, 383) and the vertical-column Windows-OCR fallback (SO:614-619) MEASURED.
- **Protocol has no request id.** Replies are matched by position on one stdin/stdout pair; comment: "Keep the one-line protocol aligned: a canceled caller leaves its reply for the next request to drain." (SO:497) MEASURED. The next request first awaits `pendingDetectorReply` (SO:498-504) MEASURED.
- **Worker process.** A daemon reader thread puts every stdin line on a `queue.Queue` and sets the `stop` event when it sees `{"cancel":true}` or `{"unload":true}` (W:3346-3358) MEASURED. One `serve` loop handles lines strictly in order on the main thread (W:3361-3376) MEASURED. So two requests cannot be in flight in the worker; only cancel/unload act out of band through `stop` MEASURED.
- **Inside a request** the worker is single-threaded Python; parallelism is only inside libraries: ONNX detector `intra_op_num_threads = 4`, `inter_op_num_threads = 1` (W:116-118) MEASURED; torch for recognizer/LaMa. Detection, ownership, recognition batches, title verification and inpainting run in sequence (W:3497-3657) MEASURED. Each recognition batch is emitted (`print(..., flush=True)`, W:3686-3687) before the next batch starts (W:3620-3621 inside the batch loop) MEASURED.
- **C# reply reader.** `ReadDetectorReplyAsync` runs on a thread-pool task (SO:548-551) MEASURED. It `await`s the caller's progress callback for each `detected`/`recognized` line before reading the next line (SO:825, 859, 1049-1057) MEASURED. In live, that callback runs `ScriptChecked` (Windows OCR on candidate crops, once per request) and `ClassifySourceText` before handing a snapshot to a bounded `Channel` (capacity 1, `DropOldest`) (SO:379-380; LTS:1592-1597, 46-49) MEASURED. So the worker's stdout is not read while that callback runs INFERRED (from SO:765-859 being one sequential loop).
- **Script cross-check** runs the Japanese and English Windows OCR on one crop concurrently via `Task.WhenAll` (SO:336-341) MEASURED; otherwise crops are sequential (SO:302-370) MEASURED.
- **Locks.** `detectorLock` guards only the process/pending-reply fields (SO:35, 507-527, 543-554) MEASURED. `InpaintedArt.Gate` guards the static patch cache (InpaintedArt.cs:33, 132-140, 151-156) MEASURED.
- **What overlaps in time with OCR today (outside this slice):** translation runs in llama-server while the OCR worker recognizes later batches, because live progress feeds `TranslateAvailableAsync` from the consumer side of `PumpProgressAsync` (LTS:1583, 1598-1601) INFERRED (scheduling detail belongs to M1/M3).

## 3. Waits that are not data dependencies

1. **Inpainting waits for all translation.** Live: `await TranslateAvailableAsync(regions, translations, true, token)` (LTS:1715) precedes `UnusedInpainting` and `InpaintFrameAsync` (LTS:1718-1723) MEASURED. `InpaintFrameAsync` consumes regions, the frame and the `unused` set only; it never reads translations (SO:164-261) MEASURED. Real dependency: `unused` needs the overlay's last rendered cover state (`maskFrame`, `captionFrame`, `captionSources`, `captionPassages`, `sourceCoverCache`, `Outcomes`) and `prepared` hierarchies/profiles/evidence (SubtitleOverlay.cs:833-875) MEASURED. Whether those depend on translations (caption text drives layout outcomes) is M4's question; `Outcomes[i].Placement == "source-preserved"` (SubtitleOverlay.cs:855-856) is layout output INFERRED. Comment at LTS:1720: "Complete captions already use the Fast cover while optional reconstruction runs." MEASURED.
2. **What happens between `inpaint-call-start` and `inpainting-gate` in the replay (the median 536 ms).** `inpaint-call-start` is `ProcessingMeasurement.Begin("inpaint-call")` (Program.cs:2084; Program.ProcessingMeasurement.cs:69) MEASURED. Then `ReconstructAfterRender` (Program.Reconstruction.cs:12-32) MEASURED:
   - creates a new hidden `SubtitleOverlay` window (line 16) and resolves installed caption styles (lines 19-21);
   - `RenderComplete` (Program.RenderComplete.cs:18-36): `EnsureHandle`, `PrepareStyleEvidenceAsync` (full-frame BGRA copy plus per-region style evidence; SubtitleOverlay.cs:884-904), `CaptionTargets`, `PrepareCaptionStylesAsync`, then `RenderPrepared` (full layout and draw);
   - `UnusedInpainting` (SubtitleOverlay.cs:833-875);
   - records `inpainting-gate` (Program.Reconstruction.cs:28).
   No worker or model call happens in that span; the model call starts inside `InpaintFrameAsync` afterwards (line 29) MEASURED. The span is a full re-preparation and re-render on a fresh overlay because `UnusedInpainting` returns an empty set unless the overlay holds the same frame's render state (SubtitleOverlay.cs:838-840) INFERRED. Live does not repeat this: it calls `UnusedInpainting` on the already-rendered `_overlay` through the Dispatcher (LTS:1721) MEASURED, so the replay's 536 ms is largely a harness cost, not the live gate cost INFERRED (from comparing Program.Reconstruction.cs:22-26 with LTS:1721; live gate duration not measured here). The 536 ms figure itself comes from the assignment, not from evidence I read GUESS.
   - After the gate, still before the model: `BeginStageTrace("inpaint")` `enqueued`, gate wait, `EncodeLetteringRequest` copies the whole frame into a new mapping (SO:528-532, 664-684), `dispatched`/`inpaint-start` (SO:540-541); worker decodes the frame, re-validates known regions, `classify_patch_need` over every region, `plan` hashes every hole and context (cleaning.py:148-159, 123-131) MEASURED.
3. **A canceled OCR request keeps the worker busy.** On page cancellation of a non-inpaint request the C# side rethrows without sending `{"cancel":true}` (SO:630-637: only `inpaintOnly` cancels) MEASURED, so the worker finishes detection and recognition of the stale page and the next request of any kind waits for that reply (SO:498-504) INFERRED. The next page does not use any of that output (progress is suppressed once the caller token is canceled, SO:1052) MEASURED.
4. **Inpaint re-sends and re-decodes the whole frame** that the worker decoded moments earlier for OCR (SO:666-684 per request; W:3704) INFERRED; it needs only patch-box contexts (cleaning.py:50-53) INFERRED.
5. **Recognition batch k+1 starts after batch k is written to stdout** (W:3552-3621) MEASURED. It does not consume batch k's output; the order exists for progressive publication MEASURED (comment W:3556 "Later crops cannot help this batch; keep its pixels and ordering unchanged while starting it sooner.").
6. **The stdout reader waits for the C# progress callback** (Windows-OCR script check on the first callback) before reading the next worker line (SO:825, 859; SO:379-380) MEASURED. The worker itself does not wait for C# unless the pipe fills GUESS (ownership PNGs make `detected` lines large: W:3536-3539, 3189).
7. **The gate is held during C#-only work after the reply** (final parse, Windows script check, vertical-column fallback; SO:565-623, 383, 614-619) MEASURED, so a following inpaint or lettering request cannot be dispatched to the idle worker until that finishes INFERRED.
8. **Lettering recovery** waits on the gate and on style evidence (LTS:1642-1656) MEASURED; its data dependency on style evidence is real (SO:117-125 uses `evidence[i]`) MEASURED.

## 4. Shared resources

- **One Python worker process** per `SpatialOcr`, started lazily on the first request (SO:507-527) MEASURED, tied to a kill-on-close Windows job object (`LimitFlags = 0x2000`) so it dies with the app (ChildProcessJob.cs:8-35) MEASURED. Comment: "A kill-on-close job ties the whole tree to this app, so a crash or forced exit cannot leave gigabytes of model memory behind." (ChildProcessJob.cs:8-9) MEASURED.
- **GPU (one 6 GB card, per the assignment).** Inside the worker process:
  - Detector: onnxruntime CUDA provider unless `LOCAL_OCR_DETECTOR_DEVICE=cpu`, `gpu_mem_limit` 2 GiB, `kSameAsRequested`, arena shrink after every run (W:120-122, 626-639, 134-137) MEASURED. Comment: "freeing the arena after each run holds ~0.1 GB between pages." (W:120) MEASURED. On a CUDA run error it switches that session to CPU for the rest of the process (W:138-141) MEASURED.
  - Recognizer: loaded lazily (W:3676-3684); torch fp16 on CUDA, batch 8, retry batch 4 after `RuntimeError`, then permanent CPU fallback (manga_recognizer.py:46-69) MEASURED; or an ONNX backend when exported assets exist (manga_recognizer.py:77-85) MEASURED.
  - LaMa: loaded lazily on the first inpaint-enabled `finish` (W:3311-3319), fp32 on CUDA when available (inpainter.py:121-131, 149) MEASURED; `torch.cuda.empty_cache()` after every `finish` (W:3324-3327) MEASURED. `WarmAsync` sends a request with `inpaint` = `Reading.Inpainting` (SO:472, 529 with `deferInpainting` false) and an empty page still calls `finish` (W:3488 via `complete`), so warm loads LaMa INFERRED; comment SO:462 "including Best's inpainter outside the patch deadline" MEASURED. Warm also loads and runs the recognizer once (W:3728-3731) MEASURED.
  - Device selection env: `LOCAL_OCR_DEVICE` for recognizer and LaMa (W:3674, 3682) MEASURED.
- **llama-server** shares the same GPU from another process (assignment; M3) GUESS for contention specifics.
- **Windows OCR engines** (`engines` dictionary) and Tesseract `fallbackEngine` are per-`SpatialOcr`, used under the gate (SO:27-30, 1172-1177, 1229-1236) MEASURED.
- **Shared memory:** one named mapping per request (SO:666-667) MEASURED.
- **UI thread:** none of this slice's code runs on the Dispatcher; the live gate `UnusedInpainting` does (LTS:1721; SubtitleOverlay.cs:836 `Dispatcher.VerifyAccess()`) MEASURED.
- **Static caches:** `InpaintedArt` patch cache is process-global (InpaintedArt.cs:31-42) MEASURED.

## 5. Cancellation and staleness

- C# token checks are dense (SO:505, 536, 567, 576, 1213, 1237, 1251) MEASURED. Writes to stdin use `CancellationToken.None` "A page cancellation must never leave half a JSON line on the warm worker's stdin." (SO:537-539) MEASURED.
- Non-inpaint OCR cancel: caller sees `OperationCanceledException`; reply task stays in `pendingDetectorReply`; worker is not told (SO:555-558, 630-637) MEASURED. Comment at SO:556-557 MEASURED.
- Inpaint cancel: sends `{"cancel":true}` (SO:1097) MEASURED. The reader thread sets `stop` (W:3352-3353); the running loops check `stop` per region, per recognition batch, per 32 hash rows and around each LaMa call and raise `Cancelled` (W:3211-3215, 3553-3554; cleaning.py:61-64, 203, 211-217) MEASURED. `handle` turns it into `{"error":"cancelled"}` (W:3732-3733) MEASURED; `serve` then processes the queued cancel line, clears `stop` and emits `{"canceled":true}` (W:3368-3370) MEASURED. C# `DrainAsync` reads both lines (SO:1113-1126) MEASURED. Navigation (page token canceled) does not wait: "Navigation releases the page immediately; the next OCR request drains both protocol replies." (SO:1101-1102) MEASURED. Deadline cancel waits up to 2 s, else kills the worker (SO:1103-1111) MEASURED.
- Inpaint deadline: `InpaintDeadline` default 8 s (SO:59) MEASURED, created after the gate is acquired so gate wait is excluded (SO:205-209) MEASURED; expiry yields `Missing(DeadlineExceeded)` for every requested part (SO:238-241) MEASURED.
- Staleness of art: `InpaintedArt.Find` returns a patch only while the context pixels hash to the stored key, or a frozen frame was proved by `Prepare` (InpaintedArt.cs:144-163, 173-216) MEASURED. Worker caches are keyed by pixels (W:3103, 3256; cleaning.py:123-131, 234-239) MEASURED, so they never serve stale art for changed pixels INFERRED.
- Generation counters (`version != _version`) live in LTS (e.g. LTS:1716, 1724) MEASURED; this slice has none.
- Unload sets `stop` and nothing clears it (W:3352-3353, 3366-3367) MEASURED; fine because stdin closes next (SO:1455) INFERRED.

## 6. Failure modes

| Failure | Raised | Handling | Reader sees | Recorded |
|---|---|---|---|---|
| Worker reply `{"error":...}` for OCR/lettering/warm (any Python exception in `handle`, W:3732-3733) | SO:569-570 | generic `catch` kills the worker with `StopDetector()` and rethrows (SO:639-644) MEASURED; next request starts a fresh process (SO:510-525) MEASURED, cold, without warm INFERRED | the OCR exception propagates out of `ProcessFrame`; LTS has no catch for `InvalidOperationException` in its catch list (grep of `catch (` in LTS) INFERRED, so the session likely ends; M1/M5 should confirm | exception message only |
| Protocol violation (malformed/ambiguous JSON, invalid coordinates, progress mismatch) | SO:771-857, 1059-1083, 927-1009 | same kill + rethrow MEASURED | same INFERRED | message only |
| Worker exit (EOF) | SO:768 -> null -> SO:561-562 | message includes the whole worker stderr (`detectorErrors`) MEASURED; kill + rethrow | same | stderr text in exception |
| Progress callback threw | SO:1055 captured, surfaced after final reply as inner exception (SO:563-564, 625-628) | no worker kill MEASURED | caller's exception | none |
| Inpaint error (Win32, IO, JSON, InvalidOperation, ...) | SO:242-250 | `StopDetectorAsync()` kills the worker, every requested part `Missing(InferenceFailed, message)`; translated captions kept (comment SO:247) MEASURED | Fast cover only, no art INFERRED | `PatchState.Missing.Detail`; replay `inpaint-outcomes` (Program.cs:2091-2096) MEASURED |
| Inpaint deadline | SO:238-241 | cancel + 2 s drain, else kill (SO:634, 1103-1111) | Fast cover | `Missing(DeadlineExceeded)` |
| Returned lettering box outside contract | SO:225-235 | that part `Missing(InferenceFailed, "lettering-geometry")` MEASURED | Fast cover for that part | Detail |
| Patch fails validation (PNG header, size, bounds, decode, cleaning metadata) | InpaintedArt.cs:50-130 | `Missing(Rejected, detail)`, never an exception MEASURED | Fast cover | Detail |
| Per-region worker cleaning errors | W:3285-3292 | `patchMissing: "inference-failed"`; `AllocationLimit` adds `cleaningFailure` only with diagnostics MEASURED | Fast cover | reply field |
| LaMa weights missing / load failed | W:3311-3319 | `patchMissing` `weights-missing` / `load-failed`; load failure is sticky for the process (`self.failure`) MEASURED | Fast cover | reply field |
| Glyph erase quality rejected | W:3270-3278 | `patchMissing: "not-produced"` with quality in `cleaning` MEASURED | Fast cover | reply field |
| Ownership mask error | W:3195-3198 | `ownershipReason = "exception:<type>"`, stderr line, text kept MEASURED | plain styling INFERRED | stderr + reply field |
| Detector CUDA failure | W:138-141, 635-639 | permanent CPU for that session object, stderr line MEASURED | slower OCR INFERRED | stderr |
| Recognizer CUDA OOM | manga_recognizer.py:58-69 | batch 4, then permanent CPU MEASURED | slower OCR INFERRED | none |
| Detection sub-steps (refine, outline, narrow container, segmentation) | W:183-196, 214-215 | skipped with stderr line MEASURED | fewer regions/masks INFERRED | stderr |
| Shutdown | SO:1429-1471 | `WorkerShutdown("failed", Failure: timeout/malformed-ack/worker-exited)` then kill MEASURED | status text (LTS:925-928) MEASURED | `worker-shutdown` trace (LTS:917) MEASURED |
| Job assignment failure | ChildProcessJob.cs:16-17 | `Win32Exception` inside the request `try`, caught by the generic catch -> kill (SO:523, 639-644) INFERRED | OCR exception | message |

No retry exists anywhere in this slice: a failed request is not resent MEASURED (no loop around `RecognizeComicAsync` in SO).

## 7. Logging and telemetry today

- **`StageTrace`** (`Action<string, object?>`, internal, SO:56) MEASURED. Each request takes the sink at start (`BeginStageTrace`, SO:62-73) and emits `{requestId, kind, startedUtc, elapsedMs, detail}`; `requestId` is a per-`SpatialOcr` `Interlocked` counter; `kind` is `ocr | inpaint | lettering | warm` MEASURED. Stage names: `enqueued` (SO:71), `script-check` {candidates, requested, reused, milliseconds} (SO:371), `dispatched` {inpaintOnly} (SO:540), `inpaint-start` (SO:541), `detected` {regions, reused} (SO:822), `recognized` {chunk, completed, regions} (SO:857), `final` {error, regions} (SO:803), `inpaint-end` {error} (SO:804) MEASURED. No `received`/`parsed` event after the final line, so C# parse time after `final` is untraced INFERRED.
  Live sets `_ocr.StageTrace = Stage` per page (LTS:1348) MEASURED, which prefixes `pipeline-` and wraps `{version, utc, elapsedMs, detail}` (LTS:1339-1340) MEASURED; so OCR events carry the page `version` plus the OCR `requestId` MEASURED. `WarmAsync` runs at LTS:189 before any page sets the sink, so warm is untraced in live INFERRED.
- **`CleaningDiagnostics`** (`Action<string>`, QA-only, SO:54-55) receives the raw final JSON line (SO:620-621) MEASURED; the replay writes it to `<id>.cleaning-worker.json` (Program.cs:1994-1997) MEASURED.
- **Worker stderr:** free text lines (W:139, 186, 191, 195, 215, 638, 1796, 3198, 3485-3487) MEASURED; C# collects it with `ReadToEndAsync` (SO:524) and only surfaces it inside an exception message when the worker stops (SO:502, 562) MEASURED. So stderr is invisible during a healthy session INFERRED.
- **Worker stdout** is protocol only (W:3686-3687) MEASURED.
- **Shutdown record** `WorkerShutdown` (SO:1521-1524) MEASURED.
- **Replay** adds `ocr-call`, `inpaint-call`, `inpainting-gate`, `inpaint-outcomes`, `recognition-progress` events (Program.cs:2037-2042, 2084-2100; Program.Reconstruction.cs:28) MEASURED (schema is M5's).
- There is no id on the wire tying a worker reply to a request; the tie is positional (SO:497) MEASURED.

## 8. Quality-critical ordering

Orderings that change output:
1. Title verification needs every region's first read on the page (`page_candidate_texts(image, regions, ...)`, W:3622-3628) MEASURED, so it must follow all recognition batches INFERRED.
2. Progressive geometry is a contract: the final reply must match `detected`/`recognized` progress exactly or the request fails (SO:796-801, 1059-1083) MEASURED. Script-check mapping is built before the first publication so "every progressive batch keeps identical geometry" (SO:374) MEASURED.
3. `WithoutContainedDuplicates` runs only on the final list (SO:383) and can shorten it; live then discards progressive translations and retranslates (LTS:1603-1610) MEASURED.
4. Lettering recovery changes text and bounds (SO:150-159), so it must precede translation of those regions; live clears their translations and passages (LTS:1657-1663) MEASURED.
5. Inpaint protection uses the complete region list (other regions' boxes are holes the eraser must not touch) (SO:194-203; W:3225-3236) MEASURED, and the `unused` set needs the render's cover outcome (SubtitleOverlay.cs:833-875) MEASURED. The patch for a region does not depend on any translation INFERRED (no translation input in SO:164-261 or W:3205-3292).
6. `InpaintedArt.Accept` needs the same frame's pixels (context hash, residue repair; InpaintedArt.cs:108-121) MEASURED.
7. Cache keys include pixels and geometry, so results are deterministic for a given frame regardless of order (W:3103, 3256; cleaning.py:123-131) INFERRED. Recognizer batch size changes (8 vs 4 after OOM) could change reads only if the model is batch-sensitive GUESS.
8. QA-only difference: `cleaningMasks` is requested only when `CleaningDiagnostics` is set (SO:531) MEASURED, which the diagnostic replay does (Program.cs:1994) MEASURED. The worker then uses the same rect plan but labels it `fallback='seg-unverified'`, which enters the plan key (W:3239-3255; cleaning.py:126-128) MEASURED, so patch pixels are the same and cache keys differ INFERRED.

Orderings that exist by habit (no data dependency found): inpaint after translation (LTS:1715 vs 1723); OCR request k+1 after a canceled request k (SO:498-504); script check inside the reader loop (SO:379-380); full-frame resend per request (SO:666).

## 9. What blocks overlap here

- `recognitionGate` (SemaphoreSlim 1) serializes every request kind and is held during C#-only post-processing (SO:32, 269-391).
- Positional one-line protocol with a single-threaded `serve` loop and no request id (SO:497; W:3361-3376); cancel exists only for inpaint (SO:630-637).
- Canceled OCR is not canceled in the worker, so a stale page blocks the next one (SO:498-504, 630-637).
- Live inpainting is ordered after all translation plus a Dispatcher hop for `UnusedInpainting`, which needs render state (LTS:1715-1723; SubtitleOverlay.cs:836-840).
- The reply reader awaits each progress callback, including the one-time Windows script check, before reading the next line (SO:825, 859, 379-380).
- Recognition emits per batch synchronously; title verification and `finish` run after all batches in the same request (W:3552-3657).
- Every request re-copies the full frame through a new mapping; the worker keeps no frame (SO:666-684; W:963-965).
- Any OCR-side error kills the worker; the replacement starts cold with no warm call (SO:639-644, 510-525).
- Detector, recognizer and LaMa share one process and one GPU context with `empty_cache`/arena shrink after each step (W:134-137, 3324-3327; manga_recognizer.py:59-61).
- `StageTrace` is one mutable property reassigned per page (LTS:1348; SO:64), and worker stderr is not logged while the worker is healthy (SO:524).
