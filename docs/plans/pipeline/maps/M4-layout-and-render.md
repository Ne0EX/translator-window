# M4. Layout and render (map)

Checkout read: `D:\Codingspace\translater-window\.cache\implement-spec\qa\latte-tune-20261123\wt-v24-split`, branch `v24-split`, commit `b1fea0d502eb29ec5b0ab85d28070bc707d3416e`. Read-only; nothing edited.

Path abbreviations used in citations:

- `SO` = `src/Translumo/Local/SubtitleOverlay.cs` (6,785 lines; 1-1909 read closely, plus 1909-2660, 3463-3522, 3640-3840, 4150-4400, 5015-5035, 5700-6100, 6545-6563, 6700-6760; the rest grepped)
- `SL` = `src/Translumo/Local/SubtitleLayout.cs` (whole file)
- `SC` = `src/Translumo/Local/SourceCover.cs` (plan class 1-373, `TryCreate` 1299-1310, `TryCreateBubble` entry 432-450, `EstimateLetterHeight` 383-430)
- `LTS` = `src/Translumo/Local/LiveTranslationSession.cs` (call sites only)
- `SSM` = `src/Translumo/Local/SourceStyleMeasurements.cs`, `RC` = `tests/replay/Program.Reconstruction.cs`, `RCo` = `tests/replay/Program.RenderComplete.cs`, `RP` = `tests/replay/Program.cs`

Labels: MEASURED = read in the code; INFERRED = follows from cited code; GUESS = not verified.

---

## 0. Entry points and the shape of one render

| Entry point | Thread | What it does | Cite |
|---|---|---|---|
| `Render(...)` (public) | UI (VerifyAccess) | Synchronous render with geometry-only evidence, then schedules `PrepareStyleEvidenceAsync` + `PrepareCaptionStylesAsync` and a deferred re-render. Not called anywhere in `src/` (only tests). | SO:784-821; grep of `src` finds no `overlay.Render(` call - MEASURED |
| `PrepareStyleEvidenceAsync` / `PrepareRecoveredStyleEvidenceAsync` | thread pool (`Task.Run`) under `lock (preparation)` | Per-region source style evidence from frame pixels. | SO:877-912 - MEASURED |
| `PrepareCaptionStylesAsync` | thread pool under `lock (preparation)`; display fits use `Parallel.ForEach` (max 2) | Roles, body size, inpaint proof prep, source lettering measurement, face matching, title plates, display fits. Returns `PreparedCaptionStyles`. | SO:914-1504, 1489 - MEASURED |
| `RenderPrepared(...)` | UI (via `RenderCoreAttempt` VerifyAccess) | Builds fallback prepared styles if targets changed, may schedule a background re-preparation + deferred re-render, then `RenderCore`. | SO:1801-1849, 1940 - MEASURED |
| `RenderCore` -> `RenderCoreAttempt` | UI | All cover building, placement, styling, commit to canvas, reveal. Retries whole attempt on per-passage failures. | SO:1882-1928, 1933-4396 - MEASURED |
| `UnusedInpainting` | UI (VerifyAccess) | Reads the last render's caches to say which regions need no LaMa patch. | SO:833-875 - MEASURED |
| `ConfirmRender` / `RestorePrevious` / `Clear` / `ShiftVertical` / `Suspend` / `RetainSizeCalibration` | UI | Rollback, reset, scroll shift, hide, calibration hand-over. | SO:488, 694-728, 448-483, 668-692, 662-666, 580-595 - MEASURED |
| `UnderlyingVisualPixelsMatchAsync` | UI collects rectangles, pixel compare on pool (`Task.Run`) | Decides whether captions can be kept without a re-render. | SO:597-660 (Task.Run at 633) - MEASURED |
| `PrepareThaiLayoutAsync` | dedicated STA thread "Thai layout warmup" | ICU/WPF Thai font warm-up; also creates the hidden HWND on the UI thread first. | SO:419-444 - MEASURED |

Live call sites (all `RenderPrepared`, never `Render`): LTS:436, 571, 742, 806, 1418, 1691; preparation calls LTS:1503-1507, 1540-1543, 1642-1645, 1665-1672, 1728-1730; `UnusedInpainting` LTS:1721 - MEASURED.

### Phases of one `RenderPrepared` call (all on the UI thread)

