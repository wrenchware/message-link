using Microsoft.UI.Xaml;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    private readonly NewMessageTracker newMessages = new();
    private string? trackedChat;
    // HistoryChanged is raised before the render changes the rows, so the rows are read once it has, a dispatcher turn
    // later: read at the event, an arrival would be counted on the render after it, and never when that one is not live.
    // Whether the render was live and whether the reader was away belong to the event, so they are taken there.
    private void QueueReadingChanges()
    {
        var live = History.IsLiveRender; var away = !followLatest; var chat = History.ActiveChatId;
        DispatcherQueue.TryEnqueue(() =>
        {
            // Another conversation opened meanwhile has rows of its own; this render's are gone.
            if (closed || History.ActiveChatId != chat) return;
            TrackReadingChanges(live, away);
            UpdateCallHistoryUi();
        });
    }
    private void TrackReadingChanges(bool live, bool away)
    {
        if (trackedChat != History.ActiveChatId) { trackedChat = History.ActiveChatId; newMessages.Reset(); }
        var before = newMessages.Count;
        newMessages.Update(History.LiveMessages, live, away || History.IsInWindow);
        if (newMessages.Count > before) MessageLink.App.Services.AppLog.Write($"jump to latest new={newMessages.Count} added={newMessages.Count - before}");
        UpdateJumpButton();
    }
    private void UpdateJumpButton()
    {
        if (JumpToLatest is null) return;
        var away = History.IsInWindow || messageScroller is not null && messageScroller.ScrollableHeight - messageScroller.VerticalOffset >= 64;
        if (!away && followLatest) newMessages.MarkViewed();
        // Layout can briefly report the previous conversation's offset while a newly selected history is realizing.
        // Following mode will pin that history to its end, so only a deliberate departure from following needs a button.
        JumpToLatest.Visibility = ConversationReading.ShowJumpToLatest(away, followLatest, History.HasConversation)
            ? Visibility.Visible : Visibility.Collapsed;
        JumpLabel.Text = newMessages.Count == 0 ? "Latest" : $"{newMessages.Count} new";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(JumpToLatest,
            newMessages.Count == 0 ? "Jump to latest message" : $"Jump to latest, {newMessages.Count} new messages");
    }
    private void JumpToLatest_Click(object sender, RoutedEventArgs args)
    {
        // The reader asked for this movement; the layout watch must not count it as a row moving by itself.
        layoutWatch?.Note("jump to latest", cause: true);
        // From far back (a search result, a long scroll) the rows between were never drawn and the list only estimates
        // their heights, so one scroll lands short and catches up over the next frames. Like a conversation switch, the
        // history is then covered behind a picture of where it was, settled at the end and faded in there.
        // A window of older history is let go of, and the newest messages are drawn in its place, the same way.
        var far = History.IsInWindow || messageScroller is { } viewer && viewer.ScrollableHeight - viewer.VerticalOffset > viewer.ViewportHeight * 3;
        var press = ++latestPresses;
        // Covered, the history doesn't follow until the picture covers it: following, any layout pass (this press's own,
        // as the button goes) would pull the live list toward the end while the picture is taken.
        if (far && !revealPending) { _ = CoveredJumpToLatestAsync(press, userScrolls); return; }
        followLatest = true; scrollRevision++; newMessages.MarkViewed();
        if (History.IsInWindow) History.LeaveWindow();
        else ScrollToLatest();
        UpdateJumpButton();
    }
    private long latestPresses;
    private async Task CoveredJumpToLatestAsync(long press, long scrolls)
    {
        var chat = History.ActiveChatId;
        var picture = await PictureConversationAsync();
        if (closed || History.ActiveChatId != chat) return;
        // Only the reader's own scroll or another press since overtakes it, and then the history stays as it is. A render
        // arriving meanwhile (a page of a window, a new message) doesn't: not following, it moved nothing.
        if (userScrolls != scrolls || press != latestPresses) return;
        MessageLink.App.Services.AppLog.Write($"jump to latest covered=true window={History.IsInWindow}");
#if DEBUG
        ProbeCoveredJumps++;
#endif
        BeginConversationSwitch(picture);
        followLatest = true; var revision = ++scrollRevision; newMessages.MarkViewed();
        UpdateJumpButton();
        // Leaving a window draws the newest messages, and that render settles them at the end before they are shown.
        if (History.IsInWindow) History.LeaveWindow();
        else SettleLatestBeforeReveal(revision, chat);
    }

    // A window of older history giving way to the newest messages by itself (a send from it): covered as Latest is.
    private void History_WindowLeaving(object? sender, EventArgs args)
    {
        if (closed) return;
        followLatest = true; scrollRevision++;
        if (!revealPending) BeginConversationSwitch();
    }
#if DEBUG
    // How many times Latest took the covered way (its "jump to latest covered=true" line), for the history window probe.
    internal int ProbeCoveredJumps { get; private set; }
    // Whether the view would mark the open conversation read now, were it asked.
    internal bool ProbeCanReadVisible => visibleRead.CanRead();
#endif
}
