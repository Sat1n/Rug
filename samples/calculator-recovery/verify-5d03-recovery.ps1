param(
    [string]$RunName = ''
)
$ErrorActionPreference = 'Stop'

$repo = 'F:\Cardinal\Rug\Rug'
$liveBaseDir = [System.IO.Path]::Combine($repo, 'artifacts\5d03-evidence\live')
$pubUiDir = [System.IO.Path]::Combine($repo, 'artifacts\5d03-evidence\published\Rug.UI')
$pubUiExe = [System.IO.Path]::Combine($pubUiDir, 'Rug.UI.exe')
$pubCliExe = [System.IO.Path]::Combine($repo, 'artifacts\5d03-evidence\published\Rug.Cli\rug.exe')
$srcPluginDir = [System.IO.Path]::Combine($repo, 'samples\calculator-recovery\plugin')
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class CalcRecoveryNative {
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int L, T, R, B; }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateDirectory(string lpPathName, IntPtr lpSecurityAttributes);

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

    public static void MoveSoftware(int x, int y) { SetCursorPos(x, y); }
    public static void MouseDownSoftware() { mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); }
    public static void MouseUpSoftware() { mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); }

    public static IntPtr FindCalculatorWindow() {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, lParam) => {
            if (!IsWindowVisible(hwnd)) return true;
            var cls = new System.Text.StringBuilder(128);
            GetClassName(hwnd, cls, cls.Capacity);
            if (cls.ToString() != "ApplicationFrameWindow") return true;
            var title = new System.Text.StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            string t = title.ToString();
            if (t.IndexOf("Calculator", StringComparison.OrdinalIgnoreCase) >= 0 || t.Contains("计算器")) {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@

$null = [CalcRecoveryNative]::SetThreadDpiAwarenessContext([IntPtr](-4))

# Atomically claim a fresh run directory
if ([string]::IsNullOrWhiteSpace($RunName)) {
    $RunName = "run-live-$(Get-Date -Format 'yyyyMMdd-HHmmss')-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
} elseif ($RunName -in @('.', '..') -or $RunName -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$') {
    throw "Invalid -RunName '$RunName': only a single-segment directory name is allowed."
}
$fullBase = [System.IO.Path]::GetFullPath($liveBaseDir).TrimEnd('\', '/')
$runRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($fullBase, $RunName))
if (-not [string]::Equals([System.IO.Path]::GetDirectoryName($runRoot).TrimEnd('\', '/'), $fullBase, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Resolved run path escapes base directory: $runRoot"
}
[System.IO.Directory]::CreateDirectory($fullBase) | Out-Null
if (-not [CalcRecoveryNative]::CreateDirectory($runRoot, [IntPtr]::Zero)) {
    $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
    throw "Target run directory already exists or could not be atomically claimed ($err): $runRoot"
}
Write-Output "STAGE run_root name=$RunName path=$runRoot"

$pluginsRoot = [System.IO.Path]::Combine($runRoot, 'plugins')
$pluginDir = [System.IO.Path]::Combine($pluginsRoot, 'calculator_recovery')
$tracesRoot = [System.IO.Path]::Combine($runRoot, 'traces')
$recordsRoot = [System.IO.Path]::Combine($runRoot, 'records')
$anomaliesRoot = [System.IO.Path]::Combine($runRoot, 'anomalies')
$appdataRoot = [System.IO.Path]::Combine($runRoot, 'appdata')
$framesDir = [System.IO.Path]::Combine($runRoot, 'frames')
foreach ($d in @($pluginDir, $tracesRoot, $recordsRoot, $anomaliesRoot, $appdataRoot, $framesDir)) {
    [System.IO.Directory]::CreateDirectory($d) | Out-Null
}
foreach ($f in (Get-ChildItem -Path $srcPluginDir -File)) {
    [System.IO.File]::Copy($f.FullName, [System.IO.Path]::Combine($pluginDir, $f.Name), $true)
}

# Validate plugin with published CLI
$valOut = & $pubCliExe plugin validate $pluginDir --json
$valExit = $LASTEXITCODE
[System.IO.File]::WriteAllText([System.IO.Path]::Combine($runRoot, 'plugin-validate.json'), ($valOut -join "`n") + "`n", $utf8NoBom)
$valObj = ($valOut -join "`n") | ConvertFrom-Json
if ($valExit -ne 0 -or -not $valObj.ok) { throw "Published CLI plugin validate failed: exit=$valExit" }
Write-Output "STAGE plugin_validated exit=$valExit contentVersion=$($valObj.plugin.contentVersion) runtimeVersion=$($valObj.plugin.runtimeVersion)"

function Save-WindowScreenshot([IntPtr]$Hwnd, [string]$OutPath) {
    $rect = New-Object CalcRecoveryNative+RECT
    $null = [CalcRecoveryNative]::GetWindowRect($Hwnd, [ref]$rect)
    $w = [Math]::Max(1, $rect.R - $rect.L)
    $h = [Math]::Max(1, $rect.B - $rect.T)
    $bmp = [System.Drawing.Bitmap]::new($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try { $g.CopyFromScreen($rect.L, $rect.T, 0, 0, [System.Drawing.Size]::new($w, $h)) } finally { $g.Dispose() }
        $bmp.Save($OutPath, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally { $bmp.Dispose() }
}

function Get-CalcDisplayUia([IntPtr]$Hwnd) {
    $el = [System.Windows.Automation.AutomationElement]::FromHandle($Hwnd)
    $res = $el.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'CalculatorResults'))
    if ($null -eq $res) { return '<missing>' }
    return $res.Current.Name
}

$fixtureUiaActions = 0
function Invoke-CalcButton([IntPtr]$Hwnd, [string]$AutoId) {
    $el = [System.Windows.Automation.AutomationElement]::FromHandle($Hwnd)
    $btn = $el.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutoId))
    if ($null -eq $btn) { throw "Calculator button not found: $AutoId" }
    $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $script:fixtureUiaActions++
    Start-Sleep -Milliseconds 300
}

# Launch or locate Calculator and reset to 0
$calcHwnd = [CalcRecoveryNative]::FindCalculatorWindow()
if ($calcHwnd -eq [IntPtr]::Zero) {
    Start-Process 'calc.exe' | Out-Null
    $swCalc = [Diagnostics.Stopwatch]::StartNew()
    while ($swCalc.Elapsed.TotalSeconds -lt 15 -and $calcHwnd -eq [IntPtr]::Zero) {
        Start-Sleep -Milliseconds 150
        $calcHwnd = [CalcRecoveryNative]::FindCalculatorWindow()
    }
}
if ($calcHwnd -eq [IntPtr]::Zero) { throw 'Could not find Calculator window' }

$null = [CalcRecoveryNative]::SetWindowPos($calcHwnd, [IntPtr]::Zero, 100, 120, 484, 753, 0x0040)
$null = [CalcRecoveryNative]::SetForegroundWindow($calcHwnd)
Start-Sleep -Milliseconds 300
Invoke-CalcButton $calcHwnd 'clearButton'
$calcInitUia = Get-CalcDisplayUia $calcHwnd
if ($calcInitUia -notmatch '0$') { throw "Calculator initial display is not 0: '$calcInitUia'" }

$calcPkg = Get-AppxPackage -Name 'Microsoft.WindowsCalculator' | Select-Object -First 1
$calcVer = if ($calcPkg) { $calcPkg.Version.ToString() } else { 'unknown' }
$uiVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($pubUiExe).FileVersion
$cliVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($pubCliExe).FileVersion
$calcDpi = [CalcRecoveryNative]::GetDpiForWindow($calcHwnd)
$screenW = [CalcRecoveryNative]::GetSystemMetrics(0)
$screenH = [CalcRecoveryNative]::GetSystemMetrics(1)
Write-Output "ENV calcVersion=$calcVer uiVersion=$uiVer cliVersion=$cliVer calcHwnd=$calcHwnd calcDpi=$calcDpi screen=${screenW}x${screenH} calcInitUia='$calcInitUia'"
Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '01-normal-before-0.png'))

