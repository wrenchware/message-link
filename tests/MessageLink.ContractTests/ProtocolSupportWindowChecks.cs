using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using MessageLink.Protocol;

// The protocol support window: the server updates nightly and its clients only when the person installs a release, so a
// server keeps serving every client from ProtocolVersion.Supported up to its own Current. Two halves:
// - the wire: the floor's protocol and the installed release's, as each release speaks it, are kept as fixtures
//   (Fixtures/protocol-wire-<version>.json, made with ProtocolWire from that release's commit), and the current
//   protocol may only add to them: nothing an older client sends may become required or be ignored, nothing it reads
//   may go missing, turn optional or change shape, the shared rows the server writes or reads keep their shapes and
//   the bytes its writers make of a sample, every category the client keeps is still handed to it and takes its
//   writes, no limit on what it sends shrinks, no word it knows (a constant or a list's) changes or goes, and an enum
//   word it could be sent must be one it knows unless the server is known to keep the new word from it (GatedWords);
// - the behaviour: a client that speaks only an older version, at each version of the window, connects to the current
// server and does the basics. What neither half can see: a change made on both ends at once of something the wire
// describes only by shape (a JsonElement's contents other than the shared rows, a member's meaning). The installed
// release's own code is the only full proof, and running it against each image is not done here.
internal static class ProtocolSupportWindowChecks
{
    /// <summary>The protocol of the installed Windows release. Update it and retain that release's wire
    /// fixture when a newer release is installed; Release.ps1 refuses a protocol with no fixture.</summary>
    public const int InstalledRelease = 38;

    /// <summary>The protocol the phone's build speaks (`PROTOCOL` in android's Wire.kt), behind the PC's.
    /// Its wire stays held while the phone runs it.</summary>
    public const int InstalledPhone = 27;

    /// <summary> The versions whose wire is held, each by a fixture made from its release's commit: the floor's, and
    /// the installed release's when it is above the floor (a version inside the window that nothing compares would be
    /// promised and not held). When the floor rises, its old fixture may go.
    /// </summary>
    internal static int[] Held => [.. new[] { ProtocolVersion.Supported, InstalledPhone, InstalledRelease }.Where(version => version >= ProtocolVersion.Supported).Distinct()];

    // Enum words added after the fixture to something a client reads, each with the first protocol version a server
    // sends it to. Adding one here is the promise that the server never sends that word to a connection that negotiated
    // less (as ServerStateBuilder keeps MessengerEncryption.DeviceMissing from connections below 16).
    private static readonly Dictionary<string, Dictionary<string, int>> GatedWords = new(StringComparer.Ordinal);

    // Taken out on purpose, and so let go from every fixture: the move of accounts and choices between a PC and a
    // server (accepting that a client that still asks is answered as an unknown method). Its accounts.move.* methods,
    // its upload limits, its word classes, and the words for an account moving or moved away. Nothing else may go.
    private static readonly string[] RetiredWordClasses = ["AccountMoveWords", "AccountMoveAuthorizeWords", "MovePieces", "MoveProviders", "MoveStates"];
    private static readonly HashSet<string> RetiredWords = new(StringComparer.Ordinal)
    {
        "word ServerAccountStates.MovedAway: gone", "word ServerAccountStates.Moving: gone", "word ServerAccountStates.All: moved_away is gone from it",
        "word ServerAccountStates.All: moving is gone from it", "word AccountRemoveWords.Moving: gone", "word AccountRemoveWords.All: remove_moving is gone from it",
    };

    // Hermes set up from a client, also taken out on purpose: a server sets Hermes up on its own page, so it always sent
    // canConfigure as false and answered accounts.hermes.configure as the page's alone. An older client reads the field
    // as false when it is absent (its default, on the PC and the phone), and one that still asks is answered as an
    // unknown method. The method and that one field, nothing else of Hermes.
    private static readonly HashSet<string> RetiredHermesSetup = new(StringComparer.Ordinal)
    {
        "accounts.hermes.configure: gone", "event state.hermes.canConfigure: gone, and an older client reads it",
    };

    // Protocol 38 writes a scheduled row's state and reason as names, where they were numbers, with no copy for older clients: server, PC and phone update
    // together, so a client below 38 reads no scheduled row. Only those two fields of that row, and only for a client below 38.
    private static readonly string[] RetiredRowFields = ["row sample scheduled.State: ", "row sample scheduled.Reason: "];

    internal static bool RetiredFor(int version, string problem) =>
        Retired(problem) || version < ProtocolVersion.ScheduledNames && RetiredRowFields.Any(field => problem.StartsWith(field, StringComparison.Ordinal));

    internal static bool Retired(string problem) =>
        problem.StartsWith("accounts.move.", StringComparison.Ordinal) && problem.EndsWith(": gone", StringComparison.Ordinal)
        || problem.StartsWith("limit AccountMoveUpload.", StringComparison.Ordinal) && problem.EndsWith(": gone", StringComparison.Ordinal)
        || RetiredWordClasses.Any(holder => problem == $"words {holder}: gone")
        || RetiredWords.Contains(problem)
        || RetiredHermesSetup.Contains(problem);

    public static async Task RunAsync()
    {
        // The wire first: with MESSAGELINK_WRITE_WIRE=1 it writes the fixture of the commit it runs on, which the rule
        // then looks for.
        Wire();
        Policy();
        Detects();
        await OlderClientsAsync();
        // What each version is served and sent, method by method, kind by kind and signal by signal.
        await ProtocolVisibilityChecks.RunAsync();
    }

