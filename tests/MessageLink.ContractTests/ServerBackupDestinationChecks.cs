using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageLink.App.Services.Backup;
using MessageLink.Server.Backup;
using MessageLink.Protocol;

internal static partial class ServerBackupChecks
{
    private static async Task DestinationChecksAsync(string root)
    {
        var made = await MakeServerAsync(root, "destinations");
        var messenger = new Messenger();
        var service = new ServerBackupService(made.Paths, made.Protector, null, messenger, "9.9.9", _ => { });
        Check(service.ChooseFolder("relative") == "not_full");
        Check(service.ChooseFolder(made.Paths.Data) == "internal" && service.ChooseFolder(Path.Combine(made.Paths.Keys, "sub")) == "internal");
        if (!OperatingSystem.IsWindows())
        {
            var missing = Path.Combine(root, "not-mounted");
            Check(service.ChooseFolder(missing) == "missing" && !Directory.Exists(missing), "a missing Linux mount path was created inside the container");
            var alias = Path.Combine(root, "data-alias");
            Directory.CreateSymbolicLink(alias, made.Paths.Data);
            try { Check(service.ChooseFolder(alias) == "internal", "a symlink bypassed the server data restriction"); }
            finally { Directory.Delete(alias); }
        }
        var sentinel = Path.Combine(made.Folder, ".messages-write-check");
        File.WriteAllText(sentinel, "SYNTHETIC existing file");
        Check(service.ChooseFolder(made.Folder) == "chosen" && File.ReadAllText(sentinel) == "SYNTHETIC existing file");
        await service.SetPasswordAsync(Password);
        service.SetEnabled(false);
        var restarted = new ServerBackupService(made.Paths, made.Protector, "ignored-startup-path", messenger, "9.9.9", _ => { });
        Check(restarted.Folder == made.Folder && !restarted.Settings.Enabled && restarted.HasPassword, "destination, password and schedule must survive restart");
        restarted.SetEnabled(true);
        Check((await restarted.BackUpNowAsync()).Succeeded && await restarted.CheckNowAsync() == "ok");
        var good = restarted.Settings.LastSuccess;
        var nameBefore = restarted.Settings.LastName;
        Check(restarted.ChooseFolder(made.Folder) == "chosen" && restarted.Settings.LastSuccess == good && restarted.Settings.LastName == nameBefore,
            "reselecting the same local destination erased its history");
        messenger.Connected = false;
        Check(await restarted.BackUpNowAsync() is { Succeeded: false, Failure: "messenger", Bytes: > 0 } && restarted.Settings.LastSuccess == good,
            "a partial backup claimed complete success");
        Check(restarted.Status().State == ServerBackupStates.Failing && File.Exists(Path.Combine(made.Folder, restarted.Settings.LastName!)));
        Check(ServerRestore.Preview(Path.Combine(made.Folder, restarted.Settings.LastName!), Password).MessengerLeftOut == "not_connected");
        Console.WriteLine("PASS Local destination survives restart, preserves existing files, writes encrypted backups and reports missing Messenger history honestly");

        var valid = new BackupDestination("smb", Server: "127.0.0.1", Share: "fixture", Subfolder: "backups", User: "nobody", Domain: "", Password: "fixture-only");
        Check(BackupDestination.ValidSmb(valid));
        foreach (var path in new[] { "..", "a\\..\\b", "\\root", "a\\", "a:b", "a\0b", "a.\\b", "a?b" })
            Check(!BackupDestination.ValidSmb(valid with { Subfolder = path }), "unsafe SMB path accepted");
        foreach (var host in new[] { "smb://server", "user@server", "server/share", "server:445" }) Check(!BackupDestination.ValidSmb(valid with { Server = host }));
        var protectedFile = Path.Combine(made.Paths.Backup, "destination.protected");
        File.WriteAllText(protectedFile, "damaged");
        var damaged = new ServerBackupService(made.Paths, made.Protector, made.Folder, null, "9.9.9", _ => { });
        Check(damaged.Folder is null && damaged.DestinationUnreadable, "unreadable destination fell back to a different disk");
        Console.WriteLine("PASS Invalid SMB paths are refused and a damaged destination never falls back to another disk");

        var broken = NewServer(root, "destination-save-failure", out var brokenProtector);
        Directory.CreateDirectory(broken.BackupSettings); // Deliberately prevents the settings rename.
        var saving = new ServerBackupService(broken, brokenProtector, null, null, "9.9.9", _ => { });
        Check(saving.ChooseFolder(made.Folder) == "chosen_settings" && saving.Status().Failure == "settings");
        Check(new ServerBackupService(broken, brokenProtector, null, null, "9.9.9", _ => { }).Folder == made.Folder);
        await saving.SetPasswordAsync(Password);
        var passwordAt = saving.Settings.PasswordSetAt;
        Check(saving.HasPassword && saving.Status().Failure == "settings");
        Check(new ServerBackupService(broken, brokenProtector, null, null, "9.9.9", _ => { }).Settings.PasswordSetAt == passwordAt);
        Check(!(await saving.BackUpNowAsync()).Succeeded && saving.Status().LastGood is null, "unsaved result claimed success");
        Directory.Delete(broken.BackupSettings);
        Check((await saving.BackUpNowAsync()).Succeeded && await saving.CheckNowAsync() == "ok", "the saved password did not encrypt the next backup");
        Console.WriteLine("PASS Failed settings persistence is reported and never claims a completed backup");

        var crash = NewServer(root, "destination-crash", out var crashProtector);
        var oldFolder = Path.Combine(root, "old-destination");
        var newFolder = Path.Combine(root, "new-destination");
        Directory.CreateDirectory(oldFolder); Directory.CreateDirectory(newFolder);
        var changing = new ServerBackupService(crash, crashProtector, oldFolder, null, "9.9.9", _ => { });
        await changing.SetPasswordAsync(Password);
        Check((await changing.BackUpNowAsync()).Succeeded);
        var oldSettings = File.ReadAllBytes(crash.BackupSettings);
        File.Delete(crash.BackupSettings); Directory.CreateDirectory(crash.BackupSettings);
        Check(changing.ChooseFolder(newFolder) == "chosen_settings");
        Directory.Delete(crash.BackupSettings); File.WriteAllBytes(crash.BackupSettings, oldSettings);
        var afterCrash = new ServerBackupService(crash, crashProtector, oldFolder, null, "9.9.9", _ => { });
        Check(afterCrash.Folder == newFolder && afterCrash.Settings.LastSuccess is null && afterCrash.Settings.LastName is null);
        Console.WriteLine("PASS A changed destination with interrupted settings persistence cannot inherit the old location's good backup after restart");
        await ShareLocationAsync(root);
    }

