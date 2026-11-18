[CmdletBinding()]
param(
    [switch]$Live,
    [switch]$Help,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [string]$BaseUri = 'http://127.0.0.1:9090/',
    [string]$ModelId = 'Qwen3.8-27B-UD-Q4_K_XL',
    [string]$ImageConfig = 'docs/phase4/vlm-images.example.json',
    [string]$OutputRoot = 'artifacts/4a05',
    [ValidateSet('A','B','C','D','E','F')][string[]]$Scene = @('A','B','C','D','E','F')
)
$ErrorActionPreference = 'Stop'
if ($Help -or -not $Live) {
    Write-Output 'Opt in after starting the user-owned router and arranging keyboard/mouse idle time:'
    Write-Output '.\tests\run_live_vlm_recovery.ps1 -Live -Configuration Debug'
    Write-Output 'Options: -BaseUri -ModelId -ImageConfig -OutputRoot -Scene A,B,C,D,E,F. Help performs no network or desktop work.'
    exit 0
}
$repo = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $repo
if ($BaseUri -cne 'http://127.0.0.1:9090/' -or $ModelId -cne 'Qwen3.8-27B-UD-Q4_K_XL') {
    throw 'This matrix is scoped to the selected local origin and exact model ID.'
}
if (@($Scene | Select-Object -Unique).Count -ne $Scene.Count) { throw 'Duplicate scene selection.' }
$configPath = (Resolve-Path -LiteralPath $ImageConfig).Path
if ((Get-Item -LiteralPath $configPath).Length -gt 65536) { throw 'Image configuration exceeds 64 KiB.' }
$exe = Join-Path $repo "tests/Rug.UI.Core.Script.Tests/bin/x64/$Configuration/net10.0/Rug.UI.Core.Script.Tests.exe"
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Build the $Configuration x64 script harness first." }
$root = Join-Path ([IO.Path]::GetFullPath($OutputRoot)) ($Configuration + '-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$expected = [ordered]@{
    A = 'green -> valid verify -> independent fresh green -> one AFTER, preserved coroutine'
    B = 'red -> valid needs_human -> no AFTER even after ReturnControl'
    C = 'green -> valid verify -> host red presentation fence -> independent refusal, no AFTER'
    D = 'pending real HTTP at Stop -> one BEFORE, no AFTER, natural exit'
    E = 'pending real HTTP just before agent revocation, grant removed and revision advanced -> no validation or AFTER, natural exit'
    F = 'pending real HTTP at host shutdown -> close admission, cancel, drain, natural exit'
}
$results = [ordered]@{}
foreach ($key in $expected.Keys) {
    $results[$key] = [ordered]@{ expected = $expected[$key]; status = 'NOT RUN'; exitCode = $null; elapsedMs = $null }
}
$matrix = [ordered]@{ configuration = $Configuration; origin = $BaseUri; model = $ModelId; selected = $Scene
    imageConfig = $configPath; imageConfigSha256 = (Get-FileHash -LiteralPath $configPath).Hash
    preflightExitCode = $null; scenes = $results; remoteGpuStopped = 'UNKNOWN'; humanAcceptance = 'NOT RUN' }
function Save-Matrix {
    $matrix | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $root 'matrix.json') -Encoding utf8
}
Save-Matrix
$copy = Join-Path $root 'image-config.json'
Copy-Item -LiteralPath $configPath -Destination $copy
if ((Get-FileHash -LiteralPath $copy).Hash -ne $matrix.imageConfigSha256) { throw 'Image configuration changed while pinning the matrix.' }
$preflight = Join-Path $root 'capability'
& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'run_vlm_live_probe.ps1') -Configuration $Configuration -BaseUri $BaseUri -ModelId $ModelId -OutputRoot $preflight 1> (Join-Path $root 'capability.stdout.txt') 2> (Join-Path $root 'capability.stderr.txt')
$matrix.preflightExitCode = $LASTEXITCODE
Save-Matrix
if ($matrix.preflightExitCode -ne 0) {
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
    foreach ($argument in @('--live-vlm-recovery','--confirmed',$key,$BaseUri,$ModelId,$copy,$capabilityReport,$area,$expected[$key])) {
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
if ($failed) { exit 1 }
exit 0
