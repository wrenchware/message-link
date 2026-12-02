using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Services;
using MessageLink.Server.Network;
using Door = HermesReportChecks.Door;
using Rig = HermesReportChecks.Rig;

// Add an assistant in one command (ServerPage.HermesAdd.cs): an add code names a profile not set up yet; its command's
// redemption carries the profile's API key, which the server tries with Hermes (the saved address first, then the
// addresses the command names and the one the request came from) before it adds the profile and turns its reports on. A
// key Hermes refuses, or no Hermes answering, changes nothing and leaves the code waiting. The installer's own run of
// it is in HermesSetupScriptChecks.
internal static class HermesAddChecks
{
    private const string Fresh = "fresh", FreshKey = "fresh-key-0123456789abcdef";

    public static async Task RunAsync()
    {
        await IssueAsync();
        await RedeemAsync();
        await AddressesAsync();
        await PageAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesAddChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task<HermesReportChecks.Answer> AddRedeemAsync(Door door, string code, string token, string? key, string[]? hermes = null, int? peerPort = null)
    {
        var body = new Dictionary<string, object?> { ["token_sha256"] = Convert.ToHexStringLower(AgentReportRules.Hash(token)), ["address"] = "192.168.1.20:8787" };
        if (key is not null) body["api_key"] = key;
        if (hermes is not null) body["hermes"] = hermes;
        if (peerPort is not null) body["peer_port"] = peerPort;
        return await door.SendAsync(HttpMethod.Post, NetworkServer.SetupRedeemPath, code,
            new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)) { Headers = { ContentType = MediaTypeHeaderValue.Parse("application/json") } });
    }

    private static string[] Tried(HermesReportChecks.Answer answer) =>
        [.. JsonDocument.Parse(answer.Body).RootElement.GetProperty("tried").EnumerateArray().Select(e => e.GetString()!)];

    private static async Task IssueAsync()
    {
        await using var rig = await Rig.StartAsync();
        foreach (var (name, what) in new[] { ("mltest", "a profile already here"), ("Bad Name", "a name Hermes wouldn't take"), ("", "no name") })
        {
            try { rig.Backend.IssueAddCode(name, null); Check(false, what); }
            catch (ArgumentException) { }
        }
        try { rig.Backend.IssueAddCode(Fresh, new string('x', 65)); Check(false, "a name too long"); }
        catch (ArgumentException) { }
        var issued = rig.Backend.IssueAddCode(" Fresh ", "");
        Check(AgentReportRules.WellFormedSetupCode(issued.Code) && rig.Backend.SetupState(Fresh, issued.Id)?.Phase == AgentSetupPhase.Waiting, "issued for the name as Hermes has it");
        // A newer code for the same name replaces the older; nothing is added yet.
        var newer = rig.Backend.IssueAddCode(Fresh, null);
        Check(rig.Backend.SetupState(Fresh, issued.Id)?.Phase == AgentSetupPhase.Replaced && rig.Backend.State.Agents.All(a => a.Name != Fresh), "replaced, nothing added");
        // The profile added by hand meanwhile: the code is no longer this command's.
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null), new(Fresh, FreshKey)]);
        Check(rig.Backend.SetupState(Fresh, newer.Id)?.Phase is AgentSetupPhase.Expired or AgentSetupPhase.Replaced, "added by hand: the add code stops");
        Console.WriteLine("PASS Hermes add code: refused for a profile already here or a name Hermes wouldn't take; a newer code or the profile added by hand stops it");
    }

    private static async Task RedeemAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        rig.Hermes.Keys[Fresh] = FreshKey;
        var issued = rig.Backend.IssueAddCode(Fresh, "Research");
        var token = AgentReportRules.NewToken();
        Check((await HermesSetupChecks.ProbeAsync(door, issued.Code)).Status == HttpStatusCode.NoContent, "a probe");
        // Without a key it isn't this command's; a reports code with a key isn't either.
        Check((await AddRedeemAsync(door, issued.Code, token, null)).Refused, "an add code without a key");
        var reports = rig.Backend.IssueSetupCode("mltest");
        Check((await AddRedeemAsync(door, reports.Code, token, FreshKey)).Refused && !rig.Backend.ReportsState.Single(s => s.Profile == "mltest").On, "a reports code with a key");
        // A key Hermes refuses at the saved address: nothing changes, the code waits and says why, and the address that
        // answered isn't left for another.
        var wrong = await AddRedeemAsync(door, issued.Code, token, "not-the-key-0123456789", ["hermes-agent:8642"]);
        Check(wrong.Error((HttpStatusCode)422, "hermes_key_rejected") && Tried(wrong).SequenceEqual(["hermes.test:8642"]), "a refused key: " + wrong);
        var waiting = rig.Backend.SetupState(Fresh, issued.Id);
        Check(waiting?.Phase == AgentSetupPhase.Waiting && waiting.Problem == "key_rejected" && rig.Backend.State.Agents.All(a => a.Name != Fresh), "still waiting, nothing added");
        // Hermes takes it: the profile is added at the saved address with its name, and its reports are on with the
        // token made where Hermes runs.
        var on = await AddRedeemAsync(door, issued.Code, token, FreshKey, ["hermes-agent:8642"]);
        Check(on.Status == HttpStatusCode.OK && on.Field("status") == "on" && on.Field("hermes") == "http://hermes.test:8642/", "added: " + on);
        var agent = rig.Backend.State.Agents.Single(a => a.Name == Fresh);
        Check(agent.Title == "Research" && agent.HasKey && rig.Backend.State.Address == "http://hermes.test:8642/", "the profile, its name and the address kept");
        Check(rig.Backend.ReportsState.Single(s => s.Profile == Fresh).On && (await door.CheckAsync(token)).Status == HttpStatusCode.NoContent, "its reports on");
        var done = rig.Backend.SetupState(Fresh, issued.Id);
        Check(done?.Phase == AgentSetupPhase.Done && done.Hermes == "http://hermes.test:8642/" && done.Problem is null, "done");
        // A lost answer: the same token's hash finishes it again, another is told it was used; the key is never resent
        // to Hermes for that.
        var asked = rig.Hermes.Requests.Count;
        var again = await AddRedeemAsync(door, issued.Code, token, FreshKey);
        Check(again.Status == HttpStatusCode.OK && rig.Hermes.Requests.Count == asked, "the same again: " + again);
        Check((await AddRedeemAsync(door, issued.Code, AgentReportRules.NewToken(), FreshKey)).Error(HttpStatusCode.Conflict, "already_used"), "another token");
        // A key that can't travel in a header, or a profile Hermes doesn't serve.
        var other = rig.Backend.IssueAddCode("other", null);
        Check((await AddRedeemAsync(door, other.Code, AgentReportRules.NewToken(), "has space in it 0123")).Refused, "a key with a space");
        var missing = await AddRedeemAsync(door, other.Code, AgentReportRules.NewToken(), "some-key-0123456789abc");
        Check(missing.Error((HttpStatusCode)422, "hermes_no_profile") && rig.Backend.SetupState("other", other.Id)?.Problem == "no_profile", "not in Hermes: " + missing);
        var logs = rig.AllLogs() + "\n" + door.AllLogs();
        Check(!logs.Contains(FreshKey, StringComparison.Ordinal) && !logs.Contains("not-the-key", StringComparison.Ordinal) && logs.Contains("hermes setup outcome=added", StringComparison.Ordinal),
            "no key in the log");
        Console.WriteLine("PASS Hermes add redemption: the key tried with Hermes first; refused or not served changes nothing and the code waits; taken adds the profile with its name and turns reports on; a lost answer finishes without asking Hermes again");
    }

    private static async Task AddressesAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        rig.Hermes.Keys[Fresh] = FreshKey;
        // Nothing answers at the address an assistant already uses: no other address is tried, so a slow Hermes never
        // moves every assistant, and their keys.
        rig.Hermes.DownHosts["hermes.test"] = true;
        var issued = rig.Backend.IssueAddCode(Fresh, null);
        var held = await AddRedeemAsync(door, issued.Code, AgentReportRules.NewToken(), FreshKey, ["hermes-agent:8642"], 9000);
        Check(held.Error((HttpStatusCode)422, "hermes_saved_unreachable") && Tried(held).SequenceEqual(["hermes.test:8642"]) && rig.Backend.State.Address == "http://hermes.test:8642/",
            "the saved address only: " + held);
        // An error there settles it too.
        rig.Hermes.DownHosts.TryRemove("hermes.test", out _);
        foreach (var status in new[] { 500, 503 })
        {
            rig.Hermes.ErrorHosts["hermes.test"] = status;
            var error = await AddRedeemAsync(door, issued.Code, AgentReportRules.NewToken(), FreshKey, ["hermes-agent:8642"]);
            Check(error.Error((HttpStatusCode)422, "hermes_error") && Tried(error).SequenceEqual(["hermes.test:8642"]), $"{status} at the saved address: {error}");
        }
        rig.Hermes.ErrorHosts.TryRemove("hermes.test", out _);

        // With no assistant yet, the saved address first, then each address the command names, then the request's own
        // at the port it names.
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", []);
        rig.Hermes.DownHosts["hermes.test"] = true;
        rig.Hermes.DownHosts["hermes-agent"] = true;
        rig.Hermes.DownHosts["127.0.0.1"] = true;
        issued = rig.Backend.IssueAddCode(Fresh, null);
        var none = await AddRedeemAsync(door, issued.Code, AgentReportRules.NewToken(), FreshKey, ["hermes-agent:8642", "bad host:1", "hermes-agent:8642"], 9000);
        Check(none.Error((HttpStatusCode)422, "hermes_unreachable") && Tried(none).SequenceEqual(["hermes.test:8642", "hermes-agent:8642", "127.0.0.1:9000"]), "nothing answers: " + none);
        Check(rig.Backend.SetupState(Fresh, issued.Id)?.Problem == "unreachable" && rig.Backend.State.Agents.All(a => a.Name != Fresh), "nothing added");
        // Hermes moved before the first assistant: the first address that takes the key is kept.
        rig.Hermes.DownHosts.TryRemove("hermes-agent", out _);
        var on = await AddRedeemAsync(door, issued.Code, AgentReportRules.NewToken(), FreshKey, ["hermes-agent:8642"]);
        Check(on.Status == HttpStatusCode.OK && on.Field("hermes") == "http://hermes-agent:8642/" && rig.Backend.State.Address == "http://hermes-agent:8642/"
            && rig.Backend.State.Agents.Select(a => a.Name).SequenceEqual([Fresh]), "moved to the address that answered");

        // Two assistants added at once: each is saved on top of the other, never in place of it.
        rig.Hermes.Keys["one"] = "one-key-0123456789abcdef";
        rig.Hermes.Keys["two"] = "two-key-0123456789abcdef";
        var one = rig.Backend.IssueAddCode("one", null);
        var two = rig.Backend.IssueAddCode("two", null);
        var both = await Task.WhenAll(AddRedeemAsync(door, one.Code, AgentReportRules.NewToken(), "one-key-0123456789abcdef"),
            AddRedeemAsync(door, two.Code, AgentReportRules.NewToken(), "two-key-0123456789abcdef"));
        Check(both.All(a => a.Status == HttpStatusCode.OK) && rig.Backend.State.Agents.Select(a => a.Name).Order().SequenceEqual([Fresh, "one", "two"])
            && rig.Backend.ReportsState.Where(s => s.Profile is "one" or "two").All(s => s.On), "both added: " + string.Join(", ", rig.Backend.State.Agents.Select(a => a.Name)));

        // Ten uses that don't add the profile, then the code is spent.
        var next = rig.Backend.IssueAddCode("next", null);
        HermesReportChecks.Answer last = default!;
        for (var i = 0; i < HermesAddLimit + 1; i++) last = await AddRedeemAsync(door, next.Code, AgentReportRules.NewToken(), "next-key-0123456789abc");
        Check(last.Refused && (await HermesSetupChecks.ProbeAsync(door, next.Code)).Refused, "past the tries: " + last.Status);
        Console.WriteLine("PASS Hermes add redemption: only the address the assistants use while there are any (nothing or an error there settles it); with none, the command's and the request's own too; two at once both added; uses are limited");
    }

    private const int HermesAddLimit = 10;

    private static async Task PageAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.Keys[Fresh] = FreshKey;
        await using var door = await Door.StartAsync(rig, page: true, container: true);
        var (cookie, form) = await HermesSetupChecks.SignInAsync(door);
        var (_, card) = await HermesReportChecks.GetAsync(door, "/manage/hermes", cookie);
        Check(card.Contains($"href=\"{ServerPage.AddPath}\">Add…</a>", StringComparison.Ordinal) && card.Contains(">Change…</a>", StringComparison.Ordinal), "Add and Change on the card");
        var (_, ask) = await HermesReportChecks.GetAsync(door, ServerPage.AddPath, cookie);
        Check(ask.Contains("name=\"profile\"", StringComparison.Ordinal) && ask.Contains("type=\"password\"", StringComparison.Ordinal) && !ask.Contains("mls1_", StringComparison.Ordinal)
            && ask.Contains("Set up manually instead", StringComparison.Ordinal), "the form");
        Dictionary<string, string> Fields(string profile, string password = HermesReportChecks.Password) =>
            new() { ["form"] = form, ["profile"] = profile, ["title"] = "", ["password"] = password };
        door.PageClock.Now += PairingCodes.LongestWait;
        var (taken, takenBody) = await HermesReportChecks.PostFormAsync(door, ServerPage.AddPath, Fields("mltest"), cookie);
        Check(taken.StatusCode == HttpStatusCode.BadRequest && takenBody.Contains("already an assistant here", StringComparison.Ordinal) && !takenBody.Contains("mls1_", StringComparison.Ordinal), "a profile already here");
        door.PageClock.Now += PairingCodes.LongestWait;
        var (wrong, wrongBody) = await HermesReportChecks.PostFormAsync(door, ServerPage.AddPath, Fields(Fresh, "nope"), cookie);
        Check(wrong.StatusCode == HttpStatusCode.Unauthorized && !wrongBody.Contains("mls1_", StringComparison.Ordinal), "a wrong password shows no command");
        door.PageClock.Now += PairingCodes.LongestWait;
        var (shown, body) = await HermesReportChecks.PostFormAsync(door, ServerPage.AddPath, Fields(Fresh), cookie);
        var command = WebUtility.HtmlDecode(Regex.Match(body, "data-copy-code=\"([^\"]+)\"").Groups[1].Value);
        var id = Regex.Match(body, "data-watch=\"[^\"]*;id=([0-9a-f]{8})\"").Groups[1].Value;
        var code = Regex.Match(command, "MLSETUP=(mls1_[A-Za-z0-9_-]{43}) ").Groups[1].Value;
        Check(shown.StatusCode == HttpStatusCode.OK && shown.Headers.CacheControl?.NoStore == true && id.Length == 8 && code.Length == 48, "the command page");
        Check(command.Contains($"sh \"$f\" --port {door.Host.Port} --add {Fresh} {door.Host.Fingerprint} messages-server:{door.Host.Port} 127.0.0.1:{door.Host.Port}'", StringComparison.Ordinal),
            "the installer's arguments, with --add: " + command);
        Check(body.Contains(ServerPage.SetupScript, StringComparison.Ordinal) && body.Contains("gives the profile an API key if it doesn&#39;t have one", StringComparison.Ordinal), "the page's words and script");
        // The server reaches Hermes for an add, which WSL's default networking blocks from outside it.
        Check(body.Contains("run this in a WSL terminal. In WSL, turn on mirrored networking: in WSL Settings, under Networking, choose Mirrored.</p>", StringComparison.Ordinal), "WSL's words for an add");
        async Task<JsonElement> Watch() => JsonDocument.Parse((await HermesReportChecks.GetAsync(door, $"{ServerPage.AddWatchPath}?profile={Fresh}&id={id}", cookie)).Body).RootElement;
        Check((await Watch()).GetProperty("state").GetString() == "waiting", "waiting");
        var refused = await AddRedeemAsync(door, code, AgentReportRules.NewToken(), "not-the-key-0123456789");
        var problem = await Watch();
        Check(refused.Status == (HttpStatusCode)422 && problem.GetProperty("state").GetString() == "waiting"
            && problem.GetProperty("problem").GetString()!.Contains("didn't accept the profile's API key", StringComparison.Ordinal), "waiting, with why: " + problem);
        var token = AgentReportRules.NewToken();
        Check((await AddRedeemAsync(door, code, token, FreshKey)).Status == HttpStatusCode.OK, "redeemed");
        var done = await Watch();
        Check(done.GetProperty("state").GetString() == "done" && done.GetProperty("title").GetString() == "Added"
            && done.GetProperty("under").GetString() == "Fresh is ready in Message Link and can message you first. This server reaches Hermes at hermes.test:8642.", "done: " + done);
        (_, card) = await HermesReportChecks.GetAsync(door, "/manage/hermes", cookie);
        Check(card.Contains(">Fresh", StringComparison.Ordinal), "the new assistant on the card");
        // Change assistants saved from a form drawn before Fresh was added (its only line mltest's): Fresh had no line
        // on it, so it stays.
        door.PageClock.Now += PairingCodes.LongestWait;
        var (stale, _) = await HermesReportChecks.PostFormAsync(door, "/hermes",
            new() { ["form"] = form, ["address"] = "http://hermes.test:8642", ["name-0"] = "mltest", ["key-0"] = "", ["title-0"] = "", ["password"] = HermesReportChecks.Password }, cookie);
        Check(stale.StatusCode == HttpStatusCode.SeeOther && rig.Backend.State.Agents.Select(a => a.Name).SequenceEqual(["mltest", Fresh])
            && rig.Backend.ReportsState.Single(s => s.Profile == Fresh).On, "an older form keeps an assistant added since: " + string.Join(", ", rig.Backend.State.Agents.Select(a => a.Name)));
        foreach (var path in new[] { "/", "/manage/hermes", ServerPage.AddPath, "/hermes", "/log", $"{ServerPage.AddWatchPath}?profile={Fresh}&id={id}" })
        {
            var page = (await HermesReportChecks.GetAsync(door, path, cookie)).Body;
            Check(!page.Contains("mls1_", StringComparison.Ordinal) && !page.Contains(FreshKey, StringComparison.Ordinal), "a code or key on " + path);
        }

        // The Windows server: the same command in PowerShell, with --add.
        await using var desktop = await Door.StartAsync(rig, page: true, desktop: true);
        var (desktopCookie, desktopForm) = await HermesSetupChecks.SignInAsync(desktop);
        desktop.PageClock.Now += PairingCodes.LongestWait;
        var (_, windowsBody) = await HermesReportChecks.PostFormAsync(desktop, ServerPage.AddPath,
            new() { ["form"] = desktopForm, ["profile"] = "second", ["title"] = "", ["password"] = HermesReportChecks.Password }, desktopCookie);
        var windows = WebUtility.HtmlDecode(Regex.Match(windowsBody, "data-copy-code=\"([^\"]+)\"").Groups[1].Value);
        Check(windows.StartsWith("$env:MLSETUP='mls1_", StringComparison.Ordinal) && windows.Contains($"--add second {desktop.Host.Fingerprint} 127.0.0.1:{desktop.Host.Port}", StringComparison.Ordinal),
            "the Windows command: " + windows);
        // WSL or Docker Desktop on this PC: sh with --add, at the loopback and host.docker.internal.
        desktop.PageClock.Now += PairingCodes.LongestWait;
        var (_, wslBody) = await HermesReportChecks.PostFormAsync(desktop, ServerPage.AddPath,
            new() { ["form"] = desktopForm, ["profile"] = "inwsl", ["title"] = "", ["where"] = "pc", ["system"] = "unix", ["password"] = HermesReportChecks.Password }, desktopCookie);
        var wsl = WebUtility.HtmlDecode(Regex.Match(wslBody, "data-copy-code=\"([^\"]+)\"").Groups[1].Value);
        Check(wsl.EndsWith($"sh \"$f\" --add inwsl {desktop.Host.Fingerprint} 127.0.0.1:{desktop.Host.Port} host.docker.internal:{desktop.Host.Port}'", StringComparison.Ordinal)
            && wslBody.Contains("choose Mirrored.</p>", StringComparison.Ordinal), "sh with --add on this PC: " + wsl);
        // Hermes on Windows with the Linux server: PowerShell with --add at the address the assistants use and the
        // page's, never the container name.
        door.PageClock.Now += PairingCodes.LongestWait;
        var (_, linuxWindowsBody) = await HermesReportChecks.PostFormAsync(door, ServerPage.AddPath,
            new() { ["form"] = form, ["profile"] = "onwindows", ["title"] = "", ["system"] = "windows", ["password"] = HermesReportChecks.Password }, cookie);
        var linuxWindows = WebUtility.HtmlDecode(Regex.Match(linuxWindowsBody, "data-copy-code=\"([^\"]+)\"").Groups[1].Value);
        Check(linuxWindows.StartsWith("$env:MLSETUP='mls1_", StringComparison.Ordinal) && linuxWindows.Contains($"--add onwindows {door.Host.Fingerprint} 192.168.1.20:8787 127.0.0.1:{door.Host.Port} }}", StringComparison.Ordinal)
            && !linuxWindows.Contains(ServerPage.ContainerName, StringComparison.Ordinal), "PowerShell with --add from the Linux server: " + linuxWindows);
        // Where does Hermes run? Another computer only while this PC's tailnet door runs signed in; until then, what to
        // do first.
        var (_, offForm) = await HermesReportChecks.GetAsync(desktop, ServerPage.AddPath, desktopCookie);
        Check(offForm.Contains("<legend>Where does Hermes run?</legend>", StringComparison.Ordinal) && offForm.Contains("value=\"other\" disabled>", StringComparison.Ordinal)
            && offForm.Contains("<a href=\"/manage/tailscale\">Turn on Tailscale for this PC first</a>", StringComparison.Ordinal), "Another computer with the door off");
        var board = new TailnetBoard(true, 8787);
        board.Set(new TailnetView("Running", Name: "messages-pc", DnsName: "messages-pc.tail1234.ts.net", Address: "100.64.0.5"));
        await using var tailnetDesktop = await Door.StartAsync(rig, page: true, desktop: true, tailnet: board);
        var (tailnetCookie, tailnetForm) = await HermesSetupChecks.SignInAsync(tailnetDesktop);
        var (_, onForm) = await HermesReportChecks.GetAsync(tailnetDesktop, ServerPage.AddPath, tailnetCookie);
        Check(onForm.Contains("value=\"other\">", StringComparison.Ordinal) && onForm.Contains("That computer can then reach your other devices on Tailscale.", StringComparison.Ordinal),
            "Another computer with the door on");
        tailnetDesktop.PageClock.Now += PairingCodes.LongestWait;
        // Tailscale stopped after the form was shown: the form says so, and no code is made (nor PowerShell's offered
        // instead).
        var running = board.Latest;
        board.Set(null);
        var (_, staleBody) = await HermesReportChecks.PostFormAsync(tailnetDesktop, ServerPage.AddPath,
            new() { ["form"] = tailnetForm, ["profile"] = "third", ["title"] = "", ["where"] = "other", ["system"] = "unix", ["password"] = HermesReportChecks.Password }, tailnetCookie);
        Check(staleBody.Contains("Turn on Tailscale for this PC first.", StringComparison.Ordinal) && !staleBody.Contains("data-copy-code=\"", StringComparison.Ordinal), "a stale Another computer");
        board.Set(running);
        var (_, elsewhereBody) = await HermesReportChecks.PostFormAsync(tailnetDesktop, ServerPage.AddPath,
            new() { ["form"] = tailnetForm, ["profile"] = "third", ["title"] = "", ["where"] = "other", ["system"] = "unix", ["password"] = HermesReportChecks.Password }, tailnetCookie);
        var elsewhere = WebUtility.HtmlDecode(Regex.Match(elsewhereBody, "data-copy-code=\"([^\"]+)\"").Groups[1].Value);
        Check(elsewhere.StartsWith("MLSETUP=mls1_", StringComparison.Ordinal) && elsewhere.Contains("https://100.64.0.5:8787" + NetworkServer.SetupShellPath, StringComparison.Ordinal)
            && elsewhere.EndsWith($"--add third {tailnetDesktop.Host.Fingerprint} 100.64.0.5:8787 messages-pc.tail1234.ts.net:8787'", StringComparison.Ordinal) && !elsewhere.Contains("--port", StringComparison.Ordinal)
            && elsewhereBody.Contains("Run this on the computer that runs Hermes.", StringComparison.Ordinal) && elsewhereBody.Contains("choose Mirrored.</p>", StringComparison.Ordinal),
            "the command for another computer: " + elsewhere);
        // Hermes on Windows on another computer: PowerShell, downloading from this PC's tailnet address and given both.
        tailnetDesktop.PageClock.Now += PairingCodes.LongestWait;
        var (_, otherWindowsBody) = await HermesReportChecks.PostFormAsync(tailnetDesktop, ServerPage.AddPath,
            new() { ["form"] = tailnetForm, ["profile"] = "fourth", ["title"] = "", ["where"] = "other", ["system"] = "windows", ["password"] = HermesReportChecks.Password }, tailnetCookie);
        var otherWindows = WebUtility.HtmlDecode(Regex.Match(otherWindowsBody, "data-copy-code=\"([^\"]+)\"").Groups[1].Value);
        Check(otherWindows.StartsWith("$env:MLSETUP='mls1_", StringComparison.Ordinal) && otherWindows.Contains("'https://100.64.0.5:8787" + NetworkServer.SetupPythonPath + "'", StringComparison.Ordinal)
            && otherWindows.Contains($"--add fourth {tailnetDesktop.Host.Fingerprint} 100.64.0.5:8787 messages-pc.tail1234.ts.net:8787 }}", StringComparison.Ordinal)
            && otherWindowsBody.Contains("<p>Run this in PowerShell on the computer that runs Hermes.</p>", StringComparison.Ordinal), "PowerShell for another computer: " + otherWindows);
        // A tagged door takes no setup through it, so Another computer isn't offered.
        board.Set(running! with { Tagged = true });
        Check((await HermesReportChecks.GetAsync(tailnetDesktop, ServerPage.AddPath, tailnetCookie)).Body.Contains("value=\"other\" disabled>", StringComparison.Ordinal), "Another computer on a tagged door");
        Console.WriteLine("PASS Hermes add page: Add asks for a profile and the password, shows one command with --add, watches it (waiting with why, then Added); never a code or key on a page; PowerShell on the Windows server, or the shell or PowerShell command at its tailnet address for another computer, with WSL's mirrored networking named for sh");
    }
}
