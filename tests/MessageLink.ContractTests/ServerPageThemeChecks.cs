using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using MessageLink.Server.Network;

// The server page's light and dark (ServerPage.Theme.cs): the browser's own setting unless About's Theme line chose for
// that browser, with no listener (PageGrantsChecks.Bench).
internal static class ServerPageThemeChecks
{
    private const string Password = "correct horse battery";

    public static async Task RunAsync()
    {
        Colors();
        await ChoiceAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerPageThemeChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string Constant(string name) =>
        (string)typeof(ServerPage).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // Every colour the dark set gives a value of its own, the light set gives again, and the light set is applied under
    // the browser's light setting unless the browser chose dark, and always when it chose light.
    private static void Colors()
    {
        static HashSet<string> Names(string block) => Regex.Matches(block, "(--[a-z-]+):([^;}]+)").Where(match => !match.Groups[2].Value.StartsWith("var(", StringComparison.Ordinal))
            .Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var style = Constant("Style");
        var dark = Names(Regex.Match(style, @"^html{[^}]*}").Value);
        dark.UnionWith(Names(Regex.Match(Constant("BackupBrowseStyle"), @"^html{[^}]*}").Value));
        var light = Names(Constant("LightColors"));
        Check(dark.Count > 30 && dark.SetEquals(light), "the light set differs: " + string.Join(",", dark.Except(light).Concat(light.Except(dark).Select(name => "+" + name))));
        var theme = Constant("ThemeStyle");
        Check(theme.Contains("@media(prefers-color-scheme:light){html:not(.t-dark){", StringComparison.Ordinal) && theme.Contains("html.t-light{", StringComparison.Ordinal)
            && style.StartsWith("html{color-scheme:dark;", StringComparison.Ordinal) && Constant("LightColors").StartsWith("color-scheme:light;", StringComparison.Ordinal), "the sets are not applied by the browser's setting and the choice");
        Console.WriteLine("PASS The server page's light colours give again every colour of the dark set, under the browser's light setting unless it chose dark, and always when it chose light");
    }

    // About's Theme line: the browser's choice, kept in a cookie of its own, drawn on every page (the sign-in
    // included); Use system setting forgets it.
    private static async Task ChoiceAsync()
    {
        await using var bench = await PageGrantsChecks.Bench.StartAsync(Password);
        var (cookie, token) = await bench.SignedInAsync();
        static bool Pressed(string body, string id) => body.Contains($"value=\"{id}\" aria-pressed=\"true\"", StringComparison.Ordinal);
        var home = await bench.SendAsync("/", cookie);
        Check(home.Body.StartsWith("<!doctype html><html lang=\"en\"><head>", StringComparison.Ordinal) && home.Body.Contains("id=\"row-theme\"", StringComparison.Ordinal) && Pressed(home.Body, "system"),
            "a browser that chose nothing was not left to its own setting");
        foreach (var chosen in new[] { "light", "dark" })
        {
            var set = await bench.SendAsync("/theme", cookie, new Dictionary<string, string> { ["form"] = token, ["theme"] = chosen });
            var kept = set.Cookies.SingleOrDefault() ?? "";
            Check(set.Status == StatusCodes.Status303SeeOther && set.Location == "/#row-theme" && kept.StartsWith(ServerPage.ThemeCookie + "=" + chosen + ";", StringComparison.Ordinal)
                && kept.Contains("path=/", StringComparison.OrdinalIgnoreCase) && kept.Contains("secure", StringComparison.OrdinalIgnoreCase) && !kept.Contains("domain", StringComparison.OrdinalIgnoreCase),
                chosen + ": " + kept);
            var withTheme = cookie + "; " + set.Cookie(ServerPage.ThemeCookie);
            var page = await bench.SendAsync("/", withTheme);
            Check(page.Body.StartsWith($"<!doctype html><html lang=\"en\" class=\"t-{chosen}\"><head>", StringComparison.Ordinal) && Pressed(page.Body, chosen), chosen + " was not drawn");
            Check((await bench.SendAsync("/login", set.Cookie(ServerPage.ThemeCookie))).Body.Contains($"class=\"t-{chosen}\"", StringComparison.Ordinal), "the sign-in page ignored the choice");
        }
        var system = await bench.SendAsync("/theme", cookie, new Dictionary<string, string> { ["form"] = token, ["theme"] = "system" });
        Check(system.Cookies.SingleOrDefault() is { } gone && gone.StartsWith(ServerPage.ThemeCookie + "=;", StringComparison.Ordinal) && gone.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase),
            "Use system setting kept the choice");
        // Only the page's own words are drawn, and only its own form changes them.
        Check((await bench.SendAsync("/", cookie + "; " + ServerPage.ThemeCookie + "=dark%22onload")).Body.StartsWith("<!doctype html><html lang=\"en\"><head>", StringComparison.Ordinal)
            && (await bench.SendAsync("/", cookie + "; " + ServerPage.ThemeCookie + "=blue")).Body.StartsWith("<!doctype html><html lang=\"en\"><head>", StringComparison.Ordinal), "a cookie the page didn't set was drawn");
        Check((await bench.SendAsync("/theme", cookie, new Dictionary<string, string> { ["form"] = token, ["theme"] = "blue" })).Status == StatusCodes.Status400BadRequest
            && (await bench.SendAsync("/theme", cookie, new Dictionary<string, string> { ["form"] = "x", ["theme"] = "dark" })).Status == StatusCodes.Status403Forbidden
            && (await bench.SendAsync("/theme", null, new Dictionary<string, string> { ["form"] = token, ["theme"] = "dark" })).Status == StatusCodes.Status403Forbidden, "a theme was set outside the page's own form");
        Console.WriteLine("PASS The server page follows the browser's light or dark until About's Theme line chooses for that browser alone: kept in a cookie of its own, drawn on every page and the sign-in, forgotten by Use system setting, set only by the page's own form");
    }
}
