using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Services;

// Conversations open in their own windows, at most one window per conversation. Each window has its own history,
// composer and attachment transfers; the connection, outbox, chat list and message actions are shared with the main
// window, so realtime events, sends and receipts stay in one place.
public sealed class ConversationWindows(IServiceProvider services)
{
    private readonly Dictionary<string, ConversationWindow> windows = [];
    public event EventHandler<string>? WindowClosed;
    public bool IsOpen(string chatId) => windows.ContainsKey(services.GetRequiredService<MergedConversations>().DisplayId(chatId));
    public bool IsBusy => windows.Values.Any(window => window.IsBusy);
    public bool HasPhotoDrafts => windows.Values.Any(window => window.Transfers.HasPhotoDrafts);
    public bool HasUnsavedDrafts => windows.Values.Any(window => window.Composer.HasDrafts && !window.Composer.DraftsSaved);
    public IReadOnlyList<ComposerViewModel> Composers => [.. windows.Values.Select(window => window.Composer)];

    public ConversationWindow? Find(XamlRoot? root) =>
        root is null ? null : windows.Values.FirstOrDefault(window => ReferenceEquals(window.View.XamlRoot, root));

    // The view in the window a conversation has of its own, or null when it has none. Forward puts its text there.
    public ConversationView? ViewFor(string chatId) =>
        windows.TryGetValue(services.GetRequiredService<MergedConversations>().DisplayId(chatId), out var window) ? window.View : null;

    public bool Show(string chatId)
    {
        chatId = services.GetRequiredService<MergedConversations>().DisplayId(chatId);
        if (!windows.TryGetValue(chatId, out var window)) return false;
        window.BringToFront();
        return true;
    }

    public void Open(ChatSummary chat, AttachmentTransfers from)
    {
        var merges = services.GetRequiredService<MergedConversations>();
        if (merges.DisplayId(chat.Id) is { } display && display != chat.Id) chat = merges.Summary(display);
        if (Show(chat.Id)) return;
        var (window, history) = Build(chat, from, restored: false);
        window.Activate();
        WindowBackground.PaintNow(window);
        _ = history.OpenAsync(chat);
        Track(window);
    }

    // A window the last run had open, reopened at launch (MainWindow.RestoreConversationWindowAsync): placed before it
    // is ever shown, drawn cloaked with its conversation, then uncovered below `below` without focus (ConversationWindow.
    // ShowRestoredAsync). It does not count as being read until the user turns to it (ConversationWindowAttention).
    // False when it did not open, or closed before it was shown.
    internal async Task<bool> RestoreAsync(ChatSummary chat, AttachmentTransfers from, ScreenArea bounds, ConversationWindowLayout saved, nint below)
    {
        if (IsOpen(chat.Id)) return false;
        var (window, history) = Build(chat, from, restored: true);
        window.PlaceForRestore(bounds, saved.Maximized, saved.Minimized);
        var opening = history.OpenAsync(chat);
        var outcome = await window.ShowRestoredAsync(opening, below);
        if (outcome == "closed") return false;
        AppLog.Write($"conversation window restored show={outcome} minimized={saved.Minimized} maximize_held={saved.Maximized && !saved.Minimized}");
        Track(window);
        return true;
    }

