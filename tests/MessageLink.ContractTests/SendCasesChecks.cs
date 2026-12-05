using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// Which server copy is a send's own, and how a send's answer reads, case by case: the window's rules (the outbox's matching,
// SendCopies, SendAnswer, ProtocolErrors.OfMutation) give every answer here, and the cases are written to
// Fixtures/send-copies.json and Fixtures/send-answers.json, which the phone's SendCasesTest reads and answers with its own
// (Outbox.match, SendReading). A change to either side's rule fails until both agree. Nothing is sent; the sender is made up.
internal static class SendCasesChecks
{
    private const string Chat = "google-direct:cases";

    public static async Task RunAsync()
    {
        await CopiesAsync();
        Answers();
        Console.WriteLine("PASS Send cases: which copy is a send's own and how a send's answer reads are the shared tables' answers, and Not confirmed yet comes 120 s after the receipt");
    }

    // ---- Which copy is a send's own ----

    // state: sending (no answer yet), accepted (pending, with receipt or none), unconfirmed, unknown, refused. file: null for
    // words, photo (photos: how many) or document. held: the copies the conversation showed when Send was pressed.
    private sealed record SendCase(string Id, string Words, string State, string? Receipt = null, string? File = null, int Photos = 0, string[]? Held = null);
    // at: seconds from the first send; own: the account's own message.
    private sealed record CopyRow(string Id, string? Words, double At, bool Own = true, string? PendingId = null, string? File = null, int Photos = 0);
    private sealed record CopyCase(string Name, SendCase[] Sends, CopyRow[] Copies, Dictionary<string, string?> Matches);

    private static Dictionary<string, string?> M(params (string Send, string? Copy)[] pairs) => pairs.ToDictionary(pair => pair.Send, pair => pair.Copy);

    private static readonly CopyCase[] Copies =
    [
        new("words, on its way", [new("a", "hi", "sending")], [new("c", "hi", 1)], M(("a", "c"))),
        new("words, accepted with no receipt", [new("a", "hi", "accepted")], [new("c", "hi", 1)], M(("a", "c"))),
        new("words, not confirmed yet", [new("a", "hi", "unconfirmed")], [new("c", "hi", 1)], M(("a", "c"))),
        new("words, may not have sent", [new("a", "hi", "unknown")], [new("c", "hi", 1)], M(("a", "c"))),
        new("words, never a refused send", [new("a", "hi", "refused")], [new("c", "hi", 1)], M(("a", null))),
        new("words must be the same", [new("a", "hi", "accepted")], [new("c", "hello", 1)], M(("a", null))),
        new("words, never someone else's", [new("a", "hi", "accepted")], [new("c", "hi", 1, Own: false)], M(("a", null))),
        new("window, 5 s before", [new("a", "hi", "accepted")], [new("c", "hi", -5)], M(("a", "c"))),
        new("window, 6 s before", [new("a", "hi", "accepted")], [new("c", "hi", -6)], M(("a", null))),
        new("window, at its end", [new("a", "hi", "accepted")], [new("c", "hi", 120)], M(("a", "c"))),
        new("window, past its end", [new("a", "hi", "accepted")], [new("c", "hi", 121)], M(("a", null))),
        new("held when Send was pressed", [new("a", "hi", "accepted", Held: ["held"])], [new("held", "hi", 1), new("came", "hi", 2)], M(("a", "came"))),
        new("one copy per send", [new("a", "twice", "accepted"), new("b", "twice", "accepted")], [new("c", "twice", 1)], M(("a", "c"), ("b", null))),
        new("two sends, two copies", [new("a", "twice", "accepted"), new("b", "twice", "accepted")], [new("c1", "twice", 1), new("c2", "twice", 2)], M(("a", "c1"), ("b", "c2"))),
        new("receipt, the copy's id", [new("a", "hi", "accepted", Receipt: "r1")], [new("r1", "hi", 2)], M(("a", "r1"))),
        new("receipt before a look-alike", [new("a", "hi", "accepted", Receipt: "r1")], [new("x", "hi", 1), new("r1", "hi", 2)], M(("a", "r1"))),
        new("receipt, the copy's pending id", [new("a", "hi", "accepted", Receipt: "p1")], [new("m1", "hi", 2, PendingId: "p1")], M(("a", "m1"))),
        new("receipt's copy not here yet, its words are", [new("a", "hi", "accepted", Receipt: "r1")], [new("x", "hi", 1)], M(("a", "x"))),
        new("a photo, never by its caption", [new("a", "Look", "accepted", File: "photo", Photos: 1)], [new("c", "Look", 1, File: "photo", Photos: 1)], M(("a", null))),
        new("a photo that may not have sent, never by look", [new("a", "", "unknown", File: "photo", Photos: 1)], [new("c", null, 1, File: "photo", Photos: 1)], M(("a", null))),
        new("an album, never by as many photos", [new("a", "", "accepted", File: "photo", Photos: 2)], [new("c", null, 1, File: "photo", Photos: 2)], M(("a", null))),
        new("a file, never by its kind", [new("a", "", "unknown", File: "document")], [new("c", null, 1, File: "document")], M(("a", null))),
    ];

