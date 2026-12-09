using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

// Loading the inbox: as a client of a server it holds what its follower (IListFollower) says the server's rows are, read through its reader's
// decorators; with no server (the sample conversations, the probes) it reads its reader's pages.
public sealed partial class InboxState
{
    // A followed list's rows are saved by its follower, with where they stand in the server's feed.
    private readonly SavedChatList? savedList = state is null || follower is not null ? null : new SavedChatList(state);
    private readonly HashSet<string> cursors = [];
    private CancellationTokenSource? request;
    private string? cursor;

    private bool isBusy, isListLoading, hasMore;
    /// <summary>A load or an event batch is under way; the feed waits for it to end before handing over the next.</summary>
    public bool IsBusy { get => isBusy; private set => SetProperty(ref isBusy, value); }
    /// <summary>The list says it is loading (a load somebody chose, or one with nothing on screen yet).</summary>
    public bool IsListLoading { get => isListLoading; private set => SetProperty(ref isListLoading, value); }
    /// <summary>A service has older conversations to page in (a list with no server).</summary>
    public bool HasMore { get => hasMore; private set => SetProperty(ref hasMore, value); }

    /// <summary>What the inbox has to say about loading: a warning, a failure, or a note that replaces the list's own count for a while.</summary>
    public event EventHandler<InboxNotice>? Notice;
    private void Say(string text) => Notice?.Invoke(this, new(text, false));
    private void Advise(string text) => Notice?.Invoke(this, new(text, true));

    /// <summary>Raised with the conversations a realtime batch brought a new message to (merged conversations' members by their own ids).</summary>
    public event EventHandler<IReadOnlyList<string>>? NewMessages;

    // The app refreshes the list on its own at launch and whenever a service connects, and a bar moving over a list that
    // is already on screen tells the user nothing. Only a refresh they chose says it is loading, or one with no list to
    // show yet (see LoadAsync).
    /// <summary>Loads the newest conversations again, saying so when <paramref name="announce"/> (or when there is nothing on screen to read meanwhile).</summary>
    public Task RefreshAsync(bool announce) => LoadAsync(true, announce);
    /// <summary>A refresh somebody chose, which says it is loading; nothing while a load is under way.</summary>
    public Task RefreshChosenAsync() => IsBusy ? Task.CompletedTask : LoadAsync(true);
    // A service that hands back a page it already gave has nothing more to give from where paging stands, so Load more
    // conversations then starts again from the newest page.
    private bool restartPaging;
    /// <summary>Pages in older conversations.</summary>
    public Task LoadMoreAsync() => LoadAsync(restartPaging);

    // Pre-warmed saved inbox and metadata read off the interface thread during launch (WarmSavedAsync), consumed once by LoadSavedAsync or LoadAsync.
    private sealed record WarmedSaved(int Version, string Profile, string[] PinnedOrder, long? DraftsMs, ChatSummary[]? Rows);
    private readonly object warmGate = new();
    private Task<WarmedSaved?>? warmedSaved;

    private void ClearWarmedSaved() { lock (warmGate) warmedSaved = null; }

    /// <summary>
    /// Begins reading the saved conversation list and its metadata (merges, labels, pins, read-here marks and drafts) off
    /// the interface thread, so a launch can draw the cached inbox as soon as the window finishes loading.
    /// </summary>
    public Task WarmSavedAsync()
    {
        if (state is null || disposed) return Task.CompletedTask;
        lock (warmGate)
        {
            if (warmedSaved is not null) return warmedSaved;
            var version = Volatile.Read(ref generation);
            return warmedSaved = Task.Run(() => ReadSavedCoreAsync(version, lifetime.Token), CancellationToken.None);
        }
    }

