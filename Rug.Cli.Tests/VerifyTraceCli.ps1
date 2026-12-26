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

$sampleRoot = Join-Path $repoRoot 'tests\samples\execution-trace'
$sampleSession = '24965bef-6638-4ff3-b61a-1ee030bc0b39'
$sampleRunTrace = '10c54170-f37a-4923-b3b6-12109863cdad'
$sampleClickOp = 'ef71caad-7231-4230-8caa-715990f9e085'
$sampleStem = 'rugtrace-' + ($sampleSession -replace '-', '') + '-' + ($sampleRunTrace -replace '-', '')
$sampleSeal = 'rugtrace-' + ($sampleSession -replace '-', '') + '-00000000000000000000000000000000.closed'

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

function Get-Sha256Hex([byte[]]$Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash($Bytes)
        return ([System.BitConverter]::ToString($hash) -replace '-', '')
    } finally {
        $sha.Dispose()
    }
}

function New-TraceEnvelope([string]$CompactPayloadJson) {
    $utf8 = [System.Text.UTF8Encoding]::new($false)
    $checksum = Get-Sha256Hex ($utf8.GetBytes($CompactPayloadJson))
    return '{"checksum":"' + $checksum + '","payload":' + $CompactPayloadJson + '}'
}

function Get-DirSnapshot([string]$Dir) {
    $map = @{}
    Get-ChildItem -LiteralPath $Dir -File -Recurse | ForEach-Object {
        $rel = $_.FullName.Substring($Dir.Length).TrimStart('\')
        $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
        $map[$rel] = "$($bytes.Length):$(Get-Sha256Hex $bytes)"
    }
    return $map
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
    Assert-True ($parsed.schemaVersion -eq 1 -and $parsed.command -eq 'trace.inspect') "$Label schemaVersion/command mismatch"
    return $parsed
}

$workRoot = Join-Path $repoRoot ("artifacts\5a02-cli-ps-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $workRoot | Out-Null

try {
    Write-Output "=== 5A-02 PowerShell Trace CLI Acceptance ($Configuration/$Platform) ==="
    Write-Output "CLI: $cliExe"

    # 1. Help
    $h0 = Invoke-Rug @('--help')
    Assert-True ($h0.ExitCode -eq 0 -and $h0.StdOut -match 'rug trace inspect') '--help missing trace inspect'
    $h1 = Invoke-Rug @('trace', 'inspect', '--help')
    Assert-True ($h1.ExitCode -eq 0 -and $h1.StdOut -match 'TraceFileStore\.Read') 'trace inspect --help mismatch'
    Write-Output "[PASS] --help & trace inspect --help (exit 0)"

    # 2. Controlled sample: read-only check + small-page continuous pagination (limit=5)
    $beforeSnap = Get-DirSnapshot $sampleRoot
    $allSeqs = New-Object System.Collections.Generic.List[long]
    $cursor = 0L
    $pages = 0
    while ($true) {
        $pages++
        $res = Invoke-Rug @(
            'trace', 'inspect',
            '--root', $sampleRoot,
            '--session', $sampleSession,
            '--trace', $sampleRunTrace,
            '--after-sequence', $cursor.ToString(),
            '--limit', '5',
            '--json')
        Assert-True ($res.ExitCode -eq 0) "sample page $pages exit=$($res.ExitCode)"
        $json = Parse-JsonOutput $res "sample-page-$pages"
        Assert-True ($json.ok -eq $true -and $json.readStatus -eq 'Valid' -and $json.integrity.complete -eq $true) "sample page $pages status mismatch"
        foreach ($ev in $json.events) {
            [void]$allSeqs.Add([long]$ev.sequence)
        }
        if ($null -eq $json.page.nextSequence) {
            Assert-True ($json.page.hasMore -eq $false) "sample page $pages hasMore should be false"
            break
        }
        Assert-True ($json.page.hasMore -eq $true) "sample page $pages hasMore should be true"
        $cursor = [long]$json.page.nextSequence
        Assert-True ($pages -le 20) 'pagination loop guard'
    }
    Assert-True ($allSeqs.Count -eq 36) "expected 36 events, got $($allSeqs.Count)"
    for ($i = 0; $i -lt 36; $i++) {
        Assert-True ($allSeqs[$i] -eq ($i + 1)) "sequence mismatch at index ${i}: $($allSeqs[$i])"
    }
    Write-Output "[PASS] controlled sample continuous pagination (8 pages, limit=5, exact seq 1..36, exit 0)"

    # 3. Filter by operationId with small-page pagination (limit=4) + unmatched filter
    $opSeqs = New-Object System.Collections.Generic.List[long]
    $opCursor = 0L
    $sawAuth = $false; $sawVal = $false; $sawWorkEnd = $false; $sawCallerRet = $false
    while ($true) {
        $res = Invoke-Rug @(
            'trace', 'inspect',
            '--root', $sampleRoot,
            '--session', $sampleSession,
            '--trace', $sampleRunTrace,
            '--operation-id', $sampleClickOp,
            '--after-sequence', $opCursor.ToString(),
            '--limit', '4',
            '--json')
        Assert-True ($res.ExitCode -eq 0) "op filter exit=$($res.ExitCode)"
        $json = Parse-JsonOutput $res 'op-filter'
        foreach ($ev in $json.events) {
            Assert-True ($ev.operationId -eq $sampleClickOp) 'op filter leaked non-matching opId'
            [void]$opSeqs.Add([long]$ev.sequence)
            if ($ev.kind -eq 'Authorized' -and $ev.authorization.decision -eq 'Allowed') { $sawAuth = $true }
            if ($ev.kind -eq 'Validation' -and $null -ne $ev.observation.frameId -and $ev.observation.validationFrames.Count -ge 1) { $sawVal = $true }
            if ($ev.kind -eq 'WorkCompleted') { $sawWorkEnd = $true }
            if ($ev.kind -eq 'CallerReturned') { $sawCallerRet = $true }
        }
        if ($null -eq $json.page.nextSequence) { break }
        $opCursor = [long]$json.page.nextSequence
    }
    Assert-True ($opSeqs.Count -eq 14 -and $opSeqs[0] -eq 15 -and $opSeqs[13] -eq 28) "expected op seq 15..28, got count=$($opSeqs.Count)"
    Assert-True ($sawAuth -and $sawVal -and $sawWorkEnd -and $sawCallerRet) 'op filter missing expected event kinds'

    $unmatchedRes = Invoke-Rug @(
        'trace', 'inspect',
        '--root', $sampleRoot,
        '--session', $sampleSession,
        '--trace', $sampleRunTrace,
        '--operation-id', ([Guid]::NewGuid().ToString()),
        '--json')
    Assert-True ($unmatchedRes.ExitCode -eq 0) "unmatched filter exit=$($unmatchedRes.ExitCode)"
    $unmatchedJson = Parse-JsonOutput $unmatchedRes 'unmatched-filter'
    Assert-True ($unmatchedJson.readStatus -eq 'Valid' -and $unmatchedJson.events.Count -eq 0 -and $unmatchedJson.page.returned -eq 0) 'unmatched filter payload mismatch'

    # Human summary check on controlled sample
    $humanRes = Invoke-Rug @(
        'trace', 'inspect',
        '--root', $sampleRoot,
        '--session', $sampleSession,
        '--trace', $sampleRunTrace,
        '--operation-id', $sampleClickOp,
        '--limit', '5')
    Assert-True ($humanRes.ExitCode -eq 0 -and [string]::IsNullOrEmpty($humanRes.StdErr) -and $humanRes.StdOut -match 'Trace Integrity: Valid \(complete=true' -and $humanRes.StdOut -match 'auth=Allowed') 'human output mismatch'

    # Verify sample directory strictly untouched
    $afterSnap = Get-DirSnapshot $sampleRoot
    Assert-True ($beforeSnap.Count -eq $afterSnap.Count) 'sample dir file count changed!'
    foreach ($k in $beforeSnap.Keys) {
        Assert-True ($afterSnap[$k] -eq $beforeSnap[$k]) "sample file mutated: $k"
    }
    Write-Output "[PASS] operationId filter (14 events seq 15..28), unmatched filter (0 events, exit 0), human output & read-only guarantee"

    # 4. Chinese + space path copy (--root <dir> and --root=<dir>)
    $cnRoot = Join-Path $workRoot '中文 轨迹 根目录\sample 副本'
    New-Item -ItemType Directory -Force -Path $cnRoot | Out-Null
    Copy-Item -Path (Join-Path $sampleRoot '*') -Destination $cnRoot -Force
    $cnRes = Invoke-Rug @('trace', 'inspect', '--root', $cnRoot, '--session', $sampleSession, '--trace', $sampleRunTrace, '--limit', '3', '--json')
    Assert-True ($cnRes.ExitCode -eq 0) 'Chinese+space --root <dir> failed'
    $cnJson = Parse-JsonOutput $cnRes 'cn-root'
    Assert-True ($cnJson.query.root -eq $cnRoot -and $cnJson.events.Count -eq 3) 'Chinese+space --root <dir> payload mismatch'

    $cnInlineRes = Invoke-Rug @('trace', 'inspect', "--root=$cnRoot", "--session=$sampleSession", "--trace=$sampleRunTrace", '--limit=3', '--json')
    Assert-True ($cnInlineRes.ExitCode -eq 0) 'Chinese+space --root=<dir> failed'
    $cnInlineJson = Parse-JsonOutput $cnInlineRes 'cn-inline-root'
    Assert-True ($cnInlineJson.query.root -eq $cnRoot -and $cnInlineJson.events.Count -eq 3) 'Chinese+space --root=<dir> payload mismatch'
    Write-Output "[PASS] Chinese + space root directory (--root <dir> and --root=<dir>, exit 0)"

    # 5. Incomplete: unsealed (.closed deleted) & truncated (.events partial line)
    $unsealedRoot = Join-Path $workRoot 'incomplete-unsealed'
    New-Item -ItemType Directory -Force -Path $unsealedRoot | Out-Null
    Copy-Item -Path (Join-Path $sampleRoot '*') -Destination $unsealedRoot -Force
    Remove-Item -LiteralPath (Join-Path $unsealedRoot $sampleSeal) -Force
    $unsealedRes = Invoke-Rug @('trace', 'inspect', '--root', $unsealedRoot, '--session', $sampleSession, '--trace', $sampleRunTrace, '--limit', '5', '--json')
    Assert-True ($unsealedRes.ExitCode -eq 1) "unsealed exit=$($unsealedRes.ExitCode)"
    $unsealedJson = Parse-JsonOutput $unsealedRes 'unsealed'
    Assert-True ($unsealedJson.readStatus -eq 'Incomplete' -and $unsealedJson.integrity.complete -eq $false -and $unsealedJson.events.Count -eq 5 -and $unsealedJson.page.nextSequence -eq 5 -and $unsealedJson.diagnostics[0].code -eq 'TRACE_INCOMPLETE') 'unsealed payload mismatch'

    $truncRoot = Join-Path $workRoot 'incomplete-truncated'
    New-Item -ItemType Directory -Force -Path $truncRoot | Out-Null
    Copy-Item -Path (Join-Path $sampleRoot '*') -Destination $truncRoot -Force
    $truncEvents = Join-Path $truncRoot ($sampleStem + '.events')
    [System.IO.File]::AppendAllText($truncEvents, '{"checksum":"partial', [System.Text.UTF8Encoding]::new($false))
    $truncRes = Invoke-Rug @('trace', 'inspect', '--root', $truncRoot, '--session', $sampleSession, '--trace', $sampleRunTrace, '--json')
    Assert-True ($truncRes.ExitCode -eq 1) "truncated exit=$($truncRes.ExitCode)"
    $truncJson = Parse-JsonOutput $truncRes 'truncated'
    Assert-True ($truncJson.readStatus -eq 'Incomplete' -and $truncJson.events.Count -eq 36 -and $truncJson.diagnostics[0].code -eq 'TRACE_INCOMPLETE') 'truncated payload mismatch'
    Write-Output "[PASS] Incomplete (unsealed prefix=5/next=5, truncated prefix=36, exit 1, TRACE_INCOMPLETE)"

    # 6. Corrupt (checksum tampered)
    $corruptRoot = Join-Path $workRoot 'corrupt'
    New-Item -ItemType Directory -Force -Path $corruptRoot | Out-Null
    Copy-Item -Path (Join-Path $sampleRoot '*') -Destination $corruptRoot -Force
    $corruptEvents = Join-Path $corruptRoot ($sampleStem + '.events')
    $raw = [System.IO.File]::ReadAllText($corruptEvents, [System.Text.UTF8Encoding]::new($false))
    $idx = $raw.IndexOf('"checksum":"')
    Assert-True ($idx -ge 0) 'checksum marker missing'
    $flip = if ($raw[$idx + 12] -eq '0') { '1' } else { '0' }
    Write-Utf8NoBom $corruptEvents ($raw.Substring(0, $idx + 12) + $flip + $raw.Substring($idx + 13))
    $corruptRes = Invoke-Rug @('trace', 'inspect', '--root', $corruptRoot, '--session', $sampleSession, '--trace', $sampleRunTrace, '--json')
    Assert-True ($corruptRes.ExitCode -eq 1) "corrupt exit=$($corruptRes.ExitCode)"
    $corruptJson = Parse-JsonOutput $corruptRes 'corrupt'
    Assert-True ($corruptJson.readStatus -eq 'Corrupt' -and $corruptJson.events.Count -eq 0 -and $corruptJson.diagnostics[0].code -eq 'TRACE_CORRUPT') 'corrupt payload mismatch'
    Write-Output "[PASS] Corrupt checksum (exit 1, TRACE_CORRUPT)"

    # 7. UnsupportedFormat (valid checksum, schemaVersion=2 in .summary)
    $unsupRoot = Join-Path $workRoot 'unsupported-format'
    New-Item -ItemType Directory -Force -Path $unsupRoot | Out-Null
    Copy-Item -Path (Join-Path $sampleRoot '*') -Destination $unsupRoot -Force
    $sumFile = Join-Path $unsupRoot ($sampleStem + '.summary')
    $sumRaw = [System.IO.File]::ReadAllText($sumFile, [System.Text.UTF8Encoding]::new($false))
    $payloadIdx = $sumRaw.IndexOf('"payload":')
    Assert-True ($payloadIdx -ge 0) 'summary payload marker missing'
    $payloadJson = $sumRaw.Substring($payloadIdx + 10)
    $payloadJson = $payloadJson.Substring(0, $payloadJson.Length - 1)
    $v2Payload = $payloadJson.Replace('"schemaVersion":1', '"schemaVersion":2')
    Assert-True ($v2Payload -ne $payloadJson) 'schemaVersion replacement had no effect'
    Write-Utf8NoBom $sumFile (New-TraceEnvelope $v2Payload)
    $unsupRes = Invoke-Rug @('trace', 'inspect', '--root', $unsupRoot, '--session', $sampleSession, '--trace', $sampleRunTrace, '--json')
    Assert-True ($unsupRes.ExitCode -eq 1) "unsupported exit=$($unsupRes.ExitCode)"
    $unsupJson = Parse-JsonOutput $unsupRes 'unsupported'
    Assert-True ($unsupJson.readStatus -eq 'UnsupportedFormat' -and $unsupJson.events.Count -eq 0 -and $unsupJson.diagnostics[0].code -eq 'TRACE_UNSUPPORTED_FORMAT') 'unsupported payload mismatch'
    Write-Output "[PASS] UnsupportedFormat schemaVersion=2 (exit 1, TRACE_UNSUPPORTED_FORMAT)"

    # 8. CapacityExceeded (.events > 1 MiB)
    $capRoot = Join-Path $workRoot 'capacity-exceeded'
    New-Item -ItemType Directory -Force -Path $capRoot | Out-Null
    Copy-Item -Path (Join-Path $sampleRoot '*') -Destination $capRoot -Force
    $capEvents = Join-Path $capRoot ($sampleStem + '.events')
    $big = New-Object byte[] (1024 * 1024 + 64)
    [System.IO.File]::WriteAllBytes($capEvents, $big)
    $capRes = Invoke-Rug @('trace', 'inspect', '--root', $capRoot, '--session', $sampleSession, '--trace', $sampleRunTrace, '--json')
    Assert-True ($capRes.ExitCode -eq 1) "capacity exit=$($capRes.ExitCode)"
    $capJson = Parse-JsonOutput $capRes 'capacity'
    Assert-True ($capJson.readStatus -eq 'CapacityExceeded' -and $capJson.events.Count -eq 0 -and $capJson.diagnostics[0].code -eq 'TRACE_CAPACITY_EXCEEDED') 'capacity payload mismatch'
    Write-Output "[PASS] CapacityExceeded >1 MiB (exit 1, TRACE_CAPACITY_EXCEEDED)"

    # 9. NotFound (missing trace, missing root, file-as-root -> exit 3)
    $nfTraceRes = Invoke-Rug @('trace', 'inspect', '--root', $sampleRoot, '--session', $sampleSession, '--trace', ([Guid]::NewGuid().ToString()), '--json')
    Assert-True ($nfTraceRes.ExitCode -eq 3) "missing trace exit=$($nfTraceRes.ExitCode)"
    $nfTraceJson = Parse-JsonOutput $nfTraceRes 'notfound-trace'
    Assert-True ($nfTraceJson.readStatus -eq 'NotFound' -and $nfTraceJson.diagnostics[0].code -eq 'TRACE_NOT_FOUND') 'missing trace payload mismatch'

    $nfRootRes = Invoke-Rug @('trace', 'inspect', '--root', (Join-Path $workRoot '不存在的轨迹目录'), '--session', $sampleSession, '--trace', $sampleRunTrace, '--json')
    Assert-True ($nfRootRes.ExitCode -eq 3) "missing root exit=$($nfRootRes.ExitCode)"
    $nfRootJson = Parse-JsonOutput $nfRootRes 'notfound-root'
    Assert-True ($nfRootJson.readStatus -eq 'NotFound' -and $nfRootJson.diagnostics[0].code -eq 'TRACE_ROOT_NOT_FOUND') 'missing root payload mismatch'

    $fileRoot = Join-Path $workRoot 'not-a-dir.txt'
    Write-Utf8NoBom $fileRoot 'hi'
    $fileRootRes = Invoke-Rug @('trace', 'inspect', '--root', $fileRoot, '--session', $sampleSession, '--trace', $sampleRunTrace, '--json')
    Assert-True ($fileRootRes.ExitCode -eq 3) "file root exit=$($fileRootRes.ExitCode)"
    $fileRootJson = Parse-JsonOutput $fileRootRes 'file-root'
    Assert-True ($fileRootJson.readStatus -eq 'NotFound' -and $fileRootJson.diagnostics[0].code -eq 'TRACE_ROOT_NOT_DIRECTORY') 'file root payload mismatch'
    Write-Output "[PASS] NotFound (TRACE_NOT_FOUND / TRACE_ROOT_NOT_FOUND / TRACE_ROOT_NOT_DIRECTORY, exit 3)"

    # 10. Usage errors (exit 2), including missing value followed by option & duplicate --json
    $u1 = Invoke-Rug @('trace', 'inspect', '--root', $sampleRoot, '--session', $sampleSession, '--trace', $sampleRunTrace, '--limit', '257', '--json')
    Assert-True ($u1.ExitCode -eq 2) "limit 257 exit=$($u1.ExitCode)"
    $u1Json = Parse-JsonOutput $u1 'usage-limit'
    Assert-True ($u1Json.diagnostics[0].code -eq 'CLI_USAGE_ERROR') 'usage json code mismatch'

    $u2 = Invoke-Rug @('trace', 'inspect', '--root', $sampleRoot, '--session', 'bad-guid', '--trace', $sampleRunTrace)
    Assert-True ($u2.ExitCode -eq 2 -and $u2.StdErr -match 'CLI_USAGE_ERROR') 'usage human mismatch'

    # Review P2: --root followed directly by --json must not swallow --json as root directory
    $uMissRootJson = Invoke-Rug @('trace', 'inspect', '--session', $sampleSession, '--trace', $sampleRunTrace, '--root', '--json')
    Assert-True ($uMissRootJson.ExitCode -eq 2) "missing --root before --json exit=$($uMissRootJson.ExitCode), stderr=$($uMissRootJson.StdErr)"
    $uMissRootJsonObj = Parse-JsonOutput $uMissRootJson 'missing-root-before-json'
    Assert-True ($uMissRootJsonObj.ok -eq $false -and $uMissRootJsonObj.exitCode -eq 2 -and $uMissRootJsonObj.diagnostics[0].code -eq 'CLI_USAGE_ERROR') 'missing --root before --json payload mismatch'

    $uMissRootOpt = Invoke-Rug @('trace', 'inspect', '--root', '--session', $sampleSession, '--trace', $sampleRunTrace, '--json')
    Assert-True ($uMissRootOpt.ExitCode -eq 2) "missing --root before --session exit=$($uMissRootOpt.ExitCode)"
    $uMissRootOptObj = Parse-JsonOutput $uMissRootOpt 'missing-root-before-session'
    Assert-True ($uMissRootOptObj.diagnostics[0].code -eq 'CLI_USAGE_ERROR') 'missing --root before --session payload mismatch'

    $uMissOpJson = Invoke-Rug @('trace', 'inspect', '--root', $sampleRoot, '--session', $sampleSession, '--trace', $sampleRunTrace, '--operation-id', '--json')
    Assert-True ($uMissOpJson.ExitCode -eq 2) "missing --operation-id before --json exit=$($uMissOpJson.ExitCode)"
    $uMissOpJsonObj = Parse-JsonOutput $uMissOpJson 'missing-op-before-json'
    Assert-True ($uMissOpJsonObj.diagnostics[0].code -eq 'CLI_USAGE_ERROR') 'missing --operation-id before --json payload mismatch'

    $uMissRootInlineEmpty = Invoke-Rug @('trace', 'inspect', '--root=', '--session', $sampleSession, '--trace', $sampleRunTrace, '--json')
    Assert-True ($uMissRootInlineEmpty.ExitCode -eq 2) "empty --root= exit=$($uMissRootInlineEmpty.ExitCode)"
    $uMissRootInlineEmptyObj = Parse-JsonOutput $uMissRootInlineEmpty 'empty-root-inline'
    Assert-True ($uMissRootInlineEmptyObj.diagnostics[0].code -eq 'CLI_USAGE_ERROR') 'empty --root= payload mismatch'

    # Review P2: repeated --json must be rejected with 2 / CLI_USAGE_ERROR and single JSON output
    $uDupJson = Invoke-Rug @('trace', 'inspect', '--root', $sampleRoot, '--session', $sampleSession, '--trace', $sampleRunTrace, '--json', '--json')
    Assert-True ($uDupJson.ExitCode -eq 2) "duplicate --json exit=$($uDupJson.ExitCode)"
    $uDupJsonObj = Parse-JsonOutput $uDupJson 'duplicate-json'
    Assert-True ($uDupJsonObj.ok -eq $false -and $uDupJsonObj.exitCode -eq 2 -and $uDupJsonObj.diagnostics[0].code -eq 'CLI_USAGE_ERROR') 'duplicate --json payload mismatch'

    Write-Output "[PASS] Usage errors including missing value before option & duplicate --json (CLI_USAGE_ERROR, exit 2)"

    # 11. Valid trace containing business failure, denied auth, uncertain outcome & unknown fields
    $bizRoot = Join-Path $workRoot 'valid-business-failure'
    New-Item -ItemType Directory -Force -Path $bizRoot | Out-Null
    $bizSession = [Guid]::NewGuid().ToString()
    $bizTrace = [Guid]::NewGuid().ToString()
    $bizOp = [Guid]::NewGuid().ToString()
    $bizObs = [Guid]::NewGuid().ToString()
    $bizFrame = [Guid]::NewGuid().ToString()
    $bizStem = Join-Path $bizRoot ('rugtrace-' + ($bizSession -replace '-', '') + '-' + ($bizTrace -replace '-', ''))
    $bizSeal = Join-Path $bizRoot ('rugtrace-' + ($bizSession -replace '-', '') + '-00000000000000000000000000000000.closed')

    $ev1Payload = '{"schemaVersion":1,"hostSessionId":"' + $bizSession + '","traceId":"' + $bizTrace + '","sequence":1,"run":null,"origin":null,"operationId":"' + $bizOp + '","correlationId":"c1","executionId":null,"caller":"lua","source":1,"operation":"ClickObserved","requestedTarget":null,"kind":2,"utc":"2026-11-30T08:00:00Z","monotonicTicks":100,"monotonicFrequency":10000000,"clockDomain":"QPC","status":"Rejected","error":"PermissionDenied","reason":"MissingInputClick","outcomeUncertain":null,"authorization":{"decision":"Denied","required":["input.click"],"revision":null,"missing":["input.click"]},"observation":null,"observationState":1,"validationState":2,"recovery":null}'
    $ev2Payload = '{"schemaVersion":1,"hostSessionId":"' + $bizSession + '","traceId":"' + $bizTrace + '","sequence":2,"run":null,"origin":null,"operationId":"' + $bizOp + '","correlationId":"c1","executionId":null,"caller":"lua","source":1,"operation":"ClickObserved","requestedTarget":null,"kind":4,"utc":"2026-11-30T08:00:00.500Z","monotonicTicks":150,"monotonicFrequency":10000000,"clockDomain":"QPC","status":"Started","error":null,"reason":null,"outcomeUncertain":null,"authorization":null,"observation":null,"observationState":0,"validationState":0,"recovery":null}'
    $ev3Payload = '{"schemaVersion":1,"hostSessionId":"' + $bizSession + '","traceId":"' + $bizTrace + '","sequence":3,"run":null,"origin":null,"operationId":"' + $bizOp + '","correlationId":"c1","executionId":null,"caller":"lua","source":1,"operation":"ClickObserved","requestedTarget":null,"kind":10,"utc":"2026-11-30T08:00:01Z","monotonicTicks":200,"monotonicFrequency":10000000,"clockDomain":"QPC","status":"Failed","error":"SceneChanged","reason":"ValidationStale","outcomeUncertain":true,"authorization":null,"observation":{"observationId":"' + $bizObs + '","frameId":"' + $bizFrame + '","policyId":"click.default","clientPoint":null,"validationFrames":null,"timeRejection":null,"candidate":null},"observationState":3,"validationState":2,"recovery":null}'
    $ev4Payload = '{"schemaVersion":1,"hostSessionId":"' + $bizSession + '","traceId":"' + $bizTrace + '","sequence":4,"run":null,"origin":null,"operationId":"' + $bizOp + '","correlationId":"c1","executionId":null,"caller":"lua","source":1,"operation":"ClickObserved","requestedTarget":null,"kind":11,"utc":"2026-11-30T08:00:02Z","monotonicTicks":300,"monotonicFrequency":10000000,"clockDomain":"QPC","status":"Failed","error":"PostConditionFailed","reason":null,"outcomeUncertain":null,"authorization":null,"observation":null,"observationState":0,"validationState":0,"recovery":null}'
    $sumPayload = '{"schemaVersion":1,"hostSessionId":"' + $bizSession + '","traceId":"' + $bizTrace + '","run":null,"firstPersisted":1,"lastPersisted":4,"persistedEvents":4,"droppedEvents":0,"runCleanupCompleted":false,"recordingClosed":true,"incomplete":false,"actualWorkOutstanding":0,"recordedEvents":4,"lastRecorded":4,"cleanupSucceeded":null}'
    $sealPayload = '{"schemaVersion":1,"hostSessionId":"' + $bizSession + '","closed":true,"droppedEvents":0}'

    $eventsContent = (New-TraceEnvelope $ev1Payload) + "`n" + (New-TraceEnvelope $ev2Payload) + "`n" + (New-TraceEnvelope $ev3Payload) + "`n" + (New-TraceEnvelope $ev4Payload) + "`n"
    Write-Utf8NoBom ($bizStem + '.events') $eventsContent
    Write-Utf8NoBom ($bizStem + '.summary') (New-TraceEnvelope $sumPayload)
    Write-Utf8NoBom $bizSeal (New-TraceEnvelope $sealPayload)

    $bizRes = Invoke-Rug @('trace', 'inspect', '--root', $bizRoot, '--session', $bizSession, '--trace', $bizTrace, '--json')
    Assert-True ($bizRes.ExitCode -eq 0) "Valid failure trace exit=$($bizRes.ExitCode), out=$($bizRes.StdOut)"
    $bizJson = Parse-JsonOutput $bizRes 'valid-business-failure'
    Assert-True ($bizJson.ok -eq $true -and $bizJson.readStatus -eq 'Valid' -and $null -eq $bizJson.summary.cleanupSucceeded -and $null -eq $bizJson.summary.run) 'Valid failure trace summary mismatch'
    Assert-True ($bizJson.events[0].kind -eq 'Rejected' -and $bizJson.events[0].authorization.decision -eq 'Denied' -and $null -eq $bizJson.events[0].authorization.revision) 'Valid failure event 1 mismatch'
    Assert-True ($bizJson.events[2].kind -eq 'CallerReturned' -and $bizJson.events[2].status -eq 'Failed' -and $bizJson.events[2].outcomeUncertain -eq $true -and $null -eq $bizJson.events[2].observation.validationFrames) 'Valid failure event 3 mismatch'
    Assert-True ($bizJson.events[3].kind -eq 'WorkCompleted' -and $bizJson.events[3].status -eq 'Failed' -and $null -eq $bizJson.events[3].outcomeUncertain) 'Valid failure event 4 mismatch'

    $bizHuman = Invoke-Rug @('trace', 'inspect', '--root', $bizRoot, '--session', $bizSession, '--trace', $bizTrace)
    Assert-True ($bizHuman.ExitCode -eq 0 -and $bizHuman.StdOut -match 'Trace Integrity: Valid' -and $bizHuman.StdOut -match 'succeeded=unknown' -and $bizHuman.StdOut -match 'auth=Denied\(required=input\.click rev=unknown missing=input\.click\)' -and $bizHuman.StdOut -match 'valFrames=unknown' -and $bizHuman.StdOut -match 'outcomeUncertain=unknown') 'Valid failure human output mismatch'
    Write-Output "[PASS] Valid trace preserves business failures, denied auth, separate CallerReturned/WorkCompleted & unknown fields (exit 0)"

    Write-Output "5A-02 POWERSHELL TRACE CLI ACCEPTANCE PASS ($Configuration/$Platform)"
}
finally {
    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force
    }
}
