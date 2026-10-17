# Research log: project ledger from the start

One chronological ledger of everything implemented, measured and decided since this fork began, newest last. Every session appends one dated entry with four parts: **built**, **measured**, **user said**, **open**. Never rewrite old entries. If a later result overturns one, add a new entry that names the old one.

Related records, which hold the detail this log only points to:
- `docs/project-ledger.md`: the formal v0.1.0/v0.2.0 ledger, with permanent IDs `DEC-*`, `PROB-*` and `CHG-*` up to 2026-09-27.
- `docs/implementation-plan.md`, `docs/performance-0.2.0.md`, `local-model/QUALITY.md`: the detailed history of the 0.1/0.2 era.
- `docs/feedback/*.md`: the user's feedback inventories.
- `docs/plans/reading-quality-tasks/T01.md`–`T17.md`: the reading-quality specs.
- `docs/plans/reading-quality-tasks/implementation-handoff.md`: the current standing rules, how to run things, and the next moves.
- QA runs: `.cache/implement-spec/qa/<run>/` (machine-local). Experience audit: `.cache/implement-spec/qa/experience-audit.md`.

## Fixed constraints

- **Product.** Japanese manga in a browser window gets live Thai typeset onto the page: a .NET 8 WPF overlay, local manga OCR (`local-ocr/`) and the Hy-MT2 1.8B Q8 translator through native llama-server (`local-model/`).
- **Hardware.** 14 GB RAM and a 6 GB GPU. The stack peaks near 5 GB VRAM, so the translator stays at 1.8B, and every model run goes through `tests/gpu-lane.ps1`.
- **No model training of any kind.** Translation improves only through prompts, term sheets, editor rules and layout. Smarter translation, if it comes, will be an opt-in API.
- **Test material.** Three manga:
  - senmanga: vertical scroll, 32 screens;
  - comic-days: two-page spreads, about 25 screens;
  - tameshiyo: two-page spreads, about 27 screens.
  The sealed holdouts (`local-manga/holdouts-v1.json`) are never opened.

## Origin (2023-06 to 2026-09-22)

- Upstream is Translumo, a cloud-translator screen OCR overlay by Danil Iushkov, with later maintainers. 276 upstream commits, from 2023-06-16 (initial commit) to 2026-09-22 (release 1.1.0: Google `translate_a`, official DeepL/Yandex APIs, Papago, Tesseract and proxy removed, dark theme).
- The fork (`Ne0EX/translator-window`, branch `local-translator`) keeps that history and its licences.

## Phase 1: local translator, v0.1.0 (2026-09-22 to 2026-09-25)

**2026-09-22**
- **Built.**
  - `6812cc3` replaced the cloud pipeline with a local one. It added `src/Translumo/Local/` (LiveTranslationSession, LocalTranslator, SpatialOcr, SubtitleOverlay, SubtitleLayout, ScreenCapture), a manga OCR worker, a local model worker, and the overlay/layout/manga test projects. See CHG-001 and DEC-001.
  - Colour manga pages handled (`235ce6f`).

**2026-09-23**
- **Built.**
  - Opaque overwrite captions.
  - Captions stay responsive across frame changes.
  - Bounded short outputs.
  - Captions kept inside text regions, with live OCR reused.
  - One GPU worker per app, with VRAM reserved for translation.
  - Captions aligned through scroll and high-DPI wheel steps.
  - Dense Japanese read in safe Thai side margins, with linked margin text.
  - Subtitle masks matched to the nearby background.

**2026-09-25: v0.1.0 source prerelease** (`eecab8b`, REL-001)
- **Built.**
  - Comic Text Detector pruned to its block head: 94.7 to 29.1 MB, and 1,283 to 282 ms median (CHG-002, DEC-002).
  - MangaOCR on ONNX Runtime with FP16 CUDA, saving about 639 MiB of GPU memory (CHG-004, DEC-003).
  - Hy-MT2 1.8B Q8 on native llama-server, with 4 slots and Q8 KV cache (CHG-006, DEC-004, DEC-005).
  - Progressive captions and motion-safe Desktop Duplication capture (CHG-008, CHG-009).
  - Family-chart label recovery (CHG-011).
