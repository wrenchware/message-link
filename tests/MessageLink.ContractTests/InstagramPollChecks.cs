using System.Text.Json;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Messaging;

// What Instagram's poll decides from the list it reads: which messages arrived, what the request ledger says, when it
// stops asking and what marking read may send. Each case is built so that only the rule under test can give its answer.
internal static class InstagramPollChecks
{
    private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static Task RunAsync()
    {
        Arrivals();
        Storage();
        Ledger();
        Failures();
        MarkRead();
        ReadsTaken();
        Glimpses();
        CatchUp();
        Held();
        UnsentEverywhere();
        return Task.CompletedTask;
    }

    private static void Arrivals()
    {
        var seeded = InstagramArrivals.Seed([Chat("a", Said("a1", 1000)), Chat("b", Said("b1", 1000, outgoing: true))]);
        Check(seeded.Count == 2 && seeded["a"] == new InstagramNewest("a1", 1000));
        // What a connection could already see is never news.
        Check(InstagramArrivals.Find(seeded, [Chat("a", Said("a1", 1000)), Chat("b", Said("b1", 1000, outgoing: true))]).Arrived.Length == 0);

        // Someone else's new message in an unread conversation is one arrival, carrying its own conversation.
        var (arrived, newest) = InstagramArrivals.Find(seeded, [Chat("a", Said("a2", 2000) with { ChatId = "elsewhere" })]);
        Check(arrived.Length == 1 && arrived[0] is { Id: "a2", ChatId: "a" } && newest["a"] == new InstagramNewest("a2", 2000));
        // Announced once: the next poll sees the same newest message and says nothing.
        Check(InstagramArrivals.Find(newest, [Chat("a", Said("a2", 2000))]).Arrived.Length == 0);

        // This account's own message, a message already read on the phone, and a message request are not arrivals —
        // but each is considered, so it is not announced later either.
        var (quiet, after) = InstagramArrivals.Find(seeded, [
            Chat("a", Said("a3", 3000, outgoing: true)),
            Chat("b", Said("b2", 3000)) with { Unread = false },
            Chat("r", Said("r1", 3000)) with { Folder = "pending" }]);
        Check(quiet.Length == 0 && after["a"].Id == "a3" && after["b"].Id == "b2" && after["r"].Id == "r1");
        // A conversation never seen before, unread with someone else's message, is one arrival.
        Check(InstagramArrivals.Find(seeded, [Chat("new", Said("n1", 500))]).Arrived.Single().Id == "n1");

        // The newest message taken back leaves an older one newest again, which is not an arrival, and the newer one
        // stays the mark, so the older one is not announced when it comes back either.
        var (unsent, kept) = InstagramArrivals.Find(newest, [Chat("a", Said("a1", 1000))]);
        Check(unsent.Length == 0 && kept["a"] == new InstagramNewest("a2", 2000));
        // A list with no newest message for a conversation leaves what was considered there as it was.
        var (none, carried) = InstagramArrivals.Find(newest, [Chat("a", null)]);
        Check(none.Length == 0 && carried["a"].Id == "a2");

        // Only text is whole in the list's copy; a photograph there has no picture and must not reach a conversation.
        Check(InstagramArrivals.Complete(Said("t", 1)) && !InstagramArrivals.Complete(Said("p", 1) with { Kind = "photo", Text = null }));
        Check(!InstagramArrivals.Complete(Said("u", 1) with { Kind = null }));
        Console.WriteLine("PASS Instagram arrivals: someone else's new unread message once, never a seen, own, read, request or taken-back one");
    }

