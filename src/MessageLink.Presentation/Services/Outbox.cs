using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>The outbox would not hold a send (too many pending, or that id already taken): thrown before anything of it was placed or announced.</summary>
public sealed class OutboxRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// Where a send in the outbox is. Its moves are the outbox's alone (<see cref="Outbox"/>'s move table), and every
/// consumer only shows the state it is in.
/// </summary>
public enum OutgoingState
{
    /// <summary>Undo send's wait: on this PC only, nothing has reached the provider yet.</summary>
    Held,
    /// <summary>Handed to the provider, with no answer yet; or waiting for the photos before it.</summary>
    Sending,
    /// <summary>Accepted. With a receipt (<see cref="OutgoingMessage.PendingId"/>) its lookups confirm it; without one, its
    /// copy's words do.</summary>
    Pending,
    /// <summary>Accepted, and every automatic check has ended without the provider knowing it. Still settled by its
    /// copy or Check again; never sent again.</summary>
    Unconfirmed,
    /// <summary>May or may not have gone. Settled by the server's journal or by its copy; never sent again.</summary>
    Unknown,
    /// <summary>Refused: certainly not sent. Retry sends it again, once, as a new send.</summary>
    Rejected,
}

/// <summary>How a send left the outbox.</summary>
public enum SendEnd
{
    /// <summary>It went: a lookup found it, or its copy came.</summary>
    Confirmed,
    /// <summary>Taken back before it reached the provider: Undo send, or quitting during its wait.</summary>
    Undone,
    /// <summary>Not sent, because what it waited for was not (a photo before it), or the photo set it was part of stopped.</summary>
    Withheld,
    /// <summary>A refused send taken out: removed, given back to edit, or forgotten.</summary>
    Removed,
    /// <summary>The account changed under it, whatever it was doing.</summary>
    Cleared,
}

/// <summary>A send left the outbox: as it was last, how it ended, and the copy that settled it when one did.</summary>
public sealed record SendEnded(OutgoingMessage Send, SendEnd End, ChatMessage? Copy = null);

public sealed record OutgoingMessage(string LocalId, string ChatId, string Text, DateTimeOffset CreatedAt,
    OutgoingState State, string? PendingId = null, string? Explanation = null, string? ConfirmedId = null, bool CanRestoreText = true,
    string? ReplyToId = null, IReadOnlyList<MessageAttachment>? Attachments = null,
    IReadOnlyList<string>? PendingMessageIds = null,
    // The server's name for an unknown send whose connection ended before its answer (SendException.OperationId), so the server's journal
    // can later say what became of it. Never shown.
    string? OperationId = null);

public sealed record ResolvedOutgoingBatch(OutgoingMessage Outgoing, IReadOnlyList<ChatMessage> Messages);
// How a photo set sent one at a time ended (Outbox.SendSetAsync). Handled counts the photos, from the first, that have left
// the draft: accepted, refused (kept on its row with Retry), or possibly sent. Failed is the state of the photo after them when one failed; null when none did.
public sealed record PhotoSetOutcome(int Handled, OutgoingState? Failed, string? Explanation = null);

