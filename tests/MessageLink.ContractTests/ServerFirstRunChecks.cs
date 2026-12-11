using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MessageLink.App.Services.Move;
using MessageLink.Server.Network;
using MessageLink.Server.Backup;
using MessageLink.Protocol;
using Lines = StateImportChecks.Lines;
using ServerPage = MessageLink.Server.Network.ServerPage;

// The server's first run and joining by code and Tailscale made simple, server side: the QR codes the page draws (read
// back with a reader a phone would use), the join link and the PC's pasted line, the setup code and the password chosen
// on the page, the walkthrough and its checklist, a phone's code and its pairing, and "Fix it for me" against a
// stand-in for Tailscale's API. Nothing here reaches Tailscale or an account.
internal static class ServerFirstRunChecks
{
    private const string Password = "a new page password";

    public static async Task RunAsync()
    {
        Codes();
        Links();
        await SetupAsync();
        await RefusedAsync();
        await WalkthroughAsync();
        await SkippedStepsAsync();
        await PhoneAsync();
        await DesktopCodesAsync();
        HuJsonEdits();
        await FixAsync();
        await TailnetPageAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerFirstRunChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // ---- QR codes ----

    // The modules an SVG of QrCode draws, read back from its path; then the image a camera would see, read by ZXing.
    internal static bool[,] Modules(string svg, out int border)
    {
        var whole = int.Parse(Regex.Match(svg, "viewBox=\"0 0 (\\d+) \\d+\"").Groups[1].Value);
        var grid = new bool[whole, whole];
        foreach (Match run in Regex.Matches(svg, "M(\\d+) (\\d+)h(\\d+)v1h-\\d+z"))
        {
            int x = int.Parse(run.Groups[1].Value), y = int.Parse(run.Groups[2].Value), length = int.Parse(run.Groups[3].Value);
            for (var i = 0; i < length; i++) grid[y, x + i] = true;
        }
        var quiet = 0;
        while (quiet < whole && Enumerable.Range(0, whole).All(i => !grid[quiet, i])) quiet++;
        border = quiet;
        return grid;
    }

    // ZXing's finder misses about one valid code in 40 at any one pixel scale (measured: the server's codes
    // match ZXing's own encoder bit for bit, and each missed one reads at another scale), so a reading tries a few
    // scales, as a phone's camera sees a code at many sizes, and then the image as a bare code.
    internal static string? Read(string svg)
    {
        var grid = Modules(svg, out _);
        foreach (var scale in new[] { 4, 3, 5, 2, 6 })
            if (Read(grid, scale, pure: false) is { } text) return text;
        return Read(grid, 4, pure: true);
    }

    private static string? Read(bool[,] grid, int scale, bool pure)
    {
        var size = grid.GetLength(0);
        var pixels = new byte[size * scale * size * scale];
        for (var y = 0; y < size * scale; y++)
            for (var x = 0; x < size * scale; x++)
                pixels[y * size * scale + x] = grid[y / scale, x / scale] ? (byte)0 : (byte)255;
        var source = new ZXing.RGBLuminanceSource(pixels, size * scale, size * scale, ZXing.RGBLuminanceSource.BitmapFormat.Gray8);
        var reader = new ZXing.BarcodeReaderGeneric
        {
            Options = new ZXing.Common.DecodingOptions { PossibleFormats = [ZXing.BarcodeFormat.QR_CODE], TryHarder = true, PureBarcode = pure, CharacterSet = "UTF-8" },
        };
        return reader.Decode(source)?.Text;
    }

    private static void Codes()
    {
        var random = new Random(1013);
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~:/?#[]@!$&'()*+,;=%";
        var versions = new HashSet<int>();
        foreach (var correction in Enum.GetValues<QrCode.Correction>())
            foreach (var length in new[] { 1, 14, 17, 31, 54, 100, 160, 230, 330, 520, 900 })
            {
                if (correction == QrCode.Correction.High && length > 1200) continue;
                var text = new string([.. Enumerable.Range(0, length).Select(_ => Alphabet[random.Next(Alphabet.Length)])]);
                var code = QrCode.Encode(text, correction);
                versions.Add(code.Version);
                var svg = code.ToSvg();
                Check(Read(svg) == text, $"{correction} {length} characters, version {code.Version}, did not read back");
            }
        Check(versions.Min() == 1 && versions.Max() >= 20 && versions.Any(version => version is >= 7 and <= 9), "the versions tried: " + string.Join(",", versions.Order()));
        // Words outside ASCII as UTF-8, a quiet zone of four modules, dark on light whatever the page's colours, and no
        // script.
        Check(Read(QrCode.Encode("Café, 東京 ✓").ToSvg()) == "Café, 東京 ✓", "UTF-8 did not read back");
        var link = JoinLink.Build("messages-server", "192.168.1.20:8787", new string('a', 64), "ABCDE-FGHJK", "owner+tag@example.com");
        var drawn = QrCode.Encode(link).ToSvg(label: "A <join> code");
        Modules(drawn, out var border);
        Check(border == 4 && drawn.Contains("fill=\"#fff\"", StringComparison.Ordinal) && drawn.Contains("fill=\"#000\"", StringComparison.Ordinal)
            && drawn.Contains("aria-label=\"A &lt;join&gt; code\"", StringComparison.Ordinal) && !drawn.Contains("<script", StringComparison.OrdinalIgnoreCase), drawn[..200]);
        Check(Read(drawn) == link && drawn.Length < 40_000, $"the join link's code ({drawn.Length} bytes)");
        Check(Throws(() => QrCode.Encode(new string('x', 3000))), "a text too long for any version was encoded");
        Console.WriteLine("PASS The server's QR codes read back with a phone's reader at every error correction and from version 1 to 20 and beyond, UTF-8 included, as SVG with its quiet zone and no script");
    }

    private static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (ArgumentException) { return true; }
    }

    // ---- The join link and the PC's line ----

    private static void Links()
    {
        var fingerprint = Convert.ToHexStringLower(Enumerable.Range(0, 32).Select(i => (byte)(i * 7)).ToArray());
        var link = JoinLink.Build("messages-server", "192.168.1.20:8787", fingerprint.ToUpperInvariant(), "ABCDE-FGHJK", "owner+tag@example.com");
        // The phone's JoinLink.kt reads exactly this: the website's join page, then every value in the fragment,
        // percent-encoded.
        Check(link == $"https://wrenchware.github.io/message-link/join#v=1&n=messages-server&a=192.168.1.20%3A8787&f={fingerprint}&c=ABCDE-FGHJK&u=owner%2Btag%40example.com", link);
        Check(JoinLink.Parse(link) is { TailnetName: "messages-server", Address: "192.168.1.20:8787", Code: "ABCDE-FGHJK", TailscaleUser: "owner+tag@example.com" } parsed
            && parsed.Fingerprint == fingerprint, "the link did not read back");
        Check(JoinLink.Build(null, "server.lan", fingerprint, "ABCDE-FGHJK", null) == $"https://wrenchware.github.io/message-link/join#v=1&a=server.lan&f={fingerprint}&c=ABCDE-FGHJK", "empty values were written");
        var custom = JoinLink.Build("server", "server.lan:9443", fingerprint, "ABCDE-FGHJK", null, 9876);
        Check(custom.Contains("#v=2&", StringComparison.Ordinal) && JoinLink.Parse(custom) is { TailnetPort: 9876, TailnetAddress: "server:9876", Address: "server.lan:9443" }, "the two ports must stay independent");
        var tailnetOnly = JoinLink.Build("server", null, fingerprint, "ABCDE-FGHJK", null, 9876);
        Check(ServerSetup.Pasted(tailnetOnly)?.Address == "server:9876", "the PC lost the tailnet port");
        foreach (var port in new[] { "", "0", "65536", "-1", "abc" })
            Check(JoinLink.Parse(tailnetOnly.Replace("p=9876", "p=" + port, StringComparison.Ordinal)) is null, "an invalid tailnet port was accepted");
        // The line, in any order and with the code and fingerprint as typed.
        var line = JoinLink.Line("192.168.1.20:8787", fingerprint, "ABCDE-FGHJK");
        Check(line == $"192.168.1.20:8787 {fingerprint} ABCDE-FGHJK", line);
        var colons = string.Join(":", Enumerable.Range(0, 32).Select(i => fingerprint.Substring(i * 2, 2)));
        foreach (var pasted in new[] { line, "  " + line + "\r\n", $"abcde-fghjk {colons} wss://192.168.1.20:8787", $"{fingerprint}\t192.168.1.20:8787\tabcdefghjk" })
            Check(ServerSetup.Pasted(pasted) is { Address: "192.168.1.20:8787", Code: "ABCDE-FGHJK" } filled && filled.Fingerprint == fingerprint, "not read: " + pasted);
        // A link with only the tailnet name gives that as the address; a plain address, a code of the wrong alphabet,
        // another site's link, a later version, or a line with two addresses is no pasted line, and the address field
        // keeps what was typed.
        Check(ServerSetup.Pasted(JoinLink.Build("messages-server", null, fingerprint, "ABCDE-FGHJK", null)) is { Address: "messages-server" }, "a link with the tailnet name alone");
        foreach (var other in new[] { "192.168.1.20:8787", "server.lan", $"192.168.1.20:8787 {fingerprint} ABCDE-FGHJ0", $"192.168.1.20 other.lan {fingerprint} ABCDE-FGHJK",
            $"https://example.com/join#v=1&a=x&f={fingerprint}&c=ABCDE-FGHJK", link.Replace("v=1", "v=2", StringComparison.Ordinal), link.Replace("&c=ABCDE-FGHJK", "", StringComparison.Ordinal),
            $"https://wrenchware.github.io/message-link/join#v=1&f={fingerprint}&c=ABCDE-FGHJK", "", "   " })
            Check(ServerSetup.Pasted(other) is null, "taken as a pasted line: " + other);
        Console.WriteLine("PASS The join link has the phone's form (the website's join page, every value percent-encoded in the fragment); the PC takes the pasted link or line, in any order, and nothing else");
    }

