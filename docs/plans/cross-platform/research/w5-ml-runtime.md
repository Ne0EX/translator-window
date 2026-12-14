ISSUES

Worker 5, slice: portability of the model pipeline to macOS, Linux, Android, iPhone, iPad. Date of research: 2026-12-05.

Label legend. `[M path:line]` = MEASURED (I read the code or a repository document; paths are relative to `.cache/implement-spec/product`). `[S n]` = SOURCED (page n in the Sources section, which I opened; its date or version is given there). `[G]` = GUESS. `[G-snip]` = GUESS resting on a search-result snippet only; I did not open the page. Short names: `implementation-handoff.md` = `docs/plans/reading-quality-tasks/implementation-handoff.md`; `live-gpu-bottleneck.md` = `docs/plans/reading-quality-tasks/implementation-evidence/live-gpu-bottleneck.md`; `QUALITY.md` = `local-model/QUALITY.md`.

## Provable issues (each blocks or taxes a port)

1. LaMa inpainting runs only in PyTorch and uses FFT layers (`torch.fft.rfftn`/`irfftn`). There is no non-PyTorch production path. [M local-ocr/inpainter.py:18-34,120-131] The repo's own handoff says the FFT layers do not run on phone NPUs and the only FFT-free variant has face-only weights. [M docs/plans/reading-quality-tasks/implementation-handoff.md:448,421-422] The ONNX export the repo benchmarked scores worse on screentone (0.80-0.82 vs 0.88-0.92) and is slower on CPU (2.1 s vs 1.2 s per crop). [M docs/plans/reading-quality-tasks/implementation-evidence/live-gpu-bottleneck.md:96-102]
2. The OCR frame transport is a Windows-only named memory mapping. `mmap.mmap(-1, length, tagname=name, ...)` has no `tagname` on Unix, and the name regex is `Local\TranslumoOcr-...`. [M local-ocr/worker.py:30,963] [S 29] Only the base64 PNG path is portable, and the README measures the mapping path at 47 ms vs 351 ms for transport. [M local-ocr/README.md:22-25]
3. Hard-coded Windows paths in the model path: `llama-server.exe` [M local-model/worker.py:35], the torch DLL folder `Lib/site-packages/torch/lib` [M local-model/worker.py:82; local-ocr/onnx_recognizer.py:90], `ctypes.WinDLL("cudnn64_9.dll")` [M local-ocr/onnx_recognizer.py:110], Windows-only native provisioning (zip assets, `EnumProcesses`) [M local-model/provision_native.py:24-37,125-178], and PowerShell-only setup scripts [M local-model/setup.ps1:1, local-ocr/setup.ps1:1].
4. No execution-provider abstraction. The detector picks CUDA or CPU only [M local-ocr/worker.py:626-639]. The manga-ocr recognizer binds decoder caches to the literal device `"cuda"` and uses FP16 graphs only for CUDA [M local-ocr/onnx_recognizer.py:146-150,226,359]. CoreML, OpenVINO, MIGraphX, QNN or WebGPU need code, not config.
5. Q8_0 is the only Hy-MT2 quantisation that passed the project's meaning gate. Q4_K_M and Q6_K were rejected. [M local-model/QUALITY.md:166-169,207-219] The smaller files that make phones easy are therefore blocked until a JA/TH regrade. Backend numerics also matter: the same-release Vulkan build changed a protected meaning ("father to child" became "father to student") even with one slot. [M docs/implementation-plan.md:362-365] Every new backend (Metal, Vulkan, OpenCL, Hexagon, LiteRT int8, MLX) needs its own grade.
6. `comictextdetector` code adaptation and weights are GPL-3.0. [M local-ocr/LICENSE.comic-text-detector:1; local-ocr/README.md:83-90] Whether GPL-3.0 can ship in an App Store or Play build is a legal question I did not research. [G]
7. No cross-platform lock of the OCR stack. `local-ocr/requirements.txt` omits onnxruntime and torch, which `setup.ps1` installs imperatively. [M local-ocr/requirements.txt:1-8; local-ocr/setup.ps1:7-21] Three different CUDA runtimes are pinned together: llama.cpp CUDA 12.4 [M local-model/provision_native.py:26], llama-cpp-python wheel cu125 [M local-model/setup.ps1:21], torch 2.6.0+cu126 [M local-ocr/setup.ps1:10].
8. Version drift. The repo pins llama.cpp b11146 [M local-model/provision_native.py:21], onnxruntime-gpu 1.23.2 [M local-ocr/setup.ps1:12] and C# ORT 1.20.1 [M src/Translumo/Local/ThaiWordSegmenter.props:5]. Current: llama.cpp v1.1.1 / b13007 [S 1], ORT 1.32.0 [S 12], and the 1.32.0 mobile NuGet targets only net9.0-android35.0 and net9.0-ios18.0 [S 30] while the app is net8.0 [M src/Translumo/Translumo.csproj:7].
9. The translator has a successor. Hy-MT3 was open-sourced on 2026-11-24 and the Hy-MT2 GGUF card now tells readers to use it; the Hy-MT3 README states no licence. [S 9] [S 7]
10. CPU-only translation speed is unmeasured in the repo. The only statement is "substantially slower". [M docs/releases/0.1.0.md:64] I grepped `docs/` for CPU translation timings and found none.
11. The Thai name glossary needs MeCab/UniDic through `fugashi` and `unidic-lite`, a native dependency outside the ONNX and llama.cpp plan. [M local-model/names.py:84-115; local-model/requirements.txt:6-7]
12. Mobile OS limits that bite this pipeline are listed under Risks (iPadOS 26.4-26.5 halved per-app memory, 50 MB broadcast extension, no iPhone background GPU, NNAPI deprecated, QNN prebuilt Windows-only, Play 16 KB pages).

## Model inventory