| # | Phase | Min input | Cite |
|---|---|---|---|
| R0 | `CaptionTargets` (canonical block text into per-region targets), `++renderGeneration`, fallback `PreparedCaptionStyles` from geometry when the prepared targets differ | regions + translations + canonical passages | SO:1808-1827, 1871-1880 - MEASURED |
| R1 | Optional background re-preparation scheduled (`needsPreparation` or `PendingInpaint`) | same | SO:1828-1842 - MEASURED |
| R2 | Validation: counts, `ValidatePassages`, canonical provenance/association checks, withheld passages, text-layout work limits | regions + translations + canonical | SO:1946-2036 - MEASURED |
| R3 | Frame identity: `FrozenFramePixelsEqual` full-frame strip compare of a new frozen frame against cached `layoutPixels` | frame only | SO:2038-2056, 741-782 - MEASURED |
| R4 | `PrepareWindow`: `SetWindowPos` over virtual screen, canvas size, control exclusion clip | none | SO:2058, 6718-6734 - MEASURED |
| R5 | Cache validity (`sameCaptionInputs`, `sameCaptionFrame`), cache clears | regions (bounds, passage tuple incl. `Cover`) + options | SO:2059-2093 - MEASURED |
| R6 | Masks, full-frame BGRA copy into `layoutPixels` (once per frozen frame), dim factor + brightened geometry pixels | regions + frame | SO:2095-2121 - MEASURED |
| R7 | Overwrite only: `DisplayLettering.TryCreate` for every source region not `unavailableAuto` (translation not needed in Auto) | regions + pixels | SO:2293-2314 - MEASURED |
| R8 | Display-protection change detection; may drop caption and cover caches | regions + which regions are ready | SO:2316-2346 - MEASURED |
| R9 | Source covers: `SourceCoverForFrame` for each region that is `ready` OR `calibrate` (Auto, source-ready, no display lettering) + letter-height estimate | regions + pixels + delivered patches (`region.Cover`) | SO:2348-2388; comment SO:2380 "Source evidence is available before translation; only ready covers can be painted or borrowed." - MEASURED |
| R10 | Vertical index special case (early commit) | regions + translations | SO:2390-2403 - MEASURED |
| R11 | Body calibration, display sizes, group sizing (`ClusterSizes`, `sizeTargets`) | letter heights (regions + pixels) | SO:2405-2417, 2513-2551 - MEASURED |
| R12 | Body placement per passage group: `ThaiPassageDistribution.Fit` / `PlanGroup` / `Grow` / `CenterPassage` over `FitAutoBlock` -> `MeasureAutoBlock` (WPF `OutlinedTextBlock` measure + wrap) | regions + covers + translations + previously reserved captions | SO:2513-2660, 3463-3522 - MEASURED |
| R13 | Per-region placement loop: display footprints first, lobe choices, headings, cached captions, stickers, margins | as R12 | SO:3651-3840 (and on to ~4174) - MEASURED for the read parts |
| R14 | Readability: bare-ink colour on near-black, cover contrast, `EnsureReadable` | placed visuals + pixels | SO:4176-4246 - MEASURED |
| R15 | Margin fallback `TryRenderThaiMargin` (own commit) or throw | margin indices | SO:4248-4266 - MEASURED |
| R16 | `ApplyEmphasis` (final paint, glyph geometry, ink containment) | prepared profiles + placed visuals | SO:2131-2245, 4269 - MEASURED |
| R17 | Crop plain container covers to changed bounds | covers + captions | SO:4270-4292 - MEASURED |
| R18 | Commit: `UpdateOutcomes`, calibration hand-over, snapshot rollback children, `canvas.Children.Clear()` + add all visuals | all of the above | SO:4294-4309, 4314-4395 - MEASURED |
| R19 | `ApplyReveals`: diff against `shown`, stagger new captions | committed canvas | SO:4310-4311, 490-530 - MEASURED |
| R20 | `ValidateCaptionBounds` (`canvas.UpdateLayout()` + per-caption arranged-bounds check), Show/Hide | canvas | SO:1846-1857 - MEASURED |

The whole canvas is rebuilt on every render: R18 clears all children and re-adds every visual (SO:4300-4309) - MEASURED. "Captions appearing one by one" is produced by R19 diffing each full render against the previous `shown` set (SO:503-511) - INFERRED.

---

## 1. Units of work

