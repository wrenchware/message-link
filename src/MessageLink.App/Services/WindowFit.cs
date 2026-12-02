namespace MessageLink.App.Services;

// A rectangle in physical pixels, as a display's work area and a window's place are given.
internal readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public bool Overlaps(PixelRect other) =>
        X < other.X + other.Width && other.X < X + Width && Y < other.Y + other.Height && other.Y < Y + Height;
}

// The arithmetic of fitting a window to a display: sizes are chosen in device-independent pixels, as everything inside a
// window is laid out, and placed in physical ones, as Windows positions windows. A fixed physical size fails both ways:
// 1240 x 840 physical pixels at 200% is about 620 x 420 of layout (below the 800-wide threshold, so a first run would
// open in the narrow layout), and a sign-in window of a fixed physical size runs under the taskbar on a 1366 x 768
// laptop. No WinUI types, so the contract harness links this file; WindowPlacement
// reads the display and moves the window.
internal static class WindowFit
{
    // A length in device-independent pixels on a display at this scale (1 at 96 DPI).
    public static int Physical(double dip, double scale) => (int)Math.Round(dip * (scale > 0 && double.IsFinite(scale) ? scale : 1));

    // No larger than the work area, and no smaller than the minimum unless the work area itself is smaller.
    public static (int Width, int Height) Clamp(int width, int height, int minimumWidth, int minimumHeight, PixelRect work)
    {
        var areaWidth = Math.Max(0, work.Width);
        var areaHeight = Math.Max(0, work.Height);
        return (Math.Clamp(width, Math.Min(Math.Max(0, minimumWidth), areaWidth), areaWidth),
            Math.Clamp(height, Math.Min(Math.Max(0, minimumHeight), areaHeight), areaHeight));
    }

    public static PixelRect Center(PixelRect work, int width, int height) =>
        new(work.X + (work.Width - width) / 2, work.Y + (work.Height - height) / 2, width, height);

    // Moved as little as needed to lie wholly inside the work area (a size larger than it starts at its left or top).
    public static PixelRect Inside(PixelRect work, int x, int y, int width, int height) =>
        new(Math.Max(work.X, Math.Min(x, work.X + work.Width - width)), Math.Max(work.Y, Math.Min(y, work.Y + work.Height - height)), width, height);

    // Centred over the window it was opened from, then kept on its display. An owner off the display (minimized, which
    // Windows reports far off-screen) centres it in the work area instead.
    public static PixelRect CenterOver(PixelRect owner, PixelRect work, int width, int height) => owner.Overlaps(work)
        ? Inside(work, owner.X + (owner.Width - width) / 2, owner.Y + (owner.Height - height) / 2, width, height)
        : Center(work, width, height);

    // A window's default place on a display: its size in device-independent pixels at the display's scale, no larger
    // than the work area, centred in it.
    public static PixelRect Default(PixelRect work, double scale, int dipWidth, int dipHeight, int minimumDipWidth = 0, int minimumDipHeight = 0)
    {
        var (width, height) = Clamp(Physical(dipWidth, scale), Physical(dipHeight, scale), Physical(minimumDipWidth, scale), Physical(minimumDipHeight, scale), work);
        return Center(work, width, height);
    }

    // A window opened from another (a sign-in, the log viewer): its size at the owner's display's scale, no larger than
    // that work area, centred over the owner.
    public static PixelRect Over(PixelRect owner, PixelRect work, double scale, int dipWidth, int dipHeight)
    {
        var (width, height) = Clamp(Physical(dipWidth, scale), Physical(dipHeight, scale), 0, 0, work);
        return CenterOver(owner, work, width, height);
    }
}
