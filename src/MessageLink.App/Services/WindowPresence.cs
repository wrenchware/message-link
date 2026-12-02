using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace MessageLink.App.Services;

// Tells AppPresence whether a window is showing: visible and not minimized. Hidden in the tray or minimized, it is not.
// The handler on the AppWindow is taken off at Closed, and the window forgotten there: the AppWindow is not a XAML
// object, and a handler left on it would keep the window alive.
internal static class WindowPresence
{
    public static void Track(Window window)
    {
        var appWindow = window.AppWindow;
        void Report() => AppPresence.Shared.Window(window, appWindow.IsVisible
            && appWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized });
        // Every change, not only visibility: minimizing and restoring are presenter state, reported under several flags.
        void Changed(AppWindow sender, AppWindowChangedEventArgs args) => Report();
        appWindow.Changed += Changed;
        window.Closed += (_, _) =>
        {
            appWindow.Changed -= Changed;
            AppPresence.Shared.Forget(window);
        };
        Report();
    }
}
