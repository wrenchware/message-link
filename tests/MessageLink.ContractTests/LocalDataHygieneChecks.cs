using System.Security.Cryptography;
using System.Text.Json.Nodes;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.Core.Services;

// What this PC keeps outside the encrypted stores: the folders where contact photos sit unencrypted, and nothing
// outside the data folder that a Store uninstall would leave behind (the GIF key, browser profiles, the relay socket's
// folder); a Google sign-in profile that would not delete; and the conversation ids in the layout file, a Google Voice
// text's holding the contact's number.
internal static class LocalDataHygieneChecks
{
    public static async Task RunAsync()
    {
        PictureFolderNames();
        Leftovers();
        await ProfileLeftAsync();
        SignInWindowsWaitForTheBrowser();
        await LayoutSealsWindowIdsAsync();
    }

    // The two folders where contact photos sit unencrypted are in the data folder, so a Store uninstall removes them
    // with it; the app makes them by these names.
    private static void PictureFolderNames()
    {
        Check(PictureFolders.Plaintext.Contains(PictureFolders.NotificationPhotos) && PictureFolders.NotificationPhotos == "NotificationPhotos" &&
            PictureFolders.Plaintext.Contains(PictureFolders.JumpListIcons) && PictureFolders.JumpListIcons == "JumpListIcons");
        var options = Source("src/MessageLink.App/App.NotificationOptions.cs");
        Check(options.Contains("new NotificationPhotos(AppPaths.Combine(PictureFolders.NotificationPhotos)", StringComparison.Ordinal) &&
            options.Contains("new JumpListIcons(AppPaths.Combine(PictureFolders.JumpListIcons)", StringComparison.Ordinal) &&
            !options.Contains("AppPaths.Combine(\"NotificationPhotos\")", StringComparison.Ordinal) && !options.Contains("AppPaths.Combine(\"JumpListIcons\")", StringComparison.Ordinal));
        Console.WriteLine("PASS Both folders of unencrypted contact photos are made in the data folder, by the names the harness knows");
    }

