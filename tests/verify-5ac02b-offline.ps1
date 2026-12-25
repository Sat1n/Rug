[CmdletBinding()]
param(
    [string]$RunDir = '',
    [string]$CliExe = '',
    [switch]$RunSelfTest
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName System.Drawing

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

    $dispatches = @($evs | Where-Object { ($_.operation -eq 'Click' -or $_.operation -eq 'ClickObserved') -and $_.kind -eq 'Dispatch' })
    if ($dispatches.Count -ne $ExpectedClicks) {
        $errors.Add("Click dispatch count mismatch: expected=$ExpectedClicks actual=$($dispatches.Count)")
    }

    $verifyReturnedSeqs = @()
    if ($RequireVerifyRecovery) {
        $vrRets = @($evs | Where-Object { $_.operation -eq 'VerifyRecovery' -and $_.kind -eq 'CallerReturned' } | Sort-Object { [long]$_.sequence })
        if ($vrRets.Count -lt 2) {
            $errors.Add("Recovery trace expected >=2 VerifyRecovery CallerReturned events (bad verify H + resolved verify J), found $($vrRets.Count)")
        } else {
            $verifyReturnedSeqs = @($vrRets | ForEach-Object { [long]$_.sequence })
            $lastVerifySeq = $verifyReturnedSeqs[-1]
            $clicksBeforeVerify = @($dispatches | Where-Object { [long]$_.sequence -le $lastVerifySeq })
            $clicksAfterVerify = @($dispatches | Where-Object { [long]$_.sequence -gt $lastVerifySeq })
            if ($clicksBeforeVerify.Count -ne 0) {
                $errors.Add("Found $($clicksBeforeVerify.Count) click(s) at or before final VerifyRecovery (seq<=$lastVerifySeq)")
            }
            if ($clicksAfterVerify.Count -ne 1) {
                $errors.Add("Expected exactly 1 click after final VerifyRecovery (seq>$lastVerifySeq), found $($clicksAfterVerify.Count)")
            }
        }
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
        ok                 = ($errors.Count -eq 0)
        instanceId         = $actualInst
        runGen             = $actualGen
        clicks             = $dispatches.Count
        pairedObs          = $pairedOk
        verifyReturnedSeqs = $verifyReturnedSeqs
        eventCount         = $evs.Count
        errors             = @($errors)
    }
}

