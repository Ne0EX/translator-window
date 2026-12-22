# record-progressive.ps1 -Name <out-name> -Flow <steps> -Mode <Best quality|Fast>: one progressive-video live recording of this checkout's QA build, which live-qa.ps1 starts.
param([string]$Name, [string]$Flow, [string]$Mode, [string]$Window = ' - Comet')
$W = Split-Path $PSScriptRoot -Parent
$Q = Join-Path (Split-Path $W -Parent) 'qa'
$evidence = Join-Path $W '.cache\live-qa'
$out = Join-Path $Q $Name
$stop = Join-Path $env:TEMP "live1029-$Name.stop"
Remove-Item $stop -ErrorAction SilentlyContinue
# The driver clears the evidence folder at startup; keep the progress request present for the whole run.
$watcher = Start-Job -ArgumentList $evidence, $stop -ScriptBlock {
    param($evidence, $stop)
    while (-not (Test-Path $stop)) {
        try { New-Item -ItemType Directory -Force $evidence | Out-Null
              if (-not (Test-Path (Join-Path $evidence 'progress-request'))) { New-Item -ItemType File -Force (Join-Path $evidence 'progress-request') | Out-Null } } catch { }
        Start-Sleep -Milliseconds 300
    }
}
try {
    Set-Location $W
    & powershell -NoProfile -ExecutionPolicy Bypass -File tests\gpu-lane.ps1 powershell -NoProfile -ExecutionPolicy Bypass -File tests\record-read.ps1 -Out $out -Window $Window -Flow $Flow -Mode $Mode
    "record exit $LASTEXITCODE"
} finally {
    New-Item -ItemType File -Force $stop | Out-Null
    Wait-Job $watcher -Timeout 5 | Out-Null; Remove-Job $watcher -Force
}
$run = Join-Path $out 'run'
"layers: $((Get-ChildItem $run -Filter *.layer.png -ErrorAction SilentlyContinue).Count); progress log: $(Test-Path (Join-Path $run 'progress-layers.jsonl'))"
