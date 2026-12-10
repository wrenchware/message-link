using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;
using MessageLink.Server.Backup;

internal static class MultipleAccountBackupChecks
{
    public static async Task RunAsync()
    {
        await using var set = await MultipleAccountChecks.AccountSet.OpenAsync();
        // Two added Messenger accounts beside the first, whose pages the backups below count.
        foreach (var id in new[] { "202", "303" })
        {
            var added = await set.Pool.AddAsync("messenger");
            await added.MessengerOf()!.ValidateAccount!(ProviderAccounts.Identity("messenger", id), default);
        }
        await RunAsync(set.Root, set.Protector, set.Pool);
    }

    private static async Task RunAsync(string root, IStateProtector protector, ProviderAccounts accounts)
    {
        // Fixed v1 payload with the original manifest shape (no Accounts member), independent of today's writer. It
        // says the earlier format names, which are not read: refused as it is, as in an older format, and read for its
        // shape once it says today's.
        using var fixture = new MemoryStream();
        fixture.Write(File.ReadAllBytes(Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "server-backup-v1.zip")));
        BackupFileFailure? refused = null;
        try { ServerBackupContents.Open(fixture).Dispose(); }
        catch (BackupFileException failure) { refused = failure.Failure; }
        Check(refused == BackupFileFailure.Retired);
        fixture.Position = 0;
        using (var zip = new System.IO.Compression.ZipArchive(fixture, System.IO.Compression.ZipArchiveMode.Update, leaveOpen: true))
            foreach (var entry in zip.Entries)
            {
                using var stream = entry.Open();
                var text = new StreamReader(stream, System.Text.Encoding.UTF8, leaveOpen: true).ReadToEnd();
                stream.SetLength(0);
                stream.Write(System.Text.Encoding.UTF8.GetBytes(System.Text.RegularExpressions.Regex.Replace(text, "\"format\":\"[a-z0-9]+[.]", "\"format\":\"messagelink.")));
            }
        using (var old = ServerBackupContents.Open(fixture))
        {
            old.Verify(default);
            Check(old.Manifest.Version == 1 && old.Manifest.Accounts is null && old.Manifest.MessengerPageCount == 1 && old.ReadMessengerPages().Count() == 1);
        }
        var sources = accounts.Added.Where(a => a.MessengerOf() is not null).ToDictionary(a => a.Registration.Key,
            a => new Exporter(a.Registration.Identity![..32]));
        var parent = new Exporter(new string('f', 32)) { Additional = sources.ToDictionary(p => p.Key, p => (IServerBackupMessenger)p.Value) };
        var folder = Path.Combine(root, "exports");
        Directory.CreateDirectory(folder);
        var paths = new ServerBackupPaths(root, Path.Combine(root, "keys"));
        var service = new ServerBackupService(paths, protector, folder, parent, "test", _ => { });
        await service.SetPasswordAsync("synthetic-backup-password");
        var complete = await service.BackUpNowAsync();
        Check(complete.Succeeded);
        var lastGood = service.Settings.LastSuccess;
        var completeName = service.Settings.LastName!;
        var anchors = service.Settings.MessengerKept!;
        Check(anchors.Count == 3 && anchors.Values.All(v => v == completeName));
        ServerBackupManifest manifest;
        using (var file = File.OpenRead(Path.Combine(folder, completeName)))
        using (var payload = BackupFile.Open(file, "synthetic-backup-password"))
        using (var contents = ServerBackupContents.Open(payload))
        {
            contents.Verify(default);
            manifest = contents.Manifest;
            Check(manifest.Version == 2 && manifest.CompleteMessenger.Count() == 3 && manifest.MessengerPageCount == 6);
        }
        Check(ServerRestore.Preview(Path.Combine(folder, completeName), "synthetic-backup-password", default).MessengerPages == 6);
        var check = BackupReadBack.Run(folder, service.Settings.Install!, completeName, "synthetic-backup-password", default);
        Check(check.Pages == 6);
        sources.Values.First().FailAfterFirst = true;
        var partial = await service.BackUpNowAsync();
        Check(!partial.Succeeded && partial.Bytes > 0 && service.Settings.LastSuccess == lastGood && service.Settings.LastFailure == "messenger" && service.Settings.LastCompleteName == completeName);
        Check(service.Settings.MessengerKept!.OrderBy(p => p.Key).SequenceEqual(anchors.OrderBy(p => p.Key)));
        using (var file = File.OpenRead(Path.Combine(folder, service.Settings.LastName!)))
        using (var payload = BackupFile.Open(file, "synthetic-backup-password"))
        using (var contents = ServerBackupContents.Open(payload))
        {
            contents.Verify(default);
            Check(contents.Manifest.LeftOut == "failed" && contents.Manifest.MessengerPageCount == 5 && contents.Manifest.CompleteMessenger.Count() == 2);
            Check(contents.Manifest.KeptAfter(anchors, "partial").OrderBy(p => p.Key).SequenceEqual(anchors.OrderBy(p => p.Key)));
        }
        var partialPreview = ServerRestore.Preview(Path.Combine(folder, service.Settings.LastName!), "synthetic-backup-password");
        Check(partialPreview.MessengerPages == 5 && partialPreview.MessengerLeftOut == "failed");
        // Local and SMB pruning both consume this map. A shared old file stays anchored for any account not superseded.
        var first = manifest.CompleteMessenger.First();
        var onlyFirst = manifest with { Messenger = first, Accounts = [] };
        Check(onlyFirst.KeptAfter(anchors, "next").Values.Contains(completeName));
        Check(manifest.KeptAfter(anchors, "next").Values.All(v => v == "next"));

