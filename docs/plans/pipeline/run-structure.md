# Pipeline run structure: design and plan

Status: proposal, written 2026-12-14 and revised the same day after two independent reviews and one verification pass (section 2.1). Nothing in this document is implemented. A later session executes it phase by phase.

Branch: `v25-pipeline`. It is `v24-split` at `b1fea0d` plus the .NET 10 move taken from `swarm/int` (section 9).

Labels used below. **Measured** means read from an evidence file or from the code. **Inferred** means it follows from measured facts. **Guess** means not verified.

## 1. The decision in short

Restructuring the run can take up to a quarter to a third off the time a dense page needs to settle, and up to about a fifth off the time until every caption is shown. Those are optimistic bounds; the plan commits to at least 18% and 12% (section 5.3). It cannot bring the first caption much earlier, and it cannot go below the text reader's own time. Anything faster needs model work, which this plan does not do.

| What the reader notices | Offline today, median of 12 dense views in two runs | Live read, two warm pages | If nothing waited (inferred) |
|---|---|---|---|
| First caption | 2.8 s | 3.5 s (the other page reused a caption at 3.2 s) | about the same |
| All captions shown | 7.4 s | 9.8 s and 11.2 s | 5.4 to 6.3 s offline |
| Page settled (cleaned art, final styling) | 9.7 s | 12.4 s and 13.8 s | 6.4 to 7.5 s offline |
| First caption on the first page of a session | 8.4 s and 8.6 s | 10.3 s | phase 0 sets a target |
| Page turn while the old page is still processing | not measured | not measured | old work stops at its next stop check |

The offline column is the app's own page order replayed on this branch (measured, section 2). The live column is one recorded read on an older build with a screen recorder running (measured, section 2).

The last column is arithmetic on the medians of measured parts (finding F14). The reader finishes at 4.7 s. The translation calls still open then would take 0.7 s if packed onto the four slots (0.2 to 1.7 s over the 24 samples), so 0.4 to 1.0 s is used. Laying out and drawing the last captions takes 0.3 to 0.6 s. After that the cleaning request takes 0.4 s, preparation with the cleaned patches 0.2 s and one final render 0.4 to 0.6 s.

The bound is optimistic. It leaves out the final preparation, title grouping and lettering recovery of the final list, which can run beside the last translations. It also leaves out a further translation round for passages that must wait for title grouping, the unused-set computation, and any slowdown of a model call when all four slots are busy. The targets in section 5.3 sit below the bound for that reason.

Today one page is processed in waves. A wave of translations must be delivered and drawn before the next batch of text is looked at. Each worker process takes one request at a time. Three measurements say what that costs.

1. When the reader has finished, every passage is readable. The page still needs 3.6 s to reach the cleaning request. In that time it sends six passages in two requests, the four slots are 39% occupied until the last translation returns, and it redraws the captions six times, which takes 1.8 s.
2. Overlapping the reader with the translator, as the app does now, finishes translating no sooner than running the two one after the other. The app's order ends at 6.5 s, the two stages alone at 5.7 to 6.2 s. Overlap only brings the first caption forward.
3. After the last caption appears, the page needs another 2.2 s to settle, and 0.4 s of that is the cleaning request.

The plan has four parts.

1. One page-pass runner, shared by the app and the replay harness, that owns its state and keeps UI work behind one interface.
2. Work that starts when its inputs exist, instead of when the previous wave has been drawn.
3. Workers that accept many small requests with ids and can cancel them.
4. One always-on event log and one fault policy.

What does not change: models, prompts, translation rules, layout rules, cleaning rules and the renderer. The Avalonia move is out of scope. The runner keeps UI work behind one interface, so that move replaces the implementation of the interface and not the runner.

## 2. Evidence: how a page runs today

### 2.1 Sources

`<qa>` is `D:\Codingspace\translater-window\.cache\implement-spec\qa`. `<tools>` is `<qa>\pipeline-design-20261214\tools`.

