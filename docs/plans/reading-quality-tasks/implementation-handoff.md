# Reading quality handoff

Updated 2026-11-23, Asia/Bangkok. The current checkpoint below takes precedence over the earlier, interrupted and historical checkpoints.

QA practice is now indexed in [Reading QA practice](../../agents/reading-qa/README.md): workflow, replay/CLI commands, live recording, evidence, specialist grading and delegation. Use that guide for procedure and this handoff for current status and user decisions.

## Sprint 17: user's own chapter, live read (2026-12-06)

The user read a comic-days chapter with the stage 1 tracing-paper build (pipeline `f3dc48d`) and reported undetected text, uncleaned Japanese, and untranslatable text taking too much of the screen. One authorised recording, 13 unique screens: `qa/sprint-17-20261206/` (`sprint.md`, `grade.md` verdict `fix`, `debug.md` eight ranked causes). Stopped for user decisions (sound effects, advert pages, display text with an incomplete cover, minimum caption size, recording one accessibility tree). Proposed next: replay the 13 views on V23 first. The same file records the measured VRAM breakdown and the small uncommitted `perf/ocr-headroom` change (worktree `ocr-headroom`).

## LATTE, Sonnet markers and nightly channel (2026-11-23, latest)

Vision change (2026-11-22): local first, but opt-in cloud translation (Sign in with ChatGPT, API keys; Claude via API key only) ships in a **nightly** channel, text only, with an impact disclosure. `implement/integrated-20261103` is merged into reading-product (`4307883`). Work continues on `implement/nightly-cloud`:
- `aee026b` LATTE Thai word tiers (OpenThai2.0-LATTE-WordSeg-Lite, ONNX, CPU): no break inside a morpheme; inside a word .9, inside a compound .5. [Replay result](../../../../qa/latte-replay-20261123/result.md): blind TH line breaks 5.15 → 7.25, Green 69 → 38 over 60 changed captions; layout about even (prefer 13 base / 9 LATTE / 38 tie) with regressions: genealogy names moved to the margin, some smaller fonts and orphan short words. check-all 22/22.
- `9a3b28e` `-p:Channel=nightly` (NIGHTLY constant, `Cloud/` compiled only there), PR check builds it, `.github/workflows/nightly.yml` publishes a rolling `nightly` prerelease on merges into local-translator. Nothing pushed. macOS needs a non-WPF UI first. [SIWC reference](../nightly-cloud/siwc-reference.md).
- [Sonnet 5.5 clause markers](../../../../qa/sonnet-markers-20261122/result.md), 70 joined passages, blind: Blue 12 → 4, Green 10 → 2, preferred 29/39 vs 14/19; no latency cost. Markers suit a capable cloud model (Hy-MT2 got 4/8), so they belong to the cloud backend, not the local model.

Next: SIWC + API-key backend in nightly (read `/siwc/request-client-id` and `/siwc/website` first), markers in the cloud prompt, then a live read with the user's OK. Open: the fixture contains short caption snippets (check before the repo goes public).

