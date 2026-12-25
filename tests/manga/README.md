# Local manga source viewer

MangaCheck keeps its existing model-backed acceptance mode. The early
`--source-viewer` mode opens a separate source-only WPF window and starts no
OCR, translation, caption or live-session code. Use it for local reading trials
while the normal translator independently captures its window or selected area.

Build a GUI executable without changing the project's default console test mode:

```powershell
$dotnet = if (Test-Path ".tools\dotnet10\dotnet.exe") { ".\.tools\dotnet10\dotnet.exe" } else { ".\.tools\dotnet\dotnet.exe" }
& $dotnet build tests\manga\MangaCheck.csproj -c Release `
  -p:OutputType=WinExe -o artifacts\source-viewer
```

Launch it from the checkout root. The GUI executable creates no terminal window.
If only the cached .NET runtime is installed, set `DOTNET_ROOT` for its app host:

```powershell
$env:DOTNET_ROOT = if (Test-Path "$PWD/.tools/dotnet10") { "$PWD/.tools/dotnet10" } else { "$PWD/.tools/dotnet" }
Start-Process -FilePath "$PWD/artifacts/source-viewer/MangaCheck.exe" `
  -ArgumentList @("--source-viewer", "--root", "`"$PWD`"", "--pages", "`"$PWD/.cache/implement-spec/local-manga`"") `
  -WindowStyle Normal
```

For the existing private PDF development pages, replace `--pages` with
`$PWD/.cache/implement-spec/corpus/source-pages`. Both `--root` and `--pages` are
required. A relative page folder is resolved against the explicit root. Only
top-level `page-*.png` files are loaded, in ordinal filename order ignoring
case; use zero-padded page numbers. This matches the current original/PDF page
convention and excludes the PDF folder's separately named diagnostic crops. Newly added pages require reopening the viewer so the
frozen order and hashes identify one inventory.

The selectable window title begins `Local manga source viewer` and records page
number, filename and zoom. Its borderless client area contains only the page and
white unused space, with hidden scrollbars. It is not always on top. Physical
window bounds are fixed initially inside the primary working area; normal app
Start/settings controls can remain above it. At 100%, one source pixel occupies
one physical display pixel, independently of PNG DPI or display scale. The viewport
height is capped at 1200 physical pixels so a 1536-pixel page can scroll at 100%
even on a tall display.

Focus the viewer to use these controls:

| Action | Input |
| --- | --- |
| Previous / next page | Left / Right |
| Scroll and reverse | Mouse wheel, PageDown / PageUp |
| Return to top | Home |
| Zoom to 125% | + |
| Return to 100% | - or 0 |
| Save source-only evidence | S |
| Close viewer | Escape or normal taskbar controls |

Page changes return to the top-left. Scroll/reversal stays within the same
source window and capture target. Zoom updates image dimensions without changing
window bounds. Use the same frozen navigation recipe for baseline/candidate.

Each viewer launch freezes original absolute asset paths and raw SHA256 hashes
under ignored `.cache/source-viewer/<run>/manifest.json`. A changed file is
rejected on page loading; displayed pixels come from the same verified read-locked
stream. PNGs must have one frame and at most sixteen million pixels. Only the
current page is decoded for display. Private images/transcripts are not published.

S saves the actual source-only WPF viewport PNG and a JSON record with asset hash,
page order, zoom, scroll offsets, physical source bounds, display scale and PNG
hash. Use those bounds for a stable selected-area capture if required. It saves
no caption layer and cannot prove translation meaning, compositor visibility,
absence of flicker or caption placement. Exclude the export interval from timing.

The local original page control has six main balloons plus incidental station
labels. Its ignored processing/evaluation drafts require all six main captions to
remain safely local, preserving source lettering covers, actual balloon outlines
and protected artwork. Side captions are a last resort when no safe readable local
placement exists; they cannot satisfy any required-local main-balloon case. Source
annotations must come from direct source review and include incidental text
independently of successful detection/recognition. Draft rectangle extents do not
certify contour masks, complete source coverage or Thai meaning. Real PDF pages
are development inputs with unknown prior tuning exposure; newly authored unseen
pages need their own frozen inventory and exposure record before tuning.

Run the small model-free validation after building:

```powershell
& $dotnet artifacts\source-viewer\MangaCheck.dll --source-viewer-self-check
```

The check briefly opens a synthetic source window, verifies filename order,
native pixel scale despite encoded DPI, Prev/Next, scroll/reversal, 125%/100%,
source-only viewport export, frozen asset rejection and malformed required flags.
It starts no application session, OCR or model. The original MangaCheck invocation
with positional root/image arguments continues to run the existing full test.
