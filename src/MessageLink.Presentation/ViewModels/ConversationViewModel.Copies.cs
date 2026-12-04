using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

// The history drawn from a server's client's thread copies (IThreadCopies), which follow the server's whole history by
// revision: what is drawn is what they hold, a merge's members each at its own revision, and nothing is joined or patched
// here. Without them (the sample conversations, the probes, the checks) it is drawn from the reader's pages.
public sealed partial class ConversationViewModel
{
    // What this view drew, held for reopening at once when there are no thread copies to draw from.
    private void Hold(HistorySnapshot snapshot) { if (copies is null) cache.Put(snapshot); }

    // ---- A copy that changes after its read ----

    // A change can reach a copy after the read its batch made (the server answered that read before its own read of the
    // service was done): the view draws the copies again when one it draws takes a change. Only with the thread this view
    // was made on to draw from, which the window has and the checks do not.
    private readonly SynchronizationContext? drawing = SynchronizationContext.Current;
    private bool listening, redrawOwed;
    private int redrawQueued;
    // The conversations whose copies the history is drawn from now, read off the drawing thread.
    private string[] watched = [];

    private void ListenToCopies()
    {
        if (listening || copies is null || drawing is null) return;
        listening = true;
        copies.Changed += CopyChanged;
    }

    private void StopListening() { if (listening) copies!.Changed -= CopyChanged; listening = false; }

    // On the drawing thread, as the history is drawn.
    private void WatchCopies() =>
        Volatile.Write(ref watched, copies is null || ActiveChatId is not { } id ? [] : IsMerged && merges is not null ? [.. Paged(id)] : [id]);

    // Off the drawing thread: one redraw at a time is asked for, however many changes come.
    private void CopyChanged(string chatId)
    {
        if (Array.IndexOf(Volatile.Read(ref watched), chatId) < 0 || Interlocked.Exchange(ref redrawQueued, 1) == 1) return;
        drawing!.Post(_ => { Volatile.Write(ref redrawQueued, 0); RedrawFromCopies(); }, null);
    }

    // A view busy with an opening, a batch or a page draws the copies itself when it is done; otherwise they are drawn now
    // when they hold other rows than the ones drawn.
    private void RedrawFromCopies()
    {
        if (copies is null || current is null) return;
        if (IsBusy) { redrawOwed = true; return; }
        redrawOwed = false;
        if (Copied(current) is not { } next || next.Messages.Count == current.Messages.Count && next.Messages.Zip(current.Messages).All(pair => ReferenceEquals(pair.First, pair.Second))) return;
        current = WithCards(current, next);
        RenderLive();
    }

    // A read's answer as this view draws it: the thread copies it brought up to date, with what the read said of the
    // conversation (its details, whether a service is still refreshing or did not answer, and a merge's paging token,
    // which finding the sending route reads back with); without them, the page alone.
    private HistorySnapshot FromRead(ChatSummary detail, Page<ChatMessage> page)
    {
        var read = Merge(new(detail, [], null, true, new HashSet<string>()), page);
        return Copied(read, page.Items) ?? read;
    }

    // What is held of a conversation before its read, from memory or this device, and whether all of it was read since the
    // connection began. A merge is drawn only once every member's copy is held: one without would fill in above the
    // others a moment later.
    private async Task<(HistorySnapshot Snapshot, bool Fresh)?> HeldAsync(ChatSummary chat, CancellationToken token)
    {
        if (copies is null) return null;
        try
        {
            if (!MergedConversations.IsMerged(chat.Id) || merges is null)
                return await copies.RecallAsync(chat.Id, token) is { Messages.Count: > 0 } held && Copied(new(chat, [], null, false, new HashSet<string>())) is { } drawn
                    ? (drawn, held.Fresh) : null;
            var members = Paged(chat.Id).ToArray();
            var recalled = await Task.WhenAll(members.Select(member => copies.RecallAsync(member, token)));
            if (recalled.Any(held => held is null)) return null;
            return Copied(new(chat, [], null, false, new HashSet<string>())) is { Messages.Count: > 0 } composed
                ? (composed, recalled.All(held => held!.Fresh)) : null;
        }
        catch (Exception failure) when (failure is not OperationCanceledException) { return null; }
    }

