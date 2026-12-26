# Shared deterministic assertion logic for 5-AC-02A (Review Fix 01, 02, 03)
# Dot-sourced by tests/verify-5ac02a-portable.ps1, tests/verify-5ac02a-rf01-negatives.ps1,
# and tests/verify-5ac02a-rf02-mcp-logic.ps1.

function Test-McpHandshakeAndReadOnlyCall {
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$ResponseLines,
        [Parameter(Mandatory)][string]$ExpectedPluginId
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    if ($ResponseLines.Count -lt 3) {
        $errors.Add("Expected 3 JSON-RPC response lines (initialize, tools/list, tools/call), got $($ResponseLines.Count)")
        return [ordered]@{ ok = $false; errors = @($errors) }
    }

    $parsed = @()
    for ($i = 0; $i -lt 3; $i++) {
        try {
            $obj = $ResponseLines[$i] | ConvertFrom-Json -ErrorAction Stop
            $parsed += $obj
        } catch {
            $errors.Add("Line $($i + 1) is not valid JSON-RPC: $($_.Exception.Message)")
            return [ordered]@{ ok = $false; errors = @($errors) }
        }
    }

    function Test-ExactIntId($Obj, [int]$ExpectedId) {
        if ($null -eq $Obj -or -not ($Obj -is [PSCustomObject])) { return $false }
        if (-not $Obj.PSObject.Properties['id']) { return $false }
        $v = $Obj.id
        # Require actual integer runtime type before comparison (rejects double/decimal like 1.4, string, bool, array, object, null)
        if (-not (($v -is [int]) -or ($v -is [long]) -or ($v -is [short]) -or ($v -is [byte]) -or ($v -is [sbyte]) -or ($v -is [uint16]) -or ($v -is [uint32]) -or ($v -is [uint64]))) {
            return $false
        }
        return ([int64]$v -eq [int64]$ExpectedId)
    }

    # 1. initialize (id=1)
    $r1 = $parsed[0]
    if ($r1.jsonrpc -ne '2.0' -or -not (Test-ExactIntId $r1 1) -or
        ($r1.PSObject.Properties['error'] -and $null -ne $r1.error) -or
        -not $r1.PSObject.Properties['result'] -or $null -eq $r1.result -or
        [string]::IsNullOrWhiteSpace([string]$r1.result.protocolVersion)) {
        $errors.Add('initialize (id=1) failed strict JSON-RPC id/result/error validation')
    }

    # 2. tools/list (id=2): exact 3 read-only tools with strict boolean annotations
    $r2 = $parsed[1]
    $expectedTools = @('rug_list_plugins', 'rug_list_instances', 'rug_get_instance')
    if ($r2.jsonrpc -ne '2.0' -or -not (Test-ExactIntId $r2 2) -or
        ($r2.PSObject.Properties['error'] -and $null -ne $r2.error) -or
        -not $r2.PSObject.Properties['result'] -or $null -eq $r2.result -or $null -eq $r2.result.tools) {
        $errors.Add('tools/list (id=2) failed strict JSON-RPC id/result/error validation')
    } else {
        $tools = @($r2.result.tools)
        if ($tools.Count -ne 3) {
            $errors.Add("tools/list must contain exactly 3 tools, got $($tools.Count)")
        }
        $seenNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
        foreach ($t in $tools) {
            $name = [string]$t.name
            if (-not $seenNames.Add($name)) {
                $errors.Add("Duplicate tool name in tools/list: '$name'")
            }
            if ($expectedTools -notcontains $name) {
                $errors.Add("Unexpected/unknown tool in tools/list: '$name'")
            }
            if (-not $t.PSObject.Properties['annotations'] -or $null -eq $t.annotations) {
                $errors.Add("Tool '$name' is missing annotations")
            } else {
                $roProp = $t.annotations.PSObject.Properties['readOnlyHint']
                if ($null -eq $roProp -or -not ($roProp.Value -is [bool]) -or $roProp.Value -ne $true) {
                    $errors.Add("Tool '$name' readOnlyHint must be boolean true")
                }
                $owProp = $t.annotations.PSObject.Properties['openWorldHint']
                if ($null -eq $owProp -or -not ($owProp.Value -is [bool]) -or $owProp.Value -ne $false) {
                    $errors.Add("Tool '$name' openWorldHint must be boolean false")
                }
            }
        }
        foreach ($reqTool in $expectedTools) {
            if (-not $seenNames.Contains($reqTool)) {
                $errors.Add("tools/list is missing required read-only tool '$reqTool'")
            }
        }
    }

    # 3. tools/call rug_list_plugins (id=3)
    $r3 = $parsed[2]
    if ($r3.jsonrpc -ne '2.0' -or -not (Test-ExactIntId $r3 3) -or
        ($r3.PSObject.Properties['error'] -and $null -ne $r3.error) -or
        -not $r3.PSObject.Properties['result'] -or $null -eq $r3.result) {
        $errors.Add('tools/call (id=3) failed strict JSON-RPC id/result/error validation')
    } else {
        if ($r3.result.PSObject.Properties['isError'] -and $r3.result.isError -eq $true) {
            $errors.Add('tools/call (id=3) returned tool-level isError=true')
        }
        $items = if ($r3.result.structuredContent -and $r3.result.structuredContent.items) { @($r3.result.structuredContent.items) } else { @() }
        $matched = @($items | Where-Object { [string]$_.pluginId -eq $ExpectedPluginId })
        if ($matched.Count -lt 1) {
            $errors.Add("tools/call rug_list_plugins did not return expected plugin '$ExpectedPluginId'")
        }
    }

    return [ordered]@{ ok = ($errors.Count -eq 0); errors = @($errors) }
}