| Unit | In | Out (type) | Lifetime | Cite |
|---|---|---|---|---|
| Style evidence | frozen `BitmapSource` frame, `IReadOnlyList<TextRegion>`, `autoStyling` | `SourceStyleEvidence?[]` | Returned to caller; cached inside `StylePreparation.Cache` (`SourceStyleCache`) per frame | SO:884-911 - MEASURED |
| Caption preparation | frame, regions, `targets` (string[]), evidence, selected `CaptionStyleProfile`, optional retained regions/styles | `PreparedCaptionStyles` (Evidence, Profiles, Notes, Hierarchies, Targets, `PendingInpaint`, `LayoutProfiles`, `AbstainedDisplayFits`) | Held by the session per page (`TranslatedFrame.CaptionStyles`) | SO:914-1504 (return 1499-1501); LTS:1739-1742 - MEASURED |
| Role evidence | `StylePreparation`, frame, regions, geometry evidence | `(SourceStyleEvidence?[] Evidence, CaptionHierarchy[] Hierarchies)` | Per call; scalar sub-results cached per `CueFrame` | SO:1538-1781 - MEASURED |
| Body size | `StylePreparation`, frame, regions | `double` | Per call; `BodyHeights` cached per CueFrame | SO:1506-1536 - MEASURED |
| Source cover (render) | `TextRegion`, source/mask rects, capture, `byte[]` pixels, frame, all sources, display styles, `RenderWorkBudget`, passage sources, `TitlePlate?` | tuple `(Brush Patch, Rectangle Bounds, Brush Caption, Color Background, SourceCoverPlan? Plan, bool LetteringComplete, ResolvedCover Resolved, Rectangle PaintBounds, bool ClosedContainer)?` + `out SourceCoverPlan?` | Cached in `sourceCoverCache` / `sourcePlanCache` until invalidated (section 4) | SO:5717-6088 - MEASURED |
| Cover decision | `PatchState`, art found, `EraserVerdict`, paper-mask allowed, fallback rect | `ResolvedCover` (Erased / Inpainted / Plate / FallbackSquare / None) | Value record | SO:33-59, 71-90 - MEASURED |
| `SourceCoverPlan` | pixels, text rect, permitted/search area | immutable plan: `Classification`, `PermittedArea`, `FootprintBounds`, `bool[] mask`, `byte[] reconstruction`, `CoveredPixelCount`, `WhitePaper`, `ClippedLettering`, `Exclusions` | Immutable; `IncludeFootprint`, `Excluding`, `Within` return new instances with cloned masks | SC:11-37, 172-298 - MEASURED |
| Plan ground | plan + source pixels + area | `byte[]` source pixels with reconstruction where covered | Per call | SC:343-355 - MEASURED |
| Plan patch | plan | `byte[]` BGRA over `FootprintBounds` | Per call; wrapped into frozen `ImageBrush` | SC:323-340; SO:6011, 6078-6082 - MEASURED |
| Planned caption | index, font size, reserved rects, value | `PlannedCaption(Border, Rectangle Bounds, double FontSize, string Text)` (WPF objects) | Per render; may be kept in `captionCache` as `CachedCaption` with the live `Border` | SO:204, 360-362, 3463-3510 - MEASURED |
| Layout helpers (static, stateless) | rects, words, pixels | sizes, penalties, rectangles | Pure functions; only lazy static lexicon | SL:13-456 (lexicon SL:85-93) - MEASURED |
| Outcomes | render result | `CaptionOutcome[]` (`Outcomes`), `CanonicalPlacementOutcome[]`, `NewCaptions`, `LastRevealDurationMs` | Overlay properties until next render / rollback | SO:27-30, 364-372, 249-250, 4314-4395 - MEASURED |

---

## 2. Concurrency today

- **The render is single-threaded on the WPF UI thread.** `RenderCoreAttempt` calls `Dispatcher.VerifyAccess()` (SO:1940); it creates and measures WPF `OutlinedTextBlock`/`Border` objects (SO:3507-3510, 2169-2244) - MEASURED. All overlay caches are plain `Dictionary` fields with no locks (SO:257-307, 363, 368) - MEASURED; they are safe only because every reader/writer is on the UI thread (`UnusedInpainting` VerifyAccess SO:836) - INFERRED.
- **Preparation runs on the thread pool, serialized by `lock (preparation)`** around the whole body of `PrepareStyleEvidenceCoreAsync` (SO:892-911) and `PrepareCaptionStylesAsync` (SO:922-1503) - MEASURED. Two preparation calls on the same `StylePreparation` never run at once; a style-evidence call and a caption-preparation call also exclude each other - INFERRED from the shared lock object.
- **Inside preparation**, title/banner/heading/credit display fits run `Parallel.ForEach` with `MaxDegreeOfParallelism = 2` (SO:1486-1492); the shared `DisplayFits` dictionary is guarded by a separate `lock (preparation.DisplayFits)` (SO:1462, 1469) and the counter by `Interlocked.Increment` (SO:1465) - MEASURED. Display fitting uses `FormattedText`, not UI elements (ThaiFaceMatcher.cs:261, 456, 554) - MEASURED, which is why it can run off the UI thread - INFERRED.
- **Session-level serialization of preparation + render**: the session holds a `SemaphoreSlim(1,1)` `captionPreparationGate` (LTS:1378) across `PrepareCaptionStylesAsync` AND the following `Dispatcher.InvokeAsync(... RenderProgress ...)` for each translation batch (LTS:1478-1523); the same gate wraps OCR-progress preparation (LTS:1537-1581), final preparation (LTS:1639-1647) and post-inpainting preparation (LTS:1725-1732) - MEASURED. Batches wait for a 100 ms render cadence (LTS:1472-1477; comment "Batch within the render cadence instead of dropping its last arrival until another reply comes.") - MEASURED.
- **Deferred render path**: `RenderPrepared` (and `Render`) start `PrepareCaptionStylesAsync(...).ContinueWith(..., TaskScheduler.Default)` and hop back with `Dispatcher.BeginInvoke` to `FinishDeferredRender(() => RenderPrepared(..., task.Result))` (SO:1828-1842; SO:805-814) - MEASURED. That second render runs on the UI thread and re-does the full layout (R2-R20) - INFERRED.
- **Pixel comparison for "captions unchanged"**: rectangles collected on UI thread, comparison on pool via `Task.Run` (SO:633) - MEASURED.
- **Warm-up**: Thai layout warm-up on a dedicated STA thread; comment: "Create the click-through HWND while it is still empty and hidden. Font and WinRT initialization use disposable objects on their own STA; no UI object crosses threads." (SO:422-423, 426-442) - MEASURED.
- `displayPixelsPerDip` is written with `Volatile.Write` from DPI events and read with `Volatile.Read` by preparation (SO:394, 416, 920) - MEASURED. `stylePreparation` is swapped with `Interlocked.Exchange` on `Clear` and read with `Volatile.Read` (SO:468, 890, 919) - MEASURED.
- `MeasuredWork` is `[ThreadStatic]` (SO:197). Preparation captures it into a local before `Task.Run` (SO:891, 921) and uses the local for its own timers - MEASURED; code deeper in the call tree reads the static (`RenderWorkBudget.CheckPlacement` SO:230, `SampleBackgroundRow` SO:236, `SL:184`, `ThaiWords` SO:5256), which is null on pool threads, so those counters only count UI-thread render work - INFERRED.

