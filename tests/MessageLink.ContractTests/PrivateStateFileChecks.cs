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
        await ListMigratesLegacyRowsAsync();
        await ListRowsAsync();
        await ListFollowedPositionWithBucketAsync();
        await ListOffCallerAsync();
        await ListFailedBatchAsync();
        await ListTwoSaversAsync();
        await ListParallelDecodeAsync();
        await CopyOffCallerAsync();
        await CopyMigratesAsync();
        await ListMigrationFailsAsync();
        await BatchTrimsAsync();
        await LetGoAsync();
        Console.WriteLine("15 private state file checks passed.");
    }

    // ---- A conversation's saved thread copy (SavedThreadCopies) ----

    private static SavedThreadCopy Copy(int messages, string chat = "c1") =>
        new([.. Enumerable.Range(0, messages).Select(i => Chat($"{chat}-{i}").Preview! with { Id = $"m{i}", ChatId = chat })], "epoch.9", true);

    // A thousand messages are serialized away from the thread that asks for the save, and read back with their revision.
    private static async Task CopyOffCallerAsync()
    {
        var saved = new SavedThreadCopies(new PrivateState(new Batches(), () => Task.FromResult<string?>(Profile)));
        var copy = Copy(ConversationCache.MaxMessages);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var saving = saved.WriteAsync("c1", copy);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await saving;
        Check(await saved.ReadAsync("c1") is { Revision: "epoch.9", MoreOlder: true } back && back.Messages.Length == ConversationCache.MaxMessages, "the copy was not saved whole");
        Check(allocated < 64 * 1024, $"the caller's thread allocated {allocated / 1024} KB saving a thousand messages");
        Console.WriteLine($"PASS Saving a thread copy's thousand messages allocates {allocated / 1024} KB on the caller's thread; it is read back with its revision");
    }

    // A copy an earlier build saved under history:, with no revision, is never read: the first save of the conversation
    // removes it in the same batch, and removing the thread copy removes both.
    private static async Task CopyMigratesAsync()
    {
        var store = new Batches();
        var state = new PrivateState(store, () => Task.FromResult<string?>(Profile));
        await state.WriteAsync(Profile, "cache", "history:c1", new { Messages = Copy(3).Messages, Cursor = "older", HasMore = true });
        var saved = new SavedThreadCopies(state);
        Check(await saved.ReadAsync("c1") is null, "a copy with no revision was read");
        await saved.WriteAsync("c1", Copy(2));
        Check(store.Keys("cache").Count == 1 && store.Last.Count == 2 && store.Last.Any(change => change.Value is null), "the earlier build's copy stayed beside the new one");
        Check(await saved.ReadAsync("c1") is { Messages.Length: 2 }, "the new copy was not kept");
        await saved.RemoveAsync("c1");
        Check(store.Keys("cache").Count == 0 && await saved.ReadAsync("c1") is null, "removing the thread copy left a row");
        Console.WriteLine("PASS A saved copy with no revision is dropped at the conversation's first save, never read, and removing the thread copy leaves nothing");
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

    // An older build's one blob is read once, moved into buckets in the same batch that removes it, and read back from
    // the buckets in its order after.
    private static async Task ListMigratesAsync()
    {
        using var server = new TestServer();
        using var device = new TestClient(server, server.Folder.Sub("device"));
        ChatSummary[] old = [Chat("c"), Chat("a"), Chat("b")];
        await device.State.WriteAsync(Profile, "cache", "chats", old);
        var read = await new SavedChatList(device.State).ReadAsync(Profile);
        Check(Ids(read).SequenceEqual(["c", "a", "b"]) && read![0].Preview!.Text == old[0].Preview!.Text, "the blob was not read as the list");
        Check(await device.State.ReadAsync<ChatSummary[]>(Profile, "cache", "chats") is null, "the blob stayed after its buckets were written");
        Check(Ids(await new SavedChatList(device.State).ReadAsync(Profile)).SequenceEqual(["c", "a", "b"]), "the buckets did not read back in the blob's order");
        // Another profile's list is its own.
        Check(await new SavedChatList(device.State).ReadAsync("another-profile") is null);
        Console.WriteLine("PASS The saved list's older blob is read once, moved into buckets and an index in the batch that removes it, and read back in its order");
    }

    // Legacy per-conversation rows (`row:<id>` beside `index`, no `buckets` marker) are read once, migrated to buckets
    // while deleting every `row:<id>` in one atomic batch, and survive a failed migration until the next save.
    private static async Task ListMigratesLegacyRowsAsync()
    {
        var store = new Batches();
        var state = new PrivateState(store, () => Task.FromResult<string?>(Profile));
        ChatSummary[] legacy = [Chat("c"), Chat("a"), Chat("b")];
        await state.WriteAsync(Profile, SavedChatList.Category, SavedChatList.IndexId, Ids(legacy));
        foreach (var chat in legacy) await state.WriteAsync(Profile, SavedChatList.Category, SavedChatList.RowId(chat.Id), chat);
        await state.WriteAsync(Profile, SavedChatList.Category, SavedChatList.PositionId, "e1.42");

        // A failed migration still recalls the rows and their feed position, and leaves legacy rows intact.
        store.Refuse = _ => true;
        var failing = new SavedChatList(state);
        Check(Ids(await failing.ReadAsync(Profile)).SequenceEqual(["c", "a", "b"]) && failing.PositionOf(Profile) == "e1.42",
            "a failed legacy row migration hid the saved list or its feed position");
        store.Refuse = null;

        // Reading again migrates to buckets and removes all legacy `row:<id>` rows in one batch.
        var migrated = new SavedChatList(state);
        Check(Ids(await migrated.ReadAsync(Profile)).SequenceEqual(["c", "a", "b"]) && migrated.PositionOf(Profile) == "e1.42",
            "the legacy row migration did not return the list and position");
        foreach (var chat in legacy)
            Check(await state.ReadAsync<ChatSummary>(Profile, SavedChatList.Category, SavedChatList.RowId(chat.Id)) is null,
                $"legacy row {chat.Id} remained after migration");
        Check(await state.ReadAsync<int[]>(Profile, SavedChatList.Category, SavedChatList.BucketsId) is { Length: > 0 }, "buckets marker was not written");
        var fresh = new SavedChatList(state);
        Check(Ids(await fresh.ReadAsync(Profile)).SequenceEqual(["c", "a", "b"]) && fresh.PositionOf(Profile) == "e1.42",
            "the migrated buckets did not read back identically");

        // A fresh saver that saves before reading also cleans up legacy `row:<id>` rows.
        var store2 = new Batches();
        var state2 = new PrivateState(store2, () => Task.FromResult<string?>(Profile));
        await state2.WriteAsync(Profile, SavedChatList.Category, SavedChatList.IndexId, new[] { "x", "y" });
        await state2.WriteAsync(Profile, SavedChatList.Category, SavedChatList.RowId("x"), Chat("x"));
        await state2.WriteAsync(Profile, SavedChatList.Category, SavedChatList.RowId("y"), Chat("y"));
        await new SavedChatList(state2).SaveAsync(Profile, [Chat("z")]);
        Check(await state2.ReadAsync<ChatSummary>(Profile, SavedChatList.Category, SavedChatList.RowId("x")) is null &&
            await state2.ReadAsync<ChatSummary>(Profile, SavedChatList.Category, SavedChatList.RowId("y")) is null &&
            Ids(await new SavedChatList(state2).ReadAsync(Profile)).SequenceEqual(["z"]),
            "saving before reading did not drop legacy per-conversation rows");
        Console.WriteLine("PASS Legacy per-conversation rows migrate to buckets in one batch, survive a failed move, and clean up on a blind save");
    }

    // A save writes only what changed: one bucket for one conversation's change, nothing for an equal copy, the index
    // alone for a move, and the removed conversation's bucket (deleted when empty) with the index.
    private static async Task ListRowsAsync()
    {
        var store = new Batches();
        var state = new PrivateState(store, () => Task.FromResult<string?>(Profile));
        var list = new SavedChatList(state);
        ChatSummary[] chats = [.. Enumerable.Range(0, 300).Select(i => Chat($"c{i:D3}"))];
        var initialBuckets = chats.Select(c => SavedChatList.BucketIndex(c.Id)).Distinct().Count();
        await list.SaveAsync(Profile, chats);
        // Every active bucket, the bucket list, the index, and the blob an older build may have left, removed.
        Check(store.Last.Count == initialBuckets + 3 && store.Last.Count(change => change.Value is null) == 1, $"the first save wrote {store.Last.Count}");
        chats[7] = chats[7] with { UnreadCount = 3 };
        await list.SaveAsync(Profile, [.. chats]);
        Check(store.Last.Count == 1 && store.Last[0].Key == PrivateState.KeyOf(Profile, SavedChatList.Category, SavedChatList.BucketIdOf("c007")),
            "a change to one conversation wrote more than its bucket");
        // An equal copy (a provider's read of the same conversation) writes nothing.
        var batches = store.Count;
        chats[8] = chats[8] with { };
        await list.SaveAsync(Profile, [.. chats]);
        Check(store.Count == batches, "an unchanged conversation was written again");
        // Moved to the top: only the index.
        ChatSummary[] moved = [chats[9], .. chats.Where((_, i) => i != 9)];
        await list.SaveAsync(Profile, moved);
        Check(store.Last.Count == 1 && store.Last[0].Key == PrivateState.KeyOf(Profile, SavedChatList.Category, "index"), "a move wrote buckets");
        // Gone: only its bucket (updated, or deleted with `buckets` if now empty) and the index.
        var c009Bucket = SavedChatList.BucketIndex("c009");
        var c009Alone = moved[1..].All(c => SavedChatList.BucketIndex(c.Id) != c009Bucket);
        await list.SaveAsync(Profile, moved[1..]);
        Check(store.Last.Count == (c009Alone ? 3 : 2) &&
            store.Last.Any(change => change.Key == PrivateState.KeyOf(Profile, SavedChatList.Category, SavedChatList.BucketId(c009Bucket)) && (c009Alone ? change.Value is null : change.Value is not null)) &&
            store.Last.Any(change => change.Key == PrivateState.KeyOf(Profile, SavedChatList.Category, "index")));
        var read = await new SavedChatList(state).ReadAsync(Profile);
        Check(Ids(read).SequenceEqual(Ids(moved[1..])) && read![7].Id == "c007" && read[7].UnreadCount == 3, "the buckets did not read back as the last list saved");
        // A list the next run saves before reading removes stale buckets that are now empty.
        var next = new SavedChatList(state);
        var slice = moved[1..11];
        var sliceBuckets = slice.Select(c => SavedChatList.BucketIndex(c.Id)).Distinct().Count();
        await next.SaveAsync(Profile, slice);
        Check(Ids(await new SavedChatList(state).ReadAsync(Profile)).SequenceEqual(Ids(slice)) && store.Keys(SavedChatList.Category).Count == sliceBuckets + 2,
            "a save before any read left stale buckets");
        // Removing the only conversation in a bucket deletes that bucket and updates `buckets` and `index`.
        var aloneId = slice.First(c => slice.Count(other => SavedChatList.BucketIndex(other.Id) == SavedChatList.BucketIndex(c.Id)) == 1).Id;
        var withoutAlone = slice.Where(c => c.Id != aloneId).ToArray();
        await next.SaveAsync(Profile, withoutAlone);
        Check(store.Last.Count == 3 &&
            store.Last.Any(change => change.Key == PrivateState.KeyOf(Profile, SavedChatList.Category, SavedChatList.BucketIdOf(aloneId)) && change.Value is null) &&
            store.Last.Any(change => change.Key == PrivateState.KeyOf(Profile, SavedChatList.Category, SavedChatList.BucketsId)) &&
            store.Last.Any(change => change.Key == PrivateState.KeyOf(Profile, SavedChatList.Category, SavedChatList.IndexId)),
            "removing the last conversation in a bucket did not delete its bucket");
        Console.WriteLine("PASS The saved list writes one bucket for one conversation's change, nothing for an equal copy, the index alone for a move, deletes empty buckets, and clears stale buckets on a first save");
    }

    // Two concurrent savers sharing a store: when one writes a bucket while its own feed position is unchanged, it
    // rewrites its position in the same batch so a newer position written by the other saver cannot be left over the
    // older snapshot's rows.
    private static async Task ListFollowedPositionWithBucketAsync()
    {
        var store = new Batches();
        var state = new PrivateState(store, () => Task.FromResult<string?>(Profile));
        // Pick two ids that land in the same bucket.
        var first = "a";
        var bucket = SavedChatList.BucketIndex(first);
        var second = Enumerable.Range(0, 1000).Select(i => $"peer{i}").First(id => SavedChatList.BucketIndex(id) == bucket);
        var initial = new[] { Chat(first, "OldA"), Chat(second, "OldB") };
        var saverA = new SavedChatList(state);
        var saverB = new SavedChatList(state);
        await saverA.SaveAsync(Profile, initial, "e1.10");
        await saverB.ReadAsync(Profile);
        // Saver B advances the second conversation and saves a newer feed position.
        await saverB.SaveAsync(Profile, [initial[0], initial[1] with { Title = "NewB" }], "e1.20");
        // Saver A updates the first conversation while still at e1.10; its bucket write must bring disk position back to e1.10.
        await saverA.SaveAsync(Profile, [initial[0] with { Title = "NewA" }, initial[1]], "e1.10");
        var fresh = new SavedChatList(state);
        var read = await fresh.ReadAsync(Profile);
        Check(read is { Length: 2 } && fresh.PositionOf(Profile) == "e1.10",
            $"expected feed position e1.10 after bucket rewrite, got {fresh.PositionOf(Profile)}");
        Console.WriteLine("PASS Writing a bucket with a followed position writes that position in the same batch");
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
        var expectedKeys = new[] { "a", "d" }.Select(SavedChatList.BucketIndex).Distinct().Count() + 2;
        Check(Ids(read).SequenceEqual(["a", "d"]) && read![0].Title == "New" && (await store.KeysAsync(SavedChatList.Category + ":")).Count == expectedKeys,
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
            var expectedKeys = ids.Select(SavedChatList.BucketIndex).Distinct().Count() + 2;
            Check((await device.Replica.KeysAsync(SavedChatList.Category + ":")).Count == expectedKeys, "two saves at once left stale buckets");
        }
        Console.WriteLine("PASS Two threads saving the list at once leave the rows and the index agreeing on one of the lists, ten times over");
    }

    // Many buckets (all 64) decode in parallel, preserve index order and digests, and rewrite only an out-of-order bucket.
    private static async Task ListParallelDecodeAsync()
    {
        var store = new Batches();
        var state = new PrivateState(store, () => Task.FromResult<string?>(Profile));
        var chats = Enumerable.Range(0, 500).Select(i => Chat($"p{i:D4}", $"Name {i}")).ToArray();
        await new SavedChatList(state).SaveAsync(Profile, chats, "pos.1");
        var reader = new SavedChatList(state);
        var read = await reader.ReadAsync(Profile);
        Check(read is not null && Ids(read).SequenceEqual(Ids(chats)) && reader.PositionOf(Profile) == "pos.1",
            "parallel bucket decode did not return exact list order and position");
        var before = store.Count;
        await reader.SaveAsync(Profile, read!, "pos.1");
        Check(store.Count == before, "saving the unchanged parallel-decoded list wrote buckets");

        // Reversing one bucket's stored order still reads all chats in index order and rewrites only that bucket on save.
        var badBucket = Enumerable.Range(0, SavedChatList.BucketCount)
            .First(b => chats.Count(c => SavedChatList.BucketIndex(c.Id) == b) >= 2);
        var badChats = chats.Where(c => SavedChatList.BucketIndex(c.Id) == badBucket).OrderByDescending(c => c.Id, StringComparer.Ordinal).ToArray();
        await state.WriteAsync(Profile, SavedChatList.Category, SavedChatList.BucketId(badBucket), badChats);
        var repaired = new SavedChatList(state);
        var afterBad = await repaired.ReadAsync(Profile);
        Check(afterBad is not null && Ids(afterBad).SequenceEqual(Ids(chats)), "out-of-order bucket lost or reordered rows");
        await repaired.SaveAsync(Profile, afterBad!, "pos.1");
        Check(store.Last.Count == 2 && store.Last.Any(c => c.Key == PrivateState.KeyOf(Profile, SavedChatList.Category, SavedChatList.BucketId(badBucket))),
            "saving after an out-of-order bucket did not rewrite only that bucket and position");
        Console.WriteLine("PASS SavedChatList decodes all 64 buckets in parallel in exact order, keeps digests, and repairs an out-of-order bucket");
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