function Classify-McpLiveRevokeDisconnect {
    param(
        [bool]$Exited,
        [int]$ExitCode,
        [AllowEmptyString()][string]$StdErr = '',
        [bool]$TimedOut,
        [bool]$ForcedKill
    )
    if ($TimedOut -or $ForcedKill -or -not $Exited) { return 'timeout_forced_kill' }
    if ($ExitCode -ne 0) {
        if ([string]::IsNullOrWhiteSpace($StdErr)) { return 'nonzero_exit_empty_stderr' }
        return 'nonzero_exit_with_error'
    }
    if (-not [string]::IsNullOrWhiteSpace($StdErr)) { return 'exit_zero_unexpected_stderr' }
    return 'clean_disconnect_on_revoke'
}

function Classify-McpRevokedReconnect {
    param(
        [bool]$ProcessStarted,
        [bool]$Exited,
        [int]$ExitCode,
        [AllowEmptyString()][string]$StdErr = '',
        [bool]$TimedOut,
        [bool]$ForcedKill,
        [int]$ResponseCount
    )
    if (-not $ProcessStarted) { return 'process_start_failed' }
    if ($TimedOut -or $ForcedKill -or -not $Exited) { return 'timeout_forced_kill' }
    if ($ResponseCount -gt 0) { return 'unexpected_protocol_response' }
    if ($ExitCode -eq 0) { return 'unexpected_exit_zero' }
    $trimmed = if ($null -eq $StdErr) { '' } else { $StdErr.Trim() }
    if ($trimmed -ceq 'Rug MCP host active connection capacity reached.') {
        return 'capacity_reached'
    }
    if ($ExitCode -eq 1 -and $trimmed -ceq 'Rug MCP relay could not connect or transport the session.') {
        return 'expected_connection_rejected'
    }
    return 'unexpected_nonzero_failure'
}

function Test-McpLiveRevokeDecision {
    param(
        [bool]$AliveBeforeRevoke,
        [bool]$RevokeInvoked,
        [bool]$LiveExited,
        [int]$LiveExitCode,
        [AllowEmptyString()][string]$LiveStdErr = '',
        [bool]$LiveTimedOut,
        [bool]$LiveForcedKill,
        [string]$ReconnectClassification,
        [bool]$RecreatedSessionPassed
    )
    $disconnectClass = Classify-McpLiveRevokeDisconnect -Exited $LiveExited -ExitCode $LiveExitCode -StdErr $LiveStdErr -TimedOut $LiveTimedOut -ForcedKill $LiveForcedKill
    $errors = [System.Collections.Generic.List[string]]::new()
    if (-not $AliveBeforeRevoke) { $errors.Add('Relay process was not alive before McpRevoke was invoked') }
    if (-not $RevokeInvoked) { $errors.Add('McpRevoke was not invoked') }
    if ($disconnectClass -ne 'clean_disconnect_on_revoke') {
        $errors.Add("Live revoke disconnect classified as '$disconnectClass' (exit=$LiveExitCode, timedOut=$LiveTimedOut, forcedKill=$LiveForcedKill)")
    }
    if ($ReconnectClassification -ne 'expected_connection_rejected') {
        $errors.Add("Revoked credential reconnect classified as '$ReconnectClassification' (expected 'expected_connection_rejected')")
    }
    if (-not $RecreatedSessionPassed) { $errors.Add('Re-created MCP authorization did not establish a working session') }
    return [ordered]@{
        ok                      = ($errors.Count -eq 0)
        disconnectClass         = $disconnectClass
        reconnectClassification = $ReconnectClassification
        errors                  = @($errors)
    }
}