    // A params record with a member marked required, as a newer protocol might add one.
    private sealed record WithRequired
    {
        public required string Reason { get; init; }
        public string? Note { get; init; }
    }

    // A feed with nothing to say: the realtime events here are the states the check appends itself.
    private sealed class Quiet : MessageLink.Core.Services.IRealtimeFeed
    {
        public Task RunAsync(Func<MessageLink.Core.Services.RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
    }

    // ---- The behaviour ----

    // A client that speaks one version of the window, from the floor up, greeting as the installed release does (its
    // version and a lowest of 1), against the current host over TLS with a paired device, as a server that updated
    // before its PC did: it is served at its own version and does the basics (the list, a page, a send at most once,
    // the event feed with the server's state, the shared state). What came after its version, and what it has, method
    // by method: ProtocolVisibilityChecks.
    private static async Task OlderClientsAsync()
    {
        var fake = new ProtocolTransportChecks.Fake();
        using var events = new EventLog(new Quiet());
        await using var server = new NetworkRig.Server(extend: services => ProtocolTransportChecks.All(fake) with
        {
            SharedState = services.SharedState, Uploads = services.Uploads, Imports = services.Imports, Events = events,
        });
        await server.StartAsync();
        var lines = new StateImportChecks.Lines();
        for (var version = ProtocolVersion.Supported; version <= ProtocolVersion.Current; version++)
        {
            using var pc = new TestKit.Pc();
            var settings = new MessageLink.App.Services.RemoteSettings(server.Socket, server.Pin, server.Code());
            var token = new ClientToken(Path.Combine(pc.Root, "Server"), new TestKit.XorProtector(), MessageLink.App.Services.RemoteServer.TokenFile);
            var binding = new MessageLink.App.Services.ServerBinding(Path.Combine(pc.Root, "Server", MessageLink.App.Services.RemoteServer.ServerFile), new TestKit.XorProtector());
            using var client = new ProtocolClient(MessageLink.App.Services.RemoteServer.Connector(settings, token, binding, "0.1.404", "Older PC", lines.Add), "0.1.404", log: lines.Add,
                protocol: version, minProtocol: ProtocolVersion.Minimum);
            await Within(client.ConnectAsync());
            Check(client.Version == version, $"a client of {version} was served at {client.Version}");

            var chats = await Within(client.CallAsync<ChatsListParams, MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatSummary>>(ProtocolMethods.ChatsList, new ChatsListParams()));
            var page = await Within(client.CallAsync<MessagesPageParams, MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatMessage>>(ProtocolMethods.MessagesPage, new MessagesPageParams("chat-1")));
            Check(chats.Items.Count == 2 && page.Items.Count == 2 && page.Items[0].ChatId == "chat-1", $"a client of {version} could not read");
            var sends = fake.CallsOf(ProtocolMethods.MessagesSend);
            var send = new SendTextParams($"window-{version}", "chat-1", "hello");
            var receipt = await Within(client.MutateAsync<SendTextParams, MessageLink.Core.Services.SendReceipt>(ProtocolMethods.MessagesSend, send));
            var repeat = await Within(client.MutateAsync<SendTextParams, MessageLink.Core.Services.SendReceipt>(ProtocolMethods.MessagesSend, send));
            Check(receipt.ChatId == "chat-1" && repeat.PendingMessageId == receipt.PendingMessageId && fake.CallsOf(ProtocolMethods.MessagesSend) == sends + 1, $"a client of {version} sent twice or not at all");

            // A state of this round's own, told from the one a feed starts with (the last appended): the client must be
            // given it.
            var feed = await Within(client.SubscribeEventsAsync(null, null));
            var state = ProtocolTransportChecks.FakeState() with { Revisions = new MessageLink.Protocol.AccountRevisions(Messenger: 1000 + version) };
            events.AppendState(state);
            EventItem? item;
            do item = await Within(feed.ReadAsync());
            while (item is not null && item.State?.Revisions.Messenger != 1000 + version);
            Check(item?.State is { } seen && seen.Scopes.Count == state.Scopes.Count, $"a client of {version} was not given the host's state");
            var rows = await Within(client.CallAsync<StateSyncParams, StateSyncResult>(ProtocolMethods.StateSync, new StateSyncParams()));
            Check(rows.Epoch.Length > 0, $"a client of {version} could not read the shared state");
        }
        Check(server.Lines.All.Count(line => line.StartsWith("protocol hello version=", StringComparison.Ordinal)) >= ProtocolVersion.Current - ProtocolVersion.Supported + 1);
        Console.WriteLine($"PASS A client of each protocol from {ProtocolVersion.Supported} to {ProtocolVersion.Current}, greeting as the installed release does, connects over TLS to the current server at its own version, reads, sends once, gets the host's state and the shared state");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSupportWindowChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    internal static string FixturePath(int version) =>
        Path.Combine(TestKit.AppSourceRoot(), "tests", "MessageLink.ContractTests", "Fixtures", $"protocol-wire-{version}.json");

    // ---- The rule ----

    private static void Policy()
    {
        Check(ProtocolVersion.Minimum <= ProtocolVersion.Supported && ProtocolVersion.Supported <= ProtocolVersion.Current, "the window is not inside what the host speaks");
        Check(InstalledRelease <= ProtocolVersion.Current, "the installed release is newer than the wire this build describes");
        // Impractical compatibility may be retired. An installed release outside the promised window must then be
        // refused at greeting, rather than admitted to unreadable wire.
        Check(InstalledRelease >= ProtocolVersion.Supported || ProtocolVersion.Minimum > InstalledRelease, "a retired installed client is still admitted instead of being told to update");
        // The floor's own wire is held, and the installed release's.
        foreach (var version in Held) Check(File.Exists(FixturePath(version)), $"protocol {version} has no wire fixture of its own");
        // Everything the description names by name is in this build: a misspelt word class, limit or row would quietly
        // hold nothing.
        Check(ProtocolWire.WordClasses.Where(name => ProtocolWire.Resolve(name) is null).ToArray() is [], "a word class names nothing");
        Check(ProtocolWire.InputLimits.Concat(ProtocolWire.OutputLimits).Concat(ProtocolWire.Pinned).All(name => ProtocolWire.Resolve(name[..name.LastIndexOf('.')])?.GetField(name[(name.LastIndexOf('.') + 1)..]) is { IsLiteral: true }), "a limit names nothing");
        // The samples are made with the server's own row writers in this build; only an older commit falls back to
        // writing them itself.
        Check(ProtocolWire.RowWriters.All(writer => ProtocolWire.Writer(writer.Writer, writer.Row) is not null), "a row writer the samples are made with is gone");
        Check(ProtocolWire.ServerRows.Values.All(row => row.Type is not null) && ProtocolWire.ServerRows.Keys.All(category => SharedCategories.All.Any(known => known.Category == category)), "a row names nothing");
        // Every event kind the server has is described, so a new one is described as it is added.
        var kinds = typeof(EventKinds).GetFields().Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!).Order(StringComparer.Ordinal);
        Check(kinds.SequenceEqual(ProtocolWire.EventPayloads.Keys.Order(StringComparer.Ordinal)), "an event kind is not in ProtocolWire.EventPayloads");
        // A server never turns away a client inside the window, whatever the client says its lowest is.
        for (var version = ProtocolVersion.Supported; version <= ProtocolVersion.Current; version++)
            Check(ProtocolVersion.Negotiate(version, version) == version && ProtocolVersion.Negotiate(version) == version && ProtocolVersion.Negotiate(version, ProtocolVersion.Minimum) == version,
                $"a client of {version} is not served at {version}");
        Console.WriteLine($"PASS The support window runs from protocol {ProtocolVersion.Supported} (its own wire kept) to {ProtocolVersion.Current}, keeps the installed release's {InstalledRelease} inside it or refuses its greeting, every event kind is described, and every client inside it is served at its own version");
    }

