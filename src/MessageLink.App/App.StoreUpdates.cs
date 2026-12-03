using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Store updates installed by the app itself (StoreUpdates in Presentation decides when). The install
// is a quit like the tray's: pending sends and draft saves finish, helpers stop within the shutdown bound, the run marker
// says clean. Only then, with nothing of this run left but the process, is the Store asked to install; it closes the
// app to do so, and Windows starts it again as it was, in the tray or with its window (WindowsStoreUpdates.RegisterRestart).
public partial class App
{
    private StoreUpdates? storeUpdates;
    private WindowsStoreUpdates? storePort;
    private bool installUpdateAtExit;
    private string updateOrigin = "";

    // The install itself is bounded: it was downloaded already, so this is the Store deploying it.
    private static readonly TimeSpan InstallBound = TimeSpan.FromMinutes(5);

    internal StoreUpdates? StoreUpdates => storeUpdates;

    // Once, after the window is up (RegisterAfterShownAsync); the first check waits minutes past that.
    private void StartStoreUpdates()
    {
        if (WindowsStoreUpdates.TakeResult(AppVersion, LaunchWord(Program.Launch)) is { } result)
        {
            AppLog.Write(result);
            // Back on the same version after an install: whatever stopped it waits out the failure's hold-off.
            if (result.Contains(" outcome=unchanged ", StringComparison.Ordinal)) WindowsStoreUpdates.HoldOff(updateTiming.AfterFailure);
        }
        if ((SampleMode.Active ? "sample" : WindowsStoreUpdates.Unavailable()) is { } why) { AppLog.Write($"update check outcome={why}"); return; }
        // Without the restart Windows makes after an update, the install would leave Message Link closed until the next
        // sign-in, so nothing is installed from here at all.
        restartShown = window is { } shown && shown.AppWindow.IsVisible;
        var registration = WindowsStoreUpdates.RegisterRestart(RestartArgument(restartShown));
        AppLog.Write($"update restart registration outcome={registration} shown={restartShown}");
        if (registration != "ok") { AppLog.Write("update check outcome=no_restart"); return; }
        restartRegistered = true;
        try { storePort = WindowsStoreUpdates.Create(); }
        catch (Exception failure) { AppLog.Write($"update check outcome=failed_setup error={failure.GetType().Name}"); return; }
        var holdOff = WindowsStoreUpdates.HoldOffRemaining();
        if (holdOff > TimeSpan.Zero) AppLog.Write($"update check held_off_minutes={(int)holdOff.TotalMinutes}");
        updateTiming = updateTiming.HoldingOff(holdOff);
        storeUpdates = new StoreUpdates(storePort, UpdateQuietnessAsync, InstallUpdateAsync, AppLog.Write, updateTiming);
        storeUpdates.Changed += () => dispatcher?.InvokeAsync(() => { window?.StoreUpdateChanged(); return Task.CompletedTask; });
        _ = storeUpdates.RunAsync(snoozeLifetime.Token);
    }

    private StoreUpdateTiming updateTiming = StoreUpdateTiming.Default;

    // Whether the window was showing, so the restart after an update keeps the last state. Changed
    // only by the window going to the tray or coming out of it, never by its closing: a quit or a sign-out closes a shown
    // window, which then comes back shown.
    private bool restartShown, restartRegistered;

    private static string RestartArgument(bool shown) =>
        shown ? MessageLink.Presentation.Services.LaunchCommand.RestoredArgument : MessageLink.Presentation.Services.LaunchCommand.BackgroundArgument;

    // From MainWindow, on the interface thread: the window came out of the tray (shown) or went to it.
    internal void NoteWindowShown(bool shown)
    {
        if (!restartRegistered || shuttingDown || installUpdateAtExit || restartShown == shown) return;
        restartShown = shown;
        if (WindowsStoreUpdates.RegisterRestart(RestartArgument(shown)) is var outcome && outcome != "ok")
            AppLog.Write($"update restart registration outcome={outcome} shown={shown}");
    }

    private static string LaunchWord(LaunchPlan launch) => launch switch
    {
        LaunchPlan.Background { Reveal: BackgroundReveal.Restored } => "restored",
        LaunchPlan.Background { Reveal: BackgroundReveal.RestoredFront } => "front",
        LaunchPlan.Background => "background",
        _ => "plain",
    };

    private static string AppVersion => typeof(App).Assembly.GetName().Version is { } version ? $"{version.Major}.{version.Minor}.{version.Build}" : "unknown";

    private async Task<LeaveFacts> UpdateQuietnessAsync()
    {
        LeaveFacts? now = null;
        if (dispatcher is not null)
            await dispatcher.InvokeAsync(() => { now = window?.ReadLeaveFacts(); return Task.CompletedTask; });
        // A run with no window (a notification's own process) is never quiet.
        return now ?? LeaveFacts.Quiet(TimeSpan.Zero) with { Busy = true, ShuttingDown = shuttingDown };
    }

