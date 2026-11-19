[CmdletBinding()]
param(
    [switch]$Live,
    [switch]$ManualUiActions,
    [switch]$ManualStopAndRevoke,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
if (!$Live) {
    Write-Output 'Opt in with -Live -Configuration Debug|Release -OutputDirectory <new directory>. Runs owned Windows desktop fixtures.'
    return
}
if (!$OutputDirectory) { throw 'Choose a new output directory.' }
$root = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $root) { throw 'Output directory already exists.' }
$null = New-Item -ItemType Directory -Path $root
$repo = Split-Path $PSScriptRoot
$appExe = Join-Path $repo "Rug.UI/bin/x64/$Configuration/net10.0-windows10.0.22621.0/win-x64/Rug.UI.exe"
$clientExe = Join-Path $repo "Rug.Mcp.Bridge.Tests/bin/x64/$Configuration/net10.0/Rug.Mcp.Bridge.Tests.exe"
$descriptorRoot = Join-Path $root 'descriptors'
$traceRoot = Join-Path $root 'traces'
$installation = Join-Path $root 'plugins/mcp_ui_probe'
$null = New-Item -ItemType Directory -Path $installation
@{ id='mcp_ui_probe'; name='MCP isolated probe'; version='1.0.0'; entry='main.lua'; targetProcess='none'; permissions=@('timer') } |
    ConvertTo-Json | Set-Content -LiteralPath "$installation/manifest.json" -Encoding utf8