    // A share in use, through the same location seam a real file server's SMB is behind: a backup published there under
    // its own tag, counted, read back, listed and copied out for a restore; a refused saved sign-in pauses backups
    // until Test proves it again, and a share that stops answering holds the next try for 30 seconds. The SMB adapter
    // itself is the fixture's (--smb-fixture).
    private static async Task ShareLocationAsync(string root)
    {
        var made = await MakeServerAsync(root, "share-location");
        var share = new MemoryShare();
        var clock = new StepClock();
        var service = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }, clock) { FileServer = share };
        await service.SetPasswordAsync(Password);
        Check(await service.ChooseSmbAsync("nas", "backups", "Message Link", "me", "", "share secret", default) == "chosen" && service.SavedShare is { Server: "nas" });
        var first = await service.BackUpNowAsync();
        Check(first.Succeeded && share.Files.Keys.Count(name => name.EndsWith(BackupFile.Extension, StringComparison.Ordinal)) == 1 && service.Status().Kept == 1, "a backup to the share");
        Check(await service.CheckNowAsync() == "ok", "the share's backup didn't read back");
        var listed = await service.ListRestoreAsync(default);
        var prepared = await service.PrepareRestoreAsync(listed.Single().Name, default);
        Check(File.ReadAllBytes(prepared).AsSpan().SequenceEqual(share.Files[listed.Single().Name]), "the restore's copy differs from the share's backup");
        service.DiscardPrepared(Path.GetFileName(prepared));

        // The share's backup held by another program: in use, as a local folder says it, and checked again shortly; the
        // share answered, so the next try is not held off. One its host keeps online only is said so from the listing,
        // never downloaded.
        var latest = listed.Single().Name;
        share.Held = latest;
        var heldSignIns = share.SignIns;
        Check(await service.CheckNowAsync() == "busy" && service.Status().Check == "busy", "a share's backup another program holds was not said as in use");
        share.Held = null;
        Check(await service.CheckNowAsync() == "ok" && share.SignIns == heldSignIns + 2, "a share's backup in use held off the next check");
        share.OnlineOnly = latest;
        var downloads = share.Downloads;
        Check(await service.CheckNowAsync() == "online_only" && share.Downloads == downloads, "a share's backup kept online only was downloaded, or not said as online only");
        share.OnlineOnly = null;
        // The SMB listing: a placeholder flagged a reparse point as well as online only is listed as online only, not
        // dropped (the check would read an older backup in its place); a plain link and a folder are still never
        // listed.
        SMBLibrary.FileDirectoryInformation Entry(SMBLibrary.FileAttributes attributes) =>
            new() { FileName = latest, FileAttributes = attributes, EndOfFile = 10, LastWriteTime = DateTime.UtcNow };
        Check(SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.ReparsePoint | (SMBLibrary.FileAttributes)0x400000)) is { OnlineOnly: true }
            && SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.Offline)) is { OnlineOnly: true } && SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.Archive)) is { OnlineOnly: false }
            && SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.ReparsePoint)) is null && SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.Directory | SMBLibrary.FileAttributes.Offline)) is null,
            "the share's listing dropped an online-only placeholder, or listed a link or a folder");

        // The saved sign-in refused: the backup fails and backups pause, never signing in again by themselves; Test
        // with the share's password back resumes them.
        share.Password = "changed";
        Check(await service.BackUpNowAsync() is { Succeeded: false, Failure: "auth" } && (await service.RunAsync()).Refusal == "auth", "a refused sign-in didn't pause backups");
        var signIns = share.SignIns;
        Check(await service.CheckNowAsync() is not "ok" && share.SignIns == signIns, "a paused share was signed in to again");
        share.Password = "share secret";
        clock.Now += TimeSpan.FromSeconds(31);
        Check(await service.TestDestinationAsync(default) == "ok" && (await service.BackUpNowAsync()).Succeeded && service.Status().Kept == 2, "Test didn't resume the share's backups");

        // A share that stops answering: the backup fails and the next one within 30 seconds is not tried against it.
        share.Answering = false;
        Check(await service.BackUpNowAsync() is { Succeeded: false, Failure: "unavailable" });
        share.Answering = true;
        signIns = share.SignIns;
        Check(await service.BackUpNowAsync() is { Succeeded: false } && share.SignIns == signIns, "a share that didn't answer was tried again at once");
        clock.Now += TimeSpan.FromSeconds(31);
        Check((await service.BackUpNowAsync()).Succeeded, "the share's hold didn't end");

        // A Restore list begun on the share and refused after a local folder was chosen meanwhile: the refusal was the
        // old location's, so the folder's backups are not paused by it.
        var local = Directory.CreateDirectory(Path.Combine(root, "share-location-local")).FullName;
        share.Password = "changed";
        share.OnOpen = () => { share.OnOpen = null; Check(service.ChooseFolder(local) == "chosen", "the folder wasn't chosen while the list ran"); };
        Check(await Throws(() => service.ListRestoreAsync(default)), "the refused list didn't fail");
        Check(service.Folder == local && (await service.RunAsync()).Started && await service.IdleAsync(TimeSpan.FromSeconds(4)) && service.Settings.LastFailure is null,
            "a share's refusal paused the folder chosen after it");
        Console.WriteLine("PASS A share's backup is published, counted, read back and copied out for a restore; a refused sign-in pauses backups until Test, and one that stops answering holds the next try");
    }

    private sealed class StepClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // One share's folder in memory, signed in with one password.
    private sealed class MemoryShare : IFileServer
    {
        public readonly Dictionary<string, byte[]> Files = new(StringComparer.OrdinalIgnoreCase);
        public string Password = "share secret";
        public bool Answering = true;
        public int SignIns, Downloads;
        // A file another program holds open (the share answers with a sharing violation), and one its host keeps online
        // only.
        public string? Held, OnlineOnly;
        public Action? OnOpen;

        public ShareListing Browse(BackupDestination signIn, CancellationToken token) => new("ok", []);
        public string MakeFolder(BackupDestination place, string name, CancellationToken token) => "made";

        public IShareSession Open(BackupDestination share, CancellationToken token)
        {
            SignIns++;
            OnOpen?.Invoke();
            if (!Answering) throw new BackupDestinationException("unavailable");
            if (share.Password != Password) throw new BackupDestinationException("auth");
            return new Session(this);
        }

        private sealed class Session(MemoryShare share) : IShareSession
        {
            public IReadOnlyList<BackupListing> List() => [.. share.Files.Select(file => new BackupListing(file.Key, file.Value.Length, DateTimeOffset.UtcNow, file.Key == share.OnlineOnly))];
            public void Download(string name, Stream output)
            {
                share.Downloads++;
                if (name == share.Held) throw SmbBackupDestination.Refusal(SMBLibrary.NTStatus.STATUS_SHARING_VIOLATION);
                output.Write(share.Files.TryGetValue(name, out var bytes) ? bytes : throw new BackupDestinationException("missing", true));
            }
            public void Publish(string local, string name) => share.Files.Add(name, File.ReadAllBytes(local));
            public void Delete(string name) => share.Files.Remove(name);
            public void Probe() { }
            public void Dispose() { }
        }
    }

    // Explicit opt-in: real SMB3 against tools/smb-fixture.sh on loopback, never a real file server's address or share.
    public static async Task<int> RunSmbFixtureAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "message-link-smb-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var destination = new BackupDestination("smb", Server: "127.0.0.1", Share: "fixture", Subfolder: "backups", User: "nobody", Domain: "", Password: "fixture-only");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = limit.Token;
        var madeNames = new List<string>();
        try
        {
            await DestinationChecksAsync(root);
            using (var smb = new SmbBackupDestination(destination, token, 14459)) smb.Probe();
            Console.WriteLine("PASS SMB3 fixture authenticated, listed, wrote, flushed, read, renamed and deleted a probe");
            var shares = SmbBackupDestination.Browse(destination with { Share = "", Subfolder = "" }, token, 14459).Names;
            Check(shares.Contains("fixture") && shares.Contains("readonly") && !shares.Any(share => share.EndsWith('$')), "shares: " + string.Join(", ", shares));
            Check(SmbBackupDestination.Browse(destination with { Subfolder = "" }, token, 14459).Names.Contains("backups"));
            // New folder on a share: made once, then said to be there; a name with a separator never reaches the share;
            // a read-only share refuses. The fixture is disposable, so the folder is left in it.
            var newFolder = "new-" + Guid.NewGuid().ToString("N")[..8];
            Check(SmbBackupDestination.MakeFolder(destination, newFolder, token, 14459) == "made" && SmbBackupDestination.MakeFolder(destination, newFolder, token, 14459) == "exists");
            Check(SmbBackupDestination.Browse(destination, token, 14459).Names.Contains(newFolder) && SmbBackupDestination.Browse(destination with { Subfolder = "backups\\" + newFolder }, token, 14459) is { Names.Count: 0 });
            try { SmbBackupDestination.MakeFolder(destination, "a\\b", token, 14459); throw new Exception("SMB fixture made a folder by a path"); }
            catch (BackupDestinationException e) { Check(e.Code == "name"); }
            try { SmbBackupDestination.MakeFolder(destination with { Share = "readonly", Subfolder = "" }, newFolder, token, 14459); throw new Exception("SMB fixture made a folder on a read-only share"); }
            catch (BackupDestinationException e) { Check(e.Code == "denied", "read-only share: " + e.Code); }
            // A file with the name is said, not taken for a folder; browsing it as one is a folder that isn't there,
            // not a server that didn't answer.
            var plainFile = "plain-" + newFolder;
            File.WriteAllBytes(Path.Combine(root, "file-sentinel"), [1]);
            using (var smb = new SmbBackupDestination(destination, token, 14459)) smb.Publish(Path.Combine(root, "file-sentinel"), plainFile);
            madeNames.Add(plainFile);
            Check(SmbBackupDestination.MakeFolder(destination, plainFile, token, 14459) == "file", "a new folder over a file");
            try { SmbBackupDestination.Browse(destination with { Subfolder = "backups\\" + plainFile }, token, 14459); throw new Exception("SMB fixture listed a file as a folder"); }
            catch (BackupDestinationException e) { Check(e.Code == "missing", "a file browsed as a folder: " + e.Code); }
            Console.WriteLine("PASS SMB fixture makes a new folder once, by a plain name only, not over a file, and not on a read-only share");
            try { SmbBackupDestination.Browse(destination with { Share = "", Subfolder = "", Password = "wrong-fixture-password" }, token, 14459); throw new Exception("SMB fixture listed shares with a wrong password"); }
            catch (BackupDestinationException e) { Check(e.Code == "auth"); }
            try { SmbBackupDestination.Browse(destination with { Subfolder = "absent" }, token, 14459); throw new Exception("SMB fixture listed an absent folder"); }
            catch (BackupDestinationException e) { Check(e.Code == "missing"); }
            Console.WriteLine("PASS SMB fixture lists its shares and a share's folders, and refuses a wrong password and an absent folder");
            foreach (var (bad, reason) in new[] { (destination with { Password = "wrong-fixture-password" }, "auth"),
                (destination with { Share = "absent" }, "share"), (destination with { Subfolder = "absent" }, "missing") })
            {
                try { using var unused = new SmbBackupDestination(bad, token, 14459); throw new Exception("SMB fixture accepted an invalid destination"); }
                catch (BackupDestinationException e) { Check(e.Code == reason); }
            }
            using (var denied = new SmbBackupDestination(destination with { Share = "readonly", Subfolder = "" }, token, 14459))
            {
                try { denied.Probe(); throw new Exception("SMB fixture wrote a read-only share"); }
                catch (BackupDestinationException e) { Check(e.Code == "denied"); }
            }
            Console.WriteLine("PASS SMB fixture rejects bad authentication, absent share/folder and read-only permissions");
            var made = await MakeServerAsync(root, "source");
            var lines = new List<string>();
            var service = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", lines.Add) { FileServer = new SmbFileServer(14459) };
            Check(await service.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "chosen");
            var sealedConfig = File.ReadAllBytes(Path.Combine(made.Paths.Backup, "destination.protected"));
            Check(!Encoding.UTF8.GetString(sealedConfig).Contains("fixture-only", StringComparison.Ordinal));
            await service.SetPasswordAsync(Password);
            Check((await service.BackUpNowAsync()).Succeeded);
            var name = service.Settings.LastName!;
            madeNames.Add(name);
            Check(await service.CheckNowAsync() == "ok");
            // Backups found here: the share's browser counts the backup just written, and dates it.
            var found = SmbBackupDestination.Browse(destination, token, 14459).Backups;
            Check(found is { Count: >= 1, Newest: not null }, "backups found on the share: " + found?.Count);
            var lastGood = service.Settings.LastSuccess;
            Check(await service.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "chosen" &&
                service.Settings.LastSuccess == lastGood && service.Settings.LastName == name, "refreshing SMB credentials erased backup history");
            var restarted = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", lines.Add) { FileServer = new SmbFileServer(14459) };
            Check((restarted.SavedShare is not null) && restarted.Status().LastGood == service.Status().LastGood && await restarted.CheckNowAsync() == "ok");
            Check(!lines.Any(l => l.Contains("fixture-only", StringComparison.Ordinal) || l.Contains("nobody", StringComparison.Ordinal)));
            Console.WriteLine("PASS Encrypted SMB backup reads back after restart and credentials remain protected and absent from logs");

            var target = NewServer(root, "restore", out var protector);
            var restore = new ServerBackupService(target, protector, null, null, "9.9.9", _ => { }) { FileServer = new SmbFileServer(14459) };
            Check(await restore.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "chosen");
            var prepared = await restore.PrepareRestoreAsync(name, token);
            Check(ServerRestore.Preview(prepared, Password, token) is { Messages: 2, MessengerPages: 3 });
            await restore.StageRestoreAsync(new(1, name, Password, [], DateTimeOffset.UtcNow, Path.GetFileName(prepared)));
            var outcome = Opened(await ServerRestore.StartAsync(target, protector, null, () => false, _ => { }, cancellationToken: token));
            Check(outcome is { Outcome: RestoreOutcomes.Restored, Messages: 2, MessengerPages: 3, Devices: 2, Held: 3 });
            // Also run the existing exhaustive per-store integrity checks over the ciphertext fetched from SMB.
            File.Copy(prepared, Path.Combine(made.Folder, name));
            await RoundTripAsync(root, made, new(name, service));
            Console.WriteLine("PASS SMB download restores into scratch with new keys, full history/identity integrity and scheduled sends held");

            using (var smb = new SmbBackupDestination(destination, token, 14459))
            {
                var local = Path.Combine(root, "sentinel");
                File.WriteAllBytes(local, [1, 2, 3]);
                var other = BackupFolder.FileName(DateTime.Now.AddDays(-30), "zzzz");
                var ordinary = "fixture-" + Guid.NewGuid().ToString("N") + ".txt";
                foreach (var file in new[] { other, ordinary }) { smb.Publish(local, file); madeNames.Add(file); }
                for (var i = 0; i < 6; i++)
                {
                    var old = BackupFolder.FileName(DateTime.Now.AddDays(-20 + i), service.Settings.Install!);
                    smb.Publish(local, old); madeNames.Add(old);
                }
                Check((await service.BackUpNowAsync()).Succeeded);
                madeNames.Add(service.Settings.LastName!);
                var names = smb.List().Select(f => f.Name).ToHashSet();
                Check(names.Contains(other) && names.Contains(ordinary) && names.Count(f => BackupFolder.IsOwnBackupName(f, service.Settings.Install!)) == BackupFolder.Keep);
            }
            Console.WriteLine("PASS SMB retention keeps five owned backups and preserves other installs and unrelated files");

            // Test: the share in use passes a new choice's check with its saved sign-in.
            Check(await restarted.TestDestinationAsync(token) == "ok", "the share in use failed its test");
            Check(await restarted.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "wrong-fixture-password", token) == "auth");
            Check(await restarted.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "wait");
            Check((restarted.SavedShare is not null) && await restarted.CheckNowAsync() == "ok", "failed choice damaged previous credentials");
            Console.WriteLine("PASS Failed share sign-in preserves the working destination and subsequent attempts are paced");
            var savedPath = Path.Combine(made.Paths.Backup, "destination.protected");
            var credentials = JsonSerializer.Deserialize<BackupDestination>(await made.Protector.UnprotectAsync(File.ReadAllBytes(savedPath)))!;
            await File.WriteAllBytesAsync(savedPath, await made.Protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(credentials with { Password = "wrong-fixture-password" })));
            var blocked = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }) { FileServer = new SmbFileServer(14459) };
            // Test with the refused saved sign-in says so and pauses backups as a refused backup would; the next Test
            // within 30 seconds waits.
            Check(await blocked.TestDestinationAsync(token) == "auth" && blocked.Status().Failure == "auth" && await blocked.TestDestinationAsync(token) == "wait", "a refused share's test");
            Check(await blocked.CheckNowAsync() == "unavailable" && !blocked.Settings.UnreadableIsLatest && blocked.Status().Failure == "auth" && blocked.Status().Next is null);
            var blockedAgain = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }) { FileServer = new SmbFileServer(14459) };
            Check(await blockedAgain.RunAsync() is { Started: false, Refusal: "auth" } && await blockedAgain.BackUpNowAsync() is { Succeeded: false, Failure: "auth" });
            var beforeCorrection = blockedAgain.Settings.LastSuccess;
            Check(await blockedAgain.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "chosen" &&
                blockedAgain.Settings.LastSuccess == beforeCorrection && blockedAgain.Settings.LastFailure is null && await blockedAgain.CheckNowAsync() == "ok");
            Console.WriteLine("PASS An authentication refusal pauses backups across restart; correcting the same share preserves history and resumes access");
            await SmbScheduleAsync(made, service, madeNames);
            await MultipleAccountSmbAsync(root, destination, madeNames, token);
            await InterruptedSmbAsync(destination, root, token);
            Console.WriteLine("SMB FIXTURE PASSED (real Samba, synthetic data only)");
            return 0;
        }
        catch (Exception failure) { Console.WriteLine("SMB FIXTURE FAILED type=" + failure.GetType().Name + " at=" + failure.StackTrace); return 1; }
        finally
        {
            try
            {
                using var smb = new SmbBackupDestination(destination, CancellationToken.None, 14459);
                foreach (var name in madeNames.Distinct()) try { smb.Delete(name); } catch (IOException) { }
            }
            catch (IOException) { }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            // A scratch root created by this test, with no junctions.
            if (!Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Any(p => (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0))
                Directory.Delete(root, true);
            await HarnessIsolation.RemoveAsync();
        }
    }

    private sealed class BackupClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static async Task SmbScheduleAsync(Made made, ServerBackupService service, List<string> names)
    {
        var now = DateTimeOffset.UtcNow.AddHours(25);
        var scheduled = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }, new BackupClock(now))
        { FileServer = new SmbFileServer(14459), FirstCheck = TimeSpan.Zero, Poll = TimeSpan.FromMilliseconds(20) };
        using (var stop = new CancellationTokenSource())
        {
            var loop = scheduled.RunScheduleAsync(stop.Token);
            await Until(() => scheduled.Settings.LastSuccess == now, "the scheduled backup succeeding");
            stop.Cancel(); await loop;
        }
        Check(scheduled.Settings.LastSuccess == now && scheduled.Settings.NextDue(now, true) == now.AddHours(24));
        names.Add(scheduled.Settings.LastName!);
        var failures = new List<string>();
        now = now.AddHours(25);
        var unavailable = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", failures.Add, new BackupClock(now))
        { FileServer = new SmbFileServer(1), FirstCheck = TimeSpan.Zero, Poll = TimeSpan.FromMilliseconds(20) };
        using (var stop = new CancellationTokenSource())
        {
            var loop = unavailable.RunScheduleAsync(stop.Token);
            await Until(() => unavailable.Settings.LastFailureAt == now, "the unavailable endpoint failing");
            // Fixed: a second failure that should not be recorded has no event to wait for, only time for it to happen.
            await Task.Delay(120);
            stop.Cancel(); await loop;
        }
        Check(unavailable.Settings.LastFailureAt == now && unavailable.Settings.LastSuccess == scheduled.Settings.LastSuccess &&
            unavailable.Settings.NextDue(now, true) == now.AddHours(1) && failures.Count(l => l.StartsWith("server backup failed", StringComparison.Ordinal)) == 1);
        Console.WriteLine("PASS SMB schedule writes when due, persists success, and an unavailable endpoint fails once then waits an hour");
    }

    private static async Task InterruptedSmbAsync(BackupDestination destination, string root, CancellationToken token)
    {
        using var proxy = new SmbDropProxy();
        using var smb = new SmbBackupDestination(destination, token, proxy.Port);
        var local = Path.Combine(root, "large-ciphertext");
        File.WriteAllBytes(local, RandomNumberGenerator.GetBytes(2 << 20));
        var name = BackupFolder.FileName(DateTime.Now, BackupFolder.NewInstallTag());
        proxy.DropAfterBytes = 100_000;
        Check(await Throws(() => Task.Run(() => smb.Publish(local, name))), "interrupted transfer reported success");
        using var inspect = new SmbBackupDestination(destination, token, 14459);
        var files = inspect.List();
        Check(!files.Any(f => f.Name == name), "interrupted upload published a finished file");
        foreach (var file in files.Where(f => f.Name.StartsWith(name + ".", StringComparison.Ordinal))) inspect.Delete(file.Name);
        Console.WriteLine("PASS A real SMB connection dropped mid-upload leaves no finished backup and reports failure");
    }
}

internal sealed class SmbDropProxy : IDisposable
{
    private readonly System.Net.Sockets.TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task pump;
    public int DropAfterBytes = int.MaxValue;
    public int Port => ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    public SmbDropProxy()
    {
        listener.Start();
        pump = Task.Run(async () =>
        {
            try
            {
                using var source = await listener.AcceptTcpClientAsync(stop.Token);
                using var target = new System.Net.Sockets.TcpClient();
                await target.ConnectAsync("127.0.0.1", 14459, stop.Token);
                var reverse = target.GetStream().CopyToAsync(source.GetStream(), stop.Token);
                var buffer = new byte[16384];
                while (await source.GetStream().ReadAsync(buffer, stop.Token) is > 0 and var count)
                {
                    if (Interlocked.Add(ref DropAfterBytes, -count) <= 0) break;
                    await target.GetStream().WriteAsync(buffer.AsMemory(0, count), stop.Token);
                }
                source.Close(); target.Close();
                try { await reverse; } catch (IOException) { }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or System.Net.Sockets.SocketException) { }
        });
    }
    public void Dispose() { stop.Cancel(); listener.Stop(); pump.GetAwaiter().GetResult(); stop.Dispose(); }
}
