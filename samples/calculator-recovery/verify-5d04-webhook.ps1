param(
    [string]$RunName = '',
    [switch]$OnlyNQ
)
$ErrorActionPreference = 'Stop'

$repo = Split-Path (Split-Path $PSScriptRoot)
$liveBaseDir = [System.IO.Path]::Combine($repo, 'artifacts\5d04-evidence\live')
$fixtureUiDir = [System.IO.Path]::Combine($repo, 'Rug.UI\bin\fixture\x64\Release\net10.0-windows10.0.22621.0\win-x64')
$fixtureUiExe = [System.IO.Path]::Combine($fixtureUiDir, 'Rug.UI.exe')
$formalUiDir = [System.IO.Path]::Combine($repo, 'Rug.UI\bin\x64\Release\net10.0-windows10.0.22621.0\win-x64')
$formalUiExe = [System.IO.Path]::Combine($formalUiDir, 'Rug.UI.exe')
$pubCliExe = [System.IO.Path]::Combine($repo, 'artifacts\5d03-evidence\published\Rug.Cli\rug.exe')
$srcPluginDir = [System.IO.Path]::Combine($repo, 'samples\calculator-recovery\plugin')
$offlineVerifier = [System.IO.Path]::Combine($repo, 'samples\calculator-recovery\verify-5d04-offline.ps1')
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public static class Webhook5D04Native {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] public struct KeyInput { public ushort Vk, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)] public struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyInput Key; }
    [StructLayout(LayoutKind.Sequential)] public struct Input { public uint Type; public InputUnion Data; }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateDirectory(string lpPathName, IntPtr lpSecurityAttributes);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint count, Input[] inputs, int size);

    public static void MoveSoftware(int x, int y) { SetCursorPos(x, y); }
    public static void MouseDownSoftware() { mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); }
    public static void MouseUpSoftware() { mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); }

    static Input Key(ushort vk, ushort scan, uint flags) {
        var i = new Input(); i.Type = 1; i.Data.Key.Vk = vk; i.Data.Key.Scan = scan; i.Data.Key.Flags = flags; return i;
    }
    static void Send(params Input[] inputs) {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Input))) != inputs.Length)
            throw new Exception("SendInput failed");
    }
    public static void ClearField() {
        Send(Key(0x11, 0, 0), Key(0x41, 0, 0), Key(0x41, 0, 2), Key(0x11, 0, 2));
        Send(Key(0x08, 0, 0), Key(0x08, 0, 2));
    }
    public static void TypeText(string text) {
        foreach (char c in text) {
            var down = new Input(); down.Type = 1; down.Data.Key.Scan = c; down.Data.Key.Flags = 0x4;
            var up = down; up.Data.Key.Flags = 0x4 | 0x2;
            Send(down, up);
        }
    }

    public static IntPtr FindCalculatorWindow() {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, lParam) => {
            if (!IsWindowVisible(hwnd)) return true;
            var cls = new StringBuilder(128);
            GetClassName(hwnd, cls, cls.Capacity);
            if (cls.ToString() != "ApplicationFrameWindow") return true;
            var title = new StringBuilder(256);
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

public sealed class RecordedWebhookRequest {
    public int Attempt { get; set; }
    public string ReceivedUtc { get; set; }
    public string Method { get; set; }
    public string Path { get; set; }
    public string Body { get; set; }
    public string BodySha256 { get; set; }
    public int PlannedStatus { get; set; }
    public string WriteResult { get; set; } = "pending";
}

public sealed class LocalHttpsWebhookReceiver : IDisposable {
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _cert;
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private readonly object _gate = new object();
    private readonly Queue<int> _plannedStatuses = new Queue<int>();
    private readonly List<RecordedWebhookRequest> _requests = new List<RecordedWebhookRequest>();
    private TaskCompletionSource<bool> _pendingHold, _activeHold;
    public bool IsHeld { get { lock (_gate) return _activeHold != null; } }
    private TaskCompletionSource<bool> _holdEntered;
    private readonly Task _loop;

    public string Url { get; }
    public string CertSha256 { get; }
    public int RequestCount { get { lock (_gate) return _requests.Count; } }

    public LocalHttpsWebhookReceiver() {
        using (var rsa = RSA.Create(2048)) {
            var req = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            san.AddDnsName("localhost");
            req.CertificateExtensions.Add(san.Build());
            var raw = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(2));
            _cert = X509CertificateLoader.LoadPkcs12(raw.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
        }
        CertSha256 = Convert.ToHexString(_cert.GetCertHash(HashAlgorithmName.SHA256));
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Url = "https://127.0.0.1:" + port + "/hook?token=secret-5d04-no-leak";
        _loop = Task.Run(AcceptLoopAsync);
    }

    public void EnqueueStatus(int status) { lock (_gate) _plannedStatuses.Enqueue(status); }

    public void ArmHoldNext() {
        lock (_gate) {
            if (_pendingHold != null || _activeHold != null) throw new InvalidOperationException("Hold already armed");
            _holdEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingHold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public bool WaitHoldEntered(int timeoutMs) {
        Task t;
        lock (_gate) t = _holdEntered.Task;
        return t.Wait(timeoutMs);
    }

    public void ReleaseHold() {
        lock (_gate) {
            if (_activeHold == null) throw new InvalidOperationException("No blocked request");
            _activeHold.TrySetResult(true);
            _activeHold = null;
        }
    }

    public RecordedWebhookRequest[] SnapshotRequests() {
        lock (_gate) return _requests.ToArray();
    }

    private async Task AcceptLoopAsync() {
        while (!_cts.IsCancellationRequested) {
            TcpClient client = null;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client) {
        using (client)
        using (var ssl = new SslStream(client.GetStream(), false)) {
            RecordedWebhookRequest record = null;
            try {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                    ServerCertificate = _cert,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, _cts.Token);
                var headerBytes = new List<byte>();
                byte[] one = new byte[1];
                while (headerBytes.Count < 16384) {
                    int r = await ssl.ReadAsync(one, 0, 1, _cts.Token);
                    if (r == 0) return;
                    headerBytes.Add(one[0]);
                    int n = headerBytes.Count;
                    if (n >= 4 && headerBytes[n - 4] == 13 && headerBytes[n - 3] == 10 && headerBytes[n - 2] == 13 && headerBytes[n - 1] == 10)
                        break;
                }
                string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
                string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) return;
                string[] reqLine = lines[0].Split(' ');
                if (reqLine.Length < 2) return;
                int contentLen = 0;
                for (int i = 1; i < lines.Length; i++) {
                    int idx = lines[i].IndexOf(':');
                    if (idx > 0 && lines[i].Substring(0, idx).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(lines[i].Substring(idx + 1).Trim(), out contentLen);
                }
                byte[] bodyBuf = new byte[Math.Max(0, Math.Min(contentLen, 1048576))];
                int off = 0;
                while (off < bodyBuf.Length) {
                    int r = await ssl.ReadAsync(bodyBuf, off, bodyBuf.Length - off, _cts.Token);
                    if (r == 0) return;
                    off += r;
                }
                string body = Encoding.UTF8.GetString(bodyBuf);
                string sha = Convert.ToHexString(SHA256.HashData(bodyBuf));
                int status;
                TaskCompletionSource<bool> waitHold = null;
                TaskCompletionSource<bool> signalHold = null;
                lock (_gate) {
                    status = _plannedStatuses.Count > 0 ? _plannedStatuses.Dequeue() : 204;
                    _requests.Add(record = new RecordedWebhookRequest {
                        Attempt = _requests.Count + 1,
                        ReceivedUtc = DateTimeOffset.UtcNow.ToString("O"),
                        Method = reqLine[0],
                        Path = reqLine[1],
                        Body = body,
                        BodySha256 = sha,
                        PlannedStatus = status
                    });
                    if (_pendingHold != null) {
                        record.WriteResult = "withheld";
                        waitHold = _activeHold = _pendingHold;
                        signalHold = _holdEntered;
                        _pendingHold = null;
                    }
                }
                if (signalHold != null) signalHold.TrySetResult(true);
                if (waitHold != null) await waitHold.Task.WaitAsync(_cts.Token);
                string reason = status == 204 ? "No Content" : (status == 503 ? "Service Unavailable" : "Status");
                string resp = "HTTP/1.1 " + status + " " + reason + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                byte[] respBytes = Encoding.ASCII.GetBytes(resp);
                await ssl.WriteAsync(respBytes, 0, respBytes.Length, _cts.Token);
                await ssl.FlushAsync(_cts.Token);
                lock (_gate) record.WriteResult = "written";
            } catch (OperationCanceledException) when (_cts.IsCancellationRequested) {
                // Shutdown never opens the withheld response.
            } catch {
                if (record != null) lock (_gate) record.WriteResult = "failed";
            }
        }
    }

    public void Dispose() {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _loop.Wait(1500); } catch { }
        _cert.Dispose();
        _cts.Dispose();
    }
}
"@

$null = [Webhook5D04Native]::SetThreadDpiAwarenessContext([IntPtr](-4))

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
if (-not [Webhook5D04Native]::CreateDirectory($runRoot, [IntPtr]::Zero)) {
    $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
    throw "Target run directory already exists or could not be atomically claimed ($err): $runRoot"
}
Write-Output "STAGE run_root name=$RunName path=$runRoot"

# Helper functions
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

function Set-CalcToZero([IntPtr]$Hwnd) {
    Invoke-CalcButton $Hwnd 'clearButton'
    $d = Get-CalcDisplayUia $Hwnd
    if ($d -notmatch '0$') { throw "Calculator clear expected 0, got '$d'" }
}

function Set-CalcTo70([IntPtr]$Hwnd) {
    Invoke-CalcButton $Hwnd 'clearButton'
    Invoke-CalcButton $Hwnd 'num7Button'
    Invoke-CalcButton $Hwnd 'num0Button'
    $d = Get-CalcDisplayUia $Hwnd
    if ($d -notmatch '70$') { throw "Calculator 70 setup expected 70, got '$d'" }
}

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

function Find-UiById([int]$procId, [string]$id) {
    $roots = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $procId))
    foreach ($root in $roots) {
        $found = $root.FindFirst([System.Windows.Automation.TreeScope]::Subtree,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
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

function Await-UiById([int]$procId, [string]$id, [double]$timeoutSec = 15) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        $e = Find-UiById $procId $id
        if ($null -ne $e) { return $e }
        Start-Sleep -Milliseconds 50
    }
    throw "Timed out waiting for UI element by AutomationId: $id"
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

function Await-HostLog([string]$logPath, [string]$pattern, [int]$skipCount, [double]$timeoutSec = 25) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        $arr = Read-SharedLines $logPath
        for ($i = $skipCount; $i -lt $arr.Length; $i++) {
            if ($arr[$i] -match $pattern) { return $arr[$i] }
        }
        Start-Sleep -Milliseconds 80
    }
    throw "Timed out waiting for host log matching '$pattern'"
}

