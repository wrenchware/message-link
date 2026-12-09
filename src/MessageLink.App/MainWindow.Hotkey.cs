using MessageLink.App.Services;

namespace MessageLink.App;

// The shortcut that shows Message Link from any app (Ctrl+Alt+Shift+M unless changed), and the launch-time look at "Start with
// Windows". Pause notifications lives in NotificationSettings; this window only shows it in Settings.
public sealed partial class MainWindow
{
    private nint hotkeyWindow;
    private HotkeyChoice hotkeyRegistered = HotkeyChoice.Off;
    // The choice Windows refused because another app holds the chord, for the caption under the Settings row.
    private HotkeyChoice hotkeyConflict = HotkeyChoice.Off;
    // The Run value's state as last read off the interface thread; Settings shows it without reading the registry itself.
    private Task<StartupState>? startupRead;
    private StartupState? startupState;

    private bool startupHotkeyRegistered;

    partial void InitializeStartupAndPause(nint hwnd)
    {
        hotkeyWindow = hwnd;
        if (ShellMessages is { } messages)
        {
            messages.Add(GlobalHotkey.Message, (wParam, _) =>
            {
                if (!GlobalHotkey.IsOurs(wParam)) return null;
                // Acted on after the message returns, as a minimize to the tray is.
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, HotkeyPressed);
                return 0;
            });
        }
        Closed += (_, _) => { if (hotkeyRegistered != HotkeyChoice.Off) GlobalHotkey.Unregister(hwnd); hotkeyRegistered = HotkeyChoice.Off; };
        RunAfterShown(() =>
        {
            EnsureStartupHotkey();
            startupRead ??= Task.Run(ReadStartup);
        });
    }

    private void EnsureStartupHotkey()
    {
        if (closed || startupHotkeyRegistered) return;
        startupHotkeyRegistered = true;
        if (ShellMessages is not null)
        {
            if (AppPreferences.ShowShortcut is null && !AppPaths.IsIsolated) RegisterDefaultShortcut();
            else RegisterShowShortcut(GlobalHotkey.Effective(AppPreferences.ShowShortcut, AppPaths.IsIsolated));
        }
        else if (GlobalHotkey.Effective(AppPreferences.ShowShortcut, AppPaths.IsIsolated) != HotkeyChoice.Off) AppLog.Write("hotkey unavailable reason=window_messages");
    }

    // Off the interface thread, once per launch: the Store package's startup task, which a development copy has none of.
    private static StartupState ReadStartup()
    {
        try
        {
            AppLog.Write($"startup run value={(StartupRegistration.CanRegister ? "unchanged" : "refused_isolated")} approved={StartupRegistration.Approval()}");
            return StartupRegistration.Read();
        }
        catch (Exception e)
        {
            AppLog.Write($"startup run value=failed error={e.GetType().Name} approved=unknown");
            return StartupState.Off;
        }
    }

    // Unregisters whatever was registered and registers the choice: the user's, or the default where none was made.
    private void RegisterShowShortcut(HotkeyChoice choice)
    {
        if (hotkeyWindow == 0) return;
        if (hotkeyRegistered != HotkeyChoice.Off) { GlobalHotkey.Unregister(hotkeyWindow); hotkeyRegistered = HotkeyChoice.Off; }
        hotkeyConflict = HotkeyChoice.Off;
        if (choice == HotkeyChoice.Off) return;
        var (ok, error) = GlobalHotkey.Register(hotkeyWindow, choice);
        if (ok) hotkeyRegistered = choice;
        else if (error == GlobalHotkey.AlreadyRegistered) hotkeyConflict = choice;
        AppLog.Write($"hotkey register key={GlobalHotkey.Store(choice)} ok={ok} error={error}");
    }

    // Never chosen: Ctrl+Alt+Shift+M, or Ctrl+Alt+M where another app already holds it, rather than nothing at all
    // (Windows can refuse Win+Alt+M, which would leave no shortcut).
    private void RegisterDefaultShortcut()
    {
        foreach (var choice in GlobalHotkey.Defaults)
        {
            RegisterShowShortcut(choice);
            if (hotkeyRegistered != HotkeyChoice.Off) return;
        }
    }

    private void HotkeyPressed()
    {
        if (closed) return;
        EnsureTray();
        var foreground = AppWindow.IsVisible && GetForegroundWindow() == hotkeyWindow &&
            AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
        var kept = foreground
            ? WindowCommands.KeptOnTaskbar(HeldForLaunch, photoWindow is not null,
                dialogOpen || ContentDialogShowing())
            : null;
        // The same test HideInTray makes: with no icon in the notification area a hide would be refused, so it minimizes.
        var action = GlobalHotkey.Action(foreground, tray is { Added: true }, kept);
        AppLog.Write($"hotkey pressed action={action}");
        switch (action)
        {
            case "hide":
                HideInTray("hotkey");
                break;
            case "minimize":
                // Said here, so NoteMinimized does not report it as a minimize that went around the tray hook.
                minimizeLeftToWindows = true;
                if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter) presenter.Minimize();
                break;
            default:
                _ = OpenFromShellAsync(new("hotkey"));
                break;
        }
    }
}