    private static void Storage()
    {
        // The helper's list answer carries the newest message, and the app reads it.
        var wire = JsonSerializer.Deserialize<InstagramChat[]>(
            """[{"id":"a","title":"Ann","participants":[],"at":2000,"unread":true,"folder":"inbox","last":{"id":"a2","chatId":"a","sender":"456","text":"Synthetic body","at":2000,"outgoing":false,"kind":"text"}}]""",
            Web)!;
        Check(wire[0].Last is { Id: "a2", Text: "Synthetic body", Kind: "text", Outgoing: false });
        // What is kept on disk has nobody's newest message, so the protected cache gains no message bodies.
        var stored = JsonSerializer.Serialize(InstagramArrivals.ForStorage(wire), Web);
        Check(!stored.Contains("Synthetic body") && JsonSerializer.Deserialize<InstagramChat[]>(stored, Web)![0] is { Id: "a", Last: null, Unread: true });
        Console.WriteLine("PASS Instagram's newest message is read from the list and never stored");
    }

    private static void Ledger()
    {
        // The shape the helper's snapshot answer carries under "requests".
        var first = JsonSerializer.Deserialize<InstagramRequestCounts>(
            """{"index":1,"mailbox":10,"mailboxPages":100,"threads":3,"messagePages":2,"mutations":4,"directory":1,"media":7,"failures":0}""", Web)!;
        Check(first.Since(null) == first);
        var later = first with { Mailbox = 55, MailboxPages = 595, Threads = 5, Failures = 2 };
        Check(later.Since(first) == new InstagramRequestCounts(0, 45, 495, 2, 0, 0, 0, 0, 2));
        // A helper that started again counts from zero: an answer smaller than the last is all new, never negative.
        var restarted = new InstagramRequestCounts(1, 3, 30, 0, 0, 0, 0, 0, 0);
        Check(restarted.Since(later) == restarted);
        Check(later.Since(first).Describe(new InstagramPollTally(45, 0, 0, 0)) ==
            "instagram requests polls=45 sweeps=0 away=0 pagesPerPoll=11.0 index=0 mailbox=45 pages=495 threads=2 messages=0 mutations=0 directory=0 media=0 failures=2 cancelled=0 arrivals=0 threadsReused=0");
        Console.WriteLine("PASS Instagram's request ledger logs counts since the last line and survives a helper restart");
    }

    private static void Failures()
    {
        foreach (var code in new[] { "session_expired", "checkpoint_required", "challenge_required", "consent_required", "account_suspended" })
            Check(InstagramPollFailure.StopsPolling(InstagramPollFailure.Code(new InvalidOperationException(code))));
        foreach (var code in new[] { "connection_failed", "request_timeout", "login_required", "resnapshot_required" })
            Check(!InstagramPollFailure.StopsPolling(InstagramPollFailure.Code(new InvalidOperationException(code))));
        // A failure without one of the helper's fixed codes is one fixed word, never its own text.
        Check(InstagramPollFailure.Code(new InvalidOperationException("Helper request failed.")) == "helper_failed");
        Check(InstagramPollFailure.Code(new IOException("checkpoint_required")) == "helper_failed");
        var delays = Enumerable.Range(0, 8).Select(n => (int)InstagramPollFailure.Delay(n).TotalSeconds).ToArray();
        Check(delays.SequenceEqual([20, 40, 80, 160, 300, 300, 300, 300]));
        Console.WriteLine("PASS Instagram's poll stops on a refused session and backs off to five minutes on anything else");
    }

