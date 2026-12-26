[CmdletBinding()]
param(
    [ValidateSet('win-x64')]
    [string]$Runtime = 'win-x64',
    [string]$OutputRoot = '',
    [string]$ReleaseTag = '',
    [string]$SamplesSourceRoot = '',
    [switch]$NoRestore,
    [switch]$Force,
    [switch]$SimulateFailureAfterStage
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
$platform = 'x64'
$configuration = 'Release'
$productVersion = '1.0.0'

# 1. Check required environment & toolchain
function Invoke-Captured {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = $repoRoot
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

function Find-VsRoot {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if ([System.IO.File]::Exists($vswhere)) {
        try {
            $inst = (& $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath 2>$null | Select-Object -First 1)
            if ($inst -and [System.IO.Directory]::Exists($inst)) { return $inst }
        } catch {}
    }
    foreach ($root in @('C:\Program Files\Microsoft Visual Studio', 'C:\Program Files (x86)\Microsoft Visual Studio')) {
        if ([System.IO.Directory]::Exists($root)) {
            $years = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending)
            foreach ($y in $years) {
                $eds = @(Get-ChildItem -LiteralPath $y.FullName -Directory -ErrorAction SilentlyContinue)
                foreach ($ed in $eds) {
                    if ([System.IO.File]::Exists((Join-Path $ed.FullName 'MSBuild\Current\Bin\amd64\MSBuild.exe'))) {
                        return $ed.FullName
                    }
                }
            }
        }
    }
    throw 'Could not locate Visual Studio / MSBuild (amd64) installation.'
}

function Find-VcRedistCrtDir([string]$VsRoot) {
    $redistBase = Join-Path $VsRoot 'VC\Redist\MSVC'
    if (-not [System.IO.Directory]::Exists($redistBase)) { return '' }
    $vers = @(Get-ChildItem -LiteralPath $redistBase -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending)
    foreach ($v in $vers) {
        $x64Dir = Join-Path $v.FullName 'x64'
        if (-not [System.IO.Directory]::Exists($x64Dir)) { continue }
        $crt = Get-ChildItem -LiteralPath $x64Dir -Directory -Filter 'Microsoft.VC*.CRT' -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch 'debug_nonredist' } |
            Sort-Object Name -Descending |
            Select-Object -First 1
        if ($crt -and [System.IO.File]::Exists((Join-Path $crt.FullName 'vcruntime140.dll'))) {
            return $crt.FullName
        }
    }
    return ''
}

