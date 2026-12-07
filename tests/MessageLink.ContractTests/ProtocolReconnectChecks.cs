using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;
using Frames = MessageLink.Protocol.Frames;

// A client that reconnects: it makes a new connection after a loss, never sends a mutation again, and asks the host's
// journal (ops.status) what became of the ones whose answer was lost. The host here is the harness's composed server, a
// dispatcher per connection on the suite's transport, its journal and event log outliving any connection, as a separate
// server process's do. Nothing touches a real provider or store.
internal static class ProtocolReconnectChecks
{
    public static async Task RunAsync()
    {
        await MidSendAsync();
        await RestartedHostAsync();
        await RunningAsync();
        await ScheduledLeftToTheirLinkAsync();
        await RememberedBoundAsync();
        await ClassificationAsync();
        await EventsResumeAsync();
        await EventsNewEpochAsync();
        await OldConstructorAsync();
        await OutboxAsync();
        await EarlyAnswerAsync();
        await InterruptedSendsAsync();
        await RestartMidSendAsync();
        await RefusedBackoffAsync();
        await ConnectionStateAsync();
    }

    // The fake's receipts list a pending id that is not their own message id, which the outbox (rightly) does not
    // accept as identifying a message; a real router's single-message receipt names no list.
    private sealed class PlainReceipts(IMessageSender inner) : IMessageSender
    {
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => inner.GetSendPermissionAsync(chatId, cancellationToken);
        public async Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) =>
            (await inner.SendTextAsync(chatId, text, cancellationToken).ConfigureAwait(false)) with { PendingMessageIds = null };
        public Task<MessageLink.Core.Messaging.ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            inner.ResolveMessageAsync(chatId, messageId, cancellationToken);
    }

    // The client's end of a connection, recording every frame it sends.
    private sealed class Recording(IFrameChannel inner, List<string> requests) : IFrameChannel
    {
        public System.Threading.Channels.ChannelReader<string> Incoming => inner.Incoming;
        public ValueTask SendAsync(string frame, CancellationToken cancellationToken = default)
        {
            lock (requests) requests.Add(frame);
            return inner.SendAsync(frame, cancellationToken);
        }
        public void Close() => inner.Close();
    }

    // The harness's server (HarnessServer) over the catalogue's fake: its journal and event log outlive any connection,
    // and each connection gets a new dispatcher.
    private sealed class Host : IDisposable
    {
        private readonly HarnessServer server;
        public Fake Fake { get; } = new();
        public OperationJournal Journal => server.Journal;
        public EventLog Log => server.Log;
        public List<string> Lines { get; } = [];
        public List<string> Requests { get; } = [];
        /// <summary>Nothing is listening: a connection is refused.</summary>
        public bool Down { get => server.Down; set => server.Down = value; }
        /// <summary>The schedule each new connection serves in place of the server's own.</summary>
        public IScheduledCommands? Scheduled { get; set; }
        private int connections;
        private IFrameChannel? current;

        public Host()
        {
            server = new(new HarnessServerOptions { Provider = Fake, Ports = All(Fake), Log = line => { lock (Lines) Lines.Add(line); } });
            server.Serve = services => services with { Sender = new PlainReceipts(services.Sender!), Scheduled = Scheduled ?? services.Scheduled };
        }

        public int Connections => Volatile.Read(ref connections);
        public int Count(string method) { lock (Requests) return Requests.Count(frame => frame.Contains($"\"method\":\"{method}\"", StringComparison.Ordinal)); }
        public List<string> OperationIds()
        {
            lock (Requests)
                return [.. Requests.Where(frame => frame.Contains("\"t\":\"req\"", StringComparison.Ordinal)).Select(frame =>
                {
                    using var document = JsonDocument.Parse(frame);
                    return document.RootElement.TryGetProperty("params", out var p) && p.TryGetProperty("clientOpId", out var id) && id.GetString() is { } text ? text : "";
                }).Where(id => id.Length > 0 && id.Length == 32)];
        }

        public async Task<IFrameChannel> Connect(CancellationToken cancellationToken)
        {
            var client = await server.Connect(cancellationToken);
            Interlocked.Increment(ref connections);
            current = new Recording(client, Requests);
            return current;
        }

        // The connection ends under the client, as a crashed server or a broken pipe would end it.
        public void Sever() => current?.Close();

        // A server that started again: another run, so another epoch, and a journal that finds what it was doing
        // interrupted.
        public void Restart() => server.Restart();

        public ProtocolClient NewClient(ServerStateCache? cache = null, int runningChecks = 15, TimeSpan? giveUp = null) => new(Connect, "0.0.0-test", log: line => { lock (Lines) Lines.Add(line); }, cache: cache)
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(5),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(40),
            RunningCheckDelay = TimeSpan.FromMilliseconds(5),
            RunningChecks = runningChecks,
            SlowCheckDelay = TimeSpan.FromMilliseconds(10),
            RunningGiveUp = giveUp ?? TimeSpan.FromSeconds(30),
            CallRetryInterval = TimeSpan.Zero,
        };

        public bool Logged(string pattern) { lock (Lines) return Lines.Any(line => Regex.IsMatch(line, pattern)); }
        public int LoggedCount(string pattern) { lock (Lines) return Lines.Count(line => Regex.IsMatch(line, pattern)); }

        public void Dispose() => server.Dispose();
    }

    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }

    private sealed class Collected
    {
        private readonly List<OperationOutcome> outcomes = [];
        public Collected(IOperationOutcomes source) => source.Reconciled += (_, outcome) => { lock (outcomes) outcomes.Add(outcome); };
        public int Count { get { lock (outcomes) return outcomes.Count; } }
        public OperationOutcome Of(string id) { lock (outcomes) return outcomes.Single(outcome => outcome.OperationId == id); }
        public IReadOnlyList<OperationOutcome> All { get { lock (outcomes) return [.. outcomes]; } }
    }

    // A fake whose sends stop at the gate and then finish or fail by the order they arrived in, ignoring the cancel a
    // lost connection brings: the server finishes what it started, which is the case a reconcile exists for.
    private static (TaskCompletionSource Gate, Func<int> Entered) HoldSends(Host host, params (int Number, Exception? Error)[] failures)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        host.Fake.Enter = async (method, _) =>
        {
            if (method != ProtocolMethods.MessagesSend) return;
            var number = Interlocked.Increment(ref entered);
            await gate.Task;
            if (failures.FirstOrDefault(f => f.Number == number).Error is { } error) throw error;
        };
        return (gate, () => Volatile.Read(ref entered));
    }

    // ---- A send in flight when the connection goes ----

    private static async Task MidSendAsync()
    {
        using var host = new Host();
        using var client = host.NewClient();
        var proxy = new MessagingProxy(client, new ServerStateCache());
        var outcomes = new Collected(client);
        var reconnected = 0;
        client.Reconnected += (_, _) => Interlocked.Increment(ref reconnected);
        var (gate, entered) = HoldSends(host, (2, new SendException(false, $"Not sent.")));
        await Within(client.ConnectAsync());
        Check(client.IsConnected && host.Connections == 1);

        var one = Catch(() => proxy.SendTextAsync("chat-1", "one"));
        await Until(() => entered() == 1);
        var two = Catch(() => proxy.SendTextAsync("chat-1", "two"));
        await Until(() => entered() == 2);
        host.Down = true;
        host.Sever();
        var first = await one;
        var second = await two;
        Check(first is SendException { OutcomeUnknown: true, Message: ProtocolClient.InterruptedSentence } && second is SendException { OutcomeUnknown: true }, "a send whose connection went is an unknown send");
        var ids = host.OperationIds();
        Check(ids.Count == 2 && ((SendException)first!).OperationId == ids[0] && ((SendException)second!).OperationId == ids[1], "the exception names the operation the host's journal knows");

        // While the server cannot be reached every call fails at once, a mutation before it is even sent.
        Check(!client.IsConnected);
        Check(await Catch(() => proxy.GetChatAsync("chat-1")) is BackendException { Failure: BackendFailure.Unavailable, Message: ProtocolClient.LostSentence }, "a read while disconnected must fail unavailable");
        Check(await Catch(() => proxy.SendTextAsync("chat-1", "three")) is BackendException { Failure: BackendFailure.Unavailable }, "a send while disconnected is a plain failure: it was never sent");
        Check(await Catch(() => client.ConnectAsync()) is BackendException { Failure: BackendFailure.Unavailable });
        await Until(() => host.Logged("^protocol reconnect attempt=\\d+ ms=\\d+ outcome=failed$"), "a failed attempt being logged");
        Check(host.Count(ProtocolMethods.MessagesSend) == 2 && host.Fake.CallsOf(ProtocolMethods.MessagesSend) == 2 && outcomes.Count == 0 && host.Connections == 1, "something was sent or asked while disconnected");

        // The server finishes what it had started; the client is back; the journal answers.
        gate.SetResult();
        await Until(() => host.Journal.Lookup(ids[0]).State == OpState.Done && host.Journal.Lookup(ids[1]).State == OpState.Failed, "the host finishing both");
        host.Down = false;
        await Until(() => outcomes.Count == 2, "the reconcile answers");
        var done = outcomes.Of(ids[0]);
        var failed = outcomes.Of(ids[1]);
        Check(done is { Verdict: OperationVerdict.Done, Receipt: { ChatId: "chat-1", PendingMessageId: "pending:one" } }, "a send the host completed is done, with its receipt");
        Check(failed is { Verdict: OperationVerdict.Failed, Explanation: "Not sent.", Receipt: null }, "a send the host refused is failed, with its sentence");
        Check(client.IsConnected && host.Connections >= 2 && Volatile.Read(ref reconnected) == 1);
        Check(host.Count(ProtocolMethods.MessagesSend) == 2 && host.Fake.CallsOf(ProtocolMethods.MessagesSend) == 2, "a mutation reached the host twice");
        Check(host.Count(ProtocolMethods.OpsStatus) == 2, "the client asked about each interrupted operation once");
        await Until(() => host.Logged("^ops reconcile asked=2 done=1 failed=1 unknown=0$"), "the reconcile line");
        Check(host.Logged("^protocol reconnect attempt=\\d+ ms=\\d+ outcome=ok$"));
        Check(host.Lines.Where(line => line.StartsWith("protocol reconnect", StringComparison.Ordinal) || line.StartsWith("ops reconcile", StringComparison.Ordinal))
            .All(line => Regex.IsMatch(line, "^(protocol reconnect attempt=\\d+ ms=\\d+ outcome=(ok|failed)|ops reconcile asked=\\d+ done=\\d+ failed=\\d+ unknown=\\d+)$")), "a log line is not in the fixed format");
        Check(!host.Lines.Any(line => line.Contains(ids[0], StringComparison.Ordinal) || line.Contains("one", StringComparison.Ordinal) && line.Contains("pending", StringComparison.Ordinal)), "an operation id or text was logged");
        // And calls work again.
        Check((await Within(proxy.GetChatAsync("chat-1"))).Id == "chat-1");
        // Asked once: a later loss does not ask again about what was answered.
        host.Sever();
        await Until(() => !client.IsConnected || host.Connections >= 3);
        await Until(() => client.IsConnected && host.Connections >= 3);
        Check(host.Count(ProtocolMethods.OpsStatus) == 2 && outcomes.Count == 2 && host.Count(ProtocolMethods.MessagesSend) == 2);
        Console.WriteLine("PASS A connection killed mid-send: the caller gets an unknown send naming its operation, calls fail unavailable while disconnected, no second messages.send reaches the host, and after reconnecting ops.status reports done for the send the host completed and failed for the one it refused");
    }

    private static async Task RestartedHostAsync()
    {
        using var host = new Host();
        using var client = host.NewClient();
        var proxy = new MessagingProxy(client, new ServerStateCache());
        var outcomes = new Collected(client);
        var (gate, entered) = HoldSends(host);
        await Within(client.ConnectAsync());
        var send = Catch(() => proxy.SendTextAsync("chat-1", "lost"));
        await Until(() => entered() == 1);
        host.Down = true;
        host.Sever();
        Check(await send is SendException { OutcomeUnknown: true });
        var id = host.OperationIds().Single();
        // The server started again and finds the send interrupted: that is unknown, never a reason to send it again.
        host.Restart();
        Check(host.Journal.Lookup(id) is { State: OpState.Failed, Error.OutcomeUnknown: true }, "the restarted host lost the interrupted send's record: " + host.Journal.Lookup(id));
        host.Down = false;
        await Until(() => outcomes.Count == 1);
        Check(outcomes.Of(id) is { Verdict: OperationVerdict.Unknown, Receipt: null, Explanation: null }, "an operation the host found interrupted stays unknown");
        Check(host.Count(ProtocolMethods.MessagesSend) == 1 && host.Fake.CallsOf(ProtocolMethods.MessagesSend) == 1, "an unknown operation was sent again");
        await Until(() => host.Logged("^ops reconcile asked=1 done=0 failed=0 unknown=1$"));
        gate.SetResult();
        Console.WriteLine("PASS A host that restarted mid-send answers unknown, and the client leaves it unknown and sends nothing");
    }

    private static async Task RunningAsync()
    {
        // Still running when the client asks: asked again until it ends.
        using (var host = new Host())
        {
            using var client = host.NewClient();
            var proxy = new MessagingProxy(client, new ServerStateCache());
            var outcomes = new Collected(client);
            var (gate, entered) = HoldSends(host);
            await Within(client.ConnectAsync());
            var send = Catch(() => proxy.SendTextAsync("chat-1", "slow"));
            await Until(() => entered() == 1);
            host.Sever();
            Check(await send is SendException { OutcomeUnknown: true });
            await Until(() => host.Count(ProtocolMethods.OpsStatus) >= 3, "the client asking again while the host still runs it");
            Check(outcomes.Count == 0 && host.Count(ProtocolMethods.MessagesSend) == 1);
            gate.SetResult();
            await Until(() => outcomes.Count == 1);
            Check(outcomes.All.Single() is { Verdict: OperationVerdict.Done, Receipt.PendingMessageId: "pending:slow" });
            Check(host.Fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
        }
        // A send that outlasts the quick looks (a Google send can take over two minutes) is still asked about, more
        // slowly, and its answer is the server's: it was not given up on at the end of the quick looks.
        using (var host = new Host())
        {
            using var client = host.NewClient(runningChecks: 2);
            var proxy = new MessagingProxy(client, new ServerStateCache());
            var outcomes = new Collected(client);
            var (gate, entered) = HoldSends(host);
            await Within(client.ConnectAsync());
            var send = Catch(() => proxy.SendTextAsync("chat-1", "slow"));
            await Until(() => entered() == 1);
            host.Sever();
            Check(await send is SendException { OutcomeUnknown: true });
            await Until(() => host.Count(ProtocolMethods.OpsStatus) >= 8, "the client still asking past its quick looks");
            Check(outcomes.Count == 0, "a send still running was answered before the host had");
            gate.SetResult();
            await Until(() => outcomes.Count == 1);
            Check(outcomes.All.Single() is { Verdict: OperationVerdict.Done });
            Check(host.Fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
        }
        // Still running when the time allowed is over: unknown, and not asked about forever.
        using (var host = new Host())
        {
            using var client = host.NewClient(runningChecks: 3, giveUp: TimeSpan.FromMilliseconds(200));
            var proxy = new MessagingProxy(client, new ServerStateCache());
            var outcomes = new Collected(client);
            var (gate, entered) = HoldSends(host);
            await Within(client.ConnectAsync());
            var send = Catch(() => proxy.SendTextAsync("chat-1", "stuck"));
            await Until(() => entered() == 1);
            host.Sever();
            Check(await send is SendException { OutcomeUnknown: true });
            await Until(() => outcomes.Count == 1);
            Check(outcomes.All.Single().Verdict == OperationVerdict.Unknown);
            var asked = host.Count(ProtocolMethods.OpsStatus);
            Check(asked >= 3, "asked " + asked + " times");
            // Fixed: asking after the answer would show as more asks after a moment; the client gives no signal that it stopped.
            await Task.Delay(100);
            Check(host.Count(ProtocolMethods.OpsStatus) == asked, "still asking after the answer");
            await Until(() => host.Logged("^ops reconcile asked=1 done=0 failed=0 unknown=1$"));
            gate.SetResult();
        }
        Console.WriteLine("PASS An operation the host still runs when asked is asked about again, answered done when it ends, and left unknown after the last look");
    }

    // A schedule whose cancel stops at the gate, then answers done.
    private sealed class HeldSchedule(TaskCompletionSource entered, TaskCompletionSource gate) : IScheduledCommands
    {
        public Task<ScheduledAnswer> CreateAsync(ScheduledCreateParams request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ScheduledAnswer> EditAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<ScheduledAnswer> CancelAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await gate.Task;
            return new ScheduledAnswer(ScheduledStatuses.Done, request.Id);
        }
        public Task<ScheduledAnswer> SendNowAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Done> DismissAsync(RefusedDismissParams request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // A Send later command whose answer was lost is asked about by its link alone (ScheduledServerLink): the reconcile pass
    // that asks about a lost send does not ask about it too.
    private static async Task ScheduledLeftToTheirLinkAsync()
    {
        using var host = new Host();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Scheduled = new HeldSchedule(entered, gate);
        using var client = host.NewClient();
        var outcomes = new Collected(client);
        await Within(client.ConnectAsync());
        var cancel = Catch(() => new ScheduledProxy(client).CancelAsync(new ScheduledCommandParams(ProtocolClient.NewOperationId(), "s1", 1)));
        await Within(entered.Task);
        host.Sever();
        Check(await cancel is SendException { OutcomeUnknown: true }, "a cancel whose connection went is not an unknown one");
        // A send an earlier run left unknown, asked about on the same connection.
        var send = ProtocolClient.NewOperationId();
        client.Reconcile([send]);
        gate.SetResult();
        await Until(() => outcomes.Count == 1 && host.Logged("^ops reconcile asked=1 done=0 failed=0 unknown=1$"), "the earlier send being asked about");
        Check(outcomes.Of(send).Verdict == OperationVerdict.Unknown && host.Count(ProtocolMethods.OpsStatus) == 1, "the reconcile pass asked about the scheduled cancel too");
        Console.WriteLine("PASS A Send later command whose answer was lost is left to its link: the reconcile pass asks only about the sends");
    }

    private static async Task RememberedBoundAsync()
    {
        using var host = new Host();
        using var client = host.NewClient();
        var outcomes = new Collected(client);
        var ids = Enumerable.Range(0, ProtocolClient.RememberedOperations + 44).Select(n => $"{n:x32}").ToArray();
        // Carried from an earlier run: remembered before there is a connection, asked as soon as there is one.
        client.Reconcile(ids);
        await Within(client.ConnectAsync());
        await Until(() => outcomes.Count == ProtocolClient.RememberedOperations);
        Check(outcomes.All.Select(outcome => outcome.OperationId).Order(StringComparer.Ordinal).SequenceEqual(ids.Skip(44).Order(StringComparer.Ordinal)), "the oldest are forgotten first");
        Check(outcomes.All.All(outcome => outcome.Verdict == OperationVerdict.Unknown) && host.Count(ProtocolMethods.OpsStatus) == ProtocolClient.RememberedOperations);
        await Until(() => host.Logged($"^ops reconcile asked={ProtocolClient.RememberedOperations} done=0 failed=0 unknown={ProtocolClient.RememberedOperations}$"));
        Console.WriteLine($"PASS A client remembers at most {ProtocolClient.RememberedOperations} operations to ask about, forgetting the oldest, and answers each once");
    }

    // A server scripted by hand: it drops the connection when the last send arrives and answers ops.status from a
    // table.
    private sealed class Scripted : IDisposable
    {
        private readonly int sendsBeforeDrop;
        private readonly Func<string, OpStatus> status;
        private int sends;
        private int statuses;
        public Scripted(int sendsBeforeDrop, Func<string, OpStatus> status) { this.sendsBeforeDrop = sendsBeforeDrop; this.status = status; }
        public int Sends => Volatile.Read(ref sends);
        public int Statuses => Volatile.Read(ref statuses);
        private readonly List<IFrameChannel> ends = [];

        public Task<IFrameChannel> Connect(CancellationToken cancellationToken)
        {
            var (client, server) = ProtocolRig.CreatePair();
            lock (ends) ends.Add(server);
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var text in server.Incoming.ReadAllAsync())
                    {
                        if (!Frames.TryParse(text, out var frame, out _)) continue;
                        if (frame is HelloFrame) await server.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "9.9.9", Server: HelloFrame.ServerName)));
                        else if (frame is RequestFrame { Method: ProtocolMethods.MessagesSend })
                        {
                            if (Interlocked.Increment(ref sends) == sendsBeforeDrop) server.Close();
                        }
                        else if (frame is RequestFrame { Method: ProtocolMethods.OpsStatus } ask)
                        {
                            Interlocked.Increment(ref statuses);
                            await server.SendAsync(Frames.Serialize(ResponseFrame.Success(ask.Id, status(ask.ParamsAs<OpStatusParams>()!.ClientOpId))));
                        }
                    }
                }
                catch (Exception) { }
            });
            return Task.FromResult(client);
        }

        public void Dispose() { lock (ends) foreach (var end in ends) end.Close(); }
    }

    private static async Task ClassificationAsync()
    {
        static OpStatus Failed(string code, bool unknown = false, string message = "Words.") => new(OpState.Failed, Error: new ProtocolError(code, TestSentence.Of(message), OutcomeUnknown: unknown));
        var receipt = ProtocolJson.ToElement(new SendReceipt("chat-1", "pending-7"));
        var table = new Dictionary<string, (OpStatus Status, OperationVerdict Verdict, bool HasReceipt, string? Explanation)>
        {
            ["op-done"] = (new OpStatus(OpState.Done, receipt), OperationVerdict.Done, true, null),
            ["op-done-other"] = (new OpStatus(OpState.Done, ProtocolJson.ToElement(new Done())), OperationVerdict.Done, false, null),
            ["op-done-null"] = (new OpStatus(OpState.Done, JsonDocument.Parse("null").RootElement.Clone()), OperationVerdict.Done, false, null),
            ["op-sendfailed"] = (Failed(ProtocolErrorCodes.SendFailed, message: "Not sent."), OperationVerdict.Failed, false, "Not sent."),
            ["op-backend"] = (Failed(ProtocolErrorCodes.Forbidden, message: "Not allowed."), OperationVerdict.Failed, false, "Not allowed."),
            ["op-cancelled"] = (Failed(ProtocolErrorCodes.Cancelled), OperationVerdict.Failed, false, null),
            ["op-unknown-code"] = (Failed(ProtocolErrorCodes.OutcomeUnknown), OperationVerdict.Unknown, false, null),
            ["op-unknown-flag"] = (Failed(ProtocolErrorCodes.ServerError, unknown: true), OperationVerdict.Unknown, false, null),
            ["op-internal"] = (Failed(ProtocolErrorCodes.Internal), OperationVerdict.Unknown, false, null),
            ["op-future"] = (Failed("a_code_from_the_future"), OperationVerdict.Unknown, false, null),
            ["op-no-error"] = (new OpStatus(OpState.Failed), OperationVerdict.Unknown, false, null),
            ["op-never-seen"] = (new OpStatus(OpState.Unknown), OperationVerdict.Unknown, false, null),
        };
        using var host = new Scripted(table.Count, id => table[id].Status);
        using var client = new ProtocolClient(host.Connect, "0.0.0-test") { ReconnectDelay = TimeSpan.FromMilliseconds(5), MaxReconnectDelay = TimeSpan.FromMilliseconds(20) };
        var outcomes = new Collected(client);
        await Within(client.ConnectAsync());
        var calls = table.Keys.Select(id => Catch(() => client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new(id, "chat-1", "text")))).ToArray();
        foreach (var call in await Task.WhenAll(calls)) Check(call is SendException { OutcomeUnknown: true });
        await Until(() => outcomes.Count == table.Count);
        foreach (var (id, expected) in table)
        {
            var got = outcomes.Of(id);
            Check(got.Verdict == expected.Verdict && (got.Receipt is not null) == expected.HasReceipt && got.Explanation == expected.Explanation, id + " was reconciled as " + got.Verdict);
            if (expected.HasReceipt) Check(got.Receipt!.ChatId == "chat-1" && got.Receipt.PendingMessageId == "pending-7");
        }
        Check(host.Sends == table.Count && host.Statuses == table.Count, "a send was repeated: " + host.Sends);
        Console.WriteLine($"PASS Every kind of answer from the journal is classified: done (with a receipt when it is one), failed only when the host says plainly it was not done, and everything else unknown ({table.Count} answers, no send repeated)");
    }

    // ---- The event feed across a reconnect ----

    private sealed class Received
    {
        private readonly List<RealtimeEvent> items = [];
        public IReadOnlyList<RealtimeEvent> All { get { lock (items) return [.. items]; } }
        public int Count { get { lock (items) return items.Count; } }
        public Task Receive(RealtimeEvent change, CancellationToken cancellationToken) { lock (items) items.Add(change); return Task.CompletedTask; }
        public string[] Chats => [.. All.Where(change => change.ChatId is not null).Select(change => change.ChatId!)];
    }

    private static RealtimeEvent Ev(int n) => new(RealtimeKind.MessageChanged, "chat-" + n, [$"m-{n}"], true, new DateTimeOffset(2026, 10, 12, 8, 0, n % 60, TimeSpan.Zero));

    private static async Task EventsResumeAsync()
    {
        using var host = new Host();
        var cache = new ServerStateCache();
        using var client = host.NewClient(cache);
        var feed = new RealtimeFeedProxy(client, cache) { RetryDelay = TimeSpan.FromMilliseconds(20) };
        var got = new Received();
        using var stop = new CancellationTokenSource();
        var running = feed.RunAsync(got.Receive, stop.Token);
        await Until(() => got.Count == 1 && feed.Position.Since is not null, "the opening resync");
        Check(got.All[0].Kind == RealtimeKind.ResyncRequired);
        // Where the server's own log stood (its state) when the client caught up.
        var since = feed.Position.Since!.Value;
        for (var n = 1; n <= 3; n++) host.Log.Append(Ev(n));
        await Until(() => got.Count == 4 && feed.Position.Since == since + 3);

        host.Down = true;
        host.Sever();
        await Until(() => got.All.Any(change => change.Kind == RealtimeKind.Disconnected), "the loss being reported");
        Check(cache.IsLost, "nothing counts as connected through a host that cannot be reached");
        // The server goes on while the client is away.
        for (var n = 4; n <= 6; n++) host.Log.Append(Ev(n));
        host.Down = false;
        await Until(() => got.Chats.Length == 6 && feed.Position.Since == since + 6, "the missed events");
        host.Log.Append(Ev(7));
        await Until(() => got.Chats.Length == 7);
        Check(got.Chats.SequenceEqual(Enumerable.Range(1, 7).Select(n => "chat-" + n)), "a gap or a duplicate: " + string.Join(",", got.Chats));
        Check(got.All.Count(change => change.Kind == RealtimeKind.ResyncRequired) == 1, "a resumable subscription was sent to resync");
        Check(host.LoggedCount("^protocol events subscribed resync=true$") == 1 && host.LoggedCount("^protocol events subscribed resync=false$") == 1);
        Check(feed.Position.Epoch == host.Log.Epoch && !cache.IsLost, "the state stayed lost after a resumed subscription");
        stop.Cancel();
        await Within(running);
        Console.WriteLine("PASS After a reconnect the feed resumes from the last epoch and sequence number it applied: the events missed while away arrive once each, in order, with no resync");
    }

    private static async Task EventsNewEpochAsync()
    {
        using var host = new Host();
        var cache = new ServerStateCache();
        using var client = host.NewClient(cache);
        var feed = new RealtimeFeedProxy(client, cache) { RetryDelay = TimeSpan.FromMilliseconds(20) };
        var got = new Received();
        using var stop = new CancellationTokenSource();
        var running = feed.RunAsync(got.Receive, stop.Token);
        await Until(() => got.Count == 1 && feed.Position.Since is not null);
        var since = feed.Position.Since!.Value;
        for (var n = 1; n <= 3; n++) host.Log.Append(Ev(n));
        await Until(() => feed.Position.Since == since + 3);
        var oldEpoch = host.Log.Epoch;

        host.Down = true;
        host.Sever();
        host.Restart();
        host.Log.AppendState(FakeState());
        host.Log.Append(Ev(10));
        await Until(() => got.All.Any(change => change.Kind == RealtimeKind.Disconnected));
        host.Down = false;
        await Until(() => got.All.Count(change => change.Kind == RealtimeKind.ResyncRequired) == 2 && feed.Position.Epoch == host.Log.Epoch, "a resync from the new run");
        Check(feed.Position.Epoch != oldEpoch);
        Check(host.LoggedCount("^protocol events subscribed resync=true$") == 2 && host.LoggedCount("^protocol events subscribed resync=false$") == 0, "another epoch was resumed");
        // A resync brings the new run's state, which ends the loss.
        await Until(() => cache.HasState && !cache.IsLost && cache.Current is not null, "the new run's state");
        host.Log.Append(Ev(11));
        await Until(() => got.Chats.Contains("chat-11"));
        Check(got.Chats.SequenceEqual(["chat-1", "chat-2", "chat-3", "chat-11"]), "a duplicate or a missing event: " + string.Join(",", got.Chats));
        stop.Cancel();
        await Within(running);
        Console.WriteLine("PASS A host that came back as another run (another epoch) is not resumed: the feed gets a resync and the new run's state, then live events");
    }

    private static async Task OldConstructorAsync()
    {
        var fake = new Fake();
        using var relay = new Relay(All(fake));
        var lines = new List<string>();
        using var client = new ProtocolClient(relay.Client, "0.0.0-test", log: line => { lock (lines) lines.Add(line); });
        var proxy = new MessagingProxy(client, new ServerStateCache());
        var outcomes = new Collected(client);
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        fake.Enter = async (method, _) => { if (method == ProtocolMethods.MessagesSend) { entered.TrySetResult(); await gate.Task; } };
        var send = Catch(() => proxy.SendTextAsync("chat-1", "Hello"));
        await Within(entered.Task);
        client.Close();
        Check(await send is SendException { OutcomeUnknown: true });
        var requests = relay.Count(relay.ToHost, "req");
        // Nothing connects again, nothing is asked, and every call fails at once.
        for (var i = 0; i < 3; i++) Check(await Catch(() => proxy.GetChatAsync("chat-1")) is BackendException { Failure: BackendFailure.Unavailable });
        client.Reconcile(["a".PadLeft(32, '0')]);
        await Task.Yield();
        Check(!client.IsConnected && outcomes.Count == 0 && relay.Count(relay.ToHost, "req") == requests, "a client made with one channel went on talking after it ended");
        lock (lines) Check(!lines.Any(line => line.StartsWith("protocol reconnect", StringComparison.Ordinal) || line.StartsWith("ops reconcile", StringComparison.Ordinal)));
        gate.SetResult();
        Console.WriteLine("PASS A client made with one channel never reconnects or asks ops.status: after the channel ends every call fails unavailable and nothing more reaches the host");
    }

    // ---- What the application does with the answers ----

    private sealed class Source : IOperationOutcomes
    {
        public event EventHandler<OperationOutcome>? Reconciled;
        public void Raise(OperationOutcome outcome) => Reconciled?.Invoke(this, outcome);
        public int Listeners => Reconciled?.GetInvocationList().Length ?? 0;
    }

    private static async Task OutboxAsync()
    {
        using var host = new Host();
        var cache = new ServerStateCache();
        cache.Apply(FakeState());
        using var client = host.NewClient(cache, runningChecks: 3, giveUp: TimeSpan.FromMilliseconds(300));
        var proxy = new MessagingProxy(client, cache);
        using var outbox = new Outbox(proxy, [TimeSpan.FromHours(1)], TimeSpan.FromMilliseconds(5), client, new Dispatcher());
        var changes = new List<string>();
        outbox.ItemChanged += (_, id) => changes.Add(id);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hang = new TaskCompletionSource();
        var entered = 0;
        host.Fake.Enter = async (method, _) =>
        {
            if (method != ProtocolMethods.MessagesSend) return;
            var number = Interlocked.Increment(ref entered);
            if (number == 3) await hang.Task; else await gate.Task;
            if (number == 2) throw new SendException(false, $"Not sent.");
        };
        await Within(client.ConnectAsync());
        var sends = new[] { outbox.SendAsync("chat-1", "one"), null!, null! };
        await Until(() => entered == 1);
        sends[1] = outbox.SendAsync("chat-1", "two");
        await Until(() => entered == 2);
        sends[2] = outbox.SendAsync("chat-1", "three");
        await Until(() => entered == 3);
        host.Down = true;
        host.Sever();
        await Within(Task.WhenAll(sends));
        var items = outbox.ForChat("chat-1");
        Check(items.Count == 3 && items.All(item => item is { State: OutgoingState.Unknown, OperationId.Length: 32 }), "each send is unknown and keeps the host's name for it");
        var ids = items.Select(item => item.OperationId!).ToArray();
        gate.SetResult();
        await Until(() => host.Journal.Lookup(ids[0]).State == OpState.Done && host.Journal.Lookup(ids[1]).State == OpState.Failed);
        host.Down = false;
        await Until(() => outbox.ForChat("chat-1") is [{ State: OutgoingState.Pending }, { State: OutgoingState.Rejected }, ..], "the answers reaching the outbox");
        items = outbox.ForChat("chat-1");
        Check(items[0] is { PendingId: "pending:one", Explanation: null, OperationId: null }, "a send the host completed is pending on its receipt, the state a normal answer gives");
        Check(items[1] is { Explanation: "Not sent.", OperationId: null }, "a send the host refused is shown refused with the host's sentence");
        await Until(() => host.Logged("^ops reconcile asked=3 done=1 failed=1 unknown=1$"));
        Check(outbox.ForChat("chat-1")[2] is { State: OutgoingState.Unknown, OperationId: not null }, "a send the host still runs stays unknown");
        Check(outbox.TakeRejected("chat-1") == "two", "the refused send can be given back to the composer");
        Check(host.Count(ProtocolMethods.MessagesSend) == 3 && host.Fake.CallsOf(ProtocolMethods.MessagesSend) == 3, "the application sent something again");
        hang.SetResult();
        Console.WriteLine("PASS The outbox keeps an unknown send's operation id and, when the host answers, shows a done send as pending on its receipt, a failed send as refused and restorable, and an unknown one as it was; nothing is sent again");
    }

    private static async Task EarlyAnswerAsync()
    {
        // The reader can run ahead of the caller's continuation: the answer arrives before the send is marked unknown.
        var source = new Source();
        // Answers change what the interface shows, so they are applied on its dispatcher, which cannot be left out.
        using (var outbox = new Outbox(new FakeSender(), [], null, null, null)) { }
        try { using var outbox = new Outbox(new FakeSender(), [], null, source, null); Check(false, "an outbox with outcomes and no dispatcher was made"); }
        catch (ArgumentException) { }
        try { using var outbox = new Outbox(new FakeSender(), [], null, null, null); using var journal = new InterruptedSends(outbox, new FakeSender(), null, source, null); Check(false, "interrupted sends with outcomes and no dispatcher were made"); }
        catch (ArgumentException) { }
        Check(source.Listeners == 0, "a refused outbox was left listening");

        var sender = new FakeSender
        {
            Connecting = true,
            // Named as the real proxy names it: by the send's planned name, which the outbox item already carries while
            // it is sending.
            Send = (chat, _) =>
            {
                var id = ProtocolClient.SendOperationId();
                source.Raise(new OperationOutcome(id, OperationVerdict.Done, new SendReceipt(chat, "pending-early")));
                throw new SendException(true, $"Lost.") { OperationId = id };
            },
        };
        using (var outbox = new Outbox(sender, [TimeSpan.FromHours(1)], null, source, new Dispatcher()))
        {
            await outbox.SendAsync("chat-1", "early");
            Check(outbox.ForChat("chat-1").Single() is { State: OutgoingState.Pending, PendingId: "pending-early", OperationId: null }, "an answer that came first was lost");
            Check(source.Listeners == 1);
        }
        Check(source.Listeners == 0, "the outbox kept listening after it was disposed");
        // Answers for other operations, and an unknown one, change nothing. A done with no receipt this conversation can use
        // (none, another conversation's, a blank one) went all the same, as Android reads it: accepted with nothing to look it
        // up by, and a later answer changes nothing.
        foreach (var done in new[] { null, new SendReceipt("chat-2", "p"), new SendReceipt("chat-1", " ") })
            using (var outbox = new Outbox(new FakeSender { Connecting = true, Send = (_, _) => throw new SendException(true, $"Lost.") { OperationId = "op-x" } }, [TimeSpan.FromHours(1)], null, source, new Dispatcher()))
            {
                await outbox.SendAsync("chat-1", "x");
                source.Raise(new OperationOutcome("op-other", OperationVerdict.Failed, null, "Words."));
                source.Raise(new OperationOutcome("op-x", OperationVerdict.Unknown));
                Check(outbox.ForChat("chat-1").Single() is { State: OutgoingState.Unknown, OperationId: "op-x" });
                source.Raise(new OperationOutcome("op-x", OperationVerdict.Done, done));
                Check(outbox.ForChat("chat-1").Single() is { State: OutgoingState.Pending, PendingId: null, OperationId: null }, "a done with no usable receipt was not accepted");
                source.Raise(new OperationOutcome("op-x", OperationVerdict.Failed));
                Check(outbox.ForChat("chat-1").Single().State == OutgoingState.Pending);
            }
        using (var outbox = new Outbox(new FakeSender { Connecting = true, Send = (_, _) => throw new SendException(true, $"Lost.") { OperationId = "op-x" } },[TimeSpan.FromHours(1)], null, source, new Dispatcher()))
        {
            await outbox.SendAsync("chat-1", "x");
            source.Raise(new OperationOutcome("op-x", OperationVerdict.Failed));
            Check(outbox.ForChat("chat-1").Single() is { State: OutgoingState.Rejected, OperationId: null, Explanation: { Length: > 0 } });
            // A settled send is not changed by a second answer.
            source.Raise(new OperationOutcome("op-x", OperationVerdict.Done, new SendReceipt("chat-1", "late")));
            Check(outbox.ForChat("chat-1").Single().State == OutgoingState.Rejected);
        }

        // Photos sent one at a time: the batch's result is what the early answer said. A photo done goes on to the
        // next; a photo refused counts as handled too: it leaves the draft and stays on its row, with Retry.
        var photos = Enumerable.Range(0, 3).Select(i => new MessageLink.Core.Messaging.MessageAttachment("p" + i, "img", "image/png", 100, false, false, false, "draft-early-" + i)).ToArray();
        var asked = new List<int>();
        using (var outbox = new Outbox(new FakeSender { Connecting = true }, [TimeSpan.FromHours(1)], null, source, new Dispatcher()))
        {
            var outcome = await outbox.SendEachAsync("chat-1", "Photo", photos, (index, _) =>
            {
                asked.Add(index);
                var id = ProtocolClient.SendOperationId();
                source.Raise(index == 0
                    ? new OperationOutcome(id, OperationVerdict.Done, new SendReceipt("chat-1", "pending-photo"))
                    : new OperationOutcome(id, OperationVerdict.Failed, null, "Synthetic refusal."));
                throw new SendException(true, $"Lost.") { OperationId = id };
            });
            Check(outcome is { Handled: 2, Failed: OutgoingState.Rejected, Explanation: "Synthetic refusal." }, $"an early refusal was not settled as the refused photo: {outcome}");
            Check(asked.SequenceEqual([0, 1]) && outbox.ForChat("chat-1").Select(m => m.State).SequenceEqual([OutgoingState.Pending, OutgoingState.Rejected]));
            Check(outbox.CanRetry(outbox.ForChat("chat-1").Last().LocalId), "a photo the host said was refused was not offered again from its row");
        }
        // A provider whose lookup answers at once confirms each early-done photo, and removes it, inside the settling
        // itself: the batch still goes on to every photo instead of stopping at the first as uncertain.
        asked.Clear();
        using (var outbox = new Outbox(new FakeSender(), [TimeSpan.FromHours(1)], null, source, new Dispatcher()))
        {
            var outcome = await outbox.SendEachAsync("chat-1", "Photo", photos, (index, _) =>
            {
                asked.Add(index);
                var id = ProtocolClient.SendOperationId();
                source.Raise(new OperationOutcome(id, OperationVerdict.Done, new SendReceipt("chat-1", "pending-now-" + index)));
                throw new SendException(true, $"Lost.") { OperationId = id };
            });
            Check(outcome is { Handled: 3, Failed: null }, $"a photo confirmed while its early answer was applied stopped the batch: {outcome}");
            Check(asked.SequenceEqual([0, 1, 2]) && outbox.ForChat("chat-1").Count == 0, "every photo was submitted once and confirmed");
        }

        Console.WriteLine("PASS The outbox applies an answer that arrives before the send is marked unknown, ignores answers it cannot use, and stops listening when disposed");
    }

    private sealed class FakeSender : IMessageSender
    {
        public Func<string, string, Task<SendReceipt>> Send { get; init; } = (chat, _) => Task.FromResult(new SendReceipt(chat, "pending"));
        // The provider knows every message, unless a test says it is still connecting.
        public bool Connecting { get; init; }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => Send(chatId, text);
        public Task<MessageLink.Core.Messaging.ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Connecting ? throw new BackendException(BackendFailure.NotReady, $"Connecting")
                : Task.FromResult(ProtocolChecks.Message(true, messageId) with { ChatId = chatId });
    }

    private sealed class MemoryState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.GetValueOrDefault(key)); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (values) values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (values) values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray()); }
    }

    private sealed class Profile(string value) : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(value);
    }

    // The app is killed while a send is in flight: nothing marks the send unknown, so what is on disk is what the
    // outbox kept when it began sending. The next run must be able to ask the server's journal what became of it, which
    // needs the name the send went out under.
    private static async Task RestartMidSendAsync()
    {
        using var host = new Host();
        var store = new MemoryState();
        var tokens = new Profile("synthetic-profile");
        var (gate, entered) = HoldSends(host);
        var killed = new MemoryState();
        string id;
        Task send;
        using (var cache = new ServerStateCacheScope())
        using (var client = host.NewClient(cache.Cache))
        {
            var proxy = new MessagingProxy(client, cache.Cache);
            using var outbox = new Outbox(proxy, [TimeSpan.FromHours(1)], null, client, new Dispatcher());
            using var journal = new InterruptedSends(outbox, proxy, new PrivateState(store, tokens), client, new Dispatcher());
            await journal.LoadAsync();
            await Within(client.ConnectAsync());
            send = outbox.SendAsync("chat-1", "secret words");
            await Until(() => entered() == 1, "the host taking the send");
            id = host.OperationIds().Single();
            await Until(() => Stored(store).Contains(id, StringComparison.Ordinal), "the record of the send in flight, with the name it went out under");
            // The moment the app is killed: a copy of what was on disk.
            foreach (var key in await store.KeysAsync("")) await killed.WriteAsync(key, (await store.ReadAsync(key))!);
            gate.SetResult();
            await Until(() => host.Journal.Lookup(id).State == OpState.Done, "the host finishing the send");
            try { await Within(send); } catch (Exception) { }
        }
        Check(!Stored(killed).Contains("secret words", StringComparison.Ordinal), "the record kept the text");

        // The next run reads what the killed one left, asks the server about it by name, and the answer settles the
        // warning. Nothing is sent again.
        using var cache2 = new ServerStateCacheScope();
        using var client2 = host.NewClient(cache2.Cache);
        var proxy2 = new MessagingProxy(client2, cache2.Cache);
        using var outbox2 = new Outbox(proxy2, [], null, client2, new Dispatcher());
        using var journal2 = new InterruptedSends(outbox2, new FakeSender(), new PrivateState(killed, tokens), client2, new Dispatcher());
        journal2.Loaded += (_, ids) => client2.Reconcile(ids);
        await journal2.LoadAsync();
        Check(journal2.ForChat("chat-1").Single() is { OperationId: { } carried } && carried == id, "the send was carried without the name it went out under");
        await Within(client2.ConnectAsync());
        await Until(() => journal2.ForChat("chat-1").Count == 0, "the carried send being settled from the host's journal");
        Check(host.Count(ProtocolMethods.OpsStatus) >= 1 && host.Fake.CallsOf(ProtocolMethods.MessagesSend) == 1 && host.Count(ProtocolMethods.MessagesSend) == 1, "the send was made again");
        Console.WriteLine("PASS A send in flight when the app is killed is on disk under the name it went out with, and the next run settles it from the host's journal without sending it again");
    }

    private sealed class ServerStateCacheScope : IDisposable
    {
        public ServerStateCache Cache { get; } = new();
        public ServerStateCacheScope() => Cache.Apply(FakeState());
        public void Dispose() { }
    }

    private static string Stored(MemoryState store) =>
        string.Concat(store.KeysAsync("refused:").Result.Select(key => System.Text.Encoding.UTF8.GetString(store.ReadAsync(key).Result ?? [])));

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolReconnectChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task InterruptedSendsAsync()
    {
        var store = new MemoryState();
        var tokens = new Profile("synthetic-profile");
        // A send left unknown by a lost connection is recorded with its operation id, and with nothing else that names
        // a message.
        var source = new Source();
        string id;
        using (var outbox = new Outbox(new FakeSender { Send = (_, _) => throw new SendException(true, $"Lost.") { OperationId = "op-carried" } }, [TimeSpan.FromHours(1)], null, source, new Dispatcher()))
        using (var journal = new InterruptedSends(outbox, new FakeSender(), new PrivateState(store, tokens), source, new Dispatcher()))
        {
            await journal.LoadAsync();
            await outbox.SendAsync("chat-1", "secret words");
            id = outbox.ForChat("chat-1").Single().OperationId!;
            await Until(() => Stored(store).Contains("op-carried", StringComparison.Ordinal), "the record being written");
        }
        Check(id == "op-carried");
        Check(!Stored(store).Contains("secret words", StringComparison.Ordinal), "the record holds the operation id and no text");

        // The next run: carried, asked about by id, and settled by the answer. Done gives it the id its lookups need,
        // and they drop it.
        using (var outbox = new Outbox(new FakeSender(), [], null, source, new Dispatcher()))
        using (var journal = new InterruptedSends(outbox, new FakeSender(), new PrivateState(store, tokens), source, new Dispatcher()))
        {
            await journal.LoadAsync();
            Check(journal.ForChat("chat-1").Single() is { OperationId: "op-carried", PendingId: null } && journal.OperationIds.SequenceEqual(["op-carried"]));
            source.Raise(new OperationOutcome("op-other", OperationVerdict.Failed));
            source.Raise(new OperationOutcome("op-carried", OperationVerdict.Unknown));

            Check(journal.ForChat("chat-1").Count == 1, "an answer for another send, or an unknown one, changed the record");
            source.Raise(new OperationOutcome("op-carried", OperationVerdict.Done, new SendReceipt("chat-1", "pending-carried")));
            await Until(() => journal.ForChat("chat-1").Count == 0, "the carried send being settled by its answer");
        }
        // Failed: it was certainly not sent, and its text was never kept, so the warning stays; dropping it would read
        // as "it went".
        using (var outbox = new Outbox(new FakeSender(), [], null, source, new Dispatcher()))
        using (var journal = new InterruptedSends(outbox, new FakeSender(), new PrivateState(store, tokens), source, new Dispatcher()))
        {
            await journal.LoadAsync();
            await journal.CarryAsync(new InterruptedSend("local:carried", "chat-1", DateTimeOffset.UtcNow, null, null, null, "op-failed"));
            Check(journal.ForChat("chat-1").Count == 1);
            source.Raise(new OperationOutcome("op-failed", OperationVerdict.Failed, null, "Not sent."));
            // Fixed: a wrongly cleared warning would show after a moment; nothing signals that it did not.
            await Task.Delay(100);
            Check(journal.ForChat("chat-1").Count == 1, "a failed answer cleared the warning of a send that never went");
            Check(source.Listeners == 1, "a listener from a disposed record was left behind");
        }
        Check(source.Listeners == 0);
        Console.WriteLine("PASS A carried send keeps only its operation id on disk; a done answer settles it through the usual lookups, a failed one keeps the warning, unknown or foreign answers change nothing");
    }

    // ---- A refusal for good----

    // A revoked token or a certificate that is not the pinned one is waited out longer each time, jittered, and calls
    // do not hurry it, so a refusal is not tried again every ten seconds for ever; an ordinary loss keeps its pace;
    // pairing again tries at once.
    private static async Task RefusedBackoffAsync()
    {
        // Three quarters to five quarters of the pause, and not the same every time.
        var draws = Enumerable.Range(0, 200).Select(_ => ProtocolClient.Jittered(TimeSpan.FromSeconds(40))).ToArray();
        Check(draws.All(pause => pause >= TimeSpan.FromSeconds(30) && pause <= TimeSpan.FromSeconds(50)) && draws.Distinct().Count() > 10);

        foreach (var (what, refuse) in new (string, Func<Exception>)[]
        {
            ("a revoked token", () => new UnauthorizedAccessException("The server refused the token.")),
            ("a certificate not pinned", () => new CertificateMismatchException()),
        })
        {
            var times = new List<TimeSpan>();
            var clock = Stopwatch.StartNew();
            var lines = new List<string>();
            using var client = new ProtocolClient(_ =>
            {
                lock (times) times.Add(clock.Elapsed);
                return Task.FromException<IFrameChannel>(refuse());
            }, "0.0.0-test", log: line => { lock (lines) lines.Add(line); })
            {
                ReconnectDelay = TimeSpan.FromMilliseconds(10), MaxReconnectDelay = TimeSpan.FromMilliseconds(20), CallRetryInterval = TimeSpan.FromMilliseconds(5),
                RefusedReconnectDelay = TimeSpan.FromMilliseconds(100), MaxRefusedReconnectDelay = TimeSpan.FromMilliseconds(400),
            };
            Check(await Catch(() => client.ConnectAsync()) is BackendException { Failure: BackendFailure.Unavailable }, what);
            // Calls go on failing at once, as they always did, and do not bring an attempt forward.
            while (clock.Elapsed < TimeSpan.FromMilliseconds(1300))
            {
                Check(await Catch(() => client.CallAsync<Done>(ProtocolMethods.ChatsGet)) is BackendException { Failure: BackendFailure.Unavailable }, what);
                await Task.Delay(3);
            }
            TimeSpan[] made;
            lock (times) made = [.. times];
            // Nominally at 0, ~100, ~300, ~700 and ~1100 ms. Fail first: one every 20 ms or so, dozens.
            Check(made.Length is >= 3 and <= 7, what + ": " + made.Length + " attempts in 1.3 s");
            if (made.Length >= 4) Check(made[3] - made[2] > made[1] - made[0], what + ": the pauses did not grow");
            lock (lines) Check(lines.Any(line => Regex.IsMatch(line, "^protocol reconnect attempt=\\d+ ms=\\d+ outcome=refused wait_s=\\d+$"))
                && !lines.Any(line => line.Contains("outcome=failed", StringComparison.Ordinal)), what + ": " + string.Join(" | ", lines));
        }

        // An ordinary loss (nothing listening) keeps its pace.
        {
            var attempts = 0;
            using var client = new ProtocolClient(_ => { Interlocked.Increment(ref attempts); return Task.FromException<IFrameChannel>(new IOException("Nothing is listening.")); }, "0.0.0-test")
            {
                ReconnectDelay = TimeSpan.FromMilliseconds(10), MaxReconnectDelay = TimeSpan.FromMilliseconds(20),
                RefusedReconnectDelay = TimeSpan.FromMilliseconds(100), MaxRefusedReconnectDelay = TimeSpan.FromMilliseconds(400),
            };
            await Catch(() => client.ConnectAsync());
            // Real time passes on purpose: the pace of an ordinary loss is attempts per 600 ms.
            await Task.Delay(600);
            Check(Volatile.Read(ref attempts) >= 10, "an ordinary loss was slowed: " + attempts);
        }

        // Pairing again: a client waiting out a refusal minutes long tries at once, and connects.
        {
            var attempts = 0;
            var refusing = true;
            var hosts = new List<Task>();
            using var client = new ProtocolClient(token =>
            {
                Interlocked.Increment(ref attempts);
                if (Volatile.Read(ref refusing)) return Task.FromException<IFrameChannel>(new UnauthorizedAccessException("The server refused the token."));
                var (clientEnd, hostEnd) = ProtocolRig.CreatePair();
                lock (hosts) hosts.Add(Task.Run(async () =>
                {
                    await foreach (var text in hostEnd.Incoming.ReadAllAsync())
                        if (Frames.TryParse(text, out var frame, out _) && frame is HelloFrame)
                            await hostEnd.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "9.9.9", Server: HelloFrame.ServerName)));
                }));
                return Task.FromResult(clientEnd);
            }, "0.0.0-test")
            {
                RefusedReconnectDelay = TimeSpan.FromMinutes(10), MaxRefusedReconnectDelay = TimeSpan.FromMinutes(10),
            };
            await Catch(() => client.ConnectAsync());
            // Fixed: a refused client's pause gives no signal; a stray attempt would come after a moment.
            await Task.Delay(150);
            Check(Volatile.Read(ref attempts) == 1 && !client.IsConnected, "a refused client tried again inside its pause: " + attempts);
            Volatile.Write(ref refusing, false);
            ProtocolClient.RetryRefused();
            await Until(() => client.IsConnected, "the client connecting once paired again");
            Check(Volatile.Read(ref attempts) == 2);
            client.Close();
            Task[] running;
            lock (hosts) running = [.. hosts];
            await Within(Task.WhenAll(running));
        }
        Console.WriteLine("PASS A revoked token or an unpinned certificate is tried again further apart each time, jittered and not hurried by calls; an ordinary loss keeps its pace; pairing again tries at once");
    }

    // ---- Where the connection stands ----

    // One state the window draws (ProtocolClient.Connection), told on every move, a connection ending included: connecting
    // until the first attempt ends, then waiting to try again after an ordinary failure or a loss, turned away for a
    // token or a certificate (and connected again once paired), connected at the version agreed; a server of another
    // version is turned away for good. No move is told twice.
    private static async Task ConnectionStateAsync()
    {
        var mode = "io";
        IFrameChannel? hostSide = null;
        var greeting = new HelloFrame(ProtocolVersion.Current, "9.9.9", Server: HelloFrame.ServerName);
        var held = new TaskCompletionSource<IFrameChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hosts = new List<Task>();
        Task<IFrameChannel> Connect(CancellationToken token)
        {
            switch (Volatile.Read(ref mode))
            {
                case "token": return Task.FromException<IFrameChannel>(new UnauthorizedAccessException("The server refused the token."));
                case "certificate": return Task.FromException<IFrameChannel>(new CertificateMismatchException());
                case "unpaired": return Task.FromException<IFrameChannel>(new DeviceNotPairedException());
                case "io": return Task.FromException<IFrameChannel>(new IOException("Nothing is listening."));
                // An attempt that never ends: whatever the state says meanwhile, no attempt said it.
                case "hold": return held.Task;
            }
            var (clientEnd, hostEnd) = ProtocolRig.CreatePair();
            Volatile.Write(ref hostSide, hostEnd);
            lock (hosts) hosts.Add(Task.Run(async () =>
            {
                await foreach (var text in hostEnd.Incoming.ReadAllAsync())
                    if (Frames.TryParse(text, out var frame, out _) && frame is HelloFrame)
                        await hostEnd.SendAsync(Frames.Serialize(Volatile.Read(ref greeting)));
            }));
            return Task.FromResult(clientEnd);
        }
        var heard = new List<ServerConnectionState>();
        using (var client = new ProtocolClient(Connect, "0.0.0-test")
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(10), MaxReconnectDelay = TimeSpan.FromMilliseconds(20), CallRetryInterval = TimeSpan.FromMilliseconds(5),
            RefusedReconnectDelay = TimeSpan.FromMilliseconds(30), MaxRefusedReconnectDelay = TimeSpan.FromMilliseconds(30),
        })
        {
            client.ConnectionChanged += (_, state) => { lock (heard) heard.Add(state); };
            Check(client.Connection == ServerConnectionState.Connecting, "a client that has tried nothing yet");
            await Catch(() => client.ConnectAsync());
            await Until(() => client.Connection == ServerConnectionState.WaitingToRetry, "an ordinary failure waiting to try again");
            Volatile.Write(ref mode, "token");
            await Until(() => client.Connection == ServerConnectionState.RefusedFor(ServerRefusal.DeviceToken), "a refused token");
            Volatile.Write(ref mode, "certificate");
            await Until(() => client.Connection == ServerConnectionState.RefusedFor(ServerRefusal.Certificate), "a certificate not pinned");
            // No token to present at all needs a sign-in as much as one turned away; it is not a server out of reach.
            Volatile.Write(ref mode, "unpaired");
            await Until(() => client.Connection == ServerConnectionState.RefusedFor(ServerRefusal.DeviceToken), "no token to present");
            Volatile.Write(ref mode, "ok");
            ProtocolClient.RetryRefused();
            await Until(() => client.Connection == ServerConnectionState.ConnectedAt(ProtocolVersion.Current) && client.IsConnected, "connected once paired again");
            // The connection ends: told at once by the loss itself, not found out by a look or an attempt later.
            Volatile.Write(ref mode, "hold");
            Volatile.Read(ref hostSide)!.Close();
            await Until(() => client.Connection == ServerConnectionState.WaitingToRetry, "a lost connection");
            Volatile.Write(ref mode, "ok");
            held.TrySetException(new IOException("Nothing is listening."));
            await Until(() => client.Connection.IsConnected, "connected again after the loss");
            client.Close();
        }
        lock (heard)
        {
            Check(heard.Zip(heard.Skip(1)).All(pair => pair.First != pair.Second), "a move told twice: " + string.Join(" > ", heard.Select(state => state.Phase)));
            Check(heard.Select(state => state.Phase).Distinct().Count() == 3 && heard.Count(state => state.IsConnected) == 2, "the moves told: " + string.Join(" > ", heard.Select(state => state.Phase)));
        }
        Task[] running;
        lock (hosts) running = [.. hosts];
        await Within(Task.WhenAll(running));

        // Versions the two can't share are turned away for good, naming the side that is behind: another install's server, or one older than this
        // client can talk to, needs the update; a server that turns away a client this old says this client does.
        Volatile.Write(ref mode, "ok");
        async Task<ServerConnectionState> Refused(HelloFrame said, string? app = null)
        {
            Volatile.Write(ref greeting, said);
            using var other = new ProtocolClient(Connect, "0.0.0-test") { RequiredServerApp = app };
            await Catch(() => other.ConnectAsync());
            var state = other.Connection;
            other.Close();
            return state;
        }
        var current = new HelloFrame(ProtocolVersion.Current, "9.9.9", Server: HelloFrame.ServerName);
        Check(await Refused(current, app: "1.2.3") == ServerConnectionState.RefusedFor(ServerRefusal.ServerOutdated), "another install's server");
        Check(await Refused(current with { Protocol = ProtocolVersion.Minimum - 1 }) == ServerConnectionState.RefusedFor(ServerRefusal.ServerOutdated), "an older server");
        Check(await Refused(current with { Error = new ProtocolError(ProtocolErrorCodes.ProtocolUnsupported, $"Update Message Link on this device to connect.") })
            == ServerConnectionState.RefusedFor(ServerRefusal.AppOutdated), "a server that turned this client away");
        Console.WriteLine("PASS The connection's state: connecting, waiting to try again after a failure or a loss, turned away for a token or a certificate, connected at the version agreed, and another version turned away; each move told once");
    }
}
