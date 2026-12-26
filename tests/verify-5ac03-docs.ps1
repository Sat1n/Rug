[CmdletBinding()]
param(
    [string]$LogPath = '',
    [string]$ZipPath = '',
    [string]$ExpectedZipSha = '',
    [switch]$RequireBundledDocs
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ZipPath) -and [string]::IsNullOrWhiteSpace($ExpectedZipSha)) {
    $frozenZip = Join-Path $repoRoot 'artifacts\releases\1.0.0-c31d24b-win-x64\Rug-1.0.0-win-x64.zip'
    $expectedZipSha = '8bf52f80ea4552af971e0ae7ac23d6aae31271efe715f22d31322e57153c6396'
} elseif ([string]::IsNullOrWhiteSpace($ZipPath) -or [string]::IsNullOrWhiteSpace($ExpectedZipSha)) {
    throw 'When specifying a custom candidate release, BOTH -ZipPath and -ExpectedZipSha must be provided (no silent fallback to historical ZIP).'
} else {
    $frozenZip = [System.IO.Path]::GetFullPath($ZipPath)
    $expectedZipSha = $ExpectedZipSha.Trim().ToLowerInvariant()
}
if (-not [System.IO.File]::Exists($frozenZip)) { throw "Candidate release ZIP not found: $frozenZip" }
$rf02RunDir = Join-Path $repoRoot 'artifacts\5ac02b-evidence\runs\run-live-20261225-161312-b46876'

$logLines = [System.Collections.Generic.List[string]]::new()
function Log-Line([string]$Text) {
    $logLines.Add($Text)
    Write-Output $Text
}

