using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using MessageLink.App.Services;

namespace MessageLink.App;

// One running app per user. A second launch (taskbar jump list, Start, a shortcut) hands its activation to the
// running instance, so the same saved Google session never gets a second connection.
public static class Program
{
    [STAThread]
    private static int Main()
    {
#if MERGED_DEVELOPMENT_BUILD
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MESSAGELINK_DATA_ROOT")))
            Environment.SetEnvironmentVariable("MESSAGELINK_DATA_ROOT", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MessageLink-MergedDev"));
#endif
        // A tool asking this copy's own server to quit (tools\Stop-MessageLink.ps1, through a Store package's alias): before anything takes a key or a lock or
        // writes a log, since it is never the start of a run and leaves an open window alone.
        if (Environment.GetCommandLineArgs() is [_, MessageLink.Presentation.Services.LaunchCommand.QuitServerArgument]) return QuitOwnServer();
        // The welcome's sample conversations: a new temporary data folder of its own, named before anything reads a path (SampleMode).
        if (SampleMode.Requested(Environment.GetCommandLineArgs())) SampleMode.Begin();
#if DEBUG
        // The composition fixture's inventory runs only in a scratch root (App.CompositionInventory.cs): refused here, before the instance key could reach the
        // real copy. After SampleMode.Begin, which must be the first to read the data root.
        if (App.CompositionInventoryRefused()) return 3;
#endif
        WinRT.ComWrappersSupport.InitializeComWrappers();
        // Dedicated page-authorized sign-in: no normal app activation, host lease, inbox or Settings.
        if (Environment.GetCommandLineArgs() is [_, var authentication] && authentication.StartsWith("--server-auth=", StringComparison.Ordinal))
        {
            var id = authentication[14..];
            if (!MessageLink.Core.Messaging.AccountNamespace.ValidKey(id)) return 1;
            Application.Start(parameters =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new ServerAuthenticationApp(id);
            });
            return Environment.ExitCode;
        }
        // The layout file seals the ids of conversations open in their own windows with this, for every run below, probes included (ShellLayoutStore).
        ShellLayoutStore.Protector = new MessageLink.WindowsPlatform.WindowsStateProtector();
#if DEBUG
        // A probe started without a data folder of its own would otherwise open the real one, and its first log line
        // replaces the running app's app.log. An explicitly chosen folder still wins; the one chosen here is written
        // beside the probe, for whoever needs to read what it logged.
        var probes = ProbeArguments;
        if (Environment.GetCommandLineArgs().Any(probes.Contains) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MESSAGELINK_DATA_ROOT")))
        {
            var scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messagelink-probe-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("MESSAGELINK_DATA_ROOT", scratch);
            try { File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "probe-data-root.txt"), scratch + Environment.NewLine); } catch (Exception) { }
        }
        // The shell probe constructs the real shell, so refuse any existing data before App/preferences/DI run.
        if (ShellNavigationProbe.Enabled)
        {
            var scratch = Path.GetFullPath(Environment.GetEnvironmentVariable("MESSAGELINK_DATA_ROOT")!);
            var real = Path.GetFullPath(AppPaths.DefaultRoot);
            if (scratch.Equals(real, StringComparison.OrdinalIgnoreCase) || scratch.StartsWith(real + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The shell navigation probe requires a fresh empty scratch data root.");
            if (Directory.Exists(scratch) && Directory.EnumerateFileSystemEntries(scratch).Any())
                throw new InvalidOperationException("The shell navigation probe requires a fresh empty scratch data root.");
        }
        if (Environment.GetCommandLineArgs().Contains("--window-activation-probe"))
        {
            Application.Start(parameters =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new WindowActivationProbe();
            });
            return Environment.ExitCode;
        }
        if (Environment.GetCommandLineArgs().Contains("--merged-layout-probe"))
        {
            Application.Start(parameters =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new MergedLayoutProbe();
            });
            return Environment.ExitCode;
        }
        if (Environment.GetCommandLineArgs().Contains("--history-layout-probe"))
        {
            Application.Start(parameters =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new HistoryLayoutProbe();
            });
            return Environment.ExitCode;
        }
        if (Environment.GetCommandLineArgs().Contains("--message-layout-probe"))
        {
            Application.Start(parameters =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new MessageLayoutProbe();
            });
            return Environment.ExitCode;
        }
        // Synthetic graphics-only harness: intentionally before AppInstance, profiles, DI and provider startup.
        if (Environment.GetCommandLineArgs().Contains("--photo-transition-probe"))
        {
            Application.Start(parameters =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new PhotoTransitionProbe();
            });
            return 0;
        }
