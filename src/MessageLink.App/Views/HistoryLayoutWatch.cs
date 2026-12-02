using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MessageLink.App.Views;

// Where the history's rows actually sit, and what moves them. It exists for layouts that stay wrong after their data
// has settled: rows above the newest one not drawn, a band of empty space above the newest message that stays for
// minutes, space under the newest message while the list reports itself at the end. The settling loop and the bottom
// anchor both judge "at the end" by the scroll offset alone, and every one of those states passes that test.
//
// It only reads. Nothing here calls UpdateLayout, invalidates, scrolls or asks for a frame: an instrument that nudges
// the layout can be what corrects it and hide what it is here to see. It samples on LayoutUpdated, which is raised only
// after a layout pass, so an idle list costs nothing, and outside a watch every sample returns after one field check.
//
// A watch runs for 15 s after a conversation opens, and for 10 s after its window comes back or a message lands in it.
// It records the geometry that is wrong by rule (a seam between rows, blank space above the first drawn row, the newest
// row away from the end) and movement nobody asked for: rows shifting on screen with no render, glide, reveal, typing
// or scroll of the reader's just before, since a layout can be correct by rule and still have moved. Ctrl+Shift+L
// writes out whatever the watch holds together with every drawn row as it is now, so what the reader saw is kept
// whether or not the rules caught it.
//
// Each opened conversation gets one summary line, including what the samples cost; the shorter watches write one only when
// something moved unexplained. Positions, sizes, counts and template element names only; never text or identifiers.
// Measured, a sample costs 35 to 60 µs per layout pass while a watch runs. Its lines use the log's reserve past its cap,
// so a full log still takes them.
internal sealed class HistoryLayoutWatch : IDisposable
{
    private sealed class Entry(long at, string text, bool isEvent)
    {
        public long At = at; public string Text = text; public bool IsEvent = isEvent; public int Repeat = 1;
    }
    private readonly record struct Shape(int Count, int First, int Last, int FirstVisible, int LastVisible, int Extent, int Offset,
        int Viewport, int Tail, int Top, int Unrealized, int SeamSum, int Seams, int Tallest, int ListTop, int ListHeight, bool Following);

    private static readonly TimeSpan OpenWatch = TimeSpan.FromSeconds(15), ResumeWatch = TimeSpan.FromSeconds(10),
        Quiet = TimeSpan.FromSeconds(5), Limit = TimeSpan.FromMinutes(5), Visible = TimeSpan.FromMilliseconds(250);
    // A render, glide or reveal moves rows for a while after it; the arrival glide itself runs 340 ms.
    private static readonly long Explained = (long)(0.45 * Stopwatch.Frequency);
    // Unexplained movement adding up to this is written out even when every row is where the rules say it belongs.
    private const double UnexplainedEnough = 24;
    private const int MaxDetailedPerRun = 12, MaxMarksPerRun = 20, KeepFirst = 20, KeepLast = 40;
    private static int detailedThisRun, marksThisRun;
    private static readonly DateTime ProcessStarted = Process.GetCurrentProcess().StartTime;

    private readonly ListView list;
    private readonly ScrollViewer viewer;
    // The conversation view: the list's own position inside it shows a banner or composer change moving the whole history.
    private readonly FrameworkElement frame;
    private readonly Func<bool> following;
    // The list's own items, read here rather than through ListView.Items, whose indexer is a call across into WinUI.
    private readonly System.Collections.IList items;
    private readonly DispatcherQueueTimer timer;
    private readonly List<Entry> entries = [];
    private readonly Dictionary<object, double> heights = new(ReferenceEqualityComparer.Instance), tops = new(ReferenceEqualityComparer.Instance);
    private readonly List<(int Index, double Size)> seams = [], grew = [], stale = [];
    private bool active, disposed, merged, marked;
    private string kind = "open";
    private long started, ended, revealed, firstReveal, lastEvent, lastCause, glideUntil, anomalySince, wrongTicks, longestWrong,
        costTicks, worstTicks;
    private int samples, logged, renders, glides, flies, entrances, dropped, glideMax, collected, moves, remeasuredAtStart;
    private double movedPx, unexplainedPx, largestShift, previousListTop = double.NaN;
    private string? anomaly, firstAnomaly;
    private Shape? lastShape;
    private string finalTail = "-", tallest = "-";

