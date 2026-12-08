using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Services;
using MessageLink.Server.Network;
using Door = HermesReportChecks.Door;
using Rig = HermesReportChecks.Rig;

// Hermes reports set up in one command: a one-time setup
// code made on the page, the probe that doesn't use it up, the redemption that installs a token's hash made where
// Hermes runs, and the installer the command downloads. Each scenario has its own backend over a fake Hermes, its own
// host on a loopback port and a fake clock. The installer run against a scratch Hermes is HermesSetupScriptChecks.
internal static class HermesSetupChecks
{
    public static async Task RunAsync()
    {
        await RedeemAsync();
        await ExpiryAndBindingAsync();
        await AtomicAsync();
        await ProbeRulesAsync();
        await RedeemBodiesAsync();
        await InstallerAsync();
        await PageAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesSetupChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    internal static async Task<HermesReportChecks.Answer> ProbeAsync(Door door, string? code, Action<HttpRequestMessage>? edit = null, HttpClient? via = null, string path = NetworkServer.SetupProbePath) =>
        await door.SendAsync(HttpMethod.Get, path, code, null, edit, via);

    internal static async Task<HermesReportChecks.Answer> RedeemAsync(Door door, string? code, string token, string address = "192.168.1.20:8787", HttpClient? via = null) =>
        await door.SendAsync(HttpMethod.Post, NetworkServer.SetupRedeemPath, code, Body(new { token_sha256 = Convert.ToHexStringLower(AgentReportRules.Hash(token)), address }), via: via);

    private static ByteArrayContent Body(object body, string type = "application/json") =>
        new(JsonSerializer.SerializeToUtf8Bytes(body)) { Headers = { ContentType = MediaTypeHeaderValue.Parse(type) } };

    private static bool On(HermesReportChecks.Answer answer) => answer.Status == HttpStatusCode.OK && answer.Field("status") == "on";

    // ---- Redemption ----

    private static async Task RedeemAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var old = await rig.Backend.IssueReportTokenAsync("mltest");
        var issued = rig.Backend.IssueSetupCode("mltest");
        Check(AgentReportRules.WellFormedSetupCode(issued.Code) && issued.Expires == rig.Clock.Now + TimeSpan.FromMinutes(10), "the code's shape and life");

        // A probe doesn't use the code up, and the old token works until the redemption is saved.
        Check((await ProbeAsync(door, issued.Code)).Status == HttpStatusCode.NoContent && (await ProbeAsync(door, issued.Code)).Status == HttpStatusCode.NoContent, "probes");
        Check((await door.CheckAsync(old)).Status == HttpStatusCode.NoContent, "the old token before the redemption");
        var token = AgentReportRules.NewToken();
        var redeemed = await RedeemAsync(door, issued.Code, token);
        Check(On(redeemed), "redeemed: " + redeemed);
        Check((await door.CheckAsync(old)).Refused && (await door.CheckAsync(token)).Status == HttpStatusCode.NoContent, "the new token replaces the old one");
        var state = rig.Backend.ReportsState.Single();
        Check(state.On && state.Address == "192.168.1.20:8787" && state.SetupFrom == "127.0.0.1", "the address named and the peer seen: " + state);

        // Single use: the same token's hash again finishes the same setup; another is told it was already used, and
        // changes nothing.
        Check(On(await RedeemAsync(door, issued.Code, token)), "the same hash again");
        var thief = await RedeemAsync(door, issued.Code, AgentReportRules.NewToken());
        Check(thief.Error(HttpStatusCode.Conflict, "already_used") && (await door.CheckAsync(token)).Status == HttpStatusCode.NoContent, "another hash: " + thief);
        // A setup whose answer was lost can still look before it finishes.
        Check((await ProbeAsync(door, issued.Code)).Status == HttpStatusCode.NoContent, "a probe of a used code");
        // After a restart the pending codes are gone, but a used one is on the token's row. (The door serves the
        // backend it started with, so the restarted backend is asked directly.)
        await rig.RestartAsync();
        async Task<AgentSetupOutcome> Redeem(string code, string with) =>
            (await rig.Backend.RedeemSetupCodeAsync(AgentReportRules.Hash(code), AgentReportRules.Hash(with), "192.168.1.20:8787", "127.0.0.1")).Outcome;
        Check(await Redeem(issued.Code, token) == AgentSetupOutcome.Done && await Redeem(issued.Code, AgentReportRules.NewToken()) == AgentSetupOutcome.AlreadyUsed,
            "the same and another hash after a restart");
        // The command's page, still open, still sees it done: the ids issued are forgotten, the token's row is not.
        Check(rig.Backend.SetupState(issued.Id)?.Phase == AgentSetupPhase.Done, "done after a restart");
        var waiting = rig.Backend.IssueSetupCode("mltest");
        await rig.RestartAsync();
        Check(rig.Backend.ProbeSetupCode(AgentReportRules.Hash(waiting.Code)).Outcome == AgentSetupOutcome.Unknown && await Redeem(waiting.Code, AgentReportRules.NewToken()) == AgentSetupOutcome.Unknown,
            "a pending code after a restart");
        // A token's hash already in use is never taken for another setup.
        var again = rig.Backend.IssueSetupCode("mltest");
        Check(await Redeem(again.Code, token) == AgentSetupOutcome.AlreadyUsed, "a hash already in use");

        var logs = door.AllLogs() + "\n" + rig.AllLogs();
        foreach (var secret in new[] { issued.Code, waiting.Code, again.Code, token, old })
            Check(!logs.Contains(secret[5..], StringComparison.Ordinal), "a code or token in the log");
        Check(logs.Contains("hermes setup outcome=done", StringComparison.Ordinal) && logs.Contains("hermes setup outcome=repeat", StringComparison.Ordinal)
            && logs.Contains("hermes setup outcome=already_used", StringComparison.Ordinal), "the setup's outcomes logged");
        Console.WriteLine("PASS Hermes setup code: probes don't use it; redeemed once with a token's hash, the old token stops then; the same hash again finishes, another is already_used, also after a restart; pending codes don't survive one; nothing secret logged");
    }

