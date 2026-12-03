using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MessageLink.App.Services;

// What a window shows before WinUI has drawn into it. WinUI never paints the window's own surface, so for the moment
// between a window appearing and its first frame — the start of the launch zoom, while the list's rows are still being
// made — Windows shows that surface as black. So the surface is painted in the colour of the window's own background
// (the theme's shell surface) whenever Windows asks for it to be erased, and once, synchronously, as the window is
// first shown; WinUI's content then draws over it.
internal static class WindowBackground
{
    private const uint EraseBackground = 0x0014;
    private const uint RedrawInvalidate = 0x0001, RedrawErase = 0x0004, RedrawEraseNow = 0x0200;
    private static readonly SubclassProc Proc = Erase;
    private static readonly Dictionary<nint, (nint Brush, uint Color)> Brushes = [];

    // colour: read when Windows asks, so a theme change is followed.
    internal static void Install(Window window, Func<Windows.UI.Color?> colour)
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (Colours.ContainsKey(handle)) return;
        Colours[handle] = colour;
        if (!SetWindowSubclass(handle, Proc, 1, 0)) { Colours.Remove(handle); return; }
        window.Closed += (_, _) =>
        {
            RemoveWindowSubclass(handle, Proc, 1);
            Colours.Remove(handle);
            if (Brushes.Remove(handle, out var kept)) DeleteObject(kept.Brush);
        };
    }

    // Paints now, before anything else on the interface thread runs, rather than whenever the thread next gets to it.
    internal static void PaintNow(Window window) =>
        RedrawWindow(WinRT.Interop.WindowNative.GetWindowHandle(window), 0, 0, RedrawInvalidate | RedrawErase | RedrawEraseNow);

    // The colour of a panel's solid background, for the usual caller: the window's root, whose background is the
    // theme's shell surface.
    internal static Windows.UI.Color? Of(Microsoft.UI.Xaml.Controls.Panel panel) => panel.Background is SolidColorBrush brush ? brush.Color : null;

    private static readonly Dictionary<nint, Func<Windows.UI.Color?>> Colours = [];

    private static nint Erase(nint handle, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (message != EraseBackground || !Colours.TryGetValue(handle, out var colour) || colour() is not { } wanted)
            return DefSubclassProc(handle, message, wParam, lParam);
        var colorRef = (uint)(wanted.R | wanted.G << 8 | wanted.B << 16);
        if (!Brushes.TryGetValue(handle, out var kept) || kept.Color != colorRef)
        {
            if (kept.Brush != 0) DeleteObject(kept.Brush);
            kept = (CreateSolidBrush(colorRef), colorRef);
            Brushes[handle] = kept;
        }
        if (GetClientRect(handle, out var area)) FillRect(wParam, ref area, kept.Brush);
        return 1;
    }

    private delegate nint SubclassProc(nint handle, uint message, nint wParam, nint lParam, nuint id, nuint data);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint handle, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint handle, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint handle, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint handle, out Rect area);
    [DllImport("user32.dll")] private static extern int FillRect(nint context, ref Rect area, nint brush);
    [DllImport("user32.dll")] private static extern bool RedrawWindow(nint handle, nint area, nint region, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint colour);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
}
