# Drives the real app over the local source viewer and keeps the app's own accepted caption-layer exports.
# Usage: live-qa.ps1 (-Pages <folder of page-*.png> | -Window <title substring>) -Out <evidence dir> [-Steps "..."] [-Stationary 60]
# -Window attaches to an already open source application (for example a browser) instead of the local viewer.
# -AppRoot runs another checkout's build (for example a baseline) under the same driver; metrics.csv samples resources each second.
param([string]$Pages, [Parameter(Mandatory)][string]$Out, [string]$Window, [string]$AppRoot, [string]$Evidence,
      [string]$Steps = "wait:25,pgdn,wait:12,pgup,wait:12,right,wait:25", [int]$Stationary = 0, [string]$Mode)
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
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);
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
if (-not $AppRoot) { $AppRoot = $root }
# Only the QA build can save the evidence this driver collects.
$appPath = Join-Path $AppRoot "src\Tsuzuki\bin\qa\Release\net10.0-windows10.0.19041.0\win-x64\Tsuzuki.exe"
if (-not (Test-Path -LiteralPath $appPath)) { throw "No QA build at $appPath. Build it in that checkout: dotnet build src/Tsuzuki/Tsuzuki.csproj -c Release -p:Qa=true" }
$evidence = if ($Evidence) { $Evidence } else { Join-Path $AppRoot ".cache\live-qa" }
$settings = Join-Path $env:LOCALAPPDATA "TsuzukiLocal\settings.json"
$backup = "$settings.live-qa-backup"
New-Item -ItemType Directory -Force $Out, $evidence | Out-Null
# The resource sampler is a background job with its own working directory, so it needs an absolute path.
$Out = (Resolve-Path $Out).Path
Get-ChildItem $evidence -File | Remove-Item
if (Test-Path $settings) { Copy-Item $settings $backup -Force }
$env:DOTNET_ROOT = '.tools\dotnet10', '.tools\dotnet' | ForEach-Object { Join-Path $root $_ } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1 # .tools\dotnet10: see scripts/setup.ps1
$A = [System.Windows.Automation.AutomationElement]
$Tree = [System.Windows.Automation.TreeScope]
# A system "Application Error" box steals focus and covers the page, so the read would be contaminated.
$errorBox = $A::RootElement.FindAll($Tree::Children, [System.Windows.Automation.Condition]::TrueCondition) | Where-Object { "$($_.Current.Name)" -like "*Application Error*" } | Select-Object -First 1
if ($errorBox) { throw "Close the '$($errorBox.Current.Name)' window before a live read; it would cover the page and take focus." }

