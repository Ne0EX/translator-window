# Local manga reading implementation specification

Prepared 2026-10-13. Code checkpoint: 2e1f7b4bd261c2ae9ac109fcdeabc3362a33aff9
on local-translator. This specification replaces the earlier improvement-plan
draft and defines the remaining work; it does not claim these features pass today.

Publication status: published as [GitHub issue #19](https://github.com/Ne0EX/translator-window/issues/19)
on 2026-10-13, with seventeen linked task issues (eleven new and six updated).
The parent and all tasks carry the ready-for-agent label; task prerequisites and
promotion gates still apply.

## Problem Statement

Repeated caption flicker interrupts the reader. Connected bubbles can repeat
clauses or change who acted on whom. Names, relationships, negations, and details
can be mistranslated. Sound effects and stylized lettering can be missed or
recognized incorrectly. Captions can lose local association, visual hierarchy,
or the source lettering's character. Delay and memory pressure on the existing
laptop make the reading experience less reliable.

The current app already has local OCR and translation, passage metadata, block
translation with passage context, source verification, group fitting, caption
reuse, Thai segmentation, a narrow colored-lettering treatment, and replay/session
checks. The captured punctuation size jump has a validated fix. Those improvements
are the implementation baseline. Flicker, visible glyph matching, semantic quality,
broader styling, and full reading acceptance remain open. Zero complete chapters
have passed the full reading criteria.

## Solution

Provide steady, coherent local Japanese-to-Thai manga reading on the existing
Windows machine. Translate each confirmed connected passage once, then distribute
natural Thai phrases across its visual blocks. Publish each passage consistently,
retain its accepted layout during verified scrolling, and reject stale results
after navigation or Stop.

Extend automatic caption styling beyond the pink-yellow example to typeface
character, weight, scale, foreground, outline, supported gradients, and meaningful
phrase emphasis. Preserve Thai readability and source artwork. Reduce repeated
pixel work, frame retention, and inference. Evaluate a small Rust component only
when profiling and comparison with optimized C# show a useful benefit.

## User Stories

1. As a reader, I want completed captions to remain steady on a stationary view, so that flashes do not interrupt reading.
2. As a reader, I want captions to follow verified scrolling without changing wording or line arrangement, so that I keep my place.
3. As a reader, I want stale captions hidden when the source changes, so that translations never attach to the wrong artwork.
4. As a reader, I want matching captions restored promptly after navigation, so that movement does not create long pauses.
5. As a reader, I want zoom and capture changes handled correctly, so that captions remain aligned and readable.
6. As a reader, I want Stop to remove captions and reject late results, so that the session ends immediately from my perspective.
7. As a reader, I want connected bubbles interpreted as one whole thought, so that incomplete Japanese fragments retain their context.
8. As a reader, I want natural Thai phrases distributed across bubbles, so that the passage reads fluently in its intended order.
9. As a reader, I want Thai word order respected across connected lobes, so that literal source-fragment boundaries do not distort the translation.
10. As a reader, I want every translated phrase retained exactly as intended, so that splitting never duplicates or drops meaning.
11. As a reader, I want independent speakers kept separate, so that nearby bubbles do not become one invented conversation.
12. As a reader, I want incomplete source text treated explicitly, so that the app does not invent unseen continuation.
13. As a reader, I want a connected passage displayed consistently, so that new and old sibling captions never mix.
14. As a reader, I want unrelated ready passages shown progressively, so that one difficult passage does not delay the entire view.
15. As a reader, I want names and their readings preserved, so that people are not translated into ordinary words.
16. As a reader, I want actors, recipients, relationships, negation, numbers, and details preserved, so that natural Thai remains faithful.
17. As a reader, I want OCR and translation errors distinguished, so that improvements address the actual cause.
18. As a reader, I want required sound effects and stylized lettering included, so that important scene information is not missing.
19. As a reader, I want voiced marks, furigana, and crop context handled reliably, so that recognition does not change after a small scroll.
20. As a reader, I want captions inside their intended bubble or permitted local area, so that association with the scene is immediate.
21. As a reader, I want complete source lettering covered only when a readable replacement exists, so that residual Japanese does not compete with Thai.
22. As a reader, I want borders, faces, connectors, and illustrated insets preserved, so that translation protects the artwork.
23. As a reader, I want complete associated fallback captions when local placement fails, so that difficult geometry does not hide meaning.
24. As a reader, I want dialogue, titles, shouts, and small asides to retain their hierarchy, so that emphasis survives translation.
25. As a reader, I want suitable Thai fonts matched to source appearance, so that captions fit the manga's visual character.
26. As a reader, I want Thai vowels and tone marks displayed correctly, so that decorative fonts stay readable.
27. As a reader, I want source colors, outlines, and supported gradients reproduced, so that expressive lettering works beyond one special case.
28. As a reader, I want colored or heavier phrases attached to their Thai meaning, so that emphasis stays on the intended words.
29. As a reader, I want uncertain style estimates to remain consistent, so that partial views do not cause style flicker.
30. As a reader, I want explicit font, Normal weight, black foreground, and no-effect choices respected, so that Auto honors my preferences.
31. As a reader, I want settings migration and missing-font fallback, so that updates preserve a usable configuration.
32. As a reader, I want warm views and revisits to appear faster, so that I do not wait repeatedly for the same work.
33. As a reader, I want smooth source scrolling while translation runs, so that processing does not interrupt navigation.
34. As a reader, I want memory use to stabilize during sustained reading, so that the app does not exhaust the machine over time.
35. As a reader, I want repeated Start and Stop cycles to release obsolete work, so that sessions do not accumulate frames or workers.
36. As a reader, I want processing to remain local, so that captured images and recognized text stay on my computer.
37. As a reader, I want speed improvements to preserve meaning and artwork, so that faster processing stays trustworthy.
38. As a reader, I want Rust adopted only after a useful measured gain, so that extra complexity provides a real benefit.
39. As a maintainer, I want an identified baseline and repeatable scenarios, so that each change's effect is attributable.
40. As a maintainer, I want tests at existing reading-behavior boundaries, so that refactoring does not break incidental assertions.
41. As a maintainer, I want known failures separated from unseen evaluation examples, so that fixes do not merely memorize scenes.
42. As a reader, I want ten distinct complete chapters checked on the final candidate, so that a few screenshots do not substitute for working reading.

## Implementation Decisions

### Architecture and contracts

1. Retain the Windows .NET/WPF host, existing workers, native inference runtimes, and local processing. Preserve accepted FP16 OCR, Q8 weights/KV, bounded caches, source checks, and the validated source-size fix.
2. Keep passages distinct from visual blocks. Recognition-only crop splits do not create bubbles; proximity or shared paper does not establish one thought.
3. Extend passage assembly with ordered members, exact recognized text, grouping evidence, source-text completeness, container completeness, and content revision. A clipped border may contain a whole sentence; unseen or unreadable clauses cannot count as complete.
4. Change translation's work unit to one complete confirmed passage. Retain indexed requests/results, cancellation, protocol draining, and bounded work. Return one plain Thai result rather than per-bubble JSON.
5. Preserve canonical Thai independently of layout. Distribution uses ordered contiguous spans whose concatenation retains the canonical text. Thai phrases may move between lobes of the same thought without independently translating each Japanese fragment.
6. Reuse Thai word/grapheme boundaries and real font measurement. Prefer natural phrase boundaries, then evaluate bounded fit candidates. Word segmentation is not a semantic parser. Try boundaries and permitted widths before reducing shared size; preserve the 12-DIP floor and never shorten or retranslate a bubble to fit.
7. Retain complete associated fallback text or visible source with an explicit placement failure when natural local distribution fails. A margin result is not a local-typesetting pass.
8. Separate translation and layout caches. Translation identity includes ordered source, languages, scope, model/prompt, and any adopted glossary revision; layout also depends on canonical Thai, ordered geometry, font/style, and scale/DPI. Screen coordinates are not semantic identity.
9. Stage and commit all captions of a passage together through the existing publication mechanism. Other passages remain progressive. Preserve accepted distributions and styles through verified scrolling; recompute only for relevant changed inputs.
10. Evaluate verified Japanese, actual OCR, and complete rendered scenes separately. Freeze approximately 100 reviewed passages, including at least 30 held out from tuning. A glossary may supply source-derived names/readings with provenance, never fixture answers or invented relationships.
11. Whole-passage generation is the design direction, not proof of meaning. Run bounded hypotheses and independent review. Previously rejected precision/model routes remain rejected without new evidence. A failed candidate records a no-go and cannot satisfy the release's meaning requirement.
12. Resolve one source-derived treatment across ordinary, display, and fallback rendering. Infer font character, foreground, outline, normalized weight, scale, and supported effects with confidence per property. Distinguish glyph interiors, outlines, halos, paper, and artwork.
13. Preserve explicit-versus-Auto provenance through settings, resolution, and caches, including Normal, black, and None. Define migration without silently changing reader choices.
14. Match appearance to a small set of installed, verified Thai-capable font categories. Check actual Thai marks, punctuation, numbers, and mixed Latin; keep a readable default when a category is unavailable. Exact source-font identification is unnecessary.
15. Generalize solid colors and outlines first, then supported gradients, halos/shadows, and justified whole-run rotation. Fit effects and Thai marks as well as text advances. Preserve horizontal Thai instead of stacking individual characters.
16. Apply phrase emphasis only when source-span evidence maps to meaning in canonical Thai. Proportional character offsets are invalid. Uncertain correspondence retains a consistent readable style and records the unreproduced emphasis.
17. Qualify covers independently from style and placement. Preserve shared-paper, artwork-notch, darker/tinted, and crop-edge controls. A reliable color estimate does not justify reconstructing arbitrary artwork.
18. Profile input quieting, capture, comparison, scroll verification, detection, recognition, translation, layout, and publication. Separate cold, warm uncached, cached, and dense scenarios; exports run outside timing trials.
19. Audit real frame allocations, ownership, copies, and retained bytes. Remove unnecessary work and duplicate inference; move only proven pure CPU work off the UI thread. Reuse current caches, shared-memory transport, and background capture.
20. Compare existing one-slot/four-slot modes with OCR and Comet resident. Fewer requests do not reclaim already allocated four-slot KV memory. Bound admission, cache bytes, and lifecycle retention; avoid per-scroll model unloading or forced GC.
21. Evaluate Rust only after optimized C#. The initial candidate is scRGB-to-BGRA conversion if active and material. Keep capture lifecycle and WPF in their current owners; include interop overhead and exact color parity. A full rewrite requires separate evidence.
22. Serialize heavy live-app, OCR, model, and replay experiments on this machine. Keep changes attributable, historical records intact, and remote-provider work deferred.

### Implementation tasks

Each task has a separate implementation specification with scope, dependencies, behavior
tests, acceptance checklist, and exclusions. Ready-for-agent means specified;
prerequisites and promotion gates still apply.

| Task | Deliverable | Prerequisites | Completion evidence |
| --- | --- | --- | --- |
| [T01](https://github.com/Ne0EX/translator-window/issues/20) | Freeze evaluation scenes and establish timing, memory, and quality baseline | Checkpoint | Repeatable stage/resource measurements and reviewed development/holdout split. |
| [T02](https://github.com/Ne0EX/translator-window/issues/8) | Reproduce and repair reported flicker | T01 | Original symptom correlated, repaired, and rechecked while stationary and navigating. |
| [T03](https://github.com/Ne0EX/translator-window/issues/21) | Make passage membership and completeness explicit | T01 | Correct order/grouping through OCR, reuse, and progress, with independent-speaker controls. |
| [T04](https://github.com/Ne0EX/translator-window/issues/22) | Translate each complete passage once | T03 | One canonical result, correct cache identity, bounded requests, and cancellation parity. |
| [T05](https://github.com/Ne0EX/translator-window/issues/23) | Meet the Japanese-to-Thai meaning gate | T01, T04 | Independently reviewed critical meanings; failed candidates never promoted. |
| [T06](https://github.com/Ne0EX/translator-window/issues/7) | Distribute canonical Thai naturally across visual blocks | T01, T03 | Lossless natural spans, readable fit, and complete fallback against reviewed Thai. |
| [T07](https://github.com/Ne0EX/translator-window/issues/24) | Publish and reuse passages consistently | T04, T06 | No mixed revisions, stale publication, or unnecessary repartition during scrolling. |
| [T08](https://github.com/Ne0EX/translator-window/issues/12) | Recover required OCR and stylized-text coverage | T01, T03 | Detection/recognition/downstream coverage against independent annotations. |
| [T09](https://github.com/Ne0EX/translator-window/issues/6) | Recover safe local placement and complete covers | T01, T03 | Correct associations, artwork protection, readable fallback, and stable source scale. |
| [T10](https://github.com/Ne0EX/translator-window/issues/11) | Generalize source-style evidence and user overrides | T01 | Consistent treatment, per-property confidence, and Normal/black/None migration controls. |
| [T11](https://github.com/Ne0EX/translator-window/issues/25) | Match Thai font character and hierarchy | T09, T10 | Qualified glyphs and body/title/shout/aside hierarchy at reading size. |
| [T12](https://github.com/Ne0EX/translator-window/issues/26) | Extend supported gradients, outlines, and halos | T09, T10, T11 | Positive/negative treatment matrix with complete effect bounds and protected artwork. |
| [T13](https://github.com/Ne0EX/translator-window/issues/27) | Preserve meaningful inline emphasis | T04, T05, T06, T10 | Correct Thai phrase correspondence without invented or duplicated content. |
| [T14](https://github.com/Ne0EX/translator-window/issues/28) | Reduce frame copying, retained memory, and measured UI pixel work | T01 | Matched allocation/timing gains without pixel or cancellation regressions. |
| [T15](https://github.com/Ne0EX/translator-window/issues/29) | Reduce redundant inference and tune worker resource use | T04, T07, T14 | Safe rescans/reuse, justified concurrency, memory plateau, and clean lifecycle. |
| [T16](https://github.com/Ne0EX/translator-window/issues/30) | Decide the Rust conversion experiment | T01, T14 | Measured adopt/no-port decision versus optimized C# with boundary and reading gates. |
| [T17](https://github.com/Ne0EX/translator-window/issues/13) | Qualify final reading and prepare release evidence | T02–T15; T16 disposition | Sustained checks and ten complete chapters pass on the exact candidate. |

After T01, flicker, passage contracts, source-style evidence, OCR diagnosis, and
memory profiling can progress independently. T06 develops with reviewed Thai
before T05 passes; promotion of integrated reading still requires semantic
qualification. T16 may finish with a documented no-port decision. Failed meaning
or source-coverage work cannot be waived by closing a task.

Reuse existing issues for navigation (T02), fitting (T06), OCR coverage (T08),
containment (T09), style controls (T10), and release qualification (T17).
Preserve the earlier planning issue as history. Existing Thai wrapping, readable
floor, anchors, replay, and qualified-color behavior remain regression gates
where implementation already exists. Remote-provider tasks remain deferred.

## Testing Decisions

### Test boundaries

Use the existing captured-view/session-to-caption flow as the principal acceptance
boundary. Fixed-text replay isolates layout and styling; complete-processing
replay exercises OCR and translation; the session harness exercises navigation,
progressive results, cancellation, and Stop. Avoid a parallel test framework.

Good tests start with source content and reader actions and assert complete text,
correct association, readable placement, protected artwork, stable presentation,
and absence of stale results. They do not assert private helper calls or internal
data structures. Fixed translations cannot establish model quality. Use small
contract tests only where malformed worker input or native buffer safety cannot
be reliably exercised through the higher boundary.

Prior art includes fourteen captured-view replays, publication-order and source-
scale controls, layout-hold/session checks, color-style controls, scroll alignment,
OCR crop/scroll checks, and reviewed model trials. Extend these with synthetic or
redistribution-safe controls. Private source images and transcripts stay local,
including during issue publication.

### Acceptance matrix

| Area | Required evidence or proposed performance target |
| --- | --- |
| Flicker | No unexplained flash/reflow in a five-minute completed stationary view; retest the reader's actual failing sequence. |
| Navigation and Stop | At least 30 mixed trials with no stale/misaligned captions or late publication. Preserve qualified two-physical-pixel drift checks under pure translation. |
| Connected passages | Every canonical span used once in order; natural two/three-lobe reading, no mixed revisions, complete fallback for impossible fit. |
| Meaning | Zero critical role, negation, relationship, numeric, or proposition-loss errors and no introduced duplicate clauses in regression and unseen holdouts; fluency scored separately. |
| OCR | All required annotated passages detected, recognized, translated, and legibly associated; each failed stage reported separately. |
| Presentation | No artwork damage, clipped marks/effects, unreadable fallback, unexplained size jumps, or guessed phrase emphasis in the qualified matrix. |
| Cached scroll | Proposed p95 restoration within 500 ms after source motion ends; first measure the existing 450 ms quiet gate and capture observations. |
| Warm ordinary view | Proposed p95 first matching caption within one second and complete captions within three seconds for fixed one-to-eight-region views. |
| Dense views and startup | Separate baselines; seek at least 25% lower warm dense-view p95 completion without worse first-caption tail or quality. |
| Rendering | Preserve renderer-only 16.67 ms median unchanged-view target; measure source stutter independently. |
| Memory/lifecycle | No sustained growth after warmup across a 30-minute reading loop; no cumulative frames/tasks/workers/GPU allocations over ten Start/Stop cycles. |
| Resource reserve | Initial goal: 1 GiB available RAM and 512 MiB free GPU memory under matched normal load, without sustained app-attributable paging/spill. |
| Rust | Exact pixels, safe boundary validation, cancellation parity, and useful improvement over optimized C# including interop/copy costs; a fast isolated loop is insufficient. |
| Final reading | Ten distinct complete chapters pass coverage, meaning, required local placement, styling, navigation, zoom, and Stop on one final candidate. |

Performance numbers are proposed targets. T01 confirms feasibility and records
revisions before judging optimizations. Meaning, complete text, artwork protection,
and stale-result rejection cannot weaken to meet timing. Report sample counts,
p50/p95, worst delay, noise, and matched load. Distinguish physical working set,
private commit, GPU allocations, available system memory, and paging.

Native screenshots currently omit the caption layer. Live acceptance therefore
needs direct reader observation or a recording that shows the layer, preserving
normal capture exclusion. Whole-window visibility tracing cannot prove individual
captions did not flicker.

## Out of Scope

- Remote translation, paid API trials, provider integration, and reader-content uploads; that backlog remains independent and deferred.
- A wholesale Rust rewrite, new UI framework, replacement shaping engine, or native inference rewrite merely to change language.
- Exact arbitrary font identification/generation, unnecessary font downloads/bundling, and general artwork reconstruction.
- Unbounded model sweeps, fixture-specific answer rules, or precision/context/output changes that bypass semantic gates.
- New always-resident GPU models, unlimited workers, or settings/abstractions without a measured implementation need.
- Universal quality claims, unsupported hardware/background claims, or release acceptance based only on saved replays.
- Pushing the checkpoint, changing the launcher, or publishing a release as part of this specification. Implementation tasks prepare and qualify the candidate; release publication follows its own workflow.

## Further Notes

The local checkpoint preserves thirty source, test, and documentation files.
Recorded fourteen-view replay and session/navigation checks passed before the
checkpoint; no tests were rerun merely to commit it. Temporary bounded flicker
tracing remains diagnostic work and must be removed or disabled before final
qualification. The checkpoint has not been pushed.
Implementation agents need a checkout containing this checkpoint; an older
remote checkout must not be treated as the implementation baseline.

Earlier whole-passage trials changed roles or omitted details; semantic quality
and natural distribution therefore have independent gates. The pink-yellow
treatment is an existing narrow implementation, while broader typeface, gradient,
and phrase emphasis remain new work.

Translation already executes in native llama.cpp/CUDA and OCR uses ONNX Runtime
with device I/O binding. Replacing orchestration cannot be credited automatically
with model-memory savings. One 3840 by 2160 BGRA buffer occupies about 31.6 MiB;
removing real copies may matter more than changing an equivalent loop's language.

Each task retains a reproduction, relevant existing checks, before/after evidence,
and limitations. Final qualification prepares release evidence for the exact
candidate; release publication follows its own applicable workflow. Older issues
are not automatically closed, and the deferred API backlog remains unchanged.
