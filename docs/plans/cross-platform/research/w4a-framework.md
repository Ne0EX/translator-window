ISSUES - 9 problems proved in the brief's premises or in the code that change the cost of every option (section 1). The recommendation (section 5) stands despite them.

# W4a: application architecture and UI technology for six targets

Date of research: 2026-12-05. Code root read: `.cache\implement-spec\product` (read only; nothing run, nothing edited). Paths below are relative to it.

Label key. **[M]** MEASURED: I ran a command or read the code (file:line given). **[S#]** SOURCED: I opened the URL in the source list (section 9). **[G]** GUESS: my inference or a page I did not open. A search-result snippet whose page I did not open counts as [G].

## 1. Problems proved in the brief's premises and in the code

| # | Problem | Evidence | Why it matters |
|---|---|---|---|
| I1 | The Thai line-break engine is not "an ONNX segmenter". Its primary word boundaries come from three Windows-only services: system `icu.dll` `ubrk_*`, the WinRT `Windows.Data.Text.WordsSegmenter("th")` (needs the optional Thai language feature) and Uniscribe `ScriptBreak` in `usp10.dll`. The LATTE ONNX model only removes breaks inside morphemes and adds break costs. | [M] `src/Translumo/Local/SubtitleOverlay.cs:4911-5014` (`ThaiWords`), `:5020-5037` (WinRT), `:5041-5070` (Uniscribe), `:4973-4975` (LATTE), `:6313-6322` (icu.dll P/Invoke); `InlineEmphasis.cs:182-208` uses icu.dll again | "Identical on every platform" is false today even across Windows machines (optional language feature, ICU version). Replacing all three with pinned data changes break output; the graded captions must be re-checked. |
| I2 | Line layout reads WPF `TextBlock` internals, not only widths: `TextPointer.GetLineStartPosition` and `GetCharacterRect`, with a comment that TextBlock quantizes line advances differently from `FormattedText`. | [M] `SubtitleOverlay.cs:4170-4175`; 16 `FormattedText` sites (DisplayLettering 1, SubtitleOverlay 7, ThaiFaceMatcher 8); 41 `.Measure/.Arrange/DesiredSize/Actual*/RenderSize` uses (SubtitleOverlay 34, DisplayLettering 7) | The renderer cannot move to another toolkit by recompiling. It needs a replacement measurement and line-box model, then a re-baseline. |
| I3 | The bundled Thai face vectors were measured through WPF. | [M] `src/Translumo/Resources/Fonts/Thai/manifest.json:6` ("Measured by T19 check-match: WPF 48/96px, six fixed probes") | Font matching thresholds are WPF-calibrated. They must be re-measured or proven renderer independent. |
| I4 | No check can run off Windows today. All 11 test projects target `net8.0-windows10.0.19041.0` with WPF; CI is `windows-latest` only. | [M] `grep` over `tests/*/*.csproj` (11 of 11); `.github/workflows/PR.check.yml:13`, `nightly.yml:21` | The first migration unit must create a platform-neutral test host, or no unit can end in a cross-OS CI check. |
| I5 | The product pins .NET 8, which left support on 2026-11-10. .NET 10 is LTS to 2028-11-14. Avalonia 12 needs .NET 10 for iOS and Android. | [M] `src/Translumo/Translumo.csproj:7`, `PR.check.yml:25`; [S10]; [S1] | A runtime upgrade is due regardless of option. |
| I6 | `System.Drawing.Common` `Bitmap` and `BitmapData` are used across 4,589 lines (LiveTranslationSession, SpatialOcr, TextRegion, InpaintedArt, OwnershipMask). It throws `PlatformNotSupportedException` off Windows since .NET 6; the Unix switch was removed in .NET 7. | [M] line census in section 2; [S20] | A pixel-type port (to `SKBitmap` or spans) is mandatory for every option that keeps C#. |
| I7 | "The model work runs out of process in Python" is only partly true. Windows OCR and Tesseract run in process for non-Japanese text; LATTE runs in process through ONNX Runtime; reading scope uses UI Automation; navigation uses Win32 Raw Input. Each needs a per-OS adapter. | [M] `SpatialOcr.cs:18,21,1207-1224`; `ThaiWordSegmenter.cs:8-9`; `ReadingScope.cs:7,108`; `NavigationInputObserver.cs:15-25` | The adapter list is longer than "capture + overlay". |
| I8 | The "nightly cloud flag" is only csproj wiring here. `Channel=nightly` defines `NIGHTLY` and compiles `Cloud\**\*.cs`, but `src/Translumo/Cloud/` does not exist at this worktree's HEAD (branch `implement/nightly-cloud`) and no `.cs` file contains `NIGHTLY`. | [M] `Translumo.csproj:15-28`; `ls src/Translumo/Cloud` fails; `grep -rn NIGHTLY` finds only the csproj | I could not judge the cloud translator's portability. `docs/plans/nightly-cloud/siwc-reference.md` is a reference note, not code. |
| I9 | The "about 23,700 lines of engine" includes the settings window (451) and the renderer (6,324). The engine proper is 16,902 lines. | [M] `wc -l src/Translumo/Local/*.cs` = 23,677; minus `LocalWindow.cs` 451 and `SubtitleOverlay.cs` 6,324 | The brief's "reuse the engine" figure overstates what is toolkit-free. |

Brief facts that checked out. [M] `LocalWindow.cs` is 451 lines, code-built, `class LocalWindow : Window` (`:16`). `SubtitleOverlay.cs` is 6,324 lines (`:374` `AllowsTransparency`). Capture is DXGI Desktop Duplication (`DesktopDuplicationCapture.cs`, 734 lines) with a GDI fallback (`ScreenCapture.cs`). The workers are spawned with `Process.Start` (`LocalTranslator.cs:271-295`, `SpatialOcr.cs:503-512`). `CONTEXT.md` and `docs/plans/rust-performance-feasibility.md` were read.

## 2. What is at stake in the code (all [M], `wc -l` and `grep`, bucketed by what each file imports)

| Bucket | Files | Lines | Share |
|---|---|---:|---:|
| No platform dependency | SourceCover, SubtitleLayout, LocalTranslator(+Canonical), ThaiWordSegmenter, ThaiPassageDistribution, BrushDescriptor, PointedTerminalMeasurements, CanonicalTranslation, LocalWindowSettings, FaceVector, ReadingSeries, ReadingSessionOptions | 3,977 | 17% |
| Only `Color`/`Rect`/`FontWeight` from WPF (replace with own structs) | SourceStyleEvidence, SourceStyleMeasurements, ReadablePlacement, LetteringEraser, ReadingScope (UIA part aside), OcrGeometry, CaptionStyle | 4,779 | 20% |
| WPF text, visual tree, drawing | SubtitleOverlay 6,324; DisplayLettering 933; ThaiFaceMatcher 805; ThaiTypefaces 69; ThaiFonts 66; CaptionPaint 97; InlineEmphasis 232; LocalWindow 451 | 8,977 | 38% |
| Win32 capture and input | DesktopDuplicationCapture 734; ScreenCapture 206; NavigationInputObserver 351; ChildProcessJob 64 | 1,355 | 6% |
| `System.Drawing` `Bitmap`/`BitmapSource` | LiveTranslationSession 1,924; SpatialOcr 1,516; TextRegion 694; InpaintedArt 311; OwnershipMask 144 | 4,589 | 19% |
| Total | | 23,677 | 100% |

So 8,756 lines (37%) move with a type shim; 14,921 lines (63%) need real rework, and 6,324 of those are the renderer. Other code at stake if the engine is rewritten in another language: Python OCR 4,564 lines (`local-ocr/` worker, cleaning, lettering, ownership, onnx_recognizer, inpainter, manga_recognizer), Python translation glue 943 lines, and 24,333 lines of C# check code in 11 projects [M]. The existing check culture (goldens, `report.json`, 400+ row LATTE fixture at `tests/overlay/latte-fixture.json`, replay fixtures at `tests/replay/fixtures/`) is the asset that makes a port provable.

Model files on disk [M `ls`/`wc -c`]: Hy-MT2 Q8_0 GGUF 1,908,528,192 bytes; LaMa checkpoint 204,544,673 bytes (the generator is built with PyTorch: `local-ocr/inpainter.py` `build_generator(torch)`, `local-ocr/setup.ps1:10`); manga-ocr fp16 encoder 171.8 MB plus fp16 decoders 58.8 and 54.0 MB; bundled Thai fonts 3.5 MB; LATTE assets 3.7 MB. A 1.9 GB model will not fit a phone's memory budget as is; a smaller quantization is needed [G] (another worker's slice).

