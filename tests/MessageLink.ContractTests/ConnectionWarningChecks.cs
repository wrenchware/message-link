using System.Collections.Concurrent;
using System.Threading.Channels;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class ConnectionWarningChecks
{
    public static async Task RunAsync()
    {
        var feed = new Feed(); var backend = new Backend();
        backend.Connections["google-direct:"] = true;
        backend.Connections["messenger:"] = false;
        var initial = Hold(); backend.Page = initial.Task;
        using var chats = new ChatListViewModel(backend);
        using var history = new ConversationViewModel(backend, new());
        using var outbox = new Outbox(backend);
        using var composer = new ComposerViewModel(backend, outbox);
        using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
        var syncLines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        sync.Allocated += (_, line) => syncLines.Enqueue(line);
        var clock = new Clock(); var notice = new ShellNotice(clock);
        notice.BeginStartup(); sync.Start();
        feed.Emit(new(RealtimeKind.Connected, Scope: "google-direct:"));
        feed.Emit(new(RealtimeKind.Disconnected, Scope: "messenger:"));
        await Until(() => backend.Reads == 1 && sync.ConnectionState == SyncState.Updating);
        notice.Update(sync.Warning);
        Check(sync.Warning?.StartsWith("Messenger is unavailable.") == true,
            "A provider failure is represented independently of an in-progress snapshot");

        // The connection succeeds while the old batch is still awaiting history. No Connected event is consumed.
        clock.Advance(8); backend.Connections["messenger:"] = true;
        notice.EndStartup(); notice.Update(sync.Warning);
        clock.Advance(3); notice.Update(sync.Warning);
        Check(sync.ConnectionState == SyncState.Updating && sync.Warning is null && !notice.IsOpen && !notice.NeedsTick,
            "Recovered Messenger never flashes a stale warning while its Connected event is delayed");
        initial.SetResult(Empty);
        await Until(() => sync.ConnectionState == SyncState.Live);
        Check(sync.Warning is null, "Completing an old sync batch cannot restore a recovered provider warning");

        var stale = Hold(); backend.Page = stale.Task;
        feed.Emit(new(RealtimeKind.Disconnected, Scope: "messenger:"));
        feed.Emit(new(RealtimeKind.ResyncRequired));
        await Until(() => backend.Reads == 2 && sync.ConnectionState == SyncState.Updating);
        Check(sync.Warning is null, "A queued disconnect cannot override the backend's present readiness");
        stale.SetResult(Empty);
        await Until(() => sync.ConnectionState == SyncState.Live);

        backend.Connections["messenger:"] = false;
        feed.Emit(new(RealtimeKind.Disconnected, Scope: "messenger:"));
        await Until(() => sync.ConnectionState == SyncState.PartiallyConnected);
        notice.Update(sync.Warning); clock.Advance(3); notice.Update(sync.Warning);
        Check(notice.IsOpen && notice.Message.StartsWith("Messenger is unavailable."),
            "A lasting Messenger outage still opens the connection warning");
        var recovery = Hold(); backend.Page = recovery.Task;
        backend.Connections["messenger:"] = true;
        feed.Emit(new(RealtimeKind.Connected, Scope: "messenger:"));
        await Until(() => backend.Reads == 3 && sync.ConnectionState == SyncState.Updating);
        notice.Update(sync.Warning);
        Check(!notice.IsOpen && sync.Warning is null,
            "An established outage notice clears when the connection recovers, before history finishes");
        recovery.SetResult(Empty);
        await Until(() => sync.ConnectionState == SyncState.Live);

        backend.Connections["gvoice:first:"] = false;
        backend.Connections["gvoice:second:"] = true;
        feed.Emit(new(RealtimeKind.AuthenticationRequired, Scope: "gvoice:first:"));
        await Until(() => sync.ConnectionState == SyncState.PartiallyConnected);
        Check(sync.Warning?.StartsWith("Google Voice is unavailable.") == true,
            "Another connected Voice account cannot hide the failed account's warning");
        var voice = Hold(); backend.Page = voice.Task;
        feed.Emit(new(RealtimeKind.Connected, Scope: "gvoice:first:"));
        await Until(() => backend.Reads == 4 && sync.ConnectionState == SyncState.Updating);
        Check(sync.Warning?.StartsWith("Google Voice is unavailable.") == true,
            "A stale Connected event cannot clear an account that is currently disconnected");
        backend.Connections.TryRemove("gvoice:first:", out _);
        Check(sync.Warning is null, "Removing a configured account clears its obsolete warning");
        voice.SetResult(Empty);
        await Until(() => sync.ConnectionState == SyncState.Live);
        await sync.StopAsync();

        // Snapshot failures stay visible through retries, even though network readiness remains true.
        backend.Page = Task.FromException<Page<ChatSummary>>(new IOException("synthetic"));
        sync.Start(); feed.Emit(new(RealtimeKind.Connected, Scope: "google-direct:"));
        await Until(() => sync.ConnectionState == SyncState.Interrupted);
        // A pass that throws says where it was and what threw, never the exception's message.
        Check(syncLines.Any(line => line.StartsWith("sync failed stage=list type=IOException inner=none hresult=0x", StringComparison.Ordinal) && !line.Contains("synthetic", StringComparison.Ordinal)),
            "A failed synchronization pass logs no stage or exception type");
        notice.Update(sync.Warning); clock.Advance(3); notice.Update(sync.Warning);
        Check(notice.IsOpen && notice.Message.StartsWith("Connection interrupted"),
            "Actual synchronization failures still open a warning while providers are connected");
        var retry = Hold(); backend.Page = retry.Task;
        await Until(() => sync.ConnectionState == SyncState.Updating);
        notice.Update(sync.Warning);
        Check(notice.IsOpen && notice.Message.StartsWith("Connection interrupted"),
            "Retrying a failed snapshot keeps its established warning steady");
        retry.SetResult(Empty);
        await Until(() => sync.ConnectionState == SyncState.Live);
        notice.Update(sync.Warning);
        Check(!notice.IsOpen && sync.Warning is null, "Successful synchronization clears its failure notice");
        await sync.StopAsync();
    }

    private static readonly Page<ChatSummary> Empty = new([], false, null, null);
    private static TaskCompletionSource<Page<ChatSummary>> Hold() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }
    private static void Check(bool passed, string reason)
    {
        if (!passed) throw new Exception(reason);
        Console.WriteLine("PASS " + reason);
    }
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Advance(double seconds) => ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }
    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }
    private sealed class Feed : IRealtimeFeed
    {
        private readonly Channel<RealtimeEvent> events = Channel.CreateUnbounded<RealtimeEvent>();
        public void Emit(RealtimeEvent change) => events.Writer.TryWrite(change);
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken token)
        { await foreach (var change in events.Reader.ReadAllAsync(token)) await receive(change, token); }
    }
    private sealed class Backend : IChatReader, IMessageSender, IProviderConnectionState
    {
        public ConcurrentDictionary<string, bool> Connections { get; } = new();
        public Task<Page<ChatSummary>> Page = Task.FromResult(Empty);
        public int Reads;
        public bool AnyConnected => Connections.Values.Any(value => value);
        public bool IsConfigured(string scope) => Connections.ContainsKey(scope);
        public bool IsScopeConnected(string scope) => Connections.GetValueOrDefault(scope);
        public bool IsConnected(string chatId) => Connections.Any(pair => pair.Value && chatId.StartsWith(pair.Key, StringComparison.Ordinal));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Reads); return Page.WaitAsync(cancellationToken); }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new Exception("No conversation is opened");
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new Exception("No conversation is opened");
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new Exception("No composer is selected");
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Sending is forbidden");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("No pending messages");
    }
}
