using System.Runtime.CompilerServices;
using MessageLink.Presentation.Services;

// The sizes the window decodes pictures at. Windows' own decoder can't run here; it scales in stored pixels, turns by
// the EXIF orientation, then crops (measured: a 1600 x 800 JPEG tagged 6 scaled to 192 x 96 refused a
// 96-pixel crop at X = 48 and took one at Y = 48), which is what these assume.
internal static class PictureSizingChecks
{
    public static void Run()
    {
        TurnedAvatarCrop();
        TileReusesOnlyASharpEnoughPreview();
    }

    // A notification's or Jump List's round picture of an avatar stored on its side: scaled by its stored size, cropped
    // to the middle of it as shown.
    private static void TurnedAvatarCrop()
    {
        var turned = PictureSizing.MiddleSquare(1600, 800, turned: true, 96.0 / 800);
        Check(turned == new SquareCrop(192, 96, 0, 48, 96), $"a turned 1600 x 800 avatar: {turned}");
        var upright = PictureSizing.MiddleSquare(1600, 800, turned: false, 96.0 / 800);
        Check(upright == new SquareCrop(192, 96, 48, 0, 96), $"an upright 1600 x 800 avatar: {upright}");
        var tall = PictureSizing.MiddleSquare(600, 1000, turned: true, 256.0 / 600);
        Check(tall == new SquareCrop(256, 427, 85, 0, 256), $"a turned 600 x 1000 avatar: {tall}");
        var small = PictureSizing.MiddleSquare(40, 30, turned: false, 1);
        Check(small == new SquareCrop(40, 30, 5, 0, 30), $"a small avatar kept its size: {small}");
        // The crop always lies inside the picture as shown.
        foreach (var (w, h) in new (uint, uint)[] { (1600, 800), (800, 1600), (1, 5000), (5000, 1), (333, 334), (96, 96) })
            foreach (var turn in new[] { false, true })
            {
                var crop = PictureSizing.MiddleSquare(w, h, turn, 96.0 / Math.Min(w, h));
                var (shownWidth, shownHeight) = turn ? (crop.ScaledHeight, crop.ScaledWidth) : (crop.ScaledWidth, crop.ScaledHeight);
                Check(crop.X + crop.Side <= shownWidth && crop.Y + crop.Side <= shownHeight && crop.Side == Math.Min(crop.ScaledWidth, crop.ScaledHeight),
                    $"{w} x {h} turned {turn}: {crop} outside {shownWidth} x {shownHeight}");
            }
        Console.WriteLine("PASS A turned avatar's round picture is scaled by its stored size and cropped to the middle of it as shown");
    }

    // A gallery tile reuses the conversation's full preview only when that preview has the pixels the tile's own decode
    // would: the same picture comes out as sharp whichever was decoded first.
    private static void TileReusesOnlyASharpEnoughPreview()
    {
        const int FullWidth = 840, FullHeight = 640;
        (int Width, int Height) Decoded(double width, double height, int boxWidth, int boxHeight, bool cover)
        {
            var scale = PictureSizing.DecodeScale(width, height, boxWidth, boxHeight, cover, FullWidth, FullHeight);
            return (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
        }
        // A tall photo: 1600 x 400 turned to 400 x 1600. Cold, its tile decodes 304 x 1216; the full preview has
        // 160 x 640, too few across.
        var tile = Decoded(400, 1600, 304, 304, cover: true);
        var full = Decoded(400, 1600, FullWidth, FullHeight, cover: false);
        Check(tile == (304, 1216) && full == (160, 640), $"the tall photo decoded tile {tile} full {full}");
        Check(!PictureSizing.FullServes(full.Width, full.Height, 304, 304, cover: true, FullWidth, FullHeight), "a too-narrow full preview served a tall tile");
        // Whatever the picture and tile, a full preview serves exactly when it has at least the tile's own pixels (a
        // pixel of rounding allowed).
        var sizes = new (double, double)[] { (400, 1600), (1600, 400), (1600, 1200), (1200, 1600), (840, 640), (100, 100), (500, 300), (4000, 100), (100, 4000), (839, 2000), (3000, 3000) };
        var boxes = new (int, int)[] { (304, 304), (400, 200), (200, 400), (600, 300), (838, 638), (160, 160) };
        var checkedCount = 0;
        foreach (var (width, height) in sizes)
        {
            var preview = Decoded(width, height, FullWidth, FullHeight, cover: false);
            foreach (var (boxWidth, boxHeight) in boxes)
                foreach (var cover in new[] { false, true })
                {
                    var own = Decoded(width, height, boxWidth, boxHeight, cover);
                    var sharpEnough = preview.Width >= own.Width - 1 && preview.Height >= own.Height - 1;
                    var serves = PictureSizing.FullServes(preview.Width, preview.Height, boxWidth, boxHeight, cover, FullWidth, FullHeight);
                    Check(serves == sharpEnough, $"{width} x {height} in {boxWidth} x {boxHeight} cover {cover}: full {preview}, own {own}, served {serves}");
                    checkedCount++;
                }
        }
        Console.WriteLine($"PASS A gallery tile reuses a full preview only when it is as sharp as the tile's own decode ({checkedCount} pictures and tiles)");
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Picture sizing assertion failed at PictureSizingChecks.cs:{line} {what}");
    }
}
