# Reading quality and performance improvement plan

Draft, 2026-10-12. Improve Japanese-to-Thai reading on the existing Windows
machine by resolving caption flicker and meaning errors, then reducing delay
and memory pressure without losing source coverage or readable placement.
Processing remains local. This plan continues the existing ten-manga objective.
The October 12 design update adopts whole-passage translation followed by natural
Thai distribution across connected bubbles, broadens automatic caption styling,
and evaluates a measured Rust acceleration path.

## Starting point

The latest live chapter exposed wrong names and grammatical roles, reversed
meaning, duplicated connected-passage translations, missed sound effects, and
degraded margin placement. No chapter has passed the full reading gate.
The captured punctuation size jump has a validated fix. Its separate visible
glyph-size mismatch and the reader's repeated flicker remain unresolved.

The temporary trace observed a short-scroll suspension of about 1.25 seconds
and a larger movement with first captions after about 2.94 seconds and complete
captions after about 5.71 seconds. These are individual instrumented samples,
not performance baselines. Whole-window visibility cannot detect every
individual-caption blink, reflow, or compositor interruption.

Keep the improvements already demonstrated: OCR FP16, Q8 translation KV cache,
disabled unused server RAM prompt cache, bounded translation caching, caption
reuse, and the existing layout/publication fixes. Q4/Q6 weight trials and the
tested TranslateGemma routes failed meaning checks; they are not accepted
shortcuts to lower latency or memory use.

Evidence: [live reading record](../reading-10-manga.md),
[performance record](../performance-0.2.0.md),
[translation trials](../../local-model/QUALITY.md), and
[existing implementation record](../implementation-plan.md).

## Work sequence

| Milestone | Work | Evidence required to finish |
| --- | --- | --- |
| 1. Establish a shared baseline | Freeze the diagnostic scenes and unseen evaluation scenes; measure time, memory, and reading quality on one identified build. | Repeatable scenarios, separate stage measurements, and an independently reviewed error inventory. |
| 2. Resolve flicker | Match the reader's symptom to input, capture, publication, individual-caption changes, or compositor behavior; fix the reproduced cause. | The original failing sequence passes, stationary captions remain steady, navigation stays aligned, and Stop rejects late results. |
| 3. Repair translation and presentation | Translate connected passages once, distribute Thai naturally across their visual blocks, improve OCR, and generalize source-derived caption styles. | Known failures and unseen controls pass independent meaning, reading-order, styling, and placement review. |
| 4. Reduce delay and memory | Optimize unnecessary pixel work, frame copies, and duplicate inference; compare a small Rust kernel only if profiling justifies it. | Matched comparisons improve the selected metric without quality, stability, or resource regressions. |
| 5. Qualify the release candidate | Run sustained reading and all ten complete chapters on the final build. | Every required reading criterion passes; temporary diagnostics are removed or disabled and the build is reproducible. |

After milestone 1, stability diagnosis and translation evaluation can proceed
in parallel. Memory profiling can accompany both. Serialize heavy local model,
OCR, replay, and live-app experiments on this machine to avoid contention.
Integrate changes individually so their effects remain attributable.

## Establish the baseline

Use a compact fixed set of scenarios: a stationary view, a short scroll and
reversal, a larger page movement, zoom, connected and clipped passages, a dense
view, textured lettering, and Stop during processing. Keep cold startup, warm
uncached work, and cached revisits separate. Record build identity, source hashes,
capture size, DPI, zoom, model/runtime configuration, and concurrent resource use.

For each scenario, measure navigation-end to first matching caption and to
complete captions. Attribute time to input quieting, capture, pixel comparison,
scroll verification, detection, recognition, translation, layout, and publication.
Also measure source scrolling with translation off and on. Saved PNG exports
run separately from timing trials. Use repeated, alternating baseline/candidate
runs and report sample counts, median, p95, and worst observed delay. P95 means
95% of measured samples are at or below that value.

