using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Services;
using MessageLink.Server.Network;
using MessageLink.Protocol;

// Signing in on the server's page: the view's own socket, refused without the page's cookie, its form token, its own
// origin or the home network; the page and a protocol connection driving the one RemoteSignInSessions, one at a time,
// input only from whoever started it; nothing typed or shown logged or kept; the view's markup and its script's hash.
// Driven as a browser drives it, over TLS to 127.0.0.1 with the pinned certificate, against a scripted browser port.
// Nothing here touches an account.
internal static class ServerPageSignInChecks
{
    private const string Password = "correct horse battery";
    private const string Typed = "typed-secret-4417";
    // A JPEG's first bytes and a marker, as the picture: what must never reach a log or a file.
    private static readonly byte[] Picture = [0xFF, 0xD8, 0xFF, 0xE0, .. "picture-marker-9031"u8.ToArray(), 0xFF, 0xD9];

    public static async Task RunAsync()
    {
        await RefusedAsync();
        await PageDrivesAsync();
        await SignedOutWhileReceivingAsync();
        await OneAtATimeAsync();
        await AccountRefusedAsync();
        await MarkupAsync();
        Composition();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerPageSignInChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var limit = DateTime.UtcNow.AddSeconds(4);
        while (!condition())
        {
            if (DateTime.UtcNow > limit) throw new TimeoutException("Waited too long for " + what);
            await Task.Delay(5);
        }
    }

    private static async Task<Exception?> Catch(Func<Task> call)
    {
        try { await call(); return null; }
        catch (Exception failure) { return failure; }
    }

