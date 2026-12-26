[CmdletBinding()]
param(
    [string]$LogPath = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
$frozenZip = Join-Path $repoRoot 'artifacts\releases\1.0.0-c31d24b-win-x64\Rug-1.0.0-win-x64.zip'
$expectedZipSha = '8bf52f80ea4552af971e0ae7ac23d6aae31271efe715f22d31322e57153c6396'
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

    # 4. Extract & validate JSON/Lua examples from docs using real frozen rug.exe
    $gsText = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'docs\plugin-development\GettingStarted.md'), [System.Text.Encoding]::UTF8)
    $jsonBlocks = [regex]::Matches($gsText, '```json\r?\n([\s\S]*?)\r?\n```')
    $luaBlocks  = [regex]::Matches($gsText, '```lua\r?\n([\s\S]*?)\r?\n```')
    if ($jsonBlocks.Count -lt 1 -or $luaBlocks.Count -lt 1) { throw 'GettingStarted.md missing json/lua code blocks' }
    $helloDir = Join-Path $tempBase 'hello-observer'
    [System.IO.Directory]::CreateDirectory($helloDir) | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $helloDir 'manifest.json'), $jsonBlocks[0].Groups[1].Value, $utf8NoBom)
    [System.IO.File]::WriteAllText((Join-Path $helloDir 'main.lua'), $luaBlocks[0].Groups[1].Value, $utf8NoBom)

    # Also validate config.json from Manifest.md and ui.json from UI.md
    $mfText = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'docs\plugin-development\Manifest.md'), [System.Text.Encoding]::UTF8)
    $cfgMatch = [regex]::Match($mfText, '```json\r?\n([\s\S]*?)\r?\n```')
    if (-not $cfgMatch.Success) { throw 'Manifest.md missing config.json block' }
    [System.IO.File]::WriteAllText((Join-Path $helloDir 'config.json'), $cfgMatch.Groups[1].Value, $utf8NoBom)

    $uiText = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'docs\plugin-development\UI.md'), [System.Text.Encoding]::UTF8)
    $uiMatch = [regex]::Match($uiText, '```json\r?\n([\s\S]*?)\r?\n```')
    if (-not $uiMatch.Success) { throw 'UI.md missing ui.json block' }
    [System.IO.File]::WriteAllText((Join-Path $helloDir 'ui.json'), $uiMatch.Groups[1].Value, $utf8NoBom)

    # Parse recovery.json from Recovery.md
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

    # 6. Release documentation preview check (isolated temp dir; NEVER overwrites frozen ZIP)
    $previewRoot = Join-Path $tempBase 'release-doc-preview'
    [System.IO.Directory]::CreateDirectory($previewRoot) | Out-Null
    $previewFiles = [System.Collections.Generic.List[string]]::new()

    # Copy allowlisted docs
    foreach ($sub in @('user', 'plugin-development')) {
        $srcDir = Join-Path $repoRoot "docs\$sub"
        $dstDir = Join-Path $previewRoot "docs\$sub"
        [System.IO.Directory]::CreateDirectory($dstDir) | Out-Null
        foreach ($f in (Get-ChildItem -LiteralPath $srcDir -File -Filter '*.md')) {
            $dst = Join-Path $dstDir $f.Name
            Copy-Item -LiteralPath $f.FullName -Destination $dst -Force
            $previewFiles.Add($dst)
        }
    }
    # Copy sample READMEs & plugins
    foreach ($sname in @('calculator-minimal', 'calculator-recovery')) {
        $dstSample = Join-Path $previewRoot "samples\$sname"
        $dstPlug = Join-Path $dstSample 'plugin'
        [System.IO.Directory]::CreateDirectory($dstPlug) | Out-Null
        $dstReadme = Join-Path $dstSample 'README.md'
        Copy-Item -LiteralPath (Join-Path $repoRoot "samples\$sname\README.md") -Destination $dstReadme -Force
        $previewFiles.Add($dstReadme)
        foreach ($pf in (Get-ChildItem -LiteralPath (Join-Path $repoRoot "samples\$sname\plugin") -File)) {
            Copy-Item -LiteralPath $pf.FullName -Destination (Join-Path $dstPlug $pf.Name) -Force
        }
    }
    # Write portable README preview
    $portableReadme = Join-Path $previewRoot 'README.md'
    $pubScriptText = [System.IO.File]::ReadAllText((Join-Path $repoRoot 'scripts\publish-rug.ps1'), [System.Text.Encoding]::UTF8)
    $rmMatch = [regex]::Match($pubScriptText, '\$readmeText = @"\r?\n([\s\S]*?)\r?\n"@')
    if (-not $rmMatch.Success) { throw 'Could not locate portable $readmeText template in publish-rug.ps1' }
    [System.IO.File]::WriteAllText($portableReadme, $rmMatch.Groups[1].Value.Replace('``', '`'), $utf8NoBom)
    $previewFiles.Add($portableReadme)

    $prevLinkRes = Test-MarkdownLinks -RootDir $previewRoot -MarkdownFiles $previewFiles.ToArray()
    if (-not $prevLinkRes.ok) { throw "Release doc preview link check failed:`n$($prevLinkRes.errors -join "`n")" }
    foreach ($pf in $previewFiles) {
        $txt = [System.IO.File]::ReadAllText($pf, [System.Text.Encoding]::UTF8)
        if ($txt -match 'docs/phase5|dotnet publish|artifacts/5d01-evidence') {
            throw "Release doc preview file contains forbidden repo-dev reference: $pf"
        }
    }
    Log-Line "CHECK [PASS] release_doc_preview_hygiene files=$($previewFiles.Count) links=$($prevLinkRes.checkedLinks) devRefs=0"

    # 7. Negative counterexample checks (5 mandatory rejections)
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
