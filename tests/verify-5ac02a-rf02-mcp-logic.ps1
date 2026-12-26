[CmdletBinding()]
param(
    [string]$LiveRunDir = '',
    [string]$RunName = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Verify5Ac02aLogic.ps1')

if ([string]::IsNullOrWhiteSpace($LiveRunDir)) {
    $LiveRunDir = Join-Path $repoRoot 'artifacts\5ac02a-evidence\runs\run-live-20261225-112840-c8a30d'
}
$LiveRunDir = [System.IO.Path]::GetFullPath($LiveRunDir)

$evParent = Join-Path $repoRoot 'artifacts\5ac02a-evidence\review-fix-02\runs'
[System.IO.Directory]::CreateDirectory($evParent) | Out-Null
if ([string]::IsNullOrWhiteSpace($RunName)) {
    $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
    $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 6)
    $RunName = "rf02-mcp-$stamp-$suffix"
}
$runRoot = Join-Path $evParent $RunName
[System.IO.Directory]::CreateDirectory($runRoot) | Out-Null
Write-Output "STAGE rf02_run_root path=$runRoot replaySource=$LiveRunDir"

$results = [System.Collections.Generic.List[object]]::new()
function Record-Case([string]$Name, [bool]$Passed, [string]$Detail = '') {
    $results.Add([ordered]@{ name = $Name; passed = $Passed; detail = $Detail })
    $tag = if ($Passed) { 'PASS' } else { 'FAIL' }
    Write-Output "RF02 [$tag] $Name $Detail"
    if (-not $Passed) { throw "RF02 check failed: $Name ($Detail)" }
}

