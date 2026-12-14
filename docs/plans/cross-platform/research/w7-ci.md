PASS (a to c verified, d stated as an open gate; three product/config issues are listed in the last section, none blocks the CI)

# W7: CI lint, build and test matrix with Linux and macOS legs

Worktree `.cache\implement-spec\ci-xplat`, branch `ci/cross-platform`. Nothing committed, staged, stashed or cleaned. Only CI workflows, lint config and `scripts/ci/` changed.

## Files changed

| File | Change |
|---|---|
| `.github/workflows/PR.check.yml` | Rewritten around five jobs: `lint`, `build` (the original Windows job, same 14 steps in the same order, same job id so a required check named `build` still resolves), `compile-only`, `python` (ubuntu + macOS), `portable` (ubuntu + macOS). Concurrency, `permissions: contents: read`, action majors pinned, caches, timeouts. `pull_request` no longer has `branches: ["*"]` (see Decisions). |
| `.github/workflows/nightly.yml` | Only action bumps: `checkout@v4`->`v7`, `setup-dotnet@v4`->`v6`, `upload-artifact@v4`->`v7`. Release behaviour, permissions and concurrency untouched. |
| `ruff.toml` (new) | Python bug-class gate. |
| `scripts/ci/compile-only.sh` (new) | Linux/macOS compile of the app, nightly channel and every check project with warnings as errors against a baseline table. One line per build. |
| `scripts/ci/python-checks.sh` (new) | The 13 model-free Python checks, run all, failures listed at the end. |
| `scripts/ci/format-added.sh` (new) | `dotnet format whitespace` on C# files a PR adds. |

The workflows call the scripts as `bash scripts/ci/x.sh` because the executable bit cannot be set without touching the git index. Action majors were looked up with `gh api` and their floating tags confirmed to exist: checkout v7, setup-dotnet v6, setup-python v7, cache v6, upload-artifact v7.

## Job table

Commands are exactly what the workflow runs. "Container" means a fresh `docker run` from a copy of the tree made with `git -c core.autocrlf=false archive HEAD` plus this worktree's changed files (LF line endings, like a Linux checkout; no `bin/`/`obj/` ever written to the Windows worktree by a Linux build).

| Job | Runner | Commands | Verified how | Result |
|---|---|---|---|---|
| lint: ruff | ubuntu-latest | `pip install ruff==0.15.1`; `ruff check --output-format=github .` | container `ubuntu:24.04` (Python 3.12.3, venv) and host ruff 0.15.1 | `All checks passed!`, EXIT=0. Seeded defects (mutable default, `== None`, undefined name, bad `%` format) fail with B006, E711, F821, F507. |
| lint: workflows | ubuntu-latest | `docker run --rm -v "$PWD:/repo" --workdir /repo rhysd/actionlint:1.7.12 -color` | host Docker, same image and command on the final files | no output, exit 0. Seeded bad workflow exits 1 (undefined `github.evnt`, shellcheck SC2086). |
| lint: scripts | ubuntu-latest | `shellcheck scripts/ci/*.sh` | container, shellcheck 0.9.0 (runner will have its own version) | EXIT=0 (after fixing one SC2164 it found). |
| lint: C# whitespace (PR only) | ubuntu-latest | `bash scripts/ci/format-added.sh "origin/$BASE_REF"` | container `dotnet/sdk:8.0-noble` (8.0.428), throwaway git repo with seeded cases | missing base ref exits 128 (fails, not a vacuous pass); no added `.cs` exits 0; well-formatted added file exits 0; badly formatted added file exits 2 with `error WHITESPACE`; a bad edit to an existing file is not checked (documented limit). |
| build | windows-latest | the original 14 steps (see below) | local, workspace SDK 8.0.425 | all runnable steps pass (below) |
| compile-only | ubuntu-latest | `bash scripts/ci/compile-only.sh` = 13 `dotnet build -c Release --no-incremental -p:EnableWindowsTargeting=true -p:NuGetAudit=false -p:TreatWarningsAsErrors=true "-p:WarningsNotAsErrors=<baseline>"` | container `dotnet/sdk:8.0-noble`, empty NuGet cache | `compile-only: 13 builds passed`, `real 1m53.716s`, EXIT=0. Seeded `int unused = 1;` in `src/Translumo/Local/` fails with `error CS0219`, EXIT=1. |
| python (ubuntu) | ubuntu-latest | `pip install -r local-ocr/requirements.txt -r local-model/requirements.txt onnxruntime==1.23.2`; `pip install --only-binary=:all: llama-cpp-python==0.3.35 --extra-index-url https://abetlen.github.io/llama-cpp-python/whl/cpu`; `git ls-files '*.py' \| xargs python -X pycache_prefix=... -m py_compile`; `bash scripts/ci/python-checks.sh` | container Ubuntu 24.04, Python 3.12.3, fresh venv | pip 1m26s EXIT=0; `py_compile EXIT=0 (45 files)`; `python-checks: all passed`, `real 0m15.011s`, EXIT=0; no file written into the tree. |
| python (macOS) | macos-latest (arm64) | same as above | NOT RUN (open gate d) | unverified; wheel availability checked, see Open gates |
| portable (ubuntu) | ubuntu-latest | `dotnet build src/Translumo.Utils/Translumo.Utils.csproj --configuration Release --nologo` | container `dotnet/sdk:8.0-noble` | `0 Error(s)`, `13 Warning(s)`, `Time Elapsed 00:00:04.79`, EXIT=0 |
| portable (macOS) | macos-latest | same | NOT RUN (open gate d) | unverified |

