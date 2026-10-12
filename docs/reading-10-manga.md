# Ten-manga reading work

Active goal, 2026-10-02: plan and build optimizations for every known root cause,
then verify actual reading across ten distinct manga. This continues beyond the
first Auto-layout implementation. A green replay is not a live-reading pass.

## Working order

1. Reproduce the known failures on their unchanged captured views. Keep detection,
   recognition, meaning, cover completeness, placement and timing verdicts separate.
2. Fix the shared cause, retain a check that fails on the original symptom, and
   replay the original view plus relevant neighboring/scroll controls.
3. Verify each complete reading session with the released native build: opening,
   ordinary reading, scrolling/page turns, clipped passages, zoom, and stopping.
4. Re-run affected titles after a fix. Finish only when all ten sessions have
   evidence and all required failure classes are resolved; retain failed evidence.

The user resumed live screen QA and included flicker fixes on 2026-10-08.
Native Computer Use initialization currently fails, including a plain Node output
call after reset. Offline diagnosis and build work continue while that runtime is
unavailable. The ten-manga objective still requires complete live reading.

## Known causes and unresolved checks

| Area | Current evidence / remaining work |
| --- | --- |
| Detection | Angled/textured narration and fragmented neighboring columns remain missing in real captures; ordinary-region integrity cannot prove detection coverage. |
| Recognition | Crop context, voiced marks, furigana, outline lettering and scroll position can change substantive text. Preserve exact child crop geometry and reuse proofs. |
| Passage structure | Confirmed neutral-paper necks, including the saved tailed diagonal chain, work; dark/open chains and narration continuity across an inset remain unresolved. Do not join unrelated speakers. |
| Source covers | The ending thought and emphatic lettering left Japanese visible in native QA. Identified-footprint coverage must be checked against independent source probes. |
| Sizing and style | Shared body sizing and qualified source-scale differences are implemented; weight, uncertain roles, small asides and general titles need calibration. Short text is not evidence of emphasis. |
| Meaning | Ren as recipient became actor; childhood friend became lover; passive confession became active. Script constraints and context do not prove semantics. |
| Local placement | Margin/unresolved results are explicit but remain degraded outcomes. Recover safe local space without painting artwork or shrinking below the accepted floor. |
| Runtime | Verify the intended build is running. Model memory contention, UI layout work and navigation delays need measured loops, with no stale results after stop/navigation. |
| Flicker | Included as of October 8; measure timing/compositor behavior separately from accepted stills. |
| Acceptance | Integrity checks missed visible source lettering and bad translations. Require independent recognition/meaning/cover/placement observations across all ten readings. |

## Reading set

One complete accessible chapter per title, Japanese to Thai, Auto overwrite.
First chapters below are candidates until normal reader access is verified;
an unavailable chapter will be replaced by an accessible chapter of that title
or another distinct title, with the change recorded. No paid access is assumed.

