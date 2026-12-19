param([Parameter(Mandatory)][string]$RunDir)
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot)
$pubCliExe = Join-Path $repo 'artifacts/5d03-evidence/published/Rug.Cli/rug.exe'
$fullRunDir = (Resolve-Path -LiteralPath $RunDir).Path
$utf8NoBom = [Text.UTF8Encoding]::new($false, $true)
$outputDir = Join-Path (Split-Path $fullRunDir) "offline-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $outputDir
Write-Output "OFFLINE_OUTPUT $outputDir"

function Read-JsonFile($path) {
    [IO.File]::ReadAllText($path, $utf8NoBom) | ConvertFrom-Json -DateKind String -NoEnumerate
}
function Assert-Id($value) {
    if ($value -isnot [string] -or $value.Length -ne 36 -or [guid]::ParseExact($value,'D') -eq [guid]::Empty) { throw "Invalid GUID: $value" }
}
function Read-Utc($value) {
    if ($value -isnot [string] -or $value -cnotmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d{1,7})?(Z|\+00:00)$') { throw 'Invalid UTC timestamp' }
    [DateTimeOffset]::Parse($value,[cultureinfo]::InvariantCulture)
}
$meta = Read-JsonFile "$fullRunDir/run-meta.json"
$reqs = Read-JsonFile "$fullRunDir/receiver-requests.json"
$targeted = $meta.mode -ceq 'NQ'
$legacy = $null -eq $meta.mode
if (!$legacy -and !$targeted -and $meta.mode -cne 'Full') { throw 'Unknown run mode' }
$statuses = if ($targeted) { 204,204 } elseif ($legacy) { 503,204,204 } else { 503,204,204,204 }
if ($meta.fixtureExitCode -cne 0 -or (!$targeted -and ($meta.formalExitCode -cne 0 -or $meta.formalNewRequests -cne 0)) -or
    $reqs.Count -ne $statuses.Count -or $meta.receiverRequestCount -ne $statuses.Count) { throw 'Host exit or request count mismatch' }

# @source LocalHttpsWebhookReceiver. Parse the raw JSON before property collapsing or date coercion.
$payloads = foreach ($i in 0..($reqs.Count-1)) {
    $request = $reqs[$i]
    $planned = if ($legacy) { $request.ResponseStatus } else { $request.PlannedStatus }
    if (![object]::Equals($request.Method,'POST') -or $request.Attempt -isnot [long] -or $request.Attempt -ne ($i+1) -or
        $planned -isnot [long] -or $planned -ne $statuses[$i]) { throw "Invalid POST metadata #$i" }
    if (!$legacy) {
        $write = if ($i -eq $reqs.Count-1) { 'withheld' } else { 'written' }
        if ($request.WriteResult -cne $write) { throw "Unexpected response write #$i" }
    }
    if ($request.Body -isnot [string]) { throw 'Expected string Body' }
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($utf8NoBom.GetBytes($request.Body)))
    if ($request.BodySha256 -isnot [string] -or ![string]::Equals($hash,$request.BodySha256,[StringComparison]::OrdinalIgnoreCase)) {
        throw "Body SHA-256 mismatch #$i"
    }
    $doc = [Text.Json.JsonDocument]::Parse($request.Body, [Text.Json.JsonDocumentOptions]::new())
    try {
        $root = $doc.RootElement
        if (@($root.EnumerateObject()).Count -ne 6 -or $root.GetProperty('version').ValueKind -ne 'Number' -or $root.GetProperty('version').GetInt32() -ne 1 -or
            ![object]::Equals($root.GetProperty('type').GetString(),'anomaly.awaiting_human') -or
            ![object]::Equals($root.GetProperty('summary').GetString(),'Recovery is awaiting human verification.') -or
            ![object]::Equals($root.GetProperty('reasonCode').GetString(),'recovery.awaiting_human')) { throw "Invalid six-field contract #$i" }
        $id = $root.GetProperty('incidentId').GetString()
        Assert-Id $id
        $when = Read-Utc $root.GetProperty('occurredAt').GetString()
        if ($when -gt (Read-Utc $request.ReceivedUtc)) { throw 'Future occurredAt' }
        [pscustomobject]@{ Id=$id; Time=$when }
    } finally { $doc.Dispose() }
}
if (!$targeted -and ![string]::Equals($reqs[0].Body,$reqs[1].Body,[StringComparison]::Ordinal)) { throw 'Retry bodies differ' }

