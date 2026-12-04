using System.Diagnostics;
using MessageLink.App.Services;

// The app's count of helpers left running from its install folder (InstallHelpers), against a process of this check's
// own: ping, from the system folder, ended when the check ends.
internal static class InstallHelpersCheck
{
    public static void Run()
    {
        using var stranger = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 30 127.0.0.1")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var started = stranger.StartTime;
            var found = InstallHelpers.Running(Environment.SystemDirectory, ["PING"], started.AddSeconds(1), out _).Where(helper => helper.Id == stranger.Id).ToArray();
            Check(found is [{ Name: 0, Before: true }] && found[0].Started == started, "a helper started before the cutoff is not counted as a leftover");
            // Started after the cutoff: this launch's own, never a leftover.
            Check(InstallHelpers.Running(Environment.SystemDirectory, ["PING"], started.AddSeconds(-1), out _).Single(helper => helper.Id == stranger.Id) is { Before: false },
                "a helper started after the cutoff is counted as a leftover");
            // Another folder's helper (the development copy's) is never counted as this one's.
            Check(!InstallHelpers.Running(Path.GetTempPath(), ["PING"], DateTime.MaxValue, out _).Any(helper => helper.Id == stranger.Id),
                "another folder's helper is counted");
        }
        finally
        {
            try { if (!stranger.HasExited) stranger.Kill(); } catch (Exception) { }
            stranger.WaitForExit(2000);
        }
        Console.WriteLine("PASS Launch counts helpers by install folder and start time");
    }

    private static void Check(bool condition, string what) { if (!condition) throw new Exception("Install helpers check failed: " + what); }
}
