using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Keyboard navigation's pure parts and the counts it shares with the tray: the next unread conversation, the recent
// conversations Ctrl+Tab goes through, and the unread counts per service in the Services menu.
internal static class NavigationChecks
{
    public static async Task RunAsync()
    {
        NextUnread();
        ConsoleKey();
        Recent();
        HistoryTrail();
        await UnreadCountsAsync();
        await UnreadCapAsync();
    }

    private static void NextUnread()
    {
        // In list order: read, unread, muted-unread, marked unread, read, unread. Muted rows count, so
        // the muted flag is not an input at all.
        (string Id, int Unread, bool MarkedUnread)[] rows =
        [
            ("a", 0, false), ("b", 2, false), ("c", 5, false), ("d", 0, true), ("e", 0, false), ("f", 1, false),
        ];
        Check(UnreadNavigation.Next(rows, "b", 1) == "c" && UnreadNavigation.Next(rows, "c", 1) == "d");
        Check(UnreadNavigation.Next(rows, "d", -1) == "c" && UnreadNavigation.Next(rows, "c", -1) == "b");
        Check(UnreadNavigation.Next(rows, "e", 1) == "f" && UnreadNavigation.Next(rows, "e", -1) == "d");
        Console.WriteLine("PASS Navigation: next and previous unread from the middle skip read rows and include muted and marked unread");
        Check(UnreadNavigation.Next(rows, null, 1) == "b" && UnreadNavigation.Next(rows, null, -1) == "f");
        Check(UnreadNavigation.Next(rows, "gone", 1) == "b");
        Console.WriteLine("PASS Navigation: with nothing selected, down finds the first unread and up the last");
        Check(UnreadNavigation.Next(rows, "f", 1) is null && UnreadNavigation.Next(rows, "b", -1) is null && UnreadNavigation.Next(rows, "a", -1) is null);
        Check(UnreadNavigation.Next([], null, 1) is null && UnreadNavigation.Next(rows, "b", 0) is null);
        Console.WriteLine("PASS Navigation: no wrap; nothing further at either end");
        // The current row is never the answer, even when it is the only unread one.
        (string, int, bool)[] one = [("x", 0, false), ("y", 3, false), ("z", 0, false)];
        Check(UnreadNavigation.Next(one, "y", 1) is null && UnreadNavigation.Next(one, "y", -1) is null && UnreadNavigation.Next(one, "x", 1) == "y");
        Console.WriteLine("PASS Navigation: never returns the current row");
    }

    // Ctrl+` (the chat console): the key left of 1 by its scan code on any layout, by virtual key only when no scan
    // code came with it; never VK_OEM_3 on another physical key (German Ö, UK '), never without Ctrl, never with Alt.
    private static void ConsoleKey()
    {
        const int grave = 0xC0, tab = 0x09, letterF = 0x46, germanCircumflex = 0xDC;
        const uint graveScan = 0x29, tabScan = 0x0F, fScan = 0x21, otherScan = 0x2B;
        Check(ConsoleShortcut.Matches(grave, graveScan, control: true, alt: false));
        Check(ConsoleShortcut.Matches(germanCircumflex, graveScan, control: true, alt: false));
        Check(ConsoleShortcut.Matches(grave, 0, control: true, alt: false));
        Check(!ConsoleShortcut.Matches(grave, graveScan, control: false, alt: false) && !ConsoleShortcut.Matches(grave, graveScan, control: true, alt: true));
        Check(!ConsoleShortcut.Matches(tab, tabScan, control: true, alt: false) && !ConsoleShortcut.Matches(letterF, fScan, control: true, alt: false) &&
            !ConsoleShortcut.Matches(germanCircumflex, otherScan, control: true, alt: false));
        const uint germanOScan = 0x27;
        Check(!ConsoleShortcut.Matches(grave, germanOScan, control: true, alt: false));
        Console.WriteLine("PASS Navigation: Ctrl+` is the key left of 1 by scan code (virtual key only without one), with Ctrl and without Alt");
    }

