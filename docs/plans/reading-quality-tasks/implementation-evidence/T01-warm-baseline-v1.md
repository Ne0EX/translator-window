# T01 offline warm/revisit baseline v1 — 2026-10-13

Three prospectively declared serial processes each ran four ordered development trials: original warmup, first-use dense view, original revisit, dense revisit. All twelve completed the measured processing phases; zero passed the quality assertions, and all three process exits were 1. No held input was processed. Production source remains `e629b78`; integration is `225d594`, and declared binary/input hashes matched after collection. Child settings remained forced CUDA recognition/translation and CPU detection (`LOCAL_OCR_DEVICE=cuda`, `LOCAL_TRANSLATOR_DEVICE=cuda`, `LOCAL_OCR_DETECTOR_DEVICE=cpu`). No candidate comparison or optimization gain is claimed.

Each row has three samples. Times are milliseconds; nearest-rank p95 equals the observed worst at n=3. Warmup is separate from subsequent trials. The table's stage columns are medians; raw stage samples and tails remain in the local summary.

| Ordered trial | n | Processing median | Processing p95 / worst | OCR median | Translation median | WPF median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1: Original warmup | 3 | 11305.6358 | 11916.1818 | 4130.2428 | 4742.0789 | 766.7775 |
| 2: Dense warm-uncached | 3 | 3084.8286 | 3671.4423 | 901.7902 | 1080.6424 | 209.9625 |
| 3: Original cached-revisit | 3 | 2666.4031 | 3507.3908 | 561.3482 | 799.1009 | 263.1410 |
| 4: Dense cached-revisit | 3 | 2748.3655 | 3174.2895 | 820.9112 | 777.7946 | 157.0965 |

The same OCR, translation and native-child PIDs were observed at owner points across each sequence's trials. These points do not prove continuous lifetime. All six revisits matched their originating trial's recognized-region/translation data, stage outcomes and render hash. Revisit requests matched six previously completed distinct keys for the original and one for the dense view; initial requests matched none. Actual cache-hit, eviction and restart counters remain unexposed. Matching output preserves the existing failures and does not establish correct meaning or complete coverage.

OCR reruns every view without known-region reuse. Each trial recreates the Replay renderer; process-wide font/runtime caches may be warm. This is offline worker reuse and translation-request history, not live caption restoration. Owner observation adds retained overhead inside processing/translation intervals; no subtraction converts these values into live first-caption speed. Diagnostic export/final quality verification are outside processing-end. Source/asset hashing prewarms OS caches, so fresh processes are not cold storage. Resident host/application load and external collector overhead contribute to the observations.

Three 20-second resource windows began after native-worker observation, retaining all 63 scheduled endpoint-inclusive points with no missed slots. Startup and subsecond peaks may be missed. Minimum available RAM was 57831424 bytes, below 1 GiB; minimum NVIDIA free framebuffer was 514850816 bytes, below 512 MiB. Maximum observed machine commit was 39799693312 bytes. These are sampled extrema, not continuous headroom, transient peaks or proof about GPU spill. Aggregate machine paging cannot attribute process faults or pagefile-only I/O; sustained reading remains unmeasured.

Dense trials use the frozen private v2 fixture with source-driven `caption-complete` expectations. Dense v1 omitted `expectedStage`, adding an apparatus defect to its retained cold-run failures. V1 and all six cold reports remain unchanged; the v2 correction does not weaken source/visual expectations or erase independently observed recognition/detection failures. Stage assertions are narrower than the full independent quality inventory.

T01 remains incomplete: original warm-uncached work in the opposite order, live action/navigation and caption-cache restoration, source scrolling app off/on, sustained/full resource attribution and feasible budgets remain open. Later source-cover/mask/local-placement and T17 release acceptance remain separate. No live-speed, quality or chapter pass is claimed.

Authoritative evidence remains ignored/local at `.cache/implement-spec/baseline/warm-sequence-baseline-v1/summary-v1.json` (raw SHA256 `dc0acf771991785e69b8e378f2e1f77b4e2d8c6ac42a2844989efe4ab5a48bab`) and its referenced declarations, timings, resource samples, diagnostics and exits. This note contains no private images, source literals or captions.
