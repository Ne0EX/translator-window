# Reading specification implementation status

Implementation branch: `implement/reading-spec`. Scope remains [specification #19](https://github.com/Ne0EX/translator-window/issues/19) and its seventeen task specifications. Remote-provider backlog remains deferred under that specification. No checkpoint, private content, launcher change, or release is published by this work.

## T01 checkpoint verification — 2026-10-13

Starting source: `e629b78`, containing required checkpoint `2e1f7b4`. Fresh Release runs of the existing full fixed-text replay (including its extended renderer controls) and LayoutHoldCheck session/navigation harness passed. The replay reported fourteen named captured views with exact repeated output. Cached redraw medians in this single run ranged from 0.22 to 2.96 ms. This is renderer-only evidence with fixed text; it does not qualify recognition, translation meaning, model co-residency, live compositor flicker, or ten-chapter reading.

Normal host build/test execution succeeded. The restricted Node child-process environment initially failed NuGet path resolution. NU1900 reports unavailable vulnerability-feed access; the existing WFAC010 DPI-manifest warning remains.

Local ignored evidence: `.cache/implement-spec/baseline/checkpoint-baseline.json` and `historical-scene-index.json`. The latter freezes hashes of 44 historical private fixed-text reports, with 420 regions and 28 reports carrying intended-passage annotations. Those counts are neither independently reviewed passages nor untouched holdouts. Private source imagery and transcripts remain local.

The input observer's 450 ms quiet gate leaves only 50 ms of the proposed 500 ms cached-scroll budget for subsequent observation/proof/publication. The session also requires two quiet capture observations and a 160 ms motion-quiet condition. End-to-end feasibility remains unmeasured; none of these goals is silently revised.

## Remaining task frontier

T01 is in progress. Its evaluation manifest, negative quality controls, identified renderer/complete-processing reports, Windows resource collector and lightweight CI callers are implemented. The six-run complete-processing baseline has six measured phase completions and six failed quality verdicts, with five resource reports. Baseline measurement does not require existing model/placement assertions to pass. Live action/navigation, warm/cached and source-off/on timing, sustained/full resource attribution and feasible budgets remain open, alongside independent corpus/quality classification requirements. Later source-cover/mask/local-placement acceptance and T17 release evidence remain separate; the qualifier's combined pending array does not define T01 completion. Earlier evaluated holdouts cannot be relabeled as untouched.

Production tasks T02–T16 retain the prerequisites in their specifications; no task is promoted solely because candidate code or a synthetic check exists. T17 still requires every hard dependency, T16 disposition, sustained resource checks, exact-candidate local/hosted/fresh-machine checks, direct caption observation, and ten distinct complete chapters.

Track pass/fail/unresolved results independently for detection, grouping, recognition, meaning, distribution, placement, style, navigation and composition. Existing critical semantic failures recorded in `local-model/QUALITY.md` remain failing evidence. No implementation or release acceptance is claimed from this baseline.

## Implemented T01 tooling and retained feature branches

- `implement/t01-evaluation`: frozen synthetic manifest and report checks.
- `implement/t01-baseline`: identified renderer measurements, raw samples, resource point samples, and failure retention.
- `implement/t01-corpus`: independent source-only corpus draft and sanitized provenance.
- `implement/t01-ci`: lightweight evaluation/reporting checks in the existing Windows workflow.
- `implement/t01-review-fixes`: independent association and frozen source-image validation corrections from review.
- `implement/t01-measurement-protocol`: prospective counts, run order, noise rules and resource attribution for later comparisons.
- `implement/t01-resource-report`: timestamped Windows process, machine and GPU point samples with explicit lifecycle and missing-counter evidence.
- `implement/t01-corpus-meaning`: independently reviewed Thai reference meanings and critical source constraints.
- `implement/t01-corpus-visual`: source blocks, clipping, hierarchy and protected geometry with local-placement obligations.
- `implement/t01-local-manga-viewer`: a source-only local image viewer for repeatable navigation without disturbing the reader's browser.
- `implement/t01-original-corpus`: new original local test pages and independent annotation of reserved holdouts.
- `implement/t01-processing-measurement`: opt-in complete-processing stage events, exact identity and retained failures.
- `implement/t01-baseline-results`: sanitized six-run processing/resource results and remaining measurement gates.

Completed features are integrated into `implement/reading-spec`; each remaining feature keeps a separate branch and worktree as requested.

The structured renderer run on `3bf33f1` passed all fourteen measured fixtures and retained 126 ordered repeated-layout samples. Per-fixture medians ranged from 0.1918 to 2.639 ms; worst observed redraw was 6.6395 ms. Detailed identity, raw samples and limitations are in ignored `.cache/implement-spec/baseline/renderer-run-01.json`. This instrumentation measures the existing renderer; it changes no production behavior.

A separate untimed diagnostics replay passed the existing renderer assertions. Checking the fourteen frozen scene reports produced thirteen passes and correctly retained the intentionally missing stylized heading as `unresolved-before-recognized-text`. Additional dynamically generated renderer controls are outside the fourteen-scene evaluation manifest and retain their own renderer assertions.

The first private corpus version has sixty source-only draft annotations over twelve directly inspected author-provided PDF pages and thirty reserved holdout candidates. Current source PDF, page-image hashes, rectangle bounds, and draft identity pass integrity checks. A separate source review checked all sixty main readings, critical roles, numbers and negations against the images. It clarified one English gloss and identified omitted ruby, patient vocalizations and a payment arrow needing protection. Full visible-text/container/artwork annotation, Thai judgments and tuning-exposure verification remain unfinished; these drafts do not yet satisfy the corpus gate.

Review corrections are integrated in `5981f19`. Null-ID processing reports are associated using frozen source bounds before recognized literals are checked; ambiguous or combined blocks remain grouping failures. Every referenced private source image requires a frozen raw hash, and report images must match its decoded pixels. Corrupt, missing and oversized images fail the check. Integrated Python negative controls and the Release C# reporting self-check pass. Qualification still deliberately fails the outstanding identity, reviewed corpus, untouched split, latency, resources, live-observation and feasible-budget gates.

The separate v3 private corpus freeze preserves one hundred main source annotations over twenty-three pages, with forty-four supplemental text regions and eleven explicitly unresolved region groups. All three version integrity checks pass. V1 and v2 remain unchanged. Independent review now covers all one hundred main source readings/English propositions and the v2 supplemental regions. V3 corrects an inclusive numeric threshold, a repeated-character count and reviewed omitted effects and silent balloons. The thirty reserved holdouts still have no qualifying untouched status. Source/English proposition review does not close the source/Thai meaning/visual gate.

The prospective [measurement protocol](implementation-evidence/T01-measurement-protocol-v1.md) is integrated with explicit counts, alternating order, noise rules, source-motion-end definition, censored timeouts, process ownership and point-versus-peak limitations. It preserves the proposed budgets as unconfirmed; previous renderer samples are exploratory. Intentional declared baseline/candidate changes are permitted; drift from declared identities or unmatched conditions invalidates pairing.

An isolated Release self-contained baseline app is built from `cbfd3d0`, with production source unchanged from `e629b78`, and opens successfully. Local `isolated-baseline-identity.json` records executable hashes and module ID `6ceea699-fe9a-42d6-97fd-bdf58ec8a213`. The previously running app identified itself as `df53db7` and is not substituted for the checkpoint baseline. No launcher is changed. Reader-window observation succeeded after an initial Computer Use app-approval timeout. The declared untimed pilot did not start: the input helper rejected Start as outside the app bounds and keyboard focus did not advance. Its local result preserves that setup limitation; its own empty export request was removed. No live timing, compositor or flicker acceptance is inferred. Translation remains stopped.

A second untimed pilot reached Start after maximizing the app controls. It retained two actual accepted-layer exports on the identified module: the first failed for an empty layer while controls occupied the desktop; the later nonempty layer passed artifact/source-literal/caption-association checks. The required main passage remained in a side margin, so this is not required-local placement success. The export also includes browser controls and an occluding terminal; it is not a clean manga view or compositor/flicker proof. Normal Stop released the OCR/translation workers. Private results are in `live-pilot-02-result.json`.

Repeated tests now move to local manga source windows as requested. Side captions are a complete associated last resort after safe readable local placement fails; they never satisfy required-local acceptance. One original development page and five newly generated reserved pages are saved locally under `.cache/implement-spec/local-manga/`. The latter contain thirty intended main passages and are sealed separately from the development viewer before any OCR/translation work or tuning. Pixel, meaning and visual review remain pending; requested image-generation text alone is not ground truth. The reader confirmed uncertainty about the earlier PDF's tuning exposure, so its reserved candidates remain nonqualifying.

The integrated Windows resource collector passes its bounded native self-check. A five-second stopped-app apparatus pilot retained six declared endpoint-inclusive point samples. Available RAM ranged from 1,037,049,856 to 1,075,630,080 bytes, crossing below the proposed 1 GiB reserve even without OCR/translation workers. This is standby evidence, not co-resident peaks, latency or sustained paging attribution. This apparatus pilot predates the processing collection below; sustained attribution and budget feasibility remain open.

## T01 complete-processing collection — 2026-10-13

The [sanitized baseline results](implementation-evidence/T01-processing-baseline-v1.md) record three original and three dense development runs on unchanged declared binaries with forced CUDA recognition/translation and CPU detection. All six completed measured processing phases; all six retained failed quality assertions. Median processing intervals were 10986.2588 ms (original) and 10515.2312 ms (dense), including recorded observer overhead and excluding diagnostic image export/final quality verification. These are fresh-process saved-image trials after asset hashing, not cold-storage, warm/cache or live-navigation evidence.

Five late-attached resource windows retained 45 points; original-1 missed collection. Minimum available RAM was 380141568 bytes, below 1 GiB; minimum NVIDIA free framebuffer was 688914432 bytes, above 512 MiB only at sampled points. Startup/subsecond peaks and sustained attribution remain unmeasured. Whole-machine paging cannot establish process or pagefile-only attribution. The first two child exit codes are unknown; the last four are 1. T01 is not closed, and no quality, optimization or release acceptance is claimed.
