# Serializes model, OCR and live-app experiments on this machine. Usage: gpu-lane.ps1 <exe> <args...>
# No param block: every argument, including dashed ones, passes through to the command unchanged.
if ($args.Count -lt 1) { Write-Error "Usage: gpu-lane.ps1 <exe> <args...>"; exit 2 }
$command = $args[0]
$arguments = @($args | Select-Object -Skip 1)
$mutex = New-Object System.Threading.Mutex($false, "Global\TranslatorWindowGpuLane")
$owned = $false
try {
    try { $owned = $mutex.WaitOne([TimeSpan]::FromMinutes(60)) } catch [System.Threading.AbandonedMutexException] { $owned = $true }
    if (-not $owned) { Write-Error "Timed out waiting for the GPU lane."; exit 124 }
    & $command @arguments
    exit $LASTEXITCODE
}
finally { if ($owned) { $mutex.ReleaseMutex() }; $mutex.Dispose() }
