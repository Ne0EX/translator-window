# -OutRoot builds every project into its own folder there, so the suite runs while the app's bin\Release is in use.
param([string]$Dotnet = "dotnet", [string]$Python = "python", [switch]$SkipPython, [string]$OutRoot)
$ErrorActionPreference = "Continue"
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
$results = [ordered]@{}
# Per-worktree logs: parallel worktrees must not share or lock each other's files.
$logs = Join-Path $env:TEMP ("check-all-" + (Split-Path $root -Leaf))
New-Item -ItemType Directory -Force $logs | Out-Null
function Out([string]$project) { if ($OutRoot) { "--property:OutDir=$(Join-Path $OutRoot $project)\" } else { "--property:CheckAllDefaultOut=1" } }
# dotnet run ignores a redirected OutDir when choosing what to launch; build there and launch that assembly instead.
function Run([string]$project, [string]$name, [string[]]$arguments, [switch]$NoBuild) {
    if (-not $OutRoot) {
        if ($NoBuild) { & $Dotnet run --project $project -c Release --no-build -- @arguments } else { & $Dotnet run --project $project -c Release -p:UseSharedCompilation=false -- @arguments }
        return
    }
    if (-not $NoBuild) { & $Dotnet build $project -c Release --nologo -v q -p:UseSharedCompilation=false (Out $name); if ($LASTEXITCODE -ne 0) { return } }
    & $Dotnet (Join-Path (Join-Path $OutRoot $name) ([IO.Path]::GetFileNameWithoutExtension($project) + ".dll")) @arguments
}
function Step([string]$name, [scriptblock]$body) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $log = Join-Path $logs "$name.log"
    $global:LASTEXITCODE = -1
    try { & $body *> $log } catch { "$_" | Out-File -Append $log }
    $results[$name] = if ($LASTEXITCODE -eq 0) { "pass" } else { "FAIL ($LASTEXITCODE) see $log" }
    Write-Host ("{0,-22} {1} {2:n1}s" -f $name, $results[$name], $watch.Elapsed.TotalSeconds)
}
Step build { & $Dotnet build src/Tsuzuki/Tsuzuki.csproj -c Release --nologo -p:UseSharedCompilation=false (Out app) }
Step event-log { Run tests/event-log/EventLogCheck.csproj event-log @() }
Step overlay { Run tests/overlay/OverlayCheck.csproj overlay @() }
Step overlay-vertical { Run tests/overlay/OverlayCheck.csproj overlay @("--vertical") -NoBuild }
Step overlay-margin-emphasis { Run tests/overlay/OverlayCheck.csproj overlay @("--check-margin-emphasis") -NoBuild }
Step overlay-vertical-index { Run tests/overlay/OverlayCheck.csproj overlay @("--check-vertical-index") -NoBuild }
Step layout-hold { Run tests/layout-hold/LayoutHoldCheck.csproj layout-hold @() }
Step model-warmup { Run tests/layout-hold/LayoutHoldCheck.csproj layout-hold @("--model-warmup-only") -NoBuild }
Step live-driver { & powershell -NoProfile -ExecutionPolicy Bypass -File tests/live-tail-check.ps1 }
Step window-contract { & powershell -NoProfile -ExecutionPolicy Bypass -File tests/window-contract-check.ps1 -Dotnet $Dotnet -Harness $(if ($OutRoot) { Join-Path $OutRoot "layout-hold" } else { "tests/layout-hold/bin/Release" }) }
Step replay { Run tests/replay/ReplayCheck.csproj replay @() }
Step replay-perf { Run tests/replay/ReplayCheck.csproj replay @("--performance-self-check") -NoBuild }
Step replay-canonical { Run tests/replay/ReplayCheck.csproj replay @("--canonical-distribution-only") -NoBuild }
Step replay-footprint { Run tests/replay/ReplayCheck.csproj replay @("--placement-footprint-check") -NoBuild }
Step color-style { Run tests/color-style/ColorStyleCheck.csproj color-style @() }
Step scroll-alignment { Run tests/scroll-alignment/ScrollAlignmentCheck.csproj scroll-alignment @() }
Step reading-scope { Run tests/reading-scope/ReadingScopeCheck.csproj reading-scope @() }
Step bridge { Run local-model/check/BridgeCheck.csproj bridge @($Python) }
if (-not $SkipPython) {
    Step read-scorecard { & $Python -B tests/check-read-scorecard.py }
    Step model-contract { & $Python -B local-model/check.py }
    Step ocr-contract { & $Python -B local-ocr/check.py --device-self-check }
    Step unreadable { Run tests/unreadable/UnreadableCheck.csproj unreadable @() }
    Step pipeline { Run tests/pipeline/PipelineCheck.csproj pipeline @($Python) }
    Step catches {
        & $Python -B tests/check-catches.py --self-check
        if ($LASTEXITCODE -eq 0) { & $Python -B tests/check-catches.py --root . }
    }
    # The build step made the app without the QA writers; the unreadable step made the QA build it runs against.
    Step content-free {
        & $Python -B tests/check-content-free.py --self-check
        if ($LASTEXITCODE -ne 0) { return }
        & $Python -B tests/check-content-free.py sources --root .
        if ($LASTEXITCODE -ne 0) { return }
        $ship, $qa = if ($OutRoot) { "$OutRoot/app", "$OutRoot/unreadable" }
            else { "src/Tsuzuki/bin/Release/net10.0-windows10.0.19041.0/win-x64", "tests/unreadable/bin/Release/net10.0-windows10.0.19041.0" }
        & $Python -B tests/check-content-free.py assembly --ship "$ship/Tsuzuki.dll" --qa "$qa/Tsuzuki.dll"
    }
    Step evaluation { & $Python tests/replay/check-evaluation.py --self-check }
    Step pipeline-scripts {
        & $Python -B tests/pipeline-timeline.py --self-check
        if ($LASTEXITCODE -ne 0) { return }
        & $Python -B tests/pipeline-equivalence.py --self-check
    }
    # The replay step built the program that this runs on scripted workers.
    Step replay-scripted {
        $replay = if ($OutRoot) { "$OutRoot/replay" } else { "tests/replay/bin/Release/net10.0-windows10.0.19041.0" }
        & $Python -B tests/replay/check-scripted-replay.py $Dotnet "$replay/ReplayCheck.dll"
    }
    Step style-evaluation {
        & $Python -B tests/style-eval.py --self-check
        if ($LASTEXITCODE -ne 0) { return }
        & $Python -B tests/style-metrics.py --self-check
        if ($LASTEXITCODE -ne 0) { return }
        & $Python -B tests/placement-metrics.py --self-check
        if ($LASTEXITCODE -ne 0) { return }
        & $Python -B tests/style-sheets.py --self-check
    }
}
if ($results.Values | Where-Object { $_ -ne "pass" }) { exit 1 }
