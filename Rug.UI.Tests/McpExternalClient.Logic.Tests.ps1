[CmdletBinding()]
param([string]$OutputDirectory, [string]$ReplayLog)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'McpExternalClient.Logic.ps1')

$script:checks = 0
$script:failures = [Collections.Generic.List[string]]::new()

function Assert-That([bool]$condition, [string]$name, [string]$detail = '') {
    $script:checks++
    if (!$condition) {
        $message = if ($detail) { "$name ($detail)" } else { $name }
        $script:failures.Add($message)
    }
}
function New-McpResult([int]$exitCode, [string]$out, [string]$err) {
    [pscustomobject]@{ ExitCode=$exitCode; Out=$out; Err=$err; Ms=0 }
}
function New-DaemonStatus {
    param([bool]$ok, $running, [int]$exitCode=0)
    [pscustomobject]@{ exit=$exitCode; ok=$ok; value=$(if ($ok) { [pscustomobject]@{ running=$running } } else { $null }) }
}
function New-StatusResult {
    param([int]$exitCode, [bool]$ok, $value)
    [pscustomobject]@{ exit=$exitCode; ok=$ok; value=$value }
}

$closedStderr = New-McpResult 1 '' '{"error":{"code":"error","message":"Connection closed"}}'
$closedStdout = New-McpResult 1 '{"error":{"code":"error","message":"Connection closed"}}' ''
$closedExitZero = New-McpResult 0 '' '{"error":{"code":"error","message":"Connection closed"}}'
$truncatedStdout = New-McpResult 1 '{"error":{"code":"error","message":"Connection closed"' ''
$truncatedStderr = New-McpResult 1 '' '{"error":{"code":"error","message":"Connection closed"'
$substringText = New-McpResult 1 '' 'transport failed: Connection closed unexpectedly'
$longerMessage = New-McpResult 1 '{"error":{"code":"error","message":"Connection closed by peer"}}' ''
$wrongCode = New-McpResult 1 '{"error":{"code":"tool_is_error","message":"Connection closed"}}' ''
$errorString = New-McpResult 1 '{"error":"Connection closed"}' ''
$messageNumber = New-McpResult 1 '{"error":{"code":"error","message":123}}' ''
$timeout = New-McpResult -1 '' 'mcpdo timed out'
$toolError = New-McpResult 5 '{"content":[{"type":"text","text":"NotFound"}],"isError":true}' '{"error":{"code":"tool_is_error"}}'
$unparseable = New-McpResult 1 'not json' 'boom'
$arbitraryNonZero = New-McpResult 2 '' 'transport failed'
$clientError = New-McpResult 1 '{"error":{"code":"connection_not_found","message":"Connection is not connected"}}' ''
$success = New-McpResult 0 '{"content":[],"structuredContent":{"items":[]}}' ''

$outcome = Get-ConnectionClosedOutcome $closedStderr
Assert-That ($outcome.Passed -and $outcome.Kind -eq 'Closed' -and $outcome.ExitCode -eq 1) 'closed_on_stderr'
$outcome = Get-ConnectionClosedOutcome $closedStdout
Assert-That ($outcome.Passed -and $outcome.Kind -eq 'Closed') 'closed_on_stdout'
$outcome = Get-ConnectionClosedOutcome $closedExitZero
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'Closed') 'closed_requires_exit_one'
$outcome = Get-ConnectionClosedOutcome $truncatedStdout
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'Unparseable') 'truncated_stdout_not_closed'
$outcome = Get-ConnectionClosedOutcome $truncatedStderr
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'Unparseable') 'truncated_stderr_not_closed'
$outcome = Get-ConnectionClosedOutcome $substringText
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'Unparseable') 'substring_text_not_closed'
$outcome = Get-ConnectionClosedOutcome $longerMessage
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'ClientError') 'longer_message_not_closed'
$outcome = Get-ConnectionClosedOutcome $wrongCode
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'ClientError') 'wrong_code_not_closed'
$outcome = Get-ConnectionClosedOutcome $errorString
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'ClientError') 'error_string_not_closed'
$outcome = Get-ConnectionClosedOutcome $messageNumber
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'ClientError') 'message_type_not_closed'
$outcome = Get-ConnectionClosedOutcome $timeout
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'Timeout') 'timeout_is_not_closed'
$outcome = Get-ConnectionClosedOutcome $toolError
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'ToolError' -and $outcome.Message -eq 'NotFound') 'tool_error_is_not_closed'
$outcome = Get-ConnectionClosedOutcome $unparseable
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'Unparseable') 'unparseable_is_not_closed'
$outcome = Get-ConnectionClosedOutcome $arbitraryNonZero
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'Unparseable') 'arbitrary_nonzero_is_not_closed'
$outcome = Get-ConnectionClosedOutcome $clientError
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'ClientError') 'client_error_is_not_closed'
$outcome = Get-ConnectionClosedOutcome $success
Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'Success') 'success_is_not_closed'