    private static void MarkRead()
    {
        var inbox = Chat("a", Said("a1", 1000)) with { At = 9000 };
        Check(InstagramMarkRead.Allowed(inbox) && InstagramMarkRead.Allowed(null));
        Check(!InstagramMarkRead.Allowed(inbox with { Folder = "spam" }) && !InstagramMarkRead.Allowed(inbox with { Folder = "pending" }));
        // The read message's own id and time, as upstream sends them; the conversation's latest activity only when the
        // message is not remembered.
        var identity = new InstagramIdentity(Account);
        var chat = identity.Chat("a");
        var connection = new object();
        var knowledge = new InstagramSessionKnowledge();
        knowledge.Answered(connection, chat, knowledge.BeginRead(), [identity.Map(Said("a1", 1000) with { ChatId = "a" })], hasMore: true, hold: false);
        Check(InstagramMarkRead.Point(knowledge, connection, identity, identity.Message("a1"), inbox) == new InstagramReadPoint("a1", 1000, "message", 0));
        Check(InstagramMarkRead.Point(knowledge, connection, identity, identity.Message("gone"), inbox) == new InstagramReadPoint("gone", 9000, "list", 0));
        Check(InstagramMarkRead.Point(knowledge, connection, identity, identity.Message("gone"), null).At == 0);
        // A merged read marks a member with nothing on its page by the list row's preview: it is read at the message the
        // list names newest, and refused (a zero time) when the list names none.
        var preview = identity.Map(inbox with { Preview = "Synthetic" }).Preview!.Id;
        Check(identity.IsPreview(preview) && !identity.IsPreview(identity.Message("a1")) && !identity.IsPreview(chat));
        Check(InstagramMarkRead.Point(knowledge, connection, identity, preview, inbox) == new InstagramReadPoint("a1", 1000, "message", 0));
        Check(InstagramMarkRead.Point(knowledge, connection, identity, preview, inbox with { Last = Said("b9", 8000) }) == new InstagramReadPoint("b9", 9000, "list", 0));
        Check(InstagramMarkRead.Point(knowledge, connection, identity, preview, inbox with { Last = null }).At == 0);
        Check(InstagramMarkRead.Point(knowledge, connection, identity, preview, null).At == 0);
        Console.WriteLine("PASS Instagram marks only the inbox read, with the message's own time");
        ReadThroughNotices();
    }

    // A reaction to an older message moved the thread 456 s past the newest message shown (0.1.513). Instagram counts
    // the thread unread while this account's watermark is short of its newest item, and that item was the reaction's
    // notice, which the app hides: each read at the shown message left it unread and was sent again on every refresh.
    private static void ReadThroughNotices()
    {
        var identity = new InstagramIdentity(Account);
        var chat = identity.Chat("r");
        ChatMessage At(string id, long ms) => identity.Map(Said(id, ms) with { ChatId = "r" });
        ChatMessage Notice(string id, long ms) => identity.Map(Said(id, ms) with { ChatId = "r", Kind = "admin", Text = "Synthetic reacted", ReactionLog = true });
        var notice = Said("n1", 457_154) with { Kind = "admin", ReactionLog = true };
        var listed = Chat("r", notice) with { At = 457_154 };
        var connection = new object();
        InstagramReadPoint Read(ChatMessage[] page, InstagramChat row, bool hasMore = false, object? on = null)
        {
            var knowledge = new InstagramSessionKnowledge();
            // The message read is remembered whatever page is held: the rule under test is the page's alone.
            knowledge.Answered(connection, chat, knowledge.BeginRead(), [At("m1", 1000)], hasMore: true, hold: false);
            knowledge.Answered(connection, chat, knowledge.BeginRead(), page, hasMore, hold: true);
            return InstagramMarkRead.Point(knowledge, on ?? connection, identity, identity.Message("m1"), row);
        }
        Check(Notice("x", 1).IsHidden);
        // The read goes through the notices after the message: one read clears the thread.
        Check(Read([At("m0", 500), At("m1", 1000), Notice("n0", 2000), Notice("n1", 457_154)], listed) == new InstagramReadPoint("n1", 457_154, "message", 456_154));
        // Never past a message the person can see: one after the read message keeps the read where it was asked for.
        Check(Read([At("m1", 1000), At("m2", 2000), Notice("n1", 457_154)], listed) == new InstagramReadPoint("m1", 1000, "message", 0));
        // Even one at the same millisecond as the message read.
        Check(Read([At("m0", 500), At("m1", 1000), At("m2", 1000), Notice("n1", 457_154)], listed).MessageId == "m1");
        // A page reaching the list's time without holding the item the list names newest: that item may be shown.
        Check(Read([At("m1", 1000), Notice("n1", 457_154)], Chat("r", Said("b2", 457_154)) with { At = 457_154 }).MessageId == "m1");
        // Never past what the page doesn't hold: the list newer than the page, a page that doesn't reach back to the
        // message, or one another connection read.
        Check(Read([At("m1", 1000), Notice("n0", 2000)], listed).MessageId == "m1");
        Check(Read([Notice("n1", 457_154)], listed, hasMore: true) == new InstagramReadPoint("m1", 1000, "message", 0));
        Check(Read([At("m1", 1000), Notice("n1", 457_154)], listed, on: new object()).MessageId == "m1");
        // The list names the page's newest by Instagram's own id, while the page holds it under the app's: a notice a
        // moment before the thread's activity is still the newest item.
        Check(Read([At("m1", 1000), Notice("n1", 457_000)], listed).MessageId == "n1");
        Console.WriteLine("PASS An Instagram read goes on through the hidden notices after its message, never past a shown message or the page");
    }

