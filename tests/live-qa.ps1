# Drives the real app over the local source viewer and keeps the app's own accepted caption-layer exports.
# Usage: live-qa.ps1 (-Pages <folder of page-*.png> | -Window <title substring>) -Out <evidence dir> [-Steps "..."] [-Stationary 60]
# -Window attaches to an already open source application (for example a browser) instead of the local viewer.
param([string]$Pages, [Parameter(Mandatory)][string]$Out, [string]$Window,
      [string]$Steps = "wait:25,pgdn,wait:12,pgup,wait:12,right,wait:25", [int]$Stationary = 0)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class LiveQaNative {
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
  public delegate bool EnumProc(IntPtr hwnd, IntPtr data);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc proc, IntPtr data);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
  public static string VisibleWindows(uint pid) {
    var lines = new System.Collections.Generic.List<string>();
    EnumWindows((h, d) => { uint p; GetWindowThreadProcessId(h, out p); RECT r;
      if (p == pid && IsWindowVisible(h) && GetWindowRect(h, out r)) lines.Add(h + ":" + r.Left + "," + r.Top + "," + (r.Right - r.Left) + "," + (r.Bottom - r.Top));
      return true; }, IntPtr.Zero);
    return string.Join(" ", lines);
  }
}
"@
$root = Split-Path $PSScriptRoot -Parent
$evidence = Join-Path $root ".cache\live-qa"
$settings = Join-Path $env:LOCALAPPDATA "TranslumoLocal\settings.json"
$backup = "$settings.live-qa-backup"
New-Item -ItemType Directory -Force $Out, $evidence | Out-Null
Get-ChildItem $evidence -File | Remove-Item
if (Test-Path $settings) { Copy-Item $settings $backup -Force }
$env:DOTNET_ROOT = Join-Path $root ".tools\dotnet"
$A = [System.Windows.Automation.AutomationElement]
$Tree = [System.Windows.Automation.TreeScope]

function Find-Window([string]$prefix, [int]$processId, [int]$seconds = 60) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        $hit = $A::RootElement.FindAll($Tree::Children, [System.Windows.Automation.Condition]::TrueCondition) |
            Where-Object { $_.Current.ProcessId -eq $processId -and "$($_.Current.Name)".StartsWith($prefix) } | Select-Object -First 1
        if ($hit) { return $hit }
        Start-Sleep -Milliseconds 300
    }
    throw "Window '$prefix' did not appear."
}
function Named($parent, [string]$name, $type = [System.Windows.Automation.ControlType]::Button) {
    $condition = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $name)),
        (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, $type)))
    $found = $parent.FindFirst($Tree::Descendants, $condition)
    if (-not $found) { throw "No $($type.ProgrammaticName) named '$name'." }
    $found
}
function Combo($parent, [string]$name) {
    $named = $parent.FindAll($Tree::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $name))) | Where-Object { $_.Current.ControlType -ne [System.Windows.Automation.ControlType]::Text } | Select-Object -First 1
    $comboType = New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::ComboBox)
    if ($named -and $named.Current.ControlType -ne [System.Windows.Automation.ControlType]::ComboBox -and $named.Current.ControlType -ne [System.Windows.Automation.ControlType]::Text) {
        $inner = $named.FindFirst($Tree::Descendants, $comboType); if ($inner) { return $inner }
    }
    Named $parent $name ([System.Windows.Automation.ControlType]::ComboBox)
}
function Select-Item($combo, [scriptblock]$match) {
    $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Start-Sleep -Milliseconds 400
    $item = $combo.FindAll($Tree::Descendants, [System.Windows.Automation.Condition]::TrueCondition) |
        Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::ListItem -and (& $match $_.Current.Name) } | Select-Object -First 1
    if (-not $item) { throw "No matching item in $($combo.Current.Name)." }
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
}
function Status($app) {
    ($app.FindAll($Tree::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))) |
        ForEach-Object { $_.Current.Name } | Where-Object { $_ -match "translated|Translat|Recogniz|caption|text|model|stopped|Watching|Scrolling" -and $_ -notlike "Keep reading*" } | Select-Object -Last 1)
}
$log = New-Object System.Collections.Generic.List[string]
function Note([string]$line) { $stamp = (Get-Date).ToString("HH:mm:ss.fff"); $log.Add("$stamp $line"); Write-Host "$stamp $line" }