    private static async Task CopiesAsync()
    {
        foreach (var item in Copies)
        {
            var found = await MatchAsync(item);
            foreach (var (send, copy) in item.Matches)
                Check(found.GetValueOrDefault(send) == copy, $"case \"{item.Name}\": send {send} got {found.GetValueOrDefault(send) ?? "nothing"}, the table says {copy ?? "nothing"}");
        }
        var text = JsonSerializer.Serialize(new
        {
            about = "Which server copy is a send's own: the window's outbox (TakeCopies, its lookups by receipt) and the phone's Outbox.match give these answers, " +
                "written by the harness's SendCasesChecks and read by the phone's SendCasesTest. A copy with no receipt to say so is a text send's when it is the " +
                "account's own, has the same words, and is timed from earlySeconds before the send to windowSeconds after it, both ends included. " +
                "sends: state is sending, accepted, unconfirmed, unknown or refused; file is null for words, photo (photos: how many) or document; held: the " +
                "copies shown when Send was pressed. copies: at is seconds from the send; own is the account's own. matches: each send's copy, or null.",
            earlySeconds = (int)SendCopies.Before.TotalSeconds,
            windowSeconds = (int)SendCopies.After.TotalSeconds,
            cases = Copies.Select(item => new
            {
                name = item.Name,
                sends = item.Sends.Select(send => new { id = send.Id, words = send.Words, state = send.State, receipt = send.Receipt, file = send.File, photos = send.Photos, held = send.Held ?? [] }),
                copies = item.Copies.Select(copy => new { id = copy.Id, pendingId = copy.PendingId, words = copy.Words, at = copy.At, own = copy.Own, file = copy.File, photos = copy.Photos }),
                matches = item.Matches,
            }),
        }, FixtureFiles.Json);
        FixtureFiles.Written("send-copies.json", text, "MESSAGES_SEND_CASES_FIXTURE_WRITE", "the shared copy matching cases");
    }

