using MessageLink.App.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Notification-area icon and its menu, closing to the tray, and the unread count on the tray and taskbar icons.
public sealed partial class MainWindow
{
    private TrayIcon? tray;
    private bool trayAttempted, minimizeHookInstalled;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? trayWatch;
    // Past the tray icon's own last retry, so the window is never shown just as the icon finally appears.
    private static readonly TimeSpan TrayWait = TimeSpan.FromMilliseconds(Services.TrayIcon.RetryIntervalMs * Services.TrayIcon.MaxRetries + 2000);

    // Set by the console lane; the tray menu offers "Open console" only while it is.
    internal Func<string, Task>? ConsoleOpener { get; set; }

    private void InitializeTray()
    {
        Notifications.PauseChanged += NotificationPause_Changed;
        Chats.Inbox.UnreadChatsChanged += UnreadChats_Changed; Chats.Inbox.MarkedUnreadCleared += MarkedUnread_Cleared;
        Chats.Inbox.SnoozeCleared += Snooze_Cleared;
        // The reminder loop outlives this window, so its notice that a snooze is spent has to be unhooked with it.
        var snoozes = App.Ports.SnoozeService;
        snoozes.Cleared += Snooze_Expired;
        var actions = App.Ports.NotificationActions;
        actions.Snoozed += Snooze_FromNotification;
        actions.Muted += Mute_FromNotification;
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Closed += (_, _) =>
        {
            Chats.Inbox.UnreadChatsChanged -= UnreadChats_Changed; Chats.Inbox.MarkedUnreadCleared -= MarkedUnread_Cleared;
            Chats.Inbox.SnoozeCleared -= Snooze_Cleared; snoozes.Cleared -= Snooze_Expired; actions.Snoozed -= Snooze_FromNotification;
            actions.Muted -= Mute_FromNotification; Notifications.PauseChanged -= NotificationPause_Changed;
            trayWatch?.Stop(); trayWatch = null;
            tray?.Dispose(); tray = null;
            if (minimizeHookInstalled) { minimizeHookInstalled = false; WindowCommands.Remove(handle); }
        };
        AppWindow.Changed += (_, _) => NoteMinimized();
        // Shell_NotifyIconW is synchronous IPC to Explorer: add the icon right after the first frame for foreground
        // launches, and immediately on background launches (StartInBackground) or before hiding to tray / opening Settings.
        if (!SampleMode.Active) RunAfterShown(EnsureTray);
    }

    internal void EnsureTray()
    {
        if (closed || trayAttempted || SampleMode.Active) return;
        trayAttempted = true;
        var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
        try
        {
            tray = new TrayIcon(Path.Combine(assets, "AppIcon.ico"), Path.Combine(assets, "AppIconUnread.ico"));
            // Through the shell path, so a background launch's first show is a finished frame with the open animation.
            tray.Open += () => OpenFromTray(null);
            tray.Quit += QuitFromTray;
            tray.MenuProvider = BuildTrayMenu;
            tray.Command += Tray_Command;
            tray.AddedChanged += Tray_AddedChanged;
            tray.Fallback = TrayMenuModel.FallbackFor(ProtocolMode.Current.OwnServer);
            // This PC's own server, if it runs, shows its icon while no window's is there; this window's icon takes its place once the shell has it
            // (TrayPresence), and gives it back if it is lost (Tray_AddedChanged).
            if (tray.Added) TrayPresence.AnnounceToServer();
        }
        catch (Exception) { tray = null; } // Without a tray icon, closing the window quits.
        // At sign-in the notification area can be late. Until the icon is there, nothing can open a hidden window, so
        // a background launch whose icon never appears is shown (not activated, so nothing is read) after this wait.
        if (tray is not { Added: true }) WatchForTray();
        if (Chats.Inbox.UnreadChatCount > 0 || Notifications.IsPaused) UnreadChats_Changed(this, EventArgs.Empty);
        // Installed with the tray icon rather than with the preference, so turning the switch on needs no restart.
        if (tray is null) return;
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (WindowCommands.Install(handle, TryMinimizeToTray)) minimizeHookInstalled = true;
        else AppLog.Write("window minimize hook unavailable");
    }

    private bool minimizeLeftToWindows, wasMinimized;

    // With the switch on, a window that became minimized anyway went around the hook: Win+D and Win+M do by design, and
    // so would a caption button or shortcut that does not send SC_MINIMIZE. One line per minimize, so the dev-copy check
    // of each way to minimize reads "hidden to tray" or this, never an absence. A minimize the hook left to Windows on
    // purpose has already said why.
    private void NoteMinimized()
    {
        if (closed) return;
        var minimized = AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
        if (minimized == wasMinimized) return;
        wasMinimized = minimized;
        if (!minimized) return;
        if (!minimizeLeftToWindows && AppPreferences.MinimizeToTray) AppLog.Write("window minimized past tray hook");
        minimizeLeftToWindows = false;
    }

