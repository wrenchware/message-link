using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;
using Frames = MessageLink.Protocol.Frames;

// The resumable event feed: the server's EventLog (sequence numbers, epoch, a ring to resume from, one source consumer,
// a bounded queue per reader that becomes a resync instead of a stall), the events.subscribe stream on a connection,
// and the client's IRealtimeFeed over it. Everything runs on synthetic events; no provider or store is touched.
internal static class ProtocolEventChecks
{
    public static async Task RunAsync()
    {
        FrameRules();
        await SequenceAsync();
        await StampsArrivalAsync();
        await ResumeAsync();
        await CannotResumeAsync();
        await RingBoundaryAsync();
        await SlowSubscriberAsync();
        await OneSourceAsync();
        await ConcurrentAppendsAsync();
        await EndingAsync();
        await SourceFailureAsync();
        await WireShapeAsync();
        await WireRulesAsync();
        await WireResumeAsync();
        await WireSlowConnectionAsync();
        await ProxyDeliversAsync();
        await ProxyBackpressureAsync();
        await ProxyResumeAsync();
        await ProxyRedeliversAsync();
        // Once, in memory: it is the feed's own wait, which the transport does not change, and it holds an answer past
        // the default grace.
        if (HarnessIsolation.Passes.Tag is null) await ProxyUnsubscribeGraceAsync();
        await ProxyCancelAsync();
        await ProxyConnectionLostAsync();
        await ProxyOverflowAsync();
        await ProxyResyncKindsAsync();
        LogLines();
        Switch();
    }

    private static RealtimeEvent Full(int n) => new(RealtimeKind.MessageChanged, "chat-" + n, [$"m-{n}", $"m-{n}b"], n % 2 == 0, new DateTimeOffset(2026, 10, 12, 8, 0, n % 60, TimeSpan.Zero),
        "messenger:", ReceiptOnly: n % 3 == 0, SignInOnly: n % 5 == 0, IsHistory: n % 7 == 0);

    // Reads `count` items, each within the patience.
    private static async Task<List<EventItem>> Read(EventSubscription subscription, int count)
    {
        var items = new List<EventItem>();
        using var cancel = new CancellationTokenSource(Patience);
        while (items.Count < count) items.Add(await subscription.ReadAsync(cancel.Token) ?? throw new Exception("the feed ended early"));
        return items;
    }