Production Python is 5,507 lines: local-ocr 4,564 (worker 3,086, cleaning 275, lettering 350, ownership 231, onnx_recognizer 379, inpainter 158, manga_recognizer 85) and local-model 943 (worker 465, native_server 242, names 127, vocabulary 109). [M `wc -l` of those files] The check scripts are extra.

| # | Model / asset | Format | Size | Runtime today | Device | Loaded where | Licence |
|---|---|---|---|---|---|---|---|
| 1 | Hy-MT2-1.8B Q8_0 (translator) | GGUF, rev a0c709d9 | 1,908,528,192 B [M local-model/attribution/ATTRIBUTION.md:5]; HF lists 1.91 GB [S 7] | Preferred: llama.cpp b11146 `llama-server` child, CUDA 12.4, 4 slots x 2,048 ctx, flash-attn, q8_0 KV, `--n-gpu-layers 99`, `--load-mode none` [M local-model/native_server.py:50-63; local-model/attribution/NATIVE-RUNTIME.md:5-8]. Fallback: llama-cpp-python 0.3.35, n_ctx 2048 [M local-model/worker.py:86-96] | GPU (CUDA) else CPU. Device-wide cost 2.23 GB [M docs/plans/reading-quality-tasks/implementation-handoff.md:441]; CUDA model buffer 1,815 MiB, host token-embedding buffer 251 MiB [M local-model/QUALITY.md:197-199]; KV 272 MiB with q8_0 (512 MiB at f16) [M local-model/QUALITY.md:225-227] | `native_server.py:45-87`, `worker.py:58-104`; provisioning `provision.py:8-13` | Apache-2.0, no territory clause [M local-model/attribution/LICENSE-APACHE-2.0.txt:1-5] |
| 2 | comic-text-detector (blocks head) | ONNX, YOLOv5s head, input 1024x1024, out `blk [1,64512,7]` | 29,127,212 B pruned; full graph 94,669,756 B [M local-ocr/README.md:92-96] | ONNX Runtime 1.23.2 (GPU wheel on CUDA setups, CPU wheel otherwise) [M local-ocr/setup.ps1:7-21]; CUDA EP with 2 GiB cap and arena shrink, CPU EP fallback [M local-ocr/worker.py:121-141,626-639] | CUDA when present, else CPU. CPU median 282 ms (blocks graph); on GPU ~0.1 GB between pages, 0.76 GB briefly [M local-ocr/README.md:101,173-176]; device-wide 0.49 GB with first pages [M implementation-handoff.md:441] | `Detector.__init__` `local-ocr/worker.py:111-123`; the full graph (seg/det heads) loads lazily for ownership [M local-ocr/worker.py:126-141] | GPL-3.0 code+weights [M local-ocr/LICENSE.comic-text-detector:1] |
| 3 | manga-ocr-base (Japanese recognizer) | HF PyTorch `pytorch_model.bin`, exported to ONNX: `encoder_model`, `decoder_init`, `decoder_with_past` (opset 17, dynamic axes) plus `_fp16` set for CUDA | 444 MB `pytorch_model.bin` [S 27]; ONNX sizes not stated in the repo; the FP16 set freed 639 MiB GPU vs FP32 [M local-ocr/README.md:133-135] | ONNX Runtime: CUDA EP FP16 with IO binding, caches kept on device; CPU EP FP32 fallback; beam search (4 beams, 300 tokens) is hand-written NumPy [M local-ocr/onnx_recognizer.py:15-17,65-150,250-298]. Torch+transformers 4.57.6 fallback [M local-ocr/manga_recognizer.py:12-85; local-ocr/requirements.txt:7] | GPU 0.51 GB device-wide [M implementation-handoff.md:441]; batch 8 on CUDA, 4 on CPU [M onnx_recognizer.py:353] | Lazy: `local-ocr/worker.py:3022-3030` | Apache-2.0 [M local-ocr/MANGA-ATTRIBUTION.md:3] |
| 4 | LaMa big-lama manga weights (`lama_large_512px.ckpt`, dreMaz) | PyTorch pickle state dict | 205 MB [S 27] | PyTorch 2.6.0 (+cu126 on CUDA setups) with `torch.fft` [M local-ocr/inpainter.py:18-34,120-131; local-ocr/setup.ps1:10,16] | CUDA when `torch.cuda.is_available()`, else CPU. 512 px max side. GPU 0.20 GB resident + 0.76 GB working (released per page) [M implementation-handoff.md:441-443]; +1.3 GB extra at 512, +2.9 GB at 1024 [M live-gpu-bottleneck.md:95-96]. Only used in Best mode (GPU >= 6,000 MiB) [M src/Translumo/Local/LocalWindowSettings.cs:17-18,33-34] | Lazy: `Inpainting.finish` `local-ocr/worker.py:2657-2692` | MIT weights [M local-ocr/provision_inpainter.py:32] |
| 5 | LATTE Thai word segmenter (OpenThai2.0-LATTE-WordSeg-Lite) | ONNX int8 (1,168,771 params) + `lexicon.txt.gz` + char-class runs | `model.int8.onnx` 2,978,130 B, lexicon 844,547 B, charclass 15,521 B [M `ls -la` of src/Translumo/Assets/latte; src/Translumo/Assets/latte/manifest.json:4] | Microsoft.ML.OnnxRuntime 1.20.1 in the C# app, 1 thread, CPU [M src/Translumo/Local/ThaiWordSegmenter.cs:40-42; ThaiWordSegmenter.props:5] | CPU | `ThaiWordSegmenter.cs:35-66` | Model CC BY-SA 4.0, runtime Apache-2.0 [M src/Translumo/Assets/latte/ATTRIBUTION.md:5-10] |
| 6 | Tesseract tessdata_fast (eng, jpn, jpn_vert, kor, tha) | `.traineddata` LSTM | not stated in the repo | Tesseract 5.2.0 NuGet (LSTM only), CPU [M src/Translumo/Translumo.csproj:29; src/Translumo/Local/SpatialOcr.cs:1224]; Windows.Media.Ocr for the other path [M SpatialOcr.cs:21] | CPU | `SpatialOcr.cs:1207-1224` | Licence file fetched at setup [M scripts/setup-ocr.ps1:27-30] |
| 7 | UniDic-lite via fugashi 1.5.2 (name readings, not a neural model) | MeCab dictionary | not stated | CPU, Python [M local-model/requirements.txt:6-7; local-model/names.py:102-115] | CPU | `names.py:101-115` | not stated in the repo |
| 8 | Vocabulary sheet | TSV, 2,251 B | 2,251 B [M `wc -c`] | Python regex [M local-model/vocabulary.py] | CPU | `worker.py:14` | project file |

