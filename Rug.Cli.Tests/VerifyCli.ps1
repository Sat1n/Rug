[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Platform = 'x64'
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
$cliExe = Join-Path $repoRoot "Rug.Cli\bin\$Platform\$Configuration\net10.0\rug.exe"
if (-not (Test-Path -LiteralPath $cliExe)) {
    throw "Built CLI executable not found: $cliExe"
}

function Format-WinArg([string]$Value) {
    if ($Value.Length -eq 0) { return '""' }
    if ($Value -notmatch '[\s"]') { return $Value }
    $escaped = $Value -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

function Write-Utf8NoBom([string]$Path, [string]$Content) {
    [System.IO.File]::WriteAllText($Path, $Content, [System.Text.UTF8Encoding]::new($false))
}

function Invoke-Rug {
    param([string[]]$Arguments)
    $psi = [System.Diagnostics.ProcessStartInfo]::new($cliExe)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
    if ($psi.PSObject.Properties['ArgumentList']) {
        foreach ($a in $Arguments) { [void]$psi.ArgumentList.Add($a) }
    } else {
        $psi.Arguments = (($Arguments | ForEach-Object { Format-WinArg $_ }) -join ' ')
    }
    $proc = [System.Diagnostics.Process]::Start($psi)
    $stdout = $proc.StandardOutput.ReadToEnd()
    $stderr = $proc.StandardError.ReadToEnd()
    $proc.WaitForExit()
    return [pscustomobject]@{
        ExitCode = $proc.ExitCode
        StdOut   = $stdout
        StdErr   = $stderr
    }
}

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "Assertion failed: $Message" }
}

function Parse-JsonOutput($Result, [string]$Label) {
    Assert-True ([string]::IsNullOrEmpty($Result.StdErr)) "$Label expected empty stderr under --json, got: $($Result.StdErr)"
    Assert-True (-not [string]::IsNullOrWhiteSpace($Result.StdOut)) "$Label expected JSON stdout"
    $parsed = $Result.StdOut | ConvertFrom-Json
    Assert-True ($parsed.schemaVersion -eq 1) "$Label missing schemaVersion=1"
    return $parsed
}

