using System.Runtime.CompilerServices;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;

// The Windows server running as its user (its real data, its restore pacing and its tailnet door): which data root
// MessageLinkServer.exe may open, and how a launch chooses once a PC runs its own server. Every root here is a scratch
// folder standing in for the real one (isRealData is given); the real folder is never read.
internal static class WindowsServerChecks
{
    public static async Task RunAsync()
    {
        ServerGate();
        LaunchChoice();
        Background();
        await PacingAsync();
        if (OperatingSystem.IsWindows()) RunValue();
        Tray();
        QuitAndStop();
        PageLink();
        await PageWaitsForServerAsync();
        PageWindowChromeChecks();
        NetworkSettings();
        await AdminAsync();
        Handover();
        Door();
        NetworkWiring();
        SettingsView();
        NewCopyJoinsAServer();
    }

    // A new copy runs its own server from its first launch, and its person may have one elsewhere: while nothing is set
    // up it is asked for that server, and from there on is that server's client.
    private static void NewCopyJoinsAServer()
    {
        var own = new MessageLink.App.Services.Move.ServerView(MessageLink.App.Services.Move.ServerPage.OwnServer, "127.0.0.1:8787", false);
        Check(MessageLink.App.Services.Move.ServerSetup.ForNewCopy(own, nothingSetUp: true).Page == MessageLink.App.Services.Move.ServerPage.NotSetUp);
        Check(MessageLink.App.Services.Move.ServerSetup.ForNewCopy(own, nothingSetUp: false) == own, "a copy with accounts on its own server was offered another");
        var joined = own with { Page = MessageLink.App.Services.Move.ServerPage.Joined };
        Check(MessageLink.App.Services.Move.ServerSetup.ForNewCopy(joined, nothingSetUp: true) == joined);

        var server = new string('a', 64);
        using var pc = new TestKit.Pc();
        MoveMarker.Write(pc.Root, new MoveMark(MoveState.Moved, "own", MoveMarker.LocalServer));
        Check(!OwnServerSwitch.Joined(MoveMarker.Read(pc.Root)));
        OwnServerSwitch.LeaveFor(pc.Root, server, DateTimeOffset.UtcNow);
        var mark = MoveMarker.Read(pc.Root);
        Check(OwnServerSwitch.Joined(mark) && !MoveMarker.RunsOwnServer(mark) && MessageLink.App.Services.Move.ServerSetup.PageFor(mark, true) == MessageLink.App.Services.Move.ServerPage.Joined);

        // Opened again it is that server's client, on the real data too; naming no server, it is refused rather than
        // running on its own.
        var choice = ProtocolMode.Choose(null, pc.Root, isRealData: _ => true, serverFingerprint: () => server);
        Check(choice is { Mode: HostingMode.Local, Remote: true, Refused: false, OwnServer: false }, "the joined copy's launch: " + choice);
        Check(ProtocolMode.Choose(null, pc.Root, isRealData: _ => true, serverFingerprint: () => null) is { Refused: true, Said: ProtocolMode.MovedNoServer });
        Console.WriteLine("PASS A new copy with nothing set up can join a server elsewhere and is its client from then on");
    }

    // Settings' Message Link Server on a PC that runs its own: its own server at 127.0.0.1 with its page, never the
    // screen of a server elsewhere.
    private static void SettingsView()
    {
        var none = new RemoteSettings(null, null, null);
        var own = MessageLink.App.Services.Move.ServerSetup.ViewOf(new MoveMark(MoveState.Moved, "m", MoveMarker.LocalServer), none, fromEnvironment: true, ownServerPort: 8787);
        Check(own == new MessageLink.App.Services.Move.ServerView(MessageLink.App.Services.Move.ServerPage.OwnServer, "127.0.0.1:8787", false), "the own server's view: " + own);
        Check(MessageLink.App.Services.Move.ServerSetup.ViewOf(new MoveMark(MoveState.Moved, "m", MoveMarker.LocalServer), none, false).Server is null);
        // A record the app does not open on is no state of its own; a server elsewhere is the one this PC joined.
        Check(MessageLink.App.Services.Move.ServerSetup.PageFor(new MoveMark(MoveState.Moving, "m", MoveMarker.LocalServer), false) == MessageLink.App.Services.Move.ServerPage.NotSetUp
            && MessageLink.App.Services.Move.ServerSetup.PageFor(new MoveMark(MoveState.Moving, "m", new string('a', 64)), true) == MessageLink.App.Services.Move.ServerPage.Connected);
        Check(MessageLink.App.Services.Move.ServerSetup.PageFor(new MoveMark(MoveState.Moved, "m", new string('a', 64)), true) == MessageLink.App.Services.Move.ServerPage.Joined);
        Check(MessageLink.App.Services.Move.ServerWords.RowOwnServer("127.0.0.1:8787") == "This PC runs its own Message Link Server (127.0.0.1:8787).");
        // The server's screen sends a PC that runs its own server, and a PC that joined one, to the page.
        var screen = Source("src", "MessageLink.App", "Views", "ServerScreen.cs");
        Check(!screen.Contains("ContentDialog", StringComparison.Ordinal) && screen.Contains("case ServerPage.OwnServer:", StringComparison.Ordinal) && screen.Contains("case ServerPage.Connected or ServerPage.Joined:", StringComparison.Ordinal),
            "the server's screen has lost a state");
        // A new copy with nothing set up runs its own server already: that comes first with its page, and a server
        // elsewhere waits behind an expander, its Connect not the accent button.
        Check(screen.Contains("case ServerPage.NotSetUp when newCopy:", StringComparison.Ordinal) && screen.Contains("Act(ServerWords.OpenPageButton, actions.OpenPage, accent: true)", StringComparison.Ordinal)
            && screen.Contains("if (!newCopy) primary.Style", StringComparison.Ordinal) && screen.Contains("new Expander", StringComparison.Ordinal) && screen.Contains("IsExpanded = open", StringComparison.Ordinal)
            && Source("src", "MessageLink.App", "MainWindow.Welcome.cs").Contains("ShowServerScreenAsync(elsewhere: true)", StringComparison.Ordinal),
            "a new copy's server screen doesn't put its own server first");
        Check(screen.IndexOf("case ServerPage.NotSetUp when newCopy:", StringComparison.Ordinal) < screen.IndexOf("case ServerPage.NotSetUp:", StringComparison.Ordinal),
            "the plain not-set-up case would take a new copy first");
        Check(MessageLink.App.Services.ServerStanding.Offered(new MessageLink.App.Services.ProtocolChoice(MessageLink.App.Services.HostingMode.Local, [], OwnServer: true)),
            "a PC that runs its own server isn't offered the Server screen");
        Check(Source("src", "MessageLink.App", "MainWindow.Server.cs").Contains("OpenServerPage = () => _ = App.Current.OpenServerPageAsync(),", StringComparison.Ordinal));
        Console.WriteLine("PASS Settings shows a PC that runs its own server as that, at 127.0.0.1 with Open server page; devices and joins are on its page");
    }

    // ---- The network door on Windows ----

