using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Helpers;

namespace MessageLink.App;

// How a run ends, and what the next one learns about it: the bounded wait for this window's sends, the record a crash
// leaves, and what launch finds left over from before.
public partial class App
{
    // Tasks that failed with nobody awaiting them. Counted, never described: the codebase starts many tasks it does not
    // wait for, so a number here is not by itself a fault, and it is reported once, at shutdown.
    private static int unobservedTasks;

    private void WatchForCrashes()
    {
        UnhandledException += (_, error) => RecordCrash(error.Exception, "ui");
        // An exception on a worker thread ends the process as surely, and without this would leave no line at all.
        AppDomain.CurrentDomain.UnhandledException += (_, error) => RecordCrash(error.ExceptionObject as Exception, "worker");
        TaskScheduler.UnobservedTaskException += (_, _) => Interlocked.Increment(ref unobservedTasks);
    }

    // Code locations only: an exception's message and parameter values can carry private content. Written before this
    // returns, because WinUI ends the process the moment its handler does. This cannot name a native XAML failure that
    // never reaches managed code; for that the next launch's previous_exit=unclean is the only record.
    private static void RecordCrash(Exception? exception, string thread)
    {
        try
        {
            var frames = exception is null ? [] : new StackTrace(exception, false).GetFrames() ?? [];
            var methods = string.Join(" > ", frames.Take(8).Select(frame =>
                frame.GetMethod() is { } method ? $"{method.DeclaringType?.FullName}.{method.Name}" : "unknown"));
            AppLog.WriteNow($"unhandled exception type={exception?.GetType().Name ?? "unknown"} thread={thread} methods={methods}");
        }
        catch (Exception) { }
        FlushLogs();
    }

    // Every log's queued lines, written now on this thread: the process is about to end and nothing waits for the
    // background drains.
    internal static void FlushLogs()
    {
        AppLog.Flush();
        GoogleMessagesLog.Flush();
        MessengerLog.Flush();
        GoogleVoiceLog.Flush();
        InstagramLog.Flush();
    }

    // Off the launch path. The helper count was taken in Program before anything could start one, so this launch's own
    // helpers are never among them; they are only counted, because one that predates this process may belong to a copy
    // still running on another data folder.
    private static async Task LogLaunchEvidenceAsync()
    {
        AppLog.Write($"launch previous_exit={Program.PreviousExit}");
        if (Program.Leftovers is not { } counting) return;
        try
        {
            var (counts, unreadable) = await counting;
            AppLog.Write($"launch leftover_helpers={counts.Sum()} gmessages={counts[0]} messenger={counts[1]} gvoice={counts[2]} instagram={counts[3]} tailnet={counts[4]} unreadable={unreadable}");
        }
        catch (Exception failure) { AppLog.Write($"launch leftover_helpers=unknown error={failure.GetType().Name}"); }
    }

    // The shutdown under way, whichever path started it, so a session end that arrives during an ordinary close waits
    // for that close rather than starting a second one.
    private Task shutdown = Task.CompletedTask;
    // Set once the run marker is gone, after which a late session-end message must not write it back.
    private bool runEnded;
    private Task? sessionEnd;

    // Windows has asked to end the session and Message Link agreed (MainWindow.Session.cs). Cleared if another application
    // refuses it. Once the session really ends, nothing starts Message Link again (Program.SessionEnded).
    internal bool SessionEnding { get; private set; }

    internal void QuerySessionEnd(string reason)
    {
        AppLog.Write($"session end query reason={reason}");
        SessionEnding = true;
        services?.GetService<ProtocolSeams>()?.Link?.HoldWatch(true);
        if (!runEnded) RunMarker.MarkSessionEnding(Program.RunMarkerPath);
    }

    internal void CancelSessionEnd()
    {
        SessionEnding = false;
        services?.GetService<ProtocolSeams>()?.Link?.HoldWatch(false);
        if (!runEnded) RunMarker.MarkRunning(Program.RunMarkerPath);
        AppLog.Write("session end cancelled");
    }

    // The close Windows allows a few seconds for: the same steps as any other, on the session's shorter budget. The
    // window writes drafts meanwhile (drafts, bounded by the window); the stores they go to are released only after.
    // At most once: a second call gets the first one's task, and one that arrives during an ordinary close waits for it.
    internal Task EndSessionAsync(string reason, Task? drafts = null)
    {
        if (sessionEnd is not null) return sessionEnd;
        SessionEnding = true;
        Program.SessionEnded = true;
        AppLog.Write($"session end closing reason={reason} already_closing={shuttingDown}");
        return sessionEnd = ShutdownAsync("session_end", ShutdownBudget.Session, drafts);
    }

    private void Shutdown(string reason) => _ = ShutdownAsync(reason, ShutdownBudget.Normal);

