# Pure decision helpers for the external MCP client acceptance.
# The live script and the deterministic regression both dot-source this file.

function ConvertFrom-CompleteJsonObject {
    param([string]$Text)

    if ([string]::IsNullOrWhiteSpace($Text)) { return $null }
    $trim = $Text.Trim()
    if (!$trim.StartsWith('{') -or !$trim.EndsWith('}')) { return $null }
    try {
        $value = $trim | ConvertFrom-Json -ErrorAction Stop
        if ($value -is [pscustomobject]) { return $value }
    }
    catch { }
    return $null
}

function Test-InspectorCloseError {
    param($Value)

    if ($null -eq $Value -or $Value -isnot [pscustomobject]) { return $false }
    $errorProperty = $Value.PSObject.Properties['error']
    if ($null -eq $errorProperty -or $errorProperty.Value -isnot [pscustomobject]) { return $false }
    $codeProperty = $errorProperty.Value.PSObject.Properties['code']
    $messageProperty = $errorProperty.Value.PSObject.Properties['message']
    if ($null -eq $codeProperty -or $null -eq $messageProperty) { return $false }
    if ($codeProperty.Value -isnot [string] -or $messageProperty.Value -isnot [string]) { return $false }
    return ($codeProperty.Value -ceq 'error' -and $messageProperty.Value -ceq 'Connection closed')
}

function Get-McpResultClassification {
    param([Parameter(Mandatory=$true)]$Result)

    $exitCode = [int]$Result.ExitCode
    $stdout = if ($null -eq $Result.Out) { '' } else { [string]$Result.Out }
    $stderr = if ($null -eq $Result.Err) { '' } else { [string]$Result.Err }

    if ($exitCode -eq -1 -or $stderr -match '(?i)mcpdo\s+timed\s+out') {
        return [pscustomobject]@{ Kind='Timeout'; ExitCode=$exitCode; Message='mcpdo timed out'; Value=$null }
    }

    $stdoutObject = ConvertFrom-CompleteJsonObject $stdout
    if ($null -ne $stdoutObject) {
        $errorProperty = $stdoutObject.PSObject.Properties['error']
        if ($null -ne $errorProperty) {
            $message = ''
            if ($errorProperty.Value -is [pscustomobject]) {
                $messageProperty = $errorProperty.Value.PSObject.Properties['message']
                if ($null -ne $messageProperty -and $messageProperty.Value -is [string]) { $message = $messageProperty.Value }
            }
            $kind = if (Test-InspectorCloseError $stdoutObject) { 'Closed' } else { 'ClientError' }
            return [pscustomobject]@{ Kind=$kind; ExitCode=$exitCode; Message=$message; Value=$stdoutObject }
        }
        if ($stdoutObject.PSObject.Properties['isError'] -and $stdoutObject.isError -eq $true) {
            $message = ''
            if ($stdoutObject.PSObject.Properties['content'] -and @($stdoutObject.content).Count -gt 0) {
                $message = [string](@($stdoutObject.content)[0].text)
            }
            return [pscustomobject]@{ Kind='ToolError'; ExitCode=$exitCode; Message=$message; Value=$stdoutObject }
        }
        if ($stdoutObject.PSObject.Properties['structuredContent'] -and $stdoutObject.structuredContent) {
            return [pscustomobject]@{ Kind='Success'; ExitCode=$exitCode; Message=''; Value=$stdoutObject }
        }
        return [pscustomobject]@{ Kind='Unparseable'; ExitCode=$exitCode; Message='JSON object without a recognized result'; Value=$stdoutObject }
    }

    $stderrObject = ConvertFrom-CompleteJsonObject $stderr
    if ($null -ne $stderrObject) {
        $errorProperty = $stderrObject.PSObject.Properties['error']
        if ($null -ne $errorProperty) {
            $message = ''
            if ($errorProperty.Value -is [pscustomobject]) {
                $messageProperty = $errorProperty.Value.PSObject.Properties['message']
                if ($null -ne $messageProperty -and $messageProperty.Value -is [string]) { $message = $messageProperty.Value }
            }
            $kind = if (Test-InspectorCloseError $stderrObject) { 'Closed' } else { 'ClientError' }
            return [pscustomobject]@{ Kind=$kind; ExitCode=$exitCode; Message=$message; Value=$stderrObject }
        }
        return [pscustomobject]@{ Kind='Unparseable'; ExitCode=$exitCode; Message='stderr JSON without an error object'; Value=$stderrObject }
    }

    $combined = ($stdout + "`n" + $stderr).Trim()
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

    $hasStatusExit = $null -ne $StatusResult.PSObject.Properties['exit']
    $statusExit = if ($hasStatusExit) { [int]$StatusResult.exit } else { $null }
    $statusExitOk = $hasStatusExit -and ($statusExit -eq 0)
    $statusOk = ($StatusResult.ok -is [bool]) -and $StatusResult.ok
    $value = if ($statusOk) { $StatusResult.value } else { $null }
    $valueIsObject = $value -is [pscustomobject]
    $errorProperty = if ($valueIsObject) { $value.PSObject.Properties['error'] } else { $null }
    $runningProperty = if ($valueIsObject) { $value.PSObject.Properties['running'] } else { $null }
    $running = if ($null -ne $runningProperty) { $runningProperty.Value } else { $null }
    $runningIsBool = $running -is [bool]

    $stopped = $statusExitOk -and $statusOk -and $valueIsObject -and ($null -eq $errorProperty) -and
        ($null -ne $runningProperty) -and $runningIsBool -and ($running -eq $false)

    $reasons = @()
    if (!$stopOk) { $reasons += "StopExit=$stopExit" }
    if (!$hasStatusExit) { $reasons += 'StatusExit=Missing' }
    elseif (!$statusExitOk) { $reasons += "StatusExit=$statusExit" }
    if (!$statusOk) { $reasons += 'StatusUnparseable' }
    elseif (!$valueIsObject) { $reasons += 'StatusShapeInvalid' }
    elseif ($null -ne $errorProperty) { $reasons += 'StatusErrorObject' }
    elseif ($null -eq $runningProperty) { $reasons += 'RunningMissing' }
    elseif (!$runningIsBool) {
        $type = if ($null -eq $running) { 'null' } else { $running.GetType().Name }
        $reasons += "RunningType=$type"
    }
    elseif ($running -ne $false) { $reasons += "DaemonRunning=$running" }

    return [pscustomobject]@{
        Passed = ($stopOk -and $stopped)
        StopExit = $stopExit
        StatusExit = $statusExit
        StatusAvailable = $statusOk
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
