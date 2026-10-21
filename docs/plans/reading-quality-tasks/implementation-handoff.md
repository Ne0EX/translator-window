# Reading quality handoff

Checkpoint 2026-10-15, Asia/Bangkok. Written for a cold-start agent (Claude Code or Codex) resuming under pstack's **session-pickup** playbook. It replaces the 2026-10-13 Codex handoff, which described six unmerged branches. All of those branches are now merged.

Source sessions, in the main checkout's Claude Code transcript directory (`~/.claude/projects/D--Codingspace-translater-window/`):

- `8d7548a1-f319-4736-bdca-9a26e2ae856a` covers integration, implementation and live QA from 2026-10-13 to 2026-10-15. It is 82 MB with two compaction summaries inside.
- `36532996-6064-4989-890b-8d0b2bd242ac` covers the pstack and cross-agent setup.
- The earlier Codex session is `codex resume 01a131a3-1e31-7082-9eda-40c3cad0d361`. It kept writing evidence documents instead of code. Do not repeat that pattern.

## Capsule

- **Product.** Japanese manga in a browser window gets live Thai captions typeset on the page: Windows WPF overlay, local manga OCR, local Hy-MT2 1.8B Q8 translator.
- **Where the code is.** Everything is on branch `implement/reading-product` in worktree `.cache/implement-spec/product`. The head is `9f59bd3` plus this docs commit (readable placement `fccea0b`, recorder fix `9f59bd3`). It is 98 commits past `local-translator`. Nothing has been pushed, and no PR or release exists.
- **Health.** All 14 steps of `tests/check-all.ps1` passed at `af0b52a` on 2026-10-15.
- **User rating.** 8/10 on 2026-10-14 13:05, then 8.2/10 on 2026-10-14 14:27 (build `b1ed6f2`). Then **8.5/10 on 2026-10-15** for the senmanga live-read video at `af0b52a`. Claude's own rubric scored the same run 7.80; see `qa/sen-video/run/judge/scorecard.md`.
- **Next move.** Work the user's 8.5 feedback list under Next moves. Re-score each change with the `live-read-qa` skill (`.agents/skills/live-read-qa`), which handles recording, timings, judge frames and the scorecard.

## Waiting on the user

1. **Reopen the app on the new build.** The user wants to be pinged before any live testing. The app is not running as of this checkpoint. Rebuild it with `.tools/dotnet/dotnet.exe build src/Translumo/Translumo.csproj -c Release` from the product worktree, then launch it only once the user says go.
2. ~~QA data cleanup.~~ Done on 2026-10-15 at the user's request. `qa/` went from 8.6 GB to 2.3 GB. Kept: survey views with `out-base` and `out-tags`, `chapter*`, `corpus`, `tools`, `t05` and `reading-comparison.md`. Deleted: other replay outputs, `read-*` live reads and debug probes. In the main checkout, `.cache/live-qa` still holds about 3.4 GB of Codex-era audit folders, which were left untouched. Drive D is 95% full with 54 GB free.

## Standing rules from the user

These hold until the user changes them.

- **Never use side text for readable text.** The user's words: "if the text is readable DONT USE THE SIDE TEXT. TRANSLATE IT LIKE READING ON REAL PAPER." Side captions are a last resort for unreadable or unplaceable text only.
- **Connected balloons get one clause per balloon.** For example `เป็นไงบ้าง` in the first balloon and `คิดว่าตัวเองกลายเป็นสาวน้อยน่ารักแล้วใช่ไหม` in the second. Never put one long merged sentence in a single balloon.
- **Mimic the source style.** Match the source font feel, fill and outline. Use a transparent caption, or a cleaned or gradient background. No blank white plates over art, no inverted colours, and no text the same colour as its background.
- **Similar lettering gets one Thai size** across the page.
- **Ping the user before live testing.** Live runs take focus, send keys to Comet and use the GPU. Never assume what the user is doing. A past assumption that they were gaming was wrong.
- **No model training of any kind.** No fine-tuning or distillation of Hy-MT2 on any corpus, synthetic data included. Claude's terms forbid training on its outputs, and OpenAI's terms are a risk. Manga text, official or scanlation, belongs to its creators. The corpus is for internal evaluation only. Future "smarter" translation will be an opt-in translation API, not a trained model.
- **Stay on Hy-MT2 1.8B.** The 7B does not fit next to OCR on the 6 GB GPU. Sending earlier bubbles as context was measured and rejected. It scored chrF 50.2 now, against 45.6 with context and 48.4 with a repeat guard.
- **Window mode is acceptable.** Browser menus and tab text getting translated is acceptable in window mode, so it is off the list.
- **Keep the user's frame-similarity restore path.** It is the authority for keeping captions up through scrolls and page turns. Rescans are fine as long as captions stay up during them.
- **Handoff rules from the Codex era.**
  - Never open, OCR, process or tune on the sealed holdouts in `local-manga/holdouts-v1.json`.
  - Treat PDF pages 13 to 35 as development pages with unknown prior tuning exposure.
  - Never edit frozen expectations to make a test pass.
  - Add no fixture-specific or publication-specific hacks.
  - Do not push, open a PR, release or change the launcher unless asked.
  - Preserve the unrelated `skills-lock.json`, `.claude/` and `AGENTS.md` edits in the main checkout.

## Threads

Spec status against `T01.md` to `T17.md`. "Done" means the code is integrated and the suite passes. The acceptance gates in each spec stay open unless stated.

