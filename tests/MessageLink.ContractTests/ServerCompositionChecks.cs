using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Server.Backup;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server.Windows;
using MessageLink.Server.Linux;
using MessageLink.WindowsPlatform;

// The server composition (docs/GLOSSARY.md): both servers are built by ServerComposition.Compose, so the harness builds
// both. The PC's with fake platform parts where Windows' own cannot run here (its protector, imaging, WebView2 and
// snooze files), its own administration, logs and layout; the Linux image's through its real adapter. The composed
// server is asked, never the startups' source read. Synthetic data roots; nothing is saved, so no restore step reaches
// a helper, and none may start.
internal static class ServerCompositionChecks
{
    public static async Task RunAsync()
    {
        Layout();
        await ComposedAsync();
        await OneAssemblyAsync();
        await StopCheckAsync();
        await RestoreOrderAsync();
        await SlotsAsync();
        await LoginLockAsync();
        await StopWhileLockedAsync();
        await SavedAccountAsync();
        await PacedAsync();
        await SkippedRestoreAsync();
        await SignInPortsAsync();
    }

    // The start's restore paced by its ledger, once for both servers (ComposedServer.PacedRestoreAsync). Each way the
    // ledger says no or not yet (it fails, it was not saved, the count was not written, a wait) starts no step, counts
    // nothing, answers a waiting client skipped and lets every feed but Google's go; a wait ends at the stop, every
    // provider then saying stopped; a restore that logs no Meta account in is not counted, and one that does is.
    private static async Task PacedAsync()
    {
        // A run that doesn't restore, or one stopped before it began, answers a waiting client skipped and never reads the
        // ledger.
        foreach (var (restore, stopped) in new[] { (false, false), (true, true) })
            await EachComposedAsync(async (name, composed, lines) =>
            {
                var waiting = composed.Restores.Joined(RestoreOnce.Messenger, new AccountRestore(null, Skipped: true))!;
                using var stop = new CancellationTokenSource();
                if (stopped) stop.Cancel();
                await Within(composed.StartRunAsync(restore, backups: false, "clean", stop.Token));
                lock (lines) Check(!lines.Any(line => line.StartsWith("server restore ", StringComparison.Ordinal)), name + ": " + string.Join("|", lines));
                Check((await Within(waiting)).Skipped, name + ": a run without a restore left a client waiting");
            });

        // A run that restores keeps its count in its own root's ledger.
        await EachComposedAsync(async (name, composed, lines) =>
        {
            var kept = Path.Combine(composed.Layout.Root, "Server", RestoreLedger.FileName);
            await Within(composed.StartRunAsync(restore: true, backups: false, "clean", CancellationToken.None));
            lock (lines) Check(File.Exists(kept) && lines.Contains("server restore provider=messenger outcome=not_saved") && Opened(composed), name + ": " + string.Join("|", lines));
        });

        var now = new RestoreLedger.Decision(TimeSpan.Zero, 0, 0);
        foreach (var (ledger, said) in new (Func<PacedLedger> Ledger, string Said)[]
        {
            (() => new PacedLedger(now) { Fails = true }, "server restore skipped reason=paced error=IOException"),
            (() => new PacedLedger(now with { Saved = false }), "server restore skipped reason=ledger_not_saved"),
        })
            await EachComposedAsync(async (name, composed, lines) =>
            {
                var paced = ledger();
                var waiting = composed.Restores.Joined(RestoreOnce.Messenger, new AccountRestore(null, Skipped: true))!;
                await Within(composed.PacedRestoreAsync(paced, "unclean", CancellationToken.None));
                lock (lines) Check(lines.Contains(said) && !lines.Any(Stepped), name + ": " + string.Join("|", lines));
                Check((await Within(waiting)).Skipped && Passive(composed) && !GoogleGone(composed) && paced is { Exit: "unclean", Recorded: 0 },
                    name + ": a refused restore left a client waiting, kept the feed shut, let Google's go or was counted");
            });

        // Held, then stopped while it waits.
        await EachComposedAsync(async (name, composed, lines) =>
        {
            var paced = new PacedLedger(new(TimeSpan.FromHours(1), 2, 1));
            using var stop = new CancellationTokenSource();
            var restoring = composed.PacedRestoreAsync(paced, "unclean", stop.Token);
            await Until(() => Passive(composed), name + "'s feed going while the restore is held");
            Check((await Within(composed.Restores.Joined(RestoreOnce.Messenger, new AccountRestore(null, Skipped: true))!)).Skipped && !GoogleGone(composed) && !restoring.IsCompleted,
                name + ": a held restore left a client waiting, let Google's feed go or did not wait");
            stop.Cancel();
            await Within(restoring);
            lock (lines)
                Check(lines.Contains("server restore held reason=paced wait_s=3600 unclean=2 recent=1") && lines.Count(Stepped) == composed.Restoring.Count
                    && composed.Restoring.All(provider => lines.Contains($"server restore provider={provider} outcome=stopped")), name + ": " + string.Join("|", lines));
            Check(paced.Recorded == 0 && !GoogleGone(composed), name + ": a stopped wait was counted or let Google's feed go");
        });

        // Held briefly, then run: nothing saved here, so it logs no Meta account in and is not counted.
        await EachComposedAsync(async (name, composed, lines) =>
        {
            var paced = new PacedLedger(new(TimeSpan.FromMilliseconds(20), 1, 0));
            await Within(composed.PacedRestoreAsync(paced, "unclean", CancellationToken.None));
            lock (lines)
                Check(lines.Contains("server restore counted=no reason=no_meta_account") && lines.Contains("server restore provider=messenger outcome=not_saved")
                    && lines.Contains("server restore provider=instagram outcome=not_saved"), name + ": " + string.Join("|", lines));
            Check(paced is { Counted: false, Recorded: 0 } && Opened(composed), name + ": an uncounted restore was counted, or the feed was not let go");
        });

        // A saved Messenger account: counted, and run only once the count is written.
        var sessionPath = MessengerBackend.SessionPath;
        var before = File.Exists(sessionPath) ? File.ReadAllBytes(sessionPath) : null;
        try
        {
            foreach (var written in new[] { false, true })
                await EachComposedAsync(async (name, composed, lines) =>
                {
                    await SaveSyntheticSessionAsync(composed);
                    var paced = new PacedLedger(now) { Records = written };
                    await Within(composed.PacedRestoreAsync(paced, "clean", CancellationToken.None));
                    lock (lines)
                        Check(written
                            ? lines.Any(line => line.StartsWith("server restore provider=messenger outcome=", StringComparison.Ordinal)) && !lines.Contains("server restore provider=messenger outcome=not_saved")
                            : lines.Contains("server restore skipped reason=ledger_not_saved") && !lines.Any(Stepped), name + ": " + string.Join("|", lines));
                    Check(paced is { Counted: true, Recorded: 1 } && (written ? Opened(composed) : Passive(composed) && !GoogleGone(composed)), name + ": the count was not asked for, or the feed is wrong");
                });
        }
        finally
        {
            if (before is not null) File.WriteAllBytes(sessionPath, before);
            else if (File.Exists(sessionPath)) File.Delete(sessionPath);
        }
        Console.WriteLine("PASS On both servers the start's restore is paced by its ledger: refused, unsaved, unwritten or held, it starts no step, answers a client skipped and lets every feed but Google's go; a stop ends the wait; only a restore that logs a Meta account in is counted");
    }

