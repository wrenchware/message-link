using System.Runtime.CompilerServices;
using MessageLink.Server.Network;

// The page's certificate and sign-in scope: the sign-in's cookie is a __Host- one, and Remote access offers the page on
// the server's Tailscale name with Tailscale's certificate (the door's 443, TailnetDoorChecks) once the tailnet gives
// one and the devices of the server's owner may reach it, or says how to turn that on. With no listener
// (PageGrantsChecks.Bench).
internal static class ServerPageCertificateChecks
{
    private const string Password = "correct horse battery";
    private const string Name = "messages-server.tail1234.ts.net";

    public static async Task RunAsync()
    {
        await CookieAsync();
        await SecureAddressAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerPageCertificateChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // A __Host- cookie is taken by a browser only from HTTPS, with path / and no Domain, so no site on a sibling name
    // can plant or replace it.
    private static async Task CookieAsync()
    {
        await using var bench = await PageGrantsChecks.Bench.StartAsync(Password);
        bench.Clock.Now += PairingCodes.LongestWait;
        var signedIn = await bench.SendAsync("/login", form: new Dictionary<string, string> { ["password"] = Password });
        var set = signedIn.Cookies.Single();
        Check(ServerPage.CookieName.StartsWith("__Host-", StringComparison.Ordinal) && set.StartsWith(ServerPage.CookieName + "=", StringComparison.Ordinal)
            && set.Contains("path=/;", StringComparison.OrdinalIgnoreCase) && set.Contains("secure", StringComparison.OrdinalIgnoreCase) && !set.Contains("domain=", StringComparison.OrdinalIgnoreCase),
            "the sign-in's cookie is not a __Host- one: " + set);
        // A cookie under the earlier name signs nothing in.
        var value = set[(set.IndexOf('=') + 1)..set.IndexOf(';')];
        Check((await bench.SendAsync("/", "messages-server=" + value)).Location == "/login", "the earlier cookie name still signs in");
        Console.WriteLine("PASS The page's sign-in cookie is a __Host- one (HTTPS only, path /, no Domain), and the earlier name signs nothing in");
    }

    private static TailnetView View(string? https, string pageRules = "yours") =>
        new("Running", Name: "messages-server", DnsName: Name + ".", Address: "100.64.0.10", Owner: "you@example.com", Expiry: "off", Lock: "off", Rules: "yours",
            Https: https, PageRules: pageRules);

    // Remote access: the secure address once the tailnet gives a certificate and the devices of the server's owner may
    // reach 443; how to turn certificates on when it doesn't, as an optional step and never a warning; the port to add
    // when the rules keep 443 closed; nothing while the door hasn't said.
    private static async Task SecureAddressAsync()
    {
        var board = new TailnetBoard(true);
        await using var bench = await PageGrantsChecks.Bench.StartAsync(Password, tailnet: board, tailscale: true);
        var (cookie, _) = await bench.SignedInAsync();
        async Task<string> Card(TailnetView view)
        {
            board.Set(view);
            return (await bench.SendAsync("/manage/tailscale", cookie)).Body;
        }
        var on = await Card(View("on"));
        Check(on.Contains("Secure address", StringComparison.Ordinal) && on.Contains($"href=\"https://{Name}/\"", StringComparison.Ordinal)
            && !on.Contains("Open this page without a warning", StringComparison.Ordinal), "the secure address with a certificate");
        var off = await Card(View("off"));
        Check(!off.Contains("Secure address", StringComparison.Ordinal) && off.Contains("Open this page without a warning", StringComparison.Ordinal)
            && off.Contains("href=\"https://login.tailscale.com/admin/dns\"", StringComparison.Ordinal) && off.Contains("public certificate logs", StringComparison.Ordinal)
            && off.Contains(">Optional<", StringComparison.Ordinal), "the step to turn certificates on");
        Check(!off.Contains("<span class=\"v warn\">Optional", StringComparison.Ordinal), "the optional step is drawn as a warning");
        var closed = await Card(View("on", pageRules: "none"));
        Check(!closed.Contains("Secure address", StringComparison.Ordinal) && closed.Contains("Let your browser reach the secure address", StringComparison.Ordinal), "443 closed by the rules");
        // Fix it for me opens 443 too, so it is offered when that is all that is left, and not when nothing is.
        Check(closed.Contains("<h2>Fix it for me</h2>", StringComparison.Ordinal) && !on.Contains("<h2>Fix it for me</h2>", StringComparison.Ordinal), "Fix it for me with only 443 closed");
        // MESSAGELINK_PAGE_DUMP=<folder> keeps the card with the secure address, and with the step to turn certificates
        // on, to look at.
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
            foreach (var (file, html) in new[] { ("remote-access-secure.html", on), ("remote-access-no-certificate.html", off) }) File.WriteAllText(Path.Combine(dump, file), html);
        var unknown = await Card(View(null));
        Check(!unknown.Contains("Secure address", StringComparison.Ordinal) && !unknown.Contains("Open this page without a warning", StringComparison.Ordinal), "a door that hasn't said");
        Console.WriteLine("PASS Remote access offers the page's secure address once Tailscale gives the server a certificate and your devices may reach it, says how to turn certificates on as an optional step, and names the port the rules keep closed");
    }
}