---

## 3. Waits that are not data dependencies (overlap candidates)

1. **First caption pays for every region's cover.** In Auto overwrite, R9 computes `SourceCoverForFrame` for every source-ready region whose display lettering is absent (`calibrate`), not only for regions with a translation (SO:2352-2357) - MEASURED. The cover depends only on regions, pixels and delivered patches (SO:2380 comment; SO:5717-6088 takes no translation) - MEASURED. So the first progressive render, which blocks the first visible caption, carries the whole page's flood-fill cover work on the UI thread - INFERRED. This work could start right after OCR (regions + frame), before any translation - INFERRED.
2. **Preparation's flood is not reused by render.** The same closed-container flood (`SourceCover.TryCreate` + `TryCreateBubble`) is run in preparation for container roles (SO:1749-1761), for body size (SO:1526, `TryCreate` only), for display ground (SSM:383-395, comment SSM:383 "The same closed-container flood the cover pass and role preparation use, with their search window."), and again in the render (SO:5818-5848) - MEASURED. Preparation keeps only scalars (`Containers` bool?, `BodyHeights` double?) (SO:1765, 1529) - MEASURED; the plan objects are discarded and rebuilt on the UI thread - INFERRED. `SourceCoverPlan` is immutable (SC:172-298) so sharing would be thread-safe - INFERRED. Inputs differ slightly: the render may union passage sources into the container search (SO:5821-5846) and offsets `sources` to capture-local (SO:5842-5844) - MEASURED.
3. **Inpainting waits for the whole page's translation and a full render.** Live order: `TranslateAvailableAsync(final)` (LTS:1715) -> final `RenderProgress(force)` on UI (LTS:1526-1527) -> `UnusedInpainting` on UI (LTS:1721) -> `InpaintFrameAsync` (LTS:1723) - MEASURED. `UnusedInpainting` returns an empty set unless the last render used this exact frame and region tuple (SO:838-840) - MEASURED. Its true inputs: (a) cover decisions in `sourceCoverCache` (Erased + lettering complete; SO:846-852, 864-872) - translation-independent; (b) `Outcomes` "source-preserved" title reasons (SO:853-857) and prepared hierarchies/roles/weight/`PatchChangesReadability` (SO:860-863) - these come from preparation with targets (`CaptionStyles.ForPassages(... targets ...)` SO:1312) - MEASURED. So only part (b) has a translation dependency; part (a) is available after OCR - INFERRED.
4. **Replay: the 536 ms before `inpainting-gate`.** Replay records `inpaint-call` begin (RP:2084), then `ReconstructAfterRender` constructs a new `SubtitleOverlay`, runs `PrepareStyleEvidenceAsync`, `PrepareCaptionStylesAsync` and a full `RenderPrepared` (`RenderComplete`, RCo:18-35), then `UnusedInpainting`, and only then records `inpainting-gate` (RC:16-28) - MEASURED. So that gap is a complete extra preparation + layout pass on a throw-away overlay, plus WPF window creation - INFERRED. Comment: "Match the live handoff: prepare and render Fast covers before asking which patches are unused." (RC:11) - MEASURED.
5. **Post-inpainting re-layout redoes pixel-only work.** After inpainting, `region.Cover` changes, which changes the `passages` tuple (includes `Cover`, SO:2076); `sameCaptionInputs` turns false and clears `captionCache`, `wrappedCache`, `sourceCoverCache`, `sourcePlanCache`, `displayCache` (SO:2080-2088) - MEASURED. `EnsureMaskCache` also clears `sourcePlanCache` and `letterHeightCache` when `InpaintedArt.PreparedRevision(frame)` changes (SO:6552-6563) - MEASURED. Yet the plan depends on pixels and geometry only; comment SO:5850: "Neighbor readiness changes clipping, not the source pixels or their qualified bubble contour." - MEASURED. So the bubble floods are recomputed after inpainting though their inputs did not change - INFERRED.
6. **Next batch's preparation waits for the previous batch's render.** `captionPreparationGate` is held across the UI-thread render (LTS:1478-1523) - MEASURED. Preparation of batch N+1 needs only targets (LTS:1502-1504) - MEASURED, not batch N's render output - INFERRED. (Preparation itself would still serialize on `lock (preparation)`, SO:924 - MEASURED.)
7. **Every render re-lays out every ready caption.** Canvas is cleared and rebuilt each render (SO:4300-4309); reuse is through `captionCache`, but only when `sameCaptionFrame` and the caption's bounds are still unobstructed (SO:3826-3839, 3495-3501) - MEASURED. `autoFits` is cleared per passage group (SO:2535 comment: "Other groups change the planned obstacles and body-size calibration.") - MEASURED. Adding one passage can therefore re-measure all earlier groups - INFERRED.
8. **Display-protection change clears all covers.** When a heading becomes ready, `displayStyles` changes and `sourceCoverCache.Clear()` runs for every region (SO:2316-2345) - MEASURED; plans survive in `sourcePlanCache` - MEASURED.
9. **Deferred re-render for `PendingInpaint`.** `RenderPrepared` schedules a re-preparation plus full re-render whenever `preparedCaptions.PendingInpaint` (SO:1828), which is `inpaint.Unproved > 0 && inpaint.Contexts > 0` (SO:1500) - MEASURED. Whether this can repeat (the deferred render passes a new prepared result that may still be pending) - GUESS: bounded because `InpaintedArt.Prepare` records proofs (InpaintedArt.cs:211-213), not verified.
10. **Session hops to UI then back**: preparation results go through `Dispatcher.InvokeAsync` for bookkeeping before rendering (LTS:1489-1499, 1510-1521) - MEASURED; translation producer is not blocked (unbounded channel, LTS:1462-1463) - MEASURED.