$hostOutPath = [System.IO.Path]::Combine($runRoot, 'host.log')
$hostErrPath = [System.IO.Path]::Combine($runRoot, 'host.err.log')
$env:RUG_PLUGINS_ROOT = $pluginsRoot
$env:RUG_TRACE_ROOT = $tracesRoot
$env:RUG_CHECKPOINT_ROOT = $recordsRoot
$env:RUG_ANOMALY_ROOT = $anomaliesRoot
$env:LocalSettingsOptions__ApplicationDataFolder = $appdataRoot
$env:RUG_EXACT_BOUND_CAPTURE = '1'
${env:Logging__LogLevel__Rug.UI.Core.Services.LuaRuntime} = 'Information'

$hostProc = Start-Process -FilePath $pubUiExe -WorkingDirectory $pubUiDir -RedirectStandardOutput $hostOutPath -RedirectStandardError $hostErrPath -PassThru

function Get-MainUiWindow([int]$procId) {
    $cond = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $procId),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ClassNameProperty, 'WinUIDesktopWin32WindowClass')
    )
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 20) {
        $w = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
        if ($null -ne $w) { return $w }
        Start-Sleep -Milliseconds 50
    }
    throw "Unable to locate Rug.UI WinUIDesktopWin32WindowClass for PID $procId"
}