### The Windows job, run locally with `.tools/dotnet/dotnet.exe` 8.0.425

Every command below is the workflow's own, from the worktree root. Machine primary display: 2560x1440.

| Step | Command | Result |
|---|---|---|
| Build the application | `dotnet build src/Translumo/Translumo.csproj --configuration Release --nologo` | `0 Error(s)`, 1 warning (WFAC010), exit 0, 16 s |
| Build the nightly channel | `... -p:Channel=nightly -o artifacts/nightly-check` | `0 Error(s)`, exit 0, 7 s (output folder removed afterwards) |
| Check subtitle geometry | `dotnet run --project tests/overlay/OverlayCheck.csproj --configuration Release` | exit 0, tail `Unsafe margin connector fallback passed.`, 45 s |
| Check vertical subtitle geometry | `... --no-restore -- --vertical` | exit 0, tail `PASS: missing patches fall back to one fitted white square; ...`, 34 s |
| Check live layout and cancellation | `dotnet run --project tests/layout-hold/LayoutHoldCheck.csproj --configuration Release` | exit 0, tail `PASS: target loss invalidates the accepted layer before a final render failure on identical source pixels.`, 91 s |
| Check deterministic caption replay | `dotnet run --project tests/replay/ReplayCheck.csproj --configuration Release` | exit 0, tail `PASS fixed-text replay: 14 captured views repeated exactly.`, 63 s. This is the fixed-fixture `RunFixed` path; it loads no model and uses no GPU. |
| Check bounded resource evidence collection | `.\tests\replay\measure-resources.ps1 -SelfCheck` | `PASS resource reporting: malformed declarations, nulls, extrema/peaks, PID reuse and bounded native collection.` 3.4 s. Run under Windows PowerShell 5.1: PowerShell 7 (`pwsh`, the CI default shell) is not installed here. |
| Check renderer measurement reporting | `... ReplayCheck.csproj --configuration Release --no-build -- --performance-self-check` | exit 0, `PASS performance reporting: empty, even-median, nearest-rank tail and failed partial report checks.` |
| Install Python + Pillow | CI installs Python 3.12 and Pillow 11.3.0 | not reproduced; the next step used the workspace `.venv` (Python 3.12.4, Pillow 11.3.0) read-only with `-B` |
| Check frozen synthetic evaluation controls | `python tests/replay/check-evaluation.py --self-check` | exit 0, `PASS five negative controls: ...`, `"failures": []` |
| Check color covers and caption styles | `dotnet run --project tests/color-style/ColorStyleCheck.csproj --configuration Release` | exit 0, `PASS: qualified source covers and accessible caption styles.` |
| Check scroll alignment | `dotnet run --project tests/scroll-alignment/ScrollAlignmentCheck.csproj --configuration Release` | exit 0, `PASS: vertical shift aligns unchanged text, ...` |

Every step with a command ran; two differences from CI: `pwsh` 7 vs Windows PowerShell 5.1 for the resource self-check, and a pre-existing venv instead of a fresh `pip install Pillow==11.3.0`. All render checks passed on a 2560x1440 display, so none of them required the 3840x2160 display; how the hosted runner's virtual display behaves is unverified.

## Lint measurements and the gates chosen

### Python (`ruff` 0.15.1, 45 files, whole tree)

