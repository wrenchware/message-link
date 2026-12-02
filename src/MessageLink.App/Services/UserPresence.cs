using System.Runtime.InteropServices;

namespace MessageLink.App.Services;

// Whether someone is at this PC: for deciding between a notification banner and a silent Notification Center entry, whether the phone
// sounds, and whether an open conversation is read (VisibleRead).
internal static class UserPresence
{
    // Long enough that reading or watching without touching the mouse still counts as present.
    private const uint AwayAfterMilliseconds = 15 * 60 * 1000, CurrentSession = uint.MaxValue;
    // Far shorter for silencing the phone and for reading an open conversation: at 15 minutes, walking out to the car with the PC unlocked would keep the
    // phone's and Android Auto's notifications silent all that time. A phone that sounds while someone sits reading at the desk costs far less.
    private const uint PhoneQuietMilliseconds = 3 * 60 * 1000;
    // WTSINFOEXW on x64: Level (4 bytes), 4 bytes of padding before the level-1 union, then SessionId, SessionState
    // and SessionFlags at offset 16. An unlocked, active session reads 1 there.
    private const int SessionInfoEx = 25, SessionFlagsOffset = 16, SessionStateLock = 0;
    private const int NotPresent = 1;

    // Whether Message Link's own banners are on and not paused (NotificationPreferences, set at the start); on until then.
    public static Func<bool> Banners { get; set; } = static () => true;

    // Someone is at this PC and Message Link would show them a new message as a banner: what the server is told (client.state's active), so
    // a phone's notification for the same message arrives without a sound.
    public static bool BannersHere() => Banners() && Here();

    // Someone is at the PC now, by the phone's rule: not locked, no screen saver, input within PhoneQuietMilliseconds. Unlike a
    // banner's, an input time Windows will not give reads as nobody there: the phone keeps its sound and the open conversation stays unread.
    public static bool Here() => AwayReason(PhoneQuietMilliseconds, unknownInputAway: true) is null;

    // Null while someone is at the PC; otherwise the reason banners stay silent.
    public static string? AwayReason() => AwayReason(AwayAfterMilliseconds, unknownInputAway: false);

    private static string? AwayReason(uint awayAfter, bool unknownInputAway)
    {
        if (IsLocked()) return "PC locked";
        if (NotificationState() == NotPresent) return "screen saver or locked";
        var input = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>(), Time = 0 };
        if (!GetLastInputInfo(ref input)) return unknownInputAway ? "input time unknown" : null;
        if (unchecked((uint)Environment.TickCount64 - input.Time) is var idle && idle > awayAfter)
            return $"no input for {idle / 60000} min";
        return null;
    }

    // What Windows reports that may hold banners back right now (diagnostics only).
    public static string? WindowsState() => NotificationState() switch
    {
        2 or 7 => "a full-screen app is running",
        3 => "a full-screen game is running",
        4 => "presentation mode is on",
        6 => "Windows is in its quiet period after setup",
        _ => null
    };

    private static int NotificationState()
    {
        try { return SHQueryUserNotificationState(out var state) == 0 ? state : 0; }
        catch (Exception) { return 0; }
    }

    private static bool IsLocked()
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, CurrentSession, SessionInfoEx, out var buffer, out var bytes)) return false;
        try { return bytes >= SessionFlagsOffset + 4 && Marshal.ReadInt32(buffer, SessionFlagsOffset) == SessionStateLock; }
        finally { WTSFreeMemory(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Time; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
