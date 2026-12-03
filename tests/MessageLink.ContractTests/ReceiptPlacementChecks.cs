using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// One receipt, under your newest sent message (as on the phone): a reply after it retires it once it has
// arrived, it stays while it says only Sent, and a click on any sent bubble shows that one's.
internal static class ReceiptPlacementChecks
{
    public static async Task RunAsync()
    {
        var reader = new Reader([Message("1", 1, outgoing: true), Message("2", 2, outgoing: true)]);
        using (var history = new ConversationViewModel(reader, new()))
        {
            await history.OpenAsync(reader.Chat);
            Check(!history.Messages[0].ShowReceipt && history.Messages[1].ShowReceipt);
        }
        Console.WriteLine("PASS The receipt shows under your newest message when it is the newest in the conversation");

        reader = new Reader([Message("1", 1, outgoing: true, delivered: true), Message("2", 2, outgoing: false)]);
        using (var history = new ConversationViewModel(reader, new()))
        {
            await history.OpenAsync(reader.Chat);
            Check(!history.Messages[0].ShowReceipt && history.Messages[0].Status == "Delivered");
            // A click shows it, and another puts it away.
            history.ToggleReceipt(history.Messages[0]);
            Check(history.Messages[0].ShowReceipt);
            history.ToggleReceipt(history.Messages[0]);
            Check(!history.Messages[0].ShowReceipt);
            // Never on someone else's message.
            history.ToggleReceipt(history.Messages[1]);
            Check(!history.Messages[1].ShowReceipt);
        }
        Console.WriteLine("PASS A reply after your delivered message retires its receipt, and a click brings it back and puts it away");

        reader = new Reader([Message("1", 1, outgoing: true), Message("2", 2, outgoing: false)]);
        using (var history = new ConversationViewModel(reader, new()))
        {
            await history.OpenAsync(reader.Chat);
            Check(history.Messages[0].ShowReceipt && history.Messages[0].Status == "Sent");
        }
        Console.WriteLine("PASS A reply after a message that only says Sent leaves its receipt, since the reply proves nothing of it");

        reader = new Reader([Message("1", 1, outgoing: true, delivered: true), Message("2", 2, outgoing: false), Message("3", 3, outgoing: true, delivered: true),
            Message("4", 4, outgoing: false), Message("5", 5, outgoing: false)]);
        using (var history = new ConversationViewModel(reader, new()))
        {
            await history.OpenAsync(reader.Chat);
            Check(history.Messages.All(row => !row.ShowReceipt));
            history.ToggleReceipt(history.Messages[0]);
            Check(history.Messages.Count(row => row.ShowReceipt) == 1 && history.Messages[0].ShowReceipt);
        }
        Console.WriteLine("PASS Only the newest sent message carries a receipt by itself; a clicked older one shows alone");
    }

    private static ChatMessage Message(string id, int minute, bool outgoing, bool delivered = false) => new(id, "c", outgoing ? "me" : "them", null,
        new DateTimeOffset(2026, 9, 14, 12, minute, 0, TimeSpan.Zero), id, "text", "text", outgoing, false, false, null, null, [], [],
        new(outgoing ? "SUCCESS" : null, delivered ? 1 : null, null, null, new Dictionary<string, bool?>()));
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Receipt placement assertion failed at line {line}");
    }

    private sealed class Reader(ChatMessage[] rows) : IChatReader
    {
        public ChatSummary Chat { get; } = new("c", "a", "Chat", "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(rows, false, null, null));
    }
}