$incidents = @{}
$deliveries = @{}
$results = [Collections.Generic.List[object]]::new()
# @shape One terminal event per delivery, preceded by exactly its ordered attempts.
function Assert-Delivery($lines, $archive, $outcome, [string[]]$statuses, [int]$first) {
    $events = @($lines -cmatch 'Webhook (attempt|delivery) ')
    if ($events.Count -ne $statuses.Count + 1 -or $events[-1] -cnotmatch '^\s*Webhook delivery (\w+) status=(\S+) incident=(\S+) delivery=(\S+) attempts=(\d+)$') {
        throw "Missing delivery result for $outcome"
    }
    $delivery = $Matches[4]
    Assert-Id $delivery
    if ($Matches[1] -cne $outcome -or $Matches[2] -cne $statuses[-1] -or $Matches[3] -cne $archive.incidentId -or
        $Matches[5] -ne [string]$statuses.Count -or $deliveries.ContainsKey($delivery)) { throw "Delivery outcome mismatch for $outcome" }
    $deliveries.Add($delivery,$true)
    for ($j=0; $j -lt $statuses.Count; $j++) {
        if ($events[$j].Trim() -cne "Webhook attempt delivery=$delivery attempt=$($j+1) status=$($statuses[$j])") { throw 'Attempt/delivery mismatch' }
        if ($first -ge 0) {
            $p = $payloads[$first+$j]
            if ($p.Id -cne $archive.incidentId -or $p.Time -lt (Read-Utc $archive.timestamp)) { throw 'Webhook/archive mismatch' }
        }
    }
    $results.Add([ordered]@{ incidentId=$archive.incidentId; instanceId=$archive.instanceId; generation=$archive.runGeneration
        traceId=$archive.traceLink.traceId; deliveryId=$delivery; statuses=$statuses; outcome=$outcome })
    Write-Output "DELIVERY $delivery $outcome incident=$($archive.incidentId) attempts=$($statuses -join ',')"
}

