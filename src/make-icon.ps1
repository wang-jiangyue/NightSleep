param(
    [string]$Out = "$PSScriptRoot\moon.ico"
)

Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function New-MoonPng([int]$S) {
    $bmp = New-Object System.Drawing.Bitmap($S, $S)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [Math]::Round($S * 0.04)
    $side = $S - 2 * $pad
    $rect = New-Object System.Drawing.Rectangle($pad, $pad, $side, $side)
    $radius = [Math]::Round($side * 0.27)

    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $radius
    $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
    $path.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
    $path.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.Color]::FromArgb(255, 96, 150, 250),
        [System.Drawing.Color]::FromArgb(255, 44, 96, 210),
        90.0)
    $g.FillPath($brush, $path)
    $brush.Dispose()

    $moon = New-Object System.Drawing.Drawing2D.GraphicsPath
    $mx = $rect.X + $side * 0.20
    $my = $rect.Y + $side * 0.16
    $md = $side * 0.52
    $moon.AddEllipse($mx, $my, $md, $md)

    $cut = New-Object System.Drawing.Drawing2D.GraphicsPath
    $cx = $rect.X + $side * 0.40
    $cy = $rect.Y + $side * 0.12
    $cd = $side * 0.50
    $cut.AddEllipse($cx, $cy, $cd, $cd)

    $region = New-Object System.Drawing.Region($moon)
    $region.Exclude($cut)
    $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $g.FillRegion($white, $region)
    $white.Dispose()
    $region.Dispose()
    $cut.Dispose()
    $moon.Dispose()
    $path.Dispose()
    $g.Dispose()

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    $bytes = $ms.ToArray()
    $ms.Dispose()
    return ,$bytes
}

$sizes = @(256, 128, 64, 48, 32, 16)
$images = New-Object System.Collections.ArrayList
foreach ($s in $sizes) { [void]$images.Add((New-MoonPng $s)) }

$stream = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter -ArgumentList @($stream)
$writer.Write([UInt16]0)
$writer.Write([UInt16]1)
$writer.Write([UInt16]$sizes.Count)

$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $data = [byte[]]$images[$i]
    $w = if ($s -ge 256) { 0 } else { $s }
    $writer.Write([byte]$w)
    $writer.Write([byte]$w)
    $writer.Write([byte]0)
    $writer.Write([byte]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]32)
    $writer.Write([UInt32]$data.Length)
    $writer.Write([UInt32]$offset)
    $offset += $data.Length
}
foreach ($img in $images) { $writer.Write([byte[]]$img) }
$writer.Flush()
[System.IO.File]::WriteAllBytes($Out, $stream.ToArray())
$writer.Dispose()
$stream.Dispose()

$preview = Join-Path (Split-Path $Out) 'moon-preview.png'
[System.IO.File]::WriteAllBytes($preview, [byte[]]$images[0])

"ico: $Out ($((Get-Item $Out).Length) bytes)"
"preview: $preview"
