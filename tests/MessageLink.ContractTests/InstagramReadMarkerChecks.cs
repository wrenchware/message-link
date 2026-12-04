using MessageLink.App.Services.Instagram;
using MessageLink.Core.Messaging;

// When the app tells Instagram an account has read a conversation, at which item, and whether Instagram kept it
// (InstagramReadMarker): driven with list rows as the helper's list answer gives them and pages as its conversation
// reads return them. No helper runs, since the marker reads nothing of Instagram; a plan to send is what the backend
// would send. #11 to #14 and #25 each have a case here.
internal static class InstagramReadMarkerChecks
{
    private const string Key = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    public static Task RunAsync()
    {
        OnlyTheInbox();
        AtTheMessagesOwnTime();
        ThroughHiddenNotices();
        NewestNamedByInstagramsId();
        PreviewStandsForItsOwnMessage();
        PreviewLiftedOnlyThroughHidden();
        OnlyItsOwnConversation();
        JudgedOnlyBySweepsBegunAfter();
        HeldBackAfterAFailure();
        return Task.CompletedTask;
    }

    // Spam is Instagram's hidden message requests, whose senders its own apps never tell they were seen.
    private static void OnlyTheInbox()
    {
        var account = new Account { Listed = [Row("a", Said("a1", 1000)) with { At = 9000 }] };
        account.Read("a", [Said("a1", 1000)]);
        Check(account.Marks.Offered(account.Identity, account.Listed, account.Chat("a")));
        // A conversation not in the list is left to the helper, which knows its folder; another account's is not this one's.
        Check(account.Marks.Offered(account.Identity, account.Listed, account.Chat("elsewhere")));
        Check(!account.Marks.Offered(account.Identity, account.Listed, new InstagramIdentity("f" + Key[1..]).Chat("a")));
        foreach (var folder in new[] { "spam", "pending" })
        {
            account.Listed = [Row("a", Said("a1", 1000)) with { At = 9000, Folder = folder }];
            Check(!account.Marks.Offered(account.Identity, account.Listed, account.Chat("a")));
            // A conversation can become a request after it was offered: the read is refused, and said so.
            Check(account.Plan("a", account.Message("a1")) is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.Request } refused
                && refused.Folder == folder && refused.Sentence == "Instagram doesn't mark message requests as read."
                && refused.Line == InstagramLog.MarkReadSkipped("a", folder));
        }
        Console.WriteLine("PASS An Instagram read is offered and sent only in the inbox, never for a request or spam");
    }

    private static void AtTheMessagesOwnTime()
    {
        var account = new Account { Listed = [Row("a", Said("a1", 1000)) with { At = 9000 }] };
        account.Read("a", [Said("a1", 1000)], hasMore: true, hold: false);
        // The read message's own id and time, as upstream sends them, with the ids the app asked by.
        Check(account.Plan("a", account.Message("a1")) == new InstagramReadPlan.Send(account.Message("a1"), "a", "a1", 1000, "message", 0));
        // The conversation's latest activity only when the message is not remembered, and nothing to read at when the
        // conversation isn't listed either.
        Check(Sent(account.Plan("a", account.Message("gone"))) == ("gone", 9000, "list", 0));
        Check(account.Plan("elsewhere", account.Message("gone")) is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.NothingToReadAt, Line: null } nothing
            && nothing.Sentence == "Instagram can't mark this as read yet.");
        Console.WriteLine("PASS An Instagram read is sent at the message's own time, or the list's activity when the message isn't remembered");
    }

    // #11: a reaction to an older message moved the thread 456 s past the newest message shown (0.1.513). Instagram
    // counts the thread unread while this account's watermark is short of its newest item, and that item was the
    // reaction's notice, which the app hides: each read at the shown message left it unread and was sent again on every
    // refresh.
    private static void ThroughHiddenNotices()
    {
        var listed = Row("r", Notice("n1", 457_154)) with { At = 457_154 };
        (string, long, string, long) Read(InstagramMessage[] page, InstagramChat row, bool hasMore = false, bool elsewhere = false)
        {
            var account = new Account { Listed = [row] };
            // The message read is remembered whatever page is held: the rule under test is the page's alone.
            account.Read("r", [Said("m1", 1000)], hasMore: true, hold: false);
            account.Read("r", page, hasMore, on: elsewhere ? new object() : null);
            return Sent(account.Plan("r", account.Message("m1")));
        }
        Check(new Account().Identity.Map(Notice("x", 1)).IsHidden);
        // The read goes through the notices after the message: one read clears the thread.
        Check(Read([Said("m0", 500), Said("m1", 1000), Notice("n0", 2000), Notice("n1", 457_154)], listed) == ("n1", 457_154, "message", 456_154));
        // Never past a message the person can see: one after the read message keeps the read where it was asked for.
        Check(Read([Said("m1", 1000), Said("m2", 2000), Notice("n1", 457_154)], listed) == ("m1", 1000, "message", 0));
        // Even one at the same millisecond as the message read.
        Check(Read([Said("m0", 500), Said("m1", 1000), Said("m2", 1000), Notice("n1", 457_154)], listed).Item1 == "m1");
        // A page reaching the list's time without holding the item the list names newest: that item may be shown.
        Check(Read([Said("m1", 1000), Notice("n1", 457_154)], Row("r", Said("b2", 457_154)) with { At = 457_154 }).Item1 == "m1");
        // Never past what the page doesn't hold: the list newer than the page, a page that doesn't reach back to the
        // message, or one another connection read.
        Check(Read([Said("m1", 1000), Notice("n0", 2000)], listed).Item1 == "m1");
        Check(Read([Notice("n1", 457_154)], listed, hasMore: true) == ("m1", 1000, "message", 0));
        Check(Read([Said("m1", 1000), Notice("n1", 457_154)], listed, elsewhere: true).Item1 == "m1");
        // More hidden items after the message than a read passes keep it where it was asked for.
        Check(Read([Said("m1", 1000), .. Enumerable.Range(0, 20).Select(n => Notice($"h{n}", 2000 + n)), Notice("n1", 457_154)], listed).Item1 == "m1");
        Console.WriteLine("PASS An Instagram read goes on through the hidden notices after its message, never past a shown message or the page");
    }

    // #12: the list names its newest item by Instagram's id and the held page by the app's. With the thread's activity
    // later than that item (a reaction moved it), only the id says the page holds it.
    private static void NewestNamedByInstagramsId()
    {
        var account = new Account { Listed = [Row("r", Notice("n1", 457_000)) with { At = 457_154 }] };
        account.Read("r", [Said("m1", 1000), Notice("n1", 457_000)]);
        Check(Sent(account.Plan("r", account.Message("m1"))) == ("n1", 457_000, "message", 456_000));
        Console.WriteLine("PASS An Instagram read finds the list's newest item on the held page by the app's id for it");
    }

    // #13: a merged read marks a member with nothing on its page by the list row's preview, whose made-up id is no
    // message of Instagram's. #25: it names the message the row was drawn with, so a message reaching the list between
    // the person's read and the read reaching the backend is not read with it.
    private static void PreviewStandsForItsOwnMessage()
    {
        var row = Row("a", Said("a1", 1000)) with { At = 9000, Preview = "Synthetic" };
        var account = new Account { Listed = [row] };
        var identity = account.Identity;
        account.Read("a", [Said("a1", 1000)], hasMore: true, hold: false);
        var preview = identity.Map(row).Preview!.Id;
        Check(identity.Previewed(preview) == (account.Chat("a"), account.Message("a1"))
            && identity.Previewed(account.Message("a1")) is null && identity.Previewed(account.Chat("a")) is null
            && new InstagramIdentity("f" + Key[1..]).Previewed(preview) is null);
        // Read at the message it names, remembered under the preview it was asked by.
        Check(account.Plan("a", preview) == new InstagramReadPlan.Send(preview, "a", "a1", 1000, "message", 0));
        // A newer message reached the list before the read did: still read at the message the row was drawn with.
        account.Listed = [row with { Last = Said("b9", 8000) }];
        Check(account.Plan("a", preview) == new InstagramReadPlan.Send(preview, "a", "a1", 1000, "message", 0));
        // The row drawn now names the newer message, under an id of its own. Not remembered, it is read with the list's
        // activity while the list still names it newest; once the list is past it, that activity is a newer message's.
        var newer = identity.Map(account.Listed[0]).Preview!.Id;
        Check(newer != preview && identity.Previewed(newer) == (account.Chat("a"), account.Message("b9")));
        Check(Sent(account.Plan("a", newer)) == ("b9", 9000, "list", 0));
        account.Listed = [row with { Last = Said("c1", 9500), At = 9500 }];
        Check(account.Plan("a", newer) is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.NothingToReadAt });
        // A row naming no newest message keeps the bare id, and nothing to read at, refused rather than failing.
        var bare = identity.Map(row with { Last = null }).Preview!.Id;
        Check(bare == account.Chat("a") + ":preview" && identity.Previewed(bare) == (account.Chat("a"), null));
        account.Listed = [row];
        Check(account.Plan("a", bare) is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.NothingToReadAt });
        account.Listed = [];
        Check(account.Plan("a", bare) is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.NothingToReadAt });
        // Still never a request.
        account.Listed = [row with { Folder = "spam" }];
        Check(account.Plan("a", preview) is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.Request });
        Console.WriteLine("PASS An Instagram read through a list row's preview goes to the message the row was drawn with, never a newer one");
    }

    // #11 and #25 together: a preview's cutoff is the newest message the person could see, so a read through it still
    // goes on through the hidden notices after that message (a reaction arriving after the row was drawn included),
    // and never past a visible one.
    private static void PreviewLiftedOnlyThroughHidden()
    {
        var drawn = Row("r", Said("m1", 1000)) with { At = 1000, Preview = "Synthetic" };
        (string, long, string, long) Read(InstagramMessage[] page, InstagramMessage newest)
        {
            var account = new Account { Listed = [Row("r", newest) with { At = newest.At, Preview = "Synthetic" }] };
            account.Read("r", page);
            return Sent(account.Plan("r", account.Identity.Map(drawn).Preview!.Id));
        }
        Check(Read([Said("m0", 500), Said("m1", 1000), Notice("n1", 457_154)], Notice("n1", 457_154)) == ("n1", 457_154, "message", 456_154));
        Check(Read([Said("m1", 1000), Said("m2", 2000), Notice("n1", 457_154)], Notice("n1", 457_154)) == ("m1", 1000, "message", 0));
        Check(Read([Said("m1", 1000), Notice("n0", 1500), Said("m2", 2000)], Said("m2", 2000)) == ("m1", 1000, "message", 0));
        Console.WriteLine("PASS An Instagram read through a preview goes on through hidden notices after its message, never past a visible one");
    }

    // A read names its conversation and the message it is read at. Another conversation's message, by its own id or by
    // that conversation's preview, is nothing to read at in this one: Instagram would be sent one thread with another's
    // item and time.
    private static void OnlyItsOwnConversation()
    {
        var a = Row("a", Said("a1", 1000)) with { At = 1000, Preview = "Synthetic" };
        var account = new Account { Listed = [a, Row("b", Said("b1", 5000)) with { At = 5000 }] };
        account.Read("a", [Said("a1", 1000)], hasMore: true, hold: false);
        Check(account.Plan("b", account.Identity.Map(a).Preview!.Id) is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.NothingToReadAt });
        Check(account.Plan("b", account.Message("a1")) is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.NothingToReadAt });
        // Even one whose message isn't remembered, naming an item that happens to be the other conversation's newest.
        Check(account.Plan("b", account.Identity.Map(a with { Last = Said("b1", 5000) }).Preview!.Id)
            is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.NothingToReadAt });
        // Each conversation's own still reads.
        Check(Sent(account.Plan("a", account.Identity.Map(a).Preview!.Id)) == ("a1", 1000, "message", 0));
        Check(Sent(account.Plan("b", account.Message("b1"))) == ("b1", 5000, "list", 0));
        Console.WriteLine("PASS An Instagram read is never sent at another conversation's message, by its id or its preview");
    }

    // #14: a read is judged kept or reverted only from a sweep begun after Instagram took it: a list read under way
    // when the read landed can still say unread, and a resend is one more change on the account.
    private static void JudgedOnlyBySweepsBegunAfter()
    {
        var row = Row("a", Said("a1", 1000)) with { At = 1000, Unread = true };
        var account = new Account { Listed = [row] };
        account.Read("a", [Said("a1", 1000)], hasMore: true, hold: false);
        var chat = account.Chat("a");
        var asked = account.Message("a1");
        var marks = account.Marks;
        var before = marks.BeginList(InstagramPollRead.Sweep);
        marks.Took(account.Send("a", asked));
        Check(marks.Kept(account.Identity, chat, asked) is null && marks.Kept(account.Identity, account.Chat("b"), asked) is null);
        marks.Listed(before, [row]);
        Check(marks.Kept(account.Identity, chat, asked) is null);
        // A first-page read gives the rest of the list from the helper's copy: never Instagram's word on the read.
        marks.Listed(marks.BeginList(InstagramPollRead.FirstPage), [row]);
        Check(marks.Kept(account.Identity, chat, asked) is null);
        // A sweep begun after: still unread at the item read is reverted.
        var after = marks.BeginList(InstagramPollRead.Sweep);
        marks.Listed(after, [row]);
        Check(marks.Kept(account.Identity, chat, asked) == false);
        // Another read taken meanwhile (another device's, at another message): this one is not judged by it.
        Check(marks.Kept(account.Identity, chat, account.Message("other")) is null);
        marks.Listed(marks.BeginList(InstagramPollRead.Sweep), [row with { Unread = false }]);
        Check(marks.Kept(account.Identity, chat, asked) == true);
        // A sweep begun earlier that answers last does not replace a later one.
        marks.Listed(after, [row]);
        Check(marks.Kept(account.Identity, chat, asked) == true);
        // Unread with the list naming an item newer than the read reached: rightly unread, so kept.
        marks.Took(account.Send("a", asked));
        marks.Listed(marks.BeginList(InstagramPollRead.Sweep), [Row("a", Said("a2", 2000)) with { Unread = true }]);
        Check(marks.Kept(account.Identity, chat, asked) == true);
        // A read through the preview is judged under the preview it was asked by.
        var preview = account.Identity.Map(row with { Preview = "Synthetic" }).Preview!.Id;
        marks.Took(account.Send("a", preview));
        marks.Listed(marks.BeginList(InstagramPollRead.Sweep), [row]);
        Check(marks.Kept(account.Identity, chat, preview) == false && marks.Kept(account.Identity, chat, asked) is null);
        // A preview drawn with another message is another read, as ReadDrift's once-per-message resend keys it.
        Check(marks.Kept(account.Identity, chat, account.Identity.Map(row with { Preview = "Synthetic", Last = Said("a2", 2000) }).Preview!.Id) is null);
        // Asked by another account's id, nothing: the thread is this account's.
        Check(marks.Kept(new InstagramIdentity("f" + Key[1..]), chat, preview) is null);
        marks.SignedOut();
        Check(marks.Kept(account.Identity, chat, preview) is null);
        Console.WriteLine("PASS An Instagram read is judged only from a sweep begun after it, and unread for a newer item is kept");
    }

    // A read Instagram did not take is tried again only on the next look at the conversation, and never sooner than
    // RetryAfterFailure: a refusing or throttled Instagram is not asked faster.
    private static void HeldBackAfterAFailure()
    {
        var account = new Account { Listed = [Row("a", Said("a1", 1000)), Row("b", Said("b1", 1000))] };
        account.Read("a", [Said("a1", 1000)], hasMore: true, hold: false);
        account.Read("b", [Said("b1", 1000)], hasMore: true, hold: false);
        var failed = account.Send("a", account.Message("a1"));
        account.Marks.Failed(failed, Now);
        Check(InstagramReadMarker.RetryAfterFailure == TimeSpan.FromMinutes(2));
        Check(account.Plan("a", account.Message("a1"), Now.AddMinutes(1)) is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.HeldBack } held
            && held.Sentence == "Instagram refused this read a moment ago." && held.Line == InstagramLog.MarkReadFailed("a", "held_back"));
        Check(account.Plan("a", account.Message("a1"), Now + InstagramReadMarker.RetryAfterFailure - TimeSpan.FromTicks(1)) is InstagramReadPlan.Refusal);
        Check(account.Plan("a", account.Message("a1"), Now + InstagramReadMarker.RetryAfterFailure) is InstagramReadPlan.Send);
        // Only that conversation waits.
        Check(account.Plan("b", account.Message("b1"), Now.AddMinutes(1)) is InstagramReadPlan.Send);
        // A request is still refused as one while held back.
        account.Listed = [Row("a", Said("a1", 1000)) with { Folder = "spam" }];
        Check(account.Plan("a", account.Message("a1"), Now.AddMinutes(1)) is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.Request });
        // A read Instagram took since lets the next one go.
        account.Listed = [Row("a", Said("a1", 1000))];
        account.Marks.Failed(failed, Now);
        account.Marks.Took(failed);
        Check(account.Plan("a", account.Message("a1"), Now.AddSeconds(1)) is InstagramReadPlan.Send);
        // One thread is one timer whatever the app called it: in an account slot, and after a sign-out and a sign-in
        // under another identity.
        account.Marks.Failed(failed, Now);
        var slotted = new InstagramIdentity(Key, new AccountNamespace(new string('c', 32)));
        Check(account.Marks.Plan(account.Connection, slotted, account.Listed, slotted.Chat("a"), slotted.Message("a1"), Now.AddMinutes(1))
            is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.HeldBack });
        account.Marks.SignedOut();
        var other = new InstagramIdentity("f" + Key[1..]);
        Check(account.Marks.Plan(account.Connection, other, account.Listed, other.Chat("a"), other.Message("a1"), Now.AddMinutes(1))
            is InstagramReadPlan.Refusal { Reason: InstagramReadRefusal.HeldBack });
        Console.WriteLine("PASS A failed Instagram read holds the conversation's next one back for two minutes");
    }

    // One account as the backend holds it: its identity, what its session knows, the connection its pages came from and
    // the list as last read.
    private sealed class Account
    {
        public readonly InstagramIdentity Identity = new(Key);
        public readonly InstagramSessionKnowledge Knowledge = new();
        public readonly object Connection = new();
        public readonly InstagramReadMarker Marks;
        public InstagramChat[] Listed = [];

        public Account() => Marks = new(Knowledge);

        public string Chat(string thread) => Identity.Chat(thread);
        public string Message(string item) => Identity.Message(item);

        // A page a conversation read brought, mapped as the backend maps it; held as the conversation's newest page
        // unless it is an older one.
        public void Read(string thread, InstagramMessage[] page, bool hasMore = false, bool hold = true, object? on = null) =>
            Knowledge.Answered(on ?? Connection, Chat(thread), Knowledge.BeginRead(), [.. page.Select(item => Identity.Map(item with { ChatId = thread }))], hasMore, hold);

        public InstagramReadPlan Plan(string thread, string messageId, DateTimeOffset? at = null) =>
            Marks.Plan(Connection, Identity, Listed, Chat(thread), messageId, at ?? Now);

        public InstagramReadPlan.Send Send(string thread, string messageId) => (InstagramReadPlan.Send)Plan(thread, messageId);
    }

    private static (string Item, long At, string Source, long LiftedMs) Sent(InstagramReadPlan plan) =>
        plan is InstagramReadPlan.Send send ? (send.Item, send.At, send.Source, send.LiftedMs) : ("refused", 0, "", 0);

    // A list row as the helper's list answer gives it: Instagram's ids, its last activity and its newest item.
    private static InstagramChat Row(string id, InstagramMessage? last) =>
        new(id, "Synthetic", [], null, last?.At ?? 0, true, false, false, false, "inbox", Last: last);
    private static InstagramMessage Said(string id, long at) => new(id, "chat", "456", null, "Synthetic", at, false, Kind: "text");
    private static InstagramMessage Notice(string id, long at) => Said(id, at) with { Kind = "admin", Text = "Synthetic reacted", ReactionLog = true };

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Instagram read marker assertion failed at line {line}");
    }
}
