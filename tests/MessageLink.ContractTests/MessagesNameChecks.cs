using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;
using MessageLink.App.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Presentation.Services;

// Visible product names follow Message Link; earlier names remain only for migration and stable internal identifiers.
// These checks use scratch folders and registry keys, never the installed app's data or notification registration.
internal static class MessagesNameChecks
{
    public static Task RunAsync()
    {
        Program();
        DataFolder();
        HelperDataRoot();
        if (OperatingSystem.IsWindows()) NotificationIdentity();
        else Console.WriteLine("PASS Notification identity checks need Windows; skipped here");
        QuitCommand();
        return Task.CompletedTask;
    }

    // The program's name, and everything that finds it by that name.
    private static void Program()
    {
        var project = Source(@"src\MessageLink.App\MessageLink.App.csproj");
        Check(project.Contains("<AssemblyName>MessageLink</AssemblyName>", StringComparison.Ordinal) &&
            project.Contains("<RootNamespace>MessageLink.App</RootNamespace>", StringComparison.Ordinal));
        Check(Source(@"src\MessageLink.App\Program.cs").Contains("?? \"MessageLink.exe\"", StringComparison.Ordinal));
        // Scripts that run, publish or package the program name MessageLink.exe, and none names the program under its
        // earlier code name: no copy that old is installed anywhere.
        var tools = Path.Combine(RepositoryRoot(), "tools");
        foreach (var script in Directory.EnumerateFiles(tools, "*.ps1").Append(Path.Combine(RepositoryRoot(), "installer", "Publish-App.ps1")))
            Check(!File.ReadAllText(script).Contains(EarlierNames.Code + ".App", StringComparison.OrdinalIgnoreCase));
        foreach (var stopper in new[] { @"tools\Stop-MessageLink.ps1" })
            Check(Source(stopper).Contains("'MessageLink', 'Messages'", StringComparison.Ordinal) && Source(stopper).Contains("@('gmessages-helper'", StringComparison.Ordinal) &&
                Source(stopper).Contains("$_.Company -eq 'wrenchware'", StringComparison.Ordinal));
        var build = Source(@"installer\Publish-App.ps1");
        Check(build.Contains("@('MessageLink.exe', 'MessageLink.pri'", StringComparison.Ordinal) && build.Contains("'MessageLink.App*'", StringComparison.Ordinal));
        // The resource indexes copied from the build folder are named, the same in the installer and the merged bundle,
        // so an index a build under an earlier program name left there never ships; nothing else picks .pri files up by
        // pattern.
        const string priNames = "$priNames = 'MessageLink.pri', 'Microsoft.UI.pri', 'Microsoft.UI.Xaml.Controls.pri', 'Microsoft.Windows.Workloads.pri', 'Microsoft.WindowsAppRuntime.pri'";
        foreach (var copier in new[] { build, Source(@"tools\Build-MergedDev.ps1") })
            Check(copier.Contains(priNames, StringComparison.Ordinal) && copier.Contains("$resources = @($priNames) + $xbf", StringComparison.Ordinal) &&
                System.Text.RegularExpressions.Regex.Matches(copier, @"-Filter \*\.pri").Count == 1 && copier.Contains("Where-Object Name -notin $priNames", StringComparison.Ordinal));
        Check(Source(@"helpers\Messenger\MessageLink.Messenger.Diagnostics\Program.cs").Contains("GetProcessesByName(\"MessageLink\").Length + System.Diagnostics.Process.GetProcessesByName(\"Messages\").Length > 0)", StringComparison.Ordinal));
        // Files written beside the user's own while a save is under way, and the GIF key's entry in Credential Manager.
        foreach (var saver in new[] { @"src\MessageLink.App\MainWindow.Export.cs", @"src\MessageLink.App\Services\AttachmentTransfers.cs", @"src\MessageLink.Presentation\Services\PhotoSetSaver.cs" })
            Check(Source(saver).Contains("\".messages-\" + Guid.NewGuid()", StringComparison.Ordinal) && !Source(saver).Contains(".messagelink-", StringComparison.OrdinalIgnoreCase));
        var giphy = Source(@"src\MessageLink.App\Services\GiphyKeyStore.cs");
        Check(giphy.Contains("Resource = \"Message Link.Giphy\"", StringComparison.Ordinal) && giphy.Contains("EarlierResources = [\"Messages.Giphy\"];", StringComparison.Ordinal) &&
            giphy.Contains("vault.Remove(vault.Retrieve(resource, User))", StringComparison.Ordinal));
        Console.WriteLine("PASS The program is MessageLink.exe, every script names it, and the GIF key says Message Link with its earlier name migrated");
    }

