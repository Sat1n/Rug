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

public static class Win32UiHarness5B02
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

# Per-Monitor V2 DPI awareness so UIA BoundingRectangle and pointer coordinates share physical pixels.
[void][Win32UiHarness5B02]::SetProcessDpiAwarenessContext([IntPtr](-4))

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$appPath = Join-Path $repoRoot "Rug.UI\bin\x64\$Configuration\net10.0-windows10.0.22621.0\win-x64\Rug.UI.exe"
$cliPath = Join-Path $repoRoot "Rug.Cli\bin\x64\$Configuration\net10.0\rug.exe"
if (-not (Test-Path $appPath)) { throw "Rug.UI.exe not found: $appPath" }
if (-not (Test-Path $cliPath)) { throw "rug.exe not found: $cliPath" }

if ([string]::IsNullOrWhiteSpace($EvidenceDir)) {
    $EvidenceDir = Join-Path $repoRoot "artifacts\5b02-evidence\$Configuration"
}
New-Item -ItemType Directory -Path $EvidenceDir -Force | Out-Null
$script:runLogPath = Join-Path $EvidenceDir 'run.log'
[IO.File]::WriteAllText($script:runLogPath, '', [Text.UTF8Encoding]::new($false))
function Log-Out([string]$line) {
    Write-Output $line
    [IO.File]::AppendAllText($script:runLogPath, $line + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("rug-5b02-ui-" + $Configuration + "-" + [Guid]::NewGuid().ToString('N'))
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

# Non-zero-origin enclosing ROI used for ROI-mode matching in both DevTools and rug.exe.
$enclosingRoiX = 96
$enclosingRoiY = 62
$enclosingRoiW = 112
$enclosingRoiH = 84

$target1Code = @'
param([string]$InfoPath, [string]$MutateFlag, [string]$StopFlag)
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type 'using System; using System.Runtime.InteropServices; public static class DpiCtx5B02T1 { [DllImport("user32.dll")] public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr v); [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h); }'
[void][DpiCtx5B02T1]::SetProcessDpiAwarenessContext([IntPtr](-4))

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
$form.Text = 'Rug5B02Target1'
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
        dpi = [int][DpiCtx5B02T1]::GetDpiForWindow($form.Handle)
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
Add-Type 'using System; using System.Runtime.InteropServices; public static class DpiCtx5B02T2 { [DllImport("user32.dll")] public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr v); [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h); }'
[void][DpiCtx5B02T2]::SetProcessDpiAwarenessContext([IntPtr](-4))

$form = New-Object System.Windows.Forms.Form
$form.Text = 'Rug5B02Target2'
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
        dpi = [int][DpiCtx5B02T2]::GetDpiForWindow($form.Handle)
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

function Set-TextBoxValue($element, [string]$value) {
    $element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}

function Set-CheckBoxState($element, [bool]$desiredChecked) {
    $tp = $element.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $isChecked = ($tp.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On)
    if ($isChecked -ne $desiredChecked) {
        $tp.Toggle()
        Wait-Condition {
            ($tp.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On) -eq $desiredChecked
        } 5 "CheckBox state=$desiredChecked" | Out-Null
    }
}

function Select-NavItem($element) {
    try {
        $element.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    } catch {
        $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
}

function Perform-MouseDrag([int]$x1, [int]$y1, [int]$x2, [int]$y2, [int]$steps = 16) {
    [Win32UiHarness5B02]::MoveSoftware($x1, $y1)
    Start-Sleep -Milliseconds 60
    [Win32UiHarness5B02]::LeftDown()
    Start-Sleep -Milliseconds 80
    for ($i = 1; $i -le $steps; $i++) {
        $mx = [int][Math]::Round($x1 + ($x2 - $x1) * ($i / [double]$steps))
        $my = [int][Math]::Round($y1 + ($y2 - $y1) * ($i / [double]$steps))
        [Win32UiHarness5B02]::MoveSoftware($mx, $my)
        Start-Sleep -Milliseconds 15
    }
    Start-Sleep -Milliseconds 80
    [Win32UiHarness5B02]::LeftUp()
    Start-Sleep -Milliseconds 150
}

function Wait-CommonFileDialog([int]$appPid, [string]$label) {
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
    } 12 "$label (#32770)"
}

function Drive-CommonFileDialog([int]$appPid, [string]$targetPath, [string]$label = 'File dialog', [switch]$Cancel) {
    $dlg = Wait-CommonFileDialog $appPid $label
    Start-Sleep -Milliseconds 350
    $dlgHwnd = [IntPtr]$dlg.Current.NativeWindowHandle
    if ($Cancel) {
        $cancelHwnd = [Win32UiHarness5B02]::GetDlgItem($dlgHwnd, 2)
        if ($cancelHwnd -ne [IntPtr]::Zero) {
            [void][Win32UiHarness5B02]::PostMessageW($cancelHwnd, [Win32UiHarness5B02]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)
        } else {
            $dlg.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
        }
    } else {
        $edit = Wait-Condition {
            $editCond = [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
            $edits = $dlg.FindAll([System.Windows.Automation.TreeScope]::Descendants, $editCond)
            foreach ($id in @('1148', '1001')) {
                foreach ($e in $edits) {
                    if ($e.Current.AutomationId -eq $id -and $e.Current.NativeWindowHandle -ne 0) {
                        return $e
                    }
                }
            }
            return $null
        } 8 "$label file name edit (1148/1001)"
        $editHwnd = [IntPtr]$edit.Current.NativeWindowHandle
        if ($editHwnd -eq [IntPtr]::Zero) { throw "$label edit control has null HWND" }
        [void][Win32UiHarness5B02]::SendMessageW($editHwnd, [Win32UiHarness5B02]::WM_SETTEXT, [IntPtr]::Zero, $targetPath)
        Start-Sleep -Milliseconds 150
        $okHwnd = Wait-Condition {
            $h = [Win32UiHarness5B02]::GetDlgItem($dlgHwnd, 1)
            if ($h -ne [IntPtr]::Zero) { return $h }
            return $null
        } 8 "$label confirm button (ID=1)"
        [void][Win32UiHarness5B02]::PostMessageW($okHwnd, [Win32UiHarness5B02]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)
    }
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
    } 10 "$label close" | Out-Null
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

function Parse-MatchSummary([string]$text) {
    if ($text -match 'x=(\d+),\s*y=(\d+),\s*width=(\d+),\s*height=(\d+),\s*score=([0-9]+(?:\.[0-9]+)?)') {
        return @{
            x = [int]$Matches[1]
            y = [int]$Matches[2]
            width = [int]$Matches[3]
            height = [int]$Matches[4]
            score = [double]::Parse($Matches[5], [Globalization.CultureInfo]::InvariantCulture)
        }
    }
    throw "Unable to parse match summary text: '$text'"
}

function Compute-MarkerScreenCoords($surfaceRect, [int]$frameW, [int]$frameH, [int]$mx, [int]$my, [int]$mw, [int]$mh) {
    $scale = [Math]::Min($surfaceRect.Width / [double]$frameW, $surfaceRect.Height / [double]$frameH)
    $dispW = $frameW * $scale
    $dispH = $frameH * $scale
    $ox = $surfaceRect.Left + ($surfaceRect.Width - $dispW) / 2.0
    $oy = $surfaceRect.Top + ($surfaceRect.Height - $dispH) / 2.0
    return @{
        scale = $scale
        ox = $ox
        oy = $oy
        dispW = $dispW
        dispH = $dispH
        x1 = [int][Math]::Round($ox + $mx * $scale)
        y1 = [int][Math]::Round($oy + $my * $scale)
        x2 = [int][Math]::Round($ox + ($mx + $mw) * $scale)
        y2 = [int][Math]::Round($oy + ($my + $mh) * $scale)
    }
}

function Measure-OverlayAlignment($surfaceEl, $previewImgEl, $overlayLabelEl, [int]$frameW, [int]$frameH, [int]$hitX, [int]$hitY) {
    $sRect = $surfaceEl.Current.BoundingRectangle
    $iRect = $previewImgEl.Current.BoundingRectangle
    $lRect = $overlayLabelEl.Current.BoundingRectangle
    $geom = Compute-MarkerScreenCoords $sRect $frameW $frameH $hitX $hitY 1 1

    # Verify PreviewImage fills the exact Uniform-scaled letterbox/pillarbox region of DevToolsPreviewSurface.
    $imgLeftErr = [Math]::Abs($iRect.Left - $geom.ox)
    $imgTopErr = [Math]::Abs($iRect.Top - $geom.oy)
    $imgWidthErr = [Math]::Abs($iRect.Width - $geom.dispW)
    $imgHeightErr = [Math]::Abs($iRect.Height - $geom.dispH)

    # Badge sits at Canvas.Left = max(0, hit.X), Canvas.Top = (hit.Y >= 18 ? hit.Y - 18 : hit.Y + 2) with Padding(3,1,3,1).
    $badgeX = [Math]::Max(0, $hitX) + 3.0
    $badgeY = $(if ($hitY -ge 18) { $hitY - 18 } else { $hitY + 2 }) + 1.0
    $expectedLabelLeft = $iRect.Left + $badgeX * ($iRect.Width / [double]$frameW)
    $expectedLabelTop = $iRect.Top + $badgeY * ($iRect.Height / [double]$frameH)
    $labelLeftErr = [Math]::Abs($lRect.Left - $expectedLabelLeft)
    $labelTopErr = [Math]::Abs($lRect.Top - $expectedLabelTop)

    return [ordered]@{
        surfaceWidth = [Math]::Round($sRect.Width, 2)
        surfaceHeight = [Math]::Round($sRect.Height, 2)
        imageRect = @{ left = [Math]::Round($iRect.Left, 2); top = [Math]::Round($iRect.Top, 2); width = [Math]::Round($iRect.Width, 2); height = [Math]::Round($iRect.Height, 2) }
        labelRect = @{ left = [Math]::Round($lRect.Left, 2); top = [Math]::Round($lRect.Top, 2); width = [Math]::Round($lRect.Width, 2); height = [Math]::Round($lRect.Height, 2) }
        scale = [Math]::Round($geom.scale, 6)
        imageBoxErrorPx = [Math]::Round([Math]::Max([Math]::Max($imgLeftErr, $imgTopErr), [Math]::Max($imgWidthErr, $imgHeightErr)), 2)
        expectedLabelLeft = [Math]::Round($expectedLabelLeft, 2)
        expectedLabelTop = [Math]::Round($expectedLabelTop, 2)
        labelLeftErrorPx = [Math]::Round($labelLeftErr, 2)
        labelTopErrorPx = [Math]::Round($labelTopErr, 2)
    }
}

function Compare-BitmapPixelsExact([string]$pathA, [string]$pathB, [string]$label) {
    $a = [System.Drawing.Bitmap]::new($pathA)
    $b = [System.Drawing.Bitmap]::new($pathB)
    try {
        if ($a.Width -ne $b.Width -or $a.Height -ne $b.Height) {
            throw "$label dimension mismatch: $($a.Width)x$($a.Height) vs $($b.Width)x$($b.Height)"
        }
        for ($y = 0; $y -lt $a.Height; $y++) {
            for ($x = 0; $x -lt $a.Width; $x++) {
                if ($a.GetPixel($x, $y).ToArgb() -ne $b.GetPixel($x, $y).ToArgb()) {
                    throw "$label pixel mismatch at ($x,$y): overlay contaminated exported PNG!"
                }
            }
        }
    } finally {
        $a.Dispose()
        $b.Dispose()
    }
}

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

$pTarget1 = $null
$pTarget2 = $null
$app = $null
$prevPlugins = $env:RUG_PLUGINS_ROOT

try {
    $probePt = New-Object Win32UiHarness5B02+POINT
    if (-not [Win32UiHarness5B02]::GetCursorPos([ref]$probePt)) {
        throw "Interactive desktop input is unavailable (GetCursorPos failed). Run from an unlocked interactive desktop session."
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

    # Create negative test templates: non-matching PNG & corrupt PNG
    $noMatchTemplatePath = Join-Path $EvidenceDir 'nomatch-template.png'
    $corruptTemplatePath = Join-Path $EvidenceDir 'corrupt-template.png'
    $bmpNoMatch = New-Object System.Drawing.Bitmap 32, 24
    try {
        $gn = [System.Drawing.Graphics]::FromImage($bmpNoMatch)
        $gn.Clear([System.Drawing.Color]::FromArgb(255, 250, 10, 220))
        $gn.FillRectangle([System.Drawing.Brushes]::Black, 0, 0, 16, 12)
        $gn.FillRectangle([System.Drawing.Brushes]::White, 16, 12, 16, 12)
        $gn.Dispose()
        $bmpNoMatch.Save($noMatchTemplatePath, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $bmpNoMatch.Dispose()
    }
    [IO.File]::WriteAllBytes($corruptTemplatePath, [byte[]](0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xDE, 0xAD, 0xBE, 0xEF))

    # 1. Start controlled Target #1 and Target #2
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
    $mainDpi = [int][Win32UiHarness5B02]::GetDpiForWindow($mainHwnd)
    $dpiScale = [Math]::Max(1.0, $mainDpi / 96.0)
    $workArea = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $winX = 470
    $winY = 20
    $size1W = [int][Math]::Min($workArea.Width - $winX - 20, [Math]::Round(1540 * $dpiScale))
    $size1H = [int][Math]::Min($workArea.Height - $winY - 20, [Math]::Round(1300 * $dpiScale))
    $size2W = [int][Math]::Min($workArea.Width - $winX - 20, [Math]::Round(1300 * $dpiScale))
    $size2H = [int][Math]::Min($workArea.Height - $winY - 20, [Math]::Round(1140 * $dpiScale))
    Log-Out ("HOST config=$Configuration pid=$($app.Id) hwnd=0x{0:X} dpi=$mainDpi size1=${size1W}x${size1H} size2=${size2W}x${size2H}" -f $mainHwnd.ToInt64())

    [void][Win32UiHarness5B02]::SetWindowPos($mainHwnd, [IntPtr](-1), $winX, $winY, $size1W, $size1H, [Win32UiHarness5B02]::SWP_SHOWWINDOW)
    [void][Win32UiHarness5B02]::SetWindowPos($mainHwnd, [IntPtr](-2), $winX, $winY, $size1W, $size1H, [Win32UiHarness5B02]::SWP_SHOWWINDOW)
    [void][Win32UiHarness5B02]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 400

    # 3. Navigate to DevTools and re-apply deterministic size1
    $devNav = Wait-Condition { Find-ById $mainWin 'HostDevTools' } 12 'HostDevTools nav item'
    Select-NavItem $devNav
    $crosshair = Wait-Condition { Find-ByName $mainWin 'Window crosshair' } 12 'Window crosshair'
    [void][Win32UiHarness5B02]::SetWindowPos($mainHwnd, [IntPtr](-1), $winX, $winY, $size1W, $size1H, [Win32UiHarness5B02]::SWP_SHOWWINDOW)
    [void][Win32UiHarness5B02]::SetWindowPos($mainHwnd, [IntPtr](-2), $winX, $winY, $size1W, $size1H, [Win32UiHarness5B02]::SWP_SHOWWINDOW)
    [void][Win32UiHarness5B02]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 350

    # 4. Bind Target #1 via real crosshair drag
    $chRect = $crosshair.Current.BoundingRectangle
    $chX = [int][Math]::Round($chRect.Left + $chRect.Width / 2.0)
    $chY = [int][Math]::Round($chRect.Top + $chRect.Height / 2.0)
    $t1CenterX = [int]$t1.x + [int]($t1.width / 2)
    $t1CenterY = [int]$t1.y + [int]($t1.height / 2)
    Perform-MouseDrag $chX $chY $t1CenterX $t1CenterY 20
    Wait-Condition { $null -ne (Find-ByName $mainWin $t1.hexHwnd) } 8 "Bound HWND $($t1.hexHwnd)" | Out-Null
    Log-Out "STAGE bind1=ok hwnd=$($t1.hexHwnd)"

    # 5. Start live preview and freeze frame, then mutate Target #1 to verify snapshot immutability
    $toggleBtn = Wait-Condition { Find-ById $mainWin 'DevToolsTogglePreviewButton' } 8 'Toggle preview button'
    Invoke-UiElement $toggleBtn 'Toggle preview'
    $freezeBtn = Wait-Condition { Find-ById $mainWin 'DevToolsFreezeButton' } 8 'Freeze button'
    Wait-Condition { $freezeBtn.Current.IsEnabled } 12 'Freeze button enabled' | Out-Null

    $previewImg = Wait-Condition {
        $condImg = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Image)
        $imgs = $mainWin.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condImg)
        foreach ($im in $imgs) {
            if ($im.Current.Name -match '^Captured preview (\d+)x(\d+)$') { return $im }
        }
        return $null
    } 10 'Captured preview image'
    if ($previewImg.Current.Name -notmatch '^Captured preview (\d+)x(\d+)$') { throw "Unexpected preview image name" }
    $frameW = [int]$Matches[1]
    $frameH = [int]$Matches[2]
    Log-Out "STAGE preview=ok capturedSize=${frameW}x${frameH}"

    Invoke-UiElement $freezeBtn 'Freeze frame'
    $freezeStatus = Wait-Condition { Find-ById $mainWin 'DevToolsFreezeStatus' } 8 'Freeze status'
    Wait-Condition { $freezeStatus.Current.Name -match '已冻结' } 8 'Frozen status' | Out-Null
    [IO.File]::WriteAllText($target1MutateFlag, 'mutate', [Text.UTF8Encoding]::new($false))
    Start-Sleep -Milliseconds 350
    Log-Out "STAGE freeze=ok status='$($freezeStatus.Current.Name)'"

    # 6. Drag-select known marker (120,80,64,48) and export clean baseline full & template PNGs
    [void][Win32UiHarness5B02]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 150
    $surface = Wait-Condition { Find-ById $mainWin 'DevToolsPreviewSurface' } 8 'DevToolsPreviewSurface'
    $rect1 = $surface.Current.BoundingRectangle
    $coordsMarker = Compute-MarkerScreenCoords $rect1 $frameW $frameH $markerX $markerY $markerW $markerH
    Perform-MouseDrag $coordsMarker.x1 $coordsMarker.y1 $coordsMarker.x2 $coordsMarker.y2 18

    $roiTextEl = Wait-Condition { Find-ById $mainWin 'DevToolsRoiText' } 8 'DevToolsRoiText'
    Wait-Condition { $roiTextEl.Current.Name -match '^x=\d+,' } 8 'Marker ROI selected' | Out-Null
    $markerRoi = Parse-RoiText $roiTextEl.Current.Name
    if ($markerRoi.x -ne $markerX -or $markerRoi.y -ne $markerY -or $markerRoi.width -ne $markerW -or $markerRoi.height -ne $markerH) {
        throw "Selected marker ROI mismatch: expected ($markerX,$markerY,$markerW,$markerH), got '$($roiTextEl.Current.Name)'"
    }
    Log-Out "STAGE selectMarker=ok roi='$($roiTextEl.Current.Name)'"

    $saveFullBtn = Wait-Condition { Find-ById $mainWin 'DevToolsSaveFrameButton' } 8 'Save full button'
    $exportRoiBtn = Wait-Condition { Find-ById $mainWin 'DevToolsExportRoiButton' } 8 'Export ROI button'
    $exportStatusEl = Wait-Condition { Find-ById $mainWin 'DevToolsExportStatus' } 8 'Export status'

    $fullPngPath = Join-Path $EvidenceDir 'exported-full.png'
    $templatePngPath = Join-Path $EvidenceDir 'exported-template.png'
    $fullWithOverlayPngPath = Join-Path $EvidenceDir 'exported-full-with-overlay.png'
    $roiWithOverlayPngPath = Join-Path $EvidenceDir 'exported-roi-with-overlay.png'
    foreach ($p in @($fullPngPath, $templatePngPath, $fullWithOverlayPngPath, $roiWithOverlayPngPath)) {
        if (Test-Path $p) { Remove-Item $p -Force }
    }

    Invoke-UiElement $saveFullBtn 'Save baseline full PNG'
    Drive-CommonFileDialog $app.Id $fullPngPath 'FileSavePicker (full)'
    Wait-Condition { (Test-Path $fullPngPath) -and ($exportStatusEl.Current.Name -match '已保存整帧 PNG') } 10 'Baseline full PNG saved' | Out-Null

    Invoke-UiElement $exportRoiBtn 'Export baseline template PNG'
    Drive-CommonFileDialog $app.Id $templatePngPath 'FileSavePicker (template)'
    Wait-Condition { (Test-Path $templatePngPath) -and ($exportStatusEl.Current.Name -match '已导出选区 PNG') } 10 'Baseline template PNG saved' | Out-Null
    Log-Out "STAGE exportBaseline=ok full='$fullPngPath' template='$templatePngPath'"

    # 7. Locate 5B-02 template match controls, verify defaults, pick template via real FileOpenPicker
    $tmplPathBox = Wait-Condition { Find-ById $mainWin 'DevToolsMatchTemplatePath' } 8 'DevToolsMatchTemplatePath'
    $browseTmplBtn = Wait-Condition { Find-ById $mainWin 'DevToolsBrowseTemplateButton' } 8 'DevToolsBrowseTemplateButton'
    $useRoiCheck = Wait-Condition { Find-ById $mainWin 'DevToolsMatchUseRoiCheck' } 8 'DevToolsMatchUseRoiCheck'
    $thresholdBox = Wait-Condition { Find-ById $mainWin 'DevToolsMatchThresholdBox' } 8 'DevToolsMatchThresholdBox'
    $runMatchBtn = Wait-Condition { Find-ById $mainWin 'DevToolsRunMatchButton' } 8 'DevToolsRunMatchButton'
    $matchStatusEl = Wait-Condition { Find-ById $mainWin 'DevToolsMatchStatus' } 8 'DevToolsMatchStatus'

    $defaultUseRoi = ($useRoiCheck.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On)
    $defaultThreshold = $thresholdBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($defaultUseRoi -ne $false) { throw "Expected MatchUseSelectedRoi default false, got true" }
    if ($defaultThreshold -ne '0.8') { throw "Expected MatchThresholdText default '0.8', got '$defaultThreshold'" }
    Log-Out "STAGE matchDefaults=ok useRoi=$defaultUseRoi threshold=$defaultThreshold"

    # Exercise FileOpenPicker Cancel first, then select exported-template.png
    Invoke-UiElement $browseTmplBtn 'Browse template (cancel)'
    Drive-CommonFileDialog $app.Id '' 'FileOpenPicker (cancel)' -Cancel
    Start-Sleep -Milliseconds 150
    Invoke-UiElement $browseTmplBtn 'Browse template (select)'
    Drive-CommonFileDialog $app.Id $templatePngPath 'FileOpenPicker (select)'
    Wait-Condition {
        $tmplPathBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -eq $templatePngPath
    } 8 'Template path populated from FileOpenPicker' | Out-Null
    Log-Out "STAGE browseTemplate=ok path='$templatePngPath'"

    # 8. Full-frame template match in DevTools
    Invoke-UiElement $runMatchBtn 'Run full-frame match'
    Wait-Condition { $matchStatusEl.Current.Name -match '命中\s+\d+\s+处' } 12 'Full-frame match status' | Out-Null
    $matchSummaryEl = Wait-Condition { Find-ById $mainWin 'DevToolsMatchSummary' } 8 'DevToolsMatchSummary'
    Wait-Condition { $matchSummaryEl.Current.Name -match 'x=\d+,' } 8 'Full-frame match summary' | Out-Null
    $uiFullHit = Parse-MatchSummary $matchSummaryEl.Current.Name
    if ($uiFullHit.x -ne $markerX -or $uiFullHit.y -ne $markerY -or $uiFullHit.width -ne $markerW -or $uiFullHit.height -ne $markerH -or $uiFullHit.score -lt 0.99) {
        throw "Full-frame UI hit mismatch: expected ($markerX,$markerY,$markerW,$markerH) score>=0.99, got '$($matchSummaryEl.Current.Name)'"
    }
    $overlayLabel1 = Wait-Condition { Find-ById $mainWin 'DevToolsMatchOverlayLabel1' } 8 'DevToolsMatchOverlayLabel1'
    $alignSize1 = Measure-OverlayAlignment $surface $previewImg $overlayLabel1 $frameW $frameH $uiFullHit.x $uiFullHit.y
    if ($alignSize1.imageBoxErrorPx -gt 4.0 -or $alignSize1.labelLeftErrorPx -gt 8.0 -or $alignSize1.labelTopErrorPx -gt 8.0) {
        throw "Overlay misaligned at size1: $($alignSize1 | ConvertTo-Json -Compress)"
    }
    Log-Out ("STAGE uiFullMatch=ok status='$($matchStatusEl.Current.Name)' hit=($($uiFullHit.x),$($uiFullHit.y),$($uiFullHit.width),$($uiFullHit.height)) score=$($uiFullHit.score) overlayErrPx=($($alignSize1.labelLeftErrorPx),$($alignSize1.labelTopErrorPx))")

    # 9. Export full & ROI PNGs WHILE BOTH match overlay and ROI overlay are visibly displayed; verify pixel-exact equality
    Invoke-UiElement $saveFullBtn 'Save full PNG with overlays visible'
    Drive-CommonFileDialog $app.Id $fullWithOverlayPngPath 'FileSavePicker (full with overlay)'
    Wait-Condition { (Test-Path $fullWithOverlayPngPath) -and ($exportStatusEl.Current.Name -match '已保存整帧 PNG') } 10 'Full PNG with overlay saved' | Out-Null

    Invoke-UiElement $exportRoiBtn 'Export ROI PNG with overlays visible'
    Drive-CommonFileDialog $app.Id $roiWithOverlayPngPath 'FileSavePicker (roi with overlay)'
    Wait-Condition { (Test-Path $roiWithOverlayPngPath) -and ($exportStatusEl.Current.Name -match '已导出选区 PNG') } 10 'ROI PNG with overlay saved' | Out-Null

    Compare-BitmapPixelsExact $fullPngPath $fullWithOverlayPngPath 'Full PNG overlay-free check'
    Compare-BitmapPixelsExact $templatePngPath $roiWithOverlayPngPath 'ROI PNG overlay-free check'
    Log-Out "STAGE exportOverlayFree=ok fullExact=true roiExact=true"

    # 10. Resize Rug.UI window to size2 and verify hit overlay moves and remains aligned with original pixels
    [void][Win32UiHarness5B02]::SetWindowPos($mainHwnd, [IntPtr]::Zero, $winX, $winY, $size2W, $size2H, [Win32UiHarness5B02]::SWP_NOZORDER -bor [Win32UiHarness5B02]::SWP_SHOWWINDOW)
    [void][Win32UiHarness5B02]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 450
    $alignSize2 = Measure-OverlayAlignment $surface $previewImg $overlayLabel1 $frameW $frameH $uiFullHit.x $uiFullHit.y
    if ([Math]::Abs($alignSize2.scale - $alignSize1.scale) -lt 0.2) {
        throw "Preview scale did not change meaningfully on resize: scale1=$($alignSize1.scale) scale2=$($alignSize2.scale)"
    }
    if ($alignSize2.imageBoxErrorPx -gt 4.0 -or $alignSize2.labelLeftErrorPx -gt 8.0 -or $alignSize2.labelTopErrorPx -gt 8.0) {
        throw "Overlay misaligned after resize to size2: $($alignSize2 | ConvertTo-Json -Compress)"
    }
    Log-Out ("STAGE overlayResizeAlign=ok scale1=$($alignSize1.scale) scale2=$($alignSize2.scale) label1=($($alignSize1.labelRect.left),$($alignSize1.labelRect.top)) label2=($($alignSize2.labelRect.left),$($alignSize2.labelRect.top)) errPx=($($alignSize2.labelLeftErrorPx),$($alignSize2.labelTopErrorPx))")

    # 11. Non-zero-origin ROI match in DevTools: drag enclosing ROI (96,62,112,84), enable ROI mode, run match
    $rect2 = $surface.Current.BoundingRectangle
    $coordsEnclosing = Compute-MarkerScreenCoords $rect2 $frameW $frameH $enclosingRoiX $enclosingRoiY $enclosingRoiW $enclosingRoiH
    Perform-MouseDrag $coordsEnclosing.x1 $coordsEnclosing.y1 $coordsEnclosing.x2 $coordsEnclosing.y2 18
    Wait-Condition {
        $rNow = Parse-RoiText $roiTextEl.Current.Name
        return ($rNow.x -gt 0 -and $rNow.y -gt 0 -and $rNow.x -le $markerX -and $rNow.y -le $markerY -and
                ($rNow.x + $rNow.width) -ge ($markerX + $markerW) -and ($rNow.y + $rNow.height) -ge ($markerY + $markerH) -and
                $rNow.width -gt $markerW)
    } 8 'Non-zero enclosing ROI selected' | Out-Null
    $enclosingActualRoi = Parse-RoiText $roiTextEl.Current.Name
    $enclosingRoiArg = "$($enclosingActualRoi.x),$($enclosingActualRoi.y),$($enclosingActualRoi.width),$($enclosingActualRoi.height)"
    Log-Out "STAGE selectEnclosingRoi=ok roi='$($roiTextEl.Current.Name)'"

    # Switching scope to ROI mode must immediately clear previous full-frame results & overlay
    Set-CheckBoxState $useRoiCheck $true
    Wait-Condition { $null -eq (Find-ById $mainWin 'DevToolsMatchOverlayLabel1') } 6 'Scope change cleared old overlay' | Out-Null
    Log-Out "STAGE scopeChangeClear=ok"

    Invoke-UiElement $runMatchBtn 'Run non-zero ROI match'
    Wait-Condition { $matchStatusEl.Current.Name -match '命中\s+\d+\s+处' } 12 'ROI match status' | Out-Null
    $matchSummaryEl = Wait-Condition { Find-ById $mainWin 'DevToolsMatchSummary' } 8 'ROI match summary'
    Wait-Condition { $matchSummaryEl.Current.Name -match 'x=\d+,' } 8 'ROI match summary populated' | Out-Null
    $uiRoiHit = Parse-MatchSummary $matchSummaryEl.Current.Name
    if ($uiRoiHit.x -ne $markerX -or $uiRoiHit.y -ne $markerY -or $uiRoiHit.width -ne $markerW -or $uiRoiHit.height -ne $markerH -or $uiRoiHit.score -lt 0.99) {
        throw "ROI UI hit did not translate back to exact full-frame coords ($markerX,$markerY,$markerW,$markerH): got '$($matchSummaryEl.Current.Name)'"
    }
    $overlayRoiLabel = Wait-Condition { Find-ById $mainWin 'DevToolsMatchOverlayLabel1' } 8 'ROI overlay label'
    $alignRoi = Measure-OverlayAlignment $surface $previewImg $overlayRoiLabel $frameW $frameH $uiRoiHit.x $uiRoiHit.y
    if ($alignRoi.labelLeftErrorPx -gt 8.0 -or $alignRoi.labelTopErrorPx -gt 8.0) {
        throw "ROI hit overlay misaligned: $($alignRoi | ConvertTo-Json -Compress)"
    }
    Log-Out ("STAGE uiRoiMatch=ok roi=$enclosingRoiArg hit=($($uiRoiHit.x),$($uiRoiHit.y),$($uiRoiHit.width),$($uiRoiHit.height)) score=$($uiRoiHit.score)")

    # 12. Real rug.exe cross-verification for BOTH full-frame and non-zero ROI
    # Tolerance contract: UI formats score to 4 decimal places (F4, max rounding error 5e-5), so |uiScore - cliScore| <= 1e-4.
    $uiScoreTolerance = 0.0001

    $cliFull = Invoke-RugCli @('vision', 'match', '--image', $fullPngPath, '--template', $templatePngPath, '--json')
    [IO.File]::WriteAllText((Join-Path $EvidenceDir 'cli-match-full.json'), $cliFull.stdout, [Text.UTF8Encoding]::new($false))
    if ($cliFull.exitCode -ne 0 -or -not [string]::IsNullOrEmpty($cliFull.stderr)) {
        throw "CLI full-frame match failed: exit=$($cliFull.exitCode) stderr='$($cliFull.stderr)' stdout='$($cliFull.stdout)'"
    }
    $cliFullObj = $cliFull.stdout | ConvertFrom-Json
    $cliFullHit = $cliFullObj.matches[0]
    $fullScoreDiff = [Math]::Abs($uiFullHit.score - [double]$cliFullHit.score)
    if ($cliFullHit.x -ne $uiFullHit.x -or $cliFullHit.y -ne $uiFullHit.y -or $cliFullHit.width -ne $uiFullHit.width -or $cliFullHit.height -ne $uiFullHit.height -or $fullScoreDiff -gt $uiScoreTolerance) {
        throw "Full-frame UI vs CLI mismatch: UI=($($uiFullHit.x),$($uiFullHit.y),$($uiFullHit.width),$($uiFullHit.height),$($uiFullHit.score)) CLI=($($cliFullHit.x),$($cliFullHit.y),$($cliFullHit.width),$($cliFullHit.height),$($cliFullHit.score)) diff=$fullScoreDiff"
    }

    $cliRoi = Invoke-RugCli @('vision', 'match', '--image', $fullPngPath, '--template', $templatePngPath, '--roi', $enclosingRoiArg, '--json')
    [IO.File]::WriteAllText((Join-Path $EvidenceDir 'cli-match-roi.json'), $cliRoi.stdout, [Text.UTF8Encoding]::new($false))
    if ($cliRoi.exitCode -ne 0 -or -not [string]::IsNullOrEmpty($cliRoi.stderr)) {
        throw "CLI ROI match failed: exit=$($cliRoi.exitCode) stderr='$($cliRoi.stderr)' stdout='$($cliRoi.stdout)'"
    }
    $cliRoiObj = $cliRoi.stdout | ConvertFrom-Json
    $cliRoiHit = $cliRoiObj.matches[0]
    $roiScoreDiff = [Math]::Abs($uiRoiHit.score - [double]$cliRoiHit.score)
    if ($cliRoiHit.x -ne $uiRoiHit.x -or $cliRoiHit.y -ne $uiRoiHit.y -or $cliRoiHit.width -ne $uiRoiHit.width -or $cliRoiHit.height -ne $uiRoiHit.height -or $roiScoreDiff -gt $uiScoreTolerance) {
        throw "ROI UI vs CLI mismatch: UI=($($uiRoiHit.x),$($uiRoiHit.y),$($uiRoiHit.width),$($uiRoiHit.height),$($uiRoiHit.score)) CLI=($($cliRoiHit.x),$($cliRoiHit.y),$($cliRoiHit.width),$($cliRoiHit.height),$($cliRoiHit.score)) diff=$roiScoreDiff"
    }
    Log-Out ("STAGE cliParity=ok fullDiff=$([Math]::Round($fullScoreDiff, 6)) roiDiff=$([Math]::Round($roiScoreDiff, 6)) tolerance=$uiScoreTolerance")

    # 13. Negative UI checks: invalid threshold, corrupt template, NoMatch
    Set-TextBoxValue $thresholdBox '1.5'
    Wait-Condition { $null -eq (Find-ById $mainWin 'DevToolsMatchOverlayLabel1') } 6 'Threshold change cleared overlay' | Out-Null
    Invoke-UiElement $runMatchBtn 'Run invalid threshold'
    Wait-Condition { $matchStatusEl.Current.Name -match '输入无效' } 8 'Invalid threshold status' | Out-Null
    Log-Out "STAGE invalidThreshold=ok status='$($matchStatusEl.Current.Name)'"

    Set-TextBoxValue $thresholdBox '0.8'
    Set-CheckBoxState $useRoiCheck $false
    Set-TextBoxValue $tmplPathBox $corruptTemplatePath
    Invoke-UiElement $runMatchBtn 'Run corrupt template'
    Wait-Condition { $matchStatusEl.Current.Name -match '输入无效' } 8 'Corrupt template status' | Out-Null
    Log-Out "STAGE corruptTemplate=ok status='$($matchStatusEl.Current.Name)'"

    Set-TextBoxValue $tmplPathBox $noMatchTemplatePath
    Invoke-UiElement $runMatchBtn 'Run NoMatch template'
    Wait-Condition { $matchStatusEl.Current.Name -match '未命中' } 10 'NoMatch status' | Out-Null
    if ($null -ne (Find-ById $mainWin 'DevToolsMatchOverlayLabel1')) {
        throw "Overlay label must not exist on NoMatch"
    }
    Log-Out "STAGE noMatch=ok status='$($matchStatusEl.Current.Name)'"

    # 14. Lifecycle invalidation: Resume clears hits; Rebind clears hits; Leave page & return clears hits
    Set-TextBoxValue $tmplPathBox $templatePngPath
    Invoke-UiElement $runMatchBtn 'Run match before resume'
    Wait-Condition { $null -ne (Find-ById $mainWin 'DevToolsMatchOverlayLabel1') } 10 'Overlay visible before resume' | Out-Null

    $resumeBtn = Wait-Condition { Find-ById $mainWin 'DevToolsResumeButton' } 8 'Resume button'
    Invoke-UiElement $resumeBtn 'Resume preview'
    Wait-Condition { (-not $resumeBtn.Current.IsEnabled) -and ($null -eq (Find-ById $mainWin 'DevToolsMatchOverlayLabel1')) } 8 'Resume cleared match overlay' | Out-Null
    Wait-Condition { $freezeBtn.Current.IsEnabled } 10 'Freeze re-enabled after resume' | Out-Null
    Log-Out "STAGE resumeClearsMatch=ok"

    # Freeze + match + rebind to Target #2
    Invoke-UiElement $freezeBtn 'Freeze before rebind'
    Wait-Condition { $freezeStatus.Current.Name -match '已冻结' } 8 'Frozen before rebind' | Out-Null
    Invoke-UiElement $runMatchBtn 'Run match before rebind'
    Wait-Condition { $matchStatusEl.Current.Name -match '(命中|未命中)' } 10 'Match completed before rebind' | Out-Null

    $chRect2 = $crosshair.Current.BoundingRectangle
    $ch2X = [int][Math]::Round($chRect2.Left + $chRect2.Width / 2.0)
    $ch2Y = [int][Math]::Round($chRect2.Top + $chRect2.Height / 2.0)
    $t2CenterX = [int]$t2.x + [int]($t2.width / 2)
    $t2CenterY = [int]$t2.y + [int]($t2.height / 2)
    Perform-MouseDrag $ch2X $ch2Y $t2CenterX $t2CenterY 20
    Wait-Condition {
        ($null -ne (Find-ByName $mainWin $t2.hexHwnd)) -and
        (-not $resumeBtn.Current.IsEnabled) -and
        ($matchStatusEl.Current.Name -notmatch '^(命中|未命中)') -and
        ($null -eq (Find-ById $mainWin 'DevToolsMatchOverlayLabel1'))
    } 10 "Rebound to Target #2 ($($t2.hexHwnd)) and cleared match" | Out-Null
    Log-Out "STAGE rebindClearsMatch=ok hwnd=$($t2.hexHwnd)"

    # Freeze Target #2 + run match + leave page (Settings) + return
    Wait-Condition { $freezeBtn.Current.IsEnabled } 10 'Freeze enabled on Target #2' | Out-Null
    Invoke-UiElement $freezeBtn 'Freeze Target #2'
    Wait-Condition { $freezeStatus.Current.Name -match '已冻结' } 8 'Frozen Target #2' | Out-Null
    Invoke-UiElement $runMatchBtn 'Run match on Target #2'
    Wait-Condition { $matchStatusEl.Current.Name -match '(命中|未命中)' } 10 'Match completed on Target #2' | Out-Null

    $settingsNav = Wait-Condition { Find-ById $mainWin 'HostSettings' } 8 'HostSettings nav'
    Select-NavItem $settingsNav
    Start-Sleep -Milliseconds 350
    Select-NavItem $devNav

    $freezeAfterReturn = Wait-Condition { Find-ById $mainWin 'DevToolsFreezeStatus' } 10 'DevToolsFreezeStatus after return'
    $runMatchAfterReturn = Wait-Condition { Find-ById $mainWin 'DevToolsRunMatchButton' } 8 'DevToolsRunMatchButton after return'
    if ($freezeAfterReturn.Current.Name -ne '未冻结' -or $runMatchAfterReturn.Current.IsEnabled -or $null -ne (Find-ById $mainWin 'DevToolsMatchOverlayLabel1')) {
        throw "Stale match/freeze state leaked across page leave/return"
    }
    Log-Out "STAGE leavePageClearsMatch=ok"

    # 15. Natural close with exit code 0
    $mainWin.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    if (-not $app.WaitForExit(15000)) { throw "Rug.UI.exe did not exit within 15s" }
    if ($app.ExitCode -ne 0) { throw "Rug.UI.exe exited with code $($app.ExitCode)" }
    Log-Out "STAGE close=ok exitCode=0"

    $summary = [ordered]@{
        configuration = $Configuration
        monitors = $screens
        hostDpi = $mainDpi
        target1 = $t1
        target2 = $t2
        capturedFrame = @{ width = $frameW; height = $frameH }
        knownMarker = @{ x = $markerX; y = $markerY; width = $markerW; height = $markerH }
        enclosingRoi = $enclosingActualRoi
        uiFullMatch = $uiFullHit
        uiRoiMatch = $uiRoiHit
        cliFullMatch = @{ x = $cliFullHit.x; y = $cliFullHit.y; width = $cliFullHit.width; height = $cliFullHit.height; score = $cliFullHit.score }
        cliRoiMatch = @{ x = $cliRoiHit.x; y = $cliRoiHit.y; width = $cliRoiHit.width; height = $cliRoiHit.height; score = $cliRoiHit.score }
        scoreToleranceContract = @{
            uiDisplayTolerance = $uiScoreTolerance
            uiDisplayNote = 'DevTools UI formats score with F4 (4 decimals, max rounding error 5e-5); raw float parity verified <= 1e-5 in Rug.Cli.Tests'
            fullScoreDiff = [Math]::Round($fullScoreDiff, 6)
            roiScoreDiff = [Math]::Round($roiScoreDiff, 6)
        }
        overlayAlignmentSize1 = $alignSize1
        overlayAlignmentSize2 = $alignSize2
        overlayAlignmentRoi = $alignRoi
        exportOverlayFreeExactPixels = $true
        negativeChecks = @{
            invalidThreshold = $true
            corruptTemplate = $true
            noMatch = $true
        }
        lifecycleChecks = @{
            scopeChangeCleared = $true
            thresholdChangeCleared = $true
            resumeCleared = $true
            rebindCleared = $true
            leavePageCleared = $true
            naturalCloseExitCode = 0
        }
        exportedFiles = @{
            fullPng = $fullPngPath
            templatePng = $templatePngPath
            fullWithOverlayPng = $fullWithOverlayPngPath
            roiWithOverlayPng = $roiWithOverlayPngPath
            cliFullJson = (Join-Path $EvidenceDir 'cli-match-full.json')
            cliRoiJson = (Join-Path $EvidenceDir 'cli-match-roi.json')
        }
        passed = $true
    }
    $summaryPath = Join-Path $EvidenceDir 'acceptance-summary.json'
    [IO.File]::WriteAllText($summaryPath, ($summary | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    Log-Out "RESULT=PASS configuration=$Configuration summary=$summaryPath"
} catch {
    Log-Out ("ERROR ($Configuration): " + $_.Exception.Message)
    Log-Out $_.ScriptStackTrace
    throw
} finally {
    if ($null -ne $prevPlugins) { $env:RUG_PLUGINS_ROOT = $prevPlugins } else { Remove-Item Env:RUG_PLUGINS_ROOT -ErrorAction SilentlyContinue }
    try { [IO.File]::WriteAllText($targetStopFlag, 'stop', [Text.UTF8Encoding]::new($false)) } catch {}
    foreach ($proc in @($app, $pTarget1, $pTarget2)) {
        if ($null -ne $proc -and -not $proc.HasExited) {
            try { $proc.CloseMainWindow() | Out-Null } catch {}
            if (-not $proc.WaitForExit(3000)) {
                try { $proc.Kill() } catch {}
            }
        }
    }
    try { if (Test-Path $tempRoot) { Remove-Item $tempRoot -Recurse -Force -ErrorAction SilentlyContinue } } catch {}
}
