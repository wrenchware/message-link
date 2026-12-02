using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// "New messages": above the first message after this account's read watermark as the conversation stood when opened,
// only where the service says where reading stopped, and never moved by what arrives afterwards. Reads only.
internal static class UnreadDividerChecks
{
    private static readonly DateTimeOffset Start = new(2026, 9, 25, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        Facts();
        Placement();
        Merged();
        await ConversationAsync();
    }

    private static void Facts()
    {
        var read = Start.AddMinutes(5);
        var messenger = Chat("messenger:1", "Messenger") with { UnreadCount = 1, ReadUpTo = read, LastActivity = Start.AddMinutes(9) };
        Check(UnreadDivider.AtOpen([messenger]).TryGetValue(messenger.Id, out var facts) && facts.ReadUpTo == read && facts.NewestAt == Start.AddMinutes(9));
        // Read, or unread with no watermark (Google Messages and Google Voice give only a flag), or spam: no line.
        Check(UnreadDivider.AtOpen([messenger with { UnreadCount = 0 }]).Count == 0);
        Check(UnreadDivider.AtOpen([Chat("google:2", "Google Messages") with { UnreadCount = 1 }]).Count == 0);
        Check(UnreadDivider.AtOpen([messenger with { IsSpam = true }]).Count == 0);
        Console.WriteLine("PASS New messages: only a conversation that is unread and says how far it was read gets a line");
    }

    private static void Placement()
    {
        var chat = "messenger:1";
        var messages = new[]
        {
            Message("a", chat, Start, outgoing: false),
            Message("b", chat, Start.AddMinutes(1), outgoing: true),
            Message("c", chat, Start.AddMinutes(5), outgoing: false),
            Message("d", chat, Start.AddMinutes(6), outgoing: false),
            Message("e", chat, Start.AddMinutes(7), outgoing: false) with { Type = "system" },
            Message("f", chat, Start.AddMinutes(8), outgoing: false),
        };
        var openedAt = Start.AddMinutes(10);
        IReadOnlyDictionary<string, UnreadDivider.Opened> Read(DateTimeOffset upTo) =>
            new Dictionary<string, UnreadDivider.Opened> { [chat] = new(upTo, Start.AddMinutes(8)) };
        // A message at the watermark is read; the first from someone else after it gets the line.
        Check(UnreadDivider.Anchor(messages, Read(Start.AddMinutes(5)), openedAt) == MessageIdentity.Key(messages[3]));
        // A service's own note never takes it.
        Check(UnreadDivider.Anchor(messages, Read(Start.AddMinutes(6)), openedAt) == MessageIdentity.Key(messages[5]));
        // A history that does not reach back to the watermark: the oldest loaded message after it.
        Check(UnreadDivider.Anchor(messages[2..], Read(Start.AddMinutes(-30)), openedAt) == MessageIdentity.Key(messages[2]));
        // A message that arrived after the open neither moves the line nor draws one.
        var arrived = messages.Append(Message("g", chat, Start.AddMinutes(11), outgoing: false)).ToArray();
        Check(UnreadDivider.Anchor(arrived, Read(Start.AddMinutes(5)), openedAt) == MessageIdentity.Key(messages[3]));
        Check(UnreadDivider.Anchor(arrived, Read(Start.AddMinutes(8)), openedAt) is null);
        // Sending after the open says you have read them; a message you sent before it does not.
        Check(UnreadDivider.Anchor(arrived.Append(Message("h", chat, Start.AddMinutes(12), outgoing: true)).ToArray(), Read(Start.AddMinutes(5)), openedAt) is null);
        Check(UnreadDivider.Anchor(messages, Read(Start), openedAt) == MessageIdentity.Key(messages[2]));
        Check(UnreadDivider.Anchor(messages, new Dictionary<string, UnreadDivider.Opened>(), openedAt) is null);
        Console.WriteLine("PASS New messages goes above the first message after the watermark, and nothing that arrives later moves it");
    }

