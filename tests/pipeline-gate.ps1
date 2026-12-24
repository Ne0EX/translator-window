# One candidate of the pipeline work, from a clean checkout to a verdict (docs/plans/pipeline/run-structure.md, section 8).
# Steps: build, check-all, 205-view layout against a baseline, Doctor, a replay of three sets (the 13 dense views; 6 views with
# coloured words; 9 views with a second look or a page held during a scroll), report and coverage gates, the event log searched
# for page text (E9) and for steps out of order (Q1 to Q5), its timeline, and every set compared with its recorded baseline
# (E3, E4, E6, E10; E8 needs coloured words).
# Exit 0 = every step passed, 1 = a step failed (all steps still run), 2 = not started.
# Usage: pipeline-gate.ps1 -Tag <new tag> [-Root <clean checkout>] [-LayoutBaseline <layout_full.py output>]
#        [-Equivalence <folder with dense.json, colour.json and states.json of pipeline-equivalence.py record>] [-KeepBuilds]
#        [-Resume]   goes on with a gate of the same tag and commit that failed: builds, check-all and layout that passed are not run
#                    again; Doctor, the replays and all that reads them are. What the attempt before left of those goes to try-<n>.
param([Parameter(Mandatory)][string]$Tag, [string]$Root = (Split-Path $PSScriptRoot -Parent), [string]$LayoutBaseline, [string]$Equivalence, [switch]$KeepBuilds, [switch]$Resume)
$ErrorActionPreference = 'Continue'
$repo = Split-Path (@((Get-Item (Join-Path $Root '.tools')).Target)[0]) -Parent   # .tools is a junction into the main checkout
$qa = "$repo\.cache\implement-spec\qa"; $design = "$qa\pipeline-design-20261214"; $set = "$qa\user-chapter-20261206"
$verify = "$repo\.agents\skills\verify-tsuzuki"; $lane = "$Root\tests\gpu-lane.ps1"
$dotnet = "$Root\.tools\dotnet10\dotnet.exe"; $python = "$Root\.venv\Scripts\python.exe"
if (-not $LayoutBaseline) { $LayoutBaseline = "$design\layout-full\build-v25p-ab62aed" }
$env:PYTHONIOENCODING = 'utf-8'; $env:DOTNET_ROOT = Split-Path $dotnet

$gate = "$design\gate-$Tag"; $build = "$gate\build-$Tag"; $out = "$set\out-$Tag"
$sets = [ordered]@{   # where each set is replayed to, its samples and its equivalence checks
    dense = $out, 13, ('E3', 'E4', 'E6', 'E10'); colour = "$gate\colour-out", 6, ('E3', 'E4', 'E6', 'E8', 'E10'); states = "$gate\states-out", 9, ('E3', 'E4', 'E6', 'E10') }
$dirty = @(git -C $Root status --short)
if ($dirty.Count) { "STOP the checkout is not clean: $($dirty.Count) path(s)"; exit 2 }
$head = git -C $Root rev-parse HEAD; $passed = @()
if ($Resume) {
    $before = Get-Content -Raw "$gate\gate.json" | ConvertFrom-Json
    if ($before.commit -ne $head) { "STOP $gate is not a finished gate of $head"; exit 2 }
    $passed = @('build', 'build-extra', 'check-all', 'layout' | Where-Object { $before.results.$_ -eq 0 })
    $n = 1; while (Test-Path "$gate\try-$n") { $n++ }
    New-Item -ItemType Directory "$gate\try-$n" | Out-Null
    Copy-Item "$gate\gate.json" "$gate\try-$n"
    Get-ChildItem "$gate\*.log" | Where-Object { $_.BaseName -notin $passed } | Move-Item -Destination "$gate\try-$n"
    foreach ($name in $sets.Keys) { $old = $sets[$name][0]; if (Test-Path $old) { Move-Item -LiteralPath $old "$gate\try-$n\$name" } }
}
else { foreach ($path in $gate, $out) { if (Test-Path $path) { "STOP $path exists"; exit 2 } } }
foreach ($need in $dotnet, $python, $LayoutBaseline, "$Root\models", "$Root\.tools\llama-server\llama-server.exe", $Equivalence | Where-Object { $_ }) { if (-not (Test-Path $need)) { "STOP missing $need"; exit 2 } }
New-Item -ItemType Directory -Force -Path $gate | Out-Null
$head | Set-Content -Encoding UTF8 "$gate\head.txt"
"candidate $head tag $Tag"

