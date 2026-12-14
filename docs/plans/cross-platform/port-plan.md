# Port plan: Tsuzuki on macOS and Linux

## 1. Summary

Keep the C# engine. Retarget it to .NET 10 and split out a portable `Tsuzuki.Core` that owns Thai line breaking and a HarfBuzz and Skia caption renderer with bundled fonts. Put Avalonia 12 on top for ordinary windows.
Capture and the caption overlay go into small native helper processes on macOS (Swift, ScreenCaptureKit, `NSPanel`) and Linux (portal and PipeWire, X11, layer-shell). Windows keeps its in-process DXGI and Win32 code.
Both framework arms ranked this route first on their own (w4a, w4b). Both platform reports put capture and the overlay in a native helper (w2, w3).
The units w4a estimated add up to about 13 weeks for one or two developers (GUESS, w4a). Transport, provisioning, packaging and the platform spikes have no estimate.
Start with the .NET 10 retarget (U0) and the one-week Thai parity spike (U1). Run the macOS and Linux overlay spikes (U2) on real machines in parallel. Labels name the evidence class and the source report, as section 11 explains.
The owner decides these points (section 10):
- confirm the framework pick once U1 reports
- accept one change to Windows captions, then a blind regrade
- ship Apple Silicon on macOS 15 or later first, Developer ID only
- give GNOME on Wayland a mirrored reader window instead of an overlay, and ship Linux as AppImage and deb

## 2. Where the code stands today

Every fact in this section is MEASURED. w1 read the compiled app at commit `f3dc48d`, the base of this branch. "synthesis" marks a line the synthesis worker reopened in this worktree. Paths are under `src/Translumo/Local/` unless shown. The third column is the replacement this plan picks. Sections 4 to 7 argue it.

- The app compiles only `Local/**`, `App.xaml.cs` and `SelectionAreaWindow.xaml.cs`, which is 23,862 raw lines in 39 files. The six sibling projects under `src/` are never built (MEASURED, w1).
- `src/Translumo/Translumo.csproj:7-11` sets `net8.0-windows10.0.19041.0`, `UseWPF`, `UseWindowsForms` and `win-x64` (MEASURED, w2, w3, synthesis).
- All 12 check projects target the same Windows framework. That is 11 under `tests/` plus `local-model/check/BridgeCheck.csproj` (MEASURED, w1, synthesis). At `f3dc48d`, CI ran only on `windows-latest` (MEASURED, synthesis, `.github/workflows/PR.check.yml:13`).

| Coupling | Where (MEASURED) | Replacement |
|---|---|---|
| Screen capture through DXGI Desktop Duplication COM vtable calls, FP16 scRGB, GDI fallback | `DesktopDuplicationCapture.cs` (734 lines), `ScreenCapture.cs:174` (w1) | ScreenCaptureKit in the macOS helper. Portal ScreenCast, XComposite and XShm in the Linux helper |
| Window list and bounds through `EnumWindows`, `DwmGetWindowAttribute`, `GetWindowRect`. Titles feed the series guess | `ScreenCapture.cs:128-165`, `LocalWindow.cs:248,313` (w3, synthesis) | `SCShareableContent` or the system picker on macOS. Portal picker on Wayland, which returns no title |
| Capture exclusion, fail closed. `SetWindowDisplayAffinity(0x11)`, and the overlay throws if it does not stick | `SubtitleOverlay.cs:6294-6297`, `ScreenCapture.cs:190`, `LocalWindow.cs:139-142` (w1, synthesis) | Exclusion in our own `SCContentFilter` on macOS. A capability (structural, flag or none) on Linux |
| One layered WPF window over the whole virtual desktop at `HWND_TOPMOST`, with `WS_EX_TRANSPARENT`, `TOOLWINDOW`, `NOACTIVATE` and an `HTTRANSPARENT` hook | `SubtitleOverlay.cs:369-391,6239-6298` (w1) | Avalonia window with the same Win32 flags on Windows. `NSPanel` per display on macOS. Layer-shell or X11 window on Linux |
| Area selection in a full-screen translucent WPF window | `src/Translumo/SelectionAreaWindow.xaml.cs`, caller `LocalWindow.cs:258-270` (w1) | Avalonia window on Windows and X11. On Wayland, the user draws on our copy of a monitor frame |
| Navigation input through a Raw Input sink. Pixel comparison is already the fallback | `NavigationInputObserver.cs` (351 lines), fallback comment at `:112` (w1, synthesis) | Optional `CGEventTap` on macOS, XInput2 on X11, pixel comparison only on Wayland |
| Reading scope as one cached UI Automation subtree read, 400 ms budget | `ReadingScope.cs:107-173`. `ScopeNode`, `Resolve` and `Keep` at `:1-106` are neutral (w1) | AX on macOS, AT-SPI on Linux. Keep the whole capture on failure, as `:136-139` already does |
| Windows OCR and Tesseract for non-manga text. The Tesseract 5.2.0 package ships Windows natives only | `SpatialOcr.cs:1159-1258`, `src/Translumo/Translumo.csproj:29` (w1, synthesis) | Behind an interface. Left out of the first macOS and Linux builds |
| Thai word breaking through `icu.dll` (declared twice), Uniscribe `usp10.dll` and WinRT `WordsSegmenter("th")`, beside the portable LATTE model | `SubtitleOverlay.cs:4911-5075,6313-6323`, `InlineEmphasis.cs:198-208` (w1, synthesis) | App-local pinned ICU, LATTE and `src/Translumo/Resources/Thai/words_th.txt` in Core on every OS |
| Text measurement through 17 `FormattedText` constructions, 12 `TextBlock.Measure` sites and a `TextPointer` read-back of WPF's own wraps | `SubtitleOverlay.cs`, `ThaiFaceMatcher.cs`, `DisplayLettering.cs`. `RenderCoreAttempt` is 2,236 lines at `SubtitleOverlay.cs:1902-4137` (w1) | A text layout service in Core that takes a spec and returns lines, on HarfBuzzSharp |
| Windows system faces Leelawadee UI, Tahoma, Microsoft Sans Serif, Angsana New and Cordia New. Bundled face vectors were measured through WPF | `ThaiTypefaces.cs:17-27`, `src/Translumo/Resources/Fonts/Thai/manifest.json:7` (w1, w4b, synthesis) | One bundled body face on every OS. Re-measure the 21 face vectors |
| `System.Drawing.Common` `Bitmap` (139 hits in 8 files) and WPF `BitmapSource` (116 hits in 5 files) | `LiveTranslationSession.cs`, `SpatialOcr.cs`, `TextRegion.cs`, `InpaintedArt.cs`, `OwnershipMask.cs` (w1) | A neutral BGRA buffer or `SKBitmap` in Core |
| Child lifetime through a kernel32 job object that kills on close | `ChildProcessJob.cs`, callers `LocalTranslator.cs:296`, `SpatialOcr.cs:513` (w1) | A guard in each worker that exits on stdin EOF, plus `PR_SET_PDEATHSIG` on Linux (section 8, U6) |
| OCR frame transport through the named map `Local\TranslumoOcr-<guid>` on both sides | `SpatialOcr.cs:656-657`, `local-ocr/worker.py:30,963` (w1, w3, synthesis) | A file-backed shared map whose path travels in the JSON request |
| Paths `.venv\Scripts\python.exe`, `llama-server.exe` and the Windows venv `Lib/site-packages` | `LocalWindow.cs:108`, `LocalTranslator.Canonical.cs:83-85`, `local-model/worker.py:35` (w1, synthesis) | Per-OS path rules in Core and the provisioner |
| `nvidia-smi` picks the first-run mode. CUDA and CPU are the only devices, with 0 hits for CoreML, MPS, Metal or Vulkan | `LocalWindowSettings.cs:44-62`, `local-ocr/worker.py:626-639`, `local-ocr/inpainter.py:127` (w1, w5) | `llama-server --list-devices` plus per-OS probes. Provider choice per hardware class (section 7) |
| PowerShell-only provisioning with a Windows CUDA 12.4 llama.cpp zip at b11146, a `win_amd64` llama-cpp-python wheel and `torch==2.6.0+cu126` | `local-model/provision_native.py:20-48`, `local-model/setup.ps1`, `local-ocr/setup.ps1:7-21` (w1, w5, synthesis) | One Python provisioner with per-OS asset tables and SHA-256 pins |
| Code-built WPF control window | `LocalWindow.cs` (451 lines), `src/Translumo/App.xaml.cs` (w1) | Avalonia 12 window |