    // #156: a saved Messenger or Instagram account says Reconnecting from the start, since the start's restore will log
    // it in. When the ledger says the restore will not run (it can't be read, its decision or its count can't be
    // written), nothing will, so each says it stopped, with Restart offered, as when its tries run out. A restore held
    // for the ledger's wait still says Reconnecting until it runs.
    private static async Task SkippedRestoreAsync()
    {
        var now = new RestoreLedger.Decision(TimeSpan.Zero, 0, 0);
        var sessions = new[] { MessengerBackend.SessionPath, ProviderAccountSlot.Legacy.PathFor("Instagram", "active.protected") };
        var before = sessions.Select(path => File.Exists(path) ? File.ReadAllBytes(path) : null).ToArray();
        // Only that each is saved matters here: the restore never runs, so nothing reads them.
        void Save()
        {
            foreach (var path in sessions)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, [1]);
            }
        }
        (MessengerBackend, InstagramBackend) Meta(ComposedServer composed) =>
            (composed.Services.GetRequiredService<MessengerBackend>(), composed.Services.GetRequiredService<InstagramBackend>());
        try
        {
            foreach (var (ledger, way) in new (Func<PacedLedger> Ledger, string Way)[]
            {
                (() => new PacedLedger(now) { Fails = true }, "unreadable"),
                (() => new PacedLedger(now with { Saved = false }), "decision not saved"),
                (() => new PacedLedger(now) { Records = false }, "count not written"),
            })
                await EachComposedAsync(async (name, composed, lines) =>
                {
                    var (messenger, instagram) = Meta(composed);
                    Check(messenger.Health == AccountHealth.Reconnecting && instagram.Health == AccountHealth.Reconnecting,
                        $"{name}, {way}: before the restore Messenger {messenger.Health}, Instagram {instagram.Health}");
                    await Within(composed.PacedRestoreAsync(ledger(), "clean", CancellationToken.None));
                    lock (lines) Check(lines.Any(line => line.StartsWith("server restore skipped ", StringComparison.Ordinal)), name + ": " + string.Join("|", lines));
                    Check(messenger.Health == AccountHealth.GaveUp && instagram.Health == AccountHealth.GaveUp,
                        $"{name}, {way}: a skipped restore left Messenger {messenger.Health}, Instagram {instagram.Health}");
                    Check(messenger.Helper.RestartRefusal() is null && instagram.Helper.RestartRefusal() is null,
                        $"{name}, {way}: Restart refused: Messenger {messenger.Helper.RestartRefusal()}, Instagram {instagram.Helper.RestartRefusal()}");
                }, Save);

            await EachComposedAsync(async (name, composed, lines) =>
            {
                var (messenger, instagram) = Meta(composed);
                using var stop = new CancellationTokenSource();
                var restoring = composed.PacedRestoreAsync(new PacedLedger(new(TimeSpan.FromHours(1), 2, 1)), "unclean", stop.Token);
                await Until(() => Passive(composed), name + "'s feed going while the restore is held");
                Check(!restoring.IsCompleted && messenger.Health == AccountHealth.Reconnecting && instagram.Health == AccountHealth.Reconnecting,
                    $"{name}: while held Messenger {messenger.Health}, Instagram {instagram.Health}");
                stop.Cancel();
                await Within(restoring);
            }, Save);
        }
        finally
        {
            for (var index = 0; index < sessions.Length; index++)
                if (before[index] is { } kept) File.WriteAllBytes(sessions[index], kept);
                else if (File.Exists(sessions[index])) File.Delete(sessions[index]);
        }
        Console.WriteLine("PASS On both servers a start whose restore will not run leaves a saved Messenger and Instagram account stopped with Restart offered, and one held for the ledger's wait says Reconnecting");
    }

    private static bool Stepped(string line) => line.StartsWith("server restore provider=", StringComparison.Ordinal);

    // A fresh pair of composed servers for each case: a restore ends its slots and opens its feed for good.
    // <paramref name="before"/> runs before they are composed.
    private static async Task EachComposedAsync(Func<string, ComposedServer, List<string>, Task> each, Action? before = null)
    {
        using var scratch = new Scratch();
        var lines = new List<string>();
        before?.Invoke();
        var (windows, linux) = scratch.Compose(lines);
        try
        {
            foreach (var (name, composed) in new[] { ("windows", windows), ("linux", linux) })
            {
                lock (lines) lines.Clear();
                await each(name, composed, lines);
            }
            Check(scratch.Spawned == 0, "the paced restore started a helper");
        }
        finally { await scratch.DisposeAsync(windows, linux); }
    }

    private static async Task SaveSyntheticSessionAsync(ComposedServer composed)
    {
        var messenger = composed.Services.GetRequiredService<MessengerBackend>();
        var save = typeof(MessengerBackend).GetMethod("SaveSessionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using (var session = System.Text.Json.JsonDocument.Parse("""{"cookies":{"c_user":"100000000000001","xs":"synthetic"}}"""))
            await (Task)save.Invoke(messenger, [session.RootElement.Clone()])!;
        Check(composed.RestoresAccounts, "the synthetic session was not saved");
    }

    // A ledger answering what a disk rarely does, and noting what it was asked.
    private sealed class PacedLedger(RestoreLedger.Decision decision) : IRestoreLedger
    {
        public bool Fails { get; init; }
        public bool Records { get; init; } = true;
        public string? Exit;
        public bool? Counted;
        public int Recorded;

        public Task<RestoreLedger.Decision> StartAsync(string previousExit, bool counted = true)
        {
            Exit = previousExit;
            Counted = counted;
            return Fails ? Task.FromException<RestoreLedger.Decision>(new IOException("unreadable")) : Task.FromResult(decision);
        }

        public Task<bool> RecordAsync()
        {
            Interlocked.Increment(ref Recorded);
            return Task.FromResult(Records);
        }
    }

    // An account's sign-in on the server's page or a PC's sign-in window connects on that account's own port and holds
    // its lifecycle lock, as its restore and removal do: while either holds it, the sign-in waits, and a cancel then
    // ends it with the cookies cleared. On both servers, for a Messenger and an Instagram account being added.
    private static async Task SignInPortsAsync()
    {
        using var scratch = new Scratch();
        var lines = new List<string>();
        var (windows, linux) = scratch.Compose(lines, restore: false);
        try
        {
            foreach (var (name, composed) in new[] { ("windows", windows), ("linux", linux) })
            {
                var protector = composed.Services.GetRequiredService<IStateProtector>();
                foreach (var service in new[] { RemoteSignInServices.Messenger, RemoteSignInServices.Instagram })
                {
                    // An added account as the account list makes one, in the scratch root: added to the list itself, it
                    // would be kept in the harness's own data root, which every composed server reads.
                    var key = Guid.NewGuid().ToString("N");
                    var slot = new ProviderAccountSlot(key, Path.Combine(composed.Layout.Root, "ProviderAccounts", key));
                    var account = composed.Services.GetRequiredService<ProviderAccounts>().SlotKinds.Single(kind => kind.Service == service).Make(new(key, service, Pending: true), slot);
                    try
                    {
                        var ports = composed.SignInPorts(account);
                        Check(ReferenceEquals(ports.SignInLock, account.Lifecycle) && (service == RemoteSignInServices.Messenger
                            ? ReferenceEquals(Typed<MessengerBackend>(ports.MessengerAccount!), account.MessengerOf()) : ReferenceEquals(Typed<InstagramBackend>(ports.InstagramAccount!), account.InstagramOf())),
                            name + ": " + service + "'s sign-in is not on the account's own port and lock");
                        await account.Lifecycle.WaitAsync();
                        try
                        {
                            var cookies = new Dictionary<string, string> { ["c_user"] = "synthetic" };
                            using var cancel = new CancellationTokenSource();
                            var signing = RemoteSignInFinish.ConnectAsync(ports, service, cookies, new Progress<string>(), null, cancel.Token);
                            // Fixed: a sign-in blocked on the lock gives no signal; it only does not finish.
                            await Task.Delay(50);
                            Check(!signing.IsCompleted, name + ": " + service + "'s sign-in went past the account's lock");
                            cancel.Cancel();
                            var stopped = false;
                            try { await Within(signing); }
                            catch (OperationCanceledException) { stopped = true; }
                            Check(stopped && cookies.Count == 0, name + ": " + service + "'s cancelled sign-in did not end, or kept its cookies");
                        }
                        finally { account.Lifecycle.Release(); }
                    }
                    finally
                    {
                        if (account.MessengerOf() is IAsyncDisposable messenger) await messenger.DisposeAsync();
                        if (account.InstagramOf() is IAsyncDisposable instagram) await instagram.DisposeAsync();
                    }
                }
            }
            // An added Google Messages account signs in on its own port over its own backend, and takes no lock of its own.
            foreach (var (name, composed) in new[] { ("windows", windows), ("linux", linux) })
            {
                var key = Guid.NewGuid().ToString("N");
                var slot = new ProviderAccountSlot(key, Path.Combine(composed.Layout.Root, "ProviderAccounts", key));
                var account = composed.Services.GetRequiredService<ProviderAccounts>().SlotKinds.Single(kind => kind.Service == "google").Make(new(key, "google", Pending: true), slot);
                try
                {
                    var ports = composed.SignInPorts(account);
                    Check(ReferenceEquals(Typed<MessageLink.App.Services.GoogleMessages.GoogleMessagesBackend>(ports.GoogleAccount!), account.GoogleOf())
                        && ReferenceEquals(ports.SignInLock, composed.Host.Services.SignInLock), name + ": an added Google account's sign-in is not on its own port");
                }
                finally { account.GoogleOf()?.Dispose(); account.KeeperOf()?.Dispose(); }
            }
            Check(scratch.Spawned == 0, "a sign-in started a helper");
        }
        finally { await scratch.DisposeAsync(windows, linux); }
        Console.WriteLine("PASS On both servers an account's sign-in connects on its own port under its lifecycle lock: while its restore or removal holds the lock it waits, and a cancel ends it with the cookies cleared");
    }

    // A stop while the restore waits on a lock a removal holds ends the step there: the stop is not held up by the
    // removal, and the slot answers skipped.
    private static async Task StopWhileLockedAsync()
    {
        using var scratch = new Scratch();
        var lines = new List<string>();
        var (windows, linux) = scratch.Compose(lines);
        try
        {
            foreach (var (name, composed) in new[] { ("windows", windows), ("linux", linux) })
            {
                lock (lines) lines.Clear();
                var gate = composed.LoginGate(RestoreOnce.Messenger);
                await gate.WaitAsync();
                try
                {
                    using var stop = new CancellationTokenSource();
                    var restoring = composed.RestoreAsync(stop.Token, null);
                    // Fixed: nothing signals that the restore has begun waiting on the lock.
                    await Task.Delay(30);
                    stop.Cancel();
                    // Answered while the lock is still held.
                    await Within(restoring);
                    lock (lines) Check(lines.Contains("server restore provider=messenger outcome=stopped"), name + ": " + string.Join("|", lines));
                    Check((await Within(composed.Restores.Joined(RestoreOnce.Messenger, new AccountRestore(null, Skipped: true))!)).Skipped,
                        name + ": a client's restore was not answered skipped");
                }
                finally { gate.Release(); }
                Check(gate.CurrentCount == 1, name + ": the stopped restore kept the lock");
            }
        }
        finally { await scratch.DisposeAsync(windows, linux); }
        Console.WriteLine("PASS On both servers a stop while the restore waits on a removal's lock ends that step at once, and a client's restore is answered skipped");
    }

    // With an account saved, the restore runs it (no helper can start here, so it fails), and a removal on the page
    // signs it out and tells the server after letting the lock go. A synthetic session in the harness's data root, put
    // back afterwards.
    private static async Task SavedAccountAsync()
    {
        var sessionPath = MessengerBackend.SessionPath;
        var before = File.Exists(sessionPath) ? File.ReadAllBytes(sessionPath) : null;
        using var scratch = new Scratch();
        var lines = new List<string>();
        var (windows, linux) = scratch.Compose(lines, restore: false);
        try
        {
            foreach (var (name, composed) in new[] { ("windows", windows), ("linux", linux) })
            {
                var messenger = composed.Services.GetRequiredService<MessengerBackend>();
                var save = typeof(MessengerBackend).GetMethod("SaveSessionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                using (var session = System.Text.Json.JsonDocument.Parse("""{"cookies":{"c_user":"100000000000001","xs":"synthetic"}}"""))
                    await (Task)save.Invoke(messenger, [session.RootElement.Clone()])!;
                Check(composed.Services.GetRequiredService<IMessengerAccount>().State.Saved, name + ": the synthetic session was not saved");
                lock (lines) lines.Clear();
                await Within(composed.RestoreAsync(CancellationToken.None, null));
                lock (lines) Check(lines.Any(line => line.StartsWith("server restore provider=messenger outcome=", StringComparison.Ordinal))
                    && !lines.Contains("server restore provider=messenger outcome=not_saved") && !lines.Contains("server restore provider=messenger outcome=stopped"),
                    name + ": a saved account was not restored: " + string.Join("|", lines));
                var gate = composed.LoginGate(RestoreOnce.Messenger);
                var told = -1;
                var ended = composed.Admin.Ended;
                composed.Admin.Ended = (account, key) => { told = gate.CurrentCount; ended?.Invoke(account, key); };
                Check((await Within(composed.Admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null))).Removed && !File.Exists(sessionPath),
                    name + ": the saved account was not removed");
                Check(told == 1 && gate.CurrentCount == 1, name + ": the host was told of the removal under the lock, or not told");
                composed.Admin.Ended = ended;
            }
            Check(scratch.Spawned == 0, "a helper started");
        }
        finally
        {
            await scratch.DisposeAsync(windows, linux);
            if (before is not null) File.WriteAllBytes(sessionPath, before);
            else if (File.Exists(sessionPath)) File.Delete(sessionPath);
        }
        Console.WriteLine("PASS On both servers a saved account is restored under its lock, and its removal on the page signs it out and tells the host once the lock is let go");
    }

    // One layout for both servers: where the stores are opened is where the backup reads them, at the places each
    // platform's existing data is in.
    private static void Layout()
    {
        var root = Path.Combine("R", "data");
        var windows = ServerLayout.Windows(root);
        Check(windows.State == Path.Combine(root, "state.db") && windows.Media == Path.Combine(root, "media.db") && windows.Archive == Path.Combine(root, "archive.db")
            && windows.SavedPhotos == Path.Combine(root, "saved-photos.db") && windows.ClientState == Path.Combine(root, "LastKnownClient-v1", "state.protected")
            && windows.Shared == Path.Combine(root, "Server", SharedStateStore.FileName) && windows.Journal == Path.Combine(root, "Server", "journal.protected")
            && windows.Uploads == Path.Combine(root, "Server", "uploads") && windows.History == Path.Combine(root, "Server", "history.db")
            && windows.Keys == Path.Combine(root, "Server", "Keys") && windows.TlsKeySealed, "the PC's stores moved");
        var linux = ServerLayout.Linux(root, "K");
        Check(linux.History == Path.Combine(root, "history.db") && linux.Keys == "K" && !linux.TlsKeySealed && linux.State == windows.State && linux.Shared == windows.Shared
            && linux.Journal == windows.Journal && linux.Uploads == windows.Uploads, "the Linux image's stores moved");
        foreach (var layout in new[] { windows, linux })
        {
            var backup = layout.BackupPaths;
            Check(backup.Data == layout.Root && backup.Keys == layout.Keys && backup.State == layout.State && backup.Shared == layout.Shared && backup.Space == layout.Space
                && backup.History == layout.History && backup.Archive == layout.Archive && backup.Photos == layout.SavedPhotos && backup.TlsKeySealed == layout.TlsKeySealed,
                "the backup reads a place the host does not keep");
        }
        Check(PcServerRestore.Paths(root) == windows.BackupPaths && new ServerBackupPaths(root, "K") is { History: var plain, State: var state } && plain == linux.History && state == linux.State,
            "a restore names other places than the host");
        Console.WriteLine("PASS Both servers keep their stores where one layout says, at the places each always used, and their backup and restore read and write those same places");
    }

    // Both servers built by the one composition: the same stores, backends, host ports and backup hookup, differing
    // only in what the platform gives.
    private static async Task ComposedAsync()
    {
        using var scratch = new Scratch();
        var lines = new List<string>();
        var (windows, linux) = scratch.Compose(lines);
        try
        {
            foreach (var (name, composed) in new[] { ("windows", windows), ("linux", linux) })
            {
                var core = composed.Core;
                var services = composed.Services;
                var layout = composed.Layout;
                var served = composed.Host.Services;
                // The server's view of its clients serves client.state, and the routers' private reading, Instagram's
                // poll and the keeper's busy read it.
                var clientState = services.GetRequiredService<ServerClientState>();
                Check(ReferenceEquals(served.ClientState, clientState) && ReferenceEquals(services.GetRequiredService<IClientBusy>(), clientState)
                    && ReferenceEquals(services.GetRequiredService<IAppPresence>(), clientState) && Holds(clientState, layout.ClientState), name + ": client state");
                Check(Holds(services.GetRequiredService<MessagingRouter>(), clientState.Reading) && Holds(services.GetRequiredService<TypingRouter>(), clientState.Reading)
                    && ReferenceEquals(services.GetRequiredService<IChatReader>(), services.GetRequiredService<MessagingRouter>()), name + ": the routers do not read the host's private reading");
                // The diagnostics, the incoming cards, the unarchive over the server's own state.db rows, the schedule
                // and the saved photos are the server's.
                Check(ReferenceEquals(served.Diagnostics, services.GetRequiredService<ServerDiagnosticsSource>())
                    && ReferenceEquals(served.IncomingCards, services.GetRequiredService<IncomingCardRequester>())
                    && core.IncomingUnarchive is { } unarchive && Holds(unarchive, services.GetRequiredKeyedService<PrivateState>(BackendServices.ServerTokensKey))
                    && served.Scheduled is not null && ReferenceEquals(core.SavedPhotos, services.GetRequiredService<SavedPhotos>()), name + ": a host port is not the server's");
                // One shared state: its rows serve the snoozes, private reading's defaults are given, and it is where
                // the layout says.
                Check(ReferenceEquals(served.SharedState, composed.Shared) && Holds(composed.Shared, layout.Shared) && Field<bool>(composed.Shared, "readingDefaults")
                    && served.Snoozes is SharedChatSnoozes, name + ": the shared state");
                // The journal, the uploads, the whole history and the list's revisions are in the layout's places.
                Check(core.JournalStore is ProtectedFileJournalStore journal && Holds(journal, layout.Journal) && core.UploadFolder == layout.Uploads
                    && core.WholeHistory is { } history && Holds(history, layout.History)
                    && ReferenceEquals(core.ConversationSyncStore, services.GetRequiredService<IPrivateStateStore>()) && Holds(core.ConversationSyncStore, layout.State)
                    && served.ConversationSync?.Persistent == true, name + ": a store is not where the layout says");
                // Every account's feed through the account set, over Voice's (where it runs) and Hermes' behind the
                // providers' gate.
                Check(Typed<IRealtimeFeed>(core.ProviderFeed) is GatedRealtimeFeed held && Typed<IRealtimeFeed>(held) is MessageLink.App.Services.Messenger.CompositeRealtimeFeed composite
                    && Typed<Func<bool>>(composite)!(), name + ": the providers' feed is not held back, or leaves Google out when it starts");
                // The first Google account's feed, where Google runs, behind Google's own gate, asking for its saved
                // pairing each time it would run (FirstRunChecks, ServerLimitsChecks).
                var google = Typed<GatedRealtimeFeed>(Typed<IRealtimeFeed>(core.ProviderFeed)!);
                var firstGoogle = services.GetRequiredService<ProviderAccounts>().Of(ConnectionScope.Parse(ProviderScopes.Google)!)!;
                var firstGoogleFeed = Typed<Func<ProviderAccounts.Account, IRealtimeFeed, IRealtimeFeed?>>(core.ProviderFeed)!(firstGoogle, firstGoogle.GoogleOf()!);
                Check(composed.FeedScopes.Contains(ProviderScopes.Google) == google is not null
                    && (google is null ? firstGoogleFeed is null : firstGoogleFeed is GatedRealtimeFeed gated && SameGate(gated, google)
                        && Typed<IRealtimeFeed>(gated) == (object)composed.Services.GetRequiredService<GoogleMessagesBackend>()
                        && Typed<Func<bool>>(gated) is { } runs && RunsOnlyWhenPaired(runs)), name + ": Google's feed has no gate of its own, or runs unpaired");
                // The backup reads the layout, and its status, key and imports are the server's.
                Check(composed.Backup.Paths == layout.BackupPaths && ReferenceEquals(served.Backup, composed.Backup) && composed.Backup.CurrentKey is not null
                    && composed.Backup.ImportBundle is not null, name + ": the backup");
                // The administration is served over every account and told of a removal, as the host's own is.
                Check(served.Admin is MultipleAccountAdmin accountAdmin && Holds(accountAdmin, composed.Admin) && accountAdmin.Ended == served.AccountEnded
                    && composed.Admin.Ended == served.AccountEnded, name + ": a removal is not told to the host");
                // A Voice number's sign-out forgets what the host kept of it itself, before the number can be signed in
                // again.
                Check(services.GetRequiredService<MessageLink.App.Services.GoogleVoice.GoogleVoiceAccounts>().Forget is { } forget && forget("0123456789abcdef")().Wait(TimeSpan.FromSeconds(4)), name + ": a Voice sign-out forgets nothing");
                // Messenger's and Instagram's ports, and the helpers' restarts, are behind the lock the restore and a
                // removal take.
                Check(served.MessengerAccount is LockedMessengerAccount lockedMessenger && Typed<Func<SemaphoreSlim>>(lockedMessenger) is { } messengerLock
                    && served.InstagramAccount is LockedInstagramAccount lockedInstagram && Typed<Func<SemaphoreSlim>>(lockedInstagram) is { } instagramLock
                    && ReferenceEquals(messengerLock(), composed.LoginGate(RestoreOnce.Messenger)) && ReferenceEquals(instagramLock(), composed.LoginGate(RestoreOnce.Instagram))
                    && !ReferenceEquals(messengerLock(), instagramLock()) && served.HelperRestarts is LockedHelperRestarter, name + ": the ports are not behind the login lock");
                // A client's restore answers the server's own, Hermes runs, and the keeper hears a sign-in.
                Check(ReferenceEquals(served.Restores, composed.Restores) && composed.Host.HermesSetup is not null && served.HermesAccount is not null
                    && served.GoogleSignedIn is { Method.Name: nameof(GoogleSignInKeeper.SignedIn) } signedIn
                    && ReferenceEquals(signedIn.Target, services.GetRequiredService<GoogleSignInKeeper>()), name + ": restores, Hermes or the keeper's sign-in");
                // The state follows the very account ports the host serves.
                Check(Field<List<Action>>(composed.Host.StatePublisher, "detach") is [var attached] && Closes(attached, ((LockedMessengerAccount)served.MessengerAccount!).Inner)
                    && Closes(attached, served.GoogleAccount!) && Closes(attached, served.VoiceAccounts!), name + ": the state does not follow the account ports");
                // Nothing tells the server of a sign-in, so its identity, over every account, follows the files the key
                // is read from itself.
                Check(core.Identity is MultipleAccountIdentity identity && Typed<IServerIdentity>(identity) is ServerIdentityPort port && Field<bool>(port, "followsFiles"),
                    name + ": the identity does not follow the files");
                // The kept history is searched over every account.
                Check(served.KeptHistory is ProviderAccountKeptHistory kept && Holds(kept, typeof(MessengerKeptHistory)), name + ": the kept history");
                // What the host serves over its routers: a read marker and a typing start under the client's own
                // admission, the media preparer and incoming cards, the providers' catch-ups announced in the log, and
                // its journal kept where the layout says.
                Check(served.ReadState is PrivateReadingServerReadState && served.Typing is PrivateReadingServerTyping
                    && ReferenceEquals(served.ComposerActivity, services.GetRequiredService<TypingRouter>()), name + ": the reading ports are not the server's own");
                Check(ReferenceEquals(served.MediaPreparer, services.GetRequiredService<MediaRouter>())
                    && Typed<BackendCaughtUp>(composed.Host) is not null, name + ": the incoming media ports, or the catch-ups");
                Check(Holds(composed.Host.Journal, core.JournalStore), name + ": the journal is not kept in its store");
                // The log runs the providers' feed, and the state says the server returns archived conversations to the
                // inbox.
                Check(Reachable<IRealtimeFeed>(composed.Host.EventLog).Contains(core.ProviderFeed)
                    && composed.Host.StatePublisher.Latest?.State.Limits is { UnarchivesChats: true }, name + ": the log's feed, or the unarchive in the state");
            }
            // What each platform gives.
            var w = windows.Host.Services;
            Check(FeedsAre(windows, ProviderScopes.Google, ProviderScopes.Messenger, ProviderScopes.VoicePrefix, ProviderScopes.Instagram, ProviderScopes.Hermes),
                "the PC's feed: " + string.Join(",", windows.FeedScopes));
            Check((await windows.Admin.StatusAsync()) is { Channel: "windows", Revision: null } && windows.Host.Version == Scratch.Version && Holds(w.KeptHistory!, typeof(MessengerSealedCells))
                && windows.Host.StatePublisher.Latest?.State.Limits is { GoogleAbsent: false, VoiceAbsent: false, InstagramAbsent: false, ChromeOutOfDate: false }
                && w.RemoteSignIn is null && w.MetaRemoteSignIn is null && windows.Restores.Owns(RestoreOnce.Google) && windows.Restores.Owns(RestoreOnce.Voice)
                && windows.Services.GetService<IVideoFrameExtractor>() is not null && Holds(w.Logs!, ServerLogs.Paths(scratch.Windows).Values.First()), "the PC's parts");
            var l = linux.Host.Services;
            Check(FeedsAre(linux, ProviderScopes.Messenger, ProviderScopes.Instagram, ProviderScopes.Hermes), "the Linux feed: " + string.Join(",", linux.FeedScopes));
            Check(Holds(l.KeptHistory!, typeof(HelperKeyFileCells)) && linux.Host.StatePublisher.Latest?.State.Limits is { GoogleAbsent: true, ChromeOutOfDate: false }
                && l.RemoteSignIn is null && linux.Restores.Owns(RestoreOnce.Messenger) && linux.Restores.Owns(RestoreOnce.Instagram) && !linux.Restores.Owns(RestoreOnce.Google)
                && linux.Services.GetRequiredService<IPhotoReencoder>() is SkiaPhotoReencoder && linux.Services.GetRequiredService<IGoogleBrowser>() is UnavailableGoogleBrowser
                && linux.Services.GetService<IVideoFrameExtractor>() is null
                && Holds(linux.Shared, typeof(SealedChatSnoozeStore))
                && Holds(l.Logs!, LinuxServerLogs.Paths(scratch.Linux, scratch.Keys!.HelperFolder).Values.First()), "the Linux parts");
            // Each step of the start timed, in its order, once per server.
            string[] steps = ["registrations", "container", "backends", "feed", "host"];
            lock (lines)
            {
                var timed = lines.Where(line => line.StartsWith("server compose step=", StringComparison.Ordinal)).Select(line => line.Split(' ')[2]["step=".Length..])
                    // The server's own steps (host.first_state, host.rest) are ProtocolServer's, timed within the
                    // composition's last.
                    .Where(step => !step.Contains('.')).ToArray();
                Check(timed.SequenceEqual([.. steps, .. steps]), "the steps: " + string.Join(",", timed));
            }
            Check(scratch.Spawned == 0, "composing started a helper");
        }
        finally { await scratch.DisposeAsync(windows, linux); }
        Console.WriteLine("PASS The PC's server and the Linux image are built by one composition: the same stores where the layout says, host ports, feeds by tag, backup hookup and login locks, and only the platform's own parts differ");
    }

    // Both servers and the sample server are assembled by one step (ProtocolServer.Compose): whatever serves the
    // conversations, the same parts fill the same ports.
    private static async Task OneAssemblyAsync()
    {
        using var scratch = new Scratch();
        var (windows, linux) = scratch.Compose([]);
        var folder = Temporary();
        var sample = await MessageLink.SampleServer.SampleHost.StartAsync(new MessageLink.SampleServer.SampleHostOptions(folder, Port: 0,
            Pace: new MessageLink.SampleServer.SampleProvider.Pace(TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30))));
        try
        {
            foreach (var (name, host, shared) in new[] { ("windows", windows.Host, windows.Shared), ("linux", linux.Host, linux.Shared), ("sample", sample.Server, sample.Shared) })
            {
                var services = host.Services;
                var history = services.WholeHistory;
                // Reads and sends go through the whole history; files and a first message are read back into it.
                Check(history is ConversationHistory && new object?[] { services.Chats, services.Sender, services.Peek, services.Actions, services.History, services.Mutations }.All(port => ReferenceEquals(port, history))
                    && services.ConversationSync is { Persistent: true } sync && Holds(sync, history), name + ": a read or a send goes around the whole history");
                Check(services.Attachments is HistoryReadBack readBack && ReferenceEquals(services.AttachmentBatches, readBack) && ReferenceEquals(services.FirstMessage, readBack),
                    name + ": files or a first message are not read back into the history");
                Check(ReferenceEquals(services.Events, host.EventLog) && ReferenceEquals(services.State, host.StatePublisher) && services.TypingFeed is not null && services.Uploads is not null,
                    name + ": the log, the state, the typing feed or the uploads");
                Check(ReferenceEquals(services.SharedState, shared) && ReferenceEquals(services.Scheduled, host.Scheduled) && services.Imports is ServerStateImport
                    && services.AccountEnded is not null && host.HermesSetup is not null && ReferenceEquals(services.HermesAccount, host.HermesSetup) && services.Repeats is not null && ReferenceEquals(services.Repeats, host.Repeats),
                    name + ": the shared state, the schedule, imports, an account's end, Hermes or repeats");
                // The incoming unarchive in the log's source reads the shared state's merges and Instagram archives, and
                // the rows are filed under the space key.
                Check(Reachable<SharedMergeMembership>(host.EventLog).Any(merges => Reachable<SharedStateStore>(merges, 2).Contains(shared))
                    && Reachable<SharedArchivesHere>(host.EventLog).Any(archives => Reachable<SharedStateStore>(archives, 2).Contains(shared)),
                    name + ": the incoming unarchive does not read the shared merges");
                Check(host.Identity is SpaceIdentity space && Holds(space, shared.Space), name + ": the shared rows are not filed under the space key");
                Check(host.StatePublisher.Latest?.State.Limits is { FiresScheduled: true, Repeats: true }, name + ": the state does not say the server fires scheduled sends and keeps repeats");
            }
            // Each real server loads its schedule as it starts, with no command asked, so a message kept from before a
            // restart fires at its time. The sample's own seed asks a command, which loads it anyway.
            foreach (var (name, host) in new[] { ("windows", windows.Host), ("linux", linux.Host) })
            {
                var engine = Reachable<ScheduledSendEngine>(host.Scheduled).Single();
                await Until(() => Task.FromResult(Field<bool>(engine, "loaded")), name + "'s schedule to load at the start");
            }
        }
        finally
        {
            await sample.DisposeAsync();
            await scratch.DisposeAsync(windows, linux);
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Console.WriteLine("PASS Both servers and the sample server are assembled by one step: the whole history, read-back, log, state, shared state under its space key, unarchive over its merges, schedule and repeats fill the same ports");
    }

    // Every object of this type the owner reaches through its fields and the closures it keeps, through Message Link's own
    // types only: what a composed part was built over.
    private static List<T> Reachable<T>(object owner, int depth = 8)
    {
        var found = new List<T>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<(object Value, int Left)>([(owner, depth)]);
        while (queue.TryDequeue(out var next))
        {
            var (value, left) = next;
            if (!seen.Add(value)) continue;
            if (value is T match) found.Add(match);
            if (left == 0) continue;
            if (value is Delegate { Target: { } target }) { queue.Enqueue((target, left - 1)); continue; }
            var type = value.GetType();
            if (type.Namespace?.StartsWith("MessageLink", StringComparison.Ordinal) != true) continue;
            for (var declared = type; declared is not null; declared = declared.BaseType)
                foreach (var field in declared.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                    if (!field.FieldType.IsValueType && field.GetValue(value) is { } held) queue.Enqueue((held, left - 1));
        }
        return found;
    }

    // A restore step started after the stop has begun starts nothing, on both servers, and the feed stays shut: the
    // slots it never reached are answered skipped, whether the stop came before the added accounts or after the keeper.
    private static async Task StopCheckAsync()
    {
        using var scratch = new Scratch();
        var lines = new List<string>();
        var (windows, linux) = scratch.Compose(lines);
        try
        {
            foreach (var (name, composed) in new[] { ("windows", windows), ("linux", linux) })
            {
                // Stopped before it began: it ends at the added accounts, and a client waiting on it is answered.
                lock (lines) lines.Clear();
                var waiting = composed.Restores.Joined(RestoreOnce.Messenger, new AccountRestore(null, Skipped: true));
                using (var stopped = new CancellationTokenSource())
                {
                    stopped.Cancel();
                    var ended = false;
                    try { await Within(composed.RestoreAsync(stopped.Token, null)); }
                    catch (OperationCanceledException) { ended = true; }
                    Check(ended, name + ": a stopped restore did not end at the added accounts");
                }
                lock (lines) Check(!lines.Any(line => line.StartsWith("server restore provider=", StringComparison.Ordinal)), name + ": a step began after the stop: " + string.Join("|", lines));
                Check(waiting is not null && (await Within(waiting)).Skipped && !Opened(composed), name + ": a client's restore was left waiting, or the feed let go");
                // Stopped as the keeper starts: every step after it says stopped, Google's connect is not begun, the
                // launch's load still ends, and the feed stays shut.
                lock (lines) lines.Clear();
                using var stopping = new CancellationTokenSource();
                var keeper = new Keeper(Note(lines), () => Opened(composed), stopping.Cancel);
                await Within(composed.RestoreAsync(stopping.Token, keeper.Start));
                lock (lines)
                    // Each kind that runs on this server: Google Voice only where it does.
                    foreach (var provider in composed.Restoring)
                        // Without the check, a provider with nothing saved would have said not_saved: the step ran.
                        Check(lines.Count(line => line == $"server restore provider={provider} outcome=stopped") == 1 && !lines.Any(line => line.Contains("not_saved", StringComparison.Ordinal)),
                            name + ": " + provider + " began after the stop: " + string.Join("|", lines));
                Check(keeper.Connects == 0 && keeper.Ended == 1 && !Opened(composed), name + ": Google connected after the stop, the launch's load never ended, or the feed let go");
            }
            Check(scratch.Spawned == 0, "a stopped restore started a helper");
        }
        finally { await scratch.DisposeAsync(windows, linux); }
        Console.WriteLine("PASS On both servers a restore step begun after the stop starts nothing and says stopped, the feed stays shut, and a client's restore is still answered");
    }

    // The start's restore on both servers, through the composed server: the keeper starts before the first accounts'
    // steps, the first Google account's connect holds the keeper's mark and ends the launch's load before the feed is
    // let go, and the feed goes while Messenger's step still waits (here on its lock), rather than after it.
    private static async Task RestoreOrderAsync()
    {
        using var scratch = new Scratch();
        var lines = new List<string>();
        var (windows, linux) = scratch.Compose(lines);
        var pairing = GoogleSessionProfile.SessionPath;
        if (File.Exists(pairing)) throw new Exception("the harness's data root holds a Google pairing");
        try
        {
            foreach (var (name, composed) in new[] { ("windows", windows), ("linux", linux) })
            {
                var google = composed.Restores.Owns(RestoreOnce.Google);
                lock (lines) lines.Clear();
                var keeper = new Keeper(Note(lines), () => Opened(composed));
                var gate = composed.LoginGate(RestoreOnce.Messenger);
                await gate.WaitAsync();
                Task restoring;
                try
                {
                    // A stand-in pairing, so the first Google account's step connects (no helper may start, so it fails).
                    if (google)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(pairing)!);
                        File.WriteAllBytes(pairing, [0]);
                    }
                    restoring = composed.RestoreAsync(CancellationToken.None, google ? keeper.Start : null);
                    await Until(() => Opened(composed), name + "'s feed being let go while Messenger's step waits");
                    Check(!restoring.IsCompleted, name + ": the restore ended while Messenger's step waited");
                }
                finally
                {
                    gate.Release();
                    if (File.Exists(pairing)) File.Delete(pairing);
                }
                await Within(restoring);
                lock (lines)
                {
                    int At(string prefix) => lines.FindIndex(line => line.StartsWith(prefix, StringComparison.Ordinal));
                    Check(At("server restore provider=messenger outcome=") > At("server restore provider=instagram outcome=") && At("server restore provider=instagram outcome=") >= 0,
                        name + ": " + string.Join("|", lines));
                    if (google)
                        Check(At("keeper started") >= 0 && At("connect begun") > At("keeper started") && At("connect ended") > At("connect begun")
                            && At("server restore provider=google outcome=") > At("connect ended") && At("startup load ended") > At("server restore provider=google outcome=")
                            && At("server restore provider=instagram outcome=") > At("keeper started") && !keeper.FeedOpenAtEnd && keeper.Ended == 1,
                            name + ": the keeper, Google's connect or the launch's load out of order: " + string.Join("|", lines));
                }
            }
            Check(scratch.Spawned == 0, "the restore started a helper");
        }
        finally { await scratch.DisposeAsync(windows, linux); }
        Console.WriteLine("PASS On both servers the start's restore starts the keeper first, holds its mark for the first Google account's connect and ends the launch's load before the feed goes, and lets the feed go without waiting for Messenger and Instagram");
    }

    private static Action<string> Note(List<string> lines) => line => { lock (lines) lines.Add(line); };

    // Whether the composed server has let its feed go: the providers' gate, and Google's within it where Google runs.
    private static bool Opened(ComposedServer composed)
    {
        var gate = (GatedRealtimeFeed)Typed<IRealtimeFeed>(composed.Core.ProviderFeed)!;
        return Typed<TaskCompletionSource>(gate)!.Task.IsCompleted && (Typed<GatedRealtimeFeed>(gate) is not { } google || Typed<TaskCompletionSource>(google)!.Task.IsCompleted);
    }

    // Whether every feed but Google's own has gone: the providers' gate.
    private static bool Passive(ComposedServer composed) =>
        Typed<TaskCompletionSource>((GatedRealtimeFeed)Typed<IRealtimeFeed>(composed.Core.ProviderFeed)!)!.Task.IsCompleted;

    // Whether Google's own gate has let its feed go; never where Google doesn't run.
    private static bool GoogleGone(ComposedServer composed) =>
        Typed<GatedRealtimeFeed>((GatedRealtimeFeed)Typed<IRealtimeFeed>(composed.Core.ProviderFeed)!) is { } google && Typed<TaskCompletionSource>(google)!.Task.IsCompleted;

    // Whether two holds are let go by one gate.
    private static bool SameGate(GatedRealtimeFeed one, GatedRealtimeFeed other) => ReferenceEquals(Typed<TaskCompletionSource>(one), Typed<TaskCompletionSource>(other));

    // Google's sign-in keeper as the restore sees it, noting what it is asked in the restore's own log.
    private sealed class Keeper(Action<string> note, Func<bool> feedOpen, Action? starting = null) : IStartupSignIn
    {
        public int Connects, Ended;
        public bool FeedOpenAtEnd;
        public IStartupSignIn Start()
        {
            starting?.Invoke();
            note("keeper started");
            return this;
        }
        public IDisposable? BeginConnect()
        {
            Interlocked.Increment(ref Connects);
            note("connect begun");
            return new Lease(() => note("connect ended"));
        }
        public void EndStartupLoad()
        {
            FeedOpenAtEnd = feedOpen();
            Interlocked.Increment(ref Ended);
            note("startup load ended");
        }
    }

    private sealed class Lease(Action ended) : IDisposable
    {
        public void Dispose() => ended();
    }

    // Each provider's step goes through the server's one slot for it, so a client's restore of it is answered with the
    // server's own result, not skipped.
    private static async Task SlotsAsync()
    {
        using var scratch = new Scratch();
        var lines = new List<string>();
        var (windows, linux) = scratch.Compose(lines);
        try
        {
            foreach (var (name, composed) in new[] { ("windows", windows), ("linux", linux) })
            {
                lock (lines) lines.Clear();
                // Nothing saved: Google is not connected, and Google and Voice run where the platform restores them (the
                // Linux image without Google has no slot for either).
                var google = composed.Restores.Owns(RestoreOnce.Google);
                await Within(composed.RestoreAsync(CancellationToken.None, google ? new Keeper(_ => { }, () => false).Start : null));
                lock (lines)
                    Check(lines.Contains("server restore provider=messenger outcome=not_saved") && lines.Contains("server restore provider=instagram outcome=not_saved")
                        && lines.Contains("server restore provider=google outcome=not_saved") == google, name + ": " + string.Join("|", lines));
                Check((await Within(composed.Restores.Joined(RestoreOnce.Messenger, new AccountRestore(1))!)).Skipped
                    && (await Within(composed.Restores.Joined(RestoreOnce.Instagram, new AccountRestore(1))!)).Skipped, name + ": Messenger's or Instagram's restore went round its slot");
                if (name == "windows")
                    Check(await Within(composed.Restores.Joined(RestoreOnce.Google, "skipped")!) == "not_saved"
                        && await Within(composed.Restores.Joined<IReadOnlyList<string>>(RestoreOnce.Voice, ["skipped"])!) is { Count: 0 }, name + ": Google's or Voice's restore went round its slot");
            }
            Check(scratch.Spawned == 0, "the restore started a helper");
        }
        finally { await scratch.DisposeAsync(windows, linux); }
        Console.WriteLine("PASS On both servers each provider's restore step goes through the host's one slot for it, so a client's restore is answered with the host's own result");
    }

    // On both servers the start's restore of Messenger or Instagram and a removal of it on the server's page take the
    // one lock: neither runs while the other holds it.
    private static async Task LoginLockAsync()
    {
        using var scratch = new Scratch();
        var lines = new List<string>();
        // No restore slots, so each round runs the steps again rather than answering with the first round's result.
        var (windows, linux) = scratch.Compose(lines, restore: false);
        try
        {
            foreach (var (name, composed) in new[] { ("windows", windows), ("linux", linux) })
            {
                Check(!composed.Services.GetRequiredService<IMessengerAccount>().State.Saved && !composed.Services.GetRequiredService<IInstagramAccount>().State.Saved,
                    name + ": the harness's data root holds a saved session");
                foreach (var (provider, page) in new[] { (RestoreOnce.Messenger, ServerAccountProviders.Messenger), (RestoreOnce.Instagram, ServerAccountProviders.Instagram) })
                {
                    lock (lines) lines.Clear();
                    var gate = composed.LoginGate(provider);
                    // A removal holds the lock: the restore waits for it.
                    await gate.WaitAsync();
                    var restoring = composed.RestoreAsync(CancellationToken.None, null);
                    // Fixed: a restore blocked on the lock gives no signal; it only logs nothing.
                    await Task.Delay(50);
                    lock (lines) Check(!lines.Any(line => line.StartsWith($"server restore provider={provider} ", StringComparison.Ordinal)), name + ": the restore of " + provider + " went past a removal");
                    // And a removal on the page waits for whoever holds it, here a restore in progress.
                    var removing = composed.Admin.RemoveAccountAsync(page, null);
                    // Fixed: a removal blocked on the lock gives no signal; it only does not finish.
                    await Task.Delay(30);
                    Check(!removing.IsCompleted, name + ": the page's removal of " + provider + " went past the restore's lock");
                    gate.Release();
                    await Within(restoring);
                    Check(!(await Within(removing)).Removed && gate.CurrentCount == 1, name + ": the lock was kept, or something was removed");
                    lock (lines) Check(lines.Contains($"server restore provider={provider} outcome=not_saved"), name + ": " + string.Join("|", lines));
                }
                // The restore of one does not wait for the other's lock.
                var held = composed.LoginGate(RestoreOnce.Messenger);
                await held.WaitAsync();
                try
                {
                    var removal = composed.Admin.RemoveAccountAsync(ServerAccountProviders.Instagram, null);
                    Check(!(await Within(removal)).Removed, name + ": Instagram's removal waited on Messenger's lock");
                }
                finally { held.Release(); }
            }
            Check(scratch.Spawned == 0, "the restore started a helper");
        }
        finally { await scratch.DisposeAsync(windows, linux); }
        Console.WriteLine("PASS On both servers the start's restore of Messenger or Instagram and its removal on the server's page wait for each other, one provider's lock at a time");
    }

    // Two data roots, the PC's and the Linux image's, composed with no helper allowed to start.
    private sealed class Scratch : IDisposable
    {
        public const string Version = "9.9.9";
        private readonly Func<string, bool>? allowed = MessageLink.App.Services.Helpers.HelperConnection.Allowed;
        private readonly Action? afterSpawn = MessageLink.App.Services.Helpers.HelperConnection.AfterSpawn;
        private int spawned;
        public readonly string Windows = Temporary(), Linux = Temporary(), KeysRoot = Temporary();
        public LinuxServerKeys? Keys;
        public int Spawned => Volatile.Read(ref spawned);

        public Scratch()
        {
            MessageLink.App.Services.Helpers.HelperConnection.Allowed = _ => false;
            MessageLink.App.Services.Helpers.HelperConnection.AfterSpawn = () => Interlocked.Increment(ref spawned);
        }

        public (ComposedServer Windows, ComposedServer Linux) Compose(List<string> lines, bool restore = true)
        {
            void Log(string line) { lock (lines) lines.Add(line); }
            var (keys, refusal) = LinuxServerKeys.Prepare(Linux, KeysRoot, _ => { });
            Check(keys is not null, "keys: " + refusal);
            Keys = keys;
            // The PC's parts, where Windows' own cannot run here: a key file's protector for DPAPI, the Linux
            // re-encoder for Windows imaging, a browser that says it cannot for WebView2, keepers that run where they are
            // posted for its STA thread, sealed snooze files for its protected ones. Its administration, helper cells,
            // logs and layout are its own.
            var protector = new FileKeyStateProtector(keys!.StateKey);
            var platform = new ServerPlatform(protector, new SkiaPhotoReencoder(), new UnavailableGoogleBrowser(), new InlineKeepers(), new MessengerSealedCells(),
                ServerAdminHost.Windows(DateTimeOffset.UtcNow), ServerFeeds.All, restore ? RestoreOnce.ForAll() : RestoreOnce.None,
                new SealedChatSnoozeStore(Path.Combine(Windows, SealedChatSnoozeStore.FolderName), protector), new ServerLogFiles(ServerLogs.Paths(Windows)), Version, () => null, Log)
            { VideoFrames = new NoFrames() };
            var windows = ServerComposition.Compose(ServerLayout.Windows(Windows), platform);
            return (windows, LinuxServerStartup.Compose(Linux, keys, Log, restore));
        }

        public async Task DisposeAsync(ComposedServer windows, ComposedServer linux)
        {
            foreach (var composed in new[] { windows, linux })
            {
                composed.EndRestores();
                composed.Host.Dispose();
                await composed.Services.DisposeAsync();
            }
        }

        public void Dispose()
        {
            MessageLink.App.Services.Helpers.HelperConnection.Allowed = allowed;
            MessageLink.App.Services.Helpers.HelperConnection.AfterSpawn = afterSpawn;
            foreach (var folder in new[] { Windows, Linux, KeysRoot })
                try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // The STA thread's stand-in: a keeper's decision runs where it is posted.
    private sealed class InlineKeepers : IServerKeepers
    {
        public bool PostFirst(Action work) { work(); return true; }
        public bool PostAdded(Action work) { work(); return true; }
        public void FirstStarted(GoogleMessagesBackend account, CancellationToken stop) { }
        public void AddedStarting(ProviderAccounts.Account account, CancellationToken stop) { }
        public Task StopAsync() => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class NoFrames : IVideoFrameExtractor
    {
        public Task<byte[]?> ExtractJpegAsync(byte[] video, string mimeType, int longEdge, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
    }

    // Whether the object keeps the value in one of its own fields (a constructor's parameter included): where a store
    // was opened, what a router reads.
    internal static bool Holds(object owner, object expected)
    {
        for (var type = owner.GetType(); type is not null; type = type.BaseType)
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var value = field.GetValue(owner);
                if (ReferenceEquals(value, expected) || value is string text && expected is string wanted && text == wanted) return true;
                if (expected is Type kind && kind.IsInstanceOfType(value)) return true;
                if (value is System.Collections.IDictionary map && map.Values.Cast<object?>().Any(item => Equals(item, expected))) return true;
                // What a closure the object keeps was given, alone or in a list (the snoozes' files, taken in by the
                // shared state at its first use).
                if (Closes(value, expected)) return true;
                if (value is System.Collections.IEnumerable items and not string)
                    foreach (var item in items)
                        if (item is System.Runtime.CompilerServices.ITuple tuple && Enumerable.Range(0, tuple.Length).Any(index => Closes(tuple[index], expected))) return true;
            }
        return false;
    }

    private static bool Closes(object? value, object expected) =>
        value is Delegate { Target: { } target } && target.GetType().IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute)) && Holds(target, expected);

    /// <summary> Whether the composed server's feed runs exactly these scopes, each from its own service: the first
    /// Google Messages, Messenger and Instagram accounts' through the account set (Google's behind Google's own gate, the
    /// others' behind the gate Voice's and Hermes' are behind), and Voice's and Hermes' in the composite, in this order.
    /// Read from the feeds themselves, not from what the composition says it made.
    /// </summary>
    internal static bool FeedsAre(ComposedServer composed, params string[] scopes)
    {
        var feed = composed.Core.ProviderFeed;
        if (Typed<IRealtimeFeed>(feed) is not GatedRealtimeFeed held || Typed<Func<ProviderAccounts.Account, IRealtimeFeed, IRealtimeFeed?>>(feed) is not { } hold
            || Typed<IRealtimeFeed>(held) is not MessageLink.App.Services.Messenger.CompositeRealtimeFeed composite
            || Typed<(string Scope, IRealtimeFeed Feed)[]>(composite) is not { } entries) return false;
        var services = composed.Services;
        var connecting = Typed<GatedRealtimeFeed>(held);
        object Expected(string scope) => scope switch
        {
            ProviderScopes.VoicePrefix => services.GetRequiredService<MessageLink.App.Services.GoogleVoice.GoogleVoiceBackend>(),
            ProviderScopes.Hermes => services.GetRequiredService<MessageLink.App.Services.Hermes.HermesBackend>(),
            _ => new object(),
        };
        string[] accounts = [ProviderScopes.Google, ProviderScopes.Messenger, ProviderScopes.Instagram];
        bool Fed(string scope)
        {
            var account = services.GetRequiredService<ProviderAccounts>().Of(ConnectionScope.Parse(scope)!)!;
            IRealtimeFeed own = (IRealtimeFeed?)account.GoogleOf() ?? (IRealtimeFeed?)account.MessengerOf() ?? account.InstagramOf()!;
            return hold(account, own) is GatedRealtimeFeed gated && ReferenceEquals(Typed<IRealtimeFeed>(gated), own)
                && (scope == ProviderScopes.Google ? connecting is not null && SameGate(gated, connecting) : SameGate(gated, held));
        }
        return entries.Select(entry => entry.Scope).SequenceEqual(scopes.Except(accounts)) && composed.FeedScopes.SequenceEqual(scopes)
            && entries.All(entry => ReferenceEquals(entry.Feed, Expected(entry.Scope))) && accounts.All(scope => scopes.Contains(scope) == Fed(scope));
    }

    // Google's gate asks for a saved pairing each time: false with none, true once one is there (a stand-in file at the
    // pairing's path, removed after).
    private static bool RunsOnlyWhenPaired(Func<bool> runs)
    {
        var path = GoogleSessionProfile.SessionPath;
        if (File.Exists(path)) throw new Exception("the harness's data root holds a Google pairing");
        var unpaired = runs();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [0]);
        try { return !unpaired && runs(); }
        finally { File.Delete(path); }
    }

    // The one field of exactly this type (a constructor's parameter included), or default.
    internal static T? Typed<T>(object owner) where T : class =>
        owner.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).SingleOrDefault(field => field.FieldType == typeof(T))?.GetValue(owner) as T;

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static string Temporary()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-composition-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Check(bool condition, string what = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Server composition regression at ServerCompositionChecks.cs:{line}: {what}"); }
}
