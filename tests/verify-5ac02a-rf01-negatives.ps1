[CmdletBinding()]
param(
    [string]$RunName = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Verify5Ac02aLogic.ps1')

$evParent = Join-Path $repoRoot 'artifacts\5ac02a-evidence\review-fix-01\runs'
[System.IO.Directory]::CreateDirectory($evParent) | Out-Null
if ([string]::IsNullOrWhiteSpace($RunName)) {
    $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
    $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 6)
    $RunName = "rf01-neg-$stamp-$suffix"
}
$runRoot = Join-Path $evParent $RunName
[System.IO.Directory]::CreateDirectory($runRoot) | Out-Null
Write-Output "STAGE rf01_neg_root path=$runRoot"

function Save-Log([string]$Name, [string]$Text) {
    $p = Join-Path $runRoot $Name
    [System.IO.File]::WriteAllText($p, $Text, $utf8NoBom)
    return $p
}

function Get-Sha256Lower([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

$pwshExe = 'C:\Program Files\PowerShell\7\pwsh.exe'
$pubScript = Join-Path $repoRoot 'scripts\publish-rug.ps1'
$checks = [System.Collections.Generic.List[object]]::new()

function Record-Case([string]$Name, [bool]$Passed, [string]$Detail = '') {
    $checks.Add([ordered]@{ name = $Name; passed = $Passed; detail = $Detail })
    $tag = if ($Passed) { 'PASS' } else { 'FAIL' }
    Write-Output "RF01_NEG [$tag] $Name $Detail"
    if (-not $Passed) { throw "RF01 negative check failed: $Name ($Detail)" }
}

function Invoke-PublishIso([string[]]$Arguments) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new($pwshExe)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = $repoRoot
    $psi.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    foreach ($a in (@('-NoProfile', '-NonInteractive', '-File', $pubScript) + $Arguments)) { [void]$psi.ArgumentList.Add($a) }
    $p = [System.Diagnostics.Process]::Start($psi)
    $oT = $p.StandardOutput.ReadToEndAsync()
    $eT = $p.StandardError.ReadToEndAsync()
    $p.WaitForExit()
    $out = $oT.GetAwaiter().GetResult()
    $err = $eT.GetAwaiter().GetResult()
    return [pscustomobject]@{ ExitCode = $p.ExitCode; Combined = ($out + $(if ($err) { "`n[STDERR]`n" + $err } else { '' })) }
}

function Copy-CleanSamples([string]$DestRoot) {
    foreach ($sn in @('calculator-minimal', 'calculator-recovery')) {
        $src = Join-Path $repoRoot "samples\$sn"
        $dst = Join-Path $DestRoot $sn
        [System.IO.Directory]::CreateDirectory((Join-Path $dst 'plugin')) | Out-Null
        Copy-Item -LiteralPath (Join-Path $src 'README.md') -Destination (Join-Path $dst 'README.md') -Force
        foreach ($f in (Get-ChildItem -LiteralPath (Join-Path $src 'plugin') -File)) {
            Copy-Item -LiteralPath $f.FullName -Destination (Join-Path (Join-Path $dst 'plugin') $f.Name) -Force
        }
    }
}

$workBase = Join-Path ([System.IO.Path]::GetTempPath()) ("rug-5ac02a-rf01-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
[System.IO.Directory]::CreateDirectory($workBase) | Out-Null

try {
    # ========================================================================
    # P1-1: Undeclared / hidden sentinel files in samples/ MUST NOT enter release or ZIP
    # ========================================================================
    $s1 = Join-Path $workBase 'samples-undeclared'
    Copy-CleanSamples $s1
    $injectedFiles = @(
        'calculator-minimal\plugin\local-debug.log',
        'calculator-minimal\plugin\local-test.pfx',
        'calculator-minimal\plugin\.env',
        'calculator-recovery\plugin\temp-config.json',
        'calculator-recovery\plugin\undeclared-shot.png',
        'calculator-recovery\plugin\undeclared-helper.lua'
    )
    foreach ($rel in $injectedFiles) {
        $fp = Join-Path $s1 $rel
        [System.IO.File]::WriteAllText($fp, "HARMLESS-SENTINEL-$rel`n", $utf8NoBom)
        if ($rel -like '*\.env') {
            [System.IO.File]::SetAttributes($fp, [System.IO.FileAttributes]::Hidden)
        }
    }
    $out1 = Join-Path $workBase 'out-p1-1'
    $r1 = Invoke-PublishIso @('-Runtime', 'win-x64', '-OutputRoot', $out1, '-ReleaseTag', 'p1-undeclared', '-SamplesSourceRoot', $s1, '-NoRestore')
    $null = Save-Log 'p1-1-undeclared.log' $r1.Combined
    $port1 = Join-Path $out1 'p1-undeclared\Rug-1.0.0-win-x64'
    $zip1 = Join-Path $out1 'p1-undeclared\Rug-1.0.0-win-x64.zip'
    $leakedStage = @()
    if ($r1.ExitCode -eq 0) {
        $allStage = @([System.IO.Directory]::EnumerateFiles((Join-Path $port1 'samples'), '*', [System.IO.SearchOption]::AllDirectories))
        foreach ($inj in @('local-debug.log', 'local-test.pfx', '.env', 'temp-config.json', 'undeclared-shot.png', 'undeclared-helper.lua')) {
            if (@($allStage | Where-Object { ([System.IO.Path]::GetFileName($_)) -ieq $inj }).Count -gt 0) { $leakedStage += $inj }
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $za = [System.IO.Compression.ZipFile]::OpenRead($zip1)
        try {
            $zipNames = @($za.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
            foreach ($inj in @('local-debug.log', 'local-test.pfx', '.env', 'temp-config.json', 'undeclared-shot.png', 'undeclared-helper.lua')) {
                if (@($zipNames | Where-Object { $_ -like "*/$inj" }).Count -gt 0) { $leakedStage += "zip:$inj" }
            }
        } finally { $za.Dispose() }
    }
    Record-Case 'P1_1_undeclared_and_hidden_excluded' ($r1.ExitCode -eq 0 -and $leakedStage.Count -eq 0) "exit=$($r1.ExitCode) leaked=$($leakedStage -join ',')"

    # ========================================================================
    # P1-2: Missing required template fails publish AND preserves existing good release
    # ========================================================================
    $s2 = Join-Path $workBase 'samples-missing-template'
    Copy-CleanSamples $s2
    Remove-Item -LiteralPath (Join-Path $s2 'calculator-recovery\plugin\display_0.png') -Force
    $out2 = Join-Path $workBase 'out-p1-2'
    $goodDir = Join-Path $out2 'good-release'
    [System.IO.Directory]::CreateDirectory($goodDir) | Out-Null
    $goodSentinel = Join-Path $goodDir 'Rug-1.0.0-win-x64.zip'
    [System.IO.File]::WriteAllText($goodSentinel, 'GOOD-RELEASE-SENTINEL', $utf8NoBom)
    $goodHash = Get-Sha256Lower $goodSentinel

    $r2 = Invoke-PublishIso @('-Runtime', 'win-x64', '-OutputRoot', $out2, '-ReleaseTag', 'good-release', '-SamplesSourceRoot', $s2, '-NoRestore', '-Force')
    $null = Save-Log 'p1-2-missing-template.log' $r2.Combined
    $goodIntact = [System.IO.File]::Exists($goodSentinel) -and ((Get-Sha256Lower $goodSentinel) -eq $goodHash)
    Record-Case 'P1_2_missing_template_fails_and_preserves_existing' ($r2.ExitCode -ne 0 -and $r2.Combined -match 'Required allowlisted sample file missing' -and $goodIntact) "exit=$($r2.ExitCode) intact=$goodIntact"

    # ========================================================================
    # P1-3: Directory junction (reparse point) pointing outside sample root is rejected
    # ========================================================================
    $s3 = Join-Path $workBase 'samples-reparse'
    Copy-CleanSamples $s3
    $extDir = Join-Path $workBase 'external-outside'
    [System.IO.Directory]::CreateDirectory($extDir) | Out-Null
    Copy-Item -Path (Join-Path $s3 'calculator-minimal\plugin\*') -Destination $extDir -Force
    Remove-Item -LiteralPath (Join-Path $s3 'calculator-minimal\plugin') -Recurse -Force
    $juncPath = Join-Path $s3 'calculator-minimal\plugin'
    $juncCreated = $false
    $juncErr = ''
    try {
        $null = New-Item -ItemType Junction -Path $juncPath -Target $extDir -Force
        $juncCreated = (([System.IO.File]::GetAttributes($juncPath) -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)
    } catch { $juncErr = $_.Exception.Message; $juncCreated = $false }
    if ($juncCreated) {
        $out3 = Join-Path $workBase 'out-p1-3'
        $r3 = Invoke-PublishIso @('-Runtime', 'win-x64', '-OutputRoot', $out3, '-ReleaseTag', 'p1-reparse', '-SamplesSourceRoot', $s3, '-NoRestore')
        $null = Save-Log 'p1-3-reparse-point.log' $r3.Combined
        Record-Case 'P1_3_reparse_point_rejected' ($r3.ExitCode -ne 0 -and $r3.Combined -match 'reparse point') "exit=$($r3.ExitCode)"
    } else {
        $null = Save-Log 'p1-3-reparse-point.log' "ENV_BLOCKED_JUNCTION: $juncErr`n"
        Record-Case 'P1_3_reparse_point_skipped_env' $true "env_blocked=$juncErr"
    }

    # ========================================================================
    # P2 Deterministic Evaluator Counterexamples (MCP, Scenario I, Negative 7)
    # ========================================================================
    $goodInit  = '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-11-25","serverInfo":{"name":"Rug"}}}'
    $goodTools = '{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"rug_list_plugins","annotations":{"readOnlyHint":true,"openWorldHint":false}},{"name":"rug_list_instances","annotations":{"readOnlyHint":true,"openWorldHint":false}},{"name":"rug_get_instance","annotations":{"readOnlyHint":true,"openWorldHint":false}}]}}'
    $goodCall  = '{"jsonrpc":"2.0","id":3,"result":{"content":[],"structuredContent":{"items":[{"pluginId":"portable_probe"}]}}}'

    Record-Case 'P2_mcp_good_baseline' ((Test-McpHandshakeAndReadOnlyCall @($goodInit, $goodTools, $goodCall) 'portable_probe').ok)
    $errIsError = '{"jsonrpc":"2.0","id":3,"result":{"isError":true,"content":[{"type":"text","text":"denied"}]}}'
    Record-Case 'P2_mcp_reject_tool_isError' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, $goodTools, $errIsError) 'portable_probe').ok)
    $errRpc = '{"jsonrpc":"2.0","id":3,"error":{"code":-32000,"message":"failed"}}'
    Record-Case 'P2_mcp_reject_jsonrpc_error' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, $goodTools, $errRpc) 'portable_probe').ok)
    $mutTools = '{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"rug_list_plugins","annotations":{"readOnlyHint":true,"openWorldHint":false}},{"name":"rug_list_instances","annotations":{"readOnlyHint":true,"openWorldHint":false}},{"name":"rug_start","annotations":{"readOnlyHint":true,"openWorldHint":false}}]}}'
    Record-Case 'P2_mcp_reject_mutating_tool' (-not (Test-McpHandshakeAndReadOnlyCall @($goodInit, $mutTools, $goodCall) 'portable_probe').ok)

    Record-Case 'P2_revoke_good_baseline' ((Test-McpLiveRevokeDecision -AliveBeforeRevoke $true -RevokeInvoked $true -LiveExited $true -LiveExitCode 0 -LiveStdErr '' -LiveTimedOut $false -LiveForcedKill $false -ReconnectClassification 'expected_connection_rejected' -RecreatedSessionPassed $true).ok)
    Record-Case 'P2_revoke_reject_skipped' (-not (Test-McpLiveRevokeDecision -AliveBeforeRevoke $true -RevokeInvoked $false -LiveExited $true -LiveExitCode 0 -LiveStdErr '' -LiveTimedOut $false -LiveForcedKill $false -ReconnectClassification 'expected_connection_rejected' -RecreatedSessionPassed $true).ok)
    Record-Case 'P2_revoke_reject_exited_early' (-not (Test-McpLiveRevokeDecision -AliveBeforeRevoke $false -RevokeInvoked $true -LiveExited $true -LiveExitCode 0 -LiveStdErr '' -LiveTimedOut $false -LiveForcedKill $false -ReconnectClassification 'expected_connection_rejected' -RecreatedSessionPassed $true).ok)
    Record-Case 'P2_revoke_reject_timeout' (-not (Test-McpLiveRevokeDecision -AliveBeforeRevoke $true -RevokeInvoked $true -LiveExited $false -LiveExitCode -999 -LiveStdErr '' -LiveTimedOut $true -LiveForcedKill $true -ReconnectClassification 'expected_connection_rejected' -RecreatedSessionPassed $true).ok)

    Record-Case 'P2_neg7_good_baseline' ((Test-Negative7PublishAtomicity -ExitCode 1 -CombinedOutput "STAGE manifest_written`nSTAGE_SIMULATE_FAILURE_HIT" -AllExistingFilesIntact $true).ok)
    Record-Case 'P2_neg7_reject_premature_failure' (-not (Test-Negative7PublishAtomicity -ExitCode 1 -CombinedOutput 'error MSB1009: Project file does not exist' -AllExistingFilesIntact $true).ok)

    $iGoodLines = @(
        'target=OperationTarget { PluginId = portable_probe, InstanceId = 11111111-1111-1111-1111-111111111111, RunGeneration = 1, TargetBindingId =  } type=Start result=Success',
        'Lua: [portable_probe] INIT',
        'target=OperationTarget { PluginId = portable_probe, InstanceId = 11111111-1111-1111-1111-111111111111, RunGeneration = 1, TargetBindingId =  } type=Sleep result=Success',
        'Lua: [portable_probe] STOP',
        'target=OperationTarget { PluginId = portable_probe, InstanceId = 11111111-1111-1111-1111-111111111111, RunGeneration = 1, TargetBindingId =  } type=Stop result=Success'
    )
    Record-Case 'P2_luaI_good_baseline' ((Test-LuaScenarioIHostLog -HostLogLines $iGoodLines -PluginId 'portable_probe' -UiNoInstance $true).ok)
    Record-Case 'P2_luaI_reject_missing_init' (-not (Test-LuaScenarioIHostLog -HostLogLines @($iGoodLines[0], $iGoodLines[2], $iGoodLines[3], $iGoodLines[4]) -PluginId 'portable_probe' -UiNoInstance $true).ok)
    Record-Case 'P2_luaI_reject_ui_still_running' (-not (Test-LuaScenarioIHostLog -HostLogLines $iGoodLines -PluginId 'portable_probe' -UiNoInstance $false).ok)

    $sum = [ordered]@{
        unit        = '5-AC-02A-Review-Fix-01-Negatives'
        totalCases  = $checks.Count
        passedCases = @($checks | Where-Object { $_.passed }).Count
        allPassed   = (@($checks | Where-Object { -not $_.passed }).Count -eq 0)
        cases       = $checks
    }
    $sumPath = Save-Log 'summary.json' (($sum | ConvertTo-Json -Depth 4) + "`n")
    Write-Output "RF01_NEG_SUMMARY passed=$($sum.passedCases)/$($sum.totalCases) summary=$sumPath"
    Write-Output '5-AC-02A RF01 NEGATIVES PASS'
} finally {
    if ([System.IO.Directory]::Exists($workBase)) {
        Remove-Item -LiteralPath $workBase -Recurse -Force -ErrorAction SilentlyContinue
    }
}
