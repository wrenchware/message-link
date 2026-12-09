namespace MessageLink.App.Services;

// "Try sample conversations" (the welcome, MainWindow.Welcome): the same MessageLink.exe started again with --sample, over
// invented conversations (SampleConversations) in a temporary data folder of its own. The folder is chosen here, first thing in
// Program.Main and before anything reads a path, so the run has its own instance key, data lock, preferences and logs, and never opens
// the real data or a saved account. Being isolated (AppPaths.IsIsolated), it registers no shortcut, startup entry or notifications and
// checks for no update, and writes no jump list (TaskbarJumpList.Part), as a development copy does; it also keeps no tray icon (MainWindow.Sample).
//
// Leave sample starts Message Link again with the environment the sample was started with (PrepareNext): a development copy goes back to
// its own folder, and the installed app to the real one. The folder is removed as the run ends, and what could not be removed then (a
// file still open, a run that crashed) by the next launch (SweepLeftovers). No WinUI types, so the contract harness links this file.
internal static class SampleMode
{
    public const string Argument = "--sample";
    public const string FolderPrefix = "messages-sample-";
    internal const string RootVariable = "MESSAGELINK_DATA_ROOT";
    internal const string ProtocolVariable = "MESSAGELINK_PROTOCOL";

    public static bool Active { get; } = Requested(Environment.GetCommandLineArgs());
    public static bool Requested(IEnumerable<string> arguments) => arguments.Skip(1).Contains(Argument, StringComparer.Ordinal);

    // This run's folder once Begin has chosen it; null in every other run.
    public static string? Root { get; private set; }
    // How many leftover folders this launch removed, for App to log once the log has the user's diagnostics choice.
    public static int Swept { get; private set; }

    // What the sample changed in its own environment, as it found it, to put back for the run Leave sample starts.
    private static IReadOnlyDictionary<string, string?> startedWith = new Dictionary<string, string?>();

    public static void Begin()
    {
        var root = NewRoot(Path.GetTempPath());
        startedWith = Remember(Environment.GetEnvironmentVariable);
        Environment.SetEnvironmentVariable(RootVariable, root);
        // In process whatever the PC's protocol switch says: invented conversations attach to no server and start none.
        Environment.SetEnvironmentVariable(ProtocolVariable, null);
        // AppPaths reads the variable only now, so this is the folder of the whole run (Program.Main settles it later, as for any run). A
        // folder this made is never the real data; refused as the probes refuse it all the same, since the answer decides whether a saved
        // account could be opened.
        if (!AppPaths.IsIsolated || AppPaths.IsRealData(root)) throw new InvalidOperationException("Sample conversations need a temporary data folder of their own.");
        Root = root;
    }

    public static string NewRoot(string temp) => Path.Combine(Path.GetFullPath(temp), FolderPrefix + Guid.NewGuid().ToString("N"));

    public static IReadOnlyDictionary<string, string?> Remember(Func<string, string?> read) =>
        new Dictionary<string, string?> { [RootVariable] = read(RootVariable), [ProtocolVariable] = read(ProtocolVariable) };

    // Program.StartAgain, for the run that follows this one. Only a sample changes anything: it hands back the environment it was
    // started with, so leaving it never opens its own folder again or a different data folder than the one before it.
    public static void PrepareNext(IDictionary<string, string?> environment) => PrepareNext(environment, Active, startedWith);

    internal static void PrepareNext(IDictionary<string, string?> environment, bool sample, IReadOnlyDictionary<string, string?> saved)
    {
        if (!sample) return;
        foreach (var (name, value) in saved)
        {
            if (value is null) environment.Remove(name);
            else environment[name] = value;
        }
        // A saved set that somehow lacks the folder must still not pass this run's folder on.
        if (!saved.ContainsKey(RootVariable)) environment.Remove(RootVariable);
    }

    // Program.Main, holding this run's data lock: the folders samples left behind. One whose data lock is held is a sample still
    // running, and this run's own is never touched.
    public static void SweepLeftovers() => Swept = SweepLeftovers(Path.GetTempPath(), LockHeld, Root);

    internal static int SweepLeftovers(string temp, Func<string, bool> held, string? own)
    {
        var removed = 0;
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(temp, FolderPrefix + "*"))
            {
                if (!IsSampleFolder(folder, temp) || string.Equals(Path.GetFullPath(folder), own, StringComparison.OrdinalIgnoreCase) || held(folder)) continue;
                if (Remove(folder)) removed++;
            }
        }
        catch (Exception) { /* Nothing to sweep, or a temporary folder that cannot be listed: the next launch tries again. */ }
        return removed;
    }

    // Program.Main, as the sample's run ends: its folder goes with it. Nothing is logged, since a log line would make the folder again.
    public static bool End() => Root is { } root && Remove(root);

    // Only a folder this class names, directly in the temporary folder: the prefix and a 32-digit id.
    internal static bool IsSampleFolder(string folder, string temp)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        return string.Equals(Path.GetDirectoryName(Path.GetFullPath(Path.TrimEndingDirectorySeparator(folder))), Path.TrimEndingDirectorySeparator(Path.GetFullPath(temp)), StringComparison.OrdinalIgnoreCase)
            && name.Length == FolderPrefix.Length + 32 && name.StartsWith(FolderPrefix, StringComparison.Ordinal)
            && name[FolderPrefix.Length..].All(Uri.IsHexDigit);
    }

    // A link where the folder should be is unlinked, never followed; links inside are removed as links by the recursive delete.
    private static bool Remove(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return false;
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) { Directory.Delete(folder, false); return true; }
            Directory.Delete(folder, true);
            return true;
        }
        catch (Exception) { return false; }
    }

    private static bool LockHeld(string folder)
    {
        try
        {
            if (!Mutex.TryOpenExisting(AppPaths.DataLockNameFor(folder), out var running)) return false;
            running.Dispose();
            return true;
        }
        // A lock that cannot be looked at is someone's: kept.
        catch (Exception) { return true; }
    }
}