function Bind-Calculator([int]$procId, [IntPtr]$mainHwnd, [IntPtr]$calcHwnd) {
    (Await-UiByName $procId '开发工具').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 400
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        $null = [Webhook5D04Native]::SetWindowPos($calcHwnd, [IntPtr]::Zero, 100, 120, 484, 753, 0x0040)
        $null = [Webhook5D04Native]::SetForegroundWindow($calcHwnd)
        Start-Sleep -Milliseconds 200
        $null = [Webhook5D04Native]::SetForegroundWindow($mainHwnd)
        Start-Sleep -Milliseconds 250
        $crosshair = Await-UiByName $procId 'Window crosshair'
        $scrollPat = $null
        if ($crosshair.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$scrollPat)) {
            $scrollPat.ScrollIntoView()
        }
        Start-Sleep -Milliseconds 350
        $chRect = $crosshair.Current.BoundingRectangle
        $swRect = [Diagnostics.Stopwatch]::StartNew()
        while (([double]::IsNaN($chRect.X) -or [double]::IsInfinity($chRect.X) -or $chRect.Width -le 0 -or $chRect.Height -le 0) -and $swRect.Elapsed.TotalSeconds -lt 8) {
            Start-Sleep -Milliseconds 80
            $crosshair = Await-UiByName $procId 'Window crosshair'
            $chRect = $crosshair.Current.BoundingRectangle
        }
        # Wait for WinUI NavigationView entrance transition to settle
        Start-Sleep -Milliseconds 250
        $chRect = (Await-UiByName $procId 'Window crosshair').Current.BoundingRectangle
        [Webhook5D04Native]::MoveSoftware([int]($chRect.X + $chRect.Width / 2), [int]($chRect.Y + $chRect.Height / 2))
        Start-Sleep -Milliseconds 80
        [Webhook5D04Native]::MouseDownSoftware()
        Start-Sleep -Milliseconds 180
        $cRect = New-Object Webhook5D04Native+RECT
        $null = [Webhook5D04Native]::GetWindowRect($calcHwnd, [ref]$cRect)
        [Webhook5D04Native]::MoveSoftware($cRect.L + 160, $cRect.T + 160)
        Start-Sleep -Milliseconds 180
        [Webhook5D04Native]::MouseUpSoftware()
        $swBind = [Diagnostics.Stopwatch]::StartNew()
        while ($swBind.Elapsed.TotalSeconds -lt 5) {
            if ($null -ne (Find-UiByName $procId '已绑定，见上方窗口信息卡片')) { return }
            Start-Sleep -Milliseconds 100
        }
    }
    $null = Await-UiByName $procId '已绑定，见上方窗口信息卡片' 5
}