---

## 4. Shared resources and every cache

Shared resources:

- **UI thread**: every render phase R0-R20, `UnusedInpainting`, `ShiftVertical`, `RestorePrevious`, evidence export `RenderSettledLayer` (SO:562-577; LTS:962) - MEASURED. A long render blocks input, reveal animation start and the session's dispatcher work - INFERRED.
- **Frame pixels**: two full BGRA copies per frame: `layoutPixels` on UI (SO:2105-2113) and `StylePreparation.Pixels` on the pool (SO:899-903, repeated defensively SO:1069-1075, 1223-1229, 1564-1570) - MEASURED. Plus `geometryPixels` when dimmed (`Brightened` allocates a new array only if factor > 1, ReadablePlacement.cs:462-468) - MEASURED.
- **`InpaintedArt` static store** (patches + per-frame proofs, `lock (Gate)`) read by preparation (`InpaintedArt.Prepare` SO:930, `Find` SO:959) and render (`Find` SO:5799, 5958; `PreparedRevision` SO:6554) - MEASURED.
- **Win32 window**: `SetWindowPos` topmost on every render (SO:6723) - MEASURED.
- No GPU use in this slice: all layout/cover work is CPU managed code; WPF composition renders the result - INFERRED (no GPU calls found in the read code).

Overlay caches (UI thread, no lock):

| Cache | Key | Bound | Invalidated by | Cite |
|---|---|---|---|---|
| `wrappedCache` | (Text, Size, Width, Typeface, Weight) | none | `Clear`; `!sameCaptionInputs` | SO:257, 474, 2084, 3954-3957, 4942-4947 - MEASURED |
| `maskCache` | mask rect | none | `EnsureMaskCache` frame/capture/patch-revision change; `Clear` | SO:261, 5711-5714, 6552-6559, 475 - MEASURED |
| `sourceCoverCache` | (source rect, mask rect) | none (not stored when flood budget denied) | `!sameCaptionInputs`; `EnsureMaskCache`; display-protection change; `RestorePrevious`; `Clear` | SO:262-263, 5740-5750, 2085, 6560, 2344, 706, 476 - MEASURED |
| `sourcePlanCache` | (source rect, mask rect) | none (not stored when budget denied) | `!sameCaptionInputs`; `EnsureMaskCache`; `Clear` | SO:301-302, 5813-5852, 2086, 6561, 477 - MEASURED |
| `erasedCache` | local lettering rect | none | frame reference change | SO:264-275 - MEASURED |
| `displayCache` | source rect | none | `!sameCaptionInputs`; `Clear`; entry re-checked with `lettering.Matches(pixels)` | SO:303, 2302-2309, 2087, 462 - MEASURED |
| `letterHeightCache` | region bounds | none | `EnsureMaskCache`; `Clear` | SO:304, 2363-2376, 6562, 463 - MEASURED |
| `captionCache` | region index | none | `!sameCaptionInputs`; retry loops; display protection (per index); `RestorePrevious`; `Clear` | SO:368, 2082, 1910, 1925, 2342, 705, 479 - MEASURED |
| `canonicalDistributions` | (CanonicalTranslation, style, scaleX, scaleY, association, evidence) | 32, then cleared whole | `Clear` | SO:363, 2568-2625, 480 - MEASURED |
| `bodyCalibration`, `sizeTargets` | -, (bounds, ContentRevision) | none | frame or options change; rollback; `Clear`; carried across scroll by `RetainSizeCalibration` | SO:306-308, 2061-2068, 4297-4299, 580-595 - MEASURED |
| `plainMargins` | (capture, masks) | single entry | new frame (`layoutFrame` change) | SO:350-352, 5017-5034, 2055 - MEASURED |
| `layoutFrame`/`layoutPixels`, `captionFrame`/`captionSources`/`captionPassages`/`captionDisplays` | frame reference / region tuple | single | new frame; `Clear`; identical-pixels frame re-adopts caches | SO:255-256, 353-359, 2038-2056, 2089-2093 - MEASURED |
| `shown`, `revealStarts` | (source rect, text) / Border | none (replaced each render) | each render; rollback; `Clear` | SO:251-254, 513-529 - MEASURED |
| per-render locals: `autoFits`, `measuredWidths`, `wraps`, `frameLines`, `paperAreas`, `anchors`, `breakCosts`, `thaiWords`, `RenderWorkBudget.ContourRows` | various | per render (`autoFits` cleared per group) | end of render | SO:2418-2468, 226, 2535 - MEASURED |

