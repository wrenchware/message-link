using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static ProtocolTransportChecks;
using static SharedRig;

// The shared state: the server's SharedStateStore, state.sync, state.get and state.put, the `shared` event, protocol
// version 2, and a client's ReplicatedStateStore, on the quick replies. The host is the shared-state suites' test
// server (SharedRig: a real dispatcher over loopback pairs, one per connection, sharing an event log and a store that
// outlive any connection, as a server process does); each device is a client composed by the client composition over a
// ProtocolClient that reconnects, with its replica in a scratch folder and its event feed held as the window holds it.
// Nothing touches a provider, an account or the person's data.
internal static class ProtocolSharedStateChecks
{
    public static async Task RunAsync()
    {
        Catalogue();
        Categories();
        await ConformanceAsync();
        await RefusalsAsync();
        await StoreAsync();
        await PagingAsync();
        await TwoClientsAsync();
        await OfflineAsync();
        await LostAnswerAsync();
        await OvertakenAsync();
        await ResetResurrectAsync();
        await RefusedWriteAsync();
        await FoldedAsync();
        await PerDeviceAsync();
        await ForwardAsync();
        await OldConnectionAsync();
        await ResetAsync();
        await HorizonAsync();
        await NeverHeldAsync();
        await ConditionFromAnotherSpaceAsync();
        await PendingConditionAcrossAResetAsync();
        await CreateOnlyAcrossAResetAsync();
        await QueuedBeforeTheEpochColumnAsync();
        await ConflictWithNoRowClearsTheStaleValueAsync();
        await LargeValueAsync();
        await CarryAsync();
        await RefusedRenameAsync();
        await RefusedEventAsync();
        RealData();
        await StorageAsync();
        Composition();
        await NoPathToMutationsAsync();
        await ServerAsync();
    }

    private static readonly string[] Methods = [ProtocolMethods.StateSync, ProtocolMethods.StateGet, ProtocolMethods.StatePut];

    /// <summary>Whether a catalogue method is one of these: the other protocol suites leave it to this one.</summary>
    public static bool Owns(string method) => Methods.Contains(method);

    private static readonly string QuickKey = SharedCategories.QuickReplies.KeyOf(Profile);
    // A row of another category, outside the quick replies the checks follow: a commit that moves the rev on.
    private static readonly string OtherKey = SharedCategories.KeyOf(Profile, SharedCategories.ContactName.Category, "messenger:other");

    /// <summary>Samples of every params and result record, for the round trips every record of the protocol is held to
    /// (ProtocolChecks).</summary>
    internal static IEnumerable<(Type Type, object Value)> Samples()
    {
        var value = Value("[{\"id\":\"a\",\"name\":\"N é 😀\",\"text\":\"T\"}]");
        var row = new SharedRow("preferences:00AA", 7, value, false, 42);
        yield return (typeof(StateSyncParams), new StateSyncParams(new SharedPosition("epoch-1", 6), 100, true));
        yield return (typeof(StateSyncResult), new StateSyncResult("epoch-1", 9, true, [row, new SharedRow("preferences:00BB", 8, null, true, 0)], true));
        yield return (typeof(StateGetParams), new StateGetParams(["preferences:00AA", "preferences:00BB"]));
        yield return (typeof(StateGetResult), new StateGetResult([row]));
        yield return (typeof(StatePutParams), new StatePutParams("op-26", [new SharedWrite("preferences:00AA", value, 7), new SharedWrite("preferences:00BB", null, 0)], "epoch-1"));
        yield return (typeof(StatePutResult), new StatePutResult(9, [new SharedWriteResult("preferences:00AA", SharedWriteStatus.Conflict, 7, row),
            new SharedWriteResult("preferences:00BB", SharedWriteStatus.Written, 9)]));
        yield return (typeof(SharedChange), new SharedChange("epoch-1", 9, [row]));
    }

