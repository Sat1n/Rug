[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Platform = 'x64'
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName System.Drawing

$repoRoot = Split-Path -Parent $PSScriptRoot
$cliDir = Join-Path $repoRoot "Rug.Cli\bin\$Platform\$Configuration\net10.0"
$cliExe = Join-Path $cliDir 'rug.exe'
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

function Invoke-RugAt {
    param(
        [string]$ExePath,
        [string[]]$Arguments,
        [string]$WorkingDirectory = $null
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new($ExePath)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
    if ($WorkingDirectory) { $psi.WorkingDirectory = $WorkingDirectory }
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

function Invoke-Rug {
    param([string[]]$Arguments)
    return Invoke-RugAt -ExePath $cliExe -Arguments $Arguments
}

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "Assertion failed: $Message" }
}

function Parse-JsonOutput($Result, [string]$Label) {
    Assert-True ([string]::IsNullOrEmpty($Result.StdErr)) "$Label expected empty stderr under --json, got: $($Result.StdErr)"
    Assert-True (-not [string]::IsNullOrWhiteSpace($Result.StdOut)) "$Label expected JSON stdout"
    $parsed = $Result.StdOut | ConvertFrom-Json
    Assert-True ($parsed.schemaVersion -eq 1 -and $parsed.command -eq 'vision.match') "$Label schemaVersion/command mismatch"
    return $parsed
}

function New-BackgroundBitmap([int]$Width, [int]$Height) {
    $bmp = New-Object System.Drawing.Bitmap($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    for ($y = 0; $y -lt $Height; $y++) {
        for ($x = 0; $x -lt $Width; $x++) {
            $r = 18 + ([int](($x + $y) / 3) % 35)
            $g = 25 + (($y * 2) % 45)
            $b = 20 + ($x % 40)
            $bmp.SetPixel($x, $y, [System.Drawing.Color]::FromArgb(255, $r, $g, $b))
        }
    }
    return $bmp
}

function New-MarkerBitmap([int]$Width, [int]$Height) {
    $bmp = New-Object System.Drawing.Bitmap($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $maxSide = [Math]::Max($Width, $Height)
    for ($y = 0; $y -lt $Height; $y++) {
        for ($x = 0; $x -lt $Width; $x++) {
            if ($x -eq 0 -or $y -eq 0 -or $x -eq ($Width - 1) -or $y -eq ($Height - 1)) {
                $c = [System.Drawing.Color]::FromArgb(255, 245, 230, 20)
            } elseif ([Math]::Abs($x * $Height - $y * $Width) -le $maxSide) {
                $c = [System.Drawing.Color]::FromArgb(255, 250, 250, 250)
            } elseif ($x -lt ($Width / 2) -and $y -lt ($Height / 2)) {
                $c = [System.Drawing.Color]::FromArgb(255, 230, 40, 30)
            } elseif ($x -ge ($Width / 2) -and $y -ge ($Height / 2)) {
                $c = [System.Drawing.Color]::FromArgb(255, 20, 210, 235)
            } else {
                $c = [System.Drawing.Color]::FromArgb(255, 35, 40, 150)
            }
            $bmp.SetPixel($x, $y, $c)
        }
    }
    return $bmp
}

function Copy-BitmapOnto($Dst, $Src, [int]$OffsetX, [int]$OffsetY) {
    for ($y = 0; $y -lt $Src.Height; $y++) {
        for ($x = 0; $x -lt $Src.Width; $x++) {
            $Dst.SetPixel($OffsetX + $x, $OffsetY + $y, $Src.GetPixel($x, $y))
        }
    }
}

$script:Crc32Table = New-Object uint32[] 256
[uint32]$poly = [Convert]::ToUInt32('EDB88320', 16)
$script:AllOnes = [Convert]::ToUInt32('FFFFFFFF', 16)
for ($n = 0; $n -lt 256; $n++) {
    [uint32]$c = $n
    for ($k = 0; $k -lt 8; $k++) {
        if (($c -band 1) -ne 0) { $c = $poly -bxor ($c -shr 1) } else { $c = $c -shr 1 }
    }
    $script:Crc32Table[$n] = $c
}

function Write-BeUInt32([System.IO.Stream]$Stream, [uint32]$Val) {
    $Stream.WriteByte([byte](($Val -shr 24) -band 0xFF))
    $Stream.WriteByte([byte](($Val -shr 16) -band 0xFF))
    $Stream.WriteByte([byte](($Val -shr 8) -band 0xFF))
    $Stream.WriteByte([byte]($Val -band 0xFF))
}

function Write-PngChunk([System.IO.Stream]$Stream, [string]$Type, [byte[]]$Data) {
    $typeBytes = [System.Text.Encoding]::ASCII.GetBytes($Type)
    Write-BeUInt32 $Stream ([uint32]$Data.Length)
    $Stream.Write($typeBytes, 0, 4)
    if ($Data.Length -gt 0) { $Stream.Write($Data, 0, $Data.Length) }
    [uint32]$crc = $script:AllOnes
    foreach ($b in $typeBytes) { $crc = $script:Crc32Table[($crc -bxor $b) -band 0xFF] -bxor ($crc -shr 8) }
    foreach ($b in $Data) { $crc = $script:Crc32Table[($crc -bxor $b) -band 0xFF] -bxor ($crc -shr 8) }
    $crc = $crc -bxor $script:AllOnes
    Write-BeUInt32 $Stream $crc
}

function New-CorruptIdatPngBytes([int]$Width, [int]$Height) {
    $ms = New-Object System.IO.MemoryStream
    $sig = [byte[]](0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)
    $ms.Write($sig, 0, 8)
    $ihdr = New-Object byte[] 13
    $ihdr[0] = [byte](($Width -shr 24) -band 0xFF)
    $ihdr[1] = [byte](($Width -shr 16) -band 0xFF)
    $ihdr[2] = [byte](($Width -shr 8) -band 0xFF)
    $ihdr[3] = [byte]($Width -band 0xFF)
    $ihdr[4] = [byte](($Height -shr 24) -band 0xFF)
    $ihdr[5] = [byte](($Height -shr 16) -band 0xFF)
    $ihdr[6] = [byte](($Height -shr 8) -band 0xFF)
    $ihdr[7] = [byte]($Height -band 0xFF)
    $ihdr[8] = 8
    $ihdr[9] = 2
    Write-PngChunk $ms 'IHDR' $ihdr
    Write-PngChunk $ms 'IDAT' ([byte[]](0x01, 0x02, 0x03, 0x04, 0xFF))
    Write-PngChunk $ms 'IEND' ([byte[]]@())
    return $ms.ToArray()
}

function New-FilterTestPngBytes([int]$Width, [int]$Height, [byte]$FilterByte, [string]$ExtraChunkType = $null, [byte[]]$ExtraChunkData = $null) {
    # Build raw scanlines with valid textured RGB pixels and specified scanline filter byte (0=valid, 5=illegal)
    $rawMs = New-Object System.IO.MemoryStream
    for ($y = 0; $y -lt $Height; $y++) {
        $rawMs.WriteByte($FilterByte)
        for ($x = 0; $x -lt $Width; $x++) {
            $rawMs.WriteByte([byte]((30 + $x * 27 + $y * 13) % 251))
            $rawMs.WriteByte([byte]((70 + $x * 11 + $y * 29) % 251))
            $rawMs.WriteByte([byte]((120 + ($x -bxor $y) * 31) % 251))
        }
    }
    $rawBytes = $rawMs.ToArray()

    # Standard zlib wrapper: CMF=0x78 FLG=0x01 + raw deflate + big-endian Adler-32
    [uint32]$s1 = 1
    [uint32]$s2 = 0
    foreach ($b in $rawBytes) {
        $s1 = ($s1 + $b) % 65521
        $s2 = ($s2 + $s1) % 65521
    }
    [uint32]$adler = ($s2 -shl 16) -bor $s1

    $zlibMs = New-Object System.IO.MemoryStream
    $zlibMs.WriteByte(0x78)
    $zlibMs.WriteByte(0x01)
    $def = New-Object System.IO.Compression.DeflateStream($zlibMs, [System.IO.Compression.CompressionMode]::Compress, $true)
    $def.Write($rawBytes, 0, $rawBytes.Length)
    $def.Dispose()
    Write-BeUInt32 $zlibMs $adler

    $ms = New-Object System.IO.MemoryStream
    $sig = [byte[]](0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)
    $ms.Write($sig, 0, 8)
    $ihdr = New-Object byte[] 13
    $ihdr[0] = [byte](($Width -shr 24) -band 0xFF)
    $ihdr[1] = [byte](($Width -shr 16) -band 0xFF)
    $ihdr[2] = [byte](($Width -shr 8) -band 0xFF)
    $ihdr[3] = [byte]($Width -band 0xFF)
    $ihdr[4] = [byte](($Height -shr 24) -band 0xFF)
    $ihdr[5] = [byte](($Height -shr 16) -band 0xFF)
    $ihdr[6] = [byte](($Height -shr 8) -band 0xFF)
    $ihdr[7] = [byte]($Height -band 0xFF)
    $ihdr[8] = 8
    $ihdr[9] = 2
    Write-PngChunk $ms 'IHDR' $ihdr
    if ($ExtraChunkType) {
        Write-PngChunk $ms $ExtraChunkType ($ExtraChunkData)
    }
    Write-PngChunk $ms 'IDAT' ($zlibMs.ToArray())
    Write-PngChunk $ms 'IEND' ([byte[]]@())
    return $ms.ToArray()
}

$workRoot = Join-Path $repoRoot ("artifacts\5a03-cli-ps-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $workRoot | Out-Null

try {
    Write-Output "=== 5A-03 PowerShell Vision CLI Acceptance ($Configuration/$Platform) ==="
    Write-Output "CLI: $cliExe"

    # 1. Help
    $h0 = Invoke-Rug @('--help')
    Assert-True ($h0.ExitCode -eq 0 -and $h0.StdOut -match 'rug vision match') '--help missing vision match'
    $h1 = Invoke-Rug @('vision', 'match', '--help')
    Assert-True ($h1.ExitCode -eq 0 -and $h1.StdOut -match 'TemplateMatchService') 'vision match --help mismatch'
    Write-Output "[PASS] --help & vision match --help (exit 0)"

    # Create deterministic PNG fixtures
    $sceneW = 240; $sceneH = 180; $targetW = 24; $targetH = 18; $targetX = 113; $targetY = 77
    $scenePath = Join-Path $workRoot 'scene.png'
    $tmplPath = Join-Path $workRoot 'template.png'
    $marker = New-MarkerBitmap $targetW $targetH
    $scene = New-BackgroundBitmap $sceneW $sceneH
    try {
        Copy-BitmapOnto $scene $marker $targetX $targetY
        $scene.Save($scenePath, [System.Drawing.Imaging.ImageFormat]::Png)
        $marker.Save($tmplPath, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $scene.Dispose()
        $marker.Dispose()
    }

    # 2. Real OpenCV full-image match
    $fullRes = Invoke-Rug @('vision', 'match', '--image', $scenePath, '--template', $tmplPath, '--json')
    Assert-True ($fullRes.ExitCode -eq 0) "full match exit=$($fullRes.ExitCode), out=$($fullRes.StdOut), err=$($fullRes.StdErr)"
    $fullJson = Parse-JsonOutput $fullRes 'full-match'
    Assert-True ($fullJson.ok -eq $true -and $fullJson.result -eq 'Matched' -and $fullJson.image.width -eq $sceneW -and $fullJson.image.height -eq $sceneH -and $fullJson.matchCount -eq 1 -and $fullJson.reachedResultLimit -eq $false) 'full match summary mismatch'
    $fm = $fullJson.matches[0]
    Assert-True ($fm.x -eq $targetX -and $fm.y -eq $targetY -and $fm.width -eq $targetW -and $fm.height -eq $targetH -and $fm.score -ge 0.99) "full match box mismatch: $($fm | ConvertTo-Json -Compress)"
    Write-Output "[PASS] Real OpenCV full-image match (x=$($fm.x), y=$($fm.y), $($fm.width)x$($fm.height), score=$($fm.score), exit 0)"

    # 3. Non-zero offset ROI match -> original-image coordinates must match full-image exactly (offset added once)
    $roiRes = Invoke-Rug @('vision', 'match', "--image=$scenePath", "--template=$tmplPath", '--roi=60,40,120,90', '--threshold=0.9', '--json')
    Assert-True ($roiRes.ExitCode -eq 0) "roi match exit=$($roiRes.ExitCode)"
    $roiJson = Parse-JsonOutput $roiRes 'roi-match'
    Assert-True ($roiJson.result -eq 'Matched' -and $roiJson.effectiveRoi.x -eq 60 -and $roiJson.effectiveRoi.y -eq 40 -and $roiJson.effectiveRoi.width -eq 120 -and $roiJson.effectiveRoi.height -eq 90 -and $roiJson.matchCount -eq 1) 'roi summary mismatch'
    $rm = $roiJson.matches[0]
    Assert-True ($rm.x -eq $fm.x -and $rm.y -eq $fm.y -and $rm.width -eq $fm.width -and $rm.height -eq $fm.height) "ROI coordinates ($($rm.x),$($rm.y)) differed from full-image ($($fm.x),$($fm.y))"
    Write-Output "[PASS] Non-zero offset ROI (60,40,120,90) matched exact same original coords (x=$($rm.x), y=$($rm.y), exit 0)"

    # 4. ROI excluding target -> exit 0, result = NoMatch
    $noMatchRes = Invoke-Rug @('vision', 'match', '--image', $scenePath, '--template', $tmplPath, '--roi', '10,10,80,50', '--json')
    Assert-True ($noMatchRes.ExitCode -eq 0) "NoMatch exit=$($noMatchRes.ExitCode)"
    $noMatchJson = Parse-JsonOutput $noMatchRes 'roi-nomatch'
    Assert-True ($noMatchJson.ok -eq $true -and $noMatchJson.result -eq 'NoMatch' -and $noMatchJson.matchCount -eq 0 -and $noMatchJson.matches.Count -eq 0) 'NoMatch payload mismatch'

    # Human summary check
    $humanOk = Invoke-Rug @('vision', 'match', '--image', $scenePath, '--template', $tmplPath, '--roi', '60,40,120,90')
    Assert-True ($humanOk.ExitCode -eq 0 -and [string]::IsNullOrEmpty($humanOk.StdErr) -and $humanOk.StdOut -match 'OK: Matched \(1 hit\)' -and $humanOk.StdOut -match "x=$targetX y=$targetY") 'human match output mismatch'
    Write-Output "[PASS] ROI excluding target returns NoMatch (exit 0) & human summary verified"

    # 5. Chinese + space path check
    $cnDir = Join-Path $workRoot '中文 视觉 目录'
    New-Item -ItemType Directory -Force -Path $cnDir | Out-Null
    $cnScene = Join-Path $cnDir '场景 截图.png'
    $cnTmpl = Join-Path $cnDir '目标 模板.png'
    Copy-Item -LiteralPath $scenePath -Destination $cnScene -Force
    Copy-Item -LiteralPath $tmplPath -Destination $cnTmpl -Force
    $cnRes = Invoke-Rug @('vision', 'match', '--image', $cnScene, '--template', $cnTmpl, '--json')
    Assert-True ($cnRes.ExitCode -eq 0) "Chinese+space match exit=$($cnRes.ExitCode), out=$($cnRes.StdOut)"
    $cnJson = Parse-JsonOutput $cnRes 'cn-match'
    Assert-True ($cnJson.result -eq 'Matched' -and $cnJson.matches[0].x -eq $targetX -and $cnJson.matches[0].y -eq $targetY) 'Chinese+space match mismatch'
    Write-Output "[PASS] Chinese + space PNG paths matched via real OpenCV (exit 0)"

    # 6. Result capacity ceiling (64 hits on 80-copy tiled image)
    $crowdedPath = Join-Path $workRoot 'crowded80.png'
    $smallPath = Join-Path $workRoot 'small12.png'
    $smallMarker = New-MarkerBitmap 12 12
    $crowdedBmp = New-BackgroundBitmap 220 180
    try {
        for ($row = 0; $row -lt 8; $row++) {
            for ($col = 0; $col -lt 10; $col++) {
                Copy-BitmapOnto $crowdedBmp $smallMarker (10 + $col * 20) (10 + $row * 20)
            }
        }
        $crowdedBmp.Save($crowdedPath, [System.Drawing.Imaging.ImageFormat]::Png)
        $smallMarker.Save($smallPath, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $crowdedBmp.Dispose()
        $smallMarker.Dispose()
    }

    $capRes = Invoke-Rug @('vision', 'match', '--image', $crowdedPath, '--template', $smallPath, '--threshold', '0.95', '--json')
    Assert-True ($capRes.ExitCode -eq 0) "64-cap exit=$($capRes.ExitCode)"
    $capJson = Parse-JsonOutput $capRes 'capacity-64'
    Assert-True ($capJson.result -eq 'Matched' -and $capJson.matchCount -eq 64 -and $capJson.reachedResultLimit -eq $true -and (-not [string]::IsNullOrWhiteSpace($capJson.limitWarning)) -and $capJson.diagnostics[0].code -eq 'MATCH_RESULT_LIMIT_REACHED') '64-cap payload mismatch'
    $capHuman = Invoke-Rug @('vision', 'match', '--image', $crowdedPath, '--template', $smallPath, '--threshold', '0.95')
    Assert-True ($capHuman.ExitCode -eq 0 -and $capHuman.StdOut -match 'Warning:') '64-cap human warning missing'
    Write-Output "[PASS] 64-result native capacity limit reached & warning emitted (exit 0, MATCH_RESULT_LIMIT_REACHED)"

    # 7. Out-of-bounds ROI (exit 1)
    $oobRes = Invoke-Rug @('vision', 'match', '--image', $scenePath, '--template', $tmplPath, '--roi', '200,150,50,50', '--json')
    Assert-True ($oobRes.ExitCode -eq 1) "OOB ROI exit=$($oobRes.ExitCode)"
    $oobJson = Parse-JsonOutput $oobRes 'oob-roi'
    Assert-True ($oobJson.diagnostics[0].code -eq 'ROI_OUT_OF_BOUNDS' -and $oobJson.image.width -eq $sceneW) 'OOB ROI payload mismatch'
    Write-Output "[PASS] Out-of-bounds ROI rejected (exit 1, ROI_OUT_OF_BOUNDS)"

    # 8. Invalid threshold, malformed ROI, missing option value before --json, duplicate --json (exit 2)
    $uThr = Invoke-Rug @('vision', 'match', '--image', $scenePath, '--template', $tmplPath, '--threshold', '1.5', '--json')
    Assert-True ($uThr.ExitCode -eq 2) "bad threshold exit=$($uThr.ExitCode)"
    Assert-True ((Parse-JsonOutput $uThr 'bad-threshold').diagnostics[0].code -eq 'CLI_USAGE_ERROR') 'bad threshold code'

    $uRoi = Invoke-Rug @('vision', 'match', '--image', $scenePath, '--template', $tmplPath, '--roi', '0,0,0,10', '--json')
    Assert-True ($uRoi.ExitCode -eq 2) "bad roi exit=$($uRoi.ExitCode)"
    Assert-True ((Parse-JsonOutput $uRoi 'bad-roi').diagnostics[0].code -eq 'CLI_USAGE_ERROR') 'bad roi code'

    $uMissImg = Invoke-Rug @('vision', 'match', '--template', $tmplPath, '--image', '--json')
    Assert-True ($uMissImg.ExitCode -eq 2) "missing --image before --json exit=$($uMissImg.ExitCode)"
    Assert-True ((Parse-JsonOutput $uMissImg 'missing-image-before-json').diagnostics[0].code -eq 'CLI_USAGE_ERROR') 'missing --image code'

    $uDupJson = Invoke-Rug @('vision', 'match', '--image', $scenePath, '--template', $tmplPath, '--json', '--json')
    Assert-True ($uDupJson.ExitCode -eq 2) "duplicate --json exit=$($uDupJson.ExitCode)"
    Assert-True ((Parse-JsonOutput $uDupJson 'dup-json').diagnostics[0].code -eq 'CLI_USAGE_ERROR') 'dup --json code'
    Write-Output "[PASS] Usage errors: invalid threshold/ROI, missing value before --json, duplicate --json (exit 2, CLI_USAGE_ERROR)"

    # 9. Corrupt PNGs (header & corrupt IDAT) + oversized IHDR pixel bomb (exit 1)
    $badHdr = Join-Path $workRoot 'bad-header.png'
    [System.IO.File]::WriteAllText($badHdr, 'corrupt-not-png', [System.Text.UTF8Encoding]::new($false))
    $badHdrRes = Invoke-Rug @('vision', 'match', '--image', $badHdr, '--template', $tmplPath, '--json')
    Assert-True ($badHdrRes.ExitCode -eq 1 -and (Parse-JsonOutput $badHdrRes 'bad-hdr').diagnostics[0].code -eq 'IMAGE_INVALID') 'bad header image mismatch'

    $badIdat = Join-Path $workRoot 'bad-idat.png'
    [System.IO.File]::WriteAllBytes($badIdat, (New-CorruptIdatPngBytes 32 32))
    $badIdatImgRes = Invoke-Rug @('vision', 'match', '--image', $badIdat, '--template', $tmplPath, '--json')
    Assert-True ($badIdatImgRes.ExitCode -eq 1 -and (Parse-JsonOutput $badIdatImgRes 'bad-idat-img').diagnostics[0].code -eq 'IMAGE_INVALID') 'bad idat image mismatch'

    $badIdatTmplRes = Invoke-Rug @('vision', 'match', '--image', $scenePath, '--template', $badIdat, '--json')
    Assert-True ($badIdatTmplRes.ExitCode -eq 1 -and (Parse-JsonOutput $badIdatTmplRes 'bad-idat-tmpl').diagnostics[0].code -eq 'TEMPLATE_INVALID') 'bad idat template mismatch'

    $bombPng = Join-Path $workRoot 'bomb-10000x10000.png'
    [System.IO.File]::WriteAllBytes($bombPng, (New-CorruptIdatPngBytes 10000 10000))
    $bombRes = Invoke-Rug @('vision', 'match', '--image', $bombPng, '--template', $tmplPath, '--json')
    Assert-True ($bombRes.ExitCode -eq 1 -and (Parse-JsonOutput $bombRes 'bomb-png').diagnostics[0].code -eq 'IMAGE_PIXELS_EXCEEDED') 'pixel limit guard mismatch'

    # Review P2 #2: Valid CRCs + valid zlib + exact expected length, but illegal scanline filter byte (5)
    # Must return exit 1, single JSON stdout, and STRICTLY EMPTY stderr (no libpng stderr leak) for both target & template!
    $validFilterPng = Join-Path $workRoot 'valid-filter-8x8.png'
    $badFilterPng = Join-Path $workRoot 'bad-filter-8x8.png'
    [System.IO.File]::WriteAllBytes($validFilterPng, (New-FilterTestPngBytes 8 8 0))
    [System.IO.File]::WriteAllBytes($badFilterPng, (New-FilterTestPngBytes 8 8 5))

    $validFilterRes = Invoke-Rug @('vision', 'match', '--image', $validFilterPng, '--template', $validFilterPng, '--json')
    Assert-True ($validFilterRes.ExitCode -eq 0 -and (Parse-JsonOutput $validFilterRes 'valid-filter').result -eq 'Matched') 'valid filter control mismatch'

    $badFilterImgRes = Invoke-Rug @('vision', 'match', '--image', $badFilterPng, '--template', $validFilterPng, '--json')
    Assert-True ($badFilterImgRes.ExitCode -eq 1) "bad-filter image exit=$($badFilterImgRes.ExitCode)"
    Assert-True ([string]::IsNullOrEmpty($badFilterImgRes.StdErr)) "bad-filter image leaked stderr: $($badFilterImgRes.StdErr)"
    Assert-True ((Parse-JsonOutput $badFilterImgRes 'bad-filter-img').diagnostics[0].code -eq 'IMAGE_INVALID') 'bad-filter image code mismatch'

    $badFilterTmplRes = Invoke-Rug @('vision', 'match', '--image', $validFilterPng, '--template', $badFilterPng, '--json')
    Assert-True ($badFilterTmplRes.ExitCode -eq 1) "bad-filter template exit=$($badFilterTmplRes.ExitCode)"
    Assert-True ([string]::IsNullOrEmpty($badFilterTmplRes.StdErr)) "bad-filter template leaked stderr: $($badFilterTmplRes.StdErr)"
    Assert-True ((Parse-JsonOutput $badFilterTmplRes 'bad-filter-tmpl').diagnostics[0].code -eq 'TEMPLATE_INVALID') 'bad-filter template code mismatch'

    # Review P2 (01cf8da): Native stderr boundary — unknown critical chunk (ABCD -> exit 1) & invalid sRGB (exit 0 / Matched)
    $unkChunkPng = Join-Path $workRoot 'unknown-critical-chunk.png'
    $badSrgbPng = Join-Path $workRoot 'invalid-srgb.png'
    [System.IO.File]::WriteAllBytes($unkChunkPng, (New-FilterTestPngBytes 8 8 0 'ABCD' ([byte[]](1, 2, 3, 4))))
    [System.IO.File]::WriteAllBytes($badSrgbPng, (New-FilterTestPngBytes 8 8 0 'sRGB' ([byte[]](99))))

    $unkImgRes = Invoke-Rug @('vision', 'match', '--image', $unkChunkPng, '--template', $validFilterPng, '--json')
    Assert-True ($unkImgRes.ExitCode -eq 1) "unknown-chunk target exit=$($unkImgRes.ExitCode)"
    Assert-True ([string]::IsNullOrEmpty($unkImgRes.StdErr)) "unknown-chunk target leaked native stderr: $($unkImgRes.StdErr)"
    Assert-True ((Parse-JsonOutput $unkImgRes 'unknown-chunk-target').diagnostics[0].code -eq 'IMAGE_INVALID') 'unknown-chunk target code mismatch'

    $unkTmplRes = Invoke-Rug @('vision', 'match', '--image', $validFilterPng, '--template', $unkChunkPng, '--json')
    Assert-True ($unkTmplRes.ExitCode -eq 1) "unknown-chunk template exit=$($unkTmplRes.ExitCode)"
    Assert-True ([string]::IsNullOrEmpty($unkTmplRes.StdErr)) "unknown-chunk template leaked native stderr: $($unkTmplRes.StdErr)"
    Assert-True ((Parse-JsonOutput $unkTmplRes 'unknown-chunk-template').diagnostics[0].code -eq 'TEMPLATE_INVALID') 'unknown-chunk template code mismatch'

    # Verify non-JSON human mode still restores CLI stderr cleanly without leaking raw libpng text
    $unkHumanRes = Invoke-Rug @('vision', 'match', '--image', $unkChunkPng, '--template', $validFilterPng)
    Assert-True ($unkHumanRes.ExitCode -eq 1 -and $unkHumanRes.StdErr -match 'FAIL \[IMAGE_INVALID\]' -and $unkHumanRes.StdErr -notmatch 'libpng') "human unknown-chunk stderr mismatch: $($unkHumanRes.StdErr)"

    $srgbRes = Invoke-Rug @('vision', 'match', '--image', $badSrgbPng, '--template', $badSrgbPng, '--json')
    Assert-True ($srgbRes.ExitCode -eq 0) "invalid-srgb exit=$($srgbRes.ExitCode)"
    Assert-True ([string]::IsNullOrEmpty($srgbRes.StdErr)) "invalid-srgb leaked native stderr: $($srgbRes.StdErr)"
    $srgbJson = Parse-JsonOutput $srgbRes 'invalid-srgb'
    Assert-True ($srgbJson.result -eq 'Matched' -and $srgbJson.matches[0].x -eq 0 -and $srgbJson.matches[0].y -eq 0) 'invalid-srgb match mismatch'

    Write-Output "[PASS] Corrupt PNGs (header, IDAT, illegal filter, unknown critical chunk ABCD) & invalid sRGB warning all preserve empty stderr under --json"

    # 10. Missing files (exit 3)
    $missImgRes = Invoke-Rug @('vision', 'match', '--image', (Join-Path $workRoot 'nope.png'), '--template', $tmplPath, '--json')
    Assert-True ($missImgRes.ExitCode -eq 3 -and (Parse-JsonOutput $missImgRes 'miss-img').diagnostics[0].code -eq 'IMAGE_FILE_NOT_FOUND') 'missing image mismatch'
    $missTmplRes = Invoke-Rug @('vision', 'match', '--image', $scenePath, '--template', (Join-Path $workRoot 'nope-t.png'), '--json')
    Assert-True ($missTmplRes.ExitCode -eq 3 -and (Parse-JsonOutput $missTmplRes 'miss-tmpl').diagnostics[0].code -eq 'TEMPLATE_FILE_NOT_FOUND') 'missing template mismatch'
    Write-Output "[PASS] Missing image/template files rejected (exit 3, IMAGE_FILE_NOT_FOUND / TEMPLATE_FILE_NOT_FOUND)"

    # 11. Independent output directory run + Native dependency missing (both missing Rug.Core.dll & missing opencv_world4*.dll)
    $standaloneDir = Join-Path $workRoot 'standalone-cli'
    New-Item -ItemType Directory -Force -Path $standaloneDir | Out-Null
    Copy-Item -Path (Join-Path $cliDir '*') -Destination $standaloneDir -Recurse -Force
    $standaloneExe = Join-Path $standaloneDir 'rug.exe'

    $standaloneRes = Invoke-RugAt -ExePath $standaloneExe -Arguments @('vision', 'match', '--image', $scenePath, '--template', $tmplPath, '--roi', '60,40,120,90', '--json') -WorkingDirectory $standaloneDir
    Assert-True ($standaloneRes.ExitCode -eq 0) "standalone CLI failed: exit=$($standaloneRes.ExitCode), out=$($standaloneRes.StdOut), err=$($standaloneRes.StdErr)"
    $standaloneJson = Parse-JsonOutput $standaloneRes 'standalone-ok'
    Assert-True ($standaloneJson.result -eq 'Matched' -and $standaloneJson.matches[0].x -eq $targetX -and $standaloneJson.matches[0].y -eq $targetY) 'standalone match mismatch'
    Write-Output "[PASS] Standalone copied output directory runs real OpenCV cleanly (exit 0)"

    # Remove opencv_world4*.dll only -> Rug.Core.dll cannot load OpenCV -> exit 3, NATIVE_DEPENDENCY_MISSING
    Get-ChildItem -LiteralPath $standaloneDir -Filter 'opencv_world4*.dll' | Remove-Item -Force
    $noOpenCvRes = Invoke-RugAt -ExePath $standaloneExe -Arguments @('vision', 'match', '--image', $scenePath, '--template', $tmplPath, '--json') -WorkingDirectory $standaloneDir
    Assert-True ($noOpenCvRes.ExitCode -eq 3) "missing opencv_world4 exit=$($noOpenCvRes.ExitCode)"
    $noOpenCvJson = Parse-JsonOutput $noOpenCvRes 'missing-opencv'
    Assert-True ($noOpenCvJson.diagnostics[0].code -eq 'NATIVE_DEPENDENCY_MISSING') 'missing opencv code mismatch'

    # Remove Rug.Core.dll as well -> exit 3, NATIVE_DEPENDENCY_MISSING
    Remove-Item -LiteralPath (Join-Path $standaloneDir 'Rug.Core.dll') -Force
    $noCoreRes = Invoke-RugAt -ExePath $standaloneExe -Arguments @('vision', 'match', '--image', $scenePath, '--template', $tmplPath, '--json') -WorkingDirectory $standaloneDir
    Assert-True ($noCoreRes.ExitCode -eq 3) "missing Rug.Core exit=$($noCoreRes.ExitCode)"
    $noCoreJson = Parse-JsonOutput $noCoreRes 'missing-rugcore'
    Assert-True ($noCoreJson.diagnostics[0].code -eq 'NATIVE_DEPENDENCY_MISSING') 'missing Rug.Core code mismatch'
    Write-Output "[PASS] Missing native dependencies (opencv_world4*.dll / Rug.Core.dll) cleanly diagnosed (exit 3, NATIVE_DEPENDENCY_MISSING)"

    Write-Output "5A-03 POWERSHELL VISION CLI ACCEPTANCE PASS ($Configuration/$Platform)"
}
finally {
    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force
    }
}