    private static async Task ExpiryAndBindingAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var expired = rig.Backend.IssueSetupCode("mltest");
        rig.Clock.Now += TimeSpan.FromMinutes(10);
        Check((await ProbeAsync(door, expired.Code)).Refused && (await RedeemAsync(door, expired.Code, AgentReportRules.NewToken())).Refused, "a code past 10 minutes");
        Check(rig.Backend.SetupState(expired.Id)?.Phase == AgentSetupPhase.Expired, "the page sees it expired");

        var first = rig.Backend.IssueSetupCode("mltest");
        var second = rig.Backend.IssueSetupCode("mltest");
        Check((await ProbeAsync(door, first.Code)).Refused && rig.Backend.SetupState(first.Id)?.Phase == AgentSetupPhase.Replaced, "a newer code replaces the older");
        Check(rig.Backend.SetupState(second.Id)?.Phase == AgentSetupPhase.Waiting && rig.Backend.SetupState("00000000") is null,
            "an id never issued");
        await rig.Backend.TurnOffReportsAsync("mltest");
        Check((await ProbeAsync(door, second.Code)).Refused, "turning reports off drops a waiting code");
        var manual = rig.Backend.IssueSetupCode("mltest");
        await rig.Backend.IssueReportTokenAsync("mltest");
        Check((await ProbeAsync(door, manual.Code)).Refused, "a code made by hand drops a waiting one");

        // Bound to its profile: a second profile's code sets that profile's token and leaves the first's alone.
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one"), new("second", "key-two")]);
        var mine = await rig.Backend.IssueReportTokenAsync("mltest");
        var theirs = rig.Backend.IssueSetupCode("second");
        var token = AgentReportRules.NewToken();
        Check(On(await RedeemAsync(door, theirs.Code, token)), "the second profile's code");
        Check(rig.Backend.ReportsState.Single(s => s.Profile == "second").On && (await door.CheckAsync(mine)).Status == HttpStatusCode.NoContent, "only the second profile changed");
        Check(rig.Backend.SetupState(theirs.Id) is { Phase: AgentSetupPhase.Done, Address: "192.168.1.20:8787", From: "127.0.0.1" }, "the page sees it done");
        // A profile removed takes its waiting code with it.
        var gone = rig.Backend.IssueSetupCode("second");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one")]);
        Check((await ProbeAsync(door, gone.Code)).Refused && (await RedeemAsync(door, gone.Code, AgentReportRules.NewToken())).Refused, "a removed profile's code");
        // Removed and added again at once, with nothing asked between: the old command still doesn't work for it.
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one"), new("second", "key-two")]);
        var revived = rig.Backend.IssueSetupCode("second");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one")]);
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one"), new("second", "key-two")]);
        Check((await ProbeAsync(door, revived.Code)).Refused && !rig.Backend.ReportsState.Single(s => s.Profile == "second").On, "a code from before the profile was removed");

