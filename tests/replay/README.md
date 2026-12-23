# Captured-view replay

This check replays redistribution-safe synthetic captured views through the real
`SubtitleOverlay` renderer. The default run uses fixed recognized text and fixed
translations, renders every case twice, and compares geometry, line breaks,
font sizes, colors, and output pixels.

`--layout-bench` loads a view's sibling `.cleaning-worker.json` when present and
validates delivered patches against the saved core, text, lettering and mask
reference through `InpaintedArt.Accept`. Without that file, delivered parts remain
explicitly `ArtUnavailable`. Pending parts are accepted only for kept Latin text;
pending translatable parts still reject the final-view benchmark. It also loads
the sibling `.style-support.json` when present and restores each region's style
support plane (bounds, scale, axis hint, labels). Ownership masks are not saved,
so the bench leaves them unset.

Run `ReplayCheck.dll --reconstruction-check --root <product-root> --diagnostics <output>`
for the model-free fake-worker bridge. The root supplies `.venv/Scripts/python.exe`
and `models/tessdata`; no GPU or model inference runs. It checks the old no-gate
failure, accepted-cover skips, neighbor protection, delivered and terminal pixels,
saved-patch rerender parity, pending Latin, and strict saved-state validation.

Run `ReplayCheck.dll --reconstruction-memory-check --root <product-root> --diagnostics <output>`
to repeat that fake-worker fixture at 3840x2088 through both render passes with
one shared OCR wrapper. It prints managed heap and process private bytes after
full GC for every view, verifies identical fixed-text output, and fails if peak
private bytes grow by more than 128 MiB over 30 views after three warmups.
`--memory-views N` changes the measured count for diagnosis. This requires a
primary display large enough for the synthetic view, like other full-size replays.
Both per-view windows close and drain pending dispatcher work: without a message
loop, WPF's queued `PostContentRendered` operation retains each closed overlay
and its frame/style pixel buffers. No forced collection is added to processing.

Auto passage checks preserve ordered child metadata, require one caption per
lobe at a common body size, compare shuffled result order and progressive
completion, and retain the original lettering when a whole passage cannot fit.
A separate independent passage must remain readable in that failure case; withheld
members report `layout-failed`, `visible-source`, and the `readable-placement` limit.
An absent declared sibling also keeps the source visible in final/progressive
renders. The same renderer must recover the complete group when that sibling
arrives, with the established complete-group pixels.
Reports include cover and placement outcomes separately from unreviewed semantic
accuracy. Complete-processing requests use the same ordered passage contexts as
the live session; fixed translations isolate placement from model behavior.

Source-scale checks compare large lettering with identical short ordinary text
and an ordinary connected passage. Qualified large lettering retains its measured
scale; short text alone does not become larger. Reliable small glyph measurements
contribute to the body median before the 12-DIP reading minimum is applied.
Border/artwork pixels and explicit weight/color choices remain checked.
Top-cropped controls retain large-letter sizing on white and RGB254 paper, keep
the narrow 253/tinted cutoff, and require local footprint covers with preserved
border, paper and exterior pixels.
For a fixed set of fully recognized source groups, later translations must not
resize or move an existing Auto caption. The pending-to-complete check uses the
same renderer and compares final pixels with a fresh complete layout. Run this
small source-scale group without the large-view variants using
`--source-scale-only`; the default command still runs the full suite.

Index publication checks compare the last all-ready progressive update with final
publication on the same renderer. Identical inputs must retain caption geometry,
font, text and pixels, and match a fresh final render. A truly pending entry keeps
its entire source rectangle unchanged and defers the index panel. Run this small
case with `--index-publication-only`; it also runs in the default suite.

Auto offset-bubble checks also exercise passage-wide contour searches for small
unqualified children, common sizing, progressive completion and result order.
An independently drawn lower ellipse checks the caption's visible ink center;
the connected contour's wider bounds must not pull its text toward the other lobe.
Independent ink probes must be white before captions are drawn. A qualified
white contour may validate disconnected glyph cores when detection corners cross
its exterior; `qualified-lettering-covered` does not replace independent probes
or establish complete source detection.

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\replay\ReplayCheck.csproj
```

The committed cases cover caption containment, dense-page readable margins
(including a 701-pixel view and gutters inside dark window borders),
colored covers, a sparse passing control, and stylized-text completeness. Text
containers and protected artwork are annotations independent of OCR regions.
The readability cases require large black-on-white margin cards, complete opaque
fill inside an enclosed bubble (including pale lettering outside its detection),
unchanged bubble outlines and exterior pixels, preservation of a second passage
awaiting translation, light captions on dark fills, and dominant source-ink color
when the Auto preset is selected. These checks use the public renderer only.
The source-ink case pairs black interiors with white outlines, the opposite
polarity, and uncertain mixed ink on identical gray paper. Auto preserves
positively measured black ink with its outline and retains contrast fallback when
evidence is absent or the explicit style has no effect. The check also requires
visible dark interiors and light outlines for the default style, plain white ink
without an effect for the no-effect style, independent gray cover probes,
unchanged panel/artwork pixels and explicit Bold/Coral styles.
A 4K view with six closed bubbles requires complete source covers and local
captions of at least 28 DIP in either result order. Its exterior and outlines
allow at most one RGB level of compositing roundoff; alpha and the white
source-ink probes remain exact. This guards against later bubbles losing their
usable area because of a view-size-independent shared work allowance.
An overlapping, ready qualified heading must not discard the neighboring bubble.
While the heading is pending, its entire detected rectangle stays unchanged;
the synthetic reader includes a gray gutter for that conservative fallback.
Once ready, its qualified lettering mask protects the heading while allowing
the bubble's punctuation in the shared rectangle to be covered. The case checks
complete local text, independent artwork and outline pixels, fresh/progressive
pixel equality, repeated output, and a return from ready to pending.
A narrow question bubble must keep the Thai particle `เหรอ` on one line while
retaining its complete caption, local placement and font size of at least 20 DIP.
This regression protects a demonstrated dictionary boundary error; it does not
claim complete Thai word segmentation.
The same public case preserves middle dots and a Japanese-range punctuation
character while retaining the existing untranslated-Japanese failure status and
mixed-text filtering. Replay reports identify association badges by their actual
UID; text changed by the renderer must still be reported as a caption and checked
for completeness.
Pale gaps newly enclosed by a qualified source-lettering cover must also be
filled. A diagonal notch checks that an exterior-connected faint border remains
visible, while an off-detection lettering probe requires full-bubble coverage.
A gray cap above the detected text must become coherent white paper before
captions are drawn. Its public regression preserves every outline and antialias
pixel, a separate gray artwork pocket, and a neighboring passage awaiting
translation, while retaining complete local text at 28 DIP or larger.
The short-utterance case includes larger pale neutral texture dots inside its
closed white bubble. They must not force a margin caption, while separate
darker halftone artwork cases continue to preserve their dots.
A pale narration-box case requires each rendered line to share the box center,
retain the complete text at 43 DIP or larger, and preserve every outline and
exterior pixel. Joined bubbles retain their contour-fitting checks.
A distant closed boundary must still cover faint source-lettering fringes while
preserving a separate passage awaiting translation. An open corridor to the
capture edge and halftone dots outside the source region guard against treating
unbounded paper or textured artwork as an expanded bubble interior.
A disconnected thin diagram must retain every stroke while the source lettering
remains covered and its complete caption remains readable.
A panel-cropped bubble must keep its complete caption above the paper gutter,
preserving every gutter, border and exterior pixel. The synthetic regression
uses paired contour endpoints and an opposing straight panel rule; ordinary
open bubbles retain their existing source-cover and artwork checks.
The stylized fixture deliberately records one heading as
`unresolved-before-recognized-text`; it verifies that the evidence keeps the
missing passage separate from a successfully rendered body caption, rather than
claiming support or assigning an unevidenced detector fault.

## Actual live caption evidence

For the approved live-reading check, the QA build of the app can export its current
accepted caption layer once. Every other build leaves this export out. From the
repository root, build it and create the request before starting a translation
session or navigating to another captured view:

```powershell
.\.tools\dotnet10\dotnet.exe build src/Tsuzuki/Tsuzuki.csproj -c Release -p:Qa=true
New-Item -ItemType Directory -Force .cache/live-qa | Out-Null
New-Item -ItemType File -Force .cache/live-qa/request | Out-Null
```

Start `src\Tsuzuki\bin\qa\Release\net10.0-windows10.0.19041.0\win-x64\Tsuzuki.exe`,
use its normal controls to start translation and leave the source still.
The next confirmed complete or restored caption state writes four files with a
shared timestamp and ID: `.source.png`, `.layer.png`, `.rendered.png`, and `.json`.
The app removes `request` only after successful output. All files remain ignored
and local. A failed or unsupported capture keeps the request for a later attempt.
Snapshots are limited to 16 million pixels for each capture and desktop layer.

This exports the actual accepted WPF canvas, including its clip, without running
a fresh renderer or changing screenshot exclusion. The transparent layer covers
the virtual desktop; the composite covers only `captureBounds`. Captions outside
those capture bounds are preserved in the layer, not in the composite. The JSON
records the running assembly version and module ID, accepted and source
generations, DPI and screen mapping, recognized text, translations, and caption
associations, geometry and fonts. A restored source generation can precede its
accepted generation.

Check one specific exported report with the existing Python environment:

```powershell
.\.venv\Scripts\python.exe tests/replay/check-live-evidence.py `
  .cache/live-qa/<snapshot-id>.json `
  --version "<expected-running-assembly-informational-version>" `
  --source-text "たとえどんなに攻略困難な相手でもね!"
```

