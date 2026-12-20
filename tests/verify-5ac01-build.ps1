[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Platform = 'x64',
    [string]$RunName = '',
    [switch]$IncludePublish,
    [switch]$IncludeNegative
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class Rug5Ac01Native {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FreeLibrary(IntPtr hModule);
}
"@

$repoRoot = Split-Path -Parent $PSScriptRoot
$evidenceParent = Join-Path $repoRoot 'artifacts\5ac01-evidence\runs'
[System.IO.Directory]::CreateDirectory($evidenceParent) | Out-Null

# Atomically claim a brand-new run directory (never overwrite or delete existing evidence).
if ([string]::IsNullOrWhiteSpace($RunName)) {
    $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
    $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 6)
    $RunName = "run-$($Configuration.ToLowerInvariant())-$stamp-$suffix"
} else {
    if ($RunName -match '[\\/:\*\?"<>\|]' -or $RunName -eq '.' -or $RunName -eq '..') {
        throw "RunName must be a single safe directory name: '$RunName'"
    }
}
$runRoot = Join-Path $evidenceParent $RunName
if (-not [Rug5Ac01Native]::CreateDirectoryW($runRoot, [IntPtr]::Zero)) {
    $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
    throw "Failed to atomically create run directory '$runRoot' (Win32 error=$err). Refusing to overwrite existing evidence."
}

Write-Output "STAGE run_root config=$Configuration platform=$Platform path=$runRoot"

