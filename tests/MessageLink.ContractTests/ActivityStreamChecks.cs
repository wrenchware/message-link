using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading.Channels;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The activity stream and what feeds it: the memory-only peek it looks messages up with, the sync coordinator's
// applied- batch tap, and the outbox's Submit. The stream is handed a peek that is also a sender and a chat reader
// whose every provider method throws and counts, so a stream that reached past the peek would fail here rather than
// cost a request.
internal static class ActivityStreamChecks
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await PeekedArrival();
        await PreviewAndGeneric();
        await Duplicates();
        await Derived();
        HistoryEvents();
        await HistoryRefresh();
        await ReadsCallsTyping();
        await SpamAndDeleted();
        await Capacity();
        await Connections();
        await Backfill();
        await Novelty();
        await ProfileChange();
        await SummaryIsCountsOnly();
        Glimpses();
        await SyncTap();
        await OutboxSubmit();
        await MergedTimedMute();
    }

    // 1. A peekable arrival is one entry with the right sender, found in memory; 200 more cost no provider call.
    private static async Task PeekedArrival()
    {
        await using var run = new Run();
        var chat = Chat("messenger:g1", people: [new("p1", "Ann"), new("p2", "Bob")]);
        run.Peek.Put(Msg("m1", chat.Id, sender: "p2"));
        run.Stream.Offer(Batch([New(chat.Id, "m1")], chat));
        await Until(() => run.Stream.Snapshot().Count == 1);
        var entry = run.Stream.Snapshot()[0];
        Check(entry.Kind == ActivityKind.Message && entry.Source == ActivitySource.Peek && entry.SenderName == "Bob" && entry.Message?.Id == "m1" &&
            !entry.IsOutgoing && entry.IsGroup && entry.ChatId == chat.Id && entry.DisplayChatId == chat.Id && entry.Network == "Messenger");
        for (var index = 0; index < 200; index++)
        {
            run.Peek.Put(Msg("n" + index, chat.Id, sender: "p1"));
            run.Stream.Offer(Batch([New(chat.Id, "n" + index)], chat));
        }
        await Until(() => run.Stream.Snapshot().Count == 201);
        Check(run.Peek.Resolves == 0 && run.Peek.Reads == 0 && run.Peek.Peeks >= 201);
        Check(run.Stream.Snapshot().Skip(1).All(e => e.SenderName == "Ann" && e.Source == ActivitySource.Peek));
        // In the order offered.
        Check(run.Stream.Snapshot().Select(e => e.Sequence).SequenceEqual(run.Stream.Snapshot().Select(e => e.Sequence).Order()));
        Console.WriteLine("PASS Activity: a peekable arrival is one Message entry with its sender; 200 more never call Resolve or a chat read");
    }

    // 2. A miss falls back to the list's copy when it is the same message, else to a generic entry; either is final.
    private static async Task PreviewAndGeneric()
    {
        await using var run = new Run();
        var preview = Msg("p1m", "messenger:one", sender: "p9", text: "from the list");
        var one = Chat("messenger:one", type: "single", title: "Carol", preview: preview);
        var two = Chat("messenger:two", type: "single", title: "Dan");
        run.Stream.Offer(Batch([New(one.Id, "p1m")], one));
        run.Stream.Offer(Batch([New(two.Id, "x1")], two));
        await Until(() => run.Stream.Snapshot().Count == 2);
        var first = run.Stream.Snapshot();
        Check(first[0].Source == ActivitySource.ListPreview && first[0].Message?.Text == "from the list" && first[0].SenderName == "Carol");
        Check(first[1].Source == ActivitySource.Generic && first[1].Message is null && first[1].Kind == ActivityKind.Message && first[1].SenderName == "Dan");
        // Offered again once the backend has it: no second entry, and the first is left exactly as it was.
        run.Peek.Put(Msg("x1", two.Id, text: "now known"));
        run.Peek.Put(preview);
        run.Stream.Offer(Batch([New(two.Id, "x1"), New(one.Id, "p1m")], one, two));
        run.Peek.Put(Msg("marker", two.Id));
        run.Stream.Offer(Batch([New(two.Id, "marker")], two));
        await Until(() => run.Stream.Snapshot().Count == 3);
        var after = run.Stream.Snapshot();
        Check(ReferenceEquals(after[0], first[0]) && ReferenceEquals(after[1], first[1]) && after[2].Message?.Id == "marker");
        // A miss was asked three times (now, +750 ms, +2 s) before it fell back; the checks' clock fires every wait at
        // once.
        Check(run.Peek.PeeksOf("x1") >= 3 && run.Peek.Resolves == 0 && run.Peek.Reads == 0);
        Console.WriteLine("PASS Activity: a miss uses the matching list preview, else a generic line, and a later offer never changes it");
    }

    // 3. One entry per message however it is announced, and a confirmed send is not recorded again by its echo.
    private static async Task Duplicates()
    {
        await using var run = new Run();
        var chat = Chat("messenger:g2");
        run.Peek.Put(Msg("d1", chat.Id));
        run.Stream.Offer(Batch([New(chat.Id, "d1", "d1"), New(chat.Id, "d1")], chat));
        run.Stream.Offer(Batch([New(chat.Id, "d1")], chat));
        var sent = Msg("s1", chat.Id, sender: "me", outgoing: true);
        run.Stream.ObserveSent(sent);
        run.Peek.Put(sent);
        run.Stream.Offer(Batch([New(chat.Id, "s1")], chat));
        // The echo arriving first is the other order; the outbox's confirmation then adds nothing.
        var echoed = Msg("s2", chat.Id, sender: "me", outgoing: true);
        run.Peek.Put(echoed);
        run.Stream.Offer(Batch([New(chat.Id, "s2")], chat));
        run.Stream.ObserveSent(echoed);
        run.Peek.Put(Msg("end", chat.Id));
        run.Stream.Offer(Batch([New(chat.Id, "end")], chat));
        await Until(() => run.Stream.Snapshot().Any(e => e.Message?.Id == "end"));
        var entries = run.Stream.Snapshot();
        Check(entries.Count(e => e.Message?.Id == "d1") == 1 && entries.Count(e => e.Message?.Id == "s1") == 1 && entries.Count(e => e.Message?.Id == "s2") == 1);
        Check(entries.Single(e => e.Message?.Id == "s1") is { Source: ActivitySource.Outbox, IsOutgoing: true });
        Check(entries.Single(e => e.Message?.Id == "s2") is { Source: ActivitySource.Peek, IsOutgoing: true });
        Check(run.Stream.Summary().Contains(" sent=1 ", StringComparison.Ordinal));
        Console.WriteLine("PASS Activity: duplicate ids give one entry, and a confirmed send and its echo give one");
    }

    // 4. Edits, unsends and reactions need an earlier copy, from the stream's own table or the conversation cache.
    private static async Task Derived()
    {
        var snapshots = new Dictionary<string, HistorySnapshot>(StringComparer.Ordinal);
        await using var run = new Run(cached: id => snapshots.GetValueOrDefault(id)?.Messages);
        var chat = Chat("messenger:g3", people: [new("p1", "Ann"), new("p2", "Bob")]);
        run.Peek.Put(Msg("e1", chat.Id, text: "first"));
        run.Stream.Offer(Batch([New(chat.Id, "e1")], chat));
        await Until(() => run.Stream.Snapshot().Count == 1);
        // Each change is looked up before the next is put in memory, as a backend's memory would move.
        async Task Change(ChatMessage next)
        {
            var before = run.Peek.PeeksOf(next.Id);
            run.Peek.Put(next);
            run.Stream.Offer(Batch([Update(chat.Id, next.Id)], chat));
            await Until(() => run.Peek.PeeksOf(next.Id) > before);
        }
        // Edited: EditedAt newly set and the text changed.
        await Change(Msg("e1", chat.Id, text: "second", edited: T0.AddMinutes(1)));
        // A reaction added by Bob, then taken away.
        await Change(Msg("e1", chat.Id, text: "second", edited: T0.AddMinutes(1), reactions: [new("❤", "p2")]));
        await Change(Msg("e1", chat.Id, text: "second", edited: T0.AddMinutes(1)));
        // Delivery moving says nothing.
        await Change(Msg("e1", chat.Id, text: "second", edited: T0.AddMinutes(1), delivery: new("DELIVERED", 1, null, null, new Dictionary<string, bool?>())));
        // Taken back, announced as a deletion.
        run.Stream.Offer(Batch([new(RealtimeKind.MessageDeleted, chat.Id, ["e1"])], chat));
        await Until(() => run.Stream.Snapshot().Count == 5);
        var kinds = run.Stream.Snapshot().Select(e => e.Kind).ToArray();
        Check(kinds.SequenceEqual([ActivityKind.Message, ActivityKind.Edited, ActivityKind.Reaction, ActivityKind.Reaction, ActivityKind.Unsent]));
        var reactions = run.Stream.Snapshot().Where(e => e.Kind == ActivityKind.Reaction).ToArray();
        Check(reactions[0].Detail == "+❤" && reactions[0].SenderName == "Bob" && reactions[1].Detail == "-❤" && reactions[1].SenderName == "Bob");
        Check(run.Stream.Snapshot()[1].Message?.Text == "second" && run.Stream.Snapshot()[4].Message?.Text == "second");
        // No earlier copy anywhere: an edit, a reaction and a deletion of a message never seen record nothing.
        run.Peek.Put(Msg("u1", chat.Id, text: "changed", edited: T0.AddMinutes(2), reactions: [new("👍", "p1")]));
        run.Stream.Offer(Batch([Update(chat.Id, "u1"), new(RealtimeKind.MessageDeleted, chat.Id, ["u2"])], chat));
        // An earlier copy held only by the conversation cache is enough.
        snapshots[chat.Id] = new HistorySnapshot(chat, [Msg("c1", chat.Id, text: "cached")], null, false, new HashSet<string>());
        run.Peek.Put(Msg("c1", chat.Id, text: "cached, edited", edited: T0.AddMinutes(3)));
        run.Stream.Offer(Batch([Update(chat.Id, "c1")], chat));
        await Until(() => run.Stream.Snapshot().Count == 6);
        // Fixed: nothing signals that the cached edit was not added a second time.
        await Task.Delay(100);
        Check(run.Stream.Snapshot().Count == 6 && run.Stream.Snapshot()[5] is { Kind: ActivityKind.Edited, Message.Id: "c1" });
        Check(run.Peek.Resolves == 0 && run.Peek.Reads == 0);
        Console.WriteLine("PASS Activity: edit, unsend and reaction are recorded only against an earlier copy, own or cached");
    }

    // 4b. Read only for the newest outgoing message and only when someone new read it; calls and voicemail by kind;
    // typing once per start and at most once a minute.
    private static async Task ReadsCallsTyping()
    {
        await using var run = new Run();
        var chat = Chat("gvoice:acct:r1", people: [new("me", "Me", IsSelf: true), new("p2", "Bob"), new("p3", "Cy")]);
        async Task Change(ChatMessage next)
        {
            var before = run.Peek.PeeksOf(next.Id);
            run.Peek.Put(next);
            run.Stream.Offer(Batch([new(RealtimeKind.MessageChanged, chat.Id, [next.Id], false, T0, ReceiptOnly: true)], chat));
            await Until(() => run.Peek.PeeksOf(next.Id) > before);
        }
        static MessageDelivery Seen(params string[] people) =>
            new("SUCCESS", null, null, null, people.ToDictionary(person => person, _ => (bool?)true));
        run.Stream.ObserveSent(Msg("older", chat.Id, sender: "me", outgoing: true, at: T0.AddMinutes(1)));
        run.Stream.ObserveSent(Msg("newest", chat.Id, sender: "me", outgoing: true, at: T0.AddMinutes(2)));
        await Until(() => run.Stream.Snapshot().Count == 2);
        await Change(Msg("older", chat.Id, sender: "me", outgoing: true, at: T0.AddMinutes(1), delivery: Seen("p2")));
        await Change(Msg("newest", chat.Id, sender: "me", outgoing: true, at: T0.AddMinutes(2), delivery: Seen("p3")));
        await Change(Msg("newest", chat.Id, sender: "me", outgoing: true, at: T0.AddMinutes(2), delivery: Seen("p3")));
        await Until(() => run.Stream.Snapshot().Count == 3);
        Check(run.Stream.Snapshot()[2] is { Kind: ActivityKind.Read, SenderName: "Cy", IsOutgoing: true, Message.Id: "newest" });
        run.Peek.Put(Msg("call", chat.Id, sender: "p2", text: null) with { CallKind = "missed" });
        run.Peek.Put(Msg("vm", chat.Id, sender: "p2", text: "call me back") with { CallKind = "voicemail" });
        run.Stream.Offer(Batch([New(chat.Id, "call", "vm")], chat));
        await Until(() => run.Stream.Snapshot().Count == 5);
        Check(run.Stream.Snapshot()[3] is { Kind: ActivityKind.Call, Detail: "missed", SenderName: "Bob" } &&
            run.Stream.Snapshot()[4] is { Kind: ActivityKind.Voicemail, Detail: "call me back" });
        TypingUpdate Typing(params string[] people) => new(chat.Id, people.Select(person => new TypingParticipant(person, "Bob", T0.AddSeconds(5))).ToArray());
        run.Clock.Now = T0;
        run.Stream.ObserveTyping(Typing("p2"));
        run.Stream.ObserveTyping(Typing("p2"));
        run.Stream.ObserveTyping(Typing());
        run.Clock.Now = T0.AddSeconds(30);
        run.Stream.ObserveTyping(Typing("p2"));
        run.Stream.ObserveTyping(Typing());
        run.Clock.Now = T0.AddSeconds(90);
        run.Stream.ObserveTyping(Typing("p2"));
        run.Peek.Put(Msg("end", chat.Id));
        run.Stream.Offer(Batch([New(chat.Id, "end")], chat));
        await Until(() => run.Stream.Snapshot().Any(e => e.Message?.Id == "end"));
        Check(run.Stream.Snapshot().Count(e => e.Kind == ActivityKind.Typing) == 2 &&
            run.Stream.Snapshot().Where(e => e.Kind == ActivityKind.Typing).All(e => e is { SenderName: "Bob", Message: null, Source: ActivitySource.State }));
        Check(run.Stream.Summary().Contains(" reads=1 calls=2 typing=2 ", StringComparison.Ordinal));
        Console.WriteLine("PASS Activity: read is recorded for the newest outgoing message's new reader only; calls and voicemail by kind; typing once a minute at most");
    }

    // 5. Spam records nothing; a deleted conversation takes its entries with it.
    private static async Task SpamAndDeleted()
    {
        await using var run = new Run();
        var spam = Chat("gvoice:acct:spam", spam: true);
        var gone = Chat("messenger:gone");
        var kept = Chat("messenger:kept");
        run.Peek.Put(Msg("sp1", spam.Id));
        run.Peek.Put(Msg("g1", gone.Id));
        run.Peek.Put(Msg("k1", kept.Id));
        run.Stream.Offer(Batch([New(spam.Id, "sp1"), New(gone.Id, "g1"), New(kept.Id, "k1")], spam, gone, kept));
        await Until(() => run.Stream.Snapshot().Count == 2);
        Check(run.Stream.Snapshot().All(e => e.ChatId != spam.Id));
        run.Stream.Offer(Batch([new(RealtimeKind.ChatDeleted, Ids: [gone.Id])]));
        await Until(() => run.Stream.Snapshot().Count == 1);
        Check(run.Stream.Snapshot()[0].ChatId == kept.Id);
        Console.WriteLine("PASS Activity: a spam conversation records nothing and a deleted one removes its entries");
    }

    // 6. A thousand entries are kept; the oldest goes and is counted.
    private static async Task Capacity()
    {
        await using var run = new Run();
        var chat = Chat("messenger:big");
        var ids = Enumerable.Range(0, 1001).Select(index => "b" + index).ToArray();
        foreach (var id in ids) run.Peek.Put(Msg(id, chat.Id));
        run.Stream.Offer(Batch([new(RealtimeKind.MessageChanged, chat.Id, ids, true)], chat));
        await Until(() => run.Stream.Summary().Contains(" dropped=1", StringComparison.Ordinal));
        var entries = run.Stream.Snapshot();
        Check(entries.Count == 1000 && entries[0].Message?.Id == "b1" && entries[^1].Message?.Id == "b1000");
        Console.WriteLine("PASS Activity: capacity 1,000 keeps the newest thousand and counts the one dropped");
    }

    // 7. Connection lines only on a real change of state, and none while the app is starting.
    private static async Task Connections()
    {
        await using var run = new Run(launchedAt: T0);
        run.Clock.Now = T0.AddSeconds(1);
        run.Stream.Offer(Batch([new(RealtimeKind.Connected, Scope: "messenger:"), new(RealtimeKind.Disconnected, Scope: "instagram:")]));
        run.Clock.Now = T0.AddSeconds(4);
        run.Stream.Offer(Batch([new(RealtimeKind.Connected, Scope: "instagram:")]));
        run.Clock.Now = T0.AddSeconds(30);
        run.Stream.Offer(Batch([new(RealtimeKind.Disconnected, Scope: "messenger:")]));
        run.Stream.Offer(Batch([new(RealtimeKind.Disconnected, Scope: "messenger:")]));
        run.Stream.Offer(Batch([new(RealtimeKind.Connected, Scope: "messenger:"), new(RealtimeKind.Connected, Scope: "instagram:")]));
        run.Stream.Offer(Batch([new(RealtimeKind.AuthenticationRequired, Scope: "gvoice:acct:")]));
        run.Stream.Offer(Batch([new(RealtimeKind.AuthenticationRequired, Scope: "google-direct:", SignInOnly: true)]));
        await Until(() => run.Stream.Snapshot().Count == 4);
        // Fixed: nothing signals that the stream took no further entries.
        await Task.Delay(100);
        var entries = run.Stream.Snapshot();
        Check(entries.Count == 4 && entries[0] is { Kind: ActivityKind.Disconnected, Network: "Messenger", Source: ActivitySource.State } &&
            entries[1] is { Kind: ActivityKind.Connected, Network: "Messenger" } && entries[2] is { Kind: ActivityKind.SignInNeeded, Network: "Google Voice", Detail: null } &&
            entries[3] is { Kind: ActivityKind.SignInNeeded, Network: "Google Messages", Detail: ActivityEntry.SignInOnly });
        Check(run.Stream.Summary().Contains(" connections=4 ", StringComparison.Ordinal));
        Console.WriteLine("PASS Activity: disconnect then connect gives two lines, a repeat gives none, the start-up quiet gives none");
    }

    // 8. A message older than its scope's connection is backfill; one after it is not.
    private static async Task Backfill()
    {
        await using var run = new Run();
        var chat = Chat("messenger:bf");
        run.Clock.Now = T0;
        run.Stream.Offer(Batch([new(RealtimeKind.Connected, Scope: "messenger:")]));
        run.Peek.Put(Msg("old", chat.Id, at: T0.AddMinutes(-5)));
        run.Peek.Put(Msg("new", chat.Id, at: T0.AddSeconds(3)));
        run.Stream.Offer(Batch([New(chat.Id, "old"), New(chat.Id, "new")], chat));
        await Until(() => run.Stream.Snapshot().Count(e => e.Kind == ActivityKind.Message) == 2);
        var messages = run.Stream.Snapshot().Where(e => e.Kind == ActivityKind.Message).ToArray();
        Check(messages[0] is { IsBackfill: true, Message.Id: "old" } && messages[1] is { IsBackfill: false, Message.Id: "new" });
        // A resync moves the since as a reconnect does, as it does the notifier's, and is no line of its own.
        run.Clock.Now = T0.AddHours(1);
        run.Stream.Offer(Batch([new(RealtimeKind.ResyncRequired, Scope: "messenger:")]));
        run.Peek.Put(Msg("replayed", chat.Id, at: T0.AddMinutes(30)));
        run.Peek.Put(Msg("live", chat.Id, at: T0.AddHours(1).AddSeconds(1)));
        run.Stream.Offer(Batch([New(chat.Id, "replayed", "live")], chat));
        await Until(() => run.Stream.Snapshot().Count(e => e.Kind == ActivityKind.Message) == 4);
        messages = run.Stream.Snapshot().Where(e => e.Kind == ActivityKind.Message).ToArray();
        Check(messages[2] is { IsBackfill: true, Message.Id: "replayed" } && messages[3] is { IsBackfill: false, Message.Id: "live" });
        // From before launch, however the event labels it: the rows a history page stores, and a reaction on an older
        // message of one's own that nothing holds a copy of. Neither is an arrival, and with no earlier copy nothing at
        // all.
        run.Peek.Put(Msg("h1", chat.Id, at: T0.AddHours(-2)));
        run.Peek.Put(Msg("h2", chat.Id, at: T0.AddHours(-3)));
        run.Peek.Put(Msg("mine", chat.Id, sender: "me", outgoing: true, at: T0.AddDays(-7), reactions: [new("❤", "p1")]));
        run.Stream.Offer(Batch([New(chat.Id, "h1", "h2"), New(chat.Id, "mine")], chat));
        run.Peek.Put(Msg("end", chat.Id, at: T0.AddHours(2)));
        run.Stream.Offer(Batch([New(chat.Id, "end")], chat));
        await Until(() => run.Stream.Snapshot().Any(e => e.Message?.Id == "end"));
        var entries = run.Stream.Snapshot();
        Check(entries.Count(e => e.Kind == ActivityKind.Message) == 5 && !entries.Any(e => e.Message?.Id is "h1" or "h2" or "mine"));
        Check(entries.Count(e => e.Kind is ActivityKind.Connected or ActivityKind.Disconnected) == 1);
        Check(run.Stream.Summary().Contains("messages=5 peek=5 ", StringComparison.Ordinal) &&
            run.Stream.Summary().Contains(" reactions=0 ", StringComparison.Ordinal) && run.Stream.Summary().Contains(" connections=1 ", StringComparison.Ordinal));
        Console.WriteLine("PASS Activity: before its connection or a resync is backfill; history and a reaction on an older uncached message record nothing");
    }

    // 8b. Whether a message is new is the event's word and the stream's own memory, never the conversation cache's; and
    // a read goes to the newest outgoing message of everything known, however many a receipt names.
    private static async Task Novelty()
    {
        var snapshots = new Dictionary<string, HistorySnapshot>(StringComparer.Ordinal);
        await using var run = new Run(cached: id => snapshots.GetValueOrDefault(id)?.Messages);
        var chat = Chat("messenger:nv", people: [new("me", "Me", IsSelf: true), new("p2", "Bob"), new("p3", "Cy")]);
        // The open conversation re-read B before B's own batch arrived, so the cache's copy is B itself: still an
        // arrival.
        var b = Msg("B", chat.Id, sender: "p2", text: "second");
        var older = Msg("old", chat.Id, sender: "me", outgoing: true, at: T0.AddDays(-7));
        snapshots[chat.Id] = new HistorySnapshot(chat, [older, b], null, false, new HashSet<string>());
        run.Peek.Put(b);
        run.Stream.Offer(Batch([New(chat.Id, "B")], chat));
        await Until(() => run.Stream.Snapshot().Count == 1);
        Check(run.Stream.Snapshot()[0] is { Kind: ActivityKind.Message, Source: ActivitySource.Peek, SenderName: "Bob", Message.Id: "B" });
        // A reaction on an older message the cache holds, announced as new the way Messenger announces one: a reaction.
        run.Peek.Put(older with { Reactions = [new("❤", "p2")] });
        run.Stream.Offer(Batch([New(chat.Id, "old")], chat));
        await Until(() => run.Stream.Snapshot().Count == 2);
        Check(run.Stream.Snapshot()[1] is { Kind: ActivityKind.Reaction, Detail: "+❤", SenderName: "Bob", IsOutgoing: false, Message.Id: "old" });
        // One receipt naming two outgoing messages the stream never saw, the older first: one read, for the newer.
        var r1 = Msg("r1", chat.Id, sender: "me", outgoing: true, at: T0.AddMinutes(1));
        var r2 = Msg("r2", chat.Id, sender: "me", outgoing: true, at: T0.AddMinutes(2));
        snapshots[chat.Id] = new HistorySnapshot(chat, [older, b, r1, r2], null, false, new HashSet<string>());
        var seen = new MessageDelivery("SUCCESS", null, null, null, new Dictionary<string, bool?> { ["p3"] = true });
        run.Peek.Put(r1 with { Delivery = seen });
        run.Peek.Put(r2 with { Delivery = seen });
        run.Stream.Offer(Batch([new(RealtimeKind.MessageChanged, chat.Id, ["r1", "r2"], false, T0, ReceiptOnly: true)], chat));
        run.Peek.Put(Msg("end", chat.Id));
        run.Stream.Offer(Batch([New(chat.Id, "end")], chat));
        await Until(() => run.Stream.Snapshot().Any(e => e.Message?.Id == "end"));
        var reads = run.Stream.Snapshot().Where(e => e.Kind == ActivityKind.Read).ToArray();
        Check(reads.Length == 1 && reads[0] is { Message.Id: "r2", SenderName: "Cy", IsOutgoing: true });
        Check(run.Stream.Summary().Contains("messages=2 peek=2 ", StringComparison.Ordinal) && run.Stream.Summary().Contains(" reactions=1 reads=1 ", StringComparison.Ordinal));
        Check(run.Peek.Resolves == 0 && run.Peek.Reads == 0);
        Console.WriteLine("PASS Activity: a cached copy never hides an arrival, a new-labelled reaction is a reaction, and one receipt reads once for the newest");
    }

    private static void HistoryEvents()
    {
        using var data = JsonDocument.Parse("""
            {"messages":{"7":["old","live"]},"deleted":{"7":["gone-old","gone-live"]},
             "history":{"7":["old","gone-old"]},"receipts":{"7":["read"]}}
            """);
        var events = MessengerModels.MessageEvents(data.RootElement, T0).ToArray();
        Check(events.Length == 5);
        Check(events.Single(e => e.Ids!.Contains("messenger:old")) is { IsHistory: true, IsNewMessage: false, ReceiptOnly: false });
        Check(events.Single(e => e.Ids!.Contains("messenger:live")) is { IsHistory: false, IsNewMessage: true });
        Check(events.Single(e => e.Ids!.Contains("messenger:gone-old")) is { Kind: RealtimeKind.MessageDeleted, IsHistory: true });
        Check(events.Single(e => e.Ids!.Contains("messenger:gone-live")) is { Kind: RealtimeKind.MessageDeleted, IsHistory: false });
        Check(events.Single(e => e.ReceiptOnly) is { IsHistory: false, IsNewMessage: false });
        Check(events.All(e => e.ChatId == "messenger:7" && e.ReceivedAt == T0 && e.Ids!.Count == 1));
        Console.WriteLine("PASS Activity: a mixed Messenger table keeps fetched history separate from live changes and receipts by message id");
    }

    // Browsing can fill in old reactions, edits and reads absent from a cached copy. None is a new event; the hydrated
    // copy must still become the baseline, so a genuine subsequent reaction on this same old message is reported once.
    private static async Task HistoryRefresh()
    {
        var chat = Chat("messenger:history", people: [new("me", "You", null, true), new("p2", "Synthetic")]);
        var old = Msg("old", chat.Id, at: T0.AddDays(-2), sender: "me", outgoing: true);
        var gone = Msg("gone", chat.Id, at: T0.AddDays(-3));
        var cached = new HistorySnapshot(chat, [gone, old], null, false, new HashSet<string>());
        await using var run = new Run(cached: id => id == chat.Id ? cached.Messages : null);
        var refreshed = old with { Text = "updated history", EditedAt = T0.AddDays(-1), Reactions = [new("👍", "me")],
            Delivery = new(null, null, true, null, new Dictionary<string, bool?> { ["p2"] = true }) };
        run.Peek.Put(refreshed);
        run.Peek.Put(Msg("recent-history", chat.Id));
        run.Stream.Offer(Batch([
            new(RealtimeKind.MessageChanged, chat.Id, [old.Id, "recent-history"], false, T0, IsHistory: true),
            new(RealtimeKind.MessageDeleted, chat.Id, [gone.Id], false, T0, IsHistory: true)], chat));
        run.Peek.Put(Msg("marker", chat.Id));
        run.Stream.Offer(Batch([New(chat.Id, "marker")], chat));
        await Until(() => run.Stream.Snapshot().Any(e => e.Message?.Id == "marker"));
        Check(run.Stream.Snapshot().Count == 1 && run.Stream.Summary().Contains(" edits=0 unsends=0 reactions=0 reads=0 ", StringComparison.Ordinal));

        run.Peek.Put(refreshed with { Reactions = [new("👍", "me"), new("❤", "p2")] });
        run.Stream.Offer(Batch([Update(chat.Id, old.Id)], chat));
        await Until(() => run.Stream.Snapshot().Count == 2);
        Check(run.Stream.Snapshot()[1] is { Kind: ActivityKind.Reaction, Detail: "+❤", SenderName: "Synthetic", At: var at } && at == T0);
        // Removing that live reaction must use the hydrated baseline as well, retaining the historical self-reaction.
        run.Peek.Put(refreshed);
        run.Stream.Offer(Batch([Update(chat.Id, old.Id)], chat));
        await Until(() => run.Stream.Snapshot().Count == 3);
        Check(run.Stream.Snapshot()[2] is { Kind: ActivityKind.Reaction, Detail: "-❤" });
        run.Stream.Offer(Batch([Update(chat.Id, old.Id), new(RealtimeKind.MessageDeleted, chat.Id, [gone.Id])], chat));
        run.Peek.Put(Msg("end-history", chat.Id));
        run.Stream.Offer(Batch([New(chat.Id, "end-history")], chat));
        await Until(() => run.Stream.Snapshot().Any(e => e.Message?.Id == "end-history"));
        Check(run.Stream.Snapshot().Count == 4 && run.Peek.Resolves == 0 && run.Peek.Reads == 0);
        Console.WriteLine("PASS Activity: history hydrates reactions, edits, reads and deletions quietly; later live reactions on an old message appear once");
    }

    // 9. Another profile clears everything and says so.
    private static async Task ProfileChange()
    {
        await using var run = new Run();
        var resets = 0;
        string? cleared = null;
        run.Stream.Reset += (_, _) => resets++;
        run.Stream.Clearing += (_, summary) => cleared = summary;
        var chat = Chat("messenger:pr");
        run.Peek.Put(Msg("a1", chat.Id));
        run.Stream.Offer(Batch([New(chat.Id, "a1")], chat));
        await Until(() => run.Stream.Snapshot().Count == 1);
        run.Tokens.Value = "another-profile";
        run.Peek.Put(Msg("a2", chat.Id));
        run.Stream.Offer(Batch([New(chat.Id, "a2")], chat));
        await Until(() => resets == 1 && run.Stream.Snapshot().Count == 1);
        Check(run.Stream.Snapshot()[0].Message?.Id == "a2" && run.Stream.Summary().Contains(" messages=1 ", StringComparison.Ordinal));
        // What the first profile's counts came to is handed out before they are zeroed, so the log keeps it.
        Check(cleared is not null && cleared.StartsWith("activity summary messages=1 peek=1 ", StringComparison.Ordinal));
        // The first profile's message is not known to the second: offered again, it is new to it.
        run.Stream.Offer(Batch([New(chat.Id, "a1")], chat));
        await Until(() => run.Stream.Snapshot().Count == 2);
        Console.WriteLine("PASS Activity: a profile change hands out the counts, then clears the list, tables and counts and raises Reset");
    }

    // 10. The log line is counts and fixed words only.
    private static async Task SummaryIsCountsOnly()
    {
        await using var run = new Run();
        var chat = Chat("messenger:SENTINEL-NAME", title: "SENTINEL-NAME", people: [new("p1", "SENTINEL-NAME")]);
        run.Peek.Put(Msg("SENTINEL-TEXT", chat.Id, name: "SENTINEL-NAME", text: "SENTINEL-TEXT"));
        run.Stream.Offer(Batch([New(chat.Id, "SENTINEL-TEXT"), new(RealtimeKind.Disconnected, Scope: "messenger:")], chat));
        run.Stream.ObserveTyping(new(chat.Id, [new("p1", "SENTINEL-NAME", T0.AddSeconds(5))]));
        run.Stream.ObserveSent(Msg("SENTINEL-SENT", chat.Id, sender: "me", text: "SENTINEL-TEXT", outgoing: true));
        await Until(() => run.Stream.Snapshot().Count == 4);
        var summary = run.Stream.Summary();
        Check(Regex.IsMatch(summary, @"^activity summary( [a-z_]+=\d+)+$") && !summary.Contains("SENTINEL", StringComparison.Ordinal));
        Check(summary == "activity summary messages=1 peek=1 preview=0 generic=0 sent=1 edits=0 unsends=0 reactions=0 reads=0 calls=0 typing=1 connections=1 dropped=0");
        Console.WriteLine("PASS Activity: the summary line is counts only and carries no name or text fed in");
    }

    // 11. Instagram's kept copy of an arrival answers a peek even once its conversation is open, disturbing nothing.
    private static void Glimpses()
    {
        var glimpses = new InstagramSessionKnowledge();
        var first = Msg("instagram:a:msg:1", "instagram:a:chat:c");
        glimpses.Arrived([], [first]);
        glimpses.Opened("instagram:a:chat:c");
        Check(glimpses.Answer("instagram:a:chat:c", first.Id) is (null, "conversation"));
        Check(ReferenceEquals(glimpses.Peek(first.Id), first));
        // Peek does not count as opening a conversation.
        var other = Msg("instagram:a:msg:2", "instagram:a:chat:d");
        glimpses.Arrived([], [other]);
        Check(ReferenceEquals(glimpses.Peek(other.Id), other) && glimpses.Answer("instagram:a:chat:d", other.Id) is ({ } copy, "list") && ReferenceEquals(copy, other));
        // Nor does it move the first copy to the back of the queue: 199 more push it, the oldest, out.
        for (var index = 0; index < 199; index++) glimpses.Arrived([], [Msg("instagram:a:msg:x" + index, "instagram:a:chat:e")]);
        Check(glimpses.Peek(first.Id) is null && glimpses.Peek(other.Id) is not null);
        glimpses.SignedOut();
        Check(glimpses.Peek(other.Id) is null);
        Console.WriteLine("PASS Activity: Instagram's glimpse answers a peek after its conversation opens, without reordering, evicting or opening");
    }

    // 12. The sync coordinator's tap: once per applied batch, late but once for a held one, on the offline path too.
    private static async Task SyncTap()
    {
        var feed = new Feed(); var backend = new Backend();
        using var chats = new ChatListViewModel(new InboxState(backend, follower: new NamedRows()));
        using var history = new ConversationViewModel(backend, new());
        using var outbox = new Outbox(backend);
        using var composer = new ComposerViewModel(backend, outbox);
        using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats.Inbox, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
        var taps = new List<AppliedBatch>();
        var lines = new List<string>();
        sync.BatchApplied += (_, batch) => { lock (taps) taps.Add(batch); };
        sync.Allocated += (_, line) => { lock (lines) lines.Add(line); };
        AppliedBatch[] Taps() { lock (taps) return [.. taps]; }
        sync.Start();
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
        await Until(() => composer.IsLive && chats.Chats.Count == 1 && !chats.IsBusy && Taps().Length == 1);
        Check(Taps()[0] is { Full: true } first && first.Events.Single().Kind == RealtimeKind.Connected);
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "one"));
        await Until(() => Taps().Length == 2);
        Check(Taps()[1] is { Full: false } second && second.Events.Single().ChatId == "one" && second.Chats.ContainsKey("one") && second.Chats.Count == 1);
        // Held by a busy list: nothing until it is applied, then once.
        backend.Hold = new();
        var loading = chats.RefreshCommand.ExecuteAsync(null);
        await Until(() => chats.IsBusy);
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "held"));
        await Until(() => sync.Status.StartsWith("Waiting", StringComparison.Ordinal));
        // Fixed: the check is that the event is held back while the load waits, and no signal says it was not let through.
        await Task.Delay(400);
        Check(!Taps().Any(tap => tap.Events.Any(e => e.ChatId == "held")));
        var hold = backend.Hold!; backend.Hold = null;
        hold.SetResult(new Page<ChatSummary>([], false, null, null)); await loading;
        await Until(() => Taps().Any(tap => tap.Events.Any(e => e.ChatId == "held")));
        // Fixed: nothing signals that the held event was not delivered a second time.
        await Task.Delay(400);
        Check(Taps().Count(tap => tap.Events.Any(e => e.ChatId == "held")) == 1);
        // A throwing listener leaves the sync live and is reported by its type alone.
        EventHandler<AppliedBatch> throwing = (_, _) => throw new InvalidOperationException("listener");
        sync.BatchApplied += throwing;
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "after"));
        await Until(() => chats.Chats.Any(c => c.Chat.Id == "after") && sync.ConnectionState == SyncState.Live);
        lock (lines) Check(lines.Contains("activity tap failed error=InvalidOperationException"));
        sync.BatchApplied -= throwing;
        // Offline: the connection events alone, not full, with no conversations.
        var before = Taps().Length;
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.Disconnected, Scope: "messenger:"));
        await Until(() => !composer.IsLive && Taps().Length == before + 1);
        Check(Taps()[^1] is { Full: false } offline && offline.Events.Single().Kind == RealtimeKind.Disconnected && offline.Chats.Count == 0);
        // Connected again: a full resync, and the tap says so.
        await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
        await Until(() => composer.IsLive && Taps().Length == before + 2);
        Check(Taps()[^1] is { Full: true });
        await sync.StopAsync();
        Console.WriteLine("PASS Activity: the sync tap fires once per applied batch, once for a held one, offline for connections, full on resync, and survives a throwing listener");
    }

    // 13. Submit: one submission, its local id at once, followed state by state; never a retry.
    private static async Task OutboxSubmit()
    {
        {
            var sender = new Sender();
            using var outbox = new Outbox(sender, followUpDelays: []);
            var changes = new List<string>();
            outbox.ItemChanged += (_, id) => { lock (changes) changes.Add(id); };
            var receipt = new TaskCompletionSource<SendReceipt>();
            var confirmation = new TaskCompletionSource<ChatMessage>();
            sender.Next = _ => receipt.Task;
            sender.Resolve = (_, _) => confirmation.Task;
            var id = outbox.Submit("messenger:o1", "hello");
            Check(outbox.Find(id) is { State: OutgoingState.Sending, CanRestoreText: true } && sender.Sends == 1);
            receipt.SetResult(new("messenger:o1", "pending-1"));
            await Until(() => outbox.Find(id)?.State == OutgoingState.Pending);
            confirmation.SetResult(Msg("real-1", "messenger:o1", outgoing: true, delivery: new("SUCCESS", null, null, null, new Dictionary<string, bool?>())));
            await Until(() => outbox.Find(id) is null);
            lock (changes) Check(changes.Count == 3 && changes.All(change => change == id));
            Check(sender.Sends == 1);
        }
        {
            var sender = new Sender { Next = _ => Task.FromException<SendReceipt>(new SendException(true, $"unknown")) };
            using var outbox = new Outbox(sender, followUpDelays: []);
            var id = outbox.Submit("messenger:o2", "hello");
            await Until(() => outbox.Find(id)?.State == OutgoingState.Unknown);
            // Fixed: nothing signals that an unknown send was not resolved or resent.
            await Task.Delay(200);
            Check(sender.Sends == 1 && outbox.Find(id)?.State == OutgoingState.Unknown && sender.Resolves == 0);
        }
        {
            var sender = new Sender { Next = _ => Task.FromException<SendReceipt>(new SendException(false, $"refused")) };
            using var outbox = new Outbox(sender, followUpDelays: []);
            var id = outbox.Submit("messenger:o3", "restore me");
            await Until(() => outbox.Find(id)?.State == OutgoingState.Rejected);
            Check(outbox.TakeRejectedOperation("messenger:o3") is { Text: "restore me" } taken && taken.LocalId == id && outbox.Find(id) is null && sender.Sends == 1);
        }
        {
            var never = new TaskCompletionSource<SendReceipt>();
            var sender = new Sender { Next = _ => never.Task };
            using var outbox = new Outbox(sender, followUpDelays: []);
            for (var index = 0; index < 100; index++) outbox.Submit("messenger:o4", "m" + index);
            var refused = false;
            try { outbox.Submit("messenger:o4", "one too many"); }
            catch (InvalidOperationException) { refused = true; }
            Check(refused && sender.Sends == 100);
        }
        Console.WriteLine("PASS Activity: Outbox.Submit sends once, follows Sending, Pending, removed, never retries an unknown outcome, keeps a refusal restorable and caps at 100");
    }

    // 14. A merged person's timed mute counts until its end and not after, though the group still says Muted until
    // something changes it.
    private static async Task MergedTimedMute()
    {
        var store = new Store();
        var tokens = new Tokens();
        var merges = new MergedConversations(new PrivateState(store, tokens), clock: new InstantClock(T0));
        await merges.EnsureLoadedAsync();
        var a = Chat("messenger:pa", type: "single", title: "Pat");
        var b = Chat("instagram:pb", type: "single", title: "Pat") with { Network = "Instagram" };
        var merged = await merges.MergeAsync("Pat", [a, b]);
        await merges.SetMutedAsync(merged, true, T0.AddMinutes(5));
        await using var run = new Run(merges: merges);
        run.Peek.Put(Msg("t1", a.Id, sender: "p1"));
        run.Stream.Offer(Batch([New(a.Id, "t1")], a));
        run.Clock.Now = T0.AddMinutes(10);
        run.Peek.Put(Msg("t2", a.Id, sender: "p1"));
        run.Stream.Offer(Batch([New(a.Id, "t2")], a));
        await Until(() => run.Stream.Snapshot().Count == 2);
        var entries = run.Stream.Snapshot();
        Check(merges.Find(merged) is { Muted: true } && entries.All(e => e.DisplayChatId == merged));
        Check(entries[0] is { Message.Id: "t1", IsMuted: true } && entries[1] is { Message.Id: "t2", IsMuted: false });
        Console.WriteLine("PASS Activity: a merged conversation's timed mute marks its entries muted until it ends, and not after");
    }

    // ---- Fixtures ----

    private static ChatSummary Chat(string id, string type = "group", string title = "Group", ChatMessage? preview = null, bool spam = false,
        ChatParticipant[]? people = null)
    {
        people ??= [new("p1", "Ann")];
        return new(id, "account", title, "Messenger", type, T0, 0, false, false, false, false, null, preview, [], null, null, ChatCapabilities.Unknown,
            people, people.Length, IsSpam: spam);
    }

    private static ChatMessage Msg(string id, string chatId, string sender = "p1", string? name = null, string? text = "hello", DateTimeOffset? at = null,
        bool outgoing = false, MessageReaction[]? reactions = null, MessageDelivery? delivery = null, DateTimeOffset? edited = null) =>
        new(id, chatId, sender, name, at ?? T0.AddMinutes(10), "", text, "text", outgoing, false, false, edited, null, [], reactions ?? [],
            delivery ?? new(null, null, null, null, new Dictionary<string, bool?>()));

    private static RealtimeEvent New(string chatId, params string[] ids) => new(RealtimeKind.MessageChanged, chatId, ids, true, T0);
    private static RealtimeEvent Update(string chatId, params string[] ids) => new(RealtimeKind.MessageChanged, chatId, ids, false, T0);
    private static AppliedBatch Batch(RealtimeEvent[] events, params ChatSummary[] chats) =>
        new(events, false, chats.ToDictionary(chat => chat.Id, StringComparer.Ordinal));

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Activity stream assertion failed at ActivityStreamChecks.cs:{line}");
    }

    // A stream with its worker running, on the calling thread's terms: onUiThread runs the action at once.
    private sealed class Run : IAsyncDisposable
    {
        public readonly PeekFake Peek = new();
        public readonly Tokens Tokens = new();
        public readonly InstantClock Clock = new(T0);
        public readonly ActivityStream Stream;
        private readonly CancellationTokenSource stop = new();
        private readonly Task worker;
        public Run(Func<string, IReadOnlyList<ChatMessage>?>? cached = null, DateTimeOffset? launchedAt = null, MergedConversations? merges = null)
        {
            Stream = new ActivityStream(Peek, Tokens, merges, cached, Clock, launchedAt: launchedAt ?? T0.AddHours(-1));
            worker = Task.Run(() => Stream.RunAsync(action => { action(); return Task.CompletedTask; }, stop.Token));
        }
        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            await worker;
            stop.Dispose();
        }
    }

    // Memory by dictionary. It is also the sender and the chat reader, and every provider call on it throws and counts.
    private sealed class PeekFake : IMessagePeek, IMessageSender, IChatReader
    {
        private readonly object gate = new();
        private readonly Dictionary<string, ChatMessage> messages = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> asked = new(StringComparer.Ordinal);
        public int Peeks, Resolves, Reads;
        public void Put(ChatMessage message) { lock (gate) messages[message.Id] = message; }
        public int PeeksOf(string id) { lock (gate) return asked.GetValueOrDefault(id); }
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Peeks);
            lock (gate)
            {
                asked[messageId] = asked.GetValueOrDefault(messageId) + 1;
                return ValueTask.FromResult(messages.TryGetValue(messageId, out var found) && found.ChatId == chatId ? found : null);
            }
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Resolves); throw new Exception("must not be called"); }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Resolves); throw new Exception("must not be called"); }
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Resolves); throw new Exception("must not be called"); }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Reads); throw new Exception("must not be called"); }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Reads); throw new Exception("must not be called"); }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Reads); throw new Exception("must not be called"); }
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public volatile string Value = "activity-profile";
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(Value);
    }

    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> rows = new(StringComparer.Ordinal);
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(rows.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { rows[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { rows.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. rows.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }

    // Now is set by hand; every timer fires at once, so the stream's waits cost the checks nothing.
    private sealed class InstantClock(DateTimeOffset start) : TimeProvider
    {
        private long ticks = start.UtcTicks;
        public DateTimeOffset Now
        {
            get => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref ticks, value.UtcTicks);
        }
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    // The outbox's provider: counts submissions and lookups, answers with what the check sets.
    private sealed class Sender : IMessageSender
    {
        public int Sends, Resolves;
        public Func<string, Task<SendReceipt>> Next { get; set; } = chatId => Task.FromResult(new SendReceipt(chatId, "pending"));
        public Func<string, string, Task<ChatMessage>> Resolve { get; set; } = (_, _) => throw new MessageLink.Core.Backend.BackendException(
            MessageLink.Core.Backend.BackendFailure.Unavailable, $"not yet");
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Sends); return Next(chatId); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Resolves); return Resolve(chatId, messageId); }
    }

    // Copied from SyncChecks, whose fakes are private to it.
    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }
    private sealed class Feed : IRealtimeFeed
    {
        public Channel<RealtimeEvent> Events { get; } = Channel.CreateUnbounded<RealtimeEvent>();
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            await foreach (var change in Events.Reader.ReadAllAsync(cancellationToken)) await receive(change, cancellationToken);
        }
    }
    private sealed class Backend : IChatReader, IMessageSender
    {
        public TaskCompletionSource<Page<ChatSummary>>? Hold { get; set; }
        private static ChatSummary Chat(string id) => new(id, "a", id, "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Hold is { } hold ? hold.Task : Task.FromResult(new Page<ChatSummary>([Chat("c")], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat(chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Sync must never submit a message");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("No pending messages in this fixture");
    }
}