function Get-Sha256Lower([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

# GitHub-compatible heading slug generator (supports ASCII + CJK Unicode letters/digits)
function ConvertTo-MdSlug([string]$Heading) {
    $s = $Heading.Trim().ToLowerInvariant()
    $s = [regex]::Replace($s, '`', '')
    $s = [regex]::Replace($s, '[^\p{L}\p{Nd}\s\-_]', '')
    $s = [regex]::Replace($s, '\s+', '-')
    $s = $s.Trim('-')
    return $s
}

function Get-MdHeadings([string]$FilePath) {
    $lines = [System.IO.File]::ReadAllLines($FilePath, [System.Text.Encoding]::UTF8)
    $slugs = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $counts = @{}
    $inFence = $false
    foreach ($ln in $lines) {
        if ($ln -match '^\s*```') { $inFence = -not $inFence; continue }
        if ($inFence) { continue }
        if ($ln -match '^#{1,6}\s+(.+?)\s*#*\s*$') {
            $base = ConvertTo-MdSlug $Matches[1]
            if ([string]::IsNullOrWhiteSpace($base)) { continue }
            if ($counts.ContainsKey($base)) {
                $counts[$base]++
                $null = $slugs.Add("$base-$($counts[$base])")
            } else {
                $counts[$base] = 0
                $null = $slugs.Add($base)
            }
        }
    }
    return $slugs
}

function Test-MarkdownLinks {
    param(
        [Parameter(Mandatory)][string]$RootDir,
        [Parameter(Mandatory)][string[]]$MarkdownFiles
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    $checked = 0
    $headingCache = @{}
    $rootNorm = [System.IO.Path]::GetFullPath($RootDir).TrimEnd('\')

    foreach ($mf in $MarkdownFiles) {
        $fullMf = [System.IO.Path]::GetFullPath($mf)
        $mfDir = [System.IO.Path]::GetDirectoryName($fullMf)
        $lines = [System.IO.File]::ReadAllLines($fullMf, [System.Text.Encoding]::UTF8)
        $inFence = $false
        for ($li = 0; $li -lt $lines.Length; $li++) {
            $ln = $lines[$li]
            if ($ln -match '^\s*```') { $inFence = -not $inFence; continue }
            if ($inFence) { continue }
            # Strip inline code spans so literal `[x](y)` inside backticks are not misread
            $clean = [regex]::Replace($ln, '`[^`]*`', '')
            foreach ($m in [regex]::Matches($clean, '(?<!\!)\[[^\]]+\]\(([^)]+)\)')) {
                $rawTarget = $m.Groups[1].Value.Trim()
                if ($rawTarget -match '^(https?://|mailto:|file://)') { continue }
                $checked++
                $parts = $rawTarget.Split('#', 2)
                $filePart = $parts[0]
                $anchorPart = if ($parts.Length -gt 1) { [System.Uri]::UnescapeDataString($parts[1]) } else { '' }

                $targetFile = if ([string]::IsNullOrEmpty($filePart)) {
                    $fullMf
                } else {
                    [System.IO.Path]::GetFullPath((Join-Path $mfDir ($filePart.Replace('/', '\'))))
                }
                if (-not $targetFile.StartsWith($rootNorm + '\', [StringComparison]::OrdinalIgnoreCase) -and
                    -not $targetFile.Equals($rootNorm, [StringComparison]::OrdinalIgnoreCase)) {
                    $errors.Add("$($fullMf):$($li+1) link escapes root '$rootNorm': $rawTarget")
                    continue
                }
                if (-not [System.IO.File]::Exists($targetFile)) {
                    $errors.Add("$($fullMf):$($li+1) target file missing: $rawTarget -> $targetFile")
                    continue
                }
                if (-not [string]::IsNullOrEmpty($anchorPart)) {
                    if (-not $headingCache.ContainsKey($targetFile)) {
                        $headingCache[$targetFile] = Get-MdHeadings $targetFile
                    }
                    $slug = ConvertTo-MdSlug $anchorPart
                    if (-not $headingCache[$targetFile].Contains($anchorPart) -and -not $headingCache[$targetFile].Contains($slug)) {
                        $errors.Add("$($fullMf):$($li+1) anchor '#$anchorPart' not found in $targetFile")
                    }
                }
            }
        }
    }
    return [ordered]@{ ok = ($errors.Count -eq 0); checkedLinks = $checked; errors = @($errors) }
}

function Test-LuaApiCrossCheck {
    param(
        [Parameter(Mandatory)][string]$LuaRuntimePath,
        [Parameter(Mandatory)][string[]]$DocumentedApis
    )
    $src = [System.IO.File]::ReadAllText($LuaRuntimePath, [System.Text.Encoding]::UTF8)
    $actualSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    foreach ($m in [regex]::Matches($src, 'function\s+(rug\.(?:(?:checkpoint|agent)\.)?[a-z_]+)\s*\(')) {
        $null = $actualSet.Add($m.Groups[1].Value)
    }
    $docSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    foreach ($d in $DocumentedApis) { $null = $docSet.Add($d) }

    $missing = @($actualSet | Where-Object { -not $docSet.Contains($_) } | Sort-Object)
    $extra   = @($docSet | Where-Object { -not $actualSet.Contains($_) } | Sort-Object)
    return [ordered]@{
        ok          = ($missing.Count -eq 0 -and $extra.Count -eq 0 -and $actualSet.Count -gt 0)
        actualCount = $actualSet.Count
        docCount    = $docSet.Count
        missing     = $missing
        extra       = $extra
    }
}

function Test-InputGuardRegionExample {
    param(
        [Parameter(Mandatory)][string]$LuaSnippet,
        [Parameter(Mandatory)][string]$ReferenceMainLua
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    # Extract actual template width/height from authoritative calculator-minimal/plugin/main.lua
    $refW = if ($ReferenceMainLua -match 'DISPLAY_TPL_W\s*=\s*(\d+)') { [int]$Matches[1] } else { -1 }
    $refH = if ($ReferenceMainLua -match 'DISPLAY_TPL_H\s*=\s*(\d+)') { [int]$Matches[1] } else { -1 }
    if ($refW -le 0 -or $refH -le 0) {
        $errors.Add('Failed to extract DISPLAY_TPL_W/H from reference main.lua')
        return [ordered]@{ ok = $false; errors = @($errors) }
    }
    if ($LuaSnippet -notmatch "DISPLAY_TPL_W\s*=\s*$refW\b" -or $LuaSnippet -notmatch "DISPLAY_TPL_H\s*=\s*$refH\b") {
        $errors.Add("Lua snippet must declare DISPLAY_TPL_W=$refW and DISPLAY_TPL_H=$refH matching reference main.lua")
    }
    if ($LuaSnippet -match 'display_roi\.x\b|display_roi\.y\b|display_roi\.width\b|display_roi\.height\b') {
        $errors.Add('Lua snippet erroneously uses search display_roi fields directly for guardRegion instead of matched initial_zero hit box')
    }
    if ($LuaSnippet -notmatch 'initial_zero\.x' -or $LuaSnippet -notmatch 'initial_zero\.y') {
        $errors.Add('Lua snippet must build guardRegion from matched initial_zero.x / initial_zero.y')
    }
    if ($LuaSnippet -notmatch 'frameId\s*==\s*initial_zero\.observation\.frameId') {
        $errors.Add('Lua snippet missing same-frame identity assertion')
    }
    if ($LuaSnippet -notmatch 'result\.status\s*~=\s*[''"]completed[''"]') {
        $errors.Add('Lua snippet missing click_observed result.status check')
    }
    if ($LuaSnippet -notmatch 'frameId\s*~=\s*source\.frameId') {
        $errors.Add('Lua snippet missing post-click fresh-frame verification')
    }
    return [ordered]@{ ok = ($errors.Count -eq 0); errors = @($errors) }
}

function Test-ReleaseDocPreview {
    param(
        [Parameter(Mandatory)][string]$DocsSourceRoot,
        [Parameter(Mandatory)][string[]]$Allowlist,
        [Parameter(Mandatory)][string]$PreviewRoot,
        [Parameter(Mandatory)][string]$SamplesSourceRoot,
        [Parameter(Mandatory)][string]$PortableReadmeContent
    )
    $errors = [System.Collections.Generic.List[string]]::new()
    [System.IO.Directory]::CreateDirectory($PreviewRoot) | Out-Null

    $allowSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($a in $Allowlist) { $null = $allowSet.Add($a.Replace('\', '/')) }

    # Bidirectional check: every file on disk under user/ and plugin-development/ must be declared in allowlist
    foreach ($sub in @('user', 'plugin-development')) {
        $subDir = Join-Path $DocsSourceRoot $sub
        if ([System.IO.Directory]::Exists($subDir)) {
            foreach ($f in (Get-ChildItem -LiteralPath $subDir -File -Filter '*.md')) {
                $rel = "$sub/$($f.Name)"
                if (-not $allowSet.Contains($rel)) {
                    $errors.Add("Undeclared documentation file not in release-docs-allowlist.json: docs/$rel")
                }
            }
        }
    }

    $previewMdFiles = [System.Collections.Generic.List[string]]::new()
    foreach ($relDoc in $Allowlist) {
        $srcDoc = Join-Path $DocsSourceRoot ($relDoc.Replace('/', '\'))
        if (-not [System.IO.File]::Exists($srcDoc)) {
            $errors.Add("Required allowlisted documentation file missing: $srcDoc")
            continue
        }
        $dstDoc = Join-Path (Join-Path $PreviewRoot 'docs') ($relDoc.Replace('/', '\'))
        [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($dstDoc)) | Out-Null
        [System.IO.File]::Copy($srcDoc, $dstDoc, $true)
        $previewMdFiles.Add($dstDoc)
    }

    foreach ($sname in @('calculator-minimal', 'calculator-recovery')) {
        $dstSample = Join-Path $PreviewRoot "samples\$sname"
        $dstPlug = Join-Path $dstSample 'plugin'
        [System.IO.Directory]::CreateDirectory($dstPlug) | Out-Null
        $dstReadme = Join-Path $dstSample 'README.md'
        [System.IO.File]::Copy((Join-Path $SamplesSourceRoot "$sname\README.md"), $dstReadme, $true)
        $previewMdFiles.Add($dstReadme)
        foreach ($pf in (Get-ChildItem -LiteralPath (Join-Path $SamplesSourceRoot "$sname\plugin") -File)) {
            [System.IO.File]::Copy($pf.FullName, (Join-Path $dstPlug $pf.Name), $true)
        }
    }

    $portableReadme = Join-Path $PreviewRoot 'README.md'
    [System.IO.File]::WriteAllText($portableReadme, $PortableReadmeContent, $utf8NoBom)
    $previewMdFiles.Add($portableReadme)

    if ($errors.Count -gt 0) {
        return [ordered]@{ ok = $false; files = $previewMdFiles.Count; links = 0; errors = @($errors) }
    }

    $linkCheck = Test-MarkdownLinks -RootDir $PreviewRoot -MarkdownFiles $previewMdFiles.ToArray()
    if (-not $linkCheck.ok) {
        foreach ($e in $linkCheck.errors) { $errors.Add($e) }
    }
    foreach ($pf in $previewMdFiles) {
        $txt = [System.IO.File]::ReadAllText($pf, [System.Text.Encoding]::UTF8)
        if ($txt -match 'docs/phase5|dotnet publish|artifacts/5d01-evidence') {
            $errors.Add("Release doc preview file contains forbidden repo-dev reference: $pf")
        }
    }
    return [ordered]@{
        ok     = ($errors.Count -eq 0)
        files  = $previewMdFiles.Count
        links  = $linkCheck.checkedLinks
        errors = @($errors)
    }
}

$tempBase = Join-Path ([System.IO.Path]::GetTempPath()) ('rug-5ac03-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
[System.IO.Directory]::CreateDirectory($tempBase) | Out-Null

try {
    # 1. Verify frozen ZIP SHA-256 before
    $zipBefore = Get-Sha256Lower $frozenZip
    if ($zipBefore -ne $expectedZipSha) { throw "Frozen ZIP SHA-256 mismatch before: $zipBefore" }
    Log-Line "CHECK [PASS] frozen_zip_before sha256=$zipBefore"

    # Extract bundled cli\rug.exe from frozen ZIP
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $cliExtract = Join-Path $tempBase 'portable'
    [System.IO.Compression.ZipFile]::ExtractToDirectory($frozenZip, $cliExtract)
    $cliExe = Join-Path $cliExtract 'Rug-1.0.0-win-x64\cli\rug.exe'
    if (-not [System.IO.File]::Exists($cliExe)) { throw "Bundled rug.exe missing: $cliExe" }

    # 2. Markdown local link & anchor check across all 5-AC-03 docs
    $docFiles = @(
        (Join-Path $repoRoot 'README.md'),
        (Join-Path $repoRoot 'README_zh.md'),
        (Join-Path $repoRoot 'samples\calculator-minimal\README.md'),
        (Join-Path $repoRoot 'samples\calculator-recovery\README.md')
    )
    $docFiles += @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'docs\user') -File -Filter '*.md' | Sort-Object Name | ForEach-Object { $_.FullName })
    $docFiles += @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'docs\plugin-development') -File -Filter '*.md' | Sort-Object Name | ForEach-Object { $_.FullName })

    $linkRes = Test-MarkdownLinks -RootDir $repoRoot -MarkdownFiles $docFiles
    if (-not $linkRes.ok) { throw "Markdown link check failed:`n$($linkRes.errors -join "`n")" }
    Log-Line "CHECK [PASS] markdown_links_and_anchors files=$($docFiles.Count) links=$($linkRes.checkedLinks)"

    # 3. Lua API cross-check against Rug.UI.Core\Services\LuaRuntime.cs
    $luaApiDoc = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'docs\plugin-development\LuaAPI.md'), [System.Text.Encoding]::UTF8)
    $docApis = @([regex]::Matches($luaApiDoc, '(?m)^\|[^|]+\|\s*`(rug\.(?:(?:checkpoint|agent)\.)?[a-z_]+)`\s*\|') | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)
    $luaRuntimeCs = Join-Path $repoRoot 'Rug.UI.Core\Services\LuaRuntime.cs'
    $apiRes = Test-LuaApiCrossCheck -LuaRuntimePath $luaRuntimeCs -DocumentedApis $docApis
    if (-not $apiRes.ok) {
        throw "Lua API cross-check failed: actual=$($apiRes.actualCount) doc=$($apiRes.docCount) missing=[$($apiRes.missing -join ',')] extra=[$($apiRes.extra -join ',')]"
    }
    Log-Line "CHECK [PASS] lua_api_crosscheck actual=$($apiRes.actualCount) documented=$($apiRes.docCount)"

    # 4a. Standalone 2-file hello-observer static validation (ONLY manifest.json + main.lua from GettingStarted.md)
    $gsText = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'docs\plugin-development\GettingStarted.md'), [System.Text.Encoding]::UTF8)
    $jsonBlocks = [regex]::Matches($gsText, '```json\r?\n([\s\S]*?)\r?\n```')
    $luaBlocks  = [regex]::Matches($gsText, '```lua\r?\n([\s\S]*?)\r?\n```')
    if ($jsonBlocks.Count -lt 1 -or $luaBlocks.Count -lt 1) { throw 'GettingStarted.md missing json/lua code blocks' }
    $hello2Dir = Join-Path $tempBase 'hello-observer-2file'
    [System.IO.Directory]::CreateDirectory($hello2Dir) | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $hello2Dir 'manifest.json'), $jsonBlocks[0].Groups[1].Value, $utf8NoBom)
    [System.IO.File]::WriteAllText((Join-Path $hello2Dir 'main.lua'), $luaBlocks[0].Groups[1].Value, $utf8NoBom)

    $val2Out = & $cliExe plugin validate $hello2Dir --json
    $val2Ec = $LASTEXITCODE
    $val2Obj = ($val2Out -join "`n") | ConvertFrom-Json
    if ($val2Ec -ne 0 -or -not $val2Obj.ok -or -not $val2Obj.plugin.files.luaCompiled -or $val2Obj.plugin.files.hasConfig -or $val2Obj.plugin.files.hasUi) {
        throw "Standalone 2-file hello-observer validation failed (exit=$val2Ec): $($val2Out -join "`n")"
    }
    Log-Line "CHECK [PASS] doc_hello_observer_2file_validate exit=$val2Ec id=$($val2Obj.plugin.id) luaCompiled=$($val2Obj.plugin.files.luaCompiled) hasConfig=$($val2Obj.plugin.files.hasConfig) hasUi=$($val2Obj.plugin.files.hasUi)"

    # 4b. Combined doc examples (hello-observer + Manifest.md config.json + UI.md ui.json + Recovery.md JSON parse)
    $helloDir = Join-Path $tempBase 'hello-observer-full'
    [System.IO.Directory]::CreateDirectory($helloDir) | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $helloDir 'manifest.json'), $jsonBlocks[0].Groups[1].Value, $utf8NoBom)
    [System.IO.File]::WriteAllText((Join-Path $helloDir 'main.lua'), $luaBlocks[0].Groups[1].Value, $utf8NoBom)

    $mfText = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'docs\plugin-development\Manifest.md'), [System.Text.Encoding]::UTF8)
    $cfgMatch = [regex]::Match($mfText, '```json\r?\n([\s\S]*?)\r?\n```')
    if (-not $cfgMatch.Success) { throw 'Manifest.md missing config.json block' }
    [System.IO.File]::WriteAllText((Join-Path $helloDir 'config.json'), $cfgMatch.Groups[1].Value, $utf8NoBom)

    $uiText = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'docs\plugin-development\UI.md'), [System.Text.Encoding]::UTF8)
    $uiMatch = [regex]::Match($uiText, '```json\r?\n([\s\S]*?)\r?\n```')
    if (-not $uiMatch.Success) { throw 'UI.md missing ui.json block' }
    [System.IO.File]::WriteAllText((Join-Path $helloDir 'ui.json'), $uiMatch.Groups[1].Value, $utf8NoBom)

    $recText = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'docs\plugin-development\Recovery.md'), [System.Text.Encoding]::UTF8)
    $recMatch = [regex]::Match($recText, '```json\r?\n([\s\S]*?)\r?\n```')
    if (-not $recMatch.Success) { throw 'Recovery.md missing recovery.json block' }
    $null = $recMatch.Groups[1].Value | ConvertFrom-Json -ErrorAction Stop

    $valHelloOut = & $cliExe plugin validate $helloDir --json
    $valHelloEc = $LASTEXITCODE
    $valHelloObj = ($valHelloOut -join "`n") | ConvertFrom-Json
    if ($valHelloEc -ne 0 -or -not $valHelloObj.ok -or -not $valHelloObj.plugin.files.luaCompiled) {
        throw "GettingStarted hello-observer validation failed (exit=$valHelloEc): $($valHelloOut -join "`n")"
    }
    Log-Line "CHECK [PASS] doc_examples_validate exit=$valHelloEc id=$($valHelloObj.plugin.id) luaCompiled=$($valHelloObj.plugin.files.luaCompiled) hasConfig=$($valHelloObj.plugin.files.hasConfig) hasUi=$($valHelloObj.plugin.files.hasUi) note=static_only_not_live_desktop"

    # 4c. Input.md guardRegion consistency against authoritative calculator-minimal/plugin/main.lua
    $inputMd = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'docs\plugin-development\Input.md'), [System.Text.Encoding]::UTF8)
    $inputLuaMatch = [regex]::Match($inputMd, '```lua\r?\n([\s\S]*?)\r?\n```')
    if (-not $inputLuaMatch.Success) { throw 'Input.md missing Lua example block' }
    $refMainLua = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'samples\calculator-minimal\plugin\main.lua'), [System.Text.Encoding]::UTF8)
    $guardRes = Test-InputGuardRegionExample -LuaSnippet $inputLuaMatch.Groups[1].Value -ReferenceMainLua $refMainLua
    if (-not $guardRes.ok) { throw "Input.md guardRegion consistency failed: $($guardRes.errors -join '; ')" }
    if ($inputMd -notmatch 'after-move' -or $inputMd -notmatch 'MaxChannelDifference') {
        throw 'Input.md missing pixel-difference tolerance or after-move boundary explanation'
    }
    # Static plugin validation of Input.md Lua snippet using bundled calculator-minimal manifest + PNG resources
    $inputPlugDir = Join-Path $tempBase 'input-md-example-plugin'
    [System.IO.Directory]::CreateDirectory($inputPlugDir) | Out-Null
    foreach ($rf in @('manifest.json', 'display_0.png', 'display_7.png', 'key_7.png')) {
        [System.IO.File]::Copy((Join-Path $repoRoot "samples\calculator-minimal\plugin\$rf"), (Join-Path $inputPlugDir $rf), $true)
    }
    $wrappedInputLua = "function on_init()`n" + $inputLuaMatch.Groups[1].Value + "`nend`nfunction on_tick() rug.sleep(60000) end`nfunction on_stop() end`n"
    [System.IO.File]::WriteAllText((Join-Path $inputPlugDir 'main.lua'), $wrappedInputLua, $utf8NoBom)
    $valInOut = & $cliExe plugin validate $inputPlugDir --json
    $valInEc = $LASTEXITCODE
    $valInObj = ($valInOut -join "`n") | ConvertFrom-Json
    if ($valInEc -ne 0 -or -not $valInObj.ok -or -not $valInObj.plugin.files.luaCompiled) {
        throw "Input.md Lua snippet static plugin validation failed (exit=$valInEc): $($valInOut -join "`n")"
    }
    Log-Line "CHECK [PASS] input_guardregion_parity_with_calculator_minimal staticValidateExit=$valInEc luaCompiled=$($valInObj.plugin.files.luaCompiled)"

    # 4d. Startup documentation consistency with verified Calculator run conditions
    $startupTargets = @(
        'docs\user\QuickStart.md',
        'samples\calculator-minimal\README.md',
        'samples\calculator-recovery\README.md',
        'docs\plugin-development\Vision.md',
        'docs\plugin-development\AI_AGENT_GUIDE.md'
    )
    foreach ($stRel in $startupTargets) {
        $stTxt = [System.IO.File]::ReadAllText((Join-Path $repoRoot $stRel), [System.Text.Encoding]::UTF8)
        if ($stTxt -notmatch 'RUG_EXACT_BOUND_CAPTURE\s*=\s*1|\$env:RUG_EXACT_BOUND_CAPTURE\s*=\s*[''"]1[''"]' -or $stTxt -notmatch '浅色' -or $stTxt -notmatch '150%|144 DPI') {
            throw "Startup doc '$stRel' missing verified Calculator launch conditions (RUG_EXACT_BOUND_CAPTURE=1, Light theme, 150%/144 DPI)"
        }
    }
    $qsTxt = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'docs\user\QuickStart.md'), [System.Text.Encoding]::UTF8)
    if ($qsTxt -notmatch '\$env:RUG_EXACT_BOUND_CAPTURE\s*=\s*[''"]1[''"]' -or $qsTxt -notmatch '\.\\Rug\.UI\.exe' -or $qsTxt -notmatch '占用鼠标') {
        throw 'QuickStart.md missing copyable PowerShell startup command or SendInput mouse-usage notice'
    }
    Log-Line "CHECK [PASS] startup_docs_verified_config_parity files=$($startupTargets.Count)"

    # 5. Execute real CLI examples using frozen rug.exe
    $helpOut = & $cliExe --help
    $helpEc = $LASTEXITCODE
    if ($helpEc -ne 0 -or (($helpOut -join "`n") -notmatch 'plugin validate') -or (($helpOut -join "`n") -notmatch 'vision match') -or (($helpOut -join "`n") -notmatch 'trace inspect')) {
        throw "rug --help failed (exit=$helpEc)"
    }
    Log-Line "CHECK [PASS] cli_help exit=$helpEc"

    foreach ($sname in @('calculator-minimal', 'calculator-recovery')) {
        $sdir = Join-Path $repoRoot "samples\$sname\plugin"
        $sout = & $cliExe plugin validate $sdir --json
        $sec = $LASTEXITCODE
        $sobj = ($sout -join "`n") | ConvertFrom-Json
        if ($sec -ne 0 -or -not $sobj.ok) { throw "Sample $sname validate failed (exit=$sec)" }
        Log-Line "CHECK [PASS] cli_validate_$sname exit=$sec id=$($sobj.plugin.id) perms=$($sobj.plugin.permissions.Count)"
    }

    # Vision match positive & negative using real archived Calculator display_70 PNG from RF02
    $realCalcPng = (Get-ChildItem -LiteralPath (Join-Path $rf02RunDir 'anomalies') -File -Filter '*.png' | Sort-Object Name | Select-Object -First 1).FullName
    $tplKey7 = Join-Path $repoRoot 'samples\calculator-minimal\plugin\key_7.png'
    $tplDisp0 = Join-Path $repoRoot 'samples\calculator-minimal\plugin\display_0.png'

    $vmPosOut = & $cliExe vision match --image $realCalcPng --template $tplKey7 --threshold 0.90 --json
    $vmPosEc = $LASTEXITCODE
    $vmPosObj = ($vmPosOut -join "`n") | ConvertFrom-Json
    if ($vmPosEc -ne 0 -or -not $vmPosObj.ok -or $vmPosObj.result -ne 'Matched' -or $vmPosObj.matchCount -lt 1) {
        throw "Vision match positive failed (exit=$vmPosEc result=$($vmPosObj.result))"
    }
    Log-Line "CHECK [PASS] cli_vision_match_positive exit=$vmPosEc result=$($vmPosObj.result) score=$([Math]::Round([double]$vmPosObj.matches[0].score, 4))"

    $vmNegOut = & $cliExe vision match --image $realCalcPng --template $tplDisp0 --threshold 0.90 --json
    $vmNegEc = $LASTEXITCODE
    $vmNegObj = ($vmNegOut -join "`n") | ConvertFrom-Json
    if ($vmNegEc -ne 0 -or -not $vmNegObj.ok -or $vmNegObj.result -ne 'NoMatch' -or $vmNegObj.matchCount -ne 0) {
        throw "Vision match negative failed (exit=$vmNegEc result=$($vmNegObj.result))"
    }
    Log-Line "CHECK [PASS] cli_vision_match_negative exit=$vmNegEc result=$($vmNegObj.result) matchCount=$($vmNegObj.matchCount)"

    # Trace inspect + pagination using real RF02 G-J 142-event trace
    $tracesDir = Join-Path $rf02RunDir 'traces'
    $gjTraceFile = Get-ChildItem -LiteralPath $tracesDir -File -Filter 'rugtrace-*d01a68e0a3b2485db9579c22487f5a28.events' | Select-Object -First 1
    if ($null -eq $gjTraceFile -or $gjTraceFile.Name -notmatch '^rugtrace-([0-9a-f]{32})-([0-9a-f]{32})\.events$') {
        throw "Expected RF02 G-J trace file not found in $tracesDir"
    }
    $sid = [guid]::Parse($Matches[1]).ToString()
    $tid = [guid]::Parse($Matches[2]).ToString()
    $p1Out = & $cliExe trace inspect --root $tracesDir --session $sid --trace $tid --limit 100 --json
    $p1Ec = $LASTEXITCODE
    $p1Obj = ($p1Out -join "`n") | ConvertFrom-Json
    if ($p1Ec -ne 0 -or $p1Obj.readStatus -ne 'Valid' -or -not $p1Obj.page.hasMore -or $p1Obj.page.returned -ne 100) {
        throw "Trace inspect page 1 failed (exit=$p1Ec readStatus=$($p1Obj.readStatus) hasMore=$($p1Obj.page.hasMore) returned=$($p1Obj.page.returned))"
    }
    $p2Out = & $cliExe trace inspect --root $tracesDir --session $sid --trace $tid --after-sequence $p1Obj.page.nextSequence --limit 100 --json
    $p2Ec = $LASTEXITCODE
    $p2Obj = ($p2Out -join "`n") | ConvertFrom-Json
    $totalPaged = [int]$p1Obj.page.returned + [int]$p2Obj.page.returned
    if ($p2Ec -ne 0 -or $p2Obj.readStatus -ne 'Valid' -or $p2Obj.page.hasMore -or $totalPaged -ne 142) {
        throw "Trace inspect page 2 failed (exit=$p2Ec hasMore=$($p2Obj.page.hasMore) total=$totalPaged)"
    }
    Log-Line "CHECK [PASS] cli_trace_inspect_pagination exit1=$p1Ec exit2=$p2Ec page1=$($p1Obj.page.returned) page2=$($p2Obj.page.returned) total=$totalPaged"

    # 6. Release documentation preview check using the SINGLE shared scripts/release-docs-allowlist.json
    $allowlistPath = Join-Path $repoRoot 'scripts\release-docs-allowlist.json'
    $pubScriptText = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'scripts\publish-rug.ps1'), [System.Text.Encoding]::UTF8)
    if ($pubScriptText -notmatch 'release-docs-allowlist\.json') {
        throw 'scripts/publish-rug.ps1 does not reference shared scripts/release-docs-allowlist.json'
    }
    $allowlistObj = [System.IO.File]::ReadAllText($allowlistPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    $sharedAllowlist = @($allowlistObj.docs)
    $rmMatch = [regex]::Match($pubScriptText, '\$readmeText = @"\r?\n([\s\S]*?)\r?\n"@')
    if (-not $rmMatch.Success) { throw 'Could not locate portable $readmeText template in publish-rug.ps1' }
    $portableReadmeText = $rmMatch.Groups[1].Value.Replace('``', '`')

    $previewRoot = Join-Path $tempBase 'release-doc-preview'
    $prevRes = Test-ReleaseDocPreview -DocsSourceRoot (Join-Path $repoRoot 'docs') -Allowlist $sharedAllowlist -PreviewRoot $previewRoot -SamplesSourceRoot (Join-Path $repoRoot 'samples') -PortableReadmeContent $portableReadmeText
    if (-not $prevRes.ok) { throw "Release doc preview failed:`n$($prevRes.errors -join "`n")" }
    Log-Line "CHECK [PASS] release_doc_preview_hygiene allowlist=$($sharedAllowlist.Count) files=$($prevRes.files) links=$($prevRes.links) devRefs=0"

    # 6b. When verifying a new RC package that bundles docs/ inside the extracted ZIP, verify the ACTUAL extracted ZIP content!
    $extractedPortable = Join-Path $cliExtract 'Rug-1.0.0-win-x64'
    $extractedDocsDir = Join-Path $extractedPortable 'docs'
    if ($RequireBundledDocs -or [System.IO.Directory]::Exists($extractedDocsDir)) {
        if (-not [System.IO.Directory]::Exists($extractedDocsDir)) {
            throw "Bundled docs/ directory missing inside extracted candidate ZIP: $extractedDocsDir"
        }
        $extMdFiles = [System.Collections.Generic.List[string]]::new()
        $extMdFiles.Add((Join-Path $extractedPortable 'README.md'))
        foreach ($relDoc in $sharedAllowlist) {
            $pDoc = Join-Path $extractedDocsDir ($relDoc.Replace('/', '\'))
            if (-not [System.IO.File]::Exists($pDoc)) { throw "Allowlisted doc missing inside extracted ZIP: docs/$relDoc" }
            $extMdFiles.Add($pDoc)
        }
        $allExtDocs = @(Get-ChildItem -LiteralPath $extractedDocsDir -Recurse -File -Filter '*.md')
        if ($allExtDocs.Count -ne $sharedAllowlist.Count) {
            throw "Extracted ZIP docs count mismatch: expected=$($sharedAllowlist.Count) actual=$($allExtDocs.Count)"
        }
        foreach ($sname in @('calculator-minimal', 'calculator-recovery')) {
            $extSampleReadme = Join-Path $extractedPortable "samples\$sname\README.md"
            if (-not [System.IO.File]::Exists($extSampleReadme)) { throw "Sample README missing in extracted ZIP: $extSampleReadme" }
            $extMdFiles.Add($extSampleReadme)
            $extSamplePlug = Join-Path $extractedPortable "samples\$sname\plugin"
            $esOut = & $cliExe plugin validate $extSamplePlug --json
            $esEc = $LASTEXITCODE
            $esObj = ($esOut -join "`n") | ConvertFrom-Json
            if ($esEc -ne 0 -or -not $esObj.ok) { throw "Extracted ZIP sample '$sname' failed CLI validate (exit=$esEc)" }
        }
        $extLinkRes = Test-MarkdownLinks -RootDir $extractedPortable -MarkdownFiles $extMdFiles.ToArray()
        if (-not $extLinkRes.ok) { throw "Extracted ZIP Markdown link check failed:`n$($extLinkRes.errors -join "`n")" }
        foreach ($em in $extMdFiles) {
            $txt = [System.IO.File]::ReadAllText($em, [System.Text.Encoding]::UTF8)
            if ($txt -match 'docs/phase5|dotnet publish|artifacts/5d01-evidence') {
                throw "Extracted ZIP doc contains forbidden repo-dev reference: $em"
            }
        }
        # Extract 2-file hello-observer directly from extracted ZIP's GettingStarted.md and validate with extracted CLI!
        $extGsTxt = [System.IO.File]::ReadAllText((Join-Path $extractedDocsDir 'plugin-development\GettingStarted.md'), [System.Text.Encoding]::UTF8)
        $extJb = [regex]::Matches($extGsTxt, '```json\r?\n([\s\S]*?)\r?\n```')
        $extLb = [regex]::Matches($extGsTxt, '```lua\r?\n([\s\S]*?)\r?\n```')
        $extHelloDir = Join-Path $tempBase 'extracted-hello-2file'
        [System.IO.Directory]::CreateDirectory($extHelloDir) | Out-Null
        [System.IO.File]::WriteAllText((Join-Path $extHelloDir 'manifest.json'), $extJb[0].Groups[1].Value, $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $extHelloDir 'main.lua'), $extLb[0].Groups[1].Value, $utf8NoBom)
        $ehOut = & $cliExe plugin validate $extHelloDir --json
        $ehEc = $LASTEXITCODE
        $ehObj = ($ehOut -join "`n") | ConvertFrom-Json
        if ($ehEc -ne 0 -or -not $ehObj.ok) { throw "Extracted ZIP hello-observer 2-file validate failed (exit=$ehEc)" }

        # Extract Input.md Lua snippet directly from extracted ZIP and validate with extracted sample resources!
        $extInTxt = [System.IO.File]::ReadAllText((Join-Path $extractedDocsDir 'plugin-development\Input.md'), [System.Text.Encoding]::UTF8)
        $extInM = [regex]::Match($extInTxt, '```lua\r?\n([\s\S]*?)\r?\n```')
        $extInDir = Join-Path $tempBase 'extracted-input-plugin'
        [System.IO.Directory]::CreateDirectory($extInDir) | Out-Null
        foreach ($rf in @('manifest.json', 'display_0.png', 'display_7.png', 'key_7.png')) {
            [System.IO.File]::Copy((Join-Path $extractedPortable "samples\calculator-minimal\plugin\$rf"), (Join-Path $extInDir $rf), $true)
        }
        [System.IO.File]::WriteAllText((Join-Path $extInDir 'main.lua'), ("function on_init()`n" + $extInM.Groups[1].Value + "`nend`nfunction on_tick() rug.sleep(60000) end`nfunction on_stop() end`n"), $utf8NoBom)
        $eiOut = & $cliExe plugin validate $extInDir --json
        $eiEc = $LASTEXITCODE
        $eiObj = ($eiOut -join "`n") | ConvertFrom-Json
        if ($eiEc -ne 0 -or -not $eiObj.ok) { throw "Extracted ZIP Input.md Lua snippet validate failed (exit=$eiEc)" }

        Log-Line "CHECK [PASS] extracted_rc_zip_docs_verified docs=$($allExtDocs.Count) mdFiles=$($extMdFiles.Count) links=$($extLinkRes.checkedLinks) helloExit=$ehEc inputExit=$eiEc"
    }

    # 7. Negative counterexample checks (9 mandatory rejections: 5 original + 4 RF01)
    $negDir = Join-Path $tempBase 'neg-checks'
    [System.IO.Directory]::CreateDirectory($negDir) | Out-Null

    # Neg 1: broken link
    $badLinkMd = Join-Path $negDir 'bad-link.md'
    [System.IO.File]::WriteAllText($badLinkMd, "See [missing](does-not-exist.md).`n", $utf8NoBom)
    $n1 = Test-MarkdownLinks -RootDir $negDir -MarkdownFiles @($badLinkMd)
    if ($n1.ok) { throw 'Neg1 failed: broken link was not rejected' }
    Log-Line 'CHECK [PASS] neg1_broken_markdown_link_rejected'

    # Neg 2: broken anchor
    $targetMd = Join-Path $negDir 'target.md'
    $badAncMd = Join-Path $negDir 'bad-anchor.md'
    [System.IO.File]::WriteAllText($targetMd, "# Real Heading`n", $utf8NoBom)
    [System.IO.File]::WriteAllText($badAncMd, "See [bad](target.md#no-such-heading).`n", $utf8NoBom)
    $n2 = Test-MarkdownLinks -RootDir $negDir -MarkdownFiles @($badAncMd)
    if ($n2.ok) { throw 'Neg2 failed: broken anchor was not rejected' }
    Log-Line 'CHECK [PASS] neg2_broken_markdown_anchor_rejected'

    # Neg 3: fabricated Lua API
    $n3 = Test-LuaApiCrossCheck -LuaRuntimePath $luaRuntimeCs -DocumentedApis ($docApis + @('rug.fake_teleport'))
    if ($n3.ok) { throw 'Neg3 failed: fabricated Lua API was not rejected' }
    Log-Line 'CHECK [PASS] neg3_fabricated_lua_api_rejected'

    # Neg 4: invalid CLI argument
    $null = & $cliExe vision match --bogus-flag 2>&1
    $n4Ec = $LASTEXITCODE
    if ($n4Ec -ne 2) { throw "Neg4 failed: expected UsageError exit=2, got $n4Ec" }
    Log-Line "CHECK [PASS] neg4_invalid_cli_argument_rejected exit=$n4Ec"

    # Neg 5: broken Lua syntax plugin
    $badPlug = Join-Path $negDir 'bad-lua-plugin'
    [System.IO.Directory]::CreateDirectory($badPlug) | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $badPlug 'manifest.json'), '{"id":"bad_lua","name":"Bad","version":"1.0.0","entry":"main.lua","targetProcess":"calc","permissions":[]}', $utf8NoBom)
    [System.IO.File]::WriteAllText((Join-Path $badPlug 'main.lua'), "function on_tick(\n  end\n", $utf8NoBom)
    $n5Out = & $cliExe plugin validate $badPlug --json
    $n5Ec = $LASTEXITCODE
    $n5Obj = ($n5Out -join "`n") | ConvertFrom-Json
    if ($n5Ec -ne 1 -or $n5Obj.ok -or ($n5Obj.diagnostics[0].code -ne 'LUA_SYNTAX_ERROR')) {
        throw "Neg5 failed: expected exit=1 LUA_SYNTAX_ERROR, got exit=$n5Ec"
    }
    Log-Line "CHECK [PASS] neg5_invalid_lua_plugin_rejected exit=$n5Ec code=$($n5Obj.diagnostics[0].code)"

    # Neg 6 (RF01): old buggy Input.md guardRegion using display_roi.x/y/width/height MUST be rejected
    $oldBuggyInputLua = @'
local req = string.format('{"guardRegion":{"x":%d,"y":%d,"width":%d,"height":%d}}', display_roi.x, display_roi.y, display_roi.width, display_roi.height)
local res = rug.click_observed(req)
'@
    $n6 = Test-InputGuardRegionExample -LuaSnippet $oldBuggyInputLua -ReferenceMainLua $refMainLua
    if ($n6.ok) { throw 'Neg6 failed: old display_roi guardRegion example was not rejected' }
    Log-Line 'CHECK [PASS] neg6_old_display_roi_guardregion_rejected'

    # Neg 7 (RF01): undeclared doc in docs/user/ MUST be rejected by bidirectional allowlist check
    $negDocsCopy = Join-Path $negDir 'docs-undeclared'
    foreach ($sub in @('user', 'plugin-development')) {
        $sd = Join-Path $negDocsCopy $sub
        [System.IO.Directory]::CreateDirectory($sd) | Out-Null
        foreach ($f in (Get-ChildItem -LiteralPath (Join-Path $repoRoot "docs\$sub") -File -Filter '*.md')) {
            [System.IO.File]::Copy($f.FullName, (Join-Path $sd $f.Name), $true)
        }
    }
    [System.IO.File]::WriteAllText((Join-Path $negDocsCopy 'user\UndeclaredExtra.md'), "# Extra`n", $utf8NoBom)
    $n7 = Test-ReleaseDocPreview -DocsSourceRoot $negDocsCopy -Allowlist $sharedAllowlist -PreviewRoot (Join-Path $negDir 'prev-undeclared') -SamplesSourceRoot (Join-Path $repoRoot 'samples') -PortableReadmeContent $portableReadmeText
    if ($n7.ok) { throw 'Neg7 failed: undeclared doc was not rejected' }
    Log-Line 'CHECK [PASS] neg7_undeclared_doc_rejected'

    # Neg 8 (RF01): missing required allowlisted doc MUST be rejected
    $n8 = Test-ReleaseDocPreview -DocsSourceRoot (Join-Path $repoRoot 'docs') -Allowlist ($sharedAllowlist + @('user/DoesNotExist.md')) -PreviewRoot (Join-Path $negDir 'prev-missing') -SamplesSourceRoot (Join-Path $repoRoot 'samples') -PortableReadmeContent $portableReadmeText
    if ($n8.ok) { throw 'Neg8 failed: missing allowlisted doc was not rejected' }
    Log-Line 'CHECK [PASS] neg8_missing_allowlisted_doc_rejected'

    # Neg 9 (RF01): allowlist omitting a referenced target (user/Troubleshooting.md) MUST be rejected by preview link check
    $negDocsOmit = Join-Path $negDir 'docs-omit-ref'
    foreach ($sub in @('user', 'plugin-development')) {
        $sd = Join-Path $negDocsOmit $sub
        [System.IO.Directory]::CreateDirectory($sd) | Out-Null
        foreach ($f in (Get-ChildItem -LiteralPath (Join-Path $repoRoot "docs\$sub") -File -Filter '*.md')) {
            if ($sub -eq 'user' -and $f.Name -eq 'Troubleshooting.md') { continue }
            [System.IO.File]::Copy($f.FullName, (Join-Path $sd $f.Name), $true)
        }
    }
    $omitAllowlist = @($sharedAllowlist | Where-Object { $_ -ne 'user/Troubleshooting.md' })
    $n9 = Test-ReleaseDocPreview -DocsSourceRoot $negDocsOmit -Allowlist $omitAllowlist -PreviewRoot (Join-Path $negDir 'prev-omit-ref') -SamplesSourceRoot (Join-Path $repoRoot 'samples') -PortableReadmeContent $portableReadmeText
    if ($n9.ok) { throw 'Neg9 failed: allowlist omitting referenced target was not rejected' }
    Log-Line 'CHECK [PASS] neg9_allowlist_missing_referenced_target_rejected'

    # 8. Verify frozen ZIP SHA-256 unchanged after all checks
    $zipAfter = Get-Sha256Lower $frozenZip
    if ($zipAfter -ne $expectedZipSha) { throw "Frozen ZIP SHA-256 changed after checks: $zipAfter" }
    Log-Line "CHECK [PASS] frozen_zip_after sha256=$zipAfter"

    Log-Line '5-AC-03 DOCS EXECUTABLE ACCEPTANCE PASS'
} finally {
    if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
        [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($LogPath))) | Out-Null
        [System.IO.File]::WriteAllText($LogPath, ($logLines -join "`n") + "`n", $utf8NoBom)
    }
    if ([System.IO.Directory]::Exists($tempBase)) {
        Remove-Item -LiteralPath $tempBase -Recurse -Force -ErrorAction SilentlyContinue
    }
}