    // ---- The wire ----

    private static void Wire()
    {
        var current = ProtocolWire.Describe();
        if (Environment.GetEnvironmentVariable("MESSAGELINK_WRITE_WIRE") == "1")
        {
            var target = FixturePath(ProtocolVersion.Current);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, ProtocolWire.Text(current));
            Console.WriteLine($"PASS Wrote the wire of protocol {ProtocolVersion.Current} to {Path.GetFileName(target)}");
            if (!Held.Contains(ProtocolVersion.Current)) return;
        }
        foreach (var version in Held)
        {
            var old = JsonNode.Parse(File.ReadAllText(FixturePath(version)))!.AsObject();
            Check(old["protocol"]!.GetValue<int>() == version, "the fixture is of another version");
            var problems = Compare(old, current).Where(problem => !RetiredFor(version, problem)).ToList();
            Check(problems.Count == 0, "the current protocol breaks a client of " + version + ": " + string.Join("; ", problems.Take(40)));
            // The comparison is not empty: the fixture names every method, event, row, category, limit and word list an
            // installed client may use.
            Check(old["methods"]!.AsObject().Count > 100 && old["events"]!.AsObject().Count >= 8 && old["rows"]!.AsObject().Count >= 4 && old["rowSamples"]!.AsObject().Count >= 4
                && old["categories"]!.AsObject().Count >= 10 && old["limits"]!.AsObject().Count >= 20 && old["keySamples"]!.AsObject().Count >= 10 && old["words"]!.AsObject().Count >= 16,
                "the fixture is missing methods, events, rows, categories, limits or words");
        }
        Console.WriteLine($"PASS The protocol only adds to what a client of {string.Join(" or ", Held)} speaks: every method, event, frame and the pairing it uses is there, nothing it sends became required or is ignored, nothing it reads went missing, optional or retyped, the server's rows keep their shapes and the bytes it writes, every category it keeps is still handed to it, no limit on what it sends shrank, no word it knows changed, and no enum word reaches it unknown");
    }