function Find-Window([string[]]$prefixes, [int]$processId, [int]$seconds = 60) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        $hit = $A::RootElement.FindAll($Tree::Children, [System.Windows.Automation.Condition]::TrueCondition) |
            Where-Object { $name = "$($_.Current.Name)"; $_.Current.ProcessId -eq $processId -and ($prefixes | Where-Object { $name.StartsWith($_) }) } | Select-Object -First 1
        if ($hit) { return $hit }
        Start-Sleep -Milliseconds 300
    }
    throw "Window '$($prefixes -join "' or '")' did not appear."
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
# Older builds leave the window picker unnamed; it is the combo whose items list the source window.
function Window-Combo($parent, [scriptblock]$match) {
    try { return Combo $parent "Application window" } catch { }
    $comboType = New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::ComboBox)
    foreach ($combo in $parent.FindAll($Tree::Descendants, $comboType)) {
        $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand(); Start-Sleep -Milliseconds 300
        $hit = $combo.FindAll($Tree::Descendants, [System.Windows.Automation.Condition]::TrueCondition) |
            Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::ListItem -and (& $match $_.Current.Name) }
        $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
        if ($hit) { return $combo }
    }
    throw "No combo lists the source window."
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
function Pick($parent, [string]$list, [string]$item) {
    (Named (Named $parent $list ([System.Windows.Automation.ControlType]::List)) $item ([System.Windows.Automation.ControlType]::ListItem)).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 300
}
# Chooses the source window, captions in the balloon and the reading mode. Returns the name of the button that starts the read.
function Set-Reading($app, [scriptblock]$isSource, [string]$Mode) {
    # The window can appear before its controls are in the UIA tree; wait up to 30 s for them.
    $deadline = (Get-Date).AddSeconds(30)
    if ("$($app.Current.Name)".StartsWith("Tsuzuki")) {
        # The Tsuzuki window: the choices are lists, the window list refreshes itself, and the options are a second page.
        while ($true) { try { Pick $app "What to read" "A window"; break } catch { if ((Get-Date) -gt $deadline) { throw }; Start-Sleep -Milliseconds 500 } }
        Select-Item (Combo $app "Window") $isSource
        Pick $app "Sections" "Options"
        Select-Item (Combo $app "Captions") { param($n) $n -eq "In the balloon" }
        if ($Mode) { Pick $app "Quality" $Mode }
        Pick $app "Sections" "Read"
        return "Start reading"
    }
    $capture = $null
    while (-not $capture) {
        try { $capture = Combo $app "Capture" } catch { if ((Get-Date) -gt $deadline) { throw }; Start-Sleep -Milliseconds 500 }
    }
    Select-Item $capture { param($n) $n -eq "Window" }
    Start-Sleep -Milliseconds 500
    (Named $app "Refresh").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 500
    Select-Item (Window-Combo $app $isSource) $isSource
    Select-Item (Combo $app "Subtitle style") { param($n) $n -like "*overwrite*" }
    if ($Mode) { Select-Item (Combo $app "Reading mode") { param($n) $n -eq $Mode } }
    "Start translation"
}
function Status($app) {
    # The Tsuzuki window marks its status line; an older build's is found by its wording.
    $marked = $app.FindFirst($Tree::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, "Status")))
    if ($marked) { return $marked.Current.Name }
    ($app.FindAll($Tree::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))) |
        ForEach-Object { $_.Current.Name } | Where-Object { $_ -match "translated|Translat|Recogniz|caption|text|model|stopped|Watching|Scrolling" -and $_ -notlike "Keep reading*" -and $_ -notin "Start translation", "Stop" } | Select-Object -Last 1)
}
$log = New-Object System.Collections.Generic.List[string]
function Note([string]$line) { $stamp = (Get-Date).ToString("HH:mm:ss.fff"); $log.Add("$stamp $line"); Write-Host "$stamp $line" }