function Save-Log([string]$RelName, [string]$Text) {
    $dest = Join-Path $runRoot $RelName
    [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($dest)) | Out-Null
    [System.IO.File]::WriteAllText($dest, $Text, $utf8NoBom)
    return $dest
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

function Invoke-ProcessCaptured {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = $repoRoot,
        [hashtable]$EnvOverrides = @{},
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

    if ($ScrubPath) {
        $psi.Environment['PATH'] = Get-ScrubbedPath
        $psi.Environment.Remove('VCPKG_ROOT') | Out-Null
    }
    $psi.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    foreach ($k in $EnvOverrides.Keys) {
        $val = $EnvOverrides[$k]
        if ($null -eq $val) { $psi.Environment.Remove($k) | Out-Null }
        else { $psi.Environment[$k] = [string]$val }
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

function Find-MsBuildExe {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if ([System.IO.File]::Exists($vswhere)) {
        try {
            $inst = (& $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath 2>$null | Select-Object -First 1)
            if ($inst) {
                $cand = Join-Path $inst 'MSBuild\Current\Bin\amd64\MSBuild.exe'
                if ([System.IO.File]::Exists($cand)) { return $cand }
            }
        } catch {}
    }
    foreach ($root in @('C:\Program Files\Microsoft Visual Studio', 'C:\Program Files (x86)\Microsoft Visual Studio')) {
        if ([System.IO.Directory]::Exists($root)) {
            $years = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending)
            foreach ($y in $years) {
                $eds = @(Get-ChildItem -LiteralPath $y.FullName -Directory -ErrorAction SilentlyContinue)
                foreach ($ed in $eds) {
                    $cand = Join-Path $ed.FullName 'MSBuild\Current\Bin\amd64\MSBuild.exe'
                    if ([System.IO.File]::Exists($cand)) { return $cand }
                }
            }
        }
    }
    throw 'Could not locate MSBuild.exe (amd64) from Visual Studio installation.'
}

function Get-ExpectedNativeDlls([string]$Cfg) {
    if ($Cfg -eq 'Debug') {
        return @('Rug.Core.dll', 'opencv_world4d.dll', 'yaml-cppd.dll', 'libpng16d.dll', 'zd.dll', 'jpeg62.dll')
    }
    return @('Rug.Core.dll', 'opencv_world4.dll', 'yaml-cpp.dll', 'libpng16.dll', 'z.dll', 'jpeg62.dll')
}

function Get-DisallowedOppositeDlls([string]$Cfg) {
    if ($Cfg -eq 'Debug') {
        return @('opencv_world4.dll', 'yaml-cpp.dll', 'libpng16.dll', 'z.dll')
    }
    return @('opencv_world4d.dll', 'yaml-cppd.dll', 'libpng16d.dll', 'zd.dll')
}

function Test-NativeDeploymentDir {
    param(
        [Parameter(Mandatory)][string]$Dir,
        [Parameter(Mandatory)][string]$Cfg,
        [Parameter(Mandatory)][string]$Label,
        [switch]$StrictNoExtras
    )
    $expected = Get-ExpectedNativeDlls $Cfg
    $disallowed = Get-DisallowedOppositeDlls $Cfg
    $present = @(Get-ChildItem -LiteralPath $Dir -File -Filter '*.dll' | ForEach-Object { $_.Name })
    $missing = @($expected | Where-Object { $present -notcontains $_ })
    $wrongCfg = @($disallowed | Where-Object { $present -contains $_ })
    $unwanted = @($present | Where-Object { $_ -match '^Rug\.Native' -or $_ -eq 'spng.dll' -or $_ -eq 'turbojpeg.dll' })
    if ($StrictNoExtras) {
        $unwanted += @($present | Where-Object { $_ -match '^stale|^unexpected' })
    }
    $ok = ($missing.Count -eq 0 -and $wrongCfg.Count -eq 0 -and $unwanted.Count -eq 0)
    return [ordered]@{
        label      = $Label
        dir        = $Dir
        ok         = $ok
        missing    = $missing
        wrongCfg   = $wrongCfg
        unwanted   = $unwanted
        expected   = $expected
    }
}

$steps = [System.Collections.Generic.List[object]]::new()
function Add-StepResult([string]$Name, [bool]$Passed, [int]$ExitCode, [string]$LogFile, [string]$Note = '') {
    $steps.Add([ordered]@{
        name     = $Name
        passed   = $Passed
        exitCode = $ExitCode
        logFile  = $LogFile
        note     = $Note
    })
    $tag = if ($Passed) { 'PASS' } else { 'FAIL' }
    Write-Output "CHECK [$tag] $Name exit=$ExitCode $Note"
    if (-not $Passed) { throw "Verification step failed: $Name (exit=$ExitCode) $Note" }
}

# ============================================================================
# 1. Environment & SDK Policy Check
# ============================================================================
$sdkVerRes = Invoke-ProcessCaptured -FilePath 'dotnet' -Arguments @('--version') -WorkingDirectory $repoRoot
$sdkVer = $sdkVerRes.StdOut.Trim()
$sdkInfoRes = Invoke-ProcessCaptured -FilePath 'dotnet' -Arguments @('--info') -WorkingDirectory $repoRoot
$sdkInfoLog = Save-Log 'env-dotnet-info.log' $sdkInfoRes.Combined
$sdkOk = ($sdkVerRes.ExitCode -eq 0 -and $sdkVer -match '^11\.0\.\d+$')
Add-StepResult 'env_sdk_version' $sdkOk $sdkVerRes.ExitCode $sdkInfoLog "sdk=$sdkVer"

$msbuildExe = Find-MsBuildExe
$msbVerRes = Invoke-ProcessCaptured -FilePath $msbuildExe -Arguments @('-version', '-nologo') -WorkingDirectory $repoRoot
$msbuildVer = $msbVerRes.StdOut.Trim()
$vcpkgBinDir = Join-Path $repoRoot $(if ($Configuration -eq 'Debug') { 'Rug.Core\vcpkg_installed\x64-windows\debug\bin' } else { 'Rug.Core\vcpkg_installed\x64-windows\bin' })
if (-not [System.IO.Directory]::Exists($vcpkgBinDir)) {
    throw "vcpkg runtime bin directory not found: $vcpkgBinDir"
}
Write-Output "ENV sdk=$sdkVer msbuild=$msbuildVer vcpkgBin=$vcpkgBinDir"

# ============================================================================
# 2. Section 6A: Ordered Native + Managed Builds (Clean + Incremental Native)
# ============================================================================
$nativeProj = Join-Path $repoRoot 'Rug.Core\Rug.Core.vcxproj'
$natClean = Invoke-ProcessCaptured -FilePath $msbuildExe -Arguments @($nativeProj, '/t:Rebuild', "/p:Configuration=$Configuration", "/p:Platform=$Platform", '/v:minimal', '/nologo')
$natCleanLog = Save-Log 'build-native-clean.log' $natClean.Combined
Add-StepResult 'build_native_clean' ($natClean.ExitCode -eq 0) $natClean.ExitCode $natCleanLog

$natInc = Invoke-ProcessCaptured -FilePath $msbuildExe -Arguments @($nativeProj, '/t:Build', "/p:Configuration=$Configuration", "/p:Platform=$Platform", '/v:minimal', '/nologo')
$natIncLog = Save-Log 'build-native-incremental.log' $natInc.Combined
Add-StepResult 'build_native_incremental' ($natInc.ExitCode -eq 0) $natInc.ExitCode $natIncLog

$natTestsProj = Join-Path $repoRoot 'tests\Rug.Tests.vcxproj'
$natTestsBuild = Invoke-ProcessCaptured -FilePath $msbuildExe -Arguments @($natTestsProj, '/t:Build', "/p:Configuration=$Configuration", "/p:Platform=$Platform", '/v:minimal', '/nologo')
$natTestsLog = Save-Log 'build-native-tests.log' $natTestsBuild.Combined
Add-StepResult 'build_native_tests' ($natTestsBuild.ExitCode -eq 0) $natTestsBuild.ExitCode $natTestsLog

$managedBuilds = @(
    @{ Name = 'build_ui_core';     Proj = 'Rug.UI.Core\Rug.UI.Core.csproj' },
    @{ Name = 'build_cli';         Proj = 'Rug.Cli\Rug.Cli.csproj' },
    @{ Name = 'build_cli_tests';   Proj = 'Rug.Cli.Tests\Rug.Cli.Tests.csproj' },
    @{ Name = 'build_ui';          Proj = 'Rug.UI\Rug.UI.csproj' },
    @{ Name = 'build_ui_tests';    Proj = 'Rug.UI.Tests\Rug.UI.Tests.csproj' },
    @{ Name = 'build_script_tests';Proj = 'tests\Rug.UI.Core.Script.Tests\Rug.UI.Core.Script.Tests.csproj' },
    @{ Name = 'build_csharp_cabi'; Proj = 'tests\Rug.Core.CSharp.Tests\Rug.Core.CSharp.Tests.csproj' }
)
foreach ($mb in $managedBuilds) {
    $res = Invoke-ProcessCaptured -FilePath 'dotnet' -Arguments @('build', (Join-Path $repoRoot $mb.Proj), '-c', $Configuration, "-p:Platform=$Platform", '-warnaserror', '--no-restore', '--disable-build-servers', '-m:1')
    $log = Save-Log "$($mb.Name).log" $res.Combined
    Add-StepResult $mb.Name ($res.ExitCode -eq 0) $res.ExitCode $log
}

# Verify isolation builds still compile cleanly without contaminating production outputs (Release check)
if ($Configuration -eq 'Release') {
    $fixRes = Invoke-ProcessCaptured -FilePath 'dotnet' -Arguments @('build', (Join-Path $repoRoot 'Rug.UI\Rug.UI.csproj'), '-c', 'Release', '-p:Platform=x64', '-p:WebhookFixtureTrust=true', '-warnaserror', '--no-restore', '--disable-build-servers', '-m:1')
    $fixLog = Save-Log 'build-ui-fixture-isolation.log' $fixRes.Combined
    Add-StepResult 'build_ui_fixture_isolation' ($fixRes.ExitCode -eq 0) $fixRes.ExitCode $fixLog

    $lpRes = Invoke-ProcessCaptured -FilePath 'dotnet' -Arguments @('build', (Join-Path $repoRoot 'Rug.UI\Rug.UI.csproj'), '-c', 'Release', '-p:Platform=x64', '-p:HighlightLayoutProbe=true', '-warnaserror', '--no-restore', '--disable-build-servers', '-m:1')
    $lpLog = Save-Log 'build-ui-layoutprobe-isolation.log' $lpRes.Combined
    Add-StepResult 'build_ui_layoutprobe_isolation' ($lpRes.ExitCode -eq 0) $lpRes.ExitCode $lpLog
}

# ============================================================================
# 3. Native Dependency Integrity & DLL Inventory (Version + SHA-256)
# ============================================================================
$cliOutDir = Join-Path $repoRoot "Rug.Cli\bin\$Platform\$Configuration\net10.0"
$cliTestsOutDir = Join-Path $repoRoot "Rug.Cli.Tests\bin\$Platform\$Configuration\net10.0"
$uiOutDir = Join-Path $repoRoot "Rug.UI\bin\$Platform\$Configuration\net10.0-windows10.0.22621.0\win-$Platform"
$cabiOutDir = Join-Path $repoRoot "tests\Rug.Core.CSharp.Tests\bin\$Platform\$Configuration\net10.0"

$deployChecks = @(
    (Test-NativeDeploymentDir -Dir $cliOutDir      -Cfg $Configuration -Label 'Rug.Cli'),
    (Test-NativeDeploymentDir -Dir $cliTestsOutDir -Cfg $Configuration -Label 'Rug.Cli.Tests'),
    (Test-NativeDeploymentDir -Dir $uiOutDir       -Cfg $Configuration -Label 'Rug.UI'),
    (Test-NativeDeploymentDir -Dir $cabiOutDir     -Cfg $Configuration -Label 'Rug.Core.CSharp.Tests')
)
$deployOk = (@($deployChecks | Where-Object { -not $_.ok }).Count -eq 0)
$deployLog = Save-Log 'native-deployment-check.json' (($deployChecks | ConvertTo-Json -Depth 5) + "`n")
Add-StepResult 'native_deployment_integrity' $deployOk $(if ($deployOk) { 0 } else { 1 }) $deployLog

$dllInventory = @()
foreach ($dllName in (Get-ExpectedNativeDlls $Configuration)) {
    $fp = Join-Path $cliOutDir $dllName
    $fi = [System.IO.FileInfo]::new($fp)
    $ver = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($fp).FileVersion
    $hash = (Get-FileHash -Algorithm SHA256 -Path $fp).Hash.ToLowerInvariant()
    $src = if ($dllName -eq 'Rug.Core.dll') { "x64/$Configuration/Rug.Core.dll" } else { $(if ($Configuration -eq 'Debug') { "Rug.Core/vcpkg_installed/x64-windows/debug/bin/$dllName" } else { "Rug.Core/vcpkg_installed/x64-windows/bin/$dllName" }) }
    $dllInventory += [ordered]@{
        name        = $dllName
        source      = $src
        sizeBytes   = [long]$fi.Length
        fileVersion = if ($ver) { $ver } else { '' }
        sha256      = $hash
    }
}
$null = Save-Log 'dll-inventory.json' (($dllInventory | ConvertTo-Json -Depth 4) + "`n")

# ============================================================================
# 4. Section 6B: Scrubbed-PATH Functional Verification + Loaded Module Probe
# ============================================================================
$pwshExe = 'C:\Program Files\PowerShell\7\pwsh.exe'

# Probe actual loaded module paths from Rug.Cli output dir under scrubbed PATH
$probeCmd = '$dll = "' + (Join-Path $cliOutDir 'Rug.Core.dll') + '"; Add-Type -TypeDefinition "using System; using System.Runtime.InteropServices; public static class P { [DllImport(""kernel32.dll"", CharSet=CharSet.Unicode, SetLastError=true)] public static extern IntPtr LoadLibraryExW(string p, IntPtr h, uint f); }"; $h = [P]::LoadLibraryExW($dll, [IntPtr]::Zero, 0x00001100); if ($h -eq [IntPtr]::Zero) { throw "LoadLibraryExW failed err=" + [Runtime.InteropServices.Marshal]::GetLastWin32Error() }; [Diagnostics.Process]::GetCurrentProcess().Modules | Where-Object { $_.ModuleName -match "^(Rug\.Core|opencv|yaml|libpng|z|jpeg)" } | Sort-Object ModuleName | ForEach-Object { Write-Output ($_.ModuleName + "=" + $_.FileName) }'
$probeRes = Invoke-ProcessCaptured -FilePath $pwshExe -Arguments @('-NoProfile', '-NonInteractive', '-Command', $probeCmd) -ScrubPath
$probeLog = Save-Log 'loaded-dll-paths.log' $probeRes.Combined
$probeLines = @($probeRes.StdOut -split "`r?`n" | Where-Object { $_ -match '=' })
$allFromCliDir = ($probeLines.Count -ge 6) -and (@($probeLines | Where-Object { -not $_.Split('=', 2)[1].StartsWith($cliOutDir, [System.StringComparison]::OrdinalIgnoreCase) }).Count -eq 0)
Add-StepResult 'loaded_dll_source_probe' ($probeRes.ExitCode -eq 0 -and $allFromCliDir) $probeRes.ExitCode $probeLog "loaded=$($probeLines.Count)"

# Native C++ capture contract test (Rug.Tests.exe capture) + C# C-ABI visual match test (--visual-only)
$cppTestsRes = Invoke-ProcessCaptured -FilePath (Join-Path $repoRoot "x64\$Configuration\Rug.Tests.exe") -Arguments @('capture') -ScrubPath
$cppTestsLog = Save-Log 'test-native-cpp-capture.log' $cppTestsRes.Combined
Add-StepResult 'test_native_cpp_capture' ($cppTestsRes.ExitCode -eq 0) $cppTestsRes.ExitCode $cppTestsLog

$csCabiRes = Invoke-ProcessCaptured -FilePath (Join-Path $cabiOutDir 'Rug.Core.CSharp.Tests.exe') -Arguments @('--visual-only') -ScrubPath
$csCabiLog = Save-Log 'test-native-csharp-visual.log' $csCabiRes.Combined
Add-StepResult 'test_native_csharp_visual' ($csCabiRes.ExitCode -eq 0) $csCabiRes.ExitCode $csCabiLog

# Rug.Cli.Tests (scrubbed PATH, zero manual vcpkg PATH)
$cliTestsRes = Invoke-ProcessCaptured -FilePath (Join-Path $cliTestsOutDir 'Rug.Cli.Tests.exe') -ScrubPath
$cliTestsLog = Save-Log 'test-cli-tests.log' $cliTestsRes.Combined
Add-StepResult 'test_cli_tests' ($cliTestsRes.ExitCode -eq 0) $cliTestsRes.ExitCode $cliTestsLog

# VerifyVisionCli.ps1, VerifyCli.ps1, VerifyTraceCli.ps1
foreach ($psTest in @(
    @{ Name = 'test_verify_vision_cli'; Script = 'Rug.Cli.Tests\VerifyVisionCli.ps1' },
    @{ Name = 'test_verify_cli';        Script = 'Rug.Cli.Tests\VerifyCli.ps1' },
    @{ Name = 'test_verify_trace_cli';  Script = 'Rug.Cli.Tests\VerifyTraceCli.ps1' }
)) {
    $r = Invoke-ProcessCaptured -FilePath $pwshExe -Arguments @('-NoProfile', '-NonInteractive', '-File', (Join-Path $repoRoot $psTest.Script), '-Configuration', $Configuration, '-Platform', $Platform) -ScrubPath
    $l = Save-Log "$($psTest.Name).log" $r.Combined
    Add-StepResult $psTest.Name ($r.ExitCode -eq 0) $r.ExitCode $l
}

# Rug.UI.Tests
$uiTestsExe = Join-Path $repoRoot "Rug.UI.Tests\bin\$Platform\$Configuration\net10.0\Rug.UI.Tests.exe"
$uiTestsRes = Invoke-ProcessCaptured -FilePath $uiTestsExe -ScrubPath
$uiTestsLog = Save-Log 'test-ui-tests.log' $uiTestsRes.Combined
Add-StepResult 'test_ui_tests' ($uiTestsRes.ExitCode -eq 0) $uiTestsRes.ExitCode $uiTestsLog

# Script.Tests suites
$scriptTestsExe = Join-Path $repoRoot "tests\Rug.UI.Core.Script.Tests\bin\$Platform\$Configuration\net10.0\Rug.UI.Core.Script.Tests.exe"
foreach ($flag in @('--recovery-tests', '--observation-tests', '--observed-click-tests', '--plugin-update-tests')) {
    $safe = $flag.TrimStart('-').Replace('-', '_')
    $r = Invoke-ProcessCaptured -FilePath $scriptTestsExe -Arguments @($flag) -ScrubPath
    $l = Save-Log "test-script-$safe.log" $r.Combined
    Add-StepResult "test_script_$safe" ($r.ExitCode -eq 0) $r.ExitCode $l
}

# ============================================================================
# 5. Section 6C: Formal Release x64 Publish & Isolated Execution
# ============================================================================
if ($IncludePublish -and $Configuration -eq 'Release') {
    $pubCliBuild = Join-Path $runRoot 'publish\cli-build'
    $pubCliNoBuild = Join-Path $runRoot 'publish\cli-nobuild'
    $pubUiBuild = Join-Path $runRoot 'publish\ui-build'
    $pubUiNoBuild = Join-Path $runRoot 'publish\ui-nobuild'

    $r1 = Invoke-ProcessCaptured -FilePath 'dotnet' -Arguments @('publish', (Join-Path $repoRoot 'Rug.Cli\Rug.Cli.csproj'), '-c', 'Release', '-p:Platform=x64', '-o', $pubCliBuild, '--no-restore', '--disable-build-servers', '-m:1')
    Add-StepResult 'publish_cli_build' ($r1.ExitCode -eq 0) $r1.ExitCode (Save-Log 'publish-cli-build.log' $r1.Combined)

    $r2 = Invoke-ProcessCaptured -FilePath 'dotnet' -Arguments @('publish', (Join-Path $repoRoot 'Rug.Cli\Rug.Cli.csproj'), '-c', 'Release', '-p:Platform=x64', '--no-build', '-o', $pubCliNoBuild, '--disable-build-servers', '-m:1')
    Add-StepResult 'publish_cli_nobuild' ($r2.ExitCode -eq 0) $r2.ExitCode (Save-Log 'publish-cli-nobuild.log' $r2.Combined)

    $r3 = Invoke-ProcessCaptured -FilePath 'dotnet' -Arguments @('publish', (Join-Path $repoRoot 'Rug.UI\Rug.UI.csproj'), '-c', 'Release', '-p:Platform=x64', '-o', $pubUiBuild, '--no-restore', '--disable-build-servers', '-m:1')
    Add-StepResult 'publish_ui_build' ($r3.ExitCode -eq 0) $r3.ExitCode (Save-Log 'publish-ui-build.log' $r3.Combined)

    $r4 = Invoke-ProcessCaptured -FilePath 'dotnet' -Arguments @('publish', (Join-Path $repoRoot 'Rug.UI\Rug.UI.csproj'), '-c', 'Release', '-p:Platform=x64', '--no-build', '-o', $pubUiNoBuild, '--disable-build-servers', '-m:1')
    Add-StepResult 'publish_ui_nobuild' ($r4.ExitCode -eq 0) $r4.ExitCode (Save-Log 'publish-ui-nobuild.log' $r4.Combined)

    # Verify RUG5C03 probe publish guard remains enforced
    $pubProbeDir = Join-Path $runRoot 'publish\ui-probe-blocked'
    $rGuard = Invoke-ProcessCaptured -FilePath 'dotnet' -Arguments @('publish', (Join-Path $repoRoot 'Rug.UI\Rug.UI.csproj'), '-c', 'Release', '-p:Platform=x64', '-p:HighlightLayoutProbe=true', '--no-build', '-o', $pubProbeDir, '--disable-build-servers', '-m:1')
    $guardOk = ($rGuard.ExitCode -ne 0 -and $rGuard.Combined -match 'RUG5C03' -and -not [System.IO.Directory]::Exists($pubProbeDir))
    Add-StepResult 'publish_guard_rug5c03' $guardOk $rGuard.ExitCode (Save-Log 'publish-guard-rug5c03.log' $rGuard.Combined)

    # Verify formal published Rug.UI.dll contains neither test trust nor layout probe markers
    $uiDllBytes = [System.IO.File]::ReadAllBytes((Join-Path $pubUiBuild 'Rug.UI.dll'))
    $uiAscii = [System.Text.Encoding]::ASCII.GetString($uiDllBytes)
    $uiUtf16 = [System.Text.Encoding]::Unicode.GetString($uiDllBytes)
    $cleanFormal = ($uiAscii -notmatch 'RUG_WEBHOOK_TEST_CERT_SHA256|RUG_HIGHLIGHT_LAYOUT_PROBE_OUT|RunHighlightLayoutProbeAsync') -and
                   ($uiUtf16 -notmatch 'RUG_WEBHOOK_TEST_CERT_SHA256|RUG_HIGHLIGHT_LAYOUT_PROBE_OUT|RunHighlightLayoutProbeAsync')
    Add-StepResult 'publish_ui_clean_markers' $cleanFormal $(if ($cleanFormal) { 0 } else { 1 }) (Save-Log 'publish-ui-clean-markers.log' "cleanFormal=$cleanFormal`n")

    # Verify published dirs native DLL integrity
    foreach ($pd in @(
        @{ Name = 'publish_cli_build_deps';   Dir = $pubCliBuild },
        @{ Name = 'publish_cli_nobuild_deps'; Dir = $pubCliNoBuild },
        @{ Name = 'publish_ui_build_deps';    Dir = $pubUiBuild },
        @{ Name = 'publish_ui_nobuild_deps';  Dir = $pubUiNoBuild }
    )) {
        $chk = Test-NativeDeploymentDir -Dir $pd.Dir -Cfg 'Release' -Label $pd.Name
        Add-StepResult $pd.Name $chk.ok $(if ($chk.ok) { 0 } else { 1 }) (Save-Log "$($pd.Name).json" (($chk | ConvertTo-Json -Depth 4) + "`n"))
    }

    # Copy published CLI to an independent temp directory outside repo and execute real commands
    $isoCliDir = Join-Path ([System.IO.Path]::GetTempPath()) ("rug-5ac01-iso-cli-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    [System.IO.Directory]::CreateDirectory($isoCliDir) | Out-Null
    try {
        Copy-Item -Path (Join-Path $pubCliBuild '*') -Destination $isoCliDir -Recurse -Force
        $isoExe = Join-Path $isoCliDir 'rug.exe'
        $pVal = Invoke-ProcessCaptured -FilePath $isoExe -Arguments @('plugin', 'validate', (Join-Path $repoRoot 'samples\calculator-recovery\plugin'), '--json') -WorkingDirectory $isoCliDir -ScrubPath
        Add-StepResult 'publish_iso_plugin_validate' ($pVal.ExitCode -eq 0 -and ($pVal.StdOut | ConvertFrom-Json).ok -eq $true) $pVal.ExitCode (Save-Log 'publish-iso-plugin-validate.log' $pVal.Combined)

        $tVal = Invoke-ProcessCaptured -FilePath $isoExe -Arguments @('trace', 'inspect', '--root', (Join-Path $repoRoot 'tests\samples\execution-trace'), '--session', '24965bef-6638-4ff3-b61a-1ee030bc0b39', '--trace', '10c54170-f37a-4923-b3b6-12109863cdad', '--json') -WorkingDirectory $isoCliDir -ScrubPath
        Add-StepResult 'publish_iso_trace_inspect' ($tVal.ExitCode -eq 0 -and ($tVal.StdOut | ConvertFrom-Json).readStatus -eq 'Valid') $tVal.ExitCode (Save-Log 'publish-iso-trace-inspect.log' $tVal.Combined)

        $vImg = Join-Path $repoRoot 'samples\calculator-recovery\plugin\display_0.png'
        $vVal = Invoke-ProcessCaptured -FilePath $isoExe -Arguments @('vision', 'match', '--image', $vImg, '--template', $vImg, '--threshold', '0.99', '--json') -WorkingDirectory $isoCliDir -ScrubPath
        $vParsed = if ($vVal.ExitCode -eq 0) { $vVal.StdOut | ConvertFrom-Json } else { $null }
        Add-StepResult 'publish_iso_vision_match' ($vVal.ExitCode -eq 0 -and $null -ne $vParsed -and $vParsed.ok -eq $true -and $vParsed.result -eq 'Matched') $vVal.ExitCode (Save-Log 'publish-iso-vision-match.log' $vVal.Combined)
    } finally {
        if ([System.IO.Directory]::Exists($isoCliDir)) { Remove-Item -LiteralPath $isoCliDir -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# ============================================================================
# 6. Section 6D: Negative Verification (Isolated Copies Only)
# ============================================================================
if ($IncludeNegative) {
    $negRoot = Join-Path $runRoot 'negative'
    [System.IO.Directory]::CreateDirectory($negRoot) | Out-Null
    $vImg = Join-Path $repoRoot 'samples\calculator-recovery\plugin\display_0.png'
    $opencvDll = if ($Configuration -eq 'Debug') { 'opencv_world4d.dll' } else { 'opencv_world4.dll' }
    $transDll = if ($Configuration -eq 'Debug') { 'zd.dll' } else { 'z.dll' }
    $oppDll = if ($Configuration -eq 'Debug') { 'opencv_world4.dll' } else { 'opencv_world4d.dll' }

    function New-IsoCliCopy([string]$CaseName) {
        $d = Join-Path $negRoot $CaseName
        [System.IO.Directory]::CreateDirectory($d) | Out-Null
        Copy-Item -Path (Join-Path $cliOutDir '*') -Destination $d -Recurse -Force
        return $d
    }

    # Neg 1: Missing Rug.Core.dll
    $d1 = New-IsoCliCopy 'neg1-missing-rugcore'
    Remove-Item -LiteralPath (Join-Path $d1 'Rug.Core.dll') -Force
    $c1 = Test-NativeDeploymentDir -Dir $d1 -Cfg $Configuration -Label 'neg1'
    $r1 = Invoke-ProcessCaptured -FilePath (Join-Path $d1 'rug.exe') -Arguments @('vision', 'match', '--image', $vImg, '--template', $vImg, '--json') -WorkingDirectory $d1 -ScrubPath
    Add-StepResult 'negative_1_missing_rugcore' ((-not $c1.ok) -and $r1.ExitCode -eq 3) $r1.ExitCode (Save-Log 'neg1-missing-rugcore.log' $r1.Combined) "checkMissing=$($c1.missing -join ',')"

    # Neg 2: Missing key OpenCV DLL
    $d2 = New-IsoCliCopy 'neg2-missing-opencv'
    Remove-Item -LiteralPath (Join-Path $d2 $opencvDll) -Force
    $c2 = Test-NativeDeploymentDir -Dir $d2 -Cfg $Configuration -Label 'neg2'
    $r2 = Invoke-ProcessCaptured -FilePath (Join-Path $d2 'rug.exe') -Arguments @('vision', 'match', '--image', $vImg, '--template', $vImg, '--json') -WorkingDirectory $d2 -ScrubPath
    Add-StepResult 'negative_2_missing_opencv' ((-not $c2.ok) -and $r2.ExitCode -eq 3) $r2.ExitCode (Save-Log 'neg2-missing-opencv.log' $r2.Combined) "checkMissing=$($c2.missing -join ',')"

    # Neg 3: Missing transitive dependency (zd.dll / z.dll)
    $d3 = New-IsoCliCopy 'neg3-missing-transitive'
    Remove-Item -LiteralPath (Join-Path $d3 $transDll) -Force
    $c3 = Test-NativeDeploymentDir -Dir $d3 -Cfg $Configuration -Label 'neg3'
    $r3 = Invoke-ProcessCaptured -FilePath (Join-Path $d3 'rug.exe') -Arguments @('vision', 'match', '--image', $vImg, '--template', $vImg, '--json') -WorkingDirectory $d3 -ScrubPath
    Add-StepResult 'negative_3_missing_transitive' ((-not $c3.ok) -and $r3.ExitCode -eq 3) $r3.ExitCode (Save-Log 'neg3-missing-transitive.log' $r3.Combined) "checkMissing=$($c3.missing -join ',')"

    # Neg 4: Debug/Release dependency mismatch (replace opencv_world4[d].dll with opposite config)
    $d4 = New-IsoCliCopy 'neg4-config-mismatch'
    Remove-Item -LiteralPath (Join-Path $d4 $opencvDll) -Force
    [System.IO.File]::WriteAllBytes((Join-Path $d4 $oppDll), [byte[]]@(0x4D, 0x5A))
    $c4 = Test-NativeDeploymentDir -Dir $d4 -Cfg $Configuration -Label 'neg4'
    $r4 = Invoke-ProcessCaptured -FilePath (Join-Path $d4 'rug.exe') -Arguments @('vision', 'match', '--image', $vImg, '--template', $vImg, '--json') -WorkingDirectory $d4 -ScrubPath
    Add-StepResult 'negative_4_config_mismatch' ((-not $c4.ok) -and $c4.wrongCfg.Count -gt 0 -and $r4.ExitCode -eq 3) $r4.ExitCode (Save-Log 'neg4-config-mismatch.log' $r4.Combined) "wrongCfg=$($c4.wrongCfg -join ',')"

    # Neg 5: Extraneous / stale DLL in output dir
    $d5 = New-IsoCliCopy 'neg5-extraneous-dll'
    [System.IO.File]::WriteAllBytes((Join-Path $d5 'Rug.NativeKeyboardHook.dll'), [byte[]]@(0x4D, 0x5A))
    $c5 = Test-NativeDeploymentDir -Dir $d5 -Cfg $Configuration -Label 'neg5' -StrictNoExtras
    Add-StepResult 'negative_5_extraneous_dll' ((-not $c5.ok) -and $c5.unwanted.Count -gt 0) $(if (-not $c5.ok) { 0 } else { 1 }) (Save-Log 'neg5-extraneous-dll.json' (($c5 | ConvertTo-Json -Depth 4) + "`n")) "unwanted=$($c5.unwanted -join ',')"
}

$summary = [ordered]@{
    unit           = '5-AC-01'
    configuration  = $Configuration
    platform       = $Platform
    runName        = $RunName
    runRoot        = $runRoot
    sdkVersion     = $sdkVer
    msbuildVersion = $msbuildVer
    totalChecks    = $steps.Count
    passedChecks   = @($steps | Where-Object { $_.passed }).Count
    allPassed      = (@($steps | Where-Object { -not $_.passed }).Count -eq 0)
    dllInventory   = $dllInventory
    steps          = $steps
}
$summaryPath = Save-Log 'summary.json' (($summary | ConvertTo-Json -Depth 6) + "`n")
Write-Output "SUMMARY config=$Configuration passed=$($summary.passedChecks)/$($summary.totalChecks) summary=$summaryPath"
Write-Output "5-AC-01 VERIFY PASS ($Configuration/$Platform)"
