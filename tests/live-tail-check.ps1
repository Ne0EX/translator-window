# Executes the driver's actual flow loop with local stubs; no app, window or input device is used.
$ErrorActionPreference = 'Stop'
$tokens = $null; $parseErrors = $null
$driver = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'live-qa.ps1'), [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw $parseErrors[0] }
$completionFunctions = @($driver.FindAll({ param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Complete'
}, $true))
if ($completionFunctions.Count -ne 1) { throw 'Expected one completion predicate.' }
& {
    param($predicate)
    function Get-ChildItem { param($Path, $Filter) $phases | ForEach-Object { [pscustomobject]@{ FullName = $_ } } }
    function Get-Content { param($Path, [switch]$Raw) '{"phase":"' + $Path + '"}' }
    foreach ($case in @(@('complete', 1), @('verified-partial', 1), @('restored', 0), @('verified-progress', 0), @('deferred', 0))) {
        $phases = @($case[0])
        if ((& $predicate) -ne $case[1]) { throw "Incorrect completion for phase $($case[0])." }
    }
    $phases = @('complete', 'verified-partial', 'restored')
    if ((& $predicate) -ne 2) { throw 'Only final render outcomes may advance the driver.' }
} $completionFunctions[0].Body.GetScriptBlock()
Write-Output 'PASS: the actual completion predicate accepts complete/verified-partial and rejects intermediate exports.'
$loops = @($driver.FindAll({ param($node)
    $node -is [System.Management.Automation.Language.ForStatementAst] -and $node.Extent.Text -match '^for\s*\(\$screen\s*='
}, $true))
if ($loops.Count -ne 1) { throw 'Expected one screen flow loop.' }
$body = $loops[0].Extent.Text.Replace('[System.Windows.Forms.SendKeys]', '[LiveTailKeys]').Replace('[LiveQaNative]', '[LiveTailMouse]')
$flow = [scriptblock]::Create($body)
Add-Type @'
using System;
public static class LiveTailMouse {
    public static int Wheels;
    public static void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra) { Wheels++; }
}
public static class LiveTailKeys {
    public static int Keys;
    public static void SendWait(string key) { Keys++; }
}
'@
function Complete { $script:completions }
function New-Item { param($ItemType, [switch]$Force, $Path) $script:completions++ }
function Start-Sleep { param($Seconds, $Milliseconds) }
function Note([string]$line) { $script:notes.Add($line) }
$evidence = $PSScriptRoot
foreach ($case in @(@(1, 'left', 0, 0), @(3, 'left', 2, 0), @(3, '7', 0, 14))) {
    $parts = @('flow', [string]$case[0], $case[1]); $misses = 0
    $script:completions = 0; $script:notes = New-Object 'System.Collections.Generic.List[string]'
    [LiveTailKeys]::Keys = 0; [LiveTailMouse]::Wheels = 0
    & $flow
    if ([LiveTailKeys]::Keys -ne $case[2] -or [LiveTailMouse]::Wheels -ne $case[3]) {
        throw "Unexpected navigation after flow:$($case[0]):$($case[1])."
    }
    if (@($script:notes | Where-Object { $_ -like 'flow: screen * complete' }).Count -ne $case[0] -or
        @($script:notes | Where-Object { $_ -like 'flow: scroll *' }).Count -ne $case[0] - 1) {
        throw 'The final requested screen must complete without a navigation log entry.'
    }
}
Write-Output 'PASS: the actual flow loop completes every requested screen and never navigates after the last one.'
