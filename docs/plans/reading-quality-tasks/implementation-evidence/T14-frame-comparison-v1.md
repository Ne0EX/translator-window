# T14 isolated frozen-frame scratch candidate — 2026-10-13

Status: isolated comparison metric and offline parity passed; candidate remains unpromoted. T01 and full T14 acceptance remain open.

The instrumentation-only baseline is `3a019c0`; candidate `7501cad` changes only the exact frozen-frame equality comparator to full-width bounded strips. Canonical/source content, cover analysis, OCR, models and publication behavior are outside this change. The comparator still checks every BGRA byte, including alpha and the final partial strip, and checks cancellation after the last strip before accepting equality. Default telemetry is off.

Root prospectively froze twelve alternating 4K pairs plus three original and three dense saved-source pairs, each with nine redraws per process. All eighteen pairs/thirty-six measurements completed, retaining 324 raw redraws without replacement or trimming. Input/binary integrity passed. Every pair matched source pixels, rendered hash, caption geometry/style, stage outcomes and quality verdict. All twenty-four 4K positive reports passed; all twelve original/dense reports retained their existing quality failures.

Active distinct 4K comparison scratch was 33554432 bytes for baseline and 262144 bytes for candidate: a 33292288-byte / 31.75 MiB reduction, exceeding the predeclared 31.6 MiB target with zero byte-count noise across all 216 completed 4K comparisons. Unchanged-frame logical copied bytes stayed 33177600 per comparison. This measures one owned scratch lease, not ArrayPool global retention, native bitmap storage or process-memory savings; the retained analysis/source buffers are unchanged.

| Fixed-text input | Independent pairs | Baseline median of process redraw medians (ms) | Candidate (ms) |
| --- | ---: | ---: | ---: |
| 4K positive control | 12 | 10.99105 | 8.0767 |
| Original saved source | 3 | 2.7378 | 2.0191 |
| Dense saved source | 3 | 3.0937 | 2.8424 |

All candidate 4K process medians were at most 9.6358 ms, below the unchanged 16.67 ms median target. Worst observed 4K redraw was 19.0476 ms versus 17.0796 ms; this does not establish a one-frame worst-case guarantee. First-layout medians were 420.17535 ms versus 421.7537 ms. All declared paired regression guards passed; saved-source timing with three pairs is exploratory. First-layout wall time still does not identify a hot method. Frozen compiled identities differ from the execution checkout identity and remain pinned by assembly/module/binary hashes.

Before paired collection, the committed candidate passed its Release build and existing model-free report self-check, including exact equality, final color/alpha changes, partial-strip coverage, cancellation, actual scratch capacity and failed-sample retention. After the paired lane ended, its frozen replay binary passed all fourteen fixed views and extended renderer controls. The existing LayoutHoldCheck passed Stop/frame ownership, changed-source/cover invalidation, OCR/layout failure recovery, scroll proof/rejection, progressive recovery and stale/queued-result cancellation. Both parity commands completed with observed exit 0; their OCR/translator boundaries are fake and start no models. No assertions were relaxed.

Actual child exit codes for all thirty-six paired Start-Process records remain null/unknown despite terminal joins. Their complete-phase and quality report verdicts remain recorded independently; the coordinator's exit 0 is not substituted for child exits. No live caption/compositor/navigation observation, source-stutter improvement, sustained frame-retention budget or model co-residency claim follows from these results.

Authoritative local evidence: `.cache/implement-spec/baseline/t14-frame-comparison-v1/summary-v1.json`, raw SHA256 `e27994228e466503b2d511559b055821a9b62a2644eb164cf75ed1aa128ef960`, with referenced declaration, frozen binaries and reports. Private images/text remain ignored and unpublished.
