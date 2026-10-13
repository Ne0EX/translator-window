# T03 candidate contract and owning paths

Status: isolated candidate on implement/t03-passage-completeness. T01 baseline prerequisites, independent frozen membership qualification and final reading acceptance remain open. The red baseline commit 0809f89 and its failed output remain preserved. Root/integration/checkpoint binaries, frozen corpora and baseline reports are unchanged.

The work unit remains one passage with ordered visual blocks. Source/comic detection may assign a frame-local PassageId to collect members; that locator is not semantic identity. Recognition-only cuts stay internal crops within their original visual block. Existing observed joined contours provide connection evidence; shared paper, proximity and plausible Japanese do not create a joined passage. Ambiguous unsplit recognition assemblies retain Unknown membership.

Each TextRegion carries separate text and container Complete/Incomplete/Unknown states, membership evidence, membership confidence, source association and evidence bounds. Confirmed is an operational producer qualifier, not a calibrated probability or a meaning verdict. Unknown membership remains unresolved even for complete visible letters. Complete text inside an incomplete border remains eligible when its membership is confirmed. Missing, blank, incomplete or unknown text blocks make a fresh declared group ineligible.

Independent regions require usable nonempty recognition, Complete text, Confirmed membership and independent detection/source annotation/native paragraph evidence. Groups require observed container connection or source annotation, Confirmed membership, unique orders 0..count-1 and every usable block. Counts outside 1..16, duplicate positions, inconsistent counts and impossible orders fail explicitly; absent members remain a legal unresolved state. Native paragraph assembly is evidence for one ordinary text block only and never proves a joined manga passage.

One readiness decision gates progressive/final/non-manga requests, reused translations and actual rendering. Final OCR cannot bypass it. Supplied stale translations cannot cause an ineligible region to receive either a cover or a caption. Other complete passages remain eligible. Progressive missing results remain pending; final unresolved source stays visible and is reported as unresolved rather than translated.

Source association fingerprints bounded source context, with broader connection support for observed joined contours. Evidence bounds must contain lettering and stay inside the current capture at transport boundaries. Semantic content revision includes exact source, ordered member/count, completeness/evidence/confidence and source association; it excludes position and the legacy coordinate locator. Canonical passage context and revision participate in session reuse; layout cache also includes the revision. No model prompt or translation-worker settings changed.

Exact source verification preserves association through supported scrolling. An already complete canonical context may survive a clipped view only after existing frame/region/proof checks verify matching visible source and its association. The retained context is internal provenance, never trusted from worker JSON. Ambiguous known associations lose retained context rather than choosing a match. Fresh missing/blank groups never receive this exception. Changed source or current membership invalidates affected context/reuse; unverified scale changes invalidate and re-observe.

| Owning path | Contract integration |
| --- | --- |
| TextRegion | Typed states/evidence/confidence; one-to16 validation, readiness/context, coordinate-free revision and retained verified associations. |
| local-ocr/worker.py | Existing contour grouping and recognition crops; bounded source evidence/association, explicit ambiguous state, known metadata roundtrip and group validation. |
| SpatialOcr | Strict source metadata parser, detection/final consistency, known transport/association restoration; native paragraph extraction compatibility. |
| ScrollAlignment | Source/connection proof footprint, shifted evidence bounds and verified visible-subset proof after clipping. |
| LiveTranslationSession | Progressive/final/non-manga dispatch, revision-qualified reuse, verified clipped canonical history and truthful translated counts. |
| SubtitleOverlay | Same readiness for captions/covers, pending/unresolved outcomes, revision-sensitive layout cache and specialized-render gating. |
| Existing replay | Authored fixture evidence defaults; actual worker contract preserved in processing reports; eligible indexed processing requests and explicit unresolved stages. |
| Existing diagnostics | Separate states/evidence/association/revision and unresolved grouping preserved without a meaning pass. |

Model-free controls exercise the real session and renderer: missing/blank siblings, complete text with clipped borders, clipped lettering, unknown text, unknown group/independent membership, non-manga dispatch, malformed counts/order, source change at the same coordinates, and source-verified clipped reuse. Existing contour controls cover vertical/horizontal/diagonal unequal two/three lobes, independent speakers, narration, tails and recognition-only folds. Existing native grouping-to-caption control protects ordinary multi-line paragraphs.

Qualification still required: full independently annotated membership matrix on actual runtime outputs; source producer completeness/evidence estimates against independent visible lettering; verified scale/zoom association (no qualified scale-proof implementation is claimed); actual source/container ambiguity and corruption cases beyond these bounded controls. Detector footprint containment is an observation, not independent proof of complete glyph coverage. No source/model/Thai/prompt tuning or held output exposure occurred. No T03 promotion or universal grouping/reading guarantee is implied.

## Bounded check evidence

Release builds for existing replay and layout-hold projects passed. The existing `--incomplete-passage-only` selector passed 13 real-session controls; `--index-publication-only` passed native paragraph and indexed pending/final publication; the full public fixed-text replay passed all 14 captured views; `local-ocr/check.py --device-self-check` passed using fake runtimes. Existing WFAC010 DPI warnings remain. No real OCR/model workers ran.

Exact commands, outputs, eight changed-code raw hashes and three isolated executable hashes are saved privately in `.cache/implement-spec/t03-candidate-checks-v1/candidate-checks-v1.json`, raw SHA-256 `9c97063ec7d97b8c6b4a0e5231802db8adea6eb596220a222ba0170f85fb8a2f`. The earlier final diagnostic assertion failure remains saved; its expectation was corrected from pending to unresolved for final output, while caption exclusion and exact source pixel assertions remain. This is candidate regression evidence, not T01 acceptance or independent frozen T03 qualification.
