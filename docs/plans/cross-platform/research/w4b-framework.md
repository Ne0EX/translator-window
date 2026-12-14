ISSUES

The facts in the brief hold. The code also has these problems for a six-platform port. Each one is proven below:

1. The app and all 14 check projects target .NET 8 (`net8.0-windows10.0.19041.0`), and .NET 8 reached end of support on 2026-11-10. [MEASURED: `src/Translumo/Translumo.csproj:7`; grep of all `*.csproj`] [SOURCED: S10]
2. Thai line breaking calls two Windows system DLLs: `icu.dll` (`ubrk_*`) and Uniscribe `usp10.dll`. [MEASURED: `SubtitleOverlay.cs:5066-5070`, `:6313-6323`; 15 ICU calls in `InlineEmphasis.cs`]
3. The Regular, Formal and Heavy Thai faces (Leelawadee UI, Tahoma, Microsoft Sans Serif, Angsana New, Cordia New) are Windows system fonts. Captions that look the same everywhere need bundled fonts instead, and that also changes today's Windows output. [MEASURED: `ThaiTypefaces.cs:17-27`; bundled OFL families in `src/Translumo/Resources/Fonts/Thai/`]
4. Caption measurement goes through WPF: 20 `FormattedText` uses in 3 files, plus a known TextBlock line-advance quirk. Any new renderer changes the widths the tuned breaker sees. [MEASURED: grep; `SubtitleOverlay.cs:4170`]
5. GDI+ `System.Drawing.Bitmap` is used in 8 engine files. It throws `PlatformNotSupportedException` outside Windows since .NET 7. [MEASURED: grep, for example 40 hits in `LiveTranslationSession.cs` and 32 in `SpatialOcr.cs`] [SOURCED: S38]
6. OCR fallbacks use Windows.Media.Ocr (WinRT) and Tesseract. [MEASURED: `SpatialOcr.cs:18-21, 75, 271`]
7. Navigation detection uses Win32 Raw Input. [MEASURED: `NavigationInputObserver.cs:62, 313-348`] Wayland, Android and iOS give an app no equivalent global input feed. [GUESS]
8. The inpainter runs on PyTorch, including FFT layers, not ONNX. No mobile target here can run it as it stands. [MEASURED: `local-ocr/inpainter.py:18-34, 122-129`]
9. Translation runs a separate `llama-server` child executable. [MEASURED: `local-model/native_server.py:1, 52`] An iOS app cannot ship executable binaries outside `Frameworks/`. [SOURCED: S33]
10. The name glossary depends on MeCab (fugashi + unidic-lite), another native dependency that must be ported for mobile. [MEASURED: `local-model/names.py:86-99`]
11. On macOS the current anti-feedback trick does not work. The overlay hides itself from OCR with `WDA_EXCLUDEFROMCAPTURE` [MEASURED: `SubtitleOverlay.cs:6294-6297`], but the macOS equivalent (`sharingType = none`) is ignored by ScreenCaptureKit. [SOURCED: S23, S34] The capturer must exclude its own windows with `SCContentFilter`. [SOURCED: S35]
12. On Android 12+, touches pass through another app's overlay only if the overlay's combined window opacity is 0.8 or less. Fully opaque source covers would block scrolling. [SOURCED: S25, S26]
13. GNOME on Wayland has no layer-shell, so no toolkit gets a standard always-on-top overlay there. [SOURCED: S37]
14. CI runs only on `windows-latest`, and every check project is `UseWPF`. No cross-platform check exists yet. [MEASURED: `.github/workflows/PR.check.yml:13`, `nightly.yml:21`; csproj grep]
15. The nightly cloud flag exists, but `src/Translumo/Cloud/` is absent in this worktree, so a nightly build here compiles no cloud code. [MEASURED: `Translumo.csproj:17-27`; directory listing] The handoff says that code lives on `implement/nightly-cloud`. [MEASURED: `docs/plans/reading-quality-tasks/implementation-handoff.md:11`]

# App architecture and UI technology for six targets

