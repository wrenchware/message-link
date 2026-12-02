using System.Threading.Channels;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// A window that opens a conversation while the sync pass is still looking up a receipt for that conversation's kept
// copy (KeptCopies' first half): the pass gives that window the batch too, so it ends on the new receipt. Windows taken
// before that lookup would miss it, and no later batch names the receipt again. Synthetic conversations only.
internal static class KeptReceiptWindowChecks
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-11-29T12:00:00Z");

    public static async Task RunAsync()
    {
        await OpensAsync();
        await ClosesAsync(merged: false);
        await ClosesAsync(merged: true);
    }

    private static async Task OpensAsync()
    {
        var feed = new Feed();
        var backend = new Backend();
        var a = Chat("instagram:kept-receipt-a");
        var b = Chat("google-direct:kept-receipt-b");
        backend.Rows[a.Id] = [Sent(a.Id, read: false)];
        backend.Rows[b.Id] = [Message(b.Id, "other")];
        var cache = new ConversationCache();
        using var chats = new ChatListViewModel(backend);
        using var main = new ConversationViewModel(backend, cache);
        using var late = new ConversationViewModel(backend, cache);
        using var outbox = new Outbox(backend);
        using var composer = new ComposerViewModel(backend, outbox);
        using var lateComposer = new ComposerViewModel(backend, outbox);
        await main.OpenAsync(a);
        await main.OpenAsync(b);
        Check(cache.Peek(a.Id) is { NeedsRead: false }, "the conversation left closed is kept as current");
        using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, main, composer, outbox, kept: new KeptCopies(cache))
            { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
        sync.Start();

        backend.Rows[a.Id] = [Sent(a.Id, read: true)];
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.MessageChanged, a.Id, ["sent"], false, ReceiptOnly: true));
        await backend.Asked.Task.WaitAsync(TimeSpan.FromSeconds(3));
        // The kept copy's lookup is under way: a new window opens the conversation and draws the copy as it is.
        sync.Attach(late, lateComposer);
        await late.OpenAsync(a);
        Check(late.Messages[^1].ReceiptStage == "sent", "the new window drew the kept copy");
        backend.Release.TrySetResult();
        await Until(() => late.Messages.Count > 0 && late.Messages[^1].ReceiptStage == "read", "the new window shows the receipt");
        await sync.StopAsync();
        Console.WriteLine("PASS A window that opens a conversation while its kept copy's receipt is looked up gets that receipt");
    }

    // The other way round: a window showing a conversation closes while the pass looks up another conversation's
    // receipt. The receipt for the conversation it showed was skipped as that window's, and the pass's windows, taken
    // after, no longer have it: its kept copy takes the receipt in the same half. Merged: the lookup under way is a
    // merged conversation's, for a message of one of its members, after every receipt has been looked at.
    private static async Task ClosesAsync(bool merged)
    {
        var feed = new Feed();
        var backend = new Backend();
        var a = Chat("instagram:kept-closing-a");
        var b = Chat("google-direct:kept-closing-b");
        var c = Chat("instagram:kept-closing-c");
        backend.Rows[a.Id] = [Sent(a.Id, read: false)];
        backend.Rows[b.Id] = [Message(b.Id, "other")];
        backend.Rows[c.Id] = [Sent(c.Id, read: false)];
        var d = Chat("google-direct:kept-closing-d");
        backend.Rows[d.Id] = [Message(d.Id, "m")];
        var merges = merged ? new MergedConversations(new PrivateState(new State(), new Tokens())) : null;
        var display = merges is null ? null : await merges.MergeAsync("Synthetic", [d, Chat("instagram:kept-closing-e")]);
        var cache = new ConversationCache();
        using var chats = new ChatListViewModel(backend);
        using var main = new ConversationViewModel(backend, cache);
        var closing = new ConversationViewModel(backend, cache);
        using var outbox = new Outbox(backend);
        using var composer = new ComposerViewModel(backend, outbox);
        using var closingComposer = new ComposerViewModel(backend, outbox);
        using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, main, composer, outbox, kept: new KeptCopies(cache, merges))
            { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
        sync.Attach(closing, closingComposer);
        // The start's resync is over before anything opens, so the copies are current and the receipts below come as an
        // ordinary batch.
        sync.Start();
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected, null, null, false));
        await Until(() => sync.ConnectionState == SyncState.Live, "the start's pass");
        await main.OpenAsync(c);
        await main.OpenAsync(b);
        await closing.OpenAsync(a);
        // The start's sweep marked every copy to be read: each opening reads again, and those reads are done before the
        // receipts.
        await Until(() => !main.IsBusy && !closing.IsBusy && cache.Peek(a.Id) is { NeedsRead: false } && cache.Peek(c.Id) is { NeedsRead: false }, "the openings' reads");
        Check(cache.IsShowing(a.Id) && !cache.IsShowing(c.Id), "the conversations are where the check needs them");
        if (display is not null) cache.Put(new HistorySnapshot(Chat(display), [Message(d.Id, "m")], null, false, new HashSet<string>()));

        backend.Rows[a.Id] = [Sent(a.Id, read: true)];
        backend.Rows[c.Id] = [Sent(c.Id, read: true)];
        // One batch: the shown conversation's receipt first, left to its window, then the closed one's, or a merged
        // member's message, whose lookup is held.
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.MessageChanged, a.Id, ["sent"], false, ReceiptOnly: true));
        if (merged) await feed.Events.Writer.WriteAsync(new(RealtimeKind.MessageChanged, d.Id, ["m"], false));
        else await feed.Events.Writer.WriteAsync(new(RealtimeKind.MessageChanged, c.Id, ["sent"], false, ReceiptOnly: true));
        await backend.Asked.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(backend.AskedFor == (merged ? d.Id : c.Id), "the batch did not start with the closed conversation's lookup");
        // The window closes while that lookup is under way.
        sync.Detach(closing);
        closing.Dispose();
        Check(cache.Peek(a.Id) is { NeedsRead: false } copy && copy.Messages[^1].Delivery.SeenBy.Count == 0, "the closed window's copy is kept as it was");
        backend.Release.TrySetResult();
        if (!merged) await Until(() => cache.Peek(c.Id) is { } kept && kept.Messages[^1].Delivery.SeenBy.Count > 0, "the held lookup's copy takes its receipt");
        await Until(() => cache.Peek(a.Id) is { } closed && closed.Messages[^1].Delivery.SeenBy.Count > 0, "the closed window's copy takes the receipt");
        await sync.StopAsync();
        Console.WriteLine(merged ? "PASS A window that closes while a merged conversation's message is looked up leaves its own receipt to its kept copy"
            : "PASS A window that closes while another conversation's receipt is looked up leaves its own receipt to its kept copy");
    }

    private static void Check(bool value, string reason) { if (!value) throw new Exception("Kept receipt window: " + reason); }

    private static async Task Until(Func<bool> ready, string reason)
    {
        for (var until = DateTimeOffset.UtcNow.AddSeconds(3); DateTimeOffset.UtcNow < until; await Task.Delay(10))
            if (ready()) return;
        Check(ready(), reason);
    }

    private static ChatSummary Chat(string id) => new(id, "Synthetic", "Synthetic person", "Synthetic", "single", At, 1, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Synthetic person")], 1);

    private static ChatMessage Message(string chat, string id) => new(id, chat, "sender", "Synthetic", At, id,
        "Synthetic words", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static ChatMessage Sent(string chat, bool read) => Message(chat, "sent") with
    {
        IsOutgoing = true,
        Delivery = new("SUCCESS", null, null, null, read ? new Dictionary<string, bool?> { [chat + ":person"] = true } : new Dictionary<string, bool?>()),
    };

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-credential");
    }

    private sealed class State : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> rows = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(rows.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { rows[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { rows.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. rows.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }

    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }

    private sealed class Feed : IRealtimeFeed
    {
        public Channel<RealtimeEvent> Events { get; } = Channel.CreateUnbounded<RealtimeEvent>();
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken token)
        { await foreach (var change in Events.Reader.ReadAllAsync(token)) await receive(change, token); }
    }

    // Holds its first message lookup until released: the kept copy's, in the pass's first half.
    private sealed class Backend : IChatReader, IMessageSender, IProviderConnectionState
    {
        public readonly Dictionary<string, ChatMessage[]> Rows = new(StringComparer.Ordinal);
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile string? AskedFor;
        public bool AnyConnected => true;
        public bool IsConnected(string chatId) => true;
        public bool IsScopeConnected(string scope) => true;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([.. Rows.Keys.Select(Chat)], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat(chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(olderThan is null ? Rows.GetValueOrDefault(chatId) ?? [] : [], false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, "synthetic"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) =>
            throw new Exception("No submission is permitted in this fixture");
        public async Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            if (Asked.TrySetResult()) { AskedFor = chatId; await Release.Task.WaitAsync(cancellationToken); }
            return Rows[chatId].Single(message => message.Id == messageId);
        }
    }
}