| Title | Source | State |
| --- | --- | --- |
| ザラメな恋は甘くない 読切 | [User's reader](https://raw.senmanga.com/%E3%82%B6%E3%83%A9%E3%83%A1%E3%81%AA%E6%81%8B%E3%81%AF%E7%94%98%E3%81%8F%E3%81%AA%E3%81%84%E3%80%80%E8%AA%AD%E5%88%87/1.3) | Known failing native chapter; revalidation required. |
| ブラックジャックによろしく | [Author's provided edition](https://www.densho810.com/free/) / existing volume-1 PDF | Page-12 OCR checks pass; full reading unverified. |
| ダンダダン | [First chapter](https://shonenjumpplus.com/episode/3269632237310729754) | Not read/tested. |
| SPY×FAMILY | [First chapter](https://shonenjumpplus.com/episode/10834108156648240735) | Not read/tested. |
| チェンソーマン | [First chapter](https://shonenjumpplus.com/episode/10834108156650024834) | Not read/tested. |
| 怪獣８号 | [First chapter](https://shonenjumpplus.com/episode/13933686331674116123) | Not read/tested. |
| 地獄楽 | [First chapter](https://shonenjumpplus.com/episode/13932016480029295972) | Not read/tested. |
| 青のフラッグ | [First chapter](https://shonenjumpplus.com/episode/13932016480028800124) | Not read/tested. |
| 幼稚園WARS | [First chapter](https://shonenjumpplus.com/episode/4855956445109234830) | Not read/tested. |
| 株式会社マジルミエ | [First chapter](https://shonenjumpplus.com/episode/3269754496555043141) | Not read/tested. |

Store captured content and model outputs privately under `.cache/reading-10/`.
Each run records source URL/hash, chapter/page/view coverage, build identity,
source/target languages, DPI/zoom, stage verdicts, independent annotations and
navigation timing. A title with missing coverage, an unreviewed required meaning,
unsafe covers, unreadable placement or stale captions remains incomplete.

## Current checkpoint

No title has passed the ten-title acceptance gate yet. Existing progress and checks are documented in
[Auto layout](auto-layout-redesign.md) and [performance evidence](performance-0.2.0.md).

The unchanged ending thought now produces two ordered visual blocks. Its fixed
replay passes independent ink probes after the passage-wide cover fallback fix.
The actual complete-processing result still repeats neighboring meaning in the
upper translation and puts both captions in margins. The blue-shaded version
now also produces two ordered blocks after excessive contour-search padding is
reduced within the existing pixel limit. It still fails its cover probes: one
block's qualified dark cores do not prove complete lettering coverage, and the
other block remains incomplete. Both failures remain private under
`.cache/reading-10/`; neither constitutes a passed reading session.

A six-case native semantic baseline reproduces missing recipients and friend-to-
romantic-partner substitutions. Changing manga/text wording or instruction
language does not pass all cases. Explicit-source diagnostic rewrites improve
roles but invent a gender and are not an acceptable change to the source.
No prompt replacement was promoted. Current priority is passage translation
that preserves each block's scope, followed by remaining detection and style
checks before released-build reading QA.

Further Q8 trials reject explicit source delimiters, paired JSON output and an
English intermediate translation. Delimiters cause translated instructions;
paired output leaks clauses, adds block markers, or exhausts the output budget;
the intermediate path still drops Ren and reverses a passive confession. The
ad's coarse scope gate also misses a changed relationship within its list, so
that gate alone is not a semantic pass. Production translation remains unchanged.

The padding regression fails before the change and passes after it at enlarged
scale, with every synthetic stroke assigned once and source pixels unchanged.
The actual shaded view recognizes both clauses in order; its quotes differ from
the original. Four scroll positions on the author-provided page still preserve
all eight exact transcripts. A qualified-sibling cover trial did not recover the
shaded lettering and was rejected. No source-cover rule was broadened.

### Cover repair, 2026-10-03

Closed white contours now recover smooth light shading without requiring a flank
footprint. Abrupt color edges and existing component/extent checks protect artwork.
A qualified small child retries the confirmed passage only after its own contour
search fails. The original ad exposed a regression in that retry: text-box
midpoints gave the upper cover three pixels of its neighboring lobe. Accepted
contour waists now tighten the division while retaining the two-pixel fringe;
ambiguous contours retain the midpoint. The public unequal-padding regression
fails before this repair and passes afterward without changing its lobe annotations.

Both unchanged ending captures pass their original independent ink probes in
fixed replay. The fresh shaded seven-caption complete-processing run reports
covered lettering and local placement for both thought blocks. It still reads
different quote forms, renders Ren as a companion rather than the recipient,
and repeats the upper block's "today" in the lower translation. The older fixed
translations still require margins. The ad retains both connected captions
locally at 29 DIP, with covers inside its unchanged lobe annotations.
No prompt change was promoted, no live-reading pass was added, and flicker remains
deferred. Live screen QA remains paused at the user's requested boundary.

### Incomplete-chain guard and resumed scope, 2026-10-08

Auto now preserves a connected passage when a declared sibling is absent, even
if every visible block has a translation. Final/progressive renderer checks keep
both ink probes unchanged and an independent caption local; completion on the
same renderer retains the established complete-group output. All 14 saved-view,
session/navigation and translation protocol checks pass. The updated QA build is
at `artifacts/auto-layout-app`; the ordinary launcher still uses the older app.

Fresh context-format and bounded joint-response trials still lose roles, details
or clause scope. No replacement translation prompt was promoted. The six current
reference photographs have been inspected and indexed in the typesetting notes.
Live QA and flicker work are authorized, but the native automation runtime fails
to initialize after reset. No title or flicker acceptance is added by this
checkpoint. Next work must resolve translation fidelity, remaining detection and
style coverage, and measured live behavior against the full reading gate.

### Diagonal passage and visibility repair, 2026-10-08

The unchanged saved `07-offset-joined` view now recognizes `そうそう` and
`明日朝礼前校舎裏ね` exactly as two ordered blocks. The contour check accepts an
unambiguous neck despite an ordinary speech tail, retains lettering-crossing and
single-lobe controls, and preserves the original region when OpenCV cannot form
a valid convexity result. A 43-view geometry comparison covers 390 original
regions: 386 outputs are unchanged, three connected regions split, and one
previous contour exception becomes an unchanged region. This is not full-chapter
recognition acceptance.

The fixed-text replay also exposed lobe-centering drift: the connected contour's
overall bounds pulled the lower caption right. Centering now uses the midpoint
of the existing feasible interval. An independently drawn ellipse regression
fails before the change and passes afterward; the real lower caption's visible
ink center moves from 745.5 to 731.5 pixels, matching its lobe. Both captions stay
local at 13 DIP. Those Thai lines were supplied manually to isolate layout;
this is not a model-translation pass.

The overlay now commits current captions and its controls cutout before becoming
visible. Initial/resumed visibility, failed/empty renders, capture exclusion,
click-through, live source artwork and session/navigation checks pass. This
repairs a reproducible stale-publication path; reader compositor flicker still
requires live measurement.

Sixty Q8 decoding comparisons found no reliable semantic improvement. Production
translation remains unchanged. A different local model trial is prepared, but
approximately 1 GiB of available host RAM and 3.1 GiB of free VRAM do not establish
safe OCR/model co-residency.

Native automation still fails after supported resets. The sandbox log identifies
Windows error 32 while refreshing access to the locked `node_repl.exe` runtime.
Restart Codex before resuming live screen QA; no sandbox permissions were changed.
No title has passed the reading gate.

### Source-scale calibration, 2026-10-08

The large reaction in saved capture 04 now retains its qualified source scale:
22 DIP versus 12 DIP ordinary dialogue, supported by its 33-pixel source glyphs
on the 144-DPI display. Identical short ordinary text remains at its passage's
body size. The body median includes reliable measurements below the reading
minimum before clamping the resulting size. Public source-scale, border/artwork,
explicit-style and full 14-view replay checks pass. These fixed-text checks use
saved recognition and translations; they do not establish complete source
detection or meaning for the captured view.

The outlined threat and short reaction in capture 39 remain unchanged. Glyph
height alone does not prove their intended weight. A separate audit reproduces
the still-unsplit open greeting chain in capture 11 and its larger native export;
the ordinary closed-contour proof does not cover an opening near the character's
hair. That investigation is distinct from the accepted source-scale change.

The private open-chain proposal was rejected after independent controls found
unrelated margin text joined to an open balloon. Adding a contour-hull check
still accepted nearby panel/artwork protrusions in nine of twelve variations.
No production fallback was added; capture 11 remains unresolved at both scales.

### Progressive caption stability, 2026-10-08

Two reproduced publication defects are fixed. Translation arrival no longer
changes the Auto source-size baseline for fully present, recognized groups; the
focused caption stays at 20 DIP instead of shrinking from 28 to 20. A later
rejected partial render retains the last accepted caption, with stable geometry
through recovery. The existing ordinary-update reuse checks still pass.

All 14 saved-view checks and the complete session/navigation suite pass. Captures
04 and 39 remain pixel-identical to the previous accepted fixed-text layouts.
These changes are in `artifacts/auto-layout-app`; the ordinary launcher remains
on the older build. Source analysis now happens earlier, with existing caches
reusing it; no latency improvement is claimed. Native automation still fails
after reset, so live reader flicker and all ten reading sessions remain
unverified. Translation fidelity and the rejected open-chain case remain open.

### Alternative translation trial, 2026-10-08

The pinned TranslateGemma 4B Q4_K_M candidate loaded with all model layers on
CUDA. Sixteen direct translations and 32 stages of an English-bridge comparison
finished normally, with unchanged Japanese and verified prompts. Both routes
still fail important meanings: recipient roles, sixth sense, passive confession,
part-time duty and the hospitalized brother. Neither was promoted; production
remains Hy-MT2 Q8. The trial used no OCR or live reader and adds no reading-gate
pass. Native automation remains blocked by the locked runtime, and the QA build
is unchanged.

### Further publication and ink fixes, 2026-10-08

Identical all-ready index captions no longer jump between the last progressive
update and final publication. Auto also preserves measured black ink with its
light treatment; unknown ink and disabled effects retain the previous contrast
fallback. Full replay and session/navigation checks pass, and real captures 04
and 39 retain their previous pixels. The QA build has been republished.

These changes add no reading-gate pass. Translation fidelity, source-weight
styling and the open greeting chain remain unresolved; another open-chain rule
was rejected by an independent bounded-page control. Native screen automation
still fails on the locked runtime, so live compositor flicker and all ten full
reading sessions remain unverified.

### Resumed live screen QA, 2026-10-12

Native screen automation now works. The chapter's story was traversed through
ordinary reader navigation at 90% and 100% zoom. Of 28 captured-view exports,
27 passed the structural checker and one was an empty setup capture. This is
live diagnostic evidence, not a reading-gate pass: translation meanings,
passage grouping and sound-effect coverage still fail the acceptance criteria.

The same fully visible large punctuation changed from 42 to 19 DIP after its
bubble contour crossed the capture edge. Its measured glyph size was unchanged;
the fallback cover contained RGB254 pixels that failed the exact-white sizing
gate. A calibration-only tolerance and paired cropped-view regression are
validated in focused Release red/green checks; both saved views now render the
punctuation at 42 DIP with unchanged source-cover bounds. The first replay also
uses 21-DIP ordinary captions instead of 20 DIP, with two captions rewrapping
from four to five lines. A comparison using identical replay padding confirms
that this also comes from the calibration change. In the second view, all other
captions remain identical; both views retain their prior cover and placement
outcomes. The full 14-view replay and layout-hold checks pass. The separate
mismatch between source glyph dimensions and caption-font visible ink remains.

The reader initially reported steady presentation, then reported substantial
flicker. Visibility tracing is in progress; neither the structural exports nor
the size change establish a flicker repair. The QA app was closed with Alt+F4
before validation and has been republished with temporary visibility tracing.
The Stop button was not checked, and no title or full reading session is
accepted by this entry.