#endif
        // Neither read may end the launch. Started without a logon session of its own (another account's credentials), the
        // activation read throws 0x80070520, which unhandled closes the app before any window or log line: a crash at
        // launch with nothing more to go on. Without them this is a plain launch, and the data
        // lock below still keeps a second copy off the same data. What such a launch gives up, since the activation and the
        // key are the only routes to a running copy: its --quit or second launch reaches nothing, later
        // launches cannot reach it either (they stop at the data lock's dialog), and a startup task's launch opens the window.
        try { Activation = AppInstance.GetCurrent().GetActivatedEventArgs(); }
        catch (Exception failure) { ActivationFailure = $"activation hresult=0x{failure.HResult:X8}"; }
        // An isolated development copy (MESSAGELINK_DATA_ROOT) has its own key and lock, so it runs beside the installed app.
        // A copy running under the earlier key and lock names is not reached by this key, so an update stops it first.
        AppInstance? primary = null;
        try { primary = AppInstance.FindOrRegisterForKey(MessageLink.App.Services.AppPaths.InstanceKey); }
        catch (Exception failure) { ActivationFailure = (ActivationFailure is null ? "" : ActivationFailure + " ") + $"instance_key hresult=0x{failure.HResult:X8}"; }
        Launch = MessageLink.Presentation.Services.LaunchPlan.For(Environment.GetCommandLineArgs()[1..], ProgramFileName,
            startupTask: Activation?.Kind == ExtendedActivationKind.StartupTask,
            notification: Activation is { Kind: ExtendedActivationKind.AppNotification, Data: Microsoft.Windows.AppNotifications.AppNotificationActivatedEventArgs });
        // A tool asking the running Message Link to quit (tools\Stop-MessageLink.ps1), or the jump list's Quit. With none running
        // this launch took the key itself, so it gives it back and ends: it is never the start of a run.
        if (Launch is MessageLink.Presentation.Services.LaunchPlan.Quit or MessageLink.Presentation.Services.LaunchPlan.QuitFromMenu)
        {
            if (primary is { IsCurrent: false }) Redirect(primary, Activation);
            else try { AppInstance.GetCurrent().UnregisterKey(); } catch (Exception) { }
            return 0;
        }
        if (primary is { IsCurrent: false }) { Redirect(primary, Activation); return 0; }
        // A copy started from another folder (an installed copy and a development build) may not share the instance
        // key. This per-user lock keeps two copies from using the same saved session and local data at once.
        var dataLock = new Mutex(false, MessageLink.App.Services.AppPaths.AppDataLockName);
        bool owned;
        try { owned = dataLock.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; }
        // This PC's own server holds the lock while it applies a reset or a restore (MessageLinkServer.exe, PcServerRestore): waited for, not refused.
        if (!owned && MessageLink.Server.Backup.PcServerRestore.Pending(AppPaths.DataRoot))
        {
            try { owned = dataLock.WaitOne(TimeSpan.FromSeconds(60)); }
            catch (AbandonedMutexException) { owned = true; }
        }
        if (!owned)
        {
            _ = MessageBoxW(IntPtr.Zero, "Message Link is already running from another folder. Close that copy, then open this one again.", "Message Link", 0x40);
            return 0;
        }
        // Taken before anything can start a helper, off this thread: what was already running when this launch began.
        DateTime started;
        using (var self = Process.GetCurrentProcess()) started = self.StartTime;
        Leftovers = Task.Run(() =>
        {
            var found = InstallHelpers.Running(AppContext.BaseDirectory, InstallHelpers.Names, started, out var unreadable);
            return (Counts: InstallHelpers.Names.Select((_, index) => found.Count(helper => helper.Before && helper.Name == index)).ToArray(), Unreadable: unreadable);
        });
        // Before anything reads a path, and only here, holding the data lock: the run's data folder is fixed (AppPaths.Settle).
        // App logs which one once its log has the user's diagnostics choice.
        AppPaths.Settle();
        // What earlier samples left in the temporary folder: never one still running, nor this run's own (SampleMode). App logs the count.
        SampleMode.SweepLeftovers();
        // Every helper this run starts is told the folder rather than working it out (HelperConnection.DataRoot).
        MessageLink.App.Services.Helpers.HelperConnection.DataRoot = AppPaths.DataRoot;
        // A reset or a restore chosen on this PC's own server's page, applied with the data lock held and before anything opens the folder (PcServerRestore).
        if (!NoServer && !ApplyServerRestore()) return 0;
        // Which server this run is a client of is settled here, with the folder settled and before anything can start a helper or a server (ProtocolMode):
        // this PC's own Message Link Server unless the settings name one on the network, or none at all for invented conversations (the welcome's sample, the
        // development previews and probes). A first launch marks the root as running its own server, which is what lets MessageLinkServer.exe open the real data
        // (src/MessageLink.Server.Windows/Program.cs, MoveMarker.ServerMayOpen). The server it would use may be the one saved from Settings.
        if (ProtocolMode.Settle(AppPaths.DataRoot, NoServer, () => RemoteServer.CurrentSettings(new MessageLink.WindowsPlatform.WindowsStateProtector()).ServerId) is { Refused: true } refusal)
        {
            // Nothing is written here, not even the log: a refused run leaves the data folder exactly as it found it (the
            // first log write of a run rotates the real app.log). The dialog is the record.
            _ = MessageBoxW(IntPtr.Zero, refusal.RefusalText, "Message Link", 0x40);
            return 0;
        }
        // What the Share sheet handed over, read now so the sheet can close before the window opens (ShareSheet): after the data folder is settled,
        // since copies go under it, and read the same as a share reaching a running copy (App.Redirected).
        if (Activation is { Kind: ExtendedActivationKind.ShareTarget, Data: Windows.ApplicationModel.Activation.IShareTargetActivatedEventArgs sheet })
        {
            (var shared, ShareSheetLine) = ShareSheet.Read(sheet.ShareOperation, AppPaths.DataRoot);
            Launch = MessageLink.Presentation.Services.LaunchPlan.For(Environment.GetCommandLineArgs()[1..], ProgramFileName, shareSheet: shared);
        }
        PreviousExit = RunMarker.Begin(RunMarkerPath);
        Application.Start(parameters =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
        // Nothing waits for the background drains once Main returns, so the last lines of the run are written here.
        App.FlushLogs();
        // Not while Windows is ending the session: the launch that arrived as this instance closed is dropped rather
        // than started into a sign-out or a restart, or into an install that closed Message Link to replace it.
        if (RelaunchArguments is { } arguments && !SessionEnded) StartAgain(arguments, dataLock, started);
        // The sample's folder goes with its run. Its stores were closed with the services; the pooled database handles are let go here,
        // and anything still open is left for the next launch's sweep.
        if (SampleMode.Active)
        {
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch (Exception) { }
            SampleMode.End();
        }
        GC.KeepAlive(dataLock);
        return 0;
    }

    // Invented conversations only, with no server (ProtocolMode, HostingMode.Sample): the welcome's sample, and in development builds the previews and the
    // native probes, whose services are synthetic.
    internal static bool NoServer => SampleMode.Active || SampleConversations.Enabled || ProbeRun;