- **Rejected.** RapidOCR line detection (CHG-003); Q4 and Q6 weights (CHG-005); ORT-format and arena variants (CHG-007).
- **User said** (`docs/feedback/2026-09-25-v0.2.0.md`): performance is good enough. Fix overflow and offsets first, then colour pages and custom fonts. Look at an opt-in API later (DEC-012, DEC-013).
- **Open.** Hosted CI failed Thai word wrapping (PROB-010).

## Phase 2: v0.2.0 layout and colour candidate (2026-09-26 to 2026-09-28)

**2026-09-26**
- **Built.**
  - Thai wrapping uses the ICU dictionary that ships with Windows, which fixed PROB-010 (CHG-013).
  - Anchors, covers and local areas were separated; size, width and placement are chosen together; 12-DIP Thai floor (CHG-014).
  - Plain-fill and linear-gradient source covers; heading emphasis and style overrides (CHG-015).
  - Fixed-text replay harness (CHG-016).
- **User said.** The intermediate build flickered more than v0.1.0. Finish all of the v0.2.0 scope before tuning speed (PROB-014, DEC-015).

**2026-09-27**
- **Built.**
  - Margin wrapping reused across views: 18.7 ms down to 6.8 ms (CHG-017).
  - Margin and gutter fixes (CHG-018, CHG-019).
  - Sampled-colour bubble fills, dark-fill contrast and dominant source ink (CHG-020).
  - Display-heading covers, gradients, outlines and glow (CHG-022, CHG-023).
- **User said** (`docs/feedback/2026-09-27-style-target.md`): the colour-style target is integrated display typography, rebuilt source and complete passages. Matching the ink alone is not enough (DEC-016).

**2026-09-28: bubble fitting** (about 40 commits, from `eeb885e` to `df53db7`)
- **Built.**
  - Bubble covers preferred over margins.
  - Lines fitted to the bubble contour, and joined-bubble interiors used.
  - Complete passages recovered.
  - Faint borders and shaded paper preserved.
  - Joined words recovered across a border neck (`4400097`), and joined passages recognised through narrow necks (`5b73268`).
  - Thai question particles kept together.
  - Coloured words kept in neutral bubbles.
- **Open.** Shared-cover fringes and some OCR misses. Live checks were run in Comet.

## Phase 3: reading-quality specs (2026-10-12 to 2026-10-13)

**2026-10-12** (`2e1f7b4`, checkpoint)
- **Built.** Passage metadata with context-aware translation, OCR grouping fixes, cover and layout fixes, and an opt-in flicker trace.
- **Wrote.** `auto-layout-redesign.md`, `manga-typesetting-reference.md`, `performance-0.2.0.md`, `reading-10-manga.md`, `reading-quality-performance.md` and `rust-performance-feasibility.md`.
- **Open.** Flicker and meaning failures; no complete chapter accepted.

**2026-10-13**
- **Specs.** `d759fa7`: 17 dependency-ordered specs.

| Spec | Subject |
|---|---|
| T01 | Evaluation |
| T02 | Flicker |
| T03–T04 | Passage completeness and canonical translation |
| T05 | Meaning |
| T06 | Thai distribution |
| T07 | Atomic publication |
| T08 | Recognition |
| T09 | Placement |
| T10–T13 | Style, fonts, effects and emphasis |
| T14 | Memory |
| T15 | Inference |
| T16 | Rust |
| T17 | Release acceptance |

- **Codex.** Built the evaluation corpus, protocol, holdouts and baselines (T01), mostly as evidence documents. Lesson: write code, not evidence documents.
- **Built by Claude.** Merged six feature branches into `implement/reading-product`:
  - canonical whole-passage translation with Hy-MT2 templates (T03/T04);
  - distribution of Thai across connected blocks at line breaks (T06, `386c50c`, `8b4c51e`);
  - atomic publication (T07);
  - glyph-gap OCR fix (T08);
  - placement footprint (T09);
  - Thai typeface categories, hierarchy, gradient and halo (T10/T11);
  - frame memory without copies, and comparison off the UI thread (T14).
- **Measured.** A Rust port would be under 6% faster against a 20% gate, so there is no port (T16).

## Phase 4: on-page reading (2026-10-14 to 2026-10-15)