Installed native translator runtime on Windows: 1,128,669,696 B (llama-server 9 KB, ggml-cuda 546 MB, cublasLt 474 MB, cublas 100 MB, impl 9 MB, cudart 0.5 MB). [M local-model/provision_native.py:38-45] Pipeline shape on the 6 GB card: translator 2.23 + manga-ocr 0.51 + detector 0.49 + LaMa 0.20 (+0.76 transient) GB, desktop 0.90 GB, live peak 5.46 GB, mean 4.55 GB. [M implementation-handoff.md:412,440-443]

Other measured facts the matrix relies on:
- Hy-MT2 alone decodes 60-100 tok/s on the RTX 3060 Laptop; with OCR busy it falls to 4-35 tok/s. [M live-gpu-bottleneck.md:29-32] A dense 29-region page takes 8.24 s on one slot, 3.85 s on four. [M docs/implementation-plan.md:327-330] I derive ~17 generated tokens per region (eight regions in 1.7 s at ~80 tok/s). [M local-model/QUALITY.md:13] [G derivation]
- Q8 KV cache per token: 512 MiB / 8,192 tokens = 64 KiB at f16. [M local-model/QUALITY.md:225-227; local-model/native_server.py:58] [G derivation]
- Removing the Thai-script grammar changed none of ten outputs. [M local-model/QUALITY.md:98-101] So losing GBNF on LiteRT or MLX is lower risk than it looks, but the production worker still sends it. [M local-model/worker.py:27]
- Best mode (inpainting + auto styling) is gated at >= 6,000 MiB GPU; Fast mode is `new(false,false)`. [M src/Translumo/Local/LocalWindowSettings.cs:18,23-28; src/Translumo/Local/ReadingSessionOptions.cs:6]

## Per-target runtime matrix

Targets: A macOS Apple Silicon; B Linux NVIDIA; C Linux AMD or Intel GPU; D CPU-only desktop; E Android; F iPhone; G iPad (M-series).

### 1. Translator, Hy-MT2-1.8B Q8_0 GGUF

| Target | Runtime and accelerator | Known limits | Python? |
|---|---|---|---|
| A | llama.cpp Metal; prebuilt macOS arm64 asset exists [S 1] | Hy-MT2 on Metal is untested against the quality gate [G]. The 1.25-bit file needs an ARM NEON CPU kernel from an open PR [S 2] | Can stay: the model already runs in a native child process [M local-model/native_server.py:73-78] |
| B | llama.cpp CUDA; Ubuntu x64 assets for CUDA 12.8 and 13.5 [S 1] | The server flags the worker uses (`--load-mode`, `--kv-unified-per-slot`, `--cache-ram`, `--flash-attn`, `--parallel`, `--offline`...) are all still in the current server README [S 6] | Can stay |
| C | llama.cpp Vulkan (Ubuntu x64/arm64), ROCm, SYCL and OpenVINO assets [S 1] | Vulkan changed a protected meaning on the RTX 3060 [M docs/implementation-plan.md:362-365]; each GPU vendor needs its own grade [G] | Can stay |
| D | llama.cpp CPU (x64 asset) [S 1]; the legacy llama-cpp-python path is already coded [M local-model/worker.py:86-104] | Speed unmeasured in the repo (issue 10). Anchor: the int8 LiteRT build of this model decodes 31.9 tok/s on an M4 Max CPU and 2.7 tok/s on a Raspberry Pi 5 [S 8] | Can stay |
| E | llama.cpp arm64 CPU, or the Snapdragon build with Adreno OpenCL and Hexagon NPU [S 1] [S 3]. OpenCL lists Q8_0 as supported [S 4]. Hexagon is "experimental", ~3.5 GB address space per session, W8A8 matmul [S 3]. NDK cross-build: android-28, no OpenMP [S 5]. Ready-made alternative: LiteRT-LM int8 `.litertlm` of this exact model [S 8] | The int8 file is dynamic int8 on linear layers and embedding, a different numeric path from Q8_0 [S 8]. Play requires 16 KB-aligned native libraries by 2027-02-01 [S 26] | Must be replaced: Kotlin or C++ host, no CPython/torch wheels in the plan [G] |
| F | llama.cpp Metal via the iOS XCFramework asset [S 1]. LiteRT-LM Swift is "Early Preview"; its published iPhone rows use Gemma-4-E2B, not this model [S 19] | iOS suspends GPU work in the background (forum snippets) [G-snip]. Hy-MT2 on iPhone is unmeasured [G] | Must be replaced |
| G | Same as F; Metal on M-series | Per-app memory limit regression on 8 GB iPads (see Risks) [S 25] | Must be replaced |

### 2. Detector, comictextdetector-blocks.onnx (29 MB)

