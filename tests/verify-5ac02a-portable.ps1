[CmdletBinding()]
param(
    [string]$ReleaseDir = '',
    [string]$ExpectedZipSha = '',
    [switch]$IncludeLiveUi,
    [string]$RunName = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -TypeDefinition @"
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

public sealed class RugStreamPump {
    public ConcurrentQueue<string> Lines { get; } = new ConcurrentQueue<string>();
    public Task PumpTask { get; }
    private RugStreamPump(StreamReader reader) {
        PumpTask = Task.Run(() => {
            try {
                string line;
                while ((line = reader.ReadLine()) != null) { Lines.Enqueue(line); }
            } catch {}
        });
    }
    public static RugStreamPump Start(StreamReader reader) => new RugStreamPump(reader);
}

public static class Rug5Ac02aNative {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int L, T, R, B; }

    public static void MoveSoftware(int x, int y) {
        int left = GetSystemMetrics(76);
        int top = GetSystemMetrics(77);
        int width = GetSystemMetrics(78);
        int height = GetSystemMetrics(79);
        uint nx = (uint)Math.Round((double)(x - left) * 65535.0 / Math.Max(1, width - 1));
        uint ny = (uint)Math.Round((double)(y - top) * 65535.0 / Math.Max(1, height - 1));
        mouse_event(0xC001, nx, ny, 0, (UIntPtr)0x52554749);
    }
    public static void LeftDown() { mouse_event(0x0002, 0, 0, 0, (UIntPtr)0x52554749); }
    public static void LeftUp() { mouse_event(0x0004, 0, 0, 0, (UIntPtr)0x52554749); }
}
"@

$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Verify5Ac02aLogic.ps1')
if ([string]::IsNullOrWhiteSpace($ReleaseDir)) {
    $relParent = Join-Path $repoRoot 'artifacts\releases'
    $latest = Get-ChildItem -LiteralPath $relParent -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notlike '.staging-*' -and $_.Name -notlike '.backup-*' } |
        Sort-Object LastWriteTimeUtc -Descending |
        Select-Object -First 1
    if (-not $latest) { throw "No release directory found under '$relParent'. Run scripts\publish-rug.ps1 first." }
    $ReleaseDir = $latest.FullName
}
$ReleaseDir = [System.IO.Path]::GetFullPath($ReleaseDir)

$evParent = Join-Path $repoRoot 'artifacts\5ac02a-evidence\runs'
[System.IO.Directory]::CreateDirectory($evParent) | Out-Null
if ([string]::IsNullOrWhiteSpace($RunName)) {
    $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
    $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 6)
    $modeTag = if ($IncludeLiveUi) { 'live' } else { 'offline' }
    $RunName = "run-$modeTag-$stamp-$suffix"
}
$runRoot = Join-Path $evParent $RunName
if (-not [Rug5Ac02aNative]::CreateDirectoryW($runRoot, [IntPtr]::Zero)) {
    throw "Failed to atomically create evidence directory: $runRoot"
}
Write-Output "STAGE run_root mode=$(if($IncludeLiveUi){'live'}else{'offline'}) path=$runRoot"
Write-Output "STAGE release_dir path=$ReleaseDir"

function Save-Log([string]$RelName, [string]$Text) {
    $dest = Join-Path $runRoot $RelName
    [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($dest)) | Out-Null
    [System.IO.File]::WriteAllText($dest, $Text, $utf8NoBom)
    return $dest
}

