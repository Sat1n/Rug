# Shared deterministic assertion logic for 5-AC-02A Review Fix 01
# Dot-sourced by tests/verify-5ac02a-portable.ps1 and tests/verify-5ac02a-rf01-negatives.ps1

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

    # 1. initialize (id=1)
    $r1 = $parsed[0]
    if ($r1.jsonrpc -ne '2.0' -or $r1.id -ne 1 -or $null -ne $r1.error -or $null -eq $r1.result -or [string]::IsNullOrWhiteSpace([string]$r1.result.protocolVersion)) {
        $errors.Add('initialize (id=1) failed JSON-RPC result/error validation')
    }

    # 2. tools/list (id=2)
    $r2 = $parsed[1]
    if ($r2.jsonrpc -ne '2.0' -or $r2.id -ne 2 -or $null -ne $r2.error -or $null -eq $r2.result -or $null -eq $r2.result.tools) {
        $errors.Add('tools/list (id=2) failed JSON-RPC result/error validation')
    } else {
        $tools = @($r2.result.tools)
        $toolNames = @($tools | ForEach-Object { [string]$_.name })
        if ($toolNames -notcontains 'rug_list_plugins') {
            $errors.Add('tools/list missing expected read-only tool rug_list_plugins')
        }
        foreach ($forbidden in @('rug_start', 'rug_stop', 'rug_grant', 'rug_click')) {
            if ($toolNames -contains $forbidden) {
                $errors.Add("tools/list exposed forbidden mutating tool '$forbidden'")
            }
        }
        foreach ($t in $tools) {
            if (-not ($t.annotations -and $t.annotations.readOnlyHint -eq $true)) {
                $errors.Add("Tool '$($t.name)' does not declare readOnlyHint=true")
            }
        }
    }

    # 3. tools/call rug_list_plugins (id=3)
    $r3 = $parsed[2]
    if ($r3.jsonrpc -ne '2.0' -or $r3.id -ne 3 -or $null -ne $r3.error -or $null -eq $r3.result) {
        $errors.Add('tools/call (id=3) failed JSON-RPC result/error validation')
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

function Test-McpLiveRevokeDecision {
    param(
        [bool]$AliveBeforeRevoke,
        [bool]$RevokeInvoked,
        [string]$DisconnectReason,
        [bool]$ForcedKill,
        [bool]$TimedOut,
        [bool]$ReconnectRejected,
        [bool]$RecreatedSessionPassed
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    if (-not $AliveBeforeRevoke) { $errors.Add('Relay process was not alive before McpRevoke was invoked') }
    if (-not $RevokeInvoked) { $errors.Add('McpRevoke was not invoked') }
    if ($TimedOut) { $errors.Add('Live relay did not disconnect before timeout') }
    if ($ForcedKill) { $errors.Add('Live relay required forced kill instead of clean disconnect') }
    if ($DisconnectReason -ne 'clean_disconnect_on_revoke') { $errors.Add("Unexpected disconnectReason: '$DisconnectReason'") }
    if (-not $ReconnectRejected) { $errors.Add('Revoked one-time credential was not rejected on reconnect') }
    if (-not $RecreatedSessionPassed) { $errors.Add('Re-created MCP authorization did not establish a working session') }
    return [ordered]@{ ok = ($errors.Count -eq 0); errors = @($errors) }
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
