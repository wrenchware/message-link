using MessageLink.App.Services;

namespace MessageLink.WindowsPlatform;

/// <summary>Windows' reading of a helper it would not start (<see cref="HelperStartFailure"/>), by Win32 error.</summary>
internal static class WindowsHelperStarts
{
    public static readonly HelperStartTable Table = new(
        // ERROR_FILE_NOT_FOUND and ERROR_PATH_NOT_FOUND: gone between the existence check and the start, or never
        // checked.
        MissingNumbers: new HashSet<int> { 2, 3 },
        // ERROR_ACCESS_DENIED, ERROR_VIRUS_INFECTED (antivirus), ERROR_ACCESS_DISABLED_BY_POLICY (AppLocker or a
        // software restriction policy) and ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION (Smart App Control, App Control for
        // Business).
        BlockedNumbers: new HashSet<int> { 5, 225, 1260, 4551 },
        MissingSentence: $"Part of Message Link is missing. Reinstall Message Link.",
        BlockedSentence: $"Windows security blocked part of Message Link. Allow it in Windows Security, or reinstall Message Link.",
        FailedSentence: $"Part of Message Link couldn't start. Restart your PC, or reinstall Message Link.");
}
