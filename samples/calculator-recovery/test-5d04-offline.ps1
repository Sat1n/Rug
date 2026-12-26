# @source Historical full desktop run. Keep every mutation outside the evidence tree.
param([Parameter(Mandatory)][string]$RunDir)
$ErrorActionPreference = 'Stop'
$verify = Join-Path $PSScriptRoot 'verify-5d04-offline.ps1'
$source = (Resolve-Path -LiteralPath $RunDir).Path
$root = Join-Path (Split-Path $source) "negative-$([guid]::NewGuid().ToString('N'))"
Write-Output "NEGATIVE_OUTPUT $root"
& $verify -RunDir $source

$cases = [ordered]@{
    staleHash = 'Body SHA-256 mismatch'
    method = 'Invalid POST metadata'
    summary = 'Invalid six-field contract'
    reason = 'Invalid six-field contract'
    versionString = 'Invalid six-field contract'
    duplicate = 'Invalid six-field contract'
    invalidTime = 'Invalid UTC timestamp'
    emptyId = 'Invalid GUID'
    differentRetry = 'Retry bodies differ'
    wrongDelivery = 'Attempt/delivery mismatch'
    wrongIncident = 'Webhook/archive mismatch'
    swappedTrace = 'Archive trace mismatch'
    wrongGeneration = 'Run identity mismatch'
    unresolved = 'Recovery verification/continuity mismatch'
    verificationGeneration = 'Recovery verification/continuity mismatch'
    recoveryId = 'Recovery verification/continuity mismatch'
    lostLocals = 'Recovery verification/continuity mismatch'
    missingSuccess = 'Missing delivery result'
    missingCancellation = 'Missing delivery result'
    missingTransport = 'Missing delivery result'
}
foreach ($name in $cases.Keys) {
    $dir = Join-Path $root $name
    foreach ($area in 'fixture','formal') {
        $null = New-Item -ItemType Directory -Path "$dir/$area"
        foreach ($item in 'host.log','anomalies','traces') {
            Copy-Item -LiteralPath "$source/$area/$item" -Destination "$dir/$area" -Recurse
        }
    }
    Copy-Item -LiteralPath "$source/run-meta.json" -Destination $dir
    $req = Get-Content "$source/receiver-requests.json" -Raw | ConvertFrom-Json -DateKind String
    $log = Get-Content "$dir/fixture/host.log" -Raw
    $file = Get-ChildItem "$dir/fixture/anomalies/*.json" | Where-Object { (Get-Content $_ -Raw | ConvertFrom-Json).verification }
    $arc = Get-Content $file -Raw | ConvertFrom-Json -DateKind String
    $other = [guid]::NewGuid().ToString()
    switch ($name) {
        staleHash { $req[2].Body += ' ' }
        method { $req[2].Method = 'GET' }
        summary { $req[2].Body = $req[2].Body.Replace('Recovery','Other') }
        reason { $req[2].Body = $req[2].Body.Replace('recovery.','wrong.') }
        versionString { $req[2].Body = $req[2].Body.Replace('"version":1','"version":"1"') }
        duplicate { $req[2].Body = $req[2].Body.Replace('{','{"version":1,') }
        invalidTime { $req[2].Body = $req[2].Body -replace '"occurredAt":"[^"]+"','"occurredAt":"bad"' }
        emptyId { $req[2].Body = $req[2].Body.Replace(($req[2].Body|ConvertFrom-Json).incidentId,[guid]::Empty.ToString()) }
        differentRetry { $req[1].Body += ' ' }
        wrongDelivery { $log = $log -replace 'delivery=\S+ attempt=2', "delivery=$other attempt=2" }
        wrongIncident { $req[2].Body = $req[2].Body.Replace(($req[2].Body|ConvertFrom-Json).incidentId,$arc.incidentId) }
        swappedTrace { $arc.traceLink.traceId = $other }
        wrongGeneration { $arc.traceLink.run.runGeneration++ }
        unresolved { $arc.verification.status = 'rejected' }
        verificationGeneration { $arc.verification.generation = 1 }
        recoveryId { $arc.verification.recoveryId = $other }
        lostLocals { $log = $log.Replace('localsPreserved=true','localsPreserved=false') }
        missingSuccess { $log = $log -replace 'Webhook delivery success.*','' }
        missingCancellation { $log = $log -replace 'Webhook delivery host_cancelled.*','' }
        missingTransport {
            $formal = "$dir/formal/host.log"
            (Get-Content $formal -Raw) -replace 'Webhook delivery transport_failed.*','' | Set-Content $formal
        }
    }
    if ($name -ne 'staleHash') {
        foreach ($row in $req) {
            $row.BodySha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($row.Body)))
        }
    }
    $req | ConvertTo-Json | Set-Content "$dir/receiver-requests.json"
    $arc | ConvertTo-Json -Depth 10 | Set-Content $file
    Set-Content "$dir/fixture/host.log" $log
    try { & $verify -RunDir $dir | Out-Null }
    catch {
        if ($_.Exception.Message -notmatch $cases[$name]) { throw }
        Write-Output "REJECT $name $($_.Exception.Message)"
        continue
    }
    throw "FALSE PASS $name"
}
Write-Output "NEGATIVE PASS count=$($cases.Count)"