# Pure, deterministic evaluator for archived incident JSON/PNG correlation (G-J and K).
function Test-IncidentArchiveContract {
    param(
        [Parameter(Mandatory)][string]$AnomaliesDir,
        [Parameter(Mandatory)][string]$ExpectedGJInstanceId,
        [Parameter(Mandatory)][int]$ExpectedGJRunGen,
        [Parameter(Mandatory)][string]$ExpectedGJTraceId,
        [Parameter(Mandatory)][string]$ExpectedGJRecoveryId,
        [Parameter(Mandatory)][string]$ExpectedKInstanceId,
        [Parameter(Mandatory)][int]$ExpectedKRunGen,
        [Parameter(Mandatory)][string]$ExpectedKTraceId
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    if (-not [System.IO.Directory]::Exists($AnomaliesDir)) {
        $errors.Add("Anomalies directory missing: $AnomaliesDir")
        return [ordered]@{ ok = $false; errors = @($errors) }
    }

    $jsonFiles = @(Get-ChildItem -LiteralPath $AnomaliesDir -File -Filter '*.json' | Sort-Object Name)
    if ($jsonFiles.Count -ne 2) {
        $errors.Add("Expected exactly 2 archived incident JSON files (G-J and K), found $($jsonFiles.Count)")
        return [ordered]@{ ok = $false; errors = @($errors) }
    }

    $seenIncIds = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $seenRecIds = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $byInst = @{}

    foreach ($jf in $jsonFiles) {
        $obj = $null
        try {
            $obj = [System.IO.File]::ReadAllText($jf.FullName, [System.Text.Encoding]::UTF8) | ConvertFrom-Json -ErrorAction Stop
        } catch {
            $errors.Add("Failed to parse incident JSON '$($jf.Name)': $($_.Exception.Message)")
            continue
        }

        $incId = [string]$obj.incidentId
        $recId = [string]$obj.recoveryId
        $instId = ([string]$obj.instanceId).ToLowerInvariant()
        if ([string]::IsNullOrWhiteSpace($incId)) { $errors.Add("Missing incidentId in $($jf.Name)") }
        elseif (-not $seenIncIds.Add($incId)) { $errors.Add("Duplicate incidentId '$incId'") }

        if ([string]::IsNullOrWhiteSpace($recId)) { $errors.Add("Missing recoveryId in $($jf.Name)") }
        elseif (-not $seenRecIds.Add($recId)) { $errors.Add("Duplicate recoveryId '$recId'") }

        # Verify paired PNG exists and actually decodes as a non-empty PNG image
        $pngName = [string]$obj.screenshotPath
        $pngPath = if (-not [string]::IsNullOrWhiteSpace($pngName)) { Join-Path $AnomaliesDir $pngName } else { '' }
        if ([string]::IsNullOrWhiteSpace($pngName) -or -not [System.IO.File]::Exists($pngPath)) {
            $errors.Add("Missing paired screenshot PNG '$pngName' for incident '$incId'")
        } else {
            try {
                $bytes = [System.IO.File]::ReadAllBytes($pngPath)
                if ($bytes.Length -lt 8 -or $bytes[0] -ne 0x89 -or $bytes[1] -ne 0x50 -or $bytes[2] -ne 0x4E -or $bytes[3] -ne 0x47) {
                    $errors.Add("Invalid PNG signature in '$pngName'")
                } else {
                    $ms = [System.IO.MemoryStream]::new($bytes)
                    try {
                        $img = [System.Drawing.Image]::FromStream($ms)
                        try {
                            if ($img.Width -le 0 -or $img.Height -le 0) {
                                $errors.Add("Decoded PNG '$pngName' has invalid dimensions $($img.Width)x$($img.Height)")
                            }
                        } finally { $img.Dispose() }
                    } finally { $ms.Dispose() }
                }
            } catch {
                $errors.Add("Failed to decode PNG '$pngName': $($_.Exception.Message)")
            }
        }

        if ($byInst.ContainsKey($instId)) {
            $errors.Add("Multiple incident records for same instanceId '$instId'")
        } else {
            $byInst[$instId] = $obj
        }
    }

    # Correlate G-J incident
    $gjKey = $ExpectedGJInstanceId.ToLowerInvariant()
    if (-not $byInst.ContainsKey($gjKey)) {
        $errors.Add("No archived incident found for G-J instanceId '$ExpectedGJInstanceId'")
    } else {
        $gj = $byInst[$gjKey]
        if ([int]$gj.runGeneration -ne $ExpectedGJRunGen) { $errors.Add("G-J runGeneration mismatch: expected=$ExpectedGJRunGen actual=$($gj.runGeneration)") }
        if (-not $gj.traceLink -or ([string]$gj.traceLink.traceId).ToLowerInvariant() -ne $ExpectedGJTraceId.ToLowerInvariant()) {
            $errors.Add("G-J traceId mismatch: expected='$ExpectedGJTraceId' actual='$($gj.traceLink.traceId)'")
        }
        if (([string]$gj.recoveryId).ToLowerInvariant() -ne $ExpectedGJRecoveryId.ToLowerInvariant()) {
            $errors.Add("G-J recoveryId mismatch: expected='$ExpectedGJRecoveryId' actual='$($gj.recoveryId)'")
        }
        if ($null -eq $gj.verification) {
            $errors.Add('G-J incident missing verification record')
        } else {
            if ([string]$gj.verification.status -ne 'resolved') { $errors.Add("G-J verification.status='$($gj.verification.status)' (expected resolved)") }
            if ([string]$gj.verification.error -ne 'None') { $errors.Add("G-J verification.error='$($gj.verification.error)' (expected None)") }
            if (([string]$gj.verification.recoveryId).ToLowerInvariant() -ne $ExpectedGJRecoveryId.ToLowerInvariant()) {
                $errors.Add("G-J verification.recoveryId mismatch: expected='$ExpectedGJRecoveryId' actual='$($gj.verification.recoveryId)'")
            }
            if ([int]$gj.verification.generation -lt 1 -or ($gj.recoveryGeneration -and [int]$gj.verification.generation -lt [int]$gj.recoveryGeneration)) {
                $errors.Add("G-J verification.generation=$($gj.verification.generation) is invalid (recoveryGeneration=$($gj.recoveryGeneration))")
            }
        }
    }

    # Correlate K incident
    $kKey = $ExpectedKInstanceId.ToLowerInvariant()
    if (-not $byInst.ContainsKey($kKey)) {
        $errors.Add("No archived incident found for K instanceId '$ExpectedKInstanceId'")
    } else {
        $ki = $byInst[$kKey]
        if ([int]$ki.runGeneration -ne $ExpectedKRunGen) { $errors.Add("K runGeneration mismatch: expected=$ExpectedKRunGen actual=$($ki.runGeneration)") }
        if (-not $ki.traceLink -or ([string]$ki.traceLink.traceId).ToLowerInvariant() -ne $ExpectedKTraceId.ToLowerInvariant()) {
            $errors.Add("K traceId mismatch: expected='$ExpectedKTraceId' actual='$($ki.traceLink.traceId)'")
        }
        if ($null -ne $ki.verification) {
            $errors.Add("K stopped-while-waiting incident unexpectedly has verification record: $($ki.verification.status)")
        }
    }

    return [ordered]@{
        ok           = ($errors.Count -eq 0)
        gjIncidentId = if ($byInst.ContainsKey($gjKey)) { [string]$byInst[$gjKey].incidentId } else { '' }
        kIncidentId  = if ($byInst.ContainsKey($kKey)) { [string]$byInst[$kKey].incidentId } else { '' }
        errors       = @($errors)
    }
}

# ============================================================================
# Self-Test Mode: Deterministic Negative Counterexamples (§6 + RF01)
# ============================================================================
if ($RunSelfTest) {
    $baseInst = '11111111-1111-1111-1111-111111111111'
    $kInst    = '33333333-3333-3333-3333-333333333333'
    $opId     = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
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

    # Existing 8 trace self-tests
    Assert-Neg 'baseline_valid_1click' ((Test-TraceInspectContract (New-SyntheticTrace) $baseInst 1 1).ok)
    Assert-Neg 'neg1_wrong_instance_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -Inst '22222222-2222-2222-2222-222222222222') $baseInst 1 1).ok)
    $noStopEvs = @(
        [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = 's1'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 3; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 4; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = $opId; status = 'Success'; validationState = 'Present' }
    )
    Assert-Neg 'neg2_missing_stop_event_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -Events $noStopEvs) $baseInst 1 1).ok)
    Assert-Neg 'neg2b_missing_verify_recovery_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace) $baseInst 1 1 -RequireVerifyRecovery $true).ok)
    $dupClickEvs = @(
        [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = 's1'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 2; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 3; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 4; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 5; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 6; operation = 'Stop'; kind = 'CallerReturned'; operationId = 'e1'; status = 'Success'; validationState = 'NotApplicable' }
    )
    Assert-Neg 'neg3_duplicate_click_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -Events $dupClickEvs) $baseInst 1 1).ok)
    $badOpEvs = @(
        [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = 's1'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 3; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 4; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = 'cccccccc-cccc-cccc-cccc-cccccccccccc'; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 5; operation = 'Stop'; kind = 'CallerReturned'; operationId = 'e1'; status = 'Success'; validationState = 'NotApplicable' }
    )
    Assert-Neg 'neg4_mismatched_operationId_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -Events $badOpEvs) $baseInst 1 1).ok)
    Assert-Neg 'neg5a_truncated_hasMore_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -HasMore $true) $baseInst 1 1).ok)
    Assert-Neg 'neg5b_incomplete_status_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -ReadStatus 'Incomplete') $baseInst 1 1).ok)

    # RF01 Counterexample: Click BEFORE final VerifyRecovery rejected!
    $clickBeforeVr = @(
        [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = 's1'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 2; operation = 'VerifyRecovery'; kind = 'CallerReturned'; operationId = 'v1'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 3; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 4; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 5; operation = 'VerifyRecovery'; kind = 'CallerReturned'; operationId = 'v2'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 6; operation = 'Stop'; kind = 'CallerReturned'; operationId = 'e1'; status = 'Success'; validationState = 'NotApplicable' }
    )
    Assert-Neg 'rf01_neg_click_before_verify_recovery_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -Events $clickBeforeVr) $baseInst 1 1 -RequireVerifyRecovery $true).ok)

    # RF01 Incident Archive Counterexamples (3 reviewer-reproduced cases)
    $tmpAnom = Join-Path ([System.IO.Path]::GetTempPath()) ("rug-5ac02b-anom-st-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    [System.IO.Directory]::CreateDirectory($tmpAnom) | Out-Null
    try {
        function Write-TinyPng([string]$Path) {
            $b = New-Object System.Drawing.Bitmap(4, 4)
            $b.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
            $b.Dispose()
        }
        function New-IncSet([string]$Sub, [string]$Inc1Id, [string]$Inc2Id, [bool]$CorruptPng, [string]$GjVerStatus, [int]$GjVerGen) {
            $d = Join-Path $tmpAnom $Sub
            [System.IO.Directory]::CreateDirectory($d) | Out-Null
            if ($CorruptPng) { [System.IO.File]::WriteAllBytes((Join-Path $d 'i1.png'), [byte[]]@(0x89, 0x50, 0x4E, 0x47, 0x00, 0x00)) }
            else { Write-TinyPng (Join-Path $d 'i1.png') }
            Write-TinyPng (Join-Path $d 'i2.png')
            $j1 = @{ incidentId = $Inc1Id; instanceId = $baseInst; runGeneration = 1; recoveryId = 'rec-1'; screenshotPath = 'i1.png'; traceLink = @{ traceId = 'tr-1' }; verification = @{ recoveryId = 'rec-1'; generation = $GjVerGen; status = $GjVerStatus; error = 'None' } } | ConvertTo-Json -Depth 4
            $j2 = @{ incidentId = $Inc2Id; instanceId = $kInst;    runGeneration = 2; recoveryId = 'rec-2'; screenshotPath = 'i2.png'; traceLink = @{ traceId = 'tr-2' }; verification = $null } | ConvertTo-Json -Depth 4
            [System.IO.File]::WriteAllText((Join-Path $d 'i1.json'), $j1, $utf8NoBom)
            [System.IO.File]::WriteAllText((Join-Path $d 'i2.json'), $j2, $utf8NoBom)
            return $d
        }
        $goodDir = New-IncSet 'good' 'inc-1' 'inc-2' $false 'resolved' 2
        Assert-Neg 'rf01_inc_baseline_valid' ((Test-IncidentArchiveContract $goodDir $baseInst 1 'tr-1' 'rec-1' $kInst 2 'tr-2').ok)

        $dupDir = New-IncSet 'dup' 'inc-same' 'inc-same' $false 'resolved' 2
        Assert-Neg 'rf01_inc_neg1_duplicate_incidentId_rejected' (-not (Test-IncidentArchiveContract $dupDir $baseInst 1 'tr-1' 'rec-1' $kInst 2 'tr-2').ok)

        $corruptDir = New-IncSet 'corrupt' 'inc-1' 'inc-2' $true 'resolved' 2
        Assert-Neg 'rf01_inc_neg2_corrupt_png_rejected' (-not (Test-IncidentArchiveContract $corruptDir $baseInst 1 'tr-1' 'rec-1' $kInst 2 'tr-2').ok)

        $badVerDir = New-IncSet 'badver' 'inc-1' 'inc-2' $false 'needs_human' 1
        Assert-Neg 'rf01_inc_neg3_verification_mismatch_rejected' (-not (Test-IncidentArchiveContract $badVerDir $baseInst 1 'tr-1' 'rec-1' $kInst 2 'tr-2').ok)
    } finally {
        if ([System.IO.Directory]::Exists($tmpAnom)) { Remove-Item -LiteralPath $tmpAnom -Recurse -Force -ErrorAction SilentlyContinue }
    }

    Write-Output "5-AC-02B OFFLINE SELFTEST PASS ($($cases.Count)/$($cases.Count))"
    if ([string]::IsNullOrWhiteSpace($RunDir)) { return }
}

# ============================================================================
# Live Run Evidence Offline Verification
# ============================================================================
if ([string]::IsNullOrWhiteSpace($RunDir)) { throw 'Specify -RunDir <liveRunDir> (or -RunSelfTest).' }
$fullRunDir = [System.IO.Path]::GetFullPath($RunDir)
if (-not [System.IO.Directory]::Exists($fullRunDir)) { throw "RunDir not found: $fullRunDir" }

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

    $starts = @()
    foreach ($ln in $host1Lines) {
        if ($ln -match 'PluginId = (calculator_minimal|calculator_recovery), InstanceId = ([0-9a-fA-F\-]{36}), RunGeneration = (\d+), .* type=Start result=Success') {
            $starts += [pscustomobject]@{ PluginId = $Matches[1]; InstanceId = $Matches[2].ToLowerInvariant(); RunGen = [int]$Matches[3] }
        }
    }
    if ($starts.Count -ne 4) {
        throw "Expected 4 started plugin runs in host1.log (E, F, G-J, K), found $($starts.Count)"
    }

    $host2Starts = @($host2Lines | Where-Object { $_ -match 'type=Start result=Success' }).Count
    $host2Lua = @($host2Lines | Where-Object { $_ -match '\[calculator-(minimal|recovery)\]' }).Count
    if ($host2Starts -ne 0 -or $host2Lua -ne 0) {
        throw "Scenario M restart host2.log showed resurrected activity: starts=$host2Starts lua=$host2Lua"
    }

    # Correlate recoveryId from host1.log
    $recRetLines = @($host1Lines | Where-Object { $_ -match '\[calculator-recovery\] RECOVERY_RETURNED status=resolved recoveryId=([0-9a-fA-F\-]{36}) localsPreserved=true' })
    $recDoneLines = @($host1Lines | Where-Object { $_ -match '\[calculator-recovery\] CONFIRMED display=7.*init=1 before=1 after=1 recoveryId=([0-9a-fA-F\-]{36})' })
    if ($recRetLines.Count -ne 1 -or $recDoneLines.Count -ne 1) {
        throw "Recovery coroutine continuity proof failed: ret=$($recRetLines.Count) done=$($recDoneLines.Count)"
    }
    $gjRecoveryId = ''
    if ($recRetLines[0] -match 'recoveryId=([0-9a-fA-F\-]{36})') { $gjRecoveryId = $Matches[1].ToLowerInvariant() }

    # Inspect every trace file using bundled cli\rug.exe
    $tracesDir = Join-Path $fullRunDir 'traces'
    $traceFiles = @(Get-ChildItem -LiteralPath $tracesDir -File -Filter 'rugtrace-*.events' | Sort-Object Name)
    $byInst = @{}
    $traceIdByInst = @{}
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
            if ($inst -ne 'none') {
                $byInst[$inst] = $parsed
                $traceIdByInst[$inst] = $tid
            }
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
        Write-Output "OFFLINE_RUN [$($sp.Label)] plugin=$($st.PluginId) inst=$($st.InstanceId) gen=$($st.RunGen) traceId=$($traceIdByInst[$st.InstanceId]) clicks=$($eval.clicks) pairedObs=$($eval.pairedObs)"
    }
    if ($totalBizClicks -ne 2) { throw "Expected total plugin business clicks=2 (E=1, J=1), got $totalBizClicks" }

    # Strict Incident Archive correlation (G-J and K)
    $gjStart = $starts[2]
    $kStart = $starts[3]
    $incEval = Test-IncidentArchiveContract `
        -AnomaliesDir (Join-Path $fullRunDir 'anomalies') `
        -ExpectedGJInstanceId $gjStart.InstanceId -ExpectedGJRunGen $gjStart.RunGen -ExpectedGJTraceId $traceIdByInst[$gjStart.InstanceId] -ExpectedGJRecoveryId $gjRecoveryId `
        -ExpectedKInstanceId $kStart.InstanceId -ExpectedKRunGen $kStart.RunGen -ExpectedKTraceId $traceIdByInst[$kStart.InstanceId]
    if (-not $incEval.ok) {
        throw "Incident archive correlation failed: $($incEval.errors -join '; ')"
    }
    Write-Output "OFFLINE_INCIDENTS gjIncident=$($incEval.gjIncidentId) gjRecoveryId=$gjRecoveryId kIncident=$($incEval.kIncidentId) pngDecoded=True"

    # Cross-check Scenario L TraceViewer JSON against CLI trace results (RF01 live runs)
    $tvPath = Join-Path $fullRunDir 'scenarioL-trace-viewer.json'
    if ([System.IO.File]::Exists($tvPath)) {
        $tv = [System.IO.File]::ReadAllText($tvPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        if ([int]$tv.historicalFileOptionCount -lt 4 -or [int]$tv.currentWindowOptionCount -lt 1) {
            throw "TraceViewer option counts invalid: current=$($tv.currentWindowOptionCount) historical=$($tv.historicalFileOptionCount)"
        }
        $inspected = @($tv.inspectedRuns)
        if ($inspected.Count -ne 4) { throw "TraceViewer did not inspect all 4 historical runs (got $($inspected.Count))" }
        foreach ($ir in $inspected) {
            $irInst = ([string]$ir.instanceId).ToLowerInvariant()
            $cliTraceId = $traceIdByInst[$irInst]
            $cliEvents = @($byInst[$irInst].events).Count
            $expectedPageCount = [Math]::Min(100, $cliEvents)
            if (-not $ir.selected) { throw "TraceViewer run '$($ir.label)' was not selected" }
            if ([string]::IsNullOrWhiteSpace($cliTraceId) -or ($ir.itemName -notmatch $cliTraceId.Replace('-', ''))) {
                throw "TraceViewer run '$($ir.label)' itemName does not match CLI traceId '$cliTraceId'"
            }
            if ($ir.integrity -notmatch 'Valid|未封存 session 出现 Incomplete 是正常情况' -or $ir.integrity -notmatch '已知丢失 0') {
                throw "TraceViewer run '$($ir.label)' unexpected integrity: $($ir.integrity)"
            }
            if ($ir.integrity -notmatch "本页 $expectedPageCount 条") {
                throw "TraceViewer run '$($ir.label)' event page count mismatch (expected '本页 $expectedPageCount 条'): $($ir.integrity)"
            }
        }
        Write-Output "OFFLINE_TRACEVIEWER_PARITY current=$($tv.currentWindowOptionCount) historical=$($tv.historicalFileOptionCount) inspected=4 cliEventCountParity=True"
    }

    Write-Output "OFFLINE_SUMMARY zipSha=$actualZipSha host1Exit=$($meta.host1ExitCode) host2Exit=$($meta.host2ExitCode) pluginClicks=$totalBizClicks fixtureUiaActions=$($meta.fixtureUiaActions) incidents=2 traces=$($traceFiles.Count)"
    Write-Output '5-AC-02B OFFLINE VERIFICATION PASS'
} finally {
    if ($tempCliExtract -and [System.IO.Directory]::Exists($tempCliExtract)) {
        Remove-Item -LiteralPath $tempCliExtract -Recurse -Force -ErrorAction SilentlyContinue
    }
}