    // A merge's members read as conversations of their own: every one but a call record, whose row is its summary.
    private IEnumerable<string> Paged(string mergeId) =>
        merges!.Members(mergeId).Where(member => !(MergedConversations.IsCall(member) && member.Preview is not null)).Select(member => member.Id);

    // The history as the thread copies hold it now, over basis (its details and what its read said). A merge is each
    // member's copy, and a call record's summary, down to where every member with older pages still reaches: below the
    // newest of their oldest messages one of them has not read yet, and rows drawn there would sit over a gap. A member
    // with no copy (its read went to the server's page, or it was let go meanwhile) draws what the page brought of it, or
    // what is drawn of it already. Null without copies, or when a conversation of its own has none.
    private HistorySnapshot? Copied(HistorySnapshot basis, IReadOnlyList<ChatMessage>? page = null)
    {
        if (copies is null) return null;
        var id = basis.Chat.Id;
        if (!MergedConversations.IsMerged(id) || merges is null)
            return copies.Copy(id) is { } copy
                ? basis with { Messages = copy.Messages, HasMore = copy.MoreOlder && !copy.Full, AtLimit = copy.MoreOlder && copy.Full, PaginationStalled = false }
                : null;
        var rows = new List<ChatMessage>();
        foreach (var member in merges.Members(id))
        {
            if (MergedConversations.IsCall(member) && member.Preview is { } call) { rows.Add(call); continue; }
            // No copy held (its read went to the server's page, or it was let go while drawn here): the rows the page brought,
            // or else the rows drawn already, rather than none.
            rows.AddRange(copies.Copy(member.Id) is { } held ? held.Messages : (page ?? basis.Messages).Where(message => message.ChatId == member.Id));
        }
        var edge = Edge(id);
        var ordered = rows.DistinctBy(MessageIdentity.Key).Where(message => edge.Oldest is null || Order(message, edge.Oldest) >= 0).OrderBy(m => m.Timestamp)
            .ThenBy(m => m.SortKey, StringComparer.Ordinal).ThenBy(MessageIdentity.Key, StringComparer.Ordinal).ToArray();
        var whole = ordered.Length > ConversationCache.MaxMessages ? ordered[^ConversationCache.MaxMessages..] : ordered;
        var atLimit = whole.Length < ordered.Length || edge.Full;
        return basis with { Messages = whole, HasMore = edge.Oldest is not null && !atLimit, AtLimit = atLimit, PaginationStalled = false };
    }

    // How far back a merge is whole, the one rule for it: down to the newest oldest message among its members whose copies
    // have older pages to read; the member holding the rest back there, which reads on next; and whether that copy holds
    // as many as it keeps, so it can read no further. All null when every member is read to its start.
    private (string? Member, ChatMessage? Oldest, bool Full) Edge(string mergeId)
    {
        (string? Member, ChatMessage? Oldest, bool Full) edge = (null, null, false);
        if (copies is null || merges is null) return edge;
        foreach (var member in Paged(mergeId))
            if (copies.Copy(member) is { MoreOlder: true, Messages.Count: > 0 } held && (edge.Oldest is null || Order(held.Messages[0], edge.Oldest) > 0))
                edge = (member, held.Messages[0], held.Full);
        return edge;
    }

    // The member of a merge whose copy holds the rest back (Edge).
    private string? Behind(string mergeId) => Edge(mergeId).Member;

    // The order a merged history is drawn in (OrderMerged).
    private static int Order(ChatMessage a, ChatMessage b) =>
        a.Timestamp != b.Timestamp ? a.Timestamp.CompareTo(b.Timestamp)
        : string.CompareOrdinal(a.SortKey, b.SortKey) is var sort and not 0 ? sort
        : string.CompareOrdinal(MessageIdentity.Key(a), MessageIdentity.Key(b));

