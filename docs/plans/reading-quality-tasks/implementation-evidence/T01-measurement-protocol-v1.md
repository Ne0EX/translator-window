# T01 prospective measurement protocol v1

Frozen prospectively on 2026-10-13 for the next baseline/candidate comparison.
No comparison governed by this protocol has run. The saved renderer-run-01.json
at commit 3bf33f12d47a88d5244fdfbd7814c1850b636148 is exploratory: it identifies
its binaries and nine redraws, but declared no paired order or comparison noise
margin. It cannot be retroactively promoted. Live latency, co-resident resources
and feasible budgets remain uncollected/unqualified.

## Identify both executions before timing

Baseline production source is checkpoint
2e1f7b4bd261c2ae9ac109fcdeabc3362a33aff9. Freeze the candidate's full commit and
all uncommitted patches before a run. If the saved checkpoint needs the current
test-only reporting support, record that exact patch and apply the same harness
revision to both builds; do not replace the production baseline with a newer app.
Keep a private run declaration under .cache/implement-spec/measurements/v1/.
Record these fields before either build starts:

- Production commit/patch hashes; replay/app executable SHA256, assembly informational
  versions and module IDs; exact build/run commands and harness revision.
- OCR/translation model and tokenizer hashes, precision, worker/native runtime versions,
  concurrency/KV settings, effective prompt hash, glossary revision or not-used,
  Python/.NET/OS/GPU-driver versions and process-to-owner PID map.
- Effective settings hash, source/target languages, selected area/window/screen kind,
  capture rectangle and pixel size, display DPI/scale, source zoom, subtitle mode,
  font file hashes/resolved typefaces/weight/effects and explicit-versus-Auto choices.
- Evaluation manifest/annotation hashes, source-image raw hashes, tuning exposure,
  exact ordered action recipes, normal source-app/browser/tabs, power mode/AC state,
  hardware/RAM/GPU capacities, refresh rate and background load.
- Trial class, run/block/trial index, AB/BA order, clocks/sampling settings, observed
  deviations and links to complete raw timing, quality and resource evidence.

Drift from either build's declared identity, or unmatched reading/runtime conditions,
invalidate pairing; retain the run with its reason. Declared baseline/candidate
production commits and binary hashes are expected to differ. Worker failures, placement failures, stale captions and timeouts remain
failures in the denominator. An uneventful still is not an independent meaning or
whole-view coverage pass. Private images/transcripts/recordings remain local.

## One serialized lane and repeatability pilot

One operator owns the resource-heavy lane. Stop live diagnostic reading and close
its workers before fixed replay/model/OCR measurements. Never keep baseline and
candidate inference workers resident together. Keep the normal source application
and agreed load for live trials; after validation restore the reader's intended
configuration. Diagnostic PNG/layer export and opt-in file-writing flicker traces
run in separate untimed trials, not inside latency samples.

Before collection, run two AB/BA pilot pairs per measurement class. Check identities,
clock alignment, source-motion-end annotation, stage attribution and resource owner
mapping. Pilot results stay separate from the declared samples. If the apparatus
or noise decision needs changing, freeze v2 before collecting; preserve v1/pilot
results. Do not select a new margin after seeing candidate outcomes.

## Counts and order

A is baseline; B is candidate. Use AB for odd pairs and BA for even pairs. Every
trial retains raw order and failure status; no outlier trimming or optional early
stopping. Wait ten seconds between renderer executions. For live warm blocks,
close the previous build normally, confirm its worker PIDs exited, then launch and
warm the next build with the same two untimed views. Record actual waits; failure
to restore the prescribed condition invalidates that pair without deleting it.