Preparation caches (`StylePreparation`, guarded by `lock (preparation)`):

| Cache | Key | Bound | Invalidated by | Cite |
|---|---|---|---|---|
| `Cache` (`SourceStyleCache`) | per frame | `MaxEntries`/frame pixel budget (in SourceStyleEvidence.cs) | `BeginFrame` | SO:311, 906-909 - MEASURED |
| `LineStyles` | (line proof SHA-256, dims, box, flags) | `MaxEntries`, then cleared whole | overflow | SO:312-313, 1109-1128 - MEASURED |
| `LetteringPage` | whole-page inputs (regions, input evidence, patches) | single | CueFrame change; any input differs | SO:314-316, 963-974, 1279, 1552 - MEASURED |
| `Matches` | (bounds, ContentRevision, target text, selected profile) | `MaxEntries` | MatchFrame or DPI change; keys not present in this call | SO:321, 1281-1292, 1497-1498 - MEASURED |
| `DisplayFits` | (bounds, revision, geometry, target, fitting profile, body, scale, DPI) | `MaxEntries` | MatchFrame/DPI change | SO:322-323, 1459-1471, 1283 - MEASURED |
| `Bands`, `Plates`, `Geometry`, `Containers`, `Headings`, `BodyHeights` (+ pixel budgets) | source rect / composite | `MaxEntries` and `MaxFramePixels` budgets | CueFrame change; `Plates` also when neighbour bounds change; `Headings`/`Containers` when region lists change | SO:327-338, 1549-1559, 966, 1633-1650 - MEASURED |
| whole `StylePreparation` | - | - | replaced on `Clear` (`Interlocked.Exchange`) | SO:340, 468 - MEASURED |

---

## 5. Cancellation and staleness (every place a result is dropped)

- `renderGeneration` (long, UI thread): incremented by window `Closed` (SO:389), `Clear` (SO:451), `RestorePrevious` (SO:697), each `RenderPrepared` (SO:1810) - MEASURED. Deferred renders compare the captured generation and drop if any newer render/clear happened or the token is cancelled (SO:810, 1837) - MEASURED.
- Deferred continuation drops faulted (logs), cancelled, or token-cancelled preparations before hopping to UI (SO:807-808, 1834-1835) - MEASURED.
- `FinishDeferredRender` turns `SubtitleLayoutException` or `OperationCanceledException` into `RestorePrevious` (SO:730-735) - MEASURED.
- `CancellationToken` checks are spread through preparation and render loops (e.g. SO:896, 926, 1406, 1449, 1943, 2351, 3654, 4294) and inside `SourceCover` loops (SC:46, 64, 180, 214) - MEASURED. Render throws OCE after building visuals but before commit (SO:4294) - MEASURED.
- `Clear` swaps the whole `StylePreparation`; an in-flight preparation keeps using the old object and still returns its result (SO:468, 890, 919) - MEASURED; the session must discard it by its own `version` checks (LTS:1500, 1512, 1547) - MEASURED.
- `UnusedInpainting` returns no unused regions when the frame or region tuple differs from the last render (SO:838-840, 847-858) - MEASURED.
- `DisplayFitsCurrent` rejects prepared styles measured at another DPI (SO:399-411); the session re-prepares in a loop (LTS:163-174, 220-232, 1505-1508) and skips renders (LTS:1402, 1512, 1687) - MEASURED.
- `RetainSizeCalibration` keeps size targets across a verified scroll only when frame sizes, DPI, counts and region sizes/revisions match (SO:580-595) - MEASURED.
- `UnderlyingVisualPixelsMatchAsync` returns false (forcing re-render) on any visibility, transform or bounds mismatch (SO:600-632) - MEASURED.
- Rollback: commit snapshots `rollbackChildren`, `rollbackOutcomes`, `rollbackCalibration`, `rollbackReveals` with `??=` (SO:4296-4300, 4317, 493); `ConfirmRender` drops the snapshot (SO:488); `RestorePrevious` restores it and also clears `captionCache` and `sourceCoverCache` (SO:694-728) - MEASURED. The live session calls `ConfirmRender` right after each successful `RenderPrepared` (LTS:1422, 747, 810) - MEASURED.
- Budget-denied floods are not cached and are retried on the next pass (SO:5750, 5850-5852 comment: "A balloon this pass had no budget to flood is retried on the next pass instead of keeping its lettering-only cover.") - MEASURED.

---

## 6. Failure modes