    // A Store uninstall runs none of the app's code: Windows removes the package and its own data folder, and that's
    // all. So nothing the app keeps may sit outside that folder: the GIF key is a sealed file in it (moved once out of
    // Credential Manager), the browser profiles of the Messenger sign-in and of the server page window are in it (their
    // old folders in %TEMP% swept at launch), and the tailnet relay socket's folder, which has to stay in %TEMP%, goes
    // when the server stops.
    private static void Leftovers()
    {
        var giphy = Source("src/MessageLink.App/Services/GiphyKeyStore.cs");
        Check(giphy.Contains("public const string FileName = \"giphy-key.protected\";", StringComparison.Ordinal) && giphy.Contains("AppPaths.Combine(FileName)", StringComparison.Ordinal) &&
            giphy.Contains("new WindowsStateProtector()", StringComparison.Ordinal), "the GIF key is not a sealed file in the data folder");
        // Saved to the file only, never to the vault again; the vault is emptied only once the file holds the key.
        var save = giphy[giphy.IndexOf("public static void Save(string key)", StringComparison.Ordinal)..];
        save = save[..save.IndexOf("public static void Forget()", StringComparison.Ordinal)];
        Check(save.Contains("WriteFile(key);", StringComparison.Ordinal) && !save.Contains("PasswordVault", StringComparison.Ordinal), "a saved key still goes to Credential Manager");
        var move = giphy[giphy.IndexOf("internal static void MoveFromVault()", StringComparison.Ordinal)..];
        Check(move.IndexOf("WriteFile(key);", StringComparison.Ordinal) > 0 && move.IndexOf("WriteFile(key);", StringComparison.Ordinal) < move.IndexOf("RemoveFromVault();", StringComparison.Ordinal),
            "the vault's key is removed before the file holds it");
        Check(giphy.Contains("new[] { Resource }.Concat(EarlierResources)", StringComparison.Ordinal), "an earlier vault name is not moved");
        // At every launch, so a key nobody uses is still moved before an uninstall; a file that cannot give the key
        // back does not count as holding it.
        Check(move.Contains("var kept = ReadFile() is not null;", StringComparison.Ordinal) &&
            Source("src/MessageLink.App/App.xaml.cs").Contains("_ = Task.Run(MessageLink.App.Services.GiphyKeyStore.MoveFromVault);", StringComparison.Ordinal), "the key moves only when used");
        var forget = giphy[giphy.IndexOf("public static void Forget()", StringComparison.Ordinal)..];
        forget = forget[..forget.IndexOf("Volatile.Write(ref saved, 0);", StringComparison.Ordinal)];
        Check(forget.Contains("File.Delete(KeyPath);", StringComparison.Ordinal) && forget.Contains("RemoveFromVault();", StringComparison.Ordinal) && !forget.Contains("MoveFromVault();", StringComparison.Ordinal));
        Console.WriteLine("PASS The GIF key is a sealed file in the data folder, moved once out of Credential Manager (the file first, then the vault emptied); Forget removes both");

        // The two browser profiles live in the data folder; the reset keeps the page's, whose browser may still hold it
        // when the next launch applies a reset.
        Check(Source("src/MessageLink.App/MessengerSignInWindow.cs").Contains("SignInProfileRoot => Services.AppPaths.Combine(\"Messenger\", \"SignInProfiles\");", StringComparison.Ordinal) &&
            !Source("src/MessageLink.App/MessengerSignInWindow.cs").Contains("GetTempPath", StringComparison.Ordinal), "the Messenger sign-in's profile is outside the data folder");
        var page = Source("src/MessageLink.App/ServerPageWindow.cs");
        Check(page.Contains("AppPaths.Combine(MessageLink.Server.Backup.PcServerRestore.ServerPageProfile)", StringComparison.Ordinal) && !page.Contains("GetTempPath", StringComparison.Ordinal),
            "the server page's profile is outside the data folder");
        Check(Source("src/MessageLink.Server/Backup/PcServerRestore.cs").Contains("\"ServerLogs\", ServerPageProfile,", StringComparison.Ordinal), "a reset clears the page's profile");

        // The old folders go at launch, a link unlinked and never followed; one still in use stays for the next launch.
        var temp = Directory.CreateTempSubdirectory("messagelink-leftovers-").FullName;
        var outside = Directory.CreateTempSubdirectory("messagelink-leftovers-outside-").FullName;
        try
        {
            var folders = TempLeftovers.Folders(temp, ".ABC").ToList();
            Check(folders.Select(Path.GetFileName).SequenceEqual(["NativeMessagesFacebookSignIn", "Message Link Server Page.ABC"]));
            Directory.CreateDirectory(Path.Combine(folders[0], "0123456789abcdef0123456789abcdef", "EBWebView"));
            File.WriteAllText(Path.Combine(folders[0], "0123456789abcdef0123456789abcdef", "EBWebView", "Local State"), "{}");
            File.WriteAllText(Path.Combine(outside, "keep.txt"), "kept");
            Directory.CreateDirectory(folders[1]);
            Check(Junction(Path.Combine(folders[1], "link"), outside), "no junction could be made");
            // Another copy's page profile, named with its own suffix, is not this copy's to remove.
            var other = Path.Combine(temp, "Message Link Server Page.XYZ");
            Directory.CreateDirectory(other);
            // Written within the hour: another copy may still be signing in through it, so nothing goes yet.
            Check(TempLeftovers.Sweep(temp, ".ABC") == 0 && Directory.Exists(folders[0]) && Directory.Exists(folders[1]), "a folder in use was swept");
            var swept = TempLeftovers.Sweep(temp, ".ABC", DateTime.UtcNow.AddMinutes(1));
            Check(swept == 2 && !Directory.Exists(folders[0]) && !Directory.Exists(folders[1]) && Directory.Exists(other), $"the sweep removed={swept} first={Directory.Exists(folders[0])} second={Directory.Exists(folders[1])} other={Directory.Exists(other)}");
            Check(File.Exists(Path.Combine(outside, "keep.txt")), "the sweep followed a link");
            Check(TempLeftovers.Sweep(temp, ".ABC", DateTime.UtcNow.AddMinutes(1)) == 0);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (Exception) { }
            try { Directory.Delete(outside, true); } catch (Exception) { }
        }
        Check(Source("src/MessageLink.App/App.xaml.cs").Contains("_ = Task.Run(MessageLink.App.Services.TempLeftovers.Sweep);", StringComparison.Ordinal), "the launch does not sweep");
        Console.WriteLine("PASS The Messenger sign-in's and the server page's browser profiles are in the data folder, and their old folders in %TEMP% are swept at launch without following a link");

        // The relay socket's folder goes when the server stops, and only a folder of that name.
        var relay = MessageLink.Server.Windows.ServerNetwork.RelaySocket(".HARNESS" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(relay)!);
        File.WriteAllText(relay, "");
        MessageLink.Server.Windows.ServerNetwork.RemoveRelayFolder(relay);
        Check(!Directory.Exists(Path.GetDirectoryName(relay)), "the relay folder stayed");
        var stranger = Directory.CreateTempSubdirectory("messagelink-not-relay-").FullName;
        MessageLink.Server.Windows.ServerNetwork.RemoveRelayFolder(Path.Combine(stranger, "relay.sock"));
        Check(Directory.Exists(stranger), "a folder of another name was removed");
        Directory.Delete(stranger, true);
        var network = Source("src/MessageLink.Server.Windows/ServerNetwork.cs");
        var stop = network[network.IndexOf("public async Task StopAsync(TimeSpan drain)", StringComparison.Ordinal)..];
        var hostStop = stop.IndexOf("await host.StopAsync(drain)", StringComparison.Ordinal);
        var firstRemove = stop.IndexOf("RemoveRelayFolder(relay);", StringComparison.Ordinal);
        var doorStop = stop.IndexOf("await doors.StopAsync()", StringComparison.Ordinal);
        var lastRemove = stop.LastIndexOf("RemoveRelayFolder(relay);", StringComparison.Ordinal);
        Check(hostStop > 0 && firstRemove > hostStop && firstRemove < doorStop && lastRemove > doorStop &&
            stop.Contains("finally { RemoveRelayFolder(relay); }", StringComparison.Ordinal),
            "the relay folder is not removed right after Kestrel closes and again in finally after the door stops");
        var startFail = network[network.IndexOf("catch (OperationCanceledException)", StringComparison.Ordinal)..network.IndexOf("var opened = new ServerNetwork(", StringComparison.Ordinal)];
        Check(startFail.Split("RemoveRelayFolder(relay);").Length == 3, "a failed or cancelled network start leaves the relay folder behind");
        Console.WriteLine("PASS The tailnet relay socket's folder in %TEMP% goes right after Kestrel closes (and again in finally after the door stops) or when network start fails");
    }

