# Auto layout redesign

Design approved for implementation, 2026-10-02. Initial implementation is ready
for screen QA; live acceptance has not been established.
Based on the [print-edition references](manga-typesetting-reference.md) and
[live QA findings](performance-0.2.0.md#computer-use-retry-and-live-reference-qa--2026-10-01).
Live screen QA and flicker fixes are in scope as of the user's October 8 continuation.

The [October 12 improvement plan](plans/reading-quality-performance.md#translate-the-complete-thought-and-then-place-it)
updates the translation design to generate one coherent passage and distribute
its Thai phrases across visual blocks. The per-block generation described below
records the earlier design and current implementation; the passage-first update
still requires semantic and live-reading validation.

## Organize around passages and their visual blocks

A connected bubble is one thought with several places to put text. Auto should
preserve both facts. Translate each block with the whole passage as context,
then plan all its captions together. A block's available space should influence
its line breaks before it influences its font size.

Proposed terms for implementation:

- **Passage:** source blocks that share a thought and reading order. One block
  is also a valid passage. Spatial proximity alone does not establish a passage.
- **Caption block:** one separately placed clause, with an identity, recognized
  text, reading order, source-text footprint and associated container/lobe.
- **Caption plan:** measured placements, source covers and explicit outcomes
  for those blocks, prepared before drawing.

These are proposed additions to the existing domain vocabulary, not separate
feature frameworks or new user settings.

```mermaid
flowchart LR
    A[Detected text and source geometry] --> B[Passage with ordered blocks]
    B --> C[Translate each block with passage context]
    B --> D[Container, lobe, lettering footprint and role]
    C --> E[Plan shared size and individual line breaks]
    D --> E
    E --> F[Check coverage, containment and readability]
    F --> G[Draw the caption plan]
```

## What the current code loses

| Finding | Consequence | Design change |
| --- | --- | --- |
| `recognition_crops` can split a joined passage, but `process_image` concatenates the recognized parts and returns one region. | Auto receives one tall rectangle and cannot recover which words belong to which lobe. | Retain each recognition part's text and source coordinates, with its parent passage. A recognition-only fold inside one narration box remains one visual block. |
| `TextRegion` carries only text and bounds; translation jobs use only their individual text. | No explicit context, lobe identity or association survives the pipeline. | Carry block identity and passage membership through OCR, translation, planning and evidence export. |
| `RenderCore` independently searches downward from up to 72 DIP and accepts the first fitting size. | Short text becomes huge while nearby longer text shrinks. | Select a body baseline and fit a passage as a group; do not maximize each caption independently. |
| Caption fit uses the source-cover mask as available space. | A caption can fit while parts of the original lettering remain visible. | Give cover completeness and caption fit separate outcomes. |
| A margin-placement failure can reject the captured view. | One difficult passage prevents an otherwise useful result. | Return a placement outcome per passage; make unresolved passages explicit without silently dropping clauses. |

The existing `ContainerArea` midpoint rule can divide already separate regions.
It cannot restore boundaries discarded before Auto receives them.

## Feature responsibilities

| Feature | Inputs it needs | Behavior it owns |
| --- | --- | --- |
| Connected bubbles | Ordered source blocks, observed container/neck geometry, translation for each block | One centered caption per lobe; shared body size; no text through the neck, border or tail. |
| Narration | Ordered blocks and evidenced sentence continuity | Shared translation context while preserving intentional gaps, illustrated insets and separate boxes. |
| Typography | Role, content scale, typeface and measured translations | Consistent body size, balanced wrapping and explicit emphasis. |
| Source covers | Lettering footprint, background and protected artwork | Conceal source lettering while preserving the container and surrounding illustration. |
| Special lettering | Evidence of source emphasis, ink and outline | Preserve a shout, title or aside through relative size, weight and treatment. |
| Translation | Current block plus ordered passage context | Preserve subjects, relationships, tone and details; return only that block's translation. |

Retain the current Dialogue, Narration and Emphasis roles. Bubble shape and
background brightness are geometry/contrast inputs, not sufficient evidence of
emphasis or narration. A dark dialogue bubble can still contain ordinary dialogue.
Explicit user style choices continue to override Auto.

Use a confirmed speech contour as evidence for dialogue and an enclosed narration
box as evidence for narration, while retaining the existing chart/index path.
Use source lettering scale/weight and the qualified display-lettering treatment
as evidence for emphasis. Rectangular shape alone can also describe a chart
label; free-standing text can be dialogue or narration. Where the role is
uncertain, retain ordinary body sizing and record the uncertainty rather than
infer a shout from a short translation or narration from a dark background.

## The planning rules

1. **Preserve source structure first.** Split visual blocks before translation.
   Reuse the existing recognition separators when they correspond to an observed
   lobe boundary. Keep other OCR crop splits as recognition details. Two adjacent
   independent bubbles remain independent; a shared white component is not enough
   to merge them. Ambiguous group membership stays unresolved or independent.
   Japanese vertical text normally reads down each column, right to left across
   columns; lobe order must follow the observed arrangement, not response order.

2. **Analyze geometry once.** Keep the container interior, lobe interior and
   source-text footprint distinct. Inset the permitted caption area to leave
   breathing room. Use the existing contour fitter, artwork protections and
   background reconstruction. Do not use a paragraph's union rectangle as a
   license to paint its intervening artwork.

3. **Choose a body baseline.** Estimate ordinary source lettering scale from
   reliable body samples in the captured content, converted to DIP. Exclude titles
   and reactions from that estimate; use the existing 24-DIP starting size when
   the estimate is unavailable. Content zoom influences the estimate; monitor DPI
   only influences coordinate conversion. This rule requires calibration against
   the saved views before its ratios are fixed.
   For fully present, recognized source groups, qualification must not depend on
   which translations have arrived. Pending covers remain unpainted and cannot
   supply space to neighboring captions.

4. **Fit a whole passage.** Try the baseline for every body block. Adjust line
   breaks and permitted widths while keeping each block centered in its lobe.
   Reuse Thai word segmentation, grapheme protection and real font measurement.
   Prefer complete words, balanced lines and a short text block over filling all
   available space. Leave surplus space around short clauses.

5. **Reduce together, within limits.** If any body block does not fit, reduce the
   shared size for that passage, initially allowing at most 20% below its body
   baseline. Never cross the existing 12-DIP Thai reading floor. The 20% allowance
   is a starting design constraint to calibrate, not a claimed proven threshold.
   Deliberate source emphasis may use a larger role size; short text alone may not.
   Use readable margin captions if the passage still cannot fit locally. Keep
   their order and associations explicit. A margin result is a degraded placement,
   not a successful local typesetting result.

6. **Check covers separately.** Verify that the reconstructed cover contains the
   identified lettering footprint, including colored and outlined lettering, and
   does not conceal protected artwork. A successful caption fit must not hide a
   failed cover result. Detection can miss faint strokes: independent annotated
   source probes and visual QA are still required. When reconstruction is unsafe,
   preserve the source, provide an associated margin caption where possible and
   record incomplete overwrite.

7. **Plan before painting.** Produce the complete plan for a ready passage before
   creating its final visuals. Reserve all lobe placements together. Deterministic
   block order must give the same result regardless of asynchronous response order.
   Retain existing cancellation, work limits and stale-generation checks. This
   pass does not change navigation or caption suspension timing.

## Shared context without losing placement

For the right-hand chain in native export `20261001-122935425-4dc8b4e4`, retain:

| Block | Recognized source | Caption location |
| --- | --- | --- |
| A | `知力・体力・財力と時の運に第六感!` | Upper lobe: the list of strengths, including sixth sense. |
| B | `使えるものはすべて使ってやるわ!` | Lower lobe: the determination to use everything available. |

Both translation jobs receive A and B in reading order as context, with the
current block identified. Each returns only its own translated clause. Auto
therefore never guesses a split by cutting a Thai translation at a character
count or redistributing words according to lobe area.

Keep the existing indexed string-response protocol for the first implementation;
add optional validated passage context to its requests. Include ordered context
and current-block identity in translation cache/reuse keys, including session
reuse. The same Japanese fragment may mean something different in another
passage. Limit the total context using the existing model token budget; do not
silently truncate required clauses or combine unrelated nearby bubbles.

This can restore missing context. It cannot guarantee semantic accuracy:
`幼馴染` was mistranslated even when the complete sentence was recognized.
Translation acceptance needs independently reviewed meanings and relationships,
separate from recognition and placement checks.

## Implementation organization

Reuse the current modules rather than create a module for every feature:

- `local-ocr/worker.py` and `SpatialOcr`: preserve visual parts, coordinates and
  passage membership in final and progressive results; validate the same structure
  in both paths. Preserve existing non-manga and chart behavior.
- `TextRegion`: extend the source representation with the minimum block/passage
  metadata. Keep recognition-only crops distinct from displayed blocks.
- `LocalTranslator`, `local-model/worker.py` and `LiveTranslationSession`: carry
  optional ordered context, preserve response association and update both cache
  and reuse keys. Existing native/Python execution paths use the same request.
- `SubtitleLayout`: own one group-planning operation returning measured placements
  and explicit outcomes. Reuse existing font measurement and contour fitting;
  avoid a new solver or dependency.
- `SourceCover` and `DisplayLettering`: supply permitted geometry, source covers
  and lettering treatment with separate cover outcomes.
- `SubtitleOverlay`: draw the accepted plan and retain native-window handling.
  Move decisions into the planner as they are replaced; do not retain a second
  competing Auto path.

Non-Auto style selection and specialized chart/index layout retain their existing
behavior. No new user-facing toggles or model downloads are required by this
design. Extending block metadata must also update OCR proofs, scroll-shift geometry
and diagnostic exports so they cannot associate a child with its parent's bounds.

## Build and acceptance order

1. Preserve block identities and geometry end to end. A two-lobe chain must remain
   two blocks, while crop folding in one narration box remains one block.
2. Replace independent maximum-size fitting with passage planning. Use fixed
   translations to verify layout without conflating it with model accuracy.
3. Add context-aware translation and reuse. Check the complete thought and each
   block's subject, relationship and details with reviewed expected meanings.
4. Integrate cover outcomes and run saved-view replay, then live screen QA against
   the same reference cases, including separate timing/compositor measurements for
   the resumed flicker work.

| Acceptance case | Required result |
| --- | --- |
| Two- and three-lobe chains | One complete caption per intended lobe; no neck/border crossing; shared body size; identical layout with shuffled response order. |
| Short clause beside long dialogue | Short clause retains the body baseline and empty space; long clause wraps before the passage shrinks. |
| Fragmented narration with an inset | Complete meaning and reading order; separate visual blocks; illustration and intentional gap unchanged. |
| Dark threat caption | Complete local text, readable foreground/outline and preserved hand/panel edges. |
| Ending thought bubble | No Japanese lettering beneath Thai; clause association preserved; speaker's action and Ren's role correct. |
| Colored emphasis | Complete lettering coverage; appropriate prominence relative to body text; source role retained. |
| One difficult or clipped passage | Explicit degraded/unresolved outcome; no silent clause deletion or false local-placement pass. |

Keep recognition, translation, cover completeness and placement as separate QA
outcomes. Current passing artifact-integrity checks remain useful but cannot
stand in for these acceptance cases.

## Implementation status, 2026-10-02

Ordered visual blocks now survive OCR, progressive results, scroll reuse,
translation context/cache keys and evidence exports. Closed neutral-paper chains
with observed necks support two or three lobes, including right-to-left chains.
Child source bounds follow the lettering inside each lobe rather than include
the neck. Recognition-only folding and ordinary narration gaps remain one block;
ambiguous, dark or open chains remain conservative rather than acquire guessed
passage membership. Separate narration regions retain separate placements;
automatic narrative continuity across unrelated detections is not established.

Auto plans all ready body blocks in a passage at one measured size, wraps before
bounded shrinking, preserves short-clause space and retains the existing display
lettering treatment. Qualified source lettering supplies the body baseline;
24 DIP is the fallback. An incomplete passage keeps its source visible until all
translations are ready. Source-cover footprint checks and local/margin/unresolved
placement outcomes are independent. An unplaceable passage preserves its source
while other passages remain readable. Semantic accuracy is explicitly unreviewed.

Automated checks pass for OCR membership/progress, context-sensitive caching,
source-zoom sizing, Thai words/graphemes, cover clipping, scroll proofs and the
14-view renderer replay. The saved ad view recognizes both intended clauses
exactly, supplies shared context, and places both locally at 24 DIP. The upper
translation now retains sixth sense. Other model meaning errors and recognition
errors remain; this is not a semantic-accuracy pass.

The QA build is `artifacts/auto-layout-app/Translumo.exe`. Live screen QA is paused
at the user's requested boundary. Flicker remains deferred. The broader
[ten-manga work](reading-10-manga.md) remains incomplete.

The next implementation recognizes a neutral-paper upper-right/lower-left chain
when two contour concavities define a clear neck without intervening lettering.
Unqualified children can search their whole passage before clipping to individual
blocks; already qualified footprints retain their original search. Closed white
containers can validate disconnected dark glyph cores when exterior detection
corners make flank sampling unreliable. The outcome is
`qualified-lettering-covered`; it still requires independent pixel probes.

The unchanged ending capture recognizes both clauses with shared metadata, and
its fixed-text replay passes independently marked lettering probes. Its actual
model translation repeats lower-block meaning in the upper block; both captions
still use margins. A separate blue-shaded capture still fails cover completeness.
These remain failing reading outcomes, separate from structural improvements.

Contour search now reduces excessive context padding while retaining the detector
bounds and the two-million-pixel ceiling. Before this change, larger views could
skip the contour test entirely; an enlarged synthetic chain reproduces that
failure. The unchanged shaded ending now also recognizes two ordered blocks.
Its source-cover probes and translation meaning still fail; this is a structural
fix, not a reading-quality pass.

### Cover and lobe ownership repair, 2026-10-03

Smooth light shading inside accepted closed white contours can now recover
without a flank footprint. Abrupt color edges remain barriers, with the existing
artwork, density and pixel limits unchanged. A qualified small child can retry
its confirmed passage after a failed local contour search. Expanded covers are
restricted by a clear contour waist when unequal detection padding makes the
midpoint too generous; this only tightens ownership and retains a two-pixel fringe.
Ambiguous contours keep the conservative midpoint.

The original ad and both ending captures pass their fixed cover checks. A public
renderer regression reproduces unequal-padding misplacement before the change
and passes after it, with unchanged containers and stable shuffled results.
The shaded thought's fresh processing places both captions locally but still
changes Ren's role and repeats "today" in the lower block. Its older fixed
translations still use margins. These repairs do not establish accurate
translation, full source detection, special-style support or complete reading
across ten manga. Live
screen QA remains paused and flicker deferred.

### Incomplete groups and resumed scope, 2026-10-08

The renderer now defers an Auto passage whose declared visual-block count is not
present, including final renders with translations for every visible block.
Deferred groups preserve source pixels and do not reserve layout space or change
the body baseline. Their pending captions appear in session status. Missing-to-
complete group rendering on the same renderer, independent-passage visibility,
all 14 saved views and session/navigation checks pass.

New Q8 trials still fail translation roles and scope; no prompt replacement was
promoted. The user resumed live screen QA and included flicker fixes on October 8.
Native automation currently cannot initialize even after reset, so there is no
new live-quality pass. The updated build remains in `artifacts/auto-layout-app`.

### Tailed diagonal chains and centered publication, 2026-10-08

Neutral-paper offset chains can now retain their two visual blocks when a speech
tail adds another contour concavity. Splitting requires a unique, ink-clear
partition at the shortest populated neck; tail-only and obstructed-neck controls
stay unsplit. Invalid convexity analysis preserves the detected region. The
unchanged saved offset-speech view recognizes both clauses exactly.

Connected contours no longer bias a lobe's caption toward the union's center:
line fitting uses the midpoint of its existing feasible center interval. The
public ellipse regression and real fixed-text replay verify centered local text
without changing masks or safe-fit constraints. Initial/resumed overlays now
become visible only after current captions and controls clipping are committed.
Empty or rejected hidden renders stay hidden. Full saved-view, native-overlay
and session/navigation checks pass; reader compositor flicker remains unmeasured.

Sixty controlled decoding outputs still fail protected meanings. Native live-QA
tooling requires a Codex restart after a locked-runtime sandbox setup failure.
Neither these repairs nor fixed-text screenshots pass the ten-title reading gate.

### Measured source-scale preservation, 2026-10-08

Auto retains already-qualified white-paper glyph measurements per block instead
of reducing all of them to one body median. With at least three reliable samples,
lettering at least 1.5 times the view median can use its measured size; every
block in an enlarged passage must have that evidence. Large samples do not set
the ordinary body baseline. Reliable small measurements now contribute to the
median before applying the 12-DIP floor. Sparse or uncertain samples keep the
body treatment, and this rule does not infer weight or semantic role.

Saved capture 04 reproduces a large reaction collapsing to ordinary size. Its
33-pixel glyph estimate supports 22 DIP at the actual 144-DPI display; the updated
fixed-text replay uses 22 DIP for that reaction and 12 DIP for ordinary dialogue.
The public regression preserves an identical short ordinary caption at its
connected passage's size, explicit style choices and source border/artwork pixels.
All 14 saved-view checks pass. Capture 39 remains pixel-identical: threat weight,
small-aside classification and general title treatment still need evidence-based
implementation and live calibration.

The open-chain experiment remains unpromoted. A clear neck and one isolated lobe
do not establish that text on shared exterior paper belongs to a second lobe;
nearby artwork can also manufacture a convincing contour hull. Independent
margin/artwork controls reproduce that false grouping even though the saved
corpus audit changes only the intended greeting chain. Production keeps the
existing closed-contour proof until stronger container ownership is available.

### Progressive sizing and recovery, 2026-10-08

A fixed captured view reproduced an existing Auto caption shrinking from 28 to
20 DIP when another translation arrived. Source qualification now includes all
fully present, recognized groups before translation readiness; absent or
unreadable siblings remain excluded. Qualification uses the original source
plan before readiness-dependent clipping. Pending headings retain full-rectangle
protection, and pending covers remain unavailable for painting or borrowing.
The regression now stays at 20 DIP with matching geometry and final pixels equal
to a fresh render. This does not promise stability when OCR changes the source
regions themselves.

Successful progressive manga renders and reused partial captions now confirm
their publication. A later rejected render therefore retains the last accepted
captions instead of restoring the initial empty layer. The full session suite,
14-view replay and unchanged real captures 04/39 pass. Source qualification moves
earlier and reuses existing caches; its timing impact and live compositor flicker
remain unmeasured.

### Complete-index publication and measured ink, 2026-10-08

The final all-ready progressive update now uses the same eligible index layout
as final publication. Identical inputs retain positions, 18-DIP font size and
pixels; genuinely pending entries still preserve their source and defer the
index panel. This repairs an additional publication-mode reflow without claiming
stable layout throughout every partial index update.

Auto retains positively measured black ink with its light outline or shadow,
instead of overwriting that evidence with the generic white-text fallback.
Unknown ink and no-effect settings retain the previous contrast behavior.
Paired renderer controls preserve source covers, artwork, ordinary body weight
and explicit styles. Background variation alone still does not infer narration
or heavier lettering. Actual capture 39 remains unchanged and its source-weight
treatment unresolved.

All 14 replay views and session/navigation checks pass. An ordered-boundary
proposal for the open greeting chain failed a bounded-page counterexample and
was not promoted. The QA build is updated; live reader acceptance remains blocked
by native automation, with the full reading goal still incomplete.
