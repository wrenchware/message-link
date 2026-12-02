using System.Collections.Concurrent;
using System.Threading.Channels;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.App.Services.Messenger;

internal static class OptimizationChecks
{
    public static async Task RunAsync()
    {
        var saved = new List<int>();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new DebouncedAsyncWriter<int>(async value =>
        {
            saved.Add(value);
            if (value == 99) { writing.SetResult(); await release.Task; }
        }, TimeSpan.FromHours(1));
        for (var i = 0; i < 100; i++) writer.Schedule(i);
        var flush = writer.FlushAsync();
        await writing.Task;
        writer.Schedule(100);
        release.SetResult();
        await flush;
        Check(saved.SequenceEqual([99, 100]), "A burst writes only its last value, and closing drains changes made during a write");

        var cache = new MessageLookupCache(3);
        foreach (var id in new[] { "a", "b", "c" }) cache.Put(Message(id, "gvoice:one:chat"));
        Check(cache.TryGetValue("a", out _), "Recent lookup exists");
        cache.Put(Message("d", "gvoice:two:chat"));
        Check(cache.Count == 3 && !cache.TryGetValue("b", out _) && cache.TryGetValue("a", out _), "Voice cache evicts the least recently used lookup");
        cache.RemoveWhere(message => message.ChatId.StartsWith("gvoice:one:", StringComparison.Ordinal));
        Check(cache.Count == 1 && cache.TryGetValue("d", out _), "Signing out purges only that account's lookups");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await PartialChatPages.ReadAsync(() => Task.FromCanceled<Page<ChatSummary>>(cancellation.Token), "google-direct:", "Google Messages", "cursor", cancellation.Token);
            throw new Exception("Cancellation was swallowed");
        }
        catch (OperationCanceledException) { }
        var failed = await PartialChatPages.ReadAsync(() => throw new IOException("synthetic"), "google-direct:", "Google Messages", "same-cursor", default);
        Check(failed.OldestCursor == "same-cursor" && failed.HasMore && failed.UnavailableScopes!.Single() == "google-direct:", "A failed page retains its retry position and unavailable scope");
        var reader = new Backend();
        reader.Page = new([Chat("google-direct:old"), Chat("instagram:old")], false, null, null);
        using var list = new ChatListViewModel(reader);
        await list.RefreshCommand.ExecuteAsync(null);
        reader.Page = new([Chat("instagram:new")], false, null, null, Warning: "partial", UnavailableScopes: ["google-direct:"]);
        await list.RefreshCommand.ExecuteAsync(null);
        Check(list.Chats.Select(row => row.Chat.Id).ToHashSet().SetEquals(["google-direct:old", "instagram:new"]), "Refreshing a partial inbox preserves only the unavailable provider");
        reader.Page = new([Chat("instagram:new")], false, null, null);
        await list.RefreshCommand.ExecuteAsync(null);
        Check(list.Chats.Count == 1, "An authoritative empty provider may remove its previous conversations");
        var firstRetry = CombinedChatCursor.Next("retry:first", true, new Dictionary<string, string>(), 1)!;
        var secondRetry = CombinedChatCursor.Next("retry:first", true, new Dictionary<string, string>(), 2)!;
        Check(firstRetry != secondRetry && CombinedChatCursor.Decode(secondRetry)!.Google == "retry:first", "Google-only retry cursors advance their retry generation without losing the page");

        var failing = new Feed(); var surviving = new Feed();
        var received = new ConcurrentQueue<RealtimeEvent>();
        using (var lifetime = new CancellationTokenSource())
        {
            var isolated = new CompositeRealtimeFeed(() => true, ("google-direct:", failing), ("instagram:", surviving));
            var pump = isolated.RunAsync((change, _) => { received.Enqueue(change); return Task.CompletedTask; }, lifetime.Token);
            failing.Events.Writer.Complete(new IOException("synthetic failure"));
            await Until(() => received.Any(change => change.Kind == RealtimeKind.Disconnected && change.Scope == "google-direct:"));
            await surviving.Events.Writer.WriteAsync(new(RealtimeKind.MessageChanged, "instagram:still-live"));
            await Until(() => received.Any(change => change.ChatId == "instagram:still-live"));
            lifetime.Cancel();
            try { await pump; } catch (OperationCanceledException) { }
        }

        var guarded = new Backend();
        guarded.Connections["instagram:"] = true;
        using (var pending = new Outbox(guarded))
        using (var draft = new ComposerViewModel(guarded, pending))
        {
            await draft.SelectAsync("instagram:guarded");
            draft.Text = "Synthetic unsent draft";
            guarded.Connections["instagram:"] = false;
            draft.IsLive = false;
            await draft.SendOrQueueAsync();
            guarded.Connections["instagram:"] = true;
            var decision = new TaskCompletionSource<SendPermission>(TaskCreationOptions.RunContinuationsAsynchronously);
            guarded.Permission = decision.Task;
            var recheck = draft.RefreshPermissionAsync();
            Check(draft.IsChecking && draft.IsLive && guarded.Sends == 0, "Reconnect waits for a fresh permission before resuming a queued send");
            decision.SetResult(new(false, "Synthetic refusal"));
            await recheck;
            Check(guarded.Sends == 0 && draft.Text.Length > 0, "A refusal keeps the draft without submitting it");
        }

