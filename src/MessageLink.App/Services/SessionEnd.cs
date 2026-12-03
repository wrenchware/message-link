namespace MessageLink.App.Services;

// Windows ending the session (a restart, a sign-out, the installer's Restart Manager close) and the power and lock
// changes logged for measurement. The words and the routing only: what the main window does with them is in
// MainWindow.Session.cs. No WinUI types, so the contract harness links this file and drives Route with a window of its own.
internal static class SessionEnd
{
    public const uint WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016;
    public const uint ENDSESSION_CLOSEAPP = 0x1, ENDSESSION_CRITICAL = 0x40000000, ENDSESSION_LOGOFF = 0x80000000;
    public const uint WM_POWERBROADCAST = 0x0218, PBT_APMSUSPEND = 0x4, PBT_APMRESUMEAUTOMATIC = 0x12;
    public const uint WM_WTSSESSION_CHANGE = 0x02B1, WTS_SESSION_LOCK = 7, WTS_SESSION_UNLOCK = 8;

    // The flags are tested in this order: an installer's close is reported as that even during a sign-out.
    public static string Reason(nint lParam)
    {
        var flags = (ulong)(long)lParam & 0xFFFFFFFF;
        if ((flags & ENDSESSION_CLOSEAPP) != 0) return "close_app";
        if ((flags & ENDSESSION_CRITICAL) != 0) return "critical";
        if ((flags & ENDSESSION_LOGOFF) != 0) return "logoff";
        return "shutdown";
    }

    public static string? PowerWord(nint wParam) => (long)wParam switch
    {
        PBT_APMSUSPEND => "suspend",
        PBT_APMRESUMEAUTOMATIC => "resume",
        _ => null,
    };

    public static string? SessionWord(nint wParam) => (long)wParam switch
    {
        WTS_SESSION_LOCK => "lock",
        WTS_SESSION_UNLOCK => "unlock",
        _ => null,
    };

    // WM_QUERYENDSESSION is agreed to at once (query), and the work it starts must not wait on anything that could
    // show a dialog. WM_ENDSESSION either cancels (another application refused) or ends, and ending happens at most once
    // however many times Windows sends it; end runs its bounded close before it returns. Both answer 0, as Windows asks.
    public static void Route(WindowMessages messages, Action<string> query, Action cancel, Action<string> end)
    {
        var ended = false;
        messages.Add(WM_QUERYENDSESSION, (_, lParam) =>
        {
            if (!ended) query(Reason(lParam));
            return 1;
        });
        messages.Add(WM_ENDSESSION, (wParam, lParam) =>
        {
            if (ended) return 0;
            if (wParam == 0) { cancel(); return 0; }
            ended = true;
            end(Reason(lParam));
            return 0;
        });
    }

    // Measurement only: each message is logged and passed on, so nothing about how the window handles it changes.
    public static void Watch(WindowMessages messages, Action<string> log)
    {
        messages.Add(WM_POWERBROADCAST, (wParam, _) =>
        {
            if (PowerWord(wParam) is { } word) log("power " + word);
            return null;
        });
        messages.Add(WM_WTSSESSION_CHANGE, (wParam, _) =>
        {
            if (SessionWord(wParam) is { } word) log("session " + word);
            return null;
        });
    }
}
