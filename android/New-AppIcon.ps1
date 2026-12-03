# Makes the Android launcher icon's layers from the PC's icon (assets\app-icon.png), as installer\New-AppIcon.ps1 makes
# the Windows one. The full-colour icon is the PC's two bubbles on a deep blue, in the manner of
# Google's own launcher icons; the blue is drawable\ic_launcher_background.xml. Android's guide
# wants the logo 48 to 66 dp of the 108 dp layer, so the bubbles are 50 dp wide. Light and dark, and the wallpaper's
# colours, are Android's themed icons, which tint the monochrome layer: the same bubbles in the same place, the back one
# solid and the frosted front one at half, so the overlap still reads.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System.Collections.Generic;
public static class IconMasks {
    // The monochrome drawing at the source's size (BGRA, white). The front bubble is the light pixels (red 100 or more)
    // joined to the drawing's lowest pixel, the tip of its tail; the back bubble's highlight is light too but never
    // touches it. Throws when the split does not look like two bubbles, as it would if the PC's icon changed.
    public static byte[] Monochrome(byte[] bgra, int width, int height, double frontWeight) {
        int seed = -1;
        for (int i = width * height - 1; i >= 0 && seed < 0; i--) if (bgra[i * 4 + 3] > 128) seed = i;
        var front = new bool[width * height];
        var stack = new Stack<int>();
        front[seed] = true; stack.Push(seed);
        while (stack.Count > 0) {
            int i = stack.Pop(), x = i % width, y = i / width;
            Visit(bgra, front, stack, x > 0 ? i - 1 : -1);
            Visit(bgra, front, stack, x < width - 1 ? i + 1 : -1);
            Visit(bgra, front, stack, y > 0 ? i - width : -1);
            Visit(bgra, front, stack, y < height - 1 ? i + width : -1);
        }
        int opaque = 0, inFront = 0;
        var mono = new byte[bgra.Length];
        for (int i = 0; i < width * height; i++) {
            int a = bgra[i * 4 + 3];
            if (a == 0) continue;
            if (a > 8) { opaque++; if (front[i]) inFront++; }
            mono[i * 4] = mono[i * 4 + 1] = mono[i * 4 + 2] = 255;
            mono[i * 4 + 3] = (byte)(front[i] ? a * frontWeight : a);
        }
        double share = (double)inFront / opaque;
        if (share < 0.25 || share > 0.6) throw new System.Exception("The front bubble came out as " + share.ToString("P0") + " of the drawing.");
        return mono;
    }
    static void Visit(byte[] bgra, bool[] front, Stack<int> stack, int i) {
        if (i < 0 || front[i] || bgra[i * 4 + 3] <= 8 || bgra[i * 4 + 2] < 100) return;
        front[i] = true; stack.Push(i);
    }
}
'@
$root = Split-Path -Parent $PSScriptRoot
$source = [Drawing.Bitmap]::new((Join-Path $root 'assets\app-icon.png'))
$out = Join-Path $PSScriptRoot 'app\src\main\res\drawable-xxxhdpi'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$format = [Drawing.Imaging.PixelFormat]::Format32bppArgb
$mono = $null
try {
    $full = [Drawing.Rectangle]::new(0, 0, $source.Width, $source.Height)
    $data = $source.LockBits($full, [Drawing.Imaging.ImageLockMode]::ReadOnly, $format)
    $bytes = [byte[]]::new($data.Stride * $source.Height)
    [Runtime.InteropServices.Marshal]::Copy($data.Scan0, $bytes, 0, $bytes.Length)
    $source.UnlockBits($data)

    # The drawing's bounds (alpha above 8).
    $minX = $source.Width; $minY = $source.Height; $maxX = 0; $maxY = 0
    for ($y = 0; $y -lt $source.Height; $y++) {
        $row = $y * $data.Stride
        for ($x = 0; $x -lt $source.Width; $x++) {
            if ($bytes[$row + $x * 4 + 3] -gt 8) {
                if ($x -lt $minX) { $minX = $x }; if ($x -gt $maxX) { $maxX = $x }
                if ($y -lt $minY) { $minY = $y }; if ($y -gt $maxY) { $maxY = $y }
            }
        }
    }
    $w = $maxX - $minX + 1; $h = $maxY - $minY + 1

    $mono = [Drawing.Bitmap]::new($source.Width, $source.Height, $format)
    $monoBytes = [IconMasks]::Monochrome($bytes, $source.Width, $source.Height, 0.5)
    $data = $mono.LockBits($full, [Drawing.Imaging.ImageLockMode]::WriteOnly, $format)
    [Runtime.InteropServices.Marshal]::Copy($monoBytes, 0, $data.Scan0, $monoBytes.Length)
    $mono.UnlockBits($data)

    # Each layer centres the drawing and lifts it a little, because the tails hang low. The full-colour bubbles are 50 dp wide,
    # about as much of the circle as Google Messages' bubble takes (71% and 67% on the Android 17 Pixel launcher). Google
    # draws its themed glyphs smaller (Messages 55%, Chrome 61%), so the monochrome bubbles are 43 dp.
    $size = 432                       # 108 dp at xxxhdpi
    $dp = $size / 108
    foreach ($layer in @(@($source, 'ic_launcher_foreground', 50), @($mono, 'ic_launcher_monochrome', 43))) {
        $dw = [int][Math]::Round($layer[2] * $dp); $dh = [int][Math]::Round($h * $dw / $w)
        $target = [Drawing.Rectangle]::new([int](($size - $dw) / 2), [int](($size - $dh) / 2 - $dh * 0.037), $dw, $dh)
        $bitmap = [Drawing.Bitmap]::new($size, $size, $format)
        $g = [Drawing.Graphics]::FromImage($bitmap)
        $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.CompositingQuality = [Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.DrawImage($layer[0], $target, [Drawing.Rectangle]::new($minX, $minY, $w, $h), [Drawing.GraphicsUnit]::Pixel)
        $g.Dispose()
        $bitmap.Save((Join-Path $out "$($layer[1]).png"), [Drawing.Imaging.ImageFormat]::Png)
        $bitmap.Dispose()
        "$($layer[1]): $dw x $dh of $size"
    }
} finally {
    $source.Dispose()
    if ($mono) { $mono.Dispose() }
}
