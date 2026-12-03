using System.Collections.Specialized;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class HistoryRenderingChecks
{
    public static async Task RunAsync()
    {
        var backend = new Reader();
        using (var searchHistory = new ConversationViewModel(backend, new()))
        {
            var earlier = (await backend.GetMessagesAsync("c", "older")).Items.Single();
            Check(await searchHistory.OpenSearchResultAsync(new(backend.Chat, earlier)));
            Check(searchHistory.Messages.Any(m => m.Message.Id == "0"));
            Check(!await searchHistory.OpenSearchResultAsync(new(backend.Chat, earlier with { Id = "missing" })));
            Console.WriteLine("PASS Search navigation loads the target page and stops for unavailable results");
        }
        using var history = new ConversationViewModel(backend, new());
        await history.OpenAsync(backend.Chat);
        // A count of what loaded is for debugging, not for the conversation's notice bar, written as an interpolated
        // string as much as a literal one.
        Check(char.IsDigit(history.Status[0]) && history.StatusIsAdvisory);
        Console.WriteLine("PASS A loaded-message count never reaches the notice bar");
        var original = history.Messages.ToDictionary(m => m.Message.Id);
        var resets = 0;
        history.Messages.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };
        await history.ApplyEventsAsync(backend, [], false, default);
        Check(history.Messages.All(m => ReferenceEquals(m, original[m.Message.Id])) && resets == 0);
        Console.WriteLine("PASS Unchanged realtime snapshots preserve message rows and media controls");
        // A message arriving in a different conversation is most of what a batch carries, and must not cost this
        // one its whole history: every message re-sorted, a view model rebuilt for each of them to diff against the
        // rows already drawing them, and the conversation written back to disk. Measured at eight hundred messages,
        // that is two and a half megabytes for an event naming another chat — the same as one naming this one.
        var renders = 0;
        history.HistoryChanged += (_, _) => renders++;
        await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, "somewhere-else", ["z"])], false, default);
        Check(renders == 0 && history.Messages.All(m => ReferenceEquals(m, original[m.Message.Id])) && resets == 0);
        // An event that does name this conversation still renders, so the saving is of work and not of updates.
        backend.Changed = backend.Rows[1] with { Text = "touched" };
        await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, "c", ["2"])], false, default);
        Check(renders == 1 && history.Messages[1].Body == "touched");
        backend.Changed = backend.Rows[1];
        await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, "c", ["2"])], false, default);
        Console.WriteLine("PASS An event for another conversation leaves this one's history and rows untouched");
        backend.Changed = backend.Rows[1] with { Text = "edited", EditedAt = DateTimeOffset.UtcNow };
        await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, "c", ["2"])], false, default);
        Check(ReferenceEquals(history.Messages[0], original["1"]) && history.Messages[1].Body == "edited" && resets == 0);
        Console.WriteLine("PASS Realtime edits update the changed row without resetting history");
        var reactedRow = history.Messages[1];
        backend.Changed = backend.Changed with { Reactions = [new("👍", "recipient")] };
        await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, "c", ["2"])], false, default);
        Check(ReferenceEquals(reactedRow, history.Messages[1]) && reactedRow.Reactions == "👍" && reactedRow.ReactionChips[0].People == "Unknown participant" && resets == 0 && history.IsContentOnlyUpdate);
        Console.WriteLine("PASS Reaction updates retain the existing message row and notify its new content");
        var grouped = new MessageItemViewModel(backend.Rows[0] with { Reactions = [new("❤️", "a"), new("❤️", "b"), new("❤️", "a")] }, null,
            backend.Chat with { Participants = [new("a", "Alex"), new("b", "Me", IsSelf: true)] }, new Dictionary<string, ChatMessage>());
        Check(grouped.ReactionChips.Count == 1 && grouped.Reactions == "❤️" && grouped.ReactionChips[0].People == "Alex, You");
        // Counted by who reacted, not by commas in their names; and a name that arrives later is a change to the row.
        var comma = new MessageItemViewModel(backend.Rows[0] with { Reactions = [new("❤️", "d")] }, null,
            backend.Chat with { Participants = [new("d", "Doe, Jane")] }, new Dictionary<string, ChatMessage>());
        var unnamed = new MessageItemViewModel(backend.Rows[0] with { Reactions = [new("❤️", "d")] }, null,
            backend.Chat with { Participants = [] }, new Dictionary<string, ChatMessage>());
        Check(comma.ReactionChips[0] is { People: "Doe, Jane", Count: 1 } && grouped.ReactionChips[0].Count == 2);
        Check(unnamed.ReactionChips[0].People == "Unknown participant" && !unnamed.HasSameContent(comma) && comma.HasSameContent(comma));
        Console.WriteLine("PASS A reaction counts the people who gave it, and a reactor's name arriving later redraws the row");
        var editedRow = history.Messages[1];
        await history.LoadOlderCommand.ExecuteAsync(null);
        Check(history.Messages[0].Message.Id == "0" && ReferenceEquals(history.Messages.Last(), editedRow) && resets == 0);
        Check(history.Messages.Select(m => m.Message.Id).SequenceEqual(new[] { "0", "1", "2" }));
        Console.WriteLine("PASS Older history prepends in order without clearing existing rows");
        await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageDeleted, "c", ["1"])], false, default);
        Check(history.Messages.Select(m => m.Message.Id).SequenceEqual(new[] { "0", "2" }) && resets == 0);
        Console.WriteLine("PASS Realtime deletion removes only the affected message");
        foreach (var (delivery, expected) in new[]
        {
            (new MessageDelivery("SUCCESS", null, null, null, new Dictionary<string, bool?>()), "Sent"),
            (new MessageDelivery("SUCCESS", 1, false, null, new Dictionary<string, bool?>()), "Delivered"),
            (new MessageDelivery("SUCCESS", 1, true, null, new Dictionary<string, bool?>()), "Read"),
            (new MessageDelivery("SUCCESS", null, null, null, new Dictionary<string, bool?> { ["recipient"] = true }), "Read")
        })
        {
            var message = backend.Rows[0] with { IsOutgoing = true, Delivery = delivery };
            var row = new MessageItemViewModel(message, null, backend.Chat, new Dictionary<string, ChatMessage>());
            Check(row.Status == expected && row.HasStatus);
        }
        Console.WriteLine("PASS Receipt labels distinguish sent, delivered and read without inventing delivery confirmation");
        var selfReceipt = backend.Rows[0] with { IsOutgoing = true, Delivery = new("SUCCESS", 1, null, null,
            new Dictionary<string, bool?> { ["sender"] = true, ["other-self-device"] = true }) };
        var receiptChat = backend.Chat with { Participants = [new("other-self-device", "Me", IsSelf: true)] };
        Check(new MessageItemViewModel(selfReceipt, null, receiptChat, new Dictionary<string, ChatMessage>()).Status == "Delivered");
        Check(new MessageItemViewModel(selfReceipt with { Delivery = selfReceipt.Delivery with { DeliveredParticipantCount = null } },
            null, receiptChat, new Dictionary<string, ChatMessage>()).Status == "Sent");
        Console.WriteLine("PASS Sender and own-device receipts do not imply recipient Read or Delivered");
        backend.Changed = backend.Rows[1] with { Id = "3", Timestamp = backend.Rows[1].Timestamp.AddMinutes(1) };
        await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, "c", ["3"])], false, default);
        Check(!history.IsContentOnlyUpdate && history.Messages.Last().Message.Id == "3");
        Console.WriteLine("PASS New arrivals remain distinct from reaction-only updates for scrolling");
        var cache = new ConversationCache();
        using (var inactive = new ConversationViewModel(backend, cache))
        {
            var batch = new SyncBatch(cache);
            HistorySnapshot Snapshot(string id) => new(backend.Chat with { Id = id }, [], null, false, new HashSet<string>());
            cache.Put(Snapshot("c")); cache.Put(Snapshot("d")); cache.Put(Snapshot("e"));
            // Named chats keep their rows, marked to be read when they open, rather than being dropped and reopened on
            // an older saved copy; a reconnect marks every one; a deletion still drops its chat.
            await batch.ApplyAsync(backend, [new(RealtimeKind.MessageChanged, "d", ["x"]), new(RealtimeKind.ChatChanged, null, ["e"])], false, inactive);
            Check(cache.Get("c") is { NeedsRead: false } && cache.Get("d") is { NeedsRead: true } && cache.Get("e") is { NeedsRead: true });
            await batch.ApplyAsync(backend, [new(RealtimeKind.Connected)], false, inactive);
            Check(cache.Get("c") is { NeedsRead: true });
            await batch.ApplyAsync(backend, [new(RealtimeKind.ChatDeleted, "d")], false, inactive);
            Check(cache.Get("d") is null && cache.Get("c") is not null);
        }
        Console.WriteLine("PASS Realtime events mark only the named chats' in-memory history to be read again; reconnects mark all; a deletion drops its chat");
    }
    private static void Check(bool value) { if (!value) throw new Exception("History rendering assertion failed"); }
    private sealed class Reader : IChatReader, IMessageSender
    {
        public ChatSummary Chat { get; } = new("c", "a", "Chat", "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public ChatMessage[] Rows { get; } = [Message("1", 1), Message("2", 2)];
        public ChatMessage? Changed;
        private static ChatMessage Message(string id, int minute) => new(id, "c", "sender", "Sender", new DateTimeOffset(2026, 9, 9, 12, minute, 0, TimeSpan.Zero), id,
            "text", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(
            olderThan is null ? new Page<ChatMessage>(Rows, true, "older", null) : new Page<ChatMessage>([Message("0", 0)], false, null, null));
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(Changed!);
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Read-only test must not send");
    }
}