- `[in flight implement/reading-product]` **T01 evaluation.** Codex built the corpus, protocol and baselines. This session added the `tests/live-qa.ps1` live driver, `tests/live-metrics.py`, `tests/chapter-report.py`, and a three-manga live comparison in `qa/reading-comparison.md`. Still open: ten complete chapters, feasible budgets and the user's 30-page benchmark (time to read, semantic accuracy, visual coverage, reading interruption). The benchmark was offered and not built.
- `[in flight implement/reading-product]` **T02 flicker.**
  - Added: a rescan repaint guard, and frames already scanned to the shown captions no longer rescan.
  - Added: changes under 0.2% of the frame, such as a flashing browser tab title, neither suspend captions nor restart OCR.
  - Open: 1 to 4 restore blips per chapter on paged viewers, the formal five-minute stationary check, and 30 navigation/Stop trials.
- `[in flight implement/reading-product]` **T03 and T04, passage completeness and canonical whole-passage translation.** Both are merged and the session migration builds. Single-block passages use the per-block path. Codex's independent hidden-column negative (crop `[932,50,92,315]`, page 01) has not been re-run since the merge.
- `[in flight implement/reading-product]` **T05 meaning.**
  - Added: Hy-MT2 official templates, a fugashi/unidic-lite name glossary, `local-model/vocabulary.py` with `vocabulary-ja-th.tsv` (terms, context regex, wrong variants) and editor rules.
  - Added: per-series term sheets in `local-model/series.json`, chosen from the browser window title.
  - Gate still fails: zero critical errors. Meaning slips on slang and speaker are the largest error class (27 of 162 blocks in the judged corpus). The term-sheet gain (chrF 44.4 to 50.4) is in-sample.
  - Not implemented: casual register (คุณ to เธอ/นาย), hedge removal, 変 meaning "strange", implied-subject insertion, and a consistent per-speaker ครับ/ค่ะ and ฉัน/ผม through a chapter. That last one was agreed as the next translation item.
- `[in flight implement/reading-product]` **T06 Thai distribution and connected balloons.**
  - Added: the OCR neck cut tests clearance inside the balloon only, and a diagonal neck must pinch.
  - Added: connected passages go to the model tagged `<1>…</1><2>…</2>` (prompt revision `canonical-passage-v3`). On 38 connected passages, 36 came back split cleanly, against 10 before.
  - Fallbacks: per-balloon translation with passage context, then distribution when `Repeats()` fires.
  - Open: one remaining repeat on senmanga v03 (ชอบอะไรมากกว่ากัน).
- `[in flight implement/reading-product]` **T07 atomic publication.** Merged from `implement/t07-publication-placement`. A connected passage appears all at once or not at all.
- `[in flight implement/reading-product]` **T08 recognition.**
  - Fixed: the glyph-gap seam (二 strokes) and ordinary character spacing hiding independent bubbles.
  - Fixed: two columns in one thought cloud are no longer split as connected balloons, and the rescan merge no longer ends the session.
  - Open: sound effects, white-on-dark lettering and scene signs are mostly missed by the detector.
- `[in flight implement/reading-product]` **T09 placement.**
  - Added: on-page "sticker" tiers instead of side text, and a plain-paper cover that erases the lettering and typesets at source size.
  - Added: frame-line avoidance, with captions crossing a panel border only as the very last option.
  - Added: page size clustering in `SubtitleLayout.ClusterSizes`, binary-search fitting at about 0.25 s per page, and Thai line breaks that never open on a particle or close on a linking word.
  - Narrow-column Thai fell from 162 to 128 cramped captions, and from 42 to 32 severe ones, across 115 saved views.
  - Open: free text squeezed between art and a panel border stays narrow, deliberately, to keep sizes consistent.
- `[in flight implement/reading-product]` **T10 to T13 style, fonts, effects and emphasis.**
  - Added: `LetteringEraser` (Coons-patch background rebuild, reads fill and outline) and a busy-art feathered gradient clean.
  - Added: a contrast guard that switches a fill within distance 110 of its background to black or white with the opposite outline.
  - Added: Thai typeface categories with glyph coverage, a source size hierarchy, gradient and halo evidence, and conservative emphasis.
  - Open: on the user's colour page, red text on red and two untranslated left bubbles happened live and do not reproduce offline. The capture recipe is under Gotchas.
- `[in flight implement/reading-product]` **T14 memory and T16 Rust.** Two full-frame copies per scan were removed, and frame comparison moved off the UI thread. Rust measured under 6% faster against a 20% gate, so the decision is no port (`docs/plans/rust-performance-feasibility.md`).
- `[in flight implement/reading-product]` **T15 inference.**
  - Added: the OCR worker warms up in parallel with the translator at Start. The first OCR call went from 5.6 to 7.7 s down to 3.7 s, measured offline.
  - Added: the OCR CUDA arena uses kSameAsRequested, saving about 250 MB of VRAM, and a kill-on-close job ties the workers to the app.
  - The first page after Start still takes about 9 s live.
- `[planned, not started]` **T17 release acceptance.** No chapter is accepted. The DEBUG-flicker frame dump must be removed before any release. It is only active with a `trace-request` file.

## Problems that keep coming back

