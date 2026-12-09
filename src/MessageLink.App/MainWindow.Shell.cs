using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Something outside the window asking for it: what asked, and what to show. Origin is one of
// tray | hotkey | notification | redirect | jumplist | console | launch, and is written to app.log as it is.
internal sealed record ShellRequest(string Origin, LaunchCommand? Command = null, NotificationRecord? Notification = null, ShareRequest? Share = null, bool AlreadyShown = false, Action<string>? OnShown = null);

// The one way the tray, a notification click, a redirected launch, the global shortcut and the console bring Message Link
// forward. Most of the time that is BringToFront and the target. The case this exists for is a window started in the
// background (--background) that has never been shown: its first show is the one Windows plays the open animation
// for, so the target is opened while the window is still hidden and the window is shown only once a frame with the
// finished target in it has been drawn. Nothing here marks anything read: ConversationView reads only while its window
// is active, and the window is activated only by the show itself.
public sealed partial class MainWindow
{
    private bool everShown, preparingFirstShow, showInactiveAfterLaunch;
    private TaskCompletionSource firstShowDone = CompletedFirstShow();
    // Raised by ChatList_SelectionChanged with the task that opens the selected conversation.
    private event Action<Task>? SelectionOpening;

    // Shared subclass for window messages other features register (session end, hotkey, power and lock). Null when
    // Windows refused the subclass; every user must tolerate that.
    internal WindowMessages? ShellMessages { get; private set; }
    internal bool StartedInBackground { get; private set; }