$viewerProcess = $null; $appProcess = $null; $hidden = @(); $sampler = $null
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
    $appProcess = Start-Process -FilePath $appPath -PassThru
    $sampler = Start-Job -ArgumentList $appProcess.Id, (Join-Path $Out "metrics.csv") {
        param($appId, $path)
        "utc,app_mb,translator_mb,ocr_mb,gpu_util,gpu_mem_mb" | Set-Content $path
        while ($true) {
            $processes = Get-CimInstance Win32_Process -Filter "Name='Tsuzuki.exe' OR Name='llama-server.exe' OR Name='python.exe'"
            $mb = { param($filter) [int](($processes | Where-Object $filter | Measure-Object WorkingSetSize -Sum).Sum / 1MB) }
            $app = & $mb { $_.ProcessId -eq $appId }
            $translator = & $mb { $_.Name -eq 'llama-server.exe' -or $_.CommandLine -like '*local-model*' }
            $ocr = & $mb { $_.CommandLine -like '*local-ocr*' }
            $gpu = (nvidia-smi --query-gpu=utilization.gpu,memory.used --format=csv,noheader,nounits 2>$null) -replace ' ', ''
            "$((Get-Date).ToUniversalTime().ToString('HH:mm:ss.fff')),$app,$translator,$ocr,$gpu" | Add-Content $path
            Start-Sleep -Milliseconds 1000
        }
    }
    $app = Find-Window "Tsuzuki" $appProcess.Id
    $isSource = { param($n) $n -eq $viewerTitle -or (-not $Window -and $n -like "*Local manga source viewer*") }
    $start = Set-Reading $app $isSource $Mode | Select-Object -Last 1
    New-Item -ItemType File -Force (Join-Path $evidence "request"), (Join-Path $evidence "trace-request") | Out-Null
    (Named $app $start).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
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
        if ($step -like "flow:*") {
            # flow:<screens>:<wheel notches or key>: wait until the app exports a complete view, hold 1 s, then wheel-scroll smoothly.
            $parts = $step.Split(":"); $rect = New-Object LiveQaNative+RECT
            [LiveQaNative]::GetWindowRect($viewerHandle, [ref]$rect) | Out-Null
            [LiveQaNative]::SetCursorPos([int](($rect.Left + $rect.Right) / 2), [int](($rect.Top + $rect.Bottom) / 2)) | Out-Null
            $misses = 0
            # A restored layer is intermediate; complete and verified-partial are final render outcomes.
            function Complete { @(Get-ChildItem $evidence -Filter *.json | Where-Object { (Get-Content $_.FullName -Raw) -match '"phase"\s*:\s*"(?:complete|verified-partial)"' }).Count }
            for ($screen = 0; $screen -lt [int]$parts[1]; $screen++) {
                $before = (Complete)
                New-Item -ItemType File -Force (Join-Path $evidence "request") | Out-Null
                # LIVE_QA_SCREEN_WAIT overrides the 40 s per-screen wait for slow pages; report the value used with the timings.
                $screenWait = if ($env:LIVE_QA_SCREEN_WAIT) { [int]$env:LIVE_QA_SCREEN_WAIT } else { 40 }
                $until = (Get-Date).AddSeconds($(if ($screen -eq 0) { [Math]::Max(75, $screenWait) } else { $screenWait }))
                # A 'restored' export consumes the request; ask again so the rescan's complete view is kept too.
                while ((Get-Date) -lt $until -and (Complete) -eq $before) {
                    # The app may be deleting the request at this moment; retry on the next poll.
                    try { if (-not (Test-Path (Join-Path $evidence "request"))) { New-Item -ItemType File -Force (Join-Path $evidence "request") | Out-Null } } catch { }
                    Start-Sleep -Milliseconds 100
                }
                if ((Complete) -eq $before) {
                    Note "flow: screen $screen never completed"; if (++$misses -ge 2) { break }
                } else { $misses = 0; Note "flow: screen $screen complete" }
                Start-Sleep -Seconds 1
                if ($screen + 1 -ge [int]$parts[1]) { break }
                Note "flow: scroll $screen utc $((Get-Date).ToUniversalTime().ToString('o'))"
                # A paged viewer turns with a key (flow:<screens>:left); a scrolling one takes wheel notches.
                if ($parts[2] -match '^\d+$') {
                    for ($notch = 0; $notch -lt [int]$parts[2]; $notch++) { [LiveQaNative]::mouse_event(0x0800, 0, 0, -120, [UIntPtr]::Zero); Start-Sleep -Milliseconds 110 }
                } else { [System.Windows.Forms.SendKeys]::SendWait("{$($parts[2].ToUpper())}") }
            }
            continue
        }
        if ($step -like "goto:*") {
            # The running browser opens the URL as a new foreground tab in the same window; nothing is typed into the page.
            Start-Process -FilePath (Get-Process -Id $viewer.Current.ProcessId).Path -ArgumentList $step.Substring(5)
            Start-Sleep -Seconds 2
            [LiveQaNative]::SetForegroundWindow($viewerHandle) | Out-Null
            Note "key: goto $($step.Substring(5))"
            continue
        }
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
    Note "texts: $(($app.FindAll($Tree::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))) | ForEach-Object { $_.Current.Name }) -join ' | ')"
    $stop = Named $app "Stop"
    $stop.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Seconds 2
    Note "stopped; status: $(Status $app)"
}
finally {
    if ($sampler) { Stop-Job $sampler; Remove-Job $sampler -Force }
    $log | Set-Content -Encoding utf8 (Join-Path $Out "driver.log")
    Get-ChildItem $evidence -File | Where-Object { $_.Name -notin "request", "trace-request" } | Copy-Item -Destination $Out
    if ($appProcess -and -not $appProcess.HasExited) { $appProcess.CloseMainWindow() | Out-Null; if (-not $appProcess.WaitForExit(15000)) { $appProcess.Kill() } }
    if ($viewerProcess -and -not $viewerProcess.HasExited) { $viewerProcess.Kill() }
    foreach ($handle in $hidden) { [LiveQaNative]::ShowWindow($handle, 9) | Out-Null }
    if (Test-Path $backup) { Move-Item $backup $settings -Force }
}
