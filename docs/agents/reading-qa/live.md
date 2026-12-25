# Live recording, timing and video

Read the [workflow and setup](README.md) first. This branch takes focus, drives an
existing source window, launches a new app and uses the GPU. Check current live-run
authorization before executing it. Re-judging existing evidence needs no live run.

## Preflight and evidence preservation

Use a fresh **absolute** recording directory. Verify the intended source window,
chapter URL, capture dimensions, display scaling, language/model/comic settings and
app build. The driver selects Window capture and overwrite but does not set every
other option. Stop conflicting jobs through their owning harness; never kill unrelated
user processes. `ffmpeg` and `ffprobe` must be on PATH.

`live-qa.ps1` clears all top-level files in `<AppRoot>/.cache/live-qa` before its run.
Preserve previous exports before allowing that cleanup:

```powershell
$record = Join-Path $evidence 'recording'
New-Item -ItemType Directory -Path $record -ErrorAction Stop | Out-Null
$exports = Join-Path $product '.cache/live-qa'
if (Test-Path $exports) {
    $previous = Join-Path $record 'previous-exports'
    New-Item -ItemType Directory -Path $previous -ErrorAction Stop | Out-Null
    Get-ChildItem -LiteralPath $exports -File | Copy-Item -Destination $previous
}
& $dotnet build src/Tsuzuki/Tsuzuki.csproj -c Release -p:Qa=true
if ($LASTEXITCODE -ne 0) { throw 'App build failed' }
```

The driver launches this build from `bin/qa/Release`. Only the QA build can save pixels
or text, and it stays on this computer. A check-suite
`OutRoot` app is not automatically selected. Settings in
`%LOCALAPPDATA%/TsuzukiLocal/settings.json` are backed up/restored by the driver;
concurrent live runs would collide. The `-Evidence` parameter only changes driver
polling/cleanup; the app still exports to its hardcoded `.cache/live-qa`, so do not
use it as an arbitrary output redirect.

## Record a chapter

Example for the existing comic-days chapter (verify the requested chapter first):

```powershell
& powershell -NoProfile -ExecutionPolicy Bypass -File tests/gpu-lane.ps1 powershell -NoProfile -ExecutionPolicy Bypass -File tests/record-read.ps1 -Out $record -Window 'コミックDAYS - Comet' -Flow 'goto:https://comic-days.com/episode/12207421983488249751,wait:10,flow:26:left'
```

For a scrolling source, the historical senmanga recipe is
`-Window 'Sen Manga - Comet' -Flow 'flow:40:7'`. For paged sources, `left` turns the
page; positive numeric values scroll that many wheel notches. Tameshiyo used
`小学館 - Comet` and left turns. Window titles, counts and URLs are run inputs,
not permanent chapter definitions.

The flow waits up to 75 seconds on the first screen and 40 seconds thereafter for a
new JSON export with `phase: complete` or `phase: verified-partial`, holds
one second, then navigates when another requested view remains. A `restored` export does
not advance it. Two consecutive misses end the flow without an exception. The final
requested view remains visible without an extra navigation key or wheel event.
Count accepted unique views and check chapter end; requesting 26 steps does not
prove that 26 pages were translated.

The offline regression checks are `tests/live-tail-check.ps1` and
`python tests/composite-video-check.py`; they stub navigation and video rendering.
`tests/window-contract-check.ps1` runs the driver's set-up, start, status and stop steps
against the real settings window over stand-in workers, so a renamed control fails there
and not in a live read.

`record-read.ps1` accepts only `Out`, `Window`, `Flow` and `Mode` (`Fast`, `Best quality` or `Custom`, selected in the settings window before Start; omit it to keep the saved mode). It records the desktop to
`screen.mkv`, writes `ffmpeg.log`, and runs the driver into `recording/run/`. It asks
for 30 fps; measure actual output rather than assuming that rate was sustained.
The wrapper does not reliably propagate every driver/recorder failure. Inspect
`driver.log`, exports and `ffmpeg.log` before calling the recording complete.

For a specific baseline or stationary/navigation trial without recording, use the
driver directly; these options are not forwarded by `record-read.ps1`:

Verify the candidate's runtime root before launch. `-AppRoot` selects the executable
and driver export folder, but `LocalWindow.FindRoot()` walks upward from the binary
and then the working directory, looking for both `local-model/worker.py` and `.venv`.
The existing `baseline-check` worktree lacked `.venv` at this audit and would resolve
to the main checkout, loading its workers and exporting where the driver is not
polling. Resolve that mismatch before using it as a baseline; `-AppRoot` alone is
insufficient. Check the intended root's files and the actual binary's ancestor path.
The baseline needs its own QA build. A checkout from before the QA property has none, so
the driver refuses it.

```powershell
& powershell -NoProfile -ExecutionPolicy Bypass -File tests/gpu-lane.ps1 powershell -NoProfile -ExecutionPolicy Bypass -File tests/live-qa.ps1 -Window $sourceWindow -Out $liveOut -AppRoot $candidateRoot -Steps 'wait:25,pgdn,wait:12,pgup,wait:12' -Stationary 300
```

Set those three path/window variables first, preserve that AppRoot's evidence as
above, and use the authorized trial's actual navigation sequence. On completion the
driver copies evidence, closes the app it launched and restores settings/hidden
windows. The source browser stays open. Inspect cleanup after interruption.

## Evidence and timings

