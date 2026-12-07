using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static ProtocolTransportChecks;

// The space key: a server's shared state is filed under the key pinned in Server\space.protected at its first write,
// and the server serves that key as its LocalKey from then on, whatever its own Google pairing says later. Every check
// runs on a synthetic identity and a scratch folder; nothing touches a provider, an account or real data.
internal static class ProtocolSpaceKeyChecks
{
    public static async Task RunAsync()
    {
        await PairingChangesAsync();
        await NoSpaceAsync();
        await UnreadableAsync();
        await SecondPinAsync();
        await EarlierRowsAsync();
        await PushedAsync();
        await ServerAsync();
        Wiring();
    }

    // Keys as GoogleSessionProfile hands them out: already one-way, but never to be logged either.
    private const string First = "google-direct:1111111111111111111111111111111111111111111111111111111111111111";
    private const string Second = "google-direct:2222222222222222222222222222222222222222222222222222222222222222";
    private const string Unpaired = "local:unpaired";

    private static string KeyUnder(string localKey) => SharedCategories.QuickReplies.KeyOf(NotificationIdentity.ProfileOf(localKey)!);

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSpaceKeyChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static JsonElement Value(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    // The server's own identity as its files give it: the key moves when Google is paired again.
    private sealed class Live(string? key) : IServerIdentity
    {
        public volatile string? Key = key;
        public int Refreshed;
        public bool GooglePaired => Key?.StartsWith("google-direct:", StringComparison.Ordinal) == true;
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ServerIdentity(GooglePaired, Key, [new AccountScope("messenger", "messenger:scope")]));
        public Task RefreshAsync(CancellationToken cancellationToken = default) { Interlocked.Increment(ref Refreshed); return Task.CompletedTask; }
        public event EventHandler? Changed { add { } remove { } }
    }

    // Seals by reversing the bytes, so a sealed file is not plain JSON, and fails to open on demand.
    private sealed class Protector : IStateProtector
    {
        public volatile bool Failing;
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Reverse().ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Failing ? throw new IOException("synthetic") : Task.FromResult(value.Reverse().ToArray());
    }

    private sealed class Lines
    {
        private readonly List<string> lines = [];
        public void Add(string line) { lock (lines) lines.Add(line); }
        public int Count(string pattern) { lock (lines) return lines.Count(line => Regex.IsMatch(line, pattern)); }
        public IReadOnlyList<string> All { get { lock (lines) return [.. lines]; } }
    }