    private async Task<WarmedSaved?> ReadSavedCoreAsync(int version, CancellationToken token)
    {
        if (state is null || version != Volatile.Read(ref generation)) return null;
        try
        {
            var profile = await state.ProfileAsync().ConfigureAwait(false);
            if (profile is null || version != Volatile.Read(ref generation)) return null;
            var mergesTask = merges is not null ? merges.EnsureLoadedAsync() : Task.CompletedTask;
            var labelsTask = labels is not null ? labels.EnsureLoadedAsync() : Task.CompletedTask;
            var readHereTask = readHere is not null ? readHere.EnsureLoadedAsync() : Task.CompletedTask;
            var pinnedTask = ReadPinnedOrderAsync(profile, token);
            var draftsTask = LoadDraftsAsync(profile);
            Task<ChatSummary[]?> rowsTask;
            if (follower is not null)
            {
                var recallTask = follower.WarmAsync(token);
                rowsTask = Task.Run(async () =>
                {
                    await Task.WhenAll(mergesTask, recallTask).ConfigureAwait(false);
                    return (ChatSummary[]?)await HeldRowsAsync(token).ConfigureAwait(false);
                }, CancellationToken.None);
            }
            else
            {
                rowsTask = savedList!.ReadAsync(profile);
            }
            await Task.WhenAll(mergesTask, labelsTask, readHereTask, pinnedTask, draftsTask, rowsTask).ConfigureAwait(false);
            return new WarmedSaved(version, profile, await pinnedTask.ConfigureAwait(false), await draftsTask.ConfigureAwait(false), await rowsTask.ConfigureAwait(false));
        }
        catch { return null; }
    }

    /// <summary>
    /// Draws the saved conversation list if it has not been loaded yet, consuming any pre-warmed read started by
    /// <see cref="WarmSavedAsync"/> without waiting for a server or provider connection.
    /// </summary>
    public async Task<bool> LoadSavedAsync(CancellationToken cancellationToken = default)
    {
        if (loaded.Count > 0 || state is null || disposed) return loaded.Count > 0;
        Task<WarmedSaved?>? warmTask;
        lock (warmGate)
        {
            warmedSaved ??= Task.Run(() => ReadSavedCoreAsync(Volatile.Read(ref generation), lifetime.Token), CancellationToken.None);
            warmTask = warmedSaved;
        }
        var warm = cancellationToken.CanBeCanceled ? await warmTask.WaitAsync(cancellationToken) : await warmTask;
        lock (warmGate) if (ReferenceEquals(warmedSaved, warmTask)) warmedSaved = null;
        if (warm is null || warm.Version != generation || loaded.Count > 0 || disposed) return loaded.Count > 0;
        ApplyPinnedOrder(warm.Profile, warm.PinnedOrder);
        if (warm.Rows is not null && (warm.Rows.Length > 0 || follower is null))
        {
            loaded.AddRange(warm.Rows.Take(Cap).Select(ReceiptRules.FromSaved));
            Publish();
            Advise("Cached conversations · checking for updates…");
        }
        if (warm.DraftsMs is { } ms) ReportDrafts(ms);
        return loaded.Count > 0;
    }

