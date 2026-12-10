using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Protocol;

/// <summary>
/// The thread copies of a server's client, the window's and mlink's (docs/GLOSSARY.md: thread copy, cached copy, fresh,
/// stale), following the server's whole history (protocol 24). Each copy holds one conversation from its newest message
/// down, with the server's revision of it, and takes every change the server makes from the event feed as
/// <see cref="ThreadRevision.Take"/> says. A read of the newest messages asks <c>history.sync</c> only for what changed
/// since the copy's revision; older pages, a message, a peek and the held rows are answered from a copy known current with
/// no call. Copies are saved on this device with their revision (<see cref="KeepSaved"/>), so a conversation opened after
/// a restart, or after a reconnect past the server's event ring, draws its saved copy at once and asks only for what
/// changed since. Nothing joins a fresh page to an older copy: a copy is whole from its newest down to its own oldest by
/// construction.
/// </summary>
/// <remarks>
/// <para>Known current means: a sync answered in this run of the feed, every change since applied, and no realtime event
/// naming the conversation since that sync was asked. The server sends a conversation's realtime event before the change
/// it leads to, but one event's change cannot be told from another's (two events about the same message, a read that
/// changed nothing and sends none), so only a sync asked after an event, which the server answers once that event's read
/// is written, settles it. A copy that is not known current still takes every change it follows: only answering a read
/// without asking waits for a sync.</para>
/// <para>Bounded: <see cref="Capacity"/> conversations held, the one used longest ago let go first, each at most
/// <see cref="MaxMessages"/> of its newest, which is also what is saved. One writer saves them, a held copy's newest
/// state only, and brings a saved copy not held up to date with the changes it follows. Logs a count line now and then;
/// never ids or text.</para>
/// </remarks>
public sealed class ThreadCopies : IThreadCopies
{
    public const int Capacity = 64, PageSize = 50;
    private readonly ProtocolClient client;
    private readonly Action<string>? log;
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> copies = new(StringComparer.Ordinal);
    private long clock, generation;
    private int local, synced, forwarded, applied, missed, recalled, followedSaved, saveFailures;

    public ThreadCopies(ProtocolClient client, Action<string>? log = null)
    {
        this.client = client;
        this.log = log;
        client.HistoryChanged += (_, change) => Received(change);
        client.RealtimeRead += (_, change) => Named(change);
        // Whatever came while the feed was not running is not in any copy: each asks once more before it answers.
        client.FeedResynced += (_, _) => Unsettle();
        client.Connected += (_, _) => Unsettle();
        client.HistoryUnreadable += (_, _) => Unsettle();
        checker = new Timer(_ => _ = CheckSoonAsync(), null, CheckFirst, CheckEvery);
    }

    // ---- The copies checked against the server's ----

    private readonly Timer checker;
    private int checking;

    /// <summary>When the copies are first compared with the server's after a start, and how often after that.</summary>
    public static readonly TimeSpan CheckFirst = TimeSpan.FromMinutes(2), CheckEvery = TimeSpan.FromMinutes(30);

    private async Task CheckSoonAsync()
    {
        if (Interlocked.Exchange(ref checking, 1) == 1) return;
        try { await CheckAsync().ConfigureAwait(false); }
        catch (Exception) { }
        finally { Volatile.Write(ref checking, 0); }
    }

