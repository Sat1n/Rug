param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [string]$EvidenceDir = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type @'
using System;
using System.Runtime.InteropServices;

public static class Win32UiHarness
{
    [DllImport("user32.dll")]
    public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    public static void LeftDown() { mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, (UIntPtr)0x52554749); }
    public static void LeftUp() { mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, (UIntPtr)0x52554749); }

    public static void MoveSoftware(int x, int y)
    {
        int left = GetSystemMetrics(76);
        int top = GetSystemMetrics(77);
        int width = GetSystemMetrics(78);
        int height = GetSystemMetrics(79);
        uint nx = (uint)Math.Round((double)(x - left) * 65535.0 / Math.Max(1, width - 1));
        uint ny = (uint)Math.Round((double)(y - top) * 65535.0 / Math.Max(1, height - 1));
        mouse_event(0xC001, nx, ny, 0, (UIntPtr)0x52554749);
    }

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);

    [DllImport("user32.dll")]
    public static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public const uint WM_SETTEXT = 0x000C;
    public const uint BM_CLICK = 0x00F5;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_SHOWWINDOW = 0x0040;
}
'@

# Enable Per-Monitor V2 DPI awareness so UIA BoundingRectangle and SetCursorPos share physical pixels.
[void][Win32UiHarness]::SetProcessDpiAwarenessContext([IntPtr](-4))

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$appPath = Join-Path $repoRoot "Rug.UI\bin\x64\$Configuration\net10.0-windows10.0.22621.0\win-x64\Rug.UI.exe"
$cliPath = Join-Path $repoRoot "Rug.Cli\bin\x64\$Configuration\net10.0\rug.exe"
if (-not (Test-Path $appPath)) { throw "Rug.UI.exe not found: $appPath" }
if (-not (Test-Path $cliPath)) { throw "rug.exe not found: $cliPath" }