    // A read is judged kept or reverted only from a list read begun after Instagram took it: one under way when the
    // read landed can still say unread, and a resend is one more change on the account.
    private static void ReadsTaken()
    {
        var taken = new InstagramReadsTaken();
        var row = Chat("a", Said("a1", 1000)) with { At = 1000, Unread = true };
        var before = taken.BeginList();
        taken.Took("a", "m", 1000);
        Check(taken.Kept("a", "m") is null && taken.Kept("b", "m") is null);
        taken.Listed(before, [row]);
        Check(taken.Kept("a", "m") is null);
        // Begun after: still unread at the item read is reverted; read is kept.
        var after = taken.BeginList();
        taken.Listed(after, [row]);
        Check(taken.Kept("a", "m") == false);
        // Another read taken meanwhile (another device's, at another message): this one is not judged by it.
        Check(taken.Kept("a", "other") is null);
        var later = taken.BeginList();
        taken.Listed(later, [row with { Unread = false }]);
        Check(taken.Kept("a", "m") == true);
        // A list read begun earlier that answers last does not replace a later one.
        taken.Listed(after, [row]);
        Check(taken.Kept("a", "m") == true);
        // Unread with the list naming an item newer than the read reached: rightly unread, so kept.
        taken.Took("a", "m", 1000);
        taken.Listed(taken.BeginList(), [Chat("a", Said("a2", 2000)) with { Unread = true }]);
        Check(taken.Kept("a", "m") == true);
        taken.Clear();
        Check(taken.Kept("a", "m") is null);
        Console.WriteLine("PASS An Instagram read is judged only from a list read begun after it, and unread for a newer item is kept");
    }