    // The comparison catches each kind of break, made on a copy of the fixture, and lets through what only adds.
    private static void Detects()
    {
        // Made on the oldest fixture kept, whatever the window: a sample of every kind of thing the comparison reads.
        var fixture = JsonNode.Parse(File.ReadAllText(FixturePath(18)))!.AsObject();
        JsonObject Copy() => JsonNode.Parse(fixture.ToJsonString())!.AsObject();
        List<string> Broken(Action<JsonObject> change)
        {
            var now = Copy();
            change(now);
            return Compare(fixture, now);
        }
        JsonObject Member(JsonObject wire, string type, string member, string table = "objects") => wire[table]![type]![member]!.AsObject();
        JsonObject Required() => new() { ["shape"] = "string", ["notNull"] = true, ["hasDefault"] = false };

        Check(Compare(fixture, Copy()).Count == 0, "the fixture differs from itself");
        Check(Broken(now => now["methods"]!.AsObject().Remove("devices.list")).Single() == "devices.list: gone");
        // What was taken out on purpose is let go by name, and nothing beside it: not another method, not a changed
        // word of a retired kind, not a word kept elsewhere.
        Check(Retired("accounts.move.hold: gone") && Retired("words MoveStates: gone") && Retired("word ServerAccountStates.Moving: gone") && Retired("limit AccountMoveUpload.MaxPieceBytes: gone")
            && !Retired("devices.list: gone") && !Retired("accounts.move.hold: mutation changed") && !Retired("word ServerAccountStates.Saved: gone") && !Retired("words ServerLogNames: gone")
            && !Retired("limit AccountMoveUpload.MaxPieceBytes: was 2, now 1, and a client of 18 sends up to 2") && !Retired("accounts.list: gone")
            && RetiredFor(37, "row sample scheduled.State: was 1, now \"sending\"") && !RetiredFor(38, "row sample scheduled.State: was \"sending\", now 1")
            && !RetiredFor(37, "row sample scheduled.Text: was \"a\", now \"b\"") && !RetiredFor(37, "row sample refused.State: was 1, now 2")
            && Retired("accounts.hermes.configure: gone") && Retired("event state.hermes.canConfigure: gone, and an older client reads it")
            && !Retired("accounts.hermes.newConversation: gone") && !Retired("accounts.hermes.configure: mutation changed")
            && !Retired("event state.hermes.address: gone, and an older client reads it") && !Retired("event state.hermes.canConfigure: was bool, now string"),
            "the retirement lets more go than the move, Hermes's setup from a client and the scheduled row's names");
        Check(Broken(now => now["objects"]!["PairedDevice"]!.AsObject().Remove("name")).Any(problem => problem.EndsWith(".name: gone, and an older client reads it", StringComparison.Ordinal)));
        Check(Broken(now => Member(now, "PairedDevice", "created")["notNull"] = false).Any(problem => problem.Contains(".created: may now be absent", StringComparison.Ordinal)));
        Check(Broken(now => now["objects"]!["DeviceIdParams"]!.AsObject()["reason"] = Required()).Single() == "devices.revoke.params.reason: new and required, and an older client never sends it");
        Check(Broken(now => now["objects"]!["DeviceIdParams"]!.AsObject()["reason"] = new JsonObject { ["shape"] = "string", ["notNull"] = false, ["hasDefault"] = true }).Count == 0,
            "an optional new param was called a break");
        Check(Broken(now => now["objects"]!["PairedDevice"]!.AsObject()["nickname"] = Required()).Count == 0, "a new member of something a client reads was called a break");
        Check(Broken(now => now["objects"]!["DeviceIdParams"]!.AsObject().Remove("id")).Any(problem => problem.Contains(".id: gone, so what an older client sends there is ignored", StringComparison.Ordinal)));
        Check(Broken(now => Member(now, "PairedDevice", "created")["shape"] = "string").Any(problem => problem.Contains(".created: was datetime, now string", StringComparison.Ordinal)));
        // A whole number that becomes a fraction is a change of shape too.
        Check(Broken(now => Member(now, "PairingCodeIssued", "expiresSeconds")["shape"] = "float").Any(problem => problem.Contains(".expiresSeconds: was int, now float", StringComparison.Ordinal)));
        Check(Broken(now => now["enums"]!["MessengerEncryption"]!.AsArray().Add("someNewWord")).Any(problem => problem.Contains("the new word someNewWord could reach a client", StringComparison.Ordinal)));
        Check(Broken(now => now["events"]!.AsObject().Remove(EventKinds.State)).Single() == "event state: gone");
        Check(Broken(now => now["methods"]!["devices.revoke"]!["mutation"] = true).Single() == "devices.revoke: mutation changed");
        // The server's own rows, read by every client of it.
        Check(Broken(now => now["rowObjects"]!["ScheduledSend"]!.AsObject().Remove("Due")).Any(problem => problem.Contains("row scheduled.Due: gone, and an older client reads it", StringComparison.Ordinal)));
        Check(Broken(now => now["rows"]!.AsObject().Remove(SharedCategories.RefusedBefore)).Single() == "row outbox: gone");
        // The words: one that changed, or went, breaks a client that knows it; a new one does not.
        Check(Broken(now => now["words"]!["ProtocolErrorCodes"]!["NotSupported"] = "unsupported_now").Single() == "word ProtocolErrorCodes.NotSupported: was not_supported, now unsupported_now");
        Check(Broken(now => now["words"]!["ServerLogNames"]!.AsObject().Remove("Server")).Single() == "word ServerLogNames.Server: gone");
        Check(Broken(now => now["words"]!["ServerLogNames"]!["Later"] = "later").Count == 0, "a new word was called a break");
        // The pairing, which a client of any version must still be able to do.
        Check(Broken(now => now["objects"]!["PairClaimParams"]!.AsObject()["proof"] = Required()).Single() == "pairing.params.proof: new and required, and an older client never sends it");
        // Words by value: a constant renamed with its word kept is no break; a word gone from a list is, and so is a
        // status or state an older client reads that changed.
        Check(Broken(now =>
        {
            var names = now["words"]!["ServerLogNames"]!.AsObject();
            var word = names["Server"]!.GetValue<string>();
            names.Remove("Server");
            names["ServerLog"] = word;
        }).Count == 0, "a renamed constant was called a break");
        Check(Broken(now => now["words"]!["ServerLogNames"]!["All"]!.AsArray().RemoveAt(0)).Single() == "word ServerLogNames.All: server is gone from it");
        Check(Broken(now => now["words"]!["ScheduledStatuses"]!["AlreadySending"] = "sending").Single() == "word ScheduledStatuses.AlreadySending: was already_sending, now sending");
        Check(Broken(now => now["words"]!["UnsettledStates"]!["Unknown"] = "uncertain").Single() == "word UnsettledStates.Unknown: was unknown, now uncertain");
        Check(Broken(now => now["words"]!["SharedCategories"]!["PrivateReadingWords"]!.AsArray().RemoveAt(1)).Single() == "word SharedCategories.PrivateReadingWords: messenger is gone from it");
        // The bytes the server writes: a version, a spelling or an enum's number that changed breaks a client that
        // reads the row; a new member does not.
        Check(Broken(now => now["rowSamples"]!["snooze"]!["Version"] = 2).Single() == "row sample snooze.Version: was 1, now 2");
        Check(Broken(now => now["rowSamples"]!["scheduled"] = new JsonObject { ["id"] = "host:scheduled:sample", ["chatId"] = "chat-sample" })
            .Any(problem => problem == "row sample scheduled.Id: gone"), "rows written in another spelling were let through");
        Check(Broken(now => now["rowSamples"]!["scheduled"]!["State"] = "sending").Single() == "row sample scheduled.State: was 1, now \"sending\"");
        Check(Broken(now => now["rowSamples"]!["outbox"]!["Later"] = "new").Count == 0, "a new member of a row was called a break");
        // A row an older client wrote that the server no longer reads.
        var unread = Copy();
        unread["rowSamples"]!["snooze"]!["Version"] = 2;
        Check(Compare(unread, unread).Single() == "row sample snooze: one an older client wrote is no longer read");
        // The merges, which the clients write and the server reads: nothing new in them may be required.
        Check(Broken(now => now["rowObjects"]!["MergedConversation"]!.AsObject()["Color"] = Required()).Single() == "row merges[].Color: new and required, and an older client never sends it");
        Check(Broken(now => now["rowObjects"]!["ScheduledSend"]!.AsObject()["Later"] = Required()).Count == 0, "a new member of a row a client only reads was called a break");
        // The categories: one handed to an older client only from a later version, or taken from its writes, breaks it.
        Check(Broken(now => now["categories"]!["snooze|*"]!["since"] = 19).Single() == "category snooze|*: now from protocol 19, so a client of 18 is not handed it");
        Check(Broken(now => now["categories"]!["draft|*"]!["hostOwned"] = true).Single() == "category draft|*: now written by the host alone, so a client of 18 has its writes refused");
        Check(Broken(now => now["categories"]!.AsObject().Remove("merges|groups")).Single() == "category merges|groups: gone");
        // The limits on what a client sends: smaller breaks it, larger does not.
        Check(Broken(now => now["limits"]!["SharedLimits.ValueBytes"] = 1000).Single() == "limit SharedLimits.ValueBytes: was 1048576, now 1000, and a client of 18 sends up to 1048576");
        Check(Broken(now => now["limits"]!["RemoteSignIn.MaxEvents"] = 128).Count == 0, "a larger limit was called a break");
        // The snoozes are written both ways: nothing new in them may be required either.
        Check(Broken(now => now["rowObjects"]!["SnoozeEntry"]!.AsObject()["Color"] = Required()).Single() == "row snooze.Color: new and required, and an older client never sends it");
        // A name or a saved message an older client wrote that the server no longer reads.
        var unreadName = Copy();
        unreadName["rowSamples"]!["name"] = 5;
        Check(Compare(unreadName, unreadName).Single() == "row sample name: one an older client wrote is no longer read");
        var unreadSaved = Copy();
        unreadSaved["rowSamples"]!["saved"]!["Value"]!["Message"]!["ChatId"] = "another-chat";
        Check(Compare(unreadSaved, unreadSaved).Single() == "row sample saved: one an older client wrote is no longer read");
        // Rows filed under other keys; a number both sides pin; a limit on what a client sends (an upload's chunk);
        // what the server sends against the frame an older client takes; a whole number that no longer fits 32 bits.
        Check(Broken(now => now["keySamples"]!["snooze"] = "snooze:elsewhere").Single() == "key snooze: filed under another key now");
        Check(Broken(now => now["pinned"]!["MoveBundle.CurrentVersion"] = 2).Single() == "pinned MoveBundle.CurrentVersion: was 1, now 2");
        Check(Broken(now => now["limits"]!["UploadStore.MaxChunkBytes"] = 512 * 1024).Single() == "limit UploadStore.MaxChunkBytes: was 1048576, now 524288, and a client of 18 sends up to 1048576");
        Check(Broken(now => now["outputLimits"]!["SharedLimits.PageBytes"] = 5 * 1024 * 1024).Single() == "output SharedLimits.PageBytes: 5242880, not under the 4194304 bytes a client of 18 takes in a frame");
        Check(Broken(now => Member(now, "PairingCodeIssued", "expiresSeconds")["shape"] = "long").Any(problem => problem.Contains(".expiresSeconds: was int, now long", StringComparison.Ordinal)));
        // Widening a whole number the server reads breaks nothing; a row's enum member renamed with its number kept is
        // the same on the wire.
        Check(Broken(now => Member(now, "MediaReadParams", "count")["shape"] = "long").Count == 0, "a wider whole number the server reads was called a break");
        Check(Broken(now =>
        {
            var states = now["rowEnums"]!["ScheduledSendState"]!.AsArray();
            var index = states.Select(word => word!.GetValue<string>()).ToList().FindIndex(word => word.StartsWith("Sending=", StringComparison.Ordinal));
            states[index] = "Dispatching=" + states[index]!.GetValue<string>()["Sending=".Length..];
        }).Count == 0, "a row enum member renamed with its number kept was called a break");
        // A row's use is the one its release had: a row that release wrote is held as written even if the current code
        // lists it as only read.
        var written = Copy();
        written["rowUses"]!["scheduled"] = "sent";
        var writtenNow = Copy();
        writtenNow["rowObjects"]!["ScheduledSend"]!.AsObject()["Later"] = Required();
        Check(Compare(written, writtenNow).Single() == "row scheduled.Later: new and required, and an older client never sends it", "a row's use came from the current code");
        // Rows go to every connection, so a word the server promises to keep from older connections is no excuse in a
        // row.
        GatedWords["ScheduledSendReason"] = new(StringComparer.Ordinal) { ["Later=99"] = ProtocolVersion.Current };
        try { Check(Broken(now => now["rowEnums"]!["ScheduledSendReason"]!.AsArray().Add("Later=99")).Count == 1, "a gated word was let into a row"); }
        finally { GatedWords.Remove("ScheduledSendReason"); }
        // A member marked required is described as one a writer must send.
        var required = ProtocolWire.ObjectOf(typeof(WithRequired));
        Check(required["reason"] is { } reason && reason["hasDefault"]!.GetValue<bool>() == false && required["note"]!["hasDefault"]!.GetValue<bool>(), required.ToJsonString());
        Console.WriteLine("PASS The wire comparison finds each kind of break (a gone method, event or row other than the move taken out on purpose, a read member removed, made optional or retyped, a new required or dropped param, an unknown enum word, a changed mutation flag, a changed or gone word or list word, a pairing that needs more, a row's bytes that changed or are no longer read, a required member in the merges, a category handed later or taken over, a smaller limit) and lets additions and renamed constants through");
    }

