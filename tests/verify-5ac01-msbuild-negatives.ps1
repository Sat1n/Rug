[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Platform = 'x64',
    [string]$RunName = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class Rug5Ac01NegNative {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);
}
"@

$repoRoot = Split-Path -Parent $PSScriptRoot
$evidenceParent = Join-Path $repoRoot 'artifacts\5ac01-evidence\review-fix-01\runs'
[System.IO.Directory]::CreateDirectory($evidenceParent) | Out-Null

if ([string]::IsNullOrWhiteSpace($RunName)) {
    $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
    $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 6)
    $RunName = "rf01-$($Configuration.ToLowerInvariant())-$stamp-$suffix"
} else {
    if ($RunName -match '[\\/:\*\?"<>\|]' -or $RunName -eq '.' -or $RunName -eq '..') {
        throw "RunName must be a single safe directory name: '$RunName'"
    }
}
$runRoot = Join-Path $evidenceParent $RunName
if (-not [Rug5Ac01NegNative]::CreateDirectoryW($runRoot, [IntPtr]::Zero)) {
    $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
    throw "Failed to atomically create run directory '$runRoot' (Win32 error=$err)."
}

Write-Output "STAGE rf01_run_root config=$Configuration platform=$Platform path=$runRoot"

function Save-Log([string]$RelName, [string]$Text) {
    $dest = Join-Path $runRoot $RelName
    [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($dest)) | Out-Null
    [System.IO.File]::WriteAllText($dest, $Text, $utf8NoBom)
    return $dest
}