| Target | Runtime and accelerator | Known limits | Python? |
|---|---|---|---|
| A | ORT CPU EP (macOS 14+ arm64 wheel exists [S 12]) or CoreML EP [S 15] | CoreML EP: MatMul/Gemm need a constant B; dynamic shapes allowed but may be slow [S 15]. CPU alone is already 282 ms median on a Windows CPU [M local-ocr/README.md:101] | Can stay |
| B | ORT CUDA EP as on Windows [M local-ocr/worker.py:628-632] | Linux needs its own CUDA/cuDNN library setup instead of the torch-folder trick [M local-ocr/worker.py:629] | Can stay |
| C | ORT CPU EP (works today); MIGraphX or OpenVINO EP untested [S 13] | ROCm EP is marked deprecated in the ORT EP list [S 13] | Can stay |
| D | ORT CPU EP, 4 threads [M local-ocr/worker.py:117-118] | Measured 282 ms median [M local-ocr/README.md:101] | Can stay |
| E | ORT Android with XNNPACK/CPU. NNAPI is deprecated since Android 15 [S 18]. QNN EP needs static shapes, quantised models, and a source build for Android [S 16] | The graph is static 1024x1024 [M local-ocr/README.md:12-13], so QNN is shape-compatible, but it needs int8 calibration [G] | Replace |
| F, G | ORT iOS with XNNPACK or CoreML EP [S 30] [S 15] | Conv is 1D/2D with constant weights on CoreML EP [S 15] | Replace |

### 3. manga-ocr (ViT encoder + 2-layer decoder with cache reorder)

Architecture facts: encoder input 224x224, 197 tokens x 768 hidden, decoder has 2 layers with 4 cache tensors each, beam reorder by `index_select`. [M local-ocr/export_manga_onnx.py:136-141,60-77]

| Target | Runtime and accelerator | Known limits | Python? |
|---|---|---|---|
| A | ORT CPU FP32 works today [M local-ocr/onnx_recognizer.py:276-298]; CoreML EP possible for the encoder | CoreML EP needs a constant MatMul B, but attention QK^T has none, so those ops would stay on CPU [S 15] [G]. The decoder uses dynamic axes and cache gathers [M export_manga_onnx.py:151-185], which CoreML partitions badly [G] | Can stay |
| B | ORT CUDA FP16 + IO binding, as on Windows [M local-ocr/onnx_recognizer.py:250-274] | none new | Can stay |
| C | ORT CPU FP32 works; GPU EPs would need the hard-coded `"cuda"` binding replaced (issue 4) | none measured | Can stay |
| D | ORT CPU FP32, batch 4, 4 threads [M onnx_recognizer.py:353,115] | speed unmeasured | Can stay |
| E | ORT CPU/XNNPACK FP32 [G]; QNN needs static shapes and quantisation, but the export has dynamic sequence axes [M export_manga_onnx.py:151-185] [S 16] | NNAPI deprecated [S 18]. LiteRT conversion would be new work [G] | Replace; the NumPy beam search (about 250 lines, `onnx_recognizer.py:42-298`) must be ported [M local-ocr/onnx_recognizer.py:42-298] |
| F, G | ORT iOS CPU/XNNPACK, or Core ML for the encoder only [S 15] [G] | FP16 graph is CUDA-tuned (patch conv rewritten to Gemm) [M local-ocr/optimize_manga_encoder.py:1] | Replace |

### 4. LaMa inpainter (205 MB, PyTorch, FFT)

| Target | Runtime and accelerator | Known limits | Python? |
|---|---|---|---|
| A | PyTorch CPU measured on a Ryzen only (1.2 s per crop, 4.3 s median and 10 s worst page at 512) [M live-gpu-bottleneck.md:98]. PyTorch MPS is untested here; a 1-D `irfft(rfft)` round-trip bug was reported on MPS for torch 2.3-2.4 [G-snip] | Verify the 2-D round-trip on the target torch before trusting MPS [G] | Can stay |
| B | PyTorch CUDA, as on Windows; 0.10 s per crop at 512 [M live-gpu-bottleneck.md:96] | needs 6 GB for Best mode [M LocalWindowSettings.cs:17-18] | Can stay |
| C | PyTorch CPU (1.2 s per crop) or an ORT ONNX export; torch ROCm untested [G] | ONNX dynamic export PSNR 19.3, fixed-512 int8/fp16 22.3 [M live-gpu-bottleneck.md:99-100] | Can stay |
| D | PyTorch CPU, 512 px: page 4.3 s median, 10 s worst; whole live page 9.7 s median, 20.3 s worst with the other models on GPU [M live-gpu-bottleneck.md:79,98] | all-CPU live timing unmeasured | Can stay |
| E | No known path with these weights [M implementation-handoff.md:448]. ORT ONNX (DFT op) on CPU is the only tested export [M live-gpu-bottleneck.md:99-100] | QNN: static shapes, quantised; complex/FFT ops not in its documented list [S 16] [G] | Replace |
| F, G | Core ML: `fft_rfftn` conversion exists, `irfftn` with dynamic shapes is unsupported (issue open since 2023); real-input `irfft` fix merged 2026-07 [S 21]. ORT CoreML EP operator tables list no DFT/FFT [S 15] | A fixed 512x512 canvas could avoid the dynamic-shape limit, but the product pads to multiples of 8 at variable size [M local-ocr/inpainter.py:138-146] [G] | Replace |

### 5. LATTE segmenter (3 MB int8) and other small pieces

| Target | Runtime | Notes | Python? |
|---|---|---|---|
| All | ORT CPU, 1 thread; already C#. Mobile NuGet 1.32.0 ships net9.0-android35.0 / net9.0-ios18.0 with XNNPACK and CoreML EPs [S 30] | The app targets net8.0 [M src/Translumo/Translumo.csproj:7]; the line-length cap is 2,000 chars [M ThaiWordSegmenter.cs:25] | n/a (C#) |
| Tesseract | Tesseract 5.2.0 NuGet bundles Windows natives [M Translumo.csproj:29]; other OSes need native Tesseract builds or platform OCR [G] | `Windows.Media.Ocr` is Windows-only [M SpatialOcr.cs:21] | n/a |
| UniDic/MeCab | Desktop: fugashi wheels [G]; mobile: MeCab C++ build or a replacement tagger [G] | Names glossary only [M names.py:1-5] | Replace on mobile |