$goodStop = New-McpResult 0 'Daemon stopping.' ''
$badStop = New-McpResult 1 '' 'stop failed'
$goodStatus = New-DaemonStatus -ok $true -running $false
$runningStatus = New-DaemonStatus -ok $true -running $true
$badStatus = New-StatusResult -exitCode 1 -ok $false -value $null
$statusExitOne = New-DaemonStatus -ok $true -running $false -exitCode 1
$statusTimeout = New-DaemonStatus -ok $true -running $false -exitCode -1
$statusStringFalse = New-StatusResult -exitCode 0 -ok $true -value ([pscustomobject]@{ running='false' })
$statusNumberZero = New-StatusResult -exitCode 0 -ok $true -value ([pscustomobject]@{ running=0 })
$statusMissingRunning = New-StatusResult -exitCode 0 -ok $true -value ([pscustomobject]@{})
$statusShape = New-StatusResult -exitCode 0 -ok $true -value 'running=false'
$statusErrorObject = New-StatusResult -exitCode 0 -ok $true -value ([pscustomobject]@{
    error=[pscustomobject]@{ code='error'; message='not running' }; running=$false })

$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $goodStatus
Assert-That $daemon.Passed 'daemon_clean_pass'
$daemon = Get-DaemonCleanupOutcome -StopResult $badStop -StatusResult $runningStatus
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'StopExit=1') -and ($daemon.Reasons -contains 'DaemonRunning=True')) 'daemon_stop_and_running_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $runningStatus
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'DaemonRunning=True')) 'daemon_running_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $badStop -StatusResult $goodStatus
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'StopExit=1')) 'daemon_stop_exit_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $badStatus
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'StatusUnparseable')) 'daemon_status_unavailable_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $statusExitOne
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'StatusExit=1')) 'daemon_status_exit_one_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $statusTimeout
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'StatusExit=-1')) 'daemon_status_timeout_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $statusStringFalse
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'RunningType=String')) 'daemon_status_string_false_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $statusNumberZero
Assert-That (!$daemon.Passed -and @($daemon.Reasons | Where-Object { $_ -like 'RunningType=*' }).Count -eq 1) 'daemon_status_number_zero_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $statusMissingRunning
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'RunningMissing')) 'daemon_status_missing_running_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $statusShape
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'StatusShapeInvalid')) 'daemon_status_shape_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $statusErrorObject
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'StatusErrorObject')) 'daemon_status_error_object_fail'

$goodDaemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $goodStatus
$final = Get-FinalAcceptance -ChecksPassed $true -DaemonOutcome $goodDaemon -ForcedCleanup $false
Assert-That $final.Passed 'final_all_pass'
$final = Get-FinalAcceptance -ChecksPassed $false -DaemonOutcome $goodDaemon -ForcedCleanup $false
Assert-That (!$final.Passed -and ($final.Reasons -contains 'ScenarioChecks')) 'final_scenario_fail'
$final = Get-FinalAcceptance -ChecksPassed $true -DaemonOutcome (Get-DaemonCleanupOutcome -StopResult $badStop -StatusResult $runningStatus) -ForcedCleanup $false
Assert-That (!$final.Passed -and ($final.Reasons -contains 'DaemonCleanup')) 'final_daemon_fail'
$final = Get-FinalAcceptance -ChecksPassed $true -DaemonOutcome $goodDaemon -ForcedCleanup $true
Assert-That (!$final.Passed -and ($final.Reasons -contains 'ForcedProcessCleanup')) 'final_forced_cleanup_fail'
$final = Get-FinalAcceptance -ChecksPassed $true -DaemonOutcome $null -ForcedCleanup $false
Assert-That (!$final.Passed -and ($final.Reasons -contains 'DaemonCleanup')) 'final_missing_daemon_fail'

$record = Get-ProcessCleanupRecord -Name 'winui' -ExitCode 0 -ForcedCleanup $false
Assert-That (!$record.forcedCleanup -and $record.exitCode -eq 0) 'process_record_natural'
$record = Get-ProcessCleanupRecord -Name 'winui' -ExitCode 1 -ForcedCleanup $true
Assert-That ($record.forcedCleanup -and $record.exitCode -eq 1) 'process_record_forced'

