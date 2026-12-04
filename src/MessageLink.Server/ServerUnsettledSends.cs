using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// The server's records of sends that may not have gone (<c>refused:</c> rows, one a send, by its operation id), which
/// every client draws: the one writer of them. It records the ordinary sends its journal could not settle and the
/// scheduled sends the schedule let go of, dismisses one for every device, and lets each go a week after it was
/// recorded. A dismissal retires the id in the same commit, and a record is never written for a retired id, so nothing
/// brings back a record the person dismissed (a journal that replays its publication after a crash, a schedule that
/// carries the same send again after a restart).
/// </summary>
internal sealed class ServerUnsettledSends(SharedStateStore store, TimeProvider? time = null, Action<string>? log = null)
{
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(7);
    // Looked at again for expiry when a day has passed, so a server that runs for weeks still lets old records go.
    private static readonly TimeSpan ExpireEvery = TimeSpan.FromDays(1);
    private readonly SharedSpaceView<SharedUnsettledSend> rows = Rows(store);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private long expiredAt = long.MinValue;
    // One write of these at a time: an expiry reads the records and then removes the old ones by id, and a record
    // written between (a send carried again under the same operation id at a restart) would go with them.
    private readonly SemaphoreSlim writing = new(1, 1);

    // The id a dismissal retires, kept as it was first written: the retired table holds only its digest, so ids already
    // retired could not be renamed with the rows (protocol 35), and a different prefix would let a replayed publication
    // bring back a warning the person dismissed.
    internal static string RetirementId(string operationId) => "outbox:" + operationId;

    /// <summary>A send's warning as its row holds it, in System.Text.Json's default spelling, which every client reads
    /// it in (ScheduledServerLink): the support window holds the bytes.</summary>
    internal static byte[] RowValue(SharedUnsettledSend send) => JsonSerializer.SerializeToUtf8Bytes(send);

    /// <summary>The <c>refused:</c> rows, one a send, by its operation id.</summary>
    internal static SharedSpaceView<SharedUnsettledSend> Rows(SharedStateStore store) =>
        store.View<SharedUnsettledSend>(SharedCategories.Refused, send => send is { OperationId.Length: > 0 } ? send.OperationId : null, RowValue);

    /// <summary>
    /// What a server does with these at its start: its journal publishes through this
    /// (<see cref="OperationJournal.UnsettledSendRecorder"/>), what it owes from before is published, and the records
    /// past their week go. Neither is waited for.
    /// </summary>
    public void Serve(OperationJournal journal)
    {
        this.journal = journal;
        journal.UnsettledSendRecorder = RecordAsync;
        _ = journal.PublishUnsettledSendsAsync();
        _ = ExpireIfDueAsync();
    }

    /// <summary>An ordinary send the journal could not settle. The journal's publisher. Its words are never written; an
    /// uncertain text send's, handed over from this run, wait in memory for its copy (<see cref="Watch"/>).</summary>
    public async Task RecordAsync(UnsettledSendOperation operation)
    {
        var kept = await RecordAsync(new SharedUnsettledSend(operation.OperationId, operation.ChatId, null,
            operation.OutcomeUnknown ? UnsettledStates.Unknown : UnsettledStates.Failed, operation.Started, RecordedAt: clock.GetUtcNow())).ConfigureAwait(false);
        if (kept && operation is { OutcomeUnknown: true, Text.Length: > 0 }) Await(new(operation.OperationId, operation.ChatId, operation.Text, operation.Started));
    }

    /// <summary>
    /// Keeps the record, pinning the space's key as any first row does. Throws when it could not be kept: nothing may
    /// go on as if it had been. One the person dismissed already is done, and nothing is written: false.
    /// </summary>
    public async Task<bool> RecordAsync(SharedUnsettledSend send)
    {
        await ExpireIfDueAsync().ConfigureAwait(false);
        await writing.WaitAsync().ConfigureAwait(false);
        try
        {
            var filed = await rows.FiledAsync().ConfigureAwait(false) ?? throw new IOException("There is no key to file the send under.");
            await filed.WriteAsync([(send.OperationId, send)], pin: true, makes: [RetirementId(send.OperationId)]).ConfigureAwait(false);
            return true;
        }
        catch (RetiredIdException) { log?.Invoke("unsettled record outcome=dismissed_before"); return false; }
        finally { writing.Release(); }
    }

