using System.Threading.Channels;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class SyncChecks
{
    public static async Task RunAsync()
    {
        foreach (var failFirst in new[] { false, true })
        {
            var feed = new Feed(); var backend = new Backend { FailFirst = failFirst };
            using var chats = new ChatListViewModel(backend);
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            sync.Start();
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            await UntilAsync(() => composer.IsLive && chats.Chats.Count == 1);
            var snapshots = backend.Snapshots;
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Disconnected));
            await UntilAsync(() => !composer.IsLive && sync.Status.StartsWith("Disconnected"));
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            await UntilAsync(() => composer.IsLive && backend.Snapshots > snapshots);
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.AuthenticationRequired));
            await UntilAsync(() => !composer.IsLive && sync.Status.Contains("sign in again"));
            await sync.StopAsync();
            Console.WriteLine(failFirst
                ? "PASS Failed resync recovers with backoff; reconnect refreshes authoritative state"
                : "PASS Coordinator gates sends through connect/disconnect/authentication and resnapshots after reconnect");
        }
        {
            var feed = new Feed(); var backend = new Backend { Hold = new() };
            using var chats = new ChatListViewModel(backend);
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            var loading = chats.RefreshCommand.ExecuteAsync(null);
            sync.Start();
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            await UntilAsync(() => composer.IsLive);
            if (!chats.IsBusy) throw new Exception("Sync assertion failed");
            var hold = backend.Hold!; backend.Hold = null;
            hold.SetResult(new Page<ChatSummary>([], false, null, null)); await loading;
            await sync.StopAsync();
            Console.WriteLine("PASS Sending is live as soon as the connection is, without waiting for the initial conversation load");
        }
        {
            // A batch that arrives while the list is still loading is held, not dropped. Dropping it leaves a full
            // resync as the only way back, and a full resync re-reads every conversation from every provider —
            // eighteen megabytes, measured, to recover events that were still in hand. Both full resyncs in one
            // measured session were this.
            var feed = new Feed(); var backend = new Backend();
            using var chats = new ChatListViewModel(backend);
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            sync.Start();
            // Connect and settle first, so the held batch below is an ordinary one rather than a full resync — a
            // full resync replaces the whole list from a snapshot and never looks at the events at all.
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            await UntilAsync(() => composer.IsLive && chats.Chats.Count == 1 && !chats.IsBusy);
            // Now the list is loading again, so a batch arriving cannot be applied yet.
            backend.Hold = new();
            var loading = chats.RefreshCommand.ExecuteAsync(null);
            await UntilAsync(() => chats.IsBusy);
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "held"));
            await UntilAsync(() => sync.Status.StartsWith("Waiting"));
            if (chats.Chats.Any(c => c.Chat.Id == "held")) throw new Exception("Sync assertion failed");
            var snapshots = backend.Snapshots;
            // The load finishes and the held batch is applied rather than thrown away — and applied as itself,
            // without the full re-read of every conversation that dropping it would make necessary.
            var hold = backend.Hold!; backend.Hold = null;
            hold.SetResult(new Page<ChatSummary>([], false, null, null)); await loading;
            await UntilAsync(() => chats.Chats.Any(c => c.Chat.Id == "held"));
            if (backend.Snapshots != snapshots) throw new Exception("Sync assertion failed");
            await sync.StopAsync();
            Console.WriteLine("PASS A batch held back by a busy list is applied afterwards rather than costing a full resync");
        }
        {
            // The list cache is written at most once a second however often the list changes. It copies and seals
            // every conversation each time — a measured megabyte — so run after every realtime event, ten messages
            // arriving in a burst would write the same list ten times. Only the last of those is ever read.
            var feed = new Feed(); var backend = new Backend();
            var store = new CountingState();
            using var chats = new ChatListViewModel(backend, new PrivateState(store, new Tokens("synthetic-profile")));
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            sync.Start();
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            await UntilAsync(() => composer.IsLive && chats.Chats.Count == 1 && !chats.IsBusy);
            await UntilAsync(() => store.Writes > 0);
            var settled = store.Writes;
            // A burst of conversations changing, one after another.
            for (var index = 0; index < 8; index++)
                await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "burst" + index));
            await UntilAsync(() => chats.Chats.Any(c => c.Chat.Id == "burst7"));
            // Every one of them reached the list; the list did not reach the disk eight times over.
            if (store.Writes - settled > 3) throw new Exception("Sync assertion failed");
            // And what does land is the newest state, not an intermediate one — the whole point of deferring it.
            await UntilAsync(() => (store.Last ?? "").Contains("burst7", StringComparison.Ordinal));
            await sync.StopAsync();
            Console.WriteLine("PASS The conversation cache is written once for a burst and holds the newest list when it lands");
        }
        {
            // A linked conversation waiting on a service that cannot connect stays busy for as long as that service
            // takes to give up. Its events must not cost a full resync every second meanwhile — every conversation
            // re-read from every provider, 1.7 s apart for minutes — when only the conversation is behind.
            var feed = new Feed(); var backend = new LinkedBackend();
            using var chats = new ChatListViewModel(backend);
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            var lines = new List<string>();
            sync.Allocated += (_, line) => { lock (lines) lines.Add(line); };
            sync.Start();
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            // No conversation is open yet, so no composer is live; the coordinator itself is.
            await UntilAsync(() => chats.Chats.Count == 1 && !chats.IsBusy && sync.ConnectionState == SyncState.Live);
            backend.HoldHistory = new();
            var opening = history.OpenAsync(LinkedBackend.Chat("merged:linked"));
            await UntilAsync(() => history.IsBusy);
            var snapshots = backend.Snapshots;
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "during"));
            // The list takes the event at once, whatever the conversation is doing.
            await UntilAsync(() => chats.Chats.Any(c => c.Chat.Id == "during") && sync.Status.StartsWith("Waiting"));
            // Ten held-event passes and ten resync waits at Quick spacing (at the app's, five and two take over 2.5 s).
            await Task.Delay(Quick.HistoryRetry * 10);
            if (backend.Snapshots != snapshots) throw new Exception("Sync assertion failed: a busy conversation re-read the whole list");
            lock (lines) if (lines.Count(line => line.StartsWith("sync conversation busy", StringComparison.Ordinal)) != 1) throw new Exception("Sync assertion failed");
            // Once it has loaded, the conversation is given what it missed, and the coordinator is live again.
            backend.HoldHistory.SetResult(new Page<ChatMessage>([], false, null, null)); backend.HoldHistory = null;
            await opening;
            await UntilAsync(() => sync.ConnectionState == SyncState.Live);
            lock (lines) if (!lines.Any(line => line.StartsWith("sync conversation caught up held=1", StringComparison.Ordinal))) throw new Exception("Sync assertion failed");
            if (backend.Snapshots != snapshots) throw new Exception("Sync assertion failed");
            await sync.StopAsync();
            Console.WriteLine("PASS A busy linked conversation holds its own events without re-reading the whole list every second");
        }
        {
            // A service that needs pairing or signing in again says so, instead of "unavailable … check connection
            // settings", which reads as something to wait out.
            var feed = new Feed(); var backend = new ScopedBackend();
            using var chats = new ChatListViewModel(backend);
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            sync.Start();
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected, Scope: "messenger:"));
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.AuthenticationRequired, Scope: "google-direct:"));
            await UntilAsync(() => sync.Warning == "Google Messages needs pairing again. Sign in again on your Message Link Server's page.");
            // Only the sign-in expired and the phone keeps the pairing: renewing it is what is asked for, not a new
            // pairing.
            backend.SignInOnly = true;
            if (sync.Warning != "Google Messages needs its sign-in renewed. Sign in again on your Message Link Server's page.") throw new Exception("Sync assertion failed");
            backend.SignInOnly = false;
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Disconnected, Scope: "google-direct:"));
            await UntilAsync(() => sync.Warning?.StartsWith("Google Messages is unavailable.", StringComparison.Ordinal) == true);
            await sync.StopAsync();
            Console.WriteLine("PASS A service that needs pairing again says so, and one that is only unreachable says that");
        }
        {
            var feed = new Feed(); var backend = new Backend();
            using var chats = new ChatListViewModel(backend);
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            using var window = new ConversationViewModel(backend, new());
            using var windowComposer = new ComposerViewModel(backend, outbox);
            sync.Attach(window, windowComposer);
            sync.Start();
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            await UntilAsync(() => composer.IsLive && windowComposer.IsLive);
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Disconnected));
            await UntilAsync(() => !composer.IsLive && !windowComposer.IsLive);
            sync.Detach(window);
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            await UntilAsync(() => composer.IsLive);
            if (windowComposer.IsLive) throw new Exception("Sync assertion failed");
            await sync.StopAsync();
            Console.WriteLine("PASS Conversations in their own windows follow the connection until they close");
        }
        {
            // Arrival to applied is logged as counts and milliseconds only, once per batch, and never for a history
            // snapshot.
            var feed = new Feed(); var backend = new Backend();
            using var chats = new ChatListViewModel(backend);
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            var lines = new List<string>();
            sync.Allocated += (_, line) => { lock (lines) lines.Add(line); };
            sync.Start();
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            await UntilAsync(() => composer.IsLive && chats.Chats.Count == 1 && !chats.IsBusy);
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "old1", IsHistory: true));
            await UntilAsync(() => chats.Chats.Any(c => c.Chat.Id == "old1"));
            await Task.Delay(Quick.HistoryRetry * 4);
            lock (lines) if (lines.Any(line => line.StartsWith("sync event_applied", StringComparison.Ordinal))) throw new Exception("Sync assertion failed: a history event was timed");
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "live1"));
            await UntilAsync(() => { lock (lines) return lines.Any(line => line.StartsWith("sync event_applied", StringComparison.Ordinal)); });
            await sync.StopAsync();
            lock (lines)
            {
                var applied = lines.Where(line => line.StartsWith("sync event_applied", StringComparison.Ordinal)).ToArray();
                if (applied.Length != 1 || !System.Text.RegularExpressions.Regex.IsMatch(applied[0],
                    @"^sync event_applied list=1 list_avg_ms=\d+ list_worst_ms=\d+ open=0 open_avg_ms=0 open_worst_ms=0$"))
                    throw new Exception("Sync assertion failed: event timing line");
            }
            Console.WriteLine("PASS A live event is timed from arrival to applied in one fixed line; a history snapshot is not");
        }
        {
            // The launch stops sync before its first start (MainWindow's connect), and again later. A stop must not
            // leave the batcher's wake complete: the next start's loop would return from every wait at once, about
            // one core and 1.3 GB a second for the whole session.
            var feed = new Feed(); var backend = new Backend();
            using var chats = new ChatListViewModel(backend);
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            foreach (var round in new[] { "before the first start", "after a run" })
            {
                await sync.StopAsync();
                sync.Start();
                await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
                await UntilAsync(() => composer.IsLive && chats.Chats.Count == 1 && !chats.IsBusy);
                await Task.Delay(Quick.HistoryRetry * 2);
                var before = sync.FeedWaitsEnded;
                await Task.Delay(Quick.HistoryRetry * 4);
                if (sync.FeedWaitsEnded - before > 2) throw new Exception($"Sync assertion failed: an idle feed woke {sync.FeedWaitsEnded - before} times {round}");
                await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "after " + round));
                await UntilAsync(() => chats.Chats.Any(c => c.Chat.Id == "after " + round));
            }
            await sync.StopAsync();
            Console.WriteLine("PASS A feed stopped before its start, or between runs, waits idle and still takes the next event");
        }
    }
    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
    // Counts writes and keeps the last one, so "written once for a burst" and "holds the newest" are both readable.
    private sealed class CountingState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public int Writes;
        public string? Last;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            values[key] = value;
            // The list is the only thing writing in this fixture, so every write is one of its saves. The key
            // is derived rather than literal, which is why this does not try to match on it.
            Writes++; Last = System.Text.Encoding.UTF8.GetString(value);
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray());
    }
    private sealed class Tokens(string value) : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(value);
    }
    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }
    private sealed class Feed : IRealtimeFeed
    {
        public Channel<RealtimeEvent> Events { get; } = Channel.CreateUnbounded<RealtimeEvent>();
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            await foreach (var change in Events.Reader.ReadAllAsync(cancellationToken)) await receive(change, cancellationToken);
        }
    }
    private sealed class Backend : IChatReader, IMessageSender
    {
        public bool FailFirst { get; init; }
        public int Snapshots;
        // When set, chat list loads wait on it (an initial conversation load that is still running).
        public TaskCompletionSource<Page<ChatSummary>>? Hold { get; set; }
        private static ChatSummary Chat(string id) => new(id, "a", id, "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            if (Hold is { } hold) return hold.Task;
            if (Interlocked.Increment(ref Snapshots) == 1 && FailFirst) throw new HttpRequestException("Fixture offline");
            return Task.FromResult(new Page<ChatSummary>([Chat("c")], false, null, null));
        }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat(chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Sync must never submit a message");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("No pending messages in this fixture");
    }
    // Messenger is connected and Google Messages is not.
    private sealed class ScopedBackend : IChatReader, IMessageSender, IProviderConnectionState
    {
        public bool AnyConnected => true;
        public bool IsConnected(string chatId) => !chatId.StartsWith("google-direct:", StringComparison.Ordinal);
        public bool IsScopeConnected(string scope) => scope != "google-direct:";
        public bool SignInOnly { get; set; }
        public bool NeedsSignInOnly(string scope) => SignInOnly && scope == "google-direct:";
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(LinkedBackend.Chat(chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Sync must never submit a message");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("No pending messages in this fixture");
    }
    // Every service is connected, but a linked conversation's own id belongs to none of them, as in the app's router.
    private sealed class LinkedBackend : IChatReader, IMessageSender, IProviderConnectionState
    {
        public int Snapshots;
        // When set, the linked conversation's history reads wait on it: it stays busy loading. Other reads, such as the
        // list filling a preview, answer at once.
        public TaskCompletionSource<Page<ChatMessage>>? HoldHistory { get; set; }
        public static ChatSummary Chat(string id) => new(id, "a", id, "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public bool AnyConnected => true;
        public bool IsConnected(string chatId) => !chatId.StartsWith("merged:", StringComparison.Ordinal);
        public bool IsScopeConnected(string scope) => true;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Snapshots);
            return Task.FromResult(new Page<ChatSummary>([Chat("c")], false, null, null));
        }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat(chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            HoldHistory is { } hold && chatId.StartsWith("merged:", StringComparison.Ordinal) ? hold.Task : Task.FromResult(new Page<ChatMessage>([], false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Sync must never submit a message");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("No pending messages in this fixture");
    }
}