// Owned by the UI context, independent of conversation selection. Never retries a POST by itself: only the person's Retry on a
// refused send's row sends it again (RetryAsync).
// followUpDelays replaces the background confirmation schedule (each lookup's time after the receipt), and lookupStep the spacing of the quick lookups after a
// receipt (2 s, then 4 s, then 6 s); the offline checks use them to keep those checks fast.
// outcomes, when the sender is a server over a connection that can be lost, says what became of a send whose answer was lost;
// it arrives on another thread, so dispatcher (the interface thread) is where it is applied, and is required
// with outcomes. This class is used only on that thread, so an answer applied there is ordered against SettleEarly.
public sealed class Outbox(IMessageSender sender, IReadOnlyList<TimeSpan>? followUpDelays = null, TimeSpan? lookupStep = null,
    IOperationOutcomes? outcomes = null, IUiDispatcher? dispatcher = null) : IDisposable
{
    private readonly IUiDispatcher? applyOn = outcomes is not null && dispatcher is null
        ? throw new ArgumentException("Outcomes are applied on the interface thread: a dispatcher is required with them.", nameof(dispatcher))
        : dispatcher;
    private readonly TimeSpan step = lookupStep ?? TimeSpan.FromSeconds(2);
    /// <summary>How long after its receipt an accepted send nothing has found says Not confirmed yet: the same on the phone
    /// (Fixtures/send-answers.json).</summary>
    public static readonly TimeSpan NotConfirmedAfter = TimeSpan.FromSeconds(120);
    // After the quick checks, a few spaced lookups (never a resend), each this long after the receipt, the last at
    // NotConfirmedAfter: then a message nothing has found is shown as not confirmed yet.
    private static readonly TimeSpan[] DefaultFollowUps = [TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), NotConfirmedAfter];
    /// <summary>How long the last lookup may hold off Not confirmed yet: a slow one must not keep a row Sending well past
    /// NotConfirmedAfter, and one that finds the message afterwards still confirms it. Settable for the checks.</summary>
    public static TimeSpan FinalLookupGrace { get; set; } = TimeSpan.FromSeconds(5);
    // When each send was accepted (Stopwatch.GetTimestamp), by local id: the follow-ups are timed from it.
    private readonly Dictionary<string, long> acceptedAt = [];
    private readonly Dictionary<string, OutgoingMessage> messages = [];
    private CancellationTokenSource lifetime = new();
    private int generation;
    public event EventHandler<string>? Changed;
    public event EventHandler<ChatMessage>? Resolved;
    public event EventHandler<ResolvedOutgoingBatch>? BatchResolved;
    // One send by its local id, each time its state changes and once more when it leaves the outbox (Find is then null).
    // Changed names only the conversation, which is all a composer needs; a caller following one send needs this.
    public event EventHandler<string>? ItemChanged;
    /// <summary>A send left the outbox, with how it ended; raised before the <see cref="ItemChanged"/> that says it is gone.</summary>
    public event EventHandler<SendEnded>? Ended;
    // One line per send's outcome (send outcome=... ms=...), reported rather than logged: this class is shared presentation
    // and knows nothing about where a log lives. Words and numbers only, never a conversation, message or its text.
    public event EventHandler<string>? Timed;
    // When each send in the outbox began, as a monotonic stamp (Stopwatch.GetTimestamp), by local id. The clock starts when
    // the send is accepted here, and again when a wait that is not the provider's ends: Undo send's hold, and the photos
    // that words queued behind them wait for. Dropped with the send (End), kept while it is unconfirmed so a late echo
    // still reports how long it really took.
    private readonly Dictionary<string, long> started = [];
    public OutgoingMessage? Find(string localId) => messages.GetValueOrDefault(localId);

    // ---- The send's moves: the one place its state changes ----

    // Where a send in each state may go next. A change within a state (an id learned) is not a move.
    private static readonly Dictionary<OutgoingState, OutgoingState[]> Moves = new()
    {
        [OutgoingState.Held] = [OutgoingState.Sending, OutgoingState.Rejected],
        [OutgoingState.Sending] = [OutgoingState.Pending, OutgoingState.Unknown, OutgoingState.Rejected],
        [OutgoingState.Pending] = [OutgoingState.Unconfirmed],
        [OutgoingState.Unconfirmed] = [],
        [OutgoingState.Unknown] = [OutgoingState.Pending, OutgoingState.Rejected],
        [OutgoingState.Rejected] = [OutgoingState.Sending],
    };
    // The states each ending is reached from. Cleared ends any.
    private static readonly Dictionary<SendEnd, OutgoingState[]> Ends = new()
    {
        [SendEnd.Confirmed] = [OutgoingState.Sending, OutgoingState.Pending, OutgoingState.Unconfirmed, OutgoingState.Unknown],
        [SendEnd.Undone] = [OutgoingState.Held, OutgoingState.Sending],
        [SendEnd.Withheld] = [OutgoingState.Sending],
        [SendEnd.Removed] = [OutgoingState.Rejected],
        [SendEnd.Cleared] = Enum.GetValues<OutgoingState>(),
    };

    // Changes a send, along a move it can make; anything else is reported and refused. Null when it is not here or the move
    // was refused.
    private OutgoingMessage? Move(string localId, Func<OutgoingMessage, OutgoingMessage> change)
    {
        if (!messages.TryGetValue(localId, out var item)) return null;
        var next = change(item);
        if (next.State != item.State && !Moves[item.State].Contains(next.State))
        {
            Timed?.Invoke(this, $"send move refused from={Word(item.State)} to={Word(next.State)}");
            return null;
        }
        messages[localId] = next;
        Notify(next.ChatId, localId);
        return next;
    }

    // Takes a send out with how it ended. False when it is not here, or cannot end so from where it is.
    private bool End(string localId, SendEnd end, ChatMessage? copy = null)
    {
        if (!messages.TryGetValue(localId, out var item)) return false;
        if (!Ends[end].Contains(item.State))
        {
            Timed?.Invoke(this, $"send end refused from={Word(item.State)} to={end.ToString().ToLowerInvariant()}");
            return false;
        }
        messages.Remove(localId);
        started.Remove(localId); acceptedAt.Remove(localId); resends.Remove(localId);
        endings[localId] = end;
        PendingRows.Keep(endings, endingOrder, localId, 256);
        // A refused send taken out of the conversation (Remove, Edit) is dealt with: its record on the server goes too.
        if (refusedAs.Remove(localId, out var name)) RefusalSettled?.Invoke(this, name);
        Ended?.Invoke(this, new(item, end, copy));
        Notify(item.ChatId, localId);
        return true;
    }
    private readonly Dictionary<string, SendEnd> endings = new(StringComparer.Ordinal);
    private readonly Queue<string> endingOrder = new();

    /// <summary>How a send that has left the outbox ended, while it is remembered (the last few hundred); null for one still
    /// here or never known.</summary>
    public SendEnd? EndOf(string localId) => messages.ContainsKey(localId) ? null : endings.TryGetValue(localId, out var end) ? end : null;

    private static string Word(OutgoingState state) => state.ToString().ToLowerInvariant();

    private void Notify(string chatId, string localId) { Changed?.Invoke(this, chatId); ItemChanged?.Invoke(this, localId); }

    // ---- Retry: a refused send goes again from its own row----
    //
    // A refusal is certain (the service answered no), so sending the same thing again is a new send, never a duplicate. It is only ever
    // the person's click: nothing here resends by itself. The submission is kept from the start, so a send first uncertain and then
    // reported failed by the server (ApplyOutcome) can go again too, and dropped once the service accepts it or the send leaves the outbox.
    private sealed record Resend(Func<CancellationToken, Task<SendReceipt>> Submit, bool WaitForConfirmation);
    private readonly Dictionary<string, Resend> resends = [];
    // The name the server's journal knows each refused send by (its planned OperationId), by local id: a server keeps a record of every
    // refused send for every device (ServerUnsettledSends), which this PC already draws on the message itself. Dismissed once the person
    // retries or removes it (RefusalSettled).
    private readonly Dictionary<string, string> refusedAs = [];
    // Every name this outbox gave a send this session. Its outcome is shown on the message itself, refused or uncertain, so the
    // conversation's banner leaves out the server's record of it: otherwise a refused photo is reported twice, and stays
    // reported after its resend went.
    private readonly HashSet<string> namedHere = new(StringComparer.Ordinal);
    /// <summary>The operation id of a refused send this outbox has dealt with (retried, removed or taken back to edit): its server record can go.</summary>
    public event EventHandler<string>? RefusalSettled;
    /// <summary>Whether this outbox made the send with this operation id this session: the message shows its outcome, so the banner need not.</summary>
    public bool MadeHere(string operationId) => namedHere.Contains(operationId);
    public bool CanRetry(string localId) =>
        messages.TryGetValue(localId, out var item) && item.State == OutgoingState.Rejected && resends.ContainsKey(localId);
    private void NoteRefused(string localId, string? operationId)
    {
        if (operationId is not null) refusedAs[localId] = operationId;
    }
    private string NewName()
    {
        var name = PlannedOperation.NewId();
        namedHere.Add(name);
        return name;
    }

    /// <summary>
    /// Sends a refused message again, as the same row: it starts sending at the end of the conversation under a new name, once. Nothing
    /// when it is no longer refused here. Its earlier refusal is settled (RefusalSettled).
    /// </summary>
    public async Task RetryAsync(string localId)
    {
        if (!CanRetry(localId)) return;
        var version = generation;
        var resend = resends[localId];
        // A new time, so the row moves to the end now rather than when the service's copy confirms it there.
        var refusal = refusedAs.Remove(localId, out var name) ? name : null;
        var again = Move(localId, item => item with { State = OutgoingState.Sending, CreatedAt = NextCreated(), Explanation = null, PendingId = null, PendingMessageIds = null,
            ConfirmedId = null, OperationId = NewName() });
        if (again is null) return;
        Restart(localId);
        if (refusal is not null) RefusalSettled?.Invoke(this, refusal);
        await RunAsync(again, version, resend.Submit, resend.WaitForConfirmation);
    }
    private void Restart(string localId) => started[localId] = System.Diagnostics.Stopwatch.GetTimestamp();
    // outcome: confirmed, unknown, failed or unconfirmed. Only unconfirmed leaves the clock running, because the message
    // can still be confirmed later; any other outcome ends it, so each send reports once.
    private void Report(OutgoingMessage item, string outcome, string? via = null)
    {
        long at;
        if (outcome == "unconfirmed" ? !started.TryGetValue(item.LocalId, out at) : !started.Remove(item.LocalId, out at)) return;
        var service = ServiceScopes.Name(item.ChatId)?.ToLowerInvariant().Replace(' ', '_') ?? "none";
        Timed?.Invoke(this, $"send outcome={outcome} ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(at).TotalMilliseconds}" +
            $"{(via is null ? "" : " via=" + via)} service={service}");
    }
    public IReadOnlyList<OutgoingMessage> ForChat(string chatId) => messages.Values.Where(m => m.ChatId == chatId).OrderBy(m => m.CreatedAt).ToArray();
    public bool HasUnsettled => messages.Count > 0;
    // Sends handed to the provider whose answer has not come back: what a quit waits for before it lets the connection go.
    public int SendingCount => messages.Values.Count(m => m.State == OutgoingState.Sending);
    // Sends whose outcome is still open (sending, pending, unconfirmed or unknown); a rejected send is settled and restorable.
    public IReadOnlyList<OutgoingMessage> Unsettled => messages.Values.Where(m => m.State != OutgoingState.Rejected).OrderBy(m => m.CreatedAt).ToArray();

    public Task SendAsync(string chatId, string text, object? holdFor = null, Func<Task<bool>>? holdEnding = null, string? localId = null) =>
        SendOperationAsync(chatId, text, ct => sender.SendTextAsync(chatId, text, ct), true, holdFor: holdFor, localId: localId, holdEnding: holdEnding);

    // Undo send. A send made with holdFor (the composer that made it) first waits here for Hold, on this PC only: until it
    // ends nothing has reached the provider, so Undo takes it back whole and hands it to that composer (Undone). When the
    // wait ends it is sent as any other, once. Quitting takes each wait back as Undo does (TakeHeld) rather than sending it,
    // and the words go to their conversation's saved draft (HeldSends): the wait is there to take a message back, and
    // quitting inside it is the last moment anyone could. Zero, the default, sends at once.
    public TimeSpan Hold { get; set; }
    private static readonly TimeSpan HoldEndingLimit = TimeSpan.FromSeconds(2);
    private sealed record Holding(CancellationTokenSource Undo, object Owner);
    private readonly Dictionary<string, Holding> holds = [];
    public sealed record UndoneSend(OutgoingMessage Message, object Owner);
    public event EventHandler<UndoneSend>? Undone;
    // Still in its wait. A hold stays listed while the send it let go is under way, so the state is what says so.
    public bool IsHeld(string localId) =>
        holds.ContainsKey(localId) && messages.TryGetValue(localId, out var item) && item.State == OutgoingState.Held;
    public bool IsHolding => holds.Keys.Any(IsHeld);

    /// <summary>Takes back a send still waiting to go. False once it has gone to the provider, or was never held.</summary>
    public bool TryUndo(string localId)
    {
        // Held, not just listed: a send already let go stays in holds until it settles, and must not be taken back then.
        if (!IsHeld(localId) || !holds.TryGetValue(localId, out var holding)) return false;
        var item = messages[localId];
        if (!End(localId, SendEnd.Undone)) return false;
        holding.Undo.Cancel();
        Undone?.Invoke(this, new(item, holding.Owner));
        return true;
    }

    /// <summary>
    /// Takes back every send still waiting to go, for quitting: each wait ends as Undo's does and nothing reaches the
    /// provider. Raises nothing but the sends' own ends; the caller puts the words back (HeldSends). Oldest first, so words
    /// that go back to the same conversation keep the order they were written in.
    /// </summary>
    public IReadOnlyList<UndoneSend> TakeHeld()
    {
        var taken = new List<UndoneSend>();
        foreach (var (localId, holding) in holds.ToArray())
        {
            if (!IsHeld(localId)) continue;
            var item = messages[localId];
            if (!End(localId, SendEnd.Undone)) continue;
            holding.Undo.Cancel();
            taken.Add(new(item, holding.Owner));
        }
        return [.. taken.OrderBy(undone => undone.Message.CreatedAt)];
    }

    /// <summary>
    /// Starts sending a text and returns its local id at once, for a caller that follows the send through
    /// <see cref="ItemChanged"/> and <see cref="Find"/> rather than awaiting it. The same operation as the composer's:
    /// one submission, never retried, confirmed by lookups only, and restorable if it is refused. Throws before anything
    /// is submitted when too many sends are still unsettled.
    /// </summary>
    public string Submit(string chatId, string text)
    {
        var version = generation;
        var item = Add(chatId, text, canRestoreText: true, replyToId: null, attachments: null);
        // The operation settles every outcome itself, including failures, so nothing is left to observe here.
        _ = RunAsync(item, version, ct => sender.SendTextAsync(chatId, text, ct), waitForConfirmation: true);
        return item.LocalId;
    }

    /// <summary>
    /// <see cref="Submit(string, string)"/> for a quoted reply: the same single submission through
    /// <paramref name="submit"/> (the provider's reply operation, as the composer's reply uses), followed the same way.
    /// </summary>
    public string SubmitReply(string chatId, string text, string replyToId, Func<CancellationToken, Task<SendReceipt>> submit)
    {
        var version = generation;
        var item = Add(chatId, text, canRestoreText: true, replyToId: replyToId, attachments: null);
        _ = RunAsync(item, version, submit, waitForConfirmation: true);
        return item.LocalId;
    }

    /// <summary>
    /// One send through <paramref name="submit"/>, followed as every send is. Returns the send as the operation left it (refused, uncertain, pending or still
    /// sending), or null once nothing of it is held: confirmed, undone, or cleared by an account change. Throws <see cref="OutboxRefusedException"/> when the outbox refused to hold it, before anything of it was placed.
    /// </summary>
    public async Task<OutgoingMessage?> SendOperationAsync(string chatId, string text, Func<CancellationToken, Task<SendReceipt>> submit, bool canRestoreText = false,
        string? replyToId = null, bool waitForConfirmation = true, IReadOnlyList<MessageAttachment>? attachments = null, object? holdFor = null,
        // Send later hands over the id its scheduled row already has, so the row the conversation shows stays the same row
        // as it starts sending, and a send it began before a crash is known by the same id (ScheduledSends).
        string? localId = null,
        // Undo send: asked as the wait ends and before the provider is, for the composer to take the words out of the saved draft they waited in. False, or no
        // answer in time, and the send doesn't go, refused as any other is, with its banner and Restore: a sent message left in its draft could be sent again by someone who took it for unsent.
        Func<Task<bool>>? holdEnding = null,
        // False for a send another engine follows by its id (Send later's), which a Retry from the row would send behind its back.
        bool retryable = true)
    {
        var version = generation;
        var hold = holdFor is not null && Hold > TimeSpan.Zero ? Hold : TimeSpan.Zero;
        var item = Add(chatId, text, canRestoreText, replyToId, attachments, hold > TimeSpan.Zero ? OutgoingState.Held : OutgoingState.Sending, localId);
        if (hold > TimeSpan.Zero)
        {
            var holding = new Holding(new(), holdFor!);
            holds[item.LocalId] = holding;
            try
            {
                using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(holding.Undo.Token, lifetime.Token))
                    // WhenAny, so a wait that was ended (Undo, quitting, signing out) returns here rather than throwing.
                    await Task.WhenAny(Task.Delay(hold, waiting.Token));
                // Undone (by Undo or by quitting), or the outbox is ending: nothing reaches the provider.
                if (holding.Undo.IsCancellationRequested || version != generation || lifetime.IsCancellationRequested || !messages.ContainsKey(item.LocalId)) return Left(item.LocalId, version);
                if (holdEnding is not null)
                {
                    bool ended;
                    try { ended = await holdEnding().WaitAsync(HoldEndingLimit); }
                    catch (Exception) { ended = false; }
                    // Undo or quitting may have come while that was written.
                    if (holding.Undo.IsCancellationRequested || version != generation || lifetime.IsCancellationRequested || !messages.ContainsKey(item.LocalId)) return Left(item.LocalId, version);
                    if (!ended)
                    {
                        Move(item.LocalId, held => held with { State = OutgoingState.Rejected, Explanation = "The message wasn't sent. Message Link couldn't update its saved draft." });
                        return Left(item.LocalId, version);
                    }
                }
                Restart(item.LocalId);
                if (Move(item.LocalId, held => held with { State = OutgoingState.Sending }) is not { } going) return Left(item.LocalId, version);
                await RunAsync(going, version, submit, waitForConfirmation, retryable: retryable);
            }
            finally { holds.Remove(item.LocalId); holding.Undo.Dispose(); }
            return Left(item.LocalId, version);
        }
        await RunAsync(item, version, submit, waitForConfirmation, retryable: retryable);
        return Left(item.LocalId, version);
    }
    // Of this generation only: after an account change the id may name a send made since (Send later reuses its own).
    private OutgoingMessage? Left(string localId, int version) => version == generation ? messages.GetValueOrDefault(localId) : null;

    /// <summary>
    /// Sends chosen photos one at a time, for a provider with no album operation, with every photo drawn the moment Send
    /// is pressed: each is a pending send of its own from the start, in order, and each is then submitted once, never
    /// retried, and confirmed in place. Drawn one by one as each went, the strip would empty a photo at a time and the
    /// photos arrive as a procession. submit returns null to stop before a photo without submitting it.
    /// After a failure the failed photo stays as its send (refused, with Retry on its row, or uncertain) and leaves the
    /// draft either way; the photos after it, never attempted, are withdrawn, and the caller keeps them in its draft.
    /// </summary>
    public async Task<PhotoSetOutcome> SendEachAsync(string chatId, string text, IReadOnlyList<MessageAttachment> attachments,
        Func<int, CancellationToken, Task<SendReceipt?>> submit,
        // What Retry sends for one photo, holding that photo alone; without it, submit is kept, with whatever it holds.
        Func<int, Func<CancellationToken, Task<SendReceipt>>>? resendOf = null)
    {
        if (attachments.Count == 0) throw new ArgumentException("Nothing to send.", nameof(attachments));
        if (messages.Count + attachments.Count > 100) throw new OutboxRefusedException("Review pending sends before sending more messages.");
        var version = generation;
        // Added together and announced once, so the conversation draws every photo in one pass.
        var items = attachments.Select(attachment => Place(chatId, text, canRestoreText: false, replyToId: null, [attachment])).ToArray();
        // Retry sends that one photo again. Null from submit is the caller stopping the set (its account changed), which for one photo
        // alone is a refusal: nothing went.
        for (var each = 0; each < items.Length; each++)
            resends[items[each].LocalId] = new(resendOf?.Invoke(each) ?? Resubmit(submit, each), false);
        static Func<CancellationToken, Task<SendReceipt>> Resubmit(Func<int, CancellationToken, Task<SendReceipt?>> submit, int at) =>
            async ct => await submit(at, ct) ?? throw new SendException(false, $"The account changed, so the photo wasn't sent.");
        Changed?.Invoke(this, chatId);
        foreach (var item in items) ItemChanged?.Invoke(this, item.LocalId);
        for (var index = 0; index < items.Length; index++)
        {
            var localId = items[index].LocalId;
            SendAnswer answer;
            try
            {
                var receipt = await Named(items[index], () => submit(index, lifetime.Token));
                // Cleared meanwhile (an account change): a photo handed over may have gone, so it leaves the draft.
                if (version != generation || !messages.ContainsKey(localId)) return new(receipt is null ? index : index + 1, null);
                if (receipt is null) { Withdraw(index); return new(index, null); }
                answer = SendAnswer.Of(chatId, receipt, single: true);
            }
            catch (Exception ex)
            {
                if (version != generation || !messages.ContainsKey(localId)) return new(index + 1, null);
                answer = SendAnswer.Of(ex);
            }
            if (answer.Kind is SendAnswerKind.Refused or SendAnswerKind.Unknown)
            {
                var unknown = answer.Kind == SendAnswerKind.Unknown;
                Report(messages[localId], unknown ? "unknown" : "failed");
                var explanation = answer.Explanation ?? "The photo wasn't sent. Check your connection and try again.";
                if (!unknown) NoteRefused(localId, messages[localId].OperationId);
                Move(localId, photo => photo with { State = unknown ? OutgoingState.Unknown : OutgoingState.Rejected, Explanation = explanation,
                    OperationId = unknown ? answer.OperationId : null });
                // The server's answer may have come before the send was marked unknown: what it said is this photo's outcome. A
                // definite refusal stays on its row with Retry; a definite send goes on to the
                // next photo (its confirmation already started), as a receipt would have. The verdict is taken from what was
                // applied, not looked up afterwards: a lookup that answers at once confirms the photo and removes it before it
                // could be read back.
                var settled = SettleEarly(localId) ?? messages.GetValueOrDefault(localId);
                if (settled?.State == OutgoingState.Pending) continue;
                var refused = settled?.State == OutgoingState.Rejected;
                Withdraw(index + 1);
                return new(index + 1, refused ? OutgoingState.Rejected : OutgoingState.Unknown, refused ? settled!.Explanation : explanation);
            }
            Accept(localId, answer);
            _ = ConfirmAsync(localId, version, lifetime.Token);
        }
        return new(items.Length, null);

        void Withdraw(int from)
        {
            for (var index = from; index < items.Length; index++) End(items[index].LocalId, SendEnd.Withheld);
        }
    }

    // Accepted, with the receipt's ids when it gave readable ones: the name given before sending is dropped, and Retry with it.
    private OutgoingMessage? Accept(string localId, SendAnswer answer)
    {
        var receipt = answer.Receipt;
        var accepted = Move(localId, item => item with { State = OutgoingState.Pending, PendingId = receipt?.PendingMessageId, OperationId = null, Explanation = null,
            PendingMessageIds = receipt?.PendingMessageIds?.ToArray() });
        if (accepted is not null)
        {
            resends.Remove(localId);
            acceptedAt[localId] = System.Diagnostics.Stopwatch.GetTimestamp();
            if (receipt is null) Timed?.Invoke(this, "send accepted receipt=none");
        }
        return accepted;
    }

    /// <summary>
    /// A text drawn now and submitted only when ready says so: the words written with photos that go one at a time. It
    /// leaves the composer and shows under the photos at once, and still reaches the other person after them. When ready
    /// says no (a photo before it was not sent) it is not sent and is withdrawn here, for the caller to give back.
    /// </summary>
    public string SendWhenReady(string chatId, string text, Task<bool> ready) => SendWhenReady(chatId, text, ready, out _);
    private string SendWhenReady(string chatId, string text, Task<bool> ready, out Task<bool> accepted)
    {
        var version = generation;
        var item = Add(chatId, text, canRestoreText: true, replyToId: null, attachments: null);
        // Retry sends the words alone: what they waited for is behind them by then.
        resends[item.LocalId] = new(ct => sender.SendTextAsync(chatId, text, ct), true);
        // Watched before it can start: with ready already true and a service that answers at once, it could be accepted,
        // confirmed and gone before a watch begun afterwards, which would then call it not accepted.
        accepted = AcceptedAsync(item.LocalId);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queued[item.LocalId] = taken;
        _ = RunAsync(item, version, async ct =>
        {
            try
            {
                await Task.WhenAny(ready, taken.Task).WaitAsync(ct);
                // Taken back for quitting (TakeQueued), or nothing before it was accepted: it is not sent.
                if (taken.Task.IsCompleted || !queued.Remove(item.LocalId) || !await ready) throw new WithheldException();
            }
            finally { queued.Remove(item.LocalId); }
            Restart(item.LocalId);
            return await sender.SendTextAsync(chatId, text, ct);
        }, waitForConfirmation: true, withheld: () => End(item.LocalId, SendEnd.Withheld));
        return item.LocalId;
    }
    private sealed class WithheldException : Exception;
    // Words still waiting for what goes before them (SendWhenReady), by local id, until they are let go to the provider.
    private readonly Dictionary<string, TaskCompletionSource> queued = [];

    /// <summary>
    /// Takes back, for quitting, every text still waiting for the photos before it (<see cref="SendWhenReady"/>,
    /// <see cref="SendAfter"/>): none of it has reached the provider, and otherwise the end of a Windows session during an
    /// upload would leave those words in neither the conversation nor the draft. Raises nothing but the sends' own ends;
    /// the caller puts the words back (HeldSends). Oldest first. Synchronous, so nothing can let one go meanwhile.
    /// </summary>
    public IReadOnlyList<UndoneSend> TakeQueued()
    {
        var back = new List<UndoneSend>();
        foreach (var (localId, taken) in queued.ToArray())
        {
            queued.Remove(localId);
            taken.TrySetResult();
            if (!messages.TryGetValue(localId, out var item) || !End(localId, SendEnd.Undone)) continue;
            back.Add(new(item, taken));
        }
        return [.. back.OrderBy(undone => undone.Message.CreatedAt)];
    }

    /// <summary>
    /// Words written while photos upload (Enter during the upload): drawn now, and submitted through
    /// <see cref="SendWhenReady"/> only once <paramref name="after"/> says everything before them was accepted. Returns
    /// the words' own acceptance too, which is what words queued behind them wait for, so several keep their order and
    /// none can overtake a photo or other words that failed.
    /// </summary>
    public (string LocalId, Task<bool> Accepted) SendAfter(string chatId, string text, Task<bool> after)
    {
        var localId = SendWhenReady(chatId, text, after, out var accepted);
        return (localId, accepted);
    }

    /// <summary>
    /// True once the send is accepted (pending or not confirmed yet) or has gone; false when it ends otherwise: refused,
    /// uncertain, withheld, taken back or cleared. Asked about one no longer here and not remembered it says false, which
    /// is the safe answer for anything waiting on it; <see cref="SendAfter"/> asks before its send can start, so it never
    /// misses the outcome.
    /// </summary>
    public Task<bool> AcceptedAsync(string localId)
    {
        if (Verdict(localId) is { } known) return Task.FromResult(known);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Watch(object? sender, string id)
        {
            if (id != localId || Verdict(localId) is not { } settled) return;
            ItemChanged -= Watch;
            answer.TrySetResult(settled);
        }
        ItemChanged += Watch;
        return answer.Task;

        bool? Verdict(string id) => messages.GetValueOrDefault(id) switch
        {
            null => EndOf(id) == SendEnd.Confirmed,
            { State: OutgoingState.Pending or OutgoingState.Unconfirmed } => true,
            { State: OutgoingState.Rejected or OutgoingState.Unknown } => false,
            _ => null,
        };
    }


    private OutgoingMessage Add(string chatId, string text, bool canRestoreText, string? replyToId, IReadOnlyList<MessageAttachment>? attachments,
        OutgoingState state = OutgoingState.Sending, string? localId = null)
    {
        if (messages.Count >= 100) throw new OutboxRefusedException("Review pending sends before sending more messages.");
        // One send per id, ever: a second hand-over of the same one is refused before anything is submitted.
        if (localId is not null && (!localId.StartsWith("local:", StringComparison.Ordinal) || messages.ContainsKey(localId)))
            throw new OutboxRefusedException("This message is already being sent.");
        var item = Place(chatId, text, canRestoreText, replyToId, attachments, state, localId);
        Notify(chatId, item.LocalId);
        return item;
    }
    // Sends are drawn in the order they were made. Several made in one turn could share a clock reading and then sort by
    // their random ids instead, so each is given a time after the one before.
    private DateTimeOffset lastCreated;
    private DateTimeOffset NextCreated()
    {
        var now = DateTimeOffset.UtcNow;
        return lastCreated = now > lastCreated ? now : lastCreated.AddTicks(1);
    }
    private OutgoingMessage Place(string chatId, string text, bool canRestoreText, string? replyToId, IReadOnlyList<MessageAttachment>? attachments,
        OutgoingState state = OutgoingState.Sending, string? localId = null)
    {
        // Listening starts with the first send, there being nothing to hear about before it (a primary constructor has no body to do it in).
        if (outcomes is not null && !listening) { listening = true; outcomes.Reconciled += OperationReconciled; }
        var created = NextCreated();
        // Named now, before anything is sent: the record kept for the next launch (InterruptedSends) then holds the name of a send that was in flight when the
        // app was killed, and the host's journal can say what became of it. A port that runs in this process never looks at it.
        var item = new OutgoingMessage(localId ?? "local:" + Guid.NewGuid().ToString("N"), chatId, text, created, state,
            CanRestoreText: canRestoreText, ReplyToId: replyToId, Attachments: attachments, OperationId: NewName());
        messages.Add(item.LocalId, item);
        Restart(item.LocalId);
        return item;
    }

    // Makes the one submission under the send's own name (PlannedOperation), so the server's journal knows the send by the name already kept for the next
    // launch. The plan is open only while the call is made: a proxy takes the name when it builds its request, and a second mutation made by the same call
    // gets one of its own.
    private static Task<T> Named<T>(OutgoingMessage item, Func<Task<T>> call)
    {
        using (PlannedOperation.Begin(item.OperationId)) return call();
    }

    // The one body behind SendOperationAsync and Submit: a single submission, then lookups. Never a second submit.
    private async Task RunAsync(OutgoingMessage item, int version, Func<CancellationToken, Task<SendReceipt>> submit, bool waitForConfirmation,
        Func<bool>? withheld = null, bool retryable = true)
    {
        var chatId = item.ChatId;
        if (retryable) resends.TryAdd(item.LocalId, new(submit, waitForConfirmation));
        SendAnswer answer;
        try
        {
            var receipt = await Named(item, () => submit(lifetime.Token));
            answer = SendAnswer.Of(chatId, receipt);
        }
        catch (WithheldException) { if (version == generation) withheld?.Invoke(); return; }
        catch (Exception ex) { answer = SendAnswer.Of(ex); }
        // Settled meanwhile (its copy came first, or the account changed): nothing of the answer is left to apply.
        if (version != generation || !messages.TryGetValue(item.LocalId, out var now) || now.State != OutgoingState.Sending) return;
        if (answer.Kind is SendAnswerKind.Refused or SendAnswerKind.Unknown)
        {
            var unknown = answer.Kind == SendAnswerKind.Unknown;
            Report(now, unknown ? "unknown" : "failed");
            if (!unknown) NoteRefused(item.LocalId, now.OperationId);
            Move(item.LocalId, sent => sent with { State = unknown ? OutgoingState.Unknown : OutgoingState.Rejected,
                Explanation = answer.Explanation ?? "The message wasn't sent. Check your connection and try again.",
                OperationId = unknown ? answer.OperationId : null });
            SettleEarly(item.LocalId);
            return;
        }
        if (Accept(item.LocalId, answer) is not { PendingId: not null }) { _ = FollowUpAsync(item.LocalId, version, lifetime.Token); return; }
        if (!waitForConfirmation)
        {
            _ = ConfirmAsync(item.LocalId, version, lifetime.Token);
            return;
        }
        try
        {
            // The HTTP receipt may follow the realtime event; lookup is the authoritative correlation.
            for (var attempt = 0; attempt < 4 && messages.ContainsKey(item.LocalId); attempt++)
            {
                if (attempt > 0) await Task.Delay(step * attempt, lifetime.Token);
                if (version != generation) return;
                await ResolveOneAsync(item.LocalId, version, lifetime.Token);
            }
        }
        // A lookup failure after an accepted receipt is still pending, not a failed send.
        catch (Exception) { }
        _ = FollowUpAsync(item.LocalId, version, lifetime.Token);
    }

    // ---- What the server says became of a send whose answer was lost ----
    //
    // Never a second send: an answer only changes what is shown for the send that was already made. Done is accepted (with the
    // receipt a normal answer would have, then pending and confirmed by the same lookups, or with none, then known by its copy);
    // failed makes it a refused send, which the composer can give back; unknown changes nothing.
    private bool listening;
    // Answers that came before the send they are for was marked unknown (the reader runs ahead of the caller's continuation).
    private readonly Dictionary<string, OperationOutcome> early = [];

    private void OperationReconciled(object? source, OperationOutcome outcome)
    {
        // Always on the dispatcher, where the sends are settled (SettleEarly) and every other change to messages is made: an answer
        // that lands in early is then either seen by SettleEarly, which runs after it, or it finds the send already unknown.
        _ = applyOn!.InvokeAsync(() => { ApplyOutcome(outcome); return Task.CompletedTask; });
    }

    // Returns the send as the answer left it (refused or pending), or null when no answer applied.
    private OutgoingMessage? SettleEarly(string localId)
        => messages.TryGetValue(localId, out var item) && item.OperationId is { } id && early.Remove(id, out var outcome) ? ApplyOutcome(outcome) : null;

    private OutgoingMessage? ApplyOutcome(OperationOutcome outcome)
    {
        if (outcome.Verdict == OperationVerdict.Unknown) return null;
        var item = messages.Values.FirstOrDefault(m => m.OperationId == outcome.OperationId);
        // Not this outbox's, or not yet marked unknown: kept briefly for the second. A send carries its planned name from the moment it is
        // placed, so one whose answer came first is found still sending, not missing; SettleEarly takes it once the send is marked unknown.
        if (item is null || item.State is OutgoingState.Sending or OutgoingState.Held)
        {
            if (early.Count >= 64) early.Clear();
            early[outcome.OperationId] = outcome;
            return null;
        }
        if (item.State != OutgoingState.Unknown) return null;
        // Failed is the server saying it was not done, and an item here is only ever a message send, reply or attachment send (its
        // OperationId comes from their SendException). Directory and group operations, some of whose refusals say the thing was done, are
        // never in the outbox; SendExceptionSentenceChecks keeps those sentences out of the send paths.
        var answer = SendAnswer.Of(item.ChatId, outcome);
        if (answer.Kind == SendAnswerKind.Refused)
        {
            NoteRefused(item.LocalId, item.OperationId);
            return Move(item.LocalId, unknown => unknown with { State = OutgoingState.Rejected, OperationId = null,
                Explanation = answer.Explanation ?? "The message wasn't sent. Check your connection and try again." });
        }
        if (answer.Kind == SendAnswerKind.Unknown || Accept(item.LocalId, answer) is not { } pending) return null;
        if (pending.PendingId is null) _ = FollowUpAsync(item.LocalId, generation, lifetime.Token);
        else _ = ConfirmAsync(item.LocalId, generation, lifetime.Token);
        return pending;
    }

    private async Task ConfirmAsync(string id, int version, CancellationToken token)
    {
        try
        {
            for (var attempt = 0; attempt < 4 && version == generation && messages.ContainsKey(id); attempt++)
            {
                if (attempt > 0) await Task.Delay(step * attempt, token);
                if (version != generation) return;
                await ResolveOneAsync(id, version, token);
            }
        }
        catch (OperationCanceledException) { return; }
        // The accepted operation stays pending for realtime/manual reconciliation. Never resend it.
        catch { }
        _ = FollowUpAsync(id, version, token);
    }

    // Lookups only. Realtime reconciliation, its copy and Check again can still settle the message at any time.
    private async Task FollowUpAsync(string localId, int version, CancellationToken token)
    {
        var since = acceptedAt.TryGetValue(localId, out var at) ? at : System.Diagnostics.Stopwatch.GetTimestamp();
        var delays = followUpDelays ?? DefaultFollowUps;
        for (var each = 0; each < delays.Count; each++)
        {
            if (version != generation || !messages.ContainsKey(localId)) return;
            try
            {
                // Each lookup this long after the receipt, so the quick ones before it do not push the last one later.
                var wait = delays[each] - System.Diagnostics.Stopwatch.GetElapsedTime(since);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
                if (version != generation) return;
                var lookup = ResolveOneAsync(localId, version, token);
                if (each < delays.Count - 1) await lookup;
                else await Task.WhenAny(lookup, Task.Delay(FinalLookupGrace, token));
            }
            catch (OperationCanceledException) { return; }
            catch { /* One failed lookup does not end the later checks. */ }
        }
        if (version != generation || !messages.TryGetValue(localId, out var item) || item.State != OutgoingState.Pending || item.ConfirmedId is not null) return;
        Report(item, "unconfirmed");
        Move(localId, pending => pending with { State = OutgoingState.Unconfirmed });
    }

    public async Task ReconcileAsync(string? chatId = null, CancellationToken cancellationToken = default, IReadOnlyList<RealtimeEvent>? changes = null)
    {
        var version = generation;
        foreach (var item in messages.Values.Where(m => m.PendingId is not null && (chatId is null || m.ChatId == chatId) && (changes is null || changes.Any(change => change.Affects(m.ChatId)))).ToArray())
            await ResolveOneAsync(item.LocalId, version, cancellationToken, "reconcile");
    }

    // via, for the timing line: "lookup" for the checks that follow a receipt, "reconcile" for a realtime batch or Check again.
    private async Task ResolveOneAsync(string localId, int version, CancellationToken token, string via = "lookup")
    {
        if (!messages.TryGetValue(localId, out var item) || item.PendingId is null) return;
        if (sender is IProviderConnectionState connections && !connections.IsConnected(item.ChatId)) return;
        try
        {
            if (item.PendingMessageIds is { Count: > 1 } batchIds)
            {
                var batch = new List<ChatMessage>(batchIds.Count);
                foreach (var id in batchIds)
                {
                    var photo = await sender.ResolveMessageAsync(item.ChatId, id, token);
                    // A receipt names the photo by its own id, or by one its copy carries (Google's transaction id).
                    if (photo.ChatId != item.ChatId || photo.Id != id && photo.PendingId != id || photo.Delivery.SendState == "PENDING" ||
                        batch.Any(member => member.Id == photo.Id)) return;
                    if (!photo.IsDeleted && item.Attachments is { Count: > 1 } && photo.Attachments.Count == 0 &&
                        photo.Delivery.SendState is null or "SUCCESS") return;
                    batch.Add(photo);
                }
                if (version != generation || !messages.TryGetValue(localId, out var album)) return;
                // All members are authoritative before anything changes on screen. The first
                // accepted photo alone must never replace a six-photo optimistic collage. An id learned is not a move.
                var confirmed = messages[localId] = album with { ConfirmedId = batch[^1].Id };
                Report(item, "confirmed", via);
                foreach (var photo in batch) Took(photo, localId);
                BatchResolved?.Invoke(this, new(confirmed, batch));
                End(localId, SendEnd.Confirmed);
                return;
            }
            var resolved = await sender.ResolveMessageAsync(item.ChatId, item.PendingId, token);
            if (version != generation || !messages.ContainsKey(localId)) return;
            if (resolved.ChatId != item.ChatId) return;
            // A native multi-attachment message can also arrive in stages. Keep its local
            // collage until the exact confirmed message has its complete attachment list.
            if (item.Attachments is { Count: > 1 } attachments && resolved.Attachments.Count < attachments.Count &&
                resolved.Delivery.SendState is null or "SUCCESS" or "PENDING") return;
            messages[localId] = messages[localId] with { ConfirmedId = resolved.Id };
            Report(item, "confirmed", via);
            Took(resolved, localId);
            Resolved?.Invoke(this, resolved);
            if (resolved.Delivery.SendState == "PENDING") return;
            // Even a network-rejected message now has an authoritative row and must not retain a duplicate optimistic row.
            End(localId, SendEnd.Confirmed);
        }
        // Any failed lookup is "not yet" for this one message, never sent or failed and never a second send. A helper that has the
        // pairing but not the row answers unknown_message, which arrives as InvalidOperationException (a port in this process) or ProtocolException
        // (a server); letting it out would fail the whole reconcile pass for every other pending message.
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    // ---- A send known by its copy ----
    //
    // A text with no receipt to look it up by, or whose copy does not carry the receipt's id, is known by the account's own message
    // with its words (SendCopies), and that settles it whatever it was doing: on its way, pending, not confirmed yet or uncertain.
    // Albums and files never are: a guess by count, kind, size or time would take another device's for a send that may never have gone.

    /// <summary>How soon after a send is made the rows its conversation holds are noted as held at Send (<see cref="NoteShown"/>): a send
    /// first seen later (made while another conversation showed, or before a window opened) knows none, since its copy may be among them.</summary>
    public static readonly TimeSpan SeenAtSend = TimeSpan.FromSeconds(2);
    // The rows a conversation already held when each send was made (or sent again by Retry, which makes it anew), by the send's local
    // id, with the moment it was made: never taken as its copy.
    private readonly Dictionary<string, (DateTimeOffset At, HashSet<string> Rows)> shownAtSend = new(StringComparer.Ordinal);
    private readonly Queue<string> shownOrder = new();
    // The copies that settled a send, or that a lookup confirmed as one, by copy: never another send's, so a later send of the same
    // words is never taken for it too (one copy per send).
    private readonly Dictionary<string, string> taken = new(StringComparer.Ordinal);
    private readonly Queue<string> takenOrder = new();

    private void Took(ChatMessage copy, string localId)
    {
        var key = MessageIdentity.Key(copy);
        if (taken.TryAdd(key, localId)) PendingRows.Keep(taken, takenOrder, key, 1000);
    }

    /// <summary>
    /// A send has just been made while its conversation showed these rows: none of them is its copy, however alike. Noted once,
    /// the first time the send is seen.
    /// </summary>
    public void NoteShown(OutgoingMessage item, IEnumerable<ChatMessage> shown, DateTimeOffset? now = null)
    {
        if (Knows(item) || (now ?? DateTimeOffset.UtcNow) - item.CreatedAt > SeenAtSend) return;
        shownAtSend[item.LocalId] = (item.CreatedAt, shown.Where(m => m.ChatId == item.ChatId && m.IsOutgoing && m.Text == item.Text).Select(MessageIdentity.Key).ToHashSet(StringComparer.Ordinal));
        PendingRows.Keep(shownAtSend, shownOrder, item.LocalId, 200);
    }

    /// <summary>Whether this send was seen being made (this time: Retry makes it again), so the rows held then are known.</summary>
    public bool Knows(OutgoingMessage item) => shownAtSend.TryGetValue(item.LocalId, out var seen) && seen.At == item.CreatedAt;

    /// <summary>
    /// Messages as they are read now: a conversation's history at each draw, or what mlink's stream brings. A send's own copy among them
    /// settles that send (<see cref="SendEnd.Confirmed"/>, with the copy). One copy per send, oldest send first.
    /// </summary>
    public void TakeCopies(IReadOnlyCollection<ChatMessage> read)
    {
        if (messages.Count == 0 || read.Count == 0) return;
        var chats = read.Select(m => m.ChatId).ToHashSet(StringComparer.Ordinal);
        var open = messages.Values.Where(item => chats.Contains(item.ChatId)).OrderBy(item => item.CreatedAt).ToArray();
        // The ids sends were accepted or confirmed under: their copies are theirs, for the lookups to confirm.
        var claimed = open.SelectMany(item => new[] { item.PendingId, item.ConfirmedId }.OfType<string>().Select(id => MessageIdentity.Key(item.ChatId, id))).ToHashSet(StringComparer.Ordinal);
        // A copy that names a receipt by its pending id (Google's transaction id) is that send's under its own id too: otherwise a
        // second send of the same words could take it before the first one's lookup does.
        foreach (var m in read)
            if (m.PendingId is { } named && claimed.Contains(MessageIdentity.Key(m.ChatId, named))) claimed.Add(MessageIdentity.Key(m));
        HashSet<string>? receipts = null;
        foreach (var item in open)
        {
            // Words still waiting for the photos before them have not been sent: a look-alike is someone else's.
            if (item.Attachments is { Count: > 0 } || item.ConfirmedId is not null || queued.ContainsKey(item.LocalId) ||
                item.State is not (OutgoingState.Sending or OutgoingState.Pending or OutgoingState.Unconfirmed or OutgoingState.Unknown)) continue;
            // Its copy known by the receipt is the lookups' to confirm, in place.
            if (item.PendingId is { } pendingId &&
                (receipts ??= read.SelectMany(m => new[] { m.Id, m.PendingId }.OfType<string>().Select(id => MessageIdentity.Key(m.ChatId, id))).ToHashSet(StringComparer.Ordinal))
                    .Contains(MessageIdentity.Key(item.ChatId, pendingId))) continue;
            var held = shownAtSend.TryGetValue(item.LocalId, out var seen) && seen.At == item.CreatedAt ? seen.Rows : null;
            var copy = read.FirstOrDefault(m => SendCopies.Resembles(item.ChatId, item.Text, item.CreatedAt, m) && !claimed.Contains(MessageIdentity.Key(m)) &&
                held?.Contains(MessageIdentity.Key(m)) != true && !taken.ContainsKey(MessageIdentity.Key(m)));
            if (copy is null) continue;
            claimed.Add(MessageIdentity.Key(copy));
            Took(copy, item.LocalId);
            Report(item, "confirmed", "copy");
            End(item.LocalId, SendEnd.Confirmed, copy);
        }
    }

    public string? TakeRejected(string chatId)
        => TakeRejectedOperation(chatId)?.Text;
    public OutgoingMessage? TakeRejectedOperation(string chatId)
    {
        var item = ForChat(chatId).LastOrDefault(m => m.State == OutgoingState.Rejected && m.CanRestoreText);
        return item is not null && End(item.LocalId, SendEnd.Removed) ? item : null;
    }
    /// <summary>Removes one refused send by its local id, for a caller that keeps its text itself. Anything not refused
    /// stays; returns whether it was removed.</summary>
    public bool DiscardRejected(string localId) => End(localId, SendEnd.Removed);
    /// <summary>
    /// Takes every refused send of the matching conversations out, and ends Retry for any of theirs still open: after Google's
    /// conversations are renumbered, the number a send was made to is someone else's conversation, and Retry would reach them.
    /// Returns how many refused sends went.
    /// </summary>
    public int ForgetRefused(Func<string, bool> chats)
    {
        foreach (var localId in resends.Keys.Where(id => messages.TryGetValue(id, out var open) && chats(open.ChatId)).ToArray()) resends.Remove(localId);
        var refused = messages.Values.Where(m => m.State == OutgoingState.Rejected && chats(m.ChatId)).ToArray();
        foreach (var item in refused) End(item.LocalId, SendEnd.Removed);
        return refused.Length;
    }
    /// <summary>Takes one refused text out of the conversation by its local id, for Edit on its row; null when it is not a refused text.</summary>
    public OutgoingMessage? TakeRejectedText(string localId)
    {
        if (!messages.TryGetValue(localId, out var item) || item.State != OutgoingState.Rejected || !item.CanRestoreText) return null;
        return End(localId, SendEnd.Removed) ? item : null;
    }
    public void Clear()
    {
        generation++; lifetime.Cancel(); lifetime.Dispose(); lifetime = new();
        var removed = messages.Values.ToArray();
        messages.Clear(); started.Clear(); acceptedAt.Clear(); resends.Clear(); refusedAs.Clear(); namedHere.Clear();
        foreach (var item in removed) { endings[item.LocalId] = SendEnd.Cleared; PendingRows.Keep(endings, endingOrder, item.LocalId, 256); }
        foreach (var item in removed) Ended?.Invoke(this, new(item, SendEnd.Cleared));
        Changed?.Invoke(this, "");
        foreach (var item in removed) ItemChanged?.Invoke(this, item.LocalId);
    }
    // Once: a client composition disposes what it made, and the window's container then disposes what its factory returned again.
    private bool disposed;
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (listening && outcomes is not null) outcomes.Reconciled -= OperationReconciled;
        generation++; lifetime.Cancel(); lifetime.Dispose();
    }
}
