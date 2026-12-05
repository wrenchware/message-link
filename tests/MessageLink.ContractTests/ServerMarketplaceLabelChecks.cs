using System.Collections.Concurrent;
using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// The server's Marketplace label: the server puts the user's own "Marketplace" label on each Marketplace conversation
// once, in the shared book every device reads, writing it as a client would and never over another device's edit;
// taking it off a conversation or deleting it sticks, through a restart; a label the user already named Marketplace is
// used, and one named Marketplace after a delete brings the labelling back, without putting it back where it was taken
// off; a merged conversation is labelled as its merged row; only Marketplace conversations are looked at, and the feed
// is never held.
internal static class ServerMarketplaceLabelChecks
{
    private const string LocalKey = "google-direct:synthetic-device";
    private static readonly string Profile = NotificationIdentity.ProfileOf(LocalKey)!;
    private static readonly string BookKey = SharedCategories.KeyOf(Profile, SharedCategories.Labels, SharedCategories.LabelsRow);
    private static readonly DateTimeOffset At = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await LabelsOnceAsync();
        await ReusesNamedAsync();
        await BackAsync();
        await MergedAsync();
        await FeedAsync();
        await FeedBackAsync();
        await UnknownAsync();
        Console.WriteLine("7 server Marketplace label checks passed.");
    }

    private static async Task LabelsOnceAsync()
    {
        using var shared = new Shared();
        var state = new MemoryState();
        // A client's own label, made before: the server keeps it as it was.
        await shared.PutBookAsync(LabelBook.Of([new Label("work", "Work", "blue")], new() { ["messenger:friend"] = ["work"] }));
        var host = Labeller(shared, state);
        Check(await host.LabelAsync(Chat("messenger:sale"), CancellationToken.None), "labelled");
        var book = await shared.BookAsync();
        var made = book.Labels.SingleOrDefault(label => label.Name == ServerMarketplaceLabels.LabelName);
        Check(made is not null && book.Labels.Count == 2 && book.On("messenger:sale").SequenceEqual([made.Id])
            && book.On("messenger:friend").SequenceEqual(["work"]) && made.Color != "blue", "the label is made beside the user's own, in a color not in use");
        // Taken off on a device: the server never puts it back, nor after a restart.
        book.Forget("messenger:sale");
        await shared.PutBookAsync(book);
        Check(await host.LabelAsync(Chat("messenger:sale"), CancellationToken.None), "settled");
        var restarted = Labeller(shared, state);
        Check(await restarted.LabelAsync(Chat("messenger:sale"), CancellationToken.None) && !(await shared.BookAsync()).ChatIds.Contains("messenger:sale"),
            "a conversation the label was taken off stays without it, through a restart");
        // A new Marketplace conversation gets the same label.
        Check(await restarted.LabelAsync(Chat("messenger:sale2"), CancellationToken.None)
            && (await shared.BookAsync()).On("messenger:sale2").SequenceEqual([made!.Id]), "a new one gets the same label");
        // Deleted: never made again.
        var deleted = await shared.BookAsync();
        var madeId = made!.Id;
        await shared.PutBookAsync(LabelBook.Of([.. deleted.Labels.Where(label => label.Id != madeId)],
            deleted.ChatIds.Where(id => !deleted.Has(id, madeId)).ToDictionary(id => id, id => deleted.On(id).ToArray())));
        Check(await restarted.LabelAsync(Chat("messenger:sale3"), CancellationToken.None), "settled after a delete");
        var after = await shared.BookAsync();
        Check(after.Labels.Count == 1 && after.Labels[0].Id == "work" && !after.ChatIds.Contains("messenger:sale3"), "a deleted label is never made again");
        Console.WriteLine("PASS Server Marketplace label: made once beside the user's own labels, never put back where it was taken off or made again once deleted, through a restart");
    }

    private static async Task ReusesNamedAsync()
    {
        using var shared = new Shared();
        await shared.PutBookAsync(LabelBook.Of([new Label("mine", "marketplace", "teal")], []));
        Check(await Labeller(shared, new MemoryState()).LabelAsync(Chat("messenger:sale"), CancellationToken.None), "labelled");
        var book = await shared.BookAsync();
        Check(book.Labels.Count == 1 && book.On("messenger:sale").SequenceEqual(["mine"]), "the user's own Marketplace label is used");
        Console.WriteLine("PASS Server Marketplace label: a label the user already named Marketplace is used rather than a second one");
    }

    private static async Task BackAsync()
    {
        using var shared = new Shared();
        var state = new MemoryState();
        var host = Labeller(shared, state);
        Check(await host.LabelAsync(Chat("messenger:kept-off"), CancellationToken.None) && await host.LabelAsync(Chat("messenger:lost"), CancellationToken.None),
            "labelled");
        var made = (await shared.BookAsync()).Labels.Single().Id;
        // Taken off one by hand, then the label deleted (which takes it off the rest); each commit is looked at as the
        // store reports it.
        var book = await shared.BookAsync();
        book.Forget("messenger:kept-off");
        await shared.PutBookAsync(book);
        await host.CheckBookAsync(CancellationToken.None);
        await shared.PutBookAsync(LabelBook.Of([new Label("work", "Work", "blue")], []));
        await host.CheckBookAsync(CancellationToken.None);
        // While it is gone a new Marketplace conversation is let be, and nothing is made, through a restart.
        host = Labeller(shared, state);
        Check(await host.LabelAsync(Chat("messenger:after"), CancellationToken.None), "settled while deleted");
        var gone = await shared.BookAsync();
        Check(gone.Labels.Count == 1 && gone.ChatIds.Count() == 0, "nothing is labelled or made while the label is deleted");
        // A label the user names Marketplace (here, renamed) is the label from then on: the gap and the deleted label's
        // conversations get it, the one taken off by hand does not, and no second label is made.
        await shared.PutBookAsync(LabelBook.Of([new Label("work", " marketplace ", "blue")], []));
        await host.CheckBookAsync(CancellationToken.None);
        foreach (var id in new[] { "messenger:kept-off", "messenger:lost", "messenger:after" })
            Check(await host.LabelAsync(Chat(id), CancellationToken.None), "settled after it is back");
        var back = await shared.BookAsync();
        Check(back.Labels.Count == 1 && back.Labels[0].Id == "work" && made != "work"
            && back.ChatIds.Order(StringComparer.Ordinal).SequenceEqual(["messenger:after", "messenger:lost"])
            && back.ChatIds.All(id => back.On(id).SequenceEqual(["work"])), "the label named Marketplace is used again, never where it was taken off");
        // And it is followed by id again: renamed, it keeps being put on new ones.
        Check(back.Replace("work", label => label with { Name = "Selling" }) == true, "the label renamed");
        await shared.PutBookAsync(back);
        Check(await host.LabelAsync(Chat("messenger:new"), CancellationToken.None) && (await shared.BookAsync()).On("messenger:new").SequenceEqual(["work"]),
            "the label taken back is followed by id through a rename");
        Console.WriteLine("PASS Server Marketplace label: a label named Marketplace after a delete brings the labelling back, for what came meanwhile too, never where it was taken off by hand");
    }

    private static async Task MergedAsync()
    {
        using var shared = new Shared();
        var sale = Chat("messenger:sale");
        await shared.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
            [new SharedWrite(SharedCategories.KeyOf(Profile, SharedCategories.Merges, SharedCategories.MergesRow),
                JsonSerializer.SerializeToElement(new[] { new MergedConversation("merged:shared", "Person", [sale, Chat("google:sale", false)]) }))]));
        var host = ServerMarketplaceLabels.Over(new Feed([]), new Reader([]), shared.Store,
            new PrivateState(new MemoryState(), new Tokens()), new SharedMergeMembership(shared.Store), _ => { });
        Check(await ((ServerMarketplaceLabels)host).LabelAsync(sale, CancellationToken.None), "labelled");
        var book = await shared.BookAsync();
        Check(book.ChatIds.Contains("merged:shared") && !book.ChatIds.Contains("messenger:sale"), "a merged conversation is labelled as its merged row");
        Console.WriteLine("PASS Server Marketplace label: a merged conversation is labelled as the merged row the list shows");
    }

    private static async Task FeedAsync()
    {
        using var shared = new Shared();
        var reader = new Reader([Chat("messenger:old"), Chat("messenger:friend", false)]) { Extra = { ["messenger:new"] = Chat("messenger:new") } };
        var lines = new ConcurrentQueue<string>();
        var feed = new Feed([
            new RealtimeEvent(RealtimeKind.Connected, Scope: "messenger:"),
            new RealtimeEvent(RealtimeKind.MessageChanged, "messenger:friend", ["m1"], IsNewMessage: true),
            new RealtimeEvent(RealtimeKind.MessageChanged, "messenger:new", ["m2"], IsNewMessage: true),
            new RealtimeEvent(RealtimeKind.MessageChanged, "google:other", ["m3"], IsNewMessage: true),
        ]) { Until = async () => (await shared.BookAsync()).ChatIds.Count() >= 2 };
        var passed = 0;
        await ServerMarketplaceLabels.Over(feed, reader, shared.Store, new PrivateState(new MemoryState(), new Tokens()), null,
            lines.Enqueue).RunAsync((_, _) => { passed++; return Task.CompletedTask; }, CancellationToken.None);
        var book = await shared.BookAsync();
        Check(passed == 4 && book.ChatIds.Order(StringComparer.Ordinal).SequenceEqual(["messenger:new", "messenger:old"]),
            "an existing Marketplace conversation (the first page, once Messenger connects) and a new one are labelled; nothing else");
        Check(reader.Reads.All(id => id.StartsWith("messenger:", StringComparison.Ordinal)) && reader.Reads.Count(id => id == "messenger:friend") <= 1,
            "only Messenger conversations are read, each once");
        Check(lines.All(line => line.StartsWith("marketplace label outcome=", StringComparison.Ordinal) && !line.Contains("messenger:", StringComparison.Ordinal)),
            "the log holds fixed words only");
        Console.WriteLine("PASS Server Marketplace label: the feed passes every event on, and an existing and a new Marketplace conversation are labelled, nothing else");
    }

    private static async Task FeedBackAsync()
    {
        using var shared = new Shared();
        var state = new MemoryState();
        // Labelled once, then deleted: the server has stopped.
        var host = Labeller(shared, state);
        Check(await host.LabelAsync(Chat("messenger:first"), CancellationToken.None), "labelled");
        await shared.PutBookAsync(new LabelBook());
        await host.CheckBookAsync(CancellationToken.None);
        // A run with no event at all: the user's new Marketplace label, seen as the store commits it, brings in the
        // newest page's Marketplace conversations.
        var reader = new Reader([Chat("messenger:first"), Chat("messenger:gap"), Chat("messenger:friend", false)]);
        var feed = new Feed([])
        {
            Then = () => shared.PutBookAsync(LabelBook.Of([new Label("mine", "Marketplace", "pink")], [])),
            Until = async () => (await shared.BookAsync()).ChatIds.Count() >= 2,
        };
        await ServerMarketplaceLabels.Over(feed, reader, shared.Store, new PrivateState(state, new Tokens()), null, _ => { })
            .RunAsync((_, _) => Task.CompletedTask, CancellationToken.None);
        var book = await shared.BookAsync();
        Check(book.ChatIds.Order(StringComparer.Ordinal).SequenceEqual(["messenger:first", "messenger:gap"]) && book.Labels.Count == 1,
            "the label coming back is noticed from the book's commit, and the newest page labelled");
        Console.WriteLine("PASS Server Marketplace label: a label named Marketplace is noticed as it is committed, and the newest page's Marketplace conversations get it");
    }

    private static async Task UnknownAsync()
    {
        using var shared = new Shared();
        var reader = new Reader([]) { Unknown = { "messenger:gone" }, Extra = { ["messenger:new"] = Chat("messenger:new") } };
        var lines = new ConcurrentQueue<string>();
        // A start's burst names the conversation its service doesn't know again and again; a Marketplace conversation
        // after it is still labelled.
        var feed = new Feed([
            new RealtimeEvent(RealtimeKind.ChatChanged, "messenger:gone"),
            new RealtimeEvent(RealtimeKind.ChatChanged, "messenger:gone"),
            new RealtimeEvent(RealtimeKind.ChatChanged, "messenger:gone"),
            new RealtimeEvent(RealtimeKind.MessageChanged, "messenger:new", ["m1"], IsNewMessage: true),
            new RealtimeEvent(RealtimeKind.ChatChanged, "messenger:gone"),
        ]) { Until = async () => (await shared.BookAsync()).ChatIds.Count() >= 1 && lines.Any(line => line.Contains("unreadable", StringComparison.Ordinal)) };
        await ServerMarketplaceLabels.Over(feed, reader, shared.Store, new PrivateState(new MemoryState(), new Tokens()), null,
            lines.Enqueue).RunAsync((_, _) => Task.CompletedTask, CancellationToken.None);
        var unreadable = lines.Where(line => line.Contains("outcome=unreadable", StringComparison.Ordinal)).ToArray();
        Check(unreadable.Length == 1 && unreadable[0] == "marketplace label outcome=unreadable chat=" + ConversationHistory.Tag("messenger:gone")
            && !lines.Any(line => line.Contains("outcome=failed", StringComparison.Ordinal)),
            "a conversation its service doesn't know is logged once, under the history's tag, and not as a failure");
        Check(reader.Reads.Count(id => id == "messenger:gone") <= 2, "a conversation its service doesn't know is set aside, not read at every event");
        Check((await shared.BookAsync()).ChatIds.SequenceEqual(["messenger:new"]), "a Marketplace conversation after it is still labelled");
        Console.WriteLine("PASS Server Marketplace label: a conversation its service doesn't know is logged once under the history's tag and set aside for the run");
    }

    // ---- Fixtures ----

    private static ServerMarketplaceLabels Labeller(Shared shared, MemoryState state) =>
        (ServerMarketplaceLabels)ServerMarketplaceLabels.Over(new Feed([]), new Reader([]), shared.Store,
            new PrivateState(state, new Tokens()), null, _ => { });

    private static ChatSummary Chat(string id, bool marketplace = true) => new(id, id.StartsWith("google:", StringComparison.Ordinal) ? "google" : "messenger:me",
        "Synthetic " + id, id.StartsWith("google:", StringComparison.Ordinal) ? "Google Messages" : "Messenger", "group", At, 0, false, false, false, false, null, null, [],
        null, null, ChatCapabilities.Unknown, [], 2, IsMarketplace: marketplace);

    private sealed class Shared : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "messages-marketplace-" + Guid.NewGuid().ToString("N"));
        public SharedStateStore Store { get; }

        public Shared()
        {
            Directory.CreateDirectory(folder);
            Store = new SharedStateStore(Path.Combine(folder, SharedStateStore.FileName), new ProtocolTransportChecks.ClientProtector());
            Store.Attach(null, _ => Task.FromResult<string?>(Profile));
        }

        // As a client's LabelStore writes the book: the whole row, over whatever is there.
        public async Task PutBookAsync(LabelBook book)
        {
            var rev = (await Store.LiveRowsWithRevAsync(BookKey)).FirstOrDefault(row => row.Key == BookKey).Rev;
            var put = await Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(BookKey, JsonSerializer.SerializeToElement(book), rev)]));
            Check(put.Results.Single().Status == SharedWriteStatus.Written, "a client's book write");
        }

        public async Task<LabelBook> BookAsync() =>
            (await Store.LiveRowsWithRevAsync(BookKey)).FirstOrDefault(row => row.Key == BookKey).Value is { } bytes
                ? JsonSerializer.Deserialize<LabelBook>(bytes)! : new LabelBook();

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    private sealed class Feed(RealtimeEvent[] events) : IRealtimeFeed
    {
        public Func<Task<bool>>? Until;
        public Func<Task>? Then;
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            foreach (var change in events) await receive(change, cancellationToken);
            if (Then is not null) await Then();
            // The labelling runs behind the feed; a test feed stays open until it has happened, or 3 s.
            for (var waited = 0; Until is not null && waited < 60 && !await Until(); waited++) await Task.Delay(50, cancellationToken);
        }
    }

    private sealed class Reader(ChatSummary[] first) : IChatReader
    {
        public Dictionary<string, ChatSummary> Extra { get; } = new(StringComparer.Ordinal);
        public ConcurrentQueue<string> Reads { get; } = new();
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(first, false, null, null));
        public HashSet<string> Unknown { get; } = new(StringComparer.Ordinal);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Reads.Enqueue(chatId);
            // As Messenger answers for a conversation its helper has no record of.
            if (Unknown.Contains(chatId))
                throw new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unavailable, $"That Messenger conversation is not loaded.");
            return Task.FromResult(Extra.TryGetValue(chatId, out var extra) ? extra : first.Single(chat => chat.Id == chatId));
        }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(LocalKey);
    }

    private sealed class MemoryState : IPrivateStateStore
    {
        private readonly ConcurrentDictionary<string, byte[]> values = new(StringComparer.Ordinal);
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.TryGetValue(key, out var value) ? value : null);
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.TryRemove(key, out _); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }

    private static void Check(bool value, string what) { if (!value) throw new Exception("Server Marketplace label assertion failed: " + what); }
}