    private static JsonElement Value(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSharedStateChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }


    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path.Replace('/', Path.DirectorySeparatorChar)));

    // The store as a server attaches it: its commits into an event log (or a list), and the keys judged under one
    // profile.
    private static SharedStateStore NewStore(string folder, Action<SharedChange>? publish = null, string? profile = null, TimeProvider? clock = null, Action<string>? log = null)
    {
        var store = new SharedStateStore(Path.Combine(folder, "Server", SharedStateStore.FileName), new CopyingProtector(), log, clock);
        store.Attach(publish, _ => Task.FromResult<string?>(profile ?? Profile));
        return store;
    }

    // ---- A server that outlives its connections, and its clients ----

    // The shared-state suites' one test server, its store on a clock fixed at a moment, which a check moves.
    private static TestServer NewHost(int highest = ProtocolVersion.Current)
    {
        var host = new TestServer { Highest = highest };
        host.Clock.Now = new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
        return host;
    }

    // A device: a client composed over its own door to the server, its replica in its folder (and, given one, carrying
    // the sends of unknown outcome of a state.db), its event feed held as the window holds it (RealtimeFeedProxy,
    // subscribing again after a loss), and what it heard of the server's commits.
    private sealed class Device : TestClient
    {
        public QuickReplyBook Book { get; }
        public List<string> Heard { get; } = [];

        public int SharedFrames;
        /// <summary>Every shared frame this device's client read, in order. A feed that resumes after a reconnect is
        /// handed earlier ones again, so a check names the commit it waits for (its epoch and rev) rather than counting
        /// frames.</summary>
        private readonly List<SharedChange> frames = [];

        public Device(TestServer host, string folder, string localKey = LocalKey, string? carryFrom = null)
            : base(host, folder, localKey: localKey, layout: new ClientLayout(Path.Combine(folder, ReplicatedStateStore.FileName), carryFrom,
                Path.Combine(folder, "ChatPreferences-v1"), Path.Combine(folder, "ContactNames-v1"), Path.Combine(folder, "identity.protected")))
        {
            Client.SharedChanged += (_, change) =>
            {
                lock (frames) frames.Add(change);
                Interlocked.Increment(ref SharedFrames);
            };
            Replica.RemoteChanged += (_, change) => { lock (Heard) Heard.AddRange(change.Keys); };
            Book = new QuickReplyBook(State);
        }

        public bool HeardKey(string key) { lock (Heard) return Heard.Contains(key); }

        /// <summary> Waits until the replica has told its listeners <paramref name="key"/> changed. RemoteChanged is
        /// raised once the change is in the replica, so a read can see the new value a moment before the listeners are
        /// told; a check of the telling waits for it rather than for the value.
        /// </summary>
        public Task HeardAsync(string key) => Until(() => HeardKey(key), "the replica telling its listeners the row changed");

        /// <summary>Waits for the shared frame of one commit (<paramref name="epoch"/>, <paramref name="rev"/>) and
        /// returns it as this client read it.</summary>
        public async Task<SharedChange> FrameAsync(string epoch, long rev)
        {
            SharedChange? found = null;
            await Until(() => { lock (frames) return (found = frames.LastOrDefault(frame => frame.Epoch == epoch && frame.Rev == rev)) is not null; },
                $"the shared frame of rev {rev}");
            return found!;
        }
    }

    // ---- The catalogue ----

    private static void Catalogue()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Count == Methods.Length, "every state method is in the catalogue once");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        // None goes through the OperationJournal, and a put's operation id is its own record's, not MutationParams':
        // the store deduplicates it.
        Check(entries.All(entry => !entry.Mutation && entry.Params is not null && !entry.Params.IsAssignableTo(typeof(MutationParams))), "a state method is journaled");
        Check(entries.Select(entry => entry.Member).SequenceEqual(["ISharedState.SyncAsync", "ISharedState.GetAsync", "ISharedState.PutAsync"]));
        // Version 2, additive: a version 1 peer still speaks to a version 2 one, and a server made to speak 1 chooses
        // 1. The categories each version brought are the catalogue's (ProtocolSharedCatalogChecks).
        // A server refuses a client below 25; one made to speak less stands in for an older server and answers down to 1.
        Check(ProtocolVersion.Negotiate(2, 1) is null && ProtocolVersion.Negotiate(1) is null && ProtocolVersion.Negotiate(24) is null && ProtocolVersion.Negotiate(25) == 25 && ProtocolVersion.Negotiate(2, 1, highest: 1) == 1
            && ProtocolVersion.Negotiate(2, 2, highest: 1) is null && ProtocolVersion.Negotiate(3, 1, highest: 2) == 2 && ProtocolVersion.Negotiate(40) is null && ProtocolVersion.Negotiate(39) == 39 && ProtocolVersion.Negotiate(38) == 38 && ProtocolVersion.Negotiate(37) == 37 && ProtocolVersion.Negotiate(36) == 36 && ProtocolVersion.Negotiate(35) == 35 && ProtocolVersion.Negotiate(34) == 34 && ProtocolVersion.Negotiate(33) == 33 && ProtocolVersion.Negotiate(32) == 32 && ProtocolVersion.Negotiate(31) == 31 && ProtocolVersion.Negotiate(30) == 30 && ProtocolVersion.Negotiate(29) == 29 && ProtocolVersion.Negotiate(28) == 28 && ProtocolVersion.Negotiate(27) == 27 && ProtocolVersion.Negotiate(26) == 26 && ProtocolVersion.Negotiate(25) == 25);
        Check(EventKinds.Shared == "shared");
        // The shapes on the wire: camelCase, enums as words, a delete without a value, and a deleted row that says so.
        Check(Json(new SharedRow("k", 3, Value("{\"a\":1}"), false, 7)) == "{\"key\":\"k\",\"rev\":3,\"value\":{\"a\":1},\"size\":7}");
        Check(Json(new SharedRow("k", 4, null, true, 0)) == "{\"key\":\"k\",\"rev\":4,\"deleted\":true,\"size\":0}");
        Check(Json(new StatePutParams("op", [new SharedWrite("k")])) == "{\"clientOpId\":\"op\",\"writes\":[{\"key\":\"k\"}]}");
        Check(Json(new SharedWrite("k", IfRev: 0, If: SharedWriteCondition.NeverHeld)) == "{\"key\":\"k\",\"ifRev\":0,\"if\":\"neverHeld\"}");
        Check(Json(new SharedWriteResult("k", SharedWriteStatus.Written, 5)) == "{\"key\":\"k\",\"status\":\"written\",\"rev\":5}");
        Check(JsonSerializer.Deserialize<SharedWrite>("{\"key\":\"k\",\"value\":null}", ProtocolJson.Options) is { Value: null }, "an explicit null is not a delete");
        Console.WriteLine("PASS state.sync, state.get and state.put are in the catalogue and the dispatcher's routes as reads (none journaled), protocol version 2 is additive, and the shapes are the protocol's");
    }

    // ---- What is shared ----

    private static void Categories()
    {
        // The one category of protocol 2, filed exactly as QuickReplyBook files it (protocol 3's are
        // ProtocolSharedPreferenceChecks').
        Check(SharedCategories.All[0] == SharedCategories.QuickReplies && SharedCategories.All[0] is { Row: "quick-replies", Policy: SharedConflictPolicy.LastWriterWins, Since: 2 }
            && SharedCategories.All.Count(category => category.Since == 2) == 1);
        // The set grows only with the version: no category is newer than this build's version, the newest is the last
        // version that brought categories (7 the read-here marks, 8 the saved messages, 9 the scheduled and unsettled
        // sends, the newest; versions 10 and 11 brought none; a category added later must come with a new version and
        // this check with it), and a peer of an older version shares none of them.
        Check(SharedCategories.All.All(category => category.Since is >= ProtocolVersion.SharedState and <= ProtocolVersion.Current)
            && SharedCategories.All.Max(category => category.Since) == ProtocolVersion.Hermes, "a category was added without a protocol version");
        Check(SharedCategories.Match(QuickKey, Profile, protocol: 1) is null && SharedCategories.Match(QuickKey, Profile, protocol: 2) is not null);
        Check(SharedCategories.QuickReplies.KeyOf(Profile) == QuickKey, "the allowlist computes another key than PrivateState");
        Check(SharedCategories.Match(QuickKey, Profile) is not null);
        // The rows that share its category and stay on the device: emoji recents and tone (the pinned order is protocol
        // 3's, the read-here marks and the private reading choice are protocol 7's: ProtocolSharedReadChecks).
        foreach (var row in new[] { "emoji-recents", "emoji-tone" })
            Check(SharedCategories.Match(PrivateState.KeyOf(Profile, "preferences", row), Profile) is null, row + " is shared");
        Check(SharedCategories.Match(PrivateState.KeyOf(Profile, "preferences", "read-here"), Profile, protocol: 6) is null);
        // Every other category, and the same row under another profile or none.
        foreach (var key in new[] { "cache:" + new string('A', 64), "draft-unfiled:x", "merges:x", "preferences:", "quick-replies" })
            Check(SharedCategories.Match(key, Profile) is null, key + " is shared");
        Check(SharedCategories.Match(QuickKey, NotificationIdentity.ProfileOf("local:unpaired")) is null && SharedCategories.Match(QuickKey, null) is null);
        Check(SharedCategories.MayBeShared(QuickKey) && !SharedCategories.MayBeShared("cache:x") && !SharedCategories.MayBeShared("draft-unfiled:x"));
        Console.WriteLine("PASS Only the quick replies row is shared, under the profile it is filed with: the rows beside it in its category, every other category, and the row under another profile stay on the device");
    }

    // ---- Conformance: the same answers in one process and over the wire ----

    private static async Task ConformanceAsync()
    {
        using var folder = new Folder();
        var store = NewStore(folder.Path);
        using var protocol = ProtocolRig.Start(new ProtocolServices(SharedState: store), "0.0.0-test");
        var proxy = new SharedStateProxy(protocol.Client);

        // A put made directly and then the same batch over the wire: the wire answers the first answer, and nothing is
        // written twice.
        var put = new StatePutParams("op-conformance-1", [new SharedWrite(QuickKey, Value("[{\"Id\":\"a\",\"Name\":\"N é 😀\",\"Text\":\"T <&> \\\"q\\\"\"}]"))]);
        var expected = Json(await Within(store.PutAsync(put)));
        var actual = Json(await Within(proxy.PutAsync(put)));
        Check(expected == actual, "state.put differs through the transport: " + actual);
        Check(protocol.Served.Count(ProtocolMethods.StatePut) == 1);
        Check((await store.SyncAsync(new StateSyncParams())).Rev == 1, "the repeat wrote again");

        // Reads, from nowhere and from a position, and a get.
        var epoch = (await store.SyncAsync(new StateSyncParams())).Epoch;
        foreach (var request in new[] { new StateSyncParams(), new StateSyncParams(new SharedPosition(epoch, 0)), new StateSyncParams(new SharedPosition(epoch, 1)),
            new StateSyncParams(new SharedPosition("another", 0), 1) })
        {
            var direct = Json(await Within(store.SyncAsync(request)));
            var served = protocol.Served.Count(ProtocolMethods.StateSync);
            Check(direct == Json(await Within(proxy.SyncAsync(request))), "state.sync differs through the transport");
            Check(protocol.Served.Count(ProtocolMethods.StateSync) == served + 1);
        }
        var get = new StateGetParams([QuickKey, "preferences:absent"]);
        var gotten = Json(await Within(store.GetAsync(get)));
        Check(gotten == Json(await Within(proxy.GetAsync(get))) && gotten.Contains("T <&>", StringComparison.Ordinal), "state.get differs through the transport");

        // A host without a shared state says so, for every method.
        using var without = ProtocolRig.Start(new ProtocolServices(), "0.0.0-test");
        var none = new SharedStateProxy(without.Client);
        Check(await Catch(() => none.SyncAsync(new StateSyncParams())) is NotSupportedException && await Catch(() => none.GetAsync(get)) is NotSupportedException
            && await Catch(() => none.PutAsync(put)) is NotSupportedException, "a host without a shared state answered");
        Console.WriteLine("PASS state.sync, state.get and state.put give the same answers over the wire as in one process, a repeated operation id answers its first answer and writes nothing, and a host without the store says not supported");
    }

    // ---- What the server refuses ----

    private static async Task RefusalsAsync()
    {
        using var folder = new Folder();
        var lines = new Lines();
        var changes = new List<SharedChange>();
        var store = NewStore(folder.Path, change => { lock (changes) changes.Add(change); }, log: lines.Add);
        using var protocol = ProtocolRig.Start(new ProtocolServices(SharedState: store), "0.0.0-test");
        var proxy = new SharedStateProxy(protocol.Client);
        var value = Value("{\"marker\":\"value-marker-7d1\"}");

        // A per-device key, the row beside the shared one, and the shared row under another profile: answered refused,
        // directly and over the wire, with nothing of the server's row told and nothing stored or announced; in a batch
        // with a shared key, that one is written and these are refused alone.
        var refusedKeys = new[] { "cache:" + new string('C', 64), PrivateState.KeyOf(Profile, "preferences", "emoji-recents"),
            SharedCategories.QuickReplies.KeyOf(NotificationIdentity.ProfileOf("google-direct:another")!) };
        foreach (var key in refusedKeys)
        {
            var put = new StatePutParams("op-refused-" + Array.IndexOf(refusedKeys, key), [new SharedWrite(key, value)]);
            var direct = await store.PutAsync(put);
            Check(direct is { Rev: 0 } && direct.Results.Single() is { Status: SharedWriteStatus.Refused, Rev: 0, Current: null }, "the store took " + key[..8]);
            Check(Json(await proxy.PutAsync(put)) == Json(direct), "the wire answered otherwise for " + key[..8]);
        }
        Check((await store.SyncAsync(new StateSyncParams())) is { Rev: 0, Rows.Count: 0 } && changes.Count == 0, "a refused write was kept");
        var mixed = await proxy.PutAsync(new StatePutParams("op-mixed", [new SharedWrite(QuickKey, value), new SharedWrite(refusedKeys[0], value)]));
        Check(mixed is { Rev: 1 } && mixed.Results.Select(result => result.Status).SequenceEqual([SharedWriteStatus.Written, SharedWriteStatus.Refused]));
        Check(changes.Count == 1 && changes[0].Rows.Single().Key == QuickKey && (await store.GetAsync(new StateGetParams([refusedKeys[0]]))).Rows.Count == 0);
        // A version 1 caller shares no category at all.
        Check((await store.PutAsync(new StatePutParams("op-old-version", [new SharedWrite(QuickKey, value)]), protocol: 1)).Results.Single().Status == SharedWriteStatus.Refused);

        // The shapes: no writes, too many, the same key twice, a negative ifRev, no operation id. Refused at the door
        // (invalid_request), never recorded.
        foreach (var bad in new[] { new StatePutParams("op-shape-1", []), new StatePutParams("op-shape-2", [.. Enumerable.Range(0, SharedLimits.PutWrites + 1).Select(i => new SharedWrite(QuickKey + i, value))]),
            new StatePutParams("op-shape-3", [new SharedWrite(QuickKey, value), new SharedWrite(QuickKey, null)]), new StatePutParams("op-shape-4", [new SharedWrite(QuickKey, value, -1)]),
            new StatePutParams("", [new SharedWrite(QuickKey, value)]) })
        {
            Check(await Catch(() => store.PutAsync(bad)) is ProtocolException { Error.Code: ProtocolErrorCodes.InvalidRequest });
            Check(await Catch(() => proxy.PutAsync(bad)) is SharedStateRefusedException, "a batch of the wrong shape was taken");
        }
        Check(await Catch(() => proxy.GetAsync(new StateGetParams([]))) is BackendException, "an empty get was answered");
        var shaped = await proxy.PutAsync(new StatePutParams("op-shape-1", [new SharedWrite(QuickKey, value)]));
        Check(shaped is { Rev: 2 } && shaped.Results.Single().Status == SharedWriteStatus.Written, "a batch refused for its shape took its id");

        // The id of a batch it kept, with other writes: refused, and the row is as it was.
        Check(await Catch(() => proxy.PutAsync(new StatePutParams("op-mixed", [new SharedWrite(QuickKey, null)]))) is SharedStateRefusedException, "a reused id wrote");
        Check((await store.GetAsync(new StateGetParams([QuickKey]))).Rows.Single() is { Deleted: false, Rev: 2 });
        // A value larger than a row may be is refused by itself, and nothing is committed for it.
        var large = Value("\"" + new string('x', SharedLimits.ValueBytes + 1) + "\"");
        var refused = await proxy.PutAsync(new StatePutParams("op-large", [new SharedWrite(QuickKey, large)]));
        Check(refused is { Rev: 2 } && refused.Results.Single() is { Status: SharedWriteStatus.Refused, Rev: 2 } && changes.Count == 2, "a value too large was kept");

        // What the store logs is fixed words and counts: no key, no value, no operation id.
        var all = string.Join("\n", lines.All);
        Check(lines.Has("^shared put refused reason=key n=1$") && lines.Has("^shared put refused reason=shape$") && lines.Has("^shared put refused reason=reused$"));
        Check(lines.All.All(line => Regex.IsMatch(line, "^shared (store created|put repeat|put refused reason=key n=\\d+|(put|get) refused reason=(shape|reused))$")), all);
        Check(!all.Contains("marker", StringComparison.Ordinal) && !all.Contains(QuickKey[12..30], StringComparison.Ordinal) && !all.Contains("op-", StringComparison.Ordinal));
        Console.WriteLine("PASS The host answers refused, alone and telling nothing of its row, for a per-device key, the rows beside the shared one, the shared row under another profile and any key from a version 1 caller; refuses batches of the wrong shape at the door without taking their id; refuses a reused id and an oversized value; and logs none of them");
    }

    // ---- The store ----

    private static async Task StoreAsync()
    {
        using var folder = new Folder();
        var lines = new Lines();
        var changes = new List<SharedChange>();
        var clock = new ManualClock(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));
        var store = NewStore(folder.Path, change => { lock (changes) changes.Add(change); }, clock: clock, log: lines.Add);
        var file = Path.Combine(folder.Path, "Server", SharedStateStore.FileName);

        // Nothing until it is first used; then an empty space with an epoch of its own.
        Check(!File.Exists(file));
        var empty = await store.SyncAsync(new StateSyncParams());
        Check(empty is { Reset: true, Rev: 0, More: false, Rows.Count: 0 } && empty.Epoch.Length == 32 && File.Exists(file) && lines.Count("^shared store created$") == 1);
        var epoch = empty.Epoch;

        // One rev per commit; each commit is one event, in order, with its rows; a repeat is no commit.
        var one = await store.PutAsync(new StatePutParams("op-1", [new SharedWrite(QuickKey, Value("[1]"))]));
        var two = await store.PutAsync(new StatePutParams("op-2", [new SharedWrite(QuickKey, Value("[1,2]"))]));
        Check(one.Rev == 1 && two.Rev == 2 && (await store.PutAsync(new StatePutParams("op-1", [new SharedWrite(QuickKey, Value("[1]"))]))).Rev == 1);
        Check(changes.Count == 2 && changes.Select(change => change.Rev).SequenceEqual([1L, 2]) && changes.All(change => change.Epoch == epoch)
            && changes[1].Rows.Single() is { Rev: 2, Deleted: false, Size: 5 } row && row.Value!.Value.GetRawText() == "[1,2]");

        // Compare and set: 0 creates only, any other holds only at that rev; a conflict carries the row as it is, and
        // commits nothing.
        var create = await store.PutAsync(new StatePutParams("op-3", [new SharedWrite(QuickKey, Value("[0]"), 0)]));
        Check(create is { Rev: 2 } && create.Results.Single() is { Status: SharedWriteStatus.Conflict, Rev: 2, Current: { Rev: 2 } current } && current.Value!.Value.GetRawText() == "[1,2]");
        var stale = await store.PutAsync(new StatePutParams("op-4", [new SharedWrite(QuickKey, Value("[9]"), 1)]));
        Check(stale.Results.Single().Status == SharedWriteStatus.Conflict && changes.Count == 2);
        var held = await store.PutAsync(new StatePutParams("op-5", [new SharedWrite(QuickKey, Value("[3]"), 2)]));
        Check(held is { Rev: 3 } && held.Results.Single() is { Status: SharedWriteStatus.Written, Rev: 3 });

        // A delete is a tombstone with its own rev: incremental reads carry it, a snapshot leaves it out. A create-only
        // write takes its place.
        var delete = await store.PutAsync(new StatePutParams("op-6", [new SharedWrite(QuickKey)]));
        Check(delete.Rev == 4 && changes[^1].Rows.Single() is { Deleted: true, Rev: 4, Value: null });
        Check((await store.SyncAsync(new StateSyncParams(new SharedPosition(epoch, 3)))).Rows.Single() is { Deleted: true, Rev: 4 });
        Check((await store.SyncAsync(new StateSyncParams())) is { Reset: true, Rev: 4, Rows.Count: 0 });
        Check((await store.GetAsync(new StateGetParams([QuickKey]))).Rows.Single() is { Deleted: true, Rev: 4 });
        Check((await store.PutAsync(new StatePutParams("op-7", [new SharedWrite(QuickKey, Value("[4]"), 0)]))).Results.Single().Status == SharedWriteStatus.Written);

        // A snapshot for a position from another file, one past the latest, or none; the latest position reads nothing.
        foreach (var since in new[] { new SharedPosition("another-epoch", 5), new SharedPosition(epoch, 99), new SharedPosition(epoch, -1) })
            Check((await store.SyncAsync(new StateSyncParams(since))).Reset, "no snapshot for " + since);
        Check((await store.SyncAsync(new StateSyncParams(new SharedPosition(epoch, 5)))) is { Reset: false, Rev: 5, More: false, Rows.Count: 0 });

        // Answers are kept a week, then the id is new again; a delete is remembered 90 days, then forgotten, raising
        // the horizon past which a position gets a snapshot (one still reading a snapshot goes on).
        await store.PutAsync(new StatePutParams("op-8", [new SharedWrite(QuickKey)]));
        clock.Now += TimeSpan.FromDays(91);
        var again = await store.PutAsync(new StatePutParams("op-1", [new SharedWrite(QuickKey, Value("[1]"))]));
        Check(again is { Rev: 7 } && again.Results.Single().Status == SharedWriteStatus.Written, "an answer older than a week was still kept");
        Check(lines.Has("^shared store pruned applied=\\d+ tombstones=1$"));
        Check((await store.SyncAsync(new StateSyncParams(new SharedPosition(epoch, 5)))).Reset, "a position below the horizon was not given a snapshot");
        Check(!(await store.SyncAsync(new StateSyncParams(new SharedPosition(epoch, 5), Snapshot: true))).Reset, "a snapshot being read was started again");
        Check(!(await store.SyncAsync(new StateSyncParams(new SharedPosition(epoch, 6)))).Reset, "a position at the horizon was given a snapshot");

        // Values are sealed at rest: the file holds no value in the clear (the harness protector XORs here).
        var sealedStore = new SharedStateStore(Path.Combine(folder.Path, "sealed", SharedStateStore.FileName), new UnmarkedXorProtector());
        sealedStore.Attach(null, _ => Task.FromResult<string?>(Profile));
        await sealedStore.PutAsync(new StatePutParams("op-sealed", [new SharedWrite(QuickKey, Value("{\"marker\":\"sealed-marker-3c9\"}"))]));
        Check(!File.ReadAllText(Path.Combine(folder.Path, "sealed", SharedStateStore.FileName), System.Text.Encoding.Latin1).Contains("sealed-marker", StringComparison.Ordinal), "a value is in the clear");
        Check((await sealedStore.GetAsync(new StateGetParams([QuickKey]))).Rows.Single().Value!.Value.GetProperty("marker").GetString() == "sealed-marker-3c9");
        SqliteConnection.ClearAllPools();
        Console.WriteLine("PASS The store makes its file and epoch on first use, gives each commit one rev and one event in order, compares and sets, keeps deletes as tombstones, sends a snapshot for another file or a position it cannot serve, prunes answers after a week and deletes after 90 days (raising the horizon), and seals every value");
    }

    // ---- Paging: whole commits only ----

    private static async Task PagingAsync()
    {
        using var folder = new Folder();
        var store = NewStore(folder.Path);
        var epoch = (await store.SyncAsync(new StateSyncParams())).Epoch;
        // A file laid out as four commits of 1, 3, 1 and 2 rows (only one key is shared in protocol 2, so the commits
        // are written as the store writes them).
        var commits = new[] { 1, 3, 1, 2 };
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder.Path, "Server", SharedStateStore.FileName), Pooling = false }.ToString()))
        {
            connection.Open();
            for (var rev = 1; rev <= commits.Length; rev++)
                for (var i = 0; i < commits[rev - 1]; i++)
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText = "INSERT INTO rows(key, payload, rev, deleted, size, since, updated) VALUES($key, $payload, $rev, 0, 3, 2, 0)";
                    insert.Parameters.AddWithValue("$key", $"preferences:{rev}-{i}");
                    insert.Parameters.AddWithValue("$payload", System.Text.Encoding.UTF8.GetBytes($"[{rev}]"));
                    insert.Parameters.AddWithValue("$rev", rev);
                    insert.ExecuteNonQuery();
                }
            using var meta = connection.CreateCommand();
            meta.CommandText = "UPDATE meta SET rev = 4";
            meta.ExecuteNonQuery();
        }
        var pages = new List<StateSyncResult>();
        StateSyncParams request = new(null, 2);
        while (true)
        {
            var page = await store.SyncAsync(request);
            pages.Add(page);
            if (!page.More) break;
            request = new StateSyncParams(new SharedPosition(page.Epoch, page.Rev), 2, Snapshot: page.Reset || request.Snapshot);
        }
        // At most two rows a page, unless one commit alone is more; never a commit cut in two; the position after each
        // page is its last commit.
        Check(pages.Select(page => page.Rows.Count).SequenceEqual([1, 3, 1, 2]), string.Join(",", pages.Select(page => page.Rows.Count)));
        Check(pages.Select(page => page.Rev).SequenceEqual([1L, 2, 3, 4]) && pages[0].Reset && pages.Skip(1).All(page => !page.Reset) && pages.All(page => page.Epoch == epoch));
        Check(pages.SelectMany(page => page.Rows).Select(row => row.Key).Distinct().Count() == 7 && pages.All(page => page.Rows.All(row => row.Rev == page.Rows[0].Rev)));
        SqliteConnection.ClearAllPools();
        Console.WriteLine("PASS state.sync pages hold whole commits only, at most the limit unless one commit alone is larger, and each page's position is its last commit");
    }

    // ---- Two clients on one server: the design's check ----

    private static async Task TwoClientsAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        using var a = new Device(host, root.Sub("a"));
        using var b = new Device(host, root.Sub("b"));
        await a.SyncedAsync();
        await b.SyncedAsync();
        Check(a.Lines.Has("^shared pending n=0$") && a.Lines.Has("^shared sync reset=true rows=0 ms=\\d+$"));
        var syncs = host.Served.Count(ProtocolMethods.StateSync);

        // A writes; B's replica holds it after one event, with no read of its own.
        var profile = await a.Book.ProfileAsync();
        Check(profile == Profile);
        var saved = await a.Book.SaveAsync(profile!, [new QuickReply("", "Greeting é 😀", "On my way.\nSee you <soon> \"there\"")]);
        await Until(async () => (await b.Book.LoadAsync(profile!)).Count == 1, "B holding A's quick reply");
        var got = (await b.Book.LoadAsync(profile!)).Single();
        Check(got == saved.Single(), "B's quick reply differs from A's");
        Check(host.Served.Count(ProtocolMethods.StateSync) == syncs && host.Served.Count(ProtocolMethods.StateGet) == 0, "B read the host to see the write");
        // Each is written after the row is in B's replica (and the commit after A's put reached the server), so each is
        // waited for in its own right.
        await Until(() => b.Lines.Has("^shared applied rows=1 ms=\\d+$"), "B logging the commit it applied");
        await b.HeardAsync(QuickKey);
        await Until(() => a.Lines.Has("^shared put n=1 conflicts=0 ms=\\d+$"), "A logging its put");
        await Until(async () => await a.Replica.PendingCountAsync() == 0, "A's write leaving its queue");
        // A's own commit came back to it as an event too, and changed nothing it would tell its window about.
        Check(!a.HeardKey(QuickKey), "A was told of its own write as a remote change");
        // As composed, nothing the replica holds is the protocol client (NoPathToMutationsAsync).
        Check(HoldsNoClient(a.Replica), "the composed replica holds the protocol client");

        // B writes over it: the last writer wins, and A follows.
        await b.Book.SaveAsync(profile!, [.. await b.Book.LoadAsync(profile!), new QuickReply("", "Second", "Two")]);
        await Until(async () => (await a.Book.LoadAsync(profile!)).Count == 2, "A holding B's edit");
        // An empty book leaves no row behind, on either.
        await a.Book.SaveAsync(profile!, []);
        await Until(async () => (await b.Replica.KeysAsync("preferences:")).Count == 0, "B dropping the row A deleted");
        Check((await host.RowsAsync()).Count == 0 && (await b.Book.LoadAsync(profile!)).Count == 0);
        // Both replicas stand where the server does.
        var head = (await host.Store.SyncAsync(new StateSyncParams())).Rev;
        await Until(async () => (await a.Replica.PositionAsync()).Rev == head && (await b.Replica.PositionAsync()).Rev == head, "both replicas at the host's position");

        // Counts and fixed words only: no key, value, name or operation id in any line on either side.
        foreach (var line in a.Lines.All.Concat(b.Lines.All).Concat(host.Lines.All))
        {
            Check(!line.Contains("Greeting", StringComparison.Ordinal) && !line.Contains("my way", StringComparison.Ordinal) && !line.Contains(QuickKey[12..40], StringComparison.Ordinal), line);
            if (line.StartsWith("shared ", StringComparison.Ordinal))
                Check(Regex.IsMatch(line, "^shared (pending n=\\d+|sync reset=(true|false) rows=\\d+ ms=\\d+|put n=1 conflicts=\\d+ ms=\\d+|applied rows=\\d+ ms=\\d+|store created|import kind=snoozes added=\\d+ skipped=\\d+ refused=\\d+ ms=\\d+)$"), line);
        }
        Console.WriteLine("PASS Two clients on one host: A's quick replies reach B's replica with one event and no read, B's edit and A's delete follow the other way, both end at the host's position, and nothing logged names a key, a value or a reply");
    }

    // ---- A write made while disconnected ----

    private static async Task OfflineAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        using var b = new Device(host, root.Sub("b"));
        var a = new Device(host, root.Sub("a"));
        try
        {
            await a.SyncedAsync();
            await b.SyncedAsync();
            // The server goes; A writes anyway. The replica has it at once, the server nothing, and nothing is sent
            // while there is nothing to send to.
            host.Down = true;
            host.Sever();
            await Until(() => !a.Client.IsConnected, "A noticing");
            await a.Book.SaveAsync(Profile, [new QuickReply("", "Offline", "Written while away")]);
            Check((await a.Book.LoadAsync(Profile)).Single().Name == "Offline" && await a.Replica.PendingCountAsync() == 1);
            Check((await host.RowsAsync()).Count == 0 && host.Served.Count(ProtocolMethods.StatePut) == 0);

            // A stops before the server comes back: the write and its operation id are on disk, and the next run of A
            // sends them.
            a.Dispose();
            a = new Device(host, root.Sub("a"));
            Check(await a.Replica.PendingCountAsync() == 1 && (await a.Book.LoadAsync(Profile)).Single().Name == "Offline");
            host.Down = false;
            await Until(async () => (await b.Book.LoadAsync(Profile)).Count == 1, "B holding what A wrote while away");
            // B can hold the commit before A has read the put's answer and let go of its queue: that is waited for in
            // its own right.
            await Until(async () => await a.Replica.PendingCountAsync() == 0, "A's queue emptying");
            Check(a.Lines.Has("^shared pending n=1$"));
            Check(host.Served.Count(ProtocolMethods.StatePut) == 1 && (await host.RowsAsync()).Single().Rev == 1, "the offline write was sent more than once");
        }
        finally { a.Dispose(); }
        Console.WriteLine("PASS A write made while disconnected is held in the replica and its persisted queue (across a restart of the client) and sent once after the host is back, and the other client then holds it");
    }

    // ---- An answer lost after the server committed ----

    // Stands between the dispatcher and the store. LoseNext: the next put is committed, then every connection is cut
    // before its answer can be written (and, with StayDown, the server stays down). RefuseNext: the next put is refused
    // at the door, as a server that would not read it.
    // Every write answered refused and nothing kept, as a server that files keys under another profile than the
    // client's answers.
    private sealed class RefusingPuts(TestServer host) : ISharedState
    {
        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol, CancellationToken cancellationToken = default) => host.Store.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol, CancellationToken cancellationToken = default) => host.Store.GetAsync(request, protocol, cancellationToken);
        public async Task<StatePutResult> PutAsync(StatePutParams request, int protocol, CancellationToken cancellationToken = default)
        {
            var rows = (await host.Store.GetAsync(new StateGetParams([.. request.Writes.Select(write => write.Key)]), protocol, cancellationToken)).Rows;
            var latest = (await host.Store.SyncAsync(new StateSyncParams(), protocol, cancellationToken)).Rev;
            return new StatePutResult(latest, [.. request.Writes.Select(write => new SharedWriteResult(write.Key, SharedWriteStatus.Refused,
                rows.FirstOrDefault(row => row.Key == write.Key)?.Rev ?? 0))]);
        }
    }

    private sealed class LosingAnswer(TestServer host) : ISharedState
    {
        public volatile bool LoseNext, StayDown, RefuseNext;
        /// <summary>Every sync fails, as a server that cannot answer one for a while.</summary>
        public volatile bool FailSyncs;
        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol, CancellationToken cancellationToken = default) =>
            FailSyncs ? Task.FromException<StateSyncResult>(new InvalidOperationException("Not now.")) : host.Store.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol, CancellationToken cancellationToken = default) => host.Store.GetAsync(request, protocol, cancellationToken);
        public async Task<StatePutResult> PutAsync(StatePutParams request, int protocol, CancellationToken cancellationToken = default)
        {
            if (RefuseNext)
            {
                RefuseNext = false;
                throw new ProtocolException(new ProtocolError(ProtocolErrorCodes.InvalidRequest, $"Not now."));
            }
            var result = await host.Store.PutAsync(request, protocol, cancellationToken);
            if (LoseNext)
            {
                LoseNext = false;
                if (StayDown) host.Down = true;
                host.Sever();
            }
            return result;
        }
    }

    private static async Task LostAnswerAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        var losing = new LosingAnswer(host);
        host.Serving = losing;
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        losing.LoseNext = true;
        await a.Book.SaveAsync(Profile, [new QuickReply("", "Once", "Only once")]);
        // Committed, the answer lost: the write stays queued, goes again with the same operation id after the
        // reconnect, and is answered from the first time.
        await Until(async () => await a.Replica.PendingCountAsync() == 0, "the write settling after the reconnect");
        Check(host.Served.Count(ProtocolMethods.StatePut) == 2 && host.Lines.Count("^shared put repeat$") == 1, "the repeat was not answered from the first time");
        Check((await host.Store.SyncAsync(new StateSyncParams())).Rev == 1 && (await host.RowsAsync()).Single().Rev == 1, "the write was committed twice");
        Check(a.Lines.Has("^shared put failed reason=unavailable$"));
        // The reconnect's line is written once the attempt returns, which can be after the write it let through has
        // settled.
        await Until(() => a.Lines.Has("^protocol reconnect attempt=\\d+ ms=\\d+ outcome=ok$"), "the reconnect being logged");
        Console.WriteLine("PASS A put whose answer was lost after the host committed is sent again after the reconnect with its operation id, answered from the first time, and committed once");
    }

    // A's put is committed (rev 1) and its answer lost; B writes the same key after it (rev 2);
    // A reconnects, hears rev 2 while its write is still pending, and is answered rev 1 from the server's record. The
    // server holds B's words, so A must end with them, at rev 2, and keep following.
    private static async Task OvertakenAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        var losing = new LosingAnswer(host) { LoseNext = true, StayDown = true };
        host.Serving = losing;
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        await a.Book.SaveAsync(Profile, [new QuickReply("", "Mine", "A's words")]);
        await Until(() => !a.Client.IsConnected && host.Down, "the answer being lost");
        Check((await host.RowsAsync()).Single().Rev == 1 && await a.Replica.PendingCountAsync() == 1);
        await host.Store.PutAsync(new StatePutParams("op-b", [new SharedWrite(QuickKey, Value("[{\"Id\":\"b\",\"Name\":\"Theirs\",\"Text\":\"B's words\"}]"))]));
        host.Down = false;
        await Until(async () => await a.Replica.PendingCountAsync() == 0 && (await a.Book.LoadAsync(Profile)).SingleOrDefault()?.Name == "Theirs", "A taking B's later words");
        Check(host.Lines.Count("^shared put repeat$") == 1 && (await host.RowsAsync()).Single() is { Rev: 2 } row && row.Value!.Value.GetRawText().Contains("Theirs"));
        await a.HeardAsync(QuickKey);
        // Not stuck at a rev it never held: the next commit reaches it as an event.
        await host.Store.PutAsync(new StatePutParams("op-c", [new SharedWrite(QuickKey, Value("[{\"Id\":\"c\",\"Name\":\"Third\",\"Text\":\"C\"}]"))]));
        await Until(async () => (await a.Book.LoadAsync(Profile)).SingleOrDefault()?.Name == "Third", "A following the next commit");
        Console.WriteLine("PASS A write committed, its answer lost and then overtaken by another device's write ends on the other device's words: the replica keeps the newest rev it passed over, sees the answer is older, and reads the host's row back");
    }

    // A's position is old (another key's delete has since been forgotten, moving the horizon past it) and its first
    // sync after coming back fails; A's put is committed and its answer lost; another device deletes the row; A
    // reconnects into a snapshot of the same epoch, which holds live rows only and so says nothing of the delete, while
    // A's write is still pending; the server answers the repeat from its record, older than the snapshot. A must end
    // with the row deleted, as the server has it, not with its own words kept for good.
    private static async Task ResetResurrectAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        var losing = new LosingAnswer(host);
        host.Serving = losing;
        await host.Store.PutAsync(new StatePutParams("op-other", [new SharedWrite(OtherKey, Value("\"Other\""))]));
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        Check((await a.Replica.PositionAsync()).Rev == 1);

        // Away for over 90 days, during which another key was deleted: when that delete is forgotten the horizon passes
        // A's position.
        host.Down = true;
        host.Sever();
        await Until(() => !a.Client.IsConnected);
        await host.Store.PutAsync(new StatePutParams("op-other-delete", [new SharedWrite(OtherKey)]));
        host.Clock.Now += TimeSpan.FromDays(91);
        // Back, but the server cannot answer a sync for now: A's position stays where it was.
        losing.FailSyncs = true;
        host.RestartLog();
        host.Down = false;
        await Until(() => a.Lines.Has("^shared sync failed reason=other$"), "the failed sync");
        // A writes; the server commits it (and forgets that old delete, raising the horizon), and the answer is lost
        // with the connection.
        losing.LoseNext = true;
        losing.StayDown = true;
        await a.Book.SaveAsync(Profile, [new QuickReply("", "Mine", "A's words")]);
        await Until(() => host.Down && !a.Client.IsConnected, "the answer being lost");
        Check((await host.Store.GetAsync(new StateGetParams([QuickKey]))).Rows.Single() is { Rev: 3, Deleted: false } && host.Lines.Has("^shared store pruned applied=\\d+ tombstones=1$"));
        Check(await a.Replica.PendingCountAsync() == 1 && (await a.Replica.PositionAsync()).Rev == 1);
        // Another device deletes the row, and the server restarts, so no event can tell A of it.
        await host.Store.PutAsync(new StatePutParams("op-delete", [new SharedWrite(QuickKey)]));
        host.RestartLog();
        losing.FailSyncs = false;
        var resets = a.Lines.Count("^shared sync reset=true");
        host.Down = false;

        // The snapshot (same epoch, below the horizon) keeps A's pending write; the repeat is answered rev 3 from the
        // server's record, older than the snapshot, so the row is read back: deleted on the server, deleted here.
        await Until(() => a.Lines.Count("^shared sync reset=true") > resets, "the snapshot below the horizon");
        await Until(async () => await a.Replica.PendingCountAsync() == 0 && (await a.Book.LoadAsync(Profile)).Count == 0, "A dropping the row the host deleted");
        await a.HeardAsync(QuickKey);
        Check(host.Lines.Count("^shared put repeat$") == 1 && (await host.RowsAsync()).All(row => row.Key != QuickKey), "the host's row is not the one A was left with");
        Check(await a.Replica.ReadAsync(QuickKey) is null && (await a.Replica.KeysAsync(SharedCategories.Preferences + ":")).Count == 0);
        Console.WriteLine("PASS A write whose answer was lost, deleted on another device, then settled after a same-epoch snapshot by the host's older record is read back: the replica ends without the row, as the host has it");
    }

    // ---- A write the server will not keep, and one it would not read ----

    private static async Task RefusedWriteAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        await a.Book.SaveAsync(Profile, [new QuickReply("", "Kept", "On the host")]);
        await Until(async () => await a.Replica.PendingCountAsync() == 0, "the first write");
        // The server now answers A's writes refused, as one filing keys under another profile does: A's next write is
        // answered refused, and A takes the server's row back instead of keeping words the server never took.
        host.Serving = new RefusingPuts(host);
        // A new connection, which is served through it.
        var reconnects = a.Lines.Count("^shared sync reset=");
        host.Sever();
        await Until(() => a.Lines.Count("^shared sync reset=") > reconnects, "A reconnecting");
        await a.Book.SaveAsync(Profile, [new QuickReply("", "Refused", "Not on the host")]);
        await Until(async () => await a.Replica.PendingCountAsync() == 0 && (await a.Book.LoadAsync(Profile)).SingleOrDefault()?.Name == "Kept", "A taking the host's row back");
        Check(a.Lines.Has("^shared put refused n=1$") && (await host.RowsAsync()).Single().Rev == 1);
        // Where the server holds no row at all, the replica's goes.
        using var other = new TestServer(localKey: "google-direct:repaired");
        using var b = new Device(other, root.Sub("b"));
        await b.SyncedAsync();
        await b.Book.SaveAsync(Profile, [new QuickReply("", "Alone", "Never kept")]);
        await Until(async () => await b.Replica.PendingCountAsync() == 0 && (await b.Book.LoadAsync(Profile)).Count == 0, "B dropping what the host refused");
        await b.HeardAsync(QuickKey);
        Check((await other.RowsAsync()).Count == 0);

        // A refusal at the door (the server would not read the request) is not the server's answer about the key: the
        // write waits and goes again.
        var losing = new LosingAnswer(host) { RefuseNext = true };
        host.Serving = losing;
        // A new connection, which is served through it.
        var syncs = a.Lines.Count("^shared sync reset=");
        host.Sever();
        await Until(() => a.Lines.Count("^shared sync reset=") > syncs, "A reconnecting");
        await a.Book.SaveAsync(Profile, [new QuickReply("", "Later", "After a refusal")]);
        await Until(() => a.Lines.Has("^shared put failed reason=refused$"), "the refusal");
        Check(await a.Replica.PendingCountAsync() == 1 && (await a.Book.LoadAsync(Profile)).Single().Name == "Later", "a refused request dropped the write");
        host.Sever();
        await Until(async () => await a.Replica.PendingCountAsync() == 0, "the write going again after the reconnect");
        Check((await host.Store.GetAsync(new StateGetParams([QuickKey]))).Rows.Single().Value!.Value.GetRawText().Contains("Later"));
        Console.WriteLine("PASS A write the host answers refused is dropped and replaced by the host's row (or removed where the host has none), while a request refused at the door keeps its write queued and sends it again");
    }

    // ---- Writes folded before they go ----

    private static async Task FoldedAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        host.Down = true;
        host.Sever();
        await Until(() => !a.Client.IsConnected);
        for (var i = 1; i <= 5; i++) await a.Book.SaveAsync(Profile, [new QuickReply("", "Edit " + i, "Words " + i)]);
        // Folded as they are queued, so the queue holds one unsent write a key however long it waits.
        Check(await a.Replica.PendingCountAsync() == 1);
        host.Down = false;
        await Until(async () => await a.Replica.PendingCountAsync() == 0, "the folded write");
        // Five edits of one key, one put: the newest, with its own operation id.
        Check(host.Served.Count(ProtocolMethods.StatePut) == 1 && a.Lines.Has("^shared put n=1 conflicts=0 ms=\\d+$"));
        Check((await host.RowsAsync()).Single() is { Rev: 1 } row && row.Value!.Value.GetRawText().Contains("Edit 5"));
        Console.WriteLine("PASS Writes to one key queued while away are folded into the newest as they are queued: five edits, one queued write, one put");
    }

    // ---- Rows a client does not share ----

    // A row put straight into a store's file, as a server whose categories this client does not know would hold it.
    private static void Plant(string file, string key, string json, long rev, int since)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO rows(key, payload, rev, deleted, size, since, updated) VALUES($key, $payload, $rev, 0, $size, $since, 0); UPDATE meta SET rev = MAX(rev, $rev);";
        insert.Parameters.AddWithValue("$key", key);
        insert.Parameters.AddWithValue("$payload", System.Text.Encoding.UTF8.GetBytes(json));
        insert.Parameters.AddWithValue("$size", json.Length);
        insert.Parameters.AddWithValue("$rev", rev);
        insert.Parameters.AddWithValue("$since", since);
        insert.ExecuteNonQuery();
    }

    private static async Task ForwardAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        // The events below are appended to the log directly, so they reach A only through a feed already subscribed.
        await host.SubscribedAsync(0);
        // A's own rows that never leave it.
        var recents = PrivateState.KeyOf(Profile, "preferences", "emoji-recents");
        var cache = "cache:" + new string('E', 64);
        await a.Replica.WriteAsync(recents, "[\"mine\"]"u8.ToArray());
        await a.Replica.WriteAsync(cache, "{\"mine\":true}"u8.ToArray());
        async Task<bool> Untouched() => await a.Replica.ReadAsync(recents) is { } r && r.SequenceEqual("[\"mine\"]"u8.ToArray())
            && await a.Replica.ReadAsync(cache) is { } c && c.SequenceEqual("{\"mine\":true}"u8.ToArray());

        // A server that shares those keys at A's own version (as a newer or a wrong server would): in an event, a sync
        // and a snapshot, A takes none of them.
        var epoch = (await host.Store.SyncAsync(new StateSyncParams())).Epoch;
        Plant(host.StorePath, recents, "[\"theirs\"]", 1, 2);
        Plant(host.StorePath, cache, "{\"theirs\":true}", 1, 2);
        host.Log.AppendShared(new SharedChange(epoch, 1, [new SharedRow(recents, 1, Value("[\"theirs\"]"), false, 10) { Since = 2 }, new SharedRow(cache, 1, Value("{\"theirs\":true}"), false, 15) { Since = 2 }]));
        Check((await a.FrameAsync(epoch, 1)).Rows.Count == 2, "the host's rows did not reach A");
        // The replica moves its position in the step that applies the commit, so once it holds rev 1 it has made what
        // it would of it. That is the event's apply, or the sync the feed's first resync asks for when it reads the
        // planted rows first (the replica then skips the event as held); both judge the rows alike.
        await Until(async () => await a.Replica.PositionAsync() == (epoch, 1), "A applying the commit");
        Check(await Untouched(), "an event replaced a per-device row");
        // A server made anew holding those rows, which A cannot reach until they are planted, so its first connection
        // there reads them in its snapshot.
        host.Down = true;
        host.Sever();
        await Until(() => !a.Client.IsConnected, "A noticing");
        var fresh = host.Replace();
        await fresh.SyncAsync(new StateSyncParams());
        Plant(host.StorePath, recents, "[\"theirs\"]", 1, 2);
        Plant(host.StorePath, cache, "{\"theirs\":true}", 1, 2);
        var subscribed = host.Subscriptions;
        host.Down = false;
        await Until(() => a.Lines.Count("^shared sync reset=true") == 2, "the snapshot");
        Check(await Untouched(), "a snapshot replaced or dropped a per-device row");

        // A category newer than the caller's version stays on the server: not in a sync, a get or an event to a
        // connection of this build's version.
        var future = "future:" + new string('F', 64);
        var newer = ProtocolVersion.Current + 1;
        Plant(host.StorePath, future, "{\"later\":1}", 2, newer);
        Check((await fresh.SyncAsync(new StateSyncParams(), protocol: ProtocolVersion.Current)).Rows.All(row => row.Key != future)
            && (await fresh.SyncAsync(new StateSyncParams(), protocol: newer)).Rows.Any(row => row.Key == future));
        Check((await fresh.GetAsync(new StateGetParams([future]), protocol: ProtocolVersion.Current)).Rows.Count == 0
            && (await fresh.GetAsync(new StateGetParams([future]), protocol: newer)).Rows.Count == 1);
        // A's feed was last placed in the old server's log, so it starts at the new log's head when it subscribes there:
        // the commit goes in after that, or A is never handed it.
        await host.SubscribedAsync(subscribed);
        var freshEpoch = (await fresh.SyncAsync(new StateSyncParams())).Epoch;
        host.Log.AppendShared(new SharedChange(freshEpoch, 2, [new SharedRow(future, 2, Value("{\"later\":1}"), false, 11) { Since = newer }]));
        Check((await a.FrameAsync(freshEpoch, 2)).Rows.Count == 0 && await a.Replica.ReadAsync(future) is null, "a connection was given a category newer than its version");
        Console.WriteLine("PASS A client takes only the rows it shares itself (a per-device row offered by a host is left alone in events, syncs and snapshots), and a host gives a connection only the categories its version knows");
    }

    // ---- No shared frame below version 2 ----

    private static async Task OldConnectionAsync()
    {
        using var root = new Folder();
        using var host = NewHost(1);
        using var old = new Device(host, root.Sub("old"));
        await Until(() => old.Client.Version == 1, "a version 1 connection");
        host.Highest = ProtocolVersion.Current;
        using var current = new Device(host, root.Sub("current"));
        await current.SyncedAsync();
        await current.Book.SaveAsync(Profile, [new QuickReply("", "Hello", "World")]);
        await Until(() => current.SharedFrames >= 1, "the version 2 connection hearing the commit");
        // Fixed: a frame that should not be sent has no event to wait for, only time for it to arrive.
        await Task.Delay(100);
        Check(old.SharedFrames == 0, "a version 1 connection was sent a shared frame");
        Console.WriteLine("PASS A connection that negotiated version 1 is sent no shared frame; one that negotiated 2 is");
    }

    // ---- A root that was used in process ----

    private static async Task CarryAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        var stateDb = root.Sub("state.db");
        var inProcess = new MessageLink.Storage.SqlitePrivateStateStore(stateDb, new CopyingProtector());
        var unsettled = PrivateState.KeyOf(Profile, "refused", "unsettled");
        var scheduled = PrivateState.KeyOf(Profile, "scheduled", "all");
        await inProcess.WriteAsync(unsettled, "[{\"OperationId\":\"op-unknown\"}]"u8.ToArray());
        await inProcess.WriteAsync(scheduled, "[{\"Id\":\"s-1\"}]"u8.ToArray());
        await inProcess.WriteAsync("cache:" + new string('G', 64), "{}"u8.ToArray());
        SqliteConnection.ClearAllPools();
        var before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(stateDb)));
        var replica = root.Sub("replica");
        using (var a = new Device(host, replica, carryFrom: stateDb))
        {
            await a.SyncedAsync();
            // The sends of unknown outcome come along, so their warning stays and they are asked about; scheduled sends
            // and copies do not.
            Check(await a.Replica.ReadAsync(unsettled) is { } carried && carried.SequenceEqual("[{\"OperationId\":\"op-unknown\"}]"u8.ToArray()));
            Check(await a.Replica.ReadAsync(scheduled) is null && (await a.Replica.KeysAsync("cache:")).Count == 0, "the replica carried more than the unsettled sends");
            Check(a.Lines.Has("^shared replica made carried=1$") && await a.Replica.PendingCountAsync() == 0);
        }
        SqliteConnection.ClearAllPools();
        Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(stateDb))) == before, "state.db changed");
        // Only once, as the replica is made: what state.db holds later stays there.
        var later = PrivateState.KeyOf(NotificationIdentity.ProfileOf("google-direct:later")!, "refused", "unsettled");
        await inProcess.WriteAsync(later, "[]"u8.ToArray());
        using (var again = new Device(host, replica, carryFrom: stateDb))
        {
            await again.SyncedAsync();
            Check(await again.Replica.ReadAsync(later) is null && !again.Lines.Has("^shared replica made"), "the replica carried again");
        }
        SqliteConnection.ClearAllPools();
        Console.WriteLine("PASS A replica made on a root that was used in process carries, read-only and once, the sends of unknown outcome, and nothing else (no scheduled send, no copy)");
    }


    // ---- The refused sends' older name (protocol 35) ----

    // Until protocol 35 the refused sends were filed as outbox:. The PC's state.db and the replica each rename theirs
    // once, in place, the same value and digest; the carry reads a state.db that was not opened since; and a second run
    // finds nothing.
    private static async Task RefusedRenameAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("profile\nop-old"u8.ToArray()));
        string Old(string what) => SharedCategories.RefusedBefore + ":" + what;
        string New(string what) => SharedCategories.Refused.Prefix + what;
        void Raw(string file, string sql)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        List<string> Keys(string file, string table)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT key FROM {table} ORDER BY key";
            using var reader = command.ExecuteReader();
            var keys = new List<string>();
            while (reader.Read()) keys.Add(reader.GetString(0));
            return keys;
        }

        // A state.db holding its unsettled sends under the older name, outbox:. The replica made on it carries them
        // under refused:, and state.db stays as it was.
        var stateDb = root.Sub("state.db");
        await new MessageLink.Storage.SqlitePrivateStateStore(stateDb, new CopyingProtector()).WriteAsync("cache:" + digest, "{}"u8.ToArray());
        Raw(stateDb, $"INSERT INTO private_state(key, payload, updated) VALUES('{Old(digest)}', X'5B5D', 1)");
        SqliteConnection.ClearAllPools();
        var before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(stateDb)));
        var replica = root.Sub("replica");
        using (var device = new Device(host, replica, carryFrom: stateDb))
        {
            await device.SyncedAsync();
            Check(await device.Replica.ReadAsync(New(digest)) is { } carried && carried.SequenceEqual("[]"u8.ToArray()) && await device.Replica.ReadAsync(Old(digest)) is null,
                "the carry left a send of unknown outcome under its older name");
            Check(device.Lines.Has("^shared replica made carried=1$"));
        }
        SqliteConnection.ClearAllPools();
        Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(stateDb))) == before, "the carry changed state.db");

        // A replica holding copies under outbox: they take the new name when it opens, its own and the
        // host's alike, with their revs. Once is enough: opened again, nothing moves.
        var replicaDb = Path.Combine(replica, ReplicatedStateStore.FileName);
        var other = new string('B', 64);
        Raw(replicaDb, $"UPDATE rows SET key = '{Old(digest)}' WHERE key = '{New(digest)}'; INSERT INTO rows(key, payload, rev, updated) VALUES('{Old(other)}', X'7B7D', 0, 1)");
        SqliteConnection.ClearAllPools();
        Check(Keys(replicaDb, "rows").Count(key => key.StartsWith(Old(""), StringComparison.Ordinal)) == 2);
        using (var device = new Device(host, replica))
        {
            await device.SyncedAsync();
            Check(await device.Replica.ReadAsync(New(digest)) is not null && await device.Replica.ReadAsync(New(other)) is not null, "the replica's copies kept their older name");
            Check(!(await device.Replica.KeysAsync(Old(""))).Any(), "a copy is held under both names");
        }
        SqliteConnection.ClearAllPools();
        var renamed = Keys(replicaDb, "rows");
        using (var device = new Device(host, replica)) await device.SyncedAsync();
        SqliteConnection.ClearAllPools();
        Check(Keys(replicaDb, "rows").SequenceEqual(renamed), "a second open moved the rows again");

        // state.db itself, when the app opens it: renamed in place, the rest untouched. Where both names are there (a
        // build from before 35 ran after a rename and saved, as it loads, the list it read under the older name, which
        // held nothing), the renamed row stays.
        var opened = new MessageLink.Storage.SqlitePrivateStateStore(stateDb, new CopyingProtector());
        Check(await opened.ReadAsync(New(digest)) is { } moved && moved.SequenceEqual("[]"u8.ToArray()) && await opened.ReadAsync(Old(digest)) is null
            && await opened.ReadAsync("cache:" + digest) is not null, "state.db kept the older name");
        SqliteConnection.ClearAllPools();
        Raw(stateDb, $"INSERT INTO private_state(key, payload, updated) VALUES('{Old(digest)}', X'5B315D', 2)");
        SqliteConnection.ClearAllPools();

        // A replica made on such a state.db carries the renamed row, as state.db's own rename keeps it.
        using (var device = new Device(host, root.Sub("replica-both"), carryFrom: stateDb))
        {
            await device.SyncedAsync();
            Check(await device.Replica.ReadAsync(New(digest)) is { } both && both.SequenceEqual("[]"u8.ToArray()), "the carry took the older name's row over the renamed one");
        }
        SqliteConnection.ClearAllPools();
        var again = new MessageLink.Storage.SqlitePrivateStateStore(stateDb, new CopyingProtector());
        Check(await again.ReadAsync(New(digest)) is { } kept && kept.SequenceEqual("[]"u8.ToArray()) && Keys(stateDb, "private_state").Count(key => key.StartsWith(Old(""), StringComparison.Ordinal)) == 0,
            "state.db's rename let the older name's row replace the renamed one");
        SqliteConnection.ClearAllPools();

        // In a replica the later rev stays, a tombstone among them (a build from before 35 took the host's dismissal
        // under the older name); an equal rev keeps the renamed row.
        var dismissed = new string('C', 64);
        Raw(replicaDb, $"INSERT INTO rows(key, payload, rev, updated) VALUES('{New(dismissed)}', X'7B7D', 0, 1), ('{Old(dismissed)}', NULL, 1, 2)");
        Raw(replicaDb, $"INSERT INTO rows(key, payload, rev, updated) VALUES('{Old(other)}', X'5B5D', 0, 2)");
        SqliteConnection.ClearAllPools();
        using (var device = new Device(host, replica)) await device.SyncedAsync();
        SqliteConnection.ClearAllPools();
        Check(Payload(replicaDb, New(dismissed)) is (true, null) && Payload(replicaDb, Old(dismissed)) is (false, _), "the dismissal under the older name lost to the renamed row");
        Check(Payload(replicaDb, New(other)) is (true, { } same) && same.SequenceEqual("{}"u8.ToArray()) && Payload(replicaDb, Old(other)) is (false, _), "an equal rev did not keep the renamed row");
        Console.WriteLine("PASS The refused sends' older name (outbox:) is renamed once, in place, in state.db and in a replica, with values and revs kept; the carry reads a state.db not opened since without changing it; a second open moves nothing; and where both names are there, state.db and the carry keep the renamed row and a replica the later rev");
    }

    // The live shared event to a client below 35 names a refused send outbox:, as its sync does, and a client's own
    // reader takes it as refused:.
    private static async Task RefusedEventAsync()
    {
        using var host = NewHost(ProtocolVersion.RefusedRows - 1);
        var raw = new List<string>();
        var channel = new Recording(await host.Connect(CancellationToken.None), raw);
        using var client = new ProtocolClient(channel, "0.0.0-test");
        var heard = new List<string>();
        client.SharedChanged += (_, change) => { lock (heard) heard.AddRange(change.Rows.Select(row => row.Key)); };
        using var stop = new CancellationTokenSource();
        var feed = new RealtimeFeedProxy(client) { RetryDelay = TimeSpan.FromMilliseconds(20) }.RunAsync((_, _) => Task.CompletedTask, stop.Token);
        await client.CallAsync<StateSyncParams, StateSyncResult>(ProtocolMethods.StateSync, new StateSyncParams());
        // The sync can be answered before the feed subscribes, and a feed that subscribes after a commit starts past it.
        await host.SubscribedAsync(0);
        Check(client.Version == ProtocolVersion.RefusedRows - 1);
        var key = SharedCategories.Refused.KeyOf(Profile, "op-event");
        var older = SharedCategories.ToWire(key, ProtocolVersion.RefusedRows - 1);
        await host.Store.WriteOwnBatchAsync([(key, "{\"OperationId\":\"op-event\"}"u8.ToArray())]);
        await Until(() => { lock (heard) return heard.Contains(key); }, "the refused send's event");
        await host.Store.WriteOwnBatchAsync([(key, null)]);
        await Until(() => { lock (raw) return raw.Count(frame => frame.Contains(older, StringComparison.Ordinal)) >= 2; }, "the dismissal's event");
        lock (raw) Check(raw.Any(frame => frame.Contains(older, StringComparison.Ordinal)) && !raw.Any(frame => frame.Contains(key, StringComparison.Ordinal)),
            "a client below 35 was sent the refused send under its new name");
        stop.Cancel();
        try { await feed.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        Console.WriteLine("PASS A client below 35 is sent a refused send and its dismissal as outbox: in the live shared event, and its reader takes them as refused:");
    }

    // A connection that keeps a copy of every frame it reads.
    private sealed class Recording : IFrameChannel
    {
        private readonly IFrameChannel inner;
        private readonly System.Threading.Channels.Channel<string> copied = System.Threading.Channels.Channel.CreateUnbounded<string>();

        public Recording(IFrameChannel inner, List<string> frames)
        {
            this.inner = inner;
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var frame in inner.Incoming.ReadAllAsync())
                    {
                        lock (frames) frames.Add(frame);
                        await copied.Writer.WriteAsync(frame);
                    }
                }
                finally { copied.Writer.TryComplete(); }
            });
        }

        public System.Threading.Channels.ChannelReader<string> Incoming => copied.Reader;
        public ValueTask SendAsync(string frame, CancellationToken cancellationToken = default) => inner.SendAsync(frame, cancellationToken);
        public void Close() => inner.Close();
    }

    private static (bool Found, byte[]? Payload) Payload(string file, string key)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM rows WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (true, reader.IsDBNull(0) ? null : (byte[])reader[0]) : (false, null);
    }

    // ---- The real data is a client only of its own server, or of the server it uses ----

    // The real-data refusal: with no marker (this folder holds none) the real data is refused in `local` and `remote`.
    // The ways in are its own server (claimed at a first launch) and the very server the marker and
    // the settings name, and `local` never (ServerSetupChecks holds the rest of the rule).

    private static void RealData()
    {
        using var folder = new Folder();
        foreach (var setting in new[] { "local", ProtocolMode.RemoteSetting })
        {
            var refused = ProtocolMode.Choose(setting, folder.Path, isRealData: _ => true);
            Check(refused is { Refused: true, RealData: true } && refused.Lines.SequenceEqual([$"protocol refused reason=real_data mode={setting}"])
                && refused.RefusalText.StartsWith("Message Link can't use a Message Link Server this way with this data.", StringComparison.Ordinal), setting + " was not refused on the real data");
            Check(!ProtocolMode.Choose(setting, folder.Path, isRealData: _ => false).Refused, setting + " was refused on a scratch root");
        }
        // Any other setting runs the real data's own server.
        foreach (var setting in new[] { "loopback", null })
            Check(ProtocolMode.Choose(setting, folder.Path, isRealData: _ => true) is { Refused: false, RealData: false, OwnServer: true }, (setting ?? "unset") + " was refused on the real data");
        var program = Regex.Replace(Source("src/MessageLink.App/Program.cs"), "//[^\\r\\n]*", "");
        // The settling refusal's own block, up to the run marker: a refused run writes nothing.
        var start = program.IndexOf("is { Refused: true } refusal)", StringComparison.Ordinal);
        var end = start < 0 ? -1 : program.IndexOf("PreviousExit = RunMarker.Begin(RunMarkerPath);", start, StringComparison.Ordinal);
        Check(start >= 0 && end > start, "the settling refusal's block was not found");
        var block = program[start..end];
        Check(!program.Contains("refusal.Lines", StringComparison.Ordinal) && !block.Contains("AppLog", StringComparison.Ordinal),
            "a refused run writes to the data folder (its log)");
        Console.WriteLine("PASS MESSAGELINK_PROTOCOL=local or remote on the real data, with no server of its own or elsewhere, refuses the launch with its own sentence and writes nothing; any other setting runs its own server");
    }

    // ---- Settings' storage view ----

    private static async Task StorageAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        var (writes, _) = MessageLink.Storage.SqlitePrivateStateStore.WriteTotals;
        await a.Replica.WriteAsync("cache:" + new string('H', 64), "{}"u8.ToArray());
        Check(MessageLink.Storage.SqlitePrivateStateStore.WriteTotals.Writes > writes, "a replica write was not counted");
        Check((await a.Replica.CompactAsync()).Outcome == "ok" && a.Replica is MessageLink.Storage.ICompactableStore);
        Check(StorageUsage.Classify(Path.Combine(ReplicatedStateStore.FolderName, "local", "state.db")) == StorageUsage.State
            && StorageUsage.Classify(Path.Combine(ReplicatedStateStore.FolderName, "local", "state.db-journal")) == StorageUsage.State);
        Check(Source("src/MessageLink.App/WindowPorts.cs").Contains("GetService<IPrivateStateStore>() as ICompactableStore", StringComparison.Ordinal));
        Console.WriteLine("PASS The replica compacts from Settings' storage view, counts in the protected state's write totals, and is measured with it");
    }

    // ---- Rows that stay on the device ----

    private static async Task PerDeviceAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        var recents = PrivateState.KeyOf(Profile, "preferences", "emoji-recents");
        var cache = "cache:" + new string('D', 64);
        await a.Replica.WriteAsync(recents, "[\"x\"]"u8.ToArray());
        await a.Replica.WriteAsync(cache, "{\"rows\":[]}"u8.ToArray());
        await a.Replica.WriteInPlaceAsync(cache, "{\"rows\":[1]}"u8.ToArray());
        Check(await a.Replica.AddAsync("draft-unfiled:x", "{}"u8.ToArray()) && !await a.Replica.AddAsync("draft-unfiled:x", "{}"u8.ToArray()));
        // Held here, read back here, never queued and never sent.
        Check(await a.Replica.ReadAsync(recents) is { } r && r.SequenceEqual("[\"x\"]"u8.ToArray()) && await a.Replica.ReadAsync(cache) is { Length: > 0 });
        Check(await a.Replica.PendingCountAsync() == 0 && host.Served.Count(ProtocolMethods.StatePut) == 0 && (await host.RowsAsync()).Count == 0);
        // A quick replies row filed under a profile that is not this client's own is not one it shares.
        using var stranger = new Device(host, root.Sub("c"), localKey: "google-direct:another-device");
        await stranger.SyncedAsync();
        await stranger.Replica.WriteAsync(QuickKey, "[]"u8.ToArray());
        Check(await stranger.Replica.PendingCountAsync() == 0, "a row under another profile was queued");
        // A value that is not JSON stays on the device and says so.
        await a.Replica.WriteAsync(QuickKey, [0xFF, 0x00]);
        Check(await a.Replica.PendingCountAsync() == 0 && a.Lines.Has("^shared write kept reason=not_json$"));
        // The cache trim of state.db holds in the replica too.
        for (var i = 0; i < 70; i++) await a.Replica.WriteAsync($"cache:{i:D3}", "{}"u8.ToArray());
        Check((await a.Replica.KeysAsync("cache:")).Count == 64, "the replica keeps more copies than state.db");
        Console.WriteLine("PASS Per-device rows (emoji recents beside the quick replies, cache copies, unfiled words) stay in the replica, never queued or sent; a row under another profile or a value that is not JSON stays too, and the cache trim of state.db holds");
    }

    // ---- A snapshot: another file, or a position below the horizon ----

    private static async Task ResetAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        // Another device's quick replies, which A takes on its first sync.
        await host.Store.PutAsync(new StatePutParams("op-first", [new SharedWrite(QuickKey, Value("[{\"Id\":\"f\",\"Name\":\"First\",\"Text\":\"From elsewhere\"}]"))]));
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        Check((await a.Book.LoadAsync(Profile)).Single().Name == "First");
        var (firstEpoch, _) = await a.Replica.PositionAsync();

        // The server's file is made anew (another epoch) while A is away. A's snapshot replaces what it held from the
        // old space: the row goes, and A is told.
        host.Down = true;
        host.Sever();
        await Until(() => !a.Client.IsConnected);
        var empty = host.Replace();
        host.Down = false;
        await Until(() => a.Lines.Count("^shared sync reset=true") == 2, "the first snapshot");
        Check((await a.Book.LoadAsync(Profile)).Count == 0, "the old space's row survived the snapshot");
        await a.HeardAsync(QuickKey);
        var (epoch, _) = await a.Replica.PositionAsync();
        Check(epoch != firstEpoch && epoch == (await empty.SyncAsync(new StateSyncParams())).Epoch);

        // Again, but A writes while away and another device writes in the new space: the snapshot keeps A's pending
        // write over the other device's row, and then sends it, so the server ends with A's words.
        host.Down = true;
        host.Sever();
        await Until(() => !a.Client.IsConnected);
        await a.Book.SaveAsync(Profile, [new QuickReply("", "Mine", "Written on A")]);
        var fresh = host.Replace();
        await fresh.PutAsync(new StatePutParams("op-other", [new SharedWrite(QuickKey, Value("[{\"Id\":\"z\",\"Name\":\"Theirs\",\"Text\":\"Other device\"}]"))]));
        host.Down = false;
        await Until(() => a.Lines.Count("^shared sync reset=true") == 3, "the second snapshot");
        await Until(async () => await a.Replica.PendingCountAsync() == 0, "A's write being sent after the snapshot");
        Check((await a.Book.LoadAsync(Profile)).Single().Name == "Mine", "the snapshot replaced a pending write");
        Check((await host.Store.GetAsync(new StateGetParams([QuickKey]))).Rows.Single() is { Rev: 2 } row && row.Value!.Value.GetRawText().Contains("Mine", StringComparison.Ordinal));
        Console.WriteLine("PASS A server whose space was made anew gives the client a snapshot: the replica drops the shared rows it held from the old space, keeps and then sends its pending write, and takes the new epoch");
    }

    private static async Task HorizonAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        await host.Store.PutAsync(new StatePutParams("op-x", [new SharedWrite(QuickKey, Value("[{\"Id\":\"x\",\"Name\":\"Old\",\"Text\":\"Deleted later\"}]"))]));
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        Check((await a.Book.LoadAsync(Profile)).Single().Name == "Old");

        // Away for over 90 days: the row was deleted and that delete forgotten, so an incremental read would never say
        // it went. (The commit that lets the store forget it is a contact's name, which A takes only by a sync.)
        host.Down = true;
        host.Sever();
        await Until(() => !a.Client.IsConnected);
        await host.Store.PutAsync(new StatePutParams("op-delete", [new SharedWrite(QuickKey)]));
        host.Clock.Now += TimeSpan.FromDays(91);
        await host.Store.PutAsync(new StatePutParams("op-after", [new SharedWrite(OtherKey, Value("\"Other\""))]));
        Check(host.Lines.Has("^shared store pruned applied=\\d+ tombstones=1$"));
        // A server that restarted remembers no events, so the feed cannot hand over the delete either: only state.sync
        // can bring the client up to date.
        host.RestartLog();
        host.Down = false;

        // Below the horizon: a snapshot, which drops the deleted row.
        await Until(() => a.Lines.Count("^shared sync reset=true") == 2, "the snapshot below the horizon");
        Check((await a.Book.LoadAsync(Profile)).Count == 0, "a row deleted while the client was away survived");
        await a.HeardAsync(QuickKey);
        Console.WriteLine("PASS A client whose position is below the horizon (a delete it missed was forgotten) gets a snapshot, which drops the deleted row");
    }


    // ---- Never held ----

    // A create-only write with neverHeld holds only where the server keeps no row for the key at all: a delete's row
    // means someone turned the setting off since, which a value carried from before the rows must not undo. Plain
    // ifRev 0 still writes over a delete, and neverHeld rides only on ifRev 0.
    private static async Task NeverHeldAsync()
    {
        using var folder = new Folder();
        var store = NewStore(folder.Path);
        var cleared = SharedCategories.ContactName.KeyOf(Profile, "contact:cleared");
        var live = SharedCategories.ContactName.KeyOf(Profile, "contact:live");
        var fresh = SharedCategories.ContactName.KeyOf(Profile, "contact:fresh");
        var plain = SharedCategories.ContactName.KeyOf(Profile, "contact:plain");
        await store.PutAsync(new StatePutParams("op-1", [new SharedWrite(cleared, Value("\"Old\"")), new SharedWrite(live, Value("\"Kept\"")), new SharedWrite(plain, Value("\"Old\""))]));
        await store.PutAsync(new StatePutParams("op-2", [new SharedWrite(cleared), new SharedWrite(plain)]));
        SharedWrite Moved(string key) => new(key, Value("\"Moved\""), 0, SharedWriteCondition.NeverHeld);
        var results = (await store.PutAsync(new StatePutParams("op-3", [Moved(cleared), Moved(live), Moved(fresh), new SharedWrite(plain, Value("\"Moved\""), 0)]))).Results;
        Check(results[0] is { Status: SharedWriteStatus.Conflict, Rev: 2, Current: { Deleted: true, Rev: 2 } }, "neverHeld wrote over a delete: " + results[0]);
        Check(results[1] is { Status: SharedWriteStatus.Conflict, Rev: 1, Current.Deleted: false }, "neverHeld wrote over a live row");
        Check(results[2] is { Status: SharedWriteStatus.Written, Rev: 3 } && results[3] is { Status: SharedWriteStatus.Written, Rev: 3 }, "a key never held, or plain ifRev 0 over a delete, was not written");
        var rows = (await store.GetAsync(new StateGetParams([cleared, live, fresh]))).Rows.ToDictionary(row => row.Key);
        Check(rows[cleared].Deleted && rows[live].Value!.Value.GetString() == "Kept" && rows[fresh].Value!.Value.GetString() == "Moved", "the rows after the put");
        // Only beside ifRev 0: with none, or another rev, the put is refused whole.
        foreach (var ifRev in new long?[] { null, 1 })
        {
            var refused = false;
            try { await store.PutAsync(new StatePutParams("op-bad-" + ifRev, [new SharedWrite(fresh, Value("\"x\""), ifRev, SharedWriteCondition.NeverHeld)])); }
            catch (ProtocolException) { refused = true; }
            Check(refused, "neverHeld was taken beside ifRev " + (ifRev?.ToString() ?? "none"));
        }
        Console.WriteLine("PASS A create-only write with neverHeld is written only where the key has no row at all: it loses to a delete's row and to a live one, while plain ifRev 0 still writes over a delete, and neverHeld beside no ifRev or another rev is refused");
    }

    // ---- A condition read in another space ----

    // Revs are numbered again in a space made anew, so a write's IfRev from the old space could match a different row
    // of the new one. The server judges it: a put that names another epoch has every write with a rev above 0
    // answered conflict, and keeps nothing of it. A create-only write names no rev: it is judged in this space.
    private static async Task ConditionFromAnotherSpaceAsync()
    {
        using var folder = new Folder();
        var store = NewStore(folder.Path);
        var epoch = (await store.SyncAsync(new StateSyncParams())).Epoch;
        var other = SharedCategories.PrivateReadingKey(Profile, "messenger");
        Check((await store.PutAsync(new StatePutParams("op-1", [new SharedWrite(QuickKey, Value("[1]"))]))).Results.Single() is { Status: SharedWriteStatus.Written, Rev: 1 });
        // The space's own epoch, no epoch (an older client), and another epoch.
        Check((await store.PutAsync(new StatePutParams("op-2", [new SharedWrite(QuickKey, Value("[2]"), 1)], epoch))).Results.Single().Status == SharedWriteStatus.Written);
        Check((await store.PutAsync(new StatePutParams("op-3", [new SharedWrite(QuickKey, Value("[3]"), 2)]))).Results.Single().Status == SharedWriteStatus.Written);
        var lost = (await store.PutAsync(new StatePutParams("op-4", [new SharedWrite(QuickKey, Value("[4]"), 3)], "another-space"))).Results.Single();
        Check(lost is { Status: SharedWriteStatus.Conflict, Current.Rev: 3 }, "a condition from another space held: " + lost.Status);
        Check((await store.GetAsync(new StateGetParams([QuickKey]))).Rows.Single() is { Rev: 3 } kept && kept.Value!.Value.GetRawText() == "[3]", "a condition from another space wrote");
        // Create-only names no rev, so it is judged in the space it reaches: written where there is no row, conflict
        // over a live one, and with neverHeld conflict over this space's delete too. A write with no condition is not
        // judged by the epoch.
        var created = (await store.PutAsync(new StatePutParams("op-5", [new SharedWrite(other, Value("1"), 0)], "another-space"))).Results.Single();
        Check(created.Status == SharedWriteStatus.Written && (await store.GetAsync(new StateGetParams([other]))).Rows.Single().Value!.Value.GetRawText() == "1", "a create-only write from another space was not kept where this space has no row");
        Check((await store.PutAsync(new StatePutParams("op-6", [new SharedWrite(QuickKey, Value("[6]"), 0)], "another-space"))).Results.Single() is { Status: SharedWriteStatus.Conflict, Current.Rev: 3 },
            "a create-only write from another space wrote over a live row");
        var name = SharedCategories.ContactName.KeyOf(Profile, "contact:gone");
        var fresh = SharedCategories.ContactName.KeyOf(Profile, "contact:fresh");
        await store.PutAsync(new StatePutParams("op-7", [new SharedWrite(name, Value("\"Old\""))]));
        await store.PutAsync(new StatePutParams("op-8", [new SharedWrite(name)]));
        var moved = (await store.PutAsync(new StatePutParams("op-9", [new SharedWrite(name, Value("\"Moved\""), 0, SharedWriteCondition.NeverHeld), new SharedWrite(fresh, Value("\"Moved\""), 0, SharedWriteCondition.NeverHeld)], "another-space"))).Results;
        Check(moved[0].Status == SharedWriteStatus.Conflict && moved[1].Status == SharedWriteStatus.Written, "neverHeld from another space was not judged by this space's rows");
        Check((await store.PutAsync(new StatePutParams("op-10", [new SharedWrite(QuickKey, Value("[10]"))], "another-space"))).Results.Single().Status == SharedWriteStatus.Written);
        Console.WriteLine("PASS A put that names another epoch has every write with a rev above 0 answered conflict (nothing kept), while a create-only write, neverHeld too, is judged by the rows of the space it reaches, and a put with the space's own epoch, with none (an older client) or an unconditional write is judged as before");
    }

    // The same, end to end: A's conditional write waits offline from the old space (its rev 1), the server's file is
    // made anew and another device writes its own rev 1 there, and A's snapshot comes before its write goes. The write
    // must lose, and A must end with the server's row.
    private static async Task PendingConditionAcrossAResetAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        var key = SharedCategories.PrivateReadingKey(Profile, "instagram");
        await host.Store.PutAsync(new StatePutParams("op-old", [new SharedWrite(key, Value("true"))]));
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        var (_, oldRev, oldEpoch) = await a.Replica.ReadWithRevAsync(key);
        Check(oldRev == 1, "the setup: the old space's rev");
        host.Down = true;
        host.Sever();
        await Until(() => !a.Client.IsConnected);
        // Turning private reading off, conditional on the rev it was chosen against.
        await a.Replica.WriteIfAsync(key, "false"u8.ToArray(), oldRev, oldEpoch);
        Check(await a.Replica.PendingCountAsync() == 1);
        var fresh = host.Replace();
        await fresh.PutAsync(new StatePutParams("op-new", [new SharedWrite(key, Value("true"))]));
        Check((await fresh.GetAsync(new StateGetParams([key]))).Rows.Single().Rev == 1, "the setup: the new space numbers from 1 again");
        host.Down = false;
        await Until(() => a.Lines.Count("^shared sync reset=true") == 2, "the snapshot of the new space");
        await Until(async () => await a.Replica.PendingCountAsync() == 0, "A's write being answered");
        Check((await fresh.GetAsync(new StateGetParams([key]))).Rows.Single() is { Rev: 1 } row && row.Value!.Value.GetBoolean(), "the old space's condition overwrote the new space's private reading");
        await Until(async () => await a.Replica.ReadAsync(key) is { } held && Encoding.UTF8.GetString(held) == "true", "A taking the host's row");
        Console.WriteLine("PASS A conditional write that waited offline across a reset (its rev from the old space) loses to the new space's row instead of matching it by number, and the replica ends with the host's row");
    }

    // A create-only write queued offline in the old space (a moved name file, and a saved message's create-only
    // write), then the server's file is made anew: both are written in the new space when A comes back, since neither
    // names a rev of the old one. A create-only write that meets a row the new space holds still loses to it.
    private static async Task CreateOnlyAcrossAResetAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        var moved = SharedCategories.ContactName.KeyOf(Profile, "contact:moved");
        var created = SharedCategories.ContactName.KeyOf(Profile, "contact:created");
        var taken = SharedCategories.ContactName.KeyOf(Profile, "contact:taken");
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        var (_, _, oldEpoch) = await a.Replica.ReadWithRevAsync(moved);
        Check(oldEpoch is not null, "the setup: A holds the old space's epoch");
        host.Down = true;
        host.Sever();
        await Until(() => !a.Client.IsConnected);
        await a.Replica.WriteIfNeverHeldAsync(moved, "\"Moved\""u8.ToArray());
        await a.Replica.WriteIfAsync(created, "\"Created\""u8.ToArray(), 0, oldEpoch);
        await a.Replica.WriteIfNeverHeldAsync(taken, "\"Mine\""u8.ToArray());
        Check(await a.Replica.PendingCountAsync() == 3);
        var fresh = host.Replace();
        await fresh.PutAsync(new StatePutParams("op-new", [new SharedWrite(taken, Value("\"Theirs\""))]));
        host.Down = false;
        await Until(() => a.Lines.Count("^shared sync reset=true") == 2, "the snapshot of the new space");
        await Until(async () => await a.Replica.PendingCountAsync() == 0, "A's writes being answered");
        var rows = (await fresh.GetAsync(new StateGetParams([moved, created, taken]))).Rows.ToDictionary(row => row.Key, row => row.Value!.Value.GetString());
        Check(rows.GetValueOrDefault(moved) == "Moved" && rows.GetValueOrDefault(created) == "Created", "a create-only write queued before the space was made anew was dropped");
        Check(rows[taken] == "Theirs", "a create-only write from the old space wrote over the new space's row");
        await Until(async () => await a.Replica.ReadAsync(taken) is { } held && Encoding.UTF8.GetString(held) == "\"Theirs\"", "A taking the new space's row");
        Console.WriteLine("PASS Create-only writes queued offline before the server's shared store was made anew are written in the new store when the client comes back, while one that meets a row the new store holds loses to it");
    }

    // A condition from another space that finds no row at all (the new space holds none for the key): the server
    // answers conflict with no row, and the replica must not keep the value it queued ("not private"): it takes the
    // server's none, which reads as private.
    private static async Task ConflictWithNoRowClearsTheStaleValueAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        var key = SharedCategories.PrivateReadingKey(Profile, "instagram");
        await host.Store.PutAsync(new StatePutParams("op-old", [new SharedWrite(key, Value("true"))]));
        using var a = new Device(host, root.Sub("a"));
        await a.SyncedAsync();
        var (_, rev, epoch) = await a.Replica.ReadWithRevAsync(key);
        host.Down = true;
        host.Sever();
        await Until(() => !a.Client.IsConnected);
        await a.Replica.WriteIfAsync(key, "false"u8.ToArray(), rev, epoch);
        var fresh = host.Replace();
        host.Down = false;
        await Until(() => a.Lines.Count("^shared sync reset=true") == 2, "the snapshot of the new space");
        await Until(async () => await a.Replica.PendingCountAsync() == 0, "A's write being answered");
        Check((await fresh.GetAsync(new StateGetParams([key]))).Rows.Count == 0, "the write landed in the new space");
        await Until(async () => await a.Replica.ReadAsync(key) is null, "the replica taking the host's none");
        Console.WriteLine("PASS A conditional write from another space that finds no row is answered conflict with none, and the replica drops the value it queued instead of keeping it");
    }

    // A write queued without an epoch is read by the server as "the space's own". The migration labels it with the
    // epoch the replica holds, which is the one its rev was read in, so it still loses when the server was made anew
    // before the upgraded app connects.
    private static async Task QueuedBeforeTheEpochColumnAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        var key = SharedCategories.PrivateReadingKey(Profile, "instagram");
        await host.Store.PutAsync(new StatePutParams("op-old", [new SharedWrite(key, Value("true"))]));
        var folder = root.Sub("a");
        using (var older = new Device(host, folder))
        {
            await older.SyncedAsync();
            var (_, rev, epoch) = await older.Replica.ReadWithRevAsync(key);
            host.Down = true;
            host.Sever();
            await Until(() => !older.Client.IsConnected);
            await older.Replica.WriteIfAsync(key, "false"u8.ToArray(), rev, epoch);
            Check(await older.Replica.PendingCountAsync() == 1);
        }
        // The file as the older build left it: no epoch on the queued write, and no never_held column.
        SqliteConnection.ClearAllPools();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, ReplicatedStateStore.FileName), Pooling = false }.ToString()))
        {
            connection.Open();
            using var drop = connection.CreateCommand();
            drop.CommandText = "ALTER TABLE pending DROP COLUMN epoch; ALTER TABLE pending DROP COLUMN never_held";
            drop.ExecuteNonQuery();
        }
        var fresh = host.Replace();
        await fresh.PutAsync(new StatePutParams("op-new", [new SharedWrite(key, Value("true"))]));
        host.Down = false;
        using var upgraded = new Device(host, folder);
        await Until(() => upgraded.Lines.Count("^shared sync reset=true") == 1, "the snapshot of the new space");
        await Until(async () => await upgraded.Replica.PendingCountAsync() == 0, "the old write being answered");
        Check((await fresh.GetAsync(new StateGetParams([key]))).Rows.Single() is { Rev: 1 } row && row.Value!.Value.GetBoolean(), "a write queued by an older build turned reading off in a space made anew");
        Console.WriteLine("PASS A conditional write queued by a build from before the epoch was kept is labelled by the migration with the replica's epoch, so it loses to a space made anew instead of matching its rev 1");
    }

    // ---- A value too large to travel with its row ----

    private static async Task LargeValueAsync()
    {
        using var root = new Folder();
        using var host = NewHost();
        using var a = new Device(host, root.Sub("a"));
        using var b = new Device(host, root.Sub("b"));
        await a.SyncedAsync();
        await b.SyncedAsync();
        // The largest book there is: 50 replies of 2,000 characters, well over the 64 KiB a row carries inline.
        var book = Enumerable.Range(0, QuickReplyBook.MaxEntries).Select(i => new QuickReply("", "Reply " + i, new string((char)('a' + i % 26), QuickReplyBook.MaxTextLength))).ToList();
        await a.Book.SaveAsync(Profile, book);
        await Until(async () => (await b.Book.LoadAsync(Profile)).Count == QuickReplyBook.MaxEntries, "B holding the large book");
        Check(host.Served.Count(ProtocolMethods.StateGet) >= 1, "the large value was not read by its key");
        var row = (await host.Store.SyncAsync(new StateSyncParams())).Rows.Single();
        Check(row is { Value: null, Deleted: false } && row.Size > SharedLimits.InlineBytes, "a large row came inline in a page");
        Check((await b.Book.LoadAsync(Profile)).Select(reply => reply.Text).SequenceEqual(book.Select(reply => reply.Text)));
        Console.WriteLine($"PASS The largest quick replies book ({row.Size / 1024} KiB) travels by its size in the event and the page, and the other client reads it whole with state.get");
    }

    // ---- Who registers what ----

    // The replica reaches the server only through what it is given: the connection as it follows it, which asks nothing
    // (IConnectionView), and the shared state, which writes rows (ISharedState); the rest are local paths and the log. It
    // takes nothing else of the protocol, and no field of it or of a type nested in it (its closures and state machines
    // too) holds the client or anything
    // made over it, so nothing it keeps leads to a provider's mutation.
    private static async Task NoPathToMutationsAsync()
    {
        var replica = typeof(ReplicatedStateStore);
        Check(replica.GetConstructors() is [var constructor] && constructor.GetParameters().Select(parameter => parameter.ParameterType)
            .SequenceEqual([typeof(string), typeof(IStateProtector), typeof(IConnectionView), typeof(ISharedState), typeof(IAccessTokenStore), typeof(Action<string>), typeof(string), typeof(PreferenceFolders)]),
            "the replica's constructor takes more than the connection's view and the shared state");
        static IEnumerable<Type> Nested(Type type) => [type, .. type.GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).SelectMany(Nested)];
        static bool OverClient(Type type) => type == typeof(ProtocolClient) ||
            type.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .Any(made => made.GetParameters().Any(parameter => parameter.ParameterType == typeof(ProtocolClient)));
        var held = Nested(replica).SelectMany(type => type.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static)).ToArray();
        Check(held.Length > 20, "the look at the replica's fields found " + held.Length);
        var leading = held.Where(field => OverClient(field.FieldType)).Select(field => field.DeclaringType!.Name + "." + field.Name).ToArray();
        Check(leading.Length == 0, "the replica holds the client or something made over it: " + string.Join(", ", leading));
        // The view a client hands out is not the client, and what it raises names the view, so neither leads back to it.
        // A bare dispatcher: only a client's view of a connection is checked, which needs nothing served.
        var (near, far) = LoopbackChannel.CreatePair();
        _ = new ProtocolDispatcher(far, new ProtocolServices(), "0.0.0-test").Start();
        using var client = new ProtocolClient(near, "0.0.0-test");
        var senders = new List<object?>();
        client.View.Connected += (sender, _) => { lock (senders) senders.Add(sender); };
        await Within(client.ConnectAsync());
        await Until(() => { lock (senders) return senders.Count == 1; }, "the view's Connected");
        Check((object)client.View is not ProtocolClient && ReferenceEquals(senders[0], client.View), "the view is the client, or names it as its sender");
        Console.WriteLine($"PASS The replica is made from the connection's view and the shared state alone, none of its {held.Length} fields holds the client or anything made over it, and the view is not the client");
    }

    // Whether no field of this replica, as it was made, holds the protocol client itself.
    private static bool HoldsNoClient(ReplicatedStateStore replica) =>
        typeof(ReplicatedStateStore).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .All(field => field.GetValue(replica) is not ProtocolClient);

    private static void Composition()
    {
        // The ports alone register nothing of the shared state, and the sample's composition none either: its own
        // state.db stays its store.
        var ports = new ServiceCollection();
        ClientPortRegistrations.AddPorts(ports, _ => throw new InvalidOperationException());
        Check(!ports.Any(descriptor => descriptor.ServiceType == typeof(ReplicatedStateStore) || descriptor.ServiceType == typeof(IPrivateStateStore)), "the ports register a replica");
        // The sample's client is composed over its own state.db: one store, and no replica.
        var sample = new ServiceCollection();
        MessageLink.App.SampleConversations.Configure(sample);
        Check(!sample.Any(descriptor => descriptor.ServiceType == typeof(ReplicatedStateStore)) && sample.Count(descriptor => descriptor.ServiceType == typeof(IPrivateStateStore)) == 1,
            "the sample registers a replica");
        // A client of a server alone is composed over the replica.
        var local = new ServiceCollection();
        ClientPortRegistrations.AddLocal(local, _ => throw new InvalidOperationException());
        Check(local.Count(descriptor => descriptor.ServiceType == typeof(IPrivateStateStore)) == 1 && local.Any(descriptor => descriptor.ServiceType == typeof(ReplicatedStateStore)));

        string Clean(string path) => Regex.Replace(Source(path), "//[^\\r\\n]*", "");
        // The composition opens state.db where there is no replica (the sample's); the app names neither store, and
        // hosts nothing that could make a shared.db.
        var app = Clean("src/MessageLink.App/App.xaml.cs") + Clean("src/MessageLink.App/App.Protocol.cs");
        Check(Clean("src/MessageLink.Client/ComposedClient.cs").Contains("new SqlitePrivateStateStore(layout.State, host.Protector)", StringComparison.Ordinal)
            && !app.Contains("PrivateStateStore", StringComparison.Ordinal) && !app.Contains("ReplicatedStateStore", StringComparison.Ordinal)
            && !app.Contains("SharedStateStore", StringComparison.Ordinal), "the app's own composition names a shared-state store");
        // Only the two servers make the store, each under its own Server folder; only the client composition makes the
        // replica.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            var text = Regex.Replace(File.ReadAllText(file), "//[^\\r\\n]*", "");
            var name = Path.GetRelativePath(RepositoryRoot(), file).Replace('\\', '/');
            if (text.Contains("new SharedStateStore(", StringComparison.Ordinal))
                Check(name is "src/MessageLink.Server/Composition/ServerComposition.cs", name + " makes a shared-state store");
            if (text.Contains("new ReplicatedStateStore(", StringComparison.Ordinal))
                // The window, mlink (a client of its own, with its own replica of the same shared rows) and the checks
                // all compose their client by it.
                Check(name is "src/MessageLink.Client/ComposedClient.cs", name + " makes a replica");
        }
        // Each under its own Server folder, served as the server's shared state: asked of the composed servers
        // (ServerCompositionChecks). The replica's folder is one per server: local, or the pinned fingerprint.
        Check(ReplicatedStateStore.ServerIdOf(null) == ReplicatedStateStore.UnpinnedServer && ReplicatedStateStore.ServerIdOf([0xAB, 0x01]) == "ab01" && ReplicatedStateStore.LocalServer == "local");
        Check(Clean("src/MessageLink.Client/ClientComposition.cs").Contains("Path.Combine(root, ReplicatedStateStore.FolderName, serverId, ReplicatedStateStore.FileName)", StringComparison.Ordinal)
            && Clean("src/MessageLink.App/Services/ClientPortRegistrations.cs").Contains("ClientLayout.Window(AppPaths.DataRoot, connection.ServerId)", StringComparison.Ordinal));
        Console.WriteLine("PASS Only a client of a server is composed over the replica (in place of state.db, a folder per host), only the client composition makes one, and only the two servers make shared.db; the sample keeps its own state.db");
    }

    // ---- A server as it composes itself ----

    private static async Task ServerAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-shared-linux-" + Guid.NewGuid().ToString("N"));
        var keysRoot = root + "-keys";
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(keysRoot);
        ComposedServer? composed = null;
        try
        {
            var (keys, refusal) = LinuxServerKeys.Prepare(root, keysRoot, _ => { });
            Check(keys is not null, "keys: " + refusal);
            composed = LinuxServerStartup.Compose(root, keys!, _ => { });
            var file = Path.Combine(root, "Server", SharedStateStore.FileName);
            // Served, and made on first use: composing the server wrote no file.
            Check(composed.Host.Services.SharedState is SharedStateStore && !File.Exists(file), "the server's shared state is missing or made before use");
            // With nothing signed in the server has no key to file under: state.* answers unavailable (a client keeps
            // its writes for later) and makes no file.
            Check(await Catch(() => composed.Host.Services.SharedState!.SyncAsync(new StateSyncParams())) is BackendException { Failure: BackendFailure.Unavailable } && !File.Exists(file));
            Check(await Catch(() => composed.Host.Services.SharedState!.PutAsync(new StatePutParams("op-server", [new SharedWrite(QuickKey, Value("[]"))])))
                is BackendException { Failure: BackendFailure.Unavailable });
            // The server's own snoozes.* still answer, and their first use makes the file.
            Check((await composed.Host.Services.Snoozes!.ListAsync()).Count == 0 && File.Exists(file));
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
        Console.WriteLine("PASS The server composes its shared state at Server\\shared.db, makes the file on first use, and with nothing signed in answers state.* unavailable while its snoozes.* still answer");
    }
}