function Get-Sha256Lower([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Get-ScrubbedPath {
    $repoNorm = $repoRoot.TrimEnd('\')
    $parts = @($env:PATH -split ';' | Where-Object {
        -not [string]::IsNullOrWhiteSpace($_) -and
        $_ -notmatch '(?i)vcpkg' -and
        $_ -notmatch '(?i)opencv' -and
        $_ -notmatch '(?i)onnxruntime' -and
        $_ -notmatch '(?i)\\dotnet\\?$' -and
        $_.TrimEnd('\') -notlike "$repoNorm*"
    })
    return ($parts -join ';')
}

function Invoke-Scrubbed {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = 'C:\Windows\Temp',
        [hashtable]$EnvOverrides = @{},
        [string]$StdInText = $null,
        [int]$TimeoutMs = 30000
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new($FilePath)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    if ($null -ne $StdInText) { $psi.RedirectStandardInput = $true }
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.WorkingDirectory = $WorkingDirectory
    foreach ($a in $Arguments) { [void]$psi.ArgumentList.Add($a) }
    $psi.Environment['PATH'] = Get-ScrubbedPath
    foreach ($rm in @('DOTNET_ROOT', 'DOTNET_ROOT(x86)', 'DOTNET_MULTILEVEL_LOOKUP', 'VCPKG_ROOT', 'ONNXRUNTIME_ROOT')) {
        $psi.Environment.Remove($rm) | Out-Null
    }
    foreach ($k in $EnvOverrides.Keys) {
        if ($null -eq $EnvOverrides[$k]) { $psi.Environment.Remove($k) | Out-Null }
        else { $psi.Environment[$k] = [string]$EnvOverrides[$k] }
    }
    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($null -ne $StdInText) {
        $proc.StandardInput.Write($StdInText)
        $proc.StandardInput.Close()
    }
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    if (-not $proc.WaitForExit($TimeoutMs)) {
        try { $proc.Kill($true) } catch {}
        $proc.WaitForExit(3000) | Out-Null
        return [pscustomobject]@{ ExitCode = -999; StdOut = ''; StdErr = 'TIMEOUT'; Combined = 'TIMEOUT' }
    }
    $stdout = $outTask.GetAwaiter().GetResult()
    $stderr = $errTask.GetAwaiter().GetResult()
    return [pscustomobject]@{
        ExitCode = $proc.ExitCode
        StdOut   = $stdout
        StdErr   = $stderr
        Combined = ($stdout + $(if ($stderr) { "`n[STDERR]`n" + $stderr } else { '' }))
    }
}

$checks = [System.Collections.Generic.List[object]]::new()
function Record-Check([string]$Name, [bool]$Passed, [int]$ExitCode, [string]$LogFile, [string]$Detail = '') {
    $checks.Add([ordered]@{ name = $Name; passed = $Passed; exitCode = $ExitCode; logFile = $LogFile; detail = $Detail })
    $tag = if ($Passed) { 'PASS' } else { 'FAIL' }
    Write-Output "CHECK [$tag] $Name exit=$ExitCode $Detail"
    if (-not $Passed) { throw "Portable verification check failed: $Name ($Detail)" }
}

function Test-PortableManifestAndHygiene([string]$PortableRoot) {
    $manifestPath = Join-Path $PortableRoot 'release-manifest.json'
    if (-not [System.IO.File]::Exists($manifestPath)) {
        return [ordered]@{ ok = $false; errors = @('Missing release-manifest.json') }
    }
    $m = [System.IO.File]::ReadAllText($manifestPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    $errors = [System.Collections.Generic.List[string]]::new()
    $manifestSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

    foreach ($entry in $m.files) {
        $rel = [string]$entry.relativePath
        $null = $manifestSet.Add($rel)
        $full = Join-Path $PortableRoot ($rel.Replace('/', '\'))
        if (-not [System.IO.File]::Exists($full)) {
            $errors.Add("Missing file: $rel")
            continue
        }
        $fi = [System.IO.FileInfo]::new($full)
        if ($fi.Length -ne [long]$entry.sizeBytes) {
            $errors.Add("Size mismatch: $rel (expected=$($entry.sizeBytes) actual=$($fi.Length))")
            continue
        }
        $h = Get-Sha256Lower $full
        if ($h -ne [string]$entry.sha256) {
            $errors.Add("SHA-256 mismatch: $rel")
        }
    }

    $disallowedPat = '^(opencv_world4d|yaml-cppd|libpng16d|zd|vcruntime140d|msvcp140d|ucrtbased|concrt140d|Rug\.Native.*|spng|turbojpeg)\.dll$'
    $allowedSamples = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($sRel in @(
        'samples/calculator-minimal/README.md',
        'samples/calculator-minimal/plugin/manifest.json',
        'samples/calculator-minimal/plugin/main.lua',
        'samples/calculator-minimal/plugin/ui.json',
        'samples/calculator-minimal/plugin/display_0.png',
        'samples/calculator-minimal/plugin/display_7.png',
        'samples/calculator-minimal/plugin/key_7.png',
        'samples/calculator-recovery/README.md',
        'samples/calculator-recovery/plugin/manifest.json',
        'samples/calculator-recovery/plugin/main.lua',
        'samples/calculator-recovery/plugin/ui.json',
        'samples/calculator-recovery/plugin/recovery.json',
        'samples/calculator-recovery/plugin/display_0.png',
        'samples/calculator-recovery/plugin/display_7.png',
        'samples/calculator-recovery/plugin/key_7.png'
    )) { $null = $allowedSamples.Add($sRel) }

    $foundSamples = 0
    # EnumerateFiles includes hidden/system files (e.g. .env) that Get-ChildItem without -Force skips.
    foreach ($fp in [System.IO.Directory]::EnumerateFiles($PortableRoot, '*', [System.IO.SearchOption]::AllDirectories)) {
        $rel = [System.IO.Path]::GetRelativePath($PortableRoot, $fp).Replace('\', '/')
        if ($rel -ieq 'release-manifest.json') { continue }
        if (-not $manifestSet.Contains($rel)) { $errors.Add("Unlisted extra file: $rel") }
        $fname = [System.IO.Path]::GetFileName($fp)
        if ($fname -match $disallowedPat) { $errors.Add("Disallowed/debug/probe DLL: $rel") }
        if ($rel.StartsWith('samples/', [StringComparison]::OrdinalIgnoreCase)) {
            $foundSamples++
            if (-not $allowedSamples.Contains($rel)) { $errors.Add("Undeclared sample file in extracted package: $rel") }
        }
    }
    if ($foundSamples -ne $allowedSamples.Count) {
        $errors.Add("Extracted sample file count mismatch: expected=$($allowedSamples.Count) actual=$foundSamples")
    }

    $uiDll = Join-Path $PortableRoot 'Rug.UI.dll'
    if ([System.IO.File]::Exists($uiDll)) {
        $bytes = [System.IO.File]::ReadAllBytes($uiDll)
        if (([System.Text.Encoding]::ASCII.GetString($bytes) -match 'RUG_WEBHOOK_TEST_CERT_SHA256|RUG_HIGHLIGHT_LAYOUT_PROBE_OUT|RunHighlightLayoutProbeAsync') -or
            ([System.Text.Encoding]::Unicode.GetString($bytes) -match 'RUG_WEBHOOK_TEST_CERT_SHA256|RUG_HIGHLIGHT_LAYOUT_PROBE_OUT|RunHighlightLayoutProbeAsync')) {
            $errors.Add('Formal Rug.UI.dll contains forbidden test-trust or layout-probe marker')
        }
    }
    return [ordered]@{ ok = ($errors.Count -eq 0); checkedCount = @($m.files).Count; errors = @($errors) }
}

# ============================================================================
# 1. Verify ZIP SHA-256 and Extract to Chinese + Space Temp Directory
# ============================================================================
$reportJsonPath = Join-Path $ReleaseDir 'publish-report.json'
$pubReport = [System.IO.File]::ReadAllText($reportJsonPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
$zipPath = Join-Path $ReleaseDir $pubReport.zipFileName
$zipShaPath = "$zipPath.sha256"
$sidecarZipSha = ([System.IO.File]::ReadAllText($zipShaPath, [System.Text.Encoding]::UTF8).Trim().Split(' ')[0]).ToLowerInvariant()
$expectedZipSha = if (-not [string]::IsNullOrWhiteSpace($ExpectedZipSha)) { $ExpectedZipSha.Trim().ToLowerInvariant() } else { $sidecarZipSha }
$actualZipSha = Get-Sha256Lower $zipPath
$shaOk = ($actualZipSha -eq $expectedZipSha) -and ($sidecarZipSha -eq $expectedZipSha)
Record-Check 'zip_sha256_integrity' $shaOk $(if($shaOk){0}else{1}) (Save-Log 'zip-sha256.log' "expected=$expectedZipSha`nsidecar=$sidecarZipSha`nactual=$actualZipSha`n")
if (-not $shaOk) { throw "Candidate ZIP SHA-256 mismatch: expected=$expectedZipSha sidecar=$sidecarZipSha actual=$actualZipSha" }

$extractBase = Join-Path ([System.IO.Path]::GetTempPath()) ("Rug 便携验收 " + [Guid]::NewGuid().ToString('N').Substring(0, 8))
[System.IO.Directory]::CreateDirectory($extractBase) | Out-Null
Write-Output "STAGE extract_zip dest=$extractBase"

try {
    [System.IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $extractBase)
    $portableRoot = Join-Path $extractBase $pubReport.portableDirName
    if (-not [System.IO.Directory]::Exists($portableRoot)) { throw "Extracted portable root not found: $portableRoot" }

    # 2. Full manifest + hygiene verification on extracted directory
    $hyg = Test-PortableManifestAndHygiene $portableRoot
    Record-Check 'extracted_manifest_and_hygiene' $hyg.ok $(if($hyg.ok){0}else{1}) (Save-Log 'manifest-hygiene.json' (($hyg | ConvertTo-Json -Depth 4) + "`n")) "files=$($hyg.checkedCount)"

    $cliDir = Join-Path $portableRoot 'cli'
    $cliExe = Join-Path $cliDir 'rug.exe'
    $relayDir = Join-Path $portableRoot 'mcp-relay'
    $relayExe = Join-Path $relayDir 'Rug.Mcp.Relay.exe'
    $uiExe = Join-Path $portableRoot 'Rug.UI.exe'
    $altWorkDir = 'C:\Windows\Temp'

    # 3. Probe actual loaded native DLL paths from extracted portable dir under scrubbed PATH & no DOTNET_ROOT
    $pwshExe = 'C:\Program Files\PowerShell\7\pwsh.exe'
    $probeCmd = '$dll = "' + (Join-Path $cliDir 'Rug.Core.dll') + '"; Add-Type -TypeDefinition "using System; using System.Runtime.InteropServices; public static class P2 { [DllImport(""kernel32.dll"", CharSet=CharSet.Unicode, SetLastError=true)] public static extern IntPtr LoadLibraryExW(string p, IntPtr h, uint f); }"; $h = [P2]::LoadLibraryExW($dll, [IntPtr]::Zero, 0x00001100); if ($h -eq [IntPtr]::Zero) { throw "LoadLibraryExW failed err=" + [Runtime.InteropServices.Marshal]::GetLastWin32Error() }; [Diagnostics.Process]::GetCurrentProcess().Modules | Where-Object { $_.ModuleName -match "^(Rug\.Core|opencv|yaml|libpng|z|jpeg|vcruntime|msvcp|concrt)" } | Sort-Object ModuleName | ForEach-Object { Write-Output ($_.ModuleName + "=" + $_.FileName) }'
    $probeRes = Invoke-Scrubbed -FilePath $pwshExe -Arguments @('-NoProfile', '-NonInteractive', '-Command', $probeCmd) -WorkingDirectory $altWorkDir
    $probeLines = @($probeRes.StdOut -split "`r?`n" | Where-Object { $_ -match '=' })
    $coreLoadedFromPortable = (@($probeLines | Where-Object { $_ -match '^(Rug\.Core|opencv_world4|yaml-cpp|libpng16|z|jpeg62)\.dll=' -and $_.Split('=', 2)[1].StartsWith($cliDir, [StringComparison]::OrdinalIgnoreCase) }).Count -eq 6)
    Record-Check 'loaded_native_from_portable' ($probeRes.ExitCode -eq 0 -and $coreLoadedFromPortable) $probeRes.ExitCode (Save-Log 'loaded-native-paths.log' $probeRes.Combined) "modules=$($probeLines.Count)"

    # ========================================================================
    # 4. Functional Scenarios C, D, E, F (Scrubbed PATH, Different WorkDir)
    # ========================================================================
    # C: CLI --help
    $cRes = Invoke-Scrubbed -FilePath $cliExe -Arguments @('--help') -WorkingDirectory $altWorkDir
    Record-Check 'scenarioC_cli_help' ($cRes.ExitCode -eq 0 -and $cRes.StdOut -match 'rug plugin validate') $cRes.ExitCode (Save-Log 'scenarioC-cli-help.log' $cRes.Combined)

    # D: CLI plugin validate on BOTH bundled samples
    $s1 = Join-Path $portableRoot 'samples\calculator-minimal\plugin'
    $s2 = Join-Path $portableRoot 'samples\calculator-recovery\plugin'
    $d1 = Invoke-Scrubbed -FilePath $cliExe -Arguments @('plugin', 'validate', $s1, '--json') -WorkingDirectory $altWorkDir
    $d2 = Invoke-Scrubbed -FilePath $cliExe -Arguments @('plugin', 'validate', $s2, '--json') -WorkingDirectory $altWorkDir
    $dOk = ($d1.ExitCode -eq 0 -and ($d1.StdOut | ConvertFrom-Json).ok -eq $true -and $d2.ExitCode -eq 0 -and ($d2.StdOut | ConvertFrom-Json).ok -eq $true)
    Record-Check 'scenarioD_cli_validate_samples' $dOk $(if($dOk){0}else{1}) (Save-Log 'scenarioD-samples.log' ($d1.Combined + "`n---`n" + $d2.Combined))

    # E: CLI real OpenCV template match
    $png = Join-Path $s2 'display_0.png'
    $eRes = Invoke-Scrubbed -FilePath $cliExe -Arguments @('vision', 'match', '--image', $png, '--template', $png, '--threshold', '0.99', '--json') -WorkingDirectory $altWorkDir
    $eJson = if ($eRes.ExitCode -eq 0) { $eRes.StdOut | ConvertFrom-Json } else { $null }
    Record-Check 'scenarioE_cli_vision_match' ($eRes.ExitCode -eq 0 -and $null -ne $eJson -and $eJson.ok -eq $true -and $eJson.result -eq 'Matched') $eRes.ExitCode (Save-Log 'scenarioE-vision.log' $eRes.Combined)

    # F: CLI offline trace inspect
    $fRes = Invoke-Scrubbed -FilePath $cliExe -Arguments @('trace', 'inspect', '--root', (Join-Path $repoRoot 'tests\samples\execution-trace'), '--session', '24965bef-6638-4ff3-b61a-1ee030bc0b39', '--trace', '10c54170-f37a-4923-b3b6-12109863cdad', '--json') -WorkingDirectory $altWorkDir
    $fJson = if ($fRes.ExitCode -eq 0) { $fRes.StdOut | ConvertFrom-Json } else { $null }
    Record-Check 'scenarioF_cli_trace_inspect' ($fRes.ExitCode -eq 0 -and $null -ne $fJson -and $fJson.readStatus -eq 'Valid') $fRes.ExitCode (Save-Log 'scenarioF-trace.log' $fRes.Combined)

    # ========================================================================
    # 5. Section 7.3: Negative Verifications (Isolated Copies Only)
    # ========================================================================
    $negBase = Join-Path $extractBase 'neg-copies'
    [System.IO.Directory]::CreateDirectory($negBase) | Out-Null

    function New-CliNegCopy([string]$Name) {
        $d = Join-Path $negBase $Name
        [System.IO.Directory]::CreateDirectory($d) | Out-Null
        Copy-Item -Path (Join-Path $cliDir '*') -Destination $d -Recurse -Force
        return $d
    }

    # Neg 1: Missing Rug.Core.dll
    $n1 = New-CliNegCopy 'n1-no-rugcore'
    Remove-Item -LiteralPath (Join-Path $n1 'Rug.Core.dll') -Force
    $rN1 = Invoke-Scrubbed -FilePath (Join-Path $n1 'rug.exe') -Arguments @('vision', 'match', '--image', $png, '--template', $png, '--json') -WorkingDirectory $n1
    Record-Check 'neg1_missing_rugcore' ($rN1.ExitCode -eq 3) $rN1.ExitCode (Save-Log 'neg1-missing-rugcore.log' $rN1.Combined)

    # Neg 2: Missing OpenCV / transitive z.dll
    $n2a = New-CliNegCopy 'n2a-no-opencv'
    Remove-Item -LiteralPath (Join-Path $n2a 'opencv_world4.dll') -Force
    $rN2a = Invoke-Scrubbed -FilePath (Join-Path $n2a 'rug.exe') -Arguments @('vision', 'match', '--image', $png, '--template', $png, '--json') -WorkingDirectory $n2a
    $n2b = New-CliNegCopy 'n2b-no-zlib'
    Remove-Item -LiteralPath (Join-Path $n2b 'z.dll') -Force
    $rN2b = Invoke-Scrubbed -FilePath (Join-Path $n2b 'rug.exe') -Arguments @('vision', 'match', '--image', $png, '--template', $png, '--json') -WorkingDirectory $n2b
    Record-Check 'neg2_missing_opencv_and_zlib' ($rN2a.ExitCode -eq 3 -and $rN2b.ExitCode -eq 3) $rN2a.ExitCode (Save-Log 'neg2-opencv-zlib.log' ($rN2a.Combined + "`n---`n" + $rN2b.Combined))

    # Neg 3: Missing CLI self-contained coreclr.dll
    $n3 = New-CliNegCopy 'n3-no-coreclr'
    Remove-Item -LiteralPath (Join-Path $n3 'coreclr.dll') -Force
    $rN3 = Invoke-Scrubbed -FilePath (Join-Path $n3 'rug.exe') -Arguments @('--help') -WorkingDirectory $n3
    Record-Check 'neg3_missing_cli_coreclr' ($rN3.ExitCode -ne 0) $rN3.ExitCode (Save-Log 'neg3-cli-coreclr.log' $rN3.Combined)

    # Neg 4: Missing Relay runtime dependency (coreclr.dll)
    $n4 = Join-Path $negBase 'n4-relay-no-coreclr'
    [System.IO.Directory]::CreateDirectory($n4) | Out-Null
    Copy-Item -Path (Join-Path $relayDir '*') -Destination $n4 -Recurse -Force
    Remove-Item -LiteralPath (Join-Path $n4 'coreclr.dll') -Force
    $rN4 = Invoke-Scrubbed -FilePath (Join-Path $n4 'Rug.Mcp.Relay.exe') -Arguments @('--help') -WorkingDirectory $n4
    Record-Check 'neg4_missing_relay_coreclr' ($rN4.ExitCode -ne 0) $rN4.ExitCode (Save-Log 'neg4-relay-coreclr.log' $rN4.Combined)

    # Neg 5: Manifest hash mismatch (tamper README.md in isolated portable copy)
    $n5 = Join-Path $negBase 'n5-manifest-tamper'
    [System.IO.Directory]::CreateDirectory($n5) | Out-Null
    Copy-Item -LiteralPath (Join-Path $portableRoot 'release-manifest.json') -Destination (Join-Path $n5 'release-manifest.json') -Force
    Copy-Item -LiteralPath (Join-Path $portableRoot 'README.md') -Destination (Join-Path $n5 'README.md') -Force
    [System.IO.File]::AppendAllText((Join-Path $n5 'README.md'), "TAMPERED`n", $utf8NoBom)
    $cN5 = Test-PortableManifestAndHygiene $n5
    Record-Check 'neg5_manifest_mismatch' (-not $cN5.ok -and (@($cN5.errors | Where-Object { $_ -match 'SHA-256 mismatch|Size mismatch' }).Count -gt 0)) $(if(-not $cN5.ok){0}else{1}) (Save-Log 'neg5-manifest-mismatch.json' (($cN5 | ConvertTo-Json -Depth 4) + "`n"))

    # Neg 6: Mixed Debug DLL / test probe detected by hygiene check
    $n6 = Join-Path $negBase 'n6-debug-probe'
    [System.IO.Directory]::CreateDirectory($n6) | Out-Null
    Copy-Item -LiteralPath (Join-Path $portableRoot 'release-manifest.json') -Destination (Join-Path $n6 'release-manifest.json') -Force
    [System.IO.File]::WriteAllBytes((Join-Path $n6 'opencv_world4d.dll'), [byte[]]@(0x4D, 0x5A))
    [System.IO.File]::WriteAllBytes((Join-Path $n6 'Rug.NativeKeyboardHook.dll'), [byte[]]@(0x4D, 0x5A))
    $cN6 = Test-PortableManifestAndHygiene $n6
    Record-Check 'neg6_debug_and_probe_rejected' (-not $cN6.ok -and (@($cN6.errors | Where-Object { $_ -match 'Disallowed/debug/probe DLL' }).Count -ge 2)) $(if(-not $cN6.ok){0}else{1}) (Save-Log 'neg6-debug-probe.json' (($cN6 | ConvertTo-Json -Depth 4) + "`n"))

    # Neg 7: Publish failure preserves existing release atomically (must prove exact injected failure point was reached!)
    $n7Parent = Join-Path $negBase 'n7-atomic-publish'
    $n7Tag = 'existing-good-release'
    $n7Existing = Join-Path $n7Parent $n7Tag
    [System.IO.Directory]::CreateDirectory($n7Existing) | Out-Null
    $n7SentinelZip = Join-Path $n7Existing 'Rug-1.0.0-win-x64.zip'
    $n7SentinelRep = Join-Path $n7Existing 'publish-report.json'
    [System.IO.File]::WriteAllText($n7SentinelZip, 'ORIGINAL-GOOD-ZIP-SENTINEL', $utf8NoBom)
    [System.IO.File]::WriteAllText($n7SentinelRep, '{"sentinel":"intact"}' + "`n", $utf8NoBom)
    $n7BeforeMap = @{}
    foreach ($nf in [System.IO.Directory]::EnumerateFiles($n7Existing, '*', [System.IO.SearchOption]::AllDirectories)) {
        $n7BeforeMap[[System.IO.Path]::GetRelativePath($n7Existing, $nf).Replace('\', '/')] = (Get-Sha256Lower $nf)
    }
    $pubScript = Join-Path $repoRoot 'scripts\publish-rug.ps1'
    $rN7 = Invoke-Scrubbed -FilePath $pwshExe -Arguments @('-NoProfile', '-NonInteractive', '-File', $pubScript, '-Runtime', 'win-x64', '-OutputRoot', $n7Parent, '-ReleaseTag', $n7Tag, '-NoRestore', '-Force', '-SimulateFailureAfterStage') -WorkingDirectory $repoRoot -EnvOverrides @{ PATH = $env:PATH } -TimeoutMs 180000
    $n7AfterMap = @{}
    foreach ($nf in [System.IO.Directory]::EnumerateFiles($n7Existing, '*', [System.IO.SearchOption]::AllDirectories)) {
        $n7AfterMap[[System.IO.Path]::GetRelativePath($n7Existing, $nf).Replace('\', '/')] = (Get-Sha256Lower $nf)
    }
    $n7AllIntact = ($n7AfterMap.Count -eq $n7BeforeMap.Count) -and (@($n7BeforeMap.Keys | Where-Object { $n7AfterMap[$_] -ne $n7BeforeMap[$_] }).Count -eq 0)
    $n7Eval = Test-Negative7PublishAtomicity -ExitCode $rN7.ExitCode -CombinedOutput $rN7.Combined -AllExistingFilesIntact $n7AllIntact
    Record-Check 'neg7_failed_publish_preserves_existing' $n7Eval.ok $rN7.ExitCode (Save-Log 'neg7-atomic-publish.log' ($rN7.Combined + "`neval=" + ($n7Eval | ConvertTo-Json -Compress) + "`nfileCount=$($n7AfterMap.Count)`n")) "intact=$n7AllIntact"

    # ========================================================================
    # 6. Optional Live Desktop UI Verification (Scenarios A, B, G-N)
    # ========================================================================
    if ($IncludeLiveUi) {
        Add-Type -AssemblyName UIAutomationClient
        Add-Type -AssemblyName UIAutomationTypes
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -AssemblyName System.Drawing

        $liveIso = Join-Path $extractBase 'live-iso-appdata'
        $livePlugins = Join-Path $liveIso 'plugins'
        $livePluginDir = Join-Path $livePlugins 'portable_probe'
        $liveTraces = Join-Path $liveIso 'traces'
        $liveRecords = Join-Path $liveIso 'records'
        $liveAnomalies = Join-Path $liveIso 'anomalies'
        $liveAppData = Join-Path $liveIso 'appdata'
        $liveDesc = Join-Path $liveIso 'mcp-descriptors'
        foreach ($d in @($livePluginDir, $liveTraces, $liveRecords, $liveAnomalies, $liveAppData, $liveDesc)) {
            [System.IO.Directory]::CreateDirectory($d) | Out-Null
        }
        # Controlled windowless Lua plugin for Scenario I (explicit auth, start, stop)
        [System.IO.File]::WriteAllText((Join-Path $livePluginDir 'manifest.json'), '{"id":"portable_probe","name":"Portable Smoke Probe","version":"1.0.0","entry":"main.lua","targetProcess":"none","permissions":["timer"]}', $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $livePluginDir 'ui.json'), '{"type":"Page","id":"root","children":[{"type":"ButtonCard","id":"start","title":"Start portable probe","command":"host.start_windowless"}]}', $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $livePluginDir 'main.lua'), "function on_init() rug.log('[portable_probe] INIT') end`nfunction on_tick() rug.sleep(200) end`nfunction on_stop() rug.log('[portable_probe] STOP') end`n", $utf8NoBom)

        # Spawn a self-owned controlled target window (green background + distinctive marker) + template PNG for Scenarios G & H
        $tmplBmpPath = Join-Path $liveIso 'controlled-marker.png'
        $markerBmp = New-Object System.Drawing.Bitmap(96, 96, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
        for ($y = 0; $y -lt 96; $y++) {
            for ($x = 0; $x -lt 96; $x++) {
                if ($x -lt 8 -or $y -lt 8 -or $x -ge 88 -or $y -ge 88) { $c = [System.Drawing.Color]::FromArgb(245, 230, 20) }
                elseif ([Math]::Abs($x - $y) -le 6) { $c = [System.Drawing.Color]::FromArgb(250, 250, 250) }
                elseif ($x -lt 48 -and $y -lt 48) { $c = [System.Drawing.Color]::FromArgb(220, 40, 30) }
                elseif ($x -ge 48 -and $y -ge 48) { $c = [System.Drawing.Color]::FromArgb(20, 200, 230) }
                else { $c = [System.Drawing.Color]::FromArgb(40, 50, 170) }
                $markerBmp.SetPixel($x, $y, $c)
            }
        }
        $markerBmp.Save($tmplBmpPath, [System.Drawing.Imaging.ImageFormat]::Png)
        $markerBmp.Dispose()

        $targetScript = Join-Path $liveIso 'controlled-target.ps1'
        $targetCode = @"
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::SetHighDpiMode([System.Windows.Forms.HighDpiMode]::PerMonitorV2) | Out-Null
`$bmp = [System.Drawing.Bitmap]::FromFile('$tmplBmpPath')
`$form = New-Object System.Windows.Forms.Form
`$form.AutoScaleMode = [System.Windows.Forms.AutoScaleMode]::None
`$form.Text = 'Rug 5-AC-02A Controlled Target'
`$form.StartPosition = 'Manual'
`$form.Location = New-Object System.Drawing.Point(80, 120)
`$form.ClientSize = New-Object System.Drawing.Size(360, 360)
`$form.BackColor = [System.Drawing.Color]::FromArgb(20, 160, 80)
`$pic = New-Object System.Windows.Forms.PictureBox
`$pic.Image = `$bmp
`$pic.SizeMode = 'AutoSize'
`$pic.Location = New-Object System.Drawing.Point(120, 120)
`$form.Controls.Add(`$pic)
[System.Windows.Forms.Application]::Run(`$form)
"@
        [System.IO.File]::WriteAllText($targetScript, $targetCode, [System.Text.UTF8Encoding]::new($true))
        $tPsi = [System.Diagnostics.ProcessStartInfo]::new($pwshExe)
        $tPsi.UseShellExecute = $false
        $tPsi.CreateNoWindow = $true
        foreach ($ta in @('-NoProfile', '-NonInteractive', '-File', $targetScript)) { [void]$tPsi.ArgumentList.Add($ta) }
        $targetProc = [System.Diagnostics.Process]::Start($tPsi)

        function Get-UiRoot([int]$ProcId, [int]$Sec = 25) {
            $sw = [Diagnostics.Stopwatch]::StartNew()
            while ($sw.Elapsed.TotalSeconds -lt $Sec) {
                $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcId)
                $el = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
                if ($el -and $el.Current.NativeWindowHandle -ne 0) { return $el }
                Start-Sleep -Milliseconds 120
            }
            throw "Timed out waiting for WinUI main window (pid=$ProcId)"
        }
        function Find-ById([int]$ProcId, [string]$Id) {
            $root = Get-UiRoot $ProcId 5
            $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
            return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
        }
        function Find-ByName([int]$ProcId, [string]$Name) {
            $root = Get-UiRoot $ProcId 5
            $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Name)
            return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
        }
        function Await-ById([int]$ProcId, [string]$Id, [int]$Sec = 15) {
            $sw = [Diagnostics.Stopwatch]::StartNew()
            while ($sw.Elapsed.TotalSeconds -lt $Sec) {
                $el = Find-ById $ProcId $Id
                if ($el) { return $el }
                Start-Sleep -Milliseconds 100
            }
            throw "Timed out waiting for UI AutomationId: $Id"
        }
        function Await-ByName([int]$ProcId, [string]$Name, [int]$Sec = 15) {
            $sw = [Diagnostics.Stopwatch]::StartNew()
            while ($sw.Elapsed.TotalSeconds -lt $Sec) {
                $el = Find-ByName $ProcId $Name
                if ($el) { return $el }
                Start-Sleep -Milliseconds 100
            }
            throw "Timed out waiting for UI Name: $Name"
        }
        function Invoke-Btn($El, [string]$Label) {
            $sw = [Diagnostics.Stopwatch]::StartNew()
            while (-not $El.Current.IsEnabled -and $sw.Elapsed.TotalSeconds -lt 10) { Start-Sleep -Milliseconds 80 }
            $El.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
        function Start-PortableHost([string]$LogPrefix) {
            $hOut = Join-Path $runRoot "$LogPrefix-host.log"
            $hErr = Join-Path $runRoot "$LogPrefix-host.err.log"
            $psi = [System.Diagnostics.ProcessStartInfo]::new($uiExe)
            $psi.UseShellExecute = $false
            $psi.WorkingDirectory = $altWorkDir
            $psi.RedirectStandardOutput = $true
            $psi.RedirectStandardError = $true
            $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
            $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
            $psi.Environment['PATH'] = Get-ScrubbedPath
            foreach ($rm in @('DOTNET_ROOT', 'DOTNET_ROOT(x86)', 'DOTNET_MULTILEVEL_LOOKUP', 'VCPKG_ROOT', 'ONNXRUNTIME_ROOT')) {
                $psi.Environment.Remove($rm) | Out-Null
            }
            $psi.Environment['RUG_PLUGINS_ROOT'] = $livePlugins
            $psi.Environment['RUG_TRACE_ROOT'] = $liveTraces
            $psi.Environment['RUG_CHECKPOINT_ROOT'] = $liveRecords
            $psi.Environment['RUG_ANOMALY_ROOT'] = $liveAnomalies
            $psi.Environment['RUG_MCP_DESCRIPTOR_ROOT'] = $liveDesc
            $psi.Environment['LocalSettingsOptions__ApplicationDataFolder'] = $liveAppData
            $psi.Environment['RUG_EXACT_BOUND_CAPTURE'] = '1'
            $psi.Environment['Logging__LogLevel__Rug.UI.Core.Services.LuaRuntime'] = 'Information'
            $p = [System.Diagnostics.Process]::Start($psi)
            $outPumpObj = [RugStreamPump]::Start($p.StandardOutput)
            $errPumpObj = [RugStreamPump]::Start($p.StandardError)
            return [pscustomobject]@{ Proc = $p; OutLines = $outPumpObj.Lines; ErrLines = $errPumpObj.Lines; OutPump = $outPumpObj.PumpTask; ErrPump = $errPumpObj.PumpTask; OutFile = $hOut; ErrFile = $hErr }
        }
        function Stop-PortableHost($HostObj) {
            $p = $HostObj.Proc
            if (-not $p.HasExited) {
                $h = $p.MainWindowHandle
                if ($h -ne [IntPtr]::Zero) { $null = [Rug5Ac02aNative]::PostMessage($h, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) }
                else { $null = $p.CloseMainWindow() }
                if (-not $p.WaitForExit(15000)) { try { $p.Kill($true) } catch {}; $p.WaitForExit(5000) | Out-Null }
            }
            $ec = $p.ExitCode
            try { $null = $HostObj.OutPump.Wait(3000) } catch {}
            try { $null = $HostObj.ErrPump.Wait(3000) } catch {}
            [System.IO.File]::WriteAllText($HostObj.OutFile, (($HostObj.OutLines.ToArray()) -join "`n") + "`n", $utf8NoBom)
            [System.IO.File]::WriteAllText($HostObj.ErrFile, (($HostObj.ErrLines.ToArray()) -join "`n") + "`n", $utf8NoBom)
            $p.Dispose()
            return $ec
        }

        $host1 = $null
        $host2 = $null
        try {
            $tWin = Get-UiRoot $targetProc.Id 15
            $tHwnd = [IntPtr]$tWin.Current.NativeWindowHandle
            $null = [Rug5Ac02aNative]::SetWindowPos($tHwnd, [IntPtr]::Zero, 80, 120, 380, 400, 0x0040)

            # Scenarios A + B: Launch Rug.UI.exe from C:\Windows\Temp under scrubbed PATH
            $host1 = Start-PortableHost 'live1'
            $mEl = Get-UiRoot $host1.Proc.Id 25
            $mHwnd = [IntPtr]$mEl.Current.NativeWindowHandle
            $null = [Rug5Ac02aNative]::SetWindowPos($mHwnd, [IntPtr]::Zero, 560, 120, 0, 0, 0x0041)
            Start-Sleep -Milliseconds 400
            # Verify loaded modules (coreclr.dll, Rug.UI.dll) come from extracted portableRoot
            $mods = @($host1.Proc.Modules | Where-Object { $_.ModuleName -match '^(coreclr\.dll|Rug\.UI\.dll)$' } | ForEach-Object { "$($_.ModuleName)=$($_.FileName)" })
            $modsOk = ($mods.Count -ge 2) -and (@($mods | Where-Object { -not $_.Split('=',2)[1].StartsWith($portableRoot, [StringComparison]::OrdinalIgnoreCase) }).Count -eq 0)
            Record-Check 'scenarioAB_ui_launch_and_workdir' $modsOk 0 (Save-Log 'scenarioAB-modules.log' ($mods -join "`n")) "mods=$($mods.Count)"

            # Scenario L: Default security state (Webhook OFF, MCP uncreated and Create disabled)
            (Await-ById $host1.Proc.Id 'HostSettings').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Milliseconds 300
            $whStatus = (Await-ById $host1.Proc.Id 'WebhookStatus').Current.Name
            $mcpIdentity = (Await-ById $host1.Proc.Id 'McpHostIdentity').Current.Name
            $mcpCreateDisabled = -not (Await-ById $host1.Proc.Id 'McpCreate').Current.IsEnabled
            Record-Check 'scenarioL_default_security_state' ($whStatus -eq '未启用' -and $mcpIdentity -eq '尚未创建连接' -and $mcpCreateDisabled) 0 (Save-Log 'scenarioL-defaults.log' "webhook=$whStatus`nmcp=$mcpIdentity`nmcpCreateDisabled=$mcpCreateDisabled`n")

            # Scenarios J + K: Select MCP scope -> Create connection -> verify Relay path inside portable dir ->
            # live handshake + read-only tool -> keep SAME Relay process alive -> Revoke in WinUI ->
            # verify clean live disconnect -> verify revoked one-time credential cannot reconnect ->
            # re-create grant and verify new session works!
            $scopesEl = Await-ById $host1.Proc.Id 'McpScopes'
            $expPat = $scopesEl.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
            $expPat.Expand()
            Start-Sleep -Milliseconds 250
            $scopeItem = Await-ByName $host1.Proc.Id 'Portable Smoke Probe · 1.0.0 · 插件安装' 10
            $scopeItem.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Milliseconds 150
            if ($expPat.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded) { $expPat.Collapse() }
            Start-Sleep -Milliseconds 200

            function Create-McpGrantUi([string]$PrevLaunchText) {
                Invoke-Btn (Await-ById $host1.Proc.Id 'McpCreate') 'McpCreate'
                $swM = [Diagnostics.Stopwatch]::StartNew()
                while ($swM.Elapsed.TotalSeconds -lt 15) {
                    $lEl = Find-ById $host1.Proc.Id 'McpLaunch'
                    if ($lEl) {
                        $vp = $null
                        $txt = if ($lEl.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$vp)) { $vp.Current.Value } else { $lEl.Current.Name }
                        if ($txt -and $txt -ne $PrevLaunchText -and $txt -match 'Rug\.Mcp\.Relay\.exe') { return $txt }
                    }
                    Start-Sleep -Milliseconds 120
                }
                throw 'Timed out waiting for updated McpLaunch JSON'
            }

            function Start-LiveMcpRelay([string]$RelayPath, [string]$DescriptorPath) {
                $psi = [System.Diagnostics.ProcessStartInfo]::new($RelayPath)
                $psi.UseShellExecute = $false
                $psi.CreateNoWindow = $true
                $psi.WorkingDirectory = $altWorkDir
                $psi.RedirectStandardInput = $true
                $psi.RedirectStandardOutput = $true
                $psi.RedirectStandardError = $true
                $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
                $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
                $psi.Environment['PATH'] = Get-ScrubbedPath
                foreach ($rm in @('DOTNET_ROOT', 'DOTNET_ROOT(x86)', 'DOTNET_MULTILEVEL_LOOKUP', 'VCPKG_ROOT', 'ONNXRUNTIME_ROOT')) {
                    $psi.Environment.Remove($rm) | Out-Null
                }
                [void]$psi.ArgumentList.Add($DescriptorPath)
                $p = [System.Diagnostics.Process]::Start($psi)
                $errTask = $p.StandardError.ReadToEndAsync()
                $responses = [System.Collections.Generic.List[string]]::new()
                try {
                    $p.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"5ac02a","version":"1.0"}}}')
                    $p.StandardInput.Flush()
                    $t1 = $p.StandardOutput.ReadLineAsync()
                    if ($t1.Wait(8000) -and $null -ne $t1.Result) { $responses.Add($t1.Result) }
                    if ($responses.Count -eq 1) {
                        $p.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
                        $p.StandardInput.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}')
                        $p.StandardInput.Flush()
                        $t2 = $p.StandardOutput.ReadLineAsync()
                        if ($t2.Wait(8000) -and $null -ne $t2.Result) { $responses.Add($t2.Result) }
                    }
                    if ($responses.Count -eq 2) {
                        $p.StandardInput.WriteLine('{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"rug_list_plugins","arguments":{}}}')
                        $p.StandardInput.Flush()
                        $t3 = $p.StandardOutput.ReadLineAsync()
                        if ($t3.Wait(8000) -and $null -ne $t3.Result) { $responses.Add($t3.Result) }
                    }
                } catch {}
                return [pscustomobject]@{ Proc = $p; ErrTask = $errTask; Responses = @($responses) }
            }

            $launchText1 = Create-McpGrantUi ''
            $launchObj1 = $launchText1 | ConvertFrom-Json
            $relayPointedToPortable = [string]::Equals([string]$launchObj1.command, $relayExe, [StringComparison]::OrdinalIgnoreCase)
            $descPath1 = [string]$launchObj1.args[0]
            if (-not [System.IO.File]::Exists($descPath1)) { throw "MCP descriptor JSON missing at '$descPath1'" }

            # Keep SAME relay process alive after handshake + read-only tool call!
            $liveRelay = Start-LiveMcpRelay -RelayPath $relayExe -DescriptorPath $descPath1
            try {
                $jEval = Test-McpHandshakeAndReadOnlyCall -ResponseLines $liveRelay.Responses -ExpectedPluginId 'portable_probe'
                $jOk = $relayPointedToPortable -and $jEval.ok -and (-not $liveRelay.Proc.HasExited)
                Record-Check 'scenarioJ_mcp_relay_handshake' $jOk 0 (Save-Log 'scenarioJ-mcp.log' ("launch=$launchText1`nrelayPointedToPortable=$relayPointedToPortable`naliveAfterCall=$(-not $liveRelay.Proc.HasExited)`neval=" + ($jEval | ConvertTo-Json -Compress) + "`n--- RESPONSES ---`n" + ($liveRelay.Responses -join "`n") + "`n"))

                # Scenario K: Revoke WHILE liveRelay is STILL ALIVE
                $aliveBeforeRevoke = (-not $liveRelay.Proc.HasExited)
                Invoke-Btn (Await-ById $host1.Proc.Id 'McpRevoke') 'McpRevoke'
                $revokeInvoked = $true

                $timedOut = $false
                $forcedKill = $false
                $liveExited = $false
                # Wait for host-initiated revoke disconnect on the live relay
                if ($liveRelay.Proc.WaitForExit(10000)) {
                    $liveExited = $true
                } else {
                    try {
                        $liveRelay.Proc.StandardInput.WriteLine('{"jsonrpc":"2.0","id":4,"method":"tools/list","params":{}}')
                        $liveRelay.Proc.StandardInput.Flush()
                    } catch {}
                    if ($liveRelay.Proc.WaitForExit(5000)) {
                        $liveExited = $true
                    } else {
                        $timedOut = $true
                        $forcedKill = $true
                        try { $liveRelay.Proc.Kill($true) } catch {}
                        $liveRelay.Proc.WaitForExit(3000) | Out-Null
                    }
                }
                $liveExit = if ($liveExited) { $liveRelay.Proc.ExitCode } else { -999 }
                $liveErr = $liveRelay.ErrTask.GetAwaiter().GetResult()
            } finally {
                if ($liveRelay -and $liveRelay.Proc) {
                    if (-not $liveRelay.Proc.HasExited) { try { $liveRelay.Proc.Kill($true) } catch {} }
                    $liveRelay.Proc.Dispose()
                }
            }

            # Independent check: revoked one-time credential cannot reconnect (strictly classified)
            $reconnStarted = $false
            $reconnExited = $false
            $reconnTimedOut = $false
            $reconnForcedKill = $false
            $reconnExit = -999
            $reconnErr = ''
            $reconnRespCount = 0
            $reconnRelay = $null
            try {
                $reconnRelay = Start-LiveMcpRelay -RelayPath $relayExe -DescriptorPath $descPath1
                $reconnStarted = $true
                $reconnRespCount = @($reconnRelay.Responses).Count
                try { $reconnRelay.Proc.StandardInput.Close() } catch {}
                if ($reconnRelay.Proc.WaitForExit(8000)) {
                    $reconnExited = $true
                    $reconnExit = $reconnRelay.Proc.ExitCode
                } else {
                    $reconnTimedOut = $true
                    $reconnForcedKill = $true
                    try { $reconnRelay.Proc.Kill($true) } catch {}
                    $reconnRelay.Proc.WaitForExit(3000) | Out-Null
                }
                $reconnErr = $reconnRelay.ErrTask.GetAwaiter().GetResult()
            } finally {
                if ($reconnRelay -and $reconnRelay.Proc) { $reconnRelay.Proc.Dispose() }
            }
            $reconnClass = Classify-McpRevokedReconnect -ProcessStarted $reconnStarted -Exited $reconnExited -ExitCode $reconnExit -StdErr $reconnErr -TimedOut $reconnTimedOut -ForcedKill $reconnForcedKill -ResponseCount $reconnRespCount

            # Re-create authorization and confirm new connection works end-to-end
            $launchText2 = Create-McpGrantUi $launchText1
            $launchObj2 = $launchText2 | ConvertFrom-Json
            $descPath2 = [string]$launchObj2.args[0]
            $newRelay = Start-LiveMcpRelay -RelayPath $relayExe -DescriptorPath $descPath2
            try {
                $newEval = Test-McpHandshakeAndReadOnlyCall -ResponseLines $newRelay.Responses -ExpectedPluginId 'portable_probe'
                try { $newRelay.Proc.StandardInput.Close() } catch {}
                $newExitedClean = $newRelay.Proc.WaitForExit(8000)
                if (-not $newExitedClean) { try { $newRelay.Proc.Kill($true) } catch {}; $newRelay.Proc.WaitForExit(3000) | Out-Null }
                $newErr = $newRelay.ErrTask.GetAwaiter().GetResult()
                $recreatedOk = ($descPath2 -ne $descPath1) -and $newEval.ok -and $newExitedClean -and ($newRelay.Proc.ExitCode -eq 0) -and [string]::IsNullOrWhiteSpace($newErr)
            } finally {
                $newRelay.Proc.Dispose()
            }
            # Revoke the recreated grant too so Scenario N tests clean state
            Invoke-Btn (Await-ById $host1.Proc.Id 'McpRevoke') 'McpRevoke'
            Start-Sleep -Milliseconds 300

            $kEval = Test-McpLiveRevokeDecision -AliveBeforeRevoke $aliveBeforeRevoke -RevokeInvoked $revokeInvoked -LiveExited $liveExited -LiveExitCode $liveExit -LiveStdErr $liveErr -LiveTimedOut $timedOut -LiveForcedKill $forcedKill -ReconnectClassification $reconnClass -RecreatedSessionPassed $recreatedOk
            $kStruct = [ordered]@{
                aliveBeforeRevoke       = $aliveBeforeRevoke
                revokeInvoked           = $revokeInvoked
                liveExited              = $liveExited
                liveExitCode            = $liveExit
                liveStdErr              = $liveErr
                liveTimedOut            = $timedOut
                liveForcedKill          = $forcedKill
                disconnectClass         = $kEval.disconnectClass
                reconnStarted           = $reconnStarted
                reconnExited            = $reconnExited
                reconnExitCode          = $reconnExit
                reconnStdErr            = $reconnErr
                reconnTimedOut          = $reconnTimedOut
                reconnForcedKill        = $reconnForcedKill
                reconnRespCount         = $reconnRespCount
                reconnectClassification = $reconnClass
                recreatedOk             = $recreatedOk
                desc1                   = $descPath1
                desc2                   = $descPath2
                eval                    = $kEval
            }
            $null = Save-Log 'scenarioK-mcp-revoked.json' (($kStruct | ConvertTo-Json -Depth 5) + "`n")
            Record-Check 'scenarioK_mcp_revoked' $kEval.ok $liveExit (Save-Log 'scenarioK-mcp-revoked.log' ("aliveBeforeRevoke=$aliveBeforeRevoke`ndisconnectClass=$($kEval.disconnectClass)`nliveExit=$liveExit`nliveErr=$liveErr`nreconnClass=$reconnClass (reconnExit=$reconnExit reconnErr=$reconnErr)`nrecreatedOk=$recreatedOk (desc1=$descPath1 desc2=$descPath2)`neval=" + ($kEval | ConvertTo-Json -Compress) + "`n")) "disconnect=$($kEval.disconnectClass) reconn=$reconnClass recreated=$recreatedOk"

            # Scenarios G + H: DevTools bind controlled window -> WGC preview -> Freeze -> Template Match
            (Await-ByName $host1.Proc.Id '开发工具').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Milliseconds 400
            for ($att = 1; $att -le 3; $att++) {
                $null = [Rug5Ac02aNative]::SetWindowPos($tHwnd, [IntPtr]::Zero, 80, 120, 380, 400, 0x0040)
                $null = [Rug5Ac02aNative]::SetForegroundWindow($tHwnd)
                Start-Sleep -Milliseconds 180
                $null = [Rug5Ac02aNative]::SetForegroundWindow($mHwnd)
                Start-Sleep -Milliseconds 220
                $ch = Await-ByName $host1.Proc.Id 'Window crosshair'
                $sp = $null
                if ($ch.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$sp)) { $sp.ScrollIntoView() }
                Start-Sleep -Milliseconds 300
                $chRect = (Await-ByName $host1.Proc.Id 'Window crosshair').Current.BoundingRectangle
                [Rug5Ac02aNative]::MoveSoftware([int]($chRect.X + $chRect.Width / 2), [int]($chRect.Y + $chRect.Height / 2))
                Start-Sleep -Milliseconds 80
                [Rug5Ac02aNative]::LeftDown()
                Start-Sleep -Milliseconds 180
                $tr = New-Object Rug5Ac02aNative+RECT
                $null = [Rug5Ac02aNative]::GetWindowRect($tHwnd, [ref]$tr)
                [Rug5Ac02aNative]::MoveSoftware($tr.L + 150, $tr.T + 150)
                Start-Sleep -Milliseconds 180
                [Rug5Ac02aNative]::LeftUp()
                $swB = [Diagnostics.Stopwatch]::StartNew()
                while ($swB.Elapsed.TotalSeconds -lt 5) {
                    if ($null -ne (Find-ByName $host1.Proc.Id '已绑定，见上方窗口信息卡片')) { break }
                    Start-Sleep -Milliseconds 100
                }
                if ($null -ne (Find-ByName $host1.Proc.Id '已绑定，见上方窗口信息卡片')) { break }
            }
            $null = Await-ByName $host1.Proc.Id '已绑定，见上方窗口信息卡片' 5
            Invoke-Btn (Await-ById $host1.Proc.Id 'DevToolsTogglePreviewButton') 'Start Preview'
            Start-Sleep -Milliseconds 900
            Invoke-Btn (Await-ById $host1.Proc.Id 'DevToolsFreezeButton') 'Freeze Frame'
            Start-Sleep -Milliseconds 400
            $freezeText = (Await-ById $host1.Proc.Id 'DevToolsFreezeStatus').Current.Name
            Record-Check 'scenarioG_devtools_bind_preview_freeze' ($freezeText -match '已冻结') 0 (Save-Log 'scenarioG-devtools.log' "freeze=$freezeText`n")

            $tmplBox = Await-ById $host1.Proc.Id 'DevToolsMatchTemplatePath'
            $spT = $null
            if ($tmplBox.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$spT)) { $spT.ScrollIntoView() }
            Start-Sleep -Milliseconds 150
            $tmplBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($tmplBmpPath)
            Start-Sleep -Milliseconds 150
            $runMatchBtn = Await-ById $host1.Proc.Id 'DevToolsRunMatchButton'
            $spR = $null
            if ($runMatchBtn.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$spR)) { $spR.ScrollIntoView() }
            Start-Sleep -Milliseconds 150
            Invoke-Btn $runMatchBtn 'Run Match'
            $swM = [Diagnostics.Stopwatch]::StartNew()
            $matchStatus = ''
            while ($swM.Elapsed.TotalSeconds -lt 15) {
                $msEl = Find-ById $host1.Proc.Id 'DevToolsMatchStatus'
                if ($msEl) {
                    $matchStatus = $msEl.Current.Name
                    if ($matchStatus -match '^命中\s+\d+') { break }
                }
                Start-Sleep -Milliseconds 120
            }
            $sumEl = Find-ById $host1.Proc.Id 'DevToolsMatchSummary'
            $matchSummary = if ($sumEl) { $sumEl.Current.Name } else { '' }
            Record-Check 'scenarioH_devtools_template_match' ($matchStatus -match '^命中\s+\d+') 0 (Save-Log 'scenarioH-match.log' "status=$matchStatus`nsummary=$matchSummary`n")

            # Scenario I: Lua plugin explicit auth -> Start -> Stop
            $navCond = New-Object System.Windows.Automation.AndCondition(
                (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Portable Smoke Probe')),
                (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true))
            )
            $navEl = (Get-UiRoot $host1.Proc.Id 5).FindFirst([System.Windows.Automation.TreeScope]::Descendants, $navCond)
            if (-not $navEl) { throw "Could not find selectable nav item 'Portable Smoke Probe'" }
            $navEl.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Milliseconds 300
            function Invoke-ByNameInvokable([int]$ProcId, [string]$BtnName) {
                $swB = [Diagnostics.Stopwatch]::StartNew()
                $c = New-Object System.Windows.Automation.AndCondition(
                    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $BtnName)),
                    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::IsInvokePatternAvailableProperty, $true))
                )
                while ($swB.Elapsed.TotalSeconds -lt 15) {
                    $b = (Get-UiRoot $ProcId 5).FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c)
                    if ($b -and $b.Current.IsEnabled) {
                        $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                        return
                    }
                    Start-Sleep -Milliseconds 100
                }
                throw "Timed out waiting for invokable button '$BtnName'"
            }
            Invoke-ByNameInvokable $host1.Proc.Id 'Start portable probe'
            Invoke-ByNameInvokable $host1.Proc.Id 'Allow permissions'
            # Wait until host log confirms INIT and at least one Sleep tick executed
            $swTick = [Diagnostics.Stopwatch]::StartNew()
            while ($swTick.Elapsed.TotalSeconds -lt 10) {
                $curLines = $host1.OutLines.ToArray()
                if ((@($curLines | Where-Object { $_ -match '\[portable_probe\] INIT' }).Count -ge 1) -and
                    (@($curLines | Where-Object { $_ -match 'PluginId = portable_probe.*type=Sleep result=Success' }).Count -ge 1)) { break }
                Start-Sleep -Milliseconds 100
            }
            Invoke-ByNameInvokable $host1.Proc.Id 'Stop instance'
            $noInstAfterStop = $null -ne (Await-ByName $host1.Proc.Id '无运行实例' 15)
            # Wait briefly for Stop log lines to flush into OutLines
            $swFlush = [Diagnostics.Stopwatch]::StartNew()
            while ($swFlush.Elapsed.TotalSeconds -lt 5) {
                $curLines = $host1.OutLines.ToArray()
                if ((@($curLines | Where-Object { $_ -match '\[portable_probe\] STOP' }).Count -ge 1) -and
                    (@($curLines | Where-Object { $_ -match 'PluginId = portable_probe.*type=Stop result=Success' }).Count -ge 1)) { break }
                Start-Sleep -Milliseconds 80
            }
            $iEval = Test-LuaScenarioIHostLog -HostLogLines ($host1.OutLines.ToArray()) -PluginId 'portable_probe' -UiNoInstance $noInstAfterStop
            Record-Check 'scenarioI_lua_plugin_auth_start_stop' $iEval.ok $(if($iEval.ok){0}else{1}) (Save-Log 'scenarioI-lua.log' (($iEval | ConvertTo-Json -Depth 4) + "`n")) "inst=$($iEval.instanceId) gen=$($iEval.runGen) init=$($iEval.initCount) tick=$($iEval.tickCount) stop=$($iEval.stopCount)"

            # Scenario M: Clean close (exit 0, no orphan processes)
            $ec1 = Stop-PortableHost $host1
            $host1 = $null
            Start-Sleep -Milliseconds 300
            $orphans = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -match '^Rug\.(UI|Mcp\.Relay)$' -and $_.Path -and $_.Path.StartsWith($portableRoot, [StringComparison]::OrdinalIgnoreCase) })
            Record-Check 'scenarioM_clean_close' ($ec1 -eq 0 -and $orphans.Count -eq 0) $ec1 (Save-Log 'scenarioM-close.log' "exit=$ec1 orphans=$($orphans.Count)`n")

            # Scenario N: Restart verification (bounded wait for 无运行实例, no old instance INIT, no inherited grants)
            $descCountBeforeRestart = @(Get-ChildItem -LiteralPath $liveDesc -File -Filter '*.json' -ErrorAction SilentlyContinue).Count
            $host2 = Start-PortableHost 'live2'
            $mEl2 = Get-UiRoot $host2.Proc.Id 25
            $null = [Rug5Ac02aNative]::SetWindowPos([IntPtr]$mEl2.Current.NativeWindowHandle, [IntPtr]::Zero, 560, 120, 0, 0, 0x0041)
            $noInst2 = $null -ne (Await-ByName $host2.Proc.Id '无运行实例' 15)
            (Await-ById $host2.Proc.Id 'HostSettings').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Milliseconds 300
            $wh2 = (Await-ById $host2.Proc.Id 'WebhookStatus').Current.Name
            $mcp2 = (Await-ById $host2.Proc.Id 'McpHostIdentity').Current.Name
            $mcpCreateDisabled2 = -not (Await-ById $host2.Proc.Id 'McpCreate').Current.IsEnabled
            $ec2 = Stop-PortableHost $host2
            $host2Lines = [System.IO.File]::ReadAllLines($host2.OutFile, [System.Text.Encoding]::UTF8)
            $host2 = $null
            $reinitCount = @($host2Lines | Where-Object { $_ -match '\[portable_probe\] INIT' }).Count
            $descCountAfterRestart = @(Get-ChildItem -LiteralPath $liveDesc -File -Filter '*.json' -ErrorAction SilentlyContinue).Count
            $nOk = ($ec2 -eq 0 -and $noInst2 -and $reinitCount -eq 0 -and $wh2 -eq '未启用' -and $mcp2 -eq '尚未创建连接' -and $mcpCreateDisabled2 -and ($descCountAfterRestart -eq $descCountBeforeRestart))
            Record-Check 'scenarioN_restart_no_resurrection' $nOk $ec2 (Save-Log 'scenarioN-restart.log' "exit=$ec2 noInst=$noInst2 reinitCount=$reinitCount webhook=$wh2 mcp=$mcp2 mcpCreateDisabled=$mcpCreateDisabled2 descBefore=$descCountBeforeRestart descAfter=$descCountAfterRestart`n") "noInst=$noInst2 reinit=$reinitCount"
        } finally {
            if ($host1) { try { $null = Stop-PortableHost $host1 } catch {} }
            if ($host2) { try { $null = Stop-PortableHost $host2 } catch {} }
            if ($targetProc -and -not $targetProc.HasExited) { try { $targetProc.Kill($true) } catch {} }
        }
    }

    $summary = [ordered]@{
        unit          = '5-AC-02A'
        mode          = if ($IncludeLiveUi) { 'live-and-offline' } else { 'offline-only' }
        releaseDir    = $ReleaseDir
        extractedPath = $extractBase
        totalChecks   = $checks.Count
        passedChecks  = @($checks | Where-Object { $_.passed }).Count
        allPassed     = (@($checks | Where-Object { -not $_.passed }).Count -eq 0)
        checks        = $checks
    }
    $sumPath = Save-Log 'summary.json' (($summary | ConvertTo-Json -Depth 5) + "`n")
    Write-Output "SUMMARY passed=$($summary.passedChecks)/$($summary.totalChecks) summary=$sumPath"
    Write-Output "5-AC-02A PORTABLE VERIFY PASS"
} finally {
    if ([System.IO.Directory]::Exists($extractBase)) {
        Remove-Item -LiteralPath $extractBase -Recurse -Force -ErrorAction SilentlyContinue
    }
}
