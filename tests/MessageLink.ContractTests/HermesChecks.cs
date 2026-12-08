using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

// Hermes Agent: one thread a Hermes profile over Hermes's chat-completions API server. These checks run against a fake
// Hermes behind an in-process HTTP handler that answers as the real one does (docs/PROVIDERS.md, Hermes): /v1/models
// naming the profile, chat completions as SSE with hermes.tool.progress events, keepalive comments and [DONE], 401 for
// a wrong key, 404 for an unknown profile. Nothing here reaches a network.
internal static class HermesChecks
{

    /// <summary>The Hermes and repeat methods: the other protocol suites leave them to these.</summary>
    public static bool Owns(string method) => method is MessageLink.Protocol.ProtocolMethods.AccountsHermesNewConversation
        or MessageLink.Protocol.ProtocolMethods.RepeatsCreate or MessageLink.Protocol.ProtocolMethods.RepeatsCancel
        or MessageLink.Protocol.ProtocolMethods.AccountsHermesAnswerApproval;

    internal static IEnumerable<(Type Type, object Value)> Samples()
    {
        yield return (typeof(MessageLink.Protocol.HermesChatParams), new MessageLink.Protocol.HermesChatParams("op-2", "hermes:mltest"));
        yield return (typeof(MessageLink.Protocol.RepeatCreateParams), new MessageLink.Protocol.RepeatCreateParams("op-3", "hermes:mltest", "Morning brief é 😀", RepeatRule.Weekdays, 420));
        yield return (typeof(MessageLink.Protocol.RepeatCancelParams), new MessageLink.Protocol.RepeatCancelParams("op-4", "0123abcd"));
        yield return (typeof(MessageLink.Protocol.RepeatAnswer), new MessageLink.Protocol.RepeatAnswer(MessageLink.Protocol.RepeatStatuses.Done, "0123abcd", null, new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero)));
        yield return (typeof(MessageLink.Protocol.HermesApprovalParams), new MessageLink.Protocol.HermesApprovalParams("op-5", "hermes:mltest", "hermes:mltest:0123456789abcdef", true));
        yield return (typeof(MessageLink.Protocol.HermesApprovalAnswer), new MessageLink.Protocol.HermesApprovalAnswer(AgentApprovalStates.Approved));
        yield return (typeof(AgentApproval), new AgentApproval("rm -rf /tmp/scratch é 😀", "recursive delete", AgentApprovalStates.Pending,
            new DateTimeOffset(2026, 11, 16, 12, 5, 0, TimeSpan.Zero), Advised: true));
    }

    public static async Task RunAsync()
    {
        Addresses();
        Bodies();
        await StreamParsingAsync();
        await ContinuityAsync();
        await StreamingAsync();
        await NewConversationAsync();
        await SessionMovedAsync();
        await GreetingAsync();
        await UnreachableAsync();
        await KeyRejectedAsync();
        await InterruptedAsync();
        await ImagesAsync();
        await RefusedNoteUnsavedAsync();
        await ConfigureAsync();
        await SetUpOnThePageAloneAsync();
        await PrivacyLineAsync();
        await KeysNeverLoggedAsync();
        await UncertainAsync();
        await StaleCheckAsync();
        await OlderClientAsync();
        await UnreadableAsync();
        await StoreFailuresAsync();
        await BusySaveAsync();
        await HeldLoadAsync();
        Console.WriteLine("PASS Hermes: addresses, bodies, streaming, continuity, new conversation, failures, images, settings and the privacy line");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // ---- The fake Hermes ----

    /// <summary>A request the fake got: <see cref="Session"/> is a run's session_id, <see cref="Key"/> its
    /// Idempotency-Key, <see cref="Resume"/> an events request's Last-Event-ID.</summary>
    internal sealed record Seen(string Method, string Path, string? Session, string? Authorization, string Body, string? Key = null, string? Resume = null);

    /// <summary> Hermes as v0.23.5 answers: each profile at /p/&lt;name&gt;/v1 (the default at /v1), each with its own
    /// key, and every turn a run (<see cref="MessageLink.SampleServer.FakeHermesRuns"/>) that plays <see
    /// cref="Script"/>: run events as JSON lines (<see cref="Delta"/>, <see cref="Tool"/>, <see cref="Completed"/> and
    /// the others below), and the markers HOLD (wait for <see cref="HoldBeforeEnd"/>), CUT (the event connections
    /// break; the run goes on), SEEN (wait until a reader has every event so far), GONE (Hermes drops the run's
    /// events), TRUNCATE (the events so far are no longer kept, and the connections break), CRASH (Hermes crashed under
    /// it: unknown, events gone), FORGET (Hermes no longer has the run) and STALL (the script ends with the run open).
    /// </summary>
    internal sealed class FakeHermes : HttpMessageHandler
    {
        public Dictionary<string, string> Keys { get; } = new(StringComparer.Ordinal) { ["mltest"] = "key-one", ["default"] = "key-default" };
        public ConcurrentQueue<Seen> Requests { get; } = new();
        public MessageLink.SampleServer.FakeHermesRuns Runs { get; } = new();
        public volatile bool Down;
        /// <summary>Hosts where nothing answers, as if Hermes were at another address.</summary>
        public ConcurrentDictionary<string, bool> DownHosts { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Hosts where every request is answered with this status (500, 503).</summary>
        public ConcurrentDictionary<string, int> ErrorHosts { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>When set, every start is refused with this status, its key checked first.</summary>
        public HttpStatusCode? RefuseStarts { get; set; }
        /// <summary>When set, a profile's key as Hermes reads it on each request (its .env), over <see
        /// cref="Keys"/>.</summary>
        public Func<string, string?>? KeyOf { get; set; }
        /// <summary>The connection breaks after a start went out, before Hermes admitted it.</summary>
        public volatile bool Broken;
        /// <summary>The next this many starts are admitted, then the connection breaks before their answer
        /// arrives.</summary>
        public int LoseStarts;
        /// <summary>When set, a /v1/models check made with a wrong key waits here, so its 401 can arrive after a new
        /// key was saved.</summary>
        public TaskCompletionSource? HoldWrongKeyCheck { get; set; }
        /// <summary>When set, every /v1/models check waits here, whatever its key.</summary>
        public TaskCompletionSource? HoldChecks { get; set; }
        /// <summary>The lines a run plays; null for the default reply.</summary>
        public Func<Seen, IReadOnlyList<string>>? Script { get; set; }
        /// <summary>When set, a run waits here at HOLD, so a check can see it half done.</summary>
        public TaskCompletionSource? HoldBeforeEnd { get; set; }
        /// <summary>When set, the session id a run says it ended in, given the one sent (Hermes moving a conversation);
        /// null says the one sent.</summary>
        public Func<string?, string?>? Echo { get; set; }
        /// <summary>When set, a start's answer waits here, so a check can act while Hermes has the turn but hasn't
        /// answered.</summary>
        public TaskCompletionSource? HoldTurn { get; set; }
        public Seen[] Starts => [.. Requests.Where(r => r.Method == "POST" && r.Path.EndsWith("/v1/runs", StringComparison.Ordinal))];
        public int Turns => Starts.Length;
        /// <summary>The JSON GET /api/sessions/{id}/messages answers for a session id; null (or no function) answers
        /// 404.</summary>
        public Func<string, string?>? SessionMessages { get; set; }
        /// <summary>The answer to POST runs/{id}/approval: a status and its JSON. Null answers as Hermes
        /// does.</summary>
        public Func<Seen, (HttpStatusCode Status, string Json)>? ApprovalReply { get; set; }
        /// <summary>When set, an answer to an approval waits here before Hermes replies.</summary>
        public TaskCompletionSource? HoldApproval { get; set; }
        /// <summary>The connection breaks after an answer to an approval went out: Hermes may have taken it.</summary>
        public volatile bool BreakApproval;
        public Seen[] Approvals => [.. Requests.Where(r => r.Path.EndsWith("/approval", StringComparison.Ordinal))];

        public FakeHermes() => Runs.Produce = PlayAsync;

        public static string Delta(string text) => new JsonObject { ["event"] = "message.delta", ["delta"] = text }.ToJsonString();
        public static string Tool(string tool, string preview) => new JsonObject { ["event"] = "tool.started", ["tool"] = tool, ["preview"] = preview, ["tool_call_id"] = "call_1" }.ToJsonString();
        public static string ToolDone(string tool) => new JsonObject { ["event"] = "tool.completed", ["tool"] = tool, ["duration"] = 0, ["error"] = false, ["tool_call_id"] = "call_1", ["preview"] = "" }.ToJsonString();
        /// <summary>run.completed; its output, when not given, is the words the run streamed.</summary>
        public static string Completed(string? output = null) => new JsonObject { ["event"] = "run.completed", ["completed"] = true, ["partial"] = false, ["interrupted"] = false, ["output"] = output }.ToJsonString();
        /// <summary>run.failed with Hermes's one-line summary (a hard failure: no output), or, with no error, a run
        /// that ended early with its words.</summary>
        public static string Failed(string? error = null) => error is null
            ? new JsonObject { ["event"] = "run.failed", ["completed"] = false, ["partial"] = true, ["interrupted"] = false }.ToJsonString()
            : new JsonObject { ["event"] = "run.failed", ["completed"] = false, ["partial"] = false, ["interrupted"] = false, ["error"] = error, ["output"] = "" }.ToJsonString();
        public static string Cancelled() => new JsonObject { ["event"] = "run.cancelled", ["completed"] = false, ["partial"] = false, ["interrupted"] = true }.ToJsonString();
        public static string Interrupted() => new JsonObject { ["event"] = "run.interrupted", ["error"] = "Gateway shutdown interrupted the run." }.ToJsonString();

        public static IReadOnlyList<string> DefaultReply =>
            [Tool("terminal", "date -u"), ToolDone("terminal"), Delta("\n\nHello"), "HOLD", Delta(" there"), Completed()];

        private async Task PlayAsync(MessageLink.SampleServer.FakeHermesRuns.Run run)
        {
            var seen = (Seen)run.Tag!;
            var hold = HoldBeforeEnd;
            foreach (var line in Script?.Invoke(seen) ?? DefaultReply)
            {
                switch (line)
                {
                    case "HOLD": if (hold is not null) await hold.Task; continue;
                    case "CUT": run.Cut(); continue;
                    case "SEEN":
                        for (var waited = 0; run.Delivered < run.LastSeq && waited < 400; waited++) await Task.Delay(5);
                        continue;
                    case "GONE": run.Drop(); continue;
                    case "TRUNCATE": run.Truncate(long.MaxValue); run.Cut(); continue;
                    case "CRASH": run.Crash(); return;
                    case "FORGET": run.Drop(); run.Forgotten = true; return;
                    case "STALL": return;
                    case "": continue;
                }
                var json = JsonNode.Parse(line)!.AsObject();
                var name = json["event"]?.GetValue<string>();
                if (name is "run.completed" or "run.failed" or "run.cancelled" && json["session_id"] is null) json["session_id"] = Echo?.Invoke(run.Session) ?? run.Session;
                if (name == "approval.request") run.Hold(json);
                else run.Emit(json);
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down) throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused");
            if (DownHosts.ContainsKey(request.RequestUri!.Host)) throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused");
            if (ErrorHosts.TryGetValue(request.RequestUri!.Host, out var errorStatus)) return Json((HttpStatusCode)errorStatus, "{\"error\": \"test\"}");
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var start = request.Method == HttpMethod.Post && path.EndsWith("/v1/runs", StringComparison.Ordinal);
            string? session = null;
            if (start) try { session = JsonNode.Parse(body)?["session_id"]?.GetValue<string>(); } catch (System.Text.Json.JsonException) { }
            var seen = new Seen(request.Method.Method, path, session, request.Headers.Authorization?.ToString(), body,
                request.Headers.TryGetValues(HermesClient.IdempotencyHeader, out var k) ? k.Single() : null,
                request.Headers.TryGetValues("Last-Event-ID", out var r) ? r.Single() : null);
            Requests.Enqueue(seen);
            if (Broken && start) throw new HttpRequestException(HttpRequestError.ResponseEnded, "reset");
            var profile = path.StartsWith("/p/", StringComparison.Ordinal) ? path.Split('/')[2] : "default";
            var key = KeyOf?.Invoke(profile);
            if (key is null && !Keys.TryGetValue(profile, out key))
                return Json(HttpStatusCode.NotFound, "{\"error\": \"Unknown or unconfigured profile\"}");
            if (path.EndsWith("/v1/models", StringComparison.Ordinal) && HoldChecks is { } checkHold) await checkHold.Task.WaitAsync(cancellationToken);
            if (request.Headers.Authorization?.Parameter != key && path.EndsWith("/v1/models", StringComparison.Ordinal) && HoldWrongKeyCheck is { } wrongHold) await wrongHold.Task.WaitAsync(cancellationToken);
            if (request.Headers.Authorization?.Parameter != key)
                return Json(HttpStatusCode.Unauthorized, "{\"error\": {\"message\": \"Invalid gateway API key (API_SERVER_KEY)\", \"type\": \"gateway_auth_error\", \"code\": \"gateway_auth_failed\"}}");
            if (path.EndsWith("/v1/models", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, $"{{\"object\": \"list\", \"data\": [{{\"id\": \"{(profile == "default" ? "hermes-agent" : profile)}\", \"object\": \"model\"}}]}}");
            if (request.Method == HttpMethod.Get && path.Contains("/api/sessions/", StringComparison.Ordinal) && path.EndsWith("/messages", StringComparison.Ordinal))
                return SessionMessages?.Invoke(Uri.UnescapeDataString(path.Split('/')[^2])) is { } rows ? Json(HttpStatusCode.OK, rows)
                    : Json(HttpStatusCode.NotFound, "{\"error\": {\"code\": \"session_not_found\"}}");
            if (path.EndsWith("/approval", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                if (HoldApproval is { } approvalHold) await approvalHold.Task.WaitAsync(cancellationToken);
                if (BreakApproval) throw new HttpRequestException(HttpRequestError.ResponseEnded, "reset");
                if (ApprovalReply?.Invoke(seen) is { } reply) return Json(reply.Status, reply.Json);
            }
            if (start)
            {
                if (body.Contains("\"type\":\"file\"", StringComparison.Ordinal)) return Json(HttpStatusCode.BadRequest, "{\"error\": {\"code\": \"unsupported_content_type\"}}");
                if (RefuseStarts is { } refusal) return Json(refusal, "{\"error\": {\"code\": \"invalid_params\"}}");
                if (HoldTurn is { } turnHold) await turnHold.Task.WaitAsync(cancellationToken);
            }
            var at = path.IndexOf("/v1/", StringComparison.Ordinal);
            Action? lose = start && Interlocked.Decrement(ref LoseStarts) >= 0 ? () => throw new HttpRequestException(HttpRequestError.ResponseEnded, "reset") : null;
            if (start && lose is null) Interlocked.Exchange(ref LoseStarts, 0);
            return await Runs.AnswerAsync(request, profile, at < 0 ? "" : path[(at + 4)..], body, seen, lose) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    internal sealed class Protector : IStateProtector
    {
        /// <summary>When set, the next save waits here (Holding says it is waiting), so a check can land while settings
        /// are being saved.</summary>
        public TaskCompletionSource? Hold { get; set; }
        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>When set, every save fails with it, as a full or failing disk does.</summary>
        public Exception? Fail { get; set; }
        /// <summary>When set, a save fails when this says so of what it would seal.</summary>
        public Func<byte[], bool>? FailWhen { get; set; }
        /// <summary>What a save <see cref="FailWhen"/> refuses throws; a full disk's IOException when unset.</summary>
        public Exception? FailAs { get; set; }

        public async Task<byte[]> ProtectAsync(byte[] value)
        {
            if (Fail is { } failure) throw failure;
            if (FailWhen?.Invoke(value) == true) throw FailAs ?? new IOException("disk full");
            if (Hold is { } hold) { Hold = null; Holding.TrySetResult(); await hold.Task; }
            return value.Select(b => (byte)(b ^ 0x5a)).ToArray();
        }
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5a)).ToArray());
    }

    /// <summary>A backend over the fake, with its feed and typing read into lists, in a folder of its own.</summary>
    internal sealed class Rig : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-hermes-" + Guid.NewGuid().ToString("N"));
        public FakeHermes Hermes { get; } = new();
        /// <summary>The store's protector, whose saves a check can hold.</summary>
        public Protector Sealer { get; } = new();
        public ConcurrentQueue<string> Log { get; } = new();
        public ConcurrentQueue<RealtimeEvent> Events { get; } = new();
        public ConcurrentQueue<TypingUpdate> Typing { get; } = new();
        public HermesBackend Backend { get; private set; } = null!;
        /// <summary>The store under <see cref="Backend"/>, whose retry a check can lengthen.</summary>
        public HermesStore Store { get; private set; } = null!;
        /// <summary>How long the next <see cref="Boot"/>'s backend follows a run before its answer counts as
        /// lost.</summary>
        public TimeSpan FollowFor { get; set; } = TimeSpan.FromDays(1);
        private readonly CancellationTokenSource stop = new();
        private readonly List<Task> running = [];

        public static async Task<Rig> StartAsync(bool configure = true)
        {
            var rig = new Rig();
            rig.Boot();
            if (configure)
            {
                await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one")]);
                // The first check's line is in and told before a check starts, so each sees only what its own steps did
                // (GreetingAsync checks the line).
                string? greeting = null;
                await Until(async () => (greeting = (await rig.Backend.GetMessagesAsync("hermes:mltest")).Items.FirstOrDefault(m => m.Text == HermesBackend.Greeting)?.Id) is not null,
                    "the profile's first line");
                await Until(() => Told(rig.Events.ToArray(), greeting!), "the line told");
                rig.Events.Clear();
            }
            return rig;
        }

        public void Boot()
        {
            Store = new HermesStore(Root, Sealer) { RetryDelay = TimeSpan.FromMilliseconds(20) };
            Backend = new HermesBackend(new Protector(), Store, new HttpClient(Hermes) { Timeout = Timeout.InfiniteTimeSpan }, log: Log.Enqueue)
            { AcceptWait = TimeSpan.FromSeconds(2), FillEvery = TimeSpan.Zero, LoadRetryDelay = TimeSpan.Zero, FollowSteps = [TimeSpan.FromMilliseconds(20)], FollowFor = FollowFor };
            running.Add(Task.Run(() => Backend.RunAsync((change, _) => { Events.Enqueue(change); return Task.CompletedTask; }, stop.Token)));
            running.Add(Task.Run(async () => { try { await foreach (var update in Backend.WatchAsync(stop.Token)) Typing.Enqueue(update); } catch (OperationCanceledException) { } }));
        }

        /// <summary>The message named as changed, then its conversation's row: what every client moves the row
        /// on.</summary>
        public static bool Told(RealtimeEvent[] events, string messageId)
        {
            var at = Array.FindIndex(events, e => e.Kind == RealtimeKind.MessageChanged && e.Ids?.Contains(messageId) == true);
            return at >= 0 && events.Skip(at + 1).Any(e => e.Kind == RealtimeKind.ChatChanged && e.Ids?.Contains("hermes:mltest") == true);
        }

        public async Task RestartAsync()
        {
            await Backend.CloseAsync();
            Boot();
        }

        /// <summary> The thread as saved on disk, read under the backend's own gate. Read beside a turn still running,
        /// a second store would hold the file open while the backend replaces it, and that save would fail the turn.
        /// </summary>
        public Task<HermesThread?> SavedAsync(string profile = "mltest") =>
            Backend.Threads.HoldAsync(_ => new HermesStore(Root, Sealer).ReadThreadAsync(profile));

        /// <summary>The thread after the profile's first line, which <see cref="StartAsync"/> waited for.</summary>
        public async Task<IReadOnlyList<ChatMessage>> MessagesAsync(string chat = "hermes:mltest") =>
            [.. (await Backend.GetMessagesAsync(chat)).Items.Where(m => !(m.Type == "system" && m.Text == HermesBackend.Greeting))];

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            await Backend.CloseAsync();
            try { await Task.WhenAll(running); } catch (OperationCanceledException) { }
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    // ---- Checks ----

    private static void Addresses()
    {
        Check(HermesClient.ParseBase("192.0.2.10:8642")?.ToString() == "http://192.0.2.10:8642/", "a bare host and port");
        Check(HermesClient.ParseBase("http://host:8642/v1")?.ToString() == "http://host:8642/", "an address copied with /v1");
        Check(HermesClient.ParseBase("https://host/hermes/")?.ToString() == "https://host/hermes/", "a path prefix is kept");
        Check(HermesClient.ParseBase("ftp://host") is null && HermesClient.ParseBase("http://user:pw@host") is null && HermesClient.ParseBase("") is null, "only plain http(s)");
        var root = new Uri("http://host:8642/");
        Check(HermesClient.Route(root, "default", "models").ToString() == "http://host:8642/v1/models", "the default profile at /v1");
        Check(HermesClient.Route(root, "mltest", "runs").ToString() == "http://host:8642/p/mltest/v1/runs", "a profile at /p/<name>/v1");
        Check(HermesClient.ValidProfile("mltest") && HermesClient.ValidProfile("a-b_2") && !HermesClient.ValidProfile("../x") && !HermesClient.ValidProfile("Upper")
            && !HermesClient.ValidProfile(""), "profile names");
        Check(HermesIds.ProfileOf("hermes:mltest") == "mltest" && HermesIds.ProfileOf("hermes:mltest:abc") == "mltest" && HermesIds.ProfileOf("instagram:x") is null, "ids");
    }

    private static void Bodies()
    {
        var text = JsonNode.Parse(HermesClient.RunBody("20261116_120000_0badcafe", "hello", []))!.AsObject();
        Check(text.Select(p => p.Key).Order().SequenceEqual(["input", "instructions", "session_id"]), "a run's body: no model (any name but Hermes's own switches models)");
        Check(text["input"]!.GetValue<string>() == "hello" && text["session_id"]!.GetValue<string>() == "20261116_120000_0badcafe", "only the new turn: the session holds the rest");
        Check(text["instructions"]!.GetValue<string>() == HermesClient.RendersMarkdown && HermesClient.RendersMarkdown.Contains("Markdown", StringComparison.Ordinal),
            "as its instructions, the fixed line saying the app renders Markdown");
        Check(text["tools"] is null && text["functions"] is null, "nothing Hermes could call back through");
        var picture = JsonNode.Parse(HermesClient.RunBody("s", "look", ["data:image/png;base64,AAAA"]))!;
        var message = picture["input"]!.AsArray().Single()!;
        var parts = message["content"]!.AsArray();
        Check(message["role"]!.GetValue<string>() == "user" && parts.Count == 2 && parts[0]!["type"]!.GetValue<string>() == "text"
            && parts[1]!["type"]!.GetValue<string>() == "image_url" && parts[1]!["image_url"]!["url"]!.GetValue<string>().StartsWith("data:image/png;base64,"), "pictures as image_url parts of one user message");
    }

    private static async Task StreamParsingAsync()
    {
        static async Task<List<HermesStreamEvent>> Read(params string[] lines)
        {
            var all = new List<HermesStreamEvent>();
            await foreach (var piece in HermesClient.ReadEventsAsync(new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines))), "run_1", null, CancellationToken.None)) all.Add(piece);
            return all;
        }
        string[] Frames(params string[] events) => [": open", "", .. events.SelectMany((e, i) => new[] { $"id: {i}", "data: " + e, "" }), ": keepalive", ""];
        var normal = await Read(Frames([.. FakeHermes.DefaultReply.Where(line => line != "HOLD")]));
        Check(normal.OfType<HermesProgress>().Select(p => p.Status).SequenceEqual(["Using terminal: date -u", ""]), "the tool line, then cleared");
        Check(string.Concat(normal.OfType<HermesDelta>().Select(d => d.Text)) == "\n\nHello there", "the words in order, comments skipped");
        Check(normal.Last() is HermesFinished { Reason: "stop" } && normal.Count(e => e is HermesFinished) == 1, "one end");
        Check(normal.Select(e => e.Seq).SequenceEqual([0L, 1, 2, 3, 4]), "each event with its number, the resume point");
        var cut = await Read(Frames(FakeHermes.Delta("half")));
        Check(cut.Count == 1 && cut[0] is HermesDelta, "a stream that ends without its end says nothing more: the run goes on");
        var ended = await Read(Frames(FakeHermes.Completed("whole"), FakeHermes.Delta("after")));
        Check(ended is [HermesFinished { Reason: "stop", Output: "whole" }], "the end's whole output, and nothing read past it");
        var failed = await Read(Frames(FakeHermes.Failed("HTTP 400: {\"detail\":\"Bad Request\"} secret words here")));
        Check(failed.Single() is HermesFinished { Reason: "error", Error: null, ProviderStatus: 400 }, "a hard failure: the provider's status only, its words never a log word");
        Check((await Read(Frames(FakeHermes.Failed()))).Single() is HermesFinished { Reason: "partial" }, "ended early with no error: partial");
        Check((await Read(Frames(FakeHermes.Cancelled()))).Single() is HermesFinished { Reason: "cancelled" }
            && (await Read(Frames(FakeHermes.Interrupted()))).Single() is HermesFinished { Reason: "restarted" }, "stopped, and Hermes shutting down under it");
        var truncated = await Read(": open", "", "data: {\"event\":\"replay.truncated\",\"run_id\":\"run_1\",\"oldest_retained_seq\":5}", "", "id: 5", "data: " + FakeHermes.Delta("x"), "", "");
        Check(truncated is [HermesEventsGap, HermesDelta { Seq: 5 }], "a gap in the events, then the rest");
        Check(HermesClient.ParseRunEvent("{\"event\":\"run.failed\",\"error\":\"admission_conflict\"}", "run_1") is HermesFinished { Error: "admission_conflict" },
            "Hermes's own code is read as its code");
        Check(HermesClient.ParseRunEvent("{\"event\":\"tool.started\"}", "run_1") is HermesProgress { Status: "" },
            "a tool started with no name or preview is still a tool: progress with no line");
    }

    private static async Task ContinuityAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Backend.SendTextAsync("hermes:mltest", "Remember PELICAN");
        await Until(() => rig.Events.Any(e => e.IsNewMessage == true), "the first reply");
        await rig.Backend.SendTextAsync("hermes:mltest", "What was the word?");
        await Until(() => rig.Events.Count(e => e.IsNewMessage == true) == 2, "the second reply");
        var turns = rig.Hermes.Starts;
        Check(turns.Length == 2 && turns.All(t => t.Path == "/p/mltest/v1/runs" && t.Authorization == "Bearer key-one"), "the profile's route and key");
        Check(turns[0].Session is { Length: > 0 } && turns[0].Session == turns[1].Session, "one Hermes session for the thread");
        Check(System.Text.RegularExpressions.Regex.IsMatch(turns[0].Session!, "^\\d{8}_\\d{6}_[0-9a-f]{8}$"), "a session id in Hermes's own shape");
        Check(turns[1].Body.Contains("What was the word?") && !turns[1].Body.Contains("PELICAN"), "only the new message is sent");
        var messages = await rig.MessagesAsync();
        Check(messages.Select(m => (m.IsOutgoing, m.Text)).SequenceEqual([(true, "Remember PELICAN"), (false, "Hello there"), (true, "What was the word?"), (false, "Hello there")]),
            "the scrollback, the reply trimmed");
        // The session and scrollback survive a restart of the server.
        await rig.RestartAsync();
        await rig.Backend.SendTextAsync("hermes:mltest", "Still there?");
        await Until(() => rig.Hermes.Turns == 3, "the third turn");
        Check(rig.Hermes.Starts[^1].Session == turns[0].Session, "the session is kept across a restart");
        await Until(async () => (await rig.MessagesAsync()).Count == 6, "six messages");
        var summary = await rig.Backend.GetChatAsync("hermes:mltest");
        Check(summary.Network == "Hermes" && summary.Title == "Mltest" && summary.Type == "single" && !summary.IsReadOnly, "the thread's row");
    }

    private static async Task StreamingAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = await rig.Backend.SendTextAsync("hermes:mltest", "hi");
        Check((await rig.Backend.ResolveMessageAsync("hermes:mltest", receipt.PendingMessageId)).Text == "hi", "the receipt resolves at once");
        await Until(() => rig.Typing.Any(t => t.Participants.Any(p => p.Status == "Using terminal: date -u")), "the tool line in the typing indicator");
        await Until(async () => (await rig.MessagesAsync()).Any(m => !m.IsOutgoing && m.Text == "Hello"), "the reply half filled in");
        Check(!rig.Events.Any(e => e.IsNewMessage == true), "no notification for a half reply");
        Check(rig.Events.Any(e => e.Kind == RealtimeKind.MessageChanged && e.IsNewMessage == false), "the half reply shown as it fills");
        Check((await rig.Backend.GetChatAsync("hermes:mltest")).UnreadCount == 0, "a reply still filling in is not unread yet");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(() => rig.Events.Any(e => e.IsNewMessage == true), "the whole reply told as new");
        var reply = (await rig.MessagesAsync()).Last();
        Check(reply.Text == "Hello there" && !reply.IsOutgoing && reply.SenderName == "Mltest", "the whole reply");
        await Until(() => rig.Typing.LastOrDefault()?.Participants.Count == 0, "the typing line ends");
        Check((await rig.Backend.GetChatAsync("hermes:mltest")).UnreadCount == 1, "the reply is unread");
        await rig.Backend.MarkReadAsync("hermes:mltest", reply.Id);
        Check((await rig.Backend.GetChatAsync("hermes:mltest")).UnreadCount == 0, "read here");
        Check(rig.Log.Any(l => l.StartsWith("hermes reply outcome=stop kind=message profile=", StringComparison.Ordinal)), "the reply's log line");
    }

    private static async Task NewConversationAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Backend.SendTextAsync("hermes:mltest", "one");
        await Until(() => rig.Events.Any(e => e.IsNewMessage == true), "a reply");
        var before = rig.Hermes.Starts[^1].Session;
        await rig.Backend.NewConversationAsync("hermes:mltest");
        await rig.Backend.SendTextAsync("hermes:mltest", "two");
        await Until(() => rig.Hermes.Turns == 2, "the second turn");
        var after = rig.Hermes.Starts[^1].Session;
        Check(after is { Length: > 0 } && after != before, "a fresh Hermes session");
        var messages = await rig.MessagesAsync();
        Check(messages[0].Text == "one" && messages.Any(m => m.Type == "system" && m.Text == "New conversation"), "the scrollback stays, with a line where it starts over");
    }

    // Hermes's docs disagree on whether a compaction keeps the session id (compression.in_place, default true) or
    // continues in a new session. A reply echoed under another id moves the thread to it; a new conversation made while
    // that turn ran keeps its own fresh id.
    private static async Task SessionMovedAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Backend.SendTextAsync("hermes:mltest", "one");
        await Until(() => rig.Events.Count(e => e.IsNewMessage == true) == 1, "the first reply");
        var first = rig.Hermes.Starts[^1].Session;
        rig.Hermes.Echo = _ => "20261116_120000_0badcafe";
        await rig.Backend.SendTextAsync("hermes:mltest", "two");
        await Until(() => rig.Events.Count(e => e.IsNewMessage == true) == 2, "the second reply");
        Check(rig.Hermes.Starts[^1].Session == first, "the turn went out under the thread's id");
        Check(rig.Log.Count(l => l.StartsWith("hermes session_moved profile=", StringComparison.Ordinal)) == 1, "the move is logged by tag");
        rig.Hermes.Echo = null;
        await rig.Backend.SendTextAsync("hermes:mltest", "three");
        await Until(() => rig.Hermes.Turns == 3, "the third turn");
        Check(rig.Hermes.Starts[^1].Session == "20261116_120000_0badcafe", "the next turn follows Hermes's id");
        await rig.RestartAsync();
        await rig.Backend.SendTextAsync("hermes:mltest", "four");
        await Until(() => rig.Hermes.Turns == 4, "the fourth turn");
        Check(rig.Hermes.Starts[^1].Session == "20261116_120000_0badcafe", "kept across a restart");

        // A new conversation while a turn is out: Hermes's echo of the old session doesn't take the thread back.
        await Until(async () => (await rig.MessagesAsync()).Count(m => !m.IsOutgoing && m.Text == "Hello there") == 4, "the fourth reply");
        rig.Hermes.HoldTurn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Echo = _ => "20261116_130000_00c0ffee";
        var sending = rig.Backend.SendTextAsync("hermes:mltest", "five");
        await Until(() => rig.Hermes.Turns == 5, "the fifth turn out");
        await rig.Backend.NewConversationAsync("hermes:mltest");
        rig.Hermes.HoldTurn.SetResult();
        rig.Hermes.HoldTurn = null;
        await sending;
        await Until(async () => (await rig.MessagesAsync()).Count(m => !m.IsOutgoing && m.Text == "Hello there") == 5, "the fifth reply");
        rig.Hermes.Echo = null;
        await rig.Backend.SendTextAsync("hermes:mltest", "six");
        await Until(() => rig.Hermes.Turns == 6, "the sixth turn");
        var fresh = rig.Hermes.Starts[^1].Session;
        Check(fresh is { Length: > 0 } && fresh != "20261116_120000_0badcafe" && fresh != "20261116_130000_00c0ffee", "the new conversation's id wins");
    }

    // A profile just added has no activity, so it would sort last and be found only by filtering: its first answer
    // leaves a line of the app's own, once, and spends no Hermes turn; a profile Hermes refuses gets none. After that,
    // the row's activity follows each reply, and both are told as the row moving. A file that can't be read is not
    // taken for one that isn't there: otherwise the thread would start over with the greeting saved over it, taking
    // the session, the report sequence, the handoff, the read mark and the approvals, and unreadable settings would
    // read as none, so the next save would lose every key.
    private static async Task UnreadableAsync()
    {
        await using var rig = await Rig.StartAsync();
        var threadPath = Path.Combine(rig.Root, "threads", "mltest.protected");
        var settingsPath = Path.Combine(rig.Root, "settings.protected");
        var saved = await File.ReadAllBytesAsync(threadPath);
        var original = (await rig.Backend.GetMessagesAsync("hermes:mltest")).Items.Select(m => m.Id).ToArray();
        static string[] Aside(string path) => Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".unreadable-*");

        // Damaged: moved aside whole, and a new thread starts in its place.
        await rig.Backend.CloseAsync();
        byte[] garbage = [.. "not a thread"u8];
        await File.WriteAllBytesAsync(threadPath, garbage);
        rig.Log.Clear();
        rig.Boot();
        await rig.Backend.GetMessagesAsync("hermes:mltest");
        Check(Aside(threadPath) is [var moved] && File.ReadAllBytes(moved).SequenceEqual(garbage), "the damaged thread was not kept aside");
        Check(rig.Log.Contains("hermes store unreadable file=thread outcome=moved_aside error=JsonException"), "the move was not logged by kind");
        Check((await rig.Backend.GetSendPermissionAsync("hermes:mltest")).Allowed, "a thread moved aside still refused sends");
        foreach (var file in Aside(threadPath)) File.Delete(file);

        // There but not readable: held. Nothing is saved over it while it can't be read, sends and New conversation are
        // refused before anything changes, and once it can be read again the next try reads it back instead of waiting
        // for a restart.
        await rig.Backend.CloseAsync();
        await File.WriteAllBytesAsync(threadPath, saved);
        rig.Log.Clear();
        using (new FileStream(threadPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rig.Boot();
            await rig.Backend.GetMessagesAsync("hermes:mltest");
            Check(rig.Log.Any(l => l.StartsWith("hermes store unreadable file=thread outcome=held error=", StringComparison.Ordinal)), "the held file was not logged");
            Check(Aside(threadPath).Length == 0, "a file that could not be read was moved aside");
            Check(await rig.Backend.GetSendPermissionAsync("hermes:mltest") is { Allowed: false, Reason.Text: "This conversation's history couldn't be opened. Try again later." },
                "a held thread took sends");
            try { await rig.Backend.SendTextAsync("hermes:mltest", "words"); throw new Exception("A held thread sent"); }
            catch (SendException refused) { Check(!refused.OutcomeUnknown, "the refusal was not certain"); }
            try { await rig.Backend.NewConversationAsync("hermes:mltest"); throw new Exception("A held thread started over"); }
            catch (IOException) { }
            // Refused before anything changes: the thread in memory does not take the new session and its note while
            // the save is refused.
            Check((await rig.Backend.GetMessagesAsync("hermes:mltest")).Items.All(m => m.Text != HermesBackend.NewConversationNote), "a refused new conversation changed the thread");
            await Until(() => rig.Backend.AnyConnected, "the profile checked");
            // Fixed: a greeting that should not be sent has no event to wait for, only time for it to go out.
            await Task.Delay(100);
            Check(!rig.Log.Any(l => l.StartsWith("hermes greeted", StringComparison.Ordinal)) && rig.Hermes.Turns == 0,
                "a held thread was greeted or sent to");
        }
        Check(File.ReadAllBytes(threadPath).SequenceEqual(saved), "the held thread was written over");
        Check((await rig.Backend.GetSendPermissionAsync("hermes:mltest")).Allowed, "a thread readable again still refused sends");
        Check(rig.Log.Contains("hermes thread_read_again profile=" + HermesBackend.Tag("mltest") + " restored=yes"), "the thread read again was not logged");
        Check(original.Length > 0 && (await rig.Backend.GetMessagesAsync("hermes:mltest")).Items.Select(m => m.Id).SequenceEqual(original), "the thread read again is not the saved one");
        Check(File.ReadAllBytes(threadPath).SequenceEqual(saved), "reading the thread again wrote it");

        // Settings that don't open: moved aside with their keys, never saved over.
        await rig.Backend.CloseAsync();
        var settings = await File.ReadAllBytesAsync(settingsPath);
        byte[] damaged = [.. settings.Take(settings.Length / 2)];
        await File.WriteAllBytesAsync(settingsPath, damaged);
        rig.Boot();
        await rig.Backend.LoadAsync();
        Check(!rig.Backend.Configured && Aside(settingsPath) is [var keys] && File.ReadAllBytes(keys).SequenceEqual(damaged), "damaged settings were not kept aside");
    }

    // Settings or report tokens that are there but can't be read do not load as none with the load counted as done,
    // which would leave Hermes unconfigured, and every report token unknown, until the server restarted. The next use
    // after the file can be read loads it.
    private static async Task HeldLoadAsync()
    {
        await using var rig = await Rig.StartAsync();
        var settingsPath = Path.Combine(rig.Root, "settings.protected");
        var reportsPath = Path.Combine(rig.Root, "reports.protected");
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var hash = AgentReportRules.Hash(token);
        Check(rig.Backend.ReportTokenPlace(hash) is not null, "the token was not known to begin with");
        var settings = await File.ReadAllBytesAsync(settingsPath);
        var reports = await File.ReadAllBytesAsync(reportsPath);

        await rig.Backend.CloseAsync();
        rig.Log.Clear();
        using (new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rig.Boot();
            await rig.Backend.LoadAsync();
            Check(!rig.Backend.Configured && rig.Log.Any(l => l.StartsWith("hermes loaded configured=0", StringComparison.Ordinal) && l.EndsWith(" held=settings", StringComparison.Ordinal)),
                "held settings were not said as held");
        }
        await rig.Backend.LoadAsync();
        Check(rig.Backend.Configured && rig.Backend.State.Agents.Single().Name == "mltest", "settings readable again were not loaded");
        Check((await rig.Backend.GetMessagesAsync("hermes:mltest")).Items.Any(m => m.Text == HermesBackend.Greeting), "the thread was not loaded with them");
        Check(rig.Backend.ReportTokenPlace(hash) is not null, "the token was not known once the settings loaded");

        await rig.Backend.CloseAsync();
        rig.Log.Clear();
        using (new FileStream(reportsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rig.Boot();
            await rig.Backend.LoadAsync();
            Check(rig.Backend.Configured && rig.Backend.ReportTokenPlace(hash) is null && rig.Log.Any(l => l.EndsWith(" held=reports", StringComparison.Ordinal)),
                "held report tokens were not said as held");
            await rig.Backend.LoadAsync();
        }
        // The door asks without loading: its question starts the load, and the next report finds its token.
        _ = rig.Backend.ReportTokenPlace(hash);
        await rig.Backend.LoadAsync();
        Check(rig.Backend.ReportTokenPlace(hash) is not null, "report tokens readable again were not loaded");
        Check(File.ReadAllBytes(settingsPath).SequenceEqual(settings) && File.ReadAllBytes(reportsPath).SequenceEqual(reports), "a held file was written");
    }

    // Only damaged sealed bytes are moved aside. A file or key that couldn't be read, or a protector that failed for
    // its own reasons, holds the file as it is: escaping, those would fault the backend's load for the rest of the run,
    // and a key file loosened while the server runs would move every good file aside.
    private static async Task StoreFailuresAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-hermes-store-" + Guid.NewGuid().ToString("N"));
        var threadPath = Path.Combine(root, "threads", "mltest.protected");
        static string[] Aside(string path) => Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".unreadable-*");
        var thread = new HermesThread("mltest", "session-1", [new("m1", DateTimeOffset.UnixEpoch, true, "kept")]);
        try
        {
            var failing = new FailingProtector(new Protector());
            var store = new HermesStore(root, failing) { RetryDelay = TimeSpan.Zero };
            await store.SaveThreadAsync(thread);
            var saved = File.ReadAllBytes(threadPath);
            foreach (var failure in new Exception[]
            {
                new IOException("key file locked"), new UnauthorizedAccessException(),
                new System.Runtime.InteropServices.COMException("service", unchecked((int)0x80090034)), new InvalidOperationException(),
                // Failed authentication or decryption may only mean a different key: the file stays where it is.
                new System.Security.Cryptography.CryptographicException("failed authentication"), new InvalidDataException("a key file of the wrong mode"),
            })
            {
                failing.Next = failure;
                Check(await store.ReadThreadAsync("mltest") is null && store.ThreadHeld("mltest"), $"{failure.GetType().Name} from the protector was not held");
                try { await store.SaveThreadAsync(thread with { SessionId = "session-2" }); throw new Exception($"A save went over a file held for {failure.GetType().Name}"); }
                catch (IOException) { }
                Check(Aside(threadPath).Length == 0 && File.ReadAllBytes(threadPath).SequenceEqual(saved), $"{failure.GetType().Name} from the protector changed the file");
                failing.Next = null;
                Check(await store.ReadThreadAsync("mltest") is { SessionId: "session-1" } && !store.ThreadHeld("mltest"), "a file readable again was not read");
            }
            // A value whose framing the protector refused (Windows data protection's blob that doesn't parse) is
            // damaged for certain.
            failing.Next = SealedFraming.Damaged(new System.Security.Cryptography.CryptographicException("The protected value is damaged."));
            Check(await store.ReadThreadAsync("mltest") is null && !store.ThreadHeld("mltest") && Aside(threadPath) is [var moved] && File.ReadAllBytes(moved).SequenceEqual(saved),
                "a value whose framing was refused was not moved aside");
            failing.Next = null;
            foreach (var aside in Aside(threadPath)) File.Delete(aside);
            await File.WriteAllBytesAsync(threadPath, []);
            Check(await store.ReadThreadAsync("mltest") is null && !store.ThreadHeld("mltest") && Aside(threadPath) is [_], "an empty file was not moved aside");
            foreach (var aside in Aside(threadPath)) File.Delete(aside);

            // The server's key-file protector: a value cut short is damaged; a key file that can't be used is not the
            // value's fault.
            var keyPath = Path.Combine(root, "state.key");
            var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            await File.WriteAllBytesAsync(keyPath, key);
            store = new HermesStore(root, new MessageLink.App.Services.FileKeyStateProtector(keyPath)) { RetryDelay = TimeSpan.Zero };
            await store.SaveThreadAsync(thread);
            saved = File.ReadAllBytes(threadPath);
            await File.WriteAllBytesAsync(keyPath, key[..31]);
            Check(await store.ReadThreadAsync("mltest") is null && store.ThreadHeld("mltest") && Aside(threadPath).Length == 0 && File.ReadAllBytes(threadPath).SequenceEqual(saved),
                "a key file of the wrong length moved the file aside");
            await File.WriteAllBytesAsync(keyPath, key);
            Check(await store.ReadThreadAsync("mltest") is { SessionId: "session-1" }, "the file did not read once the key file was right");
            // Another key fails authentication exactly as damage past the header does: held, never moved aside, and
            // read once the key is back.
            await File.WriteAllBytesAsync(keyPath, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            Check(await store.ReadThreadAsync("mltest") is null && store.ThreadHeld("mltest") && Aside(threadPath).Length == 0 && File.ReadAllBytes(threadPath).SequenceEqual(saved),
                "a value sealed under another key was moved aside");
            await File.WriteAllBytesAsync(keyPath, key);
            Check(await store.ReadThreadAsync("mltest") is { SessionId: "session-1" } && !store.ThreadHeld("mltest"), "the file did not read once its key was back");
            // Its own framing wrong: too short for the header, or without the prefix.
            foreach (var damaged in new[] { saved[..20], [.. "XXXX"u8, .. saved[4..]] })
            {
                await File.WriteAllBytesAsync(threadPath, damaged);
                Check(await store.ReadThreadAsync("mltest") is null && !store.ThreadHeld("mltest") && Aside(threadPath) is [var cut] && File.ReadAllBytes(cut).SequenceEqual(damaged),
                    "a value whose framing is wrong was not moved aside");
                foreach (var aside in Aside(threadPath)) File.Delete(aside);
            }

            // A file this account may not look at, in a folder it may not list: File.Exists says no, yet it is not
            // taken for missing and saved over.
            if (OperatingSystem.IsWindows())
            {
                await store.SaveThreadAsync(thread);
                saved = File.ReadAllBytes(threadPath);
                var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
                var folder = new DirectoryInfo(Path.GetDirectoryName(threadPath)!);
                var file = new FileInfo(threadPath);
                var folderRule = new System.Security.AccessControl.FileSystemAccessRule(user, System.Security.AccessControl.FileSystemRights.ListDirectory,
                    System.Security.AccessControl.AccessControlType.Deny);
                var fileRule = new System.Security.AccessControl.FileSystemAccessRule(user,
                    System.Security.AccessControl.FileSystemRights.ReadData | System.Security.AccessControl.FileSystemRights.ReadAttributes, System.Security.AccessControl.AccessControlType.Deny);
                var fileAcl = file.GetAccessControl(); fileAcl.AddAccessRule(fileRule); file.SetAccessControl(fileAcl);
                var folderAcl = folder.GetAccessControl(); folderAcl.AddAccessRule(folderRule); folder.SetAccessControl(folderAcl);
                try
                {
                    Check(!File.Exists(threadPath), "the file could still be seen, so this case shows nothing");
                    Check(await store.ReadThreadAsync("mltest") is null && store.ThreadHeld("mltest"), "a file that could not be looked at was taken for missing");
                    try { await store.SaveThreadAsync(thread with { SessionId = "session-2" }); throw new Exception("A save went over a file that could not be looked at"); }
                    catch (IOException) { }
                }
                finally
                {
                    folderAcl = folder.GetAccessControl(); folderAcl.RemoveAccessRule(folderRule); folder.SetAccessControl(folderAcl);
                    fileAcl = file.GetAccessControl(); fileAcl.RemoveAccessRule(fileRule); file.SetAccessControl(fileAcl);
                }
                Check(File.ReadAllBytes(threadPath).SequenceEqual(saved), "a file that could not be looked at was written over");
            }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    // A save whose file another process holds open past the retry (an indexer, antivirus, a backup) is refused,
    // with the file and its folder as they were. Only the replace is tried again: a protector's failure is
    // refused at once, though it too is an IOException.
    private static async Task BusySaveAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-hermes-busy-" + Guid.NewGuid().ToString("N"));
        var threadPath = Path.Combine(root, "threads", "mltest.protected");
        var thread = new HermesThread("mltest", "session-1", [new("m1", DateTimeOffset.UnixEpoch, true, "kept")]);
        var log = new ConcurrentQueue<string>();
        var sealer = new Protector();
        var store = new HermesStore(root, sealer) { RetryDelay = TimeSpan.FromMilliseconds(20), Log = log.Enqueue };
        try
        {
            await store.SaveThreadAsync(thread);
            var saved = File.ReadAllBytes(threadPath);
            using (new FileStream(threadPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { await store.SaveThreadAsync(thread with { SessionId = "session-2" }); throw new Exception("A save over a file held open answered"); }
                catch (Exception refused) when (refused is IOException or UnauthorizedAccessException) { }
            }
            Check(log.Count(l => l.StartsWith("hermes store busy file=thread step=replace outcome=retry", StringComparison.Ordinal)) == 1, "the replace was not tried once more");
            Check(File.ReadAllBytes(threadPath).SequenceEqual(saved) && Directory.GetFiles(Path.GetDirectoryName(threadPath)!) is [var only] && only == threadPath,
                "a refused save changed what is on disk");
            log.Clear();
            sealer.Fail = new IOException("disk full");
            try { await store.SaveThreadAsync(thread with { SessionId = "session-3" }); throw new Exception("A save whose sealing failed answered"); }
            catch (IOException) { }
            sealer.Fail = null;
            Check(log.IsEmpty && File.ReadAllBytes(threadPath).SequenceEqual(saved), "a protector's failure was tried again");
            await store.SaveThreadAsync(thread with { SessionId = "session-4" });
            Check(await store.ReadThreadAsync("mltest") is { SessionId: "session-4" }, "the file let go did not save");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private sealed class FailingProtector(IStateProtector inner) : IStateProtector
    {
        public Exception? Next { get; set; }
        public Task<byte[]> ProtectAsync(byte[] value) => inner.ProtectAsync(value);
        public Task<byte[]> UnprotectAsync(byte[] value) => Next is { } failure ? throw failure : inner.UnprotectAsync(value);
    }

    private static async Task GreetingAsync()
    {
        await using var rig = await Rig.StartAsync(configure: false);
        rig.Hermes.HoldChecks = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one"), new("other", "wrong")]);
        Check((await rig.Backend.GetChatAsync("hermes:mltest")).LastActivity is null, "nothing yet before the first check");

        // A check made with the old key that answers while a new key is being saved is not the new key's first
        // answer. The new key here is refused, so a line would say "connected" for settings Hermes never took.
        await Until(() => rig.Hermes.Requests.Any(r => r.Path == "/p/mltest/v1/models"), "the old key's check, held");
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sealer.Hold = save;
        var saving = rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-two"), new("other", null)]);
        await Within(rig.Sealer.Holding.Task);
        rig.Hermes.HoldChecks.SetResult();
        // Fixed: the held check's answer is applied only after the check has had time to return, and nothing signals that.
        await Task.Delay(100);
        save.SetResult();
        await saving;
        await Until(() => rig.Backend.State.Agents.Single(a => a.Name == "mltest").Status == "key_rejected", "the new key refused");
        // Fixed: a line from the old key that should not be written has no event to wait for, only time for it to land.
        await Task.Delay(50);
        Check((await rig.Backend.GetMessagesAsync("hermes:mltest")).Items.Count == 0, "no line from the old key's answer");
        Check(!rig.Log.Any(l => l.StartsWith("hermes greeted", StringComparison.Ordinal)), "nobody greeted");

        // The right key again: its first answer leaves the line.
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one"), new("other", null)]);
        ChatMessage? line = null;
        await Until(async () => (line = (await rig.Backend.GetMessagesAsync("hermes:mltest")).Items.SingleOrDefault()) is not null, "the first line");
        Check(line is { Type: "system", Text: HermesBackend.Greeting, IsOutgoing: false }, "a line of ours");
        var row = await rig.Backend.GetChatAsync("hermes:mltest");
        Check(row.LastActivity == line!.Timestamp && row.UnreadCount == 0 && row.Preview?.Id == line.Id, "the row has an activity, nothing unread");
        await Until(() => Rig.Told(rig.Events.ToArray(), line.Id), "the line told as the row moving");
        Check(!rig.Events.Any(e => e.IsNewMessage == true), "no notification for it");
        Check(rig.Hermes.Turns == 0, "no Hermes turn spent");
        await Until(() => rig.Backend.State.Agents.Single(a => a.Name == "other").Status == "no_profile", "the refused profile checked");
        // Fixed: a line that should not be written has no event to wait for, only time for it to land.
        await Task.Delay(50);
        Check((await rig.Backend.GetMessagesAsync("hermes:other")).Items.Count == 0, "no line for a profile Hermes refused");

        // Once: a restart's first check finds the line.
        await rig.RestartAsync();
        await Until(() => rig.Log.Count(l => l.StartsWith("hermes profile state=connected", StringComparison.Ordinal)) >= 2, "the restart's first check");
        // Fixed: a second greeting that should not be written has no event to wait for, only time for it to land.
        await Task.Delay(50);
        Check((await rig.Backend.GetMessagesAsync("hermes:mltest")).Items.Select(m => m.Id).SequenceEqual([line.Id]), "still the one line after a restart");
        Check(rig.Log.Count(l => l.StartsWith("hermes greeted", StringComparison.Ordinal)) == 1, "greeted once");

        // A reply moves the row: its activity is the reply's, told as the reply streams and again when it is whole.
        rig.Events.Clear();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = await rig.Backend.SendTextAsync("hermes:mltest", "hi");
        await Until(() => Rig.Told(rig.Events.ToArray(), sent.PendingMessageId), "the question told");
        var asked = await rig.Backend.GetChatAsync("hermes:mltest");
        Check(asked.LastActivity > line.Timestamp, "the question moves the row");
        ChatMessage? half = null;
        await Until(async () => (half = (await rig.Backend.GetMessagesAsync("hermes:mltest")).Items.LastOrDefault(m => !m.IsOutgoing && m.Text == "Hello")) is not null, "the reply filling in");
        await Until(() => rig.Events.Any(e => e.Kind == RealtimeKind.MessageChanged && e.Ids?.Contains(half!.Id) == true), "the half reply told");
        Check((await rig.Backend.GetChatAsync("hermes:mltest")).LastActivity == half!.Timestamp, "the half reply moves the row");
        rig.Events.Clear();
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(() => Rig.Told(rig.Events.ToArray(), half.Id), "the whole reply told as the row moving");
        var answered = await rig.Backend.GetChatAsync("hermes:mltest");
        Check(answered.LastActivity == half.Timestamp && answered.Preview is { Text: "Hello there" } && answered.UnreadCount == 1, "the row says the whole reply");
    }

    private static async Task UnreachableAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.Down = true;
        SendException? refused = null;
        try { await rig.Backend.SendTextAsync("hermes:mltest", "anyone?"); }
        catch (SendException failure) { refused = failure; }
        Check(refused is { OutcomeUnknown: false, Message: "Hermes isn't reachable." }, "a plain refusal the composer keeps");
        var messages = await rig.MessagesAsync();
        Check(!messages.Any(m => m.IsOutgoing) && messages.Single().Type == "system" && messages.Single().Text == "Hermes isn't reachable.", "the note in the thread, the message not kept");
        // The server's history copies what it is told changed: a message Hermes refused before the send answered is
        // told only as taken out. The send taking it out and the turn's end race for the thread, so a few sends try
        // both orders.
        for (var i = 0; i < 8; i++)
            try { await rig.Backend.SendTextAsync("hermes:mltest", "anyone? " + i); }
            catch (SendException) { }
        await Until(async () => (await rig.MessagesAsync()).Count == 9 && rig.Events.Count(e => e.Kind == RealtimeKind.MessageDeleted) == 9, "every refusal said");
        var notes = (await rig.MessagesAsync()).Select(m => m.Id).ToHashSet();
        await Until(() => notes.All(id => Rig.Told(rig.Events.ToArray(), id)), "every note told");
        Check(rig.Events.Where(e => e.Kind == RealtimeKind.MessageChanged).SelectMany(e => e.Ids!).All(notes.Contains), "a refused message was told as changed");
        Check(rig.Backend.State.Agents.Single().Status == "unreachable", "the profile's state");
        // Asked again on Hermes's slow steps, never in a fast loop.
        var models = rig.Hermes.Requests.Count(r => r.Path.EndsWith("/models"));
        // Fixed: a retry that should not happen has no event to wait for, only time for it to arrive.
        await Task.Delay(300);
        Check(rig.Hermes.Requests.Count(r => r.Path.EndsWith("/models")) == models, "no fast retry");
    }

    private static async Task KeyRejectedAsync()
    {
        await using var rig = await Rig.StartAsync(configure: false);
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "wrong")]);
        await Until(() => rig.Backend.State.Agents.Single().Status == "key_rejected", "the key refused by the check");
        var permission = await rig.Backend.GetSendPermissionAsync("hermes:mltest");
        Check(!permission.Allowed && permission.Reason.Text.Contains("rejected", StringComparison.Ordinal), "the composer says the key was refused");
        Check(rig.Hermes.Turns == 0, "nothing is sent with a refused key");
        var checks = rig.Hermes.Requests.Count;
        // Fixed: a request that should not be made has no event to wait for, only time for it to arrive.
        await Task.Delay(200);
        Check(rig.Hermes.Requests.Count == checks, "a refused key is not asked again until it changes");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one")]);
        await Until(() => rig.Backend.State.Agents.Single().Status == "connected", "a new key checked at once");
        Check(rig.Backend.State.Agents.Single().Title == "Mltest", "a profile is called by its own name, whatever model it reports");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("nosuch", "key-one")]);
        await Until(() => rig.Backend.State.Agents.Single().Status == "no_profile", "an unknown profile");
    }

    // How a run ends that isn't whole, each said once in the thread, with what came kept.
    private static async Task InterruptedAsync()
    {
        await using var rig = await Rig.StartAsync();
        async Task Ends(string send, string[] script, string note, string? kept, string outcome)
        {
            rig.Hermes.Script = _ => script;
            await rig.Backend.SendTextAsync("hermes:mltest", send);
            await Until(async () => (await rig.MessagesAsync()).LastOrDefault()?.Text == note, "the note: " + note);
            var messages = await rig.MessagesAsync();
            Check(kept is null || messages.Any(m => !m.IsOutgoing && m.Type is null && m.Text == kept), "what came stays: " + note);
            Check(rig.Log.Any(l => l.StartsWith($"hermes reply outcome={outcome} ", StringComparison.Ordinal)), "logged as " + outcome);
        }
        // A reply that ended early (a length limit, the iteration budget): runs can't say which, so the thread says it
        // stopped before finishing.
        await Ends("report", [FakeHermes.Delta("Long report"), FakeHermes.Failed()], "Hermes stopped before finishing its reply.", "Long report", "partial");
        await Ends("go", [FakeHermes.Delta("Partial"), FakeHermes.Cancelled()], "Hermes stopped this reply.", "Partial", "cancelled");
        await Ends("on", [FakeHermes.Delta("Half"), FakeHermes.Interrupted()], "Hermes restarted before it finished this reply.", "Half", "restarted");
        await Ends("fail", [FakeHermes.Failed("Some provider trouble")], "Hermes couldn't finish its reply.", null, "error");
        Check(rig.Hermes.Turns == 4, "never resent");
        Check((await rig.MessagesAsync()).Where(m => m.IsOutgoing).All(m => m.Delivery.SendState == "SUCCESS"), "each message stays sent");
        await Ends("again", [FakeHermes.Failed("admission_conflict")], "Hermes was busy with another message in this conversation. Send it again.", null, "error");
        Check((await rig.MessagesAsync()).Last(m => m.IsOutgoing && m.Text == "again").Delivery.SendState == "FAILED", "the prompt Hermes refused in the run is marked not sent");
    }

    private static async Task ImagesAsync()
    {
        await using var rig = await Rig.StartAsync();
        var bytes = new byte[] { 0x89, 0x50, 0x4e, 0x47, 1, 2, 3 };
        var picture = new AttachmentFile("p.png", "image/png", bytes.Length, _ => Task.FromResult<Stream>(new MemoryStream(bytes)));
        var pdf = new AttachmentFile("a.pdf", "application/pdf", 10, _ => Task.FromResult<Stream>(new MemoryStream(new byte[10])));
        Check((await rig.Backend.GetFilePermissionAsync("hermes:mltest", picture)).Allowed, "a picture is offered");
        var other = await rig.Backend.GetFilePermissionAsync("hermes:mltest", pdf);
        Check(!other.Allowed && other.Reason == HermesBackend.NeedsReports, "any other file only with reports on");
        try { await rig.Backend.SendAsync("hermes:mltest", pdf); Check(false, "a file was sent"); } catch (SendException) { }
        // A picture is kept only with a message that names it: not when its caption is refused, nor when Hermes refuses
        // the turn.
        var media = Path.Combine(rig.Root, "media");
        try { await rig.Backend.SendAsync("hermes:mltest", picture, caption: new string('x', HermesBackend.MaxTextLength + 1)); Check(false, "a caption too long was sent"); }
        catch (SendException refused) { Check(refused.Message == "That message is too long for Hermes.", "a caption too long is refused"); }
        Check(!Directory.Exists(media) || Directory.GetFiles(media).Length == 0, "no picture kept for a refused caption");
        rig.Hermes.Down = true;
        try { await rig.Backend.SendAsync("hermes:mltest", picture, caption: "anyone?"); Check(false, "a picture was sent to a Hermes that is down"); }
        catch (SendException) { }
        Check(!Directory.Exists(media) || Directory.GetFiles(media).Length == 0, "no picture kept for a turn Hermes refused");
        rig.Hermes.Down = false;
        await rig.Backend.SendAsync("hermes:mltest", picture, caption: "what is this");
        await Until(() => rig.Hermes.Turns == 1, "the turn");
        var body = JsonNode.Parse(rig.Hermes.Starts[^1].Body)!;
        var parts = body["input"]![0]!["content"]!.AsArray();
        Check(parts[0]!["text"]!.GetValue<string>() == "what is this" && parts[1]!["image_url"]!["url"]!.GetValue<string>() == "data:image/png;base64," + Convert.ToBase64String(bytes),
            "the caption and the picture as a data URL");
        var sent = (await rig.MessagesAsync()).First(m => m.IsOutgoing);
        var attachment = sent.Attachments.Single();
        Check(attachment.Type == "img" && attachment.Id!.StartsWith(HermesIds.MediaPrefix) && rig.Backend.CanSave(attachment), "the picture in the thread");
        Check((await rig.Backend.ReadImageAsync(attachment)).SequenceEqual(bytes), "and readable back");
        Check(!File.ReadAllBytes(Directory.GetFiles(Path.Combine(rig.Root, "media")).Single()).AsSpan().SequenceEqual(bytes), "kept sealed");
    }

    // Hermes refuses a picture's turn before the send answers, and the note saying why can't be saved. The send takes
    // the message back with its picture, and the refusal is never turned into "may have reached Hermes": no uncertain
    // note, no message told.
    private static async Task RefusedNoteUnsavedAsync()
    {
        await using var rig = await Rig.StartAsync();
        var bytes = new byte[] { 0x89, 0x50, 0x4e, 0x47, 4 };
        var picture = new AttachmentFile("p.png", "image/png", bytes.Length, _ => Task.FromResult<Stream>(new MemoryStream(bytes)));
        rig.Hermes.RefuseStarts = HttpStatusCode.BadRequest;
        // The refusal's note only: the JSON spells its apostrophe as '.
        static bool Note(byte[] plain) => Encoding.UTF8.GetString(plain).Contains("Hermes couldn", StringComparison.Ordinal);
        rig.Sealer.FailWhen = Note;
        try { await rig.Backend.SendAsync("hermes:mltest", picture, caption: "what is this"); Check(false, "a refused picture was sent"); }
        catch (SendException refused) { Check(refused.Message == "Hermes couldn't accept that message.", "the composer is told why: " + refused.Message); }
        await Until(() => !rig.Backend.Turning, "the turn ended");
        rig.Sealer.FailWhen = null;
        var messages = await rig.MessagesAsync();
        Check(!messages.Any(m => m.IsOutgoing), "the message taken back");
        Check(!messages.Any(m => m.Text == HermesTurn.SentenceOf(HermesFailure.Unknown)), "never said as uncertain");
        Check(!rig.Events.Any(e => e.Kind == RealtimeKind.MessageChanged), "nothing told as changed");
        var media = Path.Combine(rig.Root, "media");
        Check(!Directory.Exists(media) || Directory.GetFiles(media).Length == 0, "no picture kept");
        Check(rig.Log.Contains("hermes turn end_unsaved outcome=refused tries=1 error=IOException")
            && rig.Log.Contains("hermes turn end_unsaved outcome=refused tries=2 error=IOException"), "the unsaved end tried twice, and logged");

        // A save that fails once: the end is tried again as the refusal, and its note is kept.
        var failed = 0;
        rig.Sealer.FailWhen = plain => Note(plain) && Interlocked.Increment(ref failed) == 1;
        try { await rig.Backend.SendTextAsync("hermes:mltest", "again"); Check(false, "a refused message was sent"); }
        catch (SendException) { }
        await Until(() => !rig.Backend.Turning, "the second turn ended");
        rig.Sealer.FailWhen = null;
        messages = await rig.MessagesAsync();
        Check(!messages.Any(m => m.IsOutgoing) && messages.Count(m => m.Text == "Hermes couldn't accept that message.") == 1
            && !messages.Any(m => m.Text == HermesTurn.SentenceOf(HermesFailure.Unknown)), "the refusal's note kept once, on the second try");
        Console.WriteLine("PASS Hermes: a refusal whose note can't be saved is tried again as a refusal, still takes the message back, and is never said as uncertain");
    }

    private static async Task ConfigureAsync()
    {
        await using var rig = await Rig.StartAsync(configure: false);
        Check((await rig.Backend.GetChatsAsync()).Items.Count == 0 && !rig.Backend.Configured, "nothing until set up");
        async Task<string?> Refusal(string? address, params HermesProfileInput[] profiles)
        {
            try { await rig.Backend.ConfigureAsync(address, profiles); return null; }
            catch (ArgumentException failure) { return failure.Message; }
        }
        Check(await Refusal("not an address", new HermesProfileInput("mltest", "k")) is { } a && a.Contains("address"), "a bad address");
        Check(await Refusal("http://h:1", new HermesProfileInput("Bad Name", "k")) is not null, "a bad profile name");
        Check(await Refusal("http://h:1", new HermesProfileInput("mltest", null)) is { } k && k.Contains("key"), "a new profile needs its key");
        Check(await Refusal("http://h:1", new HermesProfileInput("mltest", "k"), new HermesProfileInput("mltest", "k")) is not null, "a profile once");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one"), new("default", "key-default")]);
        var chats = (await rig.Backend.GetChatsAsync()).Items;
        Check(chats.Select(c => c.Id).Order().SequenceEqual(["hermes:default", "hermes:mltest"]), "one thread a profile");
        await Until(() => rig.Backend.State.Agents.All(p => p.Status == "connected"), "both checked");
        Check((await rig.Backend.GetChatAsync("hermes:default")).Title == "Hermes", "the default profile is called Hermes");
        // A key left out keeps the saved one; the state never carries a key.
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null)]);
        Check(!System.Text.Json.JsonSerializer.Serialize(rig.Backend.State).Contains("key-one", StringComparison.Ordinal), "no key in the state");
        await rig.Backend.SendTextAsync("hermes:mltest", "kept key");
        Check(rig.Hermes.Starts[^1].Authorization == "Bearer key-one", "the saved key is kept");
        // Its reply in and told, so what the renames below tell is theirs alone: under load it can still be filling in
        // after them.
        await Until(() => !rig.Backend.Turning, "the turn ended");
        var answer = (await rig.MessagesAsync()).Last(m => !m.IsOutgoing);
        await Until(() => Rig.Told(rig.Events.ToArray(), answer.Id), "its end told");
        await Until(() => rig.Events.Any(e => e.Kind == RealtimeKind.ChatDeleted && e.Ids!.Contains("hermes:default")), "a removed profile's thread leaving the list");
        var settings = File.ReadAllBytes(Path.Combine(rig.Root, "settings.protected"));
        Check(!Encoding.UTF8.GetString(settings).Contains("key-one", StringComparison.Ordinal), "the keys are kept sealed");

        // A name given to the thread names it and Hermes's side of it; a blank one, or the default typed out, goes back
        // to the profile's own.
        Check(await Refusal("http://hermes.test:8642", new HermesProfileInput("mltest", null, new string('x', 65))) is { } tooLong && tooLong.Contains("64"), "a name too long");
        Check(await Refusal("http://hermes.test:8642", new HermesProfileInput("mltest", null, "Two\nlines")) is not null, "a name on two lines");
        rig.Events.Clear();
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null, "  Research Assistant ")]);
        var named = await rig.Backend.GetChatAsync("hermes:mltest");
        Check(named.Title == "Research Assistant" && named.Participants.First(p => p.IsSelf != true).DisplayName == "Research Assistant"
            && rig.Backend.State.Agents.Single().Title == "Research Assistant", "the given name, trimmed, on the thread, its sender and the state");
        var replies = (await rig.MessagesAsync()).Where(m => !m.IsOutgoing && m.Type is null).ToArray();
        Check(replies.Length > 0 && replies.All(m => m.SenderName == "Research Assistant"), "and on Hermes's messages already there");
        // The row's ChatChanged is told before the messages' events, so each message's own event is what shows they
        // were all delivered.
        int Named(string id) => rig.Events.Count(e => e.Kind == RealtimeKind.MessageChanged && e.ChatId == "hermes:mltest" && e.Ids!.Contains(id));
        await Until(() => rig.Events.Any(e => e.Kind == RealtimeKind.ChatChanged && e.Ids!.Contains("hermes:mltest")), "the rename announced");
        await Until(() => replies.All(m => Named(m.Id) > 0), "each of Hermes's messages named again, so the server's history takes the new name");
        rig.Events.Clear();
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null, "Research Assistant")]);
        Check(rig.Backend.State.Agents.Single().Status == "connected", "a rename alone is not checked again");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null, "Mltest")]);
        Check(rig.Backend.State.Agents.Single().Title == "Mltest", "the default typed out");
        // Told in order, the same name's events (had it told any) come before the default's: each message named once,
        // by the default alone.
        await Until(() => replies.All(m => Named(m.Id) > 0), "each message named for the default");
        Check(replies.All(m => Named(m.Id) == 1), "the same name again names no message");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null, "Research Assistant")]);
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null)]);
        Check((await rig.Backend.GetChatAsync("hermes:mltest")).Title == "Research Assistant", "no name sent (the app's settings card) keeps the one given");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null, " ")]);
        Check((await rig.Backend.GetChatAsync("hermes:mltest")).Title == "Mltest", "a blank name goes back to the profile's own");
    }

    // Hermes gets only what is typed or sent in its own thread, and has no way to send through the other services.
    private static async Task PrivacyLineAsync()
    {
        await using var rig = await Rig.StartAsync();
        var router = new MessageLink.App.Services.Messenger.MessagingRouter(new MessageLink.App.Services.ConversationOwners(null!, null!, null!, null!, null!, rig.Backend));
        async Task<bool> Refused(Func<Task> act)
        {
            try { await act(); return false; }
            catch (MessageLink.Core.Backend.BackendException) { return true; }
        }
        Check(await Refused(() => router.ReplyAsync("hermes:mltest", "hermes:mltest:x", "t")) && await Refused(() => router.ReactAsync("hermes:mltest", "x", "👍", false))
            && await Refused(() => router.EditAsync("hermes:mltest", "x", null, "t")) && await Refused(() => router.DeleteAsync("hermes:mltest", "x", true))
            && await Refused(() => router.SetAsync("hermes:mltest", ChatSetting.Archived, true)) && await Refused(() => router.DeleteChatAsync("hermes:mltest")),
            "every other action is refused by name, not passed to another service");
        var directory = new MessageLink.App.Services.Messenger.DirectoryRouter(new MessageLink.App.Services.ConversationOwners(null!, null!, null!, null!, null!, rig.Backend));
        Check((await directory.FindContactsAsync("hermes:mltest:account", "a")).Count == 0 && (await directory.GetGroupOptionsAsync("hermes:mltest:account")).Allowed == false,
            "nobody is found or grouped through Hermes");
        await router.SendTextAsync("hermes:mltest", "only this");
        await Until(() => rig.Hermes.Turns == 1, "the turn");
        var body = JsonNode.Parse(rig.Hermes.Starts[^1].Body)!.AsObject();
        Check(body.Select(p => p.Key).Order().SequenceEqual(["input", "instructions", "session_id"]) && body["instructions"]!.GetValue<string>() == HermesClient.RendersMarkdown
            && body["input"]!.GetValue<string>() == "only this", "exactly what was typed in its own thread, and nothing it could call");
        Check(rig.Hermes.Requests.All(r => r.Path.StartsWith("/p/mltest/v1/", StringComparison.Ordinal)), "only its own routes are ever asked");
        Check(ProtocolScopes(), "a hermes: id is Hermes's own scope, never Google's");
    }

    private static bool ProtocolScopes() => MessageLink.Protocol.ProviderScopes.OfChat("hermes:mltest") == "hermes:"
        && MessageLink.Protocol.ProviderScopes.OfAttachment(new MessageAttachment(null, "img", null, null, false, false, false, Id: "hermes-media:" + new string('a', 32))) == "hermes:";

    private static async Task KeysNeverLoggedAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Backend.SendTextAsync("hermes:mltest", "secret words PELICAN");
        await Until(() => rig.Events.Any(e => e.IsNewMessage == true), "a reply");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "wrong")]);
        await Until(() => rig.Backend.State.Agents.Single().Status == "key_rejected", "refused");
        var all = string.Join("\n", rig.Log);
        Check(!all.Contains("key-one") && !all.Contains("wrong") && !all.Contains("PELICAN") && !all.Contains("Hello") && !all.Contains("mltest"),
            "no key, no words and no profile name in the log");
    }

    // A connection that broke after the request went out may have reached Hermes, and a turn can run tools. The
    // message stays, said as uncertain, and nothing sends it again past the one repeat with the same idempotency key,
    // made only when Hermes keeps its keys durably: Hermes then answers the run the first start made, or makes it if
    // none was.
    private static async Task UncertainAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.Broken = true;
        var receipt = await rig.Backend.SendTextAsync("hermes:mltest", "run the backup");
        await Until(async () => (await rig.MessagesAsync()).Any(m => m.Type == "system"), "the note");
        var messages = await rig.MessagesAsync();
        var sent = messages.Single(m => m.IsOutgoing);
        Check(sent.Id == receipt.PendingMessageId && sent.Delivery.SendState is null, "kept, neither Sent nor Failed");
        Check(messages.Last().Text == "Hermes stopped answering. Your message may not have reached it.", "said as uncertain");
        Check(!rig.Events.Any(e => e.Kind == RealtimeKind.MessageDeleted), "never taken back as refused");
        // Fixed: a third turn that should not start has no event to wait for, only time for it to begin.
        await Task.Delay(200);
        Check(rig.Hermes.Turns == 2 && rig.Hermes.Starts.Select(s => s.Key).Distinct().Count() == 1 && rig.Hermes.Starts[0].Key is { Length: 32 },
            "asked once more with the same key, never a third time");
        Check(rig.Log.Count(l => l.StartsWith("hermes send asked_again kind=message", StringComparison.Ordinal)) == 1, "the repeat logged");

        // Keys Hermes keeps in memory only: a repeat could run the turn twice after a restart of Hermes, so none is
        // made.
        rig.Hermes.Runs.DurableKeys = false;
        await rig.Backend.SendTextAsync("hermes:mltest", "and the other");
        await Until(async () => (await rig.MessagesAsync()).Count(m => m.Type == "system") == 2, "the second note");
        // Fixed: a request that should not be made has no event to wait for, only time for it to arrive.
        await Task.Delay(100);
        Check(rig.Hermes.Turns == 3, "not asked again without durable keys");

        // Admitted, the answer lost: the repeat is answered with the same run, which replies once.
        rig.Hermes.Broken = false;
        rig.Hermes.Runs.DurableKeys = true;
        rig.Hermes.LoseStarts = 1;
        await rig.Backend.SendTextAsync("hermes:mltest", "third");
        await Until(async () => (await rig.MessagesAsync()).Any(m => !m.IsOutgoing && m.Text == "Hello there"), "the reply");
        Check(rig.Hermes.Turns == 5 && rig.Hermes.Runs.Runs.Count == 1 && rig.Hermes.Starts[^1].Key == rig.Hermes.Starts[^2].Key, "one run, answered to both starts");
        Check((await rig.MessagesAsync()).Last(m => m.IsOutgoing).Delivery.SendState == "SUCCESS", "sent");
        Check(HermesClient.ParseRunEvent("{\"event\":\"run.failed\",\"error\":\"PELICAN\"}", "run_1") is HermesFinished { Error: null },
            "a single word from Hermes is never a log word unless it is one of Hermes's own codes");
    }

    // An old key's check answering after a new key was saved must not say how the new one stands.
    private static async Task StaleCheckAsync()
    {
        await using var rig = await Rig.StartAsync(configure: false);
        rig.Hermes.HoldWrongKeyCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "wrong")]);
        await Until(() => rig.Hermes.Requests.Any(r => r.Path.EndsWith("/models") && r.Authorization == "Bearer wrong"), "the old key's check");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one")]);
        await Until(() => rig.Backend.State.Agents.Single().Status == "connected", "the new key checked");
        rig.Hermes.HoldWrongKeyCheck.SetResult();
        // Fixed: the ignored late answer leaves nothing to wait on, only time for it to be wrongly applied.
        await Task.Delay(300);
        Check(rig.Backend.State.Agents.Single().Status == "connected", "the old key's late 401 is ignored");
    }

    // Hermes is set up on the server's page alone. A client that still asks to set it up is answered as an unknown
    // method, and the state a client reads says nothing about setting it up.
    private static async Task SetUpOnThePageAloneAsync()
    {
        await using var rig = await Rig.StartAsync();
        using var raw = new ProtocolTransportChecks.Raw();
        await raw.SendAsync(new MessageLink.Protocol.HelloFrame(MessageLink.Protocol.ProtocolVersion.Current, "1.0.0"));
        Check(await raw.NextAsync() is MessageLink.Protocol.HelloFrame { Error: null }, "the hello");
        var asked = await ProtocolTransportChecks.AskAsync(raw, "c1", "accounts.hermes.configure",
            """{"clientOpId":"op-c","address":"http://hermes.test:8642","profiles":[{"name":"mltest","key":"synthetic-key"}]}""");
        Check(asked.Error?.Code == MessageLink.Protocol.ProtocolErrorCodes.UnknownMethod, "setting Hermes up from a client was answered: " + asked.Error?.Code);
        var state = System.Text.Json.JsonSerializer.Serialize(rig.Backend.State, MessageLink.Protocol.ProtocolJson.Options);
        Check(state.Contains("\"agents\"", StringComparison.Ordinal) && !state.Contains("canConfigure", StringComparison.OrdinalIgnoreCase), "the state says whether a client may set Hermes up: " + state);
        Console.WriteLine("PASS Hermes: a client asking to set Hermes up is answered as an unknown method, and its state says nothing of setting it up");
    }

    // A client below 31 knows nothing of Hermes and offers its thread as a forward target, so the server refuses what
    // it sends there.
    private static async Task OlderClientAsync()
    {
        await using var rig = await Rig.StartAsync();
        async Task<Exception?> SendAt(int protocol, string op)
        {
            var services = new MessageLink.Protocol.ProtocolServices(Sender: rig.Backend);
            using var client = new MessageLink.Protocol.ProtocolClient(token =>
            {
                var (near, far) = MessageLink.Protocol.LoopbackChannel.CreatePair();
                _ = new MessageLink.Protocol.ProtocolDispatcher(far, services, "0.0.0-test", null, null, null).Start();
                return Task.FromResult<MessageLink.Protocol.IFrameChannel>(near);
            }, "0.0.0-test", protocol: protocol);
            try { await client.MutateAsync<MessageLink.Protocol.SendTextParams, SendReceipt>(MessageLink.Protocol.ProtocolMethods.MessagesSend, new(op, "hermes:mltest", "forwarded")); return null; }
            catch (Exception failure) { return failure; }
        }
        Check(await SendAt(30, "op-old") is SendException { Message: "Update Message Link to write to Hermes." }, "refused to a client below 31");
        Check(rig.Hermes.Turns == 0, "nothing reached Hermes");
        Check(await SendAt(MessageLink.Protocol.ProtocolVersion.Hermes, "op-new") is null, "a client of 31 sends");
        await Until(() => rig.Hermes.Turns == 1, "the turn");

        // Nor through the schedule: a client below 31 neither schedules, rewrites nor sends early a message to Hermes,
        // and is told it was not kept; a cancel still goes, and other conversations and a client of 31 are untouched.
        var schedule = new Schedule();
        async Task<MessageLink.Protocol.ScheduledAnswer> Scheduled<TParams>(int protocol, string method, TParams parameters) where TParams : MessageLink.Protocol.MutationParams
        {
            var services = new MessageLink.Protocol.ProtocolServices(Scheduled: schedule);
            using var client = new MessageLink.Protocol.ProtocolClient(token =>
            {
                var (near, far) = MessageLink.Protocol.LoopbackChannel.CreatePair();
                _ = new MessageLink.Protocol.ProtocolDispatcher(far, services, "0.0.0-test", null, null, null).Start();
                return Task.FromResult<MessageLink.Protocol.IFrameChannel>(near);
            }, "0.0.0-test", protocol: protocol);
            return await client.MutateAsync<TParams, MessageLink.Protocol.ScheduledAnswer>(method, parameters);
        }
        var due = DateTimeOffset.UtcNow.AddHours(1);
        bool NotKept(MessageLink.Protocol.ScheduledAnswer answer) => answer is { Status: MessageLink.Protocol.ScheduledStatuses.Refused, Message.Text: "Update Message Link to write to Hermes." };
        Check(NotKept(await Scheduled(30, MessageLink.Protocol.ProtocolMethods.ScheduledCreate, new MessageLink.Protocol.ScheduledCreateParams("sc-old", "hermes:mltest", "later", due))),
            "a schedule to Hermes from a client below 31 kept");
        Check(NotKept(await Scheduled(30, MessageLink.Protocol.ProtocolMethods.ScheduledEdit, new MessageLink.Protocol.ScheduledCommandParams("se-old", Schedule.HermesItem, 1))),
            "a Hermes message rewritten from a client below 31");
        Check(NotKept(await Scheduled(30, MessageLink.Protocol.ProtocolMethods.ScheduledSendNow, new MessageLink.Protocol.ScheduledCommandParams("sn-old", Schedule.HermesItem, 1))),
            "a Hermes message sent early from a client below 31");
        Check(schedule.Calls.IsEmpty, "the schedule was reached for Hermes from a client below 31: " + string.Join(",", schedule.Calls));
        Check((await Scheduled(30, MessageLink.Protocol.ProtocolMethods.ScheduledCancel, new MessageLink.Protocol.ScheduledCommandParams("sx-old", Schedule.HermesItem, 1))).Status == "done"
            && (await Scheduled(30, MessageLink.Protocol.ProtocolMethods.ScheduledCreate, new MessageLink.Protocol.ScheduledCreateParams("sc-other", "messenger:one", "later", due))).Status == "done"
            && (await Scheduled(30, MessageLink.Protocol.ProtocolMethods.ScheduledSendNow, new MessageLink.Protocol.ScheduledCommandParams("sn-other", "scheduled:other", 1))).Status == "done",
            "a cancel, or another conversation's message, refused to a client below 31");
        Check((await Scheduled(MessageLink.Protocol.ProtocolVersion.Hermes, MessageLink.Protocol.ProtocolMethods.ScheduledCreate, new MessageLink.Protocol.ScheduledCreateParams("sc-new", "hermes:mltest", "later", due))).Status == "done"
            && (await Scheduled(MessageLink.Protocol.ProtocolVersion.Hermes, MessageLink.Protocol.ProtocolMethods.ScheduledSendNow, new MessageLink.Protocol.ScheduledCommandParams("sn-new", Schedule.HermesItem, 1))).Status == "done",
            "a client of 31 refused its Hermes schedule");
        Check(schedule.Calls.Count == 5, "the schedule's calls: " + string.Join(",", schedule.Calls));
    }

    // A schedule holding one Hermes message and one other, that answers done to everything and counts what reached it.
    private sealed class Schedule : MessageLink.Protocol.IScheduledCommands
    {
        public const string HermesItem = "scheduled:hermes";
        public ConcurrentQueue<string> Calls { get; } = new();
        private Task<MessageLink.Protocol.ScheduledAnswer> Done(string call)
        {
            Calls.Enqueue(call);
            return Task.FromResult(new MessageLink.Protocol.ScheduledAnswer(MessageLink.Protocol.ScheduledStatuses.Done));
        }
        public Task<MessageLink.Protocol.ScheduledAnswer> CreateAsync(MessageLink.Protocol.ScheduledCreateParams request, CancellationToken cancellationToken = default) => Done("create");
        public Task<MessageLink.Protocol.ScheduledAnswer> EditAsync(MessageLink.Protocol.ScheduledCommandParams request, CancellationToken cancellationToken = default) => Done("edit");
        public Task<MessageLink.Protocol.ScheduledAnswer> CancelAsync(MessageLink.Protocol.ScheduledCommandParams request, CancellationToken cancellationToken = default) => Done("cancel");
        public Task<MessageLink.Protocol.ScheduledAnswer> SendNowAsync(MessageLink.Protocol.ScheduledCommandParams request, CancellationToken cancellationToken = default) => Done("sendNow");
        public Task<MessageLink.Protocol.Done> DismissAsync(MessageLink.Protocol.RefusedDismissParams request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MessageLink.Protocol.Done());
        private static string ChatOf(string id) => id == HermesItem ? "hermes:mltest" : "messenger:one";
        public Task<MessageLink.Protocol.ScheduledAnswer> EditAsync(MessageLink.Protocol.ScheduledCommandParams request, MessageLink.Protocol.ScheduledClientLimits limits, CancellationToken cancellationToken = default) =>
            limits.RefusesChat(ChatOf(request.Id)) ? Task.FromResult(new MessageLink.Protocol.ScheduledAnswer(MessageLink.Protocol.ScheduledStatuses.Refused, Message: limits.ChatRefusal)) : Done("edit");
        public Task<MessageLink.Protocol.ScheduledAnswer> SendNowAsync(MessageLink.Protocol.ScheduledCommandParams request, MessageLink.Protocol.ScheduledClientLimits limits, CancellationToken cancellationToken = default) =>
            limits.RefusesChat(ChatOf(request.Id)) ? Task.FromResult(new MessageLink.Protocol.ScheduledAnswer(MessageLink.Protocol.ScheduledStatuses.Refused, Message: limits.ChatRefusal)) : Done("sendNow");
    }
}
