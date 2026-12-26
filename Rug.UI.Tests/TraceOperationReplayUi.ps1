param(
    [Parameter(Mandatory = $true)][int]$AppProcessId,
    [Parameter(Mandatory = $true)][string]$TraceRoot,
    [Parameter(Mandatory = $true)][string]$SessionId,
    [Parameter(Mandatory = $true)][string]$TraceId,
    [Parameter(Mandatory = $true)][string]$OperationId,
    [Parameter(Mandatory = $true)][string]$ExpectedReason,
    [Parameter(Mandatory = $true)][string]$CliPath,
    [Parameter(Mandatory = $true)][string]$ReportPath,
    [Parameter(Mandatory = $true)][string]$CliJsonPath
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

function Get-AppRoots {
    return [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
        [System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $AppProcessId),
            [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::ClassNameProperty, 'WinUIDesktopWin32WindowClass')))
}

function Find-Ui([string]$value, [bool]$byId = $false) {
    $prop = if ($byId) { [System.Windows.Automation.AutomationElement]::AutomationIdProperty } else { [System.Windows.Automation.AutomationElement]::NameProperty }
    foreach ($root in (Get-AppRoots)) {
        $el = $root.FindFirst([System.Windows.Automation.TreeScope]::Subtree,
            [System.Windows.Automation.PropertyCondition]::new($prop, $value))
        if ($null -ne $el) { return $el }
    }
    return $null
}

function Wait-For([scriptblock]$action, [string]$label, [double]$timeoutSec = 20) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        $res = & $action
        if ($null -ne $res -and $res -ne $false) { return $res }
        Start-Sleep -Milliseconds 40
    }
    throw "Timed out waiting for: $label"
}

function Invoke-Btn([string]$value, [bool]$byId = $false, [string]$label = '') {
    if (-not $label) { $label = $value }
    $el = Wait-For { Find-Ui $value $byId } "find $label"
    Wait-For { $el.Current.IsEnabled } "enabled $label" | Out-Null
    $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    return $el
}

function Select-ListItemWithScroll($listEl, [string]$pattern, [string]$label) {
    # Wait for at least one ListItem to materialize inside the virtualized ListView.
    Wait-For {
        $listEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))
    } "$label items populated" 10 | Out-Null

    $seenSample = New-Object System.Collections.Generic.List[string]
    for ($step = 0; $step -lt 60; $step++) {
        $items = $listEl.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))
        foreach ($it in $items) {
            $name = $it.Current.Name
            if ($seenSample.Count -lt 8 -and -not [string]::IsNullOrEmpty($name)) { $seenSample.Add($name) }
            if ($name -match $pattern) {
                $it.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                return $name
            }
        }
        try {
            $scroll = $listEl.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
            if (-not $scroll.Current.VerticallyScrollable -or $scroll.Current.VerticalScrollPercent -ge 99.5) { break }
            $nextPct = [Math]::Min(100.0, $scroll.Current.VerticalScrollPercent + 8.0)
            $scroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, $nextPct)
            Start-Sleep -Milliseconds 120
        } catch {
            break
        }
    }
    $rect = $listEl.Current.BoundingRectangle
    throw "Unable to find list item matching '$pattern' in $label (rect=$([int]$rect.Width)x$([int]$rect.Height), sample=$($seenSample -join ' | '))"
}

function Invoke-RugCli([string[]]$cliArgs) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $CliPath
    $psi.WorkingDirectory = Split-Path $CliPath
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

function Parse-StepDetail([string]$detailText) {
    $marker = '--- 原始事件详情（只读核对） ---'
    $idx = $detailText.IndexOf($marker, [StringComparison]::Ordinal)
    if ($idx -lt 0) { throw "Detail missing raw JSON marker: $detailText" }
    $header = $detailText.Substring(0, $idx)
    $rawJson = $detailText.Substring($idx + $marker.Length).Trim()
    $ev = $rawJson | ConvertFrom-Json
    return @{ header = $header; ev = $ev }
}

# 1. Open Trace Viewer from MainWindow
Invoke-Btn 'Open trace viewer' $false 'Open trace viewer' | Out-Null
Wait-For { $s = Find-Ui 'Trace integrity' $true; if ($s -and $s.Current.Name -match '请选择') { return $s } } 'Trace catalog ready' | Out-Null

# 2. Select target trace file in Trace selection
$traceIdCompact = ([Guid]::Parse($TraceId)).ToString('N')
$traceList = Wait-For { Find-Ui 'Trace selection' $false } 'Trace selection'
$selectedTraceLabel = Select-ListItemWithScroll $traceList ("^文件.*controlled_visual.*" + $traceIdCompact) 'Trace selection'
$integrityStatus = Wait-For { $s = Find-Ui 'Trace integrity' $true; if ($s -and $s.Current.Name -match '^Valid') { return $s.Current.Name } } 'Valid trace integrity'

# Verify read-only viewer did not start any instance
if (-not (Find-Ui '无运行实例' $false)) {
    throw "Read-only viewer unexpectedly resurrected a running instance"
}

