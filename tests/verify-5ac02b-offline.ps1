[CmdletBinding()]
param(
    [string]$RunDir = '',
    [string]$CliExe = '',
    [string]$ZipPath = '',
    [string]$ExpectedZipSha = '',
    [switch]$RunSelfTest,
    [switch]$AllowLegacyNoTraceViewer
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName System.Drawing

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ZipPath) -and [string]::IsNullOrWhiteSpace($ExpectedZipSha)) {
    $expectedZipPath = Join-Path $repoRoot 'artifacts\releases\1.0.0-c31d24b-win-x64\Rug-1.0.0-win-x64.zip'
    $expectedZipSha = '8bf52f80ea4552af971e0ae7ac23d6aae31271efe715f22d31322e57153c6396'
} elseif ([string]::IsNullOrWhiteSpace($ZipPath) -or [string]::IsNullOrWhiteSpace($ExpectedZipSha)) {
    throw 'When specifying a custom candidate release, BOTH -ZipPath and -ExpectedZipSha must be provided (no silent fallback to historical ZIP).'
} else {
    $expectedZipPath = [System.IO.Path]::GetFullPath($ZipPath)
    $expectedZipSha = $ExpectedZipSha.Trim().ToLowerInvariant()
}

function Get-Sha256Lower([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

# Pure, deterministic evaluator for candidate release package identity vs run-meta.json.
function Test-CandidatePackageIdentity {
    param(
        [Parameter(Mandatory)][string]$ExpectedZipPath,
        [Parameter(Mandatory)][string]$ExpectedZipSha,
        [Parameter(Mandatory)][string]$ActualZipSha,
        [Parameter(Mandatory)]$MetaObj
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    $expSha = $ExpectedZipSha.Trim().ToLowerInvariant()
    $actSha = $ActualZipSha.Trim().ToLowerInvariant()
    if ($actSha -ne $expSha) {
        $errors.Add("Candidate ZIP SHA-256 mismatch on disk: expected=$expSha actual=$actSha")
    }
    if ($null -eq $MetaObj) {
        $errors.Add('run-meta.json object is null')
        return [ordered]@{ ok = $false; errors = @($errors) }
    }
    if (([string]$MetaObj.zipShaBefore).ToLowerInvariant() -ne $expSha -or ([string]$MetaObj.zipShaAfter).ToLowerInvariant() -ne $expSha) {
        $errors.Add("run-meta ZIP SHA-256 mismatch: expected=$expSha before=$($MetaObj.zipShaBefore) after=$($MetaObj.zipShaAfter)")
    }
    $expFull = [System.IO.Path]::GetFullPath($ExpectedZipPath)
    $metaPath = if ([string]::IsNullOrWhiteSpace([string]$MetaObj.zipPath)) { '' } else { [System.IO.Path]::GetFullPath([string]$MetaObj.zipPath) }
    if (-not [string]::Equals($metaPath, $expFull, [StringComparison]::OrdinalIgnoreCase)) {
        $errors.Add("run-meta zipPath mismatch (mixed historical/candidate evidence): expected='$expFull' actual='$metaPath'")
    }
    return [ordered]@{ ok = ($errors.Count -eq 0); errors = @($errors) }
}

# Pure, deterministic evaluator verifying an explicit -CliExe directory's COMPLETE runtime
# file set matches every cli/* entry (size + SHA-256, no missing/extra files) in the candidate ZIP's release-manifest.json.
function Test-CliDirMatchesZipManifest {
    param(
        [Parameter(Mandatory)][string]$CliExePath,
        [Parameter(Mandatory)][string]$ZipPath
    )
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $errors = [System.Collections.Generic.List[string]]::new()
    if (-not [System.IO.File]::Exists($CliExePath)) {
        $errors.Add("Explicit CliExe not found: $CliExePath")
        return [ordered]@{ ok = $false; checkedFiles = 0; errors = @($errors) }
    }
    if (-not [string]::Equals([System.IO.Path]::GetFileName($CliExePath), 'rug.exe', [StringComparison]::OrdinalIgnoreCase)) {
        $errors.Add("Explicit CliExe must be rug.exe, got '$CliExePath'")
        return [ordered]@{ ok = $false; checkedFiles = 0; errors = @($errors) }
    }
    if (-not [System.IO.File]::Exists($ZipPath)) {
        $errors.Add("Candidate ZIP not found for CLI manifest check: $ZipPath")
        return [ordered]@{ ok = $false; checkedFiles = 0; errors = @($errors) }
    }

    $manifestObj = $null
    $za = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $mEntry = $za.Entries | Where-Object { $_.FullName -match '(^|/)release-manifest\.json$' } | Select-Object -First 1
        if ($null -eq $mEntry) {
            $errors.Add("release-manifest.json not found inside candidate ZIP: $ZipPath")
            return [ordered]@{ ok = $false; checkedFiles = 0; errors = @($errors) }
        }
        $sr = [System.IO.StreamReader]::new($mEntry.Open(), [System.Text.Encoding]::UTF8)
        try {
            $manifestObj = $sr.ReadToEnd() | ConvertFrom-Json -ErrorAction Stop
        } finally { $sr.Dispose() }
    } finally { $za.Dispose() }

    $cliEntries = @($manifestObj.files | Where-Object { ([string]$_.relativePath).StartsWith('cli/', [StringComparison]::OrdinalIgnoreCase) })
    if ($cliEntries.Count -eq 0) {
        $errors.Add("Candidate ZIP release-manifest.json contains 0 cli/ entries")
        return [ordered]@{ ok = $false; checkedFiles = 0; errors = @($errors) }
    }

    $cliDir = [System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($CliExePath))
    $actualFiles = @([System.IO.Directory]::EnumerateFiles($cliDir, '*', [System.IO.SearchOption]::AllDirectories))
    if ($actualFiles.Count -ne $cliEntries.Count) {
        $errors.Add("Explicit CliExe directory file count mismatch vs candidate ZIP cli/ manifest: expected=$($cliEntries.Count) actual=$($actualFiles.Count)")
    }

    $expectedSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $checked = 0
    foreach ($ce in $cliEntries) {
        $subRel = ([string]$ce.relativePath).Substring(4) # strip 'cli/'
        $null = $expectedSet.Add($subRel.Replace('\', '/'))
        $diskPath = Join-Path $cliDir ($subRel.Replace('/', '\'))
        if (-not [System.IO.File]::Exists($diskPath)) {
            $errors.Add("Missing candidate CLI component in explicit -CliExe dir: cli/$subRel")
            continue
        }
        $fi = [System.IO.FileInfo]::new($diskPath)
        if ($fi.Length -ne [long]$ce.sizeBytes) {
            $errors.Add("Size mismatch for cli/$subRel in explicit -CliExe dir: expected=$($ce.sizeBytes) actual=$($fi.Length)")
            continue
        }
        $actHash = Get-Sha256Lower $diskPath
        $expHash = ([string]$ce.sha256).ToLowerInvariant()
        if ($actHash -ne $expHash) {
            $errors.Add("SHA-256 mismatch for cli/$subRel in explicit -CliExe dir (mixed/stale release package): expected=$expHash actual=$actHash")
            continue
        }
        $checked++
    }
    foreach ($af in $actualFiles) {
        $rel = [System.IO.Path]::GetRelativePath($cliDir, $af).Replace('\', '/')
        if (-not $expectedSet.Contains($rel)) {
            $errors.Add("Unexpected extra file in explicit -CliExe dir not in candidate ZIP cli/ manifest: cli/$rel")
        }
    }

    return [ordered]@{
        ok           = ($errors.Count -eq 0)
        checkedFiles = $checked
        totalCli     = $cliEntries.Count
        errors       = @($errors)
    }
}

# Pure, deterministic evaluator for a single trace inspect JSON object + expected run contract.
function Test-TraceInspectContract {
    param(
        [Parameter(Mandatory)]$InspectObj,
        [Parameter(Mandatory)][string]$ExpectedInstanceId,
        [Parameter(Mandatory)][int]$ExpectedRunGeneration,
        [Parameter(Mandatory)][int]$ExpectedClicks,
        [bool]$RequireVerifyRecovery = $false,
        [string]$ExpectedRecoveryId = ''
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
    $recoveryPhases = $null
    if ($RequireVerifyRecovery) {
        $vrRets = @($evs | Where-Object { $_.operation -eq 'VerifyRecovery' -and $_.kind -eq 'CallerReturned' } | Sort-Object { [long]$_.sequence })
        if ($vrRets.Count -lt 2) {
            $errors.Add("Recovery trace expected >=2 VerifyRecovery CallerReturned events, found $($vrRets.Count)")
        } else {
            $verifyReturnedSeqs = @($vrRets | ForEach-Object { [long]$_.sequence })
        }

        if (-not [string]::IsNullOrWhiteSpace($ExpectedRecoveryId)) {
            $expCorr = $ExpectedRecoveryId.Replace('-', '').ToLowerInvariant()
            foreach ($vr in $vrRets) {
                $actCorr = ([string]$vr.correlationId).Replace('-', '').ToLowerInvariant()
                if ($actCorr -ne $expCorr) {
                    $errors.Add("VerifyRecovery seq=$($vr.sequence) correlationId='$($vr.correlationId)' mismatch expected recoveryId='$ExpectedRecoveryId'")
                }
            }
        }

        # Strict recovery phase transitions:
        # 1st verification: Validating -> HandingOff (ValidationRejected) -> AwaitingHuman (ValidationRejected)
        # 2nd verification: Validating -> Resolved (None)
        $phaseEvs = @($evs | Where-Object { $_.kind -eq 'Validation' -and $null -ne $_.recovery -and -not [string]::IsNullOrWhiteSpace([string]$_.recovery.phase) } | Sort-Object { [long]$_.sequence })
        if (-not [string]::IsNullOrWhiteSpace($ExpectedRecoveryId)) {
            $expRecLow = $ExpectedRecoveryId.ToLowerInvariant()
            foreach ($pe in $phaseEvs) {
                $peRec = ([string]$pe.recovery.recoveryId).ToLowerInvariant()
                if ($peRec -ne $expRecLow) {
                    $errors.Add("Recovery phase event seq=$($pe.sequence) phase='$($pe.recovery.phase)' recoveryId='$peRec' mismatch expected '$expRecLow'")
                }
            }
        }

        $v1 = $phaseEvs | Where-Object { $_.recovery.phase -eq 'Validating' } | Select-Object -First 1
        $h1 = if ($v1) { $phaseEvs | Where-Object { [long]$_.sequence -gt [long]$v1.sequence -and $_.recovery.phase -eq 'HandingOff' -and $_.error -eq 'ValidationRejected' } | Select-Object -First 1 } else { $null }
        $a1 = if ($h1) { $phaseEvs | Where-Object { [long]$_.sequence -gt [long]$h1.sequence -and $_.recovery.phase -eq 'AwaitingHuman' -and $_.error -eq 'ValidationRejected' } | Select-Object -First 1 } else { $null }
        $v2 = if ($a1) { $phaseEvs | Where-Object { [long]$_.sequence -gt [long]$a1.sequence -and $_.recovery.phase -eq 'Validating' } | Select-Object -First 1 } else { $null }
        $r2 = if ($v2) { $phaseEvs | Where-Object { [long]$_.sequence -gt [long]$v2.sequence -and $_.recovery.phase -eq 'Resolved' -and ($_.error -eq 'None' -or [string]::IsNullOrWhiteSpace([string]$_.error)) } | Select-Object -First 1 } else { $null }

        if ($null -eq $v1 -or $null -eq $h1 -or $null -eq $a1) {
            $errors.Add("Recovery trace missing 1st verification cycle Validating->HandingOff(ValidationRejected)->AwaitingHuman(ValidationRejected) (v1=$(if($v1){$v1.sequence}else{'none'}) h1=$(if($h1){$h1.sequence}else{'none'}) a1=$(if($a1){$a1.sequence}else{'none'}))")
        }
        if ($null -eq $v2 -or $null -eq $r2) {
            $errors.Add("Recovery trace missing 2nd verification cycle Validating->Resolved after 1st rejection (v2=$(if($v2){$v2.sequence}else{'none'}) r2=$(if($r2){$r2.sequence}else{'none'}))")
        }
        if ($r2) {
            $resolvedSeq = [long]$r2.sequence
            $gateSeq = $resolvedSeq
            if ($verifyReturnedSeqs.Count -gt 0 -and $verifyReturnedSeqs[-1] -gt $gateSeq) {
                $gateSeq = $verifyReturnedSeqs[-1]
            }
            $clicksBeforeResolved = @($dispatches | Where-Object { [long]$_.sequence -le $gateSeq })
            $clicksAfterResolved = @($dispatches | Where-Object { [long]$_.sequence -gt $gateSeq })
            if ($clicksBeforeResolved.Count -ne 0) {
                $errors.Add("Found $($clicksBeforeResolved.Count) click(s) at or before Resolved/VerifyRecovery (seq<=$gateSeq)")
            }
            if ($clicksAfterResolved.Count -ne 1) {
                $errors.Add("Expected exactly 1 click strictly after Resolved/VerifyRecovery (seq>$gateSeq), found $($clicksAfterResolved.Count)")
            }
            $recoveryPhases = [ordered]@{
                v1 = [long]$v1.sequence; h1 = [long]$h1.sequence; a1 = [long]$a1.sequence
                v2 = [long]$v2.sequence; r2 = [long]$r2.sequence
            }
        }
    }

    $pairedOk = 0
    $clickDispatchSeqs = @()
    $clickSuccessSeqs = @()
    if ($ExpectedClicks -gt 0) {
        foreach ($d in ($dispatches | Sort-Object { [long]$_.sequence })) {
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
                $clickDispatchSeqs += [long]$d.sequence
                $clickSuccessSeqs += [long]$matches[0].sequence
            }
        }
    }

    return [ordered]@{
        ok                 = ($errors.Count -eq 0)
        instanceId         = $actualInst
        runGen             = $actualGen
        clicks             = $dispatches.Count
        pairedObs          = $pairedOk
        clickDispatchSeqs  = $clickDispatchSeqs
        clickSuccessSeqs   = $clickSuccessSeqs
        verifyReturnedSeqs = $verifyReturnedSeqs
        recoveryPhases     = $recoveryPhases
        eventCount         = $evs.Count
        errors             = @($errors)
    }
}

# Pure, deterministic evaluator for host1.log recoveryId continuity across RECOVERY_RETURNED and CONFIRMED.
function Test-RecoveryLogCorrelation {
    param(
        [Parameter(Mandatory)][string[]]$HostLines
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    $retIds = @()
    $confIds = @()
    foreach ($ln in $HostLines) {
        if ($ln -match '\[calculator-recovery\] RECOVERY_RETURNED status=resolved recoveryId=([0-9a-fA-F\-]{36}) localsPreserved=true') {
            $retIds += $Matches[1].ToLowerInvariant()
        }
        if ($ln -match '\[calculator-recovery\] CONFIRMED display=7.*init=1 before=1 after=1 recoveryId=([0-9a-fA-F\-]{36})') {
            $confIds += $Matches[1].ToLowerInvariant()
        }
    }
    if ($retIds.Count -ne 1) { $errors.Add("Expected exactly 1 RECOVERY_RETURNED line, found $($retIds.Count)") }
    if ($confIds.Count -ne 1) { $errors.Add("Expected exactly 1 CONFIRMED recovery line, found $($confIds.Count)") }
    if ($retIds.Count -eq 1 -and $confIds.Count -eq 1 -and $retIds[0] -ne $confIds[0]) {
        $errors.Add("recoveryId mismatch between RECOVERY_RETURNED ('$($retIds[0])') and CONFIRMED ('$($confIds[0])')")
    }
    return [ordered]@{
        ok                  = ($errors.Count -eq 0)
        recoveryId          = if ($retIds.Count -ge 1) { $retIds[0] } else { '' }
        confirmedRecoveryId = if ($confIds.Count -ge 1) { $confIds[0] } else { '' }
        errors              = @($errors)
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
        [Parameter(Mandatory)][string]$ExpectedKTraceId,
        [int]$ExpectedGJVerificationGen = 2
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    if (-not [System.IO.Directory]::Exists($AnomaliesDir)) {
        $errors.Add("Anomalies directory missing: $AnomaliesDir")
        return [ordered]@{ ok = $false; errors = @($errors) }
    }

    $jsonFiles = @(Get-ChildItem -LiteralPath $AnomaliesDir -File -Filter '*.json' | Sort-Object Name)
    $pngFiles  = @(Get-ChildItem -LiteralPath $AnomaliesDir -File -Filter '*.png' | Sort-Object Name)
    if ($jsonFiles.Count -ne 2) {
        $errors.Add("Expected exactly 2 archived incident JSON files (G-J and K), found $($jsonFiles.Count)")
        return [ordered]@{ ok = $false; errors = @($errors) }
    }
    if ($pngFiles.Count -ne 2) {
        $errors.Add("Expected exactly 2 archived incident PNG files (1-to-1 with JSON), found $($pngFiles.Count)")
    }

    $seenIncIds = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $seenRecIds = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $seenPngs   = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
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

        # Strict 1-to-1 JSON <-> PNG naming & uniqueness contract
        $pngName = [string]$obj.screenshotPath
        $expectedPngName = [System.IO.Path]::GetFileNameWithoutExtension($jf.Name) + '.png'
        if ([string]::IsNullOrWhiteSpace($pngName)) {
            $errors.Add("Missing screenshotPath in $($jf.Name)")
        } else {
            if ($pngName.IndexOfAny([char[]]@('\', '/')) -ge 0) {
                $errors.Add("screenshotPath '$pngName' must be a single filename without path separators")
            }
            if (-not $seenPngs.Add($pngName)) {
                $errors.Add("Duplicate/shared screenshotPath '$pngName' referenced by multiple incidents")
            }
            if (-not [string]::Equals($pngName, $expectedPngName, [StringComparison]::OrdinalIgnoreCase)) {
                $errors.Add("Screenshot naming mismatch in $($jf.Name): expected '$expectedPngName' actual '$pngName'")
            }
        }
        $instN = $instId.Replace('-', '')
        if (-not [string]::IsNullOrWhiteSpace($instN) -and $jf.Name.IndexOf($instN, [StringComparison]::OrdinalIgnoreCase) -lt 0) {
            $errors.Add("Incident JSON filename '$($jf.Name)' does not match instanceId '$instId'")
        }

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
            if ([int]$gj.verification.generation -ne $ExpectedGJVerificationGen) {
                $errors.Add("G-J verification.generation=$($gj.verification.generation) mismatch expected=$ExpectedGJVerificationGen (must equal actual verification count: 1 rejected + 1 resolved)")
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

# Pure, deterministic evaluator for TraceViewer UI report vs CLI trace parity (RF02).
function Test-TraceViewerParity {
    param(
        [Parameter(Mandatory)]$TvObj,
        [Parameter(Mandatory)][object[]]$ExpectedRuns
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    if ($null -eq $TvObj) {
        $errors.Add('TraceViewer report object is null')
        return [ordered]@{ ok = $false; errors = @($errors) }
    }
    if ([int]$TvObj.currentWindowOptionCount -lt 1 -or [int]$TvObj.historicalFileOptionCount -lt 4) {
        $errors.Add("TraceViewer option counts invalid: current=$($TvObj.currentWindowOptionCount) historical=$($TvObj.historicalFileOptionCount)")
    }
    $inspected = if ($TvObj.inspectedRuns) { @($TvObj.inspectedRuns) } else { @() }
    if ($inspected.Count -ne 4) {
        $errors.Add("TraceViewer must inspect exactly 4 unique historical runs (E, F, G-J, K), got $($inspected.Count)")
        return [ordered]@{ ok = $false; errors = @($errors) }
    }

    $seenLabels = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $seenInsts  = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $byLabel = @{}
    foreach ($ir in $inspected) {
        $lbl = [string]$ir.label
        $inst = ([string]$ir.instanceId).ToLowerInvariant()
        if (-not $seenLabels.Add($lbl)) { $errors.Add("Duplicate TraceViewer run label '$lbl'") }
        if (-not $seenInsts.Add($inst)) { $errors.Add("Duplicate TraceViewer instanceId '$inst'") }
        $byLabel[$lbl] = $ir
    }

    foreach ($exp in $ExpectedRuns) {
        if (-not $byLabel.ContainsKey($exp.Label)) {
            $errors.Add("Missing TraceViewer inspection for '$($exp.Label)'")
            continue
        }
        $ir = $byLabel[$exp.Label]
        if (-not $ir.selected) { $errors.Add("TraceViewer run '$($exp.Label)' was not selected") }
        if ([string]$ir.pluginId -ne $exp.PluginId) { $errors.Add("TraceViewer '$($exp.Label)' pluginId='$($ir.pluginId)' != '$($exp.PluginId)'") }
        if (([string]$ir.instanceId).ToLowerInvariant() -ne $exp.InstanceId.ToLowerInvariant()) {
            $errors.Add("TraceViewer '$($exp.Label)' instanceId='$($ir.instanceId)' != '$($exp.InstanceId)'")
        }
        if ([int]$ir.runGeneration -ne [int]$exp.RunGen) {
            $errors.Add("TraceViewer '$($exp.Label)' runGeneration=$($ir.runGeneration) != $($exp.RunGen)")
        }
        $expTid = $exp.TraceId.ToLowerInvariant()
        $expTidN = $expTid.Replace('-', '')
        if ([string]::IsNullOrWhiteSpace([string]$ir.traceId) -or ([string]$ir.traceId).ToLowerInvariant() -ne $expTid) {
            $errors.Add("TraceViewer '$($exp.Label)' traceId='$($ir.traceId)' != '$expTid'")
        }
        if (([string]$ir.itemName) -notmatch $expTidN) {
            $errors.Add("TraceViewer '$($exp.Label)' itemName does not contain traceId '$expTidN'")
        }

        # Distinguish live unsealed host session vs sealed valid
        $intTxt = [string]$ir.integrity
        if ($intTxt -notmatch '已知丢失 0') {
            $errors.Add("TraceViewer '$($exp.Label)' missing '已知丢失 0': $intTxt")
        }
        $isUnsealed = ($intTxt -match '未封存 session 出现 Incomplete 是正常情况')
        $isValid    = ($intTxt -match '^Valid\b')
        if (-not $isUnsealed -and -not $isValid) {
            $errors.Add("TraceViewer '$($exp.Label)' unexpected integrity status: $intTxt")
        }
        if ($ir.sessionState -notin @('unsealed_while_host_running', 'sealed_valid')) {
            $errors.Add("TraceViewer '$($exp.Label)' missing explicit sessionState classification (got '$($ir.sessionState)')")
        }
        $expectedPage1 = [Math]::Min(100, [int]$exp.CliEvents)
        $expectedPages = [Math]::Max(1, [int][Math]::Ceiling([double]$exp.CliEvents / 100.0))
        if ($intTxt -notmatch "本页 $expectedPage1 条") {
            $errors.Add("TraceViewer '$($exp.Label)' page-1 event count mismatch (expected '本页 $expectedPage1 条'): $intTxt")
        }
        if ([int]$ir.pagesLoaded -ne $expectedPages) {
            $errors.Add("TraceViewer '$($exp.Label)' pagesLoaded=$($ir.pagesLoaded) != expected=$expectedPages (CLI events=$($exp.CliEvents), 100/page)")
        }
        if ([int]$ir.capturedEventCount -ne [int]$exp.CliEvents) {
            $errors.Add("TraceViewer '$($exp.Label)' capturedEventCount=$($ir.capturedEventCount) != CLI events=$($exp.CliEvents)")
        }
        if (-not $ir.hasStart -or -not $ir.hasStop) {
            $errors.Add("TraceViewer '$($exp.Label)' did not observe Start/Stop events in UI (hasStart=$($ir.hasStart) hasStop=$($ir.hasStop))")
        }
        if ([int]$ir.clickObservedDispatchCount -ne [int]$exp.ExpectedClicks -or [int]$ir.clickObservedSuccessCount -ne [int]$exp.ExpectedClicks) {
            $errors.Add("TraceViewer '$($exp.Label)' ClickObserved UI counts mismatch (expected=$($exp.ExpectedClicks) dispatch=$($ir.clickObservedDispatchCount) success=$($ir.clickObservedSuccessCount))")
        }
        if ($exp.RequireRecovery) {
            if ($ir.recoveryOrderVerified -ne $true) {
                $errors.Add("TraceViewer '$($exp.Label)' recoveryOrderVerified is not true")
            }
            $rp = $ir.recoveryEvidence
            if ($null -eq $rp -or
                [long]$rp.v1Seq -le 0 -or
                [long]$rp.h1Seq -le [long]$rp.v1Seq -or
                [long]$rp.a1Seq -le [long]$rp.h1Seq -or
                [long]$rp.v2Seq -le [long]$rp.a1Seq -or
                [long]$rp.r2Seq -le [long]$rp.v2Seq -or
                [long]$rp.clickDispatchSeq -le [long]$rp.r2Seq -or
                [long]$rp.clickSuccessSeq -le [long]$rp.clickDispatchSeq) {
                $errors.Add("TraceViewer '$($exp.Label)' recovery sequence ordering invalid: $($rp | ConvertTo-Json -Compress -Depth 3)")
            }
            $expRp = $exp.ExpectedRecoveryEvidence
            if ($null -eq $expRp) {
                $errors.Add("TraceViewer '$($exp.Label)' missing expected CLI recovery sequences for exact parity check")
            } elseif ($null -ne $rp) {
                foreach ($fld in @('v1Seq', 'h1Seq', 'a1Seq', 'v2Seq', 'r2Seq', 'clickDispatchSeq', 'clickSuccessSeq')) {
                    if ([long]$rp.$fld -ne [long]$expRp.$fld) {
                        $errors.Add("TraceViewer '$($exp.Label)' $fld=$($rp.$fld) != CLI actual=$($expRp.$fld)")
                    }
                }
            }
        }
        if ($exp.RequireAwaitingHuman -and -not $ir.hasAwaitingHuman) {
            $errors.Add("TraceViewer '$($exp.Label)' did not observe AwaitingHuman event in UI")
        }
    }

    return [ordered]@{
        ok     = ($errors.Count -eq 0)
        errors = @($errors)
    }
}

# ============================================================================
# Self-Test Mode: Deterministic Negative Counterexamples (§6 + RF01 + RF02)
# ============================================================================
if ($RunSelfTest) {
    $baseInst = '11111111-1111-1111-1111-111111111111'
    $kInst    = '33333333-3333-3333-3333-333333333333'
    $opId     = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    $recId1   = 'dddddddd-dddd-dddd-dddd-dddddddddddd'
    $recId2   = 'eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee'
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

    # RF02: Valid 2-cycle recovery baseline (Validating->HandingOff->AwaitingHuman, then Validating->Resolved, then ClickObserved)
    $recCorr = $recId1.Replace('-', '')
    $goodRecEvs = @(
        [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = 's1'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 2; operation = $null; kind = 'Validation'; status = 'Validating'; error = 'None'; recovery = [pscustomobject]@{ recoveryId = $recId1; phase = 'Validating' } },
        [pscustomobject]@{ sequence = 3; operation = $null; kind = 'Validation'; status = 'HandingOff'; error = 'ValidationRejected'; recovery = [pscustomobject]@{ recoveryId = $recId1; phase = 'HandingOff' } },
        [pscustomobject]@{ sequence = 4; operation = $null; kind = 'Validation'; status = 'AwaitingHuman'; error = 'ValidationRejected'; recovery = [pscustomobject]@{ recoveryId = $recId1; phase = 'AwaitingHuman' } },
        [pscustomobject]@{ sequence = 5; operation = 'VerifyRecovery'; kind = 'CallerReturned'; operationId = 'v1'; correlationId = $recCorr; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 6; operation = $null; kind = 'Validation'; status = 'Validating'; error = 'None'; recovery = [pscustomobject]@{ recoveryId = $recId1; phase = 'Validating' } },
        [pscustomobject]@{ sequence = 7; operation = $null; kind = 'Validation'; status = 'Resolved'; error = 'None'; recovery = [pscustomobject]@{ recoveryId = $recId1; phase = 'Resolved' } },
        [pscustomobject]@{ sequence = 8; operation = 'VerifyRecovery'; kind = 'CallerReturned'; operationId = 'v2'; correlationId = $recCorr; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 9; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 10; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 11; operation = 'Stop'; kind = 'CallerReturned'; operationId = 'e1'; status = 'Success'; validationState = 'NotApplicable' }
    )
    Assert-Neg 'rf02_rec_baseline_2cycle_valid' ((Test-TraceInspectContract (New-SyntheticTrace -Events $goodRecEvs) $baseInst 1 1 -RequireVerifyRecovery $true -ExpectedRecoveryId $recId1).ok)

    # RF01 Counterexample: Click BEFORE final VerifyRecovery/Resolved rejected!
    $clickBeforeVr = @(
        [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = 's1'; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 2; operation = $null; kind = 'Validation'; status = 'Validating'; error = 'None'; recovery = [pscustomobject]@{ recoveryId = $recId1; phase = 'Validating' } },
        [pscustomobject]@{ sequence = 3; operation = $null; kind = 'Validation'; status = 'HandingOff'; error = 'ValidationRejected'; recovery = [pscustomobject]@{ recoveryId = $recId1; phase = 'HandingOff' } },
        [pscustomobject]@{ sequence = 4; operation = $null; kind = 'Validation'; status = 'AwaitingHuman'; error = 'ValidationRejected'; recovery = [pscustomobject]@{ recoveryId = $recId1; phase = 'AwaitingHuman' } },
        [pscustomobject]@{ sequence = 5; operation = 'VerifyRecovery'; kind = 'CallerReturned'; operationId = 'v1'; correlationId = $recCorr; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 6; operation = 'ClickObserved'; kind = 'Dispatch'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 7; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = $opId; status = 'Success'; validationState = 'Present' },
        [pscustomobject]@{ sequence = 8; operation = $null; kind = 'Validation'; status = 'Validating'; error = 'None'; recovery = [pscustomobject]@{ recoveryId = $recId1; phase = 'Validating' } },
        [pscustomobject]@{ sequence = 9; operation = $null; kind = 'Validation'; status = 'Resolved'; error = 'None'; recovery = [pscustomobject]@{ recoveryId = $recId1; phase = 'Resolved' } },
        [pscustomobject]@{ sequence = 10; operation = 'VerifyRecovery'; kind = 'CallerReturned'; operationId = 'v2'; correlationId = $recCorr; status = 'Success'; validationState = 'NotApplicable' },
        [pscustomobject]@{ sequence = 11; operation = 'Stop'; kind = 'CallerReturned'; operationId = 'e1'; status = 'Success'; validationState = 'NotApplicable' }
    )
    Assert-Neg 'rf01_neg_click_before_verify_recovery_rejected' (-not (Test-TraceInspectContract (New-SyntheticTrace -Events $clickBeforeVr) $baseInst 1 1 -RequireVerifyRecovery $true -ExpectedRecoveryId $recId1).ok)

    # RF02 Negative Control: Real RF01 trace (run-live-20261225-155647-7396b6) missing 1st validation MUST be rejected!
    $rf01Dir = Join-Path $repoRoot 'artifacts\5ac02b-evidence\runs\run-live-20261225-155647-7396b6'
    $rf01GjTraceFile = Join-Path $rf01Dir 'trace-inspect-d522e96d-519d-404e-a4d1-eda9cb3b2d7f.json'
    if ([System.IO.File]::Exists($rf01GjTraceFile)) {
        $rf01TraceObj = [System.IO.File]::ReadAllText($rf01GjTraceFile, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        $rf01TraceRes = Test-TraceInspectContract -InspectObj $rf01TraceObj -ExpectedInstanceId '824975be-1a7d-4514-a658-2c7db60de48c' -ExpectedRunGeneration 1 -ExpectedClicks 1 -RequireVerifyRecovery $true -ExpectedRecoveryId '2b92a62c-cf46-48c6-8ef8-d9eef284f5a0'
        $rf01IncRes = Test-IncidentArchiveContract -AnomaliesDir (Join-Path $rf01Dir 'anomalies') `
            -ExpectedGJInstanceId '824975be-1a7d-4514-a658-2c7db60de48c' -ExpectedGJRunGen 1 -ExpectedGJTraceId 'd522e96d-519d-404e-a4d1-eda9cb3b2d7f' -ExpectedGJRecoveryId '2b92a62c-cf46-48c6-8ef8-d9eef284f5a0' `
            -ExpectedKInstanceId '31680533-e906-4b11-96b8-6216530629bb' -ExpectedKRunGen 2 -ExpectedKTraceId '1c040959-da39-4dfd-89d4-3f8f00865b89' -ExpectedGJVerificationGen 2
        Assert-Neg 'rf02_neg_rf01_real_trace_missing_first_validation_rejected' ((-not $rf01TraceRes.ok) -and (-not $rf01IncRes.ok))
    }

    # RF01 + RF02 Incident Archive Counterexamples
    $tmpAnom = Join-Path ([System.IO.Path]::GetTempPath()) ("rug-5ac02b-anom-st-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    [System.IO.Directory]::CreateDirectory($tmpAnom) | Out-Null
    try {
        function Write-TinyPng([string]$Path) {
            $b = New-Object System.Drawing.Bitmap(4, 4)
            $b.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
            $b.Dispose()
        }
        $stem1 = "20261225_000001_0000001_calculator_recovery_$($baseInst.Replace('-',''))_aaaa"
        $stem2 = "20261225_000002_0000002_calculator_recovery_$($kInst.Replace('-',''))_bbbb"
        function New-IncSet([string]$Sub, [string]$Inc1Id, [string]$Inc2Id, [bool]$CorruptPng, [string]$GjVerStatus, [int]$GjVerGen, [string]$Png1Ref = "$stem1.png", [string]$Png2Ref = "$stem2.png") {
            $d = Join-Path $tmpAnom $Sub
            [System.IO.Directory]::CreateDirectory($d) | Out-Null
            if ($CorruptPng) { [System.IO.File]::WriteAllBytes((Join-Path $d "$stem1.png"), [byte[]]@(0x89, 0x50, 0x4E, 0x47, 0x00, 0x00)) }
            else { Write-TinyPng (Join-Path $d "$stem1.png") }
            Write-TinyPng (Join-Path $d "$stem2.png")
            $j1 = @{ incidentId = $Inc1Id; instanceId = $baseInst; runGeneration = 1; recoveryId = $recId1; screenshotPath = $Png1Ref; traceLink = @{ traceId = 'tr-1' }; verification = @{ recoveryId = $recId1; generation = $GjVerGen; status = $GjVerStatus; error = 'None' } } | ConvertTo-Json -Depth 4
            $j2 = @{ incidentId = $Inc2Id; instanceId = $kInst;    runGeneration = 2; recoveryId = $recId2; screenshotPath = $Png2Ref; traceLink = @{ traceId = 'tr-2' }; verification = $null } | ConvertTo-Json -Depth 4
            [System.IO.File]::WriteAllText((Join-Path $d "$stem1.json"), $j1, $utf8NoBom)
            [System.IO.File]::WriteAllText((Join-Path $d "$stem2.json"), $j2, $utf8NoBom)
            return $d
        }
        $goodDir = New-IncSet 'good' 'inc-1' 'inc-2' $false 'resolved' 2
        Assert-Neg 'rf01_inc_baseline_valid' ((Test-IncidentArchiveContract $goodDir $baseInst 1 'tr-1' $recId1 $kInst 2 'tr-2' 2).ok)

        $dupDir = New-IncSet 'dup' 'inc-same' 'inc-same' $false 'resolved' 2
        Assert-Neg 'rf01_inc_neg1_duplicate_incidentId_rejected' (-not (Test-IncidentArchiveContract $dupDir $baseInst 1 'tr-1' $recId1 $kInst 2 'tr-2' 2).ok)

        $corruptDir = New-IncSet 'corrupt' 'inc-1' 'inc-2' $true 'resolved' 2
        Assert-Neg 'rf01_inc_neg2_corrupt_png_rejected' (-not (Test-IncidentArchiveContract $corruptDir $baseInst 1 'tr-1' $recId1 $kInst 2 'tr-2' 2).ok)

        $badVerDir = New-IncSet 'badver' 'inc-1' 'inc-2' $false 'needs_human' 1
        Assert-Neg 'rf01_inc_neg3_verification_mismatch_rejected' (-not (Test-IncidentArchiveContract $badVerDir $baseInst 1 'tr-1' $recId1 $kInst 2 'tr-2' 2).ok)

        # RF02 Incident Counterexamples: shared screenshot + mismatched screenshot naming
        $sharedPngDir = New-IncSet 'sharedpng' 'inc-1' 'inc-2' $false 'resolved' 2 "$stem1.png" "$stem1.png"
        Assert-Neg 'rf02_inc_neg_shared_screenshot_rejected' (-not (Test-IncidentArchiveContract $sharedPngDir $baseInst 1 'tr-1' $recId1 $kInst 2 'tr-2' 2).ok)

        $swapPngDir = New-IncSet 'swappng' 'inc-1' 'inc-2' $false 'resolved' 2 "$stem2.png" "$stem1.png"
        Assert-Neg 'rf02_inc_neg_screenshot_mismatch_rejected' (-not (Test-IncidentArchiveContract $swapPngDir $baseInst 1 'tr-1' $recId1 $kInst 2 'tr-2' 2).ok)
    } finally {
        if ([System.IO.Directory]::Exists($tmpAnom)) { Remove-Item -LiteralPath $tmpAnom -Recurse -Force -ErrorAction SilentlyContinue }
    }

    # RF02 Log Counterexample: only CONFIRMED recoveryId modified -> REJECTED!
    $goodLogs = @(
        "Lua: [calculator-recovery] RECOVERY_RETURNED status=resolved recoveryId=$recId1 localsPreserved=true",
        "Lua: [calculator-recovery] CONFIRMED display=7 score=0.9997 init=1 before=1 after=1 recoveryId=$recId1"
    )
    $badConfLogs = @(
        "Lua: [calculator-recovery] RECOVERY_RETURNED status=resolved recoveryId=$recId1 localsPreserved=true",
        "Lua: [calculator-recovery] CONFIRMED display=7 score=0.9997 init=1 before=1 after=1 recoveryId=$recId2"
    )
    Assert-Neg 'rf02_log_baseline_valid' ((Test-RecoveryLogCorrelation $goodLogs).ok)
    Assert-Neg 'rf02_log_neg_confirmed_recoveryId_mismatch_rejected' (-not (Test-RecoveryLogCorrelation $badConfLogs).ok)

    # RF02 + RF03 TraceViewer Parity Counterexamples
    $tvExp = @(
        [pscustomobject]@{ Label = 'E_minimal_normal';   PluginId = 'calculator_minimal';  InstanceId = '11111111-1111-1111-1111-111111111111'; RunGen = 1; TraceId = 'aaaa1111-1111-1111-1111-111111111111'; CliEvents = 97;  ExpectedClicks = 1; RequireRecovery = $false; RequireAwaitingHuman = $false; ExpectedRecoveryEvidence = $null },
        [pscustomobject]@{ Label = 'F_minimal_70';       PluginId = 'calculator_minimal';  InstanceId = '22222222-2222-2222-2222-222222222222'; RunGen = 2; TraceId = 'bbbb2222-2222-2222-2222-222222222222'; CliEvents = 34;  ExpectedClicks = 0; RequireRecovery = $false; RequireAwaitingHuman = $false; ExpectedRecoveryEvidence = $null },
        [pscustomobject]@{ Label = 'GJ_recovery_resume'; PluginId = 'calculator_recovery'; InstanceId = '33333333-3333-3333-3333-333333333333'; RunGen = 1; TraceId = 'cccc3333-3333-3333-3333-333333333333'; CliEvents = 142; ExpectedClicks = 1; RequireRecovery = $true;  RequireAwaitingHuman = $false; ExpectedRecoveryEvidence = [pscustomobject]@{ v1Seq = 198; h1Seq = 200; a1Seq = 202; v2Seq = 210; r2Seq = 212; clickDispatchSeq = 243; clickSuccessSeq = 262 } },
        [pscustomobject]@{ Label = 'K_recovery_stop';    PluginId = 'calculator_recovery'; InstanceId = '44444444-4444-4444-4444-444444444444'; RunGen = 2; TraceId = 'dddd4444-4444-4444-4444-444444444444'; CliEvents = 35;  ExpectedClicks = 0; RequireRecovery = $false; RequireAwaitingHuman = $true;  ExpectedRecoveryEvidence = $null }
    )
    function New-SynTv([bool]$DupInst = $false, [bool]$GjOrderOk = $true, [long]$GjClickDispatchSeq = 243, [int]$GjCapturedCount = 142, [int]$GjPagesLoaded = 2) {
        return [pscustomobject]@{
            currentWindowOptionCount  = 5
            historicalFileOptionCount = 5
            inspectedRuns             = @(
                [pscustomobject]@{ label = 'E_minimal_normal';   pluginId = 'calculator_minimal';  instanceId = '11111111-1111-1111-1111-111111111111'; runGeneration = 1; traceId = 'aaaa1111-1111-1111-1111-111111111111'; selected = $true; itemName = '文件 · aaaa1111111111111111111111111111'; integrity = 'Incomplete · 未封存 session 出现 Incomplete 是正常情况。 · 本页 97 条；已知丢失 0';  sessionState = 'unsealed_while_host_running'; pagesLoaded = 1; capturedEventCount = 97; hasStart = $true; hasStop = $true; clickObservedDispatchCount = 1; clickObservedSuccessCount = 1; hasAwaitingHuman = $false; recoveryOrderVerified = $false; recoveryEvidence = $null },
                [pscustomobject]@{ label = 'F_minimal_70';       pluginId = 'calculator_minimal';  instanceId = $(if($DupInst){'11111111-1111-1111-1111-111111111111'}else{'22222222-2222-2222-2222-222222222222'}); runGeneration = 2; traceId = 'bbbb2222-2222-2222-2222-222222222222'; selected = $true; itemName = '文件 · bbbb2222222222222222222222222222'; integrity = 'Incomplete · 未封存 session 出现 Incomplete 是正常情况。 · 本页 34 条；已知丢失 0';  sessionState = 'unsealed_while_host_running'; pagesLoaded = 1; capturedEventCount = 34; hasStart = $true; hasStop = $true; clickObservedDispatchCount = 0; clickObservedSuccessCount = 0; hasAwaitingHuman = $false; recoveryOrderVerified = $false; recoveryEvidence = $null },
                [pscustomobject]@{ label = 'GJ_recovery_resume'; pluginId = 'calculator_recovery'; instanceId = '33333333-3333-3333-3333-333333333333'; runGeneration = 1; traceId = 'cccc3333-3333-3333-3333-333333333333'; selected = $true; itemName = '文件 · cccc3333333333333333333333333333'; integrity = 'Incomplete · 未封存 session 出现 Incomplete 是正常情况。 · 本页 100 条；已知丢失 0'; sessionState = 'unsealed_while_host_running'; pagesLoaded = $GjPagesLoaded; capturedEventCount = $GjCapturedCount; hasStart = $true; hasStop = $true; clickObservedDispatchCount = 1; clickObservedSuccessCount = 1; hasAwaitingHuman = $true;  recoveryOrderVerified = $GjOrderOk; recoveryEvidence = [pscustomobject]@{ v1Seq = 198; h1Seq = 200; a1Seq = 202; v2Seq = 210; r2Seq = 212; clickDispatchSeq = $GjClickDispatchSeq; clickSuccessSeq = 262 } },
                [pscustomobject]@{ label = 'K_recovery_stop';    pluginId = 'calculator_recovery'; instanceId = '44444444-4444-4444-4444-444444444444'; runGeneration = 2; traceId = 'dddd4444-4444-4444-4444-444444444444'; selected = $true; itemName = '文件 · dddd4444444444444444444444444444'; integrity = 'Incomplete · 未封存 session 出现 Incomplete 是正常情况。 · 本页 35 条；已知丢失 0';  sessionState = 'unsealed_while_host_running'; pagesLoaded = 1; capturedEventCount = 35; hasStart = $true; hasStop = $true; clickObservedDispatchCount = 0; clickObservedSuccessCount = 0; hasAwaitingHuman = $true;  recoveryOrderVerified = $false; recoveryEvidence = $null }
            )
        }
    }
    Assert-Neg 'rf02_tv_baseline_valid' ((Test-TraceViewerParity (New-SynTv) $tvExp).ok)
    Assert-Neg 'rf02_tv_neg_duplicate_instance_rejected' (-not (Test-TraceViewerParity (New-SynTv -DupInst $true) $tvExp).ok)
    Assert-Neg 'rf02_tv_neg_gj_recovery_order_false_rejected' (-not (Test-TraceViewerParity (New-SynTv -GjOrderOk $false) $tvExp).ok)
    Assert-Neg 'rf03_tv_neg_clickDispatchSeq_mismatch_rejected' (-not (Test-TraceViewerParity (New-SynTv -GjClickDispatchSeq 244) $tvExp).ok)
    Assert-Neg 'rf03_tv_neg_truncated_capture_and_pages_rejected' (-not (Test-TraceViewerParity (New-SynTv -GjCapturedCount 100 -GjPagesLoaded 1) $tvExp).ok)

    # 5-AC-04 Candidate Package Parameterization Counterexamples
    $rcPathA = Join-Path $repoRoot 'artifacts\releases\1.0.0-rc-test-win-x64\Rug-1.0.0-win-x64.zip'
    $rcPathB = Join-Path $repoRoot 'artifacts\releases\1.0.0-c31d24b-win-x64\Rug-1.0.0-win-x64.zip'
    $shaA = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
    $shaB = '8bf52f80ea4552af971e0ae7ac23d6aae31271efe715f22d31322e57153c6396'
    $metaA = [pscustomobject]@{ zipPath = $rcPathA; zipShaBefore = $shaA; zipShaAfter = $shaA }
    $metaB = [pscustomobject]@{ zipPath = $rcPathB; zipShaBefore = $shaB; zipShaAfter = $shaB }
    Assert-Neg 'rc_pkg_baseline_valid' ((Test-CandidatePackageIdentity $rcPathA $shaA $shaA $metaA).ok)
    Assert-Neg 'rc_pkg_neg1_wrong_zip_sha_rejected' (-not (Test-CandidatePackageIdentity $rcPathA $shaA $shaB $metaA).ok)
    Assert-Neg 'rc_pkg_neg2_wrong_zip_path_rejected' (-not (Test-CandidatePackageIdentity $rcPathA $shaA $shaA ([pscustomobject]@{ zipPath = $rcPathB; zipShaBefore = $shaA; zipShaAfter = $shaA })).ok)
    Assert-Neg 'rc_pkg_neg3_historical_meta_mixed_with_new_rc_rejected' (-not (Test-CandidatePackageIdentity $rcPathA $shaA $shaA $metaB).ok)

    # 5-AC-04 RF01: Explicit -CliExe complete cli/ manifest SHA-256 parity counterexample
    $tmpCliSt = Join-Path ([System.IO.Path]::GetTempPath()) ("rug-5ac04-clist-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    [System.IO.Directory]::CreateDirectory($tmpCliSt) | Out-Null
    try {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $srcPack = Join-Path $tmpCliSt 'pack\Rug-1.0.0-win-x64'
        $srcCli  = Join-Path $srcPack 'cli'
        [System.IO.Directory]::CreateDirectory($srcCli) | Out-Null
        [System.IO.File]::WriteAllText((Join-Path $srcCli 'rug.exe'), 'FAKE-RUG-EXE-V1', $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $srcCli 'Rug.Cli.dll'), 'FAKE-CLI-DLL-V1', $utf8NoBom)
        $mFiles = @(
            [ordered]@{ relativePath = 'cli/rug.exe';     sizeBytes = (Get-Item (Join-Path $srcCli 'rug.exe')).Length;     sha256 = (Get-Sha256Lower (Join-Path $srcCli 'rug.exe')) },
            [ordered]@{ relativePath = 'cli/Rug.Cli.dll'; sizeBytes = (Get-Item (Join-Path $srcCli 'Rug.Cli.dll')).Length; sha256 = (Get-Sha256Lower (Join-Path $srcCli 'Rug.Cli.dll')) }
        )
        [System.IO.File]::WriteAllText((Join-Path $srcPack 'release-manifest.json'), (@{ schemaVersion = 1; files = $mFiles } | ConvertTo-Json -Depth 4), $utf8NoBom)
        $synZip = Join-Path $tmpCliSt 'syn-rc.zip'
        [System.IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $tmpCliSt 'pack'), $synZip)
        Assert-Neg 'rf01_cli_manifest_baseline_valid' ((Test-CliDirMatchesZipManifest (Join-Path $srcCli 'rug.exe') $synZip).ok)
        # Keep rug.exe identical, tamper ONLY companion Rug.Cli.dll -> MUST reject!
        [System.IO.File]::WriteAllText((Join-Path $srcCli 'Rug.Cli.dll'), 'STALE-CLI-DLL-0', $utf8NoBom)
        Assert-Neg 'rf01_cli_manifest_neg_stale_component_rejected' (-not (Test-CliDirMatchesZipManifest (Join-Path $srcCli 'rug.exe') $synZip).ok)
    } finally {
        if ([System.IO.Directory]::Exists($tmpCliSt)) { Remove-Item -LiteralPath $tmpCliSt -Recurse -Force -ErrorAction SilentlyContinue }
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

if (-not [System.IO.File]::Exists($expectedZipPath)) { throw "Candidate release ZIP not found: $expectedZipPath" }
$actualZipSha = Get-Sha256Lower $expectedZipPath
$meta = [System.IO.File]::ReadAllText((Join-Path $fullRunDir 'run-meta.json'), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
$pkgEval = Test-CandidatePackageIdentity -ExpectedZipPath $expectedZipPath -ExpectedZipSha $expectedZipSha -ActualZipSha $actualZipSha -MetaObj $meta
if (-not $pkgEval.ok) {
    throw "Candidate package identity check failed: $($pkgEval.errors -join '; ')"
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
} else {
    $cliParity = Test-CliDirMatchesZipManifest -CliExePath $CliExe -ZipPath $expectedZipPath
    if (-not $cliParity.ok) {
        throw "Explicit -CliExe does not match candidate ZIP cli/ manifest ($($cliParity.errors.Count) error(s)): $(($cliParity.errors | Select-Object -First 5) -join '; ')"
    }
    Write-Output "OFFLINE_CLI_MANIFEST_VERIFIED cliFiles=$($cliParity.checkedFiles)/$($cliParity.totalCli)"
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

    # Correlate recoveryId strictly across RECOVERY_RETURNED and CONFIRMED in host1.log
    $recLogEval = Test-RecoveryLogCorrelation -HostLines $host1Lines
    if (-not $recLogEval.ok) {
        throw "Recovery coroutine continuity proof failed: $($recLogEval.errors -join '; ')"
    }
    $gjRecoveryId = $recLogEval.recoveryId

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
        @{ Label = 'E_minimal_normal';   Plugin = 'calculator_minimal';  Clicks = 1; ReqRec = $false; ReqAwait = $false },
        @{ Label = 'F_minimal_70';       Plugin = 'calculator_minimal';  Clicks = 0; ReqRec = $false; ReqAwait = $false },
        @{ Label = 'GJ_recovery_resume'; Plugin = 'calculator_recovery'; Clicks = 1; ReqRec = $true;  ReqAwait = $false },
        @{ Label = 'K_recovery_stop';    Plugin = 'calculator_recovery'; Clicks = 0; ReqRec = $false; ReqAwait = $true  }
    )
    $totalBizClicks = 0
    $tvExpectedRuns = @()
    for ($i = 0; $i -lt 4; $i++) {
        $st = $starts[$i]
        $sp = $expectedSpec[$i]
        if ($st.PluginId -ne $sp.Plugin) {
            throw "Run #$($i+1) plugin mismatch: expected=$($sp.Plugin) actual=$($st.PluginId)"
        }
        $trObj = $byInst[$st.InstanceId]
        $expRec = if ($sp.ReqRec) { $gjRecoveryId } else { '' }
        $eval = Test-TraceInspectContract -InspectObj $trObj -ExpectedInstanceId $st.InstanceId -ExpectedRunGeneration $st.RunGen -ExpectedClicks $sp.Clicks -RequireVerifyRecovery:$sp.ReqRec -ExpectedRecoveryId $expRec
        if (-not $eval.ok) {
            throw "Run #$($i+1) ($($sp.Label)) trace contract failed: $($eval.errors -join '; ')"
        }
        $totalBizClicks += $eval.clicks
        $phaseNote = if ($eval.recoveryPhases) { " phases=v1:$($eval.recoveryPhases.v1),h1:$($eval.recoveryPhases.h1),a1:$($eval.recoveryPhases.a1),v2:$($eval.recoveryPhases.v2),r2:$($eval.recoveryPhases.r2)" } else { '' }
        Write-Output "OFFLINE_RUN [$($sp.Label)] plugin=$($st.PluginId) inst=$($st.InstanceId) gen=$($st.RunGen) traceId=$($traceIdByInst[$st.InstanceId]) clicks=$($eval.clicks) pairedObs=$($eval.pairedObs)$phaseNote"
        $expRecEv = $null
        if ($sp.ReqRec -and $eval.recoveryPhases -and $eval.clickDispatchSeqs.Count -eq 1 -and $eval.clickSuccessSeqs.Count -eq 1) {
            $expRecEv = [pscustomobject]@{
                v1Seq            = [long]$eval.recoveryPhases.v1
                h1Seq            = [long]$eval.recoveryPhases.h1
                a1Seq            = [long]$eval.recoveryPhases.a1
                v2Seq            = [long]$eval.recoveryPhases.v2
                r2Seq            = [long]$eval.recoveryPhases.r2
                clickDispatchSeq = [long]$eval.clickDispatchSeqs[0]
                clickSuccessSeq  = [long]$eval.clickSuccessSeqs[0]
            }
        }
        $tvExpectedRuns += [pscustomobject]@{
            Label                    = $sp.Label
            PluginId                 = $st.PluginId
            InstanceId               = $st.InstanceId
            RunGen                   = $st.RunGen
            TraceId                  = $traceIdByInst[$st.InstanceId]
            CliEvents                = @($trObj.events).Count
            ExpectedClicks           = $sp.Clicks
            RequireRecovery          = $sp.ReqRec
            RequireAwaitingHuman     = $sp.ReqAwait
            ExpectedRecoveryEvidence = $expRecEv
        }
    }
    if ($totalBizClicks -ne 2) { throw "Expected total plugin business clicks=2 (E=1, J=1), got $totalBizClicks" }

    # Strict Incident Archive correlation (G-J verification.generation MUST be 2, 1-to-1 PNG naming, unified recoveryId)
    $gjStart = $starts[2]
    $kStart = $starts[3]
    $incEval = Test-IncidentArchiveContract `
        -AnomaliesDir (Join-Path $fullRunDir 'anomalies') `
        -ExpectedGJInstanceId $gjStart.InstanceId -ExpectedGJRunGen $gjStart.RunGen -ExpectedGJTraceId $traceIdByInst[$gjStart.InstanceId] -ExpectedGJRecoveryId $gjRecoveryId `
        -ExpectedKInstanceId $kStart.InstanceId -ExpectedKRunGen $kStart.RunGen -ExpectedKTraceId $traceIdByInst[$kStart.InstanceId] `
        -ExpectedGJVerificationGen 2
    if (-not $incEval.ok) {
        throw "Incident archive correlation failed: $($incEval.errors -join '; ')"
    }
    Write-Output "OFFLINE_INCIDENTS gjIncident=$($incEval.gjIncidentId) gjRecoveryId=$gjRecoveryId gjVerGen=2 kIncident=$($incEval.kIncidentId) pngDecoded=True pngNaming1To1=True"

    # Cross-check Scenario L TraceViewer JSON against CLI trace results (NO silent skip!)
    $tvPath = Join-Path $fullRunDir 'scenarioL-trace-viewer.json'
    if (-not [System.IO.File]::Exists($tvPath)) {
        if ($AllowLegacyNoTraceViewer) {
            Write-Output 'OFFLINE_TRACEVIEWER_COMPAT mode=legacy_pre_rf01 reason=scenarioL-trace-viewer.json absent in historical pre-RF01 run; CLI Valid parity verified'
        } else {
            throw "Missing required TraceViewer report: $tvPath (use -AllowLegacyNoTraceViewer ONLY for historical pre-RF01 evidence)"
        }
    } else {
        $tv = [System.IO.File]::ReadAllText($tvPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        $tvEval = Test-TraceViewerParity -TvObj $tv -ExpectedRuns $tvExpectedRuns
        if (-not $tvEval.ok) {
            throw "TraceViewer parity check failed: $($tvEval.errors -join '; ')"
        }
        Write-Output "OFFLINE_TRACEVIEWER_PARITY current=$($tv.currentWindowOptionCount) historical=$($tv.historicalFileOptionCount) inspected=4 gjRecoveryOrderVerified=True cliParity=True"
    }

    Write-Output "OFFLINE_SUMMARY zipSha=$actualZipSha host1Exit=$($meta.host1ExitCode) host2Exit=$($meta.host2ExitCode) pluginClicks=$totalBizClicks fixtureUiaActions=$($meta.fixtureUiaActions) incidents=2 traces=$($traceFiles.Count)"
    Write-Output '5-AC-02B OFFLINE VERIFICATION PASS'
} finally {
    if ($tempCliExtract -and [System.IO.Directory]::Exists($tempCliExtract)) {
        Remove-Item -LiteralPath $tempCliExtract -Recurse -Force -ErrorAction SilentlyContinue
    }
}
