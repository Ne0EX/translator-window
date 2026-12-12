# Reading QA practice

This is the shared procedure for Codex, Claude and their subagents. Read it before
running or delegating reading-quality QA, comparing translators, recording a read,
grading evidence or reporting a round. It consolidates Claude's October 15–22
practice against the scripts inspected on October 22, 2026.

## Index and authority

| Need | Read |
|---|---|
| Workflow, scope, handoff to another agent | This file |
| Build, offline replay, Hy-MT2/Sonnet/Luna CLI, automated checks | [Replay and checks](replay.md) |
| Live driver, recording, exported layers, timings, video | [Live recording](live.md) |
| Evidence, specialist prompts, schemas, scores, resolution | [Review and evidence](review.md) |
| Current tasks, user decisions, unfinished work | [Implementation handoff](../../plans/reading-quality-tasks/implementation-handoff.md) |
| Formal measurement and release gates | [T01](../../plans/reading-quality-tasks/T01.md), [T17](../../plans/reading-quality-tasks/T17.md) |

Keep procedure here, current status in the handoff, and run results beside their
evidence. Skills and `AGENTS.md` route here rather than maintaining parallel recipes.
The scripts define supported arguments; if a script changes, update its recipe.
The latest user instruction overrides an older rubric or historical example.

## The workflow

1. **Select the evidence and scope.** Read the current handoff and latest user
   marks. Name the baseline, candidate, dataset, translator and claim being tested.
   Distinguish a saved-view replay, a live read and final acceptance. Context or
   documentation work does not authorize starting the app or continuing a QA loop.
2. **Grade, then resolve.** Review the last batch using the specialists in
   [review.md](review.md). Give their concrete findings to a resolver, who identifies
   cause, smallest fix, regression risk and an offline check. Independent evidence
   reading can overlap; a final resolution depends on the grading results.
3. **Reproduce and fix within scope.** Convert relevant live captures into replay
   scenes first. Prefer a small set of affected views plus negative controls for
   iteration. Add regression coverage at the existing OCR, layout, session or replay
   boundary. For parallel developers, assign separate worktrees and output folders;
   reviewers remain read-only except for their assigned evidence files.
4. **Verify locally.** Build the candidate, run focused replay and the affected
   automated projects, then the integrated `check-all` suite. Compare the same views
   on baseline and candidate. Inspect pixels as well as metrics. Repair actionable
   regressions before integration; preserve existing failures and frozen expectations.
5. **Integrate and compare.** Record the integrated binary identity. When a full
   comparison is requested, replay all three manga with Hy-MT2 and the reference
   translator selected by the user (historically Sonnet) using the same build and
   inputs, then generate judge sheets and comparison video. Commit a
   verified implementation round when authorized; do not push or release by default.
6. **Record live when the scope calls for it.** Follow [live.md](live.md) under the
   current live-run authorization. A live read becomes the next batch of evidence.
   An explicitly invoked quality-improvement loop grants one live read per round;
   if the user is using Comet, check first. Otherwise ask before app launch/restart
   or browser driving. An offline refinement request does not itself grant live use.
7. **Report and stop at the right boundary.** Report changes, evidence identity,
   checks, quality findings, timings and remaining gates. Update the existing handoff
   and research log only when facts change. Repeat an explicitly requested loop while
   it has actionable work; stop when implementation checks pass and only external
   gates remain. Implementation completion does not close human review, holdouts,
   live behavior, resource budgets or release acceptance.

Claude's later rounds 14–18 followed the offline comparison path; they were not new
live recordings each time. Do not report their slideshow duration as reading latency.

## Workspace and preflight

The current product checkout is `.cache/implement-spec/product`. QA datasets and
local helpers are siblings under `.cache/implement-spec/qa`. These helpers and private
captures are not all tracked by Git. Check that referenced inputs exist; a clean clone
alone cannot reproduce the saved-corpus comparisons. Do not replace missing tools or
evidence with invented results.

Run this setup in the same PowerShell session as the recipes. Use a fresh run name:

```powershell
$repo = 'D:/Codingspace/translater-window'
$product = Join-Path $repo '.cache/implement-spec/product'
$qa = Join-Path $repo '.cache/implement-spec/qa'
# SDK 10 sits in .tools/dotnet10 on a machine that keeps SDK 8 in .tools/dotnet for older branches.
$dotnet = Join-Path $repo $(if (Test-Path (Join-Path $repo '.tools/dotnet10')) { '.tools/dotnet10/dotnet.exe' } else { '.tools/dotnet/dotnet.exe' })
$python = Join-Path $repo '.venv/Scripts/python.exe'
$round = 'qa-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
$evidence = Join-Path $qa $round
New-Item -ItemType Directory -Path $evidence -ErrorAction Stop | Out-Null
Set-Location $product
$env:PYTHONIOENCODING = 'utf-8'
git rev-parse HEAD
git status --short
```

Before heavy work, inspect available RAM, GPU usage and existing app/OCR/translator/
replay processes. `Get-CimInstance Win32_OperatingSystem`, process inspection and
`nvidia-smi` are useful when permitted. Unavailable inspection means unknown, not
idle. This host has about 14 GB RAM and 6 GB VRAM; earlier concurrent jobs were killed
for memory pressure. Preserve partial outputs, report the interruption and wait for
the user's rerun instruction after a memory kill. Do not change pressure controls.

Use `tests/gpu-lane.ps1` around each model/OCR/live command, once, at the outermost
level. It serializes cooperating jobs only; it does not check RAM or stop an existing
interactive model. Nesting it in another lane invocation can block the child. Build
directories, output directories and shared live settings also need a single owner.
Keep caption/grade analysis parallel where memory permits; keep model work serial.

No training, sealed-holdout access, fixture-specific fixes or changes to frozen
expectations to make checks pass.
Keep private manga captures local. New external destinations or publishing require
the user's instruction. Sonnet QA uses the existing authorized CLI path; it does not
turn the product into a remote-translation feature.

## Assignment template for any agent

Send an assignment with these fields, replacing every placeholder:

```text
Read <product>/docs/agents/reading-qa/README.md, the relevant recipe, and the
current implementation handoff first. Follow the latest user decisions there.
Task: <developer / JA reviewer / TH reviewer / layout reviewer / resolver>.
Scope: <specific defects or complete review>; allowed writes: <exact paths>.
Checkout: <absolute path>; baseline/candidate: <commit, dirty diff, binary identity>.
Evidence: <absolute dataset, output tags, manifest, JSON and image paths>.
Coverage: <all expected view IDs or explicit focused subset and negative controls>.
Translator: <model/prompt identity, fresh or named cache logs>.
Output: <one assigned file, required schema, concrete defects and verification>.
Authorization: <offline only, or exact authorized live action>; resource lane owner:
<coordinator>. Do not start extra model jobs or edit another agent's files.
Return completed/partial/blocked status, checks actually run, images inspected,
artifact paths and remaining uncertainty. Preserve partial work on interruption.
```

Use the harness's agent tools or the repository's cross-agent skill when appropriate;
do not hardcode a session ID or assume Claude-only tools exist in Codex. A grader
cannot approve live activity or expand another agent's scope. Record background task
IDs and final outcomes in the existing round notes so an interrupted session is
resumable from files.

## Audited examples

- Live recording chain: `qa/sen-video/` (`screen.mkv`, `ffmpeg.log`, `run/`,
  `video.mp4`), with `run/judge/manifest.json` and `scorecard.md`.
- Paired replay chain: `qa/{cd-live7,sen-live,ty-live}/out-{r18,s18}/`,
  `judge18/`, and `qa/r18-video/`. Their assembly identity is `369dfa0`;
  the report's separate `identity.commit` pointed at main checkout `121075c`.
- Full-check evidence: the October 22 `check-all-dev-flood` logs passed all 14
  steps; `check-all-dev-fit` failed replay despite 13 other passing steps.
- Transcript provenance: Claude session
  `7e354b69-9d12-4f18-9bee-fc5b05e39650` and its `subagents/`, under
  `~/.claude/projects/D--Codingspace-translater-window/`. The files above are the
  reproducible evidence; transcript claims alone are not a pass.

The examples establish how the workflow was used. They are historical inputs, not
default tags to overwrite or proof that a newer build is qualified.

For the exact historical commands/prompts in that JSONL transcript: live recording
is at lines 11770/11824; the round-18 build and launch at 24221; judge sheets, replay
videos and smaller-video encoding at 24285; file delivery at 24305; and the nine
specialist assignments at 24319–24327. Resolver assignments are at 6834 and 10967;
a separate resolver was not dispatched in every later round. The workflow above
standardizes those useful practices and preserves checks that historical shortcuts
occasionally omitted.
