param(
    [string]$RunName = '',
    [string]$VerifyTracesFrom = '',
    [string]$VerifyHostLog = '',
    [switch]$RunOfflineSelfTests
)
$ErrorActionPreference = 'Stop'

$repo = 'F:\Cardinal\Rug\Rug'
$liveBaseDir = [System.IO.Path]::Combine($repo, 'artifacts\5d02-evidence\live')
$pubUiDir = [System.IO.Path]::Combine($repo, 'artifacts\5d01-evidence\published\Rug.UI')
$pubUiExe = [System.IO.Path]::Combine($pubUiDir, 'Rug.UI.exe')
$pubCliExe = [System.IO.Path]::Combine($repo, 'artifacts\5d01-evidence\published\Rug.Cli\rug.exe')
$srcPluginDir = [System.IO.Path]::Combine($repo, 'samples\calculator-minimal\plugin')
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

public static class RunDirClaimNative {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateDirectory(string lpPathName, IntPtr lpSecurityAttributes);

    public static int[] RaceCreateDirectory(string path) {
        using (var barrier = new Barrier(2)) {
            Func<int> contender = () => {
                barrier.SignalAndWait();
                if (CreateDirectory(path, IntPtr.Zero)) return 0;
                return Marshal.GetLastWin32Error();
            };
            var t1 = Task.Run(contender);
            var t2 = Task.Run(contender);
            Task.WaitAll(t1, t2);
            return new[] { t1.Result, t2.Result };
        }
    }
}
"@

