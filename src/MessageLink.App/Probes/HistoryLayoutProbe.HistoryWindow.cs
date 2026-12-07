using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// A search result further back than the loaded history, opened through the real conversation view with a window of kept
// history around it (IHistoryWindowReader, ConversationViewModel.Window). A generated Messenger conversation of
// 400 rows whose service gives its newest 100; the rest is "kept on this PC" by a synthetic reader. The result opens in a
// window, centred and lit; the window pages older and newer; scrolling down into the loaded history joins it with no row
// moving on any layout pass; Latest from the window's top is covered and settles at the newest message. The view is the
// active window throughout, with a counting read writer behind it, and no read is asked for while the window is drawn:
// the writer counts, and sends nothing anywhere. Runs alone with MESSAGELINK_PROBE_FROM=history-window, with both window
// cases from =window, and with every full run as
// an extra case.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseHistoryWindowAsync()
    {
        var root = ProbeRoot;
        const string id = "synthetic:history-window";
        var rows = PolishRows(id, 400).ToArray();
        var backend = new PolishBackend();
        var chat = backend.Add(id, "Messenger", rows, pageSize: 100);
        // A second conversation like it for Latest: once the first has joined, the window's rows are its history, and its
        // result opens in place rather than in a window (ConversationViewModel.Search, ReachesBack).
        const string latestId = "synthetic:history-window-latest";
        var latestRows = PolishRows(latestId, 400).ToArray();
        var latestChat = backend.Add(latestId, "Messenger", latestRows, pageSize: 100);
        var kept = new ProbeWindows(new() { [id] = rows, [latestId] = latestRows });
        var tokens = new ColdTokens();
        var reads = new RestoreReads();
        var outbox = new Outbox(backend, []);
        var composer = new ComposerViewModel(backend, outbox, backend);
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers).AddSingleton<IReadStateWriter>(reads)
            .AddSingleton<IMediaReader>(new PhotoSendMedia()).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        var connection = new ConnectionViewModel(backend);
        await connection.ConnectCommand.ExecuteAsync(null);
        Check(connection.IsConnected, "The synthetic connection did not connect, so no read could be told apart from none.");
        var history = new ConversationViewModel(backend, new ConversationCache(), windows: kept) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, connection, chats, tokens) { Width = 620, Height = 580 };
        root.Children.Clear(); root.Children.Add(view);
        using var rig = new PolishRig(view, history, [chats, history, composer, outbox]);
        var timed = new List<string>();
        history.Timed += (_, line) => timed.Add(line);
        // The rows on screen as each render begins, before it changes them (HistoryChanged is raised first): what a reader
        // saw just before a page was added or the window gave way.
        Dictionary<object, (double Top, double Height)>? beforeRender = null;
        var capturing = false;
        history.HistoryChanged += (_, _) => { if (capturing && beforeRender is null) beforeRender = RowShapes(rig.List); };
        void Capture() { beforeRender = null; capturing = true; }
        try
        {
            // Opened at its end with the window active: the newest message is marked read through the counting writer, which
            // shows a read would be seen if one were asked for from the window.
            view.IsWindowActive = true;
            await rig.OpenAsync(chat);
            Check(history.Messages.Count == ConversationViewModel.DrawnRows && history.Messages[0].Message.Id == "row-360" && history.HasMore,
                $"The generated conversation opened with {history.Messages.Count} rows, not its newest 40.");
            Check(await Until(() => reads.Calls > 0, 4000), "Reading the conversation at its end marked nothing read, so a read from the window could not be told apart from none.");
            await Task.Delay(700);
            var readsBefore = reads.Calls;

            // 1. Enter: row 100 is 200 rows further back than the loaded history. One read around it, no page read back to it.
            ProbeStep("history window enter");
            var target = rows[100];
            var pages = backend.Reads; var around = kept.Around;
            Check(await view.OpenSearchHitAsync(new(chat, target)), "The search result's conversation did not open.");
            var result = rig.Row(target.Id);
            var lit = rig.Bubble(result)?.ProbeSpotlit == true;
            Check(history.IsInWindow && kept.Around == around + 1 && backend.Reads - pages <= 1,
                $"The result did not open in a window (window={history.IsInWindow} around reads={kept.Around - around} pages={backend.Reads - pages}).");
            Check(timed.Any(line => line.Contains("search_open result=window", StringComparison.Ordinal)), "The search open was not logged as a window.");
            Check(history.Messages[0].Message.Id == "row-40" && history.Messages[^1].Message.Id == "row-279" && history.HasMore && history.HasNewer,
                $"The window holds {history.Messages[0].Message.Id}..{history.Messages[^1].Message.Id}, not row-40..row-279 with more on both sides.");
            Check(await Until(() => !view.ProbeHistoryHidden, 3000), "The window was never revealed.");
            Check(lit, "The search result was not lit when the window was shown.");
            var container = view.RealizedRowFor(result) as FrameworkElement ?? throw new InvalidOperationException("The search result's row was not realized.");
            var middle = container.TransformToVisual(rig.Viewer).TransformPoint(default).Y + container.ActualHeight / 2;
            Check(middle >= rig.Viewer.ViewportHeight / 3 && middle <= rig.Viewer.ViewportHeight * 2 / 3,
                $"The search result's middle is at {middle:0} px of a {rig.Viewer.ViewportHeight:0} px view, outside its middle third.");
            Check(((FrameworkElement)view.FindName("JumpToLatest")).Visibility == Visibility.Visible, "Latest was not offered in the window.");
            report.AppendLine($"PASS a search result 200 rows beyond the loaded history opens in a window around it, centred ({middle:0} of {rig.Viewer.ViewportHeight:0} px) and lit, with one kept read and no paging back");

            // 2. The window's bottom with the newer read failing: the reader is at the bottom of the list, the window active,
            // nothing busy, and only the window keeps a read from being asked for.
            ProbeStep("history window no read at its bottom");
            kept.FailNewer = true;
            var failures = kept.NewerFailures;
            for (var tries = 0; tries < 12 && (kept.NewerFailures == failures || rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset >= 1); tries++)
            {
                view.ProbeUserScrollTo(rig.Viewer.ScrollableHeight);
                await Task.Delay(150); view.UpdateLayout();
            }
            Check(await Until(() => kept.NewerFailures > failures && !history.IsBusy, 3000), "Reaching the window's bottom asked for nothing newer.");
            Check(rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset < 32 && history.IsInWindow,
                $"The reader did not stay at the window's bottom ({rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset:0} px above it).");
            view.IsWindowActive = false; view.IsWindowActive = true;
            await Task.Delay(900);
            Check(reads.Calls == readsBefore && !view.ProbeCanReadVisible && history.IsInWindow,
                $"At the bottom of a window the view asked for {reads.Calls - readsBefore} reads (would read now: {view.ProbeCanReadVisible}).");
            kept.FailNewer = false;
            report.AppendLine("PASS at the bottom of a window, active and idle, the view asks for no read");

            // 3. Older: scrolled to the window's top, the rows before it are read from what is kept, and the rows on screen stay.
            ProbeStep("history window older page");
            var older = kept.Older;
            Capture();
            view.ProbeJumpTrace.Clear();
            view.ProbeUserScrollTo(0);
            Check(await Until(() => kept.Older > older && !history.IsBusy && history.Messages[0].Message.Id == "row-0", 4000),
                $"Scrolling to the window's top read {kept.Older - older} older pages and left {history.Messages[0].Message.Id} first.");
            // A row of the new page above the rows on screen takes its real height late, as the rows realized there do: the
            // view's hold keeps the rows on screen where they were. Without it they rise up to 155 px as those heights come in
            // after the panel's own offset change lets the hold go as if the reader had scrolled.
            await Task.Delay(100);
            var late = rig.List.ItemsPanelRoot is Microsoft.UI.Xaml.Controls.ItemsStackPanel stack ? stack.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.SelectorItem>()
                .Where(row => row.Content is MessageItemViewModel item && history.Messages.IndexOf(item) is >= 0 and < 40 &&
                    row.TransformToVisual(rig.List).TransformPoint(default).Y < rig.List.ActualHeight)
                .MaxBy(row => history.Messages.IndexOf((MessageItemViewModel)row.Content)) : null;
            Check(late is not null, "No row of the older page was realized above the rows on screen.");
            late!.MinHeight = late.ActualHeight + 60;
            await Task.Delay(300); view.UpdateLayout();
            // Measured where each row ends. The window's first row loses its date divider once the older page is above it
            // (its divider is drawn by what precedes it), so its top rightly moves down by the divider's height while its
            // message, and every row under it, stays. Anchored on that row, the rows would rise 38.5 px, so ConversationView's
            // anchor skips the first row.
            var afterOlder = RowShapes(rig.List);
            late.MinHeight = 0;
            var drift = Drift(beforeRender, afterOlder, bottoms: true);
            Check(drift is >= 0 and <= 2,
                $"Rows on screen moved {drift:0.#} px at their ends when the window's older page was added (-1: no row on screen both times); " +
                $"{ShapeDetail(beforeRender, afterOlder)}; offset {rig.Viewer.VerticalOffset:0.#}/{rig.Viewer.ScrollableHeight:0.#}, first row {history.Messages[0].Message.Id}; " +
                $"view trace {string.Join(" ", view.ProbeJumpTrace.TakeLast(10))}.");
            Check(history.IsInWindow && !history.HasMore && kept.Older == older + 1 && backend.Reads - pages <= 1,
                $"The older page left window={history.IsInWindow} more={history.HasMore} older reads={kept.Older - older} pages={backend.Reads - pages}.");
            capturing = false;
            report.AppendLine($"PASS a window's older page comes from what is kept, with the rows on screen held ({drift:0.#} px)");

            // 4. Newer: at the window's bottom the next rows are read from what is kept, below the rows on screen.
            ProbeStep("history window newer page");
            var newer = kept.Newer;
            Capture();
            for (var tries = 0; tries < 12 && kept.Newer == newer; tries++)
            {
                view.ProbeUserScrollTo(rig.Viewer.ScrollableHeight);
                await Task.Delay(150); view.UpdateLayout();
            }
            Check(await Until(() => kept.Newer > newer && !history.IsBusy && history.Messages[^1].Message.Id == "row-339", 4000),
                $"The window's bottom read {kept.Newer - newer} newer pages and left {history.Messages[^1].Message.Id} last.");
            await Task.Delay(300); view.UpdateLayout();
            // Measured where each row starts: the window's newest row loses its receipt below it once newer rows follow.
            var afterNewer = RowShapes(rig.List);
            drift = Drift(beforeRender, afterNewer);
            Check(drift is >= 0 and <= 1,
                $"Rows on screen moved {drift:0.#} px when the window's newer page was added (-1: no row on screen both times); " +
                $"{ShapeDetail(beforeRender, afterNewer)}; offset {rig.Viewer.VerticalOffset:0.#}/{rig.Viewer.ScrollableHeight:0.#}.");
            Check(history.IsInWindow && reads.Calls == readsBefore, "The newer page left the window or asked for a read.");
            capturing = false;
            report.AppendLine($"PASS a window's newer page comes from what is kept, with the rows on screen held ({drift:0.#} px)");

            // 5. Join: the reader scrolls down until the rows on screen are the loaded history's, and the window gives way to it
            // around the same rows. Every layout pass from the render on is measured against what was on screen before it.
            ProbeStep("history window joins the loaded history");
            var windowReads = -1; var readsAtJoin = -1; var passes = 0; var lost = 0; var worst = 0.0;
            var worstDetail = "";
            void Pass(object? sender, object args)
            {
                if (beforeRender is null) return;
                var now = RowShapes(rig.List);
                passes++;
                var moved = Drift(beforeRender, now);
                if (moved < 0) { lost++; if (lost == 1) worstDetail = $"pass {passes} kept none: {ShapeDetail(beforeRender, now)}"; }
                else if (moved > worst) { worst = moved; worstDetail = $"pass {passes}: {ShapeDetail(beforeRender, now)}"; }
            }
            beforeRender = null;
            EventHandler<bool> joining = (_, _) =>
            {
                if (history.IsInWindow || beforeRender is not null) return;
                beforeRender = RowShapes(rig.List); readsAtJoin = reads.Calls; windowReads = kept.Total;
                rig.List.LayoutUpdated += Pass;
            };
            history.HistoryChanged += joining;
            try
            {
                var clock = Stopwatch.StartNew();
                while (history.IsInWindow && clock.ElapsedMilliseconds < 20000)
                {
                    if (!history.IsBusy)
                        view.ProbeUserScrollTo(Math.Min(rig.Viewer.ScrollableHeight, rig.Viewer.VerticalOffset + rig.Viewer.ViewportHeight * .6));
                    await Task.Delay(150);
                }
                Check(!history.IsInWindow, $"Scrolling down for 20 s never joined the loaded history (rows {history.Messages[0].Message.Id}..{history.Messages[^1].Message.Id}, " +
                    $"{rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset:0} px above the bottom).");
                await Task.Delay(1000);
            }
            finally { history.HistoryChanged -= joining; rig.List.LayoutUpdated -= Pass; }
            // Within a pixel: the join places the rows at fractional offsets that round to the screen's pixels (0.55 and 0.84 px at
            // 125% in 2 of 6 runs), as the paging checks above allow 1 and 2 px.
            Check(beforeRender is not null && passes > 0 && lost == 0 && worst <= 1,
                $"Joining the loaded history moved the rows on screen by up to {worst:0.##} px over {passes} layout passes ({lost} with none of them left); {worstDetail}.");
            // The conversation's own history, newest last and without a gap. It may reach above the 100 loaded at the start: a
            // window read that met the loaded history was taken into it (ConversationViewModel.Window, "joined").
            int RowNumber(int at) => int.Parse(history.Messages[at].Message.Id.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture);
            Check(history.Messages.Count >= 100 && RowNumber(0) <= 300 && history.Messages[^1].Message.Id == "row-399" &&
                Enumerable.Range(1, history.Messages.Count - 1).All(at => RowNumber(at) == RowNumber(at - 1) + 1),
                $"After the join the history holds {history.Messages.Count} rows, {history.Messages[0].Message.Id}..{history.Messages[^1].Message.Id}.");
            Check(timed.Contains("history window joined"), "The join was not logged.");
            Check(readsAtJoin == readsBefore && kept.Total == windowReads, $"The window asked for {readsAtJoin - readsBefore} reads, or something read the window after the join.");
            Check(rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset > 64, "The join carried the reader to the newest message.");
            report.AppendLine($"PASS scrolling down into the loaded history joins it with no row moving on any of {passes} layout passes (worst {worst:0.##} px) and no read asked for in the window");

            // 6. Latest from the top of a window: covered, the window let go behind the cover, settled at the newest message.
            ProbeStep("history window Latest");
            Check(await view.OpenSearchHitAsync(new(latestChat, latestRows[100])) && history.IsInWindow, "The second conversation's search result did not open in a window.");
            Check(await Until(() => !view.ProbeHistoryHidden, 3000), "The second window was never revealed.");
            view.ProbeUserScrollTo(0);
            await Task.Delay(300);
            Check(await Until(() => !history.IsBusy, 3000), "The window's top stayed busy.");
            var readsInWindow = reads.Calls;
            var covered = view.ProbeCoveredJumps;
            bool? hiddenAtLeave = null; var readsAtLeave = -1;
            EventHandler leaving = (_, _) => { hiddenAtLeave ??= view.ProbeHistoryHidden; readsAtLeave = reads.Calls; };
            history.WindowLeaving += leaving;
            try
            {
                view.ProbeJumpToLatest();
                Check(await Until(() => !history.IsInWindow && !view.ProbeHistoryHidden && rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset < 1, 5000),
                    $"Latest from a window did not settle at the newest message (window={history.IsInWindow} hidden={view.ProbeHistoryHidden} " +
                    $"{rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset:0} px above the bottom).");
            }
            finally { history.WindowLeaving -= leaving; }
            Check(view.ProbeCoveredJumps == covered + 1 && hiddenAtLeave == true,
                $"Latest from a window was not covered (covered jumps {view.ProbeCoveredJumps - covered}, hidden as the window went: {hiddenAtLeave}).");
            Check(readsAtLeave == readsInWindow, "A read was asked for while the second window was drawn.");
            Check(history.Messages[^1].Message.Id == "row-399" && view.ProbeFollowingLatest, "Latest did not leave the reader following the newest message.");
            var settled = RowShapes(rig.List);
            for (var sample = 0; sample < 30; sample++)
            {
                await Task.Delay(20); view.UpdateLayout();
                var sampled = RowShapes(rig.List);
                Check(SameShapes(settled, sampled) && rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset < 1,
                    $"A row moved after Latest revealed the newest messages (sample {sample}, " +
                    $"{rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset:0.#} px above the bottom; {ShapeDetail(settled, sampled)}).");
            }
            report.AppendLine("PASS Latest from the top of a window is covered (jump to latest covered=true), lets the window go behind the cover and settles at the newest message without a row moving");
        }
        finally { rig.Close(root); }

        async Task<bool> Until(Func<bool> ready, int timeout)
        {
            var clock = Stopwatch.StartNew();
            while (!ready() && clock.ElapsedMilliseconds < timeout) { await Task.Delay(20); view.UpdateLayout(); }
            return ready();
        }
    }

    // The furthest any row on screen both before and after moved, by its top or by where it ends, or -1 when none was on
    // screen both times.
    private static double Drift(Dictionary<object, (double Top, double Height)>? before, Dictionary<object, (double Top, double Height)> after,
        bool bottoms = false)
    {
        if (before is null) return -1;
        var moved = before.Where(pair => after.ContainsKey(pair.Key)).Select(pair => bottoms
            ? Math.Abs(after[pair.Key].Top + after[pair.Key].Height - pair.Value.Top - pair.Value.Height)
            : Math.Abs(after[pair.Key].Top - pair.Value.Top)).ToArray();
        return moved.Length == 0 ? -1 : moved.Max();
    }

    // The rows on screen before and after, for a failure to say what moved: each generated row's id with its top and height
    // then and now (or "gone"/"new"), the first six of each. Ids and pixels only.
    private static string ShapeDetail(Dictionary<object, (double Top, double Height)>? before, Dictionary<object, (double Top, double Height)> after)
    {
        static string Id(object item) => item is MessageItemViewModel row ? row.Message.Id : "?";
        static string Shape((double Top, double Height) shape) => FormattableString.Invariant($"{shape.Top:0.#}+{shape.Height:0.#}");
        if (before is null) return "no rows captured before";
        var then = before.OrderBy(pair => pair.Value.Top).Take(6)
            .Select(pair => Id(pair.Key) + " " + Shape(pair.Value) + (after.TryGetValue(pair.Key, out var now) ? " -> " + Shape(now) : " -> gone"));
        var added = after.Where(pair => !before.ContainsKey(pair.Key)).OrderBy(pair => pair.Value.Top).Take(6).Select(pair => Id(pair.Key) + " new " + Shape(pair.Value));
        return "rows (top+height) " + string.Join(", ", then.Concat(added));
    }

    // What this PC keeps of the generated conversation: every row, read around a moment as the Messenger and Google stores
    // answer (MergedHistoryWindows.Cut), a beat later as a store read is. Counts each read by its kind; a newer read can be
    // made to fail.
    private sealed class ProbeWindows(Dictionary<string, ChatMessage[]> conversations) : IHistoryWindowReader
    {
        public int Around, Older, Newer, NewerFailures;
        public bool FailNewer;
        public int Total => Around + Older + Newer + NewerFailures;
        public bool CanReadWindow(string id) => conversations.ContainsKey(id);
        public async Task<HistoryWindow> ReadWindowAsync(string id, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(20, cancellationToken);
            if (older > 0 && newer > 0) Around++;
            else if (newer == 0) Older++;
            else if (FailNewer) { NewerFailures++; throw new IOException("The synthetic kept history is unavailable."); }
            else Newer++;
            var cut = MergedHistoryWindows.Cut(conversations[id], at, older, newer);
            return new(cut.Messages, cut.MoreOlder, cut.MoreNewer);
        }
    }
}
