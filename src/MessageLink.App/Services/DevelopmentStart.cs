#if DEBUG
namespace MessageLink.App.Services;

// The data folder a development (Debug) build starts on, decided first thing in Program.Main, before anything reads a path, takes a key
// or a lock, or writes a log. A development build runs only on a folder of its own: the one MESSAGELINK_DATA_ROOT names
// (tools\Run-DevBuild.ps1, the probe scripts, the harness), the welcome sample's (SampleMode names it next), or a new scratch folder a
// native probe picks for itself. Windows also starts the program with Explorer's environment, which names none: the
// program's name in its taskbar jump list, a middle click or Shift+click on its taskbar button, Explorer, a shortcut. Such a start would
// run on the default data folder, mark it as running its own server, take the installed copy's notification-area icon and register Windows
// notifications for the Debug program, so it is refused instead. Release builds, the Store package among them, compile none of this.
// No WinUI types, so the contract harness links this file.
internal static class DevelopmentStart
{
    public enum Folder { Given, Sample, ProbeScratch, Refused }

    // The native probes (docs/probes.md), which run on synthetic services and pick a scratch folder when given none.
    public static readonly string[] ProbeArguments = ["--window-activation-probe", "--merged-layout-probe", "--history-layout-probe", "--message-layout-probe",
        "--photo-transition-probe", "--crash-probe", "--shell-navigation-probe"];

    public const string RefusalText = "Start this development build with tools\\Run-DevBuild.ps1.\n\n"
        + "It was started without MESSAGELINK_DATA_ROOT, so it would open the default data folder, which the installed app uses. It doesn't start without one.";

    // arguments as Environment.GetCommandLineArgs gives them, the program's own path first.
    public static Folder Choose(IReadOnlyList<string> arguments, string? dataRoot) =>
        AppPaths.GivenRoot(dataRoot) is not null ? Folder.Given
        : SampleMode.Requested(arguments) ? Folder.Sample
        : arguments.Skip(1).Any(ProbeArguments.Contains) ? Folder.ProbeScratch
        : Folder.Refused;

    // Program.Main: names a probe's scratch folder, and gives the refusal to show when this start has no folder of its own. Nothing here
    // is logged, since the log would go to the folder being decided.
    public static string? Begin()
    {
        switch (Choose(Environment.GetCommandLineArgs(), Environment.GetEnvironmentVariable(SampleMode.RootVariable)))
        {
            case Folder.Refused:
                return RefusalText;
            case Folder.ProbeScratch:
                // Its first log line would otherwise replace the running app's app.log. Written beside the probe for whoever needs to read
                // what it logged.
                var scratch = Path.Combine(Path.GetTempPath(), "messagelink-probe-" + Guid.NewGuid().ToString("N"));
                Environment.SetEnvironmentVariable(SampleMode.RootVariable, scratch);
                try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "probe-data-root.txt"), scratch + Environment.NewLine); } catch (Exception) { }
                return null;
            default:
                return null;
        }
    }
}
#endif
