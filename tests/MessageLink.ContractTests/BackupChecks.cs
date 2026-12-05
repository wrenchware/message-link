using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Storage;

// Backups: the encrypted file, the folder it lives in, what goes into it and what a restore does with it. Everything
// runs against synthetic stores in a temporary folder; nothing here reads the real data root.
internal static class BackupChecks
{
    private const string Password = "correct horse battery";
    private const string ProfileA = "google-direct:SYNTHETIC-A", ProfileB = "google-direct:SYNTHETIC-B";
    private const string Account = "0123456789abcdef0123456789abcdef";
    private const string SavedScope = "messenger:SYNTHETIC-SCOPE";

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messagelink-backup-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = await SourcePcAsync(root);
            var snapshot = await PcBackupFixture.CollectAsync(source.Stores, ProfileA, PcBackupFixture.CandidateIds(Chats()));
            var file = await FileRoundTripAsync(snapshot);
            KeyDerivations();
            await TamperingRefusedAsync(file);
            Retention(root);
            await RestoreAsync(root, snapshot);
            await OwnedDraftsAsync(root);
            RestoreWording();
            Schedule(root);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (Exception) { } }
    }

    // A backup written under a password reads back exactly, in its real chunk size and a small one, and its header is
    // nothing but the format, the key derivation and fresh randomness.
    private static async Task<byte[]> FileRoundTripAsync(LocalStateSnapshot snapshot)
    {
        var pages = Pages();
        using var output = new MemoryStream();
        BackupManifest written;
        using (var sealedPayload = BackupFile.Create(output, Password, chunkSize: 4096))
        {
            written = PcBackupFixture.WritePayload(sealedPayload, snapshot, pages, "0.1.999", new DateTimeOffset(2026, 9, 22, 15, 30, 0, TimeSpan.Zero));
            sealedPayload.Complete();
        }
        var bytes = output.ToArray();
        Check(written is { Messenger.Pages: 3, Messenger.Account: Account, LeftOut: null } && written.MessengerMessages == 1 && written.Local.Values.Sum() > 0);

        using (var input = new MemoryStream(bytes))
        using (var reader = BackupFile.Open(input, Password))
        using (var contents = BackupContents.Open(reader))
        {
            // A new backup says the format's current name; BackupVerifyChecks and ServerBackupChecks read the earlier
            // one.
            Check(written.Format == "messagelink.backup" && contents.Manifest.Format == "messagelink.backup");
            Check(contents.Manifest.Created == written.Created && contents.Manifest.App == "0.1.999" && contents.Manifest.Messenger!.Pages == 3);
            Check(contents.Manifest.Local.SequenceEqual(written.Local));
            var read = contents.ReadPages().Select(page => page.GetRawText()).ToArray();
            Check(read.SequenceEqual(pages.Select(page => page.Raw.GetRawText())));
            Check(JsonSerializer.Serialize(contents.ReadLocal(), BackupArchive.Json) == JsonSerializer.Serialize(snapshot, BackupArchive.Json));
            Check(contents.EntryNames.Order(StringComparer.Ordinal).SequenceEqual(
                new[] { "local.json", "manifest.json", "messenger/page-000000.json", "messenger/page-000001.json", "messenger/page-000002.json" }));
        }

        // One whose Messenger history couldn't be read holds the rest, and says why the history is not in it.
        using (var withoutHistory = new MemoryStream())
        {
            using (var sealedPayload = BackupFile.Create(withoutHistory, Password, chunkSize: 4096))
            {
                PcBackupFixture.WritePayload(sealedPayload, snapshot, null, "0.1.999", DateTimeOffset.UtcNow, leftOut: "failed");
                sealedPayload.Complete();
            }
            withoutHistory.Position = 0;
            using var reader = BackupFile.Open(withoutHistory, Password);
            using var contents = BackupContents.Open(reader);
            Check(contents.Manifest is { Messenger: null, LeftOut: "failed" } && !contents.ReadPages().Any() && contents.ReadLocal().State.Length == snapshot.State.Length &&
                contents.EntryNames.Order(StringComparer.Ordinal).SequenceEqual(["local.json", "manifest.json"]));
        }

        // The header: magic, version 1, Argon2id with its memory, passes and lanes (the harness's least), a 16-byte
        // salt, the chunk size and a nonce prefix. Two backups of different content have headers that differ only in
        // their random parts.
        var header = bytes[..BackupFile.HeaderSize];
        Check(BackupFile.HeaderSize == 51 && header[..8].SequenceEqual(new byte[] { 0x4D, 0x53, 0x47, 0x42, 0x4B, 0x55, 0x50, 0x1A }));
        Check(BitConverter.ToUInt16(header, 8) == 1 && header[10] == Argon2idKdf.Code && BitConverter.ToInt32(header, 11) == BackupFile.Kdf.MemoryKiB
            && BitConverter.ToInt32(header, 15) == BackupFile.Kdf.Passes && BitConverter.ToInt32(header, 19) == BackupFile.Kdf.Lanes && BitConverter.ToInt32(header, 39) == 4096);
        using var other = new MemoryStream();
        using (var sealedOther = BackupFile.Create(other, "another password", chunkSize: 4096)) { sealedOther.Write(new byte[10]); sealedOther.Complete(); }
        var otherHeader = other.ToArray()[..BackupFile.HeaderSize];
        Check(otherHeader[..23].SequenceEqual(header[..23]) && otherHeader[39..43].SequenceEqual(header[39..43]));
        Check(!otherHeader[23..39].SequenceEqual(header[23..39]) && !otherHeader[43..].SequenceEqual(header[43..]));
        // Nothing readable anywhere in the file: not the account, the profile, a draft, a name or the format's own
        // words.
        foreach (var secret in new[] { Account, "SYNTHETIC", "DRAFT-ONE", "Sam Synthetic", "MESSENGER-BODY", "messagelink", EarlierNames.Code.ToLowerInvariant(), "manifest", "local.json" })
            Check(!Contains(bytes, Encoding.UTF8.GetBytes(secret)) && !Contains(bytes, Encoding.Unicode.GetBytes(secret)));

        // The real chunk size, across several chunks.
        var large = RandomNumberGenerator.GetBytes(BackupFile.ChunkSize * 2 + 12345);
        using var real = new MemoryStream();
        using (var sealedReal = BackupFile.Create(real, Password)) { sealedReal.Write(large); sealedReal.Complete(); }
        Check(real.Length == BackupFile.HeaderSize + large.Length + 3 * 16);
        using (var readReal = BackupFile.Open(new MemoryStream(real.ToArray()), Password))
        {
            var back = new byte[large.Length];
            readReal.ReadExactly(back);
            Check(back.SequenceEqual(large) && readReal.Read(new byte[1]) == 0);
        }
        Check(Refused(real.ToArray(), archive: false) is null);
        var swappedReal = real.ToArray();
        SwapRecords(swappedReal, BackupFile.ChunkSize, 0, 1);
        Check(Refused(swappedReal, archive: false) == BackupFileFailure.Unreadable);
        Console.WriteLine("PASS A backup reads back exactly under its password, and its header names no account and counts nothing");
        return bytes;
    }

    // New backups are made with Argon2id at RFC 9106's 64 MiB and three passes, derived here once at that real cost; a
    // backup made with PBKDF2-SHA256 at 600,000 iterations still opens under its password. A header that asks for
    // less than either floor is refused as damaged, never derived: a backup made weaker than this build makes is not
    // one it made.
    private static void KeyDerivations()
    {
        var payload = RandomNumberGenerator.GetBytes(10_000);
        byte[] Made(BackupKdf kdf)
        {
            using var output = new MemoryStream();
            using (var writer = BackupFile.Create(output, Password, chunkSize: 4096, kdf: kdf)) { writer.Write(payload); writer.Complete(); }
            return output.ToArray();
        }
        bool ReadsBack(byte[] file)
        {
            using var reader = BackupFile.Open(new MemoryStream(file), Password);
            var back = new byte[payload.Length];
            reader.ReadExactly(back);
            return back.SequenceEqual(payload);
        }

        var real = Made(Argon2idKdf.Recommended);
        Check(real[10] == Argon2idKdf.Code && BitConverter.ToInt32(real, 11) == 64 << 10 && BitConverter.ToInt32(real, 15) == 3 && BitConverter.ToInt32(real, 19) == 4
            && ReadsBack(real) && Refused(real, "not the password", archive: false) == BackupFileFailure.Unreadable);
        Check(BackupFile.Kdf == Argon2idKdf.Recommended with { MemoryKiB = 8, Passes = 1, Lanes = 1 });

        var earlier = Made(new Pbkdf2Kdf(Pbkdf2Kdf.Floor));
        Check(earlier.Length == real.Length - 8 && earlier[10] == Pbkdf2Kdf.Code && BitConverter.ToInt32(earlier, 11) == 600_000 && ReadsBack(earlier)
            && Refused(earlier, "not the password", archive: false) == BackupFileFailure.Unreadable);
        Check(Refused(Made(new Pbkdf2Kdf(Pbkdf2Kdf.Floor - 1)), archive: false) == BackupFileFailure.Unreadable);

        // Argon2id under the floor a build reads: memory, passes, lanes out of bounds.
        static byte[] Costs(int memory, int passes, int lanes)
        {
            var span = new byte[12];
            new Argon2idKdf(memory, passes, lanes).WriteParameters(span);
            return span;
        }
        var floor = Argon2idKdf.Recommended;
        Check(Argon2idKdf.Read(Costs(64 << 10, 3, 4), floor) == floor && Argon2idKdf.Read(Costs(128 << 10, 4, 1), floor) is not null);
        Check(Argon2idKdf.Read(Costs((64 << 10) - 1, 3, 4), floor) is null && Argon2idKdf.Read(Costs(64 << 10, 2, 4), floor) is null
            && Argon2idKdf.Read(Costs(64 << 10, 3, 0), floor) is null && Argon2idKdf.Read(Costs(64 << 10, 3, 17), floor) is null
            && Argon2idKdf.Read(Costs((256 << 10) + 1, 3, 4), floor) is null && Argon2idKdf.Read(Costs(64 << 10, 13, 4), floor) is null && Argon2idKdf.Read(Costs(256 << 10, 12, 16), floor) is not null);
        Console.WriteLine("PASS New backups derive their key with Argon2id at 64 MiB and three passes, a PBKDF2 backup still opens, and a cost under either floor is refused");
    }

    // Every way a file can be wrong gives the same answer as a wrong password, except not being a backup at all and
    // coming from a newer format, which are said as themselves.
    private static Task TamperingRefusedAsync(byte[] good)
    {
        const int chunk = 4096, record = chunk + 16;
        Check((good.Length - BackupFile.HeaderSize) / record >= 3);
        Check(Refused(good, "not the password") == BackupFileFailure.Unreadable);
        Check(Refused(good) is null);

        byte[] Flip(int at) { var copy = good.ToArray(); copy[at] ^= 0x01; return copy; }
        Check(Refused(Flip(0)) == BackupFileFailure.NotABackup);
        Check(Refused(Flip(8)) == BackupFileFailure.Unsupported);
        Check(Refused(Flip(10)) == BackupFileFailure.Unsupported);                                 // a key derivation this build doesn't know
        Check(Refused(Flip(11)) == BackupFileFailure.Unreadable);                                  // Argon2id's memory
        Check(Refused(Flip(30)) == BackupFileFailure.Unreadable);                                  // salt
        Check(Refused(Flip(46)) == BackupFileFailure.Unreadable);                                  // nonce prefix
        Check(Refused(Flip(BackupFile.HeaderSize + record + 100)) == BackupFileFailure.Unreadable); // a middle chunk
        Check(Refused(Flip(BackupFile.HeaderSize + record - 1)) == BackupFileFailure.Unreadable);  // a tag
        Check(Refused(Flip(good.Length - 1)) == BackupFileFailure.Unreadable);                     // the last record

        var lastStart = BackupFile.HeaderSize + (good.Length - BackupFile.HeaderSize) / record * record;
        Check(Refused(good[..lastStart]) == BackupFileFailure.Unreadable);                          // cut at a record boundary
        Check(Refused(good[..(good.Length - 5)]) == BackupFileFailure.Unreadable);                 // cut inside the last record
        Check(Refused(good[..(BackupFile.HeaderSize + record + 7)]) == BackupFileFailure.Unreadable);
        Check(Refused(good[..BackupFile.HeaderSize]) == BackupFileFailure.Unreadable);
        Check(Refused(good[..20]) == BackupFileFailure.NotABackup);
        Check(Refused([.. good, .. new byte[16]]) == BackupFileFailure.Unreadable);                 // something added
        Check(Refused([.. good, .. good.AsSpan(BackupFile.HeaderSize, record).ToArray()]) == BackupFileFailure.Unreadable);

        var reordered = good.ToArray();
        SwapRecords(reordered, chunk, 1, 2);
        Check(Refused(reordered) == BackupFileFailure.Unreadable);
        Console.WriteLine("PASS A wrong password, a flipped byte, a cut or lengthened file and reordered chunks are all refused");
        return Task.CompletedTask;
    }

    // The folder is the user's, and several PCs may share it through a sync service: only this install's own names are
    // ever pruned, only past the newest five and never what it is told to spare.
    private static void Retention(string root)
    {
        var folder = Path.Combine(root, "retention");
        Directory.CreateDirectory(folder);
        const string install = "ab12";
        var ours = new[]
        {
            "Messages backup 2026-09-15 0900 ab12.msgbackup", "Messages backup 2026-09-16 0900 ab12.msgbackup", "Messages backup 2026-09-17 0900 ab12.msgbackup",
            "Messages backup 2026-09-18 0900 ab12.msgbackup", "Messages backup 2026-09-19 0900 ab12.msgbackup", "Messages backup 2026-09-20 0900 ab12.msgbackup",
            "Messages backup 2026-09-20 0900 ab12 (2).msgbackup", "Messages backup 2026-09-21 2359 ab12.msgbackup",
        };
        // Another PC's, all older than this PC's, as they would be after it had been off for a week.
        var theirs = Enumerable.Range(1, 7).Select(day => $"Messages backup 2026-09-{day:D2} 0900 zz99.msgbackup").ToArray();
        var others = new[]
        {
            "Messages backup notes.txt", "Messages backup 2026-09-01 0900 ab12.msgbackup.bak", "other.msgbackup", "messages backup 2026-01-01 0000 ab12.msgbackup",
            "Messages backup 2026-09-01 0900 ab12 (1).msgbackup", "Messages backup 2026-09-01 900 ab12.msgbackup", "Copy of Messages backup 2026-09-01 0900 ab12.msgbackup",
            "Messages backup 2026-09-01 0900.msgbackup", "Messages backup 2026-09-01 0900 AB12.msgbackup", "Messages backup 2026-09-01 0900 ab123.msgbackup",
        };
        foreach (var name in ours.Concat(theirs).Concat(others)) File.WriteAllText(Path.Combine(folder, name), "x");
        Directory.CreateDirectory(Path.Combine(folder, "Messages backup 2020-01-01 0000 ab12.msgbackup"));
        var young = "Messages backup 2026-09-22 1000 ab12.msgbackup." + new string('a', 32) + ".tmp";
        var old = "Messages backup 2026-09-22 0900 ab12.msgbackup." + new string('b', 32) + ".tmp";
        var theirsWriting = "Messages backup 2026-09-22 0900 zz99.msgbackup." + new string('c', 32) + ".tmp";
        foreach (var name in new[] { young, old, theirsWriting }) File.WriteAllText(Path.Combine(folder, name), "x");
        File.SetLastWriteTimeUtc(Path.Combine(folder, old), DateTime.UtcNow.AddHours(-3));
        File.SetLastWriteTimeUtc(Path.Combine(folder, theirsWriting), DateTime.UtcNow.AddHours(-3));

        var pruned = BackupFolder.Prune(folder, install);
        Check(pruned.Removed.Order(StringComparer.Ordinal).SequenceEqual(new[] { ours[0], ours[1], ours[2] }) && pruned.Spared == 0);
        foreach (var name in ours.Skip(3).Concat(theirs).Concat(others).Append(young).Append(old).Append(theirsWriting)) Check(File.Exists(Path.Combine(folder, name)));
        Check(Directory.Exists(Path.Combine(folder, "Messages backup 2020-01-01 0000 ab12.msgbackup")));
        Check(BackupFolder.SweepTemporary(folder, install, TimeSpan.FromHours(1), DateTime.UtcNow) == 1);
        Check(!File.Exists(Path.Combine(folder, old)) && File.Exists(Path.Combine(folder, young)) && File.Exists(Path.Combine(folder, theirsWriting)));
        Check(BackupFolder.Prune(folder, install).Removed.Count == 0 && Directory.GetFiles(folder).Length == 5 + theirs.Length + others.Length + 2);
        // The other PC prunes its own, and only its own.
        Check(BackupFolder.Prune(folder, "zz99").Removed.SequenceEqual(new[] { theirs[1], theirs[0] }) && ours.Skip(3).All(name => File.Exists(Path.Combine(folder, name))));
        // A share's listing is pruned by the same rule, and a backup that can't be removed is passed over: the older
        // ones still go, so one file held for good never stops the folder being kept to the newest few.
        var listing = Enumerable.Range(1, 9).Select(day => $"Message Link backup 2026-10-{day:D2} 0900 {install}.msgbackup").ToArray();
        var deleted = new List<string>();
        var share = BackupFolder.Prune(listing, install, name => { if (name == listing[3]) throw new IOException(); deleted.Add(name); }, spare: [listing[1]]);
        Check(share.Failed == 1 && share.Spared == 1 && deleted.SequenceEqual(new[] { listing[2], listing[0] }) && share.Removed.SequenceEqual(deleted));

        // The next name carries the tag, takes a number when its minute is taken (here by a backup under the older
        // "Messages backup" name), and is one Prune would recognise.
        var minute = new DateTime(2026, 9, 21, 23, 59, 0);
        var next = BackupFolder.NextPath(folder, minute, install);
        Check(Path.GetFileName(next) == "Message Link backup 2026-09-21 2359 ab12 (2).msgbackup" && BackupFolder.IsBackupName(Path.GetFileName(next)));
        Check(BackupFolder.IsBackupName(BackupFolder.FileName(minute, install)) && !others.Any(BackupFolder.IsBackupName));
        var tag = BackupFolder.NewInstallTag();
        Check(BackupFolder.IsInstallTag(tag) && !BackupFolder.IsInstallTag("AB12") && !BackupFolder.IsInstallTag("ab1") && !BackupFolder.IsInstallTag(null));

        // A backup's Messenger history left out is remembered while some was missed, never for an account that was not
        // signed in; and the backups that hold each account's history (ServerBackupArchive) are kept across a restart.
        var settings = new BackupSettings(Enabled: true, Folder: folder, Install: install);
        Check(settings.Succeeded(DateTimeOffset.UtcNow, 1, "x", "failed") is { MessengerLeftOut: "failed" } && settings.Succeeded(DateTimeOffset.UtcNow, 1, "x", "not_connected") is { MessengerLeftOut: "not_connected" });
        Check(settings.Succeeded(DateTimeOffset.UtcNow, 1, "x", "not_signed_in") is { MessengerLeftOut: null } && settings.Succeeded(DateTimeOffset.UtcNow, 1, "x", null) is { MessengerLeftOut: null });
        settings = settings with { MessengerKept = new() { [Account] = ours[^1], ["fedcba9876543210fedcba9876543210"] = ours[^2] } };
        var saved = Path.Combine(root, "settings", "kept.json");
        settings.Save(saved);
        Check(BackupSettings.Load(saved) is { Install: install, MessengerKept: { Count: 2 } kept } && kept.OrderBy(pair => pair.Key).SequenceEqual(settings.MessengerKept.OrderBy(pair => pair.Key)));
        Console.WriteLine("PASS Backups keep the newest five of this install's own files, never touch anything else in the folder, and remember what Messenger history they left out");
    }

    // A restore adds what this PC lacks: under the same profile by the backup's own keys, under another by the ids the
    // backup could name, and never over a value already here.
    private static async Task RestoreAsync(string root, LocalStateSnapshot snapshot)
    {
        var chat = "messenger:1";
        var identity = AvatarOverrideIdentity.ForChat(Chats()[0]);

        var drafts = snapshot.State.Count(entry => entry.Key.StartsWith("draft:", StringComparison.Ordinal));
        var everything = snapshot.State.Length + snapshot.ChatPreferences.Length + snapshot.ContactNames.Length + snapshot.AppPreferences!.Count;
        Check(drafts == 2 && snapshot.ContactNames.Length == 1);

        // Same profile on a new PC: everything comes back, even a row the backup could not name.
        var fresh = NewPc(root, "fresh");
        var freshState = new PrivateState(fresh.State, new Tokens(null));
        var restored = await LocalStateBackup.RestoreAsync(fresh.Stores, snapshot, ProfileA);
        Check(restored is { SameProfile: true, Rekeyed: 0, Refused: 0, Skipped: 0, Held: 0 } && restored.Added == everything);
        Check((await freshState.ReadAsync<Draft>(ProfileA, "draft", "messenger:gone"))!.Text == "DRAFT-GONE");
        // A backup whose tag uses the older label ("messages-backup") is another profile's; the current label is what a
        // backup writes, and another profile's tag under it is not this one's either.
        Check(snapshot.Profile == LocalStateBackup.ProfileTag(ProfileA));
        var earlierTag = NotificationIdentity.Hash("messages-backup\n" + ProfileA);
        var earlierPc = NewPc(root, "earlier");
        var earlierState = new PrivateState(earlierPc.State, new Tokens(null));
        var earlier = await LocalStateBackup.RestoreAsync(earlierPc.Stores, snapshot with { Profile = earlierTag }, ProfileA);
        // As another profile's: the named draft is placed again, and the one the backup could not name is refused and
        // counted.
        Check(earlier is { SameProfile: false } && earlier.Refused > 0);
        Check((await earlierState.ReadAsync<Draft>(ProfileA, "draft", chat))!.Text == "DRAFT-ONE");
        Check(await earlierState.ReadAsync<Draft>(ProfileA, "draft", "messenger:gone") is null);
        var elsewhere = await LocalStateBackup.RestoreAsync(NewPc(root, "elsewhere").Stores, snapshot with { Profile = LocalStateBackup.ProfileTag(ProfileB) }, ProfileA);
        Check(elsewhere is { SameProfile: false });

        // Same profile on the PC in use, which keeps a draft of its own: drafts are deleted outright when sent or
        // cleared, so a missing one may be one the user took away since, and none of the backup's come back.
        var same = NewPc(root, "same");
        var sameState = new PrivateState(same.State, new Tokens(null));
        await sameState.WriteAsync(ProfileA, "draft", chat, new Draft("LOCAL-DRAFT", null, null));
        var first = await LocalStateBackup.RestoreAsync(same.Stores, snapshot, ProfileA);
        Check(first is { SameProfile: true, Rekeyed: 0, Refused: 0, Skipped: 0 } && first.Held == drafts && first.Added == everything - drafts);
        Check((await sameState.ReadAsync<Draft>(ProfileA, "draft", chat))!.Text == "LOCAL-DRAFT");
        Check(await sameState.ReadAsync<Draft>(ProfileA, "draft", "messenger:gone") is null);
        // A second restore adds nothing; the names and Saved Messages it added are now this PC's own, so they are held
        // too.
        var again = await LocalStateBackup.RestoreAsync(same.Stores, snapshot, ProfileA);
        var savedRows = snapshot.State.Count(entry => entry.Key.StartsWith("saved:", StringComparison.Ordinal));
        Check(again.Added == 0 && again.Held == drafts + savedRows + snapshot.ContactNames.Length && again.Skipped + again.Held == first.Added + first.Held);

        // Another profile, with a pin, a name and a preference of its own.
        var other = NewPc(root, "other");
        var otherState = new PrivateState(other.State, new Tokens(null));
        await new LocalChatPreferenceStore(other.Stores.ChatPreferences).SetAsync(ProfileB, chat, ChatSetting.Pinned, false);
        await new LocalContactNameStore(other.Stores.ContactNames, new XorProtector()).SetAsync(ProfileB, identity, "Local Name");
        File.WriteAllText(other.AppPreferences, """{"KeepRunningInTray":false,"ShowServiceBadges":null,"BubbleColours":{"Messenger":"red"}}""");
        var moved = await LocalStateBackup.RestoreAsync(other.Stores, snapshot, ProfileB);
        Check(moved is { SameProfile: false } && moved.Rekeyed > 0);
        Check((await otherState.ReadAsync<Draft>(ProfileB, "draft", chat))!.Text == "DRAFT-ONE");
        Check(await otherState.ReadAsync<Draft>(ProfileB, "draft", "messenger:gone") is null);
        Check((await otherState.ReadAsync<string[]>(ProfileB, "preferences", "pinned-order"))!.SequenceEqual([chat]));
        Check((await otherState.ReadAsync<JsonObject>(ProfileB, "labels", "book"))!["Labels"]![0]!["Name"]!.GetValue<string>() == "Work");
        Check((await otherState.ReadAsync<JsonObject>(ProfileB, "avatar-v2", identity)) is not null);
        var preferences = new LocalChatPreferenceStore(other.Stores.ChatPreferences);
        Check(await preferences.GetAsync(ProfileB, chat) is { Pinned: false });                   // kept, not replaced
        Check(await preferences.GetAsync(ProfileB, "messenger:2") is { Muted: true });
        Check(await new LocalContactNameStore(other.Stores.ContactNames, new XorProtector()).GetAsync(ProfileB, identity) == "Local Name");
        // Saved Messages are keyed by their account, so they land under the same key whatever the profile.
        Check((await other.State.KeysAsync("saved:")).SequenceEqual(snapshot.State.Where(entry => entry.Key.StartsWith("saved:", StringComparison.Ordinal)).Select(entry => entry.Key)));
        var app = JsonNode.Parse(File.ReadAllText(other.AppPreferences))!.AsObject();
        Check(app["KeepRunningInTray"]!.GetValue<bool>() == false && app["ShowServiceBadges"]!.GetValue<bool>() == false && app["LoadLinkPreviews"]!.GetValue<bool>() == false);
        Check(!app.ContainsKey("RecordDiagnostics"));
        // Bubble colours are filled a service at a time: this PC's own choice for Messenger stays, and the backup's SMS
        // colour, which this PC never chose, comes back beside it with the linked-conversation switch.
        Check(app["BubbleColours"]!.AsObject().Count == 2 && app["BubbleColours"]!["Messenger"]!.GetValue<string>() == "red" &&
            app["BubbleColours"]!["GoogleSms"]!.GetValue<string>() == "#123456" && app["MergedServiceColours"]!.GetValue<bool>() == false);
        // The unnamed draft is the one row with nowhere right to go; the pin and one preference were here already, and
        // the backup's name waits because this PC keeps names of its own.
        Check(moved.Refused == 1 && moved.Skipped == 2 && moved.Held == 1);
        var twice = await LocalStateBackup.RestoreAsync(other.Stores, snapshot, ProfileB);
        Check(twice.Added == 0 && twice.Held == drafts + savedRows + 1 && twice.Refused == 0);

        // Labels are one row. A book with no labels in it, as making and deleting one leaves, gives way to the backup's;
        // one with labels of its own holds the backup's back and says so, as drafts do.
        var noLabels = snapshot with { AppPreferences = null };
        var emptied = NewPc(root, "labels-empty");
        var emptiedState = new PrivateState(emptied.State, new Tokens(null));
        await emptiedState.WriteAsync(ProfileB, "labels", "book", JsonNode.Parse("""{"Labels":[],"Assignments":{}}"""));
        var intoEmpty = await LocalStateBackup.RestoreAsync(emptied.Stores, noLabels, ProfileB);
        Check(intoEmpty is { Held: 0, Refused: 1 } && (await emptiedState.ReadAsync<JsonObject>(ProfileB, "labels", "book"))!["Labels"]![0]!["Name"]!.GetValue<string>() == "Work");
        var own = NewPc(root, "labels-own");
        var ownState = new PrivateState(own.State, new Tokens(null));
        await ownState.WriteAsync(ProfileB, "labels", "book", JsonNode.Parse("""{"Labels":[{"Id":"mine","Name":"Mine","Color":"red"}],"Assignments":{}}"""));
        var intoOwn = await LocalStateBackup.RestoreAsync(own.Stores, noLabels, ProfileB);
        Check(intoOwn is { Held: 1, Refused: 1 } && intoOwn.Added == intoEmpty.Added - 1 &&
            (await ownState.ReadAsync<JsonObject>(ProfileB, "labels", "book"))!["Labels"]!.AsArray().Single()!["Name"]!.GetValue<string>() == "Mine");
        // Merges and labels are restored independently. When this PC keeps its own merges, the backup's labels on a
        // merged row it does not have go to the conversations that row held, rather than where nothing shows them.
        var theirMerges = noLabels with
        {
            State = [.. snapshot.State.Select(entry => entry.Id switch
            {
                "groups" => entry with { Value = """[{"Id":"merged:theirs","Title":"Theirs","Members":[{"Id":"messenger:1"},{"Id":"messenger:2"}]}]"""u8.ToArray() },
                "book" => entry with { Value = """{"Labels":[{"Id":"l1","Name":"Work","Color":"blue"}],"Assignments":{"merged:theirs":["l1"],"messenger:2":["l1"]}}"""u8.ToArray() },
                _ => entry,
            })],
        };
        var merging = NewPc(root, "labels-merged");
        var mergingState = new PrivateState(merging.State, new Tokens(null));
        await mergingState.WriteAsync(ProfileB, "merges", "groups", JsonNode.Parse("""[{"Id":"merged:here","Title":"Here","Members":[]}]"""));
        await LocalStateBackup.RestoreAsync(merging.Stores, theirMerges, ProfileB);
        var rehomed = (await mergingState.ReadAsync<LabelBook>(ProfileB, "labels", "book"))!;
        Check(!rehomed.ChatIds.Contains("merged:theirs") && rehomed.On("messenger:1").SequenceEqual(["l1"]) &&
            rehomed.On("messenger:2").SequenceEqual(["l1"]) && rehomed.Labels.Single().Name == "Work");
        Check((await mergingState.ReadAsync<JsonArray>(ProfileB, "merges", "groups"))!.Single()!["Id"]!.GetValue<string>() == "merged:here");

        // No profile at all: nowhere to keep profile rows, but Saved Messages still have their account's key.
        var none = NewPc(root, "none");
        var unsigned = await LocalStateBackup.RestoreAsync(none.Stores, snapshot with { AppPreferences = null }, null);
        Check(unsigned.Added == snapshot.State.Count(entry => entry.Key.StartsWith("saved:", StringComparison.Ordinal)));
        Check((await none.State.KeysAsync("")).All(key => key.StartsWith("saved:", StringComparison.Ordinal)));

        // A backup is trusted no further than its keys and names look right: an excluded category, a malformed key or a
        // file name that climbs out of its folder is refused and writes nothing.
        var crafted = new LocalStateSnapshot(LocalStateBackup.ProfileTag(ProfileA),
            [new("refused:" + new string('A', 64), "unsettled", [1]), new("cache:" + new string('B', 64), "chats", [1]),
             new("draft:..\\" + new string('C', 61), null, [1]), new("draft", null, [1]), new("draft:" + new string('d', 64), null, [1])],
            [new("..\\..\\" + new string('E', 64) + ".Pinned.json", null, """{"Version":1,"Value":true}"""u8.ToArray()),
             new(new string('F', 64) + ".Spam.json", null, """{"Version":1,"Value":true}"""u8.ToArray()),
             new(new string('A', 64) + ".Pinned.json", null, """{"Version":2,"Value":"yes"}"""u8.ToArray())],
            [new("..\\evil.name", null, "Evil"), new(new string('A', 64) + ".name", null, "  padded  ")], null, 0);
        var hostile = NewPc(root, "hostile");
        var refused = await LocalStateBackup.RestoreAsync(hostile.Stores, crafted, ProfileA);
        Check(refused is { Added: 0, Skipped: 0, Refused: 10 });
        Check((await hostile.State.KeysAsync("")).Count == 0 && !Directory.Exists(hostile.Stores.ChatPreferences) && !Directory.Exists(hostile.Stores.ContactNames));
        Check(!Directory.EnumerateFiles(root, "*evil*", SearchOption.AllDirectories).Any());

        var (merged, added, skipped) = LocalStateBackup.MergeMissing(JsonNode.Parse("""{"A":true,"B":null,"M":{"a":"here"},"N":{"a":"here"}}""")!.AsObject(),
            JsonNode.Parse("""{"A":false,"B":true,"C":3,"D":{"nested":1},"E":null,"F":{"x":"y"},"G":{},"M":{"a":"backup","b":"backup"},"N":{"a":"backup"}}""")!.AsObject());
        Check(added == 4 && skipped == 2 && merged["A"]!.GetValue<bool>() && merged["B"]!.GetValue<bool>() && merged["C"]!.GetValue<int>() == 3 &&
            !merged.ContainsKey("D") && !merged.ContainsKey("G") && merged["F"]!["x"]!.GetValue<string>() == "y" &&
            merged["M"]!["a"]!.GetValue<string>() == "here" && merged["M"]!["b"]!.GetValue<string>() == "backup" && merged["N"]!.AsObject().Count == 1);
        Console.WriteLine("PASS Restore adds only what this PC lacks, moves rows to this profile by name, never replaces a value here, and brings back no draft, name or saved message to a PC that keeps its own");
    }

    // A restore's result says, in messages, what Messenger added, kept out and removed; why its history stopped, told
    // apart from why it was skipped; and why local rows were held back or could not be placed.
    private static void RestoreWording()
    {
        var local = new LocalRestoreResult(Added: 3, Skipped: 1, Refused: 0, Held: 0, Rekeyed: 0, SameProfile: true);
        var full = new BackupRestore(4, 120, 5, 1, 2, local, NoProfile: false, Messenger: null, Partial: false).Lines();
        Check(full.SequenceEqual([
            "Messenger history: 120 messages added, 5 already here.",
            "1 Messenger message deleted here since the backup was left out.",
            "Removed 2 Messenger messages the backup knew were deleted.",
            "Drafts, pins, labels, names and preferences: 3 added, 1 already here.",
            "Some changes show after Message Link restarts.",
        ]));

        // Disconnected after some pages went in is not the same as never having started.
        var stopped = new BackupRestore(2, 40, 0, 0, 0, local with { Added = 0 }, false, "not_connected", Partial: true).Lines();
        Check(stopped.Any(line => line.StartsWith("Messenger history stopped partway because Messenger disconnected.", StringComparison.Ordinal)) &&
            !stopped.Any(line => line.Contains("was skipped", StringComparison.Ordinal)) && !stopped.Any(line => line.Contains("restarts", StringComparison.Ordinal)));
        var skipped = new BackupRestore(0, 0, 0, 0, 0, local, false, "not_connected", Partial: false).Lines();
        Check(skipped[0] == "Messenger history was skipped because Messenger isn't connected. Connect it and restore again." &&
            !skipped.Any(line => line.StartsWith("Messenger history:", StringComparison.Ordinal)));

        var nowhere = new BackupRestore(0, 0, 0, 0, 0, local with { Added = 0, Refused = 7, Held = 2 }, NoProfile: true, null, false).Lines();
        Check(nowhere.Contains("Some drafts, labels, names or saved messages weren't restored, because this PC already keeps its own.") &&
            nowhere.Contains("7 couldn't be placed, because no account is signed in here. Sign in, then restore again."));
        Check((new BackupRestore(0, 0, 0, 0, 0, local with { Refused = 7 }, false, null, false).Lines()).Contains("7 couldn't be placed on this PC."));
        Console.WriteLine("PASS A restore says what Messenger added, kept out and removed, and tells a stopped restore from a skipped one");
    }

    // Daily after the last success, an hour after a failure, due at once when never run, never when off; and a backup's
    // time in plain words.
    private static void Schedule(string root)
    {
        var now = new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);
        var on = new BackupSettings(Enabled: true, Folder: @"C:\Backups");
        Check(on.NextDue(now, hasPassword: true) == DateTimeOffset.MinValue);
        Check(on.NextDue(now, hasPassword: false) is null && (on with { Enabled = false }).NextDue(now, true) is null && (on with { Folder = null }).NextDue(now, true) is null);
        var done = on with { LastSuccess = now.AddHours(-1), LastBytes = 48 * 1024 * 1024 };
        Check(done.NextDue(now, true) == now.AddHours(23));
        Check((on with { LastFailure = "folder", LastFailureAt = now.AddMinutes(-10) }).NextDue(now, true) == now.AddMinutes(50));
        Check((done with { LastFailure = "folder", LastFailureAt = now.AddMinutes(-10) }).NextDue(now, true) == now.AddHours(23));
        Check((on with { LastSuccess = now.AddDays(5) }).NextDue(now, true) == DateTimeOffset.MinValue);
        // A backup from an earlier year says which; one from this year does not repeat it.
        var lastYear = BackupSettings.When(now.AddYears(-1).AddDays(-3), now);
        var thisYear = BackupSettings.When(now.AddDays(-20), now);
        Check(lastYear.Contains(now.AddYears(-1).ToLocalTime().Year.ToString(), StringComparison.Ordinal) &&
            !thisYear.Contains(now.ToLocalTime().Year.ToString(), StringComparison.Ordinal) && thisYear.Contains(" at ", StringComparison.Ordinal));
        var path = Path.Combine(root, "settings", "backup-settings.json");
        done.Save(path);
        Check(BackupSettings.Load(path) == done && BackupSettings.Load(Path.Combine(root, "missing.json")) == new BackupSettings());
        Console.WriteLine("PASS Backups run daily after a success, sooner after a failure, and never when off");
    }

    private sealed record Draft(string Text, string? ReplyId, string? ReplyPreview);

    // A Messenger draft is filed under the account that wrote it (DraftOwners), so its row names neither the profile
    // alone nor the conversation. A backup names the account and the conversation, and a restore on another profile
    // files it under the same account there: that account finds it, no other does, and the rows noting who owns what
    // come with it.
    private static async Task OwnedDraftsAsync(string root)
    {
        const string group = "messenger:1", owner = "messenger:OWNER-A", second = "messenger:OWNER-B", stranger = "messenger:OWNER-C";
        var pc = NewPc(root, "owned-source");
        var state = new PrivateState(pc.State, new Tokens(null));
        await state.WriteAsync(DraftOwners.FileUnder(ProfileA, group, owner), "draft", group, new Draft("FOR-A", null, null));
        await state.WriteAsync(DraftOwners.FileUnder(ProfileA, group, second), "draft", group, new Draft("FOR-B", "r1", "Reply B"));
        await state.WriteAsync(ProfileA, "draft", group, new Draft("LEGACY", null, null));
        await state.WriteAsync(ProfileA, SharedCategories.DraftOwner.Category, DraftOwners.KnownScopesId, new List<string> { owner, second });
        await state.WriteAsync(ProfileA, SharedCategories.DraftOwner.Category, "marker", new { Owner = owner });
        await state.WriteAsync<bool?>(ProfileA, SharedCategories.DraftOwner.Category, "taken:" + group, true);
        // Words kept for no account yet are transient and are not carried.
        await state.WriteAsync(ProfileA, "draft-unfiled", group + "\nwriter", new { ChatId = group, Writer = "writer", Text = "UNFILED-MARKER" });

        var collected = await PcBackupFixture.CollectAsync(pc.Stores, ProfileA, PcBackupFixture.CandidateIds(Chats()));
        var owned = collected.State.Where(entry => entry.Owner is not null).ToArray();
        Check(owned.Length == 2 && owned.All(entry => entry.Id is null && entry.OwnerId == group) && owned.Select(entry => entry.Owner).Order().SequenceEqual([owner, second]));
        Check(collected.State.Count(entry => entry.Key.StartsWith("draft-owner:", StringComparison.Ordinal)) == 3);
        Check(!collected.State.Any(entry => entry.Key.StartsWith("draft-unfiled:", StringComparison.Ordinal)));
        var round = JsonSerializer.Deserialize<LocalStateSnapshot>(JsonSerializer.Serialize(collected, BackupArchive.Json), BackupArchive.Json)!;
        Check(round.State.Count(entry => entry.Owner is not null && entry.OwnerId == group) == 2);
        // A backup with no owner fields still reads, its entry unowned.
        var old = JsonSerializer.Deserialize<StateEntry>("""{"Key":"draft:0001","Id":null,"Value":"AQID"}""", BackupArchive.Json)!;
        Check(old.Owner is null && old.OwnerId is null && old.Value.SequenceEqual(new byte[] { 1, 2, 3 }));

        // Another profile on another PC: each account's draft is filed under it there, the legacy one by its
        // conversation.
        var other = NewPc(root, "owned-other");
        var otherState = new PrivateState(other.State, new Tokens(null));
        var moved = await LocalStateBackup.RestoreAsync(other.Stores, round, ProfileB);
        Check(moved is { SameProfile: false, Refused: 0, Held: 0 } && moved.Rekeyed >= 6);
        Check((await otherState.ReadAsync<Draft>(DraftOwners.FileUnder(ProfileB, group, owner), "draft", group))!.Text == "FOR-A");
        Check(await otherState.ReadAsync<Draft>(DraftOwners.FileUnder(ProfileB, group, second), "draft", group) is { Text: "FOR-B", ReplyId: "r1" });
        Check(await otherState.ReadAsync<Draft>(DraftOwners.FileUnder(ProfileB, group, stranger), "draft", group) is null);
        Check(await otherState.ReadAsync<Draft>(DraftOwners.FileUnder(ProfileA, group, owner), "draft", group) is null);
        Check((await otherState.ReadAsync<JsonObject>(ProfileB, SharedCategories.DraftOwner.Category, "marker"))!["Owner"]!.GetValue<string>() == owner);
        Check(await otherState.ReadAsync<bool?>(ProfileB, SharedCategories.DraftOwner.Category, "taken:" + group) == true);
        Check((await otherState.ReadAsync<List<string>>(ProfileB, SharedCategories.DraftOwner.Category, DraftOwners.KnownScopesId))!.SequenceEqual([owner, second]));
        Check(await otherState.ReadAsync<Draft>(ProfileB, "draft", group) is { Text: "LEGACY" });
        // Restored again, nothing is added twice; and on a PC that keeps drafts of its own none of it comes.
        Check((await LocalStateBackup.RestoreAsync(other.Stores, round, ProfileB)).Added == 0);
        var busy = NewPc(root, "owned-busy");
        var busyState = new PrivateState(busy.State, new Tokens(null));
        await busyState.WriteAsync(ProfileB, "draft", "messenger:2", new Draft("MINE", null, null));
        var held = await LocalStateBackup.RestoreAsync(busy.Stores, round, ProfileB);
        Check(held.Held >= 5 && await busyState.ReadAsync<Draft>(DraftOwners.FileUnder(ProfileB, group, owner), "draft", group) is null &&
            await busyState.ReadAsync<JsonObject>(ProfileB, SharedCategories.DraftOwner.Category, "marker") is null);
        // The same profile: the keys are used as they were.
        var same = NewPc(root, "owned-same");
        var sameState = new PrivateState(same.State, new Tokens(null));
        Check((await LocalStateBackup.RestoreAsync(same.Stores, round, ProfileA)) is { SameProfile: true, Refused: 0 });
        Check(await sameState.ReadAsync<Draft>(DraftOwners.FileUnder(ProfileA, group, second), "draft", group) is { Text: "FOR-B" });

        // A row naming an owner that is no account's, or a conversation that is not Messenger's, is refused rather than
        // filed somewhere.
        var hostile = NewPc(root, "owned-hostile");
        var hostileState = new PrivateState(hostile.State, new Tokens(null));
        var template = owned[0];
        var crafted = round with
        {
            State =
            [
                template with { Owner = "not-an-account" }, template with { OwnerId = "google-direct:1" }, template with { OwnerId = null },
                template with { Owner = owner + "\nsecond-line" },
            ],
        };
        var refused = await LocalStateBackup.RestoreAsync(hostile.Stores, crafted, ProfileB);
        Check(refused is { Added: 0, Refused: 4 } && (await hostile.State.KeysAsync("draft:")).Count == 0);
        Console.WriteLine("PASS A Messenger draft goes into a backup with its account and conversation and comes back on another profile for that account only, with the rows noting who owns what");
    }

    private sealed record Pc(string Root, IPrivateStateStore State, LocalStores Stores, string AppPreferences);

    private static Pc NewPc(string root, string name)
    {
        var folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        var protector = new XorProtector();
        var state = new SqlitePrivateStateStore(Path.Combine(folder, "state.db"), protector);
        var app = Path.Combine(folder, "app-preferences.json");
        JsonObject? Read() => File.Exists(app) ? JsonNode.Parse(File.ReadAllText(app)) as JsonObject : null;
        var stores = new LocalStores(state, protector, Path.Combine(folder, "ChatPreferences-v1"), Path.Combine(folder, "ContactNames-v1"), Read,
            offered =>
            {
                var (merged, added, skipped) = LocalStateBackup.MergeMissing(Read(), offered);
                File.WriteAllText(app, merged.ToJsonString());
                return (added, skipped);
            });
        return new(folder, state, stores, app);
    }

    private static async Task<Pc> SourcePcAsync(string root)
    {
        var pc = NewPc(root, "source");
        var state = new PrivateState(pc.State, new Tokens(null));
        var chats = Chats();
        await state.WriteAsync(ProfileA, "draft", "messenger:1", new Draft("DRAFT-ONE", null, null));
        await state.WriteAsync(ProfileA, "draft", "messenger:gone", new Draft("DRAFT-GONE", null, null));
        await state.WriteAsync(ProfileA, "preferences", "pinned-order", new[] { "messenger:1" });
        await state.WriteAsync(ProfileA, "preferences", "emoji-tone", 2);
        await state.WriteAsync(ProfileA, "merges", "groups", Array.Empty<string>());
        await state.WriteAsync(ProfileA, "labels", "book", JsonNode.Parse("""{"Labels":[{"Id":"l1","Name":"Work","Color":"Blue"}],"Assignments":{"messenger:1":["l1"]}}"""));
        // A custom photo, incompressible so the payload spans several chunks.
        await state.WriteAsync(ProfileA, "avatar-v2", AvatarOverrideIdentity.ForChat(chats[0]), new { Bytes = RandomNumberGenerator.GetBytes(20_000) });
        await pc.State.WriteAsync("saved:" + NotificationIdentity.Hash(SavedScope) + ":" + NotificationIdentity.Hash("m1"), """{"Version":1}"""u8.ToArray());
        // Rows a backup must leave out.
        await state.WriteAsync(ProfileA, "cache", "chats", "CACHE-MARKER");
        await state.WriteAsync(ProfileA, SavedChatList.Category, "index", "LIST-MARKER");
        await state.WriteAsync(ProfileA, "refused", "unsettled", "REFUSED-MARKER");
        await state.WriteAsync(ProfileA, "incoming-unarchive", "messenger:1", "UNARCHIVE-MARKER");
        var preferences = new LocalChatPreferenceStore(pc.Stores.ChatPreferences);
        await preferences.SetAsync(ProfileA, "messenger:1", ChatSetting.Pinned, true);
        await preferences.SetAsync(ProfileA, "messenger:2", ChatSetting.Muted, true);
        await new LocalContactNameStore(pc.Stores.ContactNames, new XorProtector()).SetAsync(ProfileA, AvatarOverrideIdentity.ForChat(chats[0]), "Sam Synthetic");
        File.WriteAllText(pc.AppPreferences,
            """{"KeepRunningInTray":true,"ShowServiceBadges":false,"LoadLinkPreviews":false,"RecordDiagnostics":null,"BubbleColours":{"Messenger":"green","GoogleSms":"#123456"},"MergedServiceColours":false}""");
        return pc;
    }

    private static ChatSummary[] Chats() =>
    [
        new("messenger:1", "messenger:me", "Sam", "Messenger", "single", null, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new("555", "Sam"), new("999", "Me", IsSelf: true)], 2),
        new("messenger:2", "messenger:me", "Group", "Messenger", "group", null, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new("555", "Sam"), new("556", "Kim"), new("999", "Me", IsSelf: true)], 3),
    ];

    private static MessengerHistoryPage[] Pages() =>
    [
        Page($$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e1","page":0,"expected":{"contacts":1,"messages":1},"contacts":[{"id":"555","name":"Synthetic person"}],"next":"e1.1.0"}"""),
        Page($$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e1","page":1,"messages":[{"id":"m1","thread":"77","sender":"555","body":"MESSENGER-BODY-MARKER","at":1}],"next":"e1.2.0"}"""),
        Page($$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e1","page":2,"next":"","exported":{"contacts":1,"threads":1,"messages":1,"oversized":0} }"""),
    ];

    private static MessengerHistoryPage Page(string json)
    {
        using var document = JsonDocument.Parse(json);
        return MessengerHistoryPage.Read(document.RootElement) ?? throw new Exception("Synthetic page did not read");
    }

    // Null when the file opens; the payload is read as a backup's ZIP only when it is one.
    private static BackupFileFailure? Refused(byte[] file, string password = Password, bool archive = true)
    {
        try
        {
            using var reader = BackupFile.Open(new MemoryStream(file), password);
            if (archive) BackupContents.Open(reader).Dispose();
            return null;
        }
        catch (BackupFileException failure) { return failure.Failure; }
    }

    private static void SwapRecords(byte[] file, int chunk, int a, int b)
    {
        var record = chunk + 16;
        var first = file.AsSpan(BackupFile.HeaderSize + a * record, record).ToArray();
        file.AsSpan(BackupFile.HeaderSize + b * record, record).CopyTo(file.AsSpan(BackupFile.HeaderSize + a * record));
        first.CopyTo(file.AsSpan(BackupFile.HeaderSize + b * record));
    }

    private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;

    private static void Check(bool value) { if (!value) throw new Exception("Assertion failed"); }

    private sealed class XorProtector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).Prepend((byte)0xEE).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) =>
            value is [0xEE, ..] ? Task.FromResult(value[1..].Select(b => (byte)(b ^ 0x5A)).ToArray()) : throw new CryptographicException("Not sealed here.");
    }

    private sealed class Tokens(string? value) : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(value);
    }
}
