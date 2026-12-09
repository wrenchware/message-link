using System.Globalization;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// The server's conversation list as a client follows it, for the window's list and mlink's alike: the rows the server keeps (protocol 25), caught up
/// from the position saved with them (<c>history.feed</c>) and kept current by its <c>row</c> events, which carry a row each time the server builds it
/// again. Rows and deletions are taken as the connection reads their frames, so they keep the server's order; the list takes them on its own loop
/// (<see cref="FollowAsync"/>) and reads only the rows that changed, from what is held here (<see cref="Held"/>), through its own decorators. Below the
/// list's reader it passes every other read to the server.
/// </summary>
/// <remarks>
/// <para>Two reads stay, each for what the server's rows do not carry (HistoryRows on the server):</para>
/// <para>An Instagram conversation an event names is read back (<c>chats.get</c>). The server builds an Instagram row again without reading it, since a
/// read there can be a request to Instagram out of its budget, so the row's unread count and time move only with a whole read of the list, every ten
/// minutes at most. The account answers from the poll the event came from, and the server announces the row it read to every client.</para>
/// <para>A catch-up also reads the newest page of the list (<c>chats.list</c>). The server reads the whole list on a service's connection at most every
/// ten minutes and announces nothing a whole read finds, so the rows a service brings as it connects (a sign-in, a reconnect) would otherwise reach the
/// feed only with its half-hourly walk. The same read is how the window's coming forward asks Google's phone for its list again
/// (<see cref="ReadNewestAsync"/>).</para>
/// </remarks>
internal sealed class ListFollower : IListFollower, IChatReader, ILinkPreviewLoader, IDisposable
{
    /// <summary>The most rows one follow names before the list is read again whole instead, row by row being the slower of the two.</summary>
    internal const int MostNamed = 200;
    // At most one save in this time; set short by the checks.
    internal static TimeSpan SaveInterval { get; set; } = TimeSpan.FromSeconds(1);
    // The list's reads while it holds (Held): ambient, so that it reaches this reader through the decorators stacked on it.
    private static readonly AsyncLocal<bool> holding = new();

    private readonly ProtocolClient client;
    private readonly IChatReader server;
    private readonly PrivateState state;
    private readonly SavedChatList saved;
    private readonly Action<string> log;
    // One follow at a time: a catch-up's start-over replaces what is held, which a follow interleaved at one of its awaits would have taken from.
    private readonly SemaphoreSlim turn = new(1, 1);
    private readonly object inboxGate = new();
    private List<Inbound> inbox = [];
    // The server's rows as last taken, and the feed position they reach. Changed only under the turn.
    private readonly Dictionary<string, ChatSummary> held = new(StringComparer.Ordinal);
    private string? position;
    private bool recalled;
    // A catch-up from the saved position is due: at the start, and once the server could not resume the feed (its events were lost to this client).
    private volatile bool owed = true;
    private DateTimeOffset lastSave = DateTimeOffset.MinValue;
    private int saveScheduled;
    private bool disposed;
    private readonly SemaphoreSlim saving = new(1, 1);
    // A follow's changes until the list has been handed them (FollowAsync).
    private Changes? unpresented;
    // Conversations the server said it deleted, and when: a row it built before the deletion and announced after it is not taken (one that moved
    // since, a conversation that came back with a message, is). Kept a minute.
    private readonly Dictionary<string, DateTimeOffset> deletedAt = new(StringComparer.Ordinal);
    private static readonly TimeSpan DeletionKept = TimeSpan.FromMinutes(1);

    public ListFollower(ProtocolClient client, IChatReader server, PrivateState state, Action<string> log)
    {
        this.client = client; this.server = server; this.state = state; this.log = log;
        saved = new SavedChatList(state);
        client.RowChanged += RowRead;
        client.RealtimeRead += EventRead;
        client.FeedResynced += Resynced;
        client.Reconnected += ConnectedAgain;
    }

    public event EventHandler? Waiting;

    private abstract record Inbound;
    private sealed record Row(string ChatId, ChatSummary? Chat) : Inbound;
    private sealed record Gone(IReadOnlyList<string> Ids, DateTimeOffset At) : Inbound;
    private sealed record Let(Func<string, bool> Matches) : Inbound;

    private void RowRead(object? sender, HistoryRowChange change) => Enqueue(new Row(change.ChatId, change.Row));

