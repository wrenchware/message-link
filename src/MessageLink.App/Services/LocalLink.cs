using System.Diagnostics;
using System.Globalization;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>What starting <c>MessageLinkServer.exe</c> came to: it was started, or it could not be (<paramref name="Error"/> is one word, never a path or a message).</summary>
/// <param name="Exited">Completes with the exit code if the process ends; null when nothing was started or the caller cannot watch it.</param>
/// <param name="Breakaway">Whether the server was started outside the job this process is in (<see cref="ServerProcess"/>); null when the start did not say.</param>
/// <param name="Kill">Ends the process this start made, and only it; true when it is ended or already gone. Null when the caller cannot.</param>
internal sealed record ServerLaunch(bool Started, string? Error = null, Task<int>? Exited = null, bool? Breakaway = null, Func<bool>? Kill = null);

/// <summary>Where the server is and how it is started.</summary>
internal static class LocalServer
{
    public const string FileName = "MessageLinkServer.exe";
    /// <summary>Development only: the server to start in place of the one beside the application.</summary>
    public const string OverrideVariable = "MESSAGELINK_SERVER_EXE";

    /// <summary>
    /// The server to start: the one beside the application, or <paramref name="overridePath"/> when one is given. An override must be a file named
    /// <see cref="FileName"/> that exists, and when it is not, nothing is started: falling back to the installed server would run a different build from the
    /// one a developer asked for, and a variable that names any program would start it with the user's data root in its environment.
    /// </summary>
    public static string? Locate(string baseDirectory, string? overridePath, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            string full;
            try { full = Path.GetFullPath(overridePath); }
            catch (Exception) { return null; }
            return string.Equals(Path.GetFileName(full), FileName, StringComparison.OrdinalIgnoreCase) && exists(full) ? full : null;
        }
        var beside = Path.Combine(baseDirectory, FileName);
        return exists(beside) ? beside : null;
    }

    /// <summary>
    /// The development override, read in a Debug build only: a Release build always starts the server beside the application, because a variable in the
    /// environment must not be able to name a different program to start with the user's data root in its environment.
    /// </summary>
    public static string? OverridePath()
    {
#if DEBUG
        return Environment.GetEnvironmentVariable(OverrideVariable);
#else
        return null;
#endif
    }

    /// <summary>
    /// <c>MessageLinkServer.exe --owner &lt;pid&gt; --restore</c>, with no window and the environment of this process (so MESSAGELINK_DATA_ROOT, and with it the pipe's
    /// name, are the application's own). <c>--restore</c> is what makes this server host: it reconnects the saved accounts and keeps Google's sign-in renewed, which
    /// the window does not do itself with <c>local</c> (<c>MainWindow.ConnectAndLoadAsync</c>). It is never put in the application's helper job: the server has to
    /// outlive an application that crashes, for its own grace period (who stops it), and is started outside any job this process is in
    /// (<see cref="ServerProcess"/>). With no owner (<paramref name="ownerPid"/> null: a root that runs its own server) it is
    /// <c>MessageLinkServer.exe --background</c>: nobody's to stop but the tray's "Quit Message Link and server" or the server's own icon, so the window's Close
    /// leaves it running.
    /// </summary>
    public static ProcessStartInfo StartInfo(string executable, int? ownerPid)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable) ?? "" };
        if (ownerPid is { } owner)
        {
            info.ArgumentList.Add("--owner");
            info.ArgumentList.Add(owner.ToString(CultureInfo.InvariantCulture));
            info.ArgumentList.Add("--restore");
        }
        else info.ArgumentList.Add(BackgroundArgument);
        return info;
    }

    /// <summary>The headless start's one argument: the window's own for a root that runs its own server, and mlink's.</summary>
    public const string BackgroundArgument = "--background";

    public static ServerLaunch Start(string executable, int? ownerPid, Func<ProcessStartInfo, Process?>? starter = null)
    {
#if DEBUG
        // A development server is in a folder of its own, with no app beside it: its icon's Open Message Link starts this one (ServerTray.AppExecutable reads it in a
        // Debug build only).
        if (Environment.ProcessPath is { } app) Environment.SetEnvironmentVariable("MESSAGELINK_APP_EXE", app);
#endif
        try
        {
            var info = StartInfo(executable, ownerPid);
            // Unpackaged starts break away so a shell or installer job closing does not kill the server; packaged starts stay in
            // Windows' package job so MSIX uninstall tears the server down with the app. A test gives its own starter.
            if (starter is null)
            {
                var started = ServerProcess.Spawn(executable, [.. info.ArgumentList], info.WorkingDirectory, allowBreakaway: !AppPaths.IsPackaged);
                return new(true, null, started.Exited, started.Breakaway, started.Terminate);
            }
            var process = starter(info);
            if (process is null) return new(false, $"no_process");
            return new(true, null, WatchAsync(process));
        }
        catch (Exception failure)
        {
            return new(false, failure.GetType().Name);
        }
    }

    private static async Task<int> WatchAsync(Process process)
    {
        using (process)
        {
            try
            {
                await process.WaitForExitAsync().ConfigureAwait(false);
                return process.ExitCode;
            }
            catch (Exception) { return -1; }
        }
    }
}

