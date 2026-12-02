using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server.Linux;

// messages-server --reset-space, a fresh start: the shared state is removed on a typed word, while the server is
// stopped, and nothing else of the data folder is touched. Scratch folders only.
internal static class SpaceResetChecks
{
    public static async Task RunAsync()
    {
        Refusals();
        await RemovesOnlyTheSpaceAsync();
        await FreshStartTakesTheMoveAsync();
        await PartialAsync();
        await KeepsRetiredAsync();
        await WaitingSendsAsync();
        UnknownArguments();
        Wiring();
    }

    // The shared state holds a message somebody asked the server to send: a reset would throw it away, so it waits
    // until it is sent, cancelled or dismissed.
    private static async Task WaitingSendsAsync()
    {
        using var root = new Root();
        var store = new SharedStateStore(root.In("Server", SharedStateStore.FileName), new StateImportChecks.Protector());
        store.AttachSpace(null, new StateImportChecks.Live("local:unpaired"));
        string Key(string category, string id) => SharedCategories.KeyOf(NotificationIdentity.ProfileOf("local:unpaired")!, category, id);
        // Nothing yet: the real count is zero and the reset goes ahead (the real counter, on a real database).
        await store.PutAsync(new StatePutParams("x", [new SharedWrite(SharedCategories.KeyOf(NotificationIdentity.ProfileOf("local:unpaired")!, "preferences", "quick-replies"), StateImportChecks.Json("[]"))]));
        Check(SharedStateStore.LiveSends(root.Path) is (0, 0), "an empty schedule was counted");
        await store.WriteOwnBatchAsync([(Key("scheduled", "a"), "{\"Id\":\"a\"}"u8.ToArray()), (Key("scheduled", "b"), "{\"Id\":\"b\"}"u8.ToArray()), (Key("refused", "o"), "{\"Id\":\"o\"}"u8.ToArray())]);
        Check(SharedStateStore.LiveSends(root.Path) is (2, 1), "waiting sends were not counted");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var before = root.Digests();
        var output = new StringWriter();
        var refused = SpaceReset.Run(root.Path, ServerLease.TryAcquire, true, new StringReader("RESET\n"), output);
        Check(refused is { ExitCode: 3, Reason: "sends_waiting", Removed: 0 } && root.Digests().SequenceEqual(before), refused.ToString());
        Check(output.ToString().Contains("2 scheduled messages and 1 send that may not have gone through", StringComparison.Ordinal) && !output.ToString().Contains("Type RESET", StringComparison.Ordinal),
            output.ToString());
        // Sent or cancelled: gone from the live rows, and the reset runs.
        await store.WriteOwnBatchAsync([(Key("scheduled", "a"), null), (Key("scheduled", "b"), null), (Key("refused", "o"), null)]);
        Check(SharedStateStore.LiveSends(root.Path) is (0, 0));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Check(SpaceReset.Run(root.Path, ServerLease.TryAcquire, true, new StringReader("RESET\n"), new StringWriter()) is { ExitCode: 0, Word: SpaceReset.Done }, "a clean schedule was refused");
        // A shared.db that cannot be read cannot be checked: refused, and the way out is said.
        using var damaged = new Root();
        File.WriteAllText(damaged.In("Server", SharedStateStore.FileName), "not a database");
        var unreadable = new StringWriter();
        var broken = SpaceReset.Run(damaged.Path, ServerLease.TryAcquire, true, new StringReader("RESET\n"), unreadable);
        Check(broken is { ExitCode: 3, Reason: "unreadable" } && File.Exists(damaged.In("Server", SharedStateStore.FileName)) && unreadable.ToString().Contains("by hand", StringComparison.Ordinal), broken.ToString());
        Console.WriteLine("PASS --reset-space refuses while the shared state holds a scheduled message or a send that may not have gone through (naming how many, before it asks anything), and when the database cannot be read to check");
    }