    // A deletion is the event's own as well as the row event with no row the server announces when it forgets the conversation, which can come
    // before or after it.
    private void EventRead(object? sender, RealtimeEvent change)
    {
        if (change.Kind != RealtimeKind.ChatDeleted) return;
        var ids = (change.ChatId is { } one ? [one] : Array.Empty<string>()).Concat(change.Ids ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length > 0) Enqueue(new Gone(ids, DateTimeOffset.UtcNow));
    }

    // Taken at the next follow, which the resync's own pass makes anyway.
    private void Resynced(object? sender, EventArgs e) => owed = true;

    // A connection back after a loss resumes the feed's events, but what the server changed meanwhile without an event (a whole read of the list) is in
    // its feed alone: caught up at once, for the window and mlink alike.
    private void ConnectedAgain(object? sender, EventArgs e)
    {
        owed = true;
        try { Waiting?.Invoke(this, EventArgs.Empty); }
        catch (Exception failure) { log($"list rows listener failed error={failure.GetType().Name}"); }
    }

    private void Enqueue(Inbound item)
    {
        lock (inboxGate) inbox.Add(item);
        try { Waiting?.Invoke(this, EventArgs.Empty); }
        catch (Exception failure) { log($"list rows listener failed error={failure.GetType().Name}"); }
    }