    /// <summary>Removes the record for every device and retires its id, also when it is not written yet (a client
    /// settles a refusal before the journal publishes it).</summary>
    public async Task DismissAsync(string operationId)
    {
        lock (awaiting) awaiting.Remove(operationId);
        await writing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await rows.FiledAsync().ConfigureAwait(false) is not { } filed) return;
            await filed.WriteAsync([(operationId, null)], retire: [RetirementId(operationId)]).ConfigureAwait(false);
        }
        finally { writing.Release(); }
    }

    // ---- An uncertain text send settled by its copy ----
    //
    // The owner decided (2026-12-03) that a copy matching an uncertain send settles it on every device. The record goes
    // when the account's own message with the send's words reaches this server's history (SendCopies), wherever it was
    // sent from, so no device has to be open. The words are this run's only: a send recorded before a restart, an album or
    // a file is never matched, and stays until the person dismisses it or its week ends.

    private sealed record Awaited(string OperationId, string ChatId, string Text, DateTimeOffset Started);
    // By operation id. Few at a time: each is a send whose service did not answer.
    private readonly Dictionary<string, Awaited> awaiting = new(StringComparer.Ordinal);
    private const int AwaitedLimit = 64;
    // The copies that settled a send already, so two sends of the same words take one copy each.
    private readonly Queue<string> taken = new();
    private EventLog? events;
    private OperationJournal? journal;
    private IHistoryWindowReader? history;
    private bool following;

    /// <summary>The server's event log and whole history, where the copies arrive: without them nothing is settled by its
    /// copy. Set before <see cref="Serve"/>.</summary>
    public void Watch(EventLog events, IHistoryWindowReader history) { this.events = events; this.history = history; }

    private void Await(Awaited send)
    {
        if (events is null || history is null) return;
        EventSubscription? subscription = null;
        lock (awaiting)
        {
            if (awaiting.Count >= AwaitedLimit) awaiting.Remove(awaiting.Values.MinBy(oldest => oldest.Started)!.OperationId);
            awaiting[send.OperationId] = send;
            // Followed only while a send waits: subscribed before the history is read below, so a copy written between
            // the two is in one or the other.
            if (!following) { following = true; subscription = events.Subscribe(); }
        }
        if (subscription is not null) _ = FollowAsync(subscription);
        _ = HeldAsync(send.ChatId);
    }

    private async Task FollowAsync(EventSubscription subscription)
    {
        using var _ = subscription;
        try
        {
            while (await subscription.ReadAsync().ConfigureAwait(false) is { } item)
            {
                if (item.History is { Truncated: false, Reset: false } change) await SettleAsync(change.ChatId, change.Messages).ConfigureAwait(false);
                // A change too large to carry, or a gap the log announces: what the history holds is read instead.
                else if (item.History is { } large) await HeldAsync(large.ChatId).ConfigureAwait(false);
                else if (item.IsResync) foreach (var chatId in Chats()) await HeldAsync(chatId).ConfigureAwait(false);
                lock (awaiting) if (awaiting.Count == 0) { following = false; return; }
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException) { log?.Invoke($"unsettled copy watch failed error={failure.GetType().Name}"); }
        lock (awaiting) following = false;
    }

    private string[] Chats() { lock (awaiting) return [.. awaiting.Values.Select(send => send.ChatId).Distinct(StringComparer.Ordinal)]; }

    private async Task HeldAsync(string chatId)
    {
        Awaited[] sends;
        lock (awaiting) sends = [.. awaiting.Values.Where(send => send.ChatId == chatId)];
        if (sends.Length == 0 || history is null) return;
        try
        {
            var from = sends.Min(send => send.Started) - SendCopies.Before - TimeSpan.FromTicks(1);
            if (await history.ReadHeldAsync(chatId, from, WholeHistoryLimits.MaxPage).ConfigureAwait(false) is { } held)
                await SettleAsync(chatId, held.Messages).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException) { log?.Invoke($"unsettled copy read failed error={failure.GetType().Name}"); }
    }

    // Oldest send first, each taking the first copy not taken already.
    private async Task SettleAsync(string chatId, IReadOnlyList<ChatMessage> messages)
    {
        var settled = new List<(Awaited Send, ChatMessage Copy)>();
        lock (awaiting)
        {
            foreach (var send in awaiting.Values.Where(send => send.ChatId == chatId).OrderBy(send => send.Started).ToArray())
            {
                if (messages.FirstOrDefault(copy => SendCopies.Resembles(send.ChatId, send.Text, send.Started, copy) && !taken.Contains(MessageIdentity.Key(copy))) is not { } copy) continue;
                taken.Enqueue(MessageIdentity.Key(copy));
                while (taken.Count > AwaitedLimit * 4) taken.Dequeue();
                awaiting.Remove(send.OperationId);
                settled.Add((send, copy));
            }
        }
        foreach (var (send, copy) in settled)
        {
            try
            {
                // The journal first: a device that asks after the send is then told it went, with the copy to look up.
                journal?.SettleByCopy(send.OperationId, new SendReceipt(send.ChatId, copy.Id));
                await DismissAsync(send.OperationId).ConfigureAwait(false);
                log?.Invoke("unsettled record outcome=settled_by_copy");
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                // Waits again for its copy, so the next change to the conversation tries once more.
                lock (awaiting)
                {
                    awaiting.TryAdd(send.OperationId, send);
                    var kept = taken.Where(key => key != MessageIdentity.Key(copy)).ToArray();
                    taken.Clear();
                    foreach (var key in kept) taken.Enqueue(key);
                }
                log?.Invoke($"unsettled settle failed error={failure.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// Removes the records recorded more than <see cref="Kept"/> ago: a week is long enough to have seen one. Run at
    /// the server's start and, through every record, once a day after; a failure is logged and tried again at the next
    /// record.
    /// </summary>
    public async Task ExpireIfDueAsync()
    {
        var now = clock.GetUtcNow();
        var last = Interlocked.Read(ref expiredAt);
        if (last != long.MinValue && now.ToUnixTimeMilliseconds() - last < (long)ExpireEvery.TotalMilliseconds) return;
        await writing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await rows.FiledAsync().ConfigureAwait(false) is not { } filed) return;
            var old = (await filed.RowsAsync().ConfigureAwait(false)).Where(row => (row.Value.RecordedAt ?? row.Value.CreatedAt) < now - Kept)
                .Select(row => (row.Id, (SharedUnsettledSend?)null)).ToList();
            for (var at = 0; at < old.Count; at += SharedLimits.PutWrites)
                await filed.WriteAsync(old.Skip(at).Take(SharedLimits.PutWrites).ToArray()).ConfigureAwait(false);
            lock (awaiting) foreach (var (id, _) in old) awaiting.Remove(id);
            Interlocked.Exchange(ref expiredAt, now.ToUnixTimeMilliseconds());
            if (old.Count > 0) log?.Invoke($"unsettled expired n={old.Count}");
        }
        catch (Exception failure) when (failure is not OperationCanceledException) { log?.Invoke($"unsettled expire failed error={failure.GetType().Name}"); }
        finally { writing.Release(); }
    }
}