1. **Memory on the user's machine.** The laptop has 14 GB RAM and a 6 GB GPU. Our stack peaks near 5.0 GB VRAM. Claude Code killed replay runs twice when free RAM fell to about 0.2 to 2.3 GB. Check free RAM before heavy runs, and serialize every model run through `tests/gpu-lane.ps1`.
2. **Live-only colour-page failures do not reproduce offline.** Ask the user to drop a `request` file while on the page so the app exports that exact frame.
3. **Translation quality is bounded by the 1.8B model.** The judged corpus scored Hy-MT2 at 2.0 to 3.1 out of 5 and Sonnet at about 4.7. Term sheets, editor rules and layout are the levers. Training is not.
4. **Fixed: the live export's JSON report failed to save.** `CanonicalPassageResult.BlockTexts` and `ProtectedTargetUnits` default to an uninitialized `ImmutableArray`, which System.Text.Json cannot serialize. The report now writes them as arrays or null. Confirmed live on 2026-10-16: 40 of 40 reports saved.
5. **Stale builds poison measurements.** The running app locks `bin/Release`. Use `check-all.ps1 -OutRoot <dir>`, and build replay into its own `OutDir`. One comparison in the last session had to be redone because of this.

## Readable placement (2026-10-16, built from the 8.5 feedback)

- **The problem.** Placement used a fixed tier order. The last tier ("anywhere") let drawn lines run through text. The text also shrank to fit the shape. The side note on screen 28 showed both failures.
- **The fix.** `Choose` in `SubtitleOverlay.RenderCore` picks the cheapest of three options:
  - the existing fit or sticker;
  - a **box** (`Box`): a rectangular source frame redrawn larger, with the old frame painted out, or a new rectangle; paper fill on plain areas and frosted glass on art;
  - **bare** white text with a black outline on even dark ground.
- **Costs.** A size below the page body size, narrow lines (fewer than ~10 visible glyphs), busy art behind bare text, art a box hides, and distance from the source.
- **Hard rules.**
  - A line through the text or text off the page costs 3, so any box beats it, but the caption is never dropped.
  - A box never exceeds 8× its source or frame area, and it covers the source's centre.
  - A box never crosses panel borders or leaves the page.
- **Readability pass.** `EnsureReadable` measures the patched page under every automatic see-through caption outside a balloon. It switches the caption to glass on busy ground, or to an outline on dark or low-contrast ground.
- **Exemptions.**
  - Explicit user colours and effects are kept.
  - Fits inside a real balloon (`Balloon()`) are kept.
  - A connected-passage member whose group plan failed keeps the old sticker path (T07 atomic publication).
- **Pixel helpers.** `ReadablePlacement.cs`: `Detail`, `OffPageColumns`, `RectangleFrame`, `RuleThrough`, `Underlay`, `Glass`, plus a self-check run by `tests/overlay`.
- **Measurement.** `tests/placement-metrics.py` counts small, off-page, ruled and margin captions, art hidden, and treatments. The replay JSON now records `treatment` (Border.Uid).
- **Scenes.** The 32 frames of the 8.5 video were turned into replay scenes in `qa/sen-live`.
- **Test change.** `navigation-gutters` in `tests/replay` had asserted that every region lands in the margin. It now asserts that every margin caption has a badge. The shorter caption fits on the page in a box, as the "no side text for readable text" rule requires.
- **Open.**
  - Live runs done on 2026-10-16 (see QA scores below). The user's verdict is pending.
  - Edge density is the proxy for art detail, with no face detector, so a box may still cover a quiet face.
  - The ty-survey view-22 trial failure ("translation did not reach a caption") exists on the baseline too.

## QA scores and metrics

### Round 18 (2026-10-22), specialist graders

Commits f449add..1f7be40. Graded per manga by three Opus specialists (Japanese source, Thai language, visual layout) with the user's colour legend; files are `qa/<set>/judge18/{ja,th,layout}.json`. r18 = Hy-MT2, s18 = Sonnet; detection and OCR are identical across runs.

| Manga | Run | JA meaning | JA split | TH naturalness | TH line breaks | Layout centring | Layout fit |
|---|---|---|---|---|---|---|---|
| comic-days | r18 | 5.92 | 9.77 | 4.19 | 5.81 | 7.85 | 6.65 |
| comic-days | s18 | 8.27 | 9.77 | 7.50 | 6.35 | 8.04 | 6.88 |
| senmanga | r18 | 5.81 | 9.12 | 4.62 | 7.59 | 7.75 | 7.22 |
| senmanga | s18 | 9.09 | 9.12 | 7.59 | 8.47 | 7.75 | 7.28 |
| tameshiyo | r18 | 3.00 | 8.41 | 3.59 | 6.11 | 8.30 | 7.15 |
| tameshiyo | s18 | 7.19 | 8.41 | 6.96 | 6.04 | 8.04 | 7.19 |

Open after round 18:
- Character names drift in every manga and run (Akagi ×3, 大長谷 ×5, Fudo ×3). A per-manga name glossary is the top translation fix.
- Thai line breaks inside compounds the dictionaries split (เพื่อนร่วม|ชั้น, นิด|หน่อย).
- RED: 12–14 px text in tall balloons, 17 per run on senmanga.
- GRAY: free text over art without a white box, on senmanga screen 28.
- JA merges: senmanga screens 15 and 18; tameshiyo 12, 13, 17 and 23; comic-days 22. Garbage OCR regions over tameshiyo poems and trees (17, 20).
- comic-days: about 12–17 web-UI false regions per screen; side notes go to left-edge plates.

Scored with the `live-read-qa` skill. Six dimensions from 0 to 10; overall is their mean. Times are measured from the scroll or page turn. Per-screen notes are in each run's `judge/scorecard.md`.

**Round 13 (2026-10-21, `f38e618`): split phase final, replay, Hy-MT2 vs Sonnet 5.5.** Same overlay; only the translator differs (`qa/tools/sonnet_worker.py` via `REPLAY_WORKER`, QA-only). Scores by a QA subagent from `<set>/judge13/scores.json` (sheets source | r13 | s13). 85 screens (cd-live7 26, sen-live 32, ty-live 27), screen-weighted means:

| Run | Overall | cd / sen / ty | Coverage | Translation | Fit | Legibility | Styling | Cleanliness |
|---|---|---|---|---|---|---|---|---|
| r13 Hy-MT2 1.8B | 6.33 | 6.47 / 6.34 / 6.17 | 8.03 | 3.69 | 6.15 | 7.98 | 5.59 | 6.52 |
| s13 Sonnet 5.5 | 6.98 | 7.13 / 7.01 / 6.81 | 8.03 | 7.32 | 6.51 | 7.98 | 5.59 | 6.48 |

The user judged Sonnet "great in emotional words" and Haiku 5.5 "acceptable" (staircase pages only). Styling (5.59) is now the lowest shared dimension; next phase is auto styling. Shared overlay defects: titles/logos/ads flattened to small plain text on plates, SFX untranslated, Thai line breaks inside words, inconsistent caption sizes, plate smudges, web chrome captioned, family-tree side lists.

Auto-styling cases the user flagged in the round 16 grading (2026-10-21; the full grading notes are in `qa/grade-r16-user.md`):
- sen-live view-13, 褒め言葉 → "คำชม": slanted display lettering on art gets dialogue-size text in a big white box ("inefficient white space"). It should be display-styled and fill its region.
- sen-live view-30, banner text on a red ribbon: the Thai should be yellow like the source, not black.

| Run | Build | Screens judged | User | Claude | Coverage | Translation | Fit | Legibility | Styling | Cleanliness | Cold start | First caption (median) | All shown (median) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| senmanga, 2026-10-15, `qa/sen-video` | `af0b52a` | 32 | 8.5 | 7.80 | 9.38 | 6.56 | 7.97 | 7.88 | 7.25 | 7.78 | 9.0 s | 3.91 s | 4.46 s |
| senmanga, 2026-10-16, `qa/sen-video2` | `fccea0b` | 28 of 32 | pending | 8.18 | 9.79 | 6.39 | 8.57 | 8.57 | 7.61 | 8.18 | 8.3 s | 3.90 s | 4.46 s |
| comic-days, 2026-10-16, `qa/cd-video` | `fccea0b` | 4 sampled | pending | 7.75 | 8.75 | 6.75 | 8.00 | 7.75 | 7.50 | 7.75 | 16.4 s | 6.15 s | 12.59 s |
| tameshiyo, 2026-10-16, `qa/ty-video` | `fccea0b` | 4 sampled | pending | 7.04 | 7.75 | 6.25 | 6.50 | 8.00 | 7.00 | 6.75 | 6.0 s | 6.04 s | 12.89 s |
| senmanga, 2026-10-16 16:21, `qa/sen-video3` | `60cc3df` | 32 | — | 8.15 | 9.59 | 6.50 | 8.19 | 9.00 | 7.00 | 8.59 | 6.8 s | 3.97 s | 4.62 s |
| comic-days, 2026-10-16, `qa/cd-video3` | `60cc3df` | 8 of 25 | — | 6.83 | 8.00 | 5.38 | 6.12 | 7.75 | 5.75 | 8.00 | 11.4 s | 4.96 s | 10.95 s |
| tameshiyo, 2026-10-16, `qa/ty-video3` | `60cc3df` | 8 of 27 | — | 7.58 | 9.50 | 6.38 | 6.12 | 8.75 | 6.75 | 8.00 | 7.7 s | 5.94 s | 11.63 s |

The full three-manga read on `60cc3df` (2026-10-16), and what the user said while it was judged:
- **Connected balloons are wrong in many places** (user, with a professional Thai scan as reference: the right lobe takes the first clause ตอนนี้ถ้าอัครอัคดีได้เคลื่อนไหวตามใจชอบ, the left lobe the rest มันจะเป็นหายนะ, each centred in its own lobe). Two causes:
  1. The OCR worker returns one block across two lobes when they join along a wide, shallow notch instead of a narrow waist: cd-video3 09 (サウナと水風呂… / さすがにもう帰ってるだろ…), ty-video3 09 (兄に向かって… / 兵を引き揚げて…), 17 (もともと亡き兄上が… / ま、そのせいで…), 21 (困ったなあ… / だいたい大長谷様が…), 25 (three lobes). The neck code is `visual_regions` in `local-ocr/worker.py` (the pinch test `min(pinches) <= .6` and `band.min() >= .85*band.max()`). Signal seen in all of them: the column gap at the notch is clearly wider than the gaps inside each lobe, and the outline dips toward the text there. Crops: `scratchpad/lobe1.png`, `lobe3.png` of this session.
  2. Blocks split correctly, but the Thai distribution repeats a clause: cd-video3 13 (俺はまだ飲むけど / 椿月はどうする…? both lobes say "จะทำอย่างไร").
- **Glass or box plates replaced balloons** (user). Fixed, see "Balloons keep their own shape" below.
- **Matching free lines** (user, on the カステラ panel): free lettering in one panel must take the same plate. Fixed: free lettering outside a frame always takes the borderless frosted plate.
- comic-days screen 21: the reader saw a whole spread with no Thai; the app's complete export at that time was of the next spread. Unexplained (page-turn race or a skipped spread).
- comic-days screen 01: the colour cover's big title was erased into glitchy colour streaks with no Thai.
- Association badges (side text) still appear for readable narration (cd 03, ty 10, ty 21).