**LATTE tuning sprints 01–07 (2026-11-23..25), user stopped at V9.** Seven [sprint workflow](../../agents/reading-qa/README.md#sprint-workflow) rounds on the private Sen dev corpus (192 views, 1299 common Thai captions; test split untouched), records in `qa/sprint-0N-*/` (grade, debug, check logs). Candidate: **V9 = `tune-v9` `80cd62f`** in worktree `qa/latte-tune-20261123/wt-v9` (on `f3dc48d`, not merged): one-morpheme captions stack by syllable (古事記 โค|ชิ|กิ), silenced clusters never open a line, clause-opener and honorific/name break costs, number classifiers, portrait display stacks, near-anchor placement, bench/replay-gate harness fixes. check-all 22/22. Model graders (unblinded, not human): TH line breaks base6 5.6 → V9 ~7.6; V9 best of V7–V11, narrowly. Open in V9: four reflowed captions (dungeon-meshi-1 v08 r8, ภูมิภาค|กลาง, lone ถ้า, เห็น|แล้ว!), 皇位継承 title 34.6 → 28.6 px, orphans 279 (target ≤269); V10/V11 fixed the title and ไบ|กัน|มิโยชิ but traded phrasing or reopened lone จะ. Clause-opener pricing reached a tradeoff: don't repeat blanket penalty changes without candidate traces. Gates: blind human/TH grading, test-split final check and integration need the user's OK. User decisions pending: 12 px vertical 秀知院 title (rotate or overflow), abstain policy for withheld free text and near-edge text, คุณ + lexicon names.

**Sprint 15 → V19 candidate (2026-11-26):** branch `v19` in `qa/latte-tune-20261123/wt-v19`, head `5841f77` (V18 + clean/split/style + two fix rounds; check-all 22/22; replay `qa/ty-live-v19c-full` succeeded). Codex grade round 3 (`qa/sprint-15-20261126/grade-3.md`) vs V18: 12 better, 1 worse, 5 mixed, 9 unchanged. Targets: contents page cleaning 3→9 (right) / 3→8 (left), two-lobe split 5→10, page-20 title 3→8, page-17 lobes and cover title kept. Verdict FIX with smaller open items: a few short captions shrink to 12–14 px (trials 11, 15, 22), a word break in จักรพรรดิ (trial 26), trial-23 foliage re-erased, trial-03 r6 placed low, trial-17 poem phrasing. The fixes are oscillating between rounds. Not merged into product. Video `qa/latte-v9-video/ty-v18-vs-v19.mp4`. Deferred: keep the unsplit OCR when a bubble is split (page-13 様→横); ruby readings for names. **User rating V18 = 7.7/10 (2026-11-26, V9 was 7.5).** Video notes: trial-17 is a big win; open items are (a) contents page should clean neatly (ruby + ghost outlines + interpolated smears, sprint 15 → `clean-v19`), (b) contents names mistranslated because ruby readings are ignored and OCR misreads, (c) trial-13 near-duplicate clause from the post-split re-OCR 様→横 (keep the unsplit OCR text and redistribute it), (d) trial-19 title: Kanit 275 on a heavy source, no plate over screentone, `**` markdown leak, その参 mistranslated, (e) trial-21 two-lobe cloud え…？ / 私たちですか？ merged into one caption. Minor residue and arrangement spots were skipped by the user. **New baseline V18 (2026-11-25):** `split-v18` `dcffaca` in worktree `qa/latte-tune-20261123/wt-v16`, not merged. It is V9 plus local lobe-geometry fixes from sprints 12–14: mixed-box lobe recovery, concavity and notch splits, proven paragraph boundaries kept, and a narrower paper-fit guard. check-all 22/22; full ty-live replay `qa/ty-live-v18-full` succeeded 27/27. The Codex grade (`qa/sprint-14-20261125/grade.md`) is a **pass**: 6 better, 0 worse, 21 unchanged on geometry alone, and the user's marked splits are fixed. Wording differs between runs in 25 of 27 views even with identical OCR and boundaries (Hy-MT2 run-to-run, parallelism 4→1), so paired comparisons must separate wording noise from what a change actually did. Open: the v12 name OCR got worse after splitting (`白日子樣`→`白日子横`); poem residue remains.

**Release gate has three parts, not one (user, 2026-11-28):** "A Sen dev 'pass' only means every text got a Thai caption. It does not check cleaning or translation quality, so it can't guarantee the release by itself." A backend release claim needs all three, on all 10 local titles: **(1) coverage:** the replay passes and no readable text is left without Thai; **(2) cleaning:** `qa/tools/leftover_text.py` (the product's own detector and recognizer re-run on each `cover-only.png`; counts captioned regions where Japanese is still detected; validated on kj 10/09, where it flags the regions the grader listed) plus the visual-layout specialist's `cleanliness` score and critical count; **(3) translation:** the Japanese-source specialist (`ocr`, `coverage`, `split`, `meaning`, critical = the reader is told something the source does not say, or a readable sentence has no Thai) and the Thai-language specialist (`naturalness`, `register`, `linebreaks`), rubric in `docs/agents/reading-qa/review.md`. All three specialists score the same fixed sample, `qa/sprint-16-20261128/quality/sample.json` (48 views, seed 20261128: 4 each from ty, kj, cd, sen-live and 2 from each of the 16 Sen dev chapters), so candidates are comparable; results in `quality-ja.md`, `quality-th.md`, `quality-layout.md`, `quality/leftover-v22.json`, `quality/leftover-v19.json`. These are model reviews, not human acceptance. The numeric bar for "stable" is the user's decision once the first numbers are in. Known ceiling: Hy-MT2 1.8B scored 2.0-3.1 of 5 on meaning in the judged corpus; layout and cleaning cannot raise that.

**V23 full run and human grading packet (2026-11-29, 4K display restored).** V23 = branch `v23` at `8a08c13` in `qa/latte-tune-20261123/wt-v23` (adds the tiny-balloon last tier: 16 DIP caption centred on its source, spilling past the balloon with a contrasting outline; user decision "acceptable, just not bad to read"). check-all 22/22 at `9ad2db3` and at `8a08c13`. Replays with build `build-v23c` (`9ad2db3`, before the tiny-balloon tier), `qa/sprint-16-20261128/out-v23n` (Hy-MT2) and `out-v23s` (Sonnet 5.5 via `run-sonnet.sh`, log `out-v23s-sonnet.jsonl`): ty, kj, sen-live pass with both; cd passes with Hy-MT2, 1 failed check with Sonnet (view-21/28 rendered text shortened); **Sen dev 192: 7 failed checks with either translator** (V19 54, V22 17; one of the 7 is the tiny balloon, fixed after this run and not yet replayed); sealed test titles `seq/sen-test.json` (opened once for the final check on the user's go-ahead, no tuning): 2 failed checks Hy-MT2, 1 Sonnet, all joined passages on one view. Preflight vs V22 flags 21 "lost" regions, all pause marks V23 keeps as drawn (not a regression). Leftover-text check V23: 52 of 2426 captioned regions (2.1%; V22 2.9%), uncaptioned 14 (V22 43); `quality/leftover-v23.log`. **Human grading packet for the user's sister (knows the titles, has the Thai editions): `qa/sprint-16-20261128/packet/title-NN-*.pdf`, 10 titles x 6 sheets, blind A/B (mapping per title from `packet-salt.txt`, key in `packet-key/`, never hand the key to the grader); built by `qa/tools/grade_pdf.py` + `build-packet.sh`; delivered to the user 2026-11-29. Her ticks (correct / off / wrong per text, 0-5 per page) are the human translation measure; enter them when returned.** Blind model review of both translators on the fixed 48 views: `quality/arm-p` (Hy-MT2) and `quality/arm-q` (Sonnet), `result-{ja,th,layout}.md`. The user will decide the translator path (larger local model / optimisation) from these comparisons.

**Blind local vs cloud result, V23, fixed 48 views, model reviewers (2026-11-29):** meaning (`quality/arm-p/result-ja.md` Hy-MT2, `arm-q/result-ja.md` Sonnet 5.5), 515 translated regions each: **Hy-MT2 237 correct (46%), 181 correct OCR but wrong meaning (35%), 89 wrong OCR (17%), meaning 4.96; Sonnet 399 correct (77%), 28 wrong meaning (5%), 88 wrong OCR (17%), meaning 8.22** (kj 3.1 vs 6.8, cd 4.3 vs 6.5, Sen dev 5.2 vs 8.5). Thai (`result-th.md`): naturalness 7.27 vs 8.27, register 7.77 vs 9.21, linebreaks 7.91 vs 7.88, unnatural phrases 153 vs 89, inconsistent names 26 vs 10. Consequences: the local model's headline did not move from V22 (46%) despite the recognition work; a stronger translator removes about 150 of the 181 mistranslations; wrong OCR (17%) is now the shared ceiling for any translator, so recognition is the next lever after the translator choice. Sen dev with the tiny-balloon build (`out-v23d`, `build-v23d`, `8a08c13`): 6 failed checks (tiny balloon fixed; one different region failed, translator output differs run to run).

**Cleaning review V23 (`quality/arm-p/result-layout.md`, model reviewer, 2026-11-29):** cleanliness 7.81 (V22 6.90), fit 8.73 (8.79), centring 8.15 (8.56), sizing 7.27 (7.98); 515 regions: 380 clean (73.8%; V22 72.7%), 51 minor, 84 visibly not clean (16.3%; V22 15.4%); 141 critical (84 manga content, 57 site/browser; 127 remaining Japanese or missing Thai, 9 artwork alterations, 5 margin captions). cd still worst (4.75). Different reviewer run than V22, so small differences are within reviewer noise: cleaning is not measurably better per region, and sizing/centring scored lower (undersized captions reported widely); not yet diagnosed. Sealed titles with the tiny-balloon build (`out-v23d/sen-test`): 1 failed check (joined passage, view-06).

**First three-part quality measurement, V22 (`9ed19de`), 2026-11-28, model reviewers (Codex, unblinded, not human acceptance), fixed 48-view sample:** **Meaning (`quality-ja.md`): 501 translated regions: 232 (46%) correct OCR and correct meaning, 184 (37%) correct OCR but wrong meaning, 85 (17%) wrong OCR; means OCR 8.44, coverage 8.27, split 8.46, meaning 4.94; 187 critical occurrences on 43 of 48 views** (per set meaning: ty 4.75, kj 3.75, cd 4.75, sen-live 6.25, Sen dev 4.97). **Thai readability (`quality-th.md`): naturalness 6.85, register 7.29, linebreaks 7.27 over 515 captions; 161 unnatural phrases, 133 bad breaks, 26 inconsistent names, 6 critical;** ty and kj lowest on register (court dialogue in ordinary politeness) and names (eight renderings of the same people on kj 08). **Cleaning (`quality-layout.md`): cleanliness 6.90, fit 8.79, centring 8.56, sizing 7.98; 521 regions: 379 clean (72.7%), 62 minor (11.9%), 80 visibly unclean (15.4%); 123 critical on 35 views (110 Japanese without Thai or under it, many of them undetected SFX and labels and 35 website/browser UI; 7 margin captions; 6 artwork replacements);** cd worst at 4.5. The detector check (2.9% leftover) is a floor: it does not count ghosts, smears or art damage. **Consequence: meaning is the weak dimension and 37% of regions are wrong with correct OCR, i.e. the Hy-MT2 1.8B ceiling (earlier judged corpus 2.0-3.1 of 5); cleaning, layout and grouping work cannot move it, recognition fixes address only part of the 17%. Whether "stable backend" may ship with that, or needs the opt-in cloud translator (Sonnet about 4.7 of 5 earlier), is a user decision; a human spot-check of the reviewer's strictness was offered.**

**Cause breakdown of the meaning result (`qa/sprint-16-20261128/debug-quality.md`, provisional: the reviewer gave per-view totals, not region ids; 170 of 184 and 80 of 85 allocated):** the 37% "correct OCR, wrong meaning" bucket is NOT all model ceiling. Primary error types: wrong term or sense 46, names and readings 41, speaker/possessor/kinship 25, other proposition changes 15, split or grouping 11, negation 6, numbers 4, phonetic interjections 3, register 2, other 17, unallocated 14. Estimate (low confidence in the split, moderate in the ranking): about 55 pipeline-addressable with the same model, about 25 needing more observed context, about 104 with no credible repair short of a stronger translator. Upper bound if every wrong-OCR region were fixed and then translated correctly: 317 of 501, about 63%. OCR classes (overlapping tags): website content 24, ruby-adjacent 13, order or mixed units 13, display lettering 13, small text 9, numerals 9, similar kanji 8, other 18; every recognition crop is resized to 224x224 (`local-ocr/onnx_recognizer.py` ~152). **Ruby is in the crop but never extracted: no base/ruby pairs reach recognition or translation; a base read that disagrees with its ruby is detectably wrong (鍛/殺, 残党/残念), but ruby can be expressive (五十嵐 glossed アイツ), so it cannot be applied blindly.** Whole-passage translation already exists (`CanonicalTranslation.cs` ~83); neighbouring context is rejected for canonical requests (`local-model/worker.py` ~315); earlier context and series-profile hints made Hy-MT2 worse. **Fixed now (`v23` `local-model/vocabulary*`): the term sheet matched inside longer words (`いてっ` inside `どいてっ`, so "move aside" became "ouch"); the entry now applies only as its own exclamation, with controls.** Ranked next steps from the diagnosis: complete reading-unit extraction; proven passage membership and order; a small audited set of general Thai terms; extract and transport ruby/base pairs; qualified name transliteration from readings; numeric assertions; a bounded neighbour-context experiment (high leakage risk, do not ship on plausibility). **Recognition experiment (2026-11-28, same recognizer, raw captured pixels, display-independent): sen-dev 78 r7 reads correctly (鍛) from the raw tight crop but 殺 from the pipeline's prepared crop (same region plus an 8 px margin, 115x284 vs 99x268), and sen-dev 190 r9 reads 残念 as one tall column but 残党 when split in two. So both flips are effective-resolution losses from squeezing a multi-column or long unit into the recognizer's fixed 224x224 input, not model limits and not ruby (there is no ruby beside 鍛). Direction: recognise per column / per bounded line and join, measured on a reference before changing anything.** A provisional model-made reference transcription exists for 12 of the 48 sample views so far (ty, kj, cd: 286 units; `quality/reference.json`; the 36 Sen views are being transcribed in three batches; never fed to the product). **`qa/tools/ocr_score.py` scores recognition against it (saved regions, or `--fresh <worktree>` to re-run detection and recognition on the captured pages, GPU, display-independent). First numbers on those 12 views, V22 saved: dialogue CER 0.9% (99 of 107 groups exact), narration 6.4% (31 of 42), label 26%, title 56%, manga text overall 4.5% (142 of 166 exact); website text 24% with 33 of 94 undetected; SFX 42% with 8 of 12 undetected. V23 fresh: manga text 4.4%.** **The reference now covers all 48 views (691 units, 59 marked uncertain and excluded, 165 with ruby, 136 not detected by the product). Baseline V22 saved recognition on the full reference (`quality/ocr-score-v22-saved-48.json`): dialogue CER 1.7% (302 of 332 groups exact), narration 11.7% (64 of 88), label 7.8% (11 of 27 undetected), manga text overall 5.3% (379 of 439 exact, 86%); website text 24%; SFX 43 of 53 undetected. Of 53 manga-text groups with errors on the first 36 views, 25 have one wrong character and 13 have six or more, and those 13 hold 76% of the wrong characters (structural failures, mostly narration).** A local page for a Japanese reader to verify the reference where it matters (147 items: disagreements with the product, uncertain spans, undetected units; answers export as JSON) is at `qa/sprint-16-20261128/quality/reference-check/index.html`; not published. These measure agreement with a model-made reference: use them to compare candidates. **Recognition change merged into `v23` (`104fd07`, worker `worker-reco`, verified by the coordinator with a fresh `ocr_score` run): an over-long column is split at an ink-free gap and the crop margin trimmed where it costs resolution; full reference, fresh detection and recognition: manga text 315 → 302 wrong characters (5.5% → 5.2%), dialogue unchanged at 71, narration 213 → 200, one fewer perfectly read group, about 5% more recognition time; both known flips (鍛, 残党) now read correctly through the pipeline. Measured and rejected: broad column splitting (dialogue 8 → 30 on 12 views), zero margins, square padding, luminance preparation.** Remaining mass: 64 manga-text groups with errors, 33 with one wrong character, 13 with six or more holding 216 of 302 wrong characters; two views (sen-dev-012 and kj-003) hold 140. **Second recognition change merged into `v23` (`worker-reco2`, verified by the coordinator's fresh `ocr_score` run): a vertical paragraph is split into columns only when its characters would fall below 12 px after the 224x224 resize, and a broad duplicate envelope whose children already own all its lettering is removed. Manga text 302 → 269 wrong characters (5.2% → 4.7%), dialogue unchanged (71; 302 of 334 exact), narration 200 → 167. Threshold curve (dialogue / narration wrong characters): baseline 71/200, 10 px 71/201, 12 px 71/188, 16 px 77/187, 20 px 115/189, 28 px 130/191. From the V22 baseline of 315 the manga-text total is now 269 (5.5% → 4.7%).** Not helped, per group: slanted mixed-size prose over tone and outlined promotional text (sen-dev-012, 99 wrong characters), coloured display lettering (cd-024), two lobes in one rectangle (sen-dev-038), neighbour text read into a crop (sen-dev-030, sen-dev-100 r0), one dense paragraph one error worse (kj-003 r4). `ocr_score.py` was made deterministic (ties between kinds). `v23` now also carries the vocabulary fix `1f49eba`. **Measurement recommendation: a human-checked reference for the frozen 48 views (base transcription, ruby, reading order, passage membership, a few meaning assertions per unit), then automatic character error rate plus blinded assertion checking; needs one pass by a Japanese-Thai competent person.**

**Release path (user, 2026-11-28):** (1) make the Sen dev replay pass (192 views, `succeeded` true, one run); (2) then run the 10 local titles (8 dev + the 2 sealed test titles: the user's go-ahead to open the test split once for this final check, not for tuning); (3) declare the backend stable; (4) then UI/frontend for readability. Pass honestly: fix the cause or classify a detection correctly; never weaken a check. **Gap to step 1 on V22 (`9ed19de`):** Sen dev renders 192 of 192 views but 32 translated regions get no caption (`qa/sprint-16-20261128/sen-dev-v22-failures.txt`; about 15 are 2-13 px detections, about 17 ordinary-size text; reports name 14 single + 3 joined first failures), and the two-pass replay leaks about 180 MB per view, so one run stops near view 139 (worker on it). **Diagnosis `debug-sen.md` (all 32 regions + 3 joined passages inspected): mostly recognition/grouping, not layout.** 19 = outlined display lettering split into scraps because glyph counters are taken for balloon paper (`local-ocr/worker.py` `paper_pieces` ~1710); 2 duplicate owners (+ joined Sen 8); 4 paragraphs cut across their lines with wrong OCR and so wrong Thai (Sen 29, 96); 2 text cut by the capture bottom (must not be exempted as incomplete); 3 real text that does not fit (+ joined Sen 99); 2 genuine punctuation ・/。 (`TextRegion.cs` ~262); 1 joined passage with no legal split (Sen 77). Several failing captions would be mistranslations if forced to appear. Workers started 2026-11-28 in fully linked worktrees: `wt-v23-ocr` (worker.py, items B-E) and `wt-v23-marks` (TextRegion.cs, item A); the layout/passage items F-G wait for `debug-v22.md` because both touch `SubtitleOverlay.cs`. The layout bench can report success while an old omission remains (it restores only published captions): the Sen dev pass must come from one real 192-view replay. The replay leak is fixed (`bcbb0c8`: closed replay overlays stayed referenced by queued dispatcher work; verified on real views, memory check added). **Regrade `grade-v22.md` (model, unblinded, native runtime both sides): FIX.** Cleaning ty 7.4→8.0, kj 6.0, cd 6.5, sen-live 5.5, Sen dev 4.5→4.8; 123 known defect clusters: 22 fixed, 37 improved, 61 unchanged, 3 worse. Blocking regressions: kj 08/07 genealogy cells (Japanese strokes return, r27 to the margin, rules crossed), sen-dev 140/07 r1 caption lost, ty 20/19 r23 broken connector line through the Thai, several smaller captions and new strokes. Confound found by the grader: Thai wording differs between two runs on 155 of 290 views although both use the native runtime, so the translator is not reproducible run to run; verify layout regressions with frozen text. **Diagnosis `debug-v22.md` (78 frozen-text bench runs): the regressions are real except one.** kj 08/07 = recovery flood exhausts the shared page budget (`79cb4f6`, `SourceCover.cs` ~663); ty 20/19 line and sen-dev 75/02 "!" = halo path replaces the accepted footprint with residue-repair pixels (`fa692af`, `SourceCover.cs` ~1698); four caption shrinks = cover masks feed text calibration (`fa692af`); sen-live 30/29 shrink = a smaller earlier-tier sticker ends the search (`0547e3e`); ty 16/15 residue (`fd3fbd2`); sen-dev 65/85 and the cd buttons/icon = the new reconstruction request exposes rectangular inpaint masks that include art (`f579003`, `26a85c6`); sen-dev 140/07 lost caption is NOT a regression: an old small-balloon placement failure exposed by wider Thai. Translator variance = four concurrent requests with continuous GPU batching (`local-model/native_server.py` ~60, ~215), predates V19; remedy: QA-only recorded responses through the `REPLAY_WORKER` seam. **Five workers in flight (2026-11-28, all from `v22` `bcbb0c8`, worktrees fully linked):** `wt-v23-ocr` (worker.py grouping, Sen dev items B-E), `wt-v23-marks` (punctuation), `wt-v23-cover` (SourceCover/LetteringEraser regressions), `wt-v23-layout` (SubtitleOverlay: candidate selection, small-balloon fallback, grey-rule fit, sizing decoupled from masks, joined passage, retained-ink obstacle), `wt-v23-record` (recorded translations for reproducible replays). **Worker results so far (each verified by the coordinator, each on its own branch from `v22`):** `v23-marks` `9f04f02` (pause marks ・ 。 … kept as source; lexical text still requires translation; 2 of the 32); `v23-ocr` `6096e79` (PARTIAL: the worker confirmed `paper_pieces` ~1710 but reverted its repair because it broke protected ty trial-17; the coordinator then made a closed paper piece require a glyph's extent and folded undersized leftover pieces into their nearest piece: Sen 144/11 8→1 and 3→1, Sen 75/02 13→4, 78/05 10→3, 190/09 8→3, ty controls and `local-ocr/check.py` pass; three units are still split into large pieces and `local-ocr/check_display_ownership.py` keeps failing on them on purpose; no area ratio separates a halo around outlined lettering, 0.57, from the ty-17 balloon, 0.61); `v23-record` `d201d87` (QA-only recorded canonical translations through `REPLAY_WORKER`; existing outputs cannot seed the store, one fresh recording run is needed; recorded runs are not timing evidence). **Group B is now solved at the grouping level (`v23-ocr` `53b308e`, design in `debug-ocr.md`):** a closed paper piece counts as a balloon only when every glyph component assigned to it lies inside its own outline (the failing units had 30-75% of their assigned lettering outside it, the protected ty balloons 0); all seven fixtures in `local-ocr/check_display_ownership.py` stay one unit, the ty lobe controls and `local-ocr/check.py` pass; recognition and Thai there still need an inference run. `v23-layout` `c3d03a3` (verified, partial): sticker candidate selection and the minimum-word-width fallback (sen-live 30/29 r17 back to 20 px; sen-dev 140/07 captioned with either wording); sen-dev 171/02 r14 (needs 61.5 px in a 38 px container) and joined 99/02 still fail. **First objective cleaning numbers (`qa/tools/leftover_text.py`, all 290 views, share of captioned regions where the product's detector still finds Japanese): V19 3.2% (78 of 2450), V22 2.9% (70 of 2452); per set V19→V22: ty 0.9→0.9, kj 4.3→7.5, cd 7.5→3.3, sen-live 1.5→2.0, Sen dev 2.0→2.6; about 43 translated regions without a caption and about 123 never-detected Japanese items in both.** The worst V22 views match the grader's and debugger's list (kj 08/07, sen-dev 75/02, kj 10/09). The detector does not see pale ghosts or art damage. **V23 integration (`wt-v23`, branch `v23`, `a5f7a9c`) merges** `v23-marks` `9f04f02`, `v23-ocr` `d68f0f7` (group B containment rule + group C ownership reconciliation), `v23-record` `d201d87`, `v23-layout` `c3d03a3`, `v23-cover` `56b3cab` (kj 08/07 seven cells clean and local again, ty 20/19 connector gone, sen-dev 75 punctuation, sen-dev 65/85 smears; all saved-pixel, verified by the coordinator on a fresh build). **Real-model evidence before the cover merge (`out-v23a/sen-fix`, the 17 Sen dev views that had uncaptioned regions): uncaptioned 32→5, scrap detections 33→0; the split display units are now read as whole sentences (sen-dev 75 correct; 78 and 190 each have one misread kanji beside ruby, 鍛→殺 and 残党→残念, which flips the meaning; date banners have garbled digits).** **CORRECTION (2026-11-28, evening): the `CheckLargeFreeLabel` failure on `a5f7a9c` was NOT an integration conflict. The primary display changed from the 3840x2160 screen to the laptop's 1920x1080 panel between the cover verification and the merge check; OverlayCheck default and ReplayCheck default now also fail on the untouched `v23-cover` branch that passed an hour earlier.** `worker-layout3` "fixed" the symptom (prefer the larger safe missing-patch caption over an identically wrapped smaller box); that change was validated only on the wrong display, so it is NOT in `v23`: patch and its check are kept in `qa/sprint-16-20261128/set-aside/`. The same worker reports layout items 3-6 unchanged (item 3: the longest legal Thai unit needs 89.5 px in a 72 px cell; item 5 conflicts with `tests/replay/Program.cs` ~2167 requiring one caption per joined member; item 6: the kept labels have no separate geometry), but its measurements were taken on the 1920x1080 display and must be redone. **All render-based verification (OverlayCheck, ReplayCheck, layout-hold, check-all, GPU replays, live reads) is blocked until the 3840x2160 screen is the primary display again;** `qa/tools/display.ps1` reports the resolution and `run-all.sh` aborts otherwise. Valid evidence taken on the 4K display: everything up to and including `out-v23a/sen-fix` and the `v23-cover` verification. Display-independent work continues (Python OCR checks, ColorStyleCheck, reviews of saved evidence). Still open: group D (complete reading lines for slanted prose and profile typography; `local-ocr/check_reading_units.py` fails on purpose), group E (capture-edge text needs a C# representation for a complete visible part plus a clipped remainder: `TextRegion.cs` ~218, ~345, `SpatialOcr.cs` ~918/1050, `tests/replay/Program.cs` ~2532), sen-dev 171/02 r14 (61.5 px needed in a 38 px balloon, no free paper nearby: needs a user rule), joined sen-dev 99/02 (ruby outside the lettering core survives cleaning), ty F10 post. Earlier note: workers started for groups C, D, E (`worker-ocr2`, design `debug-ocr.md` sections 2-4; E must not stop at marking text incomplete) and layout items 2b-6 (`worker-layout2`). `v23-cover` and `v23-layout` still running. Next: review each, merge to `v23`, check-all, preflight, record translations once, then ONE 192-view Sen dev run.

**User verdict on V19 (2026-11-28):** watched the V18 vs V19 video: "slightly better. Mostly, it still not inpaint the Japanese text properly." V19 `5841f77` is the baseline to beat (not merged to product). User asked for the QA loop to run until satisfied, across all test cases. **Sprint 16 (in progress, `qa/sprint-16-20261128/`): cleaning only.** Baseline V19 on every dev set (`out-v19c/`, ty at `qa/ty-live-v19c-full`): ty 27 pass, cd 26 pass, sen-live 32 pass, kj 13 fail (badge collision), Sen dev 192 fail (stopped at trial 100 on a translation output limit, older than V19; 53 first-failure "no caption" assertions). Model cleaning grades (unblinded Codex, sample on the non-ty sets; `grade-ty.md`, `grade-all.md`): ty 7.4, cd 6.5, kj 6.0, sen-live 5.5, Sen dev 4.5; all FIX. Causes (`debug.md`, `debug-b.md`): eraser counts flat ground as success while edge-connected lettering is copied back and beats a delivered patch; bare Thai over un-erased Japanese when OCR boxes overlap; complete inpaint not accepted as placement ground on undimmed pages; pale ghosts = glyph halo wider than the one-pixel sampled mask, then protected as art; container recovery paints a text-width strip through art; rectangular inpaint holes include art (not fixed); SFX and handwriting never detected (out of scope). `residue.py` is a pointer only: it overstates the inpaint path (redrawn art counts as residue). **V20** = branch `v20` `34fcc96` in `qa/latte-tune-20261123/wt-v20` (V19 + eraser, renderer, replay/session and grey-rule workers + coordinator fixes; check-all 22/22, `check-all-v20b.log`; build `build-v20b`; replays `out-v20b/`). **V21** = branch `v21` `557eb21` in `wt-v21-contour` (V20 + halo cleanup + component container recovery; build `build-v21`; replays `out-v21/`). Open in V21: F10 post erased by the sampled mask; inpaint smears and art inside rectangular holes; overlapping OCR boxes resolved by lettering support; replay does not re-request reconstruction for rejected NotNeeded covers (live does), so replays show a white fallback square there. Nothing merged to product, nothing pushed. Sealed test titles only for the final check. Stopping a replay needs the `run-all.sh` sh loop killed first, or it starts the next set.

**Sprint 16 status, end of 2026-11-28 (supersedes the V20/V21 identities above).** **V20c** = branch `v20` `b509fec` (`wt-v20`, build `build-v20c`): check-all 22/22 (`check-all-v20c.log`); replays `out-v20c/`: ty, kj, cd, sen-live pass; Sen dev runs all 192 views in one sequence for the first time, 16 failed views (V19: 53, stopped at 100). Regrade `grade-v20c.md` (model, unblinded): **FIX, do not promote**: cleaning ty 7.4→7.5, kj 6.0→6.1, cd 6.5, sen-live 5.5, Sen dev 4.5→4.8; regressions: sen-dev 171/02 r10 loses its caption, ty 06/05 r16 moves to the margin, three captions shrink to 12-13 px, white fallback squares cut a balloon contour and site buttons. Causes in `debug-c.md`: grey-rule restriction (`d403dbf`) and the NotNeeded→FallbackSquare decision (`26a85c6`). **V21c** = branch `v21` `3e3ce8f` (`wt-v21-contour`, build `build-v21c`) = V20c + halo cleanup + component container recovery + repairs: check-all 22/22 (`check-all-v21c.log`), preflight 0 new failures on 289 saved views, ty replay `out-v21c/ty` pass. On full ty pages pale ghosts drop (B16 3728→497, B18 5844→722 pale px) and cover-through-art damage goes to 0 on F03/F06/F08/F16; F10 unchanged; new blemish: a dashed connector line under one genealogy caption (trial 20). V21c still carries the V20c regressions; the other four sets are not replayed yet. **Live read (user OK, Comet opened by Claude per the 2026-11-28 decision):** V21c on tameshiyo, Best quality, `qa/live-20261128-v21c-ty1` (40 s driver wait: stopped at page 3), `-ty1b` and `-ty2b` (90 s wait via the new `LIVE_QA_SCREEN_WAIT`): 26 of 27 pages completed in 24 minutes, 30-90 s per page, median complete 34-40 s; video `qa/latte-v9-video/ty-live-v21c-6x.mp4` sent to the user. The run was 2-3x slower than the October t20/t21 live reads (about 9-39 s per page). **Cause (`debug-live.md`): a QA setup error, not the product.** Candidate worktrees V12-V21 had `.venv` and `models` links but no `.tools`, so `local-model/worker.py` silently used the one-slot compatibility translator instead of the native four-slot runtime (V9 replay report: `observedParallelism` 4; V18 onward: 1). All V18-V21 replays and this live read ran that way: comparisons among them hold, their timings do not describe the product, and wording may differ slightly from the native runtime. Fixed 2026-11-28: `.tools` linked in `wt-v19`, `wt-v20`, `wt-v21-contour`, `wt-v22-*`; `run-all.sh` aborts when a link is missing; rule in the reading-QA README. **Live read redone on the native runtime (2026-11-28, `qa/live-20261128-v21c-native-ty1`, `-ty2`, standard 40 s driver wait, machine otherwise idle): 27 of 27 pages complete in about 7.5 minutes; 25 timed page turns: median 15.7 s to complete, max 24.9 s, min 4.4 s; median first caption about 6.2 s; no rescans after completion; peak GPU memory 5.6 GB.** That matches or beats the October t20/t21 reads. The slow recordings `live-20261128-v21c-ty1`, `-ty1b`, `-ty2b` and the video `qa/latte-v9-video/ty-live-v21c-6x.mp4` show the one-slot runtime and are kept only as evidence of the setup error; the corrected composites are `video.mp4` inside the two native folders (kept on the PC, not sent). Replays on the native runtime: `out-v21n/` (V21c) and `out-v19n/` (V19), started 2026-11-28; use these, not `out-v19c`/`out-v20c`/`out-v21c`, for any timing. Also from `debug-live.md`, real product costs: cancelled translation work is not interrupted on a page turn (20 s of obsolete work measured, 16 s blocking the next page); the live trace stops at 512 events; every arriving passage re-renders the page. **V22** = branch `v22` `9ed19de` (`wt-v22-place`, build `build-v22c`) = V21c + placement regression fixes (grey rules no longer remove every local placement; a rejected no-patch cover neither centres the caption nor paints unchecked; missing-patch fallback squares unchanged; last placement tier never refuses) + replay follows the live render / gate / reconstruction order + layout bench restores saved patches. Verified by the coordinator: OverlayCheck, ColorStyleCheck, ReplayCheck default / canonical / footprint / `--reconstruction-check` pass; preflight on 289 saved views: 0 new failures, 3 fixed (a first V22 build lost 12 captions on 11 Sen dev views; the preflight caught it before any GPU replay). Saved cases: sen-dev 171/02 r6 19 px, r10 17 px local, r11 16 px; ty 06/05 r16 18 px local; F05, kj badges, sen-dev 18 r5 and 157 r9 retained. Open: sen-dev 30/05 r13 14 px (target 19), cd 15/14 r24 still margin, ty F10 post. Queued: check-all, then `out-v22n/` on all five sets. **Native-runtime replays:** `out-v21n/` (V21c): ty, kj, cd, sen-live pass; Sen dev 192 of 192 rendered, 16 failed views (12 no caption, 4 joined); `out-v19n/` (V19): ty, cd, sen-live pass, kj fail (badge collision, as before), Sen dev running. Every view reports `observedParallelism` 4. **Earlier in flight (done):** workers `v22-place` (regression fixes in `SubtitleOverlay.cs`) and `v22-replay` (replay follows the live two-pass reconstruction order; layout bench rehydrates saved patches) in `wt-v22-*`; debugger on live latency. **Job tooling (user request):** `qa/tools/jobs.py` (status/stop) and `qa/tools/preflight.py`, rules in the reading-QA README "Long-running jobs". Live runs keep their log in `<AppRoot>/.cache/live-qa` until the driver exits.

**Planned (user idea, 2026-11-25): series translation context.** Keep a per-series cache and profile: series identity, setting/era, theme and tone, characters (rank, gender, relationships), recurring names, and who speaks to whom. Register depends on it: in 古事記 a princess answering the king's request with はい should read เพคะ, not ใช่. Today the translator only has same-page passage context, the general `vocabulary-ja-th.tsv` sheet, and a `series` key for canonical caching. No profile, speaker or addressee exists yet. Hy-MT2 1.8B once translated the whole context when given too much, so locally only a short register/name hint fits; the full profile belongs to the cloud backend (text only, no page images by default). Measure it on dev with register-sensitive lines before trusting it; no exemplar rules. **User spec:** the user may fill a profile before reading (Title, Keywords, Description, Characters for speaker/listener). It may be linked to or prefilled from AniList, MAL or other manga databases, so it carries more as local omni models improve. Test both Hy-MT2 and Sonnet 5.5. **First measurement (2026-11-25, `qa/series-profile-20261125/`):** 121 frozen-OCR passages (37 古事記 + 84 dev from 6 titles; Frieren, Mieruko and Spy×Family not in the 100-view dev replay). Profiles: AniList for dev (user OK), 古事記 drafted by Claude from NDL, the contents page and general knowledge (not on AniList; user to review). Blind Codex grade, 0–3 per axis: Sonnet beats Hy-MT2 on meaning everywhere (2.6–2.7 vs 1.6–1.8). The profile helps Sonnet only on 古事記 (register 2.46→2.62; paired 12 better, 6 worse; dev 14 vs 13, neutral). The short Hy-MT2 hint gives no gain (古事記 5 better, 6 worse) and more leaks (16% on 古事記), so do not ship a local hint. The user has a 20-line blind spot-check (`spot-check.html`; key in the session scratchpad). **All 10 corpus titles (2026-11-25, user asked for a ship decision, so the 2 sealed test titles were used for measurement only, not tuning):** 209 passages (37 古事記, 128 dev, 35 test), blind Codex grade. Paired totals, profile vs none: Hy-MT2 hint 30 better, 49 worse (test 5 better, 14 worse); Sonnet profile 37 better, 28 worse, mostly from 古事記 (12/6); dev 23/17; test 2/5; mean register is the same (2.80). **User spot-check (2026-11-26):** the user "mostly preferred 2" on the 20-line blind check; option 2 was Sonnet with the profile in 14 of 20 lines, so the human signal favours the profile on the cloud path more than the model grade did. **User decision (2026-11-25): backlog.** Kept for later as a lesson; no profile work now. When it resumes: keep the series profile as a reader-facing library/tracking feature (the user values it for tracking reading). Feed it to the translator only on the opt-in cloud (Sonnet) path, where it is neutral to mildly positive and clearly helps unusual registers (royal/classical). Never feed it to local Hy-MT2. Side finding: the V18 replay of the test titles (`test-ocr-v18/`) reports succeeded=false with 9 regions that never reached a caption (6 single, 3 joined). Not investigated on test data.

**Sprint 08 (2026-11-25): bubble splitting and inpainting on a full V9 replay** (`qa/ty-live-v9-full`, 27 ty-live views, succeeded; grade/debug in `qa/sprint-08-20261125/`): wrong-bubble distribution in 11/27 views, cleaning that damages art in 11/27, residue in 23/27. **User decisions:** (1) ~~when cleaning would damage art, Thai in the margin~~ **superseded 2026-11-25 after watching V9 vs V15:** text whose cleaning may affect the art is still **translated in place over an inpainted cover**, never left as Japanese with side/margin text. Untranslated text hurts more than slight art damage. The art-damage guard (V13–V15, `clean-v15` 56db0f8, DEV-calibrated in `qa/calib-guard-20261125`) is parked; V9 stays the baseline; (2) clause-to-bubble allocation is solved with **source-block markers in the opt-in cloud backend (nightly)**; locally only lobe-geometry merges are fixed, with no local marker experiment.

## Repair first; no live test (2026-10-31)

The user's latest instruction is to fix the defects before live testing. Three bounded fixes are now implemented and verified in the isolated `implement/poc-20261031` candidate: separate qualified background paint extent from caption placement, correct two missed connected-bubble predicates, and center the Comic Days heading across source-bridged decorative rules while retaining hard frame/page/overlap guards. Final app SHA is `07D97A279F3B4BDF61556C5479C4B41C3990DF029ADE62B2D99CB4184F030E79`; worker SHA is `4321F7475A13D983A4D182FA02D43CB0335B41099929F864BDD86BCD6A915F51`. [Result and unresolved defects](../../../../qa/offline-defects-20261031/result.md), [dashboard](http://127.0.0.1:8770/offline-defects-20261031/comparison/) and [192-second comparison video](../../../../qa/offline-defects-20261031/comparison/offline-comparison.mp4) supersede the prior C3 checkpoint as current evidence. The video is an offline slideshow, not a live read or timing measurement.

Final integrated checks pass 22/22. Meaningful paint and split regressions fail against the relevant old code; reversing only the CD wiring reproduces its displacement. Thirteen cached pairs keep all 156 caption records identical; three backgrounds change and ten remain identical. Actual local-model replay completes seven problem sources from all three manga before and after. Native pixel review confirms TY splits 1→2 and 2→3 reach Thai captions; CD horizontal center error changes 72.5→0 pixels with font 18 and the same heading text. No new scoped visual regression was found. Fresh Thai is not held fixed and varies even in independent controls; no broad translation or performance win is claimed. C3 is the immediate comparator, not the accepted-best renderer; historical accepted-baseline reads remain separately linked.

The overall requested quality repair is **not complete or live-ready**. Kojiki subtitle seam/curled remnant, publisher fringe outside the worker mask, title tonal strip, Sen background ghosts and TY/CD semantic clause distribution remain visible. The historical detached TY placement does not reproduce from its incomplete saved state; its speculative patch and ineffective test were withdrawn. Halo expansion erased an artwork control, crop segmentation selected unrelated art, and gradient integration worsened publisher ringing; none is promoted. [Clause diagnosis](../../../../qa/offline-defects-20261031/clause-root.md) identifies a bounded next PoC: validated source-block markers in the same whole-passage model call, reusing canonical newlines, with the documented Japanese word-order counterexample as a mandatory control. This is unimplemented and is not credited as a fix. Do not substitute a word-specific or length-threshold rule for missing semantic alignment.

These retained implementation checks are complete; the unresolved defects above are still implementation work, separate from human review, unseen stories, repeated performance and live acceptance. The final video fully decodes, has exactly 5760 frames, all 32 sampled encoded scenes match their pinned sources, and 120 dashboard links return HTTP 200. Five actual encoded close-ups were opened for readability and remaining artifacts. No browser drive, live app launch/replacement, holdout, merge or push occurred. Private sources and all evidence remain local. Preserve the intentionally dirty candidate and `final-identity.json`; do not reuse old C3 test results as final-build evidence.

## Offline background correction after renewed feedback (2026-10-31)

The user rejects live testing while background cleaning still looks unchanged or worse. A bounded background-selection correction is now implemented in the isolated `implement/poc-20261031` candidate. Final app SHA is `C3C126FC0DA55F44933CF1647AE2F704E782EF9029AC2D38A6CCE2537CE5112F`. [Result and limitations](../../../../qa/background-fix-20261031/result.md), [comparison dashboard](http://127.0.0.1:8770/background-fix-20261031/comparison/) and [108-second background comparison](../../../../qa/background-fix-20261031/comparison/background-comparison-full.mp4) contain the evidence. The video is a saved-input slideshow, not live footage or latency.

An accepted LaMa patch was being replaced by sampled erasure on open colored ground. The correction uses a source-validated patch for a complete single-part open nonwhite plan when it safely covers the existing output bounds. It preserves layout metadata, white/closed-container cleaning and all unavailable/partial/multipart fallbacks. No model, mask, threshold or translation changed. Final integrated checks pass 22/22, including renderer, replay, session/worker integration and the existing 112 paint controls. The new pixel regression fails against the old renderer and passes against the candidate.

Corrected model-free replay pins source/worker/patch/style support and all font assets across 13 pairs. All 156 caption records are identical. Ten cover images are pixel-identical; three views change. Native review finds cleaner Kojiki subtitle and two TY12 source captions, including a restored dotted coastline. No new visible background regression was found. The subtitle still has a seam and small white fragment, and publisher fringe outside the mask is unchanged. Full-cover cleaning, split bubbles, recentering, source coverage, human review and unseen-story acceptance remain open. This is not live readiness.

The replay helper initially lacked bundled fonts. That confounded the first caption comparison; the same old binary changed on repeat. Final evidence uses exact file/hash/glyph/weight validation for all 28 font assets and 21 faces. Six baseline covers reproduce historical pixels exactly, including TY06; seven remain reconstructed controls because canonical/prepared-style state was not saved. A forced rebuild also removed a stale negative-control renderer DLL before the passing full suite. Earlier failed attempts are preserved. Latest preflight had 6095 MiB available RAM and a free GPU lane; no model inference, live capture, app replacement, merge or push occurred in this round. The implementation checks are complete for this bounded correction, while background-quality acceptance remains open.

## User feedback reopens quality QA (2026-10-31)

The user reports substantial remaining overlap, split-bubble/recentering failures, and incomplete Kojiki cover backgrounds. They reject using the six native-paint fixes as a general reading-quality result and request real comparators. Inpainting reconstructs the background; Thai glyph rendering is a separate stage. This feedback supersedes any broad completion interpretation below.

[Corrected dashboard](../../../../qa/poc-feedback-20261031/index.html) is served at `http://127.0.0.1:8769/`. Two 78-second videos compare all 13 matched saved views, separately for actual background-only covers and Thai-rendered results. Sixty-five original PNGs remain downloadable. Twelve of thirteen cover pairs are byte-identical, so the earlier paint candidate establishes no broad inpainting gain. The videos show candidate C8129FD5 and predate the new duplicate fix. Native Kojiki comparisons show source/mask/LaMa/MI-GAN/flat fill/final cover without Thai. The user-facing old dashboard now points to this correction.

[Cover diagnosis](../../../../qa/poc-feedback-20261031/cover-diagnosis.md) separates intentional progressive white fallback, the subtitle's delivered LaMa patch being replaced by a sampled eraser with residue, and publisher fringes outside the mask. [Layout diagnosis](../../../../qa/poc-feedback-20261031/layout-diagnosis.md) freezes ten cases, including six minimum replay inputs and a successful same-view lobe control. Candidate CD/Sen images confirm unresolved proposition distribution and Japanese residue. Split geometry, recentering, mask expansion and eraser selection are not fixed.

The isolated candidate now additionally corrects `SpatialOcr.WithoutContainedDuplicates` to recognize a complete shorter suffix and preserve merged cover/evidence bounds. A conservative equality guard retains independent repeated phrases below the existing stronger overlap rules. No numeric threshold changed. Regression fails on earlier app C8129FD5 and passes on final app SHA `44BDB53B7562C73F035CAD993F89DC9EC129FE5801D0F57F6460D4E3527C9E95`. Final build, canonical checks, full model-free replay and fake-worker OCR transport integration pass. [Patch evidence](../../../../qa/poc-feedback-20261031/duplicate-fix.md) and [identity](../../../../qa/poc-feedback-20261031/feedback-identity.json) preserve exact scope. The old 22/22 full-suite result must not be reused for this new app.

Fresh model pipeline replay and visible before/after evidence for the new duplicate patch remain unrun. Doctor found only 2283 then2538 MiB free RAM, below the unchanged4096 MiB model gate, with no competing model jobs. Model-free verification and comparison delivery proceeded. No models or user apps were killed, no holdout was accessed, and nothing is merged or pushed. Human quality acceptance remains open. Next implementation experiment should trace the subtitle eraser residue through the real saved renderer with a colored-ground halo and crossing-art control before changing cover priority; preserve the existing plain-balloon cleaning behavior. Full-source duplicate integration and frozen-canonical lobe/centering comparisons remain required.

## Method PoC preparation (2026-10-30)

The user selected historical evidence and preparation after available RAM measured about 1.9 GB. No new model inference or live capture ran. The accepted baseline remains `82d1cb7`; no product code changed. [PoC report](../../../../qa/poc-20261030/README.md) contains frozen inputs, five OCR configurations, three inpainting variants, and the 26-view baseline replay recipe. All 22 model-free checks pass. The authoritative package is `qa/poc-20261030/inputs-v2`; it supersedes the original export after an integrity-guard correction.

CPT, PP-OCRv6, learned balloon segmentation, and external-mask Thai layout remain scoped or pinned, not runtime-ready. Candidate inference, independent labels, repeated whole-pipeline timing/memory, human review, and acceptance remain open. The independent preparation review passed; cross-family Claude review was unavailable because of its weekly quota. No candidate has won a new comparison.

The user's follow-up requested benchmark refinement. [Refined protocol](../../../../qa/poc-20261030/benchmark.md) now separates recognizer accuracy from full-view source coverage, defines paired controls and quality/resource denominators, and preserves T01/T17 acceptance separately from the proposed 10-second PoC target. A model-free builder creates blank independent annotation templates and a six-pair AB/BA schedule for each prepared comparison. The active package is `qa/poc-20261030/benchmark-v2`; six behavioral tests and all 11 package pins pass, with an independent review of the corrected batch policy. No new inference or annotation grading ran.

A [local read-only dashboard](../../../../qa/poc-20261030/dashboard.md) now serves `benchmark-v2` at `http://127.0.0.1:8767`. It shows 72 planned jobs and zero actual reports, with manual refresh, filters, and evidence links. Eight dashboard tests, virtual-DOM checks, and HTTP probes pass after independent review. Browser visual inspection is unavailable because Work settings disable local browser use. The launcher restarts the local service if needed; it cannot run model jobs.

## Completed PoC and three-manga Best read (2026-10-31)

The user authorized the full PoC improvement/QA loop and PowerShell operation. All three accepted-baseline Best reads, five OCR screens over 330 fixed crops, and three inpainting screens over 83 fixed masks are complete. [Dashboard](../../../../qa/live-20261031-054105/index.html) and [final report](../../../../qa/live-20261031-054105/result.md) contain the conclusions and video evidence. The local read-only server is `http://127.0.0.1:8768/`; the original 8767 dashboard still represents the unrun 72-job repeated protocol.

The isolated candidate `implement/poc-20261031` fixes native glyph paint underneath custom layers and corrects final-export selection/timing denominators in the QA helper. All six reported paint failures disappear without changing text, fonts or slots; all 75 layout records match. Full checks pass 22/22, including 112 raster combinations. Fresh accepted-title replay completes 13/13, with report, coverage and style-audit passes. Final saved pixel review opens all 13 full sheets and 24 close-ups with no new scoped visual blocker. Accepted colors and logo accents remain; eight footprint failures and seven detection gaps remain open. The exact candidate DLL SHA is `C8129FD5B4466E18165A12767402C12102EA7EA0FD33666AEBC5452A25372155`. [Candidate identity](../../../../qa/live-20261031-054105/candidate-identity.json) pins eight paths and preserved patch/test files. Product integration remains the user's decision; nothing was merged or pushed.

TY includes the unobstructed 27/27 supplement as well as the original obstructed ending. CD contains 22 chapter-1 manga views, one end screen, and three chapter-2 views, not the historical 26-view regression set. Sen has 35 complete exports and 32 unique sources, including promotion/footer and a duplicated boundary. The diagnostic-dialog failure and successful retry are preserved. Seven selected reconstructed videos pass 111 unchanged settled-layer checks. Final TY/CD joins preserve all decoded frames; Sen keeps its verified MP4/4:4:4 WebM segments. The 48-second paint clip isolates the fixed-text change. These read videos show the baseline, not candidate live qualification.

Direction is now supported by observed evidence: retain current ONNX OCR and LaMa, keep the paint fix for integration, prioritize translation meaning and mask/content-selection failures, then balloon-aware Thai layout. The primary OCR accuracy slice is only 18 unique JP crops/247 characters and uses blinded model transcription. Inpainting judgments are also model-based. No new OCR winner or whole-pipeline memory saving is established. Completion medians remain 11.10-19.62 seconds, and segment p95 values 14.17-28.78 seconds. The 10-second target, human labels/review, untouched stories, repeated AB/BA performance, candidate live qualification, existing absolute footprint acceptance and release remain open. See the final report for unrun CPT, PP-OCRv6 and learned segmentation work. No further model jobs are running.

## Accepted baseline checkpoint (2026-10-29): T19/T20 auto-styling on `implement/t20-surgical`

Start from branch `implement/t20-surgical` at `82d1cb7` (worktree `.cache/implement-spec/t20-surgical`). It contains
T18, the reliability, reveal and layout work, T19, and the generalized T20 auto-styling. Nothing is merged into
`implement/reading-product` or pushed. The merge is the user's decision.

### What the user accepted and asked for
- **Look.** The user accepted the pass-23 look: S1 banners with yellow fill and pink outline, the Tameshiyo title white
  on magenta, and the Comic Days logo in thin Regular with คุณ in pink. `82d1cb7` reproduces it with general rules.
- **Auto-styling** is an isolated stage: clean, then lettering = source minus cleaned, then weight and colours, then
  paint. It sets only face, weight and paint, never layout; layout is identical with styling on and off. Specs:
  `docs/plans/reading-quality-tasks/T19.md`, `T20.md`.
- **Model quality is a trade-off.** Never put Claude-made Thai in place of model output. Vocabulary is allowed only for
  general Thai usage. The series sheets were removed.
- **Blind test.** The user runs a 10-manga blind test before launch, so avoid exemplar-fitted thresholds. Prefer
  abstaining to the default.
- **Generative styling** (titles that mix art and lettering, such as Wistoria) is a separate scope that uses an image
  model. The PoC worked. It needs the user's decision on API, cost and privacy. Until then the Wistoria title stays
  Japanese.
- **Verification.** Use the `verify-tsuzuki` skill (`.agents/skills/verify-tsuzuki/`, linked into `.claude/skills`)
  before calling work done.

### State at 82d1cb7
- Preserved final check-all evidence passes 21/21 with exit 0 in `qa/round4-finalcheck`. The final saved reports
  complete 8 + 5 views in separate processes. Coverage passes. The raw style gate fails eight footprint targets;
  the existing scoped exception accepts only the comparative footprint counter. Absolute footprint acceptance
  remains open. See `qa/round4-saved/notes.md` for the prior pixel review and each cause.
- Those reports share app SHA `263C1357401ED661D57A81BBF8F9AB10A9FC9E2F06DB545DBA352C2B986D9601` and replay SHA
  `FD43282DAB296A83FC3243A279C4DF7EB6692F63DB91B5D0610767BF5529B3BB`. Their embedded version is precommit
  `c2c3fce`, from the then-uncommitted work. A portable-PDB audit now binds both DLLs to 61 exact source-file
  hashes. All 54 tracked source documents match both `5128b07` and `82d1cb7` after line-ending normalization;
  seven generated files match locally. This proves recorded source identity, not complete resource or packaging
  equivalence. See `qa/pickup-20261029-codex/source-identity.md` and its rerunnable proof script.
- Final Tameshiyo saved-frame timing completed in `qa/round4-r3/candidate-final-ty`: all captions arrived in
  7.332 and 11.531 s, against 8.247 and 17.966 s on the paired baseline. These are one observation per scene,
  not live latency or a repeated benchmark. The previous 11.0 s came from an earlier binary. Final Comic Days
  timing evidence is absent, so the earlier 14.0 / 11.3 s claim is not final-build proof.
- **Fixed since the last live run:**
  - captions drawn at (0,0) over the browser tabs;
  - a final-render budget failure that blanked a page (Tameshiyo page 8);
  - the 18.6 s wait after a page turn;
  - the late-turn restore flash;
  - the cleaning ghost in paper covers;
  - a caption growing onto artwork.
- **Test videos.** `tests/composite-video.py` now matches the app's own composites. Earlier videos showed false grey
  borders and a "watermark" ghost.

### Historical next steps (superseded by October 31 above)
1. **Live re-record on `82d1cb7`** (the user approved this loop; a new live session still needs their OK). Record all
   three manga in Best quality, in halves, with `tests/record-progressive.ps1`:
   - Tameshiyo: flow `goto:https://nc.tameshiyo.me/9784094066371,wait:8,flow:14:left`, then `wait:3,flow:13:left,wait:3`.
   - Comic Days: `.../episode/12207421983488249751` with 13 + 13 screens.
   - Sen Manga: `flow:17:7` twice, starting from the senmanga URL in older checkpoints.
   Build the videos with `tests/composite-video.py <run> <crop>`. Crops: ty `598,188,2646,1900`, cd
   `1064,188,1692,1204`, sen `1330,188,1158,1900`. Send them to the user, then record Fast.
   - **Current pickup:** the user explicitly approved all three Best quality recordings in this Codex session.
     Preflight blocks model work while free RAM is below 4096 MB. After closing Claude Code at the user's request,
     the post-review reading was 3303 MB, with no conflicting app/model jobs. No new live run has started. The approval
     remains valid for this session.
   - Rebuild the app before recording. The existing `bin/Release` app SHA is
     `049A33CC68DB19E866D32B565C745F5358BFB3478435C4CCFF4924E9AC63957A`, different from the final tested app.
   - The current driver stops before the last navigation. Start each paged second half with `left` to avoid
     duplicating the boundary and missing the last view. For Sen, record 18 views in the second half and account
     for its repeated first boundary view. Confirm chapter end and current crop dimensions from actual evidence.
   - Prepared flows and approval state are in `qa/pickup-20261029-codex/recording-plan.json`. Its
     `previous-exports/` preserves all 79 existing export files with matching SHA-256 hashes.
2. **Open defects:**
   - OCR captions browser tabs in saved replays and site UI in live evidence. The live example
     "90 ประสบการณ์พรีเมียม" is a site-header button. The reported bookmarks text is a website comments section.
     Keep these separate from actual browser-toolbar captions when diagnosing capture scope.
   - One doubled word (เอาล่ะ) on a Sen page.
   - The Sen1 transliteration たんだ -> ทันดะ and two empty translations.
   - Weight coverage is low. The final 13-view audit measures 3 of 20 display regions with no wrong qualified
     weights. Earlier live evidence measured 1 of 17; the denominators differ.
   - The footprint counter (pre-existing).
3. **More speed (profile: scratchpad `perf-1029.md`; the trace now has stage timestamps):**
   - start inpainting at OCR completion (waits on GPU headroom);
   - verify held titles early;
   - start OCR during the restore check;
   - a smaller first OCR chunk.

### Pickup evidence audit (2026-10-29)

`qa/pickup-20261029-codex/evidence-audit.md` records original logs, binary hashes, the completed final Tameshiyo
timing and missing final Comic Days result. The coordinator reran the read-only report, coverage and style-audit
gates on the saved final inventory. All three passed. This is no new model run or live qualification.
`qa/pickup-20261029-codex/chrome-scope.md` separates browser-toolbar filtering from site-content scope and records
the missing runtime scope evidence. Product code remains unchanged at `82d1cb7`; nothing is merged or pushed.
The source-identity proof was independently rerun by the coordinator and passed for both DLL/PDB pairs and all
61 recorded source documents. The approved Claude review returned an account weekly-limit message, so no Claude
review verdict is available.

### How the work was run (for the next orchestrator)
- **Codex worker.** `gpt-6-astra` at ultra effort; the user judged Terra too weak for this work. Run it in ~9-minute
  foreground slices with `tests/codex-slice.sh` (set `CODEX_NOTES`), because the memory guard stops idle background
  jobs. Restarting Claude Code with `CLAUDE_CODE_DISABLE_BG_SHELL_PRESSURE_REAP=1` removes that limit.
- **Host limits.** RAM is about 3 GB free, and the GPU is 6 GB. Run one heavy job at a time, saved sets in 8 + 5 chunks,
  and dotnet with `-p:UseSharedCompilation=false`. A leftover "dotnet.exe - Application Error" dialog on the desktop
  corrupts live captures; close it before recording.
- **Evidence.** Live and replay evidence is in `.cache/implement-spec/qa/` (`live-t20-*`, `live-t21-*`, `t20-videos/`).
  The session scratchpad notes (decisions.tsv, resume notes, audits) are temporary and may be gone.
- **Superseded branches:** `implement/t19-style` (gates disabled at `4019e42`) and `implement/t20g-rebuild-wip`.
  `implement/t18` is older.

## Previous checkpoint (2026-10-26): T18 implemented on `implement/t18`

T18 is implemented on branch `implement/t18` (worktree `.cache/implement-spec/t18`, HEAD `0e66b86`), not yet merged
into `implement/reading-product`. `tests/check-all.ps1` passes 16/16 (new step `unreadable`). Decision trail:
scratch `decisions.tsv` of the 2026-10-25 session; the decisions below are the ones the user may overrule.

- **Built:** reading modes Fast / Best quality / Custom with migration and notice; session snapshot and acknowledged
  worker shutdown (LaMa unload measured on the device); typed cover evidence and one cover decision per region
  (erased, inpainted, fitted fallback square) with `coverKind`/`coverReason` in the view JSON; auto-styling switch and
  one base style (black fill, white outline; near-black ground keeps the white-fill floor); layout continuity across
  scrolls; cover fixes for outlines, spiky balloons, art next to lettering, flat colour bands and gutters.
- **Scroll restore fixed (T07/T14 area, needed for seamless reading):** the shift search was capped at 360 px and
  compared fixed browser chrome, so a 7-notch scroll (1050 px at 150%) never restored (0/97 saved pairs, also on the
  older build). Now 21/32 scrolls restore live, edge-cut fragments are not reused, and the restored layer stays until
  the rescan's replacements are ready (no blink). `live-qa.ps1` re-requests exports after restored views.
- **Decisions to confirm:** first-run Best threshold 6000 MiB (measured on the 6 GB card: Best peak 5.3-5.5 GB device
  memory, same per-screen time as Fast; Fast shows ~55 white squares); fallback square stays fitted to the lettering
  (a caption-sized square was tried and reverted: lower score, side notes); dark-bubble contrast floor kept; ordinary
  dialogue keeps the shared body size.
- **Live result (Sen Manga ザラメな恋は甘くない 読切, whole chapter, model graders, not human):** `qa/live-t18-grade3`
  Best 8.38, Fast 8.23 raw (about +0.2 over `live-t18-grade2` after the grader offset; first T18 live read 7.85/7.55).
  Scroll start to first caption 2.0 s (was 3.5 s); 0.8 s after the scroll stops.
- **Open (outside T18 or next):** captions hide while the page moves (about 2 s raw Japanese per scroll) and new
  balloons take about 4.3-4.9 s; Hy-MT2 meaning reversals; detector misses on dark monologue panels (T08); web page
  text translated as manga; Fast fallback captions break narrowly; Thai compounds can split (no compound dictionary);
  small text in large balloons; a few in-read wording swaps from OCR variants or regrouping (same text keeps its
  Thai within a run; run-to-run variance comes from batched decoding, `churn-diag/diagnosis.md` in that scratch).
- Nothing was pushed, released or merged into `implement/reading-product`.

## Previous checkpoint (2026-10-24): live QA and Sonnet 5.5 comparison; consult with Codex on time, RED and GREEN

Product `implement/reading-product` at `012973c` (docs on top of `d3c5177`), not pushed. The user's reading of this
round: apart from translation intelligence (Hy-MT2 vs Sonnet), the main problems are **time** and Thai lettering
defects, especially **RED** (small text / wasted space) and **GREEN** (bad Thai line breaks). The user will consult
Codex on how to resolve them; no fix was started.

All evidence is local under `.cache/implement-spec/qa/` (copyrighted pages: never publish). Round index:
`qa/qa-20261024-041252/notes.md`.

### User decisions (2026-10-24)

- **Covering the Japanese, two cases.** Default: erase the Japanese and rebuild the art, screentone included (LaMa).
  Japanese left visible means an inpainting problem (BLACK). Fallback, only when that erase fails (a region that
  needed a patch got none: a false negative): a white rectangle fitted to the source lettering that hides the Japanese. This refines "never a white box": a white box is no longer a styling choice for
  free text, only the cover of last resort, and it still counts as an inpainting defect when grading.
- **Auto-styling becomes its own full feature**, planned as T18 on top of T10's source evidence, so text style and
  background overlay are graded together. Base rule outside it: free text is black fill, white outline, transparent
  background; size follows the shared page body size. Exceptions move into auto-styling: white source lettering
  (white fill, black outline), coloured lettering (sen 30 yellow banner, sen 31 red emphasis), display lettering scaled
  to its source (sen 13 褒め言葉), titles, banners, SFX. The erase decides only the art under the Japanese, never
  the text's look.
- Codex's plan and Claude's two reviews: `qa/qa-20261024-041252/codex-plan-review{,-2}.md`. Agreed order: diagnose RED
  (measurement → cluster → group size → fit), classify GREEN (101 `green_items` against `BreakPenalty`), geometry before
  language rules, measure the OCR-reader wait before decoupling it, instrument dense-render sampling; no planner
  rewrite yet.
- **Reading modes: "Fast" / "Best quality" / Custom** (the user's wording; spec [T18](T18.md)). Inpainting and auto-styling are both
  opt-in. Fast: no inpainting (the LaMa model is never loaded; after a session with it on, the worker drops the model
  and clears the CUDA cache),
  no auto-styling; balloons on plain paper are still cleaned by the existing eraser, free text over art takes the
  white-square fallback. Best quality: inpainting and auto-styling on. Custom: each switch on its own. The first-run
  mode is chosen from GPU memory (proposed: below 8 GB → Fast; confirm the threshold by measurement). Put the mode
  selector first in the settings window; the mode is set before Start and cannot change while reading. Existing installs, where auto-styling is on today, migrate through T10's Auto/explicit provenance with a
  one-time notice. Measured basis (古事記, LaMa off vs 512): first caption 3.6 vs 4.1 s, whole page 9.0 vs 9.1 s, peak
  GPU 4.46 vs 5.74 GB; the large slowdowns came from GPU memory spills, so Fast mainly buys memory headroom.
- SFX translation is deferred. Settings get a version for migration; the user also wants CI/CD with stable and
  preview channels (separate release delivery).

### Evidence and logs

| What | Where |
|---|---|
| Live runs (build `d3c5177`, Hy-MT2, Comet, LaMa on) | `qa/live-20261024a` (古事記 pages 1-13, 12 views), `b` (comic-days, 26), `c` (senmanga, 34 incl. 2 duplicates); `d` (senmanga rerun 10:21, 34, display scaling 150%, DPI 144) |
| Live raw logs per run | `driver.log`, `flicker-trace-*.jsonl` (pipeline events), `metrics.csv` (RAM/GPU samples), `live-metrics.json`, per view `*.json` / `.source.png` / `.rendered.png` / `.layer.png` |
| Live frames and timings | each run's `judge/manifest.json` (`tests/read-scorecard.py frames`) |
| Live specialist Q-grade (9 graders a-c, 3 graders d) | `qa/live-20261024-qgrade.md`; per screen `<run>/judge-qgrade/<manga>-{ja,th,layout}.json`. Run d's th.json lists every GREEN in `green_items` (from rendered crops); its layout.json gives every RED a `red_detail` (source/caption/balloon bounds, fontSize, ink fill); measurement scripts in `live-20261024d/judge-qgrade/tools/` (`fill.py`) |
| Replay scenes from the live sources | `qa/live24-ty` (10 used + `live24-ty-excluded` v02, v06), `qa/live24-cd` (26), `qa/live24-sen` (32) |
| Replays, same build `012973c` | `out-q24-hy` (Hy-MT2) and `out-q24-sonnet` (Sonnet 5.5) in each set: `report.json`, `replay.log`, `sequence.json`, `trial-*` |
| Sonnet request/reply logs | `qa/qa-20261024-041252/sonnet-live24-{ty,cd}.jsonl` |
| Paired grades (6 graders) | `qa/qa-20261024-041252/{ty,cd}-judge/{ja,th,layout}.json`, sheets `NN.jpg` (source / Hy / Sonnet) |

### Time (live pipeline events, judged views)

| Run | Median first caption | Median whole page | p90 | Worst |
|---|---|---|---|---|
| 古事記 | 4.2 s | 9.2 s | 25.3 s | 29.2 s |
| comic-days | 3.8 s | 9.6 s | 15.1 s | 38.1 s |
| senmanga | 2.8 s | 4.7 s | 7.1 s | 13.7 s |
| senmanga rerun (d) | 2.7 s | 4.7 s | 7.2 s | 20.5 s |

GPU, device-wide, with the starting baseline normalised to run p's 1.10 GB: peaks 4.97 / 4.94 / 4.87 GB (raw 5.84 /
5.56 / 5.49 GB; other apps held 0.6-0.9 GB more at start). Run d (same build `d3c5177`): baseline 2.80 GB, peak
5.80 GB, so the app added 2.99 GB (run c: 3.77 GB); the higher peak came from other GPU users at start, not the app. Background on the bottleneck (OCR + LaMa vs Hy-MT2 on one
6 GB GPU): [live-gpu-bottleneck.md](implementation-evidence/live-gpu-bottleneck.md).

### RED and GREEN counts

| Evidence | 古事記 RED / GREEN | comic-days RED / GREEN | senmanga RED / GREEN |
|---|---|---|---|
| Live (Hy-MT2) | 12 / 44 | 20 / 35 | 31 / 62 |
| Live rerun d, pixel-checked | | | 60 / 101 (about 43 unique RED; repeats from scroll overlap) |
| Replay Hy-MT2 | 8 / 28 | 4 / 32 | not run |
| Replay Sonnet 5.5 | 7 / 35 | 5 / 32 | not run |

GREEN is about the same with either translator, so it is a line-breaking/layout problem, not the model's. Sonnet's
longer royal names stack syllable by syllable in narrow ty columns (`นางะ/เมะ/ฮิเมะ/โนะ/มิโค/โตะ`); other patterns:
one-word stacks (`ไม่/สามารถ/นอน/หลับได้`, sen 08), breaks inside names and compounds (`โอตา / เคย์`,
`แห่งเมีย/วเจียง`, `ใช้ชีวิตเรื่อย / เปื่อยไปสี่ปี`), ครับ/นะครับ at line starts. RED: one short line in a tall
balloon (cd 08, 12, 15, 21; `45 คะแนน!` cd 04), `・・・` shrunk to one dot, 12-13 px afterword in big freed columns
(ty 5). Concrete bounds are in the layout/th JSON notes. The Thai graders read mostly `captions[].lines`, not pixels,
except run d, which was checked on rendered crops (hence its higher counts).

Run d measurements: nearly every caption is 15-17 px whatever the balloon size, so short lines, `!?` and big bold
lettering become one small line filling under 10% of the balloon (sen 21 嫌だった? fill 0.039 at fs17 in a
253x338 balloon; 04 `!?` 0.027; 06 なるほど 0.058; 12 うま…っ 0.028; 15 まずった!? 0.014). The same text changes size
between overlapping views (24 fs15, 25 fs19). GREEN on run d: compounds split (พูด / คุย, สารภาพ / รัก, เตรียม / ตัว,
หมายความ / ว่า, นอน / หลับ), loanwords and names split (คาส / เทลลา, ซารา / เมะ), lines starting with a particle
(เหรอ!?, ล่ะ??, หรอก!, นะ!?), and an 8-line one-word stack on sen 03/04 (`เอาล่ะ / วันนี้ก็ / คงต้อง / ทำมัน / ให้ /
สำเร็จ / แล้ว / ล่ะ…!`).

### Scores (model graders; overall = mean of 11 scores)

| Evidence | 古事記 | comic-days | senmanga |
|---|---|---|---|
| Live Hy-MT2 | 6.08 | 7.69 | 6.81 (rerun d: 7.05) |
| Replay Hy-MT2 | 6.47 (10 screens) | 7.70 | not run |
| Replay Sonnet 5.5 | 7.62 (10 screens) | 8.63 | not run |

Meaning: Hy 3.1 vs Sonnet 7.9 (ty), 5.69 vs 8.73 (cd). Layout is nearly identical across translators (same engine).
Hy-MT2 still reverses propositions (ty 同母 → different mothers, 大日下王 executed → executioner, 待つには待たじ;
cd まずい → ไม่อร่อย), translates names word by word and leaked Vietnamese `gì` (ty 11). Series term sheets are
inactive in replay, so both translators miss อาคากิ there.

### Replay outcomes (from `report.json`)

- live24-ty, both tags: not succeeded. view-08 (ty 10/27): association badges 15 and 17 overlap at
  [1639-1683,1196-1225] over the unerased 大雀天皇 column. v02 (ty 3) and v06 (ty 8 tree) were excluded: the offline
  full render throws `SubtitleLayoutException` from `RenderWorkBudget.SampleBackgroundRow`
  (`MaxBackgroundPixelSamples` 32M); live renders incrementally and does not hit it.
- live24-cd: Hy succeeded 26/26. Sonnet not succeeded only on view-13's browser address bar (web UI), caused by a
  QA-only change: `qa/tools/sonnet_worker.py` now fills an item Sonnet leaves empty (web-UI OCR garbage) with its
  source after 3 tries; the Japanese tail is then stripped at render.
- live24-sen: Hy stopped at view-23 (23/32 rendered) when Windows display scaling changed from 100% to 150% (the
  4K display then reports 2560x1440 to the replay); `the synthetic captured view must fit the primary display`.
  Sonnet not run. The senmanga comparison needs scaling back at 100%; run d's captures (DPI 144) would need new
  scenes (`tools/scenes.py` writes DPI 96).

Run d specialist means (34 screens; 31-34 are ad/footer): JA ocr 8.93, coverage 9.82, split 9.44, meaning 5.97
(blue 5, missed 1); TH naturalness 5.21, register 6.29, linebreaks 6.47; layout fit 6.37, centring 7.50, sizing
5.27, cleanliness 6.30 (black 24, gray 29, red 60, yellow 0, side 1 = 翌朝).

### Other defects seen this round

- senmanga: Japanese left visible under Thai on dark or screentone art (13, 07/08, 12, 16, 17, 21); white boxes over
  art for free text (02/03, 08, 09, 11, 17, 27, 28), against the user's bare-text rule.
- comic-days: missed bubbles on a dark end page (…はい / ありがとうございます / それでは); title logos smeared; about 225
  web-UI regions translated (live), side-box items are all web UI.
- 古事記: family trees (side box 2 + 9), table of contents reflowed away from page numbers, cover title under a white
  rectangle, ghost residue on pages 2 and 5.

## Previous checkpoint (2026-10-23): live speed fixed, GPU memory reduction next

The project is now called **Tsuzuki** (formerly Translumo Local); code, assemblies and paths keep the old names until
the user asks. Product `implement/reading-product` at `322e843` (plus this documentation), not pushed. The full check
suite (15/15) passed at `9ecb68b`; `322e843` changed only the OCR worker and passed `local-ocr/check.py`.

### Committed since round 19

| Commit | Change |
|---|---|
| `92ae247` | Free lettering is bare Thai with a crisp stroke (`OutlinedTextBlock`); no white plate or soft backing. |
| `a9ad48b` | Eraser: dark glyphs in a light halo over art are lettering. |
| `cb8aa3e` | LaMa big-lama inpainting (`local-ocr/inpainter.py`, MIT weights `models/inpainting/lama_large_512px.ckpt`, provisioned by setup); patches keyed by source pixels (`InpaintedArt.cs`). |
| `3eb3f1b` | Free lettering keeps its own larger scale only when glyph pitch ≥ 1.2× the page median. |
| `cd74ca1` | `BackgroundBrush` rejects a candidate at its first pixel > 80 from the reference (fixed ty 27 budget overrun). |
| `9ae087f` | Bare free text is black on a white stroke unless ground luminance < 0.05. |
| `85ead9c` | Two-lobe balloons split at a column waist (`column_sides`); paragraph lobes stay one passage. |
| `b1e948f` | Free text off clean paper always gets its contrasting outline. |
| `ed91c03` | In a balloon, place the Thai on its source's centre first (fixed sen 11, ty 12 top lobe). |
| `1a53224` | A capped native decode is retried once at repeat penalty 1.3 (a live session had ended on one capped passage). |
| `59f4a8e` | Up to 16 canonical passages per worker request; each passage is shown once its own proof validates (no more waiting for the slowest of a group of four). Also live-qa sampler absolute path and live-metrics without GPU samples. |
| `9ecb68b` | LaMa works at most 512 px (`MAX_SIDE`), down from 1024: the 1024 working memory made the 6 GB GPU spill. |
| `322e843` | The worker releases PyTorch's cached LaMa blocks after each page (`empty_cache`, < 10 ms): live peak 5.74 → 5.46 GB, mean 5.10 → 4.55 GB. |
| `8739e12` | The ONNX manga-ocr returns free CUDA arena regions once per batch (encoder and first decoder steps): offline spare pool 0.59 → 0.14–0.29 GB with identical text. Live run p vs o: peak 5.46 → 5.16 GB, mean while reading 4.80 → 4.39 GB, per-page completion times unchanged. |
| `d3c5177` | A block's chosen caption, not the auto fit it superseded, is the obstacle for later blocks: kj/ty 3/27 しかし column left the side box. Live 2026-10-24 a/b/c (ty 13, cd 26, sen 33 views): remaining side-box items are ty 8/27 tree labels and ty 18/27 (cover unresolved), comic-days and senmanga web page text, and sen 翌朝 in a narrow balloon (also before this fix). |

Codex's uncommitted policy-7 attempt is preserved on branch `codex/policy7-wip` (`b02db9c`); only its stroke idea
was adopted.

### User decisions this session

- Free text over light or mixed art: black fill, white stroke; white fill only on near-black ground; never a white box.
- ty 25/27 恩返しはできた: 19 px in round 21's black-on-white-stroke style is right; sen 12 "นี่อะไรน่ะ" at 17 px is right.
- Pen legend from 2026-10-23: black = inpainting issue or white space inpainting could free; blue = split/merge;
  yellow = re-centre (Thai centre = Japanese box centre). Full legend in Claude memory `qgrade-specialist-agents.md`.
- Pass/fail only from `out-*/report.json` `succeeded` and `replay.log`.
- Driver page turns in Comet are approved ("Let's driver turn page"); other Comet input (clicking dialogs) was
  blocked by the auto-mode classifier and needs the user.

### Round 21 (built at `cb8aa3e`, before the later layout fixes)

comic-days 26/26 Hy-MT2 and 26/26 Sonnet; senmanga 32/32 and 32/32; tameshiyo 25/27 Hy-MT2 (view-06/1 prompt leak
"ขอแปลข้อความต่อไปนี้เป็นภาษาญี่ปุ่น", view-26 budget overrun since fixed) and 26/27 Sonnet. Videos `../qa/r21-video`.
No full round since `b1e948f`/`ed91c03`.

### Live speed: what was found and fixed

Full record: [live-gpu-bottleneck.md](implementation-evidence/live-gpu-bottleneck.md). Same 古事記 white pages
(undimmed, after the user closed Comet's share dialog):

| Setup | Median whole page | Worst page | Peak GPU (6 GB card) |
|---|---|---|---|
| LaMa at 1024 (old default) | 12.2 s | 34.6 s, two pages > 40 s | 5.87–5.90 GB (spills) |
| No inpainting | 9.0 s | 15.2 s | 4.46 GB |
| LaMa at 512 | 9.1 s | 16.3 s | 5.74 GB |
| **LaMa at 512 + cache release (now default)** | **8.8 s** | 15.5 s | **5.46 GB** (mean 4.55 GB) |
| LaMa on CPU at 512 | 9.7 s | 20.3 s | 4.49 GB |

The cause was LaMa's resident working memory pushing the GPU past 6 GB, after which every stage (OCR, Hy-MT2) slowed
3–5×; LaMa's own compute is only 0–1.6 s per page. Codex's design package (defer LaMa after translation) was
reviewed: right ownership idea, but deferral alone keeps the memory resident, so it was not implemented.

Inpainting model bench (offline, 58 real + 57 known-truth crops, `../qa/inpaint-bench/`): current torch LaMa with
the dreMaz manga weights won on quality. MI-GAN and Moebius invent objects in empty balloons; Moebius and ASUKA
(FLUX.1-Fill 12B, non-commercial) are far too heavy for 6 GB; LaMa ONNX int8/fp16 are not faster on CPU and smooth
screentone; Qualcomm LaMa-Dilated ships only CelebA-HQ face weights (PSNR 16.4, screentone ratio 0.34). The WACV 2024
layout-guided inpainting paper needs a trained refinement net with no released weights; its split-by-layout idea may
help the ty 24/27 border-crossing box later.

### Limitations now

- GPU headroom is still modest: peak 5.46 of 6 GB while LaMa runs (mean 4.55 GB). Another GPU user (games, video)
  can still tip it into spilling; CPU LaMa is the measured fallback (+4–7 s on heavy pages).
- LaMa at 512 costs about 0.5 dB PSNR and some screentone texture (ratio 0.88 vs 0.92); not yet judged by the user
  on real pages.
- Per-process GPU memory is not visible on Windows WDDM; the component breakdown is device-wide deltas sampled
  every 50 ms (`../qa/inpaint-bench/memory_breakdown.py`).
- Live timings come from one 13-page book (古事記); first caption median rose from 3.6 s (no LaMa) to 4.1 s.
- System RAM: the app needs about 6–7 GB with LaMa; a background live-qa job was killed once for low memory, so run
  live-qa in the foreground.

### Next steps (experiments, in order)

Memory breakdown (one component at a time, `../qa/inpaint-bench/memory-breakdown.json`): desktop and apps 0.90 GB,
Hy-MT2 Q8_0 server 2.23 GB (fixed; decoding adds nothing), manga-ocr 0.51 GB, detector + first pages 0.49 GB, LaMa
weights and runtime 0.20 GB, LaMa working blocks 0.76 GB (released by `322e843`). Running LaMa in ONNX Runtime was
dropped: PyTorch's own overhead is only ~0.2 GB and ORT's arena would keep the working memory instead.

1. If more headroom is wanted: a smaller Hy-MT2 quantization (Q6_K saves about 0.45 GB, Q5_K_M about 0.6 GB);
   needs a JA/TH grading round before adoption.
2. The ORT arenas of detector + manga-ocr (~1 GB) never shrink; capping or shrinking them is untested.
3. Future mobile port: LaMa's FFT layers do not run on phone NPUs; the dilated variant would need manga weights.

### Open items

- ty 18/27 poem: region 16 OCR is garbage (grey archaic verse with furigana); region 18 goes to the margin because
  its box overlaps 16 by 24 px. Needs real OCR work.
- ty 24/27 torn box: "แต่ว่า..." crosses into the panel below; splitting off the lone しかし… is not solved.
- ty 12/27 region 1 (意富美!助けて! | 僕っ) not split: 僕っ is a single column.
- sen 14 "คำชม": white space (black mark). ty 27 天皇。 under the dimming layer: no caption.
- Hy-MT2 meaning errors and prompt leaks.
- No full replay round since `b1e948f`/`ed91c03`; caption/art quality at 512 not graded live.
- Colibri (github JustVugg/colibri, MoE engine) is a possible future translator; untested.

## Earlier checkpoint: three-manga GPT-6-Luna QA complete

The user selected `gpt-6-luna` for this comparison and requested the same three
manga as Claude's benchmark. This authorizes the necessary app restarts and Comet
navigation for the live checks. The prior pending browser permission below is
superseded for this run. Hy-MT2 remains the product translator; Luna is the QA
reference through the existing replay worker boundary. Do not call Sonnet this run.

Evidence is in `qa/live-luna-20261022/`. Its `plan.md`, `decisions.tsv`, runner
scripts, build identity and benchmark input hashes are the resumable run record.
The comparison uses the unchanged 85 saved scenes: cd-live7 26, sen-live 32,
ty-live 27. Fresh live captures are separate evidence and do not establish
identical navigation coverage or comparable translator latency.

Live/replay binaries match at `79f7f85` (SHA-256 recorded in `build-identity.json`).
Comic DAYS has 26 complete live exports, all passing accepted-render evidence
checks. Senmanga has 32 complete exports, all passing. Tameshiyo has 26 complete
exports from 27 requested steps; 25 pass the checker and one stacked name differs
in whitespace across its displayed lines. Its characters are preserved, but the
stack extends beyond the source frame. The failed check is retained. Flow screen
21 repeatedly rejected translated results at the exact region-pixel guard and
never completed; the lossy video cannot establish the differing pixel or bound.
See `ty-live-audit.md` and `ty-navigation21.json` before proposing a fix. Do not
relax that guard from the current evidence. All three raw and reconstructed videos
are saved; original settings and the pre-existing app were restored. Comet is
minimized, but its earlier tabs, scroll positions and focus were not restored.
Both user-marked paragraph splits now have live proof in
`live-paragraph-check.json`: Photo 1 has three ordered blocks, Photo 2 two;
each preserves one canonical translation. This establishes grouping, not correct
Thai meaning or final visual acceptance. Fixed scenes also retain the same requested
blocks with both translators. Hy still places Photo 2's `อ้อ!` in the first block;
the correction belongs at the start of the second. Its final name is intact on one
line, so do not carry the earlier fixed-text `ซารา|เมะ` occurrence into this run.

All six fixed-scene runs and all three comparison videos are complete, retaining
170 source/render pairs. Existing view checks pass 26/26 Hy and 26/26 Luna for
Comic DAYS, 32/32 Hy and 31/32 Luna for Senmanga, and 26/27 Hy and 25/27 Luna for
Tameshiyo: 166/170 checks, three of six successful reports. These are processing
assertions, not translation acceptance. Failures retained:

- Senmanga Luna `view-00/2`: English navigation buttons become corrupt OCR with
  a Japanese suffix; the model retains it and display sanitization removes it.
- Tameshiyo Hy retry `view-26/7`: recognized text has a translation but no caption.
- Tameshiyo Luna `view-09/5`: `皇后` remains Japanese even after the model retry;
  display sanitization removes the meaningful word “empress.”
- Tameshiyo Luna `view-26`: missing captions for regions 4 and 7. The report stops
  at 4, so use the exhaustive caption-ID inventory to retain both omissions.

Tameshiyo's first Hy attempt has 27 renders and two assertions but no final report
because PowerShell terminated on native stderr; preserve it separately. The scoped
runner fix passed its stderr/final-output/exit-code check. The final Hy tag is
`live-luna-20261022-hy-retry`; the other two use `live-luna-20261022-hy`. The first
attempt's other failure changed with different model output, not a product fix.
The final Luna candidate uses
`qa/live-luna-20261022-batch4/` and tag `live-luna-20261022-luna-batch4`, advertising
up to four whole passages in one serial CLI call. Fake checks and a real four-item
canonical smoke passed. The old one-passage attempt was deliberately superseded
after nine diagnostic views, not memory-killed; preserve it without mixing grades.
All 331 final comparison CLI calls and the smoke call returned without transport
errors. Language validation remains distinct from JSON/ID validation. All nine
specialist reports and 510 score rows are complete. The aggregate audit passed:
85 scene/image hashes unchanged, 170 captured sources pixel-identical to their
originals, six report/build identities and complete score schemas verified.
OCR, bounds and passage membership/order/count match across translators on every
view. Reviewers use GPT-6-Luna at max effort; reference translations use low
effort. These unblinded same-family model grades do not establish human acceptance.
See the [round results and evidence index](../../../../qa/live-luna-20261022/results.md)
for all videos, grades, commands, strict failures and ranked next work. The guide
updates also received a read-only command/provenance review with no actionable
defects. This benchmark is complete; human/holdout acceptance, interactive
integration and exact live compositor behavior remain unverified.

Fresh Comic DAYS exports contain 21 visible OCR occurrences of 赤城; all matching
captions contain อาคากิ. The first source/render crop was visually checked.
`live-akagi-occurrences.json` preserves the inventory; repeated passages can reuse
translations. This closes the earlier unrun live spelling observation, not overall
name accuracy. Fixed replays leave the series delegate unset, so their name errors
do not test the scoped Akagi correction. See the round `findings.md` for code and
evidence links.

Next work is ranked in the round `findings.md`: automatic reading-area/source
selection, raw-pixel diagnosis of the missed live step, Thai meaning and paragraph
allocation, then artwork plates and narrow-name placement. The same Ty view-19
margin fallback persists with both translators. The user still expects automatic
reading-area selection; the manual-crop prototype and rejected pixel filters do not
satisfy that requirement. No product behavior changed during this benchmark.

## Earlier continuation: implemented fixes verified, acceptance gates open

This section preserves the checkpoint before the three-manga run above. Its then-open
live/comparison tasks and browser permission are superseded only as stated above.

The user authorized continuing Claude's work after context recovery and the shared
QA guide. They then invoked `poteto-mode` and supplied two explicit split examples.
Current run plan and decision trail live in
`../qa/r19-resume-20261022/{plan.md,decisions.tsv}` beside the product worktree.

- Names are integrated as `3506cde`. Explicit glossary entries override automatic
  readings. 赤城 uses อาคากิ, including mixed/repeated obsolete aliases. Canonical
  prompt revision is v5 in Python and C#. Model-contract checks and the integrated
  suite pass. The two-view native replay does not specifically qualify Akagi's
  series glossary spelling; that fresh-model name check remains open.
- Sizing is integrated as `854855e` from `dev-fit` commit `54cc802`. Growth is
  capped at the existing body baseline in canonical and ordinary paths. Focused
  overlay, layout-hold and replay checks passed. Saved v18 grows 12 to 17 DIP while
  its neighbors remain 17. The saved-fixture converter could not reproduce canonical
  passages in three further views; those views are not counted as passes.
- Thai wrapping is integrated as `7acc315` from `dev-thai` commit `7dc8075`.
  A pinned general CC0 lexicon supplies soft compound costs. Available legal
  boundaries and text preservation remain unchanged. On 399 annotated captions at
  four widths, 1,529 of 1,596 fit both before and after. Annotated bad breaks fell
  220 to 165 on r17 and 244 to 195 on r18. One forced narrow wrap is newly flagged
  by the r18 phrase proxy (13 to 14), so Thai semantic review remains open.
- `web_ui_fix` preserved optional window-area code in `dev-ui`. The user explicitly
  rejected repeated manual selection as the normal experience. Automatic reading-area
  detection is the target. Both earlier pixel filters remain rejected because they
  remove story text. Comet is minimized. Permission to restore it briefly for a
  read-only accessibility-bounds inspection is pending, not granted by elapsed time.
- Paragraph splitting is integrated as `36c75c5` from `dev-ja` commit `efeb8ba`.
  Two architecture reviews chose a geometry-only paragraph helper within the
  existing visual-region owner. Photo 1 is cd trial22. Its left
  block must become `また描いてよ` and `楽しみにしてるからさ`, giving three blocks with
  `漫画`. Photo 2 is sen trial15. Its one box must become two, with the correction
  starting at `あ！`. The clean captures reproduce two versus three and one versus
  two respectively. The candidate produces three and two at five resampled scales.
  Real OCR recognizes the expected text in the new blocks. The native two-view
  Hy-MT2 processing report passes with all requested captions placed locally.
  It preserves one whole translation for blocks of a single utterance.
- The native replay exposes a remaining Thai name break in sen view14 region0,
  `ซารา|เมะ`. A fixed-text WPF diagnostic reproduces its exact bounds and lines.
  None of four possible five-line partitions at the chosen position preserves
  the name. Moving 13 pixels upward permits one intact-name partition, but the
  existing source-centering and clearance rules reject it. Ignoring trailing
  whitespace did not fix it and was reverted. No new layout policy was shipped.
  Thai review must resolve this placement/readability tradeoff. The diagnostic is
  `dev-thai/.cache/qa-thai-focused/diagnosis.md` beside the product worktree.
- The name/parser and earlier Japanese investigation is in
  [names-and-ocr-investigation.md](implementation-evidence/names-and-ocr-investigation.md).
  The capture investigation is in
  [web-ui-scope-investigation.md](implementation-evidence/web-ui-scope-investigation.md).
  The new photo request authorizes the paragraph work described above. Other new
  merge strategies remain proposals, including separate-speaker passage membership.

The last behavior change is `36c75c5`. All 14 integrated checks passed for the names, sizing and
Thai changes. After paragraph integration, the OCR contract suite passed again and
the app/replay build succeeded. The integration project builds; its interactive
fixture run remains gated. Logs and the successful two-view native replay are under
`qa/r19-resume-20261022/`. The replay used the shared GPU lane after a resource
preflight and left the pre-existing Translumo process untouched. No app
launch/restart, browser navigation, push or release has run during this continuation.
Full three-manga Hy-MT2/Sonnet comparison, live evidence and external acceptance
gates remain open.

The [round result and evidence index](../../../../qa/r19-resume-20261022/results.md)
links the two image comparisons, source-only comparison video, exact replay command,
binary identities, logs and remaining gates. The QA guide and this handoff are the
entry points for future agents. Implementation completion applies to the integrated
name, sizing, Thai boundary and paragraph changes. Automatic reading-area detection
remains unfinished pending the visible-browser investigation. The preserved manual
crop prototype is not a substitute for that requirement.

## Recovered checkpoint: round 19 interrupted

- **Product code:** `implement/reading-product`, worktree `.cache/implement-spec/product`, at `8605363`. It was clean before this handoff update. Main checkout is still `implement/reading-spec` at `121075c`; preserve its unrelated `AGENTS.md`, `skills-lock.json`, `.claude/` and untracked handoff changes. Nothing was pushed during this recovery.
- **Current objective:** refine connected-balloon splitting, Thai phrase distribution, centring, line breaks and sizing to the user's reference quality before moving on to auto styling. Connected lobes are translated as one passage, then distributed per lobe. Do not return to independent lobe translation.
- **Latest session:** `7e354b69-9d12-4f18-9bee-fc5b05e39650`, October 15–22. Final substantive user messages were October 22 at 05:29 and 05:32. The six-agent batch then stopped at 05:39–05:40 when Claude reached its session limit. A cross-agent CLI call during this recovery confirmed that limit (reported reset 10:10 Asia/Bangkok). Recover from saved records; do not describe the five interrupted agents as still running.
- **Round 18:** all nine specialist graders finished. Their files are `../qa/{cd-live7,sen-live,ty-live}/judge18/{ja,th,layout}.json`. The rendered runs used assemblies identified as `369dfa0`, not the later product HEAD. Both comic-days runs rendered 26 views and both senmanga runs 32 successfully. Both tameshiyo runs rendered 27 views but failed the existing `view-26/7: translation did not reach a caption` gate, also present in round 17. Output completion is not a passing report. No completed round 19 was found.
- **Checks for the integrated contrast change:** all 14 `check-all` steps passed in `dev-flood` at 05:36–05:38, logs `%TEMP%/check-all-dev-flood/`, build output `.cache/implement-spec/dev-flood-qa/check3/`. Commit `183d23f` was integrated as `8605363`; their source trees are identical. These checks cover that source tree, although they were not rerun in the product checkout. Older `%TEMP%/check-all-product/` logs at 05:17–05:19 predate the change. No checks were rerun for this documentation-only recovery.

### Latest user decisions and boundaries

- **Akagi = อาคากิ.** Investigate a pretrained Japanese parser/name recognizer, including part of speech, sentence role and reading, to test whether linguistic hints help Hy-MT2. An editable per-series glossary was the agent's proposed design, not a completed implementation or a final user-selected architecture.
- **Free text over art: no white box.** Choose fill and outline colours that contrast with the background. This supersedes the earlier gray-mark white-box request. Framed narration remains framed. The contrast change is integrated, with residual eraser/placement problems listed below.
- **Fix next:** Thai compound line breaks, inefficiently small text in tall balloons, comic-days web-UI false regions and left-edge side-note plates. The later web-UI request supersedes the older statement that window chrome translation is acceptable.
- **Investigate first:** wrong Japanese merges (sen 15/18, ty 12/13/23, cd 22) and garbage OCR (ty 17/20). Return causes and options before implementing a new merge strategy.
- **QA roles:** one Japanese-source, one Thai-language and one visual-layout reviewer per manga. Colour legend: blue = split, yellow = centring, green = line break, red = wasted space, orange = too large, gray = unreadable free text over art, black = wrong colour, pink = liked. See `../qa/grade-r16-user.md` and Claude memory `qgrade-specialist-agents.md`.
- **Standing limits remain:** no training/fine-tuning/distillation; keep Hy-MT2 1.8B as the product model; do not access sealed holdouts, alter frozen expectations, introduce fixture-specific fixes, push, release or change the launcher. Ask before app launch/restart or driving Comet unless a newly invoked quality-loop run already supplies that authorization. Serialize model work through `tests/gpu-lane.ps1`, check free memory, and do not restart memory-killed jobs without the user's instruction.
- **Earlier decisions retained:** the competitor comparison is complete (`.cache/competitors/bench/report-qwen.md`); the user chose to focus on the project's own refinement. Haiku was acceptable and Sonnet preferred for emotional wording; the user explicitly ended further Haiku testing. Sonnet remains a QA comparison path. BYOK is later, not a shipped feature.

### All six latest background tasks

Worktrees below are under `.cache/implement-spec/`. Except `dev-flood`, they remain based on `9ace8fd`; only `dev-fit` contains uncommitted production-code edits. All findings below are preserved work, not new experiments run during recovery.

| Task / Claude agent ID | Saved state | Resume point |
|---|---|---|
| Names / `a5b5209634d55a183` | Interrupted; clean `dev-names`. Scratch GiNZA/UniDic experiments, an agent-created 80-name development gold list and 18 sentences across four Hy-MT2 prompt variants survive. No production integration. | Evaluate `scratchpad/names/variants.json` and `evalner.py` before selecting a design. Glossary hints helped some names but did not enforce exact spelling; role hints often leaked background instructions and retained subject errors. These are preliminary development observations, not an independent acceptance result. |
| Thai compounds / `ad95ab3a4005c86fd` | Interrupted; clean `dev-thai`. Measurement corpus and probe only: 1,978 unique captions and 190 annotated bad breaks; no fix or fresh suite. | `dev-thai-qa/{r18-thai-lines.tsv,r18-thai-badbreaks.tsv,measure.py,base.txt}` and `scratchpad/tw/`. Preserve the baseline and implement a general word/phrase boundary fix. |
| Tall-balloon sizing / `af52f487a1e42fb83` | Interrupted with uncommitted `SubtitleLayout.cs` and `SubtitleOverlay.cs` in `dev-fit`: `Grow` and a roomy-passage test. Six-view before/after replay finished. Full suite: 13 steps pass, replay fails. | Fix the source-size regression before integrating: `(253,253,253)` paper grows to 20 DIP instead of retaining the body baseline (`tests/replay/Program.cs:658`). Evidence: `%TEMP%/check-all-dev-fit/replay.log`, `dev-fit-qa/set19/{out-before,out-after}`, `sizes19.py`. Do not alter the frozen expectation. |
| Free-text contrast / `a677121a455e30f61` | Completed `183d23f` on `dev-flood-r19`, integrated as `8605363`. All 14 checks pass; six cached-Sonnet views replayed. | Residual reported defects: exposed Japanese residue on sen28, eraser-created white rectangles on speed lines, a balloon edge crossing Thai on ty17, and white boxes on unerased lettering. Evidence: `dev-flood-qa/out-fix19/`. Comparison used existing r18/s18 renders rather than a fresh baseline replay. |
| Japanese merges/OCR / `a357a9589ec401d41` | Interrupted investigation; clean `dev-ja`. Stage probes and crops survive, but no final recommendations. | `dev-ja-qa/`: ty23 separator candidates hit ink; ty20 recovers nine labels but its coverage guard rejects replacement; ty17 lacks a usable paper component and OCR hallucinates. Ruby removal had mixed results. Beam-score filtering did not distinguish garbage safely. Finish the investigation report and options, not a speculative fix. |
| Web UI / `a2bcf43fc00ad9287` | Interrupted; clean `dev-ui`. Two scratch filters evaluated on 242 views / 3,681 regions. Neither is production-safe. | `scratchpad/pa_{data.json,eval.py,eval1.txt,eval2.py,eval2.txt,drops/}`. The first filter removes real manga; the second also drops real narration and chapter titles. Retain these negative results before trying a different approach. |

Transcript directory: `~/.claude/projects/D--Codingspace-translater-window/7e354b69-9d12-4f18-9bee-fc5b05e39650/subagents/agent-<id>.jsonl`. Referenced task `.output` files were empty, so use the transcripts. Scratchpad paths above are under `%TEMP%/claude/D--Codingspace-translater-window/7e354b69-9d12-4f18-9bee-fc5b05e39650/scratchpad/`; the name-parser environment is `scratchpad/ginza-venv/`. Do not treat scratch dependencies as product dependencies.

Older agents whose notifications said "waiting" have since finished: centre-off-source `a967bc6bf436324eb` produced `6fee945`, integrated as `06027fb`; font-fit `a923d3961e4b98d67` produced `357afcc`, adapted and integrated as `369dfa0`. They are not additional pending jobs. No matching model/replay processes were observed during recovery, but detailed process inspection was unavailable; verify actual resource state before new runs.

### Next action after this context-only pickup

Resume the saved work instead of launching replacement investigations from scratch. Repair the `dev-fit` regression; finish the Thai and web-UI fixes; assess the names experiment; return the Japanese investigation options. Integrate only verified changes, run all affected checks, then produce round 19 and specialist grading. Auto styling remains deferred until the refinement phase is accepted. The current user request was to get on the same page first, so none of those actions was started in this pickup.

Implementation completion and acceptance remain separate. Human semantic/visual review, untouched holdouts, live navigation/flicker/compositor evidence, timing/resource budgets and T17 release acceptance stay open; recorded automated passes do not close them.

## Historical checkpoints (October 15–22)

The original October 15 checkpoint replaced the October 13 six-branch handoff; those earlier branches were merged. The historical capsule, machine state and round-1 next steps below are retained as context, not current instructions.

Source sessions, in the main checkout's Claude Code transcript directory (`~/.claude/projects/D--Codingspace-translater-window/`):

- `8d7548a1-f319-4736-bdca-9a26e2ae856a` covers integration, implementation and live QA from 2026-10-13 to 2026-10-15. It is 82 MB with two compaction summaries inside.
- `36532996-6064-4989-890b-8d0b2bd242ac` covers the pstack and cross-agent setup.
- The earlier Codex session is `codex resume 01a131a3-1e31-7082-9eda-40c3cad0d361`. It kept writing evidence documents instead of code. Do not repeat that pattern.

## Historical capsule (October 15)

- **Product.** Japanese manga in a browser window gets live Thai captions typeset on the page: Windows WPF overlay, local manga OCR, local Hy-MT2 1.8B Q8 translator.
- **Where the code is.** Everything is on branch `implement/reading-product` in worktree `.cache/implement-spec/product`. The head is `9f59bd3` plus this docs commit (readable placement `fccea0b`, recorder fix `9f59bd3`). It is 98 commits past `local-translator`. Nothing has been pushed, and no PR or release exists.
- **Health.** All 14 steps of `tests/check-all.ps1` passed at `af0b52a` on 2026-10-15.
- **User rating.** 8/10 on 2026-10-14 13:05, then 8.2/10 on 2026-10-14 14:27 (build `b1ed6f2`). Then **8.5/10 on 2026-10-15** for the senmanga live-read video at `af0b52a`. Claude's own rubric scored the same run 7.80; see `qa/sen-video/run/judge/scorecard.md`.
- **Next move.** Work the user's 8.5 feedback list under Next moves. Re-score each change with the `live-read-qa` skill (`.agents/skills/live-read-qa`), which handles recording, timings, judge frames and the scorecard.

## Historical waiting items (October 15)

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
- **Window mode is acceptable.** Browser menus and tab text were previously accepted; the October 22 request to fix web-UI false regions supersedes that exception.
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

Rendered r18/s18 assemblies identify `369dfa0`; later changes through `1f7be40` are not all represented in those renders. Graded per manga by three Opus specialists (Japanese source, Thai language, visual layout) with the user's colour legend; files are `qa/<set>/judge18/{ja,th,layout}.json`. r18 = Hy-MT2, s18 = Sonnet; detection and OCR are identical across runs. The report's `identity.commit` points at the main checkout (`121075c`); use assembly informational versions for this run's build identity.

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
- GRAY: unreadable free text over art on senmanga screen 28. The later user decision rejects a white box and requires contrasting fill/outline; see the integrated contrast change and residual defects in the current checkpoint.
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

## Historical next moves (see current checkpoint first)

### Quality improvement loop, round 1 (October 18 checkpoint; subsequently committed as 068cf67)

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

## QA procedure

Use [Reading QA practice](../../agents/reading-qa/README.md) as the single procedure
index. It links the build/replay/CLI recipes, live recording and video commands,
evidence contracts, specialist grading and assignment template. Current results and
unfinished tasks stay in this handoff; do not copy run recipes back here.

## Gotchas

- In the Bash tool, heredocs collapse `\\n` and `\t`. Write edit scripts with the Write tool, or use Edit.
- Windows PowerShell 5 needs a UTF-8 BOM in any `.ps1` that contains Japanese. Commit with `git commit -F <file>`, because `-m` breaks on embedded quotes.
- The caption overlay is excluded from screen capture by design. Judge renders from the app's exports: create `.cache/live-qa/request` in the app root, and `*.source.png`, `*.rendered.png` and `*.json` appear.
- The test harnesses `tests/overlay`, `tests/layout-hold` and `tests/replay` compile `src/Translumo/Local/*.cs` by explicit `<Compile Include>`. Add any new source file to each.
- `layout-hold` has fake `LocalTranslator`, `SpatialOcr` and `ScreenCapture` classes. Give them any new interface member, such as `WarmAsync`.
- 4K-only replay controls report SKIP when the primary display is below 3840x2160. The user's display changed to 2560x1440 once during the last session.
- Hy-MT2 output varies slightly between runs, likely from four parallel GPU slots. Treat differences of one or two captions as noise.

## Machine state at the October 15 checkpoint (historical)

- No Translumo, OCR or llama-server process is running.
- In the last session the agent closed 11 duplicate Comet tabs, stopped an orphaned llama-server and closed several apps at the user's request.
- fugashi 1.5.2 and unidic-lite 1.0.8 are installed in the shared `.venv`.
- The older feature worktrees under `.cache/implement-spec/` are all merged into product. They are safe to prune after the user agrees.