function Get-Sha256Lower([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

$sdkRes = Invoke-Captured -FilePath 'dotnet' -Arguments @('--version')
if ($sdkRes.ExitCode -ne 0) { throw "dotnet --version failed: $($sdkRes.Combined)" }
$sdkVersion = $sdkRes.StdOut.Trim()

$gitRes = Invoke-Captured -FilePath 'git' -Arguments @('rev-parse', '--short', 'HEAD')
$gitCommit = if ($gitRes.ExitCode -eq 0) { $gitRes.StdOut.Trim() } else { 'nogit' }
$gitFullRes = Invoke-Captured -FilePath 'git' -Arguments @('rev-parse', 'HEAD')
$gitCommitFull = if ($gitFullRes.ExitCode -eq 0) { $gitFullRes.StdOut.Trim() } else { 'nogit' }

$vsRoot = Find-VsRoot
$msbuildExe = Join-Path $vsRoot 'MSBuild\Current\Bin\amd64\MSBuild.exe'
$msbVerRes = Invoke-Captured -FilePath $msbuildExe -Arguments @('-version', '-nologo')
$msbuildVersion = $msbVerRes.StdOut.Trim()
$vcRedistDir = Find-VcRedistCrtDir $vsRoot
if ([string]::IsNullOrWhiteSpace($vcRedistDir)) {
    throw "Official Visual C++ x64 Release CRT redistributable directory not found under '$vsRoot\VC\Redist\MSVC'."
}

$releasesRoot = if ([string]::IsNullOrWhiteSpace($OutputRoot)) { Join-Path $repoRoot 'artifacts\releases' } else { [System.IO.Path]::GetFullPath($OutputRoot) }
[System.IO.Directory]::CreateDirectory($releasesRoot) | Out-Null

$releaseDirName = if ([string]::IsNullOrWhiteSpace($ReleaseTag)) { "$productVersion-$gitCommit-$Runtime" } else { $ReleaseTag }
if ($releaseDirName -match '[\\/:\*\?"<>\|]' -or $releaseDirName -eq '.' -or $releaseDirName -eq '..') {
    throw "Invalid ReleaseTag: '$releaseDirName'"
}
$finalReleaseDir = Join-Path $releasesRoot $releaseDirName
if ([System.IO.Directory]::Exists($finalReleaseDir) -and -not $Force) {
    throw "Release directory already exists: '$finalReleaseDir'. Use -Force to atomically replace after a verified build, or specify -ReleaseTag."
}

$stageRoot = Join-Path $releasesRoot ('.staging-' + [Guid]::NewGuid().ToString('N'))
$portableName = "Rug-$productVersion-$Runtime"
$portableDir = Join-Path $stageRoot $portableName
$cliStageDir = Join-Path $portableDir 'cli'
$relayStageDir = Join-Path $portableDir 'mcp-relay'
$samplesStageDir = Join-Path $portableDir 'samples'
[System.IO.Directory]::CreateDirectory($portableDir) | Out-Null

Write-Output "PUBLISH_START version=$productVersion commit=$gitCommit runtime=$Runtime sdk=$sdkVersion msbuild=$msbuildVersion"
Write-Output "PUBLISH_STAGE $stageRoot"

try {
    # 2. Build Native Rug.Core (Release|x64) -> deploys exact Release vcpkg DLLs + Rug.Core.runtime-deps.txt
    $nativeProj = Join-Path $repoRoot 'Rug.Core\Rug.Core.vcxproj'
    $natRes = Invoke-Captured -FilePath $msbuildExe -Arguments @($nativeProj, '/t:Rebuild', '/p:Configuration=Release', '/p:Platform=x64', '/v:minimal', '/nologo')
    if ($natRes.ExitCode -ne 0) { throw "Native Rug.Core Release|x64 build failed (exit=$($natRes.ExitCode)):`n$($natRes.Combined)" }
    Write-Output 'STAGE native_core_built'

    $restoreArgs = if ($NoRestore) { @('--no-restore') } else { @() }

    # 3. Publish Rug.UI (formal Release x64 self-contained; explicitly NO WebhookFixtureTrust / HighlightLayoutProbe)
    $uiProj = Join-Path $repoRoot 'Rug.UI\Rug.UI.csproj'
    $uiRes = Invoke-Captured -FilePath 'dotnet' -Arguments (@(
        'publish', $uiProj,
        '-c', 'Release', '-p:Platform=x64',
        '-p:RuntimeIdentifier=win-x64', '-p:SelfContained=true', '-p:WindowsAppSDKSelfContained=true',
        '-p:WebhookFixtureTrust=false', '-p:HighlightLayoutProbe=false',
        '-o', $portableDir, '--disable-build-servers', '-m:1'
    ) + $restoreArgs)
    if ($uiRes.ExitCode -ne 0) { throw "Rug.UI publish failed (exit=$($uiRes.ExitCode)):`n$($uiRes.Combined)" }
    Write-Output 'STAGE ui_published'

    # 4. Publish Rug.Cli (formal Release win-x64 self-contained) into cli/
    $cliProj = Join-Path $repoRoot 'Rug.Cli\Rug.Cli.csproj'
    $cliRes = Invoke-Captured -FilePath 'dotnet' -Arguments (@(
        'publish', $cliProj,
        '-c', 'Release', '-p:Platform=x64',
        '-r', 'win-x64', '--self-contained', 'true',
        '-o', $cliStageDir, '--disable-build-servers', '-m:1'
    ) + $restoreArgs)
    if ($cliRes.ExitCode -ne 0) { throw "Rug.Cli self-contained publish failed (exit=$($cliRes.ExitCode)):`n$($cliRes.Combined)" }
    Write-Output 'STAGE cli_published'

    # 5. Replace framework-dependent mcp-relay/ with formal self-contained win-x64 Rug.Mcp.Relay publish
    if ([System.IO.Directory]::Exists($relayStageDir)) {
        Remove-Item -LiteralPath $relayStageDir -Recurse -Force
    }
    $relayProj = Join-Path $repoRoot 'Rug.Mcp.Relay\Rug.Mcp.Relay.csproj'
    $relayRes = Invoke-Captured -FilePath 'dotnet' -Arguments (@(
        'publish', $relayProj,
        '-c', 'Release', '-p:Platform=x64',
        '-r', 'win-x64', '--self-contained', 'true',
        '-o', $relayStageDir, '--disable-build-servers', '-m:1'
    ) + $restoreArgs)
    if ($relayRes.ExitCode -ne 0) { throw "Rug.Mcp.Relay self-contained publish failed (exit=$($relayRes.ExitCode)):`n$($relayRes.Combined)" }
    Write-Output 'STAGE mcp_relay_published'

    # 6. Deploy official Microsoft Release VC++ CRT redistributable DLLs (app-local) next to Rug.Core.dll
    $vcCrtDlls = @('vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'concrt140.dll')
    foreach ($crtName in $vcCrtDlls) {
        $srcCrt = Join-Path $vcRedistDir $crtName
        if (-not [System.IO.File]::Exists($srcCrt)) {
            throw "Required VC++ redistributable DLL missing: $srcCrt"
        }
        Copy-Item -LiteralPath $srcCrt -Destination (Join-Path $portableDir $crtName) -Force
        Copy-Item -LiteralPath $srcCrt -Destination (Join-Path $cliStageDir $crtName) -Force
    }
    Write-Output "STAGE vc_redist_deployed source=$vcRedistDir"

    # 7. Package samples using strict explicit allowlists (NO wildcard copies, NO symlinks/reparse points,
    #    NO undeclared or hidden files; NOT auto-loaded, NOT auto-authorized).
    $samplesBase = if ([string]::IsNullOrWhiteSpace($SamplesSourceRoot)) { Join-Path $repoRoot 'samples' } else { [System.IO.Path]::GetFullPath($SamplesSourceRoot) }
    $sampleAllowlists = [ordered]@{
        'calculator-minimal'  = @(
            'README.md',
            'plugin/manifest.json',
            'plugin/main.lua',
            'plugin/ui.json',
            'plugin/display_0.png',
            'plugin/display_7.png',
            'plugin/key_7.png'
        )
        'calculator-recovery' = @(
            'README.md',
            'plugin/manifest.json',
            'plugin/main.lua',
            'plugin/ui.json',
            'plugin/recovery.json',
            'plugin/display_0.png',
            'plugin/display_7.png',
            'plugin/key_7.png'
        )
    }

    function Assert-NoReparsePointInPath([string]$RootDir, [string]$TargetPath) {
        $rootNorm = [System.IO.Path]::GetFullPath($RootDir).TrimEnd('\')
        $cur = [System.IO.Path]::GetFullPath($TargetPath).TrimEnd('\')
        if (-not $cur.Equals($rootNorm, [StringComparison]::OrdinalIgnoreCase) -and
            -not $cur.StartsWith($rootNorm + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Sample path escapes allowed sample root '$rootNorm': '$cur'"
        }
        while ($true) {
            if ([System.IO.File]::Exists($cur) -or [System.IO.Directory]::Exists($cur)) {
                $attrs = [System.IO.File]::GetAttributes($cur)
                if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw "Symbolic link or reparse point is forbidden in sample release input: '$cur'"
                }
            }
            if ($cur.Equals($rootNorm, [StringComparison]::OrdinalIgnoreCase)) { break }
            $parent = [System.IO.Path]::GetDirectoryName($cur)
            if ([string]::IsNullOrEmpty($parent) -or $parent -eq $cur) { break }
            $cur = $parent
        }
    }

    $expectedSampleRelSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($sampleName in $sampleAllowlists.Keys) {
        $srcSampleRoot = Join-Path $samplesBase $sampleName
        if (-not [System.IO.Directory]::Exists($srcSampleRoot)) {
            throw "Required sample source directory missing: '$srcSampleRoot'"
        }
        Assert-NoReparsePointInPath $samplesBase $srcSampleRoot

        foreach ($relFile in $sampleAllowlists[$sampleName]) {
            $srcFile = Join-Path $srcSampleRoot ($relFile.Replace('/', '\'))
            if (-not [System.IO.File]::Exists($srcFile)) {
                throw "Required allowlisted sample file missing: '$srcFile'"
            }
            Assert-NoReparsePointInPath $srcSampleRoot $srcFile
            $dstFile = Join-Path (Join-Path $samplesStageDir $sampleName) ($relFile.Replace('/', '\'))
            [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($dstFile)) | Out-Null
            [System.IO.File]::Copy($srcFile, $dstFile, $true)
            $null = $expectedSampleRelSet.Add("samples/$sampleName/$relFile")
        }
    }

    # Verify staged samples/ (including hidden & system files via EnumerateFiles) matches exact allowlist
    $stagedSampleFiles = @([System.IO.Directory]::EnumerateFiles($samplesStageDir, '*', [System.IO.SearchOption]::AllDirectories))
    if ($stagedSampleFiles.Count -ne $expectedSampleRelSet.Count) {
        throw "Staged samples file count mismatch: expected=$($expectedSampleRelSet.Count) actual=$($stagedSampleFiles.Count)"
    }
    foreach ($sf in $stagedSampleFiles) {
        $rel = [System.IO.Path]::GetRelativePath($portableDir, $sf).Replace('\', '/')
        if (-not $expectedSampleRelSet.Contains($rel)) {
            throw "Undeclared sample file detected in stage: '$rel'"
        }
    }
    Write-Output "STAGE samples_packaged count=$($stagedSampleFiles.Count)"

    # 7b. Package unified end-user and plugin-development documentation using strict allowlist
    #     (reuses docs/user and docs/plugin-development directly; no dev/phase5 internal docs).
    $docsStageDir = Join-Path $portableDir 'docs'
    $docAllowlist = @(
        'user/QuickStart.md',
        'user/PluginManagement.md',
        'user/Permissions.md',
        'user/Recovery.md',
        'user/Troubleshooting.md',
        'plugin-development/GettingStarted.md',
        'plugin-development/PluginStructure.md',
        'plugin-development/Manifest.md',
        'plugin-development/LuaAPI.md',
        'plugin-development/UI.md',
        'plugin-development/Vision.md',
        'plugin-development/Input.md',
        'plugin-development/Debugging.md',
        'plugin-development/Recovery.md',
        'plugin-development/CLI.md',
        'plugin-development/Examples.md',
        'plugin-development/AI_AGENT_GUIDE.md'
    )
    $docsSourceRoot = Join-Path $repoRoot 'docs'
    Assert-NoReparsePointInPath $repoRoot $docsSourceRoot
    $expectedDocRelSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($relDoc in $docAllowlist) {
        $srcDoc = Join-Path $docsSourceRoot ($relDoc.Replace('/', '\'))
        if (-not [System.IO.File]::Exists($srcDoc)) {
            throw "Required allowlisted documentation file missing: '$srcDoc'"
        }
        Assert-NoReparsePointInPath $docsSourceRoot $srcDoc
        $dstDoc = Join-Path $docsStageDir ($relDoc.Replace('/', '\'))
        [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($dstDoc)) | Out-Null
        [System.IO.File]::Copy($srcDoc, $dstDoc, $true)
        $null = $expectedDocRelSet.Add("docs/$relDoc")
    }
    $stagedDocFiles = @([System.IO.Directory]::EnumerateFiles($docsStageDir, '*', [System.IO.SearchOption]::AllDirectories))
    if ($stagedDocFiles.Count -ne $expectedDocRelSet.Count) {
        throw "Staged docs file count mismatch: expected=$($expectedDocRelSet.Count) actual=$($stagedDocFiles.Count)"
    }
    Write-Output "STAGE docs_packaged count=$($stagedDocFiles.Count)"

    # 8. Strict formal integrity & hygiene verification before writing manifest/ZIP
    $nativeReleaseDir = Join-Path $repoRoot 'x64\Release'
    $requiredNative = @('Rug.Core.dll', 'opencv_world4.dll', 'yaml-cpp.dll', 'libpng16.dll', 'z.dll', 'jpeg62.dll')
    foreach ($dirCheck in @($portableDir, $cliStageDir)) {
        foreach ($dll in $requiredNative) {
            $srcH = Get-Sha256Lower (Join-Path $nativeReleaseDir $dll)
            $dstP = Join-Path $dirCheck $dll
            if (-not [System.IO.File]::Exists($dstP)) { throw "Missing native DLL in stage: $dstP" }
            if ((Get-Sha256Lower $dstP) -ne $srcH) { throw "SHA-256 mismatch for $dstP" }
        }
    }
    # Verify NO Debug DLLs, test probes, or dev artifacts exist anywhere in portableDir (including hidden files)
    $disallowedPattern = '^(opencv_world4d|yaml-cppd|libpng16d|zd|vcruntime140d|msvcp140d|ucrtbased|concrt140d|Rug\.Native.*|spng|turbojpeg)\.dll$'
    $allStagePaths = @([System.IO.Directory]::EnumerateFiles($portableDir, '*', [System.IO.SearchOption]::AllDirectories))
    $badFiles = @($allStagePaths | Where-Object { ([System.IO.Path]::GetFileName($_)) -match $disallowedPattern })
    if ($badFiles.Count -gt 0) {
        throw "Disallowed/debug/probe DLL(s) found in portable stage: $($badFiles -join ', ')"
    }
    # Verify formal Rug.UI.dll contains no WebhookFixtureTrust or HighlightLayoutProbe markers
    $uiDllBytes = [System.IO.File]::ReadAllBytes((Join-Path $portableDir 'Rug.UI.dll'))
    $uiAscii = [System.Text.Encoding]::ASCII.GetString($uiDllBytes)
    $uiUtf16 = [System.Text.Encoding]::Unicode.GetString($uiDllBytes)
    if (($uiAscii -match 'RUG_WEBHOOK_TEST_CERT_SHA256|RUG_HIGHLIGHT_LAYOUT_PROBE_OUT|RunHighlightLayoutProbeAsync') -or
        ($uiUtf16 -match 'RUG_WEBHOOK_TEST_CERT_SHA256|RUG_HIGHLIGHT_LAYOUT_PROBE_OUT|RunHighlightLayoutProbeAsync')) {
        throw 'Formal Rug.UI.dll contains forbidden test-trust or layout-probe marker!'
    }
    # Verify self-contained coreclr.dll exists in UI, CLI, and Relay
    foreach ($scDir in @($portableDir, $cliStageDir, $relayStageDir)) {
        if (-not [System.IO.File]::Exists((Join-Path $scDir 'coreclr.dll'))) {
            throw "Self-contained .NET runtime (coreclr.dll) missing in $scDir"
        }
    }
    Write-Output 'STAGE formal_hygiene_verified'

    # 9. Write portable README.md & THIRD-PARTY-NOTICES.txt
    $readmeText = @"
# Rug Portable Release ($productVersion, $Runtime)

## Quick Start & Bundled Documentation
- Double-click ``Rug.UI.exe`` to launch the Rug desktop host. No Visual Studio, .NET SDK, vcpkg, OpenCV, or system ``PATH`` modification is required.
- End-user guides (Chinese): [QuickStart](docs/user/QuickStart.md) · [PluginManagement](docs/user/PluginManagement.md) · [Permissions](docs/user/Permissions.md) · [Recovery](docs/user/Recovery.md) · [Troubleshooting](docs/user/Troubleshooting.md).
- Plugin developer & AI Agent guides: [GettingStarted](docs/plugin-development/GettingStarted.md) · [LuaAPI](docs/plugin-development/LuaAPI.md) · [CLI](docs/plugin-development/CLI.md) · [AI_AGENT_GUIDE](docs/plugin-development/AI_AGENT_GUIDE.md).
- Run ``cli\rug.exe --help`` from any working directory to validate plugins, inspect execution traces, or run OpenCV template matching.
- In Rug's Settings page, creating an MCP connection generates a command pointing directly to ``mcp-relay\Rug.Mcp.Relay.exe`` inside this portable directory.

## Bundled Sample Plugins (``samples/``)
- ``samples\calculator-minimal\plugin``: minimal Windows Calculator ``0 -> 7`` visual match and observed click loop.
- ``samples\calculator-recovery\plugin``: declarative visual recovery (``recovery.json``) + human verification loop.
- **Important**: Samples are stored under ``samples\`` and are **never auto-loaded, auto-authorized, or auto-executed**.
- **Display requirement**: The bundled Windows Calculator PNG templates (``display_0.png``, ``display_7.png``, ``key_7.png``) were captured on Windows Calculator Standard mode in **Light theme** at 144 DPI (150% scale). Using Dark theme or a different DPI may require re-capturing templates via DevTools.

## Data Storage & Security Defaults
- User settings, grants, execution traces, and anomaly archives are stored under your standard per-user app data location (or explicit ``RUG_*`` environment overrides), never pre-populated by this release package.
- Webhook notifications and optional VLM / MCP integrations are **disabled by default** until explicitly enabled by the user.

## Runtime Notes
- Self-contained .NET 10 runtime, Windows App SDK 1.6, OpenCV 4.12.0, yaml-cpp, and Microsoft Visual C++ Release CRT DLLs (``vcruntime140.dll``, ``vcruntime140_1.dll``, ``msvcp140.dll``, ``concrt140.dll``) are bundled app-locally.
- Optional ONNX Runtime / PaddleOCR models are not included in this portable package; WinRT OCR remains available via Windows built-in capabilities.
"@
    [System.IO.File]::WriteAllText((Join-Path $portableDir 'README.md'), $readmeText, $utf8NoBom)

    $noticesText = @"
Rug Portable Release — Third-Party Software Notices
===================================================
Product Version : $productVersion
Git Commit      : $gitCommitFull
Target Runtime  : $Runtime

This portable distribution bundles the following third-party / runtime components.
NOTE: Commercial redistribution compliance should be independently reviewed against
each upstream license before public external distribution.

1. .NET Runtime (Microsoft.NETCore.App, net10.0)
   - License: MIT License (Microsoft Corporation)
   - Source : https://github.com/dotnet/runtime

2. Windows App SDK (1.6.240829007)
   - License: Microsoft Windows App SDK License Terms (MIT / Microsoft Software License)
   - Source : https://github.com/microsoft/WindowsAppSDK

3. Microsoft Visual C++ Redistributable Runtime Libraries (app-local Release CRT:
   vcruntime140.dll, vcruntime140_1.dll, msvcp140.dll, concrt140.dll)
   - License: Microsoft Visual Studio Redistributable Code License Terms
   - Source : Visual Studio VC\Redist\MSVC\...\x64\Microsoft.VC*.CRT
   - Note   : Only official Release redistributable DLLs are included; Debug CRT is excluded.

4. OpenCV (opencv_world4.dll, 4.12.0 via vcpkg)
   - License: Apache License 2.0
   - Source : https://github.com/opencv/opencv

5. yaml-cpp (yaml-cpp.dll via vcpkg)
   - License: MIT License
   - Source : https://github.com/jbeder/yaml-cpp

6. libpng (libpng16.dll via vcpkg)
   - License: libpng License (zlib/libpng permissive)
   - Source : http://www.libpng.org/pub/png/libpng.html

7. libjpeg-turbo (jpeg62.dll via vcpkg)
   - License: IJG / Modified BSD / zlib License
   - Source : https://github.com/libjpeg-turbo/libjpeg-turbo

8. zlib (z.dll, 1.3.2 via vcpkg)
   - License: zlib License
   - Source : https://zlib.net/

9. NLua / KeraLua (via NuGet)
   - License: MIT License
   - Source : https://github.com/NLua/NLua

10. Newtonsoft.Json (13.0.2), CommunityToolkit.Mvvm (8.1.0),
    CommunityToolkit.WinUI.Controls.SettingsControls (8.1.240916),
    Microsoft.Extensions.Hosting (6.0.1), Microsoft.Xaml.Behaviors.WinUI.Managed (2.0.9),
    WinUIEx (2.3.2)
    - License: MIT License (respective authors)
"@
    [System.IO.File]::WriteAllText((Join-Path $portableDir 'THIRD-PARTY-NOTICES.txt'), $noticesText, $utf8NoBom)

    # 10. Detect actual bundled .NET Runtime version from System.Private.CoreLib.dll
    $coreLibVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $portableDir 'System.Private.CoreLib.dll')).ProductVersion
    $vcCrtVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $portableDir 'vcruntime140.dll')).FileVersion

    # 11. Build release-manifest.json (covers EVERY file in portableDir including hidden files, except release-manifest.json itself)
    $allPortableFiles = @([System.IO.Directory]::EnumerateFiles($portableDir, '*', [System.IO.SearchOption]::AllDirectories) | Sort-Object | ForEach-Object { [System.IO.FileInfo]::new($_) })
    $manifestFiles = [System.Collections.Generic.List[object]]::new()
    foreach ($f in $allPortableFiles) {
        $rel = [System.IO.Path]::GetRelativePath($portableDir, $f.FullName).Replace('\', '/')
        $manifestFiles.Add([ordered]@{
            relativePath = $rel
            sizeBytes    = [long]$f.Length
            sha256       = (Get-Sha256Lower $f.FullName)
        })
    }
    $manifestObj = [ordered]@{
        schemaVersion        = 1
        productVersion       = $productVersion
        gitCommit            = $gitCommitFull
        gitCommitShort       = $gitCommit
        configuration        = $configuration
        architecture         = $platform
        runtimeIdentifier    = $Runtime
        builtUtc             = [DateTimeOffset]::UtcNow.ToString('O')
        dotnetSdkVersion     = $sdkVersion
        msbuildVersion       = $msbuildVersion
        targetFrameworks     = @('net10.0', 'net10.0-windows10.0.22621.0')
        bundledDotnetRuntime = $coreLibVer
        windowsAppSdkVersion = '1.6.240829007'
        vcCrtFileVersion     = $vcCrtVer
        includedCapabilities = @(
            'WinUI desktop host (self-contained, WindowsAppSDKSelfContained)',
            'Rug.Core native WGC capture, OpenCV 4.12.0 template matching, WinRT OCR, Win32SendInput',
            'Self-contained Rug.Cli (plugin validate, trace inspect, vision match)',
            'Self-contained Rug.Mcp.Relay (stdio MCP bridge)',
            'Bundled calculator-minimal and calculator-recovery sample plugins'
        )
        excludedOptionalCapabilities = @(
            'ONNX Runtime / PaddleOCR models (not bundled; optional)',
            'Local VLM / llama.cpp runtime (not bundled; optional)',
            'MSIX installer / code signing / auto-updater (out of scope)'
        )
        hashBoundaryNote     = 'files[] hashes every file in the portable directory except release-manifest.json itself (avoiding self-referential hashing). The ZIP archive hash is recorded externally in Rug-<version>-<runtime>.zip.sha256.'
        fileCount            = $manifestFiles.Count
        files                = $manifestFiles
    }
    $manifestPath = Join-Path $portableDir 'release-manifest.json'
    [System.IO.File]::WriteAllText($manifestPath, ($manifestObj | ConvertTo-Json -Depth 5) + "`n", $utf8NoBom)
    Write-Output "STAGE manifest_written files=$($manifestFiles.Count)"

    # Optional failure simulation hook for negative test (verifies existing release is never overwritten)
    if ($SimulateFailureAfterStage) {
        Write-Output 'STAGE_SIMULATE_FAILURE_HIT'
        throw 'Simulated publish failure after staging (negative atomicity test).'
    }

    # 12. Create ZIP archive, verify ZIP sample allowlist entries, & write external SHA-256 file
    $zipName = "$portableName.zip"
    $zipPath = Join-Path $stageRoot $zipName
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($portableDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $true)
    $zipArchive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $zipSampleEntries = [System.Collections.Generic.List[string]]::new()
        $prefix = "$portableName/"
        foreach ($ze in $zipArchive.Entries) {
            if ([string]::IsNullOrEmpty($ze.Name)) { continue }
            $norm = $ze.FullName.Replace('\', '/')
            if ($norm.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                $rel = $norm.Substring($prefix.Length)
                if ($rel.StartsWith('samples/', [StringComparison]::OrdinalIgnoreCase)) {
                    $zipSampleEntries.Add($rel)
                    if (-not $expectedSampleRelSet.Contains($rel)) {
                        throw "Undeclared sample entry inside ZIP archive: '$rel'"
                    }
                }
            }
        }
        if ($zipSampleEntries.Count -ne $expectedSampleRelSet.Count) {
            throw "ZIP sample entry count mismatch: expected=$($expectedSampleRelSet.Count) actual=$($zipSampleEntries.Count)"
        }
    } finally {
        $zipArchive.Dispose()
    }
    $zipSha = Get-Sha256Lower $zipPath
    $zipSize = ([System.IO.FileInfo]::new($zipPath)).Length
    [System.IO.File]::WriteAllText((Join-Path $stageRoot "$zipName.sha256"), "$zipSha *$zipName`n", $utf8NoBom)
    Write-Output "STAGE zip_created size=$zipSize sha256=$zipSha"

    # 13. Compute detailed §8 package size statistics (including duplicate runtime bytes by content SHA-256)
    $finalFiles = @(Get-ChildItem -LiteralPath $portableDir -Recurse -File)
    $totalUnpacked = ($finalFiles | Measure-Object -Property Length -Sum).Sum
    $cliBytes = (($finalFiles | Where-Object { $_.FullName.StartsWith($cliStageDir + '\', [StringComparison]::OrdinalIgnoreCase) }) | Measure-Object -Property Length -Sum).Sum
    $relayBytes = (($finalFiles | Where-Object { $_.FullName.StartsWith($relayStageDir + '\', [StringComparison]::OrdinalIgnoreCase) }) | Measure-Object -Property Length -Sum).Sum
    $samplesBytes = (($finalFiles | Where-Object { $_.FullName.StartsWith($samplesStageDir + '\', [StringComparison]::OrdinalIgnoreCase) }) | Measure-Object -Property Length -Sum).Sum
    $uiHostBytes = $totalUnpacked - $cliBytes - $relayBytes - $samplesBytes
    $nativeNames = @('Rug.Core.dll', 'opencv_world4.dll', 'yaml-cpp.dll', 'libpng16.dll', 'z.dll', 'jpeg62.dll', 'vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'concrt140.dll')
    $nativeBytes = (($finalFiles | Where-Object { $nativeNames -contains $_.Name }) | Measure-Object -Property Length -Sum).Sum

    $hashGroups = @{}
    foreach ($f in $finalFiles) {
        $h = Get-Sha256Lower $f.FullName
        if (-not $hashGroups.ContainsKey($h)) { $hashGroups[$h] = [System.Collections.Generic.List[long]]::new() }
        $hashGroups[$h].Add([long]$f.Length)
    }
    [long]$duplicateBytes = 0
    $duplicateFileCopies = 0
    foreach ($kv in $hashGroups.GetEnumerator()) {
        if ($kv.Value.Count -gt 1) {
            $duplicateFileCopies += ($kv.Value.Count - 1)
            $duplicateBytes += ($kv.Value[0] * ($kv.Value.Count - 1))
        }
    }
    $top20 = @($finalFiles | Sort-Object Length -Descending | Select-Object -First 20 | ForEach-Object {
        [ordered]@{
            relativePath = [System.IO.Path]::GetRelativePath($portableDir, $_.FullName).Replace('\', '/')
            sizeBytes    = [long]$_.Length
        }
    })

    $reportObj = [ordered]@{
        productVersion          = $productVersion
        gitCommit               = $gitCommitFull
        runtime                 = $Runtime
        releaseDir              = $finalReleaseDir
        portableDirName         = $portableName
        zipFileName             = $zipName
        zipSizeBytes            = [long]$zipSize
        zipSha256               = $zipSha
        unpackedTotalBytes      = [long]$totalUnpacked
        unpackedFileCount       = $finalFiles.Count
        winUiHostBytes          = [long]$uiHostBytes
        cliBytes                = [long]$cliBytes
        mcpRelayBytes           = [long]$relayBytes
        samplesBytes            = [long]$samplesBytes
        nativeAndCrtBytes       = [long]$nativeBytes
        duplicateContentBytes   = [long]$duplicateBytes
        duplicateContentCopies  = $duplicateFileCopies
        top20LargestFiles       = $top20
        sdkVersion              = $sdkVersion
        msbuildVersion          = $msbuildVersion
        bundledDotnetRuntime    = $coreLibVer
        vcRedistSource          = $vcRedistDir
        vcCrtFileVersion        = $vcCrtVer
        publishedUtc            = [DateTimeOffset]::UtcNow.ToString('O')
    }
    [System.IO.File]::WriteAllText((Join-Path $stageRoot 'publish-report.json'), ($reportObj | ConvertTo-Json -Depth 5) + "`n", $utf8NoBom)

    # 14. Atomically promote stageRoot -> finalReleaseDir (never corrupting existing release on failure)
    if ([System.IO.Directory]::Exists($finalReleaseDir)) {
        $backupDir = Join-Path $releasesRoot ('.backup-' + [Guid]::NewGuid().ToString('N'))
        [System.IO.Directory]::Move($finalReleaseDir, $backupDir)
        try {
            [System.IO.Directory]::Move($stageRoot, $finalReleaseDir)
        } catch {
            if (-not [System.IO.Directory]::Exists($finalReleaseDir) -and [System.IO.Directory]::Exists($backupDir)) {
                [System.IO.Directory]::Move($backupDir, $finalReleaseDir)
            }
            throw
        }
        Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    } else {
        [System.IO.Directory]::Move($stageRoot, $finalReleaseDir)
    }

    Write-Output "PUBLISH_PASS releaseDir=$finalReleaseDir zipSize=$zipSize unpacked=$totalUnpacked files=$($finalFiles.Count) dupBytes=$duplicateBytes"
} finally {
    if ([System.IO.Directory]::Exists($stageRoot)) {
        Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
