using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// state.import: a PC's bundle taken into a server's shared state once. A server on a scratch folder, a synthetic
// identity, a loopback connection; nothing touches a provider, an account or real data.
internal static class StateImportChecks
{
    public static async Task RunAsync()
    {
        Catalogue();
        await AdoptsTheKeyAsync();
        await RepeatsAsync();
        await NeverReplacesAsync();
        await OtherKeyAsync();
        await RefusedRowsAsync();
        await InvalidBundlesAsync();
        await VersionAndPortAsync();
        await UploadsAsync();
        await LargeMoveAsync();
        await LogsAsync();
    }

    public static bool Owns(string method) => method == ProtocolMethods.StateImport;

    internal static IEnumerable<(Type Type, object Value)> Samples()
    {
        yield return (typeof(StateImportParams), new StateImportParams("op-30", new UploadRef("0123456789abcdef", "move", MoveBundle.MimeType, 4096), true));
        yield return (typeof(StateImportResult), new StateImportResult(StateImportStatuses.Done, 5, 2, 1, new SortedDictionary<string, int> { ["chatpref"] = 3, ["name"] = 4 }, "ab12", "epoch-1", 9, "cd34"));
        yield return (typeof(MoveBundle), MoveBundle.Make("google-direct:synthetic", [new MoveRow("name:00AA", JsonSerializer.Deserialize<JsonElement>("\"Sam é 😀\""))]));
    }

    internal const string PcKey = "google-direct:PC-SYNTHETIC-KEY";
    internal const string OtherKey = "google-direct:OTHER-SYNTHETIC-KEY";
    internal const string OwnKey = "local:unpaired";
    internal static readonly string Profile = NotificationIdentity.ProfileOf(PcKey)!;

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at StateImportChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    internal static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    internal sealed class Lines
    {
        private readonly List<string> lines = [];
        public void Add(string line) { lock (lines) lines.Add(line); }
        public int Count(string pattern) { lock (lines) return lines.Count(line => Regex.IsMatch(line, pattern)); }
        public IReadOnlyList<string> All { get { lock (lines) return [.. lines]; } }
    }