w1 sorted the 22,000 compiled code lines by member. 2,021 lines (9%) are portable as they stand, 11,021 (50%) need mechanical moves and type shims, 6,446 (29%) need a text and visual-tree rework, and 2,512 (11%) are Windows API (MEASURED, w1). A Roslyn probe compiled 19 of these files against plain .NET with a 60-line WPF value-type shim. It left 10 real edges into WPF code, all through `ThaiWords`, `ThaiSyllables`, `ThaiFonts` and `ThaiFaceMatcher` (MEASURED, w1). The Python workers hold 6,264 product lines, and about 315 of them are Windows-bound (MEASURED, w1).

## 3. The framework decision

Two workers scored the same six-target brief on eight criteria with different models. The brief included Android, iPhone and iPad. Every score is a judgment built on labeled evidence (GUESS, w4a, w4b). w4a counts reuse, identical Thai text and team cost twice. w4b counts identical text and team cost twice. The last two columns drop the mobile-maturity criterion, because mobile is out of scope here. The synthesis did that arithmetic on the arms' scores (GUESS).

| Option | w4a weighted /55 (rank) | w4b weighted /50 (rank) | w4a without mobile | w4b without mobile |
|---|---|---|---|---|
| A: C# core, Avalonia 12, owned Skia renderer | 42 (1) | 41 (1) | 39 | 38 |
| F1: C# NativeAOT core, native shells per OS | 41 (2) | 36 (3, tied) | 36 | 31 |
| A2: Avalonia on desktop, MAUI on mobile | 40 (3) | 36 (3, tied) | 37 | 32 |
| F2: Rust or C++ core, native shells | 36 (4) | 33 (5) | 31 | 28 |
| B2: Uno Platform 7 | 34 (5) | 37 (2) | 31 | 33 |
| E: Kotlin Multiplatform and Compose | 32 (6) | 25 (10) | 28 | 21 |
| D: Flutter | 31 (7, tied) | 31 (6) | 26 | 26 |
| H: WPF on Windows, separate Skia app elsewhere | 31 (7, tied) | not scored | 28 | none |
| B1: MAUI everywhere | 30 (9) | 30 (7) | 27 | 26 |
| G: Electron, desktop only | 27 (10) | 28 (8) | 26 | 27 |
| C: Rust core and Tauri 2 | 25 (11) | 27 (9) | 23 | 24 |

The arms agree on these points:
- A ranks first in both. It stays first in both when the mobile criterion is removed.
- Keep C# and rule out rewrites (C, D, E, F2), which throw away 23,677 engine lines and about 24,000 check lines. The repo's own Rust trial found Rust only 0.2 to 1.9 ms faster at p50, under its 20% gate (MEASURED, w4a, w4b, `docs/plans/rust-performance-feasibility.md`).
- Measure captions with HarfBuzz and bundled fonts, so every OS sees the same shaper and font bytes.
- GNOME on Wayland has no layer-shell, so no toolkit gives an overlay there (SOURCED, w4a, w4b).
- Start with a one-week Thai parity spike and keep the Python workers on desktop.

The arms differ on these points:
- Runner-up. w4a puts native shells (F1) one point behind A and ahead when unweighted. w4b puts Uno 7 (B2) second and marks F1 down for five UI codebases in four languages.
- Who paints captions. w4a has Core paint with SkiaSharp and warns that Avalonia `TextBlock` captions would score 3 on identical Thai (GUESS, w4a). w4b lets Avalonia render captions and checks pixel hashes with Avalonia.Headless.
- Line breaker. w4a pins ICU data plus LATTE plus `words_th.txt`. w4b enumerates candidates with LATTE and names only "a bundled line breaker".
- Order. w4a ports the renderer before it removes WPF from the pipeline. w4b extracts Core first.
- macOS overlay. Both arms describe an Avalonia or `NSWindow` overlay (GUESS, w4a, w4b). w2 contradicts both (section 5).

Pick A. Agreement between the arms is the strong signal in this race, and A wins under both weightings. Where the arms differ, take w4a's version. Core paints captions with SkiaSharp, and every overlay host only shows a raster. That version also matches w2 and w3, which both want .NET to draw a bitmap that a native helper displays.

This evidence would change the pick:
- U1 shows that HarfBuzz cannot reach the graded WPF breaks and widths, and a regrade would cost more than about 4 weeks (GUESS, w4a), or the graders prefer WPF (w4b). Then keep WPF on Windows and accept two renderers (H), or move macOS and Linux to a lower tier.
- The Avalonia overlay host on Windows needs more than about 300 lines of native code and still misbehaves (GUESS, w4a). Then use native shells over the same Core (F1).
- Avalonia's license or support gets worse. Then Uno (B2) is the nearest C# fallback (GUESS, w4b).
- The product drops Linux. Then MAUI (B1) becomes competitive (GUESS, w4b).
- The owner requires an in-place overlay on GNOME Wayland. No option meets it, and only a GNOME Shell extension spike could (SOURCED, w3, w4a).

## 4. Target architecture

```
Windows  Tsuzuki app: Avalonia shell + Core + DXGI capture + Win32 overlay flags, one process
macOS    Tsuzuki.app: Avalonia shell + Core  <->  Swift accessory helper (ScreenCaptureKit, NSPanel per display)
Linux    Tsuzuki: Avalonia shell + Core      <->  native helper (portal + PipeWire, X11, layer-shell)
All      Core  <->  Python OCR worker,  Core  <->  Python translator front end  <->  llama-server child
IPC      JSON lines on stdin and stdout. Frames and caption rasters in shared memory
```

