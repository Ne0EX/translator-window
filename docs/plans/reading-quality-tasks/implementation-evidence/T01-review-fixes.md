# T01 review fixes

Status: evaluation/reporting corrections implemented; full T01 acceptance remains open.

Null-ID source passages resolve output association from independently frozen bounds
and exact source literals. Ambiguous/multi-block regions fail grouping, nearby OCR
corruption fails recognition, empty detector coverage fails detection, and detected
text without a recognized result remains unreadable. Dynamic report-assigned IDs
do not establish association or bypass required local-container placement.

Every source image referenced by a frozen scene fixture must be a raw-hashed
local-private input. The report's exported source PNG must match all decoded RGBA
pixels and dimensions of that frozen source. Reencoding alone is permitted; pixel
tolerances and resizing are absent. Missing/corrupt PNGs, decompression bombs and
images above the 16-million-pixel boundary fail before pixel loading.

The renderer and structured timing report share the same nine-sample count and
1000/60-ms median budget. Execution, iteration count and budget are unchanged.
Windows CI selects Python 3.12 and installs only the already-required Pillow 11.3.0.

Validation on 2026-10-13:

- Existing Python environment: check-evaluation.py --self-check passed, including
  independent null-ID, corrupted/ambiguous/missing/unreadable association cases,
  dynamic-ID local placement, changed-image lock rejection, mismatched report pixels,
  reencoded identical pixels, missing/corrupt PNGs and pre-decode size/bomb guards.
- Isolated Release build plus --performance-self-check passed; only existing high-DPI
  manifest warnings were reported. No renderer or model was invoked by this command.
- The saved fourteen frozen renderer reports retain thirteen passing cases and the
  unresolved stylized-heading failure. Derived unregistered controls were not evaluated
  by this manifest check; their existing renderer assertions remain separate.
- git diff --check passed.

Private images/transcripts were not committed. No heavy renderer/inference rerun,
fresh live observation, independent human review, resource baseline or full T01
acceptance is claimed here.
