using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class PhotoBatchConfirmationChecks
{
    public static async Task RunAsync()
    {
        await AtomicBatchAsync();
        await NativeBatchAsync();
        await UncertainBatchAsync();
        await WrongScopeAsync();
        await EachPhotoAtOnceAsync();
        await EachPhotoFailuresAsync();
        await WordsWithheldAsync();
        SendingMarks();
        GoogleNeverStacks();
        await SinglePhotoCopyWaitsAsync();
        DownloadingUpgrade();
    }


    // Google Messages: one send per photo, each receipt a transaction id that only the copy carries. Every photo, and
    // the words written with them, are drawn at once and stay where they are while each goes and is confirmed.
    private static async Task EachPhotoAtOnceAsync()
    {
        var backend = new Backend { ByPendingId = true, Chat = GoogleChat };
        using var outbox = new Outbox(backend, []);
        using var history = new ConversationViewModel(backend, new());
        history.AttachOutbox(outbox); await history.OpenAsync(backend.Chat);
        var photos = Enumerable.Range(0, 3).Select(i => Photo("draft-each-" + i)).ToArray();
        var receipts = photos.Select(_ => new TaskCompletionSource<SendReceipt?>()).ToArray();
        var asked = new List<int>();
        var sending = outbox.SendEachAsync(backend.Chat.Id, "Photo", photos, (index, _) => { asked.Add(index); return receipts[index].Task; });
        var ready = new TaskCompletionSource<bool>();
        outbox.SendWhenReady(backend.Chat.Id, "Synthetic words", ready.Task);
        var drawn = history.Messages.ToArray();
        Check(drawn.Length == 4 && drawn.Take(3).Select(row => row.Message.Attachments.Single().Id).SequenceEqual(photos.Select(photo => photo.Id)) &&
            drawn[3].Message.Text == "Synthetic words" && asked.SequenceEqual([0]) && backend.Texts.Count == 0);
        Check(drawn.Take(3).All(row => !row.ShowReceipt) && drawn[3].ShowReceipt);
        Console.WriteLine("PASS Photos sent one at a time are all drawn when Send is pressed, the words under them, one sending mark");

        var copies = new List<ChatMessage>();
        for (var index = 0; index < photos.Length; index++)
        {
            receipts[index].SetResult(new(backend.Chat.Id, "pending:txn-" + index));
            await Task.Yield();
            // Each copy arrives carrying its transaction id, with the service's time, later than this PC's moment of
            // sending.
            copies.Add(Message(backend.Chat.Id, "server-" + index, index + 1) with { PendingId = "pending:txn-" + index });
            backend.Rows = [.. copies];
            await history.ApplyEventsAsync(backend, [], true, default);
            await outbox.ReconcileAsync(backend.Chat.Id);
            Check(history.Messages.Count == 4 && history.Messages.Zip(drawn).All(pair => ReferenceEquals(pair.First, pair.Second)) &&
                history.Messages.All(row => row.PhotoGroupMessages.Count == 0 && !row.IsPhotoGroupMember) &&
                history.Messages[index].Message.Id == "server-" + index && history.Messages[3].Message.Text == "Synthetic words" && backend.Texts.Count == 0);
        }
        var outcome = await sending;
        Check(outcome is { Handled: 3, Failed: null } && asked.SequenceEqual([0, 1, 2]));
        ready.SetResult(true);
        for (var wait = 0; wait < 100 && backend.Texts.Count == 0; wait++) await Task.Delay(10);
        Check(backend.Texts.SequenceEqual(["Synthetic words"]));
        backend.Rows = [.. copies, Message(backend.Chat.Id, "server-words", 4) with { Text = "Synthetic words", Attachments = [], PendingId = "pending:txn-text" }];
        await history.ApplyEventsAsync(backend, [], true, default);
        await outbox.ReconcileAsync(backend.Chat.Id);
        Check(!outbox.HasUnsettled && history.Messages.Zip(drawn).All(pair => ReferenceEquals(pair.First, pair.Second)) &&
            history.Messages.Select(row => row.Message.Id).SequenceEqual(["server-0", "server-1", "server-2", "server-words"]));
        Console.WriteLine("PASS Each photo is confirmed in its own row and the words stay last, sent only after every photo was accepted");
    }

    private static async Task EachPhotoFailuresAsync()
    {
        foreach (var (at, failure, handled) in new (int, OutgoingState?, int)[]
            { (1, OutgoingState.Rejected, 2), (1, OutgoingState.Unknown, 2), (0, OutgoingState.Rejected, 1), (0, OutgoingState.Unknown, 1), (1, null, 1) })
        {
            var backend = new Backend { ByPendingId = true, Chat = GoogleChat };
            using var outbox = new Outbox(backend, []);
            var photos = Enumerable.Range(0, 3).Select(i => Photo("draft-fail-" + i)).ToArray();
            var asked = 0;
            var outcome = await outbox.SendEachAsync(backend.Chat.Id, "Photo", photos, (index, _) =>
            {
                asked++;
                if (index < at) return Task.FromResult<SendReceipt?>(new(backend.Chat.Id, "pending:txn-" + index));
                // null: stopped before this photo, which was never handed to the provider.
                return failure is null ? Task.FromResult<SendReceipt?>(null)
                    : Task.FromException<SendReceipt?>(new SendException(failure == OutgoingState.Unknown, "Synthetic photo outcome"));
            });
            var items = outbox.ForChat(backend.Chat.Id);
            Check(outcome.Handled == handled && outcome.Failed == failure && asked == at + 1);
            // Photos accepted before the failure stay sends of their own; the failed photo stays as its send; none
            // after it.
            Check(items.Where(item => item.State == OutgoingState.Pending).Select(item => item.Attachments!.Single().Id).SequenceEqual(photos.Take(at).Select(photo => photo.Id)));
            var failed = items.Where(item => item.State is OutgoingState.Rejected or OutgoingState.Unknown).ToArray();
            Check(failure is null ? failed.Length == 0 : failed.Single().State == failure && failed.Single().Attachments!.Single().Id == photos[at].Id);
            Check(items.Count == at + (failure is null ? 0 : 1) && outbox.TakeRejectedOperation(backend.Chat.Id) is null);
            // A refused photo leaves the draft (Handled counts it) and is offered again from its own row.
            Check(failed.All(item => outbox.CanRetry(item.LocalId) == (item.State == OutgoingState.Rejected)));
        }
        Console.WriteLine("PASS A failed photo stays as its own send (refused, with Retry), the photos before it go on, and those after it are withdrawn unsent");
    }

    private static async Task WordsWithheldAsync()
    {
        var backend = new Backend { ByPendingId = true, Chat = GoogleChat };
        using var outbox = new Outbox(backend, []);
        var ready = new TaskCompletionSource<bool>();
        var id = outbox.SendWhenReady(backend.Chat.Id, "Synthetic words", ready.Task);
        Check(outbox.Find(id) is { State: OutgoingState.Sending });
        ready.SetResult(false);
        for (var wait = 0; wait < 100 && outbox.Find(id) is not null; wait++) await Task.Delay(10);
        Check(outbox.Find(id) is null && backend.Texts.Count == 0 && outbox.TakeRejected(backend.Chat.Id) is null);
        Console.WriteLine("PASS Words held for photos that were not all sent are withdrawn unsent, for the composer to take back");
    }

    private static void SendingMarks()
    {
        var chat = GoogleChat; var loaded = new Dictionary<string, ChatMessage>();
        ChatMessage Local(LocalSendState state) => Message(chat.Id, "local:" + state, 0) with { Delivery = new(null, null, null, null, new Dictionary<string, bool?>()) { Local = new(state) } };
        ChatMessage Wire(string state) => Message(chat.Id, "wire:" + state, 0) with { Delivery = new(state, null, null, null, new Dictionary<string, bool?>()) };
        Check(!new MessageItemViewModel(Local(LocalSendState.Sending), null, chat, loaded, latestOutgoing: false).ShowReceipt);
        Check(!new MessageItemViewModel(Local(LocalSendState.Pending), null, chat, loaded, latestOutgoing: false).ShowReceipt);
        Check(new MessageItemViewModel(Local(LocalSendState.Sending), null, chat, loaded, latestOutgoing: true).ShowReceipt);
        // A scheduled message a server's schedule is sending, which comes as a wire word.
        Check(!new MessageItemViewModel(Wire(ScheduledSendRows.Sending), null, chat, loaded, latestOutgoing: false).ShowReceipt);
        foreach (var attention in new[] { LocalSendState.Unknown, LocalSendState.Rejected, LocalSendState.Unconfirmed, LocalSendState.Held })
            Check(new MessageItemViewModel(Local(attention), null, chat, loaded, latestOutgoing: false).ShowReceipt);
        Check(new MessageItemViewModel(Wire("FAIL_PERMANENT"), null, chat, loaded, latestOutgoing: false).ShowReceipt);
        Console.WriteLine("PASS A send still going is marked only on the newest row; one needing attention keeps its mark");
    }

    private static void GoogleNeverStacks()
    {
        foreach (var (chat, stacks) in new[] { (GoogleChat, false), (new Backend().Chat, true) })
        {
            var messages = Enumerable.Range(0, 3).Select(i => Message(chat.Id, "photo-" + i, 0) with { Timestamp = At.AddSeconds(i) }).ToArray();
            var loaded = messages.ToDictionary(message => message.Id);
            var rows = messages.Select((message, index) => MessageRow.Derive(message, index == 0 ? null : messages[index - 1], chat, loaded)).ToArray();
            PhotoGroups.Apply(rows, chat.Network);
            Check(rows[^1].PhotoGroupMessages.Count == (stacks ? 3 : 0) && rows.Take(2).All(row => row.IsPhotoGroupMember == stacks));
        }
        Console.WriteLine("PASS Google photos stay separate, as Google draws them; Messenger's still stack");
    }

    private static readonly ChatSummary GoogleChat = new("google-direct:synthetic", "google-direct:paired", "Synthetic", "Google Messages", "single", null, 0,
        false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 2);

    private static async Task SinglePhotoCopyWaitsAsync()
    {
        var backend = new Backend { ByPendingId = true };
        using var outbox = new Outbox(backend, []);
        using var history = new ConversationViewModel(backend, new());
        history.AttachOutbox(outbox); await history.OpenAsync(backend.Chat);
        var receipt = new TaskCompletionSource<SendReceipt>();
        var sending = outbox.SendOperationAsync(backend.Chat.Id, "Photo", _ => receipt.Task, waitForConfirmation: false, attachments: [Photo("draft-one")]);
        var local = history.Messages.Single();
        receipt.SetResult(new(backend.Chat.Id, "pending:txn-one")); await sending;
        // The copy arrives before the send is looked up, still sending on the phone.
        var copy = Message(backend.Chat.Id, "server-one", 0) with { PendingId = "pending:txn-one" };
        backend.Rows = [copy with { Delivery = copy.Delivery with { SendState = "PENDING" } }];
        await history.ApplyEventsAsync(backend, [], true, default);
        Check(ReferenceEquals(local, history.Messages.Single()) && local.Message.Id.StartsWith("local:", StringComparison.Ordinal));
        await outbox.ReconcileAsync(backend.Chat.Id);
        backend.Rows = [copy];
        await history.ApplyEventsAsync(backend, [], true, default);
        await outbox.ReconcileAsync(backend.Chat.Id);
        Check(!outbox.HasUnsettled && ReferenceEquals(local, history.Messages.Single()) && local.Message.Id == copy.Id);
        Console.WriteLine("PASS Photo send: a copy known by its transaction id waits behind the pending photo, which then takes its identity in place");
    }

    private static void DownloadingUpgrade()
    {
        var downloading = Photo("server-a") with { Availability = "downloading", Width = null, Height = null };
        var full = Photo("server-b");
        Check(AttachmentIdentity.SameMediaOrUpgrade(downloading, full) && AttachmentIdentity.SameMediaOrUpgrade(downloading, full with { Availability = "preview" }));
        Check(!AttachmentIdentity.SameMediaOrUpgrade(downloading, full with { Availability = "failed" }) && !AttachmentIdentity.SameMediaOrUpgrade(full, downloading));
        Console.WriteLine("PASS Photo arrival: a photo the phone was downloading is the same picture when it arrives, as a preview or in full");
    }

    private static async Task AtomicBatchAsync()
    {
        var backend = new Backend();
        using var outbox = new Outbox(backend, []);
        using var history = new ConversationViewModel(backend, new());
        history.AttachOutbox(outbox); await history.OpenAsync(backend.Chat);
        var ack = new TaskCompletionSource<SendReceipt>();
        var ids = Enumerable.Range(0, 6).Select(i => "photo-" + i).ToArray();
        var localPhotos = Enumerable.Range(0, 6).Select(i => Photo("draft-" + i)).ToArray();
        var sends = 0; var batches = 0;
        outbox.BatchResolved += (_, _) => batches++;
        var sending = outbox.SendOperationAsync(backend.Chat.Id, "6 Photos", _ => { sends++; return ack.Task; },
            waitForConfirmation: false, attachments: localPhotos);
        var local = history.Messages.Single(); var localId = local.Message.Id;
        var footprints = new List<int>();
        local.PropertyChanged += (_, _) => footprints.Add(local.PhotoGroupMessages.Count > 1
            ? local.PhotoGroupMessages.Sum(message => message.Attachments.Count) : local.Message.Attachments.Count);
        ack.SetResult(new(backend.Chat.Id, ids[0], ids)); await sending;

        // A partial server page contains exactly two accepted members and an unrelated
        // outgoing picture from the same sender. Only the receipt's members are covered.
        var unrelated = Message(backend.Chat.Id, "unrelated", -1);
        backend.Rows = [unrelated, Message(backend.Chat.Id, ids[0], 0), Message(backend.Chat.Id, ids[1], 1)];
        await history.ApplyEventsAsync(backend, [], true, default);
        await outbox.ReconcileAsync(backend.Chat.Id);
        Check(outbox.HasUnsettled && batches == 0 && history.Messages.Count == 2);
        Check(ReferenceEquals(local, history.Messages.Single(row => row.Message.Id == localId)) && local.Message.Attachments.Count == 6);
        Check(history.Messages.Any(row => row.Message.Id == unrelated.Id));
        Console.WriteLine("PASS Photo batch: partial exact receipt copies keep one full pending collage and retain unrelated photos");

        // Accepted IDs are authoritative even when their timestamps span fifteen seconds;
        // broadening the ordinary two-second heuristic would combine unrelated sends.
        backend.Rows = [unrelated, .. ids.Select((id, index) => Message(backend.Chat.Id, id, index))];
        var last = backend.Rows[^1]; backend.Rows[^1] = last with { Attachments = [] };
        await outbox.ReconcileAsync(backend.Chat.Id);
        Check(outbox.HasUnsettled && batches == 0 && local.Message.Attachments.Count == 6);
        Console.WriteLine("PASS Photo batch: confirmed message IDs without all photo metadata keep the complete pending stack");
        backend.Rows[^1] = last;
        await outbox.ReconcileAsync(backend.Chat.Id);
        Check(!outbox.HasUnsettled && sends == 1 && batches == 1);
        Check(ReferenceEquals(local, history.Messages.Single(row => row.Message.Id == ids[^1])) && local.ConfirmedLocalId == localId);
        Check(local.PhotoGroupMessages.Select(message => message.Id).SequenceEqual(ids));
        Check(local.PhotoGroupMessages.All(message => message.ChatId == backend.Chat.Id && message.Attachments.All(photo => photo.Id!.StartsWith("server-"))));
        Check(local.ActionMessage.Id == ids[0] && history.Messages.Count(row => !row.IsPhotoGroupMember) == 2);
        Check(footprints.Count > 0 && footprints.All(count => count == 6));
        await outbox.ReconcileAsync(); Check(batches == 1 && sends == 1);
        Console.WriteLine("PASS Photo batch: all six exact IDs settle atomically into the same collage row beyond the ordinary grouping window");
    }

    private static async Task NativeBatchAsync()
    {
        var backend = new Backend();
        using var outbox = new Outbox(backend, []);
        using var history = new ConversationViewModel(backend, new());
        history.AttachOutbox(outbox); await history.OpenAsync(backend.Chat);
        var photos = Enumerable.Range(0, 4).Select(i => Photo("draft-native-" + i)).ToArray();
        backend.Rows = [Message(backend.Chat.Id, "native", 0)];
        await outbox.SendOperationAsync(backend.Chat.Id, "4 Photos", _ => Task.FromResult(new SendReceipt(backend.Chat.Id, "native")),
            waitForConfirmation: false, attachments: photos);
        var row = history.Messages.Single();
        await history.ApplyEventsAsync(backend, [], true, default);
        Check(outbox.HasUnsettled && history.Messages.Count == 1 && row.Message.Attachments.Count == 4);
        backend.Rows = [backend.Rows[0] with { Attachments = photos.Select(photo => photo with { Id = "server-" + photo.Id }).ToArray() }];
        await outbox.ReconcileAsync();
        Check(!outbox.HasUnsettled && ReferenceEquals(row, history.Messages.Single()) && row.Message.Attachments.Count == 4);
        Console.WriteLine("PASS Photo batch: a native multi-attachment row waits for its complete canonical attachment list");
    }

    private static async Task UncertainBatchAsync()
    {
        var backend = new Backend(); using var outbox = new Outbox(backend, []);
        var sends = 0;
        await outbox.SendOperationAsync(backend.Chat.Id, "6 Photos", _ => { sends++; throw new SendException(true, "Synthetic uncertain batch"); },
            waitForConfirmation: false, attachments: Enumerable.Range(0, 6).Select(i => Photo("draft-" + i)).ToArray());
        await outbox.ReconcileAsync();
        Check(sends == 1 && outbox.ForChat(backend.Chat.Id).Single().State == OutgoingState.Unknown && outbox.TakeRejectedOperation(backend.Chat.Id) is null);
        Console.WriteLine("PASS Photo batch: uncertain submission is never retried or returned to a retryable draft");
    }

    private static async Task WrongScopeAsync()
    {
        var backend = new Backend { ResolveWrongScope = true }; using var outbox = new Outbox(backend, []);
        backend.Rows = [Message(backend.Chat.Id, "first", 0), Message(backend.Chat.Id, "second", 1)];
        var batches = 0; outbox.BatchResolved += (_, _) => batches++;
        await outbox.SendOperationAsync(backend.Chat.Id, "2 Photos", _ => Task.FromResult(new SendReceipt(backend.Chat.Id, "first", ["first", "second"])),
            waitForConfirmation: false, attachments: [Photo("one"), Photo("two")]);
        await outbox.ReconcileAsync();
        Check(outbox.HasUnsettled && batches == 0);
        Console.WriteLine("PASS Photo batch: a matching message ID from another source cannot settle a batch");
    }

    private static MessageAttachment Photo(string id) => new(id, "img", "image/png", 100, false, false, false, id,
        id.StartsWith("draft-") ? "draft:" + id : "synthetic:" + id, 400, 700);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow;
    private static ChatMessage Message(string chatId, string id, int index) => new(id, chatId, "self", "You", At.AddSeconds(index * 3), id,
        null, "media", true, false, false, null, null, [Photo("server-" + id)], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));
    private static void Check(bool condition) { if (!condition) throw new InvalidOperationException("Photo batch confirmation assertion failed."); }

    private sealed class Backend : IChatReader, IMessageSender
    {
        public ChatSummary Chat { get; init; } = new("messenger:synthetic", "messenger-account", "Synthetic", "Messenger", "group", null, 0, false, false, false,
            false, null, null, [], null, null, ChatCapabilities.Unknown, [], 3);
        public ChatMessage[] Rows = [];
        public bool ResolveWrongScope;
        // Receipts name a message by a transaction id its copy carries, as Google Messages' do.
        public bool ByPendingId;
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([Chat], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>(Rows, false, null, null));
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            var message = Rows.FirstOrDefault(message => message.ChatId == chatId && (ByPendingId ? message.PendingId : message.Id) == messageId)
                ?? throw new BackendException(BackendFailure.Unavailable, "Synthetic unresolved member");
            return Task.FromResult(ResolveWrongScope ? message with { ChatId = "other:synthetic" } : message);
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, "Synthetic probe"));
        // Words are recorded, never sent: a test send names its message by a transaction id its copy carries.
        public readonly List<string> Texts = [];
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { Texts.Add(text); return Task.FromResult(new SendReceipt(chatId, "pending:txn-text")); }
    }
}
