using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Storage;

// Storage on this PC: reading a database's free pages from its header alone, compacting the app's own databases while
// they are in use, clearing the picture cache, and sizing everything under the data root by kind without changing any
// of it. Temporary folders only; nothing here reads the real data root.
internal static class StorageUsageChecks
{
    private const string Profile = "google-direct:SYNTHETIC";

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messagelink-storage-usage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await HeaderAsync(root);
            await StateCompactAsync(root);
            await ArchiveCompactAsync(root);
            await MediaClearAsync(root);
            await PicturesClearAsync(root);
            ClearWiring();
            Measure(root);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (Exception) { } }
    }

    // Page size, page count and free pages from the first 100 bytes: none free in a fresh database, some once 5 MB has
    // been written and deleted, and a plain answer of no for a file that is not SQLite or cannot be opened.
    private static async Task HeaderAsync(string root)
    {
        var path = Path.Combine(root, "header", "state.db");
        var store = new SqlitePrivateStateStore(path, new Protector());
        await store.WriteAsync("draft:one", "a draft"u8.ToArray());
        Check(SqliteFileHeader.TryRead(path, out var pageSize, out var pages, out var free) && pageSize == 4096 && pages > 0 && free == 0);
        Check(pages * pageSize == new FileInfo(path).Length && SqliteFileHeader.Reclaimable(path) == 0);
        for (var index = 0; index < 5; index++) await store.WriteAsync("big:" + index, RandomNumberGenerator.GetBytes(1 << 20));
        foreach (var index in Enumerable.Range(0, 5)) await store.DeleteAsync("big:" + index);
        Check(SqliteFileHeader.TryRead(path, out pageSize, out pages, out free) && free * pageSize >= 5 << 20 && free < pages);
        Check(SqliteFileHeader.Reclaimable(path) == free * pageSize);

        var text = Path.Combine(root, "header", "notes.txt");
        File.WriteAllText(text, new string('x', 200));
        Check(!SqliteFileHeader.TryRead(text, out pageSize, out pages, out free) && pageSize == 0 && pages == 0 && free == 0);
        var shortFile = Path.Combine(root, "header", "short.db");
        File.WriteAllBytes(shortFile, "SQLite format 3\0"u8.ToArray());
        Check(!SqliteFileHeader.TryRead(shortFile, out _, out _, out _));
        Check(!SqliteFileHeader.TryRead(Path.Combine(root, "header", "missing.db"), out _, out _, out _));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(!SqliteFileHeader.TryRead(path, out _, out _, out _) && SqliteFileHeader.Reclaimable(path) == 0);
        Console.WriteLine("PASS A database's free space is read from its header alone, and a file that isn't SQLite or is locked is simply not read");
    }

    // VACUUM inside the store's own gate: every remaining row reads back byte for byte, the file shrinks to no free
    // pages, and a draft saved while it runs waits for it and is there afterwards.
    private static async Task StateCompactAsync(string root)
    {
        var path = Path.Combine(root, "compact", "state.db");
        var store = new SqlitePrivateStateStore(path, new Protector());
        var kept = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var index = 0; index < 40; index++)
        {
            var value = RandomNumberGenerator.GetBytes(1000 + index * 97);
            kept["draft:" + index] = value;
            await store.WriteAsync("draft:" + index, value);
        }
        for (var index = 0; index < 6; index++) await store.WriteAsync("cache:" + index, RandomNumberGenerator.GetBytes(1 << 20));
        for (var index = 0; index < 6; index++) await store.DeleteAsync("cache:" + index);
        Check(SqliteFileHeader.Reclaimable(path) >= 6 << 20);

        var compacting = store.CompactAsync();
        var saved = store.WriteAsync("draft:during", "written while compacting"u8.ToArray()).ContinueWith(_ => compacting.IsCompleted, TaskScheduler.Default);
        var result = await compacting;
        Check(await saved);
        Check(result.Outcome == "ok" && result.After < result.Before && result.Before - result.After >= 6 << 20 && result.After == new FileInfo(path).Length);
        Check(SqliteFileHeader.TryRead(path, out _, out _, out var free) && free == 0);
        foreach (var (key, value) in kept) Check((await store.ReadAsync(key))?.SequenceEqual(value) == true);
        Check((await store.ReadAsync("draft:during"))?.SequenceEqual("written while compacting"u8.ToArray()) == true);
        Check((await store.KeysAsync("draft:")).Count == kept.Count + 1 && (await store.KeysAsync("cache:")).Count == 0);
        // Compacting a store that was never written creates nothing.
        var never = Path.Combine(root, "compact", "never.db");
        Check(await new SqlitePrivateStateStore(never, new Protector()).CompactAsync() == StoreCompaction.Nothing && !File.Exists(never));
        Console.WriteLine("PASS Compacting local state keeps every row byte for byte, leaves no free pages, and a draft saved meanwhile lands after it");
    }

    // The search archive after it has been cleared shrinks when compacted, and takes records again afterwards.
    private static async Task ArchiveCompactAsync(string root)
    {
        var path = Path.Combine(root, "archive", "archive.db");
        var archive = new MessageArchive(path, new Protector());
        var entries = Enumerable.Range(0, 400).Select(index => new MessageArchive.Entry(MessageArchive.Kind.Message, "m" + index, RandomNumberGenerator.GetBytes(16 << 10))).ToArray();
        await archive.UpsertAsync(Profile, entries);
        await archive.ClearAsync(Profile);
        var result = await archive.CompactAsync();
        Check(result.Outcome == "ok" && result.Before - result.After >= 4 << 20 && SqliteFileHeader.Reclaimable(path) == 0);
        await archive.UpsertAsync(Profile, [new(MessageArchive.Kind.Message, "after", "kept"u8.ToArray())]);
        Check((await archive.ReadAsync(Profile, MessageArchive.Kind.Message, "after"))?.SequenceEqual("kept"u8.ToArray()) == true);
        Check((await archive.ReadAllAsync(Profile, MessageArchive.Kind.Message)).Count == 1);
        Console.WriteLine("PASS Compacting the search archive after a clear shrinks it, and it takes records again afterwards");
    }

    // Clearing the picture cache empties it and its running total; it works as before afterwards, eviction included.
    private static async Task MediaClearAsync(string root)
    {
        var path = Path.Combine(root, "media", "media.db");
        var capacity = 3L << 20;
        var cache = new MediaDiskCache(path, new Protector(), capacity) { TouchDelay = TimeSpan.FromMilliseconds(500) };
        for (var index = 0; index < 4; index++) await cache.WriteAsync(Profile, "picture:" + index, RandomNumberGenerator.GetBytes(512 << 10), TimeSpan.FromDays(1));
        Check(await cache.ReadAsync(Profile, "picture:0") is { Length: 512 << 10 } && Usage(path) >= 2 << 20);
        cache.Renew(Profile, "picture:1", TimeSpan.FromDays(30));
        var (entries, bytes) = await cache.ClearAsync();
        Check(entries == 4 && bytes >= 2 << 20 && Usage(path) == 0 && Rows(path) == 0);
        // The 30-day renewal queued before the clear was dropped with it: the same picture cached again for a day keeps
        // its day once the queued marks would have been written.
        await cache.WriteAsync(Profile, "picture:1", "again"u8.ToArray(), TimeSpan.FromDays(1));
        // Real time passes on purpose: past the touch delay, when a dropped renewal would have been written.
        await Task.Delay(cache.TouchDelay + TimeSpan.FromSeconds(0.5));
        Check(Rows(path) == 1 && Scalar(path, "SELECT expires FROM media") < DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeMilliseconds());
        Check(await cache.DeleteAsync(Profile, ["picture:1"]) == 1 && Rows(path) == 0 && Usage(path) == 0);
        for (var index = 0; index < 4; index++) Check(await cache.ReadAsync(Profile, "picture:" + index) is null);
        // The space went back to the disk with them.
        Check(new FileInfo(path).Length < 1 << 20 && SqliteFileHeader.Reclaimable(path) == 0);
        await cache.WriteAsync(Profile, "after", "picture bytes"u8.ToArray(), TimeSpan.FromDays(1));
        Check((await cache.ReadAsync(Profile, "after"))?.SequenceEqual("picture bytes"u8.ToArray()) == true);
        // Eviction still keeps the cache within its capacity.
        for (var index = 0; index < 10; index++) await cache.WriteAsync(Profile, "fill:" + index, RandomNumberGenerator.GetBytes(512 << 10), TimeSpan.FromDays(1));
        Check(Usage(path) <= capacity && Rows(path) < 11 && await cache.ReadAsync(Profile, "fill:9") is not null);
        var compacted = await cache.CompactAsync();
        Check(compacted.Outcome == "ok" && SqliteFileHeader.Reclaimable(path) == 0);
        Console.WriteLine("PASS Clearing pictures empties the cache and its total, gives the space back, and the cache works and evicts as before");
    }

    // Clear pictures empties the picture cache and the video stills a client of a server made, each through its own
    // store; with no stills it clears the cache alone, and one that cannot be cleared does not keep the other from
    // being cleared, and says so.
    private static async Task PicturesClearAsync(string root)
    {
        var mediaPath = Path.Combine(root, "pictures", "media.db");
        var stillsPath = Path.Combine(root, "pictures", "Server", ClientVideoStills.FileName);
        var media = new MediaDiskCache(mediaPath, new Protector());
        var stills = new MediaDiskCache(stillsPath, new Protector(), 64L << 20);
        for (var index = 0; index < 3; index++) await media.WriteAsync(Profile, "picture:" + index, RandomNumberGenerator.GetBytes(256 << 10), TimeSpan.FromDays(1));
        for (var index = 0; index < 2; index++) await stills.WriteAsync("server-id", "still:" + index, RandomNumberGenerator.GetBytes(128 << 10), TimeSpan.FromDays(1));
        var cleared = await StorageUsage.ClearPicturesAsync(media, stills);
        Check(cleared is { MediaEntries: 3, StillEntries: 2, Failed: false } && cleared.MediaBytes >= 3 * (256 << 10) && cleared.StillBytes >= 2 * (128 << 10));
        Check(Rows(mediaPath) == 0 && Rows(stillsPath) == 0 && Usage(stillsPath) == 0 && await stills.ReadAsync("server-id", "still:0") is null);
        Check(new FileInfo(stillsPath).Length < 1 << 20);
        Check(cleared.LogLine(5) == $"storage media cleared entries=3 kb={cleared.MediaBytes / 1024} stills=2 stills_kb={cleared.StillBytes / 1024} ms=5");
        // No stills (a PC that never used a server): the cache alone.
        await media.WriteAsync(Profile, "again", RandomNumberGenerator.GetBytes(1024), TimeSpan.FromDays(1));
        Check(await StorageUsage.ClearPicturesAsync(media, null) is { MediaEntries: 1, StillEntries: 0, Failed: false } && Rows(mediaPath) == 0);
        // The picture cache held open by something else cannot be cleared; the stills still are, and the failure is
        // said by its type.
        await stills.WriteAsync("server-id", "still:9", RandomNumberGenerator.GetBytes(1024), TimeSpan.FromDays(1));
        await media.WriteAsync(Profile, "held", RandomNumberGenerator.GetBytes(1024), TimeSpan.FromDays(1));
        SqliteConnection.ClearAllPools();
        PicturesCleared held;
        using (new FileStream(mediaPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) held = await StorageUsage.ClearPicturesAsync(media, stills);
        Check(held is { StillEntries: 1, MediaFailure: not null, StillFailure: null } && Rows(stillsPath) == 0 && Rows(mediaPath) == 1
            && held.LogLine(9).StartsWith("storage media clear failed entries=0 kb=0 stills=1 ", StringComparison.Ordinal) && held.LogLine(9).Contains(" media_reason=", StringComparison.Ordinal));
        SqliteConnection.ClearAllPools();
        // And the other way round: stills that cannot be cleared (a newer build's, a damaged file) leave the pictures
        // cleared, and say which failed.
        await stills.WriteAsync("server-id", "still:8", RandomNumberGenerator.GetBytes(1024), TimeSpan.FromDays(1));
        SqliteConnection.ClearAllPools();
        PicturesCleared stuck;
        using (new FileStream(stillsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) stuck = await StorageUsage.ClearPicturesAsync(media, stills);
        Check(stuck is { MediaEntries: 1, MediaFailure: null, StillFailure: not null } && Rows(mediaPath) == 0 && Rows(stillsPath) == 1 && stuck.LogLine(3).Contains(" stills_reason=", StringComparison.Ordinal)
            && !stuck.LogLine(3).Contains("media_reason", StringComparison.Ordinal));
        SqliteConnection.ClearAllPools();
        Console.WriteLine("PASS Clear pictures empties the picture cache and a server client's video stills (Server\\video-stills.db), each in its own store, and one that fails does not stop the other");
    }

    // Settings' Storage screen clears both through that one call, with this run's stills cache or the file a server run
    // left.
    private static void ClearWiring()
    {
        string Source(params string[] parts) => System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine([TestKit.AppSourceRoot(), .. parts])), "//[^\\r\\n]*", "");
        var dialog = Source("src", "MessageLink.App", "MainWindow.Storage.cs");
        Check(dialog.Contains("var cleared = await StorageUsage.ClearPicturesAsync(media, stills);", StringComparison.Ordinal) && !dialog.Contains("await media.ClearAsync()", StringComparison.Ordinal)
            && dialog.Contains("App.Ports.SavedPhotos, savedPhotos, App.Ports.VideoStillsCache, UsesRemoteServer, AskFromScreenAsync)", StringComparison.Ordinal)
            && dialog.Contains("OpenServerPageAsync(\"storage\")", StringComparison.Ordinal) && dialog.Contains("row.Visibility = UsesRemoteServer ? Visibility.Visible : Visibility.Collapsed", StringComparison.Ordinal)
            && Source("src", "MessageLink.App", "SettingsView.xaml").Contains("Click=\"ServerStorage_Click\"", StringComparison.Ordinal) && dialog.Contains("!remote || !OnServer.Contains(kind.Key)", StringComparison.Ordinal) && dialog.Contains("if (cleared.MediaFailure is not null) message =", StringComparison.Ordinal)
            && dialog.Contains("freed + \" The video stills couldn't be cleared.\"", StringComparison.Ordinal));
        var app = Source("src", "MessageLink.App", "WindowPorts.cs");
        Check(app.Contains("Seams?.StillsCache", StringComparison.Ordinal) && app.Contains("ClientVideoStills.LeftForClearing(", StringComparison.Ordinal));
        Console.WriteLine("PASS Settings' Clear pictures takes this run's video stills cache, or the one a server run left, and clears it with the picture cache");
    }

    // Everything under the data root sized by kind, the kinds summing to the whole, with free space read from the
    // databases' headers; nothing is changed or created, and a Messenger database held open elsewhere is still sized.
    private static void Measure(string root)
    {
        var data = Path.Combine(root, "data");
        var expected = new Dictionary<string, long>(StringComparer.Ordinal);
        void Put(string relative, int bytes, string bucket)
        {
            var path = Path.Combine(data, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[bytes]);
            expected[bucket] = expected.GetValueOrDefault(bucket) + bytes;
        }
        long Database(string relative, string bucket)
        {
            var path = Path.Combine(data, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE t(v BLOB); INSERT INTO t VALUES(randomblob(3000000)); DELETE FROM t;";
                command.ExecuteNonQuery();
            }
            expected[bucket] = expected.GetValueOrDefault(bucket) + new FileInfo(path).Length;
            return SqliteFileHeader.Reclaimable(path);
        }

        var stateFree = Database("state.db", StorageUsage.State);
        Put("state.db-journal", 512, StorageUsage.State);
        var mediaFree = Database("media.db", StorageUsage.Media);
        Put("media.db-wal", 700, StorageUsage.Media);
        // A client of a Message Link Server keeps the stills it made from videos beside the server's settings:
        // pictures, cleared with media.db.
        Put(Path.Combine("Server", "video-stills.db"), 2048, StorageUsage.Media);
        Put(Path.Combine("Server", "video-stills.db-journal"), 256, StorageUsage.Media);
        Put(Path.Combine("Server", "remote.token"), 64, StorageUsage.Other);
        Put("saved-photos.db", 4096, StorageUsage.SavedPhotos);
        Put("saved-photos.db-journal", 512, StorageUsage.SavedPhotos);
        var archiveFree = Database("archive.db", StorageUsage.Archive);
        var account = Path.Combine("Messenger", "accounts", "0123456789abcdef0123456789abcdef");
        var messengerFree = Database(Path.Combine(account, "messages.db"), StorageUsage.Messenger);
        Put(Path.Combine(account, "messages.db-wal"), 900, StorageUsage.Messenger);
        Put(Path.Combine("Messenger", "messages.db"), 300, StorageUsage.Messenger);
        Put(Path.Combine(account, "e2ee.db"), 1100, StorageUsage.Other);
        Put(Path.Combine("Messenger", "helper.log"), 120, StorageUsage.Logs);
        Put(Path.Combine("Messenger", "session.protected"), 60, StorageUsage.Other);
        Put(Path.Combine("GoogleMessages", "WebViewProfiles", "0f0f", "Default", "Cache", "data_0"), 4000, StorageUsage.Profiles);
        Put(Path.Combine("GoogleMessages", "WebViewProfiles", "0f0f", "Default", "debug.log"), 10, StorageUsage.Profiles);
        Put(Path.Combine("GoogleMessages", "browser-profile"), 32, StorageUsage.Profiles);
        Put(Path.Combine("GoogleVoice", "WebViewProfiles", "1e1e", "Local State"), 2500, StorageUsage.Profiles);
        Put(Path.Combine("GoogleVoice", "app.log"), 70, StorageUsage.Logs);
        Put(Path.Combine("Instagram", "app.log"), 60, StorageUsage.Logs);
        Put(Path.Combine("Instagram", "app.log.previous"), 45, StorageUsage.Logs);
        Put("app.log", 150, StorageUsage.Logs);
        Put("app.log.previous", 250, StorageUsage.Logs);
        Put("backup-settings.json", 40, StorageUsage.Other);
        Put(Path.Combine("Notifications-v1", "record"), 80, StorageUsage.Other);
        Put(Path.Combine("state.db-backup", "state.db"), 90, StorageUsage.Other);   // the name alone does not make a database ours
        Put("hidden.bin", 33, StorageUsage.Other);
        File.SetAttributes(Path.Combine(data, "hidden.bin"), FileAttributes.Hidden);
        Check(messengerFree > 0 && stateFree > 0 && mediaFree > 0 && archiveFree > 0);

        var before = Listing(data);
        var sizes = StorageUsage.Measure(data);
        Check(sizes.Buckets.Select(bucket => bucket.Key).SequenceEqual(StorageUsage.Order.Select(bucket => bucket.Key)));
        Check(sizes.Buckets.Select(bucket => bucket.Name).SequenceEqual([
            "Settings, drafts and saved history", "Pictures and videos kept for quick display", "Saved photos", "Google Messages search archive",
            "Messenger history", "Sign-in browser profiles", "Logs", "Everything else"]));
        foreach (var bucket in sizes.Buckets) Check(bucket.Bytes == expected.GetValueOrDefault(bucket.Key));
        Check(sizes.Total == before.Sum(entry => entry.Length) && sizes.Total == expected.Values.Sum());
        Check(sizes.Buckets.Single(bucket => bucket.Key == StorageUsage.State).Reclaimable == stateFree &&
            sizes.Buckets.Single(bucket => bucket.Key == StorageUsage.Media).Reclaimable == mediaFree &&
            sizes.Buckets.Single(bucket => bucket.Key == StorageUsage.Archive).Reclaimable == archiveFree);
        // Messenger's free space is for the log only: it is never counted as something Message Link can give back.
        Check(sizes.Reclaimable == stateFree + mediaFree + archiveFree && sizes.MessengerReclaimable == messengerFree);
        Check(sizes.LogLine(7) == $"storage sizes total_kb={sizes.Total / 1024} state_kb={expected[StorageUsage.State] / 1024} " +
            $"media_kb={expected[StorageUsage.Media] / 1024} saved_photos_kb={expected[StorageUsage.SavedPhotos] / 1024} archive_kb={expected[StorageUsage.Archive] / 1024} messenger_kb={expected[StorageUsage.Messenger] / 1024} " +
            $"profiles_kb={expected[StorageUsage.Profiles] / 1024} logs_kb={expected[StorageUsage.Logs] / 1024} other_kb={expected[StorageUsage.Other] / 1024} " +
            $"reclaimable_kb={(stateFree + mediaFree + archiveFree) / 1024} messenger_free_kb={messengerFree / 1024} ms=7");
        Check(Listing(data).SequenceEqual(before));

        // Messenger's database held open by its helper, here with nothing shared at all: still sized, its free space
        // simply not read, and nothing thrown.
        using (new FileStream(Path.Combine(data, account, "messages.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = StorageUsage.Measure(data);
            Check(locked[StorageUsage.Messenger] == expected[StorageUsage.Messenger] && locked.MessengerReclaimable == 0 && locked.Total == sizes.Total);
        }
        Check(Listing(data).SequenceEqual(before));
        Check(StorageUsage.Measure(Path.Combine(root, "no such root")) is { Total: 0, Reclaimable: 0, MessengerReclaimable: 0 });
        Console.WriteLine("PASS Storage is sized by kind from the listing and the databases' headers, sums to the whole, changes nothing, and sizes a locked Messenger database");
    }

    private static long Usage(string path) => Scalar(path, "SELECT bytes FROM media_usage WHERE id=1");
    private static long Rows(string path) => Scalar(path, "SELECT COUNT(*) FROM media");

    private static long Scalar(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private sealed record Entry(string Path, long Length, long Written);

    private static Entry[] Listing(string root) =>
        Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Order(StringComparer.Ordinal)
            .Select(path => new Entry(path, new FileInfo(path).Length, File.GetLastWriteTimeUtc(path).Ticks)).ToArray();

    // Seals by flipping bits, which is enough for a store that must hand back exactly what it was given.
    private sealed class Protector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(Xor(value));
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(Xor(value));

        private static byte[] Xor(byte[] value)
        {
            var copy = new byte[value.Length];
            for (var index = 0; index < value.Length; index++) copy[index] = (byte)(value[index] ^ 0x5A);
            return copy;
        }
    }

    private static void Check(bool value, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Storage assertion failed at StorageUsageChecks.cs:{line}");
    }
}