`run/` should retain `driver.log`, resource `metrics.csv` when sampling works,
flicker traces, and matching export stems:

| Artifact | What it establishes |
|---|---|
| `.source.png` | Captured source pixels |
| `.rendered.png` | Exported rendered result over the capture |
| `.layer.png` | Caption layer positioned on the virtual desktop |
| `.json` | Phase, capture/virtual-screen bounds, source identity, build identity, regions and captions |
| `driver.log` and traces | Requested actions and recorded pipeline events |
| `metrics.csv` | Sampled resources, subject to sampler availability and attribution limits |

Verify matching source, accepted phase and build before judging a frame. An exported
render is not proof that the desktop compositor displayed it correctly.

```powershell
$run = Join-Path $record 'run'
& $python tests/live-metrics.py $run
# Set this from the source image, in capture-local pixels.
$captureCrop = '960,180,1920,1908'
& $python tests/read-scorecard.py frames $run $captureCrop
```

The sample crop was used on the historical 3840×2160 maximized setup. Measure it for
this run; it is not a resolution-independent constant. Frame extraction writes
`judge/NN.png` (source | rendered) and `manifest.json`. It selects the first export
with `phase: complete` in a navigation interval, falling back to the first
`verified-partial` only when no complete source/render pair exists. The manifest
records the selected `phase`; restored and unknown phases are never selected.
Adjacent near-duplicates are marked `duplicate`; missing exports are `no-export`.
Intervals with exports but no usable final pair are `no-final-export`.
Keep partial and missing coverage visible when grading.

`first_caption_s` is the first progressive/complete render after the action;
`all_shown_s` is the first such event where nonzero region and translated counts
match; `complete_s` is the completion event. They measure pipeline events, not correct
translation or visible presentation. The scorecard reports the first judged interval
separately and subsequent judged-interval medians with their timing sample counts.
These labels do not establish model cold/warm state. Account for goto/startup/final-scroll
intervals and report missing coverage instead of silently dropping it.

The scorecard lists scored, unscored, duplicate, missing and selected-phase counts.
Timings include judgeable intervals even when their quality scores are absent;
quality means use only scored intervals. If screen 00 is missing, the first judged
interval keeps its actual ID and is excluded from subsequent-interval medians.

The timing helpers use time-of-day and the timezone offset at analysis time.
Cross-midnight runs or changed timezone/DST need timestamp verification. Resource
sampling depends on CIM and `nvidia-smi`; missing data is unknown, not zero. GPU
samples are device-wide and OCR/translator RAM can include other matching workers.
`live-metrics.py` can fail when GPU samples are absent; preserve raw evidence and
report the unmeasured fields instead of fabricating a summary.

## Composite and inspect the video

```powershell
# Measure separately: this crop is in desktop-recording coordinates.
$desktopCrop = '960,180,1920,1908'
& $python tests/composite-video.py $record $desktopCrop
if ($LASTEXITCODE -ne 0) { throw 'Video composition failed' }
& ffprobe -v error -show_entries format=duration:stream=codec_name,width,height,r_frame_rate -of json "$record/video.mp4"
```

The overlay is excluded from ordinary screen capture. The compositor helper overlays
exported `.layer.png` images on `screen.mkv` from their export timestamps until the
next **flow scroll**, holding the final exported layer until the recording ends even
when an older driver log contains an extra final scroll, then writes `video.mp4` at width 1080. Its default crop is the
whole recording. Capture-local and desktop crops may differ when the window is moved
or when multiple displays are involved.

For a progressive-video run, create a persistent `progress-request` alongside
`request` in the app's `.cache/live-qa` directory after the driver's startup cleanup.
Remove it to stop progressive exports. It writes settled layer PNGs and
`progress-layers.jsonl` for progressive, complete and restored renders; ordinary
`request` snapshot exports remain unchanged. The flag also enables the flicker
trace without its usual event cap, retaining suspension and clear events throughout
the run. Preserve the log, PNGs and trace with the recording. This extra rasterization
can increase measured latency, so keep these
runs separate from latency QA.

When `progress-layers.jsonl` exists, the compositor orders layers by their logged
UTC times and stops each at the next render, suspension, clear or driver scroll.
It crossfades complete screen-plus-layer images so retained translucent captions
keep their opacity, and labels the video "reveal timing from app log; fade
reconstructed". The reconstruction omits stagger and text scale. Without the log,
the existing snapshot-only composition is retained. FFmpeg must support
`-/filter_complex` for the graph file used by long progressive recordings.

The helper includes every layer file, including `phase: restored` records. Audit
those intervals separately: the Senmanga October 22 tail displays a restored layer
over footer content, which is not a newly accepted translation. A captioned final
video frame alone cannot establish complete capture coverage.

Inspect the start, a translated view, a navigation transition and the end. Check
alignment, captions, legibility, duration and missing sections. Ordinary key actions
are not used by this helper to hide layers; multiple layers may overlap until the
next flow scroll. Label this as a **reconstructed live-read video**. It does not prove
flicker, compositor visibility or precise on-screen caption lifetime; T17 requires
direct observation or suitable capture for those claims.

Finish grading/reporting using [review.md](review.md). Deliver a local clickable link
or the current harness's supported file attachment (Claude used `SendUserFile`).
Retain the source evidence even if a smaller phone video is generated. Do not depend
on a Claude-only delivery tool being available to another agent.