    // A batch for the open conversation, taken from its thread copies: each conversation it names (a merge's members, each
    // at its own revision) asks the server what changed since its copy's revision, which follows every event before it,
    // and the history is drawn from the copies as soon as they answer. Its details, read again when they may have
    // changed, come after: an arriving message is not held off screen by a slower read of who the conversation is with.
    private async Task ApplyCopiedAsync(IMessageSender lookup, IReadOnlyList<RealtimeEvent> events, HashSet<string> unconfirmed, CancellationToken token)
    {
        var id = ActiveChatId!;
        var version = generation;
        if (!IsMerged && events.Any(e => e.Kind == RealtimeKind.ChatDeleted && (e.ChatId == id || e.Ids?.Contains(id) == true))) { Deselect(); ForgetSends(id); return; }
        var relevant = events.Where(e => HistoryEvents.Names(e).Any(ContainsChat)).ToArray();
        if (relevant.Length == 0)
        {
            // A deletion known only from a send confirmation still redraws.
            if (unconfirmed.Count > 0) { RenderLive(); return; }
            // A reconnect arrives as a batch naming nothing here: a link preview whose request failed while the helper was
            // away gets its next chance (RenderCore's input, without a render).
            LoadVisibleLinkPreviews([.. WithOutgoing(current!.Messages).Where(m => !m.IsHidden).Select(WithPendingReaction)]);
            return;
        }
        var members = IsMerged ? Paged(id).ToHashSet(StringComparer.Ordinal) : [id];
        var named = relevant.SelectMany(HistoryEvents.Names).Where(members.Contains).ToHashSet(StringComparer.Ordinal);
        var detailsChanged = relevant.Any(e => e.Kind == RealtimeKind.ChatChanged || IsMerged && !e.ReceiptOnly);
        var read = Details.BeginRead();
        Task<ChatSummary>? details = null;
        if (detailsChanged)
            using (MergedChatReader.RefreshOnly(IsMerged && named.Count > 0 ? named : null)) details = reader.GetChatAsync(id, token);
        var failures = await Task.WhenAll(named.Select(async member =>
        {
            try { await reader.GetMessagesAsync(member, cancellationToken: token); return null; }
            catch (OperationCanceledException) { throw; }
            catch (Exception failure) { return failure; }
        }));
        if (version != generation || current is null) { if (details is not null) Observe(details); return; }
        if (!IsMerged && failures.OfType<Exception>().FirstOrDefault() is { } failed)
        {
            if (IsNotReady(failed) && !needsRecovery) { needsRecovery = true; BeginRecoveryWait(Error(failed), version, CachedRecoveryGrace); }
            else if (!IsNotReady(failed) && initialFailureDelay is null && recoveryRetry is null) Status = Error(failed);
        }
        current = WithCards(current, Copied(current) ?? current);
        var held = current.Messages.Select(MessageIdentity.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var key in confirmations.Keys.Where(key => key.IndexOf('\n') is var cut and > 0 && held.Contains(MessageIdentity.Key(key[..cut], key[(cut + 1)..]))).ToArray())
            confirmations.Remove(key);
        await PeekQuotesAsync(current.Messages, lookup as IMessagePeek, version, token);
        if (version != generation) { if (details is not null) Observe(details); return; }
        var manualRoute = IsMerged ? merges!.Find(current.Chat.Id)?.SendingRoute : null;
        RenderLive();
        // Where the person last wrote moves with an arrival; offered after the rows are drawn, as an arrival's are.
        if (IsMerged) await merges!.ObserveIncomingMessagesAsync(current.Chat.Id, current.Messages);
        var redraw = IsMerged && version == generation && manualRoute != merges!.Find(current.Chat.Id)?.SendingRoute;
        if (details is not null)
        {
            // A provider still connecting keeps the details already shown; its readiness event reads them again.
            try
            {
                var detail = await details;
                if (version == generation && current is not null) { current = Took(current with { Chat = detail }, read); redraw = true; }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { }
        }
        if (redraw && version == generation) RenderLive();
    }
}
