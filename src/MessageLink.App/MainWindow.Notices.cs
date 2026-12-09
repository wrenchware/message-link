using System.ComponentModel;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Shell notices: the chat list and the connection. Composer notices belong to each ConversationView.
public sealed partial class MainWindow
{
    private readonly ShellNotice chatListWarning = new(), connectionWarning = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? noticeDelay;
    private void InitializeNotices()
    {
        Sync.PropertyChanged += NoticeChanged;
        Chats.PropertyChanged += NoticeChanged;
        Closed += (_, _) =>
        {
            Sync.PropertyChanged -= NoticeChanged; Chats.PropertyChanged -= NoticeChanged;
            noticeDelay?.Stop(); noticeDelay = null;
        };
    }

    // Something the user just asked for did not happen, said in the bar above the conversation list, in sight of the
    // click that caused it rather than in a Settings card about something else. While Settings or the welcome hides the
    // list, what it would say is said there instead (FirstUse.NoticeGoes): a refusal in the hidden bar reads as no
    // response at all. needsAccount: the refusal
    // is for want of an account, so Settings turns to Accounts and the welcome offers Sign in on this PC beside it.
    // Something that did happen is not said here but floats past (Tell, Views.FloatingConfirmation).
    internal void ShowActionNotice(string message, bool needsAccount = false)
    {
        if (closed) return;
        var place = FirstUse.NoticeGoes(SettingsShown, WelcomeShown);
        if (needsAccount) AppLog.Write($"notice account_first shown_in={place.ToString().ToLowerInvariant()}");
        switch (place)
        {
            case NoticePlace.Welcome: ShowWelcomeNotice(message); return;
            case NoticePlace.Settings: ShowSettingsNotice(message, needsAccount); return;
        }
        ActionNotice.Message = message;
        ActionNotice.IsOpen = true;
    }

    // What came of something asked for in the window whose content dialogRoot is (this one, or the conversation window given): done, it floats
    // past there; refused, it waits in that window's bar to be read.
    internal void Tell(ActionOutcome outcome, Microsoft.UI.Xaml.XamlRoot? dialogRoot = null, ConversationWindow? window = null)
    {
        if (closed) return;
        if (outcome.Done) Views.FloatingConfirmation.Show(dialogRoot ?? Root.XamlRoot, outcome.Text);
        else if (window is not null) window.View.ShowNameNotice(outcome.Text);
        else ShowActionNotice(outcome.Text);
    }

    // A device asking to join the server this PC uses (App.WatchJoinRequestsAsync): said once a request, with the way to the page that answers it, and closed
    // once that request is no longer waiting (approved, denied or gone), so a request answered on the page does not stay on screen here.
    private string? joinShown;

    internal void ShowJoinNotice(string requestId, string message)
    {
        if (closed) return;
        joinShown = requestId;
        JoinNotice.Message = message;
        JoinNotice.IsOpen = true;
    }

    internal void JoinRequestsWaiting(IReadOnlyCollection<string> waiting)
    {
        if (closed || joinShown is null || waiting.Contains(joinShown)) return;
        joinShown = null;
        JoinNotice.IsOpen = false;
    }