    private static void Glimpses()
    {
        var identity = new InstagramIdentity(Account);
        var photo = identity.Map(Said("p1", 2000) with { ChatId = "a", Kind = "photo", Text = null });
        var chat = identity.Chat("a");
        var glimpses = new InstagramSessionKnowledge();
        // Never glimpsed: the conversation is read.
        Check(glimpses.Answer(chat, photo.Id) == (null, null));
        // A conversation nothing has asked for answers from the list, which reads nothing of Instagram.
        glimpses.Arrived([], [photo]);
        Check(glimpses.Answer(chat, photo.Id) is ({ Id: var id, Type: "photo", Attachments.Count: 0 }, "list") && id == photo.Id);
        Check(glimpses.Find(photo.Id) is null);
        // Once its messages were asked for it may be on screen, where the copy would be a photograph with no picture.
        glimpses.Opened(chat);
        Check(glimpses.Answer(chat, photo.Id) == (null, "conversation"));
        // Once read, the conversation's own copy answers first.
        var whole = photo with { Text = "Whole" };
        glimpses.Answered(new object(), chat, glimpses.BeginRead(), [whole], hasMore: false, hold: false);
        Check(glimpses.Answer(chat, photo.Id) is ({ } read, null) && ReferenceEquals(read, whole));
        // Another conversation's arrival is unaffected by this one opening.
        var other = identity.Map(Said("b1", 2000) with { ChatId = "b", Kind = "share", Text = null });
        glimpses.Arrived([], [other]);
        Check(glimpses.Answer(identity.Chat("b"), other.Id).From == "list");
        // Bounded: the oldest copies go first.
        for (var index = 0; index < 250; index++) glimpses.Arrived([], [identity.Map(Said($"x{index}", 3000) with { ChatId = "c", Kind = "photo" })]);
        Check(glimpses.Answer(identity.Chat("b"), other.Id) == (null, null) && glimpses.Answer(identity.Chat("c"), identity.Message("x249")).From == "list");
        // A replaced helper keeps them; a sign-out forgets them, and which conversations were asked for.
        glimpses.HelperReplaced();
        Check(glimpses.Answer(identity.Chat("c"), identity.Message("x249")).From == "list");
        glimpses.SignedOut();
        Check(glimpses.Answer(identity.Chat("c"), identity.Message("x249")) == (null, null));
        // What was read stays; the conversation asked for before is not counted as asked any more.
        Check(glimpses.Answer(chat, photo.Id) is ({ } kept, null) && ReferenceEquals(kept, whole));
        var second = identity.Map(Said("p2", 5000) with { ChatId = "a", Kind = "photo", Text = null });
        glimpses.Arrived([], [second]);
        Check(glimpses.Answer(chat, second.Id).From == "list");
        Console.WriteLine("PASS Instagram answers a picture arrival from the list only while its conversation was never read");
    }

    // An unsend reaches every copy this session keeps of the message, not only what reads remember, or a held page
    // still current answers an opening with it, and a peek falls back to its glimpse.
    private static void UnsentEverywhere()
    {
        var identity = new InstagramIdentity(Account);
        var chat = identity.Chat("a");
        ChatMessage At(string id, long ms) => identity.Map(Said(id, ms) with { ChatId = "a" });
        var connection = new object();
        var knowledge = new InstagramSessionKnowledge();
        knowledge.Answered(connection, chat, knowledge.BeginRead(), [At("m1", 1000), At("m2", 2000), At("m3", 3000)], hasMore: false, hold: true);
        var photo = identity.Map(Said("p1", 4000) with { ChatId = "b", Kind = "photo", Text = null });
        knowledge.Arrived([], [photo]);
        knowledge.Unsent(identity.Message("m2"));
        knowledge.Unsent(identity.Message("m3"));
        knowledge.Unsent(photo.Id);
        // The list not yet read again still names the page's newest: the page stands, without what was taken back.
        Check(knowledge.HeldHistory(connection, identity, Row(identity, chat, 3000, "m3"), DateTimeOffset.MinValue, 50) is { Complete: true } held
            && held.Messages.Select(message => message.Id).SequenceEqual([identity.Message("m1")]));
        Check(knowledge.Current(connection, identity, Row(identity, chat, 3000)));
        Check(knowledge.Peek(identity.Message("m2")) is null && knowledge.Peek(photo.Id) is null && knowledge.Answer(identity.Chat("b"), photo.Id) == (null, null));
        Check(knowledge.Peek(identity.Message("m1")) is not null);
        // Taking back the oldest message a page holds leaves the page reaching as far back as its read did.
        var older = identity.Chat("c");
        ChatMessage In(string conversation, string id, long ms) => identity.Map(Said(id, ms) with { ChatId = conversation });
        knowledge.Answered(connection, older, knowledge.BeginRead(), [In("c", "c1", 1000), In("c", "c2", 2000), In("c", "c3", 3000)], hasMore: true, hold: true);
        knowledge.Unsent(identity.Message("c1"));
        Check(knowledge.HeldHistory(connection, identity, Row(identity, older, 3000), DateTimeOffset.FromUnixTimeMilliseconds(1500), 50) is { Complete: true, Messages.Count: 2 });
        // A read shared by two, the second answered after an unsend of the page's newest: the page held still reaches
        // to it, as the read did.
        var shared = identity.Chat("d");
        ChatMessage[] page = [In("d", "d1", 1000), In("d", "d2", 2000)];
        var stamp = knowledge.BeginRead();
        knowledge.Answered(connection, shared, stamp, page, hasMore: false, hold: true);
        knowledge.Unsent(identity.Message("d2"));
        Check(knowledge.Answered(connection, shared, stamp, page, hasMore: false, hold: true).Length == 1);
        Check(knowledge.HeldHistory(connection, identity, Row(identity, shared, 2000, "d2"), DateTimeOffset.MinValue, 50) is { Complete: true } whole
            && whole.Messages.Select(message => message.Id).SequenceEqual([identity.Message("d1")]));
        Console.WriteLine("PASS An Instagram unsend reaches the held page and the glimpse, so neither answers with the message");
    }