function Configure-WebhookUi([int]$procId, [IntPtr]$mainHwnd, [string]$url, [bool]$enableRetry) {
    (Await-UiById $procId 'HostSettings').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $statusEl = Await-UiById $procId 'WebhookStatus'
    $null = Await-UiById $procId 'WebhookDelivery'
    $scroll = Find-UiById $procId 'McpSettingsScroll'
    if ($scroll) { $scroll.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern).SetScrollPercent(-1, 100) }
    $initStatus = $statusEl.Current.Name
    if ($initStatus -ne '未启用') { throw "Expected Webhook default status '未启用', got '$initStatus'" }
    $box = Await-UiById $procId 'WebhookAddress'
    if (-not $box.Current.IsPassword) { throw 'WebhookAddress box is not masked' }
    $null = [Webhook5D04Native]::SetForegroundWindow($mainHwnd)
    $box.SetFocus()
    Start-Sleep -Milliseconds 150
    [Webhook5D04Native]::ClearField()
    [Webhook5D04Native]::TypeText($url)
    Start-Sleep -Milliseconds 250
    if ($enableRetry) {
        $toggle = (Await-UiById $procId 'WebhookRetry').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        if ($toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { $toggle.Toggle() }
        Start-Sleep -Milliseconds 150
    }
    Invoke-Ui (Await-UiById $procId 'WebhookEnable') 'WebhookEnable'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 10 -and (Find-UiById $procId 'WebhookStatus').Current.Name -notlike '已启用*') {
        Start-Sleep -Milliseconds 60
    }
    if ((Find-UiById $procId 'WebhookStatus').Current.Name -notlike '已启用*') {
        throw "Webhook did not enter '已启用': '$((Find-UiById $procId 'WebhookStatus').Current.Name)'"
    }
}