Worker w4b, 2026-12-05. Read-only review of `.cache/implement-spec/product`. No app, GPU job, model or build was run.
Labels: **[MEASURED]** means I read the code or ran a command; **[SOURCED: S#]** points to a page I opened, listed at the end; **[GUESS]** is my judgement. Every 1–5 score is a judgement (GUESS) built on the labelled evidence in the same row.

## 1. Facts from the brief, checked in code

| Brief claim | Result | Evidence |
|---|---|---|
| A single code-built window of about 450 lines | Holds: 451 lines | [MEASURED: `wc -l src/Translumo/Local/LocalWindow.cs`] |
| Caption overlay of about 6,300 lines | Holds: 6,324 lines; transparent, topmost, click-through | [MEASURED: `wc -l`; `SubtitleOverlay.cs:374, 380, 6280-6298`] |
| Engine of about 23,700 lines | Holds: 23,677 lines in 37 files | [MEASURED: `wc -l src/Translumo/Local/*.cs`] |
| Capture uses DXGI Desktop Duplication | Holds: raw COM vtable calls, FP16 `DuplicateOutput1` | [MEASURED: `DesktopDuplicationCapture.cs:387-419`] |
| Models run out of process in Python | Holds: 4,564 runtime lines (OCR) plus 943 (translation), excluding checks | [MEASURED: `wc -l` of non-check `local-ocr/*.py`, `local-model/*.py`] |
| A Thai word-segmenter ONNX model | Holds: in-process ONNX Runtime 1.20.1, already free of WPF | [MEASURED: `ThaiWordSegmenter.cs:9, 40-42`; `ThaiWordSegmenter.props`] |
| Nightly cloud flag | Flag holds; code is absent here (issue 15) | [MEASURED: `Translumo.csproj:17-27`] |
| `rust-performance-feasibility.md` | Read. T16 measured Rust only 0.2–1.9 ms faster at p50 than optimized C#, under the 20% gate, so no Rust was adopted | [MEASURED: `docs/plans/rust-performance-feasibility.md:144-176`] |
| `CONTEXT.md` | Read. The caption layer, subtitle overlay and overwrite, and source covers are separate concepts | [MEASURED: `CONTEXT.md:100-123`] |

How much of the code is tied to Windows:
- 15 files totalling 15,300 lines import `System.Windows.Media`. [MEASURED: grep plus `wc -l`]
- Only 3,875 engine lines have no WPF, GDI+ or P/Invoke reference at all. [MEASURED: grep script over `Local/*.cs`]
- The checks add 24,333 C# lines, all on WPF or WinForms today. [MEASURED: `wc -l tests/**/*.cs`; csproj]
- Model sizes: the Hy-MT2 Q8_0 GGUF is 1,908,528,192 bytes; the manga-ocr FP16 encoder is 171.8 MB; LaMa is 204.5 MB. [MEASURED: `ls -la models/...`]

## 2. Framework status today

| Framework | Current release | Where it stands | Source |
|---|---|---|---|
| Avalonia | 12.2.1 (2026-12-01) | v12 released 2026-04-07. Native Wayland arrived in 12.1 as an experimental opt-in. Mobile is "experimental" on NuGet, yet the docs list Android 16 and iOS 26 as Tier 1. | [SOURCED: S1, S2, S3, S4] |
| .NET MAUI | .NET 10 LTS and .NET 11 STS (GA 2026-11-10) | Android, iOS, Mac Catalyst, Windows. No Linux. | [SOURCED: S8, S10] |
| Uno Platform | 7.0 (InfoQ, 2026-11-16) | Skia on every target; native rendering retired. Linux X11 plus an opt-in Wayland host. | [SOURCED: S11, S12, S13] |
| Tauri | 2.13.0 (2026-11-28) | Stable v2, with mobile fixes still landing. | [SOURCED: S14] |
| Flutter | 3.50.0 (notes updated 2026-11-23) | The desktop multi-window API is on the main channel only, behind an experimental flag (2026-08-24). | [SOURCED: S17, S18] |
| Compose Multiplatform | 1.13.0 | Android, iOS 14+, macOS, Windows, Linux. Desktop runs on a JDK. | [SOURCED: S21] |
| Electron | 45.6.1 (2026-12-03) | Desktop only. | [SOURCED: S24] |
| ONNX Runtime (NuGet) | 1.32.0 (2026-11-13) | Ships net-android, net-ios and maccatalyst assets. | [SOURCED: S29] |

## 3. Scores

Scale: 1 is poor and 5 is best.
- **OV**: desktop overlay (transparent, click-through, always on top, Wayland included).
- **CAP**: access to each OS's screen-capture API.
- **REUSE**: how much of the C# engine survives, against rewrite cost.
- **TEXT**: identical Thai shaping and measurement on every platform.
- **MOB**: mobile maturity today.
- **ML**: fit for on-device llama.cpp and ONNX Runtime, including replacing Python on mobile.
- **PKG**: packaging, signing and store rules.
- **TEAM**: team cost and long-term risk.

Weighting: TEXT and TEAM count twice, because the brief makes them hard constraints (identical layout on every platform; one small team). The maximum is 50.

### (a1) Keep C#; Avalonia 12 on all six targets
| | Score | Why |
|---|---|---|
| OV | 3 | Avalonia supports the Transparent level on Windows and macOS, and on Linux depending on the compositor. Its native handle lets the existing 19-line click-through and capture-exclusion code carry over. [SOURCED: S5] [MEASURED: `SubtitleOverlay.cs:6280-6298`] The Wayland backend is experimental and documents no layer-shell. [SOURCED: S2] |
| CAP | 4 | The DXGI code is plain P/Invoke and moves unchanged. [MEASURED: `DesktopDuplicationCapture.cs`] .NET for macOS binds `SCContentFilter`, including the Exclude option. [SOURCED: S35] Linux needs our own portal and PipeWire client. [GUESS] |
| REUSE | 5 | All 23,677 engine lines and 24,333 check lines stay in C#. The rewrite is limited to the WPF and GDI+ parts. [MEASURED] Avalonia has WPF-like `FormattedText`, `Geometry` and `DrawingContext` types. [GUESS] |
| TEXT | 5 | Avalonia's `ITextShaperImpl` is `HarfBuzzTextShaper`, backed by HarfBuzzSharp, and draws through Skia. [SOURCED: S6] With bundled fonts, every OS gets the same shaper and the same font bytes. |
| MOB | 3 | Android 16 and iOS 26 are Tier 1. [SOURCED: S4] v12 rebuilt Android: 460 ms NativeAOT startup and 120 FPS scrolling. [SOURCED: S1] NuGet still calls mobile "experimental". [SOURCED: S3] |
| ML | 4 | ONNX Runtime's official NuGet covers iOS and Android [SOURCED: S29] and is already used in process. [MEASURED: `ThaiWordSegmenter.cs:42`] llama.cpp ships an iOS XCFramework and an NDK build [SOURCED: S30, S31], called here through P/Invoke. [GUESS] |
| PKG | 4 | iOS and Android require .NET 10, and desktop needs .NET 8 or later. [SOURCED: S4] NativeAOT on iOS is documented for .NET apps. [SOURCED: S9] |
| TEAM | 4 | One language the team already ships. Avalonia is a smaller vendor whose oldest OS versions get commercial-only support. [SOURCED: S4] |
| **Total** | **32 → 41 weighted** | |

### (a2) C#; Avalonia on desktop, MAUI on mobile
| | Score | Why |
|---|---|---|
| OV | 3 | Same desktop as a1. |
| CAP | 4 | Same as a1. Android MediaProjection is a standard SDK API. [SOURCED: S27] |
| REUSE | 5 | Same C# engine. [MEASURED] |
| TEXT | 3 | MAUI controls use each platform's own text stack. [GUESS] Identical captions need a SkiaSharp + HarfBuzzSharp canvas on mobile, so two caption renderers must stay equal. [GUESS] |
| MOB | 4 | Microsoft-supported on Android and iOS. [SOURCED: S8] CoreCLR is the default MAUI runtime in .NET 11. [SOURCED: S10] |
| ML | 4 | Same as a1. [SOURCED: S29] |
| PKG | 4 | Same as a1. [SOURCED: S9] |
| TEAM | 3 | Two UI frameworks for one small team. [GUESS] |
| **Total** | **30 → 36** | |

### (b1) .NET MAUI on all targets
| | Score | Why |
|---|---|---|
| OV | 1 | No Linux target; macOS only through Mac Catalyst. [SOURCED: S8] Linux through Avalonia's MAUI backend was a preview built on .NET 11. [SOURCED: S7] |
| CAP | 3 | Mac Catalyst gets `SCContentFilterOption` from maccatalyst18.2. [SOURCED: S35] Linux has nothing. |
| REUSE | 5 | C# engine kept. [MEASURED] |
| TEXT | 2 | Native-control text is DirectWrite on Windows, CoreText on Apple and the platform stack on Android. [GUESS] |
| MOB | 4 | First-party mobile support. [SOURCED: S8, S10] |
| ML | 4 | Same ONNX Runtime packages. [SOURCED: S29] |
| PKG | 3 | No Linux packaging story. [SOURCED: S8] |
| TEAM | 3 | Microsoft-backed, but one of the six targets is missing. [SOURCED: S8] |
| **Total** | **25 → 30** | |

### (b2) Uno Platform 7 on all targets
| | Score | Why |
|---|---|---|
| OV | 2 | Linux X11 plus an opt-in Wayland host. Neither documents transparency or layer-shell. [SOURCED: S12, S13] |
| CAP | 4 | Same .NET bindings as a1. [SOURCED: S35] |
| REUSE | 5 | C# kept, but the WinUI XAML dialect is further from WPF than Avalonia is. [GUESS] |
| TEXT | 4 | Every target renders through Skia [SOURCED: S11], and the repo has HarfBuzz shaping code (`Uno.UI.Composition.Managed/HarfBuzzShapingOptions.cs`). [MEASURED: `gh search code`] Whether every target uses it is a GUESS. |
| MOB | 4 | Long-standing mobile targets, but Skia rendering on mobile is new as the only renderer in 7.0. [SOURCED: S11] |
| ML | 4 | Same as a1. [SOURCED: S29] |
| PKG | 4 | `net10.0` targets by default. [SOURCED: S11] |
| TEAM | 3 | Vendor risk similar to Avalonia's, with an API less familiar to this team. [GUESS] |
| **Total** | **30 → 37** | |

### (c) Rust core with Tauri 2 shells
| | Score | Why |
|---|---|---|
| OV | 3 | `setIgnoreCursorEvents`, `setAlwaysOnTop` and `setContentProtected` exist. Wayland behaviour is not documented. [SOURCED: S15] |
| CAP | 3 | No capture API is built in; each OS needs a crate or plugin. [GUESS] |
| REUSE | 1 | Rewrites 23,677 engine and 24,333 check lines. This repo's own Rust trial found no material gain over C#. [MEASURED: `rust-performance-feasibility.md:156-176`] |
| TEXT | 2 | The UI runs in each OS's own webview, so the text engine differs per OS. [GUESS] |
| MOB | 3 | Mobile is stable and active (2.13.0) [SOURCED: S14], but an Android overlay service window needs a native plugin. [GUESS] |
| ML | 5 | C and C++ runtimes link natively from Rust. [GUESS] |
| PKG | 4 | macOS private APIs are always enabled since 2.12.1 [SOURCED: S16]; what that means for the Mac App Store is a GUESS. |
| TEAM | 2 | Two new languages (Rust plus web) for a C# team. [GUESS] |
| **Total** | **23 → 27** | |

### (d) Flutter
| | Score | Why |
|---|---|---|
| OV | 2 | The windowing API is main-channel only and experimental. [SOURCED: S18] |
| CAP | 2 | A platform channel per OS. [GUESS] |
| REUSE | 1 | A Dart rewrite, or an FFI core, which turns this into option (f). [GUESS] |
| TEXT | 5 | SkParagraph with ICU on every platform [SOURCED: S19], shaping through HarfBuzz. [SOURCED: S20] |
| MOB | 5 | The most proven cross-platform mobile UI [GUESS]; release 3.50.0. [SOURCED: S17] |
| ML | 3 | FFI to the C APIs; no official ONNX Runtime package for Dart. [GUESS] |
| PKG | 4 | Mature store tooling. [GUESS] |
| TEAM | 2 | A new language, and a weak desktop overlay. [GUESS] |
| **Total** | **24 → 31** | |

### (e) Kotlin Multiplatform with Compose Multiplatform
| | Score | Why |
|---|---|---|
| OV | 2 | The layer-shell request was moved to YouTrack and the GitHub issue shows no outcome. [SOURCED: S22] Overlays go through AWT and JNA. [GUESS] |
| CAP | 2 | JNI or JNA per OS. [GUESS] |
| REUSE | 1 | A Kotlin rewrite. |
| TEXT | 3 | Skia on desktop and iOS [GUESS]. Android uses Jetpack Compose [SOURCED: S21], which sits on Minikin and HarfBuzz [SOURCED: S39], a different line-breaking and measuring code path. [GUESS] |
| MOB | 4 | iOS 14+ is a supported target. [SOURCED: S21] |
| ML | 3 | JNI or cinterop to the runtimes. [GUESS] |
| PKG | 3 | Packaging native distributions needs JDK 17+ and bundles a JVM. [SOURCED: S21] |
| TEAM | 2 | A rewrite in a new language. |
| **Total** | **20 → 25** | |

### (f1) C# NativeAOT core with native shells (WPF, AppKit/SwiftUI, Jetpack Compose, GTK4)
| | Score | Why |
|---|---|---|
| OV | 5 | First-party window APIs on each OS. GTK4 with gtk4-layer-shell covers wlroots, KDE and COSMIC. [SOURCED: S37] |
| CAP | 5 | Direct native capture APIs. [SOURCED: S27, S35, S36] |
| REUSE | 4 | The engine is reused through a C ABI, but there are four new UI codebases. NativeAOT on iOS is documented [SOURCED: S9]; on Android it is a GUESS. |
| TEXT | 3 | Native text stacks differ per shell, unless the core emits HarfBuzz glyph runs that every shell draws itself. [GUESS] |
| MOB | 5 | Native mobile UI. [GUESS] |
| ML | 5 | Any runtime fits. [GUESS] |
| PKG | 4 | Standard native toolchains. [GUESS] |
| TEAM | 1 | Five UI stacks in four languages. [GUESS] |
| **Total** | **32 → 36** | |

The f2 variant, a Rust or C++ core with the same shells, scores REUSE 1, for a total of 29 → 33.

### (g) Electron on desktop only, with the .NET engine as a sidecar process
| | Score | Why |
|---|---|---|
| OV | 4 | `setIgnoreMouseEvents` works on X11 and Wayland. `setAlwaysOnTop` is not supported on Wayland. Content protection uses `WDA_EXCLUDEFROMCAPTURE` on Windows but is ignored by ScreenCaptureKit on macOS. [SOURCED: S23] |
| CAP | 3 | The FP16 DXGI path needs a native addon. [MEASURED: `rust-performance-feasibility.md:149-152`] |
| REUSE | 2 | The engine survives as a sidecar, but layout must move into the renderer. [GUESS] |
| TEXT | 4 | Chromium shapes with HarfBuzz on every desktop. [GUESS] |
| MOB | 1 | No mobile, so a second stack is needed. |
| ML | 3 | Sidecars work on desktop only. [GUESS] |
| PKG | 3 | Large bundles. [GUESS] |
| TEAM | 2 | Two stacks in total. [GUESS] |
| **Total** | **22 → 28** | |

## 4. Ranking (weighted, out of 50)

| Rank | Option | Raw /40 | Weighted /50 |
|---|---|---|---|
| 1 | (a1) C# + Avalonia everywhere | 32 | **41** |
| 2 | (b2) C# + Uno Platform 7 | 30 | 37 |
| 3 | (a2) C# + Avalonia on desktop, MAUI on mobile | 30 | 36 |
| 3 | (f1) C# NativeAOT core + native shells | 32 | 36 |
| 5 | (f2) Rust/C++ core + native shells | 29 | 33 |
| 6 | (d) Flutter | 24 | 31 |
| 7 | (b1) MAUI everywhere | 25 | 30 |
| 8 | (g) Electron, desktop only | 22 | 28 |
| 9 | (c) Rust + Tauri 2 | 23 | 27 |
| 10 | (e) KMP + Compose Multiplatform | 20 | 25 |

Without weighting, a1 and f1 tie at 32. The two stated constraints, identical text and one small team, break the tie. [GUESS]

## 5. Recommendation

Keep the C# engine and pull it into a UI-free .NET 10 core, then use Avalonia 12 as the one UI and caption renderer on all six targets:
- Caption measurement in the core uses HarfBuzz with bundled fonts.
- Capture and overlay windows go through small native adapters per OS.
- On mobile, in-process ONNX Runtime and llama.cpp replace the Python workers.

What this looks like on each platform:
- **Windows**: today's DXGI capture plus the Win32 overlay code, now behind an Avalonia window handle. [MEASURED + SOURCED: S5]
- **macOS**: ScreenCaptureKit, with `SCContentFilter` excluding the app's own windows [SOURCED: S35], and an NSWindow overlay that ignores mouse events. [GUESS]
- **Linux**: portal ScreenCast with persisted restore tokens [SOURCED: S36]. The overlay uses an X11 input shape, or layer-shell on KDE and wlroots. On GNOME Wayland, fall back to XWayland or an in-app reader mode. [GUESS; SOURCED: S37]
- **Android**: MediaProjection inside a foreground service. Single-app capture is the default, which leaves our overlay out of the frame [SOURCED: S27]. Captions are drawn in small `TYPE_APPLICATION_OVERLAY` windows, one per caption, so touches elsewhere reach the reader. Any pass-through cover stays at 0.8 opacity or less. [SOURCED: S25] [GUESS on the per-caption window design]
- **iPad and iPhone**: an in-app reader fed by Files, the share sheet and later a Safari extension. Everything runs in process, because a helper executable cannot ship. [SOURCED: S33]

**Counter-argument 1: Avalonia's mobile support is still young.** NuGet calls it "experimental", and Flutter or native code is far more proven on phones. [SOURCED: S3]
Why it does not win:
- The mobile UI is small: a reader, a library and settings.
- The asset is the 23,677-line engine and its 24,333 lines of checks. [MEASURED] Flutter would force a rewrite of both, or an FFI core, which is option f.
- Avalonia 12 lists Android 16 and iOS 26 as Tier 1. [SOURCED: S4]
- If it fails, the same core drops into Uno or MAUI on mobile (b2/a2) without touching the engine.

**Counter-argument 2: native shells (f1) give the best overlay and capture integration, and still reuse C# through NativeAOT.**
Why it does not win:
- The overlay is a drawing surface plus about 20 lines of window flags per OS [MEASURED: `SubtitleOverlay.cs:6280-6298`]. Any toolkit with a native handle reaches the same flags.
- Native shells mean five UI codebases in four languages.
- They also bring four text stacks, which breaks identical layout unless we write a glyph-run renderer per shell anyway. [GUESS]

(A third argument, "rewrite in Rust for speed", is already settled by this repo's own measurement. [MEASURED: `rust-performance-feasibility.md:170-176`])

## 6. Evidence that would change the recommendation

- **Unit 1 shows HarfBuzz widths cannot be brought close to the graded WPF output, and the graders prefer WPF.** Identical layout across OSes is then lost anyway. Keep WPF on Windows and take f1 for the rest.
- **Unit 2 shows the pipeline does not fit phone memory** (the Q8 model alone is 1.9 GB [MEASURED]). Mobile becomes an opt-in cloud product or a companion app. A thin native mobile shell (f1 on mobile) then costs about the same as a1.
- **Avalonia cannot render inside an Android overlay window, or Avalonia iOS shows blocking defects.** Switch mobile to a2 or b2 and keep the core.
- **Avalonia's licence or support changes for the worse.** Uno (b2) is the nearest C# fallback.
- **Linux is dropped as a target.** MAUI's first-party support (b1) becomes competitive, though its text still differs per OS.

## 7. Migration sequence (riskiest unknown first; each unit ends in a CI check)

**U1. Thai measurement parity spike (one week).**
- Risk tested: can one HarfBuzz path reproduce the tuned WPF widths, identically on every OS?
- Work: write a net10.0 console tool that loads the bundled OFL families plus one bundled replacement for Leelawadee UI and Tahoma.
  - Its input is the caption strings already in the replay fixtures.
  - It enumerates line-break candidates with LATTE, whose code is already UI-free. [MEASURED: `ThaiWordSegmenter.cs`]
  - It measures each candidate line with HarfBuzzSharp and SkiaSharp. On Windows it also measures with WPF `FormattedText` using the same font files.
- CI: a windows / ubuntu / macos matrix. The job fails if the HarfBuzz JSON differs by even one byte between OSes. The Windows job uploads the WPF-versus-HarfBuzz delta (p50, p95 and maximum px per size).
- Agree the acceptance threshold with the grader before the run, as this repo's benchmark notes require. [MEASURED: `rust-performance-feasibility.md:139-140`]

**U2. Mobile model-runtime spike.**
- Work: .NET Android and iOS test hosts that run, on fixture crops:
  - comic-text-detector and manga-ocr through ONNX Runtime, with the XNNPACK or QNN execution provider (NNAPI is deprecated) [SOURCED: S28]
  - LATTE
  - Hy-MT2 through libllama
  - an attempted LaMa export to ONNX (the FFT layers are the risk). [MEASURED: `inpainter.py`]
- CI: an Android emulator job and an iOS simulator job. Outputs must equal the Python workers' recorded outputs: exact text under greedy decoding, boxes within 1 px. Peak memory is logged. Real-device latency runs as a separate, non-blocking device-farm job. [GUESS: farm availability]

**U3. Extract the core and move to .NET 10.**
- Create `Core` (net10.0, no WPF):
  - replace GDI+ bitmaps with a BGRA buffer
  - use the U1 measurer instead of `FormattedText`
  - use a bundled line breaker instead of `icu.dll` and `usp10`
  - put Windows OCR and Tesseract behind an interface.
- The WPF app consumes `Core`, and the Python workers stay unchanged on desktop.
- CI: the existing check suite stays green on windows-latest. The `Core` replay-layout JSON is byte-identical on ubuntu and macos.
- Caption changes go through the repo's grading workflow. [MEASURED: `AGENTS.md` workflow triggers]

**U4. Avalonia shell on Windows.**
- Replace `LocalWindow` and the WPF rendering half of `SubtitleOverlay` with Avalonia. Reuse the Win32 click-through and `WDA` code through `TryGetPlatformHandle`. Keep the WPF build behind a flag until grading shows parity.
- CI:
  - Avalonia.Headless renders the replay scenes and checks pixel hashes against goldens.
  - A windows-latest test asserts the overlay's extended styles and display affinity `0x11`.
  - A DXGI frame must contain no overlay pixels.

**U5. macOS and Linux adapters.**
- macOS: ScreenCaptureKit with own-window exclusion, plus the NSWindow overlay.
- Linux:
  - capture through the portal and PipeWire
  - X11 overlay with an empty input shape and the "above" state
  - layer-shell where the compositor offers it
  - caption-rectangle masking of captured frames, because Linux capture cannot exclude windows
- Navigation detection falls back to frame differences where no global input feed exists.
- CI:
  - macos-latest asserts the window flags and that the content filter excludes the overlay's window ID.
  - ubuntu-latest runs under headless sway with the wlroots portal and asserts an empty input region and masked frames.
  - Whether hosted runners allow screen capture at all is a GUESS; fall back to a self-hosted runner.

**U6. Android.**
- Avalonia.Android app with a MediaProjection foreground service (consent each session; Android 14 type declaration) [SOURCED: S27], per-caption overlay windows [SOURCED: S25], and in-process ONNX Runtime plus libllama.
- CI: an emulator instrumentation test:
  - a tap outside the captions reaches a test reader activity
  - a fixture page renders captions whose layout JSON equals the desktop golden.

**U7. iPad and iPhone reader.**
- Avalonia.iOS reader: import from Files and the share sheet (the extension only hands the image over), ONNX Runtime with the CoreML provider [SOURCED: S29], the llama XCFramework [SOURCED: S31], and NativeAOT. [SOURCED: S9]
- CI: a simulator UI test imports a fixture page, compares its layout JSON with the desktop golden and logs memory. Metal performance runs as a non-blocking device-farm job.

**U8. Packaging and stores.**
- Targets:
  - Windows: MSIX with Authenticode
  - macOS: a notarized Developer ID build with Screen Recording text
  - Linux: Flatpak, which uses the portals natively
  - Android: an AAB declaring `SYSTEM_ALERT_WINDOW` and the mediaProjection foreground-service type
  - iOS: TestFlight
- Model weights ship or download as data, not code. App Store rule 2.5.2 forbids downloading executable code. [SOURCED: S32] Treating weights as data is a GUESS.
- CI: every pipeline produces a signed artifact. A smoke install starts the app with `--self-check` on Windows, macOS, an Ubuntu container, the Android emulator and the iOS simulator.

**Open gates outside CI:**
- blind Thai grading after the font switch (U1, U3, U4)
- live reads on each OS (these need the user's approval)
- performance on real phones
- App Store and Play review.

## Sources opened (2026-12-05)
- S1 https://avaloniaui.net/blog/avalonia-12 (2026-04-07)
- S2 https://avaloniaui.net/blog/release-12-1 (2026-07-08)
- S3 https://www.nuget.org/packages/Avalonia (12.2.1, 2026-12-01)
- S4 https://docs.avaloniaui.net/docs/supported-platforms (undated)
- S5 https://docs.avaloniaui.net/docs/platform-specific-guides/windows (undated)
- S6 https://github.com/AvaloniaUI/Avalonia/blob/master/src/HarfBuzz/Avalonia.HarfBuzz/HarfBuzzTextShaper.cs (master)
- S7 https://theregister.com/2026/03/23/maui_linux_avalonia (2026-03-23)
- S8 https://learn.microsoft.com/en-us/dotnet/maui/supported-platforms (updated 2026-09-16)
- S9 https://learn.microsoft.com/en-us/dotnet/maui/deployment/nativeaot (updated 2026-12-02)
- S10 https://infoq.com/news/2026/11/dotnet-11-release (2026-11-17)
- S11 https://infoq.com/news/2026/11/Uno-Platform-6-7-targets (2026-11-16, Uno 7.0)
- S12 https://platform.uno/docs/articles/features/using-skia-desktop.html (undated)
- S13 https://github.com/unoplatform/uno/blob/master/doc/articles/features/using-wayland.md (master)
- S14 https://v2.tauri.app/release/ (2.13.0, 2026-11-28)
- S15 https://v2.tauri.app/reference/javascript/api/namespacewindow/
- S16 https://v2.tauri.app/reference/config/
- S17 https://docs.flutter.dev/release/release-notes (updated 2026-11-23)
- S18 https://flutter.dev/blog/desktop-windowing-apis (2026-08-24)
- S19 https://github.com/flutter/flutter/blob/master/engine/src/flutter/txt/src/skia/paragraph_builder_skia.cc
- S20 https://github.com/google/skia/blob/main/modules/skparagraph/src/OneLineShaper.cpp
- S21 https://kotlinlang.org/docs/multiplatform/compose-compatibility-and-versioning.html (CMP 1.13.0)
- S22 https://github.com/JetBrains/compose-multiplatform/issues/4518 (closed 2024-09-23)
- S23 https://www.electronjs.org/docs/latest/api/browser-window
- S24 https://releases.electronjs.org/ (45.6.1, 2026-12-03)
- S25 https://developer.android.com/about/versions/12/behavior-changes-all
- S26 https://developer.android.com/privacy-and-security/risks/tapjacking
- S27 https://developer.android.com/media/grow/media-projection
- S28 https://developer.android.com/ndk/guides/neuralnetworks/migration-guide
- S29 https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime (1.32.0, 2026-11-13)
- S30 https://github.com/ggml-org/llama.cpp/blob/master/docs/android.md
- S31 https://raw.githubusercontent.com/ggml-org/llama.cpp/master/docs/xcframework.md
- S32 https://developer.apple.com/app-store/review/guidelines/
- S33 https://docs.python.org/3/using/ios.html (3.15.2 docs)
- S34 https://developer.apple.com/forums/thread/792152 (DTS reply, Jul 2025)
- S35 https://github.com/dotnet/macios/blob/main/src/ScreenCaptureKit/SCContentFilter.cs (main)
- S36 https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.ScreenCast.html (interface v6)
- S37 https://github.com/wmww/gtk4-layer-shell
- S38 https://learn.microsoft.com/en-us/dotnet/core/compatibility/core-libraries/6.0/system-drawing-common-windows-only (updated 2025-12-03)
- S39 https://android.googlesource.com/platform/frameworks/minikin/+/refs/heads/main/libs/minikin/LayoutCore.cpp

Not checked:
- Qt
- whether Avalonia can render inside an Android overlay window
- iOS per-app memory limits for a 1.9 GB model
- the Compose Multiplatform iOS "stable since 1.8.0" blog post, which returned 403; I relied on S21 instead
- any real overlay behaviour, because no app was run.
