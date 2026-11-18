[CmdletBinding()]
param(
    [switch]$Live,
    [switch]$Help,
    [switch]$Semantic,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [string]$BaseUri = 'http://127.0.0.1:9090/',
    [string]$ModelId = 'Qwen3.8-27B-UD-Q4_K_XL',
    [string]$ImageConfig = 'docs/phase4/vlm-images.example.json',
    [string]$OutputRoot = 'artifacts/4a05',
    [ValidateSet('A','B','C','D','D1','D2','E','F','G','H')][string[]]$Scene,
    [string]$ModelFile = 'E:\LLM\GGUF\Qwen3.8-27B-UD-Q4_K_XL\Qwen3.8-27B-UD-Q4_K_XL.gguf',
    [string]$ProjectorFile = 'E:\LLM\GGUF\Qwen3.8-27B-UD-Q4_K_XL\mmproj-BF16.gguf'
)
$ErrorActionPreference = 'Stop'
if ($Help -or -not $Live) {
    Write-Output 'Opt in after starting the user-owned router and arranging keyboard/mouse idle time:'
    Write-Output '.\tests\run_live_vlm_recovery.ps1 -Live -Configuration Debug'
    Write-Output '.\tests\run_live_vlm_recovery.ps1 -Semantic -Live -Configuration Debug'
    Write-Output 'Semantic options: -BaseUri -ModelId -ModelFile -ProjectorFile -ImageConfig -OutputRoot -Scene A,B,C,D1,D2,E,F,G,H.'
    Write-Output 'Without -Live the runner performs no network or desktop work.'
    exit 0
}
$repo = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $repo
if ($Semantic) {
    $origin = [uri]$BaseUri
    if (!$origin.IsAbsoluteUri -or !$origin.IsLoopback -or $origin.Scheme -notin @('http','https') -or
        $origin.PathAndQuery -ne '/' -or $origin.Fragment -or $origin.UserInfo -or
        [string]::IsNullOrWhiteSpace($ModelId) -or $ModelId.Length -gt 256) { throw 'Semantic matrix requires a loopback HTTP(S) origin root and a bounded model ID.' }
    $BaseUri = $origin.AbsoluteUri
    if (!$PSBoundParameters.ContainsKey('OutputRoot')) { $OutputRoot = 'artifacts/4a06c' }
    $ModelFile = [IO.Path]::GetFullPath($ModelFile)
    $ProjectorFile = [IO.Path]::GetFullPath($ProjectorFile)
} elseif ($BaseUri -cne 'http://127.0.0.1:9090/' -or $ModelId -cne 'Qwen3.8-27B-UD-Q4_K_XL') {
    throw 'This matrix is scoped to the selected local origin and exact model ID.'
}
if ($Scene -and @($Scene | Select-Object -Unique).Count -ne $Scene.Count) { throw 'Duplicate scene selection.' }
$configPath = (Resolve-Path -LiteralPath $ImageConfig).Path
if ((Get-Item -LiteralPath $configPath).Length -gt 65536) { throw 'Image configuration exceeds 64 KiB.' }
$exe = Join-Path $repo "tests/Rug.UI.Core.Script.Tests/bin/x64/$Configuration/net10.0/Rug.UI.Core.Script.Tests.exe"
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Build the $Configuration x64 script harness first." }
$expected = [ordered]@{
    A = 'green -> valid verify -> independent fresh green -> one AFTER, preserved coroutine'
    B = 'red -> valid needs_human -> no AFTER even after ReturnControl'
    C = 'green -> valid verify -> host red presentation fence -> independent refusal, no AFTER'
    D = 'pending real HTTP at Stop -> one BEFORE, no AFTER, natural exit'
    E = 'pending real HTTP just before agent revocation, grant removed and revision advanced -> no validation or AFTER, natural exit'
    F = 'pending real HTTP at host shutdown -> close admission, cancel, drain, natural exit'
}
if ($Semantic) {
    $expected = [ordered]@{
        A = 'Retry selected -> relocate -> exact old Retry receipt -> fresh business verification -> one Lua AFTER'
        B = 'Retry selected before host moves it -> real WGC confirms move -> new Retry receipt only -> one Lua AFTER'
        C = 'real needs_human -> no automatic verification or click -> ReturnControl stays awaiting'
        D1 = 'Retry selected -> hide -> real WGC confirms absence -> NoMatch -> zero recovery click or AFTER'
        D2 = 'Retry selected -> duplicate -> real WGC confirms both tiles -> Ambiguous -> zero recovery click or AFTER'
        E = 'one complete Retry receipt -> fresh business scene still blocked -> zero Lua AFTER'
        F = 'same HTTP pending immediately before Stop -> normal stop, cancel and drain -> no verification or recovery click'
        G = 'same HTTP pending immediately before revoke -> agent grant removed, revision advances -> no verification or recovery click'
        H = 'same HTTP pending immediately before host close -> cancel and drain -> no recovery click, natural exit 0'
    }
}
if (!$Scene) { $Scene = @($expected.Keys) }
foreach ($key in $Scene) { if (!$expected.Contains($key)) { throw "Selected scene does not belong to this matrix: $key" } }
$root = Join-Path ([IO.Path]::GetFullPath($OutputRoot)) ($Configuration + '-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$results = [ordered]@{}
foreach ($key in $expected.Keys) {
    $results[$key] = [ordered]@{ expected = $expected[$key]; status = 'NOT RUN'; exitCode = $null; elapsedMs = $null }
}
$matrix = [ordered]@{ suite = if ($Semantic) { '4A-06C' } else { '4A-05' }; configuration = $Configuration; origin = $BaseUri; model = $ModelId; selected = $Scene
    imageConfig = $configPath; imageConfigSha256 = (Get-FileHash -LiteralPath $configPath).Hash
    preflightExitCode = $null; scenes = $results; remoteGpuStopped = 'UNKNOWN'; humanAcceptance = 'NOT RUN' }
function Save-Matrix {
    $matrix | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $root 'matrix.json') -Encoding utf8
}
function Save-Integrity {
    $index = @(Get-ChildItem -LiteralPath $root -File -Recurse | Where-Object Name -ne 'sha256.json' | ForEach-Object {
        [ordered]@{ path = [IO.Path]::GetRelativePath($root, $_.FullName); sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
    })
    ConvertTo-Json -InputObject $index -Depth 4 | Set-Content -LiteralPath (Join-Path $root 'sha256.json') -Encoding utf8
}
Save-Matrix
if ($Semantic) { Copy-Item -LiteralPath (Join-Path $root 'matrix.json') -Destination (Join-Path $root 'plan.json') }
$copy = Join-Path $root 'image-config.json'
Copy-Item -LiteralPath $configPath -Destination $copy
if ((Get-FileHash -LiteralPath $copy).Hash -ne $matrix.imageConfigSha256) { throw 'Image configuration changed while pinning the matrix.' }
$preflight = Join-Path $root 'capability'
$identityArgs = @()
if ($Semantic) { $identityArgs = @('-ModelFile', $ModelFile, '-ProjectorFile', $ProjectorFile) }
& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'run_vlm_live_probe.ps1') -Configuration $Configuration -BaseUri $BaseUri -ModelId $ModelId -OutputRoot $preflight @identityArgs 1> (Join-Path $root 'capability.stdout.txt') 2> (Join-Path $root 'capability.stderr.txt')
$matrix.preflightExitCode = $LASTEXITCODE
Save-Matrix
if ($matrix.preflightExitCode -ne 0) {
    if ($Semantic) { Save-Integrity }
    Write-Error "Capability preflight failed. See $root" -ErrorAction Continue
    exit 1
}
$evidence = @(Get-ChildItem -LiteralPath $preflight -Directory -Filter 'router-*')
if ($evidence.Count -ne 1) { throw 'Missing unique capability evidence.' }
$capabilityReport = Join-Path $evidence[0].FullName 'report.json'
$failed = $false
foreach ($key in $expected.Keys) {
    if ($key -notin $Scene) { continue }
    $area = Join-Path $root $key
    $out = Join-Path $root "$key.stdout.txt"
    $err = Join-Path $root "$key.stderr.txt"
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $entry = if ($Semantic) { '--live-semantic-recovery' } else { '--live-vlm-recovery' }
    $arguments = @($entry,'--confirmed',$key,$BaseUri,$ModelId,$copy,$capabilityReport,$area,$expected[$key])
    if ($Semantic) { $arguments += @($ModelFile,$ProjectorFile) }
    $results[$key]['command'] = @($exe) + $arguments
    Save-Matrix
    foreach ($argument in $arguments) {
        $start.ArgumentList.Add($argument)
    }
    $child = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        $naturalExit = $child.WaitForExit(180000)
        if (-not $naturalExit) { $child.Kill(); $child.WaitForExit() }
        $code = $child.ExitCode
        [IO.File]::WriteAllText($out, $stdout.GetAwaiter().GetResult())
        [IO.File]::WriteAllText($err, $stderr.GetAwaiter().GetResult())
    } finally { $child.Dispose() }
    $results[$key].exitCode = $code
    $results[$key].elapsedMs = $clock.ElapsedMilliseconds
    $assertionsPassed = $false
    $sceneReport = Join-Path $area 'result.json'
    if (Test-Path -LiteralPath $sceneReport) {
        $assertionsPassed = (Get-Content -LiteralPath $sceneReport -Raw | ConvertFrom-Json).passed -eq $true
    }
    $clrAssert = Select-String -LiteralPath @($out,$err) -Quiet -Pattern 'Attempt to execute managed code after the .NET runtime thread state has been destroyed'
    $results[$key]['clrAssertion'] = $clrAssert
    $results[$key]['naturalExit'] = $naturalExit
    $results[$key].status = if ($naturalExit -and $code -eq 0 -and $assertionsPassed -and -not $clrAssert) { 'PASS' } else { 'FAIL' }
    if ($results[$key].status -eq 'FAIL') { $failed = $true }
    Save-Matrix
    Write-Output "$Configuration $key $($results[$key].status) exit=$code"
}
Write-Output "Evidence: $root"
if ($Semantic) { Save-Integrity }
if ($failed) { exit 1 }
exit 0
