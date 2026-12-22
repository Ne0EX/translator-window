param(
    [Parameter(Mandatory = $true)][ValidateRange(1, 99)][int]$Pass,
    [ValidateRange(1, 99)][int]$PreviousPass = 0,
    [string]$EvidenceRoot = 'C:/Users/magic/AppData/Local/Temp/claude/D--Codingspace-translater-window/ca549fa4-5735-435a-b827-04741068cc02/scratchpad/t18/t20',
    [string]$PreviousReplay
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$repo = 'D:/Codingspace/translater-window'
$qa = Join-Path $repo '.cache/implement-spec/qa'
$evidence = $EvidenceRoot
$out = Join-Path $evidence ('pass-{0:D2}' -f $Pass)
$previousNumber = if ($PreviousPass) { $PreviousPass } else { $Pass - 1 }
$previous = if ($PreviousReplay) { $PreviousReplay } elseif ($Pass -eq 1) { Join-Path $qa 't19-u12-baseline/best' } else { Join-Path $evidence ('pass-{0:D2}/replay' -f $previousNumber) }
$labels = Join-Path $qa 't19-u12-eval/labels/style-labels.json'
$python = Join-Path $repo '.venv/Scripts/python.exe'
$dotnet = '.tools/dotnet10/dotnet.exe', '.tools/dotnet/dotnet.exe' | ForEach-Object { Join-Path $repo $_ } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1 # .tools/dotnet10: see scripts/setup.ps1
$helper = Join-Path $PSScriptRoot 'exemplar-loop.py'
if (Test-Path $out) { throw "Output exists: $out" }
if (-not (Test-Path (Join-Path $previous 'report.json'))) { throw "Previous replay missing: $previous" }
New-Item -ItemType Directory -Path $out | Out-Null
$start = [Diagnostics.Stopwatch]::StartNew()
& $python $helper prepare --labels $labels --out $out
if ($LASTEXITCODE -ne 0) { throw 'Sequence preparation failed' }
$build = Join-Path $out 'build/replay-out'
# Windows PowerShell can treat native stderr as an exception before the exit code is checked.
$ErrorActionPreference = 'Continue'
& $dotnet build (Join-Path $root 'tests/replay/ReplayCheck.csproj') -c Release "--property:OutDir=$build/" -p:UseSharedCompilation=false *> (Join-Path $out 'build.log')
$buildExit = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
if ($buildExit -ne 0) { throw "Build failed; see $out/build.log" }
Remove-Item Env:REPLAY_WORKER, Env:REPLAY_MODEL_DIR, Env:PRODUCT_ROOT -ErrorAction SilentlyContinue
$replay = Join-Path $out 'replay'
$ErrorActionPreference = 'Continue'
# The app's page order. Passes made before 2026-12-23, and the baseline that pass 1 is compared with, ran step by step: their titles are not comparable.
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'gpu-lane.ps1') $dotnet (Join-Path $build 'ReplayCheck.dll') --processing-sequence (Join-Path $out 'sequence.json') --processing-report (Join-Path $replay 'report.json') --root $root --diagnostics $replay --reading best --processing-progressive *> (Join-Path $out 'replay.log')
$replayExit = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
if ($replayExit -ne 0) { throw "Replay failed ($replayExit); preserved in $out" }
& $python $helper render --labels $labels --previous $previous --current $replay --out $out
if ($LASTEXITCODE -ne 0) { throw "Evidence incomplete; preserved in $out" }
$start.Stop()
[ordered]@{ elapsedSeconds = [math]::Round($start.Elapsed.TotalSeconds, 2); limitSeconds = 300; withinLimit = $start.Elapsed.TotalSeconds -lt 300; reading = 'best'; translator = 'Hy-MT2'; previous = $previous } | ConvertTo-Json | Set-Content -Encoding UTF8 (Join-Path $out 'timing.json')
Write-Host "Sheet: $out/sheet.png; elapsed $([math]::Round($start.Elapsed.TotalSeconds, 2)) seconds"
if ($start.Elapsed.TotalSeconds -ge 300) { throw 'Pass exceeded five minutes; evidence was retained.' }