    public HistoryLayoutWatch(ListView list, ScrollViewer viewer, FrameworkElement frame, System.Collections.IList items, Func<bool> following)
    {
        this.list = list; this.viewer = viewer; this.frame = frame; this.items = items; this.following = following;
        timer = list.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.IsRepeating = true;
        timer.Tick += Ticked;
        list.LayoutUpdated += LayoutUpdated;
    }

    private void Ticked(DispatcherQueueTimer sender, object args) => Tick();

    public void Begin(bool isMerged, bool covered)
    {
        if (disposed) return;
        End("switch");
        Start("open", isMerged, covered);
    }

    // A conversation already on screen changes too: when its window comes back, or a message lands in it.
    public void Resume(string why, bool isMerged, bool covered)
    {
        if (disposed) return;
        if (active) { Note(why); return; }
        Start(why, isMerged, covered);
    }

    private void Start(string what, bool isMerged, bool covered)
    {
        active = true; merged = isMerged; kind = what; marked = false;
        started = lastEvent = Stopwatch.GetTimestamp();
        ended = lastCause = glideUntil = anomalySince = wrongTicks = longestWrong = costTicks = worstTicks = 0;
        // Opened without the switch cover (nothing to fade from), the list is on screen from the start.
        revealed = firstReveal = covered ? 0 : started;
        samples = logged = renders = glides = flies = entrances = dropped = glideMax = collected = moves = 0;
        remeasuredAtStart = MessageBubble.RowsRemeasured;
        movedPx = unexplainedPx = largestShift = 0; previousListTop = double.NaN;
        anomaly = firstAnomaly = null; lastShape = null; finalTail = tallest = "-";
        entries.Clear(); heights.Clear(); tops.Clear();
        Add(covered ? what + " covered" : what, isEvent: true);
        timer.Start();
    }

    public void Note(string what, bool cause = false)
    {
        if (!active) return;
        lastEvent = Stopwatch.GetTimestamp();
        if (cause) lastCause = lastEvent;
        Add(what, isEvent: true);
    }
    // Something the reader did that moves rows (typing grows the composer, resizing the window), recorded without keeping
    // the watch open for longer.
    public void Cause(string what)
    {
        if (!active) return;
        lastCause = Stopwatch.GetTimestamp();
        Add(what, isEvent: true);
    }
    public void Render(bool live, bool contentOnly, bool keepAnchor)
    {
        if (!active) return;
        renders++;
        Note(contentOnly ? "render content" : live ? "render live" : keepAnchor ? "render keep" : "render", cause: true);
    }
    // Only a layout the reader can see counts as wrong: while the list is covered, the settling loop is still placing it.
    public void Covered()
    {
        if (!active) return;
        if (anomaly is not null) { CloseAnomaly(Stopwatch.GetTimestamp()); anomaly = null; }
        revealed = 0;
        Note("cover", cause: true);
    }
    // slide: how long the reveal's own motion moves the list (Motion.SlideFrom, a Translation the position read here
    // includes). Layout passes alone sample it only when one happens, which can be well after the slide ended and past the
    // reveal's explained window, counting the slide's last pixels as a row moving by itself; one sample as it ends
    // records them as the reveal's.
    public void Revealed(TimeSpan slide)
    {
        if (!active || revealed != 0) return;
        revealed = Stopwatch.GetTimestamp();
        if (firstReveal == 0) firstReveal = revealed;
        Note("revealed", cause: true);
        if (slide <= TimeSpan.Zero) return;
        slideEnd ??= list.DispatcherQueue.CreateTimer();
        slideEnd.IsRepeating = false;
        slideEnd.Interval = slide + TimeSpan.FromMilliseconds(30);
        slideEnd.Tick -= SlideEnded; slideEnd.Tick += SlideEnded;
        slideEnd.Start();
    }
    private DispatcherQueueTimer? slideEnd;
    private void SlideEnded(DispatcherQueueTimer sender, object args) { if (active && !disposed) LayoutUpdated(null, EventArgs.Empty); }
    public void Glide(double moved)
    {
        if (!active) return;
        glides++; glideMax = Math.Max(glideMax, (int)Math.Round(moved));
        Note($"glide px={moved:F0}", cause: true);
        glideUntil = lastEvent + Explained;
    }
    public void Fly() { if (active) { flies++; Note("fly", cause: true); } }
    public void Entrance() { if (active) { entrances++; Note("entrance", cause: true); } }