function Find-UiByName([int]$procId, [string]$name) {
    $roots = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $procId))
    foreach ($root in $roots) {
        $found = $root.FindFirst([System.Windows.Automation.TreeScope]::Subtree,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $name))
        if ($null -ne $found) { return $found }
    }
    return $null
}

function Await-UiByName([int]$procId, [string]$name, [double]$timeoutSec = 15) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        $e = Find-UiByName $procId $name
        if ($null -ne $e) { return $e }
        Start-Sleep -Milliseconds 50
    }
    throw "Timed out waiting for UI element: $name"
}

function Await-UiEnabled([int]$procId, [string]$name, [double]$timeoutSec = 15) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        $e = Find-UiByName $procId $name
        if ($null -ne $e -and $e.Current.IsEnabled) { return $e }
        Start-Sleep -Milliseconds 60
    }
    throw "Timed out waiting for enabled UI element: $name"
}

function Invoke-Ui($el, [string]$label) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not $el.Current.IsEnabled -and $sw.Elapsed.TotalSeconds -lt 8) { Start-Sleep -Milliseconds 30 }
    if (-not $el.Current.IsEnabled) { throw "UI element remained disabled: $label" }
    $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Read-SharedLines([string]$path) {
    if (-not [System.IO.File]::Exists($path)) { return @() }
    $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    try {
        $sr = [System.IO.StreamReader]::new($fs, [System.Text.Encoding]::UTF8)
        try {
            $text = $sr.ReadToEnd()
            if ([string]::IsNullOrEmpty($text)) { return @() }
            return $text -split "`r?`n"
        } finally { $sr.Dispose() }
    } finally { $fs.Dispose() }
}

function Await-HostLog([string]$pattern, [int]$skipCount, [double]$timeoutSec = 25) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        $arr = Read-SharedLines $hostOutPath
        for ($i = $skipCount; $i -lt $arr.Length; $i++) {
            if ($arr[$i] -match $pattern) { return $arr[$i] }
        }
        Start-Sleep -Milliseconds 80
    }
    throw "Timed out waiting for host log matching '$pattern'"
}

$hostExitCode = -1
$mainHwnd = [IntPtr]::Zero