    private static Task<T> Within<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(4));

    // ---- The server's browser, scripted ----

    private sealed class Browser : IRemoteCookieSignInHost
    {
        public List<(string Service, RemoteSignInRequest Request)> Requests { get; } = [];
        public List<(object Owner, RemoteSignInInput[] Events)> Inputs { get; } = [];
        public volatile bool Cancelled;
        public bool HoldInput;
        public TaskCompletionSource InputStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool InputCancelled;
        private volatile object? owner;

        public bool Offers(string service) => service is RemoteSignInServices.Messenger or RemoteSignInServices.Instagram;

        // Shows a picture, then waits for the person's Done, then hands back the cookies; or ends with the caller's
        // cancel.
        public async Task<Dictionary<string, string>> SignInAsync(string service, RemoteSignInRequest request, IRemoteSignInOutput output, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add((service, request));
            owner = request.Owner;
            try
            {
                output.Frame(new RemoteSignInFrame(Convert.ToBase64String(Picture), 1280, 800));
                while (!SawDone) await Task.Delay(5, cancellationToken);
                output.SignedIn();
                return new Dictionary<string, string>(StringComparer.Ordinal) { ["c_user"] = "100000000000001", ["xs"] = "xs-synthetic", ["datr"] = "datr-synthetic" };
            }
            catch (OperationCanceledException) { Cancelled = true; throw; }
            finally
            {
                owner = null;
                lock (Inputs) Inputs.Clear();
            }
        }

        public async Task InputAsync(object from, IReadOnlyList<RemoteSignInInput> events, CancellationToken cancellationToken)
        {
            if (owner is null || !ReferenceEquals(owner, from)) throw new InvalidOperationException("no_sign_in");
            lock (Inputs) Inputs.Add((from, [.. events]));
            if (HoldInput)
            {
                InputStarted.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                catch (OperationCanceledException) { InputCancelled = true; throw; }
            }
        }

        public bool SawDone { get { lock (Inputs) return Inputs.Any(input => input.Events.Any(item => item.Kind == RemoteSignIn.DoneKind)); } }
        public RemoteSignInInput[] Seen { get { lock (Inputs) return [.. Inputs.SelectMany(input => input.Events)]; } }
        public object[] Owners { get { lock (Inputs) return [.. Inputs.Select(input => input.Owner)]; } }
    }

    private sealed class Messenger : IMessengerAccount
    {
        public MessengerAccountState State => new(false, false, false, MessengerEncryption.Off);
        public event EventHandler? Changed { add { } remove { } }
        public List<Dictionary<string, string>> Connects { get; } = [];
        public Task<bool> HasUsableSavedSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        // What the connect throws instead of connecting, as the server's account binding refuses one.
        public Exception? Refuse { get; set; }
        public Task<int> ConnectAsync(Dictionary<string, string>? cookies, CancellationToken cancellationToken = default)
        {
            if (Refuse is { } refused) return Task.FromException<int>(refused);
            lock (Connects) Connects.Add(new Dictionary<string, string>(cookies!, StringComparer.Ordinal));
            return Task.FromResult(7);
        }
        public Task<AccountRestore> RestoreAsync(Func<bool> stopped) => Task.FromResult(new AccountRestore(null, Skipped: true));
        public Task<string> DescribeAsync(CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<bool> RefreshEncryptedStateAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<string?> EnableEncryptedAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> EnableEncryptedAfterSignInAsync() => Task.FromResult<string?>(null);
        public Task SignOutAsync() => Task.CompletedTask;
    }

    private sealed class Admin : IServerAdmin
    {
        public Task<ServerStatus> StatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ServerStatus("9.9.9", ProtocolVersion.Current, ProtocolVersion.Supported, DateTimeOffset.UnixEpoch, ChromeSandboxWords.Active, "ghcr:google", "0123456789ab"));
        public Task<IReadOnlyList<ServerAccount>> AccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ServerAccount>>([]);
        public Task<AccountRemoved> RemoveAccountAsync(string provider, string? key, CancellationToken cancellationToken = default) => throw new InvalidOperationException("not_in_test");
    }

    // A server with the page and the scripted browser (Messenger only: no Google, no Voice, and no Instagram account to
    // connect), and a browser for it.
    private sealed class Site : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-page-signin-" + Guid.NewGuid().ToString("N"));
        public StateImportChecks.Lines Lines { get; } = new();
        public Browser Port { get; } = new();
        public Messenger Account { get; } = new();
        public ProtocolServices Services { get; }
        public NetworkServer Host { get; private set; } = null!;
        public HttpClient Http { get; private set; } = null!;
        public string Origin => $"https://127.0.0.1:{Host.Port}";

        private Site(bool offered)
        {
            Services = offered ? new ProtocolServices(MessengerAccount: Account, MetaRemoteSignIn: Port, Admin: new Admin()) : new ProtocolServices(Admin: new Admin());
            Services.SignIns.EndingGrace = TimeSpan.FromMilliseconds(100);
        }

        public static async Task<Site> StartAsync(bool home = true, bool offered = true, Func<string, bool>? desktop = null, TimeSpan? recheck = null)
        {
            var site = new Site(offered);
            Directory.CreateDirectory(site.Root);
            site.Host = await NetworkServer.StartAsync(site.Services, new OperationJournal(), "9.9.9",
                new NetworkServerOptions(Path.Combine(site.Root, "data"), new TestKit.XorProtector(), site.Lines.Add)
                {
                    BindAddress = "127.0.0.1", Port = 0, KeysFolder = Path.Combine(site.Root, "keys"), PagePassword = Password, PasswordGrace = TimeSpan.Zero, HomeCheck = home ? null : _ => false, DesktopSignIn = desktop,
                    PageParts = recheck is { } every ? parts => parts with { SignInRecheck = every } : null,
                });
            var pin = site.Host.Fingerprint;
            site.Http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false,
                SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && NetworkEndpoint.Fingerprint(certificate) == pin },
            }) { BaseAddress = new Uri(site.Origin) };
            return site;
        }

        public async Task<(string Cookie, string Token)> SignedInAsync()
        {
            using var login = new HttpRequestMessage(HttpMethod.Post, "/login") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["password"] = Password }) };
            login.Headers.Add("Origin", Origin);
            var response = await Http.SendAsync(login);
            var set = response.Headers.GetValues("Set-Cookie").First(value => value.StartsWith(ServerPage.CookieName + "=", StringComparison.Ordinal));
            var cookie = set[..set.IndexOf(';')];
            var (_, home) = await GetAsync("/", cookie);
            return (cookie, Regex.Match(home, "name=\"form\" value=\"([^\"]+)\"").Groups[1].Value);
        }

        public async Task<(HttpResponseMessage Response, string Body)> GetAsync(string path, string? cookie = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            var response = await Http.SendAsync(request);
            return (response, await response.Content.ReadAsStringAsync());
        }

        public async Task<HttpStatusCode> LogoutAsync(string cookie, string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/logout") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["form"] = token }) };
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("Origin", Origin);
            return (await Http.SendAsync(request)).StatusCode;
        }

        // The view as the password buys it, and the pass in it.
        public async Task<(HttpResponseMessage Response, string Body)> ViewAsync(string cookie, string token, string query = "service=messenger", string password = Password)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ServerPage.SignInPath + "?" + query)
            { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["form"] = token, ["password"] = password }) };
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("Origin", Origin);
            var response = await Http.SendAsync(request);
            return (response, await response.Content.ReadAsStringAsync());
        }

        public async Task<string> GrantAsync(string cookie, string token)
        {
            var (_, view) = await ViewAsync(cookie, token);
            return Regex.Match(view, "data-grant=\"([^\"]+)\"").Groups[1].Value;
        }

        // The view's socket as a browser opens it; the status the server answered when it refused.
        public async Task<(ClientWebSocket? Socket, HttpStatusCode Status)> OpenAsync(string? cookie, string? token, string service = RemoteSignInServices.Messenger, string? origin = "",
            string? fetchSite = null, string path = ServerPage.SignInSocketPath, string? grant = null)
        {
            var socket = new ClientWebSocket();
            var pin = Host.Fingerprint;
            socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && NetworkEndpoint.Fingerprint(certificate) == pin;
            socket.Options.CollectHttpResponseDetails = true;
            if (cookie is not null) socket.Options.SetRequestHeader("Cookie", cookie);
            if (origin is not null) socket.Options.SetRequestHeader("Origin", origin.Length == 0 ? Origin : origin);
            if (fetchSite is not null) socket.Options.SetRequestHeader("Sec-Fetch-Site", fetchSite);
            var query = path == ServerPage.SignInSocketPath ? $"?service={Uri.EscapeDataString(service)}" + (token is null ? "" : "&form=" + Uri.EscapeDataString(token)) + (grant is null ? "" : "&grant=" + Uri.EscapeDataString(grant)) : "";
            try
            {
                await socket.ConnectAsync(new Uri($"wss://127.0.0.1:{Host.Port}{path}{query}"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(4));
                return (socket, HttpStatusCode.SwitchingProtocols);
            }
            catch (WebSocketException)
            {
                var status = socket.HttpStatusCode;
                socket.Dispose();
                return (null, status);
            }
        }

        // Every file the server wrote, read whole: what must never hold a picture or a keystroke.
        public string Written() => string.Join("\n", Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories).Select(file => Encoding.Latin1.GetString(File.ReadAllBytes(file))));

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await Host.DisposeAsync();
            try { Directory.Delete(Root, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
    }

    // What the page is sent, in order: the JSON messages as text, and each picture as its bytes.
    private sealed class Received
    {
        public List<string> Texts { get; } = [];
        public List<byte[]> Pictures { get; } = [];
        public Task Reading { get; private set; } = Task.CompletedTask;

        public static Received From(ClientWebSocket socket)
        {
            var received = new Received();
            received.Reading = Task.Run(async () =>
            {
                var buffer = new byte[1 << 20];
                try
                {
                    while (true)
                    {
                        var length = 0;
                        ValueWebSocketReceiveResult result;
                        do
                        {
                            result = await socket.ReceiveAsync(buffer.AsMemory(length), CancellationToken.None);
                            // Answered as a browser answers it.
                            if (result.MessageType == WebSocketMessageType.Close)
                            {
                                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                                return;
                            }
                            length += result.Count;
                        }
                        while (!result.EndOfMessage);
                        if (result.MessageType == WebSocketMessageType.Text) lock (received.Texts) received.Texts.Add(Encoding.UTF8.GetString(buffer, 0, length));
                        else lock (received.Pictures) received.Pictures.Add(buffer[..length]);
                    }
                }
                catch (WebSocketException) { }
            });
            return received;
        }

        public string[] All { get { lock (Texts) return [.. Texts]; } }
        public JsonElement? End => All.Select(text => JsonDocument.Parse(text).RootElement).Cast<JsonElement?>().FirstOrDefault(message => message!.Value.GetProperty("t").GetString() == "end");
        public bool Has(string kind) => All.Any(text => JsonDocument.Parse(text).RootElement.GetProperty("t").GetString() == kind);
    }

    private static Task SendAsync(ClientWebSocket socket, object batch) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(batch)), WebSocketMessageType.Text, true, CancellationToken.None);

    // ---- The socket's door ----

    private static async Task RefusedAsync()
    {
        await using (var site = await Site.StartAsync())
        {
            var (cookie, token) = await site.SignedInAsync();
            Check((await site.OpenAsync(null, token)).Status == HttpStatusCode.Forbidden, "no cookie");
            Check((await site.OpenAsync(ServerPage.CookieName + "=forged", token)).Status == HttpStatusCode.Forbidden, "a forged cookie");
            Check((await site.OpenAsync(cookie, null)).Status == HttpStatusCode.Forbidden, "no token");
            Check((await site.OpenAsync(cookie, token + "x")).Status == HttpStatusCode.Forbidden, "a wrong token");
            Check((await site.OpenAsync(cookie, token, origin: null)).Status == HttpStatusCode.Forbidden, "no origin");
            Check((await site.OpenAsync(cookie, token, origin: "https://elsewhere.example")).Status == HttpStatusCode.Forbidden, "another origin");
            Check((await site.OpenAsync(cookie, token, fetchSite: "cross-site")).Status == HttpStatusCode.Forbidden, "a cross-site fetch");
            Check((await site.OpenAsync(cookie, token, service: "madeup")).Status == HttpStatusCode.BadRequest, "a service the page does not know");
            Check((await site.OpenAsync(cookie, token, service: RemoteSignInServices.Google)).Status == HttpStatusCode.NotFound, "a service this server does not sign in");
            Check((await site.OpenAsync(cookie, token, service: RemoteSignInServices.Instagram)).Status == HttpStatusCode.NotFound, "a service it cannot connect");
            // The cookie and the form token alone do not open the browser, which can hold the kept Google profile: the
            // password buys a pass, used once.
            Check((await site.OpenAsync(cookie, token)).Status == HttpStatusCode.Forbidden, "no pass");
            Check((await site.OpenAsync(cookie, token, grant: "AB12")).Status == HttpStatusCode.Forbidden, "a made-up pass");
            var (wrong, _) = await site.ViewAsync(cookie, token, password: "not the password");
            Check(wrong.StatusCode == HttpStatusCode.Unauthorized, "the view opened on a wrong password");
           // Not a WebSocket at all: a plain request is refused, and nothing is upgraded.
            using (var plain = new HttpRequestMessage(HttpMethod.Get, $"{ServerPage.SignInSocketPath}?service=messenger&form={Uri.EscapeDataString(token)}"))
            {
                plain.Headers.Add("Cookie", cookie);
                plain.Headers.Add("Origin", site.Origin);
                Check((await site.Http.SendAsync(plain)).StatusCode == HttpStatusCode.BadRequest, "a plain request");
            }
            // The client door still refuses anything that names an origin, the page's own included, with the page's
            // cookie or without.
            Check((await site.OpenAsync(cookie, token, path: NetworkEndpoint.Target)).Status == HttpStatusCode.BadRequest, "the client socket took a page's origin");
            Check(site.Port.Requests.Count == 0, "a refused socket reached the browser");
            var lines = site.Lines.All;
            Check(lines.Contains("page sign-in service=messenger outcome=refused_cookie") && lines.Count(line => line.StartsWith("page sign-in ", StringComparison.Ordinal)) == 1,
                string.Join("|", lines));
            Check(!lines.Any(line => line.Contains(token, StringComparison.Ordinal) || line.Contains(cookie[(cookie.IndexOf('=') + 1)..], StringComparison.Ordinal) || line.Contains("madeup", StringComparison.Ordinal)),
                "a refusal logged the token, the cookie or what was asked for");
            // The page signed out: its cookie no longer opens the socket.
            Check(await site.LogoutAsync(cookie, token) == HttpStatusCode.SeeOther && (await site.OpenAsync(cookie, token)).Status == HttpStatusCode.Forbidden, "a signed-out cookie");
        }
        // Not from the home network: the door gives the page's socket nothing, all three right or not.
        await using (var away = await Site.StartAsync(home: false))
        {
            Check((await away.OpenAsync(ServerPage.CookieName + "=x", "x")).Status == HttpStatusCode.NotFound && away.Port.Requests.Count == 0, "the page's socket answered from away");
        }
        Console.WriteLine("PASS The server page's sign-in socket is refused, before any upgrade and with nothing logged but a fixed word, without the page's cookie, its form token or its own origin, cross-site, for a service the server does not sign in, as a plain request, after a sign-out and from away from home; the client socket still refuses any origin");
    }

    // ---- The page drives a sign-in ----

    private static async Task PageDrivesAsync()
    {
        await using var site = await Site.StartAsync();
        var (cookie, token) = await site.SignedInAsync();
        var pass = await site.GrantAsync(cookie, token);
        var (socket, status) = await site.OpenAsync(cookie, token, grant: pass);
        Check(status == HttpStatusCode.SwitchingProtocols && socket is not null, status.ToString());
        using var page = socket!;
        var received = Received.From(page);
        await Until(() => received.Pictures.Count > 0, "the first picture");
        // A pass opens one browser. Asked of again, it is spent.
        Check((await site.OpenAsync(cookie, token, grant: pass)).Status == HttpStatusCode.Forbidden, "a pass opened a second socket");
        // A size first, then the picture as its own bytes.
        Check(received.All[0] == "{\"t\":\"size\",\"w\":1280,\"h\":800}" && received.Pictures[0].SequenceEqual(Picture), received.All[0]);
        var (service, request) = site.Port.Requests.Single();
        Check(service == RemoteSignInServices.Messenger && request.Owner is not ProtocolDispatcher && site.Services.SignIns.OpenOn == RemoteSignInFaces.Page, "the page is not the sign-in's owner");

        // What the person does reaches the browser, from the page's own owner and in order.
        await SendAsync(page, new { events = new object[] { new { kind = "mouse", type = "mousePressed", x = 10.5, y = 20, button = "left", buttons = 1, clickCount = 1 }, new { kind = "text", text = Typed } } });
        await Until(() => site.Port.Seen.Length == 2, "the input");
        Check(site.Port.Seen[0] is { Kind: RemoteSignIn.Mouse, Type: "mousePressed", X: 10.5, Button: "left" } && site.Port.Seen[1] is { Kind: RemoteSignIn.Text, Text: Typed }
            && site.Port.Owners.All(owner => ReferenceEquals(owner, request.Owner)));
        // Not a batch, too many, or not text: dropped, and the socket stays.
        await SendAsync(page, new { nothing = 1 });
        await SendAsync(page, new { events = Enumerable.Range(0, RemoteSignIn.MaxEvents + 1).Select(_ => new { kind = "text", text = "x" }).ToArray() });
        await page.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        // Anyone else's input reaches nothing: another object.
        Check(await Catch(() => site.Services.SignIns.InputAsync(new object(), [new RemoteSignInInput(RemoteSignIn.DoneKind)], CancellationToken.None)) is InvalidOperationException { Message: "no_sign_in" });
        Check(!site.Port.SawDone && site.Port.Requests.Count == 1 && site.Port.Seen.Length == 2, "dropped input reached the browser");

        // Done: the browser closes, the account is connected once with the cookies, and the page is told each stage and
        // then how it ended.
        await SendAsync(page, new { events = new object[] { new { kind = "done" } } });
        await Within(received.Reading.ContinueWith(_ => 0));
        Check(received.Has("signedIn") && received.All.Count(text => text.Contains("\"t\":\"stage\"", StringComparison.Ordinal)) == 2, string.Join("|", received.All));
        Check(received.End is { } end && end.GetProperty("ok").GetBoolean() && end.GetProperty("say").GetString() == "Your conversations arrive on your devices in a moment. In encrypted chats, new messages arrive from now on; earlier messages stay in Messenger.",
            string.Join("|", received.All));
        Check(site.Account.Connects.Single()["xs"] == "xs-synthetic" && site.Services.SignIns.OpenOn is null);
        var lines = site.Lines.All;
        Check(lines.Contains("page sign-in service=messenger outcome=started") && lines.Contains("page sign-in service=messenger outcome=ok")
            && lines.Contains("remote sign-in service=messenger outcome=connected reason=none"), string.Join("|", lines));
        // Privacy: nothing typed, shown or signed in with is in a line or a file.
        var picture = Convert.ToBase64String(Picture);
        Check(!lines.Any(line => line.Contains(Typed, StringComparison.Ordinal) || line.Contains("picture-marker", StringComparison.Ordinal) || line.Contains(picture, StringComparison.Ordinal)
            || line.Contains("synthetic", StringComparison.Ordinal) || line.Contains(token, StringComparison.Ordinal)), "a line held what was typed, shown or signed in with");
        var written = site.Written();
        Check(!written.Contains(Typed, StringComparison.Ordinal) && !written.Contains("picture-marker", StringComparison.Ordinal) && !written.Contains(picture, StringComparison.Ordinal),
            "a file held what was typed or shown");
        Check(nameof(PageSignInLink) == new PageSignInLink(page, RemoteSignInServices.Messenger).ToString() && new RemoteSignInDriver(new object(), "page", null!, null!, null).ToString() == nameof(RemoteSignInDriver));

        // Signed out while it runs: the next input ends it, and the page is told why.
        var (again, _) = await site.OpenAsync(cookie, token, grant: await site.GrantAsync(cookie, token));
        using (var second = again!)
        {
            var told = Received.From(second);
            await Until(() => told.Pictures.Count > 0, "the second sign-in's picture");
            Check(await site.LogoutAsync(cookie, token) == HttpStatusCode.SeeOther);
            await SendAsync(second, new { events = new object[] { new { kind = "text", text = Typed } } });
            await Within(told.Reading.ContinueWith(_ => 0));
            Check(told.End is { } ended && !ended.GetProperty("ok").GetBoolean() && ended.GetProperty("say").GetString()!.StartsWith("This page was signed out", StringComparison.Ordinal)
                && site.Port.Cancelled && site.Lines.All.Contains("page sign-in service=messenger outcome=signed_out"), string.Join("|", told.All));
        }
        Console.WriteLine("PASS The page drives a sign-in in the server's browser through its socket: a size and then the picture's bytes, its input to the browser in order from its own owner alone (another object's refused, a bad batch dropped), Done then the connect, its stages and its plain outcome; a sign-out ends it; nothing typed or shown reaches a log or a file");
    }

    // ---- One at a time on the page ----

    private static async Task SignedOutWhileReceivingAsync()
    {
        foreach (var holdInput in new[] { false, true })
        {
            await using var site = await Site.StartAsync(recheck: TimeSpan.FromMilliseconds(10));
            site.Port.HoldInput = holdInput;
            var (cookie, token) = await site.SignedInAsync();
            var (socket, _) = await site.OpenAsync(cookie, token, grant: await site.GrantAsync(cookie, token));
            using var page = socket!;
            var received = Received.From(page);
            await Until(() => received.Pictures.Count > 0, "the sign-in's picture before signing out");
            if (holdInput)
            {
                await SendAsync(page, new { events = new object[] { new { kind = "text", text = Typed } } });
                await site.Port.InputStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            }
            Check(await site.LogoutAsync(cookie, token) == HttpStatusCode.SeeOther);
            // The server is either receiving or inside a browser input call; both must leave the close reply readable.
            await Within(received.Reading.ContinueWith(_ => 0));
            Check(received.End is { } ended && !ended.GetProperty("ok").GetBoolean()
                && ended.GetProperty("say").GetString()!.StartsWith("This page was signed out", StringComparison.Ordinal)
                && site.Port.Cancelled && (!holdInput || site.Port.InputCancelled) && page.State == WebSocketState.Closed, string.Join("|", received.All));
        }
        Console.WriteLine("PASS Signing out during an idle receive or a blocked browser input cancels the browser and its input, delivers its final status and completes the socket's close handshake");
    }

    private static async Task OneAtATimeAsync()
    {
        await using var site = await Site.StartAsync();
        var (cookie, token) = await site.SignedInAsync();
        // A sign-in is open on the page: another tab is told where the open one is, in plain words, and nothing of the
        // browser is shown to it.
        var (firstSocket, _) = await site.OpenAsync(cookie, token, grant: await site.GrantAsync(cookie, token));
        using (var first = firstSocket!)
        {
            var shown = Received.From(first);
            await Until(() => site.Port.Requests.Count == 1 && shown.Pictures.Count > 0, "the first sign-in");
            Check(site.Services.SignIns.OpenOn == RemoteSignInFaces.Page);
            var (socket, _) = await site.OpenAsync(cookie, token, grant: await site.GrantAsync(cookie, token));
            using (var page = socket!)
            {
                var told = Received.From(page);
                await Within(told.Reading.ContinueWith(_ => 0));
                Check(told.Pictures.Count == 0 && told.End is { } end && !end.GetProperty("ok").GetBoolean()
                    && end.GetProperty("say").GetString() == "Another sign-in is open on this page, in another tab or browser. Finish or cancel it there first.", string.Join("|", told.All));
            }
            Check(site.Lines.All.Contains("page sign-in service=messenger outcome=busy") && site.Port.Requests.Count == 1);
            // The page's Connect list says so too.
            var (_, home) = await site.GetAsync("/", cookie);
            Check(home.Contains("Another sign-in is open on this page", StringComparison.Ordinal), "the Accounts card does not say a sign-in is open");
            await first.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(4));
        }

        // Closing the socket is Cancel: the browser sees it, nothing is connected, and the page may start again at
        // once.
        await Until(() => site.Port.Cancelled && site.Services.SignIns.OpenOn is null, "the cancel");
        await Until(() => site.Lines.All.Contains("page sign-in service=messenger outcome=cancelled"), "the cancel's line");
        Check(site.Account.Connects.Count == 0);
        var (opened, _) = await site.OpenAsync(cookie, token, grant: await site.GrantAsync(cookie, token));
        using (var again = opened!)
        {
            var shown = Received.From(again);
            await Until(() => site.Port.Requests.Count == 2 && shown.Pictures.Count > 0, "the next sign-in");
            await again.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(4));
        }
        await Until(() => site.Services.SignIns.OpenOn is null, "the second cancel");

        // The sessions alone: a second start is refused naming the first's face, after the ending grace; a start right
        // after one ends is let in.
        var sessions = new RemoteSignInSessions { EndingGrace = TimeSpan.FromMilliseconds(50) };
        var gate = new TaskCompletionSource();
        var services = new ProtocolServices(RemoteSignIn: new Waiting(gate.Task));
        var output = new RemoteSignInChecks.RecordingOutput();
        var firstRun = sessions.RunAsync(services, RemoteSignInServices.Google, new RemoteSignInDriver(new object(), RemoteSignInFaces.Page, output, new Progress<string>(), null), "a", false, 0, 0, CancellationToken.None);
        Check(await Catch(() => sessions.RunAsync(services, RemoteSignInServices.Google, new RemoteSignInDriver(new object(), RemoteSignInFaces.Page, output, new Progress<string>(), null), "b", false, 0, 0,
            CancellationToken.None)) is RemoteSignInBusyException { Face: RemoteSignInFaces.Page, Message: "sign_in_busy" });
        var secondRun = sessions.RunAsync(services, RemoteSignInServices.Google, new RemoteSignInDriver(new object(), RemoteSignInFaces.Page, output, new Progress<string>(), null), "c", false, 0, 0, CancellationToken.None);
        gate.SetResult();
        await Within(firstRun);
        await Within(secondRun);
        Check(await Catch(() => sessions.RunAsync(services, RemoteSignInServices.Voice, new RemoteSignInDriver(new object(), RemoteSignInFaces.Page, output, new Progress<string>(), null), "d", false, 0, 0,
            CancellationToken.None)) is NotSupportedException, "a service without a port ran");
        Console.WriteLine("PASS One sign-in at a time on the page: a second tab is refused while one is open and told where, in plain words and on the Accounts card too; closing the socket is Cancel and the page may start again at once; the sessions alone refuse a second start naming the first's face, let one in right after another ends, and run no service without a port");
    }

    // ---- An account refusal is said as it is ----

    private static async Task AccountRefusedAsync()
    {
        await using var site = await Site.StartAsync();
        var (cookie, token) = await site.SignedInAsync();
        async Task<string> EndsWith(Exception refused)
        {
            site.Account.Refuse = refused;
            var (socket, _) = await site.OpenAsync(cookie, token, grant: await site.GrantAsync(cookie, token));
            using var page = socket!;
            var received = Received.From(page);
            await Until(() => received.Pictures.Count > 0, "the sign-in's picture");
            await SendAsync(page, new { events = new object[] { new { kind = "done" } } });
            await Within(received.Reading.ContinueWith(_ => 0));
            Check(received.End is { } end && !end.GetProperty("ok").GetBoolean(), string.Join("|", received.All));
            return received.End!.Value.GetProperty("say").GetString()!;
        }

        // Another account into a slot that has one: the page says what to do, and the line says which refusal, never
        // its sentence.
        var same = await EndsWith(new MessageLink.App.Services.AccountRefusedException(MessageLink.App.Services.AccountRefusal.SameAccount));
        Check(same == "Sign in with the same account. To use another account, choose Add account.", same);
        Check(site.Lines.All.Contains("page sign-in service=messenger outcome=account_refused reason=same_account")
            && !site.Lines.All.Any(line => line.Contains("Sign in with the same", StringComparison.Ordinal)), string.Join("|", site.Lines.All));
        var added = await EndsWith(new MessageLink.App.Services.AccountRefusedException(MessageLink.App.Services.AccountRefusal.AlreadyAdded));
        Check(added == "This account is already added. Use its Sign in again option.", added);
        // A helper the server would not start: its own sentence, which starting again can't change, and the code in the
        // line.
        var blocked = await EndsWith(new InvalidOperationException(MessageLink.App.Services.HelperStartFailure.Blocked));
        Check(blocked == MessageLink.App.Services.HelperStartFailure.Sentence(MessageLink.App.Services.HelperStartFailure.Blocked), blocked);
        Check(site.Lines.All.Contains("page sign-in service=messenger outcome=helper_blocked"), string.Join("|", site.Lines.All));
        // Instagram's start failure carries its code as a typed failure, said the same way.
        var missing = await EndsWith(new MessageLink.App.Services.HelperStartException(MessageLink.App.Services.HelperStartFailure.Missing));
        Check(missing == MessageLink.App.Services.HelperStartFailure.Sentence(MessageLink.App.Services.HelperStartFailure.Missing), missing);
        Check(site.Lines.All.Contains("page sign-in service=messenger outcome=helper_missing"), string.Join("|", site.Lines.All));
        // Any other failure, a BackendException's included, keeps the plain line: its words are not the page's to show.
        var other = await EndsWith(new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.AuthenticationRequired, "private-sentinel"));
        Check(other == "The sign-in didn't finish. Start it again.", other);
        Check(site.Lines.All.Contains("page sign-in service=messenger outcome=failed_BackendException") && site.Account.Connects.Count == 0, string.Join("|", site.Lines.All));
        Console.WriteLine("PASS An account refusal ends the page's sign-in with its own sentence (another account into a held slot, one already added) and a fixed word in the line; any other failure, a BackendException's included, keeps the plain line");
    }

    // A Google port that ends when told, for the sessions' own checks.
    private sealed class Waiting(Task until) : IRemoteSignInHost
    {
        public async Task SignInAsync(RemoteSignInRequest request, IRemoteSignInOutput output, IProgress<string> pairingEmoji, CancellationToken cancellationToken) =>
            await until.WaitAsync(cancellationToken);
        public Task InputAsync(object owner, IReadOnlyList<RemoteSignInInput> events, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // ---- The markup ----

    private static async Task MarkupAsync()
    {
        await using (var site = await Site.StartAsync())
        {
            var (cookie, formToken) = await site.SignedInAsync();
           // Asked for by its link, the view is not given: the password is asked again first, and nothing of the view
           // or its script is in the answer.
            var (_, asking) = await site.GetAsync("/sign-in?service=messenger&from=welcome", cookie);
            Check(asking.Contains("name=\"password\"", StringComparison.Ordinal) && asking.Contains("action=\"/sign-in?service=messenger&amp;from=welcome\"", StringComparison.Ordinal)
                && !asking.Contains("id=\"screen\"", StringComparison.Ordinal) && !asking.Contains("data-grant", StringComparison.Ordinal), asking);
            var (response, view) = await site.ViewAsync(cookie, formToken, "service=messenger&from=welcome");
            var policy = response.Headers.GetValues("Content-Security-Policy").Single();
            var hash = "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(ServerPage.SignInScript)));
            Check(response.StatusCode == HttpStatusCode.OK && ServerPage.SignInScriptHash == hash
                && policy == $"default-src 'none'; img-src 'self'; font-src 'self'; style-src 'unsafe-inline'; script-src '{hash}'; connect-src 'self' wss://127.0.0.1:{site.Host.Port}; form-action 'self'; frame-ancestors 'none'; base-uri 'none'", policy);
            // The one script, exactly the hashed text, and nothing outside it to run: no handlers in the markup, no
            // other script, nothing fetched from elsewhere.
            Check(Regex.Matches(view, "<script").Count == 1 && view.Contains("<script>" + ServerPage.SignInScript + "</script>", StringComparison.Ordinal)
                && !ServerPage.SignInScript.Contains("</script", StringComparison.OrdinalIgnoreCase) && !Regex.IsMatch(view, " on[a-z]+=\"") && !view.Contains("src=\"http", StringComparison.Ordinal));
            Check(ServerPage.SignInScript.Contains("'/page/sign-in?service='", StringComparison.Ordinal) && !ServerPage.SignInScript.Contains("http", StringComparison.Ordinal)
                && !ServerPage.SignInScript.Contains("localStorage", StringComparison.Ordinal) && !ServerPage.SignInScript.Contains("console", StringComparison.Ordinal), "the script reaches elsewhere or keeps something");
            // Accessible: the picture, the typing field, the buttons and the live status are named; Done is
            // Messenger's; the way back is to the walkthrough.
            Check(view.Contains("<canvas id=\"screen\" width=\"1280\" height=\"800\" role=\"img\" aria-label=\"The sign-in page, in the server's browser\">", StringComparison.Ordinal)
                && view.Contains("<textarea id=\"keys\" aria-label=\"Type into the sign-in page\" autocomplete=\"off\"", StringComparison.Ordinal)
                && view.Contains("id=\"status\" role=\"status\" aria-live=\"polite\"", StringComparison.Ordinal) && view.Contains("<button id=\"done\" type=\"button\">Done</button>", StringComparison.Ordinal)
                && view.Contains("<button id=\"cancel\" type=\"button\" class=\"quiet\">Cancel</button>", StringComparison.Ordinal)
                && view.Contains("aria-label=\"Show the keyboard to type into the sign-in page\">Keyboard</button>", StringComparison.Ordinal)
                && view.Contains("href=\"/welcome?step=accounts\">Continue setup</a>", StringComparison.Ordinal) && view.Contains("Connect Messenger</title>", StringComparison.Ordinal));
            // Every other page keeps its own policy: neither the view's script nor its socket is allowed there, and the
            // home page (without the notifications card) runs no script; its Accounts card offers Connect where the
            // server can, and says where otherwise.
            var (homeResponse, homeHtml) = await site.GetAsync("/?open=messenger", cookie);
            var home = WebUtility.HtmlDecode(homeHtml);
            var homePolicy = homeResponse.Headers.GetValues("Content-Security-Policy").Single();
            // An ordinary page reaches only its own server (the watch for a device asking to join), and carries nothing
            // of the sign-in view's.
            Check(!homePolicy.Contains(hash, StringComparison.Ordinal) && homePolicy.Contains("connect-src 'self';", StringComparison.Ordinal) && !home.Contains(ServerPage.SignInScript, StringComparison.Ordinal), homePolicy);
            Check(home.Contains("href=\"/sign-in?service=messenger\" aria-label=\"Connect: Messenger\">Connect</a>", StringComparison.Ordinal)
                && home.Contains("This server can't sign in to Google Messages in its own browser. Update the server, then try again.", StringComparison.Ordinal)
                && home.Contains("This server can't sign in to Instagram in its own browser.", StringComparison.Ordinal) && !home.Contains("/sign-in?service=google", StringComparison.Ordinal) && !home.Contains("PC that", StringComparison.Ordinal), "the Accounts card");
            var (_, step) = await site.GetAsync("/welcome?step=accounts", cookie);
            // MESSAGELINK_PAGE_DUMP=<folder> keeps the view, the home page and the walkthrough's step as a browser got
            // them, to look at.
            if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
            {
                Directory.CreateDirectory(dump);
                File.WriteAllText(Path.Combine(dump, "sign-in.html"), view);
                File.WriteAllText(Path.Combine(dump, "sign-in-home.html"), homeHtml);
                File.WriteAllText(Path.Combine(dump, "sign-in-step.html"), step);
            }
            Check(step.Contains("href=\"/sign-in?service=messenger&amp;from=welcome\"", StringComparison.Ordinal), "the walkthrough's accounts step has no Connect");
            // A service the server does not sign in to: its view says so, and runs nothing.
            var google = WebUtility.HtmlDecode((await site.GetAsync("/sign-in?service=google", cookie)).Body);
            Check(google.Contains("This server can't sign in to Google Messages in its own browser. Update the server, then try again.", StringComparison.Ordinal) && !google.Replace("<script>" + ServerPage.JoinScript + "</script>", "", StringComparison.Ordinal).Contains("<script", StringComparison.Ordinal));
            // Not signed in: the view asks for it like every page.
            Check((await site.GetAsync("/sign-in?service=messenger")).Response.StatusCode == HttpStatusCode.SeeOther);
        }
        // The Windows server: Connect is the native sign-in on its own desktop, so the page's view and socket offer
        // nothing, even with a browser port.
        await using (var windows = await Site.StartAsync(desktop: _ => true))
        {
            var (cookie, token) = await windows.SignedInAsync();
            var (_, front) = await windows.GetAsync("/", cookie);
            Check(front.Contains("action=\"/signin/desktop\"", StringComparison.Ordinal) && !front.Contains("/sign-in?service=", StringComparison.Ordinal), "the Windows server offered the page's view");
            Check((await windows.GetAsync("/sign-in?service=messenger", cookie)).Response.StatusCode == HttpStatusCode.SeeOther
                && (await windows.OpenAsync(cookie, token)).Status == HttpStatusCode.NotFound && windows.Port.Requests.Count == 0, "the Windows server ran the page's view");
        }
        // A server without its own browser at all says once what it needs, rather than the same sentence under each of
        // the four services.
        await using (var bare = await Site.StartAsync(offered: false))
        {
            var (cookie, _) = await bare.SignedInAsync();
            var home = WebUtility.HtmlDecode((await bare.GetAsync("/", cookie)).Body);
            Check(!home.Contains("/sign-in?service=", StringComparison.Ordinal) && Regex.Matches(home, "This server can't show sign-in pages, so accounts can't be connected here yet\\. It needs Google Chrome and a network of its own\\.").Count == 1, "the bare server offered a sign-in");
        }
        // The Google view: no Done, and the emoji's words.
        var services = new ProtocolServices(RemoteSignIn: new Waiting(Task.CompletedTask), Admin: new Admin());
        Check(RemoteSignInSessions.Offers(services, RemoteSignInServices.Google) && !RemoteSignInSessions.Offers(services, RemoteSignInServices.Voice) && !RemoteSignInSessions.Offers(services, "madeup"));
        Console.WriteLine("PASS The sign-in view carries its one script, allowed by its hash alone with its socket to this address, named controls and a live status, Done for Messenger only; every other page stays script-free; the Accounts card and the walkthrough offer Connect where the server's browser can sign in and say where to connect the rest");
    }

    private static void Composition()
    {
        string Source(params string[] parts) => File.ReadAllText(Path.Combine([TestKit.AppSourceRoot(), .. parts]));
        var host = Source("src", "MessageLink.Server.Network", "NetworkServer.cs");
        Check(Source("src", "MessageLink.Server.Network", "DoorAdmission.cs").Contains("string.Equals(request.Path, ServerPage.SignInSocketPath, StringComparison.Ordinal) && request.Trusted()", StringComparison.Ordinal)
            && host.Contains("Trusted = () => FromTrustedNetwork(context),", StringComparison.Ordinal)
            && host.Contains("signIns: services).ConfigureAwait(false);", StringComparison.Ordinal) && host.Contains("SignIns = signIns,", StringComparison.Ordinal), "the page's socket is not behind the home check, or not given the host's sign-ins");
        // The page's socket logs fixed words only: every line it writes is one of these shapes.
        var page = Source("src", "MessageLink.Server.Network", "ServerPage.SignIn.cs");
        var lines = page.Split('\n').Where(line => line.Contains("log($\"", StringComparison.Ordinal)).ToArray();
        Check(lines.Length == 4 && lines.All(line => line.Contains("log($\"page sign-in service=", StringComparison.Ordinal)
            && !Regex.IsMatch(line, "frame|Jpeg|[Tt]ext|events|[Cc]ookie|session|token|request", RegexOptions.None)), string.Join("\n", lines));
        // Add account is offered only where the sign-in can choose the account (SignInOffers, over these facts;
        // SignInOffersChecks).
        Check(Source("src", "MessageLink.Server.Network", "ServerPage.Home.cs").Contains("signInServices?.AccountSignIn is not null", StringComparison.Ordinal)
            && page.Contains("accountKey == \"new\"", StringComparison.Ordinal)
            && page.Contains("service + \"|\" + accountKey", StringComparison.Ordinal), "added slots need a host selector and their own password grant");
        Console.WriteLine("PASS Added accounts require the server-page selector; password grants bind both service and account slot");
    }
}
