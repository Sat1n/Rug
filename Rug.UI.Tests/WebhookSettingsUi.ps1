[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$AppProcessId,
    [Parameter(Mandatory)][long]$TargetHwnd,
    # A second one-shot target for the second incident of the same host session.
    [Parameter(Mandatory)][long]$TargetHwnd2,
    [Parameter(Mandatory)][string]$Address,
    [Parameter(Mandatory)][string]$MarksDirectory,
    [Parameter(Mandatory)][ValidateSet('Trusted','RestartBefore','Restart','Formal','Inherited','Drain','RetryOff','RetryOn','RetryRevoke','RetryLimit','RetryBudget')][string]$Phase
)
# 4C-02C: UI Automation against the owned WinUI window. Every control below is a real SettingsPage or
# MainWindow control. Address entry uses Unicode SendInput, so it does not depend on keyboard layout
# or IME state. The script never reads a request count: it only signals marks and waits for the
# harness to sample the isolated HTTPS receiver and acknowledge.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class WebhookUiNative {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L,T,R,B; }
    [StructLayout(LayoutKind.Sequential)] public struct MouseInput { public int X,Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] public struct KeyInput { public ushort Vk, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)] public struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyInput Key; }
    [StructLayout(LayoutKind.Sequential)] public struct Input { public uint Type; public InputUnion Data; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x,int y,int w,int h,uint flags);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll", SetLastError=true)] public static extern uint SendInput(uint count, Input[] inputs, int size);
    public static void MoveSoftware(int x,int y) {
        int left=GetSystemMetrics(76), top=GetSystemMetrics(77), width=GetSystemMetrics(78), height=GetSystemMetrics(79);
        mouse_event(0xC001,(uint)((long)(x-left)*65535/(width-1)),(uint)((long)(y-top)*65535/(height-1)),0,(UIntPtr)0x52554749);
    }
    static Input Key(ushort vk, ushort scan, uint flags) {
        Input input = new Input(); input.Type = 1; input.Data.Key.Vk = vk; input.Data.Key.Scan = scan; input.Data.Key.Flags = flags; return input;
    }
    static void Send(params Input[] inputs) {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Input))) != inputs.Length) throw new Exception("SendInput failed");
    }
    // Ctrl+A, then Backspace: the existing destination text is replaced, never appended to.
    public static void ClearField() {
        Send(Key(0x11,0,0), Key(0x41,0,0), Key(0x41,0,2), Key(0x11,0,2));
        Send(Key(0x08,0,0), Key(0x08,0,2));
    }
    // Unicode key events reach the focused control regardless of keyboard layout or IME state.
    public static void TypeText(string text) {
        foreach (char c in text) {
            Input down = new Input(); down.Type = 1; down.Data.Key.Scan = c; down.Data.Key.Flags = 0x4;
            Input up = down; up.Data.Key.Flags = 0x4 | 0x2;
            Send(down, up);
        }
    }
}
'@
$ae = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]::Descendants
$script:window = $null
$script:facts = [ordered]@{ phase=$Phase }
function Assert-Check($condition, [string]$message) { if (!$condition) { throw $message } }
function Wait-For([string]$label, [scriptblock]$operation, [int]$seconds=20) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalSeconds -lt $seconds) {
        $probeResult = & $operation
        if ($probeResult) { return $probeResult }
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out: $label"
}
function Find-Id([string]$id) {
    $script:window.FindFirst($scope, [System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,$id))
}
function Find-Name([string]$name) {
    $script:window.FindFirst($scope, [System.Windows.Automation.PropertyCondition]::new($ae::NameProperty,$name))
}
function Await-Id([string]$id) { Wait-For "control $id" { Find-Id $id } }
function Await([string]$name) { Wait-For "element '$name'" { Find-Name $name } }
function Ui-Text([string]$id) { (Find-Id $id).Current.Name }
function Is-Enabled([string]$id) { $element=Find-Id $id; $element -and $element.Current.IsEnabled }
function Scroll-ToBottom {
    $scroll = Find-Id 'McpSettingsScroll'
    if ($scroll) { $scroll.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern).SetScrollPercent(-1,100) }
}
function Invoke-Element($element, [int]$seconds=8) {
    $watch=[Diagnostics.Stopwatch]::StartNew()
    while (-not $element.Current.IsEnabled -and $watch.Elapsed.TotalSeconds -lt $seconds) { Start-Sleep -Milliseconds 50 }
    if (-not $element.Current.IsEnabled) { throw "Control '$($element.Current.Name)' stayed disabled" }
    if ($element.Current.IsOffscreen -and (Find-Id 'McpSettingsScroll')) { Scroll-ToBottom }
    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Invoke([string]$name) { Invoke-Element (Await $name) }
function Invoke-Id([string]$id) { Invoke-Element (Await-Id $id) }
function Select-Item([string]$name) { (Await $name).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() }
function Open-Settings {
    (Await-Id 'HostSettings').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $null = Await-Id 'WebhookStatus'
    $null = Await-Id 'WebhookDelivery'
    Scroll-ToBottom
}
function Set-Address([string]$text) {
    $box = Await-Id 'WebhookAddress'
    Scroll-ToBottom
    $null = [WebhookUiNative]::SetForegroundWindow($script:app.MainWindowHandle)
    $box.SetFocus()
    Start-Sleep -Milliseconds 150
    [WebhookUiNative]::ClearField()
    [WebhookUiNative]::TypeText($text)
    Start-Sleep -Milliseconds 300
}
function Wait-Status([string]$text, [int]$seconds=20) {
    $null = Wait-For "status '$text'" { (Ui-Text 'WebhookStatus') -eq $text } $seconds
}
function Wait-Delivery([string]$pattern, [int]$seconds=20) {
    $null = Wait-For "delivery '$pattern'" { (Ui-Text 'WebhookDelivery') -like $pattern } $seconds
}
function Retry-Toggle {
    (Await-Id 'WebhookRetry').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
}
function Assert-RetryOff {
    Assert-Check ((Retry-Toggle).Current.ToggleState -eq [System.Windows.Automation.ToggleState]::Off) 'Retry choice was restored'
}
function Toggle-RetryOn {
    Assert-RetryOff
    (Retry-Toggle).Toggle()
    $null = Wait-For 'retry checkbox on' { (Retry-Toggle).Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On }
}
function Assert-EmptyAddress([string]$status) {
    Invoke-Id 'WebhookEnable'
    Wait-Status "请输入 HTTPS 地址。 · $status"
}
function Assert-Policy([bool]$retry) {
    $expectedPolicy = if ($retry) { '当前策略：遇到 429 或 503 时重试' } else { '当前策略：单次投递' }
    $null = Wait-For "policy '$expectedPolicy'" { (Ui-Text 'WebhookPolicy') -eq $expectedPolicy }
    Assert-Check (!(Is-Enabled 'WebhookRetry') -and !(Is-Enabled 'WebhookAddress')) 'Enabled policy can still be edited'
    $script:facts.policy = Ui-Text 'WebhookPolicy'
}
# Signal the harness, which samples the receiver and acknowledges. Nothing here reads a request.
function Mark([string]$name) {
    Set-Content -LiteralPath (Join-Path $MarksDirectory "$name.ready") -Value $name
    $null = Wait-For "acknowledgement $name" { Test-Path -LiteralPath (Join-Path $MarksDirectory "$name.ack") } 30
}
function Bind-Target([long]$Hwnd) {
    # Window-picker setup BEFORE an input session; never human acceptance.
    Select-Item '开发工具'
    $null = [WebhookUiNative]::SetThreadDpiAwarenessContext([IntPtr](-4))
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $null = [WebhookUiNative]::SetWindowPos([IntPtr]$Hwnd,[IntPtr](-1),$screen.Right-620,$screen.Top+80,600,400,0x10)
    $crosshair = Await 'Window crosshair'
    $null = [WebhookUiNative]::SetForegroundWindow($script:app.MainWindowHandle)
    $rect = $crosshair.Current.BoundingRectangle
    [WebhookUiNative]::MoveSoftware([int]($rect.X+$rect.Width/2),[int]($rect.Y+$rect.Height/2))
    [WebhookUiNative]::mouse_event(2,0,0,0,[UIntPtr]0x52554749)
    Start-Sleep -Milliseconds 100
    $targetRect = [WebhookUiNative+Rect]::new()
    if (-not [WebhookUiNative]::GetWindowRect([IntPtr]$Hwnd,[ref]$targetRect)) { throw 'Target unavailable' }
    [WebhookUiNative]::MoveSoftware($targetRect.L+100,$targetRect.T+100)
    Start-Sleep -Milliseconds 100
    [WebhookUiNative]::mouse_event(4,0,0,0,[UIntPtr]0x52554749)
    $null = Await ('0x'+$Hwnd.ToString('X'))
}
function Invoke-Incident([long]$Hwnd = 0, [switch]$KeepWaiting) {
    # Real recovery: the controlled plugin reaches AwaitingHuman over a real archived incident, then
    # is stopped from that wait. No Return/Verify is involved.
    if ($Hwnd) {
        # The target scene is one shot: a second incident needs a fresh target and a real re-binding.
        Bind-Target $Hwnd
    }
    Select-Item 'Controlled visual recovery'
    Invoke 'Start bound task'
    $null = Wait-For 'awaiting-human status' {
        $allow = Find-Name 'Allow permissions'
        if ($allow -and $allow.Current.IsEnabled) { Invoke-Element $allow }
        Find-Name '等待人工 · controlled-visual-ready'
    } 45
    $null = Await '人工控制已生效'
    if (!$KeepWaiting) { Stop-Incident }
}
function Stop-Incident {
    Invoke 'Stop instance'
    $null = Await '无运行实例'
    # Stopping from the human wait keeps manual control, as in the recovery flow: hand it back
    # explicitly, otherwise the next bound start is refused with InputUnavailable.
    Invoke 'Return control'
    $null = Await '自动化可用'
}
$exitCode = 1
try {
    $script:app = Get-Process -Id $AppProcessId
    $script:window = $ae::FromHandle($script:app.MainWindowHandle)
    $script:window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).
        SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
    $null = Await '监控中 · Controlled visual recovery'
    Bind-Target $TargetHwnd

    Open-Settings
    # The scope statement is a real page element, shown before anything is enabled.
    $null = Await '启用后，当前宿主的异常摘要会发送到这一个 HTTPS 地址。授权只对本次运行有效，重启后需要重新启用。打开本页、编辑地址和启用都不会发送测试请求。'
    $script:facts.scopeStatementShown = $true
    $box = Await-Id 'WebhookAddress'
    $script:facts.addressMasked = [bool]$box.Current.IsPassword
    Assert-Check $script:facts.addressMasked 'The address box is not a masked (password) control'
    Wait-Status '未启用'
    Assert-RetryOff
    Assert-Check ((Ui-Text 'WebhookDelivery') -eq '尚无投递' -and (Is-Enabled 'WebhookEnable') -and !(Is-Enabled 'WebhookRevoke')) 'Startup did not show the default disabled destination'

    switch ($Phase) {
        'Trusted' {
            # Opening the page and clicking with no address must not send anything.
            Invoke-Id 'WebhookEnable'
            Wait-Status '请输入 HTTPS 地址。 · 未启用'
            Mark 'opened'
            # Editing the address sends nothing.
            Set-Address $Address
            Mark 'typed'
            # A non-HTTPS destination is refused by the host and shown with a fixed text.
            Set-Address ($Address -replace '^https://','http://')
            Invoke-Id 'WebhookEnable'
            $null = Wait-For 'invalid address notice' { (Ui-Text 'WebhookStatus') -like '地址无效*' }
            $script:facts.invalidStatus = Ui-Text 'WebhookStatus'
            Mark 'invalid'
            Set-Address $Address
            Invoke-Id 'WebhookEnable'
            Wait-Status '已启用 · 第 1 代'
            Assert-Check ((Ui-Text 'WebhookDelivery') -eq '尚无投递' -and !(Is-Enabled 'WebhookEnable') -and (Is-Enabled 'WebhookRevoke')) 'Enabling did not show generation 1 without a delivery'
            Mark 'enabled'
            # Leave and reopen the page: the run-scoped destination survives navigation.
            Select-Item '开发工具'
            Open-Settings
            Wait-Status '已启用 · 第 1 代'
            Invoke-Incident
            Open-Settings
            Wait-Delivery '投递 · 事件 1 · HTTP 尝试 1 · 成功 1 · *上次结果 success*'
            $script:facts.firstDelivery = Ui-Text 'WebhookDelivery'
            Mark 'first-incident'
            # Revoke, then immediately invoke the same control again: no second revoke may start.
            $revoke = Await-Id 'WebhookRevoke'
            $pattern = $revoke.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
            $pattern.Invoke()
            Start-Sleep -Milliseconds 40
            try { $pattern.Invoke(); $script:facts.secondRevokeClick = 'invoked while disabled' }
            catch { $script:facts.secondRevokeClick = 'rejected by the disabled control' }
            Wait-Status '已撤销'
            $null = Wait-For 'enable admitted after revoke' { Is-Enabled 'WebhookEnable' }
            Assert-Check (!(Is-Enabled 'WebhookRevoke')) 'Revoke stayed enabled after the revoke'
            $script:facts.afterRevokeDelivery = Ui-Text 'WebhookDelivery'
            Mark 'revoked'
            # Reopen the page and produce another real incident: nothing may be delivered.
            Select-Item '开发工具'
            Open-Settings
            Wait-Status '已撤销'
            Invoke-Incident $TargetHwnd2
            Open-Settings
            Wait-Delivery '投递 · 事件 1 · HTTP 尝试 1 · 成功 1 · *'
            Start-Sleep -Milliseconds 1500
            Mark 'second-incident'
            # A new enable is a new generation and sends no test request.
            Set-Address $Address
            Invoke-Id 'WebhookEnable'
            Wait-Status '已启用 · 第 2 代'
            Assert-Check ((Ui-Text 'WebhookDelivery') -eq '尚无投递') 'Generation 2 inherited the delivery counters'
            Mark 'reenabled'
        }
        'Restart' {
            # The harness keeps the tested endpoint, certificate pin and settings across launches.
            Wait-Status '未启用'
            Assert-EmptyAddress '未启用'
            $script:facts.restartedStatus = '未启用'
            $script:facts.restartedAddressEmpty = $true
            $script:facts.restartedRetryUnchecked = $true
            Mark 'reopened'
            Invoke-Incident
            Open-Settings
            Wait-Delivery '尚无投递'
            Start-Sleep -Milliseconds 1500
            Mark 'restart-incident'
        }
        { $_ -in 'Formal','Inherited' } {
            $label = if ($Phase -eq 'Inherited') { 'inherited' } else { 'formal' }
            # Formal: no trust is injected. Inherited: the same variables are set on the production
            # build, which contains no fixture trust code. Both must fail the same way.
            Set-Address $Address
            Invoke-Id 'WebhookEnable'
            Wait-Status '已启用 · 第 1 代'
            Mark "$label-enabled"
            Invoke-Incident
            Open-Settings
            Wait-Delivery '投递 · 事件 1 · HTTP 尝试 1 · 成功 0 · *传输失败 1 · *上次结果 transport_failed*'
            $script:facts.delivery = Ui-Text 'WebhookDelivery'
            Mark "$label-incident"
            Invoke-Id 'WebhookRevoke'
            Wait-Status '已撤销'
        }
        'Drain' {
            # The fixture holds the old sink release, so the revoke returns with its budget while the
            # host still reports the old generation as draining.
            Set-Address $Address
            Invoke-Id 'WebhookEnable'
            Wait-Status '已启用 · 第 1 代'
            Invoke-Incident
            Open-Settings
            Wait-Delivery '投递 · 事件 1 · HTTP 尝试 1 · 成功 1 · *'
            Mark 'drain-incident'
            $watch = [Diagnostics.Stopwatch]::StartNew()
            Invoke-Id 'WebhookRevoke'
            Wait-Status '已撤销，正在清理'
            # Leave at once so the revoke completion arrives after this page was unloaded, then reopen.
            Select-Item '开发工具'
            Start-Sleep -Milliseconds 1200
            Open-Settings
            Wait-Status '已撤销，正在清理'
            Assert-Check (!(Is-Enabled 'WebhookEnable') -and !(Is-Enabled 'WebhookRevoke')) 'Enable was admitted while the old generation was still releasing'
            $script:facts.drainingStatus = Ui-Text 'WebhookStatus'
            Mark 'draining'
            $null = Wait-For 'drained revoke' { (Ui-Text 'WebhookStatus') -eq '已撤销' } 20
            $null = Wait-For 'enable admitted after the drain' { Is-Enabled 'WebhookEnable' }
            Assert-Check !(Is-Enabled 'WebhookRevoke') 'Revoke stayed enabled after the drain'
            Mark 'drained'
            Set-Address $Address
            Invoke-Id 'WebhookEnable'
            Wait-Status '已启用 · 第 2 代'
            Assert-Check ((Ui-Text 'WebhookDelivery') -eq '尚无投递') 'Generation 2 inherited the delivery counters'
            Invoke-Incident $TargetHwnd2
            Open-Settings
            Wait-Delivery '投递 · 事件 1 · HTTP 尝试 1 · 成功 1 · *'
            Mark 'drain-second-incident'
        }
        { $_ -in 'RetryOff','RetryOn','RestartBefore','RetryLimit','RetryBudget','RetryRevoke' } {
            $null = Await '最多尝试 3 次（含首发），总预算 15 秒。接收端可能收到重复通知。勾选和启用不会发送请求。修改当前策略需要先撤销并等待清理。'
            $retry = $Phase -ne 'RetryOff'
            if (!$retry) {
                Set-Address $Address
                Toggle-RetryOn
                Mark 'unsubmitted'
                Select-Item '开发工具'
                Open-Settings
                Assert-RetryOff
                Assert-EmptyAddress '未启用'
                $script:facts.navigationClearedDraft = $true
            }
            Set-Address $Address
            if ($retry) { Toggle-RetryOn }
            Mark 'option-ready'
            Invoke-Id 'WebhookEnable'
            Wait-Status '已启用 · 第 1 代'
            Assert-Policy $retry
            Assert-Check ((Ui-Text 'WebhookDelivery') -eq '尚无投递') 'Enable created a delivery'
            Mark 'retry-enabled'

            if ($Phase -eq 'RetryRevoke') {
                Invoke-Incident -KeepWaiting
                Open-Settings
                Assert-Policy $true
                Mark 'retry-backoff'
                Invoke-Id 'WebhookRevoke'
                Wait-Status '已撤销，正在清理'
                Assert-Check (!(Is-Enabled 'WebhookEnable') -and !(Is-Enabled 'WebhookRetry')) 'Enable was admitted before old delivery cleanup'
                Mark 'retry-revoked'
                Wait-Status '已撤销'
                Wait-Delivery '投递 · 事件 1 · HTTP 尝试 1 · *上次结果 host_cancelled*'
                $script:facts.revokedDelivery = Ui-Text 'WebhookDelivery'
                Assert-RetryOff
                Assert-EmptyAddress '已撤销'
                Set-Address $Address
                Invoke-Id 'WebhookEnable'
                Wait-Status '已启用 · 第 2 代'
                Assert-Policy $false
                Mark 'retry-reenabled'
                Select-Item 'Controlled visual recovery'
                Stop-Incident
                Invoke-Incident $TargetHwnd2
                Open-Settings
                Assert-Policy $false
                Wait-Delivery '投递 · 事件 1 · HTTP 尝试 1 · *上次结果 http_rejected*'
                $script:facts.delivery = Ui-Text 'WebhookDelivery'
                Mark 'retry-new-incident'
            } else {
                Invoke-Incident
                Open-Settings
                Assert-Policy $retry
                $pattern = switch ($Phase) {
                    { $_ -in 'RetryOn','RestartBefore' } { '投递 · 事件 1 · HTTP 尝试 2 · 成功 1 · *上次结果 success (204)' }
                    'RetryLimit' { '投递 · 事件 1 · HTTP 尝试 3 · *重试次数耗尽 1 · 总预算耗尽 0 · 上次结果 retry_exhausted (503)' }
                    'RetryBudget' { '投递 · 事件 1 · HTTP 尝试 1 · *重试次数耗尽 0 · 总预算耗尽 1 · 上次结果 budget_exhausted (503)' }
                    default { '投递 · 事件 1 · HTTP 尝试 1 · *上次结果 http_rejected (503)' }
                }
                Wait-Delivery $pattern
                $script:facts.delivery = Ui-Text 'WebhookDelivery'
                Mark 'retry-incident'
            }
        }
    }
    Set-Content -LiteralPath (Join-Path $MarksDirectory 'script-report.json') -Value ($script:facts | ConvertTo-Json -Depth 6)
    $exitCode = 0
    Write-Output "WEBHOOK SETTINGS UI $Phase completed with real controls."
}
catch {
    $script:facts.error = $_.ToString()
    $script:facts.scriptStack = $_.ScriptStackTrace
    try {
        $script:facts.status = Ui-Text 'WebhookStatus'
        $script:facts.delivery = Ui-Text 'WebhookDelivery'
        $script:facts.enableEnabled = Is-Enabled 'WebhookEnable'
        $script:facts.revokeEnabled = Is-Enabled 'WebhookRevoke'
        $script:facts.names = @($script:window.FindAll($scope,[System.Windows.Automation.Condition]::TrueCondition) |
            ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -Unique -First 120)
    } catch { }
    Set-Content -LiteralPath (Join-Path $MarksDirectory 'script-report.json') -Value ($script:facts | ConvertTo-Json -Depth 6)
    Write-Error -ErrorAction Continue "$($script:facts.error) $($script:facts.scriptStack)"
}
exit $exitCode