    private static void Merged()
    {
        // Each linked service has its own watermark; the line goes above the oldest unread message in either.
        var messages = new[]
        {
            Message("m1", "messenger:1", Start, outgoing: false),
            Message("i1", "instagram:2", Start.AddMinutes(1), outgoing: false),
            Message("m2", "messenger:1", Start.AddMinutes(2), outgoing: false),
            Message("i2", "instagram:2", Start.AddMinutes(3), outgoing: false),
        };
        var opened = new Dictionary<string, UnreadDivider.Opened>
        {
            ["messenger:1"] = new(Start.AddMinutes(1), Start.AddMinutes(2)),
            ["instagram:2"] = new(Start, Start.AddMinutes(3)),
        };
        Check(UnreadDivider.Anchor(messages, opened, Start.AddMinutes(4)) == MessageIdentity.Key(messages[1]));
        // A linked Google conversation gives no watermark and so places nothing; the other still does.
        Check(UnreadDivider.Anchor(messages, new Dictionary<string, UnreadDivider.Opened> { ["messenger:1"] = opened["messenger:1"] }, Start.AddMinutes(4))
            == MessageIdentity.Key(messages[2]));
        Console.WriteLine("PASS New messages in a combined conversation goes above the oldest unread message of any linked service");
    }

    private static async Task ConversationAsync()
    {
        var chat = Chat("messenger:3", "Messenger") with { UnreadCount = 1, ReadUpTo = Start.AddMinutes(10), LastActivity = Start.AddMinutes(19) };
        var reader = new Reader(chat, Enumerable.Range(0, 20).Select(i => Message(i.ToString(System.Globalization.CultureInfo.InvariantCulture), chat.Id, Start.AddMinutes(i), outgoing: false)).ToList());
        using var history = new ConversationViewModel(reader, new());
        await history.OpenAsync(chat);
        var marked = history.Messages.Where(row => row.ShowUnreadDivider).ToArray();
        Check(marked.Length == 1 && marked[0].Message.Id == "11");
        // A new message and a render later, the same row still has it, and only that one.
        reader.Messages.Add(Message("20", chat.Id, DateTimeOffset.UtcNow, outgoing: false));
        await history.ApplyEventsAsync(reader, [new(RealtimeKind.MessageChanged, chat.Id, ["20"], IsNewMessage: true)], false, default);
        marked = history.Messages.Where(row => row.ShowUnreadDivider).ToArray();
        Check(history.Messages.Count == 21 && marked.Length == 1 && marked[0].Message.Id == "11");
        // Opened again once read, it has none.
        await history.OpenAsync(chat with { UnreadCount = 0 });
        Check(history.Messages.Count > 0 && !history.Messages.Any(row => row.ShowUnreadDivider));
        // Google Messages says only that something is unread: no line.
        var google = Chat("google:4", "Google Messages") with { UnreadCount = 1, LastActivity = Start.AddMinutes(19) };
        var flagOnly = new Reader(google, reader.Messages.Select(message => message with { ChatId = google.Id }).ToList());
        using var googleHistory = new ConversationViewModel(flagOnly, new());
        await googleHistory.OpenAsync(google);
        Check(googleHistory.Messages.Count > 0 && !googleHistory.Messages.Any(row => row.ShowUnreadDivider));
        Console.WriteLine("PASS An opened conversation draws New messages on one row, keeps it there as messages arrive, and draws none for a flag-only service");
    }

    private static ChatSummary Chat(string id, string network) => new(id, "account", "Generated", network, "single", null, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
    private static ChatMessage Message(string id, string chatId, DateTimeOffset at, bool outgoing) => new(id, chatId, outgoing ? "self" : "sender",
        outgoing ? null : "Sender", at, at.Ticks.ToString("D20") + id, "Generated row", "text", outgoing, false, false, null, null, [], [],
        new(null, null, null, null, new Dictionary<string, bool?>()));
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"New messages assertion failed at UnreadDividerChecks.cs:{line}"); }

    private sealed class Reader(ChatSummary chat, List<ChatMessage> messages) : IChatReader, IMessageSender
    {
        public List<ChatMessage> Messages { get; } = messages;
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(Messages.ToArray(), false, null, null));
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Messages.Single(message => message.Id == messageId));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Read-only test must not send");
    }
}
