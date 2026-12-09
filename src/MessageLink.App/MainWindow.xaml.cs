using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.Presentation.ViewModels;
using MessageLink.Presentation.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Input;
using MessageLink.App.Services;
using MessageLink.Core.Services;

namespace MessageLink.App;

public sealed partial class MainWindow : Window
{
    public ConnectionViewModel Connection { get; }
    public ChatListViewModel Chats { get; }
    public ConversationViewModel History { get; }
    public ComposerViewModel Composer { get; }
    public SyncViewModel Sync { get; }
    public NotificationSettings Notifications { get; }
    public AttachmentTransfers Transfers => App.Ports.Attachments;
    public MessageActionsViewModel Actions => App.Ports.MessageActions;
    // The conversation pane for the chat selected in the list.
    public ConversationView Conversation { get; }
    private readonly NotificationPreferences notificationPreferences;
    private readonly IChatReader chatReader;
    private readonly IAccessTokenStore accessTokens;
    private readonly Outbox outbox;
    private readonly ConversationWindows conversationWindows;
    private bool closingApproved;
    private bool initialized;
    private bool showingConversation;
    private bool closed;

    public MainWindow(ConnectionViewModel connection, ChatListViewModel chats, ConversationViewModel history,
        ComposerViewModel composer, SyncViewModel sync, Outbox outbox, NotificationSettings notifications,
        NotificationPreferences notificationPreferences, IChatReader chatReader,
        IAccessTokenStore accessTokens, ConversationWindows conversationWindows)
    {
        Connection = connection; Chats = chats; History = history;
        Chats.ShowServiceBadges = AppPreferences.ShowServiceBadges;
        Composer = composer; Sync = sync; this.outbox = outbox;
        Notifications = notifications; this.notificationPreferences = notificationPreferences; this.chatReader = chatReader;
        this.accessTokens = accessTokens; this.conversationWindows = conversationWindows;
        History.AttachOutbox(outbox);
        if (App.Ports.ScheduledSends is { } scheduled) History.AttachScheduled(scheduled);
        _ = App.Ports.ScheduledHeldNotices;
        // Undo send's wait follows Settings; the outbox is every window's, so one setting covers them all.
        App.Ports.NotificationActions.KeepNotSentWords = (chatId, words) =>
            Composer.ReturnHeldAsync(new("local:" + Guid.NewGuid().ToString("N"), chatId, words, DateTimeOffset.UtcNow, OutgoingState.Rejected));
        void ApplyUndoSend() => outbox.Hold = TimeSpan.FromSeconds(AppPreferences.UndoSendSeconds);
        ApplyUndoSend(); AppPreferences.Changed += ApplyUndoSend;
        // The window's own share of launch, split where it can plausibly differ: loading this window's markup,
        // building the conversation view and its markup, and everything the Initialize calls below do.
        var phase = System.Diagnostics.Stopwatch.StartNew();
        void Took(string what) { Services.AppLog.Write($"launch step=window.{what} ms={phase.ElapsedMilliseconds}"); phase.Restart(); }
        InitializeComponent();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        InstallShellMessages(hwnd);
        Took("markup");
        Conversation = new ConversationView(history, composer, Transfers, connection, chats, accessTokens) { IsObscured = ConversationObscured };
        Took("conversation");
        ConversationPane.Children.Insert(0, Conversation);
        Conversation.MenuRequested += (_, anchor) => ShowConversationMenu(anchor);
        ConnectDetails(Conversation);
        Conversation.BackRequested += (_, _) => Back();
        Conversation.GifKeyRequired += (_, _) => ShowGifKeySettings();
        Closed += (_, _) => Conversation.Close();
        InitializeChatMenu();
        InitializeLabelChanges();
        InitializeThreadFollowing();
        Root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, args) => Views.MessageBubble.TrackPointer(args)), true);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        MatchCaptionButtons();
        AppTitleBar.ActualThemeChanged += (_, _) => DispatcherQueue.TryEnqueue(MatchCaptionButtons);
        InitializeNotices();
        InitializePreferenceNotice();
        Views.FloatingConfirmation.Attach(Root, () => Conversation.ComposerBox(Root));
        InitializeMediaViewer();
        InitializeDialogs();
        InitializeShortcuts();
        InitializeConversationNavigation();
        InitializeFrozenPins();
        InitializeGoogleRecovery();
        FollowAccountHealth();
        FollowServerConnection();
        InitializeGoogleDefaultSms();
        InitializeStartupConversation();
        InitializeSearchDismiss();
        InitializeSearchSurface();
        InitializeMotion();
        InitializeTray();
        InitializeFirstRun();
        InitializeWelcome();
        InitializeSample();
        InitializeTour();
        InitializeGoogleVoice();
        InitializeMessengerSettings();
        InitializeHermes();
        InitializeGoogleRenumbering();
        InitializeConversationWindows();
        InitializeSharedChanges();
        InitializeResponsiveness();
        // Where an unusually large synchronization reports itself. Counts and kilobytes only.
        Sync.Allocated += (_, line) => Services.AppLog.Write(line);
        Chats.Allocated += (_, line) => Services.AppLog.Write(line);
        Chats.Inbox.Allocated += (_, line) => Services.AppLog.Write(line);
        History.Timed += (_, line) => Services.AppLog.Write(line);
        outbox.Timed += (_, line) => Services.AppLog.Write(line);
        // "Always send with" passes over a service that has stopped and waits on the user, as the server's state says.
        // The instance itself: at a Windows restart the app's services end before this window's Closed runs.
        var pinMerges = Merges;
        pinMerges.ServiceNeedsSignIn = Sync.NeedsSignIn;
        Closed += (_, _) => pinMerges.ServiceNeedsSignIn = null;
        Closed += (_, _) => { unifiedSearchRequest?.Cancel(); unifiedSearchRequest?.Dispose(); };
        Took("initializers");
        Connection.Accounts.CollectionChanged += Accounts_Changed;
        UpdateAccountFilters();
        Closed += (_, _) => Connection.Accounts.CollectionChanged -= Accounts_Changed;
        Transfers.Initialize(this);
        Root.DataContext = this;
        SystemBackdrop = new MicaBackdrop();
        if (Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico") is var icon && File.Exists(icon)) AppWindow.SetIcon(icon);
        InitializeStartupReveal();
        InitializeStartupIndicator();
        RestoreLayout();
        History.ActiveChatChanged += ActiveChat_Changed;
        AppWindow.Closing += Window_Closing;
        Activated += (_, args) =>
        {
            MatchCaptionButtons();
            var active = args.WindowActivationState != WindowActivationState.Deactivated;
            notificationPreferences.WindowFocused = active;
            Conversation.IsWindowActive = active;
            // Coming back to the window is when reading something on the phone has most likely just happened, and
            // Google Messages pushes nothing when it does. Asked here rather than waited for.
            // See ChatListViewModel.ReconcileUnreadAsync.
            if (active) ReconcileUnreadOnFocus();
            else awaySince = DateTimeOffset.UtcNow;
            if (active) ScheduleStartupConversation();
        };
        // New chat closes after `closed` is set, so it is released at once rather than faded on a closing window.
        Closed += (_, _) => { closed = true; CloseNewChatPane(); Connection.ConnectCommand.Cancel(); Sync.Dispose(); History.ActiveChatChanged -= ActiveChat_Changed; };
        InitializeShell();
        InitializeSessionEnd(hwnd);
        InitializeStartupAndPause(hwnd);
        InitializeChatConsole();
        InitializeListRows();
        InitializeNotificationOptions();
        InitializeLocalPreferences();
        InitializeComposerExtras();
        InitializeMaintenance();
    }

    // Extension points, each implemented at most once, in the file named beside it. Called last in the constructor, in
    // this order. ShellMessages may be null there; an implementer must carry on without it.
    partial void InitializeSessionEnd(nint hwnd);          // MainWindow.Session.cs
    partial void InitializeStartupAndPause(nint hwnd);     // MainWindow.Hotkey.cs
    partial void InitializeChatConsole();                  // MainWindow.ChatConsole.cs
    partial void InitializeListRows();                     // MainWindow.ListRows.cs
    partial void InitializeNotificationOptions();          // MainWindow.NotificationOptions.cs
    partial void InitializeLocalPreferences();             // MainWindow.TimedMute.cs
    partial void InitializeComposerExtras();               // MainWindow.Forward.cs
    partial void InitializeMaintenance();                  // MainWindow.Storage.cs

    // At most this often, however many times the window is brought forward.
    private static readonly TimeSpan UnreadReconcileInterval = TimeSpan.FromSeconds(20);
    // And only after actually being away. A window is activated for all sorts of reasons — a dialog closing, a
    // click landing, the app being brought forward from its own notification — and none of those mean somebody has
    // been reading on their phone. Being gone for a few seconds is what does.
    private static readonly TimeSpan AwayLongEnough = TimeSpan.FromSeconds(5);
    private DateTimeOffset lastUnreadReconcile = DateTimeOffset.MinValue;
    private DateTimeOffset? awaySince;
    private async void ReconcileUnreadOnFocus()
    {
        var now = DateTimeOffset.UtcNow;
        var away = awaySince is { } since ? now - since : TimeSpan.Zero;
        awaySince = null;
        if (closed || away < AwayLongEnough || now - lastUnreadReconcile < UnreadReconcileInterval) return;
        lastUnreadReconcile = now;
        try { await Chats.Inbox.ReconcileUnreadAsync(); }
        catch (Exception) { /* The badge stays as it was; the next refresh settles it. */ }
    }

    private void ActiveChat_Changed(object? sender, string? id)
    {
        Chats.ReleasePromotion(id);
        Chats.HoldUnreadChat(id);
        notificationPreferences.ActiveChatId = id;
        if (id is not null) navigation.Visit(Merges.DisplayId(id));
        UpdateNavigationButtons();
        if (id is null) return;
        NewChatHost.Visibility = Visibility.Collapsed;
    }
    private void Accounts_Changed(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    { navigation.Clear(); UpdateNavigationButtons(); UpdateAccountFilters(); }
    internal async void TestNotification_Click(object sender, RoutedEventArgs e) => await Notifications.TestAsync();
    internal async Task OpenNotificationAsync(NotificationRecord record, Action? firstDrawn = null)
    {
        startupConversation.Cancel();
        if (record.IsReminder && await OpenReminderAsync(record)) { firstDrawn?.Invoke(); return; }
        await Merges.EnsureLoadedAsync();
        if (closed) { firstDrawn?.Invoke(); return; }
        var displayId = Merges.DisplayId(record.ChatId);
        // Use the loaded inbox row when it is already in memory rather than fanning out chats.get across every member
        // of a merge before opening; History.OpenAsync refreshes details alongside the messages.
        var chat = Chats.Inbox.FindLoaded(displayId) ?? await chatReader.GetChatAsync(displayId);
        if (closed) { firstDrawn?.Invoke(); return; }
        ShowSettings(false); showingConversation = true; UpdateLayoutMode();
        // A conversation open in its own window comes forward there; selecting its row shows it here too.
        if (conversationWindows.IsOpen(chat.Id))
        {
            conversationWindows.Show(chat.Id);
            ChatList.SelectedItem = RevealChat(chat, "notification");
            firstDrawn?.Invoke();
            return;
        }
        // Start opening before revealing the row so History.ActiveChatId is set before the first yield when merges are
        // already loaded and SelectionChanged does not start a second open.
        var opening = History.OpenAsync(chat, drawn: firstDrawn);
        ChatList.SelectedItem = RevealChat(chat, "notification");
        notificationPreferences.ActiveChatId = chat.Id;
        await opening;
        // Release any read hold placed during early notification foregrounding only once this chat is open, never while
        // the previous conversation is still active.
        if (!closed && History.ActiveChatId == chat.Id) Conversation.ReleaseHeldReads();
    }
    // Undo send at quit (HeldSends): a message still in its wait goes back to its conversation's draft, before the drafts
    // are written below and before any window closes. Every quit path calls this first; App's shutdown calls it once more
    // with from=shutdown for anything they missed. The line says how many went back and how many drafts were written.
    internal async Task ReturnHeldSendsAsync(string from)
    {
        if (!outbox.IsHolding) return;
        var outcome = await HeldSends.ReturnToDraftsAsync(outbox, [Composer, .. conversationWindows.Composers]);
        if (outcome.Returned > 0) AppLog.Write($"quit undo-send returned={outcome.Returned} saved={outcome.Saved} from={from}");
    }

    private async void Window_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // With the tray icon, X hides the window and Message Link keeps running (Settings can turn this off).
        if (HideToTray()) { args.Cancel = true; return; }
        // Refused at once, before anything is awaited (the close itself is decided here). An approved close is checked too: the
        // conversation windows' own closing ran in between.
        var refusal = LeavePolicy.Blocker(ReadLeaveFacts(), LeaveWay.Quit);
        // This run is already ending: the window goes with it.
        if (refusal == "shutting_down") return;
        if (refusal is not null && !LeavePolicy.Asks(refusal))
        {
            args.Cancel = true;
            // The close was refused, so say so where the close happened rather than in a Settings card nobody is looking at.
            if (refusal == "notification") ShowActionNotice("Finishing a notification action. Close the app again when it completes.");
            return;
        }
        if (closingApproved) return;
        args.Cancel = true;
        if (await ReadyToLeaveAsync(CloseAction, _ => { })) await CloseWithConversationWindowsAsync();
    }

    // A conversation window can refuse to close: a dialog, a photo still sending, a draft it could not save. The busy
    // checks above ran before the confirm dialog, which holds only this window, so that state can have changed since.
    // Closing anyway would end the process under the send or drop the draft the window kept.
    // surface: false for a quit a tool asked for (QuitForCommandAsync), which says its refusal in the log only. Brought
    // forward, the hidden window could reopen and mark read the last conversation during an unattended build.
    private async Task CloseWithConversationWindowsAsync(bool surface = true)
    {
        // The windows open now are the ones to reopen next time, though this closes each of them (MainWindow.WindowRestore).
        try { await conversationWindows.FreezeLayoutAsync(); }
        catch (Exception failure) { AppLog.Write($"close conversation windows save error={failure.GetType().Name}"); }
        if (!await conversationWindows.CloseAllAsync())
        {
            conversationWindows.ThawLayout();
            if (!surface) { AppLog.Write("quit command refused reason=conversation_window"); return; }
            BringToFront(); // Quitting from the tray leaves nothing on screen to show the notice.
            ShowActionNotice("A conversation window is still busy. Close the app again when it finishes.");
            AppLog.Write("close refused reason=conversation_window");
            return;
        }
        closingApproved = true; Close();
    }

    private async void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (initialized) return;
        initialized = true;