Live re-read on `ac14f1b` (2026-10-17 00:00, `qa/sen-video4`, `cd-video4`, `ty-video4`, videos sent to the user; spot-checked, not fully scored):
- Balloons now carry plain Thai on their own paper across all three manga; no glass or box plates inside balloons on the screens checked.
- comic-days サウナと… / さすがにもう… now splits one clause per lobe live.
- Still open: ty 09/17/21/25 merged lobes, cd 13 repeated clause, dark-panel narration (sen 10) still a dark glass plate with blur residue beside it, red emphasis drawn black (sen 31).
- Side effect to confirm with the user: senmanga's chapter title (screen 02) now takes the borderless frosted plate instead of the bordered rectangle box the user asked for after the 8.5 video.
- Timings: senmanga first caption 4.0 s median, all shown about 4.6 s; comic-days and tameshiyo about 5 s first, 10 to 11 s all.

**Balloons keep their own shape (built 2026-10-16).** The balloon test in `Box` compared the cover with the OCR box, but the cover is the lettering footprint a few pixels inside it, so it never fired; balloons whose contour flood failed (tail gaps, cloud edges, colour lettering) took white or glass boxes. Now:
- `ReadablePlacement.OnPaper` decides that lettering sits on paper inside drawn lines: the four sides read pale paper, 7 of 8 rays cross at least 4 px of it, 4 end at a sharp edge (outlines are anti-aliased grey at display scale; a soft gradient has no sharp edge), and the oval inscribed in the measured interior holds at most 3% ink apart from the lettering (real balloons measured 0 to 2.3%; speed lines, art and tree rules 6% and up).
- Such lettering never takes a box or glass: its Thai is set plain (`caption-paper`, transparent, black) over the erased lettering, inside the measured interior, with a box edge that meets no ink outside the lettering, and it may shrink to 12 px. Without a qualified cover it keeps the earlier fit.
- Free lettering outside a frame always takes the frosted plate, borderless with a 3 px radius; a ruled white box is drawn only where the source had a frame.
- Self-checks in `ReadablePlacement.SelfCheck`: oval balloon, open paper, grey art, gradient sky, speed lines, interior and paper-edge boxes.
- Replay (`out-bt` = `60cc3df`, `out-bb` = this change): balloons set (`qa/balloons`, 7 frames of wrongly boxed balloons) boxes 25 → 15 with 7 balloons now plain on paper, failures unchanged (small 4 → 4); sen-live boxes 36 → 30, failures unchanged; ty-survey boxes 36 → 21, failures unchanged, art hidden 533k → 475k px. sen-survey boxes 22 → 19, failures unchanged. cd-survey boxes 51 → 31, art hidden 361k → 186k px, small 14 → 15 (one balloon now plain at 19 px instead of a full-size box), others unchanged. All 14 `check-all` steps pass.

- comic-days and tameshiyo show a two-page spread per screen, so their per-screen times are longer.
- comic-days screens 17 to 20 are invalid: the recorder turned the page on a `restored` export. Fixed in `9f59bd3`. tameshiyo screens 0 and 7 never completed.
- Remaining defects seen live:
  - senmanga: screen 13 has an oversized box; screen 29 keeps a stray "ててて"; one red balloon on screen 31 is untranslated; T05 meaning errors; ซารามะ/ลารามะ.
  - comic-days: screen 10 keeps margin badges 20/21 with Japanese visible and a blurred strip "คาอา~~~"; screen 16 has untranslated SFX.
  - tameshiyo: chapter heading and poems untranslated; family-tree names forced into narrow vertical Thai; blur residue.

Offline placement metrics (`tests/placement-metrics.py`, hard-failure caption counts, baseline → `fccea0b`; raw output in `qa/regress-metrics.txt`):

| Set | Captions | small | off_page | ruled | margin | Treatments at `fccea0b` |
|---|---|---|---|---|---|---|
| sen-survey | 209 | 18 → 18 | 2 → 2 | 2 → 1 | 2 → 2 | 179 plain, 20 box, 5 glass, 5 outline |
| cd-survey | 445 | 18 → 14 | 1 → 1 | 0 → 0 | 11 → 11 | 371 plain, 52 box, 14 glass, 8 outline |
| ty-survey | 313 | 19 → 12 | 2 → 2 | 1 → 1 | 10 → 10 | 276 plain, 35 box, 2 outline |
| sen-live (32 frames of the 8.5 video) | 223 | 11 → 7 | 1 → 1 | 1 → 0 | 5 → 4 | 178 plain, 35 box, 7 glass, 3 outline |

Cramped captions (`qa/tools/narrow.py`, all four sets): 159 → 72.

## Family trees and diagram labels (user reference, 2026-10-16)

The user shared professional Thai translations of family-tree pages (a Siam Inter Comics tree from "A Witch's Life in Mongol" and a fan-translated Jujutsu Kaisen tree). They show how the tameshiyo family-tree page should look:

- Names are horizontal Thai under or beside each portrait, never one glyph per line.
- A tall, narrow name box takes two or three short horizontal lines broken at syllables (มอง/เค, อาริค/โบเค), centred in the box.
- When the box is too narrow even for that, the label may sit just outside it (under the portrait) at the page's body size, instead of shrinking.
- Relation labels on the tree lines (คนเล็ก, คนกลาง, พี่ชาย, รุ่นที่ 25) stay short and horizontal beside the line.
- Notes and footers become ordinary horizontal paragraphs.
- Fix this generally: vertical Japanese in a narrow box becomes horizontal Thai, broken at syllables, with a fallback to a box beside it. Do not special-case family trees.

**Forced label shapes (built 2026-10-16, user-approved design).** The user's rule: most manga keep a fitted horizontal name, even in a narrow box (the 大日下王 king frame stays "กษัตริย์/แห่งดา/นิชิ"). Only when horizontal truly fails are there two honest fallbacks: a syllable stack (แยกพยางค์, one syllable per line: นา/กา/ดา/โน/อิ/รา/สุ/เมะ) and turned text. Order in `Choose` (`SubtitleOverlay.cs`):

