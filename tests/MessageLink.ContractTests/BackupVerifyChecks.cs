using System.IO.Compression;
using System.Runtime.CompilerServices;
using MessageLink.App.Services.Backup;
using MessageLink.Server.Backup;
using MessageLink.Server.Network;

// Reading the server's latest backup back (BackupReadBack): which file is picked, what each way of being wrong is
// called, that a lock or a file kept online only is never called damage, and that nothing in the folder is changed. A
// real server backup of an empty synthetic server, copied into temporary folders; nothing here reads the real data
// root.
internal static class BackupVerifyChecks
{
    private const string Password = "correct horse battery";
    private const string Install = "ab12", OtherInstall = "cd34";
    private const string Named = "Messages backup 2026-09-22 1530 ab12.msgbackup";

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messagelink-backup-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var good = await ServerBackupAsync(root);
            ReadsBack(root, good);
            DamageIsUnreadable(root, good);
            ContentsMustMatchTheManifest(root, good);
            Picking(root, good);
            OnlineOnlyAndInUse(root, good);
            OldPassword(root, good);
            Schedule();
            Rounds();
            await GateAsync();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (Exception) { }
        }
    }

    // A backup as a server writes one, of a server with nothing in it.
    private static async Task<byte[]> ServerBackupAsync(string root)
    {
        var paths = ServerBackupChecks.NewServer(root, "server", out var protector);
        var folder = Folder(root, "server-backups");
        var service = new ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { });
        await service.SetPasswordAsync(Password);
        Check((await service.BackUpNowAsync()).Succeeded && service.Settings.LastName is not null);
        return File.ReadAllBytes(Path.Combine(folder, service.Settings.LastName!));
    }

    // The backup reads back whole, with the counts its manifest gives, and the check changes nothing in the folder: no
    // file's size or time moves and nothing is added.
    private static void ReadsBack(string root, byte[] good)
    {
        var folder = Folder(root, "written");
        File.WriteAllBytes(Path.Combine(folder, Named), good);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "the user's own file");
        var before = Listing(folder);
        ServerBackupManifest manifest;
        using (var file = new MemoryStream(good))
        using (var reader = BackupFile.Open(file, Password))
        using (var contents = ServerBackupContents.Open(reader)) manifest = contents.Manifest;
        Check(BackupReadBack.Run(folder, Install, Named, Password, CancellationToken.None)
            == new BackupCheckResult(BackupCheckOutcome.Ok, Named, manifest.MessengerPageCount, manifest.Count(ServerBackupArchive.Parts.Shared), good.Length));
        // Found as the newest when the name recorded for it is not given.
        Check(BackupReadBack.Run(folder, Install, null, Password, CancellationToken.None) is { Outcome: BackupCheckOutcome.Ok, Name: Named });
        Check(Listing(folder).SequenceEqual(before));
        Check(ServerPage.CheckWords(BackupCheckResult.Word(BackupCheckOutcome.Ok)) == "The latest backup reads back correctly.");
        Console.WriteLine("PASS A server backup reads back with its manifest's counts, and checking it changes nothing in the folder");
    }

    // Every way a backup can fail to decrypt (a flipped byte, a byte cut off or added, the wrong password) is
    // unreadable, and a header from a newer format is unsupported, not damage.
    private static void DamageIsUnreadable(string root, byte[] good)
    {
        byte[] Flip(int at) { var copy = good.ToArray(); copy[at] ^= 0x40; return copy; }
        Check(Checked(root, Flip(good.Length / 2)) is { Outcome: BackupCheckOutcome.Unreadable, Bytes: > 0 });
        Check(Checked(root, good[..^1]).Outcome == BackupCheckOutcome.Unreadable);
        Check(Checked(root, [.. good, 0x00]).Outcome == BackupCheckOutcome.Unreadable);
        Check(Checked(root, good, "not the password").Outcome == BackupCheckOutcome.Unreadable);
        Check(Checked(root, Flip(0)).Outcome == BackupCheckOutcome.Unreadable);       // not a backup at all
        var newer = good.ToArray(); newer[8] = 2;                                      // format version 2
        Check(Checked(root, newer).Outcome == BackupCheckOutcome.Unsupported);
        Check(Checked(root, good).Outcome == BackupCheckOutcome.Ok);
        Console.WriteLine("PASS A flipped, cut or lengthened backup and a wrong password are unreadable; a newer format is unsupported");
    }

    // A backup that decrypts must also hold exactly what its manifest says: a part missing, anything extra, or a part
    // that does not parse is unreadable although every record authenticates.
    private static void ContentsMustMatchTheManifest(string root, byte[] good)
    {
        var payload = Payload(good);
        Check(Checked(root, Sealed(Changed(payload, zip => zip.GetEntry(ServerBackupArchive.IdentityEntry)!.Delete()))).Outcome == BackupCheckOutcome.Unreadable);
        Check(Checked(root, Sealed(Changed(payload, zip => Add(zip, "extra.json", "{}")))).Outcome == BackupCheckOutcome.Unreadable);
        Check(Checked(root, Sealed(Changed(payload, zip => { zip.GetEntry(ServerBackupArchive.HistoryEntry)!.Delete(); Add(zip, ServerBackupArchive.HistoryEntry, "not json"); })))
            .Outcome == BackupCheckOutcome.Unreadable);
        // The unchanged payload, sealed the same way, reads back: the refusals above are the changes, not the sealing.
        Check(Checked(root, Sealed(Changed(payload, _ => { }))).Outcome == BackupCheckOutcome.Ok);
        Console.WriteLine("PASS A backup missing a part its manifest counts, holding anything more, or with a part that does not parse is unreadable");
        PageCountsAreBounded(root, payload);
    }

    // A manifest claiming more pages than the backup has entries, or a negative count, is refused as it is opened,
    // before anything is built from the count: a password-valid backup claiming int.MaxValue pages once ran the
    // server out of memory.
    private static void PageCountsAreBounded(string root, byte[] payload)
    {
        int entries;
        using (var zip = new ZipArchive(new MemoryStream(payload), ZipArchiveMode.Read)) entries = zip.Entries.Count;
        byte[] Claiming(string part, int pages) => Changed(payload, zip =>
        {
            var entry = zip.GetEntry(ServerBackupArchive.ManifestEntry)!;
            System.Text.Json.Nodes.JsonNode manifest;
            using (var stream = entry.Open()) manifest = System.Text.Json.Nodes.JsonNode.Parse(stream)!;
            manifest["pages"]![part] = pages;
            entry.Delete();
            Add(zip, ServerBackupArchive.ManifestEntry, manifest.ToJsonString());
        });
        bool Refused(byte[] changed)
        {
            using var stream = new MemoryStream(changed);
            try { using var contents = ServerBackupContents.Open(stream); return false; }
            catch (BackupFileException failure) { return failure.Failure == BackupFileFailure.Unreadable; }
        }
        Check(Refused(Claiming(ServerBackupArchive.Parts.State, int.MaxValue)));
        Check(Refused(Claiming(ServerBackupArchive.Parts.Shared, -1)));
        Check(Refused(Claiming(ServerBackupArchive.Parts.Photos, entries + 1)));
        Check(Refused(Claiming(ServerBackupArchive.AccountPart("a1"), entries + 1)));
        Check(Checked(root, Sealed(Claiming(ServerBackupArchive.Parts.State, int.MaxValue))).Outcome == BackupCheckOutcome.Unreadable);
        Check(!Refused(Changed(payload, _ => { })));
        Console.WriteLine("PASS A manifest claiming a negative page count or more pages than the backup holds is unreadable as it is opened");
    }

    // The newest of this server's own backups is picked: another install's newer one and a write still arriving are
    // passed over, and a recorded name that is gone falls back to the newest.
    private static void Picking(string root, byte[] good)
    {
        var folder = Folder(root, "picking");
        var older = "Messages backup 2026-09-20 0900 ab12.msgbackup";
        var ours = "Messages backup 2026-09-21 0900 ab12 (2).msgbackup";
        File.WriteAllBytes(Path.Combine(folder, older), good);
        File.WriteAllBytes(Path.Combine(folder, "Messages backup 2026-09-21 0900 ab12.msgbackup"), good);
        File.WriteAllBytes(Path.Combine(folder, ours), good);
        File.WriteAllBytes(Path.Combine(folder, "Messages backup 2026-09-23 0900 cd34.msgbackup"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(folder, "Messages backup 2026-09-23 0900 ab12.msgbackup." + Guid.NewGuid().ToString("N") + ".tmp"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(folder, "Messages backup 2026-09-24 0900 ab12.msgbackup.bak"), [1, 2, 3]);
        Directory.CreateDirectory(Path.Combine(folder, "Messages backup 2026-09-25 0900 ab12.msgbackup"));
        var before = Listing(folder);
        Check(BackupFolder.Newest(folder, Install) == Path.Combine(folder, ours));
        Check(BackupFolder.Newest(folder, OtherInstall) == Path.Combine(folder, "Messages backup 2026-09-23 0900 cd34.msgbackup"));
        Check(BackupFolder.Newest(folder, "zz99") is null);
        Check(BackupReadBack.Run(folder, Install, null, Password, CancellationToken.None) is { Outcome: BackupCheckOutcome.Ok, Name: var picked } && picked == ours);
        // The recorded name when it is still there, even when a newer one has arrived.
        Check(BackupReadBack.Run(folder, Install, older, Password, CancellationToken.None) is { Outcome: BackupCheckOutcome.Ok, Name: var recorded } && recorded == older);
        // Gone, or not one of this install's names at all: the newest instead. A path is never taken from the setting.
        foreach (var gone in new[] { "Messages backup 2026-09-22 0900 ab12.msgbackup", "Messages backup 2026-09-23 0900 cd34.msgbackup", @"..\" + ours, "notes.txt" })
            Check(BackupReadBack.Run(folder, Install, gone, Password, CancellationToken.None).Name == ours);
        Check(BackupReadBack.Run(Folder(root, "empty"), Install, null, Password, CancellationToken.None) == new BackupCheckResult(BackupCheckOutcome.Missing));
        Check(BackupReadBack.Run(Path.Combine(root, "no such folder"), Install, older, Password, CancellationToken.None).Outcome == BackupCheckOutcome.Missing);
        Check(Listing(folder).SequenceEqual(before));
        Console.WriteLine("PASS The check reads this server's newest backup, never another install's or a write in progress, and falls back when the recorded one is gone");
    }

    // A file a sync service keeps online only is reported as such without being opened, so it is never downloaded; a
    // file another program holds is in use, never damage. The page says each in plain words.
    private static void OnlineOnlyAndInUse(string root, byte[] good)
    {
        var folder = Folder(root, "online");
        var path = Path.Combine(folder, Named);
        File.WriteAllBytes(path, good);
        var before = Listing(folder);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            foreach (var placeholder in new[] { (FileAttributes)0x400000, (FileAttributes)0x40000, FileAttributes.Offline })
            {
                var asked = new List<string>();
                var result = BackupReadBack.Run(folder, Install, null, Password, CancellationToken.None, attributes: file => { asked.Add(file); return FileAttributes.Archive | placeholder; });
                Check(result == new BackupCheckResult(BackupCheckOutcome.OnlineOnly, Named) && asked.SequenceEqual([path]));
            }
            // Held open by another program, as a sync client uploading it would: in use, and checked again later.
            var held = BackupReadBack.Run(folder, Install, null, Password, CancellationToken.None);
            Check(held == new BackupCheckResult(BackupCheckOutcome.InUse, Named));
            Check(ServerPage.CheckWords(held.Result) == "The latest backup is in use by another program, so it wasn't checked. It's checked again shortly.");
        }
        Check(ServerPage.CheckWords(BackupCheckResult.Word(BackupCheckOutcome.OnlineOnly)) == "The latest backup is stored online only, so it wasn't checked.");
        // Without a reader given, the folder's own listing says it (Windows reports recall-on-open only there). Offline
        // is the one such flag a real file here can be given.
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Offline);
            Check(BackupReadBack.Listed(path) == File.GetAttributes(path) && BackupReadBack.Run(folder, Install, null, Password, CancellationToken.None) == new BackupCheckResult(BackupCheckOutcome.OnlineOnly, Named));
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.Offline);
        }
        // A backup renamed in case alone is still the one the server last wrote, as a query by name finds it on
        // Windows.
        if (OperatingSystem.IsWindows())
        {
            var renamed = Path.ChangeExtension(path, ".MSGBACKUP");
            File.Move(path, renamed);
            Check(BackupReadBack.Run(folder, Install, Named, Password, CancellationToken.None) is { Outcome: BackupCheckOutcome.Ok, Name: Named });
            File.Move(renamed, path);
        }
        Check(BackupReadBack.IsOnlineOnly((FileAttributes)0x40000) && BackupReadBack.IsOnlineOnly((FileAttributes)0x400000) && !BackupReadBack.IsOnlineOnly(FileAttributes.Archive | FileAttributes.ReadOnly));
        Check(BackupReadBack.Run(folder, Install, null, Password, CancellationToken.None).Outcome == BackupCheckOutcome.Ok);
        Check(Listing(folder).SequenceEqual(before));
        // Neither is worded as damage.
        foreach (var outcome in new[] { BackupCheckOutcome.InUse, BackupCheckOutcome.OnlineOnly })
            Check(ServerPage.CheckWords(BackupCheckResult.Word(outcome)) is var words && !words.Contains("couldn't be read", StringComparison.Ordinal) && !words.Contains("damage", StringComparison.Ordinal));
        Console.WriteLine("PASS A backup kept online only is never opened, and one another program holds is in use rather than damaged, each in its own words");
    }

    // A backup made before the password was last set is sealed under the one before it: said as that, with nothing
    // decrypted.
    private static void OldPassword(string root, byte[] good)
    {
        var folder = Folder(root, "password");
        var path = Path.Combine(folder, Named);
        File.WriteAllBytes(path, good);
        var written = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        // Even the wrong password: nothing is decrypted to find out.
        Check(BackupReadBack.Run(folder, Install, null, "the new password", CancellationToken.None, written.AddMinutes(1)) ==
            new BackupCheckResult(BackupCheckOutcome.OldPassword, Named, Bytes: good.Length));
        Check(BackupReadBack.Run(folder, Install, null, Password, CancellationToken.None, written.AddMinutes(-1)).Outcome == BackupCheckOutcome.Ok);
        Check(ServerPage.CheckWords(BackupCheckResult.Word(BackupCheckOutcome.OldPassword)) == "The latest backup uses the previous password.");
        Console.WriteLine("PASS A backup older than the password is said to use the previous one, undecrypted");
    }

    // Due a day after the first backup, then a week after each check; never when off or never backed up; a clock moved
    // back does not push it a year away. An unreadable backup brings the next backup forward to within the hour.
    // The schedule's rounds as RunScheduleAsync takes them (check when due, then back up when due, then wait for the
    // sooner of the two, at most the poll and at least a minute) over three weeks of daily backups that all succeed.
    // The first check falls due with the next backup, and must still run, on the day-old file, and then weekly; a check
    // that finds the folder busy is tried again a poll later, not every minute, until it can read it.
    private static void Rounds()
    {
        var start = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero);
        var settings = new BackupSettings(Enabled: true, Folder: @"C:\Backups", LastSuccess: start);
        var (checks, backups) = Simulate(settings, start, _ => "ok");
        Check(backups == 21 && checks.Select(check => check.At).SequenceEqual([start.AddDays(1), start.AddDays(8), start.AddDays(15)]));
        Check(checks.All(check => check.Result == "ok" && check.Age == TimeSpan.FromDays(1)));

        // Busy for two hours from the second check: retried every poll, never sooner, then read and weekly from then.
        var busyUntil = start.AddDays(8).AddHours(2);
        (checks, backups) = Simulate(settings, start, at => at >= start.AddDays(8) && at < busyUntil ? "busy" : "ok");
        var busy = checks.Where(check => check.Result == "busy").Select(check => check.At).ToList();
        Check(backups == 21 && busy.Count == 12 && busy[0] == start.AddDays(8));
        Check(busy.Zip(busy.Skip(1), (a, b) => b - a).All(gap => gap == BackupSettings.VerifyRetry));
        Check(checks.Where(check => check.Result == "ok").Select(check => check.At).SequenceEqual([start.AddDays(1), busyUntil, busyUntil.AddDays(7)]));

        // Held off by a busy folder, a check waits out the retry even when nothing else is due; a hold recorded in the
        // future (the clock moved back) does not keep it waiting.
        var due = settings with { LastVerifiedAt = start.AddDays(-7) };
        Check(due.VerifyIsDue(start, true, null) && !due.VerifyIsDue(start, true, start.AddMinutes(5)));
        Check(due.NextScheduled(start, true, start.AddMinutes(5)) == start.AddMinutes(5));
        Check(due.VerifyIsDue(start, true, start.AddDays(30)));
        // No password, no folder, or a last backup that failed on the password: no check is due or waited for.
        Check(!due.VerifyIsDue(start, false, null) && !(due with { Folder = null }).VerifyIsDue(start, true, null));
        var passwordFailed = due with { LastSuccess = start.AddDays(-1), LastFailure = "password", LastFailureAt = start.AddMinutes(-1) };
        Check(!passwordFailed.VerifyIsDue(start, true, null) && passwordFailed.NextScheduled(start, true, null) == passwordFailed.NextDue(start, true));
        Console.WriteLine("PASS Daily backups that all succeed still get their check a day later and weekly after, and a busy folder is retried a poll later");
    }

    private static (List<(DateTimeOffset At, string Result, TimeSpan Age)> Checks, int Backups) Simulate(BackupSettings settings,
        DateTimeOffset start, Func<DateTimeOffset, string> result)
    {
        var poll = TimeSpan.FromMinutes(10);
        var checks = new List<(DateTimeOffset At, string Result, TimeSpan Age)>();
        var backups = 0;
        DateTimeOffset? notBefore = null;
        for (var now = start; now < start.AddDays(22);)
        {
            if (settings.VerifyIsDue(now, true, notBefore))
            {
                var found = result(now);
                checks.Add((now, found, now - settings.LastSuccess!.Value));
                settings = settings.Verified(now, found);
                notBefore = found is "busy" ? now + BackupSettings.VerifyRetry : null;
            }
            if (settings.NextDue(now, true) is { } due && due <= now)
            {
                settings = settings with { LastSuccess = now, LastFailure = null, LastFailureAt = null };
                backups++;
            }
            var wait = settings.NextScheduled(now, true, notBefore) is { } next && next - now < poll ? next - now : poll;
            now += wait < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait;
        }
        return (checks, backups);
    }

    private static void Schedule()
    {
        var now = new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);
        var on = new BackupSettings(Enabled: true, Folder: @"C:\Backups");
        Check(on.NextVerifyDue(now) is null && (on with { Enabled = false, LastSuccess = now }).NextVerifyDue(now) is null);
        var done = on with { LastSuccess = now.AddHours(-2) };
        Check(done.NextVerifyDue(now) == now.AddHours(22));
        var verified = done.Verified(now.AddHours(-1), "ok");
        Check(verified.NextVerifyDue(now) == now.AddHours(-1).AddDays(7));
        // A backup in use is read again a poll later (the page says shortly); one kept online only waits for the next
        // week, as nothing will change it sooner.
        Check(done.Verified(now, "busy").NextVerifyDue(now) == now + BackupSettings.VerifyRetry && done.Verified(now, "online_only").NextVerifyDue(now) == now.AddDays(7));
        // A busy check recorded with the clock a day ahead is due now once the clock is put right, not a day away.
        Check(done.Verified(now.AddDays(1), "busy").NextVerifyDue(now) == DateTimeOffset.MinValue);
        // A latest backup found unreadable or in an older format stays so when a later look can't read it (in use,
        // online only): its replacement stays due within the hour. A newer backup in use is recorded as such.
        foreach (var found in new[] { "unreadable", "retired" })
            foreach (var notRead in new[] { "busy", "online_only" })
            {
                var damaged = done.Verified(now.AddMinutes(-10), found);
                Check(damaged.Verified(now, notRead) == damaged);
                Check((damaged with { LastSuccess = now.AddMinutes(-5) }).Verified(now, notRead).LastVerifyResult == notRead);
            }
        Check(done.Verified(now.AddMinutes(-10), "unreadable").Verified(now, "busy").NextDue(now, true) == now.AddMinutes(50));
        // A newer backup does not bring the weekly check forward.
        Check((verified with { LastSuccess = now }).NextVerifyDue(now) == now.AddHours(-1).AddDays(7));
        // The clock moved back: a check or backup recorded in the future is due now, not in a year.
        Check((done with { LastVerifiedAt = now.AddDays(300) }).NextVerifyDue(now) == DateTimeOffset.MinValue);
        Check((on with { LastSuccess = now.AddDays(300) }).NextVerifyDue(now) == DateTimeOffset.MinValue);
        Check((done with { LastVerifiedAt = now.AddDays(3) }).NextVerifyDue(now) == now.AddDays(10));
        // A latest backup in an older format: the one written after it is read back a day after it is written, not a
        // week after the check.
        Check(done.Verified(now.AddHours(-3), "retired").NextVerifyDue(now) == now.AddHours(22) && done.Verified(now.AddHours(-1), "retired").NextVerifyDue(now) == now.AddHours(-1).AddDays(7));

        // Unreadable: the next backup is due an hour after the check, not a day after the backup.
        Check(done.NextDue(now, true) == now.AddHours(22));
        var unreadable = done.Verified(now.AddMinutes(-10), "unreadable");
        Check(unreadable.NextDue(now, true) == now.AddMinutes(50));
        Check(done.Verified(now.AddMinutes(-10), "ok").NextDue(now, true) == now.AddHours(22));
        // Once a new backup has been written, the ordinary day applies again; a backup that failed after the check is
        // paced by its failure, not retried at once.
        Check((unreadable with { LastSuccess = now.AddMinutes(-5) }).NextDue(now, true) == now.AddMinutes(-5).AddDays(1));
        Check((unreadable with { LastFailure = "folder", LastFailureAt = now.AddMinutes(-2) }).NextDue(now, true) == now.AddMinutes(58));
        Check(unreadable.NextDue(now, hasPassword: false) is null);
        // The replacement is read back a day after it is written, not a week after the check that failed; an ordinary
        // newer backup still leaves the weekly check where it was (above).
        Check(unreadable.NextVerifyDue(now) == now.AddMinutes(-10).AddDays(7));
        Check((unreadable with { LastSuccess = now.AddMinutes(-5) }).NextVerifyDue(now) == now.AddMinutes(-5).AddDays(1));
        Check((unreadable with { LastSuccess = now.AddMinutes(-5) }).Verified(now.AddDays(1), "ok").NextVerifyDue(now) == now.AddDays(8));
        Console.WriteLine("PASS Checks run a day after a backup and weekly after, stay put when the clock moves back, and an unreadable backup is followed within the hour and read back a day later");
    }

    // A check never overlaps a backup or a restore: with the semaphore held it does not run (null), and it gives the
    // semaphore back when it has run.
    private static async Task GateAsync()
    {
        var running = new SemaphoreSlim(1, 1);
        var ran = false;
        await running.WaitAsync();
        var refused = await BackupReadBack.GatedAsync(running, () => { ran = true; return Task.FromResult<BackupCheckResult?>(new(BackupCheckOutcome.Ok)); });
        Check(refused is null && !ran && running.CurrentCount == 0);
        running.Release();
        var inside = -1;
        var result = await BackupReadBack.GatedAsync(running, () => { inside = running.CurrentCount; return Task.FromResult<BackupCheckResult?>(new(BackupCheckOutcome.Ok)); });
        Check(result?.Outcome == BackupCheckOutcome.Ok && inside == 0 && running.CurrentCount == 1);
        try { await BackupReadBack.GatedAsync(running, () => throw new OperationCanceledException()); Check(false); }
        catch (OperationCanceledException) { }
        Check(running.CurrentCount == 1);
        Console.WriteLine("PASS A check held off by a running backup or restore does not run, and always gives the gate back");
    }

    // A fresh folder holding just this file under this server's name, checked as the server would.
    private static BackupCheckResult Checked(string root, byte[] file, string password = Password)
    {
        var folder = Folder(root, "variant-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllBytes(Path.Combine(folder, Named), file);
        return BackupReadBack.Run(folder, Install, null, password, CancellationToken.None);
    }

    // The payload sealed inside a backup.
    private static byte[] Payload(byte[] sealedFile)
    {
        using var file = new MemoryStream(sealedFile);
        using var reader = BackupFile.Open(file, Password);
        using var payload = new MemoryStream();
        reader.CopyTo(payload);
        return payload.ToArray();
    }

    // That payload, changed by <paramref name="change"/>.
    private static byte[] Changed(byte[] payload, Action<ZipArchive> change)
    {
        using var copy = new MemoryStream();
        copy.Write(payload);
        using (var zip = new ZipArchive(copy, ZipArchiveMode.Update, leaveOpen: true)) change(zip);
        return copy.ToArray();
    }

    private static byte[] Sealed(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var writer = BackupFile.Create(output, Password)) { writer.Write(payload); writer.Complete(); }
        return output.ToArray();
    }

    private static void Add(ZipArchive zip, string name, string content)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
    }

    private static string Folder(string root, string name)
    {
        var folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    // Every entry in the folder with its size and last-write time, to show a check left them exactly as they were.
    private static string[] Listing(string folder) =>
        Directory.GetFileSystemEntries(folder).Order(StringComparer.Ordinal)
            .Select(path => $"{Path.GetFileName(path)}|{(File.Exists(path) ? new FileInfo(path).Length : -1)}|{File.GetLastWriteTimeUtc(path).Ticks}").ToArray();

    private static void Check(bool value, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Backup verify assertion failed at BackupVerifyChecks.cs:{line}");
    }
}
