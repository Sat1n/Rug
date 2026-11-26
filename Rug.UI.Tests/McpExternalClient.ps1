[CmdletBinding()]
param(
    [switch]$Live,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [string]$OutputDirectory,
    [string]$InspectorRoot
)
$ErrorActionPreference = 'Stop'
if (!$Live) {
    Write-Output 'Opt in with -Live -Configuration Release -OutputDirectory <new directory>. Runs the owned WinUI host and external Inspector client.'
    return
}
if (!$OutputDirectory) { throw 'Choose a new output directory.' }
$root = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $root) { throw 'Output directory already exists.' }
$null = New-Item -ItemType Directory -Path $root

$repo = Split-Path $PSScriptRoot
. (Join-Path $PSScriptRoot 'McpExternalClient.Logic.ps1')
if (!$InspectorRoot) { $InspectorRoot = Join-Path $repo 'artifacts/4b02c-tools/inspector-2.13.0' }
$inspector = [IO.Path]::GetFullPath($InspectorRoot)
$package = Join-Path $inspector 'node_modules/@modelcontextprotocol/inspector'
$mcpdo = Join-Path $package 'clients/mcpdo/build/mcp-bin.js'
$node = (Get-Command node).Source
if (!(Test-Path -LiteralPath $mcpdo)) { throw 'Pinned MCP Inspector is not installed.' }
$inspectorVersion = (Get-Content -LiteralPath (Join-Path $package 'package.json') -Raw | ConvertFrom-Json).version
$nodeVersion = & $node --version

$appExe = Join-Path $repo "Rug.UI/bin/x64/$Configuration/net10.0-windows10.0.22621.0/win-x64/Rug.UI.exe"
$relay = Join-Path (Split-Path $appExe) 'mcp-relay/Rug.Mcp.Relay.exe'
$descriptorRoot = Join-Path $root 'descriptors'
$traceRoot = Join-Path $root 'traces'
$storage = Join-Path $root 'inspector-state'
$daemonDir = Join-Path $storage 'daemon'
$installationDir = Join-Path $root 'plugins/mcp_external_probe'
$null = New-Item -ItemType Directory -Path $installationDir
$pluginName = 'MCP external probe'
@{ id='mcp_external_probe'; name=$pluginName; version='1.0.0'; entry='main.lua'; targetProcess='none'; permissions=@('timer') } |
    ConvertTo-Json | Set-Content -LiteralPath "$installationDir/manifest.json" -Encoding utf8
@{ type='Page'; id='root'; children=@(@{type='ButtonCard';id='start';title='Start MCP test run';command='host.start_windowless'}) } |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$installationDir/ui.json" -Encoding utf8
'function on_tick() rug.sleep(1000) end' | Set-Content -LiteralPath "$installationDir/main.lua" -Encoding utf8

$env:MCP_STORAGE_DIR = $storage
$env:MCP_INSPECTOR_DAEMON_DIR = $daemonDir
$env:MCP_CATALOG_PATH = (Join-Path $storage 'mcp.json')

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$ae = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]::Descendants
$owned = [Collections.Generic.List[object]]::new()
$report = [ordered]@{
    unit='4B-02C'; configuration=$Configuration; startedAt=(Get-Date).ToString('o')
    inspector=@{ package='@modelcontextprotocol/inspector'; version=$inspectorVersion; client='mcpdo'; node=$nodeVersion }
    scenarios=[ordered]@{}; processes=[ordered]@{}; checks=[Collections.Generic.List[object]]::new()
    scenarioChecksPassed=$false; forcedCleanup=@(); passed=$false
}
$app = $null
$script:window = $null
$script:daemonOutcome = $null
$script:daemonStopAttempted = $false

