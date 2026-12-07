using Microsoft.UI.Windowing;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Conversations that were in their own windows when Message Link last closed come back in them. The list is saved as windows
// open and close (ConversationWindows), and frozen when a quit or a session end begins, so the windows closing on the way
// out stay on it; a window the user closed before quitting is not on it.
//
// When: not before the main window is first on screen. An ordinary launch shows it once it has drawn; a launch in the
// background (Start with Windows) shows nothing until it is opened from the tray, and its windows wait for that too, so
// signing in to Windows does not put conversations on the screen, nor fetch them, before anyone asked for Message Link. Then
// a little after the show, so the main window's first frames and avatars are not held up, and each conversation only
// once it is listed: the cached inbox usually has it at once, a service still connecting adds its rows later. Once every
// service has loaded, a conversation still not listed has gone, or its service has, and is skipped.
//
// How: each window is drawn cloaked with its conversation and uncovered once, finished, below the main window and
// without focus (ConversationWindow.ShowRestoredAsync). It reads nothing until the user turns to it (ConversationWindowAttention).
// The startup conversation passes over conversations waiting for their window, and opening one in the main window
// before its window is back keeps it there instead.
public sealed partial class MainWindow
{
    // After the first show, as notification registration waits for the avatars (App.RegisterAfterShownAsync).
    private static readonly TimeSpan RestoreAfterShow = TimeSpan.FromMilliseconds(400);
    private bool restoreArmed, restoreLoadsDone, restoring, restoreAgain, restorePassQueued, restoreWatching;
    private int restoreCascade;

    // From RestoreLayout, with what the layout file held, before anything can open a window.
    private void BeginWindowRestore(IReadOnlyList<ConversationWindowLayout>? saved)
    {
        conversationWindows.BeginRestore(saved);
        if (!conversationWindows.HasRestorePending) { LogRestoreFinished(); return; }
        restoreWatching = true;
        AppWindow.Changed += RestoreOnFirstShow;
        Chats.Chats.CollectionChanged += RestoreOnRows;
        History.ActiveChatChanged += RestoreOpenedHere;
        Closed += (_, _) => StopWindowRestore();
    }

    private void StopWindowRestore()
    {
        if (!restoreWatching) return;
        restoreWatching = false;
        AppWindow.Changed -= RestoreOnFirstShow;
        Chats.Chats.CollectionChanged -= RestoreOnRows;
        History.ActiveChatChanged -= RestoreOpenedHere;
    }

    // Waiting for its window: the startup conversation leaves it for the window.
    private bool AwaitsOwnWindow(string chatId) =>
        (!conversationWindows.IsEmpty || movingToOwnWindow.Count > 0) && (IsInOwnWindow(chatId) || conversationWindows.IsRestorePending(chatId));

    private async void RestoreOnFirstShow(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (restoreArmed || closed || !args.DidVisibilityChange || !AppWindow.IsVisible) return;
        restoreArmed = true;
        AppWindow.Changed -= RestoreOnFirstShow;
        await Task.Delay(RestoreAfterShow);
        QueueRestorePass();
    }

    private void RestoreOnRows(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        if (restoreArmed) QueueRestorePass();
    }

    // Opened in the main window before its window came back: it stays there.
    private void RestoreOpenedHere(object? sender, string? chatId)
    {
        if (chatId is null || !conversationWindows.IsRestorePending(chatId)) return;
        conversationWindows.OpenedInMain(chatId);
        LogRestoreFinished();
    }

    // From Root_Loaded, once every service has had its launch load.
    private void RestoreLoadsFinished()
    {
        restoreLoadsDone = true;
        if (restoreArmed) QueueRestorePass();
    }

