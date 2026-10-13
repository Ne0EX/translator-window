# T01 prospective processing baseline: independent quality classification

All six saved processing runs on executable commit f7eff21 fail the existing frozen-scene evaluator. This is a failing quality baseline, not T01 or reading acceptance. The six trials repeat two development scenes; no held source was processed or inspected through inference.

| Trial | Known blocks | Caption outputs | Exact OCR | Detection misses | OCR errors | Loan losses | Missing main output | Local-boundary failures |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| original-1 | 8 | 6 | 5 | 2 | 1 | 1 | 0 | 1 |
| dense-1 | 2 | 1 | 0 | 1 | 1 | 0 | 1 | 1 |
| original-2 | 8 | 6 | 5 | 2 | 1 | 1 | 0 | 1 |
| dense-2 | 2 | 1 | 0 | 1 | 1 | 0 | 1 | 1 |
| original-3 | 8 | 6 | 5 | 2 | 1 | 1 | 0 | 1 |
| dense-3 | 2 | 1 | 0 | 1 | 1 | 0 | 1 | 1 |

The source denominator is 30 block instances: 24 main passages and six incidental signs. There are 21 caption outputs, 15 exact recognized source instances, six recognition errors, and nine detection misses. Duplicate caption/cover evaluator messages are retained verbatim; they are not extra source instances. All six processing reports have succeeded=false; child exit codes for the first two trials were not observed, while the remaining four are 1. The coordinator's successful exit does not qualify child quality.

Independent observed-Thai review against the frozen source-derived references finds the core meaning retained in 18 of 24 main output instances, lost in three loan passages, and absent in three main paragraphs because detection failed. The loan source is recognized correctly but its temporary-lending proposition is lost; two outputs also contain unintelligible Thai. The paragraph's three survey propositions have no output, so their absence is attributed upstream rather than treated as a separately observed mistranslation. Numeric recovery in one erroneous OCR passage does not pass its recognition gate. Names without source readings retain their declared ambiguity.

Original balloon captions exceed one frozen local container in each run. Each dense heading caption also exceeds its permitted local locator, and rendered source lettering remains below its cover. The original emphasized bubble loses the source's heavy hierarchy. Associated side captions remain last resort and cannot pass required-local placement.

Exact decoded RGBA comparisons inside all existing protected rectangles across all six renders found zero changes in 963,693 compared pixels. The original face-overlap AABB alarm remains recorded, with no changed protected pixel observed. Its protection geometry and all v1 gates are unchanged. This finite comparison does not establish whole-page artwork safety or qualify masks/covers. All three dense render files are byte-identical; original-1 and dense-1 were visually inspected directly.

The private classification and all six existing-evaluator results remain under ignored .cache/implement-spec/baseline/processing-baseline-v1/independent-quality-review-v1/. Classification raw SHA256: 5922ed92e3e7e8268eddd19e53c17f1609fd7e084b07b26532aba85b530506f2. Its 34 bound input/evaluator files remained unchanged after review. Private source/Thai literals and images are absent from this note.

Repeat the existing evaluator from the repository root; each invocation is expected to fail:

```powershell
foreach ($qualityTrial in 'original-1','dense-1','original-2','dense-2','original-3','dense-3') {
  $qualityScene = if ($qualityTrial.StartsWith('original')) { 'original-01-source-review-v1' } else { 'pdf-v1-page-034-source-v3' }
  .venv/Scripts/python.exe -B tests/replay/check-evaluation.py --manifest .cache/implement-spec/evaluation-freeze-v1/evaluation-v1.json --root . --scene $qualityScene --report ".cache/implement-spec/baseline/processing-baseline-v1/$qualityTrial/$qualityScene.json"
}
```

No model, OCR, build, resource sampler, tuning, or production change was run by this review. Timing/resources/budgets remain separately reported. Live compositor visibility, navigation/flicker, complete masks, broad Thai fluency, and real ten-chapter acceptance remain unqualified.