# ============================================================================
# 1. Offline Positive Replay of Original Live J & K Logs
# ============================================================================
$jLines = [System.IO.File]::ReadAllLines((Join-Path $LiveRunDir 'scenarioJ-mcp.log'), [System.Text.Encoding]::UTF8)
$respIdx = [Array]::IndexOf($jLines, '--- RESPONSES ---')
if ($respIdx -lt 0) { throw 'Could not locate --- RESPONSES --- marker in scenarioJ-mcp.log' }
$liveResponses = @($jLines[($respIdx + 1)..($jLines.Count - 1)] | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
$jReplay = Test-McpHandshakeAndReadOnlyCall -ResponseLines $liveResponses -ExpectedPluginId 'portable_probe'
Record-Case 'replay_live_J_strict_contract' $jReplay.ok "errors=$($jReplay.errors -join '; ')"

$kText = [System.IO.File]::ReadAllText((Join-Path $LiveRunDir 'scenarioK-mcp-revoked.log'), [System.Text.Encoding]::UTF8)
$kReplay = Test-LegacyScenarioKLogReplay -LogText $kText
Record-Case 'replay_live_K_strict_revoke' ($kReplay.ok -and $kReplay.mode -eq 'legacy_compat_replay' -and $kReplay.reconnErrCaptured -eq $false) "mode=$($kReplay.mode) reconnErrCaptured=$($kReplay.reconnErrCaptured) disconnect=$($kReplay.disconnectReason)"

# ============================================================================
# 2. Relay Disconnect & Reconnect Classification Counterexamples
# ============================================================================
$d0 = Test-McpLiveRevokeDecision -AliveBeforeRevoke $true -RevokeInvoked $true -LiveExited $true -LiveExitCode 0 -LiveStdErr '' -LiveTimedOut $false -LiveForcedKill $false -ReconnectClassification 'expected_connection_rejected' -RecreatedSessionPassed $true
Record-Case 'disconnect_exit0_clean_pass' ($d0.ok -and $d0.disconnectClass -eq 'clean_disconnect_on_revoke')

$d42 = Test-McpLiveRevokeDecision -AliveBeforeRevoke $true -RevokeInvoked $true -LiveExited $true -LiveExitCode 42 -LiveStdErr 'crash' -LiveTimedOut $false -LiveForcedKill $false -ReconnectClassification 'expected_connection_rejected' -RecreatedSessionPassed $true
Record-Case 'disconnect_exit42_rejected' (-not $d42.ok -and $d42.disconnectClass -eq 'nonzero_exit_with_error')

$dNzEmpty = Test-McpLiveRevokeDecision -AliveBeforeRevoke $true -RevokeInvoked $true -LiveExited $true -LiveExitCode 1 -LiveStdErr '' -LiveTimedOut $false -LiveForcedKill $false -ReconnectClassification 'expected_connection_rejected' -RecreatedSessionPassed $true
Record-Case 'disconnect_nonzero_empty_stderr_rejected' (-not $dNzEmpty.ok -and $dNzEmpty.disconnectClass -eq 'nonzero_exit_empty_stderr')

$dZeroStderr = Test-McpLiveRevokeDecision -AliveBeforeRevoke $true -RevokeInvoked $true -LiveExited $true -LiveExitCode 0 -LiveStdErr 'Rug MCP relay could not connect or transport the session.' -LiveTimedOut $false -LiveForcedKill $false -ReconnectClassification 'expected_connection_rejected' -RecreatedSessionPassed $true
Record-Case 'disconnect_exit0_unexpected_stderr_rejected' (-not $dZeroStderr.ok -and $dZeroStderr.disconnectClass -eq 'exit_zero_unexpected_stderr')

$dTimeout = Test-McpLiveRevokeDecision -AliveBeforeRevoke $true -RevokeInvoked $true -LiveExited $false -LiveExitCode -999 -LiveStdErr '' -LiveTimedOut $true -LiveForcedKill $true -ReconnectClassification 'expected_connection_rejected' -RecreatedSessionPassed $true
Record-Case 'disconnect_timeout_forced_kill_rejected' (-not $dTimeout.ok -and $dTimeout.disconnectClass -eq 'timeout_forced_kill')

# Reconnect classification counterexamples
$rcExpected = Classify-McpRevokedReconnect -ProcessStarted $true -Exited $true -ExitCode 1 -StdErr 'Rug MCP relay could not connect or transport the session.' -TimedOut $false -ForcedKill $false -ResponseCount 0
Record-Case 'reconnect_expected_rejected_class' ($rcExpected -eq 'expected_connection_rejected')
$rcStartFail = Classify-McpRevokedReconnect -ProcessStarted $false -Exited $false -ExitCode -1 -StdErr '' -TimedOut $false -ForcedKill $false -ResponseCount 0
Record-Case 'reconnect_start_failed_rejected' ($rcStartFail -eq 'process_start_failed' -and -not (Test-McpLiveRevokeDecision -AliveBeforeRevoke $true -RevokeInvoked $true -LiveExited $true -LiveExitCode 0 -LiveStdErr '' -LiveTimedOut $false -LiveForcedKill $false -ReconnectClassification $rcStartFail -RecreatedSessionPassed $true).ok)
$rcTimeout = Classify-McpRevokedReconnect -ProcessStarted $true -Exited $false -ExitCode -999 -StdErr '' -TimedOut $true -ForcedKill $true -ResponseCount 0
Record-Case 'reconnect_timeout_rejected' ($rcTimeout -eq 'timeout_forced_kill')
$rcArbitrary = Classify-McpRevokedReconnect -ProcessStarted $true -Exited $true -ExitCode 42 -StdErr 'unhandled crash' -TimedOut $false -ForcedKill $false -ResponseCount 0
Record-Case 'reconnect_arbitrary_exit42_rejected' ($rcArbitrary -eq 'unexpected_nonzero_failure')
$rcResp = Classify-McpRevokedReconnect -ProcessStarted $true -Exited $true -ExitCode 1 -StdErr 'err' -TimedOut $false -ForcedKill $false -ResponseCount 1
Record-Case 'reconnect_unexpected_response_rejected' ($rcResp -eq 'unexpected_protocol_response')

# ============================================================================
# 3. Strict 3-Tool Read-Only Contract & JSON-RPC Counterexamples
# ============================================================================
$goodInit = $liveResponses[0]
$goodTools = $liveResponses[1]
$goodCall = $liveResponses[2]

function Make-ToolsLine([object[]]$ToolObjs) {
    return (@{ jsonrpc = '2.0'; id = 2; result = @{ tools = $ToolObjs } } | ConvertTo-Json -Depth 6 -Compress)
}
$tPlugins   = [ordered]@{ name = 'rug_list_plugins';   annotations = [ordered]@{ readOnlyHint = $true; openWorldHint = $false } }
$tInstances = [ordered]@{ name = 'rug_list_instances'; annotations = [ordered]@{ readOnlyHint = $true; openWorldHint = $false } }
$tGetInst   = [ordered]@{ name = 'rug_get_instance';   annotations = [ordered]@{ readOnlyHint = $true; openWorldHint = $false } }

Record-Case 'tools_missing_rug_list_plugins_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, (Make-ToolsLine @($tInstances, $tGetInst)), $goodCall) 'portable_probe').ok)
Record-Case 'tools_missing_rug_list_instances_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, (Make-ToolsLine @($tPlugins, $tGetInst)), $goodCall) 'portable_probe').ok)
Record-Case 'tools_missing_rug_get_instance_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, (Make-ToolsLine @($tPlugins, $tInstances)), $goodCall) 'portable_probe').ok)
Record-Case 'tools_duplicate_name_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, (Make-ToolsLine @($tPlugins, $tPlugins, $tInstances)), $goodCall) 'portable_probe').ok)

$tUnknown = [ordered]@{ name = 'rug_extra_readonly'; annotations = [ordered]@{ readOnlyHint = $true; openWorldHint = $false } }
Record-Case 'tools_unknown_readonly_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, (Make-ToolsLine @($tPlugins, $tInstances, $tGetInst, $tUnknown)), $goodCall) 'portable_probe').ok)
Record-Case 'tools_unknown_replacing_required_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, (Make-ToolsLine @($tPlugins, $tInstances, $tUnknown)), $goodCall) 'portable_probe').ok)

$tStringBool = [ordered]@{ name = 'rug_list_plugins'; annotations = [ordered]@{ readOnlyHint = 'true'; openWorldHint = $false } }
Record-Case 'tools_readonly_string_true_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, (Make-ToolsLine @($tStringBool, $tInstances, $tGetInst)), $goodCall) 'portable_probe').ok)

$tOpenWorld = [ordered]@{ name = 'rug_list_plugins'; annotations = [ordered]@{ readOnlyHint = $true; openWorldHint = $true } }
Record-Case 'tools_openworld_true_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, (Make-ToolsLine @($tOpenWorld, $tInstances, $tGetInst)), $goodCall) 'portable_probe').ok)

$badIdTools = '{"jsonrpc":"2.0","id":99,"result":{"tools":[{"name":"rug_list_plugins","annotations":{"readOnlyHint":true,"openWorldHint":false}},{"name":"rug_list_instances","annotations":{"readOnlyHint":true,"openWorldHint":false}},{"name":"rug_get_instance","annotations":{"readOnlyHint":true,"openWorldHint":false}}]}}'
Record-Case 'jsonrpc_wrong_id_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, $badIdTools, $goodCall) 'portable_probe').ok)

$strIdTools = '{"jsonrpc":"2.0","id":"2","result":{"tools":[{"name":"rug_list_plugins","annotations":{"readOnlyHint":true,"openWorldHint":false}},{"name":"rug_list_instances","annotations":{"readOnlyHint":true,"openWorldHint":false}},{"name":"rug_get_instance","annotations":{"readOnlyHint":true,"openWorldHint":false}}]}}'
Record-Case 'jsonrpc_string_id_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, $strIdTools, $goodCall) 'portable_probe').ok)

$rpcErrorCall = '{"jsonrpc":"2.0","id":3,"error":{"code":-32603,"message":"internal error"}}'
Record-Case 'jsonrpc_error_object_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, $goodTools, $rpcErrorCall) 'portable_probe').ok)

$toolErrorCall = '{"jsonrpc":"2.0","id":3,"result":{"isError":true,"content":[{"type":"text","text":"unauthorized"}]}}'
Record-Case 'jsonrpc_tool_isError_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, $goodTools, $toolErrorCall) 'portable_probe').ok)

# ============================================================================
# 4. Review Fix 03 Strict Counterexamples
# ============================================================================
$rcCapacity = Classify-McpRevokedReconnect -ProcessStarted $true -Exited $true -ExitCode 1 -StdErr 'Rug MCP host active connection capacity reached.' -TimedOut $false -ForcedKill $false -ResponseCount 0
Record-Case 'rf03_reconnect_capacity_reached_rejected' ($rcCapacity -eq 'capacity_reached' -and -not (Test-McpLiveRevokeDecision -AliveBeforeRevoke $true -RevokeInvoked $true -LiveExited $true -LiveExitCode 0 -LiveStdErr '' -LiveTimedOut $false -LiveForcedKill $false -ReconnectClassification $rcCapacity -RecreatedSessionPassed $true).ok)

$rcArbitraryConn = Classify-McpRevokedReconnect -ProcessStarted $true -Exited $true -ExitCode 1 -StdErr 'connection reset by peer' -TimedOut $false -ForcedKill $false -ResponseCount 0
Record-Case 'rf03_reconnect_arbitrary_connection_error_rejected' ($rcArbitraryConn -eq 'unexpected_nonzero_failure')

$rcExtraEx = Classify-McpRevokedReconnect -ProcessStarted $true -Exited $true -ExitCode 1 -StdErr "Rug MCP relay could not connect or transport the session.`nSystem.IO.IOException: extra detail" -TimedOut $false -ForcedKill $false -ResponseCount 0
Record-Case 'rf03_reconnect_extra_exception_rejected' ($rcExtraEx -eq 'unexpected_nonzero_failure')

$kBadReconn = $kText -replace 'reconnectRejected=True', 'reconnectRejected=False'
Record-Case 'rf03_legacyK_reconnectRejected_false_rejected' (-not (Test-LegacyScenarioKLogReplay -LogText $kBadReconn).ok)

$kBadDisc = $kText -replace 'disconnectReason=clean_disconnect_on_revoke', 'disconnectReason=timeout_forced_kill'
Record-Case 'rf03_legacyK_disconnectReason_timeout_rejected' (-not (Test-LegacyScenarioKLogReplay -LogText $kBadDisc).ok)

$kMissingExit = ($kText -split "`r?`n" | Where-Object { $_ -notmatch '^liveExit=' }) -join "`n"
Record-Case 'rf03_legacyK_missing_liveExit_rejected' (-not (Test-LegacyScenarioKLogReplay -LogText $kMissingExit).ok)

$kMissingRecr = ($kText -split "`r?`n" | Where-Object { $_ -notmatch '^recreatedOk=' }) -join "`n"
Record-Case 'rf03_legacyK_missing_recreatedOk_rejected' (-not (Test-LegacyScenarioKLogReplay -LogText $kMissingRecr).ok)

$floatId1 = '{"jsonrpc":"2.0","id":1.4,"result":{"protocolVersion":"2025-11-25","serverInfo":{"name":"Rug"}}}'
Record-Case 'rf03_jsonrpc_float_id_1_4_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($floatId1, $goodTools, $goodCall) 'portable_probe').ok)

$floatId2 = '{"jsonrpc":"2.0","id":2.4,"result":{"tools":[{"name":"rug_list_plugins","annotations":{"readOnlyHint":true,"openWorldHint":false}},{"name":"rug_list_instances","annotations":{"readOnlyHint":true,"openWorldHint":false}},{"name":"rug_get_instance","annotations":{"readOnlyHint":true,"openWorldHint":false}}]}}'
Record-Case 'rf03_jsonrpc_float_id_2_4_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, $floatId2, $goodCall) 'portable_probe').ok)

$floatId3 = '{"jsonrpc":"2.0","id":3.4,"result":{"content":[],"structuredContent":{"items":[{"pluginId":"portable_probe"}]}}}'
Record-Case 'rf03_jsonrpc_float_id_3_4_rejected' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, $goodTools, $floatId3) 'portable_probe').ok)

