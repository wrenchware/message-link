# Regenerates src\MessageLink.App\Assets\AppIcon.ico from assets\app-icon.png (transparent background).
# Crops to the artwork with a small margin so it still reads at 16-32 px. 256 px is PNG-compressed; smaller
# frames are 32-bit bitmaps for the widest tool compatibility.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent $PSScriptRoot
$source = [System.Drawing.Bitmap]::FromFile((Join-Path $root 'assets\app-icon.png'))

function Get-DibFrame([System.Drawing.Bitmap] $bitmap) {
    $size = $bitmap.Width
    $stream = New-Object System.IO.MemoryStream
    $writer = New-Object System.IO.BinaryWriter $stream
    # BITMAPINFOHEADER; height is doubled for the AND mask.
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

try {
    $minX = $source.Width; $minY = $source.Height; $maxX = 0; $maxY = 0
    for ($y = 0; $y -lt $source.Height; $y += 3) {
        for ($x = 0; $x -lt $source.Width; $x += 3) {
            if ($source.GetPixel($x, $y).A -gt 40) {
                if ($x -lt $minX) { $minX = $x }; if ($x -gt $maxX) { $maxX = $x }
                if ($y -lt $minY) { $minY = $y }; if ($y -gt $maxY) { $maxY = $y }
            }
        }
    }
    $side = [int]([Math]::Max($maxX - $minX, $maxY - $minY) * 1.06)
    $crop = New-Object System.Drawing.Rectangle ([int](($minX + $maxX - $side) / 2)), ([int](($minY + $maxY - $side) / 2)), $side, $side

    $frames = @()
    foreach ($size in 256, 64, 48, 40, 32, 24, 20, 16) {
        $bitmap = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        $graphics.InterpolationMode = 'HighQualityBicubic'; $graphics.PixelOffsetMode = 'HighQuality'
        $graphics.SmoothingMode = 'HighQuality'; $graphics.CompositingQuality = 'HighQuality'
        $graphics.DrawImage($source, (New-Object System.Drawing.Rectangle 0, 0, $size, $size), $crop, [System.Drawing.GraphicsUnit]::Pixel)
        $graphics.Dispose()
        if ($size -eq 256) {
            $png = New-Object System.IO.MemoryStream
            $bitmap.Save($png, [System.Drawing.Imaging.ImageFormat]::Png)
            $data = $png.ToArray()
        } else { $data = Get-DibFrame $bitmap }
        $bitmap.Dispose()
        $frames += [pscustomobject]@{ Size = $size; Data = $data }
    }

    # Notification registration needs a PNG icon.
    [System.IO.File]::WriteAllBytes((Join-Path $root 'src\MessageLink.App\Assets\AppIcon.png'), [byte[]]($frames | Where-Object Size -eq 256).Data)
    $output = Join-Path $root 'src\MessageLink.App\Assets\AppIcon.ico'
    $file = [System.IO.File]::Create($output)
    $writer = New-Object System.IO.BinaryWriter $file
    $writer.Write([UInt16]0); $writer.Write([UInt16]1); $writer.Write([UInt16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $dimension = if ($frame.Size -ge 256) { 0 } else { $frame.Size }
        $writer.Write([byte]$dimension); $writer.Write([byte]$dimension); $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([UInt16]1); $writer.Write([UInt16]32); $writer.Write([UInt32]$frame.Data.Length); $writer.Write([UInt32]$offset)
        $offset += $frame.Data.Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Data) }
    $writer.Dispose()
    Get-Item $output | ForEach-Object { "$($_.FullName) ($($_.Length) bytes)" }
}
finally { $source.Dispose() }