    private static void NetworkSettings()
    {
        using var root = new Folder();
        var defaults = MessageLink.Server.Windows.ServerNetworkSettings.Load(root, isolated: false, "FIREMOTH-PC");
        Check(defaults == new MessageLink.Server.Windows.ServerNetworkSettings(MessageLink.Protocol.NetworkEndpoint.DefaultPort, false, "messagelink-firemoth-pc"), "the defaults: " + defaults);
        // A development copy takes any free port, never the installed server's.
        Check(MessageLink.Server.Windows.ServerNetworkSettings.Load(root, isolated: true, "pc").Port == 0);
        Directory.CreateDirectory(Path.Combine(root, "Server"));
        File.WriteAllText(Path.Combine(root, "Server", MessageLink.Server.Windows.ServerNetworkSettings.FileName), "{\"port\":8790,\"tailnet\":true,\"tailnetName\":\"messages-den\"}");
        Check(MessageLink.Server.Windows.ServerNetworkSettings.Load(root, true, "pc") == new MessageLink.Server.Windows.ServerNetworkSettings(8790, true, "messages-den"));
        File.WriteAllText(Path.Combine(root, "Server", MessageLink.Server.Windows.ServerNetworkSettings.FileName), "{\"port\":70000,\"tailnet\":true,\"tailnetName\":\"Not A Label!\"}");
        Check(MessageLink.Server.Windows.ServerNetworkSettings.Load(root, false, "pc") is { Port: 8787, Tailnet: true, TailnetName: "messagelink-pc" }, "a bad port or name was taken");
        File.WriteAllText(Path.Combine(root, "Server", MessageLink.Server.Windows.ServerNetworkSettings.FileName), "{broken");
        Check(MessageLink.Server.Windows.ServerNetworkSettings.Load(root, false, "pc").Tailnet == false, "a damaged file turned the tailnet on");
        var nodeFolder = Path.Combine(root, "Server", "Keys", "Tailnet");
        Directory.CreateDirectory(nodeFolder);
        File.WriteAllText(Path.Combine(nodeFolder, "tailscaled.state.sealed"), "untouched");
        Check(MessageLink.Server.Windows.ServerNetworkSettings.Load(root, false, "pc").TailnetName == "messages-pc", "an existing node's default DNS name changed");
        MessageLink.Server.Windows.ServerNetworkSettings.Save(root, new(8787, true, "custom-pc"));
        Check(MessageLink.Server.Windows.ServerNetworkSettings.Load(root, false, "different-pc").TailnetName == "custom-pc", "a saved node name changed");
        foreach (var (machine, name) in new[] { ("DESKTOP-ABC123", "messagelink-desktop-abc123"), ("--", "messagelink-server"), ("Ünïcode PC", "messagelink-n-code-pc"), (new string('x', 80), "messagelink-" + new string('x', 51)) })
            Check(MessageLink.Server.Windows.TailnetNames.ForMachine(machine) == name && MessageLink.Server.Windows.TailnetNames.IsLabel(name), machine + " gave " + MessageLink.Server.Windows.TailnetNames.ForMachine(machine));
        // The page's switch: the choice kept first, then the door; with no door beside the program (here) it says it
        // failed and the card stays off.
        using (var switched = new Folder())
        {
            var lines = new List<string>();
            var board = new MessageLink.Server.Network.TailnetBoard(false);
            var doors = new MessageLink.Server.Windows.ServerNetwork.DoorSwitch(switched, new(0, false, "messages-pc"), Path.Combine(switched, "keys"), Path.Combine(switched, "relay.sock"), board, lines.Add);
            Check(!doors.Turn(true) && !board.Enabled && lines.Contains("server tailnet refused reason=no_door") && MessageLink.Server.Windows.ServerNetworkSettings.Load(switched, true, "pc").Tailnet);
            Check(doors.Turn(false) && !board.Enabled && !MessageLink.Server.Windows.ServerNetworkSettings.Load(switched, true, "pc").Tailnet && lines.Contains("server tailnet turned on=no"));
        }
        // One relay socket per data root, in the user's own temporary folder, short enough for a Unix socket.
        var a = MessageLink.Server.Windows.ServerNetwork.RelaySocket(".A");
        Check(a != MessageLink.Server.Windows.ServerNetwork.RelaySocket(".B") && a.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase) && a.Length < 108, a);
        Console.WriteLine("PASS The Windows server's network: 127.0.0.1 on 8787 (any free port for a development copy), the tailnet door off until turned on, named messagelink-<this PC>, one relay socket per data root");
    }

    private static Task AdminAsync() => ServerAdminChecks.WindowsAdminAsync();

    private static void Handover()
    {
        using var root = new Folder();
        var paths = new MessageLink.Server.Backup.ServerBackupPaths(root, Path.Combine(root, "Server", "Keys"));
        var choice = Path.Combine(paths.Backup, "folder.txt");
        var lines = new List<string>();
        // Nothing to hand over: nothing written.
        MessageLink.Server.Windows.PcBackupHandover.Take(root, paths, choice, lines.Add);
        Check(!File.Exists(choice) && !File.Exists(paths.BackupPassword) && lines.Count == 0);
        // The PC backup's folder and sealed password become the server's, once.
        new MessageLink.App.Services.Backup.BackupSettings(Enabled: true) { Folder = @"\\nas\backups\messages" }.Save(Path.Combine(root, MessageLink.Server.Windows.PcBackupHandover.PcSettings));
        File.WriteAllBytes(Path.Combine(root, MessageLink.Server.Windows.PcBackupHandover.PcPassword), [1, 2, 3]);
        MessageLink.Server.Windows.PcBackupHandover.Take(root, paths, choice, lines.Add);
        Check(MessageLink.Server.Backup.ServerBackupService.ReadFolderChoice(choice) == @"\\nas\backups\messages" && File.ReadAllBytes(paths.BackupPassword).SequenceEqual(new byte[] { 1, 2, 3 }));
        Check(lines.SequenceEqual(["server backup handover folder=taken password=taken"]));
        // The server's own choice is never replaced by a later look.
        File.WriteAllText(choice, @"D:\Mine");
        MessageLink.Server.Windows.PcBackupHandover.Take(root, paths, choice, lines.Add);
        Check(File.ReadAllText(choice) == @"D:\Mine" && lines.Count == 1);
        Console.WriteLine("PASS The PC backup's folder and password become the Windows server's the first time it starts, and its own choice is never replaced");
    }

    private static void Door()
    {
        var start = MessageLink.Server.Linux.TailnetDoor.StartInfo(@"C:\Program Files\Messages\messages-tailnet.exe", @"C:\state", @"C:\temp\relay.sock", "messages-pc", 8787);
        // On Windows the door's environment is SystemRoot alone: no data root, no helper key, no password, no auth key.
        Check(start.Environment.Keys.SequenceEqual(["SystemRoot"], StringComparer.OrdinalIgnoreCase) && start.Environment["SystemRoot"] == Environment.GetEnvironmentVariable("SystemRoot"),
            "the door inherits more than SystemRoot: " + string.Join(",", start.Environment.Keys));
        Check(start.ArgumentList.SequenceEqual(["--state", @"C:\state", "--socket", @"C:\temp\relay.sock", "--page-socket", @"C:\temp\page.sock", "--hostname", "messages-pc", "--port", "8787"]));
        // The program is built for Windows, sealed state and all, and shipped beside the server.
        var door = Path.Combine(RepositoryRoot(), "helpers", "Tailnet", "door");
        Check(File.ReadAllText(Path.Combine(door, "store_windows.go")).Contains("windows.CryptProtectData", StringComparison.Ordinal)
            && File.ReadAllText(Path.Combine(door, "main.go")).Contains("Store: store", StringComparison.Ordinal), "the door's state is not sealed on Windows");
        Check(Source("src", "MessageLink.Server.Windows", "MessageLink.Server.Windows.csproj").Contains("helpers/Tailnet/door/bin/windows-amd64/messages-tailnet.exe", StringComparison.Ordinal)
            && Source("installer", "Publish-App.ps1").Contains("'messages-tailnet.exe'", StringComparison.Ordinal)
            && Source("tools", "New-ThirdPartyNotices.ps1").Contains("Exe = 'messages-tailnet.exe'", StringComparison.Ordinal), "the door is not shipped, required or listed with its licences");
        Check(Source("tools", "Stop-MessageLink.ps1").Contains("'instagram-helper', 'messages-tailnet'", StringComparison.Ordinal), "Stop-MessageLink.ps1 does not look for the door");
        // ASP.NET Core in the server brings the runtime pack's ahead-of-time build of the two dependency-injection
        // assemblies the app takes from NuGet at the same release: named, the same assembly and file version only, the
        // app's copy kept (nothing overwritten), never any other file that differs.
        var installer = Source("installer", "Publish-App.ps1");
        Check(installer.Contains("$sameBuildAllowed = 'Microsoft.Extensions.DependencyInjection.dll', 'Microsoft.Extensions.DependencyInjection.Abstractions.dll'", StringComparison.Ordinal)
            && installer.Contains("[Reflection.AssemblyName]::GetAssemblyName($file.FullName).Version -eq [Reflection.AssemblyName]::GetAssemblyName($existing).Version", StringComparison.Ordinal)
            && installer.Contains("$file.VersionInfo.FileVersion -eq (Get-Item -LiteralPath $existing).VersionInfo.FileVersion", StringComparison.Ordinal)
            && !installer.Contains("Copy-Item -LiteralPath (Join-Path $serverStage $newer)", StringComparison.Ordinal)
            && installer.Contains("else { $differing.Add($relative) }", StringComparison.Ordinal), "the publish takes a differing file it should refuse");
        // Both programs name the same release of them, so the only difference left is how each was compiled ahead of
        // time: the runtime floor's release (Directory.Build.targets), as the server's ASP.NET Core runtime pack brings
        // that one (an installer refuses 10.0.14 beside a 10.0.15 floor).
        var floor = System.Text.RegularExpressions.Regex.Match(Source("Directory.Build.targets"), "LatestRuntimeFrameworkVersion=\"([0-9.]+)\"").Groups[1].Value;
        Check(floor.Length > 0, "Directory.Build.targets names no runtime floor");
        foreach (var project in new[] { "MessageLink.App", "MessageLink.Server.Windows" })
            Check(Source("src", project, project + ".csproj").Contains($"Include=\"Microsoft.Extensions.DependencyInjection\" Version=\"{floor}\"", StringComparison.Ordinal), project + " is not on the runtime floor " + floor);
        Console.WriteLine("PASS The tailnet door runs on Windows with SystemRoot as its whole environment, its node's keys sealed with DPAPI, and ships beside the server with its modules' licences listed");
    }

    // The certificate's key sealed on Windows: never PEM on disk, the same certificate across starts, a plain one
    // sealed in place, and the backup still holding it unsealed.
    private static void SealedTlsKey()
    {
        using var root = new Folder();
        var protector = new TestKit.XorProtector();
        var lines = new List<string>();
        using var first = MessageLink.Server.Network.ServerCertificate.LoadOrCreate(root, ["127.0.0.1"], lines.Add, protector);
        var keyFile = Path.Combine(root, "tls", "server.key");
        Check(!File.ReadAllText(keyFile).Contains("PRIVATE KEY", StringComparison.Ordinal), "the key is plain on disk");
        using (var again = MessageLink.Server.Network.ServerCertificate.LoadOrCreate(root, [], lines.Add, protector))
            Check(MessageLink.Protocol.NetworkEndpoint.Fingerprint(again) == MessageLink.Protocol.NetworkEndpoint.Fingerprint(first) && again.HasPrivateKey, "the sealed key did not load");
        var pem = System.Text.Encoding.UTF8.GetString(protector.UnprotectAsync(File.ReadAllBytes(keyFile)).GetAwaiter().GetResult());
        Check(pem.StartsWith("-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal));
        // The backup reads it unsealed where the server seals it.
        var paths = new MessageLink.Server.Backup.ServerBackupPaths(Path.Combine(root, "data"), root) { TlsKeySealed = true };
        Check(MessageLink.Server.Backup.IdentityBackup.Read(paths, protector, new(true, null, null)).CertificateKey == pem, "the backup did not hold the key unsealed");
        // A plain key (from before) is sealed at the next start; Linux (no seal) keeps plain PEM.
        File.WriteAllText(keyFile, pem);
        using (var migrated = MessageLink.Server.Network.ServerCertificate.LoadOrCreate(root, [], lines.Add, protector))
            Check(MessageLink.Protocol.NetworkEndpoint.Fingerprint(migrated) == MessageLink.Protocol.NetworkEndpoint.Fingerprint(first) && !File.ReadAllText(keyFile).Contains("PRIVATE KEY", StringComparison.Ordinal)
                && lines.Contains("server tls key sealed"));
        using var linux = new Folder();
        using (MessageLink.Server.Network.ServerCertificate.LoadOrCreate(linux, [], lines.Add))
            Check(File.ReadAllText(Path.Combine(linux, "tls", "server.key")).StartsWith("-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal));
        // The PC's backup and restore read it sealed, over the PC's own layout, which is the one its server is composed
        // over (ServerCompositionChecks).
        Check(Source("src", "MessageLink.Server.Windows", "ServerNetwork.cs").Contains("SealTlsKey = true,", StringComparison.Ordinal)
            && MessageLink.Server.Backup.PcServerRestore.Paths(root).TlsKeySealed && MessageLink.Server.ServerLayout.Windows(root).TlsKeySealed);
        Console.WriteLine("PASS The Windows server's certificate key is sealed to its user (a plain one sealed at the next start), and its backup holds it unsealed; Linux is unchanged");
    }

    private static void NetworkWiring()
    {
        SealedTlsKey();
        var network = Source("src", "MessageLink.Server.Windows", "ServerNetwork.cs");
        // This PC only, the page's password sealed and never typed, Message Link's one-time code, the desktop trust,
        // the push folder and backups with the keys.
        foreach (var part in new[] { "BindAddress = \"127.0.0.1\"", "OnceSignIn = code => LocalPageLink.TryRedeem(root, code, DateTimeOffset.UtcNow), DesktopTrust = true", "ShowCode = _ => { }",
                     "LocalPageLink.WritePort(root, network.Port, network.Fingerprint);", "PagePassword = await PagePasswordAsync(keys, protector)" })
            Check(network.Contains(part, StringComparison.Ordinal), "the network door lacks " + part);
        var run = Source("src", "MessageLink.Server.Windows", "ServerRun.cs");
        // Started beside the restore, after the pipe, only for a server that connects; stopped within the pipe's own
        // bound.
        Check(run.IndexOf("if (!await ServeAsync(composed, shell)) return;", StringComparison.Ordinal) < run.IndexOf("networking = Task.Run(() => StartNetworkAsync(composed));", StringComparison.Ordinal)
            && run.Contains("await Task.WhenAll(pipeStop, networkStop).WaitAsync(budget.Sends + PipeServer.WorstStop);", StringComparison.Ordinal), "the network's start or stop");
        Console.WriteLine("PASS MessageLinkServer.exe opens its network door on 127.0.0.1 after the pipe, beside the restore, and closes it within the pipe's own bound");
    }

    // ---- --background: the PC's own server, connecting its accounts, paced ----

    private static void Background()
    {
        var plain = MessageLink.Server.Windows.ServerOptions.Parse(["--background"]);
        Check(plain is { Background: true, Restore: false, OwnerPid: null, Connects: true }, "--background does not connect the accounts");
        Check(MessageLink.Server.Windows.ServerOptions.Parse(["--owner", "12"]) is { Connects: false } && MessageLink.Server.Windows.ServerOptions.Parse(["--restore"]) is { Connects: true });
        var run = Source("src", "MessageLink.Server.Windows", "ServerRun.cs");
        // The composition and the restore both follow Connects; the restore goes through the ledger, which a server
        // stopped by --owner never skips.
        Check(run.Contains("WindowsServerStartup.Compose(AppLog.Write, shell.Sta ?? throw new InvalidOperationException(\"no_sta\"), options.Connects)", StringComparison.Ordinal)
            && run.Contains("if (options.Connects && !stop.IsCancellationRequested) await PacedRestoreAsync(composed, stop.Token);", StringComparison.Ordinal)
            && !run.Contains("await composed.RestoreAsync(stop.Token)", StringComparison.Ordinal), "the restore is not paced");
        Check(run.Contains("RestoreLedger.For(AppPaths.DataRoot, composed.Services.GetRequiredService<IStateProtector>()", StringComparison.Ordinal), "the ledger is not this root's, sealed");
        // A headless server refuses host.shutdown (a phone, or a window that merely attached, cannot stop it); only
        // --quit can.
        Check(run.Contains("new ServerShutdown(options.OwnerPid is not null", StringComparison.Ordinal));
        Console.WriteLine("PASS --background is the PC's own server: it connects the accounts like --restore, paced by the persisted restore ledger, and refuses host.shutdown");
    }

    // The ledger the Windows server shares with Linux: a crash loop of the PC's own server is paced as a
    // container's is.
    private static async Task PacingAsync()
    {
        using var root = new Folder();
        var time = new Clock(DateTimeOffset.Parse("2026-10-30T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        File.WriteAllBytes(Path.Combine(root, "state.key"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var protector = new FileKeyStateProtector(Path.Combine(root, "state.key"));
        var lines = new List<string>();
        var ledger = RestoreLedger.For(root, protector, time, lines.Add);
        for (var start = 0; start < RestoreLedger.MaxPerWindow; start++)
        {
            var decision = await ledger.StartAsync("clean");
            Check(decision.Wait == TimeSpan.Zero && decision.Saved && await ledger.RecordAsync(), "a restore within the hour's allowance was held");
        }
        // A fresh ledger over the same file (the next start of the server) remembers the hour: the fifth is held.
        var next = await RestoreLedger.For(root, protector, time, lines.Add).StartAsync("clean");
        Check(next.Wait > TimeSpan.Zero && next.Recent == RestoreLedger.MaxPerWindow, "the hour's restores were forgotten across starts");
        // An unclean stop backs off even with the hour free; a start that logs no Meta account in is not counted.
        time.Advance(TimeSpan.FromHours(2));
        var unclean = await RestoreLedger.For(root, protector, time, lines.Add).StartAsync("unclean");
        Check(unclean.Wait == RestoreLedger.FirstBackoff, "an unclean start did not back off");
        Check(File.Exists(Path.Combine(root, "Server", RestoreLedger.FileName)), "the ledger is not where the server keeps it");
        Console.WriteLine("PASS The restore ledger (moved to MessageLink.Server, shared with Linux) remembers the hour's restores and the unclean back-off across the Windows server's starts");
    }

    // ---- No sign-in Run value: the server starts with Message Link----

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RunValue()
    {
        // The server starts with Message Link only: nothing writes a sign-in Run value for it, and one an earlier
        // per-user install wrote is removed at launch by a copy that can reach it. A development copy never touches
        // the real Run values.
        Check(AppPaths.IsIsolated && !ServerStartup.CanRemove && ServerStartup.LeftoverValueName == "Messages Server", "a development copy could reach the server's Run value");
        var scratch = $@"Software\MessageLink-HarnessServerStartup-{Guid.NewGuid():N}";
        var root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch);
        try
        {
            const string name = "Messages Server";
            string? Value() { using var run = root.OpenSubKey(ServerStartup.RunKey); return run?.GetValue(name) as string; }
            Check(ServerStartup.RemoveLeftover(root, name) == "none" && Value() is null);
            using (var run = root.CreateSubKey(ServerStartup.RunKey)) run.SetValue(name, "\"C:\\Harness Programs\\Message Link\\MessageLinkServer.exe\" --background");
            using (var run = root.CreateSubKey(ServerStartup.RunKey)) run.SetValue("Messages", "\"C:\\Harness Programs\\Message Link\\MessageLink.exe\" --background");
            Check(ServerStartup.RemoveLeftover(root, name) == "removed" && Value() is null, "the leftover stayed");
            // Only the server's: the app's own Start with Windows is the person's.
            using (var run = root.OpenSubKey(ServerStartup.RunKey)) Check(run?.GetValue("Messages") is string, "the app's own value went too");
            Check(ServerStartup.RemoveLeftover(root, name) == "none");
        }
        finally
        {
            root.Dispose();
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(scratch, throwOnMissingSubKey: false);
        }
        // Every launch, off the interface thread; nothing in the source writes the value.
        var app = Source("src", "MessageLink.App", "App.OwnServer.cs");
        Check(app.Contains("if (!ServerStartup.CanRemove) return;", StringComparison.Ordinal) && app.Contains("_ = Task.Run(", StringComparison.Ordinal)
            && Source("src", "MessageLink.App", "App.Protocol.cs").Contains("RemoveServerStartup();", StringComparison.Ordinal));
        Check(!Source("src", "MessageLink.App", "Services", "ServerStartup.cs").Contains("SetValue(", StringComparison.Ordinal), "something still writes the server's Run value");
        Console.WriteLine("PASS The server starts with Message Link only: no Run value is written for it, and one an earlier install left is removed at launch, the app's own kept");
    }

    // ---- The tray: Close Message Link ends the app, Quit Message Link and server ends both; the server's own icon
    // while no window is open----

    private static void Tray()
    {
        var noon = new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
        var plain = MessageLink.Presentation.Services.TrayMenuModel.Build([], 0, true, null, false, noon, TimeZoneInfo.Utc);
        Check(!plain.Any(item => item.Command is MessageLink.Presentation.Services.TrayCommand.StopServer or MessageLink.Presentation.Services.TrayCommand.ServerPage), "a PC without its own server offers to stop one");
        Check(plain.Last().Text == "Quit Message Link", "a PC without its own server does not quit");
        var own = MessageLink.Presentation.Services.TrayMenuModel.Build([], 0, true, null, false, noon, TimeZoneInfo.Utc, ownServer: true);
        var texts = own.Where(item => !item.IsSeparator).Select(item => item.Text).ToList();
        Check(texts[^2] == "Close Message Link" && texts[^1] == "Quit Message Link and server" && own[^1] is { Id: MessageLink.Presentation.Services.TrayMenuModel.StopServerId, Enabled: true }, "the stop item");
        Check(texts.Contains("Manage server") && MessageLink.Presentation.Services.TrayMenuModel.Find(own, MessageLink.Presentation.Services.TrayMenuModel.ServerPageId)?.Command == MessageLink.Presentation.Services.TrayCommand.ServerPage);
        Check(MessageLink.Presentation.Services.TrayMenuModel.FallbackFor(ownServer: true).Last().Text == "Close Message Link", "the fallback quit names what keeps running");
        var tray = Source("src", "MessageLink.App", "MainWindow.Tray.cs");
        Check(tray.Contains("ProtocolMode.Current.OwnServer);", StringComparison.Ordinal) && tray.Contains("case TrayCommand.StopServer: StopServerFromTray(); break;", StringComparison.Ordinal));
        // The flag is set only once the quit is going ahead, so a cancelled Stop leaves the next plain Quit a plain
        // one.
        var quit = tray[tray.IndexOf("private async void QuitFromTray(bool stopServer)", StringComparison.Ordinal)..];
        Check(quit.IndexOf("ConfirmLeaveAsync", StringComparison.Ordinal) < quit.IndexOf("StopServerOnQuit = true", StringComparison.Ordinal), "the stop is decided before the quit is confirmed");
        Console.WriteLine("PASS On a PC that runs its own server the tray offers its page, Close Message Link (the app only) and Quit Message Link and server (both); other PCs see neither");

        // The server's own icon: Open Message Link, Manage server, Quit Message Link Server, and a tooltip of counts.
        var server = MessageLink.Presentation.Services.TrayMenuModel.ServerMenuFor(pageReady: true);
        // Manage server waits for the page: greyed in the first moments of a start, so it never opens a page that is
        // not there yet.
        Check(MessageLink.Presentation.Services.TrayMenuModel.ServerMenuFor(pageReady: false).Single(item => item.Command == MessageLink.Presentation.Services.TrayCommand.ServerPage).Enabled == false &&
            server.Single(item => item.Command == MessageLink.Presentation.Services.TrayCommand.ServerPage).Enabled, "Manage server is offered before the page is up");
        Check(server.Select(item => item.IsSeparator ? "-" : item.Text).SequenceEqual(["Open Message Link", "Manage server", "-", "Quit Message Link Server"]) && server[0].IsDefault, "the server's menu");
        Check(server.Where(item => !item.IsSeparator).Select(item => item.Command).SequenceEqual([MessageLink.Presentation.Services.TrayCommand.Open, MessageLink.Presentation.Services.TrayCommand.ServerPage,
            MessageLink.Presentation.Services.TrayCommand.StopServer]));
        Check(MessageLink.Presentation.Services.TrayMenuModel.ServerTip(null) == "Message Link Server is running" &&
            MessageLink.Presentation.Services.TrayMenuModel.ServerTip(0) == "Message Link Server is running · no accounts connected" &&
            MessageLink.Presentation.Services.TrayMenuModel.ServerTip(1) == "Message Link Server is running · 1 account connected" &&
            MessageLink.Presentation.Services.TrayMenuModel.ServerTip(4) == "Message Link Server is running · 4 accounts connected", "the server's tooltip");
        // The two find each other by their hidden windows: the app announces its tray window, the server looks for it,
        // watches that process, and hides its icon meanwhile.
        Check(tray.Contains("if (tray.Added) TrayPresence.AnnounceToServer();", StringComparison.Ordinal) && tray.IndexOf("new TrayIcon(", StringComparison.Ordinal) < tray.IndexOf("TrayPresence.AnnounceToServer();", StringComparison.Ordinal),
            "the app does not tell the server its window is there");
        // Only an icon the shell took counts: the window carries the title the server finds only while its icon is
        // added, and every change is announced.
        var trayIcon = Source("src", "MessageLink.App", "Services", "TrayIcon.cs");
        Check(trayIcon.Contains("SetWindowTextW(window, value ? presenceTitle : \"\");", StringComparison.Ordinal) && trayIcon.Contains("CreateWindowExW(0, className, \"\",", StringComparison.Ordinal) &&
            tray[tray.IndexOf("private void Tray_AddedChanged()", StringComparison.Ordinal)..].Contains("TrayPresence.AnnounceToServer();", StringComparison.Ordinal), "a refused icon counts as the app's");
        var shell = Source("src", "MessageLink.Server.Windows", "ServerShell.cs");
        Check(shell.Contains("if (message == shell.appArrivedMessage) { shell.tray?.AppArrived(); return 0; }", StringComparison.Ordinal) &&
            shell.Contains("Sta?.TryEnqueue(() => tray?.Stopping());", StringComparison.Ordinal) && shell.Contains("public const string WindowClassName = TrayPresence.ServerShellClass;", StringComparison.Ordinal),
            "the server's window does not hand the icon over");
        var serverTray = Source("src", "MessageLink.Server.Windows", "ServerTray.cs");
        Check(serverTray.Contains("var app = TrayPresence.FindApp();", StringComparison.Ordinal) && serverTray.Contains("await process.WaitForExitAsync()", StringComparison.Ordinal) &&
            serverTray.Contains("icon.Hide();", StringComparison.Ordinal) && serverTray.Contains("icon.Show();", StringComparison.Ordinal) && serverTray.Contains("show: false", StringComparison.Ordinal) &&
            serverTray.Contains("if (TrayPresence.FindApp() != pid)", StringComparison.Ordinal),
            "the server's icon does not follow the app");
        // The server's own tray window has a class of its own, so the server never finds its own window and takes it
        // for the app's.
        Check(serverTray.Contains("TrayIcon.ServerWindowClass", StringComparison.Ordinal) && Source("src", "MessageLink.App", "Services", "TrayIcon.cs")
            .Contains("public const string AppWindowClass = \"MessageLink.Tray\", ServerWindowClass = \"MessageLinkServer.Tray\";", StringComparison.Ordinal));
        Check(Source("src", "MessageLink.Server.Windows", "Program.cs").Contains("new ServerShell(run, AppLog.Write, showsTray: true);", StringComparison.Ordinal) &&
            Source("src", "MessageLink.Server.Windows", "BrowserSelfTest.cs").Contains("new ServerShell(new Lifecycle(), Console.WriteLine);", StringComparison.Ordinal), "only the real server shows an icon");
        // Manage server from the server's icon: the app in the tray with only the page's window (the inbox is never
        // brought forward, so nothing is read).
        Check(MessageLink.Presentation.Services.LaunchPlan.For(["--manage-server"], "MessageLink.exe") is MessageLink.Presentation.Services.LaunchPlan.ManageServer &&
            MessageLink.Presentation.Services.LaunchPlan.For(["--manage-server=1"], "MessageLink.exe") is not MessageLink.Presentation.Services.LaunchPlan.ManageServer &&
            MessageLink.Presentation.Services.LaunchCommand.Parse(["--manage-server"]) is null);
        var app = Source("src", "MessageLink.App", "App.xaml.cs");
        Check(app.Contains("case LaunchPlan.Background or LaunchPlan.ManageServer:", StringComparison.Ordinal) &&
            app.Contains("case LaunchPlan.ManageServer: _ = OpenServerPageAsync(); break;", StringComparison.Ordinal) &&
            app.Contains("EnsureWindow(openFirstOnLaunch: false, origin: \"background\").StartInBackground();\n                    await OpenServerPageAsync();", StringComparison.Ordinal), "Manage server opens more than the page");
        Console.WriteLine("PASS While no Message Link window is open the server shows the same icon, with Open Message Link, Manage server and Quit Message Link Server and a tooltip of counts; a window's icon takes over");
    }

    private static void QuitAndStop()
    {
        var protocol = Source("src", "MessageLink.App", "App.Protocol.cs");
        var stop = protocol[protocol.IndexOf("private async Task StopLocalAsync", StringComparison.Ordinal)..];
        // The link stops restarting servers first; the window's sends are waited for; only then is the server asked to
        // stop, and only for the tray's Stop.
        Check(stop.IndexOf("seams?.Link?.Quitting();", StringComparison.Ordinal) < stop.IndexOf("LocalQuit.RunAsync", StringComparison.Ordinal)
            && stop.IndexOf("LocalQuit.RunAsync", StringComparison.Ordinal) < stop.IndexOf("if (StopServerOnQuit && ProtocolMode.Current.OwnServer) await StopOwnServerAsync(budget);", StringComparison.Ordinal),
            "the server is stopped before the window's sends");
        var own = Source("src", "MessageLink.App", "App.OwnServer.cs");
        Check(own.Contains("new ProcessStartInfo(executable, \"--quit\")", StringComparison.Ordinal) && own.Contains("if (code != 2 || clock.Elapsed >= budget.Sends) break;", StringComparison.Ordinal),
            "the stop is not MessageLinkServer.exe --quit, asked again while busy");
        Console.WriteLine("PASS Quit Message Link and server stops the server with --quit only after the window's own sends, asking again while a send of the server's is on the wire");
    }

    // ---- The page on this PC, opened signed in ----

    private static void PageLink()
    {
        using var root = new Folder();
        var now = DateTimeOffset.Parse("2026-10-30T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Check(LocalPageLink.Issue(root, now) is null, "a link was made with no page");
        LocalPageLink.WritePort(root, 8787);
        Check(LocalPageLink.ReadPort(root) == 8787);
        var link = LocalPageLink.Issue(root, now)!;
        Check(link.StartsWith("https://127.0.0.1:8787/login?once=", StringComparison.Ordinal), "the link is not the loopback page's");
        var code = link[(link.IndexOf("once=", StringComparison.Ordinal) + 5)..];
        Check(code.Length == 43 && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        Check(!File.ReadAllText(LocalPageLink.OncePath(root)).Contains(code, StringComparison.Ordinal), "the code itself was written down");
        Check(LocalPageLink.TryRedeem(root, code, now.AddSeconds(5)), "the code was refused");
        Check(!LocalPageLink.TryRedeem(root, code, now.AddSeconds(6)), "a code was taken twice");
        // A wrong guess spends the real code; an old one is refused.
        var second = LocalPageLink.Issue(root, now)!;
        Check(!LocalPageLink.TryRedeem(root, "wrong", now) && !LocalPageLink.TryRedeem(root, second[(second.IndexOf("once=", StringComparison.Ordinal) + 5)..], now), "a wrong guess left the code good");
        var third = LocalPageLink.Issue(root, now)!;
        Check(!LocalPageLink.TryRedeem(root, third[(third.IndexOf("once=", StringComparison.Ordinal) + 5)..], now + LocalPageLink.Lifetime + TimeSpan.FromSeconds(1)), "an expired code was taken");
        Check(!LocalPageLink.TryRedeem(root, null, now) && !LocalPageLink.TryRedeem(root, new string('a', 65), now));
        Console.WriteLine("PASS Message Link opens its own server's page with a one-time code: only its hash is kept, taken once within two minutes, and a wrong guess spends it");
        PageWindow();
    }

    // The page opens in Message Link's own window, which trusts the server's self-signed certificate only by the
    // fingerprint the server wrote beside its port, and only on the loopback page itself: a browser would ask whether
    // to go on.
    private static void PageWindow()
    {
        using var root = new Folder();
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Message Link Server", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var served = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        using var other = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(1));
        var fingerprint = MessageLink.Protocol.NetworkEndpoint.Fingerprint(served);

        // A server from before the fingerprint was written: the port alone, so the window has nothing to trust and the
        // browser opens instead.
        LocalPageLink.WritePort(root, 8787);
        Check(LocalPageLink.ReadPage(root) is { Port: 8787, Fingerprint: null }, "a port alone read as a fingerprint");
        LocalPageLink.WritePort(root, 8787, fingerprint);
        Check(LocalPageLink.ReadPort(root) == 8787 && LocalPageLink.ReadPage(root) is { Port: 8787 } page && page.Fingerprint == fingerprint, "the fingerprint wasn't kept beside the port");
        File.WriteAllText(LocalPageLink.PortPath(root), "{\"Version\":1,\"Value\":8787,\"Fingerprint\":\"not-hex\"}");
        Check(LocalPageLink.ReadPage(root) is { Port: 8787, Fingerprint: null }, "a malformed fingerprint was kept");

        Check(LocalPageLink.IsPageCertificate(served.RawData, fingerprint), "the served certificate was refused");
        Check(!LocalPageLink.IsPageCertificate(other.RawData, fingerprint), "another certificate was trusted");
        Check(!LocalPageLink.IsPageCertificate(served.RawData, null) && !LocalPageLink.IsPageCertificate([], fingerprint), "a certificate was trusted with nothing to compare");

        Check(LocalPageLink.IsPage("https://127.0.0.1:8787/login?once=x", 8787) && LocalPageLink.IsPage("https://127.0.0.1:8787/?section=storage#backups", 8787));
        foreach (var away in new[] { "http://127.0.0.1:8787/", "https://127.0.0.1:8788/", "https://localhost:8787/", "https://127.0.0.2:8787/", "https://example.com/",
                     "https://user@127.0.0.1:8787/", "file:///C:/", "about:blank", "not a link", "" })
            Check(!LocalPageLink.IsPage(away, 8787), "the window would load " + away);

        var window = Source("src", "MessageLink.App", "ServerPageWindow.cs");
        foreach (var part in new[] { "ServerCertificateErrorDetected", "LocalPageLink.IsPageCertificate(", "LocalPageLink.IsPage(", "CoreWebView2ServerCertificateErrorAction.AlwaysAllow", "ClearServerCertificateErrorActionsAsync",
                     "CoreWebView2ServerCertificateErrorAction.Cancel", "NewWindowRequested", "FrameNavigationStarting", "Launcher.LaunchUriAsync" })
            Check(window.Contains(part, StringComparison.Ordinal), "the page's window lacks " + part);
        var own = Source("src", "MessageLink.App", "App.OwnServer.cs");
        Check(own.Contains("ServerPageWindow.ShowAsync(", StringComparison.Ordinal), "the own server's page doesn't open in its window");
        Check(Source("src", "MessageLink.Server.Windows", "ServerNetwork.cs").Contains("LocalPageLink.WritePort(root, network.Port, network.Fingerprint);", StringComparison.Ordinal),
            "the server doesn't write its fingerprint beside its port");
        Console.WriteLine("PASS The own server's page opens in Message Link's window, trusting only the certificate whose fingerprint the server wrote, on the loopback page only");
    }

    // Opened just as the server starts (a fresh start, or Manage server at sign-in), page.json is the last run's and
    // nothing listens yet: WebView2 shows its "can't reach this page" until its own reload a second later. The window
    // waits for the page to listen before it goes there, and goes anyway after the limit.
    private static async Task PageWaitsForServerAsync()
    {
        var reserve = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        reserve.Start();
        var port = ((System.Net.IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Check(!await LocalPageLink.WaitForPageAsync(port, TimeSpan.FromMilliseconds(300), CancellationToken.None), "a page that never listened was taken as ready");
        Check(clock.ElapsedMilliseconds < 2000, "the wait outlasted its limit");
        var waiting = LocalPageLink.WaitForPageAsync(port, Patience, CancellationToken.None);
        // Fixed: the wait must be shown still waiting, and nothing signals that it has looked.
        await Task.Delay(250);
        Check(!waiting.IsCompleted, "the wait ended before the page listened");
        var late = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
        late.Start();
        try { Check(await Within(waiting), "the page listened and the wait didn't see it"); }
        finally { late.Stop(); }
        // page.json is the last run's while the server starts, and a development copy's names another port each run:
        // the page is read again until where it says listens.
        using (var root = new Folder())
        {
            Check((await LocalPageLink.WaitForListeningPageAsync(root, TimeSpan.FromMilliseconds(300), CancellationToken.None)) is (null, false), "a page was found where none was said");
            LocalPageLink.WritePort(root, port, new string('a', 64));
            var reading = LocalPageLink.WaitForListeningPageAsync(root, Patience, CancellationToken.None);
            // Fixed: the wait must be shown still waiting, and nothing signals that it has looked.
            await Task.Delay(300);
            Check(!reading.IsCompleted, "the last run's page was taken while nothing listened there");
            var fresh = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            fresh.Start();
            try
            {
                var now = ((System.Net.IPEndPoint)fresh.LocalEndpoint).Port;
                LocalPageLink.WritePort(root, now, new string('b', 64));
                var found = await Within(reading);
                Check(found.Listening && found.Page is { } page && page.Port == now && page.Fingerprint == new string('b', 64), "the page the server says now wasn't the one taken");
            }
            finally { fresh.Stop(); }
        }
        // The link is made once the page listens, so it carries the port it is listening on; the window then goes
        // straight there.
        var own = Source("src", "MessageLink.App", "App.OwnServer.cs");
        Check(own.IndexOf("LocalPageLink.WaitForListeningPageAsync(AppPaths.DataRoot", StringComparison.Ordinal) is > 0 and var waits
            && waits < own.IndexOf("LocalPageLink.Issue(AppPaths.DataRoot", StringComparison.Ordinal), "the page's link is made before the page listens");
        // On Quit (and Quit Message Link and server) the page's window closes first, before anything the shutdown waits
        // for, rather than staying on screen while the shutdown waits for sends and stops the server.
        var shutdown = Source("src", "MessageLink.App", "App.Lifecycle.cs");
        var run = shutdown.IndexOf("private async Task RunShutdownAsync", StringComparison.Ordinal);
        Check(run > 0 && shutdown.IndexOf("ServerPageWindow.CloseOpen(", run, StringComparison.Ordinal) is > 0 and var closes
            && closes < shutdown.IndexOf("await StopLocalAsync(budget)", run, StringComparison.Ordinal)
            && closes < shutdown.IndexOf("ReturnHeldSendsAsync(", run, StringComparison.Ordinal), "the server page's window stays open while the app quits");
        Console.WriteLine("PASS The own server's page is opened once it listens where the server says now (page.json read again, the last run's port never taken), so a server just starting shows no \"can't reach this page\"; Quit closes its window first");
    }

    // The page drawn to the window's top: the page says which areas drag the window, and the window hands them to
    // Windows. A report is rectangles and a scale and nothing else; anything else is refused rather than half-read.
    private static void PageWindowChromeChecks()
    {
        var regions = PageWindowChrome.Parse("{\"t\":\"regions\",\"s\":1.5,\"c\":[[0,0,1000,48],[232,0,768,52.4]],\"p\":[[240.2,12,28,28],[-10,-10,5,5],[-4,-4,10,10]]}");
        Check(regions is not null, "a report was refused");
        Check(regions!.Caption.SequenceEqual([new PageWindowChrome.Rect(0, 0, 1500, 72), new PageWindowChrome.Rect(348, 0, 1152, 79)]), "the caption wasn't scaled to whole pixels covering it");
        // Off the window's top left: dropped when wholly outside, clipped when partly.
        Check(regions.Passthrough.SequenceEqual([new PageWindowChrome.Rect(360, 18, 43, 42), new PageWindowChrome.Rect(0, 0, 9, 9)]), "the passthrough wasn't scaled, clipped or dropped");
        foreach (var refused in new[] { null, "", "not json", "[]", "{\"t\":\"inset\",\"r\":1,\"h\":2}", "{\"t\":\"regions\",\"s\":0,\"c\":[],\"p\":[]}", "{\"t\":\"regions\",\"s\":9,\"c\":[],\"p\":[]}",
                     "{\"t\":\"regions\",\"c\":[],\"p\":[]}", "{\"t\":\"regions\",\"s\":1,\"c\":[[0,0,1]],\"p\":[]}", "{\"t\":\"regions\",\"s\":1,\"c\":[[0,0,1,\"2\"]],\"p\":[]}",
                     "{\"t\":\"regions\",\"s\":1,\"c\":[[0,0,1e9,2]],\"p\":[]}", "{\"t\":\"regions\",\"s\":1,\"c\":[],\"p\":{}}",
                     "{\"t\":\"regions\",\"s\":1,\"c\":[" + string.Join(",", Enumerable.Repeat("[0,0,1,1]", PageWindowChrome.MostRects + 1)) + "],\"p\":[]}" })
            Check(PageWindowChrome.Parse(refused) is null, "a report was read from " + (refused ?? "null"));
        // The links and buttons are cut out of the caption: every point of a hole is off it, every other point of the
        // caption still on it, and nothing new is added.
        var cut = new PageWindowChrome.Regions([new(0, 0, 624, 48), new(0, 87, 609, 47)], [new(356, 6, 101, 34), new(10, 44, 111, 33), new(600, 0, 50, 200), new(700, 700, 10, 10)]);
        var left = PageWindowChrome.CaptionWithoutHoles(cut);
        static bool Inside(PageWindowChrome.Rect r, int x, int y) => x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height;
        for (var y = 0; y < 140; y += 1)
            for (var x = 0; x < 660; x += 3)
            {
                var wanted = cut.Caption.Any(r => Inside(r, x, y)) && !cut.Passthrough.Any(r => Inside(r, x, y));
                Check(left.Any(r => Inside(r, x, y)) == wanted, $"the caption with its holes cut is wrong at {x},{y}");
            }
        Check(left.All(r => r.Width > 0 && r.Height > 0), "an empty piece of caption");
        // Past the most pieces, a caption piece a hole touches goes whole rather than the hole being left a drag area.
        var crowded = PageWindowChrome.CaptionWithoutHoles(new([new(0, 0, 1000, 48)], [.. Enumerable.Range(0, 40).Select(i => new PageWindowChrome.Rect(i * 25, 10, 10, 10))]), most: 20);
        Check(crowded.All(r => !Enumerable.Range(0, 40).Any(i => r.X < i * 25 + 10 && i * 25 < r.X + r.Width && r.Y < 20 && 10 < r.Y + r.Height)), "a hole was left a drag area past the most pieces");
        Check(PageWindowChrome.Inset(138.04, 48) == "{\"t\":\"inset\",\"r\":138,\"h\":48}" && PageWindowChrome.Inset(-3, 0) == "{\"t\":\"inset\",\"r\":0,\"h\":1}", "the inset message");
        // The script runs on the page at its own port only, and never posts anything but the areas.
        var script = PageWindowChrome.Script(8787);
        Check(script.Contains("location.origin !== 'https://127.0.0.1:8787'", StringComparison.Ordinal) && !script.Contains("{{", StringComparison.Ordinal), "the script isn't held to the page's own address");
        Check(System.Text.RegularExpressions.Regex.Matches(script, @"postMessage\(").Count == 1 && script.Contains("{ t: 'regions', s: devicePixelRatio, c: areas.map(box), p: pass }", StringComparison.Ordinal),
            "the script posts something besides the areas");
        // The page leaves room for the window's buttons only when it is in the window; anywhere else it is as it was.
        var style = Source("src", "MessageLink.Server.Network", "ServerPage.cs");
        var declared = style[style.IndexOf("private const string WindowStyle", StringComparison.Ordinal)..];
        declared = declared[..declared.IndexOf(";\n", StringComparison.Ordinal)];
        // The CSS itself: the quoted parts joined, then each rule's selectors with any @media around them taken off.
        var css = string.Concat(System.Text.RegularExpressions.Regex.Matches(declared, "\"([^\"]*)\"").Select(part => part.Groups[1].Value));
        css = System.Text.RegularExpressions.Regex.Replace(css, @"@media[^{]*\{", "");
        var selectors = System.Text.RegularExpressions.Regex.Matches(css, @"([^{}]+)\{[^{}]*\}").SelectMany(rule => rule.Groups[1].Value.Split(',')).ToList();
        Check(selectors.Count >= 3 && selectors.All(selector => selector.Trim().StartsWith("html.in-window ", StringComparison.Ordinal)), "the page's window style reaches a browser");
        Check(style.Contains("+ WindowStyle;", StringComparison.Ordinal), "the page leaves out its window style");
        var window = Source("src", "MessageLink.App", "ServerPageWindow.cs");
        foreach (var part in new[] { "ExtendsContentIntoTitleBar = true", "AddScriptToExecuteOnDocumentCreatedAsync(PageWindowChrome.Script(page.Port))", "RemoveScriptToExecuteOnDocumentCreated(",
                     "if (closed || !LocalPageLink.IsPage(args.Source, page.Port)) return;", "PageWindowChrome.Parse(json)", "NonClientRegionKind.Caption", "NonClientRegionKind.Passthrough",
                     "PostWebMessageAsJson(PageWindowChrome.Inset(", "NonClientRegionKind.Caption, Of(PageWindowChrome.CaptionWithoutHoles(regions))" })
            Check(window.Contains(part, StringComparison.Ordinal), "the page's window lacks " + part);
        Console.WriteLine("PASS The server page runs to the top of its window: the page reports its draggable areas (refused unless rectangles and a scale), the window makes them its caption with links and buttons left to the page, and the room for its buttons is left only in the window");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at WindowsServerChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan by) => current += by;
    }

    internal sealed class Folder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-winserver-" + Guid.NewGuid().ToString("N"));
        public Folder() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
        public static implicit operator string(Folder folder) => folder.Path;
    }

    // ---- What MessageLinkServer.exe may open on the real data ----

    private static void ServerGate()
    {
        using var root = new Folder();
        // Not yet launched: refused.
        Check(!MoveMarker.ServerMayOpen(root), "a root that runs no server of its own was opened");
        // A server on the network: that server's, never this PC's.
        MoveMarker.Write(root, new MoveMark(MoveState.Moved, "m1", new string('a', 64)));
        Check(!MoveMarker.ServerMayOpen(root) && !MoveMarker.RunsOwnServer(MoveMarker.Read(root)), "a root that uses a network server was opened here");
        // A switch an earlier version left under way: refused too, until the app has launched there and marked it.
        MoveMarker.Write(root, new MoveMark(MoveState.Moving, "m2", MoveMarker.LocalServer));
        Check(!MoveMarker.ServerMayOpen(root), "a root whose switch did not finish was opened");
        // Its own server: every start.
        MoveMarker.Write(root, new MoveMark(MoveState.Moved, "m2", MoveMarker.LocalServer));
        Check(MoveMarker.ServerMayOpen(root) && MoveMarker.RunsOwnServer(MoveMarker.Read(root)), "a root that runs its own server was refused");
        // An unreadable marker is not permission.
        File.WriteAllText(MoveMarker.PathFor(root), "{not json");
        Check(!MoveMarker.ServerMayOpen(root), "an unreadable marker let the server in");
        // One word for this PC's own server, the same the client's replica is filed under.
        Check(MoveMarker.LocalServer == ReplicatedStateStore.LocalServer, "the marker and the replica name this PC's server differently");

        // The program: the gate before anything is opened, and the app_running check skipped only for a root that
        // runs its own server.
        var program = Source("src", "MessageLink.Server.Windows", "Program.cs");
        var gate = program.IndexOf("if (!AppPaths.IsScratch && !MoveMarker.ServerMayOpen(AppPaths.DataRoot)) return 3;", StringComparison.Ordinal);
        Check(gate > 0 && gate < program.IndexOf("ServerPreferences.Apply()", StringComparison.Ordinal) && gate < program.IndexOf("ServerLease.TryAcquire", StringComparison.Ordinal), "the gate is not first");
        Check(program.Contains("!MoveMarker.RunsOwnServer(MoveMarker.Read(AppPaths.DataRoot))) return Refused(\"app_running\")", StringComparison.Ordinal), "the app_running refusal");
        Console.WriteLine("PASS MessageLinkServer.exe opens the real data only for a root that runs its own server, and an unreadable marker never");
    }

    // ---- How a launch chooses once the PC runs its own server ----

    private static void LaunchChoice()
    {
        using var root = new Folder();
        MoveMark Own() => new(MoveState.Moved, "m", MoveMarker.LocalServer);
        // Any setting but remote: this server's client, the server started headless.
        foreach (var setting in new string?[] { null, "", "loopback", "local" })
        {
            var choice = ProtocolMode.Choose(setting, root, isRealData: _ => true, marker: _ => Own(), serverFingerprint: () => null);
            Check(choice is { Refused: false, Mode: HostingMode.Local, OwnServer: true, Remote: false, ClaimOwnServer: false } && choice.Lines.SequenceEqual(["protocol local_server mode=local"]),
                (setting ?? "unset") + " on a root that runs its own server");
        }
        // Remote names a server other than its own: refused with the other-server sentence.
        var remote = ProtocolMode.Choose(ProtocolMode.RemoteSetting, root, isRealData: _ => true, marker: _ => Own(), serverFingerprint: () => new string('b', 64));
        Check(remote is { Refused: true } && remote.Said == ProtocolMode.OtherServer, "remote on a root that runs its own server");

        // A root with no record yet, or one whose switch an earlier version left under way, is claimed for its own
        // server at this launch.
        foreach (var mark in new[] { MoveMark.Absent, new MoveMark(MoveState.Moving, "m", MoveMarker.LocalServer) })
            Check(ProtocolMode.Choose(null, root, isRealData: _ => true, marker: _ => mark, serverFingerprint: () => null, serverRunning: () => false) is { Refused: false, OwnServer: true, ClaimOwnServer: true },
                mark.State + " was not claimed for its own server");
        // But not while the server that half-done switch started for itself still runs: this run would attach to a
        // server that serves no account and keep it.
        Check(ProtocolMode.Choose(null, root, isRealData: _ => true, marker: _ => new MoveMark(MoveState.Moving, "m", MoveMarker.LocalServer), serverFingerprint: () => null, serverRunning: () => true)
            is { Refused: true, Said: ProtocolMode.SwitchServerRunning, ClaimOwnServer: false }, "a half-done switch was confirmed with its own server still running");
        // `local` on the real data is refused; a move to a network server an earlier version left under way is refused,
        // as is a record that cannot be read.
        Check(ProtocolMode.Choose("local", root, isRealData: _ => true, marker: _ => MoveMark.Absent) is { Refused: true, RealData: true }, "local on the real data");
        Check(ProtocolMode.Choose(null, root, isRealData: _ => true, marker: _ => new MoveMark(MoveState.Moving, "m", new string('c', 64)), serverFingerprint: () => null)
            is { Refused: true, Said: ProtocolMode.MoveUnfinished }, "a move to a network server under way opened");
        Check(ProtocolMode.Choose(null, root, isRealData: _ => true, marker: _ => new MoveMark(MoveState.Unreadable), serverFingerprint: () => null) is { Refused: true, Said: ProtocolMode.MarkerUnreadable });
        // Invented conversations choose no server at all.
        Check(ProtocolMode.Choose(null, root, sample: true) is { Mode: HostingMode.Sample, Refused: false, OwnServer: false }, "the sample chose a server");
        Console.WriteLine("PASS A root that runs its own server opens as its client whatever the setting but remote, a root with no record is claimed for it, and an unfinished move or an unreadable record is refused");
    }

    internal static string Source(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts]));

    internal static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