$arrId1  = '{"jsonrpc":"2.0","id":[1],"result":{"protocolVersion":"2025-11-25"}}'
$objId1  = '{"jsonrpc":"2.0","id":{"v":1},"result":{"protocolVersion":"2025-11-25"}}'
$nullId1 = '{"jsonrpc":"2.0","id":null,"result":{"protocolVersion":"2025-11-25"}}'
$boolId1 = '{"jsonrpc":"2.0","id":true,"result":{"protocolVersion":"2025-11-25"}}'
$nonIntAllRejected = (-not (Test-McpHandshakeAndReadOnlyCall @($arrId1, $goodTools, $goodCall) 'portable_probe').ok) -and
                     (-not (Test-McpHandshakeAndReadOnlyCall @($objId1, $goodTools, $goodCall) 'portable_probe').ok) -and
                     (-not (Test-McpHandshakeAndReadOnlyCall @($nullId1, $goodTools, $goodCall) 'portable_probe').ok) -and
                     (-not (Test-McpHandshakeAndReadOnlyCall @($boolId1, $goodTools, $goodCall) 'portable_probe').ok)
Record-Case 'rf03_jsonrpc_array_object_null_bool_id_rejected' $nonIntAllRejected

# ============================================================================
# 5. Review Fix 04 Legacy K Strict Line-by-Line Parser Counterexamples
# ============================================================================
$kLf   = $kText.Replace("`r`n", "`n")
$kCrlf = $kLf.Replace("`n", "`r`n")
Record-Case 'rf04_legacyK_lf_and_crlf_both_pass' ((Test-LegacyScenarioKLogReplay -LogText $kLf).ok -and (Test-LegacyScenarioKLogReplay -LogText $kCrlf).ok)

