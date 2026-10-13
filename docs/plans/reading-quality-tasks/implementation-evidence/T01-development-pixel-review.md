# T01 development pilot: bounded pixel evidence

Independent agent inspection of the original development page and first processing pilot found zero changed RGBA pixels in all eight existing protected artwork rectangles (271,081 comparisons). The captured source is pixel-identical to the frozen source PNG. The flagged face/caption bounding-box overlap contains 342 unchanged source pixels; its left edge includes actual hair/neck artwork. No protection geometry correction is justified. All v1 files and gates remain unchanged.

| Protected region | Compared pixels | Changed pixels |
| --- | ---: | ---: |
| upper-left-face | 27500 | 0 |
| upper-right-face | 21235 | 0 |
| middle-left-face | 92480 | 0 |
| bottom-right-face | 73948 | 0 |
| distance-arrow | 960 | 0 |
| vertical-top-panel-border | 7854 | 0 |
| top-row-panel-border | 23552 | 0 |
| middle-row-panel-border | 23552 | 0 |

This evidence establishes preservation inside the existing eight rectangles for this pilot only. It does not establish whole-page preservation, safe balloon fit, semantic acceptance, or acceptable Thai. The independently observed balloon extent remains a separate local-placement failure. A duplicated numeric source character, two missing incidental sign passages, and loss of the loan proposition remain unresolved.

Private source/render evidence and source/Thai literals stay under ignored local cache. No held page, model, OCR, renderer, or replay was run during this review.

Standalone integrity command, from the repository root:

```powershell
.venv/Scripts/python.exe -B .cache/implement-spec/local-manga/check-development-pilot-pixels-v1.py
```

Private report raw SHA-256: `d57b43ff4135c770db474c28537f098f3522d622e91660ec0983374a8a670688`. Checker raw SHA-256: `a6366b0b0381043b3f3ddf6023d581949bf7808c4e9a959b30fc537cfd387c88`. Integrity-result raw SHA-256: `ac8fc6514f7bcba000b712e65787668fdc4f41aad1ea8ce3412b35f437bf2b31`. The integrity check verifies all bound input bytes, source/captured RGBA identity, all protected pixels, and the flagged overlap; it passed.