$viewerProcess = $null; $appProcess = $null; $hidden = @()
try {
    if ($Window) {
        $viewer = $A::RootElement.FindAll($Tree::Children, [System.Windows.Automation.Condition]::TrueCondition) |
            Where-Object { "$($_.Current.Name)".Contains($Window) } | Select-Object -First 1
        if (-not $viewer) { throw "No open window titled '*$Window*'." }
        $viewerTitle = $viewer.Current.Name
    } else {
        $viewerProcess = Start-Process -FilePath (Join-Path $root "artifacts\source-viewer\MangaCheck.exe") -PassThru -WindowStyle Normal `
            -ArgumentList @("--source-viewer", "--root", "`"$root`"", "--pages", "`"$Pages`"")
        $viewer = Find-Window "Local manga source viewer" $viewerProcess.Id
        $viewerTitle = "Local manga source viewer"
    }
    $viewerHandle = [IntPtr]$viewer.Current.NativeWindowHandle
    # The app lists only visible windows; hide other viewers so the title match cannot pick a stale one.
    $hidden = @($A::RootElement.FindAll($Tree::Children, [System.Windows.Automation.Condition]::TrueCondition) |
        Where-Object { -not $Window -and "$($_.Current.Name)".StartsWith("Local manga source viewer") -and $_.Current.ProcessId -ne $viewerProcess.Id } |
        ForEach-Object { [IntPtr]$_.Current.NativeWindowHandle })
    foreach ($handle in $hidden) { [LiveQaNative]::ShowWindow($handle, 6) | Out-Null }
    $appProcess = Start-Process -FilePath (Join-Path $root "src\Translumo\bin\Release\net8.0-windows10.0.19041.0\win-x64\Translumo.exe") -PassThru
    $app = Find-Window "Translumo Local" $appProcess.Id
    Select-Item (Combo $app "Capture") { param($n) $n -eq "Window" }
    Start-Sleep -Milliseconds 500
    (Named $app "Refresh").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 500
    Select-Item (Combo $app "Application window") { param($n) $n -eq $viewerTitle -or (-not $Window -and $n -like "*Local manga source viewer*") }
    Select-Item (Combo $app "Subtitle style") { param($n) $n -like "*overwrite*" }
    New-Item -ItemType File -Force (Join-Path $evidence "request"), (Join-Path $evidence "trace-request") | Out-Null
    (Named $app "Start translation").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Note "started"
    # Keep the controls window off the page; the caption layer is clipped out wherever the controls sit.
    $app.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Minimized)
    [LiveQaNative]::SetForegroundWindow($viewerHandle) | Out-Null
    foreach ($step in $Steps.Split(",")) {
        if ($step -like "wait:*") {
            $until = (Get-Date).AddSeconds([int]$step.Substring(5)); $last = ""
            while ((Get-Date) -lt $until) { $s = Status $app; if ($s -ne $last) { Note "status: $s"; $last = $s }; Start-Sleep -Milliseconds 250 }
            continue
        }
        if ($step -eq "shot") {
            # What the reader sees: the real desktop with the overlay window composited over the source application.
            Add-Type -AssemblyName System.Drawing
            $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
            $bitmap = New-Object System.Drawing.Bitmap $screen.Width, $screen.Height
            $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
            $graphics.CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size, [System.Drawing.CopyPixelOperation]::SourceCopy)
            $shot = Join-Path $Out ("screen-{0:HHmmss}.png" -f (Get-Date))
            $bitmap.Save($shot, [System.Drawing.Imaging.ImageFormat]::Png); $graphics.Dispose(); $bitmap.Dispose()
            Note "shot: $shot windows: $([LiveQaNative]::VisibleWindows([uint32]$app.Current.ProcessId)) viewer: $([LiveQaNative]::VisibleWindows([uint32]$viewer.Current.ProcessId))"
            continue
        }
        [LiveQaNative]::SetForegroundWindow($viewerHandle) | Out-Null
        Start-Sleep -Milliseconds 150
        $keys = @{ pgdn = "{PGDN}"; pgup = "{PGUP}"; right = "{RIGHT}"; left = "{LEFT}"; plus = "{ADD}"; zero = "0"; home = "{HOME}" }[$step]
        if (-not $keys) { throw "Unknown step $step" }
        [System.Windows.Forms.SendKeys]::SendWait($keys)
        Note "key: $step"
    }
    if ($Stationary -gt 0) {
        Note "stationary start"
        $until = (Get-Date).AddSeconds($Stationary); $last = ""
        while ((Get-Date) -lt $until) { $s = Status $app; if ($s -ne $last) { Note "status: $s"; $last = $s }; Start-Sleep -Milliseconds 250 }
        Note "stationary end"
    }
    $stop = Named $app "Stop"
    $stop.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Seconds 2
    Note "stopped; status: $(Status $app)"
}
finally {
    $log | Set-Content -Encoding utf8 (Join-Path $Out "driver.log")
    Get-ChildItem $evidence -File | Where-Object { $_.Name -notin "request", "trace-request" } | Copy-Item -Destination $Out
    if ($appProcess -and -not $appProcess.HasExited) { $appProcess.CloseMainWindow() | Out-Null; if (-not $appProcess.WaitForExit(15000)) { $appProcess.Kill() } }
    if ($viewerProcess -and -not $viewerProcess.HasExited) { $viewerProcess.Kill() }
    foreach ($handle in $hidden) { [LiveQaNative]::ShowWindow($handle, 9) | Out-Null }
    if (Test-Path $backup) { Move-Item $backup $settings -Force }
}