$closedLabels = @()
if ($ReplayLog) {
    function Read-McpdoLog([string]$Path) {
        $records = [Collections.Generic.List[object]]::new()
        $current = $null
        foreach ($line in Get-Content -LiteralPath $Path -Encoding utf8) {
            if ($line -match '^\[mcpdo\]\s+(.*?)\s+exit=(-?\d+)\s+ms=(\d+)\s*$') {
                if ($null -ne $current) { $records.Add($current) }
                $current = [pscustomobject]@{
                    Label=$Matches[1]; ExitCode=[int]$Matches[2]; Ms=[int]$Matches[3]
                    Out=[Collections.Generic.List[string]]::new(); Err=[Collections.Generic.List[string]]::new()
                }
            }
            elseif ($null -ne $current) {
                if ($line.StartsWith('STDERR: ')) { $current.Err.Add($line.Substring(8)) }
                elseif ($line.StartsWith('STDERR:')) { $current.Err.Add($line.Substring(7)) }
                elseif ($line.Length -gt 0) { $current.Out.Add($line) }
            }
        }
        if ($null -ne $current) { $records.Add($current) }
        return $records
    }
    function ConvertTo-McpResult($Record) {
        [pscustomobject]@{ ExitCode=$Record.ExitCode; Out=($Record.Out -join "`n"); Err=($Record.Err -join "`n"); Ms=$Record.Ms }
    }

    $records = Read-McpdoLog $ReplayLog
    foreach ($record in $records) {
        $outcome = Get-ConnectionClosedOutcome (ConvertTo-McpResult $record)
        if ($outcome.Passed) { $closedLabels += $record.Label }
    }
    $expected = @(
        'call rug_list_instances on @rug-exact',
        'reconnect original args',
        'call rug_list_instances on @rug-install',
        'call rug_list_instances on @rug-fresh'
    )
    foreach ($label in $expected) {
        Assert-That ($closedLabels -contains $label) "round05_closed:$label"
    }
    Assert-That ($closedLabels.Count -eq 4) 'round05_closed_count'

    $toolErrorRecord = $records | Where-Object { $_.Label -eq 'call rug_get_instance on @rug-exact' -and $_.ExitCode -eq 5 } | Select-Object -Last 1
    if ($null -ne $toolErrorRecord) {
        $outcome = Get-ConnectionClosedOutcome (ConvertTo-McpResult $toolErrorRecord)
        Assert-That (!$outcome.Passed -and $outcome.Kind -eq 'ToolError') 'round05_tool_error_not_closed'
    }
    else {
        Assert-That $false 'round05_tool_error_present'
    }

    $stopRecord = $records | Where-Object { $_.Label -eq 'daemon stop' } | Select-Object -Last 1
    $statusRecord = $records | Where-Object { $_.Label -eq 'daemon status' } | Select-Object -Last 1
    Assert-That ($null -ne $stopRecord -and $null -ne $statusRecord) 'round05_daemon_records'
    if ($null -ne $stopRecord -and $null -ne $statusRecord) {
        $statusText = ($statusRecord.Out -join "`n")
        $statusValue = $null; $statusParsed = $false
        try { $statusValue = $statusText | ConvertFrom-Json -ErrorAction Stop; $statusParsed = $true } catch { }
        $statusResult = [pscustomobject]@{ exit=$statusRecord.ExitCode; ok=$statusParsed; value=$statusValue }
        $daemon = Get-DaemonCleanupOutcome -StopResult (ConvertTo-McpResult $stopRecord) -StatusResult $statusResult
        Assert-That $daemon.Passed 'round05_daemon_cleanup'
    }
}

$summary = [pscustomobject]@{
    checks = $script:checks
    failures = @($script:failures)
    passed = ($script:failures.Count -eq 0)
    replayLog = $ReplayLog
    replayClosed = @($closedLabels)
}
if ($OutputDirectory) {
    $root = [IO.Path]::GetFullPath($OutputDirectory)
    $null = New-Item -ItemType Directory -Path $root -Force
    $summary | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $root 'assertions.json') -Encoding utf8
}
if (!$summary.passed) {
    $script:failures | ForEach-Object { Write-Error -ErrorAction Continue "FAILED: $_" }
    exit 1
}
Write-Output "$($summary.checks) deterministic MCP assertion checks passed"