        var google = new Feed(); var instagram = new Feed();
        var backend = new Backend();
        backend.Connections["google-direct:"] = false;
        backend.Connections["instagram:"] = true;
        var combined = new CompositeRealtimeFeed(() => true, ("google-direct:", google), ("instagram:", instagram));
        using var chats = new ChatListViewModel(backend);
        using var history = new ConversationViewModel(backend, new());
        using var otherHistory = new ConversationViewModel(backend, new());
        using var outbox = new Outbox(backend);
        using var phone = new ComposerViewModel(backend, outbox);
        using var other = new ComposerViewModel(backend, outbox);
        await phone.SelectAsync("google-direct:a");
        await other.SelectAsync("instagram:b");
        using var sync = new SyncViewModel(combined, backend, new Dispatcher(), chats, history, phone, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
        sync.Attach(otherHistory, other);
        sync.Start();
        await instagram.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
        await google.Events.Writer.WriteAsync(new(RealtimeKind.AuthenticationRequired));
        await Until(() => sync.ConnectionState == SyncState.PartiallyConnected);
        Check(other.IsLive && !phone.IsLive, "Google authentication failure leaves the other provider's composer live");
        var checks = backend.Permissions.GetValueOrDefault("instagram:b");
        await google.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "google-direct:unrelated"));
        await Until(() => chats.Chats.Any(row => row.Chat.Id == "google-direct:unrelated") && !chats.IsBusy);
        Check(backend.Permissions.GetValueOrDefault("instagram:b") == checks, "An unrelated provider event does not recheck the open composer");
        backend.Connections["google-direct:"] = true;
        await google.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
        await Until(() => phone.IsLive && sync.ConnectionState == SyncState.Live);
        backend.Connections["instagram:"] = false;
        await instagram.Events.Writer.WriteAsync(new(RealtimeKind.Disconnected));
        await Until(() => !other.IsLive && sync.ConnectionState == SyncState.PartiallyConnected);
        Check(phone.IsLive, "Disconnecting the secondary provider preserves the recovered provider");
        await other.SelectAsync("google-direct:c");
        Check(other.IsLive, "Changing selection computes availability from the new conversation's provider");
        await sync.StopAsync();
        Check(!phone.IsLive && !other.IsLive, "Stopping the coordinator revokes every composer");

        // A window showing a conversation whose service is down still keeps the ones it holds closed: a connection's
        // resync marks them to be read on opening rather than passing over the whole window.
        var down = new Feed(); var up = new Feed();
        var split = new Backend();
        split.Connections["google-direct:"] = false; split.Connections["instagram:"] = true;
        var kept = new ConversationCache();
        using var splitChats = new ChatListViewModel(split);
        using var shown = new ConversationViewModel(split, kept);
        using var splitOutbox = new Outbox(split);
        using var splitComposer = new ComposerViewModel(split, splitOutbox);
        await shown.OpenAsync(Chat("instagram:kept"));
        await shown.OpenAsync(Chat("google-direct:shown"));
        Check(kept.Peek("instagram:kept") is { NeedsRead: false }, "The conversation left closed is kept as read");
        using var splitSync = new SyncViewModel(new CompositeRealtimeFeed(() => true, ("google-direct:", down), ("instagram:", up)),
            split, new Dispatcher(), splitChats, shown, splitComposer, splitOutbox, kept: new KeptCopies(kept)) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
        splitSync.Start();
        await up.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
        try { await Until(() => kept.Peek("instagram:kept") is { NeedsRead: true }); }
        catch (OperationCanceledException) { Check(false, "A resync passed over the closed conversations of a window whose open one's service is down"); }
        Check(shown.ActiveChatId == "google-direct:shown", "The open conversation stays as it was while its service is down");
        await splitSync.StopAsync();
        Console.WriteLine("PASS Optimization regressions: coalesced persistence, bounded lookup, partial pages, provider isolation and selective checks");
    }

    private static void Check(bool value, string reason) { if (!value) throw new Exception(reason); }
    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }
    private static ChatSummary Chat(string id) => new(id, "synthetic", "Synthetic", "Network", "single", null, 0,
        false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
    private static ChatMessage Message(string id, string chat) => new(id, chat, "synthetic", "Synthetic", DateTimeOffset.UnixEpoch,
        id, "synthetic", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }
    private sealed class Feed : IRealtimeFeed
    {
        public Channel<RealtimeEvent> Events { get; } = Channel.CreateUnbounded<RealtimeEvent>();
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken token)
        { await foreach (var change in Events.Reader.ReadAllAsync(token)) await receive(change, token); }
    }
    private sealed class Backend : IChatReader, IMessageSender, IProviderConnectionState
    {
        public ConcurrentDictionary<string, bool> Connections { get; } = new();
        public ConcurrentDictionary<string, int> Permissions { get; } = new();
        public Page<ChatSummary> Page = new([], false, null, null);
        public Task<SendPermission>? Permission;
        public int Sends;
        public bool AnyConnected => Connections.Values.Any(value => value);
        public bool IsConnected(string chatId) => Connections.Any(pair => pair.Value && chatId.StartsWith(pair.Key, StringComparison.Ordinal));
        public bool IsScopeConnected(string scope) => Connections.GetValueOrDefault(scope);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(Page);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat(chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default)
        { Permissions.AddOrUpdate(chatId, 1, (_, count) => count + 1); return Permission ?? Task.FromResult(new SendPermission(IsConnected(chatId), "synthetic")); }
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { Sends++; throw new Exception("No submission is permitted in this fixture"); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("No pending messages");
    }
}
