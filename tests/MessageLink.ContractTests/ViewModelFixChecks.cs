using System.Threading.Channels;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The list's redraw does not wait on a slow preview read, a busy merged conversation does not hold every service's
// list, and the smaller rules around them.
internal static class ViewModelFixChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
    public static async Task RunAsync()
    {
        await CheckListDrawsPastWaitingFillAsync();
        await CheckTrailingRedrawAsync();
        await CheckMergedArrivalScrollsAsync();
        await CheckBadgeCountAsync();
        await CheckFreshHistoryDrawnBeforeSaveAsync();
        await CheckHeldHistoryDrawnFirstAsync();
        await CheckDeleteKeepsOtherHistoriesAsync();
        await CheckMergedDoesNotHoldListAsync();
        await CheckCaughtUpNotReappliedAsync();
        CheckReconnectInvalidation();
    }

    // A preview fill whose history read never answers must not hold the list's redraw for everybody: a new
    // conversation, a pin, a conversation revealed from a notification would all wait for that unrelated read.
    private static async Task CheckListDrawsPastWaitingFillAsync()
    {
        var reader = new Reader();
        reader.Held.Add("c");
        using var model = new ChatListViewModel(new InboxState(reader, follower: new NamedRows())) { ProgressDelay = TimeSpan.Zero };
        await model.RefreshCommand.ExecuteAsync(null);
        Check(reader.HistoryReads == 1 && model.Chats.Count == 1);
        reader.Chats["new"] = Chat("new", minutes: 30);
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "new", ["new"])], false, default);
        Check(model.Chats.First().Chat.Id == "new");
        model.Inbox.ApplyLocalSetting("c", ChatSetting.Pinned, true);
        Check(model.Chats.First().Chat.Id == "c");
        model.PromoteChat(Chat("fresh", minutes: -30));
        Check(model.Chats.Any(row => row.Chat.Id == "fresh"));
        var (row, cleared) = model.RevealChat(Chat("old", minutes: -60) with { IsArchived = true });
        Check(row?.Chat.Id == "old" && model.Scope == InboxScope.Archived && cleared.HasFlag(ChatListFilters.Scope));
        // The read was waiting throughout.
        Check(reader.HistoryReads == 1 && !reader.Pending["c"].Task.IsCompleted);
        // Back in the inbox the pinned row is still first, and takes its line when the read answers.
        model.ClearFilters(InboxScope.Inbox);
        var waiting = model.Chats.First();
        Check(waiting.Chat.Id == "c");
        reader.Pending["c"].SetResult(new([Message("c", "visible")], false, null, null));
        // The row itself rather than the collection: in this harness the fill finishes on another thread.
        await Until(() => waiting.Line.Words == "visible c");
        await Task.Delay(100);
        Console.WriteLine("PASS A preview read that is still waiting holds up no new conversation, pin or revealed conversation in the list");
    }

    // With an interface thread to come back to, batch work that asks again inside the flush window is drawn by a
    // trailing redraw, not by whoever next happens to rebuild, and one drawn while a fill has waited a second says so.
    private static async Task CheckTrailingRedrawAsync()
    {
        var reader = new Reader();
        reader.Chats["b"] = Chat("b", minutes: 0, hidden: true);
        reader.Held.Add("b");
        var context = new QueueContext();
        var previous = SynchronizationContext.Current;
        ChatListViewModel model;
        SynchronizationContext.SetSynchronizationContext(context);
        try { model = new ChatListViewModel(new InboxState(reader) { WaitingRedrawReport = TimeSpan.FromMilliseconds(400) }) { ProgressDelay = TimeSpan.Zero }; }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        using (model)
        {
            var lines = new List<string>();
            model.Inbox.Allocated += (_, line) => { lock (lines) lines.Add(line); };
            await model.RefreshCommand.ExecuteAsync(null);
            // "c" filled at once, inside the flush window of the rebuild before it; "b" is still reading.
            Check(model.Chats.Single(r => r.Chat.Id == "c").Line.Words == "visible c" && !reader.Pending["b"].Task.IsCompleted);
            Check(context.Pump() == 0);
            // Past the 300 ms flush and the report threshold (a second in the app), with room to spare.
            await Task.Delay(700);
            Check(context.Pump() == 1);
            lock (lines) Check(lines.Count(line => line.StartsWith("list redraw flushed during a waiting batch kind=previews waited_ms=", StringComparison.Ordinal)) == 1);
            var waiting = model.Chats.Single(r => r.Chat.Id == "b");
            reader.Pending["b"].SetResult(new([Message("b", "visible")], false, null, null));
            await Until(() => waiting.Line.Words == "visible b");
            // Fixed: a trailing redraw that finds nothing wanted says nothing and gives no signal that it ran.
            await Task.Delay(400);
            context.Pump();
            // The fill has ended, so a trailing redraw it may have left finds nothing wanted and says nothing.
            lock (lines) Check(lines.Count(line => line.StartsWith("list redraw", StringComparison.Ordinal)) == 1);
        }
        Console.WriteLine("PASS Batch work drawn inside the flush window gets one trailing redraw, reported once when a fill has waited");
    }

    // Events name the provider's conversation, and a merged one is listed under its own row.
    private static async Task CheckMergedArrivalScrollsAsync()
    {
        var (model, merges, reader) = await MergedList(secondAccount: false);
        using (model)
        {
            var arrivals = 0;
            model.NewMessagesReceived += (_, _) => arrivals++;
            Check(model.Chats.Any(row => MergedConversations.IsMerged(row.Chat.Id)) && model.Chats.All(row => row.Chat.Id != "google-direct:a"));
            await model.Inbox.ApplyEventsAsync([new(RealtimeKind.MessageChanged, "google-direct:a", ["new"], true)], false, default);
            Check(arrivals == 1);
            // A conversation the list does not show still does not count.
            reader.Chats["google-direct:hidden"] = Chat("google-direct:hidden", minutes: 5) with { IsArchived = true };
            await model.Inbox.ApplyEventsAsync([new(RealtimeKind.MessageChanged, "google-direct:hidden", ["new"], true)], false, default);
            Check(arrivals == 1);
        }
        Console.WriteLine("PASS A new message in a merged conversation brings the list to the top like any other");
    }

    // One real account with a merge in it: the merge's "local" account is not a second service, and turning badges off
    // and on again agrees with what the next rebuild draws.
    private static async Task CheckBadgeCountAsync()
    {
        foreach (var second in new[] { false, true })
        {
            var (model, _, _) = await MergedList(second);
            using (model)
            {
                Check(model.Chats.All(row => row.ShowNetworkBadge == second));
                model.ShowServiceBadges = false;
                Check(model.Chats.All(row => !row.ShowNetworkBadge));
                model.ShowServiceBadges = true;
                var toggled = model.Chats.Select(row => row.ShowNetworkBadge).ToArray();
                model.Inbox.Publish();
                Check(toggled.SequenceEqual(model.Chats.Select(row => row.ShowNetworkBadge)) && toggled.All(shown => shown == second));
            }
        }
        Console.WriteLine("PASS Service badges count real accounts only, the same way when toggled as when the list rebuilds");
    }

    // An opening says how long its read took and what its drawing changed; a conversation held in memory is drawn again
    // with nothing read.
    private static async Task CheckFreshHistoryDrawnBeforeSaveAsync()
    {
        var reader = new Reader();
        using var history = new ConversationViewModel(reader, new ConversationCache());
        var lines = new List<string>();
        history.Timed += (_, line) => lines.Add(line);
        await history.OpenAsync(reader.Chats["c"]);
        Check(!history.IsBusy && lines.Count == 1 && lines[0].StartsWith("history open read_ms=", StringComparison.Ordinal) &&
            lines[0].Contains(" render_after_read_ms=") && lines[0].EndsWith($" refresh=False first=none held=0 drawn={history.Messages.Count} changed=0/{history.Messages.Count}/0/0 same=0", StringComparison.Ordinal));
        await history.OpenAsync(reader.Chats["new"] = Chat("new", minutes: 1));
        await history.OpenAsync(reader.Chats["c"]);
        Check(lines.Count == 2);
        Console.WriteLine("PASS An opening's line says its read and what its drawing changed; a held conversation reopens with no read");
    }

    // An opening conversation with no thread copies draws what a provider holds on this PC while its read is still out,
    // and only when the holder vouches for every message up to now.
    private static async Task CheckHeldHistoryDrawnFirstAsync()
    {
        var reader = new Reader();
        reader.Held.Add("c");
        var windows = new HeldWindows();
        ChatMessage At_(string id, int minutes) => Message("c", id) with { Timestamp = At.AddMinutes(minutes) };
        windows.Held["c"] = new([At_("h1", 1), At_("h2", 2)], false);
        var lines = new List<string>();
        static bool Shows(ConversationViewModel history, params string[] ids) => ids.All(id => history.Messages.Any(row => row.Message.Id == id));
        using (var history = new ConversationViewModel(reader, new ConversationCache(), windows: windows))
        {
            history.Timed += (_, line) => lines.Add(line);
            var opening = history.OpenAsync(reader.Chats["c"]);
            await Until(() => reader.Pending.ContainsKey("c"));
            // Fixed: the read is parked on its pending answer and gives no signal that anything else could happen.
            await Task.Delay(50);
            Check(!opening.IsCompleted && Shows(history, "h1", "h2") && history.Messages.Count == 2);
            reader.Pending["c"].SetResult(new([At_("h1", 1), At_("h2", 2)], false, null, null));
            await opening;
            Check(lines[^1].Contains(" first=archive held=2 drawn=2 changed=", StringComparison.Ordinal) && windows.Asked[^1] == ("c", DateTimeOffset.MinValue));
        }
        // A holder that cannot vouch (null) leaves the conversation waiting for its read.
        reader.Chats["d"] = Chat("d", minutes: 0);
        reader.Held.Add("d");
        using (var history = new ConversationViewModel(reader, new ConversationCache(), windows: windows))
        {
            history.Timed += (_, line) => lines.Add(line);
            var opening = history.OpenAsync(reader.Chats["d"]);
            await Until(() => reader.Pending.ContainsKey("d"));
            Check(history.Messages.Count == 0);
            reader.Pending["d"].SetResult(new([Message("d", "visible")], false, null, null));
            await opening;
            Check(lines[^1].Contains(" first=none held=0 drawn=1 changed=", StringComparison.Ordinal));
        }
        Console.WriteLine("PASS An opening conversation draws what this PC holds of its newest messages while the read is out");
    }
    private sealed class HeldWindows : IHistoryWindowReader
    {
        public readonly Dictionary<string, HeldHistory> Held = [];
        public readonly List<(string Chat, DateTimeOffset After)> Asked = [];
        public bool CanReadWindow(string chatId) => false;
        public Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default) =>
            throw new Exception("No windows here");
        public Task<HeldHistory?> ReadHeldAsync(string chatId, DateTimeOffset after, int limit, CancellationToken cancellationToken = default)
        {
            Asked.Add((chatId, after));
            return Task.FromResult(Held.TryGetValue(chatId, out var held) ? held with { Messages = [.. held.Messages.Where(m => m.Timestamp > after)] } : null);
        }
    }

    // The history cache is shared with every window. A delete of the open conversation empties only its own.
    private static async Task CheckDeleteKeepsOtherHistoriesAsync()
    {
        var reader = new Reader();
        reader.Chats["x"] = Chat("x", minutes: 1);
        var cache = new ConversationCache();
        using var history = new ConversationViewModel(reader, cache);
        await history.OpenAsync(reader.Chats["x"]);
        await history.OpenAsync(reader.Chats["c"]);
        Check(cache.Peek("x") is not null && cache.Peek("c") is not null);
        await history.ApplyEventsAsync(reader, [new(RealtimeKind.ChatDeleted, "c", ["c"])], false, default);
        Check(history.ActiveChatId is null && cache.Peek("c") is null && cache.Peek("x") is not null);
        var reads = reader.HistoryReads;
        await history.OpenAsync(reader.Chats["x"]);
        Check(reader.HistoryReads == reads && history.Messages.Count > 0);
        Console.WriteLine("PASS Deleting the open conversation keeps every other conversation's kept history");
    }

    // A merged conversation's id belongs to no service, and the app's router answers for it with Google's connection.
    // Opening one while Google is connected must not hold every service's list for as long as it reads its members.
    private static async Task CheckMergedDoesNotHoldListAsync()
    {
        var feed = new Feed(); var backend = new LinkedBackend { MergedConnected = true };
        using var chats = new ChatListViewModel(new InboxState(backend, follower: new NamedRows()));
        using var history = new ConversationViewModel(backend, new());
        using var outbox = new Outbox(backend);
        using var composer = new ComposerViewModel(backend, outbox);
        using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats.Inbox, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
        sync.Start();
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
        await Until(() => chats.Chats.Count == 1 && !chats.IsBusy && sync.ConnectionState == SyncState.Live);
        backend.HoldHistory = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = history.OpenAsync(LinkedBackend.Chat("merged:linked"));
        await Until(() => history.IsBusy);
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "during"));
        await Until(() => chats.Chats.Any(c => c.Chat.Id == "during"));
        Check(history.IsBusy);
        backend.HoldHistory.SetResult(new([], false, null, null)); backend.HoldHistory = null;
        await opening;
        await Until(() => sync.ConnectionState == SyncState.Live);
        await sync.StopAsync();
        Console.WriteLine("PASS A busy merged conversation leaves every service's list updating while Google is connected");
    }

    // A pop-out merged conversation stays busy; the main window already took what was held on the first pass. Taking
    // the held resync again every half second would cost a read of its conversation each time, and an Instagram
    // request if it shows one, for as long as the pop-out stays busy.
    private static async Task CheckCaughtUpNotReappliedAsync()
    {
        var feed = new Feed(); var backend = new LinkedBackend();
        using var chats = new ChatListViewModel(new InboxState(backend, follower: new NamedRows()));
        using var history = new ConversationViewModel(backend, new());
        using var outbox = new Outbox(backend);
        using var composer = new ComposerViewModel(backend, outbox);
        using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats.Inbox, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
        using var window = new ConversationViewModel(backend, new());
        using var windowComposer = new ComposerViewModel(backend, outbox);
        var lines = new List<string>();
        sync.Allocated += (_, line) => { lock (lines) lines.Add(line); };
        sync.Attach(window, windowComposer);
        sync.Start();
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
        await Until(() => chats.Chats.Count == 1 && !chats.IsBusy && sync.ConnectionState == SyncState.Live);
        await history.OpenAsync(LinkedBackend.Chat("c"));
        backend.HoldHistory = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = window.OpenAsync(LinkedBackend.Chat("merged:linked"));
        await Until(() => window.IsBusy);
        var before = backend.ReadsOf("c");
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
        await Until(() => { lock (lines) return lines.Any(line => line.StartsWith("sync conversation busy", StringComparison.Ordinal)); });
        // The main window took the resync once.
        Check(backend.ReadsOf("c") > before);
        var taken = backend.ReadsOf("c");
        // Ten passes at Quick spacing; 2.5 s at the app's is five.
        await Task.Delay(Quick.HistoryRetry * 10);
        Check(backend.ReadsOf("c") == taken && window.IsBusy);
        backend.HoldHistory.SetResult(new([], false, null, null)); backend.HoldHistory = null;
        await opening;
        await Until(() => sync.ConnectionState == SyncState.Live);
        lock (lines) Check(lines.Any(line => line.StartsWith("sync conversation caught up", StringComparison.Ordinal)));
        // Once caught up, a later change reaches the main window as usual.
        var settled = backend.ReadsOf("c");
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.ResyncRequired));
        await Until(() => backend.ReadsOf("c") > settled);
        await sync.StopAsync();
        Console.WriteLine("PASS A window that took what was held is not given it again while another stays busy");
    }

    // Removing a reconnected service's summaries walks the messages in one pass, not once per conversation, and leaves
    // the same. A thousand conversations near the catalog's capacity take a walk per conversation about 170 ms here and
    // one pass a few; the bound sits well clear of both, so it fails on the walk and not on a busy machine.
    private static void CheckReconnectInvalidation()
    {
        var catalog = new LocalSearchCatalog();
        var generation = catalog.SetProfile(new ProfileEpochs(_ => Task.FromResult<string?>("profile")).Current);
        var summaries = Enumerable.Range(0, 1000).Select(n => Chat($"messenger:{n}", minutes: n))
            .Concat(Enumerable.Range(0, 10).Select(n => Chat($"instagram:{n}", minutes: n))).ToArray();
        catalog.Observe(summaries, generation);
        catalog.Observe(summaries.SelectMany(chat => Enumerable.Range(0, chat.Id.StartsWith("messenger:", StringComparison.Ordinal) ? 19 : 5)
            .Select(n => Message(chat.Id, "m" + n))).ToArray(), generation);
        Check(catalog.Search(new("", SearchKind.Messages), default).Count == 1000 * 19 + 10 * 5);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        catalog.Invalidate(new(RealtimeKind.Connected, Scope: "messenger:"));
        timer.Stop();
        var left = catalog.Search(new("", SearchKind.Messages), default);
        Check(left.Count == 10 * 5 && left.All(hit => hit.Chat.Id.StartsWith("instagram:", StringComparison.Ordinal)));
        var conversations = catalog.Search(new("Person", SearchKind.Conversations), default);
        Check(conversations.Count == 10 && conversations.All(hit => hit.Chat.Id.StartsWith("instagram:", StringComparison.Ordinal)));
        Check(timer.ElapsedMilliseconds < 50);
        Console.WriteLine($"PASS A reconnect removes its service from local search in one pass over the messages ({timer.ElapsedMilliseconds} ms for 1,000 conversations)");
    }

    private static async Task<(ChatListViewModel Model, MergedConversations Merges, Reader Reader)> MergedList(bool secondAccount)
    {
        var reader = new Reader();
        reader.Chats.Clear();
        foreach (var id in new[] { "google-direct:a", "google-direct:b", "google-direct:c" }) reader.Chats[id] = Chat(id, minutes: 0);
        if (secondAccount) reader.Chats["messenger:d"] = Chat("messenger:d", minutes: 0) with { AccountId = "messenger" };
        var state = new PrivateState(new MemoryStore(), new Tokens());
        var merges = new MergedConversations(state);
        await merges.MergeAsync("Combined", [reader.Chats["google-direct:a"], reader.Chats["google-direct:b"]]);
        var model = new ChatListViewModel(new InboxState(reader, state, merges, follower: new NamedRows()), merges: merges);
        await model.RefreshCommand.ExecuteAsync(null);
        return (model, merges, reader);
    }
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"View model fix assertion failed at line {line}"); }
    private static ChatMessage Message(string chat, string id) => new(id, chat, "p", "Person", At, id, id + " " + chat.Split(':')[^1], "TEXT",
        false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    private static ChatSummary Chat(string id, int minutes, bool hidden = false) => new(id, "a", "Person " + id, "Network", "single", At.AddMinutes(minutes), 0,
        false, false, false, false, null, hidden ? Message(id, "hidden") with { IsHidden = true } : Message(id, "preview"), [], null, null, ChatCapabilities.Unknown,
        [new(id + ":person", "Person")], 1);

    // "c" carries only a hidden preview, so the list fills its line from history. A conversation in Held reads history
    // only when the check says so.
    private sealed class Reader : IChatReader, IMessageSender
    {
        public readonly Dictionary<string, ChatSummary> Chats = new() { ["c"] = Chat("c", minutes: 0, hidden: true) };
        public readonly HashSet<string> Held = [];
        public readonly Dictionary<string, TaskCompletionSource<Page<ChatMessage>>> Pending = [];
        public int HistoryReads;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new Page<ChatSummary>([.. Chats.Values.Where(chat => !chat.IsArchived)], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats[chatId]);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            HistoryReads++;
            if (Held.Contains(chatId))
            {
                if (!Pending.TryGetValue(chatId, out var pending)) Pending[chatId] = pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return pending.Task;
            }
            return Task.FromResult(new Page<ChatMessage>([Message(chatId, "visible"), Message(chatId, "hidden") with { IsHidden = true }], false, null, null));
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("These checks never send");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("No pending messages here");
    }
    // Posts wait until the check pumps them, as a dispatcher's would until its thread is free.
    private sealed class QueueContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> posted = new();
        public override void Post(SendOrPostCallback d, object? state) => posted.Enqueue((d, state));
        public int Pump() { var ran = 0; while (posted.TryDequeue(out var item)) { item.Callback(item.State); ran++; } return ran; }
    }
    private sealed class MemoryStore : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }
    private sealed class Tokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile"); }
    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }
    private sealed class Feed : IRealtimeFeed
    {
        public Channel<RealtimeEvent> Events { get; } = Channel.CreateUnbounded<RealtimeEvent>();
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            await foreach (var change in Events.Reader.ReadAllAsync(cancellationToken)) await receive(change, cancellationToken);
        }
    }
    // Every service is connected. Whether the router calls a merged id connected follows Google's connection.
    private sealed class LinkedBackend : IChatReader, IMessageSender, IProviderConnectionState
    {
        public bool MergedConnected { get; init; }
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> reads = new();
        public int ReadsOf(string chatId) => reads.GetValueOrDefault(chatId);
        public TaskCompletionSource<Page<ChatMessage>>? HoldHistory { get; set; }
        public static ChatSummary Chat(string id) => new(id, "a", id, "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public bool AnyConnected => true;
        public bool IsConnected(string chatId) => MergedConnected || !chatId.StartsWith("merged:", StringComparison.Ordinal);
        public bool IsScopeConnected(string scope) => true;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([Chat("c")], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        { reads.AddOrUpdate(chatId, 1, (_, count) => count + 1); return Task.FromResult(Chat(chatId)); }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            HoldHistory is { } hold && chatId.StartsWith("merged:", StringComparison.Ordinal) ? hold.Task : Task.FromResult(new Page<ChatMessage>([], false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Sync must never submit a message");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("No pending messages in this fixture");
    }
}
