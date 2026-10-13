param([int]$DurationSeconds, [hashtable]$ProcessOwners, [string]$Output, [switch]$SelfCheck)
$ErrorActionPreference='Stop'
$taskRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))

function Assert-Declaration($Seconds,$Owners,$Path) {
    if ($Seconds -lt 1 -or $Seconds -gt 86400) { throw 'DurationSeconds must be 1 through 86400.' }
    if (!$Owners -or $Owners.Count -ne 3) { throw 'Declare app, ocr and translation PID arrays; empty workers are allowed.' }
    $seen=@{}
    foreach ($owner in 'app','ocr','translation') {
        if (!$Owners.ContainsKey($owner) -or ($owner -eq 'app' -and @($Owners[$owner]).Count -eq 0)) { throw 'Declare app PIDs and explicit worker arrays.' }
        foreach ($processId in @($Owners[$owner])) {
            if (($processId -isnot [int] -and $processId -isnot [long]) -or $processId -le 0 -or $processId -gt [int]::MaxValue -or $seen.ContainsKey([int]$processId)) { throw 'Owner PIDs must be unique positive integers.' }
            $seen[[int]$processId]=$true
        }
    }
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'Output is required.' }
    $destination=[IO.Path]::GetFullPath($Path)
    $cache=[IO.Path]::GetFullPath((Join-Path $taskRoot '.cache'))+[IO.Path]::DirectorySeparatorChar
    if (!$destination.StartsWith($cache,[StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetExtension($destination) -ne '.json') { throw 'Output must be a new JSON file under this checkout .cache directory.' }
    return $destination
}
function Read-CimSample($ClassName) {
    $started=[DateTimeOffset]::UtcNow.ToString('o')
    try {
        $rows=@(Get-CimInstance -ClassName $ClassName -OperationTimeoutSec 1 -ErrorAction Stop)
        if (!$rows.Count) { throw "No rows from $ClassName." }
        return @{status='available'; sampledUtc=$started; completedUtc=[DateTimeOffset]::UtcNow.ToString('o'); rows=$rows; reason=$null}
    } catch { return @{status='unavailable'; sampledUtc=$started; completedUtc=[DateTimeOffset]::UtcNow.ToString('o'); rows=$null; reason=$_.Exception.Message} }
}
function Counter-Value($Row,$Name) {
    if ($null -eq $Row -or $null -eq $Row.PSObject.Properties[$Name] -or $null -eq $Row.$Name) { return $null }
    return $Row.$Name
}
function Observe-Value($Summary,$Name,$Value,$Kind='sampled-extrema') {
    if ($null -eq $Value) { return }
    if (!$Summary.Contains($Name)) { $Summary[$Name]=@{sampleCount=0; minimum=$Value; maximum=$Value; kind=$Kind} }
    $entry=$Summary[$Name]; $entry.sampleCount++
    if ($Value -lt $entry.minimum) { $entry.minimum=$Value }
    if ($Value -gt $entry.maximum) { $entry.maximum=$Value }
}
function Read-NvidiaHeadroom($Executable) {
    $started=[DateTimeOffset]::UtcNow.ToString('o'); $child=$null
    try {
        if (!$Executable) { throw 'Existing nvidia-smi unavailable; Windows budgets/free headroom not inferred.' }
        $start=[Diagnostics.ProcessStartInfo]::new()
        $start.FileName=$Executable; $start.Arguments='--query-gpu=index,uuid,memory.total,memory.used,memory.free --format=csv,noheader,nounits'
        $start.UseShellExecute=$false; $start.CreateNoWindow=$true; $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
        $child=[Diagnostics.Process]::Start($start)
        if (!$child.WaitForExit(500)) { $child.Kill(); throw 'nvidia-smi query exceeded 500 ms.' }
        if ($child.ExitCode -ne 0) { throw $child.StandardError.ReadToEnd() }
        $devices=@($child.StandardOutput.ReadToEnd().Trim() -split '\r?\n' | ForEach-Object {
            $fields=$_ -split ',\s*'
            if ($fields.Count -ne 5 -or @($fields[2..4] | Where-Object { $_ -notmatch '^\d+(\.\d+)?$' }).Count) { throw 'Unsupported nvidia-smi memory response.' }
            @{index=$fields[0]; uuid=$fields[1]; totalBytes=[long]([double]$fields[2]*1MB); usedBytes=[long]([double]$fields[3]*1MB); freeBytes=[long]([double]$fields[4]*1MB)}
        })
        return @{status='available'; sampledUtc=$started; completedUtc=[DateTimeOffset]::UtcNow.ToString('o'); devices=$devices; reason=$null}
    } catch { return @{status='unavailable'; sampledUtc=$started; completedUtc=[DateTimeOffset]::UtcNow.ToString('o'); devices=$null; reason=$_.Exception.Message} }
    finally { if ($child) { $child.Dispose() } }
}
function Read-ProcessSample($ProcessId,$KnownStarts) {
    $sample=[ordered]@{processId=$ProcessId; sampledUtc=[DateTimeOffset]::UtcNow.ToString('o'); lifecycle='unavailable'; name=$null; startedUtc=$null; workingSetBytes=$null; privateBytes=$null; processLifetimePeakWorkingSetBytes=$null; reason=$null}
    try {
        $process=Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
        if (!$process) { $sample.lifecycle='not-running'; return $sample }
        try {
            $birth=$process.StartTime.ToUniversalTime().ToString('o'); $sample.name=$process.ProcessName; $sample.startedUtc=$birth
            if ($KnownStarts.ContainsKey($ProcessId) -and $KnownStarts[$ProcessId] -ne $birth) { $sample.lifecycle='pid-reused'; $sample.reason='PID no longer identifies the declared process lifetime.'; return $sample }
            $KnownStarts[$ProcessId]=$birth; $process.Refresh()
            if ($process.HasExited) { $sample.lifecycle='not-running'; return $sample }
            $sample.lifecycle='running'; $sample.workingSetBytes=$process.WorkingSet64; $sample.privateBytes=$process.PrivateMemorySize64; $sample.processLifetimePeakWorkingSetBytes=$process.PeakWorkingSet64
        } finally { $process.Dispose() }
    } catch { $sample.reason=$_.Exception.Message }
    return $sample
}
function Run-ResourceReport($Seconds,$Owners,$Destination) {
    $knownStarts=@{}; $summary=[ordered]@{}; $count=0; $failure=$null
    $declarations=@(foreach ($owner in 'app','ocr','translation') {
        foreach ($processId in @($Owners[$owner])) {
            $point=Read-ProcessSample $processId $knownStarts; $point.owner=$owner
            if (!$knownStarts.ContainsKey($processId)) { $knownStarts[$processId]='unavailable-at-declaration' }
            $point
        }
    })
    $nvidia=(Get-Command nvidia-smi -ErrorAction SilentlyContinue).Source
    $identity=[ordered]@{
        schemaVersion=1; mode='windows-resource-points'; startedUtc=[DateTimeOffset]::UtcNow.ToString('o'); machine=$env:COMPUTERNAME
        operatingSystem=[Environment]::OSVersion.VersionString; powerShellVersion=$PSVersionTable.PSVersion.ToString(); collectorProcessId=$PID
        collectorSha256=(Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash; durationSeconds=$Seconds; declaredProcessOwners=$Owners
        processDeclarations=$declarations; targetSampleIntervalMilliseconds=1000; predeclaredSamples=$Seconds+1; stopwatchFrequency=[Diagnostics.Stopwatch]::Frequency; nvidiaSmi=$nvidia
        counterSources=@{process='System.Diagnostics.Process'; machine='Win32_PerfFormattedData_PerfOS_Memory'; gpuAdapters='Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory'; gpuProcesses='Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory'; headroom='nvidia-smi memory.total/used/free MiB converted to bytes'}
        limitations=@(
            'All memory readings are point samples; sampled extrema can miss subsecond pressure.'
            'OS peak working set spans the process lifetime, not a stage/GPU peak or sum of concurrent peaks.'
            'Sequential CIM/vendor readings have different provider clocks/update cadence, not an atomic snapshot.'
            'Paging rates are whole-machine page-in/write activity, not app/worker faults or pagefile-only I/O.'
            'NVIDIA free framebuffer is vendor headroom; Windows LUIDs are not mapped to NVIDIA UUIDs/budgets.'
            'Owners are declared PIDs. New worker PIDs need a new declaration; empty arrays are not zero resource cost.'
            'Allocation/GC, retained buffers, process hard faults and non-NVIDIA headroom remain unmeasured.'
            'Collector overhead/cadence delays are recorded; normal source application/background load is not stopped.'
            'This report does not prove meaning/coverage, visible captions, timing budgets or live reading acceptance.'
        )
    }
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Destination)) | Out-Null
    $stream=[IO.File]::Open($Destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    $writer=[IO.StreamWriter]::new($stream,[Text.UTF8Encoding]::new($false)); $clock=[Diagnostics.Stopwatch]::StartNew()
    try {
        $header=$identity | ConvertTo-Json -Depth 8 -Compress; $writer.Write($header.Substring(0,$header.Length-1)+',"samples":[')
        for ($index=0; $index -le $Seconds; $index++) {
            $due=$index*1000; $wait=$due-$clock.Elapsed.TotalMilliseconds
            if ($wait -gt 0) { Start-Sleep -Milliseconds ([int][Math]::Ceiling($wait)) }
            $began=$clock.Elapsed.TotalMilliseconds
            if ($began-$due -ge 1000) { continue }
            $sampleUtc=[DateTimeOffset]::UtcNow.ToString('o')
            $memory=Read-CimSample 'Win32_PerfFormattedData_PerfOS_Memory'
            $machine=[ordered]@{status=$memory.status; sampledUtc=$memory.sampledUtc; completedUtc=$memory.completedUtc; reason=$memory.reason}
            $row=if ($memory.rows) { $memory.rows[0] } else { $null }
            foreach ($property in 'AvailableBytes','CommittedBytes','CommitLimit','PageReadsPersec','PageWritesPersec','PagesInputPersec','PagesOutputPersec') { $machine[$property]=Counter-Value $row $property; Observe-Value $summary "machine/$property" $machine[$property] }
            $machine.providerTimestamp=Counter-Value $row 'Timestamp_PerfTime'; $machine.providerFrequency=Counter-Value $row 'Frequency_PerfTime'
            $adapter=Read-CimSample 'Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory'
            $gpuProcess=Read-CimSample 'Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory'
            $adapterPoints=if ($adapter.rows) { @($adapter.rows | ForEach-Object {
                $point=[ordered]@{adapter=$_.Name; dedicatedBytes=(Counter-Value $_ 'DedicatedUsage'); sharedBytes=(Counter-Value $_ 'SharedUsage'); providerTimestamp=(Counter-Value $_ 'Timestamp_PerfTime'); providerFrequency=(Counter-Value $_ 'Frequency_PerfTime')}
                Observe-Value $summary "gpu/$($_.Name)/dedicatedBytes" $point.dedicatedBytes; Observe-Value $summary "gpu/$($_.Name)/sharedBytes" $point.sharedBytes; $point
            }) } else { $null }
            $processPoints=@(foreach ($owner in 'app','ocr','translation') {
                foreach ($processId in @($Owners[$owner])) {
                    $point=Read-ProcessSample $processId $knownStarts; $point.owner=$owner
                    $point.gpuMemoryStatus=$gpuProcess.status; $point.gpuMemoryReason=$gpuProcess.reason
                    $point.gpuAdapters=if ($gpuProcess.rows -and $point.lifecycle -eq 'running') { @($gpuProcess.rows | Where-Object { $_.Name -match ('^pid_'+$processId+'_') } | ForEach-Object {
                        $gpu=[ordered]@{instance=$_.Name; dedicatedBytes=(Counter-Value $_ 'DedicatedUsage'); sharedBytes=(Counter-Value $_ 'SharedUsage'); providerTimestamp=(Counter-Value $_ 'Timestamp_PerfTime')}
                        Observe-Value $summary "$owner/$processId/gpu/$($_.Name)/dedicatedBytes" $gpu.dedicatedBytes; Observe-Value $summary "$owner/$processId/gpu/$($_.Name)/sharedBytes" $gpu.sharedBytes; $gpu
                    }) } else { $null }
                    if ($point.lifecycle -eq 'running' -and $gpuProcess.status -eq 'available' -and ($null -eq $point.gpuAdapters -or @($point.gpuAdapters).Count -eq 0)) { $point.gpuMemoryStatus='not-observed'; $point.gpuMemoryReason='No per-PID GPU instance observed; unknown, not zero.' }
                    Observe-Value $summary "$owner/$processId/workingSetBytes" $point.workingSetBytes; Observe-Value $summary "$owner/$processId/privateBytes" $point.privateBytes
                    Observe-Value $summary "$owner/$processId/processLifetimePeakWorkingSetBytes" $point.processLifetimePeakWorkingSetBytes 'process-lifetime-os-peak-observed'; $point
                }
            })
            $headroom=Read-NvidiaHeadroom $nvidia
            foreach ($device in $headroom.devices) { Observe-Value $summary "nvidia/$($device.uuid)/freeBytes" $device.freeBytes }
            $sample=[ordered]@{index=$index; sampledUtc=$sampleUtc; elapsedMilliseconds=$began; targetElapsedMilliseconds=$due; scheduleLatenessMilliseconds=[Math]::Max(0,$began-$due); collectionMilliseconds=$clock.Elapsed.TotalMilliseconds-$began; machine=$machine; processes=$processPoints; gpuAdapters=@{status=$adapter.status; sampledUtc=$adapter.sampledUtc; completedUtc=$adapter.completedUtc; reason=$adapter.reason; adapters=$adapterPoints}; gpuProcessCounters=@{status=$gpuProcess.status; sampledUtc=$gpuProcess.sampledUtc; completedUtc=$gpuProcess.completedUtc; reason=$gpuProcess.reason}; gpuHeadroom=$headroom}
            if ($count) { $writer.Write(',') }; $writer.Write(($sample | ConvertTo-Json -Depth 10 -Compress)); $writer.Flush(); $count++
        }
    } catch { $failure=$_.Exception.Message }
    finally {
        $ending=[ordered]@{finishedUtc=[DateTimeOffset]::UtcNow.ToString('o'); observedSamples=$count; missedScheduledSamples=$Seconds+1-$count; samplingComplete=($count -eq $Seconds+1); elapsedMilliseconds=$clock.Elapsed.TotalMilliseconds; succeeded=($null -eq $failure); failure=$failure; summary=$summary}
        $tail=$ending | ConvertTo-Json -Depth 8 -Compress; $writer.Write('],'+$tail.Substring(1)); $writer.Dispose()
    }
    if ($failure) { throw $failure }; Write-Host "RESOURCE report: $Destination ($count point samples)."
}
function Assert-True($Condition,$Message) { if (!$Condition) { throw $Message } }
function Test-ResourceReport {
    $owners=@{app=@($PID); ocr=@(); translation=@()}; $path=Join-Path $taskRoot ('.cache/resource-self-check/'+[Guid]::NewGuid().ToString('N')+'.json')
    $invalid=@(@{seconds=0; owners=$owners; path=$path}, @{seconds=1; owners=@{app=@($PID); ocr=@([long]$PID); translation=@()}; path=$path}, @{seconds=1; owners=@{app=@('bad'); ocr=@(); translation=@()}; path=$path}, @{seconds=1; owners=@{app=@(); ocr=@(); translation=@()}; path=$path}, @{seconds=1; owners=$owners; path=(Join-Path $taskRoot 'public.json')})
    foreach ($bad in $invalid) { $rejected=$false; try { Assert-Declaration $bad.seconds $bad.owners $bad.path | Out-Null } catch { $rejected=$true }; Assert-True $rejected 'Malformed declarations must fail before output.' }
    $summary=[ordered]@{}; Observe-Value $summary 'point' $null; Assert-True (!$summary.Contains('point')) 'Unavailable values must not become zero.'
    Observe-Value $summary 'point' 10; Observe-Value $summary 'point' 4; Observe-Value $summary 'peak' 99 'process-lifetime-os-peak-observed'
    Assert-True ($summary.point.sampleCount -eq 2 -and $summary.point.maximum -eq 10 -and $summary.point.kind -eq 'sampled-extrema' -and $summary.peak.kind -ne $summary.point.kind) 'Point extrema and OS peaks must stay distinct.'
    $missing=Read-ProcessSample ([int]::MaxValue) @{}; Assert-True ($missing.lifecycle -eq 'not-running' -and $null -eq $missing.workingSetBytes) 'Missing processes must not become zero samples.'
    $unsupported=Read-NvidiaHeadroom $null; Assert-True ($unsupported.status -eq 'unavailable' -and $null -eq $unsupported.devices) 'Unavailable GPU headroom must be explicit.'
    Assert-True ($null -eq (Counter-Value ([pscustomobject]@{}) 'AvailableBytes')) 'Missing provider properties must stay null.'
    $reused=Read-ProcessSample $PID @{ $PID='impossible-start-time' }; Assert-True ($reused.lifecycle -eq 'pid-reused' -and $null -eq $reused.workingSetBytes) 'PID reuse must reject attribution.'
    try {
        $destination=Assert-Declaration 1 $owners $path; Run-ResourceReport 1 $owners $destination; $report=Get-Content -LiteralPath $destination -Raw | ConvertFrom-Json
        Assert-True ($report.succeeded -and $report.observedSamples -ge 1 -and $report.predeclaredSamples -eq 2 -and $report.observedSamples+$report.missedScheduledSamples -eq 2 -and $report.targetSampleIntervalMilliseconds -eq 1000) 'Bounded report must preserve observed/missed cadence counts.'
        Assert-True ($report.samples[0].processes[0].owner -eq 'app' -and $report.samples[0].processes[0].lifecycle -eq 'running') 'Declared PID/owner/lifecycle must be preserved.'
        Assert-True ($report.samples[0].processes[0].processLifetimePeakWorkingSetBytes -ge $report.samples[0].processes[0].workingSetBytes) 'OS peak cannot be a point-only measurement.'
        Assert-True (@($report.summary.PSObject.Properties | Where-Object { $_.Name -match '/workingSetBytes$' }).Count -eq 1) 'Absent workers cannot become zero samples.'
        $before=Get-FileHash -LiteralPath $destination; $rejected=$false; try { Run-ResourceReport 1 $owners $destination } catch { $rejected=$true }
        Assert-True ($rejected -and (Get-FileHash -LiteralPath $destination).Hash -eq $before.Hash) 'Existing evidence must not be overwritten.'
    } finally { if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path } }
    Write-Host 'PASS resource reporting: malformed declarations, nulls, extrema/peaks, PID reuse and bounded native collection.'
}
if ($SelfCheck) { Test-ResourceReport; return }
$destination=Assert-Declaration $DurationSeconds $ProcessOwners $Output
Run-ResourceReport $DurationSeconds $ProcessOwners $destination
