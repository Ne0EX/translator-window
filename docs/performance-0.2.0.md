# v0.2.0 reading performance investigation

Date: 2026-09-27. Baseline: `bcd37ee`. First renderer TDD cycle complete;
live Comet verification is in progress; caption appearance requires renderer
evidence or reader observation because the caption layer is excluded from capture.

The reader approved two boundaries: Comet with Translumo during navigation and
Stop; and public caption rendering with fixed translations.

## Prepared live examples

- [Tameshiyo](https://nc.tameshiyo.me/9784094066371?page=1)
- [Comic DAYS](https://comic-days.com/episode/12207421983488249751)
- [Senmanga](https://raw.senmanga.com/%E3%82%B6%E3%83%A9%E3%83%A1%E3%81%AA%E6%81%8B%E3%81%AF%E7%94%98%E3%81%8F%E3%81%AA%E3%81%84%E3%80%80%E8%AA%AD%E5%88%87/1.3)

No live before/after measurement on these readers has completed in this pass.
The Computer Use helper initially exited during initialization. The measurements below
use committed synthetic fixtures, not the three live reader sessions.

Resetting the JavaScript kernel succeeded, but the next initialization reported
`orchestrator_helper_launch_failed`: `codex-windows-sandbox-setup.exe` was not
found. Restarting the host app and retrying desktop access is the next recovery
step; Comet itself has not been identified as the cause.

### Desktop retry and candidate reopening

On 2026-09-27, the helper recovered enough to list windows and read application
controls. Rebuilt and reopened `0.2.0+f11c481` on the interactive desktop before
starting another TDD cycle. The returned window is `Translumo Local 0.2.0`, idle
with Start available and Stop disabled. Build succeeded with NU1900 (unavailable
NuGet advisory feed) and the existing WFAC010 DPI warning.

The helper's screenshot showed underlying windows while accessibility showed
Translumo. Initial diagnosis as a desktop failure was incorrect: `LocalWindow`
and `SubtitleOverlay` deliberately use capture exclusion to prevent OCR feedback.
Accessibility input works when the state request also includes screenshot geometry.
The two approved test boundaries remain unchanged.

Started a Comet window-capture session on Senmanga. The app reported insufficient
layout space; the reader independently observed completed captions flickering and
then disappearing with that message. Stop returned to the idle state with
"Translation stopped." This is evidence of a live failure, not a measurement of
animation frame time. Browser resizing and navigation during that first pass mean
it is not a controlled before/after performance comparison.

## TDD cycle 1: repeated dense margin layout

Run `tests/replay/ReplayCheck.csproj` in Release with `--performance`.
Nine fresh frozen copies of an unchanged captured view go through public Render
and UpdateLayout. Input copying, capture, OCR, translation and compositor
presentation are excluded. The opt-in development target is median <=16.67 ms,
one 60 Hz frame; it is not a portable hosted CI timing gate.

| Dense margin fixture | Median | Worst |
| --- | ---: | ---: |
| Red run 1 | 18.69 ms | 20.91 ms |
| Red run 2 | 18.42 ms | 25.33 ms |
| Green run | 6.77 ms | 8.93 ms |

The margin path repeated Thai segmentation and balanced line measurement.
It now reuses the existing wrapping cache, keyed by text, size, width, typeface
and weight. Each new capture still receives background safety checks. Existing
layout/style invalidation remains in place.

All five cases passed the timing target and retained the same output hashes,
complete caption text and geometry as fresh renders. Dense margin preview and
session/layout lifecycle checks passed. This establishes a fixture rendering
improvement, not a live flicker or scrolling fix. Cold layout, model warmup and
VRAM were not optimized in this cycle.

## TDD cycle 2: margin ending at an incomplete scan row

Changed the existing dense-margin public renderer fixture from 700 to 701 pixels
high without changing its three passages, their translations, or protected art.
The red run threw `SubtitleLayoutException` from the margin fallback. The margin
scan advanced four pixels at a time and never finalized a clear run reaching the
bottom when the captured height was not divisible by four.

The scan now visits the exact bottom boundary once, including after a short final
row. All five public renderer fixtures pass, including complete text, containment,
no collisions, protected artwork, association badges, and deterministic pixels.
The 701-pixel dense case measured 8.78 ms median / 10.63 ms worst for repeated
views. Rebuilt and reopened the candidate for live verification. This fixes a
proven cause of false insufficient-space errors; it does not yet establish that
every live layout rejection or flicker has the same cause.

## TDD cycle 3: clear gutters inside window borders

The live window-capture check still reported insufficient space after cycle 2.
A controlled 500-pixel scroll succeeded, but activation was needed to refresh the
background app's accessibility status; repeated background "Recognizing" readings
are not evidence of an OCR stall. Stop again returned to idle.

Added a public replay case with an 8-pixel dark left border and 16-pixel dark right
border around the existing dense-margin scene. It failed with the same margin
exception. The search previously considered only rectangles touching capture
edges. It now tries bounded 16- and 32-pixel insets after the existing edge search.
The full background and artwork checks still apply. Wider application chrome is
outside this bounded correction.

All six cases pass with complete captions, no collisions and protected artwork
intact. The border case's repeated-view median was 9.22 ms, worst 10.33 ms; the
other five retained their output hashes. This models a window-capture failure;
it does not alone prove that every live failure has been resolved.

## TDD cycles 4–5: validate candidates during the search

The second live attempt still rejected layout. Saved the Computer Use source
capture privately under `.cache/replay/live-senmanga/` and ran the existing
complete-processing replay. It reproduced a caption-placement exception after
eight recognized regions had translations. The capture is a 1524×810 tool image;
96 DPI and zoom 1 in its manifest describe replay assumptions, not measured browser
zoom or desktop DPI. The tool image is JPEG-encoded, so this is a reproduced
captured-view failure, not a pixel-identical copy of the app's original capture.

Temporary diagnostics identified two sparsely sampled margin candidates, both
rejected by full background validation. The search stopped without trying narrower
safe rectangles. A new synthetic case with thin vertical protected rules reproduced
this. Full background acceptance now runs during the search; rejected candidates
do not prevent narrower candidates from being considered. Removed diagnostic prints.

The real replay still failed because the scan tested only the middle row of each
four-pixel band. A thin horizontal border elsewhere in the band contaminated every
candidate. A second synthetic case reproduced this; the scan now samples every
row in each band. Final full-pixel background validation remains mandatory.

All eight renderer cases pass. The slowest repeated-view median is 11.65 ms
(worst 14.33 ms). The private Senmanga complete-processing replay now passes:
eight recognized regions become eight complete captions. Visual inspection confirms
local speech captions and numbered margin fallback; whole-window capture also
recognizes browser bookmark text. This does not assess translation accuracy or
prove flicker-free animation. No source images or private diagnostics are committed.

## Reader feedback and readability fixes — 2026-09-27

The reader accepted speed and performance in the running candidate and supplied
nine additional photos. Review found source lettering left above/below captions,
pale residual lettering, poor dark-fill contrast, and small low-contrast margin
captions. Photo evidence identifies presentation defects; it does not establish
that every leftover passage was detected or translated correctly.

Public-renderer TDD cycles, each observed failing before its implementation:

- Margin readability: the existing dense fixtures failed a 16-DIP minimum plus
  opaque black-on-white check. Margin cards now try 18 then 16 DIP, use left
  alignment, and preserve full translations. For exceptionally crowded views,
  14/12 DIP remain last-resort sizes; a scrollable caption panel is not implemented.
- Bubble coverage: dark and pale synthetic source strokes outside a detection
  survived the old cover. A bounded flood now qualifies a flat closed interior,
  fills enclosed lettering holes with the sampled color, and preserves the
  outline. Pixel assertions check both complete coverage and unchanged exterior.
- Progressive safety: the first bubble implementation covered a second passage
  that was awaiting translation. A regression exposed this; full-bubble covers
  now reject overlap with other detected text regions. Caption fitting uses the
  actual cover mask rather than treating its rectangular bounds as filled.
- Dark-fill contrast: default black captions failed on a dark qualified fill.
  They now use white with a dark effect. Explicit nonblack color choices remain.
- Source styling: Auto failed to retain a known red source ink. On qualified
  fills it now samples a dominant ink color and uses a contrasting effect.
  Existing font/weight choices remain; exact font imitation, multi-ink effects,
  textured/open balloons, and arbitrary artwork reconstruction are not solved.

Bubble search is bounded to one million pixels per region and four million per
render; rejected or over-budget cases retain the earlier footprint fallback.
No model or dependency was added. All 11 fixed-text fixtures pass with identical
repeated pixels and geometry. Slowest repeated-view median: 15.33 ms (worst in
that case: 16.92 ms), against the opt-in 16.67 ms median development target.
This remains renderer timing, excluding capture, OCR, translation and compositor.

The private Senmanga complete-processing replay also passes: eight recognized
regions reach eight captions. Its rendered output was visually inspected for
margin readability and speech covers. Browser bookmark recognition remains
visible in whole-window capture. The nine photos and replay images remain local;
this is not a claim that every pictured defect is now solved or that the new
candidate has received reader acceptance.

## Remaining live comparison

Record viewport, DPI/zoom, capture mode, page
and navigation input for each example. Compare native reading, baseline 0.2.0
and the candidate on the same route. Observe progressive arrival, stable reading,
long scrolling, page turns and Stop. Record caption delay, flicker/misalignment
and source stutter separately; reproduce the next defect before changing code.

## 2026-09-27 display-heading implementation

At the approved public renderer seam, a frozen copy of the private 3840×2088
reference with three fixed Thai headings initially took 57.18 ms median and
62.82 ms worst across nine repeated views. Pixel-checked cover/visual reuse
reduced this to 9.18 ms median, 12.10 ms worst. This measures repeated unchanged
source content, not cold reconstruction or actual browser animation.

All 12 standard replays pass their functional checks. A full performance run
passed with a slowest median of 16.03 ms; a subsequent run reached 16.67 ms on
the existing dense-margin-window-border fixture and narrowly failed the
16.6667 ms gate. The display-heading case in that later run was 2.49 ms median.
This timing variability remains recorded; the frame budget has not been raised.
No new live scrolling comparison was performed in this typography slice.

Build succeeds with the existing high-DPI warning and NU1900 (the NuGet
vulnerability service is unavailable). Private source images remain local.
See [visual limits](feedback/2026-09-27-style-target.md) before interpreting
passing text/coverage samples as reference-quality reconstruction.

## Bubble and three-reader stress slice — 2026-09-27

The reader accepted the narrow typography treatment and deferred broader styling.
Checkpoint `06c140b` was committed and pushed before this slice. Release and
seamless-reading acceptance remain pending.

Changes at the approved public renderer boundary:

- Sample twelve positions around detected text to avoid starting the closed-bubble
  fill on a glyph. Existing bounded flood, outline and pending-passage guards remain.
- Center eligible captions on the qualified plain container rather than an
  off-center detection. Light/dark bubble, exterior artwork and pending-text checks pass.
- Reuse layout/cover caches when separately captured frozen frames have identical
  pixels. Changed frames still invalidate the caches.
- Fill margin columns by measured height instead of splitting caption counts.
  Avoid page arrows with two extra bounded gutter insets, and account for existing
  captions that intersect a margin without being fully contained in it.

### Evidence

Synthetic public-renderer regressions first reproduced glyph-seed coverage and
off-center placement failures. The two newly captured dense reader views then
failed with `SubtitleLayoutException` at the margin fallback. Both now render a
complete scene without that exception. A redistribution-safe navigation-arrow
fixture joins the suite; all 13 fixtures pass deterministic pixels, text/geometry,
and the unchanged 16.67 ms repeated-view median gate. Latest slowest median:
1.14 ms; worst individual sample: 4.57 ms.

The previous Senmanga eight-region fixed replay measured 32.92 ms median / 38.59 ms
worst with the checkpoint DLL, then 1.64 / 4.91 ms with identical-frame reuse.
New fixed captures measured 3.46 / 6.91 ms for Tameshiyo and 2.98 / 6.24 ms for
Comic Days. These are nine repeated-view renderer samples, not cold layout,
translation latency, browser FPS or a guarantee against caption flicker.

Live Comet checks used the three supplied URLs, then saved 1524×810 source captures:

| Reader | Exercise and observed outcome |
| --- | --- |
| Senmanga | Two large upward scrolls from the color section into dialogue. Fresh status: 11 blocks, capture 19 ms, processing 1,010 ms, cached layout 0 ms. Separate captured-view full processing passes with 10/10 recognized regions rendered. |
| Comic Days | Two forward spread turns. Fresh status: 11 blocks, capture 17 ms, processing 313 ms, cached layout 0 ms. Captured replay exposed arrow-obstructed margins and partial caption/margin overlap; corrected. |
| Tameshiyo | Cover navigation, interior jump, forward/back reversal, ending on reader counter 6/27 (printed page 235). A space failure was observed; a later live result showed 23 blocks, capture 21 ms, processing 356 ms, layout 808 ms. Captured replay reproduced the column-split failure; corrected. |

The full-processing reruns for Comic Days and Tameshiyo still fail strict text
verification, rather than placement. Comic Days includes Japanese punctuation or
untranslated output that the existing Thai safety filter changes; Tameshiyo's first
flag is recognized browser bookmark text. Diagnostics retain the original model
output and rendered result. No failure was relabeled as a successful translation.
Whole-window capture also recognizes browser controls; Comic Days' browser
translation popup was present. These are not clean manga-only accuracy samples.

Private captures/manifests, fixed translations and composites are under
`.cache/replay/three-readers/`; checkpoint comparison is under
`.cache/benchmarks/bubble-baseline/`. Images remain local. The replay composites
were visually inspected: dense views still rely heavily on margin captions,
some source text remains, and small badges can clip. This is not the seamless
in-bubble target yet.

Live Stop returned `Translation stopped`. The layout/session lifecycle check
passes after adding its missing existing `DisplayLettering.cs` compile input.
Release publish succeeds with the existing NU1900 advisory-feed warning.
Native screenshots exclude the caption layer, and sparse UI snapshots cannot
establish animation smoothness; final live visual acceptance remains open.

### Tradeoffs and next acceptance work

Exact frame reuse adds one pooled pixel copy/comparison when a new frame arrives;
changed-view overhead has not been isolated. The gutter search has two extra
bounded insets when earlier candidates fail. Neither change adds model work or
VRAM allocation. Greedy column filling still cannot solve arbitrary obstacles.
The existing 12-DIP minimum was retained; dense-view margin text is still smaller
than desired. Prioritize more local bubble placement, complete source coverage,
badge readability and cold-layout cost before release. Preserve current translation
speed and obtain matched live scrolling/page-turn evidence for the final build.

## Prefer local bubble placement — 2026-09-27 follow-up

Reader feedback rejected excessive margin captions. Qualified plain containers
now supply fitting width/height and compact 2-pixel padding. For rounded bubbles,
each centered text line may fit the filled mask even when the empty corners of
the overall text rectangle do not. The fallback checks every line rectangle
against the qualified cover; it does not authorize painting text across artwork.
Short source utterances may now qualify closed bubbles up to 9,216 pixels in area
without failing the existing eight-times-source-area limit. Other flood, ink,
component and pending-passage checks remain in effect. Cached captions retain
their chosen padding. The 12-DIP floor and translation pipeline are unchanged.

The initial long-text bubble case failed with a space exception. After narrowing
the regression to a fitting example, its final long-text case still fails against
the saved checkpoint DLL and passes against the candidate. An isolated Comic Days
short utterance also failed annotated bubble containment before the small-bubble
qualification change and passes afterward. All 14 standard renderer fixtures and
the layout/session lifecycle suite pass. Existing exterior-pixel and pending-text
checks remain intact.

With the same fixed translations and source captures, matching local captions
increase from 1 to 6 on Comic Days (five manga captions recovered; the existing
local browser label is included in both counts), and from 0 to 1 on Tameshiyo.
Matching margin captions decrease from 16 to 11 and 18 to 17 respectively.
Senmanga's eight-region capture remains four local/four margin captions. Strict
full-text verification still flags the previously documented Japanese-output
sanitization mismatches; these counts exclude mismatching output and do not
establish translation accuracy. Private composites are in `.cache/replay/local-placement`.

Repeated-view medians: Comic Days 4.06 ms, Tameshiyo 5.34 ms, Senmanga 2.60 ms.
New first-layout instrumentation records 2,227 / 3,008 / 1,007 ms respectively,
including first-use renderer work. A checkpoint Comic Days run measured 2,691 ms
first layout and 8.41 ms repeated median, but these isolated runs are noisy and
do not establish a live latency improvement. The extra line-mask fitting runs
only during layout search; unchanged frames reuse visuals. First layout remains
too expensive to call optimized. No extra model calls or VRAM model allocations
were added. Small, long-word and complex/open containers still use margins;
the reader's request for predominantly local captions is not fully satisfied.

## Bubble boundary conflict correction — resumed QA

A public-renderer regression showed that a pending region in the empty corner of
an oval bubble's bounding rectangle incorrectly rejected the whole source cover.
Bubble conflicts now use the existing per-pixel mask check already used by display
headings. Actual overlapping pending text remains protected. The new regression
fails before the one-line correction and passes afterward; all 14 standard cases
pass, including exterior artwork preservation and pending-region protection.

The three existing captured views retain exactly the same rendered pixels as
before this correction. Repeated medians in this run: Comic Days 3.19 ms,
Tameshiyo 3.36 ms, Senmanga 1.86 ms. These are renderer replays, not browser FPS.
Comic Days and Tameshiyo retain their documented strict text-verification failures.

A fresh live Senmanga source capture (1524 by 810; browser already reported Restore)
was replayed through the local OCR/translation pipeline. Ordinary dialogue renders
locally; remaining margin captions include browser-toolbar detections, text over
artwork, and clipped passages at the viewport top. The run fails strict text
verification for region 10: the translator returned Chinese for the Japanese
utterance and the Thai safety filter shows its failure label. This is not a
caption-placement failure. Private source, diagnostics and inspected composite:
`.cache/replay/live-bubble-followup/result/`. Browser chrome must not be counted
as failed manga bubble placement. No new live animation smoothness claim or
release acceptance follows from this check.

## Fit translated text to the bubble area — 2026-09-27

Reader correction: use the available bubble area, rather than shrinking a uniform
text box or pushing text into side captions. Qualified Thai bubble layout now
measures the filled contour over each proposed line's height. It chooses word
breaks using each line's available width, allowing shorter edge lines and wider
middle lines. Complete text, Thai word boundaries, source covers and outline
protection remain required. The starting font size comes from the bubble height
(up to 72 DIP), replacing the fixed 24-DIP ceiling for qualified containers.
The existing 12-DIP floor remains. Cached visuals retain their line-height settings.

The roomy-bubble public-renderer test failed at the old ceiling and now renders
at 32 DIP, with all text inside the bubble and exterior pixels unchanged. All 14
standard cases pass, including the long-passage, off-center detection, dark-fill,
pending-text and replay stability checks. The layout/session lifecycle suite
passes. An early contour-only version lost two local captions on the Comic Days
capture, so it was rejected: the final code retains the existing local-placement
fallback before margin captions. Final Comic Days and Senmanga counts remain
6 local/11 margin and 4 local/4 margin, respectively; this change improves fitting
and sizing, not recognition completeness or translation accuracy.

Final repeated-view medians: Comic Days 2.32 ms, Senmanga 2.06 ms, Tameshiyo 2.51 ms.
First layouts: 1,545 / 810 / 2,117 ms, including first-use work. These are separate
replay runs, not a matched live FPS comparison. The existing Comic Days/Tameshiyo
strict text-verification failures persist. No translation model or VRAM changes.

Tradeoff: additional bounded contour scans and word-break search on a new layout;
unchanged frames reuse captions. Contour search is limited to 64 word segments and
16 lines, with centered lines; longer or asymmetric passages keep the established
local fitter and, when necessary, the margin fallback. Private inspected examples:
`.cache/replay/contour-standard/` and `.cache/replay/contour-real/`. General bubble
segmentation, asymmetric placement and final visual acceptance remain open.

## Senmanga reading acceptance follow-up — 2026-09-28

The current chapter was opened in Comet with Computer Use. The rebuilt app ran
in window capture mode, processed successive views after scrolling, and stopped
through its Stop control. One settled status reported 11 translated blocks,
19 ms capture, 383 ms processing and 0 ms layout. These status fields are not
first-caption latency or an animation/FPS measurement. Windows capture excludes
the caption layer, so source screenshots alone cannot establish live visual
acceptance. The source captures and inspected renderer composites remain private
under `.cache/replay/senmanga-acceptance/`.

The reading checks exposed several shared causes, now covered by renderer
regressions and private captured-view replays:

- A prior margin placement remained cached after the captured view changed,
  preventing a return to the bubble. Changed views now retry local fitting;
  identical views retain visual reuse. The regression renders bubble, artwork,
  then bubble on one overlay and requires the original complete caption, font
  and geometry to return without a margin badge.
- Rectangular detections of joined bubbles include exterior corners. Requiring
  every rectangle pixel inside the fill rejected usable containers. An interim
  95% threshold still rejected offset lobes and was removed. Covers paint only
  the closed contour; bounding, area, ink and neighboring-source checks remain.
  Equal-color seed candidates now prefer the point nearest the source center.
- White counters inside Japanese glyphs inflated the artwork detector's ink
  density. It now counts actual ink and reserves the compact-artwork rejection
  for near-solid components. A separate connected-artwork guard caught a real
  hair-region regression. Caption placement also stops treating an unqualified
  source rectangle as if an opaque cover already protected it.
- Tall, narrow detections can belong to wider bubbles. Horizontal search now
  includes the detection height, within the existing work and pixel budgets.
- A narrow connecting neck may remain empty while complete words occupy both
  lobes. Empty rows count toward the existing 16-row limit, rather than being
  restricted by the number of words. No font-floor reduction or text shortening
  was introduced.
- The recognizer omitted a lower passage when a tall joined crop was squeezed
  into one model input. One sufficiently wide white separator can now produce
  two recognition crops, concatenated under the original region geometry. Inner
  cuts have no overlapping padding. The saved two-passage case fails before
  this correction and passes after it; the adjacent joined view retains its
  recognized text. Existing protocol checks also pass.

The final isolated standard run passes all 14 cases, with repeated-view medians
of 0.21–0.93 ms and a 3.31 ms worst repeat. Positive tests still require complete
captions. Two artwork/pending-ink negative cases may reject placement when no
safe margin exists; rejection must leave an empty caption layer and preserve
the protected source pixels. A real hair-protection replay also passes.

Observed local results include a connected caption at 24 DIP, a spiked thought
bubble at 14 DIP, a wider warning bubble at 24 DIP, and a grade-reaction bubble
improving from 12 to 21 DIP. Offset joined captions now render locally, but
centered lines leave some upper lobes unused. Contextual ICU segmentation can
still split a colloquial Thai word poorly. One connected white region slightly
whitens five floor pixels outside the intended bubble (maximum 26 gray levels);
container-boundary quality is not yet a general guarantee.

Tradeoff: broader bounded searches and extra line arrangements add work on new
views; a qualified joined passage can require one additional recognition crop.
Unchanged views still reuse captions. No additional model or VRAM allocation
for a new model was introduced; the extra OCR latency has not been isolated.

The continuing chapter audit also finds source lettering over artwork, missed
stylized text, open-edge bubbles and translation-meaning errors. A processing
command's caption count only covers recognized regions. It does not establish
that every required source passage was found. Full chapter acceptance and the
v0.2.0 release gate remain open.

## Offset bubbles and punctuation — 2026-09-28

Three further public-renderer regressions failed before their corrections:

- Offset joined bubbles now position each line within its own safe horizontal
  strip. WPF text effects preserve normal text shaping and cached placement.
  The test requires visible translated glyphs in both lobes, complete text,
  and unchanged outline/exterior pixels.
- A narrow caption could report complete text while clipping the ellipsis
  glyph. Candidate widths now also have to contain measured wrapped glyphs;
  the regression checks the rendered dots.
- A small source ellipsis dot was classified as compact artwork, rejecting a
  normal closed bubble. Compact marks wholly inside the detected text and no
  larger than one sixth of its shorter dimension are now treated as possible
  punctuation. Larger compact components and marks outside the detection keep
  the artwork guard. This is a size heuristic, not general glyph segmentation.

| Private captured view | Observed change |
| --- | --- |
| 07, offset joined speech | 13 → 16 DIP; both lobes now used |
| 15, joined question | 14 → 17 DIP; leading punctuation still attaches to the following word |
| 19, ellipsis | Clipped 27-DIP glyph → complete three-dot glyph at 22 DIP |
| 24, narrow oval | Margin → two local lines at 20 DIP; all-region replay also keeps the other bubble local at 18 DIP |

All 14 standard cases pass. The final punctuation run's repeated-view medians
were 0.16–1.14 ms, with a 4.15 ms worst repeat. Dense fixed-result views 03, 04,
and 19 also passed without exhausting the existing work budget; their repeated
medians were 1.78 / 2.78 / 1.84 ms. First layouts in those separate runs took
0.938 / 1.272 / 0.873 seconds. These are renderer measurements, not live FPS or
translation latency. The additional contour scans and glyph measurements run
when fitting new captions; unchanged views retain reuse. No model was added.
The integrated Release publish and session lifecycle checks pass, including
navigation invalidation, progressive captions, recovery and Stop. Publish retains
the existing NU1900 advisory-feed and WFAC010 manifest-DPI warnings.

Full processing of saved views 23–26 on the published `92610a8` baseline passed
the recognized-region checks. The visual audit still finds a textured apology
bubble in the margin, an open-edge bubble, and translation-meaning errors.
An earlier joined greeting still has a small source-cover boundary leak; its
strict annotated-container check remains failing. Source lettering over artwork
and special-lettering detection gaps also remain. The private source-coverage
inventory distinguishes these from ordinary-bubble detection failures.

The rebuilt baseline ran through Computer Use and reported seven translated
blocks, 19 ms capture, 280 ms processing and 0 ms reused layout at one settled
view. Subsequent live capture was interrupted by unrelated windows in the
capture; automatic approval review rejected those screenshots. The reader
cleared Discord, but an overlapping terminal still prevented the next capture.
These events do not establish current-build navigation or full chapter acceptance.
Evidence remains local under `.cache/replay/senmanga-acceptance/`.

### Open-edge short reply follow-up

The saved view 20 reply had a qualified lettering cover but no closed container.
Its width candidates skipped usable space between the narrow detection and the
widest paragraph. The existing 65% and 80% width candidates now also apply when
no closed container qualifies. A synthetic open-bubble public replay failed
before this change and passes afterward, requiring a complete local caption,
concealed source lettering and preserved curved border/artwork.

The exact ten-region captured-view replay now places the short reply locally at
13 DIP in a 78×38-image-pixel rectangle; all 3,746 checked nonwhite exterior and
border pixels remain unchanged. Image metadata is 96 DPI with zoom 1; DIP font
size and image-pixel bounds are different units. All 14 standard cases pass,
with repeated medians of 0.17–1.06 ms and a 3.50 ms worst repeat. The actual-view
repeat median is 2.65 ms, worst 5.74 ms; first layout took 742 ms. Two additional
bounded width candidates per font are the new-layout cost. This does not qualify
arbitrary open/textured containers or resolve the longer open-edge apology.

### Roomy short utterances and edge sampling — 2026-09-28

Two further saved dialogue failures now stay local. Both have failing/passing
checks through the public renderer, with fixed translations.

- View 23: a 24×74-pixel text region was inside a 124×166-pixel closed bubble,
  exceeding the old area ratio. The bounded area check now also permits four
  times the square of the longer detected dimension. Existing closed-contour,
  ink, artwork and neighboring-passage checks still apply. The complete caption
  renders locally at 26 DIP. All seven regions are retained; 1,783 checked dark
  outline/exterior pixels and all 7,795 pixels outside the annotated bubble in
  its immediate neighborhood remain unchanged. Solid sampled RGB 249 replaces
  faint interior texture. An empty leading line still places the caption low.
- View 26: a tiny furigana fringe outside the detection distorted one row's
  background average, rejecting an otherwise plain open-edge bubble. Background
  sampling now uses the median of the existing two to six pixels per side.
  Sample-error, smoothness, ink and artwork thresholds are unchanged. The full
  caption renders locally at 14 DIP. All 4,024 pixels outside the detection but
  under its enlarged caption remain unchanged by the source cover. The fringe
  itself remains visible outside the detection.

All 14 standard renderer cases and the private hair-protection control pass
with both changes. Before the median change, view 23's repeated renderer median
was 2.00 ms, worst 4.66 ms; its first layout took 633 ms. No combined timing
claim is made from the subsequent correctness-only run. The median sorts at
most six bytes per color channel; no model or new dependency was added.

Computer Use source inspection has now reached the chapter-end controls,
including the color promotion. Saved views 28–46 add literal expected passages
for later complete-processing checks. These captures were made while Translumo
was idle and therefore do not establish live overlay acceptance. The rebuilt
app's live navigation check, complete source coverage and caption balance remain
open. The faint-border follow-up below addresses the saved boundary leak.

The observed Comet zoom was 80%; the new manifests were corrected from the
capture helper's default of 1 to 0.8. Existing view 29/30 reports retain their
original metadata and the correction is recorded in the private provenance.
Image metadata remains 96 DPI; replay font sizes are WPF DIP and geometry is
reported in captured-image pixels.

The missing white narration in view 15 is confirmed as detector filtering loss:
the full-view proposal scores 0.28065 and is discarded before NMS at the 0.3
prefilter. A manga-column diagnostic crop recovers one fragment, but the required
right passage scores 0.33727 and fails the later 0.4 threshold. Cropping alone
does not recover the passage. No production detection threshold was changed.
All image evidence and diagnostic outputs remain local under `.cache/replay/`.

### Faint bubble boundary follow-up

View 11's fill crossed a pale gray boundary into adjacent floor artwork. The
connected area still closed inside the search rectangle, so the existing closure
check accepted it. Tightening only the flood's per-channel color tolerance from
16 to 12 preserves that boundary. Seed consensus, ink classification and artwork
guards are unchanged. A public synthetic regression fails on the old tolerance
and passes with the correction, requiring full source-text coverage and an
unchanged neighboring floor and outline.

The strict seven-region replay now passes: its fill bounds narrow from
299×164 to 228×164 image pixels, the complete caption remains local at 15 DIP,
and all five previously whitened floor pixels are unchanged. The roomy textured
bubble, hair protection, long joined passage and all 14 standard cases pass.
The offset-bubble replay keeps a complete local 16-DIP caption; its unrelated
toolbar classification assertion still fails. No new timing claim is made from
these correctness runs. The tighter tolerance may reject other varying fills;
it does not establish general bubble segmentation.

### Lifecycle fixture correction

The session suite initially timed out waiting for five progressive captions.
An instrumented comparison reproduced the same failure on `125a594`: all five
translations completed, then layout refused the synthetic view. Marker 7's red
square extended beyond its declared text region into protected background.
Moving only that fixture marker inside the region restores the intended test.
Production artwork guards and assertions are unchanged. The corrected complete
suite passes progressive captions, navigation cancellation, OCR during scrolling,
caption reuse and Stop. The integrated Release publish also passes, retaining
the existing NU1900 advisory-feed and WFAC010 manifest-DPI warnings.

### Curved open bubbles and chapter coverage — 2026-09-28

View 32's past-concern caption was rejected because the empty corners of its
rectangle crossed a curved border. Its qualified plain source cover now permits
the existing background check to evaluate each complete text-line strip. All
strips must pass the same contrast and artwork checks; the caption background
is transparent. Closed-container fitting and the 12-DIP floor are unchanged.

The public curved-open-bubble replay failed before the change and passes after
it, including original-ink concealment and exact border/artwork preservation.
The eight-region captured-view replay keeps the complete passage local at
12 DIP in five lines. All 1,223 checked dark exterior pixels and both checked
side-border strips remain unchanged. An older open-bubble control now fits at
23 DIP; its annotation allows transparent padding while its 3,798 protected
pixels remain unchanged.

All 14 standard cases pass. Repeated-view medians are 0.25–1.01 ms, worst
3.14 ms. The actual view 32 repeat median is 3.20 ms, worst 5.53 ms; first
layout took 969 ms. These are renderer timings, with no matched baseline for
this slice. Additional per-line checks run only when the rectangle fails;
existing work limits and unchanged-view reuse remain in place.

Complete processing of 16 later chapter captures on the preceding area/median
build produced six strict passes and ten failures. Four required-passage
failures differ only in punctuation; another preserves the required words
across two regions. Remaining content defects include a missed white narration,
recognition errors in the appeal and color heading, omitted colored words,
a missing promotional title, and grouping of two right-side color passages.
Whole-capture counts include browser controls and cropped neighboring text;
they are not a count of manga bubbles or a measure of manga margin use.

A fixed-translation comparison against `b2aa679` found that its stricter fill
rule regressed one pale color bubble from a local caption to the margin.
The app refresh was held while correcting that regression. Passing the earlier
boundary controls did not establish general fill quality. Source captures and
all strict failures remain private under `.cache/replay/senmanga-acceptance/`.
Full live chapter acceptance and the release gate remain open.

### Pale fill and joined-container recovery

The pale color-bubble regression is corrected. Flood connectivity retains the
12-level darker limit, while allowing up to 16 levels brighter only for pale
fill. Dark fills keep the stricter limit in both directions, using the existing
145 luminance convention. A pale-highlight regression failed before this
change. A mirrored faint-light-outline control then caught an overly broad
version; both now pass with exact exterior checks.

Saved view 45 returns to a local 23-DIP caption, covering all 5,892 checked
dark/red source-lettering pixels. The full view retains its existing unrelated
toolbar assertion failure. View 11's entire composite is byte-identical to
the protected-boundary reference; all 10,660 checked floor pixels are preserved.
The color bubble still has visibly jagged transitions between sampled gray fill
and bright interior texture. Complete lettering coverage does not establish
seamless background restoration.

View 41's joined bubble was rejected because its first sampled point was on
matching white paper outside the contour. After an escaped flood, the renderer
now tries at most one other existing sample outside the visited component,
keeping the same fill and qualification rules. Each actual attempt reserves its
full search area from the existing four-million-pixel render budget; arrays are
reused. Rejected artwork/ink qualifications do not trigger another attempt.
The public regression fails before this change and passes afterward, including
an opened-outline control, complete text, and unchanged border/artwork pixels.
The saved passage is now local at 22 DIP across both lobes. Its original
recognition errors and toolbar assertion failure remain recorded.

The combined 16-view fixed-text comparison introduces no local-to-margin moves,
missing captions, or work-budget exceptions. Its original six strict passes and
ten failures remain unchanged. No text was shortened. The final current-source
run passes all 14 standard renderer cases with identical repeated renders:
repeat medians 0.19–1.51 ms, worst repeat 3.46 ms, first layouts 76.51–504.69 ms.
These are isolated renderer measurements, not live FPS or translation latency.
The extra flood and per-line checks affect new layouts; their individual costs
have not been isolated. The complete session lifecycle suite and Release publish
pass, retaining the existing NU1900 and WFAC010 warnings.

Further diagnosis of view 15 rejects a quick threshold-only detector fix. A tight
proposal rerun recovers only tiny fragments; the existing recognizer mixes
neighboring columns in both the broad and narrower proposals and misses the
required literal passage. No production detector threshold, OCR model, or
translation behavior changed. Full live chapter coverage, caption balance,
color-fill seams, and these source-content losses remain open.

Follow-up diagnosis explains the remaining color seam: view 45's bright lower
interior connects to the neighboring passage through an open white neck. A
four-connected 138-step path from `(550,450)` to `(530,568)` stays at or above
250 in every color channel, crosses no dark outline, and remains outside the
current cover. The sampled gray component is not a complete text-container
boundary. A wider color threshold alone is therefore not a justified fix;
handling the shared area must preserve both passages and neighboring artwork.

One additional private OCR probe inverted luminance on view 15's existing
narrow crop. It still mixed neighboring columns and omitted the required
literal passage. The initial `一` is visible inside the crop, so its loss is
recognition failure rather than clipping. These diagnoses changed no production
code or published app binary; the `81954c3` checkpoint remains unchanged.

### Neutral bubble paper and remaining fit limits — 2026-09-28

Qualified closed bubbles now reconstruct neutral near-white paper as white.
Every sampled RGB channel must be at least 232, with at most eight levels
between channels. Sampling, flood connectivity, the coverage mask and artwork
qualification still use the original color. Footprint and gradient covers are
unchanged. This intentionally flattens faint gray shading; genuinely tinted
and darker bubbles retain their sampled fill.

The public renderer regression fails on the preceding binary and passes with
the change. All 14 standard cases pass, including pale tint, dark fill, gradient,
pending text, border and artwork controls. View 45 retains its complete local
23-DIP caption and identical placement, with the large gray/white seams removed.
Some pale edge flecks remain. All 124 checked outline pixels are preserved;
view 11 is byte-identical to the protected-floor reference.

The direct 16-view comparison against the `81954c3` combined renderer changes
no caption bounds, font, text, lines or fallback decisions. Its six strict
passes and ten existing failures remain unchanged. The private direct report is
`neutral-paper-comparison/versus-81954c3-combined.json` under the later-chapter
processing evidence. The runner's separate comparison against the older median
baseline contains earlier improvements and must not be attributed to this fix.

View 19's remaining long margin caption has a valid source cover. Exhaustive
vertical placement with the existing complete-word boundaries and full-height
line strips still cannot fit at 12 DIP. It fits at 11 DIP, below the readability
floor, so the floor and full translation are retained. This establishes a limit
of the current layout model, not of every possible typographic arrangement.
No model inference or source-text rewriting was used in these layout checks.

### Preserve neighboring text without discarding the bubble

View 45's right passage occupies one connected two-lobed bubble. Its qualified
cover touched 524 pixels of a separate lower heading, causing the entire cover
to be rejected. Closed bubble covers now exclude conflicting detected regions
that lie outside their own text region. A neighbor overlapping the target text
still rejects the cover; display-heading covers retain their previous guard.
One copied mask governs both painting and caption fitting. Exclusion scans use
the existing work budget and cancellation checks; frozen-view reuse is retained.

The public Thai regression fails before this change and passes afterward,
checking a real source stroke plus exact pending-text, outline and artwork
preservation. View 45's complete right passage moves from the margin at 18 DIP
to the bubble at 19 DIP across 11 lines. Every pixel in the pending lower
heading's detected region is preserved, as are the checked colored halo pixels
outside the target text. The known unrelated toolbar sanitation failure remains.

The final 16-view comparison introduces no lost captions, local-to-margin moves
or new strict failures. View 46's two complete captions increase from 24 to
25/27 DIP; a nearby small caption decreases from 15 to 14 DIP to respect the
neighbor exclusion. That one-DIP reduction is an accepted placement tradeoff.
Other reported changes are line wrapping and the margin rows moving upward
after a caption returns to its bubble. No translation is shortened.

All 14 standard renderer cases repeat exactly. Current-source repeat medians
are 0.23–0.96 ms, worst repeat 3.33 ms; first layouts are 74.41–511.75 ms.
These are isolated renderer measurements, not live FPS or translation latency.
The complete session lifecycle suite passes, including progressive captions,
navigation recovery, stale-result rejection and Stop. Release publish succeeds;
the existing NU1900 advisory-feed and test-build WFAC010 warnings remain.
Private evidence is in `.cache/replay/bubble-neighbor-final-results/` and
`.cache/replay/senmanga-acceptance/neighbor-final-comparison/`. Full live chapter
acceptance and the previously documented source-content losses remain open.

### Recover colored words on neutral bubble paper — 2026-09-28

The missing red words in view 45 were a recognition error: the detector crop
contained the whole passage, but luminance grayscale weakened the colored ink.
The shared Japanese recognition path now uses the darkest RGB channel when its
median brightness is at least 232 and the crop's median channels differ by at
most eight levels. Checking brightness jointly prevents separate colored pixels
from falsely implying white paper. Other crops retain their previous input.
This is a crop-level paper estimate,
not bubble segmentation; crop geometry, grouping, model weights and decoding
remain unchanged for both supported recognition backends.

The complete-processing replay first failed the intended source literal
`たとえどんなに攻略困難な相手でもね!`, then recovered it after the change. Its
actual Thai translation is complete and local at 24 DIP in bounds
`[351,456,191,204]`; the rendered result was visually inspected. All 13 detector
regions retain their bounds. Only the target's recognized text changes. A
separate heading's translation varies despite unchanged recognized text, so
this comparison does not establish deterministic translation. The full-view
check still fails on the existing unrelated toolbar caption; the targeted
passage check passes without changing the full-view assertions.

The prior bounded probe also recovered the same passage in view 46. Five colored
heading crops and the dark-bubble control retain their original preprocessing
path. All 54 saved chart crops produce identical grayscale pixels. On view 45's
13 crops, 31 warm preparation measurements increase the median from 0.62 to
10.17 ms: about 9.54 ms extra per newly recognized view on this machine. This
excludes model inference and is not a live frame-rate measurement. Known-region
reuse and the renderer are unchanged. Private source, RED/GREEN reports, timing
samples and runnable checks remain in `.cache/replay/45-colored-recognition/`;
the reproduction recipe is in `tests/replay/README.md`.

Review caught a colored-background counterexample before commit: independent
channel medians could classify cyan/magenta/yellow pixels as white, then collapse
their contrast. The final joint-brightness guard rejects it and retains the
original input. The complete-processing target passed again with that guard;
the timing above measures the final guarded implementation.

Before this OCR change, the refreshed `f1094d6` app was exercised through Start,
Senmanga scrolling and Stop. A settled view reported 16 translated blocks and
one styled heading; Stop restored the idle controls and terminated model
processes. Computer Use now operates the capture dropdown using screenshot-only
popup observations. Its screenshots exclude the caption layer, so this live
check establishes session behavior, not visual overlay acceptance or smoothness.
The chapter-wide acceptance goal and the other documented detection/recognition
losses remain open.

## 2026-09-28: actual live caption evidence and display-scale fixes

The opt-in procedure in `tests/replay/README.md` exports the accepted live WPF
canvas and its associated source frame. It does not rerender a replay or alter
capture exclusion. The source hash, assembly module ID, screen mapping, captions
and fonts are recorded. PNG encoding is diagnostic work and must be excluded
from performance measurements. A still cannot establish compositor visibility,
navigation smoothness or absence of flicker.

The actual Senmanga capture is 2286 by 1215 pixels at 144 DPI. Its colored
opponent passage is recognized completely and shown locally at 24 DIP. The
first export was fully clipped by maximized app controls and correctly fails
the artifact checker. A later scrolled view retains a recognition error and a
displayed-text mismatch; neither is hidden by the successful target check.

The matched fixed-text replay reproduces every original live caption's bounds,
font size and displayed text. It revealed two layout defects:

- The right connected bubble's initial search covered 1,688,850 pixels, above
  the existing one-million-pixel limit. Search padding now shrinks to fit the
  limit while preserving the detected region. Repeated scans of identical
  full-height strips are reused within one font-fitting attempt. The complete
  caption moves from an 18-DIP margin to 29 DIP inside both lobes, with 11 lines
  in `[1444,350,265,638]`. Flood limits and the 12-DIP reading floor are unchanged.
- The upper-left bubble's mask classified some black and red lettering as
  connected to the exterior. The existing independent source-footprint check
  qualifies those pixels. Combining that footprint with the closed bubble,
  before neighboring-text exclusions, removes the strong remaining lettering.
  The existing bubble reconstruction color is retained. The caption still uses
  27 DIP and the same six unevenly positioned lines; faint remnants and unused
  interior space remain. This is not seamless whole-bubble acceptance.

For the right-bubble fix alone, a paired three-case run using immutable baseline
and fixed binaries measured warm fresh-overlay layouts of 588.81/461.09 ms
versus 648.35/487.78 ms: an observed 27–60 ms increase (5.8–10.1%). Warm repeated
view medians were 4.63/4.20 ms versus 3.91/4.07 ms. Initialization and tiered JIT
still trend downward, so these are observations rather than a stable latency
estimate. They exclude the separate footprint-union change. Live completion
status can include prior progressive layout/cache work and is not comparable
to constructing a fresh overlay.

With the footprint repair included, the same three-case sequence measured
953.93/545.80/403.61 ms for fresh overlays and 5.16/4.30/4.00 ms repeated-view
medians. The warm fresh-overlay observations do not show extra delay versus
the earlier baseline sequence; run-order and JIT effects prevent attributing
that difference to the repair. No model inference was run during these timings.

Both new public renderer regressions were observed failing before their fixes
and passing afterward. All 14 standard cases pass, including unchanged outline,
exterior-artwork and pending-text checks. The actual upper-left capture also
checks all 12,151 annotated strong black/red source pixels on the cover-only
composite. Faint remaining pixels are outside that strong-ink assertion.

An 18-view baseline/candidate comparison preserves all source and translation
arrays and introduces no caption losses, new margins or new strict failures.
The 16 Senmanga views retain six strict passes and ten existing failures.
Comic Days and Tameshiyo retain their existing missing-caption failures at
regions 4 and 15 respectively. Senmanga view 32 region 3 moves from margin18
to local17 DIP, its remaining margin rows move up, and view 39 region 8 grows
from local15 to local18 DIP. These five placement changes are recorded in
`.cache/replay/senmanga-acceptance/live-union-final-comparison/comparison.json`.

Private evidence is under `.cache/live-qa/region0-search/` and
`.cache/replay/live-upper-cover/`. Original manga images and derivatives remain
local. The complete chapter still has documented detection and recognition
losses; no v0.2.0 release acceptance is claimed.

The combined Release publish and complete session lifecycle suite pass. The
rebuilt app's live visual check remains pending: after the tests, Computer Use
again showed terminal windows over Comet. Automatic approval review rejected
capturing that overlap, and the Computer Use skill prohibits operating the
terminals. The reader was asked to clear them; saved-view work continued.

### Newly enclosed gaps in the source cover — 2026-09-28

The footprint union can disconnect pale letter remnants from the exterior.
Those newly enclosed gaps were still absent from the cover and forced narrow,
offset caption lines. After a union actually adds pixels, the renderer now floods
uncovered pixels from all four edges of the original text rectangle and fills
only the holes that no longer reach an edge. The scan stays within that rectangle
and the existing contour bounds, charges the existing work budget, and checks
cancellation. Neighbor exclusions still run afterward. No flood-color threshold,
font floor, model or dependency changes.

On the matched 144-DPI capture, the repair fills 1,849 additional pixels. The
upper-left caption increases from 27 to 32 DIP and changes from six to five
complete lines; its cover remains `[695,283,267,409]`. The dark border at
`[940,554]`, warm artwork at `[1030,325]`, and gold sparkle at `[793,939]` remain
unchanged. The final lines are still offset, and faint remnants outside these
enclosed holes remain: this is an improvement, not seamless reading acceptance.

A fresh build of the previous implementation fails the new public cover probe
at `[277,190]`; the repair passes. The synthetic diagonal-notch control protects
independently drawn faint-border points and requires an off-detection source
stroke to be covered. An earlier row/column closure was rejected: it erased
286 additional border pixels in that same qualifying notch. The retained
algorithm adds no damage there; 67 pixels already changed by the prior footprint
path remain a documented limitation of that diagnostic.

All 189 captions survive the 18-view comparison against the previous combined
renderer, with no new margins or strict failures. Existing detection, recognition
and missing-caption failures remain. Four views change rendered pixels (32, 39,
43 and 46); only view 39 region 8 changes caption geometry, from width 61 to 75
pixels at the same 18 DIP. Their output images were inspected.

Two paired timing sequences, with order reversed for the second, keep repeated
view medians at 3.79–4.13 ms for the repair versus 3.22–5.33 ms before it.
First fresh-overlay samples are 932.72/937.10 ms versus 901.32/919.05 ms, an
observed 18–31 ms increase. Later fresh-overlay samples vary substantially:
385.14–577.22 ms versus 411.17–562.06 ms. These small samples do not establish a
stable speed difference or live scrolling performance. No model inference ran
during the measurements.

Private RED/GREEN, notch and actual-source evidence is in
`.cache/replay/upper-bubble-width-probe/supported-interior/`. The 18-view comparison
is in `.cache/replay/senmanga-acceptance/enclosed-repair-comparison/`; paired
timings are in `.cache/live-qa/region0-search/timing-*enclosed*.log`.

The final Release renderer suite passes all 14 cases, including the strengthened
notch control, and the complete session lifecycle suite passes. Fresh live visual
verification and full chapter acceptance remain pending.

### Centered paragraphs at the retained font size — 2026-09-28

The contour fitter stopped the font search as soon as it found complete text.
It never tried the existing ordinary paragraph widths at that successful font.
The renderer now retains the contour result while checking those widths, then
uses the existing placement score to choose an accepted paragraph. If none
qualifies, the contour result remains. Font search, color qualification, masks,
word segmentation, collision checks and work limits are unchanged.

The matched 144-DPI view now places the complete upper-left passage in four
centered lines at the same 32 DIP, instead of five offset lines. Caption bounds
change from `[695,327,267,320]` to `[721,357,214,260]`; source-cover bounds remain
`[695,283,267,409]`. All 13 captions pass the actual-source replay. Faint source
lettering remains in the separate lower-left passage; this change does not
repair its lettering-only cover.

A public synthetic narration box reproduces the first-line offset at 43 DIP
before the fix. The fixed renderer keeps both complete lines at 43 DIP, centers
their rendered glyphs within six pixels of the independently drawn box center,
and preserves every outline/exterior pixel. All 14 standard renderer cases pass,
including joined and offset bubbles. Two earlier synthetic preparations did not
isolate this behavior and are explicitly excluded from RED/GREEN evidence.

The comparison covers 44 saved views: 26 earlier Senmanga views, 16 later views,
Comic Days and Tameshiyo. All 409 captions remain; there are no new margins,
caption losses or strict failures. The 28 passes and 16 existing failures are
unchanged. Every caption retains its font size except view 46 region 2, which
grows from 14 to 15 DIP as its neighbor's placement frees space. Some narrow
bubbles use more centered lines at the same font. Views 02, 25, 40 and 46 and the
matched live-source result were visually inspected. Earlier view 28 lacks a
saved complete-processing result and is not fabricated or counted.

Two paired timing sequences, with the order reversed, used the same 13-region
view and no model inference. Repeated-view medians are 3.28–4.79 ms after the
change versus 3.23–4.28 ms before it. First fresh-overlay samples are
945.28/914.87 ms versus 950.82/873.86 ms. The later fresh-overlay samples are
587.40/473.52 and 522.07/460.35 ms, compared with 487.83/436.82 and
474.65/375.34 ms: approximately 35–100 ms additional work in those samples.
These small, order-sensitive samples establish neither a stable latency estimate
nor live scrolling cadence. The extra work occurs only at the first successful
contour font; repeated captures continue to reuse the accepted layout.

Private evidence: `.cache/replay/upper-bubble-line-placement/` contains the
public RED/GREEN and immutable candidate; `.cache/replay/centered-layout-comparison/`
contains all 44 comparisons, the actual-source replay and paired timing logs.
Source images and derivatives remain local. Full-chapter and live visual
acceptance remain open. The complete session lifecycle suite also passes,
including navigation invalidation, progressive captions and Stop cleanup.

### Tilted-card recognition diagnostic — 2026-09-28

One six-crop batch uses the pinned `kha-white/manga-ocr-base` revision
`aa6573bd10b0d446cbf622e29c3e084914df9741` through the existing CUDA FP16
`OnnxMangaRecognizer`. The original weak-box crop and a wider axis-aligned crop
misread the card; one crop rectified from three observed corners and an explicitly
inferred fourth corner reads the required `不適性` exactly. The ordinary control
also reads correctly. Hair and blank controls generate invented text, so nonempty
recognition cannot qualify weak detections. This isolates useful crop/geometry
information, not rotation alone or a production recovery path.

Model construction took 2.568 s and the six-crop batch 0.577 s. Peak child working
set was about 814 MiB; minimum free physical memory was 608 MiB and available
commit 3.72 GiB. These are one monitored diagnostic's measurements. The owned
child exited successfully, with no CPU fallback or production change.

One automatic outline candidate using the existing Otsu mask and OpenCV contour
operations finds no bounded card outline. Its border connects to a panel-sized
component; the current block head supplies no angle and saved DBNet polygons
also miss the target. Automatic association of the partial card edges remains
unresolved. No detector threshold, retry or recognizer model was changed.
Evidence is private under `.cache/replay/08-card-recovery/`.

### Recovering a distant bubble boundary — 2026-09-28

The lower-left passage's initial search ended inside its connected balloon. The
fill reached that artificial boundary and fell back to a lettering-only cover,
leaving 506 faint fringe pixels visible. The renderer now permits one expansion
along the escaped axis, after the existing alternate-seed attempt. It requires
an independently qualified source-text footprint, stays inside the captured view
and the existing one-million-pixel search limit, and charges each attempt to the
unchanged shared flood budget. Reaching the actual capture edge still rejects
the cover. The existing footprint is computed once and reused for fallback and
union with a successful bubble cover.

The footprint requirement follows a rejected candidate: unrestricted expansion
covered halftone dots in view 19, a star in view 14 and classroom-board details in
views 16 and 17. A public halftone regression reproduces that damage before the
guard and preserves its independent exterior-dot probe afterward. No fill
tolerance or artwork threshold was relaxed.

The subsequent comparison caught a second rejected candidate in Tameshiyo: its
qualified source footprint did not prevent expansion over a map. An isolated
map component was 86 by 98 pixels and wholly outside the detected text, but the
existing artwork check compared it with the whole panel and required a fifth
of all panel ink. The shared component check now also rejects substantial
disconnected strokes outside the source using its existing half-source width
and height limits. The previous rule for source-intersecting components remains.
A thin-diagram public regression reproduces the loss while its source-cover and
complete-caption assertions pass. This remains a coarse safeguard: unusually
large neighboring lettering can force footprint fallback, and bounding-box
overlap does not identify arbitrary diagrams.
The final Tameshiyo map rectangle matches the pre-expansion baseline exactly:
all 1,145 previously concealed source strokes are restored. Its existing
region-15 missing-caption assertion remains a failure.

Separate passages sharing a connected cover retain placement space on their own
side of neighboring source regions. Painting still uses the qualified mask with
the existing neighbor exclusions. The contour fitter rejects occupied candidate
rectangles before scanning pixels and uses the existing word wrapper to skip
line counts that cannot fit even at the full available width. This avoids the
shared layout-budget failure without increasing work limits.

The exact 13-region, 144-DPI source replay passes: the lower caption grows from
24 to 34 DIP, the upper retains 32 DIP, and the right caption grows from 29 to
30 DIP. All 506 former fringe pixels are verified white in the source cover
before foreground captions draw. The complete output hash starts `CB7619663B4C`.
The lower caption remains associated with its own passage. Its top line still
uses an offset safe strip in the connecting neck; this is not final typography
acceptance.

Public distant-boundary and halftone regressions have recorded RED/GREEN results;
the open-corridor, pending-passage, outline and exterior controls pass alongside
all 14 standard renderer cases. The shared-passage placement check uses the
exact private source and fixed translations. Two synthetic approximations were
discarded: one did not reproduce the association fault, and the other's declared
source crossed its drawn outline. Neither is counted as a passing regression.

Private evidence is under `.cache/replay/escaped-axis-gated-final*`,
`.cache/replay/live-lower-cover/` and
`.cache/replay/escaped-axis-footprint-check/`. Full chapter coverage and live
reading acceptance remain open.

The final guarded build is in `.cache/replay/map-guard-final-bin/`; its public
RED/GREEN, actual-source and map checks use the same prefix. The final 44-view
comparison retains all 409 captions, with 28 strict passes and the same 16
existing failures. There are no new margins or caption losses. Independent
artwork probes across the five affected views pass. Only views 45 and 46 change
pixels from the saved checkpoint: lower-left text grows 24 to 26 DIP in view 45;
view 46's lower-left text changes 25 to 24 DIP with improved first-line grouping
and separation from its neighbor, while the right passage grows 27 to 29 DIP.
That one-DIP reduction is the measured readability tradeoff. The prior pale
remnants and unresolved title text in those lower-resolution views remain.

Final ABBA timing uses the unchanged 13-region replay without inference. Repeated
view medians are 3.50–4.99 ms versus 3.35–6.13 ms before the change. First fresh
overlay samples are 1,044.88/1,024.68 ms versus 961.72/905.91 ms, an observed
83–119 ms increase. Later fresh samples are 718.99/464.69 and 661.61/552.76 ms
versus 608.58/444.28 and 526.47/498.62 ms: 20–135 ms more in these samples.
These small, order-sensitive measurements indicate extra first-layout work,
with retained fast layout reuse; they do not establish live scrolling cadence
or end-to-end translation latency. Exact logs and binary hashes are in
`.cache/replay/map-guard-final-comparison/`.
The complete session lifecycle suite passes, including progressive captions,
navigation invalidation, changed-view restoration, cancellation and Stop cleanup.

### Live confirmation of the expanded bubble cover — 2026-09-28

The published `6286723` build started a Japanese-to-Thai window-capture session
against Comet. Its accepted WPF exports record version
`0.2.0+6286723a64776da32d9e7b7739dad02bd2bd3172` and module ID
`9a13b731-08f1-4e4b-91ab-c27737174cbe`, at 144 DPI. Private evidence:

- `20260928-005002932-23775f41`: the lower-left passage is recognized completely,
  has a complete local 36-DIP caption and a solid source cover. Its final line
  still shifts left; complete text is not sufficient typography acceptance.
- `20260928-005259939-5259daec`: the matched source confirms a changed view after
  an upward Comet scroll. The fully visible top oval and upper-left passage have
  complete local captions at 26 and 33 DIP. The live-evidence checker passes
  both exact recognized passages and their caption associations.
- `20260928-005121764-f1248816` was exported before the scroll; it is not
  post-navigation evidence. Diagnostic snapshots can consume their request
  marker before a subsequent UI action.

The native Stop button returned the app to **Translation stopped**, with Start
enabled and Stop disabled; a second accessibility observation confirmed that
state. The app remains open and idle. Automated lifecycle checks separately
cover rejection of late session results.

The right passage still loses words during recognition, and two small bottom
title strips have no detected regions. Cropped passages are not counted as
full-bubble acceptance cases. Screen-capture exclusion hides the live caption
window from native screenshots; matched exports establish accepted WPF stills,
not compositor smoothness, frame cadence or absence of flicker. Export encoding
is diagnostic work and is excluded from performance measurements. Full-chapter
acceptance remains open.

### Aligning complete bubble paragraphs without shrinking — 2026-09-28

The fresh live lower-left caption exposed an avoidable horizontal stagger: each
line was centered independently in its widest safe strip. The fitter now shares
one center when every occupied line can use it within those same strips. If the
intervals do not intersect, the existing contour placement remains. This adds one
bounded pass over the selected lines and reuses their measured widths. It changes
no font size, line breaks, source cover, caption bounds or work limits.

The exact 17-region replay retains the live source, translations, 144-DPI geometry
and lower caption's 36-DIP font. Its independently measured visible line-center
spread improves from 23.5 to 3 pixels; the public-output check fails before and
passes afterward at a 10-pixel tolerance. The live baseline has the same caption
geometry/text but minor raster differences, so pixel-identical live reproduction
is not claimed. The first and last lines remain close to the page edge, intact.
`tests/replay/check-caption-alignment.py` retains the runnable assertion; its
black-caption/uniform-row limitations are documented in the replay README.

All 14 standard renderer cases and the complete session lifecycle suite pass.
The 44-view comparison retains all 409 captions, with identical caption records,
no new margins and the same 28 strict passes / 16 existing failures. Twelve images
change caption pixels; the other 32 are byte-identical. Private RED/GREEN evidence
is under `.cache/replay/latest-lower-alignment/`; corpus results and timing logs
are under `.cache/replay/shared-line-center-comparison/`.
Visual review of all twelve changed views finds no new glyph clipping or artwork
collisions. Pixel changes stay inside caption bounds, and cover records remain
identical. The private review summary and paired crops are in that folder's
`review/` directory.

Serial ABBA measurements on the unchanged 13-region timing replay give repeated
layout medians of 3.23–4.75 ms, versus 3.18–4.81 ms before. Fresh-layout samples
overlap substantially and do not establish a reliable speed change. These are
renderer measurements without inference, not live frame cadence. No new model
work or image search was added. Existing source-recognition omissions and full
chapter acceptance remain open.

### Recovering words in a joined right passage — 2026-09-28

Fresh complete processing of live source `20260928-005002932-23775f41` reproduced
the missing `使えるものは`. Those characters were inside the detected region and
OCR crop. The bubble neck's border split a wide whitespace separator into two
shorter white runs, so both passages reached recognition as one tall crop.

The existing crop helper now also accepts two sufficiently wide white runs
interrupted by a shorter band whose ink components touch a crop edge and stay
narrower than either white run. This path runs only when the original separator
search fails. The cut lies on an actually white row; full source width, all
source pixels and the existing limit of two crops are retained. No detector
threshold, model or region geometry changes.

The complete-processing targeted check goes RED to GREEN: every substantive
source character is recognized, and the complete returned Thai fits locally at
28 DIP, versus 27 DIP for the earlier incomplete recognition. The lower-left
36-DIP and upper-left 26-DIP captions remain local with their checked source
coverage intact. Only the right region's recognized text changes among all 17
regions. An unrelated browser control's translation varies between runs despite
unchanged recognition. Translation accuracy is a separate remaining limitation;
complete returned text does not prove preservation of every source meaning.

The original strict manifest remains a failure because its full-width `！`
differs from the recognizer's ASCII `!`. The retained public-output assertion
`tests/replay/check-passage-caption.py` records that outcome and permits only
explicitly listed punctuation differences; it cannot ignore missing words.
Private inputs, RED/GREEN reports and source hashes are under
`.cache/live-qa/joined-right-crops/`.

CPU comparison of 448 saved regions across 44 historical reader views and two
live views leaves 445 crop outputs byte-identical. The three changed regions are
this right passage at two full-view scales and one viewport-clipped view.
An actual model comparison preserves the already-complete lower-resolution
passage. The clipped passage remains incomplete; it is not a full-passage pass.
Comic Days, Tameshiyo, prior joined bubbles and tall punctuation controls retain
their existing crop inputs.

One warmed CUDA FP16 process measured real detection plus progressive recognition
in ABBA order, without translation or cached recognized text. Before samples are
645.6/691.3 ms; after samples are 721.2/690.4 ms: an observed median increase of
37.4 ms on this 17-region view. These few samples do not establish a general
latency guarantee. The existing dmMaze block detector and pinned MangaOCR FP16
encoder/decoder graphs remain in use; hashes and provider details are recorded
in `recognition-benchmark.json`. There is no new model or startup dependency.

### Source coverage audit and the unprocessed view — 2026-09-28

The 44-view comparison contains 42 Senmanga views and two other readers; 14 of
those Senmanga fixtures have no intended-passage assertions. Its retained-caption
count is a renderer regression measure, not a complete-source coverage score.
The audit distinguishes punctuation, grouping and browser-control failures from
real manga omissions. Angled narration in view 15, small labels in view 08,
promotional title strips in view 46 and color-headline recognition remain open.
Views 20/26 retain geometry assertions, and view 37 still has a fully visible
thought in the margin. Private source evidence is indexed under
`.cache/replay/coverage-audit/`.

Correction to the earlier view-28 limitation: its source image exists, but had
not been processed. A fresh complete-processing run now yields ten captions,
including all five main manga passages locally with no observed source remnants
or border damage. Two annotated passages match exactly; the forgiveness passage
has an extra recognized `の` before `聞`, so the strict replay still fails. Its
long returned Thai uses 13 DIP and remains a readability review item; other main
captions use 17–35 DIP. This supplemental view does not change the original
44-view regression counts or establish full chapter acceptance. Results are in
`.cache/replay/senmanga-acceptance/processing-28-current/`.

### Captions at a cropped panel boundary — 2026-09-28

View 26 reproduced a real overflow: 522 changed pixels, including 408 new dark
pixels, extended into the gutter below a bubble ending at row 521. Closed-bubble
qualification failed, and the fallback accepted the gutter as plain paper.
The new public-renderer regression first failed with 606 changed gutter pixels.

The bounded repair requires independently qualified plain lettering, two dark
contours ending together beyond the source text, eight rows of matching paper,
and an opposing straight panel rule. An inferred boundary closes the existing
flood for qualification only; no boundary line is painted. Existing source-cover,
artwork, word-break and font-floor checks remain in use. This does not recover
arbitrary open or textured bubbles.

The synthetic regression and all 14 standard cases pass. In the original view,
the complete caption now uses four local lines at 17 DIP, replacing five lines
at 19 DIP that overflowed. The gutter remains pixel-identical to the source.
The historical rectangle assertion still fails: its left edge is 932, while the
qualified interior begins at 930. Its annotation remains unchanged; this is not
a claim that the original strict fixture passes.

The 44-view comparison retains all 409 captions, with no new margin captions or
failure signatures. Forty-three rendered views are pixel-identical; only view
26 changes. Its top/right panel rules and dark left stroke remain unchanged;
11 pale left-edge pixels (243–254) become white during paper normalization.
The 16 historical strict failures remain recorded. This comparison measures
rendering of fixed supplied regions, not detection or recognition completeness.

ABBA timing used two fresh-process samples per variant and nine repeated renders
per sample. Before → after first-layout samples (ms): view 26, 941.69/906.36 →
960.18/1037.83; Comic Days, 2063.61/2110.78 → 2142.21/2097.37; Tameshiyo,
2558.04/2470.40 → 2272.17/2303.85. The observed view-26 increase averages 75 ms.
Repeated-view medians remain 1.85–3.67 ms for the candidate (baseline 1.88–4.03
ms); candidate worst repeats are at most 7.39 ms. Fresh layout includes JIT and
environment variation, so these small samples establish neither a general
speedup nor a precise slowdown. Capture, OCR, translation and live compositor
motion are outside the timer. Logs and immutable binary hashes are retained in
`.cache/replay/panel-cropped-timing/`.

Separate audits found no safe larger-font repair for saved view 28 and no safe
word-preserving local placement for saved view 37. Those 1524×810 tool images
are smaller than the current 2286×1215 application captures; their metadata is
not proof of the same live DPI or minimum-font outcome. View 20's rectangle
failure has no changed pixels outside its annotated container. Private evidence
is under `.cache/replay/panel-cropped-*`, `coverage-audit`, `view28-fit-audit`,
and `view37-fit-audit`. Fresh live validation remains pending because automatic
approval review blocks screenshots of the capture-excluded controls; no live
smoothness or full-chapter acceptance follows from these saved-view checks.

### Keeping a Thai question word together — 2026-09-28

The grade-reaction bubble split `เหรอ` between caption lines. The public renderer
regression reproduced this at 20 DIP in a synthetic bubble. Both the installed
ICU word and line iterators allow this contextual split. Blanket resegmentation
of adjacent tokens was rejected: it also joined unrelated fragments. ICU's
[boundary-analysis documentation](https://unicode-org.github.io/icu/userguide/boundaryanalysis/)
describes its dictionary support; dictionary output is not a guarantee of
correct word boundaries in every context.

The shared segmentation path now suppresses only existing boundaries inside
this exact particle, with grapheme checks at both ends. It changes no translated
characters or surrounding boundaries. This is a one-word lexical protection,
not a general Thai segmentation repair or a new dictionary/model dependency.

The public regression passes without reducing its 20-DIP font, and all 14
standard cases pass. Across 44 saved views, all 409 captions remain, with no
new margins or strict failure signatures. Forty-two rendered images are
pixel-identical. View 18 keeps 21 DIP with complete words on three lines.
Tradeoff: view 05 changes from five lines at 15 DIP to four lines at 14 DIP
to retain the same word intact; its caption remains local. Other fonts and
source covers are unchanged.

Four ABBA runs of view 18 measured baseline repeated medians of 2.85/2.58 ms
and candidate medians of 2.93/2.30 ms; worst repeats were at most 5.26 ms.
First layouts were 1008.41/974.05 ms versus 1010.65/956.66 ms. These few samples
show no resolved timing regression, not a general speedup or live-motion result.
Exact logs and binary hashes remain in `.cache/replay/thai-word-timing/`;
RED/GREEN output and the comparison are under `.cache/replay/thai-word-*`.

### Additional source coverage and rejected OCR probes — 2026-09-28

All 14 previously unannotated Senmanga views now have independent source-reading
inventories in `.cache/replay/coverage-audit/unannotated-*`. The fixtures'
intended-passage assertions are unchanged. This closes a manual inventory gap,
not chapter acceptance: view 15 still lacks a complete angled thought; view 08
has missing illustrated labels, and views 16/17 have missing board/display
headings. Cropped text, silence, incidental effects and uncertain lettering are
recorded separately. Several margin placements and translation meaning errors
also remain; correct source recognition does not establish translation fidelity.

A nine-crop run of the existing CUDA FP16 recognizer rejected green-channel
normalization for the colored title and normal/inverted automatic-column inputs
for the angled thought. The positive control stayed exact; inserted-character
and faint-mark failures reproduced. No OCR production change was adopted.
Private inputs, code hashes and outputs are in
`.cache/replay/coverage-recognition-batch/`.

Live export `20260928-021944868-0f5b5bef` is invalid reader evidence: the selector
kept a terminal as its target. That session was closed. A subsequent screenshot
attempt was rejected by automatic approval review because capture-excluded
controls expose other desktop windows; manual Comet selection is pending.
No current live-navigation or full-chapter pass is claimed.

### Native capture recovered and a rejected masking trial — 2026-09-28

Computer Use successfully selected the Senmanga Comet window and started the
published `83f3d62` build. The window picker exposed incorrect off-screen
accessibility coordinates for its last item; selecting the visible popup row
resolved that attempt. Maximizing the controls made Start accessible, and
Translumo was minimized after startup.

Accepted live export `20260928-030214714-995552f8` contains the actual Comet
source and WPF caption layer at 2286×1215 and 144 DPI. Its assembly version and
source hash are recorded. The main left and right bubble passages render
locally at 28–33 DIP. This is a still-image result, not a scrolling-cadence or
whole-chapter pass. The checker exposes a real discrepancy: a punctuation-only
returned translation becomes a failure message. The right passage also leaves
a small original exclamation dot just beyond its detected text rectangle.
Browser controls are included by window capture; fullscreen reading was then
selected to remove that distraction from subsequent checks.

Separately, the remaining saved-view margins were audited for missing usable
space. Several passages cross hair, scene lines or halftone artwork and fail
source-cover qualification before font fitting. A bounded trial reused measured
row backgrounds after strict bubble qualification failed. View 16's complete
narration moved from a margin to local 14-DIP text while retaining the inspected
artwork, but view 22 acquired gray bands and original-letter remnants. The trial
was rejected and its production changes removed. Passing the 14 standard
renderer cases did not override this real-view regression.

Private evidence remains under `.cache/replay/view16-layout-audit/`,
`.cache/replay/view08-margin-audit/`, and `.cache/replay/coverage-audit/`.
No source image or transcript is published. Broader reconstruction of lettering
over artwork, the remaining source-text misses and full live reading acceptance
remain open.

### Preserve punctuation in Thai captions — 2026-09-28

The shared Thai-caption filter classified the entire Japanese Unicode range as
untranslated text. It removed middle dots from the returned `...・・・` and
replaced the remaining punctuation with a failure message. The range predicate
now exempts Unicode punctuation. Actual untranslated Japanese still produces
the existing failure status; mixed Thai/Japanese filtering is unchanged.

The public renderer regression observed RED before the change and GREEN after
it, including four punctuation/status controls. All 14 standard cases passed.
The replay reporter now identifies association badges by their actual UID,
matching the live exporter, so changed caption text cannot masquerade as a badge.

A static scan selected three affected saved views. Their punctuation captions
are corrected, while unrelated existing text-completeness failures remain
reported. The exact 144-DPI native source also passes fixed-result replay after
the fix: only the affected caption changes, and the other 13 captions and all
source covers stay identical. The final predicate evaluation-order cleanup was
compiled and checked on those four views. No timing improvement is claimed.
Evidence is retained in `.cache/replay/punctuation-evidence/`.

Native Stop on the published baseline succeeded, and a second observation
confirmed idle controls. The lower-left bubble's first line still sits roughly
50 physical pixels left of the remaining lines despite complete 33-DIP text.
An independent mask comparison indicates that fitting ignores a small area
already painted white by its ready neighbor. Any repair must also handle that
neighbor becoming ready progressively, preserve pending source text and avoid
stale cached placement. This remains follow-up work, alongside the neighboring
heading exclusion that leaves the right bubble's exclamation dot visible.

### Using ready neighboring bubble covers for fitting — 2026-09-28

The lower-left color-page caption could not use a narrow strip of paper already
painted white by the upper bubble's source cover. Fitting now checks the actual
masks of overlapping, ready plain-white covers. It retains the passage's own
placement area, source/caption blockers, pending-text exclusions and work limits.
Source-cover painting is unchanged. Different-colored covers are not combined.

Caption reuse records these neighboring cover dependencies. When a later passage
becomes ready, affected earlier captions are reconsidered; unrelated earlier
captions retain their cache. A valid but staggered joined-bubble fit can also try
the two vertical edges of its existing area at the same font. The original fit
remains the fallback. The alternate positions are checked only after a valid
centered-position fit, avoiding a larger search at every rejected font size.

The actual 144-DPI captured view reproduced RED through the public renderer:
the complete local caption used 33 DIP with a 50-pixel spread between visible
line centers. The final result uses 36 DIP, four complete lines and a 3-pixel
spread. Its top moves from 750 to 761 physical pixels. A same-frame progressive
check preserves every source pixel in the pending upper passage, matches a
fresh all-ready render after completion, and repeats with identical metadata and
pixels. An intermediate trial merely enlarged the text while retaining uneven
lines; another found a smaller aligned fit. Neither trial was selected.

All 14 standard renderer cases pass, including their repeated-layout performance
checks. The target capture's repeated-layout median was 4.19 ms (worst 7.86 ms)
in one run. This timer excludes capture, recognition, translation and compositor
presentation. Private fixtures, intermediate failures and final diagnostics are
under `.cache/replay/neighbor-cover/`. Live reading acceptance and the separate
right-bubble punctuation-cover defect remain open.

A fresh baseline/candidate comparison retains all 420 reported captions across
44 saved views: 42 outputs are pixel-identical, with the same 28 passes and 16
existing strict failures. The other two changes were inspected against source
artwork. View 05 retains 17 DIP but sits 23 pixels lower, leaving eight clear
rows above the panel line. View 45 grows from 26 to 27 DIP; its complete text
now wraps the compound `คู่สนทนา` across two lines, an editorial limitation.
The native upper caption also grows from 32 to 33 DIP. Cover metadata and the
independently selected outline, ribbon and gold-art pixels remain unchanged.

Two interleaved runs per build measured repeated-layout medians of 4.16–4.35 ms
before and 4.38–4.54 ms after. First-layout samples were 1.197–1.209 seconds
before and 1.197–1.283 seconds after. These few process-local samples show a
small repeated-layout cost and variable initial cost, not a latency guarantee.
Temporarily removing only the cache dependency check made the progressive
regression fail on differing completed geometry; restoring it passes. The
temporary mutation and failed output remain private diagnostic evidence.

#### Live confirmation and next defect

Published build `0.2.0+d5f7bd111e03231aff9336902ea1b0307888b0b2` was opened
through Computer Use, targeted at fullscreen Comet, started and scrolled. Its
accepted generation 9 snapshot is `20260928-035344593-96c9e503`, 3840×2160 at
144 DPI. All nine returned translations have captions; the two independently
read left-bubble source literals pass the live evidence checker. The lower
caption is local at 39 DIP. Native Stop reports `Translation stopped.`, with
Start enabled and Stop disabled; the updated app remains open and idle.

The new view also exposes an unfinished upper-bubble cover: pale source-text
remnants remain above a 25-DIP caption with leading empty lines. Replaying this
exact source and translations on `690e60d` and `d5f7bd1` confirms the defect
predates this change. Only the lower caption changes, from 34 to 39 DIP; every
cover record and the inspected upper remnant crop are identical. The small
bottom title still uses a margin, and the right passage has a recognition loss.
These are follow-up defects, not passing full-page acceptance. This live still
and successful navigation/Stop do not measure compositor smoothness or flicker.

### Sampled shading inside white bubbles — 2026-09-28

The upper bubble in accepted snapshot `20260928-035344593-96c9e503` had a
qualified source-text footprint. Its strong black and red letters were covered,
but pale letter fringes and gray paper remained connected to the uncovered
exterior. The flood accepted fewer shades than the samples supporting its seed.

For independently qualified Plain lettering on near-white paper, the flood now
also admits darker shades already present among those supporting samples. The
maximum extension is four channel levels beyond the previous darker limit.
Uniformly sampled bubbles keep that limit. A narrow local ridge check preserves
faint outlines between brighter paper on either side. Existing flood, area,
component, neighbor and work-budget guards remain in force; no model or extra
flood pass was added. This is a bounded thin-outline heuristic, not general
contour segmentation.

Public renderer RED/GREEN checks cover variable paper and source lettering,
complete local captions, and exact outline/exterior preservation. A first
candidate failed when a faint outline led to an enclosed exterior floor; that
failure is retained. The revised guard passes both equal and unequal exterior
paper shades. All 14 standard cases pass, including their nested controls and
repeated-view timing checks.

On the exact native source and fixed translations, the upper caption grows
from 25 to 31 DIP with all five rows occupied. Both independently selected
source-letter probes receive white coverage. All 563 selected outline, gold
and ribbon pixels remain unchanged. The lower caption stays at 39 DIP.
Private evidence, rejected trials and raw logs are in
`.cache/replay/live-upper-cover/`; publisher images remain local.

The final 44-view comparison retains all 420 caption records, with no new
margin captions or strict failures. The same 16 existing failures remain.
Forty-one images are identical; cover pixels change in views 16, 32 and 46.
Visual review finds 24 changed pixels in total: 18 pale inner-rim pixels in
view 16, five bubble/hair-stroke fringe pixels in view 32, and one website
dropdown corner in view 46. Dark line cores remain intact; pixel-perfect
preservation of every antialiased fringe is not claimed. This small tradeoff
is retained explicitly in the private comparison audit.
Repeated native-view samples measured 8.96–10.06 ms for the candidate and
10.15 ms for the baseline; first layouts measured 1.274–1.287 seconds and
1.300 seconds respectively. These few process-local observations do not
establish a speed improvement or compositor smoothness.

The bubble is **not yet seamless**. A gray portrait patch above the detected
lettering still remains. A separate private public-renderer check at physical
pixel `[1600,730]` fails on the final build. Lowering the paper threshold further
was rejected because its flood crossed the open page edge into the browser
background. Full paper reconstruction and complete chapter acceptance remain open.

#### Fresh live input and remaining lower fallback

Published `0.2.0+fe8a93aaf37d22b25f01ec21e89a0c4281921d92` starts normally
against fullscreen Comet and exports accepted generation 2 in
`20260928-043216909-09048ff5`. The source is 3840×2159, the desktop layer is
3840×2160, and both use 144 DPI. The artifact checker passes both independently
read left passages and their complete returned captions. Native Stop reports
`Translation stopped.` with Start enabled and Stop disabled. The app remains
open and idle. This check does not establish scrolling cadence or flicker.

The fresh detector output differs slightly from the earlier capture. The upper
caption is local at 37 DIP; the lower opponent passage is an 18-DIP margin caption
and has no source cover. Replaying this exact new input on both the prior `d5f7bd1`
renderer and the candidate produces identical images and caption records. Thus
neither the larger upper caption nor the lower fallback is attributed to this
change. The lower source rectangle changes from `[1363,1115,184,241]` to
`[1362,1115,184,244]`; this input sensitivity needs diagnosis. Right-passage
recognition loss, a hallucinated symbol passage and missed small titles also
remain. This is not whole-view acceptance.

### Source-letter fringes beside sampled paper — 2026-09-28

The lower fallback in `20260928-043216909-09048ff5` was caused by a one-pixel
detector shift beside an antialiased Japanese letter. The surrounding source
pixels are identical to the earlier successful capture. One six-pixel sample
row includes the letter fringe, fails the existing smooth-paper check, and
removes the qualified footprint needed for the existing bubble-boundary search.

Keep the original samples first. Only after a smoothness failure, retry once
without the immediately adjacent pixel, retaining at least two samples per
side. Mean-error, smoothness, component and work-budget limits stay unchanged.
Interpolation uses the retained sample centers. No model or extra flood pass
is added. Unconditionally dropping the adjacent pixel was rejected: it made a
previously valid passage in view 22 fall back to the margin.

At the approved public renderer boundary, a portable source-fringe regression
fails before this change and passes afterward. It checks complete local text,
white source-letter coverage, pending passages and exact outline/exterior
preservation at two source positions one pixel apart. The exact native-source
replay also changes from failing local placement to a complete 39-DIP lower
caption. An independently selected black source pixel at `[1543,1230]` becomes
white on the cover layer. The neighboring upper caption trades 37 for 30 DIP;
all its text remains present. Fourteen selected artwork groups contain no
newly concealed previously visible pixels. Historical gray-cap and small gold
sparkle damage remain; this is not complete bubble reconstruction.

All 14 standard renderer cases and the color-cover suite pass. The 44-view
comparison retains all 420 caption records, no new margins and the same 16
existing strict failures. Forty-three images are pixel-identical. The remaining
901 changed pixels cover a Tameshiyo bookmark label in the browser toolbar;
no manga pixels change in that saved corpus. The distinct fresh native-source
regression above is checked separately. Private sources, failed trials and
audits remain under `.cache/replay/lower-fringe/`.

On the same fullscreen source, sampled repeated-layout medians were 9.25 ms
before and 9.53–10.95 ms after; first layouts were 1.116 seconds before and
1.208–1.269 seconds after. These few observations include the recovered local
paragraph and do not establish a stable cost or compositor smoothness.
The recovered lower caption still fails its existing visual alignment check:
line centers span 24.5 pixels against a 20-pixel limit. That failure, the upper
gray patch, detection/recognition losses and whole-chapter acceptance stay open.
Fresh published-build confirmation follows separately.

#### Alignment within the existing safe space

The recovered lower passage's first line still sat right of the other three.
The contour fitter left each row at its strip midpoint when there was no shared
legal center. It also retained the first valid staggered vertical candidate,
even though it had already measured a better candidate lower in the bubble.

Project each occupied row toward a common target while clamping it to its
existing safe interval. Of the already-tried vertical candidates, retain the
one with the smallest unavoidable center spread. Font, word measurement,
search limits and cover masks are unchanged. This adds at most 16 scalar clamps
per valid candidate, with no extra image search or model work.

The approved public pixel check is RED at 24.5 pixels of line-center spread,
with a 20-pixel limit and a required 39-DIP font. Projection alone reaches 21
pixels and remains RED. Choosing the better existing anchor reaches 5 pixels:
all four rows and the complete translation remain, at 39 DIP, 15 pixels lower.
The extra space lets the upper caption grow from 30 to 33 DIP, with its complete
text retained. Independent source-letter cover
checks and all 14 standard renderer cases pass. Private regression commands are
documented in `tests/replay/README.md`; sources remain local.

The 44-view comparison retains all 420 caption records and the same 16 existing
strict failures, with no new margin captions. Twenty-three rendered images are
identical; 21 contain changes to row placement. Visual audit is recorded with
the private comparison: all 27 changed captions were inspected, cover records
are identical, and all 138,451 changed pixels stay inside caption rectangles.
No new outline collision or artwork concealment was found. A diagnostic that
excludes stationary resampled outlines reports reduced moving-glyph center
spread in each of those captions; this is separate from the native regression's
public pixel assertion. The separate synthetic offset-bubble case still has
an empty row and large contour-imposed stagger; this change does not promise
centered lines where the current safe area cannot accommodate them.

The actual-source candidate samples measured 1.235 seconds for its first layout
and 8.50 ms repeated median (13.15 ms worst), overlapping the earlier samples'
variation. These are renderer observations, not live navigation measurements.
Build `207557a` was pushed, published and reopened before this alignment work.
Comet's requested chapter was verified using accessibility and a reader capture,
but automatic approval review blocked further app screenshots because its
capture-excluded window had exposed underlying terminals. Accessibility-only
input did not move focus; a user clearance request remains pending. Neither
change has a fresh accepted live caption export yet. The gray cap, recognition
losses and complete-chapter acceptance remain open.

#### Recovering gray paper above the detected lettering

The upper bubble in live source `20260928-043216909-09048ff5` retained a gray
patch above its detected text. Its paper touched the antialiased outline, so
the existing complement flood classified that paper as connected to the outside.
Increasing the global brightness tolerance also admitted browser background
through an open page edge and was rejected.

Recover bounded light-neutral paper components beside an already qualified
white interior. Preserve a two-pixel neighborhood of dark or locally darker
outline pixels. Components reaching the search edge, touching unsupported
color, or exceeding the existing area limit are rejected. Tiny components
outside detected text remain visible because they can be artwork fringes.
The original complement, ink-density and non-text-component checks validate
the resulting cover before it is returned; neighboring passages are still
excluded by the caller. Search limits and models are unchanged. Cached border
classification avoids repeating the same neighborhood calculation.

The portable public renderer regression is RED before the change and GREEN
afterward. It requires white paper at five source probes, complete local text,
and exact preservation of the outline, gray exterior artwork and pending text.
The matched native-source manifest retains all nine regions, their order,
recognized text, translations and 144-DPI capture. Fifteen independently
annotated paper probes are white before drawing captions. All 1,241 annotated
upper-outline pixels, 133 previously preserved lower-outline pixels, four
explicit lower-outline negatives and four outside-art probes remain unchanged.
The upper caption grows from 33 to 37 DIP; the lower stays at 39 DIP. A caption
from a misrecognized symbol strip stays local but trades 35 for 24 DIP. Its
recognition error remains unresolved.

All 14 standard renderer cases pass. The final 44-view comparison retains all
420 caption records, no new margins and the same 16 existing strict failures.
Forty-one images are identical; the remaining changes are in views 32, 45 and
46. View 46's lower-left caption grows from 24 to 28 DIP. These retained-record
counts do not measure missed source passages.

Rejected trials are retained privately: a second recovery flood bypassed final
art checks; charging another whole search consumed later regions' shared
budget; direct threshold relaxation reopened the exterior; and unrestricted
tiny components erased five hair-fringe pixels in view 06. Independent source
annotations made the last failure RED. Retaining those tiny exterior fragments
makes view 06 pixel-identical to baseline. Rejecting all tiny components also
broke an existing source-lettering control; qualified text-area components
retain their existing source-cover treatment.

The uncached trial added roughly 0.3 seconds to the first layout on this
fullscreen source. A profiler identified repeated border tests during paper
recovery, especially a large rejected exterior component. Cache the immutable
border predicate once per search coordinate. Final paired fresh-process samples
were 1.316/1.322/1.428 seconds versus 1.132/1.219/1.120 seconds for the committed
baseline: an observed first-layout cost of 0.103-0.309 seconds. Repeated-layout
medians were 8.34/9.01/9.61 ms versus 8.82/12.35/10.05 ms. These few renderer
samples do not establish live scrolling smoothness or a universal latency
increase. Recovery adds two one-byte arrays within each already bounded search,
at most 2 MB per cover; model and GPU allocations are unchanged.

All source images, component diagnostics, failed trials and exact replay
manifests remain private under `.cache/replay/gray-cap/` and
`.cache/replay/live-upper-cover/current-cap-audit/`. These checks establish
coverage on the stated captures, not generic segmentation or complete chapter
translation. Small shading fragments outside detected text, stronger textures,
missed passages, live flicker and whole-chapter acceptance remain open.

### Live scroll variation on the saved paper build — 2026-09-28

Published build `3a46e36` was reopened through Computer Use with fullscreen
Senmanga in Comet. The initial export had almost all captions clipped by the
maximized app controls; it is excluded from visible-caption evidence. After
minimizing those controls, accepted export `20260928-061533337-52b7b762` has a
full canvas clip, nine captions, local upper/lower-left text at 34/39 DIP and
local right-hand text at 28 DIP. Its source-cover result is visibly improved.

After a native scroll, export `20260928-062022740-081e6a2e` also has a full clip
and matching accepted/source generations. All 12 returned translations have
captions, but the shaded upper-left passage falls to 18 DIP with original ink
still visible, and the right passage becomes a margin caption. Recognition of
the top heading also changes incorrectly. The independently read confession
passes `check-live-evidence.py` in both exports; that is one passage, not chapter
coverage. Native Stop returns the app to idle controls. The private source,
accepted layer and composite remain under `.cache/live-qa/`.

These stills confirm live operation and expose variation after navigation;
they do not establish smooth scrolling, complete recognition or release readiness.

### Keep an apology inside its available bubble — 2026-09-28

View 27 sent its complete apology to the margin while view 26 fitted the same
Japanese and returned Thai inside a nearly identical container. Small furigana
outside the detected region contaminated the paper samples. The original
one-pixel retry still failed smoothness, preventing the existing panel-boundary
repair from using the available bubble area.

Continue that same retry within its existing six-pixel band, keeping at least
two samples. Already-qualified attempts, aggregate-error rejection, component
checks, image-search limits and cancellation are unchanged. No font reduction,
translation shortening, new model or dependency is introduced.

The public renderer regression adds a two-pixel detection shift to the existing
source-fringe case: RED rejects layout, GREEN retains complete local text at
least 24 DIP and all protected pixels. The exact seven-region private view-27
regression is also RED before the fix. GREEN places the full apology locally at
17 DIP, with two independent source-letter probes covered before drawing text
and all 3,603 annotated gutter/border pixels unchanged. Its rendered hash is
`4FAD183E921D` (prefix). Evidence and reproduction commands are under
`.cache/replay/view27-apology-audit/`.

All 14 standard renderer cases and the existing color-cover checks pass. The
44-view comparison retains all 420 caption records, introduces no margins or
strict failures, and preserves the same 16 existing failures. Forty-one images
are identical; only views 18, 27 and 40 change. Caption geometry changes only
for the target apology. Independent pixel review finds view 18 changes only
931 browser-label pixels, with residual fringe/banding still visible; no manga
pixels change there. View 40 removes four residual source-glyph fringe pixels
at the viewport edge while preserving its panel rules. No new manga-artwork
damage was found in the saved corpus.

Three alternating fresh-process comparisons measure candidate first layouts
at 883/907/897 ms versus baseline 932/892/1,108 ms; repeated-layout medians are
4.36/4.82/4.62 ms versus 4.78/4.48/6.65 ms. These samples show no observed timing
regression for this view, not a general speedup. GPU/model allocation is unchanged.
The live navigation variation above, missed source passages and whole-chapter
acceptance remain open.

### Bubble covers beside overlapping heading detections — 2026-09-28

The native after-scroll capture from NOTE-047 reproduces the right passage's
18-DIP margin fallback through the public renderer. Reducing its twelve regions
to the right bubble and bottom heading preserves the failure; removing the
heading restores a local 36-DIP caption. Disabling automatic styling does not
fix it. Moving only the heading detection below the bubble detection does.
Their detected rectangles overlap by 107 × 11 pixels. The shared strip contains
39 dark pixels from the bubble's exclamation mark, not heading lettering.

The shared cover routine rejected the whole bubble on that small overlap.
Subtracting the complete neighboring rectangle restored local placement but
left those punctuation pixels visible. It now protects a pending or unqualified
passage's full rectangle, and a ready qualified heading's actual cover mask.
Raw overlap with an unqualified passage still rejects the local cover. The
target can therefore use a temporary margin until its neighboring heading is
ready, then move into the bubble. This conservative transition remains a limit.
Footprint fallback uses the same protection. Qualified masks remain immutable
during cover creation so region order cannot change ownership. Changes between
pending and ready invalidate dependent cover and caption caches in both
directions; the rendering work limits remain unchanged. Source-only plans are
retained for the same frozen frame, affected captions are re-fitted, and margin
cards are repacked. Unaffected captions remain cached if they do not collide
with placed captions. Ordinary updates retain the previous invalidation policy.

The committed synthetic public-renderer case went RED on uncovered punctuation,
then separately on ready-to-pending source preservation. Both now pass, alongside
complete local text, pending source protection, unrelated artwork and upper
outline controls, and exact fresh/progressive/repeated pixels. An initial
synthetic outline annotation included pale interior paper; its protected sample
was corrected to the actual three outline rows. Scene records are compared by
kind and region: cached margin visuals can change enumeration order without
changing any record or output pixel. The exact pixel comparison remains strict.

The unchanged twelve-region native replay now puts the right caption locally
at 33 DIP. All 39 annotated source-punctuation pixels become white and two
independent outline points remain unchanged. The bottom heading remains local
at 42 DIP. Fresh and progressive render hashes match `AEBD01732A65` (prefix).
Private source, regressions, reduction, pixel annotations and binary hashes are
under `.cache/live-qa/native3a46-scroll-audit/`.

The first corpus trial exposed a real artwork regression in view 40: relaxing
all raw overlaps admitted a cover that erased speed lines outside its detection.
The final policy restores the old guard for its unqualified overlapping region,
rather than adding an overlap-size threshold. The speculative generic overlap
test was removed; the ready-heading regression remains. Its synthetic reader
has an explicit gray gutter so the pending state can use the same conservative
margin fallback as the native capture.

All 14 standard renderer cases and the color-cover/style checks pass. The
44-view comparison retains all 420 caption records, no new margins and the same
16 strict failures. Forty-two images are identical, including view 40. The two
remaining images match the reviewed trial output: view 45 whitens 570 paper
and glyph-fringe pixels inside its title detection; view 46 whitens 273 pale
paper pixels. No caption records change. The final cache reset also clears the
previous display vector before cancellable work on new inputs; the standard
changed-frame checks and exact native progressive replay pass after that guard.

The first correct cache invalidation re-fitted every caption, costing 545/556 ms
when the heading completed, versus 25/25 ms for the old incorrect renderer.
Profiling identified unnecessary caption layout, not model inference. Reusing
source-only plans and preserving unrelated caption layout reduces final samples
to 183/193 ms, with exact fresh/progressive pixels and no stale margin gap.
This is still about 0.16–0.17 seconds of extra work at heading completion; it is
an explicit tradeoff for restoring the bubble. First layouts are 1,434/1,439 ms;
repeated-view medians are 8.88–9.93 ms. These renderer measurements exclude
capture, OCR, translation and compositor presentation. No live smoothness or
hardware-independent speed claim is made. No new model or VRAM allocation is
introduced; the frame cache retains source cover plans until invalidated.
Final review keeps forward invalidation for simultaneous content changes and
clears provisional layout caches after a rejected render. The exact native
replay still passes after those guards: 177 ms completion, with repeated medians
of 9.17 and 9.63 ms. Recovery during an actual live session remains unverified.

This repairs caption placement and source coverage, not recognition. The native
right region still omits the visible lower clause from recognized text, and the
shaded left caption still falls to 18 DIP in this capture. CPU crop inspection
confirms the lower text is retained in the recognition crop; the existing joined
bubble splitter rejects this view's wider neck. Fresh model execution is needed
to establish that cause. Full-chapter and fresh live acceptance remain open.

### Bubble qualification across large captured views — 2026-09-28

The unchanged 3840x2160 native source reproduced the shaded-left failure:
region 7 rendered at 18 DIP with a small source footprint in its original order,
but at 35 DIP with the complete bubble cover when moved first. A five-region
reduction retained the failure. Making the same region arrive progressively
restored its cover and failed the existing fresh/progressive parity check.
The trace identified the final search reservation: 4,443,110 pixels exceeded
the fixed 4,000,000 allowance. No contour or neighbor guard rejected that attempt.

The shared bubble-search allowance now scales with captured pixel area, with a
4M floor and 32M ceiling. The per-search 1M limit, detected-cover limit, contour,
artwork and neighbor checks, cancellation and background-sampling limit remain.
This permits more bounded work on large views; extremely dense views can still
exhaust the allowance and retain footprint fallback. No model or dependency was
added, and no additional model VRAM is used.

The public regression uses six copies of the existing closed-bubble source in
a 4K captured view. The old renderer leaves later source-ink probes visible;
the updated renderer covers every probe, keeps all complete local captions at
28 DIP or larger in both result orders, and preserves borders and exterior
pixels. That composite edge comparison allows one RGB level of WPF rounding
(observed 18 to 19); alpha and the white source-ink probes remain exact.
All 14 standard renderer cases pass. The exact native pair passes all four
cover probes and retains the upper caption at 35 DIP in both orders. The reduced
fresh/progressive parity check also passes. All 44 existing corpus inputs are
below 4M pixels, so their numeric allowance is unchanged; that corpus was not
rerun for this policy-only change.

Matched baseline/candidate/candidate/baseline replay of the twelve-region view
measured first layouts at 1,419-1,478 ms versus 1,437-1,445 ms. Repeated medians
were 9.31-11.18 ms versus 8.77-13.73 ms; one candidate sample reached 18.98 ms.
Heading completion increased from 189-205 ms to 274-296 ms, about 85-91 ms extra
for the restored cover and layout. These exclude capture, OCR, translation and
desktop composition. Private evidence is under
`.cache/live-qa/native3a46-scroll-audit/upper-left-audit/`.

Separately, fresh complete processing confirms that the joined-right passage
still loses its lower sentence during recognition. An exact-input recognizer
comparison recovers both sentences when split at the observed clear gap; the
whole crop reproduces the loss. This is diagnostic evidence, not an implemented
OCR fix. Its source hashes, model hashes and control outputs remain private in
`.cache/live-qa/native3a46-recognition-audit/`. Live reading acceptance and the
full chapter remain open.

Review of the newly local symbol caption confirms its neighboring blue
speedlines and dark outline remain intact. The recovered shared left cover
also whitens 38 pale yellow-fringe pixels just below the symbol detection
([1376..1388,1474..1480]); the old region-7-first control already did so without
the symbol cover. This existing contour-quality limit remains open, along with
incomplete recognition of the expressive symbols. Passing cover probes does
not establish complete native artwork preservation.

### Joined passages through a narrow bubble neck — 2026-09-28

Fresh complete processing reproduced a missing lower sentence in the native
right bubble. The recognizer received all source pixels but read only the upper
passage. An exact-input whole-versus-split comparison recovered both sentences
when split at a clear row. The existing separator search rejected the gap because
the bubble's boundary ink interrupted it for longer than its white flank.

The separator search now also accepts a bounded neck: clear rows on both sides,
enough source space above and below, and all intervening ink connected to the
left or right crop boundary within width/8 (a 6-pixel minimum). Ordinary white separators
and previously accepted short borders retain their rules. At most two crops are
read; their text is joined into the original region before translation. No model,
dependency, region identity or renderer change is introduced.

The exact recognizer comparison recovers both full sentences in the native
before/after views. The six other control inputs retain identical crops and
recognition. Full processing of the unchanged 3840x2160 source preserves the
detector bounds and displays the complete longer Thai caption locally at 27 DIP;
the independent lower-left control stays exact and local at 37 DIP. The strict
replay still reports the full-width `！` versus ASCII `!` mismatch. The existing
public passage checker passes with only those two punctuation forms allowed;
all other source characters and the complete returned translation must match.

This adds one recognition crop for each newly qualifying joined passage. The
20-crop diagnostic batch took 0.72 seconds with the existing CUDA recognizer;
that single sample is not a latency comparison or a live-performance guarantee.
Evidence, source/model hashes and RED/GREEN reports remain private under
`.cache/live-qa/native3a46-recognition-audit/`. Fresh live recognition, remaining
heading/small-text omissions, cover fringes and whole-chapter acceptance stay open.

### Closed bubble area under small detection changes — 2026-09-28

A live Comet capture from `5b73268` verifies both joined-right sentences in a
complete local 27-DIP caption. The same capture exposes another fitting failure:
the shaded left bubble falls from 35 to 18 DIP when its detected text rectangle
becomes four pixels shorter. Its entire 405x753 source crop is pixel-identical
to the preceding view after accounting for scrolling. The rectangle enclosing
the bubble exceeds the text-derived area allowance by only 0.7%; the actual
bubble interior fits. The target-only reduction still fails, ruling out shared
budget exhaustion for this case.

White-paper bubbles now apply that allowance to the covered contour pixels,
after recovering qualified pale paper. Empty exterior corners no longer count
against usable reading space. The recovery step uses the same final area check.
Search, boundary, texture, ink-density, artwork and cancellation guards remain.
Tinted regions retain the original conservative extent check: an unrestricted
trial recolored a gold sparkle near the chapter-end copyright label. Independent
pixel probes reproduce that failure and verify exact preservation with the
retained guard. This change does not add a model or model VRAM.

The public oval regression first fails with a slightly narrower text detection;
the shaded variant separately catches the remaining recovery-area guard.
All four width/paper combinations now pass, including complete local text at
24 DIP or larger, exact white cover probes, and preserved outline/exterior
pixels (one RGB level of compositor rounding allowed). All 14 standard renderer
cases pass. The exact native-source replays pass all cover probes and retain
complete local captions at 37 DIP in original order, 38 with the target first,
53 for the target-only reduction, and 35 with the prior detector rectangle.
The reduced case is diagnostic, not a substitute for the original 12-region view.

The unchanged 44-view corpus retains 420 caption records, 28 strict passes and
the same 16 strict failures, without new margin fallbacks or missing captions.
These failures still include recognition/detection defects; this comparison
does not establish complete chapter translation. Private source evidence,
RED/GREEN reports and artwork probes remain under
`.cache/live-qa/shaded-left-shift-audit/`. A pre-existing gray fringe in the prior
detector-box control remains; full live reading acceptance is still open.

Thirty-nine corpus images are unchanged. Five retain the inspected bubble-area
improvements; the chapter-end image is completely identical to the accepted
baseline, including the gold artwork. Outside detected text and captions, no
retained dark or chromatic source pixel changes by more than one RGB level.

Matched baseline/candidate/candidate/baseline runs of the exact 12-region view
measure first layout at 1,645-1,843 ms versus 1,565-1,639 ms. Repeated-view medians
are 9.00-12.41 ms versus 9.12-9.33 ms; candidate worst samples are 14.87-14.98 ms.
This small sample shows no observed layout slowdown. It excludes capture,
recognition, translation and desktop composition and is not a live frame-rate
guarantee. Timing inputs and binary hashes are in the private `matched-timing/`
results alongside the regression evidence.

### Reach the closed bubble after scrolling — 2026-09-28

The next live capture from `a890894` exposes a separate search-extent failure.
The shaded left bubble's source pixels are unchanged after a 150-pixel scroll,
but its detected text is ten pixels shorter. Even the target-only reduction
falls back to an 18-DIP margin caption. A production-path trace shows that the
alternate seed reaches the search edge; the one allowed enlargement still ends
four pixels above the actual closed contour. The renderer gives up before it
can qualify the available reading area.

Allow one additional enlargement, reducing its padding when necessary to stay
within the existing one-million-pixel search limit. The shared view allowance,
qualified-lettering requirement, contour, density, artwork and cancellation
checks remain. Existing successful searches and first-growth budget rejection
retain their paths. Panel-cut recovery is attempted only before enlargement;
a leaking cut or exhausted final attempt cannot proceed with a partial flood.

The first wider-search candidate also reached an artwork panel in view 19 and
whitened 6,340 gray source-art pixels outside the detected lettering. Its rounded
halftone dots passed the existing near-solid component check. The same component
walk now rejects repeated compact islands outside all detected text regions.
It considers neighboring detected passages too: a trace proved that checking
only the current passage misclassified four lower-passage glyphs in the shared
bubble as artwork. No additional image scan or model is introduced. Four compact
marks outside every detection are a conservative texture heuristic; missed
decorative lettering can still require the source-footprint fallback.

The public shorter-detection regression first fails with original source ink
left visible. It now passes on both white and pale-gray paper, along with the
existing four oval combinations, full-text/font requirements and protected
outline/exterior pixels. All 14 standard renderer cases pass, including the
open-bottom panel control. Exact native-source replays retain the complete
caption locally at 37 DIP in original order, 38 with the target first and 37
with only the two actual shared-bubble passages retained. All original cover
probes and a separately recorded pink-letter probe pass. The target-only
reduction now conservatively falls back because it removes the neighboring
text detection while retaining those glyphs in the image. Its original failing
assertion is preserved as diagnostic evidence, not reported as a pass.

All 44 corpus renders are byte-identical to the accepted `a890894` baseline:
420 caption records, 28 strict passes and the same 16 failures. The protected
halftone dots remain exactly 195 and 197 gray; the prior accepted 4K source is
also unchanged. Gold-art probes remain exact. These checks establish that this
patch preserves those accepted views; they do not resolve the known detection,
recognition and incomplete-caption failures in the corpus.

The matched baseline/candidate/candidate/baseline sample on the exact current
12-region capture measures first layout at 1,780/1,915 ms before and 1,647/1,804
ms after. Repeated medians are 10.27/10.30 ms before and 8.71/9.58 ms after;
candidate worst samples are 13.78/14.78 ms. All repeat-consistency checks pass.
This sample shows no observed slowdown, not a general speed guarantee. It
excludes capture, recognition, translation and desktop composition. Newly
qualifying searches reserve up to one additional one-million-pixel attempt
within the shared view budget; there is no additional model or VRAM allocation.

Private evidence is under `.cache/live-qa/shaded-left-position-audit/`.
This corrects a bounded bubble-search failure; complete live chapter acceptance,
recognition errors and decorative-text quality remain open.

### Live verification of the bounded search — 2026-09-28

Reopened published `c7d0f69` and started a native Comet translation session.
The app exported accepted caption layers for the final monochrome view and two
color-page scroll positions. Both color captures have matching source/accepted
generations (141 and 196), full 3840×2160 source bounds at 144 DPI, a full canvas
clip and a visible, opaque caption layer. These are actual application results,
not renderer replays. Native Stop returned the app to its idle state with Start
enabled and Stop disabled; the updated app remains open.

At the two color-page positions, the confession stays local at 26 DIP, the
joined right passage at 30 DIP, and the lower-left passage at 36/37 DIP. The
previously failing shaded upper-left bubble stays local at 36/33 DIP and its
source lettering is concealed. The smaller font in the second capture accompanies
a different recognition/translation result, so these captures do not establish
identical-caption placement stability or smooth animation.

The second capture exposes a content failure: the correct recognized passage
`この私に不可能はないの` becomes `この私にプロ前はないの` after scrolling.
Its returned translation contains Japanese `プロ`; the existing Thai sanitization
removes those characters. The caption fits its bubble but does not preserve the
source meaning. Heading recognition also varies, and the small promotional title
and reading button remain untranslated. These failures prevent whole-chapter
acceptance. They require detector/recognizer/translation work; this live evidence
does not justify another general relaxation of the bubble renderer.

Private evidence: `.cache/live-qa/20260928-094946589-ac86f9d8.json`,
`20260928-095459241-c18f34f5.json` and `20260928-095600537-b3f141a1.json`, with
their source/layer/rendered images. The latter source hashes are
`EBD9060CB5A4D80B4E69F7059A590AC7815CB037AF57F1E585DE87AC6306EA67` and
`B5E36492F362121C7832BB3ACB3C7A3C5939E5AE141D8519860CEE8DDD59541E`.
All captures and text inventories remain local. No release acceptance is claimed.

### Consistent recognition margins for colored lettering — 2026-09-28

The complete-processing replay reproduces the live upper-left recognition error.
Matched source windows from the two captures are byte-identical after a 225-pixel
vertical shift. Their detected crops differ only by one pixel in width and two
in height; both pass the existing neutral-paper/minimum-channel qualification.
Swapping crop geometry transfers the correct/incorrect recognition between
images. Plain luminance loses the colored words in both. This isolates input
geometry sensitivity before the recognizer's fixed 224×224 resize.

For neutral-paper crops with colored ink fully inside the existing eight-pixel
context border, trim excess paper to the complete ink bounds plus that same
margin. Reuse the existing 220 paper threshold. Black-only text and color touching
the context border retain their previous inputs. This changes neither model,
batch size, detected source bounds, nor renderer geometry. Faint isolated ink
above the paper threshold still needs better segmentation; this is not a general
recognition guarantee.

A broader trim was rejected: among 109 changed crop pairs across 44 saved views,
ten recognition results changed, including the visibly correct `専` becoming
`事`. The final color/context guard changes five crop pairs; their actual model
results match their original inputs. All 426 crop inputs from 420 regions were
recreated and checked against the saved input hashes; all 54 existing source
assertions remain unchanged. This is an OCR-input comparison, not a fresh full
translation or live-motion pass for all 44 views.

Both exact native views pass the final complete-processing replay and the
`shaded-left` passage checker: correct Japanese, complete returned Thai, local
placement at 36/37 DIP. All 13/11 recognized regions reach captions. The original
scrolled RED report remains a recognition failure. The second view changes only
the target's recognized text. Matched preparation-only measurements add a median
8.0 ms over the full 11-region view (20 alternating pairs); no extra inference
call or model allocation is introduced. These timings exclude inference and UI.

Reproduction is documented in `tests/replay/README.md`. Private RED/GREEN evidence
is in `.cache/live-qa/c7-recognition-stability/`; crop-isolation and timing evidence
is in `.cache/live-qa/native-c7-recognition-audit/`; the rejected broad trial and
final corpus input comparison are in `.cache/replay/neutral-paper-canonical-corpus/`.
Missed passages and complete native chapter acceptance remain open.

### Complete joined survey passage — 2026-09-30

The df53 native audit found a joined bubble whose lower sentence was covered
but absent from recognized text. In sources `20260928-103827002-d0499197` and
`20260928-103906583-18d85db3`, the clear separator is 29/30 pixels high, just
below the existing width/4 requirement for 123/121-pixel detections. After the
existing clear-gap and border-neck searches fail, accept a completely clear
gap at max(12, width/5), retaining the existing distance-from-end guards.
Established cuts take precedence; no detector or model changes are added.

Actual paired OCR changes the incomplete upper sentence into the complete
`ちょっとした調査だからただの雑談だから` in both sources. Full detection,
recognition, translation and rendering replays pass their exact source assertions
and preserve complete local captions at 24 DIP. All 448 regions in the earlier
46-view crop comparison retain identical inputs. Two additional crops in the
later native audit change but preserve their actual recognition outputs.
The new synthetic crop self-check and all 14 renderer cases pass; Release publish
succeeds. This comparison does not establish general OCR accuracy or latency.

Native export `20260930-092920582-676493fb` confirms the complete intended source,
complete returned Thai and local 24-DIP caption at 144 DPI. It retains the df53
assembly/module ID because this fix changes the root Python worker. The full
export checker fails on region 9, an unrelated captured desktop notification
whose mixed-language translation is filtered; the target check passes separately.
Private before/after OCR, manifests and complete-processing evidence stay under
`.cache/live-qa/joined-omission/`. Translation wording, missed angled narration,
secondary text, typography limitations and whole-chapter acceptance remain open.

### Angled narration recognition and capture margins — 2026-09-30

The next diagnostic establishes exact recognition of the previously missing
`一体どう答えればいいんだ?`, without inserting a character from the expected
transcript. Existing automatically generated view-15 columns still omit the
initial `一` under both luminance polarities. Removing only five top context
rows around the separate panel rule recovers the exact sentence; removing side
context alone does not. The original glyph remains in every compared input.
This isolates recognition sensitivity to panel-rule context, rather than a
missing character in the source crop.

The actual df53 native source `20260928-104450268-e3f5d911` exposes a separate
detection-scale problem. Its full-view block proposals for the target peak at
0.0508, and a full-head pass still lacks its complete column. Horizontally crop
to the existing accepted blocks' span, retaining the full image height and
original source pixels: the block score rises to 0.5970 and the existing line
head supplies an independent target polygon at 0.8063. Rectification from that
polygon, with a nearby compact unsupported bright component retained above the
trained glyphs, reads the full target exactly. Both original and panel-rule
clipped context variants pass; neighboring partial columns remain erroneous.

A separate fast-block trigger audit covers 46 saved inputs. An unmatched weak
proposal above 0.2 plus gray-paper/bright-ink checks triggers in only views 10
and 15, but misses the native target. That gate is therefore unsuitable for
shipping native recovery. The text-span full-head diagnostic costs about 2.2 s
and recognition about 0.4 s in single samples; these are not benchmarks or
accepted interaction costs. No production recovery, source-cover, caption-fit,
translation-quality or whole-view coverage claim follows from this diagnostic.

Source/model hashes, exact geometry, unchanged-pixel crops, raw model results
and a runnable evidence assertion remain private under
`.cache/replay/angled-recovery/` and
`.cache/replay/senmanga-acceptance/15-line-head-diagnostic/automatic-columns/`.
The next implementation needs a reliable bounded trigger and full rendering
verification for recovered passages, while preserving existing ordinary regions.

### Angled recovery prototype withheld — 2026-09-30

A bounded text-span retry recovers the native question exactly. Ordering
vertical polygon corners by their top and bottom pairs fixes the rejected
tilted column; left/right ordering swapped its long and short edges. Existing
native region geometry stays unchanged. Complete processing produces the exact
source and Thai translation, but selects an 18-DIP readable-margin caption.

The prototype also adds an incomplete neighboring column and still misses
the question in saved view 15. These failures prevent shipping the retry.
The live worker retains only the verified joined-passage fix. Private
`prototype-worker.py`, runnable `check-runtime.py`, and
`processing/angled-native-complete.json` preserve the experiment under
`.cache/replay/angled-recovery/`. The targeted local-caption check fails;
complete-processing success alone does not establish acceptable placement or
complete coverage. Worker self-checks and all 14 renderer cases pass after
restoring the stable worker. Whole-chapter native acceptance remains open.

### Conservative angled recovery — 2026-09-30

The worker now retains the text-span retry with a stricter trained line score
above 0.8. In the saved native capture it adds only the exact question, excluding
the weaker neighboring fragment. All 45 earlier saved captured views preserve
their complete original region lists and add no regions. This includes the
original view-15 miss, which remains unresolved. Detection averaged 0.446 s
over the 46-input audit; this single CPU sample is not an interaction benchmark.

The complete processing replay recognizes the full question, translates it to
Thai, and reaches ten captions. Its textured source still requires a readable
margin; local fitting and complete narration coverage remain open. Lazy loading
keeps the full model's line heads out of ordinary inference, and recovery failure
retains the original block detections. A runnable worker self-check covers tilted
corner ordering, retention of an unsupported thin end stroke, unchanged source
pixels, upright rejection, and recovery failure. All 14 renderer cases pass.
Private evidence is `conservative-audit.json`, `conservative-native.json`, and
`conservative-processing/` under `.cache/replay/angled-recovery/`. Native app
verification and whole-chapter acceptance are still required.

The live export `20260930-101820260-a68d1a4a` contradicts general recovery:
the same complete question is still missed at a different vertical scroll
position. Grouping nearby text excludes the captured desktop notification from
the retry span, but does not recover its trained line in that input. The final
46-input audit still preserves all original regions and adds only the earlier
native question. The live export is failure evidence, not a coverage pass.
The controls' blank Computer Use image is caused by their intentional capture
exclusion; accessibility confirms the app is active and supports session stop.

### Scroll-position narration segmentation — 2026-09-30

On the failing live source, a focused-height line-head pass still merges the
question with its neighbor and loses the earlier native recovery. That change
was reverted byte-for-byte. However, its segmentation mask admits a different
recovery: derive the shear from trained narrow line polygons, intersect bright
source lettering with segmentation above 0.5, and split the horizontal projection
only at completely empty columns. Allowing eight-pixel gaps to bridge merges
adjacent passages; zero-column separation isolates the question and recognizes
`一体どう答えればいいんだ?` exactly from the actual failing source.

The automatically derived slope is -0.12249. The question's supported bright
mask occupies 0.261 of its column and averages 0.880 segmentation probability.
Nearby columns remain misrecognized, including a leading character of the next
passage; segmentation confidence alone cannot qualify them. The full-height
mask is a negative control: its derived slope -0.09381 does not isolate the
question. This is source-recognition evidence only. Runtime triggering, reliable
qualification of every recovered column, duplicate protection, local caption
placement and native acceptance remain unfinished. Private `focus-worker.py`,
`focus-lines.py`, `focus-columns.py`, `focused-heads.npz` and
`focused-columns.json` under `.cache/replay/angled-recovery/` reproduce the
positive check; `fullheight-heads.npz` and `fullheight-lines.json` preserve the
negative control. The production worker is unchanged by this experiment.
### Focused-column runtime recovery - 2026-09-30

The worker now retries the line heads around weak candidate heights only when
full-height recovery finds nothing. Dense bright columns supported by the
trained segmentation are separated at empty columns, rectified using trained
line angles, and checked against existing polygons before recognition. Sparse
and occluded columns are excluded; their recognition remains unresolved.

Runtime recognition adds exactly the complete question at both native scroll
positions (`20260928-104450268-e3f5d911` and
`20260930-101820260-a68d1a4a`). All 45 saved chapter views preserve their original
regions and add no new regions. The worker self-check covers separation across
a single empty column and exclusion of sparse strokes; all 14 renderer replays
pass. Private evidence is `columns-runtime.json` and `conservative-audit.json`
under `.cache/replay/angled-recovery/`.

Native export `20260930-104133318-29cda158`, phase complete, confirms the exact
recognized question and a nonempty Thai translation in region 9. Its 18-DIP
caption still uses readable-margin fallback. The controls obscure part of that
margin in this export, and neighboring narration is still missing. This proves
native recovery and translation, not local fitting or whole-chapter acceptance.
After minimizing the controls, complete native export
`20260930-104244956-9aaaa7f9` shows the full Thai question in the margin with its
association badge on the source. Neighboring untranslated narration remains
visible. Local placement and full narration coverage still fail acceptance.
### Adjacent long-column recognition - 2026-09-30

Contrast normalization of qualified bright angled lettering corrects the
adjacent column's leading character to ordinary Japanese text ("futsuu").
The runtime recognizes the visible prefix through its final character, while
the continuation in the next column remains unresolved. Recovery admits
supported density above 0.20 for long columns (at least eight times their
width); shorter columns retain the 0.24 floor. Lowering the floor globally
also admits misrecognized short fragments in the smaller saved feedback view,
so that variant was rejected. Source pixels remain unchanged.

The question remains exact in both native captures. All 45 saved views retain
original detections and add none; the new runnable self-check distinguishes
long and short lower-density columns and checks the normalized crop. Private
`contrast-runtime.json`, `column-span.py`, and `columns-runtime.json` under
`.cache/replay/angled-recovery/` retain the experiments and final runtime evidence.

Removing the caption aspect-ratio limit leaves native layout unchanged and was
reverted. Expanding the focused inference height or using its entire horizontal
span produces partial extra fragments and does not recover the smaller view's
question; neither variant was retained. Textured narration still falls back to
the margin, and native whole-chapter coverage remains incomplete.
Fresh native export `20260930-105743316-dfe4cdf8` confirms the new adjacent
prefix and its Thai caption, but exposes a missing opening stroke in the question.
A crop-boundary comparison rejected an unsupported component whose exclusive
right edge exactly equals the central line boundary. Using strict comparisons
for out-of-bounds components restores the full question on that fresh source
with and without contrast normalization. The self-check's unsupported stroke
now reaches this boundary. Private `end-stroke.py` and `contrast-levels.json`
reproduce the failure and corrected recognition; the failed native export is
retained as failure evidence.
Corrected complete native export `20260930-110346497-4cd3e020` uses exactly the
same source-image hash as the failed export. It retains the full question and
the new adjacent prefix, with Thai captions for both. The live-evidence checker
passes with the full question explicitly required. Captions remain in the
margin and missing narration remains visible; this is not a chapter coverage
pass. The runnable boundary regression demonstration fails against the old
comparison and passes against the corrected one. The final 45-view detection
audit again adds no regions and preserves original geometry.
### Outlined heading coverage and native bubble reading - 2026-09-30

Native exports `20260930-111118201-1369274b` and
`20260930-111414941-b1092c27` extend the reading audit past feedback. Enclosed
bubbles stay local at 17-42 DIP; three independently read full source passages
in the latter export pass the live-evidence checker. These views still contain
untranslated lettering and margin captions. Removing the aspect-ratio limit
changes neither layout and was reverted.

The outlined praise heading is absent from both block and full line heads,
even in a focused crop; Windows OCR also misses it. A tight, straightened crop
recognizes it exactly. The worker now finds similarly sized outline interiors
in a slanted row, excludes overlaps with detected text, and rectifies the row
for recognition. Its runnable self-check covers three-shape qualification,
two-shape rejection, duplicate suppression and unchanged source pixels.

The runtime reads the same complete heading exactly in saved view 17 and two
native sources. The 45-view audit preserves all original regions and adds only
that heading in view 17. The earlier native source now adds the heading and the
question, so the old audit's one-extra-region assertion is obsolete; the extra
heading has been independently verified, not discarded to satisfy that count.
Complete processing of the new native source reaches ten captions and marks
the required heading caption-complete. Local heading placement remains open.
Private `heading-audit.json`, `runtime-headings.json` and `heading-processing/`
under `.cache/replay/angled-recovery/` retain the evidence.
Fresh native export `20260930-113617309-b508a0b7` confirms the complete heading
and its Thai caption after restarting the translation session with this worker.
The live-evidence checker passes with the independently read heading explicitly
required. The rendered caption is a margin caption at 18 DIP; the two large
enclosed bubbles remain local at 29-30 DIP. Whole-chapter coverage and local
heading placement still fail acceptance.

### Native textured-bubble regression - 2026-09-30

Native export `20260930-114752074-e1d20ca2` advances the reading audit into the
flashback. The independently read apology is recognized exactly and reaches a
complete Thai caption, but that caption is an 18 DIP margin caption despite a
roomy enclosed bubble. Required-passage evidence passes; local-placement
acceptance fails. The source has a 36 by 110 pixel text region inside a
186 by 249 pixel closed interior.

The private runnable `probe-cover.py` and generated `cover-probe/` under
`.cache/replay/angled-recovery/` isolate the cause using those actual pixels:
side-strip reconstruction fails its sampling-error check, while bubble flood
qualification finds 37,112 interior pixels and 3,803 non-fill pixels. Area and
ink-density limits pass. The fourth compact island outside the detected text
triggers the texture/artwork rejection. This is a container qualification
failure before font fitting. A higher font ceiling does not change the native
grade-scene layout and was reverted; applying it without qualified covers
also exhausts the placement budget. The existing view 32 protected-border
failure reproduces with both font variants, so it is not a new regression.
No font or source-cover thresholds were changed on this evidence alone.

The rejected native compact islands contain only pale neutral pixels (roughly
215-230), unlike the preserved 195-205 halftone artwork controls. Closed white
bubble qualification now excludes neutral pixels at 210 or brighter from the
non-text component mask while retaining the original ink-density calculation.
Open areas, tinted containers and darker artwork retain their existing checks.
The public short-utterance regression now has six-pixel pale round dots: it
fails the full-bubble source-cover assertion with the old implementation and
passes with the change. All 14 renderer cases, including their darker halftone,
pending-passage, boundary and exterior artwork assertions, pass.

Fixed-text replay of the exact failed native source places the complete Thai
apology locally at 40 DIP. After publishing and restarting the native app,
export `20260930-120058470-3f257f83` confirms the same local 40 DIP caption on
the live chapter after a small scroll. Required-passage evidence passes, and
the actual rendered image shows the complete caption within the bubble.
The preceding export `20260930-115942620-b7e2fb96` was captured while the
maximized app's control exclusion hid the layer and fails the empty-layer check;
it is retained as failed evidence, not counted as a native pass. Narration
margin captions remain in the corrected view; whole-chapter acceptance is open.

Continued native reading with the same published assembly verifies six fully
visible apology passages in `20260930-120400576-816454f8`. The private runnable
`check-native-apologies.py` requires their independently read source strings,
complete captions, local placement and fonts of at least 24 DIP; it passes with
28, 29, 24, 28, 29 and 26 DIP respectively. This checks recognition and placement,
not semantic correctness: the male-friend reference is mistranslated, and the
following forgiveness scene translates the name Fudo as an adjective.

Overlapping scrolls distinguish viewport clipping from persistent placement
failures. Export `20260930-120937801-cfba22b4` passes four required passages,
including the fully visible large response bubble at 43 DIP. Export
`20260930-121500714-6d7a9948` puts the partly clipped connected question in the
margin; `20260930-121551158-3f704901` shows it complete and local at 29 DIP.
The latter passes both independently read portrait-scene passages, and its
actual rendered image confirms the full question fits within the connected
bubble. The narrow classroom bubble still uses a margin caption; earlier
frame-edge captures also recognize incomplete fragments as new passages.
These remain open alongside the detection and translation errors. Notification
text outside the manga is excluded from this reading audit. No whole-chapter
acceptance or semantic pass is claimed.

An exact-source diagnostic of the narrow classroom bubble in
`20260930-121551158-3f704901` qualifies its lettering footprint at
`[1404,121,67,141]`, but the bubble flood escapes the contour and rejects it
after its bounded retries. The source visibly has a gap at the bottom of the
outline. The private runnable `probe-cover-narrow.py`, followed by the generated
console probe, asserts that the lettering footprint exists and the enclosing
paper is rejected; it passes with the same search clipping as the app. This is
an open-container limit rather than the pale-island rejection fixed above.
Relaxing the texture threshold would not repair it. A readable local layout
here needs an independently qualified open-container interior; retaining the
margin is safer than covering connected exterior paper with the current flood.

Native chapter reading continues in `20260930-133129926-aab97960`: five complete
exchange bubbles and the following narration are all detected and presented
locally. The six independently read source strings pass the private runnable
`check-native-exchange.py`. Their fonts are 31, 26, 16, 38, 27 and 21 DIP. The
16 DIP bubble is not accepted as reading quality: its correctly recognized
short Japanese adjective phrase receives an incorrect, longer Thai translation.
Two isolated local-model trials (a concise-dialogue instruction and a minimal
translation prompt, three passages each) reproduce that same semantic error.
Their outputs are retained privately; neither prompt is installed in production.

The next native view, `20260930-133621781-3fbaab25`, detects both plain narration
and outlined lettering, including the threat on the dark panel. Five narration
passages still use 18 DIP margin captions, so this view contradicts whole-chapter
local-placement acceptance. It also reads the small exclamation punctuation as
two question marks instead of question/exclamation. This evidence makes the
outlined narration's local cover and layout the next placement target; detected
text and a complete margin caption alone do not satisfy the requested experience.

Exact-source cover diagnostics of that dark-panel narration reject the footprint
at the background-linearity check: its left-side samples vary smoothly from 21
to 62, while the right-side samples end on the character's white shoulder.
The detected rectangle therefore mixes lettering and artwork; expanding a solid
cover or relaxing both sample checks would paint that artwork. The private
`layout-probe` console uses the current renderer's ICU words and wrapping with
actual Leelawadee UI measurements at the native 144 DPI mapping. Its maximum
complete rectangular fits for the five margin passages are 23, 16, 16, 21 and
15 DIP. This is an optimistic geometry bound, not a cover or native placement
pass. In particular, the 23 DIP dark-panel passage merits a qualified lettering
mask, whereas the three 15-16 DIP results support retaining readable margins
unless more local space can be qualified.

The native reading audit has now reached the final story panel, before the
separate color promotion. Export `20260930-134403640-b2bd4e0e` presents both
remaining exclamation bubbles locally at 21 and 24 DIP. The ending exports
`20260930-134526944-3be1cead` and `20260930-134724475-ade55de5` show the complete
connected thought bubble locally at 27 and 23 DIP respectively. Its recognition
changes from a missing voiced mark to the correct word, but its Thai translation
still makes Ren the actor instead of the recipient of the girl's appeal.
The four independently read final narration/title passages pass the private
`check-native-ending.py`, with local fonts 18, 22, 30 and 25 DIP. The actual
rendered still confirms complete local captions in their containers. The slim
editorial column beside the final panel has no complete caption, and the
frame-edge fragments and earlier semantic/coverage failures remain unresolved.
Reaching the ending is reading coverage evidence, not whole-chapter acceptance.

The dark-panel cover experiment was removed after actual-source replay. A mask
expanded three and then five pixels from isolated white glyphs still left source
outlines and produced visible background patches; the Thai caption stayed in the
margin at 18 DIP. One smooth flank does not establish the background across the
lettering, so this experiment does not justify relaxing the cover qualification.
The retained renderer passes all 14 public captured-view replays, and the local
OCR device, mapping, progress, crop and outline self-checks pass.

The private `probe-ending-detector.py` runs the current local detector on the
native ending source, both as the full desktop and cropped to the manga span.
Neither run detects the complete slim editorial column. Even isolating that
column produces unrelated fragments, rather than its source passage. The wider
content crop additionally detects part of the separate promotion below the
story; it does not repair this miss. A horizontal crop alone is therefore not a
coverage fix for the editorial column. Whole-chapter acceptance remains open.

The ending editorial column is now recovered by its closed, upright narrow
container. The detector retains the general confidence cutoff, requires white
paper and multiple ink components, and excludes open/empty frames and existing
regions. Its recognition crop folds shorter columns in Japanese reading order,
without changing source pixels or region geometry. The public device self-check
verifies recovery, duplicate suppression, preserved ink and reading order, plus
open/empty rejection. It failed before implementation and passes with the fix.
A crop-edge guard exposed clipped furigana with width-relative padding; a fixed
three-pixel border exclusion preserves the side lettering in both captured sizes.

The final native export `20260930-152029330-b25983e7` recognizes both complete
editorial clauses and the quoted Like request. Its visible caption is an 18 DIP
margin caption; the 56 physical-pixel column cannot support readable Thai locally.
The actual rendered export was inspected with the control window minimized and
the canvas clip restored to the complete desktop. This repairs the detection
miss, but the translation leaves the quoted Japanese UI label untranslated and
the renderer filters it out. The existing live-evidence verifier correctly fails
region 6 caption completeness. The source's small period after the dash is also
still missed. The remaining translation, narration and earlier coverage failures
keep whole-chapter acceptance open.

The dark narration was re-measured against its exact native source rectangle.
Its right sampling band crosses the white shoulder for the final 38 of 224 rows,
so a small fringe-outlier exception is not justified. Both flanks nevertheless
agree within 20 RGB levels for 183 rows. A private linear-background fit to those
paired rows has a maximum residual of 8.49 levels. A private reconstruction over
the eight-pixel padded region protects bright components connected to the crop
edge, including a four-pixel fringe around the shoulder. It removes the source
lettering and black stroke while preserving all 1,088 protected pixels exactly;
the actual crop was inspected. This differs from the rejected isolated-glyph
dilation, which left outlines and patch shapes behind. It is only a diagnostic
prototype: generic artwork rejection, renderer integration, readable local
placement and native verification remain unproven, and production source-cover
guards have not changed. The runnable private probe and images are retained in
`.cache/replay/angled-recovery/probe-dark-flanks.py`.

The dark outlined-narration cover is now integrated in the shared source-cover
qualification path. Paired flanks must agree across at least 80% of the text
height; a fitted neutral dark background, isolated bright components and a
background residual check qualify the padded area. Edge-connected bright artwork
retains a four-pixel fringe. The residual check rejects unexplained dark strokes
but allows modest pale background variation; a higher bright-core cutoff missed
small antialiased side lettering in the actual source.

The public color/style regression failed before implementation and now passes.
It clears white glyphs and black outlines on a gradient, preserves a neighboring
shoulder's white fill, black border and every exterior pixel, and rejects an
unexplained dark artwork stroke. The private actual-source probe qualifies a
205-by-250-pixel cover, clears 4,525 bright lettering pixels and verifies exact
exterior/sample-shoulder preservation. All 14 renderer replays pass repeatedly
with their previous output hashes. Native deployment, screen QA, local font size
and full-chapter acceptance remain unverified. Work pauses before screen QA at
the user's explicit request; the running app was not modified in this step.

Japanese manga to Thai now constrains generation in both the native server and
Python fallback to exclude Japanese lettering before caching or progress output.
The public `local-model/check.py` check verifies both paths, cache reuse and the
normal-text scope; all existing protocol checks pass. Native export
`20260930-154524012-f2868ef2` recognizes the complete editorial column and translates
the Like label as Thai `ชอบ♥`. Its full-desktop rendered export visibly retains
that label in the 18 DIP margin caption, and the live-evidence verifier passes
with no caption completeness failures. Five other ending passages use local
captions at 23–34 DIP. This closes the dropped-label failure, not semantic
acceptance: the thought bubble still assigns the baking action to Ren, other
pronouns and meanings remain wrong, and a non-story taskbar OCR false positive
is still displayed. Whole-chapter acceptance remains open.

Screen QA resumed on 2026-10-01 with the user's authorization. Whole-screen
capture was rejected by automatic approval review because unrelated applications
were visible; the app instead captured only the chapter's Comet window. The
first native export exposed a missed integration requirement: the app supplies
five physical pixels of cover padding, while outlined-dark qualification required
six. Sampling now uses the available padding, with a two-pixel minimum. The
current source has 222 agreeing flank rows out of 282 (78.7%); qualification now
requires 75%, still checks every left-flank residual and rejects unexplained dark
strokes. A ten-pixel lettering fringe clears the larger source outline, and a
six-pixel protected artwork fringe retains the neighboring hand's black boundary.
The synthetic regression uses the native five-pixel padding and a shoulder
occupying nearly a quarter of the source height. It passes, as do all 14 renderer
replays with their earlier output hashes. The actual-source probe also passes.

Native export `20260930-202741606-dcb1d997` runs module
`25af8c05-7d9d-4fe7-a781-1dc7d3607cff`, has a complete canvas clip, and was visually
inspected. The outlined threat narration now uses a complete local white caption
at 23 DIP, replacing its previous 18 DIP margin caption. Its source cover is
234 by 292 physical pixels, clears the Japanese lettering and retains the hand.
The live-evidence check passes with that exact recognized passage required.
This is a narrow placement success. Neighboring narration is still split and
misrecognized (`変えてなんて` and `いこんな変えて`), the partially visible editorial
column is incomplete, and an ending thought is still translated as Ren's action.
Whole-chapter coverage and semantic acceptance remain open.

### Preserve narration beside a panel border — 2026-10-01

The user's later print-edition references and the resulting placement and
grouping targets are recorded in [Manga typesetting reference](manga-typesetting-reference.md).
Flicker improvement is deferred by the user.

Native QA found a chart-refinement false positive in the final reaction panel.
The detector already returned the whole left narration clause, but one thin
speed line near the panel border was accepted as the connector for two adjacent
columns. Refinement then replaced the passage with two incomplete labels.
The shared connector check now requires the stem's center to lie within its
label's horizontal span. The existing proximity tolerance still applies to
joining the stem to a chart bar.

The runnable chart self-check covers the previously ambiguous stem. The private
27-view chart audit passes at 0.75×, 1× and 1.25× frame sizes and at the two
fixed-viewport zooms: only the two family-chart views change, retaining their
nine and ten labels. No extra model inference or paragraph-merging rule was
added.

Actual native export `20260930-204631088-219e7dae` recognizes both clauses exactly:
`軽率な一言で` and `幼馴染をこんなに変えてしまうなんて`. Both have complete
18-DIP margin captions over the panel's speed-line artwork. The exact-passage
evidence check also passes for the dark threat caption, displayed locally at
24 DIP in this export. The accepted composite was inspected. This establishes
source coverage for those three passages, not their translation accuracy or
full chapter acceptance. Separate clauses still lose shared sentence context;
the neighboring eye-caption translation and partially visible ending text also
remain incorrect. The private diagnostic is
`.cache/replay/angled-recovery/probe-native-narration.py`.

### Apply the print-edition references — 2026-10-01

Connected clauses now divide their shared container at the midpoint of the empty
gap, independently of result order. Existing contour fitting still protects the
neck and outline. Auto applies the existing semi-bold narration style to qualified
gradient covers; its default black ink retains the renderer's contrasting white
foreground on dark fills. The first saved-capture replay exposed poor contrast
from the previous near-black narration default; that regression was corrected.

Detection reuses the existing focused inference pass to recover trained paragraph
unions suppressed by stronger individual columns. Weak proposals additionally
require adjacent vertical detections, matching dominant connected light paper,
and tight containment. Separate bubble interiors and dark artwork remain excluded.
Chart stems must be at least four times their bar's thickness, preventing short
speed lines under a thick panel border from splitting the recovered narration.

The public OCR checks, eight-transcript four-offset scroll check, caption-style
check, geometry self-check, and 14 repeated renderer fixtures pass. The private
27-view chart audit retains nine and ten labels across its frame sizes and zooms.
Complete processing of the saved native source recognizes
`軽率な一言で幼馴染をこんなに変えてしまうなんて` exactly as one passage and renders all
nine returned translations. The inspected dark threat caption is local, white,
semi-bold and 23 DIP. The narration uses a complete 18-DIP margin caption over
the speed-line artwork; the stricter local-passage checker still rejects it.
The translation incorrectly renders childhood friend as childhood lover, and
the neighboring eye-caption and clipped ending retain semantic/coverage errors.
These results do not establish full reading acceptance.

Saved-capture evidence is under `.cache/replay/reference-typesetting/contrast-fixed/`.
The current build is published to `artifacts/app/`, used by `Start Translator.cmd`.
Live screen QA was authorized, but could not run: Computer Use reported an absent
native pipe twice; reinitialization failed with `orchestrator_helper_launch_failed`
because `codex-windows-sandbox-setup.exe` was not found. Native app input stopped
after recovery failed. Flicker work remains deferred by the user.

### Computer Use retry and live reference QA — 2026-10-01

The later retry recovered native Computer Use. The current `artifacts/app/`
build was launched and tested with Japanese-to-Thai manga recognition, Auto
captions, overwrite, five-pixel padding, and capture limited to the chapter's
Comet window. Module `3b2c5d75-beb0-42d0-a8a8-888664bed357` identifies this build.
The app's accepted WPF exports were inspected because its capture-excluded
caption layer does not appear in Computer Use screenshots. These establish
accepted stills and caption associations, not compositor timing or flicker.

| Live export in `.cache/live-qa/` | Result |
| --- | --- |
| `20261001-122730793-903bb363` | Exact dark threat and complete narration recognition pass the live-evidence checker. The local threat uses white semi-bold lettering at 23 DIP and retains the neighboring hand. The full narration has an 18-DIP margin caption; childhood friend is still mistranslated as childhood lover. |
| `20261001-122833418-be76748b` | The joined ending thought is recognized with its substantive words intact and has a 27-DIP local caption. Visual QA fails: Japanese lettering remains visible beneath the Thai text, and the translation changes the meaning. The complete editorial column remains readable in the margin. |
| `20261001-122935425-4dc8b4e4` | Colored headings retain yellow lettering, a pink outline and semi-bold emphasis at 50–53 DIP. The two right-hand bubble clauses are recognized as one combined passage and displayed as a tall 37-DIP caption; separate-lobe acceptance fails. The left emphatic passage is only 19 DIP and leaves source-lettering remnants. |

The integrity/completeness checker passes all three exports. Requiring the two
right-hand clauses as separate exact regions fails; requiring their exact
combined text passes. Neither result establishes translation accuracy or correct
lobe placement. A further scroll exposing the full lower heading produced the
native status “There is not enough space for readable subtitles”; no accepted
export was produced for that view. Screen QA therefore remains unsuccessful for
connected-lobe placement, source-cover completeness and semantic accuracy.
Flicker remains deferred. Whole-chapter reading acceptance remains open.

## Auto layout implementation before screen QA — 2026-10-02

The approved [redesign](auto-layout-redesign.md) now preserves ordered visual
blocks through progressive OCR, translation, cache/reuse and evidence exports.
Confirmed neutral-paper chains split at observed necks; source bounds follow
lettering within each lobe. Auto fits a passage at one body size, wraps first,
limits shrinking to 20%, and keeps original lettering visible while the passage
is pending or cannot be placed. Each source cover is restricted to its block's
permitted area. Cover-footprint and caption-placement outcomes are separate;
semantic accuracy remains unreviewed.

OCR, model-protocol, body-scale, Thai wrapping, cover, scroll-proof and renderer
checks pass. The 14-view fixed replay remains stable, including shuffled and
progressive connected-block completion and an unresolved passage beside a
readable independent caption. Actual processing of the saved ad source recognizes
both right-hand clauses exactly and returns separate translations with shared
context. Both captions stay local at 24 DIP; the upper clause retains sixth sense.
The final fixed replay also bounds each cover to its lobe. Its geometry annotations
derive from the saved contour analysis and are not independent visual QA.

Build: `artifacts/auto-layout-app/Translumo.exe`. Live screen QA is paused at the
user's requested boundary; no new live-screen pass is claimed. The current
launcher still points to the older `artifacts/app` build. Flicker, remaining model
meaning errors, ambiguous passage membership and whole-chapter acceptance remain
open. No new dependency or model download was added.

## Offset passage checks, 2026-10-02

Neutral-paper offset thoughts now produce two ordered visual blocks when two
clear contour concavities separate their lettering. Convex narration and lettering
crossing the proposed neck remain whole. Closed white covers can validate dark
glyph cores when exterior detection corners defeat flank sampling. Unqualified
children can use the passage bounds for their contour search; qualified children
retain their original footprint search. Diagonally separated blocks divide the
available area, with inward rounding at half-pixel boundaries.

The real ending source recognizes `今日はレンに` and the complete quoted lower
clause separately. Fixed replay passes three independently marked ink probes.
Actual model output still repeats lower-block meaning in the upper block, with
both captions in margins. The blue-shaded source still fails its cover probes.
The native six-case meaning baseline and three prompt controls remain failing;
no translation prompt was promoted.

The final 14-view replay, OCR structure/protocol checks, eight exact Blackjack
transcripts at four scroll offsets, model protocol, source-cover/style, Thai
layout and scroll alignment checks pass. The saved ad retains seven captions
with its prior lobe annotations; the ending replay retains ten captions. The
replay checker now captures outcomes alongside the completed canvas before
testing a later pending state, so its reported stage matches its pixels.

The self-contained QA build was republished to `artifacts/auto-layout-app`.
Its `Translumo.dll` SHA256 is
`4dc1e392a1aafea9bead7ff91f5657b5b209b4c92d51104a36ba2767e2c9152e`.
The ordinary launcher and running app still use the older build. Live screen QA
remains paused and flicker deferred. No title has passed the ten-manga reading
gate, and these offline checks establish no new live-reading or speed claim.

### Bounded contour context, 2026-10-02

The shaded ending detection's context crop exceeded the two-million-pixel guard,
so its contour test was skipped. Padding now shrinks without changing the source
bounds or raising that limit. An enlarged synthetic chain fails before the fix
and passes afterward, retaining every stroke once and all source pixels. The
actual unchanged shaded view now recognizes two ordered blocks. Its quote forms,
translation scope and full source-cover probes still fail; reaching seven
captions is not a reading-quality pass. A qualified-sibling cover trial also
failed and was not promoted.

OCR structure/protocol checks and all eight exact page-12 transcripts at scroll
offsets 0, 60, 100 and 120 pass after this worker change. No C# code changed in
this checkpoint. The QA executable uses the repository's Python worker; that
worker's SHA256 is
`2bb5656242f87346fe12afd395ec2f143f22bd7a1829c09fb908f972a3cda8de`.
Explicit delimiters, paired JSON responses and an English intermediate path
failed the semantic trials and were rejected. Native screen QA remains paused;
flicker remains deferred and all ten reading sessions remain incomplete.

### Shaded covers and contour ownership, 2026-10-03

Closed white contours now recover smooth light shading without a qualified flank
footprint. Abrupt color edges preserve pale colored artwork; the existing flood,
extent, component and ink-density limits remain. Qualified small children retry
the confirmed passage after local contour search fails. That retry exposed a
three-pixel lobe escape in the unchanged ad: detection-box midpoints differ from
the physical waist. Clear waists now tighten the cover division and retain a
two-pixel fringe. Ambiguous contours keep the existing midpoint.

The public shading/artwork check and unequal-padding renderer regression both
fail before their respective fixes and pass after them. All 14 fixed replay
views pass when run alone, including the qualified-offset retry and shuffled
passage controls. The ad retains seven captions and both connected clauses
locally at 29 DIP; its upper cover ends at 1634 within the original 1635 boundary.
Both original ending fixtures pass unchanged ink probes. The fresh shaded
complete-processing report recognizes seven regions; replaying its actual
translations passes all four original cover probes and repeats exactly. Both
thought captions are local, but Ren becomes a companion rather than the recipient
and "today" leaks into the lower clause. This is still a semantic failure.

Source-cover/style and Thai layout checks pass. A full replay overlapping the
model run failed to allocate a 4K WPF render target; after that run exited, the
same full replay passed alone. This retains the allocation failure as a workload
limit, not a measured production memory or speed improvement. Private evidence
is in `.cache/reading-10/neck-*`, `asymmetric-red/`, `asymmetric-green/`,
`resumed-ad-red/` and `local-only-*`.

The self-contained QA build was republished to `artifacts/auto-layout-app`.
Its `Translumo.dll` SHA256 is
`0d6af2f70a3d8695a885e89b560eba81d911b3c2dfe377972b8dc75016fd4b1f`.
The repository OCR worker remains
`2bb5656242f87346fe12afd395ec2f143f22bd7a1829c09fb908f972a3cda8de`;
the translation worker is
`5aadc0f48718c6e3a628399a25728373c802f1e4d2e59b1ed50cc10c7e4d68f8`.
No prompt replacement was promoted. The ordinary launcher remains on the older
build. Live screen QA is paused at the user's requested boundary, flicker remains
deferred, and none of the ten complete reading sessions has passed acceptance.

### Incomplete connected passages and resumed QA, 2026-10-08

A new renderer regression reproduces a partial Auto overwrite when only one of
two declared visual blocks is present, even though that visible block has a
translation. The shared renderer now checks passage cardinality and readiness
before painting. Incomplete passages retain their source, do not influence body
sizing or reserve caption space, and cannot enter the specialized index path.
Independent passages remain readable. Session status includes pending captions.

The regression fails before the guard and passes afterward in final and
progressive renders, with both original ink probes unchanged. The same renderer
also receives a missing sibling before its complete group arrives; its final
pixels match fresh all-ready placement. All 14 saved views repeat exactly.
The session/navigation suite and translation protocol checks pass. The navigation
test translator was updated to accept the existing context-aware signatures;
before that change the suite could not compile. Reviewable renderer evidence is
in `.cache/reading-10/incomplete-chain-green-final/`.

Fresh Q8 inference reproduces the ending's neighboring-clause leakage and changed
recipient. Indexed, isolated, official-background and plain-background prompts,
whole-passage translation, delimiters in three instruction languages and bounded
HTML outputs do not pass the meaning requirement. One HTML trial preserves block
scope but still renders Ren as a companion; a complete-sentence trial makes Ren
the actor. No prompt or generation format was promoted. Diagnostic outputs are
in `context-format-trial.json` and `joint-delimiter-trial.json` under
`.cache/reading-10/`; these trials do not establish chapter semantic accuracy.

The self-contained Release QA build was republished to `artifacts/auto-layout-app`.
Its `Translumo.dll` SHA256 is
`07261d8ff9a4c144d71067c6d2c2b2d9cdaf081ac011e0cdbe4503a503a908ea`.
The OCR and translation workers retain their October 3 hashes. The ordinary
launcher still selects `artifacts/app`. Existing NU1900 advisory-feed and WPF
manifest warnings remain; the build succeeds.

The user resumed live screen QA and included flicker fixes on October 8. Native
Computer Use could not initialize: `trusted Node process exited unexpectedly;
kernel reset, rerun your request` occurs twice during package initialization and
again for a plain output call after an explicit reset. This is a runtime failure,
not an ongoing user pause. No app input or fresh live-reading/flicker pass is
claimed. Meaning, detection/style coverage and all ten reading sessions remain
open.

### Tailed chains, lobe centering and overlay visibility, 2026-10-08

The unchanged `07-offset-joined` capture reproduced a missed two-lobe chain.
The old diagonal branch excluded its tall geometry and required exactly two
contour concavities; its ordinary speech tail supplied a third. The bounded
replacement accepts one distinct lettering partition only at the shortest
populated, ink-clear neck. An obstructed neck cannot be bypassed through a wider
tail cut. Invalid OpenCV convexity analysis retains the original region instead
of aborting a view. Synthetic tall/tail, single-lobe, neck-lettering and exception
controls pass after a reproduced failure.

Real detection/recognition on the unchanged capture returns exactly `そうそう`
and `明日朝礼前校舎裏ね`, at `[797,419,15,81]` and `[694,540,93,80]`, with shared
passage membership and orders 0/1. The source pixels remain unchanged. This run
took 5.28 seconds and does not establish whole-view recognition or translation
accuracy. A geometry-only audit of 43 views and 390 original regions retains 386
outputs, splits three connected regions, and preserves one previously crashing
region. One-pass corpus timing changed from 0.477 to 1.193 seconds; this is a
diagnostic sample, not a repeated performance benchmark. Evidence is under
`.cache/reading-10/ocr-next/`.

The fixed-text replay exposed a separate centering defect: the overall connected
contour bounds biased the lower lobe's caption right. Using the midpoint of the
existing feasible center interval fixes it without changing masks, safe-fit
constraints or size search. The independently drawn public ellipse regression
fails at an ink center of 293 versus its axis of 285, then passes at 284. On the
real capture, the lower center moves from 745.5 to 731.5 pixels; both captions
stay local at 13 DIP. The reference Thai is manually supplied, not model output.
Evidence: `centering-red/`, `centering-green/` and `offset-speech-centered/` under
`.cache/reading-10/`.

The overlay previously called `Show` before committing its current visual tree,
allowing retained captions to become visible during resume or failed layout.
It now shows only after a successful render with children. Hidden-window display
transforms initialize both layout and the controls cutout before publication.
A real-window regression verifies initial/resumed visibility, failure recovery,
empty renders, capture exclusion and native flags. The full native visual suite
passes. Four obsolete assertions were reconciled with documented existing
behavior after reproducing them on the pre-fix renderer: dark-fill contrast,
pixel-identical frame reuse, opaque margin cards and live source artwork. The
dense margin minimum was strengthened from 12 to 16 DIP. This is a reproduced
visibility-order fix, not measured reader compositor flicker.

The final full 14-view replay repeats exactly, including pending/complete Auto
groups; replay diagnostics now obtain transforms from the hidden HWND. The final
session/navigation suite and OCR self-checks pass. Sixty controlled translation
decoding outputs still fail protected meanings; production translation is
unchanged. Exact rejected results and a bounded alternative-model trial plan are
recorded in `local-model/QUALITY.md` and private `translation-next/` evidence.

The self-contained Release QA build is updated at `artifacts/auto-layout-app`.
`Translumo.dll` SHA256:
`5d41a9f059e2426f5936756662a87ecd5e9386ab38088a1a5d740f16fd204e1c`.
OCR worker SHA256:
`3cea0dbdbadb3f125dd494df37f81f7a2d9ecfc8ad6f47b5c6c31ccf7c0a42ad`.
Translation worker SHA256 remains
`5aadc0f48718c6e3a628399a25728373c802f1e4d2e59b1ed50cc10c7e4d68f8`.
Publishing succeeds with the existing NU1900 advisory-feed warning. The ordinary
launcher still uses `artifacts/app`; no app/model/test processes remain running.

Live automation remains unavailable after both supported runtime resets. The
Windows sandbox log identifies error 32 while refreshing access to the locked
`node_repl.exe`, before any task code runs. No sandbox settings, ACLs or unrelated
processes were changed. [OpenAI's recovery guidance](https://learn.chatgpt.com/docs/windows/windows-sandbox#troubleshooting-and-faq)
calls for restarting Codex when sandboxing stops working. Live reader flicker,
translation fidelity, remaining detection/style coverage and all ten complete
readings remain unaccepted.

### Source-scale calibration, 2026-10-08

Saved capture 04 exposed a large reaction being reduced to the ordinary dialogue
median despite an existing reliable 33-pixel glyph estimate. Auto now keeps those
qualified white-paper estimates per block. With at least three samples, a block
at least 1.5 times the view median can retain its measured scale; every member of
an enlarged passage must qualify. Ordinary dialogue excludes those large samples
from its baseline. Reliable measurements below the reading floor participate in
the median before the resulting size is clamped to 12 DIP.

The public drawn-bubble regression fails at 20/20/20 DIP before the change and
passes at 40/20/20 afterward, including identical short text in an ordinary
passage, explicit style overrides and unchanged border/exterior pixels. The
actual capture 04 fixed-text replay changes the reaction from 13 to 22 DIP and
ordinary dialogue from 13 to 12 DIP on the 144-DPI display. All 11 saved captions
remain present. Capture 39 remains pixel-identical; source height does not prove
the intended weight of its outlined threat or short reaction. These tests retain
saved recognition and translations, including their known coverage/meaning
limits. They are layout evidence, not whole-view acceptance.

Source-cover/style checks and the final full 14-view replay pass. Evidence is in
`.cache/reading-10/style-audit/` and `source-scale-full-replay/`. The self-contained
Release QA build was republished to `artifacts/auto-layout-app`; its DLL SHA256 is
`779718b9ad3d9db08a67fd01fee1b3af15f8e4afd5cbce04c02a01a47d08fc0d`.
Publishing succeeds with the existing NU1900 advisory-feed warning. The ordinary
launcher still uses the older `artifacts/app` build.

Native automation still fails before task code runs with the same locked-runtime
sandbox setup error. Current available resources are approximately 1 GiB host RAM
and 2 GiB VRAM, so no replacement-model trial or OCR/model co-residency claim is
made. Open contours, remaining style treatment, translation fidelity and live
reader flicker remain outside this source-scale verification; none of the ten
complete reading sessions has passed.

The open greeting chain in saved capture 11 remains unsplit at both saved and
native scales. A private proposal found its clear neck and isolated upper lobe,
but the same rule joined an independent margin passage to an open balloon. A
nearby-contour hull guard rejected that first negative, then falsely accepted
unrelated panel/artwork protrusions in nine of twelve variations. Shared paper
and a hull around lettering do not prove a second text container. The proposal
was rejected without changing production or public tests, despite changing only
the intended region in the 43-view/390-region saved audit. Reproducers and source
images remain under `.cache/reading-10/remaining-audit/`. No fresh recognition or
rendering acceptance is claimed for that chain.

### Progressive sizing and accepted-caption recovery, 2026-10-08

After the goal was resumed, native automation still failed before task code ran.
A supported reset followed by a plain output call terminated the kernel with
the same Windows sandbox setup error; the log still reports error 32 on the
locked `node_repl.exe`. Available host RAM initially measured about 340 MiB and
free VRAM about 2.1 GiB. No model trial or live reading was started.

A focused 900-by-600 renderer regression reproduced a source-size baseline
depending on translation arrival: an already-visible Auto caption changed from
28 to 20 DIP. Qualification now uses all fully present, recognized source groups
before translation readiness, including pre-clipping source plans on cached and
mutable-frame paths. Missing/unreadable siblings remain excluded. Pending
headings retain full-rectangle protection, and pending covers cannot be painted
or borrowed. The same-renderer regression now retains 20 DIP, geometry and text;
completion matches a fresh render exactly. Existing source-scale, explicit-style
and independent border/artwork checks pass. New OCR geometry may still change
source evidence; this check isolates translation arrival.

The session's two progressive manga publication paths also omitted confirmation
after a successful render. A later layout rejection could restore the initial
empty layer and remove accepted captions. Both successful paths now confirm
their render. The session regression first reproduces that disappearance, then
passes while preserving the caption through rejection and subsequent recovery.
The original no-failure caption-object reuse scenario remains separately checked;
failure recovery may rebuild cached visuals while preserving visible geometry.

The final full session/navigation suite and all 14 replay views pass. Real
captures 04 and 39 retain their previous rendered images exactly (raw render
hash prefixes `56A8660028C6` and `17707AFF9AE7`). Evidence is in
`.cache/reading-10/progressive-stability/` and the focused `source-arrival-red/`
and `source-arrival-green/` directories. Qualification is front-loaded: the
focused first partial render analyzes three source covers instead of one, with
existing caches reusing that work later. Timing under normal reader load remains
unmeasured. Review also identified possible borrowing from a ready but incomplete
unpainted cover; that older path remains unchanged pending a concrete regression.

The self-contained QA build was republished successfully. Its DLL SHA256 is
`b0dcb50a3064543a7ecdc1d1580f39b03707c6d3787f62b4d8133997ed430608`.
The OCR and translation worker hashes remain unchanged from the previous
checkpoint. The ordinary launcher still selects `artifacts/app`. The existing
NU1900 advisory-feed and WPF manifest warnings remain; no test/model/app process
is left running. Live compositor flicker, translation fidelity, remaining
container/style work and all ten complete reading sessions remain unaccepted.

A bounded follow-up did not reproduce unsafe borrowing from an incomplete cover.
The candidate is limited to Auto's group fitter: ordinary fallback paints the
covers it borrows, while blockers exclude neighboring source rectangles. The
historical borrowing capture, four detection-envelope controls and a pale-ink
variation yielded complete or rejected donor covers. A drawn two-tone source
did produce an incomplete, unpainted donor, but the recipient's own cover already
painted every tested fringe pixel. A ridge control instead produced a painted
legacy cover. Neither establishes an incorrect caption or justifies a production
change. Auto cache dependencies would need review if genuine donor-only fringe
use is found; no normal session readiness reversal was identified in this audit.
Private evidence is under `.cache/reading-10/incomplete-borrowing/` and
`incomplete-neighbor-reachability.md`. The QA build and production tests remain
unchanged by this follow-up; the concern remains unconfirmed, not proven safe.

### TranslateGemma fidelity comparison, 2026-10-08

The resumed native automation check still fails before task code with the
locked-runtime sandbox error. Improved memory headroom did allow a separate
translation-only trial of the pinned TranslateGemma 4B Q4_K_M candidate. No
application or production worker change was made.

The verified model ran on the existing b11146 runtime with 35/35 model layers
offloaded, direct reads, one 2,048-token slot, F16 KV and greedy generation.
The original model template was rendered directly because the native chat
adapter drops its nested language fields. Exact source, template, token
round-trip, model identity and termination checks passed. The first load stopped
before inference on a public/runtime template hash difference; it was confirmed
to be only one trailing newline, with identical rendered prompts.

All 16 direct Japanese-to-Thai requests and 32 stages of one English-bridge
comparison completed normally. Both routes fail material meaning checks. Direct
translation changes Ren's role and loses sixth sense; the bridge reverses a
passive confession, changes part-time work into volunteering and reverses the
hospitalized brother. Production remains Hy-MT2 Q8. See `local-model/QUALITY.md`
and the private `translation-next/translategemma-trial-verified/` and
`translategemma-pivot/` evidence for the reviewed outputs.

Logged GPU model/KV/compute buffers total 2,558.14 MiB; logged host model/output/
compute buffers total 526.96 MiB. These exclude other runtime allocations.
A point sample during the bridge observed approximately 960 MiB process working
set and 756 MiB available physical RAM; it is not a peak-memory measurement.
Translation-only timings do not establish matched performance or OCR
co-residency. Both trial processes exited. The QA build remains unchanged, and
no title, live flicker behavior or complete reading session is newly accepted.

### Index publication and qualified ink preservation, 2026-10-08

A fresh native automation attempt still fails before task code; the current
sandbox log records Windows error 32 on the locked `node_repl.exe`. Offline
renderer work reproduced two additional defects without starting OCR or a model.

An eligible index with all twelve translations ready used ordinary placement
during its last progressive update, then switched to specialized index placement
for identical final inputs. Every caption changed from 12 to 18 DIP; 4,864 pixels
changed. Index eligibility now depends on actual readiness, without the extra
final-call flag. The same-renderer progressive/final outputs match the fresh
final render exactly. A genuinely pending entry still defers the index panel
and preserves every source pixel; its previous output is unchanged. This does
not remove the earlier transition when the last missing translation first
becomes available. Red/green evidence is in
`.cache/reading-10/index-publication/`.

Auto also accepted positively measured black ink and then replaced it with
white through the generic contrast fallback. With an outline or shadow enabled,
measured black ink now retains its contrasting light treatment. Unknown ink or
an explicit no-effect setting retains the previous light-text fallback on dark
paper. Paired black/white/uncertain controls check actual text colors, black
interiors and light outline pixels, ordinary weight, independent source-ink and
halo removal, exact border/artwork preservation and explicit Bold/Coral styles.
The no-effect control also checks the actual text effect is null. This is not a
new source-weight, narration or outline classifier. Evidence is under
`.cache/reading-10/ink-preservation/`.

The final full 14-view replay passes, including both new regressions. The full
session/navigation suite passes. Real captures 04 and 39 remain pixel-identical
to their previously accepted fixed-text renders (`56A8660028C6` and
`17707AFF9AE7`); the thin threat treatment in 39 remains unresolved. Restoring
the older gradient-to-narration weight rule was rejected because background
variation does not establish source role or weight.

A separate ordered-boundary experiment for open greeting 11 was also rejected.
It separates the original margin controls, but a bounded white page supplies
continuous flanks around unrelated margin text and falsely proves membership.
The new counterexample and assertion are in
`.cache/reading-10/boundary-continuity/REJECTED.md`. No open-chain fallback was
promoted, and both source scales remain unresolved.

The self-contained Release QA build was republished to `artifacts/auto-layout-app`.
Its DLL SHA256 is
`069fd279fc0eb7478dd2865eecca6840d3ffc1fab1c2df16be486f6971c0cf6d`.
OCR and translation worker hashes are unchanged. The normal launcher still
selects `artifacts/app`. The existing NU1900 feed and WPF manifest warnings
remain; diagnostic processes exited. Live compositor flicker, translation
fidelity, remaining container/style coverage and all ten reading sessions remain
unaccepted.

### Source polarity correction and native QA blocker, 2026-10-08

Nearest-neighbor inspection of original capture 39 corrects an earlier private
audit's interpretation: the threat's glyph centers are white with dark outlines.
The saved white caption does not demonstrate a source-ink polarity error; its
source-weight treatment remains unresolved. The other two outlined passages
have dark centers and light outlines, but their covers are unresolved and their
captions use margins. They do not exercise the qualified local-ink path. Original
pixel evidence is retained in
`.cache/reading-10/ink-preservation/polarity-audit/`; the private checkpoint was
corrected. No renderer change follows from the mistaken polarity diagnosis.

A separate synthetic sampler audit rejects lowering the contrast threshold from
64 to 32 or 16: both recover black H interiors on gray-32 paper, but classify
white letters' dark counters or thick halos as black ink. The existing gray-100
O control already exposes the dominant-color method's limit. These pixel-only
controls do not establish source-cover qualification or a capture-39 failure.
Their source-mask assertions pass; evidence is in
`.cache/reading-10/ink-preservation/dark-paper-audit/`. No threshold was changed.

Native runtime initialization still fails after the supported reset. The latest
sandbox log records Windows error 32 while opening the locked `node_repl.exe`
for runtime access validation, before task code executes. A Codex restart is
pending. The QA DLL remains `069fd279fc0eb7478dd2865eecca6840d3ffc1fab1c2df16be486f6971c0cf6d`;
the existing passing replay/session results remain the latest verification.
There is no new live reading or compositor-flicker evidence.

### Resumed live QA and cropped source sizing, 2026-10-12

Native Comet automation is working again. The Japanese-to-Thai Auto overwrite
session traversed the chapter through its closing scene, including short scroll
reversals and a 100%-90%-100% zoom round trip. Of 28 requested exports, 27 pass
artifact integrity checks; the first has an empty layer while maximized controls
exclude the capture area. Neither that setup artifact nor an export request that
captured the preceding view establishes a rendering defect. Translation meaning,
connected-passage placement and missed sound effects still prevent acceptance.

The same intact reaction lettering shrank from 42 to 19 DIP when its balloon
reached the top edge. Its conservative lettering cover sampled 31 pixels at
RGB 254 among white pixels, failing an exact-white sizing gate. That gate now
tolerates one RGB level without changing the source cover. The focused regression
fails with the old condition and passes with the fix, including darker/tinted
controls and unchanged exterior pixels. Identical-input old/new replays preserve
all cover geometry and placement outcomes: the clipped reaction returns to
42 DIP, while its other captions remain unchanged. The preceding view's body
median rises from 20 to 21 DIP and two captions rewrap. Both reactions remain
42 DIP; matching visible source and caption ink height remains separate work.

The full 14-case renderer replay and session/navigation suite pass. The isolated
QA build includes temporary, opt-in transition tracing for the reader's newly
reported flicker; it is not a flicker fix or a timing benchmark. Its DLL SHA256 is
`995F06AE69557EBCD5055E4C70CBE38883CE67A2E8295A44D4E64A30F5CA2E89`.
The normal launcher is unchanged. Evidence and test logs are under
`.cache/reading-10/live-20261012/`; live transition traces are under
`.cache/live-qa/`. No chapter or ten-session reading gate has passed.