### Operator and precision limits by runtime

- ORT CoreML EP: iOS 13+/macOS 10.15+; MLProgram needs iOS 15/macOS 12; Gemm/MatMul need a constant B; Pow fp32 only; no DFT/FFT in the tables; `RequireStaticInputShapes` option; compute units CPU/GPU/Neural Engine. [S 15]
- ORT NNAPI EP: deprecated in Android 15, restricted op set, may fall back to slow NNAPI CPU. [S 18] [S 14]
- ORT QNN EP: Android and Windows on Snapdragon; static shapes; HTP runs only quantised models; MatMul only (u8,u8)/(u8,u16)/(u16,u8); no Loop/If; prebuilt packages are Windows only. [S 16]
- ORT WebGPU EP (native): Dawn over Vulkan (Linux, Android), Metal (macOS, iOS), D3D12/Vulkan (Windows); stability not stated. [S 17] It is the one EP name that covers AMD/Intel Linux and Apple GPUs, but op coverage for these graphs is untested. [G]
- DirectML is in sustained engineering and Windows ML is the successor. [G-snip] Not relevant to non-Windows targets.
- LiteRT-LM: GPU on Android, iOS, macOS, Windows, Linux; NPU on Android only; Python/Kotlin/C++ stable, Swift early preview; the published model list does not include Hy-MT2 but a community Hy-MT2 package exists. [S 19] [S 8]
- ExecuTorch: XNNPACK (iOS/Android/desktop), Core ML (iOS/macOS), MLX (iOS experimental), Vulkan (Android mature, desktop experimental), Qualcomm/MediaTek/Samsung NPU backends on Android. [S 20]
- llama.cpp: Metal, CUDA, Vulkan, OpenCL (Adreno), Hexagon NPU, SYCL, OpenVINO, ROCm have prebuilt assets in the current release list. [S 1] OpenCL covers Adreno 750/810/830/840; phone A6x GPUs are unsupported. [S 4] The 1.25-bit and 2-bit Hy-MT2 files need unreleased kernels (STQ1_0 PR open, ARM NEON only; 2-bit needs SME2 hardware such as M4 or vivo x300). [S 2] [M local-model/QUALITY.md:173-189] The Hy-MT2 card itself says the GGUF "depends on our STQ kernel". [M local-model/attribution/MODEL_CARD.md:164]

## Device viability table

Translator memory by quantisation (file sizes from the Hugging Face tree [S 7]): Q8_0 1.91 GB, Q6_K 1.47 GB, Q4_K_M 1.13 GB; 1.25-bit about 440 MB [S 10]. Add KV: 64 KiB per token at f16 [M derived above], so one 2,048-token slot is about 128 MiB f16 or about 68 MiB q8_0 [G derivation]; the repo runs four slots (272 MiB q8_0). [M local-model/QUALITY.md:225-227] Only Q8_0 is qualified (issue 5).

Tokens per page, derived: a typical eight-region page needs ~140 generated tokens and a dense 29-region page ~500. [G derivation from M local-model/QUALITY.md:13, docs/implementation-plan.md:327-329]

