using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;
using Frames = MessageLink.Protocol.Frames;

// Mark read and typing on the wire with private reading's explicit admission, typing in, link previews, a history
// window and its refresh, and that no window names a backend. The host's ports are stand-ins that make the same refusal
// the routers make; nothing here touches a provider, a store or an account, and no read marker or typing is ever sent
// anywhere.
internal static class ProtocolReadingChecks
{
    public static async Task RunAsync()
    {
        Catalogue();
        await MarkReadParityAsync();
        await AdmissionDoesNotCrossAsync();
        await ClaimedAdmissionAsync();
        await TypingOutAsync();
        await NoteActivityAsync();
        await RestartHelperAsync();
        await DoorAsync();
        await ProxyFlagsAsync();
        await TypingInAsync();
        await TypingFloodAsync();
        await TypingLifecycleAsync();
        await TypingConnectionsAsync();
        await TypingSourceRestartsAsync();
        await TypingFramesAsync();
        SlotRules();
        await LinkPreviewsAsync();
        await WindowAsync();
        await RefreshAsync();
        await RefreshLimitsAsync();
        LogLines();
        Exit();
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static async Task Until(Func<bool> condition, string what = "a condition the test waits for")
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException(what + " never held");
            await Task.Delay(5);
        }
    }

    // ---- What this suite owns ----

    private static readonly string[] Methods =
        [ProtocolMethods.ChatsMarkRead, ProtocolMethods.TypingSet, ProtocolMethods.TypingNoteActivity, ProtocolMethods.MessagesLoadLinkPreviews, ProtocolMethods.HistoryWindow, ProtocolMethods.HistoryWindowRefresh, ProtocolMethods.ServerRestartHelper];

    /// <summary>Whether a catalogue method is one of these: the other protocol suites leave it to this one.</summary>
    public static bool Owns(string method) => Methods.Contains(method);

    // Params written by hand, member by member, as a peer in another language would: an anonymous object does not do,
    // since the wire writes only members that can be read back (ProtocolJson drops get-only ones).
    private sealed class Params : Dictionary<string, object?>;

    private static Params P(params (string Key, object? Value)[] members)
    {
        var parameters = new Params();
        foreach (var (key, value) in members) parameters[key] = value;
        return parameters;
    }

    // ---- Stand-ins ----

    // What TypingRouter does first (a start for a private-reading conversation that did not come through the gate is
    // refused), and a source of others' typing that the test drives.
    private sealed class TypingFake : ITypingService
    {
        public PrivateReading? Reading;
        public readonly ConcurrentQueue<string> Sent = new();
        private int refused, watchStarts, watching;
        private readonly Channel<TypingUpdate> updates = Channel.CreateUnbounded<TypingUpdate>();
        // The source ends after this many updates, to see the server watch it again (0 never ends).
        public int EndAfter;

        public int Refused => Volatile.Read(ref refused);
        public int WatchStarts => Volatile.Read(ref watchStarts);
        public int Watching => Volatile.Read(ref watching);
        public bool CanReceive => true;
        public bool CanSend => true;

        public void Emit(TypingUpdate update) => updates.Writer.TryWrite(update);

        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref watchStarts);
            Interlocked.Increment(ref watching);
            try
            {
                var given = 0;
                await foreach (var update in updates.Reader.ReadAllAsync(cancellationToken))
                {
                    yield return update;
                    if (EndAfter > 0 && ++given >= EndAfter) yield break;
                }
            }
            finally { Interlocked.Decrement(ref watching); }
        }

        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default)
        {
            if (isTyping && PrivateReadingGate.Refuses(Reading, chatId, "typing")) { Interlocked.Increment(ref refused); return Task.CompletedTask; }
            Sent.Enqueue($"{chatId}|{isTyping}");
            return Task.CompletedTask;
        }
    }

    private sealed class NoTyping : ITypingService
    {
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoReads : IReadStateWriter
    {
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    // A writer that can only be asked plainly, over the proxy: the gate sets its AsyncLocal for it and nothing more.
    private sealed class PlainReads(IReadStateWriter inner) : IReadStateWriter
    {
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => inner.CanMarkReadAsync(chatId, cancellationToken);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => inner.MarkReadAsync(chatId, messageId, cancellationToken);
    }

    private sealed class PlainTyping(ITypingService inner) : ITypingService
    {
        public bool CanReceive => inner.CanReceive;
        public bool CanSend => inner.CanSend;
        public IAsyncEnumerable<TypingUpdate> WatchAsync(CancellationToken cancellationToken = default) => inner.WatchAsync(cancellationToken);
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => inner.SetTypingAsync(chatId, isTyping, cancellationToken);
    }

    private static TypingUpdate Typists(string chatId, string name, int seconds = 5) =>
        new(chatId, [new TypingParticipant("u-" + name, name, DateTimeOffset.UtcNow.AddSeconds(seconds))]);

    // ---- The catalogue ----

    private static void Catalogue()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Count == Methods.Length && Methods.Distinct().Count() == Methods.Length, "every reading method is in the catalogue once");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        // Not journaled: a read marker is a watermark and typing expires, so a repeat changes nothing and an
        // interrupted call is an ordinary failure.
        Check(entries.All(entry => !entry.Mutation && (entry.Params is null || !entry.Params.IsAssignableTo(typeof(MutationParams)))), "none of them carries a clientOpId");
        Check(entries.Single(entry => entry.Name == ProtocolMethods.ChatsMarkRead).Member == "IReadStateWriter.MarkReadAsync"
            && entries.Single(entry => entry.Name == ProtocolMethods.TypingSet).Member == "ITypingService.SetTypingAsync", "mark read and typing are named for their ports' members");
        // The admission is the client's say-so and it is false unless said: a request that leaves it out is not
        // admitted.
        Check(JsonSerializer.Deserialize<MarkReadParams>("{\"chatId\":\"c\",\"messageId\":\"m\"}", ProtocolJson.Options)!.Admitted == false
            && JsonSerializer.Deserialize<TypingSetParams>("{\"chatId\":\"c\",\"isTyping\":true}", ProtocolJson.Options)!.Admitted == false);
        Check(Json(new MarkReadParams("c", "m", true, true)) == "{\"chatId\":\"c\",\"messageId\":\"m\",\"admitted\":true,\"explicit\":true}", Json(new MarkReadParams("c", "m", true, true)));
        Check(JsonSerializer.Deserialize<MarkReadParams>("{\"chatId\":\"c\",\"messageId\":\"m\",\"admitted\":true}", ProtocolJson.Options)!.Explicit == false, "a request from before explicit is automatic");
        // Typing in is a kind of the event feed, not a method, and a client that does not ask gets none.
        Check(EventKinds.Typing == "typing" && JsonSerializer.Deserialize<EventsSubscribeParams>("{\"since\":3,\"epoch\":\"e\"}", ProtocolJson.Options)!.Typing == false);
        Console.WriteLine($"PASS The {Methods.Length} reading methods are in the catalogue and the dispatcher's routes, none of them journaled, and a request that leaves out its admission is not admitted");
    }

    // ---- Mark read: the same refusals over the wire as in one process ----

    private enum Caller { Plain, Gate, Explicit }

    private sealed record Outcome(int Sent, int Refused, long Withheld, long Explicit, long RefusedCalls);

    private static async Task<Outcome> InProcessAsync(Caller caller, string chat, bool on)
    {
        var fake = new Fake { Reading = new PrivateReading() };
        fake.Reading.Set(ReadService.Messenger, on);
        var gate = new PrivateReadingGate(fake, new NoTyping(), fake.Reading);
        await Within(caller switch
        {
            Caller.Plain => fake.MarkReadAsync(chat, "m-1"),
            Caller.Gate => gate.MarkReadAsync(chat, "m-1"),
            _ => gate.Explicit.MarkReadAsync(chat, "m-1"),
        });
        return new(fake.CallsOf(ProtocolMethods.ChatsMarkRead), fake.Refused, fake.Reading.WithheldReads, fake.Reading.ExplicitReads, fake.Reading.RefusedCalls);
    }

    private static async Task<Outcome> OverTheWireAsync(Caller caller, string chat, bool on)
    {
        using var wired = new Wired();
        wired.Fake.Reading = new PrivateReading();
        wired.Fake.Reading.Set(ReadService.Messenger, on);
        var gate = new PrivateReadingGate(wired.Messaging, new NoTyping(), wired.Fake.Reading);
        await Within(caller switch
        {
            Caller.Plain => wired.Messaging.MarkReadAsync(chat, "m-1"),
            Caller.Gate => gate.MarkReadAsync(chat, "m-1"),
            _ => gate.Explicit.MarkReadAsync(chat, "m-1"),
        });
        var crossed = wired.Protocol.Served.Count(ProtocolMethods.ChatsMarkRead);
        var reading = wired.Fake.Reading;
        // What the gate held back never left the client.
        Check(crossed == (reading.WithheldReads == 0 ? 1 : 0), $"{caller} {chat} on={on}: {crossed} crossed");
        return new(wired.Fake.CallsOf(ProtocolMethods.ChatsMarkRead), wired.Fake.Refused, reading.WithheldReads, reading.ExplicitReads, reading.RefusedCalls);
    }

    private static async Task MarkReadParityAsync()
    {
        var cases = 0;
        foreach (var chat in new[] { "messenger:1", "instagram:1" })
            foreach (var on in new[] { false, true })
                foreach (var caller in Enum.GetValues<Caller>())
                {
                    var inProcess = await InProcessAsync(caller, chat, on);
                    var overWire = await OverTheWireAsync(caller, chat, on);
                    Check(inProcess == overWire, $"{caller} {chat} on={on}: in one process {inProcess}, over the wire {overWire}");
                    // And both are what private reading says (only Messenger is on).
                    var private_ = on && chat.StartsWith("messenger:", StringComparison.Ordinal);
                    var expected = !private_ ? new Outcome(1, 0, 0, 0, 0)
                        : caller switch { Caller.Plain => new Outcome(0, 1, 0, 0, 1), Caller.Gate => new Outcome(0, 0, 1, 0, 0), _ => new Outcome(1, 0, 0, 1, 0) };
                    Check(overWire == expected, $"{caller} {chat} on={on}: {overWire}");
                    cases++;
                }
        Console.WriteLine($"PASS Mark read behaves the same over the wire as in one process in all {cases} cases: unadmitted is refused for a conversation read privately, the gate holds it back, what the user asked for by name goes through, and other services are untouched");
    }

    private static async Task AdmissionDoesNotCrossAsync()
    {
        // The gate sets its AsyncLocal around a writer that can only be asked plainly, as it did before the explicit
        // flag existed: that alone does not admit anything on the server, which is why the flag is on the wire.
        using var wired = new Wired();
        var reading = wired.Fake.Reading = new PrivateReading();
        reading.Set(ReadService.Messenger, true);
        var gate = new PrivateReadingGate(new PlainReads(wired.Messaging), new NoTyping(), reading);
        await Within(gate.Explicit.MarkReadAsync("messenger:1", "m-1"));
        Check(wired.Fake.Refused == 1 && wired.Fake.CallsOf(ProtocolMethods.ChatsMarkRead) == 0 && reading.RefusedCalls == 1, "the gate's AsyncLocal admitted a read on the host");
        // The client's own admission is not the server's: a call made inside an admitted scope reaches the server
        // unadmitted unless the flags say so.
        await Within(wired.Messaging.MarkReadAsync("messenger:1", "m-2", true));
        Check(wired.Fake.CallsOf(ProtocolMethods.ChatsMarkRead) == 0 && wired.Fake.Refused == 2, "an automatic read was admitted by the host on the client's say-so");
        await Within(wired.Messaging.MarkReadAsync("messenger:1", "m-3", true, true));
        Check(wired.Fake.CallsOf(ProtocolMethods.ChatsMarkRead) == 1 && wired.Fake.Refused == 2, "an explicit read was refused");
        Console.WriteLine("PASS The gate's AsyncLocal does not cross the dispatcher: a read that is admitted only by it is refused on the host, and the explicit flag is what admits");
    }

    private static async Task ClaimedAdmissionAsync()
    {
        // The trust boundary: the server believes the client that a read was asked for by name (admitted and explicit),
        // and fails closed otherwise: admitted alone (the client's gate let it through by its own view of the choice,
        // which can be behind) is an automatic read, and so is a request from before `explicit` existed.
        using var wired = new Wired();
        var reading = wired.Fake.Reading = new PrivateReading();
        reading.Set(ReadService.Messenger, true);
        var client = wired.Protocol.Client;
        await Within(client.CallAsync<MarkReadParams, Done>(ProtocolMethods.ChatsMarkRead, new("messenger:1", "m-1", true, true)));
        Check(wired.Fake.CallsOf(ProtocolMethods.ChatsMarkRead) == 1 && wired.Fake.Refused == 0, "a client that says admitted and explicit is believed (documented trust boundary, the server authenticates its connections)");
        await Within(client.CallAsync<MarkReadParams, Done>(ProtocolMethods.ChatsMarkRead, new("messenger:1", "m-1b", true)));
        await Within(client.CallAsync<Params, Done>(ProtocolMethods.ChatsMarkRead, P(("chatId", "messenger:1"), ("messageId", "m-1c"), ("admitted", true))));
        Check(wired.Fake.CallsOf(ProtocolMethods.ChatsMarkRead) == 1 && wired.Fake.Refused == 2, "a read that says only admitted (an older client's) was believed");
        await Within(client.CallAsync<MarkReadParams, Done>(ProtocolMethods.ChatsMarkRead, new("messenger:1", "m-1d", false, true)));
        Check(wired.Fake.CallsOf(ProtocolMethods.ChatsMarkRead) == 1 && wired.Fake.Refused == 3, "explicit without admitted was believed");
        await Within(client.CallAsync<MarkReadParams, Done>(ProtocolMethods.ChatsMarkRead, new("messenger:1", "m-2", false)));
        await Within(client.CallAsync<Params, Done>(ProtocolMethods.ChatsMarkRead, P(("chatId", "messenger:1"), ("messageId", "m-3"))));
        Check(wired.Fake.CallsOf(ProtocolMethods.ChatsMarkRead) == 1 && wired.Fake.Refused == 5, "a request that says false, or nothing, is not admitted");
        var wrongType = await Catch(() => client.CallAsync<Params, Done>(ProtocolMethods.ChatsMarkRead, P(("chatId", "messenger:1"), ("messageId", "m-4"), ("admitted", "yes"))));
        Check(wrongType is BackendException { Failure: BackendFailure.InvalidResponse } && wired.Fake.CallsOf(ProtocolMethods.ChatsMarkRead) == 1 && wired.Fake.Refused == 5, "an admission of the wrong type is refused at the door");
        var wrongExplicit = await Catch(() => client.CallAsync<Params, Done>(ProtocolMethods.ChatsMarkRead, P(("chatId", "messenger:1"), ("messageId", "m-4b"), ("admitted", true), ("explicit", "yes"))));
        Check(wrongExplicit is BackendException { Failure: BackendFailure.InvalidResponse } && wired.Fake.CallsOf(ProtocolMethods.ChatsMarkRead) == 1 && wired.Fake.Refused == 5, "an explicit flag of the wrong type is refused at the door");

        // A host whose port cannot take the admission calls it plainly: the claim has no effect, and a private-reading
        // conversation is refused.
        var bare = new Fake { Reading = reading };
        using var plainHost = LoopbackProtocol.Start(new ProtocolServices(ReadState: bare), "0.0.0-test");
        await Within(plainHost.Client.CallAsync<MarkReadParams, Done>(ProtocolMethods.ChatsMarkRead, new("messenger:1", "m-5", true)));
        Check(bare.Refused == 1 && bare.CallsOf(ProtocolMethods.ChatsMarkRead) == 0, "a host that cannot apply the admission let a private-reading read through");
        // A host with no read-state port at all.
        using var empty = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test");
        Check(await Catch(() => empty.Client.CallAsync<MarkReadParams, Done>(ProtocolMethods.ChatsMarkRead, new("c", "m", true))) is NotSupportedException);
        Console.WriteLine("PASS A client's admitted flag is believed by the host (the trust boundary, for the server's authentication); a missing, false or malformed one, and a host that cannot apply it, fail closed");
    }

    // ---- Typing out ----

    private sealed record TypingOutcome(string Sent, int Refused, long Withheld, long RefusedCalls);

    private static async Task<TypingOutcome> TypingInProcessAsync(Caller caller, string chat, bool starting, bool on)
    {
        var host = new TypingFake { Reading = new PrivateReading() };
        host.Reading.Set(ReadService.Messenger, on);
        var gate = new PrivateReadingGate(new NoReads(), host, host.Reading);
        await Within(caller == Caller.Plain ? host.SetTypingAsync(chat, starting) : gate.SetTypingAsync(chat, starting));
        return new(string.Join(",", host.Sent), host.Refused, host.Reading.WithheldTypingCount, host.Reading.RefusedCalls);
    }

    private static async Task<TypingOutcome> TypingOverTheWireAsync(Caller caller, string chat, bool starting, bool on)
    {
        var host = new TypingFake { Reading = new PrivateReading() };
        host.Reading.Set(ReadService.Messenger, on);
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(Typing: new PrivateReadingServerTyping(host)), "0.0.0-test");
        var proxy = new TypingProxy(protocol.Client, new ServerStateCache());
        var gate = new PrivateReadingGate(new NoReads(), proxy, host.Reading);
        await Within(caller == Caller.Plain ? proxy.SetTypingAsync(chat, starting) : gate.SetTypingAsync(chat, starting));
        var crossed = protocol.Served.Count(ProtocolMethods.TypingSet);
        Check(crossed == (host.Reading.WithheldTypingCount == 0 ? 1 : 0), $"typing {caller} {chat} on={on}: {crossed} crossed");
        return new(string.Join(",", host.Sent), host.Refused, host.Reading.WithheldTypingCount, host.Reading.RefusedCalls);
    }

    private static async Task TypingOutAsync()
    {
        var cases = 0;
        foreach (var chat in new[] { "messenger:1", "instagram:1" })
            foreach (var on in new[] { false, true })
                foreach (var starting in new[] { true, false })
                    foreach (var caller in new[] { Caller.Plain, Caller.Gate })
                    {
                        var inProcess = await TypingInProcessAsync(caller, chat, starting, on);
                        var overWire = await TypingOverTheWireAsync(caller, chat, starting, on);
                        Check(inProcess == overWire, $"typing {caller} {chat} start={starting} on={on}: in one process {inProcess}, over the wire {overWire}");
                        var private_ = on && chat.StartsWith("messenger:", StringComparison.Ordinal);
                        // A stop is never refused or held back: it only ends a start that was sent.
                        var expected = !private_ || !starting ? new TypingOutcome($"{chat}|{starting}", 0, 0, 0)
                            : caller == Caller.Plain ? new TypingOutcome("", 1, 0, 1) : new TypingOutcome("", 0, 1, 0);
                        Check(overWire == expected, $"typing {caller} {chat} start={starting} on={on}: {overWire}");
                        cases++;
                    }
        // The same trust boundary as for reads.
        var hostile = new TypingFake { Reading = new PrivateReading() };
        hostile.Reading.Set(ReadService.Messenger, true);
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(Typing: new PrivateReadingServerTyping(hostile)), "0.0.0-test");
        await Within(protocol.Client.CallAsync<TypingSetParams, Done>(ProtocolMethods.TypingSet, new("messenger:1", true, true)));
        await Within(protocol.Client.CallAsync<Params, Done>(ProtocolMethods.TypingSet, P(("chatId", "messenger:1"), ("isTyping", true))));
        Check(hostile.Sent.Count == 0 && hostile.Refused == 2, "a typing start was admitted on the client's say-so; it cannot be asked for by name, so the host's view decides it");
        await Within(protocol.Client.CallAsync<TypingSetParams, Done>(ProtocolMethods.TypingSet, new("messenger:1", false, true)));
        Check(hostile.Sent.ToArray().SequenceEqual(["messenger:1|False"]) && hostile.Refused == 2, "a typing stop went");
        // A gate over the proxy still sets its AsyncLocal for a plain-only writer, and that does not admit.
        var plain = new TypingFake { Reading = new PrivateReading() };
        plain.Reading.Set(ReadService.Messenger, true);
        using var plainProtocol = LoopbackProtocol.Start(new ProtocolServices(Typing: new PrivateReadingServerTyping(plain)), "0.0.0-test");
        var onlyPlain = new PlainTyping(new TypingProxy(plainProtocol.Client, new ServerStateCache()));
        var gateOverPlain = new PrivateReadingGate(new NoReads(), onlyPlain, plain.Reading);
        await Within(gateOverPlain.SetTypingAsync("messenger:1", false));
        await Within(onlyPlain.SetTypingAsync("messenger:1", true));
        Check(plain.Sent.ToArray().SequenceEqual(["messenger:1|False"]) && plain.Refused == 1, "a plain start for a conversation read privately was not refused, or a stop was");
        Console.WriteLine($"PASS Typing out behaves the same over the wire as in one process in all {cases} cases: a start for a conversation read privately is refused unadmitted and held back by the gate, a stop always goes, and the flag is the client's claim");
    }

    // ---- Composer activity ----

    private sealed class ActivityFake : IComposerActivitySink
    {
        public readonly ConcurrentQueue<string> Noted = new();
        public void NoteComposerActivity(string? chatId) => Noted.Enqueue(chatId ?? "<null>");
    }

    // Time moves only when the test says so.
    private sealed class ActivityClock : TimeProvider
    {
        private long ticks;
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private static async Task NoteActivityAsync()
    {
        // The same notes reach the sink in one process and over the wire (spaced a throttle interval apart, so none is
        // dropped), and the typing service is never asked: an edit sends no typing and needs no admission.
        string[] chats = ["messenger:1", "instagram:1", "google-direct:1", "gvoice:1", ""];
        var direct = new ActivityFake();
        foreach (var chat in chats) direct.NoteComposerActivity(chat);
        var host = new ActivityFake();
        var typing = new TypingFake { Reading = new PrivateReading() };
        typing.Reading.Set(ReadService.Messenger, true);
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(Typing: new PrivateReadingServerTyping(typing), ComposerActivity: host), "0.0.0-test");
        var clock = new ActivityClock();
        var proxy = new ComposerActivityProxy(protocol.Client, clock);
        foreach (var chat in chats) proxy.NoteComposerActivity(chat);
        await Until(() => protocol.Served.Count(ProtocolMethods.TypingNoteActivity) == chats.Length - 1, "the notes to cross");
        Check(host.Noted.Order().SequenceEqual(direct.Noted.Where(chat => chat.Length > 0).Order()), "an edit reached the sink differently over the wire: " + string.Join(",", host.Noted));
        Check(typing.Sent.IsEmpty && typing.Refused == 0 && typing.Reading.WithheldTypingCount == 0, "noting an edit asked the typing service");
        // No port, no support; a missing chat is an invalid request, not a note.
        using var without = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test");
        var refused = await Within(Task.Run(async () =>
        {
            try { await without.Client.CallAsync<ChatIdParams, Done>(ProtocolMethods.TypingNoteActivity, new("messenger:1")); return "answered"; }
            catch (Exception ex) { return ex.GetType().Name; }
        }));
        Check(refused != "answered", "a host with no composer port answered a note");
        var missing = await Within(Task.Run(async () =>
        {
            try { await protocol.Client.CallAsync<Params, Done>(ProtocolMethods.TypingNoteActivity, P()); return "answered"; }
            catch (Exception ex) { return ex.GetType().Name; }
        }));
        Check(missing != "answered" && host.Noted.Count == chats.Length - 1, "a note with no chat reached the sink");

        // The throttle: the first edit goes at once, a second within the interval does not, and each conversation has
        // its own.
        var throttled = new ActivityFake();
        using var counted = LoopbackProtocol.Start(new ProtocolServices(ComposerActivity: throttled), "0.0.0-test");
        var time = new ActivityClock();
        var port = new ComposerActivityProxy(counted.Client, time);
        async Task Settled(int calls) => await Until(() => counted.Served.Count(ProtocolMethods.TypingNoteActivity) == calls, $"{calls} notes to cross");
        port.NoteComposerActivity("messenger:1");
        await Settled(1);
        for (var i = 0; i < 20; i++) { time.Advance(TimeSpan.FromMilliseconds(40)); port.NoteComposerActivity("messenger:1"); }
        port.NoteComposerActivity("messenger:2");
        await Settled(2);
        Check(throttled.Noted.Count == 2, $"{throttled.Noted.Count} notes crossed in 800 ms for one conversation and one more");
        time.Advance(TimeSpan.FromMilliseconds(190));
        port.NoteComposerActivity("messenger:1");
        await Task.Delay(50);
        Check(throttled.Noted.Count == 2, "an edit went 990 ms after the last one sent");
        time.Advance(TimeSpan.FromMilliseconds(10));
        port.NoteComposerActivity("messenger:1");
        await Settled(3);
        Check(throttled.Noted.Count == 3, "an edit a second after the last one sent did not go");
        // A pause longer than the interval brings the next edit at once, however many were dropped before it.
        time.Advance(TimeSpan.FromSeconds(30));
        port.NoteComposerActivity("messenger:1");
        port.NoteComposerActivity(null);
        port.NoteComposerActivity("");
        await Settled(4);
        Check(throttled.Noted.Count == 4 && ComposerActivityProxy.Interval == TimeSpan.FromSeconds(1), "the first edit after a quiet second was delayed or an empty one was sent");
        // A conversation not typed in for a minute is forgotten, and the table does not grow with the conversations
        // ever typed in.
        for (var i = 0; i < 40; i++) { port.NoteComposerActivity("messenger:" + (100 + i)); time.Advance(TimeSpan.FromSeconds(5)); }
        await Settled(44);
        var table = (Dictionary<string, long>)typeof(ComposerActivityProxy).GetField("sent", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(port)!;
        Check(table.Count <= 16, $"the throttle remembers {table.Count} conversations");
        // The caller never waits: a connection that is gone loses the note without a word.
        using var gone = LoopbackProtocol.Start(new ProtocolServices(ComposerActivity: new ActivityFake()), "0.0.0-test");
        var orphan = new ComposerActivityProxy(gone.Client, new ActivityClock());
        gone.Dispose();
        orphan.NoteComposerActivity("messenger:1");
        await Task.Delay(50);
        Console.WriteLine("PASS An edit reaches the host's sink as it does in one process without touching typing, at most once a second per conversation, the first at once, and a lost note is silent");
    }

    // ---- Restarting a helper ----

    // What the host's port does with a scope, over fake helpers and a clock that moves only when something waits: the
    // same HelperRestarts and the same refusals as ServerHelperRestarter, without a provider behind them.
    private sealed class RestartRig
    {
        public readonly HelperRestartChecks.SteppingClock Clock = new();
        public readonly ConcurrentQueue<string> Lines = new();
        public readonly Dictionary<string, HelperRestartChecks.FakeTarget> Targets = new(StringComparer.Ordinal);
        public readonly HelperRestarts Restarts;
        public int Calls;
        public IHelperRestarter Port { get; }

        public RestartRig()
        {
            Restarts = new HelperRestarts(Clock, Lines.Enqueue);
            Port = new Stand(this);
        }

        public HelperRestartChecks.FakeTarget Add(string scope, string name, Func<TimeSpan, int>? sending = null, Func<bool, Task<string?>>? outcome = null)
        {
            var target = new HelperRestartChecks.FakeTarget(name) { Clock = Clock };
            if (sending is not null) target.Sending = sending;
            if (outcome is not null) target.Outcome = outcome;
            return Targets[scope] = target;
        }

        private sealed class Stand(RestartRig rig) : IHelperRestarter
        {
            public Task<HelperRestartResult> RestartAsync(string scope, bool signingIn, bool force, string? token = null, bool settle = false)
            {
                Interlocked.Increment(ref rig.Calls);
                if (!rig.Targets.TryGetValue(scope, out var target)) return Task.FromResult(new HelperRestartResult("refused", "unknown_scope", 0));
                target.Refuse = () => signingIn ? "signing_in" : null;
                return rig.Restarts.RunAsync(scope, target, settle, force, token);
            }
        }
    }

    private static async Task RestartHelperAsync()
    {
        // Each case is run on two identical rigs, once called in the server's process and once over the wire; the
        // answers, the log lines and what the helpers were asked must match.
        static string Dump(RestartRig rig, params HelperRestartResult[] results) =>
            Json(results) + "|" + string.Join("/", rig.Lines) + "|" + string.Join("/", rig.Targets.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
                pair.Key + "=" + string.Join(",", pair.Value.Restarts.Select(restart => restart.Force + "@" + restart.At.TotalMilliseconds))));
        // A yes carries the token the question came with.
        static async Task<List<HelperRestartResult>> Drive(IHelperRestarter port, (string Scope, bool SigningIn, bool Force, bool Settle)[] calls)
        {
            var results = new List<HelperRestartResult>();
            string? token = null;
            foreach (var (scope, signingIn, force, settle) in calls)
            {
                results.Add(await Within(port.RestartAsync(scope, signingIn, force, force ? token : null, settle)));
                token = results[^1].Token ?? token;
            }
            return results;
        }
        var scenarios = new (string Name, Action<RestartRig> Setup, (string Scope, bool SigningIn, bool Force, bool Settle)[] Calls)[]
        {
            ("idle", rig => rig.Add("messenger:", "messenger"), [("messenger:", false, false, true), ("messenger:", false, false, false)]),
            ("signing in", rig => rig.Add("messenger:", "messenger", sending: _ => 1), [("messenger:", true, false, true), ("messenger:", true, true, false)]),
            ("no such helper", rig => rig.Add("messenger:", "messenger"), [("instagram:", false, false, true), ("gvoice:", false, true, false)]),
            ("sends settle in the wait", rig => rig.Add("gvoice:k:", "gvoice", sending: at => at < TimeSpan.FromSeconds(4) ? 1 : 0), [("gvoice:k:", false, false, true), ("gvoice:k:", false, false, false)]),
            ("sends outlast it, then yes", rig => rig.Add("instagram:", "instagram", sending: _ => 1), [("instagram:", false, false, true), ("instagram:", false, true, false)]),
            ("sends outlast it, then no", rig => rig.Add("instagram:", "instagram", sending: _ => 1), [("instagram:", false, false, true)]),
            ("a failure keeps its word", rig => rig.Add("google-direct:", "google_messages", outcome: _ => Task.FromResult<string?>("connection_failed")), [("google-direct:", false, false, true), ("google-direct:", false, false, false)]),
            ("a word that is not one", rig => rig.Add("messenger:", "messenger", outcome: _ => Task.FromResult<string?>("555 0100 secret@example")), [("messenger:", false, false, true), ("messenger:", false, false, false)]),
        };
        foreach (var (name, setup, calls) in scenarios)
        {
            var direct = new RestartRig();
            setup(direct);
            var results = await Drive(direct.Port, calls);
            var expected = Dump(direct, [.. results]);

            var wired = new RestartRig();
            setup(wired);
            using var protocol = LoopbackProtocol.Start(new ProtocolServices(HelperRestarts: wired.Port), "0.0.0-test");
            var proxy = new HelperRestartProxy(protocol.Client);
            results = await Drive(proxy, calls);
            Check(Dump(wired, [.. results]) == expected, $"restart '{name}' differs over the wire: {Dump(wired, [.. results])} / {expected}");
            Check(protocol.Served.Count(ProtocolMethods.ServerRestartHelper) == calls.Length && wired.Calls == calls.Length, $"restart '{name}' did not cross once per call");
            Check(!expected.Contains("secret", StringComparison.Ordinal), "a code that is not a fixed word reached an answer or a line");
        }

        // The outcomes the window words, in the order a person meets them.
        var rig = new RestartRig();
        rig.Add("instagram:", "instagram", sending: _ => 1);
        using (var protocol = LoopbackProtocol.Start(new ProtocolServices(HelperRestarts: rig.Port), "0.0.0-test"))
        {
            var proxy = new HelperRestartProxy(protocol.Client);
            var asking = await Within(proxy.RestartAsync("instagram:", false, false, settle: true));
            Check(asking is { Outcome: "asking", Code: null, Forced: false, Token: "0" } && rig.Targets["instagram:"].Restarts.Count == 0, "sends still in flight were not asked about, or something was stopped");
            Check((await Within(proxy.RestartAsync("instagram:", false, true))) is { Outcome: "waiting" } && rig.Targets["instagram:"].Restarts.Count == 0, "a yes without the token it was asked with stopped the helper");
            var forced = await Within(proxy.RestartAsync("instagram:", false, true, asking.Token));
            Check(forced is { Outcome: "reconnected", Forced: true } && rig.Targets["instagram:"].Restarts.Single().Force, "a yes did not restart under the sends");
            Check(HelperRestarts.Describe(await Within(proxy.RestartAsync("instagram:", true, false)), "instagram:").StartsWith("Signing in", StringComparison.Ordinal), "a sign-in under way was not refused in the window's words");

            // The flag that says the caller is signing in must be stated, and the scope must be a scope: nothing
            // reaches the port otherwise.
            var before = rig.Calls;
            foreach (var parameters in new[] { P(("scope", "instagram:")), P(("signingIn", false)), P(("scope", ""), ("signingIn", false)), P(("scope", new string('x', ProtocolDispatcher.MaxRestartScope + 1)), ("signingIn", false)),
                P(("scope", null), ("signingIn", false)), P(("scope", "instagram:"), ("signingIn", "no")),
                P(("scope", "instagram:"), ("signingIn", false), ("token", new string('1', ProtocolDispatcher.MaxRestartToken + 1))) })
            {
                var refused = await Within(Task.Run(async () =>
                {
                    try { await protocol.Client.CallAsync<Params, HelperRestartResult>(ProtocolMethods.ServerRestartHelper, parameters); return "answered"; }
                    catch (Exception ex) { return ex.GetType().Name; }
                }));
                Check(refused != "answered", "a malformed restart request was answered: " + Json(parameters));
            }
            Check(rig.Calls == before, "a malformed restart request reached the port");
            // An old client leaves `force`, `token` and `settle` out and gets the plain stop.
            Check(JsonSerializer.Deserialize<HelperRestartParams>("{\"scope\":\"messenger:\",\"signingIn\":false}", ProtocolJson.Options) is { Force: false, Token: null, Settle: false });
        }

        // A host without the port, and a connection that is gone: a result with a code word, not an exception for the
        // window to word.
        using (var without = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test"))
            Check(await Within(new HelperRestartProxy(without.Client).RestartAsync("messenger:", false, false)) is { Outcome: "failed", Code: "not_supported" });
        var gone = LoopbackProtocol.Start(new ProtocolServices(HelperRestarts: new RestartRig().Port), "0.0.0-test");
        var orphan = new HelperRestartProxy(gone.Client);
        gone.Dispose();
        var lost = await Within(orphan.RestartAsync("messenger:", false, false));
        Check(lost.Outcome == "failed" && lost.Code is { Length: > 0 } && HelperRestarts.Word(lost.Code) == lost.Code, "a lost connection did not end as a failure with a code word");

        // The server's own table, with no provider behind it: a scope no helper serves, an over-long one, and Google's
        // backend missing are refusals the window already words, and nothing is logged or touched.
        var log = new ConcurrentQueue<string>();
        var table = new ServerHelperRestarter(null!, null!, log.Enqueue, firstGoogle: false);
        foreach (var scope in new[] { "bogus:", "gvoice:", "gvoice::", new string('x', ServerHelperRestarter.MaxScopeLength + 1), "" })
            Check(await table.RestartAsync(scope, false, false) is { Outcome: "refused", Code: "unknown_scope" } or { Outcome: "refused", Code: "not_started" } && log.IsEmpty, "scope '" + scope + "' was not refused");
        Check(await table.RestartAsync("google-direct:", false, false) is { Outcome: "refused", Code: "not_started" });
        Check(HelperRestarts.Describe(new HelperRestartResult("refused", "not_started", 0), "google-direct:") == "Not running here. Reconnect it in Settings.");
        Console.WriteLine($"PASS Restarting a helper gives the same answer, log lines and calls to the helpers over the wire as in one process in all {scenarios.Length} cases: sends outlasting the wait come back as a question and a yes restarts at once, a sign-in under way is refused, and a request without its flags never reaches the port");
    }

    // ---- The door ----

    private static async Task DoorAsync()
    {
        using var wired = new Wired();
        var client = wired.Protocol.Client;
        var typing = new TypingFake();
        using var typingHost = LoopbackProtocol.Start(new ProtocolServices(Typing: typing), "0.0.0-test");
        async Task Refused<TParams>(LoopbackProtocol protocol, string method, TParams parameters, string what) =>
            Check(await Catch(() => protocol.Client.CallAsync<TParams, Done>(method, parameters)) is BackendException { Failure: BackendFailure.InvalidResponse }, what);
        async Task RefusedWindow<TParams>(TParams parameters, string what) =>
            Check(await Catch(() => client.CallAsync<TParams, HistoryWindowReply>(ProtocolMethods.HistoryWindow, parameters)) is BackendException { Failure: BackendFailure.InvalidResponse }, what);

        await Refused(wired.Protocol, ProtocolMethods.ChatsMarkRead, P(("chatId", "c")), "mark read without a message");
        await Refused(wired.Protocol, ProtocolMethods.ChatsMarkRead, P(("messageId", "m")), "mark read without a chat");
        await Refused(typingHost, ProtocolMethods.TypingSet, P(("isTyping", true)), "typing without a chat");
        await Refused(wired.Protocol, ProtocolMethods.MessagesLoadLinkPreviews, P(("chatId", "c")), "link previews without messages");
        await Refused(wired.Protocol, ProtocolMethods.MessagesLoadLinkPreviews, P(("chatId", "c"), ("messageIds", Enumerable.Range(0, ProtocolDispatcher.MaxLinkPreviewIds + 1).Select(i => "m-" + i).ToArray())), "link previews past the limit");
        await Refused(wired.Protocol, ProtocolMethods.MessagesLoadLinkPreviews, P(("chatId", "c"), ("messageIds", new string?[] { "m-1", null })), "a link preview for no message");
        await RefusedWindow(P(("chatId", "c"), ("older", 1), ("newer", 1)), "a window with no moment");
        await RefusedWindow(P(("chatId", "c"), ("at", DateTimeOffset.UnixEpoch), ("newer", 1)), "a window with no older count");
        await RefusedWindow(P(("chatId", "c"), ("at", DateTimeOffset.UnixEpoch), ("older", ProtocolDispatcher.MaxWindowRows + 1), ("newer", 0)), "a window past the limit");
        await RefusedWindow(P(("chatId", "c"), ("at", DateTimeOffset.UnixEpoch), ("older", 0), ("newer", -1)), "a window of negative rows");
        Check(await Catch(() => client.CallAsync<Params, WindowRefreshed>(ProtocolMethods.HistoryWindowRefresh, P())) is BackendException { Failure: BackendFailure.InvalidResponse }, "a refresh with no token");
        Check(wired.Fake.Calls.IsEmpty && typing.Sent.IsEmpty, "a request refused at the door asked nothing of the backend");
        // At the limits it is served.
        await Within(client.CallAsync<HistoryWindowParams, HistoryWindowReply>(ProtocolMethods.HistoryWindow, new("c", DateTimeOffset.UnixEpoch, ProtocolDispatcher.MaxWindowRows, 0)));
        await Within(client.CallAsync<LinkPreviewsParams, Done>(ProtocolMethods.MessagesLoadLinkPreviews, new("c", Enumerable.Range(0, ProtocolDispatcher.MaxLinkPreviewIds).Select(i => "m-" + i).ToArray())));
        Check(wired.Fake.CallsOf(ProtocolMethods.HistoryWindow) == 1 && wired.Fake.CallsOf(ProtocolMethods.MessagesLoadLinkPreviews) == 1);
        // A host with no such port.
        using var empty = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test");
        foreach (var call in new Func<Task>[]
        {
            () => empty.Client.CallAsync<TypingSetParams, Done>(ProtocolMethods.TypingSet, new("c", true)),
            () => empty.Client.CallAsync<LinkPreviewsParams, Done>(ProtocolMethods.MessagesLoadLinkPreviews, new("c", ["m"])),
            () => empty.Client.CallAsync<HistoryWindowParams, HistoryWindowReply>(ProtocolMethods.HistoryWindow, new("c", DateTimeOffset.UnixEpoch, 1, 1)),
        })
            Check(await Catch(call) is NotSupportedException, "a host without the port answers not_supported");
        Console.WriteLine("PASS A request with a missing, mistyped or out-of-range member is refused invalid_request before anything is asked of the backend, and a host without the port answers not_supported");
    }

    // ---- The typing flags ----

    private static async Task ProxyFlagsAsync()
    {
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test");
        var cache = new ServerStateCache();
        var proxy = new TypingProxy(protocol.Client, cache);
        Check(!proxy.CanReceive && !proxy.CanSend, "unknown capability means unavailable");
        cache.Apply(FakeState());
        Check(proxy.CanReceive && proxy.CanSend);
        cache.Apply(FakeState() with { Typing = new TypingState(true, false) });
        Check(proxy.CanReceive && !proxy.CanSend);
        cache.Apply(FakeState() with { Typing = new TypingState(false, true) });
        Check(!proxy.CanReceive && proxy.CanSend);
        await Task.CompletedTask;
        Console.WriteLine("PASS The typing proxy's CanReceive and CanSend are the flags the host pushed, and no until it has pushed any");
    }

    // ---- Typing in ----

    private sealed class TypingRig : IDisposable
    {
        public TypingFake Host { get; } = new();
        public ProtocolStateChecks.Source Source { get; } = new();
        public EventLog Log { get; }
        public TypingHub Hub { get; }
        public ProtocolServices Services { get; }
        public List<string> Lines { get; } = [];
        public List<Connection> Connections { get; } = [];

        public TypingRig(TimeSpan? retry = null, int subscriberQueue = EventLog.DefaultSubscriberQueue)
        {
            Log = new EventLog(Source, subscriberQueue: subscriberQueue, log: Write);
            Hub = new TypingHub(Host, Write) { RetryDelay = retry ?? TimeSpan.FromSeconds(3) };
            Services = new ProtocolServices(Events: Log, Typing: new PrivateReadingServerTyping(Host), TypingFeed: Hub);
        }

        private void Write(string line) { lock (Lines) Lines.Add(line); }

        // `ask`: the client has a state cache, which is how it asks for typing. Without one it subscribes to the events
        // alone.
        public Connection Connect(bool ask = true)
        {
            var connection = new Connection(this, ask);
            Connections.Add(connection);
            return connection;
        }

        public void Dispose()
        {
            foreach (var connection in Connections) connection.Dispose();
            Hub.Dispose();
            Log.Dispose();
        }
    }

    private sealed class Connection : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task running;
        public LoopbackProtocol Protocol { get; }
        public ServerStateCache Cache { get; } = new();
        public TypingProxy Typing { get; }
        public RealtimeFeedProxy Feed { get; }
        public List<RealtimeEvent> Heard { get; } = [];

        public Connection(TypingRig rig, bool ask)
        {
            Protocol = LoopbackProtocol.Start(rig.Services, "0.0.0-test", line => { lock (rig.Lines) rig.Lines.Add(line); }, state: Cache);
            Cache.Apply(FakeState());
            Typing = new TypingProxy(Protocol.Client, Cache);
            Feed = ask ? new RealtimeFeedProxy(Protocol.Client, Cache) { RetryDelay = TimeSpan.FromMilliseconds(20) } : new RealtimeFeedProxy(Protocol.Client) { RetryDelay = TimeSpan.FromMilliseconds(20) };
            running = Feed.RunAsync((change, _) => { lock (Heard) Heard.Add(change); return Task.CompletedTask; }, stop.Token);
        }

        public async Task ReadyAsync() => await Until(() => { lock (Heard) return Heard.Count > 0; }, "the feed's opening resync");

        /// <summary>Ends the feed the way a client does, and waits for the server to have let go of it.</summary>
        public async Task StopAsync()
        {
            stop.Cancel();
            try { await Within(running); } catch (OperationCanceledException) { }
        }

        public void Dispose()
        {
            stop.Cancel();
            Protocol.Dispose();
        }
    }

    // Collects what a watcher on the proxy hears until it is stopped; the watcher has subscribed once its first probe
    // has been heard.
    private sealed class Watcher : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task running;
        public List<TypingUpdate> Heard { get; } = [];

        public Watcher(TypingProxy proxy)
        {
            running = Task.Run(async () =>
            {
                try { await foreach (var update in proxy.WatchAsync(stop.Token)) lock (Heard) Heard.Add(update); }
                catch (OperationCanceledException) { }
            });
        }

        public int Count { get { lock (Heard) return Heard.Count; } }
        public TypingUpdate[] Snapshot() { lock (Heard) return [.. Heard]; }

        // Typing is never replayed, so a probe is repeated until the watcher has heard one.
        public async Task SubscribedAsync(TypingFake host)
        {
            var clock = Stopwatch.StartNew();
            while (!Snapshot().Any(update => update.ChatId == "probe"))
            {
                if (clock.Elapsed > Patience) throw new TimeoutException("the watcher never heard a probe");
                host.Emit(Typists("probe", "probe"));
                await Task.Delay(20);
            }
        }

        public async Task StopAsync()
        {
            stop.Cancel();
            await Within(running);
        }

        public void Dispose() => stop.Cancel();
    }

    private static async Task TypingInAsync()
    {
        using var rig = new TypingRig();
        var connection = rig.Connect();
        await connection.ReadyAsync();
        await Until(() => rig.Hub.SubscriberCount == 1 && rig.Host.Watching == 1, "the host watching the typing source for the connection");
        using var watcher = new Watcher(connection.Typing);
        await watcher.SubscribedAsync(rig.Host);
        var headBefore = rig.Log.Head;
        var heldBefore = rig.Log.Held;
        var positionBefore = connection.Feed.Position;

        var sent = new List<TypingUpdate>();
        foreach (var (chat, name) in new[] { ("chat-a", "Ann Marker"), ("chat-b", "Bob Marker"), ("chat-a", "Cy Marker"), ("chat-c", "Di Marker") })
        {
            var update = Typists(chat, name);
            sent.Add(update);
            var before = watcher.Count;
            rig.Host.Emit(update);
            await Until(() => watcher.Count > before, "the typing arriving");
        }
        var heard = watcher.Snapshot().Where(update => update.ChatId != "probe").ToArray();
        Check(heard.Length == sent.Count && heard.Zip(sent).All(pair => Json(pair.First) == Json(pair.Second)), "typing arrived in order and as it was sent");
        // An empty snapshot is a conversation whose typing stopped, and arrives as one.
        var stopped = new TypingUpdate("chat-a", []);
        var count = watcher.Count;
        rig.Host.Emit(stopped);
        await Until(() => watcher.Count > count);
        Check(watcher.Snapshot()[^1] is { ChatId: "chat-a", Participants.Count: 0 });
        // None of it is in the sequence the feed resumes by, or in the ring.
        Check(rig.Log.Head == headBefore && rig.Log.Held == heldBefore && rig.Log.Overflows == 0, "typing took a place in the event log");
        Check(connection.Feed.Position == positionBefore, "typing moved the feed's position");
        lock (connection.Heard) Check(connection.Heard.Count == 1, "typing reached the application as an event");
        Console.WriteLine("PASS Typing from the host arrives in order as the newest snapshot of each conversation, and takes no place in the event log, its ring or the feed's position");
    }

    private static async Task TypingFloodAsync()
    {
        using var rig = new TypingRig();
        var connection = rig.Connect();
        await connection.ReadyAsync();
        await Until(() => rig.Hub.SubscriberCount == 1, "the typing subscription");
        // A reader that has subscribed and then stops reading, while a thousand updates for three conversations go by.
        var slow = connection.Typing.WatchAsync(CancellationToken.None).GetAsyncEnumerator();
        var firstProbe = slow.MoveNextAsync().AsTask();
        var clock = Stopwatch.StartNew();
        while (!firstProbe.IsCompleted)
        {
            if (clock.Elapsed > Patience) throw new TimeoutException("the slow reader never heard a probe");
            rig.Host.Emit(Typists("probe", "probe"));
            await Task.Delay(20);
        }
        Check(await firstProbe && slow.Current.ChatId == "probe");
        // A second, quick reader subscribed after it: the cache hands each update to its readers in the order they
        // subscribed, so when this one has heard the last update the slow one's slot holds everything that was sent.
        using var quick = new Watcher(connection.Typing);
        await quick.SubscribedAsync(rig.Host);
        var headBefore = rig.Log.Head;
        for (var n = 0; n < 1000; n++) rig.Host.Emit(Typists("flood-" + n % 3, "n=" + n));
        rig.Host.Emit(Typists("flood-end", "end"));
        await Until(() => quick.Snapshot().Any(update => update.ChatId == "flood-end"), "the last update reaching the quick reader");
        // Read it all after the fact: at most one snapshot of each conversation is waiting, and it is the newest.
        var waiting = new Dictionary<string, string>();
        var reads = 0;
        using var patience = new CancellationTokenSource(Patience);
        while (!waiting.ContainsKey("flood-end"))
        {
            Check(await slow.MoveNextAsync().AsTask().WaitAsync(patience.Token), "the reader ended");
            var update = slow.Current;
            if (update.ChatId != "probe") waiting[update.ChatId] = update.Participants[0].DisplayName;
            reads++;
        }
        Check(waiting["flood-0"] == "n=999" && waiting["flood-1"] == "n=997" && waiting["flood-2"] == "n=998", "a reader that fell behind did not get the newest snapshot of each conversation: " + string.Join(",", waiting.Select(entry => entry.Key + "=" + entry.Value)));
        // One slot for each conversation: the probe's, the three, and the last.
        Check(reads <= 5, $"a thousand updates for three conversations reached a slow reader as {reads} reads");
        Check(rig.Log.Head == headBefore && rig.Log.Overflows == 0 && rig.Log.SubscriberCount == 1, "typing flooded the event log: it made a resync or took a place in the sequence");
        lock (connection.Heard) Check(connection.Heard.Count == 1, "typing made the application resync");
        lock (rig.Lines) Check(!rig.Lines.Any(line => line.Contains("overflow", StringComparison.Ordinal)), "typing overflowed a queue");
        await slow.DisposeAsync();
        Console.WriteLine($"PASS A thousand typing updates for three conversations reach a reader that fell behind as the newest snapshot of each ({reads} reads), and never take a place in the event log, overflow a queue or cause a resync");
    }

    private static async Task TypingLifecycleAsync()
    {
        // A client that did not ask for typing gets none, and the server does not watch the source for it.
        using (var rig = new TypingRig())
        {
            var quiet = rig.Connect(ask: false);
            await quiet.ReadyAsync();
            using var watcher = new Watcher(quiet.Typing);
            rig.Host.Emit(Typists("chat-a", "Ann Marker"));
            await Task.Delay(150);
            Check(watcher.Count == 0 && rig.Hub.SubscriberCount == 0 && !rig.Hub.Watching && rig.Host.WatchStarts == 0, "typing was sent to, or watched for, a client that did not ask");
        }
        // The server watches the source while somebody is reading, once however many are, and lets go when nobody is.
        using (var rig = new TypingRig())
        {
            Check(!rig.Hub.Watching && rig.Host.WatchStarts == 0, "the source was watched before anybody asked");
            var connection = rig.Connect();
            await connection.ReadyAsync();
            await Until(() => rig.Hub.Watching && rig.Host.Watching == 1, "the source being watched");
            Check(rig.Hub.SubscriberCount == 1 && rig.Hub.SourceRuns == 1 && rig.Host.WatchStarts == 1);
            await connection.StopAsync();
            await Until(() => !rig.Hub.Watching && rig.Host.Watching == 0 && rig.Hub.SubscriberCount == 0, "the source being let go of");
            // A new connection starts it again.
            var again = rig.Connect();
            await again.ReadyAsync();
            await Until(() => rig.Host.Watching == 1 && rig.Hub.SourceRuns == 2, "the source being watched again");
        }
        // A reader that stops (its watcher cancelled) hears no more, and the proxy lets go of the cache.
        using (var rig = new TypingRig())
        {
            var connection = rig.Connect();
            await connection.ReadyAsync();
            var watcher = new Watcher(connection.Typing);
            await watcher.SubscribedAsync(rig.Host);
            await watcher.StopAsync();
            var count = watcher.Count;
            rig.Host.Emit(Typists("chat-after", "Late Marker"));
            await Task.Delay(100);
            Check(watcher.Count == count, "a stopped watcher heard typing");
            // And a watcher can come and go on one connection.
            using var second = new Watcher(connection.Typing);
            await second.SubscribedAsync(rig.Host);
        }
        Console.WriteLine("PASS The host watches the typing source only while a connection that asked for typing is subscribed, once however many are, and a cancelled watcher hears nothing more");
    }

    private static async Task TypingConnectionsAsync()
    {
        using var rig = new TypingRig();
        var first = rig.Connect();
        var second = rig.Connect();
        await first.ReadyAsync();
        await second.ReadyAsync();
        await Until(() => rig.Hub.SubscriberCount == 2, "both connections subscribed to typing");
        using var one = new Watcher(first.Typing);
        using var two = new Watcher(second.Typing);
        await one.SubscribedAsync(rig.Host);
        await two.SubscribedAsync(rig.Host);
        Check(rig.Host.WatchStarts == 1 && rig.Host.Watching == 1, "the source is watched once however many connections read it");
        rig.Host.Emit(Typists("chat-both", "Ann Marker"));
        await Until(() => one.Snapshot().Any(update => update.ChatId == "chat-both") && two.Snapshot().Any(update => update.ChatId == "chat-both"), "both connections hearing it");
        // One going away leaves the other reading.
        await first.StopAsync();
        await Until(() => rig.Hub.SubscriberCount == 1, "the first connection let go");
        Check(rig.Host.Watching == 1, "the source was let go of while a connection still read it");
        rig.Host.Emit(Typists("chat-rest", "Bob Marker"));
        await Until(() => two.Snapshot().Any(update => update.ChatId == "chat-rest"), "the remaining connection hearing it");
        Check(!one.Snapshot().Any(update => update.ChatId == "chat-rest"), "a connection that left heard typing");
        Console.WriteLine("PASS Connections share the one reading of the typing source, each hears what changes, and one leaving leaves the others reading");
    }

    private static async Task TypingSourceRestartsAsync()
    {
        using var rig = new TypingRig(TimeSpan.FromMilliseconds(20));
        rig.Host.EndAfter = 1;
        var connection = rig.Connect();
        await connection.ReadyAsync();
        using var watcher = new Watcher(connection.Typing);
        await watcher.SubscribedAsync(rig.Host);
        // The source ended after the probe; the server watches it again after its pause, and typing goes on.
        await Until(() => rig.Host.WatchStarts >= 2, "the source being watched again");
        rig.Host.Emit(Typists("chat-after", "Ann Marker"));
        await Until(() => watcher.Snapshot().Any(update => update.ChatId == "chat-after"), "typing after the source restarted");
        lock (rig.Lines) Check(rig.Lines.Contains("protocol typing source ended") && rig.Lines.Count(line => line == "protocol typing source started") >= 2);
        // A source that throws is the same.
        var throwing = new ThrowingTyping();
        using var hub = new TypingHub(throwing) { RetryDelay = TimeSpan.FromMilliseconds(10) };
        using var subscription = hub.Subscribe();
        await Until(() => throwing.Starts >= 3, "a throwing source being watched again");
        Console.WriteLine("PASS A typing source that ends, or throws, is watched again after a pause and typing carries on");
    }

    private sealed class ThrowingTyping : ITypingService
    {
        private int starts;
        public int Starts => Volatile.Read(ref starts);
        public bool CanReceive => true;
        public bool CanSend => true;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref starts);
            await Task.Yield();
            throw new InvalidOperationException("secret-source-detail");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    // What a client does with typing frames it cannot use, and with the position it keeps.
    private static async Task TypingFramesAsync()
    {
        var (clientEnd, serverEnd) = LoopbackChannel.CreatePair();
        var cache = new ServerStateCache();
        var arrived = new ConcurrentQueue<TypingUpdate>();
        cache.TypingArrived += (_, update) => arrived.Enqueue(update);
        var server = Task.Run(async () =>
        {
            while (await serverEnd.Incoming.WaitToReadAsync())
                while (serverEnd.Incoming.TryRead(out var text))
                {
                    Check(Frames.TryParse(text, out var frame, out _));
                    switch (frame)
                    {
                        case HelloFrame:
                            await serverEnd.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "0.0.0-test", Server: HelloFrame.ServerName)));
                            break;
                        case RequestFrame { Method: ProtocolMethods.EventsSubscribe } subscribe:
                            Check(subscribe.ParamsAs<EventsSubscribeParams>() is { Typing: true }, "a client with a cache asks for typing");
                            await serverEnd.SendAsync(Frames.Serialize(ResponseFrame.Success(subscribe.Id, new EventsSubscribed("scripted", 0, true))));
                            // Typing nobody can use: not an object, no payload, no participants, no conversation, then
                            // one that is real, then an event.
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(0, "scripted", EventKinds.Typing, JsonDocument.Parse("\"text\"").RootElement.Clone())));
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(0, "scripted", EventKinds.Typing)));
                            await serverEnd.SendAsync("{\"t\":\"event\",\"seq\":0,\"epoch\":\"scripted\",\"kind\":\"typing\",\"payload\":{\"chatId\":\"c\"}}");
                            await serverEnd.SendAsync("{\"t\":\"event\",\"seq\":0,\"epoch\":\"scripted\",\"kind\":\"typing\",\"payload\":{\"participants\":[]}}");
                            await serverEnd.SendAsync("{\"t\":\"event\",\"seq\":0,\"epoch\":\"scripted\",\"kind\":\"typing\",\"payload\":{\"chatId\":\"c\",\"participants\":[{\"userId\":7}]}}");
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(0, "scripted", EventKinds.Typing, ProtocolJson.ToElement(Typists("chat-real", "Real Marker")))));
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(5, "scripted", EventKinds.Realtime, ProtocolJson.ToElement(new RealtimeEvent(RealtimeKind.MessageChanged, "chat-1", ["m-1"])))));
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(0, "scripted", EventKinds.Typing, ProtocolJson.ToElement(Typists("chat-late", "Late Marker")))));
                            break;
                        // The feed ends the way a client ends it, and waits for the server to say it has.
                        case RequestFrame { Method: ProtocolMethods.EventsUnsubscribe } unsubscribe:
                            await serverEnd.SendAsync(Frames.Serialize(ResponseFrame.Success(unsubscribe.Id, new Done())));
                            break;
                    }
                }
        });
        using var client = new ProtocolClient(clientEnd, "0.0.0-test", cache: cache);
        var feed = new RealtimeFeedProxy(client, cache);
        var heard = new List<RealtimeEvent>();
        using var stop = new CancellationTokenSource();
        var running = feed.RunAsync((change, _) => { lock (heard) heard.Add(change); return Task.CompletedTask; }, stop.Token);
        await Until(() => { lock (heard) return heard.Any(change => change.Kind == RealtimeKind.MessageChanged); }, "the real event");
        await Until(() => arrived.Count >= 2, "the real typing");
        Check(arrived.Select(update => update.ChatId).SequenceEqual(["chat-real", "chat-late"]), "typing it could not use was delivered: " + string.Join(",", arrived.Select(update => update.ChatId)));
        // The position is the event's, not a typing frame's seq 0.
        Check(feed.Position == ("scripted", 5), "a typing frame moved the position: " + feed.Position);
        stop.Cancel();
        await Task.WhenAny(running, Task.Delay(Patience));
        client.Close();
        await Within(server);

        // And a client with no cache ignores typing frames altogether.
        var (plainClient, plainServer) = LoopbackChannel.CreatePair();
        var plainServe = Task.Run(async () =>
        {
            while (await plainServer.Incoming.WaitToReadAsync())
                while (plainServer.Incoming.TryRead(out var text))
                {
                    Frames.TryParse(text, out var frame, out _);
                    if (frame is HelloFrame) await plainServer.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "0.0.0-test", Server: HelloFrame.ServerName)));
                    if (frame is RequestFrame request)
                    {
                        Check(request.ParamsAs<EventsSubscribeParams>() is { Typing: false }, "a client with no cache does not ask for typing");
                        await plainServer.SendAsync(Frames.Serialize(ResponseFrame.Success(request.Id, new EventsSubscribed("scripted", 0, true))));
                        await plainServer.SendAsync(Frames.Serialize(new EventFrame(0, "scripted", EventKinds.Typing, ProtocolJson.ToElement(Typists("chat-ignored", "Ignored Marker")))));
                        await plainServer.SendAsync(Frames.Serialize(new EventFrame(3, "scripted", EventKinds.Realtime, ProtocolJson.ToElement(new RealtimeEvent(RealtimeKind.MessageChanged, "chat-2", ["m-2"])))));
                    }
                }
        });
        using var bare = new ProtocolClient(plainClient, "0.0.0-test");
        var events = await Within(bare.SubscribeEventsAsync(null, null));
        var item = await Within(events.ReadAsync());
        Check(item is { Event.Kind: RealtimeKind.MessageChanged, Seq: 3 }, "a typing frame took a place in the feed of a client with no cache: " + item);
        bare.Close();
        await Within(plainServe);
        Console.WriteLine("PASS Typing frames this build cannot use are ignored, typing never moves the feed's position, and a client with no cache neither asks for typing nor sees it");
    }

    // ---- The coalescing rules, on a subscription ----

    private static void SlotRules()
    {
        var source = new TypingFake();
        using var hub = new TypingHub(source) { RetryDelay = TimeSpan.FromMilliseconds(10) };
        using var small = hub.Subscribe(capacity: 3);
        Check(hub.Watching && hub.SubscriberCount == 1);
        // Updates for a conversation not read yet are replaced by the newest, and keep their place in line.
        source.Emit(Typists("a", "a1"));
        source.Emit(Typists("b", "b1"));
        source.Emit(Typists("a", "a2"));
        WaitFor(() => small.Replaced == 1);
        var read = new List<string>();
        for (var n = 0; n < 2; n++) read.Add(small.ReadAsync().Result!.Participants[0].DisplayName);
        Check(read.SequenceEqual(["a2", "b1"]), "replaced or reordered: " + string.Join(",", read));
        // Past capacity the one waiting longest is dropped.
        foreach (var chat in new[] { "c", "d", "e", "f" }) source.Emit(Typists(chat, chat));
        WaitFor(() => small.Dropped == 1);
        var rest = new List<string>();
        for (var n = 0; n < 3; n++) rest.Add(small.ReadAsync().Result!.ChatId);
        Check(rest.SequenceEqual(["d", "e", "f"]), "the oldest was not the one dropped: " + string.Join(",", rest));
        // A cancelled read throws, as a channel's reader does, and a disposed subscription ends.
        using var cancelled = new CancellationTokenSource();
        var waiting = small.ReadAsync(cancelled.Token);
        cancelled.Cancel();
        Check(Throws(() => waiting.GetAwaiter().GetResult()) is OperationCanceledException);
        small.Dispose();
        Check(small.ReadAsync().Result is null && hub.SubscriberCount == 0 && !hub.Watching);
        Check(Throws(() => { hub.Dispose(); hub.Subscribe(); }) is ObjectDisposedException, "a disposed hub took a reader");
        Console.WriteLine("PASS A typing reader keeps the newest snapshot of each conversation in the order they were first waiting, drops the longest-waiting past its capacity, reads as a channel does, and ends when disposed");

        static void WaitFor(Func<bool> condition)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.Elapsed > Patience) throw new TimeoutException("a condition never held");
                Thread.Sleep(5);
            }
        }
        static Exception? Throws(Action action)
        {
            try { action(); return null; }
            catch (Exception ex) { return ex; }
        }
    }

    // ---- Link previews ----

    private static async Task LinkPreviewsAsync()
    {
        using var wired = new Wired();
        var fake = wired.Fake;
        var previews = (ILinkPreviewLoader)wired.Messaging;
        await Within(previews.LoadLinkPreviewsAsync("chat-lp", ["m-1", "m-2", "m é 😀"]));
        Check(fake.Last[ProtocolMethods.MessagesLoadLinkPreviews] == "chat-lp|m-1,m-2,m é 😀" && wired.Protocol.Served.Count(ProtocolMethods.MessagesLoadLinkPreviews) == 1, "the ids crossed as they are, once");
        Check(fake.Direct.IsEmpty && wired.Protocol.Calls.Count(ProtocolMethods.MessagesLoadLinkPreviews) == 1);

        // A refusal the router makes (not connected yet, busy) reaches the conversation as it would have, which is how
        // it knows to ask again.
        foreach (var failure in new[] { BackendFailure.NotReady, BackendFailure.Unavailable })
        {
            fake.Enter = (method, _) => method == ProtocolMethods.MessagesLoadLinkPreviews ? Task.FromException(new BackendException(failure, "Not connected yet.") { Transient = true }) : Task.CompletedTask;
            var caught = await Catch(() => previews.LoadLinkPreviewsAsync("chat-lp", ["m-3"]));
            Check(caught is BackendException { Message: "Not connected yet.", Transient: true } thrown && thrown.Failure == failure, "the router's refusal did not arrive as it was");
        }
        fake.Enter = (_, _) => Task.CompletedTask;

        // A conversation that moves on cancels it, and the server is told.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Enter = async (method, ct) =>
        {
            if (method != ProtocolMethods.MessagesLoadLinkPreviews) return;
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { hostCancelled.TrySetResult(); throw; }
        };
        using var source = new CancellationTokenSource();
        var pending = previews.LoadLinkPreviewsAsync("chat-lp", ["m-4"], source.Token);
        await Within(started.Task);
        source.Cancel();
        Check(await Catch(() => pending) is OperationCanceledException);
        await Within(hostCancelled.Task);
        Console.WriteLine("PASS Link previews cross as a call: the ids arrive as they are, the router's refusal comes back as it was (so the conversation asks again), and a cancel reaches the host");
    }

    // ---- A history window ----

    private static readonly DateTimeOffset Moment = new DateTimeOffset(2026, 10, 8, 9, 15, 0, TimeSpan.FromHours(-4)).AddTicks(1234567);

    private static async Task WindowAsync()
    {
        using var wired = new Wired();
        var fake = wired.Fake;
        var windows = (IHistoryWindowReader)wired.Messaging;
        var expected = await Within(fake.ReadWindowAsync("chat-w", Moment, 3, 9));
        var window = await Within(windows.ReadWindowAsync("chat-w", Moment, 3, 9));
        Check(fake.Last[ProtocolMethods.HistoryWindow] == $"chat-w|{Moment:o}|3|9", "the moment crossed to the tick: " + fake.Last[ProtocolMethods.HistoryWindow]);
        Check(Json(window.Messages) == Json(expected.Messages) && window.MoreOlder == expected.MoreOlder && window.MoreNewer == expected.MoreNewer, "the window differs through the wire");
        Check(window.Refreshed is null && wired.Protocol.Served.Count(ProtocolMethods.HistoryWindow) == 1 && wired.Protocol.Served.Count(ProtocolMethods.HistoryWindowRefresh) == 0, "a window with nothing on its way waits for nothing");
        // Errors, as for any read.
        fake.Enter = (method, _) => method == ProtocolMethods.HistoryWindow ? Task.FromException(new BackendException(BackendFailure.Unavailable, "Google Messages history is still loading.")) : Task.CompletedTask;
        Check(await Catch(() => windows.ReadWindowAsync("chat-w", Moment, 1, 1)) is BackendException { Failure: BackendFailure.Unavailable, Message: "Google Messages history is still loading." });
        Console.WriteLine("PASS A history window crosses as one call and equals the direct one, to the tick, with no refresh to wait for when none is on its way");
    }

    private static IReadOnlyList<ChatMessage> Fresher(string chatId) =>
        [ProtocolChecks.Message(true, "fresh-1") with { ChatId = chatId }, ProtocolChecks.Message(false, "fresh-2") with { ChatId = chatId }];

    private static async Task RefreshAsync()
    {
        using var wired = new Wired();
        var fake = wired.Fake;
        var windows = (IHistoryWindowReader)wired.Messaging;
        var coming = new TaskCompletionSource<IReadOnlyList<ChatMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken hostToken = default;
        fake.Refresh = (chat, ct) => { hostToken = ct; return coming.Task; };

        // The window is back at once; its fresher copies are a call that waits, and arrive when the server has them.
        var window = await Within(windows.ReadWindowAsync("chat-r", Moment, 3, 9));
        Check(window.Refreshed is { IsCompleted: false }, "the window did not come back before its refresh");
        Check(wired.Protocol.Served.Count(ProtocolMethods.HistoryWindowRefresh) == 0);
        coming.SetResult(Fresher("chat-r"));
        var fresh = await Within(window.Refreshed!);
        Check(Json(fresh) == Json(Fresher("chat-r")), "the fresher rows differ through the wire");
        Check(wired.Protocol.Served.Count(ProtocolMethods.HistoryWindowRefresh) == 1 && wired.Protocol.Calls.Count(ProtocolMethods.HistoryWindowRefresh) == 1, "the refresh crossed once");
        await Task.Delay(30);
        Check(wired.Protocol.Served.Count(ProtocolMethods.HistoryWindow) == 1, "asking for the refresh read the window again");

        // A refresh that fails fails as the server's did, and a refresh nobody asks for is no one's error.
        var failing = new TaskCompletionSource<IReadOnlyList<ChatMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Refresh = (_, _) => failing.Task;
        var second = await Within(windows.ReadWindowAsync("chat-r", Moment, 1, 1));
        failing.SetException(new BackendException(BackendFailure.Unavailable, "The phone did not answer."));
        Check(await Catch(() => second.Refreshed!) is BackendException { Failure: BackendFailure.Unavailable, Message: "The phone did not answer." });

        // A cancel after the window has been answered ends the wait for the fresher rows; the server's own refresh
        // keeps to its own bounds, since the request it belongs to has finished and a late cancel of it is ignored.
        var held = new TaskCompletionSource<IReadOnlyList<ChatMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Refresh = (_, ct) => { hostToken = ct; return held.Task; };
        using var source = new CancellationTokenSource();
        var third = await Within(windows.ReadWindowAsync("chat-r", Moment, 1, 1, source.Token));
        source.Cancel();
        Check(await Catch(() => third.Refreshed!) is OperationCanceledException, "the wait was not cancelled");
        Check(!hostToken.IsCancellationRequested, "a cancel after the answer reached the host's refresh");
        held.SetResult([]);

        // A window after those is unaffected.
        var okay = new TaskCompletionSource<IReadOnlyList<ChatMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Refresh = (_, _) => okay.Task;
        var proxied = await Within(windows.ReadWindowAsync("chat-r", Moment, 1, 1));
        okay.SetResult(Fresher("chat-r"));
        Check(Json(await Within(proxied.Refreshed!)) == Json(Fresher("chat-r")));
        Console.WriteLine("PASS A window's fresher rows are a second call that waits for them: they arrive as the host had them, a failure arrives as it was, a late cancel ends the wait, and the window itself is never read twice");
    }

    private static async Task RefreshLimitsAsync()
    {
        using var wired = new Wired();
        var fake = wired.Fake;
        var client = wired.Protocol.Client;
        var coming = new TaskCompletionSource<IReadOnlyList<ChatMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Refresh = (_, _) => coming.Task;

        // A token is spent by the first call that names it; one nobody gave, and one already spent, have nothing to
        // say.
        var reply = await Within(client.CallAsync<HistoryWindowParams, HistoryWindowReply>(ProtocolMethods.HistoryWindow, new("chat-t", Moment, 1, 1)));
        Check(reply.Refresh is { Length: > 0 } && Regex.IsMatch(reply.Refresh, "^[0-9a-f]{32}$"), "the token is not an unguessable one");
        var claim = client.CallAsync<WindowRefreshParams, WindowRefreshed>(ProtocolMethods.HistoryWindowRefresh, new(reply.Refresh!));
        coming.SetResult(Fresher("chat-t"));
        Check((await Within(claim)).Messages.Count == 2);
        Check((await Within(client.CallAsync<WindowRefreshParams, WindowRefreshed>(ProtocolMethods.HistoryWindowRefresh, new(reply.Refresh!)))).Messages.Count == 0, "a spent token gave its rows twice");
        Check((await Within(client.CallAsync<WindowRefreshParams, WindowRefreshed>(ProtocolMethods.HistoryWindowRefresh, new("nothing")))).Messages.Count == 0, "an unknown token had something to say");

        // The most a connection holds for clients that never ask: the oldest go, and the newest are kept.
        var never = new TaskCompletionSource<IReadOnlyList<ChatMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Refresh = (_, _) => never.Task;
        var tokens = new List<string>();
        for (var n = 0; n < ProtocolDispatcher.MaxHeldRefreshes + 6; n++)
            tokens.Add((await Within(client.CallAsync<HistoryWindowParams, HistoryWindowReply>(ProtocolMethods.HistoryWindow, new("chat-t", Moment, 1, 1)))).Refresh!);
        never.SetResult(Fresher("chat-t"));
        Check((await Within(client.CallAsync<WindowRefreshParams, WindowRefreshed>(ProtocolMethods.HistoryWindowRefresh, new(tokens[0])))).Messages.Count == 0, "the oldest held refresh was kept past the limit");
        Check((await Within(client.CallAsync<WindowRefreshParams, WindowRefreshed>(ProtocolMethods.HistoryWindowRefresh, new(tokens[^1])))).Messages.Count == 2, "the newest was dropped");

        // A refresh the server never gets answers none after the most it will wait.
        var previous = ProtocolDispatcher.RefreshWait;
        ProtocolDispatcher.RefreshWait = TimeSpan.FromMilliseconds(100);
        try
        {
            fake.Refresh = (_, _) => new TaskCompletionSource<IReadOnlyList<ChatMessage>>().Task;
            var stuck = await Within(client.CallAsync<HistoryWindowParams, HistoryWindowReply>(ProtocolMethods.HistoryWindow, new("chat-t", Moment, 1, 1)));
            var clock = Stopwatch.StartNew();
            Check((await Within(client.CallAsync<WindowRefreshParams, WindowRefreshed>(ProtocolMethods.HistoryWindowRefresh, new(stuck.Refresh!)))).Messages.Count == 0 && clock.Elapsed < TimeSpan.FromSeconds(5), "a refresh that never came held the call");
        }
        finally { ProtocolDispatcher.RefreshWait = previous; }
        Console.WriteLine($"PASS A refresh token is unguessable and spent by its first claim, a connection holds at most {ProtocolDispatcher.MaxHeldRefreshes} for clients that never ask, and one that never comes answers none after its bound");
    }

    // ---- Log lines ----

    private static void LogLines()
    {
        var root = RepositoryRoot();
        string Read(string path) => System.IO.File.ReadAllText(Path.Combine(root, path));
        // These files write fixed words and nothing else: no conversation, person or name can reach a line.
        foreach (var path in new[] { "src/MessageLink.Protocol/TypingFeed.cs", "src/MessageLink.Protocol/TypingProxy.cs", "src/MessageLink.Protocol/ComposerActivityProxy.cs", "src/MessageLink.Protocol/HelperRestartProxy.cs", "src/MessageLink.Protocol/ProtocolDispatcher.Reading.cs", "src/MessageLink.Presentation/Services/PrivateReadingServer.cs" })
            Check(!Regex.IsMatch(Read(path), "(log\\?\\.Invoke|Write)\\(\\$\""), path + " writes an interpolated line");
        Check(Regex.Matches(Read("src/MessageLink.Protocol/TypingFeed.cs"), "Write\\(\"([^\"]*)\"\\)").Select(match => match.Groups[1].Value).Order()
            .SequenceEqual(["protocol typing source ended", "protocol typing source started"]));
        Check(!Read("src/MessageLink.Protocol/ProtocolDispatcher.Reading.cs").Contains("log?.Invoke", StringComparison.Ordinal));
    }

    // ---- No window names a backend ----

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (System.IO.File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    // The backends and routers a window must not name (the window reaches a provider only through a port).
    private static readonly string[] ConcreteBackends =
    [
        "GoogleMessagesBackend", "MessengerBackend", "InstagramBackend", "GoogleVoiceBackend", "GoogleVoiceAccounts", "GoogleMediaBackend",
        "MessagingRouter", "DirectoryRouter", "MediaRouter", "TypingRouter", "CompositeRealtimeFeed", "MessengerKeptHistory",
    ];

    private static string WithoutComments(string source)
    {
        source = Regex.Replace(source, "/\\*.*?\\*/", "", RegexOptions.Singleline);
        return Regex.Replace(source, "//[^\\r\\n]*", "");
    }

    private static void Exit()
    {
        // 1. Every proxy is made from a client and the host's state alone: no constructor takes a port, a router or an
        // object of the host's process.
        var proxies = typeof(ProtocolClient).Assembly.GetExportedTypes().Where(type => type.IsClass && !type.IsAbstract && type.Name.EndsWith("Proxy", StringComparison.Ordinal)).ToList();
        string[] expected =
        [
            "ChatBackendProxy", "ComposerActivityProxy", "DirectoryProxy", "GoogleMessagesAccountProxy", "GoogleVoiceAccountsProxy", "HelperRestartProxy", "ServerDiagnosticsProxy", "ServerShutdownProxy", "InstagramAccountProxy", "KeptHistoryProxy", "MediaProxy", "MessagingProxy",
            "MessengerAccountProxy", "RealtimeFeedProxy", "SearchProxy", "SnoozeProxy", "TypingProxy", "MediaPrepareProxy", "IncomingCardsProxy", "CaughtUpProxy",
            // The shared state, which the client's replica reads and writes through.
            "SharedStateProxy",
            // The server's scheduled sends.
            "ScheduledProxy",
            // A PC's choices taken into the server's shared state once (state.import).
            "StateImportProxy",
            // The server's logs, which the server's owner keeps copies of (protocol 18).
            "ServerLogsProxy",
            // The server's administration and its paired devices, for the server's owner's Manage dialog
            // (protocol 20).
            "ServerAdminProxy", "PairedDevicesProxy",
            // The server's own backup, for the PC's Backup settings (protocol 26).
            "ServerBackupProxy",
            // How the server's notifications to phones stand (protocol 27).
            "PushStatusProxy",
            // Contacts saved through the phone (protocol 29).
            "PhoneContactsProxy",
            // Hermes and the repeats (protocol 31).
            "HermesAccountProxy", "RepeatsProxy",
        ];
        Check(proxies.Select(type => type.Name).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)), "the proxies are: " + string.Join(",", proxies.Select(type => type.Name)));
        var allowed = new[] { typeof(ProtocolClient), typeof(ServerStateCache), typeof(TimeSpan?), typeof(TimeProvider), typeof(Func<MessageAttachment, bool>),
            // A picture the window drafted itself is bytes held by this process, so the media proxy is handed a way to
            // read them.
            typeof(Func<MessageAttachment, byte[]>),
            // A video's still is made by the client of a server that decodes no video, from the clip the proxy reads
            // for it (ClientVideoStills).
            typeof(Func<MessageAttachment, Func<CancellationToken, Task<byte[]>>, CancellationToken, Task<byte[]>>),
            // The client's copies of the server's whole history write a line of counts now and then (protocol 24,
            // HistoryCopies).
            typeof(Action<string>) };
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test");
        foreach (var type in proxies)
        {
            Check(!type.IsGenericTypeDefinition, type.Name + " takes a type argument for an object of the host's process");
            foreach (var constructor in type.GetConstructors())
                foreach (var parameter in constructor.GetParameters())
                {
                    Check(!parameter.Name!.Equals("direct", StringComparison.OrdinalIgnoreCase), $"{type.Name} still takes a direct object");
                    Check(allowed.Contains(parameter.ParameterType), $"{type.Name}({parameter.ParameterType.Name} {parameter.Name}) takes something that is not the client or its state");
                }
            // And each can be made from nothing but a client and the cache.
            var parameters = type.GetConstructors().Single().GetParameters();
            var arguments = parameters.Select(parameter => parameter.ParameterType == typeof(ProtocolClient) ? protocol.Client
                : parameter.ParameterType == typeof(ServerStateCache) ? new ServerStateCache() : (object?)null).ToArray();
            Check(Activator.CreateInstance(type, arguments) is not null, type.Name + " could not be made from a client and a cache");
        }
        // Through the interfaces the window uses: the casts a router's port has are all there.
        Check(typeof(MessagingProxy).GetInterfaces().ToHashSet().IsSupersetOf([typeof(IChatReader), typeof(ILinkPreviewLoader), typeof(IMessageSender), typeof(IReadStateWriter),
            typeof(IAdmittedReadStateWriter), typeof(IMessageActions), typeof(IMessageMutations), typeof(IChatSettingsBackend), typeof(IChatDeletion), typeof(IProviderConnectionState),
            typeof(IMessagePeek), typeof(IHistoryWindowReader)]));

        // 2. No window or view file names a concrete backend. What is left outside it is the composition root and the
        // host-side services that the
        //    app starts: App*.cs (the partial class that registers and wires them), the Windows implementations under Services, and the native probes.
        var app = Path.Combine(RepositoryRoot(), "src", "MessageLink.App");
        var files = Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")).ToList();
        bool Window(string path)
        {
            var relative = Path.GetRelativePath(app, path);
            var name = Path.GetFileName(path);
            return !relative.StartsWith("Services" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !name.StartsWith("App.", StringComparison.Ordinal) && !name.Contains("Probe", StringComparison.Ordinal)
                && name != "App.xaml.cs" && name != "Program.cs";
        }
        var windows = files.Where(Window).ToList();
        Check(windows.Count > 100, "the scan found no window files");
        var named = windows.SelectMany(path => ConcreteBackends.Where(word => Regex.IsMatch(WithoutComments(System.IO.File.ReadAllText(path)), $"\\b{word}\\b")).Select(word => Path.GetFileName(path) + ":" + word)).ToList();
        Check(named.Count == 0, "a window names a concrete backend: " + string.Join(", ", named));
        // The composition root names none either: a client of the server registers proxies and the sample its
        // stand-ins, and no provider runs in the app. The one exception is App.Backup.cs while it remains: the backup
        // read and restored Messenger's history through the backend itself, and it is being removed.
        var wiring = files.Where(path => !Window(path) && Path.GetFileName(path).StartsWith("App", StringComparison.Ordinal) && !path.Contains($"{Path.DirectorySeparatorChar}Services{Path.DirectorySeparatorChar}"))
            .Where(path => ConcreteBackends.Any(word => Regex.IsMatch(WithoutComments(System.IO.File.ReadAllText(path)), $"\\b{word}\\b"))).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        string[] documented = System.IO.File.Exists(Path.Combine(app, "App.Backup.cs")) ? ["App.Backup.cs"] : [];
        Check(wiring.SequenceEqual(documented), "the files outside the windows that name a concrete backend changed: " + string.Join(", ", wiring));
        // The restart table is backend-side (Backends/Services/HelperRestartTargets.cs), and the window reaches it
        // through IHelperRestarter: the server's, or the proxy over host.restartHelper.
        var restartWindow = WithoutComments(System.IO.File.ReadAllText(Path.Combine(app, "MainWindow.HelperRestart.cs")));
        Check(restartWindow.Contains("HelperRestarter", StringComparison.Ordinal) && !restartWindow.Contains("HelperRestartTarget", StringComparison.Ordinal),
            "the window's Restart is not asked of the IHelperRestarter port alone");

        // 3. Under the switch nothing is delegated: the seams hand each proxy the client and the cache, and the host
        // wraps its read-state and typing ports.
        var seams = AppSource.Seams(RepositoryRoot());
        Check(seams.Contains("new MessagingProxy(client, state, log: AppLog.Write)", StringComparison.Ordinal) && seams.Contains("new DirectoryProxy(client, state)", StringComparison.Ordinal)
            && seams.Contains("new MediaProxy(client, state,", StringComparison.Ordinal) && seams.Contains("new SearchProxy(client)", StringComparison.Ordinal)
            && seams.Contains("new TypingProxy(client, state)", StringComparison.Ordinal), "the loopback seams do not hand the reading proxies the client and the cache");
        var hostSource = System.IO.File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server", "ProtocolServer.cs"));
        Check(hostSource.Contains("new PrivateReadingServerReadState(messaging)", StringComparison.Ordinal) && hostSource.Contains("new PrivateReadingServerTyping(options.Typing)", StringComparison.Ordinal)
            && hostSource.Contains("TypingFeed: typingHub", StringComparison.Ordinal), "the loopback host does not wire the reading seams");
        Check(seams.Contains("Typing = new TypingProxy(client, state),", StringComparison.Ordinal) && seams.Contains("ReadState = messaging,", StringComparison.Ordinal)
            && System.IO.File.ReadAllText(Path.Combine(app, "App.xaml.cs")).Contains("new PrivateReadingGate(PortSet(sp).ReadState, PortSet(sp).Typing", StringComparison.Ordinal),
            "the private-reading gate does not wrap the typing proxy under the switch");
        Console.WriteLine($"PASS Offline: all {proxies.Count} proxies are made from a client and the host's state alone, none takes a real object, {windows.Count} window and view files name no concrete backend, and the composition root names none{(documented.Length > 0 ? " but the backup being removed" : "")}");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolReadingChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
