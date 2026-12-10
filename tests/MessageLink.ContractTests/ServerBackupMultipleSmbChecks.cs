using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.Server.Backup;

internal static partial class ServerBackupChecks
{
    // Opt-in loopback Samba fixture only. Exercise actual remote publication, pruning and restore with aggregate
    // exports.
    private static async Task MultipleAccountSmbAsync(string root, BackupDestination destination, List<string> madeNames, CancellationToken token)
    {
        var made = await MakeServerAsync(root, "multiple-smb-source");
        var registrations = new[]
        {
            new ProviderAccounts.Registration(new string('a', 32), "messenger", ProviderAccounts.Identity("messenger", "synthetic-one")),
            new ProviderAccounts.Registration(new string('b', 32), "messenger", ProviderAccounts.Identity("messenger", "synthetic-two")),
        };
        var registry = ServerBackupAccounts.Registry(made.Paths);
        Directory.CreateDirectory(Path.GetDirectoryName(registry)!);
        await File.WriteAllBytesAsync(registry, await made.Protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(registrations)), token);
        var exports = registrations.ToDictionary(r => r.Key, r => new MultipleAccountBackupChecks.Exporter(r.Identity![..32]));
        var parent = new MultipleSmbMessenger(new Messenger(), exports.ToDictionary(p => p.Key, p => (IServerBackupMessenger)p.Value));
        var at = DateTimeOffset.UtcNow;
        ServerBackupService Open(DateTimeOffset now) => new(made.Paths, made.Protector, null, parent, "test", _ => { }, new ManualClock(now)) { FileServer = new SmbFileServer(14459) };
        var service = Open(at);
        Check(await service.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "chosen");
        await service.SetPasswordAsync(Password);
        Check((await service.BackUpNowAsync()).Succeeded);
        var completeName = service.Settings.LastName!;
        var lastGood = service.Settings.LastSuccess;
        var anchors = service.Settings.MessengerKept!;
        madeNames.Add(completeName);
        Check(anchors.Count == 3 && anchors.Values.All(n => n == completeName));
        Check(await service.CheckNowAsync() == "ok");

        var target = NewServer(root, "multiple-smb-restore", out var protector);
        var restore = new ServerBackupService(target, protector, null, null, "test", _ => { }) { FileServer = new SmbFileServer(14459) };
        Check(await restore.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "chosen");
        var prepared = await restore.PrepareRestoreAsync(completeName, token);
        Check(ServerRestore.Preview(prepared, Password, token) is { MessengerPages: 7, MessengerLeftOut: null });
        using (var file = File.OpenRead(prepared))
        using (var payload = BackupFile.Open(file, Password))
        using (var contents = ServerBackupContents.Open(payload))
        {
            contents.Verify(token);
            Check(contents.Manifest.Version == 2 && contents.Manifest.Accounts?.Count == 2 && contents.Manifest.CompleteMessenger.Count() == 3);
        }
        await restore.StageRestoreAsync(new(1, completeName, Password, [], at, Path.GetFileName(prepared)));
        var outcome = Opened(await ServerRestore.StartAsync(target, protector, null, () => false, _ => { }, cancellationToken: token));
        Check(outcome is { Outcome: RestoreOutcomes.Restored, MessengerPages: 7, Messages: 2, Devices: 2, Held: 3 });
        var restoredRegistry = JsonSerializer.Deserialize<ProviderAccounts.Registration[]>(await protector.UnprotectAsync(File.ReadAllBytes(ServerBackupAccounts.Registry(target))))!;
        Check(restoredRegistry.SequenceEqual(registrations) && !ServerBackupAccounts.HasSessions(target));
        Check(PendingImports.Waiting(target).MessengerPages == 7);
        foreach (var (slot, exporter) in exports)
        {
            Check(await PendingImports.TryMessengerAsync(target, protector, new MultipleAccountBackupChecks.Exporter(new string('0', 32)), _ => { }, token, slot) == "other_account");
            Check(await PendingImports.TryMessengerAsync(target, protector, exporter, _ => { }, token, slot) == "imported" && exporter.ImportedPages == 2);
        }
        Check(PendingImports.Waiting(target).MessengerPages == 3);
        Check(await PendingImports.TryMessengerAsync(target, protector, new Messenger(), _ => { }, token) == "imported");
        Check(PendingImports.Waiting(target).MessengerPages == 0);
        Console.WriteLine("PASS SMB aggregate archive verifies, restores registry and all seven pages with new keys, refuses wrong identities and imports each exact account");

