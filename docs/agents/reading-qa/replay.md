# Offline replay and automated checks

Read the [workflow and setup](README.md) first. Commands below use its PowerShell
variables and run from the product checkout. Keep baseline outputs immutable and use
fresh candidate tags. The same captured views must appear in both sides of a comparison.

## Build identity and output isolation

```powershell
$build = Join-Path $evidence 'replay-build'
& $dotnet build tests/replay/ReplayCheck.csproj -c Release "--property:OutDir=$build/replay-out/"
if ($LASTEXITCODE -ne 0) { throw 'Replay build failed' }
$env:REPLAY_ROOT = $build
```

`REPLAY_ROOT` is the parent of `replay-out`, not the DLL directory. Do not rebuild
this output while a replay uses it. Keep Git HEAD, dirty diff, command, runtime,
model/prompt/cache and dataset identity in the round notes. After replay, verify
`report.json`'s assembly informational versions and hashes. A commit field can refer
to a different checkout; equal version strings can also hide dirty-build differences.
Do not substitute an old scratchpad assembly after a failed build.

## Reuse or derive scenes

The three comparison sets are `cd-live7` (26 views), `sen-live` (32), and `ty-live`
(27), as of round 18. Broader regression sets include `cd-survey`, `cd-live-all`,
`ty-survey`, and `sen-survey`. Choose affected sets plus negative controls during
iteration, then the declared full sets for the comparison. Count actual scene files
instead of assuming the historical counts still hold.

To derive a new set from a live run:

```powershell
& $python "$qa/tools/scenes.py" "$qa/<live-run>/run/*.source.png" "$qa/<new-set>"
```

Replace placeholders with actual existing inputs and a new output directory. This
helper collapses adjacent frames with identical 32×18 signatures and writes
`vNN/view.png` plus `scene.json`. It sets DPI 96/zoom 1 and leaves intended passages
and protected artwork empty. These are development replay inputs, not independently
annotated acceptance fixtures. Preserve the mapping to original exports and check
dimensions, DPI, zoom and capture identity before using them for geometry claims.

## Product replay: Hy-MT2

```powershell
$set = Join-Path $qa 'sen-live'
$tag = $round + '-hy'
$out = Join-Path $set "out-$tag"
if (Test-Path $out) { throw 'Choose a fresh output tag' }
Remove-Item Env:REPLAY_WORKER, Env:REPLAY_MODEL_DIR, Env:PRODUCT_ROOT -ErrorAction SilentlyContinue
& powershell -NoProfile -ExecutionPolicy Bypass -File tests/gpu-lane.ps1 $python "$qa/tools/narrow.py" $tag $set
$expected = @(Get-ChildItem -Path "$set/*/scene.json" -File).Count
$report = Get-Content -LiteralPath "$out/report.json" -Raw | ConvertFrom-Json
if (-not $report.succeeded) { throw "Replay failed: $($report.failure)" }
if ($report.sampleCount -ne $expected) { throw 'Replay did not cover every scene' }
$report.identity | ConvertTo-Json -Depth 10
```

Use a dedicated shell if it already has important replay overrides. `narrow.py`
uses the fixed product root, even when launched from another worktree. It builds a
sequence with a warmup followed by warm-uncached trials, writes `sequence.json`,
`report.json`, `replay.log` and `trial-*`, then prints cramped-caption counts. It does
**not** propagate the child replay failure. Inspect the report, log and expected
rendered-view inventory, not just its exit status or first printed line.

For a developer worktree, invoke the built replay DLL directly with that checkout's
`--root`; setting `REPLAY_ROOT` alone does not change `narrow.py`'s product root:

```powershell
# Set these to the assigned worktree, its DLL, a fresh output and a prepared sequence.
& powershell -NoProfile -ExecutionPolicy Bypass -File tests/gpu-lane.ps1 $dotnet $replayDll --processing-sequence $sequence --processing-report "$out/report.json" --root $candidateRoot --diagnostics $out
if ($LASTEXITCODE -ne 0) { throw 'Candidate replay failed' }
```

A sequence has `schemaVersion: 1` and at least two `trials`, each with `fixturePath`
(absolute or relative to the sequence) and `trialClass` (`warmup`, then
`warm-uncached`). Reuse the existing sequence format rather than adding a runner.
For one scene use `--processing <scene.json>` instead of `--processing-sequence`.
Retain the same report gate and artifact checks for direct invocations.

A replay runs the app's own code for a page (`PagePass` on `OverlayPageView`) and exports
the final overlay, including placement traces and the cleaned-only image. There is no other
order; `--processing-progressive` is accepted and changes nothing. Folders made before
23 December 2026 without that switch come from a step-by-step order that no longer exists:
do not compare their pages with title lettering to a new run. A trial can also ask for a
second look at the page, for a page that is moving, or for a page turn: see
`tests/replay/README.md`.