    // A junction, which needs no privilege (a symbolic link needs Developer Mode).
    private static bool Junction(string link, string target)
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }

    // A profile folder with a file held open stays; the log says so in fixed words. Once let go of, it goes.
    private static async Task ProfileLeftAsync()
    {
        var delay = GoogleSignInProfile.DeleteRetryDelay;
        GoogleSignInProfile.DeleteRetryDelay = TimeSpan.FromMilliseconds(1);
        var profile = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        try
        {
            var cookies = Path.Combine(profile.Path, "Default", "Network", "Cookies");
            Directory.CreateDirectory(Path.GetDirectoryName(cookies)!);
            File.WriteAllText(cookies, "synthetic");
            var before = LogLength();
            using (new FileStream(cookies, FileMode.Open, FileAccess.Read, FileShare.None))
                await profile.DeleteAsync();
            Check(File.Exists(cookies));
            var said = LogSince(before);
            Check(said.Contains("google profile delete outcome=left service=messages", StringComparison.Ordinal) &&
                !said.Contains(profile.Id, StringComparison.OrdinalIgnoreCase) && !said.Contains(profile.Path, StringComparison.OrdinalIgnoreCase));
            before = LogLength();
            await profile.DeleteAsync();
            Check(!Directory.Exists(profile.Path) && !LogSince(before).Contains("google profile delete", StringComparison.Ordinal));
            Console.WriteLine("PASS A Google sign-in profile that cannot be deleted is left with a fixed-word log line, and goes once let go of");
        }
        finally
        {
            GoogleSignInProfile.DeleteRetryDelay = delay;
            await profile.DeleteAsync();
        }
    }

    // WebView2 frees a profile folder only after its browser process has exited, so both sign-in windows wait for that
    // (bounded) before deleting. The windows are WinUI; their order is checked in their source.
    private static void SignInWindowsWaitForTheBrowser()
    {
        Check(Source("src/MessageLink.App/GoogleSignInWindow.cs").Contains("BrowserExitWait = TimeSpan.FromSeconds(5);", StringComparison.Ordinal));
        foreach (var file in new[] { "src/MessageLink.App/GoogleSignInWindow.cs", "src/MessageLink.App/GoogleVoiceSignInWindow.cs" })
        {
            var window = Source(file);
            var made = window.IndexOf("CoreWebView2Environment.CreateWithOptionsAsync(", StringComparison.Ordinal);
            var watched = window.IndexOf("environment.BrowserProcessExited += (_, _) => browserExited.TrySetResult();", StringComparison.Ordinal);
            // Marked started only once the browser has: without the WebView2 runtime that call throws, and a cleanup
            // marked too early waits the whole BrowserExitWait for an exit that never comes before the "could not open"
            // error.
            var ensured = window.IndexOf("await browser.EnsureCoreWebView2Async(environment, options);", StringComparison.Ordinal);
            var started = window.IndexOf("browserStarted = true;", StringComparison.Ordinal);
            Check(made > 0 && watched > made && ensured > watched && started > ensured && window.Split("browserStarted = true;").Length == 2 &&
                !window.Contains("browserStarting", StringComparison.Ordinal), file);
            var cleanup = window[window.IndexOf("private async Task CleanupAsync()", StringComparison.Ordinal)..];
            var closed = cleanup.IndexOf("browser.Close();", StringComparison.Ordinal);
            var waited = cleanup.IndexOf("if (browserStarted) await Task.WhenAny(browserExited.Task, Task.Delay(", StringComparison.Ordinal);
            var deleted = cleanup.IndexOf("await profile.DeleteAsync();", StringComparison.Ordinal);
            Check(closed > 0 && waited > closed && deleted > waited, file);
            // The window itself closes in the cleanup, before the wait, rather than after it in SignInAsync.
            Check(cleanup.IndexOf("if (!closed) Close();", StringComparison.Ordinal) is var shut && shut > closed && shut < waited && !window.Contains("if (!window.closed) window.Close();", StringComparison.Ordinal), file);
        }
        Console.WriteLine("PASS Both Google sign-in windows wait, bounded, for their browser to exit before deleting its profile");
    }

    // The ids of conversations open in their own windows are sealed in the layout file; the places stay readable.
    private static async Task LayoutSealsWindowIdsAsync()
    {
        const string voice = "gvoice:0123456789abcdef:t.+15550100147";
        var file = Path.Combine(HarnessIsolation.DataRoot, "shell-layout-v1.json");
        var before = File.Exists(file) ? File.ReadAllText(file) : null;
        var protector = ShellLayoutStore.Protector;
        ShellLayoutStore.Protector = new Xor();
        try
        {
            ShellLayoutStore.Load();
            await ShellLayoutStore.SaveConversationWindowsAsync([new(voice, 10, 20, 560, 780), new("messenger:7", 30, 40, 600, 700, Maximized: true)]);
            var text = File.ReadAllText(file);
            Check(Hidden(text, "gvoice:", "t.+", "t.\\u002B", "15550100147", "messenger:") && text.Contains("\"X\":10", StringComparison.Ordinal) && text.Contains("sealed:", StringComparison.Ordinal));
            var read = ShellLayoutStore.Load();
            Check(read.ConversationWindows is [{ ChatId: voice, X: 10, Y: 20, Width: 560, Height: 780 }, { ChatId: "messenger:7", Maximized: true }]);
            // The main window's own save keeps them, still sealed.
            await ShellLayoutStore.SaveAsync(new ShellLayout(ThreadWidth: 400));
            Check(Hidden(File.ReadAllText(file), "gvoice:", "15550100147") && ShellLayoutStore.Load().ConversationWindows is [{ ChatId: voice }, { ChatId: "messenger:7" }]);
            Console.WriteLine("PASS The layout file seals the ids of conversations in their own windows and reads them back");

            // A file with plain ids: read as it is, and sealed by the next save.
            File.WriteAllText(file, $$"""{"Version":1,"ThreadWidth":360,"ConversationWindows":[{"ChatId":"{{voice}}","X":1,"Y":2,"Width":300,"Height":400}]}""");
            Check(ShellLayoutStore.Load().ConversationWindows is [{ ChatId: voice, X: 1, Y: 2 }]);
            await ShellLayoutStore.SaveAsync(new ShellLayout(ThreadWidth: 360));
            Check(Hidden(File.ReadAllText(file), "gvoice:", "15550100147") && ShellLayoutStore.Load().ConversationWindows is [{ ChatId: voice, X: 1 }]);
            Console.WriteLine("PASS A layout file with plain ids still opens its windows, and the next save seals them");

            // Sealed as the file is read, so the save made as Windows ends the session has nothing left to seal: with
            // the protector gone by then, a plain id read at launch is still written sealed.
            var unseen = "gvoice:0123456789abcdef:t.+15550100188";
            var sealedLayout = File.ReadAllText(file);
            File.WriteAllText(file, $$"""{"Version":1,"ThreadWidth":360,"ConversationWindows":[{"ChatId":"{{unseen}}","X":5,"Y":6,"Width":300,"Height":400}]}""");
            Check(ShellLayoutStore.Load().ConversationWindows is [{ ChatId: var loaded }] && loaded == unseen);
            var sealer = ShellLayoutStore.Protector;
            ShellLayoutStore.Protector = null;
            await ShellLayoutStore.SaveAsync(new ShellLayout(ThreadWidth: 360));
            ShellLayoutStore.Protector = sealer;
            Check(Hidden(File.ReadAllText(file), "gvoice:", "15550100188") && ShellLayoutStore.Load().ConversationWindows is [{ ChatId: var back }] && back == unseen);
            Console.WriteLine("PASS Plain ids are sealed when the file is read, before any save at session end");
            // The file as the checks below expect it.
            File.WriteAllText(file, sealedLayout);
            ShellLayoutStore.Load();

            // An id that cannot be unsealed is dropped; the window beside it still opens.
            var node = JsonNode.Parse(File.ReadAllText(file))!;
            node["ConversationWindows"]!.AsArray().Insert(0, JsonNode.Parse("""{"ChatId":"sealed:AAAA","X":5,"Y":5,"Width":300,"Height":400}"""));
            File.WriteAllText(file, node.ToJsonString());
            Check(ShellLayoutStore.Load().ConversationWindows is [{ ChatId: voice }]);
            // Without a protector nothing new is written in the clear, and nothing sealed can be read.
            ShellLayoutStore.Protector = null;
            await ShellLayoutStore.SaveConversationWindowsAsync([new("gvoice:0123456789abcdef:t.+15550100999", 0, 0, 300, 400)]);
            Check(Hidden(File.ReadAllText(file), "gvoice:", "15550100999") && ShellLayoutStore.Load().ConversationWindows is { Count: 0 });
            // The app's protector is set before any run reads the file, the probes' included.
            var program = Source("src/MessageLink.App/Program.cs");
            // The separate, exact-argument authentication application never opens conversation windows.
            program = program[program.IndexOf("// The layout file seals the ids", StringComparison.Ordinal)..];
            var set = program.IndexOf("ShellLayoutStore.Protector = new MessageLink.WindowsPlatform.WindowsStateProtector();", StringComparison.Ordinal);
            Check(set > 0 && set < program.IndexOf("--history-layout-probe", StringComparison.Ordinal) && set < program.IndexOf("Application.Start(", StringComparison.Ordinal));
            Console.WriteLine("PASS A window whose id cannot be unsealed is not reopened, and with no protector no id is written");

            // The save at session end runs on the UI thread inside WM_ENDSESSION. A window opened just before has an id
            // not sealed yet, and the protector (WinRT) is never started from the saving thread, nor from the reading
            // one: a WinRT call made there resumes there, the pattern behind a ten-second sign-out.
            var watching = new Watching();
            ShellLayoutStore.Protector = watching;
            Task? saving = null;
            var caller = new Thread(() => saving = ShellLayoutStore.SaveConversationWindowsAsync([new("messenger:" + Guid.NewGuid().ToString("N"), 0, 0, 300, 400)]));
            caller.Start(); caller.Join();
            await saving!;
            Check(watching.Seals > 0 && watching.OffPool == 0, "a window's id was sealed on the saving thread");
            var reader = new Thread(() => ShellLayoutStore.Load());
            reader.Start(); reader.Join();
            Check(watching.Unseals > 0 && watching.OffPool == 0, "a window's id was unsealed on the reading thread");
            var store = Source("src/MessageLink.App/Services/ShellLayoutStore.cs");
            Check(store.Contains("await Task.Run(() => protector.ProtectAsync(plain)).ConfigureAwait(false)", StringComparison.Ordinal) &&
                store.Contains("Task.Run(() => UnsealAsync(windows))", StringComparison.Ordinal) &&
                store.Split("protector.ProtectAsync(").Length == 3 && store.Split("protector.UnprotectAsync(").Length == 2, "a protector call outside the thread pool");
            Console.WriteLine("PASS The layout's ids are sealed and unsealed on the thread pool, never on the thread that saves or reads");
        }
        finally
        {
            ShellLayoutStore.Protector = protector;
            if (before is null) File.Delete(file); else File.WriteAllText(file, before);
            ShellLayoutStore.Load();
        }
    }

    private static bool Hidden(string text, params string[] words) => words.All(word => !text.Contains(word, StringComparison.Ordinal));

    private static long LogLength()
    {
        AppLog.Flush();
        return File.Exists(AppLog.FilePath) ? new FileInfo(AppLog.FilePath).Length : 0;
    }

    private static string LogSince(long offset)
    {
        AppLog.Flush();
        if (!File.Exists(AppLog.FilePath)) return "";
        using var file = new FileStream(AppLog.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Seek(Math.Min(offset, file.Length), SeekOrigin.Begin);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    // Sealed here means changed and marked, so the file can be searched for what it must not hold; anything unmarked
    // does not open.
    internal sealed class Xor : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).Prepend((byte)0xEE).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) =>
            value is [0xEE, ..] ? Task.FromResult(value[1..].Select(b => (byte)(b ^ 0x5A)).ToArray()) : throw new CryptographicException("Not sealed here.");
    }

    // Xor that counts its calls, and any made off the thread pool.
    private sealed class Watching : IStateProtector
    {
        private readonly Xor xor = new();
        public int Seals, Unseals, OffPool;
        public Task<byte[]> ProtectAsync(byte[] value) { Count(ref Seals); return xor.ProtectAsync(value); }
        public Task<byte[]> UnprotectAsync(byte[] value) { Count(ref Unseals); return xor.UnprotectAsync(value); }
        private void Count(ref int calls)
        {
            Interlocked.Increment(ref calls);
            if (!Thread.CurrentThread.IsThreadPoolThread) Interlocked.Increment(ref OffPool);
        }
    }

    private static string Source(string relative) => File.ReadAllText(Path.Combine(RepositoryRoot(), relative.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Local data hygiene assertion failed at LocalDataHygieneChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
