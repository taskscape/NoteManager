<#
.SYNOPSIS
Rebuilds NoteManager.ico, NoteManager.png and NoteManager.icns from the SVG artwork.

.DESCRIPTION
Renders the SVG sources in src/NoteManager.Desktop/Assets with headless Microsoft Edge (or Google Chrome)
at each icon size, then packs them:

  - NoteManager.ico   16-32 px from the pixel-aligned NoteManager-16/-20/-24/-32.svg,
                      36-256 px from NoteManager-windows.svg (full-bleed tile, like other Windows icons).
  - NoteManager.png   1024 px from NoteManager.svg.
  - NoteManager.icns  16-1024 px from NoteManager.svg (Apple icon grid with padding and shadow).

Every size is rendered from vector artwork at its final pixel size rather than downscaled, so small
sizes stay sharp. Runs on Windows with PowerShell 7.

.EXAMPLE
pwsh tools/Build-AppIcons.ps1
#>
[CmdletBinding()]
param(
    [string]$Browser
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$repository = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $repository 'src/NoteManager.Desktop/Assets'
$icoPath = Join-Path $assets 'NoteManager.ico'
$pngPath = Join-Path $assets 'NoteManager.png'
$icnsPath = Join-Path $repository 'installer/macos/NoteManager.icns'

if (-not $Browser) {
    $Browser = @(
        "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
        "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe",
        "$env:ProgramFiles\Google\Chrome\Application\chrome.exe"
    ) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
}
if (-not $Browser) {
    throw 'Microsoft Edge or Google Chrome is required to render the SVG artwork. Pass its path with -Browser.'
}

# Which artwork renders each size. The small Windows sizes use pixel-aligned drawings.
$windowsSizes = [ordered]@{
    16 = 'NoteManager-16.svg'; 20 = 'NoteManager-20.svg'; 24 = 'NoteManager-24.svg'
    30 = 'NoteManager-32.svg'; 32 = 'NoteManager-32.svg'
    36 = 'NoteManager-windows.svg'; 40 = 'NoteManager-windows.svg'; 48 = 'NoteManager-windows.svg'
    60 = 'NoteManager-windows.svg'; 64 = 'NoteManager-windows.svg'; 72 = 'NoteManager-windows.svg'
    80 = 'NoteManager-windows.svg'; 96 = 'NoteManager-windows.svg'; 128 = 'NoteManager-windows.svg'
    256 = 'NoteManager-windows.svg'
}
$macSizes = 16, 32, 64, 128, 256, 512, 1024

$work = Join-Path ([IO.Path]::GetTempPath()) ("NoteManager.Icons." + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    # Lay every rendition out on one transparent page at integer positions, then screenshot it once.
    $jobs = [Collections.Generic.List[object]]::new()
    foreach ($entry in $windowsSizes.GetEnumerator()) {
        $jobs.Add([pscustomobject]@{ Key = "win-$($entry.Key)"; Svg = $entry.Value; Size = [int]$entry.Key })
    }
    foreach ($size in $macSizes) {
        $jobs.Add([pscustomobject]@{ Key = "mac-$size"; Svg = 'NoteManager.svg'; Size = $size })
    }

    $x = 0; $y = 0; $rowHeight = 0; $pageWidth = 2200; $gap = 8
    foreach ($job in ($jobs | Sort-Object Size -Descending)) {
        if ($x + $job.Size -gt $pageWidth) { $x = 0; $y += $rowHeight + $gap; $rowHeight = 0 }
        $job | Add-Member X $x
        $job | Add-Member Y $y
        $x += $job.Size + $gap
        $rowHeight = [Math]::Max($rowHeight, $job.Size)
    }
    $pageHeight = $y + $rowHeight

    $images = foreach ($job in $jobs) {
        $source = ([Uri](Join-Path $assets $job.Svg)).AbsoluteUri
        "<img src=`"$source`" style=`"left:$($job.X)px;top:$($job.Y)px;width:$($job.Size)px;height:$($job.Size)px`">"
    }
    $html = Join-Path $work 'icons.html'
    Set-Content -Path $html -Encoding utf8 -Value @"
<!DOCTYPE html>
<html><head><style>
html, body { margin: 0; background: transparent; overflow: hidden; }
img { position: absolute; display: block; }
</style></head><body>
$($images -join "`n")
</body></html>
"@

    $sheet = Join-Path $work 'sheet.png'
    $profile = Join-Path $work 'profile'
    $arguments = @(
        '--headless=new', '--disable-gpu', '--hide-scrollbars', '--no-first-run',
        '--force-device-scale-factor=1', '--default-background-color=00000000',
        "--user-data-dir=$profile", "--window-size=$pageWidth,$pageHeight",
        '--virtual-time-budget=3000', "--screenshot=$sheet", ([Uri]$html).AbsoluteUri
    )
    # -Wait also waits for the processes the browser launcher hands the work to.
    Start-Process -FilePath $Browser -ArgumentList $arguments -Wait
    if (-not (Test-Path $sheet)) { throw 'The browser did not produce a screenshot of the icons.' }

    $page = [System.Drawing.Bitmap]::FromFile($sheet)
    $renditions = @{}
    try {
        foreach ($job in $jobs) {
            $bitmap = $page.Clone(
                [System.Drawing.Rectangle]::new($job.X, $job.Y, $job.Size, $job.Size),
                [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $stream = [IO.MemoryStream]::new()
            $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
            $renditions[$job.Key] = [pscustomobject]@{ Bitmap = $bitmap; Png = $stream.ToArray() }
            $stream.Dispose()
        }
    }
    finally {
        $page.Dispose()
    }

    # A blank rendition means the browser failed to load the artwork.
    foreach ($key in $renditions.Keys) {
        $bitmap = $renditions[$key].Bitmap
        $center = $bitmap.GetPixel([int]($bitmap.Width / 2), [int]($bitmap.Height / 2))
        if ($center.A -eq 0) { throw "Rendition $key is empty; check the SVG artwork." }
    }

    function Get-IcoBitmapEntry([System.Drawing.Bitmap]$bitmap) {
        # Classic BMP-in-ICO entry: BITMAPINFOHEADER, bottom-up BGRA pixels, then a 1-bit AND mask.
        $size = $bitmap.Width
        $maskStride = [int]([Math]::Ceiling($size / 32.0) * 4)
        $stream = [IO.MemoryStream]::new()
        $writer = [IO.BinaryWriter]::new($stream)
        $writer.Write([int]40); $writer.Write([int]$size); $writer.Write([int]($size * 2))
        $writer.Write([int16]1); $writer.Write([int16]32); $writer.Write([int]0)
        $writer.Write([int]($size * $size * 4 + $maskStride * $size))
        $writer.Write([int]0); $writer.Write([int]0); $writer.Write([int]0); $writer.Write([int]0)
        for ($row = $size - 1; $row -ge 0; $row--) {
            for ($column = 0; $column -lt $size; $column++) {
                $pixel = $bitmap.GetPixel($column, $row)
                $writer.Write([byte]$pixel.B); $writer.Write([byte]$pixel.G); $writer.Write([byte]$pixel.R); $writer.Write([byte]$pixel.A)
            }
        }
        for ($row = $size - 1; $row -ge 0; $row--) {
            $mask = New-Object byte[] $maskStride
            for ($column = 0; $column -lt $size; $column++) {
                if ($bitmap.GetPixel($column, $row).A -eq 0) { $mask[[int][Math]::Floor($column / 8)] = $mask[[int][Math]::Floor($column / 8)] -bor (0x80 -shr ($column % 8)) }
            }
            $writer.Write($mask)
        }
        $writer.Flush()
        return $stream.ToArray()
    }

    # ICO: BMP entries below 256 px for compatibility with older shells, PNG for 256 px.
    $entries = foreach ($size in $windowsSizes.Keys) {
        $rendition = $renditions["win-$size"]
        [pscustomobject]@{ Size = $size; Data = $(if ($size -ge 256) { $rendition.Png } else { Get-IcoBitmapEntry $rendition.Bitmap }) }
    }
    $stream = [IO.MemoryStream]::new()
    $writer = [IO.BinaryWriter]::new($stream)
    $writer.Write([int16]0); $writer.Write([int16]1); $writer.Write([int16]$entries.Count)
    $offset = 6 + 16 * $entries.Count
    foreach ($entry in $entries) {
        $dimension = if ($entry.Size -ge 256) { 0 } else { $entry.Size }
        $writer.Write([byte]$dimension); $writer.Write([byte]$dimension); $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([int16]1); $writer.Write([int16]32); $writer.Write([int]$entry.Data.Length); $writer.Write([int]$offset)
        $offset += $entry.Data.Length
    }
    foreach ($entry in $entries) { $writer.Write([byte[]]$entry.Data) }
    $writer.Flush()
    [IO.File]::WriteAllBytes($icoPath, $stream.ToArray())

    # ICNS: PNG payloads keyed by Apple's type codes (1x and 2x variants share renditions).
    $icnsTypes = [ordered]@{
        'icp4' = 16; 'ic11' = 32; 'icp5' = 32; 'ic12' = 64; 'ic07' = 128; 'ic13' = 256
        'ic08' = 256; 'ic14' = 512; 'ic09' = 512; 'ic10' = 1024
    }
    $body = [IO.MemoryStream]::new()
    foreach ($type in $icnsTypes.Keys) {
        $data = $renditions["mac-$($icnsTypes[$type])"].Png
        $header = [byte[]]([Text.Encoding]::ASCII.GetBytes($type) + [BitConverter]::GetBytes([int]($data.Length + 8))[3..0])
        $body.Write($header, 0, 8); $body.Write($data, 0, $data.Length)
    }
    $icns = [IO.MemoryStream]::new()
    $icnsHeader = [byte[]]([Text.Encoding]::ASCII.GetBytes('icns') + [BitConverter]::GetBytes([int]($body.Length + 8))[3..0])
    $icns.Write($icnsHeader, 0, 8); $body.WriteTo($icns)
    [IO.File]::WriteAllBytes($icnsPath, $icns.ToArray())

    [IO.File]::WriteAllBytes($pngPath, $renditions['mac-1024'].Png)

    foreach ($rendition in $renditions.Values) { $rendition.Bitmap.Dispose() }
    Write-Host "Wrote $icoPath"
    Write-Host "Wrote $pngPath"
    Write-Host "Wrote $icnsPath"
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
