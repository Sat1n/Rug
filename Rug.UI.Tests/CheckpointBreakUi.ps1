param([int]$AppProcessId, [long]$TargetHwnd, [string]$SignalDirectory)
$ErrorActionPreference = 'Stop'
$Step = $env:RUG_CHECKPOINT_STEP_PROBE -eq '1'
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class CheckpointBreakUiNative {
 [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L,T,R,B; }
 [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
 [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
 [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
 [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x,int y,int w,int h,uint flags);
 [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
 public static void MoveSoftware(int x,int y) {
  int left=GetSystemMetrics(76), top=GetSystemMetrics(77), width=GetSystemMetrics(78), height=GetSystemMetrics(79);
  mouse_event(0xC001,(uint)((long)(x-left)*65535/(width-1)),(uint)((long)(y-top)*65535/(height-1)),0,(UIntPtr)0x52554749);
 }
 public static void MouseDownSoftware() { mouse_event(2, 0, 0, 0, (UIntPtr)0x52554749); }
 public static void MouseUpSoftware() { mouse_event(4, 0, 0, 0, (UIntPtr)0x52554749); }
 [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
}
'@

function Get-MainWindow {
 $cond = [System.Windows.Automation.AndCondition]::new(
  [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $AppProcessId),
  [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ClassNameProperty, 'WinUIDesktopWin32WindowClass')
 )
 $watch = [Diagnostics.Stopwatch]::StartNew()
 while ($watch.Elapsed.TotalSeconds -lt 15) {
  $w = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
  if ($null -ne $w) { return $w }
  Start-Sleep -Milliseconds 50
 }
 throw "Unable to locate WinUIDesktopWin32WindowClass for PID $AppProcessId"
}

function Find-ByName($name) {
 $roots = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
  [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $AppProcessId))
 foreach ($root in $roots) {
  $found = $root.FindFirst([System.Windows.Automation.TreeScope]::Subtree,
   [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $name))
  if ($null -ne $found) { return $found }
 }
 return $null
}

function Find-ById($id) {
 return $script:window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
  [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}

function Await-ByName($name, [double]$timeoutSec = 15) {
 $watch = [Diagnostics.Stopwatch]::StartNew()
 while ($watch.Elapsed.TotalSeconds -lt $timeoutSec) {
  $e = Find-ByName $name
  if ($null -ne $e) { return $e }
  Start-Sleep -Milliseconds 30
 }
 throw "Timed out waiting for element by name: $name"
}

function Await-ById($id, [double]$timeoutSec = 15) {
 $watch = [Diagnostics.Stopwatch]::StartNew()
 while ($watch.Elapsed.TotalSeconds -lt $timeoutSec) {
  $e = Find-ById $id
  if ($null -ne $e) { return $e }
  Start-Sleep -Milliseconds 30
 }
 throw "Timed out waiting for element by AutomationId: $id"
}

function Invoke-Element($e, [string]$label) {
 $watch = [Diagnostics.Stopwatch]::StartNew()
 while (-not $e.Current.IsEnabled -and $watch.Elapsed.TotalSeconds -lt 8) { Start-Sleep -Milliseconds 25 }
 if (-not $e.Current.IsEnabled) { throw "Element remained disabled: $label" }
 $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Select-NavItem($name) {
 (Await-ByName $name).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
}

function Await-IdNamePattern($id, $pattern, [double]$timeoutSec = 15) {
 $watch = [Diagnostics.Stopwatch]::StartNew()
 $last = ''
 while ($watch.Elapsed.TotalSeconds -lt $timeoutSec) {
  $e = Find-ById $id
  if ($null -ne $e) {
   $last = $e.Current.Name
   if ($last -match $pattern) { return $last }
  }
  Start-Sleep -Milliseconds 30
 }
 throw "Timed out waiting for AutomationId '$id' matching '$pattern' (last='$last')"
}

function Await-Highlight($textPattern, $expectedItemStatus, [double]$timeoutSec = 15) {
 $watch = [Diagnostics.Stopwatch]::StartNew()
 $lastText = ''
 $lastStatus = ''
 while ($watch.Elapsed.TotalSeconds -lt $timeoutSec) {
  $e = Find-ById 'HostCheckpointNodeHighlight'
  if ($null -ne $e) {
   $lastText = $e.Current.Name
   $lastStatus = $e.Current.ItemStatus
   if ($lastText -match $textPattern -and $lastStatus -eq $expectedItemStatus) {
    return @{ Text = $lastText; ItemStatus = $lastStatus }
   }
  }
  Start-Sleep -Milliseconds 30
 }
 throw "Timed out waiting for HostCheckpointNodeHighlight matching '$textPattern' / itemStatus='$expectedItemStatus' (lastText='$lastText', lastStatus='$lastStatus')"
}

function Await-SignalFile($path, [double]$timeoutSec = 20) {
 $watch = [Diagnostics.Stopwatch]::StartNew()
 while ($watch.Elapsed.TotalSeconds -lt $timeoutSec) {
  if (Test-Path -LiteralPath $path) { return }
  Start-Sleep -Milliseconds 30
 }
 throw "Timed out waiting for handshake file: $path"
}

try {
 $script:window = Get-MainWindow
 $mainHwnd = [IntPtr]$script:window.Current.NativeWindowHandle
 Write-Output "STAGE main_window hwnd=$mainHwnd"
 $null = Await-ByName '监控中 · Checkpoint break probe'
 Write-Output "STAGE plugin_ready"

 # Bind target green diagnostic window in DevTools
 Select-NavItem '开发工具'
 $null = [CheckpointBreakUiNative]::SetThreadDpiAwarenessContext([IntPtr](-4))
 $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
 $null = [CheckpointBreakUiNative]::SetWindowPos([IntPtr]$TargetHwnd, [IntPtr](-1), $screen.Right - 620, $screen.Top + 80, 600, 400, 0x10)
 $crosshair = Await-ByName 'Window crosshair'
 $null = [CheckpointBreakUiNative]::SetForegroundWindow($mainHwnd)
 Start-Sleep -Milliseconds 120
 $rect = $crosshair.Current.BoundingRectangle
 Write-Output "STAGE crosshair_drag rect=$rect"
 [CheckpointBreakUiNative]::MoveSoftware([int]($rect.X + $rect.Width / 2), [int]($rect.Y + $rect.Height / 2))
 [CheckpointBreakUiNative]::MouseDownSoftware()
 Start-Sleep -Milliseconds 100
 $targetRect = [CheckpointBreakUiNative+Rect]::new()
 if (-not [CheckpointBreakUiNative]::GetWindowRect([IntPtr]$TargetHwnd, [ref]$targetRect)) { throw 'Target window unavailable' }
 [CheckpointBreakUiNative]::MoveSoftware($targetRect.L + 100, $targetRect.T + 100)
 Start-Sleep -Milliseconds 100
 [CheckpointBreakUiNative]::MouseUpSoftware()
 $null = Await-ByName '已绑定，见上方窗口信息卡片'
 $hex = '0x' + $TargetHwnd.ToString('X')
 $null = Await-ByName $hex
 Write-Output "STAGE target_bound hwnd=$hex"

 # Switch to checkpoint_break_probe and start bound task
 Select-NavItem 'Checkpoint break probe'
 Invoke-Element (Await-ByName 'Start bound task') 'Start bound task'
 Invoke-Element (Await-ByName 'Allow permissions') 'Allow permissions'
 $null = Await-ByName '运行中'

 # Arm pause at next verified checkpoint while Running
 $readyStatus = Await-IdNamePattern 'HostCheckpointBreakStatus' '可在下一个已验证检查点暂停'
 $null = Await-Highlight '^未高亮 · ' 'inactive'
 Write-Output "STAGE armed_ready status='$readyStatus'"
 Invoke-Element (Await-ById 'HostPauseAtCheckpointButton') 'HostPauseAtCheckpointButton'
 $waitingStatus = Await-IdNamePattern 'HostCheckpointBreakStatus' '^等待检查点$'
 $waitHl = Await-Highlight '^未高亮 · 等待检查点$' 'inactive'
 $cancelBtn = Await-ById 'HostCancelCheckpointPauseButton'
 if (-not $cancelBtn.Current.IsEnabled) { throw 'Cancel checkpoint pause button not enabled while waiting' }
 Write-Output "STAGE waiting status='$waitingStatus'"
 Write-Output "STAGE highlight_waiting text='$($waitHl.Text)' itemStatus='$($waitHl.ItemStatus)'"

 # Wait for confirmed pause at panel-ready #1
 $pausedStatus = Await-IdNamePattern 'HostCheckpointBreakStatus' '^已暂停于节点\s+panel-ready\s+·\s+提交\s+#(\d+)$' 15
 if ($pausedStatus -notmatch '^已暂停于节点\s+(\S+)\s+·\s+提交\s+#(\d+)$') {
  throw "Unexpected paused status format: $pausedStatus"
 }
 $uiNode = $Matches[1]
 $uiSeq = $Matches[2]
 $null = Await-ByName '已暂停'
 $pausedHl1 = Await-Highlight "^已暂停 · $uiNode · #$uiSeq$" 'highlighted'
 if ($cancelBtn.Current.IsEnabled) { throw 'Cancel checkpoint pause button stayed enabled after pause confirmed' }
 $resumeBtn = Await-ByName 'Resume instance'
 if (-not $resumeBtn.Current.IsEnabled) { throw 'Existing Resume button not enabled at PausedAtNode' }
 Write-Output "STAGE paused_at_node node=$uiNode seq=$uiSeq status='$pausedStatus'"
 Write-Output "STAGE highlight_paused seq=$uiSeq text='$($pausedHl1.Text)' itemStatus='$($pausedHl1.ItemStatus)'"

 # Handshake: let harness assert BEFORE=1, AFTER=0 live while paused
 [System.IO.File]::WriteAllText((Join-Path $SignalDirectory 'paused.signal'), "$uiNode#$uiSeq", [System.Text.UTF8Encoding]::new($false))
 Await-SignalFile (Join-Path $SignalDirectory 'paused-verified.signal')

 # Confirm UI is still paused right before clicking Resume
 $stillPaused = (Await-ById 'HostCheckpointBreakStatus').Current.Name
 if ($stillPaused -ne $pausedStatus) { throw "Status drifted while paused: '$stillPaused' vs '$pausedStatus'" }

 if ($Step) {
  foreach ($nextSequence in 2, 3) {
   Invoke-Element (Await-ById 'HostStepCheckpointButton') 'HostStepCheckpointButton'
   $stepping = Await-IdNamePattern 'HostCheckpointBreakStatus' '^步进中 · 等待检查点$'
   $stepHl = Await-Highlight '^未高亮 · 步进中$' 'inactive'
   Write-Output "STAGE stepping target=$nextSequence status='$stepping'"
   Write-Output "STAGE highlight_stepping target=$nextSequence text='$($stepHl.Text)' itemStatus='$($stepHl.ItemStatus)'"
   $nodeStatus = Await-IdNamePattern 'HostCheckpointBreakStatus' "^已暂停于节点 panel-ready · 提交 #$nextSequence$"
   $nodeHl = Await-Highlight "^已暂停 · panel-ready · #$nextSequence$" 'highlighted'
   Write-Output "STAGE stepped seq=$nextSequence status='$nodeStatus'"
   Write-Output "STAGE highlight_paused seq=$nextSequence text='$($nodeHl.Text)' itemStatus='$($nodeHl.ItemStatus)'"
   [IO.File]::WriteAllText((Join-Path $SignalDirectory "step-$nextSequence.signal"), $nodeStatus)
   Await-SignalFile (Join-Path $SignalDirectory "step-$nextSequence-verified.signal")
  }
 }

 # Explicit user Resume via existing Resume button
 Invoke-Element $resumeBtn 'Resume instance'
 $null = Await-ByName '运行中'
 $postResumeStatus = Await-IdNamePattern 'HostCheckpointBreakStatus' '可在下一个已验证检查点暂停'
 $resumeHl = Await-Highlight '^未高亮 · ' 'inactive'
 Write-Output "STAGE resumed status='$postResumeStatus'"
 Write-Output "STAGE highlight_resumed text='$($resumeHl.Text)' itemStatus='$($resumeHl.ItemStatus)'"

 # Handshake: let harness assert AFTER=1 and preserved locals live before Stop
 [System.IO.File]::WriteAllText((Join-Path $SignalDirectory 'resumed.signal'), 'ok', [System.Text.UTF8Encoding]::new($false))
 Await-SignalFile (Join-Path $SignalDirectory 'after-verified.signal')

 # Clean stop via existing Stop button
 Invoke-Element (Await-ByName 'Stop instance') 'Stop instance'
 $null = Await-ByName '无运行实例'
 $null = Await-Highlight '^未高亮 · 无已暂停检查点$' 'inactive'
 Write-Output "CHECKPOINT_BREAK_UI_PASS node=$uiNode seq=$uiSeq status='$pausedStatus'"
}
catch {
 Write-Error $_
 exit 1
}
