using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Move;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Server.Backup;
using MessageLink.Server.Network;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Storage;

// The server's own backup and its restore, against scratch servers in a temporary folder, each with a key file of its
// own: every part written and read back, sealed again under another server's key, every row of "Restore: every case",
// the new epochs, the held scheduled sends, the device review and the refusal of a device from after the backup,
// pruning, the schedule, the page's Backups card and protocol 26. Synthetic data only; nothing here reads a real data
// root.
internal static partial class ServerBackupChecks
{
    private const string Password = "correct horse battery";
    // A page password's hash line in StoredPassword's shape (not of any real password).
    private const string PageHash = "pbkdf2-sha256 600000 AAAAAAAAAAAAAAAAAAAAAA== AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private const string Account = "0123456789abcdef0123456789abcdef";
    private const string Profile = "synthetic-profile";
    private const string LocalKey = "synthetic-local-key";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>The methods this suite holds (protocol 26), which the transport's conformance leaves to it.</summary>
    public static bool Owns(string method) => method is ProtocolMethods.ServerBackupStatusRead or ProtocolMethods.ServerBackupRun or ProtocolMethods.ServerBackupPassword;

    public static async Task RunAsync()
    {
        // Small, so a file of a few thousand bytes is cut into pieces as a large one is.
        MessageLink.Server.Backup.ScheduledFilesBackup.Piece = 1000;
        var root = Path.Combine(Path.GetTempPath(), "messagelink-server-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            PathsMatchTheNetworkHost();
            var made = await MakeServerAsync(root, "a");
            var written = await BackUpAsync(made);
            await RoundTripAsync(root, made, written);
            await DevicesAsync(root, made, written);
            await UnreadableAsync(root, made, written);
            await HalfFinishedAsync(root, made, written);
            await EmptyStoreAsync(root);
            await InUseAsync(root, made, written);
            await CheckInUseAsync(made, written);
            await FinishThatFailsAsync(root, made, written);
            await LostMoveRerunsAsync(root, made, written);
            await BuildThatFailsAsync(root, made, written);
            await JournalAsync(root, made, written);
            await StopsAManualBackupAsync(root);
            await KeysAndDataLostAsync(root, made, written);
            await PcBackupAsync(root);
            await EarlierNamesAsync(root, made, written);
            await ResetAsync(root);
            await PcResetAsync(root);
            await PruneAsync(root);
            await CheckRecordedInSlotAsync(root);
            await FirstRaiseInSlotAsync(root);
            await ShortSavedPasswordAsync(root);
            SharePrune();
            await StatusAndScheduleAsync(root);
            await PartialScheduleAsync(root);
            await DestinationChecksAsync(root);
            await BrowseChecksAsync(root);
            await RestoredRefusalAsync();
            await RestoredPagesAsync(root);
            UnreadableSettings(root);
            await RemovalsAtOnceAsync(root);
            await ProtocolAsync();
            await PcSettingsAsync();
            await ChangeAddressAsync(root);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (Exception) { }
        }
    }