| Id | What | Where | Limits |
|---|---|---|---|
| R3 | Offline replay in the app's own order (`--processing-progressive`). 13 dense views of one chapter, this branch at `ab62aed`, .NET 10. | `<qa>\user-chapter-20261206\out-v25p-ab62aed-prog` | Two runs; the second is `-prog2`. No capture loop, no browser, no page turn. The first view is cold and is reported apart. The views overlap, so some passages come from the translation cache. |
| R1 | Offline replay with each stage alone (the default mode). Same views, same build. | `<qa>\user-chapter-20261206\out-v25p-ab62aed` | Two runs; the second is `-seq2`. Not the app's order (F12). Its translation span holds a process inventory of about 0.5 s (F13). |
| L1 | Live read of 2026-12-13, Best mode, 3840x2160. App trace, resource samples, per-view metrics. | `<qa>\live-20261213-net10\recording\run\` | One read. Built at `3931104` on `swarm/int`: its OCR worker and layout code are older than this branch (759 and 999 changed lines). A 4K screen recorder ran and reached 14 of 30 frames per second, so the machine was short of CPU. The trace stops at 512 events: three complete pages and one partial. GPU samples are 1.3 s apart. |
| R2 | Sprint 18 stage split and Python profile, 4 views, 5 runs. | `<qa>\sprint-18-20261212\perf\` | Older build. Stages alone. |
| M1 to M5 | Code maps of `b1fea0d`, one per slice. | `docs/plans/pipeline/maps/` | Read-only analysis by five workers, spot-checked against the code. No timings. Line numbers are those of `b1fea0d`. |
| V1, V2 | Two independent reviews of the first draft of this plan, against the code and the evidence. | `<qa>\pipeline-design-20261214\review\R1.md`, `R2.md` | 3 blockers and 22 major points. Each was checked against the code or the evidence before it was folded in. One was refuted by measurement (F2). Read both before changing a phase. |
| V3 | A verification pass over the revision: every earlier finding, about 80 citations, every number of sections 1 and 2. | `<qa>\pipeline-design-20261214\review\R3.md` | No blocker. 3 major points, all about a "Done when" that could not be checked, and 6 minor ones. All are folded in. It did not re-check F5 or the live per-batch figures of F2. |
| N10 | .NET 10 gate of this branch. | `<qa>\pipeline-design-20261214\gate-ab62aed\` | Section 9. |

Every number below from L1 and R3 comes from `<tools>\trace_milestones.py`. Every comparison of R1 with R3 comes from `<tools>\compare_orders.py`. Both print counts and times only, never page text. Their outputs are kept beside the tools folder (`live-20261213-milestones.jsonl`, `replay-prog-ab62aed-milestones.jsonl`, `replay-prog2-ab62aed-milestones.jsonl`, `compare-orders-ab62aed.txt`).

### 2.2 One dense page today

Offline, the app's order (R3). Milliseconds after the pass starts. 12 warm views with 24 to 44 detected regions, two runs, so 24 samples. Each row is the median of that milestone, so a column is not one view.

| Milestone | Median | Range | First view, cold, two runs |
|---|---:|---:|---:|
| OCR request sent | 36 | 35 to 49 | 102 and 101 |
| Regions detected | 1485 | 1256 to 1810 | 2306 and 2433 |
| First text batch read | 2112 | 1943 to 2522 | 3131 and 3274 |
| First translation request sent | 2419 | 2161 to 2965 | 4749 and 4897 |
| First caption shown | 2798 | 2360 to 3296 | 8423 and 8598 |
| OCR finished | 4708 | 2940 to 5972 | 4509 and 4663 |
| Last page translation finished | 6508 | 3551 to 8561 | 13614 and 13565 |
| Last new caption shown | 7380 | 4033 to 9287 | 14837 and 14758 |
| Cleaning request sent | 8001 | 4582 to 10271 | 14890 and 14812 |
| Cleaning reply received | 8846 | 4922 to 10811 | 16868 and 16803 |
| Scan result ready | 9188 | 5230 to 11108 | 17717 and 17672 |
| Final render done | 9684 | 5647 to 11876 | 18682 and 18577 |

With each stage alone (R1) the reader takes 4181 ms at the median (2983 to 5067) on the same views. The translator's span is 2010 ms (524 to 3473); it holds a process inventory of 533 ms, so the translator's own time is between 1471 and 2010 ms (F13).

After the reader's reply every passage is readable. What happens from that moment (measured, R3 and L1). "Cleaning request" here is the moment the pass reaches its cleaning step; the request itself leaves about 30 ms later (medians 7968 and 8001 ms).

| From the reader's reply | Offline median (range) | Live, two warm pages |
|---|---|---|
| Until the last translation finishes | 2.07 s (0.57 to 3.04) | 2.2 s and 3.4 s |
| Until the cleaning request | 3.58 s (1.62 to 5.08) | 3.9 s and 5.1 s |
| Translation requests sent | 2 (1 to 3) | 2 and 2 |
| Passages in those requests | 6 (2 to 9) | 4 and 8 |
| Slot occupancy until the last translation | 39% (17 to 51) | 28% and 44% |
| Caption redraws until the cleaning request | 6 (4 to 9), taking 1.85 s (1.02 to 2.86) | 6 and 10, taking 2.3 s each |
| Style evidence, preparation and lettering recovery | 0.39 s (0.20 to 1.41) | 0.40 s and 0.48 s |

Live (L1). Milliseconds after the scan starts. Stage events carry the time taken where the stage ran.

| Milestone | First page of the session, 33 regions | Warm, 28 regions | Warm, 36 regions |
|---|---:|---:|---:|
| OCR request sent | 308 | 83 | 101 |
| Regions detected | 3276 | 1986 | 1772 |
| First text batch read | 4313 | 2732 | 2520 |
| First translation request sent | 5538 | 2977 | 2713 |
| First caption shown | 10269 | 3179 (before any translation returned, so reused) | 3536 |
| OCR finished | 7704 | 6582 | 7013 |
| Last page translation finished | 15047 | 8812 | 10366 |
| Last new caption shown | 16235 | 9813 | 11244 |
| Cleaning request sent | 18390 | 10659 | 12171 |
| Cleaning reply received | 20056 | 10863 | 12339 |
| Scan result ready | 20866 | 11192 | 12664 |
| Final render confirmed | 23537 | 12434 | 13790 |

`live-metrics.json` for the same read, counted from the navigation key press: median first caption 5.54 s, median complete 14.92 s, peak GPU memory 5562 MB of 6144 MB, peak memory of the app and both workers together 3793 MB (measured).

### 2.3 Findings

**F1. The translator's slots are less than half used.**
Offline, slot occupancy over the translation window is 41% at the median (13 to 58%). A request is in flight for all but 0.77 s of the 4.0 s window (medians) (measured, R3, 24 view samples). Live the occupancy was 46%, 35% and 47% on three pages (measured, L1).
More than half of that window overlaps reading, when unread passages cannot be sent, so this number alone does not show waiting. F14 does. After the reader's reply, with every passage readable, occupancy is still 39%.
Read in code, one request is in flight at a time (`LocalTranslator.cs:21, 70`). Passages go out in waves, one per OCR snapshot. A wave must be delivered and drawn before the next snapshot is read (`LiveTranslationSession.cs:1582-1583, 1598-1601`). Maps M3 sections 2 and 3, M1 section 4.

**F2. In the app's order the reader is 14% slower than alone. The GPU is idle most of the time.**
Offline the reader takes 4.18 s alone and 4.67 s in the app's order at the median. Per view the ratio is 1.14 (0.97 to 1.22) (measured, R1 and R3, 24 view samples).
The end stamp is taken 3 ms after the worker's reply (3 to 6 ms), so the UI thread does not inflate this number offline. In the live read that gap was 8, 7 and 303 ms (measured).
The cause is not separated. The translator shares the GPU, and style evidence, preparation and redraws use the CPU beside the reader. Section 4.5 separates them.
In the live read mean GPU utilisation per page was 26%, 26% and 42%, maximum 79% (measured, L1, 10 to 19 samples per page, so coarse). Five text batches that ran while the translator model was active for more than half of the batch needed 111 to 195 ms per region. Two batches with the model mostly idle needed 53 and 57 ms (measured, L1). Seven batches on an older build with the recorder running are a lead, not a proof.

**F3. Part of the pass runs on the UI thread, and all drawing does.**
The main path of `TranslateFrameAsync` is awaited from the dispatcher without `ConfigureAwait(false)`, so its continuations resume there (inferred). The two progress consumers do not: `PumpProgressAsync` starts them with `Task.Run` (`LiveTranslationSession.cs:60`), so snapshot handling and passage delivery already run on the thread pool and enter the dispatcher through `InvokeAsync` blocks (`:1489, 1510, 1545`) (measured in code).
The UI thread redraws the captions 12 times per view at the median (5 to 16), which takes 2.6 s (1.3 to 4.0 s) (measured, R3). Live it was 16 and 20 renders taking 3.4 s on the warm pages, and 6 renders taking 7.0 s on the first page (measured, L1).
State that looks protected by the UI thread is in fact protected by one semaphore and by the order of the waves (`captionPreparationGate`, `:1378, 1478, 1537, 1639`). `GroupTitles` changes the passage list and the translation array from the pool inside that semaphore (`:1392-1395, 1544`).

**F4. After the last caption appears the page needs about 2.2 s more to settle.**
Offline: 2.21 s at the median (1.61 to 2.89 s). As medians of each step: 0.72 s pass before the cleaning request, the request takes 0.36 s (0.13 to 0.95 s), 0.24 s more pass until the scan result, and 0.61 s until the final render is done (measured, R3). Live: 2.6 s and 2.5 s (measured, L1).
Read against the code and one traced view, the first step is a forced full render of a page state that was already drawn (`:1526-1527`) and the unused-set computation. The third is preparation again with the delivered patches plus emphasis (`:1728-1737`). The last is pickup by polling plus one more full render (inferred).

**F5. The first page of a session is slow.**
Live the first caption came at 10.3 s against 3.5 s later (measured, L1). Offline it came at 8.4 s and 8.6 s against a median of 2.8 s (measured, R3, the first view of two runs).
Parts measured in L1: the first passage arrived 3.07 s after its request while its model call took 0.64 s. The first render took 1.48 s against 0.15 s. The first cleaning call took 1.67 s against 0.2 s. Regions were detected 2.97 s after the OCR request against 1.90 s and 1.67 s.
The same parts in R3, cold against the warm median: first passage 2.18 s after its request with a 0.37 s model call; first render 1.4 s against 0.25 s; cleaning request 2.0 s against 0.36 s; style evidence and preparation 3.6 s against 1.0 s; detection 2.2 to 2.3 s against 1.45 s.
The first-passage delay is probably the one-time SHA-256 of the 1.91 GB model file on the worker's main thread when the first passage is published (`local-model/worker.py:190-213, 380`) (inferred).

**F6. Stale work is not cancelled.**
A cancelled OCR request keeps running in the worker and the next request waits for its reply (`SpatialOcr.cs:498-504, 630-637`). The translator protocol has no cancel message. A cancelled request must drain before the next one starts and its results are dropped (`LocalTranslator.cs:76-81`, `LocalTranslator.Canonical.cs:256`). The cancelled batch also clears the whole translation cache (`LocalTranslator.Canonical.cs:261-263`). Navigation input does not cancel the scan in flight (`LiveTranslationSession.cs:288-303`). The cost per page turn has not been measured.

**F7. One scan at a time, and its result is polled.**
A scan starts only when `pending is null`. The loop notices a finished scan on its next pass, after one capture and `Task.Delay(100)` (`LiveTranslationSession.cs:655, 842, 883`).

**F8. Work is repeated.**
The balloon flood runs three to four times per page and its plans are never shared between preparation and render (M4 section 3, item 2). Covers are recomputed after cleaning although their inputs did not change (M4 section 3, item 5). Every OCR-side request copies the whole frame again, 33 MB at 4K (`SpatialOcr.cs:666-684`).

**F9. Most errors end the session.**
Any error reply kills the worker, and the next request cold starts it (`LocalTranslator.cs:134-139`, `SpatialOcr.cs:639-644`). Any scan exception other than cancellation or output limit leaves `RunAsync` (`LiveTranslationSession.cs:658-660`). The reader sees one status line. `src/Tsuzuki/Local` has 95 `catch` clauses. By the mapper's reading 14 are empty and 23 return a fallback without a record (M5 section 6.2). There is no global exception hook and no log file (`App.xaml.cs:10-21`).

**F10. Slow modes are silent and permanent.**
The translator can drop to a one-slot runtime for the worker's life (`local-model/worker.py:182`), and no app code reads `Parallelism`; only the replay harness does (`tests/replay/Program.RecordedTranslation.cs:31-33`). The recogniser moves to the CPU after a CUDA error (`local-ocr/manga_recognizer.py:58-69`), the detector too (`local-ocr/worker.py:138-141`). Worker stderr is buffered for the worker's life and shown only when it dies (`LocalTranslator.cs:303`, `SpatialOcr.cs:524`).

**F11. Telemetry is opt-in, capped and written on the UI thread.**
The trace exists only when a trigger file is present and stops after 512 events unless `progress-request` exists (`LiveTranslationSession.cs:257-268`). L1 lost everything after the fourth page started (measured: 512 records). OCR and translator request ids are separate counters. No id crosses into Python.

**F12. Neither replay mode ends in the app's state.**
The default path blocks on each step in turn, renders the page twice on fresh overlays, and times a PowerShell process inventory with a 2 s cap inside its spans (`tests/replay/Program.cs:2037-2139`, `Program.Reconstruction.cs:16-29`, `Program.ProcessingMeasurement.cs:98-104`). It also skips reading scope, title grouping and lettering recovery. Those are called only from `LiveTranslationSession.cs` (measured by grep).
On the first of the 13 views this default order leaves two translated regions without a caption and fails the coverage gate. The app's order joins the same two regions into one `lettering:` passage, re-reads them (`titleSubstitution.source` is `glyph-components`) and passes the gate on all 13 views (measured, R1 and R3).
An earlier statement in this project, that the whole pipeline runs serially, described this harness and not the app.
`--processing-progressive` runs the production `TranslateFrameAsync` but adds its own tail. It prepares again until `PendingInpaint` is false, maps emphasis again and renders with `schedulePreparation: false` (`Program.ProgressiveProcessing.cs:46-76`). The app's final render can schedule a deferred re-render instead (`LiveTranslationSession.cs:742-745`). The mode also never exercises revisit, rescan or staleness (`Program.ProgressiveProcessing.cs:38-43`).

**F13. Today's overlap brings the first caption forward and does not finish sooner.**
In the app's order the last translation finishes at 6.5 s at the median. The reader alone plus the translator alone take 6.2 s as measured. The measured translator span holds a 0.53 s process inventory, started on the first passage that arrives, which may overlap the translator's work or delay it. So the two stages alone take 5.7 to 6.2 s, and the app's order is later by 0.3 to 0.85 s at the median, in 20 to 24 of 24 view samples (measured, R1 and R3, two runs per order).
The first caption is where overlap pays: 2.8 s, against about 4.6 s if translation waited for the reader (inferred: 4.18 s plus one model call of about 0.4 s).

**F14. Most of the wait comes after the reader has finished.**
From the reader's reply to the cleaning request the page needs 3.58 s at the median (1.62 to 5.08). All text is readable in that time. It holds 2 translation requests with 6 passages, slots 39% occupied until the last translation, 6 redraws taking 1.85 s, and 0.39 s of style evidence and preparation. Seven or eight passages arrive after the reply at the median (2 to 12). Lettering recovery took under 1 ms on all 24 samples (measured, R3, table in 2.2).
Read in code, the waits are these. One snapshot is handled at a time, and its wave is awaited to the last passage and the last redraw before the next snapshot is read (`LiveTranslationSession.cs:1582-1583, 1598-1601`). Passages go in chunks of 16 and each chunk is awaited whole (`LocalTranslator.Canonical.cs:23, 130-139, 217`). The delivery loop holds new arrivals for up to 100 ms after a redraw (`LiveTranslationSession.cs:1473-1477`). Each redraw runs on the UI thread inside that loop, under the semaphore the next snapshot needs.

**F15. Normal use keeps nothing on disk, but any build can be told to save the page.**
Read in code on 2026-12-15. A session writes one file by itself, the settings: languages, paths and style choices (`LocalWindow.cs:407-426`). Both worker scripts open files only to read (measured by grep). `llama-server` runs with prompt caching off and no slot save path, and its stderr stays in a 100-line memory buffer (`native_server.py:38, 54-66, 92-96`). The caption window is excluded from screen capture, and the session stops if that cannot be set (`SubtitleOverlay.cs:6756-6759`).
The exception is the QA hooks, which are in every build. The session always gets the folder `<root>\.cache\live-qa` (`LocalWindow.cs:319-320`). A file named `request` there makes it save the captured page, the caption layer, the composed page and a JSON with the recognised text and the translation of every region, once per file (`LiveTranslationSession.cs:931-1100`). `progress-request` saves caption layers as they appear (`:969-987, 1108-1121`). `trace-request` saves the text-free trace and up to six pairs of captured frames (`:249-287, 467-475`). So collecting translated pages needs a file in a folder, not a code change. Invariant Q13 and appendix decision 6 answer this.

**Possible defect, not verified.** The overlay's deferred re-render uses a fresh preparation that was never given emphasis (`SubtitleOverlay.cs:1829-1841`), so accent colours may be lost after a deferred cleaning re-render in the app. It needs `PendingInpaint` (the preparation budget overflows) or changed targets. It did not occur in R3: all 26 final renders report `pendingInpaint` false and `artPreparationPasses` 0 (measured). Whether live pages hit it is a guess. Phase 1 forces the condition in a check or drops the claim.

## 3. Goals, non-goals and invariants

### Goals

1. Stages overlap wherever data allows. No step waits for a wave to be drawn.
2. Lowest time to first caption, to all captions, and to a settled page, with no loss of quality.
3. One ordered record of every pass: what ran, for which page, how long, and what failed.
4. A failure costs the smallest possible unit: one passage, one patch, one pass. Not the session.
5. The app and the replay harness run the same code path to the same final state, so an offline result describes the app.

### Non-goals

- The Avalonia move, a new renderer, or layout off the UI thread. The layout code builds WPF text objects (`SubtitleOverlay.cs:3507-3510`). It stays where it is.
- Any model, prompt, quantisation or slot-count change.
- Any change to translation, layout or cleaning rules.
- Processing content that is not on screen. The app sees only captured pixels.

### Invariants

A change that breaks one of these stops the phase.

| # | Invariant | Source |
|---|---|---|
| Q1 | A passage is translated only when all its blocks are read, in source order, as one prompt. | `CanonicalTranslation.cs:91-96`; standing rule "connected lobes are one passage" |
| Q2 | Style evidence and preparation of the whole page come before title grouping. Grouping comes before translating the grouped regions. Before the final pass only `TitleLettering.TranslationCandidates` are translated. | `LiveTranslationSession.cs:1387-1397, 1448-1449`; `SubtitleOverlay.cs:938, 964-966` |
| Q3 | Lettering recovery comes before translating the regions it changes. The changed set is known only after the reply. | `LiveTranslationSession.cs:1654-1676`; `SpatialOcr.cs:117-133, 159` |
| Q4 | If the final OCR list differs in count from the progressive one, earlier passages are dropped and translated again. With an equal count the final list replaces the progressive regions in place and held passages are kept. | `LiveTranslationSession.cs:1603-1614` |
| Q5 | All lobes of one passage publish together. | `SubtitleOverlay.cs:3734-3745`; `docs/plans/reading-quality-performance.md:100` |
| Q6 | Layout stays one sequential pass over the ready captions: display lettering first, then groups top to bottom and right to left, body size from all regions. | M4 section 8 |
| Q7 | The set of cleaning requests and the protected regions sent with them equal what the present order produces. | Section 4.6 |
| Q8 | A result is shown only if the page generation is still current and the source pixels still match. | `LiveTranslationSession.cs:678-702` |
| Q9 | The prompts sent for a given OCR output are the same set as today, each sent once. | Section 5 |
| Q10 | Peak GPU memory does not rise by more than 100 MB, and 512 MB stays free, whichever is tighter. Memory of the app and its workers does not rise by more than 150 MB. Offline this is judged against the peaks phase 0 records on T1 with `tests/replay/measure-resources.ps1`. Live it is judged at T5 against the 2026-12-13 read, where the peak was 5562 of 6144 MB, so the room is about 70 MB. | 6 GB GPU and 14 GB RAM host; `reading-quality-performance.md:185-194` |
| Q11 | A translation in flight is applied only if its passage still stands in the current region list: the same member indices, and for each member the same bounds, content revision and passage id. After a count change Q4 governs and every earlier delivery is refused. Today the order of the waves guarantees this and delivery checks only the generation. | `LiveTranslationSession.cs:60-64, 1491, 1500, 1494-1497` |
| Q12 | Emphasis for a region with coloured body lettering and no flat ground is mapped from accents measured on the delivered cleaning patch. | `SubtitleOverlay.cs:1012-1014, 1052-1053`; `LiveTranslationSession.cs:82-83, 1728-1737` |
| Q13 | Page content stays in memory. From phase 0 on, a build made without the QA property writes no page pixels, no source text and no translation to disk, in the log or in any other file, and holds none of the QA writers. | F15; section 4.10; appendix decision 6 |

The user's standing rules in `docs/plans/reading-quality-tasks/implementation-handoff.md` and `AGENTS.md` apply unchanged.

## 4. Target design

### 4.1 Terms

- **Session.** One Start to Stop. Owns the workers, caches and the log.
- **Page generation.** The counter that today is `_version`. It rises whenever the page on screen may have changed.
- **Pass.** One run of the pipeline over one captured frame. A generation can have more than one pass (a rescan).
- **Region-list revision.** A counter inside a pass. It rises whenever the region list changes: a new progressive snapshot, a count change, a regroup, lettering recovery, the final overwrite.
- **Item.** The smallest unit a lane executes: detect one frame, read one batch of crops, translate one passage, clean one request, lay out and present one page state.
- **Lane.** A resource with its own limit and its own queue.

### 4.2 Lanes

| Lane | Runs | Limit | Order within the lane |
|---|---|---|---|
| `ocr` | Python OCR worker: detect, read batches, verify titles, recover lettering, clean | one request at a time; cancellable between batches and between detection steps, not inside a model call | current generation first; within a pass detect, read in reading order, verify titles, recover lettering, clean |
| `llm` | `llama-server` behind the Python shim: translate a passage, translate an emphasis span | four slots | current generation first; passages in reading order before emphasis |
| `cpu` | thread pool: cover plans, style evidence, caption preparation, lobe distribution, fingerprints, patch decode | bounded, start at 4 | by pass, then reading order |
| `ui` | dispatcher: build and commit visuals, reveal, status, window calls | one | newest page state wins; queued states collapse |
| `io` | event log writer | one | never blocks another lane |

### 4.3 What each step needs

A step may start as soon as every input in its row exists. "Frame" means the immutable pixel buffer of rule S4.

| Step | Needs | Does not need |
|---|---|---|
| Detect | frame, reading scope or chrome bands | |
| Read batch k | detected regions, frame | other batches |
| Publish the progress frame to the capture loop | first snapshot, its fingerprints and proofs | translations |
| Cover plan of a region | frame, detected regions | text, translation |
| Style evidence of a region | frame, the region with its text, ownership masks | translation |
| Caption preparation | evidence of the whole page, targets so far | all translations |
| Title grouping | preparation of the whole page; it is a page-level barrier inside each snapshot | |
| OCR proofs | the region list after grouping and after recovery | |
| Translate passage p | all blocks of p read; the region list filtered by reading scope; Q2 and Q3 satisfied for p; the translator warmed | any other passage |
| Lobe distribution of p | whole Thai text of p | other passages |
| Present | newest page state, a preparation that fits the current display | a render of every intermediate state |
| Size-calibration carry-over | the previous frame and the regions verified on it | |
| Cleaning request | the region list after lettering recovery, the render-state decision of section 4.6 | Thai text |
| Emphasis of p | translation of p, the accents of p's regions (Q12 says when those need the cleaned patch) | |
| Final present | cleaned patches, preparation made with them, emphasis, the scroll alignment of the result | |

### 4.4 Scheduling rules

- **S1. Work-conserving.** If a lane has a free place and an item whose inputs exist, the item starts. No item waits for a wave to be delivered or drawn. The one exception is the number in section 4.5.
- **S2. Order by reader value.** First caption, then the remaining captions in reading order, then cleaning, then emphasis.
- **S3. Cancel by generation and by passage.** Every item carries its generation and its region-list revision. When the generation moves, queued items are dropped at once and running items stop at their next stop check. When a passage changes or disappears, its job is cancelled and its result is refused (Q11). Nothing drains. No cache is cleared because of a cancel.
- **S4. One writer, immutable inputs.** The state of a pass is changed by one loop that reads a channel. Other code sends it messages and receives immutable snapshots. This covers the state that today is shared without a single owner:
  - `_version`, a plain `int` read throughout the pass (`LiveTranslationSession.cs:151`). It becomes the published generation.
  - The progressive region and translation arrays, handed to the capture loop by reference and then changed in place (`:1564-1574`, then `:1395, 1497, 1561, 1614, 1662`). Page states sent out are copies.
  - Capture-loop state read and written through `provisionalCurrent`, `recognized` and `accepted` (`:861-867`).
  - `StageTrace`, set per pass on the two session-wide worker clients (`:1348-1349`). Sinks are passed per request.
  - The one `ChromeEvidence` object shared across passes (`:867, 1591`).
  - `stylePreparation`, swapped by `Clear()` while a pass may still hold the old one (`SubtitleOverlay.cs:468, 890, 919`).
  - The source pixels. Today the pass frame is one `System.Drawing.Bitmap` that every reader locks in turn (`LiveTranslationSession.cs:1747`, `SpatialOcr.cs:528, 675`), and GDI+ refuses a second lock. Lanes read one immutable buffer instead, made once per pass.
- **S5. Budgets, not surprises.** Queues are bounded and wait when full. The current behaviour of throwing when more than 64 passages are in flight (`LocalTranslator.Canonical.cs:174-175`) becomes waiting.
- **S6. Idempotent present.** A present whose inputs equal the last committed present does nothing. Equal means all of: the same frame instance, capture location, region list (bounds, passage fields, content revision, cover), targets, canonical passages, the same prepared-styles instance, and no other overlay render, rollback or clear since.

### 4.5 Two models on one GPU

The `ocr` and `llm` lanes share one GPU. Offline the reader is 14% slower in the app's order than alone, and the cause is not separated (F2). Overlap is also what brings the first caption forward by about 1.8 s (F13). So the design keeps free overlap and builds no arbitration between the two processes.

It adds one number, `llmJobsWhileOcrActive`, from 0 to 4, default 4. It is how many translation jobs may be in flight while a recognition or lettering-recovery request of the current pass is in flight.

- Value 0 is the control "no translation beside the reader". It is not "each stage alone": evidence, preparation and redraws still run beside the reader, and the passage set is the app's (F12). The gap between value 0 and value 4 in the same runner is the translator's share of the reader's slowdown.
- The reader's time is taken from the worker's own timings (phase 0 item 2).
- The shipped value is the one with the earliest last caption on scenario T1 that does not make the first caption later, by the "not worse" rule of section 5.2. Phase 4 sweeps the values.
- One guard. If the reader on T1 becomes more than 10% slower than its phase 0 time at the chosen value, stop and report.

### 4.6 Cleaning and emphasis: what cannot simply start early

Three of the five code maps suggest starting cleaning right after OCR, because the cleaning request takes no translation. The code shows this would change the patches.

`InpaintFrameAsync` builds its request from the `unused` set (`SpatialOcr.cs:164-204`). That set removes requests and also adds them. A part the worker classified as not needing a patch is requested anyway unless the renderer proves it unused. Skipped parts become protected regions for their neighbours, so the set changes the pixels of other patches. The set comes from the last render's cover cache and layout outcomes (`SubtitleOverlay.cs:833-875`). It is empty unless that render used this pass's frame instance (`:838-840`).

Emphasis cannot simply run beside cleaning either. Accents of coloured body lettering with no flat ground are measured on the delivered patch (Q12), and today emphasis is mapped on the preparation made after cleaning (`LiveTranslationSession.cs:1728-1737`).

So Q7 and Q12 hold, and the design removes the waste around the request instead (F4).

- The forced render before the cleaning request is skipped when rule S6 says its inputs equal the last committed present.
- The unused set is computed on the UI thread in the same dispatcher item as the render it reads.
- Where today's order would not render (a rescan whose passages are already shown, motion suppression, a display-fit mismatch, masks off: `LiveTranslationSession.cs:1401-1412`), the new order does not render either, and the unused set stays what it is today.
- The scan result is picked up by continuation, not by the next poll.
- Emphasis for a passage may start before the cleaning reply only when no region of the passage has both accent lines and a coloured body (`AccentLines`, `HasBodyColour`: `SubtitleOverlay.cs:983, 1052`). Both are read from the source frame, so the test is known before the reply. Every other passage keeps its emphasis after cleaning. Check E8 confirms the result is equal.

The cleaning request itself takes 0.36 s at the median offline and 0.2 s on the two warm live pages (measured, R3 and L1), so sending it earlier on a prediction could save at most that. It is listed under candidates, not planned.

### 4.7 Worker protocol, version 2

Both workers keep JSON lines over stdin and stdout. The change is the envelope.

```
to worker:   {"v":2,"id":17,"gen":42,"op":"translate","prio":3, ...}
to worker:   {"v":2,"op":"cancel","ids":[17]}
to worker:   {"v":2,"op":"cancel","before":43}
from worker: {"id":17,"ev":"progress", ...}        zero or more
from worker: {"id":17,"ev":"result", ...}          exactly one terminal event per id:
             {"id":17,"ev":"error","code":"...","message":"..."}       result, error or canceled
             {"id":17,"ev":"canceled"}
