using System.Runtime.InteropServices;

namespace MessageLink.App;

internal sealed partial class MediaWindow
{
    private nint frameHandle;
    private bool monitorFullScreen;
    private bool transitionHidden;
    private SubclassProc? frameCallback;
    private const uint NcCalculate = 0x83, NcHitTest = 0x84, NcDestroy = 0x82, NcActivate = 0x86;
    private void InstallImageFrame()
    {
        frameHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        frameCallback = ImageFrameProc;
        if (!SetWindowSubclass(frameHandle, frameCallback, 1, 0))
        { frameCallback = null; return; }
        RefreshImageFrame();
    }
    private void RefreshImageFrame()
    {
        // Windows retains a visible resize-frame inset after SetBorderAndTitleBar(false, false).
        // WM_NCCALCSIZE makes the entire window the image surface; keep edge resizing via hit testing.
        SetWindowPos(frameHandle, 0, 0, 0, 0, 0, 0x37); // frame changed, no size/move/z-order/activation
        SuppressImageBorder();
    }
    private void SuppressImageBorder()
    {
        var corners = monitorFullScreen || transitionHidden ? 1u : 2u; // do not round / round
        DwmSetWindowAttribute(frameHandle, 33, ref corners, 4);
        var border = 0xFFFFFFFEu; // DWMWA_COLOR_NONE
        DwmSetWindowAttribute(frameHandle, 34, ref border, 4);
    }
    private void RemoveImageFrame()
    {
        if (frameCallback is { } callback) RemoveWindowSubclass(frameHandle, callback, 1);
        frameCallback = null;
    }
    // The native viewer is hidden/revealed only at transition boundaries. All intermediate frames belong to the
    // transparent composition host, so the window manager never races a separately animated picture.
    private void HideForTransition(bool hidden)
    {
        if (frameHandle == 0 || closing || (!hidden && !transitionHidden)) return;
        var region = hidden ? CreateRectRgn(0, 0, 0, 0) : 0;
        if (hidden && region == 0) throw new System.ComponentModel.Win32Exception();
        if (SetWindowRgn(frameHandle, region, true) == 0)
        {
            if (region != 0) DeleteObject(region);
            throw new System.ComponentModel.Win32Exception();
        }
        transitionHidden = hidden;
        // A zero client region alone can leave DWM's full-size frame/shadow visible around the moving overlay.
        var nonClientPolicy = hidden ? 1u : 0u; // DWMNCRP_DISABLED / USEWINDOWSTYLE
        DwmSetWindowAttribute(frameHandle, 2, ref nonClientPolicy, 4);
        if (!hidden) SuppressImageBorder();
    }
    private nint ImageFrameProc(nint handle, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == NcDestroy) RemoveImageFrame();
        if (message == NcActivate && !closing)
        {
            // AppWindow reapplies the active/inactive frame appearance. Suppress the DWM outline
            // after that processing too, rather than only before the first Activate().
            var result = DefSubclassProc(handle, message, wParam, lParam);
            SuppressImageBorder();
            DispatcherQueue.TryEnqueue(() => { if (!closing) SuppressImageBorder(); });
            return result;
        }
        if (!closing && !monitorFullScreen)
        {
            if (message == NcCalculate && wParam != 0) return 0;
            if (message == NcHitTest && GetWindowRect(handle, out var rect))
            {
                var x = (short)((long)lParam & 0xFFFF) - rect.Left;
                var y = (short)(((long)lParam >> 16) & 0xFFFF) - rect.Top;
                var scale = GetDpiForWindow(handle) / 96.0;
                var edge = Math.Max(4, (int)(5 * scale));
                var left = x < edge; var right = x >= rect.Right - rect.Left - edge;
                var top = y < edge; var bottom = y >= rect.Bottom - rect.Top - edge;
                if (top) return left ? 13 : right ? 14 : 12;
                if (bottom) return left ? 16 : right ? 17 : 15;
                if (left) return 10; if (right) return 11;
                var captionEnd = (rect.Right - rect.Left) / scale < 360 ? 38 : 86;
                if (x >= 10 * scale && x < captionEnd * scale && y >= 10 * scale && y < 54 * scale) return 2; // caption/drag
            }
        }
        return DefSubclassProc(handle, message, wParam, lParam);
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [StructLayout(LayoutKind.Sequential)] private struct WindowRect { public int Left, Top, Right, Bottom; }
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowSubclass(nint window, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RemoveWindowSubclass(nint window, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint window, out WindowRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, uint attribute, ref uint value, uint size);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint handle);
}