    private static TaskCompletionSource CompletedFirstShow()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        done.TrySetResult();
        return done;
    }

    private void InstallShellMessages(nint hwnd)
    {
        ShellMessages = WindowMessages.Install(hwnd);
        if (ShellMessages is null) AppLog.Write("window messages unavailable");
        // Kept (disposed) rather than cleared, so a feature removing its messages as the window closes finds it.
        Closed += (_, _) => ShellMessages?.Dispose();
    }

    private void InitializeShell()
    {
        AppWindow.Changed += (_, args) =>
        {
            if (!args.DidVisibilityChange || !AppWindow.IsVisible) return;
            everShown = true;
            // An update's restart comes back with the window (App.StoreUpdates.cs). Hiding says so in HideInTray only,
            // since a window that closes for a quit or a sign-out was shown until then.
            App.Current.NoteWindowShown(true);
        };
        // Whether anybody could be looking, for a provider that asks its service less often while nobody is.
        WindowPresence.Track(this);
    }

    // Called by App for a --background launch, before anything could show the window. The first activation, whenever
    // the user asks for the window, then counts as coming back after being away (ReconcileUnreadOnFocus).
    internal void StartInBackground()
    {
        StartedInBackground = true;
        awaySince = DateTimeOffset.UtcNow;
        hiddenAt = Environment.TickCount64;
        EnsureTray();
        AppLog.Write("launch kind=background");
    }

    // Shown but not activated: nothing is read and focus stays where it is. For a background launch that has no tray
    // icon to open it from. Still drawing for its launch, it is shown this way by the reveal once it has drawn.
    internal void ShowWithoutActivating(string reason)
    {
        if (closed) return;
        if (HeldForLaunch) { showInactiveAfterLaunch = true; AppLog.Write($"window show_inactive after_launch reason={reason}"); return; }
        if (AppWindow.IsVisible) return;
        // Windows has no maximized show that leaves focus alone, so a saved maximize is given up here rather than held
        // for a later BringToFront, which would maximize the window under someone already working in it.
        maximizeOnShow = false;
        AppWindow.Show(false);
        WindowBackground.PaintNow(this);
        AppLog.Write($"window shown without activating reason={reason}");
    }

    // True when the window has already been shown before and can come forward immediately without disturbing launch
    // reveal or first-show preparation.
    internal bool CanBringToFrontImmediately => !closed && !HeldForLaunch && !preparingFirstShow && (everShown || AppWindow.IsVisible);

    // Brings an already-shown window forward on a notification click before async lookup finishes, holding reads on
    // whatever conversation was left open until the notification opens its own target or the user engages with the view.
    internal void BringToFrontForNotification()
    {
        if (!CanBringToFrontImmediately) return;
        Conversation.HoldReadsUntilEngaged();
        BringToFront();
    }

    internal async Task OpenFromShellAsync(ShellRequest request)
    {
        if (closed) return;
        // A second request while the first show is being prepared (a double click on the tray icon) waits for that show
        // and then goes the ordinary way.
        while (preparingFirstShow)
        {
            await firstShowDone.Task;
            if (closed) return;
        }
        switch (FirstShowPlan.For(everShown || AppWindow.IsVisible, HeldForLaunch))
        {
            case FirstShowStep.ShowAfterReveal:
                RequestShowAfterLaunch();
                request.OnShown?.Invoke("after_reveal");
                // A background launch arms no first conversation; asked for while still drawing, it opens the one an
                // ordinary launch would, unless a notification asked (FirstShowPlan.OpensFirstConversation). The reveal
                // shows the window once it has drawn.
                if (StartedInBackground && FirstShowPlan.OpensFirstConversation(request.Origin, HasShellTarget(request)))
                    EnableStartupConversation();
                await RunShellTargetAsync(request);
                break;
            case FirstShowStep.ShowNow:
                // A share comes forward for its picker, not for the conversation that happens to be open behind it.
                if (request.Share is not null) Conversation.HoldReadsUntilEngaged();
                if (!request.AlreadyShown) { BringToFront(); request.OnShown?.Invoke("show_now"); }
                await RunShellTargetAsync(request);
                break;
            default:
                await PrepareFirstShowAsync(request);
                break;
        }
    }

    private static bool HasShellTarget(ShellRequest request) => request.Notification is not null || request.Command is not null || request.Share is not null;

    // A notification opens its conversation, a launch command runs.
    // Settings and Unread are targets too, so like every other one they rule out the first conversation a launch would
    // open; otherwise Unread would narrow the list and the controller would open (and the show read) its top row.
    private async Task RunShellTargetAsync(ShellRequest request)
    {
        if (request.Notification is { } record) { await OpenNotificationAsync(record); return; }
        // Asks which conversation once the window is on screen (MainWindow.Share).
        if (request.Share is { } share) { RunShare(share, request.Origin); return; }
        // Nothing set up: Open shows the welcome, and the tray's New chat and the jump list's tasks say on it what comes first, rather
        // than bringing forward a window that already showed something else (MainWindow.Welcome).
        if (AnswerWhileWelcome(request.Command, request.Origin)) { CancelStartupConversation(); return; }
        switch (request.Command)
        {
            case null: break;
            case { Action: LaunchAction.Settings }: CancelStartupConversation(); ShowSettings(true); break;
            // An account's sign-in, which an older server asked for: accounts sign in on the server's page now, so it opens Settings, whose cards lead there.
            case { Action: LaunchAction.SignIn }: CancelStartupConversation(); ShowSettings(true); break;
            case { Action: LaunchAction.Unread }: CancelStartupConversation(); ShowSettings(false); SetScope(InboxScope.Unread); break;
            case var command: RunLaunchCommand(command, request.Origin); break;
        }
    }

    private async Task PrepareFirstShowAsync(ShellRequest request)
    {
        preparingFirstShow = true;
        firstShowDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Whichever conversation the target, or the startup controller, starts opening in the list.
        Task? latestOpen = null;
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async void Opening(Task open)
        {
            latestOpen = open;
            try { await open; } catch (Exception) { /* Reported where it is awaited. */ }
            opened.TrySetResult();
        }
        void Nothing() => opened.TrySetResult();
        SelectionOpening += Opening;
        startupConversation.NothingToOpen += Nothing;
        var work = Task.CompletedTask;
        var target = "none";
        var limited = false;
        var frames = 0;
        try
        {
            Task ready;
            try
            {
                (work, ready, target) = StartHiddenTarget(request, opened.Task, () => latestOpen);
            }
            catch (Exception error)
            {
                work = Task.FromException(error);
                ready = Task.CompletedTask;
            }
            // Bounded like the launch hold: a conversation that is slow to load is shown loading rather than never.
            var remaining = FirstShowPlan.HoldFor(request.Origin) - clock.Elapsed;
            if (!ready.IsCompleted)
                limited = remaining <= TimeSpan.Zero || await Task.WhenAny(ready, Task.Delay(remaining)) != ready;
            // Shown after a frame with the target in it has been presented (the same rule as RevealAfterNextFrame).
            if (!closed) frames = await WaitForFramesAsync(2, TimeSpan.FromMilliseconds(250)) ? 2 : 0;
        }
        finally
        {
            SelectionOpening -= Opening;
            startupConversation.NothingToOpen -= Nothing;
            preparingFirstShow = false;
        }
        if (!closed)
        {
            // Written just before the show, so a window seen on screen before this line's time was shown unprepared
            // (tools/Probe-Shell.ps1 compares the two).
            AppLog.Write($"window first_show origin={request.Origin} target={target} wait_ms={clock.ElapsedMilliseconds} " +
                $"frames={frames} reason={(limited ? "limit" : "frames")}");
            // Its first show: BringToFront applies a saved maximize as it shows, and Windows plays the open animation.
            BringToFront();
            request.OnShown?.Invoke("first_show");
            WindowBackground.PaintNow(this);
            // Focus needs a window on screen.
            if (request.Command is { Action: LaunchAction.Search } search) RunLaunchCommand(search, request.Origin);
            // Its picker is a dialog, and a dialog needs the window on screen.
            if (request.Share is { } share) RunShare(share, request.Origin);
        }
        firstShowDone.TrySetResult();
        // The caller waits for the target and sees its failure.
        await work;
    }

    // Starts the target while the window is hidden. work: what the caller awaits. ready: when the target is drawable.
    private (Task Work, Task Ready, string Target) StartHiddenTarget(ShellRequest request, Task opened, Func<Task?> latestOpen)
    {
        if (request.Notification is { } record)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var open = OpenNotificationAsync(record, () => ready.TrySetResult());
            _ = open.ContinueWith(_ => ready.TrySetResult(), TaskContinuationOptions.ExecuteSynchronously);
            return (open, ready.Task, "chat");
        }
        // Nothing to open behind the picker, which follows the show; nor the first conversation, which nobody picked.
        if (request.Share is not null)
        {
            CancelStartupConversation();
            return (Task.CompletedTask, Task.CompletedTask, "share");
        }
        if (request.Command is not { } command)
        {
            // A notification left with nothing to open asks only for the window.
            if (!FirstShowPlan.OpensFirstConversation(request.Origin, hasTarget: false))
                return (Task.CompletedTask, Task.CompletedTask, "none");
            // The first conversation an ordinary launch opens. The startup controller treats a window being prepared
            // for its first show as visible, and reports NothingToOpen when there is none.
            EnableStartupConversation();
            return startupConversation.Pending ? (Task.CompletedTask, opened, "startup") : (Task.CompletedTask, Task.CompletedTask, "none");
        }
        CancelStartupConversation();
        switch (command.Action)
        {
            case LaunchAction.OpenChat when command.ChatId is { } id:
                // Before the list has loaded the command waits for it, as it does at launch; the conversation it then
                // selects is what the show waits for.
                if (!chatsReady) { RunLaunchCommand(command, request.Origin); return (Task.CompletedTask, opened, "chat"); }
                var open = OpenChatByIdAsync(id, request.Origin);
                return (open, AfterAsync(open, latestOpen), "chat");
            case LaunchAction.NewChat:
                if (!chatsReady) { RunLaunchCommand(command, request.Origin); return (Task.CompletedTask, Task.CompletedTask, "new_chat"); }
                var pane = ShowNewChatAsync(false);
                return (pane, pane, "new_chat");
            case LaunchAction.Settings:
                ShowSettings(true);
                return (Task.CompletedTask, Task.CompletedTask, "settings");
            case LaunchAction.Unread:
                ShowSettings(false); SetScope(InboxScope.Unread);
                return (Task.CompletedTask, Task.CompletedTask, "unread");
            case LaunchAction.Search:
                return (Task.CompletedTask, Task.CompletedTask, "search");
            default:
                return (Task.CompletedTask, Task.CompletedTask, "none");
        }
    }

    // The target, then the conversation it selected in the list, if it selected one.
    private static async Task AfterAsync(Task work, Func<Task?> latestOpen)
    {
        try { await work; } catch (Exception) { return; }
        // Selecting a row raises SelectionChanged at once; a yield covers one that is queued instead.
        if (latestOpen() is null) await Task.Yield();
        if (latestOpen() is { } open)
            try { await open; } catch (Exception) { /* Reported where it is awaited. */ }
    }

    // True once count frames have been rendered, false if limit passed first.
    private Task<bool> WaitForFramesAsync(int count, TimeSpan limit)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = 0;
        var timer = DispatcherQueue.CreateTimer();
        void Finish(bool rendered)
        {
            CompositionTarget.Rendering -= Rendered;
            timer.Stop();
            done.TrySetResult(rendered);
        }
        void Rendered(object? sender, object args) { if (++frames >= count) Finish(true); }
        timer.IsRepeating = false;
        timer.Interval = limit;
        timer.Tick += (_, _) => Finish(false);
        CompositionTarget.Rendering += Rendered;
        timer.Start();
        return done.Task;
    }
}
