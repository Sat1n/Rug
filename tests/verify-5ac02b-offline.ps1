[CmdletBinding()]
param(
    [string]$RunDir = '',
    [string]$CliExe = '',
    [switch]$RunSelfTest
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
$expectedZipPath = Join-Path $repoRoot 'artifacts\releases\1.0.0-c31d24b-win-x64\Rug-1.0.0-win-x64.zip'
$expectedZipSha = '8bf52f80ea4552af971e0ae7ac23d6aae31271efe715f22d31322e57153c6396'

function Get-Sha256Lower([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

# Pure, deterministic evaluator for a single trace inspect JSON object + expected run contract.
function Test-TraceInspectContract {
    param(
        [Parameter(Mandatory)]$InspectObj,
        [Parameter(Mandatory)][string]$ExpectedInstanceId,
        [Parameter(Mandatory)][int]$ExpectedRunGeneration,
        [Parameter(Mandatory)][int]$ExpectedClicks,
        [bool]$RequireVerifyRecovery = $false
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    if ($null -eq $InspectObj) {
        $errors.Add('InspectObj is null')
        return [ordered]@{ ok = $false; errors = @($errors) }
    }
    if ($InspectObj.ok -ne $true) { $errors.Add("Inspect ok=$($InspectObj.ok)") }
    if ($InspectObj.readStatus -ne 'Valid') { $errors.Add("readStatus='$($InspectObj.readStatus)' (expected Valid)") }
    if ($null -eq $InspectObj.page -or $InspectObj.page.hasMore -ne $false) {
        $errors.Add("Trace pagination truncated: hasMore=$($InspectObj.page.hasMore)")
    }

    $runMeta = if ($InspectObj.summary) { $InspectObj.summary.run } else { $null }
    $actualInst = if ($runMeta -and $runMeta.instanceId) { ([string]$runMeta.instanceId).ToLowerInvariant() } else { '' }
    $actualGen = if ($runMeta -and $null -ne $runMeta.runGeneration) { [int]$runMeta.runGeneration } else { -1 }
    if ($actualInst -ne $ExpectedInstanceId.ToLowerInvariant()) {
        $errors.Add("InstanceId mismatch: expected='$ExpectedInstanceId' actual='$actualInst'")
    }
    if ($actualGen -ne $ExpectedRunGeneration) {
        $errors.Add("RunGeneration mismatch: expected=$ExpectedRunGeneration actual=$actualGen")
    }

    $evs = if ($InspectObj.events) { @($InspectObj.events) } else { @() }
    if ($evs.Count -eq 0) { $errors.Add('Trace has 0 events') }

    $ops = @($evs | ForEach-Object { [string]$_.operation } | Select-Object -Unique)
    if ($ops -notcontains 'Start') { $errors.Add('Missing Start event in trace') }
    if ($ops -notcontains 'Stop') { $errors.Add('Missing Stop event in trace') }
    if ($RequireVerifyRecovery -and ($ops -notcontains 'VerifyRecovery')) {
        $errors.Add('Missing VerifyRecovery event in recovery trace')
    }

    $dispatches = @($evs | Where-Object { ($_.operation -eq 'Click' -or $_.operation -eq 'ClickObserved') -and $_.kind -eq 'Dispatch' })
    if ($dispatches.Count -ne $ExpectedClicks) {
        $errors.Add("Click dispatch count mismatch: expected=$ExpectedClicks actual=$($dispatches.Count)")
    }

    $pairedOk = 0
    if ($ExpectedClicks -gt 0) {
        foreach ($d in $dispatches) {
            if ($d.operation -ne 'ClickObserved') {
                $errors.Add("Click dispatch used non-observed operation '$($d.operation)'")
                continue
            }
            if ([string]::IsNullOrWhiteSpace([string]$d.operationId)) {
                $errors.Add('ClickObserved Dispatch missing operationId')
                continue
            }
            $matches = @($evs | Where-Object {
                $_.operation -eq 'ClickObserved' -and
                $_.kind -eq 'CallerReturned' -and
                [string]::Equals([string]$_.operationId, [string]$d.operationId, [StringComparison]::OrdinalIgnoreCase) -and
                [long]$_.sequence -gt [long]$d.sequence -and
                $_.validationState -eq 'Present' -and
                $_.status -eq 'Success'
            })
            if ($matches.Count -ne 1) {
                $errors.Add("ClickObserved operationId='$($d.operationId)' failed pairing (matched=$($matches.Count))")
            } else {
                $pairedOk++
            }
        }
    }

    return [ordered]@{
        ok         = ($errors.Count -eq 0)
        instanceId = $actualInst
        runGen     = $actualGen
        clicks     = $dispatches.Count
        pairedObs  = $pairedOk
        eventCount = $evs.Count
        errors     = @($errors)
    }
}

# ============================================================================
# Self-Test Mode: Deterministic Negative Counterexamples (§6)
# ============================================================================
if ($RunSelfTest) {
    $baseInst = '11111111-1111-1111-1111-111111111111'
    $opId = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    function New-SyntheticTrace([string]$Inst = $baseInst, [int]$Gen = 1, [bool]$HasMore = $false, [string]$ReadStatus = 'Valid', [object[]]$Events = $null) {
        if ($null -eq $Events) {
            $Events = @(
                [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = 's1'; status = 'Success'; validationState = 'NotApplicable' },
                [pscustomobject]@{ sequence = 2; operation = 'Capture'; kind = 'CallerReturned'; operationId = 'c1'; status = 'Success'; validationState = 'NotApplicable' },
                [pscustomobject]@{ sequence = 3; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = $opId; status = 'Success'; validationState = 'Present' },
                [pscustomobject]@{ sequence = 4; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = $opId; status = 'Success'; validationState = 'Present' },
                [pscustomobject]@{ sequence = 5; operation = 'Stop'; kind = 'CallerReturned'; operationId = 'e1'; status = 'Success'; validationState = 'NotApplicable' }
            )
        }
        return [pscustomobject]@{
            ok         = $true
            readStatus = $ReadStatus
            page       = [pscustomobject]@{ hasMore = $HasMore }
            summary    = [pscustomobject]@{ run = [pscustomobject]@{ instanceId = $Inst; runGeneration = $Gen } }
            events     = $Events
        }
    }

    $cases = [System.Collections.Generic.List[object]]::new()
    function Assert-Neg([string]$Name, [bool]$Cond) {
        $cases.Add([ordered]@{ name = $Name; passed = $Cond })
        Write-Output "SELFTEST [$(if($Cond){'PASS'}else{'FAIL'})] $Name"
        if (-not $Cond) { throw "Offline self-test failed: $Name" }
    }

    # Positive baseline
    Assert-Neg 'baseline_valid_1click' ((Test-TraceInspectContract (New-SyntheticTrace) $baseInst 1 1).ok)
    # 1. Wrong instance ID
    Assert-Neg 'neg1_wrong_instance_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -Inst '22222222-2222-2222-2222-222222222222') $baseInst 1 1).ok)
    # 2. Missing event (missing Stop / missing VerifyRecovery)
    $noStopEvs = @(
        [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = 's1'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 3; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 4; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = $opId; status = 'Success'; validationState = 'Present' }
    )
    Assert-Neg 'neg2_missing_stop_event_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -Events $noStopEvs) $baseInst 1 1).ok)
    Assert-Neg 'neg2b_missing_verify_recovery_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace) $baseInst 1 1 -RequireVerifyRecovery $true).ok)
    # 3. Duplicate click
    $dupClickEvs = @(
        [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = 's1'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 2; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 3; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 4; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 5; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 6; operation = 'Stop'; kind = 'CallerReturned'; operationId = 'e1'; status = 'Success'; validationState = 'NotApplicable' }
    )
    Assert-Neg 'neg3_duplicate_click_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -Events $dupClickEvs) $baseInst 1 1).ok)
    # 4. Mismatched operationId
    $badOpEvs = @(
        [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = 's1'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 3; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 4; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = 'cccccccc-cccc-cccc-cccc-cccccccccccc'; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 5; operation = 'Stop'; kind = 'CallerReturned'; operationId = 'e1'; status = 'Success'; validationState = 'NotApplicable' }
    )
    Assert-Neg 'neg4_mismatched_operationId_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -Events $badOpEvs) $baseInst 1 1).ok)
    # 5. Truncated trace (hasMore=true or Incomplete)
    Assert-Neg 'neg5a_truncated_hasMore_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -HasMore $true) $baseInst 1 1).ok)
    Assert-Neg 'neg5b_incomplete_status_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -ReadStatus 'Incomplete') $baseInst 1 1).ok)

    Write-Output "5-AC-02B OFFLINE SELFTEST PASS ($($cases.Count)/$($cases.Count))"
    if ([string]::IsNullOrWhiteSpace($RunDir)) { return }
}

# ============================================================================
# Live Run Evidence Offline Verification
# ============================================================================
if ([string]::IsNullOrWhiteSpace($RunDir)) { throw 'Specify -RunDir <liveRunDir> (or -RunSelfTest).' }
$fullRunDir = [System.IO.Path]::GetFullPath($RunDir)
if (-not [System.IO.Directory]::Exists($fullRunDir)) { throw "RunDir not found: $fullRunDir" }

# Verify frozen ZIP SHA-256 remains intact
$actualZipSha = Get-Sha256Lower $expectedZipPath
if ($actualZipSha -ne $expectedZipSha) {
    throw "Frozen release ZIP SHA-256 changed! expected=$expectedZipSha actual=$actualZipSha"
}

$meta = [System.IO.File]::ReadAllText((Join-Path $fullRunDir 'run-meta.json'), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
if ($meta.zipShaBefore -ne $expectedZipSha -or $meta.zipShaAfter -ne $expectedZipSha) {
    throw "run-meta ZIP SHA-256 mismatch: before=$($meta.zipShaBefore) after=$($meta.zipShaAfter)"
}
if ($meta.host1ExitCode -ne 0 -or $meta.host2ExitCode -ne 0) {
    throw "Non-zero host exit codes: host1=$($meta.host1ExitCode) host2=$($meta.host2ExitCode)"
}

# Extract bundled cli/rug.exe from frozen ZIP if -CliExe was not provided (NEVER use repo bin/)
$tempCliExtract = ''
if ([string]::IsNullOrWhiteSpace($CliExe)) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $tempCliExtract = Join-Path ([System.IO.Path]::GetTempPath()) ("rug-5ac02b-cli-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    [System.IO.Directory]::CreateDirectory($tempCliExtract) | Out-Null
    [System.IO.Compression.ZipFile]::ExtractToDirectory($expectedZipPath, $tempCliExtract)
    $CliExe = Join-Path $tempCliExtract 'Rug-1.0.0-win-x64\cli\rug.exe'
}
if (-not [System.IO.File]::Exists($CliExe)) { throw "Bundled CLI not found: $CliExe" }

try {
    $host1Lines = [System.IO.File]::ReadAllLines((Join-Path $fullRunDir 'host1.log'), [System.Text.Encoding]::UTF8)
    $host2Lines = [System.IO.File]::ReadAllLines((Join-Path $fullRunDir 'host2.log'), [System.Text.Encoding]::UTF8)

    # Parse all started instances from host1.log in order:
    # Run 1: calculator_minimal (E: 0->7, 1 click)
    # Run 2: calculator_minimal (F: 70 reject, 0 clicks)
    # Run 3: calculator_recovery (G-J: 70->AwaitingHuman->verify->0->7, 1 click + VerifyRecovery)
    # Run 4: calculator_recovery (K: 70->Stop while waiting, 0 clicks)
    $starts = @()
    foreach ($ln in $host1Lines) {
        if ($ln -match 'PluginId = (calculator_minimal|calculator_recovery), InstanceId = ([0-9a-fA-F\-]{36}), RunGeneration = (\d+), .* type=Start result=Success') {
            $starts += [pscustomobject]@{ PluginId = $Matches[1]; InstanceId = $Matches[2].ToLowerInvariant(); RunGen = [int]$Matches[3] }
        }
    }
    if ($starts.Count -ne 4) {
        throw "Expected 4 started plugin runs in host1.log (E, F, G-J, K), found $($starts.Count)"
    }

    # Verify host2.log (Scenario M restart) has 0 started instances and 0 calculator Lua logs
    $host2Starts = @($host2Lines | Where-Object { $_ -match 'type=Start result=Success' }).Count
    $host2Lua = @($host2Lines | Where-Object { $_ -match '\[calculator-(minimal|recovery)\]' }).Count
    if ($host2Starts -ne 0 -or $host2Lua -ne 0) {
        throw "Scenario M restart host2.log showed resurrected activity: starts=$host2Starts lua=$host2Lua"
    }

    # Verify coroutine continuity in host1.log for Run 3 (calculator_recovery)
    $recRetLines = @($host1Lines | Where-Object { $_ -match '\[calculator-recovery\] RECOVERY_RETURNED status=resolved.*localsPreserved=true' })
    $recDoneLines = @($host1Lines | Where-Object { $_ -match '\[calculator-recovery\] CONFIRMED display=7.*init=1 before=1 after=1 recoveryId=[0-9a-fA-F\-]{36}' })
    if ($recRetLines.Count -ne 1 -or $recDoneLines.Count -ne 1) {
        throw "Recovery coroutine continuity proof failed: ret=$($recRetLines.Count) done=$($recDoneLines.Count)"
    }

    # Verify archived incidents (G-J and K -> at least 2 valid JSON + 2 valid PNG)
    $anomDir = Join-Path $fullRunDir 'anomalies'
    $incJsons = @(Get-ChildItem -LiteralPath $anomDir -File -Filter '*.json' | Sort-Object Name)
    $incPngs = @(Get-ChildItem -LiteralPath $anomDir -File -Filter '*.png' | Sort-Object Name)
    if ($incJsons.Count -lt 2 -or $incPngs.Count -lt 2) {
        throw "Expected >=2 archived incident JSON & PNG pairs, got json=$($incJsons.Count) png=$($incPngs.Count)"
    }
    $incIds = @()
    foreach ($ij in $incJsons) {
        $io = [System.IO.File]::ReadAllText($ij.FullName, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        if ([string]::IsNullOrWhiteSpace([string]$io.incidentId)) { throw "Incident JSON missing incidentId: $($ij.Name)" }
        $incIds += [string]$io.incidentId
    }

    # Inspect every trace file using bundled cli\rug.exe
    $tracesDir = Join-Path $fullRunDir 'traces'
    $traceFiles = @(Get-ChildItem -LiteralPath $tracesDir -File -Filter 'rugtrace-*.events' | Sort-Object Name)
    $byInst = @{}
    foreach ($tf in $traceFiles) {
        if ($tf.Name -match '^rugtrace-([0-9a-f]{32})-([0-9a-f]{32})\.events$') {
            $sid = [guid]::Parse($Matches[1]).ToString()
            $tid = [guid]::Parse($Matches[2]).ToString()
            $out = & $CliExe trace inspect --root $tracesDir --session $sid --trace $tid --limit 256 --json
            $ec = $LASTEXITCODE
            $jsonText = ($out -join "`n")
            [System.IO.File]::WriteAllText((Join-Path $fullRunDir "trace-inspect-$tid.json"), $jsonText + "`n", $utf8NoBom)
            if ($ec -ne 0) { throw "Bundled rug.exe trace inspect failed for $tid (exit=$ec)" }
            $parsed = $jsonText | ConvertFrom-Json
            if (-not $parsed.ok -or $parsed.readStatus -ne 'Valid' -or $parsed.page.hasMore -ne $false) {
                throw "Trace $tid failed integrity/pagination: ok=$($parsed.ok) readStatus=$($parsed.readStatus) hasMore=$($parsed.page.hasMore)"
            }
            $inst = if ($parsed.summary -and $parsed.summary.run -and $parsed.summary.run.instanceId) { ([string]$parsed.summary.run.instanceId).ToLowerInvariant() } else { 'none' }
            if ($inst -ne 'none') { $byInst[$inst] = $parsed }
            Write-Output "OFFLINE_TRACE trace=$tid instanceId=$inst readStatus=$($parsed.readStatus) hasMore=$($parsed.page.hasMore) events=$(@($parsed.events).Count)"
        }
    }

    $expectedSpec = @(
        @{ Label = 'E_minimal_normal';   Plugin = 'calculator_minimal';  Clicks = 1; ReqRec = $false },
        @{ Label = 'F_minimal_70';       Plugin = 'calculator_minimal';  Clicks = 0; ReqRec = $false },
        @{ Label = 'GJ_recovery_resume'; Plugin = 'calculator_recovery'; Clicks = 1; ReqRec = $true  },
        @{ Label = 'K_recovery_stop';    Plugin = 'calculator_recovery'; Clicks = 0; ReqRec = $false }
    )
    $totalBizClicks = 0
    for ($i = 0; $i -lt 4; $i++) {
        $st = $starts[$i]
        $sp = $expectedSpec[$i]
        if ($st.PluginId -ne $sp.Plugin) {
            throw "Run #$($i+1) plugin mismatch: expected=$($sp.Plugin) actual=$($st.PluginId)"
        }
        $trObj = $byInst[$st.InstanceId]
        $eval = Test-TraceInspectContract -InspectObj $trObj -ExpectedInstanceId $st.InstanceId -ExpectedRunGeneration $st.RunGen -ExpectedClicks $sp.Clicks -RequireVerifyRecovery:$sp.ReqRec
        if (-not $eval.ok) {
            throw "Run #$($i+1) ($($sp.Label)) trace contract failed: $($eval.errors -join '; ')"
        }
        $totalBizClicks += $eval.clicks
        Write-Output "OFFLINE_RUN [$($sp.Label)] plugin=$($st.PluginId) inst=$($st.InstanceId) gen=$($st.RunGen) clicks=$($eval.clicks) pairedObs=$($eval.pairedObs)"
    }
    if ($totalBizClicks -ne 2) { throw "Expected total plugin business clicks=2 (E=1, J=1), got $totalBizClicks" }

    Write-Output "OFFLINE_SUMMARY zipSha=$actualZipSha host1Exit=$($meta.host1ExitCode) host2Exit=$($meta.host2ExitCode) pluginClicks=$totalBizClicks fixtureUiaActions=$($meta.fixtureUiaActions) incidents=$($incIds.Count) traces=$($traceFiles.Count)"
    Write-Output '5-AC-02B OFFLINE VERIFICATION PASS'
} finally {
    if ($tempCliExtract -and [System.IO.Directory]::Exists($tempCliExtract)) {
        Remove-Item -LiteralPath $tempCliExtract -Recurse -Force -ErrorAction SilentlyContinue
    }
}
