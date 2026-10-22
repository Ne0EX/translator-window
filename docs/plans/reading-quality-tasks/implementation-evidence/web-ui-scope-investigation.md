# Web UI inclusion: cause, rejected filters, and capture-scope options

2026-10-22. Original investigation in `dev-ui` at `9ace8fd`; no new model run.
The later optional-area prototype remains uncommitted; see the current direction
below. Read with the current product handoff and shared reading-QA guide.

## Finding

The left-edge side plates come from translated browser UI. For example,
`qa/cd-live7/out-r18/trial-05/view-04.json` maps `け1話から` to a
`readable-margin` caption at `[16,828,320,38]`, and the misrecognized ticket notice
`この問題は品物が減す(付ク)が原です。` to another at `[16,867,320,74]`.
Both sources are below the reader in the whole captured image. The same two
sources recur in views 11, 14, 16 and 18. These coordinates describe evidence,
not proposed filter thresholds.

The pipeline has no authoritative content boundary:

- `LocalWindow.StartAsync` passes the whole selected window's bounds, or the
  whole screen, to `LiveTranslationSession`. `Selected area` instead passes a
  fixed desktop rectangle.
- `ScreenCapture.GetWindowBounds` reads the DWM frame, then intersects it with
  the virtual desktop. Browser tabs, bookmarks and the website's own controls
  are inside that rectangle. A Win32 client-area crop would still include the
  website controls and would not solve this problem.
- `SpatialOcr.RecognizeComicAsync` sends the entire captured bitmap to the
  worker. `Detector.detect` and `process_image` receive pixels and language, not
  a browser/content-area identity. The detector finds lettering in the UI; manga
  recognition can turn English controls into plausible Japanese.
- `ReadablePlacement.OffPageColumns` constrains where captions grow; it is not
  a source-content classifier. `SubtitleOverlay.TryRenderThaiMargin` correctly
  retains translations which cannot fit locally, so unwanted UI translations
  can become the side plates. Removing this fallback would hide legitimate
  content without preventing UI recognition or translation.

## Why the saved filters must remain rejected

Their shared premise was: horizontal lettering separated from dense art, or
sitting on a large flat component, identifies UI. Real speech, narration, chart
labels and titles have the same characteristics.

The saved dataset contains **242 view records and 3,681 detected-region records**.
Sets overlap and include repeat captures; these are not 242 independent pages or
an annotated acceptance denominator. Counts below are all proposed removals,
including valid source text, not correct-UI-removal scores.

| Set | Views | Regions | Prototype 1 removals | Prototype 2 removals |
|---|---:|---:|---:|---:|
| balloons | 7 | 118 | 8 | 3 |
| cd-live-all | 49 | 1,251 | 613 | 299 |
| cd-live7 | 26 | 679 | 349 | 148 |
| cd-survey | 44 | 411 | 47 | 16 |
| sen-live | 32 | 242 | 38 | 6 |
| sen-survey | 34 | 201 | 51 | 11 |
| ty-live | 27 | 436 | 21 | 3 |
| ty-survey | 23 | 343 | 19 | 2 |

Verified negative controls from full source pixels:

- Prototype 1 removes the genuine `じゃあ四角と丸いのなら?` and `えーじゃあ四角?`
  speech balloons in `qa/sen-live/v04/view.png` (saved trial 5). They sit in the
  sparse lower panel, not in website controls.
- Prototype 2 removes the horizontal narration beginning `あとで出てくる` in
  `qa/ty-live/v06/view.png` (saved trial 7), at `[2049,1787,386,125]`. It is the
  bottom paragraph inside the left panel of the right-hand manga page.
- The same tameshiyo view contains genuine horizontal genealogy labels; prototype
  1 removes two of them. Protecting only vertical lettering cannot preserve this
  content.

Also inspected `qa/cd-live7/v00/view.png` and `qa/sen-survey/v37/view.png` in full.
The latter contains an illustrated promotion with manga-like dialogue and a
button. A pixel-only content rectangle cannot establish whether such an image
belongs to the requested story. A new matte/canvas heuristic would need its own
independent scope evidence; it is not an established safe replacement.

### Reproduce the census without inference

The unchanged Claude artifacts are under
`C:/Users/magic/AppData/Local/Temp/claude/D--Codingspace-translater-window/7e354b69-9d12-4f18-9bee-fc5b05e39650/scratchpad/`:
`pa_data.json`, `pa_eval.py`, `pa_eval1.txt`, `pa_eval2.py`, `pa_eval2.txt` and
`pa_drops/`. This reads the saved results; it does not rerun either filter.
Use the actual path: Codex's sandbox can redirect `$env:TEMP` elsewhere.