function Test-LegacyScenarioKLogReplay {
    param(
        [Parameter(Mandatory)][string]$LogText
    )
    $errors = [System.Collections.Generic.List[string]]::new()

    # Normalize CRLF and CR to LF so both LF and CRLF inputs are handled uniformly.
    $normalized = $LogText.Replace("`r`n", "`n").Replace("`r", "`n")
    $rawLines = $normalized.Split("`n")
    $fields = @{}

    function Set-UniqueField([string]$CanonicalKey, $Value) {
        if ($fields.ContainsKey($CanonicalKey)) {
            $errors.Add("Duplicate or conflicting field '$CanonicalKey' in legacy K log")
            return
        }
        $fields[$CanonicalKey] = $Value
    }

    for ($idx = 0; $idx -lt $rawLines.Count; $idx++) {
        $line = $rawLines[$idx]
        # Allow only a single trailing empty element produced by a final newline.
        if ($line.Length -eq 0 -and $idx -eq ($rawLines.Count - 1)) { continue }
        if ($line.Length -eq 0) {
            $errors.Add("Unexpected blank line at line $($idx + 1) in legacy K log")
            continue
        }

        if ($line -cmatch '^aliveBeforeRevoke=(True|False)$') {
            Set-UniqueField 'aliveBeforeRevoke' ($Matches[1] -eq 'True')
        } elseif ($line -cmatch '^(disconnectReason|disconnectClass)=([A-Za-z0-9_]+)$') {
            Set-UniqueField 'disconnectReason' $Matches[2]
        } elseif ($line -cmatch '^liveExit=(-?\d+)$') {
            Set-UniqueField 'liveExit' ([int]$Matches[1])
        } elseif ($line -cmatch '^liveErr=(.*)$') {
            Set-UniqueField 'liveErr' $Matches[1]
        } elseif ($line -cmatch '^reconnectRejected=(True|False) \(reconnExit=(-?\d+)\)$') {
            Set-UniqueField 'reconnectRejected' ($Matches[1] -eq 'True')
            Set-UniqueField 'reconnExit' ([int]$Matches[2])
        } elseif ($line -cmatch '^recreatedOk=(True|False)(?: \(desc1=[^\r\n]+ desc2=[^\r\n]+\))?$') {
            Set-UniqueField 'recreatedOk' ($Matches[1] -eq 'True')
        } elseif ($line -cmatch '^eval=(\{.*\})$') {
            Set-UniqueField 'eval' $Matches[1]
            try { $null = $Matches[1] | ConvertFrom-Json -ErrorAction Stop }
            catch { $errors.Add("Malformed JSON in eval line at line $($idx + 1)") }
        } else {
            $errors.Add("Unrecognized or malformed line $($idx + 1) in legacy K log: '$line'")
        }
    }

    foreach ($req in @('aliveBeforeRevoke', 'disconnectReason', 'liveExit', 'liveErr', 'reconnectRejected', 'reconnExit', 'recreatedOk')) {
        if (-not $fields.ContainsKey($req)) {
            $errors.Add("Missing required field '$req' in legacy K log")
        }
    }

    if ($errors.Count -gt 0) {
        return [ordered]@{ ok = $false; mode = 'legacy_compat_replay'; reconnErrCaptured = $false; errors = @($errors) }
    }

    $alive       = [bool]$fields['aliveBeforeRevoke']
    $discReason  = [string]$fields['disconnectReason']
    $liveExit    = [int]$fields['liveExit']
    $liveErr     = [string]$fields['liveErr']
    $reconnRej   = [bool]$fields['reconnectRejected']
    $reconnExit  = [int]$fields['reconnExit']
    $recreatedOk = [bool]$fields['recreatedOk']

    if (-not $alive) { $errors.Add('aliveBeforeRevoke is False') }
    if ($discReason -ne 'clean_disconnect_on_revoke') { $errors.Add("Legacy log recorded non-clean disconnectReason='$discReason'") }
    $liveClass = Classify-McpLiveRevokeDisconnect -Exited $true -ExitCode $liveExit -StdErr $liveErr -TimedOut ($discReason -eq 'timeout_forced_kill') -ForcedKill ($discReason -eq 'timeout_forced_kill')
    if ($liveClass -ne 'clean_disconnect_on_revoke') { $errors.Add("Live exit/stderr classified as '$liveClass'") }
    if (-not $reconnRej) { $errors.Add('Legacy log recorded reconnectRejected=False') }
    if ($reconnExit -ne 1) { $errors.Add("Legacy log recorded reconnExit=$reconnExit (expected 1)") }
    if (-not $recreatedOk) { $errors.Add('Legacy log recorded recreatedOk=False') }

    return [ordered]@{
        ok                = ($errors.Count -eq 0)
        mode              = 'legacy_compat_replay'
        reconnErrCaptured = $false
        disconnectReason  = $discReason
        liveClass         = $liveClass
        liveExit          = $liveExit
        reconnExit        = $reconnExit
        reconnectRejected = $reconnRej
        recreatedOk       = $recreatedOk
        errors            = @($errors)
    }
}

