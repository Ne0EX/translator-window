# OCR worker: stopped at B, no production fix retained

2026-11-28. Worktree HEAD: `bcbb0c876fbbc39cc85054ec66b7d3514d331311`.
No commit, model inference, other agent call, edit outside `local-ocr/`, or copied capture asset.

B is incomplete. C, D and E were not started, following the instruction to finish and
verify each item before proceeding and to stop rather than force a risky change.
This is not a Sen-dev pass or evidence that the backend is stable.

## Confirmed cause and stopping condition

`worker.py:1710` iterates `owners.items()` after `worker.py:1687` and
`worker.py:1694-1701` filter the accepted groups. The mixed branch returns at
`worker.py:1742`, before the whole-glyph/coverage checks at `worker.py:1747-1751`.
The new saved-pixel check reproduces the exact reported counters/strokes in 75,
78, 144 and 190, including the separate 144 date-box reproduction.

I tried validated groups, closed-paper/glyph qualification and a unique whole-component
ownership guard that retained the parent on failure. It retained all seven supplied
parent envelopes, including ruby and punctuation, but regressed protected TY 17/16.
The production experiment was reverted completely. `worker.py` has no final diff.

The conflict is reproducible in the existing `check.py:1394` control:

- Main detector envelope: `[2765,273,320,741]`.
- Independently detected narration: `[2669,322,120,428]`.
- Baseline emits three joined balloon lobes and the independent narration.
- The last experimental guard emits the original broad envelope and the narration,
  losing the required three-lobe grouping.
- The first unaccounted component in that attempt was `[2859,314,7,8]`.
  The original mixed branch discards this residual through its known-owner/open
  remainder logic at `worker.py:1726-1738`. Raw dark-component conservation cannot
  establish whether such rejected content is lettering or artwork.

An earlier attempt also mistook detector-clipped artwork for glyphs. For example,
the apparent pixel at `[2923,273]` belongs to a `960x1334` connected component in
the available context, with 427888 dark pixels. Following components beyond the
detector edge removed that false glyph, but did not resolve the residual-art
ownership conflict above. The next implementation needs source-supported
lettering/art ownership for the mixed remainder; skipping all unaccounted
components or retaining the broad parent would evade one side of the required
checks. No exemption or weakened assertion is retained here.

The exact producing call for Sen 168/180 remains unproven: both reconstructed
parents already remain whole on baseline. This check cannot establish recovery
of those parents from actual detector output.

## Retained files

- `check_display_ownership.py`: model-free private saved-pixel checks for all six
  B views, plus the smaller 144 date envelope. Requires exact original-parent
  geometry, absence of the documented independent scraps, and exactly one owner
  for every dark pixel in the supplied parent. It runs all seven cases before
  raising, so later failures remain visible. It references existing captures
  without copying them.
- `ocr-worker-report.md`: this report.

No changes remain in `worker.py`, `check.py` or `cleaning_checks.py`. The generated
`synthetic-check-results.json` was removed after its result was recorded below.

## Geometry before / rejected experiment / final

All envelopes are reconstructed fixture inputs, not recovered pre-grouping
detector outputs. 180's envelope was selected from the inspected original capture;
the other envelopes come from `debug-sen.md`. Dark-pixel counts are conservative
geometry diagnostics, not a classified lettering mask or an OCR score.

| Sen fixture / supplied parent | Baseline children | Experimental children | Final children | Final unowned / multiply owned dark pixels |
|---|---:|---:|---:|---:|
| 75/02 `[1820,1764,502,149]` | 13 | 1 | 13 | 34286 / 73 |
| 78/05 `[1466,1278,100,270]` | 10 | 1 | 10 | 6900 / 74 |
| 144/11 `[1730,1871,510,65]` | 8 | 1 | 8 | 10721 / 413 |
| 144/11 date `[2057,1871,183,61]` | 3 | 1 | 3 | 0 / 326 |
| 168/11 `[1402,1812,243,53]` | 1 | 1 | 1 | 0 / 0 |
| 180/11 `[1665,1988,440,58]` | 1 | 1 | 1 | 0 / 0 |
| 190/09 `[1489,335,82,538]` | 8 | 1 | 8 | 5811 / 611 |

Every experimental one-child result was the exact supplied parent, with zero
unowned or duplicate dark pixels. Those results are rejected because the protected
TY control failed. The final five failing cases remain failures; the two unchanged
cases are not credited as fixes.
The seven-envelope pass preceded the last context-component adjustment. That last
attempt was checked against TY and rejected; the Sen envelope check was not rerun
on that final intermediate revision. There is no fully verified candidate.

## Commands and exit codes

Commands ran from this worktree in PowerShell. In the tables below:

```powershell
$py = './.venv/Scripts/python.exe'
$sprint = 'D:/Codingspace/translater-window/.cache/implement-spec/qa/sprint-16-20261128'
$jobs = 'D:/Codingspace/translater-window/.cache/implement-spec/qa/tools/jobs.py'
```

These aliases abbreviate the actual literal arguments used; no different Python
installation was used. Exit codes below are process exit codes, not inferred from
PASS lines. GPU-required modes were not run.

