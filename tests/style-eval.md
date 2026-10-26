# T19 development evaluation

Read `docs/agents/reading-qa/replay.md` before running this evaluation. These are
development scenes, not a holdout. Private images, scenes, labels and generated
sheets stay in a sibling `qa/t19-*` directory. Do not open the sealed holdout.

Prepare the thirteen views from the existing QA captures and local references:

```powershell
& $python tests/style-eval.py $qa $styleReferences "$qa/t19-u12-eval"
```

The script copies existing scenes and images unchanged, verifies S1's frozen
SHA-256, and creates only the S1 (DPI 144) and Wistoria JA (DPI 96) scene records.
`inventory.json` records source paths, hashes and capture geometry; `sequence.json`
contains one warmup and twelve warm-uncached trials. The official Wistoria TH
edition is a grader anchor, never a replay input. Output directories are never
overwritten.

A source-only Japanese reviewer writes `labels/style-labels.json` using
`style-labels.schema.json`, then freezes its SHA-256 before candidate runs. Keep
Unknown properties explicit and record reviewed images and ambiguous layers.

Build the baseline into an isolated folder before editing product code. Run the
same sequence with `--reading fast`, `best`, `custom:on:off` and `custom:off:on`,
each into a fresh directory, using the direct DLL recipe and `--root` pointing at
the developer checkout. Wrap each command in `tests/gpu-lane.ps1`; serialize
builds, replays and tests on the 14 GB host. Keep the build log, assembly identities,
report and replay log. Existing model caches retain the replay harness's documented
semantics; these are not cold-start latency measurements.

For each mode, compare baseline to itself to record the starting metrics and
source | baseline | baseline sheets, then use the same commands for a candidate:

```powershell
& $python tests/style-metrics.py $baselineOut $candidateOut --labels $labels --out $metricsOut
& $python tests/style-sheets.py $baselineOut $candidateOut --labels $labels --out $sheetsOut
```

**check-baseline** requires all four `report.json` files to have `succeeded: true`
and `sampleCount: 13`, complete source/JSON/rendered artifacts, saved metric tables
and sheets, and the frozen labels hash. A baseline quality defect is recorded;
it is not repaired by changing a frozen scene or expectation. Unavailable later-unit
diagnostics are not passes. Read the metrics' coverage and limitations alongside
the numbers. `--layout-bench` consumes saved model-free diagnostics and cannot
qualify cleaning.

**check-fonts** runs as part of color-style, overlay and layout-hold in `check-all`.
It verifies the shipped hashes, bundle `FontUri`, direct glyph coverage, shaped
probes and rejection of installed substitutes. Font vectors and mark-height
measurements remain null until T19 unit 6 supplies the measurement extractors.
Record the baseline/candidate output-byte delta with the check evidence.