1. **Horizontal first.** A short label (at most 16 visible glyphs) from a vertical column keeps any fit, sticker or box of up to 3 lines at 80% or more of the page size, clear of rules and the page edge.
2. **Syllable stack** (`caption-stack`). `ThaiSyllables` splits transliterated names at spoken syllables: a leading vowel or a vowel unit opens one, a bare consonant closes it as a final, ์ and ๆ stay attached, and a lone onset joins the next syllable (กษัต). The stack must stay within 1.2× the column's height.
3. **Turned text** (`caption-rotated`): one line turned 90° clockwise. Only inside a rectangular frame at least 3× taller than wide, with at most 12 glyphs.
4. Otherwise the earlier behaviour applies.

Further rules:
- A stacked or turned name keeps its frame's width, so it leaves neighbouring tree boxes free, and it uses a tighter inner margin.
- Balloons never take a forced shape.
- A fit inside a balloon is kept unconditionally only when `Shape` < .4.
- Self-checks: `CheckForcedLabels` in `tests/overlay` (`--vertical`). It covers the splitter on nine names, a three-line name staying horizontal, a four-line name stacking, a long name in a boxed-in frame turning, and "くそ" in a small balloon staying horizontal.

Light replay (`qa/forced`: the ty-live family tree v08, the ty-survey king page v06 and the ty-live king page v09), unchanged build `out-b2` → `out-r5`:
- small 4 → 2, ruled 2 → 1, margin 3 → 3.
- The tree's นางมิบะไซโนมิ box now stacks as นาง/มิ/บะ/ไซ/โน/มิ.
- The tree's กษัตริย์แห่งดานิชิ box turns 90° inside its frame. It was tiny and overflowing, with 大 still visible.
- Both king pages stay horizontal as before.

Open:
- The bottom-row loose names of the tree (ราชา/แห่ง/วันสี/ขาว and others) still come out as narrow mixed lines. A stack there needs more width than the column, and the neighbouring names block it.
- Horizontal wraps still split unknown names mid-word (แห่งดา/นิชิ), because ICU does not know transliterated names.
- No full-survey replay on this version, because memory was short.

## Next moves, in order

### Quality improvement loop, round 1 (2026-10-18, in progress, UNCOMMITTED)

The user asked for a repeating loop and named it the **quality improvement loop**: fix, then local QA, then a live read, with a QA subagent grading each batch and a resolving subagent ranking fixes. The playbook is `.agents/skills/quality-improvement-loop/SKILL.md` in the main checkout (also uncommitted there). Running the loop is the user's go for one live read per round.

- **Batch graded.** Live comic-days read `qa/cd-video7` (build `238762f`). The QA subagent scored it **7.29/10**:

  | Dimension | Mean |
  |---|---|
  | coverage | 8.42 |
  | translation | 5.81 |
  | fit | 7.23 |
  | legibility | 8.27 |
  | styling | 6.81 |
  | cleanliness | 7.23 |

  - Timings: median first caption 4.93 s, median all shown 10.32 s.
  - The scorecard is `qa/cd-video7/run/judge/scorecard.md`.
  - The 26 captures are now the replay set `qa/cd-live7`, with views v00..v25 = screens 01..26. Its baseline output is `out-base`.
- **Fixes in the working tree** (product worktree, not committed):
  1. **Screen 21 empty spread (live-only).** It was a session bug, not OCR: a zero-shift restore after a page turn kept the old web-text captions.
     - Fix: `LiveTranslationSession.PageReplaced` rejects the restore when the scroll shift is 0 and more than 10% of the frame changed.
     - Test: `tests/layout-hold` (PageReplaced cases).
  2. **Screen 3 stepped narration erased.** `split_chart_regions` replaced a stepped box with only the chart-attached labels.
     - Fix: it now keeps the region unless the labels cover every seed text box.
     - Test: `local-ocr/check.py` check_chart_split, stepped case.
  3. **Screen 22, and the …ん? merge on screen 3.** `visual_regions` gave up when it found more than one clear cut.
     - Fix: it now takes the cut with the deepest pinch (`candidate_pinch`).
     - Test: no unit case yet; it is covered by the `cd-live7` lobe audit.
  4. **Screen 15 syllable-scrap column.**
     - Fix: syllable stacks are now allowed only inside a ruled frame (`rule is null` returns null), and ใ, ไ and ำ syllables count as closed (ใจ|ชอบ).
     - Test: `tests/overlay` CheckForcedLabels.
  5. **Web title box swallowing the date line.**
     - Fix: `recognition_parts` cuts a wide block at clear row gaps of at least half the shorter line, so each line is recognized on its own.
     - Test: `check_line_parts`.
  - **Rejected:** relaxing the neck pinch from 1.33x to 1.25x for screen 6's top balloon. A scalloped thought cloud reaches 1.295 and the cloud assert fails, so the ratio stays at `.75`. Screen 6's bottom three-lobe balloon is deferred too: a diagonal between notches of two necks vetoes the clean cut.
- **Verified.** All 15 `local-ocr/check.py` checks pass, and the app builds (Release, 0 errors).
- **Was running at handoff.** `bash ../qa/tools/round.sh r12 "cd-live7=base cd-survey=r11 cd-live-all=r10 ty-survey=r10 sen-survey=r10 sen-live=r10"`, followed by `check-all`.
  - Results land in `qa/<set>/out-r12/` (`audit.txt`, `lobes.png` and `suspects.png` from `qa/tools/lobe_audit.py`) and `qa/metrics-r12.txt`.
  - If they are missing, rerun the same command. It rebuilds the replay tool into `qa/replay-build`; the old scratchpad `replay-out` was stale and lacked Tesseract.
