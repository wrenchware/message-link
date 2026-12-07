using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class ChatPreviewChecks
{
    public static async Task RunAsync()
    {
        await CheckDeletedEchoAsync();
        await CheckKnownPreviewKeptAsync();
        await CheckQuietRefreshAsync();
        await CheckBatchFillAsync();
        await CheckUnchangedCatchUpFillsMissingPreviewAndRefillsCapAsync();
        var reader = new Reader(); using var model = new ChatListViewModel(new InboxState(reader, follower: new NamedRows()));
        var order=new System.Collections.ObjectModel.ObservableCollection<string>(["a","b","c","d"]);
        var moves=0; order.CollectionChanged+=(_,e)=> { Check(e.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Move); moves++; };
        Check(MessageLink.Presentation.Services.CollectionReordering.TrySingleMove(order,["b","c","d","a"]) && moves==1);
        Check(MessageLink.Presentation.Services.CollectionReordering.TrySingleMove(order,["a","b","c","d"]) && moves==2);
        Check(MessageLink.Presentation.Services.CollectionReordering.TrySingleMove(order,["a","b","c","d"]) && moves==2);
        var now = DateTimeOffset.Now;
        Check(ChatItemViewModel.RelativeTime(now.AddSeconds(-20), now) == "Just now");
        Check(ChatItemViewModel.RelativeTime(now.AddMinutes(-1), now) == "1 min ago");
        Check(ChatItemViewModel.RelativeTime(now.AddHours(-2), now) == "2 hr ago");
        var unchanged = new ChatItemViewModel(reader.Chat);
        var notifications = new List<string?>();
        unchanged.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
        unchanged.Update(reader.Chat with { Participants = [] });
        Check(notifications.Count == 0);
        unchanged.Update(reader.Chat with { UnreadCount = 0 });
        Check(notifications.Contains(nameof(ChatItemViewModel.HasUnread)) && !notifications.Contains(string.Empty));
        await model.RefreshCommand.ExecuteAsync(null);
        Check(model.Chats.Single().Line.Words == "visible message" && reader.HistoryReads == 1);
        Check(!model.IsListLoading && model.StatusIsAdvisory);
        await model.RefreshCommand.ExecuteAsync(null);
        Check(model.Chats.Single().Line.Words == "visible message" && reader.HistoryReads == 1);
        var time = reader.Chat.LastActivity;
        var pendingRead = model.Inbox.ApplyPendingRead("c", time);
        Check(pendingRead != 0 && !model.Chats.Single().HasUnread);
        model.Inbox.CancelPendingRead("c", time, pendingRead);
        Check(model.Chats.Single().HasUnread);
        pendingRead = model.Inbox.ApplyPendingRead("c", time);
        model.Inbox.ApplyAcknowledgedRead("c", time, pendingRead);
        Check(!model.Chats.Single().HasUnread);
        reader.Chat = reader.Chat with { LastActivity = time!.Value.AddSeconds(1), UnreadCount = 1 };
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "c", ["c"])], false, default);
        model.Inbox.ApplyAcknowledgedRead("c", time);
        Check(model.Chats.Single().HasUnread);
        reader.Chat = reader.Chat with { LastActivity = time.Value.AddSeconds(2), UnreadCount = 1,
            Preview = Reader.Message("mine", false) with { IsOutgoing = true, Timestamp = time.Value.AddSeconds(2) } };
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "c", ["c"])], false, default);
        Check(!model.Chats.Single().HasUnread && model.Inbox.UnreadChatCount == 0 && model.Chats.Single().Line.Words == "You: visible message");
        reader.Chat = reader.Chat with { LastActivity = time.Value.AddSeconds(3), UnreadCount = 1,
            Preview = Reader.Message("incoming", false) with { Timestamp = time.Value.AddSeconds(3) } };
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "c", ["c"])], false, default);
        Check(model.Chats.Single().HasUnread && model.Inbox.UnreadChatCount == 1);
        var draft = model.BeginNewChat();
        Check(draft.IsDraft && draft.AvatarChatId is null && model.Chats.First() == draft);
        await model.RefreshCommand.ExecuteAsync(null);
        Check(model.Chats.First() == draft && model.Chats.Count == 2);
        model.EndNewChat(); Check(model.Chats.Count == 1 && model.Chats.All(c => c.IsRealChat));
        reader.Chat = reader.Chat with { Id = "google-direct:c" };
        await model.RefreshCommand.ExecuteAsync(null);
        var row = model.Chats.Single();
        var arrivals = 0;
        model.NewMessagesReceived += (_, _) => arrivals++;
        // Which rows a change reaches is the follower's to say (the server's rows, ProtocolListFollowChecks); the list keeps its row object and
        // announces only a genuinely new message.
        reader.Chat = reader.Chat with { UnreadCount = 0 };
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.MessageChanged, "google-direct:c", ["google-direct:m"], false)], false, default);
        Check(ReferenceEquals(row, model.Chats.Single()) && arrivals == 0 && !model.Chats.Single().HasUnread);
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.MessageChanged, "google-direct:c", ["google-direct:new"], true)], false, default);
        Check(arrivals == 1);

        var pendingReader = new Reader { HistoryPending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var pendingModel = new ChatListViewModel(new InboxState(pendingReader)) { ProgressDelay = TimeSpan.Zero };
        await pendingModel.RefreshCommand.ExecuteAsync(null);
        var pendingRow = pendingModel.Chats.Single();
        Check(!pendingModel.IsListLoading && pendingRow.IsLoading && pendingModel.StatusIsAdvisory);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingRow.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ChatItemViewModel.IsLoading) && !pendingRow.IsLoading) finished.TrySetResult(); };
        pendingReader.HistoryPending.SetResult(new Page<ChatMessage>([Reader.Message("visible", false)], false, null, null));
        await Within(finished.Task);
        Check(!pendingRow.IsLoading && pendingRow.Line.Words == "visible message");

        // A row whose work finishes quickly never swirls: a changed row is read from what the follower holds, and announcing that makes a
        // conversation look permanently busy.
        var briefReader = new Reader();
        using var briefModel = new ChatListViewModel(new InboxState(briefReader, follower: new NamedRows())) { ProgressDelay = TimeSpan.FromSeconds(5) };
        await briefModel.RefreshCommand.ExecuteAsync(null);
        var swirled = false;
        briefModel.Chats.Single().PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ChatItemViewModel.IsLoading)) swirled = true; };
        await briefModel.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "c")], false, default);
        Check(!swirled && !briefModel.Chats.Single().IsLoading);

        // And the work itself happens once. This conversation's provider sends no snippet — its preview is
        // a hidden message — so the list fills one from history. Anything that changes about the conversation
        // afterwards without a newer message in it must not fetch that history again: a receipt arriving against a
        // photo somebody sent is not new text for the row to show.
        var settledReader = new Reader();
        using var settledModel = new ChatListViewModel(new InboxState(settledReader, follower: new NamedRows())) { ProgressDelay = TimeSpan.Zero };
        await settledModel.RefreshCommand.ExecuteAsync(null);
        Check(settledReader.HistoryReads == 1 && settledModel.Chats.Single().Line.Words == "visible message");
        for (var repeat = 0; repeat < 3; repeat++)
            await settledModel.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "c")], false, default);
        // One page read, and the row still says what that page said even though the summary that replaced it did not.
        Check(settledReader.HistoryReads == 1 && settledModel.Chats.Single().Line.Words == "visible message");
        // A message that genuinely arrives moves the conversation's activity, and that is what asks again.
        settledReader.Chat = settledReader.Chat with { LastActivity = settledReader.Chat.LastActivity!.Value.AddMinutes(1) };
        await settledModel.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "c")], false, default);
        Check(settledReader.HistoryReads == 2);

        // A batch of realtime events rebuilds the list on the interface thread once, not once per conversation in it.
        // What the conversations say must still be right the moment the batch is applied.
        var batchReader = new BatchReader();
        using var batchModel = new ChatListViewModel(new InboxState(batchReader, follower: new NamedRows()));
        await batchModel.RefreshCommand.ExecuteAsync(null);
        Check(batchModel.Chats.Count == 6);
        // No changes -> 0 rebuilds.
        MessageLink.Presentation.Services.UiActivity.Take();
        await batchModel.Inbox.ApplyEventsAsync([], false, default);
        Check(MessageLink.Presentation.Services.UiActivity.Take().Rebuilds == 0);
        // Wait past the 300 ms RedrawFlush window so a synchronous BatchRebuild inside the loop would have double-rebuilt.
        await Task.Delay(350);
        foreach (var id in BatchReader.Ids) batchReader.Titles[id] = $"Renamed {id}";
        MessageLink.Presentation.Services.UiActivity.Take();
        await batchModel.Inbox.ApplyEventsAsync([.. BatchReader.Ids.Select(id => new RealtimeEvent(RealtimeKind.ChatChanged, id))], false, default);
        var applied = MessageLink.Presentation.Services.UiActivity.Take();
        Check(applied.Rebuilds == 1 && batchReader.ChatReads == BatchReader.Ids.Length);
        Check(batchModel.Chats.All(c => c.Title == $"Renamed {c.Chat.Id}"));
        // Google Messages pushes nothing when a conversation is read on the phone — a whole session's log carries
        // messages and typing and not one conversation-level event — so the app asks instead, about the rows
        // claiming to be unread and nothing else.
        var unreadReader = new Reader();
        unreadReader.Chat = unreadReader.Chat with { Id = "google-direct:m", UnreadCount = 1,
            LastActivity = time.Value, Preview = Reader.Message("incoming", false) with { Timestamp = time.Value } };
        var unreadRows = new NamedRows();
        using var unreadModel = new ChatListViewModel(new InboxState(unreadReader, follower: unreadRows));
        await unreadModel.RefreshCommand.ExecuteAsync(null);
        Check(unreadModel.Chats.Single().HasUnread);
        // Read on the phone. Nothing arrives; the answer only exists if somebody asks for it, and the asking is the server's newest page of the
        // list, which reads the phone's list again behind it (what it finds comes back as the server's rows).
        unreadReader.Chat = unreadReader.Chat with { UnreadCount = 0 };
        // And it does it quietly. Nobody asked for this read, so the list must not raise its loading bar over a
        // conversation list that was sitting still — which reads as something being wrong rather than as a check
        // that usually finds nothing.
        var announced = false;
        unreadModel.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(unreadModel.IsListLoading) && unreadModel.IsListLoading) announced = true; };
        await unreadModel.Inbox.ReconcileUnreadAsync();
        Check(unreadRows.Newest == 1 && !announced);
        unreadRows.Announce("google-direct:m");
        Check(await unreadModel.Inbox.TakeRowsAsync(default) && !unreadModel.Chats.Single().HasUnread);
        // A refresh somebody asked for still says so.
        await unreadModel.RefreshChosenAsync();
        Check(announced);
        // Nothing is unread now, so there is nothing to ask about and coming back to the window costs nothing.
        await unreadModel.Inbox.ReconcileUnreadAsync();
        Check(unreadRows.Newest == 1);
        // A conversation this person marked unread here is their own mark, and no answer from the provider is them
        // changing their mind about it — so it is never asked about and never cleared.
        unreadReader.Chat = unreadReader.Chat with { IsMarkedUnread = true };
        await unreadModel.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "google-direct:m")], false, default);
        Check(unreadModel.Chats.Single().HasUnread);
        await unreadModel.Inbox.ReconcileUnreadAsync();
        Check(unreadRows.Newest == 1 && unreadModel.Chats.Single().HasUnread);
        Console.WriteLine("PASS Unread rows are reconciled on demand because Google never says a conversation was read elsewhere");
        Console.WriteLine("PASS Hidden chat previews use visible history, survive refresh and preserve newer unread activity after a read acknowledgement");
        Console.WriteLine("PASS Conversation rows report pending preview and metadata work without extending the list-wide indicator");
        Console.WriteLine("PASS A batch of conversation changes rebuilds the list once and still shows every changed conversation");
        Console.WriteLine("PASS Work that finishes quickly never swirls, and a filled preview is not fetched again without a newer message");

        // Frames are asked for from the first keystroke until a quiet period has passed, and not while nobody is
        // typing. The window does not produce a frame for every composer change on its own, so without them characters
        // appear at whatever rate frames happen to come rather than the rate they were typed.
        var frames = new MessageLink.Presentation.Services.TypingFrames(holdMs: 400);
        Check(!frames.Running && !frames.Settled(0) && !frames.Stop());
        Check(frames.Note(1000) && frames.Running);
        // A second keystroke must not ask twice, and a frame inside the quiet period must not withdraw the request.
        Check(!frames.Note(1100) && !frames.Settled(1200) && frames.Running);
        // Typing on keeps it standing however long the burst lasts.
        Check(!frames.Note(1399) && !frames.Settled(1700) && frames.Running);
        // A frame a full quiet period after the last keystroke withdraws it, once.
        Check(frames.Settled(1799) && !frames.Running && !frames.Settled(2500));
        // The next keystroke starts it again.
        Check(frames.Note(3000) && frames.Running);
        // Leaving the composer withdraws a standing request, and withdrawing twice is not an error.
        Check(frames.Stop() && !frames.Running && !frames.Stop());
        Console.WriteLine("PASS Frames are requested while someone is typing and released once they stop");
    }
    // Several conversations, each already carrying a visible preview so no preview fill runs alongside the batch.
    // Google Messages confirms a delete, then echoes the conversation back as a "changed" event whose read still
    // returns it, and only then reports it removed. The reader here keeps returning it throughout, as the phone does.
    private static async Task CheckDeletedEchoAsync()
    {
        var reader = new Reader(); using var model = new ChatListViewModel(new InboxState(reader, follower: new NamedRows()));
        await model.RefreshCommand.ExecuteAsync(null);
        Check(model.Chats.Single().Chat.Id == "c");
        model.Inbox.RemoveChat("c");
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "c", ["c"])], false, default);
        Check(model.Chats.Count == 0);
        await model.RefreshCommand.ExecuteAsync(null);
        Check(model.Chats.Count == 0);
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatDeleted, "c", ["c"])], false, default);
        Check(model.Chats.Count == 0);
        // Once the provider has reported the removal, what it says next is its real answer again.
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "c", ["c"])], false, default);
        Check(model.Chats.Single().Chat.Id == "c");
        Console.WriteLine("PASS A deleted conversation stays gone through the provider's stale echo until it reports the removal");
    }

    // The provider sends no usable snippet (the reader's preview is hidden); the row's line comes from a history read.
    // A fresh list with the same activity must keep that line rather than blank it and fill it again.
    private static async Task CheckKnownPreviewKeptAsync()
    {
        var reader = new Reader(); using var model = new ChatListViewModel(new InboxState(reader, follower: new NamedRows()));
        await model.RefreshCommand.ExecuteAsync(null);
        Check(model.Chats.Single().Line.Words == "visible message" && reader.HistoryReads == 1);
        var row = model.Chats.Single();
        var blanked = false;
        row.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(ChatItemViewModel.Line) or "" or null && row.Line.Words.Length == 0) blanked = true; };
        await model.RefreshCommand.ExecuteAsync(null);
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "c", ["c"])], false, default);
        Check(!blanked && row.Line.Words == "visible message" && reader.HistoryReads == 1);
        // New activity is a new answer: the line is read again for it.
        reader.Chat = reader.Chat with { LastActivity = reader.Chat.LastActivity!.Value.AddSeconds(5) };
        await model.Inbox.ApplyEventsAsync([new(RealtimeKind.ChatChanged, "c", ["c"])], false, default);
        await Until(() => reader.HistoryReads == 2, "the line read again");
        Check(reader.HistoryReads == 2);
        Console.WriteLine("PASS A filled preview line survives a fresh list with unchanged activity and is re-read after new activity");
    }

    // The app's own refreshes (launch, a service connecting) say nothing over a list already on screen. A refresh the
    // user chose, or one with nothing to show yet, still shows the bar.
    private static async Task CheckQuietRefreshAsync()
    {
        var reader = new Reader(); using var model = new ChatListViewModel(new InboxState(reader));
        var announced = false;
        model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ChatListViewModel.IsListLoading) && model.IsListLoading) announced = true; };
        await model.RefreshCommand.ExecuteAsync(null);
        Check(announced && model.Chats.Count == 1);
        announced = false;
        await model.RefreshCommand.ExecuteAsync(null);
        Check(!announced);
        await model.RefreshChosenAsync();
        Check(announced && !model.IsListLoading);
        Console.WriteLine("PASS Automatic list refreshes stay quiet over a shown list; a chosen or empty-list refresh shows the bar");
    }

    // An empty list is filled with one reset rather than an insert per row; a list that already has rows keeps its
    // row objects and changes row by row.
    private static async Task CheckBatchFillAsync()
    {
        var reader = new BatchReader(); using var model = new ChatListViewModel(new InboxState(reader));
        var changes = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        model.Chats.CollectionChanged += (_, e) => changes.Add(e.Action);
        await model.RefreshCommand.ExecuteAsync(null);
        Check(changes.SequenceEqual([System.Collections.Specialized.NotifyCollectionChangedAction.Reset]) &&
            model.Chats.Select(row => row.Chat.Id).Order().SequenceEqual(BatchReader.Ids.Order()));
        var rows = model.Chats.ToArray();
        changes.Clear();
        await model.RefreshCommand.ExecuteAsync(null);
        Check(!changes.Contains(System.Collections.Specialized.NotifyCollectionChangedAction.Reset) && model.Chats.SequenceEqual(rows));
        Console.WriteLine("PASS An empty chat list fills with one change, and a shown list keeps its rows");
    }

    // An unchanged catch-up (follower returns no row changes) still fills missing previews (and retries a failed fill
    // on Refresh), and refills a 2,000-row inbox after a deletion when the follower holds more than 2,000 rows.
    private static async Task CheckUnchangedCatchUpFillsMissingPreviewAndRefillsCapAsync()
    {
        var reader = new Reader { HistoryPending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        reader.HistoryPending.SetException(new InvalidOperationException("transient read failure"));
        var quiet = new QuietCatchUpFollower(1);
        using var model = new ChatListViewModel(new InboxState(reader, follower: quiet));
        // First load populates from follower, catch-up sees no changes, initial fill fails.
        await model.RefreshCommand.ExecuteAsync(null);
        await Until(() => reader.HistoryReads == 1, "initial fill attempted");
        Check(model.Chats.Single().Line.Words == "");
        // Next Refresh: follower again reports no changes, yet FillMissingPreviewsAsync retries and succeeds.
        reader.HistoryPending = null;
        await model.RefreshChosenAsync();
        await Until(() => model.Chats.Single().Line.Words == "visible message", "missing preview filled on unchanged refresh");
        Check(reader.HistoryReads == 2);

        // Returning to the window (ReconcileUnreadAsync -> ReadNewestAsync with unchanged rows) also retries a failed fill.
        var reconReader = new Reader { HistoryPending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        reconReader.HistoryPending.SetException(new InvalidOperationException("transient read failure"));
        using var reconModel = new ChatListViewModel(new InboxState(reconReader, follower: new QuietCatchUpFollower(1)));
        await reconModel.RefreshCommand.ExecuteAsync(null);
        await Until(() => reconReader.HistoryReads == 1, "initial fill attempted before reconcile");
        Check(reconModel.Chats.Single().Line.Words == "");
        reconReader.HistoryPending = null;
        await reconModel.Inbox.ReconcileUnreadAsync();
        await Until(() => reconModel.Chats.Single().Line.Words == "visible message", "missing preview retried on reconcile");
        Check(reconReader.HistoryReads == 2);

        // Over 2,000 rows held by the follower: live removals must not evict a jump-list-revealed older conversation,
        // while an unchanged Refresh refills the capped inbox back to 2,000.
        var capReader = new LargeFollowerReader(2005);
        var capFollower = new QuietCatchUpFollower(2005);
        using var capModel = new ChatListViewModel(new InboxState(capReader, follower: capFollower));
        await capModel.RefreshCommand.ExecuteAsync(null);
        Check(capModel.Inbox.AllLoadedChats.Count == 2000);
        var older = await capReader.GetChatAsync("c2004");
        var (revealed, _) = capModel.RevealChat(older);
        Check(revealed is not null && capModel.Inbox.AllLoadedChats.Count == 2001);
        // Deleting two other rows via live events drops loaded to 1,999 without dropping the revealed older chat.
        var drop1 = capModel.Inbox.AllLoadedChats[0].Id;
        var drop2 = capModel.Inbox.AllLoadedChats[1].Id;
        capReader.Remove(drop1);
        capReader.Remove(drop2);
        capFollower.HeldCount = 2003;
        capFollower.NextRemoved = [drop1];
        await capModel.Inbox.ApplyEventsAsync([], false, default);
        capFollower.NextRemoved = [drop2];
        await capModel.Inbox.ApplyEventsAsync([], false, default);
        capFollower.NextRemoved = null;
        Check(capModel.Inbox.AllLoadedChats.Count == 1999 && capModel.Inbox.AllLoadedChats.Any(c => c.Id == "c2004"));
        // An unchanged Refresh refills the 2,000-row inbox from the follower.
        await capModel.RefreshChosenAsync();
        Check(capModel.Inbox.AllLoadedChats.Count == 2000 && capModel.Inbox.AllLoadedChats.All(c => c.Id != drop1 && c.Id != drop2));
        Console.WriteLine("PASS Unchanged catch-up and reconcile retry missing previews, live deletions keep revealed chats, and Refresh refills a 2,000-row inbox");
    }

    private sealed class QuietCatchUpFollower(int heldCount) : MessageLink.Presentation.Services.IListFollower
    {
        public int HeldCount = heldCount;
        public string[]? NextRemoved;
        private bool initial = true;
        public Task<MessageLink.Presentation.Services.ListChanges> FollowAsync(IReadOnlyList<RealtimeEvent> events, bool catchUp, CancellationToken cancellationToken)
        {
            if (initial) { initial = false; return Task.FromResult(new MessageLink.Presentation.Services.ListChanges([], [], Whole: true, HeldCount: HeldCount)); }
            return Task.FromResult(new MessageLink.Presentation.Services.ListChanges([], NextRemoved ?? [], Whole: false, HeldCount: HeldCount));
        }
        public Task ReadNewestAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public IDisposable Held() => new Noop();
        public void Forget(Func<string, bool> matches) { }
#pragma warning disable CS0067
        public event EventHandler? Waiting;
#pragma warning restore CS0067
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class LargeFollowerReader : IChatReader
    {
        private readonly List<ChatSummary> rows;
        public LargeFollowerReader(int count)
        {
            var now = DateTimeOffset.UtcNow;
            rows = [.. Enumerable.Range(0, count).Select(i => new ChatSummary($"c{i:D4}", "a", $"Chat {i}", "Network", "single", now.AddMinutes(-i), 0,
                false, false, false, false, null, Reader.Message($"m{i}", false), [], null, null, ChatCapabilities.Unknown, [], 0))];
        }
        public void Remove(string id) => rows.RemoveAll(c => c.Id == id);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([.. rows], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult(rows.First(c => c.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    private sealed class BatchReader : IChatReader
    {
        public static readonly string[] Ids = ["c1", "c2", "c3", "c4", "c5", "c6"];
        public readonly Dictionary<string, string> Titles = Ids.ToDictionary(id => id, id => $"Chat {id}");
        public int ChatReads;
        private ChatSummary Summary(string id) => new(id, "a", Titles[id], "Network", "single", DateTimeOffset.UtcNow, 0,
            false, false, false, false, null, Reader.Message("visible", false), [], null, null, ChatCapabilities.Unknown, [], 0);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new Page<ChatSummary>([.. Ids.Select(Summary)], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        { ChatReads++; return Task.FromResult(Summary(chatId)); }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new Page<ChatMessage>([Reader.Message("visible", false)], false, null, null));
    }
    private static void Check(bool value) { if (!value) throw new Exception("Chat preview assertion failed"); }
    private sealed class Reader : IChatReader
    {
        public static ChatMessage Message(string id, bool hidden) => new(id, "c", "p", "Person", DateTimeOffset.UtcNow, id, hidden ? "hidden" : "visible message", "TEXT", false, false, hidden, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        public ChatSummary Chat = new("c", "a", "Chat", "Network", "single", DateTimeOffset.UtcNow, 2, false, false, false, false, null, Message("hidden", true), [], null, null, ChatCapabilities.Unknown, [], 0);
        public int HistoryReads;
        public int ChatReads;
        public TaskCompletionSource<Page<ChatMessage>>? HistoryPending;
        // Counted apart from ChatReads: a single conversation read is answered from the backend's own map of
        // conversations, and only a list read refreshes it — so which of the two was asked is the whole question.
        public int ListReads;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        { ListReads++; return Task.FromResult(new Page<ChatSummary>([Chat], false, null, null)); }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) { ChatReads++; return Task.FromResult(Chat); }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        { HistoryReads++; return HistoryPending?.Task ?? Task.FromResult(new Page<ChatMessage>([Message("visible", false), Message("hidden", true)], false, null, null)); }
    }
}