Supply a source literal independently read from that captured view; repeat
`--source-text` for other required passages. Omit it only when checking artifact
integrity without making a source-coverage claim. `--version` checks an exact
build version; the module ID is also printed so builds from uncommitted changes
sharing one version can be distinguished.

The script verifies the accepted source PNG hash, decodes all three PNGs, checks
their recorded dimensions and layer transparency, and prints their SHA256 hashes.
It checks caption associations, complete displayed translations (allowing line
breaks and the associated margin number), recorded fonts and the 12 DIP caption
floor. Association badges are excluded from that font floor. Available
translations without captions are reported: browser controls may be skipped, so
they fail this check only when required by an explicit source literal. Required
passages must be recognized exactly and have complete translated captions.

Inspect the source, layer and composite visually as well. Passing establishes
consistency of this accepted WPF still and its recorded associations. It does not
establish correct translation meaning, complete source coverage, compositor
visibility, smooth navigation or absence of flicker. The one requested export
performs image encoding and file writes; exclude that interval from performance
measurements. Without a request, it does no PNG work.

The first live run on 2026-09-28 retains three distinct outcomes under
`.cache/live-qa/`. Snapshot `20260927-221650346-bb552234` has an empty layer while
the maximized app controls exclude the whole desktop; the checker rejects it as
visual evidence. Snapshot `20260927-221711708-932342df` passes with the independently
read colored-opponent literal above and a complete local 24-DIP caption. Its
upper-left bubble still exposes source ink and the right passage uses a margin,
so this is target-passage evidence, not whole-view acceptance. Snapshot
`20260927-221821178-07d44d45` records a later recognition error ending
`目Fでラロ!`; the raw translation retains `ラロ` while the displayed caption
filters it. The checker preserves both the exact-source and complete-caption
failures. That mismatch is not evidence of stale source association.

## Repeated-view performance

Before a new baseline/candidate comparison, use the frozen [T01 prospective
measurement protocol v1](../../docs/plans/reading-quality-tasks/implementation-evidence/T01-measurement-protocol-v1.md).
It declares paired counts/order/noise and resource/live observation limits.
Existing renderer timing remains exploratory; future live measurements are uncollected.

For the opt-in repeated-view rendering budget:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\replay\ReplayCheck.csproj -c Release -- --performance
```

Each case renders nine newly allocated, frozen copies of the same captured view
through public `SubtitleOverlay.Render`, including WPF layout. The median must
fit 16.67 ms, one 60 Hz frame; sample count, p95 and worst time are also printed. This is a development
machine target, not a hardware-independent CI requirement. Existing assertions
compare the final geometry, full caption text and pixels with a fresh render.
Capture, OCR, translation and compositor presentation are outside this timer;
passing does not establish smooth live scrolling in Comet.
For a fixture with `progressiveRegion`, `--performance` also times completion
after that passage becomes ready, separately from fresh and repeated layout.

### Versioned timing/resource evidence

Add `--performance-report <path>` to the same command to preserve structured
measurements, including a run that fails an existing assertion:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\replay\ReplayCheck.csproj -c Release -- `
  --performance --performance-report .cache\reading-baseline\renderer.json
```

Use a fresh path for each run. The report resolves it relative to the current
working directory. Its schema version is 1. It records command arguments,
fixture-manifest hash, exact replay/application assembly hashes and module IDs,
assembly version, runtime, host, clock frequency, captured-view pixel hashes,
fixture dimensions/DPI/zoom/languages, style and effective rendered typefaces.
Model and prompt are `not-used`: this mode fixes recognized text and translations.
Use `--diagnostics` separately for detailed actual font sizes, geometry and pixels.

Each invocation retains one initial-layout measurement and nine repeated-layout
measurements in execution order, with count, median, nearest-rank p95 and worst.
Fresh-renderer layout and progressive completion are named separately. The first
layout is not a cold app/model startup measurement. Repeated layout reuses the
renderer cache with newly allocated frozen frames, rather than establishing live
caption reuse. With nine samples, nearest-rank p95 equals the worst observation.
The existing 16.67 ms median assertion remains unchanged; the report is written
in the command's finalization path, including earlier failed assertions and
partial sample sequences. A failure still produces a nonzero process exit code.

Render intervals include `SubtitleOverlay.Render` and `UpdateLayout`. Frame
cloning, process snapshots, output image encoding/writes and subsequent rendered
view verification are outside the timer. Resource samples record this replay
process's working set, private bytes, managed heap, lifetime OS working-set peak,
allocated bytes and GC counts before/after each block. Point samples are not
peaks. The OS peak covers the process lifetime, and allocation/GC deltas include
cloning and measurement overhead. No worker, whole-machine, GPU, paging or
retained-buffer measurement is inferred from these values.

For a paired baseline/candidate comparison, predeclare independent run counts,
noise margin and host/settings before collecting data; alternate baseline then
candidate and candidate then baseline in one serialized resource-heavy lane.
Retain every failure, raw report and matching executable. First perform a small
repeatability run. This tool does not declare a noise margin or infer an
optimization from a single run. Stop live diagnostic translation using the
normal session controls before OCR/model/replay measurements and restore the
reader's settings afterward. Do not stop unrelated applications to fabricate
normal reader headroom.

Run the small display-free reporting self-check without rendering or models:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\replay\ReplayCheck.csproj -c Release -- --performance-self-check
```