function Resolve-5D02RunRoot {
    param(
        [string]$BaseDir,
        [string]$RequestedName,
        [switch]$CreateAtomic
    )
    if ([string]::IsNullOrWhiteSpace($RequestedName)) {
        $RequestedName = "run-live-$(Get-Date -Format 'yyyyMMdd-HHmmss')-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
    } else {
        if ($RequestedName -in @('.', '..') -or $RequestedName -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$') {
            throw "Invalid -RunName '$RequestedName': only a single-segment directory name ([A-Za-z0-9][A-Za-z0-9._-]{0,63}) is allowed."
        }
    }
    $fullBase = [System.IO.Path]::GetFullPath($BaseDir).TrimEnd('\', '/')
    $candidate = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($fullBase, $RequestedName))
    $parent = [System.IO.Path]::GetDirectoryName($candidate).TrimEnd('\', '/')
    if (-not [string]::Equals($parent, $fullBase, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Resolved run path escapes live base directory: '$candidate'"
    }
    if ($CreateAtomic) {
        [System.IO.Directory]::CreateDirectory($fullBase) | Out-Null
        if (-not [RunDirClaimNative]::CreateDirectory($candidate, [IntPtr]::Zero)) {
            $win32Err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
            if ($win32Err -eq 183) {
                throw "Target run directory already exists and will not be overwritten: '$candidate'"
            }
            throw "Failed to atomically claim run directory '$candidate' (Win32 error $win32Err)"
        }
    } else {
        if ([System.IO.Directory]::Exists($candidate) -or [System.IO.File]::Exists($candidate)) {
            throw "Target run directory already exists and will not be overwritten: '$candidate'"
        }
    }
    return [pscustomobject]@{
        RunName = $RequestedName
        RunRoot = $candidate
    }
}

function Get-StartedRunIdentitiesFromHostLog {
    param([string[]]$Lines)
    $starts = @()
    foreach ($line in $Lines) {
        if ($line -match 'PluginId = calculator_minimal, InstanceId = ([0-9a-fA-F\-]{36}), RunGeneration = (\d+), .* type=Start result=Success') {
            $starts += [pscustomobject]@{
                InstanceId = $Matches[1].ToLowerInvariant()
                RunGeneration = [int]$Matches[2]
            }
        }
    }
    return $starts
}

function Assert-5D02TraceRecords {
    param(
        [object[]]$Records,
        [string]$V1InstanceId,
        [int]$V1RunGen,
        [string]$V2InstanceId,
        [int]$V2RunGen,
        [int]$HostExitCode
    )
    if ($HostExitCode -ne 0) {
        throw "Host exit code must be 0, got $HostExitCode"
    }
    $g1 = [guid]::Empty
    $g2 = [guid]::Empty
    if (-not [guid]::TryParse($V1InstanceId, [ref]$g1) -or -not [guid]::TryParse($V2InstanceId, [ref]$g2)) {
        throw "Expected valid GUIDs for v1/v2 instanceId, got v1='$V1InstanceId' v2='$V2InstanceId'"
    }
    if ($g1 -eq $g2) {
        throw "v2 instanceId must differ from v1 instanceId ($V1InstanceId)"
    }
    if ($V1RunGen -lt 1 -or $V2RunGen -le $V1RunGen) {
        throw "Expected strictly increasing runGeneration (v1=$V1RunGen, v2=$V2RunGen)"
    }

    $v1Trace = $null
    $v2Trace = $null
    $totalClicks = 0

    foreach ($rec in $Records) {
        if ($rec.InspectExit -ne 0 -or -not $rec.Parsed.ok -or $rec.Parsed.exitCode -ne 0) {
            throw "CLI trace inspect failed for trace=$($rec.TraceId): processExit=$($rec.InspectExit) ok=$($rec.Parsed.ok) jsonExit=$($rec.Parsed.exitCode)"
        }
        if ($rec.Parsed.readStatus -ne 'Valid') {
            throw "Trace $($rec.TraceId) readStatus must be Valid, got '$($rec.Parsed.readStatus)'"
        }
        if ($null -eq $rec.Parsed.page -or $rec.Parsed.page.hasMore -ne $false) {
            throw "Trace $($rec.TraceId) pagination did not complete (hasMore=$($rec.Parsed.page.hasMore))"
        }

        $events = @($rec.Parsed.events)
        $ops = @($events | Where-Object { $_.operation } | Select-Object -ExpandProperty operation -Unique)
        $inputDispatches = @($events | Where-Object { ($_.operation -eq 'Click' -or $_.operation -eq 'ClickObserved') -and $_.kind -eq 'Dispatch' })
        $clickDispatched = $inputDispatches.Count
        $pairedObsClickSuccess = 0
        if ($clickDispatched -eq 1) {
            $disp = $inputDispatches[0]
            $dispOpId = if ($disp.operationId) { [string]$disp.operationId } else { '' }
            $dispGuid = [guid]::Empty
            if ($disp.operation -eq 'ClickObserved' -and [guid]::TryParse($dispOpId, [ref]$dispGuid) -and $dispGuid -ne [guid]::Empty) {
                $dispSeq = if ($null -ne $disp.sequence) { [long]$disp.sequence } else { -1 }
                $pairedObsClickSuccess = @($events | Where-Object {
                    $_.operation -eq 'ClickObserved' -and
                    $_.kind -eq 'CallerReturned' -and
                    [string]::Equals([string]$_.operationId, $dispOpId, [System.StringComparison]::OrdinalIgnoreCase) -and
                    ($null -ne $_.sequence -and [long]$_.sequence -gt $dispSeq) -and
                    $_.validationState -eq 'Present' -and
                    $_.status -eq 'Success'
                }).Count
            }
        }
        $runMeta = if ($rec.Parsed.summary) { $rec.Parsed.summary.run } else { $null }
        $instId = if ($runMeta -and $runMeta.instanceId) { ([string]$runMeta.instanceId).ToLowerInvariant() } else { '' }
        $runGen = if ($runMeta -and $null -ne $runMeta.runGeneration) { [int]$runMeta.runGeneration } else { -1 }
        $isPluginRunTrace = ($ops -contains 'Capture') -or ($ops -contains 'FindImage') -or ($ops -contains 'Click') -or ($ops -contains 'ClickObserved')

        $totalClicks += $clickDispatched

        $parsedInstGuid = [guid]::Empty
        if ($isPluginRunTrace) {
            if (-not [guid]::TryParse($instId, [ref]$parsedInstGuid) -or $runGen -lt 1) {
                throw "Plugin run trace $($rec.TraceId) is missing a valid instanceId/runGeneration (instanceId='$instId', runGeneration=$runGen)"
            }
            if ($instId -eq $V1InstanceId.ToLowerInvariant() -and $runGen -eq $V1RunGen) {
                if ($null -ne $v1Trace) { throw "Duplicate v1 trace found for instanceId=$V1InstanceId runGen=$V1RunGen" }
                $v1Trace = [pscustomobject]@{ TraceId = $rec.TraceId; InstanceId = $instId; RunGen = $runGen; ClickDispatched = $clickDispatched; ObsClickSuccess = $pairedObsClickSuccess; Events = $events.Count }
            } elseif ($instId -eq $V2InstanceId.ToLowerInvariant() -and $runGen -eq $V2RunGen) {
                if ($null -ne $v2Trace) { throw "Duplicate v2 trace found for instanceId=$V2InstanceId runGen=$V2RunGen" }
                $v2Trace = [pscustomobject]@{ TraceId = $rec.TraceId; InstanceId = $instId; RunGen = $runGen; ClickDispatched = $clickDispatched; ObsClickSuccess = $pairedObsClickSuccess; Events = $events.Count }
            } else {
                throw "Plugin run trace $($rec.TraceId) identity (instanceId=$instId, runGen=$runGen) does not match started v1 ($V1InstanceId/$V1RunGen) or v2 ($V2InstanceId/$V2RunGen)"
            }
        } else {
            if ($clickDispatched -ne 0) {
                throw "Non-plugin trace $($rec.TraceId) unexpectedly dispatched $clickDispatched clicks"
            }
        }
    }

    if ($null -eq $v1Trace) {
        throw "Missing Valid trace for v1 instanceId=$V1InstanceId runGen=$V1RunGen"
    }
    if ($null -eq $v2Trace) {
        throw "Missing Valid trace for v2 instanceId=$V2InstanceId runGen=$V2RunGen"
    }
    if ($v1Trace.ClickDispatched -ne 1 -or $v1Trace.ObsClickSuccess -ne 1) {
        throw "v1 trace $($v1Trace.TraceId) must have exactly 1 ClickObserved dispatch paired by operationId with a later Present/Success CallerReturned, got clickDispatched=$($v1Trace.ClickDispatched) obsClickSuccess=$($v1Trace.ObsClickSuccess)"
    }
    if ($v2Trace.ClickDispatched -ne 0 -or $v2Trace.ObsClickSuccess -ne 0) {
        throw "v2 trace $($v2Trace.TraceId) must have 0 inputs, got clickDispatched=$($v2Trace.ClickDispatched) obsClickSuccess=$($v2Trace.ObsClickSuccess)"
    }
    if ($totalClicks -ne 1) {
        throw "Total clicks across all traces must be 1, got $totalClicks"
    }

    return [pscustomobject]@{
        V1 = $v1Trace
        V2 = $v2Trace
        TotalClicks = $totalClicks
    }
}

function Invoke-5D02TraceInspection {
    param(
        [string]$TracesRoot,
        [string]$OutputDir,
        [string]$CliExe,
        [string]$V1InstanceId,
        [int]$V1RunGen,
        [string]$V2InstanceId,
        [int]$V2RunGen,
        [int]$HostExitCode
    )
    $traceFiles = @(Get-ChildItem -Path $TracesRoot -File -Filter 'rugtrace-*.events' -ErrorAction SilentlyContinue | Sort-Object Name)
    Write-Output ("STAGE trace_files count=" + $traceFiles.Count)
    $records = @()
    foreach ($tf in $traceFiles) {
        if ($tf.Name -match '^rugtrace-([0-9a-f]{32})-([0-9a-f]{32})\.events$') {
            $sid = [guid]::Parse($Matches[1]).ToString()
            $tid = [guid]::Parse($Matches[2]).ToString()
            $inspectOut = & $CliExe trace inspect --root $TracesRoot --session $sid --trace $tid --limit 256 --json
            $inspectExit = $LASTEXITCODE
            $outFile = [System.IO.Path]::Combine($OutputDir, "trace-inspect-$tid.json")
            [System.IO.File]::WriteAllText($outFile, ($inspectOut -join "`n") + "`n", $utf8NoBom)
            $parsed = ($inspectOut -join "`n") | ConvertFrom-Json
            $ops = @($parsed.events | Where-Object { $_.operation } | Select-Object -ExpandProperty operation -Unique) -join ','
            $clickCount = @($parsed.events | Where-Object { ($_.operation -eq 'Click' -or $_.operation -eq 'ClickObserved') -and $_.kind -eq 'Dispatch' }).Count
            $obsClickEv = $parsed.events | Where-Object { $_.operation -eq 'ClickObserved' -and $_.kind -eq 'CallerReturned' } | Select-Object -First 1
            $valState = if ($obsClickEv) { "$($obsClickEv.validationState)/$($obsClickEv.status)" } else { 'none' }
            $runMeta = if ($parsed.summary) { $parsed.summary.run } else { $null }
            $instId = if ($runMeta -and $runMeta.instanceId) { [string]$runMeta.instanceId } else { 'none' }
            $runGen = if ($runMeta -and $null -ne $runMeta.runGeneration) { [string]$runMeta.runGeneration } else { 'none' }
            Write-Output ("TRACE_INSPECT session=$sid trace=$tid instanceId=$instId runGen=$runGen exit=$inspectExit readStatus=$($parsed.readStatus) hasMore=$($parsed.page.hasMore) events=$($parsed.page.returned) clickDispatched=$clickCount observedClick=$valState ops=[$ops]")
            $records += [pscustomobject]@{
                SessionId = $sid
                TraceId = $tid
                InspectExit = $inspectExit
                Parsed = $parsed
            }
        }
    }
    $verified = Assert-5D02TraceRecords -Records $records -V1InstanceId $V1InstanceId -V1RunGen $V1RunGen -V2InstanceId $V2InstanceId -V2RunGen $V2RunGen -HostExitCode $HostExitCode
    Write-Output ("SUMMARY totalClicks=$($verified.TotalClicks) v1=($($verified.V1.InstanceId)/gen=$($verified.V1.RunGen)/clicks=$($verified.V1.ClickDispatched)/obs=$($verified.V1.ObsClickSuccess)) v2=($($verified.V2.InstanceId)/gen=$($verified.V2.RunGen)/clicks=$($verified.V2.ClickDispatched)) hostExitCode=$HostExitCode")
}

if ($RunOfflineSelfTests) {
    function Assert-Throws([scriptblock]$Action, [string]$Label, [string]$ExpectedPattern) {
        $threw = $false
        $msg = ''
        try { & $Action | Out-Null } catch { $threw = $true; $msg = $_.Exception.Message }
        if (-not $threw) { throw "Self-test '$Label' expected exception matching '$ExpectedPattern' but succeeded" }
        if ($msg -notmatch $ExpectedPattern) { throw "Self-test '$Label' threw unexpected message: '$msg'" }
        Write-Output "SELFTEST_PASS $Label -> $msg"
    }

    # 1. Existing directory refused (run-live-1 preserved untouched)
    Assert-Throws { Resolve-5D02RunRoot -BaseDir $liveBaseDir -RequestedName 'run-live-1' -CreateAtomic } 'existing_dir_refused' 'already exists'

    # 2. Multi-segment / traversal names refused
    foreach ($badName in @('..\escape', 'a/b', 'a\b', '.', '..')) {
        Assert-Throws { Resolve-5D02RunRoot -BaseDir $liveBaseDir -RequestedName $badName -CreateAtomic } "bad_name_$badName" 'Invalid -RunName'
    }

    # 3. Default generates a fresh unique name
    $auto = Resolve-5D02RunRoot -BaseDir $liveBaseDir -RequestedName ''
    if ($auto.RunName -eq 'run-live-1' -or [System.IO.Directory]::Exists($auto.RunRoot)) {
        throw "Default run name collision: $($auto.RunName)"
    }
    Write-Output "SELFTEST_PASS default_unique_name -> $($auto.RunName)"

    # 4. Concurrent same-name directory claim: exactly 1 of 2 parallel contenders succeeds
    $raceBase = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), 'rug-5d02-race-' + [guid]::NewGuid().ToString('N'))
    [System.IO.Directory]::CreateDirectory($raceBase) | Out-Null
    try {
        for ($round = 1; $round -le 5; $round++) {
            $targetPath = [System.IO.Path]::Combine($raceBase, "same-run-$round")
            $codes = [RunDirClaimNative]::RaceCreateDirectory($targetPath)
            $won = @($codes | Where-Object { $_ -eq 0 }).Count
            $exists = @($codes | Where-Object { $_ -eq 183 }).Count
            if ($won -ne 1 -or $exists -ne 1) {
                throw "Concurrent atomic dir claim round $round expected 1 win + 1 ERROR_ALREADY_EXISTS(183), got codes=$($codes -join ',')"
            }
        }
        Write-Output 'SELFTEST_PASS concurrent_same_name_atomic_claim -> 5/5 rounds strictly 1 winner + 1 ERROR_ALREADY_EXISTS(183)'
    } finally {
        if ([System.IO.Directory]::Exists($raceBase)) { [System.IO.Directory]::Delete($raceBase, $true) }
    }

    # Synthetic trace builder for per-instance verdict negative tests
    $g1 = '6d7a50a1-2c73-4d1b-82e2-75517467abd3'
    $g2 = '798a0028-9cf7-4857-87c1-a70aeb15f199'
    $opA = '79e8575e-8a4b-47d9-aefd-f645b66d8425'
    $opB = '11111111-2222-3333-4444-555555555555'
    function New-SynthRecord(
        [string]$tid, [string]$instId, $runGen, [string]$readStatus, [bool]$hasMore, [int]$cliExit,
        [bool]$hasClick, [bool]$obsPresent,
        [string]$dispatchOp = 'ClickObserved', [string]$dispatchOpId = $opA, [string]$returnOpId = $opA, [int]$returnSeq = 4
    ) {
        $evs = @(
            [pscustomobject]@{ sequence = 1; operation = 'Start'; kind = 'Dispatch'; operationId = '00000000-0000-0000-0000-000000000001'; validationState = $null; status = 'Success' },
            [pscustomobject]@{ sequence = 2; operation = 'Capture'; kind = 'Dispatch'; operationId = '00000000-0000-0000-0000-000000000002'; validationState = $null; status = 'Success' }
        )
        if ($hasClick) {
            $evs += [pscustomobject]@{ sequence = 3; operation = $dispatchOp; kind = 'Dispatch'; operationId = $dispatchOpId; validationState = $null; status = 'Success' }
            $evs += [pscustomobject]@{ sequence = $returnSeq; operation = 'ClickObserved'; kind = 'CallerReturned'; operationId = $returnOpId; validationState = $(if ($obsPresent) { 'Present' } else { 'NotApplicable' }); status = 'Success' }
        }
        return [pscustomobject]@{
            TraceId = $tid
            InspectExit = $cliExit
            Parsed = [pscustomobject]@{
                ok = ($cliExit -eq 0)
                exitCode = $cliExit
                readStatus = $readStatus
                page = [pscustomobject]@{ returned = $evs.Count; hasMore = $hasMore }
                summary = [pscustomobject]@{ run = [pscustomobject]@{ instanceId = $instId; runGeneration = $runGen } }
                events = $evs
            }
        }
    }

    # Positive control
    $pos = Assert-5D02TraceRecords -Records @(
        (New-SynthRecord 't-v1' $g1 1 'Valid' $false 0 $true $true),
        (New-SynthRecord 't-v2' $g2 2 'Valid' $false 0 $false $false)
    ) -V1InstanceId $g1 -V1RunGen 1 -V2InstanceId $g2 -V2RunGen 2 -HostExitCode 0
    Write-Output "SELFTEST_PASS synthetic_positive_control -> totalClicks=$($pos.TotalClicks)"

    # Negative A: v1 trace is Incomplete
    Assert-Throws {
        Assert-5D02TraceRecords -Records @(
            (New-SynthRecord 't-v1' $g1 1 'Incomplete' $false 0 $true $true),
            (New-SynthRecord 't-v2' $g2 2 'Valid' $false 0 $false $false)
        ) -V1InstanceId $g1 -V1RunGen 1 -V2InstanceId $g2 -V2RunGen 2 -HostExitCode 0
    } 'v1_incomplete_rejected' 'readStatus must be Valid'

    # Negative B: only click happened in v2 (v1=0, v2=1)
    Assert-Throws {
        Assert-5D02TraceRecords -Records @(
            (New-SynthRecord 't-v1' $g1 1 'Valid' $false 0 $false $false),
            (New-SynthRecord 't-v2' $g2 2 'Valid' $false 0 $true $true)
        ) -V1InstanceId $g1 -V1RunGen 1 -V2InstanceId $g2 -V2RunGen 2 -HostExitCode 0
    } 'click_on_v2_rejected' 'v1 trace .* must have exactly 1'

    # Negative C: missing instanceId on plugin run trace
    Assert-Throws {
        Assert-5D02TraceRecords -Records @(
            (New-SynthRecord 't-v1' '' 1 'Valid' $false 0 $true $true),
            (New-SynthRecord 't-v2' $g2 2 'Valid' $false 0 $false $false)
        ) -V1InstanceId $g1 -V1RunGen 1 -V2InstanceId $g2 -V2RunGen 2 -HostExitCode 0
    } 'missing_instance_id_rejected' 'missing a valid instanceId'

    # Negative D: pagination incomplete (hasMore=true)
    Assert-Throws {
        Assert-5D02TraceRecords -Records @(
            (New-SynthRecord 't-v1' $g1 1 'Valid' $true 0 $true $true),
            (New-SynthRecord 't-v2' $g2 2 'Valid' $false 0 $false $false)
        ) -V1InstanceId $g1 -V1RunGen 1 -V2InstanceId $g2 -V2RunGen 2 -HostExitCode 0
    } 'truncated_pagination_rejected' 'pagination did not complete'

    # Negative E: CLI non-zero exit
    Assert-Throws {
        Assert-5D02TraceRecords -Records @(
            (New-SynthRecord 't-v1' $g1 1 'Valid' $false 1 $true $true),
            (New-SynthRecord 't-v2' $g2 2 'Valid' $false 0 $false $false)
        ) -V1InstanceId $g1 -V1RunGen 1 -V2InstanceId $g2 -V2RunGen 2 -HostExitCode 0
    } 'cli_nonzero_exit_rejected' 'CLI trace inspect failed'

    # Negative F: v1 click lacks Present/Success observed validation
    Assert-Throws {
        Assert-5D02TraceRecords -Records @(
            (New-SynthRecord 't-v1' $g1 1 'Valid' $false 0 $true $false),
            (New-SynthRecord 't-v2' $g2 2 'Valid' $false 0 $false $false)
        ) -V1InstanceId $g1 -V1RunGen 1 -V2InstanceId $g2 -V2RunGen 2 -HostExitCode 0
    } 'v1_unobserved_click_rejected' 'paired by operationId'

    # Negative G: Dispatch and CallerReturned operationId mismatch
    Assert-Throws {
        Assert-5D02TraceRecords -Records @(
            (New-SynthRecord 't-v1' $g1 1 'Valid' $false 0 $true $true 'ClickObserved' $opA $opB 4),
            (New-SynthRecord 't-v2' $g2 2 'Valid' $false 0 $false $false)
        ) -V1InstanceId $g1 -V1RunGen 1 -V2InstanceId $g2 -V2RunGen 2 -HostExitCode 0
    } 'v1_operation_id_mismatch_rejected' 'paired by operationId'

    # Negative H: Dispatch itself is legacy Click rather than ClickObserved
    Assert-Throws {
        Assert-5D02TraceRecords -Records @(
            (New-SynthRecord 't-v1' $g1 1 'Valid' $false 0 $true $true 'Click' $opA $opA 4),
            (New-SynthRecord 't-v2' $g2 2 'Valid' $false 0 $false $false)
        ) -V1InstanceId $g1 -V1RunGen 1 -V2InstanceId $g2 -V2RunGen 2 -HostExitCode 0
    } 'v1_legacy_click_dispatch_rejected' 'paired by operationId'

    # Negative I: CallerReturned sequence is not after Dispatch sequence
    Assert-Throws {
        Assert-5D02TraceRecords -Records @(
            (New-SynthRecord 't-v1' $g1 1 'Valid' $false 0 $true $true 'ClickObserved' $opA $opA 2),
            (New-SynthRecord 't-v2' $g2 2 'Valid' $false 0 $false $false)
        ) -V1InstanceId $g1 -V1RunGen 1 -V2InstanceId $g2 -V2RunGen 2 -HostExitCode 0
    } 'v1_return_before_dispatch_rejected' 'paired by operationId'

    Write-Output '5D-02 OFFLINE SELFTESTS PASS'
    exit 0
}