| Rule set | Violations |
|---|---|
| Default set (E4, E7, E9, F) | 299: E701 156, E702 126, E402 7, F401 5, E731 4, F841 1 |
| Bug-class set E9, F63, F7, F82, F821 | **0** |
| All of F | 6 (F401 5, F841 1) |
| B (bugbear) | 150: B905 76, B023 59, B011 10, B007 3, B020 2 |
| E, F, W | 2,979 (E501 2,680) |
| `ruff format --check` | 45 of 45 files would be reformatted |
| ALL | 15,747 |
| Zero on the tree today: PLE, B006, B015, B017, B018, B012, B014, B025-B034, B904, E711-E714, E721, E741, T10, W605, PERF101, PIE794/796/804, SIM2 | 0 each |

**Chosen (`ruff.toml`)**: select `E9, F, B, PLE, W605, E711, E712, E713, E714, E721, T10`, ignore `F401, F841, B905, B023, B011, B007, B020`. Passes today (0), catches the seeded defects above. **Left out**: E701/E702/E4/E5 and `ruff format` (dense one-line style is the workers' convention; a formatter would rewrite every file); F401/F841 (6 cosmetic hits, `import names` in `local-model/worker.py` looks like a side-effect import); B023 (59 hits: a real defect class, but unreviewed, so not gated yet); B905/B011/B007/B020 (noise). Each ignore carries its count and a comment in `ruff.toml`.

### C# (`dotnet format`, 8.0.425 on Windows and 8.0.428 in Linux; `src/Translumo` project plus the check projects)

| Sub-command | Finding |
|---|---|
| `whitespace`, whole tree, CRLF working tree (what `.editorconfig` demands) | 150 report entries of 312 `.cs` files, 6,852 WHITESPACE findings on Windows; a Linux copy converted to CRLF gives 158 entries, 6,975 WHITESPACE + 7 ENDOFLINE |
| `whitespace`, whole tree, stock LF checkout (what Linux/macOS get) | 62,553 findings: 55,567 ENDOFLINE (`.editorconfig` has `end_of_line = crlf` for C#, git stores LF) + 6,986 WHITESPACE. Every file fails. |
| `style --severity warn`, `src/Translumo` | 223 files: IDE1006 221, IDE0044 1, IDE0003 1 (same on Linux). Check projects: Overlay 123, LayoutHold 164, Replay 12, ColorStyle 57, ScrollAlignment 1, ReadingScope 1, Unreadable 0, all IDE1006. |
| `style --severity info`, `src/Translumo` | 633 files: IDE1006 221, IDE0300 101, IDE0301 93, IDE0305 60, IDE0042 57, IDE0028 54, ... |
| `analyzers --severity warn`, `src/Translumo` and every check project measured | **0** |
| `analyzers --severity info`, `src/Translumo` | 133 files: SYSLIB1054 50, CA1068 37, CA1861 19, SYSLIB1045 10, CA1859 5, CA1822 3, CA2101 2, CA1806 2, CA2016 1, CA2009 1 |
| Compiler warnings, all 13 builds (stock) | 4 distinct: WFAC010 (app.manifest high-DPI, app and projects that use the manifest), CS0649 (`SubtitleOverlay.MeasuredWork`, Overlay and LayoutHold only; the app build assigns it), CS8604 (LayoutHold `Program.BitmapReadable`) |

**Chosen**:
1. **Warnings as errors on a compile** (`compile-only.sh`): the tree has only the four warning ids above, so every other compiler or default-on analyzer warning, including all nullable-flow warnings, now fails the build. The baseline is one table in the script, per project, and only shrinks. `NuGetAudit` is off in this leg so a new advisory cannot fail a compile check. Verified to fail on a seeded CS0219.
2. **`dotnet format whitespace` on files a PR adds** (`format-added.sh`), PR events only, because a full-tree or touched-file gate would reject nearly every PR (150 of 312 files fail today). The script copies the added files to a scratch folder as CRLF before checking, because the repo's own `.editorconfig` demands CRLF while a Linux checkout is LF.

**Left out**: `dotnet format analyzers --severity warn` (0 findings today, but a warning-as-error build already enforces the same warn-level analyzers, so it would only duplicate a slower step); `dotnet format style` at any level (IDE1006 alone is 221 hits at warn); whole-tree or touched-file `whitespace`; a `dotnet format` gate of any kind that needs a project load beyond what the build does.

## Decisions to review

- **`pull_request` now runs for every base branch.** The old `branches: ["*"]` does not match branch names containing `/`, so PRs into `implement/*` never ran CI. Removing the filter fires the Windows job on those PRs too.
- **Cancellation only for pull requests.** Pushes to `local-translator` and tags are never cancelled, so a failure on a merged commit cannot be hidden by the next merge. Nightly keeps its own `cancel-in-progress`.
- **No path filters**: none can be proven not to hide a failure here (the app links sources across `src/` and `tests/`).
- **Caches**: pip via `setup-python` (`cache: pip`, both requirements files), NuGet via `actions/cache` (`~/.nuget/packages`, key on `**/*.csproj` and `**/*.props`). `setup-dotnet`'s own cache needs a lock file, which the repo does not have.
- **macOS stays small**: two jobs, `python (macos-latest)` (20 min cap) and `portable (macos-latest)` (15 min cap). No macOS compile of the WPF projects (a repeat of the Linux compile at ten times the price).
- **Portable matrix**: `os: [ubuntu-latest, macos-latest]` x `project: [src/Translumo.Utils/Translumo.Utils.csproj]`. A future plain-`net8.0` project joins by adding one line under `project`; a check project that is also an executable gets a `dotnet run` step then. `Translumo.Utils` is the only project that targets plain `net8.0`; it is legacy code the app does not reference, but it compiles real code on all three hosts.
- **Third-party wheel index**: `llama-cpp-python==0.3.35` comes from `abetlen.github.io/llama-cpp-python/whl/cpu` (the same upstream releases as the Windows wheel `local-model/setup.ps1` pins). `--only-binary=:all:` plus the `==` pin prevent a source build or a PyPI substitute; there is no hash pin.

## What can and cannot run off Windows (by experiment)

- **.NET**: every project except `Translumo.Utils` targets `net8.0-windows10.0.19041.0` with WPF and/or WinForms. With `-p:EnableWindowsTargeting=true` the app (stable and nightly) and 11 of 12 check projects compile on Linux (`OcrSmoke` does not, see Issues); none can run there (the shared sources use `System.Drawing.Bitmap`, `System.Windows.Automation`, Win32 P/Invoke, DXGI). So the Linux leg is **compile-only** and named so. The six legacy `src/Translumo.*` libraries also compile on Linux but are dead code (not in the solution, not referenced), so they are not built in CI.
- **Python, model-free and passing on Linux** (no weights, GPU or display): `local-ocr/check.py --device-self-check` and `--check-cleaning`, `check_scroll.py`, `check_title_scoring.py`, `tests/check-read-scorecard.py`, `tests/replay/check-evaluation.py --self-check`, `tests/composite-video-check.py` (ffmpeg mocked), `tests/exemplar-loop.py self-check`, `tests/style-eval.py`, `style-metrics.py`, `placement-metrics.py`, `style-sheets.py` (all `--self-check`), `local-model/check.py` (needs the `llama-cpp-python` native wheel for `Jinja2ChatFormatter`; loads no GGUF; loopback sockets only). Without that wheel `local-model/check.py` fails with `ModuleNotFoundError: No module named 'llama_cpp'`.
- **Already covered inside `check.py`**: `check_lettering.py`, `check_colour_regions.py`, `ownership_core_checks.py`, `check_inpainter_channels.py` (via `cleaning_checks`).
- **Needs weights or a GPU, or evidence from a run**: the `--model/--image` modes of `local-ocr/check.py`, `check_scroll.py`, `local-model/check.py`; `check-caption-alignment.py`, `check-passage-caption.py`, `check-live-evidence.py <file>` (read a replay or live report).
- **Windows-only by design**: `measure-resources.ps1` (Win32 CIM counters), all WPF check projects.
- **Timing budgets inside the checks** (not edited): cleaning planning p95 <= 50 ms (measured 4-7 ms), 30-balloon reuse <= 300 ms (147 ms), 4K process_image <= 3000 ms (856 ms), all in Docker on this laptop. Margins are 2x to 10x; a loaded macOS runner is the likeliest flake source.

## Open gates

(d) The macOS leg cannot run on this machine. Unverified, all in `macos-latest` (arm64):

1. Job `python (macos-latest)`: `actions/setup-python@v7` with `cache: pip`; `python -m pip install -r local-ocr/requirements.txt -r local-model/requirements.txt onnxruntime==1.23.2`; `python -m pip install --only-binary=:all: llama-cpp-python==0.3.35 --extra-index-url https://abetlen.github.io/llama-cpp-python/whl/cpu`; `git ls-files '*.py' | xargs python -X pycache_prefix="$RUNNER_TEMP/pyc" -m py_compile`; `bash scripts/ci/python-checks.sh` (all 13 `run` lines, in particular `local-model/check.py`, which imports the macOS dylib from the llama wheel and opens loopback sockets, and `local-ocr/check.py --device-self-check`, which spawns worker subprocesses).
2. Job `portable (macos-latest, src/Translumo.Utils/Translumo.Utils.csproj)`: `actions/setup-dotnet@v6` then `dotnet build "src/Translumo.Utils/Translumo.Utils.csproj" --configuration Release --nologo`.
3. Partial evidence only: `pip download --only-binary=:all: --platform macosx_14_0_arm64` and `macosx_15_0_arm64 --python-version 3.12` finds a cp312/abi3 wheel for 13 of the 14 pins (opencv-python-headless, onnx, protobuf, Pillow, numpy, sentencepiece, fugashi, onnxruntime, transformers, huggingface-hub, jinja2, typing-extensions, diskcache) and the `llama-cpp-python` 0.3.35 `macosx_11_0_arm64` wheel on the `cpu` index. `unidic-lite==1.0.8` ships only an sdist (pure Python, installed from source on Linux). No macOS x86_64 wheel exists for llama-cpp-python 0.3.35, so do not add `macos-13`.

Also not verifiable here, and not specific to macOS:

- Nothing ran on GitHub's hosted runners. actionlint validates syntax, expressions, known action inputs and shell, not runtime. First real run will show: cache key behaviour, the `rhysd/actionlint` image pull from Docker Hub on a runner, `actions/cache@v6` on Windows, shellcheck version on `ubuntu-latest`, `origin/$BASE_REF` availability with `fetch-depth: 0`.
- Branch protection is a repository setting: if it requires specific check names, the job names are now `lint`, `build`, `compile-only`, `python (<os>)`, `portable (<os>, <project>)`.
- Windows `build` job: runs with `pwsh` 7 and a fresh Pillow install on the runner; run locally with Windows PowerShell 5.1 and the workspace venv.

## Issues found in product code

None fixed (brief). Each is excluded or worked around narrowly in the config, with a comment.

1. **`tests/OcrSmoke` does not compile.** `dotnet build tests/OcrSmoke/OcrSmoke.csproj -c Release -p:EnableWindowsTargeting=true` on Linux: `/work/src/Translumo/Local/SpatialOcr.cs(115,23): error CS0246: The type or namespace name 'SourceStyleEvidence' could not be found`. The project links `SpatialOcr.cs` but not `SourceStyleEvidence.cs`. A missing-type error is host-independent, but this was only built on Linux. It is neither in the Windows job nor in `tests/check-all.ps1`, which is why nobody noticed. Excluded from `compile-only.sh` with a comment (log: `...\scratchpad\w7\linux-build-all.txt`).
2. **`local-ocr/check_onnx_recognizer.py` fails on the current tree on every host.** `AssertionError` at `check_onnx_recognizer.py:170` in `check_encoder_provider_options`: it expects `provider_options == [{"cudnn_conv_algo_search": "HEURISTIC"}, {}]`, but `onnx_recognizer._create_session` (lines 136-143) now also sets `arena_extend_strategy: kSameAsRequested` (commit `8739e12`). Reproduced on the workspace Windows `.venv` (onnxruntime-gpu 1.23.2) and on Linux (CPU onnxruntime 1.23.2). A stale expectation, not in `tests/check-all.ps1` either. Left out of `python-checks.sh` with a comment.
3. **`.editorconfig` and git disagree on line endings.** `.editorconfig:83` sets `end_of_line = crlf` for `*.{cs,vb}`; `git ls-files --eol` shows 536 files `i/lf w/crlf` (index LF, CRLF only through the Windows `core.autocrlf=true`), and `.gitattributes` has no `eol` rule. On a Linux or macOS checkout every C# file fails `dotnet format whitespace` (55,567 ENDOFLINE findings). Worked around in `format-added.sh`; a `*.cs text eol=crlf` line in `.gitattributes` would be the fix, but it changes working-tree line endings for everyone.

Smaller, not defects: the stock build carries a WFAC010 warning (high-DPI settings in `src/Translumo/app.manifest`), tolerated in `compile-only.sh`; ruff finds 6 unused imports/variables and 59 B023 closures that were left ungated and are listed in `ruff.toml`.