**2026-10-14**
- **User rule.** "If the text is readable DON'T USE THE SIDE TEXT. TRANSLATE IT LIKE READING ON REAL PAPER."
- **Built.**
  - On-page sticker tiers and a plain-paper cover that erases the lettering (`d6c2fee`).
  - One Thai body size per page (`bdcdc6b`).
  - Binary-search fitting at about 0.25 s per page (`5e17a1c`).
  - Browser-chrome flashes no longer restart OCR (`b4e96e9`), and small changes keep captions (`d21f2b9`).
  - Workers die with the app (`4da7de6`).
  - OCR warms beside the translator: first OCR 5.6–7.7 s down to 3.7 s (`b1ed6f2`).
  - Neck cut and one clause per connected bubble (`1f5e337`, `a5a6f22`).
  - Series term sheets chosen from the window title (`8953bda`), and a term sheet grown from a judged corpus (`41e79c0`): chrF 44.4 to 50.4, in-sample.
  - Live-QA driver and metrics (`015b129`, `1294e4f`).
- **Rejected.** Earlier bubbles as model context: chrF 45.6 against 50.2 without.
- **User said.** 8.0/10, then 8.2/10 on `b1ed6f2`.

**2026-10-15**
- **Built.**
  - Connected passages sent to the model as `<1>…</1><2>…</2>` (`af0b52a`): 36 of 38 came back split per balloon, against 10 before. Superseded on 2026-10-17, see below.
  - One balloon's columns kept together (`8aabaab`).
  - Demo-video recording and the `live-read-qa` scoring skill (`9866f8e`, `30dc0ad`).
- **User said.** **8.5/10** for the senmanga video at `af0b52a`; Claude's rubric gave it 7.80. Feedback:
  - the chapter title should sit in a simple rectangle box;
  - dark ground wants white text with a black outline;
  - art ground wants glassmorphism;
  - the colour page has untranslated balloons and wrong colours;
  - the side text on the second-to-last page looks odd.

## Phase 5: caption treatment and shapes (2026-10-16)

- **Built.**
  - `fccea0b` chooses the cheapest of fit, box (paper or frosted glass) and bare outlined text. Costs: size, narrow lines, art behind text, art hidden and distance. A line through the text or text off the page costs 3. `EnsureReadable` switches see-through captions to glass or an outline.
  - `9f59bd3`: the recorder waits for a complete export.
  - `0fd0e1d`, `60cc3df`: narrow vertical names stay horizontal when they fit, then use a syllable stack, then turned text in tall frames. Based on the user's professional family-tree references.
- **Measured.** Cramped captions over four replay sets went from 159 to 72.

| Build | senmanga | comic-days | tameshiyo |
|---|---|---|---|
| `fccea0b` | 8.18 | 7.75 | 7.04 |
| `60cc3df` | 8.15 | 6.83 | 7.58 |

- **User said** (three-manga read):
  - connected balloons are wrong in many places, with a professional scan as reference (one clause per lobe, centred in each lobe);
  - glass or box plates replaced normal balloons;
  - the free lines on the カステラ panel must share one plate type.

**2026-10-16 night** (`ac14f1b`)
- **Built.**
  - `ReadablePlacement.OnPaper` detects lettering on paper inside drawn lines: pale sides; 8 rays that cross paper and end at a sharp edge; at most 3% ink in the inscribed oval. Such lettering is set plain (`caption-paper`) inside the measured interior, never boxed.
  - Free lettering outside a frame always takes the borderless frosted plate.
  - OCR neck pinch ratio 1.43× down to 1.33×, so shallow-notch lobes split.
- **Measured.** Boxes fell on every replay set (cd-survey 51 to 31, art hidden 361k to 186k px) with failures unchanged. check-all 14 of 14.
- **Live re-read** (`sen-video4`, `cd-video4`, `ty-video4`):
  - balloons are plain on their paper;
  - the comic-days サウナ balloon now splits per lobe;
  - side effect: senmanga's chapter title lost its bordered box.

## Phase 6: whole-utterance connected bubbles (2026-10-17)

