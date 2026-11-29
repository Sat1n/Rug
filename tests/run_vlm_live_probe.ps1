param(
    [ValidateSet('Debug','Release')][string]$Configuration='Debug',
    [string]$BaseUri='http://127.0.0.1:9090/',
    [string]$ModelId='Qwen3.8-27B-UD-Q4_K_XL',
    [string]$OutputRoot='artifacts/4a02',
    [ValidateRange(1,120)][int]$WarmupSeconds=120,
    [ValidateRange(1,20)][int]$TimeoutSeconds=20,
    [ValidateRange(1,256)][int]$MaxTokens=128,
    [ValidateSet('off','on','default')][string]$Thinking='off',
    [string]$ModelFile,
    [string]$ProjectorFile
)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $repo
$origin=[uri]$BaseUri
if(-not $origin.IsAbsoluteUri -or $origin.AbsolutePath -ne '/' -or $origin.Query -or $origin.Fragment -or $origin.UserInfo){throw 'BaseUri must be a trusted origin root.'}
$output=[IO.Path]::GetFullPath($OutputRoot)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$evidence=[ordered]@{cliVersion='NOT COLLECTED';listener='NOT COLLECTED';serviceVersionSource='Model runtime /props build_info; CLI launch is separate evidence'}
if($origin.Host -in @('127.0.0.1','localhost','::1')) {
    $listener=Get-NetTCPConnection -LocalPort $origin.Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
    if($listener) {
        $process=Get-CimInstance Win32_Process -Filter "ProcessId=$($listener.OwningProcess)"
        $launch=[ordered]@{}
        foreach($flag in @('ctx-size','parallel','models-max','port')) {
            $match=[regex]::Match($process.CommandLine,"--$flag(?:=|\s+)(\d+)")
            if($match.Success){$launch[$flag]=[int]$match.Groups[1].Value}
        }
        $evidence.listener=[ordered]@{pid=$listener.OwningProcess;name=$process.Name;creationUtc=$process.CreationDate.ToUniversalTime().ToString('O');listedNumericArguments=$launch}
        # Execute only the installed CLI's version command, never server/model-list args.
        $cli=Get-Command llama -ErrorAction SilentlyContinue
        if($cli){
            $start=[Diagnostics.ProcessStartInfo]::new($cli.Source)
            $start.ArgumentList.Add('--version');$start.UseShellExecute=$false;$start.CreateNoWindow=$true
            $start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
            $version=[Diagnostics.Process]::Start($start)
            $stdout=$version.StandardOutput.ReadToEndAsync();$stderr=$version.StandardError.ReadToEndAsync()
            if(-not $version.WaitForExit(5000)){$version.Kill();$evidence.cliVersion='version command timed out (owned child killed)'}
            else {$text=$stdout.GetAwaiter().GetResult()+$stderr.GetAwaiter().GetResult();$evidence.cliVersion=$text.Substring(0,[Math]::Min(1024,$text.Length)).Trim()}
            $version.Dispose()
        }
    }
}
$envFile=Join-Path $output ('environment-'+[guid]::NewGuid().ToString('N')+'.json')
$evidence|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $envFile -Encoding utf8
$identityArgs = @()
if ($ModelFile) { $identityArgs += @('--model-file', $ModelFile) }
if ($ProjectorFile) { $identityArgs += @('--projector-file', $ProjectorFile) }
& dotnet run --project Rug.Agent.Validation/Rug.Agent.Validation.csproj -c $Configuration -p:Platform=x64 --no-build -- --live --base-uri $BaseUri --model $ModelId --output-root $output --warmup-seconds $WarmupSeconds --timeout-seconds $TimeoutSeconds --max-tokens $MaxTokens --thinking $Thinking --environment-evidence $envFile @identityArgs
$code=$LASTEXITCODE
if($evidence.listener -is [System.Collections.IDictionary]) {
    $current=Get-CimInstance Win32_Process -Filter "ProcessId=$($evidence.listener.pid)" -ErrorAction SilentlyContinue
    $same=$null -ne $current -and $current.CreationDate.ToUniversalTime().ToString('O') -eq $evidence.listener.creationUtc
    [ordered]@{sameListenerProcess=$same;harnessExitCode=$code;scope='process identity sampled before/after, not proof of continuous internal configuration'}|ConvertTo-Json|
        Set-Content -LiteralPath ($envFile -replace '\.json$','-after.json') -Encoding utf8
    if(-not $same){Write-Error 'Listener process changed during validation.' -ErrorAction Continue;$code=1}
}
exit $code