    private static void HistoryTrail()
    {
        var history = new ConversationNavigation();
        bool Available(string _) => true;
        Check(history.Current is null && history.Move(-1, Available) is null && history.Move(1, Available) is null);
        history.Visit("a"); history.Visit("b"); history.Visit("c"); history.Visit("c"); history.Visit("");
        Check(history.Visits.SequenceEqual(["a", "b", "c"]) && history.Peek(1, Available) is null);
        var back = history.Move(-1, Available)!;
        Check(back.ChatId == "b" && history.Current == "b");
        history.Visit("b"); // ActiveChatChanged during replay must preserve the forward trail.
        Check(history.Peek(1, Available) == "c" && history.Move(1, Available)!.ChatId == "c");
        history.Move(-1, Available); history.Visit("d");
        Check(history.Visits.SequenceEqual(["a", "b", "d"]) && history.Peek(1, Available) is null);
        Console.WriteLine("PASS Navigation history: no duplicate current visit, replay preserves forward, new open truncates forward");
        var unavailable = history.Move(-1, id => id != "b")!;
        Check(unavailable.ChatId == "a" && history.Move(-1, Available) is null && history.Move(0, Available) is null);
        history.RollBack(unavailable);
        Check(history.Current == "d");
        back = history.Move(-1, Available)!; history.Visit("e"); history.RollBack(back);
        Check(history.Current == "e" && history.Visits.SequenceEqual(["a", "b", "e"]));
        Console.WriteLine("PASS Navigation history: unavailable targets skipped without wrapping; failed opens roll back without undoing a newer click");
        var bounded = new ConversationNavigation(3);
        foreach (var id in new[] { "a", "b", "c", "d" }) bounded.Visit(id);
        Check(bounded.Visits.SequenceEqual(["b", "c", "d"]));
        bounded.Clear();
        Check(bounded.Current is null && bounded.Visits.Count == 0 && bounded.Peek(-1, Available) is null);
        Console.WriteLine("PASS Navigation history: bounded memory and account reset");
    }

    private static void Recent()
    {
        var recent = new RecentConversations();
        recent.Visit("a"); recent.Visit("b"); recent.Visit("c");
        Check(recent.Order.SequenceEqual(["c", "b", "a"]));
        recent.Visit("a");
        Check(recent.Order.SequenceEqual(["a", "c", "b"]));
        recent.Visit(""); recent.Forget("c");
        Check(recent.Order.SequenceEqual(["a", "b"]));
        Console.WriteLine("PASS Recent: newest first, a revisit moves to the front once, forgetting removes");
        for (var i = 0; i < 15; i++) recent.Visit("chat" + i);
        Check(recent.Order.Count == 10 && recent.Order[0] == "chat14" && recent.Order[^1] == "chat5");
        var small = new RecentConversations(3);
        foreach (var id in new[] { "p", "q", "r", "s" }) small.Visit(id);
        Check(small.Order.SequenceEqual(["s", "r", "q"]));
        Console.WriteLine("PASS Recent: capped at ten by default, the oldest dropped");
        var listed = new HashSet<string> { "chat14", "chat12", "chat9" };
        Check(recent.Available(listed.Contains).SequenceEqual(["chat14", "chat12", "chat9"]));
        Check(recent.Available(_ => false).Count == 0);
        Console.WriteLine("PASS Recent: only conversations still listed are offered, in order");
        // Ctrl+Tab three times over two conversations: 0 → 1 → 0 → 1.
        var index = 0;
        for (var tab = 0; tab < 3; tab++) index = RecentConversations.Step(2, index, 1);
        Check(index == 1);
        Check(RecentConversations.Step(2, 1, 1) == 0 && RecentConversations.Step(4, 0, -1) == 3 && RecentConversations.Step(4, 3, 1) == 0);
        Check(RecentConversations.Step(4, 1, -1) == 0 && RecentConversations.Step(0, 0, 1) == 0);
        Console.WriteLine("PASS Recent: Tab and Shift+Tab step one row and wrap at both ends");

        // The switcher's strip, as Alt+Tab: every tile up to seven when there is room, fewer in a narrow window, never
        // none.
        Check(RecentSwitcherStrip.Visible(0, 2000) == 0 && RecentSwitcherStrip.Visible(4, 2000) == 4 && RecentSwitcherStrip.Visible(10, 2000) == 7);
        Check(RecentSwitcherStrip.Visible(10, double.PositiveInfinity) == 7 && RecentSwitcherStrip.Visible(8, 400) == 3 && RecentSwitcherStrip.Visible(8, 50) == 1);
        // The width is the tiles shown plus the gaps between them and the card's padding, and exactly fits the room it
        // was given.
        Check(RecentSwitcherStrip.Width(1) == RecentSwitcherStrip.TileWidth + 2 * (RecentSwitcherStrip.Inset + RecentSwitcherStrip.Stroke));
        Check(RecentSwitcherStrip.Width(3) == 3 * RecentSwitcherStrip.TileWidth + 2 * RecentSwitcherStrip.Spacing + 2 * (RecentSwitcherStrip.Inset + RecentSwitcherStrip.Stroke));
        foreach (var room in new[] { 200d, 400d, 640d, 900d })
        {
            var visible = RecentSwitcherStrip.Visible(10, room);
            Check(visible == 1 || RecentSwitcherStrip.Width(visible) <= room);
            Check(visible == RecentSwitcherStrip.MaxVisible || RecentSwitcherStrip.Width(visible + 1) > room);
        }
        Console.WriteLine("PASS Recent: the switcher shows every tile up to seven, fewer when the window is narrow, and fits the room it has");
        // Scrolling: unchanged while the framed tile is in view, just far enough when it is not, back to the start on a
        // wrap.
        Check(RecentSwitcherStrip.FirstVisible(1, 0, 3, 8) == 0 && RecentSwitcherStrip.FirstVisible(3, 0, 3, 8) == 1 && RecentSwitcherStrip.FirstVisible(7, 1, 3, 8) == 5);
        Check(RecentSwitcherStrip.FirstVisible(0, 5, 3, 8) == 0 && RecentSwitcherStrip.FirstVisible(4, 5, 3, 8) == 4 && RecentSwitcherStrip.FirstVisible(6, 5, 3, 8) == 5);
        Check(RecentSwitcherStrip.FirstVisible(2, 0, 4, 4) == 0 && RecentSwitcherStrip.FirstVisible(0, 9, 3, 8) == 0 && RecentSwitcherStrip.FirstVisible(-1, 9, 3, 8) == 5);
        Check(RecentSwitcherStrip.Offset(0) == 0 && RecentSwitcherStrip.Offset(2) == 2 * (RecentSwitcherStrip.TileWidth + RecentSwitcherStrip.Spacing));
        // Every step of a full Tab round over eight tiles keeps the framed tile in view.
        var first = 0;
        for (int tab = 0, at = 0; tab < 16; tab++)
        {
            at = RecentConversations.Step(8, at, 1);
            first = RecentSwitcherStrip.FirstVisible(at, first, 3, 8);
            Check(at >= first && at < first + 3 && first >= 0 && first <= 5);
        }
        Console.WriteLine("PASS Recent: the switcher's strip keeps the framed tile in view, moving no further than it must");
    }