@{ type='Page'; id='root'; children=@(@{type='ButtonCard';id='start';title='Start MCP test run';command='host.start_windowless'}) } |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$installation/ui.json" -Encoding utf8
'function on_tick() rug.sleep(1000) end' | Set-Content -LiteralPath "$installation/main.lua" -Encoding utf8

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$ae = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]::Descendants
$owned = [Collections.Generic.List[object]]::new()
$report = [ordered]@{configuration=$Configuration; scenarios=[ordered]@{}; passed=$false; processes=[ordered]@{}}
$app = $null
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
function New-Owned([string]$name, [string]$exe, [string[]]$arguments, [hashtable]$environment=@{}) {
    $psi = [Diagnostics.ProcessStartInfo]::new($exe)
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    foreach ($arg in $arguments) { $psi.ArgumentList.Add($arg) }
    foreach ($item in $environment.GetEnumerator()) { $psi.Environment[$item.Key]=$item.Value }
    $proc = [Diagnostics.Process]::Start($psi)
    $item = [pscustomobject]@{Name=$name; Process=$proc; Err=$proc.StandardError.ReadToEndAsync(); Out=$null; Lines=[Collections.Generic.List[string]]::new()}
    $owned.Add($item)
    return $item
}
function Read-Child($child, [int]$seconds=20) {
    $line = $child.Process.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($seconds)).GetAwaiter().GetResult()
    if ($null -eq $line) { throw "Missing output from $($child.Name)" }
    $child.Lines.Add($line)
    return $line
}
function Send-Child($child, [string]$line) {
    $child.Process.StandardInput.WriteLine($line)
    Read-Child $child
}
function Complete-Child($child, [int]$expected) {
    Assert-Check ($child.Process.WaitForExit(15000)) "$($child.Name) did not exit naturally"
    Assert-Check ($child.Process.ExitCode -eq $expected) "$($child.Name) exit $($child.Process.ExitCode), expected $expected"
}
function Find-Ui([string]$value, [switch]$id, $controlType=$null) {
    $property = if ($id) {$ae::AutomationIdProperty} else {$ae::NameProperty}
    $condition = [System.Windows.Automation.PropertyCondition]::new($property,$value)
    if ($controlType) {
        $condition = [System.Windows.Automation.AndCondition]::new($condition,
            [System.Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,$controlType))
    }
    $script:window.FindFirst($scope, $condition)
}
function Find-Label([scriptblock]$predicate) {
    $script:window.FindAll($scope,[System.Windows.Automation.Condition]::TrueCondition) |
        Where-Object { $_.Current.Name -and (& $predicate $_.Current.Name) } | Select-Object -First 1
}
function Invoke-Ui([string]$value, [switch]$id) {
    $element = Wait-For "enabled $value" {
        $found=Find-Ui $value -Id:$id -ControlType ([System.Windows.Automation.ControlType]::Button)
        if ($found -and $found.Current.IsEnabled) {$found}
    }
    if ($element.Current.IsOffscreen -and (Find-Ui McpSettingsScroll -Id)) {
        $scroll=(Find-Ui McpSettingsScroll -Id).GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        $scroll.SetScrollPercent(-1,100)
        $null=Wait-For "visible $value" { !$element.Current.IsOffscreen }
    }
    if ($element.Current.IsKeyboardFocusable) { $element.SetFocus() }
    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Select-Ui([string]$value, [switch]$id) {
    $element = Wait-For $value { Find-Ui $value -Id:$id }
    $element.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
}
function Select-Combo([string]$id, [scriptblock]$matchLabel) {
    $element = Wait-For $id { Find-Ui $id -Id }
    $pattern = $element.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $pattern.Expand()
    $entry = Wait-For "option in $id" { Find-Label $matchLabel }
    $entry.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if ($pattern.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded) { $pattern.Collapse() }
    $null = Wait-For "selected option in $id" {
        $selection = $element.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
        $selection | Where-Object { & $matchLabel $_.Current.Name } | Select-Object -First 1
    }
}
function Ui-Text([string]$id) { (Find-Ui $id -Id).Current.Name }
function Show-ManualAction([string]$message) {
    Write-Host $message
    Set-Content -LiteralPath (Join-Path $root 'manual-action.txt') -Value "$($app.Process.Id) $message" -Encoding utf8
}
function New-Grant {
    $launchBox = Find-Ui McpLaunch -Id
    $previous = if ($launchBox) {$launchBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value}
    if ($ManualUiActions) {
        Show-ManualAction '请在测试 WinUI 点击「创建连接」。验收会继续检查选中范围和启动参数。'
    } else { Invoke-Ui McpCreate -Id }
    $launchText = Wait-For 'client launch JSON' {
        $text = Find-Ui McpLaunch -Id
        if ($text) {
            $value=$text.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
            if ($value -and $value -ne $previous -and (Test-Path -LiteralPath (($value | ConvertFrom-Json).args[0]))) { $value }
        }
    }
    $launch = $launchText | ConvertFrom-Json
    Assert-Check ($launch.args.Count -eq 1 -and $launch.command -eq [IO.Path]::GetFullPath((Join-Path (Split-Path $appExe) 'mcp-relay/Rug.Mcp.Relay.exe'))) 'Unexpected client launch command'
    # Read descriptor IDs only into evidence. The credential is never copied into a report or log.
    $info = & $clientExe --winui-describe $launch.args[0] | ConvertFrom-Json
    Assert-Check ($LASTEXITCODE -eq 0) 'Cannot read owned descriptor identity'
    Assert-Check ((Ui-Text McpHostIdentity) -eq $info.hostInstanceId) 'Descriptor did not identify the owned WinUI host'
    [pscustomobject]@{Exe=$launch.command; Path=$launch.args[0]; Host=$info.hostInstanceId; Id=$info.connectionId}
}
function Join-Grant($name,$grant) {
    $client = New-Owned $name $clientExe @('--winui-client',$grant.Exe,$grant.Path)
    $tools = (Read-Child $client) | ConvertFrom-Json
    Assert-Check (($tools -join ',') -eq 'rug_get_instance,rug_list_instances,rug_list_plugins') 'Unexpected MCP tools'
    $null = Wait-For 'consumed descriptor removed' { !(Test-Path -LiteralPath $grant.Path) }
    return $client
}
function Short-Id($id) { ([guid]$id).ToString('N').Substring(0,8) }
try {
    $app = New-Owned 'winui' $appExe @() @{
        RUG_PLUGINS_ROOT = (Join-Path $root 'plugins'); RUG_MCP_DESCRIPTOR_ROOT=$descriptorRoot
        RUG_ANOMALY_ROOT = (Join-Path $root 'incidents'); RUG_CHECKPOINT_ROOT=(Join-Path $root 'checkpoints')
        RUG_TRACE_ROOT=$traceRoot; RUG_TRACE_DISABLED='0'
        Logging__LogLevel__Default='Warning'; RUG_UI_ACTION_DIAGNOSTICS='1'
    }
    $app.Out = $app.Process.StandardOutput.ReadToEndAsync()
    $handle=Wait-For 'owned WinUI window' {
        $app.Process.Refresh()
        if ($app.Process.HasExited) { throw 'Owned WinUI exited before readiness' }
        if ($app.Process.MainWindowHandle -ne [IntPtr]::Zero) { $app.Process.MainWindowHandle }
    }
    $script:window=$ae::FromHandle($handle)
    $script:window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).
        SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
    $null=Wait-For 'isolated plugin' { Find-Ui 'MCP isolated probe' }
    Select-Ui HostSettings -Id
    $null=Wait-For 'default MCP settings' { Find-Ui McpHostIdentity -Id }
    Assert-Check ((Ui-Text McpHostIdentity) -eq '尚未创建连接' -and !(Test-Path -LiteralPath $descriptorRoot) -and !(Find-Ui McpCreate -Id).Current.IsEnabled) 'Default created or selected a grant'
    $report.scenarios.default='PASS'
    Select-Ui 'MCP isolated probe'
    Invoke-Ui 'Start MCP test run'
    $event=Wait-For 'first run identity' {
        $allow=Find-Ui 'Allow permissions'
        if ($allow -and $allow.Current.IsEnabled) { $allow.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
        Find-Label {param($name) $name -match '^运行中 · [0-9a-f]{8}$'}
    }
    $firstShort=$event.Current.Name.Split(' ')[-1]
    Invoke-Ui 'Start MCP test run'
    $event=Wait-For 'second run identity' {Find-Label {param($name) $name -match '^运行中 · [0-9a-f]{8}$' -and !$name.EndsWith($firstShort)}}
    $secondShort=$event.Current.Name.Split(' ')[-1]
    Select-Ui HostSettings -Id
    Select-Combo McpScopes {param($name) $name -eq 'MCP isolated probe · 1.0.0 · 插件安装'}
    $expired = New-Grant
    $expiryCheck = New-Owned 'expired-client' $clientExe @('--winui-expiry',$expired.Exe,$expired.Path,(Join-Path $root 'expiry-copy.json'))
    Assert-Check ((Read-Child $expiryCheck) -eq 'copied') 'Expiry endpoint snapshot was not retained'
    $install=New-Grant
    Assert-Check ($install.Id -ne $expired.Id -and $install.Host -eq $expired.Host) 'Install grant identity changed hosts'
    $clientInstall=Join-Grant 'install-client' $install
    $plugins=(Send-Child $clientInstall 'plugins' | ConvertFrom-Json).items
    $runs=(Send-Child $clientInstall 'instances' | ConvertFrom-Json).items
    Assert-Check ($plugins.Count -eq 1 -and $plugins[0].pluginId -eq 'mcp_ui_probe' -and $plugins[0].version -eq '1.0.0' -and $runs.Count -eq 2) 'Install grant did not read the active production catalog and scheduler'
    $first=($runs | Where-Object {(Short-Id $_.identity.instanceId) -eq $firstShort}).identity
    $second=($runs | Where-Object {(Short-Id $_.identity.instanceId) -eq $secondShort}).identity
    Assert-Check ($first -and $second -and !$first.targetBindingId -and !$second.targetBindingId -and $first.runGeneration -ne $second.runGeneration) 'Client identities did not match WinUI'
    $report.scenarios.install=@{host=$install.Host; identities=@($first,$second); effectivePlugin=$plugins[0]}
    foreach ($denied in 'rug_start','rug_stop','rug_grant') {
        Assert-Check ((Send-Child $clientInstall "deny $denied") -eq 'rejected') 'Unexpected control access'
    }

    Select-Combo McpScopes {param($name) $name -like "MCP isolated probe · 1.0.0 · $firstShort · g$($first.runGeneration)*"}
    $exact=New-Grant
    $clientExact=Join-Grant 'exact-client' $exact
    $visible=(Send-Child $clientExact 'instances' | ConvertFrom-Json).items
    Assert-Check ($visible.Count -eq 1 -and $visible[0].identity.instanceId -eq $first.instanceId) 'Exact client saw a sibling'
    $point=Send-Child $clientExact "get $($first.instanceId) $($first.runGeneration)" | ConvertFrom-Json
    Assert-Check ($point.identity.runGeneration -eq $first.runGeneration -and $point.status -eq 'Running') 'Exact query failed'
    $report.scenarios.exact='PASS'
    Select-Ui 'MCP isolated probe'
    Select-Combo HostInstancePicker {param($name) $name -eq "运行 #$($first.runGeneration)"}
    if ($ManualUiActions -or $ManualStopAndRevoke) {
        Show-ManualAction "请在测试 WinUI 点击底部「停止」，停止已选中的运行 #$($first.runGeneration)。"
    } else { Invoke-Ui StopInstanceButton -Id }
    $null=Wait-For 'target run removed' {
        $reply=Send-Child $clientExact "get $($first.instanceId) $($first.runGeneration)" | ConvertFrom-Json
        $reply.error -eq 'NotFound'
    } $(if ($ManualUiActions -or $ManualStopAndRevoke) {60} else {20})
    $other=(Send-Child $clientInstall 'instances' | ConvertFrom-Json).items
    Assert-Check ($other.Count -eq 1 -and $other[0].identity.instanceId -eq $second.instanceId) 'Stop removed another instance'
    $report.scenarios.runChanged='PASS'

    Select-Ui HostSettings -Id
    $exactShort=Short-Id $exact.Id
    Select-Combo McpGrants {param($name) $name -like "已连接 · * · $exactShort"}
    if ($ManualUiActions -or $ManualStopAndRevoke) {
        Show-ManualAction "请在测试 WinUI 设置页点击「撤销所选连接」，选中连接尾标识 $exactShort。"
    } else { Invoke-Ui McpRevoke -Id }
    $null=Wait-For 'revoke acknowledged by the settings page' { (Ui-Text McpStatus) -eq "已撤销连接 · $exactShort" } $(if ($ManualUiActions -or $ManualStopAndRevoke) {60} else {20})
    Assert-Check ((Read-Child $clientExact) -eq 'relay-exit:0') 'Revoked relay stayed active'
    Complete-Child $clientExact 0
    $other=(Send-Child $clientInstall 'instances' | ConvertFrom-Json).items
    Assert-Check ($other.Count -eq 1 -and $other[0].identity.instanceId -eq $second.instanceId -and !(Test-Path -LiteralPath $exact.Path)) 'Revocation affected the surviving connection or run'
    $report.scenarios.revoke='PASS'

    $expiredShort=Short-Id $expired.Id
    # Select by immutable row ID before waiting on a render. Descriptor deletion can
    # precede the terminal snapshot. Opening the dropdown in that gap races its refresh.
    Select-Combo McpGrants {param($name) $name -like "* · $expiredShort"}
    $null=Wait-For 'expired descriptor cleanup' { !(Test-Path -LiteralPath $expired.Path) } 70
    $null=Wait-For 'expired connection row updated' {
        $picker=Find-Ui McpGrants -Id
        $selected=$picker.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
        $selected | Where-Object { $_.Current.Name -like "已过期 · * · $expiredShort" } | Select-Object -First 1
    }
    Assert-Check ((Send-Child $expiryCheck 'late') -eq 'relay-exit:1') 'Expired credential still connected'
    Complete-Child $expiryCheck 0
    $report.scenarios.expiry='PASS'

    Select-Combo McpScopes {param($name) $name -eq 'MCP isolated probe · 1.0.0 · 插件安装'}
    $pending=New-Grant
    Assert-Check (Test-Path -LiteralPath $pending.Path) 'Pending shutdown fixture missing'
    Assert-Check ($app.Process.CloseMainWindow()) 'WinUI close was not accepted'
    Assert-Check ((Read-Child $clientInstall) -eq 'relay-exit:0') 'Host close did not stop relay'
    Complete-Child $clientInstall 0
    Complete-Child $app 0
    $shutdown=$app.Out.GetAwaiter().GetResult()
    Assert-Check ($shutdown.IndexOf('shutdown:complete:mcp') -ge 0 -and
        $shutdown.IndexOf('shutdown:complete:mcp') -lt $shutdown.IndexOf('shutdown:start:scheduler') -and
        $shutdown.Contains('shutdown:complete:container') -and !(Test-Path -LiteralPath $pending.Path)) 'Bridge drain or shutdown order not confirmed'
    $summaries=@(Get-ChildItem -LiteralPath $traceRoot -Filter '*.summary' | ForEach-Object {(Get-Content $_.FullName -Raw | ConvertFrom-Json).payload} | Where-Object {$_.run})
    foreach ($id in @($first,$second)) {
        $summary=$summaries | Where-Object {$_.run.instanceId -eq $id.instanceId}
        Assert-Check ($summary -and $summary.run.runGeneration -eq $id.runGeneration -and $summary.run.targetBindingId -eq $id.targetBindingId -and
            $summary.runCleanupCompleted -and $summary.cleanupSucceeded -and $summary.actualWorkOutstanding -eq 0) 'Live identity or cleanup did not match owning WinUI traces'
    }
    $report.scenarios.shutdown='PASS'
    $report.passed=$true
}
catch {
    $report.error=$_.ToString()
    $report.scriptStack=$_.ScriptStackTrace
    if ($script:window) {
        try {
            $report.mcpStatus = Ui-Text McpStatus
            $stopButton = Find-Ui StopInstanceButton -Id
            if ($stopButton) {
                $report.stopUi = @{name=$stopButton.Current.Name; enabled=$stopButton.Current.IsEnabled; controlType=$stopButton.Current.ControlType.ProgrammaticName}
            }
            $report.pendingDescriptorCount = @(Get-ChildItem -LiteralPath $descriptorRoot -Filter '*.json' -ErrorAction SilentlyContinue).Count
            $grantPicker = Find-Ui McpGrants -Id
            if ($grantPicker) {
                $report.selectedGrantLabel = @($grantPicker.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).
                    Current.GetSelection() | ForEach-Object { $_.Current.Name })
            }
            $report.visibleAutomationIds = @($script:window.FindAll($scope,[System.Windows.Automation.Condition]::TrueCondition) |
                ForEach-Object {$_.Current.AutomationId} | Where-Object {$_} | Select-Object -Unique -First 150)
        } catch { }
    }
    Write-Error -ErrorAction Continue "$($report.error) $($report.scriptStack)"
}
finally {
    if ($app -and !$app.Process.HasExited) { $null=$app.Process.CloseMainWindow(); $null=$app.Process.WaitForExit(8000) }
    foreach ($child in $owned) {
        $forced=$false
        if ($child.Name -ne 'winui' -and !$child.Process.HasExited) {
            $child.Process.StandardInput.Close()
            $null = $child.Process.WaitForExit(2000)
        }
        if (!$child.Process.HasExited) {
            $child.Process.Kill($true)
            $child.Process.WaitForExit()
            $forced=$true
        }
        $report.processes[$child.Name]=@{exitCode=$child.Process.ExitCode; forcedCleanup=$forced}
        $stdout=if ($child.Out) {$child.Out.GetAwaiter().GetResult()} else {$child.Lines}
        $stdout | Set-Content -LiteralPath (Join-Path $root "$($child.Name).stdout.log") -Encoding utf8
        $child.Err.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $root "$($child.Name).stderr.log") -Encoding utf8
        $child.Process.Dispose()
    }
    $report | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $root 'report.json') -Encoding utf8
}
if (!$report.passed) { exit 1 }
Write-Output "$Configuration WinUI MCP scenarios passed. Evidence: $root"
