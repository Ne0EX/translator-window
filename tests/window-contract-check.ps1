# Drives the real settings window with the live driver's own set-up code. The window runs over stand-in workers:
# no model, source viewer or screen capture is used. A control the driver cannot find fails here, not in a live read.
# Usage: window-contract-check.ps1 -Harness <folder that holds a built LayoutHoldCheck.exe> [-Dotnet <dotnet.exe whose runtimes launch it>]
param([Parameter(Mandatory)][string]$Harness, [string]$Dotnet = ('.tools/dotnet10/dotnet.exe', '.tools/dotnet/dotnet.exe' | ForEach-Object { Join-Path (Split-Path $PSScriptRoot -Parent) $_ } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [System.Windows.Automation.AutomationElement]
$Tree = [System.Windows.Automation.TreeScope]
$Type = [System.Windows.Automation.ControlType]
$tokens = $null; $parseErrors = $null
$driver = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'live-qa.ps1'), [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw $parseErrors[0] }
$needed = 'Find-Window', 'Named', 'Combo', 'Window-Combo', 'Select-Item', 'Pick', 'Set-Reading', 'Status'
$functions = @($driver.FindAll({ param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in $needed
}, $true))
if ($functions.Count -ne $needed.Count) { throw 'The driver no longer defines every set-up function this check runs.' }
foreach ($function in $functions) { . ([scriptblock]::Create($function.Extent.Text)) }

function Require([bool]$valid, [string]$message) { if (-not $valid) { throw $message } }
function Chosen($parent, [string]$name, $type) {
    ((Named $parent $name $type).GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection() |
        ForEach-Object { $_.Current.Name }) -join ','
}
function Present($parent, [string]$name) { try { Named $parent $name | Out-Null; $true } catch { $false } }
function Await([scriptblock]$reached, [string]$message) {
    $deadline = (Get-Date).AddSeconds(15)
    while (-not (& $reached)) { if ((Get-Date) -gt $deadline) { throw "$message Status: '$(Status $app)'." }; Start-Sleep -Milliseconds 200 }
}
# Every control a keyboard can reach must say what it is to a screen reader.
function Require-Names($parent, [string]$page) {
    $focusable = New-Object System.Windows.Automation.PropertyCondition($A::IsKeyboardFocusableProperty, $true)
    $unnamed = @($parent.FindAll($Tree::Descendants, $focusable) | Where-Object { -not "$($_.Current.Name)".Trim() } |
        ForEach-Object { $_.Current.ControlType.ProgrammaticName })
    Require ($unnamed.Count -eq 0) "Controls without an accessible name on the $page page: $($unnamed -join ', ')."
}

$env:DOTNET_ROOT = Split-Path (Get-Command $Dotnet -ErrorAction Stop).Source -Parent
$exe = Get-ChildItem $Harness -Recurse -Filter LayoutHoldCheck.exe | Sort-Object LastWriteTime | Select-Object -Last 1
if (-not $exe) { throw "No built LayoutHoldCheck.exe under $Harness." }
$process = Start-Process -FilePath $exe.FullName -ArgumentList '--show-window' -PassThru -NoNewWindow
$null = $process.Handle   # without this read, PowerShell leaves ExitCode empty for a process it did not wait on
try {
    $app = Find-Window @('Tsuzuki', 'Translumo Local') $process.Id
    $start = Set-Reading $app { param($n) $n -eq 'Local manga source viewer' } 'Best quality' | Select-Object -Last 1
    Require ($start -eq 'Start reading') 'The driver did not recognise the Tsuzuki window.'
    Require ((Chosen $app 'What to read' $Type::List) -eq 'A window') 'The driver did not choose the window capture.'
    Require ((Chosen $app 'Window' $Type::ComboBox) -eq 'Local manga source viewer') 'The driver did not choose the source window.'
    Require-Names $app 'Read'
    Pick $app 'Sections' 'Options'
    Require ((Chosen $app 'Quality' $Type::List) -eq 'Best quality') 'The driver did not set the reading mode.'
    Require ((Chosen $app 'Captions' $Type::ComboBox) -eq 'In the balloon') 'The driver did not set captions in the balloon.'
    Require ($(try { Named $app 'Translator model' $Type::List | Out-Null; Named $app 'Hugging Face link' $Type::Edit | Out-Null; Named $app 'Add a model file' | Out-Null; $true } catch { $false })) 'Options no longer offers the translator model choice and install.'
    (Named $app 'Advanced' $Type::Group).GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Start-Sleep -Milliseconds 300
    Require-Names $app 'Options'
    Pick $app 'Sections' 'Privacy'
    Require (-not $(try { Named $app 'Advanced' $Type::Group | Out-Null; $true } catch { $false })) 'The Privacy page still shows the other options.'
    Pick $app 'Sections' 'Read'

    # The driver starts the read, then minimizes the window and keeps reading its status until it presses Stop.
    (Named $app $start).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $app.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Minimized)
    Await { Present $app 'Stop' } 'Stop cannot be found while a read runs in the minimized window.'
    Await { (Status $app) -like '*watching for text*' } 'The status of a running read cannot be read.'
    (Named $app 'Stop').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Await { (Status $app) -eq 'Translation stopped.' } 'Stop did not end the read.'
    Await { Present $app $start } 'The start button did not come back after Stop.'

    $app.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    if (-not $process.WaitForExit(15000)) { throw 'The window did not close.' }
    Require ($process.ExitCode -eq 0) "The window's process ended with exit code $($process.ExitCode)."
}
finally { if (-not $process.HasExited) { $process.Kill() } }
Write-Output 'PASS: the live driver sets up, starts, reads and stops the real window, and every reachable control has a name.'