function Get-Sha256([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Get-ScrubbedPath {
    $repoNorm = $repoRoot.TrimEnd('\')
    $parts = @($env:PATH -split ';' | Where-Object {
        -not [string]::IsNullOrWhiteSpace($_) -and
        $_ -notmatch '(?i)vcpkg' -and
        $_ -notmatch '(?i)opencv' -and
        $_ -notmatch '(?i)onnxruntime' -and
        $_.TrimEnd('\') -notlike "$repoNorm*"
    })
    return ($parts -join ';')
}

function Invoke-Proc {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = $repoRoot,
        [switch]$ScrubPath
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new($FilePath)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.WorkingDirectory = $WorkingDirectory
    foreach ($a in $Arguments) { [void]$psi.ArgumentList.Add($a) }
    $psi.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    if ($ScrubPath) {
        $psi.Environment['PATH'] = Get-ScrubbedPath
        $psi.Environment.Remove('VCPKG_ROOT') | Out-Null
    }
    $proc = [System.Diagnostics.Process]::Start($psi)
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    $proc.WaitForExit()
    $stdout = $outTask.GetAwaiter().GetResult()
    $stderr = $errTask.GetAwaiter().GetResult()
    return [pscustomobject]@{
        ExitCode = $proc.ExitCode
        StdOut   = $stdout
        StdErr   = $stderr
        Combined = ($stdout + $(if ($stderr) { "`n[STDERR]`n" + $stderr } else { '' }))
    }
}

$oppConfig = if ($Configuration -eq 'Debug') { 'Release' } else { 'Debug' }
$curNativeDir = Join-Path $repoRoot "x64\$Configuration"
$oppNativeDir = Join-Path $repoRoot "x64\$oppConfig"
$cliProj = Join-Path $repoRoot 'Rug.Cli\Rug.Cli.csproj'
$uiProj = Join-Path $repoRoot 'Rug.UI\Rug.UI.csproj'
$samplePng = Join-Path $repoRoot 'samples\calculator-recovery\plugin\display_0.png'

$expectedDlls = if ($Configuration -eq 'Debug') {
    @('Rug.Core.dll', 'opencv_world4d.dll', 'yaml-cppd.dll', 'libpng16d.dll', 'zd.dll', 'jpeg62.dll')
} else {
    @('Rug.Core.dll', 'opencv_world4.dll', 'yaml-cpp.dll', 'libpng16.dll', 'z.dll', 'jpeg62.dll')
}
$oppOpenCv = if ($Configuration -eq 'Debug') { 'opencv_world4.dll' } else { 'opencv_world4d.dll' }
$curOpenCv = if ($Configuration -eq 'Debug') { 'opencv_world4d.dll' } else { 'opencv_world4.dll' }
$curZlib = if ($Configuration -eq 'Debug') { 'zd.dll' } else { 'z.dll' }

foreach ($d in @($curNativeDir, $oppNativeDir)) {
    if (-not [System.IO.File]::Exists((Join-Path $d 'Rug.Core.dll'))) {
        throw "Both Debug and Release Rug.Core native outputs must exist before running A-I regressions. Missing: $d\Rug.Core.dll"
    }
}

$results = [System.Collections.Generic.List[object]]::new()
function Record-Case([string]$Id, [bool]$Passed, [int]$ExitCode, [string]$LogPath, [string]$Detail = '') {
    $results.Add([ordered]@{
        caseId   = $Id
        passed   = $Passed
        exitCode = $ExitCode
        logFile  = $LogPath
        detail   = $Detail
    })
    $tag = if ($Passed) { 'PASS' } else { 'FAIL' }
    Write-Output "RF01 [$tag] $Id exit=$ExitCode $Detail"
    if (-not $Passed) { throw "Review Fix 01 case failed: $Id ($Detail)" }
}

function New-FakeNativeDir([string]$CaseName, [string[]]$ManifestLines) {
    $dir = Join-Path $runRoot "fake-native\$CaseName"
    [System.IO.Directory]::CreateDirectory($dir) | Out-Null
    foreach ($dll in $expectedDlls) {
        Copy-Item -LiteralPath (Join-Path $curNativeDir $dll) -Destination (Join-Path $dir $dll) -Force
    }
    Copy-Item -LiteralPath (Join-Path $oppNativeDir $oppOpenCv) -Destination (Join-Path $dir $oppOpenCv) -Force
    [System.IO.File]::WriteAllText((Join-Path $dir 'Rug.Core.runtime-deps.txt'), ($ManifestLines -join "`n") + "`n", $utf8NoBom)
    return $dir
}

function Verify-PublishedCliDir([string]$PubDir, [string]$Label) {
    foreach ($dll in $expectedDlls) {
        $srcHash = Get-Sha256 (Join-Path $curNativeDir $dll)
        $dstPath = Join-Path $PubDir $dll
        if (-not [System.IO.File]::Exists($dstPath)) { throw "$Label missing $dll" }
        $dstHash = Get-Sha256 $dstPath
        if ($srcHash -ne $dstHash) { throw "$Label SHA-256 mismatch for $dll (src=$srcHash dst=$dstHash)" }
    }
    foreach ($bad in @($oppOpenCv, 'Rug.NativeKeyboardHook.dll', 'Rug.NativeRawReceiver.dll', 'spng.dll', 'turbojpeg.dll')) {
        if ([System.IO.File]::Exists((Join-Path $PubDir $bad))) { throw "$Label still contains disallowed DLL: $bad" }
    }
    $exe = Join-Path $PubDir 'rug.exe'
    $vRes = Invoke-Proc -FilePath $exe -Arguments @('vision', 'match', '--image', $samplePng, '--template', $samplePng, '--threshold', '0.99', '--json') -WorkingDirectory $PubDir -ScrubPath
    $parsed = if ($vRes.ExitCode -eq 0) { $vRes.StdOut | ConvertFrom-Json } else { $null }
    if ($vRes.ExitCode -ne 0 -or $null -eq $parsed -or $parsed.ok -ne $true -or $parsed.result -ne 'Matched') {
        throw "$Label scrubbed rug.exe vision match failed: exit=$($vRes.ExitCode) out=$($vRes.Combined)"
    }
    return $vRes
}

# ============================================================================
# Case A: Manifest contains ONLY Rug.Core.dll -> RUG5AC01 (publish --no-build)
# ============================================================================
$natA = New-FakeNativeDir 'caseA' @('Rug.Core.dll')
$pubA = Join-Path $runRoot 'pub\caseA'
$resA = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '--no-build', "-p:RugNativeOutputDir=$natA\", '-o', $pubA, '--disable-build-servers', '-m:1')
Record-Case 'A_only_rugcore' ($resA.ExitCode -ne 0 -and $resA.Combined -match 'RUG5AC01') $resA.ExitCode (Save-Log 'caseA-only-rugcore.log' $resA.Combined)

# ============================================================================
# Case B: Manifest omits OpenCV -> RUG5AC01
# ============================================================================
$natB = New-FakeNativeDir 'caseB' @($expectedDlls | Where-Object { $_ -ne $curOpenCv })
$pubB = Join-Path $runRoot 'pub\caseB'
$resB = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '--no-build', "-p:RugNativeOutputDir=$natB\", '-o', $pubB, '--disable-build-servers', '-m:1')
Record-Case 'B_missing_opencv' ($resB.ExitCode -ne 0 -and $resB.Combined -match 'RUG5AC01') $resB.ExitCode (Save-Log 'caseB-missing-opencv.log' $resB.Combined)

# ============================================================================
# Case C: Manifest omits zd.dll / z.dll -> RUG5AC01
# ============================================================================
$natC = New-FakeNativeDir 'caseC' @($expectedDlls | Where-Object { $_ -ne $curZlib })
$pubC = Join-Path $runRoot 'pub\caseC'
$resC = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '--no-build', "-p:RugNativeOutputDir=$natC\", '-o', $pubC, '--disable-build-servers', '-m:1')
Record-Case 'C_missing_zlib' ($resC.ExitCode -ne 0 -and $resC.Combined -match 'RUG5AC01') $resC.ExitCode (Save-Log 'caseC-missing-zlib.log' $resC.Combined)

# ============================================================================
# Case D: Duplicate entry, illegal traversal path, opposite-config DLL -> RUG5AC01
# ============================================================================
$natD1 = New-FakeNativeDir 'caseD1-dup' ($expectedDlls + @('Rug.Core.dll'))
$resD1 = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '--no-build', "-p:RugNativeOutputDir=$natD1\", '-o', (Join-Path $runRoot 'pub\caseD1'), '--disable-build-servers', '-m:1')
Record-Case 'D1_duplicate_entry' ($resD1.ExitCode -ne 0 -and $resD1.Combined -match 'RUG5AC01') $resD1.ExitCode (Save-Log 'caseD1-dup.log' $resD1.Combined)

$natD2 = New-FakeNativeDir 'caseD2-path' ($expectedDlls + @('..\Rug.Core.dll'))
$resD2 = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '--no-build', "-p:RugNativeOutputDir=$natD2\", '-o', (Join-Path $runRoot 'pub\caseD2'), '--disable-build-servers', '-m:1')
Record-Case 'D2_illegal_path' ($resD2.ExitCode -ne 0 -and $resD2.Combined -match 'RUG5AC01') $resD2.ExitCode (Save-Log 'caseD2-path.log' $resD2.Combined)

$natD3 = New-FakeNativeDir 'caseD3-opp' ($expectedDlls + @($oppOpenCv))
$resD3 = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '--no-build', "-p:RugNativeOutputDir=$natD3\", '-o', (Join-Path $runRoot 'pub\caseD3'), '--disable-build-servers', '-m:1')
Record-Case 'D3_opposite_config' ($resD3.ExitCode -ne 0 -and $resD3.Combined -match 'RUG5AC01') $resD3.ExitCode (Save-Log 'caseD3-opp.log' $resD3.Combined)

# ============================================================================
# Case E: Publish dir has NEWER opposite-config Rug.Core.dll -> replaced + vision match PASS
# ============================================================================
$pubE = Join-Path $runRoot 'pub\caseE'
[System.IO.Directory]::CreateDirectory($pubE) | Out-Null
Copy-Item -LiteralPath (Join-Path $oppNativeDir 'Rug.Core.dll') -Destination (Join-Path $pubE 'Rug.Core.dll') -Force
(Get-Item -LiteralPath (Join-Path $pubE 'Rug.Core.dll')).LastWriteTimeUtc = [DateTime]::UtcNow.AddHours(3)
$resE = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '--no-build', '-o', $pubE, '--disable-build-servers', '-m:1')
$vE = if ($resE.ExitCode -eq 0) { Verify-PublishedCliDir $pubE 'caseE' } else { $null }
Record-Case 'E_newer_wrong_rugcore' ($resE.ExitCode -eq 0 -and $null -ne $vE) $resE.ExitCode (Save-Log 'caseE-newer-wrong-rugcore.log' ($resE.Combined + "`n--- VISION ---`n" + $vE.Combined))

# ============================================================================
# Case F: Publish dir has NEWER opposite-config jpeg62.dll -> replaced + vision match PASS
# ============================================================================
$pubF = Join-Path $runRoot 'pub\caseF'
[System.IO.Directory]::CreateDirectory($pubF) | Out-Null
Copy-Item -LiteralPath (Join-Path $oppNativeDir 'jpeg62.dll') -Destination (Join-Path $pubF 'jpeg62.dll') -Force
(Get-Item -LiteralPath (Join-Path $pubF 'jpeg62.dll')).LastWriteTimeUtc = [DateTime]::UtcNow.AddHours(3)
$resF = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '--no-build', '-o', $pubF, '--disable-build-servers', '-m:1')
$vF = if ($resF.ExitCode -eq 0) { Verify-PublishedCliDir $pubF 'caseF' } else { $null }
Record-Case 'F_newer_wrong_jpeg62' ($resF.ExitCode -eq 0 -and $null -ne $vF) $resF.ExitCode (Save-Log 'caseF-newer-wrong-jpeg62.log' ($resF.Combined + "`n--- VISION ---`n" + $vF.Combined))

# ============================================================================
# Case G + H: Stale historical DLLs + opposite OpenCV cleaned, unrelated sentinel preserved!
# ============================================================================
$pubGH = Join-Path $runRoot 'pub\caseGH'
[System.IO.Directory]::CreateDirectory($pubGH) | Out-Null
foreach ($stale in @('Rug.NativeKeyboardHook.dll', 'spng.dll', 'turbojpeg.dll', $oppOpenCv)) {
    [System.IO.File]::WriteAllBytes((Join-Path $pubGH $stale), [byte[]]@(0x4D, 0x5A, 0x90, 0x00))
}
$sentinelPath = Join-Path $pubGH 'user-sentinel-keep.txt'
$sentinelContent = "DO-NOT-DELETE-5AC01-SENTINEL-$Configuration`n"
[System.IO.File]::WriteAllText($sentinelPath, $sentinelContent, $utf8NoBom)
$sentinelHashBefore = Get-Sha256 $sentinelPath

$resGH = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '--no-build', '-o', $pubGH, '--disable-build-servers', '-m:1')
$vGH = if ($resGH.ExitCode -eq 0) { Verify-PublishedCliDir $pubGH 'caseGH' } else { $null }
$sentinelIntact = [System.IO.File]::Exists($sentinelPath) -and ((Get-Sha256 $sentinelPath) -eq $sentinelHashBefore)
Record-Case 'G_stale_cleaned_H_sentinel_preserved' ($resGH.ExitCode -eq 0 -and $null -ne $vGH -and $sentinelIntact) $resGH.ExitCode (Save-Log 'caseGH-stale-and-sentinel.log' ($resGH.Combined + "`nsentinelIntact=$sentinelIntact`n--- VISION ---`n" + $vGH.Combined))

# ============================================================================
# Case I: Repeated same-config build + publish + publish --no-build (+ WinUI clean markers & RUG5C03 in Release)
# ============================================================================
$pubI = Join-Path $runRoot 'pub\caseI'
$bI1 = Invoke-Proc -FilePath 'dotnet' -Arguments @('build', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '-warnaserror', '--no-restore', '--disable-build-servers', '-m:1')
$pI1 = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '-o', $pubI, '--no-restore', '--disable-build-servers', '-m:1')
$pI2 = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $cliProj, '-c', $Configuration, "-p:Platform=$Platform", '--no-build', '-o', $pubI, '--disable-build-servers', '-m:1')
$vI = if ($bI1.ExitCode -eq 0 -and $pI1.ExitCode -eq 0 -and $pI2.ExitCode -eq 0) { Verify-PublishedCliDir $pubI 'caseI' } else { $null }
$caseIOk = ($bI1.ExitCode -eq 0 -and $pI1.ExitCode -eq 0 -and $pI2.ExitCode -eq 0 -and $null -ne $vI)
Record-Case 'I_repeated_build_and_publish' $caseIOk $pI2.ExitCode (Save-Log 'caseI-repeated.log' ($pI1.Combined + "`n--- REPEAT ---`n" + $pI2.Combined + "`n--- VISION ---`n" + $vI.Combined))