Each run with `--processing-report` also writes the app's event log beside the report,
as `session-<utc>-<pid>.jsonl`. For pipeline timing, fold it with
`& $python tests/pipeline-timeline.py $out`. The report records the resolved caption
profile, OCR and native translation stages, preparation and render durations; `TIMING`
log lines preserve events if the run is interrupted. Compare identical inputs and
reading modes, exclude warmups, and use `progressive-pipeline` and `render-final`
durations. This does not measure live capture, browser page turns or compositor
visibility.

Three things change what such a run measures. `--llm-jobs-while-ocr N` (0 to 4) limits the
translations that may run while the page is still being read; without it the app's own value
counts. `TSUZUKI_OCR_FAULT` and `TSUZUKI_LLM_FAULT` spoil one request of a worker, to see
what is left on the page (`local-ocr/README.md`, `local-model/README.md`); never set them
for a comparison. The harness rehearses the app's made-up page before the first trial, as
the app does, so the first page is not the first work of the process.

To replay a reading mode, append `--reading fast`, `--reading best`,
`--reading custom:on:off` (inpainting only), or `--reading custom:off:on`
(auto-styling only) to the direct DLL command above. The switch sets both the OCR
session's inpainting option and the caption's auto-styling flag. Omit it to retain
the scene's `autoStyle` and the existing OCR default. Use a separate output folder
for each mode. `--reading-combinations-only --diagnostics <folder>` runs the
model-free four-mode regression and writes a source | Fast | Best | Custom(on,off)
| Custom(off,on) sheet using a validated synthetic art patch.

The current replay factory leaves `LocalTranslator.Series` unset. Existing captured
scene files do not restore the live window title, so these runs do not qualify
series-specific term sheets or editor corrections. Keep their visible name errors
in the grades and report this context limit. A title-qualified live check is separate
evidence; do not silently add series data to a frozen comparison halfway through.

## Model-free saved-view layout benchmark

```powershell
$env:DOTNET_TieredCompilation = '0' # Use the same JIT policy for every compared build.
& $dotnet $replayDll --layout-bench "$qa/t18-r3/out-sen-fast" --layout-scenes "$qa/live24d-sen" --reading fast --layout-report "$evidence/layout.json"
# On the candidate, append --layout-baseline <round2-layout.json> --layout-expect <head-layout.json>.
```

This renders saved regions, translations and pixels through `SubtitleOverlay` with
matching scene DPI/settings, without OCR or models. Each view gets one warmup,
three fresh-overlay samples (`--layout-samples` overrides this), and an untimed
profile of fit/wrap/segmentation calls, budgeted background samples and inclusive
stage times. Reports retain font/line digests and save after every view. Comparisons
enforce <=1.2x baseline median and exact digests; cleanup and raster export are
outside timing. Saved exports omit canonical passage text and inpainting bytes:
joined lobes use their published text and delivered patches remain unavailable.
Use identical inputs/mode on both builds; this qualifies layout, not redistribution
or inpainting, and leaves frozen expectations untouched.

`--diagnostics <directory>` additionally exports an untimed saved-pixel render and
caption bounds after each view. On memory-constrained hosts, pass one `trial-*`
directory per process and run processes sequentially; compare the same inputs and
JIT policy. Check a task's stricter timing limit separately (T18 uses 1.10x).

## Saved split regression controls (model-free)

`local-ocr/check.py --visual-source-check <ty-live-v17-full>` checks the marked
recoveries plus v07/v15/v17 passage boundaries, the intact v14 white-dog balloon and
v16 residual ownership from the saved captured-view PNGs.
`dotnet run --project tests/replay/ReplayCheck.csproj -c Release -- --split-source-check <ty-live-v17-full> --split-baseline <ty-live-v9-full> --diagnostics <output>`
checks the matching layout boundaries and the lower poem's actual published Thai,
plus local placement of v05 r8, v08 r25/r30/r33 and v23 r16 with both exports' fixed
Thai, and v08 r13's size and anchoring with fixed V9 text. It retains full-view context, removes the
proven redundant residual when using older V16 exports, and validates/reuses saved
cleaning-worker patches (unavailable patches remain missing). These checks require
the private exports; they do not run models or qualify fresh OCR/translation.

## Sonnet comparison and cache provenance

The adapters below speak worker protocol 1 and build on `worker.serve`, which no
longer exists. Until they are ported to protocol 2 (`local-model/README.md`), run
both sides of such a comparison with a build of commit `678d036` or older and set
`PRODUCT_ROOT` to that checkout.

