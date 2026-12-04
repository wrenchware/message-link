using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Storage;

internal static class StorageChecks
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-db-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory); var path = Path.Combine(directory, "state.db");
        var count = 0;
        try
        {
            var protector = new Protector();
            var mediaPath = Path.Combine(directory,"media.db");
            var media = new MediaDiskCache(mediaPath,protector,300);
            var photo = Encoding.UTF8.GetBytes("private-photo-content");
            await media.WriteAsync("account-a","image:1",photo,TimeSpan.FromDays(1));
            media = new MediaDiskCache(mediaPath,protector,300);
            Check((await media.ReadAsync("account-a","image:1"))!.SequenceEqual(photo));
            Check(await media.ReadAsync("account-b","image:1") is null);
            Check(await media.ReadAsync("account-a","image:1:thumbnail") is null);
            Check(!Encoding.UTF8.GetString(await File.ReadAllBytesAsync(mediaPath)).Contains("private-photo-content"));
            await media.WriteAsync("account-a","expired",photo,TimeSpan.FromSeconds(-1));
            Check(await media.ReadAsync("account-a","expired") is null);
            await media.WriteAsync("account-a","large1",new byte[100],TimeSpan.FromDays(1));
            await media.WriteAsync("account-a","large2",new byte[100],TimeSpan.FromDays(1));
            await media.WriteAsync("account-a","large3",new byte[100],TimeSpan.FromDays(1));
            Check(await media.ReadAsync("account-a","image:1") is null);
            Check(await media.ReadAsync("account-a","large3") is { Length:100 });
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = mediaPath, Pooling = false }.ToString()))
            {
                db.Open(); using var command = db.CreateCommand(); command.CommandText="SELECT SUM(length(payload)) FROM media";
                Check(Convert.ToInt64(command.ExecuteScalar()) <= 300);
                command.CommandText="UPDATE media SET payload=zeroblob(40)"; command.ExecuteNonQuery();
            }
            Check(await media.ReadAsync("account-a","large3") is null);
            Pass("media cache persists encrypted bytes, isolates profiles/variants, expires, evicts and tolerates corruption");
            var legacyMediaPath = Path.Combine(directory, "legacy-media.db");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyMediaPath, Pooling = false }.ToString()))
            {
                db.Open(); using var command = db.CreateCommand();
                command.CommandText = "CREATE TABLE media(key TEXT PRIMARY KEY,payload BLOB NOT NULL,expires INTEGER NOT NULL,accessed INTEGER NOT NULL); PRAGMA user_version=1;";
                command.ExecuteNonQuery();
                // Accessed now, not at zero: a read of an entry not marked for a minute queues a batched mark two
                // seconds later, which would reopen the database after the cleanup below and leave a folder behind on
                // every run.
                command.CommandText = "INSERT INTO media VALUES($key,$payload,$expires,$accessed)";
                command.Parameters.AddWithValue("$accessed", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("$key", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic\nlegacy"))));
                command.Parameters.AddWithValue("$payload", await protector.ProtectAsync(photo));
                command.Parameters.AddWithValue("$expires", DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds());
                command.ExecuteNonQuery();
            }
            var upgraded = new MediaDiskCache(legacyMediaPath, protector, 300);
            Check((await upgraded.ReadAsync("synthetic", "legacy"))!.SequenceEqual(photo));
            await upgraded.WriteAsync("synthetic", "legacy", new byte[75], TimeSpan.FromDays(1));
            var concurrent = new MediaDiskCache(legacyMediaPath, protector, 300);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(i => (i % 2 == 0 ? upgraded : concurrent)
                .WriteAsync("synthetic", "item" + i, new byte[85], TimeSpan.FromDays(1))));
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyMediaPath, Pooling = false }.ToString()))
            {
                db.Open(); using var command = db.CreateCommand();
                command.CommandText = "PRAGMA user_version";
                Check(Convert.ToInt32(command.ExecuteScalar()) == 2);
                command.CommandText = "SELECT bytes FROM media_usage WHERE id=1";
                var tracked = Convert.ToInt64(command.ExecuteScalar());
                command.CommandText = "SELECT COALESCE(SUM(length(payload)),0) FROM media";
                Check(tracked == Convert.ToInt64(command.ExecuteScalar()) && tracked <= 300);
                command.CommandText = "DELETE FROM media"; command.ExecuteNonQuery();
                command.CommandText = "SELECT bytes FROM media_usage WHERE id=1";
                Check(Convert.ToInt64(command.ExecuteScalar()) == 0);
            }
            Pass("media v1 migrates without losing payloads; transactional usage stays exact through replacements, concurrent writers, eviction and deletion");
            var parallelProtector = new ParallelReadProtector(protector);
            var parallelCache = new MediaDiskCache(Path.Combine(directory, "parallel-media.db"), parallelProtector);
            await parallelCache.WriteAsync("synthetic", "a", photo, TimeSpan.FromDays(1));
            await parallelCache.WriteAsync("synthetic", "b", photo, TimeSpan.FromDays(1));
            var firstRead = parallelCache.ReadAsync("synthetic", "a");
            var secondRead = parallelCache.ReadAsync("synthetic", "b");
            try { await parallelProtector.BothReading.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { parallelProtector.Release.TrySetResult(); }
            Check((await firstRead)!.SequenceEqual(photo) && (await secondRead)!.SequenceEqual(photo));
            Pass("independent cached media decryptions do not hold the database gate");
            var store = new SqlitePrivateStateStore(path, protector);
            await store.WriteAsync("draft:one", Encoding.UTF8.GetBytes("private-test-message"));
            store = new(path, protector);
            Check(Encoding.UTF8.GetString((await store.ReadAsync("draft:one"))!) == "private-test-message");
            Check(!Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path)).Contains("private-test-message"));
            Pass("encrypted payload persists across reopen");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA user_version";
                Check(Convert.ToInt32(cmd.ExecuteScalar()) == 1);
            }
            Pass("schema migration version is recorded");
            await store.WriteAsync("draft:one", Encoding.UTF8.GetBytes("replacement"));
            Check(Encoding.UTF8.GetString((await store.ReadAsync("draft:one"))!) == "replacement");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try { await store.WriteAsync("draft:one", [1], cancelled.Token); throw new Exception("Expected cancellation"); } catch (OperationCanceledException) { }
            }
            Check(Encoding.UTF8.GetString((await store.ReadAsync("draft:one"))!) == "replacement");
            Pass("atomic replacement and cancelled writes preserve prior state");
            for (var i = 0; i < 66; i++) await store.WriteAsync("cache:" + i, [1, 2]);
            Check(await store.ReadAsync("draft:one") is not null);
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM private_state WHERE key LIKE 'cache:%'"; Check(Convert.ToInt32(cmd.ExecuteScalar()) == 64);
            }
            Pass("cache eviction preserves drafts");
            // A copy kept current while closed keeps its place in that order: written in place, the oldest copy
            // is still the oldest, so the next new copy pushes it out rather than one that was opened since.
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open(); using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE private_state SET updated = CAST(substr(key, 7) AS INTEGER) WHERE key LIKE 'cache:%'"; cmd.ExecuteNonQuery();
            }
            await store.WriteInPlaceAsync("cache:2", [9, 9]);
            Check((await store.ReadAsync("cache:2"))!.SequenceEqual(new byte[] { 9, 9 }));
            await store.WriteAsync("cache:66", [1, 2]);
            Check(await store.ReadAsync("cache:2") is null && await store.ReadAsync("cache:3") is not null && await store.ReadAsync("cache:66") is not null);
            await store.WriteInPlaceAsync("cache:new", [3]);
            Check((await store.ReadAsync("cache:new"))!.SequenceEqual(new byte[] { 3 }));
            Pass("a copy written in place keeps its place among the saved copies, and new contents");
            var state = new PrivateState(store, new Tokens("one")); var sender = new Sender();
            var message = new ChatMessage("m", "chat", "sender", "Person", DateTimeOffset.UtcNow, "1", "cached text", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
            var chat = new ChatSummary("chat", "a", "Title", "Network", "single", DateTimeOffset.UtcNow, 0, false, false, false, false, null, message, [], null, null, ChatCapabilities.Unknown, [], 0);
            var savedCopies = new SavedThreadCopies(state);
            await savedCopies.WriteAsync("chat", new([message], "epoch.3", true));
            var cached = await new SavedThreadCopies(state).ReadAsync("chat");
            Check(cached?.Messages.Single().Text == "cached text" && cached.Revision == "epoch.3" && cached.MoreOlder);
            Pass("a saved thread copy restores its messages, its revision and whether more lie before them");
            var held = new HeldCopies();
            held.Hold("chat", cached!.Messages);
            using (var offline = new ConversationViewModel(new OfflineReader(chat), new ConversationCache(), copies: held))
            {
                await offline.OpenAsync(chat);
                Check(offline.Messages.Single().Message.Text == "cached text" && offline.IsWaitingForInitialRecovery && offline.StatusIsAdvisory);
            }
            Pass("disconnected open shows the held thread copy and waits for the service");
            using var outbox = new Outbox(sender);
            using (var composer = new ComposerViewModel(sender, outbox, privateState: state))
            {
                await composer.SelectAsync("chat"); composer.Text = "saved draft"; Check(await composer.FlushDraftsAsync());
                await composer.SelectAsync("second"); composer.Text = "other draft"; await composer.FlushDraftsAsync();
            }
            using (var composer = new ComposerViewModel(sender, outbox, privateState: state))
            {
                await composer.SelectAsync("chat"); Check(composer.Text == "saved draft");
                await composer.SelectAsync("second"); Check(composer.Text == "other draft");
            }
            Pass("composer restart restores chat-scoped drafts");
            var countingStore = new TestState();
            using (var composer = new ComposerViewModel(sender, outbox, privateState: new PrivateState(countingStore, new Tokens("draft-cost"))))
            {
                foreach (var id in new[] { "one", "two", "three", "four" })
                { await composer.SelectAsync(id); composer.Text = "draft for " + id; }
                Check(await composer.FlushDraftsAsync());
                // A pause in typing saves the conversation being written, not every draft the session has loaded: each
                // one is an encrypted transaction of its own and the composer stutters while they run.
                countingStore.Writes = 0;
                composer.Text = "draft for four, still being written";
                for (var wait = 0; wait < 100 && countingStore.Writes == 0; wait++) await Task.Delay(50);
                Check(countingStore.Writes == 1);
                // Leaving a conversation writes that conversation, and restores the next one from memory.
                countingStore.Writes = 0;
                await composer.SelectAsync("one");
                Check(countingStore.Writes == 1 && composer.Text == "draft for one");
            }
            using (var composer = new ComposerViewModel(sender, outbox, privateState: new PrivateState(countingStore, new Tokens("draft-cost"))))
            {
                await composer.SelectAsync("four"); Check(composer.Text == "draft for four, still being written");
                await composer.SelectAsync("two"); Check(composer.Text == "draft for two");
            }
            Pass("a pause in typing and a conversation switch each save one draft, and both survive a restart");
            var tidyStore = new TestState();
            var tidyState = new PrivateState(tidyStore, new Tokens("draft-tidy"));
            using (var composer = new ComposerViewModel(sender, outbox, privateState: tidyState))
            {
                await composer.SelectAsync("written-in"); composer.Text = "text never sent";
                await composer.SelectAsync("only-opened");
                await composer.SelectAsync(null);
                Check(await composer.FlushDraftsAsync());
                // Opening a conversation and writing nothing in it leaves nothing behind: a row per conversation ever
                // opened would make the composer rewrite a hundred empty drafts after every pause in typing.
                Check((await tidyStore.KeysAsync("draft:")).Count == 1);
                // A row an earlier version left for a conversation with nothing in it is removed when the drafts are
                // counted.
                var profile = (await tidyState.ProfileAsync())!;
                await tidyState.WriteAsync(profile, "draft", "left-by-an-earlier-version", new { Text = "", ReplyId = (string?)null, ReplyPreview = (string?)null });
                Check((await tidyStore.KeysAsync("draft:")).Count == 2);
                Check(await composer.TidySavedDraftsAsync() == 1);
                Check((await tidyStore.KeysAsync("draft:")).Count == 1);
                // Clearing takes every saved draft off this PC.
                Check(await composer.ClearSavedDraftsAsync());
                Check((await tidyStore.KeysAsync("draft:")).Count == 0);
            }
            using (var composer = new ComposerViewModel(sender, outbox, privateState: tidyState))
            { await composer.SelectAsync("written-in"); Check(composer.Text == ""); }
            Pass("an empty draft is never stored, stale empty rows are swept, and clearing removes the rest");

            var unreadableStore = new TestState();
            var unreadableState = new PrivateState(unreadableStore, new Tokens("draft-unreadable"));
            using (var composer = new ComposerViewModel(sender, outbox, privateState: unreadableState))
            { await composer.SelectAsync("kept"); composer.Text = "draft that must survive"; Check(await composer.FlushDraftsAsync()); }
            unreadableStore.FailReads = true;
            using (var composer = new ComposerViewModel(sender, outbox, privateState: unreadableState))
            {
                // A launch whose reads fail: the startup sweep, then opening the conversation and leaving it untouched.
                Check(await composer.TidySavedDraftsAsync() == 0);
                await composer.SelectAsync("kept"); Check(composer.Text == "");
                await composer.SelectAsync("other");
                await composer.SelectAsync(null);
                await composer.FlushDraftsAsync();
                Check((await unreadableStore.KeysAsync("draft:")).Count == 1 && unreadableStore.Deletes == 0);
            }
            unreadableStore.FailReads = false;
            using (var composer = new ComposerViewModel(sender, outbox, privateState: unreadableState))
            { await composer.SelectAsync("kept"); Check(composer.Text == "draft that must survive"); }
            Pass("a draft that cannot be read is neither swept at launch nor replaced by the empty box it failed to load into");

            using (var main = new ComposerViewModel(sender, outbox, privateState: state))
            using (var window = new ComposerViewModel(sender, outbox, privateState: state))
            {
                await main.SelectAsync("chat"); main.Text = "handed over";
                Check(await main.ReleaseAsync("chat") && !main.HasConversation);
                await window.SelectAsync("chat"); Check(window.Text == "handed over");
                window.Text = "edited in window"; Check(await window.FlushDraftsAsync());
                await main.SelectAsync("second"); main.Text = "other draft"; Check(await main.FlushDraftsAsync());
                Check(await window.ReleaseAsync("chat"));
                await main.SelectAsync("chat"); Check(main.Text == "edited in window");
                main.Text = "saved draft"; Check(await main.FlushDraftsAsync());
            }
            Pass("a conversation handed to another window keeps that window's draft");
            var delayedStore = new TestState();
            using (var composer = new ComposerViewModel(sender, outbox, privateState: new PrivateState(delayedStore, new Tokens("selection-race"))) { IsLive = true })
            {
                await composer.SelectAsync("race-a"); composer.Text = "draft for A";
                delayedStore.BlockWrites = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var switching = composer.SelectAsync("race-b");
                Check(!composer.IsReady && composer.IsReadOnly && composer.HasConversation && !composer.SendCommand.CanExecute(null) && !composer.CanSendOrQueue);
                await composer.SendOrQueueAsync();
                Check(sender.Sends == 0);
                delayedStore.BlockWrites.SetResult(); await switching;
                Check(composer.IsReady && !composer.IsReadOnly && composer.HasConversation && composer.Text == "");
            }
            Pass("conversation switch revokes the prior send target before draft persistence yields");
            var failingStore = new TestState();
            using (var composer = new ComposerViewModel(sender, outbox, privateState: new PrivateState(failingStore, new Tokens("failed-handoff"))))
            {
                await composer.SelectAsync("handoff"); composer.Text = "keep this draft"; failingStore.FailWrites = true;
                Check(!await composer.ReleaseAsync("handoff"));
                Check(composer.HasConversation && composer.IsReady && composer.Text == "keep this draft");
            }
            Pass("failed draft persistence aborts handoff and keeps the in-memory owner");
            using (var composer = new ComposerViewModel(sender, outbox, privateState: new PrivateState(store, new Tokens("two"))))
            { await composer.SelectAsync("chat"); Check(composer.Text == ""); }
            Pass("different credential cannot restore another profile draft");
            using (var composer = new ComposerViewModel(sender, outbox, privateState: state))
            {
                await composer.SelectAsync("chat"); composer.IsLive = true;
                sender.OnSend = async () =>
                {
                    var saved = await state.ReadAsync<JsonElement>((await state.ProfileAsync())!, "draft", "chat");
                    Check(saved.GetProperty("Text").GetString() == "");
                };
                await composer.SendCommand.ExecuteAsync(null); Check(sender.Sends == 1);
            }
            using (var composer = new ComposerViewModel(sender, outbox, privateState: state))
            { await composer.SelectAsync("chat"); Check(composer.Text == ""); }
            Pass("draft is cleared before dispatch and not restored after uncertain send");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            { db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA user_version=99"; cmd.ExecuteNonQuery(); }
            try { await store.ReadAsync("draft:one"); throw new Exception("Expected future version rejection"); } catch (InvalidDataException) { }
            Pass("newer schema rejected without destructive migration");
        }
        finally { foreach (var file in Directory.GetFiles(directory)) File.Delete(file); Directory.Delete(directory); }
        Console.WriteLine($"{count} storage checks passed.");
        void Pass(string message) { count++; Console.WriteLine("PASS Storage: " + message); }
    }
    private static void Check(bool value) { if (!value) throw new Exception("Storage assertion failed"); }
    private sealed class Protector : IStateProtector
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public Task<byte[]> ProtectAsync(byte[] value)
        {
            var output = new byte[value.Length + 28]; RandomNumberGenerator.Fill(output.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16); aes.Encrypt(output.AsSpan(0, 12), value, output.AsSpan(28), output.AsSpan(12, 16)); return Task.FromResult(output);
        }
        public Task<byte[]> UnprotectAsync(byte[] value)
        {
            var output = new byte[value.Length - 28]; using var aes = new AesGcm(key, 16);
            aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), output); return Task.FromResult(output);
        }
    }
    private sealed class Tokens(string value) : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(value);
    }
    private sealed class TestState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public TaskCompletionSource? BlockWrites;
        public bool FailWrites, FailReads;
        public int Writes;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) =>
            FailReads ? Task.FromException<byte[]?>(new IOException("synthetic read failure")) : Task.FromResult(values.GetValueOrDefault(key));
        public async Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            if (BlockWrites is { } gate) { await gate.Task.WaitAsync(cancellationToken); BlockWrites = null; }
            if (FailWrites) throw new IOException("synthetic write failure");
            Writes++;
            values[key] = value;
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); Deletes++; return Task.CompletedTask; }
        public int Deletes;
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray());
    }
    private sealed class ParallelReadProtector(IStateProtector inner) : IStateProtector
    {
        private int reading;
        public TaskCompletionSource BothReading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<byte[]> ProtectAsync(byte[] bytes) => inner.ProtectAsync(bytes);
        public async Task<byte[]> UnprotectAsync(byte[] bytes)
        {
            if (Interlocked.Increment(ref reading) == 2) BothReading.TrySetResult();
            await Release.Task;
            return await inner.UnprotectAsync(bytes);
        }
    }
    private sealed class Sender : IMessageSender
    {
        public int Sends; public Func<Task>? OnSend;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public async Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; if (OnSend is not null) await OnSend(); throw new SendException(true, "simulated uncertainty"); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class OfflineReader(ChatSummary chat) : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([chat], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chat);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            throw new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.NotReady, "Messenger is reconnecting.");
    }
}
