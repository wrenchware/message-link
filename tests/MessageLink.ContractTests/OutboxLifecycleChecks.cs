using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// A send's lifecycle, through the outbox's interface alone: every move and every way a send leaves, the one reading of a
// submission's answer (SendAnswer), which copy is a send's own (the outbox's to say), and that mlink and the window show
// the same state for each send. Nothing here sends anything for real; the sender is made up.
internal static class OutboxLifecycleChecks
{
    private const string Chat = "google-direct:lifecycle";

    public static async Task RunAsync()
    {
        await MovesAsync();
        await AnswersAsync();
        await CopiesAsync();
        await JournalAsync();
        SameStateEverywhere();
        Console.WriteLine("PASS Outbox lifecycle: every move and ending through the outbox, Done and an unreadable receipt read as accepted, copies settle texts by their words alone, and mlink shows each send as the window does");
    }

    private static async Task MovesAsync()
    {
        // Sending, then Pending on a receipt, then Unconfirmed when no lookup finds it; it ends Confirmed when its copy comes.
        {
            var sender = new Sender { Answer = id => Task.FromResult(new SendReceipt(id, "receipt-1")) };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(1));
            var ended = new List<SendEnded>();
            outbox.Ended += (_, end) => ended.Add(end);
            await outbox.SendAsync(Chat, "hello");
            var item = await Until(outbox, item => item.State == OutgoingState.Unconfirmed);
            Check(item.PendingId == "receipt-1" && sender.Sends == 1);
            outbox.TakeCopies([Copy("the-copy", "hello", item.CreatedAt.AddSeconds(1))]);
            Check(!outbox.HasUnsettled && ended.Single() is { End: SendEnd.Confirmed, Copy.Id: "the-copy" } && outbox.EndOf(item.LocalId) == SendEnd.Confirmed);
        }
        // A last lookup that never answers holds Not confirmed yet back only for its grace, not until it answers.
        {
            var grace = Outbox.FinalLookupGrace;
            Outbox.FinalLookupGrace = TimeSpan.FromMilliseconds(20);
            try
            {
                var never = new TaskCompletionSource<ChatMessage>();
                // The four quick lookups after the receipt find nothing; the last follow-up hangs.
                var sender = new Sender
                {
                    Answer = id => Task.FromResult(new SendReceipt(id, "receipt-slow")),
                    Lookup = n => n <= 4 ? Task.FromException<ChatMessage>(new InvalidOperationException("unknown_message")) : never.Task,
                };
                using var outbox = new Outbox(sender, [TimeSpan.FromMilliseconds(5)], TimeSpan.FromMilliseconds(1));
                await outbox.SendAsync(Chat, "slow");
                var item = await Until(outbox, item => item.State == OutgoingState.Unconfirmed);
                Check(sender.Lookups == 5 && sender.Sends == 1, "the hanging last lookup held the send back from Not confirmed yet");
            }
            finally { Outbox.FinalLookupGrace = grace; }
        }
        // Confirmed by a lookup: Resolved, then gone, with no copy given.
        {
            var sender = new Sender { Answer = id => Task.FromResult(new SendReceipt(id, "receipt-2")), Find = (chat, id) => Copy(id, "hi", DateTimeOffset.UtcNow) };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(1));
            var resolved = 0;
            outbox.Resolved += (_, _) => resolved++;
            SendEnded? ended = null;
            outbox.Ended += (_, end) => ended = end;
            await outbox.SendAsync(Chat, "hi");
            Check(!outbox.HasUnsettled && resolved == 1 && ended is { End: SendEnd.Confirmed, Copy: null });
        }
        // Refused, then Removed; refused again, then Retry sends it as a new send, once.
        {
            var sender = new Sender { Answer = _ => throw new SendException(false, "No.") };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(1));
            var ended = new List<SendEnded>();
            outbox.Ended += (_, end) => ended.Add(end);
            await outbox.SendAsync(Chat, "refused");
            var item = outbox.ForChat(Chat).Single();
            Check(item is { State: OutgoingState.Rejected, Explanation: "No." } && outbox.CanRetry(item.LocalId));
            // A refused send cannot be confirmed, nor a pending one removed: the outbox refuses moves a send can't make.
            Check(outbox.DiscardRejected(item.LocalId) && ended.Single().End == SendEnd.Removed);
            await outbox.SendAsync(Chat, "again");
            var again = outbox.ForChat(Chat).Single();
            sender.Answer = id => Task.FromResult(new SendReceipt(id, "receipt-3"));
            await outbox.RetryAsync(again.LocalId);
            Check(outbox.Find(again.LocalId) is { State: OutgoingState.Unconfirmed or OutgoingState.Pending } && sender.Sends == 3);
            Check(!outbox.DiscardRejected(again.LocalId) && outbox.Find(again.LocalId) is not null, "a send that is not refused was removed");
        }
        // Uncertain: never sent again, and only its copy or the journal settles it.
        {
            var sender = new Sender { Answer = _ => throw new SendException(true, "Unsure.") };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(1));
            await outbox.SendAsync(Chat, "maybe");
            var item = outbox.ForChat(Chat).Single();
            Check(item.State == OutgoingState.Unknown && !outbox.CanRetry(item.LocalId));
            await outbox.ReconcileAsync();
            outbox.TakeCopies([Copy("maybe-copy", "maybe", item.CreatedAt.AddSeconds(3))]);
            Check(!outbox.HasUnsettled && outbox.EndOf(item.LocalId) == SendEnd.Confirmed && sender.Sends == 1);
        }
        // Held for Undo send, then Undone; held, then sent once the wait ends.
        {
            var sender = new Sender { Answer = id => Task.FromResult(new SendReceipt(id, "receipt-4")) };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(1)) { Hold = TimeSpan.FromMinutes(1) };
            var owner = new object();
            var holding = outbox.SendAsync(Chat, "take it back", holdFor: owner);
            var held = outbox.ForChat(Chat).Single();
            Check(held.State == OutgoingState.Held && outbox.TryUndo(held.LocalId));
            await holding;
            Check(outbox.EndOf(held.LocalId) == SendEnd.Undone && sender.Sends == 0);
            outbox.Hold = TimeSpan.FromMilliseconds(1);
            await outbox.SendAsync(Chat, "let it go", holdFor: owner);
            Check(sender.Sends == 1);
        }
        // Words waiting for a photo that was not sent: Withheld, never submitted, and not accepted.
        {
            var sender = new Sender { Answer = id => Task.FromResult(new SendReceipt(id, "receipt-5")) };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(1));
            var (localId, accepted) = outbox.SendAfter(Chat, "after the photo", Task.FromResult(false));
            Check(!await accepted && outbox.EndOf(localId) == SendEnd.Withheld && sender.Sends == 0);
        }
        // The account changes: every send ends Cleared, whatever it was doing.
        {
            var never = new TaskCompletionSource<SendReceipt>();
            var sender = new Sender { Answer = _ => never.Task };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(1));
            var localId = outbox.Submit(Chat, "on its way");
            Check(outbox.Find(localId)?.State == OutgoingState.Sending);
            outbox.Clear();
            Check(outbox.EndOf(localId) == SendEnd.Cleared && !outbox.HasUnsettled);
        }
    }

    private static async Task AnswersAsync()
    {
        // The one reading: a receipt for another conversation, or one with no id, is accepted with no receipt; Done is accepted;
        // an uncertain answer is unknown; only a plain no is a refusal.
        Check(SendAnswer.Of(Chat, new SendReceipt(Chat, "id")) is { Kind: SendAnswerKind.Receipt, Receipt.PendingMessageId: "id" });
        Check(SendAnswer.Of(Chat, new SendReceipt("elsewhere", "id")).Kind == SendAnswerKind.Accepted);
        Check(SendAnswer.Of(Chat, new SendReceipt(Chat, " ")).Kind == SendAnswerKind.Accepted);
        Check(SendAnswer.Of(Chat, new SendReceipt(Chat, "a", ["a", "a"])).Kind == SendAnswerKind.Accepted);
        Check(SendAnswer.Of(Chat, new SendReceipt(Chat, "a", ["a", "b"]), single: true).Kind == SendAnswerKind.Accepted);
        Check(SendAnswer.Of(new SendException(false, "Went.") { Done = true }).Kind == SendAnswerKind.Accepted);
        Check(SendAnswer.Of(new SendException(true, "Unsure.") { OperationId = "op" }) is { Kind: SendAnswerKind.Unknown, OperationId: "op" });
        Check(SendAnswer.Of(new OperationCanceledException()).Kind == SendAnswerKind.Unknown);
        Check(SendAnswer.Of(new SendException(false, "No.")) is { Kind: SendAnswerKind.Refused, Explanation: "No." });
        Check(SendAnswer.Of(Chat, new OperationOutcome("op", OperationVerdict.Done)).Kind == SendAnswerKind.Accepted);
        Check(SendAnswer.Of(Chat, new OperationOutcome("op", OperationVerdict.Failed, Explanation: "No.")).Kind == SendAnswerKind.Refused);

        // Through the outbox: an unreadable receipt and a Done answer are each accepted, never offered Retry, and end not
        // confirmed when nothing finds them; the words are then known by their copy.
        foreach (var answer in new Func<string, Task<SendReceipt>>[] { id => Task.FromResult(new SendReceipt(id, "")), _ => throw new SendException(false, "Sent, then the rest failed.") { Done = true } })
        {
            var sender = new Sender { Answer = answer };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(1));
            await outbox.SendAsync(Chat, "went");
            var item = await Until(outbox, item => item.State == OutgoingState.Unconfirmed);
            Check(item.PendingId is null && !outbox.CanRetry(item.LocalId) && await outbox.AcceptedAsync(item.LocalId) && sender.Sends == 1);
            outbox.TakeCopies([Copy("went-copy", "went", item.CreatedAt)]);
            Check(outbox.EndOf(item.LocalId) == SendEnd.Confirmed);
        }
        // A photo sent one at a time whose receipt can't be read went all the same: the set goes on, and the photo is never
        // matched by look.
        {
            var sender = new Sender();
            using var outbox = new Outbox(sender, [TimeSpan.FromHours(1)], TimeSpan.FromMilliseconds(1));
            var outcome = await outbox.SendEachAsync(Chat, "", [Photo("one"), Photo("two")], (at, _) => Task.FromResult<SendReceipt?>(new SendReceipt(Chat, at == 0 ? "" : "photo-2")));
            Check(outcome is { Handled: 2, Failed: null } && outbox.ForChat(Chat).All(item => item.State == OutgoingState.Pending));
            var first = outbox.ForChat(Chat)[0];
            outbox.TakeCopies([Copy("photo-copy", "", first.CreatedAt) with { Attachments = [Photo("x")] }]);
            Check(outbox.Find(first.LocalId) is not null);
        }
    }

    private static async Task CopiesAsync()
    {
        // The same words sent twice and one copy back: one send is settled, the other stays; the copy is never taken twice,
        // even once its send has left.
        {
            var sender = new Sender { Answer = id => Task.FromResult(new SendReceipt(id, Guid.NewGuid().ToString("N"))) };
            using var outbox = new Outbox(sender, [TimeSpan.FromHours(1)], TimeSpan.FromMilliseconds(1));
            await outbox.SendAsync(Chat, "twice");
            await outbox.SendAsync(Chat, "twice");
            var (first, second) = (outbox.ForChat(Chat)[0], outbox.ForChat(Chat)[1]);
            var copy = Copy("one-copy", "twice", first.CreatedAt);
            outbox.TakeCopies([copy]);
            Check(outbox.EndOf(first.LocalId) == SendEnd.Confirmed && outbox.Find(second.LocalId) is not null);
            outbox.TakeCopies([copy]);
            Check(outbox.Find(second.LocalId) is not null, "one copy settled two sends");
            outbox.TakeCopies([copy, Copy("two-copy", "twice", second.CreatedAt)]);
            Check(!outbox.HasUnsettled);
        }
        // A row the conversation held when Send was pressed is never the send's copy, however alike; one that came after is.
        // Retry makes the send anew, so what was held then is noted again.
        {
            var sender = new Sender { Answer = id => Task.FromResult(new SendReceipt(id, "held-receipt")) };
            using var outbox = new Outbox(sender, [TimeSpan.FromHours(1)], TimeSpan.FromMilliseconds(1));
            var never = new TaskCompletionSource<SendReceipt>();
            sender.Answer = _ => never.Task;
            var localId = outbox.Submit(Chat, "same words");
            var item = outbox.Find(localId)!;
            var held = Copy("held", "same words", item.CreatedAt.AddSeconds(1));
            outbox.NoteShown(item, [held]);
            Check(outbox.Knows(item));
            outbox.TakeCopies([held]);
            Check(outbox.Find(localId)?.State == OutgoingState.Sending, "a row held at Send was taken as the copy");
            // A send first seen well after it was made notes nothing held: its copy may be there already.
            outbox.NoteShown(item with { LocalId = "local:late" }, [held], now: item.CreatedAt.AddSeconds(10));
            Check(!outbox.Knows(item with { LocalId = "local:late" }));
            outbox.TakeCopies([held, Copy("came", "same words", item.CreatedAt.AddSeconds(2))]);
            Check(outbox.EndOf(localId) == SendEnd.Confirmed);
            // Its submission answering afterwards changes nothing, and it is not sent again.
            never.SetResult(new SendReceipt(Chat, "late"));
            await Task.Delay(20);
            Check(!outbox.HasUnsettled && sender.Sends == 1);
        }
        // Google's echo carries the first send's transaction id as its pending id: it is that send's, and a second send of the
        // same words still on its way never takes it, so a refusal that comes later still shows with Retry.
        {
            var sender = new Sender { Answer = id => Task.FromResult(new SendReceipt(id, "transaction-1")) };
            using var outbox = new Outbox(sender, [TimeSpan.FromHours(1)], TimeSpan.FromMilliseconds(1));
            await outbox.SendAsync(Chat, "twice quickly");
            var first = outbox.ForChat(Chat).Single();
            var refusal = new TaskCompletionSource<SendReceipt>();
            sender.Answer = _ => refusal.Task;
            var second = outbox.Submit(Chat, "twice quickly");
            outbox.TakeCopies([Copy("canonical-1", "twice quickly", first.CreatedAt) with { PendingId = "transaction-1" }]);
            Check(outbox.Find(second)?.State == OutgoingState.Sending, "the first send's echo settled the second");
            refusal.SetException(new SendException(false, "No."));
            await Task.Delay(20);
            Check(outbox.Find(second) is { State: OutgoingState.Rejected } && outbox.CanRetry(second));
        }
        // Words waiting for a photo have not been sent: a look-alike from another device does not settle them.
        {
            var sender = new Sender { Answer = id => Task.FromResult(new SendReceipt(id, "after-photo")) };
            using var outbox = new Outbox(sender, [TimeSpan.FromHours(1)], TimeSpan.FromMilliseconds(1));
            var photo = new TaskCompletionSource<bool>();
            var (localId, _) = outbox.SendAfter(Chat, "with the photo", photo.Task);
            outbox.TakeCopies([Copy("look-alike", "with the photo", outbox.Find(localId)!.CreatedAt.AddSeconds(1))]);
            Check(outbox.Find(localId)?.State == OutgoingState.Sending && sender.Sends == 0, "words still waiting were settled by a look-alike");
            photo.SetResult(false);
        }
        // The window: 30 s before the send is too early, 4 s before is in it, and so is 119 s after; 121 s after is too late.
        foreach (var (offset, takes) in new[] { (-30, false), (-4, true), (119, true), (121, false) })
        {
            var sender = new Sender { Answer = _ => throw new SendException(true, "Unsure.") };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(1));
            await outbox.SendAsync(Chat, "timed");
            var item = outbox.ForChat(Chat).Single();
            outbox.TakeCopies([Copy("timed-copy", "timed", item.CreatedAt.AddSeconds(offset))]);
            Check(outbox.HasUnsettled != takes, $"a copy {offset} s from the send");
        }
        // A copy that carries the receipt is the lookups' to confirm in place, not settled by its words; nor is one in another
        // conversation, or the other person's.
        {
            var sender = new Sender { Answer = id => Task.FromResult(new SendReceipt(id, "carried")) };
            using var outbox = new Outbox(sender, [TimeSpan.FromHours(1)], TimeSpan.FromMilliseconds(1));
            await outbox.SendAsync(Chat, "receipt words");
            var item = outbox.ForChat(Chat).Single();
            outbox.TakeCopies([Copy("other", "receipt words", item.CreatedAt) with { PendingId = "carried" }]);
            outbox.TakeCopies([Copy("elsewhere", "receipt words", item.CreatedAt) with { ChatId = "google-direct:other" }]);
            outbox.TakeCopies([Copy("theirs", "receipt words", item.CreatedAt) with { IsOutgoing = false }]);
            Check(outbox.Find(item.LocalId) is { State: OutgoingState.Pending });
        }
    }

    // What a server's journal says of a send whose answer was lost: Done with no receipt is accepted; Failed is refused, with
    // Retry; neither sends anything.
    private static async Task JournalAsync()
    {
        foreach (var (verdict, state) in new[] { (OperationVerdict.Done, OutgoingState.Pending), (OperationVerdict.Failed, OutgoingState.Rejected) })
        {
            var outcomes = new Outcomes();
            var sender = new Sender { Answer = _ => throw new SendException(true, "Lost.") { OperationId = "op-lost" } };
            using var outbox = new Outbox(sender, [TimeSpan.FromHours(1)], TimeSpan.FromMilliseconds(1), outcomes, new Dispatcher());
            await outbox.SendAsync(Chat, "lost answer");
            var item = outbox.ForChat(Chat).Single();
            Check(item is { State: OutgoingState.Unknown, OperationId: "op-lost" });
            outcomes.Say(new OperationOutcome("op-lost", verdict, Explanation: "No."));
            Check(outbox.Find(item.LocalId)?.State == state && sender.Sends == 1, $"the journal's {verdict}");
        }
    }

    // mlink and the window show each send the same way: the console's queue word for every state the window draws.
    private static void SameStateEverywhere()
    {
        foreach (var state in Enum.GetValues<OutgoingState>())
        {
            var window = PendingRows.StateOf(new OutgoingMessage("local:s", Chat, "x", DateTimeOffset.UtcNow, state)).State;
            var queue = state.Queue();
            Check(window switch
            {
                LocalSendState.Rejected or LocalSendState.AttachmentRejected => queue is null,
                LocalSendState.Sending => queue == ConsoleQueueState.Sending,
                LocalSendState.Pending => queue == ConsoleQueueState.Pending,
                LocalSendState.Unconfirmed => queue == ConsoleQueueState.Unconfirmed,
                LocalSendState.Unknown => queue == ConsoleQueueState.Unknown,
                LocalSendState.Held => queue == ConsoleQueueState.Held,
                _ => false,
            }, $"mlink lists a {state} send as {queue?.ToString() ?? "nothing"} where the window shows {window}");
        }
    }

    private static async Task<OutgoingMessage> Until(Outbox outbox, Func<OutgoingMessage, bool> reached)
    {
        for (var waited = 0; waited < 200; waited++)
        {
            if (outbox.ForChat(Chat).SingleOrDefault() is { } item && reached(item)) return item;
            await Task.Delay(10);
        }
        throw new Exception("Outbox lifecycle: the send never reached the state waited for");
    }

    private sealed class Sender : IMessageSender
    {
        public int Sends;
        public Func<string, Task<SendReceipt>> Answer { get; set; } = id => Task.FromResult(new SendReceipt(id, "receipt"));
        public Func<string, string, ChatMessage>? Find { get; init; }
        // Each lookup in turn, from the first: a task to answer it with (one never completed holds it open).
        public Func<int, Task<ChatMessage>>? Lookup { get; init; }
        public int Lookups;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; return Answer(chatId); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Lookup is { } lookup ? lookup(++Lookups) :
            Find is { } find ? Task.FromResult(find(chatId, messageId)) : throw new InvalidOperationException("unknown_message");
    }

    private sealed class Outcomes : IOperationOutcomes
    {
        public event EventHandler<OperationOutcome>? Reconciled;
        public void Say(OperationOutcome outcome) => Reconciled?.Invoke(this, outcome);
    }

    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }

    private static ChatMessage Copy(string id, string? text, DateTimeOffset at) =>
        new(id, Chat, "self", "You", at, id, text, "text", true, false, false, null, null, [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));

    private static MessageAttachment Photo(string id) => new(id + ".jpg", "img", "image/jpeg", 1024, false, false, false, id);

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Outbox lifecycle assertion failed at OutboxLifecycleChecks.cs:{line}{(what is null ? "" : " " + what)}"); }
}
