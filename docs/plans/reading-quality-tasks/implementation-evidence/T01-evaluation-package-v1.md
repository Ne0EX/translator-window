# T01 consolidated private evaluation package

Status: one source/annotation package is frozen for the existing evaluator. Full
T01 qualification and final real ten-chapter reading acceptance remain open.

The private manifest combines the existing 14 public replay controls, 23
author-PDF development scenes, and six original-source scenes. Its 43 scenes
retain 250 known visual-block or incidental literals independently of processing
output. Main passages remain distinct from their intended visual blocks. Printed
columns and recognition crops do not create extra placement blocks.

The main inventory contains 136 passages: 100 PDF development passages, six new
original development passages, and 30 freshly reserved original holdout passages.
Linked independent source, Thai critical-meaning and visual reviews qualify 135
main passages. The one unresolved PDF drug/dose reference remains an explicit
partial and is excluded from the fully reviewed count. Only the fresh 30 original
passages qualify as untouched holdouts; historical PDF exposure is unknown.
Public authored controls do not inflate the independent corpus count.

References are reused through frozen artifact hashes. Japanese/source truths,
Thai alternatives and ambiguities, intended visual identities/order, local-first
placement obligations, original raw images and the holdout seal remain unchanged.
Source/container envelopes are locators, not invented safe-interior or cover
masks. Unknown supplemental literals, eleven PDF incidental region groups and
nine original incidental region groups remain explicit coverage gaps. Complete
readable local placement is required; associated side text is the last resort and
never passes a required-local gate.

Private files remain under ignored .cache/implement-spec/evaluation-freeze-v1/:

- evaluation-v1.json and its canonical-JSON SHA256 lock.
- consolidated-review-index-v1.json links source/target/visual review scope.
- pdf-scenes/ projects reviewed blocks into the existing processing boundary.
- annotation-check-v1.json, qualification-check-v1.json and package-integrity-v1.json
  retain concrete command results; check-package-v1.py reuses the existing evaluator.

Manifest canonical SHA256:
28a7f136c7424f899c7167a2b0b667bfbb512fe643bc4fe9777a48f8ff02ba05

Review-index raw SHA256:
86a7ea31886193ff0039865c1e5050ea4ab5ee9f829ce11a350b693c2a80d48f

Validation on 2026-10-13:

- Existing annotation/hash command: PASS, 43 scenes, zero failures.
- Package integrity: PASS, 135 fully reviewed main passages and 30 fresh untouched
  main holdouts; missing-source and disclosed-holdout negative controls fail as intended.
- Existing --qualify command: FAIL with six open evidence failures. It reports no
  corpus-size or untouched-holdout failure. Effective configuration is incomplete;
  hashed latency, resources, live-observation and budget evidence are absent from
  this freeze, and declared timing/resource/live gates remain pending.

Use the existing checker from the repository root:

```powershell
.venv/Scripts/python.exe -B tests/replay/check-evaluation.py --manifest .cache/implement-spec/evaluation-freeze-v1/evaluation-v1.json --root .
.venv/Scripts/python.exe -B tests/replay/check-evaluation.py --manifest .cache/implement-spec/evaluation-freeze-v1/evaluation-v1.json --root . --qualify
.venv/Scripts/python.exe -B .cache/implement-spec/evaluation-freeze-v1/check-package-v1.py
```

The package names one original development scene and one dense PDF development
scene for a prospectively declared baseline-only three-fresh-process collection.
No held input is included in that pilot. It does not claim paired candidate
comparison, measured stage attribution, rendered Thai, source-mask safety, live
compositor visibility, feasible performance budgets or final chapter acceptance.
No OCR/model/resource job was run to consolidate this package.