It checks empty results, even-count medians, nearest-rank tails and retention of
an intentionally failed partial run. A renderer report alone does not complete
T01: independently reviewed source/meaning/visual annotations, the unseen split,
complete-processing/live navigation timing, app-off/on source stutter and
co-resident CPU/GPU memory evidence are still required. Navigation-end first
caption budgets (including the quiet gate's contribution to the proposed 500 ms
cached-scroll goal) must be measured separately before being accepted or revised.

### Whole-machine and declared-owner resource sampling

The existing Windows PowerShell host can collect real counters without installing
a dependency or starting/stopping an application. Declare the duration, app/OCR/
translation owner PIDs and a fresh ignored JSON output. Empty worker arrays mean
no declared workers, rather than zero worker cost. Multiple PIDs per owner are
allowed; verify ownership before running. From this checkout root:

```powershell
$owners = @{ app = @(1234); ocr = @(2345); translation = @(3456, 4567) }
.\tests\replay\measure-resources.ps1 -DurationSeconds 60 -ProcessOwners $owners `
  -Output "$PWD/.cache/implement-spec/measurements/v1/resources-A-pair01.json"
```

Use actual PIDs from the identified running build and workers. The collector
samples at monotonic one-second deadlines from t=0 through the declared duration
(duration + 1 scheduled points; maximum duration one day). A missed full sampling
slot remains missing; the collector does not burst samples to hide an overrun.
Raw index, UTC/monotonic timestamps, provider timestamps, collection time and
schedule lateness remain in the report. `samplingComplete` and
`missedScheduledSamples` distinguish a successful command from complete cadence.
A fresh output is mandatory: existing evidence is never overwritten. Samples
stream to disk; normal completion or caught errors finalize the JSON and retain
partial evidence. Forced termination/power loss may leave an incomplete JSON file.

Reports identify the collector hash/host/runtime, declared owners, initial process
identities and every observed lifetime. PID reuse is rejected using process start
time; restarted workers with new PIDs require a new declaration/report. Per-owner
working set, private bytes and OS process-lifetime working-set peaks stay distinct.
Missing/exited/inaccessible processes retain null values and lifecycle/reason.
GPU process instances are associated by their actual PID; missing instances do
not imply zero use. No process command lines or source text/images are collected.

Invariant CIM memory counters report available physical RAM, committed bytes and
commit limit, plus whole-machine page-read/write operations and pages-in/out per
second. Windows GPU adapter/process counters report dedicated/shared usage. The
already-installed `nvidia-smi`, when present and responsive, supplies per-device
free framebuffer/used/total bytes. Its UUIDs are not mapped to Windows adapter
LUIDs, and its free framebuffer is not inferred to be the Windows budget reserve.
Unsupported providers/properties/vendor counters remain null with status/reason.

Summaries label ordinary maxima/minima as sampled extrema; OS working-set peaks
keep the explicit process-lifetime scope. Sequential providers have independent
refresh cadence and can miss pressure between points. Aggregate paging cannot
attribute app/OCR/translation faults or prove pagefile-only I/O. Allocation/GC,
retained-buffer ownership, per-process hard faults and non-NVIDIA free headroom
remain unmeasured. Do not sum unrelated process lifetime peaks. Collector overhead
can affect reading; retain its recorded timing and the normal source-app/background
load rather than closing unrelated applications to improve headroom. Match this
report with the frozen action/phase declaration; it cannot by itself establish
live caption timing, meaning, source safety or feasible resource budgets.

Run the bounded model-free self-check (one-second declaration, two native points):

```powershell
.\tests\replay\measure-resources.ps1 -SelfCheck
```

It checks malformed declarations, local output boundaries, no evidence overwrite,
null/missing counters, sampled-extrema versus OS-peak semantics, PID reuse and
actual declared-owner collection. It launches no OCR/model/application jobs.

## Opt-in diagnostics

`--fixtures` also accepts local cases with `capturedView` (a path relative to the
fixture file or an absolute path), `autoStyle: true`, and `localHeadings` containing
region IDs required to stay at their source locations. Use fixed translations to
isolate presentation on private source images; retain those manifests locally.
Diagnostics are written before semantic verification so failed assertions retain
their rendered evidence. The reference-page baseline is currently failing; the
default synthetic suite does not claim that page's visual acceptance.

Normal runs write no files. Pass a directory to record the generated captured
view, rendered PNG, commit, capture metadata, recognition and translation data,
caption geometry/font/lines/color, stage outcomes, and fallback reasons. Reports
record `captureTargetKind` as `selected-area`, `window`, `screen`, or `unknown`,
separately from the `capturedViewEvidence` image filename. Complete-processing
manifests currently lack the selected target kind, so their reports use `unknown`.

Set `progressiveRegion` to one region ID in a private fixed-result fixture to
check completion on the same renderer instance. That passage starts pending;
its source rectangle must remain untouched. Once it is ready, captions and
pixels must match a fresh all-ready render, and another identical render must
remain stable. This catches earlier captions retaining an obsolete layout when
a later region's source cover becomes available. It checks rendered stills,
not live compositor flicker.

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\replay\ReplayCheck.csproj -- --diagnostics .cache\replay
```

## Complete local processing

### Recognition stability after scrolling

The private full-view regressions in
`.cache/live-qa/c7-recognition-stability/processing.json` and
`original-processing.json` use the two native sources
`20260928-095600537-b3f141a1.source.png` and
`20260928-095459241-c18f34f5.source.png` at 144 DPI. The independently read
upper-left passage is `この私に不可能はないの`, in source rectangles
`[1519,1206,172,223]` and `[1519,981,173,225]` respectively. Each manifest requires
`caption-complete` for passage `shaded-left`; it supplies no recognized text or
translation to the processing pipeline.

With those reader-supplied private sources and manifests available, stop the live
session, run each manifest through the complete-processing command below using
distinct diagnostics directories, then check the resulting report:

```powershell
.venv/Scripts/python.exe -X utf8 tests/replay/check-passage-caption.py `
  .cache/live-qa/c7-recognition-stability/green/c7-scrolled-complete.json `
  --passage shaded-left
.venv/Scripts/python.exe -X utf8 tests/replay/check-passage-caption.py `
  .cache/live-qa/c7-recognition-stability/original-green/c7-original-complete.json `
  --passage shaded-left
```

The check requires exact Japanese characters, the complete returned translation,
local placement and the readable font floor. The original scrolled report must
remain a recorded failure: it reads `この私にプロ前はないの`. A visually well-fitted
caption for that wrong sentence does not pass this regression.