| Class | Predeclared collected samples per build | Reset and exact action recipe |
| --- | --- | --- |
| Renderer | 12 paired full-suite process executions; each existing invocation retains 1 initial layout and 9 redraws | Same frozen fixtures, Release binary, style and display. Odd/even AB/BA yields 24 executions. Export structured performance reports; PNG diagnostics separately. |
| Cold process startup | 20 paired launches | App and inference workers absent; launch, select the frozen target/languages/settings and Start on the same ordinary view. Record launch-to-first-caption and Start-to-first/complete separately. OS file caches remain uncontrolled; this is not cold-storage boot timing. |
| Warm uncached ordinary | 6 paired blocks of 8 trials, 48 navigation episodes | Freeze one view for each 1 through 8 annotated regions. For each build/block warm on two disjoint views, then visit the eight views in fixed 1-to-8 order, each unseen in that process/session's caption cache. Verify cache condition instead of assuming it. |
| Cached revisit | 6 paired blocks of 8 trials, 48 navigation episodes | Prewarm the same eight views, then for each perform a 300-physical-pixel scroll and reversal to its recorded position. Keep movement speed and target fixed; verify source match and cache reuse. Record first and complete restoration. |
| Dense warm work | 6 paired blocks of 5 trials, 30 navigation episodes | Freeze five uncached dense views with declared annotated counts, connected/clipped passages, chart/textured controls and no unrelated cache hits. Same fixed view/action order in every block. |
| Source scrolling app off/on | 6 paired blocks of 5 trials per build in each condition, 30 trials per condition | Same five 1000-physical-pixel scrolls over 2 seconds. Alternate off/on then on/off within each block. Record actual source motion/frame intervals with the caption layer visible when on. |
| Resource/lifecycle | 2 runs per build in ABBA order | Each run has 5 minutes warmup, 30 minutes of the same 2-minute reading loop repeated 15 times, then 10 Start/Stop cycles in that app process. Record counts/residual buffers/workers after every Stop; do not unload models on each scroll. |

Freeze the local scene/action appendix before the pilot: source hashes and initial
positions; exact destinations, wheel/drag/page-turn actions, duration, zoom values
and changed-target identity; required captions/artwork and timeout rules. It must
include short reversal, large movement, zoom change/return, target change,
connected/clipped thoughts, independent speakers, dense/textured/pink-yellow
controls, Stop during pending OCR/translation, and the actual reported flicker
sequence once directly matched. That last sequence is not yet identified here.
Use development scenes for repeated timing; preserve unseen holdout exposure history.
Use the same recipe every resource loop: 60 seconds ordinary reading, 30 seconds
short-scroll/reversal, 10 seconds large movement, 10 seconds zoom 100% to 125% to 100%, 10 seconds
changed-target/return. The two target identities and their initial positions must be
frozen in the private appendix before the pilot. Stationary flicker additionally needs one directly visible
five-minute completed view per build; it is a separate quality check.

## Clocks and latency decisions

Use the existing replay stopwatch frequency and raw samples. Report each fixture's
initial-layout distribution separately from redraws; initial renderer layout is
not application/model startup. For each invocation compute the nine-redraw median,
then compare the 12 paired per-run medians. Also publish each invocation's nearest-
rank p95/worst and raw values. Do not treat 108 correlated redraws as 108 independent
runs. The renderer-only target remains median <=1000/60 ms on this target host.

For live navigation, t0 is the last visibly moving source frame, not the last wheel
input, navigation hook event or processing start. Freeze and record the visible
recording's rate/clock and align it with existing monotonic session events during
the pilot. Record first matching visible caption and all required complete visible
captions separately. A source-only capture or publication timestamp cannot establish
visible-caption time. At 60 Hz each frame boundary has about 16.7 ms resolution;
publish endpoint/clock-alignment uncertainty, dropped frames and observation gaps.
If layer-visible recording is unavailable, retain direct reader quality observations
and mark live latency unmeasured rather than inferring it from source screenshots.

Publish per-class and per-scene sample counts, median, nearest-rank p95 and worst,
plus all failed/incomplete episodes. For 20 cold samples p95 is rank 19; for 48
ordinary/cached samples it is rank 46; for 30 dense samples rank 29. Per-view live
counts are only six and warm block events share state; these tails are descriptive,
not population guarantees. Compare warm block medians as six paired blocks.

Predeclared improvement noise margins are max(0.5 ms, 10% of baseline paired median)
for renderer medians and max(50 ms, 10%) for live first/complete medians. Tail
regression margins are max(1 ms, 10% of baseline p95) for rendering and max(100 ms,
10%) for live p95. Report changes inside these margins as inconclusive. Claim a
repeatable gain only above the median margin with the same direction in at least
9/12 renderer pairs or 5/6 warm live blocks, without tail regression beyond its
margin. Cold comparisons require the same direction in at least 15/20 pairs.
These rules do not relax an absolute budget or a quality requirement; this is a
practical comparison decision, not a significance/confidence claim.

