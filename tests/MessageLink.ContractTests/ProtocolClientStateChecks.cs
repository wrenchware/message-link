using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;

// client.state: what only a client knows and the server's own code acts on (is anybody looking, is a dialog open, which
// services are read privately, may link previews be fetched), stated to the host so a host in another process does not
// read the window's objects. The sink here is a stand-in for the wire checks; the combination, the saved last-known
// values and the consumers are the real ServerClientState, and nothing touches a provider, a session, a read marker or
// a typing indicator.
internal static class ProtocolClientStateChecks
{
    public static async Task RunAsync()
    {
        Catalogue();
        await ConformanceAsync();
        await DoorAsync();
        Combination();
        await ConnectionsAsync();
        await MemoryAsync();
        await SafetyNetAsync();
        await StaleClientAsync();
        await ReporterAsync();
        await ReconnectAsync();
        await LateRequestAsync();
        await InstagramPaceAsync();
        Busy();
        Guards();
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static async Task Until(Func<bool> condition, string what = "a condition the test waits for")
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException(what + " never held");
            await Task.Delay(2);
        }
    }

    private static readonly string[] Methods = [ProtocolMethods.ClientStateSet];

    /// <summary>Whether a catalogue method is one of these: the other protocol suites leave it to this one.</summary>
    public static bool Owns(string method) => Methods.Contains(method);

    internal static ClientStateParams Sample() => new(true, false, ["messenger", "google-messages"], true);

    // Params written by hand, member by member, as a peer in another language would.
    private sealed class Params : Dictionary<string, object?>;

    private static Params P(params (string Key, object? Value)[] members)
    {
        var parameters = new Params();
        foreach (var (key, value) in members) parameters[key] = value;
        return parameters;
    }

    private static ClientStateParams S(bool presence = false, bool busy = false, string[]? privateReading = null, bool linkPreviews = false) =>
        new(presence, busy, privateReading ?? [], linkPreviews);

    private sealed class Sink : IClientStateSink
    {
        private readonly List<(object Connection, ClientStateParams State)> applied = [];
        private readonly List<object> gone = [];
        public IReadOnlyList<(object Connection, ClientStateParams State)> Applied { get { lock (applied) return [.. applied]; } }
        public int Gone { get { lock (gone) return gone.Count; } }
        public void Apply(object connection, ClientStateParams state) { lock (applied) applied.Add((connection, state)); }
        public void Disconnected(object connection) { lock (gone) gone.Add(connection); }
    }

    // ---- The catalogue ----

    private static void Catalogue()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Count == Methods.Length && ProtocolMethods.ClientStateSet == "client.state", "client.state is in the catalogue once");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        var entry = entries.Single();
        // Latest wins and a repeat changes nothing, so it is not journaled; it takes the four members and answers
        // nothing.
        Check(!entry.Mutation && entry.Params == typeof(ClientStateParams) && entry.Result == typeof(Done) && entry.Member == "IClientStateSink.Apply");
        Check(Json(Sample()) == "{\"presence\":true,\"busy\":false,\"privateReading\":[\"messenger\",\"google-messages\"],\"linkPreviews\":true}", Json(Sample()));
        Console.WriteLine("PASS client.state is in the catalogue and the dispatcher's routes as a call with four members, not journaled, in camel case");
    }

    // ---- Conformance: the same state in one process and over the wire ----

    private static async Task ConformanceAsync()
    {
        foreach (var state in new[] { Sample(), S(), S(true, true, ["google-messages", "messenger", "instagram", "google-voice"], false), S(false, true, [], true) })
        {
            var direct = new Sink();
            var directConnection = new object();
            direct.Apply(directConnection, state);

            var sink = new Sink();
            using var protocol = LoopbackProtocol.Start(new ProtocolServices(ClientState: sink), "0.0.0-test");
            using var reporter = new ClientStateReporter(protocol.Client, () => state);
            reporter.Start();
            await Within(reporter.SettledAsync());
            Check(Json(direct.Applied.Single().State) == Json(sink.Applied.Single().State), "client.state differs through the transport: " + Json(sink.Applied.Single().State));
            Check(protocol.Served.Count(ProtocolMethods.ClientStateSet) == 1, "the proxied state did not cross the transport exactly once");
        }
        Console.WriteLine("PASS client.state gives the host the same four values over the wire as a direct call, and crosses exactly once");
    }

    // ---- What is refused at the door ----

    private static async Task DoorAsync()
    {
        var sink = new Sink();
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(ClientState: sink), "0.0.0-test");
        var client = protocol.Client;
        async Task Refused(Params parameters, string what) =>
            Check(await Catch(() => client.CallAsync<Params, Done>(ProtocolMethods.ClientStateSet, parameters)) is BackendException { Failure: BackendFailure.InvalidResponse }, what);

        object[] none = [];
        // A member left out would read as its default and could loosen what the person chose, so each must be stated.
        await Refused(P(("busy", false), ("privateReading", none), ("linkPreviews", true)), "no presence");
        await Refused(P(("presence", true), ("privateReading", none), ("linkPreviews", true)), "no busy");
        await Refused(P(("presence", true), ("busy", false), ("privateReading", none)), "no link previews");
        await Refused(P(("presence", true), ("busy", false), ("linkPreviews", true)), "no private reading");
        await Refused(P(("presence", true), ("busy", false), ("privateReading", null), ("linkPreviews", true)), "a null private reading");
        await Refused(P(("presence", "yes"), ("busy", false), ("privateReading", none), ("linkPreviews", true)), "a mistyped presence");
        await Refused(P(("presence", true), ("busy", false), ("privateReading", new string?[] { "messenger", null }), ("linkPreviews", true)), "a null service word");
        await Refused(P(("presence", true), ("busy", false), ("privateReading", new[] { "messenger", "" }), ("linkPreviews", true)), "an empty service word");
        await Refused(P(("presence", true), ("busy", false), ("privateReading", new[] { new string('x', ProtocolDispatcher.MaxClientStateWord + 1) }), ("linkPreviews", true)), "a service word past the limit");
        await Refused(P(("presence", true), ("busy", false), ("privateReading", Enumerable.Repeat("messenger", ProtocolDispatcher.MaxClientStateServices + 1).ToArray()), ("linkPreviews", true)), "too many services");
        Check(sink.Applied.Count == 0, "a request refused at the door reached the sink");

        // At the limits it is served; an unknown word is the server's to ignore, not the door's to refuse.
        await Within(client.CallAsync<ClientStateParams, Done>(ProtocolMethods.ClientStateSet, S(privateReading: [.. Enumerable.Repeat(new string('x', ProtocolDispatcher.MaxClientStateWord), ProtocolDispatcher.MaxClientStateServices)])));
        Check(sink.Applied.Count == 1);

        using var empty = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test");
        Check(await Catch(() => empty.Client.CallAsync<ClientStateParams, Done>(ProtocolMethods.ClientStateSet, S())) is NotSupportedException, "a host without the port answers not_supported");
        Console.WriteLine("PASS A client.state with a member missing, mistyped or out of range is refused invalid_request before the sink is touched, and a host without the port answers not_supported");
    }

    // ---- The combination ----

    private static IEnumerable<(bool Presence, bool Busy, IReadOnlyCollection<ReadService> Private, bool LinkPreviews)> Everything()
    {
        for (var mask = 0; mask < 16; mask++)
        {
            IReadOnlyCollection<ReadService> services = [.. PrivateReading.All.Where((_, index) => (mask & (1 << index)) != 0)];
            foreach (var presence in new[] { false, true })
                foreach (var busy in new[] { false, true })
                    foreach (var links in new[] { false, true })
                        yield return (presence, busy, services, links);
        }
    }

    private static void Combination()
    {
        Check(ServerClientState.Combine([]) is null, "nothing stated combines to nothing");
        var all = Everything().ToArray();
        Check(all.Length == 128);
        foreach (var a in all)
        {
            var alone = ServerClientState.Combine([a])!.Value;
            Check(alone.Present == a.Presence && alone.Busy == a.Busy && alone.LinkPreviews == a.LinkPreviews && alone.Private.SetEquals(a.Private), "one connection is itself");
            foreach (var b in all)
            {
                var both = ServerClientState.Combine([a, b])!.Value;
                // Present and busy if either is; a service private if either says so; link previews only if both allow
                // them.
                Check(both.Present == (a.Presence || b.Presence) && both.Busy == (a.Busy || b.Busy) && both.LinkPreviews == (a.LinkPreviews && b.LinkPreviews)
                    && both.Private.SetEquals(a.Private.Union(b.Private)), "the combination is not the restrictive one");
                // Fail closed, stated the other way: it is never less private, and never more allowing, than either
                // connection alone.
                Check(a.Private.All(both.Private.Contains) && b.Private.All(both.Private.Contains) && (!both.LinkPreviews || a.LinkPreviews && b.LinkPreviews), "the combination loosened a connection");
                Check(ServerClientState.Combine([b, a])!.Value.Private.SetEquals(both.Private) && ServerClientState.Combine([b, a])!.Value.LinkPreviews == both.LinkPreviews, "the order of connections mattered");
            }
        }
        Console.WriteLine("PASS Across 16384 pairs of client states the host's view is present or busy if either is, a service private if either says so and link previews only if both allow them, whatever the order");
    }

    // ---- Real connections ----

    private static readonly Regex LogLine = new(
        "^(host private-reading (service=[a-z-]+ (on|off)|refused kind=(read|typing) service=[a-z-]+ path=ungated)|client state clients=\\d+ present=(true|false) busy=(true|false) private_reading=[a-z|-]+ link_previews=(true|false)|client state memory save failed)$",
        RegexOptions.CultureInvariant);

    private static async Task ConnectionsAsync()
    {
        var lines = new List<string>();
        var state = new ServerClientState(log: line => { lock (lines) lines.Add(line); });
        var changes = new List<bool>();
        state.Changed += value => { lock (changes) changes.Add(value); };
        var services = new ProtocolServices(ClientState: state);

        // Never heard from: the most restrictive answers. Nobody is looking, nothing is open, every service is read
        // privately, no page is fetched.
        Check(!state.Present && !state.Busy && !state.LinkPreviews && state.Clients == 0 && PrivateReading.All.All(state.Reading.IsOn), "the defaults are not the most restrictive");

        var a = LoopbackProtocol.Start(services, "0.0.0-test");
        var b = LoopbackProtocol.Start(services, "0.0.0-test");
        await Within(a.Client.ConnectAsync());
        await Within(b.Client.ConnectAsync());
        // A connection that has said nothing adds nothing.
        Check(state.Clients == 0 && PrivateReading.All.All(state.Reading.IsOn) && !state.LinkPreviews);

        await Within(a.Client.CallAsync<ClientStateParams, Done>(ProtocolMethods.ClientStateSet, S(true, false, [], true)));
        Check(state.Present && !state.Busy && state.LinkPreviews && !PrivateReading.All.Any(state.Reading.IsOn) && state.Clients == 1, "one client's word");

        // Another connection that is more restrictive in each way but presence: present stays, the rest tighten.
        await Within(b.Client.CallAsync<ClientStateParams, Done>(ProtocolMethods.ClientStateSet, S(false, true, ["messenger"], false)));
        Check(state.Present && state.Busy && !state.LinkPreviews && state.Reading.IsOn(ReadService.Messenger) && !state.Reading.IsOn(ReadService.Instagram) && state.Clients == 2, "the combination of two");
        Check(state.Reading.IsOn("messenger:t-1") && !state.Reading.IsOn("instagram:t-1"), "the safety net reads the host's view by conversation");

        // A client's later word replaces its earlier one, and only its own.
        await Within(b.Client.CallAsync<ClientStateParams, Done>(ProtocolMethods.ClientStateSet, S(false, false, [], true)));
        Check(state.Present && !state.Busy && state.LinkPreviews && !PrivateReading.All.Any(state.Reading.IsOn), "latest wins");
        await Within(b.Client.CallAsync<ClientStateParams, Done>(ProtocolMethods.ClientStateSet, S(false, true, ["messenger", "unknown-service"], false)));
        Check(state.Reading.IsOn(ReadService.Messenger) && PrivateReading.All.Count(state.Reading.IsOn) == 1, "a word the host does not know is ignored");

        // A refused call leaves what the connection last said.
        Check(await Catch(() => b.Client.CallAsync<Params, Done>(ProtocolMethods.ClientStateSet, P(("presence", true)))) is BackendException);
        Check(state.Busy && !state.LinkPreviews && state.Reading.IsOn(ReadService.Messenger), "a refused call changed the view");

        // A leaves: only B counts.
        a.Dispose();
        await Until(() => state.Clients == 1, "the first client's word to be dropped");
        Check(!state.Present && state.Busy && !state.LinkPreviews && state.Reading.IsOn(ReadService.Messenger));

        // The last one leaves: nobody is looking and nothing is open, whatever was; the two preferences stay as they
        // last were.
        b.Dispose();
        await Until(() => state.Clients == 0, "the last client's word to be dropped");
        Check(!state.Present && !state.Busy && !state.LinkPreviews && state.Reading.IsOn(ReadService.Messenger) && PrivateReading.All.Count(state.Reading.IsOn) == 1, "no client: presence and busy are false, the preferences are the last known");
        lock (changes) Check(changes.SequenceEqual([true, false]), "presence announced " + string.Join(",", changes));

        // A client that comes back with less to hide loosens it; the server does not remember a stricter past.
        using var c = LoopbackProtocol.Start(services, "0.0.0-test");
        await Within(c.Client.CallAsync<ClientStateParams, Done>(ProtocolMethods.ClientStateSet, S(true, false, [], true)));
        Check(state.Present && state.LinkPreviews && !PrivateReading.All.Any(state.Reading.IsOn));

        lock (lines)
        {
            Check(lines.Count > 0 && lines.All(line => LogLine.IsMatch(line)), "a log line that is not a flag or a service word: " + lines.FirstOrDefault(line => !LogLine.IsMatch(line)));
            var views = lines.Where(line => line.StartsWith("client state", StringComparison.Ordinal)).ToArray();
            Check(views.Zip(views.Skip(1)).All(pair => pair.First != pair.Second), "a view that did not change was logged again");
        }
        Console.WriteLine("PASS The host's view over real connections is the restrictive combination of what they stated, ignores a silent or refused one, drops a connection's word when it ends, and has nobody looking when none is left");
    }

    // ---- The last known preferences ----

    private sealed class Protector : IStateProtector
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public int Protected;
        public bool Fail;
        public Task<byte[]> ProtectAsync(byte[] value)
        {
            if (Fail) throw new IOException("no");
            Interlocked.Increment(ref Protected);
            var output = new byte[value.Length + 28];
            RandomNumberGenerator.Fill(output.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(output.AsSpan(0, 12), value, output.AsSpan(28), output.AsSpan(12, 16));
            return Task.FromResult(output);
        }
        public Task<byte[]> UnprotectAsync(byte[] value)
        {
            var output = new byte[value.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), output);
            return Task.FromResult(output);
        }
    }

    private static async Task MemoryAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "nb-clientstate-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(folder, "state.protected");
            var protector = new Protector();
            var lines = new List<string>();
            var first = new ServerClientState(path, protector, line => { lock (lines) lines.Add(line); });
            Check(PrivateReading.All.All(first.Reading.IsOn) && !first.LinkPreviews && !first.Present && !first.Busy, "no memory is the most restrictive answers");
            Check(!File.Exists(path), "nothing is saved before a client has stated anything");

            var connection = new object();
            first.Apply(connection, S(true, true, ["instagram"], true));
            await Within(first.SavedAsync());
            Check(File.Exists(path) && Directory.EnumerateFiles(folder).Count() == 1, "one file, nothing left beside it");
            var text = System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path));
            Check(!text.Contains("instagram", StringComparison.Ordinal) && !text.Contains("linkPreviews", StringComparison.Ordinal), "the memory is not in the clear");

            // A later run, headless, starts from it: the two preferences, and nobody looking.
            var second = new ServerClientState(path, protector);
            Check(second.Reading.IsOn(ReadService.Instagram) && PrivateReading.All.Count(second.Reading.IsOn) == 1 && second.LinkPreviews && !second.Present && !second.Busy && second.Clients == 0,
                "the saved preferences are the headless start");

            // Presence and busy are not saved, and a state that changes only them writes nothing.
            var written = Volatile.Read(ref protector.Protected);
            first.Apply(connection, S(false, false, ["instagram"], true));
            await Within(first.SavedAsync());
            Check(Volatile.Read(ref protector.Protected) == written, "presence was written to disk");
            // A preference that changes does.
            first.Apply(connection, S(false, false, [], true));
            await Within(first.SavedAsync());
            Check(Volatile.Read(ref protector.Protected) == written + 1);
            var third = new ServerClientState(path, protector);
            Check(!PrivateReading.All.Any(third.Reading.IsOn) && third.LinkPreviews, "the newest preferences are saved");
            // Going away does not write the "nobody" it falls back to.
            first.Disconnected(connection);
            await Within(first.SavedAsync());
            Check(Volatile.Read(ref protector.Protected) == written + 1 && !first.Present, "a connection ending wrote the preferences");

            // A memory that cannot be trusted is none: damaged, too large, protected by another key, or without the
            // private-reading choice.
            foreach (var bad in new Func<Task>[]
            {
                () => File.WriteAllBytesAsync(path, [1, 2, 3, 4]),
                () => File.WriteAllBytesAsync(path, new byte[5000]),
                async () => await File.WriteAllBytesAsync(path, await new Protector().ProtectAsync("{\"privateReading\":[],\"linkPreviews\":true}"u8.ToArray())),
                async () => await File.WriteAllBytesAsync(path, await protector.ProtectAsync("{\"linkPreviews\":true}"u8.ToArray())),
                async () => await File.WriteAllBytesAsync(path, await protector.ProtectAsync("not json"u8.ToArray())),
            })
            {
                await bad();
                var after = new ServerClientState(path, protector);
                Check(PrivateReading.All.All(after.Reading.IsOn) && !after.LinkPreviews, "an untrusted memory loosened the defaults");
            }

            // A disk that cannot be written does not stop the server from using what it was told.
            var failing = new Protector { Fail = true };
            var unwritable = new ServerClientState(Path.Combine(folder, "other.protected"), failing, line => { lock (lines) lines.Add(line); });
            unwritable.Apply(connection, S(false, false, [], true));
            await Within(unwritable.SavedAsync());
            Check(unwritable.LinkPreviews && !PrivateReading.All.Any(unwritable.Reading.IsOn) && !File.Exists(Path.Combine(folder, "other.protected")), "an unwritable memory changed the view");
            lock (lines) Check(lines.Contains("client state memory save failed") && lines.All(line => LogLine.IsMatch(line)));
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
        Console.WriteLine("PASS The preferences are saved protected when they change and read back by a headless start; presence is not saved; a damaged, oversized, foreign or incomplete memory is the most restrictive answers; an unwritable disk loses nothing in memory");
    }

    // ---- The routers' safety net reads the server's view ----

    // What a router does first: a read that did not come through the gate is refused for a service read privately.
    private sealed class Router(PrivateReading reading) : IReadStateWriter
    {
        public int Sent, Refused;
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            if (PrivateReadingGate.Refuses(reading, chatId, "read")) { Interlocked.Increment(ref Refused); return Task.CompletedTask; }
            Interlocked.Increment(ref Sent);
            return Task.CompletedTask;
        }
    }

    private static async Task SafetyNetAsync()
    {
        var lines = new List<string>();
        var state = new ServerClientState(log: line => { lock (lines) lines.Add(line); });
        var router = new Router(state.Reading);
        var host = new PrivateReadingServerReadState(router);
        const string Secret = "messenger:t-secret-chat";
        // Before the client has said anything the server reads nothing on a call that skipped the gate, nor on one the
        // gate let through on its own (an automatic read): only a read the person asked for by name goes. The defaults
        // are the server's own view, which no client's gate overrules.
        await host.MarkReadAsync(Secret, "m", false);
        await host.MarkReadAsync(Secret, "m", true);
        await host.MarkReadAsync(Secret, "m", true, true);
        Check(router.Refused == 2 && router.Sent == 1, "defaults: unadmitted and automatic refused, explicit sent");
        // The client says nothing is read privately: an unadmitted call goes (as it does in one process with the choice
        // off).
        state.Apply(new object(), S(true, false, [], true));
        await host.MarkReadAsync(Secret, "m", false);
        Check(router.Refused == 2 && router.Sent == 2, "private reading off: unadmitted sent");
        // A second client says it is on for Messenger: it is for the server, whatever the first said.
        state.Apply(new object(), S(false, false, ["messenger"], true));
        await host.MarkReadAsync(Secret, "m", false);
        await host.MarkReadAsync("instagram:t-other", "m", false);
        Check(router.Refused == 3 && router.Sent == 3, "the most restrictive of two clients");
        Check(state.Reading.RefusedCalls == 3);
        lock (lines)
        {
            Check(lines.Count(line => line == "host private-reading refused kind=read service=messenger path=ungated") == 3, "the refusals are logged by service");
            Check(lines.All(line => !line.Contains("secret", StringComparison.Ordinal)), "a conversation id reached the log");
        }
        Console.WriteLine("PASS The routers' safety net reads the host's view: unadmitted calls are refused by default and for a service any client reads privately, admitted calls are not, and the log names the service only");
    }

    // A client whose view of the shared private reading choice is behind (another device turned it on and this one has
    // not heard) has a gate that admits its automatic read marker. The server, which has the other device's state, must
    // not let it reach the service; a receipt asked for by name still goes, and a client from before `explicit` (it
    // sends only `admitted`) is automatic.
    private static async Task StaleClientAsync()
    {
        var state = new ServerClientState();
        var router = new Router(state.Reading);
        // A has turned private reading on for Messenger and told the server; B has not heard.
        var a = new object();
        state.Apply(a, S(true, false, ["messenger"], true));
        state.Apply(new object(), S(true, false, [], true));
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(ReadState: new PrivateReadingServerReadState(router), ClientState: state), "0.0.0-test");
        var proxy = new MessagingProxy(protocol.Client, new ServerStateCache());
        var staleView = new PrivateReading();
        var gate = new PrivateReadingGate(proxy, new NoTyping(), staleView);
        const string Chat = "messenger:t-chat";
        // Automatic reads, by the gate, in the conversation and merged-member forms: nothing reaches the provider.
        await Within(gate.MarkReadAsync(Chat, "m-1"));
        await Within(gate.MarkReadAsync(Chat, "m-2"));
        Check(staleView.WithheldReads == 0 && protocol.Served.Count(ProtocolMethods.ChatsMarkRead) == 2, "the stale client's gate did not admit the read; the sequence is not the one under test");
        Check(router.Sent == 0 && router.Refused == 2, $"an automatic read reached the provider: sent={router.Sent} refused={router.Refused}");
        // What the person asked for by name still goes.
        await Within(gate.Explicit.MarkReadAsync(Chat, "m-3"));
        Check(router.Sent == 1 && router.Refused == 2, $"an explicit receipt did not reach the provider: sent={router.Sent} refused={router.Refused}");
        // A client from before `explicit` says only admitted: automatic.
        await Within(protocol.Client.CallAsync<Params, Done>(ProtocolMethods.ChatsMarkRead, P(("chatId", Chat), ("messageId", "m-4"), ("admitted", true))));
        Check(router.Sent == 1 && router.Refused == 3, "a read that says only admitted was believed");
        // B hears of the choice: its own gate then withholds the read before it leaves the client.
        staleView.Set(ReadService.Messenger, true);
        await Within(gate.MarkReadAsync(Chat, "m-5"));
        Check(staleView.WithheldReads == 1 && router.Sent == 1 && protocol.Served.Count(ProtocolMethods.ChatsMarkRead) == 4, "the gate with the current choice sent a read");
        // Typing has no way to be asked for by name: a start the stale gate admitted is refused too, a stop goes.
        var typing = new TypingFakeHost(state.Reading);
        using var typingProtocol = LoopbackProtocol.Start(new ProtocolServices(Typing: new PrivateReadingServerTyping(typing), ClientState: state), "0.0.0-test");
        var typingGate = new PrivateReadingGate(new NoReads(), new TypingProxy(typingProtocol.Client, new ServerStateCache()), new PrivateReading());
        await Within(typingGate.SetTypingAsync(Chat, true));
        await Within(typingGate.SetTypingAsync(Chat, false));
        Check(typing.Starts == 0 && typing.Refused == 1 && typing.Stops == 1, $"typing: starts={typing.Starts} refused={typing.Refused} stops={typing.Stops}");
        Console.WriteLine("PASS A client whose view of the shared private reading choice is behind cannot send an automatic read or typing start the host's view refuses; a receipt asked for by name goes; a read that says only admitted is automatic");
    }

    private sealed class NoReads : IReadStateWriter
    {
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoTyping : ITypingService
    {
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    // What a typing router does first.
    private sealed class TypingFakeHost(PrivateReading reading) : ITypingService
    {
        public int Starts, Stops, Refused;
        public bool CanReceive => false;
        public bool CanSend => true;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default)
        {
            if (isTyping && PrivateReadingGate.Refuses(reading, chatId, "typing")) { Interlocked.Increment(ref Refused); return Task.CompletedTask; }
            if (isTyping) Interlocked.Increment(ref Starts); else Interlocked.Increment(ref Stops);
            return Task.CompletedTask;
        }
    }

    // ---- The client's end ----

    private static async Task ReporterAsync()
    {
        var sink = new Sink();
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(ClientState: sink), "0.0.0-test");
        var current = S(true, false, ["messenger", "instagram"], true);
        using var reporter = new ClientStateReporter(protocol.Client, () => current);
        // Before Start nothing is sent, however much changes.
        reporter.Changed();
        await Within(reporter.SettledAsync());
        Check(sink.Applied.Count == 0, "sent before it was started");
        reporter.Start();
        await Within(reporter.SettledAsync());
        Check(sink.Applied.Count == 1);
        // Idempotent: what the server holds is not sent again, nor the same services in another order.
        reporter.Changed();
        current = S(true, false, ["instagram", "messenger"], true);
        reporter.Changed();
        await Within(reporter.SettledAsync());
        Check(sink.Applied.Count == 1 && protocol.Served.Count(ProtocolMethods.ClientStateSet) == 1, "an unchanged state was sent again");
        current = S(false, true, ["instagram"], false);
        reporter.Changed();
        await Within(reporter.SettledAsync());
        Check(sink.Applied.Count == 2 && Json(sink.Applied[1].State) == Json(current));
        Check(ReferenceEquals(sink.Applied[0].Connection, sink.Applied[1].Connection), "one connection is one entry");

        // Latest wins: a burst ends with the newest, in no more calls than changes.
        for (var i = 0; i < 40; i++)
        {
            current = S(i % 2 == 0, i % 3 == 0, i % 5 == 0 ? ["messenger"] : [], i % 7 != 0);
            reporter.Changed();
        }
        await Within(reporter.SettledAsync());
        Check(Json(sink.Applied[^1].State) == Json(current) && sink.Applied.Count <= 42, "the newest state did not arrive last");
        Console.WriteLine("PASS The client sends nothing before it is started, sends the state once, never repeats what the host holds, and ends a burst of changes with the newest");
    }

    // A server that outlives its connections, as a separate process would.
    private sealed class Rig : IDisposable
    {
        public ServerClientState State { get; } = new();
        public volatile bool Down;
        private IFrameChannel? current;
        private int connections;

        public int Connections => Volatile.Read(ref connections);

        public Task<IFrameChannel> Connect(CancellationToken cancellationToken)
        {
            if (Down) return Task.FromException<IFrameChannel>(new IOException("Nothing is listening."));
            var (client, server) = LoopbackChannel.CreatePair();
            _ = new ProtocolDispatcher(server, new ProtocolServices(ClientState: State), "9.9.9").Start();
            Interlocked.Increment(ref connections);
            return Task.FromResult(current = client);
        }

        public void Sever() => current?.Close();

        public ProtocolClient NewClient() => new(Connect, "0.0.0-test")
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(5),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(40),
            CallRetryInterval = TimeSpan.Zero,
        };

        public void Dispose() { }
    }

    private static async Task ReconnectAsync()
    {
        var rig = new Rig();
        using var client = rig.NewClient();
        var current = S(true, false, ["messenger"], true);
        using var reporter = new ClientStateReporter(client, () => current) { RetryDelay = TimeSpan.FromMilliseconds(20), MaxRetryDelay = TimeSpan.FromMilliseconds(40) };
        reporter.Start();
        await Until(() => rig.State.Present && rig.State.Reading.IsOn(ReadService.Messenger), "the first state");

        // The connection ends under the client: the server drops that connection's word at once, and the client says it
        // again on the next one.
        rig.Sever();
        await Until(() => rig.Connections == 2 && rig.State.Present && rig.State.Clients == 1, "the state to be said again after a reconnect");
        Check(rig.State.Clients == 1 && rig.State.LinkPreviews && rig.State.Reading.IsOn(ReadService.Messenger));

        // A change made while the server cannot be reached is not lost: it is tried again until it lands.
        rig.Down = true;
        rig.Sever();
        await Until(() => rig.State.Clients == 0 && !rig.State.Present, "the host to lose the connection");
        current = S(true, true, [], false);
        reporter.Changed();
        await Task.Delay(100);
        Check(!rig.State.Busy, "a change reached a host that was down");
        rig.Down = false;
        await Until(() => rig.State.Busy && rig.State.Present && !rig.State.LinkPreviews && !rig.State.Reading.IsOn(ReadService.Messenger), "the change made while the host was down");
        Console.WriteLine("PASS After a lost connection the client states itself again on the new one, and a change made while the host is unreachable is tried again until it lands");

        // A reconnect cuts a backoff that is running: a pause of seconds is not waited out once the server is back.
        var slow = new Rig { Down = true };
        using var slowClient = slow.NewClient();
        using var slowReporter = new ClientStateReporter(slowClient, () => current) { RetryDelay = TimeSpan.FromSeconds(30), MaxRetryDelay = TimeSpan.FromSeconds(30) };
        slowReporter.Start();
        await Task.Delay(150);
        Check(!slow.State.Present && slow.Connections == 0);
        var clock = Stopwatch.StartNew();
        slow.Down = false;
        await Until(() => slow.State.Present, "the state to be sent when the host came back");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), "the reporter waited out its backoff after a reconnect: " + clock.Elapsed);
        Console.WriteLine("PASS A reconnect ends the client state's backoff and the state is sent at once");
    }

    // A request is served on its own task, so it can reach the sink after the read loop has ended the connection. The
    // sink must not hear of a connection that is gone after it was told so, or it would count it for good.
    private static async Task LateRequestAsync()
    {
        var sink = new Sink();
        var (_, server) = LoopbackChannel.CreatePair();
        var dispatcher = new ProtocolDispatcher(server, new ProtocolServices(ClientState: sink), "9.9.9");
        var request = RequestFrame.Create("r1", ProtocolMethods.ClientStateSet, S(true, false, [], true));
        await dispatcher.SetClientState(request);
        dispatcher.EndClientState();
        Check(sink.Applied.Count == 1 && sink.Gone == 1);
        await dispatcher.SetClientState(request);
        Check(sink.Applied.Count == 1, "a connection that had ended was applied again");
        // With the real combination: nothing is left counting.
        var state = new ServerClientState();
        var (_, otherServer) = LoopbackChannel.CreatePair();
        var other = new ProtocolDispatcher(otherServer, new ProtocolServices(ClientState: state), "9.9.9");
        other.EndClientState();
        await other.SetClientState(request);
        Check(state.Clients == 0 && !state.Present, "an ended connection counted in the host's view");
        Console.WriteLine("PASS A client.state request that reaches the host after its connection ended changes nothing");
    }

    // ---- Instagram's pace ----

    private static async Task InstagramPaceAsync()
    {
        // The poll subscribes to IAppPresence, takes its answer at once, and hands every change to its schedule
        // (InstagramBackend.PollAsync). This does the same over a presence and writes down every decision the schedule
        // makes: whether it woke the wait, the pace it is now at, and the interval it asks for.
        List<string> Follow(IAppPresence presence, out Action stop)
        {
            var schedule = new InstagramPollSchedule();
            var trace = new List<string>();
            void Handle(bool present)
            {
                var was = schedule.Present;
                var woke = schedule.SetPresent(present);
                lock (trace) trace.Add($"{present}|woke={woke}|pace={(schedule.Present ? "present" : "away")}|every={schedule.Interval(0).TotalSeconds}|failing={schedule.Interval(4).TotalSeconds}|logged={was != present}");
            }
            presence.Changed += Handle;
            Handle(presence.Present);
            stop = () => presence.Changed -= Handle;
            return trace;
        }

        object main = new(), popout = new();
        var steps = new Action<AppPresence>[]
        {
            p => p.Window(main, false), p => p.Window(popout, true), p => p.Window(main, true), p => p.Window(popout, false), p => p.SessionLocked(true),
            p => p.Window(popout, true), p => p.SessionLocked(false), p => p.SessionLocked(false), p => p.Window(main, false), p => p.Window(popout, false),
            p => p.Window(main, true), p => p.Forget(main), p => p.Forget(popout), p => p.SessionLocked(true), p => p.SessionLocked(false),
        };

        // In one process: the poll follows the window's own presence.
        var local = new AppPresence();
        var inProcess = Follow(local, out var stopLocal);
        foreach (var step in steps) step(local);
        stopLocal();

        // Through the server: the same window states its presence, and the poll follows what the server was told.
        var remote = new AppPresence();
        var rig = new Rig();
        using var client = rig.NewClient();
        using var reporter = new ClientStateReporter(client, () => ClientStateReport.Of(remote.Present, false, new PrivateReading(), false));
        remote.Changed += _ => reporter.Changed();
        reporter.Start();
        await Until(() => rig.State.Clients == 1, "the first state");
        var viaHost = Follow(rig.State, out var stopRemote);
        foreach (var step in steps)
        {
            step(remote);
            await Within(reporter.SettledAsync());
        }
        stopRemote();

        Check(inProcess.SequenceEqual(viaHost), "the poll decided differently through the host:\n" + string.Join("\n", inProcess) + "\n--\n" + string.Join("\n", viaHost));
        Check(inProcess.Count(line => line.Contains("woke=True", StringComparison.Ordinal)) >= 3 && inProcess.Count(line => line.Contains("pace=away", StringComparison.Ordinal)) >= 4 && inProcess.Count > 6,
            "the sequence did not exercise the pace: " + string.Join(" / ", inProcess));
        Console.WriteLine($"PASS Instagram's poll makes the same {inProcess.Count} decisions (wake, pace, interval, log line) for the same presence sequence in one process and through the host");
    }

    // ---- The window's busy flag ----

    private static void Busy()
    {
        var busy = new AppBusy();
        var seen = new List<bool>();
        busy.Changed += seen.Add;
        Check(!busy.Busy);
        busy.Set(false);
        busy.Set(true);
        busy.Set(true);
        Check(busy.Busy && seen.SequenceEqual([true]));
        busy.Set(false);
        Check(!busy.Busy && seen.SequenceEqual([true, false]));

        // The report words the choice as the saved preference does, in the order Settings lists the services.
        var reading = new PrivateReading([ReadService.Instagram, ReadService.GoogleMessages]);
        var report = ClientStateReport.Of(true, false, reading, true);
        Check(report.PrivateReading.SequenceEqual(["google-messages", "instagram"]) && report.Presence && !report.Busy && report.LinkPreviews);
        Check(report.PrivateReading.All(word => PrivateReading.Parse(word) is not null));
        Console.WriteLine("PASS The busy flag announces only a change, and the report words private reading as the saved preference does");
    }

    // ---- What may be logged, and who reads what ----

    private static void Guards()
    {
        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));

        // Nothing here names a conversation, a person or a credential, and the reporter and the server write only fixed
        // words and flags.
        foreach (var path in new[] { "src/MessageLink.Server/ServerClientState.cs", "src/MessageLink.Protocol/ClientStateReporter.cs", "src/MessageLink.Protocol/ProtocolDispatcher.ClientState.cs",
            "src/MessageLink.Protocol/ProtocolMethods.ClientState.cs", "src/MessageLink.Server/ClientStateReport.cs" })
            Check(!Regex.IsMatch(Read(path), "ChatId|chatId|Cookie|AccessToken|MessageId"), path + " reaches for something that names a person or a credential");
        Check(Regex.Matches(Read("src/MessageLink.Protocol/ClientStateReporter.cs"), "log\\?\\.Invoke\\(").Count == 1 && Read("src/MessageLink.Protocol/ClientStateReporter.cs").Contains("log?.Invoke(\"client state not sent\")", StringComparison.Ordinal));
        Check(!Read("src/MessageLink.Protocol/ProtocolDispatcher.ClientState.cs").Contains("log?.Invoke", StringComparison.Ordinal), "the dispatcher's route logs");

        // The server serves it, and a dispatcher tells the sink when its connection ends.
        Check(Read("src/MessageLink.Server/ProtocolServer.cs").Contains("ClientState: options.ClientState", StringComparison.Ordinal)
            && Read("src/MessageLink.Protocol/ProtocolDispatcher.cs").Contains("EndClientState();", StringComparison.Ordinal)
            && Read("src/MessageLink.Protocol/ProtocolDispatcher.ClientState.cs").Contains("services.ClientState?.Disconnected(this)", StringComparison.Ordinal)
            && AppSource.Seams(root).Contains("new ClientStateWiring(client, reading)", StringComparison.Ordinal), "the host does not serve client.state");

        // The client states the four from where they live.
        var wiring = Read("src/MessageLink.App/Services/ClientStateWiring.cs");
        Check(wiring.Contains("AppPresence.Shared.Present", StringComparison.Ordinal) && wiring.Contains("AppBusy.Shared.Busy", StringComparison.Ordinal) && wiring.Contains("AppPreferences.LoadLinkPreviews", StringComparison.Ordinal)
            && wiring.Contains("AppPresence.Shared.Changed += presence", StringComparison.Ordinal) && wiring.Contains("AppBusy.Shared.Changed += busy", StringComparison.Ordinal)
            && wiring.Contains("reading.Changed += privateReading", StringComparison.Ordinal) && wiring.Contains("AppPreferences.Changed += preferences", StringComparison.Ordinal)
            && wiring.Contains("AppPresence.Shared.Changed -= presence", StringComparison.Ordinal) && wiring.Contains("AppPreferences.Changed -= preferences", StringComparison.Ordinal), "the client does not follow all four");
        // And whether someone is at the PC to see a banner (client.state's active, which quiets a phone's push): looked
        // at on a timer, part of what is compared.
        Check(wiring.Contains("ClientStateReport.Of(AppPresence.Shared.Present, AppBusy.Shared.Busy, reading, AppPreferences.LoadLinkPreviews, active)", StringComparison.Ordinal)
            && wiring.Contains("UserPresence.BannersHere()", StringComparison.Ordinal) && wiring.Contains("activity.Dispose();", StringComparison.Ordinal)
            && Read("src/MessageLink.App/App.xaml.cs").Contains("UserPresence.Banners = () => notificationPreferences.Enabled", StringComparison.Ordinal), "the PC does not state whether someone is at it");
        Check(ClientStateReporter.Key(new(true, false, [], true, true)) != ClientStateReporter.Key(new(true, false, [], true, null))
            && ClientStateReporter.Key(new(true, false, [], true, false)) != ClientStateReporter.Key(new(true, false, [], true, null)), "a change of active alone is not sent");
        Check(Read("src/MessageLink.App/MainWindow.Leaving.cs").Contains("var busy = AppBusy.Shared.Set;", StringComparison.Ordinal) && Read("src/MessageLink.App/MainWindow.Leaving.cs").Contains("gate.Changed += busy;", StringComparison.Ordinal), "the dialog lease does not reach AppBusy");

        // On the servers the server's code reads the server's view: the routers are built with the server's private
        // reading, Instagram's poll gets the server's presence and the keeper its busy, and the server serves
        // client.state (asked of the composed servers, ServerCompositionChecks). The app runs none of them: the window
        // states its own setting for the cards it asks for.
        var app = Read("src/MessageLink.App/App.xaml.cs") + Read("src/MessageLink.App/App.Protocol.cs");
        Check(!app.Contains("IAppPresence", StringComparison.Ordinal) && !app.Contains("ServerClientState", StringComparison.Ordinal), "the app composes a host's consumers");
        var cards = Read("src/MessageLink.App/App.IncomingPhotos.cs");
        Check(cards.Contains("cards.RequestAsync(chat, id, AppPreferences.LoadLinkPreviews,", StringComparison.Ordinal), "the cards the window asks for do not carry its link-preview setting");
        var keeper = Read("src/MessageLink.Backends/Services/GoogleMessages/GoogleSignInKeeper.cs");
        Check(keeper.Contains("clientBusy?.Busy ?? host.UserBusy", StringComparison.Ordinal) && Regex.Matches(keeper, "host\\.UserBusy").Count == 1, "the keeper reads a dialog flag other than through its one property");

        // The backends reach the window's objects for none of the four.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src/MessageLink.Backends"), "*.cs", SearchOption.AllDirectories).Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
            Check(!Regex.IsMatch(File.ReadAllText(file), "AppPresence\\.Shared|AppBusy|AppPreferences\\.(Load|Private)"), file + " reads the window's own flags");
        Console.WriteLine("PASS The host serves client.state, the client states all four from where they live, and on the server the routers, Instagram's poll and the sign-in keeper read the host's view");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolClientStateChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
