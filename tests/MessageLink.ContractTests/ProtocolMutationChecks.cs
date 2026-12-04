using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;

// Mutations over the serializing transport: each carries a clientOpId, the server's OperationJournal runs it at most
// once, and a send that was interrupted reaches the caller as an unknown outcome, never as a failure that could be
// tried again. The fake counts every call it receives; nothing here touches a provider or a real store.
internal static class ProtocolMutationChecks
{
    public static async Task RunAsync()
    {
        await ConformanceAsync();
        await OperationIdsAsync();
        await TransportFailureAfterSendAsync();
        await WithheldAnswerAsync();
        await InFlightAsync();
        await SequentialRepeatAsync();
        await ConcurrentRepeatAsync();
        await DifferentRequestAsync();
        await StoredFailuresAsync();
        await StatusAsync();
        await ErrorsAsync();
        await ScriptedHostAsync();
        await InterruptedAsync();
        await CancelAfterStartAsync();
        await CancelBeforeStartAsync();
        await DoorChecksAsync();
        await PruningAsync();
        await FingerprintAsync();
        await JournalConcurrencyAsync();
        await LogLinesAsync();
    }

    // One call per mutation method, written against the ports only, so the same line runs on the fake and on the proxy.
    // A port that returns nothing answers a marker; what it was handed is compared through Fake.Last.
    private static readonly Dictionary<string, Func<ProtocolServices, Task<object?>>> Cases = new()
    {
        [ProtocolMethods.MessagesSend] = async p => await p.Sender!.SendTextAsync("chat-60", "Hello é 😀"),
        [ProtocolMethods.MessagesReply] = async p => await p.Actions!.ReplyAsync("chat-61", "m-61", "Reply text"),
        [ProtocolMethods.MessagesReact] = async p => { await p.Actions!.ReactAsync("chat-62", "m-62", "👍", true); return "done"; },
        [ProtocolMethods.MessagesEdit] = async p => { await p.Mutations!.EditAsync("chat-63", "m-63", null, "New text"); return "done"; },
        [ProtocolMethods.MessagesDelete] = async p => { await p.Mutations!.DeleteAsync("chat-64", "m-64", true); return "done"; },
        [ProtocolMethods.ChatsSet] = async p => await p.Settings!.SetAsync("chat-65", ChatSetting.Pinned, true),
        [ProtocolMethods.ChatsDelete] = async p => { await p.Deletion!.DeleteChatAsync("chat-66"); return "done"; },
        [ProtocolMethods.GroupsCreate] = async p => await p.Groups!.CreateGroupAsync("account-67", [ProtocolChecks.Person(true), ProtocolChecks.Person(false)], "Group é"),
        [ProtocolMethods.GroupsRename] = async p => await p.GroupManagement!.RenameGroupAsync("chat-68", "Renamed"),
        [ProtocolMethods.GroupsAddMembers] = async p => await p.GroupManagement!.AddGroupMembersAsync("chat-69", [ProtocolChecks.Person(true)]),
        [ProtocolMethods.GroupsRemoveMember] = async p => await p.GroupManagement!.RemoveGroupMemberAsync("chat-70", "person-70"),
        [ProtocolMethods.ContactsStartDirect] = async p => await p.Contacts!.StartDirectAsync(ProtocolChecks.Person(true), true),
        [ProtocolMethods.ContactsStartWithMessage] = async p => await p.FirstMessage!.StartDirectWithMessageAsync(ProtocolChecks.Person(false), "First message"),
        [ProtocolMethods.SnoozesSet] = async p => { await p.Snoozes!.SetAsync("profile-71", "chat-71", new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.FromHours(1))); return "done"; },
    };

    // The same methods as raw requests: params with a caller-chosen operation id, for tests that speak the wire
    // themselves.
    private static readonly (string Method, Func<string, MutationParams> Make)[] Requests =
    [
        (ProtocolMethods.MessagesSend, id => new SendTextParams(id, "chat-1", "Hello")),
        (ProtocolMethods.MessagesReply, id => new ReplyParams(id, "chat-1", "m-1", "Reply")),
        (ProtocolMethods.MessagesReact, id => new ReactParams(id, "chat-1", "m-1", "👍", false)),
        (ProtocolMethods.MessagesEdit, id => new EditParams(id, "chat-1", "m-1", "Old", "New")),
        (ProtocolMethods.MessagesDelete, id => new DeleteParams(id, "chat-1", "m-1", false)),
        (ProtocolMethods.ChatsSet, id => new ChatSetParams(id, "chat-1", ChatSetting.Muted, true)),
        (ProtocolMethods.ChatsDelete, id => new ChatMutationParams(id, "chat-1")),
        (ProtocolMethods.GroupsCreate, id => new GroupCreateParams(id, "account-1", [ProtocolChecks.Person(true)], "Group")),
        (ProtocolMethods.GroupsRename, id => new GroupRenameParams(id, "chat-1", "Renamed")),
        (ProtocolMethods.GroupsAddMembers, id => new GroupMembersParams(id, "chat-1", [ProtocolChecks.Person(true)])),
        (ProtocolMethods.GroupsRemoveMember, id => new GroupMemberParams(id, "chat-1", "person-2")),
        (ProtocolMethods.ContactsStartDirect, id => new StartDirectParams(id, ProtocolChecks.Person(true), false)),
        (ProtocolMethods.ContactsStartWithMessage, id => new StartWithMessageParams(id, ProtocolChecks.Person(true), "First")),
        (ProtocolMethods.SnoozesSet, id => new SnoozeSetParams(id, "profile", "chat-1", null)),
    ];

    private static string Params(MutationParams value) => JsonSerializer.Serialize(value, value.GetType(), ProtocolJson.Options);

    private static async Task WaitUntil(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("a condition the test waits for never held");
            await Task.Delay(5);
        }
    }

    // ---- Conformance ----

    private static async Task ConformanceAsync()
    {
        // Sends of files have their own cases (ProtocolMediaChecks): they cannot be written against the ports alone,
        // because a file's bytes go up first.
        Check(Cases.Keys.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(ProtocolMethods.Catalog.Where(entry => entry.Mutation && !ProtocolMediaChecks.Owns(entry.Name) && !ProtocolAccountChecks.Owns(entry.Name) && !ServerScheduledChecks.Owns(entry.Name) && !StateImportChecks.Owns(entry.Name) && !ServerAdminChecks.Owns(entry.Name) && !HermesChecks.Owns(entry.Name)).Select(entry => entry.Name).OrderBy(name => name, StringComparer.Ordinal)),
            "a catalogue mutation has no conformance case, or a case names a method that is not a catalogue mutation");
        Check(Requests.Select(request => request.Method).Order(StringComparer.Ordinal).SequenceEqual(Cases.Keys.Order(StringComparer.Ordinal)), "the raw requests and the cases name different methods");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        Check(ProtocolMethods.Catalog.Where(entry => entry.Mutation).All(entry => entry.Params!.IsAssignableTo(typeof(MutationParams))), "a mutation's params carry no clientOpId");
        Check(ProtocolMethods.Catalog.Where(entry => !entry.Mutation).All(entry => entry.Params is null || !entry.Params.IsAssignableTo(typeof(MutationParams))), "a read takes mutation params");

        using var wired = new Wired();
        var fake = wired.Fake;
        // A mutation called as a read would take a lost connection for a plain failure, which an outbox reads as "not
        // sent": the read path refuses every catalogue mutation, and nothing is sent.
        foreach (var (method, make) in Requests)
        {
            var before = fake.CallsOf(method);
            try { await wired.Protocol.Client.CallAsync<MutationParams, JsonElement>(method, make(ProtocolClient.NewOperationId())); throw new Exception(method + " was sent as a read."); }
            catch (InvalidOperationException) { }
            try { await wired.Protocol.Client.CallNullableAsync<JsonElement>(method); throw new Exception(method + " was sent as a read."); }
            catch (InvalidOperationException) { }
            Check(fake.CallsOf(method) == before, method + " reached the server as a read");
        }
        Check(ProtocolMethods.Catalog.All(entry => ProtocolMethods.IsMutation(entry.Name) == entry.Mutation), "the read path's refusal is not the catalogue's mutations");
        foreach (var (method, call) in Cases)
        {
            var before = fake.CallsOf(method);
            var expected = Json(await Within(call(wired.Direct)));
            var directArguments = fake.Last[method];
            var served = wired.Protocol.Served.Count(method);
            var actual = Json(await Within(call(wired.Proxied)));
            Check(expected == actual, method + " differs through the transport");
            Check(directArguments.Length > 0 && fake.Last[method] == directArguments, method + " handed the backend other arguments through the transport: " + directArguments + " / " + fake.Last[method]);
            Check(fake.CallsOf(method) == before + 2, method + " did not reach the backend exactly once per call");
            Check(wired.Protocol.Served.Count(method) == served + 1, method + " did not cross the transport exactly once");
            Check(expected.Length > 2, method + " produced no data to compare");
        }
        Console.WriteLine($"PASS All {Cases.Count} mutation methods give the same JSON and the backend the same arguments direct and through proxy, loopback frames and dispatcher, and each reached the backend once per call");

        // A null original text and no snooze moment are values, not omissions: they come out the other side as the same
        // nulls.
        await Within(wired.Messaging.EditAsync("c", "m", null, "t"));
        Check(fake.Last[ProtocolMethods.MessagesEdit] == "c|m|<null>|t");
        await Within(wired.Proxied.Snoozes!.SetAsync("p", "c", null));
        Check(fake.Last[ProtocolMethods.SnoozesSet] == "p|c|<null>");
        Console.WriteLine("PASS A null original text and an ended snooze cross as nulls");
    }

    // A pipe or socket that fails with its own exception (an IOException) once the request may have reached the server:
    // still an unknown outcome, never a plain failure the Outbox would show as not sent.
    private static async Task TransportFailureAfterSendAsync()
    {
        using var client = new ProtocolClient(new FailingChannel(), "test");
        var caught = await Catch(() => client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new("op-io", "chat-1", "Hello")));
        Check(caught is SendException { OutcomeUnknown: true }, "a transport exception after the request went out is an unknown outcome");
        Console.WriteLine("PASS A send whose transport fails with its own exception after handing over the request is reported as an unknown outcome");
    }

    // A server that is up but never answers a request and ignores a cancel for it (a provider call stuck inside the
    // server): once the caller has given up, the call is not left waiting on a connection that looks alive. A send ends
    // as an unknown outcome (the existing path the window reports and never resends), a read as cancelled, and the
    // cleanup of an upload does not hold the failure back.
    private static async Task WithheldAnswerAsync()
    {
        var grace = ProtocolClient.CancelGrace;
        var abortWait = MediaTransfer.AbortWait;
        ProtocolClient.CancelGrace = TimeSpan.FromMilliseconds(300);
        MediaTransfer.AbortWait = TimeSpan.FromMilliseconds(200);
        try
        {
            using var client = new ProtocolClient(new StuckChannel(), "test");
            using var give = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var clock = Stopwatch.StartNew();
            var send = await Catch(() => client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new("op-stuck", "chat-1", "Hello"), give.Token)).WaitAsync(TimeSpan.FromSeconds(5));
            Check(send is SendException { OutcomeUnknown: true, OperationId: "op-stuck" }, $"a send whose answer was withheld ended as {send?.GetType().Name ?? "nothing"}");
            Check(clock.Elapsed < TimeSpan.FromSeconds(5), "the withheld send took " + clock.Elapsed);
            using var giveRead = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var read = await Catch(() => client.CallAsync<ChatIdParams, bool>(ProtocolMethods.ChatsCanMarkRead, new("chat-1"), giveRead.Token)).WaitAsync(TimeSpan.FromSeconds(5));
            Check(read is OperationCanceledException, $"a read whose answer was withheld ended as {read?.GetType().Name ?? "nothing"}");
            // The grace is longer than the abort may take, so it is the abort's own bound that is held to.
            ProtocolClient.CancelGrace = TimeSpan.FromSeconds(30);
            clock.Restart();
            await Within(MediaTransfer.AbortAsync(client, ["upload-1", "upload-2"]));
            Check(clock.Elapsed < TimeSpan.FromSeconds(3), "the abort of an upload the host never answered held the caller for " + clock.Elapsed);
        }
        finally
        {
            ProtocolClient.CancelGrace = grace;
            MediaTransfer.AbortWait = abortWait;
        }
        Console.WriteLine("PASS A host that answers nothing and ignores a cancel does not hold a cancelled call for ever: a send ends as an unknown outcome, a read as cancelled, and an upload's abort is bounded");
    }

    // What a quit waits for beyond the outbox's sends: any mutation handed over and not yet answered, and nothing else.
    private static async Task InFlightAsync()
    {
        var grace = ProtocolClient.CancelGrace;
        ProtocolClient.CancelGrace = TimeSpan.FromMilliseconds(100);
        try
        {
            using var client = new ProtocolClient(new StuckChannel(), "test");
            await Within(client.ConnectAsync());
            Check(client.MutationsInFlight == 0);
            using var give = new CancellationTokenSource();
            var react = Catch(() => client.MutateAsync(ProtocolMethods.MessagesReact, new ReactParams("op-react", "chat-1", "m-1", "👍", false), give.Token));
            using var giveRead = new CancellationTokenSource();
            var read = Catch(() => client.CallAsync<ChatIdParams, bool>(ProtocolMethods.ChatsCanMarkRead, new("chat-1"), giveRead.Token));
            var clock = Stopwatch.StartNew();
            while (client.MutationsInFlight != 1) { if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("the reaction never counted"); await Task.Delay(2); }
            await Task.Delay(50);
            Check(client.MutationsInFlight == 1, "a read counted as a mutation in flight: " + client.MutationsInFlight);
            give.Cancel(); giveRead.Cancel();
            Check(await react.WaitAsync(TimeSpan.FromSeconds(5)) is SendException { OutcomeUnknown: true } && await read.WaitAsync(TimeSpan.FromSeconds(5)) is OperationCanceledException);
            Check(client.MutationsInFlight == 0, "an ended mutation still counted");
        }
        finally { ProtocolClient.CancelGrace = grace; }
        Console.WriteLine("PASS A client counts the mutations it has handed over and has no answer to (a reaction as well as a send), a read not at all, and an ended one no longer");
    }

    // Says hello, then takes every request and says nothing.
    private sealed class StuckChannel : IFrameChannel
    {
        private readonly System.Threading.Channels.Channel<string> incoming = System.Threading.Channels.Channel.CreateUnbounded<string>();
        public System.Threading.Channels.ChannelReader<string> Incoming => incoming.Reader;
        public ValueTask SendAsync(string frame, CancellationToken cancellationToken = default)
        {
            if (frame.Contains("\"t\":\"hello\"", StringComparison.Ordinal))
                incoming.Writer.TryWrite(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "test", Server: HelloFrame.ServerName)));
            return ValueTask.CompletedTask;
        }
        public void Close() => incoming.Writer.TryComplete();
    }

    // Answers the greeting, then fails every request as a broken pipe would.
    private sealed class FailingChannel : IFrameChannel
    {
        private readonly System.Threading.Channels.Channel<string> incoming = System.Threading.Channels.Channel.CreateUnbounded<string>();
        public System.Threading.Channels.ChannelReader<string> Incoming => incoming.Reader;
        public ValueTask SendAsync(string frame, CancellationToken cancellationToken = default)
        {
            if (frame.Contains("\"t\":\"hello\"", StringComparison.Ordinal))
            {
                incoming.Writer.TryWrite(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "test", Server: HelloFrame.ServerName)));
                return ValueTask.CompletedTask;
            }
            throw new IOException("The pipe is broken.");
        }
        public void Close() => incoming.Writer.TryComplete();
    }

    private static async Task OperationIdsAsync()
    {
        var fake = new Fake();
        using var relay = new Relay(All(fake));
        using var client = new ProtocolClient(relay.Client, "0.0.0-test");
        var proxy = new MessagingProxy(client, new ServerStateCache());
        for (var i = 0; i < 5; i++) await Within(proxy.SendTextAsync("chat-1", "same text"));
        await Within(proxy.GetChatAsync("chat-1"));
        var ids = relay.OperationIds();
        Check(ids.Count == 5 && ids.Distinct().Count() == 5, "every call makes a new operation id");
        Check(ids.All(id => Regex.IsMatch(id, "^[0-9a-f]{32}$")), "an operation id is a Guid in N format");
        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 5, "five sends of the same words are five sends");
        Check(relay.Count(relay.ToHost, "req") == 6, "a read carries no operation id and nothing was sent twice");
        Console.WriteLine("PASS Each proxied mutation makes a new operation id (a Guid) per call, even for the same words, and a read carries none");
    }

    // ---- The journal over the wire ----

    private static async Task SequentialRepeatAsync()
    {
        using var raw = new Raw();
        await raw.HelloAsync();
        foreach (var (method, make) in Requests)
        {
            var parameters = Params(make("op-seq-" + method));
            var first = await AskAsync(raw, "a", method, parameters);
            var again = await AskAsync(raw, "b", method, parameters);
            Check(first.Error is null && again.Error is null && first.HasResult && again.HasResult, method);
            Check(first.Result.GetRawText() == again.Result.GetRawText(), method + " answered a repeat differently");
            Check(raw.Fake.CallsOf(method) == 1, method + " reached the backend " + raw.Fake.CallsOf(method) + " times");
        }
        Check(raw.Dispatcher.Journal.Count == Requests.Length);
        Console.WriteLine($"PASS The same clientOpId sent twice in a row reaches the backend once and gets the same answer, for each of the {Requests.Length} mutations");
    }

    private static async Task ConcurrentRepeatAsync()
    {
        var journal = new OperationJournal();
        var fake = new Fake();
        using var one = new Raw(fake, journal);
        using var two = new Raw(fake, journal);
        await one.HelloAsync();
        await two.HelloAsync();
        var entered = new TaskCompletionSource();
        var gate = new TaskCompletionSource();
        fake.Enter = async (_, _) => { entered.TrySetResult(); await gate.Task; };
        var parameters = Params(new SendTextParams("op-concurrent", "chat-1", "Hello"));
        await one.SendAsync($"{{\"t\":\"req\",\"id\":\"a1\",\"method\":\"{ProtocolMethods.MessagesSend}\",\"params\":{parameters}}}");
        await Within(entered.Task);
        // The same operation again on the same connection, and on another connection of the same server, while the
        // first is inside the backend.
        await one.SendAsync($"{{\"t\":\"req\",\"id\":\"a2\",\"method\":\"{ProtocolMethods.MessagesSend}\",\"params\":{parameters}}}");
        await two.SendAsync($"{{\"t\":\"req\",\"id\":\"b1\",\"method\":\"{ProtocolMethods.MessagesSend}\",\"params\":{parameters}}}");
        Check(await one.SilentAsync(200) && await two.SilentAsync(10), "a repeat answers only when the running call does");
        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 1, "a repeat of a running operation started another call");
        gate.SetResult();
        var answers = new List<ResponseFrame> { (ResponseFrame)await one.NextAsync(), (ResponseFrame)await one.NextAsync(), (ResponseFrame)await two.NextAsync() };
        Check(answers.All(answer => answer.Error is null) && answers.Select(answer => answer.Result.GetRawText()).Distinct().Count() == 1, "the three answers are one answer");
        Check(answers.Take(2).Select(answer => answer.Id).Order(StringComparer.Ordinal).SequenceEqual(["a1", "a2"]) && answers[2].Id == "b1", "each answers under its own request id");
        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
        Console.WriteLine("PASS The same clientOpId sent while the first is still running, on the same connection and on another of the same host, waits for that call and reaches the backend once");
    }

    private static async Task DifferentRequestAsync()
    {
        using var raw = new Raw();
        await raw.HelloAsync();
        var send = Params(new SendTextParams("op-x", "chat-1", "first words"));
        var first = await AskAsync(raw, "1", ProtocolMethods.MessagesSend, send);
        Check(first.Error is null && raw.Fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
        foreach (var (method, other) in new (string, string)[]
        {
            (ProtocolMethods.MessagesSend, Params(new SendTextParams("op-x", "chat-1", "other words"))),
            (ProtocolMethods.MessagesSend, Params(new SendTextParams("op-x", "chat-2", "first words"))),
            (ProtocolMethods.MessagesReply, Params(new ReplyParams("op-x", "chat-1", "m-1", "first words"))),
            (ProtocolMethods.ChatsDelete, Params(new ChatMutationParams("op-x", "chat-1"))),
        })
        {
            var refused = await AskAsync(raw, "2", method, other);
            Check(refused.Error is { Code: ProtocolErrorCodes.InvalidRequest }, "the same id for a different request is refused: " + method);
            Check(!refused.Error!.Message.Contains("first words") && !refused.Error.Message.Contains("op-x"), "the refusal echoes nothing of the request");
        }
        Check(raw.Fake.Calls.Values.Sum() == 1, "a refused request still reached the backend");
        // The original is unharmed: asking it again still gets its first answer.
        var again = await AskAsync(raw, "3", ProtocolMethods.MessagesSend, send);
        Check(again.Error is null && again.Result.GetRawText() == first.Result.GetRawText() && raw.Fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
        // Member order and an explicit null do not make a request different; the operation id is not part of it.
        var reordered = "{\"text\":\"first words\",\"chatId\":\"chat-1\",\"clientOpId\":\"op-x\",\"extra\":null}";
        Check((await AskAsync(raw, "4", ProtocolMethods.MessagesSend, reordered)).Error is null && raw.Fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
        Console.WriteLine("PASS The same clientOpId for a different request (other words, chat, method) is refused invalid_request without calling the backend, and does not disturb the original");

        // While it is still running, too.
        var fake = new Fake();
        using var busy = new Raw(fake);
        await busy.HelloAsync();
        var entered = new TaskCompletionSource();
        var gate = new TaskCompletionSource();
        fake.Enter = async (_, _) => { entered.TrySetResult(); await gate.Task; };
        await busy.SendAsync($"{{\"t\":\"req\",\"id\":\"r1\",\"method\":\"{ProtocolMethods.MessagesSend}\",\"params\":{send}}}");
        await Within(entered.Task);
        var during = await AskAsync(busy, "r2", ProtocolMethods.MessagesSend, Params(new SendTextParams("op-x", "chat-1", "changed")));
        Check(during.Id == "r2" && during.Error?.Code == ProtocolErrorCodes.InvalidRequest);
        gate.SetResult();
        Check(await busy.NextAsync() is ResponseFrame { Id: "r1", Error: null });
        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
        Console.WriteLine("PASS A different request under the id of a running operation is refused and the running one finishes");
    }

    private static async Task StoredFailuresAsync()
    {
        var exceptions = new Exception[]
        {
            new BackendException(BackendFailure.Forbidden, "Not allowed here."),
            new BackendException(BackendFailure.Unavailable, "Down.") { Transient = true },
            new SendException(false, "Not sent."),
            new SendException(true, "May have been sent."),
            new FirstMessageRequiredException("Say something first."),
            new NotSupportedException("secret-not-supported"),
            new InvalidOperationException("secret-detail C:\\Users\\someone"),
        };
        foreach (var exception in exceptions)
        {
            var fake = new Fake { Enter = (_, _) => Task.FromException(exception) };
            using var raw = new Raw(fake);
            await raw.HelloAsync();
            var parameters = Params(new SendTextParams("op-fail", "chat-1", "Hello"));
            var first = await AskAsync(raw, "1", ProtocolMethods.MessagesSend, parameters);
            Check(first.Error is not null && first.Error == ProtocolErrors.From(exception), exception.GetType().Name + " is answered as the wire maps it");
            // The backend would succeed now; the operation does not run again.
            fake.Enter = (_, _) => Task.CompletedTask;
            var again = await AskAsync(raw, "2", ProtocolMethods.MessagesSend, parameters);
            Check(again.Error == first.Error && !again.HasResult, "a repeat of a failed operation gets the same error: " + exception.GetType().Name);
            Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 1, "a repeat of a failed operation called the backend again: " + exception.GetType().Name);
            Check(!first.Error!.Message.Contains("secret"));
        }
        Console.WriteLine($"PASS An operation that failed keeps its error: a repeat gets the same error and the backend is not called again ({exceptions.Length} kinds)");
    }

    private static async Task StatusAsync()
    {
        var fake = new Fake();
        using var raw = new Raw(fake);
        await raw.HelloAsync();
        async Task<OpStatus> StatusOf(string id)
        {
            var response = await AskAsync(raw, "s", ProtocolMethods.OpsStatus, $"{{\"clientOpId\":\"{id}\"}}");
            Check(response.Error is null, "ops.status failed: " + response.Error?.Code);
            return response.ResultAs<OpStatus>()!;
        }

        Check(await StatusOf("never-seen") is { State: OpState.Unknown, Result: null, Error: null }, "an id the host never saw is unknown");

        var entered = new TaskCompletionSource();
        var gate = new TaskCompletionSource();
        fake.Enter = async (_, _) => { entered.TrySetResult(); await gate.Task; };
        await raw.SendAsync($"{{\"t\":\"req\",\"id\":\"run\",\"method\":\"{ProtocolMethods.MessagesSend}\",\"params\":{Params(new SendTextParams("op-run", "chat-1", "Hello"))}}}");
        await Within(entered.Task);
        Check(await StatusOf("op-run") is { State: OpState.Running, Result: null, Error: null }, "a call inside the backend is running");
        gate.SetResult();
        var sent = (ResponseFrame)await raw.NextAsync();
        var done = await StatusOf("op-run");
        Check(done.State == OpState.Done && done.Error is null && done.Result is { } stored && stored.GetRawText() == sent.Result.GetRawText(), "a finished operation reports its stored result");
        Check(done.Result!.Value.Deserialize<SendReceipt>(ProtocolJson.Options)!.PendingMessageId == "pending:Hello");

        fake.Enter = (_, _) => Task.FromException(new BackendException(BackendFailure.Forbidden, "Not allowed here."));
        Check((await AskAsync(raw, "f", ProtocolMethods.MessagesSend, Params(new SendTextParams("op-bad", "chat-1", "Hello")))).Error?.Code == ProtocolErrorCodes.Forbidden);
        var failed = await StatusOf("op-bad");
        Check(failed.State == OpState.Failed && failed.Result is null && failed.Error is { Code: ProtocolErrorCodes.Forbidden, Message: "Not allowed here." });

        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 2, "asking about an operation runs nothing");
        Check((await AskAsync(raw, "x", ProtocolMethods.OpsStatus, "{}")).Error?.Code == ProtocolErrorCodes.InvalidRequest);
        Check((await AskAsync(raw, "x", ProtocolMethods.OpsStatus)).Error?.Code == ProtocolErrorCodes.InvalidRequest);
        Console.WriteLine("PASS ops.status answers running, done with the stored result, failed with the stored error, and unknown for an id never seen, and runs nothing");
    }

    // ---- What the caller sees ----

    private static async Task ErrorsAsync()
    {
        var thrown = new List<Exception>();
        foreach (var failure in Enum.GetValues<BackendFailure>())
            foreach (var transient in new[] { false, true })
                thrown.Add(new BackendException(failure, "Safe words for " + failure) { Transient = transient });
        thrown.Add(new SendException(false, "Not sent."));
        thrown.Add(new SendException(true, "May have been sent."));
        thrown.Add(new FirstMessageRequiredException("Say something first."));
        thrown.Add(new NotSupportedException("secret-not-supported"));
        thrown.Add(new OperationCanceledException("secret-cancel"));
        thrown.Add(new InvalidOperationException("secret-detail C:\\Users\\someone\\AppData"));
        thrown.Add(new IOException("secret-io"));

        using var wired = new Wired();
        var seen = 0;
        foreach (var exception in thrown)
        {
            wired.Fake.Enter = (_, _) => Task.FromException(exception);
            foreach (var (method, call) in Cases)
            {
                var caught = await Catch(() => call(wired.Proxied));
                Check(caught is not null, method + " swallowed " + exception.GetType().Name);
                switch (exception)
                {
                    case BackendException backend:
                        Check(caught is BackendException b && b.Failure == backend.Failure && b.Transient == backend.Transient && b.Message == backend.Message, method + " BackendException");
                        break;
                    case SendException send:
                        Check(caught is SendException s && s.OutcomeUnknown == send.OutcomeUnknown && s.Message == send.Message, method + " SendException");
                        break;
                    case FirstMessageRequiredException first:
                        Check(caught is FirstMessageRequiredException f && f.Message == first.Message, method + " FirstMessageRequired");
                        break;
                    case NotSupportedException:
                        Check(caught is NotSupportedException ns && !ns.Message.Contains("secret"), method + " NotSupported");
                        break;
                    case OperationCanceledException:
                        // The backend stopped after it was asked: it may have gone through.
                        Check(caught is SendException { OutcomeUnknown: true } c && c.Message == OperationJournal.UnknownSentence, method + " cancelled in the backend");
                        break;
                    default:
                        // Something the server cannot describe came after the backend was asked: not a failure the
                        // caller may try again.
                        Check(caught is SendException { OutcomeUnknown: true } u && u.Message == ProtocolClient.UncertainSentence && !u.Message.Contains("secret"), method + " internal");
                        break;
                }
                seen++;
            }
        }
        Console.WriteLine($"PASS {seen} (mutation x exception) pairs re-throw what a direct call would: backend failures with their flags, send outcomes, first-message and not-supported; a cancel inside the backend or anything the host cannot describe is an unknown send");
    }

    // A server that is scripted by hand, to see what the client does with answers the real dispatcher never gives.
    private sealed class ScriptedHost : IDisposable
    {
        public IFrameChannel Client { get; }
        public int Requests;
        private readonly IFrameChannel server;

        // `answer` returns the response to send, or null to drop the connection instead.
        public ScriptedHost(Func<RequestFrame, ResponseFrame?> answer)
        {
            var (client, host) = LoopbackChannel.CreatePair();
            Client = client;
            server = host;
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var text in host.Incoming.ReadAllAsync())
                    {
                        if (!Frames.TryParse(text, out var frame, out _)) continue;
                        if (frame is HelloFrame) await host.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "9.9.9", Server: HelloFrame.ServerName)));
                        else if (frame is RequestFrame request)
                        {
                            Interlocked.Increment(ref Requests);
                            if (answer(request) is { } response) await host.SendAsync(Frames.Serialize(response));
                            else host.Close();
                        }
                    }
                }
                catch (Exception) { }
            });
        }

        public void Dispose() => server.Close();
    }

    private static async Task ScriptedHostAsync()
    {
        static ResponseFrame Fail(RequestFrame request, string code, string message = "Host words.", bool unknown = false) =>
            ResponseFrame.Failure(request.Id, new ProtocolError(code, message, OutcomeUnknown: unknown));
        var scripts = new (string Name, Func<RequestFrame, ResponseFrame?> Answer, Func<Exception?, bool> Expect)[]
        {
            ("host says cancelled: nothing was asked of the provider", r => Fail(r, ProtocolErrorCodes.Cancelled), e => e is OperationCanceledException),
            ("host says outcome_unknown", r => Fail(r, ProtocolErrorCodes.OutcomeUnknown, "Maybe."), e => e is SendException { OutcomeUnknown: true, Message: "Maybe." }),
            ("host flags an unknown outcome under another code", r => Fail(r, ProtocolErrorCodes.ServerError, "Maybe.", unknown: true), e => e is SendException { OutcomeUnknown: true }),
            ("host fails internally", r => Fail(r, ProtocolErrorCodes.Internal), e => e is SendException { OutcomeUnknown: true, Message: ProtocolClient.UncertainSentence }),
            ("host sends a code from the future", r => Fail(r, "a_code_from_the_future", "Newer words."), e => e is SendException { OutcomeUnknown: true, Message: ProtocolClient.UncertainSentence }),
            // The host said done: a receipt that cannot be read is a send that went with nothing to look it up by (Done), never retried.
            ("host sends a result that cannot be read", r => new ResponseFrame(r.Id, JsonDocument.Parse("{\"chatId\":5}").RootElement.Clone()), e => e is SendException { OutcomeUnknown: false, Done: true, Message: ProtocolClient.UncertainSentence }),
            ("host sends a null result", r => new ResponseFrame(r.Id, JsonDocument.Parse("null").RootElement.Clone()), e => e is SendException { OutcomeUnknown: false, Done: true, Message: ProtocolClient.UncertainSentence }),
            ("host refuses the request itself", r => Fail(r, ProtocolErrorCodes.InvalidRequest), e => e is BackendException { Failure: BackendFailure.InvalidResponse, Message: ProtocolClient.FailedSentence }),
            ("host does not know the method", r => Fail(r, ProtocolErrorCodes.UnknownMethod), e => e is BackendException { Failure: BackendFailure.InvalidResponse }),
            ("host says the backend refused", r => Fail(r, ProtocolErrorCodes.Forbidden, "Not allowed."), e => e is BackendException { Failure: BackendFailure.Forbidden, Message: "Not allowed." }),
            ("host says it was not sent", r => Fail(r, ProtocolErrorCodes.SendFailed, "Not sent."), e => e is SendException { OutcomeUnknown: false, Message: "Not sent." }),
            ("host drops the connection after reading the request", _ => null, e => e is SendException { OutcomeUnknown: true, Message: ProtocolClient.InterruptedSentence }),
        };
        foreach (var (name, answer, expect) in scripts)
        {
            using var host = new ScriptedHost(answer);
            using var client = new ProtocolClient(host.Client, "0.0.0-test");
            var proxy = new MessagingProxy(client, new ServerStateCache());
            var caught = await Catch(() => proxy.SendTextAsync("chat-1", "Hello"));
            Check(expect(caught), name + ": got " + (caught?.GetType().Name ?? "no exception") + " " + caught?.Message);
            Check(host.Requests == 1, name + ": the client sent the request " + host.Requests + " times");
        }
        Console.WriteLine($"PASS A mutation never counts an answer it cannot trust as a failure it could retry: {scripts.Length} host answers and none is sent twice");
    }

    private static async Task InterruptedAsync()
    {
        var fake = new Fake();
        using var relay = new Relay(All(fake));
        using var client = new ProtocolClient(relay.Client, "0.0.0-test");
        var proxy = new MessagingProxy(client, new ServerStateCache());
        var entered = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        fake.Enter = async (_, ct) => { entered.TrySetResult(); await finish.Task.WaitAsync(ct); };

        var call = proxy.SendTextAsync("chat-1", "Hello");
        await Within(entered.Task);
        client.Close();
        var caught = await Catch(async () => await call);
        Check(caught is SendException { OutcomeUnknown: true, Message: ProtocolClient.InterruptedSentence }, "a send whose channel closed is an unknown send, got " + caught?.GetType().Name);
        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 1, "the backend was asked at most once");
        var ids = relay.OperationIds();
        Check(ids.Count == 1 && relay.Count(relay.ToHost, "req") == 1, "the client did not send it again");

        // The server saw its connection end and let the send it had begun run on (ProtocolDispatcher.OutlivingGrace),
        // so the journal ends with what happened.
        await Task.Delay(100);
        Check(relay.Journal.Lookup(ids[0]).State == OpState.Running, "a send under way outlives its connection");
        finish.SetResult();
        var status = await WaitStatus(relay.Journal, ids[0], s => s.State != OpState.Running);
        Check(status.State == OpState.Done, "and the journal keeps that it went, got " + status.State);
        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 1);

        // A client that reconnects to the same server finds it, by looking, and nothing is run to find out.
        using var later = new Raw(fake, relay.Journal);
        await later.HelloAsync();
        var asked = await AskAsync(later, "s", ProtocolMethods.OpsStatus, $"{{\"clientOpId\":\"{ids[0]}\"}}");
        var found = asked.ResultAs<OpStatus>()!;
        Check(found.State == OpState.Done && found.Result is not null, "a reconnecting client reads that it went, with its receipt");
        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 1);

        // A connection that is already closed fails before anything is sent: that one is certain.
        var after = await Catch(() => proxy.SendTextAsync("chat-1", "Again"));
        Check(after is BackendException { Failure: BackendFailure.Unavailable }, "nothing was sent on a closed connection, so it is a plain failure, got " + after?.GetType().Name);
        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
        Console.WriteLine("PASS A connection lost while a send is outstanding is an unknown send to its client (never a failure), asked of the backend at most once; the host lets it finish and a reconnecting client reads that it went");

        var grace = ProtocolDispatcher.OutlivingGrace;
        ProtocolDispatcher.OutlivingGrace = TimeSpan.FromMilliseconds(300);
        try
        {
            // A send that does not finish within the grace is cut off then, and kept as an unknown outcome.
            var stuck = new Fake();
            using var relay3 = new Relay(All(stuck));
            using var client3 = new ProtocolClient(relay3.Client, "0.0.0-test");
            var entered3 = new TaskCompletionSource();
            stuck.Enter = async (_, ct) => { entered3.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
            var call3 = Catch(() => new MessagingProxy(client3, new ServerStateCache()).SendTextAsync("chat-1", "Hello"));
            await Within(entered3.Task);
            client3.Close();
            await call3;
            var cut = await WaitStatus(relay3.Journal, relay3.OperationIds().Single(), s => s.State != OpState.Running);
            Check(cut.State == OpState.Failed && cut.Error is { Code: ProtocolErrorCodes.OutcomeUnknown, OutcomeUnknown: true }, "a send still running at the grace's end is an unknown outcome");
            Check(ProtocolErrors.ToException(cut.Error!) is SendException { OutcomeUnknown: true }, "and a client turns that into an unknown send, never a retry");
            Check(stuck.CallsOf(ProtocolMethods.MessagesSend) == 1);
            Console.WriteLine("PASS A send still running when its connection's grace ends is cut off and kept as an unknown outcome");

            // The same for every mutation.
            foreach (var (method, call2) in Cases)
            {
                using var wired = new Wired();
                var inside = new TaskCompletionSource();
                wired.Fake.Enter = async (m, ct) => { if (m == method) { inside.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); } };
                var outstanding = Catch(() => call2(wired.Proxied));
                await Within(inside.Task);
                wired.Protocol.Client.Close();
                var result = await outstanding;
                Check(result is SendException { OutcomeUnknown: true }, method + " lost its connection: " + result?.GetType().Name);
                Check(wired.Fake.CallsOf(method) == 1, method);
            }
            Console.WriteLine($"PASS Every one of the {Cases.Count} mutations reports a lost connection as an unknown send");
        }
        finally { ProtocolDispatcher.OutlivingGrace = grace; }
    }

    private static async Task CancelAfterStartAsync()
    {
        var fake = new Fake();
        using var relay = new Relay(All(fake));
        using var client = new ProtocolClient(relay.Client, "0.0.0-test");
        var proxy = new MessagingProxy(client, new ServerStateCache());
        var entered = new TaskCompletionSource();
        fake.Enter = async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
        using var source = new CancellationTokenSource();
        var call = proxy.SendTextAsync("chat-1", "Hello", source.Token);
        await Within(entered.Task);
        source.Cancel();
        var caught = await Catch(async () => await call);
        Check(caught is SendException { OutcomeUnknown: true, Message: OperationJournal.UnknownSentence }, "a send cancelled once the backend had it is an unknown send, got " + caught?.GetType().Name + " " + caught?.Message);
        Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
        var id = relay.OperationIds().Single();
        var status = relay.Journal.Lookup(id);
        Check(status.State == OpState.Failed && status.Error is { Code: ProtocolErrorCodes.OutcomeUnknown, OutcomeUnknown: true }, "and the journal records outcome_unknown, not cancelled");
        Check(relay.Count(relay.ToHost, "cancel") == 1 && relay.Count(relay.ToClient, "res") == 1, "one cancel, one answer");
        // Asking again with the id cannot make it run.
        var ask = await Within(client.OperationStatusAsync(id));
        Check(ask.State == OpState.Failed && fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
        Console.WriteLine("PASS A send cancelled after the backend had it is an unknown outcome (outcome_unknown in the journal, SendException to the caller), not a cancel");

        // A backend that ignores the cancel and finishes has sent it: that result is the answer.
        var ignoring = new Fake();
        using var relay2 = new Relay(All(ignoring));
        using var client2 = new ProtocolClient(relay2.Client, "0.0.0-test");
        var entered2 = new TaskCompletionSource();
        var gate = new TaskCompletionSource();
        ignoring.Enter = async (_, _) => { entered2.TrySetResult(); await gate.Task; };
        using var source2 = new CancellationTokenSource();
        var call2 = new MessagingProxy(client2, new ServerStateCache()).SendTextAsync("chat-9", "Hello", source2.Token);
        await Within(entered2.Task);
        source2.Cancel();
        await Task.Delay(50);
        gate.SetResult();
        var receipt = await Within(call2);
        Check(receipt.ChatId == "chat-9" && receipt.PendingMessageId == "pending:Hello", "a result that was produced is returned although the call was cancelled");
        Check(relay2.Journal.Lookup(relay2.OperationIds().Single()).State == OpState.Done);
        Console.WriteLine("PASS A send whose backend ignores the cancel and finishes is answered with its result");
    }

    private static async Task CancelBeforeStartAsync()
    {
        var journal = new OperationJournal();
        var started = 0;
        Task<byte[]> Call(CancellationToken _) { Interlocked.Increment(ref started); return Task.FromResult("{}"u8.ToArray()); }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var refused = await Catch(() => journal.ExecuteAsync("op-early", "fp", Call, cancelled.Token));
        Check(refused is ProtocolException { Error.Code: ProtocolErrorCodes.Cancelled }, "cancelled before it started is cancelled");
        Check(started == 0, "and the backend was not asked");
        Check(journal.Lookup("op-early") is { State: OpState.Failed, Error.Code: ProtocolErrorCodes.Cancelled });
        // Recorded, so a repeat of that operation is not a second chance to send.
        var repeat = await Catch(() => journal.ExecuteAsync("op-early", "fp", Call, CancellationToken.None));
        Check(repeat is ProtocolException { Error.Code: ProtocolErrorCodes.Cancelled } && started == 0, "a repeat of an operation cancelled before it started answers cancelled and still asks nothing");
        Console.WriteLine("PASS A mutation cancelled before it starts is recorded cancelled and never reaches the backend, and a repeat of it does not either");

        // At the client: a token that is already cancelled sends nothing.
        var fake = new Fake();
        using var relay = new Relay(All(fake));
        using var client = new ProtocolClient(relay.Client, "0.0.0-test");
        var proxy = new MessagingProxy(client, new ServerStateCache());
        Check(await Catch(() => proxy.SendTextAsync("chat-1", "Hello", cancelled.Token)) is OperationCanceledException, "nothing left the process, so it is a plain cancel");
        Check(relay.Count(relay.ToHost, "req") == 0 && fake.Calls.IsEmpty);
        Console.WriteLine("PASS A send whose token is already cancelled sends nothing and is a plain cancel");
    }

    private static async Task DoorChecksAsync()
    {
        using var raw = new Raw();
        await raw.HelloAsync();
        var journal = raw.Dispatcher.Journal;
        var longId = new string('x', 129);
        foreach (var bad in new[]
        {
            (ProtocolMethods.MessagesSend, "{}"),
            (ProtocolMethods.MessagesSend, "{\"chatId\":\"c\",\"text\":\"t\"}"),
            (ProtocolMethods.MessagesSend, "{\"clientOpId\":\"\",\"chatId\":\"c\",\"text\":\"t\"}"),
            (ProtocolMethods.MessagesSend, "{\"clientOpId\":5,\"chatId\":\"c\",\"text\":\"t\"}"),
            (ProtocolMethods.MessagesSend, "{\"clientOpId\":null,\"chatId\":\"c\",\"text\":\"t\"}"),
            (ProtocolMethods.MessagesSend, $"{{\"clientOpId\":\"{longId}\",\"chatId\":\"c\",\"text\":\"t\"}}"),
            (ProtocolMethods.MessagesSend, "{\"clientOpId\":\"op\",\"chatId\":\"c\"}"),
            // A flag or enum left out would read as false or the first value, and ask for something else.
            (ProtocolMethods.MessagesReact, "{\"clientOpId\":\"op\",\"chatId\":\"c\",\"messageId\":\"m\",\"reaction\":\"r\"}"),
            (ProtocolMethods.MessagesDelete, "{\"clientOpId\":\"op\",\"chatId\":\"c\",\"messageId\":\"m\"}"),
            (ProtocolMethods.ChatsSet, "{\"clientOpId\":\"op\",\"chatId\":\"c\",\"value\":true}"),
            (ProtocolMethods.ChatsSet, "{\"clientOpId\":\"op\",\"chatId\":\"c\",\"setting\":\"archived\"}"),
            (ProtocolMethods.ChatsSet, "{\"clientOpId\":\"op\",\"chatId\":\"c\",\"setting\":\"bogus\",\"value\":true}"),
            (ProtocolMethods.ChatsSet, "{\"clientOpId\":\"op\",\"chatId\":\"c\",\"setting\":0,\"value\":true}"),
            (ProtocolMethods.ContactsStartDirect, "{\"clientOpId\":\"op\",\"contact\":" + JsonSerializer.Serialize(ProtocolChecks.Person(true), ProtocolJson.Options) + "}"),
            (ProtocolMethods.GroupsCreate, "{\"clientOpId\":\"op\",\"accountId\":\"a\",\"title\":\"t\"}"),
        })
        {
            var response = await AskAsync(raw, "bad", bad.Item1, bad.Item2);
            Check(response.Error?.Code == ProtocolErrorCodes.InvalidRequest, bad.Item1 + " " + bad.Item2.Replace(longId, "<long>"));
        }
        Check(raw.Fake.Calls.IsEmpty && journal.Count == 0, "a request refused at the door asked nothing of the backend and took up no operation id");
        // 128 characters is the longest id; an ended snooze needs no moment.
        Check((await AskAsync(raw, "ok1", ProtocolMethods.MessagesSend, $"{{\"clientOpId\":\"{new string('y', 128)}\",\"chatId\":\"c\",\"text\":\"t\"}}")).Error is null);
        Check((await AskAsync(raw, "ok2", ProtocolMethods.SnoozesSet, "{\"clientOpId\":\"op-s\",\"profile\":\"p\",\"chatId\":\"c\"}")).Error is null);
        Check(raw.Fake.Last[ProtocolMethods.SnoozesSet] == "p|c|<null>" && journal.Count == 2);
        Console.WriteLine("PASS A mutation with a missing, empty, overlong or mistyped clientOpId, or a missing flag or enum, is refused invalid_request before anything is asked or recorded");

        // A host that has no implementation of the port.
        using var empty = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test");
        var proxy = new MessagingProxy(empty.Client, new ServerStateCache());
        Check(await Catch(() => proxy.SendTextAsync("c", "t")) is NotSupportedException);
        Check(await Catch(() => new DirectoryProxy(empty.Client, new ServerStateCache()).RenameGroupAsync("c", "t")) is NotSupportedException);
        Check(empty.Journal.Count == 0, "and nothing was recorded for it");
        Console.WriteLine("PASS A port the host does not have answers not_supported for a mutation, without recording an operation");
    }

    private static async Task<OpStatus> WaitStatus(OperationJournal journal, string id, Func<OpStatus, bool> until)
    {
        OpStatus status = journal.Lookup(id);
        await WaitUntil(() => until(status = journal.Lookup(id)));
        return status;
    }

    // ---- The journal on its own ----

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Task<byte[]> Ok(CancellationToken _) => Task.FromResult("{\"ok\":true}"u8.ToArray());

    private static async Task PruningAsync()
    {
        // By count: the oldest finished go first.
        var journal = new OperationJournal { MaxEntries = 5 };
        for (var i = 0; i < 8; i++) await journal.ExecuteAsync("op-" + i, "fp", Ok, CancellationToken.None);
        Check(journal.Count == 5, "held " + journal.Count);
        Check(Enumerable.Range(0, 3).All(i => journal.Lookup("op-" + i).State == OpState.Unknown) && Enumerable.Range(3, 5).All(i => journal.Lookup("op-" + i).State == OpState.Done), "the three oldest are gone and the five newest remain");

        // A pruned operation is forgotten, so the same id runs again: that is why the bound is generous and the answer
        // to "unknown" is never a resend.
        var runs = 0;
        await journal.ExecuteAsync("op-0", "fp", _ => { runs++; return Ok(_); }, CancellationToken.None);
        Check(runs == 1 && journal.Count == 5);

        // A running operation is never dropped, whatever the bound.
        var small = new OperationJournal { MaxEntries = 2 };
        var gates = Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource()).ToArray();
        var started = new CountdownEvent(3);
        var running = Enumerable.Range(0, 3).Select(i => small.ExecuteAsync("run-" + i, "fp", async _ => { started.Signal(); await gates[i].Task; return "{}"u8.ToArray(); }, CancellationToken.None)).ToArray();
        await WaitUntil(() => started.IsSet);
        Check(small.Count == 3 && Enumerable.Range(0, 3).All(i => small.Lookup("run-" + i).State == OpState.Running), "running operations are kept beyond the bound");
        foreach (var gate in gates) gate.SetResult();
        await Within(Task.WhenAll(running));
        Check(small.Count <= 3);
        await small.ExecuteAsync("after", "fp", Ok, CancellationToken.None);
        Check(small.Count == 2 && small.Lookup("after").State == OpState.Done, "once they finish, the bound holds again, oldest first");
        Console.WriteLine("PASS The journal holds at most MaxEntries operations, drops the oldest finished first, never drops a running one, and a pruned id is simply unknown");

        // By age: from the moment an operation finished.
        var clock = new Clock();
        var aged = new OperationJournal(clock) { MaxAge = TimeSpan.FromHours(1) };
        await aged.ExecuteAsync("old", "fp", Ok, CancellationToken.None);
        clock.Now += TimeSpan.FromMinutes(40);
        await aged.ExecuteAsync("newer", "fp", Ok, CancellationToken.None);
        clock.Now += TimeSpan.FromMinutes(19);
        Check(aged.Lookup("old").State == OpState.Done && aged.Count == 2, "59 minutes old is kept");
        clock.Now += TimeSpan.FromMinutes(1);
        Check(aged.Lookup("old").State == OpState.Unknown && aged.Lookup("newer").State == OpState.Done && aged.Count == 1, "an hour old is dropped, the newer kept");
        clock.Now += TimeSpan.FromMinutes(45);
        Check(aged.Lookup("newer").State == OpState.Unknown && aged.Count == 0);
        // A new operation prunes too, without anyone asking.
        await aged.ExecuteAsync("a", "fp", Ok, CancellationToken.None);
        clock.Now += TimeSpan.FromHours(2);
        await aged.ExecuteAsync("b", "fp", Ok, CancellationToken.None);
        Check(aged.Count == 1);
        var defaults = new OperationJournal();
        Check(defaults.MaxAge == TimeSpan.FromHours(24) && defaults.MaxEntries == 10_000, "the defaults are 24 hours and 10,000 operations");
        Console.WriteLine("PASS Finished operations are forgotten an hour (here) after they finished, by lookup or by the next operation; the defaults are 24 hours and 10,000");
    }

    private static Task FingerprintAsync()
    {
        static string Of(string method, string json) => OperationJournal.Fingerprint(method, JsonDocument.Parse(json).RootElement);
        var baseline = Of("m", "{\"clientOpId\":\"one\",\"chatId\":\"c\",\"text\":\"t\",\"n\":[1,2],\"o\":{\"b\":1,\"a\":2}}");
        Check(baseline == Of("m", "{\"clientOpId\":\"two\",\"chatId\":\"c\",\"text\":\"t\",\"n\":[1,2],\"o\":{\"b\":1,\"a\":2}}"), "the operation id is not part of what is asked");
        Check(baseline == Of("m", "{\"o\":{\"a\":2,\"b\":1},\"n\":[1,2],\"text\":\"t\",\"chatId\":\"c\"}"), "member order, at any depth, is not");
        Check(baseline == Of("m", "{ \"chatId\" : \"c\", \"text\": \"t\", \"n\": [ 1, 2 ], \"o\": {\"a\":2,\"b\":1}, \"gone\": null }"), "whitespace and a null member are not");
        foreach (var different in new[]
        {
            Of("other", "{\"chatId\":\"c\",\"text\":\"t\",\"n\":[1,2],\"o\":{\"b\":1,\"a\":2}}"),
            Of("m", "{\"chatId\":\"c\",\"text\":\"T\",\"n\":[1,2],\"o\":{\"b\":1,\"a\":2}}"),
            Of("m", "{\"chatId\":\"c\",\"text\":\"t\",\"n\":[2,1],\"o\":{\"b\":1,\"a\":2}}"),
            Of("m", "{\"chatId\":\"c\",\"text\":\"t\",\"n\":[1,2],\"o\":{\"b\":1,\"a\":3}}"),
            Of("m", "{\"chatId\":\"c\",\"text\":\"t\",\"n\":[1,2]}"),
            Of("m", "{\"chatId\":\"c\",\"text\":\"t\",\"n\":[1,2],\"o\":{\"b\":1,\"a\":2},\"extra\":false}"),
        })
            Check(different != baseline, "a different request has the same fingerprint");
        Check(baseline.Length == 64 && Regex.IsMatch(baseline, "^[0-9A-F]{64}$"), "SHA-256, in hex");
        Check(Of("m", "{\"text\":\"a\\u00e9\"}") == Of("m", "{\"text\":\"aé\"}"), "an escaped character is the character");
        Console.WriteLine("PASS The fingerprint is a SHA-256 of the method and the params without clientOpId, written canonically: member order, whitespace and nulls do not change it, any real difference does");
        return Task.CompletedTask;
    }

    private static async Task JournalConcurrencyAsync()
    {
        var journal = new OperationJournal();
        var counts = new ConcurrentDictionary<string, int>();
        const int operations = 20, callers = 10;
        var tasks = Enumerable.Range(0, operations * callers).Select(i => Task.Run(async () =>
        {
            var id = "op-" + i % operations;
            var bytes = await journal.ExecuteAsync(id, "fp-" + id, async _ =>
            {
                counts.AddOrUpdate(id, 1, (_, n) => n + 1);
                await Task.Delay(5);
                return System.Text.Encoding.UTF8.GetBytes("{\"id\":\"" + id + "\"}");
            }, CancellationToken.None);
            return (id, text: System.Text.Encoding.UTF8.GetString(bytes));
        })).ToArray();
        var results = await Within(Task.WhenAll(tasks));
        Check(counts.Count == operations && counts.Values.All(n => n == 1), "each operation ran once among " + callers + " concurrent callers");
        Check(results.All(r => r.text == "{\"id\":\"" + r.id + "\"}"), "every caller got the answer of its own operation");
        Check(journal.Count == operations);

        // A caller waiting on someone else's running operation can give up without stopping it.
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        var owner = journal.ExecuteAsync("slow", "fp", async _ => { entered.TrySetResult(); await gate.Task; return "{}"u8.ToArray(); }, CancellationToken.None);
        await Within(entered.Task);
        using var impatient = new CancellationTokenSource();
        var waiter = journal.ExecuteAsync("slow", "fp", Ok, impatient.Token);
        impatient.Cancel();
        Check(await Catch(async () => await waiter) is ProtocolException { Error.OutcomeUnknown: true }, "a waiter that gives up is told the outcome is unknown");
        Check(journal.Lookup("slow").State == OpState.Running, "the operation it waited for carries on");
        gate.SetResult();
        Check((await Within(owner)).Length == 2 && journal.Lookup("slow").State == OpState.Done);
        Console.WriteLine($"PASS {operations * callers} concurrent callers over {operations} operations run each once, all get their own answer, and a waiter that gives up does not stop the operation");
    }

    private static async Task LogLinesAsync()
    {
        var lines = new List<string>();
        var journal = new OperationJournal(log: line => { lock (lines) lines.Add(line); });
        var fake = new Fake();
        var secret = new SendTextParams("secret-op-id-123", "secret-chat-id-9", "secret words");
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        fake.Enter = async (_, _) => { entered.TrySetResult(); await gate.Task; };
        using var raw = new Raw(fake, journal);
        await raw.HelloAsync();
        var parameters = Params(secret);
        await raw.SendAsync($"{{\"t\":\"req\",\"id\":\"1\",\"method\":\"{ProtocolMethods.MessagesSend}\",\"params\":{parameters}}}");
        await Within(entered.Task);
        await raw.SendAsync($"{{\"t\":\"req\",\"id\":\"2\",\"method\":\"{ProtocolMethods.MessagesSend}\",\"params\":{parameters}}}");
        await WaitUntil(() => { lock (lines) return lines.Contains("protocol journal repeat state=running"); });
        gate.SetResult();
        await raw.NextAsync();
        await raw.NextAsync();
        Check((await AskAsync(raw, "3", ProtocolMethods.MessagesSend, parameters)).Error is null);
        Check((await AskAsync(raw, "4", ProtocolMethods.MessagesSend, Params(secret with { Text = "other secret words" }))).Error?.Code == ProtocolErrorCodes.InvalidRequest);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Catch(() => journal.ExecuteAsync("secret-op-2", "fp", Ok, cancelled.Token));
        var stuck = new TaskCompletionSource();
        var inside = new TaskCompletionSource();
        using var live = new CancellationTokenSource();
        var interrupted = Catch(() => journal.ExecuteAsync("secret-op-3", "fp", async ct => { inside.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return []; }, live.Token));
        await Within(inside.Task);
        live.Cancel();
        await interrupted;
        List<string> written;
        lock (lines) written = [.. lines];
        Check(written.Count >= 5, string.Join(" | ", written));
        foreach (var line in written)
        {
            Check(Regex.IsMatch(line, @"^protocol journal (refused reason=different-request|repeat state=(ended|running)|outcome=(cancelled-before-start|unknown))$"), line);
            Check(!line.Contains("secret"), line);
        }
        Check(new[] { "protocol journal repeat state=running", "protocol journal repeat state=ended", "protocol journal refused reason=different-request",
            "protocol journal outcome=cancelled-before-start", "protocol journal outcome=unknown" }.All(written.Contains), string.Join(" | ", written));
        Console.WriteLine("PASS The journal's log lines are fixed words only: repeat, refusal and the two uncertain outcomes, never an id, a chat or a word of a message");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolMutationChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
