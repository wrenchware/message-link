using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// One open conversation: header, history, composer, typing, attachments, drag and drop, and read state. The main
// window hosts one for the chat selected in its list; each conversation window hosts one of its own.
public sealed partial class ConversationView : UserControl
{
    public ConversationViewModel History { get; }
    public ComposerViewModel Composer { get; }
    public AttachmentTransfers Transfers { get; }
    // Taken once, when the view is made: a Windows restart or an installer ends the app's services before the window's
    // Closed runs this view's Close, and looking them up again there throws.
    public MessageActionsViewModel Actions { get; } = App.Ports.MessageActions;
    private readonly ConnectionViewModel connection;
    private readonly ChatListViewModel chats;
    private readonly IAccessTokenStore accessTokens;
    private readonly List<Action> cleanup = [];
    private bool closed, windowActive;
    // The app's one dialog at a time (DialogGate), shared with the main window and every other conversation. Any dialog open
    // anywhere counts for what this view holds back (reading, Up to edit, its own questions); IsDialogOpen is this view's own.
    private MessageLink.Presentation.Services.DialogGate Dialogs => Actions.Dialogs;
    private bool dialogOpen => Dialogs.IsHeld;
    private long scrollRevision;

    // Set by the host: whether something covers the conversation (Settings, New chat, the media viewer, a dialog).
    public Func<bool> IsObscured { get; set; } = static () => false;
    public event EventHandler<FrameworkElement>? MenuRequested;
    public event EventHandler? BackRequested;
    public event EventHandler? GifKeyRequired;
    public bool IsDialogOpen => Dialogs.IsHeldBy(this);
    public bool ShowBackButton { set => BackButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }
    // Whether the hosting window has focus. Only the focused window marks its messages read.
    public bool IsWindowActive
    {
        get => windowActive;
        set
        {
            // Coming back to a conversation left on screen is when a stale layout gets its next pass.
            if (windowActive != value && value && History.ActiveChatId is not null) layoutWatch?.Resume("window", History.IsMerged, revealPending);
            else if (windowActive != value) layoutWatch?.Note("window inactive");
            windowActive = value; ScheduleVisibleRead();
            if (value) FocusComposerAfterViewer();
        }
    }

#if DEBUG
    // Every view made, weakly: the history probe counts how many outlive their scene.
    internal static readonly List<WeakReference<ConversationView>> ProbeInstances = [];
#endif
    public ConversationView(ConversationViewModel history, ComposerViewModel composer, AttachmentTransfers transfers,
        ConnectionViewModel connection, ChatListViewModel chats, IAccessTokenStore accessTokens)
    {
        History = history; Composer = composer; Transfers = transfers;
        this.connection = connection; this.chats = chats; this.accessTokens = accessTokens;
        // Before the service label is first drawn (InitializeComposeTransport), which reads its Admitted.
        phoneLink = new PhoneLinkStatus(composer, history, MainWindow.HealthOf, () => GoogleAccount, TimeProvider.System, ProgressIndicator.Launched, AppLog.Write);
        phoneLink.PropertyChanged += PhoneLink_PropertyChanged;
        OnClose(phoneLink.Dispose);
        InitializeVisibleRead();
#if DEBUG
        ProbeInstances.Add(new(this));
#endif
        InitializeComponent();
        InitializeDetailsPane();
        DataContext = this;
        CallHistoryCard.TextRequested += CallHistoryText_Click;
        InitializeComposeTransport();
        InitializeSimChip();
        InitializeDirectTyping();
        InitializeTypingFrames();
        InitializeCopyNumber();
        InitializeMergeBadge();
        InitializePaintWatch();
        InitializeNotices();
        InitializeDragDrop();
        InitializeStagedPhotos();
        InitializeSendButton();
        InitializeSendLater();
        InitializeRepeats();
        InitializeVoiceNotes();
        InitializeMotion();
        InitializeSourceFilter();
        InitializeRoutePin();
        InitializeRouteAsk();
        InitializeInlineEdit();
        InitializeReplyStrip();
        InitializeUpToEdit();
        // Another device's draft never replaces words in the box the caret is in (a client of a server only has any to arrive).
        ComposeBox.GotFocus += (_, _) => Composer.InputFocused = true;
        ComposeBox.LostFocus += (_, _) => Composer.InputFocused = false;
        OnClose(() => Composer.InputFocused = false);
        History.LinkPreviewsEnabled = AppPreferences.LoadLinkPreviews;
        void PreferencesChanged()
        {
            if (!closed) History.LinkPreviewsEnabled = AppPreferences.LoadLinkPreviews;
        }
        AppPreferences.Changed += PreferencesChanged;
        OnClose(() => AppPreferences.Changed -= PreferencesChanged);
        // Private reading holds link pages back too (ConversationViewModel.LinkPreviews), so a change applies to the
        // conversation on screen at once. Raised on whichever thread changed it.
        if (App.Ports.PrivateReading is { } privateReading)
        {
            void PrivateReadingChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() => { if (!closed) History.ReconsiderLinkPreviews(); });
            privateReading.Changed += PrivateReadingChanged;
            OnClose(() => privateReading.Changed -= PrivateReadingChanged);
        }
        // Reactions, edits and deletes made here show in the history at once (PendingRows).
        var following = History.ShowMadeBy(Actions);
        OnClose(following.Dispose);
        Transfers.PropertyChanged += (_, _) => UpdateSendButton();
        Composer.SendCommand.CanExecuteChanged += (_, _) => UpdateSendButton();
        UpdateSendButton();
        Composer.PropertyChanged += (_, e) =>
        {
            if (closed) return;
            if (e.PropertyName == nameof(Composer.IsLive)) { Transfers.SetLive(Composer.IsLive); Actions.SetLive(Composer.IsLive); }
            if (e.PropertyName == nameof(Composer.Text)) { MessageLink.Presentation.Services.UiActivity.Keystroke(); ComposerTextChanged(); layoutWatch?.Cause("typing"); }
            if (e.PropertyName == nameof(Composer.HasReply) && Composer.HasReply) ComposeBox.Focus(FocusState.Programmatic);
        };
        // A read skipped because the conversation's own service was not connected yet (a launch reopening it from local history
        // before the restore finished) is tried again when that service connects, not left for the next scroll or click. Not at
        // once: what is on screen is from before the connection, and messages that came meanwhile arrive only with the reload the
        // connection starts, so the read waits for that reload (its end reads again) or VisibleRead.ReloadWait.
        var health = App.Ports.ConnectionHealth;
        void ServiceConnected(string scope) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            if (visibleRead.ServiceConnected(scope))
            {
                reloadWaitTimer ??= OwnTimer((_, _) => ScheduleVisibleRead(), VisibleRead.ReloadWait);
                reloadWaitTimer.Stop(); reloadWaitTimer.Start();
                // The service only, never the account: a Voice scope carries its account key.
                var service = scope.StartsWith(MessageLink.Protocol.ProviderScopes.VoicePrefix, StringComparison.Ordinal) ? "voice" : scope.TrimEnd(':');
                MessageLink.App.Services.AppLog.Write($"read waits for reload service={service}");
            }
        });
        health.Connected += ServiceConnected;
        OnClose(() => health.Connected -= ServiceConnected);
        // A window opened while the connection is already live starts with sending enabled.
        Transfers.SetLive(Composer.IsLive);
        History.HistoryChanged += History_Changed;
        History.WindowLeaving += History_WindowLeaving;
        History.ActiveChatChanged += ActiveChat_Changed;
        History.SendChatChanged += SendChat_Changed;
        History.CanChangeAutomaticRoute = () => ConversationViewModel.AutomaticRouteMayMove(Composer.IsReady, Composer.Text.Length > 0 || Composer.IsEditing,
            Composer.HasReply, Transfers.HasPhotoDrafts, IsHoldingRecording);
        // A message from this composer through a service a merged conversation's filter hides shows every service again.
        void OwnSend(object? sender, string chatId) { if (!closed) History.ShowAllForOwnSend(chatId); }
        Composer.Sending += OwnSend;
        OnClose(() => Composer.Sending -= OwnSend);
        Composer.PrepareReplyRouteAsync = async id =>
        {
            // Written in its own window: that window's composer takes the reply, on its own route (WrittenElsewhere).
            if (IsWrittenElsewhere(History.ActiveChatId) || !History.SelectSendRoute(id)) return false;
            await sendSelection;
            return !closed && History.SendChatId == id && Composer.ChatId == id;
        };
        OnClose(() =>
        {
            History.HistoryChanged -= History_Changed;
            History.WindowLeaving -= History_WindowLeaving;
            History.ActiveChatChanged -= ActiveChat_Changed;
            History.SendChatChanged -= SendChat_Changed;
            History.CanChangeAutomaticRoute = null;
            Composer.PrepareReplyRouteAsync = null;
            visibleRead.Cancel();
        });
        UpdateCallHistoryUi();
    }

    private void OnClose(Action action) => cleanup.Add(action);
    // A timer whose Tick is detached on close. The native timer holds its Tick handler through a strong handle and the
    // handler holds this view, so an attached handler keeps every closed view alive, running or not: every popped-out
    // conversation, and in the history probe all of its 28 views, whose weight makes each full collection pause the
    // interface for up to 3.6 s (HistoryLayoutProbe.Leak shows a timer's owner collected only once its Tick is removed).
    private Microsoft.UI.Dispatching.DispatcherQueueTimer OwnTimer(Windows.Foundation.TypedEventHandler<Microsoft.UI.Dispatching.DispatcherQueueTimer, object> tick,
        TimeSpan interval, bool repeating = false)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = interval;
        timer.IsRepeating = repeating;
        timer.Tick += tick;
        OnClose(() => { timer.Stop(); timer.Tick -= tick; });
        return timer;
    }

    // Called by the host when its window closes.
    public void Close()
    {
        if (closed) return;
        closed = true;
        StopHistoryFrames();
        // Each step on its own: one that fails (as the notices' does once the app's services have ended) must not
        // leave the timers after it attached, which keeps the whole view alive.
        foreach (var action in cleanup)
        {
            try { action(); }
            catch (Exception failure) { MessageLink.App.Services.AppLog.Write($"conversation close step failed type={failure.GetType().Name}"); }
        }
        cleanup.Clear();
    }

    public void FocusMessages() { if (!closed) MessageList.Focus(FocusState.Programmatic); }

    private Task sendSelection = Task.CompletedTask;
    private void ActiveChat_Changed(object? sender, string? id)
    {
        if (id is null) layoutWatch?.End("closed");
        else if (layoutWatch is null) layoutWatchPending = true;
        else layoutWatch.Begin(History.IsMerged, revealPending);
        ComposerNotice.IsOpen = false; followLatest = true;
        ActiveChatChangedForRecording(id);
        UpdateComposerElsewhere();
        UpdateCallHistoryUi();
    }
    private async void SendChat_Changed(object? sender, string? id)
    {
        try
        {
            // A recording belongs to the route it was started on (ConversationView.VoiceNotes).
            SendRouteChangedForRecording(id);
            await SelectSendChatAsync(id);
        }
        catch (Exception failure) { MessageLink.App.Services.AppLog.Write($"conversation route change failed type={failure.GetType().Name}"); }
    }

    private readonly PhoneLinkStatus phoneLink;
    private void PhoneLink_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (closed) return;
        if (args.PropertyName == nameof(PhoneLinkStatus.Visible)) PhoneConnectionStatus.Visibility = phoneLink.Visible ? Visibility.Visible : Visibility.Collapsed;
        else if (args.PropertyName == nameof(PhoneLinkStatus.Text)) PhoneConnectionText.Text = phoneLink.Text;
        else if (args.PropertyName == nameof(PhoneLinkStatus.Admitted)) UpdateComposeTransport();
    }

    private bool IsGoogleSend => string.Equals(History.SendChat?.Network, "Google Messages", StringComparison.OrdinalIgnoreCase);
    private static MessageLink.Core.Services.IGoogleMessagesAccount? GoogleAccount =>
        App.Ports.GoogleAccount;

    private void ConversationPane_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 520;
        var edges = compact ? new ViewEdges(12, 4) : new ViewEdges(16, 12);
        if (edges != OuterEdges) { OuterEdges = edges; OuterEdgesChanged?.Invoke(this, EventArgs.Empty); }
        ConversationHeader.Padding = compact ? new Thickness(12, 12, 15, 8) : new Thickness(20, 16, 23, 12);
        ComposerArea.Padding = compact ? new Thickness(10, 4, 14, 14) : new Thickness(20, 4, 32, 32);
        MessageList.Margin = compact ? new Thickness(0, 0, 4, 0) : new Thickness(0, 0, 12, 0);
        JumpToLatest.Margin = compact ? new Thickness(0, 0, 14, 10) : new Thickness(0, 0, 32, 12);
        // Room left beside it for the services arrow.
        ConversationSubtitle.MaxWidth = compact ? Math.Max(120, e.NewSize.Width - 150) : double.PositiveInfinity;
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void ConversationMore_Click(object sender, RoutedEventArgs e) => MenuRequested?.Invoke(this, (FrameworkElement)sender);

    private async void ServicePicker_RouteSelected(object? sender, ConversationMember member)
    {
        if (closed || !Composer.CanChooseRoute) return;
        await History.OpenMemberAsync(member);
        await sendSelection;
        if (!closed) ComposeBox.Focus(FocusState.Programmatic);
    }

    private bool openingSearchResult;
    // Opens a search result (or a saved message, a reminder, a gallery photo) and puts its message in the middle of the
    // view. The history stays covered while older pages are read and the message is placed, as a conversation switch is,
    // so nothing is seen arriving or moving; it is shown once the message has held still, and the message is lit up as a
    // quoted one is after a jump. Older history then waits for the reader's own scroll before loading by itself, as after
    // a quote jump. False when the conversation changed before it finished.
    public async Task<bool> OpenSearchHitAsync(SearchHit hit)
    {
        openingSearchResult = true;
        visibleRead.Cancel();
        followLatest = false; scrollRevision++;
        var scrolls = userScrolls;
        Views.MessageBubble? found = null;
        try
        {
            // Covered from the start, behind a picture of what was there, as a switch from the list is: a result in the
            // conversation already open has no switch of its own, and one elsewhere would otherwise blank the old one at once.
            if (hit.Message is not null && !revealPending)
            {
                var openings = History.Openings;
                var picture = await PictureConversationAsync();
                if (closed) return false;
                // A conversation chosen while the picture was taken is the one that opens.
                if (History.Openings != openings) return false;
                BeginConversationSwitch(picture);
            }
            var reached = await History.OpenSearchResultAsync(hit);
            if (closed || !History.ContainsChat(hit.Chat.Id)) return false;
            followLatest = false; scrollRevision++;
            if (reached && hit.Message is { } message && History.Messages.FirstOrDefault(m => m.Message.Id == message.Id && m.Message.ChatId == message.ChatId) is { } row)
            {
                StopLatestReveal();
                quoteJumpHold = true; userScrollAt = 0; HideDatePill();
                layoutWatch?.Resume("search jump", History.IsMerged, revealPending);
                layoutWatch?.Note("search jump", cause: true);
                CentreOn(row);
                found = await SettleOnAsync(row, () => closed || !History.ContainsChat(hit.Chat.Id) || userScrolls != scrolls);
                // Another conversation chosen while it settled is the one open now; the window must not select this one again.
                if (closed || !History.ContainsChat(hit.Chat.Id)) return false;
            }
            // No message to go to, or one out of reach (its notice says why): the conversation opens at its newest message.
            else followLatest = true;
        }
        finally { openingSearchResult = false; UpdateJumpButton(); }
        if (!followLatest) { RevealConversation(); found?.Spotlight(); }
        else if (revealPending) SettleLatestBeforeReveal(++scrollRevision, History.ActiveChatId);
        else ScrollToLatest();
        return true;
    }

    private void History_Changed(object? sender, bool preserveAnchor)
    {
        MessageLink.Presentation.Services.UiActivity.HistoryUpdate();
        if (History.IsLiveRender && !History.IsContentOnlyUpdate && followLatest && !revealPending &&
            FindScrollViewer(MessageList) is { } arrivalViewer)
            arrivalOrigin = (arrivalViewer.VerticalOffset, History.LiveArrivals, DateTimeOffset.UtcNow, History.ActiveChatId);
        NoteHistoryFrames();
        // A message landing in the open conversation gets a short watch of its own.
        if (History.IsLiveRender && !History.IsContentOnlyUpdate && History.ActiveChatId is not null)
            layoutWatch?.Resume("arrival", History.IsMerged, revealPending);
        layoutWatch?.Render(History.IsLiveRender, History.IsContentOnlyUpdate, preserveAnchor);
        UpdateCallHistoryUi();
        AnimateConversationSwitch();
        // A cold provider may answer after the loading pane has already been revealed. HistoryChanged runs
        // before inserting its rows, so cover that first batch now, before virtualization realizes them onscreen.
        // A warm switch was already covered, and an update to readable history stays visible.
        if (!revealPending && History.Messages.Count == 0 && !History.IsLiveRender) BeginConversationSwitch();
        // UpdateCallHistoryUi above keeps the list and composer visibility right from the first render; the rows it and
        // the new-message count read are read again once this render has applied them.
        QueueReadingChanges();
        ScheduleVisibleRead();
        if (History.IsContentOnlyUpdate)
        {
            // Retain the anchor while reading older messages. At the bottom, a reaction can make the newest row taller;
            // follow that growth so its new chip does not drop behind the composer.
            var followContentGrowth = followLatest;
            var contentScrollRevision = ++scrollRevision;
            var contentRevision = ++contentLayoutRevision;
            contentLayout = true;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (closed || contentRevision != contentLayoutRevision) return;
                MessageList.UpdateLayout();
                if (FindScrollViewer(MessageList) is { } viewer) lastExtent = viewer.ScrollableHeight;
                contentLayout = false;
                if (followContentGrowth && followLatest && contentScrollRevision == scrollRevision)
                {
                    if (revealPending) SettleLatestBeforeReveal(contentScrollRevision, History.ActiveChatId);
                    else ScrollToLatest();
                }
            });
            return;
        }
        ++contentLayoutRevision; contentLayout = false;
        // A small upward scroll is deliberate, including while a preview/receipt arrives. Only an explicit send
        // (preserveAnchor is already false) or the reader returning to the end resumes following.
        if (History.IsLiveRender && followLatest) preserveAnchor = false;
        if (!preserveAnchor) followLatest = true;
        else followLatest = false;
        var revision = ++scrollRevision;
        var chatId = History.ActiveChatId;
        string? anchor = null;
        double anchorY = 0;
        // The history's first row draws its date divider by what is above it, and an older page changes that. Anchored on the
        // first row, its top stays while its divider goes, and every message on screen rises by the divider's height (38.5
        // px, the history window probe's older page at the top of a window; ordinary paging does the same when
        // the first row is on screen). The row after it draws the same either way, so it holds the place whenever it is on
        // screen too, and the first row's message stays where it was above it.
        // Looked for from the panel's first visible row (a row or two before it, for a page just added above), not from the conversation's first
        // message: from 0 it would ask every row of a long history for its container on each live render while scrolled up.
        // Nothing found there (the panel's index from before a change) looks through the whole history.
        if (preserveAnchor)
        {
            var from = MessageList.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: >= 0 } shown ? Math.Max(0, shown.FirstVisibleIndex - 2) : 0;
            FindAnchor(from);
            if (anchor is null && from > 0) FindAnchor(0);
        }
        void FindAnchor(int from)
        {
            for (var index = from; index < History.Messages.Count; index++)
                if (MessageList.ContainerFromItem(History.Messages[index]) is FrameworkElement container &&
                    container.TransformToVisual(MessageList).TransformPoint(new Windows.Foundation.Point()).Y is var y && y + container.ActualHeight > 0 && y < MessageList.ActualHeight)
                {
                    anchor = MessageIdentity.Key(History.Messages[index].Message); anchorY = y;
                    if (index > 0 || y + container.ActualHeight >= MessageList.ActualHeight) break;
                }
        }
        // A thumb drag or a pan under way when the page lands owns the view, as it does the hold after it: its steps between
        // here and the correction below move the rows, and the correction would put them back where they were before those steps
        // (53 px against a thumb drag). The list keeps its rows in view through the insertion by itself.
        var readerScrolled = ReaderScrolling;
        positioningQueued = revision;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (positioningQueued == revision) positioningQueued = 0;
            if (closed || revision != scrollRevision || History.ActiveChatId != chatId) return;
            // A conversation switch is revealed only after the history reaches its final position.
            if (History.Messages.Count == 0) { RevealConversation(); return; }
            if (!preserveAnchor)
            {
                // Always settled, animated or not. A newly realised virtualised history refines its extent for
                // several frames, so one scroll lands short of the end; the settling loop takes it the rest of the way.
                // It runs with animation effects off too (so in every remote desktop session); only revealing is the
                // animated path's business. A live insertion already has native last-item anchoring and layout
                // corrections. Restarting the opening timer on each send forces repeated synchronous layout/scrolls
                // during its entrance.
                if (revealPending) SettleLatestBeforeReveal(revision, chatId);
                else ScrollToLatest();
                return;
            }
            var target = anchor is null || readerScrolled || ReaderScrolling ? null : History.Messages.FirstOrDefault(m => MessageIdentity.Key(m.Message) == anchor);