- **User said** (on the `ac14f1b` videos):
  1. A connected bubble is one utterance. Translate it whole, then split it across the lobes. Expected `ความรักของซาราเมะ / ไม่หวานเลย`; the build gave `ซาราเมะของ / ความรักไม่หวาน`, which is each lobe translated alone in Japanese order.
  2. The trade-offs of the per-bubble-type rules still need work.
  3. Outline colours sometimes match the ground: white with a black outline on white, and black with a white outline on black at the end of the comic-days chapter.
  4. Focus on comic-days, where reading is worst.
  5. Run a QA agent over all previous tests, then a resolving agent that proposes fixes.
- **QA and resolution agents.** `qa/experience-audit.md` catalogues about 116 defects from every live read, comic-days first. `qa/resolution-plan.md` ranks 18 fix patterns by harm per effort, each with file:line, root cause and an offline verification.
- **Built** (`f3a9b97`, `f1b9430`):
  - Prompt revision `canonical-passage-v4`: the lobes are joined with a space and translated whole. The `<n>` tags and the per-lobe retranslation fallback are removed.
  - `ThaiPassageDistribution.Lobes` splits the whole Thai into one phrase per lobe in the session and the replay. Ranking:
    - the model's punctuation, spaces and clause starts (แต่, และ, หรือ…) first;
    - then word breaks that never touch a particle or linking word, and never open on ของ/แห่ง;
    - breaks beside ICU name fragments last;
    - ties go to the cut closest to each lobe's source share.
  - Punctuation or a space glued to the next word by ICU counts as a boundary.
  - `EnsureReadable` runs before any margin layout returns. It now also checks plates, a caption's own balloon and boxes: a fill within 60 luma of its ground becomes black or white with the opposite outline.
- **Measured.**
  - Real-model replay of 20 comic-days connected views: 0 unreadable joined passages; the whole-text attempt without the per-lobe split had 7.
  - Splits read in Thai order, e.g. คุณชอบสิ่งที่แข็ง / หรือสิ่งที่นุ่มฟูมากกว่ากัน? and ~~~… / ไม่เป็นไรหรอก.
  - Contrast audit (`scratchpad/contrast_audit.py`): senmanga 4→0, tameshiyo 4→0, comic-days view 16 2→0. White-on-white (sen v33) is now black on paper.
  - check-all 14 of 14.
- **Lessons.**
  - Placing the whole text through the measured group fit puts the sentence in one lobe with badges whenever the fit fails. Splitting before placement avoids that.
  - Joining lobes with no separator lost vocatives (オタケイ).
- **Open.** Not live-verified yet. Next is the resolution plan's order: overlapping OCR boxes sent to side badges; the cd 21 empty spread (a scan never retried after a restore); stepped narration merged by OCR; 12–13 px comic-days Thai; syllable-stacked balloons; mid-word wraps; dark narration plates; titles.

**2026-10-17, live comic-days read on `f1b9430` (`qa/cd-video5`, video sent).**
- **Live result.** Connected bubbles split per lobe in Thai order, and the screen-13 repeat is gone. Screen 21 (the spread after カリカリ) still shows no Thai.
- **User said.** One translation never appeared (the stepped narration 大学入った… / 夢も諦めて…, which went to badges 6/7). One balloon's two clauses sat side by side at the top. One balloon got a grey plate and was not split.
- **Built** (`f86473c`):
  - The OCR paper mask is opened 3x3, so screentone dot gaps no longer join a balloon to the panel.
  - A neck must leave 15% of the lettering on each side, so a corner-to-tail line that clips one glyph no longer vetoes the real neck.
  - Each connected lobe's Thai is fitted around its own lettering.
  - The balloon flood treats a one-pixel channel between tone pixels as tone, not paper.
  - The eraser and the flat cover refuse a box that is mostly lighter than its ring.
  - One column read twice keeps its larger read.
- **Measured.** The 4 live frames replay clean. On the 20 comic-days connected views, small captions went 12→9 and margin captions 13→11. Art hidden rose 77k→99k px because one display line is now in a source-size paper box. check-all 14 of 14.
- **Open.** The cd 21 empty spread; tameshiyo merged lobes (a different shape); text lettered outside a balloon, like さけがマズくなる, stays in Japanese (styled text, part of the auto-styling feature); 12–13 px comic-days Thai.