    // A source the test drives: its events go to whoever runs it, one run at a time.
    private sealed class Source : IRealtimeFeed
    {
        private readonly object gate = new();
        private Func<RealtimeEvent, CancellationToken, Task>? receive;
        private CancellationToken token;
        private TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int runs;
        private volatile bool cancelled;
        public int Runs => Volatile.Read(ref runs);
        public bool Cancelled => cancelled;

        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref runs);
            var thisRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                this.receive = receive;
                token = cancellationToken;
                ended = thisRun;
                started.TrySetResult();
            }
            try { await thisRun.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { cancelled = true; throw; }
            finally { lock (gate) started = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        }

        public async Task Emit(RealtimeEvent change)
        {
            Task ready;
            lock (gate) ready = started.Task;
            await Within(ready);
            await receive!(change, token);
        }

        public async Task Emit(IEnumerable<RealtimeEvent> changes)
        {
            foreach (var change in changes) await Emit(change);
        }

        public void Fail() => ended.TrySetException(new InvalidOperationException("the source failed"));
    }

    // ---- Frames ----

    private static void FrameRules()
    {
        var feed = new EventFrame(7, "epoch-1", EventKinds.Realtime, ProtocolJson.ToElement(Full(1)));
        var text = Frames.Serialize(feed);
        Check(Frames.TryParse(text, out var back, out _) && back is EventFrame { Seq: 7, Epoch: "epoch-1", Kind: "realtime", HasPayload: true });
        Check(!text.Contains("hasPayload", StringComparison.Ordinal), "a derived property was written");
        Check(Frames.Serialize(new EventFrame(0, "e", EventKinds.Resync)) == "{\"t\":\"event\",\"seq\":0,\"epoch\":\"e\",\"kind\":\"resync\"}");
        foreach (var broken in new[]
        {
            "{\"t\":\"event\",\"seq\":-1,\"epoch\":\"e\",\"kind\":\"resync\"}",
            "{\"t\":\"event\",\"seq\":1,\"epoch\":\"\",\"kind\":\"resync\"}",
            "{\"t\":\"event\",\"seq\":1,\"kind\":\"resync\"}",
            "{\"t\":\"event\",\"seq\":1,\"epoch\":\"e\"}",
            "{\"t\":\"event\",\"epoch\":\"e\",\"kind\":\"resync\"}".Replace("\"epoch\"", "\"epoc\""),
        })
            Check(!Frames.TryParse(broken, out _, out var error) && error!.Code == ProtocolErrorCodes.InvalidRequest, broken);
        Console.WriteLine("PASS An event frame carries a sequence number, an epoch, a kind and an optional payload, and one missing any of the first three is refused");
    }

    // ---- EventLog ----

    private static async Task SequenceAsync()
    {
        var source = new Source();
        using var log = new EventLog(source);
        Check(log.Epoch.Length == 32 && Regex.IsMatch(log.Epoch, "^[0-9a-f]{32}$") && new EventLog(source).Epoch != log.Epoch, "an epoch is a new GUID for each log");
        Check(log.Head == 0 && log.SourceRuns == 0, "nothing runs before the first reader");
        using var reader = log.Subscribe();
        Check(reader.Resync && reader.Epoch == log.Epoch && reader.Head == 0);
        await Until(() => log.SourceRuns == 1, "the source starting");
        var sent = Enumerable.Range(1, 6).Select(Full).ToArray();
        await source.Emit(sent);
        var items = await Read(reader, 7);
        Check(items[0] is { IsResync: true, Seq: 0 }, "a first subscription starts with a resync");
        Check(items.Skip(1).Select(item => item.Seq).SequenceEqual([1L, 2, 3, 4, 5, 6]), "sequence numbers count from 1 without gaps");
        Check(items.Skip(1).Zip(sent).All(pair => Json(pair.First.Event) == Json(pair.Second)), "the events are the source's, unchanged");
        Check(log.Head == 6 && log.Held == 6);
        Console.WriteLine("PASS Every event the source produces gets the next sequence number under one epoch, and a first subscription starts with a resync at the head");
    }

    // A client judges a replayed message by when the server had it (NotificationObserver), so every event in the log says
    // when that was. A source that already said keeps its own time.
    private static async Task StampsArrivalAsync()
    {
        var source = new Source();
        using var log = new EventLog(source);
        using var reader = log.Subscribe();
        await Until(() => log.SourceRuns == 1);
        var before = DateTimeOffset.UtcNow;
        await source.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, "chat-1", ["m-1"], true));
        await source.Emit(Full(2));
        var items = await Read(reader, 3);
        Check(items[1].Event?.ReceivedAt is { } stamped && stamped >= before && stamped <= DateTimeOffset.UtcNow, "an event with no time is given the server's");
        Check(Json(items[2].Event) == Json(Full(2)), "an event that has a time keeps it");
        Console.WriteLine("PASS Every event in the log says when the server received it, and a source's own time is kept");
    }

    private static async Task ResumeAsync()
    {
        var source = new Source();
        using var log = new EventLog(source);
        using var first = log.Subscribe();
        await Until(() => log.SourceRuns == 1);
        await source.Emit(Enumerable.Range(1, 10).Select(Full));
        await Read(first, 11);

        // From the middle: exactly what was missed, in order, then live events.
        using var resumed = log.Subscribe(6, log.Epoch);
        Check(!resumed.Resync && resumed.Head == 10);
        await source.Emit(Full(11));
        var items = await Read(resumed, 5);
        Check(items.Select(item => item.Seq).SequenceEqual([7L, 8, 9, 10, 11]) && items.All(item => !item.IsResync), "the replay is every later event, then the live one");
        Check(Enumerable.Range(7, 5).Zip(items).All(pair => Json(pair.Second.Event) == Json(Full(pair.First))), "the replayed events are the originals");

        // From the head: nothing to replay, the next event is the next one.
        using var current = log.Subscribe(11, log.Epoch);
        Check(!current.Resync);
        await source.Emit(Full(12));
        Check((await Read(current, 1)).Single() is { Seq: 12, IsResync: false });
        // From before anything: the log starts at 0, so 0 is a position it holds.
        using var empty = new EventLog(new Source());
        using var fromStart = empty.Subscribe(0, empty.Epoch);
        Check(!fromStart.Resync);
        Console.WriteLine("PASS A reader that gives the epoch and the last sequence number it saw is handed exactly the later events and then live ones, with no resync");
    }

    private static async Task CannotResumeAsync()
    {
        var source = new Source();
        using var log = new EventLog(source);
        using var seed = log.Subscribe();
        await Until(() => log.SourceRuns == 1);
        await source.Emit(Enumerable.Range(1, 5).Select(Full));
        await Read(seed, 6);

        foreach (var (since, epoch, why) in new (long?, string?, string)[]
        {
            (null, null, "a first subscription"), (null, log.Epoch, "an epoch without a position"), (3, null, "a position without an epoch"),
            (3, "another-epoch", "another epoch"), (long.MaxValue, log.Epoch, "a position the host never reached"), (-1, log.Epoch, "a negative position"),
        })
        {
            using var reader = log.Subscribe(since, epoch);
            Check(reader.Resync, why + " is not resumable");
            await source.Emit(Full(100));
            var items = await Read(reader, 2);
            // The resync names the position after which events continue, and the live event follows it.
            Check(items[0] is { IsResync: true } && items[0].Seq == reader.Head && items[1].Seq == reader.Head + 1 && !items[1].IsResync, why + ": " + string.Join(",", items.Select(item => item.Seq)));
            // Put the head back for the next case by reading it from the seed subscription.
            await Read(seed, 1);
        }
        Console.WriteLine("PASS A first subscription, another epoch, a missing or impossible position are each answered with a resync at the head and then live events");
    }

    private static async Task RingBoundaryAsync()
    {
        var source = new Source();
        using var log = new EventLog(source, capacity: 8);
        using var seed = log.Subscribe();
        await Until(() => log.SourceRuns == 1);
        await source.Emit(Enumerable.Range(1, 20).Select(Full));
        Check(log.Head == 20 && log.Held == 8, "the ring keeps the last 8");
        // Held: 13..20. A reader that last saw 12 needs 13 onwards: still there. One that saw 11 needs 12: gone.
        using var edge = log.Subscribe(12, log.Epoch);
        Check(!edge.Resync && edge.Head == 20);
        Check((await Read(edge, 8)).Select(item => item.Seq).SequenceEqual(Enumerable.Range(13, 8).Select(n => (long)n)), "the oldest held event is replayed");
        using var aged = log.Subscribe(11, log.Epoch);
        Check(aged.Resync, "a position older than the ring is a resync");
        Check((await Read(aged, 1)).Single() is { IsResync: true, Seq: 20 });
        using var long_ago = log.Subscribe(1, log.Epoch);
        Check(long_ago.Resync);
        Console.WriteLine("PASS A reader whose position has aged out of the ring is handed a resync, and one at the oldest edge is still replayed in full");
    }

    private static async Task SlowSubscriberAsync()
    {
        var lines = new List<string>();
        var source = new Source();
        using var log = new EventLog(source, subscriberQueue: 4, log: line => { lock (lines) lines.Add(line); });
        using var steady = log.Subscribe();
        using var slow = log.Subscribe();
        await Until(() => log.SourceRuns == 1);
        await Read(steady, 1);
        // The steady reader keeps up with every event; the slow one never reads. Appending never waits for either.
        var clock = Stopwatch.StartNew();
        for (var n = 1; n <= 30; n++)
        {
            await source.Emit(Full(n));
            Check((await Read(steady, 1)).Single() is { IsResync: false } item && item.Seq == n, "the reader that keeps up lost an event or got a resync");
        }
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), "a stalled reader slowed the host");
        Check(log.SubscriberCount == 2 && log.Head == 30);
        Check(log.Overflows > 0, "the slow reader's queue never overflowed");
        // What the slow reader finds: a resync first, then only newer events in order, the newest last.
        var items = new List<EventItem>();
        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
        {
            try { while (true) items.Add(await slow.ReadAsync(cancel.Token) ?? throw new Exception("ended")); }
            catch (OperationCanceledException) { }
        }
        Check(items[0].IsResync, "the first thing a reader that fell behind gets is a resync");
        Check(items.Select(item => item.Seq).SequenceEqual(items.Select(item => item.Seq).Order()) && items.Select(item => item.Seq).Distinct().Count() == items.Count, "out of order");
        Check(items.Skip(1).All(item => item.Seq > items[0].Seq || item.IsResync), "an event older than the resync followed it");
        Check(items[^1].Seq == 30 && items.Count <= 6, "the newest event arrives and the queue stayed bounded: " + items.Count);
        lock (lines) Check(lines.Count == log.Overflows && lines.All(line => Regex.IsMatch(line, "^protocol events subscriber overflow dropped=\\d+ action=resync$")), string.Join("|", lines));
        Console.WriteLine($"PASS A reader that stops reading gets a resync and then the newest events, costs the host nothing, and leaves the reader that keeps up untouched ({log.Overflows} overflows, one fixed log line each)");
    }

    private static async Task OneSourceAsync()
    {
        var source = new Source();
        using var log = new EventLog(source);
        var readers = Enumerable.Range(0, 5).Select(_ => log.Subscribe()).ToArray();
        await Until(() => log.SourceRuns == 1);
        await source.Emit(Enumerable.Range(1, 8).Select(Full));
        foreach (var reader in readers)
        {
            var items = await Read(reader, 9);
            Check(items.Skip(1).Select(item => item.Seq).SequenceEqual(Enumerable.Range(1, 8).Select(n => (long)n)), "a reader missed an event another one had");
        }
        // Fixed: nothing signals that the source was not run a second time.
        await Task.Delay(50);
        Check(log.SourceRuns == 1 && source.Runs == 1 && log.SubscriberCount == 5, "the source is run once however many readers there are");
        // A reader that comes and goes does not start it again.
        readers[0].Dispose();
        using (var late = log.Subscribe(8, log.Epoch)) Check(!late.Resync);
        Check(source.Runs == 1);
        foreach (var reader in readers) reader.Dispose();
        Console.WriteLine("PASS The host runs the source feed once, and every one of five readers gets every event instead of a share of them");
    }

    private static async Task ConcurrentAppendsAsync()
    {
        const int threads = 4, each = 500;
        var log = new EventLog(new Source(), capacity: 8192, subscriberQueue: 8192);
        using var reader = log.Subscribe();
        await Task.WhenAll(Enumerable.Range(0, threads).Select(t => Task.Run(() =>
        {
            for (var n = 0; n < each; n++) log.Append(Full(t * each + n));
        })));
        var items = await Read(reader, threads * each + 1);
        Check(items.Skip(1).Select(item => item.Seq).SequenceEqual(Enumerable.Range(1, threads * each).Select(n => (long)n)), "concurrent appends were given a number twice or out of order");
        Check(items.Skip(1).Select(item => item.Event!.ChatId).Distinct().Count() == threads * each, "an event was lost or doubled");
        log.Dispose();
        Console.WriteLine("PASS Events appended from several threads at once get dense, unique sequence numbers and reach a reader in that order");
    }

    private static async Task EndingAsync()
    {
        var source = new Source();
        var log = new EventLog(source);
        var kept = log.Subscribe();
        var gone = log.Subscribe();
        await Until(() => log.SourceRuns == 1);
        await source.Emit(Full(1));
        gone.Dispose();
        Check(log.SubscriberCount == 1);
        await source.Emit(Full(2));
        // A disposed reader reads what it was already holding, then the end.
        Check((await Read(kept, 3)).Select(item => item.Seq).SequenceEqual([0L, 1, 2]));
        Check(await gone.ReadAsync() is { IsResync: true } && await gone.ReadAsync() is { Seq: 1 } && await gone.ReadAsync() is null, "a stopped feed still holds what it had, then ends");
        gone.Dispose();
        log.Dispose();
        Check(await kept.ReadAsync() is null, "disposing the log ends every feed");
        Check(source.Cancelled, "disposing the log stops the source");
        Check(log.Append(Full(3)) == 2 && log.SubscriberCount == 0, "a disposed log takes no more");
        Check(await Catch(() => Task.FromResult(log.Subscribe())) is ObjectDisposedException);
        log.Dispose();
        Console.WriteLine("PASS A stopped reader keeps what it held and then ends, and disposing the log ends every feed and stops the source");
    }

    private static async Task SourceFailureAsync()
    {
        var source = new Source();
        using var log = new EventLog(source) { RetryDelay = TimeSpan.FromMilliseconds(20) };
        using var reader = log.Subscribe();
        await Until(() => log.SourceRuns == 1);
        await source.Emit(Full(1));
        source.Fail();
        // The readers hear what the composite would have said for a provider that failed, then a resync once the source
        // is back.
        var items = await Read(reader, 4);
        Check(items[2].Event is { Kind: RealtimeKind.Disconnected, Scope: null } && items[3] is { Event.Kind: RealtimeKind.ResyncRequired }, string.Join(",", items.Select(item => item.Event?.Kind.ToString() ?? "resync")));
        await Until(() => log.SourceRuns == 2, "the source running again");
        await source.Emit(Full(2));
        Check((await Read(reader, 1)).Single() is { Seq: 4, Event.ChatId: "chat-2" });
        Console.WriteLine("PASS A source that ends is a disconnect for the readers, then runs again after a pause with a resync, and its events keep their numbering");
    }

    // ---- The stream on a connection ----

    private sealed class Peer : IDisposable
    {
        private readonly IFrameChannel wire;
        public ProtocolDispatcher Dispatcher { get; }
        public List<string> Log { get; } = [];

        public Peer(EventLog? log, Func<IFrameChannel, IFrameChannel>? wrap = null)
        {
            // A bare dispatcher over one event log: the log's subscription on the wire is checked alone.
            var (client, server) = ProtocolRig.CreatePair();
            wire = client;
            Dispatcher = new ProtocolDispatcher(wrap is null ? server : wrap(server), new ProtocolServices(Events: log), "9.9.9", log: line => { lock (Log) Log.Add(line); });
            _ = Dispatcher.Start();
        }

        public Task SendAsync(Frame frame) => wire.SendAsync(Frames.Serialize(frame)).AsTask();
        public Task SendAsync(string text) => wire.SendAsync(text).AsTask();
        public async Task<string> NextTextAsync() => await Within(wire.Incoming.ReadAsync().AsTask());
        public async Task<Frame> NextAsync()
        {
            var text = await NextTextAsync();
            Check(Frames.TryParse(text, out var frame, out _), "the host wrote a frame it cannot read back: " + text);
            return frame!;
        }
        public async Task<bool> SilentAsync(int milliseconds = 150)
        {
            await Task.Delay(milliseconds);
            return !wire.Incoming.TryPeek(out _);
        }
        public async Task HelloAsync() { await SendAsync(new HelloFrame(ProtocolVersion.Minimum, "1.0.0")); Check(await NextAsync() is HelloFrame { Error: null }); }
        public async Task<ResponseFrame> AskAsync(string id, string method, string? parameters = null)
        {
            await SendAsync(parameters is null ? $"{{\"t\":\"req\",\"id\":\"{id}\",\"method\":\"{method}\"}}" : $"{{\"t\":\"req\",\"id\":\"{id}\",\"method\":\"{method}\",\"params\":{parameters}}}");
            return await NextAsync() as ResponseFrame ?? throw new Exception("expected a response");
        }
        public async Task<EventFrame> NextEventAsync() => await NextAsync() as EventFrame ?? throw new Exception("expected an event");
        public void Dispose() => wire.Close();
    }

    private static async Task WireShapeAsync()
    {
        var source = new Source();
        using var log = new EventLog(source, epoch: "epoch-test");
        using var peer = new Peer(log);
        await peer.HelloAsync();
        // The answer comes first, then the resync, then live events.
        var answer = await peer.AskAsync("s1", ProtocolMethods.EventsSubscribe);
        Check(answer.Error is null && Frames.Serialize(answer) == "{\"t\":\"res\",\"id\":\"s1\",\"result\":{\"epoch\":\"epoch-test\",\"head\":0,\"resync\":true}}", Frames.Serialize(answer));
        var resync = await peer.NextTextAsync();
        Check(resync == "{\"t\":\"event\",\"seq\":0,\"epoch\":\"epoch-test\",\"kind\":\"resync\"}", resync);
        await source.Emit(new RealtimeEvent(RealtimeKind.ChatChanged, null, ["chat-1"], null, new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.Zero), "messenger:"));
        var live = await peer.NextTextAsync();
        Check(live == "{\"t\":\"event\",\"seq\":1,\"epoch\":\"epoch-test\",\"kind\":\"realtime\",\"payload\":{\"kind\":\"chatChanged\",\"ids\":[\"chat-1\"],\"receivedAt\":\"2026-10-12T08:00:00+00:00\",\"scope\":\"messenger:\",\"receiptOnly\":false,\"signInOnly\":false,\"isHistory\":false}}", live);
        var rich = Full(4);
        await source.Emit(rich);
        var frame = await peer.NextEventAsync();
        Check(frame is { Seq: 2, Epoch: "epoch-test", Kind: EventKinds.Realtime } && Json(frame.Payload.Deserialize<RealtimeEvent>(ProtocolJson.Options)) == Json(rich));
        // The payload is the event as it is: ids and flags, never the message.
        Check(frame.Payload.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(["chatId", "ids", "isHistory", "isNewMessage", "kind", "receiptOnly", "receivedAt", "scope", "signInOnly"]));
        Console.WriteLine("PASS events.subscribe answers with the epoch, head and resync flag, then the feed arrives as event frames: a resync at the head, then each realtime event with its payload");
    }

    private static async Task WireRulesAsync()
    {
        var source = new Source();
        using var log = new EventLog(source);
        using var peer = new Peer(log);
        // Before hello, like every request.
        var early = await peer.AskAsync("e0", ProtocolMethods.EventsSubscribe);
        Check(early.Error?.Code == ProtocolErrorCodes.InvalidRequest);
        await peer.HelloAsync();
        Check(log.SubscriberCount == 0);
        // Params that are not the shape.
        foreach (var bad in new[] { "{\"since\":\"x\"}", "{\"since\":1.5}", "{\"epoch\":3}", "{\"since\":[1]}" })
            Check((await peer.AskAsync("b" + bad.Length, ProtocolMethods.EventsSubscribe, bad)).Error?.Code == ProtocolErrorCodes.InvalidRequest, bad);
        Check(log.SubscriberCount == 0, "a refused subscription left a reader behind");
        // Unsubscribing with nothing to end is fine.
        Check((await peer.AskAsync("u0", ProtocolMethods.EventsUnsubscribe)).Error is null);
        // A subscription replaces the connection's earlier one; frames of the old feed do not follow the new answer.
        Check((await peer.AskAsync("s1", ProtocolMethods.EventsSubscribe)).ResultAs<EventsSubscribed>()!.Resync);
        Check((await peer.NextEventAsync()).Kind == EventKinds.Resync);
        var second = await peer.AskAsync("s2", ProtocolMethods.EventsSubscribe);
        Check(second.Error is null && log.SubscriberCount == 1, "a second subscription on a connection replaces the first");
        Check((await peer.NextEventAsync()).Kind == EventKinds.Resync);
        await Until(() => log.SourceRuns == 1);
        await source.Emit(Full(1));
        Check((await peer.NextEventAsync()).Seq == 1 && await peer.SilentAsync(), "the replaced feed duplicated an event");
        // Unsubscribing ends the feed, and nothing follows its answer.
        Check((await peer.AskAsync("u1", ProtocolMethods.EventsUnsubscribe)).Error is null && log.SubscriberCount == 0);
        await source.Emit(Full(2));
        Check(await peer.SilentAsync(), "an event arrived after unsubscribing");
        // Closing the connection ends the feed.
        Check((await peer.AskAsync("s3", ProtocolMethods.EventsSubscribe)).Error is null);
        Check(log.SubscriberCount == 1);
        peer.Dispose();
        await Until(() => log.SubscriberCount == 0, "the feed ending with its connection");
        // A server with no log says so.
        using var bare = new Peer(null);
        await bare.HelloAsync();
        Check((await bare.AskAsync("n1", ProtocolMethods.EventsSubscribe)).Error?.Code == ProtocolErrorCodes.NotSupported);
        Check(ProtocolDispatcher.Mismatches().Count == 0 && ProtocolDispatcher.Methods.Contains(ProtocolMethods.EventsSubscribe) && ProtocolDispatcher.Methods.Contains(ProtocolMethods.EventsUnsubscribe));
        Console.WriteLine("PASS The feed follows its answer, is refused before hello and for bad params, is replaced by a second subscription, and ends on unsubscribe or when the connection closes");
    }

    private static async Task WireResumeAsync()
    {
        var source = new Source();
        using var log = new EventLog(source);
        using (var peer = new Peer(log))
        {
            await peer.HelloAsync();
            await peer.AskAsync("s1", ProtocolMethods.EventsSubscribe);
            await peer.NextEventAsync();
            await Until(() => log.SourceRuns == 1);
            await source.Emit(Enumerable.Range(1, 3).Select(Full));
            for (var n = 0; n < 3; n++) await peer.NextEventAsync();
        }
        await Until(() => log.SubscriberCount == 0);
        await source.Emit(Enumerable.Range(4, 3).Select(Full));
        // A new connection to the same server resumes at 2 and is told what it missed, in order, after the answer.
        using var again = new Peer(log);
        await again.HelloAsync();
        var answer = await again.AskAsync("s2", ProtocolMethods.EventsSubscribe, $"{{\"since\":2,\"epoch\":\"{log.Epoch}\"}}");
        var subscribed = answer.ResultAs<EventsSubscribed>()!;
        Check(subscribed is { Resync: false, Head: 6 } && subscribed.Epoch == log.Epoch);
        var replay = new List<EventFrame>();
        for (var n = 0; n < 4; n++) replay.Add(await again.NextEventAsync());
        Check(replay.Select(frame => frame.Seq).SequenceEqual([3L, 4, 5, 6]) && replay.All(frame => frame.Kind == EventKinds.Realtime && frame.Epoch == log.Epoch));
        await source.Emit(Full(7));
        Check((await again.NextEventAsync()).Seq == 7 && await again.SilentAsync());
        // Another epoch is a resync.
        using var other = new Peer(log);
        await other.HelloAsync();
        var refused = (await other.AskAsync("s3", ProtocolMethods.EventsSubscribe, "{\"since\":2,\"epoch\":\"not-this-run\"}")).ResultAs<EventsSubscribed>()!;
        Check(refused.Resync && (await other.NextEventAsync()) is { Kind: EventKinds.Resync, Seq: 7 });
        Console.WriteLine("PASS A new connection that names the epoch and last sequence number is replayed what it missed after the answer, in order, then live; another epoch gets a resync");
    }

    // Holds back everything the server writes once told to, as a connection that has stopped reading would.
    private sealed class Gated(IFrameChannel inner) : IFrameChannel
    {
        private readonly TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Hold;
        public ChannelReader<string> Incoming => inner.Incoming;
        public async ValueTask SendAsync(string frame, CancellationToken cancellationToken = default)
        {
            if (Hold) await open.Task.WaitAsync(cancellationToken);
            await inner.SendAsync(frame, cancellationToken);
        }
        public void Release() => open.TrySetResult();
        public void Close() => inner.Close();
    }

    // The host's end of a connection whose server is too busy to take the client's unsubscribe yet: that frame, and
    // everything after it, reaches the dispatcher only once the check releases it. It counts subscribes the client sent
    // meanwhile.
    private sealed class UnsubscribeHeld : IFrameChannel
    {
        private readonly IFrameChannel inner;
        private readonly Channel<string> seen = Channel.CreateUnbounded<string>(), passed = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? held;
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SubscribedWhileHeld;

        public UnsubscribeHeld(IFrameChannel inner)
        {
            this.inner = inner;
            _ = ReadAsync();
            _ = PassAsync();
        }

        public ChannelReader<string> Incoming => passed.Reader;
        public ValueTask SendAsync(string frame, CancellationToken cancellationToken = default) => inner.SendAsync(frame, cancellationToken);
        public void Close() => inner.Close();
        public void Release() => release.TrySetResult();

        private async Task ReadAsync()
        {
            await foreach (var text in inner.Incoming.ReadAllAsync())
            {
                Frames.TryParse(text, out var frame, out _);
                if (frame is RequestFrame { Method: ProtocolMethods.EventsUnsubscribe } && held is null) { held = text; Arrived.TrySetResult(); }
                else if (frame is RequestFrame { Method: ProtocolMethods.EventsSubscribe } && held is not null && !release.Task.IsCompleted) Interlocked.Increment(ref SubscribedWhileHeld);
                await seen.Writer.WriteAsync(text);
            }
            seen.Writer.TryComplete();
        }

        private async Task PassAsync()
        {
            await foreach (var text in seen.Reader.ReadAllAsync())
            {
                if (ReferenceEquals(text, held)) await release.Task;
                await passed.Writer.WriteAsync(text);
            }
            passed.Writer.TryComplete();
        }
    }

    // A feed whose handling failed waits for the server to take its unsubscribe, as long as its grace says, before it
    // subscribes again: the host serves each request on its own task, so a subscribe sent first could be undone by the
    // unsubscribe it serves after it. The checks set the grace long, so a loaded PC's slow answer never starts the next
    // subscription early. (Past the grace the client still waits its cancel grace for the answer; this check shortens
    // that, as a server that answers the cancel at once would.)
    private static async Task ProxyUnsubscribeGraceAsync()
    {
        var source = new Source();
        using var log = new EventLog(source);
        // A bare dispatcher over one event log: the log's subscription on the wire is checked alone.
        var (clientWire, hostWire) = LoopbackChannel.CreatePair();
        var host = new UnsubscribeHeld(hostWire);
        _ = new ProtocolDispatcher(host, new ProtocolServices(Events: log), "9.9.9").Start();
        using var client = new ProtocolClient(clientWire, "test");
        var feed = new RealtimeFeedProxy(client) { RetryDelay = TimeSpan.FromMilliseconds(20), UnsubscribeGrace = Patience };
        var receiver = new Receiver();
        var failed = false;
        receiver.Before = (change, _) =>
        {
            if (change.ChatId == "chat-1" && !failed) { failed = true; throw new InvalidOperationException("handling failed"); }
            return Task.CompletedTask;
        };
        var cancelGrace = ProtocolClient.CancelGrace;
        ProtocolClient.CancelGrace = TimeSpan.FromMilliseconds(100);
        try
        {
            using var stop = new CancellationTokenSource();
            var running = feed.RunAsync(receiver.Receive, stop.Token);
            await Until(() => receiver.Count == 1, "the opening resync");
            await source.Emit(Full(1));
            await Within(host.Arrived.Task, "the unsubscribe reaching the host");
            // Held past the grace a feed starts with: a fixed wait, since a feed giving up sends nothing to wait for.
            await Task.Delay(TimeSpan.FromSeconds(3));
            host.Release();
            await Until(() => receiver.Received.Count(change => change.ChatId == "chat-1") == 1, "the failed event delivered again");
            Check(host.SubscribedWhileHeld == 0, "the feed subscribed again while its unsubscribe was still on its way");
            stop.Cancel();
            await Within(running);
        }
        finally { ProtocolClient.CancelGrace = cancelGrace; }
        Console.WriteLine("PASS A feed whose handling failed subscribes again only once the server has taken its unsubscribe, however long that takes within its grace");
    }

    private static async Task WireSlowConnectionAsync()
    {
        var source = new Source();
        using var log = new EventLog(source, subscriberQueue: 4);
        Gated? gate = null;
        using var slow = new Peer(log, wire => gate = new Gated(wire));
        using var fast = new Peer(log);
        foreach (var peer in new[] { slow, fast })
        {
            await peer.HelloAsync();
            await peer.AskAsync("s", ProtocolMethods.EventsSubscribe);
            Check((await peer.NextEventAsync()).Kind == EventKinds.Resync);
        }
        await Until(() => log.SourceRuns == 1);
        gate!.Hold = true;
        var clock = Stopwatch.StartNew();
        for (var n = 1; n <= 40; n++)
        {
            await source.Emit(Full(n));
            Check((await fast.NextEventAsync()).Seq == n, "the connection that keeps up fell behind");
        }
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), "a connection that stopped reading slowed the host");
        Check(log.Overflows > 0 && log.Head == 40);
        gate.Release();
        // The stalled connection now gets: the one frame that was in flight, then a resync, then only newer events,
        // ending at the newest.
        var frames = new List<EventFrame>();
        while (frames.Count == 0 || frames[^1].Seq < 40) frames.Add(await slow.NextEventAsync());
        Check(frames.Any(frame => frame.Kind == EventKinds.Resync), "the connection that fell behind was never told");
        Check(frames.Select(frame => frame.Seq).SequenceEqual(frames.Select(frame => frame.Seq).Order()), "frames out of order");
        var lastResync = frames.FindLastIndex(frame => frame.Kind == EventKinds.Resync);
        Check(frames.Skip(lastResync + 1).All(frame => frame.Kind == EventKinds.Realtime && frame.Seq > frames[lastResync].Seq), "an event older than the resync followed it");
        Check(frames.Count <= 8, "the stalled connection's backlog was not bounded: " + frames.Count);
        Console.WriteLine($"PASS A connection that stops reading is handed a resync and the newest events when it resumes, while the host and the other connection never wait ({frames.Count} frames instead of 40)");
    }

    // ---- The client's feed ----

    private sealed class Rig : IDisposable
    {
        public Source Source { get; } = new();
        public EventLog Log { get; }
        public LoopbackProtocol Protocol { get; }
        public RealtimeFeedProxy Feed { get; }
        public List<string> Lines { get; } = [];

        public Rig(int capacity = EventLog.DefaultCapacity, int subscriberQueue = EventLog.DefaultSubscriberQueue)
        {
            Log = new EventLog(Source, capacity, subscriberQueue, line => { lock (Lines) Lines.Add(line); });
            Protocol = ProtocolRig.Start(new ProtocolServices(Events: Log), "0.0.0-test", line => { lock (Lines) Lines.Add(line); });
            Feed = new RealtimeFeedProxy(Protocol.Client) { RetryDelay = TimeSpan.FromMilliseconds(20), UnsubscribeGrace = Patience };
        }

        public void Dispose()
        {
            Protocol.Dispose();
            Log.Dispose();
        }
    }

    private sealed class Receiver
    {
        private readonly object gate = new();
        private readonly List<RealtimeEvent> received = [];
        public Func<RealtimeEvent, CancellationToken, Task>? Before;
        public IReadOnlyList<RealtimeEvent> Received { get { lock (gate) return [.. received]; } }
        public int Count { get { lock (gate) return received.Count; } }
        public async Task Receive(RealtimeEvent change, CancellationToken cancellationToken)
        {
            if (Before is { } before) await before(change, cancellationToken);
            lock (gate) received.Add(change);
        }
    }

    private static async Task ProxyDeliversAsync()
    {
        using var rig = new Rig();
        var receiver = new Receiver();
        using var stop = new CancellationTokenSource();
        var running = rig.Feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => receiver.Count == 1, "the opening resync");
        Check(receiver.Received[0] is { Kind: RealtimeKind.ResyncRequired, Scope: null }, "a first subscription arrives as a resync request");
        var sent = Enumerable.Range(1, 25).Select(Full).Concat([
            new RealtimeEvent(RealtimeKind.Connected, Scope: "messenger:"), new RealtimeEvent(RealtimeKind.AuthenticationRequired, Scope: "google-direct:", SignInOnly: true),
            new RealtimeEvent(RealtimeKind.ChatDeleted, null, ["chat-9"], ReceivedAt: new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.Zero)),
            new RealtimeEvent(RealtimeKind.ResyncRequired, Scope: "instagram:")]).ToArray();
        await rig.Source.Emit(sent);
        await Until(() => receiver.Count == sent.Length + 1 && rig.Feed.Position.Since == sent.Length, "the events arriving");
        var got = receiver.Received.Skip(1).ToArray();
        // One the source sent with no time arrives with the server's (StampsArrivalAsync); the rest is the event as sent.
        Check(got.Length == sent.Length && got.Zip(sent).All(pair => pair.First.ReceivedAt is not null &&
            Json(pair.Second.ReceivedAt is null ? pair.First with { ReceivedAt = null } : pair.First) == Json(pair.Second)), "an event differs after the transport");
        Check(Regex.IsMatch(Json(got[0]), "\"scope\":\"messenger:\"") && got[^2].Ids!.SequenceEqual(["chat-9"]) && got[^4].Kind == RealtimeKind.Connected && got[^1] is { Kind: RealtimeKind.ResyncRequired, Scope: "instagram:" });
        Check(rig.Feed.Position.Epoch == rig.Log.Epoch, "the feed remembers where it is");
        stop.Cancel();
        await Within(running);
        Console.WriteLine($"PASS The client's feed delivers a first-subscription resync as ResyncRequired and then {sent.Length} events in order, JSON-equal to the source's, remembering the last epoch and sequence number");
    }

    private static async Task ProxyBackpressureAsync()
    {
        using var rig = new Rig();
        var receiver = new Receiver();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Before = async (change, ct) =>
        {
            if (change.ChatId != "chat-1") return;
            entered.TrySetResult();
            await hold.Task.WaitAsync(ct);
        };
        using var stop = new CancellationTokenSource();
        var running = rig.Feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => receiver.Count == 1);
        await rig.Source.Emit(Enumerable.Range(1, 30).Select(Full));
        await Within(entered.Task);
        // While the first event is still being handled, nothing else is handed over, however much has arrived.
        await Until(() => rig.Log.Head == 30);
        // Fixed: nothing signals that the feed did not hand over the next event.
        await Task.Delay(200);
        Check(receiver.Count == 1, "the next event was delivered before the previous one finished");
        Check(rig.Feed.Position.Since == 0, "an event counted as seen before it was handled");
        hold.SetResult();
        await Until(() => receiver.Count == 31, "the held events being delivered");
        Check(receiver.Received.Skip(1).Select(change => change.ChatId).SequenceEqual(Enumerable.Range(1, 30).Select(n => "chat-" + n)), "events were lost or reordered behind a slow receiver");
        Check(receiver.Received.Count(change => change.Kind == RealtimeKind.ResyncRequired) == 1, "a slow receiver within the ring was sent to resync");
        stop.Cancel();
        await Within(running);
        Console.WriteLine("PASS A slow receiver delays the next delivery and nothing is lost or resynced while the backlog stays within the ring");
    }

    private static async Task ProxyResumeAsync()
    {
        using var rig = new Rig();
        var first = new Receiver();
        using (var stop = new CancellationTokenSource())
        {
            var running = rig.Feed.RunAsync(first.Receive, stop.Token);
            await Until(() => first.Count == 1);
            await rig.Source.Emit(Enumerable.Range(1, 5).Select(Full));
            await Until(() => first.Count == 6);
            stop.Cancel();
            await Within(running);
        }
        Check(rig.Log.SubscriberCount == 0, "cancelling left the reader on the host");
        // Events while no one is subscribed.
        await rig.Source.Emit(Enumerable.Range(6, 4).Select(Full));
        // The same client subscribes again: it resumes where it stopped, with no resync, and gets what it missed.
        var second = new Receiver();
        using var stop2 = new CancellationTokenSource();
        var running2 = rig.Feed.RunAsync(second.Receive, stop2.Token);
        await Until(() => second.Count == 4, "the missed events being replayed");
        await rig.Source.Emit(Full(10));
        await Until(() => second.Count == 5);
        Check(second.Received.Select(change => change.ChatId).SequenceEqual(Enumerable.Range(6, 5).Select(n => "chat-" + n)), "the second run did not resume exactly");
        Check(second.Received.All(change => change.Kind != RealtimeKind.ResyncRequired), "a resumable subscription was sent to resync");
        lock (rig.Lines) Check(rig.Lines.Count(line => line == "protocol events subscribed resync=true") == 1 && rig.Lines.Count(line => line == "protocol events subscribed resync=false") == 1, string.Join("|", rig.Lines));
        stop2.Cancel();
        await Within(running2);
        Console.WriteLine("PASS A feed started again on the same client resumes from the last epoch and sequence number it handled, without a resync, and is replayed what it missed");
    }

    private static async Task ProxyRedeliversAsync()
    {
        using var rig = new Rig();
        var receiver = new Receiver();
        var failed = false;
        receiver.Before = (change, _) =>
        {
            if (change.ChatId == "chat-3" && !failed) { failed = true; throw new InvalidOperationException("handling failed"); }
            return Task.CompletedTask;
        };
        using var stop = new CancellationTokenSource();
        var running = rig.Feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => receiver.Count == 1);
        await rig.Source.Emit(Enumerable.Range(1, 5).Select(Full));
        // The second subscription, made once the first was taken down, resumes before the failed event.
        await Until(() => { lock (rig.Lines) return rig.Lines.Count(line => line.StartsWith("protocol events subscribed ", StringComparison.Ordinal)) == 2; }, "the feed subscribing again");
        await Until(() => receiver.Received.Count(change => change.ChatId == "chat-5") == 1, "the events being delivered again");
        // The event whose handling failed is delivered again after the pause, never skipped.
        var ids = receiver.Received.Where(change => change.ChatId is not null).Select(change => change.ChatId!).ToArray();
        Check(ids.SequenceEqual(["chat-1", "chat-2", "chat-3", "chat-4", "chat-5"]), string.Join(",", ids));
        Check(receiver.Received.Any(change => change.Kind == RealtimeKind.Disconnected && change.Scope is null), "the failure was not announced as a disconnect");
        stop.Cancel();
        await Within(running);
        Console.WriteLine("PASS An event whose handling failed is delivered again after the disconnect and pause, so none is skipped");
    }

    private static async Task ProxyCancelAsync()
    {
        using var rig = new Rig();
        var receiver = new Receiver();
        using var stop = new CancellationTokenSource();
        var running = rig.Feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => rig.Log.SubscriberCount == 1 && receiver.Count == 1);
        stop.Cancel();
        var ended = await Catch(() => Within(running));
        Check(ended is null or OperationCanceledException, "cancelling ended the feed with " + ended?.GetType().Name);
        Check(rig.Log.SubscriberCount == 0, "the host was not told to stop");
        // Cancelled before it starts: nothing is subscribed.
        using var early = new CancellationTokenSource();
        early.Cancel();
        await Within(rig.Feed.RunAsync(receiver.Receive, early.Token));
        Check(rig.Log.SubscriberCount == 0);
        // The stream underneath ends by throwing, as a provider's does.
        using var again = new CancellationTokenSource();
        var stream = rig.Feed.StreamAsync(receiver.Receive, again.Token);
        await Until(() => rig.Log.SubscriberCount == 1);
        again.Cancel();
        Check(await Catch(() => Within(stream)) is OperationCanceledException);
        Check(rig.Log.SubscriberCount == 0);
        Console.WriteLine("PASS Cancelling the feed ends it and the host's reader with it, whether or not it had started");
    }

    private static async Task ProxyConnectionLostAsync()
    {
        using var rig = new Rig();
        var receiver = new Receiver();
        using var stop = new CancellationTokenSource();
        var running = rig.Feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => receiver.Count == 1);
        await rig.Source.Emit(Full(1));
        await Until(() => receiver.Count == 2);
        rig.Protocol.Client.Close();
        // A provider whose connection fails is a Disconnected, then another try after a pause; the feed itself does not
        // end.
        await Until(() => receiver.Received.Count(change => change.Kind == RealtimeKind.Disconnected) >= 2, "the connection loss being reported again after the pause");
        Check(receiver.Received.Where(change => change.Kind == RealtimeKind.Disconnected).All(change => change.Scope is null), "a lost connection is for everything");
        Check(receiver.Received.Where(change => change.Kind == RealtimeKind.Disconnected).All(change => change.ClientLink == true), "a lost connection is said to be the client's link, not a provider's");
        Check(!running.IsCompleted, "the feed gave up");
        stop.Cancel();
        Check(await Catch(() => Within(running)) is null or OperationCanceledException);
        // The stream underneath fails the way a provider's feed does: with what had arrived first, then an unavailable
        // error.
        var loop = Catch(() => rig.Feed.StreamAsync(receiver.Receive, CancellationToken.None));
        Check(await loop is BackendException { Failure: BackendFailure.Unavailable });
        Console.WriteLine("PASS A lost connection reaches the receiver as an unscoped Disconnected and a new try after a pause, and the stream underneath fails as unavailable like a provider's");
    }

    private static async Task ProxyOverflowAsync()
    {
        // The reader falls behind by more than the client holds: the client replaces its backlog with a resync, and
        // says so once.
        using var rig = new Rig(capacity: 8192, subscriberQueue: 8192);
        var client = rig.Protocol.Client;
        var events = await client.SubscribeEventsAsync(null, null);
        await Until(() => rig.Log.SourceRuns == 1);
        const int total = ProtocolClient.EventInboxCapacity + 400;
        for (var n = 1; n <= total; n++) rig.Log.Append(Full(n));
        await Until(() => { lock (rig.Lines) return rig.Lines.Any(line => line.StartsWith("protocol events inbox overflow", StringComparison.Ordinal)); }, "the client's inbox overflowing");
        var items = new List<EventItem>();
        using var cancel = new CancellationTokenSource(Patience);
        while (items.Count == 0 || items[^1].Seq < total) items.Add(await events.ReadAsync(cancel.Token) ?? throw new Exception("ended"));
        Check(items[0].IsResync, "an overflowed backlog starts with a resync");
        Check(items.Select(item => item.Seq).SequenceEqual(items.Select(item => item.Seq).Order()) && items.Count <= ProtocolClient.EventInboxCapacity + 2, "the backlog was not bounded");
        lock (rig.Lines) Check(rig.Lines.Where(line => line.StartsWith("protocol events inbox overflow", StringComparison.Ordinal)).All(line => Regex.IsMatch(line, "^protocol events inbox overflow dropped=\\d+ action=resync$")));
        Console.WriteLine("PASS A client that falls behind by more than its inbox holds is given a resync and the newest events, in order, with one fixed log line");
    }

    private static async Task ProxyResyncKindsAsync()
    {
        // A server that overflows a stalled connection's queue: the receiver hears ResyncRequired in the middle of the
        // stream, then only the newest events.
        var source = new Source();
        using var log = new EventLog(source, subscriberQueue: 4);
        // A bare dispatcher over one event log: the log's subscription on the wire is checked alone.
        var (clientWire, hostWire) = ProtocolRig.CreatePair();
        var gate = new Gated(hostWire);
        var dispatcher = new ProtocolDispatcher(gate, new ProtocolServices(Events: log), "9.9.9");
        _ = dispatcher.Start();
        using var stalled = new ProtocolClient(clientWire, "test");
        var feed = new RealtimeFeedProxy(stalled);
        var receiver = new Receiver();
        using var stop = new CancellationTokenSource();
        var running = feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => receiver.Count == 1);
        gate.Hold = true;
        for (var n = 1; n <= 30; n++) await source.Emit(Full(n));
        gate.Release();
        // The stream ends at the newest position, as either the newest event or the resync that stands for it.
        await Until(() => feed.Position.Since == 30, "the stream reaching the newest position");
        var heard = receiver.Received.Skip(1).ToArray();
        Check((heard[^1].ChatId == "chat-30" || heard[^1].Kind == RealtimeKind.ResyncRequired) && heard.Count(change => change.Kind == RealtimeKind.ResyncRequired) >= 1 && heard.Length <= 8,
            "the stalled stream was not cut to a resync and the newest events: " + heard.Length);
        var ordered = heard.Where(change => change.ChatId is not null).Select(change => int.Parse(change.ChatId![5..])).ToArray();
        Check(ordered.SequenceEqual(ordered.Order()) && ordered.Distinct().Count() == ordered.Length, "events out of order");
        Check(heard.TakeWhile(change => change.Kind != RealtimeKind.ResyncRequired).Count() <= 1, "more than the one frame in flight preceded the resync");
        stop.Cancel();
        await Within(running);

        // A newer server's frame kind, and a payload this build cannot read, on a bare connection.
        var (clientEnd, serverEnd) = ProtocolRig.CreatePair();
        using var client = new ProtocolClient(clientEnd, "test");
        _ = Task.Run(async () =>
        {
            await foreach (var text in serverEnd.Incoming.ReadAllAsync())
            {
                Frames.TryParse(text, out var frame, out _);
                if (frame is HelloFrame) await serverEnd.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "9.9.9", Server: HelloFrame.ServerName)));
                if (frame is not RequestFrame request) continue;
                await serverEnd.SendAsync(Frames.Serialize(ResponseFrame.Success(request.Id, new EventsSubscribed("epoch-x", 10, false))));
                await serverEnd.SendAsync("{\"t\":\"event\",\"seq\":11,\"epoch\":\"epoch-x\",\"kind\":\"somethingNew\",\"payload\":{\"a\":1}}");
                await serverEnd.SendAsync("{\"t\":\"event\",\"seq\":12,\"epoch\":\"epoch-x\",\"kind\":\"realtime\",\"payload\":{\"kind\":\"notAKind\"}}");
                await serverEnd.SendAsync(Frames.Serialize(new EventFrame(13, "epoch-x", EventKinds.Realtime, ProtocolJson.ToElement(Full(13)))));
            }
        });
        var events = await client.SubscribeEventsAsync(9, "epoch-x");
        var read = new List<EventItem>();
        using var cancel = new CancellationTokenSource(Patience);
        while (read.Count < 2) read.Add(await events.ReadAsync(cancel.Token) ?? throw new Exception("ended"));
        Check(read[0] is { IsResync: true, Seq: 12 } && read[1] is { IsResync: false, Seq: 13 }, "an unknown kind is ignored and an unreadable payload becomes a resync: " + string.Join(",", read.Select(item => item.Seq)));
        Console.WriteLine("PASS Host resyncs and overflows reach the receiver as ResyncRequired, a frame kind from a newer host is ignored and an unreadable payload becomes a resync at its position");
    }

    // ---- Logging and the switch ----

    private static void LogLines()
    {
        // Fixed words and counts only: the feed's log lines name no chat, message or account.
        var lines = new[]
        {
            "protocol events subscribed resync=true", "protocol events subscribed resync=false",
            "protocol events subscriber overflow dropped=17 action=resync", "protocol events inbox overflow dropped=3 action=resync", "protocol events source ended",
        };
        Check(lines.All(line => Regex.IsMatch(line, "^protocol events [a-z ]+(=(true|false|\\d+)( action=resync)?)?$")));
        var root = RepositoryRoot();
        foreach (var path in new[] { "src/MessageLink.Protocol/EventLog.cs", "src/MessageLink.Protocol/ProtocolDispatcher.cs", "src/MessageLink.Protocol/ProtocolClient.cs" })
            foreach (Match match in Regex.Matches(File.ReadAllText(Path.Combine(root, path)), "\\$\"(protocol events[^\"]*)\""))
                Check(!Regex.IsMatch(match.Groups[1].Value, "\\{(?!\\(subscription\\.Resync|dropped\\})"), path + " logs " + match.Value);
        Console.WriteLine("PASS The feed's log lines are fixed words and counts, with no chat, message or account in them");
    }

    // The decorators wrap the proxy over a server's event log, or the sample's feed, where nothing arrives; the
    // providers' feed is a server's alone.
    private static void Switch()
    {
        var root = RepositoryRoot();
        var protocol = AppSource.Protocol(root);
        var app = File.ReadAllText(Path.Combine(root, "src/MessageLink.App/App.xaml.cs"));
        var seams = AppSource.Seams(root);
        // The window's decorators are what the client composition hands the port set's feed to (ClientHost.WatchFeed).
        var composed = File.ReadAllText(Path.Combine(root, "src/MessageLink.Client/ComposedClient.cs"));
        Check(Regex.IsMatch(app, "WindowFeedWatch\\(events => [\\s\\S]{0,200}new NotificationRealtimeFeed\\(events,")
            && composed.Contains("host.WatchFeed?.Invoke(ports.Events) ?? ports.Events", StringComparison.Ordinal), "the decorators no longer wrap the port set's feed");
        Check(seams.Contains("Events = new RealtimeFeedProxy(client, state),", StringComparison.Ordinal)
            && !protocol.Contains("CompositeRealtimeFeed", StringComparison.Ordinal), "the app composes a providers' feed of its own");
        // The servers' feeds hold every account's and service's feed under its own tag, and their log runs that feed and
        // serves it (each server's composite, tag by tag, and its log: ServerCompositionChecks). The client reads it.
        Check(seams.Contains("new RealtimeFeedProxy(client, state)", StringComparison.Ordinal), "the client does not read the server's log");
        Console.WriteLine("PASS The decorators wrap a proxy over the server's event log, or the sample's feed; only the servers compose the providers' feed");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolEventChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
