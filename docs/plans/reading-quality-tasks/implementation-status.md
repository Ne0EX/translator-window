# Reading specification implementation status

Implementation branch: `implement/reading-spec`. Scope remains [specification #19](https://github.com/Ne0EX/translator-window/issues/19) and its seventeen task specifications. Remote-provider backlog remains deferred under that specification. No checkpoint, private content, launcher change, or release is published by this work.

## T01 checkpoint verification — 2026-10-13

Starting source: `e629b78`, containing required checkpoint `2e1f7b4`. Fresh Release runs of the existing full fixed-text replay (including its extended renderer controls) and LayoutHoldCheck session/navigation harness passed. The replay reported fourteen named captured views with exact repeated output. Cached redraw medians in this single run ranged from 0.22 to 2.96 ms. This is renderer-only evidence with fixed text; it does not qualify recognition, translation meaning, model co-residency, live compositor flicker, or ten-chapter reading.

Normal host build/test execution succeeded. The restricted Node child-process environment initially failed NuGet path resolution. NU1900 reports unavailable vulnerability-feed access; the existing WFAC010 DPI-manifest warning remains.

Local ignored evidence: `.cache/implement-spec/baseline/checkpoint-baseline.json` and `historical-scene-index.json`. The latter freezes hashes of 44 historical private fixed-text reports, with 420 regions and 28 reports carrying intended-passage annotations. Those counts are neither independently reviewed passages nor untouched holdouts. Private source imagery and transcripts remain local.

The input observer's 450 ms quiet gate leaves only 50 ms of the proposed 500 ms cached-scroll budget for subsequent observation/proof/publication. The session also requires two quiet capture observations and a 160 ms motion-quiet condition. End-to-end feasibility remains unmeasured; none of these goals is silently revised.

## Remaining task frontier

T01 is in progress. Its public evaluation manifest, negative quality controls, and repeatable renderer measurement report are being implemented. Independent corpus review and executable live/resource measurements remain acceptance requirements. A smaller existing holdout set has already been evaluated and cannot be relabeled as thirty untouched examples.

Production tasks T02–T16 retain the prerequisites in their specifications; no task is promoted solely because candidate code or a synthetic check exists. T17 still requires every hard dependency, T16 disposition, sustained resource checks, exact-candidate local/hosted/fresh-machine checks, direct caption observation, and ten distinct complete chapters.

Track pass/fail/unresolved results independently for detection, grouping, recognition, meaning, distribution, placement, style, navigation and composition. Existing critical semantic failures recorded in `local-model/QUALITY.md` remain failing evidence. No implementation or release acceptance is claimed from this baseline.