$resolvedRun = Resolve-5D02RunRoot -BaseDir $liveBaseDir -RequestedName $RunName -CreateAtomic
$runRoot = $resolvedRun.RunRoot
Write-Output "STAGE run_root name=$($resolvedRun.RunName) path=$runRoot"

if (-not [string]::IsNullOrWhiteSpace($VerifyTracesFrom)) {
    if ([string]::IsNullOrWhiteSpace($VerifyHostLog) -or -not [System.IO.File]::Exists($VerifyHostLog)) {
        throw "VerifyHostLog is required and must exist when -VerifyTracesFrom is specified."
    }
    $hostLines = [System.IO.File]::ReadAllLines($VerifyHostLog, [System.Text.Encoding]::UTF8)
    $starts = Get-StartedRunIdentitiesFromHostLog -Lines $hostLines
    if ($starts.Count -lt 2) {
        throw "Expected at least 2 calculator_minimal Start result=Success entries in $VerifyHostLog, found $($starts.Count)"
    }
    $v1 = $starts[0]
    $v2 = $starts[1]
    Write-Output "STAGE offline_identities v1=$($v1.InstanceId)/gen=$($v1.RunGeneration) v2=$($v2.InstanceId)/gen=$($v2.RunGeneration)"
    Invoke-5D02TraceInspection -TracesRoot $VerifyTracesFrom -OutputDir $runRoot -CliExe $pubCliExe `
        -V1InstanceId $v1.InstanceId -V1RunGen $v1.RunGeneration -V2InstanceId $v2.InstanceId -V2RunGen $v2.RunGeneration -HostExitCode 0
    Write-Output '5D-02 OFFLINE TRACE VERIFICATION PASS'
    exit 0
}

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class CalcHotReloadNative {
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int L, T, R, B; }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

    public static void MoveSoftware(int x, int y) { SetCursorPos(x, y); }
    public static void MouseDownSoftware() { mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); }
    public static void MouseUpSoftware() { mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); }

    public static IntPtr FindCalculatorWindow() {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, lParam) => {
            if (!IsWindowVisible(hwnd)) return true;
            var cls = new System.Text.StringBuilder(128);
            GetClassName(hwnd, cls, cls.Capacity);
            if (cls.ToString() != "ApplicationFrameWindow") return true;
            var title = new System.Text.StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            string t = title.ToString();
            if (t.IndexOf("Calculator", StringComparison.OrdinalIgnoreCase) >= 0 || t.Contains("计算器")) {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@

$null = [CalcHotReloadNative]::SetThreadDpiAwarenessContext([IntPtr](-4))

$pluginsRoot = [System.IO.Path]::Combine($runRoot, 'plugins')
$pluginDir = [System.IO.Path]::Combine($pluginsRoot, 'calculator_minimal')
$tracesRoot = [System.IO.Path]::Combine($runRoot, 'traces')
$recordsRoot = [System.IO.Path]::Combine($runRoot, 'records')
$anomaliesRoot = [System.IO.Path]::Combine($runRoot, 'anomalies')
$appdataRoot = [System.IO.Path]::Combine($runRoot, 'appdata')
$framesDir = [System.IO.Path]::Combine($runRoot, 'frames')

foreach ($d in @($pluginDir, $tracesRoot, $recordsRoot, $anomaliesRoot, $appdataRoot, $framesDir)) {
    [System.IO.Directory]::CreateDirectory($d) | Out-Null
}
foreach ($f in (Get-ChildItem -Path $srcPluginDir -File)) {
    [System.IO.File]::Copy($f.FullName, [System.IO.Path]::Combine($pluginDir, $f.Name), $true)
}

function Invoke-CliValidate([string]$outName) {
    $outPath = [System.IO.Path]::Combine($runRoot, $outName)
    $raw = & $pubCliExe plugin validate $pluginDir --json
    $code = $LASTEXITCODE
    $text = ($raw -join "`n") + "`n"
    [System.IO.File]::WriteAllText($outPath, $text, $utf8NoBom)
    $obj = $text | ConvertFrom-Json
    return [pscustomobject]@{ ExitCode = $code; Obj = $obj; Path = $outPath }
}

function Save-WindowScreenshot([IntPtr]$Hwnd, [string]$OutPath) {
    $rect = New-Object CalcHotReloadNative+RECT
    $null = [CalcHotReloadNative]::GetWindowRect($Hwnd, [ref]$rect)
    $w = [Math]::Max(1, $rect.R - $rect.L)
    $h = [Math]::Max(1, $rect.B - $rect.T)
    $bmp = [System.Drawing.Bitmap]::new($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try { $g.CopyFromScreen($rect.L, $rect.T, 0, 0, [System.Drawing.Size]::new($w, $h)) } finally { $g.Dispose() }
        $bmp.Save($OutPath, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally { $bmp.Dispose() }
}

function Get-CalcDisplayUia([IntPtr]$Hwnd) {
    $el = [System.Windows.Automation.AutomationElement]::FromHandle($Hwnd)
    $res = $el.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'CalculatorResults'))
    if ($null -eq $res) { return '<missing>' }
    return $res.Current.Name
}

# Validate initial v1 plugin
$valV1 = Invoke-CliValidate 'validate-v1-initial.json'
if ($valV1.ExitCode -ne 0 -or -not $valV1.Obj.ok) {
    throw "Initial plugin validate failed: exit=$($valV1.ExitCode)"
}
Write-Output ("VALIDATE_V1 exit=$($valV1.ExitCode) ok=$($valV1.Obj.ok) contentVersion=$($valV1.Obj.plugin.contentVersion) runtimeVersion=$($valV1.Obj.plugin.runtimeVersion)")

# Launch or locate Calculator and reset to 0
$calcHwnd = [CalcHotReloadNative]::FindCalculatorWindow()
if ($calcHwnd -eq [IntPtr]::Zero) {
    Start-Process 'calc.exe' | Out-Null
    $swCalc = [Diagnostics.Stopwatch]::StartNew()
    while ($swCalc.Elapsed.TotalSeconds -lt 15 -and $calcHwnd -eq [IntPtr]::Zero) {
        Start-Sleep -Milliseconds 150
        $calcHwnd = [CalcHotReloadNative]::FindCalculatorWindow()
    }
}
if ($calcHwnd -eq [IntPtr]::Zero) { throw 'Could not find Calculator window' }

$null = [CalcHotReloadNative]::SetWindowPos($calcHwnd, [IntPtr]::Zero, 100, 120, 484, 753, 0x0040)
$null = [CalcHotReloadNative]::SetForegroundWindow($calcHwnd)
Start-Sleep -Milliseconds 300

$calcEl = [System.Windows.Automation.AutomationElement]::FromHandle($calcHwnd)
$clearBtn = $calcEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
    [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'clearButton'))
if ($null -ne $clearBtn) {
    $clearBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 250
}
$calcInitUia = Get-CalcDisplayUia $calcHwnd
if ($calcInitUia -notmatch '0$') { throw "Calculator initial display is not 0: '$calcInitUia'" }

$calcPkg = Get-AppxPackage -Name 'Microsoft.WindowsCalculator' | Select-Object -First 1
$calcVer = if ($calcPkg) { $calcPkg.Version.ToString() } else { 'unknown' }
$uiVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($pubUiExe).FileVersion
$cliVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($pubCliExe).FileVersion
$calcDpi = [CalcHotReloadNative]::GetDpiForWindow($calcHwnd)
$screenW = [CalcHotReloadNative]::GetSystemMetrics(0)
$screenH = [CalcHotReloadNative]::GetSystemMetrics(1)
Write-Output "ENV calcVersion=$calcVer uiVersion=$uiVer cliVersion=$cliVer calcHwnd=$calcHwnd calcDpi=$calcDpi screen=${screenW}x${screenH} calcInitUia='$calcInitUia'"
Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '01-initial-0.png'))

# Launch official Release x64 WinUI host in isolated roots
$hostOutPath = [System.IO.Path]::Combine($runRoot, 'host.log')
$hostErrPath = [System.IO.Path]::Combine($runRoot, 'host.err.log')
$env:RUG_PLUGINS_ROOT = $pluginsRoot
$env:RUG_TRACE_ROOT = $tracesRoot
$env:RUG_CHECKPOINT_ROOT = $recordsRoot
$env:RUG_ANOMALY_ROOT = $anomaliesRoot
$env:LocalSettingsOptions__ApplicationDataFolder = $appdataRoot
$env:RUG_EXACT_BOUND_CAPTURE = '1'
${env:Logging__LogLevel__Rug.UI.Core.Services.LuaRuntime} = 'Information'

$hostProc = Start-Process -FilePath $pubUiExe -WorkingDirectory $pubUiDir -RedirectStandardOutput $hostOutPath -RedirectStandardError $hostErrPath -PassThru

function Get-MainUiWindow([int]$procId) {
    $cond = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $procId),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ClassNameProperty, 'WinUIDesktopWin32WindowClass')
    )
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 20) {
        $w = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
        if ($null -ne $w) { return $w }
        Start-Sleep -Milliseconds 50
    }
    throw "Unable to locate Rug.UI WinUIDesktopWin32WindowClass for PID $procId"
}

function Find-UiByName([int]$procId, [string]$name) {
    $roots = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $procId))
    foreach ($root in $roots) {
        $found = $root.FindFirst([System.Windows.Automation.TreeScope]::Subtree,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $name))
        if ($null -ne $found) { return $found }
    }
    return $null
}

function Find-UiByAutoId([int]$procId, [string]$autoId) {
    $roots = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $procId))
    foreach ($root in $roots) {
        $found = $root.FindFirst([System.Windows.Automation.TreeScope]::Subtree,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $autoId))
        if ($null -ne $found) { return $found }
    }
    return $null
}

function Await-UiByName([int]$procId, [string]$name, [double]$timeoutSec = 15) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        $e = Find-UiByName $procId $name
        if ($null -ne $e) { return $e }
        Start-Sleep -Milliseconds 50
    }
    throw "Timed out waiting for UI element by Name: $name"
}

function Invoke-Ui($el, [string]$label) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not $el.Current.IsEnabled -and $sw.Elapsed.TotalSeconds -lt 8) { Start-Sleep -Milliseconds 30 }
    if (-not $el.Current.IsEnabled) { throw "UI element remained disabled: $label" }
    $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Read-SharedLines([string]$path) {
    if (-not [System.IO.File]::Exists($path)) { return @() }
    $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    try {
        $sr = [System.IO.StreamReader]::new($fs, [System.Text.Encoding]::UTF8)
        try {
            $text = $sr.ReadToEnd()
            if ([string]::IsNullOrEmpty($text)) { return @() }
            return $text -split "`r?`n"
        } finally { $sr.Dispose() }
    } finally { $fs.Dispose() }
}

function Await-HostLog([string]$pattern, [int]$skipCount, [double]$timeoutSec = 25) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        $arr = Read-SharedLines $hostOutPath
        for ($i = $skipCount; $i -lt $arr.Length; $i++) {
            if ($arr[$i] -match $pattern) { return $arr[$i] }
        }
        Start-Sleep -Milliseconds 80
    }
    throw "Timed out waiting for host log matching '$pattern'"
}

$originalLuaText = [System.IO.File]::ReadAllText([System.IO.Path]::Combine($pluginDir, 'main.lua'), [System.Text.Encoding]::UTF8)
$hostExitCode = -1
$mainHwnd = [IntPtr]::Zero
$v1InstanceId = ''
$v1RunGen = 0
$v2InstanceId = ''
$v2RunGen = 0

try {
    $mainEl = Get-MainUiWindow $hostProc.Id
    $mainHwnd = [IntPtr]$mainEl.Current.NativeWindowHandle
    Start-Sleep -Milliseconds 300
    Write-Output "STAGE main_window hwnd=$mainHwnd"

    $null = Await-UiByName $hostProc.Id '监控中 · Windows Calculator minimal loop' 20
    Write-Output 'STAGE plugin_ready'

    # Bind Calculator via DevTools crosshair
    (Await-UiByName $hostProc.Id '开发工具').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $crosshair = Await-UiByName $hostProc.Id 'Window crosshair'
    $null = [CalcHotReloadNative]::SetForegroundWindow($mainHwnd)
    $scrollPat = $null
    if ($crosshair.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$scrollPat)) {
        $scrollPat.ScrollIntoView()
    }
    $chRect = $crosshair.Current.BoundingRectangle
    $swRect = [Diagnostics.Stopwatch]::StartNew()
    while (([double]::IsNaN($chRect.X) -or [double]::IsInfinity($chRect.X) -or $chRect.Width -le 0 -or $chRect.Height -le 0) -and $swRect.Elapsed.TotalSeconds -lt 8) {
        Start-Sleep -Milliseconds 60
        $crosshair = Await-UiByName $hostProc.Id 'Window crosshair'
        $chRect = $crosshair.Current.BoundingRectangle
    }
    if ([double]::IsNaN($chRect.X) -or [double]::IsInfinity($chRect.X) -or $chRect.Width -le 0 -or $chRect.Height -le 0) {
        throw "Window crosshair BoundingRectangle remained invalid: $chRect"
    }
    Start-Sleep -Milliseconds 150
    [CalcHotReloadNative]::MoveSoftware([int]($chRect.X + $chRect.Width / 2), [int]($chRect.Y + $chRect.Height / 2))
    [CalcHotReloadNative]::MouseDownSoftware()
    Start-Sleep -Milliseconds 120
    $cRect = New-Object CalcHotReloadNative+RECT
    $null = [CalcHotReloadNative]::GetWindowRect($calcHwnd, [ref]$cRect)
    [CalcHotReloadNative]::MoveSoftware($cRect.L + 120, $cRect.T + 140)
    Start-Sleep -Milliseconds 120
    [CalcHotReloadNative]::MouseUpSoftware()
    $null = Await-UiByName $hostProc.Id '已绑定，见上方窗口信息卡片' 15
    Write-Output "STAGE target_bound hwnd=0x$($calcHwnd.ToString('X'))"

    # Baseline: start original instance -> 0 -> 7 and KEEP RUNNING
    (Await-UiByName $hostProc.Id 'Windows Calculator minimal loop').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $baseLogStart = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Start bound task') 'Start bound task (v1 baseline)'
    Invoke-Ui (Await-UiByName $hostProc.Id 'Allow permissions') 'Allow permissions (v1 baseline)'
    Write-Output 'STAGE baseline_started'

    $baseDone = Await-HostLog '\[calculator-minimal\] (CONFIRMED|UNCONFIRMED|REJECT|INPUT_RESULT status=rejected)' $baseLogStart 25
    Write-Output "STAGE baseline_result line=$baseDone"
    if ($baseDone -notmatch 'CONFIRMED display=7') { throw "Baseline did not confirm 0->7: $baseDone" }
    Start-Sleep -Milliseconds 300
    Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '02-baseline-calc-7.png'))
    $calcBaseUia = Get-CalcDisplayUia $calcHwnd
    if ($calcBaseUia -notmatch '7$') { throw "Baseline Calculator UIA expected 7, got '$calcBaseUia'" }

    $v1Starts = Get-StartedRunIdentitiesFromHostLog -Lines (Read-SharedLines $hostOutPath)
    if ($v1Starts.Count -lt 1) { throw 'Could not extract v1 Start identity from host log' }
    $v1InstanceId = $v1Starts[0].InstanceId
    $v1RunGen = $v1Starts[0].RunGeneration
    $v1Lifecycle = (Find-UiByAutoId $hostProc.Id 'LifecycleStatus').Current.Name
    Write-Output "STAGE baseline_running v1InstanceId=$v1InstanceId v1RunGen=$v1RunGen lifecycle='$v1Lifecycle' calcUia='$calcBaseUia'"

    $null = [CalcHotReloadNative]::SetForegroundWindow($mainHwnd)
    Start-Sleep -Milliseconds 200

    # Scenario 1: Modify ONLY ui.json
    $s1LogStart = @(Read-SharedLines $hostOutPath).Count
    $uiV2Title = 'Windows Calculator minimal loop [UI-v2-5D02]'
    $uiV2Json = '{"type":"Page","id":"calculator_minimal","children":[{"type":"InfoBanner","id":"contract","title":"Windows Calculator minimal loop [UI-v2-5D02]","message":"UI-only hot reload verified for 5D-02 while original instance stays running."}]}'
    [System.IO.File]::WriteAllText([System.IO.Path]::Combine($pluginDir, 'ui.json'), $uiV2Json, $utf8NoBom)
    $valUiV2 = Invoke-CliValidate 'validate-s1-ui-v2.json'
    Write-Output "SCENARIO1_VALIDATE exit=$($valUiV2.ExitCode) ok=$($valUiV2.Obj.ok) contentVersion=$($valUiV2.Obj.plugin.contentVersion) runtimeVersion=$($valUiV2.Obj.plugin.runtimeVersion)"
    if ($valUiV2.ExitCode -ne 0 -or $valUiV2.Obj.plugin.runtimeVersion -ne $valV1.Obj.plugin.runtimeVersion -or $valUiV2.Obj.plugin.contentVersion -eq $valV1.Obj.plugin.contentVersion) {
        throw 'Scenario 1 expected contentVersion changed and runtimeVersion unchanged'
    }
    $null = Await-UiByName $hostProc.Id $uiV2Title 10
    Start-Sleep -Milliseconds 300
    $s1Lifecycle = (Find-UiByAutoId $hostProc.Id 'LifecycleStatus').Current.Name
    $s1StopBtn = Await-UiByName $hostProc.Id 'Stop instance' 5
    $s1CalcUia = Get-CalcDisplayUia $calcHwnd
    $s1NewLines = (Read-SharedLines $hostOutPath)[$s1LogStart..999999] | Where-Object { $_ }
    $s1Stopped = @($s1NewLines | Where-Object { $_ -match '\[calculator-minimal\] stopped' }).Count
    $s1Clicks = @($s1NewLines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '03-s1-host-ui-only.png'))
    if (-not $s1StopBtn.Current.IsEnabled -or $s1Stopped -gt 0 -or $s1Clicks -gt 0 -or $s1CalcUia -notmatch '7$') {
        throw "Scenario 1 invariant failed: stopEnabled=$($s1StopBtn.Current.IsEnabled) stopped=$s1Stopped clicks=$s1Clicks calc='$s1CalcUia'"
    }
    Write-Output "STAGE scenario1_ui_only_pass title='$uiV2Title' lifecycle='$s1Lifecycle' calcUia='$s1CalcUia' newClicks=$s1Clicks"

    # Scenario 2: Save syntax-broken main.lua
    $s2LogStart = @(Read-SharedLines $hostOutPath).Count
    $brokenLua = $originalLuaText + "`n-- 5D-02 intentional syntax error`nfunction broken_syntax_5d02( end`n"
    [System.IO.File]::WriteAllText([System.IO.Path]::Combine($pluginDir, 'main.lua'), $brokenLua, $utf8NoBom)
    $valBroken = Invoke-CliValidate 'validate-s2-syntax-error.json'
    $diagCount = @($valBroken.Obj.diagnostics).Count
    $firstDiag = if ($diagCount -gt 0) { "$($valBroken.Obj.diagnostics[0].code):$($valBroken.Obj.diagnostics[0].message)" } else { 'none' }
    Write-Output "SCENARIO2_VALIDATE exit=$($valBroken.ExitCode) ok=$($valBroken.Obj.ok) diagnostics=$diagCount first='$firstDiag'"
    if ($valBroken.ExitCode -eq 0 -or $valBroken.Obj.ok -or $diagCount -eq 0) {
        throw "Scenario 2 expected CLI validate failure with diagnostics"
    }
    $null = Await-UiByName $hostProc.Id '热重载失败' 10
    Start-Sleep -Milliseconds 300
    $s2OldUi = Find-UiByName $hostProc.Id $uiV2Title
    $s2StopBtn = Await-UiByName $hostProc.Id 'Stop instance' 5
    $s2CalcUia = Get-CalcDisplayUia $calcHwnd
    $s2NewLines = (Read-SharedLines $hostOutPath)[$s2LogStart..999999] | Where-Object { $_ }
    $s2Stopped = @($s2NewLines | Where-Object { $_ -match '\[calculator-minimal\] stopped' }).Count
    $s2Clicks = @($s2NewLines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '04-s2-host-syntax-error.png'))
    if ($null -eq $s2OldUi -or -not $s2StopBtn.Current.IsEnabled -or $s2Stopped -gt 0 -or $s2Clicks -gt 0 -or $s2CalcUia -notmatch '7$') {
        throw "Scenario 2 invariant failed: oldUi=$($null -ne $s2OldUi) stopEnabled=$($s2StopBtn.Current.IsEnabled) stopped=$s2Stopped clicks=$s2Clicks calc='$s2CalcUia'"
    }
    Write-Output "STAGE scenario2_syntax_error_pass banner='热重载失败' oldUiPreserved=true calcUia='$s2CalcUia' newClicks=$s2Clicks"

    # Scenario 3: Fix Lua and save distinguishable v2
    $s3LogStart = @(Read-SharedLines $hostOutPath).Count
    $v2Lua = $originalLuaText.Replace(
        "function on_init()`n",
        "function on_init()`n  rug.log('[calculator-minimal] ON_INIT_MARKER version=v2-5d02')`n"
    )
    if ($v2Lua -eq $originalLuaText) {
        $v2Lua = $originalLuaText.Replace(
            "function on_init()`r`n",
            "function on_init()`r`n  rug.log('[calculator-minimal] ON_INIT_MARKER version=v2-5d02')`r`n"
        )
    }
    if ($v2Lua -notmatch 'ON_INIT_MARKER version=v2-5d02') { throw 'Failed to inject v2 ON_INIT_MARKER into main.lua' }
    [System.IO.File]::WriteAllText([System.IO.Path]::Combine($pluginDir, 'main.lua'), $v2Lua, $utf8NoBom)
    $valV2Pending = Invoke-CliValidate 'validate-s3-v2-pending.json'
    Write-Output "SCENARIO3_VALIDATE exit=$($valV2Pending.ExitCode) ok=$($valV2Pending.Obj.ok) contentVersion=$($valV2Pending.Obj.plugin.contentVersion) runtimeVersion=$($valV2Pending.Obj.plugin.runtimeVersion)"
    if ($valV2Pending.ExitCode -ne 0 -or -not $valV2Pending.Obj.ok -or $valV2Pending.Obj.plugin.runtimeVersion -eq $valV1.Obj.plugin.runtimeVersion) {
        throw 'Scenario 3 expected valid v2 with new runtimeVersion'
    }
    $null = Await-UiByName $hostProc.Id '更新待应用' 10
    Start-Sleep -Milliseconds 600
    $s3StopBtn = Await-UiByName $hostProc.Id 'Stop instance' 5
    $s3CalcUia = Get-CalcDisplayUia $calcHwnd
    $s3AllLines = Read-SharedLines $hostOutPath
    $s3V2MarkerCount = @($s3AllLines | Where-Object { $_ -match 'ON_INIT_MARKER version=v2-5d02' }).Count
    $s3NewLines = $s3AllLines[$s3LogStart..999999] | Where-Object { $_ }
    $s3Stopped = @($s3NewLines | Where-Object { $_ -match '\[calculator-minimal\] stopped' }).Count
    $s3Clicks = @($s3NewLines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '05-s3-host-runtime-pending.png'))
    if (-not $s3StopBtn.Current.IsEnabled -or $s3Stopped -gt 0 -or $s3V2MarkerCount -gt 0 -or $s3Clicks -gt 0 -or $s3CalcUia -notmatch '7$') {
        throw "Scenario 3 invariant failed: stopEnabled=$($s3StopBtn.Current.IsEnabled) stopped=$s3Stopped v2Markers=$s3V2MarkerCount clicks=$s3Clicks calc='$s3CalcUia'"
    }
    Write-Output "STAGE scenario3_runtime_pending_pass banner='更新待应用' v2MarkerPresent=false calcUia='$s3CalcUia' newClicks=$s3Clicks"

    # Scenario 4: Explicit Stop -> save valid candidate again -> RuntimeApplied -> manual Start
    $s4StopStart = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Stop instance') 'Stop instance (v1)'
    $null = Await-UiByName $hostProc.Id '无运行实例' 15
    $null = Await-HostLog '\[calculator-minimal\] stopped' $s4StopStart 10
    Write-Output 'STAGE scenario4_v1_stopped'

    $v2ApplyLua = $v2Lua + "`n-- 5D-02 apply trigger after v1 stopped`n"
    [System.IO.File]::WriteAllText([System.IO.Path]::Combine($pluginDir, 'main.lua'), $v2ApplyLua, $utf8NoBom)
    $valV2Applied = Invoke-CliValidate 'validate-s4-v2-applied.json'
    Write-Output "SCENARIO4_VALIDATE exit=$($valV2Applied.ExitCode) ok=$($valV2Applied.Obj.ok) contentVersion=$($valV2Applied.Obj.plugin.contentVersion) runtimeVersion=$($valV2Applied.Obj.plugin.runtimeVersion)"
    if ($valV2Applied.ExitCode -ne 0 -or -not $valV2Applied.Obj.ok) { throw 'Scenario 4 v2 validate failed' }
    $null = Await-UiByName $hostProc.Id '自动更新完成' 10
    Start-Sleep -Milliseconds 300
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '06-s4-host-runtime-applied.png'))
    Write-Output "STAGE scenario4_v2_applied banner='自动更新完成'"

    $s4StartLog = @(Read-SharedLines $hostOutPath).Count
    Invoke-Ui (Await-UiByName $hostProc.Id 'Start bound task') 'Start bound task (v2)'
    Start-Sleep -Milliseconds 350
    $allowV2 = Find-UiByName $hostProc.Id 'Allow permissions'
    if ($null -ne $allowV2) { Invoke-Ui $allowV2 'Allow permissions (v2)' }

    $v2MarkerLine = Await-HostLog '\[calculator-minimal\] ON_INIT_MARKER version=v2-5d02' $s4StartLog 15
    $v2RejectLine = Await-HostLog '\[calculator-minimal\] REJECT reason=unexpected_initial_display' $s4StartLog 15
    Start-Sleep -Milliseconds 300
    $s4CalcUia = Get-CalcDisplayUia $calcHwnd
    Save-WindowScreenshot -Hwnd $calcHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '07-s4-calc-after-v2.png'))
    Save-WindowScreenshot -Hwnd $mainHwnd -OutPath ([System.IO.Path]::Combine($framesDir, '07-s4-host-after-v2.png'))

    $allStarts = Get-StartedRunIdentitiesFromHostLog -Lines (Read-SharedLines $hostOutPath)
    if ($allStarts.Count -lt 2) { throw 'Could not extract v2 Start identity from host log' }
    $v2InstanceId = $allStarts[1].InstanceId
    $v2RunGen = $allStarts[1].RunGeneration

    $s4NewLines = (Read-SharedLines $hostOutPath)[$s4StartLog..999999] | Where-Object { $_ }
    $s4Clicks = @($s4NewLines | Where-Object { $_ -match 'type=ClickObserved' }).Count
    if ($s4Clicks -gt 0 -or $s4CalcUia -notmatch '7$') {
        throw "Scenario 4 invariant failed: clicks=$s4Clicks calc='$s4CalcUia'"
    }
    Write-Output "STAGE scenario4_v2_started v2InstanceId=$v2InstanceId v2RunGen=$v2RunGen marker='$v2MarkerLine' reject='$v2RejectLine' calcUia='$s4CalcUia' newClicks=$s4Clicks"

    Invoke-Ui (Await-UiByName $hostProc.Id 'Stop instance') 'Stop instance (v2)'
    $null = Await-UiByName $hostProc.Id '无运行实例' 15
    Write-Output 'STAGE scenario4_v2_stopped'
} finally {
    if (-not $hostProc.HasExited) {
        if ($null -ne $mainHwnd -and $mainHwnd -ne [IntPtr]::Zero) {
            [CalcHotReloadNative]::PostMessage($mainHwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
        } else {
            $hostProc.CloseMainWindow() | Out-Null
        }
        if (-not $hostProc.WaitForExit(15000)) {
            try { $hostProc.Kill($true) } catch {}
            $hostProc.WaitForExit(5000) | Out-Null
        }
    }
    $hostExitCode = $hostProc.ExitCode
    $hostProc.Dispose()
    Write-Output "STAGE host_exit code=$hostExitCode"
}

Invoke-5D02TraceInspection -TracesRoot $tracesRoot -OutputDir $runRoot -CliExe $pubCliExe `
    -V1InstanceId $v1InstanceId -V1RunGen $v1RunGen -V2InstanceId $v2InstanceId -V2RunGen $v2RunGen -HostExitCode $hostExitCode
Write-Output '5D-02 LIVE ACCEPTANCE PASS'