    // One pass per burst of list changes: a fill raises many.
    private void QueueRestorePass()
    {
        if (restorePassQueued || closed || !restoreWatching) return;
        restorePassQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            restorePassQueued = false;
            _ = RestorePassAsync();
        });
    }

    private async Task RestorePassAsync()
    {
        if (restoring) { restoreAgain = true; return; }
        restoring = true;
        try
        {
            do
            {
                restoreAgain = false;
                if (closed || !restoreArmed || !conversationWindows.HasRestorePending) break;
                await Merges.EnsureLoadedAsync();
                if (closed) break;
                var final = restoreLoadsDone;
                var loaded = Chats.Inbox.AllLoadedChats;
                var listed = loaded.Select(chat => chat.Id).ToHashSet(StringComparer.Ordinal);
                string? Resolve(string id) => MergedConversations.IsMerged(id)
                    ? Merges.Find(id) is not null && Merges.Members(id).Any(member => listed.Contains(member.Id)) ? id : null
                    : listed.Contains(id) ? Merges.DisplayId(id) : null;
                foreach (var saved in conversationWindows.TakeRestorable(Resolve, final))
                {
                    var opened = false;
                    try
                    {
                        var chat = MergedConversations.IsMerged(saved.ChatId)
                            ? Merges.Summary(saved.ChatId, loaded.DistinctBy(row => row.Id, StringComparer.Ordinal))
                            : loaded.FirstOrDefault(row => row.Id == saved.ChatId);
                        if (chat is not null && !closed) opened = await RestoreConversationWindowAsync(chat, saved);
                    }
                    catch (Exception failure) { AppLog.Write($"conversation window restore failed error={failure.GetType().Name}"); }
                    if (!opened) conversationWindows.RestoreFailed(saved.ChatId);
                }
            }
            while (restoreAgain && !closed);
        }
        finally
        {
            restoring = false;
            LogRestoreFinished();
        }
    }

    // As OpenInNewWindowAsync, for a conversation nobody has opened in this run. Its draft is not released from the main
    // composer, which has never loaded it: releasing a draft the composer does not hold writes it as empty, and would
    // erase the draft the window saved last time.
    private async Task<bool> RestoreConversationWindowAsync(ChatSummary chat, ConversationWindowLayout saved)
    {
        if (closed || History.ActiveChatId == chat.Id || IsInOwnWindow(chat.Id) || Composer.ChatId == chat.Id) return false;
        var targets = MergedConversations.IsMerged(chat.Id) ? chat.MemberChatIds : new[] { chat.Id };
        if (targets.Any(target => Composer.ChatId == target || Transfers.IsHolding(target)) || Transfers.IsHolding(chat.Id)) return false;
        var bounds = PlaceRestoredWindow(saved);
        var below = AppWindow.IsVisible ? WinRT.Interop.WindowNative.GetWindowHandle(this) : 0;
        movingToOwnWindow.Add(chat.Id);
        try { return await conversationWindows.RestoreAsync(chat, Transfers, bounds, saved, below); }
        finally { movingToOwnWindow.Remove(chat.Id); WritingStaysHere(chat.Id); }
    }

    // On a monitor that is there now, wholly inside its work area (ConversationWindowPlacement).
    private ScreenArea PlaceRestoredWindow(ConversationWindowLayout saved)
    {
        static ScreenArea Of(Windows.Graphics.RectInt32 area) => new(area.X, area.Y, area.Width, area.Height);
        var areas = new List<ScreenArea>();
        // By index: enumerating FindAll's list directly has thrown InvalidCastException in some Windows App SDK releases.
        try
        {
            var displays = DisplayArea.FindAll();
            for (var index = 0; index < displays.Count; index++) areas.Add(Of(displays[index].WorkArea));
        }
        catch (Exception failure) { AppLog.Write($"conversation window restore displays error={failure.GetType().Name}"); }
        var primary = Of((DisplayArea.Primary ?? DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)).WorkArea);
        var wanted = new ScreenArea(saved.X, saved.Y, Math.Max(1, saved.Width), Math.Max(1, saved.Height));
        var lost = !areas.Any(area => area.Overlap(wanted) > 0);
        return ConversationWindowPlacement.Place(saved, areas, primary, lost ? restoreCascade++ : 0);
    }

    private void LogRestoreFinished()
    {
        if (conversationWindows.FinishRestore() is not { } summary) return;
        StopWindowRestore();
        AppLog.Write("conversation windows " + summary);
    }
}
