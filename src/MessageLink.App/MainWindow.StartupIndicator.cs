using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// The launch's one "still loading" sign, and only the launch's: the breathing dot in the conversation list's header
// (Views.StartupDot) and Windows' own progress on the taskbar button (Services.TaskbarProgress). They say that services are still connecting, catching up on what came while the app was closed, or being
// read into the list, until StartupProgress calls the launch settled (everything done, or thirty seconds from process
// start). They then fade out and never come back that run: a later reconnect, a wake or a resync stays silent, and the
// existing notices cover real failures.
//
// They wait until the launch has visibly finished arriving. The window is cloaked until drawn (StartupReveal) and the
// avatars are held blank and then faded in together (AvatarGate); two startup indicators at once, or anything moving
// then, is noise, so nothing appears before the avatar gate has opened and the window has been on screen for a
// second and a half, and a launch that settles by then shows nothing at all. With measured timings (shown
// at 0.8-1.0 s, avatars at 1.4 s, every service connected by 3.6-4.8 s, Google's catch-up done by 5.7-6.2 s, the first
// full resync applied at 9.3-10.3 s) that is a dot from about 2.5 s to about 10 s. A background launch never shown before
// it settles shows nothing.
public sealed partial class MainWindow
{
    private static readonly TimeSpan IndicatorQuiet = TimeSpan.FromSeconds(1.5), IndicatorTick = TimeSpan.FromMilliseconds(250),
        HideLimit = TimeSpan.FromSeconds(2);
    private StartupProgress? startupProgress;
    private DispatcherQueueTimer? startupTimer;
    private TaskbarProgress? startupTaskbar;
    private Action<string>? startupConnected;
    // Since process start: the window's first moment on screen. Since that moment: when the dot appeared.
    private TimeSpan? startupWindowShown, startupIndicatorShown;
    // Since process start: when the settled launch began taking the indicator down.
    private TimeSpan? startupFinishing;
    private bool startupWatchEnded, taskbarCurrent;
    private double taskbarFraction = -1;

    private void InitializeStartupIndicator()
    {
        try
        {
            var connections = App.Ports.ProviderConnections;
            // Every service set up on this PC as the window is made: Google Messages only when paired, Messenger and
            // Instagram only with a saved session, and each Google Voice account.
            string[] scopes = [.. new[] { "google-direct:", "messenger:", "instagram:" }.Where(connections.IsConfigured),
                .. App.Ports.VoiceAccounts.KnownAccountKeys.Select(key => Services.GoogleVoice.GoogleVoiceModels.Qualify(key, ""))];
            var progress = startupProgress = new StartupProgress(scopes, CatchUpRuns.Shared.IsRunning);
            // Raised on the feed's thread before the event reaches the sync coordinator, so the moment taken here is before
            // any resync that event asks for begins.
            var queue = DispatcherQueue;
            startupConnected = scope =>
            {
                var at = ProgressIndicator.SinceLaunch;
                queue.TryEnqueue(() => { if (!startupWatchEnded) progress.Connected(scope, at); });
            };
            App.Ports.ConnectionHealth.Connected += startupConnected;
            Sync.ListResynced += StartupResynced;
            startupTimer = queue.CreateTimer();
            startupTimer.Interval = IndicatorTick;
            startupTimer.IsRepeating = true;
            startupTimer.Tick += StartupTick;
            startupTimer.Start();
            Closed += (_, _) => EndStartupWatch("closed");
        }
        // Never the launch's problem: without it there is simply no indicator.
        catch (Exception failure)
        {
            startupWatchEnded = true;
            AppLog.Write($"startup indicator not_shown reason=unavailable error={failure.GetType().Name}");
        }
    }

    private async void NoteLaunchAttempt(string scopePrefix, Task attempt)
    {
        try { await attempt; }
        catch (Exception) { /* The attempt reports its own failure; this only learns that it ended. */ }
        LaunchAttemptEnded(scopePrefix);
    }

    // The launch's own attempt to connect a service has ended (the phone's connect in ConnectAndLoadAsync),
    // connected or not. A service still not connected then has failed for now, and is not loading: its own notice or
    // Settings card says so. Google Messages whose sign-in is being renewed out of sight (MainWindow.GoogleRecovery) is
    // still connecting. Once the launch has settled this does nothing.
    private void LaunchAttemptEnded(string scopePrefix)
    {
        if (closed || startupWatchEnded || startupProgress is not { Settled: null } progress) return;
        foreach (var scope in progress.Scopes.Where(scope => scope.StartsWith(scopePrefix, StringComparison.Ordinal)).ToArray())
        {
            if (progress.IsConnected(scope) || App.Ports.ProviderConnections.IsScopeConnected(scope)) continue;
            if (scope == "google-direct:" && (Connection.IsConnected || App.Ports.GoogleAccount?.State is { SignInHeld: true })) continue;
            progress.Unavailable(scope);
        }
        SettleStartup(progress);
    }

    // A client attaches to a server whose services connected before this window existed, and the server, not this window, restores
    // them, so neither a "connected" event nor a launch attempt of this window's will ever say so. The server's first state does; without
    // it, a client's launch would keep the loading dot up for the full 30 s cap.
    private void NoteServerConnected()
    {
        if (closed || startupWatchEnded || startupProgress is not { Settled: null } progress) return;
        var connections = App.Ports.ProviderConnections;
        var at = ProgressIndicator.SinceLaunch;
        foreach (var scope in progress.Scopes.Where(connections.IsScopeConnected).ToArray()) progress.Connected(scope, at);
        SettleStartup(progress);
    }

