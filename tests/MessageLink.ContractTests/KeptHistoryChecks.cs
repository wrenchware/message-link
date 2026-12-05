using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// What a conversation view keeps of its own beside the thread copies: the saved copies search reads after a restart, a
// helper's link cards through a fresh read, and a quote the service holds drawn as itself.
internal static class KeptHistoryChecks
{
    private static readonly DateTimeOffset At = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await MadeCardsStayAsync();
        await QuotesFromMemoryAsync();
        await QuotesKeptPastCapAsync();
        await SearchFindsSavedCopiesAsync();
    }

    // A catalogue holding only this session's reads finds nothing in Instagram and Voice conversations after a restart
    // until each is opened, so their saved copies go in, newest conversations first, behind what the session loads.
    private static async Task SearchFindsSavedCopiesAsync()
    {
        var tokens = new Tokens();
        var catalog = new LocalSearchCatalog();
        var generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        var insta = Chat("instagram:seed-a", "Instagram") with { LastActivity = At.AddMinutes(10) };
        var voice = Chat("gvoice:acct:seed-b", "Google Voice") with { LastActivity = At.AddMinutes(5) };
        var google = Chat("google-direct:seed-c", "Google Messages");
        var messenger = Chat("messenger:seed-d", "Messenger");
        static IReadOnlyList<ChatMessage> Copy(ChatSummary chat, params ChatMessage[] rows) => rows;
        var saved = new Dictionary<string, IReadOnlyList<ChatMessage>>
        {
            [insta.Id] = Copy(insta, Message(insta.Id, "i1", 1) with { Text = "Lighthouse tickets" }, Message(insta.Id, "i2", 2) with { Text = "Taken back lighthouse", IsDeleted = true }),
            [voice.Id] = Copy(voice, Message(voice.Id, "v1", 1) with { Text = "Lighthouse at noon" }, Message(voice.Id, "v2", 2) with { Text = "Lighthouse ferry" }),
            [google.Id] = Copy(google, Message(google.Id, "g1", 1) with { Text = "Lighthouse google" }),
            [messenger.Id] = Copy(messenger, Message(messenger.Id, "m1", 1) with { Text = "Lighthouse messenger" }),
        };
        var asked = new List<string>();
        TaskCompletionSource? hold = null;
        async Task<IReadOnlyList<ChatMessage>?> Read(string id)
        {
            lock (asked) asked.Add(id);
            if (hold is not null) await hold.Task;
            return saved.GetValueOrDefault(id);
        }
        string[] Asked() { lock (asked) return [.. asked]; }
        var lines = new List<string>();
        var seeding = new SavedSearchSeeding(catalog, Read, line => { lock (lines) lines.Add(line); }, quiet: TimeSpan.Zero, gap: TimeSpan.Zero);
        catalog.ChatsObserved += seeding.Offer;
        int Found(string words) => catalog.Search(new(words, SearchKind.Messages), default).Count;
        // This session already read one of the Voice messages, with newer words: its copy stays.
        catalog.Observe([Message(voice.Id, "v2", 2) with { Text = "Lighthouse ferry moved" }], generation);
        catalog.Observe([insta, voice, google, messenger], generation);
        await seeding.Idle;
        Check(Asked().SequenceEqual([insta.Id, voice.Id]) && Found("lighthouse") == 3 && Found("tickets") == 1 && Found("moved") == 1 && Found("taken") == 0);
        lock (lines) Check(lines.Single().StartsWith("search seeded read=2 none=0 stale=0 rows=2 catalogued=3 ", StringComparison.Ordinal));
        // Shown again, nothing is read again.
        catalog.Observe([insta, voice], generation);
        await seeding.Idle;
        Check(Asked().Length == 2);
        Console.WriteLine("PASS Search finds Instagram's and Voice's saved conversations after a restart, behind what the session loaded, read once");

        // A reconnect clears that service's rows and its copies go in again; one cleared while waiting is not read.
        catalog.Invalidate(new(RealtimeKind.Connected, Scope: "instagram:"));
        Check(Found("tickets") == 0);
        generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        catalog.Observe([insta], generation);
        await seeding.Idle;
        Check(Found("tickets") == 1 && Asked().Length == 3);
        catalog.Invalidate(new(RealtimeKind.Connected, Scope: "instagram:"));
        catalog.Invalidate(new(RealtimeKind.Connected, Scope: "gvoice:"));
        generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.Observe([insta, voice], generation);
        await UntilDrawn(() => Asked().Length == 4);
        catalog.Invalidate(new(RealtimeKind.Connected, Scope: "gvoice:"));
        hold.TrySetResult();
        await seeding.Idle;
        Check(Asked().Length == 4 && Found("tickets") == 1 && Found("noon") == 0);
        lock (lines) Check(lines[^1].StartsWith("search seeded read=1 none=0 stale=1 ", StringComparison.Ordinal));
        Console.WriteLine("PASS A reconnect puts its service's saved copies in again, and one cleared while waiting is never read");

        // Bounded: twenty conversations an offer, never more than the catalogue's limit at once.
        hold = null;
        generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        catalog.Observe([.. Enumerable.Range(0, 30).Select(n => Chat("instagram:many-" + n, "Instagram") with { LastActivity = At.AddMinutes(n) })], generation);
        await seeding.Idle;
        Check(Asked().Length == 24 && Asked()[4] == "instagram:many-29");
        // The scope line says so, where the app puts them in.
        catalog.HoldsSavedCopies = true;
        var search = new UniversalSearchBackend(new NoArchive(), catalog, tokens, kept: new NoKept());
        Check(search.SearchScopeDescription.EndsWith("the Instagram and Voice messages opened since Message Link started or kept on this PC, and call records.", StringComparison.Ordinal));
        catalog.HoldsSavedCopies = false;
        Check(search.SearchScopeDescription.EndsWith("the Instagram and Voice messages opened since Message Link started, and call records.", StringComparison.Ordinal));
        Console.WriteLine("PASS Saved copies go into search a bounded number at a time, and the search scope line says they are there");
    }
    private sealed class NoArchive : ISearchBackend
    {
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<SearchHit>([], false, null, null));
    }
    private sealed class NoKept : IKeptHistorySearch
    {
        public string Covers => "Messenger";
        public Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SearchHit>>([]);
    }

    // Google's helper keeps the link cards it made in memory only: after it restarts, a fresh read of a message comes
    // without the card that was drawn, and the card would go and come back seconds later. The same words keep the card.
    private static async Task MadeCardsStayAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:card-a", "Google Messages");
        const string link = "https://example.test/article";
        var card = new MessageAttachment("Example article", "img", "image/jpeg", null, false, false, false, "google-media:link-preview:abc", Link: link, Width: 1200, Height: 630);
        var plain = Message(a.Id, "m1", 1) with { Text = "Look at " + link };
        f.Backend.Add(a, plain with { Attachments = [card] });
        var lines = new List<string>();
        using var history = new ConversationViewModel(f.Backend, new ConversationCache(), peek: f.Backend);
        history.Timed += (_, line) => lines.Add(line);
        await history.OpenAsync(a);
        // The helper restarted and has no card for it yet.
        f.Backend.Rows[a.Id][0] = plain;
        f.Backend.Whole[MessageIdentity.Key(plain)] = plain;
        await history.RefreshCommand.ExecuteAsync(null);
        Check(history.Messages.Single().Message.Attachments.Single() == card &&
            lines.Any(line => line.StartsWith("history open", StringComparison.Ordinal) && line.Contains(" cards=1 refresh=True ", StringComparison.Ordinal)));
        // A reaction's copy without the card keeps it too; the helper's own card, when it comes, is the one shown.
        f.Backend.Rows[a.Id][0] = plain with { Reactions = [new("👍", "x")] };
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["m1"])], false, default);
        Check(history.Messages.Single().Message is { Reactions.Count: 1, Attachments: [{ Id: "google-media:link-preview:abc" }] });
        var own = card with { Description = "Fetched again" };
        f.Backend.Rows[a.Id][0] = plain with { Attachments = [own] };
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["m1"])], false, default);
        Check(history.Messages.Single().Message.Attachments.Single() == own);
        Console.WriteLine("PASS A link card a helper made stays through a fresh read and later copies until the helper supplies its own");

        // Never across an edit to the words, for a message taken back, for an attachment that is not a made card, or
        // with link previews off here.
        Check(MadeCards.KeepCard(plain with { Attachments = [card] }, plain with { Text = "Look at this instead " + link }).Attachments.Count == 0);
        Check(MadeCards.KeepCard(plain with { Attachments = [card] }, plain with { IsDeleted = true }).Attachments.Count == 0);
        Check(MadeCards.KeepCard(plain with { Attachments = [card with { Id = "instagram-media:share" }] }, plain).Attachments.Count == 0);
        Check(MadeCards.KeepCard(plain with { Attachments = [card with { Link = "https://elsewhere.test/" }] }, plain).Attachments.Count == 0);
        Check(MadeCards.KeepCard(plain with { Attachments = [card] }, plain).Attachments.Single() == card);
        f.Backend.Rows[a.Id][0] = plain;
        using (var off = new ConversationViewModel(f.Backend, new ConversationCache(), peek: f.Backend) { LinkPreviewsEnabled = false })
        {
            await off.OpenAsync(a);
            f.Backend.Rows[a.Id][0] = plain with { Attachments = [card] };
            await off.RefreshCommand.ExecuteAsync(null);
            f.Backend.Rows[a.Id][0] = plain;
            await off.RefreshCommand.ExecuteAsync(null);
            Check(off.Messages.Single().Message.Attachments.Count == 0);
        }
        Console.WriteLine("PASS A made card is never kept across an edit, for a message taken back, for another attachment, or with link previews off");
    }

    // A reply must not draw "Earlier message isn't loaded" while the service holds the message it quotes. It is asked
    // of memory before the row is drawn, so the quote is drawn once, as itself.
    private static async Task QuotesFromMemoryAsync()
    {
        var f = new Fixture();
        f.Backend.PageSize = 3;
        var a = Chat("messenger:quote-a", "Messenger");
        var quoted = Message(a.Id, "q", 1) with { Text = "The quoted words" };
        var reply = Message(a.Id, "r", 5) with { ReplyToId = "q", Text = "The reply" };
        f.Backend.Add(a, quoted, Message(a.Id, "f2", 2), Message(a.Id, "f3", 3), Message(a.Id, "f4", 4), reply);
        f.Backend.Whole[MessageIdentity.Key(quoted)] = quoted;
        var lines = new List<string>();
        using var history = new ConversationViewModel(f.Backend, new ConversationCache(), peek: f.Backend);
        history.Timed += (_, line) => lines.Add(line);
        await history.OpenAsync(a);
        Check(history.Messages[^1] is { Reply: "The quoted words", ReplyAuthor: "Synthetic" } && !history.Messages.Any(m => m.Message.Id == "q") &&
            lines.Count(line => line.StartsWith("history quotes ", StringComparison.Ordinal)) == 1 &&
            lines.Any(line => line.StartsWith("history quotes asked=1 found=1 left=0 ms=", StringComparison.Ordinal)));
        Console.WriteLine("PASS A quote of a message the service holds is drawn as itself the first time, without loading it as a row");

        // One the service holds only in part, or without a way to ask, keeps its words.
        f.Backend.Whole.Clear();
        f.Backend.Partial[MessageIdentity.Key(quoted)] = quoted with { Text = "sent a photo" };
        using (var partial = new ConversationViewModel(f.Backend, new ConversationCache(), peek: f.Backend))
        {
            await partial.OpenAsync(a);
            Check(partial.Messages[^1].Reply.StartsWith("Earlier message isn", StringComparison.Ordinal));
        }
        using (var none = new ConversationViewModel(f.Backend, new ConversationCache()))
        {
            await none.OpenAsync(a);
            Check(none.Messages[^1].Reply.StartsWith("Earlier message isn", StringComparison.Ordinal));
        }
        Console.WriteLine("PASS A quote the service holds only in part, or cannot be asked for, keeps its words");
    }

    // The quotes kept are bounded; passing the bound must not let go of every one, or the quotes already drawn in the
    // open conversation go back to "Earlier message isn't loaded" while the next drawing asks for only a few again.
    private static async Task QuotesKeptPastCapAsync()
    {
        var f = new Fixture();
        f.Backend.PageSize = 600;
        var chat = Chat("messenger:quote-many", "Messenger");
        var replies = Enumerable.Range(0, 500).Select(i => Message(chat.Id, "r" + i, 1000 + i) with { ReplyToId = "q" + i, Text = "Reply " + i }).ToArray();
        f.Backend.Add(chat, replies);
        for (var i = 0; i < replies.Length; i++)
        {
            var quoted = Message(chat.Id, "q" + i, i) with { Text = "Quoted " + i };
            f.Backend.Whole[MessageIdentity.Key(quoted)] = quoted;
        }
        using var history = new ConversationViewModel(f.Backend, new ConversationCache(), peek: f.Backend);
        await history.OpenAsync(chat);
        // Every reply drawn: the held rows below the newest are drawn a page at a time.
        for (var load = 0; load < 20 && history.Messages.Count < replies.Length; load++) await history.LoadOlderCommand.ExecuteAsync(null);
        int Drawn() => history.Messages.Count(row => row.Reply.StartsWith("Quoted ", StringComparison.Ordinal));
        var drawn = Drawn();
        for (var drawing = 0; drawing < 30 && drawn < replies.Length; drawing++)
        {
            await history.RefreshCommand.ExecuteAsync(null);
            var now = Drawn();
            Check(now > drawn);
            drawn = now;
        }
        Check(drawn == replies.Length);
        Console.WriteLine("PASS Quotes past the bound let go of others first, never the ones the open conversation draws");

        // More replies than the bound: the quotes kept stay within it, the newest replies are the ones drawn as
        // themselves, and once those are drawn a drawing asks for nothing more.
        var many = new Fixture();
        many.Backend.PageSize = 800;
        var longer = Chat("messenger:quote-more", "Messenger");
        var more = Enumerable.Range(0, 700).Select(i => Message(longer.Id, "r" + i, 1000 + i) with { ReplyToId = "q" + i, Text = "Reply " + i }).ToArray();
        many.Backend.Add(longer, more);
        for (var i = 0; i < more.Length; i++)
        {
            var quoted = Message(longer.Id, "q" + i, i) with { Text = "Quoted " + i };
            many.Backend.Whole[MessageIdentity.Key(quoted)] = quoted;
        }
        var lines = new List<string>();
        using var full = new ConversationViewModel(many.Backend, new ConversationCache(), peek: many.Backend);
        full.Timed += (_, line) => lines.Add(line);
        await full.OpenAsync(longer);
        for (var load = 0; load < 20 && full.Messages.Count < more.Length; load++) await full.LoadOlderCommand.ExecuteAsync(null);
        int Quoted() => full.Messages.Count(row => row.Reply.StartsWith("Quoted ", StringComparison.Ordinal));
        for (var drawing = 0; drawing < 40; drawing++)
        {
            lines.Clear();
            await full.RefreshCommand.ExecuteAsync(null);
            Check(Quoted() <= 500);
            if (!lines.Any(line => line.StartsWith("history quotes ", StringComparison.Ordinal))) break;
        }
        Check(Quoted() == 500 && full.Messages.Where(row => row.Message.ReplyToId is not null).TakeLast(500).All(row => row.Reply.StartsWith("Quoted ", StringComparison.Ordinal)));
        lines.Clear();
        await full.RefreshCommand.ExecuteAsync(null);
        Check(Quoted() == 500 && !lines.Any(line => line.StartsWith("history quotes ", StringComparison.Ordinal)));
        Console.WriteLine("PASS Quotes kept stay within the bound past 500 replies, the newest replies' quotes kept, and nothing is asked again once they are drawn");
    }

    // An opening asks its read before it draws anything, so a check of what is drawn before the read answers waits
    // for the read to be asked and those rows to be drawn.
    private static Task UntilDrawn(Func<bool> condition) => Until(() => Holds(condition));
    // A history still being drawn on another thread can be mid-change, or not hold the rows a condition indexes yet.
    private static bool Holds(Func<bool> condition)
    {
        try { return condition(); }
        catch (Exception failure) when (failure is InvalidOperationException or ArgumentOutOfRangeException or IndexOutOfRangeException) { return false; }
    }
    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Kept history assertion failed at KeptHistoryChecks.cs:{line}"); }
    private static ChatSummary Chat(string id, string network) => new(id, network, "Synthetic person", network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Synthetic person")], 1);
    private static ChatMessage Message(string chat, string id, int minute) => new(id, chat, "sender", "Synthetic", At.AddMinutes(minute),
        At.AddMinutes(minute).UtcTicks.ToString("D19"), "Synthetic " + id, "text", false, false, false, null, null, [], [],
        new(null, null, null, null, new Dictionary<string, bool?>()));

    private sealed class Fixture
    {
        public readonly Backend Backend = new();
    }
    private sealed class Tokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile"); }
    private sealed class Backend : IChatReader, IMessageSender, IMessagePeek
    {
        public readonly List<ChatSummary> Chats = [];
        public readonly Dictionary<string, List<ChatMessage>> Rows = [];
        // What the service holds in memory: whole copies, and partial ones only PeekAsync gives (an Instagram glimpse).
        public readonly Dictionary<string, ChatMessage> Whole = [], Partial = [];
        public int PageSize = 20, HistoryReads, Resolves;
        public void Add(ChatSummary chat, params ChatMessage[] rows)
        {
            Chats.Add(chat);
            Rows[chat.Id] = [.. rows];
            foreach (var row in rows) Whole[MessageIdentity.Key(row)] = row;
        }
        // A message that arrives: in the service's history and, whole, in its memory.
        public void Arrive(ChatMessage message) { Rows[message.ChatId].Add(message); Whole[MessageIdentity.Key(message)] = message; }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            HistoryReads++;
            var offset = olderThan is null ? 0 : int.Parse(olderThan);
            var rows = Rows[chatId].OrderByDescending(m => m.Timestamp).ToArray();
            var page = rows.Skip(offset).Take(PageSize).ToArray();
            var more = rows.Length > offset + page.Length;
            return new(page, more, more ? (offset + page.Length).ToString() : null, null);
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            Resolves++;
            return Task.FromResult(Rows[chatId].Single(m => m.Id == messageId));
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Whole.GetValueOrDefault(MessageIdentity.Key(chatId, messageId)) ?? Partial.GetValueOrDefault(MessageIdentity.Key(chatId, messageId)));
        public ValueTask<ChatMessage?> PeekWholeAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Whole.GetValueOrDefault(MessageIdentity.Key(chatId, messageId)));
        // As the router answers: Instagram alone keeps copies in part.
        public bool HoldsPartialCopies(string chatId) => chatId.StartsWith("instagram:", StringComparison.Ordinal);
    }
}