$workRoot = Join-Path $repoRoot ("artifacts\5a01-cli-ps-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $workRoot | Out-Null

try {
    Write-Output "=== 5A-01 PowerShell CLI Acceptance ($Configuration/$Platform) ==="
    Write-Output "CLI: $cliExe"

    # 1. --help
    $help = Invoke-Rug @('--help')
    Assert-True ($help.ExitCode -eq 0 -and $help.StdOut -match 'rug plugin validate') '--help exit/output mismatch'
    Write-Output "[PASS] --help (exit 0)"

    $subHelp = Invoke-Rug @('plugin', 'validate', '--help')
    Assert-True ($subHelp.ExitCode -eq 0 -and $subHelp.StdOut -match 'PluginUpdatePipeline') 'plugin validate --help mismatch'
    Write-Output "[PASS] plugin validate --help (exit 0)"

    # 2. Controlled plugin copy in a directory with spaces and Chinese characters
    $cnPluginDir = Join-Path $workRoot '中文 插件 测试目录\recovery probe 副本'
    New-Item -ItemType Directory -Force -Path $cnPluginDir | Out-Null
    Copy-Item -Path (Join-Path $repoRoot 'plugins\recovery_probe\*') -Destination $cnPluginDir -Recurse -Force

    # 2a. Human-readable & JSON pass
    $passHuman = Invoke-Rug @('plugin', 'validate', $cnPluginDir)
    Assert-True ($passHuman.ExitCode -eq 0 -and $passHuman.StdOut -match "OK: plugin 'recovery_probe'" -and [string]::IsNullOrEmpty($passHuman.StdErr)) 'human pass mismatch'
    $passJsonRes = Invoke-Rug @('plugin', 'validate', $cnPluginDir, '--json')
    Assert-True ($passJsonRes.ExitCode -eq 0) 'json pass exit mismatch'
    $passJson = Parse-JsonOutput $passJsonRes 'cn-pass'
    Assert-True ($passJson.ok -eq $true -and $passJson.exitCode -eq 0 -and $passJson.plugin.id -eq 'recovery_probe' -and $passJson.targetDirectory -eq $cnPluginDir) 'json pass fields mismatch'
    Write-Output "[PASS] controlled plugin (spaces + Chinese path) pass (exit 0)"

    # 2b. Introduce Lua syntax error -> locate -> fix -> pass
    $luaFile = Join-Path $cnPluginDir 'main.lua'
    $origLua = [System.IO.File]::ReadAllText($luaFile, [System.Text.Encoding]::UTF8)
    Write-Utf8NoBom $luaFile "local x = 1`nlocal y = 2`nfunction broken(`n  return x + y`nend`n"
    $luaErrRes = Invoke-Rug @('plugin', 'validate', $cnPluginDir, '--json')
    Assert-True ($luaErrRes.ExitCode -eq 1) "Lua syntax error exit=$($luaErrRes.ExitCode)"
    $luaErr = Parse-JsonOutput $luaErrRes 'lua-syntax'
    Assert-True ($luaErr.diagnostics[0].code -eq 'LUA_SYNTAX_ERROR' -and $luaErr.diagnostics[0].file -eq 'main.lua' -and $luaErr.diagnostics[0].line -ge 3) 'Lua syntax diagnostic mismatch'
    Write-Utf8NoBom $luaFile $origLua
    $luaFixedRes = Invoke-Rug @('plugin', 'validate', $cnPluginDir, '--json')
    Assert-True ($luaFixedRes.ExitCode -eq 0) 'Lua fix did not pass'
    Write-Output "[PASS] Lua syntax error -> locate (main.lua:$($luaErr.diagnostics[0].line)) -> fix & pass"

    # 2c. Introduce Config error (JSON syntax + semantic) -> locate -> fix -> pass
    $cfgFile = Join-Path $cnPluginDir 'config.json'
    Write-Utf8NoBom $cfgFile "{`n  `"fields`": [`n    { `"key`": `"中文`", `"type`": `"TextBox`", `"default`": }`n  ]`n}`n"
    $cfgJsonErrRes = Invoke-Rug @('plugin', 'validate', $cnPluginDir, '--json')
    Assert-True ($cfgJsonErrRes.ExitCode -eq 1) 'Config JSON syntax error exit mismatch'
    $cfgJsonErr = Parse-JsonOutput $cfgJsonErrRes 'config-json'
    Assert-True ($cfgJsonErr.diagnostics[0].code -eq 'CONFIG_JSON_INVALID' -and $cfgJsonErr.diagnostics[0].file -eq 'config.json' -and $cfgJsonErr.diagnostics[0].line -eq 3 -and $cfgJsonErr.diagnostics[0].column -ge 1) 'Config JSON diagnostic mismatch'

    Write-Utf8NoBom $cfgFile '{"fields":[{"key":"retries","type":"Slider","min":1,"max":5,"default":99}]}'
    $cfgSemErrRes = Invoke-Rug @('plugin', 'validate', $cnPluginDir, '--json')
    Assert-True ($cfgSemErrRes.ExitCode -eq 1) 'Config semantic error exit mismatch'
    $cfgSemErr = Parse-JsonOutput $cfgSemErrRes 'config-semantic'
    Assert-True ($cfgSemErr.diagnostics[0].code -eq 'CONFIG_INVALID' -and $cfgSemErr.diagnostics[0].file -eq 'config.json') 'Config semantic diagnostic mismatch'

    Write-Utf8NoBom $cfgFile '{"fields":[{"key":"retries","type":"Slider","min":1,"max":5,"default":3}]}'
    $cfgFixedRes = Invoke-Rug @('plugin', 'validate', $cnPluginDir, '--json')
    Assert-True ($cfgFixedRes.ExitCode -eq 0) 'Config fix did not pass'
    Write-Output "[PASS] Config JSON ($($cfgJsonErr.diagnostics[0].file):$($cfgJsonErr.diagnostics[0].line):$($cfgJsonErr.diagnostics[0].column)) + semantic -> fix & pass"

    # 3. Invalid Manifest
    $badMfDir = Join-Path $workRoot 'invalid-manifest'
    New-Item -ItemType Directory -Force -Path $badMfDir | Out-Null
    Write-Utf8NoBom (Join-Path $badMfDir 'manifest.json') '{"id":"bad_mf","name":"","version":"1.0","entry":"main.lua","targetProcess":"t","permissions":[]}'
    Write-Utf8NoBom (Join-Path $badMfDir 'main.lua') 'function on_tick() end'
    $mfRes = Invoke-Rug @('plugin', 'validate', $badMfDir, '--json')
    Assert-True ($mfRes.ExitCode -eq 1) 'Invalid manifest exit mismatch'
    $mfJson = Parse-JsonOutput $mfRes 'invalid-manifest'
    Assert-True ($mfJson.diagnostics[0].code -eq 'MANIFEST_INVALID' -and $mfJson.diagnostics[0].file -eq 'manifest.json') 'Invalid manifest diagnostic mismatch'
    Write-Output "[PASS] Invalid manifest (MANIFEST_INVALID, exit 1)"

    # 4. Invalid UI Schema
    $badUiDir = Join-Path $workRoot 'invalid-ui'
    New-Item -ItemType Directory -Force -Path $badUiDir | Out-Null
    Copy-Item -Path (Join-Path $repoRoot 'plugins\recovery_probe\*') -Destination $badUiDir -Recurse -Force
    Write-Utf8NoBom (Join-Path $badUiDir 'ui.json') '{"type":"NotAControl","id":"root"}'
    $uiRes = Invoke-Rug @('plugin', 'validate', $badUiDir, '--json')
    Assert-True ($uiRes.ExitCode -eq 1) 'Invalid UI schema exit mismatch'
    $uiJson = Parse-JsonOutput $uiRes 'invalid-ui'
    Assert-True ($uiJson.diagnostics[0].code -eq 'UI_SCHEMA_INVALID' -and $uiJson.diagnostics[0].file -eq 'ui.json') 'Invalid UI schema diagnostic mismatch'
    Write-Output "[PASS] Invalid UI schema (UI_SCHEMA_INVALID, exit 1)"

    # 5. Missing entry
    $missingEntryDir = Join-Path $workRoot 'missing-entry'
    New-Item -ItemType Directory -Force -Path $missingEntryDir | Out-Null
    Copy-Item -Path (Join-Path $repoRoot 'plugins\recovery_probe\*') -Destination $missingEntryDir -Recurse -Force
    Remove-Item -LiteralPath (Join-Path $missingEntryDir 'main.lua') -Force
    $meRes = Invoke-Rug @('plugin', 'validate', $missingEntryDir, '--json')
    Assert-True ($meRes.ExitCode -eq 1) 'Missing entry exit mismatch'
    $meJson = Parse-JsonOutput $meRes 'missing-entry'
    Assert-True ($meJson.diagnostics[0].code -eq 'ENTRY_MISSING' -and $meJson.diagnostics[0].file -eq 'main.lua') 'Missing entry diagnostic mismatch'
    Write-Output "[PASS] Missing entry (ENTRY_MISSING, exit 1)"

    # 6. Non-existent directory (exit 3)
    $noDir = Join-Path $workRoot '不存在的插件目录'
    $noDirRes = Invoke-Rug @('plugin', 'validate', $noDir, '--json')
    Assert-True ($noDirRes.ExitCode -eq 3) "Missing dir exit=$($noDirRes.ExitCode)"
    $noDirJson = Parse-JsonOutput $noDirRes 'missing-dir'
    Assert-True ($noDirJson.diagnostics[0].code -eq 'PLUGIN_DIR_NOT_FOUND' -and $noDirJson.exitCode -eq 3) 'Missing dir diagnostic mismatch'
    Write-Output "[PASS] Non-existent directory (PLUGIN_DIR_NOT_FOUND, exit 3)"

    # 7. Usage error (exit 2, default and --json)
    $usageRes = Invoke-Rug @('plugin', 'validate', '--unknown-flag')
    Assert-True ($usageRes.ExitCode -eq 2 -and $usageRes.StdErr -match 'CLI_USAGE_ERROR') 'Usage human error mismatch'
    $usageJsonRes = Invoke-Rug @('plugin', 'validate', '--json')
    Assert-True ($usageJsonRes.ExitCode -eq 2) 'Usage json error exit mismatch'
    $usageJson = Parse-JsonOutput $usageJsonRes 'usage-json'
    Assert-True ($usageJson.diagnostics[0].code -eq 'CLI_USAGE_ERROR' -and $usageJson.exitCode -eq 2) 'Usage json diagnostic mismatch'
    Write-Output "[PASS] Usage errors (CLI_USAGE_ERROR, exit 2)"

    # 8. Compile-only Lua that throws immediately on execution
    $compileOnlyDir = Join-Path $workRoot 'compile-only'
    New-Item -ItemType Directory -Force -Path $compileOnlyDir | Out-Null
    $sentinel = Join-Path $workRoot 'must-not-exist.txt'
    $escapedSentinel = $sentinel.Replace('\', '\\')
    Write-Utf8NoBom (Join-Path $compileOnlyDir 'manifest.json') '{"id":"compile_only","name":"Compile Only","version":"1.0","entry":"main.lua","targetProcess":"none","permissions":[]}'
    Write-Utf8NoBom (Join-Path $compileOnlyDir 'main.lua') "local f = io.open(`"$escapedSentinel`", `"w`")`nif f then f:write(`"ran`") f:close() end`nerror(`"immediate runtime failure`")`n"
    $coRes = Invoke-Rug @('plugin', 'validate', $compileOnlyDir, '--json')
    Assert-True ($coRes.ExitCode -eq 0 -and -not (Test-Path -LiteralPath $sentinel)) 'Compile-only Lua failed or executed!'
    $coJson = Parse-JsonOutput $coRes 'compile-only'
    Assert-True ($coJson.ok -eq $true -and $coJson.plugin.files.luaCompiled -eq 1) 'Compile-only summary mismatch'
    Write-Output "[PASS] Compile-only Lua with immediate runtime error passed without execution (exit 0)"

    # 9. Strict UTF-8 BOM & invalid-byte encoding checks (P2)
    $bomDir = Join-Path $workRoot 'encoding-bom'
    New-Item -ItemType Directory -Force -Path $bomDir | Out-Null
    $mfText = '{"id":"bom_ps","name":"BOM PS","version":"1.0","entry":"main.lua","targetProcess":"none","permissions":[]}'
    $utf8Bom = [byte[]](0xEF, 0xBB, 0xBF)
    $validBytes = [System.Text.Encoding]::UTF8.GetBytes("-- 中文`nfunction on_tick() end`n")
    $invalidBytes = [byte[]]([System.Text.Encoding]::UTF8.GetBytes("local x = 1`n-- ") + [byte[]](0xFF, 0x80, 0x0A))

    [System.IO.File]::WriteAllBytes((Join-Path $bomDir 'manifest.json'), [byte[]]($utf8Bom + [System.Text.Encoding]::UTF8.GetBytes($mfText)))
    [System.IO.File]::WriteAllBytes((Join-Path $bomDir 'main.lua'), [byte[]]($utf8Bom + $validBytes))
    $validBomRes = Invoke-Rug @('plugin', 'validate', $bomDir, '--json')
    Assert-True ($validBomRes.ExitCode -eq 0) "valid UTF-8 with BOM failed: $($validBomRes.StdOut)"
    $null = Parse-JsonOutput $validBomRes 'valid-utf8-bom'

    [System.IO.File]::WriteAllBytes((Join-Path $bomDir 'main.lua'), $invalidBytes)
    $invNoBomRes = Invoke-Rug @('plugin', 'validate', $bomDir, '--json')
    Assert-True ($invNoBomRes.ExitCode -eq 1) "invalid UTF-8 without BOM exit=$($invNoBomRes.ExitCode)"
    $invNoBom = Parse-JsonOutput $invNoBomRes 'invalid-no-bom'
    Assert-True ($invNoBom.diagnostics[0].code -eq 'FILE_ENCODING_INVALID' -and $invNoBom.diagnostics[0].file -eq 'main.lua') 'invalid-no-bom diagnostic mismatch'

    [System.IO.File]::WriteAllBytes((Join-Path $bomDir 'main.lua'), [byte[]]($utf8Bom + $invalidBytes))
    $invWithBomRes = Invoke-Rug @('plugin', 'validate', $bomDir, '--json')
    Assert-True ($invWithBomRes.ExitCode -eq 1) "invalid UTF-8 with BOM exit=$($invWithBomRes.ExitCode)"
    $invWithBom = Parse-JsonOutput $invWithBomRes 'invalid-with-bom'
    Assert-True ($invWithBom.diagnostics[0].code -eq 'FILE_ENCODING_INVALID' -and $invWithBom.diagnostics[0].file -eq 'main.lua') 'invalid-with-bom diagnostic mismatch'

    [System.IO.File]::WriteAllBytes((Join-Path $bomDir 'main.lua'), [byte[]]([byte[]](0xFF, 0xFE) + [System.Text.Encoding]::Unicode.GetBytes("function on_tick() end`n")))
    $utf16Res = Invoke-Rug @('plugin', 'validate', $bomDir, '--json')
    Assert-True ($utf16Res.ExitCode -eq 1) "UTF-16 BOM exit=$($utf16Res.ExitCode)"
    $utf16Json = Parse-JsonOutput $utf16Res 'utf16-bom'
    Assert-True ($utf16Json.diagnostics[0].code -eq 'FILE_ENCODING_INVALID' -and $utf16Json.diagnostics[0].file -eq 'main.lua') 'utf16-bom diagnostic mismatch'
    Write-Output "[PASS] Strict UTF-8 BOM checks (valid-utf8-bom=0; invalid-no-bom / invalid-with-bom / utf16-bom = 1 FILE_ENCODING_INVALID)"

    Write-Output "5A-01 POWERSHELL CLI ACCEPTANCE PASS ($Configuration/$Platform)"
}
finally {
    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force
    }
}