Sample the app, OCR worker, and translation worker separately: physical working
set, private commit, managed allocations and garbage collection, GPU allocation,
and whole-machine available memory. Include paging and GPU-budget pressure;
private commit is not physical RAM use. Reuse the existing measurement harnesses.
For managed runtime telemetry, use a compatible version of
[Microsoft's dotnet-counters](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-counters),
with focused traces only when counters identify a problem.

Freeze a translation regression set from the observed errors and a separate
holdout from unseen chapters. Start with approximately 100 reviewed passages,
including at least 30 held out of prompt/model tuning. Include contrasting
examples of names, speaker/recipient roles, passive voice, negation, numbers,
relationships, idioms, and connected thoughts. Evaluate three inputs separately:
verified Japanese text, actual OCR output, and the complete rendered view.

## Resolve the reported flicker

Extend the existing bounded trace only as needed to correlate caption identity,
text, geometry, style, and visibility changes with navigation and capture
generations. Match a recorded interval to the reader's observation. Preserve
capture exclusion; native screenshots omit the caption layer, so acceptance
also needs direct observation or a recording that can actually show it.

Use the evidence to select the repair:

- If input causes unnecessary suspension, correct input scoping or classification.
- If stationary capture pixels repeatedly invalidate captions, reproduce the
  changed pixels and correct capture/comparison behavior while retaining real
  source-change detection.
- If progressive results replace or move valid captions, preserve accepted
  passage identity and commit the affected changes consistently.
- If the caption tree stays stable while visible output flashes, investigate
  WPF/window composition instead of changing OCR or translation.

Do not equate a shorter timeout with a flicker repair. Source matching,
cancellation, generation checks, and artwork protection remain mandatory.
Keep a regression that fails on the actual cause, test original navigation and
layout-failure cases, and remove temporary tracing after diagnosis.

## Repair translation and presentation

Prioritize meaning errors over stylistic polish: a name becoming an ordinary
word, the recipient becoming the actor, praise becoming an insult, an affirmative
answer becoming a question, and repeated or omitted clauses. Score fluency
separately so natural Thai cannot compensate for an incorrect proposition.

Use whole-passage translation followed by natural distribution across visual
blocks as the design direction. Earlier whole-passage model trials failed meaning
checks, so this architecture still requires a model/prompt combination that
preserves the complete thought. Evaluate a source-derived name glossary with
readings and confidence separately against unseen names and name/common-word
ambiguities. Avoid title-specific replacement rules or putting expected answers
into the prompt. Include model, prompt, and glossary identity in affected cache
invalidation if those experiments are adopted.

If controlled context and scope changes cannot meet the meaning gate, evaluate
a bounded model shortlist on verified Japanese before attempting integration.
Require quality, OCR/model co-residency, and matched latency results before
promotion. Do not repeat rejected configurations without a new hypothesis.

Handle detection and recognition failures independently: sound effects,
stylized/textured text, voiced marks, furigana, crop context, and scroll-position
variation. Compare human annotations with actual detected regions; a list of
successful translations cannot expose text that was never detected.

For connected, open, and clipped containers, recover one correctly associated
caption per intended visual block without joining unrelated speakers. Preserve
source lettering until replacement is qualified. Check cover completeness,
artwork/border preservation, local placement, Thai line breaking, and visible
glyph dimensions independently. Keep the validated size fix and its darker/tinted
controls; extend source-scale calibration only with paired visual evidence.
Check source-derived weight and hierarchy, titles, and small asides separately
from font size. Run the saved shared-paper, artwork-notch, and crop-edge negative
controls before accepting container grouping changes.

### Translate the complete thought and then place it

The existing [Auto layout design](../auto-layout-redesign.md) translates each
block with shared passage context. The new direction replaces that generation
step for confirmed passages: treat the connected text as complete sentences,
produce one coherent Thai rendering, then distribute its phrases across the
original visual blocks. Keep the existing distinction between a passage and its
visual blocks; recognition-only crop splits do not create more bubbles.

```mermaid
flowchart LR
    A[Ordered source blocks in a confirmed passage] --> B[Translate the complete thought once]
    B --> C[Choose natural Thai phrase boundaries]
    D[Lobe interiors and source emphasis] --> C
    C --> E[Measure and fit each visual block]
    E --> F[Publish the complete passage together]
```

1. **Confirm the passage.** Use observed connections, reading order, and sentence
   continuity. Proximity or shared white paper alone cannot combine independent
   speakers. Preserve block identities, punctuation, and source emphasis. Do not
   invent an unseen continuation when part of the passage is clipped. Track text
   completeness separately from container completeness: a clipped border can
   still contain the whole source sentence.
2. **Generate one canonical translation.** Supply every recognized block in the
   passage in order. Preserve names, actor/recipient roles, negation, and every
   proposition. Other bubbles on the captured view remain separate requests.
3. **Choose natural breaks in that translation.** Prefer clause and phrase
   boundaries that preserve the buildup, reaction, or punchline. Thai word order
   may differ from Japanese; source-character counts and lobe area are not
   translation boundaries. Consider block association and safe capacity together.
   A Thai phrase can move to another lobe of the same continuous thought; each
   bubble need not independently translate its Japanese fragment or contain a
   complete sentence. Preserve the passage's established reading order.
   Explore boundary suggestions against fixed Thai text before introducing a
   second model call; any such call must be bounded and included in latency tests.
4. **Fit without changing the meaning.** Measure candidates with the existing
   Thai layout path. Adjust boundaries, line breaks, and allowed width before
   reducing the shared body size within existing limits. Never independently
   retranslate or shorten a bubble just to fill it. If natural distribution cannot
   fit, preserve the full translation in an associated readable fallback and
   record the local-placement failure.
5. **Validate and publish as one passage.** Require exactly one occurrence of
   every translated phrase, correct reading order, valid block association, and
   no lost words or marks. Compare the concatenated fragments with the canonical
   text, allowing only defined layout separators; that structural check does not
   establish semantic accuracy. Publish a passage's captions together while
   unrelated ready passages can still appear progressively.

Keep the existing indexed plain-text response protocol for the first experiment;
submit one job per complete confirmed passage rather than requesting per-bubble
JSON. Reuse the current group fitter, Thai word boundaries, deferred groups, and
canvas commit. Update session readiness so a final OCR result cannot silently
turn an incomplete declared passage into a complete one. Bound passage input and
output sizes explicitly; report over-budget work rather than dropping clauses.

Cache translation by the ordered source passage and translation configuration.
Cache its distribution separately by text, source associations, style, and
available geometry. A zoom or font change should normally trigger fitting only;
newly recognized source text invalidates the passage translation. Preserve
generation checks and source verification when a clipped sibling reappears.
Pure scrolling should move the accepted captions without repartitioning their
text. Do not use screen-coordinate passage IDs as semantic cache identity.

First validate distribution using independently reviewed canonical Thai, then
test the model and complete pipeline on unchanged Japanese sources. Start with
two- and three-lobe chains, unequal lobe sizes, Thai/Japanese word-order
differences, emphasis in one lobe, and the known duplicated ending. Include
independent adjacent speakers and partially visible chains as negative controls.
Review complete meaning and natural reading separately from geometric fit.
Reuse the existing Thai segmentation and shaping: Unicode distinguishes legal
break opportunities from width-based fitting, and Thai can require language-
specific boundary analysis. [Unicode line breaking](https://www.unicode.org/reports/tr14/)

### Broaden automatic caption styling

The pink-yellow case already has a narrow source-derived treatment.
[DisplayLettering](../../src/Translumo/Local/DisplayLettering.cs) recognizes
yellow/white lettering on red or pink bands, samples its fill and outline, and
renders a gradient and stroke/halo. Its color and geometry thresholds deliberately
restrict coverage. This is a useful starting point for broader source styling;
it does not identify arbitrary fonts or qualify arbitrary artwork reconstruction.

Extend [CaptionStyle](../../src/Translumo/Local/CaptionStyle.cs) and the existing
renderer in small deliveries:

| Delivery | Automatic behavior | Required evidence |
| --- | --- | --- |
| A. General lettering treatment | Infer solid foreground, contrasting outline, relative stroke weight, and source-relative scale across ordinary dialogue, narration, reactions, titles, and small asides. | Separate lettering from paper, borders, and artwork; use paired ordinary/emphasized examples. |
| B. Thai typeface matching | Choose among a small set of installed, verified Thai-capable faces with suitable regular, formal/serif, rounded, handwritten, or heavy display appearance. | Check the actual translated glyphs and tone/vowel marks; use the readable default when a suitable face is unavailable. |
| C. Rich display treatment | Generalize supported two-color gradients, outline thickness/color, and simple shadow or halo; then assess modest whole-run rotation where source evidence warrants it. | Each added treatment needs positive examples, artwork negative controls, and live readability checks. |
| D. Emphasized phrases | Preserve colored or heavier words inside a passage after source-span and Thai-phrase association are reliable. | Align the meaning of the emphasized phrase; never transfer a color by proportional Japanese/Thai character offsets. |

Infer each property separately. Reliable color evidence does not imply reliable
font identity, role, or permission to cover the background. Style describes the
source lettering's visual character; it should not guess an emotion from the
translation or treat every dark background as narration. Preserve deliberate
emphasis within a passage while keeping ordinary body blocks consistent.
The saved color example also has blue and pink/red phrases within ordinary
dialogue and yellow/white heading runs. A single style for the whole text region
cannot reproduce those distinctions; delivery D must preserve them explicitly.

Retain explicit user choices, including explicit Normal weight or black text,
instead of confusing them with unspecified defaults. Preserve that distinction
through settings, style resolution, and cache keys, with a defined migration
for existing settings. Use the current WPF text
path for Thai shaping and font measurement. Avoid separating combining marks or
imitating vertical Japanese by stacking individual Thai characters. WPF already
provides international text layout and OpenType services; a new shaping engine
is not required for this first delivery.
[Microsoft text formatting](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/advanced-text-formatting)
Fit the actual glyph, Thai mark, outline, and halo bounds as well as the text
advance so added decoration cannot clip marks or cross the protected artwork.

Qualify the source cover independently. When a font/color match is confident but
background reconstruction is unsafe, preserve the source artwork and provide a
readable associated caption. Broader style detection must not widen the existing
pink-yellow cover mask indiscriminately.
Resolve one source-derived treatment for ordinary, display, and fallback paths.
Reuse existing masks and estimates; distinguish glyph interiors from outlines,
halos, paper, and artwork before sampling color or normalized stroke weight.

Analyze small source regions once and cache the accepted treatment against source
identity. Retain it through verified scrolling; remeasure for zoom or font changes.
Do not resample a new style on every caption update. Use confidence thresholds
that keep uncertain estimates from alternating between styles, and bound retained
pixel/mask bytes. Include style analysis, text measurement, and effect drawing in
the timing and memory baseline.

Expand existing color-style and replay checks with unseen colored lettering,
black/white outlined narration, body versus shout pairs, small asides, titles over
artwork, textured sound effects, unavailable fonts, explicit overrides, and clipped
or zoomed copies of the same text. Require intact Thai marks, readable contrast,
correct hierarchy, protected artwork, and no style flicker in live reading.

## Reduce delay and memory pressure

Optimize in this order, promoting only measured improvements:

1. **Remove repeated frame work.** Count full-frame copies, retained bitmaps,
   snapshot conversions, hashing, and region comparisons. A single 3840 by 2160
   BGRA buffer is about 31.6 MiB. Reuse safely owned unchanged data and release
   obsolete generations promptly. Any no-new-frame fast path must still handle
   target changes, navigation, capture recovery, and newly visible source text.
2. **Keep expensive pixel analysis off the UI thread when justified.** Profile
   comparison, scroll proofs, and cold cover analysis. Move pure work only after
   defining frame ownership and cancellation; keep WPF measurement/publication
   on its required thread. Preserve existing pixel and layout results.
3. **Avoid redundant inference.** Audit the existing OCR, passage, translation,
   and caption reuse paths. Investigate exposed-area recognition with enough
   context for clipped and connected passages. Do not skip a rescan simply
   because retained text matches: the observed short scroll revealed more regions.
4. **Tune existing concurrency within a measured budget.** Compare supported
   one-slot and four-slot translation modes under matched conditions with OCR
   resident. Add other slot counts only if results justify the protocol and test
   changes. Measure first-caption delay as well as throughput. Audit cache bytes
   and frame retention before increasing caches or workers.
5. **Evaluate worker lifecycle deliberately.** Measure Stop, idle, restart, and
   close. Release session-owned frames and tasks; compare retaining warm workers
   with unloading idle workers, including restart cost. Do not force collection
   or unload/reload models on every scroll.

The machine record describes roughly 14 GiB of host memory and a 6 GiB GPU.
Set app resource budgets from current measured peaks with OCR, translation, and
Comet together. Under pressure, bound the app's own work and retained data;
never assume closing unrelated applications is the optimization. Smaller models,
lower precision, shorter context, and smaller output limits must pass the same
meaning and completeness gates as the baseline.

The upstream [llama.cpp server documentation](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md)
describes slot, context, cache, and metrics controls. Verify every proposed
option against the project's pinned executable before using it; this plan does
not require a runtime upgrade.

### Evaluate a focused Rust component

The [Rust feasibility research](rust-performance-feasibility.md) recommends
keeping WPF, Thai layout, and the existing native inference runtimes. Translation
already executes in llama.cpp/CUDA; OCR already executes in ONNX Runtime with
device I/O binding. Rewriting their orchestration alone cannot be assumed to
reduce model memory or inference time.

The first concrete candidate is the scRGB-to-BGRA conversion in
[DesktopDuplicationCapture.ReadStaging](../../src/Translumo/Local/DesktopDuplicationCapture.cs).
It currently copies rows through managed staging arrays. Confirm this conversion
is active and material in normal reading before prototyping; other capture paths
may receive no benefit. First remove avoidable copying in C#, then compare an
equivalent Rust DLL using the same algorithm and borrowed buffers. Keep capture
lifecycle, cancellation, and WPF rendering in their current owners.

The comparison must include interop overhead, exact color parity, allocations,
whole-capture latency, and source stutter with OCR and translation resident.
Identical buffers can mean no Rust memory advantage. Adopt the DLL only for a
repeatable useful gain over optimized C#, with a C# fallback and no quality or
stability regression. A full rewrite is outside the recommended implementation
sequence; model, paging, and navigation bottlenecks need their own remedies.

## Proposed acceptance targets

These are initial engineering targets, not achieved results or latency promises.
Confirm their feasibility after milestone 1; record any revision explicitly.
Safety, meaning, and completeness requirements do not relax to meet speed goals.

| Area | Target |
| --- | --- |
| Stationary stability | Zero unexplained caption flashes or reflows during a 5-minute stationary check after completion. |
| Navigation correctness | Zero stale or misaligned captions and zero late publications after Stop in at least 30 mixed navigation/Stop trials. |
| Cached short scroll | P95 matching-caption restoration at or below 500 ms after source motion ends. |
| Warm ordinary view | P95 first matching caption at or below 1 second; complete captions at or below 3 seconds for the fixed 1-to-8-region scenario. |
| Dense views and cold start | Establish separate baselines; seek at least 25% reduction in warm dense-view p95 completion, with no worse first-caption tail or quality. Report cold startup separately. |
| UI work | Preserve the existing renderer-only 16.67 ms median repeated-view target; measure source stutter independently. |
| Memory | No sustained upward trend across a 30-minute forward/back reading loop after cache warmup; no cumulative frames, tasks, workers, or GPU allocations across 10 Start/Stop cycles. |
| Resource headroom | Initial goal: at least 1 GiB available host RAM and 512 MiB free GPU memory under the matched normal workload, with no sustained paging or GPU-budget spill attributable to the app. Set the app's budget after measuring other resident use. |
| Translation meaning | Zero critical role, negation, relationship, numeric, or proposition-loss errors on the frozen regression and holdout sets; zero duplicated passage clauses. Track lesser wording errors separately. |
| Connected bubbles | One complete passage translation distributed into natural Thai phrases, with no dropped or duplicated content, incorrect speaker association, or forced character-count splits. Check meaning, reading rhythm, and fit separately. |
| Automatic style | Source-supported typeface character, weight, color, outline, and relative emphasis across the expanded scene matrix; intact Thai marks, respected user overrides, protected artwork, and stable style during navigation. |
| Source and visual quality | All required passages in the annotated acceptance scenes detected, recognized, translated, and legibly associated; no artwork damage, missing replacement text, or unexplained size jumps. |
| Reading acceptance | Ten distinct complete chapters pass source coverage, meaning, placement, navigation, zoom, and Stop checks on the final candidate. |

The cached-scroll target depends on the existing 450 ms input quiet gate and
subsequent capture observations. Measure their overlap and contribution before
choosing a repair; faster rendering or translation alone may not reach 500 ms.
Any scheduling change must retain evidence that the source has settled.

Passing a finite translation set is a regression gate, not a guarantee for all
Japanese text. Sustained live reading remains necessary. A margin fallback may
preserve readability but cannot count as a local-typesetting pass where that
scene requires local placement.

## First implementation batch

1. Finish matching the reported flicker to an observed sequence, including
   individual-caption changes; preserve the failing case before editing behavior.
2. Freeze the semantic regression/holdout split and produce one baseline report
   containing stage timings, source coverage, meaning verdicts, and memory peaks.
3. Repair the first reproduced flicker cause. In parallel, run one bounded
   whole-passage translation and distribution experiment. Extend automatic style
   evidence on saved scenes, beginning with solid color, weight, outline, and
   scale. Profile frame copies and allocations without changing model precision
   or adding workers; use the result to decide whether a Rust comparison is useful.

Then choose the next optimization from measured cost. Each change carries its
reproduction, focused regression, relevant existing checks, before/after results,
and a live recheck of the affected scenes. Finish with diagnostic cleanup,
final-build identity checks, full reading qualification, and release verification.
Dates and speedup estimates follow the baseline and confirmed causes.