$results = [ordered]@{}
function Step([string]$name, [scriptblock]$body) {
    if ($name -in $passed) { $script:results[$name] = 0; Write-Host ('{0,-14} passed before' -f $name); return }
    $watch = [Diagnostics.Stopwatch]::StartNew(); $global:LASTEXITCODE = -1
    try { & $body *> "$gate\$name.log" } catch { "$_" | Out-File -Append "$gate\$name.log"; $global:LASTEXITCODE = -1 }
    $script:results[$name] = $LASTEXITCODE
    Write-Host ('{0,-14} exit={1} {2:n0}s' -f $name, $LASTEXITCODE, $watch.Elapsed.TotalSeconds)
}
function Lane { & powershell -NoProfile -ExecutionPolicy Bypass -File $lane @args }
# Runs a check on every set, all of them even when one fails; the worst exit code counts.
function EachSet([scriptblock]$check) {
    $worst = 0
    foreach ($name in $sets.Keys) { "== $name"; $folder, $samples, $checks = $sets[$name]; & $check $name $folder $samples $checks; $worst = [Math]::Max($worst, [Math]::Abs($LASTEXITCODE)) }
    $global:LASTEXITCODE = $worst
}
function Build([string]$project, [string]$to) { & $dotnet build "$Root\$project" -c Release --nologo -v q -p:UseSharedCompilation=false "--property:OutDir=$to\" }

Step build { Build 'tests\replay\ReplayCheck.csproj' "$build\replay-out" }
if ($results.build) { Get-Content "$gate\build.log" -Tail 15; exit 1 }
# These two projects are not in check-all; building them keeps them compiling.
Step build-extra {
    $failed = 0
    foreach ($name in 'SprintLayoutCheck', 'ReconstructionBridgeCheck') { Build "tests\overlay\$name.csproj" "$gate\extra-$name"; if ($LASTEXITCODE) { $failed = 1 } }
    $global:LASTEXITCODE = $failed
}
Step check-all { Lane powershell -NoProfile -ExecutionPolicy Bypass -File "$Root\tests\check-all.ps1" -Dotnet $dotnet -Python $python -OutRoot "$gate\check-build" }
if ('check-all' -notin $passed) { Copy-Item -LiteralPath (Join-Path $env:TEMP ('check-all-' + (Split-Path $Root -Leaf))) -Destination "$gate\check-logs" -Recurse -ErrorAction SilentlyContinue }
Select-String -Path "$gate\check-all.log" -Pattern 'FAIL' | ForEach-Object { '  ' + $_.Line }
'  pass lines ' + @(Select-String -Path "$gate\check-all.log" -Pattern '\spass\s').Count
Step layout {
    $env:LAYOUT_DOTNET = $dotnet -replace '\\', '/'
    & $python -I -B -X utf8 "$design\tools\layout_full.py" ($build -replace '\\', '/') "$design/layout-full" "$qa/sprint-16-20261128/out-v23d/sen-dev" "$set/out-v24s-a70e6b9" --jobs 4
    & $python -I -B -X utf8 "$design\tools\layout_full_diff.py" $LayoutBaseline "$design\layout-full\build-$Tag" *> "$gate\layout-diff.txt"
    $global:LASTEXITCODE = [int](-not (Select-String -Path "$gate\layout-diff.txt" -Pattern '^views 205 changed 0$' -Quiet))
}
'  ' + (Select-String -Path "$gate\layout-diff.txt" -Pattern '^views ' | Select-Object -Last 1).Line
Step doctor {
    foreach ($try in 1..20) {
        & powershell -NoProfile -ExecutionPolicy Bypass -File "$verify\doctor.ps1" -Root $Root
        if ($LASTEXITCODE -ne 3) { break }
        Start-Sleep -Seconds 30
    }
    if (Get-Process Tsuzuki -ErrorAction SilentlyContinue) { 'the app is running'; $global:LASTEXITCODE = 3 }   # Doctor knows only the old name
}
if ($results.doctor) { Get-Content "$gate\doctor.log" -Tail 6 }
else {
    Step replay { Lane powershell -NoProfile -ExecutionPolicy Bypass -File "$design\tools\userchapter-replay.ps1" -Tag $Tag -Dll "$build\replay-out\ReplayCheck.dll" -Root $Root -Dotnet $dotnet -Progressive }
    foreach ($name in 'colour', 'states') {
        $to, $samples, $null = $sets[$name]; $sequence = "$design\$name-$samples.sequence.json"   # Step has a $name of its own
        Step "replay-$name" {
            New-Item -ItemType Directory -Path $to | Out-Null
            Copy-Item $sequence "$to\sequence.json" -ErrorAction Stop
            Lane $dotnet "$build\replay-out\ReplayCheck.dll" --processing-sequence "$to\sequence.json" --processing-report "$to\report.json" --root $Root --diagnostics $to --reading best
        }
    }
    Step report { EachSet { param($name, $folder, $samples) & $python -I -B -X utf8 "$verify\gates.py" report $folder --expect $samples } }
    Step coverage { & $python -I -B -X utf8 "$verify\gates.py" coverage $out }
    Step log-content { EachSet { param($name, $folder) & $python -I -B -X utf8 "$Root\tests\check-content-free.py" log @(Get-ChildItem "$folder\session-*.jsonl").FullName --views $folder } }
    Step order { EachSet { param($name, $folder) & $python -I -B -X utf8 "$Root\tests\pipeline-timeline.py" --order $folder } }
    Step timeline { & $python -I -B -X utf8 "$Root\tests\pipeline-timeline.py" $out --json "$gate\timeline.json" }
    if ($Equivalence) {
        Step equivalence { EachSet { param($name, $folder, $samples, $checks) & $python -I -B -X utf8 "$Root\tests\pipeline-equivalence.py" compare --baseline "$Equivalence\$name.json" $folder --checks @checks } }
        Get-Content "$gate\equivalence.log" | Where-Object { $_ -match '^E\d' }
    }
}
if (-not $KeepBuilds) { Remove-Item "$gate\check-build", "$gate\extra-*" -Recurse -Force -ErrorAction SilentlyContinue }   # about 5 GB; the replay build stays as the candidate's identity
$failed = @($results.Keys | Where-Object { $results[$_] -ne 0 })
[ordered]@{ tag = $Tag; commit = $head; results = $results; passed = -not $failed.Count } | ConvertTo-Json | Set-Content -Encoding UTF8 "$gate\gate.json"
if ($failed.Count) { "GATE FAIL: $($failed -join ', ')"; exit 1 }
'GATE PASS'
exit 0