$kDup = $kLf.TrimEnd("`n") + "`nliveExit=1`n"
Record-Case 'rf04_legacyK_duplicate_field_rejected' (-not (Test-LegacyScenarioKLogReplay -LogText $kDup).ok)

$kSyn = $kLf.TrimEnd("`n") + "`ndisconnectClass=clean_disconnect_on_revoke`n"
Record-Case 'rf04_legacyK_synonym_collision_rejected' (-not (Test-LegacyScenarioKLogReplay -LogText $kSyn).ok)

$kFloatReconn = $kLf -replace '\(reconnExit=1\)', '(reconnExit=1.4)'
Record-Case 'rf04_legacyK_float_reconnExit_1_4_rejected' (-not (Test-LegacyScenarioKLogReplay -LogText $kFloatReconn).ok)

$kMultiStderr = $kLf -replace '(?m)^liveErr=$', "liveErr=`n   at Rug.Mcp.InspectionPipeRelay.RunAsync()"
Record-Case 'rf04_legacyK_multiline_stderr_rejected' (-not (Test-LegacyScenarioKLogReplay -LogText $kMultiStderr).ok)

$summary = [ordered]@{
    unit         = '5-AC-02A-Review-Fix-02-03-04'
    replaySource = $LiveRunDir
    totalCases   = $results.Count
    passedCases  = @($results | Where-Object { $_.passed }).Count
    allPassed    = (@($results | Where-Object { -not $_.passed }).Count -eq 0)
    cases        = $results
}
$sumPath = Join-Path $runRoot 'summary.json'
[System.IO.File]::WriteAllText($sumPath, ($summary | ConvertTo-Json -Depth 4) + "`n", $utf8NoBom)
Write-Output "RF02_SUMMARY passed=$($summary.passedCases)/$($summary.totalCases) summary=$sumPath"
Write-Output '5-AC-02A RF02 MCP LOGIC PASS'
