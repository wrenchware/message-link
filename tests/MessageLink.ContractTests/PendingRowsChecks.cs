using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// The sends not settled, as rows (PendingRows), with no conversation view or window: which service copy is a send's
// own, and what each row shows. The matching rule: albums and files by receipt alone; text with no receipt by the same
// words from 5 s before the send to two minutes after, never a row already held when Send was pressed.
internal static class PendingRowsChecks
{
    private const string Chat = "google-direct:pending-rows";
    private static readonly DateTimeOffset At = new(2026, 11, 26, 15, 0, 0, TimeSpan.Zero);

    public static void Run()
    {
        // An Unknown album beside another device's larger album: neither is taken for the other.
        {
            var album = Send("local:album", "", OutgoingState.Unknown, attachments: [Photo("a1"), Photo("a2")]);
            var other = Copy("other-album", null, At.AddSeconds(3)) with { Attachments = [Photo("b1"), Photo("b2"), Photo("b3")] };
            var rows = Project([other], [album]);
            Check(rows.Any(m => m.Id == "other-album") && Local(rows, "local:album") == LocalSendState.Unknown);
            // Still on its way, with the same words as the other album: no receipt, so no match.
            var going = album with { State = OutgoingState.Pending, Text = "Our trip" };
            rows = Project([other with { Text = "Our trip" }], [going]);
            Check(rows.Any(m => m.Id == "other-album") && Local(rows, "local:album") == LocalSendState.Pending);
        }
        // An Unknown file beside an outgoing file of the same kind.
        {
            var file = Send("local:file", "", OutgoingState.Unknown, attachments: [File("report.pdf")]);
            var other = Copy("other-file", null, At.AddSeconds(2)) with { Attachments = [File("report.pdf")] };
            var rows = Project([other], [file]);
            Check(rows.Any(m => m.Id == "other-file") && Local(rows, "local:file") == LocalSendState.Unknown);
            rows = Project([other with { Text = "The report" }], [file with { State = OutgoingState.Pending, Text = "The report" }]);
            Check(rows.Any(m => m.Id == "other-file") && Local(rows, "local:file") == LocalSendState.Pending);
        }
        // An Unknown text and its copy: one message, no pending row, and the outbox lets the send go, so it is no longer
        // carried as interrupted. A copy before the send's window settles nothing.
        {
            var unknown = Send("local:unknown-text", "Did it go", OutgoingState.Unknown);
            var arrived = new List<OutgoingMessage>();
            var rows = new PendingRows().Project([Copy("unknown-copy", "Did it go", At.AddSeconds(20))], [], [unknown], [], _ => null, arrived: arrived.Add).ToList();
            Check(rows.Select(m => m.Id).SequenceEqual(["unknown-copy"]) && arrived.Single().LocalId == "local:unknown-text");
            arrived.Clear();
            rows = new PendingRows().Project([Copy("old-copy", "Did it go", At.AddSeconds(-30))], [], [unknown], [], _ => null, arrived: arrived.Add).ToList();
            Check(Local(rows, "local:unknown-text") == LocalSendState.Unknown && arrived.Count == 0);
            // A send still going is matched as before but is not the outbox's to let go here: its lookups settle it.
            arrived.Clear();
            new PendingRows().Project([Copy("going-copy", "Did it go", At.AddSeconds(1))], [], [unknown with { State = OutgoingState.Pending }], [], _ => null, arrived: arrived.Add).ToList();
            Check(arrived.Count == 0);
        }
        // An album its journal named the photos of: the copies wait behind it, and once confirmed it is the copy alone.
        {
            var album = Send("local:named", "", OutgoingState.Pending, attachments: [Photo("n1"), Photo("n2")]) with { PendingMessageIds = ["copy-1", "copy-2"] };
            var copies = new[] { Copy("copy-1", null, At.AddSeconds(1)), Copy("copy-2", null, At.AddSeconds(1)) };
            var waiting = Project(copies, [album]);
            Check(waiting.Count == 1 && waiting[0].Id == "local:named");
            var settled = Project(copies, [album with { ConfirmedId = "copy-1" }]);
            Check(settled.Select(m => m.Id).SequenceEqual(["copy-1", "copy-2"]));
        }
        // The same words sent twice, one copy back so far: one send is that copy, the other still shows.
        {
            var first = Send("local:one", "Same words", OutgoingState.Pending);
            var second = Send("local:two", "Same words", OutgoingState.Pending, at: At.AddSeconds(1));
            var rows = Project([Copy("copy", "Same words", At.AddSeconds(1))], [first, second]);
            Check(rows.Count == 2 && rows.Any(m => m.Id == "copy") && rows.Any(m => m.Id == "local:two") && !rows.Any(m => m.Id == "local:one"));
            // Both back: two copies, no pending row.
            var both = Project([Copy("copy", "Same words", At.AddSeconds(1)), Copy("copy-2", "Same words", At.AddSeconds(2))], [first, second]);
            Check(both.Select(m => m.Id).SequenceEqual(["copy", "copy-2"]));
        }
        // A row the conversation held when Send was pressed is never the send's copy, however alike.
        {
            var pending = new PendingRows();
            var held = Copy("held", "Same words", At.AddSeconds(2));
            var send = Send("local:held", "Same words", OutgoingState.Pending);
            pending.NoteSent(send, [held], now: At.AddMilliseconds(5));
            Check(pending.Knows(send));
            var rows = Project([held], [send], pending);
            Check(rows.Count == 2 && Local(rows, "local:held") == LocalSendState.Pending);
            // A copy that came after Send is.
            Check(Project([held, Copy("came", "Same words", At.AddSeconds(3))], [send], pending).Select(m => m.Id).SequenceEqual(["held", "came"]));
        }
        // Retry makes the send anew: the rows held then are noted again, and a copy that came while it was refused is
        // held.
        {
            var pending = new PendingRows();
            var send = Send("local:retried", "Again", OutgoingState.Sending);
            pending.NoteSent(send, [], now: At);
            var meanwhile = Copy("other-device", "Again", At.AddSeconds(30));
            var retry = send with { CreatedAt = At.AddSeconds(40) };
            Check(!pending.Knows(retry));
            pending.NoteSent(retry, [meanwhile], now: retry.CreatedAt);
            Check(pending.Knows(retry) && Local(Project([meanwhile], [retry], pending), "local:retried") == LocalSendState.Sending);
        }
        // A send first seen well after it was made (another conversation showed) notes nothing held: its copy may be
        // there already.
        {
            var pending = new PendingRows();
            var send = Send("local:away", "Made elsewhere", OutgoingState.Pending);
            var copy = Copy("copy-away", "Made elsewhere", At.AddSeconds(1));
            pending.NoteSent(send, [copy], now: At.AddSeconds(10));
            Check(!pending.Knows(send) && Project([copy], [send], pending).Select(m => m.Id).SequenceEqual(["copy-away"]));
        }
        // One copy per send across renders: the copy the first send took stays its own once that send has left the
        // outbox.
        {
            var pending = new PendingRows();
            var first = Send("local:first", "Twice", OutgoingState.Pending);
            var second = Send("local:second", "Twice", OutgoingState.Pending, at: At.AddSeconds(1));
            var copy = Copy("only-copy", "Twice", At.AddSeconds(1));
            Check(Project([copy], [first, second], pending).Select(m => m.Id).SequenceEqual(["only-copy", "local:second"]));
            Check(Project([copy], [second], pending).Select(m => m.Id).SequenceEqual(["only-copy", "local:second"]));
            // So is one confirmed as a send (its time noted when it was).
            var confirmed = new PendingRows();
            confirmed.NoteSentAt(copy, At);
            Check(Project([copy], [second], confirmed).Select(m => m.Id).SequenceEqual(["only-copy", "local:second"]));
        }
        // The window: 30 s before the send is too early, 4 s before is in it, and so is 119 s after; 121 s after is too
        // late.
        {
            var send = Send("local:time", "Timed", OutgoingState.Pending);
            Check(Local(Project([Copy("early", "Timed", At.AddSeconds(-30))], [send]), "local:time") == LocalSendState.Pending);
            Check(Project([Copy("near", "Timed", At.AddSeconds(-4))], [send]).Select(m => m.Id).SequenceEqual(["near"]));
            Check(Project([Copy("late-ok", "Timed", At.AddSeconds(119))], [send]).Select(m => m.Id).SequenceEqual(["late-ok"]));
            Check(Local(Project([Copy("too-late", "Timed", At.AddSeconds(121))], [send]), "local:time") == LocalSendState.Pending);
        }
        // A receipt that comes after the copy: the copy is the send's either way, and never shows twice.
        {
            var send = Send("local:late", "Late receipt", OutgoingState.Sending);
            var copy = Copy("copy-late", "Late receipt", At.AddSeconds(1));
            Check(Project([copy], [send]).Select(m => m.Id).SequenceEqual(["copy-late"]));
            Check(Project([copy], [send with { State = OutgoingState.Pending, PendingId = "copy-late" }]).Select(m => m.Id).SequenceEqual(["copy-late"]));
        }
        // A photo with no receipt beside an outgoing photo: both show, since nothing links them.
        {
            var photo = Send("local:photo", "Look", OutgoingState.Sending, attachments: [Photo("p")]);
            var other = Copy("other-photo", "Look", At.AddSeconds(1)) with { Attachments = [Photo("q")] };
            var rows = Project([other], [photo]);
            Check(rows.Count == 2 && Local(rows, "local:photo") == LocalSendState.Sending);
        }
        // What each row shows, typed: the outbox's states, the refusal's reason and whether Retry can send it again.
        {
            Check(PendingRows.StateOf(Send("s", "x", OutgoingState.Held)).State == LocalSendState.Held);
            Check(PendingRows.StateOf(Send("s", "x", OutgoingState.Pending) with { Unconfirmed = true }).State == LocalSendState.Unconfirmed);
            Check(PendingRows.StateOf(Send("s", "", OutgoingState.Rejected) with { CanRestoreText = false }).State == LocalSendState.AttachmentRejected);
            var refused = PendingRows.StateOf(Send("s", "x", OutgoingState.Rejected) with { Explanation = "The service refused it." }, canRetry: true);
            Check(refused is { State: LocalSendState.Rejected, Explanation: "The service refused it.", CanRetry: true });
            var row = Project([], [Send("local:refused", "x", OutgoingState.Rejected) with { Explanation = "No." }], canRetry: _ => true).Single();
            Check(row.Delivery is { SendState: null, Local: { State: LocalSendState.Rejected, Explanation: "No.", CanRetry: true } } && PendingRows.IsLocal(row));
            // A scheduled message a server is sending comes as a wire word, and reads as sending.
            var wire = Copy("scheduled", "Later", At) with { Delivery = new(ScheduledSendRows.Sending, null, null, null, new Dictionary<string, bool?>()) };
            Check(PendingRows.Of(wire) == LocalSendState.Sending && PendingRows.IsLocal(wire) && PendingRows.Of(Copy("plain", "x", At)) is null);
        }
        Console.WriteLine("PASS Pending rows: albums and files match by receipt alone, text by the same words from 5 s before to 2 min after and never a row held at Send, and each row says its typed state");
    }

    private static List<ChatMessage> Project(IReadOnlyList<ChatMessage> history, IReadOnlyList<OutgoingMessage> items, PendingRows? rows = null, Func<OutgoingMessage, bool>? canRetry = null) =>
        [.. (rows ?? new PendingRows()).Project(history, [], items, [], _ => null, canRetry)];

    private static LocalSendState? Local(IEnumerable<ChatMessage> rows, string id) => rows.SingleOrDefault(m => m.Id == id)?.Delivery.Local?.State;

    private static OutgoingMessage Send(string id, string text, OutgoingState state, DateTimeOffset? at = null, IReadOnlyList<MessageAttachment>? attachments = null) =>
        new(id, Chat, text, at ?? At, state, Attachments: attachments);

    private static ChatMessage Copy(string id, string? text, DateTimeOffset at) =>
        new(id, Chat, "self", "You", at, id, text, "text", true, false, false, null, null, [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));

    private static MessageAttachment Photo(string id) => new(id + ".jpg", "img", "image/jpeg", 1024, false, false, false, id);
    private static MessageAttachment File(string name) => new(name, "file", "application/pdf", 2048, false, false, false, name);

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Pending rows assertion failed at PendingRowsChecks.cs:{line}"); }
}
