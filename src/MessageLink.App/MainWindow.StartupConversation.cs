using Microsoft.UI.Xaml;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private StartupConversationController startupConversation = null!;

    internal void EnableStartupConversation()
    {
        startupConversation.Enable();
        if (!startupConversation.Pending) return;
        // See ConversationView.HoldEmptyState. Bounded: a window left inactive during launch waits to open its first
        // conversation until it is activated, and should not sit blank meanwhile.
        Conversation.HoldEmptyState(true);
        // Held in a field: a timer only a local holds can be collected before it ticks, and the empty state then stays held.
        emptyStateLimit?.Stop();
        var limit = emptyStateLimit = DispatcherQueue.CreateTimer();
        limit.IsRepeating = false;
        limit.Interval = TimeSpan.FromSeconds(5);
        limit.Tick += (timer, _) => { timer.Stop(); Conversation.HoldEmptyState(false); if (ReferenceEquals(emptyStateLimit, timer)) emptyStateLimit = null; };
        limit.Start();
    }
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? emptyStateLimit;
    // Only one that was armed. Cancelling one that never was would rule it out for good, and a background launch arms
    // it later, when the user first asks for the window (MainWindow.Shell); a notification action taken meanwhile must
    // not take that away.
    internal void CancelStartupConversation() { if (startupConversation.Pending) startupConversation.Cancel(); }

    private async Task CompleteStartupConversationLoadAsync()
    {
        // Provider restore refreshes can be declined while an earlier list read is busy.
        // If no usable inbox has appeared yet, read once after all restores finish.
        // A populated completed inbox already selects itself through the controller;
        // this final fallback also establishes the initially empty state.
        while (!closed && startupConversation.Pending && Chats.IsBusy) await Task.Delay(50);
        if (closed) return;
        // A window can finish loading before a later normal foreground activation
        // arms startup. Readiness belongs to the load, not to the activation order.
        if (!startupConversation.Pending) { startupConversation.InitialLoadCompleted(); return; }
        await Chats.RefreshCommand.ExecuteAsync(null);
        if (closed) return;
        startupConversation.InitialLoadCompleted();
        ScheduleStartupConversation();
    }

    private void InitializeStartupConversation()
    {
        startupConversation = new(Root, ChatList, Chats, Connection,
            // Held for its launch, or hidden while its first show is prepared: it opens there, and reading waits for the
            // activation that comes with the show.
            () => !closed && (AppWindow.IsVisible && Conversation.IsWindowActive || HeldForLaunch || preparingFirstShow),
            () => dialogOpen || startingChat || SettingsHost.Visibility == Visibility.Visible || WelcomeHost.Visibility == Visibility.Visible ||
                pendingLaunch is not null,
            () => History.ActiveChatId is not null, AwaitsOwnWindow);
        startupConversation.NothingToOpen += () => Conversation.HoldEmptyState(false);
        Closed += (_, _) => startupConversation.Dispose();
    }

    private void ScheduleStartupConversation()
    {
        if (!closed) startupConversation.Schedule();
    }
}