    // Tools ask a running Message Link to quit as the tray's Quit does (MessageLink.exe --quit), so a stop before a
    // build or an install is not taken for a crash at the next launch (the crash notice). Only the exact argument
    // counts; with nothing running the launch gives the instance key back and ends; the running copy acts on it before
    // its relaunch check and shows nothing, refusing instead of asking while anything would be lost.
    private static void QuitCommand()
    {
        const string exe = @"C:\Users\Jo Smith\AppData\Local\Programs\Messages\MessageLink.exe";
        // How the argument is read, at a first launch and a redirect alike, is LaunchPlanChecks'.
        Check(LaunchPlan.ForCommandLine($"\"{exe}\" --quit", "MessageLink.exe") is LaunchPlan.Quit && LaunchPlan.For(["--quit"], "MessageLink.exe") is LaunchPlan.Quit &&
            LaunchPlan.ForCommandLine($"\"{exe}\" --quit --background", "MessageLink.exe") is not LaunchPlan.Quit &&
            LaunchPlan.ForCommandLine($"\"{exe}\" --share \"C:\\Files\\a --quit b.txt\"", "MessageLink.exe") is LaunchPlan.Share &&
            LaunchCommand.Parse(["--quit"]) is null);
        var program = Source(@"src\MessageLink.App\Program.cs");
        var quit = program.IndexOf("if (Launch is MessageLink.Presentation.Services.LaunchPlan.Quit or MessageLink.Presentation.Services.LaunchPlan.QuitFromMenu)", StringComparison.Ordinal);
        Check(quit > 0 && quit < program.IndexOf("if (primary is { IsCurrent: false }) { Redirect(primary, Activation); return 0; }", StringComparison.Ordinal) &&
            quit < program.IndexOf("AppPaths.Settle(", StringComparison.Ordinal) && program.IndexOf("UnregisterKey()", quit, StringComparison.Ordinal) > quit);
        // --quit-server (a Store package's server, asked through the app's alias) is the server's --quit passed on,
        // before the launch reads a path, takes the key or starts anything else: it is never the start of a run.
        var quitServer = program.IndexOf("is [_, MessageLink.Presentation.Services.LaunchCommand.QuitServerArgument]) return QuitOwnServer();", StringComparison.Ordinal);
        Check(quitServer > 0 && quitServer < program.IndexOf("SampleMode.Requested(", StringComparison.Ordinal) && quitServer < program.IndexOf("AppInstance.GetCurrent()", StringComparison.Ordinal) &&
            program.Contains("new ProcessStartInfo(executable, \"--quit\")", StringComparison.Ordinal) && program.Contains("return quit.ExitCode;", StringComparison.Ordinal) &&
            LaunchCommand.Parse([LaunchCommand.QuitServerArgument]) is null);
        var app = Source(@"src\MessageLink.App\App.xaml.cs");
        var redirected = app.IndexOf("private void Redirected(", StringComparison.Ordinal);
        var asked = app.IndexOf("case LaunchPlan.Quit:", redirected, StringComparison.Ordinal);
        Check(!app.Contains("arguments.Split(' ')", StringComparison.Ordinal));
        Check(redirected > 0 && asked > redirected && asked < app.IndexOf("RelaunchWhenClosed(arguments)", redirected, StringComparison.Ordinal) &&
            app.IndexOf("QuitForCommandAsync()", asked, StringComparison.Ordinal) > asked);
        var tray = Source(@"src\MessageLink.App\MainWindow.Tray.cs");
        var body = tray[tray.IndexOf("internal async Task QuitForCommandAsync()", StringComparison.Ordinal)..];
        body = body[..body.IndexOf("\n    }", StringComparison.Ordinal)];
        Check(!body.Contains("ConfirmLeaveAsync", StringComparison.Ordinal) && !body.Contains("BringToFront", StringComparison.Ordinal) &&
            body.Contains("quit command refused reason={early}", StringComparison.Ordinal) && body.Contains("LeaveWay.ToolQuit", StringComparison.Ordinal) &&
            body.Contains("CloseWithConversationWindowsAsync(surface: false)", StringComparison.Ordinal));
        // A person's Quit, from the jump list, is the tray's: it shows what is keeping it open. --quit, for tools,
        // stays silent.
        Check(LaunchPlan.ForCommandLine($"\"{exe}\" --quit-from-menu", "MessageLink.exe") is LaunchPlan.QuitFromMenu);
        Check(Source(@"src\MessageLink.App\Services\TaskbarJumpList.cs").Contains("LaunchCommand.QuitFromMenuArgument", StringComparison.Ordinal));
        Check(program.Contains("LaunchPlan.QuitFromMenu)", StringComparison.Ordinal) && app.Contains("window.QuitFromMenu()", StringComparison.Ordinal));
        // A group is in every member''s list the moment it is made: the PC asks first, as the phone does.
        Check(MessageLink.Presentation.Services.NewGroupWords.Confirm(["Sam", "Nina", "Leo"]).StartsWith("Sam, Nina and Leo will see it", StringComparison.Ordinal) && NewGroupWords.Confirm(["Sam"]).StartsWith("Sam will see it", StringComparison.Ordinal));
        var pane = Source(@"src\MessageLink.App\MainWindow.NewChatPane.cs");
        Check(pane.Contains("await ConfirmNewGroupAsync(model.Participants)) await RunStartAsync(\"Creating your group", StringComparison.Ordinal));
        var stop = Source(@"tools\Stop-MessageLink.ps1");
        Check(stop.Contains("-ArgumentList '--quit'", StringComparison.Ordinal) && stop.Contains(@"'Message Link\MessageLink.exe', 'Messages\MessageLink.exe', 'Messages\Messages.exe'", StringComparison.Ordinal) &&
            stop.Contains("Stop-Process -Force", StringComparison.Ordinal) && Source(@"tools\Release.ps1").Contains("'Stop-MessageLink.ps1'", StringComparison.Ordinal));
        Console.WriteLine("PASS Tools ask Message Link (or Messages before the name) to quit as the tray's Quit does, showing nothing; anything left is stopped");
    }