    public async Task WarmAsync(CancellationToken cancellationToken = default)
    {
        if (recalled) return;
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await RecallAsync().ConfigureAwait(false); }
        finally { turn.Release(); }
    }

    public async Task<ListChanges> FollowAsync(IReadOnlyList<RealtimeEvent> events, bool catchUp, CancellationToken cancellationToken)
    {
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // What a follow that failed part way had taken is still owed to the list: it is held here and its position has moved, so no later read
            // would name it again.
            var changes = unpresented ??= new Changes(held, Outdated);
            await RecallAsync().ConfigureAwait(false);
            var positionBefore = position;
            Drain(changes);
            if (catchUp || owed)
            {
                owed = false;
                try { await ReadFeedAsync(changes, cancellationToken).ConfigureAwait(false); }
                catch { owed = true; throw; }
                // Rows read while the feed was: they are at least as new as it.
                Drain(changes);
            }
            string? warning = null;
            if (catchUp)
            {
                var page = await server.GetChatsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var row in page.Items) changes.Take(row);
                warning = page.Warning;
            }
            // A catch-up's newest page has just read Instagram's rows with the rest: its events are read back only between catch-ups.
            else await ReadBackAsync(events, changes, cancellationToken).ConfigureAwait(false);
            unpresented = null;
            if (changes.Any || !string.Equals(position, positionBefore, StringComparison.Ordinal)) SaveSoon();
            return changes.Result() with { Warning = warning };
        }
        finally { turn.Release(); }
    }

    public async Task ReadNewestAsync(CancellationToken cancellationToken)
    {
        var page = await server.GetChatsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        // What the server's own whole reads of the list changed without an event comes with it, from the feed.
        owed = true;
        foreach (var row in page.Items) Enqueue(new Row(row.Id, row));
    }

    public void Forget(Func<string, bool> matches) => Enqueue(new Let(matches));

    public IDisposable Held()
    {
        var prior = holding.Value;
        holding.Value = true;
        return new Restore(prior);
    }

    private sealed class Restore(bool prior) : IDisposable { public void Dispose() => holding.Value = prior; }

    // What a follow changed, applied to what is held as it goes.
    private sealed class Changes(Dictionary<string, ChatSummary> held, Func<ChatSummary, bool> outdated)
    {
        private readonly HashSet<string> changed = new(StringComparer.Ordinal), removed = new(StringComparer.Ordinal);
        public bool Whole;
        public bool Any => Whole || changed.Count > 0 || removed.Count > 0;

        public void Take(ChatSummary row)
        {
            if (outdated(row)) return;
            if (held.TryGetValue(row.Id, out var existing) && SameSummary(existing, row)) return;
            held[row.Id] = row;
            changed.Add(row.Id);
            removed.Remove(row.Id);
        }

        public void Remove(string id)
        {
            held.Remove(id);
            removed.Add(id);
            changed.Remove(id);
        }

        public void Replace(Dictionary<string, ChatSummary> rows)
        {
            held.Clear();
            foreach (var (id, row) in rows) held[id] = row;
            Whole = true;
        }

        public ListChanges Result() => Whole || changed.Count + removed.Count > MostNamed
            ? new([], [], true, HeldCount: held.Count)
            : new([.. changed], [.. removed], false, HeldCount: held.Count);
    }

    internal static bool SameSummary(ChatSummary a, ChatSummary b)
    {
        if (ReferenceEquals(a, b)) return true;
        return a.UnreadCount == b.UnreadCount &&
            a.LastActivity == b.LastActivity &&
            a.IsMuted == b.IsMuted &&
            a.IsPinned == b.IsPinned &&
            a.IsArchived == b.IsArchived &&
            a.IsReadOnly == b.IsReadOnly &&
            a.IsMarkedUnread == b.IsMarkedUnread &&
            a.IsSpam == b.IsSpam &&
            a.IsCallHistory == b.IsCallHistory &&
            a.IsMarketplace == b.IsMarketplace &&
            a.ParticipantCount == b.ParticipantCount &&
            a.IsEncrypted == b.IsEncrypted &&
            a.SnoozedUntil == b.SnoozedUntil &&
            a.MutedUntil == b.MutedUntil &&
            a.ReadUpTo == b.ReadUpTo &&
            string.Equals(a.Id, b.Id, StringComparison.Ordinal) &&
            string.Equals(a.AccountId, b.AccountId, StringComparison.Ordinal) &&
            string.Equals(a.Title, b.Title, StringComparison.Ordinal) &&
            string.Equals(a.Network, b.Network, StringComparison.Ordinal) &&
            string.Equals(a.Type, b.Type, StringComparison.Ordinal) &&
            string.Equals(a.AvatarUrl, b.AvatarUrl, StringComparison.Ordinal) &&
            string.Equals(a.DefaultMemberChatId, b.DefaultMemberChatId, StringComparison.Ordinal) &&
            string.Equals(a.MergedIntoChatId, b.MergedIntoChatId, StringComparison.Ordinal) &&
            string.Equals(a.ExpectedTransport, b.ExpectedTransport, StringComparison.Ordinal) &&
            string.Equals(a.AvatarColor, b.AvatarColor, StringComparison.Ordinal) &&
            a.Capabilities == b.Capabilities &&
            a.SavedSwitch == b.SavedSwitch &&
            a.ServiceMute == b.ServiceMute &&
            SameList(a.MemberChatIds, b.MemberChatIds) &&
            SameList(a.Participants, b.Participants) &&
            SameMessage(a.Preview, b.Preview);
    }

    private static bool SameMessage(ChatMessage? a, ChatMessage? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.Timestamp == b.Timestamp &&
            a.IsOutgoing == b.IsOutgoing &&
            a.IsDeleted == b.IsDeleted &&
            a.IsHidden == b.IsHidden &&
            a.EditedAt == b.EditedAt &&
            a.EncryptionSwitch == b.EncryptionSwitch &&
            a.IsEncrypted == b.IsEncrypted &&
            string.Equals(a.Id, b.Id, StringComparison.Ordinal) &&
            string.Equals(a.ChatId, b.ChatId, StringComparison.Ordinal) &&
            string.Equals(a.SenderId, b.SenderId, StringComparison.Ordinal) &&
            string.Equals(a.SenderName, b.SenderName, StringComparison.Ordinal) &&
            string.Equals(a.SortKey, b.SortKey, StringComparison.Ordinal) &&
            string.Equals(a.Text, b.Text, StringComparison.Ordinal) &&
            string.Equals(a.Type, b.Type, StringComparison.Ordinal) &&
            string.Equals(a.ReplyToId, b.ReplyToId, StringComparison.Ordinal) &&
            string.Equals(a.Transport, b.Transport, StringComparison.Ordinal) &&
            string.Equals(a.CallKind, b.CallKind, StringComparison.Ordinal) &&
            string.Equals(a.PendingId, b.PendingId, StringComparison.Ordinal) &&
            a.Action == b.Action &&
            a.Approval == b.Approval &&
            SameList(a.Attachments, b.Attachments) &&
            SameList(a.Reactions, b.Reactions) &&
            SameDelivery(a.Delivery, b.Delivery);
    }

    private static bool SameDelivery(MessageDelivery? a, MessageDelivery? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.DeliveredParticipantCount == b.DeliveredParticipantCount &&
            a.Seen == b.Seen &&
            a.SeenAt == b.SeenAt &&
            string.Equals(a.SendState, b.SendState, StringComparison.Ordinal) &&
            a.Local == b.Local &&
            SameList(a.ReadMark, b.ReadMark) &&
            SameSeenBy(a.SeenBy, b.SeenBy);
    }

    private static bool SameList<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        var comparer = EqualityComparer<T>.Default;
        for (var i = 0; i < a.Count; i++)
            if (!comparer.Equals(a[i], b[i])) return false;
        return true;
    }

    private static bool SameSeenBy(IReadOnlyDictionary<string, bool?>? a, IReadOnlyDictionary<string, bool?>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        foreach (var (key, value) in a)
            if (!b.TryGetValue(key, out var other) || other != value) return false;
        return true;
    }


    // A row of a conversation the server said it deleted, built before the deletion: its activity is no later than the deletion. Under the turn.
    private bool Outdated(ChatSummary row)
    {
        if (!deletedAt.TryGetValue(row.Id, out var at)) return false;
        if (DateTimeOffset.UtcNow - at > DeletionKept) { deletedAt.Remove(row.Id); return false; }
        if ((row.LastActivity ?? DateTimeOffset.MinValue) > at) { deletedAt.Remove(row.Id); return false; }
        log("list kept a deleted conversation out against a row built before its deletion");
        return true;
    }
    private void Drain(Changes changes)
    {
        List<Inbound> taken;
        lock (inboxGate) (taken, inbox) = (inbox, []);
        foreach (var item in taken)
        {
            switch (item)
            {
                case Row { Chat: { } row }: changes.Take(row); break;
                case Row { ChatId: var id }: changes.Remove(id); break;
                case Gone gone:
                    foreach (var id in gone.Ids) { changes.Remove(id); deletedAt[id] = gone.At; }
                    break;
                case Let let: foreach (var id in held.Keys.Where(let.Matches).ToArray()) changes.Remove(id); break;
            }
        }
    }

    // The feed from the position held, answer after answer until it says there is no more. A start-over (no position, or one of a store the server began
    // again) lists every row through its pages, and replaces what is held once all of them are in; the position moves only once everything is applied.
    private async Task ReadFeedAsync(Changes changes, CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.GetTimestamp();
        var since = position;
        string? page = null;
        Dictionary<string, ChatSummary>? whole = null;
        int pages = 0, rows = 0, gone = 0;
        while (true)
        {
            var result = await client.CallAsync<HistoryFeedParams, HistoryFeedResult>(ProtocolMethods.HistoryFeed, new(page is null ? since : null, page),
                cancellationToken).ConfigureAwait(false);
            pages++;
            if (result.Reset) whole = new(StringComparer.Ordinal);
            foreach (var row in result.Rows)
            {
                if (whole is not null) whole[row.Id] = row;
                else changes.Take(row);
            }
            foreach (var id in result.RemovedRows)
            {
                if (whole is not null) whole.Remove(id);
                else changes.Remove(id);
            }
            rows += result.Rows.Count;
            gone += result.RemovedRows.Count;
            if (result.Next is { } next) { page = next; continue; }
            page = null;
            since = result.Revision;
            if (!result.More) break;
        }
        if (whole is not null) changes.Replace(whole);
        position = since;
        log($"list feed pages={pages} rows={rows} gone={gone} reset={(whole is null ? 0 : 1)} held={held.Count} " +
            $"ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(clock).TotalMilliseconds}");
    }

    // Instagram's rows alone, as the remarks say. A receipt is only other people's reading, which changes no row; a message changed that is not new
    // changes the row's count only while it shows unread.
    private async Task ReadBackAsync(IReadOnlyList<RealtimeEvent> events, Changes changes, CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in events)
        {
            if (change.ReceiptOnly) continue;
            if (change.Kind == RealtimeKind.ChatChanged)
            {
                foreach (var id in (change.Ids ?? []).Append(change.ChatId).OfType<string>())
                    if (ServiceTags.Instagram.Owns(id)) ids.Add(id);
            }
            else if (change is { Kind: RealtimeKind.MessageChanged, ChatId: { } id } && ServiceTags.Instagram.Owns(id) &&
                (change.IsNewMessage != false || held.TryGetValue(id, out var row) && row.UnreadCount > 0)) ids.Add(id);
        }
        foreach (var id in ids)
        {
            // One that cannot be read now keeps the row it has: failing the follow would put the list into a resync loop over one conversation.
            try { changes.Take(await server.GetChatAsync(id, cancellationToken).ConfigureAwait(false)); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { }
        }
    }

    // The rows and the position saved last, before anything was taken: what the list draws at its start, and where the feed is read on from.
    private async Task RecallAsync()
    {
        if (recalled) return;
        try
        {
            if (await state.ProfileAsync().ConfigureAwait(false) is not { } profile) return;
            recalled = true;
            if (held.Count > 0 || position is not null) return;
            var rows = await saved.ReadAsync(profile).ConfigureAwait(false) ?? [];
            foreach (var row in rows) held[row.Id] = row;
            position = saved.PositionOf(profile);
            log($"list recalled rows={rows.Length.ToString(CultureInfo.InvariantCulture)} position={(position is null ? 0 : 1)}");
        }
        // An unreadable copy is no copy: the feed starts over.
        catch (Exception failure) { log($"list recall failed error={failure.GetType().Name}"); }
    }

    // At most once a second however often the rows change, each save the rows and their position as they stood together.
    private void SaveSoon()
    {
        if (Interlocked.Exchange(ref saveScheduled, 1) == 1) return;
        var wait = lastSave + SaveInterval - DateTimeOffset.UtcNow;
        _ = Task.Run(async () =>
        {
            // One save at a time, each capturing the rows and their position as it starts: a later capture always lands after an earlier one.
            await saving.WaitAsync().ConfigureAwait(false);
            try
            {
                if (wait > TimeSpan.Zero) await Task.Delay(wait).ConfigureAwait(false);
                if (Volatile.Read(ref disposed)) return;
                if (await state.ProfileAsync().ConfigureAwait(false) is not { } profile) return;
                ChatSummary[] rows;
                string? at;
                await turn.WaitAsync().ConfigureAwait(false);
                try
                {
                    // Changes from here on schedule a save of their own, which waits for this one.
                    Volatile.Write(ref saveScheduled, 0);
                    rows = [.. held.Values.OrderByDescending(row => row.LastActivity).ThenBy(row => row.Id, StringComparer.Ordinal)];
                    at = position;
                }
                finally { turn.Release(); }
                await saved.SaveAsync(profile, rows, at).ConfigureAwait(false);
            }
            catch (Exception failure) { log($"list save failed error={failure.GetType().Name}"); }
            finally
            {
                lastSave = DateTimeOffset.UtcNow;
                Volatile.Write(ref saveScheduled, 0);
                saving.Release();
            }
        });
    }

    // ---- The list's reader: what is held while the list holds (Held), the server otherwise ----

    public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
    {
        if (!holding.Value) return await server.GetChatsAsync(olderThan, cancellationToken).ConfigureAwait(false);
        // Every row the server keeps is held, so there is no older page.
        if (olderThan is not null) return new([], false, null, null);
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RecallAsync().ConfigureAwait(false);
            return new([.. held.Values.OrderByDescending(row => row.LastActivity).ThenBy(row => row.Id, StringComparer.Ordinal)], false, null, null);
        }
        finally { turn.Release(); }
    }

    public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
    {
        if (!holding.Value) return await server.GetChatAsync(chatId, cancellationToken).ConfigureAwait(false);
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One that left since it was named is not read from the server instead: the list asks only for rows the follower holds.
            return held.TryGetValue(chatId, out var row) ? row : throw new MessageLink.Core.Backend.BackendException(
                MessageLink.Core.Backend.BackendFailure.Unavailable, $"That conversation is not in the list.");
        }
        finally { turn.Release(); }
    }

    public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
        server.GetMessagesAsync(chatId, olderThan, cancellationToken);

    public Task LoadLinkPreviewsAsync(string chatId, IReadOnlyList<string> messageIds, CancellationToken cancellationToken = default) =>
        server is ILinkPreviewLoader previews ? previews.LoadLinkPreviewsAsync(chatId, messageIds, cancellationToken) : Task.CompletedTask;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        client.RowChanged -= RowRead;
        client.RealtimeRead -= EventRead;
        client.FeedResynced -= Resynced;
        client.Reconnected -= ConnectedAgain;
    }
}
