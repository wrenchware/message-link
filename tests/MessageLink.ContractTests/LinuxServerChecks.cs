using MessageLink.Server;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.GoogleMessages.Spike;
using MessageLink.Protocol;
using MessageLink.Server.Linux;

// messages-server: the Linux server. Its project reaches nothing Windows-only; the providers it does not run refuse
// every account action with one fixed word and start no helper; and a sealing key is made only where nothing sealed
// exists yet. The server itself is a Linux program the harness cannot start (it is smoke-tested under WSL), so its
// composition, keys and refusals are linked here and run on Windows.
internal static class LinuxServerChecks
{
    public static async Task RunAsync()
    {
        Project();
        Options();
        Keys();
        await LedgerAsync();
        await RefusalsAsync();
        await DataScanAsync();
        await KeptAsync();
        LogLines();
        Sources();
    }

    private static string Folder => Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux");

    private static void Project()
    {
        var project = Strip(File.ReadAllText(Path.Combine(Folder, "MessageLink.Server.Linux.csproj")));
        Check(project.Contains("<TargetFramework>net10.0</TargetFramework>", StringComparison.Ordinal) && project.Contains("<OutputType>Exe</OutputType>", StringComparison.Ordinal)
            && project.Contains("<AssemblyName>messages-server</AssemblyName>", StringComparison.Ordinal), "the Linux host is not a net10.0 console program named messages-server");
        // The publish names the runtime; a project that fixed one would build only for it.
        Check(!Regex.IsMatch(project, "<RuntimeIdentifier>"), "the Linux host's project fixes a runtime");
        foreach (var word in new[] { "-windows", "WindowsAppSDK", "WinUI", "WebView2", "WinRT", "UseWPF", "UseWindowsForms", "MessageLink.Windows" })
            Check(!project.Contains(word, StringComparison.OrdinalIgnoreCase), "the Linux host's project names " + word);
        // Every project it reaches, however deep, is plain net10.0 and none is the app or a Windows library.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>([Path.Combine(Folder, "MessageLink.Server.Linux.csproj")]);
        while (pending.TryDequeue(out var path))
        {
            if (!seen.Add(Path.GetFullPath(path))) continue;
            var text = Strip(File.ReadAllText(path));
            Check(Regex.Match(text, "<TargetFramework>([^<]+)</TargetFramework>").Groups[1].Value == "net10.0", Path.GetFileName(path) + " is not plain net10.0");
            foreach (Match reference in Regex.Matches(text, "ProjectReference Include=\"([^\"]+)\""))
            {
                var name = Path.GetFileName(reference.Groups[1].Value);
                Check(!name.StartsWith("MessageLink.Windows", StringComparison.Ordinal) && name != "MessageLink.App.csproj" && name != "MessageLink.Server.Windows.csproj",
                    Path.GetFileName(path) + " references " + name);
                pending.Enqueue(Path.Combine(Path.GetDirectoryName(path)!, reference.Groups[1].Value));
            }
        }
        Check(seen.Count >= 7, "the Linux host's project graph was not walked");
        var locks = File.ReadAllText(Path.Combine(Folder, "packages.lock.json"));
        Check(!Regex.IsMatch(locks, "\"(Microsoft\\.WindowsAppSDK|Microsoft\\.WinUI|Microsoft\\.Web\\.WebView2|Microsoft\\.Windows\\.SDK\\.NET|Microsoft\\.Windows\\.CsWinRT)[^\"]*\""),
            "the Linux host's packages include a Windows-only one");
        // Its linked files are plain C# too.
        foreach (Match linked in Regex.Matches(project, "Compile Include=\"([^\"]+)\""))
            Check(!Regex.IsMatch(File.ReadAllText(Path.Combine(Folder, linked.Groups[1].Value)), "using (Windows\\.|Microsoft\\.UI|Microsoft\\.Windows|WinRT)"), linked.Groups[1].Value + " names a Windows API");

        var built = Directory.Exists(Path.Combine(Folder, "bin"))
            ? Directory.EnumerateFiles(Path.Combine(Folder, "bin"), "messages-server.dll", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        Check(built is not null, "the Linux host is not built; build the solution before the harness");
        using (var stream = File.OpenRead(built!))
        using (var pe = new System.Reflection.PortableExecutable.PEReader(stream))
        {
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            var names = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToList();
            // SkiaSharp: Google Voice's photo re-encoder (SkiaPhotoReencoder), whose Linux natives the project names.
            // Microsoft.Data.Sqlite: Chrome's cookie store is read as a database (ChromeCookieStore).
            // Microsoft.Win32.Primitives: the facade a Win32Exception comes through, which exists on Linux.
            var known = new[] { "System.", "MessageLink.", "netstandard", "Microsoft.Extensions.DependencyInjection", "SkiaSharp", "Microsoft.Data.Sqlite", "Microsoft.Win32.Primitives" };
            var foreign = names.Where(name => !known.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) || name.StartsWith("MessageLink.Windows", StringComparison.Ordinal)).ToList();
            Check(foreign.Count == 0, "the Linux host's assembly references " + string.Join(", ", foreign));
        }
        var appVersion = Regex.Match(Strip(File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "MessageLink.App.csproj"))), "<Version>([^<]+)</Version>").Groups[1].Value;
        Check(AssemblyName.GetAssemblyName(built!).Version?.ToString(3) == appVersion, "the Linux host is not on the app's version");
        foreach (var property in new[] { "AssemblyName", "Product", "AssemblyTitle", "Description", "Company" })
            if (Regex.Match(project, $"<{property}>([^<]*)</{property}>") is { Success: true } found)
                Check(!found.Groups[1].Value.Contains(EarlierNames.Code, StringComparison.OrdinalIgnoreCase), property + " says the code name");
        foreach (var source in Directory.EnumerateFiles(Folder, "*.cs").Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
            Check(!Regex.IsMatch(File.ReadAllText(source), EarlierNames.InStringLiteral), Path.GetFileName(source) + " holds a string that says the code name");
        Console.WriteLine("PASS The Linux host is a plain net10.0 program named messages-server on the app's version whose projects, packages, linked files and built assembly reach nothing Windows-only, and no string of it says the code name");
    }

    private static void Options()
    {
        static string? None(string _) => null;
        Check(LinuxServerOptions.Parse([], None) == new LinuxServerOptions("/data", false));
        // The network door: port, the names written into the certificate, and a pairing code on demand.
        Check(LinuxServerOptions.Parse([], None) is { Port: 8787, Pair: false, HostNames.Count: 0 });
        Check(LinuxServerOptions.Parse([], name => name == "MESSAGES_PORT" ? "9443" : null).Port == 9443
            && LinuxServerOptions.Parse([], name => name == "MESSAGES_PORT" ? "70000" : null).Port == 8787
            && LinuxServerOptions.Parse([], name => name == "MESSAGES_PORT" ? "x" : null).Port == 8787);
        Check(LinuxServerOptions.Parse([], name => name == "MESSAGES_HOSTNAMES" ? " tower , 192.168.1.20 ,," : null).HostNames.SequenceEqual(["tower", "192.168.1.20"]));
        Check(LinuxServerOptions.Parse(["--pair"], None).Pair && LinuxServerOptions.Parse([], name => name == "MESSAGES_PAIR" ? "1" : null).Pair);
        Check(LinuxServerOptions.Parse(["--restore"], None).Restore && LinuxServerOptions.Parse([], name => name == "MESSAGES_RESTORE" ? "1" : null).Restore);
        Check(!LinuxServerOptions.Parse([], name => name == "MESSAGES_RESTORE" ? "true" : null).Restore && !LinuxServerOptions.Parse(["--restored"], None).Restore);
        Check(LinuxServerOptions.Parse([], name => name == "MESSAGES_DATA" ? "/srv/messages" : null).DataRoot == "/srv/messages"
            && LinuxServerOptions.Parse([], name => name == "MESSAGES_DATA" ? "" : null).DataRoot == "/data");
        var root = Temporary();
        try
        {
            Check(DataFolder.Refusal(Path.Combine(root, "not-mounted")) == "data_missing" && !Directory.Exists(Path.Combine(root, "not-mounted")), "a missing data folder was made or used");
            Check(DataFolder.Refusal(root) is null && !Directory.EnumerateFileSystemEntries(root).Any(), "the write check left a file behind");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("PASS The Linux host restores only with --restore or MESSAGES_RESTORE=1, reads its folder from MESSAGES_DATA (default /data), and refuses a folder that is missing rather than making one");
    }

    // The keys live in their own folder (the /keys volume), off the data folder. A key is made only where the keys
    // folder holds none and the data folder nothing sealed: a lost or unmounted keys volume beside data stops the
    // start, never replaced; a keys folder from another server is refused by its id.
    private static void Keys()
    {
        var lines = new List<string>();
        var root = Temporary();
        try
        {
            (string Data, string Keys) Pair(string name)
            {
                var data = Path.Combine(root, name, "data");
                var keys = Path.Combine(root, name, "keys");
                Directory.CreateDirectory(data);
                Directory.CreateDirectory(keys);
                return (data, keys);
            }
            var (data, keysFolder) = Pair("fresh");
            File.WriteAllText(Path.Combine(data, "server.log"), "x");
            File.WriteAllText(Path.Combine(data, "host.lock"), "");
            var (keys, refusal) = LinuxServerKeys.Prepare(data, keysFolder, lines.Add);
            Check(keys is not null && refusal is null && File.ReadAllBytes(keys.StateKey).Length == 32 && File.ReadAllBytes(keys.HelperKey).Length == 32
                && !File.ReadAllBytes(keys.StateKey).SequenceEqual(File.ReadAllBytes(keys.HelperKey)), "a fresh pair of folders did not get two keys");
            Check(Path.GetDirectoryName(keys!.StateKey) == Path.GetFullPath(keysFolder) && keys.HelperFolder == Path.Combine(Path.GetFullPath(keysFolder), "Messenger"), "the keys are not in the keys folder");
            Check(!Directory.Exists(Path.Combine(data, LinuxServerKeys.LegacyFolder)), "keys were written into the data folder");
            Check(lines.SequenceEqual(["server key created name=state", "server key created name=helper", "server key id created"]), "key lines: " + string.Join(" | ", lines));
            // The data folder names the keys' id, and only the id: not a key's bytes.
            var id = File.ReadAllText(Path.Combine(keysFolder, LinuxServerKeys.IdFile));
            Check(Regex.IsMatch(id, "^[0-9a-f]{32}$") && File.ReadAllText(Path.Combine(data, LinuxServerKeys.MarkerFile)) == id, "the data folder does not name the keys' id");
            var state = File.ReadAllBytes(keys.StateKey);
            var helper = File.ReadAllBytes(keys.HelperKey);
            Check(!Convert.FromHexString(id).SequenceEqual(state[..16]) && !Convert.FromHexString(id).SequenceEqual(helper[..16]));
            // A second start keeps both, byte for byte, once something sealed is there.
            File.WriteAllText(Path.Combine(data, "state.db"), "sealed");
            Check(LinuxServerKeys.Prepare(data, keysFolder, lines.Add).Keys is { } again && File.ReadAllBytes(again.StateKey).SequenceEqual(state) && File.ReadAllBytes(again.HelperKey).SequenceEqual(helper));

            // The keys folder must be there, and must not be the data folder or inside it (by path, or by the same
            // folder reached another way).
            Check(LinuxServerKeys.Prepare(data, Path.Combine(root, "not-mounted"), lines.Add) == (null, "keys_folder_missing") && !Directory.Exists(Path.Combine(root, "not-mounted")), "a missing keys folder was made");
            var (lonely, _) = Pair("same");
            Check(LinuxServerKeys.Prepare(lonely, lonely, lines.Add) == (null, "keys_in_data"), "the data folder was taken as the keys folder");
            Directory.CreateDirectory(Path.Combine(lonely, "keys-inside"));
            Check(LinuxServerKeys.Prepare(lonely, Path.Combine(lonely, "keys-inside"), lines.Add) == (null, "keys_in_data"), "a keys folder inside the data folder was taken");
            Check(LinuxServerKeys.Prepare(Path.Combine(lonely, "keys-inside"), lonely, lines.Add) == (null, "keys_in_data"), "a data folder inside the keys folder was taken");
            Check(Directory.EnumerateFileSystemEntries(lonely).Count() == 1 && !Directory.EnumerateFileSystemEntries(Path.Combine(lonely, "keys-inside")).Any(), "a refused start wrote something");
            // The same folder reached through a link: the probe finds it where the paths do not.
            var linked = Path.Combine(root, "same", "linked");
            var link = TryLink(linked, lonely);
            if (link) Check(LinuxServerKeys.Prepare(lonely, linked, lines.Add) == (null, "keys_in_data"), "the data folder reached through a link was taken as the keys folder");

            // The wrong keys volume: keys of their own beside data sealed under another id.
            var (otherData, otherKeys) = Pair("other");
            Check(LinuxServerKeys.Prepare(otherData, otherKeys, lines.Add).Keys is not null);
            Check(LinuxServerKeys.Prepare(data, otherKeys, lines.Add) == (null, "key_mismatch") && File.ReadAllText(Path.Combine(data, LinuxServerKeys.MarkerFile)) == id, "another server's keys were taken");
            // A lost keys volume beside sealed data: refused, and nothing is made.
            var (lostData, lostKeys) = Pair("lost");
            File.WriteAllText(Path.Combine(lostData, LinuxServerKeys.MarkerFile), id);
            Check(LinuxServerKeys.Prepare(lostData, lostKeys, lines.Add) == (null, "key_missing") && !Directory.EnumerateFileSystemEntries(lostKeys).Any(), "a lost keys volume was replaced");
            foreach (var (name, missing) in new[] { ("state.db", LinuxServerKeys.StateFile), ("Messenger", LinuxServerKeys.HelperFile), ("Server", LinuxServerKeys.StateFile), ("anything-unknown", LinuxServerKeys.HelperFile) })
            {
                var (partData, partKeys) = Pair("data-" + name + "-" + missing);
                if (name.Contains('.')) File.WriteAllText(Path.Combine(partData, name), "sealed");
                else Directory.CreateDirectory(Path.Combine(partData, name));
                foreach (var file in new[] { LinuxServerKeys.StateFile, LinuxServerKeys.HelperFile }.Where(file => file != missing))
                    File.WriteAllBytes(Path.Combine(partKeys, file), state);
                Check(LinuxServerKeys.Prepare(partData, partKeys, lines.Add) == (null, "key_missing") && !File.Exists(Path.Combine(partKeys, missing))
                    && !File.Exists(Path.Combine(partKeys, missing + ".new")), $"a missing {missing} beside {name} was replaced");
            }
            // Something else already in the keys folder (a device store, a certificate) means keys were there: not
            // fresh either.
            var (crowdedData, crowdedKeys) = Pair("crowded");
            Directory.CreateDirectory(Path.Combine(crowdedKeys, "tls"));
            Check(LinuxServerKeys.Prepare(crowdedData, crowdedKeys, lines.Add) == (null, "key_missing"), "keys were made beside a certificate");
            // A key part-way made by a stop (the temporary alone), in folders with nothing else: made afresh.
            var (cutData, cutKeys) = Pair("interrupted");
            File.WriteAllBytes(Path.Combine(cutKeys, LinuxServerKeys.StateFile + ".new"), new byte[7]);
            Check(LinuxServerKeys.Prepare(cutData, cutKeys, lines.Add).Keys is { } made && File.ReadAllBytes(made.StateKey).Length == 32 && !File.Exists(made.StateKey + ".new"), "a part-made key was not made afresh");
            // A key of the wrong size is refused and left as it is.
            foreach (var size in new[] { 0, 31, 33 })
            {
                var (wrongData, wrongKeys) = Pair("wrong-" + size);
                File.WriteAllBytes(Path.Combine(wrongKeys, LinuxServerKeys.StateFile), new byte[size]);
                Check(LinuxServerKeys.Prepare(wrongData, wrongKeys, lines.Add) == (null, "key_invalid") && new FileInfo(Path.Combine(wrongKeys, LinuxServerKeys.StateFile)).Length == size, "a " + size + "-byte key");
            }

            // An older layout: keys in <data>/keys, the certificate in <data>/tls, the Messenger helper's
            // account folders and log in <data>/Messenger. Each moves into the keys folder, whole, and is gone from the
            // data folder; the .NET side's own Messenger files stay.
            var (oldData, oldKeys) = Pair("earlier");
            Directory.CreateDirectory(Path.Combine(oldData, LinuxServerKeys.LegacyFolder));
            File.WriteAllBytes(Path.Combine(oldData, LinuxServerKeys.LegacyFolder, LinuxServerKeys.StateFile), state);
            File.WriteAllBytes(Path.Combine(oldData, LinuxServerKeys.LegacyFolder, LinuxServerKeys.HelperFile), helper);
            Directory.CreateDirectory(Path.Combine(oldData, "tls"));
            File.WriteAllText(Path.Combine(oldData, "tls", "server.key"), "-----BEGIN PRIVATE KEY-----");
            File.WriteAllText(Path.Combine(oldData, "tls", "server.crt"), "-----BEGIN CERTIFICATE-----");
            var account = Path.Combine(oldData, "Messenger", "accounts", "0123456789abcdef0123456789abcdef");
            Directory.CreateDirectory(account);
            File.WriteAllText(Path.Combine(account, "e2ee.db"), "device store");
            File.WriteAllText(Path.Combine(account, "e2ee.db-journal"), "journal");
            File.WriteAllText(Path.Combine(account, "messages.db"), "who talks to whom");
            File.WriteAllText(Path.Combine(oldData, "Messenger", "helper.log"), "helper log");
            File.WriteAllText(Path.Combine(oldData, "Messenger", "session.protected"), "sealed session");
            File.WriteAllText(Path.Combine(oldData, "devices.json"), "sealed");
            // A second account whose history is already in the keys folder too: left in both places, said, and the
            // helper opens neither.
            var twice = Path.Combine(oldData, "Messenger", "accounts", "fedcba9876543210fedcba9876543210");
            Directory.CreateDirectory(twice);
            File.WriteAllText(Path.Combine(twice, "messages.db"), "old copy");
            Directory.CreateDirectory(Path.Combine(oldKeys, "Messenger", "accounts", "fedcba9876543210fedcba9876543210"));
            File.WriteAllText(Path.Combine(oldKeys, "Messenger", "accounts", "fedcba9876543210fedcba9876543210", "messages.db"), "new copy");
            lines.Clear();
            var moved = LinuxServerKeys.Prepare(oldData, oldKeys, lines.Add).Keys!;
            Check(moved is not null && File.ReadAllBytes(moved.StateKey).SequenceEqual(state) && File.ReadAllBytes(moved.HelperKey).SequenceEqual(helper),
                "an earlier build's keys were not moved: " + string.Join(" | ", lines));
            Check(moved!.HelperFolder == Path.Combine(Path.GetFullPath(oldKeys), "Messenger"));
            Check(!Directory.Exists(Path.Combine(oldData, LinuxServerKeys.LegacyFolder)) && !Directory.Exists(Path.Combine(oldData, "tls"))
                && File.ReadAllText(Path.Combine(oldKeys, "tls", "server.key")).StartsWith("-----BEGIN PRIVATE KEY", StringComparison.Ordinal), "the certificate was not moved");
            var movedAccount = Path.Combine(oldKeys, "Messenger", "accounts", "0123456789abcdef0123456789abcdef");
            Check(File.ReadAllText(Path.Combine(movedAccount, "e2ee.db")) == "device store" && File.ReadAllText(Path.Combine(movedAccount, "e2ee.db-journal")) == "journal"
                && File.ReadAllText(Path.Combine(movedAccount, "messages.db")) == "who talks to whom" && !Directory.Exists(account)
                && File.ReadAllText(Path.Combine(oldKeys, "Messenger", "helper.log")) == "helper log" && !File.Exists(Path.Combine(oldData, "Messenger", "helper.log")), "the helper's files were not moved");
            Check(File.Exists(Path.Combine(oldData, "Messenger", "session.protected")) && !File.Exists(Path.Combine(oldKeys, "Messenger", "session.protected")), "the sealed session moved");
            Check(File.ReadAllText(Path.Combine(twice, "messages.db")) == "old copy"
                && File.ReadAllText(Path.Combine(oldKeys, "Messenger", "accounts", "fedcba9876543210fedcba9876543210", "messages.db")) == "new copy", "a store in both places was chosen");
            Check(lines.Contains("server key moved name=state") && lines.Contains("server key moved name=helper") && lines.Contains("server tls moved")
                && lines.Contains("server helper store moved files=3") && lines.Contains("server helper store left_in_data files=1") && lines.Contains("server key id created"), string.Join(" | ", lines));
            if (!OperatingSystem.IsWindows())
                Check(File.GetUnixFileMode(moved.StateKey) == (UnixFileMode.UserRead | UnixFileMode.UserWrite)
                    && File.GetUnixFileMode(Path.Combine(movedAccount, "messages.db")) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "a moved file is readable by others");
            // No line says a key's bytes or a path.
            Check(lines.All(line => Regex.IsMatch(line, "^server (key (created|moved) name=(state|helper)|key id created|tls moved|helper store (moved|left_in_data) files=\\d+)$")), string.Join(" | ", lines));
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("PASS The Linux host keeps its keys, certificate and everything the Messenger helper writes in a keys folder apart from the data (moving an earlier layout's there), makes keys only when both are fresh, and refuses a missing, overlapping, lost or other server's keys folder");
    }

    // A directory link, where this machine allows making one (Windows needs developer mode or elevation); false when it
    // does not.
    private static bool TryLink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return false; }
    }

    // The restore's pacing, on a clock the check moves: at most four restores an hour, a back-off after unclean exits
    // that doubles to 30 minutes, a clean stop that resets it, and a ledger that cannot be read taken as the longest
    // wait.
    private static async Task LedgerAsync()
    {
        var root = Temporary();
        try
        {
            var clock = new Clock();
            var lines = new List<string>();
            var protector = new Xor();
            RestoreLedger Open() => RestoreLedger.For(root, protector, clock, lines.Add);
            // A first start restores at once, and so do the next three clean ones within the hour.
            for (var i = 0; i < RestoreLedger.MaxPerWindow; i++)
            {
                var ledger = Open();
                Check((await ledger.StartAsync("clean")).Wait == TimeSpan.Zero, "clean start " + i + " was held");
                await ledger.RecordAsync();
                clock.Now += TimeSpan.FromMinutes(1);
            }
            // The fifth within the hour waits until the oldest is an hour old.
            var fifth = await Open().StartAsync("clean");
            Check(fifth is { Recent: 4, Unclean: 0 } && fifth.Wait == TimeSpan.FromMinutes(56), "the hourly cap: " + fifth);
            // Moving day: a start that logs no Messenger or Instagram account in is not held by the hour, though it
            // still pays a crash loop's back-off.
            Check((await Open().StartAsync("clean", counted: false)).Wait == TimeSpan.Zero, "a start with nothing of Meta's to log in was held by the hour");
            Check((await Open().StartAsync("unclean", counted: false)).Wait == RestoreLedger.FirstBackoff, "an uncounted start skipped the back-off");
            clock.Now += TimeSpan.FromMinutes(56);
            Check((await Open().StartAsync("clean")).Wait == TimeSpan.Zero, "the cap outlived its hour");

            // A move's two first logins, asked one after the other, are one restore: four moves an hour still fit, a
            // fifth waits.
            var moves = Temporary();
            try
            {
                var ledger = RestoreLedger.For(moves, protector, clock, lines.Add);
                for (var i = 0; i < RestoreLedger.MaxPerWindow; i++)
                {
                    Check(await ledger.PermitAsync() == TimeSpan.Zero && await ledger.PermitAsync() == TimeSpan.Zero, "move " + i + "'s second login was held");
                    clock.Now += RestoreLedger.ShareWithin + TimeSpan.FromMinutes(1);
                }
                Check(await ledger.PermitAsync() > TimeSpan.Zero, "a fifth move within the hour was not held");
            }
            finally { Directory.Delete(moves, true); }

            // A move's two logins asking at once: with three restores in the hour, the second asks while the first is
            // saving the fourth. Both go, and the restore is counted once.
            var together = Temporary();
            try
            {
                var seeded = RestoreLedger.For(together, protector, clock, lines.Add);
                for (var i = 0; i < RestoreLedger.MaxPerWindow - 1; i++)
                {
                    Check(await seeded.PermitAsync() == TimeSpan.Zero, "seeding restore " + i + " was held");
                    clock.Now += RestoreLedger.ShareWithin + TimeSpan.FromMinutes(1);
                }
                var gated = new GatedXor();
                var ledger = RestoreLedger.For(together, gated, clock, lines.Add);
                var first = ledger.PermitAsync();
                await gated.Saving.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var second = ledger.PermitAsync();
                await Task.Delay(50);
                gated.Release.TrySetResult();
                var waits = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
                var file = Path.Combine(together, "Server", RestoreLedger.FileName);
                using var stored = System.Text.Json.JsonDocument.Parse(await protector.UnprotectAsync(File.ReadAllBytes(file)));
                Check(waits.All(wait => wait == TimeSpan.Zero) && stored.RootElement.GetProperty("restores").GetArrayLength() == RestoreLedger.MaxPerWindow,
                    "two logins asking at once: waits " + string.Join(",", waits) + ", restores " + stored.RootElement.GetProperty("restores").GetArrayLength());
            }
            finally { Directory.Delete(together, true); }

            // A move must not log in when its count cannot be kept, or grant its second account a shared permit from
            // that failed save.
            var unsavedMove = Temporary();
            try
            {
                var failing = new RefusableXor { Refuse = true };
                var ledger = RestoreLedger.For(unsavedMove, failing, clock, lines.Add);
                Check(await ledger.PermitAsync() == RestoreLedger.Window, "a move was granted after its restore count failed to save");
                Check(await ledger.PermitAsync() == RestoreLedger.Window, "a failed save granted the second account a shared permit");
                failing.Refuse = false;
                Check(await ledger.PermitAsync() == TimeSpan.Zero, "a move could not retry once its restore count could be saved");
                Check(await ledger.PermitAsync() == TimeSpan.Zero, "a successfully saved move lost its shared permit");
                Console.WriteLine("PASS A move's first and second account logins are deferred when their restore count cannot be saved, and a saved retry grants one shared permit");
            }
            finally { Directory.Delete(unsavedMove, true); }

            // A crash loop: each unclean start in a row waits longer, from 1 minute up to 30.
            var loop = Temporary();
            try
            {
                var waits = new List<TimeSpan>();
                for (var i = 0; i < 8; i++)
                {
                    clock.Now += TimeSpan.FromHours(2);
                    var ledger = RestoreLedger.For(loop, protector, clock, lines.Add);
                    waits.Add((await ledger.StartAsync("unclean")).Wait);
                }
                Check(waits.Select(wait => (int)wait.TotalMinutes).SequenceEqual([1, 2, 4, 8, 16, 30, 30, 30]), "the back-off: " + string.Join(",", waits));
                // A clean stop resets it; "unknown" counts as unclean.
                Check((await RestoreLedger.For(loop, protector, clock, lines.Add).StartAsync("clean")).Wait == TimeSpan.Zero);
                Check((await RestoreLedger.For(loop, protector, clock, lines.Add).StartAsync("unknown")).Wait == RestoreLedger.FirstBackoff);
                // Sealed: the file is not its plain text.
                var file = Path.Combine(loop, "Server", RestoreLedger.FileName);
                Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains("unclean", StringComparison.OrdinalIgnoreCase));
                // Unreadable is the longest wait, never permission.
                File.WriteAllBytes(file, [1, 2, 3]);
                Check((await RestoreLedger.For(loop, protector, clock, lines.Add).StartAsync("clean")).Wait == RestoreLedger.LongestBackoff && lines.Contains("server restore ledger unreadable action=paced"));
            }
            finally { Directory.Delete(loop, true); }
            // The server holds the restore through the ledger and answers waiting clients skipped meanwhile.
            var run = File.ReadAllText(Path.Combine(Folder, "LinuxServerRun.cs"));
            Check(run.Contains("if (options.Restore) restoring = PacedRestoreAsync(composed, stopping.Token);", StringComparison.Ordinal)
                && run.Contains("server restore held reason=paced", StringComparison.Ordinal) && run.Contains("composed.EndRestores();", StringComparison.Ordinal)
                && run.IndexOf("await ledger.RecordAsync()", StringComparison.Ordinal) < run.IndexOf("await composed.RestoreAsync(stop)", StringComparison.Ordinal), "the restore is not paced by the ledger");
            Check(run.Contains("var counted = composed.RestoresAccounts;", StringComparison.Ordinal) && run.Contains("ledger.StartAsync(previousExit, counted)", StringComparison.Ordinal)
                && run.Contains("if (!counted) log(\"server restore counted=no reason=no_meta_account\");", StringComparison.Ordinal), "the start counts a restore that logs no Meta account in");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("PASS A Linux host restores at most four times an hour, backs off 1 to 30 minutes after unclean exits in a row (reset by a clean stop), keeps the count sealed, and reads an unreadable count as the longest wait");
    }

    // The data folder alone is useless: after a session is saved and a device pairs on a test server laid out as the
    // image lays it out, no file under the data folder holds a key, the certificate's key, a device token, the pairing
    // code or a cookie in the clear. (The Messenger helper is a Linux program the harness cannot run; everything it
    // writes goes to the keys folder by MESSAGES_HELPER_PRIVATE_ROOT, which storage_test.go covers.)
    private static async Task DataScanAsync()
    {
        var data = Temporary();
        var keysRoot = Temporary();
        LinuxServerStartup? composed = null;
        var sessionPath = MessageLink.App.Services.Messenger.MessengerBackend.SessionPath;
        var sessionBefore = File.Exists(sessionPath) ? File.ReadAllBytes(sessionPath) : null;
        try
        {
            var (keys, refusal) = LinuxServerKeys.Prepare(data, keysRoot, _ => { });
            Check(keys is not null, "keys: " + refusal);
            var lines = new List<string>();
            composed = LinuxServerStartup.Compose(data, keys!, line => { lock (lines) lines.Add(line); });
            // The phone's list sync keeps its revisions in the server's protected store, so the image's nightly restart
            // does not send it the whole list.
            Check(composed.Host.Services.ConversationSync?.Persistent == true, "the Linux host keeps no conversation list revisions");
            // A session saved as a sign-in saves it, with marker cookies.
            const string Cookie = "cookie-marker-7f3a9c", Secret = "xs-marker-41d2e8";
            var messenger = composed.Services.GetRequiredService<MessageLink.App.Services.Messenger.MessengerBackend>();
            var save = typeof(MessageLink.App.Services.Messenger.MessengerBackend).GetMethod("SaveSessionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            using (var session = System.Text.Json.JsonDocument.Parse($$$"""{"cookies":{"c_user":"{{{Cookie}}}","xs":"{{{Secret}}}"}}"""))
                await (Task)save.Invoke(messenger, [session.RootElement.Clone()])!;
            Check(File.Exists(sessionPath), "no session was saved");
            // The network door as the Linux host opens it: the certificate and the devices' generation with the keys, a
            // code shown off the log.
            var shown = new List<string>();
            var protector = new FileKeyStateProtector(keys!.StateKey);
            var network = await MessageLink.Server.Network.NetworkServer.StartAsync(composed.Host, new MessageLink.Server.Network.NetworkServerOptions(data, protector, line => { lock (lines) lines.Add(line); })
            {
                BindAddress = "127.0.0.1", Port = 0, KeysFolder = keys.Folder, ShowCode = line => { lock (shown) shown.Add(line); },
            });
            byte[] token;
            string code;
            await using (network)
            {
                code = Regex.Match(shown.Single(), "^server pairing code=(\\S+) expires_s=600$").Groups[1].Value;
                var socket = new Uri($"wss://127.0.0.1:{network.Port}{NetworkEndpoint.Target}");
                token = (await NetworkEndpoint.ClaimAsync(socket, Convert.FromHexString(network.Fingerprint), code, "Scan PC", "0.0.0-test").WaitAsync(TimeSpan.FromSeconds(15))).Token;
            }
            lock (lines) Check(lines.Contains("server pairing code issued expires_s=600") && !lines.Any(line => line.Contains(code, StringComparison.Ordinal)), "the code reached the log");
            Check(File.Exists(Path.Combine(keys.Folder, "tls", "server.key")) && File.Exists(Path.Combine(keys.Folder, MessageLink.Server.Network.DeviceRegistry.GenerationFile))
                && !Directory.Exists(Path.Combine(data, "tls")) && File.Exists(Path.Combine(data, MessageLink.Server.Network.DeviceRegistry.FileName)), "the certificate or the generation is not with the keys");

            // What must not be found, in every form it could be written in.
            var secrets = new List<(string What, byte[] Bytes)>();
            void Add(string what, byte[] raw)
            {
                secrets.Add((what, raw));
                secrets.Add((what + " hex", System.Text.Encoding.ASCII.GetBytes(Convert.ToHexStringLower(raw))));
                secrets.Add((what + " HEX", System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(raw))));
                secrets.Add((what + " base64", System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(raw).TrimEnd('='))));
                secrets.Add((what + " base64url", System.Text.Encoding.ASCII.GetBytes(ClientToken.Encode(raw))));
            }
            Add("state key", File.ReadAllBytes(keys.StateKey));
            Add("helper key", File.ReadAllBytes(keys.HelperKey));
            Add("device token", token);
            Add("token hash", System.Security.Cryptography.SHA256.HashData(token));
            foreach (var text in new[] { Cookie, Secret, code, code.Replace("-", "") }) secrets.Add((text, System.Text.Encoding.UTF8.GetBytes(text)));
            foreach (var part in File.ReadAllText(Path.Combine(keys.Folder, "tls", "server.key")).Split('\n').Where(line => line.Length > 20 && !line.StartsWith("-----", StringComparison.Ordinal)))
                secrets.Add(("tls key", System.Text.Encoding.ASCII.GetBytes(part.Trim())));
            var files = Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).Append(sessionPath).ToList();
            // At least the sealed list of devices, the key id and the saved session: what a sign-in and a pairing
            // leave.
            Check(files.Any(file => Path.GetFileName(file) == MessageLink.Server.Network.DeviceRegistry.FileName) && files.Any(file => Path.GetFileName(file) == LinuxServerKeys.MarkerFile)
                && files.Contains(sessionPath), "the scan did not see what it should: " + string.Join(",", files.Select(Path.GetFileName)));
            foreach (var file in files)
            {
                // Shared for writing: a store the running server holds open (history.db and its write-ahead log) is
                // read as it stands.
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                var bytes = buffer.ToArray();
                foreach (var (what, secret) in secrets)
                    Check(bytes.AsSpan().IndexOf(secret) < 0, $"{Path.GetFileName(file)} holds the {what}");
            }
        }
        finally
        {
            if (composed is not null)
            {
                composed.Host.Dispose();
                await composed.Services.DisposeAsync();
            }
            if (sessionBefore is null) File.Delete(sessionPath);
            else File.WriteAllBytes(sessionPath, sessionBefore);
            Directory.Delete(data, true);
            Directory.Delete(keysRoot, true);
        }
        Console.WriteLine("PASS After a saved session and a pairing on a test Linux host, nothing under the data folder holds a key, the TLS key, a device token or its hash, the pairing code or a cookie: the certificate, generation and keys are in the keys folder; its list revisions are kept in its protected store");
    }

    // search.query's kept source and search.warmKept on the Linux server, through its network door: Messenger's kept
    // history, the helper's messages.db in the keys folder with its cells sealed as protection_linux.go seals them,
    // answers as the Windows app's own search answers the same store sealed with DPAPI.
    private static async Task KeptAsync()
    {
        const string Self = "100001";
        var data = Temporary();
        var keysRoot = Temporary();
        var windows = Temporary();
        LinuxServerStartup? composed = null;
        try
        {
            var (keys, refusal) = LinuxServerKeys.Prepare(data, keysRoot, _ => { });
            Check(keys is not null, "keys: " + refusal);
            var lines = new List<string>();
            composed = LinuxServerStartup.Compose(data, keys!, line => { lock (lines) lines.Add(line); });
            Check(composed.Host.Services.KeptHistory is { Covers: "Messenger" }, "the Linux host keeps no kept history");
            // The store where the helper keeps it on this server (messengerAccountFolder under
            // MESSAGES_HELPER_PRIVATE_ROOT), sealed with the helper's key.
            var helperKey = File.ReadAllBytes(keys!.HelperKey);
            var account = MessageLink.App.Services.Messenger.MessengerKeptAccount.In(keys.HelperFolder, Self);
            Check(account.DatabasePath.StartsWith(keys.Folder, StringComparison.Ordinal), "the kept store is looked for outside the keys folder");
            Directory.CreateDirectory(Path.GetDirectoryName(account.DatabasePath)!);
            MessengerHistorySearchChecks.CreateStore(account.DatabasePath, account.OwnerKey, 120, value => SealForServer(helperKey, value));
            var before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(account.DatabasePath)));
            // And the same store as the Windows helper seals it, which the Windows app's own MessengerKeptHistory
            // reads.
            var windowsStore = Path.Combine(windows, "messages.db");
            MessengerHistorySearchChecks.CreateStore(windowsStore, account.OwnerKey, 120);

            // Signed in: the conversation list names the account's own id, and one conversation as the list shows it.
            var messenger = composed.Services.GetRequiredService<MessageLink.App.Services.Messenger.MessengerBackend>();
            var chatsField = typeof(MessageLink.App.Services.Messenger.MessengerBackend).GetField("chats", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var listed = new MessageLink.App.Services.Messenger.MessengerChat("5002", "Trip (as listed)",
                [new(Self, "Me", true, Self), new("200002", "Ana Synthetic", false, "200002")], "", DateTimeOffset.UtcNow, false, true);
            chatsField.SetValue(messenger, new[] { listed });
            Check(messenger.SelfId == Self, "the synthetic list does not name the account");

            var protector = new FileKeyStateProtector(keys.StateKey);
            var shown = new List<string>();
            var network = await MessageLink.Server.Network.NetworkServer.StartAsync(composed.Host, new MessageLink.Server.Network.NetworkServerOptions(data, protector, line => { lock (lines) lines.Add(line); })
            {
                BindAddress = "127.0.0.1", Port = 0, KeysFolder = keys.Folder, ShowCode = line => { lock (shown) shown.Add(line); },
            });
            await using (network)
            {
                var code = Regex.Match(shown.Single(), "^server pairing code=(\\S+) expires_s=600$").Groups[1].Value;
                var socket = new Uri($"wss://127.0.0.1:{network.Port}{NetworkEndpoint.Target}");
                var pin = Convert.FromHexString(network.Fingerprint);
                var (_, token) = await NetworkEndpoint.ClaimAsync(socket, pin, code, "Kept phone", "0.0.0-test").WaitAsync(TimeSpan.FromSeconds(15));
                using var client = new ProtocolClient(NetworkEndpoint.Connector(socket, pin, _ => Task.FromResult<byte[]?>(token)), "0.0.0-test", client: "android");
                await client.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(15));
                var proxy = new KeptHistoryProxy(client);
                var windowsSide = new MessageLink.App.Services.Messenger.MessengerKeptHistory(() => account with { DatabasePath = windowsStore },
                    messenger.KnownChat, _ => { }, new MessageLink.WindowsPlatform.MessengerSealedCells());
                string Json(object? value) => System.Text.Json.JsonSerializer.Serialize(value, ProtocolJson.Options);
                SearchRequest[] requests =
                [
                    new("birthday", SearchKind.Messages), new("cake", SearchKind.Messages), new("", SearchKind.Messages, "messenger:5002"),
                    new("", SearchKind.Messages, Filters: new(Content: SearchContent.Photos)), new("guide", SearchKind.Messages, Filters: new(Content: SearchContent.Links)),
                    new("filler", SearchKind.Messages), new("birthday", SearchKind.Messages, Filters: new(Service: "Google Messages")),
                ];
                var found = 0;
                foreach (var request in requests)
                {
                    var served = await proxy.SearchAsync(request, default).WaitAsync(TimeSpan.FromSeconds(15));
                    var expected = await windowsSide.SearchAsync(request, default).WaitAsync(TimeSpan.FromSeconds(15));
                    Check(Json(served) == Json(expected), $"the server's kept answer differs from the Windows app's for '{request.Query}' {request.ChatId} {Json(request.Filters)}: {served.Count} against {expected.Count}");
                    found += served.Count > 0 ? 1 : 0;
                }
                Check(found >= 5, "the kept cases found little to compare: " + found);
                var birthday = await proxy.SearchAsync(new("birthday", SearchKind.Messages), default);
                // The three a search should find (m1, m2 and the encrypted m3); a deleted conversation, a deleted
                // message and one before a clear are not.
                Check(birthday.Select(hit => hit.Message!.Id).Order(StringComparer.Ordinal).SequenceEqual(["messenger:m1", "messenger:m2", "messenger:m3"]),
                    "the kept search found " + string.Join(",", birthday.Select(hit => hit.Message!.Id)));
                // A conversation the list shows is presented as the list shows it; another from the store's own
                // identity.
                Check(birthday.Single(hit => hit.Message!.Id == "messenger:m2").Chat.Title == "Trip (as listed)"
                    && birthday.Single(hit => hit.Message!.Id == "messenger:m1").Chat.Title == "Ana Synthetic", "the conversations are not named as the list and the store name them");

                // The warm-up is served (not refused as a server without kept history refuses it).
                var warm = await client.CallAsync<Done>(ProtocolMethods.SearchWarmKept).WaitAsync(TimeSpan.FromSeconds(15));
                Check(warm is not null, "search.warmKept was not served");

                // Signed out: the list names nobody, and the kept source answers nothing rather than the last account's
                // history.
                chatsField.SetValue(messenger, Array.CreateInstance(listed.GetType(), 0));
                Check((await proxy.SearchAsync(new("birthday", SearchKind.Messages), default)).Count == 0, "a signed-out host answered from the kept history");
            }
            // A cell the helper itself sealed (protectString in protection_linux.go, run under WSL with a throwaway
            // key) opens, so the layout above is the helper's and not only this harness's. The same key's cell in the
            // older seal (MSP 2) opens nothing: every store has been sealed again (a start counted resealed=0).
            var vectorKey = Path.Combine(keysRoot, "vector.key");
            File.WriteAllBytes(vectorKey, Convert.FromHexString("36ecbd3f7d42c540771eb04417b8b194d303865ba9c2a28c4bd7bae75e423e79"));
            Check(new HelperKeyFileCells(vectorKey).Open(Convert.FromHexString("4d4c53017af02fdc6ac18070af70e064d306879fae706d7d308d5f4736a39b9344b97e3aadcaaa1df3363d28de1b55d6a0b0106c19"))
                is { } fromGo && System.Text.Encoding.UTF8.GetString(fromGo) == "synthetic kept vector", "a cell the Linux helper sealed did not open");
            Check(new HelperKeyFileCells(vectorKey).Open(Convert.FromHexString("4d535002c661e37c785ab40247bea36a69bdb8577833e68cf7a5a88632a591c8660ac2b3243513fc891a4a83980a65a1a6c44c6a9e"))
                is null, "a cell in the older seal still opened");
            // The earlier cell under this seal's prefix fails AES-GCM's check of the associated data, so the prefix
            // alone opens nothing.
            var swapped = Convert.FromHexString("4d535002c661e37c785ab40247bea36a69bdb8577833e68cf7a5a88632a591c8660ac2b3243513fc891a4a83980a65a1a6c44c6a9e");
            new byte[] { (byte)'M', (byte)'L', (byte)'S', 1 }.CopyTo(swapped, 0);
            Check(new HelperKeyFileCells(vectorKey).Open(swapped) is null, "a cell opened under the other seal's associated data");
            // Cells sealed any other way open nothing here: the Windows store's, another server's key, and a cut-off
            // cell.
            var cells = new HelperKeyFileCells(keys.HelperKey);
            var other = Path.Combine(keysRoot, "other.key");
            File.WriteAllBytes(other, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var good = SealForServer(helperKey, "synthetic value");
            Check(cells.Open(good) is { } plain && System.Text.Encoding.UTF8.GetString(plain) == "synthetic value", "a cell sealed with the helper's key did not open");
            Check(new HelperKeyFileCells(other).Open(good) is null && cells.Open(good[..^1]) is null && cells.Open(good[..20]) is null
                && cells.Open(SealForServer(helperKey, "x").Select((b, i) => i == 3 ? (byte)2 : b).ToArray()) is null, "a cell that is not this server's opened");
            using (var windowsCells = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + windowsStore + ";Mode=ReadOnly;Pooling=False"))
            {
                windowsCells.Open();
                using var command = windowsCells.CreateCommand();
                command.CommandText = "SELECT body FROM encrypted_message WHERE id='m1'";
                Check(cells.Open((byte[])command.ExecuteScalar()!) is null, "a Windows (DPAPI) cell opened with the server's key");
            }
            // Read only: the store is byte for byte what it was, with nothing beside it, and no message text reached a
            // server line.
            Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(account.DatabasePath))) == before
                && Directory.GetFiles(Path.GetDirectoryName(account.DatabasePath)!).Select(Path.GetFileName).SequenceEqual(["messages.db"]), "the kept store was written to");
            lock (lines) Check(!lines.Any(line => new[] { "birthday", "cake", "Synthetic", "Trip" }.Any(word => line.Contains(word, StringComparison.OrdinalIgnoreCase))), "a message or name reached a log line");
        }
        finally
        {
            if (composed is not null)
            {
                composed.Host.Dispose();
                await composed.Services.DisposeAsync();
            }
            Directory.Delete(data, true);
            Directory.Delete(keysRoot, true);
            Directory.Delete(windows, true);
        }
        Console.WriteLine("PASS The Linux host answers search.query's kept source and search.warmKept over its network door from the Messenger helper's store in its keys folder, sealed with the helper's key, as the Windows app answers the same store; signed out it answers nothing, and a cell sealed any other way opens nothing");
    }

    // protectLocal in the helper's protection_linux.go: "MLS" 1, a 12-byte nonce, then Go's GCM Seal (ciphertext, then
    // the tag), with its associated data.
    private static byte[] SealForServer(byte[] key, string value)
    {
        var plain = System.Text.Encoding.UTF8.GetBytes(value);
        var result = new byte[4 + 12 + plain.Length + 16];
        new byte[] { (byte)'M', (byte)'L', (byte)'S', 1 }.CopyTo(result, 0);
        System.Security.Cryptography.RandomNumberGenerator.Fill(result.AsSpan(4, 12));
        using var aes = new System.Security.Cryptography.AesGcm(key, 16);
        aes.Encrypt(result.AsSpan(4, 12), plain, result.AsSpan(16, plain.Length), result.AsSpan(16 + plain.Length), "Message Link server Messenger retained history v1"u8);
        return result;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Xor : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    private sealed class RefusableXor : IStateProtector
    {
        private readonly Xor inner = new();
        public bool Refuse;
        public Task<byte[]> ProtectAsync(byte[] value) => Refuse ? throw new IOException("synthetic save refusal") : inner.ProtectAsync(value);
        public Task<byte[]> UnprotectAsync(byte[] value) => inner.UnprotectAsync(value);
    }

    // Xor whose first seal waits to be released, and says when it began: a save held open so a second caller can ask
    // meanwhile.
    private sealed class GatedXor : IStateProtector
    {
        private readonly Xor inner = new();
        public readonly TaskCompletionSource Saving = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<byte[]> ProtectAsync(byte[] value)
        {
            Saving.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return await inner.ProtectAsync(value).ConfigureAwait(false);
        }
        public Task<byte[]> UnprotectAsync(byte[] value) => inner.UnprotectAsync(value);
    }

    // Composed as messages-server composes itself, on a scratch folder, with the start's helper rule: every account
    // action of the providers it does not run answers account_failed not_on_this_host over the wire, the Google connect
    // answers unsupported, restarts are refused, the state shows them as not set up, and no helper is started (or could
    // be). Instagram runs there (LinuxInstagramChecks).
    private static async Task RefusalsAsync()
    {
        var root = Temporary();
        var keysRoot = Temporary();
        var spawned = 0;
        var previousSpawn = HelperConnection.AfterSpawn;
        var previousAllowed = HelperConnection.Allowed;
        HelperConnection.AfterSpawn = () => Interlocked.Increment(ref spawned);
        HelperConnection.Allowed = UnavailableProviders.Runs;
        var live = HelperConnection.LiveCount;
        LinuxServerStartup? composed = null;
        try
        {
            var (keys, _) = LinuxServerKeys.Prepare(root, keysRoot, _ => { });
            var lines = new List<string>();
            composed = LinuxServerStartup.Compose(root, keys!, line => { lock (lines) lines.Add(line); });
            var host = composed.Host;
            var (clientEnd, serverEnd) = LoopbackChannel.CreatePair();
            var dispatcher = new ProtocolDispatcher(serverEnd, host.Services, host.Version, new ProtocolCallStats("protocol served", _ => { }), _ => { }, host.Journal);
            var serving = dispatcher.Start();
            var cache = new ServerStateCache();
            var client = new ProtocolClient(clientEnd, host.Version, cache: cache);
            var google = new GoogleMessagesAccountProxy(client, cache);
            var voice = new GoogleVoiceAccountsProxy(client, cache);
            var cookies = new Dictionary<string, string> { ["synthetic"] = "value" };
            var refusals = new (string Name, Func<Task> Call)[]
            {
                ("google sign-in", () => google.SignInAsync(cookies, new Progress<string>(), CancellationToken.None)),
                ("google new device", () => google.SignInAsync(cookies, new Progress<string>(), CancellationToken.None, asNewDevice: true)),
                ("google indexing", () => google.SetHistoryIndexingAsync(true)),
                ("google reset", () => google.ResetLocalAsync("profile")),
                ("google forget avatars", () => google.ForgetAvatarsAsync()),
                ("voice add", () => voice.AddAsync(cookies, "profile")),
                ("voice restore", () => voice.RestoreAsync()),
                ("voice sign out", () => voice.SignOutAsync("0123456789abcdef")),
            };
            foreach (var (name, call) in refusals)
            {
                var failure = await Catch(call);
                Check(failure is InvalidOperationException { Message: AccountFailureWords.NotOnThisServer }, name + " answered " + failure?.GetType().Name + " " + failure?.Message);
            }
            Check(ProtocolDispatcher.IsCodeWord(AccountFailureWords.NotOnThisServer));
            var backend = new ChatBackendProxy(client);
            foreach (var call in new Func<Task>[] { () => backend.DiscoverAsync(), () => backend.GetAccountsAsync() })
                Check(await Catch(call) is BackendException { Failure: BackendFailure.Unsupported, Message: UnavailableGoogleBackend.Sentence }, "the Google connect was not refused");
            var restarts = new HelperRestartProxy(client);
            foreach (var scope in new[] { ProviderScopes.Google, ProviderScopes.Voice("0123456789abcdef") })
                Check(await restarts.RestartAsync(scope, false, false) is { Outcome: "refused", Code: AccountFailureWords.NotOnThisServer }, "a restart of " + scope + " was not refused");
            Check(await restarts.RestartAsync("nowhere:", false, false) is { Outcome: "refused", Code: "unknown_scope" });
            // The state: those two are not set up and not connected, with nothing that reads as a failure.
            await Until(() => host.StatePublisher.Latest is not null);
            var state = host.StatePublisher.Latest!.Value.State;
            Check(state.Scopes.Single(item => item.Scope == ProviderScopes.Google) is { Connected: false, Configured: false }, "Google shows as set up");
            Check(state.Google is { PairingLost: false, SignInExpired: false, LastSignInFailure: null }
                && state.Voice.Count == 0 && state.VoiceKnownKeys.Count == 0, "an unavailable provider's state reads as a failure");
            // And it says which services this server does not run at all, so a client's Settings can say so
            // (MainWindow.ServerServices); a state from a server that does not say is read as nothing absent.
            Check(state.Limits is { GoogleAbsent: true, VoiceAbsent: true, InstagramAbsent: false }, "the state does not say which services are absent here");
            // With Google Messages on (MESSAGES_GOOGLE=1) its account takes the same slot, as a working account: Google
            // is not absent then, and Settings never says "Not available on this server yet" with Google running.
            Check(UnavailableProviders.PortsWithGoogle(new HelperRestartProxy(client), new UnavailableGoogleAccount()) is { GoogleAbsent: false, Voice: not null },
                "a server running Google Messages calls Google absent");
            Check(UnavailableProviders.Ports(new HelperRestartProxy(client)).GoogleAbsent, "a server without Google Messages does not call it absent");
            Check(System.Text.Json.JsonSerializer.Deserialize<ServerLimits>("{\"batchItemLimit\":10}", ProtocolJson.Options)
                is { GoogleAbsent: false, VoiceAbsent: false, InstagramAbsent: false, BatchItemLimit: 10 }, "a state without the absences reads as absent");
            // Neither of their helpers may start, and nothing started one.
            Check(await Catch(() => HelperConnection.StartAsync(HelperExecutables.PathFor("gmessages-helper"))) is IOException
                && await Catch(() => HelperConnection.StartAsync(HelperExecutables.PathFor("gvoice-helper"))) is IOException, "a helper the host does not run could start");
            Check(Volatile.Read(ref spawned) == 0 && HelperConnection.LiveCount == live, "a helper was started");
            // Nothing reached the journal as running, and no line names a cookie.
            Check(host.Journal.RunningCount == 0);
            lock (lines) Check(!lines.Any(line => line.Contains("value", StringComparison.Ordinal) || line.Contains("synthetic", StringComparison.Ordinal)));
            clientEnd.Close();
            await serving.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            HelperConnection.AfterSpawn = previousSpawn;
            HelperConnection.Allowed = previousAllowed;
            if (composed is not null)
            {
                composed.Host.Dispose();
                await composed.Services.DisposeAsync();
            }
            Directory.Delete(root, true);
            Directory.Delete(keysRoot, true);
        }
        Console.WriteLine("PASS On the Linux host Google Messages and Google Voice refuse every account action with account_failed not_on_this_host, the Google connect is unsupported, their restarts are refused, the state shows them not set up, and neither helper can start");
    }

    private static void Sources()
    {
        var program = File.ReadAllText(Path.Combine(Folder, "Program.cs"));
        var startup = File.ReadAllText(Path.Combine(Folder, "LinuxServerStartup.cs"));
        var run = File.ReadAllText(Path.Combine(Folder, "LinuxServerRun.cs"));
        // The helper rule and the keys are in place before anything is composed; the stop is the signals' and runs the
        // providers' shutdown.
        var allowed = program.IndexOf("HelperConnection.Allowed = UnavailableProviders.Runs;", StringComparison.Ordinal);
        var keys = program.IndexOf("LinuxServerKeys.Prepare(", StringComparison.Ordinal);
        var helperKey = program.IndexOf("Environment.SetEnvironmentVariable(\"MESSAGES_HELPER_KEY_FILE\", keys.HelperKey);", StringComparison.Ordinal);
        var composed = program.IndexOf("new LinuxServerRun(", StringComparison.Ordinal);
        Check(allowed > 0 && keys > 0 && helperKey > keys && composed > allowed && composed > helperKey, "the helper rule or keys come after the composition");
        // Everything the Messenger helper writes goes to the keys folder, set before anything can start a helper; the
        // name is the one storage.go reads.
        var privateRoot = program.IndexOf("Environment.SetEnvironmentVariable(MessengerKeptAccount.PrivateRootVariable, keys.HelperFolder);", StringComparison.Ordinal);
        Check(privateRoot > keys && privateRoot < composed && MessageLink.App.Services.Messenger.MessengerKeptAccount.PrivateRootVariable == "MESSAGES_HELPER_PRIVATE_ROOT"
            && File.ReadAllText(Path.Combine(RepositoryRoot(), "helpers", "Messenger", "helper", "storage.go")).Contains("const privateRootVariable = \"MESSAGES_HELPER_PRIVATE_ROOT\"", StringComparison.Ordinal),
            "the helper's private root is not set before the composition, or the two sides name it differently");
        Check(program.IndexOf("ServerLease.TryAcquire", StringComparison.Ordinal) < program.IndexOf("AppLog.UseFile(\"server.log\"", StringComparison.Ordinal), "the log opens before the lease");
        foreach (var signal in new[] { "PosixSignal.SIGTERM", "PosixSignal.SIGINT" }) Check(program.Contains(signal, StringComparison.Ordinal), signal);
        Check(run.Contains("BackendShutdown.StopAsync(composed.Services, budget)", StringComparison.Ordinal) && run.Contains("HelperConnection.RefuseStarts = true;", StringComparison.Ordinal));
        // With Google, Google Voice's feed joins it whenever Voice runs here (left out, no Voice arrival reaches a
        // client, a push or the whole history), and without it Messenger's and Instagram's feeds
        // and restores run alone: asked of the composed servers (VoiceServerChecks, ServerCompositionChecks). The
        // Google keeper is never started.
        Check(!startup.Contains(".Start(", StringComparison.Ordinal));
        // Off Windows each helper is started from the one long-lived thread and told whose death to follow.
        var job = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Backends", "Services", "GoogleMessages", "HelperJob.cs"));
        var connection = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Backends", "Services", "GoogleMessages", "HelperConnection.cs"));
        Check(connection.Contains("HelperJob.Start(StartInfo(executable, arguments, dataRoot))", StringComparison.Ordinal) && !Regex.IsMatch(connection, "Process\\.Start\\(")
            && connection.Contains("MESSAGES_HELPER_PARENT_PID", StringComparison.Ordinal) && job.Contains("IsBackground = true", StringComparison.Ordinal));
        var watch = File.ReadAllText(Path.Combine(RepositoryRoot(), "helpers", "Messenger", "helper", "parentwatch_linux.go"));
        Check(watch.StartsWith("//go:build linux", StringComparison.Ordinal) && watch.Contains("PR_SET_PDEATHSIG", StringComparison.Ordinal) && watch.Contains("os.Getppid() != parent", StringComparison.Ordinal));
        Console.WriteLine("PASS messages-server allows only Messenger's and Instagram's helpers and has its keys before it composes, stops on SIGTERM and SIGINT through the providers' shutdown, restores and feeds those two alone, and its helpers follow its death");
    }

    // No log line in the backends or the servers writes an exception's message or its ToString: for anything but this
    // app's own helper codes that is prose which can carry what was being handled (a name, a path, a server's answer).
    // A failure is logged by a fixed word or its type. The only lines allowed are those whose message a `when` filter
    // on the line above has already pinned to fixed words.
    internal static readonly Regex ExceptionText = new(
        "\\b(ex|e|err|error|failure|exception|refusal|refused|problem|fault|inner)\\??\\.(Message\\b|ToString\\(\\))|\\{(ex|e|failure|exception|fault|inner)\\}",
        RegexOptions.Compiled);
    private static readonly Regex LogCall = new("\\b(\\w*Log\\.Write(Now)?|log\\??(\\.Invoke)?|Log\\??(\\.Invoke)?|Trace\\??(\\.Invoke)?|logf)\\(", RegexOptions.Compiled);

    // The log calls in one file's text, each joined to one line from its start to the end of its statement, with the
    // two lines before it.
    internal static IEnumerable<(int Line, string Call, string Before)> LogCalls(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (!LogCall.IsMatch(lines[i]) || lines[i].TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
            var call = lines[i];
            for (var j = i + 1; j < lines.Length && j < i + 6 && !call.TrimEnd().EndsWith(';') && !call.TrimEnd().EndsWith('{') && !call.TrimEnd().EndsWith('}'); j++) call += " " + lines[j].Trim();
            yield return (i + 1, call[LogCall.Match(call).Index..], string.Join(" ", lines[Math.Max(0, i - 2)..i].Select(line => line.Trim())));
        }
    }

    internal static void LogLines()
    {
        // The scanner itself: it finds the lines this check exists for, and passes fixed ones.
        Check(LogCalls("x\n    MessengerLog.Write($\"send refused: {failure.Message}\");\n").Any(call => ExceptionText.IsMatch(call.Call))
            && LogCalls("x\n    AppLog.Write(\n        $\"thing failed {ex.ToString()}\");\n").Any(call => ExceptionText.IsMatch(call.Call))
            && LogCalls("x\n    log($\"bad {ex}\");\n").Any(call => ExceptionText.IsMatch(call.Call))
            && !LogCalls("x\n    AppLog.Write($\"thing failed type={ex.GetType().Name} count={count.ToString()}\");\n").Any(call => ExceptionText.IsMatch(call.Call)), "the log scanner is blind");
        var root = RepositoryRoot();
        var folders = new[] { "MessageLink.Backends", "MessageLink.Server.Windows", "MessageLink.Server.Linux", "MessageLink.Server", "MessageLink.Server.Network" }
            .Select(name => Path.Combine(root, "src", name));
        var files = folders.SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        var scanned = 0;
        var bad = new List<string>();
        foreach (var file in files)
            foreach (var (line, call, before) in LogCalls(File.ReadAllText(file)))
            {
                scanned++;
                if (!ExceptionText.IsMatch(call)) continue;
                // Pinned: the catch's filter just above admits only fixed words, which are all this line can then
                // write.
                if (Regex.IsMatch(before, "when \\((failure|ex)\\.Message is \"[a-z_]+\"( or \"[a-z_]+\")*\\)( \\{)?$") && Regex.IsMatch(call, "reason=\\{(failure|ex)\\.Message\\}")) continue;
                bad.Add($"{Path.GetFileName(file)}:{line}");
            }
        Check(scanned > 300 && files.Count > 100, $"the log scan saw too little: {scanned} calls in {files.Count} files");
        Check(bad.Count == 0, "a log line writes an exception's text: " + string.Join(", ", bad));
        Console.WriteLine($"PASS No log line in the backends or the hosts ({scanned} calls) writes an exception's message or ToString; failures are logged by a fixed word or their type");
    }

    private static async Task<Exception?> Catch(Func<Task> call)
    {
        try { await call(); return null; }
        catch (Exception failure) { return failure; }
    }

    private static async Task Until(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("the host's first state never came");
            await Task.Delay(5);
        }
    }

    private static string Temporary()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-linux-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string Strip(string xml) => Regex.Replace(xml, "<!--.*?-->", "", RegexOptions.Singleline);

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at LinuxServerChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