    private void Mute_FromNotification(object? sender, string chatId)
        => DispatcherQueue.TryEnqueue(() => { if (!closed) Chats.Inbox.ApplyLocalSetting(chatId, MessageLink.Core.Services.ChatSetting.Muted, true); });

    private void UnreadChats_Changed(object? sender, EventArgs args)
    {
        if (closed) return;
        tray?.SetState(Chats.Inbox.UnreadChatCount, Notifications.IsPaused);
        TaskbarBadge.Set(WinRT.Interop.WindowNative.GetWindowHandle(this), Chats.Inbox.UnreadChatCount);
    }

    // The tooltip says while notifications are paused. The pause's own timer raises this on the UI thread.
    private void NotificationPause_Changed(object? sender, EventArgs args)
    {
        if (closed) return;
        tray?.SetState(Chats.Inbox.UnreadChatCount, Notifications.IsPaused);
    }

    private void WatchForTray()
    {
        trayWatch = DispatcherQueue.CreateTimer();
        trayWatch.IsRepeating = false;
        trayWatch.Interval = TrayWait;
        trayWatch.Tick += (_, _) => TrayWait_Elapsed();
        trayWatch.Start();
    }

    private void TrayWait_Elapsed()
    {
        trayWatch?.Stop(); trayWatch = null;
        if (closed || tray is { Added: true }) return;
        AppLog.Write($"tray icon unavailable after_ms={(int)TrayWait.TotalMilliseconds}");
        // Only a window nobody has seen yet: one the user has already opened is theirs to show or hide.
        if (!StartedInBackground || everShown || AppWindow.IsVisible) return;
        ShowWithoutActivating("no_tray");
        AppLog.Write("launch background shown reason=no_tray");
    }

    private void Tray_AddedChanged()
    {
        // Added late, or lost: the server looks again either way, and shows its own icon only while this one is not there.
        TrayPresence.AnnounceToServer();
        if (closed || tray is not { Added: true }) return;
        trayWatch?.Stop(); trayWatch = null;
    }

    // Built as the menu opens, from the unread list's in-memory snapshot: nothing is read from a provider and nothing is
    // marked read. Never awaits (it runs inside the tray window's message handling).
    private IReadOnlyList<TrayMenuItem> BuildTrayMenu()
    {
        if (closed) return TrayMenuModel.FallbackFor(ProtocolMode.Current.OwnServer);
        var unread = Chats.Inbox.UnreadChats
            .Select(chat => (chat.Id, chat.Title, MergedConversations.IsMerged(chat.Id) ? "Linked" : chat.Network))
            .ToArray();
        var paused = Notifications.Pause.Until;
        var console = ConsoleOpener is not null;
        var items = TrayMenuModel.Build(unread, Chats.Inbox.UnreadChatCount, Notifications.CanPause, paused, console, DateTimeOffset.Now, ProtocolMode.Current.OwnServer);
        var listed = Math.Min(unread.Length, TrayMenuModel.UnreadShown);
        AppLog.Write($"tray menu opened unread={listed} more={TrayMenuModel.MoreCount(unread.Length, Chats.Inbox.UnreadChatCount)} " +
            $"paused={paused is not null} console={console}");
        return items;
    }

    private void Tray_Command(TrayMenuItem item)
    {
        if (closed) return;
        AppLog.Write($"tray command={CommandWord(item.Command)}");
        switch (item.Command)
        {
            case TrayCommand.Open: OpenFromTray(null); break;
            case TrayCommand.OpenChat when item.ChatId is { } id: OpenFromTray(new(LaunchAction.OpenChat, id)); break;
            case TrayCommand.OpenUnread: OpenFromTray(new(LaunchAction.Unread)); break;
            case TrayCommand.NewChat: OpenFromTray(new(LaunchAction.NewChat)); break;
            case TrayCommand.Settings: OpenFromTray(new(LaunchAction.Settings)); break;
            case TrayCommand.Console: OpenConsoleFromTray(); break;
            case TrayCommand.PauseHour: Notifications.PauseFor(TimeSpan.FromHours(1), "tray"); break;
            case TrayCommand.PauseMorning: Notifications.PauseUntilMorning("tray"); break;
            case TrayCommand.Resume: Notifications.Resume("tray"); break;
            case TrayCommand.Quit: QuitFromTray(); break;
            case TrayCommand.ServerPage: _ = App.Current.OpenServerPageAsync(); break;
            case TrayCommand.StopServer: StopServerFromTray(); break;
        }
    }

    private static string CommandWord(TrayCommand command) => command switch
    {
        TrayCommand.Open => "open", TrayCommand.OpenChat => "open_chat", TrayCommand.OpenUnread => "open_unread",
        TrayCommand.NewChat => "new_chat", TrayCommand.Console => "console", TrayCommand.PauseHour => "pause_hour",
        TrayCommand.PauseMorning => "pause_morning", TrayCommand.Resume => "resume", TrayCommand.Settings => "settings",
        TrayCommand.Quit => "quit", TrayCommand.ServerPage => "server_page", TrayCommand.StopServer => "stop_server", _ => "unknown",
    };