function Assert-Check($condition, [string]$message) {
    if (!$condition) { throw $message }
}
function Add-Check([string]$name, [bool]$passed, $detail = $null) {
    $report.checks.Add([pscustomobject]@{name=$name; passed=$passed; detail=$detail})
    if (!$passed) { throw "Check failed: $name" }
}
function Wait-For([string]$label, [scriptblock]$operation, [int]$seconds=20) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalSeconds -lt $seconds) {
        $probeResult = & $operation
        if ($probeResult) { return $probeResult }
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out: $label"
}
function Start-Owned([string]$name, [string]$exe, [string[]]$arguments, [hashtable]$environment=@{}) {
    $psi = [Diagnostics.ProcessStartInfo]::new($exe)
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    foreach ($arg in $arguments) { $psi.ArgumentList.Add($arg) }
    foreach ($item in $environment.GetEnumerator()) { $psi.Environment[$item.Key]=$item.Value }
    $proc = [Diagnostics.Process]::Start($psi)
    $item = [pscustomobject]@{Name=$name; Process=$proc; Err=$proc.StandardError.ReadToEndAsync(); Out=$null; ForcedCleanup=$false}
    $owned.Add($item)
    return $item
}
function Invoke-Mcpdo([string[]]$arguments, [int]$timeoutSeconds=30) {
    $psi = [Diagnostics.ProcessStartInfo]::new($node)
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.ArgumentList.Add($mcpdo)
    foreach ($arg in $arguments) { $psi.ArgumentList.Add($arg) }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $proc = [Diagnostics.Process]::Start($psi)
    $proc.StandardInput.Close()
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    if (!$proc.WaitForExit($timeoutSeconds * 1000)) {
        $proc.Kill($true); $proc.WaitForExit()
        return [pscustomobject]@{ExitCode=-1; Out=$outTask.GetAwaiter().GetResult(); Err='mcpdo timed out'; Ms= $watch.ElapsedMilliseconds}
    }
    return [pscustomobject]@{ExitCode=$proc.ExitCode; Out=$outTask.GetAwaiter().GetResult(); Err=$errTask.GetAwaiter().GetResult(); Ms=$watch.ElapsedMilliseconds}
}
function Mcpdo([string]$label, [string[]]$arguments, [int]$timeoutSeconds=30) {
    $result = Invoke-Mcpdo $arguments $timeoutSeconds
    $line = "[mcpdo] $label exit=$($result.ExitCode) ms=$($result.Ms)"
    Add-Content -LiteralPath (Join-Path $root 'mcpdo.log') -Value $line -Encoding utf8
    if ($result.Out) { Add-Content -LiteralPath (Join-Path $root 'mcpdo.log') -Value $result.Out.TrimEnd() -Encoding utf8 }
    if ($result.Err) { Add-Content -LiteralPath (Join-Path $root 'mcpdo.log') -Value "STDERR: $($result.Err.TrimEnd())" -Encoding utf8 }
    return $result
}
function Mcp-Json([string]$label, [string[]]$arguments, [int]$timeoutSeconds=30) {
    $result = Mcpdo $label $arguments $timeoutSeconds
    $value=$null; $parsed=$false
    if ($result.Out -and $result.Out.TrimStart().StartsWith('{')) {
        try { $value=($result.Out | ConvertFrom-Json); $parsed=$true } catch { }
    }
    return [pscustomobject]@{ok=$parsed; exit=$result.ExitCode; value=$value; raw=$result.Out; error=$result.Err}
}
function Call-Tool([string]$connection, [string]$tool, $arguments) {
    $json = if ($null -eq $arguments) { '{}' } else { $arguments | ConvertTo-Json -Compress -Depth 8 }
    return Mcp-Json "call $tool on $connection" @($connection,'tools/call',$tool,'--tool-args-json',$json,'--format','json')
}
function Tool-Ok($reply) {
    return [bool]($reply.ok -and $reply.value -and !$reply.value.isError -and !$reply.value.error -and $reply.value.structuredContent)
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
function Short-Id($id) { ([guid]$id).ToString('N').Substring(0,8) }
function Read-Descriptor([string]$path) {
    $share=[IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $stream=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,$share)
    try {
        $memory=[IO.MemoryStream]::new()
        $stream.CopyTo($memory)
        $bytes=$memory.ToArray()
        $hash=[Security.Cryptography.SHA256]::HashData($bytes)
        $json=[Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
        return [pscustomobject]@{Json=$json; Token=([Convert]::ToHexString($hash)).Substring(0,12)}
    }
    finally { $stream.Dispose() }
}
function New-Grant([string]$scopeLabel) {
    Select-Combo McpScopes {param($name) $name -eq $scopeLabel}
    $launchBox = Find-Ui McpLaunch -Id
    $previous = if ($launchBox) {$launchBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value}
    Invoke-Ui McpCreate -Id
    $launchText = Wait-For 'client launch JSON' {
        $text = Find-Ui McpLaunch -Id
        if ($text) {
            $value=$text.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
            if ($value -and $value -ne $previous -and (Test-Path -LiteralPath (($value | ConvertFrom-Json).args[0]))) { $value }
        }
    }
    $launch = $launchText | ConvertFrom-Json
    Assert-Check ($launch.args.Count -eq 1) 'Unexpected launch argument count'
    Assert-Check ($launch.command -eq $relay) 'Unexpected relay command'
    Assert-Check (Test-Path -LiteralPath $launch.args[0]) 'Descriptor was not created'
    $descriptor = Read-Descriptor $launch.args[0]
    Assert-Check ($descriptor.Json.version -eq 1 -and $descriptor.Json.connectionId) 'Descriptor identity unavailable'
    return [pscustomobject]@{Exe=$launch.command; Path=$launch.args[0]; Token=$descriptor.Token;
        ConnectionShort=(Short-Id $descriptor.Json.connectionId); HostShort=(Short-Id $descriptor.Json.hostInstanceId); Created=Get-Date}
}
function Relay-Pids {
    @(Get-Process -Name 'Rug.Mcp.Relay' -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and ([IO.Path]::GetFullPath($_.Path)).StartsWith([IO.Path]::GetFullPath((Split-Path $appExe)), [StringComparison]::OrdinalIgnoreCase) } catch { $false }
    } | Select-Object Id,StartTime,Path)
}
function Get-ConnectionClosedAfter([string]$connection) {
    $result = Mcpdo "closed query on $connection" @($connection,'tools/call','rug_list_instances','--tool-args-json','{}','--format','json') 30
    return Get-ConnectionClosedOutcome $result
}

