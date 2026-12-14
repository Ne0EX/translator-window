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

## Sprint workflow

A sprint wraps every finished dev or QA step in the same two gates, then repeats
(user decision, November 23, 2026). The coordinator owns the lane, builds and fixes;
the two roles below are read-only except for their own sprint file.

1. **Work.** The coordinator finishes one dev change or QA run (steps 3–6 above).
2. **QA grader** (`.claude/agents/qa-grader.md`; Codex: the assignment template with
   that file's role text). It grades *all* the quality work of the sprint: the code
   diff against its claim and checks, and the evidence with the three specialist
   rubrics in [review.md](review.md). It writes `grade.md` with a verdict
   (`pass`/`fix`/`blocked`), scores, and each defect with its evidence path.
3. **Debugger** (`.claude/agents/debugger.md`). From `grade.md` and the evidence it
   ranks causes with file:line proof and proposes the optimal fix or enhancement
   per defect: smallest general change, regression risk and the offline check that
   proves it ([resolver contract](review.md#resolve-and-retain-the-evidence-chain)).
   It writes `debug.md`; it does not edit code.
4. **Next sprint.** Codex workers implement the top-ranked in-scope fixes (user decision,
   November 24, 2026), each in its own worktree via the `cross-agent` skill; Codex may also
   take the debugger role or a second review. The coordinator reviews every Codex diff,
   builds, runs the checks and commits; a Codex "done" is never a pass. The cycle repeats
   from step 1 on the new candidate.

Keep each sprint in `qa/sprint-NN-<yyyymmdd>/` (`sprint.md` index with identities and
commands, `grade.md`, `debug.md`). Stop by step 7: a `pass` verdict with only external
gates left, a fix that needs a user decision, a memory kill, or no actionable defect.
Live reads, test-split access and pushes keep their existing authorization.

### Long-running jobs (replays, Codex graders, debuggers and workers)

Added November 28, 2026 after a sprint lost hours to stalled runs, orphaned replays and
regressions found only after a full GPU replay. Tools live in `qa/tools/`.

- **Track.** `python qa/tools/jobs.py status <sprint-dir>` lists every replay set
  (trials done / declared, report result, minutes idle) and every Codex log. Run it
  before reporting progress. `STALLED`, `STOPPED (no report)` and `SHORT by N` are
  defects to resolve, not states to wait on.
- **Start Codex with stdin closed.** `codex exec ... < /dev/null`. Without it a
  background run waits on stdin forever and writes a 39-byte log. Confirm the log is
  growing a minute after launch.
- **Stop with the tool.** `python qa/tools/jobs.py stop <sprint-dir>` ends the replay
  loop before its children. Killing only the replay process lets the loop start the
  next set.
- **Gate before the GPU.** A candidate build gets a full replay only after (1)
  `tests/check-all.ps1` passes 22/22 and (2)
  `python qa/tools/preflight.py <candidate-build> <baseline-build> <baseline replay-out>...`
  reports no new failures. The preflight re-lays-out every saved view without models
  (about 12 minutes for 260 views). It cannot see OCR, translation or inpainting
  changes, and skips views with unfinished saved patches.
- **Worker checklist.** Every worker that touches `src/` runs, model-free, and reports
  with exit codes: ColorStyleCheck (default and all modes), OverlayCheck (default,
  `--vertical`, every `--check-*`), ReplayCheck (default, `--canonical-distribution-only`,
  `--placement-footprint-check`). One suite is not enough: a cover change that passed
  ColorStyleCheck left lettering in a closed bubble that only ReplayCheck caught.
- **Run a failing check to its end.** A run that stops at the first assertion hides
  later ones. After fixing or retiring an assertion, rerun the whole check.
- **One candidate per build folder.** Never rebuild into a folder a running replay
  loads from, and replay every set with the same build so sets stay comparable.
- **Provision every QA worktree fully: `.venv`, `models` and `.tools`.** A worktree
  without `.tools/llama-server/llama-server.exe` still runs, but the translator
  silently drops from the native four-slot runtime to the one-slot compatibility
  runtime: replays take two to three times longer, live reads miss the driver's
  40-second page wait, and wording can differ from the product. Every candidate
  worktree from V12 to V21 ran that way until November 28, 2026. Before trusting a
  timing or comparing versions, check `"observedParallelism": 4` in `report.json`
  (or the backend in a live export); `run-all.sh` aborts when a link is missing.
- **Launch each agent as its own job, from an assignment file, with absolute paths.**
  Write the assignment to a file and pass it with `"$(cat file)"`. Inline prompts built
  in the shell broke twice on quoting, and a `cd` inside a backgrounded chain ran a
  worker from the wrong folder; each time nothing started and nothing reported an
  error until the status check. One background job per agent also means one
  notification per agent.
- **Check the display before any render-based check or replay.** The saved views are
  3840x2088 captures and the overlay, replay and layout-hold suites render real WPF
  windows, so their results depend on the primary display's size and scaling. On
  November 28, 2026 the 4K screen stopped being the desktop mid-sprint (the laptop's
  1920x1080 panel took over): suites that had passed an hour earlier failed on
  untouched code, and one failure was first misread as an integration conflict and
  "fixed" by a worker. `powershell -File qa/tools/display.ps1` prints the physical
  resolution; `run-all.sh` aborts unless it is 3840x2160. When a check that passed
  starts failing, rerun it on an untouched branch before blaming the change. Never
  change the user's display settings to make a check pass. Python OCR checks,
  ColorStyleCheck and reviews of saved evidence do not depend on the display.
- **Never edit a script while a run started from it is still going.** The shell reads
  the file as it goes; an edit mid-run made a finished five-set replay exit with a
  syntax error. Copy the script, or wait.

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
$dotnet = Join-Path $repo '.tools/dotnet/dotnet.exe'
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