    internal bool IsShuttingDown => shuttingDown;

    // The same rule the schedule applied, asked again at each step of the quit: for the schedule's own install the window
    // must still be in the tray (the person may have opened it meanwhile); for the person's, only the window rule is left out.
    private string? UpdateBlocker(string origin) => window?.ReadLeaveFacts() is { } now
        ? StoreUpdatePolicy.Blocker(now, byPerson: origin == "person", updateTiming.HiddenLongEnough)
        : "shutting_down";

    // StoreUpdates found a quiet moment, or the person chose Restart to update. Null once the quit is under way.
    private async Task<string?> InstallUpdateAsync(string origin)
    {
        string? refusal = "shutting_down";
        if (dispatcher is null) return refusal;
        await dispatcher.InvokeAsync(async () => refusal = await BeginUpdateQuitAsync(origin));
        return refusal;
    }

    private async Task<string?> BeginUpdateQuitAsync(string origin)
    {
        if (window is not { } main || shuttingDown || storePort is null) return "shutting_down";
        // Asked again after the window's drafts are written: the moment may have passed while they were.
        if (await main.PrepareUpdateQuitAsync() is { } refusal) return refusal;
        if (UpdateBlocker(origin) is { } blocker) return blocker;
        // This PC's own server runs from the package folder too, and stops the way the tray's Stop Message Link Server does
        // it, refusing while one of its own sends is on the wire. The next launch starts it again.
        var stopServer = LocalRequested && ProtocolMode.Current.OwnServer && !StopServerOnQuit;
        AppLog.Write($"update install closing origin={origin}");
        // The window sets these between its last check and its Close, with nothing awaited in between, so nothing typed
        // or sent during the close's own waits is lost to it.
        var closing = await main.CloseForUpdateAsync(() => UpdateBlocker(origin), () =>
        {
            installUpdateAtExit = true;
            updateOrigin = origin;
            if (stopServer) StopServerOnQuit = true;
        });
        if (closing is not null) AppLog.Write($"update install closing refused reason={closing} origin={origin}");
        return closing;
    }

    // The last step of the shutdown, after the run marker is gone and the logs are written (RunShutdownAsync).
    private async Task InstallAfterShutdownAsync()
    {
        // Whatever of this package still runs would be ended by the install. A helper or the server still in a call is
        // exactly what must not be cut off for an update, so this run starts again in the tray instead, not updated. A
        // process whose folder could not be read may be one of them, so it counts too.
        var left = HelperProcesses.Running(AppContext.BaseDirectory, [.. HelperProcesses.Names, Path.GetFileNameWithoutExtension(LocalServer.FileName)], DateTime.MaxValue, out var unreadable).Count;
        if (left > 0 || unreadable > 0 || storePort is null)
        {
            AppLog.WriteNow($"update install deferred reason=processes_running count={left} unreadable={unreadable} origin={updateOrigin}");
            WindowsStoreUpdates.HoldOff(updateTiming.AfterFailure);
            RelaunchAfterUpdate();
            return;
        }
        WindowsStoreUpdates.MarkPending(AppVersion);
        // The person's own Restart to update, from the open window: the restart brings it forward. The schedule's installs
        // happen in the tray, which the registration already says.
        if (updateOrigin == "person" &&
            WindowsStoreUpdates.RegisterRestart(MessageLink.Presentation.Services.LaunchCommand.RestoredFrontArgument) is var registered && registered != "ok")
            AppLog.WriteNow($"update restart registration outcome={registered} front=yes");
        storePort.Installing = true;
        string outcome;
        try { outcome = await storePort.InstallAsync().WaitAsync(InstallBound); }
        catch (TimeoutException) { outcome = "timeout"; }
        catch (Exception failure) { outcome = "failed_" + failure.GetType().Name; }
        storePort.Installing = false;
        // Still running: the Store did not close Message Link (it failed, or put the update off until the package is free).
        AppLog.WriteNow($"update install outcome={outcome} origin={updateOrigin}");
        if (outcome != "completed") WindowsStoreUpdates.HoldOff(updateTiming.AfterFailure);
        RelaunchAfterUpdate();
    }

    // This run has shut down either way, so the next one starts as this one was (the restart Windows makes says the same),
    // through the package's alias so that it is whatever version is now registered. A launch someone made meanwhile keeps
    // its own arguments (RelaunchWhenClosed).
    private void RelaunchAfterUpdate()
    {
        Program.RelaunchArguments ??= updateOrigin == "person" ? MessageLink.Presentation.Services.LaunchCommand.RestoredFrontArgument : RestartArgument(restartShown);
        Program.RelaunchExecutable = WindowsStoreUpdates.AliasPath();
        FlushLogs();
    }
}
