using System.Diagnostics;

namespace MessageLink.App.Services;

/// <summary>
/// Opens mlink, the chat console: in Windows Terminal on the "Message Link" profile the installer writes (or the Store package
/// declares), else as a console program of its own. Plain C#, so the harness checks the choice.
/// </summary>
internal static class TerminalLauncher
{
    public const string FileName = "mlink.exe";
    public const string ProfileName = "Message Link";
    /// <summary>Development only: the mlink to open in place of the one beside the application.</summary>
    public const string OverrideVariable = "MESSAGELINK_MLINK_EXE";

    /// <summary>The fragment <c>mlink terminal-profile</c> writes for an installed copy.</summary>
    public static string FragmentPath(string localAppData) =>
        Path.Combine(localAppData, "Microsoft", "Windows Terminal", "Fragments", ProfileName, "message-link.json");

    /// <summary>mlink beside the application, or the override when one is given and names an existing mlink.exe; null when there is none.</summary>
    public static string? Locate(string baseDirectory, string? overridePath, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            string full;
            try { full = Path.GetFullPath(overridePath); }
            catch (Exception) { return null; }
            return string.Equals(Path.GetFileName(full), FileName, StringComparison.OrdinalIgnoreCase) && exists(full) ? full : null;
        }
        var beside = Path.Combine(baseDirectory, FileName);
        return exists(beside) ? beside : null;
    }

    /// <summary>The development override, read in a Debug build only, as <see cref="LocalServer.OverridePath"/> is.</summary>
    public static string? OverridePath()
    {
#if DEBUG
        return Environment.GetEnvironmentVariable(OverrideVariable);
#else
        return null;
#endif
    }

    /// <summary>How mlink is opened: <c>terminal</c> (Windows Terminal's profile) or <c>console</c> (mlink itself in a console window).</summary>
    /// <param name="isolated">A development copy (its own data folder): Windows Terminal would start the profile in its own environment, which does not
    /// name that folder, so mlink is started directly and inherits this process's.</param>
    /// <param name="profileThere">Whether Windows Terminal has the profile: a Store copy declares it in its package, an installed copy has its fragment.</param>
    public static string Choose(bool isolated, bool profileThere) => !isolated && profileThere ? "terminal" : "console";

    /// <summary>What Windows Terminal is given: the profile, and mlink itself to run in it.</summary>
    public static IReadOnlyList<string> TerminalArguments(string mlink, bool packaged) => ["-p", ProfileName, packaged ? FileName : mlink];

    /// <returns>The word for the log: <c>terminal</c>, <c>console</c>, or <c>failed</c>.</returns>
    public static string Launch(string mlink, bool isolated)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var how = Choose(isolated, AppPaths.IsPackaged || File.Exists(FragmentPath(localAppData)));
        if (how == "terminal")
        {
            try
            {
                // wt.exe is an app execution alias, which only the shell resolves. mlink is named on the command line as well as by the profile: where the
                // profile is turned off, renamed or not read (Windows Terminal then opens its default profile), the tab still runs mlink, in that
                // profile's colors. A Store copy names it by its own alias, as a program inside the package cannot be started by its path from outside it.
                var terminal = new ProcessStartInfo("wt.exe") { UseShellExecute = true };
                foreach (var argument in TerminalArguments(mlink, AppPaths.IsPackaged)) terminal.ArgumentList.Add(argument);
                using var started = Process.Start(terminal);
                if (started is not null) return how;
            }
            // Windows Terminal is not installed (it ships with Windows 11, but can be removed): mlink opens in a console window of its own.
            catch (Exception) { }
        }
        try
        {
            using var started = Process.Start(new ProcessStartInfo(mlink) { UseShellExecute = true, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) });
            return started is null ? "failed" : "console";
        }
        catch (Exception) { return "failed"; }
    }
}
