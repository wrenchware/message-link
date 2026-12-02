using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace MessageLink.App.Services;

// User-directed activation, shared by the main and separate conversation windows. WinUI Activate alone does
// not reliably foreground an existing window after a notification click; Microsoft's toast-activation guidance
// restores the window and calls SetForegroundWindow, as here. Reply/Snooze never enter this path.
internal static class WindowActivation
{
    public static void BringToFront(Window window)
    {
        if (!TryBringToFront(window)) AppLog.Write("window foreground request declined");
    }

    // Without the log line: the server's sign-in process (ServerAuthenticationApp) keeps no log of its own, and a first line written there would start
    // the app's log over (AppLog). When Windows declines, it flashes the window's taskbar button instead.
    public static bool TryBringToFront(Window window)
    {
        if (!window.AppWindow.IsVisible) window.AppWindow.Show();
        if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        window.Activate();
        // Use the foreground permission supplied by the user's activation. Keep normal Windows focus policy:
        // no topmost toggling, synthetic input or repeated attempts that could steal a later user's focus.
        return SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);
}