    // The sends made in one outbox, as the case has them; then the copies read, and the receipts looked up. Which copy ended each
    // send, by its local id.
    private static async Task<Dictionary<string, string?>> MatchAsync(CopyCase item)
    {
        var sender = new Sender();
        var unconfirmed = item.Sends.Any(send => send.State == "unconfirmed");
        using var outbox = new Outbox(sender, unconfirmed ? [] : [TimeSpan.FromHours(1)], TimeSpan.FromMilliseconds(1));
        var found = new Dictionary<string, string?>();
        // A lookup confirms the send whose receipt the copy carries; a copy read settles the send it ended (TakeCopies).
        outbox.Resolved += (_, copy) => { lock (found) foreach (var send in item.Sends.Where(send => send.Receipt is { } receipt && (receipt == copy.Id || receipt == copy.PendingId))) found[send.Id] = copy.Id; };
        outbox.Ended += (_, end) => { if (end.Copy is { } copy) lock (found) found[end.Send.LocalId["local:".Length..]] = copy.Id; };
        DateTimeOffset? first = null;
        foreach (var send in item.Sends)
        {
            var localId = "local:" + send.Id;
            var answer = new TaskCompletionSource<SendReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
            switch (send.State)
            {
                case "sending": break;
                case "unknown": answer.SetException(new SendException(true, $"Synthetic uncertain answer")); break;
                case "refused": answer.SetException(new SendException(false, $"Synthetic refusal")); break;
                // A receipt that names nothing is accepted all the same (SendAnswer).
                default: answer.SetResult(new SendReceipt(Chat, send.Receipt ?? "")); break;
            }
            IReadOnlyList<MessageAttachment>? files = send.File switch
            {
                "photo" => [.. Enumerable.Range(0, send.Photos).Select(n => Photo(send.Id + n))],
                "document" => [Document(send.Id)],
                _ => null,
            };
            _ = outbox.SendOperationAsync(Chat, send.Words, _ => answer.Task, canRestoreText: files is null, waitForConfirmation: false, attachments: files, localId: localId);
            var made = outbox.Find(localId)!;
            first ??= made.CreatedAt;
            outbox.NoteShown(made, item.Copies.Where(copy => send.Held?.Contains(copy.Id) == true).Select(copy => Row(copy, first.Value)), made.CreatedAt);
        }
        // Every answer applied and the quick lookups past (nothing is there to find yet), so the copies below are what settles each.
        await Until(Ready, $"case \"{item.Name}\": the sends reaching their states");
        // Fixed: the quick lookups that find nothing give no signal that they are past.
        await Task.Delay(30);
        var read = item.Copies.Select(copy => Row(copy, first!.Value)).ToArray();
        sender.Copies = read;
        outbox.TakeCopies(read);
        await outbox.ReconcileAsync();
        return found;

        bool Ready() => item.Sends.All(send => outbox.Find("local:" + send.Id)?.State == send.State switch
        {
            "sending" => OutgoingState.Sending,
            "unconfirmed" => OutgoingState.Unconfirmed,
            "unknown" => OutgoingState.Unknown,
            "refused" => OutgoingState.Rejected,
            _ => OutgoingState.Pending,
        });
    }

    // ---- How a send's answer reads ----

    // receipt: the answer's receipt for a send to Chat; error: the server's refusal; unreadable: an answer whose receipt can't be
    // read; lost: the connection ended before any answer.
    private sealed record ReceiptRow(string ChatId, string PendingMessageId, string[]? PendingMessageIds = null);
    private sealed record ErrorRow(string Code, bool Done = false, bool OutcomeUnknown = false);
    private sealed record AnswerCase(string Name, string Reads, ReceiptRow? Receipt = null, ErrorRow? Error = null, bool Unreadable = false, bool Lost = false);

    private static readonly AnswerCase[] AnswerCases =
    [
        new("a receipt that names its copy", "receipt", Receipt: new(Chat, "m1")),
        new("a receipt that names its parts", "receipt", Receipt: new(Chat, "m1", ["m1", "m2"])),
        new("a receipt for another conversation", "accepted", Receipt: new("google-direct:other", "m1")),
        new("a receipt with no id", "accepted", Receipt: new(Chat, "")),
        new("a receipt whose parts leave out its id", "accepted", Receipt: new(Chat, "m1", ["m2", "m3"])),
        new("a receipt whose parts repeat", "accepted", Receipt: new(Chat, "m1", ["m1", "m1"])),
        new("a receipt with a part with no id", "accepted", Receipt: new(Chat, "m1", ["m1", ""])),
        new("an answer that can't be read", "accepted", Unreadable: true),
        new("sent, and only what followed failed", "accepted", Error: new(ProtocolErrorCodes.SendFailed, Done: true)),
        new("done, whatever the code", "accepted", Error: new(ProtocolErrorCodes.Internal, Done: true)),
        new("the service refused it", "refused", Error: new(ProtocolErrorCodes.SendFailed)),
        new("the service is limiting sends", "refused", Error: new("rate_limited")),
        new("the server says the call was cancelled: asked again of its journal", "unknown", Error: new(ProtocolErrorCodes.Cancelled)),
        new("the server says it may have gone", "unknown", Error: new(ProtocolErrorCodes.OutcomeUnknown)),
        new("a refusal that says it may have gone", "unknown", Error: new(ProtocolErrorCodes.SendFailed, OutcomeUnknown: true)),
        new("the server's own failure", "unknown", Error: new(ProtocolErrorCodes.Internal)),
        new("a code this build doesn't know", "unknown", Error: new("some_new_code")),
        new("the connection ended before the answer", "unknown", Lost: true),
    ];