### Running the complete-processing replay

Use a local manifest to run a captured image through comic text detection,
recognition, the local translation worker, and the caption renderer. This mode
requires the normal local models and runtime. Images and generated reports stay
under ignored local paths.

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\replay\ReplayCheck.csproj -- `
  --processing .cache\replay\ex12.json --root . --diagnostics .cache\replay\result
```

`--processing` and `--processing-sequence` run the app's own code for a page: one
`PagePass` per view on the app's `OverlayPageView`, and then the last draw as the capture
loop makes it. There is no other order. `--processing-progressive` is accepted and changes
nothing. Results made before 23 December 2026 without that switch come from a step-by-step
order that no longer exists; it had no title grouping and no lettering recovery, so do not
compare a page with title lettering to them. A view whose pass fails leaves its `<id>.json`
with the reason in `fallbackReason`, `failureStage: "unknown"`, `page-failed` for every
intended passage, and the last page state that the failed look handed out, if there was one.

`--llm-jobs-while-ocr N`, from 0 to 4, lets no more than N translations run while the page
is being read. 0 sends none before the last reading: it is the control that shows how much
the translator slows the reader. The default is 4, every slot. It needs `--reading`.

A trial of a sequence can ask for more than the first look at a page:

- `"pass": "rescan"` looks at the page a second time with its captions up, as after a change
  in the background. The exported result is that of the second look.
- `"pass": "held"` draws nothing until the end, as while the page is moving.
- `"turnFrom": "<fixture>", "turnAfterMs": 500` starts with another page and turns to this one
  500 ms later. The log marks the turn as `trial.turn`. The other page may not be read by any
  trial or left by a second one, or the translator's cache would answer for it. In the report,
  the spans `processing` and `progressive-pipeline` and the `pipeline-*` events of such a trial
  also cover the page that was left; the event log keeps the two passes apart.

A sequence file with an unknown key is refused. `tests/replay/check-scripted-replay.py` runs a
sequence of all these trials, and a page that fails, on scripted workers without a model.

Example local manifest:

```json
{
  "id": "ex12-current-view",
  "capturedView": "ex12.png",
  "dpi": 144,
  "zoom": 1.25,
  "sourceLanguage": "ja-comic",
  "targetLanguage": "th",
  "protectedArtwork": [
    { "id": "face", "bounds": [120, 300, 180, 220] }
  ],
  "intendedPassages": [
    {
      "id": "heading",
      "sourceText": "expected source characters",
      "regionId": null,
      "bounds": [300, 80, 240, 100],
      "expectedStage": "detection-miss"
    }
  ]
}
```

The processing report uses the domain outcomes `detection-miss`,
`region-grouping-error`, `unreadable-region`, `recognition-error`,
`translation-failure`, `caption-placement-failure`, and `caption-complete`. Without an intended-passage
rectangle, missing text remains `unresolved-before-recognized-text`; the check
does not guess which earlier stage failed.

### Colored words inside a pale speech bubble

This opt-in regression uses the approved complete-processing boundary. Supply the
private 1524 × 810 Senmanga captured view as
`.cache/replay/senmanga-acceptance/45-color-dialogue.png`; publisher images are not
included in the repository. Stop the live translation session before running it
so the replay has the local models to itself.

The independently read source passage is `たとえどんなに攻略困難な相手でもね!`.
The original recognizer skipped `攻略困難な`. The following manifest supplies
only the required source literal and location: detection, recognized text,
translation and caption placement all come from the actual processing pipeline.
It preserves the whole captured view and all detected regions.

Run from the repository root. Use a fresh diagnostics directory for each RED or
GREEN attempt; keep both reports and console output.

```powershell
$evidence = ".cache/replay/colored-word"
$phase = "red" # Change to green after the implementation.
New-Item -ItemType Directory -Force -Path $evidence | Out-Null
@'
{
  "id": "45-colored-word-complete",
  "capturedView": "../senmanga-acceptance/45-color-dialogue.png",
  "sourceLanguage": "ja-comic", "targetLanguage": "th",
  "autoStyle": true, "dpi": 96, "zoom": 0.8,
  "protectedArtwork": [],
  "intendedPassages": [{
    "id": "colored-opponent",
    "sourceText": "たとえどんなに攻略困難な相手でもね!",
    "regionId": null, "expectedStage": "caption-complete",
    "bounds": [388, 485, 134, 167]
  }]
}
'@ | Set-Content -Encoding UTF8 "$evidence/processing.json"
if (Test-Path "$evidence/$phase") { throw "Use a fresh diagnostics directory." }
New-Item -ItemType Directory -Path "$evidence/$phase" | Out-Null
.\.tools\dotnet\dotnet.exe run --project tests/replay/ReplayCheck.csproj -c Release -- `
  --processing "$evidence/processing.json" --root . --diagnostics "$evidence/$phase" `
  2>&1 | Tee-Object -FilePath "$evidence/$phase/console.log"
$fullHarnessExit = $LASTEXITCODE
Write-Output "Full harness exit: $fullHarnessExit"
$report = Get-Content -Raw -Encoding UTF8 "$evidence/$phase/45-colored-word-complete.json" | ConvertFrom-Json
$literal = "たとえどんなに攻略困難な相手でもね!"
$stage = @($report.stageOutcomes | Where-Object id -eq "colored-opponent")
$region = @($report.regions | Where-Object recognizedText -eq $literal)
if ($stage.Count -ne 1 -or $stage[0].observedStage -ne "caption-complete" -or $region.Count -ne 1) {
  throw "Complete colored source passage did not reach a caption."
}
$caption = @($report.captions | Where-Object { $_.kind -eq "caption" -and $_.regionId -eq $region[0].id })
if ($caption.Count -ne 1 -or $null -ne $caption[0].fallbackReason -or `
    $caption[0].text.Replace("`r", "").Replace("`n", "") -ne $region[0].translation) {
  throw "The complete translation must be shown locally without shortening."
}
Write-Output "PASS targeted colored passage; full harness exit remains $fullHarnessExit."
```

The recorded RED reports `recognition-error`; GREEN reports `caption-complete`
and shows `ไม่ว่าคู่ต่อสู้จะยากที่จะเอาชนะแค่ไหนก็ตาม!` locally at 24 DIP. Both
full-harness attempts still fail on unrelated toolbar region 5 having no caption.
Keep that failure visible; the focused passage assertion does not establish a
passing whole view. All 13 detected regions retain their geometry and the other
12 recognized texts stay unchanged. Region 4's Thai heading wording varies
between the two runs despite unchanged OCR, so translation equality across every
region is not claimed. Private evidence and the executed assertion script remain
under `.cache/replay/45-colored-recognition/`.

The final paper gate requires median pixelwise minimum-channel brightness of at
least 232 and channel-median spread at most 8. Independent channel medians alone
can mistake separate cyan, magenta and yellow areas for white paper; a CPU input
comparison verifies that this mixed-color control keeps the original luminance
input. The final public replay is retained in `green-joint/`, with the original
RED untouched. Neighboring colored headings, the dark-bubble control and all 54
old chart crops retain their previous recognition inputs.

## Local evidence inventory and limit

Ignored local evidence already includes `.cache/diagnostics/manga-preview/`
frames and OCR output, page 7 and spread 16 OCR/translation/render outputs,
`dense-margin-fallback.png`, and the provenance-controlled inputs described in
`docs/verification-fixtures.md`. These publisher/user images and their
derivatives are not copied into this fixture.

Those files do not identify a current-build EX12 captured view plus target,
DPI/zoom, intended-passage rectangles, and detector-stage output as one matched
record. They therefore cannot establish whether the reported EX12 heading or
the shortened middle-left color passage is a current detection miss,
grouping/recognition problem, translation issue, or old render. A complete local
processing manifest is still required before making or rejecting a bounded OCR
correction for issue #12.

### Display heading replay

`display-heading-treatment` exercises the public renderer with a synthetic red
band and yellow lettering: complete local Thai, source-ink coverage, sampled
fill, solid stroke/glow, explicit color/no-effect overrides, visual reuse,
changed-source invalidation, nearby artwork and Stop. The standard suite has
12 cases. `--performance` measures nine fresh frozen copies of each view; the
median must remain under 16.67 ms. This is renderer timing, not live navigation.

Private fixed-text cases may set `capturedView`, `autoStyle`, `localHeadings` and
`sourceInkPoints`. The last field contains independently annotated original
yellow-ink pixels checked on the cover layer before drawing translated text.
It is a sparse coverage check, not proof that the entire lettering mask is clean.
The three-heading reference remains local under `.cache/replay/reference-page/`.

`whiteSourceCoverPoints` similarly checks independently chosen source-lettering
pixels that should become white paper before captions are drawn. The pale-bubble
regression also checks every outline and exterior pixel remains unchanged. These
checks establish the annotated coverage and protection, not general segmentation.

The enclosed-bubble case also includes variable white paper: a gray strip touches
the outline and crosses source lettering. It must receive solid white coverage
while the complete local caption and every exterior pixel remain intact. Two
negative controls combine that shade with a faint outline and different exterior
paper colors, preventing a wider color range from painting through the border.

The distant-bubble regression also moves a source rectangle by one and two pixels
beside antialiased lettering. All three positions must retain complete local text
at least 24 DIP and white coverage of independently placed source ink, while preserving
pending text and every outline/exterior pixel. It catches source-fringe sampling
failures that otherwise send a readable bubble passage to the margin.

### Visible caption alignment

`check-caption-alignment.py` checks the public fixed-replay report and rendered
pixels. It requires the complete translation, a local black caption, the specified
minimum font size, and a maximum spread between the visible centers of its lines.
It measures changed dark pixels within each reported line row, excluding unchanged
source artwork. Use it for black captions over the supplied source frame, with
uniform line height and no overlapping captions; it does not inspect the fitter's
internal centers or masks.

Keep the private source PNG and a fixed-text manifest under `.cache/replay/`.
The manifest must retain the original captured view, DPI, region order, recognized
text and translations. Run the usual fixed replay first, then check its output:

```powershell
.\.venv\Scripts\python.exe -X utf8 tests/replay/check-caption-alignment.py `
  .cache/replay/latest-lower-alignment/shared-center/latest-lower-alignment.json `
  --region 0 --minimum-font 36 --maximum-center-spread 10
