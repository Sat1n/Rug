param(
    [string]$RunName = 'run-live-1'
)
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class CalcHotReloadNative {
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int L, T, R, B; }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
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

$null = [CalcHotReloadNative]::SetThreadDpiAwarenessContext([IntPtr](-4))

$repo = 'F:\Cardinal\Rug\Rug'
$pubUiDir = [System.IO.Path]::Combine($repo, 'artifacts\5d01-evidence\published\Rug.UI')
$pubUiExe = [System.IO.Path]::Combine($pubUiDir, 'Rug.UI.exe')
$pubCliExe = [System.IO.Path]::Combine($repo, 'artifacts\5d01-evidence\published\Rug.Cli\rug.exe')
$srcPluginDir = [System.IO.Path]::Combine($repo, 'samples\calculator-minimal\plugin')

$runRoot = [System.IO.Path]::Combine($repo, "artifacts\5d02-evidence\live\$RunName")
if ([System.IO.Directory]::Exists($runRoot)) {
    [System.IO.Directory]::Delete($runRoot, $true)
}
$pluginsRoot = [System.IO.Path]::Combine($runRoot, 'plugins')
$pluginDir = [System.IO.Path]::Combine($pluginsRoot, 'calculator_minimal')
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

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

function Invoke-CliValidate([string]$outName) {
    $outPath = [System.IO.Path]::Combine($runRoot, $outName)
    $raw = & $pubCliExe plugin validate $pluginDir --json
    $code = $LASTEXITCODE
    $text = ($raw -join "`n") + "`n"
    [System.IO.File]::WriteAllText($outPath, $text, $utf8NoBom)
    $obj = $text | ConvertFrom-Json
    return [pscustomobject]@{ ExitCode = $code; Obj = $obj; Path = $outPath }
}

function Save-WindowScreenshot([IntPtr]$Hwnd, [string]$OutPath) {
    $rect = New-Object CalcHotReloadNative+RECT
    $null = [CalcHotReloadNative]::GetWindowRect($Hwnd, [ref]$rect)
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

# Validate initial v1 plugin
$valV1 = Invoke-CliValidate 'validate-v1-initial.json'
if ($valV1.ExitCode -ne 0 -or -not $valV1.Obj.ok) {
    throw "Initial plugin validate failed: exit=$($valV1.ExitCode)"
}
Write-Output ("VALIDATE_V1 exit=$($valV1.ExitCode) ok=$($valV1.Obj.ok) contentVersion=$($valV1.Obj.plugin.contentVersion) runtimeVersion=$($valV1.Obj.plugin.runtimeVersion)")

# Launch or locate Calculator and reset to 0
$calcHwnd = [CalcHotReloadNative]::FindCalculatorWindow()
if ($calcHwnd -eq [IntPtr]::Zero) {
    Start-Process 'calc.exe' | Out-Null
    $swCalc = [Diagnostics.Stopwatch]::StartNew()
    while ($swCalc.Elapsed.TotalSeconds -lt 15 -and $calcHwnd -eq [IntPtr]::Zero) {
        Start-Sleep -Milliseconds 150
        $calcHwnd = [CalcHotReloadNative]::FindCalculatorWindow()
    }
}
if ($calcHwnd -eq [IntPtr]::Zero) { throw 'Could not find Calculator window' }

$null = [CalcHotReloadNative]::SetWindowPos($calcHwnd, [IntPtr]::Zero, 100, 120, 484, 753, 0x0040)
$null = [CalcHotReloadNative]::SetForegroundWindow($calcHwnd)
Start-Sleep -Milliseconds 300

$calcEl = [System.Windows.Automation.AutomationElement]::FromHandle($calcHwnd)
$clearBtn = $calcEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
    [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'clearButton'))
if ($null -ne $clearBtn) {
    $clearBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 250
}
$calcInitUia = Get-CalcDisplayUia $calcHwnd
if ($calcInitUia -notmatch '0$') { throw "Calculator initial display is not 0: '$calcInitUia'" }

