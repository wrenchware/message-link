using System.Reflection;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Server;
using MessageLink.Server.Windows;

// MessageLinkServer.exe's skeleton: one host per data root through the lease, the server's project carrying neither the
// Windows App SDK nor WinUI, and nothing a person can see saying the project's code name. The server itself is a
// Windows program the harness cannot start, so its own checks are on its files and on the small pieces that are plain
// C# (the arguments, linked here).
internal static class ServerHostChecks
{
    public static Task RunAsync()
    {
        Lease();
        AppRunning();
        Arguments();
        OpeningLine();
        Project();
        VisibleNames();
        DefaultRoot();
        RealDataAliases();
        KeptProfile();
        Preferences();
        LogNames();
        Stopping();
        Tooling();
        return Task.CompletedTask;
    }

    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts]));

    // The server opens the installed app's real accounts only once this PC runs its own server; the app itself never
    // hosts them.
    private static void DefaultRoot()
    {
        var server = Source("src", "MessageLink.Server.Windows", "Program.cs");
        var refusal = server.IndexOf("if (!AppPaths.IsScratch && !MoveMarker.ServerMayOpen(AppPaths.DataRoot)) return 3;", StringComparison.Ordinal);
        Check(refusal > 0);
        // Ahead of everything that opens, takes or writes anything of the server's: the lease, the log, the marker and
        // the composition.
        foreach (var later in new[] { "AppRunning()", "ServerLease.TryAcquire", "AppLog.UseFile", "RunMarker.Begin", "new ServerRun" })
            Check(refusal < server.IndexOf(later, StringComparison.Ordinal), later);
        Check(server.Contains("File.AppendAllText(AppPaths.Combine(\"server.log\")", StringComparison.Ordinal));
        // The real data named by hand is still the real data, in any case, with or without a trailing separator.
        Check(AppPaths.IsRealData(AppPaths.DefaultRoot) && AppPaths.IsRealData(AppPaths.DefaultRoot.ToUpperInvariant() + Path.DirectorySeparatorChar)
            && AppPaths.IsRealData(Path.Combine(AppPaths.DefaultRoot, "Server")), "a hand-named real data folder passes for a scratch root");
        // The app hosts nothing: it never registers the providers and takes no host lease, so the server is the only
        // process that can run the real accounts. The refusal stays all the same.
        var app = new[] { "MessageLink.App", "MessageLink.Client" }.SelectMany(project => Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", project), "*.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), "//[^\\r\\n]*", "")).ToList();
        Check(!app.Any(text => text.Contains("ServerLease", StringComparison.Ordinal) || System.Text.RegularExpressions.Regex.IsMatch(text, "\\bAddBackends\\b")), "the app hosts the providers again");
        Console.WriteLine("PASS The server refuses the default data root before it opens anything unless this PC was switched to its own server, and the app never hosts the providers");
    }

    // A scratch root that is a junction or symbolic link to the real folder (or to a folder above it) is the real data.
    // Path.GetFullPath does not follow links, so the roots are compared as the file system names them. The stand-in for
    // the real folder is a temp folder passed in: nothing here opens the real folder, and the negatives below use
    // the stand-in too for that reason.
    private static void RealDataAliases()
    {
        var parent = Path.Combine(Path.GetTempPath(), "messages-realdata-" + Guid.NewGuid().ToString("N"));
        var real = Path.Combine(parent, "Message Link");
        var scratch = Path.Combine(parent, "scratch");
        var links = new List<string>();
        try
        {
            Directory.CreateDirectory(Path.Combine(real, "Server"));
            Directory.CreateDirectory(Path.Combine(scratch, "plain"));
            string[] roots = [real];
            bool Real(string path) => AppPaths.IsRealData(path, roots);

            // Plain folders, and look-alikes, are scratch; the stand-in and what is inside it are real, in any case and
            // with a trailing separator.
            Check(Real(real) && Real(real.ToUpperInvariant() + Path.DirectorySeparatorChar) && Real(Path.Combine(real, "Server", "deeper", "still")), "the stand-in for the real folder");
            Check(!Real(Path.Combine(scratch, "plain")) && !Real(Path.Combine(scratch, "plain", "not-yet")) && !Real(real + " 2") && !Real(scratch)
                && !Real(Path.Combine(Path.GetTempPath(), "messages-scratch")), "a plain folder counted as the real data");

            // A junction to the real folder: itself, a folder beneath it that exists, one that does not, in another
            // case.
            var junction = Path.Combine(scratch, "junction");
            Check(MakeJunction(junction, real), "mklink /J failed");
            links.Add(junction);
            Check(Real(junction) && Real(junction + Path.DirectorySeparatorChar) && Real(junction.ToUpperInvariant()) && Real(Path.Combine(junction, "Server"))
                && Real(Path.Combine(junction, "Server", "made-later")) && Real(Path.Combine(junction, "never", "made")), "a junction to the real folder passed for scratch");

            // A junction to the folder above the real one: the real folder is reached through it by name.
            var above = Path.Combine(scratch, "above");
            Check(MakeJunction(above, parent), "mklink /J (parent) failed");
            links.Add(above);
            Check(Real(Path.Combine(above, "Message Link")) && Real(Path.Combine(above, "Message Link", "Server")) && Real(Path.Combine(above, "message link", "x")), "a junction above the real folder passed for scratch");
            Check(!Real(above) && !Real(Path.Combine(above, "scratch", "plain")), "a junction to the parent made the parent real");

            // A junction to a junction.
            var chain = Path.Combine(scratch, "chain");
            Check(MakeJunction(chain, junction), "mklink /J (chain) failed");
            links.Add(chain);
            Check(Real(chain) && Real(Path.Combine(chain, "Server", "x")), "a chain of junctions passed for scratch");

            // A symbolic link, where this account may make one (it needs Developer Mode or an elevated token).
            var symlink = Path.Combine(scratch, "symlink");
            try
            {
                Directory.CreateSymbolicLink(symlink, real);
                links.Add(symlink);
                Check(Real(symlink) && Real(Path.Combine(symlink, "Server")) && Real(Path.Combine(symlink, "new")), "a symbolic link to the real folder passed for scratch");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.WriteLine("NOTE no symbolic link could be made here; the junction cases stand for it"); }

            // The same directory is the same file ID however it is reached, which is what catches a route whose name
            // does not match.
            Check(FinalPath.TryIdentity(real) is { } id && FinalPath.TryIdentity(junction) == id && FinalPath.TryIdentity(chain) == id && FinalPath.TryIdentity(Path.Combine(scratch, "plain")) != id
                && FinalPath.TryIdentity(Path.Combine(real, "missing")) is null, "folder identity");
            Check(string.Equals(FinalPath.Resolve(Path.Combine(junction, "gone")), Path.Combine(FinalPath.Resolve(real), "gone"), StringComparison.OrdinalIgnoreCase), "resolved path");

            // Not knowing is real: a path whose drive is not there cannot be resolved at all.
            var missing = Enumerable.Range('D', 'Z' - 'D' + 1).Select(letter => $"{(char)letter}:\\").FirstOrDefault(drive => !Directory.Exists(drive) && !DriveInfo.GetDrives().Any(d => d.Name.Equals(drive, StringComparison.OrdinalIgnoreCase)));
            Check(missing is null || Real(Path.Combine(missing, "scratch")), "an unresolvable path passed for scratch");
            Console.WriteLine("PASS A scratch data root that is a junction or link to the real folder, or reaches it through a folder above, is the real data; plain folders stay scratch");
        }
        finally
        {
            // Links first, so the recursive delete never follows one.
            foreach (var link in links.AsEnumerable().Reverse()) try { Directory.Delete(link); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            try { Directory.Delete(parent, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool MakeJunction(string link, string target)
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J");
        start.ArgumentList.Add(link);
        start.ArgumentList.Add(target);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }

    // A host must not forget a kept browser profile whose folder is there: the restore writes the session back after it
    // starts. The browser answers whether one is there from the disk (WebViewGoogleBrowser.HasProfile, the same on the
    // server and in the app), whatever it can or cannot load.
    private static bool HasProfile(string id, string service = MessageLink.App.GoogleSignInProfile.VoiceService) => MessageLink.App.GoogleSignInProfile.TryOpen(id, out _, service);

    private static void KeptProfile()
    {
        var voice = MessageLink.App.GoogleSignInProfile.CreateAttempt();
        var messages = MessageLink.App.GoogleSignInProfile.CreateAttempt(MessageLink.App.GoogleSignInProfile.MessagesService);
        try
        {
            // As the app answers (WebViewGoogleBrowser): whether the kept profile's folder is there, for the service
            // asked about.
            Check(HasProfile(voice.Id) && !HasProfile(voice.Id, MessageLink.App.GoogleSignInProfile.MessagesService));
            Check(HasProfile(messages.Id, MessageLink.App.GoogleSignInProfile.MessagesService) && !HasProfile(messages.Id));
            Check(!HasProfile(Guid.NewGuid().ToString("N")) && !HasProfile("..") && !HasProfile(""));

            // The restore keeps a saved id while its folder is there, whatever the browser says, and lets go of one
            // whose folder is gone.
            var saved = new GoogleVoiceAccounts.SavedSession("+15550100", new Dictionary<string, string> { ["SID"] = "s" }, voice.Id);
            Check(GoogleVoiceAccounts.WithLiveProfile(saved).ProfileId == voice.Id);
            Check(GoogleVoiceAccounts.WithLiveProfile(saved with { ProfileId = Guid.NewGuid().ToString("N") }).ProfileId is null);
            Check(GoogleVoiceAccounts.WithLiveProfile(saved with { ProfileId = null }).ProfileId is null);
            var restore = Source("src", "MessageLink.Backends", "Services", "GoogleVoice", "GoogleVoiceAccounts.cs");
            var from = restore.IndexOf("public async Task<IReadOnlyList<string>> RestoreAsync", StringComparison.Ordinal);
            Check(from > 0 && restore.IndexOf("saved = WithLiveProfile(saved);", from, StringComparison.Ordinal) > from);
            Check(!restore[from..restore.IndexOf("public async Task<GoogleVoiceAccount> AddAsync", from, StringComparison.Ordinal)].Contains("browser.HasProfile", StringComparison.Ordinal));
        }
        finally
        {
            MessageLink.App.GoogleSignInProfile.DeleteAsync(voice.Id).GetAwaiter().GetResult();
            MessageLink.App.GoogleSignInProfile.DeleteAsync(messages.Id, MessageLink.App.GoogleSignInProfile.MessagesService).GetAwaiter().GetResult();
        }
        Check(!HasProfile(voice.Id));
        // The one browser the app and the server share answers it exactly so, and the server composes that one (no
        // stand-in that says no).
        var browser = Source("src", "MessageLink.Windows", "WebViewGoogleBrowser.cs");
        Check(browser.Contains("HasProfile(string profileId, string service = GoogleSignInProfile.VoiceService) =>\n        GoogleSignInProfile.TryOpen(profileId, out _, service);", StringComparison.Ordinal)
            || browser.Contains("HasProfile(string profileId, string service = GoogleSignInProfile.VoiceService) =>\r\n        GoogleSignInProfile.TryOpen(profileId, out _, service);", StringComparison.Ordinal));
        Check(Source("src", "MessageLink.Server.Windows", "WindowsServerStartup.cs").Contains("new WebViewGoogleBrowser(sta), new MessengerSealedCells(),", StringComparison.Ordinal));
        Console.WriteLine("PASS The server's browser answers whether a kept profile is there as the app's does, and a restore keeps a saved profile id whose folder exists");
    }

    // The diagnostics switch is the app's, in the file the app writes it to.
    private static void Preferences()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-prefs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, ServerPreferences.FileName);
            Check(ServerPreferences.RecordDiagnostics(file));
            File.WriteAllText(file, "{\"KeepRunningInTray\":false}");
            Check(ServerPreferences.RecordDiagnostics(file));
            File.WriteAllText(file, "{\"RecordDiagnostics\":null}");
            Check(ServerPreferences.RecordDiagnostics(file));
            File.WriteAllText(file, "{\"RecordDiagnostics\":true}");
            Check(ServerPreferences.RecordDiagnostics(file));
            File.WriteAllText(file, "{\"RecordDiagnostics\":false}");
            Check(!ServerPreferences.RecordDiagnostics(file));
            // A file that is there and cannot be read says nothing the server can rely on, so it records nothing.
            File.WriteAllText(file, "{\"RecordDiagnostics\":tr");
            Check(!ServerPreferences.RecordDiagnostics(file));
            File.WriteAllText(file, "");
            Check(!ServerPreferences.RecordDiagnostics(file));
        }
        finally { Directory.Delete(folder, true); }

        // The names the app writes and the server reads are the same ones.
        var app = Source("src", "MessageLink.App", "Services", "AppPreferences.cs");
        Check(app.Contains("AppPaths.Combine(\"" + ServerPreferences.FileName + "\")", StringComparison.Ordinal) && app.Contains("bool? RecordDiagnostics = null", StringComparison.Ordinal));
        Check(app.Contains("public static void Apply() => Diagnostics.Recording = RecordDiagnostics;", StringComparison.Ordinal));
        // Before the first line of any log, the refusals included.
        var server = Source("src", "MessageLink.Server.Windows", "Program.cs");
        var apply = server.IndexOf("ServerPreferences.Apply();", StringComparison.Ordinal);
        Check(apply > 0 && apply < server.IndexOf("AppRunning()", StringComparison.Ordinal) && apply < server.IndexOf("AppLog.UseFile", StringComparison.Ordinal));
        Console.WriteLine("PASS The server records nothing when the app's diagnostics switch is off, read from the app's own preferences file before any log is written");
    }

    // The server's provider logs are not the window's: a server run must not move the window's app.log to .previous.
    private static void LogNames()
    {
        var before = Diagnostics.ProviderLogFile;
        try
        {
            Check(before == "app.log" && Diagnostics.SignInHistoryFile == "sign-in-history.log");
            var program = Source("src", "MessageLink.Server.Windows", "Program.cs");
            var named = System.Text.RegularExpressions.Regex.Match(program, "Diagnostics\\.ProviderLogFile = \"([^\"]+)\";");
            Check(named.Success && named.Groups[1].Value != Diagnostics.WindowProviderLog);
            Diagnostics.ProviderLogFile = named.Groups[1].Value;
            Check(Diagnostics.SignInHistoryFile != "sign-in-history.log" && MessageLink.App.Services.Instagram.InstagramLog.FilePath.EndsWith(Path.Combine("Instagram", named.Groups[1].Value), StringComparison.Ordinal));
            Check(MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.HistoryFile.EndsWith(Diagnostics.SignInHistoryFile, StringComparison.Ordinal));
        }
        finally { Diagnostics.ProviderLogFile = before; }
        // Each provider's log takes its file name from the one place, not from a name of its own.
        foreach (var log in new[] { "GoogleMessages/GoogleMessagesLog.cs", "GoogleVoice/GoogleVoiceLog.cs", "Messenger/MessengerLog.cs", "Instagram/InstagramLog.cs" })
        {
            var text = Source("src", "MessageLink.Backends", "Services", log);
            Check(text.Contains("Diagnostics.ProviderLogFile", StringComparison.Ordinal) && !text.Contains("\"app.log\")", StringComparison.Ordinal), log);
        }
        Console.WriteLine("PASS The server's provider logs and sign-in history have names of their own, so a server run never rotates the window's logs");
    }

    // A stop that comes while the server starts, and the windows messages around it.
    private static void Stopping()
    {
        var run = Source("src", "MessageLink.Server.Windows", "ServerRun.cs");
        // The restore is not begun when stopping has, and stopping says so before it waits for the restore.
        Check(run.Contains("options.Connects && !stop.IsCancellationRequested", StringComparison.Ordinal));
        var stopAsync = run[run.IndexOf("public async Task StopAsync", StringComparison.Ordinal)..];
        var cancel = stopAsync.IndexOf("stop.Cancel();", StringComparison.Ordinal);
        Check(cancel > 0 && cancel < stopAsync.IndexOf("HelperConnection.RefuseStarts = true;", StringComparison.Ordinal)
            && stopAsync.IndexOf("HelperConnection.RefuseStarts = true;", StringComparison.Ordinal) < stopAsync.IndexOf("starting.WaitAsync", StringComparison.Ordinal));
        var startup = Source("src", "MessageLink.Server.Windows", "WindowsServerStartup.cs");
        // Voice and Google restored by the PC's restore, the feed shut once the stop has begun; a step begun after the
        // stop starts nothing (asked of the composed servers, ServerCompositionChecks).
        Check(startup.Contains("server.RestoreVoiceAsync(stop)", StringComparison.Ordinal) && startup.Contains("server.RestoreGoogleAsync(stop, signIn.BeginConnect)", StringComparison.Ordinal)
            && startup.Contains("if (!stop.IsCancellationRequested) server.OpenFeed();", StringComparison.Ordinal));

        var shell = Source("src", "MessageLink.Server.Windows", "ServerShell.cs");
        // One stop, however many paths ask; the end of the session blocks and pumps as the app's does; only the stop's
        // own end destroys the window.
        Check(shell.Contains("lock (stopGate)", StringComparison.Ordinal) && shell.Contains("if (shell.finished) Native.DestroyWindow(handle);", StringComparison.Ordinal));
        Check(shell.Contains("Native.ShutdownBlockReasonCreate(window", StringComparison.Ordinal) && shell.Contains("Native.PeekMessageW(", StringComparison.Ordinal));
        Check(shell.Contains("lifecycle.SessionEnd();", StringComparison.Ordinal) &&
            shell.Contains("public void StopForPackage(string reason)", StringComparison.Ordinal) &&
            shell.Contains("BeginStop(reason, ShutdownBudget.Session);", StringComparison.Ordinal) &&
            run.Contains("PackageWatch.Start(shell.StopForPackage, AppLog.Write);", StringComparison.Ordinal) &&
            run.Contains("packageWatch?.Dispose();", StringComparison.Ordinal) &&
            run.Contains("Interlocked.Exchange(ref sessionQueried, 1);", StringComparison.Ordinal) &&
            run.Contains("Interlocked.Exchange(ref sessionQueried, 0);", StringComparison.Ordinal) &&
            run.Contains("public bool RestartRequested => Volatile.Read(ref restartRequested) == 1 && Volatile.Read(ref sessionQueried) == 0 && Volatile.Read(ref sessionEnded) == 0;", StringComparison.Ordinal),
            "a session query, end, or package teardown does not stop cleanly or suppress self-restart");
        var watch = Source("src", "MessageLink.Server.Windows", "PackageWatch.cs");
        Check(watch.Contains("PackageCatalog.OpenForCurrentPackage()", StringComparison.Ordinal) &&
            watch.Contains("catalog.PackageUninstalling +=", StringComparison.Ordinal) &&
            watch.Contains("catalog.PackageUpdating +=", StringComparison.Ordinal) &&
            watch.Contains("catalog.PackageStatusChanged +=", StringComparison.Ordinal),
            "PackageWatch does not subscribe to current-package lifecycle events");
        var localLink = Source("src", "MessageLink.App", "Services", "LocalLink.cs");
        Check(localLink.Contains("allowBreakaway: !AppPaths.IsPackaged", StringComparison.Ordinal),
            "packaged LocalServer.Start breaks out of Windows' package job");
        var program = Source("src", "MessageLink.Server.Windows", "Program.cs");
        Check(program.Contains("ServerStarting()", StringComparison.Ordinal) && program.Contains("waited < 5000", StringComparison.Ordinal));
        Console.WriteLine("PASS A stop that races the start begins no restore, refuses new helpers first, is one stop, suppresses self-restart on session end, and the session end blocks and pumps; --quit waits for a starting server's window");
    }

    private static void Lease()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-lease-" + Guid.NewGuid().ToString("N"));
        var other = Path.Combine(Path.GetTempPath(), "messages-lease-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = ServerLease.TryAcquire(root);
            Check(first is not null);
            // A second server on the same root is refused while the first lives, however it asks.
            Check(ServerLease.TryAcquire(root) is null);
            Check(ServerLease.TryAcquire(root) is null);
            // Another root is another account set.
            using (var elsewhere = ServerLease.TryAcquire(other)) Check(elsewhere is not null);
            first!.Dispose();
            first.Dispose();
            // Released on dispose: the next server takes it, and the file is left in place for it.
            Check(File.Exists(Path.Combine(root, ServerLease.FileName)));
            using (var second = ServerLease.TryAcquire(root))
            {
                Check(second is not null);
                Check(ServerLease.TryAcquire(root) is null);
            }
            Console.WriteLine("PASS The host lease is taken by one holder per data root, refuses a second and is released on dispose");

            // A file a dead process left (its lock went with it, whatever it says) is taken as if it were new.
            File.WriteAllText(Path.Combine(root, ServerLease.FileName), "12345 left behind by a process that no longer runs");
            using (var stale = ServerLease.TryAcquire(root)) Check(stale is not null);
            Directory.CreateDirectory(Path.Combine(other, "nested"));
            using (var nested = ServerLease.TryAcquire(Path.Combine(other, "nested", "new"))) Check(nested is not null && Directory.Exists(Path.Combine(other, "nested", "new")));
            Console.WriteLine("PASS A lease file left by a dead process is taken, and a root that does not exist yet is made");
        }
        finally
        {
            foreach (var folder in new[] { root, other }) if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    // Until the window takes the server lease, the server refuses a data root the window is using, by the mutex the
    // window holds. The window and the server must name it through the same derivation, or the refusal would watch a
    // name nobody holds.
    private static void AppRunning()
    {
        var root = RepositoryRoot();
        Check(AppPaths.AppDataLockName == @"Local\MessageLink.Data" + AppPaths.InstanceSuffix);
        // The single-instance key carries the same suffix, so a development copy or a package has a key of its own as
        // it has a lock.
        Check(AppPaths.InstanceKey == "MessageLink.Main" + AppPaths.InstanceSuffix);
        var app = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "Program.cs"));
        Check(app.Contains("new Mutex(false, MessageLink.App.Services.AppPaths.AppDataLockName)", StringComparison.Ordinal) && !app.Contains("Local\\MessageLink.Data", StringComparison.Ordinal));
        Check(app.Contains("AppInstance.FindOrRegisterForKey(MessageLink.App.Services.AppPaths.InstanceKey)", StringComparison.Ordinal) && !app.Contains("\"" + EarlierNames.Code + ".Main\"", StringComparison.Ordinal));
        var server = File.ReadAllText(Path.Combine(root, "src", "MessageLink.Server.Windows", "Program.cs"));
        Check(server.Contains("Mutex.TryOpenExisting(AppPaths.AppDataLockName", StringComparison.Ordinal) && server.Contains("Refused(\"app_running\")", StringComparison.Ordinal));
        // The server looks before it takes its own lease, so a refusal leaves nothing of the server's behind.
        Check(server.IndexOf("AppRunning()", StringComparison.Ordinal) < server.IndexOf("ServerLease.TryAcquire", StringComparison.Ordinal));
        // A held mutex of that name is found by the same call the server makes; a name nobody holds is not.
        var name = @"Local\Messages.Harness." + Guid.NewGuid().ToString("N");
        using (new Mutex(false, name))
        {
            Check(Mutex.TryOpenExisting(name, out var found));
            found!.Dispose();
            Check(!Mutex.TryOpenExisting(name + "x", out _));
        }
        Check(!Mutex.TryOpenExisting(name, out _));
        Console.WriteLine("PASS The server refuses a data root the window is running on, by the window's own data mutex, named through one derivation");
    }

    private static void Arguments()
    {
        Check(ServerOptions.Parse([]) == new ServerOptions(false, false, false, null));
        Check(ServerOptions.Parse(["--quit"]).Quit);
        Check(ServerOptions.Parse(["--background", "--restore"]) == new ServerOptions(false, true, true, null));
        Check(ServerOptions.Parse(["--owner", "4242"]).OwnerPid == 4242);
        // An owner that is not a process id, or is missing, is ignored rather than guessed at; unknown words change
        // nothing.
        Check(ServerOptions.Parse(["--owner", "abc"]).OwnerPid is null && ServerOptions.Parse(["--owner", "-5"]).OwnerPid is null && ServerOptions.Parse(["--owner"]).OwnerPid is null);
        Check(ServerOptions.Parse(["--surprise", "x"]) == ServerOptions.Parse([]));
        // Connecting is opt-in: a bare start restores nothing.
        Check(!ServerOptions.Parse(["--background", "--owner", "7"]).Restore);
        Console.WriteLine("PASS The server's arguments: quit, background, owner and restore are read; nothing connects unless --restore is given");
    }

    private static void OpeningLine()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "server.log");
            LogRotation.StartFresh(path, "server log opened");
            Check(File.ReadAllText(path).TrimEnd().EndsWith(" server log opened", StringComparison.Ordinal));
            LogRotation.StartFresh(path);
            Check(File.ReadAllText(path).TrimEnd().EndsWith(" app started", StringComparison.Ordinal) && File.Exists(LogRotation.PreviousPath(path)));
            Console.WriteLine("PASS A log opens with the line its process chose, and the app's stays 'app started'");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static string Strip(string xml) => Regex.Replace(xml, "<!--.*?-->", "", RegexOptions.Singleline);

    // The server draws nothing and ships no Windows App SDK, so the project, its packages, its sources and its built
    // assembly may name none of it.
    private static void Project()
    {
        var root = RepositoryRoot();
        var folder = Path.Combine(root, "src", "MessageLink.Server.Windows");
        var text = File.ReadAllText(Path.Combine(folder, "MessageLink.Server.Windows.csproj"));
        var project = Strip(text);
        Check(project.Contains("<OutputType>WinExe</OutputType>", StringComparison.Ordinal) && project.Contains("<AssemblyName>MessageLinkServer</AssemblyName>", StringComparison.Ordinal));
        Check(Regex.IsMatch(project, "<TargetFramework>net10\\.0-windows10\\.0\\.\\d+\\.0</TargetFramework>"));
        // WebView2 is the Google renewal's browser, reached only through MessageLink.Windows: the project may set the
        // one property that selects its WinRT form and names nothing else of it. The App SDK, WinUI and XAML stay out.
        foreach (var word in new[] { "WindowsAppSDK", "WinUI", "UseWPF", "UseWindowsForms", ".xaml" })
            Check(!project.Contains(word, StringComparison.OrdinalIgnoreCase), "the server's project names " + word);
        Check(!project.Replace("<WebView2EnableCsWinRTProjection>true</WebView2EnableCsWinRTProjection>", "", StringComparison.Ordinal).Contains("WebView2", StringComparison.OrdinalIgnoreCase),
            "the server's project names WebView2 beyond its projection switch");
        // Host.Network: the network door and page on 127.0.0.1 and the tailnet, the one place ASP.NET Core reaches this
        // program.
        var allowed = new[] { "Core", "Protocol", "Backends", "Presentation", "Storage", "Server", "Server.Network", "Windows" };
        var references = Regex.Matches(project, "ProjectReference Include=\"([^\"]+)\"").Select(match => match.Groups[1].Value).ToList();
        foreach (var reference in references)
            Check(allowed.Any(name => reference.EndsWith($"MessageLink.{name}.csproj", StringComparison.Ordinal)), "the server references " + reference);
        // Not the app: the server must stay free of everything that draws.
        Check(!references.Any(reference => reference.Contains("MessageLink.App", StringComparison.Ordinal)));
        var locks = File.ReadAllText(Path.Combine(folder, "packages.lock.json"));
        Check(!Regex.IsMatch(locks, "\"(Microsoft\\.WindowsAppSDK|Microsoft\\.WinUI)[^\"]*\""), "the server's packages include the App SDK or WinUI");
        // WebView2 arrives only through the browser library, as a package it carries (the one the app resolves too),
        // never as the server's own choice.
        var library = Strip(File.ReadAllText(Path.Combine(root, "src", "MessageLink.Windows", "MessageLink.Windows.csproj")));
        var webView = Regex.Match(library, "<PackageReference Include=\"Microsoft\\.Web\\.WebView2\" Version=\"([^\"]+)\" />").Groups[1].Value;
        Check(webView.Length > 0 && Regex.IsMatch(locks, "\"Microsoft\\.Web\\.WebView2\": \\{\\s*\"type\": \"Transitive\",\\s*\"resolved\": \"" + Regex.Escape(webView) + "\""), "the server's WebView2 is not the browser library's transitive " + webView);
        foreach (var source in Sources(folder))
            Check(!Regex.IsMatch(File.ReadAllText(source), "Microsoft\\.(UI|Windows\\.(AppLifecycle|AppNotifications|ApplicationModel|PushNotifications|Storage|Management|Security|System)|Web\\.WebView2)"),
                Path.GetFileName(source) + " names the App SDK, WinUI or WebView2");

        var built = Directory.Exists(Path.Combine(folder, "bin"))
            ? Directory.EnumerateFiles(Path.Combine(folder, "bin"), "MessageLinkServer.dll", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        Check(built is not null, "the server is not built; build the solution before the harness");
        using (var stream = File.OpenRead(built!))
        using (var pe = new System.Reflection.PortableExecutable.PEReader(stream))
        {
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            var names = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToList();
            // Microsoft.Win32.Primitives: the runtime's home of Win32Exception, which starting the browser for a Google
            // Messages sign-in can throw.
            var known = new[] { "System.", "MessageLink.", "netstandard", "mscorlib", "WinRT.Runtime", "Microsoft.Windows.SDK.NET", "Microsoft.Extensions.DependencyInjection", "Microsoft.Win32.Primitives" };
            var foreign = names.Where(name => !known.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))).ToList();
            Check(foreign.Count == 0, "the server's assembly references " + string.Join(", ", foreign));
        }

        // The app refuses a server whose version is not its own, so the two projects name the same one. The server's
        // project reads it from the app's (tools\Release.ps1 edits only that line), so it holds no number of its own.
        Check(Regex.IsMatch(project, "<Version>[^<]*MessageLink\\.App\\.csproj[^<]*</Version>"), "the server's version is not read from the app's project");
        var appVersion = Regex.Match(Strip(File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "MessageLink.App.csproj"))), "<Version>([^<]+)</Version>").Groups[1].Value;
        var version = AssemblyName.GetAssemblyName(built!).Version?.ToString(3);
        Check(appVersion.Length > 0 && version == appVersion, $"the server is {version}, the app {appVersion}");
        // The publish takes it beside the app (Publish-App.ps1); the release script does not mention it. The stop
        // script does (Tooling).
        foreach (var file in new[] { "tools/Release.ps1" })
            if (File.Exists(Path.Combine(root, file))) Check(!File.ReadAllText(Path.Combine(root, file)).Contains("MessageLinkServer", StringComparison.Ordinal), file + " names the server");
        Console.WriteLine("PASS The server's project is a WinExe on the app's version that names neither the Windows App SDK, WinUI nor XAML, and WebView2 only as the browser library's package and its projection switch, in its project, packages, sources or built assembly");
    }

    // Everything a person can see: the program's own description, its window class, title, mutex, message and the files
    // it writes.
    private static void VisibleNames()
    {
        var root = RepositoryRoot();
        var folder = Path.Combine(root, "src", "MessageLink.Server.Windows");
        var project = Strip(File.ReadAllText(Path.Combine(folder, "MessageLink.Server.Windows.csproj")));
        foreach (var property in new[] { "AssemblyName", "Product", "AssemblyTitle", "Description", "Company", "Title" })
            if (Regex.Match(project, $"<{property}>([^<]*)</{property}>") is { Success: true } found)
                Check(!found.Groups[1].Value.Contains(EarlierNames.Code, StringComparison.OrdinalIgnoreCase), property + " says the code name");
        Check(Regex.Match(project, "<Product>([^<]*)</Product>").Groups[1].Value == "Message Link Server" && Regex.Match(project, "<AssemblyTitle>([^<]*)</AssemblyTitle>").Groups[1].Value == "Message Link Server");
        // No string the server holds says the code name (the environment variable's name is upper-case and is not
        // shown).
        var shell = File.ReadAllText(Path.Combine(folder, "ServerShell.cs"));
        foreach (var source in Sources(folder))
            Check(!Regex.IsMatch(File.ReadAllText(source), EarlierNames.InStringLiteral), Path.GetFileName(source) + " holds a string that says the code name");
        // The window's class and title are in the tray's shared file, which the app reads too to find the server's
        // window (TrayPresence); the server links it.
        var presence = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "Services", "TrayPresence.cs"));
        Check(shell.Contains("WindowClassName = TrayPresence.ServerShellClass", StringComparison.Ordinal) && shell.Contains("WindowTitle => TrayPresence.ServerShellTitle", StringComparison.Ordinal)
            && presence.Contains("ServerShellClass = \"MessageLinkServer\"", StringComparison.Ordinal) && presence.Contains("\"Message Link Server\" + AppPaths.InstanceSuffix", StringComparison.Ordinal)
            && shell.Contains("MutexName => AppPaths.ServerLockName", StringComparison.Ordinal) && shell.Contains("\"MessageLink.Server.Quit\"", StringComparison.Ordinal));
        foreach (var linked in new[] { "TrayIcon.cs", "TrayPresence.cs" })
            Check(!Regex.IsMatch(File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "Services", linked)), EarlierNames.InStringLiteral), linked + " holds a string that says the code name");
        // The app looks for the same name before it takes a held lease for a server's (ProtocolMode).
        Check(AppPaths.ServerLockName == @"Local\MessageLink.Server" + AppPaths.InstanceSuffix);
        var program = File.ReadAllText(Path.Combine(folder, "Program.cs")) + File.ReadAllText(Path.Combine(folder, "ServerRun.cs"));
        Check(program.Contains("AppLog.UseFile(\"server.log\"", StringComparison.Ordinal) && program.Contains("\"server-run.marker\"", StringComparison.Ordinal));
        // The built program's own resource: what Task Manager's Details tab and Restart Manager show.
        var exe = Directory.Exists(Path.Combine(folder, "bin"))
            ? Directory.EnumerateFiles(Path.Combine(folder, "bin"), "MessageLinkServer.exe", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        Check(exe is not null, "the server is not built; build the solution before the harness");
        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe!);
        Check(info.FileDescription == "Message Link Server" && info.ProductName == "Message Link Server");
        foreach (var value in new[] { info.FileDescription, info.ProductName, info.CompanyName, info.InternalName, info.OriginalFilename, info.Comments, info.LegalCopyright })
            Check(value is null || !value.Contains(EarlierNames.Code, StringComparison.OrdinalIgnoreCase));
        Console.WriteLine("PASS Nothing a person can see of the server (program, description, window, mutex, message, log and marker) says the project's code name");
    }

    // The stop script and the probes know the server. The script asks it to quit before it stops anything, and counts
    // only a MessageLinkServer of this publisher's.
    private static void Tooling()
    {
        var stop = Source("tools", "Stop-MessageLink.ps1");
        var app = stop.IndexOf("-ArgumentList '--quit'", StringComparison.Ordinal);
        var server = stop.IndexOf("$_.ProcessName -in $servers -and $_.Path", StringComparison.Ordinal);
        var serverQuit = stop.IndexOf("-FilePath $ask.Command -ArgumentList $ask.Argument", StringComparison.Ordinal);
        var stopping = stop.IndexOf("Stop-Process -Force", StringComparison.Ordinal);
        Check(app > 0 && server > app && serverQuit > server && stopping > serverQuit, "Stop-MessageLink.ps1 does not ask the app, then the server, before stopping");
        // A server is asked from its own path, a Store package's through its app's alias with --quit-server, never from
        // a package too old to know it (its app would open its window); the alias is the package family's own.
        Check(stop.Contains("Command = $serverPath; Argument = '--quit' }", StringComparison.Ordinal) && stop.Contains("Command = $package.Command; Argument = '--quit-server' }", StringComparison.Ordinal) &&
            stop.Contains($"Argument = '{MessageLink.Presentation.Services.LaunchCommand.QuitServerArgument}'", StringComparison.Ordinal) && stop.Contains("if ($package.Version -lt $quitServerSince)", StringComparison.Ordinal) &&
            stop.Contains(@"Microsoft\WindowsApps\$family\$alias", StringComparison.Ordinal) && stop.Contains("if (-not $package -or -not $package.Exact)", StringComparison.Ordinal),
            "Stop-MessageLink.ps1 asks a packaged server by its path, or through an alias that may be another package's");
        // Anything still running after the force stop fails the script, and the release's stop step with it.
        var verified = stop.IndexOf("while (($left = Running) -and (Get-Date) -lt $deadline)", stopping, StringComparison.Ordinal);
        Check(verified > stopping && stop.IndexOf("exit 1", verified, StringComparison.Ordinal) > verified && !stop.Contains("Start-Sleep -Milliseconds 500", StringComparison.Ordinal) &&
            Regex.IsMatch(Source("tools", "Release.ps1"), @"'Stop-MessageLink\.ps1'\)\r?\n(?:\s*#[^\r\n]*\r?\n)*\s*Native 'Stop-MessageLink\.ps1'"), "a stop that left something running does not fail the release");
        // Found by name and by the same Company check as the app; the server is asked from its own path, never a
        // name-only match.
        Check(Regex.IsMatch(stop, @"\$servers = 'MessageLinkServer', 'MessagesServer'") && Regex.IsMatch(stop, @"function Running \{[^\r\n]*\$_\.ProcessName -notin \$servers[^\r\n]*\$_\.Company -eq 'wrenchware'"), "Stop-MessageLink.ps1 counts a MessageLinkServer without the Company check");
        Check(stop.Contains("$quit.ExitCode -eq 1", StringComparison.Ordinal), "Stop-MessageLink.ps1 does not read the server's exit code");
        // A build stops only development copies: the owner's installed copy closed at every agent's build. Only an
        // install asks for it (-Installed), and the release's own stop builds, so it never does.
        Check(Regex.IsMatch(stop, @"function Running \{[^\r\n]*\$Installed -or -not \(IsInstalledCopy \$_\)") && stop.Contains(@"-like '*\WindowsApps\*') { return $true }", StringComparison.Ordinal) &&
            !Source("tools", "Release.ps1").Contains("-Installed", StringComparison.Ordinal), "Stop-MessageLink.ps1 stops the installed copy without -Installed");
        // The probes' -Protocol: set for the launched exe only and restored; the server is asked to quit, then stopped
        // only as the probe's child.
        var shared = Source("tools", "ProbeProtocol.ps1");
        Check(shared.Contains("MESSAGELINK_SERVER_EXE", StringComparison.Ordinal) && shared.Contains("-ArgumentList '--quit'", StringComparison.Ordinal) &&
            shared.Contains("$ParentId -contains [int]$_.ParentProcessId", StringComparison.Ordinal) && shared.Contains(@"src\MessageLink.Server.Windows\bin\Debug\net10.0-windows10.0.22621.0\win-x64\MessageLinkServer.exe", StringComparison.Ordinal));
        foreach (var script in new[] { "Probe-Shell.ps1", "Probe-Tray.ps1", "Probe-SessionEnd.ps1", "Run-Probes.ps1" })
        {
            var text = Source("tools", script);
            Check(Regex.IsMatch(text, script == "Probe-Tray.ps1" ? @"\[ValidateSet\('own', 'local'\)\]\[string\]\$Protocol = 'own'" : @"\[ValidateSet\('local'\)\]\[string\]\$Protocol = 'local'") && text.Contains("Enter-ProbeProtocol $Protocol $repo", StringComparison.Ordinal) &&
                text.Contains("Exit-ProbeProtocol $protocolState", StringComparison.Ordinal) && text.Contains("Stop-ProbeServer", StringComparison.Ordinal), script + " has no -Protocol");
        }
        Check(Source("tools", "Run-Probes.ps1").Contains("$Protocol", StringComparison.Ordinal) && !Source("tools", "Release.ps1").Contains("MessageLinkServer", StringComparison.Ordinal));
        Console.WriteLine("PASS Stop-MessageLink.ps1 asks the app, then the server (a packaged one through its alias), to quit before it stops anything, fails when anything outlives the force stop and counts only a MessageLinkServer that says wrenchware; the probes take -Protocol and end their own server");
    }

    private static IEnumerable<string> Sources(string folder) => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
        .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerHostChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
