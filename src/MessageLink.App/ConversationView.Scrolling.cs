using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    private bool followsLatest = true, adjustingScroll, bottomQueued;
    private bool followLatest
    {
        get => followsLatest;
        set
        {
            followsLatest = value; Views.HistoryBottomAnchor.SetFollowing(MessageList, value);
            // Back at the newest message: no day to point out, and a jump's hold on older loading is over.
            if (value) { HideDatePill(); quoteJumpHold = false; }
        }
    }
    // The reader's own scrolls (wheel, scroll bar, touch, keys), counted, and when the last one was. A scroll the app makes
    // itself never counts: the date pill and a quote jump's paging tell the two apart by these.
    private long userScrolls, userScrollAt;
    // After a jump to a quote the history sits wherever the quoted message is, often near the top. Older history does not
    // load by itself there until the reader scrolls: a jump reads at most its own few pages, and none on Instagram.
    private bool quoteJumpHold;
    private void NoteUserScroll()
    {
        userScrolls++; userScrollAt = System.Diagnostics.Stopwatch.GetTimestamp();
        quoteJumpHold = false;
    }
    private bool contentLayout;
    private long contentLayoutRevision;
    private double lastExtent;
    private ScrollViewer? messageScroller;
    // Whether the per-frame settling before a reveal is running (LatestRevealFrame).
    private bool latestRevealing;
    private readonly System.Diagnostics.Stopwatch latestRevealClock = new();
    private long latestRevealRevision;
    private string? latestRevealChatId;
    private double latestRevealExtent;
    // The rows the panel had realized, its cache included, on the last frame (LatestRevealFrame).
    private (int First, int Last) latestRevealCache;
    private int latestRevealStableSamples;
    // Diagnostic: where the rows actually sit after a conversation opens (see HistoryLayoutWatch). A conversation chosen
    // before the list has loaded starts its watch once it has.
    private Views.HistoryLayoutWatch? layoutWatch;
    private bool layoutWatchPending;
    private void MessageList_Loaded(object sender, RoutedEventArgs args)
    {
        if (messageScroller is not null) return;
        messageScroller = FindScrollViewer(MessageList);
        if (messageScroller is null) return;
        var scroller = messageScroller;
        Views.HistoryBottomAnchor.SetFollowing(MessageList, followLatest);
        var bottomAnchor = new Views.HistoryBottomAnchor(MessageList, scroller,
            () => followLatest && !closed && !adjustingScroll && !contentLayout && !openingSearchResult && History.Messages.Count > 0,
            () => scrollRevision, ScrollToLatest);
        OnClose(bottomAnchor.Dispose);
        var watch = layoutWatch = new Views.HistoryLayoutWatch(MessageList, scroller, this, History.Messages, () => followLatest);
        OnClose(watch.Dispose);
        OnClose(StopLatestReveal);
        MessageList.PointerEntered += (_, _) => layoutWatch?.Note("pointer");
        MessageList.LayoutUpdated += (_, _) => QueueRowSweep();
        MessageList.LayoutUpdated += ArrivalLayoutUpdated;
        OnClose(() => MessageList.LayoutUpdated -= ArrivalLayoutUpdated);
        SizeChanged += (_, _) => layoutWatch?.Cause("resize");
        // Ctrl+Shift+L writes out what the history just did, for a glitch the watch's own rules did not catch.
        var mark = new Microsoft.UI.Xaml.Input.KeyboardAccelerator
        { Key = Windows.System.VirtualKey.L, Modifiers = Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift };
        mark.Invoked += (_, invoked) => { invoked.Handled = true; layoutWatch?.Mark(); };
        KeyboardAccelerators.Add(mark);
        KeyboardAcceleratorPlacementMode = Microsoft.UI.Xaml.Input.KeyboardAcceleratorPlacementMode.Hidden;
        if (layoutWatchPending && History.ActiveChatId is not null) watch.Begin(History.IsMerged, revealPending);
        layoutWatchPending = false;
        UpdateJumpButton();
        scroller.ViewChanged += MessageScroll_Changed;
        // A precision touchpad's two-finger scroll is a direct manipulation, like a finger on the screen, but raises no
        // wheel or pointer-press event here. Unnoticed, the history would keep following the end and the bottom anchor would
        // pull every upward swipe straight back down.
        scroller.DirectManipulationStarted += TouchpadScroll;
        OnClose(() => scroller.DirectManipulationStarted -= TouchpadScroll);
        scroller.DirectManipulationCompleted += ManipulationEnded;
        OnClose(() => scroller.DirectManipulationCompleted -= ManipulationEnded);
        MessageList.AddHandler(UIElement.PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(UserScroll), true);
        MessageList.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(ScrollBarPressed), true);
        MessageList.AddHandler(UIElement.KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler(UserScrollKey), true);
        InitializeDatePill();
        OnClose(() => scroller.ViewChanged -= MessageScroll_Changed);
    }
    // Shortly after the list has been laid out, the rows on screen read their own slack (MessageBubble.CheckSlackNow): a row
    // can be left too tall or too short by a change in another row, with nothing of its own changing, and then no check of
    // its own ever runs. At most one sweep per 250 ms while layout keeps happening, none while nothing is laid out, and a
    // few reads per row; a row still wrong 300 ms after it is found is measured again.
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? rowSweep;
    private void QueueRowSweep()
    {
        if (closed || rowSweep?.IsRunning == true) return;
        rowSweep ??= OwnTimer((_, _) => SweepRows(), TimeSpan.FromMilliseconds(250));
        rowSweep.Start();
    }
    private void SweepRows()
    {
        if (closed || MessageList.ItemsPanelRoot is not ItemsStackPanel panel || panel.FirstVisibleIndex < 0) return;
        for (var index = panel.FirstVisibleIndex; index <= panel.LastVisibleIndex; index++)
            if (MessageList.ContainerFromIndex(index) is ListViewItem { ContentTemplateRoot: Views.MessageBubble row }) row.CheckSlackNow();
    }
    // The message just above the first row on screen. The history takes over from a window only once this one is in it,
    // so the render keeping the reading position (which anchors on the first row on screen, or one partly above it) finds
    // its anchor among the rows it keeps.
    private string? FirstShownKey() =>
        MessageList.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: > 0 } panel && panel.FirstVisibleIndex <= History.Messages.Count
            ? MessageLink.Presentation.Services.MessageIdentity.Key(History.Messages[panel.FirstVisibleIndex - 1].Message) : null;

    private void MessageScroll_Changed(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (messageScroller is null || closed) return;
        if (!args.IsIntermediate) ScheduleVisibleRead();
        var extentChanged = Math.Abs(lastExtent - messageScroller.ScrollableHeight) > .5;
#if DEBUG
        if (quoteJumpHold) JumpTrace($"vc{(args.IsIntermediate ? "i" : "")}{(adjustingScroll ? "a" : "")}{(contentLayout ? "c" : "")}");
#endif
        lastExtent = messageScroller.ScrollableHeight;
        // A pan's last view change, the view at rest, comes before its completion is raised: the pan ends here, so what is
        // drawn at rest (a window joining the history, just below) is held as after any scroll, not left to a pan already over.
        if (!args.IsIntermediate && !adjustingScroll) manipulating = false;
        if (adjustingScroll || contentLayout) return;
        // Older history loads automatically as the reader nears the top; prepends keep the reading position.
        if (messageScroller.VerticalOffset < 600 && messageScroller.ScrollableHeight > 0 && !followLatest && !openingSearchResult &&
            !quoteJumpHold && History.HasMore && !History.IsBusy && !History.OlderLoadFailed)
            _ = History.LoadOlderCommand.ExecuteAsync(null);
        // In a window of older history, newer rows load as the reader nears its bottom, and once the first row on screen
        // is one the conversation's own history holds, that history is drawn in the window's place around it.
        if (History.IsInWindow && !openingSearchResult)
        {
            if (!args.IsIntermediate && FirstShownKey() is { } first && History.JoinHistoryAt(first)) { UpdateJumpButton(); return; }
            if (messageScroller.ScrollableHeight - messageScroller.VerticalOffset < 600 && History.HasNewer && !History.IsBusy)
                _ = History.LoadNewerCommand.ExecuteAsync(null);
        }
        if (extentChanged && followLatest)
        {
            if (bottomQueued) return;
            bottomQueued = true;
            var revision = scrollRevision;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                bottomQueued = false;
                if (followLatest && !closed && !contentLayout && revision == scrollRevision) ScrollToLatest();
            });
        }
        // A small upward scroll is still deliberate. Reattach only once the user's scroll actually reaches the end;
        // a 64px "near bottom" threshold would let a layout correction immediately undo that upward scroll.
        // A jump to a quote reading older pages is not the reader returning to the end, even while the rows it keeps in
        // place still sit there.
        // The bottom of a window of older history is not the end of the conversation.
        else if (!args.IsIntermediate && !extentChanged && !followLatest && !quoteJumping && !History.IsInWindow &&
            messageScroller.ScrollableHeight - messageScroller.VerticalOffset < 1) followLatest = true;
        DatePill_ViewChanged();
        UpdateJumpButton();
    }
    private void UserScroll(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    { NoteUserScroll(); StopFollowingForUser(); }
    private void TouchpadScroll(object? sender, object args)
    {
        // The app's own scrolls are instant (ChangeView without animation) and start no manipulation; guarded anyway.
        if (adjustingScroll || closed) return;
        layoutWatch?.Note("manipulation");
        manipulating = true;
        NoteUserScroll(); StopFollowingForUser(); ReleaseHeldReads();
    }
    private void ManipulationEnded(object? sender, object args) => manipulating = false;
    // A scroll the reader began and is still making: the scroll bar held down (its thumb dragged, or its track or an arrow
    // pressed and repeating) or a touch or touchpad pan, inertia included. Each raises one input event at its start and only
    // view changes after. Whether the bar is held is read from its own thumb and buttons, which keep their state through
    // capture, release and loss for every pointer: a copy of the pressing pointer kept here would be taken over by a finger
    // tapping the thumb mid-drag, whose lift would then end the mouse's drag.
    private bool manipulating;
    private ScrollBar? historyBar;
    private bool ReaderScrolling => manipulating || ScrollBarHeld();
    private bool ScrollBarHeld()
    {
        historyBar ??= messageScroller is null ? null : VerticalBar(messageScroller);
        return historyBar is not null && Held(historyBar);
        // The scroll viewer's own vertical bar, not one inside a row.
        static ScrollBar? VerticalBar(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                switch (VisualTreeHelper.GetChild(parent, i))
                {
                    case ScrollBar { Orientation: Orientation.Vertical } bar: return bar;
                    case ScrollContentPresenter: continue;
                    case var child when VerticalBar(child) is { } found: return found;
                }
            return null;
        }
        static bool Held(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (VisualTreeHelper.GetChild(parent, i) is var child &&
                    (child is Thumb { IsDragging: true } or RepeatButton { IsPressed: true } || Held(child))) return true;
            return false;
        }
    }
    private void StopFollowingForUser()
    {
        layoutWatch?.Note("user scroll", cause: true);
        followLatest = false; scrollRevision++;
        StopLatestReveal();
        // A deliberate scroll owns the viewport even if it happens during the first layout pass.
        if (revealPending) ShowConversation();
    }
    private void ScrollBarPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    {
        // Clicking a photo, reaction or message menu is not a request to stop following.
        for (var element = args.OriginalSource as DependencyObject; element is not null && element != MessageList;
             element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
            if (element is ScrollBar) { UserScroll(sender, args); return; }
        if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch) UserScroll(sender, args);
    }
    private void UserScrollKey(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down or Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.PageDown or Windows.System.VirtualKey.Home or Windows.System.VirtualKey.End)
        { NoteUserScroll(); StopFollowingForUser(); }
    }
    private long glidedArrivals;
    // Taken before inserting rows. Native last-item anchoring can already have moved the viewport by the time the
    // deferred scroll runs; measured only then, the arrival would be spent without its glide ever starting.
    private (double Offset, long Arrivals, DateTimeOffset At, string? Chat)? arrivalOrigin;
    private (double Y, DateTimeOffset At)? sendOrigin;

    // A message this account just sent starts where its words were in the composer and glides up into place. The list
    // is gliding up by `moved` at the same time on the same curve, so the row's own offset is what remains between the
    // composer and its final place; the two add up to one smooth path. Applied to the row's container, whose visual is
    // separate from the bubble's own fade-in.
    private void FlyFromComposer(float moved)
    {
        if (sendOrigin is not { } origin || DateTimeOffset.UtcNow - origin.At > TimeSpan.FromSeconds(2)) return;
        sendOrigin = null;
        if (History.Messages.LastOrDefault() is not { IsOutgoing: true } last || MessageList.ContainerFromItem(last) is not UIElement row) return;
        double y;
        try { y = row.TransformToVisual(MessageList).TransformPoint(default).Y; }
        catch (ArgumentException) { return; }
        var offset = (float)(origin.Y - y) - moved;
        if (offset > 1 && offset < 600) { Views.Motion.Glide(row, offset, 340); layoutWatch?.Fly(); }
    }
    // The layout pass that first holds a live arrival, while following. The list's own last-item anchoring moves the rows
    // up in that pass; a glide started later by the deferred scroll, at low priority, would show the rows in their new
    // place first and then throw them back down to slide up again (a photo row's slow first layout makes that a visible
    // bounce of about 187 px). Started here, in the pass that moved the rows, the glide is part of the same frame as the
    // move. Only when the anchoring has reached the end; otherwise the deferred scroll moves and glides.
    private void ArrivalLayoutUpdated(object? sender, object args)
    {
        if (arrivalOrigin is not { } origin || closed || revealPending || !followLatest || adjustingScroll || !Views.Motion.Enabled ||
            origin.Chat != History.ActiveChatId || origin.Arrivals >= History.LiveArrivals || History.LiveArrivals == glidedArrivals ||
            messageScroller is not { } viewer || MessageList.ItemsPanelRoot is not { } panel) return;
        var moved = viewer.VerticalOffset - origin.Offset;
        if (moved <= 1 || moved >= 900 || viewer.ScrollableHeight - viewer.VerticalOffset >= 1) return;
        glidedArrivals = History.LiveArrivals;
        arrivalOrigin = null;
        Views.Motion.Glide(panel, (float)moved, 340);
        layoutWatch?.Glide(moved);
        FlyFromComposer((float)moved);
    }

    private void ScrollToLatest()
    {
        if (openingSearchResult || History.Messages.Count == 0) return;
        layoutWatch?.Note(revealPending ? "scroll covered" : "scroll");
        // A scroll for a message that just arrived glides: the list still jumps to the end, so layout and reading
        // position stay exact, but it is drawn starting where it was and slid up into place. Opening, refreshing and
        // the jump button stay instant.
        // Only a scroll that actually moves the list spends the arrival: sending clears the composer first, and the resize
        // scroll that follows moves nothing, so spending it there would leave the real scroll a moment later without a glide.
        // A time bound keeps an unrelated later scroll from gliding for an old arrival.
        // A fresh provider page can append rows to its saved copy while the pane is covered. Consume those
        // arrivals without a live-message glide; otherwise a 340ms slide can still be moving when it is revealed.
        if (revealPending) glidedArrivals = History.LiveArrivals;
        var glide = !revealPending && History.LiveArrivals != glidedArrivals && DateTimeOffset.UtcNow - History.LastArrivalAt < TimeSpan.FromMilliseconds(800);
        var before = glide && arrivalOrigin is { } origin && origin.Chat == History.ActiveChatId &&
            origin.Arrivals < History.LiveArrivals && DateTimeOffset.UtcNow - origin.At < TimeSpan.FromMilliseconds(800)
            ? origin.Offset : FindScrollViewer(MessageList)?.VerticalOffset ?? 0;
        // Rows just inserted are laid out first, as an ordinary pass with the bottom anchor keeping the end (no-op when
        // nothing is pending). ScrollIntoView lines a row not yet placed up with the viewport's edge, inside the list's
        // 12 px bottom padding, which would leave the newest row 11.83 px low until ChangeView moved it back. Placed at the
        // end first, it is in view, and ScrollIntoView moves nothing.
        // Unless the newest row cannot be shown whole above that padding: then ScrollIntoView pulls the row's top into view and
        // ChangeView puts the end back, every pass (a 676 px reel card in a 679 px view stays covered for the full reveal bound,
        // then shakes 9 px at a time; HistoryLayoutProbe "tall"). A row already laid out needs only the end; ScrollIntoView is
        // for bringing one in from far away.
        MessageList.UpdateLayout();
        adjustingScroll = true;
        try
        {
            var newest = History.Messages[^1];
            if (RealizedRowFor(newest) is null) MessageList.ScrollIntoView(newest);
            MessageList.UpdateLayout();
            var viewer = FindScrollViewer(MessageList);
            viewer?.ChangeView(null, viewer.ScrollableHeight, null, true);
            if (glide && viewer is not null && MessageList.ItemsPanelRoot is { } panel && viewer.ScrollableHeight - before is var moved && moved > 1 && moved < 900)
            {
                glidedArrivals = History.LiveArrivals;
                arrivalOrigin = null;
                Views.Motion.Glide(panel, (float)moved, 340);
                layoutWatch?.Glide(moved);
                FlyFromComposer((float)moved);
            }
        }
        finally { adjustingScroll = false; }
        ScheduleVisibleRead();
        UpdateJumpButton();
    }

    // A newly realized virtualized history can refine its extent for several frames. Keep it covered and pinned to the
    // bottom, checked on each frame, until it has stayed unchanged and at the end for StableFor and three frames; otherwise
    // the user sees an older position followed by a downward jump. A count of unchanged frames alone is not enough: the
    // panel realizes rows and refines its estimate on its own schedule, and moves of 51 to 197 px can follow one or two
    // settled frames, with the realized range checked too. StableFor is the span of two 40 ms samples: sampling every 40 ms
    // with a 140 ms floor held every switch covered for 141-515 ms, and the same span without the floor holds as well.
    private static readonly TimeSpan StableFor = TimeSpan.FromMilliseconds(80);
    private long latestRevealStableSinceMs;
    private void SettleLatestBeforeReveal(long revision, string? chatId)
    {
        if (closed || revision != scrollRevision || History.ActiveChatId != chatId) return;
#if DEBUG
        ProbeSettles++;
#endif
        ScrollToLatest();
        latestRevealRevision = revision;
        latestRevealChatId = chatId;
        latestRevealExtent = double.NaN;
        latestRevealCache = (-1, -1);
        latestRevealStableSamples = 0;
        // Consecutive cached/current/content batches share one reveal bound. Repeated updates must not keep
        // restarting the two-second limit and hold an otherwise usable conversation behind the cover forever.
        if (!latestRevealClock.IsRunning) { latestRevealClock.Restart(); settleWait = default; }
        else settleWait.Restarts++;
        settleWait.LastTickMs = latestRevealClock.ElapsedMilliseconds;
        if (latestRevealing) return;
        latestRevealing = true;
        CompositionTarget.Rendering += LatestRevealFrame;
    }

    private void StopLatestReveal()
    {
        if (!latestRevealing) return;
        latestRevealing = false;
        CompositionTarget.Rendering -= LatestRevealFrame;
    }

    // Why a settle took as long as it did, for its log line: frames ("ticks") whose extent differed from the one before (and
    // the largest difference), frames off the end, renders that began the settling again, and the longest wait between
    // frames, which a stalled UI thread stretches. Counts and px only; it decides nothing.
    private SettleWait settleWait;
    private struct SettleWait
    {
        public int Ticks, ExtentResets, NotAtBottom, Restarts;
        public double LargestExtentChange;
        public long LastTickMs, LongestGapMs;
        public void Note(long nowMs, double extentChange, bool extentStable, bool atBottom)
        {
            Ticks++;
            LongestGapMs = Math.Max(LongestGapMs, nowMs - LastTickMs);
            LastTickMs = nowMs;
            if (!extentStable && extentChange > 0) { ExtentResets++; LargestExtentChange = Math.Max(LargestExtentChange, extentChange); }
            if (!atBottom) NotAtBottom++;
        }
        public override readonly string ToString() =>
            $"ticks={Ticks} extent_resets={ExtentResets} extent_max_px={LargestExtentChange:0} not_bottom={NotAtBottom} restarts={Restarts} max_gap_ms={LongestGapMs}";
    }

    // How long the list is given to stop changing size before it is shown wherever it is.
    private static readonly TimeSpan LatestRevealBound = TimeSpan.FromSeconds(2);
    private void LatestRevealFrame(object? sender, object args)
    {
        // Not conditioned on a reveal being pending: with animation effects off there is nothing to reveal and the
        // list still has to be put at the end.
        if (closed || latestRevealRevision != scrollRevision || History.ActiveChatId != latestRevealChatId)
        { StopLatestReveal(); return; }
        MessageList.UpdateLayout();
        ScrollToLatest();
        var viewer = messageScroller ?? FindScrollViewer(MessageList);
        if (viewer is null)
        {
            // Nothing to measure yet; the bound still holds.
            if (latestRevealClock.Elapsed >= LatestRevealBound) { StopLatestReveal(); RevealConversation(); }
            return;
        }
        // The panel fills its cache over the frames after a scroll lands, and each row it realizes refines its estimate of the
        // rest: the realized range has to hold still too, not only the extent.
        var cache = MessageList.ItemsPanelRoot is ItemsStackPanel panel ? (panel.FirstCacheIndex, panel.LastCacheIndex) : (-1, -1);
        var extentStable = !double.IsNaN(latestRevealExtent) && Math.Abs(viewer.ScrollableHeight - latestRevealExtent) < .5 && cache == latestRevealCache;
        latestRevealCache = cache;
        var atBottom = viewer.ScrollableHeight - viewer.VerticalOffset < 1;
        settleWait.Note(latestRevealClock.ElapsedMilliseconds, double.IsNaN(latestRevealExtent) ? 0 : Math.Abs(viewer.ScrollableHeight - latestRevealExtent), extentStable, atBottom);
        latestRevealExtent = viewer.ScrollableHeight;
        var nowMs = latestRevealClock.ElapsedMilliseconds;
        if (!(extentStable && atBottom)) latestRevealStableSamples = 0;
        else if (latestRevealStableSamples++ == 0) latestRevealStableSinceMs = nowMs;
        // Frames as well as time: a stalled thread can span StableFor between two frames while the panel, waiting on the same
        // thread, has done nothing.
        var settled = latestRevealStableSamples >= 3 && nowMs - latestRevealStableSinceMs >= StableFor.TotalMilliseconds;
        // A history that never settles must not hold the loop for ever: past the bound it is put at the end once
        // more and shown as it is, which is still better than a conversation that stays hidden.
        if (!settled && latestRevealClock.Elapsed < LatestRevealBound) return;
        StopLatestReveal();
        MessageLink.App.Services.AppLog.Write($"conversation settled ms={latestRevealClock.ElapsedMilliseconds} samples={latestRevealStableSamples} bottom={atBottom} animated={Views.Motion.Enabled} hidden={revealPending} {settleWait}");
        layoutWatch?.Note("settled");
        RevealConversation();
    }
}