**2026-10-17, all-bubble local audit** (commits `07139e0`, `139c097`, `7d0aee2`, user request: "rerun all bubble in local first").
- **Ran.** A real-model replay of every saved view: 196 views, made up of comic-days live frames from cd-video5/6 (49), cd-survey (53), ty-survey (23), sen-survey (39) and sen-live (32). `scratchpad/lobe_audit.py` lists every connected passage with its Japanese and Thai per lobe. It flags lobes without on-page Thai, margin badges, one lobe holding everything, and repeats. It also flags single regions whose columns step down like merged lobes, and makes contact sheets for review by eye.
- **Fixed along the way.**
  - Stepped narration boxes now split, including a narrow box stacked on a wider one.
  - Small lobes are kept (そうそう, a column of dots): the 15% ink rule now only applies to the veto.
  - Tapering balloons are no longer cut.
  - Balloons whose paper runs into white art are no longer left untranslated as "unresolved".
  - Marks-only lobes (……, ?, ~~~…) show their own marks.
  - Thai is never cut off right after a leading "…".
  - Lobe shares count letters only, and common two-letter words are not name fragments.
- **Result.** 178 connected passages: 177 split one clause per lobe. The remaining one is the source's own はあっ。/ はあっ。, which is correct. No lobe falls to margin badges or is left empty. Single-region suspects were checked by eye and are genuine single balloons (open tameshiyo balloons with two sentences, coloured display lines). The only replay check failure left is ty-survey view 22, which also fails on the baseline.
- **Open.** Not yet live-verified. Cramped narrow-lobe text (ty 13). The まずい→ไม่อร่อย kind of model slips.

**2026-10-18, lobe amounts and Thai block shape** (`7b0eff9`).
- **User said.** Mostly good, but one bubble manages the text amount badly: tameshiyo さすがは… / さ、ぜひ御酒を。 put a scrap in the long lobe and squeezed the rest into the short one.
- **Built.**
  - The lobe split uses one cost: kind of cut plus half the distance from each lobe's share.
  - The fitters target a Thai block at least as wide as tall instead of copying vertical Japanese columns.
- **Measured.** Cramped captions: comic-days 31→26, tameshiyo 32→27, senmanga unchanged. Connected passages still all split. check-all 14 of 14.
- **Open.** Open, sketchy balloons (tameshiyo view 8) still wrap narrow, because their paper fill cannot close and so the fitter only sees the lettering footprint.

**2026-10-18, quality round before the next live read** (`238762f`; user: "continue fixing first until reaching proper quality").
- **Built.**
  - Open, sketchy balloon lobes may use their measured interior, while keeping atomic publication.
  - Chapter headings get a ruled rectangle box at 1.5x the body size at most.
  - Line wraps avoid bad breaks, counting one as an extra line, and never split a word beside an ICU fragment.
  - Light narration on fairly dark ground is set bare with an outline.
  - The grammar now also forbids Hangul and CJK punctuation.
  - Term sheet: 椿月実 → สึบากิ มิโนริ, 椿月 → สึบากิ, オタケイ → โอตาเคย์.
- **Tried and dropped.** Thai at 1.3x the measured lettering size. Small captions went 17→44, cramped 22→49, and dense pages hit "not enough space". The real limit is room: Thai is longer than the Japanese, so a bigger font needs a wider area, not a bigger number.
- **Measured.** Every connected passage still splits per lobe in all five sets. Comic-days cramped captions 22→23; small and margin unchanged. check-all 14 of 14.
- **Open.** Balloon Thai is still about half the source glyph size. Sound-effect plates (カアア) belong to the auto-styling feature. The cd 21 empty spread only reproduces live.

## Open, by harm to reading (2026-10-17)

1. Connected bubbles and caption contrast: built and replay-verified, not yet live-verified.
2. The ranked list in `qa/resolution-plan.md`.
3. comic-days: the empty spread (21) and the glitched cover title (01).
4. tameshiyo lobes still merged by OCR (screens 9, 17, 21, 25).
5. Dark narration panels get a dark glass plate with blur residue; red emphasis is drawn black.
6. Auto-styling for special and colour text: the last feature the user wants before release. Not started.
7. T05 meaning: speaker register through a chapter, and names consistent across a chapter.