    private static void DataFolder()
    {
        // The harness is a development copy of its own; the real folder is only named.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Check(AppPaths.IsIsolated && AppPaths.DataRoot == Path.GetFullPath(HarnessIsolation.DataRoot));
        Check(AppPaths.DefaultRoot == Path.Combine(local, "Message Link"));
        // The harness has no package identity, so the unpackaged folder is the default. A Store package's folder is its
        // own LocalState, never the unpackaged one (MSIX lets a package write existing files there in place), and both
        // count as the real data.
        Check(!AppPaths.IsPackaged && AppPaths.UnpackagedRoot == AppPaths.DefaultRoot &&
            AppPaths.PackageRoot("wrenchware.Test_abc") == Path.Combine(local, "Packages", "wrenchware.Test_abc", "LocalState") &&
            AppPaths.IsRealData(AppPaths.PackageRoot("wrenchware.Test_abc"), [AppPaths.PackageRoot("wrenchware.Test_abc"), AppPaths.UnpackagedRoot]) &&
            !AppPaths.IsRealData(AppPaths.UnpackagedRoot, [AppPaths.PackageRoot("wrenchware.Test_abc")]));
        // Read before it was settled: the run keeps what it read.
        Check(AppPaths.Settle() is { Outcome: "unchanged", Reason: "read_before_settle" } &&
            AppPaths.DataRoot == Path.GetFullPath(HarnessIsolation.DataRoot) && AppPaths.Settled is null);
        var choices = Path.Combine(Path.GetTempPath(), "messagelink-folder-choice-" + Guid.NewGuid().ToString("N"));
        try
        {
            var absent = Path.Combine(choices, "Message Link");
            Check(DataFolderChoice.For(choices, absent, packaged: true) is { Outcome: "isolated", Reason: "none" } isolated && isolated.Root == choices);
            Check(DataFolderChoice.For(null, absent, packaged: true) is { Outcome: "new", Reason: "packaged" } fresh && fresh.Root == absent && !Directory.Exists(absent) &&
                fresh.LogLine == "data folder outcome=new reason=packaged");
            Directory.CreateDirectory(absent);
            Check(DataFolderChoice.For(null, absent, packaged: false) is { Outcome: "already", Reason: "none" } kept && kept.Root == absent);
        }
        finally { try { Directory.Delete(choices, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        // Settle publishes the choice only when it makes it, which needs AppPaths' own lines: they are held here as
        // written.
        var paths = Source(@"src\MessageLink.Backends\Services\AppPaths.cs");
        Check(paths.Contains("public static DataFolderChoice Settle() => Choose(settling: true);", StringComparison.Ordinal) &&
            paths.Contains("var result = DataFolderChoice.For(Override, DefaultRoot, IsPackaged);", StringComparison.Ordinal) &&
            paths.Contains("if (settling) Settled = result;", StringComparison.Ordinal) &&
            paths.Contains("public static string DataRoot => Volatile.Read(ref root) ?? Choose(settling: false).Root;", StringComparison.Ordinal));
        // Nothing reads or moves the data folder's earlier name.
        Check(!Source(@"src\MessageLink.Backends\Services\AppPaths.cs").Contains("Messages for Windows", StringComparison.Ordinal));

        // Program.Main settles the folder holding the data lock, before the run marker, and hands it
        // to the helpers; App logs how it was chosen.
        var program = Source(@"src\MessageLink.App\Program.cs");
        var locked = program.IndexOf("dataLock.WaitOne(0)", StringComparison.Ordinal);
        var settle = program.IndexOf("AppPaths.Settle();", StringComparison.Ordinal);
        var helpers = program.IndexOf("HelperConnection.DataRoot = AppPaths.DataRoot;", StringComparison.Ordinal);
        var marker = program.IndexOf("PreviousExit = RunMarker.Begin(RunMarkerPath);", StringComparison.Ordinal);
        Check(locked > 0 && settle > locked && helpers > settle && marker > helpers && program.IndexOf("AppPaths.Settle(", StringComparison.Ordinal) == settle);
        // The shell probe refuses the real folder as its scratch root.
        Check(program.Contains("var real = Path.GetFullPath(AppPaths.DefaultRoot);", StringComparison.Ordinal));
        Check(Source(@"src\MessageLink.App\App.xaml.cs").Contains("AppPaths.Settled is { } dataFolder) MessageLink.App.Services.AppLog.Write(dataFolder.LogLine)", StringComparison.Ordinal));
        // Nothing in the app works out %LOCALAPPDATA% for itself: every path comes from the one settled root.
        var own = AppSources()
            .Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                File.ReadAllText(file).Contains("SpecialFolder.LocalApplicationData", StringComparison.Ordinal))
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        // Program.cs only for the merged development bundle's own isolated folder; TerminalLauncher.cs for Windows Terminal's own fragment folder;
        // WindowsStoreUpdates.cs for the package's execution alias in Windows' own WindowsApps folder.
        Check(own.SequenceEqual(["AppPaths.cs", "Program.cs", "TerminalLauncher.cs", "WindowsStoreUpdates.cs"]));
        var devBuild = Source(@"tools\Run-DevBuild.ps1");
        Check(devBuild.Contains("@('Message Link', 'Packages')", StringComparison.Ordinal) && devBuild.Contains("Refusing to run the development copy", StringComparison.Ordinal));
        // A Store package's folder is the real data to an unpackaged copy too, which cannot name the package's family.
        Check(AppPaths.IsRealData(Path.Combine(local, "Packages", "wrenchware.Test_abc", "LocalState")) && AppPaths.IsRealData(Path.Combine(local, "Packages")) &&
            !AppPaths.IsRealData(Path.Combine(Path.GetTempPath(), "messagelink-scratch-" + Guid.NewGuid().ToString("N"))));
        // Nothing fixes the folder in a type's static fields, which run at first touch: Program.Main sets
        // ShellLayoutStore's protector before a probe's scratch root and before Settle, and a field there would choose
        // the folder first, leaving Settled null and the folder line never logged.
        foreach (var file in AppSources().Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            Check(!System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(file), @"static readonly [^=;]*=\s*(MessageLink\.App\.Services\.)?AppPaths\.(Combine|DataRoot)"));
        Console.WriteLine("PASS The data folder is Message Link, settled once holding the lock, and development copies refuse it");
    }

    // The Messenger helper works its folder out from MESSAGELINK_DATA_ROOT, and without it from %LOCALAPPDATA%\Message
    // Link.
    private static void HelperDataRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "messagelink-helper-root-" + Guid.NewGuid().ToString("N"), "Message Link");
        var given = HelperConnection.StartInfo("cmd.exe", "/d /c echo [%MESSAGELINK_DATA_ROOT%]", root);
        Check(given.Environment["MESSAGELINK_DATA_ROOT"] == root && !given.UseShellExecute && given.CreateNoWindow && given.RedirectStandardInput);
        // Without a folder the helper inherits this process's environment unchanged; it is never set on this process.
        var inherited = HelperConnection.StartInfo("cmd.exe", "", null);
        Check(inherited.Environment["MESSAGELINK_DATA_ROOT"] == Environment.GetEnvironmentVariable("MESSAGELINK_DATA_ROOT"));
        if (OperatingSystem.IsWindows())
        {
            // What the started process itself sees.
            given.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            using var echo = Process.Start(given)!;
            echo.StandardInput.Close();
            var seen = echo.StandardOutput.ReadToEnd().Trim();
            echo.WaitForExit(10_000);
            Check(seen == "[" + root + "]");
            Check(Environment.GetEnvironmentVariable("MESSAGELINK_DATA_ROOT") == HarnessIsolation.DataRoot);
        }
        // Every helper the app starts goes through HelperConnection, which passes the folder Program.Main gave it. The
        // only other process the app starts is itself again, which must not be given it (AppPaths would take it as
        // isolation).
        var connection = Source(@"src\MessageLink.Backends\Services\Helpers\HelperConnection.cs");
        Check(connection.Contains("var dataRoot = DataRoot;", StringComparison.Ordinal) &&
            connection.Contains("HelperJob.Start(StartInfo(executable, arguments, dataRoot))", StringComparison.Ordinal) &&
            connection.Contains("start.Environment[\"MESSAGELINK_DATA_ROOT\"] = dataRoot;", StringComparison.Ordinal));
        // HelperJob.cs starts the helpers themselves, through HelperConnection, which the checks below hold to the data
        // folder.
        var starts = AppSources()
            .Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(file) != "HelperJob.cs")
            .SelectMany(file => File.ReadLines(file).Where(line => line.Contains("Process.Start(", StringComparison.Ordinal) && !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                .Select(line => Path.GetFileName(file) + ": " + line.Trim()))
            .ToArray();
        // All start MessageLink.exe again and nothing else: the relaunch after a close (Program). The relaunch leaving
        // sample conversations is given back the folder the sample was started with, or none, never the sample's own
        // (SampleMode.PrepareNext).
        const string programStart = "Program.cs: using var next = Process.Start(start);";
        var relaunch = Source(@"src\MessageLink.App\Program.cs");
        // After a Store update's install the same program is started through the package's own alias
        // (App.StoreUpdates.cs), with the same environment.
        Check(System.Text.RegularExpressions.Regex.IsMatch(relaunch, @"var start = new ProcessStartInfo\(RelaunchExecutable \?\? Environment\.ProcessPath!, arguments\) \{ UseShellExecute = false \};\s*SampleMode\.PrepareNext\(start\.Environment\);\s*using var next = Process\.Start\(start\);"));
        Check(System.Text.RegularExpressions.Regex.Matches(Source(@"src\MessageLink.App\App.StoreUpdates.cs"), @"Program\.RelaunchExecutable = ").Count == 1 &&
            Source(@"src\MessageLink.App\App.StoreUpdates.cs").Contains("Program.RelaunchExecutable = WindowsStoreUpdates.AliasPath();", StringComparison.Ordinal));
        // And the tray's Stop Message Link Server: MessageLinkServer.exe --quit, which finds the server of this data
        // root by the folder in its environment, so it is given this process's own.
        const string stopStart = "App.OwnServer.cs: using var quit = Process.Start(new ProcessStartInfo(executable, \"--quit\") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)! });";
        // The same --quit for a tool, MessageLink.exe --quit-server, with this process's identity as well (a Store
        // package's server).
        const string toolStopStart = "Program.cs: using var quit = Process.Start(new ProcessStartInfo(executable, \"--quit\") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)! });";
        // And the chat console: Windows Terminal on its profile, or mlink itself, which inherits this process's folder,
        // so a development copy's console reaches that copy's server.
        const string terminalStart = "TerminalLauncher.cs: using var started = Process.Start(terminal);";
        const string mlinkStart = "TerminalLauncher.cs: using var started = Process.Start(new ProcessStartInfo(mlink) { UseShellExecute = true, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) });";
        Check(starts.Length == 5 && starts.Contains(terminalStart) && starts.Contains(mlinkStart)
            && starts.Any(start => start.StartsWith(programStart, StringComparison.Ordinal)) && starts.Any(start => start == stopStart) && starts.Contains(toolStopStart));
        var launches = AppSources()
            .Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(file) != "HelperConnection.cs")
            .Sum(file => File.ReadLines(file).Count(line => line.Contains("new HelperConnection(", StringComparison.Ordinal) || line.Contains("HelperConnection.StartAsync(", StringComparison.Ordinal) || line.Contains("Helper.AttemptAsync(", StringComparison.Ordinal) || line.Contains("Helper.LaunchAsync(", StringComparison.Ordinal)));
        Check(launches >= 5);
        Check(Source(@"helpers\Messenger\MessageLink.Messenger.Diagnostics\Program.cs").Contains("HelperConnection.DataRoot = AppPaths.DataRoot;", StringComparison.Ordinal));
        Console.WriteLine("PASS Every helper is started with the app's data folder in its own environment, and the app's own process never is");
    }

    [SupportedOSPlatform("windows")]
    private static void NotificationIdentity()
    {
        var scratch = $@"Software\MessageLink-HarnessNotify-{Guid.NewGuid():N}";
        var root = Registry.CurrentUser.CreateSubKey(scratch);
        try
        {
            const string folder = @"C:\Harness Programs\Messages";
            var exe = Path.Combine(folder, "MessageLink.exe");
            var earlier = Path.Combine(folder, "Messages.exe");
            const string activation = " ----AppNotificationActivated:";
            string Server(string clsid) => (string)root.OpenSubKey(NotificationRegistration.ClassRoot + clsid + @"\LocalServer32")!.GetValue(null)!;
            bool Has(string path) { using var key = root.OpenSubKey(path); return key is not null; }
            (string Id, string Clsid) Register(string program)
            {
                var id = Guid.NewGuid().ToString("B").ToUpperInvariant();
                var clsid = Guid.NewGuid().ToString("B").ToUpperInvariant();
                using (var mapping = root.CreateSubKey(NotificationRegistration.MappingKey(program))) mapping.SetValue("NotificationGUID", id);
                using (var identity = root.CreateSubKey(NotificationRegistration.IdentityRoot + id))
                {
                    identity.SetValue("DisplayName", "Messages");
                    identity.SetValue("CustomActivator", clsid);
                }
                using (var server = root.CreateSubKey(NotificationRegistration.ClassRoot + clsid + @"\LocalServer32")) server.SetValue(null, $"\"{program}\"{activation}");
                return (id, clsid);
            }

            Check(NotificationRegistration.MappingKey(exe) == @"Software\Classes\AppUserModelId\C:.Harness Programs.Messages.MessageLink.exe");
            Check(NotificationRegistration.AdoptEarlierName(root, exe, out _, _ => false) == "none" && !Has(NotificationRegistration.MappingKey(exe)));

            // An installed copy registered under the earlier name: its identity, its activator and its
            // reminders become the new name's.
            var (id, clsid) = Register(earlier);
            Check(NotificationRegistration.AdoptEarlierName(root, exe, out _, _ => true) == "earlier_exists" && !Has(NotificationRegistration.MappingKey(exe)));
            Check(NotificationRegistration.AdoptEarlierName(root, exe, out var error, _ => false) == "adopted" && error is null);
            Check(NotificationRegistration.AppIdFor(root, exe) == id && NotificationRegistration.AppIdFor(root, earlier) is null && !Has(NotificationRegistration.MappingKey(earlier)));
            Check(Server(clsid) == $"\"{exe}\"{activation}" && Has(NotificationRegistration.IdentityRoot + id));
            Check(NotificationRegistration.AdoptEarlierName(root, exe, out _, _ => false) == "none");
            // Adopted before, with the old name's key left over: it goes, and the identity stays.
            using (var mapping = root.CreateSubKey(NotificationRegistration.MappingKey(earlier))) mapping.SetValue("NotificationGUID", id);
            Check(NotificationRegistration.AdoptEarlierName(root, exe, out _, _ => false) == "adopted" && !Has(NotificationRegistration.MappingKey(earlier)) &&
                NotificationRegistration.AppIdFor(root, exe) == id && Has(NotificationRegistration.ClassRoot + clsid));

            // Both names registered on their own (a downgrade and back): the old one's identity and activator go.
            var (oldId, oldClsid) = Register(earlier);
            Check(NotificationRegistration.AdoptEarlierName(root, exe, out _, _ => false) == "old_removed");
            Check(!Has(NotificationRegistration.IdentityRoot + oldId) && !Has(NotificationRegistration.ClassRoot + oldClsid) && !Has(NotificationRegistration.MappingKey(earlier)));
            Check(NotificationRegistration.AppIdFor(root, exe) == id && Has(NotificationRegistration.IdentityRoot + id) && Has(NotificationRegistration.ClassRoot + clsid));
            // An activator that starts some other program is not this one's: nothing of that identity is touched.
            var (foreignId, foreignClsid) = Register(earlier);
            using (var server = root.CreateSubKey(NotificationRegistration.ClassRoot + foreignClsid + @"\LocalServer32")) server.SetValue(null, $"\"C:\\Other\\Other.exe\"{activation}");
            Check(NotificationRegistration.AdoptEarlierName(root, exe, out _, _ => false) == "old_removed" &&
                Has(NotificationRegistration.IdentityRoot + foreignId) && Has(NotificationRegistration.ClassRoot + foreignClsid));
            // A value that is not a GUID never becomes a key to read or delete.
            using (var mapping = root.CreateSubKey(NotificationRegistration.MappingKey(earlier))) mapping.SetValue("NotificationGUID", @"..\..\CLSID");
            Check(NotificationRegistration.AppIdFor(root, earlier) is null && NotificationRegistration.AdoptEarlierName(root, exe, out _, _ => false) == "none");
            Check(NotificationRegistration.AdoptEarlierName(root, earlier, out _, _ => false) == "none");


            // Wired: adopted before the Windows App SDK registers, never in a development copy, logged when it did anything;
            // reminders find the identity the same way.
            var toasts = Source(@"src\MessageLink.App\Services\WindowsNotifications.cs");
            var isolated = toasts.IndexOf("if (AppPaths.IsIsolated)", StringComparison.Ordinal);
            var adopt = toasts.IndexOf("AdoptEarlierIdentity();", StringComparison.Ordinal);
            Check(isolated > 0 && adopt > isolated && adopt < toasts.IndexOf("AppNotificationManager.Default.Register(\"Message Link\"", StringComparison.Ordinal));
            Check(toasts.Contains("AppLog.Write($\"notifications identity outcome={outcome}\"", StringComparison.Ordinal));
            Check(Source(@"src\MessageLink.App\Services\WindowsScheduledNotifications.cs").Contains("NotificationRegistration.AppIdFor(Registry.CurrentUser, exe)", StringComparison.Ordinal));
            Console.WriteLine("PASS Notifications keep one identity across the rename, and its activator starts MessageLink.exe");
        }
        finally
        {
            root.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(scratch, throwOnMissingSubKey: false);
        }
    }

    private static string Source(string relative) => File.ReadAllText(Path.Combine(RepositoryRoot(), relative)).Replace("\r\n", "\n", StringComparison.Ordinal);

    // The app's code is the app project, the client library it is built on and the backend library it hosts.
    private static IEnumerable<string> AppSources() => new[] { "MessageLink.App", "MessageLink.Client", "MessageLink.Backends" }
        .SelectMany(project => Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", project), "*.cs", SearchOption.AllDirectories));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Messages name regression at line {line}"); }
}
