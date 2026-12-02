using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// A window of older history around a search result (ConversationViewModel.Window), beyond what
// MessengerHistorySearchChecks covers: what takes the reader out of it, and how it reaches a conversation whose kept
// history ends short of the newest messages. Synthetic conversations and a sender that never reaches any service.
internal static class HistoryWindowChecks
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await EarlierSendsKeepWindowAsync();
        await KeptEndsInsideHistoryAsync();
        await KeptEndsBeforeHistoryAsync();
        await CloseNeighboursAsync();
    }

    // Google's times are in microseconds, so the next message can be less than a millisecond after the last one on a
    // page: paging newer must not step over it.
    private static async Task CloseNeighboursAsync()
    {
        var deep = new DeepReader();
        ChatMessage[] rows = [.. Enumerable.Range(0, 300).Select(index => deep.At(index) with { Timestamp = T0.AddTicks(index * 3000L) })];
        using var conversation = new ConversationViewModel(deep, new(), windows: new KeptWindows(deep, rows));
        Check(await conversation.OpenSearchResultAsync(new(deep.Chat, rows[0])));
        for (var page = 0; page < 40 && conversation.HasNewer; page++) await conversation.LoadNewerCommand.ExecuteAsync(null);
        Check(conversation.Messages.Select(row => row.Message.Id).SequenceEqual(rows.Select(message => message.Id)));
        // Messenger's own times are whole milliseconds: just past one is the next, and a whole one stays itself.
        var whole = T0.ToUnixTimeMilliseconds();
        Check(MessengerBackend.WindowMoment(T0) == whole.ToString() && MessengerBackend.WindowMoment(T0.AddTicks(1)) == (whole + 1).ToString());
        Console.WriteLine("PASS Paging newer in a window keeps a message less than a millisecond after the last one, and Messenger's moments round up to its own");
    }

    // A send made before the search result was opened goes on changing (a held send going, a refusal, its echo). The
    // window's rows never hold it, and no change reads as a new send and takes the reader to the newest messages. A
    // send made from the window still does.
    private static async Task EarlierSendsKeepWindowAsync()
    {
        var deep = new DeepReader();
        var sender = new Sender();
        using var outbox = new Outbox(sender, []);
        using var conversation = new ConversationViewModel(deep, new(), windows: new KeptWindows(deep, 1499));
        conversation.AttachOutbox(outbox);
        await conversation.OpenAsync(deep.Chat);
        _ = outbox.SendAsync(deep.Chat.Id, "stays sending");
        _ = outbox.SendAsync(deep.Chat.Id, "refused later");
        await Until(() => outbox.ForChat(deep.Chat.Id).Count == 2 && conversation.Messages.Count(row => row.Message.Id.StartsWith("local:", StringComparison.Ordinal)) == 2);
        Check(await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(100))));
        Check(conversation.IsInWindow);
        var leaving = 0;
        conversation.WindowLeaving += (_, _) => leaving++;
        sender.Refuse("refused later");
        await Until(() => outbox.ForChat(deep.Chat.Id).Any(item => item.Text == "refused later" && item.State != OutgoingState.Sending));
        await Task.Delay(300);
        Check(conversation.IsInWindow && leaving == 0 && conversation.Messages[0].Message.Id == "messenger:d40");
        _ = outbox.SendAsync(deep.Chat.Id, "from the window");
        await Until(() => !conversation.IsInWindow);
        Check(leaving == 1 && conversation.Messages.Any(row => row.Message.Text == "from the window"));
        Console.WriteLine("PASS A window stays through changes to sends made before it opened, and a send from it goes back to the newest messages");
    }

    // What is kept here ends 11 messages into the loaded history (an archive behind the service): the window reads
    // newer until the kept history ends, then carries on with the conversation's own rows, and joins it.
    private static async Task KeptEndsInsideHistoryAsync()
    {
        var deep = new DeepReader();
        var kept = new KeptWindows(deep, 1460);
        using var conversation = new ConversationViewModel(deep, new(), windows: kept);
        Check(await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(100))));
        Check(conversation.IsInWindow && conversation.HasNewer);
        for (var page = 0; page < 40 && conversation.HasNewer; page++) await conversation.LoadNewerCommand.ExecuteAsync(null);
        var reads = kept.Reads;
        Check(conversation.IsInWindow && !conversation.HasNewer && conversation.Messages[^1].Message.Id == "messenger:d1499" && conversation.Messages.Count <= 600);
        await conversation.LoadNewerCommand.ExecuteAsync(null);
        Check(kept.Reads == reads && conversation.Messages[^1].Message.Id == "messenger:d1499");
        Check(conversation.JoinHistoryAt(MessageIdentity.Key(deep.At(1480))));
        Check(!conversation.IsInWindow && conversation.Messages[0].Message.Id == "messenger:d1450" && conversation.Messages[^1].Message.Id == "messenger:d1499");
        Console.WriteLine("PASS A window whose kept history ends inside the loaded history carries on with the conversation's own rows and joins it");
    }

    // Kept history that ends before the loaded history begins has a gap between the two: the window stops there, and
    // Latest is the way back. Nothing from the loaded history is put after a gap.
    private static async Task KeptEndsBeforeHistoryAsync()
    {
        var deep = new DeepReader();
        using var conversation = new ConversationViewModel(deep, new(), windows: new KeptWindows(deep, 1440));
        Check(await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(100))));
        for (var page = 0; page < 40 && conversation.HasNewer; page++) await conversation.LoadNewerCommand.ExecuteAsync(null);
        Check(conversation.IsInWindow && !conversation.HasNewer && conversation.Messages[^1].Message.Id == "messenger:d1440");
        await conversation.LoadNewerCommand.ExecuteAsync(null);
        Check(conversation.Messages[^1].Message.Id == "messenger:d1440");
        conversation.LeaveWindow();
        Check(!conversation.IsInWindow && conversation.Messages[^1].Message.Id == "messenger:d1499");
        Console.WriteLine("PASS A window whose kept history ends before the loaded history stops there, with Latest the way back");
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var until = DateTimeOffset.UtcNow.AddSeconds(5); DateTimeOffset.UtcNow < until; await Task.Delay(10))
            if (condition()) return;
        Check(condition());
    }
    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"History window assertion failed at HistoryWindowChecks.cs:{line}"); }

    // A conversation of 1,500 messages served fifty at a time, newest first.
    private sealed class DeepReader : IChatReader
    {
        public ChatSummary Chat { get; } = new("messenger:window", "messenger:me", "Deep", "Messenger", "single", null, 0, false, false, false, false, null, null, [],
            null, null, ChatCapabilities.Unknown, [], 0);
        public ChatMessage At(int index) => new("messenger:d" + index, Chat.Id, "person", "Friend", T0.AddMinutes(index), index.ToString("D5"),
            "Hello synthetic", "text", false, false, false, null, null, [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            var end = olderThan is null ? 1500 : int.Parse(olderThan);
            var start = Math.Max(0, end - 50);
            return Task.FromResult(new Page<ChatMessage>([.. Enumerable.Range(start, end - start).Select(At)], start > 0, start > 0 ? start.ToString() : null, null));
        }
    }

    // What this PC keeps of it: every message up to and including the one numbered last.
    private sealed class KeptWindows(DeepReader deep, ChatMessage[] all) : IHistoryWindowReader
    {
        public KeptWindows(DeepReader deep, int last) : this(deep, [.. Enumerable.Range(0, last + 1).Select(deep.At)]) { }
        public int Reads;
        public bool CanReadWindow(string chatId) => chatId == deep.Chat.Id;
        public Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default)
        {
            Reads++;
            var cut = MergedHistoryWindows.Cut(all, at, older, newer);
            return Task.FromResult(new HistoryWindow(cut.Messages, cut.MoreOlder, cut.MoreNewer));
        }
    }

    // Never reaches any service: every send waits until the check refuses it by its text, or for ever.
    private sealed class Sender : IMessageSender
    {
        private readonly Dictionary<string, TaskCompletionSource<SendReceipt>> pending = [];
        public void Refuse(string text) { lock (pending) pending[text].SetException(new InvalidOperationException("Synthetic refusal")); }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SendPermission(true, "Synthetic"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            var source = new TaskCompletionSource<SendReceipt>();
            lock (pending) pending[text] = source;
            return source.Task;
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