        Retention(root, manifest, anchors);
        var restoredRoot = Path.Combine(root, "restored-multiple");
        var restore = new ServerBackupPaths(restoredRoot, Path.Combine(restoredRoot, "keys"));
        await ServerRestore.StageAsync(restore, protector, new(1, completeName, "synthetic-backup-password", [], DateTimeOffset.UtcNow));
        var outcome = (await ServerRestore.StartAsync(restore, protector, folder, () => false, _ => { }) as RestoreStart.Open)?.Outcome;
        Check(outcome?.Outcome == RestoreOutcomes.Restored && PendingImports.Waiting(restore).MessengerPages == 6);
        foreach (var source in sources)
        {
            Check(await PendingImports.TryMessengerAsync(restore, protector, new Exporter(new string('0', 32)), _ => { }, slot: source.Key) == "other_account");
            Check(await PendingImports.TryMessengerAsync(restore, protector, source.Value, _ => { }, slot: source.Key) == "imported");
            Check(source.Value.ImportedPages == 2);
        }
        Check(PendingImports.Waiting(restore).MessengerPages == 2);
        Console.WriteLine("PASS Multiple-account backups restore each account separately, retain every complete anchor on partial export, preserve LastSuccess, and aggregate preview/check counts");
    }
    private static void Retention(string root, ServerBackupManifest complete, IReadOnlyDictionary<string, string> accounts)
    {
        const string tag = "test";
        var folder = Path.Combine(root, "retention-contract");
        Directory.CreateDirectory(folder);
        var at = new DateTime(2020, 1, 1);
        var historyAnchor = BackupFolder.FileName(at, tag);
        var completeAnchor = BackupFolder.FileName(at.AddDays(1), tag);
        var remote = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { historyAnchor, completeAnchor };
        foreach (var name in remote) File.WriteAllText(Path.Combine(folder, name), "synthetic-archive");
        // Simulates settings written without LastCompleteName, including a complete backup with no Messenger
        // summary.
        var settings = new BackupSettings(LastSuccess: new DateTimeOffset(at.AddDays(1), TimeSpan.Zero), LastName: completeAnchor,
            MessengerKept: accounts.ToDictionary(p => p.Key, _ => historyAnchor));
        var lastSuccess = settings.LastSuccess;
        var partial = complete with { LeftOut = "not_connected" };
        for (var index = 0; index < 25; index++)
        {
            var name = BackupFolder.FileName(at.AddDays(index + 2), tag);
            File.WriteAllText(Path.Combine(folder, name), "synthetic-partial");
            remote.Add(name);
            var protectedNames = partial.RetentionNames(settings, name);
            BackupFolder.Prune(folder, tag, protectedNames);
            // The destination patch uses this same protected set over names from the SMB listing.
            foreach (var old in remote.OrderByDescending(n => n, StringComparer.Ordinal).Skip(BackupFolder.Keep).ToArray())
                if (!protectedNames.Contains(old)) remote.Remove(old);
            Check(remote.SetEquals(Directory.GetFiles(folder).Select(Path.GetFileName)!));
            Check(remote.Count <= BackupFolder.Keep + 2 && remote.Contains(historyAnchor) && remote.Contains(completeAnchor));
            settings = settings with { LastCompleteName = settings.CompleteArchive, LastName = name, MessengerLeftOut = "not_connected",
                LastFailure = "messenger", LastFailureAt = new DateTimeOffset(at.AddDays(index + 2), TimeSpan.Zero) };
            settings = JsonSerializer.Deserialize<BackupSettings>(JsonSerializer.Serialize(settings))!;
            Check(settings.LastSuccess == lastSuccess && settings.CompleteArchive == completeAnchor);
        }
        var recovered = BackupFolder.FileName(at.AddDays(30), tag);
        File.WriteAllText(Path.Combine(folder, recovered), "synthetic-complete");
        BackupFolder.Prune(folder, tag, complete.RetentionNames(settings, recovered));
        Check(Directory.GetFiles(folder).Length == BackupFolder.Keep && !File.Exists(Path.Combine(folder, historyAnchor)) && !File.Exists(Path.Combine(folder, completeAnchor)));
        Console.WriteLine("PASS Twenty-five partial backups keep bounded copies plus every history anchor and the newest complete archive, with matching local/remote retention and settings reloads");
    }
    private static void Check(bool value) { if (!value) throw new Exception("Multiple-account backup contract failed."); }
    internal sealed class Exporter(string key) : IServerBackupMessenger
    {
        public IReadOnlyDictionary<string, IServerBackupMessenger> Additional { get; init; } = new Dictionary<string, IServerBackupMessenger>();
        public IReadOnlyDictionary<string, IServerBackupMessenger> AdditionalAccounts => Additional;
        public bool Saved => true;
        public bool Connected { get; set; } = true;
        public string? AccountKey => key;
        public bool FailAfterFirst;
        public int ImportedPages;
        public Task<MessengerHistoryPage> ExportPageAsync(string? cursor, CancellationToken cancellationToken)
        {
            if (cursor is not null && FailAfterFirst) throw new IOException("synthetic export interruption");
            var number = cursor is null ? 0 : 1;
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { format = MessengerHistoryPage.Format, version = 1, account = key,
                export = "synthetic", page = number, next = number == 0 ? "synthetic.1" : "", exported = new { messages = 0 } }));
            return Task.FromResult(MessengerHistoryPage.Read(json.RootElement)!);
        }
        public Task EndExportAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<MessengerHistoryImport> ImportPageAsync(JsonElement page, CancellationToken cancellationToken)
        {
            Check(page.GetProperty("account").GetString() == key);
            ImportedPages++;
            return Task.FromResult(new MessengerHistoryImport(ImportedPages - 1, 0, 0, 0, 0, 0, new Dictionary<string, MessengerHistoryCounts>()));
        }
        public void Imported() { }
    }
}
