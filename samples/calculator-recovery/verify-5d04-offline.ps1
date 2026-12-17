param(
    [Parameter(Mandatory)][string]$RunDir
)
$ErrorActionPreference = 'Stop'

$repo = 'F:\Cardinal\Rug\Rug'
$pubCliExe = [System.IO.Path]::Combine($repo, 'artifacts\5d03-evidence\published\Rug.Cli\rug.exe')
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$fullRunDir = [System.IO.Path]::GetFullPath($RunDir)
if (-not [System.IO.Directory]::Exists($fullRunDir)) { throw "Run directory does not exist: $fullRunDir" }

$meta = [System.IO.File]::ReadAllText([System.IO.Path]::Combine($fullRunDir, 'run-meta.json'), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
if ($meta.fixtureExitCode -ne 0 -or $meta.formalExitCode -ne 0) {
    throw "Non-zero host exit codes: fixture=$($meta.fixtureExitCode) formal=$($meta.formalExitCode)"
}
if ($meta.formalNewRequests -ne 0) {
    throw "Formal build accepted $($meta.formalNewRequests) requests to self-signed cert"
}

$reqsRaw = [System.IO.File]::ReadAllText([System.IO.Path]::Combine($fullRunDir, 'receiver-requests.json'), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
$reqs = @($reqsRaw)
if ($reqs.Count -ne 3) { throw "Expected 3 total HTTPS POST attempts (2 for C+I 503->204, 1 for G+N), got $($reqs.Count)" }
if ($reqs[0].ResponseStatus -ne 503 -or $reqs[1].ResponseStatus -ne 204 -or $reqs[2].ResponseStatus -ne 204) {
    throw "Unexpected HTTP statuses: $($reqs[0].ResponseStatus), $($reqs[1].ResponseStatus), $($reqs[2].ResponseStatus)"
}
if ($reqs[0].BodySha256 -ne $reqs[1].BodySha256) {
    throw "Retry attempts 1 and 2 payload SHA-256 mismatch!"
}

# Validate strict 6-field payload contract & privacy on every POST
$allowedFields = @('version', 'type', 'incidentId', 'reasonCode', 'summary', 'occurredAt')
$payloadIncidentIds = @()
foreach ($r in $reqs) {
    $bodyObj = $r.Body | ConvertFrom-Json
    $names = @($bodyObj.PSObject.Properties.Name)
    if ($names.Count -ne 6 -or (@($allowedFields | Where-Object { $names -notcontains $_ }).Count -gt 0)) {
        throw "Webhook payload attempt $($r.Attempt) violated 6-field contract: [$($names -join ',')]"
    }
    if ($bodyObj.version -ne 1 -or $bodyObj.type -ne 'anomaly.awaiting_human') {
        throw "Webhook payload attempt $($r.Attempt) unexpected version/type: $($bodyObj.version)/$($bodyObj.type)"
    }
    if ($r.Body -match 'base64|F:\\|C:\\|main\.lua|secret-5d04-no-leak') {
        throw "Webhook payload attempt $($r.Attempt) leaked forbidden content"
    }
    $payloadIncidentIds += [string]$bodyObj.incidentId
}
if ($payloadIncidentIds[0] -ne $payloadIncidentIds[1]) {
    throw "Retry attempts 1 and 2 had different incidentIds"
}
if ($payloadIncidentIds[2] -eq $payloadIncidentIds[0]) {
    throw "Scenario G new incident reused Scenario C incidentId ($($payloadIncidentIds[0]))"
}

# Verify privacy: secret query string must never appear in host logs
foreach ($logRel in @('fixture\host.log', 'formal\host.log')) {
    $logText = [System.IO.File]::ReadAllText([System.IO.Path]::Combine($fullRunDir, $logRel), [System.Text.Encoding]::UTF8)
    if ($logText -match 'secret-5d04-no-leak') {
        throw "Webhook URL secret query leaked into $logRel!"
    }
}

# Verify incident JSONs & PNGs exist and correlate incidentIds
$fixIncJsons = @(Get-ChildItem -Path ([System.IO.Path]::Combine($fullRunDir, 'fixture\anomalies')) -File -Filter '*.json' | Sort-Object Name)
$fixIncPngs = @(Get-ChildItem -Path ([System.IO.Path]::Combine($fullRunDir, 'fixture\anomalies')) -File -Filter '*.png' | Sort-Object Name)
if ($fixIncJsons.Count -lt 3 -or $fixIncPngs.Count -lt 3) {
    throw "Expected >=3 archived fixture incidents (A, C-F, G+N), got json=$($fixIncJsons.Count) png=$($fixIncPngs.Count)"
}
$archivedIds = @()
foreach ($ij in $fixIncJsons) {
    $obj = [System.IO.File]::ReadAllText($ij.FullName, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    $archivedIds += [string]$obj.incidentId
}
foreach ($incId in @($payloadIncidentIds[0], $payloadIncidentIds[2])) {
    if ($archivedIds -notcontains $incId) {
        throw "Webhook payload incidentId $incId not found in archived incident JSONs"
    }
}

# Inspect traces for both fixture (4 runs: A=0, B=1, C-F=1, G+N=0) and formal (1 run: R=0)
function Verify-AreaTraces([string]$areaName, [int[]]$expectedClicksPerRun) {
    $areaDir = [System.IO.Path]::Combine($fullRunDir, $areaName)
    $hostLines = [System.IO.File]::ReadAllLines([System.IO.Path]::Combine($areaDir, 'host.log'), [System.Text.Encoding]::UTF8)
    $starts = @()
    foreach ($line in $hostLines) {
        if ($line -match 'PluginId = calculator_recovery, InstanceId = ([0-9a-fA-F\-]{36}), RunGeneration = (\d+), .* type=Start result=Success') {
            $starts += [pscustomobject]@{ InstanceId = $Matches[1].ToLowerInvariant(); RunGen = [int]$Matches[2] }
        }
    }
    if ($starts.Count -ne $expectedClicksPerRun.Count) {
        throw "Area '$areaName' expected $($expectedClicksPerRun.Count) started runs, found $($starts.Count)"
    }
    $tracesRoot = [System.IO.Path]::Combine($areaDir, 'traces')
    $traceFiles = @(Get-ChildItem -Path $tracesRoot -File -Filter 'rugtrace-*.events' | Sort-Object Name)
    $byInst = @{}
    foreach ($tf in $traceFiles) {
        if ($tf.Name -match '^rugtrace-([0-9a-f]{32})-([0-9a-f]{32})\.events$') {
            $sid = [guid]::Parse($Matches[1]).ToString()
            $tid = [guid]::Parse($Matches[2]).ToString()
            $out = & $pubCliExe trace inspect --root $tracesRoot --session $sid --trace $tid --limit 256 --json
            $ec = $LASTEXITCODE
            $outFile = [System.IO.Path]::Combine($areaDir, "trace-inspect-$tid.json")
            [System.IO.File]::WriteAllText($outFile, ($out -join "`n") + "`n", $utf8NoBom)
            $jsonText = $out -join "`n"
            if ($jsonText -match 'secret-5d04-no-leak') { throw "Webhook secret leaked into trace $tid!" }
            $parsed = $jsonText | ConvertFrom-Json
            if ($ec -ne 0 -or -not $parsed.ok -or $parsed.readStatus -ne 'Valid' -or $parsed.page.hasMore -ne $false) {
                throw "Area '$areaName' trace $tid failed integrity/pagination check: exit=$ec readStatus=$($parsed.readStatus) hasMore=$($parsed.page.hasMore)"
            }
            $evs = @($parsed.events)
            $dispatches = @($evs | Where-Object { ($_.operation -eq 'Click' -or $_.operation -eq 'ClickObserved') -and $_.kind -eq 'Dispatch' })
            $pairedOk = 0
            if ($dispatches.Count -eq 1 -and $dispatches[0].operation -eq 'ClickObserved' -and $dispatches[0].operationId) {
                $d = $dispatches[0]
                $pairedOk = @($evs | Where-Object {
                    $_.operation -eq 'ClickObserved' -and $_.kind -eq 'CallerReturned' -and
                    [string]::Equals([string]$_.operationId, [string]$d.operationId, [System.StringComparison]::OrdinalIgnoreCase) -and
                    [long]$_.sequence -gt [long]$d.sequence -and $_.validationState -eq 'Present' -and $_.status -eq 'Success'
                }).Count
            }
            $runMeta = if ($parsed.summary) { $parsed.summary.run } else { $null }
            $instId = if ($runMeta -and $runMeta.instanceId) { ([string]$runMeta.instanceId).ToLowerInvariant() } else { 'none' }
            $runGen = if ($runMeta -and $null -ne $runMeta.runGeneration) { [int]$runMeta.runGeneration } else { -1 }
            if ($instId -ne 'none') {
                $byInst[$instId] = [pscustomobject]@{ TraceId = $tid; RunGen = $runGen; Clicks = $dispatches.Count; PairedOk = $pairedOk; Events = $evs.Count }
            }
            Write-Output "OFFLINE_TRACE area=$areaName trace=$tid instanceId=$instId runGen=$runGen readStatus=$($parsed.readStatus) hasMore=$($parsed.page.hasMore) clicks=$($dispatches.Count) pairedObs=$pairedOk"
        }
    }
    for ($i = 0; $i -lt $starts.Count; $i++) {
        $st = $starts[$i]
        $rec = $byInst[$st.InstanceId]
        $exp = $expectedClicksPerRun[$i]
        if ($null -eq $rec -or $rec.RunGen -ne $st.RunGen -or $rec.Clicks -ne $exp -or ($exp -eq 1 -and $rec.PairedOk -ne 1)) {
            throw "Area '$areaName' run #$($i+1) ($($st.InstanceId)/gen=$($st.RunGen)) mismatch: expected clicks=$exp, got clicks=$($rec.Clicks) paired=$($rec.PairedOk)"
        }
    }
}

Verify-AreaTraces 'fixture' @(0, 1, 1, 0)
Verify-AreaTraces 'formal' @(0)
Write-Output "OFFLINE_SUMMARY fixtureExit=$($meta.fixtureExitCode) formalExit=$($meta.formalExitCode) totalWebhookPosts=$($reqs.Count) cIncident=$($payloadIncidentIds[0]) gIncident=$($payloadIncidentIds[2]) fixtureUiaActions=$($meta.fixtureUiaActions)"
Write-Output '5D-04 OFFLINE VERIFICATION PASS'