# 3. Select a ClickObserved event from the trace event list and enter Operation Replay
$eventList = Wait-For { Find-Ui 'Trace event list' $false } 'Trace event list'
$clickedEventLabel = Select-ListItemWithScroll $eventList 'ClickObserved' 'Trace event list'
$opStatusEl = Wait-For { Find-Ui 'TraceOperationStatus' $true } 'TraceOperationStatus'
Wait-For { $opStatusEl.Current.Name -match $OperationId } 'Candidate operationId status' | Out-Null

Invoke-Btn 'TraceViewOperationButton' $true 'View operation' | Out-Null
Wait-For { $opStatusEl.Current.Name -match ("操作回看（只读，仅移动选择）.*operationId=" + [Regex]::Escape($OperationId) + ".*第 1/") } 'Operation replay step 1' | Out-Null

# 4. Step through every single event of the operation in sequence order (including any LoadMore pages)
$detailEl = Wait-For { Find-Ui 'Trace incident detail' $false } 'Trace incident detail'
$nextBtn = Wait-For { Find-Ui 'TraceNextStepButton' $true } 'Next step button'
$prevBtn = Wait-For { Find-Ui 'TracePrevStepButton' $true } 'Prev step button'
$moreOpBtn = Wait-For { Find-Ui 'TraceMoreOperationButton' $true } 'Load more operation button'

$uiSteps = New-Object System.Collections.Generic.List[object]
$stepNo = 0
while ($true) {
    $stepNo++
    $expectedPrefix = "第 $stepNo/"
    Wait-For { $opStatusEl.Current.Name.Contains($expectedPrefix) } "Operation status '$expectedPrefix'" | Out-Null
    $detailText = Wait-For {
        $v = $detailEl.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($v -and $v.Contains('--- 原始事件详情（只读核对） ---') -and $v.Contains($expectedPrefix)) { return $v }
        return $null
    } "Detail for step $stepNo"

    $parsed = Parse-StepDetail $detailText
    foreach ($requiredLabel in @('【轨迹完整性】Valid', '【业务结果】', '【授权决定】', '【源帧 ID】', '【验证帧 ID】', '【已记录坐标与坐标空间】', '【验证结论与拒绝原因】', '【调用方返回】', '【实际工作结束】', '【清理结果】')) {
        if (-not $parsed.header.Contains($requiredLabel)) {
            throw "Step $stepNo missing structured section '$requiredLabel'"
        }
    }

    $ev = $parsed.ev
    $valFrames = @()
    if ($null -ne $ev.Observation -and $null -ne $ev.Observation.ValidationFrames) {
        $valFrames = @($ev.Observation.ValidationFrames | ForEach-Object { [string]$_ })
    }
    $uiSteps.Add([ordered]@{
        step = $stepNo
        sequence = [long]$ev.Sequence
        kind = [string]$ev.Kind
        operationId = [string]$ev.OperationId
        status = if ($null -eq $ev.Status) { $null } else { [string]$ev.Status }
        error = if ($null -eq $ev.Error) { $null } else { [string]$ev.Error }
        reason = if ($null -eq $ev.Reason) { $null } else { [string]$ev.Reason }
        sourceFrameId = if ($null -ne $ev.Observation -and $null -ne $ev.Observation.FrameId) { [string]$ev.Observation.FrameId } else { $null }
        validationFrames = $valFrames
        clientPoint = if ($null -ne $ev.Observation -and $null -ne $ev.Observation.ClientPoint) { @{ x = [int]$ev.Observation.ClientPoint.X; y = [int]$ev.Observation.ClientPoint.Y } } else { $null }
        headerHasClientSpace = $parsed.header.Contains('目标窗口客户区物理像素（ClientPoint）')
        headerHasExpectedReason = $parsed.header.Contains($ExpectedReason)
        headerHasAuthAllowed = $parsed.header.Contains('decision=allowed')
    })

    if ($nextBtn.Current.IsEnabled) {
        $nextBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    } elseif ($moreOpBtn.Current.IsEnabled) {
        $moreOpBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    } else {
        break
    }
    if ($stepNo -gt 200) { throw "Unexpectedly exceeded 200 steps in operation replay" }
}

# Verify Previous Step button moves selection back cleanly by 1 step
$prevStepVerified = $false
if ($uiSteps.Count -ge 2) {
    Wait-For { $prevBtn.Current.IsEnabled } 'Prev step enabled at end' | Out-Null
    $prevBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $backPrefix = "第 $($uiSteps.Count - 1)/"
    Wait-For { $opStatusEl.Current.Name.Contains($backPrefix) } "Prev step moved to '$backPrefix'" | Out-Null
    $prevStepVerified = $true
}

