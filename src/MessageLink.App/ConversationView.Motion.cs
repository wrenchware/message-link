using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;

namespace MessageLink.App;

// Motion inside a conversation: overlays, and switching from one conversation to the next.
public sealed partial class ConversationView
{
    private string? animatedChatId;

    private void InitializeMotion()
    {
        Motion.AnimateVisibility(JumpToLatest, scale: .85f);
        // Rises from fully behind the composer edge (the TypingPeek strip clips it); no grow, which scaled from a corner.
        Motion.Peek(DirectTypingIndicator, 30);
        // DropOverlay is x:Load="False" and configures AnimateVisibility on first drag (EnsureDropOverlay).
        // In-layout composer previews only animate in; fading out would overlap the collapsed space.
        Motion.AnimateVisibility(ReplyPreview, rise: 8, hide: false);
        Motion.AnimateVisibility(AttachmentPreview, rise: 4, hide: false);
        MessageList.ContainerContentChanging += (_, args) =>
        {
            // Saved history may gain newer rows before the opening layout settles. The whole conversation has
            // its reveal motion; a per-message entrance started underneath it can still be moving when it opens.
            if (args.Item is not MessageLink.Presentation.ViewModels.MessageItemViewModel row) return;
            if (revealPending) row.AnimateEntrance = false;
            else if (row.AnimateEntrance) layoutWatch?.Entrance();
        };
        History.PropertyChanged += History_LoadingChanged;
        OnClose(() =>
        {
            History.PropertyChanged -= History_LoadingChanged;
            initialLoadingTimer?.Stop();
        });
        UpdateInitialLoadingIndicator();
    }

