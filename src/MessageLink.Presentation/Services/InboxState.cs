using CommunityToolkit.Mvvm.ComponentModel;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// What the inbox shows as of one publish: every loaded conversation as the list shows it (read here, reads in flight), the merged rows added and
/// timed mutes settled. The conversation list filters and orders these; the counts and the pinned list are read from the same rows.
/// </summary>
public sealed class InboxSnapshot(ChatSummary[] rows, HashSet<string>? parents, Func<string, int> pinnedRank, bool multipleSources, int loaded)
{
    public IReadOnlyList<ChatSummary> Rows => rows;
    /// <summary>
    /// A merged conversation's member whose merged row is among <see cref="Rows"/>, so is shown through that row and never listed on its own, whatever
    /// a view's filters (the merged row is listed when a member matches, <see cref="InboxState.Matches"/>).
    /// </summary>
    public bool ShownThroughParent(ChatSummary chat) => chat.MergedIntoChatId is { } parent && parents?.Contains(parent) == true;
    /// <summary>A pinned conversation's place among the pinned (<see cref="InboxOrder"/>).</summary>
    public Func<string, int> PinnedRank { get; } = pinnedRank;
    /// <summary>Whether the rows come from more than one real account: a merged row's "local" account is not a service.</summary>
    public bool MultipleSources { get; } = multipleSources;
    /// <summary>How many conversations are loaded, merged rows not counted.</summary>
    public int Loaded { get; } = loaded;
}

/// <summary>Something the inbox has to say about loading: <see cref="Text"/>, or with none the list's own count of what it shows.</summary>
public sealed record InboxNotice(string? Text, bool Advisory)
{
    public static readonly InboxNotice Summary = new(null, true);
}