    private void JoinNoticePage_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs args) => _ = App.Current.OpenServerPageAsync("join");

    private void NoticeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (closed) return;
        if (sender == Chats)
        {
            EmptyChatView.Visibility = !threadListCollapsed && initialized && Chats.Chats.Count == 0 && !Chats.IsBusy
                ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
            // Worked out for an empty list only, shown or about to be (the pane can be expanded later): it asks the disk.
            if (Chats.Chats.Count == 0 && !Chats.IsBusy) ShowEmptyList();
            else emptyListShown = null;
            // A sign-in anywhere refreshes the list, which is how Settings' first-run line and the welcome hear of it.
            UpdateSettingsHeader();
            CheckWelcomeDone();
        }
        if (sender == Chats || sender == Sync && args.PropertyName == nameof(Sync.Warning))
            UpdateShellNotices();
    }

    // Nothing set up and nothing connected: a first run, or every service signed out.
    private bool NoServiceSetUp() => !Services.ServiceSetup.Any && !Connection.IsConnected && !MessengerService.State.Connected &&
        !InstagramService.State.Connected && !VoiceService.Accounts.Any(account => account.Connected);

    // What the empty list says and offers (ChatListViewModel.EmptyState), logged when that changes while it is on screen.
    private MessageLink.Presentation.ViewModels.EmptyListReason? emptyListShown;
    private void ShowEmptyList()
    {
        var state = MessageLink.Presentation.ViewModels.ChatListViewModel.EmptyState(NoServiceSetUp(), Chats.HasMore, Chats.HasActiveFilters);
        EmptyChatText.Text = state.Text;
        EmptyAddAccount.Visibility = state.OffersAddAccount ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        EmptyClearFilters.Visibility = state.OffersClearFilters ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        if (EmptyChatView.Visibility != Microsoft.UI.Xaml.Visibility.Visible || emptyListShown == state.Reason) return;
        emptyListShown = state.Reason;
        var reason = state.Reason switch
        {
            MessageLink.Presentation.ViewModels.EmptyListReason.NoService => "no_service",
            MessageLink.Presentation.ViewModels.EmptyListReason.Filtered => "filtered",
            MessageLink.Presentation.ViewModels.EmptyListReason.LoadedOnly => "loaded_only",
            _ => "empty",
        };
        Services.AppLog.Write($"list empty reason={reason} more={Chats.HasMore}");
    }

    // The empty list's way into Settings while nothing is set up.
    private void AddAccount_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
    {
        Services.AppLog.Write("list empty add_account=settings");
        ShowSettings(true);
    }

    private void BeginStartupNotices()
    {
        chatListWarning.BeginStartup(); connectionWarning.BeginStartup();
        UpdateShellNotices();
    }

    private void EndStartupNotices()
    {
        chatListWarning.EndStartup(); connectionWarning.EndStartup();
        UpdateShellNotices();
    }

    private void UpdateShellNotices()
    {
        if (closed) return;
        var listWasOpen = chatListWarning.IsOpen;
        chatListWarning.Update(Chats.StatusIsAdvisory ? null : Chats.Status, Chats.IsBusy);
        // A server elsewhere out of reach or turning this PC away comes before what any one service says, as its row on Connections says it. This PC's own
        // server is the window's to start again, and the sync line speaks for it.
        var connectionMessage = GoogleRenumberedWarning ?? (UsesRemoteServer && App.Ports.Seams?.Client.Connection is { } server ? Services.Move.ServerWords.BannerFor(server) : null) ?? Sync.Warning;
        // Sample conversations (the welcome's, or the development preview) have no realtime connection, on purpose.
        if (SampleConversations.Preview) connectionMessage = null;
        connectionWarning.Update(connectionMessage);
        ChatListNotice.Message = chatListWarning.Message;
        // Respect a dismissed list warning while the other notice's timer continues ticking.
        if (!chatListWarning.IsOpen || !listWasOpen) ChatListNotice.IsOpen = chatListWarning.IsOpen;
        ConnectionNotice.Message = connectionWarning.Message;
        if (ConnectionNotice.IsOpen != connectionWarning.IsOpen) NoteShellNotice("connection", connectionWarning.IsOpen, ref connectionShownAt);
        ConnectionNotice.IsOpen = connectionWarning.IsOpen;
        if (ChatListNotice.IsOpen != listShownAt.HasValue) NoteShellNotice("list", ChatListNotice.IsOpen, ref listShownAt);
        if (!chatListWarning.NeedsTick && !connectionWarning.NeedsTick) { noticeDelay?.Stop(); return; }
        if (noticeDelay is null)
        {
            noticeDelay = DispatcherQueue.CreateTimer();
            noticeDelay.Interval = TimeSpan.FromMilliseconds(100);
            noticeDelay.IsRepeating = true;
            noticeDelay.Tick += (_, _) => UpdateShellNotices();
        }
        if (!noticeDelay.IsRunning) noticeDelay.Start();
    }

    // Each automatic banner's appearances, and how long each lasted: one that opens and closes within seconds is a blink,
    // which is otherwise invisible in the logs. Which banner and when only; the wording is the app's own but not needed.
    private long? connectionShownAt, listShownAt;
    private static void NoteShellNotice(string which, bool open, ref long? since)
    {
        if (open) { since = System.Diagnostics.Stopwatch.GetTimestamp(); Services.AppLog.Write($"notice shown which={which} after_launch_ms={(long)ProgressIndicator.SinceLaunch.TotalMilliseconds}"); return; }
        var shownMs = since is { } at ? (long)System.Diagnostics.Stopwatch.GetElapsedTime(at).TotalMilliseconds : -1;
        since = null;
        Services.AppLog.Write($"notice closed which={which} shown_ms={shownMs}");
    }
}
