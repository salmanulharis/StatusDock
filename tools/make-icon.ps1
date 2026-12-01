# Generates src/StatusDock.App/Assets/StatusDock.ico (multi-size, PNG-compressed) and a 256px PNG.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools/make-icon.ps1
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root 'src/StatusDock.App/Assets'
New-Item -ItemType Directory -Force $assets | Out-Null

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-IconPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size / 256.0
    # Rounded tile with a blue→violet gradient.
    $tile = New-RoundedPath (8*$s) (8*$s) (240*$s) (240*$s) (56*$s)
    $rect = New-Object System.Drawing.RectangleF 0, 0, $size, $size
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 37, 99, 235)), ([System.Drawing.Color]::FromArgb(255, 124, 58, 237)), 45
    $g.FillPath($grad, $tile)
    # Three status bars resting on a dock line.
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 255, 255, 255))
    $soft = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(200, 255, 255, 255))
    $bars = @(@(62, 120, $soft), @(110, 76, $white), @(158, 104, $soft))
    foreach ($b in $bars) {
        $bp = New-RoundedPath ($b[0]*$s) ((188 - $b[1])*$s) (36*$s) ($b[1]*$s) (12*$s)
        $g.FillPath($b[2], $bp)
    }
    $dock = New-RoundedPath (46*$s) (198*$s) (164*$s) (18*$s) (9*$s)
    $g.FillPath($white, $dock)
    # Live dot.
    $dot = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 74, 222, 128))
    $g.FillEllipse($dot, 168*$s, 40*$s, 44*$s, 44*$s)
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = @{}
foreach ($sz in $sizes) { $images[$sz] = New-IconPng $sz }
[System.IO.File]::WriteAllBytes((Join-Path $assets 'StatusDock-256.png'), $images[256])

$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($sz in $sizes) {
    $len = $images[$sz].Length
    $dim = if ($sz -ge 256) { 0 } else { $sz }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$len); $w.Write([uint32]$offset)
    $offset += $len
}
foreach ($sz in $sizes) { $w.Write($images[$sz]) }
$w.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $assets 'StatusDock.ico'), $out.ToArray())
Write-Host "Icon written to $assets"