```powershell
$scratch = 'C:/Users/magic/AppData/Local/Temp/claude/D--Codingspace-translater-window/7e354b69-9d12-4f18-9bee-fc5b05e39650/scratchpad'
$data = Get-Content "$scratch/pa_data.json" -Raw | ConvertFrom-Json
$one = Get-Content "$scratch/pa_eval1.txt"
$two = Get-Content "$scratch/pa_eval2.txt"
$data | Group-Object set | ForEach-Object {
    $set = $_.Name
    $pattern = '^' + [regex]::Escape($set) + ' \d+ \['
    [pscustomobject]@{
        Set = $set
        Views = $_.Count
        Regions = ($_.Group | ForEach-Object { $_.regions.Count } | Measure-Object -Sum).Sum
        Prototype1Drops = @($one | Where-Object { $_ -match $pattern }).Count
        Prototype2Drops = @($two | Where-Object { $_ -match $pattern }).Count
    }
}
```

## Smallest safe options

1. **Use existing Selected area.** Drag around the manga viewport. No code change,
   automatic inference or new dependency. It excludes controls outside the chosen
   rectangle; it remains fixed on the desktop and must be selected again after
   the source window moves. It cannot exclude controls or promotions inside that
   chosen rectangle.
2. **Add an explicit area within Window mode.** Reuse the existing drag selector,
   attach its rectangle to the selected window and follow moves. This is the
   recommended small product extension if the reader accepts choosing an area.
   It changes the capture interaction, so do not silently enable a guessed crop.
3. **Automatic browser-content identification.** A separate browser/DOM or
   accessibility integration could supply a content boundary. It needs a policy
   for canvas readers, image ads, multiple pages and unsupported source apps.
   Existing bitmap capture does not supply that evidence. This is a larger scope
   than repairing the current OCR heuristics.

## Window-relative area extension: exact scope, not implemented

Existing Selected area does **not** attach to a window. `LocalWindow.SelectArea`
uses `SelectionAreaWindow`, whose `PointToScreen` coordinates are physical desktop
pixels. The selection row is hidden in Window mode. Current settings persist
language/model/style choices, but neither capture mode, selected window nor area.
No persisted capture schema needs migration for a session-local extension.

The smallest complete interaction is an optional **Select area in window…** button
and **Use whole window** reset beside Window mode. Reuse the drag operation,
validate that the rectangle lies inside the currently selected visible window,
and bind it to that window handle. Cancel leaves the old choice intact. Changing
the selected window clears the crop. Keep it in memory, as the existing area is;
do not restore a stale handle or rectangle after restart.

Implementation reach:

- `LocalWindow.cs`: selection/reset UI, area summary, validation and the capture
  bounds callback. Reuse the existing selector; there is no new drawing UI.
- `ScreenCapture.cs`: expose a raw visible window-frame rectangle separately from
  the existing desktop-clipped `GetWindowBounds`. Anchor offsets to the **raw**
  frame, then clip the resolved crop to `VirtualBounds`. Anchoring to today's
  clipped bounds would shift the crop when the window is partly offscreen.
  Preserve every existing whole-window caller's behavior.
- Keep the selected frame size and window DPI. Pure moves at the same size/DPI
  preserve the physical offset. A size or DPI change invalidates the selection
  and stops with an actionable reselection message. Proportional scaling cannot
  establish a browser's new content layout. Do not silently fall back to capturing
  the whole window. The app is already PerMonitorV2-aware.
- Minimized/hidden/unavailable windows return no bounds. A partly offscreen crop
  is intersected with the desktop; zero visible area returns no bounds. Existing
  session invalidation clears captions on unavailable bounds and changes to the
  capture rectangle. It also discards stale in-flight results through its version.
- Pass the same crop callback to `NavigationInputObserver` and
  `LiveTranslationSession`, retaining the selected window handle for input scope
  and the current window title for series resolution. Mouse controls outside the
  crop rely on the existing pixel-change fallback; keyboard scope remains the
  selected window.
- Crop before OCR by changing capture bounds. OCR regions remain capture-local;
  `SubtitleOverlay` already adds the capture origin. No offset rewriting, worker
  protocol, model, passage, caption, fixture or export schema change is required.
  Diagnostics already record `captureBounds` and the captured image.

Required checks before integration:

- Pure geometry controls for positive/negative monitor origins, window moves,
  partial/full offscreen clipping, stale selection after resize/DPI change and
  rejection of a rectangle outside the selected frame.
- Extend `tests/capture` to prove native and GDI paths capture the resolved crop
  after a move, while the existing whole-window geometry remains unchanged.
