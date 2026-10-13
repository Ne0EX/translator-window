# Rust performance feasibility

Research, 2026-10-12. Recommendation: retain WPF and the existing inference
runtimes. Profile and improve frame ownership and pixel processing in C# first;
compare one small Rust DLL only if that work remains a material bottleneck.
This is a proposed experiment, not evidence that Rust improves this application.
No models, application sessions, builds, tests, or benchmarks were run for this
note. It supports the [reading improvement plan](reading-quality-performance.md).

## What already runs natively

The application targets .NET 8, Windows x64, and WPF
([project](../../src/Translumo/Translumo.csproj)). Translation's Python worker
manages prompts, caching, and a persistent authenticated loopback child; the
child performs inference through llama.cpp's C/C++ implementation and CUDA
kernels. Rewriting the client cannot by itself shrink its model weights, KV
cache, or CUDA buffers. That is an architectural inference, not a measured
estimate of Python overhead. See the local
[client](../../local-model/native_server.py),
[worker](../../local-model/worker.py), and
[upstream implementation](https://github.com/ggml-org/llama.cpp).

OCR also delegates graph execution to ONNX Runtime execution providers.
The current [recognizer](../../local-ocr/onnx_recognizer.py) already uses FP16
CUDA graphs and I/O binding: hidden state and decoder caches stay on the device,
while logits return to CPU for Python/NumPy four-beam selection. A Rust port of
that orchestration would still use the same native runtime; it would require
preserving beam scoring, ties, stopping, preprocessing, and CPU fallback.
Measure host decoding and transfers before proposing that migration. ONNX
Runtime documents [provider execution](https://onnxruntime.ai/docs/reference/high-level-design.html)
and [I/O binding](https://onnxruntime.ai/docs/performance/tune-performance/iobinding.html);
its Rust integrations are listed as
[community projects](https://onnxruntime.ai/docs/get-started/community-projects.html).

The host is approximately 14 GiB RAM with 6 GiB VRAM. Historical pressure runs
recorded roughly 1,423 MiB worker working set versus 5,885 MiB private commit,
and GPU headroom as low as 407 MiB. These are different measures from different
stress samples, not a current co-residency baseline. A language change cannot
be credited with savings from already accepted direct GGUF loading, FP16 OCR,
Q8 KV, or disabled prompt caching. See
[hardware/quality](../../local-model/QUALITY.md),
[pressure records](../implementation-plan.md), and
[accepted decisions DEC-003–008](../project-ledger.md).

## Candidate and alternatives

The smallest concrete boundary is `DesktopDuplicationCapture.ReadStaging`:
after mapping a D3D11 staging texture, it copies each FP16 scRGB row into a
managed array, converts each pixel through the existing color lookup table,
and copies BGRA back into a locked Bitmap. C# already owns Map/Unmap, LockBits,
capture fallback, and cancellation. Test only the conversion kernel, preserving
its exact lookup results and alpha. Keep COM/DXGI lifecycle outside the DLL.
[Capture implementation](../../src/Translumo/Local/DesktopDuplicationCapture.cs).

First confirm this scRGB conversion actually runs in the reader's normal
capture target and display mode. If GDI or another SDR capture path dominates,
this kernel may have no reading benefit. With identical working buffers, a
Rust implementation may produce no memory saving over direct C# access.

| Option | Expected opportunity, still unmeasured | Recommendation |
| --- | --- | --- |
| Improve C# ownership and loops | Remove redundant copies; reuse bounded buffers; compare direct pointer/span access and supported SIMD with the scalar control. | First choice; also the fair baseline for Rust. |
| Move pure pixel work off the UI thread | Reduce dispatcher occupancy where profiling shows it. Capture and scroll analysis already use `Task.Run`; moving those again adds nothing. | Apply only to newly proven UI-thread work; keep WPF operations on their owning thread. |
| Rust `cdylib` through C ABI | Borrow existing buffers for a bounded conversion kernel without managed row copies. C# can potentially do the same. | One optional prototype after attribution; no inference/runtime replacement. |
| Rust worker process | Isolate native failures and possibly replace an existing worker's host logic. Adds lifecycle/IPC cost; model/runtime allocations remain. | Defer unless isolation or measured Python-only overhead justifies it. OCR already uses shared-memory image transport. |
| Full Rust rewrite | Rebuild UI, capture, protocols, shaping and publication behavior. No measured benefit establishes a return for that scope. | Do not select for this performance task. |

.NET already offers [SIMD and hardware intrinsics](https://learn.microsoft.com/en-us/dotnet/standard/simd),
so language alone does not establish a faster pixel loop. WPF's
[threading contract](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/threading-model)
requires small dispatcher work and thread-affine UI access. Rust supports
foreign-callable DLLs through
[`cdylib` linkage](https://doc.rust-lang.org/reference/linkage.html).

Larger memory savings may come from ownership rather than conversion: a
3840×2160 BGRA buffer is **31.64 MiB**, calculated as width × height × four bytes.
Audit actual retained allocations before summing references. The session clones
frames and converts Bitmap/WPF snapshots; the renderer retains layout pixels;
OCR copies into its existing shared mapping. A conversion-only DLL removes row
staging work, not those full-frame allocations.
[Session](../../src/Translumo/Local/LiveTranslationSession.cs),
[renderer](../../src/Translumo/Local/SubtitleOverlay.cs),
[OCR transport](../../src/Translumo/Local/SpatialOcr.cs).

## Boundary contract if the prototype is justified

Use a versioned C ABI with fixed-width fields, explicit source/destination
lengths, dimensions, row origin/stride, lookup-table length, and status codes.
Do not expose Rust collections or WPF objects. The caller owns every buffer;
the DLL borrows it only during a synchronous call and retains no pointers.
Validate overflow, accessible extents, alignment, non-overlap, padded source
rows, and signed destination stride. Reject unsupported layouts before touching
memory. Rust's [raw-slice requirements](https://doc.rust-lang.org/std/slice/fn.from_raw_parts.html)
make clear that FFI pointers still require explicit safety proofs.

Call bounded row batches from the existing background capture task, checking
the cancellation token between batches. Keep mapped/locked buffers alive until
the last call returns, then unlock/unmap in `finally`; reject obsolete results
using existing session generations. Start single-threaded inside the DLL to
avoid another pool competing with OCR/inference. Return explicit failures and
retain the C# fallback. Rust panics must not unwind across the ABI;
[`catch_unwind`](https://doc.rust-lang.org/std/panic/fn.catch_unwind.html) does not
catch aborting panics or arbitrary memory faults. Native faults can still kill
an in-process host. Use matching interop declarations and `SafeHandle` if later
adding native-owned handles, following
[Microsoft's interop guidance](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/best-practices).

Keep Thai ICU word boundaries, grapheme protections, WPF shaping/measurement,
font fallback, DPI, captions, and publication in their existing code. Passage
translation and natural Thai splitting remain separate quality work; a pixel
kernel cannot improve their semantics. Preserve exact source-cover and style
outputs, including pink/yellow gradients, when changing upstream pixels.
[Thai layout](../../src/Translumo/Local/SubtitleOverlay.cs),
[display lettering](../../src/Translumo/Local/DisplayLettering.cs).

## Benchmark and decision gates

Run later, serially with live QA stopped. Freeze build/toolchain identities,
model settings, captured inputs, DPI, and background load. Compare original C#,
optimized C#, and Rust under the same allocations and algorithm; charge pinning,
marshalling, copying, fallback, and cleanup to the candidate. Include cropped
and 4K views, padded/signed strides, color edge cases, cancellation, malformed
lengths, and repeated sessions. Require byte-exact pixels and unchanged replay,
Thai text, source integrity, and stale-result behavior.

Measure kernel and whole-capture p50/p95, CPU time, allocations, GC pauses,
private commit, working set, retained buffer bytes, and process/GPU totals.
Then measure navigation-to-caption and source presentation under normal
co-residency. Use existing harnesses and compatible
[`dotnet-counters`](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-counters);
do not substitute a fast microbenchmark for reader-visible improvement.

Proposed go/no-go thresholds, not measured results: prototype only when the
candidate accounts for at least 10% of measured capture/frame preparation.
Consider adoption only for a repeatable gain over optimized C# of at least 20%
in the complete capture/frame-preparation stage, or at least one full 4K buffer
of sustained memory savings. Also require a reader-relevant benefit, such as
reduced source stutter, caption delay, or paging under the normal workload, and
no material whole-session regression. A conversion-only prototype may meet
neither gate. Agree on noise margins and sample counts before running. If native
inference, paging, or navigation gates dominate, stop the language experiment
and address that measured cause instead.

## T16 disposition: no Rust port (2026-10-13)

Decision: keep the C# conversion; no Rust component is adopted. The scratch
prototype is not committed.

**Is the path active?** Yes, whenever native capture succeeds. `DesktopDuplicationCapture`
requests only `R16G16B16A16_FLOAT` from `DuplicateOutput1`, so every native frame
runs the scRGB lookup conversion. GDI is the fallback only for failures, spanning
rectangles or rotation. This host has a single 3840×2160 output (`\.\DISPLAY3`,
queried DPI-aware). The 4K FP16 path previously qualified pixel exact on it
(DEC-008). No live capture was run for this decision.

**Measured cost** (synthetic 4K FP16 frame; the 4K window includes `new Bitmap`,
`LockBits` and `UnlockBits`; Release; n=31 per variant, 3 warmups, rotated order;
nearest-rank percentiles; two independent processes):

| Variant | p50 (ms) | p95 (ms) | worst (ms) | managed alloc/frame |
| --- | ---: | ---: | ---: | ---: |
| Original C# (row copies + LUT) | 30.5 / 36.6 | 37.1 / 56.1 | 41.6 / 57.6 | 46,216 B |
| Optimized C# (direct pointer + LUT, commit 0656868) | 15.2 / 18.0 | 17.5 / 26.5 | 18.0 / 30.3 | 88 B |
| Rust `cdylib`, same algorithm, P/Invoke, whole frame per call | 13.3 / 17.8 | 16.8 / 23.8 | 18.8 / 32.9 | 88 B |
| Floor: C# with no LUT (bandwidth + allocation) | 11.3 / 15.1 | 13.1 / 24.6 | 18.2 / 27.2 | 88 B |

The SHA-256 frame hash, which runs in the same capture task, adds 18.8–19.4 ms
p50. With it, CPU frame preparation is about 49 ms before and about 34 ms after the
C# change. Conversion stays above the 10% eligibility line, at roughly 45% of the
remaining CPU stage. Rust beat optimized C# by 0.2–1.9 ms p50, which is under 6%
of that stage and inside the run-to-run spread. The gate was a 20% stage gain.
Rust's best-case call also skipped the per-32-row cancellation checks the
production loop keeps. The optimized C# loop is within about 3–4 ms of the
no-lookup bandwidth floor, so no implementation can save much more. Working
buffers are identical, so Rust saves no memory either; the one-full-4K-buffer
gate is not met.

Parity: the C# kernel matches the original loop and a per-pixel LUT reference
byte for byte. The check covers every half value in each channel, padded source
rows, odd width, signed destination stride, forced opaque alpha, cancellation
and malformed layouts (`ReplayCheck --performance-self-check`). The Rust output
hashed identically to C# on the 4K timing frame.

Limits: these are kernel and frame-preparation microbenchmarks on synthetic
input. GPU acquire/copy, `Map` latency, OCR/translation co-residency and
reader-visible stutter are not measured here. The toolchains were .NET 8 x64
RyuJIT and rustc 1.97.1 with LTO and `panic=abort`.