| Device class | Memory the app can plausibly use | Translator Q8_0 | OCR + detector | LaMa | Full pipeline verdict |
|---|---|---|---|---|---|
| Apple Silicon Mac, 16 GB | Metal wired limit defaults to ~75% of RAM in community reports (unverified; Apple does not publish it) [G-snip] | Metal; bandwidth-bound. From the llama.cpp 7B Q8_0 table: M2 12.18, M4 13.54, M5 18.42 tok/s [S 11]; scaling to a 1.91 GB model gives roughly 45-70 tok/s upper bound, so plan on 30-50 [G] | ORT CPU or CoreML; detector 282 ms CPU anchor [M local-ocr/README.md:101] | PyTorch CPU (1.2 s per crop on a Ryzen) or MPS after a round-trip test [M live-gpu-bottleneck.md:98] [G] | Fits: estimated 4-5 GB unified for the same model set [G from M implementation-handoff.md:440-443] |
| Apple Silicon Mac, 8 GB | Same percentage rule: ~6 GB GPU-wired at best [G-snip] | M1 (68 GB/s) measured 7.92 tok/s on 7B Q8_0 [S 11]; scaled to 1.91 GB: ~18-30 tok/s [G] | same | Skip (Fast mode) | Fast mode fits, Best mode marginal; macOS and apps leave little room [G] |
| Linux PC, 6 GB NVIDIA | 6,144 MiB; whole chapter in Best mode at 5.5 GB peak, no slower than Fast, measured on Windows with 0.9 GB desktop use [M src/Translumo/Local/LocalWindowSettings.cs:17] [M implementation-handoff.md:412,440] | CUDA, 60-100 tok/s alone [M live-gpu-bottleneck.md:30] | GPU, 0.49 + 0.51 GB | GPU 512 px: peak 5.46 GB, page median 8.8 s [M implementation-handoff.md:412] | Fits (Windows-measured); a headless Linux desktop saves the 0.9 GB [G] |
| Linux PC, 8 GB NVIDIA | 8 GB | same | same | same | Fits with headroom [G] |
| Linux AMD/Intel GPU | varies | Vulkan/ROCm/SYCL; needs regrade (issue 5) | CPU EP works; GPU EPs unproven | CPU or ONNX CPU | Functional on CPU paths, speed unmeasured [G] |
| CPU-only laptop | RAM only | CPU decode; anchors: M4 Max CPU 31.9 tok/s, Pi 5 2.7 tok/s for the int8 build [S 8]. Typical 8-core laptop with ~80 GB/s memory: 10-20 tok/s [G]; so ~7-14 s for an eight-region page single-stream [G] | ORT CPU, 282 ms detect | CPU: 4.3 s median, 10 s worst per page [M live-gpu-bottleneck.md:98] | Works, slow; unmeasured end to end [G] |
| Android flagship, 12 GB | Android has no fixed per-app cap like iOS, but the low-memory killer can still evict a large app [G]; the LiteRT int8 build peaked at 0.83 GB (GPU) or 2.96 GB (CPU) on a Galaxy S26 [S 8] | Galaxy S26 GPU (OpenCL) 26.3-27.5 tok/s decode, prefill ~580 tok/s; CPU 13.8-15.0 [S 8]; so ~5 s for eight regions, ~19 s for 29 [G derivation] | ORT CPU/XNNPACK; unmeasured [G] | No path (issue 1): ship Fast mode | Translator fits and is measured; OCR speed unmeasured; thermal drop 12-15% in short runs on S24 Ultra, GPU clock floored by the OS [S 28] |
| iPhone, 8 GB (e.g. 16 Pro Max, iPhone 17) | One developer measured ~6,144 MB on an iPhone 16 Pro Max (8 GB) and an iPhone 17 Pro Max (12 GB), with the increased-memory-limit entitlement, no Apple reply [S 24a] | Metal; anchor: a 2.58 GB Gemma-4-E2B decodes 56 tok/s on iPhone 17 Pro GPU, peak 1,450 MB [S 19]; Hy-MT2 Q8_0 likely 30-55 tok/s [G] | ORT CPU/CoreML, unmeasured [G] | No path | Fast mode plausibly fits (~3.2 GB steady, from M implementation-handoff.md:441 minus LaMa) [G]; Best mode no. Sustained load: -37% to -44% decode on an iPhone 16 Pro in ~12 minutes (1.5B 4-bit) [S 28] |
| iPad, 8 GB M-series | ~6 GB (75% of RAM) on iPadOS 26.0-26.3, ~3 GB (37.5%) on 26.4-26.5; Apple attributes it to address-space exhaustion and says it is fixed in 26.6 beta 5 [S 25] | Metal; M4 iPad Pro 120 GB/s class, so ~30-50 tok/s [G from S 11] | as above | No path | At risk: a 3.2 GB Fast-mode footprint plus buffers sits on the 3 GB figure [G] |
| iPad Pro M5, 12 or 16 GB | M5 iPad Pro: 12 GB on 256/512 GB, 16 GB on 1/2 TB [S 31]; 153 GB/s bandwidth [S 11 reports M5 154] | M5 chip: 18.42 tok/s on 7B Q8_0 [S 11]; scaled to 1.91 GB ~45-70 tok/s [G] | as above | Core ML FFT path unproven (issue 1) | Fits Fast mode; Best mode only after a LaMa replacement [G] |

## Python-free path

Facts that make the cheapest path cheap:
- Only LaMa needs PyTorch at runtime. The recognizer already avoids torch and transformers [M local-ocr/README.md:121-124], and the detector imports torch only to find CUDA DLLs [M local-ocr/worker.py:629]. A Fast-mode build (no LaMa, no auto-styling) removes PyTorch entirely. [M src/Translumo/Local/ReadingSessionOptions.cs:6]
- The translator is already native C++ in a child process; Python is a 943-line front end. [M `wc -l`]
- The C# app already runs ONNX Runtime for LATTE, so one ORT package and one set of ONNX assets can serve every platform. [M src/Translumo/Local/ThaiWordSegmenter.props:5]

Cheapest path, in order:
1. Mobile v1 is Fast mode. No LaMa, no torch, no FFT. It uses models 1, 2, 3, 5 only. [M local-model/README.md; LocalWindowSettings.cs:23-28]
2. Translator: link libllama in-process (iOS XCFramework and Android NDK arm64 builds exist [S 1] [S 5]) and port `worker.py` plus `native_server.py` (prompt text, 2,048-entry/2 MiB cache, retry at repeat-penalty 1.3, four-slot scheduling, capacity checks). [M local-model/worker.py:21-27,205-216,256-262; local-model/native_server.py:19,162-198] The server applies the Jinja chat template (`/apply-template`) [M local-model/native_server.py:145-160]; an in-process engine must reproduce that template byte for byte, for example by embedding llama.cpp's Jinja support or hand-writing it and diffing against the server output. [G]
3. Detector and recognizer: ORT C/C#/Swift/Kotlin on the same exported ONNX files (export once on a build machine and ship; the export hashes are pinned to a protobuf/torch toolchain). [M local-ocr/requirements.txt:3; local-ocr/optimize_manga_encoder.py:12-13] Port `onnx_recognizer.py` beam search and the post-processing (`worker.py` 3,086 lines, `cleaning.py` 275, `lettering.py` 350, `ownership.py` 231) to a native language with OpenCV. This is the largest cost, about 4,500 lines, and it must re-pass the replay checks. [M `wc -l`] [M AGENTS.md workflow triggers]
4. Names glossary: port MeCab/UniDic natively or gate it off on mobile until its value is measured. [M local-model/names.py:101-115]
5. LaMa on mobile later: fixed-512 ONNX on ORT CPU, or a purpose-trained FFT-free manga model; neither exists in a qualified form today. [M implementation-handoff.md:419-424,448]

Why not the converters first: LiteRT, ExecuTorch and Core ML each need new operator workarounds (FFT, dynamic KV shapes, constant-B MatMul), new numerics and a new grade for the translator. [S 15] [S 16] [S 19] [S 20] [G]