/// <summary>
/// The inbox's state: the conversations loaded, and the rules over them that every client of a server shares (the window, mlink and the
/// harness alike). It owns paging and following the server's rows, the merge projection, the mute and snooze clocks, reads in flight,
/// unread and the tray's list, the pinned list and its saved order. Services change it through its methods; it publishes one
/// <see cref="InboxSnapshot"/> per change (<see cref="Published"/>), at most once per <see cref="RedrawFlush"/> for batch work, and the
/// conversation list reconciles that into its rows.
/// </summary>
public sealed partial class InboxState(IChatReader reader, PrivateState? state = null, MergedConversations? merges = null, LabelStore? labels = null,
    ComposerDrafts? drafts = null, ReadHereMarks? readHere = null, IListFollower? follower = null, TimeProvider? clock = null) : ObservableObject, IDisposable
{
    public const int Cap = 2000;
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly List<ChatSummary> loaded = [];
    private readonly CancellationTokenSource lifetime = new();
    private int generation;
    private bool disposed;

    /// <summary>
    /// Every conversation loaded, before any view's filters narrow it. New chat suggests people from this rather than from the list's
    /// rows, so an unread-only or per-service view of the inbox does not quietly decide who New chat is allowed to offer.
    /// </summary>
    public IReadOnlyList<ChatSummary> AllLoadedChats => [.. loaded];
    /// <summary>
    /// <see cref="AllLoadedChats"/> as the list shows them: read here (the read-here marks, reads in flight), Mark unread counted. What the console names and
    /// lists; a read it is asked for reads the services' own rows, which say what each service still holds unread.
    /// </summary>
    public IReadOnlyList<ChatSummary> AllShownChats => [.. loaded.Select(Present)];

    /// <summary>
    /// The loaded conversation with <paramref name="chatId"/> across every scope, or null when not loaded: for a plain
    /// conversation, the service's own row (never the presented copy, so passing it back to <see cref="Include"/>
    /// cannot overwrite <c>loaded</c> with local read-here or in-flight read state); for a merged conversation, the
    /// snapshot's projected merged row once the inbox has loaded.
    /// </summary>
    public ChatSummary? FindLoaded(string chatId)
    {
        if (!MergedConversations.IsMerged(chatId))
        {
            foreach (var row in loaded)
                if (row.Id == chatId) return row;
            return null;
        }
        var current = Snapshot;
        if (current.Loaded == 0) return null;
        foreach (var row in current.Rows)
            if (row.Id == chatId) return row;
        return null;
    }

    /// <summary>
    /// The first account this PC is signed in as on a service, as that service itself names it. Every provider already
    /// marks the account's own participant in a conversation — Google Messages from <c>IsMe</c>, Messenger and
    /// Instagram from their <c>self</c> flag — so this needs no call, no new protocol field and nothing kept in
    /// sync with a sign-in. What it cannot do is answer before that service has loaded a conversation, and a
    /// service with none returns null rather than a guess. Only the first account's conversations answer: an added
    /// account's would name the first account's row after the added one, and the server names added accounts itself.
    /// </summary>
    public ChatParticipant? FirstAccountSelfOn(string network)
    {
        foreach (var chat in loaded)
        {
            if (!string.Equals(chat.Network, network, StringComparison.OrdinalIgnoreCase)) continue;
            if (MessageLink.Core.Messaging.AccountNamespace.KeyOf(chat.Id) is not null) continue;
            foreach (var person in chat.Participants)
                if (person.IsSelf == true) return person;
        }
        return null;
    }

    /// <summary>Reported rather than logged: this module is shared presentation and knows nothing about where a log lives.</summary>
    public event EventHandler<string>? Allocated;
    private void Report(string line) => Allocated?.Invoke(this, line);

    // ---- Publishing ----
    //
    // Presenting every loaded conversation, projecting the merges and reconciling the list is too much to do once per changed conversation in a batch
    // of realtime events. Batch work (a realtime batch, the preview fill) asks through PublishBatch, which publishes at most once per RedrawFlush and
    // never later than that.
    //
    // It is not a scope shared by every caller: one that flushed only when the next change arrived would let a preview fill waiting on a slow history
    // read hold everybody's redraw, so a new conversation, a delete, a pin or a conversation revealed from a notification would sit undrawn until that
    // unrelated read came back. Everything else publishes at once, except inside PublishOnce, which publishes once on its way out.

    /// <summary>Raised with each snapshot, before the counts and the pinned list it changes are announced.</summary>
    public event EventHandler<InboxSnapshot>? Published;
    /// <summary>A row's content changed without its place in the order or the counts, which wait for the batch: the row as the list shows it.</summary>
    public event EventHandler<ChatSummary>? RowChanged;
    /// <summary>The last snapshot published.</summary>
    public InboxSnapshot Snapshot { get; private set; } = new([], null, static _ => int.MaxValue, false, 0);

    private int holdDepth;
    private bool publishWanted, flushScheduled;
    private long lastPublish;
    public static readonly TimeSpan RedrawFlush = TimeSpan.FromMilliseconds(300);
    /// <summary>How long batch work must have waited before a redraw inside it is reported (NoteWaitingRedraw). Settable for the offline checks.</summary>
    public TimeSpan WaitingRedrawReport { get; init; } = TimeSpan.FromSeconds(1);
    // The interface thread this inbox was made on, which the trailing publish comes back to. Without one (the offline checks have no interface
    // thread) there is no timer, and batch work is published as its batch ends.
    private readonly SynchronizationContext? home = SynchronizationContext.Current;

    /// <summary>
    /// Publishes again now: something the snapshot is drawn from changed outside the rows (the merges, the labels, a view's filter), or the caller
    /// wants the clocks read again.
    /// </summary>
    public void Publish()
    {
        if (holdDepth > 0) { publishWanted = true; return; }
        // A scope shared with batch work would leave this one undrawn; see NoteWaitingRedraw.
        if (System.Diagnostics.Stopwatch.GetElapsedTime(lastPublish) < RedrawFlush) NoteWaitingRedraw();
        PublishNow();
    }

    /// <summary>Holds every publish asked for until the returned scope ends, then publishes once.</summary>
    public PublishScope PublishOnce() => new(this);
    public readonly struct PublishScope : IDisposable
    {
        private readonly InboxState owner;
        internal PublishScope(InboxState owner) { this.owner = owner; owner.holdDepth++; }
        public void Dispose() { if (--owner.holdDepth == 0 && owner.publishWanted) owner.PublishNow(); }
    }

    private void PublishNow()
    {
        publishWanted = false;
        var building = UiActivity.Start();
        try { PublishCore(); }
        finally { lastPublish = System.Diagnostics.Stopwatch.GetTimestamp(); UiActivity.Rebuild(building); }
    }
    private void PublishBatch()
    {
        var since = System.Diagnostics.Stopwatch.GetElapsedTime(lastPublish);
        if (holdDepth == 0 && since >= RedrawFlush) { PublishNow(); return; }
        publishWanted = true;
        if (flushScheduled || disposed || home is null) return;
        flushScheduled = true;
        _ = FlushAsync(RedrawFlush - since);
    }
    private async Task FlushAsync(TimeSpan wait)
    {
        try { await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        // Posted rather than resumed, so the publish is on the interface thread even if a batch was started off it.
        home!.Post(_ =>
        {
            flushScheduled = false;
            if (!publishWanted || disposed) return;
            NoteWaitingRedraw();
            PublishNow();
        }, null);
    }
    // One row's content, without publishing the whole inbox for it. What a conversation says can be shown the moment it is read; where it belongs in
    // the order and what it does to the counts can wait for the batch.
    private void ShowRow(ChatSummary chat) => RowChanged?.Invoke(this, Present(chat));

    // Batch work under way, by kind: how many are running and when the earliest of them began. Several preview fills can
    // run at once, so one start time per kind would be overwritten by a later fill while an earlier one still waited.
    private sealed class RunningBatches(string kind)
    {
        public readonly string Kind = kind;
        public int Count;
        public long Since;
        public bool Reported;
    }
    private readonly RunningBatches eventBatches = new("events"), previewBatches = new("previews");
    private static void Begin(RunningBatches batches)
    {
        if (batches.Count++ > 0) return;
        batches.Since = System.Diagnostics.Stopwatch.GetTimestamp(); batches.Reported = false;
    }
    private static void End(RunningBatches batches) { if (batches.Count > 0) batches.Count--; }
    // A publish inside RedrawFlush of the last one, while batch work has waited a second or more, is one a scope shared
    // with that work would leave undrawn until it finished. Said once per waiting stretch, with how long it had waited: fixed text
    // and a timing only, which the app writes to its log.
    private void NoteWaitingRedraw()
    {
        foreach (var batches in (ReadOnlySpan<RunningBatches>)[eventBatches, previewBatches])
        {
            if (batches.Count == 0 || batches.Reported) continue;
            var waited = System.Diagnostics.Stopwatch.GetElapsedTime(batches.Since);
            if (waited < WaitingRedrawReport) continue;
            batches.Reported = true;
            Report($"list redraw flushed during a waiting batch kind={batches.Kind} waited_ms={(long)waited.TotalMilliseconds}");
        }
    }

    private void PublishCore()
    {
        // Presented once and handed on to the unread count and the pinned list, rather than each of them walking and
        // presenting the loaded conversations again and a publish reading every conversation three times over.
        // The loaded rows are the services' own, so they say which conversations read here the service has caught up with.
        readHere?.Settle(loaded);
        var presentedRows = new ChatSummary[loaded.Count];
        for (var i = 0; i < loaded.Count; i++) presentedRows[i] = Present(loaded[i]);
        var projected = merges is not null ? merges.Project(presentedRows, Present) : presentedRows;
        var presented = SettleMutes(projected is ChatSummary[] array ? array : [.. projected]);
        // Keep members visible if the parent has not yet been paged in, so no history becomes unreachable.
        HashSet<string>? parentIds = null;
        for (var i = 0; i < presented.Length; i++)
            if (presented[i].MemberChatIds.Count > 0) (parentIds ??= new(StringComparer.Ordinal)).Add(presented[i].Id);
        var snapshot = new InboxSnapshot(presented, parentIds, BuildPinnedRank(), CountSources(), loaded.Count);
        Snapshot = snapshot;
        Published?.Invoke(this, snapshot);
        UpdatePinned(snapshot);
        UpdateUnread(snapshot);
        UpdateMuteExpiry(presented);
        if (lapsedGroupMutes.Count > 0) MergedMutesLapsed?.Invoke(this, [.. lapsedGroupMutes]);
    }

    private const string MergedAccountId = "local";
    private bool CountSources()
    {
        string? first = null;
        for (var i = 0; i < loaded.Count; i++)
        {
            var account = loaded[i].AccountId;
            if (account == MergedAccountId) continue;
            if (first is null) first = account;
            else if (!string.Equals(first, account, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    // ---- Unread ----

    public event EventHandler? UnreadChatsChanged;
    /// <summary>Unread conversations in every view, muted and archived ones included and spam left out (taskbar and tray badge; <see cref="ShownUnread"/>).</summary>
    public int UnreadChatCount { get; private set; }
    /// <summary>
    /// The conversations <see cref="UnreadChatCount"/> counts, newest first, at most <see cref="UnreadChatsShown"/> of
    /// them (the tray menu lists these). The same rows by the same test, so the list and the number never disagree.
    /// </summary>
    public IReadOnlyList<ChatSummary> UnreadChats { get; private set; } = [];
    public const int UnreadChatsShown = 10;

    private void UpdateUnread(InboxSnapshot snapshot)
    {
        // A merged conversation's members count through its row, unless that row is not paged in yet.
        var unread = new List<ChatSummary>();
        foreach (var c in snapshot.Rows)
            if (ShownUnread.CountsShown(c) && !snapshot.ShownThroughParent(c)) unread.Add(c);
        ChatSummary[] shown;
        if (unread.Count == 0) shown = [];
        else
        {
            unread.Sort(static (a, b) =>
            {
                var time = Nullable.Compare(b.LastActivity, a.LastActivity);
                return time != 0 ? time : string.CompareOrdinal(a.Id, b.Id);
            });
            var take = Math.Min(unread.Count, UnreadChatsShown);
            shown = new ChatSummary[take];
            unread.CopyTo(0, shown, 0, take);
        }
        // A conversation replacing another in the list with the count unchanged is still a change to what the tray shows.
        var same = unread.Count == UnreadChatCount && shown.Length == UnreadChats.Count;
        for (var i = 0; same && i < shown.Length; i++)
            if (!string.Equals(shown[i].Id, UnreadChats[i].Id, StringComparison.Ordinal)) same = false;
        UnreadChats = shown;
        if (same) return;
        UnreadChatCount = unread.Count;
        UnreadChatsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// How many conversations from one service (or one account) are waiting to be read, by the rule
    /// <see cref="UnreadChatCount"/> uses (<see cref="ShownUnread"/>), for the Services menu. A merged conversation's members count under their own
    /// service, as the filtered list shows them. Naming no service or account is the whole inbox, and gives <see cref="UnreadChatCount"/> itself.
    /// </summary>
    public int UnreadCountFor(string? accountId, string? network)
    {
        if (accountId is null && network is null) return UnreadChatCount;
        var count = 0;
        foreach (var chat in Snapshot.Rows)
        {
            if (chat.MemberChatIds.Count > 0) continue;
            if (accountId is not null && chat.AccountId != accountId) continue;
            if (network is not null && !string.Equals(chat.Network, network, StringComparison.OrdinalIgnoreCase)) continue;
            if (ShownUnread.CountsShown(chat)) count++;
        }
        return count;
    }

    // ---- Mutes ----

    // The latest moment ExpireMutes was told had come. A publish reads the clock itself too; this is for a caller whose
    // moment runs ahead of it (the timer fires on time, the offline checks pass a moment of their own).
    private DateTimeOffset mutesSettledThrough = DateTimeOffset.MinValue;
    private DateTimeOffset MuteNow() { var now = clock.GetUtcNow(); return now > mutesSettledThrough ? now : mutesSettledThrough; }
    // A timed mute whose moment has come is no mute, whether it was read before its moment (the saved list, a row read
    // an hour ago) or belongs to a merged conversation, whose moment is carried onto its row here.
    private ChatSummary[] SettleMutes(ChatSummary[] presented)
    {
        var now = MuteNow();
        lapsedGroupMutes.Clear();
        for (var i = 0; i < presented.Length; i++)
        {
            var chat = presented[i];
            var merged = MergedConversations.IsMerged(chat.Id) && merges is not null;
            var until = merged ? merges!.MutedUntil(chat.Id) : chat.MutedUntil;
            if (until is { } end && end <= now)
            {
                presented[i] = chat with { IsMuted = false, MutedUntil = null };
                if (merged) lapsedGroupMutes.Add(chat.Id);
            }
            else if (!chat.IsMuted) { if (chat.MutedUntil is not null) presented[i] = chat with { MutedUntil = null }; }
            else if (chat.MutedUntil != until) presented[i] = chat with { MutedUntil = until };
        }
        return presented;
    }

    // Merged conversations the last publish showed unmuted because their timed mute had ended while their saved group
    // still says muted.
    private readonly List<string> lapsedGroupMutes = [];
    /// <summary>
    /// Raised after a publish that showed merged conversations unmuted because their timed mute had ended while their saved
    /// group still says muted: at the moment itself, or at the first publish after a restart when it ended while the app was
    /// closed. The row reads the end, but the chat console, its typing line and repeat reminders read the group's own Muted,
    /// so the handler settles the group (<see cref="MergedConversations.SetAsync"/> clears an ended mute). Raised again at
    /// each publish until the group is settled.
    /// </summary>
    public event EventHandler<IReadOnlyList<string>>? MergedMutesLapsed;
    /// <summary>The nearest moment a timed mute on a loaded conversation ends; null when none is waiting to.</summary>
    public DateTimeOffset? NextMuteExpiry { get; private set; }
    private void UpdateMuteExpiry(ChatSummary[] presented)
    {
        DateTimeOffset? next = null;
        foreach (var chat in presented)
            if (chat is { IsMuted: true, MutedUntil: { } until } && (next is null || until < next)) next = until;
        if (next == NextMuteExpiry) return;
        NextMuteExpiry = next;
        OnPropertyChanged(nameof(NextMuteExpiry));
    }

    /// <summary>
    /// Shows every timed mute whose moment has come as unmuted, which also counts its unread conversation again, and
    /// returns how many there were. The ids of single conversations among them are added to <paramref name="expired"/>,
    /// for their saved mute to be cleared; merged ones are reported by <see cref="MergedMutesLapsed"/> from the publish.
    /// </summary>
    public int ExpireMutes(DateTimeOffset now, ICollection<string>? expired = null)
    {
        if (now > mutesSettledThrough) mutesSettledThrough = now;
        var count = 0;
        for (var i = 0; i < loaded.Count; i++)
        {
            if (loaded[i] is not { IsMuted: true, MutedUntil: { } until } chat || until > now) continue;
            loaded[i] = chat with { IsMuted = false, MutedUntil = null };
            if (!MergedConversations.IsMerged(chat.Id)) expired?.Add(chat.Id);
            count++;
        }
        // A merged conversation's moment lives in its group; its row was presented muted at the last publish.
        foreach (var chat in Snapshot.Rows)
            if (MergedConversations.IsMerged(chat.Id) && chat is { IsMuted: true, MutedUntil: { } end } && end <= now) count++;
        if (count > 0 || NextMuteExpiry <= now) Publish();
        return count;
    }

    // ---- Pinned ----

    public event EventHandler? PinnedChatsChanged;
    private string pinnedSignature = "";
    private readonly List<string> pinnedOrder = [];
    private string? pinnedOrderProfile;
    /// <summary>Pinned inbox conversations in list order, regardless of any view or filter (Ctrl+1–9, jump list).</summary>
    public IReadOnlyList<ChatSummary> PinnedChats { get; private set; } = [];
    /// <summary>
    /// Every conversation the inbox shows, pinned or not, whatever the current view or filter: what the taskbar jump list's
    /// suggestions are chosen from (ConversationSuggestions). Updated with <see cref="PinnedChats"/>, without an event of its own.
    /// </summary>
    public IReadOnlyList<ChatSummary> InboxChats { get; private set; } = [];
    /// <summary>The saved pin order, by conversation id, including ids not loaded now.</summary>
    public IReadOnlyList<string> PinnedOrderIds => [.. pinnedOrder];

    private void UpdatePinned(InboxSnapshot snapshot)
    {
        var inbox = new List<ChatSummary>(snapshot.Rows.Count);
        List<ChatSummary>? pinned = null;
        foreach (var c in snapshot.Rows)
        {
            if (c.IsArchived || c.IsSpam || ShownUnread.IsQuietCall(c) || snapshot.ShownThroughParent(c)) continue;
            inbox.Add(c);
            if (c.IsPinned) (pinned ??= []).Add(c);
        }
        InboxChats = inbox.ToArray();
        PinnedChats = pinned is null ? [] : InboxOrder.Of(pinned, snapshot.PinnedRank).ToArray();
        var signature = PinnedChats.Count == 0 ? "" : string.Join("\n", PinnedChats.Select(c => c.Id + "\t" + c.Title));
        if (signature == pinnedSignature) return;
        pinnedSignature = signature;
        PinnedChatsChanged?.Invoke(this, EventArgs.Empty);
    }
    private Func<string, int> BuildPinnedRank()
    {
        if (pinnedOrder.Count == 0) return static _ => int.MaxValue;
        var ranks = new Dictionary<string, int>(pinnedOrder.Count, StringComparer.Ordinal);
        for (var i = 0; i < pinnedOrder.Count; i++) ranks.TryAdd(pinnedOrder[i], i);
        return id => ranks.TryGetValue(id, out var rank) ? rank : int.MaxValue;
    }
    private int PinnedRank(string id)
    {
        var index = pinnedOrder.IndexOf(id);
        return index < 0 ? int.MaxValue : index;
    }
    private async Task<string[]> ReadPinnedOrderAsync(string profile, CancellationToken token)
    {
        try
        {
            var saved = await state!.ReadAsync<string[]>(profile, MessageLink.Protocol.SharedCategories.PinnedOrder.Category, MessageLink.Protocol.SharedCategories.PinnedOrder.Row!).ConfigureAwait(false) ?? [];
            token.ThrowIfCancellationRequested();
            return [.. saved.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)];
        }
        catch (OperationCanceledException) { throw; }
        catch { return []; }
    }
    private void ApplyPinnedOrder(string profile, string[] order)
    {
        if (profile == pinnedOrderProfile) return;
        pinnedOrder.Clear();
        pinnedOrder.AddRange(order);
        pinnedOrderProfile = profile;
    }
    private async Task EnsurePinnedOrderAsync(CancellationToken token, bool reload = false)
    {
        if (state is null) return;
        var profile = await state.ProfileAsync();
        if (profile is null || profile == pinnedOrderProfile && !reload) return;
        var saved = await ReadPinnedOrderAsync(profile, token);
        pinnedOrder.Clear();
        pinnedOrder.AddRange(saved);
        pinnedOrderProfile = profile;
    }
    private async Task SavePinnedOrderAsync()
    {
        if (state is null || pinnedOrderProfile is null) return;
        try { await state.WriteAsync(pinnedOrderProfile, MessageLink.Protocol.SharedCategories.PinnedOrder.Category, MessageLink.Protocol.SharedCategories.PinnedOrder.Row!, pinnedOrder.ToArray()); }
        catch { }
    }

    /// <summary>
    /// Takes the conversations the test matches out of the saved pin order, which is the one copy of it: changed here,
    /// saved and shown. Returns how many ids went.
    /// </summary>
    public async Task<int> ForgetPinnedAsync(Func<string, bool> matches)
    {
        await EnsurePinnedOrderAsync(CancellationToken.None);
        var removed = pinnedOrder.RemoveAll(id => matches(id));
        if (removed == 0) return 0;
        Publish();
        await SavePinnedOrderAsync();
        return removed;
    }

    /// <summary>Moves a pinned conversation before or after another in the pinned order, saved and shown. False when either is not pinned.</summary>
    public bool MovePinnedChat(string chatId, string targetId, bool after)
    {
        if (chatId == targetId) return false;
        var ordered = InboxOrder.Of((merges?.Project(loaded) ?? loaded).Where(c => c.IsPinned && !c.IsArchived && !c.IsSpam && c.MergedIntoChatId is null), PinnedRank)
            .Select(c => c.Id).Distinct(StringComparer.Ordinal).ToList();
        if (!ordered.Remove(chatId)) return false;
        var target = ordered.IndexOf(targetId);
        if (target < 0) return false;
        ordered.Insert(target + (after ? 1 : 0), chatId);
        foreach (var unseen in pinnedOrder.Where(id => !ordered.Contains(id, StringComparer.Ordinal)).ToArray()) ordered.Add(unseen);
        pinnedOrder.Clear(); pinnedOrder.AddRange(ordered);
        Publish();
        _ = SavePinnedOrderAsync();
        return true;
    }

    /// <summary>
    /// After a restore added saved rows under the profile already loaded: merged conversations, labels and the pinned
    /// order are read again, because each is held in memory once loaded and its next change would write that copy over
    /// what was restored. A restore adds merges and labels independently, so labels on conversations that are now
    /// merged move to the merged row, as merging by hand moves them. Returns how many merged rows took labels over.
    /// </summary>
    public async Task<int> ReloadRestoredAsync()
    {
        if (merges is not null) await merges.ReloadAsync();
        if (labels is not null) await labels.ReloadAsync();
        var relabelled = 0;
        if (labels is { IsAvailable: true } && merges is not null)
            foreach (var id in merges.GroupIds)
                if (labels.Follow(id, MembershipMove.Joined, merges.Members(id).Select(member => member.Id))) relabelled++;
        await EnsurePinnedOrderAsync(CancellationToken.None, reload: true);
        Publish();
        return relabelled;
    }

    // ---- Settings made here ----

    /// <summary>A snooze is a local moment rather than a setting, so it has its own applier. Null ends it.</summary>
    public void ApplySnooze(string chatId, DateTimeOffset? until)
    {
        var changed = false;
        for (var i = 0; i < loaded.Count; i++)
        {
            var chat = loaded[i];
            if (chat.Id != chatId && !chat.MemberChatIds.Contains(chatId)) continue;
            loaded[i] = chat with { SnoozedUntil = until }; changed = true;
        }
        if (changed) Publish();
    }
    /// <summary>A mute set from this PC, with the moment a timed one ends (null: until turned off). Unmuting clears the moment.</summary>
    public void ApplyMute(string chatId, bool muted, DateTimeOffset? until)
    {
        var changed = false;
        for (var i = 0; i < loaded.Count; i++)
        {
            if (loaded[i].Id != chatId) continue;
            loaded[i] = loaded[i] with { IsMuted = muted, MutedUntil = muted ? until : null }; changed = true;
        }
        if (changed) Publish();
    }

    public void ApplyLocalSetting(string chatId, ChatSetting setting, bool value)
    {
        for (var i = 0; i < loaded.Count; i++)
        {
            var chat = loaded[i];
            if (chat.Id != chatId) continue;
            // Muted from here without a moment is muted until turned off, and unmuted is no mute at all: either way no end.
            loaded[i] = setting switch { ChatSetting.Pinned => chat with { IsPinned = value }, ChatSetting.Muted => chat with { IsMuted = value, MutedUntil = null }, ChatSetting.Archived => chat with { IsArchived = value },
                ChatSetting.MarkedUnread => chat with { IsMarkedUnread = value }, ChatSetting.Spam => chat with { IsSpam = value }, _ => chat };
        }
        if (setting == ChatSetting.Pinned)
        {
            pinnedOrder.Remove(chatId);
            if (value) pinnedOrder.Insert(0, chatId);
            _ = SavePinnedOrderAsync();
        }
        Publish();
    }

    /// <summary>
    /// Adds a conversation no page has loaded yet (a new conversation, one opened from outside the list), or replaces the loaded row,
    /// keeping its pin and mute: they are local preferences the service's summary doesn't carry.
    /// </summary>
    public void Include(ChatSummary chat)
    {
        if (MergedConversations.IsMerged(chat.Id)) { Publish(); return; }
        var index = loaded.FindIndex(c => c.Id == chat.Id);
        if (index >= 0) loaded[index] = chat with { IsPinned = loaded[index].IsPinned, IsMuted = loaded[index].IsMuted };
        else loaded.Add(chat);
        // A newly created empty conversation may not yet appear in the phone's inbox response.
        Publish();
    }

    // A conversation New chat opened can be missing from the phone's first inbox page (an empty new chat, an old thread);
    // kept through a full reload so it doesn't vanish and reappear.
    private string? keptId;
    /// <summary>Keeps the loaded row with this id through every full reload until another is kept; null keeps none.</summary>
    public void KeepThroughReloads(string? chatId) => keptId = chatId;

    public void RemoveChat(string chatId)
    {
        HoldRemoval(chatId);
        if (loaded.RemoveAll(c => c.Id == chatId) == 0) return;
        Publish();
        _ = SaveLoadedAsync();
    }

    /// <summary>
    /// Drops the loaded rows the test matches, with everything remembered about them, and saves the list. A load or event
    /// batch under way is abandoned, so it cannot put a dropped row back from an older read. Returns how many rows went.
    /// </summary>
    public int ForgetRows(Func<string, bool> matches)
    {
        Interlocked.Increment(ref generation);
        ClearWarmedSaved();
        request?.Cancel(); IsBusy = false; IsListLoading = false;
        var removed = loaded.RemoveAll(chat => matches(chat.Id));
        // The follower lets go of them too, or the next whole read of what it holds would bring them back.
        follower?.Forget(matches);
        foreach (var id in previewAttempts.Keys.Where(matches).ToArray()) previewAttempts.Remove(id);
        foreach (var id in previewFallbacks.Keys.Where(matches).ToArray()) previewFallbacks.Remove(id);
        foreach (var id in localReads.Keys.Where(matches).ToArray()) localReads.Remove(id);
        readHere?.Forget(matches);
        foreach (var id in heldRemovals.Keys.Where(matches).ToArray()) heldRemovals.Remove(id);
        foreach (var id in rowWork.Keys.Where(matches).ToArray()) rowWork.Remove(id);
        if (keptId is { } kept && matches(kept)) keptId = null;
        cursors.Clear(); cursor = null; HasMore = false; restartPaging = false;
        Publish();
        SaveLoadedSoon();
        return removed;
    }

    // A deferred write that has not happened yet is not worth keeping the app open for: the cache is a
    // convenience for the next launch and the state it would have written is a second old at most.
    // Marked disposed first, so a late PublishBatch never asks the disposed lifetime for its token.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true; Interlocked.Increment(ref generation); ClearWarmedSaved(); lifetime.Cancel(); request?.Dispose(); lifetime.Dispose();
    }
}
