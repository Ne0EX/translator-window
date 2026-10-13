# T01 complete-processing baseline v1 — 2026-10-13

Six prospectively declared serial runs used fresh replay/OCR/translation processes: three on one original development page and three on one dense PDF development view, alternating original/dense. Reserved holdouts were not processed. All six completed the measured processing phases; all six subsequently failed the existing quality assertions. Failed diagnostics remain retained. Baseline measurement does not require the existing model or caption placement to pass.

Production source remains `e629b78` (containing checkpoint `2e1f7b4`); the harness is `67bfc75` at integration `f7eff21`. Declared executable hashes stayed unchanged across the six runs. Child settings were `LOCAL_OCR_DEVICE=cuda`, `LOCAL_OCR_DETECTOR_DEVICE=cpu` and `LOCAL_TRANSLATOR_DEVICE=cuda`, with the existing accepted models and prompts unchanged. Forced CUDA rejects fallback; this is a controlled device baseline, not evidence for default Auto behavior. Translation parallelism four and an owned native child were observed in every run. OCR CUDA FP16 selection is inferred from successful forced activation and pinned assets through unchanged worker code, rather than new provider telemetry.

Times below are milliseconds. Each row has three samples; nearest-rank p95 equals the observed worst at this sample count and does not establish a population tail.

| Development view | Measured boundary | Median | p95 / worst |
| --- | --- | ---: | ---: |
| Original | Processing start to end | 10986.2588 | 12061.4191 |
| Original | OCR call | 4151.2512 | 4341.4335 |
| Original | Translation call | 4442.6320 | 4801.6572 |
| Original | WPF render + layout | 766.9614 | 935.4739 |
| Dense | Processing start to end | 10515.2312 | 10959.7151 |
| Dense | OCR call | 4372.7470 | 4453.1861 |
| Dense | Translation call | 3989.1080 | 4232.4633 |
| Dense | WPF render + layout | 657.5303 | 673.0432 |

These are saved-image processing intervals, not navigation-end to visible captions. Processing-end precedes diagnostic image export and final quality verification; the WPF boundary does not include compositor publication. Owner-inventory observer overhead remains in the measured intervals. Source/configured-asset hashing prewarms OS caches before timing, so fresh processes do not mean cold storage. Normal resident source/application load was retained; external collection adds load in five runs and was absent from original-1. No candidate comparison or speed gain is claimed.

Five resource reports retain 45 timestamped points: nine endpoint-inclusive points over eight seconds per report, starting after the native worker became visible. Original-1 finished before collector attachment and has no resource report. Its child exit code and dense-1's child exit code were unobserved; the last four child exits were 1. These unknowns are preserved.

Minimum observed whole-machine available RAM was 380141568 bytes, below the proposed 1 GiB reserve. Minimum observed NVIDIA free framebuffer was 688914432 bytes, above 512 MiB at the sampled points only. Neither establishes continuous headroom. Startup OCR, subsecond/GPU peaks and sustained trends may be missed. Process lifetime peaks and sampled extrema remain distinct in raw reports; whole-machine paging is aggregate page-in activity, not process attribution or pagefile-only I/O.

T01 remains open for live action/navigation timing, warm uncached and cached revisits, source scrolling with the app off/on, sustained measurements, full resource attribution and feasible budgets including the quiet gate. Independent quality classification and source/meaning/visual annotations remain part of evaluation. Later production acceptance of source covers/masks and local placement (including T09) and release evidence (T17) are separate from baseline measurement completeness. The qualifier's combined pending array is not a substitute for these task boundaries.

Authoritative raw samples, declarations, identity hashes, failures and limitations remain local in ignored `.cache/implement-spec/baseline/processing-baseline-v1/summary-v1.json` and its referenced reports/declarations. This note publishes only aggregate results; it contains no private images, source text or captions.
