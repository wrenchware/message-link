using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// The list row's second line, beyond the last message: "Draft: …" (ChatListViewModel and ComposerDrafts do that; this
// tells the list which conversation this window has open, so its row never shows its draft) and "typing…" in rows other
// than the one open here.
//
// Typing comes from the stream the app already receives. Another watcher asks nothing of any service: every backend's
// watch is a local timer over the typing it already holds. Nothing is sent, and Google Voice reports no typing at all.
public sealed partial class MainWindow
{
    private static readonly TimeSpan ListTypingTick = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ListTypingSummary = TimeSpan.FromMinutes(15);
    private ListTyping? listTyping;
    private DispatcherQueueTimer? listTypingTimer, listTypingLog;
    private readonly CancellationTokenSource listTypingLifetime = new();
    private readonly HashSet<string> listTypingShown = new(StringComparer.Ordinal);
    private string? listTypingOpenRow;
    private int listTypingShows, listTypingRowsMax;

    partial void InitializeListRows()
    {
        // The open conversation counts as open for its row's draft line from the moment it is chosen, and stays listed
        // in the Drafts view while it is open.
        Chats.FollowOpenConversation(History);
        History.ActiveChatChanged += ListRows_ActiveChatChanged;
        Chats.RowActivity += ListRows_RowActivity;
        conversationWindows.WindowClosed += ListRows_WindowClosed;
        Closed += (_, _) =>
        {
            History.ActiveChatChanged -= ListRows_ActiveChatChanged;
            Chats.RowActivity -= ListRows_RowActivity;
            conversationWindows.WindowClosed -= ListRows_WindowClosed;
            listTypingLifetime.Cancel();
            listTypingTimer?.Stop(); listTypingLog?.Stop();
            WriteListTypingSummary();
        };
        // After the list has rows: before that there is no row for typing to show on.
        if (Chats.Chats.Count > 0) StartListTyping();
        else Chats.Chats.CollectionChanged += StartWhenListed;
    }

    // A conversation window closing hands its conversation back here when it is the list's selected row
    // (ConversationWindowClosed opens it again). The window's composer let go of it as the window closed, and this window
    // reads the profile before it has the conversation open again; held now, in the same turn, its row does not show its
    // draft line for the moment in between. Opening it replaces this hold with the same one.
    private void ListRows_WindowClosed(object? sender, string chatId)
    {
        if (closed || ChatList.SelectedItem is not ChatItemViewModel row || row.Chat.Id != chatId) return;
        if (History.ActiveChatId is null || History.ActiveChatId == chatId) Chats.HoldOpenConversation(chatId);
    }

    private void StartWhenListed(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        if (Chats.Chats.Count == 0) return;
        Chats.Chats.CollectionChanged -= StartWhenListed;
        StartListTyping();
    }

    private void StartListTyping()
    {
        if (closed || listTyping is not null) return;
        ITypingService typing;
        try { typing = App.Ports.Typing; }
        catch (Exception) { return; }
        listTyping = new ListTyping(Merges.DisplayId, IsGroupRow);
        listTypingTimer = DispatcherQueue.CreateTimer();
        listTypingTimer.Interval = ListTypingTick;
        listTypingTimer.Tick += (_, _) => TickListTyping();
        listTypingLog = DispatcherQueue.CreateTimer();
        listTypingLog.Interval = ListTypingSummary;
        listTypingLog.Tick += (_, _) => WriteListTypingSummary();
        listTypingLog.Start();
        var token = listTypingLifetime.Token;
        _ = Task.Run(() => WatchListTypingAsync(typing, token));
    }

    private async Task WatchListTypingAsync(ITypingService typing, CancellationToken token)
    {
        try
        {
            await foreach (var update in typing.WatchAsync(token))
                DispatcherQueue.TryEnqueue(() => ApplyListTyping(update));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception failure) { Services.AppLog.Write($"list typing watch ended error={failure.GetType().Name}"); }
    }

    private void ApplyListTyping(TypingUpdate update)
    {
        if (closed || listTyping is null) return;
        if (listTyping.Apply(update, DateTimeOffset.UtcNow) is { } row) ShowListTyping(row);
        if (!listTyping.IsEmpty && listTypingTimer is { IsRunning: false } timer) timer.Start();
    }

    private void TickListTyping()
    {
        if (listTyping is null) return;
        foreach (var row in listTyping.Tick(DateTimeOffset.UtcNow)) ShowListTyping(row);
        // The timer runs only while some row is typing or lingering.
        if (listTyping.IsEmpty) listTypingTimer?.Stop();
    }

    // The typed message arrived in that row: its preview or time just changed, and the typing line goes in the same pass,
    // so the row never shows the old preview in between.
    private void ListRows_RowActivity(object? sender, string row)
    {
        if (listTyping?.Activity(row) == true) ShowListTyping(row);
    }

    private void ListRows_ActiveChatChanged(object? sender, string? id)
    {
        // The open conversation's own view shows who is typing there, so its row does not; the one left shows it again.
        var previous = listTypingOpenRow;
        listTypingOpenRow = id;
        if (listTyping is null) return;
        if (previous is not null) ShowListTyping(previous);
        if (id is not null) ShowListTyping(id);
    }

    private void ShowListTyping(string row)
    {
        var text = row == History.ActiveChatId ? null : listTyping?.Text(row);
        Chats.SetTyping(row, text);
        if (text is null) { listTypingShown.Remove(row); return; }
        if (listTypingShown.Add(row)) listTypingShows++;
        listTypingRowsMax = Math.Max(listTypingRowsMax, listTypingShown.Count);
    }

    private bool IsGroupRow(string row)
    {
        foreach (var item in Chats.Chats) if (item.Chat.Id == row) return item.IsGroup;
        return false;
    }

    // Counts only, and only when a row showed typing since the last line.
    private void WriteListTypingSummary()
    {
        if (listTypingShows == 0) return;
        Services.AppLog.Write($"list typing shows={listTypingShows} rows_max={listTypingRowsMax}");
        listTypingShows = 0;
        listTypingRowsMax = listTypingShown.Count;
    }
}
