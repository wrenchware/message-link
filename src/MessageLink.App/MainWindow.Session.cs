using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using MessageLink.App.Services;

namespace MessageLink.App;

// Windows ending the session: a restart, a sign-out, or the installer's Restart Manager close. Left unanswered, those
// messages end Message Link mid-run: drafts still waiting to be written are lost, each Voice account's protected cookie
// save and Instagram's cursor save are skipped, and the next launch says previous_exit=unclean.
//
// WM_QUERYENDSESSION is agreed to at once and starts writing drafts, with no dialog: nobody is there to answer one, and
// the window is never brought forward. WM_ENDSESSION then runs the ordinary close on a short budget and waits for it
// on this thread, pumping messages, because Windows may end the process the moment the message returns. A send already
// on the wire gets the budget's short wait and is then unknown; nothing is resent. Nothing registers for a restart
// either: the installer does not restart Message Link, and it is left closed for the user to start.
//
// Also, for measurement only, sleep, resume, lock, unlock and network changes are logged. None of them changes what
// Message Link does.
public sealed partial class MainWindow
{
    private const int SessionFlushLimitMs = 1500, SessionEndLimitMs = 4500;
    private Task? sessionFlush;
    private bool sessionQueried, closingApprovedBeforeSession, sessionFlushStale;