| Class | Raised | Handling | What the reader sees | Recorded | Cite |
|---|---|---|---|---|---|
| Per-passage layout failure (`SubtitleLayoutException` with region index, limit `caption-length` or `readable-placement`) | placement code, e.g. SO:2023, 3721, 4265 | `RenderCore` withholds the whole passage (and canonical/passage members) and reruns the full attempt (loop) | Source lettering stays visible for that passage; others publish; outcome `layout-failed` | `Trace.TraceWarning` (SO:1923); `Outcomes` (SO:4326-4330) | SO:1912-1926 - MEASURED |
| Title replacement incomplete | after an attempt | adds withheld reason `title-incomplete-replacement`, reruns | source kept | `Outcomes` `source-preserved` | SO:1898-1910, 4326-4328 - MEASURED |
| Whole-render budget limits (`placement-checks`, `background-pixels`, `cover-pixels`, `text-layout-work`, `caption-regions`) | SO:231, 238, 2101, 2025/2029, 2030 | propagates out of `RenderPrepared` | Session: `RestorePrevious` or `Clear` (LTS:445, 778-795, 1432-1438) | session trace + status message | MEASURED (overlay); handling per LTS lines cited - MEASURED |
| Empty translation for a ready region | SO:3661 (`InvalidOperationException`) | propagates; not a `SubtitleLayoutException` | depends on session catch (M1) | - | MEASURED (throw); session effect not traced here |
| Input validation (`ArgumentException`) | SO:794-796, 1946-1989, 2035-2036 | propagates | - | - | MEASURED |
| Arranged bounds mismatch | `DrawnCaptionBounds` SO:1865-1867 via `ValidateCaptionBounds` SO:1848 | propagates (after canvas already committed) | - | exception text | MEASURED; "after commit" INFERRED from SO:1843-1848 order |
| Window positioning / display affinity | SO:6723-6724, 6748-6749, 6755-6758 | throws `Win32Exception` / `InvalidOperationException` | translation stops (affinity message) | exception text | MEASURED |
| Preparation fault (deferred path) | inside `PrepareCaptionStylesAsync` | logged, deferred render skipped; previous render stays | earlier (geometry-only) styling remains | `Trace.TraceError("Caption preparation failed: {0}")` | SO:807, 1834 - MEASURED |
| Preparation fault (awaited by session) | same | propagates to session `await` | session-defined | session | LTS:1503, 1541, 1643 - MEASURED |
| Parallel display fit fault | `Parallel.ForEach` | single inner exception rethrown with original stack | as preparation fault | - | SO:1489-1491 - MEASURED |
| Unsafe cover / no cover | `CoverPolicy.Decide`, `SourceCoverForFrame` returns `None("unsafe-fallback")` / `FallbackSquare` / null | not an exception; downgraded cover | white square or visible source; `CoverKind`, `CoverReason`, `CoverComplete` in outcome | `Outcomes` | SO:71-90, 5963-6001, 4390-4393 - MEASURED |
| ICU / Uniscribe unavailable | SO:5379-5380, 5396, 5404, 5428-5429 | caught, fallback to unsegmented / no breaks | worse Thai wrapping | none | MEASURED |

No retries with back-off and no worker restarts exist in this slice; the only retry is the withhold-and-rerun loop (SO:1892-1927) - MEASURED.

---

## 7. Logging and telemetry today

| Sink | Format | Who sets it in live | Request/page id | Cite |
|---|---|---|---|---|
| `System.Diagnostics.Trace.TraceError/TraceWarning` | free text | always on; no listener configured in `src` (grep for `TraceListener`/`Trace.Listeners` finds none) | none | SO:807, 1834, 1923 - MEASURED |
| `PlacementTrace` (`Action<string>`) | free-text lines (`region=… fit size=…`, `page dimmed factor=…`) | never set in `src`; set by replay (RP:2249; tests/replay/Program.ProgressiveProcessing.cs:23) | region index only | SO:373, 2121, 2478, 3494, 3644, 3720, 4169 - MEASURED |
| `MeasuredWork` (`LayoutWork`: counters + per-stage ms) | in-memory object | never set in `src`; set by replay benches (tests/replay/Program.Performance.cs:336, 365; Program.LayoutBench.cs:121) | none | SO:178-197 - MEASURED |
| `FrameComparisonMeasured` | `FrameComparisonMeasurement` record | replay only (RP:2311) | none | SO:737-739, 775-780 - MEASURED |
| `Outcomes`, `CanonicalOutcomes`, `NewCaptions`, `LastRevealDurationMs`, `Style*` counters | in-memory, read by session/replay for status, evidence and `report.json` | n/a | region index | SO:249-250, 341-349, 364-372 - MEASURED |
| Session `Stage("render", {milliseconds, ready, regions})`, `Timed("preparation"/"style-evidence")` start/end | JSONL via `traceFlicker` (`flicker-trace-*.jsonl`) only when diagnostics dir + request files exist | session | `version` + `elapsedMs` per page pass | LTS:1339-1347, 1423, 251-268 - MEASURED |

The overlay itself has no page or request id; correlation is only through the session's `version` in its stage events - INFERRED from the table above. Per-render phase timings (R3, R9, R12, R16 …) are not emitted in live: `MeasuredWork` is null there - INFERRED.