#if DEBUG
    private static readonly string[] ProbeArguments = ["--window-activation-probe", "--merged-layout-probe", "--history-layout-probe", "--message-layout-probe",
        "--photo-transition-probe", "--crash-probe", "--shell-navigation-probe"];
    private static bool ProbeRun => Environment.GetCommandLineArgs().Any(ProbeArguments.Contains);
#else
    private static bool ProbeRun => false;
#endif

    // MessageLinkServer.exe --quit from beside this program, started from here so it has this launch's identity and environment, and its answer passed on: 0 it
    // ended, 1 none answers, 2 it is still running (the tool asks again). The server's own wait is bounded (ServerStopBounds.WorstCase), so this one is too. No
    // server program here, or one that would not start, is 1: none can answer.
    private static int QuitOwnServer()
    {
        if (LocalServer.Locate(AppContext.BaseDirectory, LocalServer.OverridePath()) is not { } executable) return 1;
        try
        {
            using var quit = Process.Start(new ProcessStartInfo(executable, "--quit") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)! });
            if (quit is null) return 1;
            quit.WaitForExit();
            return quit.ExitCode;
        }
        catch (Exception) { return 1; }
    }

    // Only on a root that runs its own server, and only with no server running: one that is ends for the restore itself, which brings this window round again
    // (LocalLink.RelaunchForRestore). False: a reset or a restore's moves stopped part way, and nothing may open the folder until a later launch finishes them.
    private static bool ApplyServerRestore()
    {
        var root = AppPaths.DataRoot;
        if (!MessageLink.Server.Backup.PcServerRestore.Pending(root) || !MoveMarker.ServerMayOpen(root)) return true;
        var lines = new List<string>();
        // The window never takes the server's lease (ServerHostChecks). A server running now started before this window took the data lock, and left the plan for a
        // start with nothing open; one that starts from here on finds the plan with this lock held and waits for it to clear before it opens anything.
        if (LocalLink.ServerMutexHeld())
        {
            lines.Add("server restore waits reason=server_running");
            ServerRestoreLines = lines;
            return true;
        }
        var start = MessageLink.Server.Backup.PcServerRestore.Apply(root, new MessageLink.WindowsPlatform.WindowsStateProtector(), lines.Add);
        ServerRestoreLines = lines;
        if (start is not MessageLink.Server.Backup.RestoreStart.Refused refused) return true;
        _ = MessageBoxW(IntPtr.Zero, refused.Reason == MessageLink.Server.Backup.RestoreRefusal.BackupUnreachable
            ? "Message Link couldn't finish restoring its server: it needs the backup it was restoring, and can't open it. Reconnect the drive or network share that holds your backups, then open Message Link again."
            : "Message Link couldn't finish resetting or restoring its server. Restart your PC, then open Message Link again.", "Message Link", 0x40);
        return false;
    }

    // What ApplyServerRestore did, for App to log once it can (Main writes nothing before the log has the user's diagnostics choice).
    internal static IReadOnlyList<string> ServerRestoreLines { get; private set; } = [];
    // How reading a Share sheet's share went, for App to log the same way.
    internal static string? ShareSheetLine { get; private set; }

    // How Windows started this process, read once by Main; null when it could not be read, which App treats as a plain launch.
    internal static AppActivationArguments? Activation { get; private set; }
    // What that start asks for (LaunchPlan), the same list of cases a redirected start is read by (App.Redirected).
    internal static MessageLink.Presentation.Services.LaunchPlan Launch { get; private set; } = new MessageLink.Presentation.Services.LaunchPlan.Open(null);
    // A start's own program path is never a shared file (ShareRequest.Parse).
    internal static string ProgramFileName => Path.GetFileName(Environment.ProcessPath) ?? "MessageLink.exe";
    // What could not be read at launch, for App to log once it can (Main writes nothing before the data folder is settled).
    internal static string? ActivationFailure { get; private set; }

    // What the helpers of this install folder looked like as this launch began (App logs it once it can).
    internal static Task<(int[] Counts, int Unreadable)>? Leftovers { get; private set; }

    // How the last run ended, from the marker it left (RunMarker): clean, unclean, session_unfinished or unknown.
    internal static string PreviousExit { get; private set; } = "unknown";
    internal static string RunMarkerPath => AppPaths.Combine("run.marker");
    internal static void EndRun() => RunMarker.End(RunMarkerPath);

    // A launch that reached this instance while it was closing (App.Redirected). Started again once this one has
    // finished, rather than dropped, which would leave the user's click doing nothing at all.
    internal static volatile string? RelaunchArguments;
    // What starts it, when not this program: after a Store update's install, the package's alias, which starts the version now
    // registered rather than the one this process ran from (App.StoreUpdates.cs).
    internal static volatile string? RelaunchExecutable;
    // Set by App when Windows ends the session; RelaunchArguments is then ignored.
    internal static volatile bool SessionEnded;

    // Once this instance has let go of its key and the data lock. It started no helper (a client of the server, or invented conversations), so nothing of its
    // own is left to wait for. The new window may open behind others, as this process no longer has the user's click.
    private static void StartAgain(string arguments, Mutex dataLock, DateTime _)
    {
        var clock = Stopwatch.StartNew();
        try { AppInstance.GetCurrent().UnregisterKey(); } catch (Exception) { }
        try { dataLock.ReleaseMutex(); } catch (Exception) { }
        try
        {
            // Leaving the sample, the next run gets the environment the sample was started with, not its temporary folder (SampleMode).
            var start = new ProcessStartInfo(RelaunchExecutable ?? Environment.ProcessPath!, arguments) { UseShellExecute = false };
            SampleMode.PrepareNext(start.Environment);
            using var next = Process.Start(start);
            if (next is not null) AllowSetForegroundWindow((uint)next.Id);
            AppLog.Write($"launch relaunch after_shutdown ms={clock.ElapsedMilliseconds}");
        }
        catch (Exception failure) { AppLog.Write($"launch relaunch failed error={failure.GetType().Name}"); }
        AppLog.Flush();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    private static void Redirect(AppInstance primary, AppActivationArguments? activation)
    {
        // This process received the user's launch, so it may let the running window take the foreground.
        AllowSetForegroundWindow(primary.ProcessId);
        // Nothing to hand on: the running copy keeps its window as it is rather than this launch failing.
        if (activation is null) return;
        var done = new ManualResetEventSlim();
        _ = Task.Run(async () =>
        {
            try { await primary.RedirectActivationToAsync(activation); }
            catch (Exception) { }
            finally { done.Set(); }
        });
        // The running copy reads a Share sheet's share through this process, so this one stays until it has (ShareSheet).
        done.Wait(activation.Kind == ExtendedActivationKind.ShareTarget ? ShareSheet.ReadLimit + TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(10));
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
