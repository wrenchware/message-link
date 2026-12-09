using Microsoft.UI.Xaml;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// When the open conversation is read is VisibleRead's (Presentation); this view tells it what only the view sees.
public sealed partial class ConversationView : IVisibleReadScreen
{
    private VisibleRead visibleRead = null!;
    private bool engagementWatched;

    private void InitializeVisibleRead()
    {
        visibleRead = CreateVisibleRead();
        // A dialog closing uncovers every conversation, in this window or another; only the focused one reads (Active).
        void DialogChanged(bool held) { if (!held) Uncovered(); }
        Dialogs.Changed += DialogChanged;
        OnClose(() => Dialogs.Changed -= DialogChanged);
    }

    /// <summary>The host's cover (Settings, New chat, the media viewer) was taken away. A message that arrived behind it
    /// was never considered, since nothing in the view moved; the read rule decides as for any other viewing activity.</summary>
    internal async void Uncovered() => await visibleRead.UncoveredAsync();

    private VisibleRead CreateVisibleRead() => new(History, chats.Inbox, accessTokens, this, new VisibleReadPorts(
        Reads: () => App.Ports.ReadStateWriter,
        ServiceConnected: ReadConnected,
        ScopeOf: MessageLink.Protocol.ProviderScopes.OfChat,
        GoogleScope: MessageLink.Protocol.ProviderScopes.Google,
        Merges: () => App.Ports.Merges,
        Snoozes: () => App.Ports.ChatSnoozes,
        PrivateReading: () => App.Ports.PrivateReading,
        // Invented data has nobody to wait for: the native probes read unattended for many minutes.
        Present: Program.NoServer ? static () => true : MessageLink.App.Services.UserPresence.Here,
        Log: MessageLink.App.Services.AppLog.Write));

    bool IVisibleReadScreen.Closed => closed;
    bool IVisibleReadScreen.OpeningSearchResult => openingSearchResult;
    bool IVisibleReadScreen.Active => windowActive;
    bool IVisibleReadScreen.Obscured => dialogOpen || IsObscured();
    bool IVisibleReadScreen.AtNewest =>
        IsCallEventCardShown || (messageScroller is not null && messageScroller.ScrollableHeight - messageScroller.VerticalOffset < 32);

    // A share from Explorer or early notification foregrounding brings Message Link forward over the conversation left
    // open; its reads wait for a click, a key, a scroll, or the notification opening its own target (VisibleRead.HoldUntilEngaged).
    internal void HoldReadsUntilEngaged()
    {
        if (!visibleRead.HoldUntilEngaged() || engagementWatched) return;
        engagementWatched = true;
        AddHandler(PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => ReleaseHeldReads()), true);
        AddHandler(PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => ReleaseHeldReads()), true);
        AddHandler(KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, _) => ReleaseHeldReads()), true);
    }
    internal void ReleaseHeldReads()
    {
        if (visibleRead.Engaged()) ScheduleVisibleRead();
    }

    private bool IsCallEventCardShown => CallHistoryCard.Visibility == Visibility.Visible;

    // A Google Voice conversation is read against its own account's connection; Google Messages need not be paired.
    private bool ReadConnected(string? id)
    {
        if (id is not null && MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Parse(id) is { } voice)
            return App.Ports.VoiceAccounts.Accounts.Any(account => account.Key == voice.Key && account.Connected);
        return connection.IsConnected || (id is not null && OwnServiceConnected(id));
    }

    // Every conversation is read against its own service's live connection too. Google's launch-time answer alone
    // (connection.IsConnected) would leave Messenger and Instagram unread however long they were open whenever Google
    // Messages is not connected (a client of a server where Google answers not_on_this_host); and it would leave Google's
    // own conversations unread for a whole session when the launch meets the server renewing Google's sign-in (a renewal
    // after a server restart takes about 45 s), since only a launch sets it and the server's renewal never reaches it. Asked of the
    // connection state, which follows the server on a client (and knows when the link to it is lost) and Google's own
    // receiving state in one process.
    private static bool OwnServiceConnected(string id) => App.Ports.ProviderConnectionsIfAny?.IsConnected(id) == true;

    // After a service connects, the read waits for the reload it starts (whose end reads again) or this timer.
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? reloadWaitTimer;

    private async void ScheduleVisibleRead() => await visibleRead.ScheduleAsync();
}