    // The tray's Quit, and then the PC's own server too: the quit waits for this window's sends, and the server is asked to stop as
    // MessageLinkServer.exe --quit asks it, which it refuses while one of its own is still on the wire (App.StopOwnServerAsync).
    private void StopServerFromTray() => QuitFromTray(stopServer: true);

    private async void OpenFromTray(LaunchCommand? command)
    {
        try { await OpenFromShellAsync(new("tray", command)); }
        catch (Exception error) { AppLog.Write($"tray open failed error={error.GetType().Name}"); }
    }

    private async void OpenConsoleFromTray()
    {
        if (ConsoleOpener is not { } open) return;
        try { await open("tray"); }
        catch (Exception error) { AppLog.Write($"tray console failed error={error.GetType().Name}"); }
    }

    // X hides the window while "Keep running in the system tray" is on; sync and notifications continue. The first time,
    // a notification says so (MainWindow.FirstRun).
    private bool HideToTray()
    {
        if (closingApproved || !AppPreferences.KeepRunningInTray || !HideInTray("close")) return false;
        ExplainTrayOnce();
        return true;
    }

    // The user's own minimize, while "Minimize to the tray" is on. It works whether or not X keeps Message Link running,
    // since the tray icon is there either way. Swallowed rather than let through, so there is no minimize animation
    // followed by a vanish; restoring needs nothing new, because the window never became minimized and BringToFront
    // shows a hidden one. Anything a hide would strand stays a normal minimize: an open dialog waiting on an answer,
    // or the photo viewer, which a real minimize takes along and a hide would leave on screen.
    private bool TryMinimizeToTray()
    {
        if (closed || tray is not { Added: true } || !AppPreferences.MinimizeToTray) return false;
        var kept = WindowCommands.KeptOnTaskbar(HeldForLaunch, photoWindow is not null,
            dialogOpen || ContentDialogShowing());
        if (kept is not null) { minimizeLeftToWindows = true; AppLog.Write($"window minimize kept on taskbar reason={kept}"); return false; }
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () => { if (!closed) HideInTray("minimize"); });
        return true;
    }

    // The flags above cover the dialogs that set them; this covers any that do not, such as one a message's own menu opens.
    private bool ContentDialogShowing() => Root.XamlRoot is { } root &&
        Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is Microsoft.UI.Xaml.Controls.ContentDialog);

    // Only while the icon is actually in the notification area: hidden without it, nothing could bring the window back.
    private bool HideInTray(string reason)
    {
        EnsureTray();
        if (tray is not { Added: true }) return false;
        notificationPreferences.WindowFocused = false;
        Conversation.IsWindowActive = false;
        AppWindow.Hide();
        hiddenAt = Environment.TickCount64;
        AppLog.Write($"window hidden to tray reason={reason}");
        // An update's restart comes back in the tray (App.StoreUpdates.cs).
        App.Current.NoteWindowShown(false);
        return true;
    }

    private void QuitFromTray() => QuitFromTray(stopServer: false);
    internal void QuitFromMenu() => QuitFromTray(stopServer: false);

    private async void QuitFromTray(bool stopServer)
    {
        if (closed) return;
        // Work that must finish first keeps the app open, shown so the user can see why.
        if (!await ReadyToLeaveAsync(stopServer ? TrayMenuModel.QuitBothText : TrayMenuModel.QuitText(ProtocolMode.Current.OwnServer), _ => BringToFront())) return;
        // Only once the quit is going ahead: a Stop that was cancelled leaves the next plain Quit a plain one.
        if (stopServer) App.Current.StopServerOnQuit = true;
        await CloseWithConversationWindowsAsync();
        // A conversation window that would not close keeps this run, and the next plain Quit stays a plain one (as StartAgainAsync does).
        if (stopServer && !closingApproved) App.Current.StopServerOnQuit = false;
    }

    // Quit asked by a tool (App.Redirected, tools\Stop-MessageLink.ps1): the tray's Quit without anything shown, under the unattended rule
    // (LeaveWay.ToolQuit). Where the tray's Quit would show its window or ask, this refuses instead and says why in the log; the tool then
    // waits and stops what is left. Unlike a person's Quit it waits for a message in its Undo send wait, a sign-in and a change
    // on its way. Saved drafts and layout are flushed first, so a quit that goes ahead loses nothing Quit would
    // have kept.
    internal async Task QuitForCommandAsync()
    {
        if (closed) return;
        if (LeavePolicy.Blocker(ReadLeaveFacts() with { UnsavedDrafts = false }, LeaveWay.ToolQuit) is { } early)
        { AppLog.Write($"quit command refused reason={early}"); return; }
        await FlushForLeaveAsync();
        if (LeavePolicy.Blocker(ReadLeaveFacts(), LeaveWay.ToolQuit) is { } refusal)
        { AppLog.Write($"quit command refused reason={refusal}"); return; }
        AppLog.Write("quit command outcome=closing");
        await CloseWithConversationWindowsAsync(surface: false);
    }
}
