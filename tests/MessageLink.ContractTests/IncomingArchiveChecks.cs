using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class IncomingArchiveChecks
{
    private static readonly DateTimeOffset Now = new(2026, 9, 21, 20, 0, 0, TimeSpan.Zero);
    public static async Task RunAsync()
    {
        var passed = 0;
        async Task Test(string name, Func<Task> test) { await test(); passed++; Console.WriteLine("PASS Incoming archive: " + name); }
        foreach (var id in new[] { "google-direct:c", "messenger:c", "gvoice:a:c" })
            await Test("incoming message returns " + id.Split(':')[0] + " to the inbox without reading it", async () =>
            {
                var f = new Fixture(id);
                using var list = new ChatListViewModel(f.Backend, follower: new NamedRows());
                await list.RefreshCommand.ExecuteAsync(null);
                Check(list.Chats.Count == 0);
                await f.ConnectAsync();
                Check(await f.Observer.ObserveAsync(f.Event, default));
                await list.ApplyEventsAsync([new(RealtimeKind.ChatChanged, id)], false, default);
                Check(list.Chats.Single().Chat is { IsArchived: false, UnreadCount: 1 });
                list.Scope = InboxScope.Archived;
                Check(list.Chats.Count == 0 && f.Backend.Mutations == 1 && f.Backend.Reads == 0 && f.Backend.Sends == 0);
            });
        foreach (var alter in new Func<ChatMessage, ChatMessage>[]
        {
            m => m with { IsOutgoing = true }, m => m with { IsDeleted = true }, m => m with { IsHidden = true },
            m => m with { Type = "system" }, m => m with { EditedAt = Now },
            m => m with { Timestamp = Now.AddMinutes(-5) }, m => m with { Timestamp = Now.AddMinutes(5) },
            m => m with { ChatId = "other" }, m => m with { Id = "other" }
        })
            await Test("non-arrivals leave archive state alone", async () =>
            {
                var f = new Fixture(); await f.ConnectAsync(); f.Backend.Message = alter(f.Backend.Message);
                Check(!await f.Observer.ObserveAsync(f.Event, default) && f.Backend.Mutations == 0);
            });
        await Test("only explicit new-message events qualify", async () =>
        {
            var f = new Fixture(); await f.ConnectAsync();
            foreach (var e in new[] { f.Event with { IsNewMessage = false }, f.Event with { IsNewMessage = null },
                f.Event with { Kind = RealtimeKind.ChatChanged }, f.Event with { Kind = RealtimeKind.MessageDeleted }, f.Event with { Ids = [] } })
                Check(!await f.Observer.ObserveAsync(e, default));
            Check(f.Backend.Mutations == 0);
        });
        await Test("a lost link to the server does not stop later arrivals counting", async () =>
        {
            var f = new Fixture(); await f.ConnectAsync();
            Check(!await f.Observer.ObserveAsync(new(RealtimeKind.Disconnected, ClientLink: true), default));
            Check(await f.Observer.ObserveAsync(f.Event, default) && f.Backend.Mutations == 1);
        });
        await Test("spam, merged chats and unavailable archive capability never mutate", async () =>
        {
            foreach (var mode in new[] { "spam", "merged", "unsupported" })
            {
                var f = new Fixture(); await f.ConnectAsync();
                if (mode == "spam") f.Backend.Chat = f.Backend.Chat with { IsSpam = true };
                if (mode == "merged") f.Backend.Chat = f.Backend.Chat with { MemberChatIds = ["member"] };
                if (mode == "unsupported") f.Backend.CanArchive = false;
                Check(!await f.Observer.ObserveAsync(f.Event, default) && f.Backend.Mutations == 0);
            }
        });
        await Test("mute, snooze and a read snapshot do not prevent returning to inbox", async () =>
        {
            var f = new Fixture(); await f.ConnectAsync();
            f.Backend.Chat = f.Backend.Chat with { IsMuted = true, SnoozedUntil = Now.AddHours(1), UnreadCount = 0 };
            Check(await f.Observer.ObserveAsync(f.Event, default));
            Check(f.Backend.Chat is { IsMuted: true, IsArchived: false, UnreadCount: 0 } && f.Backend.Chat.SnoozedUntil == Now.AddHours(1));
        });
        await Test("duplicate and reaction events cannot undo a later deliberate archive", async () =>
        {
            var f = new Fixture(); await f.ConnectAsync();
            f.Backend.Chat = f.Backend.Chat with { IsArchived = false };
            Check(!await f.Observer.ObserveAsync(f.Event, default));
            f.Backend.Chat = f.Backend.Chat with { IsArchived = true };
            f.Backend.Message = f.Backend.Message with { Reactions = [new("like", "participant")] };
            Check(!await f.Observer.ObserveAsync(f.Event, default) && f.Backend.Mutations == 0);
            f.Backend.Message = f.Backend.Message with { Id = "next", Timestamp = Now.AddSeconds(1) };
            Check(await f.Observer.ObserveAsync(f.Event with { Ids = ["next"] }, default));
        });
        foreach (var unknown in new[] { false, true })
            await Test("failed or uncertain attempt is claimed before submission and never replayed after restart", async () =>
            {
                var f = new Fixture(); await f.ConnectAsync();
                f.Backend.BeforeMutation = () => { Check(f.Store.Values.Count == 1); throw new SendException(unknown, "Synthetic failure"); };
                try { await f.Observer.ObserveAsync(f.Event, default); throw new Exception("Expected rejection"); } catch (SendException) { }
                Check(!await f.Observer.ObserveAsync(f.Event, default));
                f.Observer = f.CreateObserver(); await f.ConnectAsync();
                Check(!await f.Observer.ObserveAsync(f.Event, default) && f.Backend.Mutations == 1 && f.Backend.Chat.IsArchived);
            });
        await Test("distinct incoming messages sharing a timestamp are separate arrivals", async () =>
        {
            var f = new Fixture(); await f.ConnectAsync();
            Check(await f.Observer.ObserveAsync(f.Event, default));
            f.Backend.Chat = f.Backend.Chat with { IsArchived = true };
            f.Backend.Message = f.Backend.Message with { Id = "same-time" };
            Check(await f.Observer.ObserveAsync(f.Event with { Ids = ["same-time"] }, default));
            f.Observer = f.CreateObserver(); await f.ConnectAsync();
            f.Backend.Chat = f.Backend.Chat with { IsArchived = true };
            Check(!await f.Observer.ObserveAsync(f.Event with { Ids = ["same-time"] }, default) && f.Backend.Mutations == 2);
        });
        await Test("unwritable claim prevents mutation", async () =>
        {
            var f = new Fixture(); await f.ConnectAsync(); f.Store.FailWrites = true;
            try { await f.Observer.ObserveAsync(f.Event, default); throw new Exception("Expected storage failure"); } catch (IOException) { }
            Check(f.Backend.Mutations == 0);
        });
        await Test("corrupt claim is not treated as a new operation", async () =>
        {
            var f = new Fixture(); await f.ConnectAsync(); f.Store.CorruptReads = true;
            try { await f.Observer.ObserveAsync(f.Event, default); throw new Exception("Expected corrupt claim"); } catch (System.Text.Json.JsonException) { }
            Check(f.Backend.Mutations == 0);
        });
        await Test("connection and account scopes isolate disconnects and backfill", async () =>
        {
            var f = new Fixture("gvoice:a:c");
            Check(!await f.Observer.ObserveAsync(f.Event, default));
            await f.ConnectAsync("gvoice:");
            await f.Observer.ObserveAsync(new(RealtimeKind.Disconnected, Scope: "gvoice:b:"), default);
            Check(await f.Observer.ObserveAsync(f.Event, default));
            f.Backend.Chat = f.Backend.Chat with { IsArchived = true };
            f.Backend.Message = f.Backend.Message with { Id = "next", Timestamp = Now.AddSeconds(1) };
            await f.Observer.ObserveAsync(new(RealtimeKind.Disconnected, Scope: "gvoice:a:"), default);
            Check(!await f.Observer.ObserveAsync(f.Event with { Ids = ["next"] }, default));
            await f.Observer.ObserveAsync(new(RealtimeKind.Connected, ReceivedAt: Now.AddSeconds(2), Scope: "gvoice:a:"), default);
            Check(!await f.Observer.ObserveAsync(f.Event with { Ids = ["next"] }, default) && f.Backend.Mutations == 1);
        });
        await Test("an unavailable message does not hide a valid arrival in the same batch", async () =>
        {
            var f = new Fixture(); await f.ConnectAsync();
            Check(await f.Observer.ObserveAsync(f.Event with { Ids = ["missing", "m", "m"] }, default) && f.Backend.Mutations == 1);
        });
        foreach (var mode in new[] { "notify", "disabled", "focused", "muted", "failure" })
            await Test("realtime integration refreshes inbox before notifications: " + mode, async () =>
            {
                var f = new Fixture();
                var preferences = new NotificationPreferences { Enabled = mode != "disabled", WindowFocused = mode == "focused", RequireUnreadSnapshot = false };
                if (mode == "muted") f.Backend.Chat = f.Backend.Chat with { IsMuted = true };
                if (mode == "failure") f.Backend.BeforeMutation = () => throw new SendException(true, "Synthetic failure");
                var presenter = new Presenter();
                var notifications = new NotificationObserver(f.Backend, f.Backend, f.Backend, new Credentials(), new NotificationStore(), presenter, preferences);
                var inner = new Feed();
                var feed = new NotificationRealtimeFeed(inner, notifications, f.Observer);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var running = feed.RunAsync((change, _) =>
                {
                    if (change.Kind == RealtimeKind.ChatChanged) { Check(!f.Backend.Chat.IsArchived); refreshed.TrySetResult(); }
                    return Task.CompletedTask;
                }, stop.Token);
                await inner.Started.Task.WaitAsync(stop.Token);
                // Lifecycle has reached both observers before this future-dated (within clock allowance) arrival.
                f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
                f.Clock.Now = DateTimeOffset.UtcNow;
                await inner.Receive!(f.Event, stop.Token);
                // A second event is a deterministic barrier after the first has been fully observed.
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                f.Backend.OnBarrier = () => done.TrySetResult();
                await inner.Receive!(f.Event with { Ids = ["barrier"] }, stop.Token);
                await done.Task.WaitAsync(stop.Token);
                Check(f.Backend.Mutations == 1 && f.Backend.Reads == 0 && f.Backend.Sends == 0);
                Check(refreshed.Task.IsCompleted == (mode != "failure"));
                Check(presenter.Shown == (mode == "notify" ? 1 : 0));
                stop.Cancel();
                try { await running; } catch (OperationCanceledException) { }
            });
        Console.WriteLine($"{passed} incoming archive checks passed.");
    }
    private static void Check(bool condition) { if (!condition) throw new Exception("Incoming archive assertion failed"); }
    private sealed class Fixture
    {
        public Backend Backend { get; }
        public Store Store { get; } = new();
        public Clock Clock { get; } = new();
        public IncomingMessageUnarchiver Observer;
        public Fixture(string id = "messenger:c") { Backend = new(id); Observer = CreateObserver(); }
        public IncomingMessageUnarchiver CreateObserver() => new(Backend, Backend, new PrivateState(Store, new Credentials()), Clock);
        public RealtimeEvent Event => new(RealtimeKind.MessageChanged, Backend.Chat.Id, ["m"], true);
        public Task<bool> ConnectAsync(string? scope = null) => Observer.ObserveAsync(new(RealtimeKind.Connected, ReceivedAt: Now.AddMinutes(-1), Scope: scope ?? Backend.Chat.Id.Split(':')[0] + ":"), default);
    }
    private sealed class Clock : TimeProvider { public DateTimeOffset Now = IncomingArchiveChecks.Now; public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class Credentials : IAccessTokenStore { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile"); }
    private sealed class Store : IPrivateStateStore
    {
        public readonly Dictionary<string, byte[]> Values = [];
        public bool FailWrites, CorruptReads;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(CorruptReads ? "invalid"u8.ToArray() : Values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { if (FailWrites) throw new IOException(); Values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([.. Values.Keys.Where(k => k.StartsWith(prefix))]);
    }
    private sealed class Backend(string id) : IChatSettingsBackend, IMessageSender, IChatReader, IReadStateWriter
    {
        public ChatSummary Chat = new(id, "account", "Synthetic", "Network", "single", Now, 1, false, false, true, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public ChatMessage Message = new("m", id, "sender", "Synthetic", Now, "1", "Synthetic", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        public bool CanArchive = true;
        public int Mutations, Reads, Sends;
        public Action? BeforeMutation, OnBarrier;
        public Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new ChatSettings(Chat, CanArchive));
        public Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
        { Check(setting == ChatSetting.Archived && !value && chatId == Chat.Id); Mutations++; BeforeMutation?.Invoke(); Chat = Chat with { IsArchived = false }; return Task.FromResult(Chat); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            if (messageId == "barrier") OnBarrier?.Invoke();
            return messageId is "missing" or "barrier" ? Task.FromException<ChatMessage>(new InvalidOperationException()) : Task.FromResult(Message);
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Reads++; throw new NotSupportedException(); }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([Chat], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([Message], false, null, null));
    }
    private sealed class Presenter : INotificationPresenter
    {
        public int Shown;
        public Task ShowMessageAsync(NotificationContent content) { Shown++; return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }
    private sealed class NotificationStore : INotificationStore
    {
        private NotificationRecord? record;
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        { var result = mutation(record); record = result.Record; return Task.FromResult(result.Result); }
    }
    private sealed class Feed : IRealtimeFeed
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<RealtimeEvent, CancellationToken, Task>? Receive;
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            Receive = receive;
            await receive(new(RealtimeKind.Connected), cancellationToken);
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
