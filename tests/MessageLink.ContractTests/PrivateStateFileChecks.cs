using Microsoft.Data.Sqlite;
using MessageLink.Client;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using static SharedRig;

// The window's protected state as a client keeps it: the replica's file held open in the write-ahead log, so a read is
// not queued behind the writes ahead of it and writes from many threads all land. Nothing touches a provider, an
// account or the person's data.
internal static class PrivateStateFileChecks
{
    public static async Task RunAsync()
    {
        await ReadBesideWriteAsync();
        await ManyWritersAsync();
        await ListMigratesAsync();
        await ListRowsAsync();
        await ListOffCallerAsync();
        await ListFailedBatchAsync();
        await ListTwoSaversAsync();
        await CopyOffCallerAsync();
        await CopyOrderAsync();
        await CopyFailedLaterAsync();
        await ListMigrationFailsAsync();
        await BatchTrimsAsync();
        await LetGoAsync();
        Console.WriteLine("13 private state file checks passed.");
    }

    // ---- A conversation's saved copy (ConversationCache) ----

    private static HistorySnapshot Copy(int messages, string chat = "c1") =>
        new(Chat(chat), [.. Enumerable.Range(0, messages).Select(i => Chat($"{chat}-{i}").Preview! with { Id = $"m{i}", ChatId = chat })], "cursor", true, new HashSet<string>());

    // An open conversation's thousand messages are serialized away from the thread that asks for the save.
    private static async Task CopyOffCallerAsync()
    {
        var cache = new ConversationCache(new PrivateState(new Batches(), () => Task.FromResult<string?>(Profile)));
        var copy = Copy(ConversationCache.MaxMessages);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var saving = cache.SaveAsync(copy);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await saving;
        Check((await cache.ReadSavedAsync("c1"))?.Messages.Count == ConversationCache.MaxMessages, "the copy was not saved");
        Check(allocated < 64 * 1024, $"the caller's thread allocated {allocated / 1024} KB saving a thousand messages");
        Console.WriteLine($"PASS Saving a conversation's thousand messages allocates {allocated / 1024} KB on the caller's thread; the copy is serialized off it");
    }

    // A long copy asked for first and a short one after: the short one, asked for last, is what stays, though the long
    // one finishes serializing later.
    private static async Task CopyOrderAsync()
    {
        var cache = new ConversationCache(new PrivateState(new Batches(), () => Task.FromResult<string?>(Profile)));
        for (var round = 0; round < 5; round++)
        {
            var older = cache.SaveAsync(Copy(ConversationCache.MaxMessages));
            var newer = cache.SaveAsync(Copy(3));
            await Task.WhenAll(older, newer);
            Check((await cache.ReadSavedAsync("c1"))?.Messages.Count == 3, "an earlier save landed over a later one");
        }
        Console.WriteLine("PASS A conversation's later saved copy is never overwritten by an earlier one that finished serializing after it");
    }

    // A later copy whose write failed leaves the earlier one, still on its way, free to land.
    private static async Task CopyFailedLaterAsync()
    {
        var store = new Batches { Refuse = json => json.Length < 20_000 };
        var cache = new ConversationCache(new PrivateState(store, () => Task.FromResult<string?>(Profile)));
        var older = cache.SaveAsync(Copy(ConversationCache.MaxMessages));
        var newer = cache.SaveAsync(Copy(3));
        await Task.WhenAll(older, newer);
        Check((await cache.ReadSavedAsync("c1"))?.Messages.Count == ConversationCache.MaxMessages, "a later copy that failed to write kept an earlier one out");
        Console.WriteLine("PASS A conversation's later copy that fails to write does not keep the earlier one from landing");
    }

    // The older build's saved list is drawn even when moving it into rows fails, and moved at the next save.
    private static async Task ListMigrationFailsAsync()
    {
        var store = new Batches();
        var state = new PrivateState(store, () => Task.FromResult<string?>(Profile));
        await state.WriteAsync(Profile, "cache", "chats", new[] { Chat("a"), Chat("b") });
        store.Refuse = _ => true;
        Check(Ids(await new SavedChatList(state).ReadAsync(Profile)).SequenceEqual(["a", "b"]), "a failed move hid the saved list");
        store.Refuse = null;
        var list = new SavedChatList(state);
        await list.SaveAsync(Profile, [Chat("a"), Chat("b")]);
        Check(await state.ReadAsync<ChatSummary[]>(Profile, "cache", "chats") is null && Ids(await new SavedChatList(state).ReadAsync(Profile)).SequenceEqual(["a", "b"]),
            "the next save did not finish the move");
        Console.WriteLine("PASS The older saved list is drawn when moving it into rows fails, and the next save finishes the move");
    }

