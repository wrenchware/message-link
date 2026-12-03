using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Merged conversations, one person across services: showing one service of the combined history on its own, "Also on
// <service>" in Details, and "Always send with <service>" (a pinned sending route). Synthetic people and messages only;
// nothing is sent and nothing is marked read.
internal static class MergedSourceChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await FilterShowsOneServiceAsync();
        await FilterPagesForSparseServiceAsync();
        await FilterSendOutsideShowsAllAsync();
        await AlsoOnGatingAsync();
        await PinnedRouteAsync();
        await PinnedRouteFirstFrameAsync();
        await PinEndsWhenMemberLeavesAsync();
        await PinEndsOnSignOutAsync();
        await PinSavedBeforeReadsBackAsync();
        await PinWaitsForSignInAsync();
        await HeldRouteSurvivesReopenAsync();
    }

    // A pinned service that stops and waits on the user (a session expired, a checkpoint, a pairing lost) is passed
    // over without ending the pin, by the composer and the console alike, and said once; back again, it is the route
    // again.
    private static async Task PinWaitsForSignInAsync()
    {
        var f = new Fixture();
        var (a, b, c) = f.Three("pw");
        f.Backend.Rows[a.Id].Add(Message(a.Id, "a1", 1)); f.Backend.Rows[b.Id].Add(Message(b.Id, "b1", 3)); f.Backend.Rows[c.Id].Add(Message(c.Id, "c1", 2));
        var id = await f.Merges.MergeAsync("Waiting", [a, b, c]);
        await f.Merges.PinSendingRouteAsync(id, c.Id);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        history.CanChangeAutomaticRoute = () => true;
        var notices = new List<string?>();
        history.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(history.RouteNotice)) notices.Add(history.RouteNotice); };
        await history.OpenAsync(a);
        Check(history.SendChatId == c.Id);
        var waiting = false;
        f.Merges.ServiceNeedsSignIn = chatId => waiting && chatId.StartsWith("instagram:", StringComparison.Ordinal);
        waiting = true;
        history.RefreshAutomaticSendRoute();
        // The newest incoming message's service, Instagram left out; the pin is kept, marked, and said once.
        Check(history.SendChatId == b.Id && f.Merges.PinnedRoute(id)?.ChatId == c.Id && history.Members.Single(m => m.Id == c.Id).IsPinned);
        history.RefreshAutomaticSendRoute();
        await Arrive(f, history, a, "a2", 30);
        Check(history.SendChatId == a.Id && notices.Count(n => n == MergedConversations.PinWaitingText("Instagram")) == 1);
        using (var targets = new ConversationTargets(() => f.Backend.Chats, f.Merges))
        {
            var entry = targets.Entries().Single(e => e.DisplayId == id);
            Check(targets.Route(entry, null, _ => f.Backend.Rows[a.Id].Last()) is RouteResult.To { Source.Id: var to } && to == a.Id);
            // Named outright, it is still the user's choice.
            Check(targets.Route(entry, "instagram", _ => null) is RouteResult.To { Source.Id: var named } && named == c.Id);
        }
        waiting = false;
        history.RefreshAutomaticSendRoute();
        Check(history.SendChatId == c.Id && f.Merges.PinnedRoute(id)?.ChatId == c.Id);
        using (var targets = new ConversationTargets(() => f.Backend.Chats, f.Merges))
            Check(targets.Route(targets.Entries().Single(e => e.DisplayId == id), null, _ => null) is RouteResult.To { Source.Id: var back } && back == c.Id);
        Console.WriteLine("PASS A pinned service waiting to be signed in again is passed over without ending the pin, said once, and is the route again when back");
    }

    // A merged conversation opened again while something is held for its route (a recording, typed words) keeps the
    // route throughout: it never goes to none and back, which would end a recording, and a newer message elsewhere
    // does not move it.
    private static async Task HeldRouteSurvivesReopenAsync()
    {
        var f = new Fixture();
        var (a, b, c) = f.Three("hr");
        f.Backend.Rows[a.Id].Add(Message(a.Id, "a1", 1)); f.Backend.Rows[b.Id].Add(Message(b.Id, "b1", 3)); f.Backend.Rows[c.Id].Add(Message(c.Id, "c1", 2));
        await f.Merges.MergeAsync("Held", [a, b, c]);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        var holding = false;
        history.CanChangeAutomaticRoute = () => ConversationViewModel.AutomaticRouteMayMove(true, false, false, false, hasRecording: holding);
        await history.OpenAsync(a);
        Check(history.SendChatId == b.Id);
        holding = true;
        var routes = new List<string?>();
        history.SendChatChanged += (_, route) => routes.Add(route);
        await Arrive(f, history, c, "c2", 40);
        await history.OpenAsync(a);
        await history.RefreshCommand.ExecuteAsync(null);
        Check(routes.Count == 0 && history.SendChatId == b.Id && history.SelectedMember?.Id == b.Id);
        holding = false;
        history.RefreshAutomaticSendRoute();
        Check(history.SendChatId == c.Id && routes.SequenceEqual([c.Id]));
        Console.WriteLine("PASS A merged conversation read again while a recording holds its route keeps that route throughout, then follows the newest message");
    }

    // Three services, 40 rows each, interleaved so the newest row is Google's, and a Messenger system line newest of
    // all.
    private static async Task FilterShowsOneServiceAsync()
    {
        var f = new Fixture();
        var (a, b, c) = f.Three("fa");
        for (var i = 0; i < 120; i++) { var chat = new[] { a, b, c }[(i + 1) % 3]; f.Backend.Rows[chat.Id].Add(Message(chat.Id, "m" + i, i)); }
        f.Backend.Rows[b.Id].Add(Message(b.Id, "sys", 200) with { Type = "system", Text = "Synthetic system line" });
        var id = await f.Merges.MergeAsync("Alex", [a, b, c]);
        var reader = new Counting(f.Reader);
        using var history = new ConversationViewModel(reader, new ConversationCache(), merges: f.Merges);
        var anchors = new List<bool>();
        history.HistoryChanged += (_, preserve) => anchors.Add(preserve);
        await history.OpenAsync(a);
        var route = history.SendChatId;
        var shownAll = history.Messages.Count;
        var cKey = ConversationViewModel.SourceKey(c);
        Check(history.HasSourceChoices && history.SourceChoices.Select(s => s.Key).SequenceEqual(new[] { a, b, c }.Select(ConversationViewModel.SourceKey)) &&
            history.SourceFilter is null && route is not null);
        var reads = reader.Pages; var sourceReads = f.Backend.PageReads.Count;
        var answered = history.Messages.Last(row => row.Message.ChatId == a.Id).Message;
        anchors.Clear();
        Check(history.SetSourceFilter(cKey));
        // A reply chosen before the filter still names its person: the message is loaded, only not shown.
        Check(history.ReplyStripName(a.Id, answered.Id) == "Synthetic");
        Check(history.Messages.Count > 0 && history.Messages.All(m => m.Message.ChatId == c.Id) && (history.Messages.Count >= ConversationViewModel.FilteredPageFill || history.ShowFilteredLoadMore));
        Check(!history.Messages.Any(m => m.Message.Type == "system"));
        // Drawn as a history that follows its newest message, from what was loaded: nothing read, the route untouched.
        Check(anchors.Count == 1 && !anchors[0] && reader.Pages == reads && f.Backend.PageReads.Count == sourceReads && history.SendChatId == route);
        Check(history.DisplayedReadTargets().All(m => m.ChatId == c.Id));
        Check(history.Subtitle == "Instagram only · 3 linked conversations" && history.SourceFilterLabel == "Instagram");
        Check(!history.SetSourceFilter(cKey) && !history.SetSourceFilter("Nowhere\nnobody"));
        Console.WriteLine("PASS Showing one service of a merged history draws only its rows, system lines of others hidden, reading nothing and keeping the route");

        // Paging goes on under the filter, to the end of that service's history: one page a load, Instagram being in
        // the merge.
        var loads = 0;
        while (history.HasMore && loads++ < 30)
        {
            var pages = reader.Pages;
            await history.LoadOlderCommand.ExecuteAsync(null);
            Check(reader.Pages - pages == ConversationViewModel.FilteredPagesPerInstagramLoad);
        }
        Check(!history.HasMore && history.Messages.Count == 40 && history.Messages.All(m => m.Message.ChatId == c.Id) && history.SendChatId == route);
        Console.WriteLine("PASS A merged history showing one service pages on through that service's rows to the end");

        anchors.Clear();
        Check(history.SetSourceFilter(null));
        Check(history.Messages.Count == 121 && history.Messages.Count > shownAll && anchors.Count == 1 && !anchors[0] &&
            history.Subtitle == "3 linked conversations" && history.SendChatId == route);
        history.SetSourceFilter(cKey);
        await history.OpenAsync(a);
        Check(history.SourceFilter is null && history.Messages.Any(m => m.Message.ChatId != c.Id));
        history.SetSourceFilter(cKey);
        history.Deselect();
        Check(history.SourceFilter is null && !history.HasSourceChoices);
        await history.OpenAsync(a);
        history.SetSourceFilter(cKey);
        await f.Merges.RemoveMemberAsync(id, c.Id);
        history.DropMembers(new HashSet<string>([c.Id]));
        Check(history.SourceFilter is null && history.Messages.Count > 0 && history.Messages.All(m => m.Message.ChatId != c.Id));
        Console.WriteLine("PASS Showing all again restores every row; opening, leaving and the shown service leaving the merge each end the filter");
    }

    // A service with a few old rows: choosing it reads nothing and offers Load earlier; each click reads one page with
    // Instagram in the merge, and at most a few without; and a message arriving during the read is kept.
    private static async Task FilterPagesForSparseServiceAsync()
    {
        var f = new Fixture();
        var (a, b, c) = f.Three("fs");
        for (var i = 0; i < 100; i++) { f.Backend.Rows[a.Id].Add(Message(a.Id, "a" + i, 100 + 2 * i)); f.Backend.Rows[b.Id].Add(Message(b.Id, "b" + i, 101 + 2 * i)); }
        for (var i = 0; i < 3; i++) f.Backend.Rows[c.Id].Add(Message(c.Id, "c" + i, i));
        await f.Merges.MergeAsync("Sparse", [a, b, c]);
        var reader = new Counting(f.Reader);
        using var history = new ConversationViewModel(reader, new ConversationCache(), merges: f.Merges);
        await history.OpenAsync(a);
        var pages = reader.Pages;
        history.SetSourceFilter(ConversationViewModel.SourceKey(c));
        for (var waited = 0; history.IsBusy && waited < 40; waited++) await Task.Delay(5);
        Check(reader.Pages == pages && history.Messages.Count == 0 && history.HasMore && history.ShowFilteredLoadMore);
        Console.WriteLine("PASS Choosing a service reads no history; Load earlier is offered instead");

        // Each Load earlier reads one page while Instagram is in the merge, however few of the shown service's rows it
        // finds.
        var clicks = 0;
        while (history.HasMore && clicks++ < 40)
        {
            pages = reader.Pages;
            await history.LoadOlderCommand.ExecuteAsync(null);
            Check(reader.Pages - pages == ConversationViewModel.FilteredPagesPerInstagramLoad);
        }
        Check(history.Messages.Count == 3 && history.Messages.All(m => m.Message.ChatId == c.Id) && !history.HasMore && !history.ShowFilteredLoadMore && clicks > 1);

        // Without Instagram a click may read on a little, still bounded.
        var g = new Fixture();
        var (x, y, _) = g.Three("fn");
        for (var i = 0; i < 500; i++) g.Backend.Rows[x.Id].Add(Message(x.Id, "x" + i, 10 + i));
        g.Backend.Rows[y.Id].Add(Message(y.Id, "y0", 0));
        await g.Merges.MergeAsync("Bounded", [x, y]);
        var bounded = new Counting(g.Reader);
        using var far = new ConversationViewModel(bounded, new ConversationCache(), merges: g.Merges);
        await far.OpenAsync(x);
        far.SetSourceFilter(ConversationViewModel.SourceKey(y));
        pages = bounded.Pages;
        await far.LoadOlderCommand.ExecuteAsync(null);
        Check(bounded.Pages - pages == ConversationViewModel.FilteredPagesPerLoad && far.Messages.Count == 0 && far.HasMore && far.ShowFilteredLoadMore);
        Console.WriteLine("PASS Load earlier under a filter reads one page a click with Instagram in the merge, and at most three without");

        // A message that arrives while an earlier page is being read is in the history the read leaves behind.
        var h = new Fixture();
        var (p, q, r) = h.Three("fa");
        for (var i = 0; i < 300; i++) { var chat = new[] { p, q, r }[i % 3]; h.Backend.Rows[chat.Id].Add(Message(chat.Id, "m" + i, i)); }
        await h.Merges.MergeAsync("Arriving", [p, q, r]);
        var gated = new Gated(h.Reader);
        using var reading = new ConversationViewModel(gated, new ConversationCache(), merges: h.Merges);
        await reading.OpenAsync(p);
        Check(reading.HasMore && !reading.Messages.Any(m => m.Message.Id == "arrived"));
        gated.Hold = new TaskCompletionSource();
        var loading = reading.LoadOlderCommand.ExecuteAsync(null);
        await Arrive(h, reading, q, "arrived", 500);
        gated.Hold.SetResult();
        await loading;
        Check(reading.Messages.Any(m => m.Message.Id == "arrived"));
        Console.WriteLine("PASS A message that arrives while earlier history is read stays in the history the read leaves");
    }

    // A send from this conversation's own composer through a service the filter hides shows every service again; one
    // through the shown service keeps the filter; and one that only went through the outbox (Send later, the console)
    // leaves it.
    private static async Task FilterSendOutsideShowsAllAsync()
    {
        var f = new Fixture();
        var (a, b, c) = f.Three("fo");
        for (var i = 0; i < 30; i++) { var chat = new[] { a, b, c }[i % 3]; f.Backend.Rows[chat.Id].Add(Message(chat.Id, "m" + i, i)); }
        await f.Merges.MergeAsync("Outbox", [a, b, c]);
        f.Backend.Allowed = true;
        using var outbox = new Outbox(f.Backend, []);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        history.AttachOutbox(outbox);
        await history.OpenAsync(a);
        var cKey = ConversationViewModel.SourceKey(c);
        history.SetSourceFilter(cKey);
        outbox.Submit(c.Id, "Synthetic shown");
        Check(history.SourceFilter == cKey && history.Messages.Any(m => m.Message.Text == "Synthetic shown") && history.Messages.All(m => m.Message.ChatId == c.Id));
        // Not from this composer: the console's /r or a Send later firing, straight into the outbox.
        outbox.Submit(a.Id, "Synthetic elsewhere");
        Check(history.SourceFilter == cKey && history.Messages.All(m => m.Message.ChatId == c.Id));
        Console.WriteLine("PASS A send that did not come from this conversation's composer leaves the service filter alone");

        // From this composer, wired as the conversation view wires it.
        using var composer = new ComposerViewModel(f.Backend, outbox) { IsLive = true };
        var told = new List<string>();
        composer.Sending += (_, chat) => { told.Add(chat); history.ShowAllForOwnSend(chat); };
        await composer.SelectAsync(a.Id);
        composer.Text = "Synthetic hidden";
        // Not awaited: the synthetic service never answers, and what matters happens before anything is awaited.
        _ = composer.SendCommand.ExecuteAsync(null);
        Check(told.SequenceEqual([a.Id]) && history.SourceFilter is null && history.Messages.Any(m => m.Message.Text == "Synthetic hidden" && m.Message.ChatId == a.Id) &&
            history.Messages.Any(m => m.Message.ChatId == b.Id));
        Console.WriteLine("PASS A send from this conversation's composer through a hidden service shows every service again; one through the shown service keeps it");
    }

    // "Also on": the merge picker's suggestions, kept to services the merge lacks, active in the last 30 days, one per
    // service.
    private static async Task AlsoOnGatingAsync()
    {
        var f = new Fixture();
        var now = At.AddDays(40);
        ChatSummary Person(string id, string network, string account, string name, int daysAgo, string? phone = null) =>
            Chat(id, network) with { AccountId = account, Title = name, LastActivity = now.AddDays(-daysAgo), Participants = [new(id + ":person", name, Phone: phone)] };
        var google = Person("google-direct:ao", "Google Messages", "google", "Alex Morgan", 1, "+1 555 010 1234");
        var messenger = Person("messenger:ao", "Messenger", "messenger", "Alex Morgan", 1);
        var id = await f.Merges.MergeAsync("Alex Morgan", [google, messenger]);
        var instagram = Person("instagram:ao", "Instagram", "instagram:1", "Alex Morgan", 3);
        var voice = Person("gvoice:0123456789abcdef:t.+15550101234", "Google Voice", "gvoice:0123456789abcdef", "Voice contact", 2, "(555) 010-1234");
        var stale = Person("instagram:old", "Instagram", "instagram:2", "Alex Morgan", 60);
        var sameRoute = Person("messenger:namesake", "Messenger", "messenger", "Alex Morgan", 1);
        var stranger = Person("instagram:jl", "Instagram", "instagram:1", "Jordan Lee", 1);
        var secondInstagram = Person("instagram:ao2", "Instagram", "instagram:1", "Alex Morgan", 5);
        var elsewhere = Person("instagram:merged", "Instagram", "instagram:3", "Alex Morgan", 1);
        await f.Merges.MergeAsync("Other", [elsewhere, Person("google-direct:other", "Google Messages", "google", "Somebody", 1)]);
        var loaded = new[] { google, messenger, instagram, voice, stale, sameRoute, stranger, secondInstagram, elsewhere };
        f.Merges.Observe(loaded);
        var writes = f.Store.Writes;
        var offered = f.Merges.AlsoOn(id, loaded, now);
        Check(offered.Select(s => s.Chat.Id).SequenceEqual([voice.Id, instagram.Id]) && offered[0].Kind == MergeMatchKind.SamePhone && offered[1].Kind == MergeMatchKind.SameName);
        Check(f.Store.Writes == writes && f.Merges.Find(id)!.Members.Length == 2);
        Check(f.Merges.AlsoOn(id, loaded, now.AddDays(31)).Count == 0);
        Check(f.Merges.AlsoOn(id, [stranger, stale, sameRoute], now).Count == 0);
        Check(f.Merges.AlsoOn("merged:missing", loaded, now).Count == 0);
        // The view model offers the open merged conversation's, and nothing for a conversation on its own.
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges))
        {
            f.Backend.Chats = [.. loaded];
            foreach (var chat in loaded) f.Backend.Rows[chat.Id] = [];
            await history.OpenAsync(google);
            Check(history.AlsoOn(loaded, now).Select(s => s.Chat.Id).SequenceEqual([voice.Id, instagram.Id]));
            await history.OpenAsync(stranger);
            Check(history.AlsoOn(loaded, now).Count == 0);
        }
        var full = new Fixture();
        var members = Enumerable.Range(0, MergedConversations.MaxMembers).Select(i => Person("google-direct:full" + i, "Google Messages", "google", "Alex Morgan", 1)).ToArray();
        var fullId = await full.Merges.MergeAsync("Full", members);
        Check(full.Merges.AlsoOn(fullId, [instagram], now).Count == 0);
        Console.WriteLine("PASS Also on offers only scored suggestions on services the merge lacks, active in 30 days, one per service, and merges nothing");
    }

    // The default rule without a pin, then "Always send with": kept through a newer incoming message and saved, ended
    // by choosing another service, and cleared into an ordinary choice that the next incoming message ends.
    private static async Task PinnedRouteAsync()
    {
        var f = new Fixture();
        var (a, b, c) = f.Three("pr");
        f.Backend.Rows[a.Id].Add(Message(a.Id, "a1", 1)); f.Backend.Rows[b.Id].Add(Message(b.Id, "b1", 2)); f.Backend.Rows[c.Id].Add(Message(c.Id, "c1", 3));
        var id = await f.Merges.MergeAsync("Pinned", [a, b, c]);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        history.CanChangeAutomaticRoute = () => true;
        await history.OpenAsync(a);
        Check(history.SendChatId == c.Id && history.Members.All(m => !m.IsPinned));
        // Unchanged without the opt-in: a manual choice lasts until the next incoming message.
        await history.OpenMemberAsync(history.Members.Single(m => m.Id == b.Id));
        await Arrive(f, history, a, "a2", 20);
        Check(history.SendChatId == a.Id && f.Merges.Find(id)!.SendingRoute is null && f.Merges.Find(id)!.PinnedRoute is null);

        await history.SetRoutePinnedAsync(history.Members.Single(m => m.Id == c.Id), true);
        Check(history.SendChatId == c.Id && history.SelectedMember?.IsPinned == true && history.Members.Count(m => m.IsPinned) == 1);
        f.Clock.Now = At.AddMinutes(30);
        await Arrive(f, history, a, "a3", 40);
        Check(history.SendChatId == c.Id && f.Merges.PinnedRoute(id)?.ChatId == c.Id);
        var reloaded = new MergedConversations(f.State, GoogleVoiceModels.TextRouteForCall, f.Clock);
        await reloaded.EnsureLoadedAsync();
        Check(reloaded.PinnedRoute(id)?.ChatId == c.Id);
        using (var reopened = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges))
        {
            reopened.CanChangeAutomaticRoute = () => true;
            await reopened.OpenAsync(b);
            Check(reopened.SendChatId == c.Id && reopened.RouteNotice is null);
        }
        // The chat console sends by the same rule: the pin, unless a service is named.
        using (var targets = new ConversationTargets(() => f.Backend.Chats, f.Merges))
        {
            var entry = targets.Entries().Single(e => e.DisplayId == id);
            var newest = f.Backend.Rows[a.Id].Last();
            Check(targets.Route(entry, null, _ => newest) is RouteResult.To { Source.Id: var to } && to == c.Id);
            Check(targets.Route(entry, "messenger", _ => newest) is RouteResult.To { Source.Id: var named } && named == b.Id);
        }
        // A reply uses its own service for that message and leaves the pin alone.
        Check(history.SelectSendRoute(a.Id) && history.SendChatId == a.Id && f.Merges.PinnedRoute(id)?.ChatId == c.Id);
        history.RefreshAutomaticSendRoute();
        Check(history.SendChatId == c.Id);
        Console.WriteLine("PASS Always send with keeps its service through newer incoming messages, a reply and a restart; without it the next message decides");

        await history.OpenMemberAsync(history.Members.Single(m => m.Id == b.Id));
        Check(history.SendChatId == b.Id && f.Merges.PinnedRoute(id) is null && f.Merges.Find(id)!.SendingRoute?.ChatId == b.Id && history.Members.All(m => !m.IsPinned));
        await history.SetRoutePinnedAsync(history.Members.Single(m => m.Id == c.Id), true);
        f.Clock.Now = At.AddMinutes(50);
        await history.SetRoutePinnedAsync(history.Members.Single(m => m.Id == c.Id), false);
        Check(history.SendChatId == c.Id && f.Merges.PinnedRoute(id) is null && f.Merges.Find(id)!.SendingRoute == new ManualSendingRoute(c.Id, At.AddMinutes(50)));
        await Arrive(f, history, a, "a4", 60);
        Check(history.SendChatId == a.Id && f.Merges.Find(id)!.SendingRoute is null && history.RouteNotice is null);
        Console.WriteLine("PASS Choosing another service ends a pin; clearing it keeps the service as an ordinary choice until the next incoming message");
    }

    // The composer names a pinned route before any history is read; without a pin it waits for the history.
    // Looked at while every page is held: the reads themselves begin at the click, before the composer changes at all.
    private static async Task PinnedRouteFirstFrameAsync()
    {
        var f = new Fixture();
        var (a, b, c) = f.Three("ff");
        f.Backend.Rows[a.Id].Add(Message(a.Id, "a1", 5)); f.Backend.Rows[b.Id].Add(Message(b.Id, "b1", 2)); f.Backend.Rows[c.Id].Add(Message(c.Id, "c1", 3));
        var id = await f.Merges.MergeAsync("First frame", [a, b, c]);
        using (var plain = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges))
        {
            f.Backend.Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var opening = plain.OpenAsync(a);
            var unread = plain.SendChatId;
            f.Backend.Answer.SetResult(); f.Backend.Answer = null;
            await opening;
            Check(f.Backend.PageReads.Count > 0 && unread is null && plain.SendChatId == a.Id);
        }
        await f.Merges.PinSendingRouteAsync(id, b.Id);
        using var pinned = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        var routes = new List<string?>();
        pinned.SendChatChanged += (_, route) => routes.Add(route);
        f.Backend.Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pinnedOpening = pinned.OpenAsync(a);
        var named = pinned.HasMembers && pinned.SelectedMember?.IsPinned == true ? pinned.SendChatId : "none";
        f.Backend.Answer.SetResult(); f.Backend.Answer = null;
        await pinnedOpening;
        Check(named == b.Id && pinned.SendChatId == b.Id);
        // Named once: no other service, and no empty route, on the way.
        Check(routes.Where(route => route is not null).Distinct().SequenceEqual([b.Id]) && routes.SkipWhile(route => route is null).All(route => route == b.Id));
        Console.WriteLine("PASS A pinned route is the composer's from before the history is read and never changes on the way; unpinned waits as before");
    }

    // The pinned conversation leaving the merge (by hand or with a Google reset) ends the pin and says so once.
    private static async Task PinEndsWhenMemberLeavesAsync()
    {
        var f = new Fixture();
        var (a, b, c) = f.Three("pl");
        f.Backend.Rows[a.Id].Add(Message(a.Id, "a1", 1)); f.Backend.Rows[b.Id].Add(Message(b.Id, "b1", 2)); f.Backend.Rows[c.Id].Add(Message(c.Id, "c1", 3));
        var id = await f.Merges.MergeAsync("Leaving", [a, b, c]);
        await f.Merges.PinSendingRouteAsync(id, c.Id);
        var writes = f.Store.Writes;
        await f.Merges.RemoveMemberAsync(id, c.Id);
        Check(f.Store.Writes == writes + 1 && f.Merges.PinnedRoute(id) is null && f.Merges.Find(id)!.PinEnded == new EndedPin("Instagram", EndedPin.Left));
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges))
        {
            var notices = 0;
            history.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(history.RouteNotice) && history.RouteNotice is not null) notices++; };
            await history.OpenAsync(a);
            await history.RefreshCommand.ExecuteAsync(null);
            for (var waited = 0; f.Merges.Find(id)!.PinEnded is not null && waited < 100; waited++) await Task.Delay(5);
            Check(notices == 1 && history.RouteNotice == MergedConversations.PinEndedText(new("Instagram", EndedPin.Left)) &&
                f.Merges.Find(id)!.PinEnded is null && history.SendChatId == b.Id);
        }
        using (var again = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges))
        {
            await again.OpenAsync(a);
            Check(again.RouteNotice is null);
        }
        Console.WriteLine("PASS The pinned conversation leaving the merge ends the pin in the same write and says so once");

        var g = new Fixture();
        var (x, y, z) = g.Three("pg");
        var gid = await g.Merges.MergeAsync("Reset", [x, y, z]);
        await g.Merges.PinSendingRouteAsync(gid, x.Id);
        var forgotten = await g.Merges.ForgetMembersAsync(chat => chat == x.Id);
        Check(forgotten.Changed.SequenceEqual([gid]) && g.Merges.PinnedRoute(gid) is null && g.Merges.Find(gid)!.PinEnded?.Reason == EndedPin.SignedOut &&
            g.Merges.Find(gid)!.SendingRoute is null);
        Console.WriteLine("PASS Forgetting the pinned conversation's service data (a Google reset) ends the pin and the choice together, said as a sign-out rather than as leaving");
    }

    // A signed-out service's pin ends, with its choice, in one write; other merges and other services' pins stay.
    private static async Task PinEndsOnSignOutAsync()
    {
        var f = new Fixture();
        var (a, b, c) = f.Three("so");
        var (d, e, g) = f.Three("sp");
        f.Backend.Rows[a.Id].Add(Message(a.Id, "a1", 1)); f.Backend.Rows[b.Id].Add(Message(b.Id, "b1", 2)); f.Backend.Rows[c.Id].Add(Message(c.Id, "c1", 3));
        var id = await f.Merges.MergeAsync("Signed out", [a, b, c]);
        var other = await f.Merges.MergeAsync("Kept", [d, e, g]);
        await f.Merges.PinSendingRouteAsync(id, c.Id);
        await f.Merges.PinSendingRouteAsync(other, e.Id);
        var writes = f.Store.Writes;
        var ended = await f.Merges.EndPinsAsync(chat => chat.Network == "Instagram");
        Check(ended.SequenceEqual([id]) && f.Store.Writes == writes + 1 && f.Merges.PinnedRoute(id) is null && f.Merges.Find(id)!.SendingRoute is null &&
            f.Merges.Find(id)!.PinEnded == new EndedPin("Instagram", EndedPin.SignedOut) && f.Merges.PinnedRoute(other)?.ChatId == e.Id);
        Check((await f.Merges.EndPinsAsync(chat => chat.Network == "Instagram")).Count == 0 && f.Store.Writes == writes + 1);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        await history.OpenAsync(a);
        Check(history.RouteNotice == MergedConversations.PinEndedText(new("Instagram", EndedPin.SignedOut)) && history.SendChatId == c.Id &&
            history.Members.All(m => !m.IsPinned));
        Console.WriteLine("PASS Signing a service out ends its pins and their choice in one write, says so once, and falls back to the newest incoming message");
    }

    // Groups saved without pins read back with none, and the ordinary rule.
    private static async Task PinSavedBeforeReadsBackAsync()
    {
        var f = new Fixture();
        var (a, b, _) = f.Three("ob");
        var profile = await f.State.ProfileAsync();
        await f.State.WriteAsync(profile!, "merges", "groups", new[] { new OldGroup("merged:old", "Old", [a, b], false, false, false, false, null,
            new ManualSendingRoute(b.Id, At), null) });
        var old = new MergedConversations(f.State, clock: f.Clock);
        await old.EnsureLoadedAsync();
        Check(old.Find("merged:old") is { PinnedRoute: null, PinEnded: null, SendingRoute.ChatId: var chosen } && chosen == b.Id);
        Console.WriteLine("PASS A merged conversation saved before pins existed reads back with its choice and no pin");
    }

    private sealed record OldGroup(string Id, string Title, ChatSummary[] Members, bool Archived, bool Pinned, bool Muted, bool MarkedUnread,
        DateTimeOffset? SnoozedUntil, ManualSendingRoute? SendingRoute, DateTimeOffset? MutedUntil);

    private static async Task Arrive(Fixture f, ConversationViewModel history, ChatSummary chat, string id, int minute)
    {
        f.Backend.Rows[chat.Id].Add(Message(chat.Id, id, minute));
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, chat.Id, [id], true)], false, default);
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Merged source assertion failed at line {line}"); }
    private static ChatSummary Chat(string id, string network) => new(id, network, "Synthetic person", network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Synthetic person")], 1);
    private static ChatMessage Message(string chat, string id, int minute) => new(id, chat, "sender", "Synthetic", At.AddMinutes(minute), minute.ToString("D6") + id,
        "Synthetic " + id, "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private sealed class Fixture
    {
        public Tokens Tokens = new(); public Store Store = new(); public Backend Backend = new(); public Clock Clock = new();
        public PrivateState State; public MergedConversations Merges; public MergedChatReader Reader;
        public Fixture() { State = new(Store, Tokens); Merges = new(State, GoogleVoiceModels.TextRouteForCall, Clock); Reader = new(Backend, Merges); }
        // A Google Messages, a Messenger and an Instagram conversation with the same synthetic person, known to the
        // backend.
        public (ChatSummary Google, ChatSummary Messenger, ChatSummary Instagram) Three(string tag)
        {
            var chats = (Chat("google-direct:" + tag, "Google Messages"), Chat("messenger:" + tag, "Messenger"), Chat("instagram:" + tag, "Instagram"));
            Backend.Chats = [.. Backend.Chats, chats.Item1, chats.Item2, chats.Item3];
            foreach (var chat in new[] { chats.Item1, chats.Item2, chats.Item3 }) Backend.Rows[chat.Id] = [];
            return chats;
        }
    }
    private sealed class Tokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile"); }
    private sealed class Clock : TimeProvider { public DateTimeOffset Now = At.AddMinutes(10); public override DateTimeOffset GetUtcNow() => Now; }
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
    // Merged pages read, counted.
    private sealed class Counting(IChatReader inner) : IChatReader
    {
        public int Pages;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => inner.GetChatsAsync(olderThan, cancellationToken);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => inner.GetChatAsync(chatId, cancellationToken);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        { Pages++; return inner.GetMessagesAsync(chatId, olderThan, cancellationToken); }
    }
    // Earlier pages (those with a cursor) wait for Hold while it is set; the newest page never waits.
    private sealed class Gated(IChatReader inner) : IChatReader
    {
        public TaskCompletionSource? Hold;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => inner.GetChatsAsync(olderThan, cancellationToken);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => inner.GetChatAsync(chatId, cancellationToken);
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            if (olderThan is not null && Hold is { } hold) await hold.Task;
            return await inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
        }
    }
    // History 17 rows to a page; sends are recorded and never finish, so nothing is ever confirmed. Sending is refused
    // unless Allowed.
    private sealed class Backend : IChatReader, IMessageSender
    {
        public bool Allowed;
        public ChatSummary[] Chats = []; public Dictionary<string, List<ChatMessage>> Rows = [];
        public List<(string Chat, string? Cursor)> PageReads = [];
        public List<(string Chat, string Text)> Sent = [];
        // While set, every page waits for it before answering.
        public TaskCompletionSource? Answer;
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            PageReads.Add((chatId, olderThan));
            if (Answer is { } answer) return AnswerAsync(answer.Task, chatId, olderThan);
            return Task.FromResult(Read(chatId, olderThan));
        }
        private async Task<Page<ChatMessage>> AnswerAsync(Task answer, string chatId, string? olderThan) { await answer; return Read(chatId, olderThan); }
        private Page<ChatMessage> Read(string chatId, string? olderThan)
        {
            var offset = olderThan is null ? 0 : int.Parse(olderThan);
            var rows = Rows[chatId].OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.SortKey, StringComparer.Ordinal).ToArray();
            var page = rows.Skip(offset).Take(17).ToArray(); var more = rows.Length > offset + page.Length;
            return new Page<ChatMessage>(page, more, more ? (offset + page.Length).ToString() : null, null);
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(Allowed, Allowed ? "" : "Synthetic"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { Sent.Add((chatId, text)); return new TaskCompletionSource<SendReceipt>().Task; }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Rows[chatId].Single(m => m.Id == messageId));
    }
}
