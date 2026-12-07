using System.Text;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// A conversation row's second line: "Draft: …" while a composer holds unsent text in a conversation nobody has open,
// the Drafts view, and "typing…" in rows other than the open one. Drafts come from the protected draft rows and the
// composers' completed saves; they reach the first rows drawn, change a row once per save or switch (never per
// keystroke), never show for an open conversation, and never reach the saved list cache. Typing lingers 1.5 s after it
// ends unless the row's own message arrives first, so a row never goes back through its old preview.
internal static class ListRowChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
    private const string Sentinel = "zq-draft-sentinel-7731";
    // Sends here are confirmed by lookups spaced this far apart rather than 2, 4 and 6 s: what a row shows does not
    // depend on it.
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(20);

    public static async Task RunAsync()
    {
        Previews();
        await FirstRebuildAsync();
        await ComposersAsync();
        await OpeningAsync();
        await MergedOpenAsync();
        await DraftsViewAsync();
        await CacheAsync();
        TypingLinger();
        TypingWords();
        await TypingRowsAsync();
        Console.WriteLine("10 list row checks passed.");
    }

    private static void Previews()
    {
        Check(ComposerDrafts.Preview("") == "" && ComposerDrafts.Preview("  \n\t ") == "" && ComposerDrafts.Preview(null) == "");
        // The first line with anything on it, its whitespace collapsed.
        Check(ComposerDrafts.Preview("\n\n  Hello   there \t friend \nsecond line") == "Hello there friend");
        Check(ComposerDrafts.Preview(new string('x', 80)) == new string('x', 80));
        Check(ComposerDrafts.Preview(new string('x', 81)) == new string('x', 79) + "…");
        // An emoji straddling the limit is kept whole or left out whole, never split into half a pair.
        var emoji = ComposerDrafts.Preview(new string('x', 78) + "\U0001F600\U0001F600\U0001F600");
        Check(emoji == new string('x', 78) + "\U0001F600…");
        Console.WriteLine("PASS List rows: a draft's line is its first written line, whitespace collapsed, 80 characters at most without splitting an emoji");
    }

    // The cached inbox is drawn before any service answers; a saved draft is on its row the first time the row appears.
    private static async Task FirstRebuildAsync()
    {
        var f = await FixtureAsync(holdPage: true);
        var profile = (await f.State.ProfileAsync())!;
        await f.State.WriteAsync(profile, "draft", "gm:b", new Draft("  Pick up   bread\nand milk", null, null));
        // Another profile's drafts share the category; they are neither this profile's rows nor counted as its drafts.
        await f.State.WriteAsync("another-profile", "draft", "gm:a", new Draft("Other profile's draft", null, null));
        await f.State.WriteAsync("another-profile", "draft", "gm:c", new Draft("Other profile's draft", null, null));
        await f.State.WriteAsync(profile, "cache", "chats", f.Reader.Chats);
        var lines = new List<string>();
        var drafts = new ComposerDrafts();
        using var list = new ChatListViewModel(new InboxState(f.Reader, f.State, f.Merges, null, drafts), merges: f.Merges, drafts: drafts);
        list.Inbox.Allocated += (_, line) => { lock (lines) lines.Add(line); };
        string? firstSeen = "unset";
        list.Chats.CollectionChanged += (_, args) =>
        {
            if (firstSeen != "unset") return;
            var row = list.Chats.FirstOrDefault(item => item.Chat.Id == "gm:b");
            if (row is not null) firstSeen = row.DraftPreview;
        };
        var load = list.RefreshCommand.ExecuteAsync(null);
        await Until(() => list.Chats.Count != 0, "the cache on screen");
        // Only the cache is on screen: the provider's page has not come back.
        Check(!load.IsCompleted && list.Chats.Count == 4);
        var b = list.Chats.Single(item => item.Chat.Id == "gm:b");
        var changes = 0;
        b.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ChatItemViewModel.DraftPreview)) changes++; };
        Check(firstSeen == "Pick up bread" && b.DraftPreview == "Pick up bread" && b.Line is { Kind: RowSummary.Kind.Draft, Words: "Pick up bread" });
        Check(b.AccessibleName.Contains(", draft: Pick up bread.", StringComparison.Ordinal));
        var a = list.Chats.Single(item => item.Chat.Id == "gm:a");
        Check(a.DraftPreview is null && a.Line.Kind == RowSummary.Kind.Message && !a.AccessibleName.Contains("draft", StringComparison.Ordinal));
        Check(list.Chats.Count(row => row.DraftPreview is not null) == 1);
        f.Page.SetResult();
        await load;
        Check(changes == 0 && b.DraftPreview == "Pick up bread");
        // Counts and a duration only: no draft text in the list's diagnostic lines, and only this profile's drafts
        // counted.
        lock (lines) Check(lines.Count(line => line.StartsWith("drafts loaded ", StringComparison.Ordinal)) == 1 &&
            lines.Any(line => line.StartsWith("drafts loaded rows=1 ms=", StringComparison.Ordinal)) &&
            lines.All(line => !line.Contains("bread", StringComparison.Ordinal) && !line.Contains("Other", StringComparison.Ordinal)));
        Console.WriteLine("PASS List rows: a saved draft is on its row the first time the cached inbox draws it, before any service answers, and never changes after; another profile's drafts are neither shown nor counted");
    }

    // Typing in a conversation that is open never gives its row a draft line; leaving it does, once; sending in the one
    // now open changes nothing on its row.
    private static async Task ComposersAsync()
    {
        var f = await FixtureAsync();
        var profile = (await f.State.ProfileAsync())!;
        await f.State.WriteAsync(profile, "draft", "gm:b", new Draft("Saved for B", null, null));
        var drafts = new ComposerDrafts();
        using var list = new ChatListViewModel(new InboxState(f.Reader, f.State, f.Merges, null, drafts), merges: f.Merges, drafts: drafts);
        await list.RefreshCommand.ExecuteAsync(null);
        Check(Row(list, "gm:b").DraftPreview == "Saved for B");
        // A second composer, as a conversation window has, sharing the index.
        using var outbox = new Outbox(f.Sender, [], Step);
        using var main = new ComposerViewModel(f.Sender, outbox, null, f.State, null, drafts) { IsLive = true };
        var window = new ComposerViewModel(f.Sender, outbox, null, f.State, null, drafts);
        var a = Row(list, "gm:a");
        var aChanges = new List<string?>();
        a.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ChatItemViewModel.DraftPreview)) aChanges.Add(a.DraftPreview); };

        await main.SelectAsync("gm:a");
        main.Text = "Hello from A";
        main.Text = "Hello from A, still typing";
        // The pause in typing saves the draft; the open row shows nothing.
        await Until(() => drafts.For("gm:a") is not null, "the draft saved");
        Check(drafts.For("gm:a") == "Hello from A, still typing" && drafts.IsOpen("gm:a") && aChanges.Count == 0 && a.DraftPreview is null);

        await main.SelectAsync("gm:b");
        Check(aChanges.SequenceEqual(["Hello from A, still typing"]) && a.DraftPreview == "Hello from A, still typing");
        var b = Row(list, "gm:b");
        var bSeen = new List<string>();
        b.PropertyChanged += (_, args) => bSeen.Add(args.PropertyName ?? "");
        // B's saved draft is in the box, and B's row shows none of it while B is open.
        Check(main.Text == "Saved for B" && b.DraftPreview is null && !drafts.IsOpen("gm:a"));
        await main.SendCommand.ExecuteAsync(null);
        Check(f.Sender.Sends == 1 && main.Text == "" && drafts.For("gm:b") is null);
        Check(!bSeen.Contains(nameof(ChatItemViewModel.DraftPreview)) && !bSeen.Contains(nameof(ChatItemViewModel.Line)) && b.DraftPreview is null);

        // The other composer opening A hides A's line; closing it (as a window does) shows it again.
        await window.SelectAsync("gm:a");
        Check(a.DraftPreview is null && window.Text == "Hello from A, still typing");
        window.Dispose();
        Check(a.DraftPreview == "Hello from A, still typing");
        Console.WriteLine("PASS List rows: an open conversation's row never shows its draft, leaving it shows the saved draft in one change, and sending there changes nothing on its row");
    }

    // Switching conversations waits for the one left to be written. The one opened drops its draft line at the click,
    // not after that write; the one left shows its draft once the write is done.
    private static async Task OpeningAsync()
    {
        var f = await FixtureAsync();
        var profile = (await f.State.ProfileAsync())!;
        await f.State.WriteAsync(profile, "draft", "gm:b", new Draft("Saved for B", null, null));
        var drafts = new ComposerDrafts();
        using var list = new ChatListViewModel(new InboxState(f.Reader, f.State, f.Merges, null, drafts), merges: f.Merges, drafts: drafts);
        await list.RefreshCommand.ExecuteAsync(null);
        using var outbox = new Outbox(f.Sender, [], Step);
        using var main = new ComposerViewModel(f.Sender, outbox, null, f.State, null, drafts) { IsLive = true };
        await main.SelectAsync("gm:a");
        main.Text = "Left in A";
        var (a, b) = (Row(list, "gm:a"), Row(list, "gm:b"));
        var aSeen = new List<string?>();
        var bSeen = new List<string?>();
        a.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ChatItemViewModel.DraftPreview)) aSeen.Add(a.DraftPreview); };
        b.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ChatItemViewModel.DraftPreview)) bSeen.Add(b.DraftPreview); };
        Check(b.DraftPreview == "Saved for B");
        // A's draft write is held, as a busy store would hold it.
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Store.WriteGate = write.Task;
        var switching = main.SelectAsync("gm:b");
        Check(!switching.IsCompleted && b.DraftPreview is null && bSeen.SequenceEqual([(string?)null]) && a.DraftPreview is null && aSeen.Count == 0);
        f.Store.WriteGate = null;
        write.SetResult();
        await switching;
        Check(a.DraftPreview == "Left in A" && aSeen.SequenceEqual(["Left in A"]) && b.DraftPreview is null && bSeen.Count == 1 && main.Text == "Saved for B");
        Console.WriteLine("PASS List rows: the conversation opened drops its draft line at the click, before the one left is written; the one left then shows its draft once");
    }

    // A merged conversation open in the main window holds no send route until one is chosen, and may never choose one;
    // its row still shows no draft line from the moment it opens. A conversation window handing it back is held at once.
    private static async Task MergedOpenAsync()
    {
        var f = await FixtureAsync();
        var profile = (await f.State.ProfileAsync())!;
        await f.State.WriteAsync(profile, "draft", "ms:d", new Draft("Draft in D", null, null));
        var drafts = new ComposerDrafts();
        using var list = new ChatListViewModel(new InboxState(f.Reader, f.State, f.Merges, null, drafts), merges: f.Merges, drafts: drafts);
        await list.RefreshCommand.ExecuteAsync(null);
        var merged = Row(list, f.Merged);
        Check(merged.DraftPreview == "Draft in D");
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        list.FollowOpenConversation(history);
        var seen = new List<string?>();
        merged.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ChatItemViewModel.DraftPreview)) seen.Add(merged.DraftPreview); };
        // No composer at all: nothing holds a member, as when no route has been chosen yet.
        await history.OpenAsync(merged.Chat);
        Check(history.ActiveChatId == f.Merged && drafts.IsOpen(f.Merged) && !drafts.IsOpen("ms:d") && !drafts.IsOpen("gm:e"));
        Check(merged.DraftPreview is null && seen.SequenceEqual([(string?)null]));
        history.Deselect();
        Check(merged.DraftPreview == "Draft in D" && seen.SequenceEqual([null, "Draft in D"]));

        // Popped out: the window's composer holds it. Closing the window lets go, and the main window holds it in the
        // same turn, before its open has read anything; opening it then changes nothing on the row.
        using var outbox = new Outbox(f.Sender, [], Step);
        var window = new ComposerViewModel(f.Sender, outbox, null, f.State, null, drafts);
        drafts.Holding(window, f.Merged);
        Check(merged.DraftPreview is null);
        window.Dispose();
        list.HoldOpenConversation(f.Merged);
        Check(merged.DraftPreview is null && drafts.IsOpen(f.Merged));
        var before = seen.Count;
        await history.OpenAsync(merged.Chat);
        Check(merged.DraftPreview is null && seen.Count == before && history.ActiveChatId == f.Merged);
        history.Deselect();
        Check(merged.DraftPreview == "Draft in D" && !drafts.IsOpen(f.Merged));
        Console.WriteLine("PASS List rows: a merged conversation open in the main window shows no draft line before it has a route, and a window handing it back never shows it in between");
    }

    // The Drafts view: exactly the conversations with a draft, plus the one open there; a merged row shows its member's
    // draft; clearing the saved drafts empties every line and the view.
    private static async Task DraftsViewAsync()
    {
        var f = await FixtureAsync();
        var profile = (await f.State.ProfileAsync())!;
        await f.State.WriteAsync(profile, "draft", "gm:a", new Draft("Draft in A", null, null));
        await f.State.WriteAsync(profile, "draft", "ms:d", new Draft("Draft in D", "reply-id", "A reply"));
        var drafts = new ComposerDrafts();
        using var list = new ChatListViewModel(new InboxState(f.Reader, f.State, f.Merges, null, drafts), merges: f.Merges, drafts: drafts);
        await list.RefreshCommand.ExecuteAsync(null);
        Check(Row(list, f.Merged).DraftPreview == "Draft in D" && Row(list, "gm:a").DraftPreview == "Draft in A");

        list.Scope = InboxScope.Drafts;
        Check(list.Title == "Drafts" && list.FilterDescription == "Drafts");
        Check(Ids(list).SequenceEqual(new[] { "gm:a", f.Merged }.Order(StringComparer.Ordinal)));
        // Opening B from the Drafts view keeps nothing that is not listed; opening A holds A.
        list.HoldDraftChat("gm:b");
        Check(Ids(list).SequenceEqual(new[] { "gm:a", f.Merged }.Order(StringComparer.Ordinal)));
        using var outbox = new Outbox(f.Sender, [], Step);
        using var composer = new ComposerViewModel(f.Sender, outbox, null, f.State, null, drafts) { IsLive = true };
        await composer.SelectAsync("gm:a");
        list.HoldDraftChat("gm:a");
        Check(Row(list, "gm:a").DraftPreview is null && Ids(list).Contains("gm:a"));
        // Sending the draft from the Drafts view leaves the row where it is while it stays open.
        await composer.SendCommand.ExecuteAsync(null);
        Check(f.Sender.Sends == 1 && drafts.For("gm:a") is null && Ids(list).SequenceEqual(new[] { "gm:a", f.Merged }.Order(StringComparer.Ordinal)));
        // Opening something else lets it go.
        await composer.SelectAsync("ms:d");
        list.HoldDraftChat(f.Merged);
        Check(Ids(list).SequenceEqual([f.Merged]) && Row(list, f.Merged).DraftPreview is null);
        await composer.SelectAsync(null);
        list.HoldDraftChat(null);
        Check(Row(list, f.Merged).DraftPreview == "Draft in D");

        list.Scope = InboxScope.Inbox;
        await f.State.WriteAsync(profile, "draft", "gm:b", new Draft("Draft in B", null, null));
        drafts.Saved("gm:b", "Draft in B");
        Check(Row(list, "gm:b").DraftPreview == "Draft in B");
        Check(await composer.ClearSavedDraftsAsync());
        Check(list.Chats.All(row => row.DraftPreview is null) && (await f.State.ReadCategoryAsync<Draft>("draft")).Count == 0);
        list.Scope = InboxScope.Drafts;
        Check(list.Chats.Count == 0);
        Console.WriteLine("PASS List rows: the Drafts view lists drafted rows and the one open there, a merged row shows its member's draft, and clearing drafts empties them all");
    }

    // The saved list cache is written from the conversations' summaries, which never carry a draft.
    private static async Task CacheAsync()
    {
        var f = await FixtureAsync();
        var profile = (await f.State.ProfileAsync())!;
        await f.State.WriteAsync(profile, "draft", "gm:c", new Draft("Secret " + Sentinel, null, null));
        var drafts = new ComposerDrafts();
        using var list = new ChatListViewModel(new InboxState(f.Reader, f.State, f.Merges, null, drafts), merges: f.Merges, drafts: drafts);
        await list.RefreshCommand.ExecuteAsync(null);
        drafts.Saved("gm:a", "Another " + Sentinel);
        Check(list.Chats.Count(row => row.DraftPreview?.Contains(Sentinel, StringComparison.Ordinal) == true) == 2);
        // A second load writes the list again, with both drafts showing.
        await list.RefreshCommand.ExecuteAsync(null);
        var draftKey = PrivateState.KeyOf(profile, "draft", "gm:c");
        var sentinel = Encoding.UTF8.GetBytes(Sentinel);
        byte[] draft;
        byte[][] rows;
        lock (f.Store.Values)
        {
            draft = f.Store.Values[draftKey];
            rows = f.Store.Values.Where(row => row.Key.StartsWith(SavedChatList.Category + ":", StringComparison.Ordinal)).Select(row => row.Value).ToArray();
        }
        // The search works (it finds the draft row), and the saved list's rows hold no trace of either draft.
        Check(draft.AsSpan().IndexOf(sentinel) >= 0 && rows.Length > 0 && rows.All(row => row.AsSpan().IndexOf(sentinel) < 0));
        var saved = (await new SavedChatList(f.State).ReadAsync(profile))!;
        Check(saved.Select(chat => chat.Id).Order(StringComparer.Ordinal).SequenceEqual(f.Reader.Chats.Select(chat => chat.Id).Order(StringComparer.Ordinal)));
        Console.WriteLine("PASS List rows: the saved list cache holds every conversation and no draft text");
    }

    private static void TypingLinger()
    {
        var typing = new ListTyping();
        var t0 = At;
        // Start then stop, and nothing arrives: the words stay exactly 1.5 s.
        Check(typing.Apply(Update("gm:a", t0.AddSeconds(5), "Sam"), t0) == "gm:a" && typing.Text("gm:a") == "typing…");
        Check(typing.Apply(Update("gm:a", null), t0.AddSeconds(1)) is null && typing.Text("gm:a") == "typing…");
        Check(typing.Tick(t0.AddSeconds(2.49)).Count == 0 && typing.Text("gm:a") == "typing…");
        Check(typing.Tick(t0.AddSeconds(2.5)).SequenceEqual(["gm:a"]) && typing.Text("gm:a") is null && typing.IsEmpty);

        // Start, stop, and the message arrives 0.4 s later: the words go then, not 1.1 s after.
        typing.Apply(Update("gm:b", t0.AddSeconds(5), "Sam"), t0);
        typing.Apply(Update("gm:b", null), t0.AddSeconds(1));
        Check(typing.Activity("gm:b") && typing.Text("gm:b") is null && typing.IsEmpty);
        Check(typing.Tick(t0.AddSeconds(3)).Count == 0 && typing.Text("gm:b") is null);
        // The message arriving while the stop has not: the words go the moment the stop comes, with no linger.
        typing.Apply(Update("gm:b", t0.AddSeconds(15), "Sam"), t0.AddSeconds(10));
        Check(!typing.Activity("gm:b") && typing.Text("gm:b") == "typing…");
        Check(typing.Apply(Update("gm:b", null), t0.AddSeconds(10.2)) == "gm:b" && typing.Text("gm:b") is null && typing.IsEmpty);

        // Typing that runs out with no stop ends when it ran out, and lingers from there.
        typing.Apply(Update("gm:c", t0.AddSeconds(5), "Sam"), t0);
        Check(typing.Tick(t0.AddSeconds(4.9)).Count == 0 && typing.Text("gm:c") == "typing…");
        Check(typing.Tick(t0.AddSeconds(5.2)).Count == 0 && typing.Text("gm:c") == "typing…");
        Check(typing.Tick(t0.AddSeconds(6.5)).SequenceEqual(["gm:c"]) && typing.Text("gm:c") is null && typing.IsEmpty);
        // Already over when it arrives: nothing shows.
        Check(typing.Apply(Update("gm:d", t0, "Sam"), t0.AddSeconds(1)) is null && typing.IsEmpty);
        Console.WriteLine("PASS List rows: typing lingers exactly 1.5 s after it ends, goes at once when the message arrives, and ends on its own when it runs out");
    }

    private static void TypingWords()
    {
        var groups = new HashSet<string> { "gm:group" };
        var typing = new ListTyping(isGroup: groups.Contains);
        typing.Apply(Update("gm:group", At.AddSeconds(5), "Sam Rivera"), At);
        Check(typing.Text("gm:group") == "Sam is typing…");
        typing.Apply(Update("gm:group", At.AddSeconds(5), "Sam Rivera", "Alex Morgan"), At);
        Check(typing.Text("gm:group") == "Sam and Alex are typing…");
        typing.Apply(Update("gm:group", At.AddSeconds(5), "Sam Rivera", "Alex Morgan", "Jo"), At);
        Check(typing.Text("gm:group") == "3 people are typing…");
        typing.Apply(Update("gm:one", At.AddSeconds(5), "Sam Rivera"), At);
        Check(typing.Text("gm:one") == "typing…");
        Check(ListTyping.FirstName("  ") == "Someone" && ListTyping.Words([], group: true) == "typing…");
        Console.WriteLine("PASS List rows: one-to-one rows say typing…, groups name one or two people by first name and count three or more");
    }

    // Through the list: a merged member's typing shows on the merged row; the row's message arriving ends the words in
    // the same pass, so the old preview is never shown again in between.
    private static async Task TypingRowsAsync()
    {
        var f = await FixtureAsync();
        var drafts = new ComposerDrafts();
        using var list = new ChatListViewModel(new InboxState(f.Reader, f.State, f.Merges, null, drafts, follower: new NamedRows()), merges: f.Merges, drafts: drafts);
        await list.RefreshCommand.ExecuteAsync(null);
        var typing = new ListTyping(f.Merges.DisplayId);
        list.RowActivity += (_, row) => { if (typing.Activity(row)) list.SetTyping(row, typing.Text(row)); };

        var merged = typing.Apply(Update("ms:d", At.AddSeconds(5), "Dana"), At);
        Check(merged == f.Merged);
        list.SetTyping(merged!, typing.Text(merged!));
        Check(Row(list, f.Merged).TypingText == "typing…" && Row(list, f.Merged).Line is { Kind: RowSummary.Kind.Typing, Words: "typing…" } && list.TypingRows == 1);
        // Typing does not change what a screen reader hears for the row.
        Check(!Row(list, f.Merged).AccessibleName.Contains("typing", StringComparison.Ordinal));
        // A service filter lists the merged row itself, never its members as rows of their own, so the words stay
        // there.
        var filter = list.SelectedFilter;
        list.SelectedFilter = new ChatFilter("Messenger", Network: "Messenger");
        Check(Ids(list).SequenceEqual([f.Merged]) && Row(list, f.Merged).TypingText == "typing…");
        list.SelectedFilter = filter;

        var a = Row(list, "gm:a");
        var old = a.Line.Words;
        var seen = new List<RowSummary.Line>();
        a.PropertyChanged += (_, _) => seen.Add(a.Line);
        list.SetTyping("gm:a", typing.Text(typing.Apply(Update("gm:a", At.AddSeconds(5), "Sam"), At)!));
        typing.Apply(Update("gm:a", null), At.AddSeconds(1));
        Check(typing.Text("gm:a") == "typing…" && a.TypingText == "typing…");
        // The reply arrives 0.4 s later, as a realtime change the list reads back.
        f.Reader.Chats = f.Reader.Chats.Select(chat => chat.Id == "gm:a" ? chat with { LastActivity = At.AddMinutes(1), Preview = Message("gm:a", "The new reply") } : chat).ToArray();
        await list.Inbox.ApplyEventsAsync([new RealtimeEvent(RealtimeKind.MessageChanged, "gm:a", IsNewMessage: true)], false, CancellationToken.None);
        Check(a.Line.Words.Contains("The new reply", StringComparison.Ordinal) && a.TypingText == "" && typing.Text("gm:a") is null && list.TypingRows == 1);
        // Never the old preview with the words gone.
        Check(seen.Count > 0 && !seen.Any(line => line.Kind == RowSummary.Kind.Message && line.Words == old));
        // A row rebuilt while someone types keeps the words.
        list.Inbox.Publish();
        Check(Row(list, f.Merged).TypingText == "typing…");
        list.SetTyping(f.Merged, null);
        Check(Row(list, f.Merged).TypingText == "" && list.TypingRows == 0);
        Console.WriteLine("PASS List rows: a merged member's typing shows on the merged row, in a filtered view too, and the arriving message replaces the words without the old preview in between");
    }

    private sealed record Draft(string Text, string? ReplyId, string? ReplyPreview);

    private sealed class Fixture
    {
        public required Store Store;
        public required PrivateState State;
        public required MergedConversations Merges;
        public required Reader Reader;
        public required Sender Sender;
        public required TaskCompletionSource Page;
        public required string Merged;
    }

    private static async Task<Fixture> FixtureAsync(bool holdPage = false)
    {
        var store = new Store();
        var state = new PrivateState(store, new ProfileTokens());
        var chats = new[] { Chat("gm:a", 1), Chat("gm:b", 2), Chat("gm:c", 3), Chat("ms:d", 4, "Messenger"), Chat("gm:e", 5) };
        var merges = new MergedConversations(state);
        var merged = await merges.MergeAsync("Dana", [chats[3], chats[4]]);
        var page = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!holdPage) page.SetResult();
        return new() { Store = store, State = state, Merges = merges, Reader = new Reader { Chats = chats, Page = page }, Sender = new Sender(), Page = page, Merged = merged };
    }

    private static ChatItemViewModel Row(ChatListViewModel list, string id) => list.Chats.Single(row => row.Chat.Id == id);
    private static IEnumerable<string> Ids(ChatListViewModel list) => list.Chats.Select(row => row.Chat.Id).Order(StringComparer.Ordinal);
    private static ChatSummary Chat(string id, int minutes, string network = "Google Messages") => new(id, network == "Messenger" ? "m" : "a", "Synthetic " + id, network,
        "single", At.AddMinutes(-minutes), 0, false, false, false, false, null, Message(id, "Old message in " + id), [], null, null, ChatCapabilities.Unknown,
        [new(id + ":person", "Synthetic person")], 1);
    private static ChatMessage Message(string chat, string text) => new(chat + ":m:" + text.Length, chat, "sender", "Synthetic", At, "m", text, "text",
        false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    private static TypingUpdate Update(string chat, DateTimeOffset? until, params string[] names) =>
        new(chat, until is null ? [] : names.Select(name => new TypingParticipant(chat + ":" + name, name, until.Value)).ToArray());
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"List row assertion failed at ListRowChecks.cs:{line}"); }

    private sealed class Reader : IChatReader
    {
        public ChatSummary[] Chats = [];
        public TaskCompletionSource Page = new();
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            await Page.Task;
            return new Page<ChatSummary>(Chats, false, null, null);
        }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
    private sealed class Sender : IMessageSender
    {
        public int Sends;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Sends); return Task.FromResult(new SendReceipt(chatId, "pending:" + Sends)); }
        // Never asked in these checks: a lookup would mean something treated a send as uncertain.
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unavailable, $"not in these checks");
    }
    private sealed class ProfileTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-list-rows");
    }
    private sealed class Store : IPrivateStateStore
    {
        public readonly Dictionary<string, byte[]> Values = [];
        // While set, a write waits for it: a store busy with another write, as the real one's single gate can be.
        public Task? WriteGate;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (Values) return Task.FromResult(Values.GetValueOrDefault(key)); }
        public async Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            if (WriteGate is { } gate) await gate;
            lock (Values) Values[key] = value;
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (Values) Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (Values) return Task.FromResult<IReadOnlyList<string>>(Values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()); }
    }
}