    private void LayoutUpdated(object? sender, object args)
    {
        if (!active || disposed) return;
        var began = Stopwatch.GetTimestamp();
        var collections = GC.CollectionCount(0);
        // A diagnostic must never be what breaks the list.
        try { Sample(began); }
        catch (Exception) { }
        var spent = Stopwatch.GetTimestamp() - began;
        samples++; costTicks += spent;
        // A collection that lands inside a sample is the whole app's allocation coming due, not this sample's work. It is
        // counted apart so the worst sample says what the watch itself costs.
        if (GC.CollectionCount(0) != collections) collected++;
        else worstTicks = Math.Max(worstTicks, spent);
    }

    private void Sample(long now)
    {
        if (!list.IsLoaded || list.ItemsPanelRoot is not ItemsStackPanel panel) return;
        var count = items.Count;
        double viewport = viewer.ViewportHeight, offset = viewer.VerticalOffset, extent = viewer.ScrollableHeight;
        int first = panel.FirstCacheIndex, last = panel.LastCacheIndex, firstVisible = panel.FirstVisibleIndex, lastVisible = panel.LastVisibleIndex;
        double panelTop, listTop;
        try
        {
            panelTop = panel.TransformToVisual(viewer).TransformPoint(default).Y;
            listTop = list.TransformToVisual(frame).TransformPoint(default).Y;
        }
        catch (ArgumentException) { return; }
        var follow = following();
        // Movement counts only where the reader can see it and did not scroll it themselves.
        var counting = revealed != 0 && follow;
        var shift = counting && !double.IsNaN(previousListTop) ? Math.Abs(listTop - previousListTop) : 0;
        previousListTop = listTop;
        seams.Clear(); grew.Clear(); stale.Clear();
        int unrealized = 0, previous = -2, firstDrawn = -1, seamSum = 0, staleSum = 0;
        double previousBottom = 0, firstDrawnTop = 0, tail = double.NaN;
        FrameworkElement? tallRow = null;
        for (var index = Math.Max(0, first); index <= last && index < count; index++)
        {
            if (list.ContainerFromIndex(index) is not FrameworkElement row)
            {
                if (index >= firstVisible && index <= lastVisible) unrealized++;
                previous = -2;
                continue;
            }
            var top = panelTop + row.ActualOffset.Y;
            var height = row.ActualHeight;
            var bottom = top + height;
            var inView = bottom > 0 && top < viewport;
            // Consecutive rows meet exactly. A seam is space (or overlap) between two of them that the reader can see.
            if (previous == index - 1 && Math.Abs(top - previousBottom) > 1 && previousBottom < viewport && top > 0)
            { seams.Add((index, top - previousBottom)); seamSum += (int)Math.Round(top - previousBottom); }
            if (inView)
            {
                // A row taller or shorter than its parts: kept a height from before its content changed (MessageBubble.LayoutSlack).
                if (row is ListViewItem { ContentTemplateRoot: MessageBubble bubble } && bubble.LayoutSlack() is var slack && Math.Abs(slack) > 1.5)
                { stale.Add((index, slack)); staleSum += (int)Math.Round(Math.Abs(slack)); }
                if (firstDrawn < 0) { firstDrawn = index; firstDrawnTop = top; }
                if (height > (tallRow?.ActualHeight ?? viewport * .4)) tallRow = row;
            }
            if (items[index] is { } item)
            {
                if (heights.TryGetValue(item, out var before) && Math.Abs(before - height) > 1) grew.Add((index, height - before));
                heights[item] = height;
                // Where the row is on screen: inside the viewport, plus wherever the list itself sits in the view.
                var screenTop = listTop + top;
                if (counting && inView && tops.TryGetValue(item, out var was)) shift = Math.Max(shift, Math.Abs(screenTop - was));
                tops[item] = screenTop;
            }
            if (index == count - 1) tail = viewport - bottom;
            previous = index; previousBottom = bottom;
        }
        var atEnd = extent - offset < 1;
        // The list's own bottom padding is the only space that belongs under the newest row at the end.
        var expectedTail = list.Padding.Bottom;
        var topBlank = firstDrawn > 0 && firstDrawnTop > 1 ? firstDrawnTop : 0;
        // An arrival glide draws the rows below where layout put them and slides them up: the newest row is below the end
        // on purpose for its 340 ms.
        var gliding = now < glideUntil;
        string? wrong = null;
        if (count > 0)
        {
            if (stale.Count > 0) wrong = "stale";
            else if (seams.Count > 0) wrong = "seam";
            else if (topBlank > 0) wrong = "top";
            else if (unrealized > 0) wrong = "unrealized";
            else if (follow && atEnd && double.IsNaN(tail)) wrong = "newest-missing";
            else if (follow && atEnd && Math.Abs(tail - expectedTail) > 2 && !gliding) wrong = "tail";
            else if (follow && !atEnd && !gliding) wrong = "off-end";
        }
        var unexplained = false;
        if (shift > 2)
        {
            moves++; movedPx += shift; largestShift = Math.Max(largestShift, shift);
            if (!gliding && (lastCause == 0 || now - lastCause > Explained)) { unexplained = true; unexplainedPx += shift; }
        }
        if (!double.IsNaN(tail)) finalTail = $"{tail:F0}";
        if (revealed != 0) TrackAnomaly(wrong, now);
        var listHeight = list.ActualHeight;
        var shape = new Shape(count, first, last, firstVisible, lastVisible, (int)Math.Round(extent), (int)Math.Round(offset),
            (int)Math.Round(viewport), double.IsNaN(tail) ? int.MinValue : (int)Math.Round(tail), (int)Math.Round(topBlank), unrealized,
            seamSum + staleSum, seams.Count + stale.Count, (int)Math.Round(tallRow?.ActualHeight ?? 0), (int)Math.Round(listTop), (int)Math.Round(listHeight), follow);
        if (grew.Count == 0 && shape == lastShape && shift <= 2) return;
        var listChanged = lastShape is not { } prior || prior.ListTop != shape.ListTop || prior.ListHeight != shape.ListHeight;
        lastShape = shape;
        logged++;
        // Walking the row's parts is the one costly read, so it happens only for a layout that changed.
        var tallNow = tallRow is null ? "-" : $"{tallRow.ActualHeight:F0}({Parts(tallRow)})";
        var tallChanged = tallNow != tallest;
        tallest = tallNow;
        var line = $"layout n={count} ext={extent:F0} off={offset:F0} vp={viewport:F0} vis={firstVisible}-{lastVisible} cache={first}-{last} " +
            $"tail={(double.IsNaN(tail) ? "none" : tail.ToString("F0"))} follow={(follow ? 1 : 0)}";
        if (listChanged) line += $" list={listTop:F0}+{listHeight:F0}";
        if (topBlank > 0) line += $" top={topBlank:F0}";
        if (unrealized > 0) line += $" unrealized={unrealized}";
        if (seams.Count > 0) line += " seams=" + Rows(seams);
        if (grew.Count > 0) line += " grew=" + Rows(grew);
        if (stale.Count > 0) line += " stale=" + Rows(stale);
        if (tallChanged) line += $" tall={tallest}";
        if (shift > 2) line += $" moved={shift:F0}" + (unexplained ? " unexplained" : "");
        if (gliding) line += " gliding";
        if (wrong is not null) line += $" wrong={wrong}";
        Add(line, isEvent: false);
    }