    // While the window is about to open its first conversation, "Your conversations" and its picture are held back:
    // shown, they would be on screen for a moment before being replaced. Released once a conversation opens, or once
    // startup decides there is none to open, which shows the empty state.
    private bool emptyStateHeld;
    internal void HoldEmptyState(bool hold)
    {
        if (emptyStateHeld == hold) return;
        emptyStateHeld = hold;
        UpdateEmptyState();
    }
    private void UpdateEmptyState()
    {
        var hide = emptyStateHeld && !History.HasConversation;
        EmptyConversationArt.Opacity = hide ? 0 : 1;
        ConversationHeader.Opacity = hide ? 0 : 1;
        if (History.HasConversation) emptyStateHeld = false;
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? initialLoadingTimer;
    private void History_LoadingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(History.HasConversation)) UpdateEmptyState();
        if (args.PropertyName == nameof(History.ShowInitialLoading)) UpdateInitialLoadingIndicator();
        // A message arriving live is drawn while its realtime update still holds the conversation busy, which is when
        // the visible read was checked. Check again as the update finishes, or an open, read conversation stays bold.
        else if (args.PropertyName == nameof(History.IsBusy) && !History.IsBusy) { visibleRead.HistorySettled(); ScheduleVisibleRead(); }
    }
    private static readonly TimeSpan InitialLoadingDelay = TimeSpan.FromMilliseconds(400);
    private void UpdateInitialLoadingIndicator()
    {
        if (!History.ShowInitialLoading)
        {
            initialLoadingTimer?.Stop();
            InitialLoadingIndicator.IsActive = false;
            InitialLoadingIndicator.Visibility = Visibility.Collapsed;
            return;
        }
        if (InitialLoadingIndicator.IsActive || initialLoadingTimer?.IsRunning == true) return;
        // Long enough that an ordinary open never reaches it. This only appears while the pane is empty, and a conversation
        // fills it from the local archive before the phone answers: at 180 ms the ring shows in the gap before that archived
        // copy paints and goes again as soon as it does, which reads as a flash rather than as an explanation. Messenger
        // opens take either about a millisecond, answered from what the helper already holds, or about 1.4 seconds when it
        // has to fetch; nothing measured lands between 400 ms and that, so this separates the two rather than splitting either.
        initialLoadingTimer ??= OwnTimer(InitialLoadingTimer_Tick, InitialLoadingDelay);
        initialLoadingTimer.Start();
    }
    private void InitialLoadingTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (closed || !History.ShowInitialLoading) return;
        InitialLoadingIndicator.Visibility = Visibility.Visible;
        InitialLoadingIndicator.IsActive = true;
    }

    private bool revealPending;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? revealTimer;
    private readonly System.Diagnostics.Stopwatch switchClock = new();
    // Fade-through: a picture of the conversation being left fades out over PictureFade while the live list behind it is
    // emptied and the next one put in place, and the next fades in after the picture has gone, so the two never overlap (a
    // crossfade of two histories reads as a flicker). A history with nothing to show yet is revealed with its loading
    // state after RevealLimit. A copy saved on this device, which may be missing recent messages, waits up to
    // StaleCopyGrace for the current history, so that's what fades in; a current copy is shown as soon as it is in place.
    // The scroll revision of a render whose positioning pass is queued and has not run; 0 when none is.
    private long positioningQueued;
    private static readonly TimeSpan PictureFade = TimeSpan.FromMilliseconds(120), RevealLimit = TimeSpan.FromMilliseconds(700),
        StaleCopyGrace = TimeSpan.FromMilliseconds(450), SearchRevealBound = TimeSpan.FromMilliseconds(2500), RevealSlide = TimeSpan.FromMilliseconds(110);

    // A picture of the history on screen, taken while the next one's reads run, stands in for it once the switch goes ahead
    // (BeginConversationSwitch) and fades out while the live list behind it changes. Nothing the open changes on the way,
    // in the rows or the list's layout, shows through it. The title has none: the new one is known the moment the
    // conversation is chosen and shows at once, which is what tells the click landed while the history is still hidden.
    // Fading it through with the history makes every switch read as slow. Null when there is nothing to picture, while a
    // switch is already hidden, with animation effects off, or when the list can't be rendered.
    internal async Task<ImageSource?> PictureConversationAsync()
    {
        if (!Motion.Enabled || closed || revealPending || History.Messages.Count == 0) return null;
        if (MessageList.ActualWidth < 1 || MessageList.ActualHeight < 1) return null;
        try
        {
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(MessageList);
            return closed ? null : bitmap;
        }
        catch (Exception) { return null; }
    }

    // Hiding the history while the next one is put in place is not an animation, whatever fades it afterwards.
    // A newly realised list refines its extent for several frames and is scrolled to the end on each of them; with
    // animation effects off nothing else covers that, and switching conversations would show the rows being redrawn
    // and the view jumping down to catch up. The picture and the fades stay behind Motion.Enabled (they are
    // decoration), but the list is hidden until it has settled either way.
    internal void BeginConversationSwitch() => BeginConversationSwitch(null);
    internal void BeginConversationSwitch(ImageSource? picture)
    {
        if (closed) return;
        layoutWatch?.Covered();
        StopLatestReveal();
        latestRevealClock.Reset();
        revealPending = true;
        Motion.SetOpacity(MessageList, 0);
        FadeOutPicture(picture);
        revealTimer ??= OwnTimer((_, _) => ShowConversation(), RevealLimit);
        switchClock.Restart();
        revealTimer.Stop(); revealTimer.Interval = RevealLimit; revealTimer.Start();
    }

    private void FadeOutPicture(ImageSource? picture)
    {
        if (picture is null) return;
        var target = ConversationSnapshot;
        Motion.ResetOpacity(target);
        target.Width = MessageList.ActualWidth;
        target.Height = MessageList.ActualHeight;
        target.Source = picture;
        target.Visibility = Visibility.Visible;
        Motion.FadeOut(target, PictureFade.TotalMilliseconds, () =>
        {
            // A newer picture may have replaced this one meanwhile.
            if (!ReferenceEquals(target.Source, picture)) return;
            target.Visibility = Visibility.Collapsed;
            target.Source = null;
        });
    }

    // Called once the new history is at its final scroll position; a no-op unless a switch is waiting.
    private void RevealConversation()
    {
        if (!revealPending || closed) return;
        // The new history waits for the picture to fade so the two never overlap; with no picture there is nothing to keep
        // apart, and waiting would only be blank time.
        var wait = ConversationSnapshot.Visibility == Visibility.Visible ? PictureFade - switchClock.Elapsed : TimeSpan.Zero;
        if (History.IsShowingStaleHistory && StaleCopyGrace - switchClock.Elapsed > wait) wait = StaleCopyGrace - switchClock.Elapsed;
        if (wait > TimeSpan.Zero)
        {
            // The timer shows it when the wait ends; for a stale copy, the current history's render may show it sooner.
            revealTimer!.Stop(); revealTimer.Interval = wait; revealTimer.Start();
            return;
        }
        ShowConversation();
    }

    private void ShowConversation()
    {
        revealTimer?.Stop();
        if (!revealPending || closed) return;
        // Rows just rendered and not yet put in place: the low-priority pass that positions them (and starts their settling)
        // is still queued. A busy moment (a collection) can let this limit run first and show them unplaced: the pass can
        // take 620 ms, just inside the 700 ms limit. Shown once that pass has run, or past the settle bound.
        if (positioningQueued != 0 && positioningQueued == scrollRevision && switchClock.Elapsed < RevealLimit + LatestRevealBound)
        {
            revealTimer!.Interval = TimeSpan.FromMilliseconds(30); revealTimer.Start();
            return;
        }
        // A search result is shown once its message is in place (OpenSearchHitAsync), not when the switch's own limit
        // runs out while older pages are still being read; past its bound it is shown wherever it is.
        if (openingSearchResult && switchClock.Elapsed < SearchRevealBound)
        {
            revealTimer!.Interval = TimeSpan.FromMilliseconds(50); revealTimer.Start();
            return;
        }
        // The loading-state deadline (or the grace for a stale copy) can expire while a newer batch is still
        // being positioned. Its own bounded settling pass owns this reveal, not the earlier timer, up to its bound: the pass
        // runs on frames, and with none coming (the window covered, say) this timer shows it then.
        if (latestRevealing && latestRevealRevision == scrollRevision && latestRevealChatId == History.ActiveChatId &&
            latestRevealClock.Elapsed < LatestRevealBound)
        {
            revealTimer!.Interval = LatestRevealBound - latestRevealClock.Elapsed; revealTimer.Start();
            return;
        }
        if (latestRevealing && latestRevealRevision == scrollRevision && latestRevealChatId == History.ActiveChatId)
        {
            // Past the bound with no frame to finish it: put at the end once more and said, as a frame would have.
            ScrollToLatest();
            MessageLink.App.Services.AppLog.Write($"conversation settled ms={latestRevealClock.ElapsedMilliseconds} samples={latestRevealStableSamples} frames=none animated={Motion.Enabled} hidden={revealPending} {settleWait}");
        }
        StopLatestReveal();
        latestRevealClock.Stop();
        // Shown before the picture has faded (the reader's own scroll, a limit running out): the picture goes at once
        // rather than the two histories showing together.
        ConversationSnapshot.Visibility = Visibility.Collapsed;
        ConversationSnapshot.Source = null;
        revealPending = false;
#if DEBUG
        ProbeRevealedAt = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        layoutWatch?.Revealed(Motion.Enabled ? RevealSlide : TimeSpan.Zero);
        // Shown outright when there is nothing to fade with: FadeIn does nothing with animation effects off, and the
        // list was hidden by opacity, so leaving it to the fade would leave it hidden for good.
        if (!Motion.Enabled)
        {
            Motion.ResetOpacity(MessageList);
            return;
        }
        // The slide ends before the fade does. At 14 px over 340 ms the history is fully opaque while still about a pixel
        // low and then steps up into place, a 0.75 px offset that snaps away after the fade has finished. 10 px over 110 ms
        // lands inside a 150 ms fade the same way; a 240 ms fade with a 12 px, 180 ms slide reads as slow on every switch.
        Motion.FadeIn(MessageList, 150);
        Motion.SlideFrom(MessageList, 10, RevealSlide.TotalMilliseconds, smooth: true);
    }

    // A conversation opened some other way (search result, notification, a new window) also hides until it's positioned.
    private void AnimateConversationSwitch()
    {
        if (History.ActiveChatId is not { } id || id == animatedChatId) return;
        animatedChatId = id;
        if (!revealPending) BeginConversationSwitch();
    }
#if DEBUG
    internal bool ProbeHistoryHidden => revealPending;
    // When the history was last revealed (Stopwatch ticks), and how many settling passes began: the switch benchmark's.
    internal long ProbeRevealedAt;
    internal int ProbeSettles;
    internal bool ProbeAdjustingScroll => adjustingScroll;
    // What Enter and the jump button do, for the history probe's sends and new-message counts.
    internal Task ProbeSendAsync() => SendComposerAsync();
    internal string ProbeJumpLabel => JumpLabel.Text;
    internal void ProbeStopFollowing() => StopFollowingForUser();
    internal MessageLink.Core.Messaging.ChatMessage? ProbeCallCardShown => CallHistoryCard.ProbeShown;
#endif
}