## 3. Platform facts no framework removes (they shape every score)

1. **GNOME on Wayland has no overlay path.** `wlr-layer-shell` is supported by KWin 6.7, Sway 1.11, Hyprland 0.57.2; Mutter 51 is shown without support [S23]. `tao` 0.38.0 (Tauri's windowing) says always-on-top is "Unsupported" on Wayland, iOS and Android [S13]. Electron says the same for `setAlwaysOnTop` [S16]. So GNOME Wayland needs a different product shape (window capture plus in-app reader) in every option [G for the product shape].
2. **Self-capture (OCR reading its own captions) must be solved per OS.** Windows: the code refuses to run unless `SetWindowDisplayAffinity(0x11)` sticks [M `SubtitleOverlay.cs:6294-6297`]. macOS: Electron's docs say apps using ScreenCaptureKit "will capture your window despite `win.setContentProtection(true)`" [S16], so exclusion must be done in the capturer's own filter (`SCContentFilter(display:excludingWindows:)`; Apple's page did not render for me, so that API is [G]). Wayland portal: ScreenCast offers MONITOR, WINDOW and VIRTUAL sources and documents no window exclusion [S24]; a WINDOW source avoids the overlay by construction [G]. Android: MediaProjection needs a consent intent and a `mediaProjection` foreground service [S25]; I found no public API to exclude the app's own overlay (search result only, unconfirmed) [G]. iOS: not applicable.
3. **Android overlays cannot be both opaque and touch-transparent.** From Android 12, touches pass through a `FLAG_NOT_TOUCHABLE` `TYPE_APPLICATION_OVERLAY` window only if its `LayoutParams.alpha` is at most 0.8 (and it is the only such window in the touch path) [S26]. The product's source covers are opaque by design (`CONTEXT.md` "Source cover"). Options: windows sized to each caption, or covers capped at 80%.
4. **iOS and iPadOS cannot draw over other apps.** ReplayKit broadcast extensions are reported to have a 50 MB limit, and iPad frames push past it (an unofficial developer thread, not an Apple figure) [S27]. App Review requires explicit consent and a visible indicator for screen recording (2.5.14) and bars downloaded code that changes features (2.5.2) [S28]. Models are data, not code; reviewer treatment of downloaded graphs is [G].
5. **Global navigation sensing is Windows-specific** (Raw Input, `NavigationInputObserver.cs`). Wayland gives apps no global input stream [G]; macOS needs the Input Monitoring permission [G].
6. **Python does not travel to phones.** iOS apps cannot spawn processes [G]; the Play rule forbids downloading `.so`/dex code [S29]. The Process.Start workers (5,507 Python lines) must become native calls on mobile. ONNX Runtime's C# package 1.32.0 ships `net9.0-android35.0` and `net9.0-ios18.0` assets [S21] (the repo pins 1.20.1: `ThaiWordSegmenter.props:5` [M]); llama.cpp ships `llama.android` and `llama.swiftui` examples [S22]; LLamaSharp lists desktop backends only [G, search snippet].

## 4. Release status of every framework judged (checked 2026-12-05)

| Framework | Status | Source |
|---|---|---|
| .NET 10 / 11 / 8 | 10 LTS (to 2028-11-14); 11 STS released 2026-11-10; 8 out of support since 2026-11-10 | [S10] |
| Avalonia | 12.2.1 "Latest" (2026-12-01), 12.2.0 (2026-11-23); 12.0 shipped 2026-04-07 with a rebuilt Android backend; Wayland backend experimental, opt-in from 12.1.0; tiers: Windows 11 24H2 Tier 1, Win10 22H2 Tier 2; macOS 26 Tier 1; iOS/iPadOS 26 Tier 1; Android 16 Tier 1; Linux X11 Tier 1 | [S1][S2][S3][S4] |
| .NET MAUI | 11 released 2026-11-10 (support to 2028-05-09); 10 to 2027-05-11; platforms listed: Android, iOS, Mac Catalyst, macOS, tvOS; no Linux. Avalonia's MAUI backend (Linux, WASM) was a Preview 1 in March 2026 on .NET 11 preview | [S8][S9] |
| Uno Platform | 7.0 (2026-11-16): Skia on all targets, SkiaSharp 4, WebGPU experimental, 6.x libraries must be rebuilt; Skia desktop hosts: Win32, AppKit, X11, framebuffer; no native Wayland | [S11][S12] |
| Tauri | 2.13.0 (2026-11-28); tao 0.38.0; mobile "usable", official plugins only partly ported (2.0 post) | [S13][S14] |
| ort (Rust ONNX Runtime) | 2.0.0-rc.15 (pre-release; ships iOS and Android builds) | [S15] |
| Flutter | 3.50.0 latest stable (docs page dated 2026-11-23) | [S17] |
| Compose Multiplatform | 1.13.0; Android, iOS, Desktop (JVM) Stable; Web (Wasm) Beta | [S18] |
| Electron | 45.0.0 stable (2026-10-20); 46 tentative 2027-01-05 | [S16] |
| NativeAOT | iOS supported from .NET 9 (no "experimental" label); Android still "Experimental, no built-in Java interop" | [S19] |

## 5. Options and scores

Options. **A** = brief (a) with three conditions: C# engine moved to a portable `net10.0` core that owns Thai segmentation and a Skia plus HarfBuzz caption renderer with bundled fonts; Avalonia 12 for desktop UI, overlay window host and the in-app reader on iPhone, iPad and Android; thin native adapters per OS. **A2** = A on desktop, .NET MAUI on mobile. **B1** = MAUI everywhere. **B2** = Uno 7 everywhere. **C** = Rust core plus Tauri 2. **D** = Flutter. **E** = Kotlin Multiplatform plus Compose Multiplatform. **F1** = C# NativeAOT core plus native shells (WPF or WinUI, SwiftUI/AppKit, Jetpack Compose, GTK or Qt). **F2** = Rust or C++ core plus the same native shells. **G** = Electron, desktop only. **H** (added straw man) = keep WPF and its renderer on Windows, build a separate Skia app for the rest.

Criteria: (1) desktop overlay incl. Wayland, (2) capture APIs, (3) reuse versus rewrite, (4) identical Thai text stack, (5) mobile maturity, (6) on-device ML fit, (7) packaging and store, (8) team cost and long-term risk.

| Option | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 | Sum | Weighted* |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| **A** C# + Avalonia + owned Skia renderer | 3 | 4 | 4 | 5 | 3 | 3 | 3 | 4 | 29 | **42** |
| F1 C# NativeAOT core + native shells | 4 | 5 | 4 | 4 | 5 | 4 | 3 | 2 | 31 | 41 |
| A2 Avalonia desktop + MAUI mobile | 3 | 4 | 4 | 5 | 3 | 3 | 3 | 3 | 28 | 40 |
| F2 Rust/C++ core + native shells | 4 | 5 | 1 | 4 | 5 | 5 | 3 | 2 | 29 | 36 |
| B2 Uno 7 | 2 | 3 | 3 | 4 | 3 | 3 | 3 | 3 | 24 | 34 |
| E KMP + Compose MP | 3 | 3 | 1 | 4 | 4 | 4 | 4 | 2 | 25 | 32 |
| D Flutter | 3 | 3 | 1 | 3 | 5 | 3 | 5 | 2 | 25 | 31 |
| H WPF on Windows + separate Skia app | 4 | 4 | 4 | 1 | 3 | 3 | 3 | 2 | 24 | 31 |
| B1 MAUI everywhere | 2 | 3 | 3 | 3 | 3 | 3 | 3 | 2 | 22 | 30 |
| G Electron (desktop only) | 3 | 4 | 2 | 4 | 1 | 2 | 3 | 1 | 20 | 27 |
| C Rust + Tauri 2 | 2 | 4 | 1 | 3 | 2 | 4 | 3 | 1 | 20 | 25 |

*Weighted = criteria 3, 4 and 8 counted twice (reuse, identical Thai, small team are the brief's hard constraints); max 55. The weights are my judgment [G]. **The top three are a near tie, and the order flips with the weights:** with team cost counted once, F1 scores 39 and A 38. Unweighted, F1 leads A by 2. I rank A first because the two share one engine seam, so F1 is the cheap fallback, while starting on F1 pays for four UI codebases up front (section 6).

### Score justifications (one line per option per criterion)

**1. Desktop overlay (Windows, macOS, Linux incl. Wayland)**
- A 3: Avalonia states it has no WPF-like click-through and points to native interop [S5]; the HWND is reachable [S6] so the existing flags port as is [M `SubtitleOverlay.cs:6284-6297`]; Wayland backend is experimental [S4]; GNOME has no layer-shell [S23].
- A2 3: same desktop stack as A.
- B1 2: MAUI lists no Linux target [S8]; the Avalonia MAUI backend was a preview [S9]; Catalyst window-level control is [G].
- B2 2: Uno Skia hosts are Win32, AppKit, X11, framebuffer with no native Wayland; transparency and topmost are undocumented there [S12].
- C 2: tao marks always-on-top unsupported on Wayland and content protection unsupported on Linux [S13]; click-through exists on desktop only [S13].
- D 3: `window_manager` 0.7.2 has `setIgnoreMouseEvents` (hover forwarding only on macOS, Windows, X11) and a KDE transparency workaround in the runner [S17].
- E 3: Compose Desktop windows are AWT windows; click-through and topmost need per-OS native calls [G].
- F1 4: native calls per OS with no abstraction layer in the way; GNOME stays unsolved [S23].
- F2 4: same as F1.
- G 3: `setIgnoreMouseEvents` works on X11 and Wayland, `setAlwaysOnTop` is "Not supported on Wayland" [S16].
- H 4: Windows overlay untouched (5); the rest as A (3).

**2. Screen-capture API access**
- A 4: DXGI path exists in C# [M `DesktopDuplicationCapture.cs`]; ScreenCaptureKit needs a Swift or ObjC shim because Avalonia's macOS backend is its own ObjC++ code, not the .NET macOS workload [S1]; portal plus PipeWire from C# is interop work [S24]; Android capture is direct from .NET Android [G].
- A2 4: same.
- B1 3: platform APIs reachable per head, no Linux head [S8].
- B2 3: interop only, no first-party capture [G].
- C 4: Rust has direct bindings for DXGI, ScreenCaptureKit and the portal [G].
- D 3: capture is plugin or FFI work [G].
- E 3: JNA and cinterop per OS [G].
- F1 5: each shell calls its own OS API natively [G].
- F2 5: same.
- G 4: Chromium `desktopCapturer` [G]; cannot exclude its own overlay on macOS ScreenCaptureKit [S16].
- H 4: Windows as is; others as A.

**3. Reuse versus rewrite cost**
- A 4: 8,756 of 23,677 lines move with shims; 14,921 need rework, of which 6,324 is the renderer [M section 2]; the 24,333 check lines retarget from `net8.0-windows` [M].
- A2 4: same engine.
- B1 3: same engine reuse, but WPF-style layout code has no MAUI counterpart and text would still need a Skia renderer [G].
- B2 3: WinUI-style API, same 14,921 lines at stake [G].
- C 1: rewrite 23,677 C# + 5,507 Python + 24,333 check lines [M].
- D 1: same rewrite in Dart [M counts].
- E 1: same rewrite in Kotlin [M counts].
- F1 4: engine reused as a library; same de-WPF work as A [M].
- F2 1: same rewrite as C [M counts].
- G 2: engine could sit behind a local sidecar, but the renderer is rewritten in DOM or canvas [G].
- H 4: Windows keeps everything; the portable 8.8k is shared; the renderer is forked [M].

**4. Identical Thai shaping and measurement**
Today: WPF `TextFormatter` in Ideal mode (the code never sets `TextFormattingMode`, so the default applies [M `SubtitleOverlay.cs:5173`]; Ideal means "ideal font metrics", Display means "GDI-compatible font metrics" [S30]), plus WPF TextBlock line internals (I2).
- A 5: Avalonia's shaper package depends on HarfBuzzSharp >= 8.3.1.3 and its Skia backend on SkiaSharp >= 3.119.4 [S7]; but only because the captions are measured and painted by our own HarfBuzz and Skia code with the 6 bundled families [M `Resources/Fonts/Thai`]. If captions used Avalonia's TextBlock this would be 3 [G].
- A2 5: same.
- B1 3: MAUI draws with each OS's native text stack (DirectWrite, CoreText, Android text) [G]; parity needs the same owned renderer as A.
- B2 4: Uno 7 renders every target through Skia [S11]; its shaper was not confirmed [G].
- C 3: Tauri uses each OS's system webview [S14]; identical output needs glyph paths drawn from Rust, not DOM text [G].
- D 3: Flutter paints with its own engine on all targets [G] but the engine would be rewritten and re-calibrated.
- E 4: Compose draws with Skia (Skiko) on all targets [G].
- F1 4: the core renders with Skia and HarfBuzz and shells only blit; chrome text still differs per OS [G].
- F2 4: same with rustybuzz or HarfBuzz C [G].
- G 4: Chromium shapes with HarfBuzz and paints with Skia on all desktop OSes [G].
- H 1: two renderers by construction.

**5. Mobile maturity today**
- A 3: Avalonia 12.2.1 lists iOS/iPadOS 26 and Android 16 as Tier 1, previous OS versions Tier 2, and follows the MAUI lifecycle [S1]; the Android backend was rebuilt in 12.0 (April 2026) [S2]; the NuGet blurb still says "experimental support for Android, iOS and WebAssembly" [S7].
- A2 3: MAUI 11 is out (2026-11-10) [S8] but press reports bugs, slow updates and a developer reverting to .NET 9 [S9].
- B1 3: same MAUI evidence [S8][S9].
- B2 3: Uno 7 targets Android, iOS and tvOS but is a fresh major with a rebuild requirement [S11].
- C 2: mobile official plugins only partly ported, mobile CI automation missing at the 2.0 post [S14].
- D 5: Flutter 3.50.0 is current [S17]; mobile is its main use [G].
- E 4: Compose Multiplatform is Stable on Android and iOS [S18].
- F1 5: native toolkits [G].
- F2 5: same.
- G 1: no mobile target.
- H 3: mobile as A.

**6. Fit for on-device ML (llama.cpp, ONNX Runtime) and replacing Python**
- A 3: ORT C# has official Android and iOS assets [S21]; llama.cpp needs an own thin P/Invoke wrapper (LLamaSharp is desktop-only per search snippet) [G]; 5,507 Python lines and a PyTorch LaMa generator must be ported or exported [M].
- A2 3: same.
- B1 3: same libraries, same porting.
- B2 3: same.
- C 4: `ort` 2.0.0-rc.15 ships iOS and Android builds but is pre-release [S15]; llama.cpp bindings exist [G].
- D 3: via FFI or plugins [G].
- E 4: ORT ships an Android AAR and an iOS C pod [S21]; llama.cpp has `llama.android` [S22].
- F1 4: native shells call ORT's Objective-C/Java packages [S21] while the core stays managed [G].
- F2 5: no managed runtime on a phone [G].
- G 2: desktop sidecar only.
- H 3: as A.

**7. Packaging, signing, store rules**
- A 3: .NET ships to both stores; NativeAOT on iOS is supported, on Android experimental without Java interop [S19]; Apple 2.5.2 and 2.5.14 and the Play code-download rule apply [S28][S29]; Windows floor in code is 10.0.19041 [M `SubtitleOverlay.cs:6294`] while Avalonia lists Windows 10 as Tier 2 [S1].
- A2 3: same.
- B1 3: strongest mobile store tooling, no Linux package [S8].
- B2 3: same toolchain family [G].
- C 3: Tauri 2.13.0 builds exist; mobile release automation was missing at 2.0 [S14].
- D 5: first-party build paths for all six targets [G].
- E 4: Gradle/jpackage for desktop, Xcode for iOS [G].
- F1 3: four toolchains, six pipelines.
- F2 3: same.
- G 3: Electron 45 stable [S16]; desktop only.
- H 3: two pipelines for Windows.

**8. Team cost and long-term risk (one small team)**
- A 4: one language for engine, desktop UI and reader; native shims are small (Swift for ScreenCaptureKit, an Android overlay service); risk is a young mobile backend [S2][S3].
- A2 3: two UI toolkits for the same reader.
- B1 2: adoption and bug reports [S9]; Linux depends on a preview [S9].
- B2 3: new major, libraries must be rebuilt [S11].
- C 1: full rewrite, pre-release ONNX binding [S15].
- D 2: Dart rewrite or FFI plus a second renderer.
- E 2: Kotlin rewrite plus Kotlin/Native for iOS.
- F1 2: four UI codebases (Windows, Apple, Android, Linux) over one core.
- F2 2: the same plus a rewrite.
- G 1: fails the brief (three targets missing).
- H 2: two renderers, two golden suites, silent drift.

## 6. Recommendation

**Keep C#: cut the engine free of WPF and System.Drawing into a portable `net10.0` core that owns Thai segmentation (pinned ICU data plus LATTE) and a Skia plus HarfBuzz caption renderer with the bundled fonts; put Avalonia 12 on top for the desktop windows and for the reader app on iPhone, iPad and Android; write capture and overlay hosting as thin per-OS adapters (Windows P/Invoke exists, Swift for ScreenCaptureKit, X11 plus portal/PipeWire, a .NET Android overlay service); treat iOS, iPadOS and GNOME-on-Wayland as reader platforms.**

Shape (target state):

```
Tsuzuki.Core  net10.0, no System.Windows / System.Drawing.Common / Windows.*
  Thai      pinned ICU + LATTE ONNX + words_th.txt (replaces icu.dll, WinRT, Uniscribe)
  Text      HarfBuzzSharp + SkiaSharp measurer, bundled fonts only
  Render    CaptionScene -> SKCanvas (PNG goldens)
  Pipeline  LiveTranslationSession behind ports: IFrameSource, IOverlayHost, IRecognizer, ITranslator
Adapters    Win32/DXGI (exists) | macOS Swift dylib | Linux X11 + portal | Android service | iOS share/files
ML          desktop: existing Python workers kept at first; mobile: ORT + llama.cpp native
UI          Avalonia 12: settings, overlay window host, in-app reader
```

Two hedges are built in. Keep the Python workers on desktop until the core is portable, and replace them only on mobile (5,507 Python lines ported once, not twice). Make the in-app reader first-class early: iOS needs it, GNOME-on-Wayland needs it, and it is the universal fallback when an overlay or capture is impossible.

### The two strongest counter-arguments, and why they do not win

1. **"Avalonia's mobile and Wayland stacks are too young to carry three of six targets, and native shells (F1/F2) are safer."** True in part: 12.0 shipped on 2026-04-07, the Android backend was rebuilt then, Wayland is experimental, and Tier 1 covers only the newest OS versions [S1][S2][S4]; Android NativeAOT has no Java interop [S19]. It does not win because everything quality-critical (segmentation, measurement, painting) sits below Avalonia in Skia and HarfBuzz and is ours; Avalonia only supplies windows, input, settings and the reader. If the reader fails its budgets, only the shell is swapped (F1 is one weighted point behind, and ahead unweighted); the core is unchanged. The swap is a decision made with measurements at unit 7, not now.
2. **"A native core (Rust or C++, F2/C) avoids a managed runtime on phones, where memory is tightest, and gives the best capture and overlay APIs."** Memory risk is real (a 1.9 GB model, a 6 GB-GPU pressure history in `docs/plans/rust-performance-feasibility.md`). It does not win because the heavy work is already native (llama.cpp, ONNX Runtime) and the repo's own measurement found Rust no faster on its one hot kernel: 4K FP16 conversion p50 13.3 and 17.8 ms for Rust versus 15.2 and 18.0 ms for optimized C#, inside run-to-run spread [M `docs/plans/rust-performance-feasibility.md` T16 table]. A rewrite throws away 23,677 tuned lines and 24,333 check lines for no measured gain. A native core stays available for mobile only (F2) if unit 7 shows the .NET runtime itself is the memory problem.

A third objection, "keep WPF on Windows and bolt on a Skia app" (H), loses on the brief's own rule: two renderers cannot behave identically (criterion 4 = 1).

## 7. What would flip the recommendation

- **Unit 1 fails.** If pinned ICU plus LATTE cannot reproduce the graded Thai breaks (proposed gate: at most 2% of strings differ in break set, at most 0.5 px width difference at 24 px, to be fixed after the spike [G]) and a re-grade would cost more than about 4 weeks, drop "identical everywhere" for Windows and ship H (WPF kept, separate renderer elsewhere), or demote the other platforms to a lower tier.
- **Overlay hosting in Avalonia needs more native code than a shell would.** If macOS full-screen-app overlays or X11 click-through need more than roughly 300 lines of native code per OS and still misbehave, move the desktop windows to AppKit and GTK/Qt shells over the same core (F1).
- **The reader app misses mobile budgets.** If the Avalonia reader fails cold start, scroll smoothness or memory on a mid-range Android phone or a 4 GB iPhone (budgets to be set from unit 7 numbers [G]), switch mobile to SwiftUI and Compose over the core (F1 on mobile). If the .NET runtime itself is the memory problem, use a native core on mobile only (F2).
- **Avalonia's MAUI backend reaches GA with Linux and an Android overlay host** (it was Preview 1 in March 2026 [S9]): revisit A2 only if it removes a UI toolkit, not add one.
- **The product drops the desktop overlay** and becomes reader-first on every OS: Flutter (D, mobile 5, packaging 5) becomes competitive; it still costs a full rewrite, so only if the Windows engine is frozen.
- **A hard requirement for an always-on-top overlay on GNOME-on-Wayland.** No option provides it (section 3 item 1); the evidence would be a shipped GNOME Shell extension in a spike, which would be a separate JavaScript deliverable.

## 8. Migration sequence (7 to 8 units; each ends in a CI check; riskiest first)

Order logic: the identical-Thai requirement and the "no check runs off Windows" gap (I1, I4) can kill the plan for every option and are testable in one week, so they come first. The Android overlay/projection constraints (section 3 items 2 and 3) are framework-independent device facts that gate a whole target, so they come second and run in parallel. Durations are estimates [G].

| Unit | Scope | Ends in this CI check |
|---|---|---|
| **U1 (1 week) Portable Thai kernel spike** | New `net10.0` library: `ThaiWords` with pinned ICU data, LATTE and `words_th.txt` replacing `icu.dll`, WinRT `WordsSegmenter` and Uniscribe; HarfBuzzSharp measurer for width with trailing space and ink bounds; bundled fonts only. Record WPF plus Windows-segmenter output once as goldens for the Thai strings in `tests/overlay` and `tests/replay`. | `dotnet test` on ubuntu, macos and windows runners: LATTE fixture (400+ rows) exact; break sets and widths identical across all three runners (width epsilon 0.01 px); on the Windows runner, a printed and gated diff against the WPF golden (gates fixed after the spike). |
| **U2 (1 week, parallel, device) Android overlay and projection spike** | Framework-free native app: `TYPE_APPLICATION_OVERLAY` with `FLAG_NOT_TOUCHABLE`, MediaProjection frames, tests at alpha 0.8 and 1.0, with and without the overlay in the frame. | Emulator instrumented test (Linux runner with KVM [G]) writes JSON: window present in `dumpsys window`; tap reaches the app below at alpha 0.8 and not at 1.0; whether projected frames contain overlay pixels. The result fixes the cover-opacity rule and the self-capture strategy. |
| **U3 (2 weeks) Skia caption renderer** | Port CaptionPaint, DisplayLettering, ThaiFaceMatcher, CaptionStyle, InlineEmphasis (about 2.4k lines) to SkiaSharp path drawing (stroke, shadow, blur as image filters); re-measure face vectors with the new measurer. | CPU-raster PNG goldens from the replay cases compared on all three desktop runners; per-pixel tolerance set from the first run (proposed at most 0.1% of pixels over threshold [G]). |
| **U4 (3 weeks) De-WPF the pipeline** | `Tsuzuki.Core` with no `System.Windows`, `System.Drawing.Common` or `Windows.*`: Color/Rect shims (4.8k lines), Bitmap to `SKBitmap` or spans (4.6k), `SubtitleOverlay` visual tree to a scene graph (6.3k). Win32 and UIA/RawInput code moves behind ports. All 11 check projects retargeted to `net10.0`. | `check-all` (model-free part) green on ubuntu and windows runners; replay `report.json` "succeeded" unchanged against the pre-port baseline. |
| **U5 (3 weeks) Avalonia shell and Windows overlay host** | Replace `LocalWindow` (451 lines) with an Avalonia window; the overlay is an Avalonia window drawing the Skia surface, keeping the Win32 style flags through the platform handle; Python workers unchanged. Windows ships from this unit. | windows-latest smoke: app starts; overlay has layered and transparent styles; display affinity 0x11; a DXGI self-capture of the desktop contains no overlay pixels. |
| **U6 (4 weeks) macOS and Linux adapters** | macOS: Swift dylib for ScreenCaptureKit with the overlay window excluded, NSWindow click-through and level; Linux: X11 input-region click-through and ARGB visual, portal WINDOW-source capture through PipeWire; Wayland-GNOME routed to the in-app reader. | ubuntu with Xvfb and a compositor: empty input region, ARGB visual, window-capture frame free of overlay pixels. macos-latest: build plus filter-construction unit tests; a real capture needs Screen Recording permission, which hosted runners likely cannot grant [G], so it is an open gate on a self-hosted Mac. |
| **U7 (3 weeks) Mobile core and in-app reader** | ORT C# (1.32.0) for detector and recognizer, llama.cpp through its C API, the Process.Start workers behind ports; Avalonia reader for import, share sheet and files on iOS, iPadOS and Android. | Android emulator and iOS simulator jobs: fixture pages produce regions with IoU at least 0.9 and recognized text equal to the desktop golden on the fixture set; translation bridge contract tested with a small test model. Real-model quality and latency on devices stay an open gate. |
| **U8 (2 weeks) Android overlay service and release pipelines** | Overlay service from U2's rule; MSIX or installer, notarized dmg, Flatpak or AppImage, AAB, TestFlight. | CI builds signed artifacts for all six targets and runs an install smoke test on a clean VM or emulator. |

Total about 19 weeks for one or two developers [G].

## 9. Not verified (treat as open)

- Apple's documentation pages did not render, so ScreenCaptureKit's exclusion API, NSWindow click-through and level are [G]. Skiko, Flutter and Blink using HarfBuzz are [G].
- Avalonia hosting a topmost click-through window on macOS and X11 is untested; Avalonia's Android behavior when hosting inside a `WindowManager` overlay is untested.
- Whether MediaProjection can exclude an app's own overlay (FLAG_SECURE or similar) was not confirmed.
- No parity measurement between WPF and HarfBuzz was run (rules: no app or model runs); I1 and I2 predict it will not be exact.
- The cloud translator code (I8) is not in this checkout.

## 10. Source list (pages I opened)

- S1 https://docs.avaloniaui.net/docs/supported-platforms (tier table, .NET requirements, Wayland opt-in)
- S2 https://avaloniaui.net/blog/avalonia-12 (12.0, 2026-04-07)
- S3 https://github.com/AvaloniaUI/Avalonia/releases (12.2.1 2026-12-01 "Latest")
- S4 https://avaloniaui.net/blog/release-12-1 (Wayland experimental)
- S5 https://docs.avaloniaui.net/docs/app-development/window-management (no WPF-like click-through)
- S6 https://docs.avaloniaui.net/docs/platform-specific-guides/windows (HWND via `TryGetPlatformHandle`)
- S7 https://www.nuget.org/packages/Avalonia.HarfBuzz and https://www.nuget.org/packages/Avalonia.Skia (12.2.1, 2026-12-01; dependencies)
- S8 https://dotnet.microsoft.com/en-us/platform/support/policy/maui
- S9 https://theregister.com/2026/03/23/maui_linux_avalonia (2026-03-23)
- S10 https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core
- S11 https://infoq.com/news/2026/11/Uno-Platform-6-7-targets (Uno 7.0, 2026-11-16)
- S12 https://platform.uno/docs/articles/features/using-skia-desktop.html
- S13 https://docs.rs/tao/latest/tao/window/struct.Window.html (tao 0.38.0)
- S14 https://v2.tauri.app/blog/tauri-20/ and https://github.com/tauri-apps/tauri/releases (tauri 2.13.0)
- S15 https://github.com/pykeio/ort/releases (2.0.0-rc.15)
- S16 https://www.electronjs.org/docs/latest/api/browser-window and https://releases.electronjs.org/schedule
- S17 https://pub.dev/packages/window_manager (0.7.2), https://pub.dev/packages/flutter_overlay_window (1.0.2), https://docs.flutter.dev/release/release-notes (3.50.0)
- S18 https://kotlinlang.org/docs/multiplatform/supported-platforms.html and https://kotlinlang.org/docs/multiplatform/compose-compatibility-and-versioning.html (1.13.0)
- S19 https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/ (page dated 2026-12-03)
- S20 https://learn.microsoft.com/en-us/dotnet/core/compatibility/core-libraries/6.0/system-drawing-common-windows-only
- S21 https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime (1.32.0) and https://onnxruntime.ai/docs/install/
- S22 https://github.com/ggml-org/llama.cpp/tree/master/examples and `docs/build.md`
- S23 https://wayland.app/protocols/wlr-layer-shell-unstable-v1
- S24 https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.ScreenCast.html
- S25 https://developer.android.com/develop/background-work/services/fgs/service-types
- S26 https://developer.android.com/reference/android/view/WindowManager.LayoutParams
- S27 https://developer.apple.com/forums/thread/651367 (unofficial 50 MB claim, 2020)
- S28 https://developer.apple.com/app-store/review/guidelines/
- S29 https://support.google.com/googleplay/android-developer/answer/16559646?hl=en
- S30 https://learn.microsoft.com/en-us/dotnet/api/system.windows.media.textformattingmode
