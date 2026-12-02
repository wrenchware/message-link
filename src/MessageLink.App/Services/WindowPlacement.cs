using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;

namespace MessageLink.App.Services;

// Reads the display a window belongs on and puts the window there, sized by WindowFit. Linked into the Instagram spike
// too, whose sign-in window is shared with the app, so it logs only through Log, which the app sets.
internal static class WindowPlacement
{
    // Set by the app: one line per placement, sizes and scales only.
    internal static Action<string>? Log = null;

    public static PixelRect Of(Windows.Graphics.RectInt32 rect) => new(rect.X, rect.Y, rect.Width, rect.Height);
    private static Windows.Graphics.RectInt32 Rect(PixelRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    // The display's effective scale (1 at 96 DPI), from its monitor rather than from a window: a window not yet shown
    // has the DPI of wherever Windows created it, which need not be the display it is about to be put on.
    public static double ScaleOf(DisplayArea area)
    {
        try
        {
            var monitor = Microsoft.UI.Win32Interop.GetMonitorFromDisplayId(area.DisplayId);
            return monitor != 0 && GetDpiForMonitor(monitor, MonitorEffectiveDpi, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96d : 1;
        }
        catch (Exception) { return 1; }
    }

    // The default size and place on the display the window is on now: the main window's first run.
    public static PixelRect CenterOnDisplay(AppWindow window, int dipWidth, int dipHeight, int minimumDipWidth, int minimumDipHeight, string which)
    {
        var area = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Primary);
        var scale = ScaleOf(area);
        var work = Of(area.WorkArea);
        var placed = WindowFit.Default(work, scale, dipWidth, dipHeight, minimumDipWidth, minimumDipHeight);
        window.MoveAndResize(Rect(placed));
        Log?.Invoke($"window placed which={which} scale={scale:0.##} size={placed.Width}x{placed.Height} work={work.Width}x{work.Height}");
        return placed;
    }

    // A window opened from another, centred over it on the owner's display. Moved onto that display first when it was
    // created on another: crossing to a display of a different scale makes Windows resize it for the new DPI, and that
    // resize must come before the final size rather than after it.
    public static PixelRect CenterOver(AppWindow window, AppWindow owner, int dipWidth, int dipHeight, string which)
    {
        var area = DisplayArea.GetFromWindowId(owner.Id, DisplayAreaFallback.Nearest);
        var scale = ScaleOf(area);
        var work = Of(area.WorkArea);
        var placed = WindowFit.Over(new(owner.Position.X, owner.Position.Y, owner.Size.Width, owner.Size.Height), work, scale, dipWidth, dipHeight);
        var crossed = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Nearest).DisplayId.Value != area.DisplayId.Value;
        if (crossed) window.Move(new Windows.Graphics.PointInt32(placed.X, placed.Y));
        window.MoveAndResize(Rect(placed));
        Log?.Invoke($"window placed which={which} scale={scale:0.##} size={placed.Width}x{placed.Height} work={work.Width}x{work.Height} crossed={crossed}");
        return placed;
    }

    private const int MonitorEffectiveDpi = 0;
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
}
