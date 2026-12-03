using MessageLink.Core.Services;

namespace MessageLink.App.Services;

// One line per service's helper in Connection health (MainWindow.ConnectionHealth), in plain words. How a helper ended
// is said rather than numbered: the exit code means nothing to the person reading the dialog and stays where it is
// useful, in the app log's "helper exit ... code=" line. No WinUI types, so the contract harness links this file.
internal static class HelperStatusWords
{
    public static string Line(ServerHelper? helper, DateTimeOffset now)
    {
        if (helper is null) return "Connection: not started";
        if (helper.Running)
        {
            var restarts = helper.Starts - 1;
            var again = restarts switch
            {
                <= 0 => "",
                1 => " · restarted once this session",
                2 => " · restarted twice this session",
                _ => $" · restarted {restarts} times this session",
            };
            return $"Connection: running for {Uptime(now - helper.StartedAt)}{again}";
        }
        if (helper.LastExit is not { } exit) return "Connection: stopped";
        var at = exit.At.ToLocalTime().ToString("t", System.Globalization.CultureInfo.CurrentCulture);
        return exit.How switch
        {
            // It had stopped before anything asked it to.
            "gone" => $"Connection: stopped on its own at {at}",
            // Asked to stop, it had not three seconds later, so it was ended.
            "killed" => $"Connection: closed at {at} after it stopped responding",
            _ => $"Connection: stopped at {at}",
        };
    }

    private static string Uptime(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1)) return "less than a minute";
        var hours = (int)span.TotalHours;
        var minutes = span.Minutes;
        return hours == 0 ? $"{minutes} min" : minutes == 0 ? $"{hours} h" : $"{hours} h {minutes} min";
    }
}
