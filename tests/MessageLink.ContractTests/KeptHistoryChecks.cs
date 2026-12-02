using System.Threading.Channels;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.App.Services.GoogleVoice;

// Conversations open already current: what came while one was closed is in the copy drawn first, so nothing slides in
// when its read comes back. Closed conversations of their own are kept current from what each service holds in memory,
// a resync keeps every copy, Instagram's catch-up lands in the copies, a helper's link cards survive a restart, and a
// quote the service holds is drawn as itself.
internal static class KeptHistoryChecks
{
    private static readonly DateTimeOffset At = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await ClosedSingleKeptInMemoryAsync();
        await OpenElsewhereLeftAloneAsync();
        await ClosedSingleKeptOnDiskAsync();
        await PartialCopyLeftOutAsync();
        await KeptRowsDoNotHideAGapAsync();
        await ResyncKeepsCopiesAsync();
        await CatchUpWritesKeptCopiesAsync();
        await CatchUpIntoMergeAsync();
        await MergeLeavesPartialCopiesAsync();
        await MadeCardsStayAsync();
        await QuotesFromMemoryAsync();
        await QuotesKeptPastCapAsync();
        await SearchFindsSavedCopiesAsync();
        await KeepersTakeTurnsAsync();
    }

    // Two keepers of one closed conversation at once (a sync batch and Instagram's catch-up) each reading the same
    // saved copy would let the later write drop the other's rows, so they take turns. And a reaction to a message older
    // than everything kept stays out (it would sit above a gap), and a batch is kept once, not once per window.
    private static async Task KeepersTakeTurnsAsync()
    {
        var f = new Fixture();
        var a = Chat("instagram:turns", "Instagram");
        f.Backend.Add(a, Message(a.Id, "a1", 1), Message(a.Id, "a2", 2));
        using (var earlier = new ConversationViewModel(f.Backend, new ConversationCache(f.State), peek: f.Backend)) await earlier.OpenAsync(a);
        var cache = new ConversationCache(f.State);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var x1 = Message(a.Id, "x1", 3); var x2 = Message(a.Id, "x2", 4);
        var first = KeptHistory.KeepAsync(cache, a.Id, () => true, async copy =>
        {
            await gate.Task;
            var (updated, changed) = KeptHistory.Apply(copy, [(MessageIdentity.Key(x1), x1)], contiguous: false);
            return new(updated, changed, 0);
        });
        var second = KeptHistory.KeepAsync(cache, a.Id, () => true, copy =>
        {
            var (updated, changed) = KeptHistory.Apply(copy, [(MessageIdentity.Key(x2), x2)], contiguous: false);
            return Task.FromResult(new KeptHistory.Brought(updated, changed, 0));
        });
        await Task.Delay(50);
        Check(!second.IsCompleted);
        gate.SetResult();
        await Task.WhenAll(first, second);
        Check(await new ConversationCache(f.State).ReadSavedAsync(a.Id) is { } saved && saved.Messages.Select(m => m.Id).SequenceEqual(["a1", "a2", "x1", "x2"]));

        var copy = new HistorySnapshot(a, [Message(a.Id, "a2", 2)], "cursor", true, new HashSet<string>());
        var old = Message(a.Id, "a0", 0);
        Check(KeptHistory.Apply(copy, [(MessageIdentity.Key(old), old)], contiguous: false).Updated is null);
        Check(KeptHistory.Apply(copy with { HasMore = false }, [(MessageIdentity.Key(old), old)], contiguous: false).Updated is { Messages.Count: 2 });

        Console.WriteLine("PASS Two keepers of one conversation take turns and both land; an older reaction stays out");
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
        static HistorySnapshot Copy(ChatSummary chat, params ChatMessage[] rows) => new(chat, rows, null, false, new HashSet<string>());
        var saved = new Dictionary<string, HistorySnapshot>
        {
            [insta.Id] = Copy(insta, Message(insta.Id, "i1", 1) with { Text = "Lighthouse tickets" }, Message(insta.Id, "i2", 2) with { Text = "Taken back lighthouse", IsDeleted = true }),
            [voice.Id] = Copy(voice, Message(voice.Id, "v1", 1) with { Text = "Lighthouse at noon" }, Message(voice.Id, "v2", 2) with { Text = "Lighthouse ferry" }),
            [google.Id] = Copy(google, Message(google.Id, "g1", 1) with { Text = "Lighthouse google" }),
            [messenger.Id] = Copy(messenger, Message(messenger.Id, "m1", 1) with { Text = "Lighthouse messenger" }),
        };
        var asked = new List<string>();
        TaskCompletionSource? hold = null;
        async Task<HistorySnapshot?> Read(string id)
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
        await Until(() => Asked().Length == 4);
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

    private static async Task ClosedSingleKeptInMemoryAsync()
    {
        var f = new Fixture();
        var a = Chat("instagram:kept-a", "Instagram"); var b = Chat("instagram:kept-b", "Instagram");
        f.Backend.Add(a, Message(a.Id, "a1", 1), Message(a.Id, "a2", 2));
        f.Backend.Add(b, Message(b.Id, "b1", 1));
        var cache = new ConversationCache(f.State);
        var batch = new SyncBatch(cache, f.Backend);
        var lines = batch.Lines;
        using var history = new ConversationViewModel(f.Backend, cache, peek: f.Backend);
        history.Timed += (_, line) => { lock (lines) lines.Add(line); };
        await history.OpenAsync(a);
        await history.OpenAsync(b);
        Check(cache.Peek(a.Id) is { NeedsRead: false });
        var (reads, resolves) = (f.Backend.HistoryReads, f.Backend.Resolves);
        f.Backend.Arrive(Message(a.Id, "a3", 3));
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.ChatChanged, null, [a.Id]), new(RealtimeKind.MessageChanged, a.Id, ["a3"], true)], false, history);
        Check(cache.Peek(a.Id) is { NeedsRead: true, KeptAfter: { } after } kept && kept.Messages.Select(m => m.Id).SequenceEqual(["a1", "a2", "a3"]) &&
            after == At.AddMinutes(2));
        // Memory only: no page read and no resolve, which can read a conversation (Instagram) or a phone page (Google).
        Check(f.Backend.HistoryReads == reads && f.Backend.Resolves == resolves);
        Check(await new ConversationCache(f.State).ReadSavedAsync(a.Id) is { } saved && saved.Messages.Any(m => m.Id == "a3"));
        Check(lines.Any(line => line.StartsWith("history kept singles chats=1 updated=1 unchanged=0 superseded=0 from_saved=0 changed=1 missing=0 deferred=0 ms=", StringComparison.Ordinal)));
        Console.WriteLine("PASS A closed conversation of its own takes the messages its events name from the service's memory, kept and saved, with no read");

        // The sync keeps a batch once, however many windows are open, not once per window.
        using (var other = new ConversationViewModel(f.Backend, cache, peek: f.Backend))
        {
            await other.OpenAsync(b);
            var feed = new Feed();
            using var chats = new ChatListViewModel(f.Backend);
            using var outbox = new Outbox(f.Backend);
            using var composer = new ComposerViewModel(f.Backend, outbox);
            using var otherComposer = new ComposerViewModel(f.Backend, outbox);
            using var sync = new SyncViewModel(feed, f.Backend, new Dispatcher(), chats, history, composer, outbox, kept: batch.Kept)
            { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            sync.Attach(other, otherComposer);
            int Kept() { lock (lines) return lines.Count(line => line.StartsWith("history kept singles", StringComparison.Ordinal)); }
            var before = Kept();
            sync.Start();
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            await Until(() => composer.IsLive && !history.IsBusy && !other.IsBusy);
            f.Backend.Arrive(Message(a.Id, "a4", 4));
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.MessageChanged, a.Id, ["a4"], true));
            await Until(() => Kept() > before);
            await Task.Delay(200);
            var synced = cache.Peek(a.Id);
            Check(Kept() == before + 1 && synced is { NeedsRead: true } && synced.Messages[^1].Id == "a4");
            // A merged window still opening its conversation stops the pass for the windows, not for the closed copies,
            // which take it once.
            var c = Chat("instagram:kept-c", "Instagram"); var d = Chat("google-direct:kept-d", "Google Messages");
            f.Backend.Add(c, Message(c.Id, "c1", 1)); f.Backend.Add(d, Message(d.Id, "d1", 2));
            var merges = new MergedConversations(f.State, GoogleVoiceModels.TextRouteForCall);
            var merged = await merges.MergeAsync("Combined", [c, d]);
            using var mergedWindow = new ConversationViewModel(new MergedChatReader(f.Backend, merges), cache, merges: merges, peek: f.Backend);
            sync.Attach(mergedWindow, new ComposerViewModel(f.Backend, outbox));
            // A window after the busy one, which the pass never reaches, closed before the next: its conversation is
            // marked to be read then.
            var e = Chat("instagram:kept-e", "Instagram");
            f.Backend.Add(e, Message(e.Id, "e1", 1));
            var late = new ConversationViewModel(f.Backend, cache, peek: f.Backend);
            await late.OpenAsync(e);
            sync.Attach(late, new ComposerViewModel(f.Backend, outbox));
            f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var otherOpening = mergedWindow.OpenAsync(merges.Summary(merged));
            await Until(() => mergedWindow.IsBusy);
            f.Backend.Arrive(Message(a.Id, "a5", 5));
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.MessageChanged, a.Id, ["a5"], true));
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.MessageChanged, e.Id, ["e1"]));
            await Until(() => Kept() > before + 1);
            Check(mergedWindow.IsBusy && cache.Peek(a.Id) is { } whileBusy && whileBusy.Messages[^1].Id == "a5" && cache.Peek(e.Id) is { NeedsRead: false });
            sync.Detach(late); late.Dispose();
            await Until(() => cache.Peek(e.Id) is { NeedsRead: true });
            f.Backend.HistoryWait.TrySetResult();
            await otherOpening;
            f.Backend.HistoryWait = null;
            await Task.Delay(300);
            Check(Kept() == before + 2);
            sync.Detach(mergedWindow);
            synced = cache.Peek(a.Id);
            cache.Replace(synced!, synced! with { Messages = [.. synced!.Messages.Where(m => m.Id is not ("a4" or "a5"))] });
            f.Backend.Rows[a.Id].RemoveAll(m => m.Id is "a4" or "a5");
        }
        Console.WriteLine("PASS The sync keeps a batch's closed conversations once, however many windows are open");

        f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = history.OpenAsync(a);
        await Until(() => f.Backend.HistoryReads > reads && history.Messages.Select(m => m.Message.Id).SequenceEqual(["a1", "a2", "a3"]) && history.Status != "Cached history · checking for updates…");
        try { Check(!opening.IsCompleted && history.Messages.Select(m => m.Message.Id).SequenceEqual(["a1", "a2", "a3"]) && history.Status != "Cached history · checking for updates…"); }
        finally { f.Backend.HistoryWait.TrySetResult(); }
        await opening;
        f.Backend.HistoryWait = null;
        Check(history.Messages.Select(m => m.Message.Id).SequenceEqual(["a1", "a2", "a3"]) && cache.Peek(a.Id) is { NeedsRead: false, KeptAfter: null } &&
            lines.Any(line => line.StartsWith("history open", StringComparison.Ordinal) && line.Contains(" first=kept ", StringComparison.Ordinal)));
        Console.WriteLine("PASS Reopening it draws the message that came while it was closed at once, and still reads behind it");

        // A deleted message goes from the kept copy too; a deleted conversation drops it.
        await history.OpenAsync(b);
        f.Backend.Rows[a.Id].RemoveAll(m => m.Id == "a2");
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.MessageDeleted, a.Id, ["a2"])], false, history);
        Check(cache.Peek(a.Id) is { } afterDelete && afterDelete.Messages.Select(m => m.Id).SequenceEqual(["a1", "a3"]));
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.ChatDeleted, a.Id)], false, history);
        Check(cache.Peek(a.Id) is null);
        Console.WriteLine("PASS A message deleted while closed leaves the kept copy; a deleted conversation drops it");
    }

    // A conversation open in another window is that window's to keep current: a window that does not have it open
    // leaves its copy alone, and so does a catch-up.
    private static async Task OpenElsewhereLeftAloneAsync()
    {
        var f = new Fixture();
        var a = Chat("instagram:elsewhere-a", "Instagram"); var b = Chat("instagram:elsewhere-b", "Instagram");
        f.Backend.Add(a, Message(a.Id, "a1", 1));
        f.Backend.Add(b, Message(b.Id, "b1", 1));
        var cache = new ConversationCache(f.State);
        var batch = new SyncBatch(cache, f.Backend);
        var lines = batch.Lines;
        using var main = new ConversationViewModel(f.Backend, cache, peek: f.Backend);
        main.Timed += (_, line) => { lock (lines) lines.Add(line); };
        await main.OpenAsync(b);
        using (var popout = new ConversationViewModel(f.Backend, cache, peek: f.Backend))
        {
            await popout.OpenAsync(a);
            Check(cache.IsShowing(a.Id) && cache.IsShowing(b.Id));
            f.Backend.Arrive(Message(a.Id, "a2", 2));
            var writes = f.Store.Writes;
            await batch.ApplyAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["a2"], true)], false, main);
            Check(f.Store.Writes == writes && !lines.Any(line => line.StartsWith("history kept singles", StringComparison.Ordinal)));
            await popout.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["a2"], true)], false, default);
            Check(popout.Messages.Select(m => m.Message.Id).SequenceEqual(["a1", "a2"]) && cache.Peek(a.Id) is { NeedsRead: false });
        }
        Check(!cache.IsShowing(a.Id) && cache.IsShowing(b.Id));
        Console.WriteLine("PASS A conversation open in another window is left to that window; closing it lets it be kept current again");
    }

    // After a restart nothing is in memory: the saved copy is what opening draws first, so that is the copy brought up
    // to date. It does not take a place among the copies kept in memory, which belong to the conversations opened.
    private static async Task ClosedSingleKeptOnDiskAsync()
    {
        var f = new Fixture();
        var a = Chat("gvoice:acct:disk-a", "Google Voice"); var b = Chat("gvoice:acct:disk-b", "Google Voice");
        f.Backend.Add(a, Message(a.Id, "a1", 1), Message(a.Id, "a2", 2));
        f.Backend.Add(b, Message(b.Id, "b1", 1));
        using (var earlier = new ConversationViewModel(f.Backend, new ConversationCache(f.State), peek: f.Backend)) await earlier.OpenAsync(a);
        var cache = new ConversationCache(f.State);
        var batch = new SyncBatch(cache, f.Backend);
        var lines = batch.Lines;
        using var history = new ConversationViewModel(f.Backend, cache, peek: f.Backend);
        history.Timed += (_, line) => { lock (lines) lines.Add(line); };
        await history.OpenAsync(b);
        f.Backend.Arrive(Message(a.Id, "a3", 3));
        var reads = f.Backend.HistoryReads;
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["a3"], true)], false, history);
        Check(cache.Peek(a.Id) is null && f.Backend.HistoryReads == reads);
        Check(await new ConversationCache(f.State).ReadSavedAsync(a.Id) is { NeedsRead: false, KeptAfter: { } after } saved &&
            saved.Messages.Select(m => m.Id).SequenceEqual(["a1", "a2", "a3"]) && after == At.AddMinutes(2));
        Check(lines.Any(line => line.StartsWith("history kept singles chats=1 updated=1 unchanged=0 superseded=0 from_saved=1 changed=1 ", StringComparison.Ordinal)));
        Console.WriteLine("PASS A conversation not opened since launch has its saved copy brought up to date on disk, without taking a place in memory");

        f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = history.OpenAsync(a);
        await Until(() => f.Backend.HistoryReads > reads && history.Messages.Select(m => m.Message.Id).SequenceEqual(["a1", "a2", "a3"]));
        try { Check(!opening.IsCompleted && history.Messages.Select(m => m.Message.Id).SequenceEqual(["a1", "a2", "a3"])); }
        finally { f.Backend.HistoryWait.TrySetResult(); }
        await opening;
        f.Backend.HistoryWait = null;
        Check(lines.Any(line => line.StartsWith("history open", StringComparison.Ordinal) && line.Contains(" first=saved ", StringComparison.Ordinal) &&
            // The read brought nothing the saved copy lacked, so its render changed no row.
            line.EndsWith(" changed=0/0/0/0", StringComparison.Ordinal)));
        Console.WriteLine("PASS Opening it after a restart draws what came since from its saved copy before the read");
    }

    // Instagram holds the list's words for a photo or a share apart (a glimpse): PeekAsync gives it, PeekWholeAsync
    // does not. Put in history, a reel would draw as a card with no picture and then grow; it is left to the opening's
    // read instead.
    private static async Task PartialCopyLeftOutAsync()
    {
        var f = new Fixture();
        var a = Chat("instagram:partial-a", "Instagram"); var b = Chat("instagram:partial-b", "Instagram");
        f.Backend.Add(a, Message(a.Id, "a1", 1));
        f.Backend.Add(b, Message(b.Id, "b1", 1));
        var cache = new ConversationCache(f.State);
        var batch = new SyncBatch(cache, f.Backend);
        var lines = batch.Lines;
        using var history = new ConversationViewModel(f.Backend, cache, peek: f.Backend);
        history.Timed += (_, line) => { lock (lines) lines.Add(line); };
        await history.OpenAsync(a);
        await history.OpenAsync(b);
        var reel = Message(a.Id, "reel", 2) with { Type = "share", Attachments = [new("Reel", "img", "image/jpeg", null, false, false, false, "instagram-media:reel", Link: "https://www.instagram.com/reel/x/", Play: true)] };
        f.Backend.Rows[a.Id].Add(reel);
        f.Backend.Partial[MessageIdentity.Key(reel)] = reel with { Text = "sent a reel", Attachments = [] };
        Check(await f.Backend.PeekAsync(a.Id, "reel") is not null && await ((IMessagePeek)f.Backend).PeekWholeAsync(a.Id, "reel") is null);
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["reel"], true)], false, history);
        Check(cache.Peek(a.Id) is { NeedsRead: true } kept && kept.Messages.Select(m => m.Id).SequenceEqual(["a1"]) &&
            lines.Any(line => line.StartsWith("history kept singles chats=1 updated=0 unchanged=1 ", StringComparison.Ordinal) && line.Contains(" missing=1 ", StringComparison.Ordinal)));
        // Once the service holds it whole (its conversation read), the next batch naming it brings it, picture and all.
        f.Backend.Whole[MessageIdentity.Key(reel)] = reel;
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["reel"], true)], false, history);
        Check(cache.Peek(a.Id) is { } whole && whole.Messages[^1] is { Id: "reel", Attachments.Count: 1 });
        // A backend that has not said which of its copies are whole answers none (unknown means unavailable).
        Check(await ((IMessagePeek)new PeekOnly(reel)).PeekWholeAsync(a.Id, "reel") is null);
        Console.WriteLine("PASS A copy a service holds only in part is never put into a closed conversation's history; a whole one is");
    }

    // Rows taken in while closed say nothing of messages nobody named before them (here, ten that came while the app
    // was closed). A read meeting only those rows must not keep the older rows below the gap, or the gap stays for
    // good.
    private static async Task KeptRowsDoNotHideAGapAsync()
    {
        var f = new Fixture();
        f.Backend.PageSize = 5;
        var a = Chat("google-direct:gap-a", "Google Messages"); var b = Chat("google-direct:gap-b", "Google Messages");
        f.Backend.Add(a, [.. Enumerable.Range(1, 8).Select(n => Message(a.Id, "m" + n, n))]);
        f.Backend.Add(b, Message(b.Id, "b1", 1));
        var cache = new ConversationCache(f.State);
        var batch = new SyncBatch(cache, f.Backend);
        using var history = new ConversationViewModel(f.Backend, cache, peek: f.Backend);
        await history.OpenAsync(a);
        Check(history.Messages.Select(m => m.Message.Id).SequenceEqual(["m4", "m5", "m6", "m7", "m8"]));
        await history.OpenAsync(b);
        foreach (var n in Enumerable.Range(9, 10)) f.Backend.Arrive(Message(a.Id, "m" + n, n));
        f.Backend.Arrive(Message(a.Id, "m19", 19));
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["m19"], true)], false, history);
        Check(cache.Peek(a.Id) is { KeptAfter: { } after } kept && after == At.AddMinutes(8) && kept.Messages[^1].Id == "m19");
        await history.OpenAsync(a);
        Check(history.Messages.Select(m => m.Message.Id).SequenceEqual(["m15", "m16", "m17", "m18", "m19"]) && history.HasMore);
        while (history.HasMore) await history.LoadOlderCommand.ExecuteAsync(null);
        Check(history.Messages.Select(m => m.Message.Id).SequenceEqual(Enumerable.Range(1, 19).Select(n => "m" + n)));
        // As a rule: the same read meeting a row the copy read itself keeps the older rows.
        var chat = a;
        HistorySnapshot Copy(IEnumerable<int> minutes, DateTimeOffset? keptAfter = null) =>
            new(chat, [.. minutes.Select(n => Message(chat.Id, "m" + n, n))], "older", true, new HashSet<string>(), KeptAfter: keptAfter);
        var fresh = Copy(Enumerable.Range(15, 5));
        Check(ReferenceEquals(HistoryMerge.KeepOlder(Copy([4, 5, 6, 7, 8, 19], At.AddMinutes(8)), fresh, true), fresh));
        Check(HistoryMerge.KeepOlder(Copy([12, 13, 14, 15, 19], At.AddMinutes(15)), fresh, true).Messages.Select(m => m.Id)
            .SequenceEqual(["m12", "m13", "m14", "m15", "m16", "m17", "m18", "m19"]));
        Check(HistoryMerge.KeepOlder(Copy([12, 13, 14, 15]), fresh, true).Messages.Count == 8);
        // A server's copy beginning at the minute the drawn rows begin, without the one drawn there first, does not
        // reach as far back: it is not used alone.
        Func<string, ServerHistoryCopy?> server = id => id == chat.Id ? new([.. Enumerable.Range(15, 5).Select(n => Message(chat.Id, "m" + n, n))], true, "older") : null;
        var drawn = Copy(Enumerable.Range(15, 5)) with { Messages = [Message(chat.Id, "a15", 15), .. Copy(Enumerable.Range(15, 5)).Messages] };
        Check(HistoryMerge.KeepOlder(drawn, Copy(Enumerable.Range(16, 4)), true, server).Messages.Any(m => m.Id == "a15"));
        Check(HistoryMerge.KeepOlder(Copy(Enumerable.Range(15, 5)), Copy(Enumerable.Range(16, 4)), true, server).Messages.Count == 5);
        Console.WriteLine("PASS Rows taken in while closed never let a read keep older rows below messages nobody named; paging brings every row once");
    }

    // Every provider's connection forces a resync (four at launch, again after each wake). Dropping every copy kept in
    // memory would make each reopening fall back to an older saved copy, so each is kept, to be drawn at once and read.
    private static async Task ResyncKeepsCopiesAsync()
    {
        var f = new Fixture();
        var a = Chat("messenger:resync-a", "Messenger"); var b = Chat("messenger:resync-b", "Messenger"); var c = Chat("messenger:resync-c", "Messenger");
        f.Backend.Add(a, Message(a.Id, "a1", 1)); f.Backend.Add(b, Message(b.Id, "b1", 1)); f.Backend.Add(c, Message(c.Id, "c1", 1));
        var cache = new ConversationCache(f.State);
        var batch = new SyncBatch(cache, f.Backend);
        var lines = batch.Lines;
        using var history = new ConversationViewModel(f.Backend, cache, peek: f.Backend);
        history.Timed += (_, line) => { lock (lines) lines.Add(line); };
        await history.OpenAsync(a); await history.OpenAsync(c); await history.OpenAsync(b);
        // What a service delivers as it connects comes in the resync's own batch.
        f.Backend.Arrive(Message(a.Id, "a2", 2));
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.Connected), new(RealtimeKind.MessageChanged, a.Id, ["a2"], true)], true, history);
        Check(cache.Peek(a.Id) is { NeedsRead: true } kept && kept.Messages.Select(m => m.Id).SequenceEqual(["a1", "a2"]) &&
            cache.Peek(c.Id) is { NeedsRead: true } && cache.Peek(b.Id) is { NeedsRead: false } && lines.Contains("history kept resync marked=3 held=3 full=True"));
        var reads = f.Backend.HistoryReads;
        f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = history.OpenAsync(c);
        await Until(() => f.Backend.HistoryReads > reads && history.Messages.Select(m => m.Message.Id).SequenceEqual(["c1"]));
        try { Check(!opening.IsCompleted && history.Messages.Select(m => m.Message.Id).SequenceEqual(["c1"])); }
        finally { f.Backend.HistoryWait.TrySetResult(); }
        await opening;
        f.Backend.HistoryWait = null;
        Check(lines.Any(line => line.StartsWith("history open", StringComparison.Ordinal) && line.Contains(" first=kept ", StringComparison.Ordinal)));
        // A conversation deleted in a resync's batch still goes, and a deletion naming none drops every copy.
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.Connected), new(RealtimeKind.ChatDeleted, a.Id)], true, history);
        Check(cache.Peek(a.Id) is null && cache.Peek(c.Id) is not null);
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.ChatDeleted)], false, history);
        Check(cache.Peek(b.Id) is null && cache.SnapshotCount <= 1);
        Console.WriteLine("PASS A resync keeps every copy, marked to be read, and a reopening draws it at once; deletions still drop theirs");
    }

    // Instagram's catch-up read what came while the app was closed and held its newest page, but a held page stops
    // answering once anything newer is listed, so a single text after it would slide the reel in again. What it read
    // lands in the conversation's copy, and later arrivals build on it.
    private static async Task CatchUpWritesKeptCopiesAsync()
    {
        var f = new Fixture();
        var a = Chat("instagram:catch-a", "Instagram"); var b = Chat("instagram:catch-b", "Instagram");
        f.Backend.Add(a, Message(a.Id, "a1", 1), Message(a.Id, "a2", 2));
        f.Backend.Add(b, Message(b.Id, "b1", 1));
        using (var earlier = new ConversationViewModel(f.Backend, new ConversationCache(f.State), peek: f.Backend)) await earlier.OpenAsync(a);
        var reel = Message(a.Id, "reel", 3) with { Type = "share", Attachments = [new("Reel", "img", "image/jpeg", null, false, false, false, "instagram-media:reel", Link: "https://www.instagram.com/reel/x/", Play: true)] };
        f.Backend.Arrive(reel);
        var cache = new ConversationCache(f.State);
        var held = new Held();
        held.Pages[a.Id] = new([Message(a.Id, "a2", 2), reel], Complete: true);
        var open = new HashSet<string>();
        var log = new List<string>();
        var caughtUp = new CaughtUpHistory(cache, held, null, open.Contains, log.Add);
        var (reads, resolves) = (f.Backend.HistoryReads, f.Backend.Resolves);
        await caughtUp.OfferAsync(a.Id, 1);
        Check(held.Asked.Single() == (a.Id, At.AddMinutes(2)) && f.Backend.HistoryReads == reads && f.Backend.Resolves == resolves && cache.Peek(a.Id) is null);
        Check(await new ConversationCache(f.State).ReadSavedAsync(a.Id) is { KeptAfter: null } saved && saved.Messages.Select(m => m.Id).SequenceEqual(["a1", "a2", "reel"]));
        Check(log.Single().StartsWith("history caught up outcome=updated from=saved merged=False named=1 changed=1 complete=True rows=3 ", StringComparison.Ordinal));
        Console.WriteLine("PASS What a catch-up read lands in a closed conversation's saved copy, from memory, gap-free when the page reaches it");

        // A text after the catch-up builds on it: opening draws the reel and the text before the read.
        var batch = new SyncBatch(cache, f.Backend);
        var lines = batch.Lines;
        using var history = new ConversationViewModel(f.Backend, cache, peek: f.Backend);
        history.Timed += (_, line) => { lock (lines) lines.Add(line); };
        await history.OpenAsync(b);
        f.Backend.Arrive(Message(a.Id, "after", 4));
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["after"], true)], false, history);
        reads = f.Backend.HistoryReads;
        f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = history.OpenAsync(a);
        await Until(() => f.Backend.HistoryReads > reads && history.Messages.Select(m => m.Message.Id).SequenceEqual(["a1", "a2", "reel", "after"]) && history.Messages[2].Message.Attachments.Count == 1);
        try { Check(!opening.IsCompleted && history.Messages.Select(m => m.Message.Id).SequenceEqual(["a1", "a2", "reel", "after"]) && history.Messages[2].Message.Attachments.Count == 1); }
        finally { f.Backend.HistoryWait.TrySetResult(); }
        await opening;
        f.Backend.HistoryWait = null;
        Console.WriteLine("PASS A text after the catch-up builds on it, and opening draws the reel with it before the read");

        // A page that does not reach the copy is kept apart from the rows read (KeptAfter); an open conversation is
        // left alone.
        var c = Chat("instagram:catch-c", "Instagram");
        f.Backend.Add(c, Message(c.Id, "c1", 1));
        using (var earlier = new ConversationViewModel(f.Backend, new ConversationCache(f.State), peek: f.Backend)) await earlier.OpenAsync(c);
        held.Pages[c.Id] = new([Message(c.Id, "c9", 9)], Complete: false);
        await caughtUp.OfferAsync(c.Id, 1);
        Check(await new ConversationCache(f.State).ReadSavedAsync(c.Id) is { KeptAfter: { } after } partial && after == At.AddMinutes(1) && partial.Messages.Count == 2);
        open.Add(b.Id);
        held.Pages[b.Id] = new([Message(b.Id, "b2", 2)], Complete: true);
        var writes = f.Store.Writes;
        await caughtUp.OfferAsync(b.Id, 1);
        Check(f.Store.Writes == writes && log[^1].StartsWith("history caught up outcome=open ", StringComparison.Ordinal));
        Console.WriteLine("PASS A catch-up page that does not reach the copy is kept apart from its read rows; an open conversation is left to its own read");
    }

    private static async Task CatchUpIntoMergeAsync()
    {
        var f = new Fixture();
        var g = Chat("google-direct:catch-merge", "Google Messages"); var i = Chat("instagram:catch-merge", "Instagram");
        f.Backend.Add(g, Message(g.Id, "g1", 1));
        f.Backend.Add(i, Message(i.Id, "i1", 2));
        var merges = new MergedConversations(f.State, GoogleVoiceModels.TextRouteForCall);
        var id = await merges.MergeAsync("Combined", [g, i]);
        var reader = new MergedChatReader(f.Backend, merges);
        using (var earlier = new ConversationViewModel(reader, new ConversationCache(f.State), merges: merges)) await earlier.OpenAsync(merges.Summary(id));
        var cache = new ConversationCache(f.State);
        var held = new Held();
        held.Pages[i.Id] = new([Message(i.Id, "i1", 2), Message(i.Id, "i2", 5)], Complete: true);
        var log = new List<string>();
        await new CaughtUpHistory(cache, held, merges, _ => false, log.Add).OfferAsync(i.Id, 1);
        Check(await new ConversationCache(f.State).ReadSavedAsync(id) is { } saved && saved.Messages.Select(m => m.Id).SequenceEqual(["g1", "i1", "i2"]) &&
            log.Single().StartsWith("history caught up outcome=updated from=saved merged=True ", StringComparison.Ordinal));
        Console.WriteLine("PASS What a catch-up read lands in the closed merge its conversation belongs to");
    }

    // For an Instagram photo or share in a conversation not read this session, the service's resolve gives only the
    // list's words for it, so a closed merge takes memory's whole copy first, no resolve; one memory holds only in part
    // is left to the opening's read; one memory does not hold at all is resolved.
    private static async Task MergeLeavesPartialCopiesAsync()
    {
        var f = new Fixture();
        var g = Chat("google-direct:merge-partial", "Google Messages"); var i = Chat("instagram:merge-partial", "Instagram");
        var other = Chat("google-direct:merge-elsewhere", "Google Messages");
        f.Backend.Add(g, Message(g.Id, "g1", 1));
        f.Backend.Add(i, Message(i.Id, "i1", 2));
        f.Backend.Add(other, Message(other.Id, "o1", 1));
        var merges = new MergedConversations(f.State, GoogleVoiceModels.TextRouteForCall);
        var id = await merges.MergeAsync("Combined", [g, i]);
        var cache = new ConversationCache(f.State);
        var batch = new SyncBatch(cache, f.Backend, merges);
        var lines = batch.Lines;
        using var history = new ConversationViewModel(new MergedChatReader(f.Backend, merges), cache, merges: merges, peek: f.Backend);
        history.Timed += (_, line) => { lock (lines) lines.Add(line); };
        await history.OpenAsync(merges.Summary(id));
        await history.OpenAsync(other);
        var reel = Message(i.Id, "reel", 3) with { Type = "share" };
        f.Backend.Rows[i.Id].Add(reel);
        f.Backend.Partial[MessageIdentity.Key(reel)] = reel with { Text = "sent a reel" };
        f.Backend.Arrive(Message(i.Id, "text", 4));
        var unheld = Message(g.Id, "unheld", 5);
        f.Backend.Rows[g.Id].Add(unheld);
        var resolves = f.Backend.Resolves;
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.MessageChanged, i.Id, ["reel", "text"], true), new(RealtimeKind.MessageChanged, g.Id, ["unheld"], true)], false, history);
        Check(cache.Peek(id) is { NeedsRead: true } kept && kept.Messages.Select(m => m.Id).SequenceEqual(["g1", "i1", "text", "unheld"]) && f.Backend.Resolves == resolves + 1);
        Check(lines.Any(line => line.StartsWith("history merged kept outcome=updated from=memory changed=2 left=1 ", StringComparison.Ordinal)));
        Console.WriteLine("PASS A closed merge takes memory's whole copies, leaves one memory holds only in part, and resolves one it lacks");
    }

    // Google's helper keeps the link cards it made in memory only: after a restart the fresh copy of a message comes
    // without the card the saved copy had, and the card would go and come back seconds later. The same words keep the
    // card.
    private static async Task MadeCardsStayAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:card-a", "Google Messages");
        const string link = "https://example.test/article";
        var card = new MessageAttachment("Example article", "img", "image/jpeg", null, false, false, false, "google-media:link-preview:abc", Link: link, Width: 1200, Height: 630);
        var plain = Message(a.Id, "m1", 1) with { Text = "Look at " + link };
        f.Backend.Add(a, plain with { Attachments = [card] });
        using (var earlier = new ConversationViewModel(f.Backend, new ConversationCache(f.State), peek: f.Backend)) await earlier.OpenAsync(a);
        // The helper restarted and has no card for it yet.
        f.Backend.Rows[a.Id][0] = plain;
        f.Backend.Whole[MessageIdentity.Key(plain)] = plain;
        var cache = new ConversationCache(f.State);
        var lines = new List<string>();
        using var history = new ConversationViewModel(f.Backend, cache, peek: f.Backend);
        history.Timed += (_, line) => lines.Add(line);
        var reads = f.Backend.HistoryReads;
        f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = history.OpenAsync(a);
        await Until(() => f.Backend.HistoryReads > reads && history.Messages.Single().Message.Attachments.Single().Id == card.Id);
        try { Check(!opening.IsCompleted && history.Messages.Single().Message.Attachments.Single().Id == card.Id); }
        finally { f.Backend.HistoryWait.TrySetResult(); }
        await opening;
        f.Backend.HistoryWait = null;
        Check(history.Messages.Single().Message.Attachments.Single() == card &&
            lines.Any(line => line.StartsWith("history open", StringComparison.Ordinal) && line.Contains(" cards=1 ", StringComparison.Ordinal)));
        // A reaction's copy without the card keeps it too; the helper's own card, when it comes, is the one shown.
        f.Backend.Rows[a.Id][0] = plain with { Reactions = [new("👍", "x")] };
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["m1"])], false, default);
        Check(history.Messages.Single().Message is { Reactions.Count: 1, Attachments: [{ Id: "google-media:link-preview:abc" }] });
        var own = card with { Description = "Fetched again" };
        f.Backend.Rows[a.Id][0] = plain with { Attachments = [own] };
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["m1"])], false, default);
        Check(history.Messages.Single().Message.Attachments.Single() == own);
        Console.WriteLine("PASS A link card a helper made stays through a restart's read and later copies until the helper supplies its own");

        // Never across an edit to the words, for a message taken back, for an attachment that is not a made card, or
        // with link previews off here.
        Check(HistoryMerge.KeepCard(plain with { Attachments = [card] }, plain with { Text = "Look at this instead " + link }).Attachments.Count == 0);
        Check(HistoryMerge.KeepCard(plain with { Attachments = [card] }, plain with { IsDeleted = true }).Attachments.Count == 0);
        Check(HistoryMerge.KeepCard(plain with { Attachments = [card with { Id = "instagram-media:share" }] }, plain).Attachments.Count == 0);
        Check(HistoryMerge.KeepCard(plain with { Attachments = [card with { Link = "https://elsewhere.test/" }] }, plain).Attachments.Count == 0);
        Check(HistoryMerge.KeepCard(plain with { Attachments = [card] }, plain).Attachments.Single() == card);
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
        using (var earlier = new ConversationViewModel(f.Backend, new ConversationCache(f.State))) await earlier.OpenAsync(a);
        var lines = new List<string>();
        using var history = new ConversationViewModel(f.Backend, new ConversationCache(f.State), peek: f.Backend);
        history.Timed += (_, line) => lines.Add(line);
        var reads = f.Backend.HistoryReads;
        f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = history.OpenAsync(a);
        await Until(() => f.Backend.HistoryReads > reads && history.Messages[^1] is { Reply: "The quoted words", ReplyAuthor: "Synthetic" } && !history.Messages.Any(m => m.Message.Id == "q"));
        try { Check(!opening.IsCompleted && history.Messages[^1] is { Reply: "The quoted words", ReplyAuthor: "Synthetic" } && !history.Messages.Any(m => m.Message.Id == "q")); }
        finally { f.Backend.HistoryWait.TrySetResult(); }
        await opening;
        f.Backend.HistoryWait = null;
        Check(history.Messages[^1].Reply == "The quoted words" &&
            lines.Count(line => line.StartsWith("history quotes ", StringComparison.Ordinal)) == 1 &&
            lines.Any(line => line.StartsWith("history quotes asked=1 found=1 left=0 ms=", StringComparison.Ordinal)));
        Console.WriteLine("PASS A quote of a message the service holds is drawn as itself from the first drawing, without loading it as a row");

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
    private static async Task Until(Func<bool> condition)
    {
        for (var until = DateTimeOffset.UtcNow.AddSeconds(5); DateTimeOffset.UtcNow < until; await Task.Delay(10))
            if (Holds(condition)) return;
        Check(Holds(condition));
    }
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
        public readonly Store Store = new();
        public readonly Backend Backend = new();
        public readonly PrivateState State;
        public Fixture() => State = new(Store, new Tokens());
    }
    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }
    private sealed class Feed : IRealtimeFeed
    {
        public Channel<RealtimeEvent> Events { get; } = Channel.CreateUnbounded<RealtimeEvent>();
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            await foreach (var change in Events.Reader.ReadAllAsync(cancellationToken)) await receive(change, cancellationToken);
        }
    }
    private sealed class Tokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile"); }
    private sealed class Store : IPrivateStateStore
    {
        public readonly Dictionary<string, byte[]> Values = [];
        public int Writes;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { Writes++; Values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. Values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }
    private sealed class Held : IHistoryWindowReader
    {
        public readonly Dictionary<string, HeldHistory> Pages = [];
        public readonly List<(string Chat, DateTimeOffset After)> Asked = [];
        public bool CanReadWindow(string chatId) => false;
        public Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default) =>
            throw new Exception("No windows here");
        public Task<HeldHistory?> ReadHeldAsync(string chatId, DateTimeOffset after, int limit, CancellationToken cancellationToken = default)
        {
            Asked.Add((chatId, after));
            return Task.FromResult(Pages.TryGetValue(chatId, out var held) ? held with { Messages = [.. held.Messages.Where(m => m.Timestamp > after)] } : null);
        }
    }
    // A peek that has said nothing about whole copies.
    private sealed class PeekOnly(ChatMessage message) : IMessagePeek
    {
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ChatMessage?>(message);
    }
    private sealed class Backend : IChatReader, IMessageSender, IMessagePeek
    {
        public readonly List<ChatSummary> Chats = [];
        public readonly Dictionary<string, List<ChatMessage>> Rows = [];
        // What the service holds in memory: whole copies, and partial ones only PeekAsync gives (an Instagram glimpse).
        public readonly Dictionary<string, ChatMessage> Whole = [], Partial = [];
        public int PageSize = 20, HistoryReads, Resolves;
        public TaskCompletionSource? HistoryWait;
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
            if (HistoryWait is not null) await HistoryWait.Task.WaitAsync(cancellationToken);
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
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Whole.GetValueOrDefault(MessageIdentity.Key(chatId, messageId)) ?? Partial.GetValueOrDefault(MessageIdentity.Key(chatId, messageId)));
        public ValueTask<ChatMessage?> PeekWholeAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Whole.GetValueOrDefault(MessageIdentity.Key(chatId, messageId)));
        // As the router answers: Instagram alone keeps copies in part.
        public bool HoldsPartialCopies(string chatId) => chatId.StartsWith("instagram:", StringComparison.Ordinal);
    }
}