        var failing = exports.Values.First();
        for (var index = 0; index < 8; index++)
        {
            // Restart every attempt, alternating partial export and unavailable account; persisted anchors must survive
            // both.
            failing.Connected = index % 2 == 0;
            failing.FailAfterFirst = true;
            service = Open(at.AddDays(index + 1));
            Check(await service.BackUpNowAsync() is { Succeeded: false, Failure: "messenger", Bytes: > 0 });
            var name = service.Settings.LastName!;
            madeNames.Add(name);
            Check(service.Settings.LastSuccess == lastGood && service.Settings.LastCompleteName == completeName);
            Check(service.Settings.MessengerKept!.OrderBy(p => p.Key).SequenceEqual(anchors.OrderBy(p => p.Key)));
            var partial = await service.PrepareRestoreAsync(name, token);
            var preview = ServerRestore.Preview(partial, Password, token);
            Check(preview.MessengerLeftOut == (failing.Connected ? "failed" : "not_connected") && preview.MessengerPages == (failing.Connected ? 6 : 5));
            service.DiscardPrepared(Path.GetFileName(partial));
            using var smb = new SmbBackupDestination(destination, token, 14459);
            var names = smb.List().Select(f => f.Name).Where(n => BackupFolder.IsOwnBackupName(n, service.Settings.Install!)).ToHashSet();
            Check(names.Contains(completeName) && names.Contains(name) && names.Count <= BackupFolder.Keep + 1, "SMB partial retention lost a shared anchor or grew without bound");
        }
        failing.Connected = true;
        failing.FailAfterFirst = false;
        service = Open(at.AddDays(10));
        Check((await service.BackUpNowAsync()).Succeeded);
        madeNames.Add(service.Settings.LastName!);
        Check(service.Settings.LastCompleteName == service.Settings.LastName && service.Settings.MessengerKept!.Values.All(n => n == service.Settings.LastName));
        using (var smb = new SmbBackupDestination(destination, token, 14459))
        {
            var names = smb.List().Select(f => f.Name).Where(n => BackupFolder.IsOwnBackupName(n, service.Settings.Install!)).ToHashSet();
            Check(names.Count == BackupFolder.Keep && !names.Contains(completeName), "SMB recovery did not supersede complete anchors");
        }
        Console.WriteLine("PASS Eight real SMB partial runs across restarts preserve LastSuccess and all shared anchors with bounded retention; complete recovery supersedes them");
    }

    private sealed class MultipleSmbMessenger(IServerBackupMessenger legacy, IReadOnlyDictionary<string, IServerBackupMessenger> additional) : IServerBackupMessenger
    {
        public bool Saved => legacy.Saved;
        public bool Connected => legacy.Connected;
        public string? AccountKey => legacy.AccountKey;
        public IReadOnlyDictionary<string, IServerBackupMessenger> AdditionalAccounts => additional;
        public Task<MessageLink.App.Services.Messenger.MessengerHistoryPage> ExportPageAsync(string? cursor, CancellationToken token) => legacy.ExportPageAsync(cursor, token);
        public Task EndExportAsync(CancellationToken token) => legacy.EndExportAsync(token);
        public Task<MessageLink.App.Services.Messenger.MessengerHistoryImport> ImportPageAsync(JsonElement page, CancellationToken token) => legacy.ImportPageAsync(page, token);
        public void Imported() => legacy.Imported();
    }
}
