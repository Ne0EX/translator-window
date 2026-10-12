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

The initial local draft records 60 passages and distinct chart/sign labels from
12 PDF pages. It records PDF/image hashes, page indexes, rendered pixel bounds,
ordered visual blocks, visible readings, completeness, role/proposition/negation/
numeric meanings, and explicit source ambiguities. Its reviewer provenance is
agent visual review independent of OCR results; it is not a claim of native
Japanese or Thai review. Thirty passages are reserved before new tuning as
holdout candidates. No recorded tuning exposure was found for the first six
pages in the inspected repository evidence, but undocumented history remains
unknown: the candidates do not yet qualify as verified untouched holdouts.

This draft is incomplete. Sound effects, small incidental lettering, complete
container/protected-artwork expectations, canonical Thai judgments, and a second
source review remain open. Do not count it as a whole-page coverage denominator
or as satisfying the approximately 100 reviewed passages / 30 untouched holdouts
gate. Candidate exposure must be recorded if later tuning uses any of them.