if ([string]::IsNullOrWhiteSpace($EvidenceDir)) {
    $EvidenceDir = Join-Path $repoRoot "artifacts\5b01-evidence\$Configuration"
}
New-Item -ItemType Directory -Path $EvidenceDir -Force | Out-Null
$script:runLogPath = Join-Path $EvidenceDir 'run.log'
[IO.File]::WriteAllText($script:runLogPath, '', [Text.UTF8Encoding]::new($false))
function Log-Out([string]$line) {
    Write-Output $line
    [IO.File]::AppendAllText($script:runLogPath, $line + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("rug-5b01-ui-" + $Configuration + "-" + [Guid]::NewGuid().ToString('N'))
$pluginsRoot = Join-Path $tempRoot 'plugins'
New-Item -ItemType Directory -Path $pluginsRoot -Force | Out-Null

$target1Script = Join-Path $tempRoot 'target1.ps1'
$target2Script = Join-Path $tempRoot 'target2.ps1'
$target1InfoPath = Join-Path $tempRoot 'target1.json'
$target2InfoPath = Join-Path $tempRoot 'target2.json'
$target1MutateFlag = Join-Path $tempRoot 'target1.mutate'
$targetStopFlag = Join-Path $tempRoot 'targets.stop'

# Known marker coordinates in Target Window #1 physical client pixels (400x300 borderless window).
$markerX = 120
$markerY = 80
$markerW = 64
$markerH = 48

$target1Code = @'
param([string]$InfoPath, [string]$MutateFlag, [string]$StopFlag)
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type 'using System; using System.Runtime.InteropServices; public static class DpiCtx1 { [DllImport("user32.dll")] public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr v); [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h); }'
[void][DpiCtx1]::SetProcessDpiAwarenessContext([IntPtr](-4))

$script:mutated = $false
$bmpNormal = New-Object System.Drawing.Bitmap 400, 300
for ($y = 0; $y -lt 300; $y++) {
    for ($x = 0; $x -lt 400; $x++) {
        $r = [int](20 + ($x * 90) / 400)
        $g = [int](25 + ($y * 80) / 300)
        $b = [int](45 + ((($x -bxor $y) -band 0x3F)))
        $bmpNormal.SetPixel($x, $y, [System.Drawing.Color]::FromArgb(255, $r, $g, $b))
    }
}
# Paint distinctive non-repeating emblem at exact physical pixels (120, 80, 64, 48).
$g1 = [System.Drawing.Graphics]::FromImage($bmpNormal)
$g1.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::None
$g1.FillRectangle([System.Drawing.Brushes]::DarkSlateBlue, 120, 80, 64, 48)
$g1.FillRectangle([System.Drawing.Brushes]::Cyan, 124, 84, 24, 18)
$g1.FillRectangle([System.Drawing.Brushes]::LimeGreen, 156, 106, 24, 18)
$g1.FillRectangle([System.Drawing.Brushes]::OrangeRed, 156, 84, 24, 18)
$g1.FillRectangle([System.Drawing.Brushes]::Gold, 124, 106, 24, 18)
$penGold = New-Object System.Drawing.Pen ([System.Drawing.Color]::Yellow, 3)
$g1.DrawRectangle($penGold, 121, 81, 61, 45)
$penWhite = New-Object System.Drawing.Pen ([System.Drawing.Color]::White, 2)
$g1.DrawLine($penWhite, 124, 84, 179, 123)
$g1.DrawLine($penWhite, 179, 84, 124, 123)
$g1.Dispose()
$penGold.Dispose()
$penWhite.Dispose()

$form = New-Object System.Windows.Forms.Form
$form.Text = 'Rug5B01Target1'
$form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::None
$form.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
$form.AutoScaleMode = [System.Windows.Forms.AutoScaleMode]::None
$form.Location = New-Object System.Drawing.Point 40, 60
$form.Size = New-Object System.Drawing.Size 400, 300
$form.TopMost = $true
$form.ShowInTaskbar = $true

$form.Add_Paint({
    param($s, $e)
    if ($script:mutated) {
        $e.Graphics.Clear([System.Drawing.Color]::FromArgb(255, 255, 0, 255))
    } else {
        $e.Graphics.DrawImageUnscaled($bmpNormal, 0, 0)
    }
})

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 50
$timer.Add_Tick({
    if (-not $script:mutated -and (Test-Path $MutateFlag)) {
        $script:mutated = $true
        $form.Invalidate()
        $form.Update()
    }
    if (Test-Path $StopFlag) {
        $timer.Stop()
        $form.Close()
    }
})

$form.Add_Shown({
    $info = @{
        hwnd = $form.Handle.ToInt64()
        hexHwnd = ('0x{0:X}' -f $form.Handle.ToInt64())
        x = $form.Left
        y = $form.Top
        width = $form.ClientSize.Width
        height = $form.ClientSize.Height
        dpi = [int][DpiCtx1]::GetDpiForWindow($form.Handle)
    } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($InfoPath, $info, [Text.UTF8Encoding]::new($false))
    $timer.Start()
})

[System.Windows.Forms.Application]::Run($form)
$bmpNormal.Dispose()
'@

$target2Code = @'
param([string]$InfoPath, [string]$StopFlag)
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type 'using System; using System.Runtime.InteropServices; public static class DpiCtx2 { [DllImport("user32.dll")] public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr v); [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h); }'
[void][DpiCtx2]::SetProcessDpiAwarenessContext([IntPtr](-4))

$form = New-Object System.Windows.Forms.Form
$form.Text = 'Rug5B01Target2'
$form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::None
$form.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
$form.AutoScaleMode = [System.Windows.Forms.AutoScaleMode]::None
$form.Location = New-Object System.Drawing.Point 40, 410
$form.Size = New-Object System.Drawing.Size 320, 240
$form.BackColor = [System.Drawing.Color]::FromArgb(255, 16, 110, 128)
$form.TopMost = $true
$form.ShowInTaskbar = $true

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 50
$timer.Add_Tick({
    if (Test-Path $StopFlag) {
        $timer.Stop()
        $form.Close()
    }
})

$form.Add_Shown({
    $info = @{
        hwnd = $form.Handle.ToInt64()
        hexHwnd = ('0x{0:X}' -f $form.Handle.ToInt64())
        x = $form.Left
        y = $form.Top
        width = $form.ClientSize.Width
        height = $form.ClientSize.Height
        dpi = [int][DpiCtx2]::GetDpiForWindow($form.Handle)
    } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($InfoPath, $info, [Text.UTF8Encoding]::new($false))
    $timer.Start()
})

[System.Windows.Forms.Application]::Run($form)
'@

[IO.File]::WriteAllText($target1Script, $target1Code, [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText($target2Script, $target2Code, [Text.UTF8Encoding]::new($false))

function Wait-Condition([scriptblock]$Condition, [double]$TimeoutSec = 15, [string]$Label = 'condition') {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
        $res = & $Condition
        if ($null -ne $res -and $res -ne $false) { return $res }
        Start-Sleep -Milliseconds 40
    }
    throw "Timed out after ${TimeoutSec}s waiting for: $Label"
}

function Find-ById($root, [string]$automationId) {
    $cond = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $automationId)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Find-ByName($root, [string]$name) {
    $cond = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, $name)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Invoke-UiElement($element, [string]$label) {
    Wait-Condition { $element.Current.IsEnabled } 10 "$label enabled" | Out-Null
    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Select-NavItem($element) {
    try {
        $element.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    } catch {
        $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
}

function Perform-MouseDrag([int]$x1, [int]$y1, [int]$x2, [int]$y2, [int]$steps = 16) {
    [Win32UiHarness]::MoveSoftware($x1, $y1)
    Start-Sleep -Milliseconds 60
    [Win32UiHarness]::LeftDown()
    Start-Sleep -Milliseconds 80
    for ($i = 1; $i -le $steps; $i++) {
        $mx = [int][Math]::Round($x1 + ($x2 - $x1) * ($i / [double]$steps))
        $my = [int][Math]::Round($y1 + ($y2 - $y1) * ($i / [double]$steps))
        [Win32UiHarness]::MoveSoftware($mx, $my)
        Start-Sleep -Milliseconds 15
    }
    Start-Sleep -Milliseconds 80
    [Win32UiHarness]::LeftUp()
    Start-Sleep -Milliseconds 150
}

function Wait-SaveDialog([int]$appPid) {
    return Wait-Condition {
        $condPid = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $appPid)
        $condWin = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)
        $all = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
            [System.Windows.Automation.TreeScope]::Children,
            [System.Windows.Automation.AndCondition]::new($condPid, $condWin))
        foreach ($w in $all) {
            if ($w.Current.ClassName -eq '#32770') { return $w }
            $nested = $w.FindFirst([System.Windows.Automation.TreeScope]::Children,
                [System.Windows.Automation.PropertyCondition]::new(
                    [System.Windows.Automation.AutomationElement]::ClassNameProperty, '#32770'))
            if ($null -ne $nested) { return $nested }
        }
        return $null
    } 12 'FileSavePicker dialog (#32770)'
}

function Drive-SaveDialog([int]$appPid, [string]$targetPath, [switch]$Cancel) {
    $dlg = Wait-SaveDialog $appPid
    Start-Sleep -Milliseconds 350
    $dlgHwnd = [IntPtr]$dlg.Current.NativeWindowHandle
    if ($Cancel) {
        $cancelHwnd = [Win32UiHarness]::GetDlgItem($dlgHwnd, 2)
        if ($cancelHwnd -ne [IntPtr]::Zero) {
            [void][Win32UiHarness]::PostMessageW($cancelHwnd, [Win32UiHarness]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)
        } else {
            $dlg.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
        }
    } else {
        $edit = Wait-Condition {
            return $dlg.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.PropertyCondition]::new(
                    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, '1001'))
        } 8 'Save dialog file name edit (1001)'
        $editHwnd = [IntPtr]$edit.Current.NativeWindowHandle
        if ($editHwnd -eq [IntPtr]::Zero) { throw 'Save dialog edit 1001 has null HWND' }
        [void][Win32UiHarness]::SendMessageW($editHwnd, [Win32UiHarness]::WM_SETTEXT, [IntPtr]::Zero, $targetPath)
        Start-Sleep -Milliseconds 150
        $saveHwnd = Wait-Condition {
            $h = [Win32UiHarness]::GetDlgItem($dlgHwnd, 1)
            if ($h -ne [IntPtr]::Zero) { return $h }
            return $null
        } 8 'Save dialog Save button (ID=1)'
        [void][Win32UiHarness]::PostMessageW($saveHwnd, [Win32UiHarness]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)
    }
    # Wait for dialog to disappear
    Wait-Condition {
        $condPid = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $appPid)
        $all = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
            [System.Windows.Automation.TreeScope]::Children, $condPid)
        foreach ($w in $all) {
            if ($w.Current.ClassName -eq '#32770') { return $false }
            $nested = $w.FindFirst([System.Windows.Automation.TreeScope]::Children,
                [System.Windows.Automation.PropertyCondition]::new(
                    [System.Windows.Automation.AutomationElement]::ClassNameProperty, '#32770'))
            if ($null -ne $nested) { return $false }
        }
        return $true
    } 10 'FileSavePicker dialog close' | Out-Null
}