    // announce: whether the list says it is loading. A refresh somebody asked for should; one the app decided to
    // do on its own should not — the bar appearing over a conversation list nobody touched reads as something being
    // wrong, and the reconciliation that needs this is invisible when it finds nothing, which is most of the time.
    private async Task LoadAsync(bool refresh, bool announce = true)
    {
        if (IsBusy) return;
        var version = generation;
        request?.Dispose();
        request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = request.Token;
        IsBusy = true;
        IsListLoading = announce;
        Advise(refresh ? "Loading conversations…" : "Loading more conversations…");
        try
        {
            if (refresh && loaded.Count == 0 && state is not null)
                await LoadSavedAsync(token);
            if (version != generation) return;
            if (merges is not null) await merges.EnsureLoadedAsync();
            if (labels is not null) await labels.EnsureLoadedAsync();
            await EnsurePinnedOrderAsync(token);
            // Before the cached rows are drawn, so a conversation read here privately is never drawn unread first.
            if (readHere is not null) await readHere.EnsureLoadedAsync();
            // A list that was not read from the cache (no profile then, or rows already loaded) still gets its drafts once.
            if (drafts is not null && drafts.Profile is null && state is not null && await state.ProfileAsync() is { } signedIn)
            {
                var draftsMs = await LoadDraftsAsync(signedIn);
                if (version != generation) return;
                if (drafts.HasAny) Publish();
                if (draftsMs is { } ms) ReportDrafts(ms);
            }
            // Nothing on screen to read meanwhile: an empty list is worth explaining whoever started the load.
            if (!announce && loaded.Count == 0) IsListLoading = true;
            if (follower is not null)
            {
                // Caught up from where the follower stands: every row the server keeps is held, so there is never more to load.
                await FollowAsync([], true, version, token);
                if (version != generation) return;
                await ClaimUnownedDraftsAsync();
                if (loaded.Count >= Cap) Advise("Showing the 2,000 most recent conversations.");
                return;
            }
            var page = await reader.GetChatsAsync(refresh ? null : cursor, token);
            if (version != generation) return;
            // What each row already says, for KeepKnownPreview: a refresh empties the list before adding the page back.
            var known = new Dictionary<string, ChatSummary>(StringComparer.Ordinal);
            foreach (var chat in loaded) known.TryAdd(chat.Id, chat);
            if (refresh) { ReplaceLoaded(PartialChatPages.Preserve(loaded, page).ToArray()); cursors.Clear(); restartPaging = false; }
            foreach (var chat in WithoutHeldRemovals(page.Items))
            {
                var index = loaded.FindIndex(c => c.Id == chat.Id);
                if (index >= 0) loaded[index] = KeepKnownPreview(chat, loaded[index]);
                else if (loaded.Count < Cap) loaded.Add(KeepKnownPreview(chat, known.GetValueOrDefault(chat.Id)));
            }
            var repeated = page.HasMore && (page.OldestCursor is null || !cursors.Add(page.OldestCursor));
            cursor = page.OldestCursor;
            restartPaging = repeated;
            HasMore = page.HasMore && loaded.Count < Cap;
            Publish();
            await ClaimUnownedDraftsAsync();
            if (page.Warning is { Length: > 0 }) Say(page.Warning);
            _ = FillMissingPreviewsAsync(token);
            if (repeated && HasMore) Say("Couldn't load more conversations. Choose Load more conversations to try again.");
            else if (loaded.Count >= Cap) Advise("Showing the 2,000 most recent conversations.");
            await SaveLoadedAsync();
        }
        catch (OperationCanceledException) { }
        catch (BackendException ex) { if (version == generation) Say(ex.Message + (loaded.Count > 0 ? " Previously loaded conversations may be out of date." : "")); }
        catch (Exception) { if (version == generation) Say("Could not load conversations. Check the connection and try again."); }
        finally { if (version == generation) { IsBusy = false; IsListLoading = false; } }
    }

    /// <summary>Applies a realtime batch: what the follower says changed, or with no server a full pass reading the first page again.</summary>
    public async Task ApplyEventsAsync(IReadOnlyList<RealtimeEvent> events, bool full, CancellationToken token)
    {
        var version = generation;
        IsBusy = true;
        try { await ApplyEventsCoreAsync(events, full, token); }
        finally { if (version == generation) IsBusy = false; }
        if (version != generation || full) return;
        List<string>? arrived = null;
        foreach (var e in events)
            if (e.Kind == RealtimeKind.MessageChanged && e.IsNewMessage == true && e.ChatId is { } id) (arrived ??= []).Add(id);
        if (arrived is not null) NewMessages?.Invoke(this, arrived);
    }

    /// <summary>The follower has rows waiting (the server's row events, which come with no realtime event of their own): take them with
    /// <see cref="TakeRowsAsync"/>. Raised on any thread; never for an inbox with no server.</summary>
    public event EventHandler? RowsWaiting
    {
        add { if (follower is not null) follower.Waiting += value; }
        remove { if (follower is not null) follower.Waiting -= value; }
    }

    /// <summary>Takes the rows the follower has waiting, unless the inbox is busy, which the caller tries again after: false then.</summary>
    public async Task<bool> TakeRowsAsync(CancellationToken token)
    {
        if (IsBusy) return false;
        await ApplyEventsAsync([], false, token);
        return true;
    }

    private async Task ApplyEventsCoreAsync(IReadOnlyList<RealtimeEvent> events, bool full, CancellationToken token)
    {
        if (follower is not null)
        {
            await FollowAsync(events, full, generation, token);
            return;
        }
        // No server: nothing follows events, and a full pass reads the first page again (the sample conversations).
        if (!full) return;
        var version = generation;
        var page = await reader.GetChatsAsync(cancellationToken: token);
        if (version != generation) return;
        var retained = PartialChatPages.Preserve(loaded, page).ToArray();
        ReplaceLoaded(page.Items.Concat(retained).DistinctBy(chat => chat.Id).ToArray()); cursors.Clear(); restartPaging = false; cursor = page.OldestCursor;
        if (cursor is not null) cursors.Add(cursor);
        HasMore = page.HasMore && cursor is not null;
        Publish();
        if (page.Warning is { Length: > 0 }) Say(page.Warning);
        _ = FillMissingPreviewsAsync(token);
        SaveLoadedSoon();
    }

