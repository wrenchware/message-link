using System.Collections.Concurrent;
using MessageLink.Presentation.Services;

// Microsoft Store updates installed by the app: when the Store is asked, what a quiet moment is, and that the install
// is handed over only then, against a fake store with the timers in milliseconds. The StoreContext calls and the quit
// itself are WinUI and the Store's, held here by their source; a real update needs a Store-installed copy.
internal static class StoreUpdateChecks
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(10);
    private static readonly StoreUpdateTiming Fast = new(
        FirstCheck: TimeSpan.FromMilliseconds(5), Interval: TimeSpan.FromMilliseconds(60), AfterFailure: TimeSpan.FromMilliseconds(150),
        QuietPoll: TimeSpan.FromMilliseconds(10), HiddenLongEnough: TimeSpan.FromMinutes(10));

    private static LeaveFacts Idle(TimeSpan? hiddenFor = null) => LeaveFacts.Quiet(hiddenFor ?? Long);

    public static async Task RunAsync()
    {
        Policy();
        await NothingToInstallAsync();
        await FailuresWaitAsync();
        await OneAttemptAsync();
        await QuietMomentAsync();
        await RefusedInstallAsync();
        await PersonAsync();
        await RefusedPersonAsync();
        Source();
    }

    private static void Policy()
    {
        var hidden = TimeSpan.FromMinutes(10);
        Check(StoreUpdatePolicy.Blocker(Idle(), byPerson: false, hidden) is null);
        Check(StoreUpdatePolicy.Blocker(Idle() with { WindowShown = true, HiddenFor = TimeSpan.Zero }, false, hidden) == "window_shown");
        Check(StoreUpdatePolicy.Blocker(Idle(TimeSpan.FromMinutes(9)), false, hidden) == "hidden_recently");
        Check(StoreUpdatePolicy.Blocker(Idle() with { Sending = true }, false, hidden) == "sending");
        Check(StoreUpdatePolicy.Blocker(Idle() with { UnsavedDrafts = true }, false, hidden) == "unsaved");
        Check(StoreUpdatePolicy.Blocker(Idle() with { SigningIn = true }, false, hidden) == "signing_in");
        Check(StoreUpdatePolicy.Blocker(Idle() with { Busy = true }, false, hidden) == "busy");
        Check(StoreUpdatePolicy.Blocker(Idle() with { ShuttingDown = true, Sending = true }, false, hidden) == "shutting_down");
        // A send outranks everything a window could show, so the log names the thing that matters most.
        Check(StoreUpdatePolicy.Blocker(Idle() with { WindowShown = true, Sending = true, UnsavedDrafts = true }, false, hidden) == "sending");
        Console.WriteLine("PASS Store update: an install waits for no sends, sign-ins, busy work or unsaved drafts, and a window in the tray ten minutes");

        // The person's Restart to update comes from an open window, so only the window is not asked about.
        Check(StoreUpdatePolicy.Blocker(Idle() with { WindowShown = true, HiddenFor = TimeSpan.Zero }, byPerson: true, hidden) is null);
        Check(StoreUpdatePolicy.Blocker(Idle() with { WindowShown = true, Sending = true }, byPerson: true, hidden) == "sending");
        Check(StoreUpdatePolicy.Blocker(Idle() with { WindowShown = true, UnsavedDrafts = true }, byPerson: true, hidden) == "unsaved");
        var words = new[] { "sending", "changing", "signing_in", "unsaved", "busy" }.Select(StoreUpdatePolicy.Explain).ToList();
        Check(words.Distinct().Count() == words.Count && words.All(word => word.EndsWith('.') && !word.Contains('_')));
        Check(StoreUpdatePolicy.Explain("conversation_window").EndsWith('.') && !StoreUpdatePolicy.Explain("failed_COMException").Contains("COM"));
        Console.WriteLine("PASS Store update: Restart to update skips only the window rule, and says each refusal in plain words");

        // The day's schedule stays inside the Store's limits (one check per 30 minutes, ten a day), and an install that
        // did not happen holds the next run's first check off rather than trying again minutes after the relaunch.
        var day = StoreUpdateTiming.Default;
        Check(day.Interval >= TimeSpan.FromHours(24) && day.AfterFailure >= TimeSpan.FromHours(1) && day.FirstCheck >= TimeSpan.FromMinutes(1));
        Check(day.HoldingOff(TimeSpan.FromHours(5)).FirstCheck == TimeSpan.FromHours(5) && day.HoldingOff(TimeSpan.FromHours(5)).Interval == day.Interval);
        Check(day.HoldingOff(TimeSpan.FromMinutes(1)).FirstCheck == day.FirstCheck && day.HoldingOff(TimeSpan.Zero) == day);
        Console.WriteLine("PASS Store update: checks stay inside the Store's limits, and a failed install holds the next run off");
    }

    // No update: asked once after the first wait, then again only after the day's interval, never in a loop. Measured
    // as the gap between checks, so a slow machine only makes the run longer, never the check fail.
    private static async Task NothingToInstallAsync()
    {
        var store = new FakeStore();
        var log = new ConcurrentQueue<string>();
        var updates = new StoreUpdates(store, () => Task.FromResult(Idle()), _ => throw new InvalidOperationException("no install"), log.Enqueue, Fast);
        using var stop = new CancellationTokenSource();
        var running = updates.RunAsync(stop.Token);
        await Until(() => store.Checks >= 2);
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(2));
        Check(store.Gap(0) >= Fast.Interval - Slack && store.Downloads == 0);
        Check(updates.Stage == StoreUpdateStage.Idle && !updates.IsReady);
        Check(log.All(line => line == "update check outcome=none available=0 mandatory=0"));
        Console.WriteLine("PASS Store update: with nothing new the Store is asked once per interval and nothing downloads");
    }

    // A failure, thrown or answered, is no update and waits the long retry, which is longer than the interval.
    private static async Task FailuresWaitAsync()
    {
        var store = new FakeStore { Fail = true };
        var log = new ConcurrentQueue<string>();
        var updates = new StoreUpdates(store, () => Task.FromResult(Idle()), _ => throw new InvalidOperationException("no install"), log.Enqueue, Fast);
        using (var stop = new CancellationTokenSource())
        {
            var running = updates.RunAsync(stop.Token);
            await Until(() => store.Checks >= 2);
            stop.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Check(store.Gap(0) >= Fast.AfterFailure - Slack && Fast.AfterFailure > Fast.Interval);
        Check(log.Take(2).All(line => line == "update check outcome=failed_COMException available=0 mandatory=0"));

        var downloadFails = new FakeStore { Available = 1, DownloadState = "other_error" };
        var downloadLog = new ConcurrentQueue<string>();
        updates = new StoreUpdates(downloadFails, () => Task.FromResult(Idle()), _ => throw new InvalidOperationException("no install"), downloadLog.Enqueue, Fast);
        using (var stop = new CancellationTokenSource())
        {
            var running = updates.RunAsync(stop.Token);
            await Until(() => downloadFails.Checks >= 2);
            stop.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Check(downloadFails.Gap(0) >= Fast.AfterFailure - Slack && downloadFails.Downloads >= 1 && !updates.IsReady);
        Check(downloadLog.Take(2).SequenceEqual(["update check outcome=available available=1 mandatory=0", "update download outcome=other_error available=1"]));
        Console.WriteLine("PASS Store update: a failed check or download is no update, logged as a state, and waits hours to ask again");
    }

    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(20);

    private static async Task Until(Func<bool> condition)
    {
        for (var waited = 0; !condition(); waited++)
        {
            if (waited > 400) throw new TimeoutException("Store update condition not reached");
            await Task.Delay(5);
        }
    }

    // The schedule and the person's button at the same moment: the quietness read is held open, so both are inside an
    // attempt together if nothing stops them. Only one gets to the install.
    private static async Task OneAttemptAsync()
    {
        var store = new FakeStore { Available = 1 };
        var gate = new TaskCompletionSource<LeaveFacts>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var installs = 0;
        var slow = Fast with { QuietPoll = TimeSpan.FromMinutes(5) };
        var updates = new StoreUpdates(store, () => Interlocked.Increment(ref reads) == 1 ? gate.Task : Task.FromResult(Idle()),
            _ => { Interlocked.Increment(ref installs); return Task.FromResult<string?>(null); }, _ => { }, slow);
        using var stop = new CancellationTokenSource();
        var running = updates.RunAsync(stop.Token);
        await Until(() => Volatile.Read(ref reads) == 1);
        Check(updates.IsReady && await updates.RestartNowAsync() == "in_progress");
        gate.SetResult(Idle());
        await running.WaitAsync(TimeSpan.FromSeconds(2));
        Check(installs == 1 && updates.Stage == StoreUpdateStage.Installing && await updates.RestartNowAsync() == "not_ready");
        Check(StoreUpdatePolicy.Explain("in_progress") == StoreUpdatePolicy.Explain("busy"));
        Console.WriteLine("PASS Store update: the schedule and Restart to update never start two installs; the second is told to wait");
    }

    // Downloaded, then held while the window is open, then installed the moment it has been in the tray long enough.
    // The wait is logged once, not every poll, and a mandatory update waits the same way.
    private static async Task QuietMomentAsync()
    {
        var store = new FakeStore { Available = 2, Mandatory = 1 };
        var log = new ConcurrentQueue<string>();
        var now = Idle() with { WindowShown = true, HiddenFor = TimeSpan.Zero };
        var polls = 0;
        var installs = new List<string>();
        var updates = new StoreUpdates(store, () =>
        {
            if (++polls == 6) now = Idle();
            return Task.FromResult(now);
        }, origin => { installs.Add(origin); return Task.FromResult<string?>(null); }, log.Enqueue, Fast);
        var changes = 0;
        updates.Changed += () => changes++;
        await updates.RunAsync(new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token);
        Check(installs.SequenceEqual(["quiet"]) && polls == 6 && updates.Stage == StoreUpdateStage.Installing);
        Check(store.Checks == 1 && store.Downloads == 1 && updates.Available == 2 && updates.Mandatory == 1);
        Check(log.SequenceEqual([
            "update check outcome=available available=2 mandatory=1",
            "update download outcome=completed available=2",
            "update install deferred reason=window_shown origin=quiet mandatory=1"]));
        Check(changes >= 3);
        Console.WriteLine("PASS Store update: a downloaded update waits for the window to be in the tray, says so once, then hands over to the install");
    }

    // The quit itself can still refuse (a draft it could not save): ready again, and the next moment tries again.
    private static async Task RefusedInstallAsync()
    {
        var store = new FakeStore { Available = 1 };
        var log = new ConcurrentQueue<string>();
        var answers = new Queue<string?>(["unsaved", "unsaved", null]);
        var stages = new List<StoreUpdateStage>();
        StoreUpdates? updates = null;
        updates = new StoreUpdates(store, () => Task.FromResult(Idle()), _ => { stages.Add(updates!.Stage); return Task.FromResult(answers.Dequeue()); }, log.Enqueue, Fast);
        await updates.RunAsync(new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token);
        Check(answers.Count == 0 && stages.All(stage => stage == StoreUpdateStage.Installing));
        Check(log.Count(line => line == "update install deferred reason=unsaved origin=quiet mandatory=0") == 1);
        Console.WriteLine("PASS Store update: an install the quit refuses goes back to ready and is tried again at the next quiet moment");
    }

    private static async Task PersonAsync()
    {
        var notReady = new StoreUpdates(new FakeStore(), () => Task.FromResult(Idle()), _ => Task.FromResult<string?>(null), _ => { }, Fast);
        Check(await notReady.RestartNowAsync() == "not_ready");

        // Ready, with the window open all along so the schedule never installs; the person's restart does.
        var store = new FakeStore { Available = 1 };
        var log = new ConcurrentQueue<string>();
        var now = Idle() with { WindowShown = true, HiddenFor = TimeSpan.Zero, Sending = true };
        var installs = new List<string>();
        var updates = new StoreUpdates(store, () => Task.FromResult(now), origin => { installs.Add(origin); return Task.FromResult<string?>(null); }, log.Enqueue, Fast);
        using var stop = new CancellationTokenSource();
        var running = updates.RunAsync(stop.Token);
        for (var waited = 0; !updates.IsReady && waited < 200; waited++) await Task.Delay(5);
        Check(updates.IsReady);
        // The schedule polls on another thread here (in the app both run on the interface thread), so the button may
        // meet one of its attempts and be told to wait; it asks again, as a person would.
        async Task<string?> Press()
        {
            for (var tries = 0; ; tries++)
                if (await updates.RestartNowAsync() is var reason && (reason != "in_progress" || tries > 100)) return reason;
                else await Task.Delay(2);
        }
        Check(await Press() == "sending" && installs.Count == 0);
        now = now with { Sending = false };
        Check(await Press() is null && installs.SequenceEqual(["person"]) && updates.Stage == StoreUpdateStage.Installing);
        await running.WaitAsync(TimeSpan.FromSeconds(2));
        Check(log.Contains("update install deferred reason=sending origin=person mandatory=0"));
        Console.WriteLine("PASS Store update: Restart to update waits for sends like the schedule, and with nothing pending starts the install at once");
    }

    // The person's restart, refused by the quit only after the schedule's poll came round while it ran: the schedule
    // keeps waiting and installs at the next quiet moment, rather than taking the refused attempt for one under way
    // (which would end it, and leave the update waiting for the next launch).
    private static async Task RefusedPersonAsync()
    {
        var store = new FakeStore { Available = 1 };
        var now = Idle() with { WindowShown = true, HiddenFor = TimeSpan.Zero };
        var installs = new ConcurrentQueue<string>();
        var quit = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new StoreUpdates(store, () => Task.FromResult(now), origin =>
        {
            installs.Enqueue(origin);
            return origin == "person" ? quit.Task : Task.FromResult<string?>(null);
        }, _ => { }, Fast);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var running = updates.RunAsync(stop.Token);
        await Until(() => updates.IsReady);
        // The press may meet one of the schedule's attempts (another thread here) and be told to wait; it asks again.
        Task<string?> pressed;
        for (var tries = 0; ; tries++)
        {
            pressed = updates.RestartNowAsync();
            if (!pressed.IsCompleted || await pressed != "in_progress" || tries > 100) break;
            await Task.Delay(2);
        }
        Check(!pressed.IsCompleted && updates.Stage == StoreUpdateStage.Installing);
        // Several of the schedule's polls go by while the person's quit is still closing windows and saving drafts.
        await Task.Delay(Fast.QuietPoll * 6);
        now = Idle();
        quit.SetResult("unsaved");
        Check(await pressed == "unsaved");
        await running.WaitAsync(TimeSpan.FromSeconds(2));
        Check(installs.SequenceEqual(["person", "quiet"]) && updates.Stage == StoreUpdateStage.Installing);
        Console.WriteLine("PASS Store update: a Restart to update the quit refuses leaves the schedule waiting for the next quiet moment");
    }

    // What the harness cannot run: the Windows half, held to the rules by its text.
    private static void Source()
    {
        var root = RepositoryRoot();
        string Read(params string[] parts) => File.ReadAllText(Path.Combine([root, .. parts]));
        var port = Read("src", "MessageLink.App", "Services", "WindowsStoreUpdates.cs");
        var app = Read("src", "MessageLink.App", "App.StoreUpdates.cs");
        var lifecycle = Read("src", "MessageLink.App", "App.Lifecycle.cs");
        // Only a package the Store signed; development copies and the sideloaded test package never ask.
        Check(port.Contains("if (AppPaths.IsIsolated) return \"isolated\";") && port.Contains("if (!AppPaths.IsPackaged) return \"unpackaged\";") &&
            port.Contains("PackageSignatureKind.Store ? null : \"not_store\""));
        Check(port.Contains("InitializeWithWindow.Initialize(context, owner.Handle)"));
        Check(port.Contains("TrySilentDownloadStorePackageUpdatesAsync") && port.Contains("TrySilentDownloadAndInstallStorePackageUpdatesAsync") &&
            !port.Contains("RequestDownloadAndInstall") && !port.Contains("CanSilentlyDownloadStorePackageUpdates;"));
        // Restarted after an update (no RESTART_NO_PATCH, 4), but never after a crash, hang or reboot.
        Check(port.Contains("RegisterApplicationRestart(argument, NoCrash | NoHang | NoReboot)") &&
            port.Contains("const uint NoCrash = 1, NoHang = 2, NoReboot = 8;"));
        // As it was: in the tray, or with the window shown but not activated. The registration follows the window into
        // the tray and out of it, never its closing, and the person's own Restart to update comes forward.
        var tray = Read("src", "MessageLink.App", "MainWindow.Tray.cs");
        var shell = Read("src", "MessageLink.App", "MainWindow.Shell.cs");
        var launch = Read("src", "MessageLink.App", "App.xaml.cs");
        Check(app.Contains("WindowsStoreUpdates.RegisterRestart(RestartArgument(restartShown))") &&
            app.Contains("shown ? MessageLink.Presentation.Services.LaunchCommand.RestoredArgument : MessageLink.Presentation.Services.LaunchCommand.BackgroundArgument"));
        Check(tray.Contains("NoteWindowShown(false)") && tray.IndexOf("NoteWindowShown(false)", StringComparison.Ordinal) > tray.IndexOf("private bool HideInTray(", StringComparison.Ordinal) &&
            shell.Contains("if (!args.DidVisibilityChange || !AppWindow.IsVisible) return;") && shell.Contains("NoteWindowShown(true)"));
        Check(app.IndexOf("RegisterRestart(MessageLink.Presentation.Services.LaunchCommand.RestoredFrontArgument)", StringComparison.Ordinal) is > 0 and var front &&
            front < app.IndexOf("storePort.InstallAsync()", StringComparison.Ordinal) && app.Contains("updateOrigin == \"person\" &&"));
        Check(launch.Contains("case LaunchPlan.Background { Reveal: BackgroundReveal.Restored }: main.ShowWithoutActivating(\"restored\"); break;"));
        // The install comes after the run has ended (the marker gone, so the next launch is not a crash), and not while
        // anything of this package still runs.
        var ended = lifecycle.IndexOf("Program.EndRun();", StringComparison.Ordinal);
        var install = lifecycle.IndexOf("await InstallAfterShutdownAsync();", StringComparison.Ordinal);
        Check(ended > 0 && install > ended && install < lifecycle.IndexOf("Exit();", install, StringComparison.Ordinal));
        // Anything of the package still running, or unreadable, keeps the install from starting, and waits out the
        // hold-off.
        Check(app.Contains("if (left > 0 || unreadable > 0 || storePort is null)") &&
            app.IndexOf("if (left > 0", StringComparison.Ordinal) < app.IndexOf("storePort.InstallAsync()", StringComparison.Ordinal) &&
            app.Contains("if (outcome != \"completed\") WindowsStoreUpdates.HoldOff(updateTiming.AfterFailure);"));
        // No install without the restart that brings the app back.
        Check(app.Contains("if (registration != \"ok\") { AppLog.Write(\"update check outcome=no_restart\"); return; }") &&
            app.IndexOf("registration != \"ok\"", StringComparison.Ordinal) < app.IndexOf("new StoreUpdates(", StringComparison.Ordinal));
        // The schedule's install keeps the window rule through the quit; the person's leaves out only that.
        Check(app.Contains("StoreUpdatePolicy.Blocker(now, byPerson: origin == \"person\", updateTiming.HiddenLongEnough)") &&
            app.Contains("await main.PrepareUpdateQuitAsync()") && app.Contains("main.CloseForUpdateAsync(() => UpdateBlocker(origin), () =>"));
        // The window's last check, the app's flags and Close, with nothing awaited between them.
        var window = Read("src", "MessageLink.App", "MainWindow.StoreUpdates.cs");
        var marker = window.IndexOf("// From here to Close nothing is awaited.", StringComparison.Ordinal);
        var last = marker < 0 ? -1 : window.IndexOf('\n', marker);
        var closeAt = window.IndexOf("Close();", last, StringComparison.Ordinal);
        Check(last > 0 && closeAt > last && !window[last..closeAt].Contains("await", StringComparison.Ordinal) &&
            window[last..closeAt].Contains("blocker()") && window[last..closeAt].Contains("commit();"));
        Console.WriteLine("PASS Store update: only a Store-signed package asks, the install follows a clean shutdown, and the restart comes back as the app was");
    }

    private sealed class FakeStore : IStoreUpdatePort
    {
        public int Available { get; init; }
        public int Mandatory { get; init; }
        public bool Fail { get; init; }
        public string DownloadState { get; init; } = "completed";
        public int Checks;
        public int Downloads;
        private readonly ConcurrentQueue<long> asked = new();

        // The time between the nth check and the next.
        public TimeSpan Gap(int n) => asked.ToArray() is var at && at.Length > n + 1 ? TimeSpan.FromMilliseconds(at[n + 1] - at[n]) : TimeSpan.Zero;

        public Task<StoreUpdateCheck> CheckAsync(CancellationToken cancellationToken)
        {
            asked.Enqueue(Environment.TickCount64);
            Interlocked.Increment(ref Checks);
            if (Fail) throw new System.Runtime.InteropServices.COMException("store unavailable");
            return Task.FromResult(Available == 0 ? StoreUpdateCheck.None : new StoreUpdateCheck("available", Available, Mandatory));
        }

        public Task<string> DownloadAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Downloads);
            return Task.FromResult(DownloadState);
        }
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Store update assertion failed at StoreUpdateChecks.cs:{line}"); }
}