    /// <summary>
    /// Compares every copy known current with the server's by fingerprint (<c>history.verify</c>, which reads no
    /// service) and starts again any that differs: a copy that drifted from the server's is how a thread shows a
    /// message twice, or misses one, while the phone's is right. Logs counts only. Null when nothing could be compared
    /// (no copy current, no feed).
    /// </summary>
    public async Task<(int Same, int Differ, int Behind, int Unknown)?> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (!Enabled || !client.HasEventFeed) return null;
        List<HistoryCopyDigest> asked;
        lock (gate)
        {
            asked = copies.Where(pair => pair.Value.Settled && pair.Value.Messages.Count > 0)
                .OrderByDescending(pair => pair.Value.Used).Take(WholeHistoryLimits.MaxVerify)
                .Select(pair => new HistoryCopyDigest(pair.Key, pair.Value.Revision, pair.Value.Messages[0].Timestamp, pair.Value.Messages[0].SortKey ?? "",
                    pair.Value.Messages[0].Id, pair.Value.Messages.Count, HistoryDigest.Of(pair.Value.Messages))).ToList();
        }
        if (asked.Count == 0) return null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        HistoryVerifyResult result;
        try { result = await client.CallAsync<HistoryVerifyParams, HistoryVerifyResult>(ProtocolMethods.HistoryVerify, new(asked), cancellationToken).ConfigureAwait(false); }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { return null; }
        int same = 0, differ = 0, behind = 0, unknown = 0;
        lock (gate)
        {
            var sent = asked.ToDictionary(copy => copy.ChatId, StringComparer.Ordinal);
            foreach (var check in result.Chats)
            {
                switch (check.Outcome)
                {
                    case HistoryCopyOutcomes.Same: same++; break;
                    case HistoryCopyOutcomes.Behind: behind++; break;
                    case HistoryCopyOutcomes.Differ:
                        differ++;
                        // Starts again from the server's newest at its next read, unless it moved on since it was
                        // compared; its saved copy, which drifted with it, goes too.
                        if (copies.TryGetValue(check.ChatId, out var copy) && sent.TryGetValue(check.ChatId, out var was) && copy.Revision == was.Revision)
                        {
                            copy.Messages = [];
                            copy.Revision = "";
                            copy.Current = false;
                            Owe(check.ChatId).Removing();
                        }
                        break;
                    default: unknown++; break;
                }
            }
        }
        try { log?.Invoke($"history check chats={asked.Count} same={same} differ={differ} behind={behind} unknown={unknown} ms={clock.ElapsedMilliseconds}"); }
        catch (Exception) { }
        return (same, differ, behind, unknown);
    }

    // The server waits this long at most for the events under way before it answers a sync
    // (ConversationHistory.SettleWait, 3 s); an answer slower than this one may have come without them, so it settles
    // no event.
    private static readonly TimeSpan SettleTrust = TimeSpan.FromSeconds(2.5);

    /// <summary>The most messages one copy holds, and keeps when saved; older pages past it are read from the server.
    /// Settable for the checks.</summary>
    public int MaxMessages { get; set; } = 1000;

    /// <summary>How long the writer gathers changes before it saves them, so a burst is written once. Settable for the
    /// checks.</summary>
    public TimeSpan SaveDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Whether the server keeps the whole history this way; otherwise every read goes to the server.</summary>
    public bool Enabled => client.Version is not null && Volatile.Read(ref unsupportedOn) != client.ConnectionNumber;

    // The connection whose server answered that it keeps no whole history (a server built without one): nothing is
    // asked of it again, and its reads go to the server.
    private int unsupportedOn = -1;

    /// <summary>Reads answered from a copy, reads that asked the server for changes, and reads left to the server (for
    /// the checks and the count line).</summary>
    public (int Local, int Synced, int Forwarded) Counts { get { lock (gate) return (local, synced, forwarded); } }

    private sealed class Entry
    {
        public List<ChatMessage> Messages = [];
        public string Revision = "";
        public bool MoreOlder;
        // Took a sync's answer in this run of the feed and has followed every change since: fresh, as against stale.
        public bool Current;
        // Realtime events that named it, counted, and how many of them a finished sync has answered for (those counted
        // before it was asked).
        public long Marks, MarksSettled;
        public long Used;
        // The sync in flight: every read that needs one waits on it rather than ask again, and the changes read
        // meanwhile wait for its answer.
        public Task<bool>? Sync;
        public long SyncMarks;
        // The sync in flight is a read ahead (held only): a read ahead waits on any sync, but an opening asks its own.
        public bool SyncHeldOnly;
        public List<HistoryChange>? Held;
        // While an older page is being read for it: what changes said of messages below its oldest, which it cannot
        // apply itself (null for one removed), so the page is brought up to them before it is kept.
        public int Reading;
        public Dictionary<string, ChatMessage?>? Under;
        public bool Settled => Current && Marks == MarksSettled && Sync is null;
    }

    // ---- What the window draws (IThreadCopies) ----

    /// <summary>How many copies are held in memory (for the memory line).</summary>
    public int HeldCount { get { lock (gate) return copies.Count; } }

    public ThreadCopyView? Copy(string chatId)
    {
        // One never read (its first sync failed, and its read went to the server's page) holds nothing to draw.
        lock (gate) return copies.TryGetValue(chatId, out var copy) && copy.Revision.Length > 0 ? View(copy) : null;
    }

    public async Task<ThreadCopyView?> RecallAsync(string chatId, CancellationToken cancellationToken = default)
    {
        await RecalledAsync(chatId, cancellationToken).ConfigureAwait(false);
        return Copy(chatId);
    }

    public async Task<IReadOnlyList<ChatMessage>?> KeptAsync(string chatId, CancellationToken cancellationToken = default)
    {
        IThreadCopyStore? store;
        lock (gate)
        {
            if (copies.TryGetValue(chatId, out var copy)) return copy.Messages;
            if (Newest(chatId) is { } pending) return pending.Messages;
            if (owed.GetValueOrDefault(chatId)?.Remove == true || absent.Contains(chatId)) return null;
            store = saved;
        }
        if (store is null) return null;
        try { return (await store.ReadAsync(chatId, cancellationToken).ConfigureAwait(false))?.Messages; }
        catch (Exception failure) when (failure is not OperationCanceledException) { return null; }
    }

    public async Task<ThreadCopyView?> OlderAsync(string chatId, CancellationToken cancellationToken = default)
    {
        Entry reader;
        HistoryPosition oldest;
        lock (gate)
        {
            if (!copies.TryGetValue(chatId, out var copy) || copy.Messages.Count == 0 || copy.Revision.Length == 0) return null;
            if (!copy.MoreOlder || copy.Messages.Count >= MaxMessages) return View(copy);
            copy.Used = ++clock;
            oldest = HistoryPosition.Of(copy.Messages[0]);
            reader = copy;
            reader.Reading++;
            reader.Under ??= new(StringComparer.Ordinal);
        }
        var read = await ReadOnAsync(chatId, reader, oldest, cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            if (read is null) return null;
            return copies.TryGetValue(chatId, out var copy) ? View(copy) : null;
        }
    }

    public void Forget(string chatId)
    {
        lock (gate)
        {
            copies.Remove(chatId);
            heldWhileRecalled.Remove(chatId);
            Owe(chatId).Removing();
            absent.Add(chatId);
        }
    }

    private ThreadCopyView View(Entry copy) => new(copy.Messages, copy.MoreOlder, copy.Messages.Count >= MaxMessages, copy.Current, copy.Revision);

    // ---- What a server's client reads (MessagingProxy) ----

    /// <summary>The newest page of a conversation from its copy once a sync has brought it up to date; null leaves the
    /// read to the server.</summary>
    public async Task<Page<ChatMessage>?> NewestAsync(string chatId, CancellationToken cancellationToken)
    {
        if (!Enabled) return null;
        // Its saved copy first, so the sync asks only for what changed since that copy's revision.
        await RecalledAsync(chatId, cancellationToken).ConfigureAwait(false);
        var copy = await SyncedAsync(chatId, heldOnly: false, cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            if (copy is null) { Count(ref forwarded); return null; }
            Count(ref synced);
            return Newest(copy);
        }
    }

    public async Task<ReadAhead> ReadAheadAsync(string chatId, CancellationToken cancellationToken = default)
    {
        // A server below 34 ignores heldOnly and fills the conversation from its service: it is asked nothing.
        if (!Enabled || client.Speaks(ProtocolMethods.HistorySyncHeldOnly) is not true) return ReadAhead.NotSupported;
        await RecalledAsync(chatId, cancellationToken).ConfigureAwait(false);
        return await SyncedAsync(chatId, heldOnly: true, cancellationToken).ConfigureAwait(false) is null ? ReadAhead.Refused : ReadAhead.Kept;
    }

    /// <summary>
    /// The page before a position the copy handed out (or the server did): from a copy known current where it holds a
    /// page of them, reading on from the server's copy (<c>history.older</c>) where it reaches its own oldest. Null
    /// leaves the read to the server.
    /// </summary>
    public async Task<Page<ChatMessage>?> PageBeforeAsync(string chatId, string cursor, CancellationToken cancellationToken)
    {
        if (!Enabled || HistoryPosition.ReadCursor(cursor) is not { } before) return null;
        HistoryPosition oldest;
        List<ChatMessage> below;
        Entry reader;
        lock (gate)
        {
            if (!copies.TryGetValue(chatId, out var copy) || !Answers(copy) || copy.Messages.Count == 0) { Count(ref forwarded); return null; }
            copy.Used = ++clock;
            oldest = HistoryPosition.Of(copy.Messages[0]);
            // A position below what the copy holds was handed out by a read the copy has since let go of: the server's.
            if (before.CompareTo(oldest) < 0) { Count(ref forwarded); return null; }
            below = Before(copy.Messages, before);
            if (below.Count >= PageSize || !copy.MoreOlder)
            {
                Count(ref local);
                return Page(below.TakeLast(PageSize).ToList(), below.Count > PageSize || copy.MoreOlder);
            }
            // A full copy keeps no more: the rest is the server's to page, from where this one ends.
            if (copy.Messages.Count >= MaxMessages) { Count(ref forwarded); return null; }
            reader = copy;
            reader.Reading++;
            reader.Under ??= new(StringComparer.Ordinal);
        }
        // The copy runs out before a page: read on from its own oldest, which the server's copy continues without a gap.
        var read = await ReadOnAsync(chatId, reader, oldest, cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            if (read is not { } older) { Count(ref forwarded); return null; }
            // Another older page from the same end extended the copy while this one was read: the copy answers, as it
            // would a page asked after it, when it reaches as far back as the read brought (a copy near full keeps only
            // part of its answer). Kept to its own answer, this one would drop what the copy now holds there, and one
            // that came back empty would be an empty page saying there is more.
            if (older.Extended is { } extended)
            {
                if (!Answers(extended)) { Count(ref forwarded); return null; }
                var held = Before(extended.Messages, before);
                Count(ref synced);
                return Page(held.TakeLast(PageSize).ToList(), held.Count > PageSize || extended.MoreOlder);
            }
            // The copy's own rows as they are now, where it still ends where the read began.
            if (copies.GetValueOrDefault(chatId) is { Messages.Count: > 0 } same && ReferenceEquals(same, reader))
                below = Before(same.Messages, before);
            // Its own rows only from where the read began: what the read kept in it is the read's.
            var rows = older.Rows.Concat(below.Where(message => HistoryPosition.Of(message).CompareTo(oldest) >= 0)).ToList();
            Count(ref synced);
            return Page(rows.TakeLast(PageSize).ToList(), rows.Count > PageSize || older.More);
        }
    }

    /// <summary>A message from a copy known current that holds it; null leaves it to the server.</summary>
    public ChatMessage? Find(string chatId, string messageId)
    {
        if (!Enabled) return null;
        lock (gate)
        {
            if (!copies.TryGetValue(chatId, out var copy) || !Answers(copy)) return null;
            for (var i = copy.Messages.Count - 1; i >= 0; i--)
                if (copy.Messages[i].Id == messageId)
                {
                    copy.Used = ++clock;
                    Count(ref local);
                    return copy.Messages[i];
                }
            return null;
        }
    }

    /// <summary>The held rows after a moment (<c>history.held</c>) from a copy known current; null leaves them to the
    /// server.</summary>
    public HeldHistory? Held(string chatId, DateTimeOffset after, int limit)
    {
        if (!Enabled || limit <= 0) return null;
        lock (gate)
        {
            if (!copies.TryGetValue(chatId, out var copy) || !Answers(copy)) return null;
            copy.Used = ++clock;
            var rows = copy.Messages.Where(message => message.Timestamp > after).ToList();
            // Whole after the moment when the copy reaches back to it (or to the conversation's start) and every row
            // after it is here.
            var reaches = !copy.MoreOlder || copy.Messages.Count > 0 && copy.Messages[0].Timestamp <= after;
            Count(ref local);
            return new HeldHistory(rows.TakeLast(limit).ToList(), reaches && rows.Count <= limit);
        }
    }

    // ---- Reading on from a copy's oldest ----

    // What an older read brought: its rows (oldest first, as the changes made while it was read say), whether more lie
    // before them, and the copy itself when another read from the same end extended it past where this one began.
    private sealed record ReadOn(List<ChatMessage> Rows, bool More, Entry? Extended);

    // Reads the page before a copy's oldest from the server's copy and keeps what there is room for, when the copy still
    // ends where the read began. The caller has counted the read in (Reading, Under); this counts it out. Null when the
    // page could not be read.
    private async Task<ReadOn?> ReadOnAsync(string chatId, Entry reader, HistoryPosition oldest, CancellationToken cancellationToken)
    {
        HistoryOlderResult? older;
        try { older = await ReadOlderAsync(chatId, oldest, cancellationToken).ConfigureAwait(false); }
        catch { lock (gate) Done(reader); throw; }
        lock (gate)
        {
            var under = Done(reader);
            if (older is null) return null;
            var answered = older.Messages.Where(message => HistoryPosition.Of(message).CompareTo(oldest) < 0).ToList();
            if (copies.GetValueOrDefault(chatId) is { Messages.Count: > 0 } extended && ReferenceEquals(extended, reader)
                && HistoryPosition.Of(extended.Messages[0]).CompareTo(oldest) < 0
                && (answered.Count == 0 || HistoryPosition.Of(extended.Messages[0]).CompareTo(answered.Min(HistoryPosition.Of)) <= 0))
                return new([], extended.MoreOlder, extended);
            // As the changes made while it was read say, not as it was when read: one edited or reacted to, one
            // removed, and one put in among these (a message the server took in between two of them would otherwise
            // never be read again: its change is past the copy's revision).
            var low = older.More && answered.Count > 0 ? answered.Select(HistoryPosition.Of).Min() : (HistoryPosition?)null;
            var added = under?.Values.OfType<ChatMessage>().Where(message => HistoryPosition.Of(message).CompareTo(oldest) < 0
                && (low is not { } floor || HistoryPosition.Of(message).CompareTo(floor) >= 0)) ?? [];
            var read = Sorted(answered.Select(message => under is not null && under.TryGetValue(message.Id, out var now) ? now : message).OfType<ChatMessage>()
                .Concat(added));
            // Kept (as much of it as the copy has room for, nearest its oldest first) only by the same copy, still
            // ending where the read began; a copy not known current keeps it too, since the changes it missed are
            // numbered after its revision and its next sync brings them.
            if (copies.TryGetValue(chatId, out var copy) && ReferenceEquals(copy, reader) && copy.Messages.Count > 0 && HistoryPosition.Of(copy.Messages[0]).Equals(oldest)
                && copy.Revision.Length > 0 && MaxMessages - copy.Messages.Count is > 0 and var room)
            {
                var kept = read.TakeLast(room).ToList();
                copy.Messages = [.. kept, .. copy.Messages];
                copy.MoreOlder = kept.Count < read.Count || older.More;
                Owe(chatId).Writing(copy);
            }
            return new(read, older.More, null);
        }
    }

    // An older read done: what changes said below the copy meanwhile, let go of once no other older read is out. Caller
    // holds the gate.
    private static Dictionary<string, ChatMessage?>? Done(Entry copy)
    {
        var under = copy.Under;
        if (--copy.Reading <= 0) (copy.Reading, copy.Under) = (0, null);
        return under;
    }

    // What a change says of messages below the copy's oldest, for an older read under way. Caller holds the gate.
    private static void Note(Entry copy, IReadOnlyList<ChatMessage> changed, IReadOnlyList<string> removed)
    {
        if (copy.Under is not { } under) return;
        var floor = copy.Messages.Count > 0 ? HistoryPosition.Of(copy.Messages[0]) : (HistoryPosition?)null;
        foreach (var message in changed) if (floor is not { } at || HistoryPosition.Of(message).CompareTo(at) < 0) under[message.Id] = message;
        foreach (var id in removed) under[id] = null;
    }

    // ---- Keeping the copies current ----

    // A copy answers by itself only while the feed runs: between a new connection and its subscription nothing would
    // tell it what changed.
    private bool Answers(Entry copy) => copy.Settled && client.HasEventFeed;

    // The copy once a sync asked no earlier than every event this read has seen has answered (one already running
    // serves if no event came after it was asked; otherwise this read asks again once it is done); null when the server
    // could not say. A held one (a read ahead) asks only what the server holds. An opening never takes a read ahead's
    // answer for its own: only its own sync has the server read a stale conversation again behind the answer, so it waits
    // for the read ahead to finish, then asks.
    private async Task<Entry?> SyncedAsync(string chatId, bool heldOnly, CancellationToken cancellationToken)
    {
        long wanted = -1;
        var waitedAhead = false;
        for (var round = 0; round < 3; round++)
        {
            Task<bool> waiting;
            TaskCompletionSource<bool>? mine = null;
            string? since = null;
            long asked = 0, run = 0;
            Task<bool>? ahead = null;
            lock (gate)
            {
                var copy = Take(chatId);
                if (wanted < 0) wanted = copy.Marks;
                if (copy.Sync is { } running && copy.SyncHeldOnly && !heldOnly) waiting = ahead = running;
                else if (copy.Sync is { } shared) (waiting, asked) = (shared, copy.SyncMarks);
                else
                {
                    mine = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    copy.Sync = waiting = mine.Task;
                    copy.SyncHeldOnly = heldOnly;
                    // A copy that holds nothing asks for the newest, not for what changed: left empty at a revision it
                    // would stay empty while the server held the whole conversation.
                    since = copy.Messages.Count > 0 || copy.Current ? copy.Revision : null;
                    if (string.IsNullOrEmpty(since)) since = null;
                    copy.SyncMarks = asked = copy.Marks;
                    run = generation;
                }
            }
            if (ahead is not null)
            {
                await ahead.WaitAsync(cancellationToken).ConfigureAwait(false);
                // Waiting is not a round of its own, once: the opening still gets every ask it would have had.
                if (!waitedAhead) { waitedAhead = true; round--; }
                continue;
            }
            if (mine is not null) _ = SyncAsync(chatId, since, asked, run, heldOnly, mine);
            if (!await waiting.WaitAsync(cancellationToken).ConfigureAwait(false)) return null;
            lock (gate)
            {
                // Its answer is as new as a page read when it was asked; a resync since (not current) or an event this
                // read saw first means asking again.
                if (asked >= wanted && copies.TryGetValue(chatId, out var copy) && copy.Current) return copy;
            }
        }
        return null;
    }

    // One sync of a copy, shared by every read waiting on it: a read given up does not give it up for the others.
    private async Task SyncAsync(string chatId, string? since, long marks, long run, bool heldOnly, TaskCompletionSource<bool> done)
    {
        HistorySyncResult? result = null;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            result = await client.CallAsync<HistorySyncParams, HistorySyncResult>(ProtocolMethods.HistorySync,
                new(chatId, since, PageSize, heldOnly ? true : null)).ConfigureAwait(false);
        }
        catch (NotSupportedException) { Volatile.Write(ref unsupportedOn, client.ConnectionNumber); }
        catch (Exception) { }
        finally
        {
            lock (gate)
            {
                if (copies.TryGetValue(chatId, out var copy) && ReferenceEquals(copy.Sync, done.Task))
                {
                    copy.Sync = null;
                    copy.SyncHeldOnly = false;
                    var waiting = copy.Held;
                    copy.Held = null;
                    if (result is null || !Took(chatId, copy, result, since)) copy.Current = false;
                    else
                    {
                        // Current only if the feed ran without a gap since it was asked: an answer from before a resync
                        // may lack what the gap held.
                        copy.Current = run == generation;
                        if (elapsed.Elapsed < SettleTrust) copy.MarksSettled = Math.Max(copy.MarksSettled, marks);
                    }
                    foreach (var change in waiting ?? []) Apply(chatId, copy, change);
                    Hollow(chatId, copy);
                }
            }
            done.TrySetResult(result is not null);
        }
    }

    // A sync's answer into its copy. A reset replaces it; what changed since a revision patches the copy only while it
    // is still at that revision (the copy takes no change while a sync is out, so it is, unless it was let go and made
    // again). Caller holds the gate.
    private bool Took(string chatId, Entry copy, HistorySyncResult result, string? since)
    {
        // Past the answer already: it took a change read after the answer was made.
        if (ThreadRevision.Ahead(copy.Revision, result.Revision)) return true;
        if (result.Reset || since is null)
        {
            copy.Messages = Sorted(result.Messages);
            copy.MoreOlder = result.MoreOlder;
        }
        else if (copy.Revision == since)
        {
            Note(copy, result.Messages, result.Removed);
            copy.Messages = Applied(copy.Messages, result.Messages, result.Removed, copy.MoreOlder);
        }
        else return false;
        Trim(copy);
        copy.Revision = result.Revision;
        Owe(chatId).Writing(copy);
        return true;
    }

    private void Received(HistoryChange change)
    {
        var took = false;
        lock (gate)
        {
            if (!copies.TryGetValue(change.ChatId, out var copy))
            {
                // Its saved copy being read into memory: the change waits for it (RecalledAsync).
                if (heldWhileRecalled.TryGetValue(change.ChatId, out var waiting)) waiting.Add(change);
                // Not held: its saved copy takes the change when it follows, so opening it draws it at once.
                else if (saved is not null && !absent.Contains(change.ChatId)) Owe(change.ChatId).Following(change, MaxMessages);
                return;
            }
            // Asked meanwhile: it waits for the answer, which says where it begins. An older read under way learns of
            // it now, not after it has answered.
            if (copy.Sync is not null)
            {
                Note(copy, change.Messages, change.Removed);
                (copy.Held ??= []).Add(change);
                return;
            }
            took = Apply(change.ChatId, copy, change);
        }
        // A view drawing this conversation draws it again: the change can come after the read its batch made.
        if (took) try { Changed?.Invoke(change.ChatId); } catch (Exception) { }
    }

    public event Action<string>? Changed;

    // A change carries the server's messages, so the copy follows it as the one rule says; it never settles an event,
    // which only a sync asked after it does. True when the copy took it. Caller holds the gate.
    private bool Apply(string chatId, Entry copy, HistoryChange change)
    {
        var (take, next) = Taking(new(copy.Messages, copy.Revision, copy.MoreOlder), change, MaxMessages);
        switch (take)
        {
            case ChangeTake.Follows:
                Note(copy, change.Messages, change.Removed);
                (copy.Messages, copy.Revision, copy.MoreOlder) = (next.Messages, next.Revision, next.MoreOlder);
                applied++;
                Hollow(chatId, copy);
                Owe(chatId).Writing(copy);
                return true;
            case ChangeTake.Holds:
                return false;
            default:
                // A change it cannot follow from where it is: it asks for what it missed at its next read.
                copy.Current = false;
                missed++;
                return false;
        }
    }

    /// <summary>
    /// The one way a copy takes a change, held in memory, waiting to be written, or saved alike: what
    /// <see cref="ThreadRevision.Take"/> decides, and for a change it follows, the copy with the change's messages put in by
    /// id and its removed ones taken out, at most <paramref name="keep"/> of its newest, at the change's end.
    /// </summary>
    public static (ChangeTake Take, ThreadState Next) Taking(ThreadState copy, HistoryChange change, int keep)
    {
        var take = ThreadRevision.Take(copy.Revision, change);
        if (take != ChangeTake.Follows) return (take, copy);
        var (messages, trimmed) = Kept(Applied(copy.Messages, change.Messages, change.Removed, copy.MoreOlder), keep);
        return (take, new(messages, ThreadRevision.After(copy.Revision, change), copy.MoreOlder || trimmed));
    }

    // A realtime event that may change what a copy holds marks it until a sync answers for it: one naming the
    // conversation or its messages, and a service's own reconnect or resync, after which the server reads its
    // conversations again and may find what the copy lacks. A conversation deleted goes, here and on this device.
    private void Named(RealtimeEvent change)
    {
        if (change.Kind is RealtimeKind.AuthenticationRequired || change.LostServer()) return;
        lock (gate)
        {
            if (change.Kind == RealtimeKind.ChatDeleted)
                foreach (var deleted in (change.Ids ?? []).Append(change.ChatId).OfType<string>())
                    if (copies.ContainsKey(deleted) || saved is not null)
                    {
                        copies.Remove(deleted);
                        Owe(deleted).Removing();
                        absent.Add(deleted);
                    }
            foreach (var (chatId, copy) in copies)
                if (change.Affects(chatId)) copy.Marks++;
        }
    }

    // Every message it held went (removed on the service) while more lie before them: nothing is left to read on from,
    // so it starts again from the newest rather than serve an empty page that says there is more. Caller holds the
    // gate.
    private void Hollow(string chatId, Entry copy)
    {
        if (copy.Messages.Count > 0 || !copy.MoreOlder) return;
        copy.Current = false;
        copy.Revision = "";
        Owe(chatId).Removing();
    }

    private void Unsettle()
    {
        lock (gate)
        {
            generation++;
            foreach (var copy in copies.Values) copy.Current = false;
        }
    }

    // The copy for a conversation, made if there is none and the one used longest ago let go past the capacity (its
    // newest state is already owed to the store). Caller holds the gate.
    private Entry Take(string chatId)
    {
        if (copies.TryGetValue(chatId, out var copy)) { copy.Used = ++clock; return copy; }
        if (copies.Count >= Capacity)
        {
            var oldest = copies.Where(pair => pair.Value.Sync is null && pair.Value.Reading == 0).MinBy(pair => pair.Value.Used);
            if (oldest.Key is not null) copies.Remove(oldest.Key);
        }
        copy = new Entry { Used = ++clock };
        copies[chatId] = copy;
        return copy;
    }

    // ---- Saved copies ----

    private IThreadCopyStore? saved;
    // Saved copies being read into memory, and the changes that came for each meanwhile.
    private readonly Dictionary<string, Task> recalling = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<HistoryChange>> heldWhileRecalled = new(StringComparer.Ordinal);
    // Conversations this run found no saved copy of, or forgot: no read of the store is made for a change to one.
    private readonly HashSet<string> absent = new(StringComparer.Ordinal);

    /// <summary>
    /// Saves copies to <paramref name="store"/> and reads them back from it. Given once, by the client's composition,
    /// which makes the store after the connection (it is filed under the server this client uses).
    /// </summary>
    public void KeepSaved(IThreadCopyStore store)
    {
        lock (gate)
        {
            if (saved is not null) throw new InvalidOperationException("The thread copies already have a store.");
            saved = store;
        }
    }

    // The conversation's saved copy read into memory, once, when nothing is held of it: stale until it is read. Every
    // caller waits on the one read, which makes the copy itself, so a caller that gives up leaves nothing half done.
    private async Task RecalledAsync(string chatId, CancellationToken cancellationToken)
    {
        Task reading;
        lock (gate)
        {
            if (saved is null || copies.ContainsKey(chatId)) return;
            if (Newest(chatId) is { } pending)
            {
                // Waiting for the writer, or being written: the newest it was, not the store's older one.
                Recall(chatId, pending);
                return;
            }
            if (owed.GetValueOrDefault(chatId)?.Remove == true || absent.Contains(chatId)) return;
            if (!recalling.TryGetValue(chatId, out reading!))
            {
                var store = saved;
                heldWhileRecalled[chatId] = [];
                reading = recalling[chatId] = Task.Run(async () =>
                {
                    SavedThreadCopy? copy = null;
                    try { copy = await store.ReadAsync(chatId).ConfigureAwait(false); }
                    catch (Exception) { }
                    lock (gate)
                    {
                        recalling.Remove(chatId);
                        var meanwhile = heldWhileRecalled.Remove(chatId, out var held) ? held : [];
                        if (copies.ContainsKey(chatId)) return;
                        // Forgotten meanwhile (a deletion, a reset): whether or not its removal is written yet, it stays gone.
                        if (copy is null || owed.GetValueOrDefault(chatId)?.Remove == true || absent.Contains(chatId)) { absent.Add(chatId); return; }
                        var made = Recall(chatId, new(Sorted(copy.Messages), copy.Revision, copy.MoreOlder));
                        foreach (var change in meanwhile) Apply(chatId, made, change);
                    }
                });
            }
        }
        await reading.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // The newest state of a conversation not held that the store may not have yet: owed to the writer, or being written.
    // Caller holds the gate.
    private ThreadState? Newest(string chatId) =>
        owed.TryGetValue(chatId, out var due) && due.Copy is { } pending ? pending : writingNow.GetValueOrDefault(chatId);

    // A copy made from its saved one. Caller holds the gate.
    private Entry Recall(string chatId, ThreadState copy)
    {
        var made = Take(chatId);
        made.Messages = copy.Messages;
        made.Revision = copy.Revision;
        made.MoreOlder = copy.MoreOlder;
        made.Current = false;
        Trim(made);
        recalled++;
        return made;
    }

    // What the one writer owes the store for a conversation: its newest state to write (a held copy as it last was, or a
    // saved copy brought up to date in memory), changes for a saved copy not held to take, or its removal.
    private sealed class Owed
    {
        public ThreadState? Copy;
        public List<HistoryChange>? Changes;
        public bool Remove;

        public void Writing(Entry copy)
        {
            if (copy.Revision.Length == 0) return;
            Copy = new(copy.Messages, copy.Revision, copy.MoreOlder);
            Changes = null;
            Remove = false;
        }

        public void Removing() => (Copy, Changes, Remove) = (null, null, true);

        // A change for a conversation not held. Its newest state waiting to be written takes it here, with no read of the
        // store; otherwise it waits for the writer to read the saved copy.
        public void Following(HistoryChange change, int keep)
        {
            if (Remove) return;
            if (Copy is not { } pending) { (Changes ??= []).Add(change); return; }
            if (Taking(pending, change, keep) is (ChangeTake.Follows, var next)) Copy = next;
        }
    }

    private readonly Dictionary<string, Owed> owed = new(StringComparer.Ordinal);
    // What the writer is writing now, by conversation, until the store has it.
    private readonly Dictionary<string, ThreadState> writingNow = new(StringComparer.Ordinal);
    private bool writing;
    private Task writer = Task.CompletedTask;

    // The entry owed for a conversation, and the writer started if it is not running; one to drop when nothing is saved.
    // Caller holds the gate.
    private Owed Owe(string chatId)
    {
        if (saved is null) return new Owed();
        if (!owed.TryGetValue(chatId, out var due)) owed[chatId] = due = new Owed();
        if (!writing)
        {
            writing = true;
            writer = Task.Run(WriteAsync);
        }
        absent.Remove(chatId);
        return due;
    }

    public async Task FlushAsync()
    {
        for (var round = 0; round < 100; round++)
        {
            Task running;
            lock (gate)
            {
                if (!writing && owed.Count == 0) return;
                running = writer;
            }
            await running.ConfigureAwait(false);
        }
    }

    private async Task WriteAsync()
    {
        await Task.Delay(SaveDelay).ConfigureAwait(false);
        while (true)
        {
            string chatId;
            Owed due;
            IThreadCopyStore store;
            lock (gate)
            {
                if (saved is null || owed.Count == 0) { writing = false; return; }
                (chatId, due) = owed.First();
                owed.Remove(chatId);
                store = saved;
                // Held: what is written is the copy as it is now, whatever was owed for it.
                if (!due.Remove && copies.TryGetValue(chatId, out var copy))
                {
                    if (copy.Revision.Length == 0) continue;
                    due.Copy = new(copy.Messages, copy.Revision, copy.MoreOlder);
                    due.Changes = null;
                }
                if (due.Copy is { } state) writingNow[chatId] = state;
            }
            try
            {
                if (due.Remove) await store.RemoveAsync(chatId).ConfigureAwait(false);
                else if (due.Copy is { } pending) await store.WriteAsync(chatId, new(pending.Messages.ToArray(), pending.Revision, pending.MoreOlder)).ConfigureAwait(false);
                else if (due.Changes is { Count: > 0 } changes) await FollowSavedAsync(store, chatId, changes).ConfigureAwait(false);
            }
            catch (Exception) { lock (gate) saveFailures++; }
            finally
            {
                lock (gate) if (due.Copy is { } written && writingNow.GetValueOrDefault(chatId) == written) writingNow.Remove(chatId);
            }
        }
    }

    // A saved copy not held takes the changes it follows, as a held one would, and is written back.
    private async Task FollowSavedAsync(IThreadCopyStore store, string chatId, List<HistoryChange> changes)
    {
        if (await store.ReadAsync(chatId).ConfigureAwait(false) is not { } copy)
        {
            lock (gate) absent.Add(chatId);
            return;
        }
        var state = new ThreadState(Sorted(copy.Messages), copy.Revision, copy.MoreOlder);
        var took = false;
        foreach (var change in changes)
        {
            var (take, next) = Taking(state, change, MaxMessages);
            if (take == ChangeTake.Behind) break;
            state = next;
            took |= take == ChangeTake.Follows;
        }
        if (!took) return;
        lock (gate)
        {
            // Held, or owed a newer state or its removal, or forgotten, meanwhile: that is the newest, and the writer saves
            // it. Changes owed since build on this one.
            if (copies.ContainsKey(chatId) || absent.Contains(chatId) || owed.TryGetValue(chatId, out var due) && (due.Copy is not null || due.Remove)) return;
            followedSaved++;
        }
        // Not opened, so it keeps its place among the copies the store trims oldest first.
        await store.WriteAsync(chatId, new(state.Messages.ToArray(), state.Revision, state.MoreOlder), keepPlace: true).ConfigureAwait(false);
    }

    // ---- Shared ----

    private async Task<HistoryOlderResult?> ReadOlderAsync(string chatId, HistoryPosition oldest, CancellationToken cancellationToken)
    {
        try
        {
            return await client.CallAsync<HistoryOlderParams, HistoryOlderResult>(ProtocolMethods.HistoryOlder,
                new(chatId, new DateTimeOffset(oldest.Ticks, TimeSpan.Zero), oldest.SortKey, oldest.Id, PageSize), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { return null; }
    }

    private static List<ChatMessage> Before(List<ChatMessage> messages, HistoryPosition before) =>
        messages.TakeWhile(message => HistoryPosition.Of(message).CompareTo(before) < 0).ToList();

    private static Page<ChatMessage> Newest(Entry copy) =>
        Page(copy.Messages.TakeLast(PageSize).ToList(), copy.Messages.Count > PageSize || copy.MoreOlder);

    private static Page<ChatMessage> Page(List<ChatMessage> rows, bool more) =>
        new(rows, more, more && rows.Count > 0 ? HistoryPosition.Cursor(rows[0]) : null, null);

    private void Trim(Entry copy)
    {
        (copy.Messages, var trimmed) = Kept(copy.Messages, MaxMessages);
        copy.MoreOlder |= trimmed;
    }

    // The newest messages a copy keeps, and whether older ones went.
    private static (List<ChatMessage> Messages, bool Trimmed) Kept(List<ChatMessage> messages, int keep) =>
        messages.Count <= keep ? (messages, false) : (messages.TakeLast(keep).ToList(), true);

    // Changed messages put in by id (a new one in order) and removed ones taken out. One older than the oldest held is
    // left to the page that holds it, unless nothing lies before the copy: then it is the whole conversation, and a
    // message the server found further back belongs in it.
    private static List<ChatMessage> Applied(List<ChatMessage> messages, IReadOnlyList<ChatMessage> changed, IReadOnlyList<string> removed, bool moreOlder)
    {
        if (changed.Count == 0 && removed.Count == 0) return messages;
        var gone = removed.ToHashSet(StringComparer.Ordinal);
        var oldest = messages.Count > 0 ? HistoryPosition.Of(messages[0]) : (HistoryPosition?)null;
        var byId = new Dictionary<string, ChatMessage>(StringComparer.Ordinal);
        foreach (var message in messages) if (!gone.Contains(message.Id)) byId[message.Id] = message;
        foreach (var message in changed)
        {
            if (gone.Contains(message.Id)) continue;
            if (moreOlder && !byId.ContainsKey(message.Id) && oldest is { } floor && HistoryPosition.Of(message).CompareTo(floor) < 0) continue;
            byId[message.Id] = message;
        }
        return Sorted(byId.Values);
    }

    private static List<ChatMessage> Sorted(IEnumerable<ChatMessage> messages) =>
        messages.DistinctBy(message => message.Id).OrderBy(HistoryPosition.Of).ToList();

    // Every 200 reads one line of counts, so a log says how many reads the copies took off the network. Caller holds
    // the gate.
    private void Count(ref int counter)
    {
        counter++;
        if ((local + synced + forwarded) % 200 != 0) return;
        try
        {
            log?.Invoke($"history copies local={local} synced={synced} forwarded={forwarded} applied={applied} missed={missed} held={copies.Count} " +
                $"recalled={recalled} followed_saved={followedSaved} save_failed={saveFailures}");
        }
        catch (Exception) { }
    }
}