    // What the follower says changed, read from what it holds through this inbox's reader (its decorators), and published. Each part of it says
    // what it costs: taking from the follower (with its catch-up), reading and applying the rows.
    private async Task FollowAsync(IReadOnlyList<RealtimeEvent> events, bool catchUp, int version, CancellationToken token)
    {
        var mark = GC.GetAllocatedBytesForCurrentThread();
        long Since() { var now = GC.GetAllocatedBytesForCurrentThread(); var grew = now - mark; mark = now; return grew / 1024; }
        var changes = await follower!.FollowAsync(events, catchUp, token);
        var fetchKb = Since();
        if (version != generation) return;
        // One publish for the batch instead of one per conversation in it, which for a burst of twenty changed
        // conversations would recompute and reconcile the whole list twenty-one times over, on the interface thread.
        var dirty = false;
        Begin(eventBatches);
        try
        {
            foreach (var id in changes.Removed)
            {
                // The server has caught up with a deletion made here: what it says next is its real answer.
                ReleaseRemoval(id); previewAttempts.Remove(id); previewFallbacks.Remove(id);
                if (loaded.RemoveAll(c => c.Id == id) > 0) dirty = true;
            }
            var refill = !changes.Whole && catchUp &&
                changes.HeldCount is { } heldCount && loaded.Count < Cap && loaded.Count < heldCount;
            if (changes.Whole || refill)
            {
                var rows = await HeldRowsAsync(token);
                if (version != generation) return;
                ReplaceLoaded(WithoutHeldRemovals(rows).Take(Cap));
                cursors.Clear(); cursor = null; restartPaging = false; HasMore = false;
                dirty = true;
            }
            if (!changes.Whole && !refill && changes.Changed.Count > 0)
            {
                using var held = follower.Held();
                foreach (var id in changes.Changed)
                {
                    // What this conversation's preview should say is remembered against the activity it was read at, so nothing is forgotten here: a
                    // genuinely new message moves that activity and the fill reads again by itself.
                    ChatSummary chat;
                    try { chat = await reader.GetChatAsync(id, token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception) { continue; }
                    if (version != generation) return;
                    if (IsHeldRemoved(id))
                    {
                        // Reported through the diagnostic line, which the app writes to its log.
                        Report("list kept a deleted conversation out against a stale provider read");
                        continue;
                    }
                    var index = loaded.FindIndex(c => c.Id == id);
                    if (index >= 0) loaded[index] = chat = KeepKnownPreview(chat, loaded[index]);
                    else AddWithinCap(chat);
                    // The row shows what was just read; where it belongs in the order, and what it does to the unread count, settle when the
                    // batch publishes.
                    ShowRow(chat);
                    dirty = true;
                }
            }
        }
        finally { End(eventBatches); }
        if (dirty || publishWanted) Publish();
        else if (catchUp) Notice?.Invoke(this, InboxNotice.Summary);
        var applyKb = Since();
        if (changes.Warning is { Length: > 0 }) Say(changes.Warning);
        if (changes.Any || catchUp) _ = FillMissingPreviewsAsync(token);
        if (fetchKb + applyKb >= SlowApplyKb)
            Report($"list alloc fetch_kb={fetchKb} apply_kb={applyKb} save_kb=0 loaded={loaded.Count} events={events.Count} resync={catchUp}");
    }

    // A followed inbox holds every row the server keeps, so at the cap a conversation that has just become active takes the place of the least
    // recently active one rather than staying out of the list.
    private void AddWithinCap(ChatSummary chat)
    {
        if (loaded.Count < Cap) { loaded.Add(chat); return; }
        var oldest = 0;
        for (var i = 1; i < loaded.Count; i++)
            if ((loaded[i].LastActivity ?? DateTimeOffset.MinValue) < (loaded[oldest].LastActivity ?? DateTimeOffset.MinValue)) oldest = i;
        if ((chat.LastActivity ?? DateTimeOffset.MinValue) > (loaded[oldest].LastActivity ?? DateTimeOffset.MinValue)) loaded[oldest] = chat;
    }

    // Every row the follower holds, through this inbox's reader (its decorators), newest first: no call is made.
    private async Task<ChatSummary[]> HeldRowsAsync(CancellationToken token)
    {
        using var held = follower!.Held();
        return [.. (await reader.GetChatsAsync(cancellationToken: token)).Items];
    }

    // Low enough to catch an ordinary batch as well as a resync: the ordinary ones cost two and a half megabytes
    // apiece, under the synchronization's own threshold.
    private const long SlowApplyKb = 1024;

    // Asks the server for its newest page when this inbox is showing anything as unread, when the window comes forward.
    //
    // Google Messages does not reliably push the reading of a conversation on the phone (docs/PROVIDERS.md), and the
    // server's rows follow only what is pushed. A read of the list is what asks the phone again: the server's Google
    // account answers from the list it holds and reads the phone behind it, announcing each conversation the phone says
    // differently (GoogleMessagesBackend.RefreshListBehind), so what changed comes back as the server's row events. The
    // window coming forward is when reading something on the phone has most likely just happened.
    //
    // The cost is paid only when there is an answer worth having: nothing unread, nothing asked. A conversation
    // marked unread on this PC does not count, because that mark is this person's own and no answer from the
    // provider is them changing their mind about it. An inbox with no server has no phone to ask.
    public async Task ReconcileUnreadAsync()
    {
        if (follower is null || !loaded.Any(chat => chat.UnreadCount > 0 && !chat.IsMarkedUnread)) return;
        var version = generation;
        await follower.ReadNewestAsync(lifetime.Token);
        if (version == generation && !disposed) _ = FillMissingPreviewsAsync(lifetime.Token);
    }

    // The loaded rows replaced by a full read. The row kept through reloads (KeepThroughReloads) stays if the read left it out.
    private void ReplaceLoaded(IEnumerable<ChatSummary> chats)
    {
        var kept = keptId is null ? null : loaded.FirstOrDefault(c => c.Id == keptId);
        var known = new Dictionary<string, ChatSummary>(StringComparer.Ordinal);
        foreach (var chat in loaded) known.TryAdd(chat.Id, chat);
        loaded.Clear();
        loaded.AddRange(WithoutHeldRemovals(chats).Select(chat => KeepKnownPreview(chat, known.GetValueOrDefault(chat.Id))));
        if (kept is not null && !loaded.Any(c => c.Id == kept.Id)) loaded.Add(kept);
    }

    // ---- Saving ----
    //
    // An inbox with no server is written back to the protected store (SavedChatList), at most once a second however often it changes. A followed
    // inbox's rows are saved by its follower, with where they stand in the server's feed.
    //
    // This is a cache of what was last seen, read at the next launch so the inbox has something to draw before any
    // provider connects. It is not the source of anything, and nothing waits on it. Copying and sealing all
    // three hundred-odd conversations after every realtime event costs a measured megabyte each time, so only the rows
    // that changed are written, serialized off this thread, and a burst still writes once.
    //
    // Writing the newest state a moment later is exactly as correct as writing every intermediate one, because only
    // the last of them was ever going to be read. A save already in flight is left to finish and the next state is
    // written after it, so the copy on disk always ends up being the last one there was.
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(1);
    private DateTimeOffset lastSave = DateTimeOffset.MinValue;
    // Set before the write is started, not after. A write with nothing to wait for finishes synchronously, and
    // assigning the task afterwards would overwrite the "finished" the write itself had already recorded — leaving it
    // permanently in flight and every later save skipped for good.
    private bool saving;
    // Something changed while a save was already on its way. Noting it rather than dropping it is what makes the
    // last state the one that lands: a save captures the list at the moment it runs, so one already in flight knows
    // nothing about a change made after it started, and without this the final change would simply never be written.
    private bool saveWanted;
    private void SaveLoadedSoon()
    {
        if (savedList is null) return;
        if (saving) { saveWanted = true; return; }
        saving = true;
        var wait = lastSave + SaveInterval - DateTimeOffset.UtcNow;
        _ = WriteAfterAsync(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
    }
    private async Task WriteAfterAsync(TimeSpan wait)
    {
        try
        {
            if (wait > TimeSpan.Zero) await Task.Delay(wait, lifetime.Token);
            await SaveLoadedAsync();
        }
        catch (OperationCanceledException) { }
        finally { lastSave = DateTimeOffset.UtcNow; saving = false; }
        // Whatever arrived while that was running gets its own turn, which ends as soon as changes do.
        if (!saveWanted || lifetime.IsCancellationRequested) return;
        saveWanted = false;
        SaveLoadedSoon();
    }

    private async Task SaveLoadedAsync()
    {
        if (state is null || savedList is null) return;
        var snapshot = loaded.ToArray();
        try { var profile = await state.ProfileAsync(); if (profile is not null) await savedList.SaveAsync(profile, snapshot); }
        catch { }
    }

    // ---- Drafts ----
    //
    // Read with the inbox, before its cached rows are drawn, so a row's draft line is right from its first frame. What a row's line says is the
    // conversation list's.

    // Reads the saved drafts; returns how long that took, or null when nothing was read (already read, or it failed).
    private async Task<long?> LoadDraftsAsync(string profile)
    {
        if (drafts is null || state is null || drafts.Profile == profile) return null;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            await drafts.LoadAsync(state, profile);
            return (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        catch (Exception failure)
        {
            // Rows show their previews as before; the next load reads the drafts again.
            Report($"drafts load failed error={failure.GetType().Name} ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds}");
            return null;
        }
    }

    // Drafts saved before Messenger's were filed by account go to the account whose conversations these are (DraftOwners). A
    // failure leaves them where they are, hidden, and is tried again with the next load.
    private async Task ClaimUnownedDraftsAsync()
    {
        if (drafts is null || state is null) return;
        try
        {
            if (await state.ProfileAsync() is not { } profile) return;
            if (await drafts.ClaimUnownedAsync(state, profile, loaded.Select(chat => chat.Id).ToArray())) Publish();
        }
        catch (Exception failure) { Report($"drafts migrate failed error={failure.GetType().Name}"); }
    }

    // Said once the rows are on screen, counting this profile's conversations with a draft among those loaded. The stored
    // rows cannot say which profile they belong to (their keys are keyed hashes), so counting them would include every
    // profile that ever saved a draft on this PC.
    private void ReportDrafts(long ms)
    {
        var rows = 0;
        if (drafts is not null && drafts.HasAny) foreach (var chat in loaded) if (drafts.For(chat.Id) is not null) rows++;
        Report($"drafts loaded rows={rows} ms={ms}");
    }

    // ---- Removals held ----
    //
    // A conversation just deleted here, kept out of the inbox against the provider's own stale answers for a moment.
    //
    // Deleting on Google Messages is confirmed by the call, and the phone then echoes the conversation back as it was:
    // a "changed" event whose read still returns it, and only half a second later the removal. Applying that echo would
    // re-add the row, and the conversation would leave, return and leave again. Until the provider
    // reports it removed, or the hold runs out, a read that still returns it is not applied. Bounded, so a conversation
    // that genuinely comes back — a new message from the same person — is never kept out for long.
    private static readonly TimeSpan RemovalHold = TimeSpan.FromSeconds(15);
    private readonly Dictionary<string, long> heldRemovals = new(StringComparer.Ordinal);

    private void HoldRemoval(string chatId) => heldRemovals[chatId] = Environment.TickCount64 + (long)RemovalHold.TotalMilliseconds;
    // The provider has caught up; later reads are its real answer.
    private void ReleaseRemoval(string chatId) => heldRemovals.Remove(chatId);

    private bool IsHeldRemoved(string chatId)
    {
        if (!heldRemovals.TryGetValue(chatId, out var until)) return false;
        if (Environment.TickCount64 <= until) return true;
        heldRemovals.Remove(chatId);
        return false;
    }

    private IEnumerable<ChatSummary> WithoutHeldRemovals(IEnumerable<ChatSummary> chats)
        => heldRemovals.Count == 0 ? chats : chats.Where(chat => !IsHeldRemoved(chat.Id));
}