    partial void InitializeSessionEnd(nint hwnd)
    {
        WatchNetwork();
        if (ShellMessages is not { } messages) { AppLog.Write("session end hook unavailable"); return; }
        SessionEnd.Route(messages,
            query: reason =>
            {
                // A WM_CLOSE that follows must close, not hide in the tray.
                if (!sessionQueried) closingApprovedBeforeSession = closingApproved;
                sessionQueried = true;
                closingApproved = true;
                // The conversation windows open now reopen next time, whichever of them close as the process ends.
                // Written by the flush below.
                _ = conversationWindows.FreezeLayoutAsync();
                App.Current.QuerySessionEnd(reason);
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, () => _ = BeginSessionFlushAsync());
            },
            cancel: () =>
            {
                // Back to what it was: a close the user had already approved stays approved.
                if (sessionQueried) closingApproved = closingApprovedBeforeSession;
                sessionQueried = false;
                conversationWindows.ThawLayout();
                // What that flush wrote is now old: the user goes on typing, so a later session end flushes afresh.
                sessionFlushStale = sessionFlush is not null;
                App.Current.CancelSessionEnd();
            },
            end: reason => EndSession(hwnd, reason));
        SessionEnd.Watch(messages, AppLog.Write);
        // The lock is also whether anybody could be looking (AppPresence), which Instagram's poll slows for.
        messages.Add(SessionEnd.WM_WTSSESSION_CHANGE, (wParam, _) =>
        {
            if (SessionEnd.SessionWord(wParam) is { } word) AppPresence.Shared.SessionLocked(word == "lock");
            return null;
        });
        var registered = SessionNative.WTSRegisterSessionNotification(hwnd, 0 /* NOTIFY_FOR_THIS_SESSION */);
        if (!registered) AppLog.Write("session lock notifications unavailable");
        Closed += (_, _) => { if (registered) SessionNative.WTSUnRegisterSessionNotification(hwnd); };
    }

    // The flushes a quit makes (FlushForLeaveAsync), without its questions, each guarded so one failing does not skip the rest, and
    // bounded as a whole. Started once per session end, whichever message gets here first. After a cancelled end the
    // earlier flush is stale, so the next one starts a new flush; if the earlier one is somehow still running, the new
    // one follows it rather than writing the same stores alongside it.
    private Task BeginSessionFlushAsync()
    {
        if (sessionFlush is null) sessionFlush = SessionFlushAsync();
        else if (sessionFlushStale)
            sessionFlush = sessionFlush.IsCompleted ? SessionFlushAsync() : FlushAfterAsync(sessionFlush);
        sessionFlushStale = false;
        return sessionFlush;
    }

    private async Task FlushAfterAsync(Task previous)
    {
        try { await previous; } catch (Exception) { }
        await SessionFlushAsync();
    }

    private async Task SessionFlushAsync()
    {
        var clock = Stopwatch.StartNew();
        var work = FlushForSessionEndAsync();
        var completed = await Task.WhenAny(work, Task.Delay(SessionFlushLimitMs)) == work;
        var saved = completed && (!Composer.HasDrafts || Composer.DraftsSaved) && !conversationWindows.HasUnsavedDrafts;
        AppLog.Write($"session end drafts saved={saved} ms={clock.ElapsedMilliseconds}");
    }

    private async Task FlushForSessionEndAsync()
    {
        // First, before the close starts beside it (EndSession): Undo send's held messages go back to their drafts, taken
        // in this turn so the shutdown finds none, and are then written with the rest.
        try { await ReturnHeldSendsAsync("session"); } catch (Exception failure) { AppLog.Write($"session end flush step=held error={failure.GetType().Name}"); }
        try { await layoutWriter.FlushAsync(); } catch (Exception failure) { AppLog.Write($"session end flush step=layout error={failure.GetType().Name}"); }
        try { await conversationWindows.FreezeLayoutAsync(); } catch (Exception failure) { AppLog.Write($"session end flush step=window_layout error={failure.GetType().Name}"); }
        try { await Composer.FlushDraftsAsync(); } catch (Exception failure) { AppLog.Write($"session end flush step=drafts error={failure.GetType().Name}"); }
        try { await conversationWindows.FlushDraftsAsync(); } catch (Exception failure) { AppLog.Write($"session end flush step=windows error={failure.GetType().Name}"); }
        try { await FlushLabelsAsync(); } catch (Exception failure) { AppLog.Write($"session end flush step=labels error={failure.GetType().Name}"); }
        await FlushThreadCopiesAsync();
    }

    // Runs inside WM_ENDSESSION, once. The awaits of the flush and the close resume on this thread, so it pumps
    // messages until both are done or the bound passes. Past the bound the run marker already says "session", so the
    // next launch reports previous_exit=session_unfinished rather than a false clean.
    private void EndSession(nint hwnd, string reason)
    {
        var clock = Stopwatch.StartNew();
        var blocked = SessionNative.ShutdownBlockReasonCreate(hwnd, "Saving drafts and closing connections");
        Task work;
        try
        {
            var flush = BeginSessionFlushAsync();
            work = Task.WhenAll(flush, App.Current.EndSessionAsync(reason, flush));
        }
        catch (Exception failure) { work = Task.FromException(failure); }
        var quit = Pump(work, clock);
        if (blocked) SessionNative.ShutdownBlockReasonDestroy(hwnd);
        if (!work.IsCompleted)
        {
            AppLog.Write($"session end unfinished ms={clock.ElapsedMilliseconds}");
            App.FlushLogs();
        }
        // The close asked the application to exit while this loop was running; its own loop must see that too.
        if (quit is { } code) SessionNative.PostQuitMessage(code);
    }

    // The quit code if WM_QUIT was taken off the queue here, so it can be posted again for the real message loop.
    private static int? Pump(Task work, Stopwatch clock)
    {
        while (!work.IsCompleted && clock.ElapsedMilliseconds < SessionEndLimitMs)
        {
            _ = SessionNative.MsgWaitForMultipleObjectsEx(0, null, 50, SessionNative.QS_ALLINPUT, SessionNative.MWMO_INPUTAVAILABLE);
            // Checked before each message too: while this message (sent by another process) is being handled, a flood can
            // keep the queue from ever emptying, and only returning from it ends the flood (ShellLayoutStore.WriteAsync).
            while (!work.IsCompleted && clock.ElapsedMilliseconds < SessionEndLimitMs && SessionNative.PeekMessageW(out var message, 0, 0, 0, SessionNative.PM_REMOVE))
            {
                if (message.message == SessionNative.WM_QUIT) return (int)message.wParam;
                SessionNative.TranslateMessage(ref message);
                SessionNative.DispatchMessageW(ref message);
            }
        }
        return null;
    }

    // -1 before the first answer; then 0 or 1. Written from the network thread that raises the event.
    private int lastInternet = -1;

    private void WatchNetwork()
    {
        Windows.Networking.Connectivity.NetworkStatusChangedEventHandler changed = _ =>
        {
            var now = HasInternet();
            if (now is not { } value) return;
            var state = value ? 1 : 0;
            if (Interlocked.Exchange(ref lastInternet, state) == state) return;
            AppLog.Write($"network changed internet={value}");
        };
        // Off the launch path. The value at launch is read too, so the first change is compared with it rather than
        // always logged.
        _ = Task.Run(() =>
        {
            try { Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged += changed; }
            catch (Exception failure) { AppLog.Write($"network watch unavailable error={failure.GetType().Name}"); return; }
            if (HasInternet() is { } value) Interlocked.CompareExchange(ref lastInternet, value ? 1 : 0, -1);
        });
        Closed += (_, _) =>
        {
            try { Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged -= changed; } catch (Exception) { }
        };
    }

    private static bool? HasInternet()
    {
        try
        {
            return Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile()?.GetNetworkConnectivityLevel()
                == Windows.Networking.Connectivity.NetworkConnectivityLevel.InternetAccess;
        }
        catch (Exception) { return null; }
    }

    private static class SessionNative
    {
        public const uint QS_ALLINPUT = 0x04FF, MWMO_INPUTAVAILABLE = 0x4, PM_REMOVE = 0x1, WM_QUIT = 0x0012;

        [StructLayout(LayoutKind.Sequential)]
        public struct Msg
        {
            public nint hwnd;
            public uint message;
            public nint wParam;
            public nint lParam;
            public uint time;
            public int x;
            public int y;
            public uint lPrivate;
        }

        [DllImport("user32.dll")]
        public static extern uint MsgWaitForMultipleObjectsEx(uint count, nint[]? handles, uint milliseconds, uint wakeMask, uint flags);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PeekMessageW(out Msg message, nint hwnd, uint filterMin, uint filterMax, uint remove);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TranslateMessage(ref Msg message);
        [DllImport("user32.dll")]
        public static extern nint DispatchMessageW(ref Msg message);
        [DllImport("user32.dll")]
        public static extern void PostQuitMessage(int exitCode);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShutdownBlockReasonCreate(nint hwnd, string reason);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShutdownBlockReasonDestroy(nint hwnd);
        [DllImport("wtsapi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);
        [DllImport("wtsapi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSUnRegisterSessionNotification(nint hwnd);
    }
}
