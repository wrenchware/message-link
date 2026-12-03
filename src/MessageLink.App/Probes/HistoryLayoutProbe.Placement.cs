using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;

namespace MessageLink.App;

internal sealed partial class HistoryLayoutProbe
{
    // Moves the probe window, within the work area of the display it is on, so the pointer is not over it: to whichever
    // side of the pointer has room, or the far corner. True when it moved.
    private static bool AwayFromPointer(Microsoft.UI.Xaml.Window window)
    {
        if (!GetCursorPos(out var pointer)) return false;
        var app = window.AppWindow;
        var at = app.Position; var size = app.Size;
        if (pointer.X < at.X || pointer.X >= at.X + size.Width || pointer.Y < at.Y || pointer.Y >= at.Y + size.Height) return false;
        var area = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Primary).WorkArea;
        var left = pointer.X - area.X >= size.Width + 8 ? area.X : area.X + area.Width - size.Width;
        var top = pointer.Y - area.Y >= size.Height + 8 ? area.Y : area.Y + area.Height - size.Height;
        // Still under it (a work area too small for both): the corner the pointer is furthest from.
        if (pointer.X >= left && pointer.X < left + size.Width && pointer.Y >= top && pointer.Y < top + size.Height)
        {
            left = pointer.X - area.X > area.Width / 2 ? area.X : area.X + area.Width - size.Width;
            top = pointer.Y - area.Y > area.Height / 2 ? area.Y : area.Y + area.Height - size.Height;
        }
        app.Move(new Windows.Graphics.PointInt32(left, top));
        return true;
    }

    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out CursorPoint point);
}