    // A typo for the reset must not start a full server that connects the accounts: the server reads three arguments
    // and rejects the rest.
    private static void UnknownArguments()
    {
        foreach (var bad in new[] { "--reset-spce", "--reset", "reset-space", "--RESET-SPACE", "-reset-space", "--restore=1", "--help", "" })
            Check(LinuxServerOptions.Problem([bad]) is not null, "'" + bad + "' was accepted");
        Check(LinuxServerOptions.Problem(["--reset-spce"])!.Contains("--reset-spce", StringComparison.Ordinal) == false, "the sentence echoes the argument");
        Check(LinuxServerOptions.Problem(["--restore", "--typo"]) is not null && LinuxServerOptions.Problem(["--reset-space", "--restore"]) is not null, "a reset ran beside another argument");
        Check(LinuxServerOptions.Problem([]) is null && LinuxServerOptions.Problem(["--restore"]) is null && LinuxServerOptions.Problem(["--restore", "--pair"]) is null && LinuxServerOptions.Problem(["--reset-space"]) is null);
        var source = File.ReadAllText(Path.Combine(TestKit.AppSourceRoot(), "src", "MessageLink.Server.Linux", "Program.cs"));
        Check(source.IndexOf("LinuxServerOptions.Problem(args)", StringComparison.Ordinal) is var at and > 0 && at < source.IndexOf("LinuxServerOptions.Parse(args", StringComparison.Ordinal), "the arguments are checked after they are used");
        Console.WriteLine("PASS messages-server rejects an argument it does not know (a typo of --reset-space included) before it reads, writes or connects anything, and --reset-space takes no other");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SpaceResetChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private sealed class Root : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-reset-" + Guid.NewGuid().ToString("N"));
        public Root() => Directory.CreateDirectory(System.IO.Path.Combine(Path, "Server"));
        public string In(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);
        public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(Path, true); } catch (IOException) { } }

        /// <summary>The space's four files and a data folder full of what must survive: every file with its
        /// digest.</summary>
        public Dictionary<string, string> Populate()
        {
            foreach (var file in SpaceReset.Files) File.WriteAllText(In(file), "SPACE-" + file);
            foreach (var other in new[]
            {
                "devices.json", "host.lock", "app.log", "server.log", Path_("Server", "journal.protected"), Path_("Server", "remote.token"), Path_("Server", "snoozes.imported"),
                Path_("Server", "space.protected.deadbeef.tmp"), Path_("Server", "uploads", "x.upload"), Path_("Server", "shared.db.bak"), Path_("Messenger", "messages.db"),
                Path_("GoogleMessagesSpike", "session.protected"), Path_("ChatSnoozes-v1", "AA.protected"), "state.db", "state.db-wal",
            })
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(In(other))!);
                File.WriteAllText(In(other), "KEEP-" + other);
            }
            return Digests();
        }

        private static string Path_(params string[] parts) => System.IO.Path.Combine(parts);

        // Not host.lock, which a running server (or a reset) holds open with no sharing; whether it is untouched is
        // read where it can be.
        public Dictionary<string, string> Digests() => Directory.GetFiles(Path, "*", SearchOption.AllDirectories)
            .Where(file => System.IO.Path.GetFileName(file) != "host.lock")
            .ToDictionary(file => System.IO.Path.GetRelativePath(Path, file), file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))), StringComparer.Ordinal);
    }

    // The fixtures hold plain files in place of a database, so the count of waiting sends is the test's unless it asks
    // for the real one (RealSends).
    private static SpaceReset.Outcome Run(Root root, string typed, bool interactive = true, Func<string, ServerLease?>? acquire = null, StringWriter? output = null,
        Func<string, (int Scheduled, int Unsettled)?>? sends = null, Func<string, IReadOnlyList<(string Id, long At)>?>? retired = null) =>
        SpaceReset.Run(root.Path, acquire ?? ServerLease.TryAcquire, interactive, new StringReader(typed), output ?? new StringWriter(), sends ?? (_ => (0, 0)), retired ?? (_ => []));

    // Without the word, without a person, or with a server running, nothing is touched.
    private static void Refusals()
    {
        using var root = new Root();
        var before = root.Populate();
        foreach (var typed in new[] { "", "reset\n", "RESET please\n", "yes\n", "R\n", "RESET RESET\n", "RESe T\n", "\n" })
        {
            var output = new StringWriter();
            var outcome = Run(root, typed, output: output);
            Check(outcome is { ExitCode: 3, Word: SpaceReset.Refused, Reason: "not_confirmed", Removed: 0 } && root.Digests().SequenceEqual(before), $"'{typed.Trim()}' reset the space");
            Check(output.ToString().Contains("Nothing was changed.", StringComparison.Ordinal));
        }
        // No terminal (docker run without -t, or a pipe): the word cannot be a person's.
        var piped = Run(root, "RESET\n", interactive: false);
        Check(piped is { ExitCode: 3, Reason: "not_interactive" } && root.Digests().SequenceEqual(before), "a piped RESET reset the space");
        // A running server holds the lease.
        using (var server = ServerLease.TryAcquire(root.Path))
        {
            Check(server is not null);
            var output = new StringWriter();
            var running = Run(root, "RESET\n", output: output);
            Check(running is { ExitCode: 3, Reason: "server_running" } && root.Digests().SequenceEqual(before) && output.ToString().Contains("is running", StringComparison.Ordinal), "a reset ran beside a running server");
            Check(!output.ToString().Contains("Type RESET", StringComparison.Ordinal), "a running server was asked to confirm");
        }
        // A lease that cannot be taken at all is a refusal too.
        var broken = Run(root, "RESET\n", acquire: _ => throw new UnauthorizedAccessException());
        Check(broken is { ExitCode: 3, Reason: "lease" } && root.Digests().SequenceEqual(before));
        Console.WriteLine("PASS --reset-space asks for the word RESET exactly, a terminal and a stopped server, and refuses everything else with the data folder byte for byte as it was");
    }

    private static async Task RemovesOnlyTheSpaceAsync()
    {
        using var root = new Root();
        var before = root.Populate();
        var output = new StringWriter();
        var outcome = Run(root, "  RESET  \r\n", output: output);
        Check(outcome is { ExitCode: 0, Word: SpaceReset.Done, Removed: 4 }, outcome.ToString());
        var after = root.Digests();
        var gone = before.Keys.Except(after.Keys).Order().ToArray();
        var database = Path.Combine("Server", "shared.db");
        Check(gone.SequenceEqual(SpaceReset.Files.Where(file => file != database).Order()), "removed: " + string.Join(", ", gone));
        // The database is replaced by an empty one, not removed.
        Check(after.ContainsKey(database) && after[database] != before[database] && new FileInfo(root.In(database)).Length > 0, "the database was not replaced");
        Check(after.Keys.Where(key => key != database).All(key => before[key] == after[key]) && after.Count == before.Count - 3, "something else changed");
        Check(SpaceReset.Files.Count == 4 && SpaceReset.Files.All(file => file.StartsWith("Server" + Path.DirectorySeparatorChar, StringComparison.Ordinal)));
        Check(SpaceReset.Files.Contains(Path.Combine("Server", "shared.db")) && SpaceReset.Files.Contains(Path.Combine("Server", "shared.db-wal"))
            && SpaceReset.Files.Contains(Path.Combine("Server", "shared.db-shm")) && SpaceReset.Files.Contains(Path.Combine("Server", "space.protected")));
        Check(!File.Exists(Path.Combine(root.Path, "host.lock")) || File.ReadAllText(Path.Combine(root.Path, "host.lock")) == "KEEP-host.lock", "the lock file changed");
        Check(output.ToString().Contains("Type RESET to remove them", StringComparison.Ordinal) && output.ToString().Contains("Done.", StringComparison.Ordinal));
        Check(SpaceReset.LogLine(outcome) == "space reset outcome=done reason=none files=4");
        // Again: the empty database is replaced by another empty one (a new epoch), and nothing else is touched.
        var again = Run(root, "RESET\n");
        var afterAgain = root.Digests();
        Check(again is { ExitCode: 0, Word: SpaceReset.Done, Removed: 1 } && afterAgain.Keys.Order().SequenceEqual(after.Keys.Order()) && afterAgain.Where(pair => pair.Key != database).All(pair => after[pair.Key] == pair.Value), "a second reset changed something else");
        // With no database at all there is nothing to remove or to make.
        File.Delete(root.In(database));
        var empty = Run(root, "RESET\n");
        Check(empty is { ExitCode: 0, Word: SpaceReset.Done, Removed: 0 } && !File.Exists(root.In(database)), "a reset with nothing there made a database");
        // The lease is let go: the server can start.
        using (var next = ServerLease.TryAcquire(root.Path)) Check(next is not null, "the reset kept the lease");
        await Task.CompletedTask;
        Console.WriteLine("PASS Typing RESET removes shared.db (with -wal and -shm) and space.protected and nothing else, once or when there is nothing to remove, and lets the lease go");
    }

    // The point of it: a server that was used refuses a PC's move, and after the reset the move is taken.
    private static async Task FreshStartTakesTheMoveAsync()
    {
        using var root = new Root();
        const string Own = "local:unpaired";
        var lines = new StateImportChecks.Lines();
        string Shared() => root.In("Server", SharedStateStore.FileName);
        async Task<(SharedStateStore Store, string Epoch)> OpenAsync()
        {
            var store = new SharedStateStore(Shared(), new StateImportChecks.Protector(), lines.Add);
            store.AttachSpace(null, new StateImportChecks.Live(Own));
            return (store, (await store.SyncAsync(new StateSyncParams())).Epoch);
        }
        var (used, epoch) = await OpenAsync();
        // The server was used under its own key: its first row pinned it.
        await used.PutAsync(new StatePutParams("used", [new SharedWrite(SharedCategories.KeyOf(NotificationIdentity.ProfileOf(Own)!, "preferences", "quick-replies"), StateImportChecks.Json("[\"x\"]"))]));
        var bundle = StateImportChecks.Bundle();
        Check((await used.ImportBundleAsync(bundle)).Status == StateImportStatuses.SpaceMismatch, "a used server took a PC's key");
        Check(File.Exists(root.In("Server", SharedSpace.FileName)));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        Check(Run(root, "RESET\n", retired: SharedStateStore.RetiredRows).ExitCode == 0 && File.Exists(Shared()) && !File.Exists(root.In("Server", SharedSpace.FileName)));
        var (fresh, newEpoch) = await OpenAsync();
        Check(newEpoch != epoch, "the space kept its epoch: a replica of the old one would not start again");
        var taken = await fresh.ImportBundleAsync(bundle);
        Check(taken.Status == StateImportStatuses.Done && taken.Added == bundle.Rows.Count && taken.Pinned && lines.Count("^space key pinned via=import$") == 1, "the move was not taken after the reset: " + taken.Status);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Console.WriteLine("PASS After --reset-space a server that was used under its own key is a new space (a new epoch) and adopts the PC's key at the move, which it refused before");
    }

    // A file that stays stops the run before the database is replaced and before the key goes, so nothing is half done:
    // the old rows keep their retired list.
    private static async Task PartialAsync()
    {
        using var root = new Root();
        const string Own = "local:unpaired";
        var store = new SharedStateStore(root.In("Server", SharedStateStore.FileName), new StateImportChecks.Protector());
        store.AttachSpace(null, new StateImportChecks.Live(Own));
        await store.PutAsync(new StatePutParams("x", [new SharedWrite(SharedCategories.KeyOf(NotificationIdentity.ProfileOf(Own)!, "preferences", "quick-replies"), StateImportChecks.Json("[]"))]));
        await store.RetireAsync(["gone-1"]);
        var held = SharedStateStore.RetiredRows(root.Path);
        Check(held is [{ }]);
        File.WriteAllText(root.In("Server", "space.protected"), "KEY");
        File.WriteAllText(root.In("Server", "shared.db-wal"), "WAL");
        var database = File.ReadAllBytes(root.In("Server", "shared.db"));
        using (new FileStream(root.In("Server", "shared.db-wal"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var output = new StringWriter();
            var outcome = Run(root, "RESET\n", output: output, retired: _ => held);
            Check(outcome is { ExitCode: 3, Word: SpaceReset.Failed, Reason: "files", Removed: 0 }, outcome.ToString());
            Check(File.ReadAllBytes(root.In("Server", "shared.db")).SequenceEqual(database) && File.ReadAllText(root.In("Server", "space.protected")) == "KEY"
                && !File.Exists(root.In("Server", "shared.db.new")), "a reset that stopped changed something");
            Check(output.ToString().Contains("not finished", StringComparison.Ordinal));
        }
        Check(Run(root, "RESET\n", retired: _ => held).ExitCode == 0 && SpaceReset.Files.Where(file => !file.EndsWith("shared.db", StringComparison.Ordinal)).All(file => !File.Exists(root.In(file))), "a second run did not finish it");
        Check(await store.IsRetiredAsync("gone-1"), "the retired id was lost across the interrupted run");
        Console.WriteLine("PASS A reset that cannot remove a file stops with the old database, its retired ids and the key untouched and says it is not finished, and running it again finishes it");
    }

    // The new space has no rows and no key but keeps what the server let go of for good, so a create replayed from a
    // device that never saw its answer is still refused.
    private static async Task KeepsRetiredAsync()
    {
        using var root = new Root();
        const string Own = "local:unpaired";
        var store = new SharedStateStore(root.In("Server", SharedStateStore.FileName), new StateImportChecks.Protector());
        store.AttachSpace(null, new StateImportChecks.Live(Own));
        string Key(string category, string id) => SharedCategories.KeyOf(NotificationIdentity.ProfileOf(Own)!, category, id);
        await store.PutAsync(new StatePutParams("x", [new SharedWrite(Key("preferences", "quick-replies"), StateImportChecks.Json("[\"x\"]"))]));
        var epoch = (await store.SyncAsync(new StateSyncParams())).Epoch;
        await store.WriteOwnBatchAsync([(Key("scheduled", "a"), "{\"Id\":\"a\"}"u8.ToArray())], pin: true, makes: ["a"]);
        await store.WriteOwnBatchAsync([(Key("scheduled", "a"), null)], retire: ["a"]);
        await store.RetireAsync(["never-made"]);
        Check(await store.IsRetiredAsync("a") && await store.IsRetiredAsync("never-made"));
        var outcome = SpaceReset.Run(root.Path, ServerLease.TryAcquire, true, new StringReader("RESET\n"), new StringWriter());
        Check(outcome is { ExitCode: 0, Word: SpaceReset.Done, Removed: 2 }, outcome.ToString());
        var next = new SharedStateStore(root.In("Server", SharedStateStore.FileName), new StateImportChecks.Protector());
        next.AttachSpace(null, new StateImportChecks.Live(Own));
        var synced = await next.SyncAsync(new StateSyncParams());
        Check(synced.Epoch != epoch && synced.Rows.Count == 0 && !File.Exists(root.In("Server", SharedSpace.FileName)), "the space was not started again");
        Check(await next.IsRetiredAsync("a") && await next.IsRetiredAsync("never-made") && !await next.IsRetiredAsync("other"), "the retired ids did not survive the reset");
        var refused = false;
        try { await next.WriteOwnBatchAsync([(Key("scheduled", "a"), "{\"Id\":\"a\"}"u8.ToArray())], pin: true, makes: ["a"]); }
        catch (RetiredIdException) { refused = true; }
        Check(refused, "a create for a retired id was kept in the new space");
        Check(SharedStateStore.LiveSends(root.Path) is (0, 0));

        // A retired id still in the write-ahead log (another connection open, so it was never folded in) is folded into
        // the database before it is read: the reset deletes the -wal next, and a reset that stops after that must not
        // have lost it.
        using var walRoot = new Root();
        var walFile = walRoot.In("Server", SharedStateStore.FileName);
        using (var writer = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = walFile, Pooling = false }.ToString()))
        {
            writer.Open();
            using (var command = writer.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE retired (id TEXT PRIMARY KEY, at INTEGER NOT NULL); INSERT INTO retired VALUES('in-the-log', 1);";
                command.ExecuteNonQuery();
            }
            Check(new FileInfo(walFile + "-wal").Length > 0, "the setup: the retired id should be in the log");
            var retired = SharedStateStore.RetiredRows(walRoot.Path);
            Check(retired is [("in-the-log", 1)] && new FileInfo(walFile + "-wal").Length == 0, "the log was not folded into the database before the reset reads it");
        }
        Console.WriteLine("PASS --reset-space starts the space again (a new epoch, no rows, no key) and keeps the retired ids, so a replayed create is still refused; ids still in the write-ahead log are folded in first");
    }

    private static void Wiring()
    {
        var source = File.ReadAllText(Path.Combine(TestKit.AppSourceRoot(), "src", "MessageLink.Server.Linux", "Program.cs"));
        var reset = source.IndexOf("if (args.Contains(SpaceReset.Argument)) return ResetSpace(root);", StringComparison.Ordinal);
        Check(reset > 0, "Program does not run the reset");
        foreach (var later in new[] { "ServerLease.TryAcquire(root)", "AppLog.UseFile", "LinuxServerKeys.Prepare", "RunMarker.Begin", "new LinuxServerRun" })
            Check(reset < source.IndexOf(later, StringComparison.Ordinal), "the reset comes after " + later);
        var script = File.ReadAllText(Path.Combine(TestKit.AppSourceRoot(), "docker", "messages-server", "install-unraid.sh"));
        Check(script.Contains("--reset-space", StringComparison.Ordinal) && script.Contains("RESET", StringComparison.Ordinal), "the installer does not say how to reset");
        var readme = File.ReadAllText(Path.Combine(TestKit.AppSourceRoot(), "docker", "messages-server", "README.md"));
        Check(readme.Contains("docker run --rm -it", StringComparison.Ordinal) && readme.Contains("--reset-space", StringComparison.Ordinal));
        // The reset runs from the image the container itself runs, with no network, and the person is told to keep
        // every other device closed until the move is done.
        foreach (var text in new[] { readme, script })
            Check(text.Contains("--network none", StringComparison.Ordinal) && text.Contains("docker inspect -f '{{.Config.Image}}'", StringComparison.Ordinal)
                && text.Contains("other device", StringComparison.Ordinal) && !text.Contains("messages-server:local --reset-space", StringComparison.Ordinal), "the reset command or its warning");
        // Nothing here builds an image or touches Docker.
        var code = File.ReadAllText(Path.Combine(TestKit.AppSourceRoot(), "src", "MessageLink.Server.Linux", "SpaceReset.cs"));
        Check(!Regex.IsMatch(code, @"AppLog|Process\.Start|Console\.", RegexOptions.None), "the reset logs through the server's log or runs a process");
        Console.WriteLine("PASS The reset is its own run, before the server takes its lease, log, keys or helpers, and the installer and the README say how to run it");
    }
}
