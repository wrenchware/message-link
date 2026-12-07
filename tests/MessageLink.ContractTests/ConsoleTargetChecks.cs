using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The chat console's targets: a typed name turned into a conversation from local data only, the route a text to a
// merged person takes, marking a conversation read only when asked, and service tags readable as text.
internal static class ConsoleTargetChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        NameMatchIsNewChats();
        await ResolveAsync();
        await RouteAsync();
        await ExplicitReadAsync();
        TagInk();
    }

    // New chat's rule: the same rank for the same row as New chat gives it, and New chat's own checks pass on it.
    private static void NameMatchIsNewChats()
    {
        var rows = new[]
        {
            Chat("n1", "Google Messages", "Lauren Quill", 5, phone: "+1 (555) 010-0001"),
            Chat("n2", "Messenger", "Sal Alvarez", 6),
            Chat("n3", "Instagram", "Laura", 7, phone: "555-010-0999"),
        };
        foreach (var text in new[] { "Lauren Quill", "lau", "quill", "al", "5550100001", "0100", "zz", "Laura" })
            foreach (var result in NewChatDirectory.MatchLocal(rows, text, At))
                Check(result.Rank == NameMatch.Rank(result.Destination.Name, result.Destination.Phone, text));
        Check(NameMatch.PhoneKey("+1 555 010 0001") == "5550100001" && NameMatch.Digits("(555) 01") == "55501");
        Console.WriteLine("PASS Console names rank by New chat's own rule, moved unchanged");
    }

    private static async Task ResolveAsync()
    {
        var f = new Fixture();
        var alexM = Chat("messenger:alex", "Messenger", "Alex", 10);
        var alexI = Chat("instagram:alex", "Instagram", "Alex", 20);
        var alexSmith = Chat("google:alexsmith", "Google Messages", "Alex Smith", 30, phone: "+1 555 010 0001");
        var alexSmithers = Chat("google:smithers", "Google Messages", "Alex Smithers", 3);
        var lauren = Chat("google:lauren", "Google Messages", "Lauren Quill", 5);
        var spam = Chat("gvoice:spam", "Google Voice", "Spammy", 1) with { IsSpam = true };
        var news = Chat("messenger:news", "Messenger", "Newsroom", 40) with { IsReadOnly = true };
        var archer = Chat("google:archer", "Google Messages", "Archer", 50);
        var archie = Chat("google:archie", "Google Messages", "Archie", 2) with { IsArchived = true };
        var friends = Chat("messenger:friends", "Messenger", "Friends", 15) with
        { Type = "group", Participants = [new("me", "Me", IsSelf: true), new("alex-p", "Alex"), new("bob-p", "Bob")] };
        var patG = Chat("google:pat", "Google Messages", "Pat Doe", 12);
        var patM = Chat("messenger:pat", "Messenger", "Pat Doe", 14);
        var caller = Chat("gvoice:call-1", "Google Voice", "Caller", 60) with { Preview = Said("gvoice:call-1", "c1", 60) with { CallKind = "missed", Type = "system" } };
        var callerText = Chat("gvoice:t.caller", "Google Voice", "Caller", 61);
        var lonely = Chat("gvoice:call-2", "Google Voice", "Lonely Call", 62) with { Preview = Said("gvoice:call-2", "c2", 62) with { CallKind = "voicemail" } };
        var sams = Enumerable.Range(1, 7).Select(n => Chat("messenger:sam" + n, "Messenger", "Sam " + n, 100 + n)).ToArray();
        await f.Merges.EnsureLoadedAsync();
        var patId = await f.Merges.MergeAsync("Pat Doe", [patG, patM]);
        IReadOnlyList<ChatSummary> list = [alexM, alexI, alexSmith, alexSmithers, lauren, spam, news, archer, archie, friends, patG, patM, caller, lonely, .. sams];
        var targets = new ConversationTargets(() => list, f.Merges, chat => chat.Id == caller.Id ? callerText : null);

        var entries = targets.Entries();
        Check(entries.All(e => e.DisplayId != spam.Id && e.DisplayId != patG.Id && e.DisplayId != patM.Id));
        Check(entries.Single(e => e.DisplayId == patId) is { Members.Count: 2, Label: "Pat Doe", CanWrite: true } pat &&
            pat.Networks.SequenceEqual(["Google Messages", "Messenger"]));
        Check(entries.Single(e => e.DisplayId == alexM.Id).Label == "Alex · Messenger" && entries.Single(e => e.DisplayId == alexI.Id).Label == "Alex · Instagram");
        Check(entries.Single(e => e.DisplayId == lauren.Id).Label == "Lauren Quill");
        Check(entries.Single(e => e.DisplayId == friends.Id).IsGroup);
        // Built once for the same rows: asking again gives the same entries back.
        Check(ReferenceEquals(targets.Entries()[0], entries[0]));
        Console.WriteLine("PASS Entries skip spam and merged-away rows, carry a merged person's members, and label shared names by service");

        Check(targets.Resolve("Lauren", null) is TargetMatch.Unique { Target.DisplayId: "google:lauren" });
        Check(targets.Resolve("quill", null) is TargetMatch.Unique { Target.DisplayId: "google:lauren" });
        Check(targets.Resolve("zzz", null) is TargetMatch.None);
        Check(targets.Resolve("  ", null) is TargetMatch.None);
        Check(targets.Resolve("\"Alex Smith\"", null) is TargetMatch.Unique { Target.DisplayId: "google:alexsmith" });
        // An exact title that is unique wins outright over longer names it begins.
        Check(targets.Resolve("alex smith", null) is TargetMatch.Unique { Target.DisplayId: "google:alexsmith" });
        Check(targets.Resolve("Alex · Instagram", null) is TargetMatch.Unique { Target.DisplayId: "instagram:alex" });
        var alex = targets.Resolve("Alex", null) as TargetMatch.Ambiguous;
        Check(alex is not null && alex.Top.Count == 5);
        // Exact matches first (two titles and the group's participant), newest activity first among them.
        Check(alex!.Top.Take(3).Select(t => t.DisplayId).SequenceEqual(["messenger:alex", "messenger:friends", "instagram:alex"]));
        Check(alex.Top.Skip(3).Select(t => t.DisplayId).SequenceEqual(["google:smithers", "google:alexsmith"]));
        var sam = targets.Resolve("sam", null) as TargetMatch.Ambiguous;
        Check(sam is not null && sam.Top.Select(t => t.Title).SequenceEqual(["Sam 1", "Sam 2", "Sam 3", "Sam 4", "Sam 5"]));
        for (var run = 0; run < 20; run++)
            Check(targets.Resolve("sam", null) is TargetMatch.Ambiguous again && again.Top.Select(t => t.DisplayId).SequenceEqual(sam!.Top.Select(t => t.DisplayId)));
        // Archived rows can be addressed but rank below unarchived ones that match as well, however recent.
        Check(targets.Resolve("Arch", null) is TargetMatch.Ambiguous { Top: [{ DisplayId: "google:archer" }, { DisplayId: "google:archie" }] });
        Console.WriteLine("PASS Resolve finds unique, ambiguous (top five, deterministic) and no matches; quoted and exact titles win");

        Check(targets.Resolve("Pat", "messenger") is TargetMatch.Unique { Target: { DisplayId: var narrowedId, Members: [{ Id: "messenger:pat" }], Networks: ["Messenger"] } } && narrowedId == patId);
        Check(targets.Resolve("Pat", "@fb") is TargetMatch.Unique { Target.Members: [{ Id: "messenger:pat" }] });
        Check(targets.Resolve("Pat", null) is TargetMatch.Unique { Target.Members.Count: 2 });
        Check(targets.Resolve("Pat", "ig") is TargetMatch.None);
        Check(targets.Resolve("Alex", "instagram") is TargetMatch.Unique { Target.DisplayId: "instagram:alex" });
        Check(targets.Resolve("Alex", "carrier-pigeon") is TargetMatch.None);
        Check(ConversationTargets.ServiceOf("SMS") == "Google Messages" && ConversationTargets.ServiceOf("rcs") == "Google Messages" &&
            ConversationTargets.ServiceOf("google") == "Google Messages" && ConversationTargets.ServiceOf("FB") == "Messenger" &&
            ConversationTargets.ServiceOf("messenger") == "Messenger" && ConversationTargets.ServiceOf("IG") == "Instagram" &&
            ConversationTargets.ServiceOf("instagram") == "Instagram" && ConversationTargets.ServiceOf("Voice") == "Google Voice" &&
            ConversationTargets.ServiceOf("voice:Work") == "Google Voice · Work" && ConversationTargets.ServiceOf("signal") is null &&
            ConversationTargets.ServiceOf("voice:") is null);
        Console.WriteLine("PASS A service narrows the match, and a merged person to its member on that service");

        Check(targets.Resolve("Spammy", null) is TargetMatch.None);
        Check(targets.Resolve("Newsroom", null) is TargetMatch.Unique { Target.CanWrite: false } readOnly &&
            targets.Route(readOnly.Target, null, _ => null) is RouteResult.NoTextRoute);
        Check(targets.Resolve("Caller", null) is TargetMatch.Unique { Target.CanWrite: true } call &&
            targets.Route(call.Target, null, _ => null) is RouteResult.To { Source.Id: "gvoice:t.caller" });
        Check(targets.Resolve("Lonely Call", null) is TargetMatch.Unique { Target.CanWrite: false } lonelyCall &&
            targets.Route(lonelyCall.Target, null, _ => null) is RouteResult.NoTextRoute);
        Check(targets.Route(entries.Single(e => e.DisplayId == lauren.Id), null, _ => null) is RouteResult.To { Source.Id: "google:lauren" });
        Check(targets.Route(entries.Single(e => e.DisplayId == lauren.Id), "ig", _ => null) is RouteResult.NeedsService { Services: ["Google Messages"] });
        Console.WriteLine("PASS Spam and merged-away rows are never targets, read-only ones never writable; a Voice call row routes to its text or nowhere");

        Check(targets.Lead("Alex Smith hey") is { Target.DisplayId: "google:alexsmith", Rest: "hey", Ambiguous.Count: 0 });
        Check(targets.Lead("Alex hi") is { Target: null, Rest: "hi" } both &&
            both.Ambiguous.Select(t => t.DisplayId).Order(StringComparer.Ordinal).SequenceEqual(["instagram:alex", "messenger:alex"]));
        Check(targets.Lead("Alex · Instagram hi") is { Target.DisplayId: "instagram:alex", Rest: "hi" });
        Check(targets.Lead("\"Alex · Instagram\"   hi there") is { Target.DisplayId: "instagram:alex", Rest: "hi there" });
        Check(targets.Lead("lauren quill") is { Target.DisplayId: "google:lauren", Rest: "" });
        Check(targets.Lead("Alexander hi") is { Target: null, Ambiguous.Count: 0, Rest: "Alexander hi" });
        // With no title at the start and text after it, a first word that only begins a name is offered, never taken;
        // alone (nothing to send) it may become the target. So is one merely inside a name.
        Check(targets.Lead("lau see you") is { Target: null, Rest: "see you", Name: "lau", Ambiguous: [{ DisplayId: "google:lauren" }] });
        Check(targets.Lead("lau") is { Target.DisplayId: "google:lauren", Rest: "" });
        Check(targets.Lead("uren hi") is { Target: null, Rest: "hi", Ambiguous: [{ DisplayId: "google:lauren" }] });
        // A group is never written to through somebody in it; asked for alone, it is what the name found.
        Check(targets.Lead("Bob can you call me?") is { Target: null, Rest: "can you call me?", Ambiguous: [{ DisplayId: "messenger:friends" }] });
        Check(targets.Lead("\"Bob\" can you call me?") is { Target: null, Ambiguous: [{ DisplayId: "messenger:friends" }] });
        Check(targets.Lead("Bob") is { Target.DisplayId: "messenger:friends", Rest: "" });
        // A whole number is a whole name; part of one is not.
        Check(targets.Lead("5550100001 hi") is { Target.DisplayId: "google:alexsmith", Rest: "hi" });
        Check(targets.Lead("0100 hi") is { Target: null, Ambiguous: [{ DisplayId: "google:alexsmith" }] });
        var (leadTarget, leadRest, _) = targets.Lead("Pat Doe  on my way");
        Check(leadTarget?.DisplayId == patId && leadRest == "on my way");
        // A service straight after the name narrows it; one later in the line is the message.
        Check(targets.Lead("Alex @ig hi") is { Target.DisplayId: "instagram:alex", Rest: "hi", Service: "ig" });
        Check(targets.Lead("Alex@ig hi") is { Target.DisplayId: "instagram:alex", Rest: "hi", Service: "ig" });
        Check(targets.Lead("Pat Doe @fb on my way") is { Target: { DisplayId: var narrowedPat, Members: [{ Id: "messenger:pat" }] }, Rest: "on my way", Service: "fb" } &&
            narrowedPat == patId);
        Check(targets.Lead("Lauren Quill follow me @ig") is { Target.DisplayId: "google:lauren", Rest: "follow me @ig", Service: null });
        Check(targets.Lead("Lauren Quill @ig hi") is { Target: null, Ambiguous.Count: 0, Name: "Lauren Quill", Service: "ig" });
        Check(targets.Lead("\"Alex\" @fb hi") is { Target.DisplayId: "messenger:alex", Rest: "hi", Service: "fb" });
        Console.WriteLine("PASS Lead takes the longest name a line starts with, a label past a shared name, and a service after it; a partial name or a group member is only offered");

        // With text to send at once, only a whole name is taken on its own.
        Check(targets.Resolve("Bob", null) is TargetMatch.Unique { Target.DisplayId: "messenger:friends" });
        Check(targets.Resolve("Bob", null, toSend: true) is TargetMatch.Ambiguous { Top: [{ DisplayId: "messenger:friends" }] });
        Check(targets.Resolve("quill", null, toSend: true) is TargetMatch.Ambiguous { Top: [{ DisplayId: "google:lauren" }] });
        Check(targets.Resolve("lauren quill", null, toSend: true) is TargetMatch.Unique { Target.DisplayId: "google:lauren" });
        Check(targets.Resolve("Friends", null, toSend: true) is TargetMatch.Unique { Target.DisplayId: "messenger:friends" });
        Check(targets.Resolve("Pat", "fb", toSend: true) is TargetMatch.Ambiguous && targets.Resolve("Pat Doe", "fb", toSend: true) is TargetMatch.Unique);
        Check(targets.Resolve("+1 (555) 010-0001", null, toSend: true) is TargetMatch.Unique { Target.DisplayId: "google:alexsmith" });
        Console.WriteLine("PASS Resolve for a send takes only a whole title, label, name or number, and never a group through a member");

        var completions = targets.Complete("al", null);
        Check(completions.Take(5).SequenceEqual(["\"Alex Smithers\"", "\"Alex · Messenger\"", "Friends", "\"Alex · Instagram\"", "\"Alex Smith\""]));
        for (var run = 0; run < 100; run++) Check(targets.Complete("al", null).SequenceEqual(completions));
        // Tab walks the list in this order and comes back round to the first.
        var cycled = Enumerable.Range(0, completions.Count + 1).Select(n => completions[n % completions.Count]).ToArray();
        Check(cycled[^1] == cycled[0] && cycled.Take(completions.Count).Distinct().Count() == completions.Count);
        Check(targets.Complete("\"Alex · I", null) is ["\"Alex · Instagram\""]);
        Check(targets.Complete("pat", "fb") is ["\"Pat Doe\""]);
        // Each completion reads back as the entry it names.
        foreach (var completion in completions) Check(targets.Resolve(completion, null) is TargetMatch.Unique { Target.Label: var named } && completion.Trim('"') == named);
        Console.WriteLine("PASS Complete gives labels in match order, the same across 100 runs, and Tab cycles them");

        // A copy of the same rows, as the chat list hands out on every call, is the same list; a changed row and a
        // merge change each rebuild.
        list = [.. list];
        Check(ReferenceEquals(targets.Entries()[0], entries[0]));
        var copying = new ConversationTargets(() => [.. list], f.Merges);
        var first = copying.Entries();
        for (var n = 0; n < 20; n++) Check(ReferenceEquals(copying.Entries()[0], first[0]));
        list = [alexM with { Title = "Alexa" }, .. list.Skip(1)];
        Check(!ReferenceEquals(targets.Entries()[0], entries[0]) && targets.Entries()[0].Title == "Alexa" && copying.Entries()[0].Title == "Alexa");
        var before = targets.Entries();
        await f.Merges.SetAsync(patId, g => g with { Title = "Patricia" });
        Check(targets.Entries().Single(e => e.DisplayId == patId).Title == "Patricia" && !ReferenceEquals(targets.Entries()[0], before[0]));
        // Disposed, it stops following the merges.
        copying.Dispose();
        var kept = copying.Entries();
        await f.Merges.SetAsync(patId, g => g with { Title = "Pat Doe" });
        Check(ReferenceEquals(copying.Entries()[0], kept[0]) && targets.Entries().Single(e => e.DisplayId == patId).Title == "Pat Doe");
        targets.Dispose();
        Console.WriteLine("PASS Entries are rebuilt when a loaded row or a merge changes, not for a fresh copy of the same rows");
    }

    private static async Task RouteAsync()
    {
        var f = new Fixture();
        await f.Merges.EnsureLoadedAsync();
        var google = Chat("google:pat", "Google Messages", "Pat", 5) with { Preview = Said("google:pat", "g-out", 5, outgoing: true) };
        var messenger = Chat("messenger:pat", "Messenger", "Pat", 30);
        var id = await f.Merges.MergeAsync("Pat", [google, messenger]);
        IReadOnlyList<ChatSummary> list = [google, messenger];
        var targets = new ConversationTargets(() => list, f.Merges);
        ChatTarget Pat() => targets.Entries().Single(e => e.DisplayId == id);
        ChatMessage? Nothing(string _) => null;

        // A newer line of the user's own on one member may sit on a newer incoming message there, which the merged
        // composer would answer: an older incoming preview elsewhere does not settle it, so it asks.
        Check(targets.Route(Pat(), null, Nothing) is RouteResult.NeedsService { Services: ["Google Messages", "Messenger"] });
        // What the console has seen arrive is newer than any list preview.
        Check(targets.Route(Pat(), null, display => display == id ? Said("google:pat", "g-in", 1) : null) is RouteResult.To { Source.Id: "google:pat" });
        // A merged id is never a route, whatever is reported for it.
        Check(targets.Route(Pat(), null, _ => Said(id, "odd", 1)) is RouteResult.NeedsService);
        // An incoming preview newer than everything on the other members is the person's newest message: that member.
        list = [google with { LastActivity = At.AddMinutes(-40), Preview = Said("google:pat", "g-out", 40, outgoing: true) }, messenger];
        Check(targets.Route(Pat(), null, Nothing) is RouteResult.To { Source.Id: "messenger:pat" });
        Check(targets.Route(Pat(), null, _ => Said(id, "odd", 1)) is RouteResult.To { Source.Id: "messenger:pat" });

        await f.Merges.RememberSendingRouteAsync(id, google.Id);
        var saved = f.Merges.Find(id)!.SendingRoute;
        Check(targets.Route(Pat(), null, _ => Said("messenger:pat", "m-in", 0)) is RouteResult.To { Source.Id: "google:pat" });
        // An explicit service outranks the saved choice for this line and leaves the choice as it was.
        Check(targets.Route(Pat(), "fb", Nothing) is RouteResult.To { Source.Id: "messenger:pat" });
        Check(targets.Route(Pat(), "Messenger", Nothing) is RouteResult.To { Source.Id: "messenger:pat" });
        Check(targets.Route(Pat(), "ig", Nothing) is RouteResult.NeedsService { Services: ["Google Messages", "Messenger"] });
        for (var n = 0; n < 50; n++) targets.Route(Pat(), n % 2 == 0 ? "sms" : null, Nothing);
        Check(f.Merges.Find(id)!.SendingRoute == saved);
        Console.WriteLine("PASS Route: a manual choice wins, then the newest incoming member; an explicit service picks; the saved choice never changes");

        await f.Merges.SetAsync(id, g => g with { SendingRoute = null });
        list = [google, messenger with { Preview = Said("messenger:pat", "m-out", 30, outgoing: true) }];
        Check(targets.Route(Pat(), null, Nothing) is RouteResult.NeedsService { Services: ["Google Messages", "Messenger"] });
        // The window's composer asks the same chooser (MergedRoute) and takes its guess where this asks: the most
        // recent member, which it shows.
        Check(MergedRoute.Choose(f.Merges.Find(id), [.. list], _ => false, []) is { Proven: false, Basis: MergedRouteBasis.MostRecent, Chat.Id: "google:pat" });
        // An incoming preview with a newer line of the user's own elsewhere is the guess too, not the proof.
        list = [google with { Preview = Said("google:pat", "g-in", 10) }, messenger with { Preview = Said("messenger:pat", "m-out", 5, outgoing: true) }];
        Check(targets.Route(Pat(), null, Nothing) is RouteResult.NeedsService &&
            MergedRoute.Choose(f.Merges.Find(id), [.. list], _ => false, []) is { Proven: false, Basis: MergedRouteBasis.NewestPreview, Chat.Id: "google:pat" });
        // A message only the window has loaded settles it for the window, as one the console saw does for the console.
        Check(MergedRoute.Choose(f.Merges.Find(id), [.. list], _ => false, [Said("messenger:pat", "m-in", 7)]) is { Proven: true, Chat.Id: "messenger:pat" } &&
            targets.Route(Pat(), null, _ => Said("messenger:pat", "m-in", 7)) is RouteResult.To { Source.Id: "messenger:pat" });
        Console.WriteLine("PASS Route asks which service when nothing incoming says, and there are two; the window takes the same chooser's guess");

        var g = new Fixture();
        await g.Merges.EnsureLoadedAsync();
        var text = Chat("google:sam", "Google Messages", "Sam", 5) with { Preview = Said("google:sam", "out", 5, outgoing: true) };
        var call = Chat("gvoice:call", "Google Voice", "Sam", 2) with { Preview = Said("gvoice:call", "vm", 2) with { CallKind = "voicemail" } };
        var single = await g.Merges.MergeAsync("Sam", [text, call]);
        IReadOnlyList<ChatSummary> samList = [text, call];
        var samTargets = new ConversationTargets(() => samList, g.Merges);
        var samTarget = samTargets.Entries().Single(e => e.DisplayId == single);
        Check(samTarget.CanWrite && samTargets.Route(samTarget, null, _ => null) is RouteResult.To { Source.Id: "google:sam" });
        Check(samTargets.Route(samTarget, "voice", _ => null) is RouteResult.NeedsService { Services: ["Google Messages"] });
        Console.WriteLine("PASS Route takes the only writable member of a merged person, never a call record or the merged id");
    }

    private static async Task ExplicitReadAsync()
    {
        var f = new Fixture();
        await f.Merges.EnsureLoadedAsync();
        var lauren = Chat("google:lauren", "Google Messages", "Lauren", 5) with { UnreadCount = 2 };
        var quiet = Chat("messenger:quiet", "Messenger", "Quiet", 8);
        var locked = Chat("instagram:locked", "Instagram", "Locked", 9) with { UnreadCount = 1 };
        var broken = Chat("messenger:broken", "Messenger", "Broken", 11) with { UnreadCount = 1 };
        var patG = Chat("google:pat", "Google Messages", "Pat", 12) with { UnreadCount = 1 };
        var patM = Chat("messenger:pat", "Messenger", "Pat", 14) with { UnreadCount = 3 };
        var patId = await f.Merges.MergeAsync("Pat", [patG, patM]);
        f.Reader.Chats = [lauren, quiet, locked, broken, patG, patM];
        using var chats = new ChatListViewModel(new InboxState(f.Reader, f.State, f.Merges), merges: f.Merges);
        await chats.RefreshCommand.ExecuteAsync(null);
        var targets = new ConversationTargets(() => chats.Inbox.AllLoadedChats, f.Merges);
        var reads = new Reads { Unavailable = { locked.Id } };
        var read = new ExplicitRead(reads, chats.Inbox, f.Merges);
        ChatTarget Target(string id) => targets.Entries().Single(e => e.DisplayId == id);
        var unreadBefore = chats.Inbox.UnreadChatCount;
        Check(unreadBefore == 4);

        for (var n = 0; n < 500; n++)
        {
            targets.Resolve(n % 2 == 0 ? "Lauren" : "Pat", n % 3 == 0 ? "fb" : null);
            targets.Route(Target(n % 2 == 0 ? lauren.Id : patId), null, _ => null);
        }
        Check(reads.Marks.Count == 0 && reads.Asks == 0);
        Console.WriteLine("PASS Resolving and routing 500 times marks nothing read and asks nothing");

        var newest = Said(lauren.Id, "lauren-newest", 1);
        Check(await read.MarkAsync(Target(lauren.Id), id => id == lauren.Id ? newest : null) == ReadOutcome.Complete);
        Check(reads.Marks.SequenceEqual([(lauren.Id, "lauren-newest")]));
        Check(chats.Inbox.UnreadChatCount == unreadBefore - 1);
        Console.WriteLine("PASS Mark read makes exactly one call, through the newest incoming message, and the row reads read");

        reads.Marks.Clear(); reads.Asks = 0;
        Check(await read.MarkAsync(Target(quiet.Id), _ => null) == ReadOutcome.NothingUnread && reads.Asks == 0 && reads.Marks.Count == 0);
        Check(await read.MarkAsync(Target(locked.Id), _ => null) == ReadOutcome.Unavailable && reads.Asks == 1 && reads.Marks.Count == 0);
        Check(chats.Inbox.UnreadChatCount == unreadBefore - 1);
        Console.WriteLine("PASS Nothing unread makes no call; a conversation the router cannot mark read is left alone");

        reads.Marks.Clear();
        Check(await read.MarkAsync(Target(patId), _ => null) == ReadOutcome.Complete);
        Check(reads.Marks.OrderBy(m => m.Chat, StringComparer.Ordinal).SequenceEqual([(patG.Id, patG.Preview!.Id), (patM.Id, patM.Preview!.Id)]));
        Check(chats.Inbox.UnreadChatCount == unreadBefore - 2);
        Console.WriteLine("PASS A merged person is marked read once per member with an incoming message");

        reads.Marks.Clear();
        reads.Throw.Add(broken.Id);
        var during = -1;
        reads.During = () => during = chats.Inbox.UnreadChatCount;
        Check(await read.MarkAsync(Target(broken.Id), _ => null) == ReadOutcome.Failed);
        Check(reads.Marks.Count(m => m.Chat == broken.Id) == 1);
        // Shown read while the marker was written, and unread again once it failed: the badge comes back.
        Check(during == unreadBefore - 3 && chats.Inbox.UnreadChatCount == unreadBefore - 2);
        Console.WriteLine("PASS A failed mark read is not retried, and the list's unread badge returns");

        // Many at once (/read all): each target as one MarkAsync, in order, counted by outcome; the failed one is not
        // tried again, and one failing or unavailable does not stop the rest.
        var other = Chat("google:other", "Google Messages", "Other", 15) with { UnreadCount = 1 };
        f.Reader.Chats = [lauren, quiet, locked, broken, patG, patM, other];
        await chats.RefreshCommand.ExecuteAsync(null);
        reads.Marks.Clear(); reads.Asks = 0; reads.During = null;
        var counts = await read.MarkAllAsync([Target(locked.Id), Target(broken.Id), Target(quiet.Id), Target(other.Id)], _ => null);
        Check(counts == new ReadCounts(Complete: 1, NothingUnread: 1, Unavailable: 1, Failed: 1));
        Check(reads.Marks.SequenceEqual([(broken.Id, broken.Preview!.Id), (other.Id, other.Preview!.Id)]) && reads.Asks == 3);
        Console.WriteLine("PASS Marking many read goes one by one, counts each outcome, and retries nothing");

        // A linked person read through one service keeps its own Mark unread while another member is still unread.
        var kimG = Chat("google:kim", "Google Messages", "Kim", 16) with { UnreadCount = 1 };
        var kimM = Chat("messenger:kim", "Messenger", "Kim", 17) with { UnreadCount = 1 };
        var kimId = await f.Merges.MergeAsync("Kim", [kimG, kimM]);
        await f.Merges.SetAsync(kimId, g => g with { MarkedUnread = true });
        f.Reader.Chats = [lauren, quiet, locked, broken, patG, patM, other, kimG, kimM];
        await chats.RefreshCommand.ExecuteAsync(null);
        var kim = Target(kimId);
        Check(await read.MarkAsync(kim with { Members = [.. kim.Members.Where(m => m.Id == kimM.Id)] }, _ => null) == ReadOutcome.Complete);
        Check(f.Merges.Find(kimId) is { MarkedUnread: true });
        Check(await read.MarkAsync(Target(kimId), _ => null) == ReadOutcome.Complete && f.Merges.Find(kimId) is { MarkedUnread: false });
        Console.WriteLine("PASS A linked person read through one service keeps its Mark unread until every member is read");
    }

    private static void TagInk()
    {
        var backgrounds = new[] { BubbleColours.ConsoleLight, BubbleColours.ConsoleDark, new Rgba(0x20, 0x20, 0x20) };
        var checkedCount = 0;
        void Hold(BubbleFamily family, string? choice)
        {
            foreach (var dark in new[] { false, true })
                foreach (var background in backgrounds)
                {
                    var fill = BubbleColours.Fill(family, choice, dark);
                    var ink = BubbleColours.TagInk(family, choice, dark, background);
                    Check(BubbleColours.Contrast(ink, background) >= BubbleColours.MinimumContrast);
                    // A colour already readable is kept exactly; one that is not keeps its hue. A grey has no hue to
                    // keep.
                    if (BubbleColours.Contrast(fill, background) >= BubbleColours.MinimumContrast) Check(ink == fill.Opaque);
                    else if (Chroma(fill) > 0) Check(HueShift(fill, ink) <= 12);
                    checkedCount++;
                }
        }
        foreach (var family in Enum.GetValues<BubbleFamily>())
        {
            Hold(family, null);
            foreach (var swatch in BubbleColours.Swatches) Hold(family, swatch.Id);
        }
        var grid = Enumerable.Range(0, 8).Select(n => (byte)Math.Round(n * 255 / 7.0)).ToArray();
        foreach (var r in grid) foreach (var g in grid) foreach (var b in grid)
            Hold(BubbleFamily.Messenger, BubbleColours.Hex(new Rgba(r, g, b)));
        Check(checkedCount > 3000);
        Check(BubbleColours.TagFamily("Google Messages", "RCS") == BubbleFamily.GoogleRcs &&
            BubbleColours.TagFamily("Google Messages", "MMS") == BubbleFamily.GoogleSms &&
            BubbleColours.TagFamily("Google Messages", null) == BubbleFamily.GoogleUnknown &&
            BubbleColours.TagFamily("Messenger", "RCS") == BubbleFamily.Messenger &&
            BubbleColours.TagFamily("Instagram", null) == BubbleFamily.Instagram &&
            BubbleColours.TagFamily("Google Voice", null) == BubbleFamily.GoogleVoice);
        Console.WriteLine("PASS Service tags read at 4.5:1 on both console backgrounds in every colour, keeping their hue");
    }

    private static int Chroma(Rgba c) => Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));
    private static double HueShift(Rgba a, Rgba b)
    {
        var shift = Math.Abs(BubbleColours.ToHsl(a).Hue - BubbleColours.ToHsl(b).Hue) % 360;
        return Math.Min(shift, 360 - shift);
    }

    private static ChatMessage Said(string chatId, string id, int minutesAgo, bool outgoing = false) =>
        new(id, chatId, outgoing ? "me" : "them", null, At.AddMinutes(-minutesAgo), id, "Synthetic", "text", outgoing,
            false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    // Every conversation's last line is incoming and is its newest activity, unless a check says otherwise.
    private static ChatSummary Chat(string id, string network, string title, int minutesAgo, string? phone = null) =>
        new(id, "account:" + network, title, network, "single", At.AddMinutes(-minutesAgo), 0, false, false, false, false, null,
            Said(id, id + ":last", minutesAgo), [], null, null, ChatCapabilities.Unknown,
            [new("me", "Me", IsSelf: true), new(id + ":person", title, null, false, phone)], 2);

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Console target assertion failed at ConsoleTargetChecks.cs:{line}");
    }

    private sealed class Fixture
    {
        public readonly Store Store = new();
        public readonly PrivateState State;
        public readonly MergedConversations Merges;
        public readonly Reader Reader = new();
        public Fixture() { State = new(Store, new Tokens()); Merges = new(State); }
    }

    // Counts every question and every marker, and never reaches anything.
    private sealed class Reads : IReadStateWriter
    {
        public readonly HashSet<string> Unavailable = [];
        public readonly HashSet<string> Throw = [];
        public readonly List<(string Chat, string Message)> Marks = [];
        public int Asks;
        public Action? During;
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default)
        { Asks++; return Task.FromResult(!Unavailable.Contains(chatId)); }
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            Marks.Add((chatId, messageId));
            During?.Invoke();
            return Throw.Contains(chatId) ? Task.FromException(new InvalidOperationException("Synthetic marker failure.")) : Task.CompletedTask;
        }
    }

    private sealed class Reader : IChatReader
    {
        public ChatSummary[] Chats = [];
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-console-profile");
    }

    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))]);
    }
}
