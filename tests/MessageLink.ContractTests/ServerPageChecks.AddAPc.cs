using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Server.Network;
using ServerPage = MessageLink.Server.Network.ServerPage;
using MessageLink.App.Services.Move;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// Add a PC, in setup and from the Overview: one screen that leads with the PC asking to join (install, connect with
// this server's address, approve here), and keeps the join line as a fallback folded under the steps, behind the
// password every time.
internal static partial class ServerPageChecks
{
    private static async Task AddAPcAsync()
    {
        await using var site = await Site.StartAsync(Password);
        var (cookie, token) = await SignedInAsync(site);
        var address = $"127.0.0.1:{site.Host.Port}";
        static string Fallback(string page) => Regex.Match(page, "<details class=\"fallback\".*?</details>\\s*</section>", RegexOptions.Singleline).Value;
        static string Nav(string page) => Regex.Match(page, "<nav class=\"steps\">.*?</nav>", RegexOptions.Singleline).Value;

        // The steps, the same from the Overview and in setup: install with the website's downloads, connect with this
        // server's address to copy, approve here. The line is folded away and asks for the password; nothing is made yet.
        var codes = site.Lines.Count("^server pairing code=");
        var (_, overview) = await site.GetAsync("/pair", cookie);
        var (_, step) = await site.GetAsync("/welcome?step=pc", cookie);
        foreach (var page in new[] { overview, step })
        {
            Check(page.Contains("<h2>Add a PC</h2>", StringComparison.Ordinal) && page.Contains("Message Link on a Windows PC asks this server to join, and you approve it here.", StringComparison.Ordinal), "the screen's heading");
            var steps = Regex.Matches(page, "<li><span class=\"num\">(\\d)</span><span class=\"grow\"><strong>([^<]+)</strong>").Select(match => match.Groups[1].Value + " " + match.Groups[2].Value).ToArray();
            Check(steps.SequenceEqual(["1 Install Message Link on the PC", "2 Connect from the PC", "3 Approve it here"]), string.Join(" / ", steps));
            Check(page.Contains($"href=\"{JoinLink.Downloads}\" target=\"_blank\" rel=\"noopener noreferrer\">Get Message Link for Windows</a>", StringComparison.Ordinal), "the download link");
            Check(page.Contains("choose <strong>Connect to a Message Link Server</strong>, or open <span class=\"path\"><b>Settings</b><i>›</i><b>Connections</b><i>›</i><b>Message Link Server</b></span>", StringComparison.Ordinal)
                && !page.Contains("→", StringComparison.Ordinal), "the PC's way in, drawn as a path");
            Check(page.Contains($"<div class=\"copybox\"><span class=\"copy\">{address}</span><button type=\"button\" class=\"quiet small\" data-copy-code=\"{address}\">Copy</button></div>", StringComparison.Ordinal), "the address to copy");
            Check(WebUtility.HtmlDecode(page).Contains("The PC's request shows on this page with a code. Approve it if the code matches the one on the PC, then type the finish code it gives you into the PC.", StringComparison.Ordinal), "step 3");
            var fallback = Fallback(page);
            Check(fallback.StartsWith("<details class=\"fallback\"><summary>Use a join line instead</summary>", StringComparison.Ordinal) && fallback.Contains("Enter your server password.", StringComparison.Ordinal)
                && fallback.Contains("type=\"password\"", StringComparison.Ordinal) && !fallback.Contains("autofocus", StringComparison.Ordinal) && fallback.Contains(">Show the line</button>", StringComparison.Ordinal)
                && !page.Contains("class=\"cancel\"", StringComparison.Ordinal), "the folded join line: " + fallback);
        }
        Check(overview.Contains("<a href=\"/\">Back to Overview</a>", StringComparison.Ordinal) && !overview.Contains("nav class=\"steps\"", StringComparison.Ordinal), "the Overview's way back");
        Check(Nav(step) is var stepNav && stepNav.Contains("href=\"/welcome?step=phone\">Back</a>", StringComparison.Ordinal) && stepNav.Contains(">Skip for now</a>", StringComparison.Ordinal)
            && !stepNav.Contains(">Next</a>", StringComparison.Ordinal), "setup's way on before a PC joined: " + Nav(step));
        Check(site.Lines.Count("^server pairing code=") == codes, "a code was made before the password");

        // A wrong password keeps the screen, the fold open, and says why.
        site.Clock.Now += PairingCodes.LongestWait;
        var (wrong, wrongPage) = await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = "not the password", ["from"] = "welcome" }, cookie);
        Check(wrong.StatusCode == HttpStatusCode.Unauthorized && wrongPage.Contains("<h2>Add a PC</h2>", StringComparison.Ordinal) && Fallback(wrongPage).StartsWith("<details class=\"fallback\" open>", StringComparison.Ordinal)
            && WebUtility.HtmlDecode(Fallback(wrongPage)).Contains("That isn't the server password.", StringComparison.Ordinal) && Fallback(wrongPage).Contains("autofocus", StringComparison.Ordinal)
            && site.Lines.Count("^server pairing code=") == codes && Nav(wrongPage).Contains(">Skip for now</a>", StringComparison.Ordinal), "a wrong password: " + Fallback(wrongPage));

        // The right one shows the line in place, to copy, with how long it works, where it goes and the whole
        // fingerprint; the three apart under a further fold. Setup then offers Next.
        site.Clock.Now += PairingCodes.LongestWait;
        var (right, rightPage) = await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = Password, ["from"] = "welcome" }, cookie);
        var shown = Fallback(rightPage);
        var line = WebUtility.HtmlDecode(Regex.Match(shown, "<div class=\"copybox line\"><span class=\"copy\">([^<]+)</span>").Groups[1].Value);
        Check(right.StatusCode == HttpStatusCode.OK && shown.StartsWith("<details class=\"fallback\" open>", StringComparison.Ordinal) && ServerSetup.Pasted(line) is { } pasted
            && pasted.Address == address && pasted.Fingerprint == site.Host.Fingerprint && site.Host.Pairing.Take(pasted.Code) is not null, "the line: " + shown);
        Check(shown.Contains($"data-copy-code=\"{WebUtility.HtmlEncode(line)}\">Copy</button>", StringComparison.Ordinal) && shown.Contains($"It works once, for the next {(int)PairingCodes.Lifetime.TotalMinutes} minutes.", StringComparison.Ordinal)
            && shown.Contains("Paste it into Address on the PC.", StringComparison.Ordinal) && shown.Contains("Check that the fingerprint it shows is this one:", StringComparison.Ordinal)
            && shown.Contains("<p class=\"copy block\">" + site.Host.Fingerprint + "</p>", StringComparison.Ordinal) && !shown.Contains("type=\"password\"", StringComparison.Ordinal), "around the line: " + shown);
        Check(Regex.Match(shown, "<details><summary>Enter it by hand instead</summary><dl>.*?</dl></details>", RegexOptions.Singleline).Value is { Length: > 0 } byHand
            && byHand.Contains("<dt>Pairing code</dt><dd class=\"copy large\">", StringComparison.Ordinal) && byHand.Contains($"<dd class=\"copy\">{address}</dd>", StringComparison.Ordinal)
            && byHand.Contains(site.Host.Fingerprint, StringComparison.Ordinal), "the three by hand: " + shown);
        Check(Nav(rightPage).Contains("href=\"/welcome?step=phone\">Back</a>", StringComparison.Ordinal) && Nav(rightPage).Contains(">Next</a>", StringComparison.Ordinal), "setup's way on once a line was shown: " + Nav(rightPage));
        // Not from setup, the same screen ends at the Overview.
        site.Clock.Now += PairingCodes.LongestWait;
        var (_, plainPage) = await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = Password }, cookie);
        Check(Fallback(plainPage).Contains("<div class=\"copybox line\">", StringComparison.Ordinal) && plainPage.Contains("<a href=\"/\">Back to Overview</a>", StringComparison.Ordinal)
            && !plainPage.Contains("nav class=\"steps\"", StringComparison.Ordinal), "the line from the Overview");

        // A PC asking to join while the step is open: the page's own request box is there to show it.
        var socket = new Uri($"wss://127.0.0.1:{site.Host.Port}{NetworkEndpoint.Target}");
        var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asking = NetworkEndpoint.JoinAsync(socket, "Office PC", "0.0.0-test", shownCode => code.TrySetResult(shownCode), finishCode: (_, _) => Task.FromResult<string?>(null));
        var askedCode = await Within(code.Task);
        await Until(() => site.Host.Joins.Waiting().Count > 0, "the request to reach the page");
        var (_, open) = await site.GetAsync("/welcome?step=pc", cookie);
        var (_, watchBody) = await site.GetAsync(ServerPage.JoinWatchPath, cookie);
        using (var watched = JsonDocument.Parse(watchBody))
            Check(open.Contains("<div id=\"join-ask\" class=\"box\" hidden></div><script>", StringComparison.Ordinal) && open.Contains("<h2>Add a PC</h2>", StringComparison.Ordinal)
                && watched.RootElement.GetProperty("asking").EnumerateArray().Single().GetProperty("code").GetString() == askedCode
                && !open.Replace(ServerPage.JoinScript, "", StringComparison.Ordinal).Contains("/joins/approve?id=", StringComparison.Ordinal), "the request box on the open step");
        // Turned away here, the PC stops asking.
        await site.PostAsync("/joins/deny", new Dictionary<string, string> { ["form"] = token, ["id"] = site.Host.Joins.Waiting().Single().Id }, cookie);
        await Within(Task.WhenAny(asking));
        Check(asking.IsFaulted && site.Host.Joins.Waiting().Count == 0, "the PC was not turned away");

        // MESSAGELINK_PAGE_DUMP=<folder> keeps the screens, to look at.
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
        {
            Directory.CreateDirectory(dump);
            File.WriteAllText(Path.Combine(dump, "pc-steps.html"), step);
            File.WriteAllText(Path.Combine(dump, "pc-line.html"), rightPage);
            File.WriteAllText(Path.Combine(dump, "pc-asking.html"), open);
        }
        Console.WriteLine("PASS Add a PC leads with asking to join: install, this server's address to copy, approve here; the join line folded under them asks for the password, keeps the screen when wrong and shows the line, the fingerprint and the three in place; setup ends at Back and Skip for now until a line is shown, the Overview at Back to Overview, and the page's request box shows a PC asking");
    }
}