    // ---- A server with its page on its first run ----

    private sealed class Admin(int accounts = 0) : IServerAdmin
    {
        public Task<ServerStatus> StatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ServerStatus("9.9.9", ProtocolVersion.Current, ProtocolVersion.Supported, DateTimeOffset.UnixEpoch, ChromeSandboxWords.Active, "ghcr:google", "0123456789ab"));
        public Task<IReadOnlyList<ServerAccount>> AccountsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ServerAccount>>([.. Enumerable.Range(0, accounts).Select(_ => new ServerAccount(ServerAccountProviders.Messenger, ServerAccountStates.Connected, true))]);
        public Task<AccountRemoved> RemoveAccountAsync(string provider, string? key, CancellationToken cancellationToken = default) => throw new InvalidOperationException("not_in_test");
    }

    private sealed class Site : IAsyncDisposable
    {
        public required string Root { get; init; }
        public string Keys => Path.Combine(Root, "keys");
        public Lines Lines { get; } = new();
        public Lines Shown { get; } = new();
        public required ManualClock Clock { get; init; }
        public NetworkServer Host { get; private set; } = null!;
        private readonly List<HttpClient> browsers = [];
        public string Origin => $"https://127.0.0.1:{Host.Port}";

        public static async Task<Site> StartAsync(string root, ManualClock clock, string? password = null, TailnetBoard? tailnet = null, HttpMessageHandler? tailscale = null, int accounts = 0, bool withBackups = false, bool desktop = false, bool push = false)
        {
            var site = new Site { Root = root, Clock = clock };
            Directory.CreateDirectory(root);
            site.Host = await NetworkServer.StartAsync(new ProtocolServices() with { Admin = new Admin(accounts) }, new OperationJournal(), "9.9.9",
                new NetworkServerOptions(Path.Combine(root, "data"), new XorProtector(), site.Lines.Add)
                {
                    BindAddress = "127.0.0.1", Port = 0, KeysFolder = site.Keys, PagePassword = password, PasswordGrace = TimeSpan.Zero, Time = clock, MaxPendingPerAddress = 4, Tailnet = tailnet, FirstRun = true,
                    ShowCode = site.Shown.Add, TailscaleHandler = tailscale,
                    DesktopTrust = desktop, PushFolder = push ? Path.Combine(root, "push") : null,
                    Backups = withBackups ? new ServerPageBackups(new ServerBackupService(new ServerBackupPaths(Path.Combine(root, "data"), site.Keys),
                        new XorProtector(), null, null, "9.9.9", site.Lines.Add), _ => Task.FromResult(accounts),
                        _ => throw new InvalidOperationException("not_in_test"), _ => false) : null,
                    // 127.0.0.2 stands for an address outside the home network.
                    HomeCheck = address => address is not null && !address.Equals(IPAddress.Parse("127.0.0.2")) && ServerPage.FromHome(address, []),
                });
            return site;
        }

        public HttpClient Browser(string local = "127.0.0.1")
        {
            var pin = Host.Fingerprint;
            var browser = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false,
                SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && NetworkEndpoint.Fingerprint(certificate) == pin },
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                    socket.Bind(new IPEndPoint(IPAddress.Parse(local), 0));
                    await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                },
            }) { BaseAddress = new Uri($"https://127.0.0.1:{Host.Port}") };
            browsers.Add(browser);
            return browser;
        }

        public async Task<(HttpResponseMessage Response, string Body)> GetAsync(string path, string? cookie = null, string local = "127.0.0.1")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            var response = await Browser(local).SendAsync(request);
            return (response, await response.Content.ReadAsStringAsync());
        }

        public async Task<(HttpResponseMessage Response, string Body)> PostAsync(string path, IDictionary<string, string> fields, string? cookie = null, string local = "127.0.0.1")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(fields) };
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            request.Headers.Add("Origin", Origin);
            var response = await Browser(local).SendAsync(request);
            return (response, await response.Content.ReadAsStringAsync());
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var browser in browsers) browser.Dispose();
            await Host.DisposeAsync();
        }
    }

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "messages-firstrun-" + Guid.NewGuid().ToString("N")[..12]);

    private static void Remove(string root)
    {
        try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string? CookieOf(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) && values.FirstOrDefault(value => value.StartsWith(name + "=", StringComparison.Ordinal) && !value.StartsWith(name + "=;", StringComparison.Ordinal)) is { } set
            ? set[..set.IndexOf(';')] : null;

    private static string TokenOf(string html) => Regex.Match(html, "name=\"form\" value=\"([^\"]+)\"").Groups[1].Value;

    private static string Code(Lines shown) =>
        Regex.Match(shown.All.Last(line => line.StartsWith("server setup code=", StringComparison.Ordinal)), "code=(\\S+)").Groups[1].Value;

    private static void Dump(string name, string html)
    {
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is not { Length: > 0 } dump) return;
        Directory.CreateDirectory(dump);
        File.WriteAllText(Path.Combine(dump, name), html);
    }

    // Through the setup code and the password, as the server's owner does on the first visit: the page then has its
    // password, kept as a hash. Returns the sign-in cookie.
    private static async Task<string> SetUpAsync(Site site)
    {
        site.Clock.Now += PairingCodes.LongestWait;
        var (taken, page) = await site.PostAsync("/setup", new Dictionary<string, string> { ["code"] = Code(site.Shown) });
        var held = CookieOf(taken, ServerPage.SetupCookie) ?? throw new Exception("No setup cookie: " + taken.StatusCode);
        var (set, _) = await site.PostAsync("/setup/password", new Dictionary<string, string> { ["form"] = TokenOf(page), ["password"] = Password, ["again"] = Password }, held);
        return CookieOf(set, ServerPage.CookieName) ?? throw new Exception("Not signed in: " + set.StatusCode);
    }

    private static async Task SetupAsync()
    {
        var root = NewRoot();
        var clock = new ManualClock(new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero));
        try
        {
            string session;
            await using (var site = await Site.StartAsync(root, clock))
            {
                // The code goes to the container's output only, with words an install script finds; the log says one
                // was made, never which.
                Check(site.Lines.All.Contains("server page setup") && site.Lines.All.Contains($"server setup_code issued expires_s={(int)PairingCodes.SetupLifetime.TotalSeconds}"), string.Join(" | ", site.Lines.All));
                Check(site.Shown.Count("^server setup code=[2-9A-HJKMNP-Z]{5}-[2-9A-HJKMNP-Z]{5} expires_s=86400$") == 1 && site.Shown.Count("setup code") == 1, string.Join(" | ", site.Shown.All));
                var code = Code(site.Shown);
                Check(!site.Lines.All.Any(line => line.Contains(code, StringComparison.Ordinal) || line.Contains("setup code", StringComparison.OrdinalIgnoreCase)), "the code, or its words, reached the log");
                // Every page asks for the setup first; no form does anything else.
                foreach (var path in new[] { "/", "/login", "/welcome", "/phone", "/pair" })
                {
                    var (redirect, _) = await site.GetAsync(path);
                    Check(redirect.StatusCode == HttpStatusCode.SeeOther && redirect.Headers.Location?.OriginalString == "/setup", path + " " + redirect.StatusCode);
                }
                Check((await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password })).Response.StatusCode == HttpStatusCode.Forbidden, "a sign-in before the setup");
                var (first, firstBody) = await site.GetAsync("/setup");
                Check(first.StatusCode == HttpStatusCode.OK && firstBody.Contains("name=\"code\"", StringComparison.Ordinal) && !firstBody.Contains("<script", StringComparison.OrdinalIgnoreCase), firstBody);
                Dump("setup-code.html", firstBody);

                // A wrong code says so; a try straight after is not looked at, even the right one; after the wait the
                // right one is taken.
                var (wrong, wrongBody) = await site.PostAsync("/setup", new Dictionary<string, string> { ["code"] = "ABCDE-FGHJK" });
                Check(wrong.StatusCode == HttpStatusCode.Unauthorized && wrongBody.Contains("isn&#39;t the setup code", StringComparison.Ordinal) && CookieOf(wrong, ServerPage.SetupCookie) is null, wrong.StatusCode.ToString());
                var (paced, _) = await site.PostAsync("/setup", new Dictionary<string, string> { ["code"] = code });
                Check(paced.StatusCode == HttpStatusCode.TooManyRequests && CookieOf(paced, ServerPage.SetupCookie) is null, "a try during the wait was looked at: " + paced.StatusCode);
                clock.Now += PairingCodes.LongestWait;
                var (taken, passwordPage) = await site.PostAsync("/setup", new Dictionary<string, string> { ["code"] = code.ToLowerInvariant().Replace("-", "", StringComparison.Ordinal) });
                var held = CookieOf(taken, ServerPage.SetupCookie);
                Check(taken.StatusCode == HttpStatusCode.OK && held is not null && passwordPage.Contains("name=\"again\"", StringComparison.Ordinal), taken.StatusCode.ToString());
                // Who the password is for, said where it is chosen, under its field.
                Check(Regex.IsMatch(passwordPage, "<input id=\"password\"[^>]*aria-describedby=\"password-for\"[^>]*><p class=\"hint under\" id=\"password-for\">The password for this page manages the server\\. Phones and PCs you add can read and send messages but can&#39;t change the server&#39;s settings\\.</p><label for=\"again\">"), passwordPage);
                Check(taken.Headers.GetValues("Set-Cookie").Any(value => value.Contains("httponly", StringComparison.OrdinalIgnoreCase) && value.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase)
                    && value.Contains("path=/setup", StringComparison.OrdinalIgnoreCase)), "the setup cookie's flags");
                Dump("setup-password.html", passwordPage);
                var token = TokenOf(passwordPage);

                // The code works once: another browser with it is told it is no good any more, and a new one is printed
                // for whoever still needs it.
                clock.Now += PairingCodes.LongestWait;
                var (again, againBody) = await site.PostAsync("/setup", new Dictionary<string, string> { ["code"] = code }, local: "127.0.0.3");
                Check(again.StatusCode == HttpStatusCode.Unauthorized && againBody.Contains("isn&#39;t good any more", StringComparison.Ordinal) && site.Shown.Count("^server setup code=") == 2 && Code(site.Shown) != code,
                    again.StatusCode + " " + site.Shown.All.Count);

                // The password only from the browser that gave the code, on this screen's form, and only one that holds
                // up.
                Dictionary<string, string> Choose(string password, string? repeat = null, string? form = null) => new() { ["form"] = form ?? token, ["password"] = password, ["again"] = repeat ?? password };
                Check((await site.PostAsync("/setup/password", Choose(Password))).Response.StatusCode == HttpStatusCode.Forbidden, "a password without the setup cookie");
                Check((await site.PostAsync("/setup/password", Choose(Password, form: "made-up"), held)).Response.StatusCode == HttpStatusCode.Forbidden, "a password without the screen's form");
                var (shortOne, shortBody) = await site.PostAsync("/setup/password", Choose("too short"), held);
                Check(shortOne.StatusCode == HttpStatusCode.BadRequest && shortBody.Contains("at least 12", StringComparison.Ordinal), "a short password");
                Check((await site.PostAsync("/setup/password", Choose(Password, "another password here"), held)).Response.StatusCode == HttpStatusCode.BadRequest, "two that differ");
                Check(site.Host.HasPage && !File.Exists(Path.Combine(site.Keys, StoredPassword.FileName)), "a password kept before one held up");
                var (set, _) = await site.PostAsync("/setup/password", Choose(Password), held);
                session = CookieOf(set, ServerPage.CookieName)!;
                Check(set.StatusCode == HttpStatusCode.SeeOther && set.Headers.Location?.OriginalString == "/welcome" && session is not null, set.StatusCode.ToString());
                var kept = File.ReadAllText(Path.Combine(site.Keys, StoredPassword.FileName));
                Check(kept.StartsWith($"pbkdf2-sha256 {StoredPassword.Rounds} ", StringComparison.Ordinal) && !kept.Contains(Password, StringComparison.Ordinal), kept);
                Check(site.Lines.All.Contains("server page password set via=setup") && !site.Lines.All.Concat(site.Shown.All).Any(line => line.Contains(Password, StringComparison.Ordinal)),
                    "the password reached a log");
                var (welcome, welcomeBody) = await site.GetAsync("/welcome", session);
                Check(welcome.StatusCode == HttpStatusCode.OK && welcomeBody.Contains("Step 1 of ", StringComparison.Ordinal), welcome.StatusCode.ToString());
                // No backups on this server, so no restore beside Next.
                Check(!welcomeBody.Contains("/restore", StringComparison.Ordinal) && welcomeBody.Contains("<nav class=\"steps\"><a class=\"button\" href=\"/welcome?step=", StringComparison.Ordinal), "restore offered with no backups");

                // Refused once the page has its password: the setup screens send home, and no code is taken or printed.
                var printed = site.Shown.Count("^server setup code=");
                var (late, _) = await site.PostAsync("/setup", new Dictionary<string, string> { ["code"] = Code(site.Shown) });
                Check(late.StatusCode == HttpStatusCode.SeeOther && late.Headers.Location?.OriginalString == "/" && (await site.GetAsync("/setup")).Response.StatusCode == HttpStatusCode.SeeOther
                    && site.Shown.Count("^server setup code=") == printed, "the setup screen after a password was set");
                // The chosen password signs in, as any other would.
                clock.Now += PairingCodes.LongestWait;
                var (signIn, _) = await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password });
                Check(signIn.StatusCode == HttpStatusCode.SeeOther && CookieOf(signIn, ServerPage.CookieName) is not null, signIn.StatusCode.ToString());
            }

            // Started again: the kept password, no setup code, and the sign-in made before still good.
            await using (var site = await Site.StartAsync(root, clock))
            {
                Check(site.Lines.All.Contains("server page on password=stored") && site.Shown.Count("^server setup code=") == 0, string.Join(" | ", site.Lines.All));
                Check((await site.GetAsync("/", session)).Response.StatusCode == HttpStatusCode.OK, "the sign-in did not outlive a restart");
            }
            // MESSAGES_ADMIN_PASSWORD wins over the kept one, and every sign-in made with the kept one ends.
            await using (var site = await Site.StartAsync(root, clock, password: "the installer's password"))
            {
                Check(site.Lines.All.Contains("server page on"));
                Check((await site.GetAsync("/", session)).Response.StatusCode == HttpStatusCode.SeeOther, "a sign-in made with the kept password still worked");
                clock.Now += PairingCodes.LongestWait;
                Check((await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password })).Response.StatusCode == HttpStatusCode.Unauthorized, "the kept password won");
                clock.Now += PairingCodes.LongestWait;
                Check((await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = "the installer's password" })).Response.StatusCode == HttpStatusCode.SeeOther);
            }
            // A kept password that cannot be read leaves the page off rather than open to a new setup.
            File.WriteAllText(Path.Combine(root, "keys", StoredPassword.FileName), "not a hash");
            await using (var site = await Site.StartAsync(root, clock))
            {
                Check(site.Lines.All.Contains("server page off reason=stored_password type=InvalidDataException") && site.Shown.Count("^server setup code=") == 0
                    && (await site.GetAsync("/setup")).Response.StatusCode == HttpStatusCode.NotFound, string.Join(" | ", site.Lines.All));
            }
        }
        finally { Remove(root); }
        Console.WriteLine("PASS The server's first run: a setup code to the container's output only (never the log), every page asking for it, wrong codes paced, the code taken once, the password chosen only in the browser that gave it, kept as a PBKDF2 hash; refused once a password exists; kept across a restart; MESSAGES_ADMIN_PASSWORD still wins; a damaged hash leaves the page off");
    }

    // Away from home the setup screen is not there at all, and a password Unraid would change keeps the page off rather
    // than opening the setup.
    private static async Task RefusedAsync()
    {
        var root = NewRoot();
        try
        {
            await using (var site = await Site.StartAsync(root, new ManualClock(new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero))))
            {
                Check((await site.GetAsync("/setup", local: "127.0.0.2")).Response.StatusCode == HttpStatusCode.NotFound
                    && (await site.PostAsync("/setup", new Dictionary<string, string> { ["code"] = Code(site.Shown) }, local: "127.0.0.2")).Response.StatusCode == HttpStatusCode.NotFound,
                    "the setup screen answered off the home network");
                Check(site.Lines.Count("^server setup_code closed") == 0 && site.Shown.Count("^server setup code=") == 1, "a code was taken from off the home network");
            }
            await using (var site = await Site.StartAsync(root, new ManualClock(new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero)), password: "correct  horse battery"))
                Check(site.Lines.All.Contains("server page off reason=changed_by_unraid") && site.Shown.Count("^server setup code=") == 0 && (await site.GetAsync("/setup")).Response.StatusCode == HttpStatusCode.NotFound,
                    string.Join(" | ", site.Lines.All));
        }
        finally { Remove(root); }
        Console.WriteLine("PASS The setup screen is never served off the home network or the tailnet, and a password in the environment that Unraid would change keeps the page off rather than opening the setup");
    }

    // Skipping in the walkthrough: walked by each screen's own forward button with every step skipped, it shows only
    // the screens that can be done. "I don't use a phone" is kept and passes the phone's steps, in the walk, Back, the
    // numbering and the checklist; a PC's server shows no phone, notifications or PC until Tailscale is signed in, and
    // shows them again once it is.
    private static async Task SkippedStepsAsync()
    {
        static async Task<List<(string Step, string Count, string? Back)>> WalkAsync(Site site, string session)
        {
            var walked = new List<(string, string, string?)>();
            var path = "/welcome";
            while (path.StartsWith("/welcome", StringComparison.Ordinal) && walked.Count < 12)
            {
                var (_, body) = await site.GetAsync(path, session);
                var nav = Regex.Match(body, "<nav class=\"steps\">(.*?)</nav>", RegexOptions.Singleline).Groups[1].Value;
                var back = Regex.Match(nav, "<a href=\"/welcome\\?step=(\\w+)\">Back</a>");
                var named = Regex.Match(path, "step=(\\w+)");
                walked.Add((named.Success ? named.Groups[1].Value : "start", Regex.Match(body, "Step \\d+ of \\d+").Value, back.Success ? back.Groups[1].Value : null));
                if (nav.Contains("action=\"/welcome/no-phone\"", StringComparison.Ordinal))
                {
                    var (said, _) = await site.PostAsync("/welcome/no-phone", new Dictionary<string, string> { ["form"] = TokenOf(nav) }, session);
                    Check(said.StatusCode == HttpStatusCode.SeeOther, "I don't use a phone: " + said.StatusCode);
                    path = said.Headers.Location!.OriginalString;
                }
                else path = WebUtility.HtmlDecode(Regex.Matches(nav, "<a[^>]*href=\"([^\"]+)\"").Last().Groups[1].Value);
            }
            return walked;
        }
        static string Steps(IEnumerable<(string Step, string Count, string? Back)> walked) => string.Join(",", walked.Select(screen => screen.Step));
        static async Task<string> ChecklistAsync(Site site, string session) =>
            Regex.Match((await site.GetAsync("/", session)).Body, "<section class=\"sec checklist\" id=\"checklist\">.*?</section>", RegexOptions.Singleline).Value;

        foreach (var desktop in new[] { false, true })
        {
            var root = NewRoot();
            var board = new TailnetBoard(true);
            board.Set(new TailnetView("NeedsLogin", Login: "https://login.tailscale.com/a/0123abcd"));
            try
            {
                await using var site = await Site.StartAsync(root, new ManualClock(new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero)), tailnet: board, withBackups: true, desktop: desktop, push: true);
                var session = await SetUpAsync(site);
                var walked = await WalkAsync(site, session);
                var checklist = await ChecklistAsync(site, session);
                if (desktop)
                {
                    // Nothing joins a PC's server before Tailscale, so the walk is the four screens that can be done.
                    Check(Steps(walked) == "start,accounts,tailscale,backups" && walked[^1] is { Count: "Step 4 of 4", Back: "tailscale" }, string.Join(" | ", walked));
                    Check(!checklist.Contains("step=phone", StringComparison.Ordinal) && !checklist.Contains("step=pc", StringComparison.Ordinal)
                        && !checklist.Contains("step=notifications", StringComparison.Ordinal) && checklist.Contains("of 4", StringComparison.Ordinal), checklist);
                    board.Set(new TailnetView("Running", Name: "messages-server", Address: "100.64.0.10", Owner: "owner@example.com", Expiry: "off", Lock: "off", Rules: "yours", Users: 1));
                    var signedIn = await WalkAsync(site, session);
                    Check(Steps(signedIn) == "start,accounts,tailscale,notifications,pc,backups", "signed in to Tailscale: " + Steps(signedIn));
                    continue;
                }
                // "I don't use a phone" on notifications: on to Add a PC, numbered among what is left, its Back passing
                // both phone steps, and kept.
                Check(Steps(walked) == "start,accounts,tailscale,notifications,pc,backups", Steps(walked));
                Check(walked[3].Count == "Step 4 of 7" && walked[4] is { Count: "Step 4 of 5", Back: "tailscale" } && walked[5] is { Count: "Step 5 of 5", Back: "pc" }, string.Join(" | ", walked));
                Check(File.Exists(Path.Combine(site.Keys, ServerPage.NoPhoneFile)) && Steps(await WalkAsync(site, session)) == "start,accounts,tailscale,pc,backups", "the choice was not kept");
                Check(!checklist.Contains("step=phone", StringComparison.Ordinal) && !checklist.Contains("step=notifications", StringComparison.Ordinal)
                    && checklist.Contains("step=pc", StringComparison.Ordinal) && checklist.Contains("of 5", StringComparison.Ordinal), checklist);
                // A passed screen opened by its address still shows, unnumbered, and leads on.
                var (_, phone) = await site.GetAsync("/welcome?step=phone", session);
                Check(!phone.Contains("Step ", StringComparison.Ordinal) && phone.Contains("href=\"/welcome?step=pc\">Skip for now</a>", StringComparison.Ordinal), phone);
            }
            finally { Remove(root); }
        }
        Console.WriteLine("PASS The walkthrough shows only the screens that can be done: I don't use a phone is kept and passes the phone's steps in the walk, Back, the numbering and the checklist, and a PC's server passes a phone, notifications and a PC until Tailscale is signed in");
    }

    // ---- The walkthrough and the checklist ----

    private static async Task WalkthroughAsync()
    {
        var root = NewRoot();
        var clock = new ManualClock(new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero));
        var board = new TailnetBoard(true);
        board.Set(new TailnetView("NeedsLogin", Login: "https://login.tailscale.com/a/0123abcd"));
        try
        {
            await using var site = await Site.StartAsync(root, clock, tailnet: board, withBackups: true);
            var session = await SetUpAsync(site);
            var (_, start) = await site.GetAsync("/welcome", session);
            Check(start.Contains("Set up your server", StringComparison.Ordinal) && !start.Contains("manages the server", StringComparison.Ordinal)
                && start.Contains("href=\"/welcome?step=accounts\"", StringComparison.Ordinal) && !start.Contains("http-equiv=\"refresh\"", StringComparison.Ordinal), "the first step offers accounts next, and leaves who manages the server to the password's screen");
            // A picture of how the parts fit, the services' own marks in their order; then Tailscale and Firebase as
            // the person's own, each optional.
            var picture = Regex.Match(start, "<figure class=\"fit\" role=\"img\" aria-label=\"Google Messages, Messenger, Google Voice, Instagram and Hermes connect to this server\\. Your phone and PCs connect to it at home or through Tailscale\\.\">.*?</figure>", RegexOptions.Singleline).Value;
            Check(string.Join(",", Regex.Matches(picture, "class=\"ic (\\w+)\"").Select(match => match.Groups[1].Value)) == "gm,me,gv,ig,hm"
                && picture.Contains(">This server<", StringComparison.Ordinal) && picture.Contains(">Your phone and PCs<", StringComparison.Ordinal) && picture.Contains(">home or Tailscale<", StringComparison.Ordinal), picture);
            Check(start.Contains("<h2>Before you start</h2>", StringComparison.Ordinal) && start.Contains("Two free services, set up as your own", StringComparison.Ordinal)
                && start.Contains("Tailscale<small>Reach this server away from home.</small></div><span class=\"v\">Optional</span>", StringComparison.Ordinal)
                && start.Contains("Firebase<small>Notifications on your phone.</small></div><span class=\"v\">Optional</span>", StringComparison.Ordinal)
                && start.Contains("nothing passes through us", StringComparison.Ordinal) && !start.Contains("Using just this Windows PC", StringComparison.Ordinal), "the introduction must say why Tailscale and Firebase are the person's own, without calling a Linux server this PC");
            // Restore sits beside Next, only where the server has backups.
            Check(start.Contains("<nav class=\"steps\"><a href=\"/restore\">Restore from a backup instead</a><a class=\"button\" href=\"/welcome?step=accounts\">Next</a></nav>", StringComparison.Ordinal)
                && (await site.GetAsync("/restore", session)).Response.StatusCode == HttpStatusCode.OK, "restore must be reachable before any account, even before a destination is chosen");
            // Tailscale: the sign-in as a button and a QR code of the same link, and the screen looks again by itself
            // until it is done.
            var (tailscale, tailscaleBody) = await site.GetAsync("/welcome?step=tailscale", session);
            Check(tailscale.StatusCode == HttpStatusCode.OK && tailscaleBody.Contains(">Sign in to Tailscale</a>", StringComparison.Ordinal)
                && tailscaleBody.Contains("content=\"5;url=/welcome?step=tailscale\"", StringComparison.Ordinal), tailscaleBody);
            var qr = Regex.Match(tailscaleBody, "<div class=\"qr[^\"]*\"><svg.*?</svg>", RegexOptions.Singleline).Value;
            Check(Read(qr) == "https://login.tailscale.com/a/0123abcd", "the sign-in link's code");
            Dump("welcome-tailscale.html", tailscaleBody);
            // Every screen says where it is, and can be skipped; the last finishes on the server's page.
            // This server sends no notifications, so their screen isn't one of them.
            var steps = SetupProgress.Steps.Where(step => step != "notifications").ToArray();
            for (var i = 0; i < steps.Length; i++)
            {
                var (step, body) = await site.GetAsync("/welcome?step=" + steps[i], session);
                Check(step.StatusCode == HttpStatusCode.OK && body.Contains($"Step {i + 1} of {steps.Length}", StringComparison.Ordinal)
                    && body.Contains(i == 0 ? ">Next</a>" : i + 1 < steps.Length ? ">Skip for now</a>" : ">Finish</a>", StringComparison.Ordinal), steps[i]);
                Dump($"welcome-{steps[i]}.html", body);
            }
            // The front page keeps what is left, each line reopening its screen; signing Tailscale in ticks its line by
            // itself.
            var (_, home) = await site.GetAsync("/", session);
            Check(home.Contains("<h2>Finish setting up</h2>", StringComparison.Ordinal) && home.Contains("href=\"/welcome?step=phone\"", StringComparison.Ordinal)
                && home.Contains("href=\"/welcome?step=tailscale\"", StringComparison.Ordinal) && home.Contains("href=\"/welcome?step=accounts\"", StringComparison.Ordinal), "the checklist");
            // Its buttons are the page's own (not the small ones), backups direct the server's owner to choose a
            // destination on the page, and notifications are not listed on a server that cannot send them.
            var checklist = Regex.Match(home, "<section class=\"sec checklist\" id=\"checklist\">.*?</section>", RegexOptions.Singleline).Value;
            Check(checklist.Contains("href=\"/welcome?step=phone\"", StringComparison.Ordinal) && !checklist.Contains("button small", StringComparison.Ordinal)
                && checklist.Contains("Back up the server", StringComparison.Ordinal) && checklist.Contains("Choose a folder or network share on the Backups page", StringComparison.Ordinal)
                && !checklist.Contains("MESSAGES_BACKUPS", StringComparison.Ordinal)
                && checklist.Contains("href=\"/welcome?step=backups\"", StringComparison.Ordinal) && !checklist.Contains("notifications", StringComparison.Ordinal), checklist);
            Dump("home-checklist.html", home);
            board.Set(new TailnetView("Running", Name: "messages-server", Address: "100.64.0.10", Owner: "owner@example.com", Expiry: "off", Lock: "off", Rules: "yours", Users: 1));
            (_, home) = await site.GetAsync("/", session);
            Check(!home.Contains("href=\"/welcome?step=tailscale\"", StringComparison.Ordinal) && home.Contains("href=\"/welcome?step=phone\"", StringComparison.Ordinal), "the Tailscale line did not tick");
            var (_, done) = await site.GetAsync("/welcome?step=tailscale", session);
            Check(done.Contains(">Next</a>", StringComparison.Ordinal) && !done.Contains("http-equiv=\"refresh\"", StringComparison.Ordinal), "a done screen still waited");
            // Hidden for good once the server's owner says so.
            var (hide, _) = await site.PostAsync("/checklist/hide", new Dictionary<string, string> { ["form"] = TokenOf(home) }, session);
            (_, home) = await site.GetAsync("/", session);
            Check(hide.StatusCode == HttpStatusCode.SeeOther && !home.Contains("Finish setting up", StringComparison.Ordinal) && File.Exists(Path.Combine(site.Keys, ServerPage.ChecklistFile)), "the checklist stayed");
        }
        finally { Remove(root); }
        Console.WriteLine("PASS The walkthrough after the first password: Tailscale's sign-in as a button and a QR code that reads back, looking again until signed in, then each screen numbered and skippable; the front page's checklist reopens each step, ticks by itself and hides for good");
    }

    // ---- A phone's code, and a PC's line ----

    private static async Task DesktopCodesAsync()
    {
        var root = NewRoot();
        var board = new TailnetBoard(true, port: 9876);
        try
        {
            await using var site = await Site.StartAsync(root, new ManualClock(new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero)), tailnet: board, desktop: true);
            var session = await SetUpAsync(site);
            var first = (await site.GetAsync("/welcome", session)).Body;
            Check(first.Contains("Only at home on a PC? Skip both.", StringComparison.Ordinal) && first.Contains("Reach this server away from home.", StringComparison.Ordinal),
                "the first step must say Tailscale reaches the server away from home, and that Tailscale and Firebase can be skipped on a PC at home");
            // This PC's server takes other devices through Tailscale alone, at home too, so its picture says only that.
            var desktopPicture = Regex.Match(first, "<figure class=\"fit\".*?</figure>", RegexOptions.Singleline).Value;
            Check(desktopPicture.Contains("<div class=\"link\"><span>Tailscale</span></div>", StringComparison.Ordinal) && !desktopPicture.Contains("home or Tailscale", StringComparison.Ordinal)
                && desktopPicture.Contains("connect to it through Tailscale.\"", StringComparison.Ordinal), desktopPicture);
            var token = TokenOf((await site.GetAsync("/", session)).Body);
            var codes = site.Shown.Count("^server pairing code=");
            foreach (var path in new[] { "/phone", "/pair" })
            {
                var (_, page) = await site.PostAsync(path, new Dictionary<string, string> { ["form"] = token }, session);
                Check(page.Contains("Set up Tailscale before adding", StringComparison.Ordinal) && page.Contains("signs in to Tailscale itself", StringComparison.Ordinal) && site.Shown.Count("^server pairing code=") == codes,
                    "a local-only server issued an unreachable code");
            }
            board.Set(new TailnetView("Running", Name: "messagelink-server", DnsName: "messagelink-server.example.ts.net.", Owner: "owner@example.com"));
            var (_, phone) = await site.PostAsync("/phone", new Dictionary<string, string> { ["form"] = token }, session);
            var link = Read(Regex.Match(phone, "<div class=\"qr[^\"]*\"><svg.*?</svg>", RegexOptions.Singleline).Value);
            Check(JoinLink.Parse(link) is { Address: null, TailnetName: "messagelink-server", TailnetPort: 9876 }, "a phone must never be offered the Windows server's loopback address");
            var (_, pc) = await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token }, session);
            var line = WebUtility.HtmlDecode(Regex.Match(pc, "<div class=\"copybox line\"><span class=\"copy\">(.*?)</span>").Groups[1].Value);
            Check(ServerSetup.Pasted(line)?.Address == "messagelink-server.example.ts.net:9876", "the other PC needs the reachable name and port");
            // The other PC reaches that name through Message Link's own Tailscale: no Tailscale app to install there.
            Check(pc.Contains("Message Link on the other PC signs in to Tailscale itself", StringComparison.Ordinal) && !pc.Contains("Install Tailscale", StringComparison.Ordinal), "the Add a PC note");
            // Read on the PC that is the server, "the PC" would mean this one: every line names the other PC.
            var said = WebUtility.HtmlDecode(pc);
            Check(said.Contains("Message Link on another Windows PC asks this server to join, and you approve it here.", StringComparison.Ordinal)
                && said.Contains("Install Message Link on the other PC<", StringComparison.Ordinal) && said.Contains("Connect from the other PC<", StringComparison.Ordinal)
                && said.Contains("On the other PC, choose", StringComparison.Ordinal)
                && said.Contains("The other PC's request shows on this page with a code. Approve it if the code matches the one on the other PC, then type the finish code it gives you into the other PC.", StringComparison.Ordinal),
                "Add a PC names the other PC on a Windows server");
        }
        finally { Remove(root); }
        Console.WriteLine("PASS A Windows server waits for Tailscale before issuing a join code, and gives phones and PCs its reachable name and custom port, never loopback");
    }

    private static async Task PhoneAsync()
    {
        var root = NewRoot();
        var clock = new ManualClock(new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero));
        var board = new TailnetBoard(true, port: 9876);
        board.Set(new TailnetView("Running", Name: "messages-server", Address: "100.64.0.10", Owner: "owner@example.com", Expiry: "off", Lock: "off", Rules: "yours", Users: 1));
        try
        {
            await using var site = await Site.StartAsync(root, clock, tailnet: board);
            var session = await SetUpAsync(site);
            var (_, home) = await site.GetAsync("/", session);
            var token = TokenOf(home);
            // The password first: a sign-in alone makes no code.
            var (ask, askBody) = await site.GetAsync("/phone", session);
            Check(ask.StatusCode == HttpStatusCode.OK && askBody.Contains("type=\"password\"", StringComparison.Ordinal) && !askBody.Contains("class=\"qr", StringComparison.Ordinal));
            clock.Now += PairingCodes.LongestWait;
            var codes = site.Shown.Count("^server pairing code=");
            Check((await site.PostAsync("/phone", new Dictionary<string, string> { ["form"] = token, ["password"] = "not the password" }, session)).Response.StatusCode == HttpStatusCode.Unauthorized
                && site.Shown.Count("^server pairing code=") == codes, "a code made without the password");
            clock.Now += PairingCodes.LongestWait;
            var (shown, page) = await site.PostAsync("/phone", new Dictionary<string, string> { ["form"] = token, ["password"] = Password }, session);
            Check(shown.StatusCode == HttpStatusCode.OK && site.Host.Pairing.Open, shown.StatusCode.ToString());
            Dump("phone-code.html", page);
            // What the phone reads off the screen: the server's tailnet name and account, the address the browser used,
            // its fingerprint and the open code.
            var link = Read(Regex.Match(page, "<div class=\"qr[^\"]*\"><svg.*?</svg>", RegexOptions.Singleline).Value);
            Check(JoinLink.Parse(link) is { TailnetName: "messages-server", TailnetPort: 9876, TailscaleUser: "owner@example.com" } parsed && parsed.Address == $"127.0.0.1:{site.Host.Port}"
                && parsed.Fingerprint == site.Host.Fingerprint, link ?? "nothing read");
            Check(page.Contains("href=\"" + WebUtility.HtmlEncode(link) + "\"", StringComparison.Ordinal), "the link to open on the phone itself");
            // New code: no password again for a while, the old code no longer good.
            var first = JoinLink.Parse(link)!.Code;
            var grant = Regex.Match(page, "name=\"grant\" value=\"([^\"]+)\"").Groups[1].Value;
            var (renewed, renewedPage) = await site.PostAsync("/phone", new Dictionary<string, string> { ["form"] = token, ["grant"] = grant }, session);
            var second = JoinLink.Parse(Read(Regex.Match(renewedPage, "<div class=\"qr[^\"]*\"><svg.*?</svg>", RegexOptions.Singleline).Value))?.Code;
            Check(renewed.StatusCode == HttpStatusCode.OK && second is not null && second != first, "New code");
            Check(site.Host.Pairing.Take(first) is null, "the replaced code still worked");
            // The grant is the session's that typed the password: another browser signed in with it, or none, is asked
            // for the password.
            clock.Now += PairingCodes.LongestWait;
            var (other, _) = await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password });
            var otherSession = CookieOf(other, ServerPage.CookieName)!;
            var otherToken = TokenOf((await site.GetAsync("/", otherSession)).Body);
            var codesBefore = site.Shown.Count("^server pairing code=");
            var (borrowed, borrowedPage) = await site.PostAsync("/phone", new Dictionary<string, string> { ["form"] = otherToken, ["grant"] = grant }, otherSession);
            Check(borrowed.StatusCode == HttpStatusCode.Unauthorized && borrowedPage.Contains("Enter the server password.", StringComparison.Ordinal) && site.Shown.Count("^server pairing code=") == codesBefore,
                "another session's grant made a code");
            var (kept, keptPage) = await site.PostAsync("/phone", new Dictionary<string, string> { ["form"] = token, ["grant"] = grant }, session);
            second = JoinLink.Parse(Read(Regex.Match(keptPage, "<div class=\"qr[^\"]*\"><svg.*?</svg>", RegexOptions.Singleline).Value))?.Code;
            Check(kept.StatusCode == HttpStatusCode.OK && second is not null, "the session that typed the password lost its grant");
            clock.Now += PairingCodes.LongestWait;
            Check((await site.PostAsync("/phone", new Dictionary<string, string> { ["form"] = token, ["grant"] = grant + "x" }, session)).Response.StatusCode == HttpStatusCode.Unauthorized,
                "a made-up grant made a code");
            // The phone pairs with what it read: the pinned fingerprint, then the code, nothing typed.
            var pin = Convert.FromHexString(JoinLink.Parse(link)!.Fingerprint);
            var (deviceId, deviceToken) = await Within(NetworkEndpoint.ClaimAsync(new Uri($"wss://127.0.0.1:{site.Host.Port}{NetworkEndpoint.Target}"), pin, second!, "Pixel", "0.0.0-test"));
            Check(deviceId.Length > 0 && deviceToken.Length > 0 && site.Host.Devices.Count == 1, "the phone did not pair with the code it read");
            Check(!site.Lines.All.Any(line => line.Contains(second!, StringComparison.Ordinal) || line.Contains("owner@example.com", StringComparison.Ordinal)), "the code or the account reached the log");
            // The grant ends with setup's window, even for the session that typed the password.
            clock.Now += ServerPage.SetupWindow;
            var codesThen = site.Shown.Count("^server pairing code=");
            Check((await site.PostAsync("/phone", new Dictionary<string, string> { ["form"] = token, ["grant"] = grant }, session)).Response.StatusCode == HttpStatusCode.Unauthorized
                && site.Shown.Count("^server pairing code=") == codesThen, "an ended grant made a code");

            // A PC's line: the address, the fingerprint and a new code, which the PC's dialog takes pasted.
            clock.Now += PairingCodes.LongestWait;
            var (pc, pcPage) = await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = Password }, session);
            var line = WebUtility.HtmlDecode(Regex.Match(pcPage, "<div class=\"copybox line\"><span class=\"copy\">([^<]+)</span>").Groups[1].Value);
            Check(pc.StatusCode == HttpStatusCode.OK && ServerSetup.Pasted(line) is { } pasted && pasted.Address == $"127.0.0.1:{site.Host.Port}" && pasted.Fingerprint == site.Host.Fingerprint
                && site.Host.Pairing.Take(pasted.Code) is not null, line);
            Dump("pair-pc.html", pcPage);

            // The checklist tells a PC on Tailscale from a phone, though both name their nodes alike: with one device
            // paired, a Windows node the door lists ticks Add a PC and leaves Add a phone, and an Android one the other
            // way round. This server has no backups, so its list never asks for one it couldn't make.
            string Checklist(string page) => Regex.Match(page, "<section class=\"sec checklist\" id=\"checklist\">.*?</section>", RegexOptions.Singleline).Value;
            board.Set(board.Latest! with { Phones = [new TailnetPhone("messagelink-desk", "100.64.0.31", "off", "windows")] });
            var list = Checklist((await site.GetAsync("/", session)).Body);
            Check(list.Contains("Add a phone", StringComparison.Ordinal) && !list.Contains("Add a PC", StringComparison.Ordinal) && !list.Contains("Back up the server", StringComparison.Ordinal), "a Windows node counted as a phone: " + list);
            board.Set(board.Latest! with { Phones = [new TailnetPhone("messagelink-pixel", "100.64.0.20", "off", "android")] });
            list = Checklist((await site.GetAsync("/", session)).Body);
            Check(!list.Contains("Add a phone", StringComparison.Ordinal) && list.Contains("Add a PC", StringComparison.Ordinal), "an Android node not counted as a phone: " + list);
        }
        finally { Remove(root); }
        Console.WriteLine("PASS Add a phone: the password first, then a QR code a phone's reader turns into the join link (tailnet name and account, address, fingerprint, the open code), a phone pairs with what it read, New code needs no password again and retires the old one; Add a PC gives the line the PC pastes");
    }

    // ---- Tailscale's policy file and API ----

    private static void HuJsonEdits()
    {
        const string Grant = "{\"src\":[\"owner@example.com\"],\"dst\":[\"100.64.0.10\"],\"ip\":[\"tcp:8787\"]}";
        // Tailscale's default file: comments, trailing commas, no grants. The rule goes first, and the rest stays as
        // written, comments and all.
        const string Default = "// Example/default ACLs for unrestricted connections.\n{\n\t// \"grants\": [],\n\t\"acls\": [\n\t\t{\"action\": \"accept\", \"src\": [\"*\"], \"dst\": [\"*:*\"]}, // all\n\t],\n\t\"ssh\": [],\n}\n";
        var added = HuJson.AddGrant(Default, Grant)!;
        var policy = JsonNode.Parse(HuJson.Standard(added))!;
        Check(policy["grants"]!.AsArray().Count == 1 && policy["grants"]![0]!.ToJsonString() == Grant && policy["acls"]!.AsArray().Count == 1, added);
        Check(Without(added, Default), "the default file was changed beyond the addition: " + added);
        // A file with grants: added as the first, the others kept.
        const string WithGrants = "{\n  \"tagOwners\": {\"tag:x\": [\"autogroup:admin\"]},\n  \"grants\": [ /* the owner's */ {\"src\": [\"*\"], \"dst\": [\"tag:x\"], \"ip\": [\"*\"]} ],\n  \"x\": {\"grants\": \"not this one\"}\n}";
        added = HuJson.AddGrant(WithGrants, Grant)!;
        policy = JsonNode.Parse(HuJson.Standard(added))!;
        Check(policy["grants"]!.AsArray().Count == 2 && policy["grants"]![0]!.ToJsonString() == Grant && policy["x"]!["grants"]!.GetValue<string>() == "not this one" && Without(added, WithGrants), added);
        Check(JsonNode.Parse(HuJson.Standard(HuJson.AddGrant("{}", Grant)!))!["grants"]!.AsArray().Count == 1, "an empty policy");
        Check(HuJson.AddGrant("[]", Grant) is null && HuJson.AddGrant("{\"grants\": {}}", Grant) is null && HuJson.AddGrant("{\"a\": \"unfinished}", Grant) is null, "an odd file was written to");
        // What counts as the rule being there already.
        Check(TailscaleAdmin.HasRule(JsonNode.Parse(HuJson.Standard(added)), "owner@example.com", "100.64.0.10", 8787)
            && TailscaleAdmin.HasRule(JsonNode.Parse("{\"acls\":[{\"action\":\"accept\",\"src\":[\"owner@example.com\"],\"dst\":[\"100.64.0.10:8787\"]}]}"), "owner@example.com", "100.64.0.10", 8787)
            && !TailscaleAdmin.HasRule(JsonNode.Parse(HuJson.Standard(Default)), "owner@example.com", "100.64.0.10", 8787)
            && !TailscaleAdmin.HasRule(JsonNode.Parse("{\"grants\":[{\"src\":[\"other@example.com\"],\"dst\":[\"100.64.0.10\"],\"ip\":[\"tcp:8787\"]}]}"), "owner@example.com", "100.64.0.10", 8787), "the rule's presence");
        Console.WriteLine("PASS The access rule goes into the policy file as written: first in its grants, or a new grants at the top, with comments, order and every other rule kept; an odd file is left alone");
    }

    // Whether `edited` is `original` with one block added and nothing else changed.
    private static bool Without(string edited, string original)
    {
        var start = 0;
        while (start < original.Length && edited[start] == original[start]) start++;
        var end = 0;
        while (end < original.Length - start && edited[^(end + 1)] == original[^(end + 1)]) end++;
        return start + end >= original.Length;
    }

    // Tailscale's API as the server calls it: a client-credentials token, the machine list, key expiry and approval per
    // machine, and the policy file with its ETag.
    private sealed class TailscaleStandIn : HttpMessageHandler
    {
        public string Policy = "// Example/default ACLs\n{\n\t\"acls\": [\n\t\t{\"action\": \"accept\", \"src\": [\"*\"], \"dst\": [\"*:*\"]},\n\t],\n}\n";
        public int Version = 1;
        public bool ChangeOnce, RefuseToken, RefusePolicy;
        public readonly List<string> Calls = [];
        public string? Form, IfMatch, Accept;
        public readonly JsonArray Devices = new(
            new JsonObject { ["id"] = "n-server", ["addresses"] = new JsonArray("100.64.0.10"), ["user"] = "owner@example.com", ["keyExpiryDisabled"] = false, ["authorized"] = true },
            new JsonObject { ["id"] = "n-pixel", ["addresses"] = new JsonArray("100.64.0.20"), ["user"] = "owner@example.com", ["keyExpiryDisabled"] = false, ["authorized"] = false },
            new JsonObject { ["id"] = "n-galaxy", ["addresses"] = new JsonArray("100.64.0.21"), ["user"] = "owner@example.com", ["keyExpiryDisabled"] = true, ["authorized"] = true },
            new JsonObject { ["id"] = "n-desk", ["addresses"] = new JsonArray("100.64.0.31"), ["user"] = "owner@example.com", ["keyExpiryDisabled"] = false, ["authorized"] = true },
            new JsonObject { ["id"] = "n-theirs", ["addresses"] = new JsonArray("100.64.0.30"), ["user"] = "other@example.com", ["keyExpiryDisabled"] = false, ["authorized"] = false });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Calls) Calls.Add($"{request.Method} {path}");
            if (request.RequestUri.Host != "api.tailscale.com") return new(HttpStatusCode.NotFound);
            if (path == "/api/v2/oauth/token")
            {
                Form = await request.Content!.ReadAsStringAsync(cancellationToken);
                return RefuseToken ? new(HttpStatusCode.Unauthorized) : Json("{\"access_token\":\"made-up-token\",\"token_type\":\"Bearer\",\"expires_in\":3600}");
            }
            if (request.Headers.Authorization?.ToString() != "Bearer made-up-token") return new(HttpStatusCode.Unauthorized);
            if (path == "/api/v2/tailnet/-/devices") return Json(new JsonObject { ["devices"] = Devices.DeepClone() }.ToJsonString());
            var device = Regex.Match(path, "^/api/v2/device/([^/]+)/(key|authorized)$");
            if (device.Success && request.Method == HttpMethod.Post)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                var found = Devices.Single(each => each!["id"]!.GetValue<string>() == device.Groups[1].Value)!;
                if (device.Groups[2].Value == "key") found["keyExpiryDisabled"] = body["keyExpiryDisabled"]!.GetValue<bool>();
                else found["authorized"] = body["authorized"]!.GetValue<bool>();
                return Json("{}");
            }
            if (path == "/api/v2/tailnet/-/acl" && request.Method == HttpMethod.Get)
            {
                if (RefusePolicy) return new(HttpStatusCode.Forbidden);
                Accept = request.Headers.Accept.ToString();
                var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Policy, Encoding.UTF8, "application/hujson") };
                answer.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue($"\"v{Version}\"");
                return answer;
            }
            if (path == "/api/v2/tailnet/-/acl" && request.Method == HttpMethod.Post)
            {
                IfMatch = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
                // Someone else's change between the read and the write, once.
                if (ChangeOnce) { ChangeOnce = false; Version++; }
                if (IfMatch != $"\"v{Version}\"") return new(HttpStatusCode.PreconditionFailed);
                Policy = await request.Content!.ReadAsStringAsync(cancellationToken);
                Version++;
                return Json("{}");
            }
            return new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }

    private static readonly TailnetView Seen = new("Running", Name: "messages-server", Address: "100.64.0.10", Owner: "owner@example.com", Expiry: "2027-04-01T00:00:00Z", Lock: "off",
        Rules: "open", Everyone: true, Users: 1, Phones: [new("messages-pixel", "100.64.0.20", "2027-04-01T00:00:00Z"), new("messages-galaxy", "100.64.0.21", "off"),
            new("messagelink-desk", "100.64.0.31", "2027-04-01T00:00:00Z", "windows")]);

    private const string ClientId = "kAbc123CNTRL";
    private const string ClientSecret = "tskey-client-kAbc123CNTRL-0123456789abcdefghijkl";

    private static async Task FixAsync()
    {
        var root = NewRoot();
        var lines = new Lines();
        var api = new TailscaleStandIn();
        try
        {
            var admin = new TailscaleAdmin(root, new XorProtector(), lines.Add, api);
            Check(TailscaleAdmin.LooksRight(ClientId, ClientSecret) && !TailscaleAdmin.LooksRight(ClientId, "tskey-auth-kAbc123CNTRL-0123456789") && !TailscaleAdmin.LooksRight("a b", ClientSecret),
                "the client's shapes");
            var nothing = await admin.FixAsync(Seen, 8787, CancellationToken.None);
            Check(nothing.Problem is { } none && none.Contains("no OAuth client", StringComparison.Ordinal) && api.Calls.Count == 0, "a fix without a client");
            Check(await admin.SaveAsync(ClientId, ClientSecret) && admin.Has, "the client was not kept");
            var sealedBytes = File.ReadAllBytes(Path.Combine(root, TailscaleAdmin.FileName));
            Check(!Encoding.UTF8.GetString(sealedBytes).Contains(ClientSecret, StringComparison.Ordinal), "the secret was kept in the clear");

            var original = api.Policy;
            var report = await admin.FixAsync(Seen, 8787, CancellationToken.None);
            Check(report.Problem is null, report.Problem ?? "");
            Check(api.Form is { } form && form.Contains("client_id=" + ClientId, StringComparison.Ordinal) && form.Contains("grant_type=client_credentials", StringComparison.Ordinal), api.Form ?? "no form");
            // Key expiry off for the server, the phone and the PC whose keys still expire, approval for the phone
            // waiting for it; nothing for the phone already done or anyone else's.
            Check(api.Calls.Contains("POST /api/v2/device/n-server/key") && api.Calls.Contains("POST /api/v2/device/n-pixel/key") && api.Calls.Contains("POST /api/v2/device/n-desk/key") && api.Calls.Contains("POST /api/v2/device/n-pixel/authorized")
                && !api.Calls.Any(call => call.Contains("n-galaxy", StringComparison.Ordinal) || call.Contains("n-theirs", StringComparison.Ordinal)) && !api.Calls.Contains("POST /api/v2/device/n-server/authorized"),
                string.Join(" | ", api.Calls));
            // The rule: read as written with its ETag, written back only over that version, with nothing taken out.
            Check(api.Accept is { } accept && accept.Contains("application/hujson", StringComparison.Ordinal) && api.IfMatch == "\"v1\"" && Without(api.Policy, original)
                && TailscaleAdmin.HasRule(JsonNode.Parse(HuJson.Standard(api.Policy)), "owner@example.com", "100.64.0.10", 8787), api.Policy);
            Check(report.Changed.Count == 5 && report.Changed.Contains("Turned off key expiry for messages-server.") && report.Changed.Contains("Turned off key expiry for messagelink-desk.") && report.Changed.Contains("Approved messages-pixel.")
                && report.Unchanged.Contains("Key expiry was already off for messages-galaxy."), string.Join(" / ", report.Changed.Concat(report.Unchanged)));
            Check(lines.All.Contains("server tailnet fix outcome=done expiry=3 approved=1 rule=added"), string.Join(" | ", lines.All));

            // Again: everything is so already, and nothing is written.
            api.Calls.Clear();
            report = await admin.FixAsync(Seen, 8787, CancellationToken.None);
            Check(report is { Problem: null, Changed.Count: 0 } && !api.Calls.Any(call => call.StartsWith("POST /api/v2/device", StringComparison.Ordinal) || call == "POST /api/v2/tailnet/-/acl")
                && lines.All.Contains("server tailnet fix outcome=done expiry=0 approved=0 rule=present"), string.Join(" | ", api.Calls));

            // Changed under it between the read and the write: read again, and written over the new version only.
            api.Policy = original;
            api.ChangeOnce = true;
            api.Calls.Clear();
            report = await admin.FixAsync(Seen, 8787, CancellationToken.None);
            Check(report.Problem is null && api.Calls.Count(call => call == "GET /api/v2/tailnet/-/acl") == 2 && api.Calls.Count(call => call == "POST /api/v2/tailnet/-/acl") == 2
                && Without(api.Policy, original), string.Join(" | ", api.Calls));
            // Only the tailnet owner's devices already: the policy is not even read.
            api.Calls.Clear();
            await admin.FixAsync(Seen with { Rules = "yours", Everyone = false }, 8787, CancellationToken.None);
            Check(!api.Calls.Any(call => call.Contains("/acl", StringComparison.Ordinal)), "the policy was read with nothing to add");
            // An existing rule names the door's port alone, and the page's 443 is closed: only 443 is added, in a grant
            // of its own.
            api.Policy = HuJson.AddGrant(original, "{\"src\":[\"owner@example.com\"],\"dst\":[\"100.64.0.10\"],\"ip\":[\"tcp:8787\"]}")!;
            var before443 = api.Policy;
            api.Calls.Clear();
            report = await admin.FixAsync(Seen with { Rules = "yours", Everyone = false, Https = "on", PageRules = "none" }, 8787, CancellationToken.None);
            var opened = JsonNode.Parse(HuJson.Standard(api.Policy));
            Check(api.Calls.Contains("POST /api/v2/tailnet/-/acl") && Without(api.Policy, before443) && TailscaleAdmin.HasRule(opened, "owner@example.com", "100.64.0.10", 443)
                && opened!["grants"]!.AsArray().Count == 2 && opened["grants"]![0]!["ip"]!.ToJsonString() == "[\"tcp:443\"]"
                && report.Changed.Any(change => change.Contains("on port 443.", StringComparison.Ordinal)), api.Policy);
            // 443 reached by someone else's devices but not by the tailnet owner's is not taken for done: the policy is
            // read and the tailnet owner's grant checked.
            api.Policy = before443;
            api.Calls.Clear();
            await admin.FixAsync(Seen with { Rules = "yours", Everyone = false, Https = "on", PageRules = "open" }, 8787, CancellationToken.None);
            Check(api.Calls.Contains("GET /api/v2/tailnet/-/acl") && api.Calls.Contains("POST /api/v2/tailnet/-/acl"), "443 open to others was taken for the tailnet owner's: " + string.Join(" | ", api.Calls));

            // Refusals, in words that say what to do: a client Tailscale does not take, one without the policy scope.
            api.RefuseToken = true;
            report = await admin.FixAsync(Seen, 8787, CancellationToken.None);
            Check(report.Problem is { } refused && refused.Contains("didn't accept the OAuth client", StringComparison.Ordinal) && lines.All.Any(line => line.StartsWith("server tailnet fix outcome=failed step=token status=401", StringComparison.Ordinal)),
                report.Problem ?? "");
            api.RefuseToken = false;
            api.RefusePolicy = true;
            api.Policy = original;
            report = await admin.FixAsync(Seen, 8787, CancellationToken.None);
            Check(report.Problem is { } scope && scope.Contains("Policy File", StringComparison.Ordinal) && lines.All.Any(line => line.StartsWith("server tailnet fix outcome=failed step=policy_read status=403", StringComparison.Ordinal)),
                report.Problem ?? "");
            // Never the secret, a token, a login, a name or an address in the log.
            Check(!lines.All.Any(line => line.Contains(ClientSecret, StringComparison.Ordinal) || line.Contains("made-up-token", StringComparison.Ordinal) || line.Contains("@example.com", StringComparison.Ordinal)
                || line.Contains("100.64.", StringComparison.Ordinal) || line.Contains("messages-pixel", StringComparison.Ordinal) || line.Contains("messagelink-desk", StringComparison.Ordinal) || line.Contains(ClientId, StringComparison.Ordinal)), string.Join(" | ", lines.All));
            Check(admin.Remove() && !admin.Has && lines.All.Contains("server tailnet oauth removed"), "the client stayed");
        }
        finally { Remove(root); }
        Console.WriteLine("PASS Fix it for me against a stand-in for Tailscale's API: the client kept sealed and removable; key expiry off and approval only for the server and the tailnet owner's own phones and PCs that need it; the access rule added to the policy file as read, written only over its ETag (read again when it changed), never anything taken out; nothing done twice; refusals said in plain words; nothing secret or personal logged");
    }

    // The page's own Tailscale controls: the OAuth client given with the password, Fix it for me, removing the client,
    // and Use another Tailscale account.
    private static async Task TailnetPageAsync()
    {
        var root = NewRoot();
        var clock = new ManualClock(new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero));
        var board = new TailnetBoard(true);
        var signedOut = 0;
        board.SignOut = () => { signedOut++; return true; };
        board.Set(Seen);
        var api = new TailscaleStandIn();
        try
        {
            await using var site = await Site.StartAsync(root, clock, tailnet: board, tailscale: api);
            var session = await SetUpAsync(site);
            var (_, home) = await site.GetAsync("/", session);
            var token = TokenOf(home);
            var card = Regex.Match((await site.GetAsync("/manage/tailscale", session)).Body, "<section[^>]*id=\"tailnet\".*?</section>", RegexOptions.Singleline).Value;
            Check(card.Contains("Fix it for me", StringComparison.Ordinal) && card.Contains("action=\"/tailnet/oauth\"", StringComparison.Ordinal) && card.Contains("Keep messages-pixel signed in", StringComparison.Ordinal)
                && card.Contains("Only your own devices are on your Tailscale network", StringComparison.Ordinal), card);
            var (_, form) = await site.GetAsync("/tailnet/oauth", session);
            Check(form.Contains(TailscaleAdmin.OAuthPage, StringComparison.Ordinal) && form.Contains("Devices: Core", StringComparison.Ordinal) && form.Contains("Policy File", StringComparison.Ordinal), "the OAuth form's steps");
            Dump("tailnet-oauth.html", form);
            Dictionary<string, string> Client(string password, string secret = ClientSecret) => new() { ["form"] = token, ["client"] = ClientId, ["secret"] = secret, ["password"] = password };
            clock.Now += PairingCodes.LongestWait;
            Check((await site.PostAsync("/tailnet/oauth", Client("not the password"), session)).Response.StatusCode == HttpStatusCode.Unauthorized && !File.Exists(Path.Combine(site.Keys, TailscaleAdmin.FileName)),
                "a client kept without the password");
            clock.Now += PairingCodes.LongestWait;
            Check((await site.PostAsync("/tailnet/oauth", Client(Password, "not-a-secret"), session)).Response.StatusCode == HttpStatusCode.BadRequest, "a secret of the wrong shape");
            clock.Now += PairingCodes.LongestWait;
            var (kept, _) = await site.PostAsync("/tailnet/oauth", Client(Password), session);
            Check(kept.StatusCode == HttpStatusCode.SeeOther && File.Exists(Path.Combine(site.Keys, TailscaleAdmin.FileName)), kept.StatusCode.ToString());
            (_, home) = await site.GetAsync("/manage/tailscale", session);
            Check(home.Contains("action=\"/tailnet/fix\"", StringComparison.Ordinal) && home.Contains("Remove the OAuth client", StringComparison.Ordinal), "the card once a client is kept");
            var (fixedAnswer, fixedPage) = await site.PostAsync("/tailnet/fix", new Dictionary<string, string> { ["form"] = token }, session);
            Check(fixedAnswer.StatusCode == HttpStatusCode.OK && fixedPage.Contains("Turned off key expiry for messages-server.", StringComparison.Ordinal) && api.Calls.Contains("POST /api/v2/tailnet/-/acl"), fixedPage);
            Dump("tailnet-fix.html", fixedPage);
            Check((await site.PostAsync("/tailnet/oauth/remove", new Dictionary<string, string> { ["form"] = token }, session)).Response.StatusCode == HttpStatusCode.SeeOther
                && !File.Exists(Path.Combine(site.Keys, TailscaleAdmin.FileName)), "the client was not removed");

            // Use another Tailscale account: asked about, then done with the password itself.
            var (confirm, confirmBody) = await site.GetAsync("/tailnet/signout", session);
            Check(confirm.StatusCode == HttpStatusCode.OK && confirmBody.Contains("type=\"password\"", StringComparison.Ordinal) && signedOut == 0, "signed out without asking");
            clock.Now += PairingCodes.LongestWait;
            var (signOut, _) = await site.PostAsync("/tailnet/signout", new Dictionary<string, string> { ["form"] = token, ["password"] = Password }, session);
            Check(signOut.StatusCode == HttpStatusCode.SeeOther && signOut.Headers.Location?.OriginalString == "/manage/tailscale?done=tailnet_signed_out" && signedOut == 1
                && site.Lines.All.Contains("server page tailnet sign_out outcome=asked"), signOut.StatusCode.ToString());
        }
        finally { Remove(root); }
        Console.WriteLine("PASS The page's Tailscale controls: the OAuth client's steps (both scopes, the link), kept only with the password and in its shape, Fix it for me reporting what it changed, the client removed, and Use another Tailscale account asked about and done only with the password");
    }
}