| Final-state command | Exit | Result |
|---|---:|---|
| `& $py local-ocr/check.py` | 0 | Full default model-free branch |
| `& $py local-ocr/check.py --device-self-check` | 0 | Full explicit self-check branch |
| `& $py local-ocr/check.py --check-ownership` | 0 | Ownership checks |
| `& $py local-ocr/check.py --check-cleaning` | 0 | 17 cleaning checks |
| `& $py local-ocr/cleaning_checks.py` | 0 | 17 cleaning checks; no models/GPU |
| `& $py local-ocr/check.py --visual-source-check "$sprint/out-v22n/ty"` | 0 | Existing saved TY checks, including the known-narration control |
| `& $py local-ocr/check.py --visual-source-check "$sprint/out-v22n/sen-dev"` | 1 | Unsupported fixture layout: `check.py:1344` expects TY `trial-21/view-20.captured-view.png`, which is absent in Sen; not a Sen geometry pass |
| `& $py local-ocr/check_display_ownership.py $sprint` | 1 | All seven cases executed; five fail, two unchanged controls pass |
| `git diff --exit-code -- local-ocr/worker.py` | 0 | No production diff |
| `git diff --check` | 0 | No whitespace errors |
| `git status --short` | 0 | Only the two retained files are untracked |

Intermediate verification commands, before reverting:

| Command | Exit(s), in execution order | Interpretation |
|---|---|---|
| `& $py local-ocr/check_display_ownership.py $sprint` | `1, 1, 0, 0, 0` | Baseline five failures; first attempt variable-shadowing error; three successive revisions passed the seven envelope checks |
| `& $py -c "import sys; sys.path.insert(0,'local-ocr'); import check; check.check_mixed_visual_blocks(); check.check_empty_mixed_lettering(); check.check_separate_balloons()"` | `1, 0` | First candidate broke mixed lobes; following candidate passed all three synthetic controls |
| `& $py local-ocr/check.py` | `0` | Intermediate candidate passed default checks, but failed private TY controls |
| `& $py local-ocr/check.py --visual-source-check "$sprint/out-v22n/ty"` | `1, 1, 1, 1` | First three attempts failed the main TY 17/16 split; final attempt passed it but failed its known-narration variant |
| `& $py $jobs status $sprint` | `0` | Read job state; existing failed/short historical replays remain coordinator-owned |

Read-only diagnostic Python commands (all exit 0):

- `json.loads(Path(.../trial-42/view-11.json).read_text(encoding='utf-8-sig'))`:
  inspected schema and source metadata.
- Enumerated `regions` (`id`, `bounds`, `recognizedText`) in
  `out-v22t/sen-dev3/trial-{30,42}/view-11.json`.
- Five `sys.settrace` probes around `paper_pieces` / experimental `complete`,
  invoking `visual_regions` on saved TY 17/16 with the main envelope above;
  the last also supplied the known-narration envelope. Printed rejected component
  bounds and proposed owners; no mutation or model calls.
- One `cv2.connectedComponentsWithStats` probe on the same capture's context
  `[2445,0,960,1334]`, querying `[2923,273]`: established the clipped-art component.

Source inspection used `Get-Content` (UTF-8 re-read after initial default-encoding
mojibake) for the complete diagnosis, reading-QA README, domain instructions,
handoff, CONTEXT, Ponytail skill, and relevant worker/check/cleaning ranges;
`rg` for definitions/callers; and `Get-ChildItem` / `Get-Item` for available inputs.
Those shell invocations exited 0 except the private-debug-temp search, which
exited 1 (access denied). `rg --files docs/adr` found no ADR directory, and
`rg --files -g AGENTS.md local-ocr` found no nested instructions; their combined
inspection invocation exited 0 after its final successful command. No escalation
was attempted for the private temp folder; all needed reproductions used the
authorized saved views instead. The original Sen 180 capture was viewed directly.

Revert/cleanup commands (exit 0):

```powershell
& $py -c "import pathlib,subprocess; p=pathlib.Path('local-ocr/worker.py'); p.write_bytes(subprocess.check_output(['git','show','HEAD:local-ocr/worker.py']))"
# Restore the original worktree CRLF form after the content-only revert.
& $py -c "import pathlib,subprocess; data=subprocess.check_output(['git','show','HEAD:local-ocr/worker.py']); pathlib.Path('local-ocr/worker.py').write_bytes(data.replace(b'\r\n',b'\n').replace(b'\n',b'\r\n'))"
Remove-Item -LiteralPath 'local-ocr/synthetic-check-results.json'
```

## Unrun work and inference requirements

No C/D/E fixtures or new geometry assertions were implemented: Sen 8/07,
100/03, 29/04, 96/11, profile 14/01, 38/01 and 88/03 remain unverified here.
No new rendering/coverage checks were run for the other named TY, KJ or Sen
controls; existing TY checks are only geometry evidence.

`--unload-gpu-check`, `--model/--image` inference modes, .NET projects,
`tests/check-all.ps1`, fresh OCR/Thai, cleaning inference, layout replays,
the complete 192-view run and the ten-title final check were not run.
No .NET command was needed, so no alternative dotnet binary was used.

After a safe implementation, the coordinator still needs raw detector-parent
provenance (especially 168/180), full OCR reading/order, faithful Thai, complete
cleaning and local caption coverage on all fixtures, followed by the required
control checks and complete pinned 192-view run. Nothing in this report establishes
any of those model-dependent outcomes.
