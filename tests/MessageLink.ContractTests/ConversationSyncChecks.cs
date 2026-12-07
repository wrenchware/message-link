using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;

internal static class ConversationSyncChecks
{
    public static async Task RunAsync()
    {
        var source = new Rows();
        var store = new Memory();
        var sync = new ConversationSync(source, store);
        using var wire = ProtocolRig.Start(new ProtocolServices(Chats: source, ConversationSync: sync), "0.0-test");
        await wire.Client.ConnectAsync();
        Task<ChatsSyncResult> Read(ChatsSyncParams p) => wire.Client.CallAsync<ChatsSyncParams, ChatsSyncResult>(ProtocolMethods.ChatsSync, p);
        var first = await Read(new());
        Check(first.Reset && first.Items.Count == ConversationSync.PageSize && first.NextPage is not null && first.Revision is not null);
        var revision = first.Revision;
        var all = first.Items.ToList();
        var page = first;
        while (page.NextPage is { } next)
        {
            var again = await Read(new(Page: next));
            // A page before the last is the same when asked again; once the last is served the transfer is done, and
            // asking again restarts it.
            if (again.NextPage is not null) Check(JsonSerializer.Serialize(again) == JsonSerializer.Serialize(await Read(new(Page: next))), "retry must return the same immutable page");
            else Check((await Read(new(Page: next))).Restart, "a transfer whose last page was served must be gone");
            page = again;
            all.AddRange(page.Items);
        }
        Check(all.Count == 2001 && all.Select(c => c.Id).Distinct().Count() == 2001);
        var unchanged = await Read(new(revision));
        Check(!unchanged.Reset && unchanged.Items.Count == 0 && unchanged.Removed.Count == 0 && unchanged.Revision == revision);
        source.Data["c1"] = source.Data["c1"] with { UnreadCount = 7 };
        source.Data.Remove("c2");
        source.Data["new"] = ProtocolChecks.Chat(false) with { Id = "new" };
        // New server, same protected store: changes made while it was down still compare to the client's revision.
        var restarted = new ConversationSync(source, store);
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        var delta = await restarted.ReadAsync(new(revision));
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds;
        Check(!delta.Reset && delta.Items.Select(c => c.Id).Order().SequenceEqual(new[] { "c1", "new" }) && delta.Removed.SequenceEqual(new[] { "c2" }));
        Check(delta.NextPage is null && delta.Revision is not null);
        var beforeBytes = JsonSerializer.SerializeToUtf8Bytes(all, ProtocolJson.Options).Length;
        var afterBytes = JsonSerializer.SerializeToUtf8Bytes(delta, ProtocolJson.Options).Length;
        Check(afterBytes < beforeBytes / 100, "a small change must not retransmit the unchanged list");
        Console.WriteLine($"MEASURE conversation sync before_rows={all.Count} before_bytes={beforeBytes} after_rows={delta.Items.Count} removed={delta.Removed.Count} after_bytes={afterBytes} server_ms={elapsed:0.0}");
        // A transient row reached the phone by an event; another changed back to its baseline. Both need explicit
        // reconciliation.
        var reconciled = await restarted.ReadAsync(new(delta.Revision, Recheck: ["c1", "transient"]));
        Check(reconciled.Items.Single().Id == "c1" && reconciled.Removed.SequenceEqual(new[] { "transient" }));
        source.Unavailable = true;
        var partial = await restarted.ReadAsync(new(delta.Revision));
        Check(partial.Revision is null && partial.Removed.Count == 0 && partial.UnavailableScopes!.Count == 2);
        source.Unavailable = false;
        Check((await restarted.ReadAsync(new(delta.Revision))).Revision == delta.Revision, "partial read must not replace a good revision");
        var expired = await restarted.ReadAsync(new(Page: first.NextPage));
        Check(expired.Restart && expired.Revision is null && expired.Items.Count == 0);
        Check((await restarted.ReadAsync(new("another-server"))).Reset, "an unknown cursor must request a full replacement");
        for (var i = 0; i <= ConversationSync.RetainedRevisions; i++)
        {
            source.Data["c1"] = source.Data["c1"] with { UnreadCount = i + 20 };
            await restarted.ReadAsync(new(delta.Revision));
        }
        Check((await restarted.ReadAsync(new(revision))).Reset, "evicted revisions fall back to the full list");
        source.BrokenPaging = true;
        try { await restarted.ReadAsync(new()); throw new Exception("Incomplete list accepted"); }
        catch (InvalidOperationException) { }
        source.BrokenPaging = false;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await restarted.ReadAsync(new(), cancelled.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS Conversation sync pages 2001 rows, returns only changed rows and removals, survives restart, and falls back safely");
        await StoreFailuresAsync();
        await PartialAsync();
        await TransfersAsync();
        await SizeAsync();
        await OlderAsync(source);
    }

    // A store that cannot be read or written serves the list rather than refusing it: a refused sync left the phone's
    // list frozen at its inbox cache.
    private static async Task StoreFailuresAsync()
    {
        var source = new Rows();
        var lines = new List<string>();
        var unreadable = new Memory { FailRead = true };
        var first = await new ConversationSync(source, unreadable, lines.Add).ReadAsync(new("kept-before-the-key-changed"));
        Check(first.Reset && first.Revision is not null, "an unreadable store must serve the whole list");
        Check(lines.Contains("conversation sync store unreadable type=CryptographicException"), "an unreadable store is logged by its type");
        var damaged = new Memory();
        await damaged.WriteAsync("conversation-sync:v2", "{\"ids\":[\"c1\"],\"revisions\":[{\"revision\":\"r\",\"rows\":[5],\"hashes\":\"AAAAAAAAAAAAAAAAAAAAAA==\"}]}"u8.ToArray());
        Check((await new ConversationSync(source, damaged).ReadAsync(new("r"))).Reset, "a damaged stored revision is not used");
        var unwritable = new Memory { FailWrite = true };
        var sync = new ConversationSync(source, unwritable, lines.Add);
        var revision = (await sync.ReadAsync(new())).Revision;
        Check(revision is not null && lines.Contains("conversation sync store failed type=IOException"), "a failed write must still serve the list");
        source.Data["c3"] = source.Data["c3"] with { UnreadCount = 9 };
        var delta = await sync.ReadAsync(new(revision));
        Check(!delta.Reset && delta.Items.Single().Id == "c3", "a revision not written lasts while the host runs");
        Check((await new ConversationSync(source, unwritable).ReadAsync(new(revision))).Reset, "and a restarted host sends that client the whole list");
        Console.WriteLine("PASS Conversation sync serves the list when its store cannot be read, holds a damaged value, or cannot be written");
    }

    // One service not answering (a Voice account not connected, Google just after a restart) still pages the others to
    // their end, and removes what is gone from them, keeping every conversation of the service that did not answer.
    private static async Task PartialAsync()
    {
        var source = new Partly();
        var sync = new ConversationSync(source);
        var revision = (await sync.ReadAsync(new())).Revision;
        Check(revision is not null);
        source.Data.Remove("a:5");
        source.Data.Remove("a:250");
        source.Data["a:260"] = source.Data["a:260"] with { UnreadCount = 4 };
        source.Down = true;
        var items = new List<ChatSummary>();
        var removed = new List<string>();
        var page = await sync.ReadAsync(new(revision));
        items.AddRange(page.Items); removed.AddRange(page.Removed);
        while (page.NextPage is { } next) { page = await sync.ReadAsync(new(revision, next)); items.AddRange(page.Items); removed.AddRange(page.Removed); }
        Check(page.Revision is null && page.UnavailableScopes!.SequenceEqual(["test:"]), "a partial read commits no revision");
        Check(removed.Order().SequenceEqual(["a:250", "a:5"]), "removals from the services that answered, beyond the first page: " + string.Join(",", removed));
        Check(items.Select(c => c.Id).SequenceEqual(["a:260"]), "a change beyond the first page reaches the client");
        Check(source.Reads is > 4 and < 20, "paging stops at the first page that adds nothing: " + source.Reads);
        Console.WriteLine("PASS A partial conversation sync pages the services that answered to their end, removes what left them, and keeps the unanswered service's conversations");
    }

    // A full set of transfers gives up the oldest, never the one just made.
    private static async Task TransfersAsync()
    {
        var sync = new ConversationSync(new Rows());
        var made = new List<ChatsSyncResult>();
        for (var i = 0; i < ConversationSync.MaxTransfers + 2; i++) made.Add(await sync.ReadAsync(new()));
        Check(made.All(m => m.NextPage is not null));
        var answers = new List<bool>();
        foreach (var m in made) answers.Add((await sync.ReadAsync(new(Page: m.NextPage))).Restart);
        Check(answers.SequenceEqual(Enumerable.Range(0, made.Count).Select(i => i < 2)), "evicted: " + string.Join(",", answers));
        Console.WriteLine("PASS Conversation sync transfers are given up oldest first");
    }

    // 20,000 conversations with long ids, changing at every read: what is stored stays under the store's limit, and a
    // restarted server knows the newest revision.
    private static async Task SizeAsync()
    {
        var source = new Rows(ConversationSync.MaxRows, new string('x', 60), 1000);
        var store = new Memory();
        var sync = new ConversationSync(source, store);
        string? revision = null;
        for (var i = 0; i <= ConversationSync.RetainedRevisions; i++)
        {
            source.Data["c1" + source.Pad] = source.Data["c1" + source.Pad] with { UnreadCount = i + 1 };
            revision = (await sync.ReadAsync(new(revision))).Revision;
        }
        Check(store.Largest is > 0 and <= ConversationSync.MaxStoredBytes, "stored " + store.Largest);
        var delta = await new ConversationSync(source, store).ReadAsync(new(revision));
        Check(!delta.Reset && delta.Items.Count == 0 && delta.Revision == revision, "a restarted host must know the newest revision of 20,000 rows");
        Console.WriteLine($"PASS Conversation sync keeps the revisions of 20,000 rows in {store.Largest / 1024} KB, under the store's limit");
    }

    private static async Task OlderAsync(Rows source)
    {
        // A client of 22 is refused at its greeting, by a server of today.
        // A bare dispatcher: the greeting and chats.sync's versions are checked, which nothing else changes.
        var (clientEnd, serverEnd) = ProtocolRig.CreatePair();
        _ = new ProtocolDispatcher(serverEnd, new ProtocolServices(Chats: source, ConversationSync: new(source)), "0-test").Start();
        using var client = new ProtocolClient(clientEnd, "0-test", protocol: 22);
        try { await client.ConnectAsync(); throw new Exception("A host took a client of 22"); }
        catch (MessageLink.Core.Backend.BackendException refused) when (refused.Message == ProtocolClient.VersionSentence) { }
        var (newEnd, oldEnd) = ProtocolRig.CreatePair();
        _ = new ProtocolDispatcher(oldEnd, new ProtocolServices(Chats: source), "0-test") { HighestProtocol = 22 }.Start();
        // A client of today refuses a host that old (ProtocolVersion.OldestServer).
        using var newer = new ProtocolClient(newEnd, "0-test");
        try { await newer.ConnectAsync(); throw new Exception("A client took a host of 22"); }
        catch (MessageLink.Core.Backend.BackendException refused) when (refused.Message == ProtocolClient.VersionSentence) { }
        Console.WriteLine("PASS A host of today refuses a client of 22, and a client of today refuses a host of 22");
    }

    private sealed class Rows(int count = 2001, string pad = "", int pageSize = 73) : IChatReader
    {
        public readonly string Pad = pad;
        public Dictionary<string, ChatSummary> Data = Enumerable.Range(0, count).ToDictionary(i => "c" + i + pad, i => ProtocolChecks.Chat(false) with { Id = "c" + i + pad });
        public bool Unavailable, BrokenPaging;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = olderThan is null ? 0 : int.Parse(olderThan);
            var items = Unavailable ? [] : Data.Values.Skip(offset).Take(pageSize).ToArray();
            var more = BrokenPaging || !Unavailable && offset + items.Length < Data.Count;
            // Unavailable: the scopes every row is in did not answer.
            return Task.FromResult(new Page<ChatSummary>(items, more, more && !BrokenPaging ? (offset + items.Length).ToString() : null, null,
                UnavailableScopes: Unavailable ? ["c", "new"] : null));
        }
        public Task<ChatSummary> GetChatAsync(string id, CancellationToken ct = default) => Task.FromResult(Data[id]);
        public Task<Page<ChatMessage>> GetMessagesAsync(string id, string? olderThan = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    // As the router pages: 300 conversations of "a:" 73 at a time, and five of "test:", whose service, while Down,
    // answers nothing and hands back a retry cursor every time (PartialChatPages), so the list always has more.
    private sealed class Partly : IChatReader
    {
        public Dictionary<string, ChatSummary> Data = Enumerable.Range(0, 300).Select(i => "a:" + i).Concat(Enumerable.Range(0, 5).Select(i => "test:" + i))
            .ToDictionary(id => id, id => ProtocolChecks.Chat(false) with { Id = id });
        public bool Down;
        public int Reads;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            var offset = olderThan is null ? 0 : int.Parse(olderThan.Split(':')[1]);
            if (Down) Reads++;
            var served = Data.Values.Where(c => !Down || !c.Id.StartsWith("test:", StringComparison.Ordinal)).ToArray();
            var items = served.Skip(offset).Take(73).ToArray();
            var more = Down || offset + items.Length < served.Length;
            return Task.FromResult(new Page<ChatSummary>(items, more, more ? $"{Reads}:{offset + items.Length}" : null, null, UnavailableScopes: Down ? ["test:"] : null));
        }
        public Task<ChatSummary> GetChatAsync(string id, CancellationToken ct = default) => Task.FromResult(Data[id]);
        public Task<Page<ChatMessage>> GetMessagesAsync(string id, string? olderThan = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    // Refuses a value over 16 MB as SqlitePrivateStateStore does; and, asked to, is a store whose key no longer opens
    // it, or a disk that cannot be written.
    private sealed class Memory : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> data = [];
        public bool FailRead, FailWrite;
        public int Largest;
        public Task<byte[]?> ReadAsync(string key, CancellationToken ct = default) =>
            FailRead ? throw new System.Security.Cryptography.CryptographicException() : Task.FromResult(data.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken ct = default)
        {
            if (FailWrite) throw new IOException();
            if (value.Length > 16 * 1024 * 1024) throw new InvalidDataException("Local snapshot exceeds the storage limit.");
            data[key] = value;
            Largest = Math.Max(Largest, value.Length);
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string key, CancellationToken ct = default) { data.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([.. data.Keys.Where(k => k.StartsWith(prefix))]);
    }
    private static void Check(bool value, string? why = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception(why ?? $"Conversation sync check failed at line {line}"); }
}