```

The private lower-left passage from live export `20260928-005002932-23775f41`
uses all 17 original regions at 144 DPI. Its baseline visible line centers span
23.5 pixels. A 10-pixel limit allows glyph side-bearing differences while rejecting
that visible stagger without reducing the demonstrated 36-DIP font. The checker
writes `.alignment.json` beside the report for both RED and GREEN. Publisher
images and private captured-view manifests remain outside the repository.

The later live source `20260928-043216909-09048ff5` has a separate regression:
its recovered lower passage must retain all text at 39 DIP while limiting visible
line-center spread to 20 captured pixels. Its original spread is 24.5 pixels.
With `.cache/replay/live-upper-cover/lower-fringe.fixture.json` rendered into
`.cache/replay/lower-fringe/best-anchor-live/`, run:

```powershell
.\.venv\Scripts\python.exe -X utf8 tests/replay/check-caption-alignment.py `
  .cache/replay/lower-fringe/best-anchor-live/lower-source-fringe.json `
  --region 2 --minimum-font 39 --maximum-center-spread 20
```

This check covers the local paragraph's visible alignment and completeness;
the independent source-letter probes remain in the private replay manifest.

### Complete passage with explicit punctuation allowances

`check-passage-caption.py` uses a complete-processing report's existing
`intendedPassages` source literal and bounds. It requires matching recognition,
the entire returned translation in one local caption, and a font of at least
12 DIP. Only punctuation characters explicitly supplied on the command line are
ignored in recognition. The original strict stage outcomes are printed unchanged;
a targeted pass does not turn a failing whole replay into a pass.

The private joined-right regression uses
`.cache/live-qa/joined-right-crops/processing.json` and the original
`.cache/live-qa/20260928-005002932-23775f41.source.png` at 144 DPI. Its required
source is `知力・体力・財力と時の運に第六感！使えるものはすべて使ってやるわ！`.
The processing reports retain every detected region. After the normal
`--processing` replay, run:

```powershell
.\.venv\Scripts\python.exe tests/replay/check-passage-caption.py `
  .cache/live-qa/joined-right-crops/green/joined-right-complete.json `
  --passage joined-right --ignore-punctuation '・！!“”'
```

RED omits the substantive clause `使えるものは`. GREEN retains it and presents the
complete returned Thai locally at 28 DIP. The strict full-width `！` versus ASCII
`!` mismatch still reports `recognition-error`; the targeted assertion records the
explicit allowance. Private `red-run.json` and `green-run.json` preserve the whole
harness exit status and worker provenance. Source images and manifests remain local.

The later 4K joined-right regression uses
`.cache/live-qa/native3a46-recognition-audit/processing.json`, preserving the
complete native capture, detector region `[2283,1180,172,633]` and the same source
literal. Run `--processing` with a fresh diagnostics directory, then:

```powershell
.\.venv\Scripts\python.exe tests/replay/check-passage-caption.py `
  .cache/live-qa/native3a46-recognition-audit/green-edge-neck/native3a46-joined-right.json `
  --passage joined-right --ignore-punctuation '！!'
.\.venv\Scripts\python.exe tests/replay/check-passage-caption.py `
  .cache/live-qa/native3a46-recognition-audit/green-edge-neck/native3a46-joined-right.json `
  --passage lower-left
