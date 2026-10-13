# Verification fixture provenance

## Author-provided manga OCR fixture

- **Title:** *Give My Regards to Black Jack* / ブラックジャックによろしく
- **Author:** SHUHO SATO / 佐藤秀峰
- **Official download and terms:** https://www.densho810.com/free/
- **Official Japanese volume 1 archive:** https://www.densho810.com/free/dl/001bj.zip
- **Retrieved:** 2026-09-22

The archive is subject to the author's custom free secondary-use terms on the
official page. It is not presented here as Creative Commons or public-domain
material. Anyone acquiring, using, or redistributing the material must review
and comply with the current official terms.

This repository does not include the archive, PDF, rendered pages, OCR output,
or screenshots. Local verification files stay under the ignored
`artifacts/manga-test/` directory. Tests use pages rendered directly from the
unchanged official PDF without manually altering their content.

The original page 12 regression fixture is a 1273 × 1800 PNG rendered with
Poppler:

```powershell
pdftoppm -f 12 -l 12 -singlefile -scale-to 1800 -png artifacts/manga-test/volume1/001bj.pdf artifacts/manga-test/page12
```

The resulting `artifacts/manga-test/page12.png` is the input referenced by the
optional OCR and manga checks.

## Publisher preview corpus

The separate 27-position preview corpus, including the family-chart pages 10
and 21, came from the publisher-hosted reader at:

https://nc.tameshiyo.me/9784094066371

These preview captures are unrelated to the author-provided archive above, and
the archive's terms must not be inferred to apply to them. The repository does
not redistribute preview images, screenshots, OCR output, or derivatives. They
remain local verification inputs under ignored `.cache/` and `artifacts/`
directories; anyone reproducing those checks must follow the publisher's terms.

## Independent source annotation work

T01 source review uses the unchanged author-provided PDF above. Private rendered
pages, exact Japanese transcripts, proposition annotations, and review records
stay under ignored `.cache/implement-spec/corpus/`; none are included in this
repository. An annotation denominator must come from direct source inspection,
including visible passages that detection or recognition misses.

The versioned local source draft now records 100 passages and distinct chart/
sign labels from 23 PDF pages, plus 44 supplemental sound-effect, incidental
text, or punctuation-only regions. Eleven unresolved region groups retain
explicit unknown readings instead of disappearing from the denominator. Records include PDF/image hashes,
page indexes, rendered pixel bounds, ordered visual blocks, visible readings,
completeness, critical source meanings, and ambiguities.

Versions 1 and 2 remain unchanged. Independent source inspection across two
agent reviews checks all 100 main source/English proposition records, including
roles, negation, and numeric thresholds. Version 3 links both review digests,
reconciles an inclusive numeric comparison and a sound-effect repetition count,
and adds 13 explicitly reviewed omission regions without increasing passage
counts. Uncertain stylized effects and ellipsis-only balloons retain explicit
unknown literals. New coordinates are source inventory drafts, not certified
cover masks.

The checks are independent of OCR output and establish the stated source/English
proposition scope only. T01 does not require a human or native reviewer by name.
Canonical Thai judgments, complete visible-text coverage, exact visual safety,
and untouched tuning provenance remain open.

The separate private target-meaning artifact preserves all 100 source IDs. Its
first version received independent agent review: 98 full references were
accepted, one needed a source-specificity correction, and one retained explicit
drug/dose ambiguity. Target version 2 uses the recommended correction and seven
meaning-preserving naturalness suggestions while retaining alternatives and all
31 ambiguity records. Its 99 full references and one partial reference keep
153 source proposition constraints and 204 critical failure descriptions.

The versioned integrity check verifies unchanged IDs/propositions, source and
review hashes, retained alternatives, and numeric/payment invariants. A negative
control rejects an invented four-way junction where the source says only a road
intersection. Reference review does not establish application translation
accuracy, full-page source coverage, rendered Thai, or visual safety.

All current PDF-derived examples are classified as development cases because
the reader confirms prior tuning exposure is unknown. The thirty earlier
reserved candidate IDs remain frozen for provenance; none qualifies as an
untouched holdout. No application inference outputs were used to draft or
reconcile these target references.

The draft is still incomplete. Stylized effects, small incidental lettering,
complete container/protected-artwork expectations, and canonical Thai judgments
remain open. Do not count source/English review alone as a whole-page coverage
denominator or as satisfying the full approximately 100 reviewed passages /
30 untouched holdouts gate. Record candidate exposure if later tuning uses any
reserved passages.