$calcPkg = Get-AppxPackage -Name 'Microsoft.WindowsCalculator' | Select-Object -First 1
$calcVer = if ($calcPkg) { $calcPkg.Version.ToString() } else { 'unknown' }
$uiVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($pubUiExe).FileVersion
$cliVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($pubCliExe).FileVersion
$calcDpi = [CalcHotReloadNative]::GetDpiForWindow($calcHwnd)
$screenW = [CalcHotReloadNative]::GetSystemMetrics(0)
$screenH = [CalcHotReloadNative]::GetSystemMetrics(1)
Write-Output "ENV calcVersion=$calcVer uiVersion=$uiVer cliVersion=$cliVer calcHwnd=$calcHwnd calcDpi=$calcDpi screen=${screenW}x${screenH} calcInitUia='$calcInitUia'"
Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '01-initial-0.png'))

# Launch official Release x64 WinUI host in isolated roots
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

function Find-UiByAutoId([int]$procId, [string]$autoId) {
    $roots = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $procId))
    foreach ($root in $roots) {
        $found = $root.FindFirst([System.Windows.Automation.TreeScope]::Subtree,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $autoId))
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
    throw "Timed out waiting for UI element by Name: $name"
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

$originalLuaText = [System.IO.File]::ReadAllText([System.IO.Path]::Combine($pluginDir, 'main.lua'), [System.Text.Encoding]::UTF8)
$hostExitCode = -1
$mainHwnd = [IntPtr]::Zero

