# Name hints and Japanese region investigation

2026-10-22 continuation of Claude session
`7e354b69-9d12-4f18-9bee-fc5b05e39650`. This assessment reads the saved experiments,
current code, round-18 grades and source crops. It does not rerun OCR or inference,
claim a new translation-quality score, or introduce a new region strategy.

## Name experiment: retain terminology, reject role hints for now

Claude's `scratchpad/names/variants.json` has 18 development sentences with four
Hy-MT2 outputs each. `prompts.py` defines the treatments. The original scratchpad
is under `C:/Users/magic/AppData/Local/Temp/claude/D--Codingspace-translater-window/7e354b69-9d12-4f18-9bee-fc5b05e39650/`.

- V0 calls the production prompt **without a series tag**. V1 replaces that prompt
  with a small hand-supplied glossary. This does not establish an improvement over
  the existing production series sheet: that sheet already contains 不動 and 椿月.
- A terminology reference helps `ねえ不動`: the saved V1 gives `เฮ้ ฟุโด` where V0
  gives `เฮ้ ไม่ต้องพูดอะไรแล้ว`. But 椿月 still becomes `ชูบากิ` despite the supplied
  `สึบากิ`. A prompt reference alone does not enforce spelling.
- V2 changes both the prompt format and the supplied linguistic information.
  GiNZA notes leak as `[Background Information]`, Thai equivalents and an English
  gloss. For `ほらっアンタも拾えっ`, the hint/output reverses who does the picking up.
- V3 uses agent-written oracle hints, yet also leaks notes and retains errors.
  All four variants render `私まだ見してもらってないじゃん` as the speaker not having
  shown something to the listener, reversing who has not been shown it.
- These are selected development examples, not blinded semantic grading. A next
  parser experiment must hold the prompt format and series glossary constant,
  compare hints on/off, and grade leakage, relationships and name consistency.
  Do not add GiNZA to the product from this evidence.

`evalner.py` uses an agent-created 80-name list and counts substring containment
in either direction as a match. Its “today” UniDic variant is also narrower than
`names.glossary` (person/place tags only). The saved totals—UniDic 56/64 candidates
and 54/80 gold strings, GiNZA 53/85 and 45/80, UniDic plus honorifics 84/105 and
66/80—are loose development hit counts, not exact entity precision/recall or a
qualified production comparison. Honorifics raise coverage and false positives;
they do not settle unknown name readings. No parser dependency or training is added.

### Concrete implementation from the user's correction

The existing `mada-kimi-wo-miageteru` series entry now prefers **อาคากิ** for 赤城.
Its two obsolete spellings remain scoped editor aliases. Prompt construction now
keeps one reference per Japanese term: the explicit vocabulary/series entry wins
over automatic dictionary readings in both canonical and contextual prompts.
Previously both conflicting readings could appear together.

The shared editor now handles mixed and repeated aliases, preserving already
correct spellings even when an alias is a substring of them. Source-term and
series/context matching still gate edits. Canonical prompt revision becomes v5
in the worker, C# caller and contract fakes. The deterministic model-contract
suite passes, including connected-passage, precedence, mixed-alias and scope
controls. Actual fresh Hy-MT2 output and chapter-level quality remain to be checked.

## Japanese regions: more than one cause

Evidence is `../dev-ja-qa/` beside product, plus
`../qa/{cd-live7,sen-live,ty-live}/out-s18/` and `judge18/ja.json`.
Numbers below are the existing trial/grade numbers; trial 23 can contain
`view-22`, so preserve this mapping. Probe output survives in Claude subagent
`agent-a357a9589ec401d41.jsonl`; saved crops were inspected again in this continuation.

| Case | Verified behavior and implication |
|---|---|
| sen 15 | Detector/refinement/recognition retain `[2168,1792,178,175]`. The source has two lettering groups in an irregular cloud/jagged container. This needs recognition of internal text groups, not simply a lower detector score threshold. |
| sen 17 versus 18 | The same narration has two detector boxes in 17 but one `[1394,340,367,200]` union in 18. Raw proposals favor that union, and refinement leaves it intact. Open narration cannot rely on closed-balloon paper contours. |
| ty 12/13 | Geometry already splits the union into two boxes, but marks them as one `joined:*` passage. Round-18 Japanese review identifies separate speakers. This is passage-membership error after geometric splitting; another split alone cannot repair it. |
| cd 22 | The two lobes are already separate blocks in one passage. The left lobe's `recognition_parts` finds two crops, but they remain one visual block. Internal paragraph layout and semantic passage identity must be distinguished. |
| ty 23 | The detector keeps `[1459,912,281,511]`. The contour probe finds three corners: two candidate lines hit lettering, the short third fails length. It correctly declines those cuts; blindly relaxing ink clearance would cut text. The two framed narration areas need better boundary evidence. |
| ty 17 poem | `[2765,273,320,741]` includes several columns, ruby and art. No dominant paper label is selected. Whole-crop OCR hallucinates dates and unrelated words; hand-selected subcrops improve only portions. Ruby removal helped one other poem but not another, so it is not a general remedy yet. |
| ty 20 chart | `split_chart_regions` recovers nine attached labels at its larger scale but rejects replacement because not all original seed text is covered. The source shows another unconnected lower-left label. Removing the guard would discard text; recover the missing label while retaining coverage. |
| Confidence filtering | Saved garbage at sen22 scores −0.006 while a legitimate sen22 line scores −0.039. A single OCR beam-score threshold cannot safely separate them. |

The additional sen30 probe shows a coverage risk in `paper_pieces`: it emits
partial boxes recognized as `この私に` and `いの` from coloured lettering. Its
paper/glyph grouping deserves a negative control in any contour change.

### Recommended next implementation choices

1. **Separate geometric blocks from passage membership.** Keep proven connected
   balloons as one translated utterance, but do not infer one speaker merely from
   an open paper component or detector union. Start with ty12/13 negatives and
   existing connected-balloon positives. Preserve ordering and atomic publication.
2. **Add recognition of internal paragraph groups without changing passage meaning.**
   Investigate source-scaled inter-column/inter-group gaps for sen15/18 and cd22;
   retain one canonical translation where it is one utterance. Compare repeated
   views such as sen17/18 so a change in viewport position cannot change grouping.
3. **Repair chart coverage first; keep poem OCR a separate experiment.** The chart
   probe provides a concrete missing-label diagnosis. Preserve the guard and test
   ordinary narration negatives. For poems, compare bounded column/ruby variants
   against clean dialogue and coloured lettering before choosing a recognizer path.

The user subsequently authorized option 2 for the supplied sen15 and cd22 photos.
It is integrated as `36c75c5`. Both sources produce the requested two and three
ordered blocks at five resampled scales. A two-view native OCR/Hy-MT2 replay also
recognized the exact expected Japanese groups and published every caption.
Evidence is in `../qa/r19-resume-20261022/` and
`../dev-ja/.cache/paragraph-evidence/`. Open narration such as sen17/18 remains
outside this closed-container fix.

Options 1 and 3 remain investigation proposals. Do not ship broader cuts, drop
unreadable regions, or claim success by reducing caption counts. Keep all source
text accounted for. No sealed holdouts, live navigation or app launch were used.
The later native replay is separate from the historical investigation above.
