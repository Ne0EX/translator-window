# Records the desktop with ffmpeg while live-qa.ps1 reads a chapter with the flow step.
# record-read.ps1 -Out <dir> -Window <title substring> -Flow flow:<screens>:<notches> [-Mode Fast|"Best quality"]; run inside tests/gpu-lane.ps1.
param([string]$Out, [string]$Window, [string]$Flow, [string]$Mode)
$product = Split-Path $PSScriptRoot -Parent
New-Item -ItemType Directory -Force $Out | Out-Null
$ffmpeg = (Get-Command ffmpeg).Source
$env:FFREPORT = "file=$($Out -replace '\\', '/' -replace ':', '\:')/ffmpeg.log:level=32"
$info = New-Object System.Diagnostics.ProcessStartInfo $ffmpeg, "-y -f gdigrab -framerate 30 -draw_mouse 0 -i desktop -c:v libx264 -preset ultrafast -crf 18 -pix_fmt yuv420p `"$Out\screen.mkv`""
$info.UseShellExecute = $false; $info.RedirectStandardInput = $true; $info.CreateNoWindow = $true
$recorder = [System.Diagnostics.Process]::Start($info)
try {
    Start-Sleep -Seconds 2
    Set-Location $product
    & powershell -NoProfile -ExecutionPolicy Bypass -File "$product\tests\live-qa.ps1" -Window $Window -Out "$Out\run" -Steps $Flow -Mode $Mode
}
finally {
    $recorder.StandardInput.Write("q"); $recorder.StandardInput.Close()
    if (-not $recorder.WaitForExit(60000)) { $recorder.Kill() }
}