function Parse-RoiText([string]$text) {
    if ($text -match 'x=(\d+),\s*y=(\d+),\s*width=(\d+),\s*height=(\d+)') {
        return @{
            x = [int]$Matches[1]
            y = [int]$Matches[2]
            width = [int]$Matches[3]
            height = [int]$Matches[4]
        }
    }
    throw "Unable to parse ROI text: '$text'"
}

function Compute-MarkerScreenCoords($surfaceRect, [int]$frameW, [int]$frameH, [int]$mx, [int]$my, [int]$mw, [int]$mh) {
    $scale = [Math]::Min($surfaceRect.Width / [double]$frameW, $surfaceRect.Height / [double]$frameH)
    $dispW = $frameW * $scale
    $dispH = $frameH * $scale
    $ox = $surfaceRect.Left + ($surfaceRect.Width - $dispW) / 2.0
    $oy = $surfaceRect.Top + ($surfaceRect.Height - $dispH) / 2.0
    return @{
        scale = $scale
        x1 = [int][Math]::Round($ox + $mx * $scale)
        y1 = [int][Math]::Round($oy + $my * $scale)
        x2 = [int][Math]::Round($ox + ($mx + $mw) * $scale)
        y2 = [int][Math]::Round($oy + ($my + $mh) * $scale)
    }
}

$pTarget1 = $null
$pTarget2 = $null
$app = $null
$prevPlugins = $env:RUG_PLUGINS_ROOT