#if DEBUG
            JumpTrace($"anchor i={(target is null ? -1 : History.Messages.IndexOf(target))} y={anchorY:0}{(readerScrolled || ReaderScrolling ? " reader" : "")}");
#endif
            if (target is null) { RevealConversation(); return; }
            adjustingScroll = true;
            try
            {
                // A realized anchor can be corrected directly; scrolling it to the top first creates a visible bounce.
                if (MessageList.ContainerFromItem(target) is not FrameworkElement)
                    MessageList.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
                MessageList.UpdateLayout();
                // Rows the correction brings into view above the anchor are realized only then, and their real heights
                // replace the list's estimates: one correction leaves the rows 19.2 px low when the row just above the anchor
                // proves taller than estimated (the history window probe's older page). Corrected again, as
                // CentreRealized does, within this one turn, so no frame shows the rows anywhere else. Measured on the row
                // that holds the message itself, never on a container still being recycled.
                if (FindScrollViewer(MessageList) is { } viewer)
                    for (var pass = 0; pass < 5; pass++)
                    {
                        // The row that holds the message, or inside the panel's visible range the row at its index, which is
                        // realized before it holds its message (the scan alone misses the anchor while it is the first row
                        // shown). Never ContainerFromItem: it can answer with a recycled container 18,586 px away (the window's
                        // older page, which renders from the top).
                        var container = RealizedRowFor(target) as FrameworkElement;
                        if (container is null && MessageList.ItemsPanelRoot is ItemsStackPanel visible && History.Messages.IndexOf(target) is var at &&
                            at >= visible.FirstVisibleIndex && at <= visible.LastVisibleIndex)
                            container = MessageList.ContainerFromIndex(at) as FrameworkElement;
                        // A row still holding the message but parked far off (recycled, about to be reused) is no measure:
                        // one can answer 18,586 px away. Only a row within a screen of the view is believed.
                        if (container is not null && container.TransformToVisual(MessageList).TransformPoint(new Windows.Foundation.Point()).Y is var where &&
                            (where < -MessageList.ActualHeight || where > 2 * MessageList.ActualHeight))
                            container = null;
                        if (container is null)
                        {
#if DEBUG
                            JumpTrace(FormattableString.Invariant($"anchor pass={pass} unrealized"));
#endif
                            // Just outside the view, ScrollIntoView lands on the same estimate every time (one row past it):
                            // half a screen towards it realizes it instead. Further away, it is brought into view.
                            if (MessageList.ItemsPanelRoot is ItemsStackPanel near && near.FirstVisibleIndex >= 0 &&
                                History.Messages.IndexOf(target) is var index && index >= near.FirstVisibleIndex - 5 && index <= near.LastVisibleIndex + 5)
                                viewer.ChangeView(null, viewer.VerticalOffset + (index < near.FirstVisibleIndex ? -1 : 1) * MessageList.ActualHeight / 2, null, true);
                            else MessageList.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
                            MessageList.UpdateLayout();
                            continue;
                        }
                        var y = container.TransformToVisual(MessageList).TransformPoint(new Windows.Foundation.Point()).Y;
#if DEBUG
                        JumpTrace(FormattableString.Invariant($"anchor pass={pass} dy={y - anchorY:0.#}"));
#endif
                        if (Math.Abs(y - anchorY) < .5) break;
                        viewer.ChangeView(null, viewer.VerticalOffset + y - anchorY, null, true);
                        MessageList.UpdateLayout();
                    }
            }
            finally { adjustingScroll = false; }
            HoldAnchor(target, anchorY, revision);
            RevealConversation();
        });
    }

    // Settled in its turn, the anchor still moves 18.8 px a few frames later: the list keeps its first visible row in place
    // while the rows above the anchor take their final heights (the history window probe's older page). So for
    // a moment it is held: each layout pass that moves it is corrected within that pass, before it is drawn, as the bottom
    // anchor holds the end. Let go after 600 ms, or as soon as the reader scrolls: a new scroll changes scrollRevision, and a
    // drag or a pan begun before is still under way. Neither the view changes that follow a scroll (userScrollAt) nor a
    // few quiet passes end it: the panel moves its offset as those heights come in, which lets go 34 ms in, and six quiet
    // passes come within 63 ms, before the last heights; the rows then rise 155 px (the history window probe's older page
    // in a full run).
    private void HoldAnchor(MessageItemViewModel target, double anchorY, long revision)
    {
        if (FindScrollViewer(MessageList) is not { } viewer) return;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var holding = true;
        var limit = DispatcherQueue.CreateTimer();
        void Release()
        {
            if (!holding) return;
            holding = false;
            MessageList.LayoutUpdated -= Hold;
            limit.Stop(); limit.Tick -= Expired;
        }
        void Expired(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => Release();
        void Hold(object? sender, object args)
        {
            if (closed || revision != scrollRevision || ReaderScrolling ||
                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds > 600) { Release(); return; }
            if (RealizedRowFor(target) is not FrameworkElement row) return;
            var dy = row.TransformToVisual(MessageList).TransformPoint(new Windows.Foundation.Point()).Y - anchorY;
            if (Math.Abs(dy) < .5) return;
#if DEBUG
            JumpTrace(FormattableString.Invariant($"anchor held dy={dy:0.#}"));
#endif
            adjustingScroll = true;
            try { viewer.ChangeView(null, viewer.VerticalOffset + dy, null, true); }
            finally { adjustingScroll = false; }
        }
        limit.Interval = TimeSpan.FromMilliseconds(700); limit.IsRepeating = false;
        limit.Tick += Expired;
        MessageList.LayoutUpdated += Hold;
        // The timer lets go whatever happens (no OnClose entry per paging, which would grow for the whole session).
        limit.Start();
    }

    private void UpdateCallHistoryUi()
    {
        var chat = History.CurrentChat;
        var callsOnly = Services.GoogleVoice.GoogleVoiceModels.CallHistoryOnly(chat);
        CallHistoryCard.Visibility = callsOnly ? Visibility.Visible : Visibility.Collapsed;
        // The card is the conversation here, so the history it would cover is taken out of the tree rather than
        // hidden behind it: nothing to tab into, and no half-drawn bubble showing through a translucent theme.
        MessageList.Visibility = callsOnly ? Visibility.Collapsed : Visibility.Visible;
        ComposerArea.Visibility = !callsOnly && History.HasConversation ? Visibility.Visible : Visibility.Collapsed;
        if (!callsOnly || chat is null) return;
        var name = CallHistoryName(chat);
        // The loaded item is authoritative; the conversation-list preview stands in until history arrives.
        var item = History.Messages.LastOrDefault()?.Message ?? chat.Preview;
        CallHistoryCard.Show(item, name);
    }

    private static string CallHistoryName(ChatSummary chat)
    {
        var name = chat.Participants.FirstOrDefault()?.DisplayName;
        return string.IsNullOrWhiteSpace(name) ? chat.Title : name;
    }

    private bool callHistoryTexting;
    private async void CallHistoryText_Click(object? sender, EventArgs args)
    {
        var chat = History.CurrentChat;
        if (callHistoryTexting || chat is null) return;
        var candidates = Services.DirectTextRoutes.Candidates(chat);
        if (candidates.Count == 0) return;
        // The person the routes are for, named with them: asking the providers takes up to ten seconds each, and the view may show someone else by then.
        var name = CallHistoryName(chat);
        bool StillShown() => History.CurrentChat?.Id == chat.Id;
        callHistoryTexting = true;
        try
        {
            var routes = await AvailableTextRoutesAsync(candidates);
            // Moved on meanwhile: nothing is asked or opened for the conversation left behind (the question named the one shown now).
            if (!StillShown()) return;
            if (routes.Count == 0)
            {
                await ReportTextFailureAsync("Neither Google Voice nor Google Messages can start a conversation right now. Connect an account in Settings and try again.");
                return;
            }
            // One way through is not a question worth asking.
            if (routes.Count > 1 && !CanAskHere()) return;
            var chosen = routes.Count == 1 ? routes[0] : await ChooseTextRouteAsync(routes, name);
            if (chosen is null || !StillShown()) return;
            // An existing conversation opens as it is; only a person with no thread yet needs the provider to make one.
            var started = (App.Ports.ContactBackend as IDirectChatLookup)?.FindDirectChat(chosen.Person)
                ?? await App.Ports.ContactBackend.StartDirectAsync(chosen.Person, false);
            // Starting can take as long as the asking did: a view closed or moved on meanwhile opens nothing over what was chosen since.
            if (closed || !StillShown()) return;
            if (App.Ports.Main is { } main)
            {
                main.OpenStartedChat(started);
                main.BringToFront();
            }
        }
        catch (Exception failure) { if (StillShown()) await ReportTextFailureAsync(failure.Message); }
        finally { callHistoryTexting = false; }
    }

    // Each provider answers for itself. One that cannot answer, or takes too long to, is left out of the choice
    // rather than failing the whole action or being offered as a route that would refuse the send later.
    private static async Task<IReadOnlyList<Services.DirectTextRoute>> AvailableTextRoutesAsync(IReadOnlyList<Services.DirectTextRoute> candidates)
    {
        var routes = new List<Services.DirectTextRoute>();
        foreach (var route in candidates)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { if ((await App.Ports.ContactBackend.GetContactOptionsAsync(route.AccountId, timeout.Token)).CanStart) routes.Add(route); }
            catch { /* Unknown capability is unavailable; this provider simply is not offered. */ }
        }
        return routes;
    }

    // The dialogs this view opens itself (GIFs are a tab in the composer's picker). They hold the dialog lease, so closing
    // the app or opening a photo still waits for a dialog the user is looking at. None while another dialog is open.
    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return ContentDialogResult.None;
        return await dialog.ShowAsync();
    }

    private async Task<Services.DirectTextRoute?> ChooseTextRouteAsync(IReadOnlyList<Services.DirectTextRoute> routes, string name)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Text {name}",
            Content = "Your Google Voice number and your phone's own number reach the same person, and the reply comes back to whichever you use.",
            PrimaryButtonText = routes[0].Network,
            SecondaryButtonText = routes[1].Network,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        return await ShowDialogAsync(dialog) switch
        {
            ContentDialogResult.Primary => routes[0],
            ContentDialogResult.Secondary => routes[1],
            _ => null,
        };
    }

    // The asking above can take ten seconds a provider: by then the window may be closed or covered, or hold another dialog, and a second ContentDialog
    // throws. Inside the card's async void handler that throw ends the app.
    private bool CanAskHere() => !closed && XamlRoot is not null && !dialogOpen && !IsObscured();

    private async Task ReportTextFailureAsync(string message)
    {
        if (!CanAskHere()) return;
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "Couldn't open text conversation",
            Content = message, CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close };
        try { await ShowDialogAsync(dialog); }
        catch (Exception failure) { MessageLink.App.Services.AppLog.Write($"call card text failure_dialog error={failure.GetType().Name}"); }
    }

    internal static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        if (parent is ScrollViewer scroll) return scroll;
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindScrollViewer(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }
}