    // This PC's own server ended for a reset or a restore chosen on its page (LocalLink.RelaunchForRestore): the window closes and launches again, and the
    // launch applies it before anything opens the data folder (Program, PcServerRestore).
    internal static void RelaunchForServerRestore()
    {
        if (Current is not App app || app.dispatcher is not { } ui) return;
        _ = ui.InvokeAsync(() =>
        {
            Program.RelaunchArguments ??= "";
            app.Shutdown("server_restore");
            return Task.CompletedTask;
        });
    }

    private Task ShutdownAsync(string reason, ShutdownBudget budget, Task? drafts = null)
    {
        if (shuttingDown) return shutdown;
        shuttingDown = true;
        return shutdown = RunShutdownAsync(reason, budget, drafts);
    }

    // Every step is guarded and the last ones always run: otherwise a failure while stopping Google would skip the
    // rest of the close and end in the unhandled-exception path instead.
    private async Task RunShutdownAsync(string reason, ShutdownBudget budget, Task? drafts)
    {
        var clock = Stopwatch.StartNew();
        // The server page's window is this app's and goes first, not after the sends and the server's stop below (ServerPageWindow.CloseOpen).
        try { ServerPageWindow.CloseOpen(); } catch (Exception failure) { AppLog.Write($"shutdown server_page error={failure.GetType().Name}"); }
        // Scheduled messages that are only waiting stay for the next run: none starts sending from here on.
        try { StopScheduling(); } catch (Exception failure) { AppLog.Write($"shutdown scheduling error={failure.GetType().Name}"); }
        try
        {
            // A message still in its Undo send wait is not sent: it goes back to its conversation's draft. Every
            // quit path has done this already; this catches one that did not (the main window closed some other way), on
            // the sends bound. Written before the stores are released with the services below.
            if (window is { } main && services?.GetService<MessageLink.Presentation.Services.Outbox>() is { IsHolding: true })
                await main.ReturnHeldSendsAsync("shutdown").WaitAsync(budget.Sends);
        }
        catch (Exception failure) { AppLog.Write($"shutdown undo-send error={failure.GetType().Name}"); }
        // A client of a server writes the read-here marks at most once in two seconds (ReadHereMarks.DefaultWriteDelay): those still waiting are written now,
        // before the connection is let go, or a conversation read just before the quit shows unread again. Into the replica, which sends them when it can.
        try
        {
            if (services?.GetService<MessageLink.Presentation.Services.ReadHereMarks>() is { } marks) await marks.WriteNowAsync().WaitAsync(budget.Sends);
        }
        catch (Exception failure) { AppLog.Write($"shutdown read-here error={failure.GetType().Name}"); }
        try
        {
            snoozeLifetime.Cancel();
            if (notifications is not null) notifications.Invoked -= NotificationInvoked;
            // No provider runs in this process to close. A client of the server waits for its own sends, whose answers come over the connection it is about
            // to let go, and stops the server only if it started it (StopLocalAsync); a send this closing still cuts off is outcome unknown,
            // asked about in the next run, never sent again. The sample has nothing to wait for.
            if (services is not null && LocalRequested) await StopLocalAsync(budget);
            if (drafts is not null) await drafts;
        }
        catch (Exception failure) { AppLog.Write($"shutdown error={failure.GetType().Name}"); }
        finally
        {
            // This PC's Tailscale node ends here rather than with the process: a relaunch starts its own on the same state, and two would be one device twice.
            try { await MessageLink.App.Services.Tailnet.PcTailnet.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception) { }
            try { WriteActivitySummaryAtExit(); } catch (Exception) { }
            // The container first, newest first, so the window's own parts let go before the replica and the outbox they were made over; then the client
            // composition, which disposes each of its parts once, those the container handed out included (each does nothing the second time).
            try { services?.Dispose(); } catch (Exception) { }
            try { client?.Dispose(); } catch (Exception) { }
            services = null;
            Program.EndRun();
            runEnded = true;
            AppLog.Write($"shutdown done reason={reason} ms={clock.ElapsedMilliseconds} helpers_left={HelperConnection.LiveCount} unobserved_tasks={Volatile.Read(ref unobservedTasks)}");
            FlushLogs();
            // A Store update's quit (App.StoreUpdates.cs): the install comes last, with this run already ended cleanly.
            if (installUpdateAtExit)
            {
                try { await InstallAfterShutdownAsync(); }
                catch (Exception failure) { AppLog.WriteNow($"update install outcome=failed_{failure.GetType().Name}"); RelaunchAfterUpdate(); }
            }
            Exit();
        }
    }

#if DEBUG
    // Throws on the interface thread, on purpose, so the crash record can be checked end to end: the development copy's
    // app.log must then hold "unhandled exception type=InvalidOperationException thread=ui". Program gives it a scratch
    // data folder of its own; nothing is built, signed in or started.
    private bool RunCrashProbe()
    {
        if (!Environment.GetCommandLineArgs().Contains("--crash-probe")) return false;
        AppLog.Write("crash probe armed");
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().TryEnqueue(() => throw new InvalidOperationException());
        return true;
    }
#endif
}
