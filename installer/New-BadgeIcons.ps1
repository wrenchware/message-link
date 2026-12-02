# Generates small unread icons in src\MessageLink.App\Assets:
#   Badge1.ico ... Badge9.ico, Badge9Plus.ico  red count badges for the taskbar overlay
#   AppIconUnread.ico                          the app icon with a red dot, for the notification area
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root 'src\MessageLink.App\Assets'
$sizes = 16, 20, 24, 32
$red = [System.Drawing.Color]::FromArgb(255, 196, 43, 28)

function Get-DibFrame([System.Drawing.Bitmap] $bitmap) {
    $size = $bitmap.Width
    $stream = New-Object System.IO.MemoryStream
    $writer = New-Object System.IO.BinaryWriter $stream
    $writer.Write([UInt32]40); $writer.Write([Int32]$size); $writer.Write([Int32]($size * 2))
    $writer.Write([UInt16]1); $writer.Write([UInt16]32); $writer.Write([UInt32]0); $writer.Write([UInt32]0)
    $writer.Write([Int32]0); $writer.Write([Int32]0); $writer.Write([UInt32]0); $writer.Write([UInt32]0)
    for ($y = $size - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $size; $x++) {
            $p = $bitmap.GetPixel($x, $y)
            $writer.Write([byte]$p.B); $writer.Write([byte]$p.G); $writer.Write([byte]$p.R); $writer.Write([byte]$p.A)
        }
    }
    $writer.Write((New-Object byte[] ([int]([Math]::Ceiling($size / 32.0) * 4) * $size)))
    $writer.Flush()
    return , $stream.ToArray()
}

function Write-Icon([string] $path, $bitmaps) {
    $frames = New-Object 'System.Collections.Generic.List[byte[]]'
    foreach ($bitmap in $bitmaps) { $frames.Add([byte[]](Get-DibFrame $bitmap)) }
    $file = [System.IO.File]::Create($path)
    $writer = New-Object System.IO.BinaryWriter $file
    $writer.Write([UInt16]0); $writer.Write([UInt16]1); $writer.Write([UInt16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    $index = 0
    foreach ($bitmap in $bitmaps) {
        $writer.Write([byte]$bitmap.Width); $writer.Write([byte]$bitmap.Height); $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([UInt16]1); $writer.Write([UInt16]32); $writer.Write([UInt32]$frames[$index].Length); $writer.Write([UInt32]$offset)
        $offset += $frames[$index].Length; $index++
    }
    foreach ($frame in $frames) { $writer.Write($frame) }
    $writer.Dispose()
}

function New-Frame([int] $size) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.SmoothingMode = 'AntiAlias'; $graphics.TextRenderingHint = 'AntiAliasGridFit'
    $graphics.InterpolationMode = 'HighQualityBicubic'; $graphics.PixelOffsetMode = 'HighQuality'
    return @($bitmap, $graphics)
}

$redBrush = New-Object System.Drawing.SolidBrush $red
$format = New-Object System.Drawing.StringFormat
$format.Alignment = 'Center'; $format.LineAlignment = 'Center'
foreach ($label in '1', '2', '3', '4', '5', '6', '7', '8', '9', '9+') {
    $bitmaps = @()
    foreach ($size in $sizes) {
        $bitmap, $graphics = New-Frame $size
        $graphics.FillEllipse($redBrush, 0, 0, $size - 1, $size - 1)
        $scale = if ($label.Length -gt 1) { 0.44 } else { 0.64 }
        $font = New-Object System.Drawing.Font 'Segoe UI', ([float]($size * $scale)), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
        $graphics.DrawString($label, $font, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF 0, 0.5, $size, $size), $format)
        $font.Dispose(); $graphics.Dispose()
        $bitmaps += $bitmap
    }
    Write-Icon (Join-Path $assets ('Badge{0}.ico' -f ($label -replace '\+', 'Plus'))) $bitmaps
    $bitmaps | ForEach-Object { $_.Dispose() }
}

$source = [System.Drawing.Image]::FromFile((Join-Path $assets 'AppIcon.png'))
try {
    $bitmaps = @()
    foreach ($size in $sizes) {
        $bitmap, $graphics = New-Frame $size
        $graphics.DrawImage($source, 0, 0, $size, $size)
        $dot = [Math]::Round($size * 0.44)
        $graphics.FillEllipse([System.Drawing.Brushes]::White, $size - $dot - 1, 0, $dot + 1, $dot + 1)
        $graphics.FillEllipse($redBrush, $size - $dot, 1, $dot - 1, $dot - 1)
        $graphics.Dispose()
        $bitmaps += $bitmap
    }
    Write-Icon (Join-Path $assets 'AppIconUnread.ico') $bitmaps
    $bitmaps | ForEach-Object { $_.Dispose() }
}
finally { $source.Dispose(); $redBrush.Dispose() }
Get-ChildItem $assets -Filter '*.ico' | ForEach-Object { "$($_.Name) $($_.Length) bytes" }