- Extend `tests/integration` with both manga text inside and UI text outside the
  chosen area; verify only intended content reaches OCR/captions, physical overlay
  alignment survives moves, and invalidation never reveals stale captions.
- Use `tests/layout-hold` for no-bounds and in-flight invalidation behavior if the
  session callback contract changes. Run the affected projects plus integrated
  `check-all`. Native capture/UI checks and real inference require their normal
  live/resource authorization; this investigation did not run them.

The extension only follows an explicitly selected rectangle. It does not identify
the story after page layout changes, browser zoom, scrolling UI into that rectangle,
or an ad rendered inside it. Those limits must be visible in the selection help.

## Current direction: automatic default, optional selection fallback

The user subsequently rejected having to select a reading area on each website.
Manual selection is a fallback, not the completed solution. The optional
window-relative area prototype is preserved uncommitted. Its app build and
`CaptureCheck --geometry-only` passed; default capture and integration execution
remain unrun because they show topmost windows and the latter uses real models.

A read-only Windows UI Automation probe inspected the existing Comet window
without changing focus, restoring it, navigating, clicking, or retrieving page
names/text. The window was minimized. A bounded ControlView walk returned 116
nodes in 173 ms: one Document, zero Image/Custom controls. Its Document bounds
were `[-31982,-31811,3826,1892]`, despite `IsOffscreen=false`. This is evidence that
window state and physical intersection must gate UIA; it does not establish which
reader-image controls an actively visible manga exposes. The sandbox hid browser
process/window handles, so this narrowly scoped probe needed external read access.

[Chromium's native UIA announcement](https://developer.chrome.com/blog/windows-uia-support-update)
states that native support is enabled by default from Chromium 138.
[Microsoft's Image control contract](https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-supportimagecontroltype)
defines image bounds and explains differences between control/content views;
decorative or background images are not guaranteed as usable image nodes.
Neither source promises that every canvas reader exposes a story boundary.

The next viable automatic design should use the active Document to exclude
browser chrome, then preserve all qualifying source-image rectangles rather than
guessing the largest image is the story. A single rectangle enclosing multiple
images also encloses the UI between them, so image-based scope would require a
region mask. Promotions may remain, but choosing a large promotion must never
exclude the actual manga. Missing/ambiguous image metadata must preserve source
coverage through a Document or whole-window fallback, with optional explicit area
selection. This is a design to validate, not a safe implemented classifier.

Keep UIA work off the capture/UI thread under one bounded owner; do not create
unbounded abandoned queries after timeouts. Bind snapshots to the selected window
and physical frame and invalidate them on navigation/layout changes. A stale crop
must not hide newly visible source. Before implementing image-based scope, obtain
a visible, read-only metadata snapshot covering real page images, canvas readers,
multiple pages and promotion/thumbnail controls. The current minimized browser
cannot supply that qualification without changing its state.

Status: cause, negative controls and geometry fallback verified; automatic content
scope remains unqualified. No OCR/model/GPU jobs, holdouts, browser interaction or
actual app launch/close occurred. The UIA probe read geometry only.

## Implemented offline: UIA reading scope (not live-qualified)

`ReadingScope.cs` adds `IReadingScopeProvider`, used by Window mode only. Per OCR
scan, `UiaReadingScope` reads the selected window once, concurrently with OCR: one
cached UIA request filtered to Document/Image nodes, 4,000-node cap, 400 ms budget,
at most one read in flight. `ReadingScope.Resolve` picks the outermost visible
Document mostly inside the capture. It returns all its images with a 200 px minimum
side, clipped to the viewport, when any is page-sized (40% of viewport width or
height). Otherwise, or after a truncated read, it returns the Document. With no
Document, a timeout or an error, it returns nothing, so the whole capture is used.
`LiveTranslationSession` drops regions with under a third of their area in the scope
from progressive and final OCR, before translation or captions. A passage stays
whole if any member is inside.

`tests/reading-scope` (a `check-all` step) uses recorded-style trees and hand-labelled
regions from cd-live7 v00/v04/v11. The image mask reduces false regions
13→0, 15→0 and 14→0, and the Document fallback 13→8, 15→10 and 14→9, with no manga
region lost. Across all 26 saved s18 views, 365 regions outside the spread fall to
0 under the image mask and 243 under the Document fallback, with no spread region
lost. Those labels are geometric, not hand-reviewed. `layout-hold` proves that
filtering happens before translation and captions on both OCR paths.

Open, live only: whether Comet/Chromium exposes comic-days pages as Image nodes, or as a
canvas or nothing. Also open: the filtered-cache tree shape, physical-pixel bounds
and the read time on a real page. A canvas story beside a page-sized promotion image
would be dropped; only a live tree can show whether that happens.
