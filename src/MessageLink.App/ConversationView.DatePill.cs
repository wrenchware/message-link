using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// The day being read, in a pill floating over the top of the history while the reader scrolls back through it. It is an
// overlay: showing, changing or hiding it never moves a row, and the layout watch is not told about it because nothing it
// measures changes. It appears only for the reader's own scrolling — opening a conversation, settling at the end, jumping
// to latest or to a quote never show it — and it keeps out of the way of the real day divider it would otherwise cover.
public sealed partial class ConversationView
{
    // The history's movement counts as the reader's for this long after their own scroll; the pill fades once scrolling
    // has stopped for the idle time.
    private static readonly TimeSpan UserScrollWindow = TimeSpan.FromSeconds(1), DatePillIdle = TimeSpan.FromMilliseconds(1200);
    // Near the top of the history the list's own header (loading earlier messages, or its retry) is where the pill would be.
    private const double DatePillTopClear = 48;
    // A day divider whose row starts this close to the top is on screen where the pill sits, or about to be.
    private const double DividerAbove = -30, DividerBelow = 44;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? datePillTimer;
    private bool datePillShown, datePillUpdateQueued;
    private string? datePillDay;
    // Where the history last moved to and when: a change that only re-measures rows leaves the offset where it was, is
    // not scrolling, and neither keeps the pill up nor restarts its fade.
    private double datePillOffset = double.NaN;
    private long datePillMovedAt;
    private int datePillShows;

    // Called from the scrolling initializer, once the list's scroller exists.
    private void InitializeDatePill()
    {
        var timer = datePillTimer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = DatePillIdle;
        timer.Tick += DatePillTimer_Tick;
        ConversationPane.SizeChanged += DatePill_PaneSizeChanged;
        History.ActiveChatChanged += DatePill_ActiveChatChanged;
        PlaceDatePill(ConversationPane.ActualWidth);
        OnClose(() =>
        {
            timer.Stop();
            timer.Tick -= DatePillTimer_Tick;
            ConversationPane.SizeChanged -= DatePill_PaneSizeChanged;
            History.ActiveChatChanged -= DatePill_ActiveChatChanged;
            HideDatePill();
            NoteDatePillShows();
        });
    }

    // The same compact width the rest of the pane switches at; the pill repeats the list's right margin so it stays
    // centred over the history.
    private void DatePill_PaneSizeChanged(object sender, SizeChangedEventArgs args) => PlaceDatePill(args.NewSize.Width);
    private void PlaceDatePill(double width) =>
        DatePill.Margin = width > 0 && width < 520 ? new Thickness(0, 8, 4, 0) : new Thickness(0, 8, 12, 0);

    private void DatePill_ActiveChatChanged(object? sender, string? id)
    {
        HideDatePill();
        NoteDatePillShows();
    }

    // Once per conversation left, and only when the pill was used.
    private void NoteDatePillShows()
    {
        if (datePillShows == 0) return;
        MessageLink.App.Services.AppLog.Write($"date pill shown={datePillShows}");
        datePillShows = 0;
    }

    private void DatePill_ViewChanged()
    {
        if (messageScroller is not { } viewer) return;
        if (followLatest || viewer.ScrollableHeight - viewer.VerticalOffset < 1) { HideDatePill(); return; }
        var now = Stopwatch.GetTimestamp();
        if (userScrollAt == 0 || Stopwatch.GetElapsedTime(userScrollAt, now) >= UserScrollWindow || adjustingScroll || revealPending) return;
        if (Math.Abs(viewer.VerticalOffset - datePillOffset) < .5) return;
        datePillOffset = viewer.VerticalOffset;
        datePillMovedAt = now;
        // A scroll still under way (a wheel's smooth scroll, a touch pan's inertia, a scroll bar drag) is still the reader's.
        userScrollAt = now;
        // Judged once the list has laid its rows out at the new offset: ViewChanged can arrive before that, and a divider
        // measured where it was would let the pill cover it where it now is. Several changes in one turn judge once.
        if (datePillUpdateQueued) return;
        datePillUpdateQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            datePillUpdateQueued = false;
            if (closed || messageScroller is not { } current) return;
            if (followLatest || current.ScrollableHeight - current.VerticalOffset < 1) { HideDatePill(); return; }
            UpdateDatePill();
        });
    }

    private void UpdateDatePill()
    {
        if (messageScroller is not { } viewer || MessageList.ItemsPanelRoot is not ItemsStackPanel panel) return;
        var rows = History.Messages;
        int first = panel.FirstVisibleIndex, last = panel.LastVisibleIndex;
        if (first < 0 || rows.Count == 0 || viewer.VerticalOffset < DatePillTopClear) { HideDatePill(); return; }
        MessageItemViewModel? top = null;
        var looked = 0;
        // The first three drawn rows; a photo that is part of a set is drawn by the set's row and takes no space itself.
        for (var index = first; index <= last && index < rows.Count && looked < 3; index++)
        {
            var row = rows[index];
            if (row.IsPhotoGroupMember) continue;
            top ??= row;
            looked++;
            if (!row.ShowDivider || MessageList.ContainerFromIndex(index) is not UIElement container) continue;
            double y;
            try { y = container.TransformToVisual(viewer).TransformPoint(default).Y; }
            catch (ArgumentException) { continue; }
            if (y >= DividerAbove && y <= DividerBelow) { HideDatePill(); return; }
        }
        if (top is null) { HideDatePill(); return; }
        ShowDatePill(top.DateLabel);
    }

    private void ShowDatePill(string day)
    {
        // The words are in place before the pill starts to appear, and change only with the day.
        if (datePillDay != day) { datePillDay = day; DatePillText.Text = day; }
        if (!datePillShown)
        {
            datePillShown = true;
            datePillShows++;
            DatePill.Opacity = 1;
        }
        // The fade counts from the last movement, not from when the rows were judged a moment later.
        if (datePillTimer is { } timer)
        {
            var idle = DatePillIdle - Stopwatch.GetElapsedTime(datePillMovedAt);
            timer.Stop();
            timer.Interval = idle > TimeSpan.FromMilliseconds(50) ? idle : TimeSpan.FromMilliseconds(50);
            timer.Start();
        }
    }

    private void HideDatePill()
    {
        datePillTimer?.Stop();
        datePillOffset = double.NaN;
        if (!datePillShown) return;
        datePillShown = false;
        DatePill.Opacity = 0;
    }

    private void DatePillTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        HideDatePill();
    }

#if DEBUG
    internal string ProbeSpotlightFound { get; private set; } = "none";
    internal bool ProbeDatePillShown => datePillShown;
    internal string ProbeDatePillText => DatePillText.Text;
    internal int ProbeDatePillShows => datePillShows;
    internal FrameworkElement ProbeDatePill => DatePill;
    // What a wheel or a scroll bar drag does to the history, for the synthetic probe: the reader's own scroll to an offset.
    internal void ProbeUserScrollTo(double offset)
    {
        NoteUserScroll(); StopFollowingForUser();
        messageScroller?.ChangeView(null, offset, null, true);
    }
    internal void ProbeJumpToLatest() => JumpToLatest_Click(this, new RoutedEventArgs());
    internal double ProbeVerticalOffset => messageScroller?.VerticalOffset ?? 0;
    internal bool ProbeReaderScrolling => ReaderScrolling;
    // Ends the layout watch now, which writes its summary (unexplained_px among it) to app.log.
    internal void ProbeEndLayoutWatch() => layoutWatch?.End("probe");
#endif
}
