# Review, evidence and reporting

Read the [workflow](README.md) first. Scores are reviewer judgments; automated
metrics are separate evidence. A small focused check is useful for iteration but
must be labelled as a subset. A full batch requires every expected view, including
missing exports and failed trials in the coverage accounting.

## Paired replay evidence

With the setup variables from the workflow, choose actual set/tag values:

```powershell
$set = Join-Path $qa 'sen-live'
$tagA = 'r18' # Historical example; replace for the current batch.
$tagB = 's18'
$judge = Join-Path $evidence 'sen-judge'
& $python "$qa/tools/judge_sheets.py" $set $tagA $tagB $judge
& $python "$qa/tools/replay_video.py" $set $tagA 'Hy-MT2' $tagB 'Sonnet' "$evidence/senmanga-comparison.mp4" 6
```

Judge sheets show source | A | B and record a manifest mapping to `trial-NN/view-NN`.
Paired tools include only views present in both runs. Compare that intersection to
the declared scene inventory so a failed/missing view is not concealed. Sheets crop
around detected regions; inspect the original full source as well for detection misses.
For joined captions use `captions[].text/lines` and region/passage IDs; a joined
region's individual `translation` field can be empty without the caption being absent.
For an omission claim, inspect the rendered pixels and list every caption with the
matching `regionId`, including margin fallbacks. The existing `inspect_view.py`
prints those captions beside each region and produces an annotated source/render pair:

```powershell
& $python "$qa/tools/inspect_view.py" $set 'trial-15' $tagA $tagB "$judge/inspect-15.jpg"
```

A replay assertion can stop at the first failed region in a view. To report all
recognized regions without captions, compare every region ID with every
`kind=caption` record. Keep that inventory separate from source-text coverage:
undetected text has no region ID, and a margin caption is present even when its
source bubble remains Japanese.
Determine source type from the original pixels and bounds, not the OCR wording or
fallback caption position. A genuine poem or genealogy chart can produce
web-like nonsense and then appear in a margin; that is not proof of browser UI.

Replay video is a labelled slideshow, normally six seconds per screen at 30 fps.
Its crop trims browser chrome and outliers; use full diagnostics to judge those
regions. For example, 32 views × 6 seconds gives the 192-second senmanga r18 video.
That is presentation pacing, not measured inference or reading time.

For a smaller delivery copy, Claude used the following encoding. Keep the original
and inspect the smaller file for Thai readability before sharing it:

```powershell
& ffmpeg -y -v error -i "$evidence/senmanga-comparison.mp4" -vf scale=-2:900 -c:v libx264 -crf 26 "$evidence/senmanga-comparison-small.mp4"
if ($LASTEXITCODE -ne 0) { throw 'Delivery encoding failed' }
```

## Three specialists per manga

Use one Japanese-source reviewer, one Thai-language reviewer and one visual-layout
reviewer per manga. Schedule within the harness and memory limits; nine roles across
three manga do not require nine simultaneous processes. Each writes only its own
`ja.json`, `th.json` or `layout.json`. Give reviewers the same baseline/candidate
identity, full evidence, exact view inventory and current user marks.

| Role | Required review | Scores and counts |
|---|---|---|
| Japanese source | Read source pixels, compare OCR, source coverage, intended lobe/sentence boundaries and translated propositions; distinguish OCR from meaning/distribution errors | `ocr`, `coverage`, `split`, `meaning`; `blue` (optional `meaningErrors`) |
| Thai language | Read actual rendered lines and translation with Japanese context; assess names, subject/register, naturalness, compounds/particles/quotes and cross-lobe phrasing | `naturalness`, `register`, `linebreaks`; `green` |
| Visual layout | Inspect full renders and local crops against source geometry; assess centring, fit, size, white space, overlap, plates, residue and readability | `fit`, `centring`, `sizing`, `cleanliness`; `yellow`, `red`, `orange`, `gray` |

Scores are 0–10; counts are nonnegative defect counts. The established replay schema
is tag → two-digit screen ID → record, for example:

```json
{
  "r18": {
    "01": {
      "naturalness": 6,
      "register": 5,
      "linebreaks": 9,
      "green": 1,
      "notes": "GREEN: quote the actual split and identify the affected caption."
    }
  },
  "s18": {}
}
```

This is a shape example, not a complete score file. Account for both tags and every
expected ID. Grade views with usable evidence; list missing IDs in the coverage
record without inventing numeric scores. Means must disclose their scored-view
denominator. Keep additional defect detail fields when useful. Screen 01 generally
maps to view-00 in replay, while live scorecards begin at 00; the manifest is the
authority. Preserve reviewer/model identity, images actually inspected, count rules
and uncertainty in a companion note or the existing round notes.
Distinguish the translation model/effort from the reviewer model/effort. An agent
opening images is a model review of pixels, not human review. Disclose visible
translator labels and same-family reviewers; their scores are not independent
human acceptance or a reference answer key.