- **r12 results (finished after the handoff was first written).**
  - All 14 check-all steps pass.
  - The lobe audits are all OK:
    - cd-live7 40/40, with v21 fixed (only v05 is still flagged);
    - cd-survey 58/58;
    - cd-live-all 71/71;
    - sen-survey 18/18;
    - sen-live 16/16;
    - ty-survey 20/21, where the other is the source's own repeated clause.
  - The ty-survey view-22 "did not reach a caption" failure is the known baseline failure.
  - Metrics, r12 against the baseline:
    - **ruled rose by 1** on cd-live7 (1 → 2) and on cd-live-all (2 → 3);
    - sen-live margin 3 → 4, but small 12 → 8;
    - ty-survey small 20 → 19;
    - cd-survey art 437k → 471k.
  - The added ruled caption is the recovered screen 3 narration (cd-live7 trial-03, "และก็ยอมแพ้ต่อความฝัน…" at 12 px). The three stepped boxes are now read, but as one region, so the Thai runs across the box rules.
  - Before committing, either split that region per box (stepped-box lobe split in `visual_regions`) or accept it as better than the old blank erase. The user decides.
  - A Codex delegation (`codex exec -s workspace-write`) died with "Failed to create unified exec process: helper_unknown_error". It changed nothing.
- **Next steps.**
  1. Check r12:
     - every connected passage is OK in each `audit.txt`;
     - the cd-live7 suspects for v05 and v21 are fixed;
     - v02 now reads 大学入った… / そのあとは… / 就職もせず;
     - no failure count rises in `metrics-r12.txt`;
     - all 14 check-all steps pass.
  2. Commit the round (`git commit -F <file>`). Don't push.
  3. Rebuild the app. Run a live comic-days read with `live-read-qa` step 1, using `-Window "コミックDAYS - Comet" -Flow "goto:https://comic-days.com/episode/12207421983488249751,wait:10,flow:26:left"`. Make the frames and video, send the video, then grade and resolve the batch as the next round.
  4. Still open, ranked by the QA subagent:
     - translation slips (ネーム, 0点, ジョーダン, まずい, ナマ; คุณ/ค่ะ register; name drift สึบากิ/ชูบากิ);
     - SFX and logo plates (deferred to the auto-styling feature);
     - stray hallucinated captions on art (สินเชื่อ on screen 10);
     - screen 6 lobes.

Updated 2026-10-17. Connected bubbles are now translated whole and split per lobe, and captions that vanish into their ground flip (`f3a9b97`, `f1b9430`); see the research log. **Work from `.cache/implement-spec/qa/resolution-plan.md`**, which ranks the remaining defects from `qa/experience-audit.md` by harm per effort, with file:line and how to verify each offline. Its items 2 (overlapping OCR boxes sent to side badges), 4 (cd 21 empty spread), 5 (stepped narration), 6 (comic-days 12–13 px Thai) and 7 (syllable-stacked balloons) come next. The older items below remain for history.

0. **Connected lobes merged by OCR** (see the three-manga read under QA scores). The user flagged this as the main remaining error on 2026-10-16.
   - Done: the side-by-side neck test in `visual_regions` accepted only lobes 1.43× wider than the cut; shallow notches measure about 1.4×, so it is now 1.33× (`* .75`). cd-video3 09 (サウナと… / さすがにもう…) now splits; new `local-ocr/check.py` case "Lobes joined along a wide, shallow notch are two balloons" fails on the old ratio. All worker checks pass. Offline harness: `scratchpad/neck.py` runs `visual_regions` on the merged live regions.
   - Still merged: ty-video3 09/17/21. There a cut from a tail corner through the lettering is shorter than the clean cut between the notches, and the "a wider cut cannot bypass lettering across a narrower neck" rule vetoes the clean one. The two deepest concavities are the ink-crossing pair, so "prefer the deepest notches" does not separate it. Needs another signal (for example the column gap at the cut against the gaps inside each lobe).
   - Then fix the repeated clause in distribution (cd-video3 13).
   - The cd-survey replay was redone on both builds after a low-memory kill, and all 14 `check-all` steps pass.
1. **The user's feedback on the 8.5 video (2026-10-15).** Placement items are addressed by the section above, pending the user's final check. Screen numbers refer to `qa/sen-video/run/judge/NN.png`.
   - The chapter-title caption on page 1 is badly arranged ("3 ตอนที่ / ช่วงเวลา…" scattered over the art). Use a simple rectangle box. Screen 00.
   - **Dark background:** white text with a black outline. Today it gets dark or grey blurred plates (screens 07, 08, 27).
   - **Gradient or art background:** glassmorphism, a translucent blurred plate. It reads better and still shows the art underneath (screens 06, 12).
   - **Colour page:** some balloons are not translated, and some colour is wrong. The user's sentence was cut off at "some color". Screens 29 to 31 show red/pink emphasis text drawn black, and balloons and the title banner flipping between translated and untranslated.
   - **The margin side text on the page before the last** (◆甘いだけじゃない…) looks odd. The user will send a better version. Screen 28 also shows an empty stray white box beside it.
   - Claude's own notes from the same run: thought balloons split into scattered pieces (screen 28), Japanese visible under Thai at screen edges (09, 10, 26), and the T05 meaning items below.
