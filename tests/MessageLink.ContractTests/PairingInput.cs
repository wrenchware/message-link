using System.Text.Json;
using System.Text.RegularExpressions;

namespace MessageLink.GoogleMessages.Spike;

internal static class PairingInput
{
    public static Dictionary<string, string> Parse(string input)
    {
        if (input.Length is 0 or > 131072) throw Invalid();
        Dictionary<string, string> cookies;
        if (input.TrimStart().StartsWith('{'))
        {
            try { cookies = JsonSerializer.Deserialize<Dictionary<string, string>>(input) ?? throw Invalid(); }
            catch (JsonException) { throw Invalid(); }
        }
        else
        {
            // Text parsing only: never invoke cURL, a shell, substitutions or copied flags.
            if (!Regex.IsMatch(input, "https://messages\\.google\\.com/web/config(?:[?'\"\\s]|$)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) throw Invalid();
            var matches = Regex.Matches(input, "(?:^|\\s)(?:-b|--cookie|-H|--header)\\s+(?:'(?<value>[^']*)'|\"(?<value>[^\"]*)\")", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            cookies = new(StringComparer.Ordinal);
            foreach (Match match in matches)
            {
                var value = match.Groups["value"].Value;
                var cookieFlag = Regex.IsMatch(match.Value.TrimStart(), "^(?:-b|--cookie)\\s", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                if (!cookieFlag && !value.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase)) continue;
                if (!cookieFlag) value = value[7..].Trim();
                foreach (var segment in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var pair = segment.Trim().Split('=', 2);
                    if (pair.Length != 2 || !cookies.TryAdd(pair[0], pair[1])) throw Invalid();
                }
            }
        }
        foreach (var key in new[] { "SID", "HSID", "SSID", "OSID", "APISID", "SAPISID" })
            if (!cookies.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value)) throw Invalid();
        if (cookies.Any(p => p.Key.Length > 100 || p.Key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) || p.Value is null || p.Value.Any(char.IsControl))) throw Invalid();
        return cookies;
    }
    private static InvalidOperationException Invalid() => new("Use cookie JSON or Copy as cURL (bash) from the Google Messages /web/config request. Required login cookies were missing or input was invalid; contents omitted.");
}