Use the common assignment template in [README](README.md#assignment-template-for-any-agent),
then append the role row above and these requirements:

```text
Review all declared views on both runs. Open the source and rendered images;
text-only review cannot establish visual coverage, fitting or cleanliness.
For each defect give screen/view, caption bounds or region ID, original text,
actual Thai/line break, expected behavior, stage and colour. Separate genuine
source ambiguity from a confirmed defect. Return per-dimension means, colour
counts, five highest-impact issues and the output file. State any unviewed
images or missing evidence. Do not edit product code or call another model.
```

The coordinator checks coverage, JSON shape, ranges and concrete notes before using
the grades. Some round-18 language graders read JSON only; retain that limitation
when comparing their results. Inspect disputed defects and return incomplete review
for completion rather than treating a completed agent job as complete grading.
Derive every score row from the manifest's exact path; do not reconstruct screen
numbers from memory. If a note describes another view, recheck both the note and
its numeric scores against the correct pixels. Superseded candidate notes must not
carry into a fresh output tag without reviewing that candidate's render.

## User rubric

| Mark | Meaning |
|---|---|
| Blue | Incorrect split or joined-balloon distribution |
| Yellow | Thai caption not centred on its Japanese source-text box while remaining inside the intended balloon/container |
| Green | Bad Thai line break |
| Red | Wasted space from inefficiently small text |
| Orange | Font too large |
| Gray | Unreadable free text over art |
| Black | Wrong colour; often the deferred auto-styling feature |
| Pink | A liked treatment to preserve as a reference |

Apply the latest user decisions in the handoff. In particular, gray free text over
art now calls for contrasting fill and outline **without a white box**; older gray
notes requesting a box are superseded. Framed narration remains framed. Translate
connected lobes together and distribute natural Thai clauses per lobe. Readable text
belongs on the page; do not reward moving it to a margin merely to improve fit.
Names stay consistent (Akagi = อาคากิ), and source emphasis/style remains relevant
even while the larger auto-styling feature is deferred.

Report repeated captions consistently: state whether counts are per occurrence or
deduplicated. A title repeated on 26 views must not silently count once in one run
and 26 times in the other. Do not compare means across different view sets, rubrics,
grading depth or fresh/cached translation conditions without declaring the difference.

## Legacy live scorecard

The live helper consumes `run/judge/scores.json`, keyed by manifest screen ID:

```json
{
  "00": {
    "coverage": 9, "translation": 7, "fit": 8,
    "legibility": 9, "styling": 8, "cleanliness": 9,
    "notes": "Concrete defect, source/Thai and location."
  }
}
```

Coverage means readable source is represented. Translation covers meaning, subject,
register and phrasing; fit covers placement, lobe distribution and line breaks;
legibility covers contrast; styling covers source lettering/colour/emphasis;
cleanliness covers residue, empty plates and cover spill. Inspect each judged image.
Keep missing/duplicate/export coverage separate from the score average.

```powershell
& $python tests/read-scorecard.py report $run
```

Validate every `status: judge` entry has all six 0–10 scores before this command:
the helper reports missing-score counts. It writes `scorecard.md`, with the first
judged interval separate from subsequent judged timing medians and their sample
counts. Cold/warm state requires a trace audit. The all-shown marker checks count
equality, not translation correctness. The six-dimension mean includes scored views
only. Specialist replay files are a different schema;
do not pass them to this command or invent an automatic conversion between rubrics.
If a live batch also has specialists, a designated reviewer supplies the explicit
six-dimension judgments from their evidence.

Historical calibration (sample sizes and scoring method matter):

| Run / build | User | Claude |
|---|---|---|
| senmanga Oct 15, `qa/sen-video`, `af0b52a` | 8.5 | 7.80 |
| senmanga Oct 16, `qa/sen-video2`, `fccea0b` | pending | 8.18 |
| comic-days Oct 16, `qa/cd-video`, `fccea0b`, four sampled views | pending | 7.75 |
| tameshiyo Oct 16, `qa/ty-video`, `fccea0b`, four sampled views | pending | 7.04 |

Keep new ratings with the run and link them from the handoff. A changed mean alone
does not prove improvement when the rubric or evidence coverage changed.

## Resolve and retain the evidence chain

After grading, give the resolver the defect files, original source/render/JSON and
code checkout. Require a ranked list with cause and file:line evidence, smallest
general fix, risk to other views, and a specific offline verification. Uncertain
causes remain investigations; a grader's guess is not an implementation requirement.
Preserve the user's investigate-first boundary for Japanese merges.

Keep one round index beside the outputs (or update its existing notes), linking:

- Baseline/candidate Git state, dirty diff when relevant, actual binary hashes and
  versions, runtime, model/prompt/glossary identities, and cache provenance.
- Scene inventory, source hashes/exports, dimensions/DPI/zoom/crop, exact commands,
  start/end timestamps, and expected versus completed/judged/missing views.
- Replay reports/logs, trial JSON/source/render files, lobe audits, placement counts,
  automated-suite logs and skips; live raw recording/traces/resources when run.
- Judge manifests, specialty files or six-dimension live scores, reviewer limitations,
  user marks, resolution findings and the delivered video paths.

This index is a set of links and decisions, not copies of the evidence. Reuse it on
resume. Preserve raw evidence and partial failures until the user approves cleanup.

The final report states what changed, what checks passed/failed/skipped, comparable
quality results, measured live timings only when available, highest-impact remaining
defects, and the exact evidence location. A cached replay, reconstructed video, score
average or successful check suite does not close the separate acceptance gates in
T01/T17. State what each remaining gate needs, then stop when only external gates
remain.