if ($Configuration -eq 'Release') {
    $pubUi = Join-Path $runRoot 'pub\ui-formal'
    $rUi = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $uiProj, '-c', 'Release', '-p:Platform=x64', '--no-build', '-o', $pubUi, '--disable-build-servers', '-m:1')
    $uiBytes = if ($rUi.ExitCode -eq 0) { [System.IO.File]::ReadAllBytes((Join-Path $pubUi 'Rug.UI.dll')) } else { [byte[]]@() }
    $uiClean = ($rUi.ExitCode -eq 0) -and
               ([System.Text.Encoding]::ASCII.GetString($uiBytes) -notmatch 'RUG_WEBHOOK_TEST_CERT_SHA256|RUG_HIGHLIGHT_LAYOUT_PROBE_OUT|RunHighlightLayoutProbeAsync') -and
               ([System.Text.Encoding]::Unicode.GetString($uiBytes) -notmatch 'RUG_WEBHOOK_TEST_CERT_SHA256|RUG_HIGHLIGHT_LAYOUT_PROBE_OUT|RunHighlightLayoutProbeAsync')
    Record-Case 'I_ui_formal_clean_markers' $uiClean $rUi.ExitCode (Save-Log 'caseI-ui-formal.log' $rUi.Combined)

    $pubProbe = Join-Path $runRoot 'pub\ui-probe-blocked'
    $rProbe = Invoke-Proc -FilePath 'dotnet' -Arguments @('publish', $uiProj, '-c', 'Release', '-p:Platform=x64', '-p:HighlightLayoutProbe=true', '--no-build', '-o', $pubProbe, '--disable-build-servers', '-m:1')
    $probeBlocked = ($rProbe.ExitCode -ne 0 -and $rProbe.Combined -match 'RUG5C03' -and -not [System.IO.Directory]::Exists($pubProbe))
    Record-Case 'I_ui_rug5c03_guard' $probeBlocked $rProbe.ExitCode (Save-Log 'caseI-ui-rug5c03.log' $rProbe.Combined)
}

$summary = [ordered]@{
    unit          = '5-AC-01-Review-Fix-01'
    configuration = $Configuration
    platform      = $Platform
    runName       = $RunName
    totalCases    = $results.Count
    passedCases   = @($results | Where-Object { $_.passed }).Count
    allPassed     = (@($results | Where-Object { -not $_.passed }).Count -eq 0)
    cases         = $results
}
$sumPath = Save-Log 'summary.json' (($summary | ConvertTo-Json -Depth 5) + "`n")
Write-Output "RF01_SUMMARY config=$Configuration passed=$($summary.passedCases)/$($summary.totalCases) summary=$sumPath"
Write-Output "5-AC-01 REVIEW FIX 01 PASS ($Configuration/$Platform)"