    private static void CatchUp()
    {
        InstagramChat Listed(string id, long at, bool unread = false, string folder = "inbox") =>
            Chat(id, Said(id + "-new", at)) with { Unread = unread, Folder = folder };
        // As saved at the end of the last run: no newest message, only the time of the last activity.
        InstagramChat[] previous = [.. new[] { "quiet", "moved", "unread", "spam", "reacted" }.Select(id => Chat(id, null) with { At = 1000 })];
        var fresh = new[]
        {
            Listed("quiet", 1000), Listed("moved", 3000), Listed("unread", 2000, unread: true), Listed("spam", 5000, folder: "spam"),
            Listed("new", 4000),
            // Its activity moved, but not its newest message: a reaction is nothing to read the conversation for.
            Chat("reacted", Said("old", 900)) with { At = 2500 },
        };
        var candidates = InstagramCatchUp.Candidates(previous, fresh, 5);
        // The unread first, then the newest; a conversation that is new since then reads everything as new.
        Check(candidates.SequenceEqual(new[] { ("unread", 1000L), ("new", 0L), ("moved", 1000L) }));
        Check(InstagramCatchUp.Candidates(previous, fresh, 1).Single() == ("unread", 1000L));
        // A first sign-in has no list to compare against, so it reads nothing extra.
        Check(InstagramCatchUp.Candidates([], fresh, 5).Length == 0);
        Console.WriteLine("PASS A new Instagram connection reads only inbox conversations whose newest message came after the list last held, unread first, at most five");
    }

