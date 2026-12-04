using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Going to a quoted message: which conversations may read older pages to find it, and how many pages a click reads,
// driven through the conversation's own load-older command against a reader that counts every call.
internal static class HistoryPolishChecks
{
    public static async Task RunAsync()
    {
        Allowed();
        Targets();
        await PagingAsync();
    }

    private static void Allowed()
    {
        var messenger = Chat("messenger:1", "Messenger");
        var google = Chat("google:2", "Google Messages");
        var instagram = Chat("instagram:3", "Instagram");
        Check(QuotePaging.Allowed(messenger, []) && QuotePaging.Allowed(google, []));
        Check(!QuotePaging.Allowed(instagram, []));
        // An Instagram conversation is known by its network or by its id; either one is enough to rule paging out.
        Check(!QuotePaging.Allowed(Chat("instagram:4", "Unknown"), []) && !QuotePaging.Allowed(Chat("x:5", "Instagram"), []));
        Check(!QuotePaging.Allowed(null, [messenger]));
        Console.WriteLine("PASS Paging for a quote is allowed on Messenger and Google, never on Instagram or with no conversation");

        var merged = Chat("merged:6", "Merged") with { MemberChatIds = ["messenger:1", "google:2"] };
        Check(QuotePaging.Allowed(merged, [messenger, google]));
        Check(!QuotePaging.Allowed(merged, [messenger, google, instagram]));
        Check(!QuotePaging.Allowed(merged with { MemberChatIds = ["messenger:1", "instagram:3"] }, [messenger]));
        Check(!QuotePaging.Allowed(merged, [null, instagram]));
        Console.WriteLine("PASS A combined conversation with any Instagram member never pages for a quote");
    }