Use the same build and scene set as the Hy-MT2 run. Set a fresh tag and log:

```powershell
$tag = $round + '-sonnet'
$out = Join-Path $set "out-$tag"
if (Test-Path $out) { throw 'Choose a fresh output tag' }
$env:REPLAY_WORKER = Join-Path $qa 'tools/sonnet_worker.py'
$env:PRODUCT_ROOT = $product
$env:SONNET_MODEL = 'claude-sonnet-5-5'
$env:SONNET_LOG = Join-Path $evidence 'sonnet.jsonl'
# For a fresh translation comparison, remove SONNET_CACHE.
Remove-Item Env:SONNET_CACHE -ErrorAction SilentlyContinue
& powershell -NoProfile -ExecutionPolicy Bypass -File tests/gpu-lane.ps1 $python "$qa/tools/narrow.py" $tag $set
$report = Get-Content -LiteralPath "$out/report.json" -Raw | ConvertFrom-Json
if (-not $report.succeeded) { throw "Replay failed: $($report.failure)" }
if ($report.sampleCount -ne $expected) { throw 'Replay did not cover every scene' }
Remove-Item Env:REPLAY_WORKER, Env:PRODUCT_ROOT, Env:SONNET_MODEL, Env:SONNET_LOG, Env:SONNET_CACHE -ErrorAction SilentlyContinue
```

For layout-only iteration, replace the cache-removal line with a `SONNET_CACHE`
assignment to existing JSONL logs separated by semicolons. Cache keys are
`(kind, source, balloons)`;
later valid replies win. **The key omits model, prompt and glossary identity.**
Select only logs with known compatible provenance and record them in the round
notes. Cache misses still call Claude: this is not an enforced offline-only mode.
A changed prompt/model/glossary comparison needs fresh translations. Cached runs
cannot measure fresh-model latency. If interrupted, clear overrides before another
run and preserve the partial JSONL log.

The QA worker invokes the installed CLI directly, using subscription authentication:

```text
claude -p --model <SONNET_MODEL> --tools "" --no-session-persistence --strict-mcp-config --setting-sources "" --effort low --system-prompt <SYSTEM>
```

It sends the `Items:` JSON through stdin; `SYSTEM` is defined in
`qa/tools/sonnet_worker.py`. Joined items are translated as one utterance with one
output line per balloon. It retries unusable replies and falls back to C# distribution
when line counts do not match. Keep `items`, raw `reply` and `stderr` logs. A CLI
session limit is an interrupted run, not an empty successful translation. Do not
change authentication or install another model to hide that failure.

## GPT-6-Luna replay comparison

The preserved [run-local adapter and helpers](../../../../qa/live-luna-20261022-batch4/)
reuse the Sonnet worker's batching and JSON-lines product protocol, replacing its
model call with `codex exec -m gpt-6-luna`. Calls use low effort, an ephemeral
read-only CLI session, disabled tools, and a strict schema requiring exactly the
requested IDs. Historical Sonnet cache inputs and loaded entries are cleared. The product's normal
in-process passage cache can still reuse identical passages within a sequence. This
is a QA adapter only; it does not add a remote translator to the product. Its
inherited Sonnet prompt lacks series/glossary context, as the historical Sonnet
prompt does.

The adapter advertises a maximum batch of four whole passages. Each CLI call stays
serial; up to four sibling passages share its prompt context. This differs from
the historical Sonnet adapter's advertised parallelism of one and may change
translation choices. Record that difference when comparing quality. The earlier
single-passage Luna attempt was deliberately superseded after nine diagnostic
views; its outputs remain separate and must not be mixed into this candidate.

From the product checkout, run the fake subprocess check (it dispatches no model):

```powershell
$qaRun = Join-Path $qa 'live-luna-20261022-batch4'
& $python (Join-Path $qaRun 'check_luna_worker.py')
if ($LASTEXITCODE -ne 0) { throw 'Luna fake check failed' }
```

Run the 26/32/27 scenes, serially under the GPU lane (85 total):

```powershell
$gpuLane = Join-Path $product 'tests/gpu-lane.ps1'
$benchmark = Join-Path $qaRun 'run-benchmark.ps1'
foreach ($set in @('cd-live7', 'sen-live', 'ty-live')) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File $gpuLane powershell -NoProfile -ExecutionPolicy Bypass -File $benchmark -Set $set -Translator luna
    if ($LASTEXITCODE -ne 0) { throw "Luna benchmark failed for $set" }
}
```