---

## 8. Quality-critical ordering

Orderings that change the output:

1. **Display footprints are reserved before body captions.** Loop order `OrderByDescending(DisplayFit.Fits == true)`, comment "In-place display lettering reserves its source footprint before movable body captions." (SO:3651-3652) - MEASURED.
2. **Passage groups are placed top-to-bottom, then right-to-left, each becoming an obstacle for later groups** (`reserved.AddRange`) (SO:2531-2533, 2623; `trial` within a group SO:2578-2580) - MEASURED. Changing the order changes which caption gets contested paper - INFERRED.
3. **Lobes of one passage are chosen in sequence, each an obstacle for the next**, and publish atomically (all lobes or sticker for all): comments SO:3734-3736, 3745 - MEASURED.
4. **Body size calibration uses all regions' letter heights** (median, enlarged excluded, clusters) before any group is sized (SO:2522-2529, 2543-2551); calibration persists across renders via `bodyCalibration`/`sizeTargets` for stable sizes (SO:2061-2068, 4297-4299; comment SO:2405 "sparse style samples must not redefine it after a scroll") - MEASURED. A layout started per passage before all regions' covers exist would size differently - INFERRED.
5. **Covers are decided before placement** (`ResolvedCover` doc: "decided before any caption is placed", SO:32) and placement reads cover plans for container areas, anchors and neighbour paper borrowing (SO:3666-3685, 3484-3492) - MEASURED.
6. **Neighbour cover lending depends on processing order**: comment "shortcut: only siblings processed earlier in this pass can lend" (SO:5857) - MEASURED. Cover results can depend on region index order within a render - INFERRED.
7. **Neighbour protection**: a cover is clipped against other regions' sources and ready display footprints (SO:5884-5908, 5784-5792); readiness changes clip results (SO:2320 comment) - MEASURED.
8. **Withheld-passage retry rebuilds before covers** because another caption may have borrowed the rejected passage's paper (comment SO:1924) - MEASURED.
9. **Reveal order** is a reading order: top band of the capture (quarter heights), then right-to-left, then top (SO:503-507) - MEASURED.
10. **Preparation inside**: display/title roles before body (`OrderByDescending` role, SO:1004-1005) share one pixel budget, so order changes which regions get measured (SO:1003, 1067-1068) - MEASURED/INFERRED.

Orderings that look habitual (no output dependency found):

- `PrepareStyleEvidenceAsync` before `PrepareCaptionStylesAsync`: caption preparation needs the evidence as input (SO:817-818) - a real dependency - MEASURED; but most of caption preparation (roles, body size, inpaint proofs, source lettering) does not use targets (comment SO:962 "Translation batches change targets, but source measurements only change with source inputs or delivered pixels.") - MEASURED.
- Holding `captionPreparationGate` across the render (LTS:1478-1523) - no output dependency of batch N+1's preparation on batch N's render found - INFERRED.
- Full-frame `layoutPixels` copy and frame comparison on the UI thread (SO:2038-2113) - pixel work with no UI dependency - INFERRED.
- Running `UnusedInpainting` only after translation (LTS:1715-1721) - only the title/role parts need targets (section 3 item 3) - INFERRED.

---

## 9. What blocks overlap here

1. Body caption measurement builds real WPF `OutlinedTextBlock`/`Border` objects and measures them (SO:3507-3510, 2169-2244), and cached captions hold live `Border` instances (SO:360-362); that layout is tied to the UI thread (SO:1940). Only display fitting already uses thread-agnostic `FormattedText` (ThaiFaceMatcher.cs:261-456).
2. All overlay caches are lock-free `Dictionary` fields owned by the UI thread (SO:257-368), and `UnusedInpainting` reads them as the hand-off to cleaning (SO:833-875), so cleaning waits for a full render.
3. Cover plans (`SourceCoverPlan`, immutable, SC:11-298) are computed three to four times per page (preparation containers, body size, display ground, render) with no shared plan cache across the preparation/render boundary (SO:1749-1765, 1526, SSM:384-395, SO:5818-5852).
4. Cache invalidation is coarse: one `Cover` change or patch revision clears all cover and plan caches (SO:2076-2088, 6552-6563); one heading becoming ready clears all covers (SO:2344).
5. Every render rebuilds the whole canvas and can re-measure every earlier group (SO:4300-4309, 2535); the reveal diff depends on this full rebuild (SO:503-511).
6. Placement order is a sequential greedy pass over a growing obstacle list (SO:2531-2533, 2623, 3745, 3651-3652); passages cannot be laid out independently without changing results.
7. `lock (preparation)` serializes all preparation per frame (SO:894, 924), and the session's `captionPreparationGate` additionally serializes preparation with the UI render (LTS:1478-1523).
8. A per-render `RenderWorkBudget` (SO:1890-1891) and per-frame preparation budgets (SO:1003, 1558) are shared counters; splitting work across threads would change which regions hit the budget - INFERRED.
9. No per-phase timing or page id exists in live render telemetry (section 7), so any overlap design cannot yet be measured in the app without adding it - INFERRED.
