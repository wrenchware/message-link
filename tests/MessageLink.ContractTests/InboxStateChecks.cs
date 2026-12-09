using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The inbox's own rules, driven through InboxState with rows and a clock and no view model: the mute clock, a merged
// conversation's mute running out, unread and the tray's list, and the pinned list with its saved order.
internal static class InboxStateChecks
{
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await MuteClockAsync();
        await MergedMuteLapseAsync();
        await UnreadAsync();
        await PinnedAsync();
        await MergedRowsAsync();
        await FindLoadedAsync();
    }

    // What a shown row stands for, as the window's list asks it once per row: a merge's members are shown only through its row, a filter matches the
    // row by any member, an event naming a member is about the row, and the row's draft line is a member's draft unless any of it is open.
    private static async Task MergedRowsAsync()
    {
        var state = new PrivateState(new MemoryState(), new FakeTokens("synthetic-credential"));
        var merges = new MergedConversations(state);
        var a = Person("gm:a", "Google Messages"); var b = Person("ms:b", "Messenger");
        var plain = Chat("plain", 5);
        var reader = new Reader([a, b, plain]);
        var merged = await merges.MergeAsync("Synthetic person", [a, b]);
        var drafts = new ComposerDrafts();
        using var inbox = new InboxState(reader, state, merges, drafts: drafts);
        await inbox.RefreshAsync(announce: false);
        var snapshot = inbox.Snapshot;
        var row = Row(inbox, merged);
        Check(snapshot.ShownThroughParent(Row(inbox, "gm:a")) && snapshot.ShownThroughParent(Row(inbox, "ms:b")), "a merge's members are shown through its row");
        Check(!snapshot.ShownThroughParent(row) && !snapshot.ShownThroughParent(Row(inbox, "plain")), "the merged row and a plain one are listed on their own");
        bool Messenger(ChatSummary chat) => chat.Network == "Messenger";
        Check(inbox.Matches(row, Messenger) && !inbox.Matches(Row(inbox, "plain"), Messenger) && !inbox.Matches(row, chat => chat.Id == merged),
            "a filter matches a merged row by any member, never by the merged row itself");
        Check(inbox.Matches(Row(inbox, "plain"), chat => chat.Id == "plain"), "any other row by itself");
        Check(inbox.ShownAs("ms:b") == merged && inbox.ShownAs("plain") == "plain", "a member is shown as its merge");
        Check(InboxState.StandsFor(row, "ms:b") && InboxState.StandsFor(row, merged) && !InboxState.StandsFor(row, "plain") &&
            InboxState.StandsFor(Row(inbox, "plain"), "plain"), "an event naming a member is about its merged row");

        var profile = (await state.ProfileAsync())!;
        await state.WriteAsync(profile, "draft", "ms:b", new Draft("Draft in B", null, null));
        await state.WriteAsync(profile, "draft", "plain", new Draft("Draft in plain", null, null));
        // Read again: the inbox's refresh read none.
        await drafts.LoadAsync(state, profile, again: true);
        Check(inbox.DraftLine(row) == "Draft in B" && inbox.HasDraft(row), "a merged row shows its member's draft");
        Check(inbox.DraftLine(Row(inbox, "plain")) == "Draft in plain" && inbox.HasDraft(Row(inbox, "plain")), "a plain row shows its own");
        var holder = new object();
        drafts.Holding(holder, "gm:a");
        Check(inbox.DraftLine(row) is null && inbox.HasDraft(row), "no draft line while any member is open, and the Drafts view still lists it");
        drafts.Holding(holder, merged);
        Check(inbox.DraftLine(row) is null && inbox.DraftLine(Row(inbox, "plain")) == "Draft in plain", "nor while the merged row itself is open");
        drafts.Holding(holder, null);
        Check(inbox.DraftLine(row) == "Draft in B", "let go, it shows again");
        Console.WriteLine("PASS Inbox state: a merged row stands for its members, which show only through it, match its filters and carry its draft line");
    }

    private static async Task MuteClockAsync()
    {
        var clock = new Clock(Start);
        var soon = Start.AddHours(1); var later = Start.AddHours(8);
        var reader = new Reader([Chat("timed", 1) with { UnreadCount = 2, IsMuted = true, MutedUntil = soon },
            Chat("later", 2) with { UnreadCount = 1, IsMuted = true, MutedUntil = later }, Chat("always", 3) with { UnreadCount = 1, IsMuted = true }]);
        using var inbox = new InboxState(reader, clock: clock);
        var expiries = new List<DateTimeOffset?>();
        inbox.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(InboxState.NextMuteExpiry)) expiries.Add(inbox.NextMuteExpiry); };
        await inbox.RefreshAsync(announce: false);
        Check(Row(inbox, "timed") is { IsMuted: true, MutedUntil: { } end } && end == soon && inbox.NextMuteExpiry == soon && inbox.UnreadChatCount == 3,
            "a timed mute shows its end, the nearest end is named, and muted conversations count unread");

        // The clock passing the moment is enough: the next publish shows it unmuted, before any timer says so.
        clock.Now = soon.AddSeconds(1);
        inbox.Publish();
        Check(Row(inbox, "timed") is { IsMuted: false, MutedUntil: null } && inbox.NextMuteExpiry == later && Row(inbox, "always").IsMuted,
            "a mute whose moment has come is no mute");
        var expired = new List<string>();
        Check(inbox.ExpireMutes(clock.Now, expired) == 1 && expired.SequenceEqual(["timed"]) && inbox.UnreadChatCount == 3, "ExpireMutes names the ended mute");
        Check(expiries.SequenceEqual([soon, later]), $"the nearest end changed {expiries.Count} times");
        Console.WriteLine("PASS Inbox state: a timed mute ends at its moment by the inbox's clock, and ExpireMutes names it for its saved mute to be cleared");

        // A moment the timer passes runs ahead of a clock that lags it: a later publish does not bring the mute back.
        var behind = new Clock(Start);
        using var lagging = new InboxState(new Reader([Chat("timed", 1) with { IsMuted = true, MutedUntil = soon }]), clock: behind);
        await lagging.RefreshAsync(announce: false);
        Check(lagging.ExpireMutes(soon.AddSeconds(1)) == 1 && !Row(lagging, "timed").IsMuted, "the timer's moment ends it");
        lagging.ApplyLocalSetting("timed", ChatSetting.Pinned, true);
        Check(Row(lagging, "timed") is { IsMuted: false, IsPinned: true }, "a later publish with the clock behind keeps it ended");
        // Muted from here without a moment is muted until turned off.
        lagging.ApplyMute("timed", true, later);
        Check(Row(lagging, "timed") is { IsMuted: true, MutedUntil: { } set } && set == later, "a timed mute set here");
        lagging.ApplyLocalSetting("timed", ChatSetting.Muted, true);
        Check(Row(lagging, "timed") is { IsMuted: true, MutedUntil: null } && lagging.NextMuteExpiry is null, "a mute without a moment clears the end");
        Console.WriteLine("PASS Inbox state: a mute the timer ended stays ended while the clock lags, and a mute set without a moment has no end");
    }

    private static async Task MergedMuteLapseAsync()
    {
        var clock = new Clock(Start);
        var state = new PrivateState(new MemoryState(), new FakeTokens("synthetic-credential"));
        var merges = new MergedConversations(state, clock: clock);
        var reader = new Reader([Person("gm:a", "Google Messages") with { UnreadCount = 1 }, Person("ms:b", "Messenger") with { UnreadCount = 1 }]);
        var merged = await merges.MergeAsync("Synthetic person", reader.Chats);
        var until = Start.AddHours(1);
        await merges.SetMutedAsync(merged, true, until);
        using var inbox = new InboxState(reader, state, merges, clock: clock);
        var lapsed = new List<string>();
        inbox.MergedMutesLapsed += (_, ids) => lapsed.AddRange(ids);
        await inbox.RefreshAsync(announce: false);
        Check(Row(inbox, merged) is { IsMuted: true, MutedUntil: { } shown } && shown == until && inbox.NextMuteExpiry == until && lapsed.Count == 0,
            "a merged conversation carries its group's end onto its row");
        Check(inbox.UnreadChatCount == 1 && inbox.UnreadChats.Single().Id == merged, "its members count once, through its row");

        clock.Now = until.AddSeconds(1);
        Check(inbox.ExpireMutes(clock.Now) == 1, "ExpireMutes counts the merged row");
        Check(lapsed.SequenceEqual([merged]) && Row(inbox, merged) is { IsMuted: false, MutedUntil: null } && inbox.NextMuteExpiry is null,
            "the publish reports the group whose mute ran out");
        // Raised at each publish until the group is settled, then not again.
        lapsed.Clear();
        inbox.Publish();
        Check(lapsed.SequenceEqual([merged]), "reported again while the group still says muted");
        await merges.SetAsync(merged, group => group);
        lapsed.Clear();
        inbox.Publish();
        Check(lapsed.Count == 0 && merges.Find(merged) is { Muted: false, MutedUntil: null }, "settled, it is reported no more");
        Console.WriteLine("PASS Inbox state: a merged conversation's timed mute runs out by the clock, is reported until its group is settled, and counts once");
    }

    private static async Task UnreadAsync()
    {
        IEnumerable<ChatSummary> Rows()
        {
            for (var i = 0; i < 12; i++) yield return Chat($"g{i:00}", i) with { UnreadCount = 1, AccountId = "g1", Network = "Google Messages" };
            yield return Chat("archived", 20) with { UnreadCount = 1, IsArchived = true, Network = "Messenger" };
            yield return Chat("spam", 21) with { UnreadCount = 1, IsSpam = true, Network = "Messenger" };
            yield return Chat("read", 22) with { Network = "Messenger" };
        }
        using var inbox = new InboxState(new Reader([.. Rows()]));
        var changes = 0;
        inbox.UnreadChatsChanged += (_, _) => changes++;
        await inbox.RefreshAsync(announce: false);
        Check(inbox.UnreadChatCount == 13 && changes == 1, $"archived counts, spam does not: {inbox.UnreadChatCount}");
        Check(inbox.UnreadChats.Select(c => c.Id).SequenceEqual(["archived", "g11", "g10", "g09", "g08", "g07", "g06", "g05", "g04", "g03"]),
            "the tray lists the ten newest");
        Check(inbox.UnreadCountFor(null, "Messenger") == 1 && inbox.UnreadCountFor("g1", null) == 12 && inbox.UnreadCountFor(null, null) == 13, "per service and account");

        // A read in flight shows the row read at once, and a cancelled one puts it back.
        var newest = Row(inbox, "archived");
        var attempt = inbox.ApplyPendingRead(newest.Id, newest.LastActivity);
        Check(attempt != 0 && inbox.UnreadChatCount == 12 && !inbox.UnreadChats.Any(c => c.Id == "archived") && changes == 2, "a pending read is shown read");
        inbox.CancelPendingRead(newest.Id, newest.LastActivity, attempt);
        Check(inbox.UnreadChatCount == 13 && inbox.UnreadChats[0].Id == "archived" && changes == 3, "a cancelled read is unread again");
        // A publish that changes nothing the tray shows says nothing.
        inbox.Publish();
        Check(changes == 3, "no change, no event");
        Console.WriteLine("PASS Inbox state: unread counts archived and muted, leaves out spam, lists the ten newest, and follows reads in flight");
    }

    private static async Task PinnedAsync()
    {
        var state = new PrivateState(new MemoryState(), new FakeTokens("synthetic-credential"));
        Reader Rows() => new([Chat("a", 1) with { IsPinned = true }, Chat("b", 2) with { IsPinned = true }, Chat("c", 3),
            Chat("d", 4) with { IsPinned = true, IsArchived = true }]);
        using var inbox = new InboxState(Rows(), state);
        var changes = 0;
        inbox.PinnedChatsChanged += (_, _) => changes++;
        await inbox.RefreshAsync(announce: false);
        Check(Ids(inbox.PinnedChats).SequenceEqual(["b", "a"]) && changes == 1, "with no saved order, newest first; an archived pin is not listed");
        Check(Ids(inbox.InboxChats).Order(StringComparer.Ordinal).SequenceEqual(["a", "b", "c"]), "the inbox's conversations leave out archived ones");

        Check(inbox.MovePinnedChat("a", "b", after: false) && Ids(inbox.PinnedChats).SequenceEqual(["a", "b"]) && changes == 2, "moved before");
        Check(!inbox.MovePinnedChat("c", "a", after: false), "only a pinned conversation moves");
        inbox.ApplyLocalSetting("c", ChatSetting.Pinned, true);
        Check(Ids(inbox.PinnedChats).SequenceEqual(["c", "a", "b"]) && inbox.PinnedOrderIds.SequenceEqual(["c", "a", "b"]) && changes == 3, "a new pin goes first");
        inbox.ApplySnooze("c", Start.AddHours(1));
        Check(changes == 3, "a change that leaves the pinned list alone says nothing");

        // The order is saved: an inbox read again from the same state lists the pins the same way.
        await Until(async () => (await ReadOrder(state)).SequenceEqual(["c", "a", "b"]));
        using var again = new InboxState(Rows() with { Extra = [Chat("c", 3) with { IsPinned = true }] }, state);
        await again.RefreshAsync(announce: false);
        Check(Ids(again.PinnedChats).SequenceEqual(["c", "a", "b"]), "the saved order is read back");
        Check(await again.ForgetPinnedAsync(id => id == "a") == 1 && again.PinnedOrderIds.SequenceEqual(["c", "b"]), "a forgotten pin leaves the saved order");
        Console.WriteLine("PASS Inbox state: the pinned list follows the saved order, new pins go first, moves are saved, and it is announced only when it changes");
    }

    private static async Task FindLoadedAsync()
    {
        var state = new PrivateState(new MemoryState(), new FakeTokens("synthetic-credential"));
        var merges = new MergedConversations(state);
        var readHere = new ReadHereMarks(state);
        var a = Person("gm:a", "Google Messages"); var b = Person("ms:b", "Messenger");
        var archived = Chat("archived", 5) with { IsArchived = true };
        var unreadAtService = Chat("private-read", 10) with { UnreadCount = 2 };
        await readHere.EnsureLoadedAsync();
        readHere.Mark(unreadAtService.Id, unreadAtService.LastActivity!.Value);
        await readHere.LastSave;
        var merged = await merges.MergeAsync("Synthetic person", [a, b]);
        using var inbox = new InboxState(new Reader([a, b, archived, unreadAtService]), state, merges, readHere: readHere);
        Check(inbox.FindLoaded(merged) is null && inbox.FindLoaded("archived") is null, "nothing is found before the inbox has loaded");
        await inbox.RefreshAsync(announce: false);
        Check(inbox.FindLoaded(merged)?.Id == merged, "a merged conversation is found by its merged id");
        Check(inbox.FindLoaded("gm:a")?.Id == "gm:a", "a member conversation is found by its own id");
        Check(inbox.FindLoaded("archived")?.IsArchived == true, "an archived conversation is found regardless of view scope");
        Check(inbox.FindLoaded("missing") is null, "an unknown conversation returns null");
        // Plain rows returned by FindLoaded keep the service's own counts, so passing them back to Include does not
        // make readHere.Settle mistake a private read for the service catching up and drop the shared mark.
        var found = inbox.FindLoaded(unreadAtService.Id);
        Check(found is { UnreadCount: 2 } && Row(inbox, unreadAtService.Id).UnreadCount == 0, "FindLoaded keeps service counts while the snapshot shows it read");
        inbox.Include(found!);
        inbox.Publish();
        Check(readHere.Through(unreadAtService.Id) == unreadAtService.LastActivity && Row(inbox, unreadAtService.Id).UnreadCount == 0,
            "Include with FindLoaded preserves the read-here mark and keeps the row shown as read");
        Console.WriteLine("PASS Inbox state: FindLoaded resolves loaded plain, archived, member and merged rows without leaking presented state into Include");
    }

    private static async Task<string[]> ReadOrder(PrivateState state) =>
        await state.ReadAsync<string[]>((await state.ProfileAsync())!, MessageLink.Protocol.SharedCategories.PinnedOrder.Category,
            MessageLink.Protocol.SharedCategories.PinnedOrder.Row!) ?? [];

    private static ChatSummary Row(InboxState inbox, string id) => inbox.Snapshot.Rows.Single(c => c.Id == id);
    private static IEnumerable<string> Ids(IEnumerable<ChatSummary> chats) => chats.Select(c => c.Id);

    private static ChatSummary Chat(string id, int minutes) => new(id, "a", "Synthetic " + id, "Google Messages", "single", Start.AddMinutes(-60 + minutes), 0,
        false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new("p-" + id, "Synthetic")], 2);
    private static ChatSummary Person(string id, string network) => Chat(id, 0) with
    {
        Network = network, AccountId = network, Participants = [new("p-" + id, "Synthetic person"), new("me", "Me", IsSelf: true)],
    };

    private static async Task Until(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100; i++) { if (await condition()) return; await Task.Delay(20); }
        throw new Exception("Inbox state condition not reached");
    }
    private static void Check(bool value, string what) { if (!value) throw new Exception("Inbox state assertion failed: " + what); }

    // A saved draft row as ComposerDrafts reads it.
    private sealed record Draft(string Text, string? ReplyId, string? ReplyPreview);
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed record Reader(ChatSummary[] Chats) : IChatReader
    {
        public ChatSummary[] Extra { get; init; } = [];
        private ChatSummary[] Listed => [.. Extra, .. Chats.Where(c => !Extra.Any(e => e.Id == c.Id))];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Listed.Single(c => c.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Listed, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
}