Attribute quieting, capture, comparison, scroll verification, detection, recognition,
translation, layout and publication separately using existing boundaries. Current
session status already reports capture/OCR-or-processing/translation/layout; traces
support navigation-state correlation in untimed controls. Record an unavailable
stage as not measured. Stop timing at 180 seconds for cold startup, 30 seconds for
warm ordinary views, 10 seconds for cached restoration and 90 seconds for dense views.
Record a timeout as a right-censored delay at least that long, not that exact latency;
retain quality failures and do not claim improvement with missing required captions.
Parallel/progressive stages cannot be summed to invent
wall-clock latency, and an end-to-end remainder cannot identify an unmeasured stage.

## Resource sampling and feasibility gates

Use existing renderer before/after resource records and normal Windows/GPU counters,
without adding a benchmark framework. Live resource observations are at 1 Hz with
monotonic timestamps and owner PIDs throughout warmup, timed blocks, reading loops
and Stop cycles. Record app/OCR/translation working set and private bytes, whole-
machine available RAM/committed bytes/commit limit, GPU dedicated/shared usage and
free headroom, and hard faults/pagefile I/O. Capture available allocation/GC/retained-
buffer counters with units and ownership; absent instrumentation remains missing.

Working set/private bytes/available memory at 1 Hz are point samples. Their maxima
and minima are sampled extrema and can miss subsecond pressure. Windows process
peak working set spans that process lifetime; it is not a per-stage or GPU peak.
Renderer allocation/GC deltas include copying/sampling between point samples even
when these costs are outside the timed Render+UpdateLayout interval. GPU peak,
retained-buffer ownership and paging attribution need their actual counters/traces;
unsupported/missing counters cannot become zero. Preserve cold peaks, warmup and
steady-state separately. For each 30-minute run report all six 5-minute windows
and Stop residuals; drift across the final windows is a trend, not evidence of a
leak by itself. Compare matched load and resource-owner lifetimes.

Proposed live budgets remain p95 cached restoration <=500 ms after motion end,
warm first caption <=1 second and complete captions <=3 seconds for the fixed
ordinary views; seek >=25% lower dense warm p95 without a worse first-caption tail.
Cold/dense startup has no invented absolute limit. Memory goals remain stable
30-minute reading/ten-cycle lifecycle, 1 GiB available RAM and 512 MiB free GPU
reserve under normal co-resident load, without sustained attributable paging/spill.
Point sampling alone cannot prove those reserves held between samples.

Cached-scroll feasibility is **unproven**. NavigationInputObserver currently has a
450-ms gate after input ([NavigationInputObserver](../../../../src/Translumo/Local/NavigationInputObserver.cs)),
while [LiveTranslationSession](../../../../src/Translumo/Local/LiveTranslationSession.cs) requires two quiet
captured frames and 160-ms motion quiet. The timers have different anchors and may
overlap; do not add them as a fixed 610 ms or subtract 450 ms from visible-motion
latency unconditionally. If input and visible motion end together, only 50 ms of
the proposed 500 ms remains for subsequent proof/capture/publication. Measure the
actual quiet-gate contribution and frame-observation delays before accepting or
revising that target. Budget revisions require an explicit recorded rationale
before judging optimization, never weaker meaning, coverage, artwork protection,
readable placement or stale-result rejection.

## Existing evidence and commands

Use the existing replay commands in [tests/replay/README.md](../../../../tests/replay/README.md):
fixed --performance --performance-report, complete --processing with --root, and
live accepted-layer exports/check-live-evidence.py. Run LayoutHoldCheck for session,
navigation, cancellation and Stop regressions. Keep complete rendered/source/meaning
verdicts separate; fixed text cannot qualify model meaning. A requested layer export
runs outside timing and proves an accepted WPF still, not compositor continuity.

Store each new report under the private v1 directory with baseline/candidate and
pair/block index in its filename. Preserve raw failures, scene/source hashes,
protocol commit/hash, limitations and full local review/visual evidence. The
protocol sets conditions for future collection; it does not supply the missing
independent corpus, 30 untouched holdouts, live performance or final chapter evidence.