| Seam | Owns | Existing code that moves in (MEASURED, w1) | Implementations |
|---|---|---|---|
| Portable core, `Tsuzuki.Core` (net10.0, name from w4a) | Session pipeline, placement, covers, style evidence, replay, worker clients | `SubtitleLayout`, `ThaiPassageDistribution`, `SourceCover`, `SourceStyleEvidence`, `SourceStyleMeasurements`, `ReadablePlacement`, `LetteringEraser`, `TextRegion`, `OwnershipMask`, `InpaintedArt`, `LocalTranslator`, the non-UI members of `LiveTranslationSession` and `SpatialOcr`, `ReadingScope.Resolve` and `Keep` | One build for every OS. No `System.Windows`, `System.Drawing.Common` or `Windows.*` |
| Caption renderer and text measurement, inside Core | Thai segmentation, shaping, line layout, glyph ink bounds, painting to a raster, live evidence images | `ThaiWords`, `ThaiSyllables`, `LineBreakPenalty`, `ThaiWordSegmenter`, `ThaiFonts`, `ThaiTypefaces`, `ThaiFaceMatcher`, `CaptionStyle`, `CaptionPaint`, `DisplayLettering`, `InlineEmphasis`, the layout members of `SubtitleOverlay`, `LiveTranslationSession.TryWriteLiveEvidence` (`:910-1079`) | HarfBuzzSharp, SkiaSharp, app-local ICU, LATTE and bundled fonts. Same bytes on every OS |
| Capture adapter, `IFrameSource` (w3, w4a) | BGRA frames with their geometry, and a `CaptureExclusion` capability of structural, flag or none (w3) | `DesktopDuplicationCapture`, `ScreenCapture` | In process on Windows. In the helper on macOS and Linux |
| Overlay adapter, `IOverlayHost` and `IPlacementSpace` (w3) | Showing Core's raster, click-through, topmost, tracking the target, and the placement origin | `SubtitleOverlay.PrepareWindow` and `ConfigureNativeWindow` (`:6257-6298`), `NativePosition.Place` (`LocalWindow.cs:441-450`) | Avalonia window with Win32 flags. `NSPanel` per display. Layer-shell or X11 window, or the mirrored reader window |
| Navigation and scope, `INavigationSignal` and `IScopeProvider` (w3) | Page-turn hints and the document rectangle | `NavigationInputObserver`, `UiaReadingScope` | Raw Input and UIA. `CGEventTap` and AX. XInput2 and AT-SPI. Pixel comparison as the floor everywhere |
| Worker transport | JSON requests and replies, shared-memory frames, child lifetime | `SpatialOcr.cs:656-700`, `ChildProcessJob`, `local-ocr/worker.py:30,957-964` | One protocol on every OS. The map name becomes a file path |
| Model provisioning | Per-OS asset tables, hash pins, requirement locks, GPU probe, first-run mode | `local-model/provision_native.py`, `local-model/setup.ps1`, `local-ocr/setup.ps1`, `scripts/setup-ocr.ps1`, `LocalWindowSettings.ProbeGpuMiB` | One Python provisioner. Data under the per-user app data folder |
| UI shell, Avalonia 12 | Control window, area selection, mirrored reader window | `LocalWindow`, `SelectionAreaWindow` | Same code on all three OSes |

These rules hold the seams in place:
- Core names no platform type. A Linux CI job that builds Core catches any slip.
- The overlay host never lays out text. It receives a raster and a position.
- Everything that changes caption pixels lives in Core, so one golden set covers every OS.
- Windows stays in process, because its capture and overlay code exists and its checks are in the Windows CI job today (MEASURED, w1, w7).

macOS needs a separate process because the overlay must run under an accessory activation policy to float above full-screen apps, and that policy clashes with a regular app that has a Dock icon (SOURCED, w2). Linux needs one because w3 found no .NET binding for PipeWire and no layer-shell in Avalonia (GUESS, w3). A 3840x2160 BGRA frame is about 33 MB, so frames and rasters cross in shared memory (GUESS, w2).

Mobile is out of scope, but the seams keep it open. iOS offers no way to draw over another app (SOURCED, w6). Android passes touches through an overlay only at alpha 0.8 or less (SOURCED, w4a, w4b, w6). An iOS app cannot ship helper executables outside `Frameworks/` (SOURCED, w4b). So Core reaches the models through ports, and the mirrored reader window is a first-class view.

## 5. macOS

### Capture
- ScreenCaptureKit is the only usable capture API. `CGWindowListCreateImage` returns a gray image from macOS 27 beta 4 (SOURCED, w2).
- Use `SCStream` for live reading and `SCScreenshotManager` (macOS 14 and later) for one-shot page grabs (SOURCED, w2).
- Window mode uses `SCContentFilter(desktopIndependentWindow:)`. It probably leaves our overlay out by construction, but sheets and popovers need a test (GUESS, w2).
- The Windows exact-pixel gate for FP16 scRGB must be proven again under macOS color management (GUESS, w2).

### Overlay
- No public API hides a window from capture. ScreenCaptureKit still captures `NSWindow.sharingType = .none` on 15.4 and later (SOURCED, w2, w4b).
- The helper excludes its own windows in its `SCContentFilter`. The fail-closed rule moves there. The helper checks that every overlay window ID is in the exclusion list before the first capture (w2).
- To sit above full-screen apps, the overlay must be a non-activating `NSPanel` at `.screenSaver` level in an accessory app (SOURCED, w2, Apple DTS reply of May 2026).
- Use one panel per display. With "Displays have separate Spaces" turned on, a window cannot span displays (SOURCED, w2). AppKit and Quartz use different origins, so a Y flip is likely (GUESS, w2).
- The clip hole for the control window (`SubtitleOverlay.cs:6239-6255`) becomes a z-order rule with the controls above the overlay (w2).

### Permissions
- Screen Recording needs TCC consent and `NSScreenCaptureUsageDescription` (SOURCED, w2).
- Sequoia asks again about programmatic capture with an "Allow for one month" alert. `SCContentSharingPicker` avoids the alert and needs no Screen Recording grant, but it cannot pick an arbitrary rectangle (SOURCED, w2).
- The picker is the default for window and display targets. Area mode needs programmatic capture, so it is an opt-in with the monthly alert explained (w2).
- Accessibility (reading scope) and Input Monitoring (a listen-only event tap) are optional. The product works without both (GUESS, w2).
- A child process inherits the grants of the responsible app. An app started from Terminal makes Terminal responsible (SOURCED, w2). One forum report says a Python child did not inherit (GUESS, w2). U2 tests this.

### Models
- llama.cpp b11146, the pinned build, ships a macOS arm64 asset with Metal embedded (SOURCED, w2).
- The `--load-mode none` flag works around a Windows mmap problem in b11146 (MEASURED, synthesis, `local-model/native_server.py:53-55`). It may be wrong on unified memory (GUESS, w2).
- ONNX Runtime 1.32.0 publishes macOS wheels for arm64 on macOS 14 and later only (SOURCED, w2).
- Intel Macs lose three things. ONNX Runtime drops x86_64 from 1.24.1, PyTorch has no x86_64 macOS wheel after 2.2.0 while the repo pins 2.6.0, and llama.cpp's x64 build has Metal off (SOURCED, w2). Section 7 gives the reading mode per Mac.

### Signing and distribution
- Ship direct with Developer ID, the hardened runtime, `notarytool` and `stapler` (SOURCED, w2).
- Python wheels carry their own `.so` and `.dylib` files. Re-sign them, or add `disable-library-validation`, which triggers extra Gatekeeper checks (SOURCED, w2). llama.cpp ships its macOS build as an unsigned `.tar.gz` (SOURCED, w2).
- The Mac App Store is out. The sandbox blocks the Accessibility API, and guidelines 2.4.5(iv) and 2.5.2 bar downloads that add features (SOURCED, w2).
- Models download on first run into `~/Library/Application Support`, roughly 2.5 to 3 GB (GUESS, w2).