    private (ConversationWindow Window, ConversationViewModel History) Build(ChatSummary chat, AttachmentTransfers from, bool restored)
    {
        var merges = services.GetRequiredService<MergedConversations>();
        var outbox = services.GetRequiredService<Outbox>();
        var sender = services.GetRequiredService<IMessageSender>();
        var tokens = services.GetRequiredService<IAccessTokenStore>();
        var history = new ConversationViewModel(services.GetRequiredService<IChatReader>(), services.GetRequiredService<ConversationCache>(), merges: merges,
            readHere: services.GetService<ReadHereMarks>(), windows: services.GetService<IHistoryWindowReader>(), peek: services.GetService<IMessagePeek>(),
            copies: services.GetService<IThreadCopies>());
        history.AttachOutbox(outbox);
        var scheduled = services.GetService<ScheduledSends>();
        if (scheduled is not null) history.AttachScheduled(scheduled);
        // The same open timing the main window logs, tagged so a pop-out's opens can be told apart.
        history.Timed += (_, line) => AppLog.Write(line + " window=popout");
        // The list's draft index is shared with every composer, so a draft saved here shows on the row once this window
        // closes. The window takes the conversation's hold at once: the composer it came from keeps it until now, so the
        // row never shows its draft for the moment in between (ComposerViewModel.ReleaseAsync).
        var draftIndex = services.GetService<ComposerDrafts>();
        var composer = new ComposerViewModel(sender, outbox, services.GetRequiredService<IMessageActions>(), services.GetRequiredService<PrivateState>(),
            services.GetRequiredService<InterruptedSends>(), draftIndex, scheduled, services.GetService<DraftOwners>());
        draftIndex?.Holding(composer, chat.Id);
        var transfers = new AttachmentTransfers(services.GetRequiredService<IAttachmentBackend>(), tokens, outbox, sender, services.GetService<DraftOwners>());
        var targets = MergedConversations.IsMerged(chat.Id) ? chat.MemberChatIds : new[] { chat.Id };
        foreach (var id in targets) from.MoveDraft(id, transfers);
        var sync = services.GetRequiredService<SyncViewModel>();
        var actions = services.GetRequiredService<MessageActionsViewModel>();
        sync.Attach(history, composer);
        actions.AddComposer(composer);
        ConversationView? view = null;
        ConversationWindow window;
        try
        {
            view = new ConversationView(history, composer, transfers, services.GetRequiredService<ConnectionViewModel>(),
                services.GetRequiredService<ChatListViewModel>(), tokens);
            window = new ConversationWindow(chat.Id, view, services.GetRequiredService<NotificationPreferences>(), from, restored);
        }
        catch
        {
            // No window came of it: the conversation, its staged files and what joins them later (AddTakenBack) go back to the composer they came from.
            foreach (var id in targets) transfers.MoveDraft(id, from);
            sync.Detach(history);
            actions.RemoveComposer(composer);
            // What was made for it lets go of the shared services; the composer gives up its hold on the draft row, which otherwise never shows its draft again.
            view?.Close();
            history.Dispose();
            composer.Dispose();
            throw;
        }
        windows[chat.Id] = window;
        window.Closed += (_, _) =>
        {
            windows.Remove(chat.Id);
            window.PlacementChanged -= Placement_Changed;
            sync.Detach(history);
            actions.RemoveComposer(composer);
            view.Close();
            history.Dispose();
            composer.Dispose();
            if (layouts.Closed(chat.Id)) SaveLayouts();
            WindowClosed?.Invoke(this, chat.Id);
        };
        transfers.Initialize(window);
        return (window, history);
    }

    // ---- The saved list: which windows reopen after a restart ----

    private readonly ConversationWindowList layouts = new();
    private readonly DebouncedAsyncWriter<IReadOnlyList<ConversationWindowLayout>> layoutWriter =
        new(ShellLayoutStore.SaveConversationWindowsAsync, TimeSpan.FromMilliseconds(300));

    // Once, with what the last run saved, before anything can open a window.
    internal void BeginRestore(IReadOnlyList<ConversationWindowLayout>? saved) => layouts.Load(saved);
    public bool IsRestorePending(string chatId) =>
        layouts.HasPending && layouts.IsPending(services.GetRequiredService<MergedConversations>().DisplayId(chatId));
    public bool HasRestorePending => layouts.HasPending;
    // Nothing open and nothing waiting to reopen: the startup conversation's check of every row can stop here.
    public bool IsEmpty => windows.Count == 0 && !layouts.HasPending;

    // The saved windows that can reopen now; see ConversationWindowList.TakeReady.
    internal IReadOnlyList<ConversationWindowLayout> TakeRestorable(Func<string, string?> resolve, bool final) => layouts.TakeReady(resolve, IsOpen, final);