try {
    $mainEl = Get-MainUiWindow $hostProc.Id
    $mainHwnd = [IntPtr]$mainEl.Current.NativeWindowHandle
    $null = [CalcRecoveryNative]::SetWindowPos($mainHwnd, [IntPtr]::Zero, 660, 120, 0, 0, 0x0041)
    Start-Sleep -Milliseconds 300
    Write-Output "STAGE main_window hwnd=$mainHwnd"

    $null = Await-UiByName $hostProc.Id '监控中 · Windows Calculator recovery loop' 20
    Write-Output 'STAGE plugin_ready'

    # Bind Calculator via DevTools crosshair
    (Await-UiByName $hostProc.Id '开发工具').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $crosshair = Await-UiByName $hostProc.Id 'Window crosshair'
    $null = [CalcRecoveryNative]::SetForegroundWindow($mainHwnd)
    $scrollPat = $null
    if ($crosshair.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$scrollPat)) {
        $scrollPat.ScrollIntoView()
    }
    $chRect = $crosshair.Current.BoundingRectangle
    $swRect = [Diagnostics.Stopwatch]::StartNew()
    while (([double]::IsNaN($chRect.X) -or [double]::IsInfinity($chRect.X) -or $chRect.Width -le 0 -or $chRect.Height -le 0) -and $swRect.Elapsed.TotalSeconds -lt 8) {
        Start-Sleep -Milliseconds 60
        $crosshair = Await-UiByName $hostProc.Id 'Window crosshair'
        $chRect = $crosshair.Current.BoundingRectangle
    }
    Start-Sleep -Milliseconds 150
    [CalcRecoveryNative]::MoveSoftware([int]($chRect.X + $chRect.Width / 2), [int]($chRect.Y + $chRect.Height / 2))
    [CalcRecoveryNative]::MouseDownSoftware()
    Start-Sleep -Milliseconds 120
    $cRect = New-Object CalcRecoveryNative+RECT
    $null = [CalcRecoveryNative]::GetWindowRect($calcHwnd, [ref]$cRect)
    [CalcRecoveryNative]::MoveSoftware($cRect.L + 120, $cRect.T + 140)
    Start-Sleep -Milliseconds 120
    [CalcRecoveryNative]::MouseUpSoftware()
    $null = Await-UiByName $hostProc.Id '已绑定，见上方窗口信息卡片' 15
    Write-Output "STAGE target_bound hwnd=0x$($calcHwnd.ToString('X'))"

    (Await-UiByName $hostProc.Id 'Windows Calculator recovery loop').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()

    # =========================================================================
    # Phase 1: Normal path (0 -> 7)
    # =========================================================================
    $p1Start = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Start bound task') 'Start bound task (Phase 1 normal)'
    Invoke-Ui (Await-UiByName $hostProc.Id 'Allow permissions') 'Allow permissions (Phase 1)'
    $p1Done = Await-HostLog '\[calculator-recovery\] (CONFIRMED|UNCONFIRMED|REQUEST_RECOVERY|INPUT_RESULT status=rejected)' $p1Start 25
    Write-Output "STAGE phase1_normal_result line=$p1Done"
    if ($p1Done -notmatch 'CONFIRMED display=7') { throw "Phase 1 normal path failed: $p1Done" }
    Start-Sleep -Milliseconds 250
    Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '02-normal-after-7.png'))
    $p1Calc = Get-CalcDisplayUia $calcHwnd
    if ($p1Calc -notmatch '7$') { throw "Phase 1 Calculator expected 7, got '$p1Calc'" }

    $null = [CalcRecoveryNative]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 150
    $p1StopStart = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Stop instance') 'Stop instance (Phase 1)'
    $null = Await-UiByName $hostProc.Id '无运行实例' 15
    $null = Await-HostLog '\[calculator-recovery\] stopped stop_count=1' $p1StopStart 10
    Write-Output "STAGE phase1_normal_pass calcUia='$p1Calc'"

    # =========================================================================
    # Phase 2: Recovery path (70 -> AwaitingHuman -> bad verify fails -> clear 0 + ReturnControl only -> Verify recovery -> 0 -> 7)
    # =========================================================================
    Invoke-CalcButton $calcHwnd 'num0Button' # 7 -> 70 (fixture UIA setup)
    $p2Before = Get-CalcDisplayUia $calcHwnd
    if ($p2Before -notmatch '70$') { throw "Phase 2 setup expected 70, got '$p2Before'" }
    Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '03-recovery-before-70.png'))

    $null = [CalcRecoveryNative]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 150
    $p2Start = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Start bound task') 'Start bound task (Phase 2 recovery)'
    Start-Sleep -Milliseconds 350
    $allowP2 = Find-UiByName $hostProc.Id 'Allow permissions'
    if ($null -ne $allowP2) { Invoke-Ui $allowP2 'Allow permissions (Phase 2)' }

    $null = Await-HostLog '\[calculator-recovery\] REQUEST_RECOVERY scenario=calculator-display-not-zero' $p2Start 15
    $verifyBtn = Await-UiEnabled $hostProc.Id 'Verify recovery' 15
    Start-Sleep -Milliseconds 300
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '04-recovery-awaiting-human.png'))
    $p2WaitCalc = Get-CalcDisplayUia $calcHwnd
    Write-Output "STAGE phase2_awaiting_human calcUia='$p2WaitCalc'"

    # Sub-check 2a: Force verify while still 70 -> must fail and remain AwaitingHuman with 0 clicks
    $retBtn = Find-UiByName $hostProc.Id 'Return control'
    if ($null -ne $retBtn -and $retBtn.Current.IsEnabled) { Invoke-Ui $retBtn 'Return control (2a)' }
    Start-Sleep -Milliseconds 150
    Invoke-Ui (Await-UiEnabled $hostProc.Id 'Verify recovery' 10) 'Verify recovery while 70 (2a)'
    Start-Sleep -Milliseconds 900
    $p2aLines = (Read-SharedLines $hostOutPath)[$p2Start..999999] | Where-Object { $_ }
    $p2aResumed = @($p2aLines | Where-Object { $_ -match 'RECOVERY_RETURNED' }).Count
    $p2aClicks = @($p2aLines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    $p2aCalc = Get-CalcDisplayUia $calcHwnd
    $null = Await-UiEnabled $hostProc.Id 'Verify recovery' 10
    if ($p2aResumed -ne 0 -or $p2aClicks -ne 0 -or $p2aCalc -notmatch '70$') {
        throw "Phase 2a bad-verify failed: resumed=$p2aResumed clicks=$p2aClicks calc='$p2aCalc'"
    }
    Write-Output "STAGE phase2a_bad_verify_rejected calcUia='$p2aCalc' resumed=$p2aResumed clicks=$p2aClicks"

    # Sub-check 2b: Clear Calculator to 0, ONLY Return control (no Verify) -> must NOT resume
    Invoke-CalcButton $calcHwnd 'clearButton' # 70 -> 0 (fixture repair)
    $p2bCalc = Get-CalcDisplayUia $calcHwnd
    if ($p2bCalc -notmatch '0$') { throw "Phase 2b repair expected 0, got '$p2bCalc'" }
    Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '05-recovery-repaired-0.png'))
    $null = [CalcRecoveryNative]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 150
    $retBtn2 = Find-UiByName $hostProc.Id 'Return control'
    if ($null -ne $retBtn2 -and $retBtn2.Current.IsEnabled) { Invoke-Ui $retBtn2 'Return control (2b)' }
    Start-Sleep -Milliseconds 700
    $p2bLines = (Read-SharedLines $hostOutPath)[$p2Start..999999] | Where-Object { $_ }
    $p2bResumed = @($p2bLines | Where-Object { $_ -match 'RECOVERY_RETURNED' }).Count
    $p2bClicks = @($p2bLines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    if ($p2bResumed -ne 0 -or $p2bClicks -ne 0) {
        throw "Phase 2b return-control-only unexpectedly resumed: resumed=$p2bResumed clicks=$p2bClicks"
    }
    Write-Output "STAGE phase2b_return_only_still_waiting calcUia='$p2bCalc' resumed=$p2bResumed clicks=$p2bClicks"

    # Sub-check 2c: Explicit Verify recovery -> host matches immutable display_0.png -> SAME coroutine resumes -> 0 -> 7
    Invoke-Ui (Await-UiEnabled $hostProc.Id 'Verify recovery' 10) 'Verify recovery after clear to 0 (2c)'
    $p2Ret = Await-HostLog '\[calculator-recovery\] RECOVERY_RETURNED status=resolved' $p2Start 20
    $p2Done = Await-HostLog '\[calculator-recovery\] CONFIRMED display=7' $p2Start 25
    Start-Sleep -Milliseconds 250
    Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '06-recovery-after-7.png'))
    $p2AfterCalc = Get-CalcDisplayUia $calcHwnd
    if ($p2AfterCalc -notmatch '7$') { throw "Phase 2c expected Display is 7, got '$p2AfterCalc'" }
    Write-Output "STAGE phase2c_recovery_resumed ret='$p2Ret' done='$p2Done' calcUia='$p2AfterCalc'"

    $null = [CalcRecoveryNative]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 150
    $p2StopStart = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Stop instance') 'Stop instance (Phase 2)'
    $null = Await-UiByName $hostProc.Id '无运行实例' 15
    $null = Await-HostLog '\[calculator-recovery\] stopped stop_count=1' $p2StopStart 10
    Write-Output 'STAGE phase2_recovery_stopped'

    # =========================================================================
    # Phase 3: Stop while AwaitingHuman (70 -> AwaitingHuman -> Stop, 0 plugin clicks)
    # =========================================================================
    Invoke-CalcButton $calcHwnd 'num0Button' # 7 -> 70 (fixture UIA setup)
    $p3Before = Get-CalcDisplayUia $calcHwnd
    if ($p3Before -notmatch '70$') { throw "Phase 3 setup expected 70, got '$p3Before'" }

    $null = [CalcRecoveryNative]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 150
    $p3Start = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Start bound task') 'Start bound task (Phase 3 stop-while-waiting)'
    Start-Sleep -Milliseconds 350
    $allowP3 = Find-UiByName $hostProc.Id 'Allow permissions'
    if ($null -ne $allowP3) { Invoke-Ui $allowP3 'Allow permissions (Phase 3)' }

    $null = Await-HostLog '\[calculator-recovery\] REQUEST_RECOVERY scenario=calculator-display-not-zero' $p3Start 15
    $null = Await-UiEnabled $hostProc.Id 'Verify recovery' 15
    $p3StopStart = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Stop instance') 'Stop instance (Phase 3)'
    $null = Await-UiByName $hostProc.Id '无运行实例' 15
    $null = Await-HostLog '\[calculator-recovery\] stopped stop_count=1' $p3StopStart 10
    $p3Calc = Get-CalcDisplayUia $calcHwnd
    $p3Lines = (Read-SharedLines $hostOutPath)[$p3Start..999999] | Where-Object { $_ }
    $p3Clicks = @($p3Lines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    if ($p3Clicks -ne 0 -or $p3Calc -notmatch '70$') {
        throw "Phase 3 stop-while-waiting failed: clicks=$p3Clicks calc='$p3Calc'"
    }
    Write-Output "STAGE phase3_stop_while_waiting_pass calcUia='$p3Calc' clicks=$p3Clicks"
} finally {
    if (-not $hostProc.HasExited) {
        if ($null -ne $mainHwnd -and $mainHwnd -ne [IntPtr]::Zero) {
            [CalcRecoveryNative]::PostMessage($mainHwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
        } else {
            $hostProc.CloseMainWindow() | Out-Null
        }
        if (-not $hostProc.WaitForExit(15000)) {
            try { $hostProc.Kill($true) } catch {}
            $hostProc.WaitForExit(5000) | Out-Null
        }
    }
    $hostExitCode = $hostProc.ExitCode
    $hostProc.Dispose()
    Write-Output "STAGE host_exit code=$hostExitCode fixtureUiaActions=$fixtureUiaActions"
}

# Inspect incident archives
$incidentJsons = @(Get-ChildItem -Path $anomaliesRoot -File -Filter '*.json' -ErrorAction SilentlyContinue | Sort-Object Name)
$incidentPngs = @(Get-ChildItem -Path $anomaliesRoot -File -Filter '*.png' -ErrorAction SilentlyContinue | Sort-Object Name)
Write-Output ("STAGE incidents jsonCount=" + $incidentJsons.Count + " pngCount=" + $incidentPngs.Count)
if ($incidentJsons.Count -lt 2 -or $incidentPngs.Count -lt 2) {
    throw "Expected at least 2 archived incident JSONs & PNGs (Phase 2 & Phase 3)"
}
foreach ($ij in $incidentJsons) {
    $ijObj = [System.IO.File]::ReadAllText($ij.FullName, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    Write-Output ("INCIDENT file=$($ij.Name) incidentId=$($ijObj.IncidentId) reason=$($ijObj.Reason) status=$($ijObj.Recovery.Status) error=$($ijObj.Recovery.Error)")
}

# Inspect all traces with published Release x64 rug.exe and verify per-instance operationId pairing
$hostLines = [System.IO.File]::ReadAllLines($hostOutPath, [System.Text.Encoding]::UTF8)
$starts = @()
foreach ($line in $hostLines) {
    if ($line -match 'PluginId = calculator_recovery, InstanceId = ([0-9a-fA-F\-]{36}), RunGeneration = (\d+), .* type=Start result=Success') {
        $starts += [pscustomobject]@{ InstanceId = $Matches[1].ToLowerInvariant(); RunGeneration = [int]$Matches[2] }
    }
}
if ($starts.Count -ne 3) { throw "Expected 3 started calculator_recovery runs, found $($starts.Count)" }

$traceFiles = @(Get-ChildItem -Path $tracesRoot -File -Filter 'rugtrace-*.events' -ErrorAction SilentlyContinue | Sort-Object Name)
Write-Output ("STAGE trace_files count=" + $traceFiles.Count)
$byInst = @{}
$totalClicks = 0
foreach ($tf in $traceFiles) {
    if ($tf.Name -match '^rugtrace-([0-9a-f]{32})-([0-9a-f]{32})\.events$') {
        $sid = [guid]::Parse($Matches[1]).ToString()
        $tid = [guid]::Parse($Matches[2]).ToString()
        $inspectOut = & $pubCliExe trace inspect --root $tracesRoot --session $sid --trace $tid --limit 256 --json
        $inspectExit = $LASTEXITCODE
        $outFile = [System.IO.Path]::Combine($runRoot, "trace-inspect-$tid.json")
        [System.IO.File]::WriteAllText($outFile, ($inspectOut -join "`n") + "`n", $utf8NoBom)
        $parsed = ($inspectOut -join "`n") | ConvertFrom-Json
        if ($inspectExit -ne 0 -or -not $parsed.ok -or $parsed.readStatus -ne 'Valid' -or $parsed.page.hasMore -ne $false) {
            throw "Trace $tid failed integrity/pagination check: exit=$inspectExit readStatus=$($parsed.readStatus) hasMore=$($parsed.page.hasMore)"
        }
        $evs = @($parsed.events)
        $dispatches = @($evs | Where-Object { ($_.operation -eq 'Click' -or $_.operation -eq 'ClickObserved') -and $_.kind -eq 'Dispatch' })
        $pairedOk = 0
        if ($dispatches.Count -eq 1 -and $dispatches[0].operation -eq 'ClickObserved' -and $dispatches[0].operationId) {
            $d = $dispatches[0]
            $pairedOk = @($evs | Where-Object {
                $_.operation -eq 'ClickObserved' -and $_.kind -eq 'CallerReturned' -and
                [string]::Equals([string]$_.operationId, [string]$d.operationId, [System.StringComparison]::OrdinalIgnoreCase) -and
                [long]$_.sequence -gt [long]$d.sequence -and $_.validationState -eq 'Present' -and $_.status -eq 'Success'
            }).Count
        }
        $runMeta = if ($parsed.summary) { $parsed.summary.run } else { $null }
        $instId = if ($runMeta -and $runMeta.instanceId) { ([string]$runMeta.instanceId).ToLowerInvariant() } else { 'none' }
        $runGen = if ($runMeta -and $null -ne $runMeta.runGeneration) { [int]$runMeta.runGeneration } else { -1 }
        $totalClicks += $dispatches.Count
        if ($instId -ne 'none') {
            $byInst[$instId] = [pscustomobject]@{ TraceId = $tid; RunGen = $runGen; Clicks = $dispatches.Count; PairedOk = $pairedOk; Events = $evs.Count }
        }
        $ops = @($evs | Where-Object { $_.operation } | Select-Object -ExpandProperty operation -Unique) -join ','
        Write-Output "TRACE_INSPECT session=$sid trace=$tid instanceId=$instId runGen=$runGen exit=$inspectExit readStatus=$($parsed.readStatus) hasMore=$($parsed.page.hasMore) events=$($parsed.page.returned) clicks=$($dispatches.Count) pairedObs=$pairedOk ops=[$ops]"
    }
}

$r1 = $byInst[$starts[0].InstanceId]
$r2 = $byInst[$starts[1].InstanceId]
$r3 = $byInst[$starts[2].InstanceId]
if ($null -eq $r1 -or $r1.Clicks -ne 1 -or $r1.PairedOk -ne 1) { throw "Phase 1 trace verification failed" }
if ($null -eq $r2 -or $r2.Clicks -ne 1 -or $r2.PairedOk -ne 1) { throw "Phase 2 trace verification failed" }
if ($null -eq $r3 -or $r3.Clicks -ne 0) { throw "Phase 3 trace verification failed" }
if ($hostExitCode -ne 0 -or $totalClicks -ne 2) { throw "Summary check failed: hostExit=$hostExitCode totalClicks=$totalClicks" }
Write-Output "SUMMARY hostExit=$hostExitCode pluginBusinessClicks=$totalClicks fixtureUiaActions=$fixtureUiaActions r1=$($starts[0].InstanceId)/gen=$($r1.RunGen) r2=$($starts[1].InstanceId)/gen=$($r2.RunGen) r3=$($starts[2].InstanceId)/gen=$($r3.RunGen)"
Write-Output '5D-03 LIVE ACCEPTANCE PASS'