    // A batch keeps the expendable copies to the newest 64, as a single write does, in a replica and in state.db.
    private static async Task BatchTrimsAsync()
    {
        using var server = new TestServer();
        using (var device = new TestClient(server, server.Folder.Sub("device")))
        {
            await device.Replica.WriteBatchAsync([.. Enumerable.Range(0, 70).Select(i => ($"cache:{i:D2}", (byte[]?)[1]))]);
            Check((await device.Replica.KeysAsync("cache:")).Count == 64, "a replica batch kept more than 64 copies");
        }
        var stateDb = new MessageLink.Storage.SqlitePrivateStateStore(server.Folder.Sub("state.db"), new FailingProtector());
        await stateDb.WriteBatchAsync([.. Enumerable.Range(0, 70).Select(i => ($"cache:{i:D2}", (byte[]?)[1]))]);
        Check((await stateDb.KeysAsync("cache:")).Count == 64, "a state.db batch kept more than 64 copies");
        Console.WriteLine("PASS A batch keeps the expendable copies to the newest 64, in a replica and in state.db");
    }

    // A replica let go while a write still holds its gate lets go of its file once that write ends, and after a read
    // made past it.
    private static async Task LetGoAsync()
    {
        using var server = new TestServer();
        var protector = new HeldProtector();
        var folder = server.Folder.Sub("device");
        var file = Path.Combine(folder, ReplicatedStateStore.FolderName, ReplicatedStateStore.LocalServer, ReplicatedStateStore.FileName);
        using var device = new TestClient(server, folder, protector: protector);
        var replica = device.Replica;
        await replica.WriteAsync("cache:a", [1]);
        protector.Hold();
        var writing = replica.WriteAsync("cache:b", [2]);
        await Until(() => protector.Waiting, "the write holding the gate");
        await Task.Run(replica.Dispose);
        protector.Release();
        await writing;
        Check(Unheld(file), "the replica's file was held after the write Dispose stopped waiting for");
        Check((await replica.ReadAsync("cache:b"))!.SequenceEqual(new byte[] { 2 }) && Unheld(file), "a read past Dispose kept the file open");
        Console.WriteLine("PASS A replica let go while a write holds its gate lets go of its file when the write ends, and a read past it leaves nothing open");

        static bool Unheld(string path)
        {
            try { using var only = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return true; }
            catch (IOException) { return false; }
        }
    }

    // ---- The saved conversation list (SavedChatList) ----