    /// <summary>What a client that speaks <paramref name="old"/> would find broken in <paramref name="current"/>; empty
    /// when the current wire only adds.</summary>
    internal static List<string> Compare(JsonObject old, JsonObject current)
    {
        var problems = new List<string>();
        var version = old["protocol"]!.GetValue<int>();
        current = AsServedTo(current, version);
        var protocol = new Comparer(old, current, "objects", "enums", problems);
        foreach (var (name, method) in old["methods"]!.AsObject())
        {
            if (current["methods"]![name] is not JsonObject now) { problems.Add($"{name}: gone"); continue; }
            if (method!["mutation"]!.GetValue<bool>() != now["mutation"]!.GetValue<bool>()) problems.Add($"{name}: mutation changed");
            var sent = method["params"]?.GetValue<string>();
            var taken = now["params"]?.GetValue<string>();
            if (sent is not null && taken is null) problems.Add($"{name}: takes no params now");
            else if (sent is null && taken is not null) protocol.Required(taken, name + ".params");
            else if (sent is not null) protocol.Shape(sent, taken!, Role.Sent, name + ".params");
            protocol.Shape(method["result"]!.GetValue<string>(), now["result"]!.GetValue<string>(), Role.Read, name + ".result");
        }
        foreach (var (kind, payload) in old["events"]!.AsObject())
        {
            if (!current["events"]!.AsObject().ContainsKey(kind)) { problems.Add($"event {kind}: gone"); continue; }
            if (payload is not null) protocol.Shape(payload.GetValue<string>(), current["events"]![kind]!.GetValue<string>(), Role.Read, "event " + kind);
        }
        foreach (var (word, frame) in old["frames"]!.AsObject())
        {
            if (current["frames"]![word] is not { } now) { problems.Add($"frame {word}: gone"); continue; }
            // A client writes hello, req and cancel, and reads hello, res and event.
            if (word is "hello" or "req" or "cancel") protocol.Shape(frame!.GetValue<string>(), now.GetValue<string>(), Role.Sent, "frame " + word);
            if (word is "hello" or "res" or "event") protocol.Shape(frame!.GetValue<string>(), now.GetValue<string>(), Role.Read, "frame " + word);
        }
        protocol.Shape(old["pairing"]!["params"]!.GetValue<string>(), current["pairing"]!["params"]!.GetValue<string>(), Role.Sent, "pairing.params");
        protocol.Shape(old["pairing"]!["result"]!.GetValue<string>(), current["pairing"]!["result"]!.GetValue<string>(), Role.Read, "pairing.result");

        // The rows, each as an older client meets it: as its release described it (rowUses), else as the current code
        // lists it, else as one it reads.
        var rows = new Comparer(old, current, "rowObjects", "rowEnums", problems, gated: false);
        foreach (var (category, shape) in old["rows"]!.AsObject())
        {
            if (current["rows"]![category] is not { } now) { problems.Add($"row {category}: gone"); continue; }
            var use = old["rowUses"]?[category]?.GetValue<string>() is { } word && Enum.TryParse<ProtocolWire.RowUse>(word, ignoreCase: true, out var kept) ? kept
                : ProtocolWire.ServerRows.TryGetValue(category, out var row) ? row.Use : ProtocolWire.RowUse.Read;
            if (use != ProtocolWire.RowUse.Sent) rows.Shape(shape!.GetValue<string>(), now.GetValue<string>(), Role.Read, "row " + category);
            if (use != ProtocolWire.RowUse.Read) rows.Shape(shape!.GetValue<string>(), now.GetValue<string>(), Role.Sent, "row " + category);
        }
        // The bytes the writers make: everything the reader found in a row is still there, with the same value (a
        // version, a spelling, an enum's number), and a row an older writer made is still read.
        foreach (var (category, sample) in old["rowSamples"]?.AsObject() ?? [])
        {
            if (current["rowSamples"]?[category] is not { } now) { problems.Add($"row sample {category}: gone"); continue; }
            Contains(sample!, now, "row sample " + category, problems);
            if (!ProtocolWire.ReadsBack(category, sample!)) problems.Add($"row sample {category}: one an older client wrote is no longer read");
        }
        // The keys rows are filed under.
        foreach (var (category, key) in old["keySamples"]?.AsObject() ?? [])
            if (current["keySamples"]?[category]?.GetValue<string>() is not { } now || now != key!.GetValue<string>()) problems.Add($"key {category}: filed under another key now");

        // A category an older client keeps must still be handed to it, and one it writes must still take its writes.
        foreach (var (key, then) in old["categories"]?.AsObject() ?? [])
        {
            if (then!["since"]!.GetValue<int>() > version) continue;
            if (current["categories"]?[key] is not { } now) { problems.Add($"category {key}: gone"); continue; }
            if (now["since"]!.GetValue<int>() > version) problems.Add($"category {key}: now from protocol {now["since"]}, so a client of {version} is not handed it");
            if (!then["hostOwned"]!.GetValue<bool>() && now["hostOwned"]!.GetValue<bool>()) problems.Add($"category {key}: now written by the host alone, so a client of {version} has its writes refused");
        }
        // What a client sends is held to limits that may not shrink; what the server sends stays under the client's
        // frame limit; the pinned numbers stay as they were.
        foreach (var (name, then) in old["limits"]?.AsObject() ?? [])
        {
            if (current["limits"]?[name] is not { } now) problems.Add($"limit {name}: gone");
            else if (Number(now) < Number(then!)) problems.Add($"limit {name}: was {then}, now {now}, and a client of {version} sends up to {then}");
        }
        if (old["limits"]?[ProtocolWire.FrameLimit] is { } frameLimit)
            foreach (var (name, now) in current["outputLimits"]?.AsObject() ?? [])
            {
                if (Number(now!) >= Number(frameLimit)) problems.Add($"output {name}: {now}, not under the {frameLimit} bytes a client of {version} takes in a frame");
                else if (ProtocolWire.MaxOutputFrameBytes(name, Number(now!), current) > Number(frameLimit))
                    problems.Add($"output {name}: its encoded frame exceeds the {frameLimit} bytes a client of {version} takes");
            }
        foreach (var (name, then) in old["pinned"]?.AsObject() ?? [])
            if (current["pinned"]?[name] is not { } now || Number(now) != Number(then!)) problems.Add($"pinned {name}: was {then}, now {current["pinned"]?[name]?.ToJsonString() ?? "gone"}");

        // The words, by value: a constant renamed with its word unchanged changes nothing on the wire; a word changed
        // or gone does.
        foreach (var (holder, constants) in old["words"]!.AsObject())
        {
            if (current["words"]![holder] is not JsonObject now) { problems.Add($"words {holder}: gone"); continue; }
            var values = now.Where(pair => pair.Value is JsonValue).Select(pair => pair.Value!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            foreach (var (name, value) in constants!.AsObject())
            {
                if (value is JsonArray list)
                {
                    if (now[name] is not JsonArray still) { problems.Add($"words {holder}.{name}: gone"); continue; }
                    var kept = still.Select(word => word!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                    foreach (var word in list.Select(word => word!.GetValue<string>()).Where(word => !kept.Contains(word))) problems.Add($"word {holder}.{name}: {word} is gone from it");
                    continue;
                }
                var was = value!.GetValue<string>();
                if (values.Contains(was)) continue;
                problems.Add(now[name] is JsonValue changed ? $"word {holder}.{name}: was {was}, now {changed.GetValue<string>()}" : $"word {holder}.{name}: gone");
            }
        }
        return problems;
    }

    // The wire as a client of `version` is served it: below 35 the refused sends' rows, keys and category go by their
    // older name (the dispatcher's SharedCategories.ToWire), so the comparison sees what such a client is actually
    // handed.
    internal static JsonObject AsServedTo(JsonObject current, int version)
    {
        if (version >= ProtocolVersion.RefusedRows) return current;
        var served = JsonNode.Parse(current.ToJsonString())!.AsObject();
        foreach (var table in new[] { "rows", "rowUses", "rowSamples", "keySamples", "categories" })
        {
            if (served[table] is not JsonObject members) continue;
            foreach (var name in members.Select(pair => pair.Key).Where(name => name == SharedCategories.Refused.Category || name.StartsWith(SharedCategories.Refused.Category + "|", StringComparison.Ordinal)).ToList())
            {
                var value = members[name]!.DeepClone();
                members.Remove(name);
                if (table == "keySamples") value = SharedCategories.ToWire(value.GetValue<string>(), version);
                members[SharedCategories.RefusedBefore + name[SharedCategories.Refused.Category.Length..]] = value;
            }
        }
        return served;
    }

    private static long Number(JsonNode node) => long.Parse(node.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    // Whether everything in an older sample is in the current one, the same: objects member by member (new members are
    // fine), arrays item by item, values exactly.
    private static void Contains(JsonNode old, JsonNode current, string path, List<string> problems)
    {
        switch (old)
        {
            case JsonObject members when current is JsonObject now:
                foreach (var (name, value) in members)
                {
                    if (!now.TryGetPropertyValue(name, out var still)) problems.Add($"{path}.{name}: gone");
                    else if (value is null || still is null)
                    {
                        if (value?.ToJsonString() != still?.ToJsonString()) problems.Add($"{path}.{name}: was {value?.ToJsonString() ?? "null"}, now {still?.ToJsonString() ?? "null"}");
                    }
                    else Contains(value, still, path + "." + name, problems);
                }
                break;
            case JsonArray items when current is JsonArray now && items.Count == now.Count:
                for (var index = 0; index < items.Count; index++)
                {
                    if (items[index] is { } item && now[index] is { } still) Contains(item, still, $"{path}[{index}]", problems);
                    else if (items[index]?.ToJsonString() != now[index]?.ToJsonString()) problems.Add($"{path}[{index}]: changed");
                }
                break;
            default:
                if (old.ToJsonString() != current.ToJsonString()) problems.Add($"{path}: was {old.ToJsonString()}, now {current.ToJsonString()}");
                break;
        }
    }

    private enum Role { Sent, Read }

    // Compares shapes through one pair of tables (the protocol's, or the rows'), adding what breaks to the shared list.
    // `gated`: whether GatedWords may excuse a new enum word; never for the rows, which every connection is handed
    // whatever it negotiated.
    private sealed class Comparer(JsonObject old, JsonObject current, string objects, string enums, List<string> problems, bool gated = true)
    {
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);

        // A method that took nothing and now takes params: nothing in them may be required, since an older client sends
        // none.
        public void Required(string shape, string path)
        {
            if (!shape.StartsWith("object:", StringComparison.Ordinal)) return;
            foreach (var (member, now) in Members(current, shape))
                if (IsRequired(now!)) problems.Add($"{path}.{member}: required, and an older client sends no params");
        }

        public void Shape(string before, string after, Role role, string path)
        {
            if (!seen.Add($"{role}|{before}|{after}")) return;
            // A whole number widened where the server reads it (a client's int fits a long) or narrowed where the
            // client reads it (the server's int fits a client's long) breaks nothing.
            if (before == "int" && after == "long" && role == Role.Sent || before == "long" && after == "int" && role == Role.Read) return;
            var (beforeKind, beforeTail) = Split(before);
            var (afterKind, afterTail) = Split(after);
            if (beforeKind != afterKind) { problems.Add($"{path}: was {before}, now {after}"); return; }
            switch (beforeKind)
            {
                case "array":
                case "map":
                    Shape(beforeTail, afterTail, role, path + "[]");
                    break;
                case "enum":
                    Words(beforeTail, afterTail, role, path);
                    break;
                case "object":
                    Object(before, after, role, path);
                    break;
                default:
                    if (before != after) problems.Add($"{path}: was {before}, now {after}");
                    break;
            }
        }

        // An enum's words as the wire has them: the protocol's are names; the rows' are numbers (described as Name=N),
        // so a member renamed with its number kept is the same word.
        private static string OnWire(string word) => word.IndexOf('=') is var equals and >= 0 ? word[(equals + 1)..] : word;

        private void Words(string beforeName, string afterName, Role role, string path)
        {
            var before = old[enums]![beforeName]!.AsArray().Select(word => word!.GetValue<string>()).ToList();
            var after = current[enums]![afterName]!.AsArray().Select(word => word!.GetValue<string>()).ToList();
            var beforeOnWire = before.Select(OnWire).ToHashSet(StringComparer.Ordinal);
            var afterOnWire = after.Select(OnWire).ToHashSet(StringComparer.Ordinal);
            // What an older client sends must still be understood.
            if (role == Role.Sent)
                foreach (var word in before.Where(word => !afterOnWire.Contains(OnWire(word)))) problems.Add($"{path}: the word {word} is gone");
            if (role != Role.Read) return;
            // What it reads must be a word it knows, unless the server keeps the new one from it.
            Dictionary<string, int> excused = gated ? GatedWords.GetValueOrDefault(afterName) ?? [] : [];
            foreach (var word in after.Where(word => !beforeOnWire.Contains(OnWire(word)) && !excused.ContainsKey(word))) problems.Add($"{path}: the new word {word} could reach a client that cannot read it");
        }

        private void Object(string before, string after, Role role, string path)
        {
            var was = Members(old, before).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.Ordinal);
            var now = Members(current, after).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.Ordinal);
            foreach (var (member, then) in was)
            {
                if (!now.TryGetValue(member, out var still))
                {
                    problems.Add(role == Role.Read ? $"{path}.{member}: gone, and an older client reads it" : $"{path}.{member}: gone, so what an older client sends there is ignored");
                    continue;
                }
                if (role == Role.Read && then["notNull"]!.GetValue<bool>() && !still["notNull"]!.GetValue<bool>()) problems.Add($"{path}.{member}: may now be absent, and an older client counts on it");
                if (role == Role.Sent && IsRequired(still) && !IsRequired(then)) problems.Add($"{path}.{member}: now required, and an older client may leave it out");
                Shape(then["shape"]!.GetValue<string>(), still["shape"]!.GetValue<string>(), role, path + "." + member);
            }
            if (role == Role.Sent)
                foreach (var (member, added) in now.Where(pair => !was.ContainsKey(pair.Key)))
                    if (IsRequired(added)) problems.Add($"{path}.{member}: new and required, and an older client never sends it");
        }

        private static bool IsRequired(JsonNode member) => member["required"]?.GetValue<bool>() == true || member["notNull"]!.GetValue<bool>() && !member["hasDefault"]!.GetValue<bool>();

        private IEnumerable<KeyValuePair<string, JsonNode?>> Members(JsonObject wire, string shape) => wire[objects]![shape["object:".Length..]]!.AsObject();

        private static (string Kind, string Tail) Split(string shape)
        {
            var colon = shape.IndexOf(':');
            return colon < 0 ? (shape, "") : (shape[..colon], shape[(colon + 1)..]);
        }
    }
}