try {
    $probePt = New-Object Win32UiHarness+POINT
    if (-not [Win32UiHarness]::GetCursorPos([ref]$probePt)) {
        throw "Interactive desktop input is unavailable (GetCursorPos failed; the Windows session appears locked or on a secure desktop). Unlock the desktop and re-run."
    }
    $screens = @([System.Windows.Forms.Screen]::AllScreens | ForEach-Object {
        @{
            deviceName = $_.DeviceName
            primary = $_.Primary
            bounds = "$($_.Bounds.X),$($_.Bounds.Y),$($_.Bounds.Width)x$($_.Bounds.Height)"
            workingArea = "$($_.WorkingArea.X),$($_.WorkingArea.Y),$($_.WorkingArea.Width)x$($_.WorkingArea.Height)"
        }
    })
    Log-Out ("ENV monitors=" + ($screens.Count) + " primary=" + ($screens | Where-Object { $_.primary } | Select-Object -First 1).bounds)

    # 1. Start controlled target windows #1 and #2
    $pTarget1 = Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $target1Script, '-InfoPath', $target1InfoPath, '-MutateFlag', $target1MutateFlag, '-StopFlag', $targetStopFlag) -PassThru
    $pTarget2 = Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $target2Script, '-InfoPath', $target2InfoPath, '-StopFlag', $targetStopFlag) -PassThru

    Wait-Condition { Test-Path $target1InfoPath } 12 'Target 1 ready' | Out-Null
    Wait-Condition { Test-Path $target2InfoPath } 12 'Target 2 ready' | Out-Null
    $t1 = Get-Content $target1InfoPath -Raw | ConvertFrom-Json
    $t2 = Get-Content $target2InfoPath -Raw | ConvertFrom-Json
    Log-Out ("TARGET1 hwnd=$($t1.hexHwnd) size=$($t1.width)x$($t1.height) dpi=$($t1.dpi) pos=$($t1.x),$($t1.y)")
    Log-Out ("TARGET2 hwnd=$($t2.hexHwnd) size=$($t2.width)x$($t2.height) dpi=$($t2.dpi) pos=$($t2.x),$($t2.y)")

    # 2. Launch real Rug.UI.exe
    $env:RUG_PLUGINS_ROOT = $pluginsRoot
    $app = Start-Process -FilePath $appPath -WorkingDirectory (Split-Path $appPath) -PassThru

    $mainWin = Wait-Condition {
        if ($app.HasExited) { throw "Rug.UI.exe exited prematurely: $($app.ExitCode)" }
        return [System.Windows.Automation.AutomationElement]::RootElement.FindFirst(
            [System.Windows.Automation.TreeScope]::Children,
            [System.Windows.Automation.AndCondition]::new(
                [System.Windows.Automation.PropertyCondition]::new(
                    [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $app.Id),
                [System.Windows.Automation.PropertyCondition]::new(
                    [System.Windows.Automation.AutomationElement]::ClassNameProperty, 'WinUIDesktopWin32WindowClass')))
    } 20 'Rug.UI main window (WinUIDesktopWin32WindowClass)'

    $mainHwnd = [IntPtr]$mainWin.Current.NativeWindowHandle
    $mainDpi = [int][Win32UiHarness]::GetDpiForWindow($mainHwnd)
    $dpiScale = [Math]::Max(1.0, $mainDpi / 96.0)
    $workArea = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $winX = 470
    $winY = 20
    $size1W = [int][Math]::Min($workArea.Width - $winX - 20, [Math]::Round(1540 * $dpiScale))
    $size1H = [int][Math]::Min($workArea.Height - $winY - 20, [Math]::Round(1300 * $dpiScale))
    $size2W = [int][Math]::Min($workArea.Width - $winX - 20, [Math]::Round(1300 * $dpiScale))
    $size2H = [int][Math]::Min($workArea.Height - $winY - 20, [Math]::Round(1140 * $dpiScale))
    Log-Out ("HOST config=$Configuration pid=$($app.Id) hwnd=0x{0:X} dpi=$mainDpi size1=${size1W}x${size1H} size2=${size2W}x${size2H}" -f $mainHwnd.ToInt64())

    # Position Rug.UI cleanly to the right of Target #1/#2 and bring it above normal desktop windows.
    [void][Win32UiHarness]::SetWindowPos($mainHwnd, [IntPtr](-1), $winX, $winY, $size1W, $size1H, [Win32UiHarness]::SWP_SHOWWINDOW)
    [void][Win32UiHarness]::SetWindowPos($mainHwnd, [IntPtr](-2), $winX, $winY, $size1W, $size1H, [Win32UiHarness]::SWP_SHOWWINDOW)
    [void][Win32UiHarness]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 400

    # 3. Navigate to DevTools page
    $devNav = Wait-Condition { Find-ById $mainWin 'HostDevTools' } 12 'HostDevTools nav item'
    Select-NavItem $devNav
    $crosshair = Wait-Condition { Find-ByName $mainWin 'Window crosshair' } 12 'Window crosshair'
    # Re-apply target size1 after WinUIEx PersistenceId settles so window bounds are deterministic.
    [void][Win32UiHarness]::SetWindowPos($mainHwnd, [IntPtr](-1), $winX, $winY, $size1W, $size1H, [Win32UiHarness]::SWP_SHOWWINDOW)
    [void][Win32UiHarness]::SetWindowPos($mainHwnd, [IntPtr](-2), $winX, $winY, $size1W, $size1H, [Win32UiHarness]::SWP_SHOWWINDOW)
    [void][Win32UiHarness]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 350

    # 4. Bind Target #1 via real crosshair drag
    $chRect = $crosshair.Current.BoundingRectangle
    $chX = [int][Math]::Round($chRect.Left + $chRect.Width / 2.0)
    $chY = [int][Math]::Round($chRect.Top + $chRect.Height / 2.0)
    $t1CenterX = [int]$t1.x + [int]($t1.width / 2)
    $t1CenterY = [int]$t1.y + [int]($t1.height / 2)
    $ptCh = New-Object Win32UiHarness+POINT; $ptCh.X = $chX; $ptCh.Y = $chY
    $ptT1 = New-Object Win32UiHarness+POINT; $ptT1.X = $t1CenterX; $ptT1.Y = $t1CenterY
    $atCh = [Win32UiHarness]::GetAncestor([Win32UiHarness]::WindowFromPoint($ptCh), 2)
    $atT1 = [Win32UiHarness]::GetAncestor([Win32UiHarness]::WindowFromPoint($ptT1), 2)
    $fg = [Win32UiHarness]::GetForegroundWindow()
    Log-Out ("STAGE bind1-drag from=($chX,$chY) to=($t1CenterX,$t1CenterY) fg=0x{0:X} atCh=0x{1:X} atT1=0x{2:X} sm={3}x{4}" -f $fg.ToInt64(), $atCh.ToInt64(), $atT1.ToInt64(), [Win32UiHarness]::GetSystemMetrics(78), [Win32UiHarness]::GetSystemMetrics(79))
    Perform-MouseDrag $chX $chY $t1CenterX $t1CenterY 20
    $endPt = New-Object Win32UiHarness+POINT
    [void][Win32UiHarness]::GetCursorPos([ref]$endPt)
    Log-Out "STAGE bind1-drag-end cursor=($($endPt.X),$($endPt.Y))"

    try {
        Wait-Condition { $null -ne (Find-ByName $mainWin $t1.hexHwnd) } 8 "Bound HWND $($t1.hexHwnd)" | Out-Null
    } catch {
        $allText = @($mainWin.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)) | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -First 30)
        Log-Out ("DIAG texts=" + ($allText -join ' | '))
        throw
    }
    Log-Out "STAGE bind1=ok hwnd=$($t1.hexHwnd)"

    # 5. Start live preview and wait for first rendered frame
    $toggleBtn = Wait-Condition { Find-ById $mainWin 'DevToolsTogglePreviewButton' } 8 'Toggle preview button'
    Invoke-UiElement $toggleBtn 'Toggle preview'
    $freezeBtn = Wait-Condition { Find-ById $mainWin 'DevToolsFreezeButton' } 8 'Freeze button'
    Wait-Condition { $freezeBtn.Current.IsEnabled } 12 'Freeze button enabled after first frame' | Out-Null

    $previewImg = Wait-Condition {
        $condImg = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Image)
        $imgs = $mainWin.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condImg)
        foreach ($im in $imgs) {
            if ($im.Current.Name -match '^Captured preview (\d+)x(\d+)$') { return $im }
        }
        return $null
    } 10 'Captured preview image'

    if ($previewImg.Current.Name -notmatch '^Captured preview (\d+)x(\d+)$') {
        throw "Unexpected preview image name: $($previewImg.Current.Name)"
    }
    $frameW = [int]$Matches[1]
    $frameH = [int]$Matches[2]
    Log-Out "STAGE preview=ok capturedSize=${frameW}x${frameH}"

    # 6. Freeze currently displayed frame, then mutate Target #1 to verify frozen snapshot immutability
    Invoke-UiElement $freezeBtn 'Freeze frame'
    $freezeStatus = Wait-Condition { Find-ById $mainWin 'DevToolsFreezeStatus' } 8 'Freeze status'
    Wait-Condition { $freezeStatus.Current.Name -match '已冻结' } 8 'Frozen status text' | Out-Null
    $frozenStatusBeforeMutate = $freezeStatus.Current.Name
    Log-Out "STAGE freeze=ok status='$frozenStatusBeforeMutate'"

    # Mutate Target #1 to solid magenta and wait for multiple preview ticks to pass
    [IO.File]::WriteAllText($target1MutateFlag, 'mutate', [Text.UTF8Encoding]::new($false))
    Start-Sleep -Milliseconds 450
    if ($freezeStatus.Current.Name -ne $frozenStatusBeforeMutate) {
        throw "Freeze status changed after live target mutation: '$($freezeStatus.Current.Name)'"
    }

    # 7. Drag-select known marker at Preview Size #1 (using REVERSE drag BR -> TL!)
    [void][Win32UiHarness]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 150
    $surface = Wait-Condition { Find-ById $mainWin 'DevToolsPreviewSurface' } 8 'DevToolsPreviewSurface'
    $rect1 = $surface.Current.BoundingRectangle
    $coords1 = Compute-MarkerScreenCoords $rect1 $frameW $frameH $markerX $markerY $markerW $markerH
    Log-Out ("STAGE drag1 surface=$([int]$rect1.Width)x$([int]$rect1.Height) scale=$([Math]::Round($coords1.scale, 4)) reverse=($($coords1.x2),$($coords1.y2))->($($coords1.x1),$($coords1.y1))")
    Perform-MouseDrag $coords1.x2 $coords1.y2 $coords1.x1 $coords1.y1 18

    $roiTextEl = Wait-Condition { Find-ById $mainWin 'DevToolsRoiText' } 8 'DevToolsRoiText'
    $roiCliEl = Wait-Condition { Find-ById $mainWin 'DevToolsRoiCliText' } 8 'DevToolsRoiCliText'
    Wait-Condition { $roiTextEl.Current.Name -match '^x=\d+,' } 8 'ROI readout populated' | Out-Null
    $roi1Text = $roiTextEl.Current.Name
    $roi1Cli = $roiCliEl.Current.Name
    $roi1 = Parse-RoiText $roi1Text
    Log-Out "STAGE roi1 text='$roi1Text' cli='$roi1Cli'"

    # Verify Copy --roi button puts exact CLI argument into clipboard
    $copyRoiBtn = Wait-Condition { Find-ById $mainWin 'DevToolsCopyRoiButton' } 8 'Copy ROI button'
    Invoke-UiElement $copyRoiBtn 'Copy --roi'
    Start-Sleep -Milliseconds 150
    $clipText = ''
    try { $clipText = (Get-Clipboard -Raw).Trim() } catch { $clipText = [System.Windows.Forms.Clipboard]::GetText().Trim() }
    if ($clipText -ne $roi1Cli) {
        throw "Clipboard mismatch after Copy --roi: expected '$roi1Cli', got '$clipText'"
    }
    Log-Out "STAGE copyRoi=ok clipboard='$clipText'"

    # 8. Resize Rug.UI window to change preview scale and re-select the exact same marker (forward drag TL -> BR)
    [void][Win32UiHarness]::SetWindowPos($mainHwnd, [IntPtr]::Zero, $winX, $winY, $size2W, $size2H, [Win32UiHarness]::SWP_NOZORDER -bor [Win32UiHarness]::SWP_SHOWWINDOW)
    [void][Win32UiHarness]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 450
    $rect2 = $surface.Current.BoundingRectangle
    if ([Math]::Abs($rect2.Width - $rect1.Width) -lt 20 -and [Math]::Abs($rect2.Height - $rect1.Height) -lt 20) {
        throw "Preview surface did not resize meaningfully: rect1=$($rect1.Width)x$($rect1.Height) rect2=$($rect2.Width)x$($rect2.Height)"
    }
    $coords2 = Compute-MarkerScreenCoords $rect2 $frameW $frameH $markerX $markerY $markerW $markerH
    Log-Out ("STAGE drag2 surface=$([int]$rect2.Width)x$([int]$rect2.Height) scale=$([Math]::Round($coords2.scale, 4)) forward=($($coords2.x1),$($coords2.y1))->($($coords2.x2),$($coords2.y2))")
    Perform-MouseDrag $coords2.x1 $coords2.y1 $coords2.x2 $coords2.y2 18

    $roi2Text = $roiTextEl.Current.Name
    $roi2Cli = $roiCliEl.Current.Name
    $roi2 = Parse-RoiText $roi2Text
    Log-Out "STAGE roi2 text='$roi2Text' cli='$roi2Cli'"

    if ($roi2Text -ne $roi1Text -or $roi2Cli -ne $roi1Cli) {
        throw "ROI coordinates drifted after preview resize! size1='$roi1Text' vs size2='$roi2Text'"
    }
    if ($roi2.x -ne $markerX -or $roi2.y -ne $markerY -or $roi2.width -ne $markerW -or $roi2.height -ne $markerH) {
        throw "ROI coordinates did not match known marker ($markerX,$markerY,$markerW,$markerH): got '$roi2Text'"
    }
    Log-Out "STAGE resizeInvariance=ok exactMarker=($markerX,$markerY,$markerW,$markerH)"

    # 9. Test FileSavePicker Cancel, then Save Full Frame, then Export ROI
    $saveFullBtn = Wait-Condition { Find-ById $mainWin 'DevToolsSaveFrameButton' } 8 'Save full frame button'
    $exportRoiBtn = Wait-Condition { Find-ById $mainWin 'DevToolsExportRoiButton' } 8 'Export ROI button'
    $exportStatusEl = Wait-Condition { Find-ById $mainWin 'DevToolsExportStatus' } 8 'Export status'

    # 9a. Cancel save
    Invoke-UiElement $saveFullBtn 'Save full frame (cancel)'
    Drive-SaveDialog $app.Id '' -Cancel
    Wait-Condition { $exportStatusEl.Current.Name -eq '已取消保存。' } 8 'Cancel save status' | Out-Null
    Log-Out "STAGE cancelSave=ok status='$($exportStatusEl.Current.Name)'"

    # 9b. Save full frame PNG
    $fullPngPath = Join-Path $EvidenceDir 'exported-full.png'
    $roiPngPath = Join-Path $EvidenceDir 'exported-roi.png'
    if (Test-Path $fullPngPath) { Remove-Item $fullPngPath -Force }
    if (Test-Path $roiPngPath) { Remove-Item $roiPngPath -Force }

    Invoke-UiElement $saveFullBtn 'Save full frame'
    Drive-SaveDialog $app.Id $fullPngPath
    Wait-Condition { (Test-Path $fullPngPath) -and ($exportStatusEl.Current.Name -match '已保存整帧 PNG') } 10 'Full frame PNG saved' | Out-Null
    Log-Out "STAGE saveFull=ok path='$fullPngPath' status='$($exportStatusEl.Current.Name)'"

    # 9c. Export ROI PNG
    Invoke-UiElement $exportRoiBtn 'Export ROI'
    Drive-SaveDialog $app.Id $roiPngPath
    Wait-Condition { (Test-Path $roiPngPath) -and ($exportStatusEl.Current.Name -match '已导出选区 PNG') } 10 'ROI PNG saved' | Out-Null
    Log-Out "STAGE exportRoi=ok path='$roiPngPath' status='$($exportStatusEl.Current.Name)'"

    # 10. Verify exported PNG dimensions, pixel-by-pixel equality with frozen frame, and absence of magenta mutation or cyan ROI stroke
    $bmpFull = [System.Drawing.Bitmap]::new($fullPngPath)
    $bmpRoi = [System.Drawing.Bitmap]::new($roiPngPath)
    try {
        if ($bmpFull.Width -ne $frameW -or $bmpFull.Height -ne $frameH) {
            throw "Full PNG dimension mismatch: expected ${frameW}x${frameH}, got $($bmpFull.Width)x$($bmpFull.Height)"
        }
        if ($bmpRoi.Width -ne $roi2.width -or $bmpRoi.Height -ne $roi2.height) {
            throw "ROI PNG dimension mismatch: expected $($roi2.width)x$($roi2.height), got $($bmpRoi.Width)x$($bmpRoi.Height)"
        }
        $cornerPixel = $bmpFull.GetPixel(5, 5)
        if ($cornerPixel.R -eq 255 -and $cornerPixel.G -eq 0 -and $cornerPixel.B -eq 255) {
            throw "Full PNG contains mutated magenta background! Frozen snapshot was not immutable."
        }
        $borderPixel = $bmpRoi.GetPixel(0, 0)
        if ($borderPixel.R -eq 0 -and $borderPixel.G -eq 229 -and $borderPixel.B -eq 255) {
            throw "ROI PNG edge pixel matches cyan overlay stroke (#00E5FF); overlay leaked into export!"
        }
        for ($py = 0; $py -lt $bmpRoi.Height; $py++) {
            for ($px = 0; $px -lt $bmpRoi.Width; $px++) {
                $pf = $bmpFull.GetPixel($roi2.x + $px, $roi2.y + $py)
                $pr = $bmpRoi.GetPixel($px, $py)
                if ($pf.ToArgb() -ne $pr.ToArgb()) {
                    throw "Pixel mismatch between full.png and roi.png at ($px,$py): full=$pf roi=$pr"
                }
            }
        }
        Log-Out "STAGE pngVerify=ok full=$($bmpFull.Width)x$($bmpFull.Height) roi=$($bmpRoi.Width)x$($bmpRoi.Height) exactPixels=true"
    } finally {
        $bmpFull.Dispose()
        $bmpRoi.Dispose()
    }

    # 11. Verify exported PNGs with real 5A-03 rug.exe (full image + non-zero-origin enclosing --roi)
    function Invoke-RugCli([string[]]$cliArgs) {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $cliPath
        $psi.WorkingDirectory = Split-Path $cliPath
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.Arguments = ($cliArgs | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
        $p = [System.Diagnostics.Process]::Start($psi)
        $out = $p.StandardOutput.ReadToEnd()
        $err = $p.StandardError.ReadToEnd()
        $p.WaitForExit()
        return @{ exitCode = $p.ExitCode; stdout = $out; stderr = $err }
    }

    $cliFull = Invoke-RugCli @('vision', 'match', '--image', $fullPngPath, '--template', $roiPngPath, '--json')
    [IO.File]::WriteAllText((Join-Path $EvidenceDir 'cli-match-full.json'), $cliFull.stdout, [Text.UTF8Encoding]::new($false))
    if ($cliFull.exitCode -ne 0 -or -not [string]::IsNullOrEmpty($cliFull.stderr)) {
        throw "CLI full-image match failed: exit=$($cliFull.exitCode) stderr='$($cliFull.stderr)' stdout='$($cliFull.stdout)'"
    }
    $cliFullObj = $cliFull.stdout | ConvertFrom-Json
    if ($cliFullObj.result -ne 'Matched' -or $cliFullObj.matches.Count -lt 1) {
        throw "CLI full-image match did not match: $($cliFull.stdout)"
    }
    $hitFull = $cliFullObj.matches[0]
    if ($hitFull.x -ne $roi2.x -or $hitFull.y -ne $roi2.y -or $hitFull.width -ne $roi2.width -or $hitFull.height -ne $roi2.height) {
        throw "CLI full-image hit mismatch: expected ($($roi2.x),$($roi2.y),$($roi2.width),$($roi2.height)), got ($($hitFull.x),$($hitFull.y),$($hitFull.width),$($hitFull.height))"
    }
    Log-Out "STAGE cliFull=ok hit=($($hitFull.x),$($hitFull.y),$($hitFull.width),$($hitFull.height)) score=$($hitFull.score)"

    $enclosingX = [Math]::Max(1, $roi2.x - 24)
    $enclosingY = [Math]::Max(1, $roi2.y - 18)
    $enclosingW = [Math]::Min($frameW - $enclosingX, $roi2.width + 48)
    $enclosingH = [Math]::Min($frameH - $enclosingY, $roi2.height + 36)
    $enclosingRoiStr = "$enclosingX,$enclosingY,$enclosingW,$enclosingH"
    $cliRoi = Invoke-RugCli @('vision', 'match', '--image', $fullPngPath, '--template', $roiPngPath, '--roi', $enclosingRoiStr, '--json')
    [IO.File]::WriteAllText((Join-Path $EvidenceDir 'cli-match-roi.json'), $cliRoi.stdout, [Text.UTF8Encoding]::new($false))
    if ($cliRoi.exitCode -ne 0 -or -not [string]::IsNullOrEmpty($cliRoi.stderr)) {
        throw "CLI ROI match failed: exit=$($cliRoi.exitCode) stderr='$($cliRoi.stderr)' stdout='$($cliRoi.stdout)'"
    }
    $cliRoiObj = $cliRoi.stdout | ConvertFrom-Json
    if ($cliRoiObj.result -ne 'Matched' -or $cliRoiObj.matches.Count -lt 1) {
        throw "CLI ROI match did not match: $($cliRoi.stdout)"
    }
    $hitRoi = $cliRoiObj.matches[0]
    if ($hitRoi.x -ne $roi2.x -or $hitRoi.y -ne $roi2.y -or $hitRoi.width -ne $roi2.width -or $hitRoi.height -ne $roi2.height) {
        throw "CLI ROI hit mismatch: expected ($($roi2.x),$($roi2.y),$($roi2.width),$($roi2.height)), got ($($hitRoi.x),$($hitRoi.y),$($hitRoi.width),$($hitRoi.height))"
    }
    Log-Out "STAGE cliRoi=ok enclosingRoi=$enclosingRoiStr hit=($($hitRoi.x),$($hitRoi.y),$($hitRoi.width),$($hitRoi.height)) score=$($hitRoi.score)"

    # 12. Lifecycle: Resume preview clears ROI and snapshot
    $resumeBtn = Wait-Condition { Find-ById $mainWin 'DevToolsResumeButton' } 8 'Resume button'
    Invoke-UiElement $resumeBtn 'Resume preview'
    Wait-Condition { (-not $resumeBtn.Current.IsEnabled) -and (-not $exportRoiBtn.Current.IsEnabled) -and ($roiTextEl.Current.Name -match '未冻结') } 8 'Resume cleared freeze/ROI' | Out-Null
    Wait-Condition { $freezeBtn.Current.IsEnabled } 10 'Freeze button re-enabled on live resumed frames' | Out-Null
    Log-Out "STAGE resume=ok"

    # 13. Lifecycle: Freeze + ROI + Rebind to Target #2 clears old selection/snapshot
    Invoke-UiElement $freezeBtn 'Freeze before rebind'
    Wait-Condition { $freezeStatus.Current.Name -match '已冻结' } 8 'Frozen before rebind' | Out-Null
    [void][Win32UiHarness]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 120
    $rectNow = $surface.Current.BoundingRectangle
    $cQuick = Compute-MarkerScreenCoords $rectNow $frameW $frameH 40 40 50 40
    Perform-MouseDrag $cQuick.x1 $cQuick.y1 $cQuick.x2 $cQuick.y2 10
    Wait-Condition { $exportRoiBtn.Current.IsEnabled } 8 'ROI selected before rebind' | Out-Null

    $chRect2 = $crosshair.Current.BoundingRectangle
    $ch2X = [int][Math]::Round($chRect2.Left + $chRect2.Width / 2.0)
    $ch2Y = [int][Math]::Round($chRect2.Top + $chRect2.Height / 2.0)
    $t2CenterX = [int]$t2.x + [int]($t2.width / 2)
    $t2CenterY = [int]$t2.y + [int]($t2.height / 2)
    Perform-MouseDrag $ch2X $ch2Y $t2CenterX $t2CenterY 20

    Wait-Condition {
        ($null -ne (Find-ByName $mainWin $t2.hexHwnd)) -and
        (-not $resumeBtn.Current.IsEnabled) -and
        (-not $exportRoiBtn.Current.IsEnabled) -and
        ($roiTextEl.Current.Name -match '未冻结')
    } 10 "Rebound to Target #2 ($($t2.hexHwnd)) and cleared freeze/ROI" | Out-Null
    Log-Out "STAGE rebind=ok hwnd=$($t2.hexHwnd)"

    # 14. Lifecycle: Freeze + ROI + Leave page (Settings) + Return to DevTools clears old state
    Wait-Condition { $freezeBtn.Current.IsEnabled } 10 'Freeze enabled on Target #2' | Out-Null
    Invoke-UiElement $freezeBtn 'Freeze Target #2'
    Wait-Condition { $freezeStatus.Current.Name -match '已冻结' } 8 'Frozen Target #2' | Out-Null
    [void][Win32UiHarness]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 120
    $rectT2 = $surface.Current.BoundingRectangle
    $cT2 = Compute-MarkerScreenCoords $rectT2 ([int]$t2.width) ([int]$t2.height) 30 30 60 50
    Perform-MouseDrag $cT2.x1 $cT2.y1 $cT2.x2 $cT2.y2 10
    Wait-Condition { $exportRoiBtn.Current.IsEnabled } 8 'ROI selected before leave page' | Out-Null

    $settingsNav = Wait-Condition { Find-ById $mainWin 'HostSettings' } 8 'HostSettings nav item'
    Select-NavItem $settingsNav
    Start-Sleep -Milliseconds 350
    Select-NavItem $devNav

    $freezeStatusAfterReturn = Wait-Condition { Find-ById $mainWin 'DevToolsFreezeStatus' } 10 'DevToolsFreezeStatus after return'
    $roiTextAfterReturn = Wait-Condition { Find-ById $mainWin 'DevToolsRoiText' } 8 'DevToolsRoiText after return'
    $exportRoiAfterReturn = Wait-Condition { Find-ById $mainWin 'DevToolsExportRoiButton' } 8 'DevToolsExportRoiButton after return'
    $resumeAfterReturn = Wait-Condition { Find-ById $mainWin 'DevToolsResumeButton' } 8 'DevToolsResumeButton after return'

    if ($freezeStatusAfterReturn.Current.Name -ne '未冻结' -or
        $exportRoiAfterReturn.Current.IsEnabled -or
        $resumeAfterReturn.Current.IsEnabled -or
        ($roiTextAfterReturn.Current.Name -notmatch '未冻结')) {
        throw "Stale freeze/ROI leaked across page leave/return: status='$($freezeStatusAfterReturn.Current.Name)' roi='$($roiTextAfterReturn.Current.Name)'"
    }
    Log-Out "STAGE leavePage=ok"

    # 15. Natural WinUI window close with exit code 0
    $mainWin.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    if (-not $app.WaitForExit(15000)) {
        throw "Rug.UI.exe did not exit naturally within 15s"
    }
    if ($app.ExitCode -ne 0) {
        throw "Rug.UI.exe exited with non-zero exit code: $($app.ExitCode)"
    }
    Log-Out "STAGE close=ok exitCode=0"

    $summary = [ordered]@{
        configuration = $Configuration
        monitors = $screens
        hostDpi = $mainDpi
        target1 = $t1
        target2 = $t2
        capturedFrame = @{ width = $frameW; height = $frameH }
        knownMarker = @{ x = $markerX; y = $markerY; width = $markerW; height = $markerH }
        previewSize1 = @{
            surfaceWidth = [Math]::Round($rect1.Width, 2)
            surfaceHeight = [Math]::Round($rect1.Height, 2)
            scale = [Math]::Round($coords1.scale, 6)
            dragDirection = 'BR->TL'
            roi = $roi1
            cliArgument = $roi1Cli
        }
        previewSize2 = @{
            surfaceWidth = [Math]::Round($rect2.Width, 2)
            surfaceHeight = [Math]::Round($rect2.Height, 2)
            scale = [Math]::Round($coords2.scale, 6)
            dragDirection = 'TL->BR'
            roi = $roi2
            cliArgument = $roi2Cli
        }
        clipboardCopiedArg = $clipText
        exportedFiles = @{
            fullPng = $fullPngPath
            roiPng = $roiPngPath
        }
        cliVerification = @{
            fullMatch = $cliFullObj
            enclosingRoi = $enclosingRoiStr
            roiMatch = $cliRoiObj
        }
        lifecycle = @{
            cancelSave = $true
            frozenImmutableDuringTargetMutation = $true
            resumeClearedState = $true
            rebindClearedState = $true
            leavePageClearedState = $true
            naturalCloseExitCode = 0
        }
    }
    $summaryPath = Join-Path $EvidenceDir 'acceptance-summary.json'
    [IO.File]::WriteAllText($summaryPath, ($summary | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
    Log-Out "ACCEPTANCE PASS ($Configuration): $summaryPath"
} catch {
    $errText = "ERROR ($Configuration): " + ($_ | Out-String)
    try { Log-Out $errText } catch {}
    throw
} finally {
    $env:RUG_PLUGINS_ROOT = $prevPlugins
    try { [IO.File]::WriteAllText($targetStopFlag, 'stop') } catch {}
    if ($null -ne $app -and -not $app.HasExited) {
        try { $app.Kill() } catch {}
    }
    foreach ($p in @($pTarget1, $pTarget2)) {
        if ($null -ne $p -and -not $p.HasExited) {
            if (-not $p.WaitForExit(3000)) {
                try { $p.Kill() } catch {}
            }
        }
    }
    try { if (Test-Path $tempRoot) { Remove-Item $tempRoot -Recurse -Force } } catch {}
}