    private static void Held()
    {
        var identity = new InstagramIdentity(Account);
        var chat = identity.Chat("a");
        ChatMessage At(string id, long ms) => identity.Map(Said(id, ms) with { ChatId = "a" });
        var connection = new object();
        var pages = new InstagramSessionKnowledge();
        void Record(object on, string conversation, ChatMessage[] newest, bool hasMore, long started) =>
            pages.Answered(on, conversation, started, newest, hasMore, hold: true);
        Check(pages.HeldHistory(connection, identity, Row(identity, chat, 3000), DateTimeOffset.FromUnixTimeMilliseconds(1000), 100) is null);
        var first = pages.BeginRead();
        var second = pages.BeginRead();
        Record(connection, chat, [At("m3", 3000), At("m1", 1000), At("m2", 2000)], hasMore: true, started: second);
        // A read that began before this one and finished after it is older, and is not kept over it. It shows when an
        // edit leaves the newest message's id as it was: the opening drew the old words until the next read.
        Record(connection, chat, [At("m1", 1000)], hasMore: false, started: first);
        var after = DateTimeOffset.FromUnixTimeMilliseconds(1500);
        // What came after the saved copy's newest, oldest first; complete because the page reaches back past it.
        Check(pages.HeldHistory(connection, identity, Row(identity, chat, 3000), after, 100) is { Complete: true } held &&
            held.Messages.Select(m => m.Id).SequenceEqual([identity.Message("m2"), identity.Message("m3")]));
        // A saved copy older than the page's oldest message would leave a gap above what the page holds.
        Check(pages.HeldHistory(connection, identity, Row(identity, chat, 3000), DateTimeOffset.FromUnixTimeMilliseconds(500), 100) is { Complete: false });
        // More than the opening asked for is not all of them.
        Check(pages.HeldHistory(connection, identity, Row(identity, chat, 3000), after, 1) is { Complete: false, Messages.Count: 1 });
        // Something newer listed since the read: the page no longer holds everything...
        Check(pages.HeldHistory(connection, identity, Row(identity, chat, 4000), after, 100) is null);
        // ...unless the list's newest message is the page's own, its later time a reaction or a read. The list names it
        // by Instagram's id and the page by the app's: the catch-up skips the conversation and an opening draws the page.
        Check(pages.HeldHistory(connection, identity, Row(identity, chat, 4000, "m3"), after, 100) is { Complete: true });
        Check(pages.Current(connection, identity, Row(identity, chat, 4000, "m3")) && !pages.Current(connection, identity, Row(identity, chat, 4000, "m2")));
        Check(pages.Current(connection, identity, Row(identity, chat, 3000)) && !pages.Current(connection, identity, Row(identity, chat, 3001)));
        // A page another helper read answers nothing.
        Check(pages.HeldHistory(new object(), identity, Row(identity, chat, 3000), after, 100) is null);
        // A page answered without being held (an older page, or a reuse of the newest) leaves the one held as it was.
        pages.Answered(connection, chat, pages.BeginRead(), [At("m0", 500)], hasMore: true, hold: false);
        Check(pages.HeldHistory(connection, identity, Row(identity, chat, 3000), after, 100) is { Messages.Count: 2 });
        // A conversation with no more history is whole from its first message.
        Record(connection, chat, [At("m1", 1000)], hasMore: false, started: pages.BeginRead());
        Check(pages.HeldHistory(connection, identity, Row(identity, chat, 1000), DateTimeOffset.MinValue, 50) is { Complete: true, Messages.Count: 1 });
        // Bounded: the page read longest ago goes first.
        for (var index = 0; index < 70; index++) Record(connection, identity.Chat($"c{index}"), [At($"x{index}", 1000)], hasMore: false, started: pages.BeginRead());
        Check(pages.HeldHistory(connection, identity, Row(identity, chat, 1000), DateTimeOffset.MinValue, 50) is null &&
            pages.HeldHistory(connection, identity, Row(identity, identity.Chat("c69"), 1000), DateTimeOffset.MinValue, 50) is not null);
        // Across a reconnect: a read the old helper answered after the helper was replaced holds nothing, and a later
        // one answered before it is not replaced by it, so the next opening on the new helper is answered from its own
        // page.
        var retired = pages.BeginRead();
        pages.HelperReplaced();
        Check(pages.HeldHistory(connection, identity, Row(identity, identity.Chat("c69"), 1000), DateTimeOffset.MinValue, 50) is null);
        Check(pages.Retired(retired) && !pages.Retired(pages.BeginRead()));
        var fresh = new object();
        Record(connection, chat, [At("m1", 1000)], hasMore: false, started: retired);
        Check(pages.HeldHistory(connection, identity, Row(identity, chat, 1000), DateTimeOffset.MinValue, 50) is null);
        var oldLate = pages.BeginRead();
        Record(fresh, chat, [At("m3", 3000)], hasMore: false, started: pages.BeginRead());
        Record(connection, chat, [At("m1", 1000)], hasMore: false, started: oldLate);
        Check(pages.HeldHistory(fresh, identity, Row(identity, chat, 3000), DateTimeOffset.MinValue, 50) is { Complete: true, Messages.Count: 1 });
        // A sign-out forgets every page too.
        pages.SignedOut();
        Check(pages.HeldHistory(fresh, identity, Row(identity, chat, 3000), DateTimeOffset.MinValue, 50) is null);
        Console.WriteLine("PASS An Instagram page held for an opening answers only while nothing newer is listed, and is complete only when it reaches back to the saved copy");

        var budget = new InstagramReadBudget(2);
        var now = DateTimeOffset.UnixEpoch;
        Check(budget.TryTake(now) && budget.TryTake(now.AddMinutes(1)) && !budget.TryTake(now.AddMinutes(59)) && budget.TryTake(now.AddMinutes(60)));
        Console.WriteLine("PASS Instagram reads the app makes on its own share one hourly ceiling");

        // The server's whole history reads only while half the hour is left for arrivals, checked and taken in one
        // step: history claims and an arrival released together at 14 used leave history one read at most, and arrivals
        // keep the rest of the hour.
        for (var round = 0; round < 50; round++)
        {
            var shared = new InstagramReadBudget(30);
            for (var used = 0; used < 14; used++) Check(shared.TryTake(now));
            using var start = new Barrier(9);
            var history = 0;
            var arrived = false;
            var claims = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                start.SignalAndWait();
                if (shared.TryTake(now, leaveFree: 15)) Interlocked.Increment(ref history);
            })).Append(Task.Run(() =>
            {
                start.SignalAndWait();
                arrived = shared.TryTake(now);
            })).ToArray();
            Task.WaitAll(claims);
            Check(arrived && history <= 1 && shared.Counting(now).Count == 15 + history);
            Check(!shared.TryTake(now, leaveFree: 15));
            while (shared.TryTake(now)) { }
            Check(shared.Counting(now).Count == 30);
        }
        var reserved = new InstagramReadBudget(30);
        var historyTaken = 0;
        while (reserved.TryTake(now, leaveFree: 15)) historyTaken++;
        Check(historyTaken == 15 && reserved.TryTake(now) && reserved.TryTake(now.AddMinutes(59), leaveFree: 15) is false &&
            reserved.TryTake(now.AddMinutes(60), leaveFree: 15));
        Console.WriteLine("PASS Instagram history reads stop at half the hour in one step, so an arrival taken meanwhile never lets one past it");

        // The list's line says which side its newest message is on and who wrote it, from that message, so the phone
        // draws the account's own last message on its own side from the start rather than moving it across once the
        // messages come.
        var lines = new InstagramIdentity(Account);
        var own = lines.Map(Chat("a", Said("m1", 1000, outgoing: true)) with { Preview = "Synthetic" }).Preview;
        var theirs = lines.Map(Chat("a", Said("m2", 1000)) with { Preview = "Synthetic" }).Preview;
        var unknown = lines.Map(Chat("a", null) with { Preview = "Synthetic" }).Preview;
        Check(own is { IsOutgoing: true } && own.SenderId == lines.Person("1234") && theirs is { IsOutgoing: false } && theirs.SenderId == lines.Person("456") &&
            unknown is { IsOutgoing: false, SenderId: "" } && own.Id.EndsWith(":preview", StringComparison.Ordinal));
        Console.WriteLine("PASS An Instagram list line carries the side and the writer of its newest message");
    }

    private static InstagramChat Chat(string id, InstagramMessage? last) =>
        new(id, "Synthetic", [], null, last?.At ?? 0, true, false, false, false, "inbox", Last: last);
    // The list's row for a conversation by the app's id, as Instagram names it: its last activity and, when given, its
    // newest message by Instagram's own id.
    private static InstagramChat Row(InstagramIdentity identity, string chat, long at, string? newest = null) =>
        Chat(identity.NativeChat(chat), newest is null ? null : Said(newest, at)) with { At = at };
    private static InstagramMessage Said(string id, long at, bool outgoing = false) =>
        new(id, "chat", outgoing ? "1234" : "456", null, "Synthetic", at, outgoing, Kind: "text");
    private static void Check(bool value) { if (!value) throw new Exception("Instagram poll assertion failed"); }
}
