using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Server.Network;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// Hermes reports: a token made on the server's page lets anything on
// the home network put a plain-text message into one Hermes thread through POST /v1/reports. Each scenario has its own
// backend over a fake Hermes, its own store folder, its own host on a loopback port and a fake clock; clients pin the
// host's certificate and wait at most 2 s. Nothing here reaches a network beyond loopback or a real Hermes.
internal static partial class HermesReportChecks
{
    private const string Chat = "hermes:mltest";
    internal const string Password = "correct horse battery";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ClientDeadline = TimeSpan.FromSeconds(2);

    public static async Task RunAsync()
    {
        ConnectionCode();
        Rendering();
        await TokensAsync();
        await OriginAndNetworkAsync();
        await RelayedAsync();
        await TiedAsync();
        await BodiesAsync();
        await IdempotencyAsync();
        await MinuteLimitAsync();
        await HourAndDayLimitsAsync();
        await TooManyNoteAsync();
        await UnreadNotifyAndTwoClientsAsync();
        await OrderingAsync();
        await PageAsync();
        await StopLineAsync();
        await ConnectPageAsync();
        await AfterReviewAsync();
        await FilesAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesReportChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException("Waited too long for " + what);
            await Task.Delay(5);
        }
    }

    private static async Task Until(Func<Task<bool>> condition, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException("Waited too long for " + what);
            await Task.Delay(5);
        }
    }

    // ---- Rigs ----

    internal sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private long ticks = start.UtcTicks;
        public DateTimeOffset Now
        {
            get => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref ticks, value.UtcTicks);
        }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A Hermes backend over the fake, with the profile mltest set up, its feed and log kept, on a clock of
    /// its own.</summary>
    internal sealed class Rig : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-reports-" + Guid.NewGuid().ToString("N"));
        public HermesChecks.FakeHermes Hermes { get; } = new();
        public Clock Clock { get; } = new(new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero));
        public ConcurrentQueue<string> Log { get; } = new();
        /// <summary>The store's protector, whose next save a check can hold.</summary>
        public HermesChecks.Protector Sealer { get; } = new();
        public ConcurrentQueue<RealtimeEvent> Events { get; } = new();
        public HermesBackend Backend { get; private set; } = null!;
        private CancellationTokenSource stop = new();
        private readonly List<Task> running = [];

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Boot();
            await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one")]);
            await Until(async () => (await rig.Backend.GetMessagesAsync(Chat)).Items.Any(m => m.Text == HermesBackend.Greeting), "the profile's first line");
            await Until(() => rig.Events.Any(e => e.Kind == RealtimeKind.ChatChanged), "the first line told");
            rig.Events.Clear();
            // The clock stands still: a step past the first line and its read marker, so what a check adds is later
            // than both (unread counts what came after the marker).
            rig.Clock.Now += TimeSpan.FromSeconds(1);
            return rig;
        }

        private void Boot()
        {
            stop = new();
            Backend = new HermesBackend(Sealer, new HermesStore(Root, Sealer), new HttpClient(Hermes) { Timeout = Timeout.InfiniteTimeSpan },
                Clock, Log.Enqueue) { AcceptWait = TimeSpan.FromSeconds(2), FillEvery = TimeSpan.Zero, FollowSteps = [TimeSpan.Zero] };
            var token = stop.Token;
            running.Add(Task.Run(() => Backend.RunAsync((change, _) => { Events.Enqueue(change); return Task.CompletedTask; }, token)));
        }

        /// <summary>The server restarted: a new backend over the same store folder.</summary>
        public async Task RestartAsync(Func<Task>? between = null)
        {
            stop.Cancel();
            await Backend.CloseAsync();
            if (between is not null) await between();
            Boot();
            await Backend.LoadAsync();
        }

        public async Task<IReadOnlyList<ChatMessage>> MessagesAsync() => (await Backend.GetMessagesAsync(Chat)).Items;

        public async Task<AgentReportResult> DeliverAsync(byte[] hash, string text, string? key = null) =>
            await Backend.DeliverReportAsync(hash, AgentReportRules.Clean(text), key);

        public string AllLogs() => string.Join("\n", Log);

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            await Backend.CloseAsync();
            try { await Task.WhenAll(running); } catch (OperationCanceledException) { }
            try { Directory.Delete(Root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>A network host on 127.0.0.1 serving the rig's reports (and, with a password, its page), and a client
    /// pinned to its certificate.</summary>
    internal sealed class Door : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-reportdoor-" + Guid.NewGuid().ToString("N")[..12]);
        public ConcurrentQueue<string> Log { get; } = new();
        public Clock PageClock { get; } = new(new DateTimeOffset(2026, 10, 13, 12, 0, 0, TimeSpan.Zero));
        public NetworkServer Host { get; private set; } = null!;
        public HttpClient Client { get; private set; } = null!;
        public string Origin => $"https://127.0.0.1:{Host.Port}";
        public string? Relay { get; private set; }

        public static async Task<Door> StartAsync(Rig rig, Func<IPAddress?, bool>? home = null, bool relay = false, bool page = false, bool desktop = false, bool container = false, Func<bool>? loseRedeem = null,
            TailnetBoard? tailnet = null)
        {
            var door = new Door();
            Directory.CreateDirectory(door.Root);
            if (relay)
            {
                Directory.CreateDirectory(Path.Combine(door.Root, "run"));
                door.Relay = Path.Combine(door.Root, "run", "relay.sock");
            }
            door.Host = await NetworkServer.StartAsync(new ProtocolServices(), new OperationJournal(), "9.9.9",
                new NetworkServerOptions(Path.Combine(door.Root, "data"), new TestKit.XorProtector(), door.Log.Enqueue)
                {
                    BindAddress = "127.0.0.1", Port = 0, KeysFolder = Path.Combine(door.Root, "keys"), Reports = rig.Backend, HomeCheck = home, RelaySocket = door.Relay,
                    PagePassword = page ? Password : null, PasswordGrace = TimeSpan.Zero, Time = door.PageClock, Hermes = page ? rig.Backend : null, DesktopTrust = desktop, InContainer = container, LoseRedeemAnswer = loseRedeem, Tailnet = tailnet,
                });
            door.Client = door.Pinned();
            return door;
        }

        public HttpClient Pinned(Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null)
        {
            var pin = Host.Fingerprint;
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false,
                SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && NetworkEndpoint.Fingerprint(certificate) == pin },
            };
            if (connect is not null) handler.ConnectCallback = connect;
            return new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{Host.Port}"), Timeout = ClientDeadline };
        }

        /// <summary>A client whose every connection comes through the relay socket, as the tailnet device <paramref
        /// name="device"/>.</summary>
        public HttpClient Relayed(string device = "100.101.102.103") => Pinned(async (_, cancellationToken) =>
        {
            var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await unix.ConnectAsync(new UnixDomainSocketEndPoint(Relay!), cancellationToken);
            var stream = new NetworkStream(unix, ownsSocket: true);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(device.Contains(':')
                ? "PROXY TCP6 " + device + " fd7a:115c:a1e0::5 50000 8787\r\n" : "PROXY TCP4 " + device + " 100.64.0.5 50000 8787\r\n"), cancellationToken);
            return stream;
        });

        public async Task<Answer> SendAsync(HttpMethod method, string path, string? token, HttpContent? content = null, Action<HttpRequestMessage>? edit = null, HttpClient? via = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            edit?.Invoke(request);
            using var response = await (via ?? Client).SendAsync(request);
            return new(response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.RetryAfter?.Delta, response.Content.Headers.ContentType?.MediaType);
        }

        public Task<Answer> PostAsync(string token, HttpContent content, Action<HttpRequestMessage>? edit = null, HttpClient? via = null, string path = "/v1/reports") =>
            SendAsync(HttpMethod.Post, path, token, content, edit, via);

        public Task<Answer> CheckAsync(string? token) => SendAsync(HttpMethod.Get, "/v1/reports/check", token);

        public string AllLogs() => string.Join("\n", Log);

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
            try { Directory.Delete(Root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal sealed record Answer(HttpStatusCode Status, string Body, TimeSpan? RetryAfter, string? Type)
    {
        public bool Refused => Status == HttpStatusCode.NotFound && Body.Length == 0;
        public string? Field(string name) => Body.Length > 0 && JsonDocument.Parse(Body).RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
        public bool Delivered => Status == HttpStatusCode.Accepted && Field("status") == "delivered" && Field("id") is { Length: 16 };
        public bool Error(HttpStatusCode status, string error) => Status == status && Field("error") == error && Type == "application/json";
        public override string ToString() => $"{(int)Status} {Body}";
    }

    private static ByteArrayContent Bytes(byte[] bytes, string type) => new(bytes) { Headers = { ContentType = MediaTypeHeaderValue.Parse(type) } };
    private static ByteArrayContent Text(string text, string type = "text/plain; charset=utf-8") => Bytes(Encoding.UTF8.GetBytes(text), type);
    private static ByteArrayContent Json(object body) => Bytes(JsonSerializer.SerializeToUtf8Bytes(body), "application/json");
    private static Action<HttpRequestMessage> Key(string key) => request => request.Headers.TryAddWithoutValidation("Idempotency-Key", key);

    // A body sent chunked, with no length given up front, so the server learns its size only by reading it.
    private sealed class Unsized : HttpContent
    {
        private readonly byte[] bytes;
        public Unsized(byte[] bytes, string type) { this.bytes = bytes; Headers.ContentType = MediaTypeHeaderValue.Parse(type); }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private static async Task<ChatMessage?> StoredAsync(Rig rig, string shortId) =>
        (await rig.MessagesAsync()).FirstOrDefault(m => m.Id.EndsWith(":" + shortId, StringComparison.Ordinal));

    // ---- The connection code ----

    private static string Encode(Dictionary<string, object> json) =>
        AgentReportCode.Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void ConnectionCode()
    {
        var token = AgentReportRules.NewToken();
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("certificate")));
        Check(AgentReportRules.WellFormedToken(token) && token.Length == 48, "a new token is mlr1_ and 43 base64url characters");
        var url = AgentReportCode.Url("192.168.1.20:8787");
        Check(url?.AbsoluteUri == "https://192.168.1.20:8787/v1/reports", "a host and port typed on the page: " + url);
        Check(AgentReportCode.Url("messages-server:8787")?.AbsoluteUri == "https://messages-server:8787/v1/reports", "a container name and port");
        foreach (var bad in new[] { "192.168.1.20:8787/x", "user:pw@192.168.1.20:8787", "192.168.1.20:8787?x", "192.168.1.20:8787#x", "", "  " })
            Check(AgentReportCode.Url(bad) is null, "an address was taken: " + bad);

        var code = AgentReportCode.Build(url!, sha, token);
        Check(code.StartsWith("mlrc1.", StringComparison.Ordinal) && !code.Contains('=') && !code.Contains('+') && !code.Contains('/'), "the code's shape");
        Check(AgentReportCode.Read(code) is { } read && read.Url == url && read.Sha256 == sha && read.Token == token, "the code round-trips");

        Dictionary<string, object> Good() => new() { ["v"] = 1, ["url"] = "https://192.168.1.20:8787/v1/reports", ["sha256"] = sha, ["token"] = token };
        Check(AgentReportCode.Read(Encode(Good())) is not null, "the harness's own encoding of a good code");
        Check(AgentReportCode.Read(Encode(new Dictionary<string, object>(Good()) { ["extra"] = "ignored" })) is not null, "an unknown field is ignored");
        var refused = new (string What, string Code)[]
        {
            ("v 2", Encode(new Dictionary<string, object>(Good()) { ["v"] = 2 })),
            ("v as text", Encode(new Dictionary<string, object>(Good()) { ["v"] = "1" })),
            ("v as 1.5", Encode(new Dictionary<string, object>(Good()) { ["v"] = 1.5 })),
            ("http", Encode(new Dictionary<string, object>(Good()) { ["url"] = "http://192.168.1.20:8787/v1/reports" })),
            ("another path", Encode(new Dictionary<string, object>(Good()) { ["url"] = "https://192.168.1.20:8787/v1/other" })),
            ("a longer path", Encode(new Dictionary<string, object>(Good()) { ["url"] = "https://192.168.1.20:8787/v1/reports/check" })),
            ("userinfo", Encode(new Dictionary<string, object>(Good()) { ["url"] = "https://user:pw@192.168.1.20:8787/v1/reports" })),
            ("a query", Encode(new Dictionary<string, object>(Good()) { ["url"] = "https://192.168.1.20:8787/v1/reports?x=1" })),
            ("an empty query", Encode(new Dictionary<string, object>(Good()) { ["url"] = "https://192.168.1.20:8787/v1/reports?" })),
            ("a fragment", Encode(new Dictionary<string, object>(Good()) { ["url"] = "https://192.168.1.20:8787/v1/reports#x" })),
            ("a 63-character sha256", Encode(new Dictionary<string, object>(Good()) { ["sha256"] = sha[..63] })),
            ("uppercase hex", Encode(new Dictionary<string, object>(Good()) { ["sha256"] = sha.ToUpperInvariant() })),
            ("a short token", Encode(new Dictionary<string, object>(Good()) { ["token"] = token[..^1] })),
            ("another token prefix", Encode(new Dictionary<string, object>(Good()) { ["token"] = "mlr2_" + token[5..] })),
            ("no token", Encode(new Dictionary<string, object>(Good()).Where(p => p.Key != "token").ToDictionary())),
            ("padding", code + "="),
            ("padding inside", code[..^2] + "=="),
            ("standard base64", AgentReportCode.Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(Good()))),
            ("another prefix", "mlrc2." + code[6..]),
            ("not an object", AgentReportCode.Prefix + Convert.ToBase64String("[1]"u8.ToArray()).TrimEnd('=')),
            ("nothing", AgentReportCode.Prefix),
        };
        foreach (var (what, bad) in refused) Check(AgentReportCode.Read(bad) is null, "a code was read with " + what);
        Check(AgentReportCode.Read(null) is null, "no code");
        Console.WriteLine("PASS Hermes reports: the connection code round-trips; the reader refuses v 2, http, another path, userinfo, a query, a fragment, a 63-character or uppercase sha256, a short token and padding; the page's address takes host:port only");
    }

    // ---- Rendering: a Hermes row is shown as typed ----

    private static ChatMessage Row(string chatId, string text) => new($"{chatId}:0123456789abcdef", chatId, chatId + ":agent", "Hermes", DateTimeOffset.UtcNow, "1", text, null, false,
        false, false, null, null, [], [], new MessageDelivery(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Rendering()
    {
        string Shown(ChatMessage message) => string.Concat(MessageText.Parse(MessageText.Markup(message)).Select(run => run.Text));
        IReadOnlyList<MessageTextRun> Runs(ChatMessage message) => MessageText.Parse(MetaAiMessages.Text(message)!);

        var anchor = Row(Chat, "<a href=\"https://x\">y</a>");
        // The anchor stays text; only the bare address written inside it is linked, as any bare address is.
        Check(Shown(anchor) == "<a href=\"https://x\">y</a>" && Runs(anchor).All(run => run.Link is null || !run.Text.Contains('y') && !run.Text.Contains('<')),
            "an anchor in a Hermes row became a link: " + string.Join(" | ", Runs(anchor).Select(run => run.Text + (run.Link is null ? "" : " -> " + run.Link))));
        Check(Shown(Row(Chat, "Tom &amp; Jerry")) == "Tom &amp; Jerry", "an entity in a Hermes row was decoded");
        var bold = Row(Chat, "<b>loud</b>");
        Check(Shown(bold) == "<b>loud</b>" && Runs(bold).All(run => !run.Bold), "markup in a Hermes row was applied");
        var bare = Runs(Row(Chat, "See https://example.com for more"));
        Check(bare.Any(run => run.Link?.AbsoluteUri == "https://example.com/" && run.Text == "https://example.com") && string.Concat(bare.Select(r => r.Text)) == "See https://example.com for more",
            "a bare address in a Hermes row is still a link");
        Check(MessageText.PlainText(anchor) == "<a href=\"https://x\">y</a>", "copy, notifications and search show the row as typed");
        // Every other service's rows are still read as HTML.
        var other = Row("messenger:123", "<b>loud</b> &amp; <a href=\"https://example.org/\">link</a>");
        var runs = MessageText.Parse(MessageText.Markup(other));
        Check(runs.Any(run => run.Bold && run.Text == "loud") && runs.Any(run => run.Link?.AbsoluteUri == "https://example.org/" && run.Text == "link")
            && string.Concat(runs.Select(r => r.Text)) == "loud & link", "a non-Hermes row stopped parsing HTML");
        Check(MessageText.PlainText(other) == "loud & link", "a non-Hermes row's plain text");
        // mlink prints the same literal words.
        Check(ConsoleLineFormatter.Words(anchor) == "<a href=\"https://x\">y</a>", "mlink: " + ConsoleLineFormatter.Words(anchor));
        Check(ConsoleLineFormatter.Words(Row(Chat, "Tom &amp; Jerry")) == "Tom &amp; Jerry", "mlink decoded an entity");
        Check(ConsoleLineFormatter.Words(other) == "loud & link", "mlink stopped reading HTML for other services");
        // A right-to-left override never reaches a row: it is taken out on the way in.
        Check(AgentReportRules.Clean("pay‮gpj.exe⁦x⁩") == "paygpj.exex" && AgentReportRules.Clean("a\u0001b\u007Fc\td\r\ne\rf") == "abc\td\ne\nf", "the cleaning");
        Console.WriteLine("PASS Hermes reports: a Hermes row is shown as typed (an anchor, an entity and <b> stay text, a bare address stays a link) in the bubble, copy and mlink; other services' rows still read HTML");
    }

    // ---- The door ----

    // The door's edge cases: a failed save, a token left behind its profile, draining before the token check, and
    // the literal rule in a forward and a scheduled prompt's label.
    private static async Task AfterReviewAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        // The thread's file can't be written (a folder where its temporary copy goes): the report is not delivered, and
        // the same key sent again is a new delivery, not a duplicate of a report that was never kept.
        var blocker = Path.Combine(rig.Root, "threads", "mltest.protected.tmp");
        Directory.CreateDirectory(blocker);
        var failed = await door.PostAsync(token, Text("kept only once saved"), Key("save-1"));
        Check(failed.Status == HttpStatusCode.ServiceUnavailable && failed.Body.Length == 0, "a report whose thread couldn't be saved: " + failed);
        Directory.Delete(blocker);
        var retried = await door.PostAsync(token, Text("kept only once saved"), Key("save-1"));
        Check(retried.Delivered, "the retry after a failed save: " + retried);
        Check((await rig.MessagesAsync()).Count(m => m.Text == "kept only once saved") == 1, "the report is in the thread once");
        await rig.RestartAsync();
        Check((await rig.MessagesAsync()).Count(m => m.Text == "kept only once saved") == 1, "the report survived a restart");

        // A token whose profile is gone (a crash between two saves) is dropped on load, so the profile added again
        // doesn't bring it back.
        var ghost = AgentReportRules.NewToken();
        var store = new HermesStore(rig.Root, new HermesChecks.Protector());
        var kept = await store.ReadReportTokensAsync();
        await store.SaveReportTokensAsync(new([.. kept.Rows, new("ghost", "hermes", Convert.ToHexStringLower(AgentReportRules.Hash(ghost)), AgentReportRules.Tag(ghost), rig.Clock.GetUtcNow())]));
        await rig.RestartAsync();
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one"), new("ghost", "key-ghost")]);
        Check(rig.Backend.ReportTokenPlace(AgentReportRules.Hash(ghost)) is null && !rig.Backend.ReportsState.Single(s => s.Profile == "ghost").On, "an orphaned token came back with its profile");
        Check(rig.Backend.ReportTokenPlace(AgentReportRules.Hash(token)) is not null, "the live token survived the load's pruning");

        // Stopping: only a known token from home learns it; anyone else gets the same 404 as ever.
        door.Host.BeginDraining();
        Check((await door.PostAsync(AgentReportRules.NewToken(), Text("x"))).Refused && (await door.CheckAsync(null)).Refused, "a stranger saw the server stopping");
        Check((await door.PostAsync(token, Text("x"))).Status == HttpStatusCode.ServiceUnavailable, "a known token while stopping");

        // An unreadable settings file reads as no profiles: the load must not prune every token against that.
        var settingsFile = Path.Combine(rig.Root, "settings.protected");
        var settingsBytes = await File.ReadAllBytesAsync(settingsFile);
        await File.WriteAllBytesAsync(settingsFile, [1, 2, 3]);
        await rig.RestartAsync();
        Check((await store.ReadReportTokensAsync()).Rows.Any(r => r.Profile == "mltest"), "an unreadable settings file pruned the live token");
        await File.WriteAllBytesAsync(settingsFile, settingsBytes);
        await rig.RestartAsync();
        Check(rig.Backend.ReportTokenPlace(AgentReportRules.Hash(token)) is not null, "the token after the settings read again");

        // A forward's words and a scheduled prompt's label follow the literal rule too.
        Check(ForwardContent.Text(Row(Chat, "<b>disk</b> &amp; more")) == "<b>disk</b> &amp; more", "a forward of a Hermes row");
        Check(HermesThreads.ScheduledLabel("<b>brief</b> &amp; news") == "Scheduled: <b>brief</b> &amp; news", "a scheduled prompt's label");
        // The Windows server's form names 127.0.0.1 and its own port, whatever address its page was opened by.
        await using (var desktop = await Door.StartAsync(rig, page: true, desktop: true))
        {
            var (signed, _) = await PostFormAsync(desktop, "/login", new() { ["password"] = Password }, null);
            var cookie = CookieOf(signed) ?? throw new Exception("No cookie: " + signed.StatusCode);
            var (_, form) = await GetAsync(desktop, ServerPage.ReportCodePath + "?profile=mltest", cookie);
            Check(form.Contains($"value=\"127.0.0.1:{desktop.Host.Port}\"", StringComparison.Ordinal) && form.Contains("only from Hermes running on this PC", StringComparison.Ordinal),
                "the Windows server's default report address");
        }
        Console.WriteLine("PASS Hermes reports' edge cases: a failed save is a 503 and its retry a new delivery; an orphaned token is dropped on load; only a known token learns the server is stopping; forwards and scheduled labels stay literal");
    }

    private static async Task TokensAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var good = await door.PostAsync(token, Text("first report"));
        Check(good.Delivered && good.Type == "application/json", "a good token: " + good);
        Check((await StoredAsync(rig, good.Field("id")!))?.Text == "first report", "the report is in the thread under the id answered");
        Check((await door.CheckAsync(token)).Status == HttpStatusCode.NoContent, "the check route with a good token");

        var wrong = AgentReportRules.NewToken();
        Check((await door.PostAsync(wrong, Text("x"))).Refused && (await door.CheckAsync(wrong)).Refused, "a wrong token");
        Check((await door.PostAsync("not-a-token", Text("x"))).Refused && (await door.PostAsync(token[..^1], Text("x"))).Refused, "a malformed token");
        Check((await door.SendAsync(HttpMethod.Post, "/v1/reports", null, Text("x"))).Refused && (await door.CheckAsync(null)).Refused, "no token");
        Check((await door.SendAsync(HttpMethod.Post, "/v1/reports", null, Text("x"), r => r.Headers.TryAddWithoutValidation("Authorization", "bearer " + token))).Refused, "another scheme's spelling");
        Check((await door.SendAsync(HttpMethod.Get, "/v1/reports", token)).Refused && (await door.SendAsync(HttpMethod.Post, "/v1/reports/check", token, Text("x"))).Refused, "the wrong method");

        // A new code stops the old one at once.
        var renewed = await rig.Backend.IssueReportTokenAsync("mltest");
        Check((await door.PostAsync(token, Text("old code"))).Refused && (await door.CheckAsync(token)).Refused, "the old token after a new code");
        Check((await door.PostAsync(renewed, Text("new code"))).Delivered, "the new token");
        // Turned off: refused.
        await rig.Backend.TurnOffReportsAsync("mltest");
        Check((await door.PostAsync(renewed, Text("after off"))).Refused && (await door.CheckAsync(renewed)).Refused, "a token after Turn off");
        Check(!rig.Backend.ReportsState.Single().On, "the profile's reports are off");
        // The profile removed: refused, and its token forgotten, so the profile added back does not bring it back.
        var third = await rig.Backend.IssueReportTokenAsync("mltest");
        Check((await door.CheckAsync(third)).Status == HttpStatusCode.NoContent, "a third token");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("default", "key-default")]);
        Check((await door.PostAsync(third, Text("profile gone"))).Refused, "a token after its profile was removed");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one"), new("default", "key-default")]);
        Check((await door.PostAsync(third, Text("profile back"))).Refused && rig.Backend.ReportsState.All(s => !s.On), "a removed profile's token came back with the profile");
        var texts = (await rig.MessagesAsync()).Select(m => m.Text).ToArray();
        Check(!texts.Any(t => t is "x" or "old code" or "after off" or "profile gone" or "profile back"), "a refused report reached the thread");
        Check(!(door.AllLogs() + rig.AllLogs()).Contains(token[5..], StringComparison.Ordinal) && !(door.AllLogs() + rig.AllLogs()).Contains(renewed[5..], StringComparison.Ordinal), "a token reached the log");
        Console.WriteLine("PASS Hermes reports: a good token is 202 {id, delivered}; a wrong, malformed or missing token, the old one after New code, one after Turn off or after its profile is removed is a 404 with no body");
    }

    private static async Task OriginAndNetworkAsync()
    {
        await using var rig = await Rig.StartAsync();
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        await using (var door = await Door.StartAsync(rig))
        {
            var origin = await door.PostAsync(token, Text("from a web page"), r => r.Headers.TryAddWithoutValidation("Origin", "https://evil.example"));
            Check(origin.Refused, "an Origin header: " + origin);
            Check((await door.PostAsync(token, Text("own origin"), r => r.Headers.TryAddWithoutValidation("Origin", door.Origin))).Refused, "even the server's own origin");
            Check((await door.PostAsync(token, Text("with a query"), path: "/v1/reports?x=1")).Refused && (await door.SendAsync(HttpMethod.Get, "/v1/reports/check?x=1", token)).Refused, "a query string");
            Check((await door.PostAsync(token, Text("other case"), path: "/V1/Reports")).Status == HttpStatusCode.NotFound, "the path in another case");
            Check(door.AllLogs().Contains("hermes report outcome=refused reason=origin", StringComparison.Ordinal), "the origin refusal logged: " + door.AllLogs());
            // Each kind of refusal is logged the first time it happens, not only the first refusal of all: one count
            // would hide the address refusals behind a token one.
            Check(door.AllLogs().Contains("hermes report outcome=refused reason=query", StringComparison.Ordinal)
                && Regex.Matches(door.AllLogs(), "reason=origin").Count == 1, "each kind of refusal logged once: " + door.AllLogs());
        }
        // Not from the home network (a public address, or the Docker gateway a published port shows): 404, said in the
        // log and on the page's line.
        var refusals = 0;
        await using (var door = await Door.StartAsync(rig, home: _ => { Interlocked.Increment(ref refusals); return false; }))
        {
            Check((await door.PostAsync(token, Text("from outside"))).Refused && (await door.CheckAsync(token)).Refused, "a peer outside the home network");
            Check(refusals >= 2, "the home check was asked");
            Check(Regex.IsMatch(door.AllLogs(), $"hermes report outcome=refused reason=address tag={AgentReportRules.Tag(token)}"), "reason=address logged with the token's tag: " + door.AllLogs());
            Check(rig.Backend.ReportsState.Single() is { On: true, LastRefusal: "address", LastRefusalAt: not null }, "the page's state says why");
            // A wrong token from outside says nothing on the profile's line.
            await door.PostAsync(AgentReportRules.NewToken(), Text("x"));
        }
        Check(!(await rig.MessagesAsync()).Any(m => m.Text is "from a web page" or "own origin" or "with a query" or "from outside"), "a refused report reached the thread");
        // The home check itself: a private address is home; a public one and a gateway (Docker's proxy) are not.
        var gateway = IPAddress.Parse("172.17.0.1");
        Check(ServerPage.FromHome(IPAddress.Parse("192.168.1.30"), [gateway]) && ServerPage.FromHome(IPAddress.Parse("172.17.0.5"), [gateway]), "a private address");
        Check(!ServerPage.FromHome(gateway, [gateway]) && !ServerPage.FromHome(IPAddress.Parse("8.8.8.8"), [gateway]) && !ServerPage.FromHome(null, [gateway]), "a gateway or public address");
        // A new code clears the line.
        await rig.Backend.IssueReportTokenAsync("mltest");
        Check(rig.Backend.ReportsState.Single().LastRefusal is null, "a new code still shows the old refusal");
        Console.WriteLine("PASS Hermes reports: an Origin header and a query string are 404s; a peer the home check refuses (public or gateway address) is a 404 logged reason=address, and the profile's state shows it");
    }

    private static async Task RelayedAsync()
    {
        await using var rig = await Rig.StartAsync();
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        // Every address counts as home here, so only the relay itself can refuse.
        await using var door = await Door.StartAsync(rig, home: _ => true, relay: true, tailnet: Untagged());
        using var relayed = door.Relayed();
        Check((await door.PostAsync(token, Text("through the tailnet"), via: relayed)).Refused, "a relayed report");
        Check((await door.SendAsync(HttpMethod.Get, "/v1/reports/check", token, via: relayed)).Refused, "a relayed check");
        Check(door.AllLogs().Contains("hermes report outcome=refused reason=relay", StringComparison.Ordinal), "reason=relay logged: " + door.AllLogs());
        Check((await door.PostAsync(token, Text("on the home network"))).Delivered, "the same token on the home network");
        Check(!(await rig.MessagesAsync()).Any(m => m.Text == "through the tailnet"), "a relayed report reached the thread");
        Console.WriteLine("PASS Hermes reports: a connection through the tailnet relay is a 404 (reason=relay) even with a good token and every address counted as home");
    }

    // Hermes on another computer: a code set up in one command through the door is tied to the tailnet device it ran
    // on, and taken from that device alone; another device and the home network get a 404 (reason=device), which the
    // page's line says. The page names the device as the door does.
    private static async Task TiedAsync()
    {
        const string Hermes = "100.101.102.103", Other = "100.101.102.104";
        await using var rig = await Rig.StartAsync();
        var board = new TailnetBoard(true);
        board.Set(new TailnetView("Running", Devices: [new("hermes-vm", [Hermes, "fd7a:115c:a1e0::103"]), new("laptop", [Other])]));
        await using var door = await Door.StartAsync(rig, relay: true, page: true, tailnet: board);
        using var fromHermes = door.Relayed(Hermes);
        using var fromOther = door.Relayed(Other);
        var issued = rig.Backend.IssueSetupCode("mltest");
        var token = AgentReportRules.NewToken();
        var redeemed = await HermesSetupChecks.RedeemAsync(door, issued.Code, token, "100.64.0.5:8787", via: fromHermes);
        Check(redeemed.Status == HttpStatusCode.OK && redeemed.Field("status") == "on", "a setup through the door: " + redeemed);
        Check(rig.Backend.ReportTokenPlace(AgentReportRules.Hash(token)) is AgentReportPlace.TailnetDevice tied
            && tied.Addresses.Select(a => a.ToString()).SequenceEqual([Hermes, "fd7a:115c:a1e0::103"]), "the token's tie: every address the door names for the device");
        var (signed, _) = await PostFormAsync(door, "/login", new() { ["password"] = Password }, null);
        var cookie = CookieOf(signed) ?? throw new Exception("No cookie: " + signed.StatusCode);
        Check(ReportsUnder(await CardAsync()) is { } waiting && waiting.Contains("from hermes-vm through Tailscale.", StringComparison.Ordinal), "the line before a report: " + ReportsUnder(await CardAsync()));

        Check((await door.PostAsync(token, Text("from hermes's computer"), via: fromHermes)).Delivered, "a report from the tied device");
        // The same device over its other address family is still the same device (its addresses as the door named them
        // at the setup).
        using (var fromHermes6 = door.Relayed("fd7a:115c:a1e0::103"))
            Check((await door.PostAsync(token, Text("over IPv6"), via: fromHermes6)).Delivered, "a report from the tied device's IPv6 address");
        Check((await door.SendAsync(HttpMethod.Get, "/v1/reports/check", token, via: fromHermes)).Status == HttpStatusCode.NoContent, "a check from the tied device");
        Check(ReportsUnder(await CardAsync()) is { } last && last.StartsWith("Last message ", StringComparison.Ordinal) && last.EndsWith(" From hermes-vm through Tailscale.", StringComparison.Ordinal),
            "the line after a report: " + ReportsUnder(await CardAsync()));
        Check((await door.PostAsync(token, Text("from another device"), via: fromOther)).Refused && (await door.SendAsync(HttpMethod.Get, "/v1/reports/check", token, via: fromOther)).Refused,
            "another device of the server's owner");
        Check((await door.PostAsync(token, Text("from the home network"))).Refused, "the home network");
        Check(door.AllLogs().Contains("hermes report outcome=refused reason=device", StringComparison.Ordinal) && rig.Backend.ReportsState.Single().LastRefusal == "device",
            "reason=device: " + door.AllLogs());
        Check(ReportsUnder(await CardAsync()) is { } refused && refused.EndsWith("It came from a different device.", StringComparison.Ordinal), "the refusal's line: " + ReportsUnder(await CardAsync()));
        var texts = (await rig.MessagesAsync()).Select(m => m.Text).ToArray();
        Check(texts.Contains("from hermes's computer") && !texts.Contains("from another device") && !texts.Contains("from the home network"), "what reached the thread");
        // Set up again from the home network: the new code is taken from there, and not through the door.
        var again = rig.Backend.IssueSetupCode("mltest");
        var home = AgentReportRules.NewToken();
        Check((await HermesSetupChecks.RedeemAsync(door, again.Code, home)).Status == HttpStatusCode.OK && rig.Backend.ReportTokenPlace(AgentReportRules.Hash(home)) is AgentReportPlace.Home,
            "set up again at home");
        Check((await door.PostAsync(home, Text("home again"))).Delivered && (await door.PostAsync(home, Text("through the door"), via: fromHermes)).Refused, "the home code's place");
        // A setup from the home network at an address in Tailscale's IPv6 range (a host running Tailscale itself) stays
        // a home one: the tie is kept, never guessed.
        var direct = rig.Backend.IssueSetupCode("mltest");
        var tailnetLooking = AgentReportRules.NewToken();
        Check((await rig.Backend.RedeemSetupCodeAsync(AgentReportRules.Hash(direct.Code), AgentReportRules.Hash(tailnetLooking), "192.168.1.20:8787", "fd7a:115c:a1e0::9")).Outcome
            == AgentSetupOutcome.Done && rig.Backend.ReportTokenPlace(AgentReportRules.Hash(tailnetLooking)) is AgentReportPlace.Home, "a home setup from a Tailscale-range address");
        // A device the door hadn't named at the setup keeps the one address it came from; once the door names its
        // others, they are its own too.
        board.Set(new TailnetView("Running"));
        var unnamed = rig.Backend.IssueSetupCode("mltest");
        var late = AgentReportRules.NewToken();
        Check((await HermesSetupChecks.RedeemAsync(door, unnamed.Code, late, "100.64.0.5:8787", via: fromHermes)).Status == HttpStatusCode.OK, "a setup before the door named the device");
        board.Set(new TailnetView("Running", Devices: [new("hermes-vm", [Hermes, "fd7a:115c:a1e0::103"])]));
        using (var learned = door.Relayed("fd7a:115c:a1e0::103"))
            Check((await door.PostAsync(late, Text("learned later"), via: learned)).Delivered, "the device's other address, named after the setup");
        // A tagged door can't tell the devices of the server's owner from anyone's: nothing comes through it, a report
        // or a setup.
        var taggedBoard = Untagged(new TailnetView("Running", Tagged: true, Devices: [new("hermes-vm", [Hermes])]));
        await using (var tagged = await Door.StartAsync(rig, relay: true, tailnet: taggedBoard))
        {
            using var throughTagged = tagged.Relayed(Hermes);
            var code = rig.Backend.IssueSetupCode("mltest");
            Check((await HermesSetupChecks.ProbeAsync(tagged, code.Code, via: throughTagged)).Refused
                && (await HermesSetupChecks.RedeemAsync(tagged, code.Code, AgentReportRules.NewToken(), via: throughTagged)).Refused, "a setup through a tagged door");
        }
        Console.WriteLine("PASS Hermes reports set up through the tailnet door are taken from that device alone (reason=device otherwise), and the page names it and says why one was refused");

        async Task<string> CardAsync() => (await GetAsync(door, "/manage/hermes", cookie)).Body;
    }

    // A door that runs signed in, untagged, as the server's owner: the only kind a report comes through.
    internal static TailnetBoard Untagged(TailnetView? view = null)
    {
        var board = new TailnetBoard(true);
        board.Set(view ?? new TailnetView("Running"));
        return board;
    }

    // The small line under "Can message you first".
    private static string? ReportsUnder(string html) =>
        Regex.Match(html, "<div class=\"g\">Can message you first<small>([^<]*)</small>") is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;

    private static async Task BodiesAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        void Spaced() => rig.Clock.Now += TimeSpan.FromSeconds(61);

        var over = new byte[AgentReportRules.MaxBodyBytes + 1];
        Array.Fill(over, (byte)'a');
        var large = await door.PostAsync(token, Bytes(over, "text/plain; charset=utf-8"));
        Check(large.Status == HttpStatusCode.RequestEntityTooLarge && large.Body.Length == 0, "16 KiB + 1 with its length: " + large);
        var chunked = await door.PostAsync(token, new Unsized(over, "text/plain"));
        Check(chunked.Status == HttpStatusCode.RequestEntityTooLarge && chunked.Body.Length == 0, "16 KiB + 1 sent chunked: " + chunked);
        Check((await door.PostAsync(token, Text(""))).Error(HttpStatusCode.BadRequest, "empty"), "an empty body");
        Check((await door.PostAsync(token, Text(" \n\t\u0001‮ "))).Error(HttpStatusCode.BadRequest, "empty"), "a body of spaces and controls");
        Check((await door.PostAsync(token, Bytes([(byte)'o', (byte)'k', 0xC3, 0x28], "text/plain; charset=utf-8"))).Error(HttpStatusCode.BadRequest, "invalid_text"), "invalid UTF-8");
        Check((await door.PostAsync(token, Bytes([0xEF, 0xBF], "text/plain"))).Error(HttpStatusCode.BadRequest, "invalid_text"), "UTF-8 cut short");
        Check((await door.PostAsync(token, Text(new string('a', AgentReportRules.MaxChars + 1)))).Error(HttpStatusCode.BadRequest, "invalid_text"), "8,001 characters");
        Check((await door.PostAsync(token, Text("x", "application/x-www-form-urlencoded"))).Status == HttpStatusCode.UnsupportedMediaType, "a form's content type");
        Check((await door.PostAsync(token, Text("x", "text/plain; charset=iso-8859-1"))).Status == HttpStatusCode.UnsupportedMediaType, "another charset");
        Check((await door.PostAsync(token, new ByteArrayContent("x"u8.ToArray()))).Status == HttpStatusCode.UnsupportedMediaType, "no content type");
        Check((await door.PostAsync(token, Json(new { text = 5 }))).Error(HttpStatusCode.BadRequest, "invalid_text") && (await door.PostAsync(token, Text("{nope", "application/json"))).Error(HttpStatusCode.BadRequest, "invalid_text"),
            "JSON without text, and broken JSON");
        var mismatch = await door.PostAsync(token, Json(new { text = "keyed", id = "key-b" }), Key("key-a"));
        Check(mismatch.Error(HttpStatusCode.BadRequest, "invalid_key"), "a header key and a JSON id that differ: " + mismatch);
        Check((await door.PostAsync(token, Text("bad key"), Key("has space"))).Error(HttpStatusCode.BadRequest, "invalid_key")
            && (await door.PostAsync(token, Text("long key"), Key(new string('k', AgentReportRules.MaxKeyLength + 1)))).Error(HttpStatusCode.BadRequest, "invalid_key"), "a key outside the rules");
        Check((await rig.MessagesAsync()).All(m => m.Text is not ("keyed" or "bad key" or "long key")), "a refused body reached the thread");

        var exact = await door.PostAsync(token, Text(new string('a', AgentReportRules.MaxChars)));
        Check(exact.Delivered && (await StoredAsync(rig, exact.Field("id")!))?.Text?.Length == AgentReportRules.MaxChars, "8,000 characters: " + exact.Status);
        Spaced();
        var cleaned = await door.PostAsync(token, Text("  pay‮gpj.exe\u0001 now⁦!⁩\r\nsecond\tline\u0007  "));
        Check(cleaned.Delivered && (await StoredAsync(rig, cleaned.Field("id")!))?.Text == "paygpj.exe now!\nsecond\tline", "control and bidirectional characters taken out");
        Spaced();
        var plain = await door.PostAsync(token, Text("plain words", "text/plain"));
        Check(plain.Delivered && (await StoredAsync(rig, plain.Field("id")!))?.Text == "plain words", "text/plain without a charset");
        Spaced();
        var json = await door.PostAsync(token, Json(new { text = "json words <b>é</b>", id = "json-key.1", unknown = true }));
        Check(json.Delivered && (await StoredAsync(rig, json.Field("id")!))?.Text == "json words <b>é</b>", "JSON: " + json);
        // The JSON id is the key: the same words again under that key, as a header this time, are the same report.
        var again = await door.PostAsync(token, Text("json words <b>é</b>"), Key("json-key.1"));
        Check(again.Status == HttpStatusCode.OK && again.Field("status") == "duplicate" && again.Field("id") == json.Field("id"), "the JSON id kept as the key: " + again);
        var both = await door.PostAsync(token, Json(new { text = "json words <b>é</b>", id = "json-key.1" }), Key("json-key.1"));
        Check(both.Status == HttpStatusCode.OK && both.Field("id") == json.Field("id"), "a header and a JSON id that agree");

        // Nothing logged holds a report's words or the token.
        var logs = door.AllLogs() + "\n" + rig.AllLogs();
        Check(!logs.Contains("plain words", StringComparison.Ordinal) && !logs.Contains("json words", StringComparison.Ordinal) && !logs.Contains("gpj.exe", StringComparison.Ordinal)
            && !logs.Contains("keyed", StringComparison.Ordinal) && !logs.Contains("aaaaaaaa", StringComparison.Ordinal) && !logs.Contains(token[5..], StringComparison.Ordinal), "a report's words or its token reached the log");
        Check(Regex.IsMatch(logs, $"hermes report outcome=delivered tag={AgentReportRules.Tag(token)} chars=8000"), "a delivered report is logged by its tag and length");
        Console.WriteLine("PASS Hermes reports: 16 KiB + 1 is 413 (sized or chunked); empty is 400 empty; bad UTF-8 and 8,001 characters are 400 invalid_text; another type is 415; a key mismatch is 400 invalid_key; controls and bidi are stripped; text and JSON both work; nothing logged holds the words or token");
    }

    private static async Task IdempotencyAsync()
    {
        await using var rig = await Rig.StartAsync();
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var hash = AgentReportRules.Hash(token);
        string first;
        await using (var door = await Door.StartAsync(rig))
        {
            var once = await door.PostAsync(token, Text("backup finished"), Key("job-42"));
            var twice = await door.PostAsync(token, Text("backup finished"), Key("job-42"));
            Check(once.Delivered && twice.Status == HttpStatusCode.OK && twice.Field("status") == "duplicate" && twice.Field("id") == once.Field("id"), $"the same key and words twice: {once} / {twice}");
            Check((await rig.MessagesAsync()).Count(m => m.Text == "backup finished") == 1, "one message for a retried report");
            var reused = await door.PostAsync(token, Text("backup failed"), Key("job-42"));
            Check(reused.Error(HttpStatusCode.Conflict, "key_reused"), "the same key with other words: " + reused);
            Check(!(await rig.MessagesAsync()).Any(m => m.Text == "backup failed"), "the reused key's words reached the thread");
            first = once.Field("id")!;
        }
        // The key is kept in the thread, so a restart remembers it.
        await rig.RestartAsync();
        var afterRestart = await rig.DeliverAsync(hash, "backup finished", "job-42");
        Check(afterRestart is { Outcome: AgentReportOutcome.Duplicate } && afterRestart.MessageId!.EndsWith(":" + first, StringComparison.Ordinal), "the key after a restart: " + afterRestart);
        Check((await rig.DeliverAsync(hash, "backup failed", "job-42")).Outcome == AgentReportOutcome.KeyReused, "a reused key after a restart");
        // A day later the key is free again.
        rig.Clock.Now += AgentReportRules.KeyWindow - TimeSpan.FromSeconds(1);
        Check((await rig.DeliverAsync(hash, "backup finished", "job-42")).Outcome == AgentReportOutcome.Duplicate, "the key just inside its day");
        rig.Clock.Now += TimeSpan.FromSeconds(2);
        var later = await rig.DeliverAsync(hash, "backup finished", "job-42");
        Check(later.Outcome == AgentReportOutcome.Delivered && !later.MessageId!.EndsWith(":" + first, StringComparison.Ordinal), "the same key after 24 hours: " + later);
        Check((await rig.MessagesAsync()).Count(m => m.Text == "backup finished") == 2, "a new message after 24 hours");
        // Without a key every report is its own.
        Check((await rig.DeliverAsync(hash, "same words")).Outcome == AgentReportOutcome.Delivered && (await rig.DeliverAsync(hash, "same words")).Outcome == AgentReportOutcome.Delivered, "keyless reports");
        Console.WriteLine("PASS Hermes reports: the same key and words is one message then 200 duplicate with its id; other words are 409 key_reused; the key holds after a restart and is free again after 24 hours");
    }

    private static async Task MinuteLimitAsync()
    {
        await using var rig = await Rig.StartAsync();
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var hash = AgentReportRules.Hash(token);
        for (var i = 0; i < 6; i++) Check((await rig.DeliverAsync(hash, $"minute {i}")).Outcome == AgentReportOutcome.Delivered, "report " + i);
        await using (var door = await Door.StartAsync(rig))
        {
            var seventh = await door.PostAsync(token, Text("minute 6"));
            Check(seventh.Error(HttpStatusCode.TooManyRequests, "rate_limited") && seventh.RetryAfter == TimeSpan.FromSeconds(60), "the 7th in a minute, end to end: " + seventh + " retry " + seventh.RetryAfter);
            Check((await door.CheckAsync(token)).Status == HttpStatusCode.NoContent, "a check still answers with the reports' minute full");
        }
        Check(!(await rig.MessagesAsync()).Any(m => m.Text == "minute 6"), "a limited report reached the thread");
        // The counts come from the stored reports: a restart resets nothing.
        await rig.RestartAsync();
        var limited = await rig.DeliverAsync(hash, "after restart");
        Check(limited is { Outcome: AgentReportOutcome.Limited, RetryAfter: { } wait } && wait == TimeSpan.FromSeconds(60), "the minute's limit after a restart: " + limited);
        rig.Clock.Now += TimeSpan.FromSeconds(60);
        Check((await rig.DeliverAsync(hash, "next minute")).Outcome == AgentReportOutcome.Delivered, "a minute later");
        // Checks have a minute's allowance of their own: six fill it, and the reports' minute is untouched by them (and
        // theirs by reports).
        rig.Clock.Now += TimeSpan.FromSeconds(60);
        for (var i = 0; i < 6; i++) Check((await rig.Backend.CheckReportAsync(hash)).Outcome == AgentReportOutcome.Ready, "check " + i);
        Check((await rig.Backend.CheckReportAsync(hash)) is { Outcome: AgentReportOutcome.Limited, RetryAfter: { } checkWait } && checkWait == TimeSpan.FromSeconds(60), "six checks fill the checks' minute");
        for (var i = 0; i < 6; i++) Check((await rig.DeliverAsync(hash, "after checks " + i)).Outcome == AgentReportOutcome.Delivered, "a report after six checks " + i);
        rig.Clock.Now += TimeSpan.FromSeconds(60);
        for (var i = 0; i < 6; i++) Check((await rig.DeliverAsync(hash, "before checks " + i)).Outcome == AgentReportOutcome.Delivered, "a report " + i);
        Check((await rig.Backend.CheckReportAsync(hash)).Outcome == AgentReportOutcome.Ready, "a check after six reports");
        Console.WriteLine("PASS Hermes reports: the 7th report in a minute is 429 rate_limited with Retry-After, end to end; the limit holds after a restart; checks have a minute's allowance of their own");
    }

    private static async Task HourAndDayLimitsAsync()
    {
        await using (var rig = await Rig.StartAsync())
        {
            var hash = AgentReportRules.Hash(await rig.Backend.IssueReportTokenAsync("mltest"));
            var start = rig.Clock.Now;
            // Six a minute, five minutes: thirty within the hour, none refused by the minute's limit.
            for (var batch = 0; batch < 5; batch++)
            {
                for (var i = 0; i < 6; i++) Check((await rig.DeliverAsync(hash, $"hour {batch}.{i}")).Outcome == AgentReportOutcome.Delivered, $"report {batch}.{i}");
                rig.Clock.Now += TimeSpan.FromSeconds(61);
            }
            var thirtyFirst = await rig.DeliverAsync(hash, "hour 31");
            Check(thirtyFirst is { Outcome: AgentReportOutcome.Limited, RetryAfter: { } wait } && wait == start + TimeSpan.FromHours(1) - rig.Clock.Now, "the 31st in an hour: " + thirtyFirst);
            await rig.RestartAsync();
            Check((await rig.DeliverAsync(hash, "hour 31 after restart")).Outcome == AgentReportOutcome.Limited, "the hour's limit after a restart");
            rig.Clock.Now = start + TimeSpan.FromHours(1);
            Check((await rig.DeliverAsync(hash, "next hour")).Outcome == AgentReportOutcome.Delivered, "once the first batch leaves the hour");
        }
        await using (var rig = await Rig.StartAsync())
        {
            var hash = AgentReportRules.Hash(await rig.Backend.IssueReportTokenAsync("mltest"));
            var start = rig.Clock.Now;
            var delivered = 0;
            // Thirty an hour (five batches of six, a minute apart), each hour's block an hour and a minute after the
            // last: two hundred within the day.
            for (var hour = 0; delivered < 200; hour++)
            {
                rig.Clock.Now = start + hour * TimeSpan.FromMinutes(61);
                for (var batch = 0; batch < 5 && delivered < 200; batch++)
                {
                    for (var i = 0; i < 6 && delivered < 200; i++)
                    {
                        var outcome = await rig.DeliverAsync(hash, $"day {delivered}");
                        Check(outcome.Outcome == AgentReportOutcome.Delivered, $"report {delivered}: {outcome}");
                        delivered++;
                    }
                    rig.Clock.Now += TimeSpan.FromSeconds(61);
                }
            }
            var last = rig.Clock.Now;
            var over = await rig.DeliverAsync(hash, "day 201");
            Check(over is { Outcome: AgentReportOutcome.Limited, RetryAfter: { } wait } && wait == start + TimeSpan.FromDays(1) - last && wait > TimeSpan.FromHours(1), "the 201st in a day: " + over);
            await rig.RestartAsync();
            rig.Clock.Now += TimeSpan.FromHours(2);
            Check((await rig.DeliverAsync(hash, "day 201 after restart")).Outcome == AgentReportOutcome.Limited, "the day's limit after a restart, with the minute and hour clear");
            rig.Clock.Now = start + TimeSpan.FromDays(1);
            Check((await rig.DeliverAsync(hash, "next day")).Outcome == AgentReportOutcome.Delivered, "once the first block leaves the day");
        }
        Console.WriteLine("PASS Hermes reports: the 31st report in an hour and the 201st in a day are refused with the wait until the window frees, and both limits hold after a restart");
    }

    private static async Task TooManyNoteAsync()
    {
        await using var rig = await Rig.StartAsync();
        var hash = AgentReportRules.Hash(await rig.Backend.IssueReportTokenAsync("mltest"));
        async Task<int> Notes() => (await rig.MessagesAsync()).Count(m => m.Text == HermesBackend.TooManyReports);
        async Task FillMinute()
        {
            for (var i = 0; i < 6; i++) Check((await rig.DeliverAsync(hash, "fill")).Outcome == AgentReportOutcome.Delivered, "filling the minute");
        }
        await FillMinute();
        for (var i = 0; i < 4; i++) Check((await rig.DeliverAsync(hash, "too many")).Outcome == AgentReportOutcome.Limited, "over the limit");
        Check(await Notes() == 1, "one note for a burst over the limit");
        var note = (await rig.MessagesAsync()).Single(m => m.Text == HermesBackend.TooManyReports);
        Check(note.Type == "system" && !note.IsOutgoing, "the note is a line of ours");
        Check((await rig.Backend.GetChatAsync(Chat)).UnreadCount == 6, "the note adds no unread");
        Check(rig.Events.Where(e => e.Ids?.Contains(note.Id) == true).All(e => e.IsNewMessage != true), "the note is never told as new");
        // Half an hour later, over again: still the one note.
        rig.Clock.Now += TimeSpan.FromMinutes(30);
        await FillMinute();
        Check((await rig.DeliverAsync(hash, "too many")).Outcome == AgentReportOutcome.Limited && await Notes() == 1, "a second note within the hour");
        // An hour after the note, over again: a second note.
        rig.Clock.Now += TimeSpan.FromMinutes(31);
        await FillMinute();
        Check((await rig.DeliverAsync(hash, "too many")).Outcome == AgentReportOutcome.Limited && await Notes() == 2, "no note an hour later");
        Check(!(await rig.MessagesAsync()).Any(m => m.Text == "too many"), "a limited report reached the thread");
        Console.WriteLine("PASS Hermes reports: over a limit the thread gets one note an hour, a line of ours that is not unread and never told as new");
    }

    private static async Task UnreadNotifyAndTwoClientsAsync()
    {
        // The real clock here: the notifier passes over messages older than a few minutes.
        var folder = Directory.CreateTempSubdirectory("messages-reports-push").FullName;
        var fake = new HermesChecks.FakeHermes();
        var backend = new HermesBackend(new HermesChecks.Protector(), new HermesStore(Path.Combine(folder, "hermes"), new HermesChecks.Protector()),
            new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan }, log: _ => { }) { AcceptWait = TimeSpan.FromSeconds(2), FillEvery = TimeSpan.Zero, FollowSteps = [TimeSpan.FromMilliseconds(20)] };
        try
        {
            await backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one")]);
            using var events = new EventLog(backend);
            var registry = await PushRegistry.LoadAsync(folder, new PushChecks.OpenProtector(), _ => { }, id => id == "phone");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var key = WebPushEncryption.Point(phone);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new("phone", "token-phone", "com.wrenchware.messages", key, auth, DateTimeOffset.UtcNow, BackgroundSync: true));
            var transport = new PushChecks.KeptTransport();
            await using var notifier = new PushNotifier(events, backend, backend, registry, transport, _ => false, _ => { }, new PushChecks.Rows(NotificationIdentity.ProfileOf(PushChecks.LocalKey)!),
                () => PushChecks.LocalKey);
            // Two clients' feeds beside the notifier's.
            using var pc = events.Subscribe();
            using var tablet = events.Subscribe();
            await Until(() => events.SubscriberCount == 3, "the feeds");
            events.Start();
            PushMessage[] Opened() { lock (transport.Sent) return [.. transport.Sent.Select(sent => JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(sent.Push, phone, key, auth), ProtocolJson.Options)!)]; }
            async Task<bool> Hears(EventSubscription feed, Func<RealtimeEvent, bool> wanted)
            {
                using var limit = new CancellationTokenSource(Patience);
                while (await feed.ReadAsync(limit.Token) is { } item)
                    if (item.Event is { } change && wanted(change)) return true;
                return false;
            }

            Check((await backend.GetChatAsync(Chat)).UnreadCount == 0, "nothing unread before");
            var token = await backend.IssueReportTokenAsync("mltest");
            var delivered = await backend.DeliverReportAsync(AgentReportRules.Hash(token), "The nightly backup finished.", null);
            Check(delivered.Outcome == AgentReportOutcome.Delivered, "delivered");
            var id = delivered.MessageId!;
            Check((await backend.GetChatAsync(Chat)).UnreadCount == 1, "a report raises the unread count");
            var message = (await backend.GetMessagesAsync(Chat)).Items.Single(m => m.Id == id);
            Check(!message.IsOutgoing && message.Type is null && message.SenderId == Chat + ":agent" && message.Text == "The nightly backup finished.", "an ordinary incoming message from the thread's sender");
            Check(await Hears(pc, e => e.Kind == RealtimeKind.MessageChanged && e.Ids?.Contains(id) == true && e.IsNewMessage == true), "the PC told it is new");
            Check(await Hears(tablet, e => e.Kind == RealtimeKind.MessageChanged && e.Ids?.Contains(id) == true && e.IsNewMessage == true), "the second client told it is new");
            await Until(() => Opened().Length >= 1, "the push");
            var push = Opened().Single();
            Check(push is { Kind: "message", ChatId: Chat, Text: "The nightly backup finished.", Title: "Mltest" } && transport.Sent[0].Urgent, "the report pushed like a reply");
            // One client reads the thread: it is read for both, the other client is told the row changed, and the
            // phone's notification goes. Hermes's read names the thread in Ids only, which the notifier must not pass
            // over, or the phone's quiet notification stays up.
            await backend.MarkReadAsync(Chat, id);
            Check((await backend.GetChatAsync(Chat)).UnreadCount == 0, "the count clears");
            Check(await Hears(tablet, e => e.Kind == RealtimeKind.ChatChanged && e.Ids?.Contains(Chat) == true), "the other client told the row changed");
            await Until(() => Opened().Length >= 2, "the withdrawal");
            Check(Opened()[1] is { Kind: "read", ChatId: Chat } && !transport.Sent[1].Urgent, "the phone told the thread was read, at normal priority");
            Console.WriteLine("PASS Hermes reports: a report is an unread incoming message, told new on every client's feed and pushed like a reply; read on one client, the count clears, the other client is told and the phone's notification goes");
        }
        finally
        {
            await backend.CloseAsync();
            backend.Dispose();
            try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task OrderingAsync()
    {
        await using var rig = await Rig.StartAsync();
        var hash = AgentReportRules.Hash(await rig.Backend.IssueReportTokenAsync("mltest"));
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Backend.SendTextAsync(Chat, "What's the weather?");
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        string? replyId = null;
        await Until(async () => (replyId = (await rig.MessagesAsync()).FirstOrDefault(m => !m.IsOutgoing && m.Text == "Hello")?.Id) is not null, "the reply half filled in");
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        var report = await rig.DeliverAsync(hash, "Disk is nearly full.");
        Check(report.Outcome == AgentReportOutcome.Delivered, "a report while a reply streams");
        Check((await rig.MessagesAsync()).Any(m => m.Id == replyId && m.Text == "Hello"), "the reply still filling in");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await rig.MessagesAsync()).Any(m => m.Id == replyId && m.Text == "Hello there"), "the reply finished");
        var messages = (await rig.MessagesAsync()).Where(m => m.Type != "system").ToArray();
        Check(messages.Select(m => m.Text).SequenceEqual(["What's the weather?", "Hello there", "Disk is nearly full."]), "both present, in order: " + string.Join(" | ", messages.Select(m => m.Text)));
        Check(messages.Count(m => m.Id == replyId) == 1 && messages[1].Id == replyId && messages[2].Id == report.MessageId, "the reply finished in place");
        Check(messages.Zip(messages.Skip(1)).All(pair => pair.First.Timestamp <= pair.Second.Timestamp), "ordered by time");
        await Until(() => Task.FromResult(rig.Events.Count(e => e.IsNewMessage == true) == 2), "the report and the whole reply each told new once");
        Check((await rig.Backend.GetChatAsync(Chat)).UnreadCount == 2, "both unread");
        // A report never starts a turn.
        Check(rig.Hermes.Turns == 1, "a report reached Hermes");
        Console.WriteLine("PASS Hermes reports: a report arriving while a reply streams keeps both, the reply finishing in place, in time order, and never starts a turn");
    }

    // ---- The page ----

    internal static string? CookieOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) && values.FirstOrDefault(value => value.StartsWith(ServerPage.CookieName + "=", StringComparison.Ordinal)) is { } set
            ? set[..set.IndexOf(';')] : null;

    internal static async Task<(HttpResponseMessage Response, string Body)> GetAsync(Door door, string path, string? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        var response = await door.Client.SendAsync(request);
        return (response, await response.Content.ReadAsStringAsync());
    }

    internal static Task<(HttpResponseMessage Response, string Body)> PostFormAsync(Door door, string path, Dictionary<string, string> fields, string? cookie) =>
        PostFieldsAsync(door, path, fields, cookie);

    // A form that may name a field more than once (the Files page's selection posts an id each).
    internal static async Task<(HttpResponseMessage Response, string Body)> PostFieldsAsync(Door door, string path, IEnumerable<KeyValuePair<string, string>> fields, string? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(fields) };
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        request.Headers.Add("Origin", door.Origin);
        var response = await door.Client.SendAsync(request);
        return (response, await response.Content.ReadAsStringAsync());
    }

    private static string? ReportsLine(string html) =>
        Regex.Match(html, "<div class=\"g\">Can message you first<small>[^<]*</small></div><span class=\"v[^\"]*\">(?:<i[^>]*></i>)?(On|Off)</span>") is { Success: true } m ? m.Groups[1].Value : null;

    private static async Task PageAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig, page: true);
        door.PageClock.Now += PairingCodes.LongestWait;
        var (signed, _) = await PostFormAsync(door, "/login", new() { ["password"] = Password }, null);
        var cookie = CookieOf(signed) ?? throw new Exception("No cookie: " + signed.StatusCode);
        var (_, home) = await GetAsync(door, "/", cookie);
        var form = Regex.Match(home, "name=\"form\" value=\"([^\"]+)\"").Groups[1].Value;
        Check(form.Length > 0, "the page's form token");

        var (_, card) = await GetAsync(door, "/manage/hermes", cookie);
        Check(ReportsLine(card) == "Off" && card.Contains("/hermes/reports?profile=mltest", StringComparison.Ordinal) && card.Contains(">Allow…</a>", StringComparison.Ordinal) && card.Contains("Mltest can start a conversation when a task finishes or needs your answer.", StringComparison.Ordinal), "Off with Allow");
        // Setting up by hand (the code shown once) is its own page; Set up shows the command (HermesSetupChecks).
        var (asked, askBody) = await GetAsync(door, ServerPage.ReportCodePath + "?profile=mltest", cookie);
        Check(asked.StatusCode == HttpStatusCode.OK && askBody.Contains("type=\"password\"", StringComparison.Ordinal) && !askBody.Contains("mlrc1.", StringComparison.Ordinal), "the form asks for the password");
        Check((await GetAsync(door, ServerPage.ReportCodePath + "?profile=mltest", null)).Response.StatusCode == HttpStatusCode.SeeOther, "the form without a sign-in");

        Dictionary<string, string> TurnOn(string password, string address = "192.168.1.20:8787") =>
            new() { ["form"] = form, ["profile"] = "mltest", ["address"] = address, ["password"] = password };
        // No password, a wrong one, a bad address or no sign-in: no code, nothing turned on.
        var (blank, blankBody) = await PostFormAsync(door, ServerPage.ReportCodePath, TurnOn(""), cookie);
        Check(blank.StatusCode == HttpStatusCode.Unauthorized && !blankBody.Contains("mlrc1.", StringComparison.Ordinal), "without the password: " + blank.StatusCode);
        door.PageClock.Now += PairingCodes.LongestWait;
        var (wrong, wrongBody) = await PostFormAsync(door, ServerPage.ReportCodePath, TurnOn("not the password"), cookie);
        Check(wrong.StatusCode == HttpStatusCode.Unauthorized && !wrongBody.Contains("mlrc1.", StringComparison.Ordinal), "a wrong password: " + wrong.StatusCode);
        door.PageClock.Now += PairingCodes.LongestWait;
        var (badAddress, badBody) = await PostFormAsync(door, ServerPage.ReportCodePath, TurnOn(Password, "192.168.1.20:8787/x"), cookie);
        Check(badAddress.StatusCode == HttpStatusCode.BadRequest && !badBody.Contains("mlrc1.", StringComparison.Ordinal), "a bad address: " + badAddress.StatusCode);
        Check((await PostFormAsync(door, ServerPage.ReportCodePath, TurnOn(Password), null)).Response.StatusCode == HttpStatusCode.Forbidden, "without a sign-in");
        Check(!rig.Backend.ReportsState.Single().On, "nothing turned on without the password");

        door.PageClock.Now += PairingCodes.LongestWait;
        var (on, onBody) = await PostFormAsync(door, ServerPage.ReportCodePath, TurnOn(Password), cookie);
        var code = Regex.Match(onBody, "mlrc1\\.[A-Za-z0-9_-]+").Value;
        Check(on.StatusCode == HttpStatusCode.OK && on.Headers.CacheControl?.NoStore == true && code.Length > 0, "the code after the password: " + on.StatusCode);
        Check(AgentReportCode.Read(code) is { } read && read.Url.AbsoluteUri == "https://192.168.1.20:8787/v1/reports" && read.Sha256 == door.Host.Fingerprint, "the code's address and the host's fingerprint");
        // Copy works only through the handler the signed-in page carries (data-copy-code in JoinScript); a data-copy
        // button there does nothing.
        Check(onBody.Contains("data-copy-code=\"" + code + "\">Copy</button>", StringComparison.Ordinal) && onBody.Contains(ServerPage.JoinScript, StringComparison.Ordinal),
            "the code's Copy button is handled on its page");
        var token = AgentReportCode.Read(code)!.Value.Token;
        Check(rig.Backend.ReportsState.Single().On && (await door.PostAsync(token, Text("from the page's code"))).Delivered, "the code's token works");

        // Never on a later page.
        async Task NotShown(params string[] secrets)
        {
            foreach (var path in new[] { "/", "/manage/hermes", "/hermes/reports?profile=mltest", "/hermes", "/log" })
            {
                var (_, body) = await GetAsync(door, path, cookie);
                Check(!secrets.Any(secret => body.Contains(secret, StringComparison.Ordinal)) && !body.Contains("mlrc1.", StringComparison.Ordinal), "a code shown again on " + path);
            }
        }
        await NotShown(code, token, token[5..]);
        (_, card) = await GetAsync(door, "/manage/hermes", cookie);
        Check(ReportsLine(card) == "On" && card.Contains("Set up again…", StringComparison.Ordinal) && card.Contains("action=\"/hermes/reports/off\"", StringComparison.Ordinal), "On with Set up again and Turn off");
        // The profile's own box holds its line and, set in under it, its Reports line with New code and Turn off behind
        // the menu; the address and Change in a box apart.
        var profileBox = Regex.Match(card, "<div class=\"box\"><div class=\"row\"><span class=\"ic hm\"[^>]*></span><div class=\"g\">Mltest</div>.*?</div></div>(?=<div class=\"box)",
            RegexOptions.Singleline).Value;
        Check(profileBox.Contains("<div class=\"row sub\"><div class=\"g\">Can message you first<small>Last message ", StringComparison.Ordinal) && profileBox.Contains("<details class=\"menu\"", StringComparison.Ordinal)
            && profileBox.Contains("Set up again…", StringComparison.Ordinal) && profileBox.Contains("class=\"item danger\"", StringComparison.Ordinal), "the profile's box with its Reports line: " + profileBox);
        Check(Regex.IsMatch(card, "<div class=\"box settings\">.*Add an assistant.*Change assistants", RegexOptions.Singleline) && !card.Contains(">Address<", StringComparison.Ordinal), "Change in a box apart, the address only in the form");
        // New code starts from the address the current code names, not the one the page was opened by (a container
        // beside the server reaches it by another).
        (_, askBody) = await GetAsync(door, ServerPage.ReportCodePath + "?profile=mltest", cookie);
        Check(askBody.Contains("name=\"address\" type=\"text\" value=\"192.168.1.20:8787\"", StringComparison.Ordinal), "New code starts from the code's address");
        Check(rig.Backend.ReportsState.Single().Address == "192.168.1.20:8787", "the address kept with the token");

        // A refusal from outside the home network shows on the line.
        rig.Backend.ReportRefused(AgentReportRules.Hash(token), "address");
        (_, card) = await GetAsync(door, "/manage/hermes", cookie);
        Check(Regex.IsMatch(card, "A message was refused [^.<]+\\. It didn(&#39;|')t come from your home network\\."), "the refusal on the line");
        // MESSAGELINK_PAGE_DUMP=<folder> keeps the card with reports on, as a browser got it, to look at.
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
        {
            Directory.CreateDirectory(dump);
            File.WriteAllText(Path.Combine(dump, "hermes-reports.html"), card);
        }

        // New code: asked again, a new code, the old one stops.
        door.PageClock.Now += PairingCodes.LongestWait;
        var (renewed, renewedBody) = await PostFormAsync(door, ServerPage.ReportCodePath, TurnOn(Password), cookie);
        var code2 = Regex.Match(renewedBody, "mlrc1\\.[A-Za-z0-9_-]+").Value;
        var token2 = AgentReportCode.Read(code2)?.Token;
        Check(renewed.StatusCode == HttpStatusCode.OK && token2 is not null && token2 != token, "a new code");
        Check((await door.PostAsync(token, Text("old code"))).Refused && (await door.PostAsync(token2!, Text("new code"))).Delivered, "the old code stops at once");
        await NotShown(code2, token2!, token2![5..]);

        // Turn off, from the line's form.
        Check((await PostFormAsync(door, "/hermes/reports/off", new() { ["form"] = "forged", ["profile"] = "mltest" }, cookie)).Response.StatusCode == HttpStatusCode.Forbidden, "Turn off without the form token");
        Check((await GetAsync(door, "/hermes/reports/off", cookie)).Response.StatusCode == HttpStatusCode.MethodNotAllowed, "Turn off by GET");
        var (off, _) = await PostFormAsync(door, "/hermes/reports/off", new() { ["form"] = form, ["profile"] = "mltest" }, cookie);
        Check(off.StatusCode == HttpStatusCode.SeeOther && off.Headers.Location?.OriginalString == "/manage/hermes?done=reports_off", "turned off: " + off.StatusCode);
        Check(!rig.Backend.ReportsState.Single().On && (await door.PostAsync(token2!, Text("after off"))).Refused, "the code stops when turned off");
        (_, card) = await GetAsync(door, "/manage/hermes", cookie);
        Check(ReportsLine(card) == "Off", "Reports: Off again");

        // The scripts' download is for a signed-in browser only.
        var (zip, _) = await GetAsync(door, ServerPage.ReportScriptPath, cookie);
        var bytes = await zip.Content.ReadAsByteArrayAsync();
        Check(zip.StatusCode == HttpStatusCode.OK && zip.Content.Headers.ContentType?.MediaType == "application/zip" && bytes.Length >= 22 && bytes[0] == (byte)'P' && bytes[1] == (byte)'K', "the zip, signed in");
        using (var archive = new System.IO.Compression.ZipArchive(new MemoryStream(bytes)))
            Check(archive.Entries.All(entry => ServerPage.ReportScriptFiles.Contains(entry.FullName)), "only the scripts' files");
        var (signedOut, signedOutBody) = await GetAsync(door, ServerPage.ReportScriptPath, null);
        Check(signedOut.StatusCode != HttpStatusCode.OK && signedOut.Content.Headers.ContentType?.MediaType != "application/zip" && !signedOutBody.StartsWith("PK", StringComparison.Ordinal), "the zip without a sign-in: " + signedOut.StatusCode);

        var logs = door.AllLogs() + "\n" + rig.AllLogs();
        Check(!logs.Contains(code[6..], StringComparison.Ordinal) && !logs.Contains(code2[6..], StringComparison.Ordinal) && !logs.Contains(token[5..], StringComparison.Ordinal)
            && !logs.Contains(token2[5..], StringComparison.Ordinal) && !logs.Contains("from the page's code", StringComparison.Ordinal), "a code, token or report reached the log");
        Check(logs.Contains("server page reports outcome=issued", StringComparison.Ordinal) && logs.Contains("server page reports outcome=off", StringComparison.Ordinal), "the page's actions logged");
        Console.WriteLine("PASS Hermes reports: the page shows Reports Off/On; Turn on and New code show the code once, only after the password and never on a later page; the old code stops; Turn off works; the scripts' zip needs a sign-in");
    }
}