    private static void Answers()
    {
        Check(Outbox.NotConfirmedAfter == TimeSpan.FromSeconds(120), "Not confirmed yet comes later than the 120 s the phone waits");
        foreach (var item in AnswerCases)
        {
            var answer = item switch
            {
                { Receipt: { } receipt } => SendAnswer.Of(Chat, new SendReceipt(receipt.ChatId, receipt.PendingMessageId, receipt.PendingMessageIds)),
                { Error: { } error } => SendAnswer.Of(ProtocolErrors.OfMutation(new ProtocolError(error.Code, $"Synthetic refusal", OutcomeUnknown: error.OutcomeUnknown, Done: error.Done))),
                { Unreadable: true } => SendAnswer.Of(Chat, (SendReceipt?)null),
                _ => SendAnswer.Of(new SendException(true, $"Synthetic lost answer")),
            };
            Check(answer.Kind.ToString().ToLowerInvariant() == item.Reads, $"answer \"{item.Name}\" reads {answer.Kind}, the table says {item.Reads}");
        }
        var text = JsonSerializer.Serialize(new
        {
            about = "How a send's answer reads: the window's SendAnswer (with ProtocolErrors.OfMutation for a refusal) and the phone's SendReading give these " +
                "answers, written by the harness's SendCasesChecks and read by the phone's SendCasesTest. reads: receipt (lookups confirm it), accepted (it went, " +
                "with no receipt to look it up by: a text is known by its copy's words), refused (Retry may send it again) or unknown (never sent again). " +
                "notConfirmedAfterSeconds: how long after its receipt an accepted send nothing has found says Not confirmed yet.",
            chatId = Chat,
            notConfirmedAfterSeconds = (int)Outbox.NotConfirmedAfter.TotalSeconds,
            cases = AnswerCases.Select(item => new
            {
                name = item.Name, reads = item.Reads,
                receipt = item.Receipt is { } receipt ? new { chatId = receipt.ChatId, pendingMessageId = receipt.PendingMessageId, pendingMessageIds = receipt.PendingMessageIds } : null,
                error = item.Error is { } error ? new { code = error.Code, done = error.Done, outcomeUnknown = error.OutcomeUnknown } : null,
                unreadable = item.Unreadable, lost = item.Lost,
            }),
        }, FixtureFiles.Json);
        FixtureFiles.Written("send-answers.json", text, "MESSAGES_SEND_CASES_FIXTURE_WRITE", "the shared send answer cases");
    }

    // ---- Made up ----

    private sealed class Sender : IMessageSender
    {
        // What the conversation holds once the copies have come: a lookup finds a copy by its id or the receipt id it carries.
        public IReadOnlyList<ChatMessage> Copies { get; set; } = [];
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Copies.FirstOrDefault(copy => copy.ChatId == chatId && (copy.Id == messageId || copy.PendingId == messageId)) is { } found
                ? Task.FromResult(found) : throw new InvalidOperationException("unknown_message");
    }

    private static ChatMessage Row(CopyRow copy, DateTimeOffset first) =>
        new(copy.Id, Chat, copy.Own ? "self" : "someone", copy.Own ? "You" : "Someone", first.AddSeconds(copy.At), copy.Id, copy.Words, copy.File is null ? "text" : "media",
            copy.Own, false, false, null, null,
            copy.File switch { "photo" => [.. Enumerable.Range(0, copy.Photos).Select(n => Photo(copy.Id + n))], "document" => [Document(copy.Id)], _ => [] },
            [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>())) { PendingId = copy.PendingId };

    private static MessageAttachment Photo(string id) => new(id + ".jpg", "img", "image/jpeg", 1024, false, false, false, id);
    private static MessageAttachment Document(string id) => new(id + ".pdf", "file", "application/pdf", 2048, false, false, false, id);

    private static void Check(bool value, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Send cases assertion failed at SendCasesChecks.cs:{line} {what}"); }
}
