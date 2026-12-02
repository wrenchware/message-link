using System.Text.Json;
using System.Text.RegularExpressions;

namespace MessageLink.Messenger.Spike;

// mautrix-meta requires xs, c_user and datr for a Facebook or Messenger login.
internal static class MessengerCookies
{
    private static readonly string[] Required = ["xs", "c_user", "datr"];
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    // Accepts cookie JSON, a DevTools "Copy as cURL", or just the value of a request's cookie header.
    public static Dictionary<string, string> Parse(string input)
    {
        if (input.Length is 0 or > 131072) throw Invalid("The clipboard was empty or too large.");
        var text = input.Trim();
        var cookies = text.StartsWith('{') ? FromJson(text) : FromCommand(text);
        var missing = Required.Where(name => !cookies.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value)).ToArray();
        if (missing.Length > 0)
            throw Invalid($"Required cookies were not in the copied text: {string.Join(", ", missing)}. Copy a signed-in facebook.com request, or the cookie header value from one.");
        if (cookies.Any(pair => pair.Key.Length > 100 || pair.Key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) || pair.Value is null || pair.Value.Any(char.IsControl)))
            throw Invalid("The copied text held an unexpected cookie name or value.");
        return cookies;
    }

    private static Dictionary<string, string> FromJson(string text)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(text) ?? throw Invalid("That JSON held no cookies."); }
        catch (JsonException) { throw Invalid("That looked like JSON but could not be read."); }
    }

    // Text parsing only: never invoke cURL, a shell, substitutions or copied flags.
    private static Dictionary<string, string> FromCommand(string text)
    {
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        // A pasted cookie header ("datr=...; xs=...") needs no command around it.
        if (!text.Contains("curl", StringComparison.OrdinalIgnoreCase) && text.Contains('='))
        {
            AddPairs(cookies, text.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase) ? text[7..] : text);
            if (cookies.Count > 0) return cookies;
        }
        // Chrome writes -H 'cookie: ...', -b '...', and sometimes ANSI-C quoting: -H $'cookie: ...'.
        var matches = Regex.Matches(text, @"(?:^|\s)(?<flag>-b|--cookie|-H|--header)\s+(?:\$?'(?<value>[^']*)'|""(?<value>[^""]*)"")", RegexOptions.CultureInvariant, Limit);
        foreach (Match match in matches)
        {
            var value = match.Groups["value"].Value;
            if (match.Groups["flag"].Value is not ("-b" or "--cookie"))
            {
                if (!value.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase)) continue;
                value = value[7..];
            }
            AddPairs(cookies, value);
        }
        if (cookies.Count == 0)
            throw Invalid("No cookies were found in the copied text. In DevTools > Network, right-click a facebook.com request > Copy > Copy as cURL (bash), or open its Headers tab and copy the cookie value.");
        return cookies;
    }

    private static void AddPairs(Dictionary<string, string> cookies, string header)
    {
        foreach (var segment in header.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = segment.Trim().Split('=', 2);
            if (pair.Length == 2 && pair[0].Length > 0) cookies[pair[0]] = pair[1];
        }
    }

    private static InvalidOperationException Invalid(string reason) => new(reason + " Nothing from the clipboard is shown or stored.");
}