try {
    $mainEl = Get-MainUiWindow $hostProc.Id
    $mainHwnd = [IntPtr]$mainEl.Current.NativeWindowHandle
    Start-Sleep -Milliseconds 300
    Write-Output "STAGE main_window hwnd=$mainHwnd"

    $null = Await-UiByName $hostProc.Id '监控中 · Windows Calculator minimal loop' 20
    Write-Output 'STAGE plugin_ready'

    # Bind Calculator via DevTools crosshair
    (Await-UiByName $hostProc.Id '开发工具').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $crosshair = Await-UiByName $hostProc.Id 'Window crosshair'
    $null = [CalcHotReloadNative]::SetForegroundWindow($mainHwnd)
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
    if ([double]::IsNaN($chRect.X) -or [double]::IsInfinity($chRect.X) -or $chRect.Width -le 0 -or $chRect.Height -le 0) {
        throw "Window crosshair BoundingRectangle remained invalid: $chRect"
    }
    Start-Sleep -Milliseconds 150
    [CalcHotReloadNative]::MoveSoftware([int]($chRect.X + $chRect.Width / 2), [int]($chRect.Y + $chRect.Height / 2))
    [CalcHotReloadNative]::MouseDownSoftware()
    Start-Sleep -Milliseconds 120
    $cRect = New-Object CalcHotReloadNative+RECT
    $null = [CalcHotReloadNative]::GetWindowRect($calcHwnd, [ref]$cRect)
    [CalcHotReloadNative]::MoveSoftware($cRect.L + 120, $cRect.T + 140)
    Start-Sleep -Milliseconds 120
    [CalcHotReloadNative]::MouseUpSoftware()
    $null = Await-UiByName $hostProc.Id '已绑定，见上方窗口信息卡片' 15
    Write-Output "STAGE target_bound hwnd=0x$($calcHwnd.ToString('X'))"

    # Baseline: start original instance -> 0 -> 7 and KEEP RUNNING
    (Await-UiByName $hostProc.Id 'Windows Calculator minimal loop').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $baseLogStart = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Start bound task') 'Start bound task (v1 baseline)'
    Invoke-Ui (Await-UiByName $hostProc.Id 'Allow permissions') 'Allow permissions (v1 baseline)'
    Write-Output 'STAGE baseline_started'

    $baseDone = Await-HostLog '\[calculator-minimal\] (CONFIRMED|UNCONFIRMED|REJECT|INPUT_RESULT status=rejected)' $baseLogStart 25
    Write-Output "STAGE baseline_result line=$baseDone"
    if ($baseDone -notmatch 'CONFIRMED display=7') { throw "Baseline did not confirm 0->7: $baseDone" }
    Start-Sleep -Milliseconds 300
    Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '02-baseline-calc-7.png'))
    $calcBaseUia = Get-CalcDisplayUia $calcHwnd
    if ($calcBaseUia -notmatch '7$') { throw "Baseline Calculator UIA expected 7, got '$calcBaseUia'" }

    # Capture original instance identity from host log & UIA
    $baseLines = Read-SharedLines $hostOutPath
    $v1IdentityLine = $baseLines | Where-Object { $_ -match 'InstanceId = ([0-9a-f\-]+), RunGeneration = (\d+)' } | Select-Object -Last 1
    if ($null -eq $v1IdentityLine -or $v1IdentityLine -notmatch 'InstanceId = ([0-9a-f\-]+), RunGeneration = (\d+)') {
        throw 'Could not extract v1 InstanceId/RunGeneration from host log'
    }
    $v1InstanceId = $Matches[1]
    $v1RunGen = [int]$Matches[2]
    $v1Lifecycle = (Find-UiByAutoId $hostProc.Id 'LifecycleStatus').Current.Name
    Write-Output "STAGE baseline_running v1InstanceId=$v1InstanceId v1RunGen=$v1RunGen lifecycle='$v1Lifecycle' calcUia='$calcBaseUia'"

    # Bring WinUI to foreground so screenshots show WinUI clearly during hot-reload scenarios
    $null = [CalcHotReloadNative]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 200

    # =========================================================================
    # Scenario 1: Modify ONLY ui.json -> new text visible, same instanceId/runGen, calc=7, 0 new clicks
    # =========================================================================
    $s1LogStart = @(Read-SharedLines $hostOutPath).Count
    $uiV2Title = 'Windows Calculator minimal loop [UI-v2-5D02]'
    $uiV2Json = '{"type":"Page","id":"calculator_minimal","children":[{"type":"InfoBanner","id":"contract","title":"Windows Calculator minimal loop [UI-v2-5D02]","message":"UI-only hot reload verified for 5D-02 while original instance stays running."}]}'
    [System.IO.File]::WriteAllText([System.IO.Path]::Combine($pluginDir, 'ui.json'), $uiV2Json, $utf8NoBom)
    $valUiV2 = Invoke-CliValidate 'validate-s1-ui-v2.json'
    Write-Output "SCENARIO1_VALIDATE exit=$($valUiV2.ExitCode) ok=$($valUiV2.Obj.ok) contentVersion=$($valUiV2.Obj.plugin.contentVersion) runtimeVersion=$($valUiV2.Obj.plugin.runtimeVersion)"
    if ($valUiV2.ExitCode -ne 0 -or $valUiV2.Obj.plugin.runtimeVersion -ne $valV1.Obj.plugin.runtimeVersion -or $valUiV2.Obj.plugin.contentVersion -eq $valV1.Obj.plugin.contentVersion) {
        throw 'Scenario 1 expected contentVersion changed and runtimeVersion unchanged'
    }
    $null = Await-UiByName $hostProc.Id $uiV2Title 10
    Start-Sleep -Milliseconds 300
    $s1Lifecycle = (Find-UiByAutoId $hostProc.Id 'LifecycleStatus').Current.Name
    $s1StopBtn = Await-UiByName $hostProc.Id 'Stop instance' 5
    $s1CalcUia = Get-CalcDisplayUia $calcHwnd
    $s1NewLines = (Read-SharedLines $hostOutPath)[$s1LogStart..999999] | Where-Object { $_ }
    $s1Stopped = @($s1NewLines | Where-Object { $_ -match '\[calculator-minimal\] stopped' }).Count
    $s1Clicks = @($s1NewLines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '03-s1-host-ui-only.png'))
    if (-not $s1StopBtn.Current.IsEnabled -or $s1Stopped -gt 0 -or $s1Clicks -gt 0 -or $s1CalcUia -notmatch '7$') {
        throw "Scenario 1 invariant failed: stopEnabled=$($s1StopBtn.Current.IsEnabled) stopped=$s1Stopped clicks=$s1Clicks calc='$s1CalcUia'"
    }
    Write-Output "STAGE scenario1_ui_only_pass title='$uiV2Title' lifecycle='$s1Lifecycle' calcUia='$s1CalcUia' newClicks=$s1Clicks"

    # =========================================================================
    # Scenario 2: Save syntax-broken main.lua -> CLI locatable error, host error banner, old UI & instance alive, 0 new clicks
    # =========================================================================
    $s2LogStart = @(Read-SharedLines $hostOutPath).Count
    $brokenLua = $originalLuaText + "`n-- 5D-02 intentional syntax error`nfunction broken_syntax_5d02( end`n"
    [System.IO.File]::WriteAllText([System.IO.Path]::Combine($pluginDir, 'main.lua'), $brokenLua, $utf8NoBom)
    $valBroken = Invoke-CliValidate 'validate-s2-syntax-error.json'
    $diagCount = @($valBroken.Obj.diagnostics).Count
    $firstDiag = if ($diagCount -gt 0) { "$($valBroken.Obj.diagnostics[0].code):$($valBroken.Obj.diagnostics[0].message)" } else { 'none' }
    Write-Output "SCENARIO2_VALIDATE exit=$($valBroken.ExitCode) ok=$($valBroken.Obj.ok) diagnostics=$diagCount first='$firstDiag'"
    if ($valBroken.ExitCode -eq 0 -or $valBroken.Obj.ok -or $diagCount -eq 0) {
        throw "Scenario 2 expected CLI validate failure with diagnostics"
    }
    $null = Await-UiByName $hostProc.Id '热重载失败' 10
    Start-Sleep -Milliseconds 300
    $s2OldUi = Find-UiByName $hostProc.Id $uiV2Title
    $s2StopBtn = Await-UiByName $hostProc.Id 'Stop instance' 5
    $s2CalcUia = Get-CalcDisplayUia $calcHwnd
    $s2NewLines = (Read-SharedLines $hostOutPath)[$s2LogStart..999999] | Where-Object { $_ }
    $s2Stopped = @($s2NewLines | Where-Object { $_ -match '\[calculator-minimal\] stopped' }).Count
    $s2Clicks = @($s2NewLines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '04-s2-host-syntax-error.png'))
    if ($null -eq $s2OldUi -or -not $s2StopBtn.Current.IsEnabled -or $s2Stopped -gt 0 -or $s2Clicks -gt 0 -or $s2CalcUia -notmatch '7$') {
        throw "Scenario 2 invariant failed: oldUi=$($null -ne $s2OldUi) stopEnabled=$($s2StopBtn.Current.IsEnabled) stopped=$s2Stopped clicks=$s2Clicks calc='$s2CalcUia'"
    }
    Write-Output "STAGE scenario2_syntax_error_pass banner='热重载失败' oldUiPreserved=true calcUia='$s2CalcUia' newClicks=$s2Clicks"

    # =========================================================================
    # Scenario 3: Fix Lua & save distinguishable v2 -> shows 更新待应用, old instance still running, v2 marker NOT logged, 0 new clicks
    # =========================================================================
    $s3LogStart = @(Read-SharedLines $hostOutPath).Count
    $v2Lua = $originalLuaText.Replace(
        "function on_init()`n",
        "function on_init()`n  rug.log('[calculator-minimal] ON_INIT_MARKER version=v2-5d02')`n"
    )
    if ($v2Lua -eq $originalLuaText) {
        $v2Lua = $originalLuaText.Replace(
            "function on_init()`r`n",
            "function on_init()`r`n  rug.log('[calculator-minimal] ON_INIT_MARKER version=v2-5d02')`r`n"
        )
    }
    if ($v2Lua -notmatch 'ON_INIT_MARKER version=v2-5d02') { throw 'Failed to inject v2 ON_INIT_MARKER into main.lua' }
    [System.IO.File]::WriteAllText([System.IO.Path]::Combine($pluginDir, 'main.lua'), $v2Lua, $utf8NoBom)
    $valV2Pending = Invoke-CliValidate 'validate-s3-v2-pending.json'
    Write-Output "SCENARIO3_VALIDATE exit=$($valV2Pending.ExitCode) ok=$($valV2Pending.Obj.ok) contentVersion=$($valV2Pending.Obj.plugin.contentVersion) runtimeVersion=$($valV2Pending.Obj.plugin.runtimeVersion)"
    if ($valV2Pending.ExitCode -ne 0 -or -not $valV2Pending.Obj.ok -or $valV2Pending.Obj.plugin.runtimeVersion -eq $valV1.Obj.plugin.runtimeVersion) {
        throw 'Scenario 3 expected valid v2 with new runtimeVersion'
    }
    $null = Await-UiByName $hostProc.Id '更新待应用' 10
    Start-Sleep -Milliseconds 600
    $s3StopBtn = Await-UiByName $hostProc.Id 'Stop instance' 5
    $s3CalcUia = Get-CalcDisplayUia $calcHwnd
    $s3AllLines = Read-SharedLines $hostOutPath
    $s3V2MarkerCount = @($s3AllLines | Where-Object { $_ -match 'ON_INIT_MARKER version=v2-5d02' }).Count
    $s3NewLines = $s3AllLines[$s3LogStart..999999] | Where-Object { $_ }
    $s3Stopped = @($s3NewLines | Where-Object { $_ -match '\[calculator-minimal\] stopped' }).Count
    $s3Clicks = @($s3NewLines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '05-s3-host-runtime-pending.png'))
    if (-not $s3StopBtn.Current.IsEnabled -or $s3Stopped -gt 0 -or $s3V2MarkerCount -gt 0 -or $s3Clicks -gt 0 -or $s3CalcUia -notmatch '7$') {
        throw "Scenario 3 invariant failed: stopEnabled=$($s3StopBtn.Current.IsEnabled) stopped=$s3Stopped v2Markers=$s3V2MarkerCount clicks=$s3Clicks calc='$s3CalcUia'"
    }
    Write-Output "STAGE scenario3_runtime_pending_pass banner='更新待应用' v2MarkerPresent=false calcUia='$s3CalcUia' newClicks=$s3Clicks"

    # =========================================================================
    # Scenario 4: Explicit Stop -> save valid candidate again -> RuntimeApplied -> manual Start -> new identity + v2 marker + non-zero reject + 0 new clicks
    # =========================================================================
    $s4StopStart = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Stop instance') 'Stop instance (v1)'
    $null = Await-UiByName $hostProc.Id '无运行实例' 15
    $null = Await-HostLog '\[calculator-minimal\] stopped' $s4StopStart 10
    Write-Output 'STAGE scenario4_v1_stopped'

    # Save valid v2 candidate again to trigger RuntimeApplied (now that no active instance exists)
    $v2ApplyLua = $v2Lua + "`n-- 5D-02 apply trigger after v1 stopped`n"
    [System.IO.File]::WriteAllText([System.IO.Path]::Combine($pluginDir, 'main.lua'), $v2ApplyLua, $utf8NoBom)
    $valV2Applied = Invoke-CliValidate 'validate-s4-v2-applied.json'
    Write-Output "SCENARIO4_VALIDATE exit=$($valV2Applied.ExitCode) ok=$($valV2Applied.Obj.ok) contentVersion=$($valV2Applied.Obj.plugin.contentVersion) runtimeVersion=$($valV2Applied.Obj.plugin.runtimeVersion)"
    if ($valV2Applied.ExitCode -ne 0 -or -not $valV2Applied.Obj.ok) { throw 'Scenario 4 v2 validate failed' }
    $null = Await-UiByName $hostProc.Id '自动更新完成' 10
    Start-Sleep -Milliseconds 300
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '06-s4-host-runtime-applied.png'))
    Write-Output "STAGE scenario4_v2_applied banner='自动更新完成'"

    # Manually start v2 instance
    $s4StartLog = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Start bound task') 'Start bound task (v2)'
    Start-Sleep -Milliseconds 350
    $allowV2 = Find-UiByName $hostProc.Id 'Allow permissions'
    if ($null -ne $allowV2) { Invoke-Ui $allowV2 'Allow permissions (v2)' }

    $v2MarkerLine = Await-HostLog '\[calculator-minimal\] ON_INIT_MARKER version=v2-5d02' $s4StartLog 15
    $v2RejectLine = Await-HostLog '\[calculator-minimal\] REJECT reason=unexpected_initial_display' $s4StartLog 15
    Start-Sleep -Milliseconds 300
    $s4CalcUia = Get-CalcDisplayUia $calcHwnd
    Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '07-s4-calc-after-v2.png'))
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '07-s4-host-after-v2.png'))

    $s4NewLines = (Read-SharedLines $hostOutPath)[$s4StartLog..999999] | Where-Object { $_ }
    $s4Clicks = @($s4NewLines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    if ($s4Clicks -gt 0 -or $s4CalcUia -notmatch '7$') {
        throw "Scenario 4 invariant failed: clicks=$s4Clicks calc='$s4CalcUia'"
    }
    Write-Output "STAGE scenario4_v2_started marker='$v2MarkerLine' reject='$v2RejectLine' calcUia='$s4CalcUia' newClicks=$s4Clicks"

    # Stop v2 cleanly before exiting host
    Invoke-Ui (Await-UiByName $hostProc.Id 'Stop instance') 'Stop instance (v2)'
    $null = Await-UiByName $hostProc.Id '无运行实例' 15
    Write-Output 'STAGE scenario4_v2_stopped'
} finally {
    if (-not $hostProc.HasExited) {
        if ($null -ne $mainHwnd -and $mainHwnd -ne [IntPtr]::Zero) {
            [CalcHotReloadNative]::PostMessage($mainHwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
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
    Write-Output "STAGE host_exit code=$hostExitCode"
}

# Inspect all produced traces with published Release x64 rug.exe
$traceFiles = Get-ChildItem -Path $tracesRoot -File -Filter 'rugtrace-*.events' -ErrorAction SilentlyContinue
Write-Output ("STAGE trace_files count=" + @($traceFiles).Count)
$totalClicks = 0
$pluginRunTraces = @()
foreach ($tf in $traceFiles) {
    if ($tf.Name -match '^rugtrace-([0-9a-f]{32})-([0-9a-f]{32})\.events$') {
        $sid = [guid]::Parse($Matches[1]).ToString()
        $tid = [guid]::Parse($Matches[2]).ToString()
        $inspectOut = & $pubCliExe trace inspect --root $tracesRoot --session $sid --trace $tid --limit 256 --json
        $inspectExit = $LASTEXITCODE
        $outFile = [System.IO.Path]::Combine($runRoot, "trace-inspect-$tid.json")
        [System.IO.File]::WriteAllText($outFile, ($inspectOut -join "`n") + "`n", $utf8NoBom)
        $parsed = ($inspectOut -join "`n") | ConvertFrom-Json
        $ops = @($parsed.events | Where-Object { $_.operation } | Select-Object -ExpandProperty operation -Unique) -join ','
        $clickCount = @($parsed.events | Where-Object { ($_.operation -eq 'Click' -or $_.operation -eq 'ClickObserved') -and $_.kind -eq 'Dispatch' }).Count
        $obsClickEv = $parsed.events | Where-Object { $_.operation -eq 'ClickObserved' -and $_.kind -eq 'CallerReturned' } | Select-Object -First 1
        $valState = if ($obsClickEv) { "$($obsClickEv.validationState)/$($obsClickEv.status)" } else { 'none' }
        $runMeta = $parsed.summary.run
        $instId = if ($runMeta -and $runMeta.instanceId) { [string]$runMeta.instanceId } else { 'none' }
        $runGen = if ($runMeta -and $null -ne $runMeta.runGeneration) { [string]$runMeta.runGeneration } else { 'none' }
        $totalClicks += $clickCount
        if ($ops -match 'Capture') {
            $pluginRunTraces += [pscustomobject]@{ TraceId = $tid; InstanceId = $instId; RunGen = $runGen; Clicks = $clickCount; ReadStatus = $parsed.readStatus }
        }
        Write-Output ("TRACE_INSPECT session=$sid trace=$tid instanceId=$instId runGen=$runGen exit=$inspectExit readStatus=$($parsed.readStatus) events=$($parsed.page.returned) clickDispatched=$clickCount observedClick=$valState ops=[$ops]")
    }
}
$distinctInst = @($pluginRunTraces | Select-Object -ExpandProperty InstanceId -Unique).Count
Write-Output "SUMMARY totalClicks=$totalClicks pluginRunTraces=$(@($pluginRunTraces).Count) distinctInstances=$distinctInst hostExitCode=$hostExitCode"
if ($hostExitCode -ne 0 -or $totalClicks -ne 1 -or @($pluginRunTraces).Count -ne 2 -or $distinctInst -ne 2) {
    throw "5D-02 summary assertion failed: hostExit=$hostExitCode totalClicks=$totalClicks pluginRuns=$(@($pluginRunTraces).Count) distinctInstances=$distinctInst"
}
Write-Output '5D-02 LIVE ACCEPTANCE PASS'