    private static readonly DateTimeOffset Now = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
    private static ChatSummary Chat(string id, string account, string network, int unread, int minutesAgo) =>
        new(id, account, id, network, "single", Now.AddMinutes(-minutesAgo), unread, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new(id + ":person", "Synthetic person", IsSelf: false)], 1);

    // Messenger: two unread, one muted unread, and one merged with a Google Messages conversation (unread on its
    // Messenger half only). Instagram one, two Voice accounts one each. Google Messages: archived, spam and read rows.
    private static async Task UnreadCountsAsync()
    {
        var state = new PrivateState(new Store(), new ProfileTokens());
        var merges = new MergedConversations(state);
        var reader = new Reader
        {
            Chats =
            [
                Chat("ms:one", "m", "Messenger", 2, 1), Chat("ms:two", "m", "Messenger", 1, 5), Chat("ms:muted", "m", "Messenger", 4, 2) with { IsMuted = true },
                Chat("ig:one", "i", "Instagram", 1, 3),
                Chat("gv:one", "v1", "Google Voice", 1, 4), Chat("gv:two", "v2", "Google Voice", 1, 6),
                Chat("ms:linked", "m", "Messenger", 3, 7), Chat("gm:linked", "g", "Google Messages", 0, 8),
                Chat("gm:archived", "g", "Google Messages", 2, 9) with { IsArchived = true },
                Chat("gm:spam", "g", "Google Messages", 1, 10) with { IsSpam = true },
                Chat("gm:read", "g", "Google Messages", 0, 11),
            ],
        };
        var merged = await merges.MergeAsync("Linked person", [reader.Chats[6], reader.Chats[7]]);
        using var model = new ChatListViewModel(new InboxState(reader, state, merges), merges: merges);
        model.SetAccounts([new("m", "Messenger", "Me", "connected", "b", "cloud"), new("i", "Instagram", "Me", "connected", "b", "cloud"),
            new("v1", "Google Voice", "First", "connected", "v", "local"), new("v2", "Google Voice", "Second", "connected", "v", "local"),
            new("g", "Google Messages", "Phone", "connected", "b", "cloud")]);
        var changed = 0;
        model.Inbox.UnreadChatsChanged += (_, _) => changed++;
        await model.RefreshCommand.ExecuteAsync(null);
        ChatFilter Network(string name) => model.Filters.Single(f => f.Network == name);
        ChatFilter Account(string id) => model.Filters.Single(f => f.AccountId == id);
        int Unread(ChatFilter filter) => model.Inbox.UnreadCountFor(filter.AccountId, filter.Network);

        // The badge: ms:one, ms:two, ms:muted, ig:one, gv:one, gv:two, the merged row and gm:archived; not gm:spam
        // (muted and archived count).
        Check(model.Inbox.UnreadChatCount == 8 && changed >= 1);
        Check(Unread(Network("Messenger")) == 4);
        Check(Unread(Network("Instagram")) == 1);
        Check(Unread(Account("v1")) == 1 && Unread(Account("v2")) == 1 && Unread(Network("Google Voice")) == 2);
        Check(Unread(Network("Google Messages")) == 1);
        Check(Unread(model.Filters[0]) == model.Inbox.UnreadChatCount);
        Console.WriteLine("PASS Unread counts: per service by the badge's test, a merged conversation's members under their own service");

        var ids = model.Inbox.UnreadChats.Select(c => c.Id).ToArray();
        Check(ids.SequenceEqual(["ms:one", "ms:muted", "ig:one", "gv:one", "ms:two", "gv:two", merged, "gm:archived"]));
        Check(model.Inbox.UnreadChats.Count == Math.Min(model.Inbox.UnreadChatCount, 10));
        Check(!ids.Intersect(["gm:spam", "gm:read", "ms:linked", "gm:linked"]).Any());
        Console.WriteLine("PASS Unread list: newest first, the badge's rows exactly, muted and archived ones included, no spam or merged member");

        // Muting the merged row, or one conversation, leaves every count as it was, and raises no change.
        var before = changed;
        await merges.SetAsync(merged, group => group with { Muted = true });
        model.Inbox.Publish();
        Check(model.Inbox.UnreadChatCount == 8 && Unread(Network("Messenger")) == 4 && model.Inbox.UnreadChats.Any(c => c.Id == merged));
        model.Inbox.ApplyLocalSetting("ms:one", ChatSetting.Muted, true);
        Check(model.Inbox.UnreadChatCount == 8 && changed == before && model.Inbox.UnreadChats.Any(c => c.Id == "ms:one"));
        Console.WriteLine("PASS Unread list: muting a merged row or one conversation changes no count");
    }

    private static async Task UnreadCapAsync()
    {
        var reader = new Reader { Chats = [.. Enumerable.Range(0, 14).Select(i => Chat($"gm:{i:00}", "g", "Google Messages", 1, i))] };
        using var model = new ChatListViewModel(new InboxState(reader));
        await model.RefreshCommand.ExecuteAsync(null);
        Check(model.Inbox.UnreadChatCount == 14 && model.Inbox.UnreadChats.Count == 10 && model.Inbox.UnreadChats.Count == Math.Min(model.Inbox.UnreadChatCount, 10));
        Check(model.Inbox.UnreadChats.Select(c => c.Id).SequenceEqual(Enumerable.Range(0, 10).Select(i => $"gm:{i:00}")));
        Check(model.Inbox.UnreadCountFor(null, "Google Messages") == 14);
        Console.WriteLine("PASS Unread list: capped at ten, newest first, while the count stays whole");
        // The oldest becomes the newest: the count is the same, but the ten listed are not, and the tray must hear of
        // it.
        var changed = 0;
        model.Inbox.UnreadChatsChanged += (_, _) => changed++;
        reader.Chats = [.. reader.Chats.Select(c => c.Id == "gm:13" ? c with { LastActivity = Now.AddMinutes(1) } : c)];
        await model.RefreshCommand.ExecuteAsync(null);
        Check(model.Inbox.UnreadChatCount == 14 && changed >= 1 && model.Inbox.UnreadChats[0].Id == "gm:13" && model.Inbox.UnreadChats.All(c => c.Id != "gm:09"));
        Console.WriteLine("PASS Unread list: a conversation taking another's place with the count unchanged raises the change");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Navigation assertion failed at NavigationChecks.cs:{line}"); }

    private sealed class Reader : IChatReader
    {
        public ChatSummary[] Chats = [];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
    private sealed class ProfileTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile");
    }
    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.GetValueOrDefault(key)); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (values) values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (values) values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()); }
    }
}