    private sealed class Folder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-space-" + Guid.NewGuid().ToString("N"));
        public Folder() => Directory.CreateDirectory(Path);
        public string Store => System.IO.Path.Combine(Path, "Server", SharedStateStore.FileName);
        public string Space => System.IO.Path.Combine(Path, "Server", SharedSpace.FileName);
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(Path, true); } catch (IOException) { }
        }
    }

    // A server's store as ProtocolServer attaches it: the commits nowhere, and the identity it serves.
    private static (SharedStateStore Store, IServerIdentity Served) Server(Folder folder, Live live, Lines lines, IStateProtector? protector = null)
    {
        var store = new SharedStateStore(folder.Store, protector ?? new Protector(), lines.Add);
        return (store, store.AttachSpace(null, live));
    }

    private static StatePutParams Put(string op, string localKey, string json = "[]") => new(op, [new SharedWrite(KeyUnder(localKey), Value(json))]);

    private static void NoKeyLogged(Lines lines)
    {
        foreach (var line in lines.All)
            foreach (var secret in new[] { First, Second, Unpaired, NotificationIdentity.ProfileOf(First)!, NotificationIdentity.ProfileOf(Second)!, "1111", "2222" })
                Check(!line.Contains(secret, StringComparison.Ordinal), "a key is in the log: " + line);
    }

    // ---- A server whose Google pairing changes ----

    private static async Task PairingChangesAsync()
    {
        using var folder = new Folder();
        var lines = new Lines();
        var live = new Live(First);
        var (store, served) = Server(folder, live, lines);

        // Before any row, nothing is pinned: the live key is served as it is, and follows the pairing.
        Check((await served.ReadAsync()).LocalKey == First && !File.Exists(folder.Space));
        live.Key = Second;
        Check((await served.ReadAsync()).LocalKey == Second && !File.Exists(folder.Space), "a key served before any write was pinned");
        live.Key = First;
        // A put the server refuses keeps nothing, and pins nothing.
        Check((await store.PutAsync(Put("op-0", Second))).Results.Single().Status == SharedWriteStatus.Refused && !File.Exists(folder.Space), "a refused write pinned");

        // The first row kept pins the key it was judged under.
        Check((await store.PutAsync(Put("op-1", First, "[{\"Id\":\"a\"}]"))).Results.Single().Status == SharedWriteStatus.Written);
        Check(File.Exists(folder.Space) && lines.Count("^space key pinned via=write$") == 1);
        Check(!File.ReadAllText(folder.Space).Contains("google-direct", StringComparison.Ordinal), "the space key is not sealed");

        // Google is paired again on the server: a new device, a new key. The pin wins, every row stays reachable, and
        // the rest of the identity is live.
        live.Key = Second;
        for (var i = 0; i < 5; i++)
        {
            var now = await served.ReadAsync();
            Check(now.LocalKey == First && now.GooglePaired && now.SavedScopes.Single().Scope == "messenger:scope", "the pairing moved the served key");
        }
        Check(lines.Count("^space key pinned kept=yes$") == 1, "kept=yes was not said once: " + lines.Count("^space key pinned kept=yes$"));
        Check((await store.PutAsync(Put("op-2", First, "[{\"Id\":\"b\"}]"))).Results.Single().Status == SharedWriteStatus.Written);
        Check((await store.PutAsync(Put("op-3", Second))).Results.Single().Status == SharedWriteStatus.Refused, "a row under the new pairing's key was kept");
        // Nothing signed in at all: the space is still the space.
        live.Key = null;
        Check((await served.ReadAsync()).LocalKey == First);
        Check(lines.Count("^space key pinned kept=yes$") == 2);
        // The refresh still reaches the server's own identity.
        await served.RefreshAsync();
        Check(live.Refreshed == 1);

        // The server starts again with the new pairing: the file decides, not the pairing.
        live.Key = Second;
        var restartLines = new Lines();
        var (again, servedAgain) = Server(folder, live, restartLines);
        Check((await servedAgain.ReadAsync()).LocalKey == First && restartLines.Count("^space key loaded$") == 1);
        var rows = (await again.SyncAsync(new StateSyncParams())).Rows;
        Check(rows.Single().Key == KeyUnder(First) && rows.Single().Value?.GetRawText() == "[{\"Id\":\"b\"}]");
        NoKeyLogged(lines);
        NoKeyLogged(restartLines);
        Console.WriteLine("PASS A server's space key is pinned by its first kept row (not by a key served or a refused write) and is served as LocalKey from then on: a new Google pairing, nothing signed in and a restart all keep it, and it is never logged");
    }

    // ---- Hosts without a space ----

    private static async Task NoSpaceAsync()
    {
        using var folder = new Folder();
        var lines = new Lines();
        // A store attached as before (the profile alone): what ProtocolSharedStateChecks and any server without an
        // identity use. It never touches the space file.
        var store = new SharedStateStore(folder.Store, new Protector(), lines.Add);
        var profile = NotificationIdentity.ProfileOf(First);
        store.Attach(null, _ => Task.FromResult(profile));
        Check((await store.PutAsync(Put("op-1", First))).Results.Single().Status == SharedWriteStatus.Written);
        Check(await store.SyncAsync(new StateSyncParams()) is { Rows.Count: 1 });
        Check(File.Exists(folder.Store) && !File.Exists(folder.Space) && lines.Count("^space ") == 0, "a store without a space wrote one");

        // An identity given no space is the live one, unwrapped: a pairing moves it, and no file is written anywhere.
        var live = new Live(First);
        IServerIdentity unspaced = live;
        Check((await unspaced.ReadAsync()).LocalKey == First);
        live.Key = Second;
        Check((await unspaced.ReadAsync()).LocalKey == Second);
        Check(Directory.EnumerateFiles(folder.Path, SharedSpace.FileName + "*", SearchOption.AllDirectories).Count() == 0);
        Console.WriteLine("PASS A store given no space never reads or writes space.protected, and an identity given none serves the live key");
    }

    // ---- A space file that cannot be read ----

    private static async Task UnreadableAsync()
    {
        using var folder = new Folder();
        var lines = new Lines();
        var live = new Live(First);
        var protector = new Protector();
        var (store, _) = Server(folder, live, lines, protector);
        Check((await store.PutAsync(Put("op-1", First))).Results.Single().Status == SharedWriteStatus.Written && File.Exists(folder.Space));
        var pinnedBytes = File.ReadAllBytes(folder.Space);

        // The server starts again with another pairing, and its file cannot be opened (another Windows user's DPAPI, a
        // lost key file).
        live.Key = Second;
        protector.Failing = true;
        var broken = new Lines();
        var (store2, served2) = Server(folder, live, broken, protector);
        Check(await Catch(() => served2.ReadAsync()) is SpaceUnavailableException, "an unreadable space served a key");
        // Every state.* call answers unavailable, over the wire too, so a client keeps its pending writes for later.
        Check(await Catch(() => store2.SyncAsync(new StateSyncParams())) is BackendException { Failure: BackendFailure.Unavailable });
        Check(await Catch(() => store2.GetAsync(new StateGetParams([KeyUnder(First)]))) is BackendException { Failure: BackendFailure.Unavailable });
        Check(await Catch(() => store2.PutAsync(Put("op-2", Second))) is BackendException { Failure: BackendFailure.Unavailable });
        using (var protocol = ProtocolRig.Start(new ProtocolServices(SharedState: store2), "0.0.0-test"))
        {
            var proxy = new SharedStateProxy(protocol.Client);
            Check(await Catch(() => proxy.SyncAsync(new StateSyncParams())) is BackendException { Failure: BackendFailure.Unavailable }, "state.sync over the wire");
            Check(await Catch(() => proxy.PutAsync(Put("op-3", First))) is BackendException { Failure: BackendFailure.Unavailable }, "state.put over the wire");
        }
        // Never a new key over it, from a write or from a migration.
        Check(await store2.Space.PinAsync(Second, "import") == SpacePin.Refused && await store2.Space.PinAsync(First, "import") == SpacePin.Refused);
        Check(File.ReadAllBytes(folder.Space).SequenceEqual(pinnedBytes), "the unreadable file was written over");
        Check(broken.Count("^space key unreadable reason=IOException$") == 1, "unreadable was not said once: " + broken.Count("^space key unreadable"));
        Check(broken.Count("^space key pin refused reason=unreadable$") == 2 && broken.Count("^shared (sync|get|put) refused reason=space$") >= 3);

        // Readable again: the pinned key, not the pairing's.
        protector.Failing = false;
        Check((await served2.ReadAsync()).LocalKey == First && broken.Count("^space key readable again$") == 1);
        Check(await store2.SyncAsync(new StateSyncParams()) is { Rows.Count: 1 });
        // A file that is not a key at all is refused the same way.
        File.WriteAllBytes(folder.Space, [1, 2, 3]);
        var (_, served3) = Server(folder, live, new Lines(), protector);
        Check(await Catch(() => served3.ReadAsync()) is SpaceUnavailableException);
        NoKeyLogged(lines);
        NoKeyLogged(broken);
        Console.WriteLine("PASS A space file that cannot be read refuses shared state (unavailable, here and over the wire), serves no key, is never written over, is said once, and serves the pinned key again once it reads");
    }

    // ---- A second pin ----

    private static async Task SecondPinAsync()
    {
        using var folder = new Folder();
        var lines = new Lines();
        var live = new Live(Unpaired);
        var (store, served) = Server(folder, live, lines);
        // The move's seam: a migration adopts the PC's key into an empty space before anything is written.
        Check(await store.Space.PinAsync(First, "import") == SpacePin.Pinned && lines.Count("^space key pinned via=import$") == 1);
        Check(await store.Space.PinAsync(First, "import") == SpacePin.Already);
        Check(await store.Space.PinAsync(Second, "import") == SpacePin.Refused && lines.Count("^space key pin refused reason=mismatch via=import$") == 1);
        Check((await served.ReadAsync()).LocalKey == First, "the host serves the unpaired name over the adopted key");
        // The server's own writes now file under the adopted key, never under its own pairing.
        Check((await store.PutAsync(Put("op-1", Unpaired))).Results.Single().Status == SharedWriteStatus.Refused);
        Check((await store.PutAsync(Put("op-2", First))).Results.Single().Status == SharedWriteStatus.Written);
        Check(lines.Count("^space key pinned via=write$") == 0, "a pinned space was pinned again by a write");
        // After a restart too.
        var (again, _) = Server(folder, live, new Lines());
        Check(await again.Space.PinAsync(Second, "import") == SpacePin.Refused && await again.Space.PinAsync(First, "import") == SpacePin.Already);
        NoKeyLogged(lines);
        Console.WriteLine("PASS A pinned space refuses a second pin with another key (the same key is already done), before and after a restart, and its writes file under the pinned key");
    }

    // ---- A store from before the space key ----

    private static async Task EarlierRowsAsync()
    {
        // Rows kept before the server pinned its space key, under the key it had then.
        using var folder = new Folder();
        var early = new SharedStateStore(folder.Store, new Protector());
        early.Attach(null, _ => Task.FromResult(NotificationIdentity.ProfileOf(First)));
        Check((await early.PutAsync(Put("op-1", First))).Results.Single().Status == SharedWriteStatus.Written && !File.Exists(folder.Space));

        // The server has been paired again since: the rows' key cannot be known, so it refuses rather than starting a
        // second space beside them.
        var lines = new Lines();
        var live = new Live(Second);
        var (store, served) = Server(folder, live, lines);
        Check(await Catch(() => served.ReadAsync()) is SpaceUnavailableException);
        Check(await Catch(() => served.ReadAsync()) is SpaceUnavailableException);
        Check(lines.Count("^space key refused reason=unknown_rows rows=1$") == 1, "the refusal was not said once");
        Check(await Catch(() => store.SyncAsync(new StateSyncParams())) is BackendException { Failure: BackendFailure.Unavailable });
        Check(await Catch(() => store.PutAsync(Put("op-2", Second))) is BackendException { Failure: BackendFailure.Unavailable });
        Check(await store.Space.PinAsync(Second, "import") == SpacePin.Refused && lines.Count("^space key pin refused reason=rows rows=1 via=import$") == 1);
        // Nothing signed in: still refused, since rows are there.
        live.Key = null;
        Check((await served.ReadAsync()).LocalKey is null);
        Check(await Catch(() => store.SyncAsync(new StateSyncParams())) is BackendException { Failure: BackendFailure.Unavailable });
        Check(!File.Exists(folder.Space), "a key was minted over rows of another");

        // The pairing the rows were made under comes back (or a migration brings that key): it is adopted, and the rows
        // are served.
        live.Key = First;
        Check((await served.ReadAsync()).LocalKey == First && File.Exists(folder.Space) && lines.Count("^space key adopted rows=1 matched=1$") == 1);
        live.Key = Second;
        Check((await served.ReadAsync()).LocalKey == First);
        Check(await store.SyncAsync(new StateSyncParams()) is { Rows.Count: 1 });
        NoKeyLogged(lines);

        // The usual case: the rows were made under the key the server still has. It is adopted at the first look.
        using var same = new Folder();
        var before = new SharedStateStore(same.Store, new Protector());
        before.Attach(null, _ => Task.FromResult(NotificationIdentity.ProfileOf(Unpaired)));
        Check((await before.PutAsync(Put("op-1", Unpaired))).Results.Single().Status == SharedWriteStatus.Written);
        var adoptLines = new Lines();
        var (_, adopted) = Server(same, new Live(Unpaired), adoptLines);
        Check((await adopted.ReadAsync()).LocalKey == Unpaired && File.Exists(same.Space) && adoptLines.Count("^space key pinned via=adopt$") == 1);
        // And an empty shared.db (made by a first sync) is no reason to refuse: the first write pins.
        using var empty = new Folder();
        var (emptyStore, emptyServed) = Server(empty, new Live(First), new Lines());
        Check(await emptyStore.SyncAsync(new StateSyncParams()) is { Rows.Count: 0 } && File.Exists(empty.Store));
        Check((await emptyServed.ReadAsync()).LocalKey == First && !File.Exists(empty.Space));
        Console.WriteLine("PASS A shared.db from before the space key adopts the key its rows were made under when the host has it, and otherwise refuses (no key minted over its rows) until it does; an empty one waits for its first write");
    }

    // ---- The state a composed server pushes ----

    private static async Task PushedAsync()
    {
        // The server is given its own identity unattached, as each server gives Compose; the real builder makes the state
        // over the identity Compose hands it.
        var live = new Live(First);
        var host = new ProtocolStateChecks.StateHost();
        using var server = new HarnessServer(new HarnessServerOptions
        {
            Identity = live, StateInterval = TimeSpan.FromHours(1),
            State = parts => new ServerStateBuilder(new ServerStatePorts(host, host, host, host, host, host, host, host, new ProtocolStateChecks.MessengerFake(),
                new ProtocolStateChecks.InstagramFake(), new ProtocolStateChecks.GoogleFake(), new ProtocolStateChecks.VoiceFake(), host, parts.Identity),
                AttachmentBatchRules.ItemLimit).Build,
        });
        var space = Path.Combine(server.Folder, "Server", SharedSpace.FileName);

        // A client's first row, written through the server, pins the key it was judged under.
        using (var protocol = ProtocolRig.Start(server.Server.Services, HarnessServer.Version, journal: server.Journal))
            Check((await Within(new SharedStateProxy(protocol.Client).PutAsync(Put("op-1", First, "[{\"Id\":\"a\"}]")))).Results.Single().Status == SharedWriteStatus.Written);
        Check(File.Exists(space), "a row written through the server pinned nothing");

        // Google is paired again and the server starts again on the same files: its clients are told the pinned key, so
        // they keep reading the rows filed under it.
        live.Key = Second;
        server.Restart();
        Check((await PushedState(server)).Identity is { LocalKey: First, GooglePaired: true }, "the server's state does not carry the pinned key");

        // A space file it cannot read: the state carries no identity, so a client keeps the one it last knew rather than
        // taking the pairing's.
        server.Restart(whileDown: () => File.WriteAllBytes(space, [1, 2, 3]));
        Check((await PushedState(server)).Identity is null, "an unreadable space put an identity in the state");
        Console.WriteLine("PASS A composed server's pushed state carries its pinned space key after a new Google pairing and a restart, and no identity while its space cannot be read");
    }

    // The first state a client of the server is given, over the suite's transport.
    private static async Task<ServerState> PushedState(HarnessServer server)
    {
        using var protocol = ProtocolRig.Start(server.Server.Services, HarnessServer.Version, journal: server.Journal);
        var events = await Within(protocol.Client.SubscribeEventsAsync(null, null));
        Check((await Within(events.ReadAsync()))!.IsResync, "the first event was not a resync");
        return (await Within(events.ReadAsync()))!.State ?? throw new Exception("Assertion failed: the server pushed no state");
    }

    // ---- The Linux server as it composes itself ----

    private static async Task ServerAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-space-linux-" + Guid.NewGuid().ToString("N"));
        var keysRoot = root + "-keys";
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(keysRoot);
        ComposedServer? composed = null;
        try
        {
            var (keys, refusal) = LinuxServerKeys.Prepare(root, keysRoot, _ => { });
            Check(keys is not null, "keys: " + refusal);
            // A space file the server cannot read: if the server attaches its space, it refuses shared state; a server
            // without one would serve it.
            var space = Path.Combine(root, "Server", SharedSpace.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(space)!);
            File.WriteAllBytes(space, [0x42, 0x42, 0x42, 0x42]);
            composed = LinuxServerStartup.Compose(root, keys!, _ => { });
            var shared = composed.Host.Services.SharedState!;
            Check(await Catch(() => shared.SyncAsync(new StateSyncParams())) is BackendException { Failure: BackendFailure.Unavailable }, "the server serves shared state without its space");
            Check(File.ReadAllBytes(space).SequenceEqual(new byte[] { 0x42, 0x42, 0x42, 0x42 }));
        }
        finally
        {
            if (composed is not null)
            {
                composed.Host.Dispose();
                await composed.Services.DisposeAsync();
            }
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { }
            try { Directory.Delete(keysRoot, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS The Linux server attaches its space beside Server\\shared.db: a space file it cannot read refuses its shared state and is left as it is");
    }

    // ---- Who attaches a space ----

    private static void Wiring()
    {
        var root = RepositoryRoot();
        // Only ProtocolServer attaches a space, and every server it assembles files its rows under one: asked of the
        // composed servers and the sample (ServerCompositionChecks).
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var text = Regex.Replace(File.ReadAllText(file), "//[^\\r\\n]*", "");
            var name = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (text.Contains(".AttachSpace(", StringComparison.Ordinal)) Check(name == "src/MessageLink.Server/ProtocolServer.cs", name + " attaches a space");
            if (text.Contains("new SharedSpace(", StringComparison.Ordinal)) Check(name == "src/MessageLink.Server/SharedStateStore.cs", name + " makes a space");
            if (text.Contains("new SpaceIdentity(", StringComparison.Ordinal)) Check(name == "src/MessageLink.Server/SharedStateStore.cs", name + " serves a space key");
        }
        Check(!File.Exists(Path.Combine(root, "src", "MessageLink.App", "Services", "ProtocolSeams.Loopback.cs")), "the app hosts the protocol again");
        Console.WriteLine("PASS Only the server assembly attaches a space; the app hosts none");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