function Test-LuaScenarioIHostLog {
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$HostLogLines,
        [Parameter(Mandatory)][string]$PluginId,
        [bool]$UiNoInstance
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    $startRegex = "PluginId = $([regex]::Escape($PluginId)), InstanceId = ([0-9a-fA-F\-]{36}), RunGeneration = (\d+), .* type=Start result=Success"
    $starts = @()
    foreach ($l in $HostLogLines) {
        if ($l -match $startRegex) {
            $starts += [pscustomobject]@{ InstanceId = $Matches[1].ToLowerInvariant(); RunGen = [int]$Matches[2] }
        }
    }
    if ($starts.Count -ne 1) {
        $errors.Add("Expected exactly 1 successful Start for '$PluginId', found $($starts.Count)")
        return [ordered]@{ ok = $false; errors = @($errors) }
    }
    $instId = $starts[0].InstanceId
    $runGen = $starts[0].RunGen
    if ($runGen -lt 1) { $errors.Add("Invalid RunGeneration: $runGen") }

    $initCount = @($HostLogLines | Where-Object { $_ -match "\[$PluginId\] INIT\b" }).Count
    if ($initCount -ne 1) { $errors.Add("Expected exactly 1 INIT log for '$PluginId', found $initCount") }

    $runTickRegex = "PluginId = $([regex]::Escape($PluginId)), InstanceId = $([regex]::Escape($instId)), RunGeneration = $runGen, .* type=Sleep result=Success"
    $tickCount = @($HostLogLines | Where-Object { $_ -match $runTickRegex }).Count
    if ($tickCount -lt 1) { $errors.Add("Expected instance $instId (gen=$runGen) to execute at least one Sleep tick, found $tickCount") }

    $stopRegex = "PluginId = $([regex]::Escape($PluginId)), InstanceId = $([regex]::Escape($instId)), RunGeneration = $runGen, .* type=Stop result=Success"
    $stopOpCount = @($HostLogLines | Where-Object { $_ -match $stopRegex }).Count
    if ($stopOpCount -ne 1) { $errors.Add("Expected exactly 1 successful Stop for same instance $instId (gen=$runGen), found $stopOpCount") }

    $stopLuaCount = @($HostLogLines | Where-Object { $_ -match "\[$PluginId\] STOP\b" }).Count
    if ($stopLuaCount -ne 1) { $errors.Add("Expected exactly 1 STOP log for '$PluginId', found $stopLuaCount") }

    if (-not $UiNoInstance) { $errors.Add('UI did not confirm no running instance after Stop') }

    return [ordered]@{
        ok         = ($errors.Count -eq 0)
        instanceId = $instId
        runGen     = $runGen
        initCount  = $initCount
        tickCount  = $tickCount
        stopCount  = $stopLuaCount
        errors     = @($errors)
    }
}

function Test-Negative7PublishAtomicity {
    param(
        [int]$ExitCode,
        [string]$CombinedOutput,
        [bool]$AllExistingFilesIntact
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    if ($ExitCode -eq 0) { $errors.Add('Simulated failure publish unexpectedly returned exitCode=0') }
    if ($CombinedOutput -notmatch 'STAGE manifest_written') { $errors.Add('Publish failed before reaching STAGE manifest_written') }
    if ($CombinedOutput -notmatch 'STAGE_SIMULATE_FAILURE_HIT') { $errors.Add('Publish failed before reaching injected STAGE_SIMULATE_FAILURE_HIT') }
    if (-not $AllExistingFilesIntact) { $errors.Add('Existing release directory files or hashes changed after failed publish') }
    return [ordered]@{ ok = ($errors.Count -eq 0); errors = @($errors) }
}