### What the first macOS build does
It runs on Apple Silicon with macOS 15 or later. .NET 10 supports macOS 15, 26 and 27 (SOURCED, w2). The macOS 15 floor itself is untested (GUESS, w2). It captures a window or display chosen in the system picker and shows the overlay over windowed and full-screen browsers, if U2 passes. It reads manga through the existing Python workers, translates on Metal, starts in Fast mode and ships as a notarized DMG. It does not run on Intel Macs, offer area mode without the monthly alert, read the document area through AX, or watch input through an event tap. It keeps the whole capture and uses pixel comparison instead. It also leaves out the non-manga OCR fallback, Best mode before the U2 memory run, and a Mac App Store build.

## 6. Linux

### Sessions and desktops
GNOME removed its Xorg session starting with GNOME 49 and keeps XWayland (SOURCED, w3). KDE made Plasma 6.8 Wayland-only and supports its X11 session into early 2027 (SOURCED, w3). A new Ubuntu, Fedora or KDE install in December 2026 runs Wayland (GUESS, w3). X11 remains on Xfce, Cinnamon, MATE, i3 and LTS releases (GUESS, w3).

| Session | Tracking overlay | Capture that leaves the overlay out | Global input | Fallback |
|---|---|---|---|---|
| X11 with a compositing manager | Full. Override-redirect or `_NET_WM_STATE_ABOVE`, with an empty ShapeInput region (SOURCED, w3) | XComposite window capture, excluded by construction (SOURCED, w3) | XInput2 raw events (SOURCED, w3) | None needed |
| GNOME 50 and 51 on Wayland | None. No layer-shell, no stack control, no client geometry (SOURCED, w3) | Portal window source | None | Mirrored reader window |
| KDE Plasma 6.7 and 6.8 on Wayland | Layer-shell per output. Geometry from a KWin script the user installs (SOURCED, w3) | Portal window source | None | Mirrored reader window |
| sway 1.11 | Layer-shell, with `get_tree` and window events (SOURCED, w3) | Portal window source, xdpw 0.8.0 or later (SOURCED, w3) | None | Mirrored reader window |
| Hyprland, river, labwc, COSMIC | Layer-shell. Only Hyprland's IPC sockets are confirmed (SOURCED and GUESS, w3) | ext toplevel capture source (SOURCED, w3) | None | Mirrored reader window |
| niri 26.04 | Layer-shell. Geometry IPC unverified (GUESS, w3) | Portal window source | None | Mirrored reader window |

The mirrored reader window is an ordinary window that shows the live window capture with the lettering inpainted and Thai captions drawn in. It reuses the existing overwrite style (MEASURED, w3, `LocalWindow.cs:322`). It works on every compositor, but the user reads in our window instead of the browser (w3).

### Capture and coordinates
- Portal ScreenCast offers monitor, window and virtual sources only. Window streams carry no position (SOURCED, w3).
- Capture a window source whenever possible. Area mode captures a monitor, lets the user draw on our copy and crops in the app (w3).
- Request `persist_mode=2` and keep the restore token. The token works once, and the user is asked again if the source is gone (SOURCED, w3).
- A monitor source contains our overlay (GUESS, w3). KWin's merge request to exclude windows was opened on 2025-11-17, and the page shows no merge (SOURCED, w3). With exclusion "none", use the mirror window or mask our own caption rectangles in the frame (w3, w4b).
- Wayland clients cannot learn their screen position (SOURCED, w3). The pipeline uses one virtual-desktop pixel space today (MEASURED, w3, `ScreenCapture.cs:126`, `SubtitleOverlay.cs:6257-6273`). Core must accept a window-relative origin from `IPlacementSpace`.

### Other platform seams
- Wayland gives apps no global input feed. GlobalShortcuts and InputCapture do not fit (SOURCED, w3). Use pixel comparison and measure its latency.
- AT-SPI returns window-relative extents on Wayland. The portal picker returns no window title, so the series-title guess has no source there (SOURCED, w3).
- If system ICU is missing, .NET stops the process unless the app ships app-local ICU or runs invariant (SOURCED, w3). Ship app-local ICU, which also serves the Thai breaker.
- Avalonia's X11 backend is built in. Its native Wayland backend is experimental and opt-in since 12.1 (SOURCED, w3, w4a, w4b). Run Avalonia windows on X11 or XWayland first.

### Packaging
- Ship an AppImage first, plus a deb for Ubuntu LTS (w3). An AppImage runs in the host session, so compositor sockets, the KWin D-Bus service, the accessibility bus and GPU drivers stay reachable (GUESS, w3). Ubuntu 24.04 does not ship `libfuse2` (GUESS, w3).
- Flatpak filters the session bus by default (SOURCED, w3) and proxies the accessibility bus (GUESS, w3). A Flatpak build can do portal capture and the mirror window, not a tracked overlay (GUESS, w3).
- Each GitHub release file must be under 2 GiB (SOURCED, w3). Keep first-run provisioning into `$XDG_DATA_HOME` and bundle Python, because PyTorch 2.15 needs Python 3.11 or newer (SOURCED, w3).

### What the first Linux build does
It runs the full overlay on X11, and on KDE Plasma and sway if U2 probe A passes. It shows the mirrored reader window on GNOME Wayland and the other compositors. It captures through the portal with a restore token, runs NVIDIA CUDA and CPU model paths, and ships as an AppImage and a deb. It does not draw in place on GNOME, observe global input on Wayland, translate on AMD or Intel GPUs before a grade, guess series titles on Wayland, or ship a Flatpak.

## 7. Models and workers on macOS and Linux

These parts run as they are:
- The process boundary. Workers already speak JSON on stdin and stdout, and the translator is a native `llama-server` child (MEASURED, w1, w5).
- The ONNX recognizer, which needs no torch or transformers. The detector imports torch only to find CUDA DLLs (MEASURED, w5).
- LATTE in the C# app. Its ONNX Runtime 1.20.1 package carries linux-x64, linux-arm64, osx-x64 and osx-arm64 natives (MEASURED, w1).
- All 11 server flags the translator uses. They still exist in the current llama.cpp server README (SOURCED, w5).
- The 13 model-free Python checks, which pass on Linux. For macOS arm64, wheels exist for 13 of 14 pins and for llama-cpp-python 0.3.35, and `unidic-lite` ships only source (MEASURED, w7).