#if DEBUG
        if (ShellNavigationProbe.Enabled)
        {
            if (ShellNavigationProbe.Preview) await RunShellPreviewAsync();
            else await RunShellNavigationProbeAsync();
            return;
        }
#endif
        // The welcome's sample conversations load the invented inbox and nothing else (MainWindow.Sample).
        if (SampleMode.Active) { await RunSampleAsync(); return; }
        BeginStartupNotices();
        try
        {
            // Draw the saved inbox right away (pre-warmed off the interface thread while the window built) without
            // waiting on the server connection or Google restore.
            if (!welcomeDue) await Chats.Inbox.LoadSavedAsync();
            if (closed) return;
            // The server restores every account; the launch restores nothing itself (MainWindow.LocalServer).
            await ConnectServedLaunchAsync();
            await CompleteStartupConversationLoadAsync();
        }
        finally { EndStartupNotices(); RestoreLoadsFinished(); }
    }
    private async Task ConnectAndLoadAsync()
    {
        bool otherSaved;
        Task phone;
        // Until the Connect below starts, nothing shows busy; the wait for the server's Google (MainWindow.LocalServer) keeps out of this window.
        connectingAndLoading = true;
        try
        {
            // A Connect already running (the Google follow-up's) is waited out, never taken as this one: returning then would
            // leave the launch without its sync loop, so no new message would reach the list's events or an open conversation
            // all session.
            await WaitForOtherConnectAsync();
            // What is saved and what is signed in is the server's to say, and it has said nothing until its first state: what follows decides from it.
            // Bounded, and a no-op for the sample (App.ServerReadyAsync).
            await App.Ports.ServerReadyAsync();
            await WaitForOtherConnectAsync();
            if (closed) return;
            googleSettingsHeld = false;
            await Sync.StopAsync();
            otherSaved = MessageLink.App.Services.ServiceSetup.OtherThanGoogle;
            phone = Connection.ConnectCommand.ExecuteAsync(null);
            // Its ending, connected or not, is how the launch's still-loading sign learns of a failure (MainWindow.StartupIndicator).
            NoteLaunchAttempt("google-direct:", phone);
        }
        finally { connectingAndLoading = false; }
        if (otherSaved)
        {
            ShowSettings(false);
            Sync.Start();
            await Chats.RefreshCommand.ExecuteAsync(null);
            if (closed) return;
            RunPendingLaunch();
        }
        await phone;
        if (closed) return;
        if (Connection.IsConnected || otherSaved)
        {
            ShowSettings(false);
            await Chats.RefreshCommand.ExecuteAsync(null);
            RunPendingLaunch();
            CheckInterruptedSends();
        }
        // A sign-in Google refused is being refreshed invisibly on the server: Settings opens only if that cannot help
        // (MainWindow.GoogleRecovery), rather than opening now and closing again a few seconds later.
        else if (App.Ports.GoogleAccount?.State is { SignInHeld: true }) googleSettingsHeld = true;
        else
        {
            // Nothing set up: the welcome, already on screen from the first frame, stays; Settings opens by itself only for a copy
            // past it whose services are all signed out. Either way a launch command waiting for the list (a jump-list task, the
            // tray's New chat) runs now and says what to do, rather than waiting for a list that never comes.
            if (!welcomeDue) ShowSettings(true);
            RunPendingLaunch();
        }
        if (!closed) Sync.Start();
    }

    // Bounded like the Connect itself; past it this one goes ahead, and the backend serializes the two.
    private async Task WaitForOtherConnectAsync()
    {
        if (!Connection.IsBusy) return;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (Connection.IsBusy && !closed && waited.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(100);
        AppLog.Write($"launch connect waited_for_other ms={waited.ElapsedMilliseconds} busy={(Connection.IsBusy ? "yes" : "no")}");
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => ShowSettings(true);
    internal void CloseSettings_Click(object sender, RoutedEventArgs e) { ShowSettings(false); ReturnedToConversation(); }
    // Settings opens on Accounts (on its list of pages when the window is narrow), or on the page a caller names; never on
    // the page it was left on.
    internal void ShowSettings(bool show, SettingsPage? page = null)
    {
        if (show) EnsureSettings();
        // Leaving Settings, or anything asking for the list, lands on the welcome while it applies (MainWindow.Welcome).
        var welcome = !show && welcomeDue;
        if (welcome) EnsureWelcome();
        if (SettingsLoaded)
        {
            var returning = !show && Root.IsLoaded && SettingsHost.Visibility == Visibility.Visible;
            Views.Motion.ConfigurePageReturn(SettingsHost, welcome ? WelcomeHost : Messenger, returning);
            if (show) settingsView!.Open(page);
            else settingsView!.LeaveScreen();
            SettingsHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        if (WelcomeHost is not null) WelcomeHost.Visibility = welcome ? Visibility.Visible : Visibility.Collapsed;
        var messenger = show || welcome ? Visibility.Collapsed : Visibility.Visible;
        // A show animation also plays when an ancestor is shown: a narrow window's last turn, still on the panes, would
        // run again over the return from Settings.
        if (Messenger.Visibility != messenger) Views.Motion.ConfigurePageTurn([ChatPane], [ConversationSurface, ConversationPane], back: false, animate: false);
        Messenger.Visibility = messenger;
        // Settings opened: the server's backup row is read afresh rather than from the answer kept for its redraws (MainWindow.Backup).
        if (show) ForgetServerBackupRow();
        UpdateSettingsStatus();
    }
    private async void ChatList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        selectedConversationOpen = Task.CompletedTask;
        MirrorPinnedSelection();
        if (ChatList.SelectedItem is not ChatItemViewModel chat) return;
        showingConversation = true; UpdateLayoutMode();
        if (chat.IsDraft) { NewChatHost.Visibility = Visibility.Visible; notificationPreferences.ActiveChatId = null; return; }
        NewChatHost.Visibility = Visibility.Collapsed;
        notificationPreferences.ActiveChatId = chat.Chat.Id;
        if (chat.Chat.Id == History.ActiveChatId) return;
        var (open, drawn) = OpenSelectedAsync(chat);
        selectedConversationOpen = open;
        // A first show being prepared waits only until the conversation's fresh copy is drawn (MainWindow.Shell).
        SelectionOpening?.Invoke(drawn);
        await open;
    }
    // The reads start at the click and the picture of the conversation being left is taken while they run, not a frame or
    // more in front of them. The history is covered only once the view model says this opening is still the current one:
    // an older one finishing its picture late would cover what a newer one showed.
    private (Task Open, Task Drawn) OpenSelectedAsync(ChatItemViewModel chat)
    {
        ImageSource? picture = null;
        var drawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = History.OpenAsync(chat.Chat, async () =>
        {
            picture = await Conversation.PictureConversationAsync();
            return ChatList.SelectedItem == chat; // Another chat was selected while the picture was taken.
        }, () => Conversation.BeginConversationSwitch(picture), () => drawn.TrySetResult());
        return (open, drawn.Task);
    }
    private void SetScope(InboxScope scope)
    {
        Chats.Scope = scope;
        showingConversation = false; UpdateLayoutMode();
    }
    private void Back()
    {
        showingConversation = false; ChatList.SelectedItem = null;
        UpdateLayoutMode(); ChatList.Focus(FocusState.Programmatic);
    }
    private void Root_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateLayoutMode();
    private void UpdateLayoutMode()
    {
        if (ChatPane is null || Conversation is null) return;
        UpdateTitleSearchLayout();
        var narrow = Root.ActualWidth < 800 && !threadListCollapsed;
        var list = narrow && showingConversation ? Visibility.Collapsed : Visibility.Visible;
        var conversation = narrow && !showingConversation ? Visibility.Collapsed : Visibility.Visible;
        if (ChatPane.Visibility != list || ConversationPane.Visibility != conversation) ConfigureNarrowTurn(narrow);
        ChatColumn.Width = threadListCollapsed ? new GridLength(90) : narrow ? showingConversation ? new GridLength(0) : new GridLength(1, GridUnitType.Star) : new GridLength(Math.Clamp(threadListWidth, 240, MaximumThreadWidth));
        ThreadDivider.Visibility = narrow || threadListCollapsed ? Visibility.Collapsed : Visibility.Visible;
        HistoryColumn.Width = narrow && !showingConversation ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ChatPane.Visibility = list;
        ConversationPane.Visibility = conversation;
        ConversationSurface.Visibility = conversation;
        Conversation.ShowBackButton = narrow;
        // The chat list sits on the window surface; the conversation card keeps even margins when it is alone.
        ConversationSurface.Margin = narrow ? new Thickness(12, 0, 12, 12) : new Thickness(0, 0, 12, 12);
        ConversationPane.Margin = narrow ? new Thickness(12, 0, 0, 0) : new Thickness(0);
        ApplyThreadPaneMode();
    }
    // A narrow window shows the list or the conversation in the same place, and moves between them as Settings moves
    // between its pages: the conversation comes in with the page entrance and goes back with the return. Only a turn
    // between the two in a narrow window on screen moves; a resize, the list folding to its rail and a launch's first
    // conversation change at once.
    private void ConfigureNarrowTurn(bool narrow)
    {
        var wasNarrow = ChatPane.Visibility != ConversationPane.Visibility;
        var animate = narrow && wasNarrow && Root.IsLoaded && AppWindow.IsVisible && !HeldForLaunch && startupConversation is not { Opening: true };
        UIElement[] list = [ChatPane], conversation = [ConversationSurface, ConversationPane];
        Views.Motion.ConfigurePageTurn(showingConversation ? list : conversation, showingConversation ? conversation : list, back: !showingConversation, animate);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent) => ConversationView.FindScrollViewer(parent);
}