Same path on desktop:
- Gains: no Python venv; no 1.06 s before Python entry and 0.60 s of imports on a cold OCR request (7.21 s cold, 1.50 s warm in the native OCR-only harness) [M docs/implementation-plan.md:341-346]; no JSON pipe (116.8 ms median serialisation plus pipe per frame) [M docs/implementation-plan.md:398-399]; no Windows-only named mapping (issue 2); one runtime to pin for all OSes; the same ONNX files everywhere.
- Costs: about 5,500 lines of Python behaviour to port and re-verify [M `wc -l`]; LaMa quality drops unless libtorch is embedded (ONNX screentone 0.80-0.82 vs 0.88) [M live-gpu-bottleneck.md:96-100]; GPU memory behaviour must be re-tuned, because ORT arenas keep working memory that PyTorch's cache release gives back (the repo dropped ORT LaMa for that reason) [M implementation-handoff.md:442-443,447].
- Little memory gain: PyTorch's own overhead is about 0.2 GB. [M implementation-handoff.md:442-443] The OCR worker's 2.5-3.6 GB RAM is not broken down between Python, torch, ORT and CUDA context. [M live-gpu-bottleneck.md:77-79] [G] on how much would vanish.

## Risks

Memory, OS and thermal limits (mobile):
- iPhone: ~6,144 MB reported on 8 GB and 12 GB Pro Max phones with the increased-memory-limit entitlement; entitlement plus extended virtual addressing did not raise it; adding the debugging entitlement gave ~6,656 MB. Single forum post, created June 2026, 0 replies, no Apple statement. [S 24a]
- iPad 8 GB: limit fell from ~6 GB to ~3 GB on iPadOS 26.4-26.5, Apple says fixed in 26.6 beta 5; iOS 18.7 threads report related failures at ~0.9-1.2 GB on small devices. The limit can change silently with an OS point release. [S 25]
- Extension limits: a ReplayKit broadcast extension is reported as ~50 MB hard, and iPad frames push it over; developers measured ~50% usable under backlog. This is developer-reported, not Apple documentation. [S 24b] A model pipeline cannot live in the extension; frames must go to the main app, and iOS blocks GPU work for a backgrounded app (forum snippets; iPhone has no background GPU access). [G-snip]
- Android: NNAPI deprecated in Android 15 [S 18]; QNN EP has no prebuilt Android package and needs static shapes plus quantisation [S 16]; Hexagon backend is experimental with a ~3.5 GB session window [S 3]; Play updates must ship 16 KB-aligned native code from 2027-02-01 [S 26].
- Thermals: iPhone 16 Pro, Qwen2.5-1.5B 4-bit via MLX, 20 consecutive runs: 37.6 tok/s cold, 22.6 tok/s plateau (-44% from peak); a Galaxy S24 Ultra ran only 6 iterations before the OS floored the GPU clock (231 MHz vs 629-680 MHz), ~12% lower. [S 28] Reading a chapter is a sustained load, so budget for the plateau. [G]

Quality and supply:
- Q8_0 is the qualified quantisation (issue 5); mobile-friendly Q4_K_M (1.13 GB) lost meanings and was rejected. [M local-model/QUALITY.md:166-169]
- Hy-MT3 (2026-11-24) may supersede Hy-MT2; licence not stated in its README. [S 9] Any model swap restarts grading.
- STQ1_0 is still an open ARM-only PR, so the 440 MB file is not usable on stock builds. [S 2] [S 7]
- llama.cpp moves fast: b11146 to b13007, and the Windows CUDA build flags still exist in master. [S 6] [S 1] Rebuilds must be replay-checked.
- GPL-3.0 detector in app stores (issue 6). The NVIDIA CUDA runtime EULA applies to the bundled CUDA DLLs on Windows/Linux. [M local-model/attribution/NATIVE-RUNTIME.md:20-21]
- Qualcomm's FFT-free LaMa-Dilated is published only with CelebA-HQ weights; its page lists 174 MB, 512x512, 45.6M parameters, Apache-2.0, and no mobile latency. [S 22] [M implementation-handoff.md:421-422]

## Not checked

iOS 27 behaviour and Apple's own on-device translation APIs; Android per-app memory under the low-memory killer; llama.cpp Metal or Hexagon speed for Hy-MT2 Q8_0 (no source found); Core ML conversion of the manga-ocr decoder; MPS FFT on the current PyTorch; licence terms of `unidic-lite`; installed sizes of the ONNX exports (the models directory is outside my read scope).

## Sources

All opened 2026-12-05 unless noted. Fetch results were summarised by the fetch tool, so numbers are as that summary reported them.

