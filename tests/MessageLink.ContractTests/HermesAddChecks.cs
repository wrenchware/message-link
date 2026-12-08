using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Services;
using MessageLink.Server.Network;
using Door = HermesReportChecks.Door;
using Rig = HermesReportChecks.Rig;

// Add an assistant in one command (ServerPage.HermesAdd.cs): an add code names no profile; its command's redemption
// carries each profile it chose with that profile's API key and token's hash. The server binds the code to them, tries
// the keys with Hermes (the saved address first, then the addresses the command names and the one the request came
// from) before it adds them and turns their reports on. A profile already here, an invalid name, more than fit, a key
// Hermes refuses, or no Hermes answering, changes nothing and leaves the code waiting. The installer's own run of it is
// in HermesSetupScriptChecks.
internal static class HermesAddChecks
{
    private const string Fresh = "fresh", FreshKey = "fresh-key-0123456789abcdef";
    private const string Other = "other", OtherKey = "other-key-0123456789abcdef";
    private const int MaxProfiles = MessageLink.App.Services.Hermes.HermesBackend.MaxProfiles;
    private const int HermesAddLimit = 10;

    public static async Task RunAsync()
    {
        await IssueAsync();
        await RedeemAsync();
        await RefusedAsync();
        await AddressesAsync();
        await PageAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesAddChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static Dictionary<string, object?> Chosen(string name, string key, string token) =>
        new() { ["name"] = name, ["api_key"] = key, ["token_sha256"] = Convert.ToHexStringLower(AgentReportRules.Hash(token)) };

    // A redemption as the installer sends it: each profile with its key and token; or, with a token alone, as a reports
    // command sends it.
    private static async Task<HermesReportChecks.Answer> AddRedeemAsync(Door door, string code, IEnumerable<Dictionary<string, object?>>? profiles, string[]? hermes = null,
        int? peerPort = null, string? token = null)
    {
        var body = new Dictionary<string, object?> { ["address"] = "192.168.1.20:8787" };
        if (profiles is not null) body["profiles"] = profiles.ToArray();
        if (token is not null) body["token_sha256"] = Convert.ToHexStringLower(AgentReportRules.Hash(token));
        if (hermes is not null) body["hermes"] = hermes;
        if (peerPort is not null) body["peer_port"] = peerPort;
        return await door.SendAsync(HttpMethod.Post, NetworkServer.SetupRedeemPath, code,
            new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)) { Headers = { ContentType = MediaTypeHeaderValue.Parse("application/json") } });
    }

    private static Task<HermesReportChecks.Answer> AddRedeemAsync(Door door, string code, string name, string key, string token, string[]? hermes = null, int? peerPort = null) =>
        AddRedeemAsync(door, code, [Chosen(name, key, token)], hermes, peerPort);

    private static string[] Tried(HermesReportChecks.Answer answer) =>
        [.. JsonDocument.Parse(answer.Body).RootElement.GetProperty("tried").EnumerateArray().Select(e => e.GetString()!)];

    private static string? ProfileOf(HermesReportChecks.Answer answer) =>
        JsonDocument.Parse(answer.Body).RootElement.TryGetProperty("profile", out var profile) ? profile.GetString() : null;

    private static string Command(string body) => WebUtility.HtmlDecode(Regex.Match(body, "data-copy-code=\"([^\"]+)\"").Groups[1].Value);

    private static async Task IssueAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var issued = rig.Backend.IssueAddCode();
        Check(AgentReportRules.WellFormedSetupCode(issued.Code) && rig.Backend.SetupState(issued.Id)?.Phase == AgentSetupPhase.Waiting, "issued with no profile");
        // Its probe says which profiles are here already and how many more fit, so the command lists only the others.
        var probe = await HermesSetupChecks.ProbeAsync(door, issued.Code);
        var offer = JsonDocument.Parse(probe.Body).RootElement;
        Check(probe.Status == HttpStatusCode.OK && offer.GetProperty("added").EnumerateArray().Select(e => e.GetString()).SequenceEqual(["mltest"])
            && offer.GetProperty("room").GetInt32() == MaxProfiles - 1, "the probe's answer: " + probe.Body);
        // A newer code replaces one no command is using; nothing is added yet.
        var newer = rig.Backend.IssueAddCode();
        Check(rig.Backend.SetupState(issued.Id)?.Phase == AgentSetupPhase.Replaced && (await HermesSetupChecks.ProbeAsync(door, issued.Code)).Refused
            && rig.Backend.SetupState(newer.Id)?.Phase == AgentSetupPhase.Waiting && rig.Backend.State.Agents.Select(a => a.Name).SequenceEqual(["mltest"]), "replaced, nothing added");
        // Full: no code.
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [.. Enumerable.Range(0, MaxProfiles).Select(i => new HermesProfileInput("p" + i, "key-" + i + "-0123456789abcdef"))]);
        try { rig.Backend.IssueAddCode(); Check(false, "a code while full"); }
        catch (ArgumentException refused) { Check(refused.Message.Contains("up to " + MaxProfiles, StringComparison.Ordinal), refused.Message); }
        Console.WriteLine("PASS Hermes add code: issued with no profile; its probe names the profiles here and the room left; a newer code replaces it; none while the profiles are full");
    }

    private static async Task RedeemAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        rig.Hermes.Keys[Fresh] = FreshKey;
        rig.Hermes.Keys[Other] = OtherKey;
        var issued = rig.Backend.IssueAddCode();
        var (freshToken, otherToken) = (AgentReportRules.NewToken(), AgentReportRules.NewToken());
        // A reports command's body isn't this code's; a reports code with profiles isn't either.
        Check((await AddRedeemAsync(door, issued.Code, null, token: freshToken)).Refused, "an add code with a token alone");
        var reports = rig.Backend.IssueSetupCode("mltest");
        Check((await AddRedeemAsync(door, reports.Code, Fresh, FreshKey, freshToken)).Refused && !rig.Backend.ReportsState.Single(s => s.Profile == "mltest").On, "a reports code with profiles");
        // One key Hermes refuses at the saved address: neither profile is added, the code waits and says whose, and the
        // address that answered isn't left for another.
        var wrong = await AddRedeemAsync(door, issued.Code, [Chosen(Fresh, FreshKey, freshToken), Chosen(Other, "not-the-key-0123456789", otherToken)], ["hermes-agent:8642"]);
        Check(wrong.Error((HttpStatusCode)422, "hermes_key_rejected") && Tried(wrong).SequenceEqual(["hermes.test:8642"]) && ProfileOf(wrong) == Other, "a refused key: " + wrong);
        var waiting = rig.Backend.SetupState(issued.Id);
        Check(waiting?.Phase == AgentSetupPhase.Waiting && waiting.Problem == "key_rejected" && waiting.Profile == Other
            && rig.Backend.State.Agents.Select(a => a.Name).SequenceEqual(["mltest"]), "still waiting, nothing added");
        // Hermes takes both: they are added at the saved address, and their reports are on with the tokens made where
        // Hermes runs.
        var on = await AddRedeemAsync(door, issued.Code, [Chosen(Fresh, FreshKey, freshToken), Chosen(Other, OtherKey, otherToken)], ["hermes-agent:8642"]);
        Check(on.Status == HttpStatusCode.OK && on.Field("status") == "on" && on.Field("hermes") == "http://hermes.test:8642/", "added: " + on);
        Check(rig.Backend.State.Agents.Select(a => a.Name).SequenceEqual(["mltest", Fresh, Other]) && rig.Backend.State.Agents.Skip(1).All(a => a.HasKey && a.Title == MessageLink.App.Services.Hermes.HermesBackend.DefaultTitle(a.Name))
            && rig.Backend.State.Address == "http://hermes.test:8642/", "both profiles, with no name of their own, and the address kept");
        Check(rig.Backend.ReportsState.Where(s => s.Profile is Fresh or Other).All(s => s.On) && (await door.CheckAsync(freshToken)).Status == HttpStatusCode.NoContent
            && (await door.CheckAsync(otherToken)).Status == HttpStatusCode.NoContent, "their reports on, each with its own token");
        var done = rig.Backend.SetupState(issued.Id);
        Check(done?.Phase == AgentSetupPhase.Done && done.Hermes == "http://hermes.test:8642/" && done.Problem is null && done.Profiles!.SequenceEqual([Fresh, Other]), "done");
        // A lost answer: the same tokens' hashes finish it again, others are told it was used; the keys are never resent
        // to Hermes for that.
        var asked = rig.Hermes.Requests.Count;
        var again = await AddRedeemAsync(door, issued.Code, [Chosen(Other, OtherKey, otherToken), Chosen(Fresh, FreshKey, freshToken)]);
        Check(again.Status == HttpStatusCode.OK && rig.Hermes.Requests.Count == asked, "the same again: " + again);
        Check((await AddRedeemAsync(door, issued.Code, [Chosen(Fresh, FreshKey, freshToken), Chosen(Other, OtherKey, AgentReportRules.NewToken())])).Error(HttpStatusCode.Conflict, "already_used"),
            "another token");
        // A profile Hermes doesn't serve.
        var next = rig.Backend.IssueAddCode();
        var missing = await AddRedeemAsync(door, next.Code, "nothere", "some-key-0123456789abc", AgentReportRules.NewToken());
        Check(missing.Error((HttpStatusCode)422, "hermes_no_profile") && ProfileOf(missing) == "nothere" && rig.Backend.SetupState(next.Id)?.Problem == "no_profile", "not in Hermes: " + missing);
        var logs = rig.AllLogs() + "\n" + door.AllLogs();
        Check(!logs.Contains(FreshKey, StringComparison.Ordinal) && !logs.Contains(OtherKey, StringComparison.Ordinal) && !logs.Contains("not-the-key", StringComparison.Ordinal)
            && logs.Contains("hermes setup outcome=added", StringComparison.Ordinal), "no key in the log");
        Console.WriteLine("PASS Hermes add redemption: the code binds to the profiles its command sends; a key Hermes refuses or a profile it doesn't serve changes nothing and the code waits, naming the profile; taken adds every one and turns each one's reports on; a lost answer finishes without asking Hermes again");
    }

    private static async Task RefusedAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        rig.Hermes.Keys[Fresh] = FreshKey;
        var issued = rig.Backend.IssueAddCode();
        string Agents() => string.Join(",", rig.Backend.State.Agents.Select(a => a.Name));
        var asked = rig.Hermes.Requests.Count;
        // A profile already here: nothing changes, Hermes isn't asked, and the code waits.
        var taken = await AddRedeemAsync(door, issued.Code, [Chosen(Fresh, FreshKey, AgentReportRules.NewToken()), Chosen("mltest", "mltest-key-0123456789ab", AgentReportRules.NewToken())]);
        Check(taken.Error((HttpStatusCode)422, "already_added") && ProfileOf(taken) == "mltest" && Agents() == "mltest"
            && rig.Backend.SetupState(issued.Id) is { Phase: AgentSetupPhase.Waiting, Problem: "already_added" }, "a profile already here: " + taken);
        // A name Hermes wouldn't take, a name twice, a key that can't travel in a header, or no profile at all.
        foreach (var (profiles, what) in new (Dictionary<string, object?>[], string)[]
        {
            ([Chosen("Bad Name", FreshKey, AgentReportRules.NewToken())], "an invalid name"),
            ([Chosen(Fresh, FreshKey, AgentReportRules.NewToken()), Chosen(Fresh, FreshKey, AgentReportRules.NewToken())], "a name twice"),
            ([Chosen(Fresh, "has space in it 0123", AgentReportRules.NewToken())], "a key with a space"),
            ([], "no profile"),
        })
        {
            var refused = await AddRedeemAsync(door, issued.Code, profiles);
            Check((refused.Refused || refused.Status == HttpStatusCode.BadRequest) && Agents() == "mltest" && rig.Backend.SetupState(issued.Id)?.Phase == AgentSetupPhase.Waiting,
                what + ": " + refused);
        }
        // profiles that isn't a list: a bad request, like any other malformed body.
        var notList = await door.SendAsync(HttpMethod.Post, NetworkServer.SetupRedeemPath, issued.Code,
            new ByteArrayContent("{\"address\":\"192.168.1.20:8787\",\"profiles\":\"fresh\"}"u8.ToArray()) { Headers = { ContentType = MediaTypeHeaderValue.Parse("application/json") } });
        Check(notList.Status == HttpStatusCode.BadRequest && Agents() == "mltest" && rig.Backend.SetupState(issued.Id)?.Phase == AgentSetupPhase.Waiting, "profiles not a list: " + notList);
        Check(rig.Hermes.Requests.Count == asked, "Hermes never asked");
        // More than fit: nothing changes.
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [.. Enumerable.Range(0, MaxProfiles - 1).Select(i => new HermesProfileInput("p" + i, "key-" + i + "-0123456789abcdef"))]);
        var beforeFull = rig.Hermes.Requests.Count;
        var full = rig.Backend.IssueAddCode();
        var tooMany = await AddRedeemAsync(door, full.Code, [Chosen(Fresh, FreshKey, AgentReportRules.NewToken()), Chosen(Other, OtherKey, AgentReportRules.NewToken())]);
        Check(tooMany.Error((HttpStatusCode)422, "too_many") && rig.Backend.State.Agents.Count == MaxProfiles - 1
            && rig.Hermes.Requests.Skip(beforeFull).All(r => !r.Path.Contains("/p/" + Fresh + "/", StringComparison.Ordinal) && !r.Path.Contains("/p/" + Other + "/", StringComparison.Ordinal)), "more than fit: " + tooMany);
        Console.WriteLine("PASS Hermes add redemption: a profile already here, an invalid name, a name twice, a key that can't travel, no profile or more than fit change nothing, ask Hermes nothing and leave the code waiting");
    }

    private static async Task AddressesAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        rig.Hermes.Keys[Fresh] = FreshKey;
        // Nothing answers at the address an assistant already uses: no other address is tried, so a slow Hermes never
        // moves every assistant, and their keys.
        rig.Hermes.DownHosts["hermes.test"] = true;
        var issued = rig.Backend.IssueAddCode();
        var held = await AddRedeemAsync(door, issued.Code, Fresh, FreshKey, AgentReportRules.NewToken(), ["hermes-agent:8642"], 9000);
        Check(held.Error((HttpStatusCode)422, "hermes_saved_unreachable") && Tried(held).SequenceEqual(["hermes.test:8642"]) && rig.Backend.State.Address == "http://hermes.test:8642/",
            "the saved address only: " + held);
        // An error there settles it too.
        rig.Hermes.DownHosts.TryRemove("hermes.test", out _);
        foreach (var status in new[] { 500, 503 })
        {
            rig.Hermes.ErrorHosts["hermes.test"] = status;
            var error = await AddRedeemAsync(door, issued.Code, Fresh, FreshKey, AgentReportRules.NewToken(), ["hermes-agent:8642"]);
            Check(error.Error((HttpStatusCode)422, "hermes_error") && Tried(error).SequenceEqual(["hermes.test:8642"]), $"{status} at the saved address: {error}");
        }
        rig.Hermes.ErrorHosts.TryRemove("hermes.test", out _);

        // With no assistant yet, the saved address first, then each address the command names, then the request's own
        // at the port it names.
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", []);
        rig.Hermes.DownHosts["hermes.test"] = true;
        rig.Hermes.DownHosts["hermes-agent"] = true;
        rig.Hermes.DownHosts["127.0.0.1"] = true;
        issued = rig.Backend.IssueAddCode();
        var none = await AddRedeemAsync(door, issued.Code, Fresh, FreshKey, AgentReportRules.NewToken(), ["hermes-agent:8642", "bad host:1", "hermes-agent:8642"], 9000);
        Check(none.Error((HttpStatusCode)422, "hermes_unreachable") && Tried(none).SequenceEqual(["hermes.test:8642", "hermes-agent:8642", "127.0.0.1:9000"]), "nothing answers: " + none);
        Check(rig.Backend.SetupState(issued.Id)?.Problem == "unreachable" && rig.Backend.State.Agents.All(a => a.Name != Fresh), "nothing added");
        // Hermes moved before the first assistant: the first address that takes the key is kept.
        rig.Hermes.DownHosts.TryRemove("hermes-agent", out _);
        var on = await AddRedeemAsync(door, issued.Code, Fresh, FreshKey, AgentReportRules.NewToken(), ["hermes-agent:8642"]);
        Check(on.Status == HttpStatusCode.OK && on.Field("hermes") == "http://hermes-agent:8642/" && rig.Backend.State.Address == "http://hermes-agent:8642/"
            && rig.Backend.State.Agents.Select(a => a.Name).SequenceEqual([Fresh]), "moved to the address that answered");

        // Ten uses that reach Hermes without adding the profile, then the code is spent.
        var next = rig.Backend.IssueAddCode();
        HermesReportChecks.Answer last = default!;
        for (var i = 0; i < HermesAddLimit + 1; i++) last = await AddRedeemAsync(door, next.Code, "next", "next-key-0123456789abc", AgentReportRules.NewToken());
        Check(last.Refused && (await HermesSetupChecks.ProbeAsync(door, next.Code)).Refused, "past the tries: " + last.Status);
        Console.WriteLine("PASS Hermes add redemption: only the address the assistants use while there are any (nothing or an error there settles it); with none, the command's and the request's own too; uses are limited");
    }

    private static async Task PageAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.Keys[Fresh] = FreshKey;
        rig.Hermes.Keys[Other] = OtherKey;
        await using var door = await Door.StartAsync(rig, page: true, container: true);
        var (cookie, form) = await HermesSetupChecks.SignInAsync(door);
        var (_, card) = await HermesReportChecks.GetAsync(door, "/manage/hermes", cookie);
        Check(card.Contains($"href=\"{ServerPage.AddPath}\">Add…</a>", StringComparison.Ordinal) && card.Contains(">Change…</a>", StringComparison.Ordinal), "Add and Change on the card");
        // The form asks for no profile and no name, and presets no system.
        var (_, ask) = await HermesReportChecks.GetAsync(door, ServerPage.AddPath, cookie);
        Check(!ask.Contains("name=\"profile\"", StringComparison.Ordinal) && !ask.Contains("name=\"title\"", StringComparison.Ordinal) && ask.Contains("type=\"password\"", StringComparison.Ordinal)
            && ask.Contains("<legend>What does Hermes run on?</legend>", StringComparison.Ordinal) && !ask.Contains(" checked>", StringComparison.Ordinal)
            && !ask.Contains("mls1_", StringComparison.Ordinal) && ask.Contains("Set up manually instead", StringComparison.Ordinal), "the form: " + ask);
        Dictionary<string, string> Fields(string? system = "unix", string password = HermesReportChecks.Password)
        {
            var fields = new Dictionary<string, string> { ["form"] = form, ["password"] = password };
            if (system is not null) fields["system"] = system;
            return fields;
        }
        door.PageClock.Now += PairingCodes.LongestWait;
        var (unchosen, unchosenBody) = await HermesReportChecks.PostFormAsync(door, ServerPage.AddPath, Fields(system: null), cookie);
        Check(unchosen.StatusCode == HttpStatusCode.BadRequest && unchosenBody.Contains("Choose what Hermes runs on.", StringComparison.Ordinal) && !unchosenBody.Contains("mls1_", StringComparison.Ordinal),
            "no system chosen, no command");
        door.PageClock.Now += PairingCodes.LongestWait;
        var (wrong, wrongBody) = await HermesReportChecks.PostFormAsync(door, ServerPage.AddPath, Fields(password: "nope"), cookie);
        Check(wrong.StatusCode == HttpStatusCode.Unauthorized && !wrongBody.Contains("mls1_", StringComparison.Ordinal), "a wrong password shows no command");
        door.PageClock.Now += PairingCodes.LongestWait;
        var (shown, body) = await HermesReportChecks.PostFormAsync(door, ServerPage.AddPath, Fields(), cookie);
        var command = Command(body);
        var id = Regex.Match(body, "data-watch=\"[^\"]*\\?id=([0-9a-f]{8})\"").Groups[1].Value;
        var code = Regex.Match(command, "MLSETUP=(mls1_[A-Za-z0-9_-]{43}) ").Groups[1].Value;
        Check(shown.StatusCode == HttpStatusCode.OK && shown.Headers.CacheControl?.NoStore == true && id.Length == 8 && code.Length == 48, "the command page");
        Check(command.Contains($"sh \"$f\" --port {door.Host.Port} --add {door.Host.Fingerprint} messages-server:{door.Host.Port} 127.0.0.1:{door.Host.Port}'", StringComparison.Ordinal),
            "the installer's arguments, with --add and no profile: " + command);
        Check(body.Contains(ServerPage.SetupScript, StringComparison.Ordinal) && body.Contains("adds the ones you choose. Each gets an API key if it doesn&#39;t have one", StringComparison.Ordinal),
            "the page's words and script");
        // The server reaches Hermes for an add, which WSL's default networking blocks from outside it.
        Check(body.Contains("run this in a WSL terminal. In WSL, turn on mirrored networking: in WSL Settings, under Networking, choose Mirrored.</p>", StringComparison.Ordinal), "WSL's words for an add");
        async Task<JsonElement> Watch() => JsonDocument.Parse((await HermesReportChecks.GetAsync(door, $"{ServerPage.AddWatchPath}?id={id}", cookie)).Body).RootElement;
        Check((await Watch()).GetProperty("state").GetString() == "waiting", "waiting");
        var refused = await AddRedeemAsync(door, code, [Chosen(Fresh, FreshKey, AgentReportRules.NewToken()), Chosen(Other, "not-the-key-0123456789", AgentReportRules.NewToken())]);
        var problem = await Watch();
        Check(refused.Status == (HttpStatusCode)422 && problem.GetProperty("state").GetString() == "waiting"
            && problem.GetProperty("problem").GetString()!.Contains("didn't accept Other's API key", StringComparison.Ordinal), "waiting, with why: " + problem);
        Check((await AddRedeemAsync(door, code, [Chosen(Fresh, FreshKey, AgentReportRules.NewToken()), Chosen(Other, OtherKey, AgentReportRules.NewToken())])).Status == HttpStatusCode.OK, "redeemed");
        var done = await Watch();
        Check(done.GetProperty("state").GetString() == "done" && done.GetProperty("title").GetString() == "Added"
            && done.GetProperty("under").GetString() == "Fresh and Other are ready in Message Link and can message you first. This server reaches Hermes at hermes.test:8642.", "done: " + done);
        (_, card) = await HermesReportChecks.GetAsync(door, "/manage/hermes", cookie);
        Check(card.Contains(">Fresh", StringComparison.Ordinal) && card.Contains(">Other", StringComparison.Ordinal), "the new assistants on the card");
        // Change assistants saved from a form drawn before they were added (its only line mltest's): they had no line
        // on it, so they stay.
        door.PageClock.Now += PairingCodes.LongestWait;
        var (stale, _) = await HermesReportChecks.PostFormAsync(door, "/hermes",
            new() { ["form"] = form, ["address"] = "http://hermes.test:8642", ["name-0"] = "mltest", ["key-0"] = "", ["title-0"] = "", ["password"] = HermesReportChecks.Password }, cookie);
        Check(stale.StatusCode == HttpStatusCode.SeeOther && rig.Backend.State.Agents.Select(a => a.Name).SequenceEqual(["mltest", Fresh, Other])
            && rig.Backend.ReportsState.Single(s => s.Profile == Fresh).On, "an older form keeps assistants added since: " + string.Join(", ", rig.Backend.State.Agents.Select(a => a.Name)));
        foreach (var path in new[] { "/", "/manage/hermes", ServerPage.AddPath, "/hermes", "/log", $"{ServerPage.AddWatchPath}?id={id}" })
        {
            var page = (await HermesReportChecks.GetAsync(door, path, cookie)).Body;
            Check(!page.Contains("mls1_", StringComparison.Ordinal) && !page.Contains(FreshKey, StringComparison.Ordinal), "a code or key on " + path);
        }

        // The Windows server: the form presets no system either; Windows gets PowerShell with --add.
        await using var desktop = await Door.StartAsync(rig, page: true, desktop: true);
        var (desktopCookie, desktopForm) = await HermesSetupChecks.SignInAsync(desktop);
        var (_, desktopAsk) = await HermesReportChecks.GetAsync(desktop, ServerPage.AddPath, desktopCookie);
        Check(desktopAsk.Contains("<legend>What does Hermes run on?</legend><label><input type=\"radio\" name=\"system\" value=\"windows\" required> Windows</label>", StringComparison.Ordinal)
            && !desktopAsk.Contains("name=\"system\" value=\"windows\" required checked", StringComparison.Ordinal), "the Windows server's form presets nothing");
        desktop.PageClock.Now += PairingCodes.LongestWait;
        var (desktopUnchosen, _) = await HermesReportChecks.PostFormAsync(desktop, ServerPage.AddPath, new() { ["form"] = desktopForm, ["password"] = HermesReportChecks.Password }, desktopCookie);
        Check(desktopUnchosen.StatusCode == HttpStatusCode.BadRequest, "no system chosen on the Windows server");
        desktop.PageClock.Now += PairingCodes.LongestWait;
        var (_, windowsBody) = await HermesReportChecks.PostFormAsync(desktop, ServerPage.AddPath,
            new() { ["form"] = desktopForm, ["system"] = "windows", ["password"] = HermesReportChecks.Password }, desktopCookie);
        var windows = Command(windowsBody);
        Check(windows.StartsWith("$env:MLSETUP='mls1_", StringComparison.Ordinal) && windows.Contains($"@a --add {desktop.Host.Fingerprint} 127.0.0.1:{desktop.Host.Port}", StringComparison.Ordinal),
            "the Windows command: " + windows);
        // WSL or Docker Desktop on this PC: sh with --add, at the loopback and host.docker.internal.
        desktop.PageClock.Now += PairingCodes.LongestWait;
        var (_, wslBody) = await HermesReportChecks.PostFormAsync(desktop, ServerPage.AddPath,
            new() { ["form"] = desktopForm, ["where"] = "pc", ["system"] = "unix", ["password"] = HermesReportChecks.Password }, desktopCookie);
        var wsl = Command(wslBody);
        Check(wsl.EndsWith($"sh \"$f\" --add {desktop.Host.Fingerprint} 127.0.0.1:{desktop.Host.Port} host.docker.internal:{desktop.Host.Port}'", StringComparison.Ordinal)
            && wslBody.Contains("choose Mirrored.</p>", StringComparison.Ordinal), "sh with --add on this PC: " + wsl);
        // Hermes on Windows with the Linux server: PowerShell with --add at the address the assistants use and the
        // page's, never the container name.
        door.PageClock.Now += PairingCodes.LongestWait;
        var (_, linuxWindowsBody) = await HermesReportChecks.PostFormAsync(door, ServerPage.AddPath, Fields(system: "windows"), cookie);
        var linuxWindows = Command(linuxWindowsBody);
        Check(linuxWindows.StartsWith("$env:MLSETUP='mls1_", StringComparison.Ordinal) && linuxWindows.Contains($"--add {door.Host.Fingerprint} 192.168.1.20:8787 127.0.0.1:{door.Host.Port} }}", StringComparison.Ordinal)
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
            new() { ["form"] = tailnetForm, ["where"] = "other", ["system"] = "unix", ["password"] = HermesReportChecks.Password }, tailnetCookie);
        Check(staleBody.Contains("Turn on Tailscale for this PC first.", StringComparison.Ordinal) && !staleBody.Contains("data-copy-code=\"", StringComparison.Ordinal), "a stale Another computer");
        board.Set(running);
        var (_, elsewhereBody) = await HermesReportChecks.PostFormAsync(tailnetDesktop, ServerPage.AddPath,
            new() { ["form"] = tailnetForm, ["where"] = "other", ["system"] = "unix", ["password"] = HermesReportChecks.Password }, tailnetCookie);
        var elsewhere = Command(elsewhereBody);
        Check(elsewhere.StartsWith("MLSETUP=mls1_", StringComparison.Ordinal) && elsewhere.Contains("https://100.64.0.5:8787" + NetworkServer.SetupShellPath, StringComparison.Ordinal)
            && elsewhere.EndsWith($"--add {tailnetDesktop.Host.Fingerprint} 100.64.0.5:8787 messages-pc.tail1234.ts.net:8787'", StringComparison.Ordinal) && !elsewhere.Contains("--port", StringComparison.Ordinal)
            && elsewhereBody.Contains("Run this on the computer that runs Hermes.", StringComparison.Ordinal) && elsewhereBody.Contains("choose Mirrored.</p>", StringComparison.Ordinal),
            "the command for another computer: " + elsewhere);
        // Hermes on Windows on another computer: PowerShell, downloading from this PC's tailnet address and given both.
        tailnetDesktop.PageClock.Now += PairingCodes.LongestWait;
        var (_, otherWindowsBody) = await HermesReportChecks.PostFormAsync(tailnetDesktop, ServerPage.AddPath,
            new() { ["form"] = tailnetForm, ["where"] = "other", ["system"] = "windows", ["password"] = HermesReportChecks.Password }, tailnetCookie);
        var otherWindows = Command(otherWindowsBody);
        Check(otherWindows.StartsWith("$env:MLSETUP='mls1_", StringComparison.Ordinal) && otherWindows.Contains("'https://100.64.0.5:8787" + NetworkServer.SetupPythonPath + "'", StringComparison.Ordinal)
            && otherWindows.Contains($"--add {tailnetDesktop.Host.Fingerprint} 100.64.0.5:8787 messages-pc.tail1234.ts.net:8787 }}", StringComparison.Ordinal)
            && otherWindowsBody.Contains("<p>Run this in PowerShell on the computer that runs Hermes.</p>", StringComparison.Ordinal), "PowerShell for another computer: " + otherWindows);
        // A tagged door takes no setup through it, so Another computer isn't offered.
        board.Set(running! with { Tagged = true });
        Check((await HermesReportChecks.GetAsync(tailnetDesktop, ServerPage.AddPath, tailnetCookie)).Body.Contains("value=\"other\" disabled>", StringComparison.Ordinal), "Another computer on a tagged door");
        Console.WriteLine("PASS Hermes add page: Add asks for no profile or name and presets no system, showing no command until one is chosen; shows one command with --add, watches it by its id (waiting with whose problem, then every assistant added); never a code or key on a page; PowerShell on the Windows server, or the shell or PowerShell command at its tailnet address for another computer, with WSL's mirrored networking named for sh");
    }
}