function Verify-AreaTraces([string]$areaName, [string[]]$cases) {
    $areaDir = Join-Path $fullRunDir $areaName
    $hostLines = [IO.File]::ReadAllLines("$areaDir/host.log",$utf8NoBom)
    if ($hostLines -match 'secret-5d04-no-leak') { throw 'Secret in host log' }
    $starts = @(
        for ($k=0; $k -lt $hostLines.Count; $k++) {
            if ($hostLines[$k] -cmatch 'PluginId = calculator_recovery, InstanceId = (\S+), RunGeneration = (\d+), TargetBindingId = (\S+) } type=Start result=Success') {
                [pscustomobject]@{ InstanceId=$Matches[1]; RunGen=[long]$Matches[2]; Binding=$Matches[3]; Line=$k }
            }
        }
    )
    if ($starts.Count -ne $cases.Count -or ($hostLines[0..$starts[0].Line] -cmatch 'Webhook (attempt|delivery) ')) { throw 'Unexpected starts or deliveries' }
    $archives = @{}
    foreach ($file in (Get-ChildItem -LiteralPath "$areaDir/anomalies" -Filter '*.json')) {
        $archive = Read-JsonFile $file.FullName
        Assert-Id $archive.incidentId
        $incidents.Add($archive.incidentId,$true)
        $archives.Add($archive.instanceId,$archive)
        $png = [IO.Path]::ChangeExtension($file.FullName,'png')
        if ($archive.screenshotPath -cne [IO.Path]::GetFileName($png) -or !(Test-Path -LiteralPath $png -PathType Leaf)) { throw 'Missing matching screenshot' }
    }
    $areaOutput = (New-Item -ItemType Directory -Path "$outputDir/$areaName").FullName
    $tracesRoot = [System.IO.Path]::Combine($areaDir, 'traces')
    $traceFiles = @(Get-ChildItem -Path $tracesRoot -File -Filter 'rugtrace-*.events' | Sort-Object Name)
    $byInst = @{}
    foreach ($tf in $traceFiles) {
        if ($tf.Name -match '^rugtrace-([0-9a-f]{32})-([0-9a-f]{32})\.events$') {
            $sid = [guid]::Parse($Matches[1]).ToString()
            $tid = [guid]::Parse($Matches[2]).ToString()
            $out = & $pubCliExe trace inspect --root $tracesRoot --session $sid --trace $tid --limit 256 --json
            $ec = $LASTEXITCODE
            $outFile = [System.IO.Path]::Combine($areaOutput, "trace-inspect-$tid.json")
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
                if (!$parsed.summary.cleanupSucceeded -or !$parsed.summary.recordingClosed -or $parsed.summary.incomplete -or
                    $parsed.summary.droppedEvents -ne 0 -or $parsed.summary.actualWorkOutstanding -ne 0 -or
                    $parsed.summary.persistedEvents -ne $evs.Count) { throw "Incomplete run trace $tid" }
                if ($byInst.ContainsKey($instId) -or $parsed.summary.hostSessionId -cne $sid -or $parsed.summary.traceId -cne $tid) { throw 'Duplicate or mismatched trace' }
                $byInst[$instId] = [pscustomobject]@{ Run = $runMeta; Session = $sid; TraceId = $tid; RunGen = $runGen; Clicks = $dispatches.Count; PairedOk = $pairedOk; Events = $evs.Count }
            }
            Write-Output "OFFLINE_TRACE area=$areaName trace=$tid instanceId=$instId runGen=$runGen readStatus=$($parsed.readStatus) hasMore=$($parsed.page.hasMore) clicks=$($dispatches.Count) pairedObs=$pairedOk"
        }
    }
    if ($byInst.Count -ne $starts.Count) { throw 'Unexpected instance traces' }
    for ($i=0; $i -lt $cases.Count; $i++) {
        $case = $cases[$i]
        $st = $starts[$i]
        Assert-Id $st.InstanceId
        Assert-Id $st.Binding
        $end = if ($i+1 -lt $starts.Count) { $starts[$i+1].Line-1 } else { $hostLines.Count-1 }
        $lines = $hostLines[$st.Line..$end]
        $rec = $byInst[$st.InstanceId]
        $exp = [int]($case -in 'B','F')
        if (!$rec -or $st.RunGen -ne $i+1 -or $rec.Clicks -ne $exp -or $rec.PairedOk -ne $exp) { throw "Trace mismatch $case" }
        $arc = $archives[$st.InstanceId]
        $identities = @($rec.Run)
        if ($case -ne 'B') {
            if (!$arc -or $arc.traceLink.traceId -cne $rec.TraceId -or $arc.traceLink.hostSessionId -cne $rec.Session -or
                $arc.traceLink.status -cne 'AssociatedInMemory') { throw "Archive trace mismatch $case" }
            $identities += $arc,$arc.traceLink.run
            $archives.Remove($st.InstanceId)
        }
        foreach ($run in $identities) {
            if ($run.pluginId -cne 'calculator_recovery' -or $run.instanceId -cne $st.InstanceId -or
                $run.runGeneration -isnot [long] -or $run.runGeneration -ne $st.RunGen -or $run.targetBindingId -cne $st.Binding) {
                throw "Run identity mismatch $case"
            }
        }
        switch ($case) {
            F {
                Assert-Delivery $lines $arc success @('503','204') 0
                $v = $arc.verification
                $rid = $arc.recoveryId
                Assert-Id $rid
                $corr = $rid.Replace('-','')
                if ($v.status -cne 'resolved' -or $v.recoveryId -cne $rid -or $v.generation -isnot [long] -or
                    $v.generation -ne 2 -or $arc.recoveryGeneration -ne 1 -or
                    @($lines -cmatch "correlation=$corr .*InstanceId = $($st.InstanceId), RunGeneration = $($st.RunGen), .*type=VerifyRecovery result=Success").Count -ne 2 -or
                    @($lines -cmatch "RECOVERY_RETURNED status=resolved recoveryId=$rid localsPreserved=true$").Count -ne 1 -or
                    @($lines -cmatch "CONFIRMED display=7 .* init=1 before=1 after=1 recoveryId=$rid$").Count -ne 1 -or
                    @($lines -cmatch 'stopped stop_count=1$').Count -ne 1) { throw 'Recovery verification/continuity mismatch' }
            }
            R { Assert-Delivery $lines $arc transport_failed @('(null)') -1 }
            N {
                Assert-Delivery $lines $arc success @('204') ($reqs.Count-2)
                if (($lines -join ' ') -cnotmatch 'stopped stop_count=1 .*Webhook attempt ') { throw 'Stop did not precede response' }
            }
            { $_ -in 'Q','HistoricalG' } {
                Assert-Delivery $lines $arc host_cancelled @('(null)') ($reqs.Count-1)
                if (!($lines -cmatch 'shutdown:window-closed')) { throw 'Shutdown not completed' }
                if ($case -eq 'Q' -and (($lines -join ' ') -cnotmatch 'shutdown:start:scheduler .*stopped stop_count=1 .*Webhook attempt ' -or
                    !($lines -cmatch 'Host notifications closed generation=1'))) { throw 'Q missing shutdown cancellation sequence' }
            }
            default { if ($lines -cmatch 'Webhook (attempt|delivery) ') { throw "Unexpected Webhook $case" } }
        }
    }
    if ($archives.Count) { throw 'Unmatched archive' }
}

if ($targeted) { Verify-AreaTraces fixture @('N','Q') }
else {
    if ($legacy) { Verify-AreaTraces fixture @('A','B','F','HistoricalG') }
    else { Verify-AreaTraces fixture @('A','B','F','N','Q') }
    Verify-AreaTraces formal @('R')
}
if (!$legacy -and ($meta.qCloseMs -le 0 -or $meta.qCloseMs -gt 15000 -or $meta.nHeldAtStop -isnot [bool] -or !$meta.nHeldAtStop)) {
    throw 'Missing lifecycle evidence'
}
ConvertTo-Json -InputObject $results -Depth 5 | Set-Content -LiteralPath "$outputDir/deliveries.json"
Write-Output '5D-04 OFFLINE VERIFICATION PASS'