    private void StartupResynced(object? sender, TimeSpan began)
    {
        if (startupWatchEnded || startupProgress is not { } progress) return;
        progress.Resynced(began);
        SettleStartup(progress);
    }

    private static void SettleStartup(StartupProgress progress)
    {
        if (progress.Evaluate(ProgressIndicator.SinceLaunch) is not { } settled) return;
        AppLog.Write($"startup settled ms={(long)settled.At.TotalMilliseconds} reason={settled.Reason} pending={settled.Pending} " +
            $"services={settled.Services} connecting={settled.Connecting} catching_up={settled.CatchingUp} syncing={settled.Syncing}");
    }

    private void StartupTick(DispatcherQueueTimer timer, object args)
    {
        if (closed || startupWatchEnded || startupProgress is not { } progress) { EndStartupWatch("closed"); return; }
        var now = ProgressIndicator.SinceLaunch;
        // A service that stopped to wait for the user is not loading (SyncViewModel.NeedsSignIn).
        foreach (var scope in progress.Scopes) if (Sync.NeedsSignIn(scope)) progress.Unavailable(scope);
        SettleStartup(progress);
        // On screen: shown, and no longer held back while it draws for its launch. A background launch is neither.
        var onScreen = AppWindow.IsVisible && !HeldForLaunch;
        if (startupWindowShown is null && onScreen) startupWindowShown = now;
        if (progress.Settled is not null) { FinishStartupIndicator(onScreen, now); return; }
        if (startupIndicatorShown is null)
        {
            if (startupWindowShown is not { } shown || now - shown < IndicatorQuiet || Views.AvatarGate.IsClosed) return;
            startupIndicatorShown = now - shown;
            StartupDot.SetPending(StartupProgress.Describe(progress.Pending()));
            StartupDot.Show(Views.Motion.Enabled);
            startupTaskbar = new(WinRT.Interop.WindowNative.GetWindowHandle(this));
        }
        else StartupDot.SetPending(StartupProgress.Describe(progress.Pending()));
        UpdateStartupTaskbar(onScreen, progress.Fraction());
    }

    // Only while the window has a taskbar button: hidden in the tray it has none, and the one Windows makes when it comes
    // back starts empty, so the fill is set again then.
    private void UpdateStartupTaskbar(bool onScreen, double fraction)
    {
        if (startupTaskbar is not { } taskbar) return;
        if (!onScreen)
        {
            if (taskbarCurrent) { taskbarCurrent = false; taskbar.Forget(); }
            return;
        }
        if (taskbarCurrent && Math.Abs(fraction - taskbarFraction) < .001) return;
        taskbar.Set(fraction);
        taskbarFraction = fraction;
        taskbarCurrent = true;
    }

    private void FinishStartupIndicator(bool onScreen, TimeSpan now)
    {
        if (startupFinishing is { } began)
        {
            // A fade that has not reported its end well after its 400 ms is ended here, so nothing stays up or ticks on.
            if (now - began > HideLimit) { StartupDot.Remove(); EndStartupWatch("settled"); }
            return;
        }
        startupFinishing = now;
        if (startupIndicatorShown is null) { EndStartupWatch(startupWindowShown is null ? "settled_before_show" : "settled_before_quiet"); return; }
        // The taskbar's fill goes with the dot rather than after it. Faded only where somebody could see it fade.
        ClearStartupTaskbar();
        StartupDot.Hide(Views.Motion.Enabled && onScreen, () => EndStartupWatch("settled"));
    }

    private void ClearStartupTaskbar()
    {
        if (startupTaskbar is { } taskbar && taskbarCurrent && !closed) taskbar.Clear();
        taskbarCurrent = false;
    }

    // Once: whatever ended the watch (settled, or the window closing), the indicator's line and the taskbar's are written,
    // and nothing here listens or ticks again this run.
    private void EndStartupWatch(string reason)
    {
        if (startupWatchEnded) return;
        startupWatchEnded = true;
        startupTimer?.Stop();
        if (startupTimer is not null) startupTimer.Tick -= StartupTick;
        startupTimer = null;
        Sync.ListResynced -= StartupResynced;
        if (startupConnected is not null) App.Ports.ConnectionHealth.Connected -= startupConnected;
        startupConnected = null;
        var sinceShown = startupWindowShown is { } shown ? (long)(ProgressIndicator.SinceLaunch - shown).TotalMilliseconds : -1;
        AppLog.Write(startupIndicatorShown is { } after
            ? $"startup indicator shown_after_ms={(long)after.TotalMilliseconds} hidden_after_ms={sinceShown}{(reason == "settled" ? "" : " reason=" + reason)}"
            : $"startup indicator not_shown reason={reason}");
        if (startupTaskbar is not { } taskbar) { AppLog.Write("startup taskbar outcome=not_shown"); return; }
        ClearStartupTaskbar();
        AppLog.Write(taskbar.Failure is { } failure ? $"startup taskbar outcome=failed {failure} updates={taskbar.Updates}"
            : taskbar.Updates == 0 ? "startup taskbar outcome=hidden" : $"startup taskbar outcome=shown updates={taskbar.Updates}");
    }
}