try {
    Assert-Check (Test-Path -LiteralPath $appExe) 'Release WinUI is not built'
    Assert-Check (Test-Path -LiteralPath $relay) 'Relay is not deployed'
    $app = Start-Owned 'winui' $appExe @() @{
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
    $null=Wait-For 'isolated plugin' { Find-Ui $pluginName }
    Select-Ui HostSettings -Id
    $null=Wait-For 'default MCP settings' { Find-Ui McpHostIdentity -Id }
    $defaultOk = (Ui-Text McpHostIdentity) -eq '尚未创建连接' -and !(Test-Path -LiteralPath $descriptorRoot) -and !(Find-Ui McpCreate -Id).Current.IsEnabled
    Add-Check 'defaultMCPState' $defaultOk
    $report.scenarios.default='PASS'

    Select-Ui $pluginName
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
    $report.scenarios.runs=@{first=$firstShort; second=$secondShort}

    Select-Ui HostSettings -Id
    $installScope = "$pluginName · 1.0.0 · 插件安装"
    $installGrant = New-Grant $installScope
    $hostIdentity = Ui-Text McpHostIdentity
    $hostGuid = [guid]$hostIdentity
    Add-Check 'descriptorHostMatchesUi' ($installGrant.HostShort -eq $hostGuid.ToString('N').Substring(0,8))
    $report.scenarios.installationGrant=@{connectionShort=$installGrant.ConnectionShort; descriptorToken=$installGrant.Token;
        hostInstanceId=$hostGuid.ToString('D'); createdUtc=$installGrant.Created.ToUniversalTime().ToString('o')}

    $connect = Mcpdo 'connect installation' @('connect','@rug-install','--transport','stdio','--connect-timeout','10000','--',$installGrant.Exe,$installGrant.Path) 20
    $elapsed = [int]((Get-Date) - $installGrant.Created).TotalMilliseconds
    $report.scenarios.configuration=@{
        client="MCP Inspector $inspectorVersion / mcpdo"; node=$nodeVersion
        launchCommand=$installGrant.Exe; launchArgsCount=1; descriptorToken=$installGrant.Token
        connectExit=$connect.ExitCode; connectMs=$elapsed; connectWithin60s=($elapsed -lt 60000)
        credentialWindowSeconds=60
    }
    Add-Check 'connectBeforeExpiry' ($connect.ExitCode -eq 0 -and $elapsed -lt 60000)
    Add-Check 'descriptorConsumed' (!(Test-Path -LiteralPath $installGrant.Path))

    $show = Mcp-Json 'show installation' @('connections/show','@rug-install','--format','json') 20
    Add-Check 'connectionShow' ($show.ok -and !$show.value.error)
    $version = $show.value.protocolVersion
    $era = $show.value.protocolEra
    $report.scenarios.negotiation=@{protocolVersion=$version; protocolEra=$era; serverInfo=$show.value.serverInfo; transport=$show.value.transport}
    Add-Check 'protocolNegotiated' ([bool]$version -and [bool]$era)

    $tools = Mcp-Json 'tools/list installation' @('@rug-install','tools/list','--format','json') 20
    Add-Check 'toolsList' ($tools.ok -and !$tools.value.error -and $tools.value.tools)
    $names = @($tools.value.tools | ForEach-Object { $_.name } | Sort-Object)
    $report.scenarios.tools=$names
    Add-Check 'threeReadOnlyTools' (($names -join ',') -eq 'rug_get_instance,rug_list_instances,rug_list_plugins')
    Add-Check 'readOnlyAnnotations' (@($tools.value.tools | Where-Object { $_.annotations.readOnlyHint -ne $true -or $_.annotations.openWorldHint -ne $false }).Count -eq 0)

    $plugins = Call-Tool '@rug-install' 'rug_list_plugins' @{}
    Add-Check 'installPluginsCall' (Tool-Ok $plugins)
    $pluginItems = @($plugins.value.structuredContent.items)
    Add-Check 'installPluginVisible' ($pluginItems.Count -eq 1 -and $pluginItems[0].pluginId -eq 'mcp_external_probe' -and $pluginItems[0].name -eq $pluginName)
    $instances = Call-Tool '@rug-install' 'rug_list_instances' @{}
    Add-Check 'installInstancesCall' (Tool-Ok $instances)
    $runs = @($instances.value.structuredContent.items)
    Add-Check 'twoInstancesVisible' ($runs.Count -eq 2)
    $first = ($runs | Where-Object {(Short-Id $_.identity.instanceId) -eq $firstShort}).identity
    $second = ($runs | Where-Object {(Short-Id $_.identity.instanceId) -eq $secondShort}).identity
    Add-Check 'identitiesMatchWinUI' ([bool]$first -and [bool]$second -and !$first.targetBindingId -and !$second.targetBindingId -and $first.runGeneration -ne $second.runGeneration)
    $report.scenarios.installation=@{plugin=$pluginItems[0]; identities=@($first,$second); statuses=@($runs.status)}
    $report.scenarios.scopeInstall='PASS'

    $exactScope = "$pluginName · 1.0.0 · $firstShort · g$($first.runGeneration) · Running"
    $exactGrant = New-Grant $exactScope
    $exactConnect = Mcpdo 'connect exact' @('connect','@rug-exact','--transport','stdio','--connect-timeout','10000','--',$exactGrant.Exe,$exactGrant.Path) 20
    Add-Check 'exactConnect' ($exactConnect.ExitCode -eq 0)
    $exactShow = Mcp-Json 'show exact' @('connections/show','@rug-exact','--format','json') 20
    Add-Check 'exactShow' ($exactShow.ok -and !$exactShow.value.error)
    $exactTools = Mcp-Json 'tools/list exact' @('@rug-exact','tools/list','--format','json') 20
    Add-Check 'exactTools' ($exactTools.ok -and !$exactTools.value.error -and @($exactTools.value.tools).Count -eq 3)
    $visible = Call-Tool '@rug-exact' 'rug_list_instances' @{}
    Add-Check 'exactVisibleCall' (Tool-Ok $visible)
    $visibleRuns = @($visible.value.structuredContent.items)
    Add-Check 'exactSawOnlySelected' ($visibleRuns.Count -eq 1 -and $visibleRuns[0].identity.instanceId -eq $first.instanceId)
    $pointArgs = @{pluginId=$first.pluginId; instanceId=$first.instanceId; runGeneration=$first.runGeneration; targetBindingId=$null}
    $point = Call-Tool '@rug-exact' 'rug_get_instance' $pointArgs
    Add-Check 'exactPointRead' ((Tool-Ok $point) -and $point.value.structuredContent.identity.runGeneration -eq $first.runGeneration -and $point.value.structuredContent.status -eq 'Running')
    $siblingArgs = @{pluginId=$second.pluginId; instanceId=$second.instanceId; runGeneration=$second.runGeneration; targetBindingId=$null}
    $sibling = Call-Tool '@rug-exact' 'rug_get_instance' $siblingArgs
    Add-Check 'exactSiblingDenied' ($sibling.ok -and $sibling.value.isError -eq $true -and (@($sibling.value.content)[0].text -eq 'NotFound'))
    $exactPlugins = Call-Tool '@rug-exact' 'rug_list_plugins' @{}
    Add-Check 'exactCatalogVisible' ((Tool-Ok $exactPlugins) -and @($exactPlugins.value.structuredContent.items).Count -eq 1)
    $report.scenarios.exact=@{
        connectionShort=$exactGrant.ConnectionShort; descriptorToken=$exactGrant.Token
        protocolVersion=$exactShow.value.protocolVersion; visibleCount=$visibleRuns.Count
        getStatus=$point.value.structuredContent.status; siblingError=@($sibling.value.content)[0].text
    }
    $report.scenarios.scopeExact='PASS'

    Select-Combo McpGrants {param($name) $name -like "* · $($exactGrant.ConnectionShort)"}
    $readSelection = {
        $picker=Find-Ui McpGrants -Id
        if ($picker) {
            $names=@($picker.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection() |
                ForEach-Object { $_.Current.Name })
            if ($names.Count -eq 1 -and $names[0] -like "* · $($exactGrant.ConnectionShort)") { $names[0] }
        }
    }
    $selected = Wait-For 'selected exact grant row' $readSelection 10
    $selectedShort = ($selected -split ' · ')[-1]
    Add-Check 'selectedExactGrant' ($selectedShort -eq $exactGrant.ConnectionShort)
    Invoke-Ui McpRevoke -Id
    $null=Wait-For 'revoke acknowledged by the settings page' { (Ui-Text McpStatus) -eq "已撤销连接 · $selectedShort" } 30
    Add-Check 'descriptorStillAbsentAfterRevoke' (!(Test-Path -LiteralPath $exactGrant.Path))
    $exactAfter = Get-ConnectionClosedAfter '@rug-exact'
    Add-Check 'exactQueryClosedAfterRevoke' $exactAfter.Passed
    $installAfter = Call-Tool '@rug-install' 'rug_list_instances' @{}
    Add-Check 'installSurvivesRevoke' ((Tool-Ok $installAfter) -and @($installAfter.value.structuredContent.items).Count -eq 2)
    $report.scenarios.revoke=@{status=(Ui-Text McpStatus); exactQueryPassed=$exactAfter.Passed;
        exactQueryKind=$exactAfter.Kind; exactQueryExit=$exactAfter.ExitCode; exactQueryMessage=$exactAfter.Message;
        installStillVisible=@($installAfter.value.structuredContent.items).Count}

    $reconnect = Mcpdo 'reconnect original args' @('connect','@rug-reconnect','--transport','stdio','--connect-timeout','8000','--',$exactGrant.Exe,$exactGrant.Path) 20
    $reconnectOutcome = Get-ConnectionClosedOutcome $reconnect
    Add-Check 'originalArgsReconnectFails' $reconnectOutcome.Passed
    $report.scenarios.reconnectOld=@{exit=$reconnect.ExitCode; kind=$reconnectOutcome.Kind; message=$reconnectOutcome.Message}

    $newGrant = New-Grant $installScope
    $newConnect = Mcpdo 'connect fresh grant' @('connect','@rug-fresh','--transport','stdio','--connect-timeout','10000','--',$newGrant.Exe,$newGrant.Path) 20
    Add-Check 'freshGrantConnects' ($newConnect.ExitCode -eq 0)
    $freshTools = Mcp-Json 'tools/list fresh' @('@rug-fresh','tools/list','--format','json') 20
    Add-Check 'freshTools' ($freshTools.ok -and !$freshTools.value.error -and @($freshTools.value.tools).Count -eq 3)
    $freshInstances = Call-Tool '@rug-fresh' 'rug_list_instances' @{}
    Add-Check 'freshInstanceQuery' ((Tool-Ok $freshInstances) -and @($freshInstances.value.structuredContent.items).Count -eq 2)
    $report.scenarios.revokeReconnect='PASS'
    $report.scenarios.freshGrant=@{descriptorToken=$newGrant.Token; connection='@rug-fresh'}

    $relayBefore = @(Relay-Pids)
    $report.processes.relayBeforeShutdown = @($relayBefore | ForEach-Object { @{pid=$_.Id; started=$_.StartTime.ToUniversalTime().ToString('o')} })
    Add-Check 'relaysRunningBeforeShutdown' ($relayBefore.Count -ge 2)
    Assert-Check ($app.Process.CloseMainWindow()) 'WinUI close was not accepted'
    Assert-Check ($app.Process.WaitForExit(20000)) 'WinUI did not exit naturally'
    Add-Check 'hostExitedZero' ($app.Process.ExitCode -eq 0)
    $shutdown = $app.Out.GetAwaiter().GetResult()
    Add-Check 'orderedShutdown' ($shutdown.IndexOf('shutdown:complete:mcp') -ge 0 -and $shutdown.IndexOf('shutdown:complete:mcp') -lt $shutdown.IndexOf('shutdown:start:scheduler'))
    Start-Sleep -Seconds 2
    $installClosed = Get-ConnectionClosedAfter '@rug-install'
    $freshClosed = Get-ConnectionClosedAfter '@rug-fresh'
    Add-Check 'connectionsEndedOnHostClose' ($installClosed.Passed -and $freshClosed.Passed)
    $relayAfter = @(Relay-Pids)
    Add-Check 'relayProcessesExited' ($relayAfter.Count -eq 0)
    $left = @(Get-ChildItem -LiteralPath $descriptorRoot -Filter '*.json' -ErrorAction SilentlyContinue)
    Add-Check 'descriptorCleanup' ($left.Count -eq 0)
    $daemonStop = Mcpdo 'daemon stop' @('daemon','stop') 15
    $daemonStatus = Mcp-Json 'daemon status' @('daemon','status','--format','json') 15
    $daemonOutcome = Get-DaemonCleanupOutcome -StopResult $daemonStop -StatusResult $daemonStatus
    $script:daemonOutcome = $daemonOutcome
    $script:daemonStopAttempted = $true
    $report.processes.daemonStop=@{exit=$daemonStop.ExitCode; output=(($daemonStop.Out + ' ' + $daemonStop.Err) -replace '\s+',' ').Trim()}
    $report.processes.daemonRunningAfterStop=$daemonOutcome.DaemonRunning
    Add-Check 'daemonStopped' $daemonOutcome.Passed ($daemonOutcome.Reasons -join ',')
    $report.processes.relayAfterShutdown=@($relayAfter.Count)
    $report.scenarios.shutdown=@{hostExit=$app.Process.ExitCode; installQueryPassed=$installClosed.Passed; freshQueryPassed=$freshClosed.Passed;
        installQueryKind=$installClosed.Kind; freshQueryKind=$freshClosed.Kind; relayCount=$relayAfter.Count;
        descriptorFiles=$left.Count; daemonStopExit=$daemonStop.ExitCode; daemonRunning=$daemonOutcome.DaemonRunning}
    $report.scenarios.shutdownState='PASS'
    $report.scenarioChecksPassed=$true
}
catch {
    $report.error=$_.ToString()
    $report.scriptStack=$_.ScriptStackTrace
    if ($script:window) {
        try {
            $report.mcpStatus = Ui-Text McpStatus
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
    $forced = [Collections.Generic.List[string]]::new()
    if ($app -and !$app.Process.HasExited) { $null=$app.Process.CloseMainWindow(); $null=$app.Process.WaitForExit(8000) }
    if ($app -and !$app.Process.HasExited) {
        $app.Process.Kill($true)
        $app.Process.WaitForExit()
        $app.ForcedCleanup=$true
    }
    if (!$script:daemonStopAttempted) {
        $daemonStop = Mcpdo 'daemon stop (cleanup)' @('daemon','stop') 15
        $daemonStatus = Mcp-Json 'daemon status (cleanup)' @('daemon','status','--format','json') 15
        $script:daemonOutcome = Get-DaemonCleanupOutcome -StopResult $daemonStop -StatusResult $daemonStatus
        $report.processes.daemonStop=@{exit=$daemonStop.ExitCode; output=(($daemonStop.Out + ' ' + $daemonStop.Err) -replace '\s+',' ').Trim()}
        $report.processes.daemonRunningAfterStop=$script:daemonOutcome.DaemonRunning
    }
    foreach ($child in $owned) {
        if (!$child.Process.HasExited) {
            $child.Process.Kill($true)
            $child.Process.WaitForExit()
            $child.ForcedCleanup=$true
        }
        $record = Get-ProcessCleanupRecord -Name $child.Name -ExitCode $child.Process.ExitCode -ForcedCleanup $child.ForcedCleanup
        $report.processes[$child.Name]=$record
        if ($child.ForcedCleanup) { $forced.Add($child.Name) }
        if ($child.Out) { $child.Out.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $root "$($child.Name).stdout.log") -Encoding utf8 }
        $child.Err.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $root "$($child.Name).stderr.log") -Encoding utf8
        $child.Process.Dispose()
    }
    $report.forcedCleanup=@($forced)
    $final = Get-FinalAcceptance -ChecksPassed ([bool]$report.scenarioChecksPassed) -DaemonOutcome $script:daemonOutcome -ForcedCleanup ($forced.Count -gt 0)
    $report.checks.Add([pscustomobject]@{name='finalAcceptance'; passed=$final.Passed; detail=($final.Reasons -join ',')})
    $report.passed=$final.Passed
    $report.finishedAt=(Get-Date).ToString('o')
    $report | ConvertTo-Json -Depth 14 | Set-Content -LiteralPath (Join-Path $root 'report.json') -Encoding utf8
}
if (!$report.passed) { exit 1 }
Write-Output "$Configuration external MCP client scenarios passed. Evidence: $root"
