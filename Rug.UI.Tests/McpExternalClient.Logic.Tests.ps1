[CmdletBinding()]
param([string]$OutputDirectory)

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
function New-DaemonStatus([bool]$ok, $running) {
    [pscustomobject]@{ ok=$ok; value=$(if ($ok) { [pscustomobject]@{ running=$running } } else { $null }) }
}

$closedStderr = New-McpResult 1 '' '{"error":{"code":"error","message":"Connection closed"}}'
$closedStdout = New-McpResult 1 '{"error":{"code":"error","message":"Connection closed"}}' ''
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
$goodStatus = New-DaemonStatus $true $false
$runningStatus = New-DaemonStatus $true $true
$badStatus = New-DaemonStatus $false $null

$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $goodStatus
Assert-That $daemon.Passed 'daemon_clean_pass'
$daemon = Get-DaemonCleanupOutcome -StopResult $badStop -StatusResult $runningStatus
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'StopExit=1') -and ($daemon.Reasons -contains 'DaemonRunning=True')) 'daemon_stop_and_running_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $runningStatus
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'DaemonRunning=True')) 'daemon_running_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $badStop -StatusResult $goodStatus
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'StopExit=1')) 'daemon_stop_exit_fail'
$daemon = Get-DaemonCleanupOutcome -StopResult $goodStop -StatusResult $badStatus
Assert-That (!$daemon.Passed -and ($daemon.Reasons -contains 'StatusUnavailable')) 'daemon_status_unavailable_fail'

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

$summary = [pscustomobject]@{
    checks = $script:checks
    failures = @($script:failures)
    passed = ($script:failures.Count -eq 0)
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