    private static ChatSummary Chat(string id, string title = "Title", int unread = 0) =>
        new(id, "account", title, "Network", "single", new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), unread, false, false, false, false, null,
            new ChatMessage("m-" + id, id, "sender", "Someone", new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), "1", "The last thing said in " + id + new string('.', 200), "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>())),
            [], null, null, ChatCapabilities.Unknown, [], 2);

    private static string[] Ids(IEnumerable<ChatSummary>? chats) => chats?.Select(chat => chat.Id).ToArray() ?? [];

    // An older build's one blob is read once, moved into rows in the same batch that removes it, and read back from the
    // rows in its order after.
    private static async Task ListMigratesAsync()
    {
        using var server = new TestServer();
        using var device = new TestClient(server, server.Folder.Sub("device"));
        ChatSummary[] old = [Chat("c"), Chat("a"), Chat("b")];
        await device.State.WriteAsync(Profile, "cache", "chats", old);
        var read = await new SavedChatList(device.State).ReadAsync(Profile);
        Check(Ids(read).SequenceEqual(["c", "a", "b"]) && read![0].Preview!.Text == old[0].Preview!.Text, "the blob was not read as the list");
        Check(await device.State.ReadAsync<ChatSummary[]>(Profile, "cache", "chats") is null, "the blob stayed after its rows were written");
        Check(Ids(await new SavedChatList(device.State).ReadAsync(Profile)).SequenceEqual(["c", "a", "b"]), "the rows did not read back in the blob's order");
        // Another profile's list is its own.
        Check(await new SavedChatList(device.State).ReadAsync("another-profile") is null);
        Console.WriteLine("PASS The saved list's older blob is read once, moved into a row per conversation and an index in the batch that removes it, and read back from the rows in its order");
    }

    // A save writes only what changed: one row for one conversation's change, the index alone for a move, a removal
    // with the index.
    private static async Task ListRowsAsync()
    {
        var store = new Batches();
        var state = new PrivateState(store, () => Task.FromResult<string?>(Profile));
        var list = new SavedChatList(state);
        ChatSummary[] chats = [.. Enumerable.Range(0, 300).Select(i => Chat($"c{i:D3}"))];
        await list.SaveAsync(Profile, chats);
        // Every row, the index, and the blob an older build may have left, removed.
        Check(store.Last.Count == 302 && store.Last.Count(change => change.Value is null) == 1, $"the first save wrote {store.Last.Count}");
        chats[7] = chats[7] with { UnreadCount = 3 };
        await list.SaveAsync(Profile, [.. chats]);
        Check(store.Last.Count == 1 && store.Last[0].Key == PrivateState.KeyOf(Profile, SavedChatList.Category, "row:c007"), "a change to one conversation wrote more than its row");
        // An equal copy (a provider's read of the same conversation) writes nothing.
        var batches = store.Count;
        chats[8] = chats[8] with { };
        await list.SaveAsync(Profile, [.. chats]);
        Check(store.Count == batches, "an unchanged conversation was written again");
        // Moved to the top: only the index.
        ChatSummary[] moved = [chats[9], .. chats.Where((_, i) => i != 9)];
        await list.SaveAsync(Profile, moved);
        Check(store.Last.Count == 1 && store.Last[0].Key == PrivateState.KeyOf(Profile, SavedChatList.Category, "index"), "a move wrote rows");
        // Gone: its row removed with the index.
        await list.SaveAsync(Profile, moved[1..]);
        Check(store.Last.Count == 2 && store.Last.Any(change => change.Key == PrivateState.KeyOf(Profile, SavedChatList.Category, "row:c009") && change.Value is null));
        var read = await new SavedChatList(state).ReadAsync(Profile);
        Check(Ids(read).SequenceEqual(Ids(moved[1..])) && read![7].Id == "c007" && read[7].UnreadCount == 3, "the rows did not read back as the last list saved");
        // A list the next run saves before reading removes the rows its index named that are gone.
        var next = new SavedChatList(state);
        await next.SaveAsync(Profile, moved[1..11]);
        Check(Ids(await new SavedChatList(state).ReadAsync(Profile)).SequenceEqual(Ids(moved[1..11])) && store.Keys(SavedChatList.Category).Count == 11,
            "a save before any read left rows its index no longer names");
        Console.WriteLine("PASS The saved list writes one row for one conversation's change, nothing for an equal copy, the index alone for a move and a removal with it, and a run's first save clears what its index no longer names");
    }

    // The caller (the interface thread) only hands the list over: the rows are serialized and compared elsewhere.
    private static async Task ListOffCallerAsync()
    {
        var state = new PrivateState(new Batches(), () => Task.FromResult<string?>(Profile));
        var list = new SavedChatList(state);
        ChatSummary[] chats = [.. Enumerable.Range(0, 300).Select(i => Chat($"c{i:D3}"))];
        var before = GC.GetAllocatedBytesForCurrentThread();
        var saving = list.SaveAsync(Profile, chats);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await saving;
        Check(allocated < 16 * 1024, $"the caller's thread allocated {allocated / 1024} KB handing over the list");
        Console.WriteLine($"PASS Handing a 300-conversation list to be saved allocates {allocated / 1024} KB on the caller's thread; the rows are serialized off it");
    }

    // A batch that fails part way leaves the list as it was before it, whole, and the next save writes what it must.
    private static async Task ListFailedBatchAsync()
    {
        using var server = new TestServer();
        var protector = new FailingProtector();
        using (var device = new TestClient(server, server.Folder.Sub("device"), protector: protector))
            await FailedBatchOverAsync(device.State, device.Replica, protector);
        // state.db's store, the sample conversations' and a server's own.
        var file = new FailingProtector();
        var stateDb = new MessageLink.Storage.SqlitePrivateStateStore(server.Folder.Sub("state.db"), file);
        await FailedBatchOverAsync(new PrivateState(stateDb, () => Task.FromResult<string?>(Profile)), stateDb, file);
        Console.WriteLine("PASS A saved-list batch that fails part way leaves the list before it whole, in a replica and in state.db, and the next save writes the new one and nothing else");
    }

    private static async Task FailedBatchOverAsync(PrivateState state, IPrivateStateStore store, FailingProtector protector)
    {
        var list = new SavedChatList(state);
        ChatSummary[] first = [Chat("a"), Chat("b"), Chat("c")];
        await list.SaveAsync(Profile, first);
        protector.FailAfter = 1;
        var failed = false;
        try { await list.SaveAsync(Profile, [Chat("a", "New"), Chat("b", "New"), Chat("d")]); }
        catch (System.Security.Cryptography.CryptographicException) { failed = true; }
        Check(failed, "the failing batch did not fail");
        var read = await new SavedChatList(state).ReadAsync(Profile);
        Check(Ids(read).SequenceEqual(["a", "b", "c"]) && read!.All(chat => chat.Title == "Title"), "a failed batch left part of itself");
        protector.FailAfter = null;
        await list.SaveAsync(Profile, [Chat("a", "New"), Chat("d")]);
        read = await new SavedChatList(state).ReadAsync(Profile);
        Check(Ids(read).SequenceEqual(["a", "d"]) && read![0].Title == "New" && (await store.KeysAsync(SavedChatList.Category + ":")).Count == 3,
            "the save after a failed one did not write the list whole");
    }

    // Two threads saving at once: the rows and the index always agree on one of the lists.
    private static async Task ListTwoSaversAsync()
    {
        using var server = new TestServer();
        using var device = new TestClient(server, server.Folder.Sub("device"));
        var list = new SavedChatList(device.State);
        ChatSummary[] one = [.. Enumerable.Range(0, 40).Select(i => Chat($"one{i}"))], two = [.. Enumerable.Range(0, 30).Select(i => Chat($"two{i}"))];
        for (var round = 0; round < 10; round++)
        {
            await Task.WhenAll(Task.Run(() => list.SaveAsync(Profile, one)), Task.Run(() => list.SaveAsync(Profile, two)));
            var ids = Ids(await new SavedChatList(device.State).ReadAsync(Profile));
            Check(ids.SequenceEqual(Ids(one)) || ids.SequenceEqual(Ids(two)), "two saves at once left a mix");
            Check((await device.Replica.KeysAsync(SavedChatList.Category + ":")).Count == ids.Length + 1, "two saves at once left rows the index does not name");
        }
        Console.WriteLine("PASS Two threads saving the list at once leave the rows and the index agreeing on one of the lists, ten times over");
    }

    // An in-memory store that records each batch it is handed.
    private sealed class Batches : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);
        public IReadOnlyList<(string Key, byte[]? Value)> Last { get; private set; } = [];
        public int Count { get; private set; }
        public IReadOnlyList<string> Keys(string category) { lock (values) return values.Keys.Where(key => key.StartsWith(category + ":", StringComparison.Ordinal)).ToArray(); }
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.GetValueOrDefault(key)); }
        // What makes a write or a batch fail, for the checks of a failed one.
        public Func<byte[], bool>? Refuse { get; set; }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            if (Refuse?.Invoke(value) == true) throw new IOException("The disk is full.");
            lock (values) values[key] = value;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (values) values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray()); }
        public Task WriteBatchAsync(IReadOnlyList<(string Key, byte[]? Value)> changes, CancellationToken cancellationToken = default)
        {
            if (changes.Any(change => change.Value is { } value && Refuse?.Invoke(value) == true)) throw new IOException("The disk is full.");
            lock (values)
            {
                foreach (var (key, value) in changes) { if (value is null) values.Remove(key); else values[key] = value; }
                Last = [.. changes];
                Count++;
            }
            return Task.CompletedTask;
        }
    }

    // Seals by xor, and when told, fails every seal after that many more.
    private sealed class FailingProtector : IStateProtector
    {
        public int? FailAfter { get; set; }
        public Task<byte[]> ProtectAsync(byte[] value)
        {
            if (FailAfter is { } left)
            {
                if (left <= 0) throw new System.Security.Cryptography.CryptographicException("sealing failed");
                FailAfter = left - 1;
            }
            return Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        }
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    // A conversation opening reads its saved copy while the list's save is sealing its rows: the read answers from the
    // last commit at once, never waiting behind the write's whole turn of the replica's gate.
    private static async Task ReadBesideWriteAsync()
    {
        using var server = new TestServer();
        var protector = new HeldProtector();
        using var device = new TestClient(server, server.Folder.Sub("device"), protector: protector);
        var replica = device.Replica;
        await replica.WriteAsync("cache:opened", [1, 2, 3]);
        protector.Hold();
        var writing = replica.WriteAsync("cache:list", [4, 5, 6]);
        await Until(() => protector.Waiting, "the write sealing its value under the gate");
        var read = replica.ReadAsync("cache:opened");
        var keys = replica.KeysAsync("cache:o");
        // The key being written, and a listing that would name it, wait for the write: whoever started it reads what it
        // wrote.
        var own = replica.ReadAsync("cache:list");
        var ownKeys = replica.KeysAsync("cache:");
        var first = await Task.WhenAny(Task.WhenAll(read, keys), Task.Delay(TimeSpan.FromSeconds(3)));
        var ownEarly = own.IsCompleted || ownKeys.IsCompleted;
        protector.Release();
        await writing;
        Check(first != writing && read.IsCompletedSuccessfully && (await read)!.SequenceEqual(new byte[] { 1, 2, 3 }), "a read waited behind a write in progress");
        Check((await keys).SequenceEqual(["cache:opened"]), "the keys read beside the write saw more than its last commit");
        Check(!ownEarly && (await own)!.SequenceEqual(new byte[] { 4, 5, 6 }) && (await ownKeys).SequenceEqual(["cache:list", "cache:opened"]),
            "a read of a key being written did not wait for its write");
        Console.WriteLine("PASS A replica read and a key listing answer from the last commit while a write of another key holds the replica's gate; a read of the key being written waits and reads it");
    }

    // Writes from many threads at once over the one connection, each landing whole, with the file in the write-ahead
    // log.
    private static async Task ManyWritersAsync()
    {
        using var server = new TestServer();
        var folder = server.Folder.Sub("device");
        using (var device = new TestClient(server, folder))
        {
            var replica = device.Replica;
            await Task.WhenAll(Enumerable.Range(0, 64).Select(i => Task.Run(async () =>
            {
                await replica.WriteAsync($"cache:{i:D2}", BitConverter.GetBytes(i));
                Check((await replica.ReadAsync($"cache:{i:D2}"))!.SequenceEqual(BitConverter.GetBytes(i)), "a write was not there to read after it");
            })));
            Check((await replica.KeysAsync("cache:")).Count == 64, "writes from many threads were lost");
        }
        var file = Path.Combine(folder, ReplicatedStateStore.FolderName, ReplicatedStateStore.LocalServer, ReplicatedStateStore.FileName);
        Check(File.Exists(file), "the replica is not where the window keeps it");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        Check((string?)command.ExecuteScalar() == "wal", "the replica is not in the write-ahead log");
        command.CommandText = "SELECT COUNT(*) FROM rows WHERE key LIKE 'cache:%'";
        Check(Convert.ToInt32(command.ExecuteScalar()) == 64, "the replica's file lost rows when its store let it go");
        Console.WriteLine("PASS 64 writes from as many threads over the replica's one connection all land, read back at once and in the file after the store lets it go, in the write-ahead log");
    }

    // Seals by xor, and when held, waits in its seal until let go: a write held there holds the replica's gate.
    private sealed class HeldProtector : IStateProtector
    {
        private TaskCompletionSource? held;
        private volatile bool waiting;
        public bool Waiting => waiting;
        public void Hold() => held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => held?.TrySetResult();
        public async Task<byte[]> ProtectAsync(byte[] value)
        {
            if (held is { } gate) { waiting = true; await gate.Task; }
            return value.Select(b => (byte)(b ^ 0x5A)).ToArray();
        }
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    private static void Check(bool condition, string what = "a private state file check", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new InvalidOperationException($"Private state file check failed at line {line}: {what}");
    }
}
