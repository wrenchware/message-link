using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// The sends not settled, as rows (PendingRows), with no conversation view or window: what each row shows, and which
// service copy waits behind it. Albums and files are known by their receipt alone. Which copy is a send's by its words is
// the outbox's to say (OutboxLifecycleChecks): a send it settles is no longer here to draw.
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
        // An album its journal named the photos of: the copies wait behind it, and once confirmed it is the copy alone.
        {
            var album = Send("local:named", "", OutgoingState.Pending, attachments: [Photo("n1"), Photo("n2")]) with { PendingMessageIds = ["copy-1", "copy-2"] };
            var copies = new[] { Copy("copy-1", null, At.AddSeconds(1)), Copy("copy-2", null, At.AddSeconds(1)) };
            var waiting = Project(copies, [album]);
            Check(waiting.Count == 1 && waiting[0].Id == "local:named");
            var settled = Project(copies, [album with { ConfirmedId = "copy-1" }]);
            Check(settled.Select(m => m.Id).SequenceEqual(["copy-1", "copy-2"]));
        }
        // A text whose copy is its receipt's id is that copy alone. One whose copy carries the receipt as its pending id (Google's
        // transaction id) waits behind the pending row, and the confirmation hands the row its identity in place.
        {
            var send = Send("local:receipt", "Late receipt", OutgoingState.Pending) with { PendingId = "copy-late" };
            Check(Project([Copy("copy-late", "Late receipt", At.AddSeconds(1))], [send]).Select(m => m.Id).SequenceEqual(["copy-late"]));
            var carried = Copy("service-id", "Late receipt", At.AddSeconds(1)) with { PendingId = "copy-late" };
            Check(Project([carried], [send]).Select(m => m.Id).SequenceEqual(["local:receipt"]));
        }
        // A photo with no receipt beside an outgoing photo: both show, since nothing links them.
        {
            var photo = Send("local:photo", "Look", OutgoingState.Sending, attachments: [Photo("p")]);
            var other = Copy("other-photo", "Look", At.AddSeconds(1)) with { Attachments = [Photo("q")] };
            var rows = Project([other], [photo]);
            Check(rows.Count == 2 && Local(rows, "local:photo") == LocalSendState.Sending);
        }
        // What each row shows, typed: the outbox's states one for one, the refusal's reason and whether Retry can send it again.
        {
            Check(PendingRows.StateOf(Send("s", "x", OutgoingState.Held)).State == LocalSendState.Held);
            Check(PendingRows.StateOf(Send("s", "x", OutgoingState.Unconfirmed)).State == LocalSendState.Unconfirmed);
            Check(PendingRows.StateOf(Send("s", "", OutgoingState.Rejected) with { CanRestoreText = false }).State == LocalSendState.AttachmentRejected);
            var refused = PendingRows.StateOf(Send("s", "x", OutgoingState.Rejected) with { Explanation = "The service refused it." }, canRetry: true);
            Check(refused is { State: LocalSendState.Rejected, Explanation: "The service refused it.", CanRetry: true });
            var row = Project([], [Send("local:refused", "x", OutgoingState.Rejected) with { Explanation = "No." }], canRetry: _ => true).Single();
            Check(row.Delivery is { SendState: null, Local: { State: LocalSendState.Rejected, Explanation: "No.", CanRetry: true } } && PendingRows.IsLocal(row));
            // A scheduled message a server is sending comes as a wire word, and reads as sending.
            var wire = Copy("scheduled", "Later", At) with { Delivery = new(ScheduledSendRows.Sending, null, null, null, new Dictionary<string, bool?>()) };
            Check(PendingRows.Of(wire) == LocalSendState.Sending && PendingRows.IsLocal(wire) && PendingRows.Of(Copy("plain", "x", At)) is null);
        }
        Console.WriteLine("PASS Pending rows: albums and files wait behind their receipt alone, and each row says the outbox's typed state");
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