    // A commit is never split across pages, so a restored shared state in one commit would make the first state.sync
    // after a restore one page of every row, past the row bound and, with enough rows, past the frame limit. A commit
    // holds SharedLimits.PutWrites rows, as an import's do.
    private static async Task RestoredPagesAsync(string root)
    {
        var file = Path.Combine(root, "restored-pages", SharedStateStore.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var protector = new ProtocolTransportChecks.ClientProtector();
        const int count = 700;
        var rows = new List<SharedStateStore.SealedRow>();
        for (var i = 0; i < count; i++)
            rows.Add(new(SharedRows.ChatPreferenceKey(Profile, $"messenger:{i:D4}", "Muted"), await protector.ProtectAsync("""{"Version":1,"Value":true}"""u8.ToArray()), 1));
        SharedStateStore.CreateRestored(file, rows, _ => 26, [], DateTimeOffset.UtcNow);
        var store = new SharedStateStore(file, protector);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        SharedPosition? since = null;
        for (var pages = 0; ; pages++)
        {
            Check(pages < 10, "the restored rows never finished");
            var page = await store.SyncAsync(new StateSyncParams(since));
            Check(page.Rows.Count <= SharedLimits.PageRows, $"a page of {page.Rows.Count} rows after a restore");
            foreach (var row in page.Rows) seen.Add(row.Key);
            since = new SharedPosition(page.Epoch, page.Rev);
            if (!page.More) break;
        }
        Check(seen.Count == count, $"the restored rows came {seen.Count} of {count}");
        Console.WriteLine("PASS A restored shared state is read in pages within the row bound: its rows are committed a block at a time, as an import's are");
    }

    // Removals at once after a restore each reach the disk. Sharing one temporary file, one write could fail or an
    // older list be left, and a removed device would then be told "restored" after a restart.
    private static async Task RemovalsAtOnceAsync(string root)
    {
        var path = Path.Combine(root, "removals-at-once", RestoredMark.FileName);
        var protector = new ProtocolTransportChecks.ClientProtector();
        var now = DateTimeOffset.UtcNow;
        await RestoredMark.WriteAsync(path, protector, now, now.AddDays(-1));
        var mark = (await RestoredMark.LoadAsync(path, protector))!;
        var hashes = Enumerable.Range(0, 24).Select(i => SHA256.HashData(BitConverter.GetBytes(i))).ToArray();
        await Task.WhenAll(hashes.Select(hash => Task.Run(() => mark.NoteRevokedAsync(hash))));
        var kept = (await RestoredMark.LoadAsync(path, protector))!;
        Check(hashes.All(hash => !kept.RefusesAsRestored(hash, now)) && !File.Exists(path + ".tmp"), "a removal made at the same time as another was lost");
        Console.WriteLine("PASS Devices removed at the same time after a restore are all kept as removed");
    }

    // A settings file that can't be read (a power cut's zeros) is not read as backups off, which would also keep the
    // stale-backup alert from ever going out. Backups stay on, the file is set aside, and the next save writes a good
    // one; a file the page wrote with backups off is still off.
    private static void UnreadableSettings(string root)
    {
        var paths = NewServer(root, "unreadable-settings", out var protector);
        var folder = Path.Combine(root, "unreadable-settings", "backups");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.BackupSettings)!);
        File.WriteAllBytes(paths.BackupSettings, new byte[64]);
        var lines = new List<string>();
        var service = new ServerBackupService(paths, protector, folder, null, "9.9.9", lines.Add);
        Check(service.Settings.Enabled && lines.Contains("server backup settings unreadable set_aside=yes") && File.Exists(paths.BackupSettings + ".unreadable")
            && !File.Exists(paths.BackupSettings), "an unreadable settings file turned backups off");
        File.WriteAllText(paths.BackupSettings, JsonSerializer.Serialize(new MessageLink.App.Services.Backup.BackupSettings(Enabled: false)));
        Check(!new ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { }).Settings.Enabled, "backups turned off on the page came back on");
        Console.WriteLine("PASS A backup settings file that can't be read leaves server backups on and is set aside; one written with backups off stays off");
    }

    // ---- A server to back up ----

    private sealed record Made(ServerBackupPaths Paths, IStateProtector Protector, string Folder, string HistoryEpoch, string SharedEpoch, string Fingerprint,
        string Phone, byte[] PhoneToken, string Tablet, byte[] TabletToken, string Draft, string DueKey, string LaterKey, string SendingKey);

    private sealed record Written(string Name, ServerBackupService Service);

    internal static ServerBackupPaths NewServer(string root, string name, out FileKeyStateProtector protector)
    {
        var paths = new ServerBackupPaths(Path.Combine(root, name, "data"), Path.Combine(root, name, "keys"));
        Directory.CreateDirectory(paths.Data);
        Directory.CreateDirectory(paths.Keys);
        var key = Path.Combine(paths.Keys, "state.key");
        File.WriteAllBytes(key, RandomNumberGenerator.GetBytes(32));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        protector = new FileKeyStateProtector(key);
        return paths;
    }

    // Every store a server backup carries, with one row or more each, and the rows it must leave out beside them.
    private static async Task<Made> MakeServerAsync(string root, string name)
    {
        var paths = NewServer(root, name, out var protector);
        var log = new StateImportChecks.Lines();
        // state.db: one row of the PC backup's allowlist, and two it never carries.
        var state = new SqlitePrivateStateStore(paths.State, protector);
        var draft = "labels:" + new string('A', 64);
        await state.WriteAsync(draft, "{\"Labels\":[]}"u8.ToArray());
        await state.WriteAsync("cache:" + new string('B', 64), "cached"u8.ToArray());
        await state.WriteAsync("conversation-sync:v2", "revisions"u8.ToArray());
        // The shared state: a draft, three scheduled messages (one due, one to come, one being sent), an outbox record
        // that must not travel, and a retired id.
        var shared = new SharedStateStore(paths.Shared, protector, log.Add);
        var now = DateTimeOffset.UtcNow;
        string Scheduled(string id) => SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, id);
        byte[] Item(string id, DateTimeOffset due, ScheduledSendState state) => JsonSerializer.SerializeToUtf8Bytes(new ScheduledSend(id, "messenger:chat-1", "SYNTHETIC", due, now.AddDays(-1), State: state));
        var draftKey = SharedCategories.KeyOf(Profile, SharedCategories.Draft, "messenger:chat-1");
        await shared.WriteOwnBatchAsync([
            (draftKey, "{\"text\":\"SYNTHETIC draft\"}"u8.ToArray()),
            (Scheduled("due"), Item("due", now.AddHours(-2), ScheduledSendState.Waiting)),
            (Scheduled("later"), Item("later", now.AddDays(2), ScheduledSendState.Waiting)),
            (Scheduled("sending"), Item("sending", now.AddMinutes(-1), ScheduledSendState.Sending)),
            (SharedCategories.KeyOf(Profile, SharedCategories.Refused, "op-1"), "{\"operationId\":\"op-1\"}"u8.ToArray()),
        ], retire: ["gone-id"]);
        var sharedEpoch = SharedEpoch(paths.Shared);
        await ServerRestore.WritePrivateAsync(paths.Space, await protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, LocalKey })));
        // The whole history: one conversation with two messages, and its list row.
        var history = new HistoryDatabase(paths.History, protector);
        await history.OpenAsync();
        await history.WriteAsync(new HistoryEdit("messenger:chat-1", [new("m1", 1000, "{\"id\":\"m1\",\"text\":\"SYNTHETIC one\"}"u8.ToArray()),
            new("m2", 2000, "{\"id\":\"m2\",\"text\":\"SYNTHETIC two\"}"u8.ToArray())], [], "state"u8.ToArray()));
        await history.WriteRowsAsync([new HistoryListRow("messenger:chat-1", "{\"row\":1}"u8.ToArray())]);
        var historyEpoch = history.Epoch;
        history.Dispose();
        // The search archive and a saved photo.
        await new MessageArchive(paths.Archive, protector).UpsertAsync(Profile, [new MessageArchive.Entry(MessageArchive.Kind.Message, "m1", "SYNTHETIC archived"u8.ToArray())]);
        await new SavedPhotoStore(paths.Photos, protector).KeepAsync("ref-1", "photo-1", "messenger:chat-1", RandomNumberGenerator.GetBytes(2048));
        // A scheduled message's two files (protocol 37), one cut into pieces (ScheduledFilesBackup.Piece, set to 1,000
        // bytes here; 4 MiB on a server).
        var scheduledFiles = new ScheduledFileStore(paths.ScheduledFiles, protector);
        await scheduledFiles.PutAsync("host:scheduled:op-files", [RandomNumberGenerator.GetBytes(2500), "SYNTHETIC file"u8.ToArray()]);
        await scheduledFiles.ConfirmAsync(["host:scheduled:op-files"]);
        // The identity: two devices, a certificate, a phone's push address, the Firebase files and the join pause.
        var devices = await DeviceRegistry.LoadAsync(paths.Data, protector, TimeProvider.System, log.Add, paths.Keys);
        var phone = (await devices.AddAsync("Synthetic phone"))!.Value;
        var tablet = (await devices.AddAsync("Synthetic tablet"))!.Value;
        using var certificate = ServerCertificate.LoadOrCreate(paths.Keys, [], log.Add);
        var pushes = await PushRegistry.LoadAsync(paths.Data, protector, log.Add, devices.Has);
        await pushes.SetAsync(new PushRegistry.Registration(phone.Id, "token-1", "com.wrenchware.messages.dev", PushKey(), RandomNumberGenerator.GetBytes(16), now));
        Directory.CreateDirectory(paths.PushProject);
        File.WriteAllText(Path.Combine(paths.PushProject, ServerBackupPaths.FirebaseSettings), "{\"synthetic\":\"settings\"}");
        File.WriteAllText(Path.Combine(paths.PushProject, ServerBackupPaths.FirebaseAccount), "{\"synthetic\":\"account\"}");
        File.WriteAllText(paths.JoinPause, "paused");
        // The page's password as its first run kept it: a hash line, never the password.
        File.WriteAllText(paths.PagePassword, PageHash + "\n");
        var folder = Path.Combine(root, name, "backups");
        Directory.CreateDirectory(folder);
        return new(paths, protector, folder, historyEpoch, sharedEpoch, NetworkEndpoint.Fingerprint(certificate), phone.Id, phone.Token, tablet.Id, tablet.Token,
            draftKey, Scheduled("due"), Scheduled("later"), Scheduled("sending"));
    }

    private static byte[] PushKey()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        return [0x04, .. point.X!, .. point.Y!];
    }

    private static string SharedEpoch(string file)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT epoch FROM meta WHERE id = 1";
        return (string)command.ExecuteScalar()!;
    }

    private static async Task<Written> BackUpAsync(Made made)
    {
        var service = new ServerBackupService(made.Paths, made.Protector, made.Folder, new Messenger(), "9.9.9", _ => { });
        Check(service.Status().State == ServerBackupStates.NoPassword);
        await service.SetPasswordAsync(Password);
        var run = await service.BackUpNowAsync();
        Check(run.Succeeded && service.Settings.LastName is { } name && File.Exists(Path.Combine(made.Folder, name)), "the backup was not written");
        Check(service.Status() is { State: ServerBackupStates.On, Kept: 1, Stale: false } status && status.LastGood is not null && status.Bytes > 0);
        Check(await service.CheckNowAsync() == "ok", "the backup did not read back");
        // What it holds: every part, with its counts, and none of what stays behind.
        using var file = File.OpenRead(Path.Combine(made.Folder, service.Settings.LastName!));
        using var reader = BackupFile.Open(file, Password);
        using var contents = ServerBackupContents.Open(reader);
        var manifest = contents.Manifest;
        Check(manifest.Format == "messagelink.server-backup" && manifest.Version == 1 && manifest.Epoch == made.HistoryEpoch && manifest.Messenger?.Pages == 3);
        Check(manifest.Count(ServerBackupArchive.Parts.State) == 1 && manifest.Count(ServerBackupArchive.Parts.HistoryMessages) == 2 && manifest.Count(ServerBackupArchive.Parts.Photos) == 1
            && manifest.Count(ServerBackupArchive.Parts.Archive) == 1 && manifest.Count(ServerBackupArchive.Parts.ScheduledFiles) == 4 && manifest.Count(ServerBackupArchive.Parts.Retired) == 1 && manifest.Count("devices") == 2);
        var sharedKeys = contents.ReadPart<PlainRow>(ServerBackupArchive.Parts.Shared).Select(row => row.Key).ToList();
        Check(sharedKeys.Count == 4 && !sharedKeys.Any(key => key.StartsWith(SharedCategories.Refused + ":", StringComparison.Ordinal)), "the refused sends went into the backup");
        Check(contents.ReadPart<PlainRow>(ServerBackupArchive.Parts.State).Single().Key.StartsWith("labels:", StringComparison.Ordinal));
        var identity = contents.ReadIdentity();
        Check(identity is { JoinPaused: true, SpaceKey: LocalKey, Certificate.Length: > 0, CertificateKey.Length: > 0, FirebaseSettings.Length: > 0 } && identity.Devices.Count == 2
            && identity.Backup?.Install == service.Settings.Install && identity.PagePassword?.Trim() == PageHash);
        Console.WriteLine("PASS A server backup holds the allowlisted state rows, the shared rows without the outbox, the retired ids, the whole history, the archive, the saved photos, Messenger's pages and the identity, with their counts, and reads back");
        return new(service.Settings.LastName!, service);
    }

    // ---- Restore ----

    private static async Task<(ServerBackupPaths Paths, IStateProtector Protector, RestoreOutcome? Outcome, StateImportChecks.Lines Log)> RestoreOntoAsync(string root, string name,
        string folder, string file, string password, List<string>? forget = null, Func<bool>? signedIn = null, Action<ServerBackupPaths>? before = null, bool pagePassword = true)
    {
        var paths = NewServer(root, name, out var protector);
        before?.Invoke(paths);
        var log = new StateImportChecks.Lines();
        await ServerRestore.StageAsync(paths, protector, new RestorePlan(1, file, password, forget ?? [], DateTimeOffset.UtcNow));
        var outcome = Opened(await ServerRestore.StartAsync(paths, protector, folder, signedIn ?? (() => false), log.Add, restorePagePassword: pagePassword));
        return (paths, protector, outcome, log);
    }

    // Onto a server with another key: every part is there, sealed under the restoring server's key alone, and the
    // stores start over under new epochs.
    private static async Task RoundTripAsync(string root, Made made, Written written)
    {
        var (paths, protector, outcome, log) = await RestoreOntoAsync(root, "b", made.Folder, written.Name, Password);
        Check(outcome is { Outcome: RestoreOutcomes.Restored, Kind: "server", Devices: 2, Forgotten: 0, Messages: 2, MessengerPages: 3 }, "the restore did not say it restored");
        Check(log.Count("^server restore applied kind=server devices=2 forgotten=0 ") == 1 && !log.All.Any(line => line.Contains("SYNTHETIC", StringComparison.Ordinal)));
        Check(ServerRestore.Pending(paths) == PendingRestore.None && !Directory.Exists(Path.Combine(paths.Restore, "staged")));
        // Sealed under the new key: the old server's key opens none of it.
        var oldKey = made.Protector;
        Check(await Throws(() => oldKey.UnprotectAsync(File.ReadAllBytes(paths.Devices))), "the devices are still sealed with the old key");
        // state.db: the allowlisted row and nothing else.
        var state = new SqlitePrivateStateStore(paths.State, protector);
        Check((await state.KeysAsync("")).SequenceEqual(["labels:" + new string('A', 64)]) && Encoding.UTF8.GetString((await state.ReadAsync("labels:" + new string('A', 64)))!) == "{\"Labels\":[]}");
        // The shared state: a new epoch, the draft, the message to come, the due and the sending one all held, no
        // refused send, the retired id still retired.
        Check(SharedEpoch(paths.Shared) != made.SharedEpoch, "the shared state kept its epoch");
        var shared = new SharedStateStore(paths.Shared, protector);
        var rows = (await shared.LiveRowsAsync("")).ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal);
        Check(rows.Count == 4 && rows.ContainsKey(made.Draft) && !rows.Keys.Any(key => key.StartsWith(SharedCategories.Refused + ":", StringComparison.Ordinal)));
        ScheduledSend Read(string key) => JsonSerializer.Deserialize<ScheduledSend>(rows[key])!;
        Check(Read(made.LaterKey) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.None } && Read(made.DueKey) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Closed }
            && Read(made.SendingKey) is { State: ScheduledSendState.NotSent, SendingAt: null } && outcome!.Held == 3, "the scheduled sends were not held");
        Check(ScheduledSendRows.Describe(ScheduledSendRows.SendState(Read(made.LaterKey)), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow).StartsWith("Not sent — held after a restore", StringComparison.Ordinal), "a message held before its time wasn't said to be");
        Check(await shared.IsRetiredAsync("gone-id"), "a retired id came back");
        // The whole history: every message, under a new epoch, so a revision from before the restore names an epoch the
        // server no longer has.
        var history = new HistoryDatabase(paths.History, protector);
        await history.OpenAsync();
        Check(history.Epoch != made.HistoryEpoch && history.Epoch.Length > 0, "the history kept its epoch");
        var messages = await history.ReadNewestAsync("messenger:chat-1", 10);
        Check(messages.Count == 2 && Encoding.UTF8.GetString(messages[0].Payload).Contains("SYNTHETIC two", StringComparison.Ordinal));
        Check((await history.ReadListedAsync()).Select(row => row.ChatId).SequenceEqual(["messenger:chat-1"]));
        history.Dispose();
        // The archive, the saved photo, the space key, the certificate, the push address, the Firebase files, the join
        // pause and the backup's own settings.
        Check((await new MessageArchive(paths.Archive, protector).ReadAllAsync(Profile, MessageArchive.Kind.Message)).Single().AsSpan().SequenceEqual("SYNTHETIC archived"u8));
        Check((await new SavedPhotoStore(paths.Photos, protector).ReadAsync("photo-1"))?.Length == 2048);
        // The scheduled files come back whole, confirmed, beside the rows the restore holds as not sent.
        var restoredFiles = new ScheduledFileStore(paths.ScheduledFiles, protector);
        Check((await restoredFiles.ReadAsync("host:scheduled:op-files", 1))?.AsSpan().SequenceEqual("SYNTHETIC file"u8) == true && (await restoredFiles.ReadAsync("host:scheduled:op-files", 0))?.Length == 2500
            && (await restoredFiles.HeldAsync()) is [(_, false)], "the scheduled files did not come back whole");
        Check(Encoding.UTF8.GetString(await protector.UnprotectAsync(File.ReadAllBytes(paths.Space))).Contains(LocalKey, StringComparison.Ordinal));
        using (var certificate = ServerCertificate.LoadOrCreate(paths.Keys, [], _ => { })) Check(NetworkEndpoint.Fingerprint(certificate) == made.Fingerprint, "the certificate changed");
        Check((await PushRegistry.LoadAsync(paths.Data, protector, _ => { }, _ => true)).All().Single().Token == "token-1");
        Check(File.Exists(Path.Combine(paths.PushProject, ServerBackupPaths.FirebaseAccount)) && File.Exists(paths.JoinPause));
        // The page's password hash, as the network server reads it: unsealed in place, never staged in the clear.
        Check(MessageLink.Server.Network.StoredPassword.Read(paths.PagePassword)?.Line == PageHash, "the page's password did not come back");
        // A server whose password is in its environment keeps its own page password: the backup's is not restored.
        var (envPaths, _, envOutcome, _) = await RestoreOntoAsync(root, "b-env", made.Folder, written.Name, Password, pagePassword: false,
            before: target => File.WriteAllText(target.PagePassword, "this server's own"));
        Check(envOutcome?.Outcome == RestoreOutcomes.Restored && File.ReadAllText(envPaths.PagePassword) == "this server's own", "the backup's page password replaced one in use");
        var restored = new ServerBackupService(paths, protector, made.Folder, null, "9.9.9", _ => { });
        Check(restored.HasPassword && restored.Settings.Install == written.Service.Settings.Install, "the restored server would not go on backing up under its tag");
        // Messenger's pages wait for Messenger, and go in once it is signed in again as the same account.
        Check(PendingImports.Waiting(paths) == (3, false));
        var messenger = new Messenger { Connected = false };
        Check(await PendingImports.TryMessengerAsync(paths, protector, messenger, log.Add) == "waiting");
        messenger.Connected = true;
        messenger.Key = "ffffffffffffffffffffffffffffffff";
        Check(await PendingImports.TryMessengerAsync(paths, protector, messenger, log.Add) == "other_account" && messenger.ImportedPages.Count == 0);
        messenger.Key = Account;
        Check(await PendingImports.TryMessengerAsync(paths, protector, messenger, log.Add) == "imported" && messenger.ImportedPages.Count == 3 && PendingImports.Waiting(paths) == (0, false));
        Console.WriteLine("PASS A server backup restored onto a server with another key: every part comes back sealed under that server's key alone, the shared state and the history start over under new epochs, every scheduled message is held, one still to come saying why, and Messenger's pages wait for the same account");
    }

    // The device list: kept devices come back and their tokens work (data lost, devices intact; new hardware), one
    // unticked is gone (removed after the backup), all forgotten for all new equipment, the list numbered past the keys
    // folder's record, and an unknown token answered as a device from after the backup.
    private static async Task DevicesAsync(string root, Made made, Written written)
    {
        // Same keys folder record as the old server (data lost, keys intact): the list must still not read as a
        // rollback.
        var (paths, protector, _, _) = await RestoreOntoAsync(root, "devices-kept", made.Folder, written.Name, Password, before: paths =>
            File.Copy(made.Paths.DevicesGeneration, paths.DevicesGeneration));
        var devices = await DeviceRegistry.LoadAsync(paths.Data, protector, TimeProvider.System, _ => { }, paths.Keys);
        Check(devices.Count == 2 && devices.Authenticate(made.PhoneToken) == made.Phone && devices.Authenticate(made.TabletToken) == made.Tablet, "a device from the backup was refused");
        devices.Restored = await RestoredMark.LoadAsync(paths.Restored, protector);
        var later = RandomNumberGenerator.GetBytes(ClientToken.Length);
        Check(devices.Authenticate(later) is null && devices.RefusesAsRestored(later), "a device from after the backup was not told");
        // A device removed after the restore is told it was removed, not that the server was restored.
        Check(await devices.RevokeAsync(made.Tablet) && !devices.RefusesAsRestored(made.TabletToken));
        Check(!(await RestoredMark.LoadAsync(paths.Restored, protector))!.RefusesAsRestored(SHA256.HashData(made.TabletToken), DateTimeOffset.UtcNow), "the removal was not kept");
        Check(!devices.Restored!.RefusesAsRestored(SHA256.HashData(later), DateTimeOffset.UtcNow + RestoredMark.Window + TimeSpan.FromDays(1)), "the window never ends");

        var (one, oneProtector, oneOutcome, _) = await RestoreOntoAsync(root, "devices-review", made.Folder, written.Name, Password, forget: [made.Tablet]);
        var reviewed = await DeviceRegistry.LoadAsync(one.Data, oneProtector, TimeProvider.System, _ => { }, one.Keys);
        Check(reviewed.Count == 1 && reviewed.Has(made.Phone) && !reviewed.Has(made.Tablet) && oneOutcome is { Devices: 1, Forgotten: 1 }, "an unticked device came back");
        Check((await PushRegistry.LoadAsync(one.Data, oneProtector, _ => { }, reviewed.Has)).All().Count == 1);

        var (none, noneProtector, noneOutcome, _) = await RestoreOntoAsync(root, "devices-none", made.Folder, written.Name, Password, forget: ["*"]);
        var forgotten = await DeviceRegistry.LoadAsync(none.Data, noneProtector, TimeProvider.System, _ => { }, none.Keys);
        Check(forgotten.Count == 0 && noneOutcome is { Devices: 0, Forgotten: 2 } && (await PushRegistry.LoadAsync(none.Data, noneProtector, _ => { }, forgotten.Has)).All().Count == 0);
        Console.WriteLine("PASS The restore's device list: kept devices reconnect with their tokens whatever the keys folder recorded, an unticked one is gone with its push address, every one can be forgotten, and a token from after the backup is told the server was restored until a removal or the window says otherwise");
    }

    // A wrong password, a damaged file and a missing one are refused, and nothing is written.
    private static async Task UnreadableAsync(string root, Made made, Written written)
    {
        string? Listing(ServerBackupPaths paths) => string.Join("|", Directory.EnumerateFileSystemEntries(paths.Data, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "Restore", StringComparison.Ordinal)).Order());
        var (wrong, _, wrongOutcome, _) = await RestoreOntoAsync(root, "wrong", made.Folder, written.Name, "not the password");
        Check(wrongOutcome?.Outcome == RestoreOutcomes.Unreadable && Listing(wrong) == "" && ServerRestore.Pending(wrong) == PendingRestore.None, "a wrong password wrote something");
        var damaged = Path.Combine(made.Folder, "damaged.msgbackup");
        var bytes = File.ReadAllBytes(Path.Combine(made.Folder, written.Name));
        bytes[bytes.Length / 2] ^= 0x40;
        File.WriteAllBytes(damaged, bytes);
        var (broken, _, brokenOutcome, _) = await RestoreOntoAsync(root, "damaged", made.Folder, "damaged.msgbackup", Password);
        Check(brokenOutcome?.Outcome == RestoreOutcomes.Unreadable && Listing(broken) == "", "a damaged backup wrote something");
        File.Delete(damaged);
        var (missing, _, missingOutcome, _) = await RestoreOntoAsync(root, "missing", made.Folder, "gone.msgbackup", Password);
        Check(missingOutcome?.Outcome == RestoreOutcomes.Missing && Listing(missing) == "");
        // A name from a form never reaches another folder.
        Check(ServerRestore.PathOf(made.Folder, "../" + written.Name) is null && ServerRestore.PathOf(made.Folder, written.Name) is not null);
        Check(await Throws(() => Task.Run(() => ServerRestore.Preview(Path.Combine(made.Folder, written.Name), "not the password"))));
        Check(ServerRestore.Preview(Path.Combine(made.Folder, written.Name), Password) is { Kind: "server", Messages: 2, Scheduled: 3 } preview && preview.Devices.Count == 2);
        Console.WriteLine("PASS A wrong password, a damaged backup or a missing file is refused with nothing written, and the preview reads the backup whole before anything is asked");
    }

    // A restore that stopped half way: staged files with no list of moves are swept and the plan starts again; a list
    // of moves left is finished.
    private static async Task HalfFinishedAsync(string root, Made made, Written written)
    {
        var paths = NewServer(root, "half", out var protector);
        var log = new StateImportChecks.Lines();
        File.WriteAllText(paths.State, "the old store");
        Directory.CreateDirectory(Path.Combine(paths.Restore, "staged"));
        File.WriteAllText(Path.Combine(paths.Restore, "staged", "000-state.db"), "half written");
        // No plan: nothing waits, so the start opens without touching anything (the staged files go with the next
        // restore).
        Check(ServerRestore.Pending(paths) == PendingRestore.None && await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add) is RestoreStart.Open { Outcome: null }
            && Directory.Exists(Path.Combine(paths.Restore, "staged")) && File.ReadAllText(paths.State) == "the old store" && log.All.Count == 0);
        // A plan with staged files beside it: swept, then applied from the start.
        Directory.CreateDirectory(Path.Combine(paths.Restore, "staged"));
        File.WriteAllText(Path.Combine(paths.Restore, "staged", "000-state.db"), "half written");
        await ServerRestore.StageAsync(paths, protector, new RestorePlan(1, written.Name, Password, [], DateTimeOffset.UtcNow));
        Check(Opened(await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add))?.Outcome == RestoreOutcomes.Restored && log.Count("^server restore swept staged=yes$") == 1);
        Check((await new SqlitePrivateStateStore(paths.State, protector).KeysAsync("labels:")).Count == 1);
        // A list of moves a stop left: finished at the next start, whatever was moved already.
        var resume = NewServer(root, "resume", out var resumeProtector);
        var staged = Path.Combine(resume.Restore, "staged");
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(staged, "000-a"), "new a");
        File.WriteAllText(Path.Combine(resume.Data, "b"), "moved b");
        var commit = new { Version = 1, Moves = new[] { new { From = Path.Combine(staged, "000-a"), To = Path.Combine(resume.Data, "a"), Store = false },
            new { From = Path.Combine(staged, "001-b"), To = Path.Combine(resume.Data, "b"), Store = false } }, Deletes = Array.Empty<string>(),
            Outcome = new RestoreOutcome(RestoreOutcomes.Restored, "server", DateTimeOffset.UtcNow) };
        File.WriteAllBytes(Path.Combine(resume.Restore, "commit.json"), JsonSerializer.SerializeToUtf8Bytes(commit));
        Check(Opened(await ServerRestore.StartAsync(resume, resumeProtector, made.Folder, () => false, log.Add))?.Outcome == RestoreOutcomes.Restored
            && File.ReadAllText(Path.Combine(resume.Data, "a")) == "new a" && File.ReadAllText(Path.Combine(resume.Data, "b")) == "moved b" && !File.Exists(Path.Combine(resume.Restore, "commit.json"))
            && log.Count("^server restore finished resumed=yes moves=2$") == 1);
        // A list that still names its deletes after a move into a deleted folder was made: the list rewritten without
        // them is lost to a power cut while the move stays. Its deletes are done; done again they would delete the page
        // the move put there, and the move, its staged file gone, would be skipped.
        var replay = NewServer(root, "replay", out var replayProtector);
        var replayStaged = Path.Combine(replay.Restore, "staged");
        var pending = Path.Combine(replay.Restore, ServerRestore.PendingFolder);
        Directory.CreateDirectory(replayStaged);
        Directory.CreateDirectory(pending);
        File.WriteAllText(Path.Combine(pending, "page-0"), "moved page");
        File.WriteAllText(Path.Combine(replayStaged, "001-page-1"), "staged page");
        var replayCommit = new { Version = 1, Moves = new[] { new { From = Path.Combine(replayStaged, "000-page-0"), To = Path.Combine(pending, "page-0"), Store = false },
            new { From = Path.Combine(replayStaged, "001-page-1"), To = Path.Combine(pending, "page-1"), Store = false } }, Deletes = new[] { pending },
            Outcome = new RestoreOutcome(RestoreOutcomes.Restored, "server", DateTimeOffset.UtcNow) };
        File.WriteAllBytes(Path.Combine(replay.Restore, "commit.json"), JsonSerializer.SerializeToUtf8Bytes(replayCommit));
        Check(Opened(await ServerRestore.StartAsync(replay, replayProtector, made.Folder, () => false, log.Add))?.Outcome == RestoreOutcomes.Restored
            && File.Exists(Path.Combine(pending, "page-0")) && File.ReadAllText(Path.Combine(pending, "page-1")) == "staged page",
            "a replayed list deleted a page a move had already put in place");
        Console.WriteLine("PASS A restore that stopped half way opens nothing of it: staged files are swept and the plan applied again from the start, and a list of moves left is finished");
    }

    // A backup with no private-state rows: state.db is made only by a first row, so its move is listed with no staged
    // file. Taken for a move already made, it would skip every delete and leave the old state beside the backup's. And
    // a list whose move has neither its staged file nor its target is never taken as finished.
    private static async Task EmptyStoreAsync(string root)
    {
        var source = await MakeServerAsync(root, "empty-state");
        File.Delete(source.Paths.State);
        File.Delete(source.Paths.JoinPause);
        var service = new ServerBackupService(source.Paths, source.Protector, source.Folder, new Messenger(), "9.9.9", _ => { });
        await service.SetPasswordAsync(Password);
        Check((await service.BackUpNowAsync()).Succeeded && service.Settings.LastName is not null, "the backup with no state rows was not written");
        var restored = await RestoreOntoAsync(root, "empty-state-target", source.Folder, service.Settings.LastName!, Password, before: paths =>
        {
            new SqlitePrivateStateStore(paths.State, new FileKeyStateProtector(Path.Combine(paths.Keys, "state.key"))).WriteAsync("labels:" + new string('C', 64), "{\"Labels\":[]}"u8.ToArray()).GetAwaiter().GetResult();
            File.WriteAllText(paths.JoinPause, "paused");
        });
        Check(restored.Outcome?.Outcome == RestoreOutcomes.Restored, "the restore of a backup with no state rows did not finish");
        Check(!File.Exists(restored.Paths.JoinPause), "a restore whose state store was empty skipped its deletes");
        Check(!File.Exists(restored.Paths.State) || (await new SqlitePrivateStateStore(restored.Paths.State, restored.Protector).KeysAsync("labels:")).Count == 0,
            "the old server's state stayed beside the backup's");

        var lost = NewServer(root, "lost-move", out var lostProtector);
        var lostStaged = Path.Combine(lost.Restore, "staged");
        Directory.CreateDirectory(lostStaged);
        var lostCommit = new { Version = 1, Moves = new[] { new { From = Path.Combine(lostStaged, "000-a"), To = Path.Combine(lost.Data, "a"), Store = false } },
            Deletes = Array.Empty<string>(), Outcome = new RestoreOutcome(RestoreOutcomes.Restored, "server", DateTimeOffset.UtcNow) };
        File.WriteAllBytes(Path.Combine(lost.Restore, "commit.json"), JsonSerializer.SerializeToUtf8Bytes(lostCommit));
        Check(await ServerRestore.StartAsync(lost, lostProtector, root, () => false, _ => { }) is RestoreStart.Refused && File.Exists(Path.Combine(lost.Restore, "commit.json")),
            "a move with neither its staged file nor its target was taken as made");
        Console.WriteLine("PASS A backup with an empty state store restores whole, its deletes made and the old state gone, and a move whose file is lost keeps the restore unfinished");
    }

    // A restore never merges into a server in use: with any service signed in it is refused, and nothing is written.
    private static async Task InUseAsync(string root, Made made, Written written)
    {
        var (paths, _, outcome, log) = await RestoreOntoAsync(root, "in-use", made.Folder, written.Name, Password, signedIn: () => true);
        Check(outcome?.Outcome == RestoreOutcomes.InUse && !File.Exists(paths.Devices) && !File.Exists(paths.Shared) && ServerRestore.Pending(paths) == PendingRestore.None
            && log.Count("^server restore refused outcome=in_use$") == 1);
        Check(ServerRestore.LastOutcome(paths)?.Outcome == RestoreOutcomes.InUse);
        Console.WriteLine("PASS A restore onto a server with a service signed in is refused, nothing is written, and the page is told why");
    }

    // The latest backup held open by another program (a sync client uploading it, an SMB lock) is said as in use, not
    // damage: the status carries it for the page, nothing new is backed up for it, and it is due again a poll later
    // rather than in a week.
    private static async Task CheckInUseAsync(Made made, Written written)
    {
        var service = written.Service;
        var lastGood = service.Settings.LastSuccess;
        using (new FileStream(Path.Combine(made.Folder, written.Name), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Check(await service.CheckNowAsync() == "busy", "a backup another program holds was not said as in use");
            Check(service.Status() is { Check: "busy", CheckedAt: { } at } && MessageLink.Server.Network.ServerPage.CheckWords("busy").StartsWith("The latest backup is in use by another program", StringComparison.Ordinal)
                && service.Settings.NextVerifyDue(at) == at + BackupSettings.VerifyRetry && !service.Settings.UnreadableIsLatest && service.Settings.LastSuccess == lastGood,
                "a backup in use was not recorded for the page, or was taken as damage");
        }
        Check(await service.CheckNowAsync() == "ok" && service.Status().Check == "ok", "the backup did not read back once let go");
        Console.WriteLine("PASS The latest backup held by another program is said as in use, never damage, and is checked again a poll later");
    }

    // Each file is staged on the disk it moves to, so a move is a rename (a server's keys are a volume of their own). A
    // file a stop lost between its staged copy and its place makes the restore again from the same backup at the next
    // start; while that backup can't be opened the server stays shut, and says why.
    private static async Task LostMoveRerunsAsync(string root, Made made, Written written)
    {
        var paths = NewServer(root, "lost-rerun", out var protector);
        var log = new StateImportChecks.Lines();
        Directory.CreateDirectory(paths.Tls);
        File.WriteAllText(paths.TlsKey, "the old key");
        // The copy the page prepared is gone: the backup is read from the backups folder instead.
        await ServerRestore.StageAsync(paths, protector, new RestorePlan(1, written.Name, Password, [], DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N") + ".msgbackup"));
        // The first move fails (the old key held open, on Windows), so the list stays with every file staged.
        using (new FileStream(paths.TlsKey, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add) is RestoreStart.Refused { Reason: RestoreRefusal.Unfinished, Word: "restore_unfinished" }
                && ServerRestore.Pending(paths) == PendingRestore.MovesUnfinished, "the first move did not stop the restore");
        var commit = JsonSerializer.Deserialize<RestoreCommit>(File.ReadAllBytes(Path.Combine(paths.Restore, "commit.json")))!;
        var keysStaged = Path.Combine(paths.Keys, "restore-staged") + Path.DirectorySeparatorChar;
        var dataStaged = Path.Combine(paths.Restore, "staged") + Path.DirectorySeparatorChar;
        Check(commit.Moves.Single(move => move.To == paths.TlsKey).From.StartsWith(keysStaged, StringComparison.Ordinal)
            && commit.Moves.Single(move => move.To == paths.Devices).From.StartsWith(dataStaged, StringComparison.Ordinal)
            && commit.Moves.All(move => move.From.StartsWith(move.To.StartsWith(paths.Keys + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? keysStaged : dataStaged, StringComparison.Ordinal)),
            "a file was staged on another disk than its place");
        // Lost: the devices' staged copy gone, and its place never written; the key's staged copy gone, and its place
        // still the old key.
        Check(commit.Moves.All(move => move.Digest is { Length: 44 }), "a move was listed without what its place will hold");
        File.Delete(commit.Moves.Single(move => move.To == paths.Devices).From);
        File.Delete(commit.Moves.Single(move => move.To == paths.TlsKey).From);
        Check(!File.Exists(paths.Devices) && File.ReadAllText(paths.TlsKey) == "the old key");
        // The backup out of reach: nothing opens, and the start says what to do.
        var away = made.Folder + "-away";
        Directory.Move(made.Folder, away);
        try
        {
            Check(await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add) is RestoreStart.Refused
                { Reason: RestoreRefusal.BackupUnreachable, Word: "restore_backup_unreachable" }, "a lost move was taken as made");
            Check(ServerRestore.Pending(paths) == PendingRestore.WaitsForBackup && !ServerRestore.CancelPending(paths)
                && log.Count("^server restore lost moves=\\d+ action=rerun$") == 1 && log.Count("^server restore rerun refused reason=backup_unreachable$") == 1,
                "a lost move whose backup is out of reach did not wait for it");
            // Still out of reach at the next start: it waits again, straight for the backup.
            Check(await ServerRestore.StartAsync(paths, protector, made.Folder, () => true, log.Add) is RestoreStart.Refused { Reason: RestoreRefusal.BackupUnreachable } && ServerRestore.Pending(paths) == PendingRestore.WaitsForBackup
                && log.Count("^server restore rerun refused reason=backup_unreachable$") == 2);
            // The rerun's mark holds the server shut by itself, its list gone or not.
            File.Delete(Path.Combine(paths.Restore, "commit.json"));
            Check(ServerRestore.Pending(paths) == PendingRestore.WaitsForBackup
                && await ServerRestore.StartAsync(paths, protector, made.Folder, () => true, log.Add) is RestoreStart.Refused { Reason: RestoreRefusal.BackupUnreachable }
                && ServerRestore.Pending(paths) == PendingRestore.WaitsForBackup && log.Count("^server restore rerun refused reason=backup_unreachable$") == 3, "a rerun without its list took the plain path");
        }
        finally { Directory.Move(away, made.Folder); }
        // Back in reach: made again from the backup, the person's own choice of devices kept, and the usual notice. A
        // service signed in since doesn't refuse it.
        Check(Opened(await ServerRestore.StartAsync(paths, protector, made.Folder, () => true, log.Add))?.Outcome == RestoreOutcomes.Restored
            && ServerRestore.Pending(paths) == PendingRestore.None
            && ServerRestore.LastOutcome(paths)?.Outcome == RestoreOutcomes.Restored && log.Count("^server restore rerun outcome=restored moves=\\d+$") == 1, "the rerun did not restore");
        Check(File.Exists(paths.Devices) && File.ReadAllText(paths.TlsKey).Contains("PRIVATE KEY", StringComparison.Ordinal)
            && (await new SqlitePrivateStateStore(paths.State, protector).KeysAsync("labels:")).Count == 1
            && RestoreStaging.Folders(paths).All(folder => !Directory.Exists(folder)), "the rerun left the server part restored");
        // Lost with the old file still in its place: its staged copy gone, the key there is not the backup's, so it is
        // not taken as moved.
        var kept = NewServer(root, "lost-kept", out var keptProtector);
        Directory.CreateDirectory(kept.Tls);
        File.WriteAllText(kept.TlsKey, "the old key");
        await ServerRestore.StageAsync(kept, keptProtector, new RestorePlan(1, written.Name, Password, [], DateTimeOffset.UtcNow));
        using (new FileStream(kept.TlsKey, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(await ServerRestore.StartAsync(kept, keptProtector, made.Folder, () => false, log.Add) is RestoreStart.Refused);
        var keptCommit = JsonSerializer.Deserialize<RestoreCommit>(File.ReadAllBytes(Path.Combine(kept.Restore, "commit.json")))!;
        File.Delete(keptCommit.Moves.Single(move => move.To == kept.TlsKey).From);
        Check(Opened(await ServerRestore.StartAsync(kept, keptProtector, made.Folder, () => false, log.Add))?.Outcome == RestoreOutcomes.Restored
            && File.ReadAllText(kept.TlsKey).Contains("PRIVATE KEY", StringComparison.Ordinal) && log.Count("^server restore lost moves=\\d+ action=rerun$") == 2,
            "a lost move whose place kept the old file was taken as made");
        Console.WriteLine("PASS A restore stages each file on its own disk, and a file lost part way restores again from the same backup, waiting while it can't be opened");
    }

    // A move that fails once the list of moves is written is thrown, never swept or called "nothing was changed": the
    // list and the staged files stay (the secrets in them still sealed), the server is not to open, and the next start
    // finishes. A store's old log goes only once the new store is in place.
    private static async Task FinishThatFailsAsync(string root, Made made, Written written)
    {
        var paths = NewServer(root, "finish-fails", out var protector);
        var log = new StateImportChecks.Lines();
        Directory.CreateDirectory(paths.Tls);
        File.WriteAllText(paths.TlsKey, "the old key");
        File.WriteAllText(paths.State + "-journal", "the old store's journal");
        await ServerRestore.StageAsync(paths, protector, new RestorePlan(1, written.Name, Password, [], DateTimeOffset.UtcNow));
        // Held open without sharing, the old key cannot be replaced (Windows): the first move fails.
        using (new FileStream(paths.TlsKey, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Check(await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add) is RestoreStart.Refused { Reason: RestoreRefusal.Unfinished }, "a failed move was not refused");
            Check(ServerRestore.Pending(paths) == PendingRestore.MovesUnfinished && log.Count("^server restore failed type=RestoreUnfinishedException$") == 1 && log.Count("^server restore unfinished type=\\w+ action=refuse_to_open$") == 1, "a failed move ended the plan");
            var staged = RestoreStaging.Folders(paths).SelectMany(Directory.GetFiles).ToList();
            Check(staged.Count > 5 && staged.All(file => !File.ReadAllText(file).Contains("PRIVATE KEY", StringComparison.Ordinal)), "a secret was staged unsealed");
            Check(File.Exists(paths.State + "-journal") && ServerRestore.LastOutcome(paths) is null, "the old store's journal went before its store moved");
            Check(!ServerRestore.CancelPending(paths), "moves that began were called off");
        }
        // The next start finishes, and the old journal goes with the store it belonged to.
        Check(Opened(await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add))?.Outcome == RestoreOutcomes.Restored && ServerRestore.Pending(paths) == PendingRestore.None);
        Check(File.ReadAllText(paths.TlsKey).Contains("PRIVATE KEY", StringComparison.Ordinal) && !File.Exists(paths.State + "-journal")
            && (await new SqlitePrivateStateStore(paths.State, protector).KeysAsync("labels:")).Count == 1);
        // A reset stopped part way keeps its plan, so the next start resets again; refused while an account it signs
        // out is signed in again.
        var reset = NewServer(root, "reset-fails", out var resetProtector);
        Directory.CreateDirectory(Path.Combine(reset.Keys, "Messenger"));
        File.WriteAllText(Path.Combine(reset.Keys, "Messenger", "e2ee.db"), "device");
        await ServerRestore.StageResetAsync(reset);
        Check(Opened(await ServerRestore.StartAsync(reset, resetProtector, null, () => true, log.Add, signedInForReset: () => true))?.Outcome == RestoreOutcomes.ResetInUse
            && ServerRestore.Pending(reset) == PendingRestore.None && Directory.Exists(Path.Combine(reset.Keys, "Messenger")), "a reset ran with an account signed in");
        await ServerRestore.StageResetAsync(reset);
        using (new FileStream(Path.Combine(reset.Keys, "Messenger", "e2ee.db"), FileMode.Open, FileAccess.Read, FileShare.None))
            Check(await ServerRestore.StartAsync(reset, resetProtector, null, () => true, log.Add) is RestoreStart.Refused { Reason: RestoreRefusal.Unfinished }
                && ServerRestore.Pending(reset) == PendingRestore.ResetWaiting, "a reset that stopped lost its plan");
        Check(Opened(await ServerRestore.StartAsync(reset, resetProtector, null, () => true, log.Add))?.Outcome == RestoreOutcomes.Reset && ServerRestore.Pending(reset) == PendingRestore.None
            && !Directory.Exists(Path.Combine(reset.Keys, "Messenger")));
        // Called off before the next start: nothing happens.
        await ServerRestore.StageResetAsync(reset);
        Check(ServerRestore.CancelPending(reset) && ServerRestore.Pending(reset) == PendingRestore.None && await ServerRestore.StartAsync(reset, resetProtector, null, () => false, log.Add) is RestoreStart.Open { Outcome: null });
        Console.WriteLine("PASS A move that fails after the list of moves is written is thrown with the list and the sealed staged files kept, and the next start finishes it (an old journal going only with its store); a reset keeps its plan until it is done, is refused with an account signed in again, and can be called off");
    }

    // Anything that fails before the list of moves is written ends the plan as failed, said once; it is never tried
    // again at every start.
    private static async Task BuildThatFailsAsync(string root, Made made, Written written)
    {
        var paths = NewServer(root, "build-fails", out var protector);
        var log = new StateImportChecks.Lines();
        await ServerRestore.StageAsync(paths, protector, new RestorePlan(1, written.Name, Password, [], DateTimeOffset.UtcNow));
        // Where the staged files would go is a file: the build cannot begin.
        File.WriteAllText(Path.Combine(paths.Restore, "staged"), "in the way");
        Check(Opened(await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add))?.Outcome == RestoreOutcomes.Failed && ServerRestore.Pending(paths) == PendingRestore.None
            && log.Count("^server restore failed type=\\w+$") == 1);
        Check(await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add) is RestoreStart.Open { Outcome: null } && !File.Exists(paths.Devices));
        Check(ServerRestore.LastOutcome(paths)?.Outcome == RestoreOutcomes.Failed);
        Console.WriteLine("PASS A restore that fails before its list of moves ends as failed with nothing changed, and is not tried again at the next start");
    }

    // What waits is read from the journal's files alone, in the order a start takes them, so the hosts, the page and
    // the sweep of prepared copies agree on one answer.
    private static async Task JournalAsync(string root, Made made, Written written)
    {
        var paths = NewServer(root, "journal", out var protector);
        var log = new StateImportChecks.Lines();
        var downloads = Directory.CreateDirectory(Path.Combine(paths.Restore, "downloads")).FullName;
        var old = Path.Combine(downloads, Guid.NewGuid().ToString("N") + ".msgbackup");
        File.WriteAllText(old, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        File.WriteAllText(Path.Combine(downloads, Guid.NewGuid().ToString("N") + ".msgbackup"), "");
        Check(ServerRestore.Pending(paths) == PendingRestore.None && ServerRestore.StalePrepared(paths, DateTime.UtcNow, TimeSpan.FromDays(1)) is [var stale]
            && stale == Path.GetFileName(old), "a prepared copy a day old was kept with nothing chosen, or a new one taken");
        await ServerRestore.StageAsync(paths, protector, new RestorePlan(1, written.Name, Password, [], DateTimeOffset.UtcNow, Path.GetFileName(old)));
        Check(ServerRestore.Pending(paths) == PendingRestore.PlanWaiting && ServerRestore.StalePrepared(paths, DateTime.UtcNow, TimeSpan.FromDays(1)).Count == 0,
            "a prepared copy a plan may name was taken as stale");
        // A reset chosen beside the restore outranks it, and the copy stays: a reset refused leaves the restore to go
        // at a later start.
        await ServerRestore.StageResetAsync(paths);
        Check(ServerRestore.Pending(paths) == PendingRestore.ResetWaiting && ServerRestore.StalePrepared(paths, DateTime.UtcNow, TimeSpan.FromDays(1)).Count == 0);
        Check(Opened(await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add, signedInForReset: () => true))?.Outcome == RestoreOutcomes.ResetInUse
            && ServerRestore.Pending(paths) == PendingRestore.PlanWaiting && File.Exists(old), "a refused reset took the restore beside it");
        Check(ServerRestore.CancelPending(paths) && ServerRestore.Pending(paths) == PendingRestore.None);
        // A rerun's mark alone, with no plan or list beside it (no path leaves one), still keeps the server shut,
        // waiting for its backup, and is never called off.
        File.WriteAllText(Path.Combine(paths.Restore, "rerun"), "rerun");
        Check(ServerRestore.Pending(paths) == PendingRestore.WaitsForBackup && !ServerRestore.CancelPending(paths)
            && await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add) is RestoreStart.Refused { Reason: RestoreRefusal.BackupUnreachable },
            "a rerun's mark alone let the server open");
        // A reset chosen beside a rerun (a PC's server that stopped waiting for the window's restore) is not called off
        // with the plan the rerun needs, and a reset that stops there still says the backup is wanted.
        await ServerRestore.StageAsync(paths, protector, new RestorePlan(1, written.Name, Password, [], DateTimeOffset.UtcNow));
        await ServerRestore.StageResetAsync(paths);
        Check(ServerRestore.Pending(paths) == PendingRestore.ResetWaiting && !ServerRestore.CancelPending(paths) && File.Exists(Path.Combine(paths.Restore, "plan.protected"))
            && File.Exists(Path.Combine(paths.Restore, "reset.plan")), "a reset beside a rerun was called off with the rerun's plan");
        Directory.CreateDirectory(Path.Combine(paths.Keys, "Messenger"));
        File.WriteAllText(Path.Combine(paths.Keys, "Messenger", "e2ee.db"), "device");
        using (new FileStream(Path.Combine(paths.Keys, "Messenger", "e2ee.db"), FileMode.Open, FileAccess.Read, FileShare.None))
            Check(await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, log.Add) is RestoreStart.Refused { Reason: RestoreRefusal.BackupUnreachable }
                && ServerRestore.Pending(paths) == PendingRestore.ResetWaiting, "a reset that stopped beside a rerun lost why the server waits");
        Console.WriteLine("PASS What waits for a start reads from the restore's files alone: a reset outranks a restore beside it, a prepared copy stays while a restore is chosen, a rerun's mark alone keeps the server shut, and a reset beside it is neither called off with its plan nor hides why");
    }

    // Stop ends a backup started by hand, leaving no file, and the server waits for it before a restore or a reset; the
    // archive and the photos are read from copies, which go.
    private static async Task StopsAManualBackupAsync(string root)
    {
        var made = await MakeServerAsync(root, "stop");
        var messenger = new Blocking();
        var service = new ServerBackupService(made.Paths, made.Protector, made.Folder, messenger, "9.9.9", _ => { });
        await service.SetPasswordAsync(Password);
        // Starts sent together, each on its own thread: the slot is taken before the answer, so one is Started and the
        // rest are told busy, never Started for a backup that then finds the slot taken and does nothing.
        var answers = new ServerBackupStarted[8];
        using (var together = new Barrier(answers.Length))
        {
            var threads = Enumerable.Range(0, answers.Length).Select(i => new Thread(() => { together.SignalAndWait(); answers[i] = service.RunAsync().GetAwaiter().GetResult(); })).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();
        }
        Check(answers.Count(answer => answer.Started) == 1 && answers.Where(answer => !answer.Started).All(answer => answer == new ServerBackupStarted(false, ServerBackupFailures.Busy)),
            "starts sent together were not one Started and the rest busy");
        await messenger.Entered.Task.WaitAsync(Patience);
        Check(!await service.IdleAsync(TimeSpan.FromMilliseconds(50)), "a running backup read as idle");
        service.Stop();
        Check(await service.IdleAsync(Patience), "a stopped backup kept running");
        Check(!Directory.EnumerateFiles(made.Folder).Any(), "a stopped backup left a file");
        Check(!Directory.Exists(made.Paths.Snapshots) || !Directory.EnumerateFileSystemEntries(made.Paths.Snapshots).Any(), "a store's copy was left behind");
        Console.WriteLine("PASS A second start while a backup started by hand runs is told busy; stopping the server ends that backup and waits for it, leaving no file and no copy of a store behind");
    }

    // Messenger whose export waits until it is cancelled: a backup in progress.
    private sealed class Blocking : IServerBackupMessenger
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Saved => true;
        public bool Connected => true;
        public string? AccountKey => Account;
        public async Task<MessengerHistoryPage> ExportPageAsync(string? cursor, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
        public Task EndExportAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<MessengerHistoryImport> ImportPageAsync(JsonElement page, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public void Imported() { }
    }

    // Keys lost with the data intact is refused (key_missing) and nothing is replaced; emptied, the folder starts a new
    // server that takes the restore. Data lost with the keys intact starts with the old keys and certificate, and the
    // restore takes it from there.
    private static async Task KeysAndDataLostAsync(string root, Made made, Written written)
    {
        var data = Path.Combine(root, "keys-lost", "data");
        var keys = Path.Combine(root, "keys-lost", "keys");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(keys);
        File.WriteAllText(Path.Combine(data, "state.db"), "sealed with a key that is gone");
        Check(MessageLink.Server.Linux.LinuxServerKeys.Prepare(data, keys, _ => { }) is { Keys: null, Refusal: "key_missing" } && !File.Exists(Path.Combine(keys, "state.key")));
        File.Delete(Path.Combine(data, "state.db"));
        var (fresh, refusal) = MessageLink.Server.Linux.LinuxServerKeys.Prepare(data, keys, _ => { });
        Check(fresh is not null && refusal is null);
        var paths = new ServerBackupPaths(data, keys);
        var protector = new FileKeyStateProtector(fresh!.StateKey);
        await ServerRestore.StageAsync(paths, protector, new RestorePlan(1, written.Name, Password, [], DateTimeOffset.UtcNow));
        Check(Opened(await ServerRestore.StartAsync(paths, protector, made.Folder, () => false, _ => { }))?.Outcome == RestoreOutcomes.Restored);
        Check(MessageLink.Server.Linux.LinuxServerKeys.Prepare(data, keys, _ => { }).Keys is not null, "the restored folders no longer meet their keys");
        Check((await DeviceRegistry.LoadAsync(data, protector, TimeProvider.System, _ => { }, keys)).Count == 2);
        // Data lost, keys intact: the old keys open a new data folder, and the old certificate is still there before
        // any restore.
        var kept = Path.Combine(root, "data-lost");
        Directory.CreateDirectory(Path.Combine(kept, "data"));
        Directory.CreateDirectory(Path.Combine(kept, "keys"));
        foreach (var file in new[] { "state.key", "messenger-helper.key", "key.id" })
            if (File.Exists(Path.Combine(keys, file))) File.Copy(Path.Combine(keys, file), Path.Combine(kept, "keys", file));
        Check(MessageLink.Server.Linux.LinuxServerKeys.Prepare(Path.Combine(kept, "data"), Path.Combine(kept, "keys"), _ => { }).Keys is not null, "keys intact refused an empty data folder");
        Console.WriteLine("PASS Keys lost beside their data is refused with nothing replaced, and the emptied folder starts a server that takes the restore; data lost with the keys intact starts with the old keys");
    }

    // A PC's backup onto a server: no identity, its Messenger pages wait for Messenger, and its choices wait for a key
    // to file them under, then go in once.
    private static async Task PcBackupAsync(string root)
    {
        var folder = Path.Combine(root, "pc-backups");
        Directory.CreateDirectory(folder);
        var snapshot = new LocalStateSnapshot(LocalStateBackup.ProfileTag(NotificationIdentity.ProfileOf(LocalKey)!), [], [], [new ContactNameEntry(new string('C', 64) + ".name", null, "Synthetic Name")], null, 0);
        var written = PcBackupFixture.WriteFile(folder, "pc12", Password, snapshot, Pages());
        var (paths, protector, outcome, log) = await RestoreOntoAsync(root, "from-pc", folder, Path.GetFileName(written), Password);
        Check(outcome is { Outcome: RestoreOutcomes.Restored, Kind: "pc", MessengerPages: 3, PcRows: 1 } && !File.Exists(paths.Devices) && !File.Exists(paths.TlsCertificate), "a PC backup brought an identity");
        Check(PendingImports.Waiting(paths) == (3, true));
        var messenger = new Messenger { Key = Account };
        Check(await PendingImports.TryMessengerAsync(paths, protector, messenger, log.Add) == "imported" && messenger.ImportedPages.Count == 3);
        // Its choices wait while no account gives the server a key; then they go in, under that key, as a move's would.
        MoveBundle? taken = null;
        Task<(string, int, int, int)> Import(MoveBundle bundle, CancellationToken _) { taken = bundle; return Task.FromResult((StateImportStatuses.Done, bundle.Rows.Count, 0, 0)); }
        Check(await PendingImports.TryPcLocalAsync(paths, protector, _ => Task.FromResult<string?>(null), Import, log.Add) == "waiting" && taken is null);
        Check(await PendingImports.TryPcLocalAsync(paths, protector, _ => Task.FromResult<string?>(LocalKey), Import, log.Add) == "imported");
        Check(taken is { LocalKey: LocalKey } bundle && bundle.Rows.Single().Key == SharedCategories.ContactName + ":" + new string('C', 64) && bundle.Rows.Single().Value.GetString() == "Synthetic Name");
        Check(PendingImports.Waiting(paths) == (0, false) && !log.All.Any(line => line.Contains("Synthetic", StringComparison.Ordinal)));
        Console.WriteLine("PASS A PC's backup restores onto a server with no identity: its Messenger pages go in once Messenger is signed in, and its choices once the server has a key to file them under");
    }

    // Backups in the older format say the product's earlier name in their manifest and Messenger pages (here a made-up
    // one, oldname.*, which the same rule takes), and are not read: a server's and a PC's are refused as being in an
    // older format before anything is staged, and so is one whose manifest says today's name and whose Messenger pages
    // say the earlier one. Pages a restore staged under the old names are given up once Messenger refuses them as
    // retired, each batch said once; no other refusal gives pages up, and a removal cut short leaves nothing that is
    // read again.
    private static async Task EarlierNamesAsync(string root, Made made, Written written)
    {
        var folder = Path.Combine(root, "earlier-names");
        Directory.CreateDirectory(folder);
        var snapshot = new LocalStateSnapshot(LocalStateBackup.ProfileTag(NotificationIdentity.ProfileOf(LocalKey)!), [], [], [new ContactNameEntry(new string('C', 64) + ".name", null, "Synthetic Name")], null, 0);
        var pc = PcBackupFixture.WriteFile(Directory.CreateDirectory(Path.Combine(root, "earlier-pc-new")).FullName, "pc34", Password, snapshot, Pages());
        var pcName = Path.GetFileName(pc);
        var number = 0;
        foreach (var (source, name) in new[] { (Path.Combine(made.Folder, written.Name), written.Name), (pc, pcName) })
            foreach (var pagesOnly in new[] { false, true })
            {
                var target = (pagesOnly ? "pages-" : "all-") + name;
                Check(EarlierNamed(source, Path.Combine(folder, target), pagesOnly) == (pagesOnly ? 3 : 4), "the backup was not given the earlier names");
                BackupFileFailure? refused = null;
                try { ServerRestore.Preview(Path.Combine(folder, target), Password); }
                catch (BackupFileException failure) { refused = failure.Failure; }
                Check(refused == BackupFileFailure.Retired, $"{target} was not refused by the preview as in an older format");
                var (paths, _, outcome, _) = await RestoreOntoAsync(root, "earlier-" + number++, folder, target, Password);
                Check(outcome?.Outcome == RestoreOutcomes.Retired && ServerRestore.Pending(paths) == PendingRestore.None && PendingImports.Waiting(paths) == (0, false) && !File.Exists(paths.Devices),
                    $"{target} was restored, or not refused as in an older format");
            }
        // The server's own check of its latest backup says so too, and the page words each case, none of them as a
        // wrong password or damage.
        var checkFolder = Directory.CreateDirectory(Path.Combine(root, "earlier-check")).FullName;
        EarlierNamed(Path.Combine(made.Folder, written.Name), Path.Combine(checkFolder, written.Name), pagesOnly: false);
        Check(BackupReadBack.Run(checkFolder, written.Service.Settings.Install!, written.Name, Password, default).Outcome == BackupCheckOutcome.Retired, "the server's check did not say the backup is in an older format");
        Check(MessageLink.Server.Network.ServerPage.ReadWords(BackupFileFailure.Retired) == "This backup was made in an older format. Choose a newer backup."
            && MessageLink.Server.Network.ServerPage.OutcomeWords(new RestoreOutcome(RestoreOutcomes.Retired, null, DateTimeOffset.UtcNow)) == "The restore didn't run: the backup was made in an older format. Choose a newer backup."
            && MessageLink.Server.Network.ServerPage.CheckWords("retired") == "The latest backup was made in an older format. The next backup replaces it.", "an older format was not worded as such");

        // A newer backup supersedes a problem the check found in the one before: an older format found, then Back up
        // now, does not say the new backup is in it.
        var superseded = await MakeServerAsync(root, "earlier-superseded");
        var service = new ServerBackupService(superseded.Paths, superseded.Protector, superseded.Folder, new Messenger(), "9.9.9", _ => { });
        await service.SetPasswordAsync(Password);
        Check((await service.BackUpNowAsync()).Succeeded && service.Settings.LastName is not null, "the backup was not written");
        var firstPath = Path.Combine(superseded.Folder, service.Settings.LastName!);
        EarlierNamed(firstPath, firstPath + ".earlier", pagesOnly: false);
        File.Move(firstPath + ".earlier", firstPath, overwrite: true);
        Check(await service.CheckNowAsync() == "retired" && service.Status().Check == "retired", "the check did not find the older format");
        Check((await service.BackUpNowAsync()).Succeeded && service.Status() is { Check: null, CheckedAt: null }, "a newer backup still said the latest backup is in an older format");

        // Staged under the old names: the PC backup's pages, as a restore left them. Refused for good, the batch is
        // marked so and kept whole, and is not tried again or counted as waiting; two servers, each saying so once.
        foreach (var server in new[] { "earlier-staged-a", "earlier-staged-b" })
        {
            var (staged, protector, stagedOutcome, log) = await RestoreOntoAsync(root, server, Path.GetDirectoryName(pc)!, pcName, Password);
            Check(stagedOutcome is { Outcome: RestoreOutcomes.Restored, MessengerPages: 3 } && PendingImports.Waiting(staged) == (3, true));
            await RewritePagesAsync(staged, protector, text => text.Replace("\"messagelink.messenger.history\"", "\"oldname.messenger.history\"", StringComparison.Ordinal));
            var messenger = new Messenger { Key = Account };
            Check(await PendingImports.TryMessengerAsync(staged, protector, messenger, log.Add) == "refused" && messenger.ImportedPages.Count == 0, "pages with the earlier name were not refused");
            Check(PendingImports.Waiting(staged) == (0, true) && await PendingImports.TryMessengerAsync(staged, protector, messenger, log.Add) == "refused" && messenger.ImportedPages.Count == 0,
                "refused pages were tried again or still counted as waiting");
            Check(log.Count("^server restore pending kind=messenger outcome=refused reason=backup_retired pages=0$") == 1 && log.Count("outcome=refused") == 1, "the refusal was not said once");
            Check(File.Exists(PendingImports.MessengerAccountPath(staged)) && Enumerable.Range(0, 3).All(page => File.Exists(PendingImports.MessengerPagePath(staged, page)))
                && JsonSerializer.Deserialize<PendingImports.MessengerRefused>(File.ReadAllBytes(PendingImports.MessengerRefusedPath(staged))) is { Outcome: "backup_retired" },
                "a refused batch lost a file, or was not marked");
        }

        // Any other lasting refusal is kept the same way: a page today's format does not take (here, one that does not
        // say what follows it), after a page that went in.
        var (kept, keptProtector, keptOutcome, keptLog) = await RestoreOntoAsync(root, "earlier-malformed", Path.GetDirectoryName(pc)!, pcName, Password);
        Check(keptOutcome is { Outcome: RestoreOutcomes.Restored, MessengerPages: 3 });
        await RewritePagesAsync(kept, keptProtector, text => text.Replace(",\"next\":\"e1.2.0\"", "", StringComparison.Ordinal));
        var tried = new Messenger { Key = Account };
        Check(await PendingImports.TryMessengerAsync(kept, keptProtector, tried, keptLog.Add) == "refused" && tried.ImportedPages.Count == 1, "a malformed page was not refused");
        Check(keptLog.Count("^server restore pending kind=messenger outcome=refused reason=backup_unsupported pages=1$") == 1);
        Check(PendingImports.Waiting(kept) == (0, true) && Enumerable.Range(0, 3).All(page => File.Exists(PendingImports.MessengerPagePath(kept, page))), "a malformed page cost its batch a file");
        // A failure that may pass (here, a page file that went missing) is no refusal: the batch is tried again.
        var (retried, retriedProtector, _, retriedLog) = await RestoreOntoAsync(root, "earlier-retried", Path.GetDirectoryName(pc)!, pcName, Password);
        File.Delete(PendingImports.MessengerPagePath(retried, 2));
        Check(await PendingImports.TryMessengerAsync(retried, retriedProtector, new Messenger { Key = Account }, retriedLog.Add) == "failed" && PendingImports.Waiting(retried) == (3, true)
            && !File.Exists(PendingImports.MessengerRefusedPath(retried)), "a failure that may pass marked the batch refused");
        Console.WriteLine("PASS A server's and a PC's backup in an older format, its manifest or only its Messenger pages, are refused as such before anything is staged, and a newer backup clears the check that found one; Messenger pages staged under the earlier name, or refused for good otherwise, are marked refused, kept whole, said once and never tried again, while a failure that may pass is retried");
    }

    // Each staged Messenger page, unsealed, changed by `change` and sealed again, as a restore made by an earlier build
    // would have left it; page 1 must change.
    private static async Task RewritePagesAsync(ServerBackupPaths paths, IStateProtector protector, Func<string, string> change)
    {
        for (var number = 0; number < 3; number++)
        {
            var path = PendingImports.MessengerPagePath(paths, number);
            var text = Encoding.UTF8.GetString(await protector.UnprotectAsync(File.ReadAllBytes(path)));
            var changed = change(text);
            Check(changed != text || number != 1, "the staged page did not change");
            File.WriteAllBytes(path, await protector.ProtectAsync(Encoding.UTF8.GetBytes(changed)));
        }
    }

    // A backup with the older names of its formats (only its Messenger pages', with `pagesOnly`), entry for entry in
    // the same order and sealed again under the same password. Returns how many entries changed.
    private static int EarlierNamed(string source, string target, bool pagesOnly)
    {
        var (from, to) = pagesOnly ? ("\"format\":\"messagelink.messenger.history\"", "\"format\":\"oldname.messenger.history\"") : ("\"format\":\"messagelink.", "\"format\":\"oldname.");
        using var plain = new MemoryStream();
        using (var file = File.OpenRead(source))
        using (var reader = BackupFile.Open(file, Password))
            reader.CopyTo(plain);
        plain.Position = 0;
        var changed = 0;
        using (var zip = new System.IO.Compression.ZipArchive(plain, System.IO.Compression.ZipArchiveMode.Update, leaveOpen: true))
            foreach (var entry in zip.Entries)
            {
                using var stream = entry.Open();
                var text = new StreamReader(stream, Encoding.UTF8, leaveOpen: true).ReadToEnd();
                if (!text.Contains(from, StringComparison.Ordinal)) continue;
                changed++;
                stream.SetLength(0);
                stream.Write(Encoding.UTF8.GetBytes(text.Replace(from, to, StringComparison.Ordinal)));
            }
        using var output = File.Create(target);
        using var sealedPayload = BackupFile.Create(output, Password);
        sealedPayload.Write(plain.ToArray());
        sealedPayload.Complete();
        return changed;
    }

    // Reset server: everything in the data folder goes but the log, the lease and the keys' id; in the keys folder the
    // keys and the devices' generation stay.
    private static async Task ResetAsync(string root)
    {
        var made = await MakeServerAsync(root, "reset");
        var paths = made.Paths;
        File.WriteAllText(Path.Combine(paths.Data, "server.log"), "log");
        File.WriteAllText(Path.Combine(paths.Data, "key.id"), "id");
        Directory.CreateDirectory(Path.Combine(paths.Data, "Messenger"));
        File.WriteAllText(Path.Combine(paths.Data, "Messenger", "session.protected"), "a sign-in");
        Directory.CreateDirectory(Path.Combine(paths.Keys, "Messenger", "accounts"));
        Directory.CreateDirectory(Path.Combine(paths.Keys, "Tailnet"));
        File.WriteAllText(Path.Combine(paths.Keys, TailscaleAdmin.FileName), "a credential that can change the owner's machines");
        await ServerRestore.StageResetAsync(paths);
        var log = new StateImportChecks.Lines();
        Check(Opened(await ServerRestore.StartAsync(paths, made.Protector, made.Folder, () => true, log.Add, keep: new HashSet<string> { "server.log" }))?.Outcome == RestoreOutcomes.Reset);
        Check(Directory.EnumerateFileSystemEntries(paths.Data).Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(["Restore", "key.id", "server.log"]), "the reset kept data: " + string.Join(",", Directory.EnumerateFileSystemEntries(paths.Data).Select(Path.GetFileName)));
        Check(File.Exists(Path.Combine(paths.Keys, "state.key")) && File.Exists(paths.DevicesGeneration) && Directory.Exists(Path.Combine(paths.Keys, "Tailnet"))
            && !Directory.Exists(Path.Combine(paths.Keys, "Messenger")) && !Directory.Exists(paths.Tls) && !File.Exists(paths.JoinPause) && !Directory.Exists(paths.PushProject));
        Check(!File.Exists(Path.Combine(paths.Keys, TailscaleAdmin.FileName)), "reset left the Tailscale admin credential on the hardware");
        Check(ServerRestore.LastOutcome(paths)?.Outcome == RestoreOutcomes.Reset && log.Count("^server reset applied removed=\\d+$") == 1);
        // The devices' generation survives, so the old list put back is still refused, and a restore after it numbers
        // past it.
        Check((await DeviceRegistry.LoadAsync(paths.Data, made.Protector, TimeProvider.System, _ => { }, paths.Keys)).Count == 0);
        Console.WriteLine("PASS Reset server keeps nothing it held (stores, sign-ins, devices, certificate, Messenger's helper store, Firebase files) but the keys, their id, the devices' generation, the tailnet door and the log");
    }

    // A PC's own server shares its root with the window, its keys inside it (Server\Keys): a reset there is a fresh
    // install that keeps the keys, the tailnet door's identity, the move marker that lets the server open the root, a
    // backup folder inside it, and the logs. A root switched to a server elsewhere is never touched.
    private static async Task PcResetAsync(string root)
    {
        var data = Path.Combine(root, "pc-reset");
        var paths = PcServerRestore.Paths(data);
        void Write(params string[] parts) { var file = Path.Combine([data, .. parts]); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, "x"); }
        Write("Server", "Keys", "page-password.protected");
        Write("Server", "Keys", "devices.generation");
        Write("Server", "Keys", "tls", "server.pfx");
        Write("Server", "Keys", "Messenger", "device.db");
        Write("Server", "history.db");
        Write("Server", "client.token");
        Write("Tailnet", "tailscaled.state");
        Write("app.log");
        Write("server.log");
        Write("app-preferences.json");
        Write("media.db");
        Write("devices.json");
        Write("GoogleMessages", "session.protected");
        Write("JumpListIcons", "icon.png");
        Write("My backups", "server-backup.mlbackup");
        Write("Server", "Old backups", "pc-backup.mlbackup");
        Directory.CreateDirectory(paths.Backup);
        File.WriteAllText(Path.Combine(paths.Backup, "folder.txt"), Path.Combine(data, "My backups"));
        // Switched to a server elsewhere: a plan left behind changes nothing.
        MoveMarker.Write(data, new MoveMark(MoveState.Moved, Id: "pc", Server: Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))));
        await ServerRestore.StageResetAsync(paths);
        Check(PcServerRestore.Apply(data, new ProtocolTransportChecks.ClientProtector(), _ => { }) is RestoreStart.Open && PcServerRestore.Pending(data) && File.Exists(Path.Combine(data, "media.db")),
            "a reset was applied to a PC that uses a server elsewhere");
        ServerRestore.CancelPending(paths);
        MoveMarker.Write(data, new MoveMark(MoveState.Moved, Id: "pc", Server: MoveMarker.LocalServer));
        Check(PcServerRestore.Apply(data, new ProtocolTransportChecks.ClientProtector(), _ => { }) is RestoreStart.Open && !PcServerRestore.Pending(data), "a PC root with nothing waiting was changed");
        Check(File.Exists(Path.Combine(data, "media.db")), "nothing waited, and something went");
        await ServerRestore.StageResetAsync(paths);
        var log = new StateImportChecks.Lines();
        Check(PcServerRestore.Pending(data) && PcServerRestore.Apply(data, new ProtocolTransportChecks.ClientProtector(), log.Add) is RestoreStart.Open && !PcServerRestore.Pending(data), "the PC's reset did not apply");
        string Names(params string[] parts) => string.Join(",", Directory.EnumerateFileSystemEntries(Path.Combine([data, .. parts])).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Check(Names() == "My backups,Restore,Server,Tailnet,app.log,server.log", "the PC's reset kept: " + Names());
        Check(Names("Server") == $"Keys,{MoveMarker.FileName}" && Names("Server", "Keys") == "devices.generation,page-password.protected", "the PC's reset kept in Server: " + Names("Server") + " / " + Names("Server", "Keys"));
        // The server may still open the root it reset: its move marker is where MoveMarker reads it.
        Check(MoveMarker.ServerMayOpen(data), "the PC's reset took the marker that lets its server open the root");
        Check(File.Exists(Path.Combine(data, "My backups", "server-backup.mlbackup")) && File.Exists(Path.Combine(data, "Tailnet", "tailscaled.state"))
            && ServerRestore.LastOutcome(paths)?.Outcome == RestoreOutcomes.Reset && log.Count(@"^server reset applied removed=\d+$") == 1);
        Console.WriteLine("PASS Reset server on a PC applies at its next start and clears the whole data folder but the keys, the tailnet door, the move marker, a backup folder inside it and the logs, and never on a PC that uses a server elsewhere");
    }

    // Five kept under the server's tag, and the newest holding each Messenger account's history never pruned.
    private static async Task PruneAsync(string root)
    {
        var paths = NewServer(root, "prune", out var protector);
        var folder = Path.Combine(root, "prune", "backups");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Messages backup 2020-01-01 0000 zz99.msgbackup"), "another install's");
        var messenger = new Messenger();
        var service = new ServerBackupService(paths, protector, folder, messenger, "9.9.9", _ => { });
        await service.SetPasswordAsync(Password);
        Check((await service.BackUpNowAsync()).Succeeded);
        var withHistory = service.Settings.LastName!;
        messenger.Connected = false;
        var lastComplete = service.Settings.LastSuccess;
        for (var i = 0; i < 6; i++) Check(await service.BackUpNowAsync() is { Succeeded: false, Failure: "messenger", Bytes: > 0 } && service.Settings.LastSuccess == lastComplete);
        var ours = Directory.GetFiles(folder).Select(Path.GetFileName).Where(name => BackupFolder.IsOwnBackupName(name, service.Settings.Install!)).ToList();
        Check(ours.Count == 6 && ours.Contains(withHistory) && File.Exists(Path.Combine(folder, "Messages backup 2020-01-01 0000 zz99.msgbackup")), "pruning kept the wrong files");
        Check(service.Settings.MessengerKept?[Account] == withHistory && service.Status().Kept == 6);
        messenger.Connected = true;
        Check((await service.BackUpNowAsync()).Succeeded);
        // A filename can reuse a pruned copy-number gap within the minute; the new file stays protected even outside
        // the newest five names.
        Check(service.Status().Kept <= BackupFolder.Keep + 1 && !File.Exists(Path.Combine(folder, withHistory)) && service.Settings.LastCompleteName == service.Settings.LastName, "complete retention failed");
        Console.WriteLine("PASS Partial server backups keep bounded recent copies plus last-complete anchors; a complete backup resumes normal retention under its own tag");
    }

    // A share's pruning: a file the share refuses is passed over and the older ones still go; once it stops answering
    // (SMBLibrary throws InvalidOperationException after a dropped session) the rest are passed over without asking it
    // again, and nothing escapes to fail the backup the share already holds.
    private static void SharePrune()
    {
        const string install = "ab12";
        var listing = Enumerable.Range(1, 9).Select(day => $"Message Link backup 2026-10-{day:D2} 0900 {install}.msgbackup").ToArray();
        // Held open by another program on a share that answers: passed over, and the older ones still go.
        var held = BackupFolder.Prune(listing, install, ShareBackupLocation.WhileAnswering(name =>
        {
            if (name == listing[3]) throw SmbBackupDestination.Refusal(SMBLibrary.NTStatus.STATUS_SHARING_VIOLATION);
        }));
        Check(held is { Failed: 1 } && held.Removed.SequenceEqual(new[] { listing[2], listing[1], listing[0] }), "a file held open on the share stopped the older ones");
        var asked = 0;
        var dropped = BackupFolder.Prune(listing, install, ShareBackupLocation.WhileAnswering(_ => { asked++; throw new InvalidOperationException(); }));
        Check(dropped is { Failed: 4, Removed.Count: 0 } && asked == 1, "a share that stopped answering was asked again");
        Console.WriteLine("PASS A share's pruning passes over a file the share refuses, and once the share stops answering stops asking it, without failing the backup");
    }

    // A check's result is recorded while the check still holds the work slot: a location chosen as the result lands is
    // told busy, so the result is never credited to a location it did not read.
    private static async Task CheckRecordedInSlotAsync(string root)
    {
        var paths = NewServer(root, "check-slot", out var protector);
        var folder = Path.Combine(root, "check-slot", "backups");
        var elsewhere = Path.Combine(root, "check-slot", "elsewhere");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(elsewhere);
        var service = new ServerBackupService(paths, protector, folder, new Messenger(), "9.9.9", _ => { });
        await service.SetPasswordAsync(Password);
        Check((await service.BackUpNowAsync()).Succeeded);
        string? chosen = null;
        service.Changed += status => { if (status.Check is not null && chosen is null) chosen = service.ChooseFolder(elsewhere); };
        Check(await service.CheckNowAsync() == "ok");
        Check(chosen == "busy" && service.Folder == folder && service.Status().Check == "ok", "a location was chosen while the check's result was recorded");
        Console.WriteLine("PASS A backup check's result is recorded while the check holds the work slot, so a location chosen meanwhile is told busy");
    }

    // A new backup password takes 12 characters; a saved one of 8 to 11 still seals the server's backups, and
    // they open with it.
    private static async Task ShortSavedPasswordAsync(string root)
    {
        var paths = NewServer(root, "short-saved", out var protector);
        var folder = Path.Combine(root, "short-saved", "backups");
        Directory.CreateDirectory(folder);
        var service = new ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { });
        Check(await Throws(() => service.SetPasswordAsync("eleven char")) && !service.HasPassword, "an 11-character password was taken");
        await service.SetPasswordAsync("twelve chars");
        const string saved = "eight ch";
        Directory.CreateDirectory(paths.Backup);
        await File.WriteAllBytesAsync(paths.BackupPassword, await protector.ProtectAsync(Encoding.UTF8.GetBytes(saved)));
        service = new ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { });
        Check((await service.BackUpNowAsync()).Succeeded && service.Settings.LastName is { } name && await service.CheckNowAsync() == "ok", "a saved 8-character password no longer backs up");
        Check(ServerRestore.Preview(Path.Combine(folder, service.Settings.LastName!), saved).Kind == "server", "a backup sealed with a saved 8-character password does not open");
        Console.WriteLine("PASS A new backup password takes 12 characters, and one saved before with 8 still backs up and opens its backups");
    }

    // A backup whose first status raise throws (a saved folder Windows can't list, an embedded NUL) still lets the work
    // slot go: held, it would leave every backup, check, restore and location choice busy until a restart.
    private static async Task FirstRaiseInSlotAsync(string root)
    {
        var paths = NewServer(root, "first-raise", out var protector);
        Directory.CreateDirectory(paths.Backup);
        File.WriteAllText(paths.BackupSettings, JsonSerializer.Serialize(new MessageLink.App.Services.Backup.BackupSettings(Enabled: true) with { Install = BackupFolder.NewInstallTag() }));
        await new ServerBackupService(paths, protector, null, null, "9.9.9", _ => { }).SetPasswordAsync(Password);
        var service = new ServerBackupService(paths, protector, Path.Combine(root, "first-raise", "bad\0folder"), null, "9.9.9", _ => { });
        Check((await service.RunAsync()).Started, "the backup did not start");
        Check(await service.IdleAsync(TimeSpan.FromSeconds(2)), "a backup whose first status raise threw kept the work slot");
        Check(service.Status().State == ServerBackupStates.Failing, "a folder that can't be listed did not show as failing");
        Console.WriteLine("PASS A backup into a folder that can't be listed fails and lets the work slot go, and the status still reads");
    }

    // The status words, the signal raised on each change, two days without a good backup told once, and a folder that
    // is not there never made.
    private static async Task StatusAndScheduleAsync(string root)
    {
        var paths = NewServer(root, "schedule", out var protector);
        Check(new ServerBackupService(paths, protector, null, null, "9.9.9", _ => { }).Status().State == ServerBackupStates.NoFolder);
        var missing = Path.Combine(root, "schedule", "not-mapped");
        var service = new ServerBackupService(paths, protector, missing, null, "9.9.9", _ => { }) { FirstCheck = TimeSpan.Zero, Poll = TimeSpan.FromMilliseconds(50) };
        var changes = new List<ServerBackupStatus>();
        service.Changed += status => { lock (changes) changes.Add(status); };
        Check(await service.RunAsync() == new ServerBackupStarted(false, ServerBackupFailures.NoPassword));
        await service.SetPasswordAsync(Password);
        Check(await Throws(() => service.SetPasswordAsync("short")));
        // Backdated: set three days ago and never a good backup since. The folder is missing, so each try fails and the
        // server stays stale. A legacy raw password exercises migration too; new protected passwords carry their own
        // authoritative change time.
        await File.WriteAllBytesAsync(paths.BackupPassword, await protector.ProtectAsync(Encoding.UTF8.GetBytes(Password)));
        File.WriteAllText(paths.BackupSettings, JsonSerializer.Serialize(service.Settings with { PasswordSetAt = DateTimeOffset.UtcNow.AddDays(-3), Folder = null }));
        service = new ServerBackupService(paths, protector, missing, null, "9.9.9", _ => { }) { FirstCheck = TimeSpan.Zero, Poll = TimeSpan.FromMilliseconds(50) };
        service.Changed += status => { lock (changes) changes.Add(status); };
        var told = 0;
        service.StaleNotice = _ => Task.FromResult(Interlocked.Increment(ref told) > 0);
        using var stop = new CancellationTokenSource();
        var schedule = service.RunScheduleAsync(stop.Token);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref told) == 0 && waited.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(20);
        await Task.Delay(200);
        stop.Cancel();
        await schedule;
        Check(told == 1, "two days without a backup was not told once");
        Check(service.Status() is { State: ServerBackupStates.Failing, Failure: ServerBackupFailures.Folder, Stale: true } && !Directory.Exists(missing), "a missing folder was made");
        lock (changes) Check(changes.Any(status => status.State == ServerBackupStates.Running) && changes.Any(status => status.State == ServerBackupStates.Failing));
        Console.WriteLine("PASS The backup's status says no folder, no password, on, running and failing in fixed words, each change is raised, a folder that is not mapped is never made, and two days without a good backup is told once");
    }

    // A device that joined after the backup asks the restored server with a token it does not know: refused with the
    // word, read by the client as "restored".
    private static async Task RestoredRefusalAsync()
    {
        await using var server = new NetworkRig.Server();
        await server.StartAsync();
        var mark = Path.Combine(server.Root, RestoredMark.FileName);
        var protector = new StateImportChecks.Protector();
        // The drill server's clock (NetworkRig.Clock), which its device list reads.
        var restoredAt = new DateTimeOffset(2026, 10, 9, 11, 0, 0, TimeSpan.Zero);
        await RestoredMark.WriteAsync(mark, protector, restoredAt, restoredAt.AddDays(-3));
        server.Host.Devices.Restored = await RestoredMark.LoadAsync(mark, protector);
        var unknown = RandomNumberGenerator.GetBytes(ClientToken.Length);
        var connect = NetworkEndpoint.Connector(server.Socket, server.Pin, _ => Task.FromResult<byte[]?>(unknown));
        Exception? refused = null;
        try { await connect(CancellationToken.None).WaitAsync(Patience); }
        catch (Exception failure) { refused = failure; }
        Check(refused is ServerRestoredException, "the client was not told the server was restored: " + refused?.GetType().Name + " " + string.Join(" | ", server.Lines.All.Where(line => line.Contains("refused", StringComparison.Ordinal))));
        Check(server.Lines.Count("^protocol connection refused reason=restored$") == 1);
        // Without the record, the same token is only refused.
        server.Host.Devices.Restored = null;
        refused = null;
        try { await connect(CancellationToken.None).WaitAsync(Patience); }
        catch (Exception failure) { refused = failure; }
        Check(refused is UnauthorizedAccessException and not ServerRestoredException);
        Console.WriteLine("PASS A restored server refuses a token it does not know with the word restored, which the client reads as \"This server was restored from an earlier backup. Ask to join again.\"");
    }

    // Protocol 26: the status to any device; Back up now and the password are the page's, refused to every device on a
    // server and served where the server has one user; nothing to a connection of 25.
    private static async Task ProtocolAsync()
    {
        var backup = new CountingBackup();
        await using var server = new NetworkRig.Server(extend: services => services with { Backup = backup });
        await server.StartAsync();
        var lines = new StateImportChecks.Lines();
        using var firstPc = new Scratch();
        using var first = ClientAt(firstPc, server, lines, ProtocolVersion.Current);
        await first.ConnectAsync().WaitAsync(Patience);
        using var secondPc = new Scratch();
        using var second = ClientAt(secondPc, server, lines, ProtocolVersion.Current);
        await second.ConnectAsync().WaitAsync(Patience);
        foreach (var client in new[] { first, second })
        {
            var proxy = new ServerBackupProxy(client);
            Check((await proxy.StatusAsync().WaitAsync(Patience)).State == ServerBackupStates.On, "a device could not read the status");
            Check(await Forbidden(() => proxy.RunAsync()) && await Forbidden(() => proxy.SetPasswordAsync(Password)), "a device managed the backup");
            Check(await Throws(() => proxy.SetPasswordAsync("short").WaitAsync(Patience)), "a short password was taken");
        }
        Check(backup.Runs == 0 && backup.Password != Password, "a refused call reached the port");
        Check(server.Lines.Count("^protocol server backup refused reason=on_page$") == 4, "no refusal lines");
        // The same methods where the host has one user: they reach the port.
        using (var alone = LoopbackProtocol.Start(new ProtocolServices(Backup: backup), "0.0.0-test"))
        {
            await alone.Client.ConnectAsync().WaitAsync(Patience);
            var proxy = new ServerBackupProxy(alone.Client);
            Check((await proxy.RunAsync().WaitAsync(Patience)).Started);
            await proxy.SetPasswordAsync(Password).WaitAsync(Patience);
            Check(backup.Password == Password && backup.Runs == 1);
            Check(await Throws(() => proxy.SetPasswordAsync("short").WaitAsync(Patience)) && backup.Password == Password, "a short password reached the port");
        }
        using var olderPc = new Scratch();
        using var older = ClientAt(olderPc, server, lines, ProtocolVersion.ServerBackup - 1);
        await older.ConnectAsync().WaitAsync(Patience);
        var old = new ServerBackupProxy(older);
        foreach (var call in new Func<Task>[] { () => old.StatusAsync(), () => old.RunAsync(), () => old.SetPasswordAsync(Password) })
        {
            var unsupported = false;
            try { await call().WaitAsync(Patience); }
            catch (NotSupportedException) { unsupported = true; }
            Check(unsupported, "a client of 25 was served the backup");
        }
        Check(!lines.All.Concat(server.Lines.All).Any(line => line.Contains(Password, StringComparison.Ordinal)), "a password was logged");
        Console.WriteLine("PASS Protocol 26: any device reads the backup's status, none starts one or sets its password on a server's door (the page does; never logged), the host with one user does both, and a client of 25 is answered not supported for each");
    }

    // Settings → Backup on a PC that uses a server: its status line for any device, an older server asked to update,
    // and a restored server's refusal said as such.
    private static async Task PcSettingsAsync()
    {
        var backup = new CountingBackup();
        await using var server = new NetworkRig.Server(extend: services => services with { Backup = backup });
        await server.StartAsync();
        var lines = new StateImportChecks.Lines();
        MessageLink.App.Services.Move.ServerBackupSession Session(Scratch pc, int protocol)
        {
            var settings = new RemoteSettings(server.Socket, server.Pin, server.Code());
            var token = new ClientToken(Path.Combine(pc.Root, "Server"), new TestKit.XorProtector(), RemoteServer.TokenFile);
            var binding = new ServerBinding(Path.Combine(pc.Root, "Server", RemoteServer.ServerFile), new TestKit.XorProtector());
            return new(RemoteServer.Connector(settings, token, binding, "0.0.0-test", "Test PC", lines.Add), "0.0.0-test", lines.Add, protocol, protocol);
        }
        // Any paired PC reads how the backup stands; a run and the password are the page's, refused to every device on
        // a server.
        using var pc = new Scratch();
        using (var reader = Session(pc, ProtocolVersion.Current))
        {
            var view = await reader.LoadAsync().WaitAsync(Patience);
            // Settings says nothing while it works (when it wants a look is ServerAttentionChecks').
            Check(view.Page == MessageLink.App.Services.Move.ServerBackupPage.Ready && view.Status!.State == ServerBackupStates.On && !MessageLink.App.Services.Move.ServerBackupWords.WantsALook(view));
        }
        using var olderPc = new Scratch();
        using (var older = Session(olderPc, ProtocolVersion.ServerBackup - 1))
            Check((await older.LoadAsync().WaitAsync(Patience)).Page == MessageLink.App.Services.Move.ServerBackupPage.TooOld);
        // The server restored from a backup made before this PC joined: its key is unknown there, and the row says so.
        using var lostPc = new Scratch();
        var lost = Session(lostPc, ProtocolVersion.Current);
        await lost.LoadAsync().WaitAsync(Patience);
        var protector = new StateImportChecks.Protector();
        var mark = Path.Combine(server.Root, RestoredMark.FileName);
        await RestoredMark.WriteAsync(mark, protector, new DateTimeOffset(2026, 10, 9, 11, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 6, 11, 0, 0, TimeSpan.Zero));
        server.Host.Devices.Restored = await RestoredMark.LoadAsync(mark, protector);
        var lostId = server.Host.Devices.List(null)[^1].Id;
        Check(await server.Host.Devices.RevokeAsync(lostId));
        // Revoked after the restore: removed, and said as removed. A token the list never had is what a restore leaves.
        Check((await lost.LoadAsync().WaitAsync(Patience)).Page == MessageLink.App.Services.Move.ServerBackupPage.NotPaired);
        File.WriteAllBytes(Path.Combine(lostPc.Root, "Server", RemoteServer.TokenFile), await new TestKit.XorProtector().ProtectAsync(RandomNumberGenerator.GetBytes(ClientToken.Length)));
        var restoredView = await lost.LoadAsync().WaitAsync(Patience);
        Check(restoredView.Page == MessageLink.App.Services.Move.ServerBackupPage.Restored
            && MessageLink.App.Services.Move.ServerBackupWords.Row(restoredView, DateTimeOffset.UtcNow) == "This server was restored from an earlier backup. Connect to it again.");
        lost.Dispose();
        Check(!lines.All.Any(line => line.Contains(Password, StringComparison.Ordinal)));
        // Midday today, so an hour earlier is still today whatever time the check runs.
        var midday = new DateTimeOffset(DateTime.Today.AddHours(12), TimeZoneInfo.Local.GetUtcOffset(DateTime.Today.AddHours(12)));
        Check(MessageLink.App.Services.Move.ServerBackupWords.Line(new ServerBackupStatus(ServerBackupStates.On, LastGood: midday.AddHours(-1), Bytes: 2048), midday)
            .StartsWith("Last backup today at ", StringComparison.Ordinal)
            && MessageLink.App.Services.Move.ServerBackupWords.Line(new ServerBackupStatus(ServerBackupStates.On, Stale: true), DateTimeOffset.Now).StartsWith("No backup has worked", StringComparison.Ordinal));
        Console.WriteLine("PASS Settings → Backup on a client of a server: any device reads the server's backup, an older server is asked to update, and a restored server's refusal is said as such");
    }

    // A saved server's new address, kept only when the old one no longer answers and the new one answers as the same
    // server, with this PC's key bound to it.
    private static async Task ChangeAddressAsync(string root)
    {
        var folder = Path.Combine(root, "address", "Server");
        var protector = new TestKit.XorProtector();
        var store = new SavedServerStore(folder, protector);
        var token = new ClientToken(folder, protector, RemoteServer.TokenFile);
        var binding = new ServerBinding(Path.Combine(folder, RemoteServer.ServerFile), protector);
        var pin = RandomNumberGenerator.GetBytes(32);
        var old = new Uri("wss://old.lan:8787" + NetworkEndpoint.Target);
        await store.StoreAsync(new SavedServer(old, pin));
        await token.StoreAsync(RandomNumberGenerator.GetBytes(ClientToken.Length));
        await binding.StoreAsync(pin, "old.lan");
        var lines = new StateImportChecks.Lines();
        Task<AddressOutcome> Change(string typed, Func<Uri, Task> answer) =>
            MessageLink.App.Services.Move.ServerSetup.ChangeAddressAsync(typed, store, token, binding, lines.Add, (target, seen, _, _) =>
            {
                Check(seen.AsSpan().SequenceEqual(pin), "the probe was not given the pin");
                return answer(target);
            });
        Task Refuse(Exception failure) => Task.FromException(failure);
        Check(await Change("old.lan:8787", _ => Task.CompletedTask) == AddressOutcome.Same);
        Check(await Change("new.lan", _ => Refuse(new CertificateMismatchException())) == AddressOutcome.OtherServer);
        Check(await Change("new.lan", _ => Refuse(new ServerRestoredException())) == AddressOutcome.Restored);
        Check(await Change("new.lan", _ => Refuse(new UnauthorizedAccessException())) == AddressOutcome.KeyRefused);
        Check(await Change("new.lan", _ => Refuse(new IOException())) == AddressOutcome.NotReached);
        Check(await Change("not an address at all", _ => Task.CompletedTask) == AddressOutcome.BadAddress);
        Check((await store.ReadAsync())!.Socket.Host == "old.lan" && await binding.MatchesAsync(pin, "old.lan") == true, "a refused change kept something");
        // The old address may well still answer: it is never asked.
        Check(await Change("new.lan:9000", target => { Check(target.Host == "new.lan", "the old address was tried"); return Task.CompletedTask; }) == AddressOutcome.Changed);
        Check((await store.ReadAsync()) is { } saved && saved.Socket.Host == "new.lan" && saved.Socket.Port == 9000 && saved.Fingerprint.AsSpan().SequenceEqual(pin)
            && await binding.MatchesAsync(pin, "new.lan") == true && await token.ReadAsync() is not null, "the pairing did not stay with the new address");
        Check(lines.Count("^server address change outcome=changed$") == 1 && !lines.All.Any(line => line.Contains(".lan", StringComparison.Ordinal)), string.Join(" | ", lines.All));
        Console.WriteLine("PASS A saved server's address changes at any time, once the new one proves the same certificate and accepts this PC's key, which stays bound to it; anything else changes nothing and says why");
    }

    private sealed class CountingBackup : IServerBackup
    {
        public int Runs;
        public string? Password;
        public Task<ServerBackupStatus> StatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ServerBackupStatus(ServerBackupStates.On, true, true, true));
        public Task<ServerBackupStarted> RunAsync(CancellationToken cancellationToken = default) { Runs++; return Task.FromResult(new ServerBackupStarted(true)); }
        public Task SetPasswordAsync(string password, CancellationToken cancellationToken = default) { Password = password; return Task.CompletedTask; }
    }

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messagelink-backup-pc-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { try { Directory.Delete(Root, true); } catch (Exception) { } }
    }

    private static ProtocolClient ClientAt(Scratch pc, NetworkRig.Server server, StateImportChecks.Lines log, int protocol)
    {
        var settings = new RemoteSettings(server.Socket, server.Pin, server.Code());
        var token = new ClientToken(Path.Combine(pc.Root, "Server"), new TestKit.XorProtector(), RemoteServer.TokenFile);
        var binding = new ServerBinding(Path.Combine(pc.Root, "Server", RemoteServer.ServerFile), new TestKit.XorProtector());
        return new ProtocolClient(RemoteServer.Connector(settings, token, binding, "0.0.0-test", "Test PC", log.Add), "0.0.0-test", log: log.Add, protocol: protocol, minProtocol: protocol);
    }

    private static async Task<bool> Forbidden(Func<Task> call)
    {
        try { await call().WaitAsync(Patience); }
        catch (BackendException failure) when (failure.Failure == BackendFailure.Forbidden) { return true; }
        return false;
    }

    // The names the backup reads and the restore writes are the network server's own.
    private static void PathsMatchTheNetworkHost()
    {
        var paths = new ServerBackupPaths("D", "K");
        Check(Path.GetFileName(paths.Devices) == DeviceRegistry.FileName && Path.GetFileName(paths.DevicesGeneration) == DeviceRegistry.GenerationFile
            && Path.GetFileName(paths.Push) == PushRegistry.FileName && Path.GetFileName(paths.Tls) == ServerCertificate.FolderName
            && Path.GetFileName(paths.TlsCertificate) == ServerCertificate.CertificateFile && Path.GetFileName(paths.TlsKey) == ServerCertificate.KeyFile
            && ServerBackupPaths.FirebaseSettings == FirebaseTransport.AppSettingsFile && ServerBackupPaths.FirebaseAccount == FirebaseTransport.ServiceAccountFile
            && Path.GetFileName(paths.PagePassword) == MessageLink.Server.Network.StoredPassword.FileName);
        Console.WriteLine("PASS The server backup's file names are the network host's own");
    }

    // ---- Messenger, as the backup reaches it ----

    private sealed class Messenger : IServerBackupMessenger
    {
        public bool Saved { get; set; } = true;
        public bool Connected { get; set; } = true;
        public string? Key { get; set; } = Account;
        public string? AccountKey => Key;
        public readonly List<int> ImportedPages = [];
        public Task<MessengerHistoryPage> ExportPageAsync(string? cursor, CancellationToken cancellationToken) =>
            Task.FromResult(Pages()[cursor is null ? 0 : int.Parse(cursor.Split('.')[1], System.Globalization.CultureInfo.InvariantCulture)]);
        public Task EndExportAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<MessengerHistoryImport> ImportPageAsync(JsonElement page, CancellationToken cancellationToken)
        {
            // Refused as the backend refuses a page this build does not read, before the helper sees it.
            if (MessengerHistoryPage.Read(page) is null) throw new InvalidOperationException(MessengerHistoryPage.IsRetired(page) ? "backup_retired" : "backup_unsupported");
            ImportedPages.Add(page.GetProperty("page").GetInt32());
            return Task.FromResult(new MessengerHistoryImport(page.GetProperty("page").GetInt32(), 1, 0, 0, 0, 0, new Dictionary<string, MessengerHistoryCounts>()));
        }
        public void Imported() { }
    }

    private static MessengerHistoryPage[] Pages() =>
    [
        Page($$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e1","page":0,"contacts":[{"id":"555","name":"Synthetic person"}],"next":"e1.1.0"}"""),
        Page($$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e1","page":1,"messages":[{"id":"m1","thread":"77","sender":"555","body":"SYNTHETIC","at":1}],"next":"e1.2.0"}"""),
        Page($$"""{"format":"messagelink.messenger.history","version":1,"account":"{{Account}}","export":"e1","page":2,"next":"","exported":{"contacts":1,"threads":1,"messages":1} }"""),
    ];

    private static MessengerHistoryPage Page(string json)
    {
        using var document = JsonDocument.Parse(json);
        return MessengerHistoryPage.Read(document.RootElement) ?? throw new Exception("Synthetic page did not read");
    }

    // How a start that opened ended; null when nothing was applied, or when it refused to open.
    private static RestoreOutcome? Opened(RestoreStart start) => (start as RestoreStart.Open)?.Outcome;

    private static async Task<bool> Throws(Func<Task> call)
    {
        try { await call(); return false; }
        catch (Exception) { return true; }
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Server backup assertion failed at ServerBackupChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