    internal sealed class Protector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Reverse().ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Reverse().ToArray());
    }

    internal sealed class Live(string? key) : IServerIdentity
    {
        public volatile string? Key = key;
        public bool GooglePaired => Key?.StartsWith("google-direct:", StringComparison.Ordinal) == true;
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ServerIdentity(GooglePaired, Key, []));
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public event EventHandler? Changed { add { } remove { } }
    }

    // A server as ProtocolServer composes it for state.import: the shared state with its space, the upload store, the
    // journal and the import port.
    internal sealed class Rig : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-import-" + Guid.NewGuid().ToString("N"));
        public Lines Lines { get; } = new();
        public Live Identity { get; }
        public SharedStateStore Store { get; }
        public IServerIdentity Served { get; }
        public UploadStore Uploads { get; } = new();
        public OperationJournal Journal { get; } = new();
        public List<SharedChange> Published { get; } = [];
        public int KeyAnnouncements;
        public ProtocolServices Services { get; }

        /// <param name="wrap">Stands between the connection and the import (a lost answer, a count that is
        /// wrong).</param>
        public Rig(string? ownKey = OwnKey, bool withImports = true, Func<IStateImport, IStateImport>? wrap = null, TimeProvider? clock = null, Func<ISharedState, ISharedState>? state = null)
        {
            Directory.CreateDirectory(Root);
            Identity = new Live(ownKey);
            Store = new SharedStateStore(Path.Combine(Root, "Server", SharedStateStore.FileName), new Protector(), Lines.Add, clock);
            Served = Store.AttachSpace(change => { lock (Published) Published.Add(change); }, Identity);
            IStateImport import = new ServerStateImport(Store, Uploads, () => { Interlocked.Increment(ref KeyAnnouncements); return Task.CompletedTask; }, Lines.Add);
            Services = new ProtocolServices(SharedState: state?.Invoke(Store) ?? Store, Uploads: Uploads, Imports: withImports ? wrap?.Invoke(import) ?? import : null);
        }

        public string SpaceFile => Path.Combine(Root, "Server", SharedSpace.FileName);
        public LoopbackProtocol Start() => LoopbackProtocol.Start(Services, "0.0.0-test", Lines.Add, Journal);

        public async Task<StateImportResult> ImportAsync(LoopbackProtocol protocol, MoveBundle bundle, string? operation = null, bool resume = false)
        {
            var upload = await UploadAsync(protocol.Client, bundle.ToBytes(), CancellationToken.None);
            return await new StateImportProxy(protocol.Client).ImportAsync(new StateImportParams(operation ?? ProtocolClient.NewOperationId(), upload, resume));
        }

        public async Task<IReadOnlyList<SharedRow>> RowsAsync()
        {
            var rows = new List<SharedRow>();
            StateSyncResult page;
            SharedPosition? since = null;
            var snapshot = false;
            do
            {
                page = await Store.SyncAsync(new StateSyncParams(since, null, snapshot));
                rows.AddRange(page.Rows);
                since = new SharedPosition(page.Epoch, page.Rev);
                snapshot = page.Reset || snapshot;
            } while (page.More);
            return rows;
        }

        public void Dispose()
        {
            Uploads.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    internal static string DraftKey(string profile, string chat) => SharedCategories.KeyOf(profile, "draft", chat);

    // A bundle of every kind the move carries, for the key `localKey`, with a value that names no one.
    internal static MoveBundle Bundle(string localKey = PcKey, int chats = 3)
    {
        var profile = NotificationIdentity.ProfileOf(localKey)!;
        var rows = new List<MoveRow>
        {
            new(SharedCategories.KeyOf(profile, "preferences", "quick-replies"), Json("[\"On my way\"]")),
            new(SharedCategories.KeyOf(profile, "preferences", "pinned-order"), Json("[\"messenger:1\"]")),
            new(SharedCategories.KeyOf(profile, "preferences", "read-here"), Json("{\"messenger:1\":5}")),
            new(SharedCategories.PrivateReadingKey(profile, "messenger"), Json("true")),
            new(SharedCategories.PrivateReadingKey(profile, "instagram"), Json("false")),
            new(SharedCategories.KeyOf(profile, "merges", "groups"), Json("[]")),
            new(SharedCategories.KeyOf(profile, "labels", "book"), Json("{\"Labels\":[]}")),
            new(SharedCategories.KeyOf(profile, "draft-owner", "marker"), Json("{\"Owner\":\"messenger:S\"}")),
            new(SharedCategories.KeyOf(profile, "avatar-v2", "chat:messenger:1"), Json("{\"Bytes\":\"AQID\"}")),
            new("saved:" + NotificationIdentity.Hash("messenger:S") + ":" + NotificationIdentity.Hash("[\"messenger:1\",\"m1\"]"), Json("{\"Version\":1,\"Text\":\"SAVED-SENTINEL\"}")),
            new(SharedRows.SnoozeKey(profile, "messenger:1"),
                Json(Encoding.UTF8.GetString(SharedRows.SnoozeValue(new ChatSnooze(profile, "messenger:1", new DateTimeOffset(2026, 10, 10, 8, 0, 0, TimeSpan.Zero)))))),
        };
        for (var i = 1; i <= chats; i++)
        {
            rows.Add(new(DraftKey(profile, "messenger:" + i), Json("{\"Text\":\"DRAFT-SENTINEL-" + i + "\"}")));
            rows.Add(new(SharedRows.ChatPreferenceKey(profile, "messenger:" + i, "Pinned"), Json("{\"Version\":1,\"Value\":true}")));
            rows.Add(new(SharedRows.ContactNameKey(profile, "messenger:" + i), Json("\"NAME-SENTINEL-" + i + "\"")));
        }
        return MoveBundle.Make(localKey, rows);
    }

    // ---- The catalogue ----

    private static void Catalogue()
    {
        var entry = ProtocolMethods.Catalog.Single(entry => Owns(entry.Name));
        Check(entry.Mutation && entry.Params == typeof(StateImportParams) && entry.Result == typeof(StateImportResult) && entry.Member == "IStateImport.ImportAsync");
        Check(typeof(StateImportParams).IsAssignableTo(typeof(MutationParams)), "state.import is not journaled");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        Check(ProtocolMethods.StateImport == "state.import" && ProtocolVersion.StateImport == 11 && ProtocolVersion.Current >= 11);
        // Version 11 brought a method and no category: nothing a version 10 peer shared changed.
        Check(SharedCategories.All.Max(category => category.Since) == ProtocolVersion.Hermes);
        Console.WriteLine("PASS state.import is in the catalogue and the dispatcher's routes as a journaled mutation, protocol version 11 brought it and no category");
    }

    // ---- A space with no key yet adopts the PC's ----

    private static async Task AdoptsTheKeyAsync()
    {
        using var rig = new Rig();
        using var protocol = rig.Start();
        var bundle = Bundle();
        // Before: the server's own key is served, and nothing is filed.
        Check((await rig.Served.ReadAsync()).LocalKey == OwnKey && !File.Exists(rig.SpaceFile));

        var result = await rig.ImportAsync(protocol, bundle);
        Check(result.Status == StateImportStatuses.Done && result.Added == bundle.Rows.Count && result.Skipped == 0 && result.Refused == 0, $"{result.Status} {result.Added}/{bundle.Rows.Count}");
        // The server says it holds the very keys the bundle carried, per kind and as a digest.
        Check(MoveCounts.Same(result.PerKind, bundle.Counts) && result.Digest == bundle.Digest && result.Values == MoveCounts.ValuesDigestOf(bundle.Rows), "the server's counts or digest differ from the bundle's");
        Check(result.Epoch is { Length: > 0 } && result.Rev > 0);
        // The PC's key is the space's, served as the server's LocalKey from now on, whatever the server pairs.
        Check(File.Exists(rig.SpaceFile) && rig.Lines.Count("^space key pinned via=import$") == 1, "the key was not adopted by the import");
        Check((await rig.Served.ReadAsync()).LocalKey == PcKey);
        rig.Identity.Key = "google-direct:SERVER-PAIRED-LATER";
        Check((await rig.Served.ReadAsync()).LocalKey == PcKey, "a later pairing moved the adopted key");
        Check(rig.KeyAnnouncements == 1, "the host's state was not rebuilt for the new key");
        // Every row is in, verbatim, in one commit with one event.
        var rows = await rig.RowsAsync();
        Check(rows.Count == bundle.Rows.Count && rows.All(row => row.Rev == result.Rev) && result.Rev == rows[0].Rev, "the rows are not one commit");
        foreach (var row in bundle.Rows)
            Check(rows.Single(held => held.Key == row.Key).Value?.GetRawText() == row.Value.GetRawText(), "a row changed on the way in");
        lock (rig.Published) Check(rig.Published.Count == 1 && rig.Published[0].Rev == result.Rev && rig.Published[0].Rows.Count == bundle.Rows.Count, "no single shared event");
        // The uploaded file is gone.
        Check(rig.Uploads.Count == 0, "the bundle was left on the server");
        // And the rows are readable as the PC's own: the profile of the adopted key is the one every key was made
        // under.
        Check(SharedCategories.Match(rows[0].Key, NotificationIdentity.ProfileOf(PcKey)) is not null);
        Console.WriteLine("PASS An empty server adopts the PC's key verbatim (space key pinned via=import), takes every row in one commit with one event, answers the counts and digest it holds, serves that key from then on and keeps nothing uploaded");
    }

    // ---- Once ----

    private static async Task RepeatsAsync()
    {
        using var rig = new Rig();
        var bundle = Bundle();
        StateImportResult first;
        UploadRef sent;
        using (var protocol = rig.Start())
        {
            sent = await UploadAsync(protocol.Client, bundle.ToBytes(), CancellationToken.None);
            first = await new StateImportProxy(protocol.Client).ImportAsync(new StateImportParams("move-1", sent));
            Check(first.Added == bundle.Rows.Count);
        }
        var rev = (await rig.RowsAsync())[0].Rev;
        // The same request on a later connection (the answer was lost) answers the first answer: it did not run again,
        // and the upload it names was consumed.
        using (var protocol = rig.Start())
        {
            var again = await new StateImportProxy(protocol.Client).ImportAsync(new StateImportParams("move-1", sent));
            Check(again.Status == first.Status && again.Added == first.Added && again.Rev == first.Rev && again.Digest == first.Digest, "a repeat of the id did not answer the first answer");
            Check(rig.Lines.Count("^state import outcome=done") == 1, "the move ran twice");
            // The id is the move's: used for another request it is refused, not answered with the first move's result.
            var other = await UploadAsync(protocol.Client, bundle.ToBytes(), CancellationToken.None);
            Check(await Catch(() => new StateImportProxy(protocol.Client).ImportAsync(new StateImportParams("move-1", other))) is not null, "an id was reused for another request");
            // A new id for the same bundle into a space that already holds it is not a first move: refused, unless the
            // caller says it is a retry of its own.
            var unasked = await rig.ImportAsync(protocol, bundle, "move-2");
            Check(unasked is { Status: StateImportStatuses.SpaceInUse, Added: 0 }, "a second move went into a space in use: " + unasked.Status);
            // A retry (the caller's marker says its move did not finish): nothing is new to the space, and it says so.
            var second = await rig.ImportAsync(protocol, bundle, "move-3", resume: true);
            Check(second is { Status: StateImportStatuses.Done, Added: 0, Refused: 0 } && second.Skipped == bundle.Rows.Count, $"a retry added {second.Added}");
            Check(MoveCounts.Same(second.PerKind, bundle.Counts) && second.Digest == bundle.Digest && second.Values == MoveCounts.ValuesDigestOf(bundle.Rows) && second.Rev == first.Rev,
                "a retry changed the space or its counts");
        }
        Check((await rig.RowsAsync()).All(row => row.Rev == rev) && rig.Published.Count == 1, "a second move committed something");
        Console.WriteLine("PASS A repeat of a move's id answers its first result without running; another id into a space in use is refused unless it says it retries its own move, and then adds 0 (every row skipped, the counts, digests and values the same, no new commit)");
    }

    private static async Task NeverReplacesAsync()
    {
        using var rig = new Rig();
        using var protocol = rig.Start();
        var bundle = Bundle();
        await rig.ImportAsync(protocol, bundle);
        // The server's other devices change one row and end another, and a third is written first on the server.
        var changed = bundle.Rows.First(row => row.Key == SharedCategories.KeyOf(Profile, "preferences", "quick-replies")).Key;
        var ended = bundle.Rows.First(row => row.Key == DraftKey(Profile, "messenger:1")).Key;
        var put = await rig.Store.PutAsync(new StatePutParams("server-edit", [new SharedWrite(changed, Json("[\"Changed on the server\"]")), new SharedWrite(ended, null)]));
        Check(put.Results.All(result => result.Status == SharedWriteStatus.Written));
        var before = (await rig.RowsAsync()).ToDictionary(row => row.Key, row => row.Value?.GetRawText());
        var second = await rig.ImportAsync(protocol, bundle, "move-again", resume: true);
        Check(second.Added == 0 && second.Skipped == bundle.Rows.Count, "a move over changed rows added or counted wrongly");
        var after = (await rig.RowsAsync()).ToDictionary(row => row.Key, row => row.Value?.GetRawText());
        Check(after[changed] == "[\"Changed on the server\"]", "the server's newer row was replaced by the PC's");
        Check(!after.ContainsKey(ended) && !before.ContainsKey(ended), "a row ended on the server came back");
        // What the server holds is not what was sent: a row with another value, and a key that was ended, make the move
        // look incomplete (never whole), not accounted for.
        Check(!MoveCounts.Same(second.PerKind, bundle.Counts) && second.Digest != bundle.Digest && second.Values != MoveCounts.ValuesDigestOf(bundle.Rows), "a changed or ended row passed for a whole move");
        // Counts alone are not enough: another value under the same key, with every key live, still differs.
        var onlyChanged = MoveBundle.Make(PcKey, bundle.Rows.Where(row => row.Key != ended));
        var third = await rig.ImportAsync(protocol, onlyChanged, "move-values", resume: true);
        Check(MoveCounts.Same(third.PerKind, onlyChanged.Counts) && third.Digest == onlyChanged.Digest && third.Values != MoveCounts.ValuesDigestOf(onlyChanged.Rows),
            "the same keys with another value were taken for a whole move");
        // The rows the server did not touch are whole.
        var untouched = MoveBundle.Make(PcKey, bundle.Rows.Where(row => row.Key != ended && row.Key != changed));
        var fourth = await rig.ImportAsync(protocol, untouched, "move-untouched", resume: true);
        Check(fourth.Values == MoveCounts.ValuesDigestOf(untouched.Rows) && fourth.Digest == untouched.Digest, "an untouched subset was not whole");
        // A row that is new to the space is added beside the old ones.
        var more = MoveBundle.Make(PcKey, [.. bundle.Rows, new MoveRow(SharedRows.ChatPreferenceKey(Profile, "messenger:new", "Muted"), Json("{\"Version\":1,\"Value\":true}"))]);
        var added = await rig.ImportAsync(protocol, more, "move-third", resume: true);
        Check(added.Added == 1 && added.Skipped == bundle.Rows.Count, $"{added.Added} added, {added.Skipped} skipped");
        Console.WriteLine("PASS A move adds and never replaces: a row the server changed or ended since stays the server's and makes the move look incomplete (by value and by key), an untouched subset is whole, and a row new to the space is added beside them");
    }

    // ---- Another key ----

    private static async Task OtherKeyAsync()
    {
        using var rig = new Rig(OwnKey);
        using var protocol = rig.Start();
        // The server has been used under its own key: its first kept row pinned it.
        Check((await rig.Store.PutAsync(new StatePutParams("used", [new SharedWrite(SharedCategories.KeyOf(NotificationIdentity.ProfileOf(OwnKey)!, "preferences", "quick-replies"), Json("[\"x\"]"))])))
            .Results.Single().Status == SharedWriteStatus.Written);
        var pinned = File.ReadAllBytes(rig.SpaceFile);
        var before = (await rig.RowsAsync()).Select(row => row.Key + row.Rev).ToArray();
        var result = await rig.ImportAsync(protocol, Bundle());
        Check(result is { Status: StateImportStatuses.SpaceMismatch, Added: 0, Skipped: 0 } && result.PerKind is null or { Count: 0 }, "a mismatch answered " + result.Status);
        Check(File.ReadAllBytes(rig.SpaceFile).SequenceEqual(pinned) && rig.Lines.Count("^space key pin refused reason=mismatch via=import$") == 1, "the pin changed or the refusal was not said");
        Check((await rig.RowsAsync()).Select(row => row.Key + row.Rev).SequenceEqual(before), "a refused move kept a row");
        Check(rig.KeyAnnouncements == 0 && (await rig.Served.ReadAsync()).LocalKey == OwnKey);
        // The same key again is fine: this is the server of an earlier move. It is in use (it holds a row of its own),
        // so a first move does not go in; a retry of the caller's own move does.
        Check((await rig.ImportAsync(protocol, Bundle(OwnKey))).Status == StateImportStatuses.SpaceInUse, "a used server took a first move");
        var same = await rig.ImportAsync(protocol, Bundle(OwnKey), resume: true);
        Check(same.Status == StateImportStatuses.Done && same.Added > 0 && rig.Lines.Count("^space key pinned via=import$") == 0, "the server's own key was refused");

        // A server that kept rows under another key before it ever pinned one (a store from before the space key) is no
        // space for these rows either.
        using var used = new Rig("google-direct:USED-BEFORE");
        var store = new SharedStateStore(Path.Combine(used.Root, "Server", "shared.db"), new Protector(), used.Lines.Add);
        store.Attach(null, _ => Task.FromResult<string?>(NotificationIdentity.ProfileOf("google-direct:USED-BEFORE")));
        await store.PutAsync(new StatePutParams("old", [new SharedWrite(SharedCategories.KeyOf(NotificationIdentity.ProfileOf("google-direct:USED-BEFORE")!, "preferences", "quick-replies"), Json("[]"))]));
        File.Delete(used.SpaceFile);
        using var protocol2 = used.Start();
        var refused = await used.ImportAsync(protocol2, Bundle());
        Check(refused.Status == StateImportStatuses.SpaceMismatch && used.Lines.Count("^space key pin refused reason=rows rows=1 via=import$") == 1, refused.Status);
        Console.WriteLine("PASS A server filed under another key answers space_mismatch and keeps nothing, changes neither the pin nor a row, and still takes the move of its own key");
    }

    // ---- What a server does not keep ----

    private static async Task RefusedRowsAsync()
    {
        using var rig = new Rig();
        using var protocol = rig.Start();
        var good = Bundle(chats: 1);
        var other = NotificationIdentity.ProfileOf(OtherKey)!;
        var bad = new[]
        {
            new MoveRow(SharedCategories.KeyOf(Profile, "scheduled", "x"), Json("{}")),                                  // only a host writes these
            new MoveRow(SharedCategories.KeyOf(Profile, SharedCategories.Refused, "op"), Json("{}")),
            new MoveRow(SharedCategories.KeyOf(Profile, "cache", "chats"), Json("[]")),                                   // not a shared kind
            new MoveRow(SharedCategories.KeyOf(Profile, "draft-unfiled", "messenger:1"), Json("{}")),
            new MoveRow(SharedCategories.KeyOf(other, "preferences", "quick-replies"), Json("[]")),                       // a fixed row of another profile
            new MoveRow(DraftKey(Profile, "messenger:big"), Json("\"" + new string('x', SharedLimits.ValueBytes) + "\"")), // over a row's size
            new MoveRow(SharedCategories.KeyOf(Profile, "draft", new string('k', 300)), Json("{}")),                      // a key too long is hashed: fine
            new MoveRow("draft:" + new string('A', SharedLimits.KeyLength), Json("{}")),                                   // a key too long to be one
        };
        var bundle = MoveBundle.Make(PcKey, [.. good.Rows, .. bad]);
        var result = await rig.ImportAsync(protocol, bundle);
        Check(result.Status == StateImportStatuses.Done && result.Refused == 7 && result.Added == good.Rows.Count + 1, $"{result.Refused} refused, {result.Added} added");
        var rows = (await rig.RowsAsync()).Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var row in bad.Take(6)) Check(!rows.Contains(row.Key), "a row the server does not keep was kept");
        Check(!rows.Contains(bad[7].Key));
        // A move with refusals is not a whole one: the counts and digest the server answers are not the bundle's.
        Check(!MoveCounts.Same(result.PerKind, bundle.Counts) && result.Digest != bundle.Digest, "a move with refused rows looked whole");
        Console.WriteLine("PASS Rows a server does not keep (a host's own, another kind, another profile's fixed row, too large, too long) are refused and counted, never stored, and leave the move looking incomplete");
    }

    private static async Task InvalidBundlesAsync()
    {
        using var rig = new Rig();
        using var protocol = rig.Start();
        var good = Bundle();
        async Task<StateImportResult> Send(byte[] bytes)
        {
            var upload = await UploadAsync(protocol.Client, bytes, CancellationToken.None);
            return await new StateImportProxy(protocol.Client).ImportAsync(new StateImportParams(ProtocolClient.NewOperationId(), upload));
        }
        var cases = new Dictionary<string, byte[]>
        {
            ["garbage"] = "not json"u8.ToArray(),
            ["empty object"] = "{}"u8.ToArray(),
            ["another version"] = JsonSerializer.SerializeToUtf8Bytes(good with { Version = 2 }, ProtocolJson.Options),
            ["no key"] = JsonSerializer.SerializeToUtf8Bytes(good with { LocalKey = "" }, ProtocolJson.Options),
            ["counts do not match"] = JsonSerializer.SerializeToUtf8Bytes(good with { Counts = new Dictionary<string, int> { ["draft"] = 99 } }, ProtocolJson.Options),
            ["digest does not match"] = JsonSerializer.SerializeToUtf8Bytes(good with { Digest = new string('0', 64) }, ProtocolJson.Options),
            ["a row dropped on the way"] = JsonSerializer.SerializeToUtf8Bytes(good with { Rows = [.. good.Rows.Skip(1)] }, ProtocolJson.Options),
        };
        foreach (var (name, bytes) in cases)
        {
            var result = await Send(bytes);
            Check(result is { Status: StateImportStatuses.Invalid, Added: 0 }, name + " was taken: " + result.Status);
        }
        Check((await rig.RowsAsync()).Count == 0 && !File.Exists(rig.SpaceFile) && rig.Uploads.Count == 0, "an invalid bundle kept a row, pinned the space or left its upload");
        Check((await rig.Served.ReadAsync()).LocalKey == OwnKey && rig.KeyAnnouncements == 0);
        Console.WriteLine("PASS A bundle that is not one this server reads (another format, no key, counts or digest that do not match its rows, a row missing) is invalid: nothing kept, no key adopted, the upload gone");
    }

    private static async Task VersionAndPortAsync()
    {
        // A connection that negotiated below 11 is answered as if the method did not exist, and nothing is claimed or
        // kept.
        using (var rig = new Rig())
        {
            var (clientEnd, serverEnd) = LoopbackChannel.CreatePair();
            var dispatcher = new ProtocolDispatcher(serverEnd, rig.Services, "0.0.0-test", null, rig.Lines.Add, rig.Journal) { HighestProtocol = ProtocolVersion.ScheduledDiscard };
            _ = dispatcher.Start();
            using var client = new ProtocolClient(clientEnd, "0.0.0-test");
            var upload = await UploadAsync(client, Bundle().ToBytes(), CancellationToken.None);
            var failure = await Catch(() => new StateImportProxy(client).ImportAsync(new StateImportParams("op-old", upload)));
            Check(failure is not null && (await rig.RowsAsync()).Count == 0 && !File.Exists(rig.SpaceFile), "a version 10 connection imported: " + failure?.GetType().Name);
            Check(client.Version == ProtocolVersion.ScheduledDiscard, "the connection negotiated " + client.Version);
        }
        // A host with no import port (the app's in-process host and the loopback) answers as not supported.
        using (var rig = new Rig(withImports: false))
        {
            using var protocol = rig.Start();
            var upload = await UploadAsync(protocol.Client, Bundle().ToBytes(), CancellationToken.None);
            var failure = await Catch(() => new StateImportProxy(protocol.Client).ImportAsync(new StateImportParams("op-none", upload)));
            Check(failure is not null && (await rig.RowsAsync()).Count == 0, "a host with no port imported");
        }
        Console.WriteLine("PASS state.import is refused to a connection below version 11 and by a host with no shared state, keeping nothing");
    }

    // A bundle handed up as a client hands up a photo (media.upload*): in chunks, under a handle the import then names.
    internal static async Task<UploadRef> UploadAsync(ProtocolClient client, byte[] bytes, CancellationToken cancellationToken)
    {
        var begun = await client.CallAsync<UploadBeginParams, UploadBegun>(ProtocolMethods.MediaUploadBegin, new(MoveBundle.MimeType, bytes.Length, "move"), cancellationToken);
        for (long offset = 0; offset < bytes.Length; offset += UploadStore.MaxChunkBytes)
        {
            var count = (int)Math.Min(UploadStore.MaxChunkBytes, bytes.Length - offset);
            await client.CallAsync<UploadChunkParams, UploadReceived>(ProtocolMethods.MediaUploadChunk, new(begun.UploadId, offset, Convert.ToBase64String(bytes, (int)offset, count)),
                cancellationToken);
        }
        var ended = await client.CallAsync<UploadIdParams, UploadEnded>(ProtocolMethods.MediaUploadEnd, new(begun.UploadId), cancellationToken);
        if (ended.Length != bytes.Length) throw new IOException("The server holds another amount than was sent.");
        return new UploadRef(begun.UploadId, "move", MoveBundle.MimeType, bytes.Length);
    }

    private static async Task<Exception?> Catch(Func<Task> action)
    {
        try { await action().WaitAsync(TimeSpan.FromSeconds(10)); return null; }
        catch (Exception ex) { return ex; }
    }

    private static async Task UploadsAsync()
    {
        using var rig = new Rig();
        using var protocol = rig.Start();
        var proxy = new StateImportProxy(protocol.Client);
        var bytes = Bundle().ToBytes();
        // An upload not ended is not a bundle yet.
        var begun = await protocol.Client.CallAsync<UploadBeginParams, UploadBegun>(ProtocolMethods.MediaUploadBegin, new(MoveBundle.MimeType, bytes.Length, "move"));
        Check(await Catch(() => proxy.ImportAsync(new StateImportParams("op-unfinished", new UploadRef(begun.UploadId, "move", MoveBundle.MimeType, bytes.Length)))) is not null);
        // Another declared type is not a bundle.
        var wrong = await protocol.Client.CallAsync<UploadBeginParams, UploadBegun>(ProtocolMethods.MediaUploadBegin, new("image/jpeg", 4, "move"));
        await protocol.Client.CallAsync<UploadChunkParams, UploadReceived>(ProtocolMethods.MediaUploadChunk, new(wrong.UploadId, 0, Convert.ToBase64String(new byte[4])));
        await protocol.Client.CallAsync<UploadIdParams, UploadEnded>(ProtocolMethods.MediaUploadEnd, new(wrong.UploadId));
        var asked = await proxy.ImportAsync(new StateImportParams("op-wrong", new UploadRef(wrong.UploadId, "move", "image/jpeg", 4)));
        Check(asked.Status == StateImportStatuses.Invalid, "a file of another type was taken as a bundle");
        Check((await rig.RowsAsync()).Count == 0, "a file that was not a bundle was taken in");
        // A bundle is claimed once: its upload cannot be named by a second move.
        var upload = await UploadAsync(protocol.Client, bytes, CancellationToken.None);
        Check((await proxy.ImportAsync(new StateImportParams("op-claim-1", upload))).Status == StateImportStatuses.Done);
        Check(await Catch(() => proxy.ImportAsync(new StateImportParams("op-claim-2", upload))) is not null, "an upload was claimed twice");
        // A bundle over the size a bundle may be is refused at the door, before anything is read into memory.
        Check(MoveBundle.MaxBytes < new UploadStore().MaxUploadBytes);
        Console.WriteLine("PASS An import names a finished upload of the bundle type, claims it once, and an unfinished or other file is never taken in");
    }

    // A move of many rows is committed in puts' sizes (a rev for every SharedLimits.PutWrites rows), so no page of
    // state.sync and no published event is larger than a frame however many rows come: a reader pages through all of it
    // and ends at the latest rev.
    private static async Task LargeMoveAsync()
    {
        const int Count = 2000;
        using var rig = new Rig();
        using var protocol = rig.Start();
        var rows = Enumerable.Range(0, Count).Select(i => new MoveRow(SharedRows.ChatPreferenceKey(Profile, "messenger:" + i, "Pinned"), Json("{\"Version\":1,\"Value\":true}"))).ToList();
        var bundle = MoveBundle.Make(PcKey, rows);
        var result = await rig.ImportAsync(protocol, bundle);
        Check(result.Added == Count && MoveCounts.Same(result.PerKind, bundle.Counts) && result.Digest == bundle.Digest);
        var commits = (Count + SharedLimits.PutWrites - 1) / SharedLimits.PutWrites;
        // Several revs, each of at most a put's rows, the last of them the position the move reports (what a move back
        // asks the server from).
        var all = await rig.RowsAsync();
        var revs = all.GroupBy(row => row.Rev).OrderBy(group => group.Key).ToList();
        Check(all.Count == Count && all.Select(row => row.Key).Distinct().Count() == Count, "a reader of the shared state did not get every row of a large move: " + all.Count);
        Check(revs.Count == commits && revs.All(group => group.Count() <= SharedLimits.PutWrites) && revs[^1].Key == result.Rev && revs[^1].Key - revs[0].Key == commits - 1, "the move's commits: " + revs.Count + " revs, last " + revs[^1].Key + " vs " + result.Rev);
        // One event for each, none larger than a put's.
        lock (rig.Published)
            Check(rig.Published.Count == commits && rig.Published.All(change => change.Rows.Count <= SharedLimits.PutWrites && change.Rows.All(row => row.Rev == change.Rev)) && rig.Published[^1].Rev == result.Rev
                && rig.Published.Sum(change => change.Rows.Count) == Count, "the events of a large move: " + rig.Published.Count + ", the largest " + rig.Published.Max(change => change.Rows.Count));
        // A client that reads it all from scratch pages through it, every page within the limit, and ends holding every
        // row at the server's rev.
        var proxy = new SharedStateProxy(protocol.Client);
        var held = new HashSet<string>(StringComparer.Ordinal);
        SharedPosition? since = null;
        StateSyncResult page;
        var pages = 0;
        do
        {
            page = await proxy.SyncAsync(new StateSyncParams(since, null, Snapshot: since is not null));
            Check(page.Rows.Count <= SharedLimits.PageRows && pages++ < commits, "a page of " + page.Rows.Count + " rows, or the paging does not end");
            foreach (var row in page.Rows) held.Add(row.Key);
            since = new SharedPosition(page.Epoch, page.Rev);
        } while (page.More);
        Check(held.Count == Count && pages > 1 && since.Rev == result.Rev && since.Rev == (await rig.Store.SyncAsync(new StateSyncParams(since))).Rev, "the client holds " + held.Count + " rows in " + pages + " pages, at " + since.Rev);
        // From the move's own position nothing is new, and the next write comes after the last commit of the move.
        var quiet = await rig.Store.SyncAsync(new StateSyncParams(new SharedPosition(result.Epoch!, result.Rev)));
        Check(!quiet.Reset && quiet.Rows.Count == 0 && !quiet.More, "something was new after the move");
        var put = await rig.Store.PutAsync(new StatePutParams("after", [new SharedWrite(bundle.Rows[0].Key, Json("{\"Version\":1,\"Value\":false}"))]));
        var later = await rig.Store.SyncAsync(new StateSyncParams(new SharedPosition(result.Epoch!, result.Rev)));
        Check(put.Rev == result.Rev + 1 && later.Rows.Single().Key == bundle.Rows[0].Key && quiet.Rev == result.Rev, "the first write after the move did not follow its last commit");
        Console.WriteLine("PASS A move of 2000 rows is committed in puts' sizes (a rev for every 64 rows, one event for each): a client pages through all of it within the page limit and ends at the move's rev");
    }

    // Counts and fixed words only: no key, no name, no draft, no digest in a log.
    private static async Task LogsAsync()
    {
        using var rig = new Rig();
        using var protocol = rig.Start();
        await rig.ImportAsync(protocol, Bundle());
        await rig.ImportAsync(protocol, Bundle(OtherKey));
        var bundle = Bundle();
        foreach (var line in rig.Lines.All)
        {
            foreach (var secret in new[] { PcKey, OtherKey, Profile, "SENTINEL", "google-direct", bundle.Digest, NotificationIdentity.ProfileOf(OtherKey)!, "On my way" })
                Check(!line.Contains(secret, StringComparison.Ordinal), "a log line holds a secret: " + line);
            foreach (var row in bundle.Rows.Take(5)) Check(!line.Contains(row.Key, StringComparison.Ordinal), "a log line holds a key: " + line);
        }
        Check(rig.Lines.Count("^state import outcome=done added=\\d+ skipped=\\d+ refused=\\d+$") == 1 && rig.Lines.Count("^state import outcome=space_mismatch") == 1,
            "the import's lines are not the fixed ones: " + string.Join(" | ", rig.Lines.All.Where(line => line.StartsWith("state import", StringComparison.Ordinal))));
        Console.WriteLine("PASS An import logs fixed words and counts only: no key, name, draft or digest");
    }
}