The runner fixes the output tag to `out-live-luna-20261022-$Translator-batch4` and
refuses an existing target. It reuses the original run's recorded replay DLL, so
both translators use the same build. The Hy baseline uses the original runner and
tag `out-live-luna-20261022-hy`. For another run, use a fresh helper directory,
unique output tag, isolated CLI logs and an explicitly identified replay DLL;
preserve partial and failed outputs. The [four-passage smoke](../../../../qa/live-luna-20261022-batch4/identity.json)
passed in one CLI call, including a joined passage, progressive index mapping and
four canonical proofs. The fake check also covers exact keys, failure propagation
and retrying only the malformed joined item. See the [batching review](../../../../qa/live-luna-20261022/batching-review.md)
and [current results](../../../../qa/live-luna-20261022/results.md) for benchmark status.
Metadata's `batchSize: 4` is the configured maximum; `request.txt` records actual
items, including smaller final batches or retries. Metadata records the requested model, not the
effective backend version. The smoke and its CLI startup/cold-warm conditions do not
support a latency ranking.
The inherited engine retries a reply containing Japanese/CJK text once and can
then return a still-mixed reply. Exact JSON keys and nonblank strings do not prove
Thai-only output. The October 22 Tameshiyo Luna run retained `皇后` after retry;
the display sanitizer removed it and the joined-text check failed. Preserve such
failures and inspect the raw reply, final captions and source meaning separately.

Windows PowerShell 5 can turn native stderr into a terminating error under
`$ErrorActionPreference = 'Stop'`, interrupting a replay before its final report is
written. The current run-local runner scopes `Continue` to the native invocation,
restores `Stop`, then checks the process exit code and report explicitly. A fake
stderr/exit-7/final-output check covers this behavior. Tameshiyo's first Hy attempt
retains 27 diagnostics but no final report; its fresh retry uses
`out-live-luna-20261022-hy-retry`. Do not relabel the first attempt as a pass or
overwrite it. See the round index for the retry outcome.

## Audit outputs and compare

```powershell
& $python "$qa/tools/lobe_audit.py" $out
& $python tests/placement-metrics.py $baselineOut $out
```

Set `$baselineOut` to the identified baseline's output over the same scenes. Read
`audit.txt`, `lobes*.png` and `suspects*.png`. `OK` checks presence, margin/badge use
and repeated strings; it does not establish correct meaning or clause boundaries.
Review the full source image too, because detector-derived crops cannot reveal text
the detector missed.

Placement metrics are proxies: `small` uses 80% of the view's median font size
(with a 0.5 DIP tolerance), `off_page` uses flat columns, `ruled` uses straight dark
lines, `margin` counts margin fallback, and `art` estimates covered detail. Compare
caption/view denominators. A missing caption must not appear as a quality gain.
Investigate increases and retain concrete examples; no failure-count regression is
silently accepted. New coverage can change the denominator, so explain the cause
rather than weakening an expectation to restore a number.

## Automated suite and logs

```powershell
$checkOut = Join-Path $evidence 'check-build'
& powershell -NoProfile -ExecutionPolicy Bypass -File tests/check-all.ps1 -Dotnet $dotnet -Python $python -OutRoot $checkOut
$checkExit = $LASTEXITCODE
$checkLogs = Join-Path $env:TEMP ('check-all-' + (Split-Path $product -Leaf))
Copy-Item -LiteralPath $checkLogs -Destination (Join-Path $evidence 'check-logs') -Recurse
if ($checkExit -ne 0) { throw 'Automated suite failed; inspect preserved logs' }
```

For a worktree, use its script and leaf name. `OutRoot` must be absolute. The script
runs every step despite failures and returns 1 if any fail; the per-worktree logs
are overwritten on the next invocation, so retain them with the round. Read skip
messages as well as the summary. `-SkipPython` omits every step after `bridge`, among
them the page pipeline, the scripted replay and the checks of the log, and is not the
full suite; display-dependent checks may skip on a smaller screen. Contract checks
use fakes/self-checks and do not establish real-model reading quality.

For a change of the pipeline, `tests/pipeline-gate.ps1 -Tag <new tag> -Root <clean checkout>`
runs the suite, the 205 saved views and three replays on the real models, reads their logs,
and writes `gate.json`; `-Equivalence <folder>` adds the comparison with recorded baselines.
It needs the display and the graphics card to itself for about 25 minutes.

## Historical shortcuts to avoid reproducing

Claude's `qa/round14.sh` through `round18.sh` are useful command provenance, not the
authoritative runner. `round18.sh` skips any set with an existing `replay.log`, runs
serially without the lane, and emits `ROUND18-END` even when a report failed.
`qa/tools/round.sh` deletes existing tagged outputs and filters command output through
pipelines. Use fresh outputs, explicit lane calls and report gates above. Do not
infer success from a shell job exit, a marker, log existence or a filtered build line.