# Locate or launch Calculator
$calcHwnd = [Webhook5D04Native]::FindCalculatorWindow()
if ($calcHwnd -eq [IntPtr]::Zero) {
    Start-Process 'calc.exe' | Out-Null
    $swCalc = [Diagnostics.Stopwatch]::StartNew()
    while ($swCalc.Elapsed.TotalSeconds -lt 15 -and $calcHwnd -eq [IntPtr]::Zero) {
        Start-Sleep -Milliseconds 150
        $calcHwnd = [Webhook5D04Native]::FindCalculatorWindow()
    }
}
if ($calcHwnd -eq [IntPtr]::Zero) { throw 'Could not find Calculator window' }
$null = [Webhook5D04Native]::SetWindowPos($calcHwnd, [IntPtr]::Zero, 100, 120, 484, 753, 0x0040)
$null = [Webhook5D04Native]::SetForegroundWindow($calcHwnd)
Start-Sleep -Milliseconds 300
Set-CalcToZero $calcHwnd

$calcPkg = Get-AppxPackage -Name 'Microsoft.WindowsCalculator' | Select-Object -First 1
$calcVer = if ($calcPkg) { $calcPkg.Version.ToString() } else { 'unknown' }
$calcDpi = [Webhook5D04Native]::GetDpiForWindow($calcHwnd)
Write-Output "ENV calcVersion=$calcVer calcHwnd=$calcHwnd calcDpi=$calcDpi"

$receiver = [LocalHttpsWebhookReceiver]::new()
$fixtureExit = -1
$formalExit = -1