        // Turn off while a redemption waits for the backend: whichever goes first, reports end up off.
        for (var round = 0; round < 20; round++)
        {
            var racing = rig.Backend.IssueSetupCode("mltest");
            var raced = AgentReportRules.NewToken();
            await Task.WhenAll(
                Task.Run(() => rig.Backend.RedeemSetupCodeAsync(AgentReportRules.Hash(racing.Code), AgentReportRules.Hash(raced), "192.168.1.20:8787", "127.0.0.1")),
                Task.Run(() => rig.Backend.TurnOffReportsAsync("mltest")));
            Check(!rig.Backend.ReportsState.Single(s => s.Profile == "mltest").On && rig.Backend.ReportTokenPlace(AgentReportRules.Hash(raced)) is null, "turned off, yet on after a race: round " + round);
        }
        Console.WriteLine("PASS Hermes setup code: it stops after 10 minutes, when a newer one is made, a code is made by hand, reports are turned off (even mid-redemption) or its profile is removed (even if added again); it sets its own profile's token only");
    }

    private static async Task AtomicAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var old = await rig.Backend.IssueReportTokenAsync("mltest");
        var issued = rig.Backend.IssueSetupCode("mltest");
        // The tokens' file can't be written: nothing changes, the code still waits and the old token still works.
        var blocker = Path.Combine(rig.Root, "reports.protected.tmp");
        Directory.CreateDirectory(blocker);
        var token = AgentReportRules.NewToken();
        var failed = await RedeemAsync(door, issued.Code, token);
        Check(failed.Status == HttpStatusCode.ServiceUnavailable, "a redemption that couldn't be saved: " + failed);
        Check((await door.CheckAsync(old)).Status == HttpStatusCode.NoContent && (await door.CheckAsync(token)).Refused, "the old token kept");
        Directory.Delete(blocker);
        Check((await ProbeAsync(door, issued.Code)).Status == HttpStatusCode.NoContent && On(await RedeemAsync(door, issued.Code, token)), "the code still works after a failed save");
        // Two redemptions at once with different hashes: one wins, the other is told it was already used.
        var raced = rig.Backend.IssueSetupCode("mltest");
        var (a, b) = (AgentReportRules.NewToken(), AgentReportRules.NewToken());
        var answers = await Task.WhenAll(RedeemAsync(door, raced.Code, a), RedeemAsync(door, raced.Code, b));
        Check(answers.Count(On) == 1 && answers.Count(x => x.Error(HttpStatusCode.Conflict, "already_used")) == 1, "a race: " + string.Join(", ", answers.Select(x => x.ToString())));
        var winner = On(answers[0]) ? a : b;
        Check((await door.CheckAsync(winner)).Status == HttpStatusCode.NoContent && (await door.CheckAsync(winner == a ? b : a)).Refused, "the winner's token only");
        Console.WriteLine("PASS Hermes setup code: a redemption that couldn't be saved changes nothing and leaves the code waiting; of two at once, one wins");
    }

    // ---- The door's rules ----

    private static async Task ProbeRulesAsync()
    {
        await using var rig = await Rig.StartAsync();
        var issued = rig.Backend.IssueSetupCode("mltest");
        // Docker's gateway and every other address off the home network: the same 404 as a wrong code, for the probe
        // and the redemption.
        await using (var away = await Door.StartAsync(rig, home: _ => false))
        {
            Check((await ProbeAsync(away, issued.Code)).Refused && (await RedeemAsync(away, issued.Code, AgentReportRules.NewToken())).Refused, "off the home network");
            // The installer itself is public source, checked by its digest: served wherever the door answers.
            Check((await away.SendAsync(HttpMethod.Get, NetworkServer.SetupShellPath, null)).Status == HttpStatusCode.OK, "the installer off the home network");
        }
        // Through the tailnet door, as the home network: the token it sets up is tied to that device
        // (HermesReportChecks.TiedAsync). A rig of its own, so this probe doesn't count in the allowance below.
        await using (var relayRig = await Rig.StartAsync())
        await using (var relayed = await Door.StartAsync(relayRig, relay: true, tailnet: HermesReportChecks.Untagged()))
        {
            using var through = relayed.Relayed();
            Check((await ProbeAsync(relayed, relayRig.Backend.IssueSetupCode("mltest").Code, via: through)).Status == HttpStatusCode.NoContent, "a probe through the tailnet door");
        }
        await using var door = await Door.StartAsync(rig);
        Check((await ProbeAsync(door, issued.Code, request => request.Headers.Add("Origin", "https://evil.example"))).Refused, "with an Origin");
        Check((await ProbeAsync(door, issued.Code, path: NetworkServer.SetupProbePath + "?x=1")).Refused, "with a query");
        Check((await ProbeAsync(door, null)).Refused && (await ProbeAsync(door, "mls1_short")).Refused && (await ProbeAsync(door, AgentReportRules.NewSetupCode())).Refused
            && (await ProbeAsync(door, AgentReportRules.NewToken())).Refused, "no, a malformed, an unknown or a report token");
        Check((await door.SendAsync(HttpMethod.Post, NetworkServer.SetupProbePath, issued.Code)).Refused && (await door.SendAsync(HttpMethod.Get, NetworkServer.SetupRedeemPath, issued.Code)).Refused,
            "the wrong methods");

        // Ten probes a minute (two above were refused before counting), then 429 with a wait; the code itself still
        // works.
        var allowed = 0;
        HermesReportChecks.Answer last;
        while ((last = await ProbeAsync(door, issued.Code)).Status == HttpStatusCode.NoContent) allowed++;
        Check(allowed == 10 && last.Error(HttpStatusCode.TooManyRequests, "rate_limited") && last.RetryAfter is { } wait && wait > TimeSpan.Zero && wait <= TimeSpan.FromMinutes(1),
            $"the minute's allowance: {allowed}, then {last}");
        rig.Clock.Now += TimeSpan.FromMinutes(1);
        Check((await ProbeAsync(door, issued.Code)).Status == HttpStatusCode.NoContent, "the next minute");
        // Thirty over the code's life.
        var total = 11;
        for (; total < 40; total++)
        {
            if (total % 10 == 0) rig.Clock.Now += TimeSpan.FromMinutes(1);
            if ((await ProbeAsync(door, issued.Code)).Status != HttpStatusCode.NoContent) break;
        }
        Check(total == 30, "the life's cap: " + total);
        Check(On(await RedeemAsync(door, issued.Code, AgentReportRules.NewToken())), "probes never used the code up");
        Console.WriteLine("PASS Hermes setup probes: the home network or the tailnet door only, no Origin or query, a malformed or unknown code a bare 404; 10 a minute and 30 a code, without using it up");
    }

    private static async Task RedeemBodiesAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var issued = rig.Backend.IssueSetupCode("mltest");
        var hash = Convert.ToHexStringLower(AgentReportRules.Hash(AgentReportRules.NewToken()));
        async Task<HermesReportChecks.Answer> Post(HttpContent content) => await door.SendAsync(HttpMethod.Post, NetworkServer.SetupRedeemPath, issued.Code, content);
        Check((await Post(Body(new { token_sha256 = hash, address = "192.168.1.20:8787" }, "text/plain"))).Status == HttpStatusCode.UnsupportedMediaType, "text/plain");
        foreach (var (what, body) in new (string, object)[]
        {
            ("an uppercase hash", new { token_sha256 = hash.ToUpperInvariant(), address = "192.168.1.20:8787" }),
            ("a short hash", new { token_sha256 = hash[..63], address = "192.168.1.20:8787" }),
            ("no address", new { token_sha256 = hash }),
            ("an address with a path", new { token_sha256 = hash, address = "192.168.1.20:8787/x" }),
            ("an address with a quote", new { token_sha256 = hash, address = "a'b:8787" }),
            ("an address with spaces", new { token_sha256 = hash, address = "a b:8787" }),
            ("an array", new[] { hash }),
        })
            Check((await Post(Body(body))).Error(HttpStatusCode.BadRequest, "invalid"), what);
        Check((await Post(new ByteArrayContent(Encoding.UTF8.GetBytes("{not json")) { Headers = { ContentType = new("application/json") } })).Error(HttpStatusCode.BadRequest, "invalid"), "not JSON");
        Check((await Post(new ByteArrayContent(new byte[5000]) { Headers = { ContentType = new("application/json") } })).Error(HttpStatusCode.BadRequest, "invalid"), "over 4 KiB");
        Check(rig.Backend.SetupState(issued.Id)?.Phase == AgentSetupPhase.Waiting && !rig.Backend.ReportsState.Single().On, "nothing used up by a bad body");
        Check(On(await Post(Body(new { token_sha256 = hash, address = "[fd00::5]:8787" }))) && rig.Backend.ReportsState.Single().Address == "[fd00::5]:8787", "an IPv6 address");
        Console.WriteLine("PASS Hermes setup redemption: JSON only, a 64-character lowercase hash and a host:port address, at most 4 KiB; a bad body uses nothing up");
    }

    // ---- The installer ----

    private static async Task InstallerAsync()
    {
        var root = HermesReportScriptChecks.RepositoryRoot();
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var shell = await door.Client.GetAsync(NetworkServer.SetupShellPath);
        var shellBytes = await shell.Content.ReadAsByteArrayAsync();
        var python = await door.Client.GetByteArrayAsync(NetworkServer.SetupPythonPath);
        Check(shell.StatusCode == HttpStatusCode.OK && shell.Headers.CacheControl?.NoStore == true && shellBytes.AsSpan().SequenceEqual(ReportInstaller.Shell), "install.sh served");
        Check(Convert.ToHexStringLower(SHA256.HashData(shellBytes)) == ReportInstaller.ShellSha256 && Convert.ToHexStringLower(SHA256.HashData(python)) == ReportInstaller.PythonSha256, "the digests");
        var shellText = Encoding.UTF8.GetString(shellBytes);
        var pythonText = Encoding.UTF8.GetString(python);
        var shellSource = File.ReadAllText(Path.Combine(root, "integrations", "hermes-messagelink", "setup", "install.sh")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Check(shellText == shellSource + pythonText && !shellText.Contains('\r'), "install.sh is the repository's, then the Python after its marker line");
        var bundle = Regex.Match(pythonText, "^BUNDLE = \"([A-Za-z0-9+/=]+)\"$", RegexOptions.Multiline);
        Check(bundle.Success && !pythonText.Contains("\nBUNDLE = None\n", StringComparison.Ordinal), "install.py carries the files");
        using (var archive = new ZipArchive(new MemoryStream(Convert.FromBase64String(bundle.Groups[1].Value))))
        {
            Check(archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).SequenceEqual(ReportInstaller.BundleFiles.Order(StringComparer.Ordinal)), "the bundle's names");
            foreach (var entry in archive.Entries)
            {
                using var stream = entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                Check(copy.ToArray().AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(root, "integrations", "hermes-messagelink", entry.FullName))), entry.FullName + " differs from the repository's");
            }
        }
        Check((await door.SendAsync(HttpMethod.Get, NetworkServer.SetupShellPath + "?x", null)).Refused && (await door.SendAsync(HttpMethod.Post, NetworkServer.SetupShellPath, null)).Refused,
            "the installer with a query or by POST");
        Check(ReportInstaller.PublicKeyPin(System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(Certificate(door))) == door.Host.PublicKeyPin, "the key pin is the served certificate's");
        Console.WriteLine("PASS Hermes setup installer: install.sh and install.py served as built, Unix line endings, the Python after the shell's marker, every placed file the repository's byte for byte");
    }

    // The certificate the door presents, as a client sees it.
    private static byte[] Certificate(Door door)
    {
        using var tcp = new System.Net.Sockets.TcpClient("127.0.0.1", door.Host.Port);
        using var tls = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        tls.AuthenticateAsClient("127.0.0.1");
        return tls.RemoteCertificate!.GetRawCertData();
    }

    // ---- The page ----

    internal static async Task<(string Cookie, string Form)> SignInAsync(Door door)
    {
        door.PageClock.Now += PairingCodes.LongestWait;
        var (signed, _) = await HermesReportChecks.PostFormAsync(door, "/login", new() { ["password"] = HermesReportChecks.Password }, null);
        var cookie = HermesReportChecks.CookieOf(signed) ?? throw new Exception("No cookie: " + signed.StatusCode);
        var (_, home) = await HermesReportChecks.GetAsync(door, "/", cookie);
        return (cookie, Regex.Match(home, "name=\"form\" value=\"([^\"]+)\"").Groups[1].Value);
    }

    /// <summary>The command a signed-in page shows for the profile, after the password (none on the Windows server's
    /// own PC), for Hermes on <paramref name="system"/> (the server's own kind when not given: the form presets
    /// none).</summary>
    internal static async Task<(string Command, string Id, string Body)> CommandAsync(Door door, string cookie, string form, string profile = "mltest", string? system = null, string? where = null)
    {
        door.PageClock.Now += PairingCodes.LongestWait;
        var fields = new Dictionary<string, string> { ["form"] = form, ["profile"] = profile, ["password"] = HermesReportChecks.Password,
            ["system"] = system ?? (door.Desktop ? "windows" : "unix") };
        if (where is not null) fields["where"] = where;
        var (shown, body) = await HermesReportChecks.PostFormAsync(door, "/hermes/reports", fields, cookie);
        Check(shown.StatusCode == HttpStatusCode.OK && shown.Headers.CacheControl?.NoStore == true, "the command page: " + shown.StatusCode);
        var command = WebUtility.HtmlDecode(Regex.Match(body, "data-copy-code=\"([^\"]+)\"").Groups[1].Value);
        var id = Regex.Match(body, "data-watch=\"[^\"]*;id=([0-9a-f]{8})\"").Groups[1].Value;
        Check(command.Length > 0 && id.Length == 8, "the command and its id");
        return (command, id, body);
    }

    private static async Task PageAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig, page: true, container: true);
        var (cookie, form) = await SignInAsync(door);
        var (_, card) = await HermesReportChecks.GetAsync(door, "/manage/hermes", cookie);
        Check(card.Contains(">Allow…</a>", StringComparison.Ordinal), "Allow on the line");
        var (_, ask) = await HermesReportChecks.GetAsync(door, "/hermes/reports?profile=mltest", cookie);
        Check(ask.Contains("type=\"password\"", StringComparison.Ordinal) && !ask.Contains("mls1_", StringComparison.Ordinal) && !ask.Contains("name=\"address\"", StringComparison.Ordinal), "the password asked first");
        // What does Hermes run on? on the Linux server: Linux, macOS or WSL first, neither chosen; no Where does Hermes
        // run?.
        Check(ask.Contains("<legend>What does Hermes run on?</legend><label><input type=\"radio\" name=\"system\" value=\"unix\" required> Linux, macOS or WSL</label>"
            + "<label><input type=\"radio\" name=\"system\" value=\"windows\" required> Windows</label>", StringComparison.Ordinal) && !ask.Contains("Where does Hermes run?", StringComparison.Ordinal), "the Linux server's form: " + ask);
        // Nothing guesses what Hermes runs on: without an answer the form asks for one, and no code is made.
        door.PageClock.Now += PairingCodes.LongestWait;
        var (unchosen, unchosenBody) = await HermesReportChecks.PostFormAsync(door, "/hermes/reports", new() { ["form"] = form, ["profile"] = "mltest", ["password"] = HermesReportChecks.Password }, cookie);
        Check(unchosen.StatusCode == HttpStatusCode.BadRequest && unchosenBody.Contains("Choose what Hermes runs on.", StringComparison.Ordinal) && !unchosenBody.Contains("mls1_", StringComparison.Ordinal),
            "no system chosen: " + unchosen.StatusCode);
        door.PageClock.Now += PairingCodes.LongestWait;
        var (wrong, wrongBody) = await HermesReportChecks.PostFormAsync(door, "/hermes/reports", new() { ["form"] = form, ["profile"] = "mltest", ["system"] = "unix", ["password"] = "nope" }, cookie);
        Check(wrong.StatusCode == HttpStatusCode.Unauthorized && !wrongBody.Contains("mls1_", StringComparison.Ordinal), "a wrong password shows no command");

        var (command, id, body) = await CommandAsync(door, cookie, form);
        var code = Regex.Match(command, "MLSETUP=(mls1_[A-Za-z0-9_-]{43}) ").Groups[1].Value;
        Check(code.Length == 48, "the code in the environment: " + command);
        // The command: the code only as a variable, the installer saved and checked against its digest before it runs,
        // pinned to the server's key.
        Check(command.StartsWith("MLSETUP=" + code + " sh -c '", StringComparison.Ordinal) && command.EndsWith("'", StringComparison.Ordinal) && command.Count(ch => ch == '\'') == 2, "the shape: " + command);
        Check(command.Contains("curl -q ", StringComparison.Ordinal) && command.Contains("--proto =https", StringComparison.Ordinal) && command.Contains("--pinnedpubkey " + door.Host.PublicKeyPin + " ", StringComparison.Ordinal)
            && command.Contains($"https://127.0.0.1:{door.Host.Port}{NetworkServer.SetupShellPath}", StringComparison.Ordinal), "download, pinned: " + command);
        Check(command.Contains("= " + ReportInstaller.ShellSha256 + " ]", StringComparison.Ordinal) && !Regex.IsMatch(command, @"\|\s*(ba|da)?sh(\s|$)"), "checked, never piped");
        Check(command.Contains($"sh \"$f\" --port {door.Host.Port} mltest {door.Host.Fingerprint} messages-server:{door.Host.Port} 127.0.0.1:{door.Host.Port}'", StringComparison.Ordinal),
            "the installer's arguments: the container name first in a container, then the page's address: " + command);
        Check(body.Contains(WebUtility.HtmlEncode("Run this on the computer that runs Hermes. If Hermes runs in Docker, run it in that computer's terminal, not in the container's console. "
                + "If Hermes runs in Docker Desktop, run this in a WSL terminal.") + "</p>", StringComparison.Ordinal)
            && body.Contains(ServerPage.SetupScript, StringComparison.Ordinal) && body.Contains(ServerPage.JoinScript, StringComparison.Ordinal), "the page's words and scripts");
        Check(body.Contains("<form method=\"post\" action=\"/hermes/reports/off\" id=\"setup-off\" hidden>", StringComparison.Ordinal), "Turn off waits beside the result");

        // The live view: waiting, then done with the address, the time and the peer; never the code.
        async Task<string> Watch(string? as_ = null) => (await HermesReportChecks.GetAsync(door, $"{ServerPage.SetupWatchPath}?profile=mltest&id={as_ ?? id}", cookie)).Body;
        Check(JsonDocument.Parse(await Watch()).RootElement.GetProperty("state").GetString() == "waiting", "waiting");
        Check((await HermesReportChecks.GetAsync(door, $"{ServerPage.SetupWatchPath}?profile=mltest&id=00000000", cookie)).Response.StatusCode == HttpStatusCode.NotFound, "an id never issued");
        Check((await HermesReportChecks.GetAsync(door, $"{ServerPage.SetupWatchPath}?profile=mltest&id={id}", null)).Response.StatusCode != HttpStatusCode.OK, "the view without a sign-in");
        var token = AgentReportRules.NewToken();
        Check(On(await RedeemAsync(door, code, token, $"messages-server:{door.Host.Port}")), "the command's code redeemed");
        var done = JsonDocument.Parse(await Watch()).RootElement;
        Check(done.GetProperty("state").GetString() == "done" && done.GetProperty("address").GetString() == $"messages-server:{door.Host.Port}" && done.GetProperty("from").GetString() == "127.0.0.1"
            && done.GetProperty("at").GetString()!.Length > 0, "done: " + done);
        (_, card) = await HermesReportChecks.GetAsync(door, "/manage/hermes", cookie);
        Check(card.Contains("from 127.0.0.1. Mltest hasn&#39;t messaged you yet.", StringComparison.Ordinal) && card.Contains("Set up again…", StringComparison.Ordinal), "the card says where it was set up from");

        // A new command for a profile with reports on starts from the address its code names.
        var (second, secondId, _) = await CommandAsync(door, cookie, form);
        Check(second.Contains($"mltest {door.Host.Fingerprint} messages-server:{door.Host.Port} 127.0.0.1:{door.Host.Port}'", StringComparison.Ordinal) && secondId != id, "the next command");
        Check(JsonDocument.Parse(await Watch()).RootElement.GetProperty("state").GetString() == "done", "the first stays done");

        // Never shown again, never in the log.
        foreach (var path in new[] { "/", "/manage/hermes", "/hermes/reports?profile=mltest", "/hermes", "/log", $"{ServerPage.SetupWatchPath}?profile=mltest&id={id}" })
            Check(!(await HermesReportChecks.GetAsync(door, path, cookie)).Body.Contains("mls1_", StringComparison.Ordinal), "a setup code on " + path);
        var logs = door.AllLogs() + "\n" + rig.AllLogs();
        Check(!logs.Contains(code[5..], StringComparison.Ordinal) && !logs.Contains(token[5..], StringComparison.Ordinal) && logs.Contains("server page reports outcome=setup_shown", StringComparison.Ordinal), "the log");

        // Hermes on Windows with the Linux server: PowerShell at the server's own addresses, without the container name
        // no Windows Hermes reaches it by.
        var (linuxWindows, _, linuxWindowsBody) = await CommandAsync(door, cookie, form, system: "windows");
        Check(linuxWindows.StartsWith("$env:MLSETUP='mls1_", StringComparison.Ordinal) && linuxWindows.Contains($"'https://127.0.0.1:{door.Host.Port}{NetworkServer.SetupPythonPath}'", StringComparison.Ordinal)
            && linuxWindows.Contains($"mltest {door.Host.Fingerprint} 127.0.0.1:{door.Host.Port} }}", StringComparison.Ordinal) && !linuxWindows.Contains(ServerPage.ContainerName, StringComparison.Ordinal),
            "the Linux server's PowerShell command: " + linuxWindows);
        Check(linuxWindowsBody.Contains("<p>Run this in PowerShell on the computer that runs Hermes.</p>", StringComparison.Ordinal), "the Linux server's PowerShell words");
        // A wrong password shows the form again with the answer kept.
        door.PageClock.Now += PairingCodes.LongestWait;
        var (_, retry) = await HermesReportChecks.PostFormAsync(door, "/hermes/reports", new() { ["form"] = form, ["profile"] = "mltest", ["system"] = "windows", ["password"] = "nope" }, cookie);
        Check(retry.Contains("value=\"windows\" required checked>", StringComparison.Ordinal) && !retry.Contains("value=\"unix\" required checked>", StringComparison.Ordinal), "the answer kept after a wrong password");
        // The page opened at the container name, with the profile's code at a LAN address: PowerShell downloads from
        // that address, never the name.
        var (_, lanId, lanBody) = await CommandAsync(door, cookie, form);
        Check(On(await RedeemAsync(door, Regex.Match(WebUtility.HtmlDecode(lanBody), "MLSETUP=(mls1_[A-Za-z0-9_-]{43}) ").Groups[1].Value, AgentReportRules.NewToken(), $"192.168.1.20:{door.Host.Port}")),
            "redeemed at a LAN address " + lanId);
        door.PageClock.Now += PairingCodes.LongestWait;
        using (var byName = new HttpRequestMessage(HttpMethod.Post, "/hermes/reports")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["form"] = form, ["profile"] = "mltest", ["system"] = "windows", ["password"] = HermesReportChecks.Password }),
        })
        {
            byName.Headers.Host = $"{ServerPage.ContainerName}:{door.Host.Port}";
            byName.Headers.Add("Cookie", cookie);
            byName.Headers.Add("Origin", $"https://{ServerPage.ContainerName}:{door.Host.Port}");
            var shownByName = await (await door.Client.SendAsync(byName)).Content.ReadAsStringAsync();
            var byNameCommand = WebUtility.HtmlDecode(Regex.Match(shownByName, "data-copy-code=\"([^\"]+)\"").Groups[1].Value);
            Check(byNameCommand.Contains($"'https://192.168.1.20:{door.Host.Port}{NetworkServer.SetupPythonPath}'", StringComparison.Ordinal)
                && !byNameCommand.Contains(ServerPage.ContainerName, StringComparison.Ordinal), "PowerShell from a page opened at the container name: " + byNameCommand);
        }

        // The Windows server: PowerShell with curl.exe and install.py, to this PC, by default; What does Hermes run on?
        // with Windows first, neither chosen.
        await using var desktop = await Door.StartAsync(rig, page: true, desktop: true);
        var (desktopCookie, desktopForm) = await SignInAsync(desktop);
        var (_, desktopAsk) = await HermesReportChecks.GetAsync(desktop, "/hermes/reports?profile=mltest", desktopCookie);
        Check(desktopAsk.Contains("value=\"pc\" checked> This PC", StringComparison.Ordinal) && desktopAsk.Contains("value=\"other\" disabled>", StringComparison.Ordinal)
            && desktopAsk.Contains("<legend>What does Hermes run on?</legend><label><input type=\"radio\" name=\"system\" value=\"windows\" required> Windows</label>"
                + "<label><input type=\"radio\" name=\"system\" value=\"unix\" required> Linux, macOS or WSL</label>", StringComparison.Ordinal), "the Windows server's form: " + desktopAsk);
        var (windows, _, windowsBody) = await CommandAsync(desktop, desktopCookie, desktopForm);
        Check(windows.StartsWith("$env:MLSETUP='mls1_", StringComparison.Ordinal) && windows.Contains("curl.exe -q ", StringComparison.Ordinal)
            && windows.Contains($"'https://127.0.0.1:{desktop.Host.Port}{NetworkServer.SetupPythonPath}'", StringComparison.Ordinal)
            && windows.Contains("-ne '" + ReportInstaller.PythonSha256 + "'", StringComparison.Ordinal) && windows.Contains($"mltest {desktop.Host.Fingerprint} 127.0.0.1:{desktop.Host.Port} }}", StringComparison.Ordinal)
            && windows.Contains("Remove-Item Env:MLSETUP", StringComparison.Ordinal), "the Windows command: " + windows);
        Check(windowsBody.Contains("<p>Run this in PowerShell on the computer that runs Hermes.</p>", StringComparison.Ordinal), "the Windows words");
        // WSL or Docker Desktop on this PC: sh, at this PC's loopback (WSL's with mirrored networking) and at
        // host.docker.internal (a Docker Desktop container's).
        var (wsl, _, wslBody) = await CommandAsync(desktop, desktopCookie, desktopForm, system: "unix", where: "pc");
        Check(wsl.StartsWith("MLSETUP=mls1_", StringComparison.Ordinal) && wsl.Contains($"https://127.0.0.1:{desktop.Host.Port}{NetworkServer.SetupShellPath}", StringComparison.Ordinal)
            && wsl.EndsWith($"sh \"$f\" mltest {desktop.Host.Fingerprint} 127.0.0.1:{desktop.Host.Port} host.docker.internal:{desktop.Host.Port}'", StringComparison.Ordinal), "the sh command on this PC: " + wsl);
        Check(wslBody.Contains(WebUtility.HtmlEncode("not in the container's console. If Hermes runs in Docker Desktop, run this in a WSL terminal. "
            + "In WSL, turn on mirrored networking: in WSL Settings, under Networking, choose Mirrored.") + "</p>", StringComparison.Ordinal), "the sh words on this PC");
        Console.WriteLine("PASS Hermes setup page: Set up asks for the password and what Hermes runs on, then shows one command (the code in the environment, the installer pinned, checked and never piped), live waiting then done with address, time and peer; never shown again; PowerShell for Hermes on Windows at either server's addresses; sh on the Windows server's PC at its loopback and host.docker.internal, with WSL's mirrored networking");
    }
}