These parts need work, beyond the transport and provisioning rows in section 2:
- Device choice. The recognizer binds decoder caches to the literal `"cuda"` and uses FP16 graphs only on CUDA (MEASURED, w5).
- Locks and pins. `local-ocr/requirements.txt` omits torch and onnxruntime, three CUDA runtimes are pinned side by side, and the repo pins llama.cpp b11146, onnxruntime-gpu 1.23.2 and C# ONNX Runtime 1.20.1 (MEASURED, w5). The current ONNX Runtime is 1.32.0 (SOURCED, w5). PyTorch 2.15 dropped cu126 wheels and needs driver 580 or newer (SOURCED, w3).
- LaMa. It runs only in PyTorch with FFT layers (MEASURED, w3, w5). The repo's ONNX exports score 0.80 to 0.82 on screentone against 0.88 to 0.92 for torch (MEASURED, w5).
- Backend numerics. The same-release Vulkan build changed a protected meaning on the RTX 3060 (MEASURED, w5). Every new backend needs a replay check and a JA and TH grade before it becomes a default.
- Quantization. Only Q8_0 passed the meaning gate. Q4_K_M and Q6_K were rejected (MEASURED, w5). A smaller file for 8 GB Macs goes back through the QA loop.
- CPU speed. CPU-only translation speed is unmeasured. The release notes say only "substantially slower" (MEASURED, w5).

Today the first run picks Best when `nvidia-smi` reports at least 6,000 MiB, and Fast otherwise. Best turns on inpainting and auto styling, and Fast turns both off (MEASURED, synthesis, `LocalWindowSettings.cs:17-18,32-33`, `ReadingSessionOptions.cs:6`). The plan keeps that rule and sets these defaults per hardware class:

| Hardware class | Translator | Detector and recognizer | LaMa | Default mode |
|---|---|---|---|---|
| Apple Silicon, 16 GB or more | llama.cpp Metal, 30 to 50 tok/s estimated (GUESS, w5) | ONNX Runtime CPU first. CoreML for the static 1024x1024 detector after a test (SOURCED and GUESS, w2, w5) | torch on MPS after a 2-D FFT round-trip test, else CPU at 1.2 s per crop as measured on a Ryzen (MEASURED, w5) | Fast until the U2 memory run passes, then Best (GUESS, w2, w5) |
| Apple Silicon, 8 GB | Metal, 18 to 30 tok/s estimated (GUESS, w5) | ONNX Runtime CPU | Off | Fast (GUESS, w2, w5) |
| Intel Mac | llama.cpp x64 without Metal (SOURCED, w2) | ONNX Runtime 1.23.x CPU (SOURCED, w2) | Off, no torch wheel (SOURCED, w2). No x86_64 llama-cpp-python 0.3.35 wheel either (MEASURED, w7) | Not in the first build |
| Linux, NVIDIA with 6 GB or more | llama.cpp CUDA. Linux assets exist for CUDA 12.8 and 13.5 (SOURCED, w3) | ONNX Runtime CUDA | torch CUDA | Best. The 5.5 GB peak was measured on Windows (MEASURED, w5) |
| Linux, NVIDIA under 6 GB | llama.cpp CUDA | ONNX Runtime CUDA | Off | Fast |
| Linux, AMD or Intel GPU | CPU until a Vulkan, ROCm or SYCL build passes the grade. Vulkan already changed a meaning once (MEASURED, w5) | ONNX Runtime CPU. The ROCm provider is removed since 1.23 (SOURCED, w3) | Off | Fast |
| CPU only | llama.cpp CPU, 10 to 20 tok/s guessed for an 8-core laptop (GUESS, w5) | ONNX Runtime CPU, detector median 282 ms (MEASURED, w5) | Off | Fast |

The Windows peak on the 6 GB RTX 3060 was 4.5 GB without inpainting and 5.85 to 5.9 GB with it. Translation fell from 60 to 100 tok/s to 4 to 35 tok/s while OCR ran (MEASURED, w2, w5). Apple publishes no wired-memory limit. A third-party guide puts the default near 75% of RAM, which leaves an 8 GB Mac about 6 GB before macOS and the browser (SOURCED in w2, GUESS in w5).

## 8. Work plan

The sequence merges w4a's and w4b's eight-unit plans, drops their mobile units, and adds units from w1, w2, w3 and w5. Riskiest work comes first. Every duration is a GUESS. A unit with no estimate in the reports says so. Where the arms disagreed, these were the choices:
- Kept the Thai parity spike first, as both arms do.
- Added U0. Both arms fold the .NET 10 retarget into a later unit, but every Core project depends on it.
- Added U2 from w2 and w3. Both arms schedule the macOS and Linux adapters late without a spike, and their `NSWindow` overlay conflicts with w2.
- Followed w4a's order, renderer (U3) before Core (U4). w1's probe found that `SourceStyleMeasurements` calls `ThaiFonts` and `ThaiFaceMatcher`, so Core cannot compile without a portable measurer (MEASURED, w1).
- Followed w4a's owned renderer and PNG goldens over w4b's Avalonia.Headless hashes (section 3).
- Added U6 from w1, w3 and w5. Neither arm lists it, and no macOS or Linux run works without it.
- Split w4a's adapter unit into U7 (macOS) and U8 (Linux), shaped by w2 and w3.

### U0. Retarget to .NET 10
- **Goal.** Leave .NET 8, which lost support on 2026-11-10 (SOURCED, w2, w3, w4a, w4b).
- **Change.** Set `net10.0-windows10.0.19041.0` in `src/Translumo/Translumo.csproj` and the 12 check projects. Set `dotnet-version: 10.0.x` in every workflow job, including w7's new ones. Leave the six unbuilt sibling projects out of scope (MEASURED, w1).
- **Check.** The existing `windows-latest` job passes, and every replay `report.json` still says "succeeded".
- **Unblocks.** Every net10.0 Core project. **Duration.** Not estimated in the reports.

### U1. Thai segmentation and measurement parity spike
- **Goal.** Prove that one HarfBuzz path gives the same breaks and widths on every OS, and measure its distance from the graded WPF output.
- **Change.** A net10.0 library receives `ThaiWords`, `ThaiSyllables` and `LineBreakPenalty` from `SubtitleOverlay` (w1). App-local ICU, LATTE and `words_th.txt` replace `icu.dll`, Uniscribe and WinRT (w4a). HarfBuzzSharp measures advance width and ink bounds with the bundled fonts plus one bundled body face (w4a, w4b). The input is the caption strings in the replay fixtures (w4b).
- **Check.** A Windows, Ubuntu and macOS matrix. `tests/overlay/latte-fixture.json` passes exactly, and the break and width JSON is byte-identical across the three runners. The Windows leg uploads the WPF-against-HarfBuzz delta at p50, p95 and maximum per size (w4b). Agree the threshold with the grader before the run (w4b). w4a proposes at most 2% of strings with a different break set and at most 0.5 px at 24 px (GUESS, w4a).
- **Unblocks.** The framework pick, U3 and U4. **Duration.** One week (GUESS, w4a, w4b).

### U2. Platform spikes on real machines, in parallel with U1
- **Goal.** Fix the helper boundary and the GNOME product shape before any adapter code exists.
- **Change.** On macOS, about 300 lines of Swift put an `NSPanel` with Thai text on every screen, run an `SCStream` that excludes the helper, track a moving window three ways, and run under a .NET 10 parent (w2). A second macOS run on an 8 GB and a 16 GB Mac logs the Metal working set, peak memory, tok/s while OCR runs, and LaMa on MPS and ONNX (w2). On Linux, probe A draws a layer-shell surface at the target window with KWin script and sway IPC geometry and reads a persisted portal window stream. Probe B tries a GNOME Shell extension and an XWayland override-redirect window (w3).
- **Check.** The reports' pass rules, recorded as evidence. On macOS, captured frames hold zero overlay pixels, the overlay shows above full-screen Safari and Comet on every display, input passes through, tracking lags at most two frames at 30 fps, and one grant covers the child (w2). On Linux, the rectangle aligns within 2 px at 100% and 150% scale, stays out of window-source frames, passes input, updates within 100 ms, and reconnects from the restore token (w3). These runs need the owner's approval and hardware.
- **Unblocks.** U7, U8 and decisions D4, D5, D7 and D8. **Duration.** About one day per Linux desktop (GUESS, w3). The macOS spike has no estimate.