```

RED loses the entire lower sentence. GREEN preserves every source character
apart from the explicitly allowed exclamation forms, and displays the complete
Thai translation locally at 27 DIP. The lower-left control remains exact and
local at 37 DIP. The whole replay retains its strict punctuation failure; this
targeted pass is not acceptance of the whole view or chapter.

### Bubble area under small detection changes

The enclosed-bubble case also replays a roomy oval with three different
text detections, on white paper and with a pale gray cap. All detections must
conceal the same original lettering and paper probes, keep complete local text
at 24 DIP or larger, and preserve every outline and exterior pixel (one RGB
level of compositor rounding allowed; alpha remains exact). The gray cap retains
a white path to the top of the closed contour so this checks area qualification,
not discovery beyond a search edge blocked by shading. The shorter detection
also requires the bounded search to reach the closed contour after its first
enlargement falls short. The existing open-bottom panel case guards against
covering the adjacent panel while recovering a larger bubble.
Four independent round halftone dots outside the lettering must also remain
unchanged; closure alone does not qualify a panel's artwork as bubble paper.

Connected-block checks include a qualified small child whose first contour search
cannot enclose the passage. It must retry the shared search and conceal both ink
probes while retaining local captions. Unequal detection padding must also keep
covers inside the original annotated lobes, in either response order. A clear
waist in the accepted cover tightens the midpoint division, retaining a two-pixel
fringe; ambiguous contours keep the conservative midpoint. These checks do not
establish translation accuracy.

Connected-block checks include a qualified small child whose first contour search
cannot enclose the passage. It must retry the shared search and conceal both ink
probes while retaining local captions. Unequal detection padding must also keep
covers inside the original annotated lobes, in either response order. A clear
waist in the accepted cover tightens the midpoint division, retaining a two-pixel
fringe; ambiguous contours keep the conservative midpoint. These checks do not
establish translation accuracy.

The exact private regression is under
`.cache/live-qa/shaded-left-shift-audit/`. Run `run.py --dll <ReplayCheck.dll>
--output <new-folder> --cover-probes` for the unchanged full capture, result-order
and detector-box controls. `check-gold.py` replays the chapter-end source and
checks two independently marked gold-art pixels. It retains the pre-existing
whole-view recognition failure separately from its artwork verdict. Images and
manifests remain local.

The later native source in `.cache/live-qa/shaded-left-position-audit/` checks
the same bubble after scrolling with a shorter detection. Its `run.py` preserves
the exact full view, target-first and target-only controls. The full view and
target-first caption must stay local at 34 DIP or larger with all cover probes
concealed. A separate two-passage reduction retains the lower neighbor's detected
text. Target-only deliberately removes that metadata, so the artwork guard now
rejects its unqualified lower glyphs; this retained diagnostic failure is not
counted as a passing reading case. Separate pink-lettering and protected-halftone
fixtures retain the initial RED evidence unchanged.

## Frozen reading evaluation inventory (T01)

The versioned public fixtures/evaluation-v1.json manifest freezes fourteen
synthetic scenes and twenty-five source passages independently of worker output.
Fixture-authored source/Thai controls are not an independently reviewed corpus.
Private images, transcripts, reviews and results belong under ignored local paths.
This package changes no production behavior.

Run small checks without rendering or loading models. Image comparisons use the
existing OCR dependency Pillow (11.3.0) with Python 3.12; for a standalone Python
installation, install only that package with python -m pip install Pillow==11.3.0.
CI installs that pin without the heavy inference requirements.

    .venv/Scripts/python.exe -X utf8 tests/replay/check-evaluation.py --self-check
    .venv/Scripts/python.exe -X utf8 tests/replay/check-evaluation.py --qualify

The first validates frozen input hashes, source annotation coverage and five
negative controls: missing annotation, corrupted recognized name, reversed roles,
dropped visual-block span and protected-artwork intrusion. A 144-DPI/1.25-zoom
control uses physical capture-relative pixels as emitted by SceneItem.From;
do not scale reported rectangles again. The second command currently **must fail**:
executable identity, reviewed corpus, unseen split and live measurements are incomplete.

Check an existing replay diagnostic against an explicit frozen scene:

    .venv/Scripts/python.exe -X utf8 tests/replay/check-evaluation.py --scene contained-dialogue --report .cache/replay/contained-dialogue.json

The manifest is the source-coverage denominator, including the unresolved
stylized heading. Successful body captions cannot erase that miss. Report source
annotations, when present, must agree with frozen source. Recognition, fixed-text
control translation, lossless display and placement have separate failures.
Exact Thai equality applies to fixed-result controls only; processing paraphrases
need independent meaning review and are not judged wrong by string inequality.
Optional canonicalPassages records contain id, ordered regionIds and canonicalThai;
captions must concatenate to that canonical result exactly. Geometry checks retain
the public renderer's complete text, 12-DIP floor, container, collision and artwork
boundaries. They do not inspect pixels, style or compositor visibility; retain the
existing renderer checks and direct observations for those gates.

Manifest locks and inputs with hashMode: canonical-json use SHA256 of UTF-8
json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":")).
This ignores formatting/checkout line endings while freezing JSON values. Other
inputs and evidence use exact file-byte SHA256. Preserve every version and its
adjacent .sha256 lock; create a new version for deliberate corpus changes. Never
update a frozen lock to conceal changed scenes or tuning exposure.

A private manifest may add hashed local-private inputs and processing fixtures.
Each scene's fixturePath references an existing replay suite or processing input;
its source annotations, containers and protected artwork stay local. Review
records use id, explicit ambiguity, and independentReviewEvidence with a local
path, byte sha256, truthful reviewer provenance, and source/meaning/visual flags.
Untouched holdouts also need partition: unseen, frozenBeforeTuning: true and empty
tuningExposure. Unknown or already-tested exposure does not qualify. Agent review
must remain identified as agent review; flags cannot establish absent human review.

--qualify checks required baseline fields, at least 100 unique review records,
at least 30 untouched reviewed holdouts, and hashed qualificationEvidence artifacts
named latency, resources, liveObservation and budgets. Artifact identity and declared
review metadata cannot establish measurement adequacy or review authenticity. Read
the contents against T01's sampling, stage costs, cold/warm distinctions, peaks,
headroom, limits and budgets before promotion. Clearing pendingEvidence alone cannot
satisfy required artifact identity.

Processing passages whose frozen regionId is null are associated independently by
unique intersection with frozen source bounds, followed by exact source-literal
verification. Output/report-assigned IDs cannot substitute for that evidence.
Ambiguous regions or one region spanning separate annotated blocks fail grouping;
a nearby corrupted literal fails recognition. Resolved output IDs also apply the
frozen local-container constraints.

Every capturedView image referenced by a frozen scene fixture needs exactly one
local-private input with a raw file-byte SHA256. Paths are resolved relative to
the fixture, as in the replay runner. The JSON lock cannot hide a changed image.
When checking a report, capturedViewEvidence must identify a PNG with the same
dimensions and every decoded RGBA byte as that frozen source. PNG compression or
metadata may differ; no pixel tolerance, resizing or color correction is allowed.
Missing/corrupt images and Pillow decompression-bomb errors fail explicitly, and
the 16-million-pixel bound is checked before loading either image's pixels.

### Complete-processing timing report

Add `--processing-report` to the existing saved-view processing command:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\replay\ReplayCheck.csproj -c Release -- `
  --processing .cache\implement-spec\local-manga\page-01-processing-v1.json --root . `
  --diagnostics .cache\implement-spec\baseline\processing-original-01 `
  --processing-report .cache\implement-spec\baseline\processing-original-01.timing.json