2. Speaker register consistency through a chapter (ครับ/ค่ะ, ฉัน/ผม) from the series sheet. This was agreed. Do not swap ผม blindly, because it also means "hair".
4. Colour-page capture and replay, once the user provides a frame.
5. Tameshiyo dense-text placement: narrow vertical name boxes (see Family trees above), untranslated headings and poems, blur residue. Then SFX.
6. Name consistency across a chapter (ซารามะ/ลารามะ).
7. Optional: the 30-page benchmark sheet, and a formal T02 stationary and navigation run.

## How to run things

Run these from `.cache/implement-spec/product`. `.tools`, `.venv` and `models` are junctions to the main checkout. Never delete them.

- **Full suite.** Run `powershell -NoProfile -ExecutionPolicy Bypass -File tests/check-all.ps1 -Dotnet D:/Codingspace/translater-window/.tools/dotnet/dotnet.exe -Python D:/Codingspace/translater-window/.venv/Scripts/python.exe`. Add `-OutRoot <dir>` while the app is running. Logs are UTF-16 in `%TEMP%\check-all-product\<step>.log`.
- **Real-model replay of a saved view.** Build with `.tools/dotnet/dotnet.exe build tests/replay -c Release "--property:OutDir=<dir>/"`. Then run `tests/gpu-lane.ps1 <dotnet> <dir>/ReplayCheck.dll --processing <scene.json> --root . --diagnostics <out>`. A warm multi-view run uses `--processing-sequence <sequence.json>`.
- **Saved survey views.** These are under `.cache/implement-spec/qa/{sen,cd,ty}-survey/vNN/scene.json`: 39 senmanga, 53 comic-days and 23 tameshiyo views. Baseline and candidate outputs are in `out-*`.
- **QA helpers.** These were moved out of the old temp scratchpad into `.cache/implement-spec/qa/tools/`:
  - `narrow.py` scores cramped captions over a survey. Its `S` path still points at the old scratchpad's `replay-out`, so point it at your own replay build.
  - `read.ps1` runs a real-time chapter read.
  - `browse.ps1` and `close-dupes.ps1` handle Comet tabs.
  - `survey.py` and `derive_scenes.py` build scenes.
  - `trial.py` computes corpus chrF through the worker.
  - `judge.py` and `review_sheet.py` support corpus judging.
  - `warmtime.py` and `vram.ps1` take timing and VRAM measurements.
- **Live QA.** Run `tests/live-qa.ps1 -Window "<title substring>" -Out <dir> -Steps "wait:20,left,wait:12,..." -Stationary 10`. Wrap it in `tests/gpu-lane.ps1`, and only run it after the user says go. The Comet tabs are:
  - senmanga, titled "Sen Manga - Comet". Use `pgdn`, about 30 screens.
  - comic-days, titled "コミックDAYS - Comet". Use `left`, 22 screens.
  - tameshiyo, titled "小学館 - Comet". Use `left`, 27 screens.
- **Live read QA (record, time, judge, score).** Follow the `live-read-qa` skill. Use `tests/record-read.ps1`, then `tests/read-scorecard.py frames|report`. `tests/live-metrics.py` now treats each flow scroll as a view and reports `all_shown_s`.
- **Demo video of a live read.** Run `tests/record-read.ps1 -Out <dir> -Window "<title>" -Flow flow:40:7` inside `tests/gpu-lane.ps1`. It runs ffmpeg gdigrab while `live-qa.ps1` uses its `flow:<screens>:<notches>` step: wait for a complete caption export, hold 1 s, then wheel-scroll smoothly. On senmanga 7 notches is about one screen.
  - Then `tests/composite-video.py <dir> x,y,w,h` lays each exported `*.layer.png` over the recording from its export time until the next scroll, crops and writes `video.mp4`.
  - The overlay is excluded from capture, so the raw recording has no captions.
  - The first senmanga video is `qa/sen-video/senmanga-live-thai.mp4`, sent to the user on 2026-10-15. The display is 3840x2160 physical at 150% scaling. gdigrab managed about 15 fps at 4K.
- **Previous-build comparison.** The `baseline-check` worktree holds the pre-implementation build `121075c`, and it is already built. Pass it with `-AppRoot`.

## Gotchas

- In the Bash tool, heredocs collapse `\\n` and `\t`. Write edit scripts with the Write tool, or use Edit.
- Windows PowerShell 5 needs a UTF-8 BOM in any `.ps1` that contains Japanese. Commit with `git commit -F <file>`, because `-m` breaks on embedded quotes.
- The caption overlay is excluded from screen capture by design. Judge renders from the app's exports: create `.cache/live-qa/request` in the app root, and `*.source.png`, `*.rendered.png` and `*.json` appear.
- The test harnesses `tests/overlay`, `tests/layout-hold` and `tests/replay` compile `src/Translumo/Local/*.cs` by explicit `<Compile Include>`. Add any new source file to each.
- `layout-hold` has fake `LocalTranslator`, `SpatialOcr` and `ScreenCapture` classes. Give them any new interface member, such as `WarmAsync`.
- 4K-only replay controls report SKIP when the primary display is below 3840x2160. The user's display changed to 2560x1440 once during the last session.
- Hy-MT2 output varies slightly between runs, likely from four parallel GPU slots. Treat differences of one or two captions as noise.

## Machine state at checkpoint

- No Translumo, OCR or llama-server process is running.
- In the last session the agent closed 11 duplicate Comet tabs, stopped an orphaned llama-server and closed several apps at the user's request.
- fugashi 1.5.2 and unidic-lite 1.0.8 are installed in the shared `.venv`.
- The older feature worktrees under `.cache/implement-spec/` are all merged into product. They are safe to prune after the user agrees.