1. llama.cpp releases, https://github.com/ggml-org/llama.cpp/releases: latest v1.1.1 (04 Dec 2026), newest build b13007 (05 Dec 2026); asset list for macOS arm64, iOS XCFramework, Linux CUDA 12.8/13.5, Vulkan, ROCm, SYCL, OpenVINO, Android arm64 and Snapdragon, Windows CUDA/Vulkan.
2. llama.cpp PR 22836, https://github.com/ggml-org/llama.cpp/pull/22836: STQ1_0 ternary format, ARM NEON `vec_dot` only, page showed it open (opened 2026-05-08, approved 2026-05-12).
3. Snapdragon backends README, https://raw.githubusercontent.com/ggml-org/llama.cpp/HEAD/docs/backend/snapdragon/README.md: Adreno OpenCL and Hexagon HTP v73/v75/v79/v81, "experimental", ~3.5 GB per session, Llama 3.2 1B Q4_0 tg 51.5 tok/s.
4. OpenCL backend, https://raw.githubusercontent.com/ggml-org/llama.cpp/master/docs/backend/OPENCL.md: Adreno 750/810/830/840 verified, Q8_0 among supported quantisations, A6x phones unsupported.
5. Android build guide, https://raw.githubusercontent.com/ggml-org/llama.cpp/master/docs/android.md: NDK android-28, OpenMP off.
6. llama.cpp server README (master), https://raw.githubusercontent.com/ggml-org/llama.cpp/master/tools/server/README.md: all 11 flags used by `native_server.py` present.
7. HF Hy-MT2-1.8B-GGUF tree, https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF/tree/main: Q4_K_M 1.13 GB, Q6_K 1.47 GB, Q8_0 1.91 GB; README now recommends the Hy-MT3 collection.
8. HF litert-community Hy-MT2-1.8B, https://huggingface.co/litert-community/Hy-MT2-1.8B: `Hy-MT2-1.8B_int8.litertlm` 1.83 GB, Apache-2.0; M4 Max GPU 150.7 / CPU 31.9 tok/s; Galaxy S26 GPU (OpenCL) 26.3-27.5 tok/s, 0.83 GB peak; CPU 13.8-15.0 tok/s, 2.96 GB; Pi 5 2.7 tok/s.
9. Hy-MT3 README, https://raw.githubusercontent.com/Tencent-Hunyuan/Hy-MT3/main/README.md: released 2026-11-24, sizes 1.8B/7B/30B-A3B, ja and th supported, no licence stated.
10. Hy-MT2 report, https://arxiv.org/html/2605.22064: 1.25-bit about 440 MB, 1.5x speed-up on Apple A15 vs 4-bit Hy-MT1.5; no on-device tokens/s.
11. llama.cpp Apple Silicon benchmark thread, https://github.com/ggml-org/llama.cpp/discussions/4167: Llama 7B tg128 Q8_0: M1 7.92, M2 12.18, M3 12.27, M4 13.54, M5 18.42 tok/s; bandwidths 68/100/100/120/154 GB/s.
12. onnxruntime on PyPI, https://pypi.org/project/onnxruntime/: 1.32.0 (2026-11-13); macOS 14+ arm64, Linux x86-64 and aarch64, Windows x86-64 and ARM64 wheels.
13. ORT execution providers list, https://onnxruntime.ai/docs/execution-providers/: CUDA, TensorRT, DirectML, MIGraphX, OpenVINO, QNN, WebGPU, NNAPI, CoreML (preview), XNNPACK; ROCm marked deprecated.
14. ORT NNAPI EP, https://onnxruntime.ai/docs/execution-providers/NNAPI-ExecutionProvider.html: Android 8.1+, op restrictions, slow CPU fallback.
15. ORT CoreML EP, https://onnxruntime.ai/docs/execution-providers/CoreML-ExecutionProvider.html: MLProgram, MatMul/Gemm constant B, no DFT/FFT listed, compute-unit options.
16. ORT QNN EP, https://onnxruntime.ai/docs/execution-providers/QNN-ExecutionProvider.html: static shapes only, HTP quantised only, prebuilt packages Windows only.
17. ORT WebGPU EP, https://onnxruntime.ai/docs/execution-providers/WebGPU-ExecutionProvider.html: native Windows/Linux/Android/macOS/iOS via Dawn.
18. Android NNAPI migration guide, https://developer.android.com/ndk/guides/neuralnetworks/migration-guide: NNAPI deprecated in Android 15.
19. LiteRT-LM overview, https://developers.google.com/edge/litert-lm/overview: CPU/GPU/NPU matrix, Swift early preview, Gemma-4-E2B (2.58 GB) iPhone 17 Pro GPU decode 56 tok/s and 1,450 MB, S26 Ultra GPU 52 tok/s and 676 MB.
20. ExecuTorch backends, https://docs.pytorch.org/executorch/stable/backends-overview.html: backend table with iOS/Android/desktop columns.
21. coremltools FFT issue search, https://github.com/apple/coremltools/issues?q=fft: #1957 irfftn dynamic shapes open (2023-08); #2721 real-valued irfft merged 2026-07-20.
22. Qualcomm AI Hub LaMa-Dilated, https://aihub.qualcomm.com/models/lama_dilated: 512x512, 45.6M parameters, 174 MB, Apache-2.0, "Dilated CelebAHQ".
24a. Apple forum "iPhone app memory limit seems capped to 6GB", https://developer.apple.com/forums/thread/834805 (created Jun 2026).
24b. Apple forum "Broadcast extension limit vs large frames on iPad", https://developer.apple.com/forums/thread/651367 (2020-2021 posts, developers only).
25. Apple forum "iPadOS 26.4+ ... 6GB to 3GB", https://developer.apple.com/forums/thread/826325 (posts May-Nov 2026; Apple DTS replies).
26. Android 16 KB page size, https://developer.android.com/16kb-page-size: Play requirement from 2027-02-01.
27. HF model trees, https://huggingface.co/kha-white/manga-ocr-base/tree/main (444 MB) and https://huggingface.co/dreMaz/AnimeMangaInpainting/tree/main (205 MB, MIT).
28. Edge LLM thermal study, https://arxiv.org/html/2603.23640v1: iPhone 16 Pro (MLX, Qwen2.5 1.5B 4-bit) 37.58 to 22.56 tok/s; Galaxy S24 Ultra (MLC-LLM) about 9.9 tok/s, OS GPU frequency floor.
29. Python mmap docs, https://docs.python.org/3/library/mmap.html: `tagname` exists only in the Windows signature.
30. Microsoft.ML.OnnxRuntime on NuGet, https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime: 1.32.0 (2026-11-13), net9.0-android35.0 / net9.0-ios18.0 / net9.0-maccatalyst18.0; XNNPACK and CoreML EPs described.
31. 9to5Mac on M5 iPad Pro, https://9to5mac.com/2025/10/15/psa-m5-ipad-pro-models-come-with-different-ram-and-cpu-core-counts/: 12 GB (256/512 GB), 16 GB (1/2 TB).

Search-snippet-only (pages not opened, so labelled `[G-snip]`): Metal default wired-memory ~75% of RAM (community guides); PyTorch MPS `irfft(rfft)` bug (pytorch issue 126649); iPhone background GPU restriction (Apple forum threads and Metal docs, whose page body did not load); DirectML in sustained engineering (Microsoft Windows ML repo and docs).