stderr:      {"id":17,"gen":42,"ev":"t","stage":"generate","ms":485}   telemetry only, never protocol
```

Rules.

- Every reply line carries the id. A reader loop in C# routes by id. Nothing is matched by position. This includes the replies that carry no id today (`{"canceled":true}` and `{"unloaded":...}`: `local-ocr/worker.py:3366-3370`, `SpatialOcr.cs:1099-1101`).
- The worker reads stdin on its own thread at all times. The OCR worker already does (`local-ocr/worker.py:3346-3358`). The translator worker does not (`local-model/worker.py:443`).
- One lock guards stdout in each worker, because more than one thread will write.
- Cancel is idempotent and targets ids or generations. A cancelled caller returns at once. It does not wait for the worker.
- An error reply fails that id only. It does not kill the worker.
- Retries are new jobs sent from C#. The worker's own stricter retry after an output-limit stop stays (`native_server.py:192-194`); C# validation accepts `attempts` 1 to 2 (`LocalTranslator.cs:251-253`).
- A frame mapping is released only on the terminal event of the id that uses it. Today the reply task owns it until the reply is drained (`SpatialOcr.cs:553`). The worker opens the mapping by name, and Windows would hand it a new zero-filled one (`local-ocr/worker.py:963-965`).

**Translator worker.** One passage is one job. A long-lived pool of four threads takes jobs from a priority queue and feeds the four slots, so a slot is refilled the moment it frees. Changes this needs, each read in the code:

- A failed job must not close `llama-server`. Today any failed job does (`native_server.py:219-229`). The same request or the next one then falls back to the one-slot runtime and stays there for the worker's life (`local-model/worker.py:67-71, 180-183, 357-362, 408-413`) (inferred from the code, not run). C# hides this today by killing the worker on every error. Only a failed health check may close the server.
- Reply metadata and job timings become per job. They are per request today (`local-model/worker.py:289, 334`, `native_server.py:207, 214`).
- The engine swap (`_fallback_from_native`, `close`) takes a lock and happens with the pool drained. The legacy runtime runs with a pool of one.
- The cache gets a lock (`local-model/worker.py:267-280`).
- Tokenisation moves into the job; today every job is tokenised before any is dispatched (`:337-356`). The asset hash moves to warm-up.
- Cancelling a queued job drops it. Cancelling a running job closes its HTTP request. Whether `llama-server` then frees the slot at once has to be tested (phase 2). If it does not, the job finishes and its result is dropped, which still blocks nothing else.

**OCR worker.** One request at a time stays, because the detector keeps per-request state on itself (`local-ocr/worker.py:147-151, 213, 220, 3085-3088`). Requests queue by priority.

- Cancel state becomes per request. Today it is one worker-wide event, set only by an exact `{"cancel":true}` or `{"unload":true}` line (`:3346-3370`).
- The recognition loop already checks a stop flag between batches (`:3553, 3562, 3625`). Detection and its post-processing have no check (`:3490-3534`) and take 1.45 s at the median (measured, R3). Stop checks go between the post-processing steps. The model call itself cannot be interrupted.
- A cleaning request reads masks that the recognition request of the same frame stored in the worker (`:3417, 3466-3474, 3722-3723`). They do not survive a restart (section 4.11).

**C# side.** One class owns a worker process: start, warm-up, the id map, cancel, the stderr pump, restart. `SpatialOcr` and `LocalTranslator` keep their public methods and lose their private protocol code.

Deleted by this change: `recognitionGate`, `LocalTranslator._gate`, `pendingDetectorReply`, `_pendingResponse`, the drain loops, `StopWorker` on every error, `InvalidateCanonicalCache` on cancel, the positional fields (`index`, the `translations` and `canonical` arrays, `batch.Work[index]`: `LocalTranslator.cs:177-224`, `LocalTranslator.Canonical.cs:135, 243-257`), the chunk loop of 16 with its whole-chunk wait (`LocalTranslator.Canonical.cs:130-139, 217`), and the wait on cancelled jobs with the same key (`:154-164`). A cancelled job never writes the cache.

The recorded translator transport used by check E5 speaks protocol 1 by position (`tests/replay/fixtures/recorded-translation-worker.py:181-184, 224-235`). It is ported in the same phase.

### 4.8 The runner in code

Target shape. Names may change; the boundaries should not.

| File (in `src/Tsuzuki/Local`) | Holds | Comes from |
|---|---|---|
| `PagePass.cs` | One pass as a set of tasks joined by data, the single-writer state loop, the region-list revision, the publication calls, the tail (cleaning, preparation with patches, emphasis) | `LiveTranslationSession.TranslateFrameAsync` and its local functions (lines 1329 to 1743) |
| `WorkerChannel.cs` | Protocol v2 client and process supervision | private parts of `SpatialOcr.cs` and `LocalTranslator.cs` |
| `EventLog.cs` | Section 4.10 | `TraceFlicker`, `Stage`, `Timed`, `StageTrace` |
| `Fault.cs` | Section 4.11 | scattered `catch` clauses |

`LiveTranslationSession` keeps the capture loop, change detection, scroll and restore. It starts a pass, cancels it and receives its page states.

`PagePass` holds no window, no dispatcher and no visual. It reaches the overlay through one interface. Read against today's calls, that interface needs all of these:

- set the status line (`LocalWindow.cs:319`; an existing check requires the dispatcher: `tests/layout-hold/Program.cs:584, 609`);
- prepare style evidence, caption styles and recovered evidence (`SubtitleOverlay.cs:877-916`);
- say whether a preparation fits the current display;
- carry over the size calibration (`SubtitleOverlay.cs:583`, `VerifyAccess`);
- present a page state with rollback and confirm, returning the layout outcomes and the reveal list. The "still current" test runs on the UI thread in the same item as the render;
- compute the unused set (section 4.6);
- clear;
- export live evidence (`VerifyAccess`).

The frame stays the frozen `BitmapSource` the overlay uses today, because the overlay's caches key on that object (`SubtitleOverlay.cs:838-840`). It is the one WPF type the pass holds, as an opaque handle beside the pixel buffer of rule S4.

The replay harness calls the same `PagePass` and takes its final state with no tail of its own (F12). Its default step-by-step path and its two extra renders are deleted, and the process inventory moves outside the timed spans.

Callers bound to today's method move in the same step: the reflection on parameter 14 of `TranslateFrameAsync` (`tests/unreadable/Program.cs:458-460`), the direct and reflected calls (`tests/layout-hold/Program.cs:1703-1705, 1776`, `tests/replay/Program.ProgressiveProcessing.cs:38-43`), and the two other modes that use `ReconstructAfterRender` (`tests/replay/Program.ReconstructionChecks.cs:93`, `Program.ReconstructionMemory.cs:55`).

### 4.9 What the reader sees

- A caption appears when its passage is translated and laid out. Captions keep appearing one by one or in small groups, in reading order within one render.
- A passage publishes whole (Q5).
- The cover under a caption is the fast cover first. The cleaned patch replaces it when it arrives.
- A passage that fails keeps its source lettering visible. It never gets a blank plate.
- A slow mode shows a short persistent status. A restart shows a status and the page continues.

### 4.10 Event log

Always on. Local only.

- **Where.** `%LOCALAPPDATA%\TsuzukiLocal\logs\session-<utc>-<pid>.jsonl`. Rotate at 32 MB. Keep the newest 100 sessions (the user, 2026-12-15). The settings file lives in the same folder since the rename of 2026-12-15 (copied once from the old folder on first start). The log is for program errors and timing, not for translation content.
- **How.** A bounded channel and one background writer. On overflow it drops `debug` events and counts them. It never blocks a lane and never runs on the UI thread. It flushes every 250 ms and at once on `error`. An environment variable turns it off, for measurement only.
- **One line.**
  `t` (ms since session start, monotonic), `utc`, `seq`, `lvl` (debug, info, warn, error, fatal), `src` (app, ui, ocr, llm, llama), `ev` (dotted name such as `pass.start`, `ocr.detect.end`, `llm.job.end`, `present.end`, `worker.restart`, `fault`), `session`, `gen`, `pass`, `rev` (region-list revision), `id` (item), `region` or `passage`, `ms` for `.end` events, `data`, and `err` (`class`, `code`, `message`, first stack frames) on faults.
- **Privacy (Q13).** No source text, no translated text, no pixels, no window title and no URL, in any build. Passages appear as their `sourceRevision` hash and regions as their index. No switch adds text. A run that needs the text takes it from the evidence export of a QA build and joins it to the log by `gen` and region index.
- **Free text.** The writer filters every string value it serialises. It replaces each run of non-ASCII characters and each quoted span with its length, replaces the user-profile path with `~`, and cuts at 500 characters. Exception messages and worker lines that are not protocol JSON are the known carriers of page text. A known limit is that unquoted Latin page text inside a message passes, and English is a selectable language today (`LocalWindow.cs:59`). Check E9 searches for it.
- **Workers.** Each Python worker writes JSON lines with the item id to stderr. C# forwards them line by line as they arrive. Lines that are not JSON are logged as text through the same filter. `llama-server`'s own stderr stops today in a 100-line buffer inside the translator worker (`native_server.py:38, 92-96`); the worker forwards those lines too.
- **Resources.** While a pass runs, one sample per second: memory of the app and each worker. GPU memory and utilisation are added if the probe costs less than 1% of a core.
- **Timing has one source, the files keep their shape.** The QA trace file, which only a QA build writes (Q13), and the replay `report.json` take their timing values from the log's events. Their fields are a contract with existing tools and do not change:
  - trace lines: `reason`, `version`, `tickMs`, `utc`, `detail`, `regionCount` and `translatedCount` on every line, and the reasons `inference-start`, `render-progressive`, `render-complete`, `render-restored`, `clear-*`, `suspend-*` (`tests/live-metrics.py:36, 53-54, 71`);
  - report: top-level `succeeded`, `failure`, `sampleCount`; events with `trial.order`, `trial.fixturePath`, `trial.trialClass`, `observedUtc`; `trial-end` with `data.succeeded`; the `pipeline-*` envelope `{utc, elapsedMs, detail}`; `translation-runtime.observedParallelism` (`.agents/skills/verify-tsuzuki/gates.py:42-55, 405-411`).
- **The live evidence export stays its own writer, in a QA build only (Q13).** It holds text and images, which the log must not hold, and `tests/live-qa.ps1:184-199` polls its `phase` (`TryWriteLiveEvidence`, `LiveTranslationSession.cs:931`; `tests/replay/check-live-evidence.py:14-20, 95-124`). The 512-event cap on the trace goes away.
- **A reader for it.** `tests/pipeline-timeline.py` folds a session log into one table per pass: the milestones of section 2.2, lane busy time, slot occupancy, time with a free slot and a ready passage, UI-thread busy time and faults. `tests/pipeline-equivalence.py` compares a replay with recorded baselines for the equivalence checks of section 5.1. The two replace `<tools>\trace_milestones.py` and `<tools>\compare_orders.py`, which read today's two formats.

### 4.11 Fault policy

| Class | Examples | What happens | What the reader sees |
|---|---|---|---|
| `item` | one passage hits the output limit or returns nothing; a reply fails validation for one id (provenance, configuration digest, `attempts`: `LocalTranslator.cs:105-110, 251-253`); one passage cannot be laid out; one patch is rejected | that item gets an outcome; the pass continues; the worker stays up on four slots | the other captions; source lettering for that item |
| `transient` | a job passes its deadline; an HTTP error from `llama-server` | retry the item once, as a new job | a short delay |
| `worker` | process exit; a line that is not protocol; a second transient failure | restart the worker with backoff (0.5 s, 2 s, 8 s; three restarts in five minutes), warm it, then resend only the items of the current pass that have no terminal event. After an OCR-worker restart the frame's cleaning masks are gone, so cleaning for that pass reports missing with a reason | "restarting" status; captions continue; that pass keeps the fast cover |
| `pass` | the progressive geometry contract breaks; pixels changed under the pass | drop the pass, keep the previous captions, scan again, at most twice as today (`LiveTranslationSession.cs:820`) | previous captions or the source |
| `slow` | translator on one slot; detector or recogniser on CPU after a CUDA error; cleaner unavailable | not an error: log the change and show a persistent status. Try the fast path again only between passes, at most once in ten minutes and three times per session | slower, still working |
| `fatal` | model files missing; restart budget used up; display affinity cannot be set | stop the session with a message that names the log file | a clear message |

Notes read in the code.

- A job deadline does not exist today. The worker's HTTP timeout is 180 s per attempt and C# has none (`native_server.py:98`). The deadline is ten times the phase 0 99th percentile of that item kind, and at least 10 s.
- A CUDA out-of-memory in the OCR worker is not `transient`. The worker turns it into the CPU mode by itself, for its life (`local-ocr/worker.py:136-141`, `manga_recognizer.py:58-69`). Trying the fast path again there means a worker restart between passes.
- Trying the fast path again on the translator means starting `llama-server`, which can wait up to 120 s for the model (`native_server.py:108-135`). Hence the limits in the table.
- A passage already shown is never translated again by a resend. A second translation can differ in wording and would replace the caption (`LiveTranslationSession.cs:1494-1495`).

Also:

- Hooks for `AppDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException` and `Application.DispatcherUnhandledException`. Each logs `fatal`, flushes and stops the session cleanly.
- Every `catch` either rethrows or logs a `fault` with a class. A check in `tests/check-all.ps1` fails on a new empty `catch`. Existing ones start on an allow-list that only shrinks.
- A stall event when a lane has ready work and makes no progress for 10 s.

### 4.12 Memory

- At most one active pass and one retiring pass. A retiring pass releases a frame when the last id that uses it has its terminal event (section 4.7).
- No new full-frame copy per pass beyond the one buffer of rule S4. Today one pass holds about six copies of a 33 MB frame (M1 section 5, M4 section 4).
- The translator's memory is fixed by its four slots. The OCR worker still runs one model at a time. So overlapping the two processes more does not raise peak GPU memory (inferred). Q10 checks it.

## 5. How each phase is proved

### 5.1 Equivalence checks

| Id | Proves | How | Exists |
|---|---|---|---|
| E1 | Layout is unchanged | Model-free layout of 205 saved views, compared caption by caption. Expect `views 205 changed 0`. | Yes: `layout_full.py`, `layout_full_diff.py` |
| E2 | Named checks still pass | `tests/check-all.ps1` in the GPU lane. 22 pass lines today; the count rises as checks are added. | Yes |
| E3 | The same prompts reach the translator, once each | Per pass, the multiset of (`sourceRevision`, sheet suppressed or not) sent equals the baseline's for the same OCR output, with no duplicate. The sheet flag changes the prompt (`local-model/worker.py:186-188, 345`). | Phase 0 |
| E4 | OCR output is unchanged | Per view, regions (bounds, text hash, passage fields) equal one of the baseline runs. Five baseline runs establish what varies by itself. | Phase 0 |
| E5 | Captions are unchanged when translations are fixed | Replay with the recorded translator transport (`tests/replay/Program.RecordedTranslation.cs`, the `REPLAY_RECORDING_*` variables), then compare view JSON. | Partly; the transport is ported in phase 2 |
| E6 | Cleaning is unchanged | Per view, the set of delivered patch keys and missing reasons equals the baseline. Also on a rescan and on a motion-suppressed pass once the harness can drive them. | Phase 0, extended in phase 1 |
| E7 | The three-part release gate holds | GPU replay in the app's order: `report.json` `succeeded` with the expected `sampleCount`; coverage gate with no new failing region; cleaning and translation read by the sprint `qa-grader`. | Yes |
| E8 | Emphasis is unchanged | Per region, the accent list and the accent-to-Thai mapping equal the baseline. | Phase 0 |
| E9 | No page content on disk outside a QA build (Q13) | `tests/check-all.ps1` checks statically that the assembly built without the QA property holds no QA writer, and that every disk write in `src/Tsuzuki/Local` and in the worker scripts is inside the QA block or on an allow-list of the settings file and the log. After each replay the gate runs a script that parses every line of the session log. It fails if any string value holds a non-ASCII character, or a recognised text or a translation of twelve or more characters from that run's view JSON. | Phase 0 |
| E10 | Measured styles are unchanged | Per region, what was measured of the lettering equals a baseline run that read the same text. | After phase 5 |

Translator wording varies from run to run (`docs/agents/reading-qa/README.md`). A wording difference under the live translator is therefore not a failure of E3 or E5. A quality claim still needs the grader.

### 5.2 Timing protocol

- **Scenarios.**
  T1: the 13 dense views, app order, warm (the first view is reported apart).
  T2: 20 sen-dev views picked once by region count (5 each of 1 to 4, 5 to 8, 9 to 16, 17 and more) and then frozen.
  T3: cold, a fresh process and the first view, five times.
  T4: a page turn into a dense view, at 0.5 s (inside detection) and at 3.0 s (inside recognition). Time to the next page's OCR start and first caption. Needs the harness to drive generations (phase 1).
  T5: a live read. It needs the user's fresh OK each time and is the last gate only.
- **Method.** Five runs per side, alternating sides. Report median and range. Name what limits the number. Confirm the work happened: `sampleCount`, `observedParallelism` 4, caption counts equal on both sides, zero faults. One run is a ballpark and is labelled so.
- **What the runs can resolve.** Two identical runs of T1 differ per view by 1.4% at the first caption, 2.0% at the reader's end, 3.7% at the last caption and 2.6% at the final render (medians; up to 11%) (measured on the two R3 runs). A claimed gain under 5% needs the five-run median over all views.
- **Not worse.** The candidate's five-run median over all views is not above the baseline's by more than the spread of the baseline's own five runs.
- **Control.** After every phase, T1 also runs once with `llmJobsWhileOcrActive` 0 (section 4.5).
- **Numbers per pass.** Time to first caption, to last new caption, to pass end. The reader's time from the worker. From the reader's reply to the cleaning request. Slot occupancy. Time with a free slot and a ready passage. UI-thread busy time. Peak GPU memory and peak memory of the app and workers. Fault count.

### 5.3 Targets

Set on 2026-12-23 from five runs of phase 0 (60 warm views). The numbers are medians on that day's machine: a later build is compared with runs of phase 0 that alternate with its own, because the GPU slows when it is hot.

| Scenario | Number | Phase 0 | Target | Bound from section 1 |
|---|---|---|---|---|
| T1 | time to last new caption | 7831 ms | at least 12% lower: 6890 ms | 15 to 27% |
| T1 | time to the final render | 10088 ms | at least 18% lower: 8270 ms | 23 to 34% |
| T1 | from the reader's reply to the cleaning step | 3462 ms | under 2000 ms | 0.7 to 1.6 s |
| T1, T2 | time to first caption | 2901 ms | not worse; the runs of phase 0 spread by 168 ms | |
| T1 | the reader's time | 5025 ms | not more than 10% above phase 0: 5530 ms | |
| T2, 1 to 8 regions | first caption and completion | phase 6 | measured and compared with the 1 s and 3 s proposed in `reading-quality-performance.md:185-194`; no promise yet | |
| T3 | first caption on the first page | 9000 ms | not more than 25% above the warm median of T1: 3630 ms | |
| T4 | the old page's work after a turn | phase 1 | stops at its next stop check; the cost of a turn inside detection is measured, not promised | |
| all | time with a free slot and a ready passage | 66% | under 10% of the translation window, not counting slots held back by `llmJobsWhileOcrActive` | |
| all | Q10: peak GPU memory, app and workers | 5127 MB (first page 5566), 3425 MB | not more than 100 and 150 MB above | |

## 6. Phases

Order follows three rules. Measure before changing. Isolate failures before overlapping more. Delete the old path in the same phase that replaces it.

Each phase ends with a commit on `v25-pipeline`, the gate of section 8, and one row added to section 7.

Two items of phase 4 depend only on phase 1 and may be done right after it for an early, low-risk gain: the coalesced present (item 2) and the tail (item 3).

### Phase 0. See everything, change nothing

Goal: an always-on record of every pass, a harness that times the app's order, and measured baselines.

1. Add `EventLog.cs` with its off switch and route `Stage`, `Timed`, `TraceFlicker` and both `StageTrace` sinks into it. Keep the QA trace file and `report.json` in their present shape (section 4.10).
2. Pump worker stderr line by line into the log, `llama-server` lines included. Send `gen` and item id in every worker request. Workers echo them in stderr telemetry and add inner timings: the request's own start and end; detection model against post-processing; per batch crop, model and ownership time; cleaning plan, model and encode time; translator tokenisation, hash and generation time.
3. Install the three global hooks. They log only.
4. Replay and gate. The app's order becomes the default for every sequence and every gate. The step-by-step order stays behind a switch as the control until phase 1 replaces it. The process inventory moves out of the timed spans. `net10-gate.ps1` replays in the app's order, takes a tag so that a re-run does not need a new commit, and exits non-zero when any step fails.
5. Add `tests/pipeline-timeline.py` with a self-check on a saved log.
6. Add a UI-thread busy probe that reports the main path and the dispatcher blocks of the consumers apart (F3).
7. Log "a passage is ready and a slot is free" as a state, so its duration can be read (F1).
8. Make `verify-tsuzuki` usable here. Section 8 gives the interim recipe, appendix decision 5 the lasting one.
9. Measure T1, T2 and T3 with five runs. On T1 also record peak GPU memory and peak memory of the app and both workers with `tests/replay/measure-resources.ps1`, started beside the replay inside the GPU lane (Q10). Record E3, E4, E6 and E8 baselines from five runs. Re-record the quality baselines in the app's order, because older `out-*` folders were made without title grouping and lettering recovery (F12).
10. Keep page content off the disk (Q13, F15). Put the three QA writers behind one build property (`-p:Qa=true`), modelled on the channel property (`Tsuzuki.csproj:17-27`). The QA build gets its own `obj` and `bin` folders, so a build without the property can never pick up QA objects. Every test project builds the QA build, and the live drivers launch it (`tests/live-qa.ps1:122, 151`, `tests/record-progressive.ps1:5`). Add the string filter of section 4.10 with a self-check. Add check E9 to `tests/check-all.ps1` and its log scan to `net10-gate.ps1`.

Done when: every stage of a pass appears in one log with `gen`, `pass` and item id from all three processes. The timeline script reproduces section 2.2 from a replay. `gates.py report` and `tests/live-metrics.py` run unchanged on the exported files. E1, E2 and E9 pass. A build without the QA property ignores a `request` file. The log writer's own CPU time plus the time producers spend handing events over, both reported in the log, stay under 1% of pass time; an on and off comparison cannot resolve 1% (section 5.2). The inner timings say how much of the reader's time is model time.

Kill: none. This phase is needed whatever comes after.

### Phase 1. One runner that owns its state

Goal: `PagePass` holds the pass and its state, the app and the harness both call it, and UI work crosses one interface. The order of work is still today's. This phase is not expected to change timing; it makes the later phases safe and makes offline results describe the app.

1. Extract `TranslateFrameAsync` into `PagePass` with the single-writer state loop and the region-list revision (S3, S4, Q11). UI work goes through the interface of section 4.8. Gate.
2. Move the main path off the dispatcher. The consumers already run on the pool (F3). Gate.
3. The harness calls `PagePass`, takes its final state with no tail of its own, and can move the generation, so T4 and the rescan and revisit paths become testable. Move the callers listed in section 4.8.
4. Add `llmJobsWhileOcrActive` with values 0 and 4. Delete the step-by-step replay path. Port or delete the two other modes that use `ReconstructAfterRender`.
5. Add `tests/pipeline` checks with fake workers: stage order per Q1 to Q5; cancel by generation; staleness drops; and Q11 in its four cases, a translation still in flight when the count changes, when a regroup happens, when recovery changes a region, and when the final list overwrites the progressive regions in place.
6. Settle the possible emphasis defect of section 2 with a check that forces `PendingInpaint` (a small preparation budget or a large patch).

Done when: E1 to E9 pass. Every pass in the log satisfies the precedences of Q1 to Q5 per passage and region, and every item has exactly one terminal event. The event order itself is not compared with phase 0, because two runs of one build agree on it in 1 of 13 views (measured). T1 to T3 are not worse (section 5.2). UI-thread busy time of the main path is lower than phase 0's.

Risk: races where the wave order or the semaphore was the lock (F3). The state loop and immutable page states are the answer. A failing fake-worker check is the signal.

### Phase 2. Workers that queue and cancel

Goal: protocol v2 on both workers, continuous slot feeding, real cancel.

1. 2a, translator: ids, job queue, four-thread pool, cancel, hash at warm-up, tokenisation inside the job, and every change listed under "Translator worker" in section 4.7. Test what `llama-server` does when a request is closed. Add the first fault-injection point here, a test-mode environment variable that makes one named job end at its output limit. Phase 3 extends the same switch.
2. 2b, OCR worker: ids on every reply, priority queue, per-request cancel state, stop checks between detection steps and between batches for every request kind.
3. 2c, C#: `WorkerChannel`; remove everything on the deletion list of section 4.7; replace the in-flight throw with waiting (S5); release a frame mapping only on the terminal event; port the recorded transport and `check-recorded-translation.py`.
4. The pass still sends work in today's order. Only the transport changes.

Done when: E1 to E9 pass. T4 meets its target. T3 improves by the hash time. A stale pass leaves no item running after its next stop check, shown in the log. A check cancels a queued OCR request and the worker never reads a released frame. After an output-limit error on one passage the next job still runs on four slots. The guard of section 4.5 holds. Q10 holds.

Kill for 2b only: if cancel inside detection cannot be made safe for the detector's per-request state, keep OCR cancel at request and batch boundaries and record the measured cost.

### Phase 3. Faults cost one unit

Goal: section 4.11 in code, before more work overlaps.

1. `Fault.cs` and the policy table. Worker supervision with backoff and warm-up in `WorkerChannel`. Job deadlines.
2. Item isolation: one failed passage or patch does not fail the pass. `PumpProgressAsync` no longer fails the page on the first error.
3. Slow modes logged, shown and retried within the limits of the table. Name the worker change this needs, either a fallback the worker can reverse or a restart between passes.
4. Fault injection through an environment variable read by the fake workers and the real ones in test mode. One check per row of the policy table, plus these: a resend after a restart does not translate a shown passage again; an OCR-worker restart before cleaning reports the cleaning as missing; a validation failure of one id does not restart the worker.
5. The `catch` check and its allow-list.

Done when: the fault matrix passes. No row of the table other than `fatal` ends a session. E1, E2, E7 and E9 pass, E9 on the logs of the injected faults too, because a fault message is where page text is most likely to leak.

### Phase 4. Start work when its inputs exist

Goal: the scheduling rules S1, S2 and S6 inside a pass.

1. A passage is sent the moment it is complete and Q2 and Q3 allow it. No wave, no chunk, no wait for an earlier request or redraw. Q11 guards every delivery. A passage outside the recovery candidates may go before recovery only after a check shows that `ClassifySourceText` cannot change it; otherwise it waits (Q3).
2. Present is coalesced, with one in flight and the newest state next. The 100 ms hold of today's delivery loop becomes part of this rule and no longer delays sending. The last draw of a list does not wait for it: the cleaner would wait with it.
3. The tail, as section 4.6 lists it.
4. Cover plans are computed once per region on the `cpu` lane after detection and shared by preparation and render, if the inputs can be made identical. M4 notes the render may widen the search with passage sources (`SubtitleOverlay.cs:5821-5846`). If they cannot be identical, drop this item.
5. Sweep `llmJobsWhileOcrActive` from 0 to 4 on T1 and T2, five runs each, and ship the value section 4.5 selects.

Done when: E1 to E9 pass. T1 meets the targets set in phase 0. A free slot with a ready passage is under 10% of the translation window, not counting slots held back by the number of section 4.5.

Kill for an item: an item that fails E1, E3 or E8 twice is reverted and listed in section 7 with the reason.

### Phase 5. Cold start

Goal: the first page of a session costs what a warm page costs, as far as that is possible.

1. While models load, run one synthetic page through preparation, layout and render off screen.
2. Warm the detector at the capture size, and the cleaner.
3. Look at what is left in the T3 log and fix the largest remaining item only.

Done when: T3 meets its target. E1 and E2 pass.

### Phase 6. Lock

1. Five-run tables for T1 to T4 against the phase 0 baselines.
2. Soak: one replay process runs T1 as one long sequence for 30 minutes, so the workers live through it. Memory of the app, the workers and the GPU stays flat.
3. `sprint` skill: `qa-grader`, then `debugger`. `verify-tsuzuki` Doctor, Drive, Evidence.
4. Update `docs/agents/reading-qa/replay.md` and the `verify-tsuzuki` skill for the new harness mode, the log and the new check count.
5. Ask the user for a live read (T5). The stand-in items of `verify-tsuzuki` stay unverified until then.

### Candidates not in the plan

They need phase 0 data first.

- Non-model time inside the reader. The reader is the longest stage (4.2 s alone). Sprint 18's profile gives about 0.5 s per page of ownership masks inside the recognition loop (R2).
- A smaller first recognition batch in reading order. It can change what the recogniser reads, so it needs E4.
- Cleaning sent early on a predicted `unused` set, accepted only if the real set is equal. It saves at most the 0.36 s request (section 4.6).
- Keeping the frame in the OCR worker across the requests of one pass, in place of three copies.
- Layout off the UI thread. It belongs to the renderer rewrite.

## 7. Results

One row per finished phase. Evidence stays under `<qa>`; this table holds the numbers and the paths.

| Phase | Commit | Gate | T1 first, last, end (median ms) | Notes |
|---|---|---|---|---|
| Branch base | `ab62aed` | section 9 | 2798, 7380, 9684 | two runs, 24 view samples; not a five-run baseline |
| 0 | `00c3df6`, `50d2444`, `08fe885` | pass, 12 of 12 steps; 205 views unchanged | 2901, 7831, 10088 | five runs, 60 warm views; first page 9000, 15409, 18994 |
| 1 | `49c14c6`, `99d8c21` | pass, 14 of 14 steps; 205 views unchanged; regions, prompts and patches as in phase 0 on all 28 replayed views | 2881, 7693, 9949 | five runs alternating with phase 0; first page 9199, 15434, 19065; the window's thread is busy 2992 ms a page instead of 3493 |
| 2 | `8001fa4` | pass, 14 of 14 steps; 205 views unchanged; regions, prompts and patches as in phase 0 on all 28 replayed views | 3134, 8218, 10622 | two runs alternating with phase 0 (3151, 8508, 10916 in the same hour); first page 8141, 14795, 19217; reader 5725 ms (phase 0 5502); a page turn costs 0.1 s instead of 2.3 to 4.3 s (T4) |
| 3 | `43b0981`, `f0a1e3d` | 13 of 14 steps on `43b0981`, the suite passed on `f0a1e3d` (28 of 28); 205 views unchanged; regions, prompts and patches as in phase 0 on all 28 replayed views; eight injected faults on real models passed | 3080, 7887, 10341 | one run, the gate's own; first page 7847, 14041, 18767; reader 5513 ms |
| 4 | `fd5ab4b` | pass, 14 of 14 steps; 205 views unchanged; regions, prompts and patches as in phase 0 on all 28 replayed views | 2989, 7262, 8897 | one run, the gate's own; first page 8043, 9803, 14809; reader 5640 ms; three targets missed, see below |
| 5 | `83f8c05` | pass, 14 of 14 steps; 205 views unchanged; regions, prompts and patches as in phase 0 on all 28 replayed views | 3012, 7309, 8689 | one run, the gate's own; first page (T3, three runs) 4458, 6901, 9676, phase 0 9000, 15409, 18994; reader 5793 ms; T3's target missed, see below |
| 6 | measured on `83f8c05` | no code changed; the sprint grader, `verify-tsuzuki` and the live read are open | 3042, 7280, 8779 | five runs alternating with phase 0 (3076, 8100, 10274 in the same hours); first page 4459, 6800, 10131, phase 0 9467, 16088, 19992; reader 5860 ms (phase 0 5384); four targets missed, see below |

"End" is the final render. The runs are in `<qa>\pipeline-design-20261214\timing\p0` and `p1`, the recorded baselines for the gate in `equivalence-p0`.

**Phase 0.**

- The recorded baselines hold what one build does. The reader's regions, the prompts and the patches were the same in every run of a set; the translations are not, because the model samples and four slots share it.
- The models account for 43% of the reader's time on a warm view. Most of the rest is `detect-post` (1338 ms) and `read-ownership` (849 ms), both plain computing on the processor.
- The log costs about 0.3% of a pass.
- The phase found one defect, older than the plan: a second look at a page with a title of several columns failed. `50d2444` repairs it.
- T2 has no baseline yet. Phase 6 measures it with phase 0 and the final build alternating.

**Phase 1.**

- The owner of the state is a lock with pure transitions, not a loop that reads a channel. No step needs an answer from another one, so a loop would only have added a hop.
- Only `99d8c21` went through the gate. `49c14c6` had its own checks.
- `ReconstructAfterRender` stays as the helper of `--reconstruction-check` and `--reconstruction-memory-check`. `--cleaning-replay` keeps its own order. Everything else that replays a page runs `PagePass`.
- Differences on purpose: every published state is a copy; the state is published before the marks of waiting passages are drawn, and those respect a scroll that holds the page; the number of unreadable passages is counted after the lettering is recovered; a page that is gone gets no status and no marks.
- The replay of phase 0 cannot turn a page, so T4 is compared with this build.
- Known cost: the budgets for measuring styles hold for a whole page, so on a dense page the order of the reader's steps decides which regions get a measured style. One title of the test chapter lost its white fill that way, in 2 of 10 runs before this phase and in 10 of 11 since. The repair belongs to the reading line: limits per region instead of per page.
- Known limits of the replay: a trial that turns a page gets the image of the trial before as its earlier scan, and a second look starts without the captions that the app would keep in place.

**Phase 2.**

- One passage is one job, and a slot is refilled the moment it frees. Completions are streamed: a cancelled one gives its slot back within 1 to 55 ms, a non-streamed one kept it to the end.
- Left out on purpose: priorities in the queues and `cancel before <generation>`. The app sends in the order it wants and names what it cancels.
- Where a cancel does not reach: inside one call of the recogniser, and while a model loads. The reader takes its first request only after the detector is loaded (3.0 to 3.4 s).
- After a restart the reader does not know a `cleaningMaskRef` of the process before; it then makes the ordinary cleaning plan.
- A page turn, T4, six turns twice, phase 1 against phase 2 (medians). Half a second into a page the reader let go of the old page after 74 ms instead of 3.9 s, three seconds into it after 130 ms instead of 2.2 s. The first caption of the next page came 4.3 s and 2.3 s later than without a turn; now 0.1 s in both cases. Nothing of an old page is translated any more; before, up to six passages were.
- The first page of a session shows its first caption at 8141 ms instead of 9889 ms, two runs each in the same hour, because the translator checks its model file while it loads and no longer with the first request.
- The reader's time, two runs each alternating with phase 0: 5725 against 5502 ms, 4.1% slower, and the limit is 10%. Both builds were slower in that hour than phase 0 in its five runs (5025 ms), so the fixed limit of 5530 ms was not used.
- A server that answers `/health` and fails every completion no longer makes the worker fall back to the Python runtime. Phase 3 restarts the worker instead.
- Every worker has a job object of its own, so what a worker started ends with it.
- A second copy of a verified title after the sixteenth passage of a request may be asked for once more instead of being reused.
- E5 for phase 1, run after its row was written: phase 0's translations were recorded and played to both builds, on the 13 dense views and the 6 with coloured words. Text, places, sizes, patches and accents are equal on all 19. Six views differ in styles measured under the page's budget; on two of them (10 and 11) that changes the colour of one caption. Phase 0 against itself differs in the same way on two views, none of it drawn.

**Phase 3.**

- `TSUZUKI_OCR_FAULT=<failed|exit|hang>@<n>` and `TSUZUKI_LLM_FAULT=<output-limit|failed|exit|hang>@<n>` make the n-th request of a real worker go wrong.
- Limits: a cancel has 30 s, silence 60 s (translator 180 s), the first word of a worker 150 s. A worker is started again after 0.5, 2 and 8 s; the fourth end within five minutes is `lost` and ends the pass, not the session.
- After an end, what was at work goes one request at a time, so that one bad request cannot take the others with it twice.
- An unobserved task exception is written to the log and nothing else.
- The reader takes nothing from its input before its detector is loaded, so a cancel sent before that is answered late. Closing its input cancels everything it has open.
- Lines the translator worker writes while the Python runtime reads a model file are lost.
- A reader that is lost during cleaning costs only the patches: the pass waits its 8 s for them and goes on.
- On a cold start slower than 10 s the log has one `ocr.stall`. It is a note, not a fault.
- The phase found a second defect older than the plan: for comics a known translation was never recognised, because its language is stored as `ja` and was compared with `ja-comic`. The translator's cache hid it. After a restart the cache is empty, and the passages on the page were translated again.
- The gate of `43b0981` passed 13 of 14 steps. The suite fell on one check, layout-hold, which waits for "Translated 2 of 5" and then reads what was drawn: since phase 1 the line and the draw were two items in the window's queue, and the check looked in between. `f0a1e3d` says the line after the draw; with the gap made 80 ms wide the check fell as in the gate before the repair and passed after it. The suite then passed on `f0a1e3d`, 28 of 28. Nothing else in the app differs between the two commits, so the other steps were not run again.
- One fault at a time on real models, three dense pages a run, the fault on the second or third (`a8fbbba`, one run each). Every page came to its end, no log held page text, and nothing already on a page was translated again:

| Fault | What it cost |
|---|---|
| reader, one failed reading | nothing: read again at once |
| reader ends while reading | a new process after 0.5 s, reading again 7 s after the end; the page is complete, 14 s late |
| reader ends while cleaning | the six patches of that page, on record as missing; the page waits its 8 s for them |
| reader says nothing | the same as an end, after 60 s |
| translator, one failed passage | nothing: asked again at once |
| translator reaches the output limit | the caption of that passage |
| translator ends | a new process after 0.5 s, translating again 4 s after the end; the page is complete. What earlier pages had taught its cache is asked for again (7 passages) |
| translator says nothing | the same as an end, after 180 s; that page took 196 s |

**Phase 4.**

- A passage is asked for the moment it is read, joined and allowed by Q2 and Q3, whatever else is on its way. A newer list takes over what the one before it had asked for; what it no longer names is called back.
- The words in colour are asked for beside the cleaner. That is a head start only: the mapping after the cleaning decides, because some of them are measured on the rebuilt art.
- `llmJobsWhileOcrActive` stays at 4, the plan's default. Shortened: one run per value on T1, not five, on the draft of phase 5, and none on T2. The last new caption came at 7465, 7930, 7686, 7620 and 7366 ms for 0 to 4, phase 0 in the same hour 8446; the first caption at 5682 ms for 0 and at 3014 to 3166 ms for the others, phase 0 3065. The reader was 6.4% slower than phase 0 with 4, and 11 to 17% with 1 to 3. One run each does not rank 1 to 4; it does show that 0 costs the first caption.
- A free slot with a ready passage: 15% of the translation window (target under 10%, phase 0 66%). What is left is the preparation of the whole page before each hand-over, which Q2 asks for. Asking for what cannot be part of a title while its page is still being laid out was built, measured and left out (two runs each, alternating): the free slot fell from 15.2% to 9.6%, but the last new caption came no earlier (7737 against 7674 ms) and the reader was 11% slower than phase 0 in the same hour, over the limit of 10%; without it 8.8%.
- The last caption of a list is drawn at once and does not wait out the 100 ms between two draws, because the cleaner would wait with it. With scripted workers the cleaning begins 0 ms after the last translation instead of about 100 ms.
- A review of the draft before its gate found six defects. Most were lists that change at the wrong moment and lost, kept or repeated a passage: a title that is none any more, a text that reads differently after the reader failed, a passage the final list drops. Each has a check now, five in `tests/pipeline/ListChecks.cs` and one in `tests/layout-hold`; 25 of 26 mistakes planted in the code were noticed.
- What the overlap costs: a title that is taken apart has no caption until its parts are translated; after an input that moved nothing the cancelled pass no longer fills the translator's cache during the wait of up to 4 s; a translator that is lost for good while it is at the words in colour ends the pass only when one of them is shown.
- Item 4 is dropped. The render widens its search with passage sources, so its cover plans are not those of the preparation.
- A passage that is on its way while the lettering is read again can be asked for once more under its new text; the first request is called back (2 of 179 requests on T1).
- Three targets of 5.3 are missed, and stay as they were. Two runs each of the draft of phase 5 and of phase 0, alternating: the last new caption is 9.8% earlier (target 12%), the final render 14.4% earlier (target 18%), and the free slot is 15.2% (target under 10%). Met: from the reader's reply to the cleaning step 1540 ms (target under 2000), the first caption not later (3099 against 3151 ms), the reader 8.8% slower (limit 10%). Phase 6 measures all of it again with five runs.

**Phase 5.**

- While the models load, a made-up page of 1600 by 1200 runs through reading, preparation, layout, render and cleaning off screen, twice. The first time takes about 8 s and the second about 4.5 s. Pressing Start ends it, so an early Start gains only what was done by then. T3 describes a Start after it.
- It runs only for Japanese comics on a computer with an NVIDIA card and without a slow mode.
- The first page's first caption: 4458 ms, three runs (target 3630, phase 0 9000 in its five runs). The target is missed. The same page as the second of a session takes about 3800 ms, so what is left of the cold start is about 0.7 s.
- Item 3, the largest remaining item, was code compiled for the first time. Three runs each in the same hour: one rehearsal 5623 ms, two 4458 ms. Turning `TieredPGO` off gave about the same (4501 ms) and was left out, because every later page then ended 3% later and its render took 10% longer (two runs each).
- Memory: the median peak of the app and its workers was 3588 MB in the gate's run, 13 MB over Q10's limit (3425 + 150). One run does not settle it; phase 6 measures it with five.

**Phase 6, the measurements.** Five runs a build for each of T1, T2 and T4, alternating, on a quiet computer, and one long run.

- Met on T1: from the reader's reply to the cleaning step 1421 ms (target under 2000, phase 0 3432), the first caption not later (3042 against 3076 ms), the reader 8.8% slower (limit 10%), no faults.
- Missed, and stay as they were: the last new caption is 10.1% earlier (target 12%), the final render 14.6% earlier (target 18%), a free slot with a ready passage 15.3% (target under 10%, phase 0 62.7%), and T3's first caption 4459 ms (target 3630, phase 0 9467).
- Q10 on T1: peak GPU memory 5096 MB (phase 0 5128 in the same hours), the app and its workers 3570 MB, 5 MB under the limit of 3575 (phase 0 3514).
- T2, 1 to 8 regions: first caption 1935 ms (phase 0 2010), last new caption 2868 (3373), final render 3547 (4372). The 1 s and 3 s proposed in `reading-quality-performance.md` are not reached for the first caption and the final render. Two of phase 0's five runs failed, both because one translation reached no caption, so its side has three runs; all five of the new build passed.
- T4, compared with phase 1 because phase 0 cannot turn a page: after a turn half a second into a page the first caption comes at 3036 ms instead of 6735, after a turn at three seconds at 2951 instead of 4998. The reader gets the new page after about 50 ms instead of 3.7 and 2.0 s.
- T4 uses more memory: the app's peak working set is 1642 MB (phase 1 1053), the app and its workers 4048 MB (3497). Q10 is judged on T1, so this is outside its limit and not inside it. It is no leak: over 24 turns in one process the app went up and down between about 1100 and 1650 MB with no upward trend, with and without a forced collection every five seconds. It first shows in phase 2, which starts the new page at once. The managed heap held about 200 to 400 MB of the 500 to 750 MB it had committed.
- The long run: 260 pages in 44 minutes in one process, passed, nothing out of order. Private memory, first third against last third: app 1081 and 917 MB, reader 3860 and 3865, model server 2942 and 2945, GPU 4857 and 4851.
- Runs: `timing\final`, `first`, `first-turn`, `soak` and `turn-memory` under `<qa>\pipeline-design-20261214`.

**After phase 5, the reading fixes.** Ten commits, `e0db74d` to `594f468`, change layout, cleaning, measured styles and what is held back, each on purpose. They came from sprints 21 and 22, whose last grade is `pass`. `f1d90f8` adds E10.

- The gate of `f1d90f8` passed all 14 steps against new baselines: the layout of the graded draft (`layout-full\build-final-9fd746a`) and `equivalence-reading` (five runs of T1, three each of the other two sets). A run of an earlier build of the draft, not part of the baselines, equals them too. Compare later work with these, not with `equivalence-p0`.
- The text read, its boxes and its flags equal phase 0 on all 28 pages, but for the flag of what is now held back.
- Each commit builds by itself. The checks and the gate ran on the last one only.
- Time on T1, five runs a build, alternating with phase 5: first caption 2178 ms (3030), last new caption 6294 (7281), final render 7482 (8689), reader 4733 (5811), a free slot with a ready passage 388 ms (485). The gain is the reader's own arithmetic; measuring every region costs less than that.
- Against phase 0, measured in other hours (3076, 8100 and 10274 ms), that is about 22% for the last new caption and 27% for the final render, over the targets of 12% and 18% that phase 6 missed. This is an estimate until both run in turns.
- Runs: `timing\cost-before` and `cost-after`.

**The split-balloon round, 2026-12-24.** The commits after `594f468`, up to `dbfcd6c`, change where balloons are divided and where the last resort puts text, each on purpose.

- The gate of `dbfcd6c` passed all 14 steps on the first try, against `layout-full\probe-r11` and `equivalence-r21`. Compare later work with these.
- The colour set of `equivalence-r21` is recorded from several runs. A second look at the lettering races with an open request, which is then cancelled and asked again, so a baseline of one run can fail by chance. Run nothing heavy beside the gate.
- The gate passed `81b9a84` too, which had two faults that a reviewer found with made pictures. A passed gate does not replace a review of the changed rule.
- Still open before this plan is closed: a live read, with the user's word.

## 8. For the session that executes this

**Read first.** `AGENTS.md`, `docs/plans/reading-quality-tasks/implementation-handoff.md`, `docs/agents/reading-qa/README.md`, this file, the three reviews (section 2.1), then the map of the slice being changed.

**Where.**

- Worktree: `<qa>\latte-tune-20261123\wt-v25-pipeline`. It has junctions for `.tools`, `.venv` and `models`. Remove them with `cmd /c rmdir` before deleting the worktree.
- .NET: SDK 10.0.405 in `D:\Codingspace\translater-window\.tools\dotnet10`. Machine-wide only runtimes 3.1, 8 and 9 are installed, so run builds of this branch with that `dotnet.exe` or with `DOTNET_ROOT` set to it. Shared QA tools under `<qa>\tools` still point at SDK 8.
- Tools: `<tools>`. They live outside the repository. Phase 0 moves the ones it keeps into `tests/`.

**The gate for a commit.** Run it on a clean checkout of the commit, for example the spare worktree `<qa>\latte-tune-20261123\wt-v25-gate`.

```
powershell -File <tools>\desktop-lane.ps1 powershell -File <checkout>\tests\pipeline-gate.ps1 -Tag <new tag> [-LayoutBaseline <dir>] [-Equivalence <dir>] [-Resume]
```

It builds with SDK 10, builds the two extra overlay check projects, runs `check-all` in the GPU lane, lays out 205 views and compares them with the baseline, and runs Doctor. Then it replays three sets in the app's order: the 13 dense views, 6 views with coloured words, and 9 views with a second look or a page held during a scroll. On those it runs the report and coverage gates, searches the event log for page text (E9) and for steps out of order (Q1 to Q5), prints the timeline and compares every set with its recorded baseline (E3, E4, E6, E8, E10). All steps run even when one fails. The script exits non-zero when a step failed, and it never overwrites an earlier output. After a step that failed for want of memory or a quiet computer, `-Resume` with the same tag and commit keeps the build, `check-all` and layout that passed and runs the rest again.

**Timing.**

```
<tools>\timing-runs.ps1 -Scenario T1|T2|T4|colour|states -Builds '<name>=<ReplayCheck.dll>'[,'<name>=<dll>'] -Root <checkout>     inside the desktop lane
python -I -B -X utf8 tests\pipeline-timeline.py <run folder>...
python -I -B -X utf8 tests\pipeline-equivalence.py record --out <dir>\dense.json <run folder>...
```

The first runs one or two builds five times each, alternating sides; the first page of every run is the cold sample of T3. The second folds the event log into the table of section 2.2 and compares two builds. The third writes a baseline for the gate. Builds older than phase 0 have no event log; for those `<tools>\trace_milestones.py --report <out>\report.json` still works. `bench-hosts.ps1` compares two builds on the model-free layout bench with one .NET host each.

**`verify-tsuzuki` on this branch.** The skill and its Doctor point at the SDK 8 host (`doctor.ps1:17`, `SKILL.md` Setup), which cannot build this branch. In the skill's Setup set `$dotnet` to `D:/Codingspace/translater-window/.tools/dotnet10/dotnet.exe` and `$root` to this worktree. Doctor only checks that the SDK 8 host exists; its lane, memory and process checks are valid for any branch.

**Rules.**

- One GPU job at a time, through `tests/gpu-lane.ps1`. Doctor before each. The display must be 3840x2160 for render checks. Build with `-p:UseSharedCompilation=false`.
- 14 GB RAM and 6 GB GPU memory. If a job is killed for memory, keep the partial output, report it and wait for the user.
- Never delete or overwrite `out-*`, baselines or recordings. Never open the sealed holdouts or the user's blind set.
- The remote is a public repository. No page text, title, chapter address or screenshot goes into a committed file. Cite regions by index and passages by hash.
- No page text and no pixels in the event log or in any new file the app or a worker writes (Q13). E9 runs in every gate from phase 0 on.
- No live run without the user's fresh OK. No model training. No Claude-written translation in any caption, cache, label or expected file. No fixture-specific fix. No edit of a frozen expectation to make a check pass.
- Commit each verified unit on `v25-pipeline`. Do not push, merge or open a pull request unless the user says so.
- Before reporting any result that touches the reading path: `sprint` skill, then `verify-tsuzuki`. Metrics alone are not a result.
- The user asked on 2026-12-14 for Opus workers with the main session as orchestrator. The orchestrator reads every diff and writes its own summary.

**Stop and report when:** an invariant of section 3 would break; a gate fails twice and the cause is not found; a kill condition of a phase is met; a change would alter a prompt, a layout result, a cleaning result or an accent mapping; or the next step needs a live run.

## 9. State of the branch

| Commit | What |
|---|---|
| `b1fea0d` | base, tip of `v24-split` |
| `69cf123` | cherry-pick of `05c7cd3`: app and check projects to `net10.0-windows10.0.19041.0`, two `MemoryMarshal.Cast` call sites, workflows to `10.0.x`, setup pins SDK 10.0.405 |
| `3940dd8` | cherry-pick of `d2b67bf`: scripts prefer `.tools/dotnet10` |
| `ab62aed` | the two overlay check projects that exist only on this line move to .NET 10 |

Conflicts in both picks were `tests/check-all.ps1` and `tests/window-contract-check.ps1`. This branch keeps its own `check-all.ps1`. `window-contract-check.ps1` belongs to the UI branch and is not here.

Still on .NET 8 on purpose: the six sibling projects under `src/` that the app does not build (`Tsuzuki.Infrastructure`, `.OCR`, `.Processing`, `.Translation`, `.TTS`, `.Utils`).

Gate on `ab62aed` (measured, `<qa>\pipeline-design-20261214\gate-ab62aed\` and `net10-gate-ab62aed.log`):

| Check | Result |
|---|---|
| Build with SDK 10.0.405 | exit 0 |
| `SprintLayoutCheck`, `ReconstructionBridgeCheck` build | exit 0, both |
| `check-all` in the GPU lane | exit 0, 22 pass lines, 324 s |
| Model-free layout, 205 views, against the .NET 8 baseline | 205 replayed, `views 205 changed 0`. The baseline was made at `36df6d1`, which differs from `b1fea0d` by four lines in `SubtitleOverlay.cs`. |
| Doctor | exit 0. It checks the SDK 8 host for existence only (section 8). |
| GPU replay of the 13 views, step-by-step order, two runs | `report.json` succeeded and `sampleCount` 13 in both; `observedParallelism` 4 on all 13 trials |
| Coverage gate, step-by-step order | FAIL in both runs: two regions of the first view. The .NET 8 run at `b1fea0d` fails on the same two, so the move did not cause it (F12). |
| GPU replay of the 13 views, app order, two runs | `report.json` succeeded and `sampleCount` 13 in both. Coverage gate PASS on all 13 in both. |
| Layout time, .NET 8 against .NET 10 | 2.0 to 3.5% faster on three dense views, equal digests. Five alternating runs, model-free, limited by one CPU thread. `<qa>\pipeline-design-20261214\bench-net8-net10-summary.txt` |
| Page time, .NET 8 against .NET 10 | no measurable difference: median 11.72 s against 11.59 s per view in the step-by-step harness, one run each, inside the run-to-run noise |

Not run on this branch: the sen-dev replay, the style gates, the sprint grader, any live read. The open quality items of `v24-split` are unchanged by the move and stay open.

## Appendix. Open decisions for the user

1. **Log location and retention.** Decided 2026-12-15: `%LOCALAPPDATA%\TsuzukiLocal\logs`, always on, the newest 100 sessions, never sent anywhere by the app, no text and no pixels (section 4.10). With no size cap the worst case is 100 files of 32 MB.
2. **Restart budget.** Decided 2026-12-15: three worker restarts in five minutes, then stop with a message.
3. **Old replay evidence.** Phase 0 switches every gate to the app's order. Earlier `out-*` folders were made in the step-by-step order and are not comparable on pages with title lettering.
4. **Push.** Decided 2026-12-15: push `v25-pipeline` to `origin`. No merge and no pull request.
5. **SDK 10 for the shared QA tools.** The `verify-tsuzuki` skill, Doctor and the tools under `<qa>\tools` live outside this branch and point at SDK 8. Either they take a path parameter that defaults to today's, or SDK 10 is folded into `.tools\dotnet`. The second changes every other branch's tools. Decided 2026-12-15: the user approved SDK 10. Phase 0 item 8 uses the path parameter; folding the folders is a separate step the user has not named.
6. **QA writers out of every build that ships (Q13).** Decided 2026-12-15: yes. The QA build stays on the user's machine and is not handed out. Today any build saves the page when a file named `request` appears in `<root>\.cache\live-qa`, so collecting translated pages needs no code change (F15). With Q13 it needs a build compiled with the QA property. The cost is one build property and one output folder in every live-QA recipe, including `docs/agents/reading-qa/live.md` and the `verify-tsuzuki` skill, which lives outside this branch. A wrong or missing caption can then be examined only on a QA build. A reader cannot screenshot a caption either way, because the caption window is excluded from capture. If declined, Q13 shrinks to the log and to new writers, and phase 0 item 10 keeps only the filter and E9's log scan. Outside the reach of both choices: a camera, and accessibility tools that can read caption text from the window (inferred from WPF defaults, not tried).