    // A restore that did not open its window.
    public void RestoreFailed(string chatId) { if (layouts.Failed(chatId)) SaveLayouts(); }

    // The user opened a conversation still waiting for its window in the main window instead.
    public void OpenedInMain(string chatId)
    {
        if (layouts.OpenedElsewhere(services.GetRequiredService<MergedConversations>().DisplayId(chatId))) SaveLayouts();
    }

    // The counts line, once, when nothing is left to reopen (null otherwise).
    public string? FinishRestore() => layouts.Finish() ? layouts.Summary : null;

    private void Track(ConversationWindow window)
    {
        window.PlacementChanged += Placement_Changed;
        if (layouts.Opened(window.Placement)) SaveLayouts();
    }

    private void Placement_Changed(object? sender, EventArgs args)
    {
        if (sender is ConversationWindow window && windows.ContainsKey(window.ChatId) && layouts.Changed(window.Placement)) SaveLayouts();
    }

    private void SaveLayouts() => layoutWriter.Schedule(layouts.Saved);

    // Quitting, or Windows ending the session: what is open now is what reopens, whatever closes on the way out.
    public Task FreezeLayoutAsync()
    {
        if (!layouts.IsFrozen)
        {
            // Where each window is at this moment, not as of its last debounced change.
            foreach (var window in windows.Values) layouts.Changed(window.Placement);
            layouts.Freeze();
            layoutWriter.Schedule(layouts.Saved);
        }
        return layoutWriter.FlushAsync();
    }

    // The quit or session end did not happen after all.
    public void ThawLayout()
    {
        if (!layouts.IsFrozen) return;
        layouts.Thaw();
        // Windows the refused quit had already closed are not open now.
        foreach (var id in layouts.Saved.Select(layout => layout.ChatId).Where(id => !windows.ContainsKey(id) && !layouts.IsPending(id)).ToArray())
            layouts.Closed(id);
        SaveLayouts();
    }

    public Task FlushLayoutAsync() => layoutWriter.FlushAsync();

    public async Task CloseAsync(string chatId)
    {
        if (windows.TryGetValue(chatId, out var window)) await window.CloseAsync();
    }

    // False when any window stayed open. Every window is still asked, so the ones that can close do.
    public async Task<bool> CloseAllAsync()
    {
        var all = true;
        foreach (var window in windows.Values.ToArray()) all &= await window.CloseAsync();
        return all;
    }

    public IReadOnlyList<string> OpenChatIds => [.. windows.Keys];

    // Every window's composer keeps its drafts with the main one's (ComposerDrafts); a reset asks each, and the first does it.
    public async Task<int> ForgetDraftsAsync(string profile, IReadOnlyCollection<string> ids, Func<string, bool> matches)
    {
        var removed = 0;
        foreach (var window in windows.Values.ToArray()) removed += await window.Composer.ForgetDraftsAsync(profile, ids, matches);
        return removed;
    }

    // Every window's composer keeps its drafts in the same place (ComposerDrafts), so one flush saves every window's.
    public async Task FlushDraftsAsync()
    {
        var flushed = new List<ComposerViewModel>();
        foreach (var window in windows.Values.ToArray())
        {
            if (flushed.Any(done => done.SharesDraftsWith(window.Composer))) continue;
            await window.Composer.FlushDraftsAsync();
            flushed.Add(window.Composer);
        }
    }

    // Every window's composer keeps its drafts with the main one's (ComposerDrafts); clearing asks each, and the first does it.
    public async Task<bool> ClearSavedDraftsAsync()
    {
        var cleared = true;
        foreach (var window in windows.Values.ToArray()) cleared &= await window.Composer.ClearSavedDraftsAsync();
        return cleared;
    }

    // A search result for a conversation that has its own window opens there.
    public async Task OpenSearchHitAsync(SearchHit hit)
    {
        if (!windows.TryGetValue(hit.Chat.Id, out var window)) return;
        window.BringToFront();
        await window.View.OpenSearchHitAsync(hit);
    }
}
