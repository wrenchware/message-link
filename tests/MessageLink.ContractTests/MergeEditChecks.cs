using System.Collections.Specialized;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Editing a merged conversation after it is made: taking one conversation back out (the undo for adding it), the quiet
// caution when the conversations chosen carry different phone numbers, and a timed mute on the merged row. All local.
internal static class MergeEditChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await RemoveKeepsGroupAsync();
        await RemoveSendingRouteAsync();
        await RemoveVoiceMemberAsync();
        await RemoveSameVoicePersonAsync();
        await RemoveRefusalsAsync();
        await DropMembersAsync();
        await WithoutMembersCursorAsync();
        await HeaderFollowsMembershipAsync();
        PhonesDiffer();
        await GroupMuteAsync();
    }

    private static async Task RemoveKeepsGroupAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:ka", "Google Messages"); var b = Chat("messenger:kb", "Messenger"); var c = Chat("instagram:kc", "Instagram");
        var id = await f.Merges.MergeAsync("Alex", [a, b, c]);
        var snooze = At.AddDays(1);
        await f.Merges.SetAsync(id, g => g with { Pinned = true, Muted = true, Archived = true, SnoozedUntil = snooze });
        await f.Merges.RememberSendingRouteAsync(id, b.Id);
        var writes = f.Store.Writes;
        var removed = await f.Merges.RemoveMemberAsync(id, c.Id);
        Check(f.Store.Writes == writes + 1 && removed.SequenceEqual([c.Id]));
        var reloaded = new MergedConversations(f.State);
        await reloaded.EnsureLoadedAsync();
        foreach (var merges in new[] { f.Merges, reloaded })
            Check(merges.Find(id) is { Title: "Alex", Pinned: true, Muted: true, Archived: true, MutedUntil: null } kept && kept.SnoozedUntil == snooze &&
                kept.Members.Select(m => m.Id).SequenceEqual([a.Id, b.Id]) && kept.SendingRoute?.ChatId == b.Id);
        var rows = f.Merges.Project([a, b, c]);
        Check(rows.Single(r => r.Id == c.Id).MergedIntoChatId is null && rows.Where(r => r.Id != c.Id && r.Id != id).All(r => r.MergedIntoChatId == id));
        Check(f.Merges.DisplayId(c.Id) == c.Id && rows.Single(r => r.Id == id).MemberChatIds.SequenceEqual([a.Id, b.Id]));
        // Not forgotten: the conversation is known to the merges as an ordinary row, and can be merged again.
        Check(f.Merges.Source(c.Id)?.Id == c.Id && MergedConversations.CanMerge(c) && !f.Merges.CanRemoveMember(id));
        Console.WriteLine("PASS Removing one of three keeps the merged name, pin, mute, archive, snooze and sending choice in one write; the removed one is a row again");
    }

    private static async Task RemoveSendingRouteAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:ra", "Google Messages"); var b = Chat("messenger:rb", "Messenger"); var c = Chat("instagram:rc", "Instagram");
        var id = await f.Merges.MergeAsync("Route", [a, b, c]);
        await f.Merges.RememberSendingRouteAsync(id, b.Id);
        var writes = f.Store.Writes;
        await f.Merges.RemoveMemberAsync(id, b.Id);
        Check(f.Store.Writes == writes + 1 && f.Merges.Find(id)?.SendingRoute is null);
        var reloaded = new MergedConversations(f.State);
        await reloaded.EnsureLoadedAsync();
        Check(reloaded.Find(id) is { SendingRoute: null } group && group.Members.Select(m => m.Id).SequenceEqual([a.Id, c.Id]));
        Console.WriteLine("PASS Removing the conversation the sending choice named clears the choice in the same write");
    }

    // A Voice call member takes in the person's other call records on that account and a text route made up for it.
    // They leave with it; another Voice account's member for the same person keeps its own.
    private static async Task RemoveVoiceMemberAsync()
    {
        var f = new Fixture();
        const string first = "0123456789abcdef", second = "fedcba9876543210";
        ChatSummary Call(string key, string id, int minute) => Chat($"gvoice:{key}:{id}", "Google Voice") with
        {
            AccountId = "gvoice:" + key, IsCallHistory = true, Participants = [new($"gvoice:{key}:person:+15550101234", "Synthetic person")],
            Preview = Message($"gvoice:{key}:{id}", "call-" + id, minute) with { CallKind = "missed", Type = "system" }
        };
        var google = Chat("google-direct:va", "Google Messages");
        var call = Call(first, "c.1", 1); var olderCall = Call(first, "c.2", 0);
        var otherCall = Call(second, "c.9", 2); var otherOlder = Call(second, "c.10", 0);
        var id = await f.Merges.MergeAsync("Voice", [google, call, otherCall]);
        f.Merges.Observe([google, call, olderCall, otherCall, otherOlder]);
        var text = GoogleVoiceModels.TextRouteForCall(call)!.Id; var otherText = GoogleVoiceModels.TextRouteForCall(otherCall)!.Id;
        Check(f.Merges.Members(id).Select(m => m.Id).ToHashSet().SetEquals([google.Id, call.Id, olderCall.Id, otherCall.Id, otherOlder.Id, text, otherText]));
        await f.Merges.RememberSendingRouteAsync(id, text);
        var writes = f.Store.Writes;
        var removed = await f.Merges.RemoveMemberAsync(id, call.Id);
        Check(f.Store.Writes == writes + 1 && removed.ToHashSet().SetEquals([call.Id, olderCall.Id, text]));
        Check(f.Merges.Find(id)?.SendingRoute is null &&
            f.Merges.Members(id).Select(m => m.Id).ToHashSet().SetEquals([google.Id, otherCall.Id, otherOlder.Id, otherText]));
        var rows = f.Merges.Project([google, call, olderCall, otherCall, otherOlder]);
        Check(rows.Where(r => r.Id == call.Id || r.Id == olderCall.Id).All(r => r.MergedIntoChatId is null) &&
            rows.Where(r => r.Id == otherCall.Id || r.Id == otherOlder.Id || r.Id == google.Id).All(r => r.MergedIntoChatId == id));
        // A record that joined through a Voice member is not the user's choice to take out on its own.
        await Throws(() => f.Merges.RemoveMemberAsync(id, otherOlder.Id));
        Console.WriteLine("PASS Removing a Voice call member takes its call records and text route with it, clears a choice of that route, and leaves another account's member whole");
    }

    // Two chosen members of one Voice account and person: whichever stays takes the other straight back in, so taking
    // one out takes both. When that would leave fewer than two, the removal is refused and nothing is written.
    private static async Task RemoveSameVoicePersonAsync()
    {
        var f = new Fixture();
        const string key = "0123456789abcdef";
        ChatSummary Call(string id, int minute) => Chat($"gvoice:{key}:{id}", "Google Voice") with
        {
            AccountId = "gvoice:" + key, IsCallHistory = true, Participants = [new($"gvoice:{key}:person:+15550101234", "Synthetic person")],
            Preview = Message($"gvoice:{key}:{id}", "call-" + id, minute) with { CallKind = "missed", Type = "system" }
        };
        var google = Chat("google-direct:sa", "Google Messages"); var messenger = Chat("messenger:sb", "Messenger");
        var call = Call("s.1", 1); var older = Call("s.2", 0);
        var id = await f.Merges.MergeAsync("Same person", [google, messenger, call, older]);
        f.Merges.Observe([google, messenger, call, older]);
        var text = GoogleVoiceModels.TextRouteForCall(call)!.Id;
        var writes = f.Store.Writes;
        var removed = await f.Merges.RemoveMemberAsync(id, call.Id);
        Check(f.Store.Writes == writes + 1 && removed.ToHashSet().SetEquals([call.Id, older.Id, text]));
        Check(f.Merges.Find(id)!.Members.Select(m => m.Id).SequenceEqual([google.Id, messenger.Id]) &&
            f.Merges.Members(id).Select(m => m.Id).ToHashSet().SetEquals([google.Id, messenger.Id]));
        Check(f.Merges.DisplayId(call.Id) == call.Id && f.Merges.DisplayId(older.Id) == older.Id);

        var three = await f.Merges.MergeAsync("Three", [Chat("google-direct:sc", "Google Messages"), call, older]);
        writes = f.Store.Writes;
        Check(f.Merges.CanRemoveMember(three));
        await Throws(() => f.Merges.RemoveMemberAsync(three, older.Id), "Unmerge instead");
        Check(f.Store.Writes == writes && f.Merges.Find(three)?.Members.Length == 3);
        Console.WriteLine("PASS Removing one of two chosen members of the same Voice person takes both out, and is refused when fewer than two would stay");
    }

    private static async Task RemoveRefusalsAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:xa", "Google Messages"); var b = Chat("messenger:xb", "Messenger"); var c = Chat("instagram:xc", "Instagram");
        var d = Chat("google-direct:xd", "Google Messages"); var e = Chat("messenger:xe", "Messenger");
        var pair = await f.Merges.MergeAsync("Pair", [a, b]);
        var three = await f.Merges.MergeAsync("Three", [c, d, e]);
        var writes = f.Store.Writes;
        Check(!f.Merges.CanRemoveMember(pair) && f.Merges.CanRemoveMember(three) && !f.Merges.CanRemoveMember("merged:missing"));
        await Throws(() => f.Merges.RemoveMemberAsync(pair, a.Id), "Unmerge instead");
        await Throws(() => f.Merges.RemoveMemberAsync(three, a.Id), "Unmerge instead");
        await Throws(() => f.Merges.RemoveMemberAsync(three, "google-direct:stranger"), "Unmerge instead");
        await Throws(() => f.Merges.RemoveMemberAsync("merged:missing", c.Id));
        f.Tokens.Profile = "different-profile";
        await Throws(() => f.Merges.RemoveMemberAsync(three, c.Id));
        f.Tokens.Profile = "synthetic-profile";
        await f.Merges.EnsureLoadedAsync();
        Check(f.Store.Writes == writes && f.Merges.Find(pair)?.Members.Length == 2 && f.Merges.Find(three)?.Members.Length == 3);
        Console.WriteLine("PASS Removal refuses a merge of two, a conversation that is not a member, a missing merge and another profile, writing nothing");
    }

    // The open merged conversation loses the rows of what left in one render, reads nothing to do it, and pages on
    // across the members that stay only. The saved copy trimmed the same way opens without them. (Marking read is the
    // view's work, not the view model's, so nothing here could mark anything read.)
    private static async Task DropMembersAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:da", "Google Messages"); var b = Chat("messenger:db", "Messenger"); var c = Chat("instagram:dc", "Instagram");
        var chats = new[] { a, b, c };
        f.Backend.Chats = chats;
        foreach (var chat in chats) f.Backend.Rows[chat.Id] = [];
        for (var n = 0; n < 180; n++) f.Backend.Rows[chats[n % 3].Id].Add(Message(chats[n % 3].Id, "m" + n, n));
        var id = await f.Merges.MergeAsync("Paged", chats);
        var cache = new ConversationCache(f.State);
        using var history = new ConversationViewModel(f.Reader, cache, merges: f.Merges);
        await history.OpenAsync(a);
        Check(history.IsMerged && history.HasMore && history.Messages.Count >= 30 && history.SendChatId == c.Id &&
            history.Messages.Any(m => m.Message.ChatId == c.Id));
        var before = history.Messages.Select(m => MessageIdentity.Key(m.Message)).ToArray();
        var kept = history.Messages.Where(m => m.Message.ChatId != c.Id).Select(m => MessageIdentity.Key(m.Message)).ToArray();
        var removed = (await f.Merges.RemoveMemberAsync(id, c.Id)).ToHashSet(StringComparer.Ordinal);
        cache.Remove(id);
        var actions = new List<NotifyCollectionChangedAction>();
        history.Messages.CollectionChanged += Record;
        var reads = f.Backend.PageReads.Count; var details = f.Backend.DetailReads.Values.Sum();
        history.DropMembers(removed);
        history.Messages.CollectionChanged -= Record;
        Check(removed.SetEquals([c.Id]) && actions.Count > 0 && actions.All(action => action == NotifyCollectionChangedAction.Remove));
        Check(history.Messages.Select(m => MessageIdentity.Key(m.Message)).SequenceEqual(kept) && kept.Length < before.Length);
        Check(f.Backend.PageReads.Count == reads && f.Backend.DetailReads.Values.Sum() == details);
        Check(history.SendChatId is { } route && route != c.Id && !history.Members.Any(m => m.Id == c.Id));
        Console.WriteLine("PASS DropMembers takes only the removed conversation's rows away in one render, reading nothing and moving the sending choice off it");

        await history.ReloadMembershipAsync();
        while (history.HasMore && !history.OlderLoadFailed) await history.LoadOlderCommand.ExecuteAsync(null);
        Check(!history.OlderLoadFailed && f.Backend.PageReads.Skip(reads).All(read => read.Chat != c.Id));
        Check(history.Messages.Count == 120 && history.Messages.All(m => m.Message.ChatId != c.Id) &&
            history.Messages.Select(m => MessageIdentity.Key(m.Message)).Distinct().Count() == 120);
        Console.WriteLine("PASS After a removal the merged history reloads and pages to its end without asking the removed conversation");

        // A saved copy taken while the conversation still held it, trimmed as the window trims it, opens without its
        // rows.
        var stale = new HistorySnapshot(f.Merges.Summary(id) with { MemberChatIds = [a.Id, b.Id, c.Id] },
            [.. chats.SelectMany(chat => f.Backend.Rows[chat.Id]).OrderBy(m => m.Timestamp)], null, false, new HashSet<string>());
        await cache.SaveAsync(ConversationViewModel.WithoutMembers(stale, removed));
        using var cold = new ConversationViewModel(f.Reader, new ConversationCache(f.State), merges: f.Merges);
        var drawn = new List<string>();
        // A whole history arrives as one Reset (FillableCollection), whose rows are the collection itself.
        cold.Messages.CollectionChanged += (_, e) => drawn.AddRange((e.NewItems?.OfType<MessageItemViewModel>() ??
            (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset ? cold.Messages : [])).Select(row => row.Message.ChatId));
        await cold.OpenAsync(a);
        Check(drawn.Count > 0 && !drawn.Contains(c.Id) && cold.Messages.All(m => m.Message.ChatId != c.Id));
        Console.WriteLine("PASS A merged history saved before a removal, trimmed, never draws the removed conversation on the next open");

        void Record(object? sender, NotifyCollectionChangedEventArgs e) => actions.Add(e.Action);
    }

    // The paging token itself, not the merged reader's own clean-up when it next pages, is what keeps a removed
    // conversation out: its stream and its rows waiting in the calls stream go, the member list matches the merge as it
    // now stands, and whether there is more to load is worked out from what stays.
    private static async Task WithoutMembersCursorAsync()
    {
        var f = new Fixture();
        const string first = "0123456789abcdef", second = "fedcba9876543210";
        ChatSummary Call(string key, string id, int minute) => Chat($"gvoice:{key}:{id}", "Google Voice") with
        {
            AccountId = "gvoice:" + key, IsCallHistory = true, Participants = [new($"gvoice:{key}:person:+15550101234", "Synthetic person")],
            Preview = Message($"gvoice:{key}:{id}", "call-" + id, minute) with { CallKind = "missed", Type = "system" }
        };
        var google = Chat("google-direct:wa", "Google Messages");
        var call = Call(first, "w.1", 2); var olderCall = Call(first, "w.2", 0);
        var otherCall = Call(second, "w.9", 3); var otherOlder = Call(second, "w.10", 1);
        var text = GoogleVoiceModels.TextRouteForCall(call)!.Id; var otherText = GoogleVoiceModels.TextRouteForCall(otherCall)!.Id;
        f.Backend.Rows[google.Id] = [.. Enumerable.Range(100, 100).Select(n => Message(google.Id, "g" + n, n))];
        f.Backend.Rows[text] = [.. Enumerable.Range(10, 3).Select(n => Message(text, "t" + n, n))];
        f.Backend.Rows[otherText] = [.. Enumerable.Range(20, 3).Select(n => Message(otherText, "o" + n, n))];
        var id = await f.Merges.MergeAsync("Cursor", [google, call, otherCall]);
        f.Merges.Observe([google, call, olderCall, otherCall, otherOlder]);
        var page = await f.Reader.GetMessagesAsync(id);
        static MergedChatReader.MergeCursor Decode(string token) =>
            System.Text.Json.JsonSerializer.Deserialize<MergedChatReader.MergeCursor>(Convert.FromBase64String(token))!;
        var had = Decode(page.OldestCursor!);
        // The token as read holds what the removal must take out, so the checks below are not empty.
        Check(page.HasMore && had.Streams.Any(s => s.ChatId == text) && had.Streams.Single(s => s.ChatId == "calls").Buffer
            .Select(m => m.ChatId).ToHashSet().SetEquals([call.Id, olderCall.Id, otherCall.Id, otherOlder.Id]));
        var snapshot = new HistorySnapshot(f.Merges.Summary(id), page.Items, page.OldestCursor, page.HasMore, new HashSet<string>(),
            UnavailableSources: [text, otherText]);
        var removed = (await f.Merges.RemoveMemberAsync(id, call.Id)).ToHashSet(StringComparer.Ordinal);
        var trimmed = ConversationViewModel.WithoutMembers(snapshot, removed);
        var cursor = Decode(trimmed.Cursor!);
        Check(removed.SetEquals([call.Id, olderCall.Id, text]) && trimmed.HasMore);
        Check(cursor.Streams.All(s => !removed.Contains(s.ChatId)) && cursor.Streams.Any(s => s.ChatId == otherText) &&
            cursor.Streams.Single(s => s.ChatId == "calls").Buffer.Select(m => m.ChatId).ToHashSet().SetEquals([otherCall.Id, otherOlder.Id]));
        // The same member list the reader now works from, so it pages the token as it stands with nothing to reconcile.
        Check(cursor.Members.SequenceEqual(f.Merges.Members(id).Select(m => m.Id).Order(StringComparer.Ordinal)));
        Check(trimmed.Messages.All(m => !removed.Contains(m.ChatId)) && !trimmed.Chat.MemberChatIds.Any(removed.Contains) &&
            trimmed.UnavailableSources!.SequenceEqual([otherText]));
        var reads = f.Backend.PageReads.Count;
        var older = await f.Reader.GetMessagesAsync(id, trimmed.Cursor);
        Check(f.Backend.PageReads.Skip(reads).All(read => !removed.Contains(read.Chat)) && older.Items.All(m => !removed.Contains(m.ChatId)) &&
            older.Items.Any(m => m.ChatId == otherCall.Id) && older.Items.Any(m => m.ChatId == otherText));

        // Only the conversation that left had anything older: once it goes there is nothing more to load, and the open
        // view says so at once rather than offering to load earlier messages that are not there.
        var g = new Fixture();
        var a = Chat("google-direct:ha", "Google Messages"); var b = Chat("messenger:hb", "Messenger"); var c = Chat("instagram:hc", "Instagram");
        g.Backend.Chats = [a, b, c];
        // Small enough that the newest page holds all of it and of b: a merge's page ends where c runs out (30 rows or
        // more).
        g.Backend.Rows[a.Id] = [.. Enumerable.Range(100, 30).Select(n => Message(a.Id, "a" + n, n))];
        g.Backend.Rows[b.Id] = [.. Enumerable.Range(170, 5).Select(n => Message(b.Id, "b" + n, n))];
        g.Backend.Rows[c.Id] = [.. Enumerable.Range(0, 100).Select(n => Message(c.Id, "c" + n, n))];
        var merged = await g.Merges.MergeAsync("Ends", [a, b, c]);
        using var history = new ConversationViewModel(g.Reader, new ConversationCache(g.State), merges: g.Merges);
        await history.OpenAsync(a);
        Check(history.HasMore && history.Messages.Count == 52 && history.Messages.Count(m => m.Message.ChatId == c.Id) == 17);
        var gone = (await g.Merges.RemoveMemberAsync(merged, c.Id)).ToHashSet(StringComparer.Ordinal);
        var before = g.Backend.PageReads.Count;
        history.DropMembers(gone);
        Check(!history.HasMore && history.Messages.Count == 35 && history.Messages.All(m => m.Message.ChatId != c.Id) &&
            g.Backend.PageReads.Count == before);
        Console.WriteLine("PASS The paging token loses a removed conversation's stream and its waiting call records, and says there is no more when only it had more");
    }

    // The open merged conversation's header counts the conversations it links as Details lists them, and says the new
    // number the moment one is added or taken out. Counting distinct networks would leave a fifth conversation on a
    // service already linked (the person's other number, another account) saying four while Details lists five.
    private static async Task HeaderFollowsMembershipAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:na", "Google Messages"); var b = Chat("messenger:nb", "Messenger");
        var c = Chat("instagram:nc", "Instagram"); var d = Chat("gvoice:nd", "Google Voice");
        var e = Chat("google-direct:ne", "Google Messages");
        var chats = new[] { a, b, c, d, e };
        f.Backend.Chats = chats;
        foreach (var chat in chats) f.Backend.Rows[chat.Id] = [Message(chat.Id, chat.Id + ":m", 1)];
        var id = await f.Merges.MergeAsync("Header", [a, b, c, d]);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(f.State), merges: f.Merges);
        await history.OpenAsync(a);
        Check(history.IsMerged && history.Subtitle == "4 linked conversations" &&
            history.SubtitleDetail == "4 linked conversations · Google Messages · Messenger · Instagram · Google Voice");

        await f.Merges.AddMembersAsync(id, [e]);
        var reload = history.ReloadMembershipAsync();
        // Said before the read comes back, so a slow or failed read cannot leave the old number up.
        Check(history.Subtitle == "5 linked conversations" && history.Accounts.Count == 5);
        await reload;
        Check(history.Subtitle == "5 linked conversations" && history.SubtitleDetail == "5 linked conversations · Google Messages · Messenger · Instagram · Google Voice");

        var removed = (await f.Merges.RemoveMemberAsync(id, e.Id)).ToHashSet(StringComparer.Ordinal);
        history.DropMembers(removed);
        Check(history.Subtitle == "4 linked conversations");
        await history.ReloadMembershipAsync();
        Check(history.Subtitle == "4 linked conversations" && history.Accounts.Count == 4 && history.LinkedCount == 4);
        Console.WriteLine("PASS A merged header counts each linked conversation, a second one on the same service included, and follows an add and a removal at once");

        // A Voice person's call records and the text route made up for them are one conversation, as in Details.
        const string key = "0123456789abcdef";
        ChatSummary Call(string callId, int minute) => Chat($"gvoice:{key}:{callId}", "Google Voice") with
        {
            AccountId = "gvoice:" + key, IsCallHistory = true, Participants = [new($"gvoice:{key}:person:+15550101234", "Synthetic person")],
            Preview = Message($"gvoice:{key}:{callId}", "call-" + callId, minute) with { CallKind = "missed", Type = "system" }
        };
        var g = new Fixture();
        var call = Call("h.1", 1); var older = Call("h.2", 0);
        var voice = await g.Merges.MergeAsync("Voice", [Chat("google-direct:hv", "Google Messages"), call]);
        g.Merges.Observe([call, older]);
        var members = g.Merges.Members(voice);
        Check(members.Count == 4 && ConversationHeaderText.Merged(members, g.Merges.ServiceRouteLabel, null) == ("2 linked conversations", "2 linked conversations · Google Messages · Google Voice"));
        Check(ConversationHeaderText.Merged(members, g.Merges.ServiceRouteLabel, "Google Voice").Subtitle == "Google Voice only · 2 linked conversations");
        Console.WriteLine("PASS A Voice person's calls, voicemail and texts count once in a merged header");

        // The person's number leads, an RCS conversation's first whatever order the merge lists them in;
        // another number is counted, and every one is in the tooltip. With no number, a handle; with neither, the count.
        ChatSummary Person(string id, string network, string? transport, string? phone, string? handle = null) => Chat(id, network) with
        { ExpectedTransport = transport, Participants = [new(id + ":person", "Synthetic person", Phone: phone, Username: handle)] };
        var sms = Person("google-direct:n1", "Google Messages", "SMS", "+15550100002");
        var rcs = Person("google-direct:n2", "Google Messages", "RCS", "+15550100001");
        var voiceText = Person("gvoice:n3", "Google Voice", null, "15550100001");
        var messenger = Person("messenger:n4", "Messenger", null, null, "synthetic.person");
        static string Label(ChatSummary chat) => chat.Network;
        var header = ConversationHeaderText.Merged([sms, messenger, voiceText, rcs], Label, null);
        Check(header.Subtitle == "(555) 010-0001 +1 number" &&
            header.Detail == "4 linked conversations · Google Messages · Messenger · Google Voice\n(555) 010-0001\n(555) 010-0002");
        Check(ConversationHeaderText.Merged([messenger, Person("instagram:n5", "Instagram", null, null)], Label, null).Subtitle == "@synthetic.person");
        Check(ConversationHeaderText.Merged([messenger, rcs], Label, "Messenger").Subtitle == "Messenger only · (555) 010-0001");
        // The subtitle's tooltip names the one service, Google's by route; several have the link badge instead.
        Check(ConversationHeaderText.OnlyService([rcs, rcs with { Id = "google-direct:n6" }]) == "RCS");
        Check(ConversationHeaderText.OnlyService([messenger]) == "Messenger" && ConversationHeaderText.OnlyService([sms, rcs]) is null);
        Console.WriteLine("PASS A merged header leads with the person's RCS number, counts the others, and names a lone service");

        // Two Voice conversations with the person, one per number, on one account: Send using names both "Google
        // Voice", so each carries its number, and the route is said with it. A route alone on its service stays plain.
        var t = new Fixture();
        var firstNumber = Person("gvoice:n7", "Google Voice", null, "+15550100007");
        var secondNumber = Person("gvoice:n8", "Google Voice", null, "+15550100008");
        var google = Person("google-direct:n9", "Google Messages", "RCS", "+15550100007");
        t.Backend.Chats = [firstNumber, secondNumber, google];
        foreach (var chat in t.Backend.Chats) t.Backend.Rows[chat.Id] = [Message(chat.Id, chat.Id + ":m", 1)];
        await t.Merges.MergeAsync("Numbers", [firstNumber, secondNumber, google]);
        using var numbers = new ConversationViewModel(t.Reader, new ConversationCache(t.State), merges: t.Merges);
        await numbers.OpenAsync(firstNumber);
        var routes = numbers.Members.ToArray();
        var voice7 = routes.Single(m => m.Id == firstNumber.Id);
        var googleRoute = routes.Single(m => m.Id == google.Id);
        Check(numbers.LinkedCount == 3 && voice7.Detail == "(555) 010-0007" && routes.Single(m => m.Id == secondNumber.Id).Detail == "(555) 010-0008");
        Check(voice7.RouteTo(routes) == voice7.DisplayRoute + " to (555) 010-0007" && voice7.DistinctDetail(routes) == "(555) 010-0007" &&
            googleRoute.RouteTo(routes) == googleRoute.DisplayRoute && googleRoute.DistinctDetail(routes) is null);
        // The same number twice tells nothing apart: the route is said plainly.
        Check(voice7.RouteTo([voice7, voice7 with { Id = "gvoice:n10" }]) == voice7.DisplayRoute);
        Console.WriteLine("PASS Two routes on one service are told apart by number in Send using, and the header's badge counts every linked conversation");

        // A person's RCS and SMS threads at one number: the number tells nothing apart, so each route says its kind.
        // They are two conversations, so the badge counts two though Details' Accounts has one Google row for the
        // number.
        var k = new Fixture();
        var rcsThread = Person("google-direct:n11", "Google Messages", "RCS", "+15550100011");
        var smsThread = Person("google-direct:n12", "Google Messages", "SMS", "+15550100011");
        k.Backend.Chats = [rcsThread, smsThread];
        foreach (var chat in k.Backend.Chats) k.Backend.Rows[chat.Id] = [Message(chat.Id, chat.Id + ":m", 1)];
        await k.Merges.MergeAsync("Routes", [rcsThread, smsThread]);
        using var kinds = new ConversationViewModel(k.Reader, new ConversationCache(k.State), merges: k.Merges);
        await kinds.OpenAsync(rcsThread);
        var both = kinds.Members.ToArray();
        var rcsRoute = both.Single(m => m.Id == rcsThread.Id);
        var smsRoute = both.Single(m => m.Id == smsThread.Id);
        Check(kinds.LinkedCount == 2 && kinds.Accounts.Count == 1 && kinds.Subtitle == "(555) 010-0011");
        Check(rcsRoute.NumberApart(both) is null && rcsRoute.DistinctDetail(both) == "RCS" && smsRoute.DistinctDetail(both) == "SMS" &&
            rcsRoute.RouteTo(both) == rcsRoute.DisplayRoute + " · RCS" && smsRoute.RouteTo(both) == smsRoute.DisplayRoute + " · SMS");
        // A Messenger chat and its encrypted one with the same handle: "Encrypted" marks the one; the other keeps its
        // label.
        var plain = new ConversationMember("messenger:a", "Messenger · Synthetic", "Messenger", "Messenger", Detail: "@synthetic");
        var sealedChat = plain with { Id = "messenger:b", Kind = "Encrypted" };
        Check(sealedChat.DistinctDetail([plain, sealedChat]) == "Encrypted" && plain.DistinctDetail([plain, sealedChat]) is null);
        Console.WriteLine("PASS Two routes at one number are told apart by RCS, SMS or Encrypted, and the badge still counts both conversations");
    }

    private static void PhonesDiffer()
    {
        ChatSummary Numbered(string id, string network, params string?[] phones) => Chat(id, network) with
        {
            Participants = [.. phones.Select((phone, n) => new ChatParticipant($"{id}:p{n}", "Synthetic person", Phone: phone))]
        };
        var first = Numbered("google-direct:p1", "Google Messages", "+1 (555) 010-1234");
        var second = Numbered("google-direct:p2", "Google Messages", "(555) 010-4321");
        Check(MergeSuggestions.PhonesDiffer([first, second]));
        Check(!MergeSuggestions.PhonesDiffer([first, Numbered("google-direct:p3", "Google Messages", "5550101234")]));
        Check(!MergeSuggestions.PhonesDiffer([first, Chat("messenger:p4", "Messenger")]));
        Check(!MergeSuggestions.PhonesDiffer([first, Numbered("instagram:p5", "Instagram", [null])]));
        Check(MergeSuggestions.PhonesDiffer([first, Numbered("gvoice:p6", "Google Voice", "15550101234"), second]));
        Check(!MergeSuggestions.PhonesDiffer([first, Numbered("google-direct:p7", "Google Messages", "55501")]));
        Check(!MergeSuggestions.PhonesDiffer([first, Numbered("google-direct:p8", "Google Messages", "22395"), Numbered("google-direct:p9", "Google Messages", "86753")]));
        var withSelf = Chat("google-direct:p10", "Google Messages") with
        {
            Participants = [new("google-direct:p10:me", "Me", IsSelf: true, Phone: "(555) 010-9999"), new("google-direct:p10:them", "Synthetic person", Phone: "555-010-1234")]
        };
        Check(!MergeSuggestions.PhonesDiffer([first, withSelf]));
        Check(!MergeSuggestions.PhonesDiffer([first]) && !MergeSuggestions.PhonesDiffer([]) && !MergeSuggestions.PhonesDiffer([first, first]));
        Console.WriteLine("PASS Different phone numbers are told apart from one number written differently; short codes, the user's own number and numberless services never count");
    }

    private static async Task GroupMuteAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:ma", "Google Messages"); var b = Chat("messenger:mb", "Messenger");
        var id = await f.Merges.MergeAsync("Muted", [a, b]);
        var now = f.Clock.Now;
        await f.Merges.SetMutedAsync(id, true, now.AddHours(1));
        Check(f.Merges.IsMuted(id, now) && !f.Merges.IsMuted(id, now.AddHours(2)) && f.Merges.MutedUntil(id) == now.AddHours(1));
        Check(f.Merges.Project([a, b]).Single(r => r.Id == id).IsMuted && f.Merges.Summary(id).IsMuted);
        var reloaded = new MergedConversations(f.State);
        await reloaded.EnsureLoadedAsync();
        Check(reloaded.MutedUntil(id) == now.AddHours(1));
        f.Clock.Now = now.AddHours(2);
        Check(!f.Merges.Project([a, b]).Single(r => r.Id == id).IsMuted);
        // A mute that has ended is no mute: muting again from elsewhere mutes until turned off, not until a time now
        // past.
        await f.Merges.SetAsync(id, g => g with { Muted = true });
        Check(f.Merges.IsMuted(id, now.AddDays(365)) && f.Merges.MutedUntil(id) is null);
        await f.Merges.SetMutedAsync(id, true, now.AddHours(3));
        await f.Merges.SetMutedAsync(id, false, now.AddHours(9));
        Check(!f.Merges.IsMuted(id, now.AddHours(2)) && f.Merges.Find(id) is { Muted: false, MutedUntil: null });
        await f.Merges.SetMutedAsync(id, true, now.AddHours(3));
        await f.Merges.SetAsync(id, g => g with { Muted = false });
        Check(f.Merges.Find(id) is { Muted: false, MutedUntil: null });
        await f.Merges.SetMutedAsync(id, true, null);
        Check(f.Merges.IsMuted(id, now.AddDays(365)) && f.Merges.MutedUntil(id) is null);
        Console.WriteLine("PASS A merged conversation mutes until a time, unmutes by itself once it passes, and a later mute or unmute leaves no stale end");

        // Saved without the field: a mute with no end, the safe reading for a downgrade.
        var profile = await f.State.ProfileAsync();
        await f.State.WriteAsync(profile!, "merges", "groups", new[] { new OldGroup("merged:old", "Old", [a, b], false, false, true, false, null, null) });
        var old = new MergedConversations(f.State, clock: f.Clock);
        await old.EnsureLoadedAsync();
        Check(old.IsMuted("merged:old", now.AddYears(5)) && old.MutedUntil("merged:old") is null && old.Summary("merged:old").IsMuted);
        Console.WriteLine("PASS A merged conversation saved before timed mutes existed reads back muted until turned off");
    }

    private sealed record OldGroup(string Id, string Title, ChatSummary[] Members, bool Archived, bool Pinned, bool Muted, bool MarkedUnread,
        DateTimeOffset? SnoozedUntil, ManualSendingRoute? SendingRoute);

    private static void Check(bool condition) { if (!condition) throw new Exception("Merge edit assertion failed"); }
    private static async Task Throws(Func<Task> action, string? message = null)
    {
        try { await action(); }
        catch (InvalidOperationException error) when (message is null || error.Message == message) { return; }
        throw new Exception("Expected the merge edit to be refused");
    }
    private static ChatSummary Chat(string id, string network) => new(id, network, "Synthetic person", network, "single", At, 1, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Synthetic person")], 1);
    private static ChatMessage Message(string chat, string id, int minute) => new(id, chat, "sender", "Synthetic", At.AddMinutes(minute), id.PadLeft(6, '0'),
        "Synthetic " + id, "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private sealed class Fixture
    {
        public Tokens Tokens = new(); public Store Store = new(); public Backend Backend = new(); public Clock Clock = new();
        public PrivateState State; public MergedConversations Merges; public MergedChatReader Reader;
        public Fixture() { State = new(Store, Tokens); Merges = new(State, GoogleVoiceModels.TextRouteForCall, Clock); Reader = new(Backend, Merges); }
    }
    private sealed class Tokens : IAccessTokenStore
    { public string? Profile = "synthetic-profile"; public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Profile); }
    private sealed class Clock : TimeProvider { public DateTimeOffset Now = At.AddMinutes(10); public override DateTimeOffset GetUtcNow() => Now; }
    // Counts every protected write, so a merge edit can be held to one.
    private sealed class Store : IPrivateStateStore
    {
        public Dictionary<string, byte[]> Values = [];
        public int Writes;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { Writes++; Values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }
    // Reads history 17 rows to a page and records every read.
    private sealed class Backend : IChatReader
    {
        public ChatSummary[] Chats = []; public Dictionary<string, List<ChatMessage>> Rows = [];
        public List<(string Chat, string? Cursor)> PageReads = [];
        public Dictionary<string, int> DetailReads = [];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            DetailReads[chatId] = DetailReads.GetValueOrDefault(chatId) + 1;
            return Task.FromResult(Chats.Single(c => c.Id == chatId));
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            PageReads.Add((chatId, olderThan));
            var offset = olderThan is null ? 0 : int.Parse(olderThan);
            var rows = Rows[chatId].OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.SortKey, StringComparer.Ordinal).ToArray();
            var page = rows.Skip(offset).Take(17).ToArray(); var more = rows.Length > offset + page.Length;
            return Task.FromResult(new Page<ChatMessage>(page, more, more ? (offset + page.Length).ToString() : null, null));
        }
    }
}
