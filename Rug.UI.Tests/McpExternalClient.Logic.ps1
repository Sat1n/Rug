# Pure decision helpers for the external MCP client acceptance.
# The live script and the deterministic regression both dot-source this file.

function Get-McpResultClassification {
    param([Parameter(Mandatory=$true)]$Result)

    $exitCode = [int]$Result.ExitCode
    $stdout = if ($null -eq $Result.Out) { '' } else { [string]$Result.Out }
    $stderr = if ($null -eq $Result.Err) { '' } else { [string]$Result.Err }
    $closedPattern = '(?i)connection\s+closed'

    if ($exitCode -eq -1 -or $stderr -match '(?i)mcpdo\s+timed\s+out') {
        return [pscustomobject]@{ Kind='Timeout'; ExitCode=$exitCode; Message='mcpdo timed out'; Value=$null }
    }

    $value = $null
    $parsed = $false
    if ($stdout.TrimStart().StartsWith('{')) {
        try { $value = $stdout | ConvertFrom-Json; $parsed = $true } catch { $parsed = $false }
    }

    if ($parsed -and $value) {
        $errorProperty = $value.PSObject.Properties['error']
        if ($errorProperty -and $errorProperty.Value) {
            $message = [string]$errorProperty.Value.message
            $kind = if ($message -match $closedPattern) { 'Closed' } else { 'ClientError' }
            return [pscustomobject]@{ Kind=$kind; ExitCode=$exitCode; Message=$message; Value=$value }
        }
        if ($value.PSObject.Properties['isError'] -and $value.isError -eq $true) {
            $message = ''
            if ($value.PSObject.Properties['content'] -and @($value.content).Count -gt 0) {
                $message = [string](@($value.content)[0].text)
            }
            return [pscustomobject]@{ Kind='ToolError'; ExitCode=$exitCode; Message=$message; Value=$value }
        }
        if ($value.PSObject.Properties['structuredContent'] -and $value.structuredContent) {
            return [pscustomobject]@{ Kind='Success'; ExitCode=$exitCode; Message=''; Value=$value }
        }
        return [pscustomobject]@{ Kind='Unparseable'; ExitCode=$exitCode; Message='JSON without a recognized result'; Value=$value }
    }

    $combined = ($stdout + "`n" + $stderr).Trim()
    if ($combined -match $closedPattern) {
        return [pscustomobject]@{ Kind='Closed'; ExitCode=$exitCode; Message='Connection closed'; Value=$null }
    }
    return [pscustomobject]@{ Kind='Unparseable'; ExitCode=$exitCode; Message=($combined -replace '\s+',' '); Value=$null }
}

function Get-ConnectionClosedOutcome {
    param([Parameter(Mandatory=$true)]$Result)

    $classification = Get-McpResultClassification $Result
    $passed = $classification.Kind -eq 'Closed' -and $classification.ExitCode -eq 1
    return [pscustomobject]@{
        Passed = $passed
        Kind = $classification.Kind
        ExitCode = $classification.ExitCode
        Message = $classification.Message
        Classification = $classification
    }
}

function Get-DaemonCleanupOutcome {
    param([Parameter(Mandatory=$true)]$StopResult, [Parameter(Mandatory=$true)]$StatusResult)

    $stopExit = [int]$StopResult.ExitCode
    $stopOk = $stopExit -eq 0
    $statusAvailable = [bool]($StatusResult.ok -and $StatusResult.value)
    $running = if ($statusAvailable) { $StatusResult.value.running } else { $null }
    $stopped = $statusAvailable -and ($running -eq $false)

    $reasons = @()
    if (!$stopOk) { $reasons += "StopExit=$stopExit" }
    if (!$statusAvailable) { $reasons += 'StatusUnavailable' }
    elseif ($running -ne $false) { $reasons += "DaemonRunning=$running" }

    return [pscustomobject]@{
        Passed = ($stopOk -and $stopped)
        StopExit = $stopExit
        StatusAvailable = $statusAvailable
        DaemonRunning = $running
        Reasons = $reasons
    }
}

function Get-FinalAcceptance {
    param([bool]$ChecksPassed, $DaemonOutcome, [bool]$ForcedCleanup)

    $reasons = @()
    if (!$ChecksPassed) { $reasons += 'ScenarioChecks' }
    if (!$DaemonOutcome -or !$DaemonOutcome.Passed) { $reasons += 'DaemonCleanup' }
    if ($ForcedCleanup) { $reasons += 'ForcedProcessCleanup' }
    return [pscustomobject]@{ Passed = ($reasons.Count -eq 0); Reasons = $reasons }
}

function Get-ProcessCleanupRecord {
    param([string]$Name, [int]$ExitCode, [bool]$ForcedCleanup)

    return [pscustomobject]@{ name=$Name; exitCode=$ExitCode; forcedCleanup=[bool]$ForcedCleanup }
}