    private void TrackAnomaly(string? wrong, long now)
    {
        if (wrong == anomaly) return;
        if (anomaly is not null) CloseAnomaly(now);
        anomaly = wrong;
        if (wrong is null) return;
        anomalySince = now;
        firstAnomaly ??= wrong;
    }
    private void CloseAnomaly(long now)
    {
        var lasted = now - anomalySince;
        wrongTicks += lasted; longestWrong = Math.Max(longestWrong, lasted);
    }

    private void Tick()
    {
        if (!active) { timer.Stop(); return; }
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(started, now);
        // A layout still wrong is watched until it corrects itself, which is the moment worth recording, within a bound.
        if (anomaly is null && elapsed >= (kind == "open" ? OpenWatch : ResumeWatch) && Stopwatch.GetElapsedTime(lastEvent, now) >= Quiet) End("quiet");
        else if (elapsed >= Limit) End("limit");
    }

    public void End(string reason)
    {
        if (!active) return;
        active = false;
        timer.Stop();
        var now = ended = Stopwatch.GetTimestamp();
        var stillWrong = anomaly;
        if (anomaly is not null) { CloseAnomaly(now); anomaly = null; }
        var seen = marked || stillWrong is not null || (double)longestWrong / Stopwatch.Frequency >= Visible.TotalSeconds ||
            unexplainedPx >= UnexplainedEnough;
        // A reader's mark is always written; the watch's own judgement has a budget per run.
        var detail = seen && (marked || detailedThisRun < MaxDetailedPerRun);
        if (detail)
        {
            if (!marked) detailedThisRun++;
            WriteEntries();
        }
        if (kind == "open" || seen)
            Write($"layout watch end={reason} kind={kind} ms={Ms(now - started)} up_s={(long)(DateTime.Now - ProcessStarted).TotalSeconds} " +
                $"merged={(merged ? 1 : 0)} reveal_ms={(firstReveal == 0 ? "-" : Ms(firstReveal - started).ToString())} renders={renders} " +
                $"samples={samples} logged={logged} cost_us={costTicks * 1_000_000 / Stopwatch.Frequency} " +
                $"worst_us={worstTicks * 1_000_000 / Stopwatch.Frequency} gc_samples={collected} wrong={firstAnomaly ?? "none"} " +
                $"wrong_ms={Ms(wrongTicks)} longest_ms={Ms(longestWrong)} final={stillWrong ?? "ok"} moves={moves} " +
                $"moved_px={movedPx:F0} unexplained_px={unexplainedPx:F0} largest_px={largestShift:F0} tail={finalTail} tallest={tallest} " +
                $"glides={glides}/{glideMax} flies={flies} entrances={entrances} remeasured={MessageBubble.RowsRemeasured - remeasuredAtStart} marked={(marked ? 1 : 0)} detail={(detail ? 1 : 0)}");
        // The record itself is kept until the next watch starts, for a mark made after this one ended.
        heights.Clear(); tops.Clear();
    }

