[CmdletBinding()]
param(
    [string]$ZipPath = '',
    [string]$ExpectedZipSha = '',
    [string]$RunName = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type -TypeDefinition @"
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

public sealed class Rug5Ac02bPump {
    public ConcurrentQueue<string> Lines { get; } = new ConcurrentQueue<string>();
    public Task PumpTask { get; }
    private Rug5Ac02bPump(StreamReader reader) {
        PumpTask = Task.Run(() => {
            try {
                string line;
                while ((line = reader.ReadLine()) != null) { Lines.Enqueue(line); }
            } catch {}
        });
    }
    public static Rug5Ac02bPump Start(StreamReader reader) => new Rug5Ac02bPump(reader);
}

public static class Rug5Ac02bNative {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int L, T, R, B; }

    public static IntPtr FindCalculatorWindow() {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, lp) => {
            if (!IsWindowVisible(hwnd)) return true;
            var cls = new StringBuilder(128);
            GetClassName(hwnd, cls, cls.Capacity);
            if (cls.ToString() != "ApplicationFrameWindow") return true;
            var title = new StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            string t = title.ToString();
            if (t.Contains("Calculator") || t.Contains("\u8BA1\u7B97\u5668")) {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static void MoveSoftware(int x, int y) {
        int left = GetSystemMetrics(76);
        int top = GetSystemMetrics(77);
        int width = GetSystemMetrics(78);
        int height = GetSystemMetrics(79);
        uint nx = (uint)Math.Round((double)(x - left) * 65535.0 / Math.Max(1, width - 1));
        uint ny = (uint)Math.Round((double)(y - top) * 65535.0 / Math.Max(1, height - 1));
        mouse_event(0xC001, nx, ny, 0, (UIntPtr)0x52554749);
    }
    public static void LeftDown() { mouse_event(0x0002, 0, 0, 0, (UIntPtr)0x52554749); }
    public static void LeftUp() { mouse_event(0x0004, 0, 0, 0, (UIntPtr)0x52554749); }
}
"@

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ZipPath) -and [string]::IsNullOrWhiteSpace($ExpectedZipSha)) {
    $ZipPath = Join-Path $repoRoot 'artifacts\releases\1.0.0-c31d24b-win-x64\Rug-1.0.0-win-x64.zip'
    $ExpectedZipSha = '8bf52f80ea4552af971e0ae7ac23d6aae31271efe715f22d31322e57153c6396'
} elseif ([string]::IsNullOrWhiteSpace($ZipPath) -or [string]::IsNullOrWhiteSpace($ExpectedZipSha)) {
    throw 'When specifying a custom candidate release, BOTH -ZipPath and -ExpectedZipSha must be provided (no silent fallback to historical ZIP).'
}
$ZipPath = [System.IO.Path]::GetFullPath($ZipPath)
$expectedZipSha = $ExpectedZipSha.Trim().ToLowerInvariant()
if (-not [System.IO.File]::Exists($ZipPath)) { throw "Release ZIP not found: $ZipPath" }