### U3. Skia caption renderer
- **Goal.** Make every caption pixel come from Core.
- **Change.** Port `CaptionPaint`, `DisplayLettering`, `ThaiFaceMatcher`, `ThaiFonts`, `ThaiTypefaces`, `CaptionStyle` and `InlineEmphasis` to SkiaSharp path drawing over HarfBuzzSharp glyph runs (w4a). Re-measure the 21 face vectors that `manifest.json` records as WPF-measured (MEASURED, w1).
- **Check.** CPU-raster PNG goldens from the replay cases match on all three runners within a tolerance set by the first run. w4a proposes at most 0.1% of pixels over threshold (GUESS, w4a). A blind JA and TH grade of the new captions follows as a human gate.
- **Unblocks.** U4 and U5. **Duration.** Two weeks (GUESS, w4a).

### U4. Extract `Tsuzuki.Core` and remove WPF from the pipeline
- **Goal.** One net10.0 library with no `System.Windows`, `System.Drawing.Common` or `Windows.*` (w4a, w4b).
- **Change.** Add own value types (w1's probe needed a 60-line shim) and a neutral BGRA buffer in place of `Bitmap`. Move `SourceAccent`, `ThaiTypefaceCategory`, `CaptionHierarchy` and `DisplayFit` out of WPF files (w1). Replace the `SubtitleOverlay` visual tree with a caption scene. That means rewriting `RenderCoreAttempt` and the 17 element-typed signatures into a spec-in, layout-out form, which w1 calls a re-architecture of about 4,600 code lines (GUESS, w1). Put UIA, Raw Input, DXGI, Windows OCR, Tesseract and `ChildProcessJob` behind ports. The WPF app consumes Core.
- **Check.** The model-free part of `tests/check-all.ps1` passes on `windows-latest`, and every replay `report.json` says "succeeded". Core layout JSON is byte-identical on `ubuntu-latest` and `macos-latest` (w4b). `ReadingScopeCheck`, `ScrollAlignmentCheck` and `BridgeCheck` run on `ubuntu-latest` (GUESS, w1).
- **Unblocks.** U5 to U8. **Duration.** Three weeks (GUESS, w4a).

### U5. Avalonia shell and Windows overlay host
- **Goal.** Ship Windows on the new stack.
- **Change.** Replace `LocalWindow` and `SelectionAreaWindow` with Avalonia 12 windows. The overlay is an Avalonia window that shows Core's raster and keeps the Win32 flags from `ConfigureNativeWindow` through `TryGetPlatformHandle` (w4a, w4b). Keep the WPF build behind a flag until grading shows parity (w4b).
- **Check.** A `windows-latest` smoke test starts the app, asserts the layered and transparent styles and display affinity `0x11`, and finds no overlay pixels in a DXGI self-capture (w4a, w4b).
- **Unblocks.** The shared shell for U7 and U8. **Duration.** Three weeks (GUESS, w4a).

### U6. Portable worker transport and provisioning
- **Goal.** Start and run the Python workers and `llama-server` on macOS and Linux.
- **Change.** Replace the named map on both sides with a file-backed map whose path is in the JSON request (w3). Make each worker exit on stdin EOF (GUESS, w2). Port `setup.ps1` and `provision_native.py` to one Python provisioner with per-OS llama.cpp, ONNX Runtime and torch tables and SHA-256 pins, and lock torch and onnxruntime (w5). Replace `nvidia-smi` with `llama-server --list-devices` plus NVML or sysfs probes (SOURCED and GUESS, w3). Add CPU and CoreML provider choices to the detector and recognizer (w5).
- **Check.** w7's `python` job keeps passing on `ubuntu-latest` and `macos-latest` with CPU wheels (w7). `UnreadableCheck`'s stub-worker transport cases and `BridgeCheck` pass on all three runners (w1).
- **Unblocks.** Every model run on macOS or Linux. **Duration.** Not estimated in the reports.

### U7. macOS adapter
- **Goal.** Capture and overlay on Apple Silicon.
- **Change.** Turn the U2 Swift helper into the product helper, with `SCStream` and `SCScreenshotManager`, picker-first consent, the fail-closed exclusion check, an `NSPanel` per display, and JSON lines plus shared-memory frames and rasters. Bundle Python and the Metal `llama-server` (w2).
- **Check.** `macos-latest` builds the helper and the app and unit-tests filter construction and the exclusion list (w4a, w4b). Consented capture and overlay tests run on a real Mac as an open gate, because hosted runners cannot answer TCC prompts (GUESS, w2).
- **Unblocks.** macOS packaging in U9. **Duration.** Four weeks for U7 and U8 together (GUESS, w4a).

### U8. Linux adapter
- **Goal.** Capture and overlay on X11, KDE Plasma and sway, with the mirrored reader window elsewhere.
- **Change.** Build a native helper for portal ScreenCast and PipeWire with `persist_mode=2`, for XComposite, XShm, XInput2 and ShapeInput on X11, and for layer-shell on KDE and wlroots. Add geometry adapters for X11, the KWin script, sway IPC and Hyprland IPC, the window-relative `IPlacementSpace`, the mirrored reader window in Avalonia, and frame masking for monitor capture (w3, w4b).
- **Check.** `ubuntu-latest` with Xvfb and a compositing manager asserts an empty input region, an ARGB visual and no overlay pixels in a window-capture frame (w4a). A headless sway job is best effort (GUESS, w3). GNOME and KDE run on a manual VM matrix.
- **Unblocks.** Linux packaging in U9. **Duration.** Shared with U7.

### U9. Packaging
- **Goal.** Signed installers with a first-run model download.
- **Change.** On macOS, Developer ID, hardened runtime, re-signed wheels and a notarized DMG (w2). On Linux, an AppImage and a deb for Ubuntu LTS with app-local ICU and bundled Python (w3). Windows keeps `scripts/build.ps1`, which runs `dotnet publish -r win-x64 --self-contained` (MEASURED, w1), until the owner picks an installer. w4b proposes MSIX.
- **Check.** CI builds each artifact and starts it with a self-check flag on a clean runner (w4b). The flag does not exist yet.
- **Unblocks.** A small desktop alpha. **Duration.** Not estimated for desktop alone. w4a gives two weeks for all six targets (GUESS, w4a).

The estimated units U1, U3, U4, U5, U7 and U8 add up to 13 weeks (GUESS, w4a, sum by the synthesis). w4a estimated about 19 weeks for its full six-target plan (GUESS, w4a).

## 9. CI

At `f3dc48d`, both workflows ran one job on `windows-latest` with .NET 8.0.x. It built the stable and nightly channels and ran `OverlayCheck`, `LayoutHoldCheck`, `ReplayCheck`, `ColorStyleCheck`, `ScrollAlignmentCheck` and Python evaluation checks (MEASURED, w1, w7, synthesis). The CI worker then changed the workflows in this worktree. The changes are uncommitted:
- `PR.check.yml` now has five jobs. `lint` runs ruff with a bug-class rule set, actionlint, shellcheck, and a whitespace check on C# files a pull request adds. `build` is the original Windows job, unchanged (MEASURED, w7).
- `compile-only` compiles the app, the nightly channel and 11 of 12 check projects on `ubuntu-latest` with warnings as errors against a baseline. It only compiles. Nothing can run off Windows, because the shared sources use `System.Drawing.Bitmap`, UI Automation, Win32 P/Invoke and DXGI (MEASURED, w7).
- `python` runs 13 model-free Python checks on `ubuntu-latest` and `macos-latest`. `portable` builds `src/Translumo.Utils` on both. That project is legacy code the app never references, and Core can take its slot in the matrix with one line (MEASURED, w7).
- `nightly.yml` only bumps action versions. The new files are `ruff.toml` and three scripts under `scripts/ci/`. Pull requests into branches named with a `/`, such as `implement/*`, now run CI, because the old `branches: ["*"]` filter never matched them (MEASURED, w7).
- w7 ran the Linux legs in containers and the Windows job locally. The macOS legs and every hosted run are unverified (MEASURED, w7).
- The coordinator reran `compile-only` and `python` in fresh containers from an LF copy of this worktree. Both passed, with 13 builds and 13 checks (MEASURED, coordinator).
- Hosted CI has never seen this code. As of 2026-12-05, `origin/local-translator` is the only branch on the remote. It sits at `df53db7`, 259 commits behind `f3dc48d`. Its last hosted run failed on 2026-09-28 at `Check subtitle geometry` with CS0246 for `DisplayLettering`, and its last pass was on 2026-09-25 (MEASURED, coordinator, `gh run list` and `gh run view`).
- w7 found three product issues. `tests/OcrSmoke` does not compile, `local-ocr/check_onnx_recognizer.py` holds a stale expectation, and `.editorconfig` asks for CRLF while git stores LF, so every C# file fails `dotnet format` on a Linux or macOS checkout (MEASURED, w7).

Hosted runners offer these environments:
- `ubuntu-latest` is Ubuntu 26.04 with Xvfb, `libicu-dev` 78.2, .NET SDKs 8.0.134 to 11.0.100 and Python 3.11 to 3.15. It has no Thai fonts, weston, sway, PipeWire, portal or Tesseract (SOURCED, w3).
- `macos-latest` is macOS 26 on an arm64 M1 with 3 vCPU and 7 GB RAM (SOURCED, w2). GitHub drops x86_64 macOS runners after the macOS 15 image retires in fall 2027 (SOURCED, w2).
- macOS minutes cost $0.062 against $0.006 on Linux and $0.010 on Windows. Standard runners are free on public repositories (SOURCED, w2). This repository is public as of 2026-12-05, so the macOS legs cost nothing until that changes (MEASURED, coordinator, `gh repo view`).

| After unit | Windows | Linux | macOS |
|---|---|---|---|
| Today, with w7 | Original suite | Lint, compile-only, 13 Python checks, `Translumo.Utils` build | 13 Python checks and `Translumo.Utils` build, unverified |
| U0 | Same suite on .NET 10 | Same jobs on .NET 10 | Same jobs on .NET 10 |
| U1 | Adds the Thai kernel and the WPF delta report | Adds the Thai kernel to `portable` | Adds the Thai kernel to `portable` |
| U3 | Adds PNG goldens | Adds PNG goldens | Adds PNG goldens |
| U4 | Model-free `check-all`, replay | Adds Core layout JSON, `ReadingScopeCheck`, `ScrollAlignmentCheck`, `BridgeCheck` | Adds Core layout JSON |
| U5 | Adds Avalonia smoke, affinity `0x11`, DXGI self-capture | No change | No change |
| U6 | Adds transport checks | Adds stub-worker transport to `python` | Adds stub-worker transport to `python` |
| U7 | No change | No change | Helper build, filter unit tests |
| U8 | No change | Xvfb overlay checks, headless sway at best effort | No change |
| U9 | Installer build | AppImage and deb build and smoke | Signed and notarized DMG build |

Hosted runners cannot run these checks at all:
- GPU work. Standard runners have no GPU, and Linux GPU runners are larger runners on Team and Enterprise Cloud plans (SOURCED, w3). The macOS M1 runner is a VM, and GitHub lists GPU acceleration only for the xlarge M2 runner (SOURCED, w2). CUDA, Metal, MPS and CoreML timing stay on real machines.
- Screen Recording, Accessibility and Input Monitoring consent (GUESS, w2).
- GNOME and KDE sessions (GUESS, w3).
- Model-quality runs and live reads, which need models, GPUs and the owner's approval.

## 10. Risks and open decisions

| Risk | Early detection | Response |
|---|---|---|
| HarfBuzz breaks and widths drift from the graded WPF captions (predicted by w1, w4a, w4b) | U1 delta report on the Windows leg | Apply the section 3 flip rules |
| Windows captions change once the bundled face and new breaker land | U1 delta, U3 goldens, blind grade | Keep the WPF build behind a flag until the grade passes (w4b) |
| The `SubtitleOverlay` rewrite overruns. `RenderCoreAttempt` alone is 2,236 lines (MEASURED, w1) | U4 progress against its three-week estimate | Re-plan U4 before starting U7 and U8 |
| The macOS overlay fails above full-screen apps or appears in our own stream, or the Screen Recording grant does not cover the helper (GUESS, w2) | U2 macOS spike, including its responsible-process check | Move the overlay into the main app, or capture through the picker only (w2) |
| 8 GB Macs run out of unified memory (GUESS, w2, w5) | U2 memory run | Fast mode only on 8 GB |
| A new llama.cpp backend changes meanings (MEASURED, w5) | Replay and a JA and TH grade per backend | CPU translator until the backend passes |
| LaMa gives wrong output on MPS (GUESS, w2, w5) | U2 round-trip test | CPU LaMa, or Fast mode |
| Monitor capture on Linux feeds our overlay back into OCR (GUESS, w3) | U2 probe A records overlay pixels in monitor frames | Window source, mirror window, or masking of our own rectangles |
| Avalonia's Wayland backend misbehaves (experimental, SOURCED, w3, w4a, w4b) | U8 on sway and KDE | Run Avalonia windows on XWayland |
| Pinned binaries drift. b11146 against b13007, ONNX Runtime 1.20.1 and 1.23.2 against 1.32.0 (SOURCED, w2, w5) | U6 provisioner resolves every pinned asset on each OS | Bump with replay checks |
| macOS CI minutes cost about ten times Linux once the repository is private (SOURCED, w2) | Billing page after U1 | Run macOS legs only for Core, the helper and packaging |

| Decision | Options | Recommendation |
|---|---|---|
| D1. Framework | A, F1, B2, or H | A, confirmed after U1 |
| D2. Identical captions on Windows | Move Windows to the Core renderer and regrade once, or keep WPF on Windows (H) | Move, if U1's delta meets the agreed threshold |
| D3. Thai body face | One bundled face on every OS, such as a Noto Sans Thai class face (w3), or a system face per OS | One bundled face, chosen by a blind grade |
| D4. macOS helper language | Swift (w2), or C# on the net10.0-macos workload, which binds ScreenCaptureKit and needs Xcode 26 and a Mac to build (SOURCED, w2, w4b) | Swift, the language of the U2 spike |
| D5. Linux helper language | Rust with the `ashpd` and `pipewire` crates (GUESS, w3), C, or C# with raw P/Invoke because no .NET PipeWire binding exists (w3) | Rust, confirmed by U2 probe A |
| D6. macOS hardware | Apple Silicon on macOS 15 and later, or add an Intel CPU tier | Apple Silicon only in the first build |
| D7. macOS consent | Picker first, or programmatic capture first | Picker first, programmatic capture as an opt-in for area mode (w2) |
| D8. GNOME on Wayland | Mirror window, Shell extension, or XWayland override-redirect | Mirror window. Add the extension only if probe B passes and one build per GNOME major is acceptable (w3) |
| D9. Linux packaging | AppImage and deb (w3), or Flatpak (w4b) | AppImage and deb |
| D10. macOS distribution | Developer ID direct, or Mac App Store | Developer ID direct (w2) |
| D11. Non-manga OCR on macOS and Linux | Ship without it, or Apple Vision and native Tesseract (w2, w3) | Ship without it first |

## 11. Evidence gaps

Labels follow the reports. MEASURED means a worker ran or read something in this repo. SOURCED means a worker opened a public source. GUESS means an inference, a search snippet, or a claim the report left unlabeled. "synthesis" marks a line the synthesis worker reopened in this worktree. "coordinator" marks a line the coordinating session checked itself on 2026-12-05. The eight reports are in `research/` beside this file. Reports w2 to w6 read the `product` worktree. w1 read commit `f3dc48d`, the base of this branch. w7 worked in this worktree. Spot checks found the cited lines in place here, except w4a's `manifest.json:6`, which is line 7 in this worktree.

These GUESS claims carry weight in the plan:

| Claim | Label and source | How to close it |
|---|---|---|
| An Avalonia window keeps the Win32 click-through, topmost and affinity flags | GUESS, w4a, w4b | U5 smoke test |
| HarfBuzz breaks and widths can get close enough to WPF | GUESS, w1, w4a, w4b | U1 |
| App-local ICU exposes usable `ubrk_*` entry points on all three OSes | GUESS, w2, w3 | U1 matrix |
| The Screen Recording grant covers a helper child, and a picker display filter plus our own `sourceRect` gives area mode without the alert | GUESS, w2 | U2 macOS spike |
| A portal window source leaves the overlay out, and a restore token survives the window closing | GUESS, w3 | U2 probe A |
| The `ashpd` and `pipewire` crates cover portal capture | GUESS, w3, search snippet | U2 probe A |
| Metal speeds of 30 to 50 tok/s on 16 GB and 18 to 30 on 8 GB, and correct LaMa output on MPS | GUESS, w2, w5 | U2 memory run and round-trip test |
| CPU-only translation is usable for live reading | GUESS, w5, unmeasured | A timed CPU run on a laptop |
| Workers exit cleanly on stdin EOF, and `PR_SET_PDEATHSIG` works for Linux | GUESS, w2, w3 | U6 kill test |
| Hosted runners cannot grant TCC consent or run GNOME and KDE | GUESS, w2, w3 | One trial job each |
| Headless sway with a portal works in CI | GUESS, w3 | U8 |
| llama.cpp b11146 has Linux CUDA assets, and the first-run download is 2.5 to 3 GB | Not checked, since w3 cited b12977. GUESS, w2 | U6 provisioner |
| w7's macOS legs and every w7 job on a hosted runner pass | Unverified, w7 | The first hosted run of the branch |
| Every duration in section 8 | GUESS, w3, w4a, w4b | Track actual time from U1 |

The reports contradict each other on these points:
- macOS overlay host. w4a and w4b plan an Avalonia or `NSWindow` overlay with flags (GUESS). w2 says only a non-activating `NSPanel` in an accessory app sits above full-screen Spaces (SOURCED, Apple DTS). The plan follows w2, because it cites Apple.
- Linux self-capture. w4b says Linux capture cannot exclude windows and masks caption rectangles. w3 says window-source capture leaves the overlay out by construction (SOURCED for XComposite) and only monitor capture contains it. The plan follows w3 and uses w4b's masking for monitor capture.
- Linux packaging. w4b picks Flatpak. w3 picks AppImage and deb and says Flatpak can only do portal capture and the mirror. The plan follows w3, because it checked the sandbox rules.
- Caption painting. w4b lets Avalonia render captions. w4a has Core paint them. The plan follows w4a (section 3).
- Unit order. w4a ports the renderer before Core, and w4b extracts Core first. The plan follows w4a because of w1's compile probe.
- Runner-up. w4a names F1, and w4b names B2. This stays open and matters only if a flip rule fires.
- Portable share of the code. w2 counts about 18,000 of 23,700 raw lines in files that use WPF, WinForms or WinRT, as an upper bound. w4a counts 8,756 raw lines that move with a shim and 14,921 that need rework. w4b counts 3,875 lines with no WPF, GDI+ or P/Invoke reference. w1 counts 13,042 of 22,000 code lines as portable now or after mechanical moves. The units differ. The plan follows w1, which classified members and ran a compile probe.
- Check project count. w2 and w4a count 11, w4b counts 14, and w1 counts 12. The synthesis found 11 under `tests/` plus `BridgeCheck`, which makes 12.
- `FormattedText` sites. w4a counts 16, w4b counts 20 uses, and w1 counts 17 constructions. The synthesis found 16 `new FormattedText` and 20 mentions. w1 adds one target-typed construction. The counts measure different things.
- PyTorch MPS FFT bug. w2 opened the issue and reports it closed on 2024-06-12 (SOURCED). w5 cites it from a snippet for torch 2.3 and 2.4 (GUESS). Both leave LaMa on MPS unproven. The plan follows w2 on the issue status.
- Metal memory default. w2 cites a third-party guide (SOURCED), and w5 cites the same figure from snippets (GUESS). Apple publishes no number, so the plan treats it as a GUESS.
- LaMa ONNX numbers. w2 cites 1.8 s per crop and PSNR 19.3, and w5 cites 2.1 s and screentone 0.80 to 0.82. The synthesis found both rows in `docs/plans/reading-quality-tasks/implementation-evidence/live-gpu-bottleneck.md`. They describe the dynamic and the fixed-512 exports, so there is no conflict.
- ScreenCaptureKit exclusion. w4a marks the API a GUESS because Apple's page did not render. w2 and w4b opened sources for it. The plan follows the SOURCED reports.
- Headless Wayland CI. w4b plans a sway job that asserts the input region. w3 calls portal capture in CI fragile and notes that Weston lacks layer-shell. The plan keeps the sway job at best effort.
- Hosted Windows display. w1 labels it MEASURED that the hosted Windows runner can create the overlay and set display affinity, but its evidence is that the workflow runs those checks. w7 ran them only on a local 2560x1440 display and calls the hosted display unverified. A hosted run on 2026-09-25 passed the two subtitle geometry checks and the live layout check on `windows-latest` (MEASURED, coordinator, run 36181265856). The checks added since then have never run hosted, so the plan treats those as unproven until a hosted run passes.