```

Use a fresh report/diagnostics path for every declared run; root owns the single
heavy lane. Normal processing without the option retains its original requests.
The opt-in report retains raw Stopwatch ticks. It holds the pass's own `pipeline-*`
stages and the `progressive-pipeline` and `render-final` times. Translation arrival times
are not isolated inference durations. One point inventory per view,
`owner-point/progressive-complete`, identifies observed worker descendants/PIDs and prints
them for the existing resource sampler.
It runs after `processing-end`, outside every timed span. No transient peak is inferred.

The app's event log is written beside the report as `session-<utc>-<pid>.jsonl`, with
`trial.start` and `trial.end` around each trial of a sequence. It names no fixture.
`tests/pipeline-timeline.py <that file>` shows how long each part of a page took, and with
`--order` whether anything came out of order.

Binary/module/runtime, configured model/worker/native assets, source/settings hashes
and actual rendered fonts are retained. Asset hashing occurs before processing
start and warms file caches; actual provider/precision, expanded prompts and worker
runtime version are unobserved where the existing APIs do not expose them. Each run
uses fresh worker instances; OCR remains resident during translation. This is not
warm/cache/live-navigation evidence. Quieting, live capture/comparison, scroll proof,
visible first caption, live publication and compositor costs stay explicitly null.
Stage timers end before diagnostic export; failure reports preserve raw events and
existing diagnostics. The existing `--performance-self-check` additionally verifies
positive raw processing ticks, failed-report/schema retention and null unmeasured
boundaries without starting workers. One run does not establish median/p95 tails,
feasible budgets, meaning, source safety or chapter acceptance.

### Ordered offline warm/cache processing

#### Recorded canonical translations for candidate comparisons

`fixtures/recorded-translation-worker.py` is a QA-only `REPLAY_WORKER`. Record one
real run, then replay the same whole-passage responses on later candidates. The
product worker and its four-slot inference are unchanged. The wrapper speaks worker
protocol 2 on both sides: recording passes every line on, cancels included, while
several passages are open. Replay imports no model
runtime and starts no translation child; it answers `start` itself. OCR/reconstruction
in a processing run still use their normal models. A request with a setting that the
store does not know fails.

The JSONL store holds a pinned identity header and complete exchanges, one passage
each. They keep the request and response shape of protocol 1 (schema 1), so a store
that a protocol 1 build recorded, with several passages per exchange, replays too. Its
per-passage lookup uses ordered source blocks, scope, languages and
glossary suppression, independent of completion order. Identity
pins model bytes, Python/native/compatibility assets, worker implementation, prompt,
grammar, glossary and output-budget policy. Actual prompt/output/context token
budgets and all canonical provenance are validated and retained. Model files must
remain available for hashing in replay; hashing does not load them for inference.
Use the candidate's real worker path so a changed configuration fails validation. To
compare two builds of the app on one recording, keep `REPLAY_REAL_WORKER` on the worker
that made it, beside its own `.tools`: replay hashes that worker and does not start it.
Whole canonical text returns through `LocalTranslator` and lobe distribution runs
again with the candidate's geometry.

A missing key ends its request with the error "lookup miss". While recording, an
invalid proof or a conflicting response for one key ends its request with an error too.
A missing or damaged store, changed assets/settings and a real worker that stops end
the wrapper (exit 2, the reason on stderr). In each case ReplayCheck
exits nonzero. There is no model fallback on a replay miss. New OCR/grouping output
can legitimately require a new recording; do not substitute an old lobe string.
The stored requests leave out `id`, `gen` and `pass`, which differ in every run.
One writer owns a store. Successful exchanges are flushed before the app gets the result;
an interrupted/truncated JSONL fails validation rather than silently losing its tail.
Record mode can append after validating the same identity; a different response for
an existing key fails instead of choosing one. Preserve failed-run evidence.

Both modes set report-level `performanceEligible=false`; raw clocks are diagnostic,
excluded from inference and end-to-end performance comparisons. Replay reports
`translationRuntime.kind="recorded"`, store SHA256, `observedParallelism=1` and
`nativeModeObserved=false`. Historical native timing stays in the store but is
removed from replay protocol proofs. Record mode is labeled `recording-live` and
retains the real worker's parallelism, with recording overhead disqualifying timing
claims. A store recorded before 23 December 2026 without `--processing-progressive` comes
from the step-by-step order that no longer exists. It grouped no titles and recovered no
lettering, so such a store can miss passages, and a miss fails the run.

PowerShell, from a fully provisioned candidate worktree (use fresh private output
folders; the record command below runs real models and needs the normal GPU lane):

```powershell
$repo = 'D:/Codingspace/translater-window'
$candidate = (Get-Location).Path
$dotnet = "$repo/.tools/dotnet/dotnet.exe"
$sprint = "$repo/.cache/implement-spec/qa/sprint-16-20261128"
$sequence = "$sprint/seq/sen-dev.json"
$build = "$env:TEMP/recorded-replay-build"
$record = "$env:TEMP/sen-canonical-record-01"
$replay = "$env:TEMP/sen-canonical-replay-01"
$env:DOTNET_TieredCompilation = '0'
$env:PYTHONIOENCODING = 'utf-8'
& $dotnet build tests/replay/ReplayCheck.csproj -c Release -o $build -p:UseSharedCompilation=false
$env:REPLAY_WORKER = "$candidate/tests/replay/fixtures/recorded-translation-worker.py"
$env:REPLAY_REAL_WORKER = "$candidate/local-model/worker.py"
$env:REPLAY_MODEL_DIR = "$candidate/models/hy-mt2"
$env:LOCAL_TRANSLATOR_DEVICE = 'auto'
$env:REPLAY_RECORDING_STORE = "$record/sen.translation-recording.jsonl"
$env:REPLAY_RECORDING_MODE = 'record'
$recordArgs = @($dotnet, "$build/ReplayCheck.dll",
  '--processing-sequence', $sequence, '--root', $candidate, '--reading', 'best',
  '--diagnostics', $record, '--processing-report', "$record/report.json")
& "$candidate/tests/gpu-lane.ps1" @recordArgs

# On a later candidate, rebuild from that worktree and reset $candidate,
# REPLAY_WORKER, REPLAY_REAL_WORKER and REPLAY_MODEL_DIR to its matching assets.
# Keep REPLAY_RECORDING_STORE pointing to the original immutable recording.
$env:REPLAY_RECORDING_MODE = 'replay'
$replayArgs = @($dotnet, "$build/ReplayCheck.dll",
  '--processing-sequence', $sequence, '--root', $candidate, '--reading', 'best',
  '--diagnostics', $replay, '--processing-report', "$replay/report.json")
& "$candidate/tests/gpu-lane.ps1" @replayArgs
```

`REPLAY_RECORDING_MODE` and `REPLAY_RECORDING_STORE` are required with this wrapper.
`REPLAY_REAL_WORKER` defaults to this checkout's `local-model/worker.py`; explicitly
set it when using a copied build. `REPLAY_MODEL_DIR` uses the existing replay seam.
`LOCAL_TRANSLATOR_DEVICE` defaults to `auto` and is part of the identity.
`REPLAY_RECORDING_REVERSE=1` collects the requests of 100 ms and answers the last one
first, for QA only. Unset it
for normal comparisons. Clear all `REPLAY_*` overrides when returning to live QA.
`TSUZUKI_LLM_FAULT` works while recording; replay refuses to start with it.

Import/inspect existing outputs (model-free):

```powershell
& "$repo/.venv/Scripts/python.exe" tests/replay/fixtures/recorded-translation-worker.py `
  --import-outputs "$sprint/out-v22n" "$sprint/out-v22t" `
  --store "$env:TEMP/imported.translation-recording.jsonl"
