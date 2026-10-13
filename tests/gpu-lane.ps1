# Serializes model, OCR and live-app experiments on this machine. Usage: gpu-lane.ps1 <exe> <args...>
param([Parameter(Mandatory, Position = 0)][string]$Command, [Parameter(ValueFromRemainingArguments)][string[]]$Arguments)
$mutex = New-Object System.Threading.Mutex($false, "Global\TranslatorWindowGpuLane")
$owned = $false
try {
    try { $owned = $mutex.WaitOne([TimeSpan]::FromMinutes(60)) } catch [System.Threading.AbandonedMutexException] { $owned = $true }
    if (-not $owned) { Write-Error "Timed out waiting for the GPU lane."; exit 124 }
    & $Command @Arguments
    exit $LASTEXITCODE
}
finally { if ($owned) { $mutex.ReleaseMutex() }; $mutex.Dispose() }
