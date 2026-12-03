using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// The local stores' housekeeping: the state database's cache trim, renewing a kept avatar, unreadable chat preferences,
// the notification record sweep and durable session writes. Everything here lives under the harness's own data root.
internal static class LocalStoreChecks
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(HarnessIsolation.DataRoot, "local-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await CacheTrimAsync(directory);
        await MediaRenewalAsync(directory);
        await UnreadablePreferencesAsync(directory);
        await NotificationSweepAsync(directory);
        await DurableWriteAsync(directory);
    }

    // The trim runs only past 64 cache rows. Beneath that it would remove nothing, so what has to hold is that drafts
    // and every cache row survive, and that past it exactly the newest 64 remain. The timing printed is a draft save
    // against 64 quarter-megabyte snapshots, beside what an unconditional trim costs there.
    private static async Task CacheTrimAsync(string directory)
    {
        var path = Path.Combine(directory, "state.db");
        var store = new SqlitePrivateStateStore(path, new Identity());
        var snapshot = RandomNumberGenerator.GetBytes(256 * 1024);
        for (var i = 0; i < 64; i++) await store.WriteAsync("cache:full" + i, snapshot);
        var (writesBefore, _) = SqlitePrivateStateStore.WriteTotals;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) await store.WriteAsync("draft:bench", Encoding.UTF8.GetBytes("draft " + i));
        var perWrite = timer.Elapsed.TotalMilliseconds / 20;
        Check(SqlitePrivateStateStore.WriteTotals.Writes - writesBefore == 20);
        Check(Count(path, "SELECT COUNT(*) FROM private_state WHERE key LIKE 'cache:%'") == 64);
        timer.Restart();
        for (var i = 0; i < 20; i++) Count(path, "DELETE FROM private_state WHERE key LIKE 'cache:%' AND key NOT IN (SELECT key FROM private_state WHERE key LIKE 'cache:%' ORDER BY updated DESC LIMIT 64)");
        var oldTrim = timer.Elapsed.TotalMilliseconds / 20;
        Console.WriteLine($"     draft save with 64 x 256 KB snapshots: {perWrite:0.0} ms per write; the trim it now skips cost {oldTrim:0.0} ms more");
        // Past the limit: small rows, a moment apart so their order is unambiguous. Spun to the next-but-one
        // millisecond rather than slept: a 3 ms sleep is a whole 15.6 ms timer tick on Windows.
        for (var i = 0; i < 70; i++)
        {
            await store.WriteAsync("cache:new" + i.ToString("00"), [1, 2]);
            var written = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < written + 2) Thread.SpinWait(20);
        }
        Check(Count(path, "SELECT COUNT(*) FROM private_state WHERE key LIKE 'cache:%'") == 64);
        Check(Count(path, "SELECT COUNT(*) FROM private_state WHERE key LIKE 'cache:new%' AND key >= 'cache:new06'") == 64);
        Check(await store.ReadAsync("draft:bench") is not null);
        Console.WriteLine("PASS Local stores: the cache trim runs only past 64 rows, keeps drafts and leaves exactly the newest 64");
    }

    // A renewal extends an entry that exists and does nothing for one that does not; it lands with the batched read
    // marks.
    private static async Task MediaRenewalAsync(string directory)
    {
        var path = Path.Combine(directory, "media.db");
        var cache = new MediaDiskCache(path, new Identity()) { TouchDelay = TimeSpan.FromMilliseconds(100) };
        await cache.WriteAsync("profile", "kept", [1, 2, 3], TimeSpan.FromDays(1));
        var before = Count(path, "SELECT expires FROM media");
        cache.Renew("profile", "kept", TimeSpan.FromDays(30));
        cache.Renew("profile", "never-written", TimeSpan.FromDays(30));
        var wanted = DateTimeOffset.UtcNow.AddDays(29).ToUnixTimeMilliseconds();
        for (var wait = 0; wait < 100 && Count(path, "SELECT expires FROM media") < wanted; wait++) await Task.Delay(50);
        Check(before < wanted && Count(path, "SELECT expires FROM media") >= wanted);
        Check(Count(path, "SELECT COUNT(*) FROM media") == 1);
        Check((await cache.ReadAsync("profile", "kept"))!.SequenceEqual(new byte[] { 1, 2, 3 }));
        Console.WriteLine("PASS Local stores: renewing a kept media entry extends it in the batched update and never inserts one");
    }

    // A pin file full of zeros, one oversized and one of an unknown version each read as off, and the conversation list
    // built over them still loads. None of them may throw and fail the whole page.
    private static async Task UnreadablePreferencesAsync(string directory)
    {
        var folder = Path.Combine(directory, "preferences");
        var tokens = new Tokens();
        var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var store = new LocalChatPreferenceStore(folder);
        foreach (var id in new[] { "zeros", "oversized", "future", "good" }) await store.SetAsync(profile, id, ChatSetting.Pinned, true);
        await store.SetAsync(profile, "zeros", ChatSetting.Muted, true);
        var files = Directory.GetFiles(folder);
        string FileOf(string id) => files.Single(file => Path.GetFileName(file) == NotificationIdentity.Hash(profile + "\n" + id) + ".Pinned.json");
        // The length a real pin file has, as a power cut leaves it: renamed into place, its data never written.
        await File.WriteAllBytesAsync(FileOf("zeros"), new byte[new FileInfo(FileOf("good")).Length]);
        await File.WriteAllBytesAsync(FileOf("oversized"), new byte[2048]);
        await File.WriteAllTextAsync(FileOf("future"), "{\"Version\":2,\"Value\":true}");
        var unreadable = LocalChatPreferenceStore.Unreadable;
        Check(await store.GetAsync(profile, "zeros") == new LocalChatPreferences(false, true));
        Check(await store.GetAsync(profile, "oversized") == new LocalChatPreferences());
        Check(await store.GetAsync(profile, "future") == new LocalChatPreferences());
        Check(await store.GetAsync(profile, "good") == new LocalChatPreferences(true));
        Check(LocalChatPreferenceStore.Unreadable - unreadable == 3);
        var reader = new LocalPreferenceChatReader(new Chats(["zeros", "oversized", "future", "good"]), store, tokens);
        var page = await reader.GetChatsAsync();
        Check(page.Items.Count == 4 && page.Items.Single(chat => chat.Id == "good").IsPinned && page.Items.Count(chat => chat.IsPinned) == 1);
        Check(page.Items.Single(chat => chat.Id == "zeros").IsMuted);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { await store.GetAsync(profile, "good", cancelled.Token); throw new Exception("Expected cancellation"); }
            catch (OperationCanceledException) { }
        }
        // Written through the durable path: the temporary file is gone and the value reads back.
        await store.SetAsync(profile, "good", ChatSetting.Pinned, false);
        Check(await store.GetAsync(profile, "good") == new LocalChatPreferences() && !Directory.GetFiles(folder, "*.tmp").Any());
        Console.WriteLine("PASS Local stores: an unreadable pin, mute or unread file reads as off and the conversation list still loads");
    }

    // Synthetic records and locks with back-dated times. Nothing is decrypted; the store's delete is stood in for by
    // one that removes what the store would.
    private static async Task NotificationSweepAsync(string directory)
    {
        var folder = Path.Combine(directory, "Notifications-v1");
        Directory.CreateDirectory(folder);
        var old = DateTime.UtcNow.AddDays(-20);
        string Id(int n) => NotificationIdentity.Hash("synthetic notification " + n);
        string Make(int n, string extension, bool backdate)
        {
            var file = Path.Combine(folder, Id(n) + extension);
            File.WriteAllBytes(file, [1]);
            if (backdate) File.SetLastWriteTimeUtc(file, old);
            return file;
        }
        var oldRecord = Make(1, ".protected", true); var oldRecordLock = Make(1, ".lock", true);
        var recentRecord = Make(2, ".protected", false); Make(2, ".lock", true);
        var orphanLock = Make(3, ".lock", true);
        var heldLock = Make(4, ".lock", true);
        var recentLock = Make(5, ".lock", false);
        var stranger = Path.Combine(folder, "not-a-record.protected"); File.WriteAllBytes(stranger, [1]); File.SetLastWriteTimeUtc(stranger, old);
        var deleted = new List<string>();
        Task<bool> Delete(string id, CancellationToken token)
        {
            deleted.Add(id);
            File.Delete(Path.Combine(folder, id + ".protected")); File.Delete(Path.Combine(folder, id + ".lock"));
            return Task.FromResult(true);
        }
        NotificationRecordSweep.Result result;
        // Another process holding a lock keeps it, record or not.
        using (new FileStream(heldLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            result = await NotificationRecordSweep.RunAsync(folder, DateTime.UtcNow - NotificationRecordSweep.Age, Delete, default);
        Check(result == new NotificationRecordSweep.Result(1, 1, 1));
        Check(deleted.SequenceEqual([Id(1)]) && !File.Exists(oldRecord) && !File.Exists(oldRecordLock) && !File.Exists(orphanLock));
        Check(File.Exists(recentRecord) && File.Exists(Path.Combine(folder, Id(2) + ".lock")) && File.Exists(heldLock) && File.Exists(recentLock) && File.Exists(stranger));
        // Released, the orphan goes on the next launch's sweep.
        Check(await NotificationRecordSweep.RunAsync(folder, DateTime.UtcNow - NotificationRecordSweep.Age, Delete, default) == new NotificationRecordSweep.Result(0, 1, 1));
        Check(await NotificationRecordSweep.RunAsync(Path.Combine(folder, "missing"), DateTime.UtcNow, Delete, default) == default);
        Console.WriteLine("PASS Local stores: notification records and orphan locks untouched for two weeks are swept; recent and held ones stay");
    }

    private static async Task DurableWriteAsync(string directory)
    {
        var path = Path.Combine(directory, "session.tmp");
        await DurableFile.WriteAsync(path, new byte[4096]);
        await DurableFile.WriteAsync(path, [7, 8, 9]);
        Check((await File.ReadAllBytesAsync(path)).SequenceEqual(new byte[] { 7, 8, 9 }));
        Console.WriteLine("PASS Local stores: a durable write replaces the whole temporary file");
    }

    private static long Count(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open(); using var command = db.CreateCommand(); command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
    }
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Local store assertion failed at LocalStoreChecks.cs:{line}"); }
    private sealed class Identity : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }
    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-local-store");
    }
    private sealed class Chats(string[] ids) : IChatReader
    {
        private static ChatSummary Chat(string id) => new(id, "account", "Title", "Network", "single", null, 0, false, false, false, false,
            null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(ids.Select(Chat).ToArray(), false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat(chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