```

Import recursively merges `*.translation-recording.jsonl` sidecars, validating all
identities, response proofs and duplicate keys before creating a fresh store. It
prints view/report/store counts. Existing exports without complete exchanges are
rejected: region translations, prepared lobe targets, request hashes and caption
strings cannot reconstruct the original canonical response. The November 28 V22
audit found 236 + 54 saved views and 5 + 1 keyed reports, but **zero complete
exchange stores** in `out-v22n`/`out-v22t`; a fresh real recording is required.

Model-free checks (no GPU lane needed):

```powershell
& "$repo/.venv/Scripts/python.exe" tests/replay/fixtures/check-recorded-translation.py
& $dotnet "$build/ReplayCheck.dll" --recorded-translation-check --root $repo
```

The Python check records a synthetic child with several requests open and one canceled,
then verifies replay starts no child, both completion orders, a protocol 1 store,
source/configuration/budget rejection, conflicting
responses, loud misses and import refusal. The C# check passes recorded replies
through the real `LocalTranslator`, validates whole-passage associations and lobe
distribution under both completion orders, exercises warmup/misses, and checks
report markers. These checks establish transport repeatability, not translation
quality, the Sen-dev acceptance gate or preservation of named artwork crops.

Use `--processing-sequence <json>` instead of `--processing`, with a required
`--processing-report`. The ordered schema is deliberately small; fixture paths
resolve relative to the sequence JSON:

```json
{
  "schemaVersion": 1,
  "trials": [
    { "fixturePath": "../local-manga/page-01-processing-v1.json", "trialClass": "warmup" },
    { "fixturePath": "../evaluation-freeze-v1/pdf-scenes/pdf-v1-page-034-source-v3-processing-v2.json", "trialClass": "warm-uncached" },
    { "fixturePath": "../local-manga/page-01-processing-v1.json", "trialClass": "cached-revisit" },
    { "fixturePath": "../evaluation-freeze-v1/pdf-scenes/pdf-v1-page-034-source-v3-processing-v2.json", "trialClass": "cached-revisit" }
  ]
}
```

Use only frozen development fixtures, preserving their source/meaning/visual
expectations. Every intended passage requires a known `expectedStage`; missing
or unknown oracles reject before OCR. The earlier dense v1 fixture omitted that
field; preserve its bytes and cold reports. The example uses the private v2 at
`.cache/implement-spec/evaluation-freeze-v1/pdf-scenes/pdf-v1-page-034-source-v3-processing-v2.json`,
raw SHA256 `013d72d264e83b7d1013662b6609c7d365b5946ffb2ca4367df521f033d0afbf`.
Its declaration is `baseline/renderer-actual-source-v1/dense-fixture-correction.json`
under the ignored implementation cache. Only source-driven caption-complete
expectations were added; source/visual expectations remain unchanged.

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\replay\ReplayCheck.csproj -c Release -- `
  --processing-sequence .cache\implement-spec\baseline\warm-sequence-v1.json --root . `
  --diagnostics .cache\implement-spec\baseline\warm-sequence-run-01 `
  --processing-report .cache\implement-spec\baseline\warm-sequence-run-01.timing.json
```

Before the first trial the harness warms the reader and rehearses the app's made-up page,
as the app does before Start: the first trial shows the first page of a session. The log
has the rehearsal under page generation -1, and the timeline leaves it out.
The first trial is explicit warmup, a first-use fixture is declared warm-uncached,
and an earlier fixture is declared cached-revisit. These labels describe the
recipe: unchanged source/settings and matching completed translation request keys
are recorded separately. The event log beside the report says which passages were
sent (`llm.passages`) and when a worker started (`llm.worker-start`,
`ocr.worker-start`); a passage that was not sent came from the app's cache or from
the look before. A new scene can share some prior keys.
For both scenes' warm uncached samples, predeclare independent sequences with
opposite warmup order. Do not mix warmup with subsequent trial statistics.

One OCR/translation wrapper pair remains alive for the sequence and is disposed
at its end; owner points provide actual process evidence. OCR reruns every trial
without known-region reuse. Translation uses the app's cache in `LocalTranslator`,
because the worker keeps no translations; this is not the live session's caption
restoration. Every Replay window is fresh, so
renderer cache lifetime is fresh per trial. Stage events carry trial order/class
and known request-key history; the process inventory runs between the timed trials.
Identity hashing precedes the first trial, warming OS caches. Diagnostics are
separated under `trial-01`, `trial-02`, etc. Completed-phase quality assertion
failures remain failures and permit later trials. So does a page with a passage
that the translator gave up (`trial-end` with `recoverable: true` and
`failureCode: "untranslated"`). Any other failed or canceled processing stops the
sequence and records its unattempted tail. Any retained failure exits 1.

The existing `--performance-self-check` verifies shared lazy worker wrappers,
ordered trial classes, actual request-key history with null hit telemetry,
retained post-processing/canceled failures and invalid oracles without models.
The single-fixture CLI remains unchanged. Root owns all actual heavy collection;
use fresh declared output paths and preserve the frozen six cold-process reports.
This offline sequence does not establish live warm/cache first-caption budgets,
source scrolling app off/on, quieting/capture/publication/compositor timing,
sustained resources, correct meaning/placement or chapter acceptance.

### T14 frozen-frame comparison prototype measurement

With `--performance --performance-report`, each measured renderer block now
records ordered `frameComparisons`: raw Stopwatch ticks/duration, logical bytes
copied by successful CopyPixels calls, actual rented array capacity, peak bytes
owned by that single scratch lease, exact equality or incomplete/canceled status.
No callback or comparator clock runs when the report is absent. This stage
includes rent, conversion/copy, comparison and pool return; report collection is
outside its stage clock. It does not identify first-layout's other hot methods.

Before changing behavior, root measures the unchanged full-frame comparator on
declared original, dense and 3840x2160 fixed-text controls using the same existing
caller and fresh output paths. Freeze counts/order/build identities and measured
noise before matched candidate collection. The prospective candidate goal is at
least 31.6 MiB (33,135,001.6 bytes) less peak distinct active 4K comparison scratch,
based on actual measured lease capacities, separately from unknown ArrayPool
retention or process working set/private commit. This is not a promised saving.
Repeated layout median must remain at most 16.67 ms; matched first-layout/redraw
results must not materially regress beyond the measured, predeclared noise.
Prototype remains unpromoted pending those root runs and parity/lifecycle checks.
Existing `--performance-self-check` also verifies exact equality, changed last
pixel/final partial chunk, cancellation and scratch sample semantics without models.

The prototype now compares full-width strips using at most 256 KiB of requested
scratch (or one row for unusually wide inputs), checking every BGRA byte including
alpha and the final short strip. Actual pool capacity remains reported; copied
bytes are not reduced for an equal frame. Cancellation is checked between strips
and again after the final strip before accepting equality. Frame/cache identity
updates remain conditional on a complete exact match. No source-cover, OCR, model
or publication code is changed; paired root measurements still decide acceptance.