/// <summary>
/// The window's connection to <c>MessageLinkServer.exe</c> when <c>MESSAGELINK_PROTOCOL=local</c>: the client, the cache of the server's state, and the
/// attach-or-start that gets them a server. The window never waits for it to draw (it paints from this PC's own copies, and the ports answer conservatively
/// until the first state, <see cref="ServerStateCache"/>); a launch that has to decide from the ports waits for <see cref="Ready"/>, bounded.
/// </summary>
internal sealed class LocalLink : IDisposable
{
    private readonly Action<string> log;
    // Null for a server on the network (remote), which this window never starts.
    private readonly Func<ServerLaunch>? startServer;
    private readonly Func<TimeSpan> sinceLaunch;
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource connectedOnce = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private int begun, connectedLogged, ownsServer, failed;
    private Task<int>? serverExit;
    private readonly object readyGate = new();
    private LinkFailure? failureReason;
    // How often a started server is looked at for a version refusal, which the client reports as a flag and not as an event, and how
    // often a restarted one is hurried until the client reaches it. Settable for the checks: a server the check closes as soon as the
    // client reached it can leave the restart's 50 hurries to run out, 2.5 s each time (two restarts, 6 s).
    public TimeSpan RefusalPoll { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <param name="startServer">Starts the server when nothing answers; null when the server is on the network (<see cref="RemoteServer"/>) and is never started from here.</param>
    /// <param name="reconnect">The client's pauses between attempts when the server is not there (first, longest); the client's own when left out. For the harness.</param>
    public LocalLink(Func<CancellationToken, Task<IFrameChannel>> connector, string appVersion, Action<string> log, Func<ServerLaunch>? startServer, Func<TimeSpan> sinceLaunch,
        (TimeSpan First, TimeSpan Longest)? reconnect = null)
    {
        this.log = log; this.startServer = startServer; this.sinceLaunch = sinceLaunch;
        State = new ServerStateCache();
        Calls = new ProtocolCallStats("protocol calls", log);
        var first = reconnect?.First ?? TimeSpan.FromMilliseconds(250);
        var longest = reconnect?.Longest ?? TimeSpan.FromSeconds(10);
        // A server on this PC of another version is refused rather than reached: the application and that server are one build, and an older one left
        // running is replaced by the installer, not talked to. A server on the network is updated on its own, so only the protocol decides there: requiring
        // its app version would cut an app off a server one build apart that speaks the same protocol.
        Client = new ProtocolClient(connector, appVersion, stats: Calls, log: log, cache: State)
        {
            RequiredServerApp = startServer is null ? null : appVersion, ReconnectDelay = first, MaxReconnectDelay = longest,
            // A server on this PC that this window starts is tried again every tenth of a second while it comes up (Hurry, below): a try is a pipe open, nothing more.
            CallRetryInterval = startServer is null ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(100),
        };
        State.StateChanged += (_, _) => { if (State.HasState) ready.TrySetResult(); };
        Client.Reconnected += (_, _) => Connected();
    }

    /// <summary>The connection, which connects when used and again after a loss; a call made while it is down fails, and is never queued.</summary>
    public ProtocolClient Client { get; }
    /// <summary>The server's state as this client holds it. Everything the ports answer without a call comes from here.</summary>
    public ServerStateCache State { get; }
    public ProtocolCallStats Calls { get; }

    /// <summary>
    /// Completes when the first state has arrived, or when none will for now: the server was refused for its version, could not be started, ended before
    /// anyone connected, or would not give its feed. It never faults, and it does not complete on a timer; whoever waits bounds the wait.
    /// </summary>
    public Task Ready => ready.Task;

    /// <summary>
    /// Why <see cref="Ready"/> completed without a state (<see cref="LinkFailure"/>), or null while it has not or
    /// when it completed with one. A launch that decides from the ports reads it to stop waiting at once rather than for its bound.
    /// </summary>
    public LinkFailure? Failure { get { lock (readyGate) return failureReason; } }

    /// <summary>This window started the server that is running (it did not find one), so its Quit is the one that asks it to stop; false once that server has ended.</summary>
    public bool OwnsServer => Volatile.Read(ref ownsServer) == 1;

    /// <summary>Completes with the exit code of the server this window started; null when it started none or cannot watch it.</summary>
    public Task<int>? ServerExit => Volatile.Read(ref serverExit);

    /// <summary>
    /// The pipe's name and token for this user and data root, the way the server names them, and a link over them. Nothing is connected until <see cref="Begin"/>.
    /// </summary>
    /// <param name="headless">This root runs its own server: one is started without an owner, and outlives the window.</param>
    /// <param name="relaunchForRestore">The window's close and launch again, for a reset or a restore its own server ended for (<see cref="RelaunchForRestore"/>).</param>
    public static LocalLink Create(IStateProtector protector, string appVersion, Action<string> log, Func<TimeSpan> sinceLaunch, bool headless = false,
        Action? relaunchForRestore = null, Func<bool>? packageClosing = null)
    {
        var pipe = PipeEndpoint.PipeNameForCurrentUser(AppPaths.InstanceSuffix);
        var token = new ClientToken(AppPaths.Combine("Server"), protector);
        // A pipe nobody listens on is reported after a quarter of a second, not the connector's second: a launch with no server asks twice.
        var connector = PipeEndpoint.Connector(pipe, token, log, TimeSpan.FromMilliseconds(250));
        return new LocalLink(connector, appVersion, log, () => StartServer(AppContext.BaseDirectory, headless ? null : Environment.ProcessId), sinceLaunch)
        {
            Headless = headless, ServerRunning = ServerMutexHeld,
            RestoreWaiting = headless ? () => MessageLink.Server.Backup.PcServerRestore.Pending(AppPaths.DataRoot) : null,
            RelaunchForRestore = relaunchForRestore,
            PackageClosing = packageClosing,
        };
    }

    private static ServerLaunch StartServer(string baseDirectory, int? owner)
    {
        var executable = LocalServer.Locate(baseDirectory, LocalServer.OverridePath());
        return executable is null ? new(false, $"missing") : LocalServer.Start(executable, owner);
    }

    // Held by a MessageLinkServer.exe for this data root for its whole run (AppPaths.ServerLockName).
    internal static bool ServerMutexHeld()
    {
        try
        {
            if (!Mutex.TryOpenExisting(AppPaths.ServerLockName, out var held)) return false;
            held.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>The server this window starts has no owner: it is the PC's own, so this window never owns it and its Quit leaves it running.</summary>
    public bool Headless { get; init; }

    /// <summary>
    /// Whether a server is running for this data root now. A headless start that ends refused (exit 3) while one is lost a race with another start (mlink's, or an earlier install's sign-in Run value)
    /// made at the same moment: the client goes on to reach that one rather than giving up.
    /// </summary>
    public Func<bool>? ServerRunning { get; init; }

    /// <summary>
    /// Tries the server; if nothing answers, starts one and lets the client's own reconnecting find it. Once, in the background. Logs
    /// <c>server start ms= outcome=started|attached|failed|refused</c> (with <c>breakaway=yes|no</c> when it started one) and <c>protocol connected ms= since_launch=</c>, <c>ms</c> being the time since this link was made.
    /// </summary>
    public void Begin()
    {
        if (Interlocked.Exchange(ref begun, 1) != 0) return;
        _ = Task.Run(AttachOrStartAsync);
    }

    private async Task AttachOrStartAsync()
    {
        try
        {
            var attached = false;
            try { await Client.ConnectAsync(stop.Token).ConfigureAwait(false); attached = true; }
            catch (Exception) { /* nothing answered, or the server was refused for its version, which the client has logged */ }
            if (Client.Refused)
            {
                Fail(LinkFailure.Refused, $"server start ms={clock.ElapsedMilliseconds} outcome=refused reason=version");
                return;
            }
            if (attached)
            {
                log($"server start ms={clock.ElapsedMilliseconds} outcome=attached");
                Connected();
                return;
            }
            if (stop.IsCancellationRequested) return;
            if (startServer is null)
            {
                // A server on the network is not this window's to start. The client keeps trying with growing pauses and a later connection feeds the
                // state as it would have; a launch that waits for the first state stops waiting now rather than at its bound.
                Fail(LinkFailure.Unreachable, $"server start ms={clock.ElapsedMilliseconds} outcome=unreachable remote=yes");
                return;
            }
            // If WM_QUERYENDSESSION arrived before the first start, wait until it is either cancelled (resume) or ended (stop).
            while (await WaitWhileHeldAsync().ConfigureAwait(false)) { }
            if (stop.IsCancellationRequested) return;
            var (launch, blockedReason) = TryStartServer();
            if (launch is null)
            {
                if (blockedReason == "package_closing") Fail(LinkFailure.NotStarted, $"server start ms={clock.ElapsedMilliseconds} outcome=held reason=package_closing");
                else if (blockedReason is not null) log($"server start ms={clock.ElapsedMilliseconds} outcome=held reason={blockedReason}");
                return;
            }
            log($"server start ms={clock.ElapsedMilliseconds} outcome={(launch.Started ? "started" : "failed")}" + (launch.Error is null ? "" : $" reason={launch.Error}")
                + (launch.Breakaway is { } breakaway ? $" breakaway={(breakaway ? "yes" : "no")}" : ""));
            if (!launch.Started)
            {
                Fail(LinkFailure.NotStarted);
                return;
            }
            // This window started it, so this window's Quit is the one that stops it; once it has ended there is nothing left to stop. A headless one is nobody's.
            if (!Headless)
            {
                Volatile.Write(ref ownsServer, 1);
                Volatile.Write(ref serverExit, launch.Exited);
                launch.Exited?.ContinueWith(_ => Volatile.Write(ref ownsServer, 0), TaskScheduler.Default);
            }
            // The client keeps trying with growing pauses, and a state completes Ready. Two outcomes would leave the wait with nothing to wait for, and each
            // completes it at once with a failure instead (no other server is started): the server ended before anyone reached it (it refused to start, which
            // its own log says why), or it answered and was refused for its version (a server left over from another build).
            var exitedOrNever = launch.Exited ?? new TaskCompletionSource<int>().Task;
            while (!stop.IsCancellationRequested && !connectedOnce.Task.IsCompleted && !ready.Task.IsCompleted)
            {
                if (Client.Refused)
                {
                    Fail(LinkFailure.Refused, $"server start ms={clock.ElapsedMilliseconds} outcome=refused reason=version");
                    return;
                }
                if (launch.Exited is { IsCompleted: true } exited)
                {
                    // Refused because another start of the same server got there first (mlink's, at the same moment): that one is reached instead.
                    if (Headless && exited.Result == 3 && ServerRunning?.Invoke() == true)
                    {
                        log($"server start ms={clock.ElapsedMilliseconds} outcome=attached reason=other_start");
                        launch = launch with { Exited = null };
                        exitedOrNever = new TaskCompletionSource<int>().Task;
                        continue;
                    }
                    if (!Client.IsConnected) Fail(LinkFailure.Exited, $"server exited before_connect code={exited.Result.ToString(CultureInfo.InvariantCulture)}");
                    return;
                }
                // The server it started is listening within a few hundred milliseconds: the client tries again now rather than at its doubling pause (where the
                // third try came a second after the server was up).
                Client.Hurry();
                await Task.WhenAny(connectedOnce.Task, exitedOrNever, Task.Delay(RefusalPoll, stop.Token)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception failure)
        {
            // Nothing here may take the application down: the window runs without a server, conservatively.
            Fail(LinkFailure.Error, $"server attach error type={failure.GetType().Name}");
        }
    }

    // Ready completes now, once, with the reason; the line (if any) is the one place this is said.
    private void Fail(LinkFailure reason, string? line = null)
    {
        if (Interlocked.Exchange(ref failed, 1) != 0) return;
        if (line is not null) log(line);
        // Already ready with a state: this is a late word about something that no longer holds anyone up.
        if (ready.Task.IsCompleted) return;
        lock (readyGate) failureReason = reason;
        ready.TrySetResult();
    }

    // The first connection, however it was made: the cache is fed before the window's own feed starts, so the account ports have their state.
    private void Connected()
    {
        if (Interlocked.Exchange(ref connectedLogged, 1) != 0) return;
        log($"protocol connected ms={clock.ElapsedMilliseconds} since_launch={(long)sinceLaunch().TotalMilliseconds}");
        connectedOnce.TrySetResult();
        _ = Task.Run(HoldStateAsync);
        if (startServer is not null && ServerRunning is not null) _ = Task.Run(WatchServerAsync);
    }

    /// <summary>How often the watch looks for a server that has gone (<see cref="WatchServerAsync"/>); the harness makes it short.</summary>
    public TimeSpan WatchEvery { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>The most starts the watch makes in <see cref="RestartWindow"/> (a crashed server is started again at most twice in 10 minutes).</summary>
    public const int MostRestarts = 2;
    public static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(10);
    private readonly Queue<long> restarts = new();
    private readonly object launchGate = new();
    private bool quitting, watchHeld, packageClosingLogged;
    private TaskCompletionSource? holdReleased;

    /// <summary>
    /// Whether this root's own server ended for a reset or a restore chosen on its page, which only a start with nothing open in the data folder applies
    /// (PcServerRestore): the window launches again (<see cref="RelaunchForRestore"/>) rather than starting the server under its own open files.
    /// </summary>
    public Func<bool>? RestoreWaiting { get; init; }
    public Action? RelaunchForRestore { get; init; }
    /// <summary>True while Windows is deploying, servicing, or removing this package, so no server is spawned or relaunched.</summary>
    public Func<bool>? PackageClosing { get; init; }

    /// <summary>The window is quitting (and may be stopping the server itself): a server that goes from here on is not started again.</summary>
    public void Quitting()
    {
        TaskCompletionSource? waiting;
        lock (launchGate)
        {
            quitting = true;
            waiting = holdReleased;
            holdReleased = null;
        }
        waiting?.TrySetResult();
    }

    /// <summary>Pauses or resumes the restart watch (WM_QUERYENDSESSION / cancelled session end), so a server closed ahead of this window is not started again.</summary>
    public void HoldWatch(bool held)
    {
        TaskCompletionSource? waiting = null;
        lock (launchGate)
        {
            watchHeld = held;
            if (!held)
            {
                waiting = holdReleased;
                holdReleased = null;
            }
        }
        waiting?.TrySetResult();
    }

    private async Task<bool> WaitWhileHeldAsync()
    {
        Task waiting;
        lock (launchGate)
        {
            if (stop.IsCancellationRequested || quitting || !watchHeld) return false;
            holdReleased ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting = holdReleased.Task;
        }
        await waiting.WaitAsync(stop.Token).ConfigureAwait(false);
        return true;
    }

    private bool IsQuitting() { lock (launchGate) return quitting; }

    private bool IsWatchHeld()
    {
        lock (launchGate)
        {
            if (quitting || watchHeld) return true;
        }
        if (PackageClosing?.Invoke() == true)
        {
            if (!packageClosingLogged) { packageClosingLogged = true; log("server restart outcome=held reason=package_closing"); }
            return true;
        }
        packageClosingLogged = false;
        return false;
    }

    // Synchronized with HoldWatch/Quitting so a session-end query or package teardown cannot race a spawn.
    private (ServerLaunch? Launch, string? BlockedReason) TryStartServer()
    {
        lock (launchGate)
        {
            if (stop.IsCancellationRequested) return (null, null);
            if (quitting) return (null, "quitting");
            if (watchHeld) return (null, "session_end");
            if (PackageClosing?.Invoke() == true) return (null, "package_closing");
            return (startServer!(), null);
        }
    }

    private bool TryRelaunch(Action relaunch)
    {
        lock (launchGate)
        {
            if (stop.IsCancellationRequested || quitting || watchHeld || PackageClosing?.Invoke() == true) return false;
            log("server restart outcome=relaunch reason=restore_waiting");
            relaunch();
            return true;
        }
    }

    /// <summary>
    /// Starts the server again when it has gone while this window still wants it: not connected on two looks in a row and no process holding the server's lock for
    /// this data root (a crash, or a kill). At most <see cref="MostRestarts"/> in <see cref="RestartWindow"/>, then it stops trying and says so; a send whose answer
    /// was lost is outcome unknown and asked about once the connection is back (<see cref="MessageLink.Client.ReconcileWiring"/>), never sent again. A server stopped on purpose is
    /// stopped with the window (the tray's "Quit Message Link and server", an update), whose stop ends this watch first.
    /// </summary>
    private async Task WatchServerAsync()
    {
        var missed = 0;
        try
        {
            while (!stop.IsCancellationRequested && !IsQuitting())
            {
                await Task.Delay(WatchEvery, stop.Token).ConfigureAwait(false);
                if (IsQuitting()) return;
                if (IsWatchHeld() || Client.IsConnected || ServerRunning!()) { missed = 0; continue; }
                if (++missed < 2) continue;
                missed = 0;
                if (RestoreWaiting?.Invoke() == true && RelaunchForRestore is { } relaunch)
                {
                    if (TryRelaunch(relaunch)) return;
                    continue;
                }
                var now = clock.ElapsedMilliseconds;
                while (restarts.Count > 0 && now - restarts.Peek() > (long)RestartWindow.TotalMilliseconds) restarts.Dequeue();
                if (restarts.Count >= MostRestarts)
                {
                    log($"server restart outcome=held starts={restarts.Count} window_min={(int)RestartWindow.TotalMinutes}");
                    return;
                }
                var (launch, blockedReason) = TryStartServer();
                if (launch is null)
                {
                    if (blockedReason == "package_closing" && !packageClosingLogged) { packageClosingLogged = true; log("server restart outcome=held reason=package_closing"); }
                    continue;
                }
                restarts.Enqueue(now);
                log($"server restart outcome={(launch.Started ? "started" : "failed")}" + (launch.Error is null ? "" : $" reason={launch.Error}"));
                if (launch.Started && !Headless)
                {
                    Volatile.Write(ref ownsServer, 1);
                    Volatile.Write(ref serverExit, launch.Exited);
                    launch.Exited?.ContinueWith(_ => Volatile.Write(ref ownsServer, 0), TaskScheduler.Default);
                }
                // Reached as soon as it listens, not at the end of a pause that has doubled while it was gone.
                for (var hurried = 0; launch.Started && hurried < 50 && !Client.IsConnected && !stop.IsCancellationRequested; hurried++)
                {
                    Client.Hurry();
                    await Task.Delay(RefusalPoll, stop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception failure) { log($"server watch error type={failure.GetType().Name}"); }
    }

    private async Task HoldStateAsync()
    {
        try { await Client.HoldStateFeedAsync(stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception failure)
        {
            // The sync loop subscribes by itself; this only made the state arrive earlier. Nothing more is coming for a launch that waits for it.
            Fail(LinkFailure.Feed, $"protocol state feed not held type={failure.GetType().Name}");
        }
    }

    /// <summary>Stops trying, closes the connection (what is outstanding is outcome unknown, asked about next run) and writes the call measurements.</summary>
    public void Dispose()
    {
        stop.Cancel();
        Client.Dispose();
    }
}

/// <summary>
/// What the window's Quit does about the server with <c>MESSAGELINK_PROTOCOL=local</c>. The window's own sends come first: each one still
/// waiting for its answer is given the bound the in-process quit gives sends (<c>ShutdownBudget.Sends</c>), because the connection that carries the answer
/// is the one about to be let go. Then, only if this window started the server, the server is asked to stop (<c>host.shutdown</c>): busy (a send is on its
/// wire) is waited out and asked again within what is left of the same bound; refused is left alone. A window that merely attached just disconnects, and the
/// server goes on for its owner. A send that is cut off anyway is outcome unknown, asked about next run, and never sent again.
/// </summary>
internal static class LocalQuit
{
    /// <summary>The longest one <c>host.shutdown</c> call may take: the server answers before it stops, so a slow answer means it is not listening.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);

    /// <param name="sendsInFlight">How many of this window's sends are still waiting for their answer; read on the caller's thread.</param>
    /// <param name="host">The server's shutdown, or null when there is no connection to ask on.</param>
    /// <param name="ownsServer">This window started the server.</param>
    /// <param name="serverExit">Completes when the server this window started has ended; null when it cannot be watched.</param>
    /// <param name="sends">The bound for the window's sends and for the server's busy answers together.</param>
    /// <param name="exit">How long to wait, after the server said it is stopping, for it to be gone.</param>
    /// <returns>One word for what was done: <c>disconnected</c>, <c>stopping</c>, <c>busy</c>, <c>refused</c> or <c>unavailable</c>.</returns>
    public static async Task<string> RunAsync(Func<int> sendsInFlight, IServerShutdown? host, bool ownsServer, Task<int>? serverExit, TimeSpan sends, TimeSpan exit,
        TimeSpan poll, Action<string> log)
    {
        var clock = Stopwatch.StartNew();
        var before = sendsInFlight();
        while (sendsInFlight() > 0 && clock.Elapsed < sends) await Task.Delay(poll).ConfigureAwait(true);
        var after = sendsInFlight();
        log($"shutdown sends before={before} after={after} settled={after == 0} ms={clock.ElapsedMilliseconds}");
        if (!ownsServer || host is null)
        {
            log($"shutdown server action=disconnect owned={ownsServer}");
            return "disconnected";
        }
        var outcome = "unavailable";
        while (true)
        {
            try
            {
                using var limit = new CancellationTokenSource(RequestTimeout);
                outcome = (await host.RequestAsync(limit.Token).ConfigureAwait(true)).Outcome;
            }
            catch (Exception)
            {
                // The answer was lost, or never came: the stop may have begun with it. The server is looked at below, and if it is still there, it stays for its grace period.
                outcome = "unavailable";
            }
            if (outcome != ServerShutdownOutcomes.Busy || clock.Elapsed >= sends) break;
            await Task.Delay(poll).ConfigureAwait(true);
        }
        // Waited for only when it said it is stopping, or its answer may have been lost to the stop (a moment's look); busy and refused leave it running.
        var wait = outcome == ServerShutdownOutcomes.Stopping ? exit : outcome == "unavailable" ? TimeSpan.FromMilliseconds(500) : TimeSpan.Zero;
        var gone = serverExit is not null && await Task.WhenAny(serverExit, Task.Delay(wait)).ConfigureAwait(true) == serverExit;
        log($"shutdown server action=stop outcome={outcome} exited={gone} ms={clock.ElapsedMilliseconds}");
        return outcome;
    }
}

/// <summary>Why a window's link to its own server came to nothing (<see cref="LocalLink.Failure"/>): the server was another version, a server elsewhere could not
/// be reached, it was not started, it ended before connecting, attaching to it failed, or its event feed did.</summary>
internal enum LinkFailure { Refused, Unreachable, NotStarted, Exited, Error, Feed }

internal static class LinkFailures
{
    /// <summary>The word the launch's log line names it by.</summary>
    public static string Word(this LinkFailure failure) => failure switch
    {
        LinkFailure.Refused => "refused",
        LinkFailure.Unreachable => "unreachable",
        LinkFailure.NotStarted => "not_started",
        LinkFailure.Exited => "exited",
        LinkFailure.Error => "error",
        LinkFailure.Feed => "feed",
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };
}