function Get-Sha256Lower([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

$zipShaBefore = Get-Sha256Lower $ZipPath
if ($zipShaBefore -ne $expectedZipSha) {
    throw "Release ZIP SHA-256 mismatch before run: expected=$expectedZipSha actual=$zipShaBefore"
}

# Atomically claim a brand-new run directory (never overwrite history)
$evParent = Join-Path $repoRoot 'artifacts\5ac02b-evidence\runs'
[System.IO.Directory]::CreateDirectory($evParent) | Out-Null
if ([string]::IsNullOrWhiteSpace($RunName)) {
    $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
    $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 6)
    $RunName = "run-live-$stamp-$suffix"
} else {
    if ($RunName -match '[\\/:\*\?"<>\|]' -or $RunName -eq '.' -or $RunName -eq '..') {
        throw "RunName must be a single safe directory name: '$RunName'"
    }
}
$runRoot = Join-Path $evParent $RunName
if (-not [Rug5Ac02bNative]::CreateDirectoryW($runRoot, [IntPtr]::Zero)) {
    $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
    throw "Failed to atomically create run directory '$runRoot' (Win32 error=$err)."
}
Write-Output "STAGE run_root name=$RunName path=$runRoot"
Write-Output "STAGE zip_verified_before sha256=$zipShaBefore"

function Get-ScrubbedPath {
    $repoNorm = $repoRoot.TrimEnd('\')
    $parts = @($env:PATH -split ';' | Where-Object {
        -not [string]::IsNullOrWhiteSpace($_) -and
        $_ -notmatch '(?i)vcpkg' -and
        $_ -notmatch '(?i)opencv' -and
        $_ -notmatch '(?i)onnxruntime' -and
        $_ -notmatch '(?i)\\dotnet\\?$' -and
        $_.TrimEnd('\') -notlike "$repoNorm*"
    })
    return ($parts -join ';')
}

function Invoke-CliScrubbed([string]$ExePath, [string[]]$Arguments) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new($ExePath)
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = 'C:\Windows\Temp'
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
    foreach ($a in $Arguments) { [void]$psi.ArgumentList.Add($a) }
    $psi.Environment['PATH'] = Get-ScrubbedPath
    foreach ($rm in @('DOTNET_ROOT', 'DOTNET_ROOT(x86)', 'DOTNET_MULTILEVEL_LOOKUP', 'VCPKG_ROOT', 'ONNXRUNTIME_ROOT')) {
        $psi.Environment.Remove($rm) | Out-Null
    }
    $p = [System.Diagnostics.Process]::Start($psi)
    $oT = $p.StandardOutput.ReadToEndAsync()
    $eT = $p.StandardError.ReadToEndAsync()
    $p.WaitForExit()
    return [pscustomobject]@{ ExitCode = $p.ExitCode; StdOut = $oT.GetAwaiter().GetResult(); StdErr = $eT.GetAwaiter().GetResult() }
}

# Extract ZIP to independent Chinese + space temp directory outside repo
$extractBase = Join-Path ([System.IO.Path]::GetTempPath()) ("Rug 业务闭环验收 " + [Guid]::NewGuid().ToString('N').Substring(0, 8))
[System.IO.Directory]::CreateDirectory($extractBase) | Out-Null
[System.IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $extractBase)
$portableRoot = Join-Path $extractBase 'Rug-1.0.0-win-x64'
$uiExe = Join-Path $portableRoot 'Rug.UI.exe'
$cliExe = Join-Path $portableRoot 'cli\rug.exe'
Write-Output "STAGE extracted dest=$portableRoot"

$fixtureUiaActions = 0
$host1Exit = -1
$host2Exit = -1

try {
    # ========================================================================
    # Scenario B: Validate BOTH bundled samples using bundled cli\rug.exe
    # ========================================================================
    $sampleMinSrc = Join-Path $portableRoot 'samples\calculator-minimal\plugin'
    $sampleRecSrc = Join-Path $portableRoot 'samples\calculator-recovery\plugin'
    $vMin = Invoke-CliScrubbed $cliExe @('plugin', 'validate', $sampleMinSrc, '--json')
    $vRec = Invoke-CliScrubbed $cliExe @('plugin', 'validate', $sampleRecSrc, '--json')
    [System.IO.File]::WriteAllText((Join-Path $runRoot 'scenarioB-validate-minimal.json'), $vMin.StdOut, $utf8NoBom)
    [System.IO.File]::WriteAllText((Join-Path $runRoot 'scenarioB-validate-recovery.json'), $vRec.StdOut, $utf8NoBom)
    if ($vMin.ExitCode -ne 0 -or ($vMin.StdOut | ConvertFrom-Json).ok -ne $true -or
        $vRec.ExitCode -ne 0 -or ($vRec.StdOut | ConvertFrom-Json).ok -ne $true) {
        throw "Scenario B bundled sample validation failed: min=$($vMin.ExitCode) rec=$($vRec.ExitCode)"
    }
    Write-Output 'STAGE scenarioB_cli_validate_pass min=0 rec=0'

    # Prepare isolated runtime directories inside $runRoot; copy ONLY from extracted portable samples!
    $isoPlugins = Join-Path $runRoot 'plugins'
    $isoMinDir = Join-Path $isoPlugins 'calculator_minimal'
    $isoRecDir = Join-Path $isoPlugins 'calculator_recovery'
    $isoTraces = Join-Path $runRoot 'traces'
    $isoRecords = Join-Path $runRoot 'records'
    $isoAnomalies = Join-Path $runRoot 'anomalies'
    $isoAppData = Join-Path $runRoot 'appdata'
    foreach ($d in @($isoMinDir, $isoRecDir, $isoTraces, $isoRecords, $isoAnomalies, $isoAppData)) {
        [System.IO.Directory]::CreateDirectory($d) | Out-Null
    }
    foreach ($f in (Get-ChildItem -LiteralPath $sampleMinSrc -File)) {
        [System.IO.File]::Copy($f.FullName, (Join-Path $isoMinDir $f.Name), $true)
    }
    foreach ($f in (Get-ChildItem -LiteralPath $sampleRecSrc -File)) {
        [System.IO.File]::Copy($f.FullName, (Join-Path $isoRecDir $f.Name), $true)
    }

    # Locate or launch Windows Calculator & record environment (version, theme, DPI, rect)
    $calcHwnd = [Rug5Ac02bNative]::FindCalculatorWindow()
    if ($calcHwnd -eq [IntPtr]::Zero) {
        Start-Process 'calc.exe' | Out-Null
        $swC = [Diagnostics.Stopwatch]::StartNew()
        while ($swC.Elapsed.TotalSeconds -lt 15 -and $calcHwnd -eq [IntPtr]::Zero) {
            Start-Sleep -Milliseconds 150
            $calcHwnd = [Rug5Ac02bNative]::FindCalculatorWindow()
        }
    }
    if ($calcHwnd -eq [IntPtr]::Zero) { throw 'Could not find Calculator window' }
    $null = [Rug5Ac02bNative]::SetWindowPos($calcHwnd, [IntPtr]::Zero, 100, 120, 484, 753, 0x0040)
    $null = [Rug5Ac02bNative]::SetForegroundWindow($calcHwnd)
    Start-Sleep -Milliseconds 300

    $calcPkg = Get-AppxPackage -Name 'Microsoft.WindowsCalculator' | Select-Object -First 1
    $calcVer = if ($calcPkg) { $calcPkg.Version.ToString() } else { 'unknown' }
    $calcDpi = [Rug5Ac02bNative]::GetDpiForWindow($calcHwnd)
    $cRect = New-Object Rug5Ac02bNative+RECT
    $null = [Rug5Ac02bNative]::GetWindowRect($calcHwnd, [ref]$cRect)
    $calcW = $cRect.R - $cRect.L
    $calcH = $cRect.B - $cRect.T
    $appsLight = $null
    try { $appsLight = (Get-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize' -Name 'AppsUseLightTheme' -ErrorAction SilentlyContinue).AppsUseLightTheme } catch {}
    $themeName = if ($appsLight -eq 1) { 'Light' } elseif ($appsLight -eq 0) { 'Dark' } else { 'Unknown' }
    Write-Output "ENV calcVer=$calcVer theme=$themeName dpi=$calcDpi rect=${calcW}x${calcH} hwnd=0x$($calcHwnd.ToString('X'))"

    # Calculator UIA helpers (separate fixtureUiaActions counter!)
    function Get-CalcUia([IntPtr]$Hwnd) {
        return [System.Windows.Automation.AutomationElement]::FromHandle($Hwnd)
    }
    function Get-CalcDisplay([IntPtr]$Hwnd) {
        $el = (Get-CalcUia $Hwnd).FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'CalculatorResults')))
        if ($el) { return $el.Current.Name }
        return ''
    }
    function Invoke-CalcButton([IntPtr]$Hwnd, [string]$AutoId) {
        $btn = (Get-CalcUia $Hwnd).FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutoId)))
        if (-not $btn) { throw "Calculator button '$AutoId' not found" }
        $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $script:fixtureUiaActions++
        Start-Sleep -Milliseconds 120
    }
    function Set-CalcZero([IntPtr]$Hwnd) {
        $cEl = (Get-CalcUia $Hwnd).FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'clearButton')))
        if ($cEl) { Invoke-CalcButton $Hwnd 'clearButton' }
        else { Invoke-CalcButton $Hwnd 'clearEntryButton' }
    }
    function Set-Calc70([IntPtr]$Hwnd) {
        Set-CalcZero $Hwnd
        Invoke-CalcButton $Hwnd 'num7Button'
        Invoke-CalcButton $Hwnd 'num0Button'
        $disp = Get-CalcDisplay $Hwnd
        if ($disp -notmatch '70$') { throw "Failed to prepare Calculator to 70, got '$disp'" }
    }

    # WinUI helpers
    function Get-UiRoot([int]$ProcId, [int]$Sec = 25) {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while ($sw.Elapsed.TotalSeconds -lt $Sec) {
            $el = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcId)))
            if ($el -and $el.Current.NativeWindowHandle -ne 0) { return $el }
            Start-Sleep -Milliseconds 120
        }
        throw "Timed out waiting for WinUI window (pid=$ProcId)"
    }
    function Find-ById([int]$ProcId, [string]$Id) {
        return (Get-UiRoot $ProcId 5).FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)))
    }
    function Find-ByName([int]$ProcId, [string]$Name) {
        return (Get-UiRoot $ProcId 5).FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Name)))
    }
    function Await-ByName([int]$ProcId, [string]$Name, [int]$Sec = 15) {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while ($sw.Elapsed.TotalSeconds -lt $Sec) {
            $el = Find-ByName $ProcId $Name
            if ($el) { return $el }
            Start-Sleep -Milliseconds 100
        }
        throw "Timed out waiting for UI Name: $Name"
    }
    function Select-NavByName([int]$ProcId, [string]$Name) {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $cond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Name)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true))
        )
        while ($sw.Elapsed.TotalSeconds -lt 15) {
            $el = (Get-UiRoot $ProcId 5).FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
            if ($el) {
                $el.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                return
            }
            Start-Sleep -Milliseconds 100
        }
        throw "Timed out waiting for selectable nav item: $Name"
    }
    function Invoke-BtnByName([int]$ProcId, [string]$Name, [int]$Sec = 15) {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $cond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Name)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::IsInvokePatternAvailableProperty, $true))
        )
        while ($sw.Elapsed.TotalSeconds -lt $Sec) {
            $el = (Get-UiRoot $ProcId 5).FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
            if ($el -and $el.Current.IsEnabled) {
                $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                return
            }
            Start-Sleep -Milliseconds 100
        }
        throw "Timed out waiting for enabled invokable button: $Name"
    }
    function Await-BtnEnabled([int]$ProcId, [string]$Name, [int]$Sec = 15) {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while ($sw.Elapsed.TotalSeconds -lt $Sec) {
            $el = Find-ByName $ProcId $Name
            if ($el -and $el.Current.IsEnabled) { return $el }
            Start-Sleep -Milliseconds 100
        }
        throw "Timed out waiting for button '$Name' to become enabled"
    }
    function Await-HostLine($HostObj, [string]$Pattern, [int]$FromIndex, [int]$Sec = 20) {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while ($sw.Elapsed.TotalSeconds -lt $Sec) {
            $arr = $HostObj.OutLines.ToArray()
            for ($i = $FromIndex; $i -lt $arr.Length; $i++) {
                if ($arr[$i] -match $Pattern) { return $arr[$i] }
            }
            Start-Sleep -Milliseconds 80
        }
        throw "Timed out waiting for host log matching '$Pattern'"
    }
    function Start-PortableHost([string]$LogName) {
        $psi = [System.Diagnostics.ProcessStartInfo]::new($uiExe)
        $psi.UseShellExecute = $false
        $psi.WorkingDirectory = 'C:\Windows\Temp'
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
        $psi.Environment['PATH'] = Get-ScrubbedPath
        foreach ($rm in @('DOTNET_ROOT', 'DOTNET_ROOT(x86)', 'DOTNET_MULTILEVEL_LOOKUP', 'VCPKG_ROOT', 'ONNXRUNTIME_ROOT', 'RUG_WEBHOOK_TEST_CERT_SHA256', 'RUG_HIGHLIGHT_LAYOUT_PROBE_OUT')) {
            $psi.Environment.Remove($rm) | Out-Null
        }
        $psi.Environment['RUG_PLUGINS_ROOT'] = $isoPlugins
        $psi.Environment['RUG_TRACE_ROOT'] = $isoTraces
        $psi.Environment['RUG_CHECKPOINT_ROOT'] = $isoRecords
        $psi.Environment['RUG_ANOMALY_ROOT'] = $isoAnomalies
        $psi.Environment['LocalSettingsOptions__ApplicationDataFolder'] = $isoAppData
        $psi.Environment['RUG_EXACT_BOUND_CAPTURE'] = '1'
        $psi.Environment['Logging__LogLevel__Rug.UI.Core.Services.LuaRuntime'] = 'Information'
        $p = [System.Diagnostics.Process]::Start($psi)
        $op = [Rug5Ac02bPump]::Start($p.StandardOutput)
        $ep = [Rug5Ac02bPump]::Start($p.StandardError)
        return [pscustomobject]@{
            Proc     = $p
            OutLines = $op.Lines
            ErrLines = $ep.Lines
            OutPump  = $op.PumpTask
            ErrPump  = $ep.PumpTask
            OutFile  = (Join-Path $runRoot "$LogName.log")
            ErrFile  = (Join-Path $runRoot "$LogName.err.log")
        }
    }
    function Stop-PortableHost($HostObj, [IntPtr]$MainHwnd = [IntPtr]::Zero) {
        $p = $HostObj.Proc
        if (-not $p.HasExited) {
            $h = if ($MainHwnd -ne [IntPtr]::Zero) { $MainHwnd } else { $p.MainWindowHandle }
            if ($h -ne [IntPtr]::Zero) { $null = [Rug5Ac02bNative]::PostMessage($h, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) }
            else { $null = $p.CloseMainWindow() }
            if (-not $p.WaitForExit(15000)) { try { $p.Kill($true) } catch {}; $p.WaitForExit(5000) | Out-Null }
        }
        $ec = $p.ExitCode
        try { $null = $HostObj.OutPump.Wait(3000) } catch {}
        try { $null = $HostObj.ErrPump.Wait(3000) } catch {}
        [System.IO.File]::WriteAllText($HostObj.OutFile, (($HostObj.OutLines.ToArray()) -join "`n") + "`n", $utf8NoBom)
        [System.IO.File]::WriteAllText($HostObj.ErrFile, (($HostObj.ErrLines.ToArray()) -join "`n") + "`n", $utf8NoBom)
        $p.Dispose()
        return $ec
    }
    function Bind-Calculator([int]$ProcId, [IntPtr]$MainHwnd, [IntPtr]$TargetHwnd) {
        Select-NavByName $ProcId '开发工具'
        Start-Sleep -Milliseconds 400
        for ($att = 1; $att -le 3; $att++) {
            $null = [Rug5Ac02bNative]::SetWindowPos($TargetHwnd, [IntPtr]::Zero, 100, 120, 484, 753, 0x0040)
            $null = [Rug5Ac02bNative]::SetForegroundWindow($TargetHwnd)
            Start-Sleep -Milliseconds 180
            $null = [Rug5Ac02bNative]::SetForegroundWindow($MainHwnd)
            Start-Sleep -Milliseconds 220
            $ch = Await-ByName $ProcId 'Window crosshair'
            $sp = $null
            if ($ch.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$sp)) { $sp.ScrollIntoView() }
            Start-Sleep -Milliseconds 300
            $chRect = (Await-ByName $ProcId 'Window crosshair').Current.BoundingRectangle
            [Rug5Ac02bNative]::MoveSoftware([int]($chRect.X + $chRect.Width / 2), [int]($chRect.Y + $chRect.Height / 2))
            Start-Sleep -Milliseconds 80
            [Rug5Ac02bNative]::LeftDown()
            Start-Sleep -Milliseconds 180
            $cr = New-Object Rug5Ac02bNative+RECT
            $null = [Rug5Ac02bNative]::GetWindowRect($TargetHwnd, [ref]$cr)
            [Rug5Ac02bNative]::MoveSoftware($cr.L + 160, $cr.T + 160)
            Start-Sleep -Milliseconds 180
            [Rug5Ac02bNative]::LeftUp()
            $swB = [Diagnostics.Stopwatch]::StartNew()
            while ($swB.Elapsed.TotalSeconds -lt 5) {
                if ($null -ne (Find-ByName $ProcId '已绑定，见上方窗口信息卡片')) { return }
                Start-Sleep -Milliseconds 100
            }
        }
        $null = Await-ByName $ProcId '已绑定，见上方窗口信息卡片' 5
    }

    $host1 = $null
    $host2 = $null
    $loadedModules = @()
    $traceViewerTraceCount = 0
    $traceViewerIncidentCount = 0
    $traceViewerIntegrity = ''

    try {
        # ====================================================================
        # Scenario A & C: First launch (no pre-auth, no auto-run, no history) & plugin discovery
        # ====================================================================
        $host1 = Start-PortableHost 'host1'
        $mEl = Get-UiRoot $host1.Proc.Id 25
        $mHwnd = [IntPtr]$mEl.Current.NativeWindowHandle
        $null = [Rug5Ac02bNative]::SetWindowPos($mHwnd, [IntPtr]::Zero, 660, 120, 0, 0, 0x0041)
        Start-Sleep -Milliseconds 400
        $loadedModules = @($host1.Proc.Modules | Where-Object { $_.ModuleName -match '^(coreclr\.dll|Rug\.UI\.dll|Rug\.Core\.dll)$' } | ForEach-Object { "$($_.ModuleName)=$($_.FileName)" })
        if (@($loadedModules | Where-Object { -not $_.Split('=',2)[1].StartsWith($portableRoot, [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0) {
            throw "Host loaded module outside extracted portable dir: $($loadedModules -join '; ')"
        }
        $null = Await-ByName $host1.Proc.Id '无运行实例' 15
        $null = Await-ByName $host1.Proc.Id 'Windows Calculator minimal loop' 20
        $null = Await-ByName $host1.Proc.Id 'Windows Calculator recovery loop' 20
        Write-Output "STAGE scenarioAC_first_launch_and_plugins_pass mods=$($loadedModules.Count)"

        Bind-Calculator $host1.Proc.Id $mHwnd $calcHwnd
        Write-Output "STAGE calc_bound hwnd=0x$($calcHwnd.ToString('X'))"

        # ====================================================================
        # Scenario D: Unauthorized run (Deny permissions) -> 0 business input
        # ====================================================================
        Set-CalcZero $calcHwnd
        $null = [Rug5Ac02bNative]::SetForegroundWindow($mHwnd)
        Start-Sleep -Milliseconds 150
        Select-NavByName $host1.Proc.Id 'Windows Calculator minimal loop'
        Start-Sleep -Milliseconds 250
        Invoke-BtnByName $host1.Proc.Id 'Start bound task'
        Invoke-BtnByName $host1.Proc.Id 'Deny permissions'
        Start-Sleep -Milliseconds 500
        $null = Await-ByName $host1.Proc.Id '无运行实例' 10
        $dispD = Get-CalcDisplay $calcHwnd
        if ($dispD -notmatch '0$') { throw "Scenario D unauthorized run modified Calculator display: '$dispD'" }
        Write-Output "STAGE scenarioD_denied_zero_input_pass calc='$dispD'"

        # ====================================================================
        # Scenario E: calculator-minimal normal 0 -> 7 (1 observed click)
        # ====================================================================
        $eFrom = $host1.OutLines.ToArray().Length
        Invoke-BtnByName $host1.Proc.Id 'Start bound task'
        Invoke-BtnByName $host1.Proc.Id 'Allow permissions'
        $eLine = Await-HostLine $host1 '\[calculator-minimal\] CONFIRMED display=7' $eFrom 25
        Start-Sleep -Milliseconds 250
        $dispE = Get-CalcDisplay $calcHwnd
        if ($dispE -notmatch '7$') { throw "Scenario E Calculator did not reach 7: '$dispE'" }
        $null = [Rug5Ac02bNative]::SetForegroundWindow($mHwnd)
        Start-Sleep -Milliseconds 150
        Invoke-BtnByName $host1.Proc.Id 'Stop instance'
        $null = Await-ByName $host1.Proc.Id '无运行实例' 15
        Write-Output "STAGE scenarioE_minimal_0_to_7_pass calc='$dispE' line=$eLine"

        # ====================================================================
        # Scenario F: calculator-minimal initial 70 -> reject, 0 clicks
        # ====================================================================
        Set-Calc70 $calcHwnd
        $null = [Rug5Ac02bNative]::SetForegroundWindow($mHwnd)
        Start-Sleep -Milliseconds 150
        $fFrom = $host1.OutLines.ToArray().Length
        Invoke-BtnByName $host1.Proc.Id 'Start bound task'
        $fLine = Await-HostLine $host1 '\[calculator-minimal\] REJECT reason=unexpected_initial_display' $fFrom 20
        Start-Sleep -Milliseconds 250
        $dispF = Get-CalcDisplay $calcHwnd
        if ($dispF -notmatch '70$') { throw "Scenario F Calculator changed from 70: '$dispF'" }
        Invoke-BtnByName $host1.Proc.Id 'Stop instance'
        $null = Await-ByName $host1.Proc.Id '无运行实例' 15
        Write-Output "STAGE scenarioF_minimal_70_reject_pass calc='$dispF' line=$fLine"

        # ====================================================================
        # Scenarios G, H, I, J: calculator-recovery (strict waits, explicit Return control before H AND before J)
        # ====================================================================
        Select-NavByName $host1.Proc.Id 'Windows Calculator recovery loop'
        Start-Sleep -Milliseconds 250
        $gFrom = $host1.OutLines.ToArray().Length
        Invoke-BtnByName $host1.Proc.Id 'Start bound task'
        Invoke-BtnByName $host1.Proc.Id 'Allow permissions'
        $null = Await-HostLine $host1 '\[calculator-recovery\] REQUEST_RECOVERY' $gFrom 20
        $null = Await-BtnEnabled $host1.Proc.Id 'Return control' 15
        $null = Await-BtnEnabled $host1.Proc.Id 'Verify recovery' 15
        Write-Output "STAGE scenarioG_recovery_awaiting_human_pass calc='$(Get-CalcDisplay $calcHwnd)'"

        # H: While still 70, FIRST return control -> 自动化可用, THEN invoke Verify recovery!
        # Must actually enter Validating -> HandingOff(ValidationRejected) -> AwaitingHuman (Return control re-enabled, 0 RECOVERY_RETURNED)
        Invoke-BtnByName $host1.Proc.Id 'Return control' 10
        $null = Await-ByName $host1.Proc.Id '自动化可用' 10
        Invoke-BtnByName $host1.Proc.Id 'Verify recovery' 10
        Start-Sleep -Milliseconds 600
        $null = Await-BtnEnabled $host1.Proc.Id 'Return control' 15
        $null = Await-BtnEnabled $host1.Proc.Id 'Verify recovery' 15
        $hRetCount = @($host1.OutLines.ToArray() | Where-Object { $_ -match '\[calculator-recovery\] RECOVERY_RETURNED' }).Count
        if ($hRetCount -ne 0 -or (Get-CalcDisplay $calcHwnd) -notmatch '70$') {
            throw "Scenario H bad verify did not return to AwaitingHuman: retCount=$hRetCount calc='$(Get-CalcDisplay $calcHwnd)'"
        }
        Write-Output 'STAGE scenarioH_bad_verify_rejected_pass returnControlFirst=True awaitingHuman=True retCount=0'

        # I: Clear to 0, explicitly invoke Return control again (NO silent skip!) -> confirm 自动化可用, still waiting, 0 RECOVERY_RETURNED
        Set-CalcZero $calcHwnd
        $null = [Rug5Ac02bNative]::SetForegroundWindow($mHwnd)
        Start-Sleep -Milliseconds 150
        Invoke-BtnByName $host1.Proc.Id 'Return control' 10
        $null = Await-ByName $host1.Proc.Id '自动化可用' 10
        Start-Sleep -Milliseconds 500
        $null = Await-BtnEnabled $host1.Proc.Id 'Verify recovery' 10
        $iRetCount = @($host1.OutLines.ToArray() | Where-Object { $_ -match '\[calculator-recovery\] RECOVERY_RETURNED' }).Count
        if ($iRetCount -ne 0 -or (Get-CalcDisplay $calcHwnd) -notmatch '0$') {
            throw "Scenario I Return control alone auto-resumed: retCount=$iRetCount calc='$(Get-CalcDisplay $calcHwnd)'"
        }
        Write-Output 'STAGE scenarioI_return_only_still_waiting_pass returnControlInvoked=True retCount=0'

        # J: Explicit Verify -> 2nd validation Validating -> Resolved -> same Lua coroutine resumes -> 0 -> 7
        Invoke-BtnByName $host1.Proc.Id 'Verify recovery' 10
        $jRet = Await-HostLine $host1 '\[calculator-recovery\] RECOVERY_RETURNED status=resolved' $gFrom 20
        $jDone = Await-HostLine $host1 '\[calculator-recovery\] CONFIRMED display=7' $gFrom 25
        Start-Sleep -Milliseconds 250
        $dispJ = Get-CalcDisplay $calcHwnd
        if ($dispJ -notmatch '7$') { throw "Scenario J Calculator did not reach 7: '$dispJ'" }
        $null = [Rug5Ac02bNative]::SetForegroundWindow($mHwnd)
        Start-Sleep -Milliseconds 150
        Invoke-BtnByName $host1.Proc.Id 'Stop instance'
        $null = Await-ByName $host1.Proc.Id '无运行实例' 15
        Write-Output "STAGE scenarioJ_explicit_recovery_pass calc='$dispJ' ret=$jRet done=$jDone"

        # ====================================================================
        # Scenario K: Confirm AwaitingHuman BEFORE Stop -> clean stop, 0 clicks
        # ====================================================================
        Set-Calc70 $calcHwnd
        $null = [Rug5Ac02bNative]::SetForegroundWindow($mHwnd)
        Start-Sleep -Milliseconds 150
        $kFrom = $host1.OutLines.ToArray().Length
        Invoke-BtnByName $host1.Proc.Id 'Start bound task'
        $null = Await-HostLine $host1 '\[calculator-recovery\] REQUEST_RECOVERY' $kFrom 20
        $null = Await-BtnEnabled $host1.Proc.Id 'Verify recovery' 15
        Invoke-BtnByName $host1.Proc.Id 'Stop instance'
        $null = Await-ByName $host1.Proc.Id '无运行实例' 15
        Start-Sleep -Milliseconds 250
        if ((Get-CalcDisplay $calcHwnd) -notmatch '70$') { throw 'Scenario K Stop while waiting altered Calculator' }
        Write-Output 'STAGE scenarioK_stop_while_waiting_pass awaitingBeforeStop=True'

        # ====================================================================
        # Scenario L: Host TraceViewerPage strict selection & CLI parity (E, F, G-J, K)
        # ====================================================================
        Invoke-BtnByName $host1.Proc.Id 'Open trace viewer'
        Start-Sleep -Milliseconds 400
        Invoke-BtnByName $host1.Proc.Id 'Refresh traces'
        Start-Sleep -Milliseconds 700
        $trList = Await-ByName $host1.Proc.Id 'Trace selection' 10
        $trItems = $trList.FindAll([System.Windows.Automation.TreeScope]::Children, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
        $traceViewerTraceCount = $trItems.Count
        $currentWinCount = 0
        $histFileCount = 0
        $histItemByInstN = @{}
        for ($idx = 0; $idx -lt $trItems.Count; $idx++) {
            $nm = [string]$trItems[$idx].Current.Name
            if ($nm -like '当前保留窗口*') { $currentWinCount++ }
            elseif ($nm -like '文件*') {
                $histFileCount++
                if ($nm -match '/ ([0-9a-fA-F]{32}) g(\d+)') {
                    $histItemByInstN[$Matches[1].ToLowerInvariant()] = $trItems[$idx]
                }
            }
        }
        $trStatusEl = Find-ById $host1.Proc.Id 'Trace integrity'
        if ($trStatusEl) { $traceViewerIntegrity = $trStatusEl.Current.Name }

        # Parse the 4 actual started instances (E, F, G-J, K) from host1.OutLines and select each historical file in TraceViewer!
        $startedRuns = @()
        foreach ($ln in $host1.OutLines.ToArray()) {
            if ($ln -match 'PluginId = (calculator_minimal|calculator_recovery), InstanceId = ([0-9a-fA-F\-]{36}), RunGeneration = (\d+), .* type=Start result=Success') {
                $startedRuns += [pscustomobject]@{ Plugin = $Matches[1]; Inst = $Matches[2].ToLowerInvariant(); InstN = $Matches[2].Replace('-', '').ToLowerInvariant(); Gen = [int]$Matches[3] }
            }
        }
        # Helper: collect all realized events from current TraceViewer page by scrolling ListView,
        # and paginate through all pages via 'Next trace events' button!
        function Collect-AllTraceViewerEvents([int]$ProcId) {
            $bySeq = [System.Collections.Generic.SortedDictionary[long, string]]::new()
            $pagesLoaded = 0
            $firstPageInt = ''
            $lastPageInt = ''
            for ($pg = 1; $pg -le 10; $pg++) {
                $swWait = [Diagnostics.Stopwatch]::StartNew()
                $curInt = ''
                while ($swWait.Elapsed.TotalSeconds -lt 10) {
                    $stEl = Find-ById $ProcId 'Trace integrity'
                    if ($stEl) {
                        $curInt = [string]$stEl.Current.Name
                        if ($curInt -notmatch '查询中' -and $curInt -match '本页 \d+ 条') { break }
                    }
                    Start-Sleep -Milliseconds 100
                }
                if ($pg -eq 1) { $firstPageInt = $curInt }
                $lastPageInt = $curInt
                $pagesLoaded++

                $evList = Find-ByName $ProcId 'Trace event list'
                if ($evList) {
                    function Read-VisibleItems($ListEl, $Dict) {
                        $items = $ListEl.FindAll([System.Windows.Automation.TreeScope]::Children, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
                        for ($k = 0; $k -lt $items.Count; $k++) {
                            $txt = [string]$items[$k].Current.Name
                            if ($txt -match '^#(\d+)\s+·') {
                                $seq = [long]$Matches[1]
                                if (-not $Dict.ContainsKey($seq)) { $Dict[$seq] = $txt }
                            }
                        }
                    }
                    Read-VisibleItems $evList $bySeq
                    $scrollPat = $null
                    if (-not $evList.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$scrollPat)) {
                        $scEl = $evList.FindFirst([System.Windows.Automation.TreeScope]::Subtree, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::IsScrollPatternAvailableProperty, $true)))
                        if ($scEl) { $null = $scEl.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$scrollPat) }
                    }
                    if ($null -ne $scrollPat -and $scrollPat.Current.VerticallyScrollable) {
                        foreach ($pct in @(0, 8, 16, 24, 32, 40, 48, 56, 64, 72, 80, 88, 96, 100)) {
                            try { $scrollPat.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, [double]$pct) } catch {}
                            Start-Sleep -Milliseconds 35
                            Read-VisibleItems $evList $bySeq
                        }
                    }
                }

                $nextBtn = Find-ByName $ProcId 'Next trace events'
                if ($null -eq $nextBtn -or -not $nextBtn.Current.IsEnabled) { break }
                $prevMaxSeq = if ($bySeq.Count -gt 0) { ($bySeq.Keys | Select-Object -Last 1) } else { -1 }
                $nextBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                $swNext = [Diagnostics.Stopwatch]::StartNew()
                while ($swNext.Elapsed.TotalSeconds -lt 10) {
                    Start-Sleep -Milliseconds 120
                    $evList2 = Find-ByName $ProcId 'Trace event list'
                    if ($evList2) {
                        $firstIt = $evList2.FindFirst([System.Windows.Automation.TreeScope]::Children, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
                        if ($firstIt -and ([string]$firstIt.Current.Name) -match '^#(\d+)\s+·' -and [long]$Matches[1] -gt $prevMaxSeq) { break }
                    }
                }
            }
            return [pscustomobject]@{
                PagesLoaded  = $pagesLoaded
                FirstPageInt = $firstPageInt
                LastPageInt  = $lastPageInt
                EventsBySeq  = $bySeq
            }
        }

        $runLabels = @('E_minimal_normal', 'F_minimal_70', 'GJ_recovery_resume', 'K_recovery_stop')
        $inspectedRuns = @()
        for ($ri = 0; $ri -lt 4; $ri++) {
            $sr = $startedRuns[$ri]
            $lbl = $runLabels[$ri]
            $itemEl = $histItemByInstN[$sr.InstN]
            if ($null -eq $itemEl) { throw "Scenario L historical trace item not found in TraceViewer for $lbl ($($sr.Inst))" }
            $itemName = [string]$itemEl.Current.Name
            $uiTraceId = ''
            if ($itemName -match 'trace ([0-9a-fA-F]{32})') { $uiTraceId = [guid]::Parse($Matches[1]).ToString() }

            $itemEl.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Milliseconds 250
            $collected = Collect-AllTraceViewerEvents $host1.Proc.Id
            $intTxt = $collected.FirstPageInt
            $sessionState = if ($intTxt -match '未封存 session 出现 Incomplete 是正常情况') { 'unsealed_while_host_running' } elseif ($intTxt -match '^Valid\b') { 'sealed_valid' } else { 'unknown' }

            $hasStart = $false
            $hasStop = $false
            $hasAwaitingHuman = $false
            $clkDispSeqs = @()
            $clkSuccSeqs = @()
            $valSeqs = @()
            $handSeqs = @()
            $awaitSeqs = @()
            $resSeqs = @()

            foreach ($kv in $collected.EventsBySeq.GetEnumerator()) {
                $s = $kv.Key
                $txt = $kv.Value
                if ($txt -match '· Start ·') { $hasStart = $true }
                if ($txt -match '· Stop ·') { $hasStop = $true }
                if ($txt -match '· Dispatch · ClickObserved ·') { $clkDispSeqs += $s }
                if ($txt -match '· CallerReturned · ClickObserved · .* · Success ·') { $clkSuccSeqs += $s }
                if ($txt -match '· Validation · .* · Validating ·') { $valSeqs += $s }
                if ($txt -match '· Validation · .* · HandingOff ·') { $handSeqs += $s }
                if ($txt -match '· Validation · .* · AwaitingHuman ·') { $hasAwaitingHuman = $true; $awaitSeqs += $s }
                if ($txt -match '· Validation · .* · Resolved ·') { $resSeqs += $s }
            }

            $recoveryOrderVerified = $false
            $recoveryEvidence = $null
            if ($lbl -eq 'GJ_recovery_resume') {
                $v1 = if ($valSeqs.Count -ge 1) { $valSeqs[0] } else { -1 }
                $h1 = if ($v1 -gt 0) { $handSeqs | Where-Object { $_ -gt $v1 } | Select-Object -First 1 } else { -1 }
                if ($null -eq $h1) { $h1 = -1 }
                $a1 = if ($h1 -gt 0) { $awaitSeqs | Where-Object { $_ -gt $h1 } | Select-Object -First 1 } else { -1 }
                if ($null -eq $a1) { $a1 = -1 }
                $v2 = if ($a1 -gt 0) { $valSeqs | Where-Object { $_ -gt $a1 } | Select-Object -First 1 } else { -1 }
                if ($null -eq $v2) { $v2 = -1 }
                $r2 = if ($v2 -gt 0) { $resSeqs | Where-Object { $_ -gt $v2 } | Select-Object -First 1 } else { -1 }
                if ($null -eq $r2) { $r2 = -1 }
                $cd = if ($clkDispSeqs.Count -eq 1) { $clkDispSeqs[0] } else { -1 }
                $cs = if ($clkSuccSeqs.Count -eq 1) { $clkSuccSeqs[0] } else { -1 }
                $recoveryOrderVerified = ($v1 -gt 0 -and $h1 -gt $v1 -and $a1 -gt $h1 -and $v2 -gt $a1 -and $r2 -gt $v2 -and $cd -gt $r2 -and $cs -gt $cd)
                $recoveryEvidence = [ordered]@{
                    v1Seq            = [long]$v1
                    h1Seq            = [long]$h1
                    a1Seq            = [long]$a1
                    v2Seq            = [long]$v2
                    r2Seq            = [long]$r2
                    clickDispatchSeq = [long]$cd
                    clickSuccessSeq  = [long]$cs
                }
            }

            $inspectedRuns += [ordered]@{
                label                      = $lbl
                pluginId                   = $sr.Plugin
                instanceId                 = $sr.Inst
                runGeneration              = $sr.Gen
                traceId                    = $uiTraceId
                selected                   = $true
                itemName                   = $itemName
                integrity                  = $intTxt
                sessionState               = $sessionState
                pagesLoaded                = $collected.PagesLoaded
                capturedEventCount         = $collected.EventsBySeq.Count
                hasStart                   = $hasStart
                hasStop                    = $hasStop
                hasAwaitingHuman           = $hasAwaitingHuman
                clickObservedDispatchCount = $clkDispSeqs.Count
                clickObservedSuccessCount  = $clkSuccSeqs.Count
                recoveryOrderVerified      = $recoveryOrderVerified
                recoveryEvidence           = $recoveryEvidence
            }
        }

        Invoke-BtnByName $host1.Proc.Id 'Refresh incidents'
        Start-Sleep -Milliseconds 600
        $incList = Await-ByName $host1.Proc.Id 'Incident selection' 10
        $incItems = $incList.FindAll([System.Windows.Automation.TreeScope]::Children, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
        $traceViewerIncidentCount = $incItems.Count
        if ($currentWinCount -lt 1 -or $histFileCount -lt 4 -or $traceViewerIncidentCount -lt 2) {
            throw "Scenario L TraceViewer mismatch: current=$currentWinCount historical=$histFileCount incidents=$traceViewerIncidentCount"
        }
        $tvReport = [ordered]@{
            totalOptions              = $traceViewerTraceCount
            currentWindowOptionCount  = $currentWinCount
            historicalFileOptionCount = $histFileCount
            incidentOptionCount       = $traceViewerIncidentCount
            catalogStatus             = $traceViewerIntegrity
            inspectedRuns             = $inspectedRuns
        }
        [System.IO.File]::WriteAllText((Join-Path $runRoot 'scenarioL-trace-viewer.json'), ($tvReport | ConvertTo-Json -Depth 5) + "`n", $utf8NoBom)
        Write-Output "STAGE scenarioL_trace_viewer_pass current=$currentWinCount historical=$histFileCount inspected=4 incidents=$traceViewerIncidentCount"

        # ====================================================================
        # Scenario M: Clean close (exit 0) + Restart verification (no resurrected instance)
        # ====================================================================
        $host1Exit = Stop-PortableHost $host1 $mHwnd
        $host1 = $null
        if ($host1Exit -ne 0) { throw "Host 1 exited non-zero: $host1Exit" }

        $host2 = Start-PortableHost 'host2'
        $mEl2 = Get-UiRoot $host2.Proc.Id 25
        $mHwnd2 = [IntPtr]$mEl2.Current.NativeWindowHandle
        $null = [Rug5Ac02bNative]::SetWindowPos($mHwnd2, [IntPtr]::Zero, 660, 120, 0, 0, 0x0041)
        $null = Await-ByName $host2.Proc.Id '无运行实例' 15
        $host2Exit = Stop-PortableHost $host2 $mHwnd2
        $host2 = $null
        if ($host2Exit -ne 0) { throw "Host 2 exited non-zero: $host2Exit" }
        Write-Output "STAGE scenarioM_close_and_restart_pass host1Exit=$host1Exit host2Exit=$host2Exit"
    } finally {
        if ($host1) { try { $host1Exit = Stop-PortableHost $host1 $mHwnd } catch {} }
        if ($host2) { try { $host2Exit = Stop-PortableHost $host2 } catch {} }
    }

    $zipShaAfter = Get-Sha256Lower $ZipPath
    $metaObj = [ordered]@{
        unit                     = '5-AC-02B'
        runName                  = $RunName
        zipPath                  = $ZipPath
        zipShaBefore             = $zipShaBefore
        zipShaAfter              = $zipShaAfter
        extractedPortableRoot    = $portableRoot
        calcVersion              = $calcVer
        calcTheme                = $themeName
        calcDpi                  = $calcDpi
        calcRect                 = "${calcW}x${calcH}"
        loadedModules            = $loadedModules
        fixtureUiaActions        = $fixtureUiaActions
        traceViewerTraceCount    = $traceViewerTraceCount
        traceViewerIncidentCount = $traceViewerIncidentCount
        traceViewerIntegrity     = $traceViewerIntegrity
        host1ExitCode            = $host1Exit
        host2ExitCode            = $host2Exit
    }
    [System.IO.File]::WriteAllText((Join-Path $runRoot 'run-meta.json'), ($metaObj | ConvertTo-Json -Depth 4) + "`n", $utf8NoBom)

    # Immediately run standalone offline verifier using the exact same candidate package identity & extracted bundled cli\rug.exe!
    $offlineScript = Join-Path $PSScriptRoot 'verify-5ac02b-offline.ps1'
    & 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -NonInteractive -File $offlineScript -RunDir $runRoot -CliExe $cliExe -ZipPath $ZipPath -ExpectedZipSha $expectedZipSha
    if ($LASTEXITCODE -ne 0) { throw "Offline evidence verification failed (exit=$LASTEXITCODE)" }
    Write-Output '5-AC-02B LIVE BUSINESS ACCEPTANCE PASS'
} finally {
    if ([System.IO.Directory]::Exists($extractBase)) {
        Remove-Item -LiteralPath $extractBase -Recurse -Force -ErrorAction SilentlyContinue
    }
}