# 5. Cross-verify against real rug.exe trace inspect --operation-id --json
$cliEvents = New-Object System.Collections.Generic.List[object]
$cursor = 0
$firstCliRaw = $null
while ($true) {
    $cliRes = Invoke-RugCli @('trace', 'inspect', '--root', $TraceRoot, '--session', $SessionId, '--trace', $TraceId, '--operation-id', $OperationId, '--after-sequence', $cursor.ToString(), '--limit', '100', '--json')
    if ($cliRes.exitCode -ne 0 -or -not [string]::IsNullOrEmpty($cliRes.stderr)) {
        throw "rug.exe trace inspect failed: exit=$($cliRes.exitCode) stderr='$($cliRes.stderr)' stdout='$($cliRes.stdout)'"
    }
    if ($null -eq $firstCliRaw) { $firstCliRaw = $cliRes.stdout }
    $doc = $cliRes.stdout | ConvertFrom-Json
    if ($doc.readStatus -ne 'Valid') { throw "CLI readStatus expected Valid, got '$($doc.readStatus)'" }
    foreach ($ce in $doc.events) { $cliEvents.Add($ce) }
    if ($doc.page.hasMore -and $null -ne $doc.page.nextSequence) {
        $cursor = [long]$doc.page.nextSequence
    } else {
        break
    }
}
[IO.File]::WriteAllText($CliJsonPath, $firstCliRaw, [Text.UTF8Encoding]::new($false))

if ($uiSteps.Count -ne $cliEvents.Count) {
    throw "UI step count ($($uiSteps.Count)) != CLI event count ($($cliEvents.Count))"
}

$sawExpectedReasonInHeader = $false
$sawAuthInHeader = $false
$sawClientSpaceInHeader = $false
for ($i = 0; $i -lt $uiSteps.Count; $i++) {
    $u = $uiSteps[$i]
    $c = $cliEvents[$i]
    if ($u.sequence -ne [long]$c.sequence -or $u.kind -ne [string]$c.kind) {
        throw "Step $($i+1) mismatch: UI=(#$($u.sequence) $($u.kind)) vs CLI=(#$($c.sequence) $($c.kind))"
    }
    $cFrame = if ($null -ne $c.observation -and $null -ne $c.observation.frameId) { [string]$c.observation.frameId } else { $null }
    if ($u.sourceFrameId -ne $cFrame) {
        throw "Step $($i+1) sourceFrameId mismatch: UI='$($u.sourceFrameId)' vs CLI='$cFrame'"
    }
    $cVals = @()
    if ($null -ne $c.observation -and $null -ne $c.observation.validationFrames) {
        $cVals = @($c.observation.validationFrames | ForEach-Object { [string]$_ })
    }
    if (($u.validationFrames -join ',') -ne ($cVals -join ',')) {
        throw "Step $($i+1) validationFrames mismatch: UI='$($u.validationFrames -join ',')' vs CLI='$($cVals -join ',')'"
    }
    $cStatus = if ($null -eq $c.status) { $null } else { [string]$c.status }
    $cReason = if ($null -eq $c.reason) { $null } else { [string]$c.reason }
    if ($u.status -ne $cStatus -or $u.reason -ne $cReason) {
        throw "Step $($i+1) status/reason mismatch: UI=($($u.status)/$($u.reason)) vs CLI=($cStatus/$cReason)"
    }
    if ($u.headerHasExpectedReason) { $sawExpectedReasonInHeader = $true }
    if ($u.headerHasAuthAllowed) { $sawAuthInHeader = $true }
    if ($u.headerHasClientSpace) { $sawClientSpaceInHeader = $true }
}

if (-not $sawExpectedReasonInHeader) { throw "Structured evidence header never showed expected reason '$ExpectedReason'" }
if (-not $sawAuthInHeader) { throw "Structured evidence header never showed authorization decision=allowed" }
if (-not $sawClientSpaceInHeader) { throw "Structured evidence header never showed ClientPoint coordinate space" }

# 6. Close TraceViewer window cleanly, then MainWindow cleanly via UIA WindowPattern
foreach ($root in (Get-AppRoots)) {
    if ($root.Current.Name -like 'Rug · 轨迹*') {
        $root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    }
}
Start-Sleep -Milliseconds 250
foreach ($root in (Get-AppRoots)) {
    try { $root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch {}
}

$report = [ordered]@{
    sessionId = $SessionId
    traceId = $TraceId
    operationId = $OperationId
    expectedReason = $ExpectedReason
    selectedTraceLabel = $selectedTraceLabel
    integrityStatus = $integrityStatus
    initialClickedEvent = $clickedEventLabel
    stepCount = $uiSteps.Count
    prevStepVerified = $prevStepVerified
    cliParityExact = $true
    sequences = @($uiSteps | ForEach-Object { $_.sequence })
    kinds = @($uiSteps | ForEach-Object { $_.kind })
    steps = $uiSteps
    passed = $true
}
[IO.File]::WriteAllText($ReportPath, ($report | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
Write-Output "REPLAY_UI_PASS op=$OperationId steps=$($uiSteps.Count) reason=$ExpectedReason prevStep=$prevStepVerified cliParity=exact"
