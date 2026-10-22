# Thai line-break lexicon

`words_th.txt` is the complete, unmodified general Thai word list from
[PyThaiNLP](https://github.com/PyThaiNLP/pythainlp/blob/8fe2ab7d198a89bfe037739563b5046b7d620bd4/pythainlp/corpus/words_th.txt),
commit `8fe2ab7d198a89bfe037739563b5046b7d620bd4`.

- License: [CC0-1.0](https://creativecommons.org/publicdomain/zero/1.0/), as declared
  in the pinned upstream [corpus license](https://github.com/PyThaiNLP/pythainlp/blob/8fe2ab7d198a89bfe037739563b5046b7d620bd4/pythainlp/corpus/corpus_license.md).
- Original SHA-256: `35f65d43ea83b5b981134d5edc3b9afcb64b4ba96146900fc4d312f2940c3265`.
- 62,106 entries; 1,520,247 bytes; UTF-8. No publication-derived entries or filtering.

The app embeds this file, as do the two test harnesses that compile `SubtitleLayout`
directly. Project-reference harnesses use the app's embedded copy. No Python package,
download, model or additional runtime dependency is required.

ICU, Uniscribe and Windows still determine the available token boundaries. This
lexicon raises the cost of a boundary when the complete adjacent Thai tokens form
one dictionary entry. It does not merge tokens, change caption text or prevent an
emergency wrap in a narrow caption. Spaces and punctuation remain explicit pauses.
Dictionary membership is ambiguous in context; it is a preference, not semantic
proof. Names and longer grammatical phrases still need Thai review.
