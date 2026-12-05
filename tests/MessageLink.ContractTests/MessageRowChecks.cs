using System.Collections.Specialized;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;

// A message's row is derived once (MessageRow): a render leaves every row it draws the same alone, works out no
// message's text again, and draws a whole history at once as one Reset.
internal static class MessageRowChecks
{
    public static async Task RunAsync()
    {
        var reader = new Reader(1000);
        using var history = new ConversationViewModel(reader, new());
        var changes = new List<NotifyCollectionChangedAction>();
        history.Messages.CollectionChanged += (_, args) => changes.Add(args.Action);
        await history.OpenAsync(reader.Chat);
        // The open clears what was drawn (a Reset of its own), then draws the newest rows of the thousand it holds.
        Check(history.Messages.Count == ConversationViewModel.DrawnRows && changes.Count <= 2 && changes.All(action => action == NotifyCollectionChangedAction.Reset));
        Console.WriteLine("PASS An open draws its newest rows as one change, not an insert per row");

        // The composer's reply strip names who the reply answers by the rule a sent reply's quote uses.
        Check(history.ReplyStripName("c", "m1") == "Bob" && history.ReplyStripName("c", "m2") == "Ann");
        Console.WriteLine("PASS The reply strip names the person whose message is answered");
        Check(history.ReplyStripName("c", "m0") == "You");
        Console.WriteLine("PASS The reply strip says You for one's own message");
        Check(history.ReplyStripName("c", "not-loaded") == "Reply" && history.ReplyStripName("other", "m1") == "Reply");
        Console.WriteLine("PASS The reply strip says Reply when the answered message isn't loaded");

        var rows = history.Messages.ToArray();
        var raised = new List<(MessageItemViewModel Row, string? Name)>();
        foreach (var row in rows) row.PropertyChanged += (sender, args) => raised.Add(((MessageItemViewModel)sender!, args.PropertyName));
        var newest = rows[^1];
        var statusBefore = newest.Status;
        var derived = MessageFacts.TextDerivations;
        changes.Clear();
        reader.Deliver(reader.Rows.Length - 1);
        await history.ApplyEventsAsync(reader, [new(RealtimeKind.MessageChanged, reader.Chat.Id, [reader.Rows[^1].Id], ReceiptOnly: true)], false, default);
        Check(newest.Status != statusBefore && changes.Count == 0 && history.Messages.Zip(rows).All(pair => ReferenceEquals(pair.First, pair.Second)));
        Check(raised.Count > 0 && raised.All(change => ReferenceEquals(change.Row, newest)));
        Check(raised.All(change => !string.IsNullOrEmpty(change.Name)) && raised.Any(change => change.Name == nameof(MessageItemViewModel.Status)) &&
            raised.Count == raised.Select(change => change.Name).Distinct().Count());
        Console.WriteLine("PASS A receipt on a 1,000-message conversation redraws only its own row, raising only what changed");
        Check(MessageFacts.TextDerivations - derived <= 1);
        Console.WriteLine("PASS A render works out no unchanged message's words again");

        // A render that changes nothing raises nothing.
        raised.Clear();
        await history.ApplyEventsAsync(reader, [new(RealtimeKind.MessageChanged, reader.Chat.Id, [reader.Rows[^1].Id], ReceiptOnly: true)], false, default);
        Check(raised.Count == 0 && changes.Count == 0);
        Console.WriteLine("PASS A render that changes no row raises nothing");

        // A send confirmed in place names the local row it came from with the rest of its change.
        var local = reader.Rows[0] with { Id = "local:1" };
        var pending = new MessageItemViewModel(local, null, reader.Chat, new Dictionary<string, ChatMessage>());
        var names = new List<string?>();
        pending.PropertyChanged += (_, args) => names.Add(args.PropertyName);
        pending.ConfirmFrom(MessageRow.Derive(reader.Rows[0], null, reader.Chat, new Dictionary<string, ChatMessage>()));
        Check(pending.ConfirmedLocalId == "local:1" && names.Contains(nameof(MessageItemViewModel.ConfirmedLocalId)) && names.Contains(nameof(MessageItemViewModel.Message)));
        Console.WriteLine("PASS A confirmed send raises the local row it came from along with its new message");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Message row assertion failed at line {line}");
    }

    private sealed class Reader : IChatReader, IMessageSender
    {
        private static readonly DateTimeOffset Start = new(2026, 9, 14, 12, 0, 0, TimeSpan.Zero);
        public ChatSummary Chat { get; } = new("c", "a", "Group", "Network", "group", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown,
            [new("me", "You", IsSelf: true), new("ann", "Ann"), new("bob", "Bob")], 3);
        public ChatMessage[] Rows { get; }
        public Reader(int count) => Rows = [.. Enumerable.Range(0, count).Select(index =>
        {
            var outgoing = index % 3 == 0 || index == count - 1;
            var text = index % 7 == 0 ? "😀" : $"Message {index} https://example.com/page/{index}";
            return new ChatMessage($"m{index}", "c", outgoing ? "me" : index % 2 == 0 ? "ann" : "bob", null, Start.AddMinutes(index), $"m{index}", text, "text",
                outgoing, false, false, null, null, [], [], new(outgoing ? "SUCCESS" : null, null, null, null, new Dictionary<string, bool?>()));
        })];
        public void Deliver(int index) => Rows[index] = Rows[index] with { Delivery = Rows[index].Delivery with { DeliveredParticipantCount = 2 } };
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([.. Rows], false, null, null));
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Rows.Single(row => row.Id == messageId));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