    // Ctrl+Shift+L: whatever the reader has just seen is written out, whether or not the watch judged it wrong. A watch
    // still running writes its whole record when it ends; one already over is written now. Either way the rows as they
    // are this moment follow.
    public void Mark()
    {
        if (disposed || marksThisRun >= MaxMarksPerRun) return;
        marksThisRun++;
        var now = Stopwatch.GetTimestamp();
        Write($"layout watch mark watch={kind} active={(active ? 1 : 0)} since_start_ms={(started == 0 ? "-" : Ms(now - started).ToString())}" +
            (active || ended == 0 ? "" : $" since_end_ms={Ms(now - ended)}"));
        if (active) { marked = true; Note("mark"); }
        else WriteEntries();
        foreach (var line in Snapshot()) Write("layout watch now " + line);
    }

    private void WriteEntries()
    {
        foreach (var entry in entries)
            Write($"layout watch t={Ms(entry.At - started)} {entry.Text}" + (entry.Repeat > 1 ? $" x{entry.Repeat}" : ""));
        if (dropped > 0) Write($"layout watch dropped={dropped} middle entries");
    }

    // Every realized row as it is now, and the parts of each row in view. Read-only, like the samples.
    private List<string> Snapshot()
    {
        var lines = new List<string>();
        try
        {
            if (!list.IsLoaded || list.ItemsPanelRoot is not ItemsStackPanel panel) { lines.Add("unavailable"); return lines; }
            var panelTop = panel.TransformToVisual(viewer).TransformPoint(default).Y;
            var listTop = list.TransformToVisual(frame).TransformPoint(default).Y;
            var viewport = viewer.ViewportHeight;
            lines.Add($"n={items.Count} ext={viewer.ScrollableHeight:F0} off={viewer.VerticalOffset:F0} vp={viewport:F0} " +
                $"vis={panel.FirstVisibleIndex}-{panel.LastVisibleIndex} cache={panel.FirstCacheIndex}-{panel.LastCacheIndex} " +
                $"follow={(following() ? 1 : 0)} list={listTop:F0}+{list.ActualHeight:F0} view={frame.ActualHeight:F0}");
            var rows = new System.Text.StringBuilder();
            var inView = new List<(int Index, FrameworkElement Row)>();
            var inLine = 0;
            for (var index = Math.Max(0, panel.FirstCacheIndex); index <= panel.LastCacheIndex && index < items.Count; index++)
            {
                if (inLine > 0) rows.Append(',');
                if (list.ContainerFromIndex(index) is not FrameworkElement row) rows.Append(index).Append(":none");
                else
                {
                    var top = panelTop + row.ActualOffset.Y;
                    rows.Append(index).Append(':').Append(top.ToString("F0")).Append('+').Append(row.ActualHeight.ToString("F0"));
                    if (top + row.ActualHeight > 0 && top < viewport && inView.Count < 20) inView.Add((index, row));
                }
                if (++inLine == 25) { lines.Add("rows=" + rows); rows.Clear(); inLine = 0; }
            }
            if (rows.Length > 0) lines.Add("rows=" + rows);
            foreach (var (index, row) in inView)
                lines.Add($"row={index}" + (row is ListViewItem { ContentTemplateRoot: MessageBubble bubble } ? $" slack={bubble.LayoutSlack():0}" : "") + $" {Parts(row, 1)}");
        }
        catch (Exception) { lines.Add("unavailable"); }
        return lines;
    }