    private static void Targets()
    {
        var chat = Chat("messenger:1", "Messenger");
        var at = new DateTimeOffset(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
        var messages = new[]
        {
            Message("a", chat.Id, at, "Words"),
            Photo("p1", chat.Id, at.AddMinutes(1)),
            Photo("p2", chat.Id, at.AddMinutes(1).AddSeconds(1)),
            Photo("p3", chat.Id, at.AddMinutes(1).AddSeconds(2)),
            Message("b", chat.Id, at.AddMinutes(2), "More words"),
        };
        var loaded = messages.ToDictionary(message => message.Id);
        var rows = messages.Select((message, index) => MessageRow.Derive(message, index == 0 ? null : messages[index - 1], chat, loaded)).ToArray();
        PhotoGroups.Apply(rows, chat.Network);
        var drawn = rows.Select(row => new MessageItemViewModel(row)).ToArray();
        Check(rows[1].IsPhotoGroupMember && rows[2].IsPhotoGroupMember && !rows[3].IsPhotoGroupMember && rows[3].PhotoGroupMessages.Count == 3);
        Check(ReferenceEquals(QuotePaging.Target(drawn, chat.Id, "a"), drawn[0]));
        Check(ReferenceEquals(QuotePaging.Target(drawn, chat.Id, "p1"), drawn[3]) && ReferenceEquals(QuotePaging.Target(drawn, chat.Id, "p3"), drawn[3]));
        // The same id in another conversation of a combined history is another message.
        Check(QuotePaging.Target(drawn, "google:2", "a") is null && QuotePaging.Target(drawn, chat.Id, "missing") is null);
        Console.WriteLine("PASS A quote leads to its own row, or to the visible row of the photo set it belongs to");
    }

    private static async Task PagingAsync()
    {
        // Twenty rows open the conversation and every older page has twenty more, for ever: nothing but the bound stops
        // it.
        {
            var reader = new CountingReader(Chat("messenger:10", "Messenger"));
            using var history = await OpenAsync(reader);
            var search = await Find(history, reader, "never");
            Check(!search.Found && search.Pages == QuotePaging.MaxPages && reader.OlderReads == 3 && reader.Reads == 4);
            Check(history.Messages.Count == 80);
            Console.WriteLine("PASS A quote whose original is never found reads exactly three older pages through load-older");
        }
        {
            var reader = new CountingReader(Chat("messenger:11", "Messenger"));
            using var history = await OpenAsync(reader);
            // Page two holds rows -40 to -21.
            var search = await Find(history, reader, "-30");
            Check(search.Found && search.Pages == 2 && reader.OlderReads == 2);
            Check(QuotePaging.Target(history.Messages, reader.Chat.Id, "-30") is not null);
            Console.WriteLine("PASS Paging stops at the page that holds the quoted message");
        }
        {
            var reader = new CountingReader(Chat("messenger:12", "Messenger"));
            using var history = await OpenAsync(reader);
            var search = await Find(history, reader, "5");
            Check(search.Found && search.Pages == 0 && reader.OlderReads == 0);
            Console.WriteLine("PASS A quote whose original is loaded reads nothing");
        }
        {
            var reader = new CountingReader(Chat("messenger:13", "Messenger"));
            using var history = await OpenAsync(reader);
            var scrolled = false;
            var search = await QuotePaging.FindAsync(reader.Chat, [], () => QuotePaging.Target(history.Messages, reader.Chat.Id, "never") is not null,
                async () => { var loaded = await QuotePaging.LoadOlderAsync(history); scrolled = true; return loaded; }, () => scrolled);
            Check(!search.Found && search.Stopped && search.Pages == 1 && reader.OlderReads == 1);
            Console.WriteLine("PASS The reader scrolling stops a quote's paging after the page already asked for");
        }
        {
            var reader = new CountingReader(Chat("messenger:14", "Messenger"), pages: 1);
            using var history = await OpenAsync(reader);
            var search = await Find(history, reader, "never");
            Check(!search.Found && search.Pages == 1 && reader.OlderReads == 1 && !history.HasMore);
            Console.WriteLine("PASS Paging for a quote ends with the history's last page");
        }
        await WaitedPagesAsync();
        foreach (var instagram in new[]
        {
            Chat("instagram:20", "Instagram"),
            Chat("merged:21", "Merged") with { MemberChatIds = ["messenger:22", "instagram:23"] },
        })
        {
            // A combined history is read through its members' readers; the Messenger member's stands in for it here,
            // and the rule is decided on the combined conversation and its members before any reader is asked.
            var reader = new CountingReader(MergedConversations.IsMerged(instagram.Id) ? Chat("messenger:22", "Messenger") : instagram);
            using var history = await OpenAsync(reader);
            var members = instagram.MemberChatIds.Select(id => (ChatSummary?)Chat(id, id.StartsWith("instagram:", StringComparison.Ordinal) ? "Instagram" : "Messenger"));
            var search = await QuotePaging.FindAsync(instagram, members, () => QuotePaging.Target(history.Messages, reader.Chat.Id, "never") is not null,
                () => QuotePaging.LoadOlderAsync(history), () => false);
            Check(!search.Found && search.Pages == 0 && reader.OlderReads == 0 && reader.Reads == 1);
        }
        Console.WriteLine("PASS A quote on Instagram, or on a combined conversation with Instagram, makes no reader call");
    }

    // A click while an automatic older page is still on its way waits for that page, then looks again at everything
    // before asking for one of its own.
    private static async Task WaitedPagesAsync()
    {
        {
            // An older page says how long its read and its draw took and how many rows it brought, in numbers only.
            var reader = new CountingReader(Chat("messenger:15", "Messenger"));
            using var history = await OpenAsync(reader);
            var lines = new List<string>();
            history.Timed += (_, line) => lines.Add(line);
            await history.LoadOlderCommand.ExecuteAsync(null);
            Check(lines.Count(line => System.Text.RegularExpressions.Regex.IsMatch(line, @"^history older read_ms=\d+ render_after_read_ms=\d+ rows=\d+ pages=1$")) == 1);
            Console.WriteLine("PASS An older history page reports its read, its draw and its rows in one fixed line");
        }
        {
            // Before the page arrives, an Instagram conversation is opened in the same history. The wait ends there,
            // and an Instagram history is never paged.
            var reader = new CountingReader(Chat("messenger:15", "Messenger"));
            var instagram = Chat("instagram:16", "Instagram");
            reader.Others[instagram.Id] = instagram;
            using var history = await OpenAsync(reader);
            reader.OlderGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var automatic = history.LoadOlderCommand.ExecuteAsync(null);
            Check(history.IsBusy);
            var search = QuotePaging.FindAsync(reader.Chat, [], () => QuotePaging.Target(history.Messages, reader.Chat.Id, "never") is not null,
                () => QuotePaging.LoadOlderAsync(history), () => false);
            // Only the automatic page is held; an older Instagram read, which must never be made, would answer at once.
            reader.OlderGate = null;
            // Fixed: an older Instagram read that must never be made gives no signal; it would answer after a moment.
            await Task.Delay(120);
            await history.OpenAsync(instagram);
            Check(history.ActiveChatId == instagram.Id && history.HasMore && !history.IsBusy);
            var result = await search;
            await automatic;
            Check(!result.Found && result.Pages == 0);
            Check(reader.OlderReadsOf.GetValueOrDefault(instagram.Id) == 0 && reader.OlderReadsOf.GetValueOrDefault(reader.Chat.Id) == 1);
            Console.WriteLine("PASS A quote's paging that waited for a page on its way reads nothing once an Instagram conversation is open instead");
        }
        {
            // The page on its way holds the quoted message: the search ends with it and asks for no page of its own.
            var reader = new CountingReader(Chat("messenger:17", "Messenger"));
            using var history = await OpenAsync(reader);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); reader.OlderGate = gate;
            var automatic = history.LoadOlderCommand.ExecuteAsync(null);
            bool Found() => QuotePaging.Target(history.Messages, reader.Chat.Id, "-10") is not null;
            var search = QuotePaging.FindAsync(reader.Chat, [], Found, () => QuotePaging.LoadOlderAsync(history, Found), () => false);
            // Fixed: the search is parked behind the held page with no signal that it got there.
            await Task.Delay(120);
            gate.SetResult();
            await automatic;
            var result = await search;
            Check(result.Found && result.Pages == 0 && reader.OlderReads == 1);
            Console.WriteLine("PASS A quote whose original arrives in the page already on its way asks for no further page");
        }
        {
            // The reader scrolls while the page is on its way: the search is over and asks for nothing more.
            var reader = new CountingReader(Chat("messenger:18", "Messenger"));
            using var history = await OpenAsync(reader);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); reader.OlderGate = gate;
            var automatic = history.LoadOlderCommand.ExecuteAsync(null);
            var scrolled = false;
            var search = QuotePaging.FindAsync(reader.Chat, [], () => QuotePaging.Target(history.Messages, reader.Chat.Id, "never") is not null,
                () => QuotePaging.LoadOlderAsync(history, stop: () => scrolled), () => scrolled);
            // Fixed: the search is parked behind the held page with no signal that it got there.
            await Task.Delay(120);
            scrolled = true;
            gate.SetResult();
            await automatic;
            var result = await search;
            Check(!result.Found && result.Stopped && result.Pages == 0 && reader.OlderReads == 1);
            Console.WriteLine("PASS The reader scrolling while a page is on its way ends a quote's paging before it asks for one");
        }
    }

    private static Task<QuoteSearch> Find(ConversationViewModel history, CountingReader reader, string id) =>
        QuotePaging.FindAsync(reader.Chat, [], () => QuotePaging.Target(history.Messages, reader.Chat.Id, id) is not null,
            () => QuotePaging.LoadOlderAsync(history), () => false);

    private static async Task<ConversationViewModel> OpenAsync(CountingReader reader)
    {
        var history = new ConversationViewModel(reader, new());
        await history.OpenAsync(reader.Chat);
        Check(history.Messages.Count == 20 && history.HasMore && reader.Reads == 1);
        return history;
    }

    private static ChatSummary Chat(string id, string network) => new(id, "account", "Generated", network, "single", null, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
    private static ChatMessage Message(string id, string chatId, DateTimeOffset at, string? text) => new(id, chatId, "sender", "Sender", at, at.Ticks.ToString("D20") + id,
        text, "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    private static ChatMessage Photo(string id, string chatId, DateTimeOffset at) => Message(id, chatId, at, null) with
    { Attachments = [new("Generated photo", "img", "image/png", null, false, false, false, "media-" + id, "generated:" + id, 100, 100)] };

    private static void Check(bool value) { if (!value) throw new Exception("History polish assertion failed"); }

    // Rows 0 to 19 first, then each older page the twenty before its cursor. Counts every call; reads only, sends
    // nothing.
    private sealed class CountingReader(ChatSummary chat, int pages = int.MaxValue) : IChatReader, IMessageSender
    {
        private readonly DateTimeOffset start = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
        public ChatSummary Chat { get; } = chat;
        public int Reads, OlderReads;
        // Older reads per conversation, and, when set, a gate every older read waits on: a page held on its way.
        public readonly Dictionary<string, int> OlderReadsOf = [];
        public TaskCompletionSource? OlderGate;
        public readonly Dictionary<string, ChatSummary> Others = [];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Others.GetValueOrDefault(chatId) ?? Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Reads++;
            var page = olderThan is null ? 0 : int.Parse(olderThan, System.Globalization.CultureInfo.InvariantCulture);
            if (page > 0)
            {
                OlderReads++;
                OlderReadsOf[chatId] = OlderReadsOf.GetValueOrDefault(chatId) + 1;
                if (OlderGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            }
            var first = -20 * page;
            var rows = Enumerable.Range(first, 20).Select(i => Message(i.ToString(System.Globalization.CultureInfo.InvariantCulture), chatId, start.AddMinutes(i), "Generated row")).ToArray();
            var more = page < pages;
            return new Page<ChatMessage>(rows, more, more ? (page + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null, null);
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Read-only test must not send");
    }
}