try {
    Write-Output "STAGE receiver_started certSha256=$($receiver.CertSha256)"

    # =========================================================================
    # PART 1: Isolated Release x64 Fixture Build (WebhookFixtureTrust=true)
    # Covers A (default off), B (normal 0->7, 0 req), C-F+I (70->503->204->verify->0->7),
    # G+N (new incident + Stop while HTTP held in-flight), Q (clean close while enabled).
    # =========================================================================
    $fixArea = [System.IO.Path]::Combine($runRoot, 'fixture')
    $fixPlugins = [System.IO.Path]::Combine($fixArea, 'plugins')
    $fixPluginDir = [System.IO.Path]::Combine($fixPlugins, 'calculator_recovery')
    $fixTraces = [System.IO.Path]::Combine($fixArea, 'traces')
    $fixRecords = [System.IO.Path]::Combine($fixArea, 'records')
    $fixAnomalies = [System.IO.Path]::Combine($fixArea, 'anomalies')
    $fixAppData = [System.IO.Path]::Combine($fixArea, 'appdata')
    foreach ($d in @($fixPluginDir, $fixTraces, $fixRecords, $fixAnomalies, $fixAppData)) {
        [System.IO.Directory]::CreateDirectory($d) | Out-Null
    }
    foreach ($f in (Get-ChildItem -Path $srcPluginDir -File)) {
        [System.IO.File]::Copy($f.FullName, [System.IO.Path]::Combine($fixPluginDir, $f.Name), $true)
    }
    $fixHostLog = [System.IO.Path]::Combine($fixArea, 'host.log')
    $fixHostErr = [System.IO.Path]::Combine($fixArea, 'host.err.log')

    $env:RUG_PLUGINS_ROOT = $fixPlugins
    $env:RUG_TRACE_ROOT = $fixTraces
    $env:RUG_CHECKPOINT_ROOT = $fixRecords
    $env:RUG_ANOMALY_ROOT = $fixAnomalies
    $env:LocalSettingsOptions__ApplicationDataFolder = $fixAppData
    $env:RUG_EXACT_BOUND_CAPTURE = '1'
    $env:RUG_WEBHOOK_TEST_CERT_SHA256 = $receiver.CertSha256
    ${env:Logging__LogLevel__Rug.UI.Core.Services.LuaRuntime} = 'Information'
    ${env:Logging__LogLevel__Rug.UI.Core.Services.WebhookNotificationSink} = 'Information'

    $fixProc = Start-Process -FilePath $fixtureUiExe -WorkingDirectory $fixtureUiDir -RedirectStandardOutput $fixHostLog -RedirectStandardError $fixHostErr -PassThru
    $fixHwnd = [IntPtr]::Zero
    try {
        $mainEl = Get-MainUiWindow $fixProc.Id
        $fixHwnd = [IntPtr]$mainEl.Current.NativeWindowHandle
        $null = [Webhook5D04Native]::SetWindowPos($fixHwnd, [IntPtr]::Zero, 660, 120, 0, 0, 0x0041)
        Start-Sleep -Milliseconds 300
        $null = Await-UiByName $fixProc.Id '监控中 · Windows Calculator recovery loop' 20
        Bind-Calculator $fixProc.Id $fixHwnd $calcHwnd
        Write-Output "STAGE fixture_bound hwnd=0x$($calcHwnd.ToString('X'))"

        if ($OnlyNQ) {
            Configure-WebhookUi $fixProc.Id $fixHwnd $receiver.Url $true
            (Await-UiByName $fixProc.Id 'Windows Calculator recovery loop').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        } else {
            # Scenario A: Webhook default OFF -> Calculator 70 -> AwaitingHuman -> 0 HTTPS requests
            Set-CalcTo70 $calcHwnd
            $null = [Webhook5D04Native]::SetForegroundWindow($fixHwnd)
            Start-Sleep -Milliseconds 150
            (Await-UiByName $fixProc.Id 'Windows Calculator recovery loop').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            $aStart = @(Read-SharedLines $fixHostLog).Count
            Invoke-Ui (Await-UiByName $fixProc.Id 'Start bound task') 'Start (A)'
            Invoke-Ui (Await-UiByName $fixProc.Id 'Allow permissions') 'Allow (A)'
            $null = Await-HostLog $fixHostLog '\[calculator-recovery\] REQUEST_RECOVERY' $aStart 15
            $null = Await-UiEnabled $fixProc.Id 'Verify recovery' 15
            Start-Sleep -Milliseconds 500
            if ($receiver.RequestCount -ne 0) { throw "Scenario A expected 0 webhook requests, got $($receiver.RequestCount)" }
            Invoke-Ui (Await-UiByName $fixProc.Id 'Stop instance') 'Stop (A)'
            $null = Await-UiByName $fixProc.Id '无运行实例' 15
            Invoke-Ui (Await-UiByName $fixProc.Id 'Return control') 'Return control (A)'
            $null = Await-UiByName $fixProc.Id '自动化可用' 10
            Write-Output 'STAGE scenarioA_default_off_pass req=0'

            # Enable Webhook via real WinUI SettingsPage (with Retry ON for Scenario I), confirm 0 requests on enable
            Configure-WebhookUi $fixProc.Id $fixHwnd $receiver.Url $true
            Start-Sleep -Milliseconds 300
            if ($receiver.RequestCount -ne 0) { throw "Enabling webhook sent unexpected request: $($receiver.RequestCount)" }
            Write-Output 'STAGE webhook_enabled_zero_req req=0'

            # Scenario B: Webhook ON + Calculator 0 -> 7 -> 0 HTTPS requests
            Set-CalcToZero $calcHwnd
            $null = [Webhook5D04Native]::SetForegroundWindow($fixHwnd)
            Start-Sleep -Milliseconds 150
            (Await-UiByName $fixProc.Id 'Windows Calculator recovery loop').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            $bStart = @(Read-SharedLines $fixHostLog).Count
            Invoke-Ui (Await-UiByName $fixProc.Id 'Start bound task') 'Start (B)'
            Start-Sleep -Milliseconds 300
            $allowB = Find-UiByName $fixProc.Id 'Allow permissions'
            if ($null -ne $allowB) { Invoke-Ui $allowB 'Allow (B)' }
            $bDone = Await-HostLog $fixHostLog '\[calculator-recovery\] CONFIRMED display=7' $bStart 25
            Start-Sleep -Milliseconds 400
            if ($receiver.RequestCount -ne 0) { throw "Scenario B expected 0 webhook requests, got $($receiver.RequestCount)" }
            $null = [Webhook5D04Native]::SetForegroundWindow($fixHwnd)
            Start-Sleep -Milliseconds 150
            Invoke-Ui (Await-UiByName $fixProc.Id 'Stop instance') 'Stop (B)'
            $null = Await-UiByName $fixProc.Id '无运行实例' 15
            Write-Output "STAGE scenarioB_normal_zero_webhook_pass req=0 line=$bDone"

            # Scenarios C, D, E, F + I (503 -> 204 real HTTPS retry)
            $receiver.EnqueueStatus(503)
            $receiver.EnqueueStatus(204)
            Set-CalcTo70 $calcHwnd
            $null = [Webhook5D04Native]::SetForegroundWindow($fixHwnd)
            Start-Sleep -Milliseconds 150
            $cStart = @(Read-SharedLines $fixHostLog).Count
            Invoke-Ui (Await-UiByName $fixProc.Id 'Start bound task') 'Start (C-F+I)'
            Start-Sleep -Milliseconds 300
            $allowC = Find-UiByName $fixProc.Id 'Allow permissions'
            if ($null -ne $allowC) { Invoke-Ui $allowC 'Allow (C)' }
            $null = Await-HostLog $fixHostLog '\[calculator-recovery\] REQUEST_RECOVERY' $cStart 15
            $null = Await-UiEnabled $fixProc.Id 'Verify recovery' 15
            # Wait for 503 -> 204 retry (2 HTTP attempts)
            $null = Await-HostLog $fixHostLog 'Webhook delivery success status=204 .* attempts=2' $cStart 15
            if ($receiver.RequestCount -ne 2) { throw "Scenario C+I expected 2 attempts (503->204), got $($receiver.RequestCount)" }
            Write-Output "STAGE scenarioC_I_retry_503_204_pass req=$($receiver.RequestCount)"

            # D: Wrong verify while 70 -> rejected, no duplicate webhook
            $retD = Find-UiByName $fixProc.Id 'Return control'
            if ($null -ne $retD -and $retD.Current.IsEnabled) { Invoke-Ui $retD 'Return control (D)' }
            Start-Sleep -Milliseconds 150
            Invoke-Ui (Await-UiEnabled $fixProc.Id 'Verify recovery' 10) 'Verify while 70 (D)'
            $null = Await-HostLog $fixHostLog 'type=VerifyRecovery result=Success' $cStart 10
            $null = Await-UiEnabled $fixProc.Id 'Verify recovery' 10
            if ($receiver.RequestCount -ne 2) { throw "Scenario D sent duplicate webhook: $($receiver.RequestCount)" }
            Write-Output 'STAGE scenarioD_wrong_verify_dedup_pass req=2'

            # E: Clear to 0, Return control only -> still waiting, no duplicate webhook
            Set-CalcToZero $calcHwnd
            $null = [Webhook5D04Native]::SetForegroundWindow($fixHwnd)
            Start-Sleep -Milliseconds 150
            $retE = Find-UiByName $fixProc.Id 'Return control'
            if ($null -ne $retE -and $retE.Current.IsEnabled) { Invoke-Ui $retE 'Return control (E)' }
            $null = Await-UiEnabled $fixProc.Id 'Verify recovery' 10
            if ($receiver.RequestCount -ne 2) { throw "Scenario E sent duplicate webhook: $($receiver.RequestCount)" }
            Write-Output 'STAGE scenarioE_return_only_pass req=2'

            # F: Explicit Verify -> same coroutine resumes -> 0 -> 7
            Invoke-Ui (Await-UiEnabled $fixProc.Id 'Verify recovery' 10) 'Verify recovery (F)'
            $fRet = Await-HostLog $fixHostLog '\[calculator-recovery\] RECOVERY_RETURNED status=resolved' $cStart 20
            $fDone = Await-HostLog $fixHostLog '\[calculator-recovery\] CONFIRMED display=7' $cStart 25
            Start-Sleep -Milliseconds 250
            if ((Get-CalcDisplayUia $calcHwnd) -notmatch '7$') { throw 'Scenario F Calculator did not reach 7' }
            $null = [Webhook5D04Native]::SetForegroundWindow($fixHwnd)
            Start-Sleep -Milliseconds 150
            Invoke-Ui (Await-UiByName $fixProc.Id 'Stop instance') 'Stop (F)'
            $null = Await-UiByName $fixProc.Id '无运行实例' 15
            Write-Output "STAGE scenarioF_recovery_confirmed_pass ret='$fRet' done='$fDone' req=$($receiver.RequestCount)"

        }
        # N and Q each own a separate incident and a separate response gate.
        $receiver.EnqueueStatus(204)
        $receiver.ArmHoldNext()
        Set-CalcTo70 $calcHwnd
        $null = [Webhook5D04Native]::SetForegroundWindow($fixHwnd)
        Start-Sleep -Milliseconds 150
        $gStart = @(Read-SharedLines $fixHostLog).Count
        Invoke-Ui (Await-UiByName $fixProc.Id 'Start bound task') 'Start (G+N)'
        if ($OnlyNQ) { Invoke-Ui (Await-UiByName $fixProc.Id 'Allow permissions') 'Allow (N)' }
        $null = Await-HostLog $fixHostLog '\[calculator-recovery\] REQUEST_RECOVERY' $gStart 15
        $null = Await-UiEnabled $fixProc.Id 'Verify recovery' 15
        if (!$receiver.WaitHoldEntered(10000)) { throw 'N missing held POST' }
        Invoke-Ui (Await-UiByName $fixProc.Id 'Stop instance') 'Stop while HTTP held (N)'
        $null = Await-UiByName $fixProc.Id '无运行实例' 10
        $null = Await-HostLog $fixHostLog 'stopped stop_count=1' $gStart 5
        $nHeld = $receiver.IsHeld
        if (!$nHeld -or ((Read-SharedLines $fixHostLog | Select-Object -Skip $gStart) -match 'Webhook (delivery|attempt) ')) {
            throw 'N HTTP ended before stop'
        }
        $receiver.ReleaseHold()
        $nFinal = Await-HostLog $fixHostLog 'Webhook delivery success status=204 .* attempts=1' $gStart 10
        Write-Output "STAGE N stopped_while_held=$nHeld result=$nFinal"

        Invoke-Ui (Await-UiByName $fixProc.Id 'Return control') 'Return control (Q)'
        $null = Await-UiByName $fixProc.Id '自动化可用' 10
        $receiver.ArmHoldNext()
        $qStart = @(Read-SharedLines $fixHostLog).Count
        Invoke-Ui (Await-UiByName $fixProc.Id 'Start bound task') 'Start (Q)'
        $null = Await-HostLog $fixHostLog '\[calculator-recovery\] REQUEST_RECOVERY' $qStart 15
        $null = Await-UiEnabled $fixProc.Id 'Verify recovery' 15
        if (!$receiver.WaitHoldEntered(10000) -or !$receiver.IsHeld) { throw 'Q missing held POST' }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        if (![Webhook5D04Native]::PostMessage($fixHwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)) { throw 'Q WM_CLOSE failed' }
        if (!$fixProc.WaitForExit(15000)) { throw 'Q host exceeded shutdown budget' }
        $qCloseMs = $timer.ElapsedMilliseconds
        $fixProc.WaitForExit()
        $qFinal = Await-HostLog $fixHostLog 'Webhook delivery host_cancelled status=\(null\) .* attempts=1' $qStart 5
        if (!$receiver.IsHeld -or $fixProc.ExitCode -ne 0) { throw 'Q response released or host failed' }
        Write-Output "STAGE Q closeMs=$qCloseMs held=True result=$qFinal"
    } finally {
        if (-not $fixProc.HasExited) {
            if ($fixHwnd -ne [IntPtr]::Zero) { [Webhook5D04Native]::PostMessage($fixHwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null }
            else { $fixProc.CloseMainWindow() | Out-Null }
            if (-not $fixProc.WaitForExit(15000)) { try { $fixProc.Kill($true) } catch {}; $fixProc.WaitForExit(5000) | Out-Null }
        }
        $fixtureExit = $fixProc.ExitCode
        $fixProc.Dispose()
        Write-Output "STAGE scenarioQ_fixture_host_exit code=$fixtureExit"
    }

    # =========================================================================
    # PART 2: Formal Release x64 Build (NO WEBHOOK_FIXTURE_TRUST) -> Scenario R
    # Inherits RUG_WEBHOOK_TEST_CERT_SHA256 -> self-signed cert MUST be rejected (0 new requests)
    # =========================================================================
    $formalReqBefore = $receiver.RequestCount
    if (!$OnlyNQ) {
        $formArea = [System.IO.Path]::Combine($runRoot, 'formal')
        $formPlugins = [System.IO.Path]::Combine($formArea, 'plugins')
        $formPluginDir = [System.IO.Path]::Combine($formPlugins, 'calculator_recovery')
        $formTraces = [System.IO.Path]::Combine($formArea, 'traces')
        $formRecords = [System.IO.Path]::Combine($formArea, 'records')
        $formAnomalies = [System.IO.Path]::Combine($formArea, 'anomalies')
        $formAppData = [System.IO.Path]::Combine($formArea, 'appdata')
        foreach ($d in @($formPluginDir, $formTraces, $formRecords, $formAnomalies, $formAppData)) {
            [System.IO.Directory]::CreateDirectory($d) | Out-Null
        }
        foreach ($f in (Get-ChildItem -Path $srcPluginDir -File)) {
            [System.IO.File]::Copy($f.FullName, [System.IO.Path]::Combine($formPluginDir, $f.Name), $true)
        }
        $formHostLog = [System.IO.Path]::Combine($formArea, 'host.log')
        $formHostErr = [System.IO.Path]::Combine($formArea, 'host.err.log')

        $env:RUG_PLUGINS_ROOT = $formPlugins
        $env:RUG_TRACE_ROOT = $formTraces
        $env:RUG_CHECKPOINT_ROOT = $formRecords
        $env:RUG_ANOMALY_ROOT = $formAnomalies
        $env:LocalSettingsOptions__ApplicationDataFolder = $formAppData
        $env:RUG_EXACT_BOUND_CAPTURE = '1'
        $env:RUG_WEBHOOK_TEST_CERT_SHA256 = $receiver.CertSha256

        $formProc = Start-Process -FilePath $formalUiExe -WorkingDirectory $formalUiDir -RedirectStandardOutput $formHostLog -RedirectStandardError $formHostErr -PassThru
        $formHwnd = [IntPtr]::Zero
        try {
            $fEl = Get-MainUiWindow $formProc.Id
            $formHwnd = [IntPtr]$fEl.Current.NativeWindowHandle
            $null = [Webhook5D04Native]::SetWindowPos($formHwnd, [IntPtr]::Zero, 660, 120, 0, 0, 0x0041)
            Start-Sleep -Milliseconds 300
            $null = Await-UiByName $formProc.Id '监控中 · Windows Calculator recovery loop' 20
            Bind-Calculator $formProc.Id $formHwnd $calcHwnd
            Configure-WebhookUi $formProc.Id $formHwnd $receiver.Url $false
            Set-CalcTo70 $calcHwnd
            $null = [Webhook5D04Native]::SetForegroundWindow($formHwnd)
            Start-Sleep -Milliseconds 150
            (Await-UiByName $formProc.Id 'Windows Calculator recovery loop').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            $rStart = @(Read-SharedLines $formHostLog).Count
            Invoke-Ui (Await-UiByName $formProc.Id 'Start bound task') 'Start (R formal)'
            Invoke-Ui (Await-UiByName $formProc.Id 'Allow permissions') 'Allow (R formal)'
            $null = Await-HostLog $formHostLog '\[calculator-recovery\] REQUEST_RECOVERY' $rStart 15
            $null = Await-UiEnabled $formProc.Id 'Verify recovery' 15
            $null = Await-HostLog $formHostLog 'Webhook delivery transport_failed status=\(null\)' $rStart 15
            $formalNewReqs = $receiver.RequestCount - $formalReqBefore
            if ($formalNewReqs -ne 0) { throw "Scenario R formal build sent $formalNewReqs accepted requests to self-signed cert!" }
            Invoke-Ui (Await-UiByName $formProc.Id 'Stop instance') 'Stop (R formal)'
            $null = Await-UiByName $formProc.Id '无运行实例' 15
            Write-Output "STAGE scenarioR_formal_tls_reject_pass formalNewReqs=$formalNewReqs"
        } finally {
            if (-not $formProc.HasExited) {
                if ($formHwnd -ne [IntPtr]::Zero) { [Webhook5D04Native]::PostMessage($formHwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null }
                else { $formProc.CloseMainWindow() | Out-Null }
                if (-not $formProc.WaitForExit(15000)) { try { $formProc.Kill($true) } catch {}; $formProc.WaitForExit(5000) | Out-Null }
            }
            $formalExit = $formProc.ExitCode
            $formProc.Dispose()
            Write-Output "STAGE formal_host_exit code=$formalExit"
        }

    }
    # Save receiver requests & run metadata
    $reqSnapshot = $receiver.SnapshotRequests()
    $reqJson = ($reqSnapshot | ConvertTo-Json -Depth 6)
    [System.IO.File]::WriteAllText([System.IO.Path]::Combine($runRoot, 'receiver-requests.json'), $reqJson + "`n", $utf8NoBom)
    $metaObj = [ordered]@{
        runName = $RunName
        mode = if ($OnlyNQ) { 'NQ' } else { 'Full' }
        nHeldAtStop = $nHeld
        qCloseMs = $qCloseMs
        fixtureExitCode = $fixtureExit
        formalExitCode = if (!$OnlyNQ) { $formalExit }
        fixtureUiaActions = $fixtureUiaActions
        receiverRequestCount = @($reqSnapshot).Count
        formalNewRequests = if (!$OnlyNQ) { $receiver.RequestCount - $formalReqBefore }
        certSha256 = $receiver.CertSha256
    }
    [System.IO.File]::WriteAllText([System.IO.Path]::Combine($runRoot, 'run-meta.json'), ($metaObj | ConvertTo-Json -Depth 4) + "`n", $utf8NoBom)
} finally {
    $receiver.Dispose()
}

# Run standalone offline verifier immediately against this run directory
& 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -NonInteractive -File $offlineVerifier -RunDir $runRoot
if ($LASTEXITCODE -ne 0) { throw "Offline evidence verification failed (exit=$LASTEXITCODE)" }
Write-Output '5D-04 LIVE ACCEPTANCE PASS'