    private void Add(string text, bool isEvent)
    {
        var now = Stopwatch.GetTimestamp();
        // A burst of the same event (the settling loop scrolls every 40 ms) is one entry with a count.
        if (isEvent && entries.Count > 0 && entries[^1] is { IsEvent: true } previous && previous.Text == text) { previous.Repeat++; return; }
        entries.Add(new(now, text, isEvent));
        // Keeps how it began and how it ended; a layout that churns for minutes drops the middle.
        if (entries.Count > KeepFirst + KeepLast) { entries.RemoveAt(KeepFirst); dropped++; }
    }

    // The row's template parts that take up its height, by their names in the template, and any drawn translucent.
    private static string Parts(DependencyObject row, double smallest = 40)
    {
        var parts = new List<string>();
        void Walk(DependencyObject element, int depth)
        {
            var children = VisualTreeHelper.GetChildrenCount(element);
            for (var i = 0; i < children && parts.Count < 10; i++)
            {
                var child = VisualTreeHelper.GetChild(element, i);
                if (child is FrameworkElement { Visibility: Visibility.Visible } part && part.ActualHeight >= smallest && !string.IsNullOrEmpty(part.Name))
                    parts.Add($"{part.Name}={part.ActualHeight:F0}" + (part.Opacity < 1 ? $"@{part.Opacity:0.##}" : ""));
                if (depth < 6) Walk(child, depth + 1);
            }
        }
        Walk(row, 0);
        return string.Join(' ', parts);
    }

    private static string Rows(List<(int Index, double Size)> rows)
    {
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < rows.Count && i < 6; i++) text.Append(i == 0 ? "" : ",").Append(rows[i].Index).Append(':').Append(rows[i].Size.ToString("+0;-0"));
        if (rows.Count > 6) text.Append(",+").Append(rows.Count - 6);
        return text.ToString();
    }

    private static void Write(string line) => MessageLink.App.Services.AppLog.Write(line, reserved: true);

    private static long Ms(long ticks) => ticks * 1000 / Stopwatch.Frequency;

    public void Dispose()
    {
        if (disposed) return;
        End("close");
        disposed = true;
        timer.Stop();
        // Detached, or the native timer keeps this watch, its list and the view it sits in alive (ConversationView.OwnTimer).
        timer.Tick -= Ticked;
        if (slideEnd is not null) { slideEnd.Stop(); slideEnd.Tick -= SlideEnded; }
        list.LayoutUpdated -= LayoutUpdated;
    }
}
