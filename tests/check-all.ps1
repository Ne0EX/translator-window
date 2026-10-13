param([string]$Dotnet = "dotnet", [string]$Python = "python", [switch]$SkipPython)
$ErrorActionPreference = "Continue"
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
$results = [ordered]@{}
# Per-worktree logs: parallel worktrees must not share or lock each other's files.
$logs = Join-Path $env:TEMP ("check-all-" + (Split-Path $root -Leaf))
New-Item -ItemType Directory -Force $logs | Out-Null
function Step([string]$name, [scriptblock]$body) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $log = Join-Path $logs "$name.log"
    $global:LASTEXITCODE = -1
    try { & $body *> $log } catch { "$_" | Out-File -Append $log }
    $results[$name] = if ($LASTEXITCODE -eq 0) { "pass" } else { "FAIL ($LASTEXITCODE) see $log" }
    Write-Host ("{0,-22} {1} {2:n1}s" -f $name, $results[$name], $watch.Elapsed.TotalSeconds)
}
Step build { & $Dotnet build src/Translumo/Translumo.csproj -c Release --nologo }
Step overlay { & $Dotnet run --project tests/overlay/OverlayCheck.csproj -c Release }
Step overlay-vertical { & $Dotnet run --project tests/overlay/OverlayCheck.csproj -c Release --no-restore -- --vertical }
Step layout-hold { & $Dotnet run --project tests/layout-hold/LayoutHoldCheck.csproj -c Release }
Step replay { & $Dotnet run --project tests/replay/ReplayCheck.csproj -c Release }
Step replay-perf { & $Dotnet run --project tests/replay/ReplayCheck.csproj -c Release --no-build -- --performance-self-check }
Step replay-canonical { & $Dotnet run --project tests/replay/ReplayCheck.csproj -c Release --no-build -- --canonical-distribution-only }
Step replay-footprint { & $Dotnet run --project tests/replay/ReplayCheck.csproj -c Release --no-build -- --placement-footprint-check }
Step color-style { & $Dotnet run --project tests/color-style/ColorStyleCheck.csproj -c Release }
Step scroll-alignment { & $Dotnet run --project tests/scroll-alignment/ScrollAlignmentCheck.csproj -c Release }
Step bridge { & $Dotnet run --project local-model/check/BridgeCheck.csproj -c Release -- $Python }
if (-not $SkipPython) {
    Step model-contract { & $Python -B local-model/check.py }
    Step ocr-contract { & $Python -B local-ocr/check.py --device-self-check }
    Step evaluation { & $Python tests/replay/check-evaluation.py --self-check }
}
if ($results.Values | Where-Object { $_ -ne "pass" }) { exit 1 }
