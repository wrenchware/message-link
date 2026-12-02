using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MessageLink.Server.Network;

// The Hermes page's Stop line and Connect Hermes, on the page as a signed-in browser gets it. Stop shows only while a
// run is open, sends exactly the run it showed, says Stopping… until Hermes ends the run and then the thread says the
// person stopped it. Connect Hermes walks from nothing to an assistant by the server's kind, and its downloads are the
// code page's zips.
internal static partial class HermesReportChecks
{
    private static async Task StopLineAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig, page: true);
        door.PageClock.Now += PairingCodes.LongestWait;
        var (signed, _) = await PostFormAsync(door, "/login", new() { ["password"] = Password }, null);
        var cookie = CookieOf(signed) ?? throw new Exception("No cookie: " + signed.StatusCode);
        var (_, home) = await GetAsync(door, "/", cookie);
        var form = Regex.Match(home, "name=\"form\" value=\"([^\"]+)\"").Groups[1].Value;

        var (_, card) = await GetAsync(door, "/manage/hermes", cookie);
        Check(!card.Contains("Working on a reply", StringComparison.Ordinal) && !card.Contains(ServerPage.StopPath, StringComparison.Ordinal), "no line while nothing is open");

        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Runs.HoldStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Backend.SendTextAsync(Chat, "a long one");
        await Until(async () => (await rig.Backend.RepliesAsync()).Count == 1, "the run open");
        var run = rig.Hermes.Runs.Last!.Id;
        (_, card) = await GetAsync(door, "/manage/hermes", cookie);
        Check(Regex.IsMatch(card, "<div class=\"row sub\"><div class=\"g\">Working on a reply<small>Since (\\w{3} \\d{1,2}, )?\\d{1,2}:\\d\\d( ?[AP]M)?\\.</small></div><form method=\"post\" action=\"/hermes/stop\">"),
            "Working on a reply, since when, and Stop: " + Regex.Match(card, "Working on a reply.{0,300}").Value);
        Check(card.Contains("name=\"run\" value=\"" + run + "\"", StringComparison.Ordinal) && card.Contains(">Stop</button>", StringComparison.Ordinal), "the form names the run shown");
        Check(card.Contains("http-equiv=\"refresh\" content=\"5", StringComparison.Ordinal) || card.Contains("content=\"5;", StringComparison.Ordinal), "the page looks again while it works");

        // A page older than the reply, or a run of another profile: nothing stopped.
        var (stale, _) = await PostFormAsync(door, ServerPage.StopPath, new() { ["form"] = form, ["profile"] = "mltest", ["run"] = "run_" + new string('0', 32) }, cookie);
        Check(stale.StatusCode == HttpStatusCode.SeeOther && rig.Hermes.Runs.Last!.StopsAsked == 0, "a stale run stops nothing");
        Check((await PostFormAsync(door, ServerPage.StopPath, new() { ["profile"] = "mltest", ["run"] = run }, cookie)).Response.StatusCode == HttpStatusCode.Forbidden
            && rig.Hermes.Runs.Last!.StopsAsked == 0, "without the page's form token, nothing");

        var (stopped, _) = await PostFormAsync(door, ServerPage.StopPath, new() { ["form"] = form, ["profile"] = "mltest", ["run"] = run }, cookie);
        Check(stopped.StatusCode == HttpStatusCode.SeeOther && stopped.Headers.Location?.OriginalString == "/manage/hermes" && rig.Hermes.Runs.Last!.StopsAsked == 1, "asked, no confirmation");
        (_, card) = await GetAsync(door, "/manage/hermes", cookie);
        Check(card.Contains("<div class=\"g\">Stopping…<small>Since ", StringComparison.Ordinal) && !card.Contains(">Stop</button>", StringComparison.Ordinal), "Stopping… until Hermes says so");
        rig.Hermes.Runs.HoldStop.SetResult();
        await Until(async () => (await rig.MessagesAsync()).LastOrDefault()?.Text == "You stopped this reply.", "the thread says the person stopped it");
        (_, card) = await GetAsync(door, "/manage/hermes", cookie);
        Check(!card.Contains("Stopping…", StringComparison.Ordinal) && !card.Contains("Working on a reply", StringComparison.Ordinal), "the line gone once it ended");
        rig.Hermes.HoldBeforeEnd.SetResult();

        // Hermes can't be asked: said on the page, and the line stays.
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Backend.SendTextAsync(Chat, "another");
        await Until(async () => (await rig.Backend.RepliesAsync()).Count == 1, "the second run open");
        rig.Hermes.DownHosts["hermes.test"] = true;
        var (failed, _) = await PostFormAsync(door, ServerPage.StopPath, new() { ["form"] = form, ["profile"] = "mltest", ["run"] = rig.Hermes.Runs.Last!.Id }, cookie);
        Check(failed.Headers.Location?.OriginalString == "/manage/hermes?done=stop_failed", "sent back with what happened");
        (_, card) = await GetAsync(door, "/manage/hermes?done=stop_failed", cookie);
        Check(card.Contains("Hermes isn't reachable, so the reply wasn't stopped. Try again.", StringComparison.Ordinal) || card.Contains("Hermes isn&#39;t reachable, so the reply wasn&#39;t stopped. Try again.", StringComparison.Ordinal),
            "said on the page");
        Check(card.Contains("Working on a reply", StringComparison.Ordinal), "the line stays");
        rig.Hermes.DownHosts.Clear();
        rig.Hermes.HoldBeforeEnd.SetResult();
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
        {
            Directory.CreateDirectory(dump);
            File.WriteAllText(Path.Combine(dump, "hermes-working.html"), card);
        }
        Console.WriteLine("PASS Hermes page: Working on a reply with Stop only while a run is open; Stop sends exactly that run, Stopping… until Hermes ends it, then the thread says the person stopped it; a stale run or no form token stops nothing; Hermes unreachable is said");
    }

    private static async Task ConnectPageAsync()
    {
        foreach (var desktop in new[] { false, true })
        {
            await using var rig = await Rig.StartAsync();
            await using var door = await Door.StartAsync(rig, page: true, desktop: desktop);
            door.PageClock.Now += PairingCodes.LongestWait;
            var (signed, _) = await PostFormAsync(door, "/login", new() { ["password"] = Password }, null);
            var cookie = CookieOf(signed) ?? throw new Exception("No cookie: " + signed.StatusCode);
            var (_, card) = await GetAsync(door, "/manage/hermes", cookie);
            Check(Regex.IsMatch(card, "<div class=\"box settings\">.*Connect Hermes step by step.*href=\"/hermes/connect\">Steps…</a>", RegexOptions.Singleline), "linked from the settings box");
            var (got, page) = await GetAsync(door, ServerPage.ConnectPath, cookie);
            Check(got.StatusCode == HttpStatusCode.OK && page.Contains("Connect Hermes</title>", StringComparison.Ordinal), "the page: " + got.StatusCode);
            Check(new[] { "1. Install Hermes Agent", "2. Choose where Hermes runs", "3. Add the assistant", "4. Set up manually" }.All(step => page.Contains(step, StringComparison.Ordinal)), "its four steps");
            Check(page.Contains("href=\"https://hermes-agent.nousresearch.com/docs/getting-started/installation\" target=\"_blank\" rel=\"noopener noreferrer\">Learn more</a>", StringComparison.Ordinal),
                "Learn more: Hermes's install docs");
            Check(desktop
                ? page.Contains("On this PC, nothing more is needed.", StringComparison.Ordinal) && !page.Contains("Docker", StringComparison.Ordinal)
                : page.Contains("one Docker network", StringComparison.Ordinal) && !page.Contains("Tailscale", StringComparison.Ordinal), "the steps for the server's kind");
            Check(Regex.IsMatch(page, "<details class=\"how\"><summary>4\\. Set up manually"), "Set up manually folded");
            // Every link on it goes somewhere the page serves, and the downloads are the code page's own zips.
            foreach (var href in Regex.Matches(page, "href=\"(/[^\"]*)\"").Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).Where(h => !h.StartsWith("/assets", StringComparison.Ordinal)).Distinct())
            {
                var (linked, _) = await GetAsync(door, href, cookie);
                Check(linked.StatusCode == HttpStatusCode.OK, href + " answered " + linked.StatusCode);
            }
            using (var plugin = new HttpRequestMessage(HttpMethod.Get, ServerPage.PluginPath))
            {
                plugin.Headers.Add("Cookie", cookie);
                var bytes = await (await door.Client.SendAsync(plugin)).Content.ReadAsByteArrayAsync();
                Check(bytes.SequenceEqual(ServerPage.PluginZip()) && page.Contains("href=\"" + ServerPage.PluginPath + "\" download>", StringComparison.Ordinal), "the plugin's zip");
            }
            Check(page.Contains("href=\"" + ServerPage.ReportScriptPath + "\" download>", StringComparison.Ordinal), "ml-report's zip");
            if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
            {
                Directory.CreateDirectory(dump);
                File.WriteAllText(Path.Combine(dump, desktop ? "hermes-connect-windows.html" : "hermes-connect-linux.html"), page);
            }
        }
        Console.WriteLine("PASS Hermes page: Connect Hermes walks from installing Hermes to an assistant by the server's kind, every link served, its downloads the code page's zips");
    }
}
