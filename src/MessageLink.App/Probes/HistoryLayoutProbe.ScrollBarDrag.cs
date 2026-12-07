using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MessageLink.App;

// The reader's own scroll under way while older pages land, made with real input: the scroll bar's thumb dragged
// with the mouse, a touch flick left to glide, and a finger tapping the thumb while the mouse drags it.
// The input is injected into the probe's own window (SendInput, InjectTouchInput), so it moves the real pointer for a
// few seconds; each step first checks that the point it presses is this window's. Generated Messenger rows that refuse
// every send. Runs alone with MESSAGELINK_PROBE_FROM=drag, and in every full run as an extra case.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseScrollBarDragAsync()
    {
        var root = ProbeRoot;
        var backend = new PolishBackend();
        var input = new ProbeInput(window!);
        try
        {
            await DragThumbAsync(second: false);
            await FlickAsync();
            await DragThumbAsync(second: true);
            await FlickIntoJoinAsync();
        }
        finally { await input.RestoreAsync(); }

        // 1. The thumb dragged up from the end: older pages land while the button is held, and the view moves nothing of its own
        // accord until it is let go (a render's correction would put the rows back where they were before the drag's last
        // steps, 53 px). Not judged by the frames drawn: under a thumb drag the list's own estimates of rows not yet measured move
        // the rows on their own, up to 11 rows back in a frame with no correction made. With `second`, a finger taps the thumb
        // early in the drag, as a second pointer: the drag the mouse is still making is still a scroll under way, and
        // the finger's release does not end it.
        async Task DragThumbAsync(bool second)
        {
            var what = second ? "second pointer" : "thumb";
            ProbeStep("scroll bar drag " + what);
            var id = "synthetic:drag-" + what.Replace(' ', '-');
            var chat = backend.Add(id, "Messenger", PolishRows(id, 600), pageSize: 100);
            using var rig = CreatePolishRig(root, backend, 620, ElementTheme.Default);
            try
            {
                await rig.OpenAsync(chat);
                var thumb = await input.ShowThumbAsync(rig);
                var landed = 0; var held = false;
                bool? dragging = null, underWay = null;
                EventHandler<bool> landing = (_, _) => { if (held && rig.View.ProbeReaderScrolling) landed++; };
                rig.History.HistoryChanged += landing;
                string[] corrections = [];
                try
                {
                    var at = input.Centre(thumb);
                    var top = input.Centre(rig.List).Y - (int)(rig.List.ActualHeight * input.Scale / 2) + 8;
                    rig.View.ProbeJumpTrace.Clear();
                    input.Press(at); held = true;
                    var clock = Stopwatch.StartNew();
                    // 4 px a step, every 15 ms or so, until two pages have landed under the held button (or 4 s).
                    for (var step = 1; clock.ElapsedMilliseconds < 4000 && (landed < 2 || step < 40); step++)
                    {
                        var y = Math.Max(top, at.Y - step * 4);
                        input.MoveMouse(at.X, y);
                        await Task.Delay(15);
                        if (second && step == 5)
                        {
                            await input.TapAsync(input.Centre(thumb));
                            await Task.Delay(60);
                            dragging = thumb.IsDragging; underWay = rig.View.ProbeReaderScrolling;
                        }
                    }
                    await Task.Delay(150);
                    corrections = Corrections(rig.View.ProbeJumpTrace);
                    input.Release(); held = false;
                    await Task.Delay(300); rig.View.UpdateLayout();
                }
                finally { rig.History.HistoryChanged -= landing; if (held) input.Release(); }
                if (second)
                {
                    Check(dragging == true, "The finger's tap ended the mouse's thumb drag, so there was no drag left to keep.");
                    Check(underWay == true, "After a finger tapped the thumb, the drag the mouse was still making no longer counted as a scroll under way.");
                }
                Check(landed >= 1, $"No older page landed while the thumb drag was under way ({rig.History.Messages.Count} rows, first {rig.History.Messages[0].Message.Id}).");
                Check(corrections.Length == 0,
                    $"The view moved the history {corrections.Length} times of its own accord while the thumb was dragged ({landed} pages landed under it): {string.Join(" ", corrections.Take(6))}.");
                Check(!rig.View.ProbeReaderScrolling, "A scroll still counted as under way after every pointer had let go of the scroll bar.");
                report.AppendLine(second
                    ? $"PASS a finger tapping the thumb mid-drag leaves the mouse's drag under way, and the view moves nothing of its own while {landed} older pages land"
                    : $"PASS dragging the scroll bar thumb up while {landed} older pages land, the view moves nothing of its own accord");
            }
            finally { rig.Close(root); }
        }

        // 2. A touch flick up the history that glides on into the older pages: they land during the glide, and the view moves
        // nothing of its own accord until the glide ends (a correction would pull it back 23-30 px).
        async Task FlickAsync()
        {
            ProbeStep("scroll bar drag flick");
            const string id = "synthetic:drag-flick";
            var chat = backend.Add(id, "Messenger", PolishRows(id, 600), pageSize: 100);
            using var rig = CreatePolishRig(root, backend, 620, ElementTheme.Default);
            try
            {
                await rig.OpenAsync(chat);
                rig.View.ProbeUserScrollTo(1600);
                await Task.Delay(300); rig.View.UpdateLayout();
                // Pages landing after the glide has ended are corrected as they should be: the trace is read up to the first.
                var landed = 0; var restMark = -1;
                EventHandler<bool> landing = (_, _) =>
                {
                    if (rig.View.ProbeReaderScrolling) landed++;
                    else if (restMark < 0) restMark = rig.View.ProbeJumpTrace.Count;
                };
                rig.History.HistoryChanged += landing;
                string[] corrections;
                try
                {
                    var from = input.Centre(rig.List);
                    from = (from.X - (int)(60 * input.Scale), from.Y - (int)(rig.List.ActualHeight * input.Scale / 4));
                    await input.ForwardAsync();
                    input.Inside(from);
                    rig.View.ProbeJumpTrace.Clear();
                    await input.FlickAsync(from, (int)(240 * input.Scale));
                    var clock = Stopwatch.StartNew();
                    while (clock.ElapsedMilliseconds < 3000 && rig.View.ProbeReaderScrolling) await Task.Delay(20);
                    corrections = Corrections(rig.View.ProbeJumpTrace.Take(restMark < 0 ? int.MaxValue : restMark));
                    await Task.Delay(300); rig.View.UpdateLayout();
                }
                finally { rig.History.HistoryChanged -= landing; }
                Check(landed >= 1, $"No older page landed while the flick was under way (offset {rig.Viewer.VerticalOffset:0}, first {rig.History.Messages[0].Message.Id}).");
                Check(corrections.Length == 0,
                    $"The view moved the history {corrections.Length} times of its own accord during the flick ({landed} pages landed during it): {string.Join(" ", corrections.Take(6))}.");
                report.AppendLine($"PASS a touch flick gliding on while {landed} older pages land, the view moves nothing of its own accord");
            }
            finally { rig.Close(root); }
        }

        // 4. A flick down a window of kept history that comes to rest on rows the conversation's own history holds: the
        // window gives way to the history at rest, around the same rows, and no row on screen moves on any layout pass
        // after (as HistoryWindow's join made by the probe's own scrolls). WinUI raises the glide's last view change before
        // its completion, so the join, drawn at rest, can come while the flick still counts as under way.
        async Task FlickIntoJoinAsync()
        {
            ProbeStep("scroll bar drag flick into a join");
            const string id = "synthetic:drag-join";
            var rows = PolishRows(id, 400).ToArray();
            var chat = backend.Add(id, "Messenger", rows, pageSize: 100);
            var kept = new ProbeWindows(new() { [id] = rows });
            var tokens = new ColdTokens();
            var outbox = new Outbox(backend, []);
            var composer = new ComposerViewModel(backend, outbox, backend);
            var actions = new MessageActionsViewModel(backend, tokens, composer);
            var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
            var services = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers).AddSingleton<MessageLink.Core.Services.IMediaReader>(new PhotoSendMedia())
                .AddSingleton<MessageLink.Core.Services.ITypingService>(backend).BuildServiceProvider();
            syntheticProviders.Add(services); SetSyntheticServices(services);
            var history = new ConversationViewModel(backend, new ConversationCache(), windows: kept) { LinkPreviewsEnabled = false };
            history.AttachOutbox(outbox);
            var chats = new ChatListViewModel(new InboxState(backend));
            var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens) { Width = 620, Height = 580 };
            root.Children.Clear(); root.Children.Add(view);
            using var rig = new PolishRig(view, history, [chats, history, composer, outbox]);
            try
            {
                await rig.OpenAsync(chat);
                // Row 119's window holds rows 59..298, just short of the loaded 300..399; its bottom reads 299..358 from what is
                // kept, which meets them.
                Check(await view.OpenSearchHitAsync(new(chat, rows[119])) && history.IsInWindow, "The search result did not open in a window.");
                for (var tries = 0; tries < 12 && kept.Newer == 0; tries++) { view.ProbeUserScrollTo(rig.Viewer.ScrollableHeight); await Task.Delay(150); view.UpdateLayout(); }
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 3000 && (kept.Newer == 0 || history.IsBusy)) { await Task.Delay(20); view.UpdateLayout(); }
                Check(kept.Newer > 0 && history.IsInWindow, $"The window's bottom read no newer page (window={history.IsInWindow}).");
                // Still where the window ended before that page, on rows just above the history's: the flick starts there.
                await Task.Delay(300); view.UpdateLayout();
                var startRow = (rig.List.ItemsPanelRoot as ItemsStackPanel)?.FirstVisibleIndex is int top and >= 0 ? history.Messages[top].Message.Id : "none";
                Check(history.IsInWindow && string.CompareOrdinal(startRow, "row-300") < 0 && startRow.Length == 7, $"The flick would not start above the history's rows (window={history.IsInWindow}, first shown {startRow}).");

                Dictionary<object, (double Top, double Height)>? before = null;
                bool? underWayAtJoin = null;
                var passes = 0; var lost = 0; var worst = 0.0; var worstDetail = "";
                void Pass(object? sender, object args)
                {
                    if (before is null) return;
                    var now = RowShapes(rig.List);
                    passes++;
                    var moved = Drift(before, now);
                    if (moved < 0) { lost++; if (lost == 1) worstDetail = $"pass {passes} kept none: {ShapeDetail(before, now)}"; }
                    else if (moved > worst) { worst = moved; worstDetail = $"pass {passes}: {ShapeDetail(before, now)}"; }
                }
                EventHandler<bool> joining = (_, _) =>
                {
                    if (history.IsInWindow || before is not null) return;
                    before = RowShapes(rig.List); underWayAtJoin = view.ProbeReaderScrolling;
                    rig.List.LayoutUpdated += Pass;
                };
                history.HistoryChanged += joining;
                var startOffset = 0.0;
                try
                {
                    var from = input.Centre(rig.List);
                    await input.ForwardAsync();
                    startOffset = rig.Viewer.VerticalOffset;
                    await input.FlickAsync((from.X - (int)(60 * input.Scale), from.Y + (int)(120 * input.Scale)), -(int)(240 * input.Scale));
                    clock.Restart();
                    while (clock.ElapsedMilliseconds < 4000 && (history.IsInWindow || view.ProbeReaderScrolling)) await Task.Delay(20);
                    await Task.Delay(800);
                }
                finally { history.HistoryChanged -= joining; rig.List.LayoutUpdated -= Pass; }
                Check(!history.IsInWindow && before is not null,
                    $"The flick came to rest without joining the history (window={history.IsInWindow}, rows {history.Messages[0].Message.Id}..{history.Messages[^1].Message.Id}, " +
                    $"offset {rig.Viewer.VerticalOffset:0}/{rig.Viewer.ScrollableHeight:0} from {startOffset:0}, first shown {((rig.List.ItemsPanelRoot as ItemsStackPanel)?.FirstVisibleIndex is int shown and >= 0 ? history.Messages[shown].Message.Id : "none")}).");
                Check(underWayAtJoin == false, "The window joined the history at the end of the flick while the flick still counted as under way, so the join's rows were left unheld.");
                Check(passes > 0 && lost == 0 && worst <= 1,
                    $"Joining the history at the end of a flick moved the rows on screen by up to {worst:0.##} px over {passes} layout passes ({lost} with none of them left; " +
                    $"a scroll still counted as under way at the join: {underWayAtJoin}); {worstDetail}; view trace {string.Join(" ", view.ProbeJumpTrace.TakeLast(8))}.");
                report.AppendLine($"PASS a flick coming to rest in a window's kept history joins the history with no row moving on any of {passes} layout passes (worst {worst:0.##} px), the flick over when it joins");
            }
            finally { rig.Close(root); }
        }
    }


    // The view's own corrections in its trace (the render's anchor passes, a measure or a move each, and its hold), what a
    // scroll under way has to be spared: yielding to it, the render makes none.
    private static string[] Corrections(IEnumerable<string> trace) => trace
        .Where(line => line.StartsWith("anchor pass=", StringComparison.Ordinal) || line.StartsWith("anchor held", StringComparison.Ordinal))
        .ToArray();

    // Real input into the probe's own window, in its physical pixels. Every press first checks that the window under the
    // point is this one, and the pointer goes back where it was at the end.
    private sealed class ProbeInput
    {
        private readonly Window window;
        private readonly nint handle;
        private readonly (int X, int Y)? home;
        private bool touchReady;
        public ProbeInput(Window window)
        {
            this.window = window;
            handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
            home = GetCursorPos(out var at) ? (at.X, at.Y) : null;
        }
        public double Scale => window.Content.XamlRoot?.RasterizationScale ?? 1;

        public (int X, int Y) Centre(FrameworkElement element)
        {
            var point = element.TransformToVisual(null).TransformPoint(new(element.ActualWidth / 2, element.ActualHeight / 2));
            var client = new CursorPoint();
            ClientToScreen(handle, ref client);
            return (client.X + (int)Math.Round(point.X * Scale), client.Y + (int)Math.Round(point.Y * Scale));
        }

        // The probe window has to be in front and the one under the point, before every press and move: a window over it
        // would take the input, and one brought forward meanwhile (someone at the PC) may be in a drag of its own.
        public void Inside((int X, int Y) at)
        {
            var under = GetAncestor(WindowFromPoint(new CursorPoint { X = at.X, Y = at.Y }), 2); // GA_ROOT
            Check(under == handle && GetForegroundWindow() == handle,
                $"The probe window is not in front at ({at.X}, {at.Y}) on screen, so real input there would reach another window.");
        }

        public async Task ForwardAsync()
        {
            TakeSyntheticForeground(window);
            await Task.Delay(200);
        }

        // Brings the probe window forward, hovers the list so the scroll bar opens to its full width, and returns its thumb.
        public async Task<Thumb> ShowThumbAsync(PolishRig rig)
        {
            await ForwardAsync();
            var middle = Centre(rig.List);
            Inside(middle);
            MoveMouse(middle.X, middle.Y);
            await Task.Delay(60);
            MoveMouse(middle.X + 20, middle.Y + 10);
            Thumb? thumb = null;
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(50);
                thumb = Descendants<Thumb>(rig.Viewer).FirstOrDefault(part => part.Name == "VerticalThumb" && part.ActualHeight > 0 && Shown(part));
                if (thumb is not null && clock.ElapsedMilliseconds > 700) break;
                MoveMouse(middle.X + (int)(clock.ElapsedMilliseconds / 50 % 2) * 4, middle.Y);
            }
            Check(thumb is not null, "The history's scroll bar thumb never showed under the pointer.");
            // The bar widens over a moment after the pointer arrives; the thumb is pressed only once it holds still.
            var at = Centre(thumb!);
            for (var tries = 0; tries < 20; tries++)
            {
                await Task.Delay(50);
                var now = Centre(thumb!);
                if (now == at) break;
                at = now;
            }
            MoveMouse(at.X, at.Y);
            await Task.Delay(120);
            Inside(at);
            return thumb!;
        }

        public void MoveMouse(int x, int y) { Inside((x, y)); Mouse(x, y, 0x0001 | 0x8000 | 0x4000); } // MOVE | ABSOLUTE | VIRTUALDESK
        public void Press((int X, int Y) at) { Inside(at); Mouse(at.X, at.Y, 0x0001 | 0x8000 | 0x4000 | 0x0002); } // + LEFTDOWN
        // Where the pointer is, unchecked: a button the probe pressed is never left down.
        public void Release() => Mouse(0, 0, 0x0004); // LEFTUP

        // Back where the pointer was, and never over the probe window, moved there as real input so the window sees it leave:
        // still over it, or only put elsewhere (SetCursorPos), the next case's view takes the pointer as a hover on its newest
        // row, which reads that row's menu (two extra reads in the Up-to-edit case, from MessageBubble's PointerEntered).
        public async Task RestoreAsync()
        {
            var at = window.AppWindow.Position; var size = window.AppWindow.Size;
            bool Over((int X, int Y) point) => point.X >= at.X - 8 && point.X < at.X + size.Width + 8 && point.Y >= at.Y - 8 && point.Y < at.Y + size.Height + 8;
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(window.AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).OuterBounds;
            (int X, int Y) away = home is { } back && !Over(back) ? back
                : (at.X - area.X >= 24 ? at.X - 20 : Math.Min(area.X + area.Width - 1, at.X + size.Width + 20), at.Y + size.Height / 2);
            Mouse(away.X, away.Y, 0x0001 | 0x8000 | 0x4000); // MOVE | ABSOLUTE | VIRTUALDESK, unchecked: it leaves this window
            await Task.Delay(150);
        }

        // A finger down at `from`, moved `distance` down (up when negative) within 50 ms and lifted while still moving: a flick
        // that glides on.
        public Task FlickAsync((int X, int Y) from, int distance) =>
            ContactAsync(from, async move =>
            {
                for (var step = 1; step <= 6; step++) { await Task.Delay(8); move((from.X, from.Y + distance * step / 6)); }
            });

        // A finger down at `at`, held still for a moment, and lifted.
        public Task TapAsync((int X, int Y) at) =>
            ContactAsync(at, async move =>
            {
                for (var beat = 0; beat < 3; beat++) { await Task.Delay(16); move(at); }
            });

        // One finger down at `at`, moved by `moves`, and lifted where it last moved to whatever happens: a move
        // Windows refuses is passed over rather than leaving the finger down.
        private async Task ContactAsync((int X, int Y) at, Func<Action<(int X, int Y)>, Task> moves)
        {
            Inside(at);
            Touch(at, 0x00010000 | 0x2 | 0x4); // DOWN | INRANGE | INCONTACT
            var end = at;
            try { await moves(point => { if (Touch(point, 0x00020000 | 0x2 | 0x4, check: false)) end = point; }); } // UPDATE
            finally { await LiftAsync(end); }
        }

        // Windows can refuse a contact's change sent too soon after the last (ERROR_NOT_READY) and keep the contact down: the
        // lift waits a frame and is sent again until it is taken.
        private async Task LiftAsync((int X, int Y) at)
        {
            for (var tries = 0; tries < 5; tries++)
            {
                await Task.Delay(8);
                if (Touch(at, 0x00040000, check: false)) return; // UP
            }
            Check(false, $"A finger lift at ({at.X}, {at.Y}) was refused (error {Marshal.GetLastWin32Error()}).");
        }

        private bool Touch((int X, int Y) at, uint flags, bool check = true)
        {
            if (!touchReady) { Check(InitializeTouchInjection(1, 3), $"Touch injection is unavailable here (error {Marshal.GetLastWin32Error()})."); touchReady = true; } // TOUCH_FEEDBACK_NONE
            var contact = new PointerTouchInfo
            {
                PointerInfo = new() { PointerType = 2, PointerId = 0, PointerFlags = flags, PixelLocation = new() { X = at.X, Y = at.Y } }, // PT_TOUCH
                TouchMask = 0x1, // CONTACTAREA
                ContactArea = new() { Left = at.X - 2, Top = at.Y - 2, Right = at.X + 2, Bottom = at.Y + 2 },
            };
            var taken = InjectTouchInput(1, [contact]);
            if (check) Check(taken, $"A touch at ({at.X}, {at.Y}) was refused (error {Marshal.GetLastWin32Error()}).");
            return taken;
        }

        private static void Mouse(int x, int y, uint flags)
        {
            var left = GetSystemMetrics(76); var top = GetSystemMetrics(77); var width = GetSystemMetrics(78); var height = GetSystemMetrics(79);
            var input = new MouseInputRecord
            {
                Type = 0, // INPUT_MOUSE
                Mouse = new()
                {
                    Dx = (int)Math.Round((x - left) * 65535.0 / Math.Max(1, width - 1)),
                    Dy = (int)Math.Round((y - top) * 65535.0 / Math.Max(1, height - 1)),
                    Flags = flags,
                },
            };
            Check(SendInput(1, [input], Marshal.SizeOf<MouseInputRecord>()) == 1, $"The mouse input was refused (error {Marshal.GetLastWin32Error()}).");
        }

        private static bool Shown(FrameworkElement element)
        {
            for (DependencyObject? at = element; at is not null; at = VisualTreeHelper.GetParent(at))
                if (at is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: < .01 }) return false;
            return true;
        }

        [StructLayout(LayoutKind.Sequential)] private struct InputRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct PointerInfo
        {
            public uint PointerType, PointerId, FrameId, PointerFlags;
            public nint SourceDevice, Target;
            public CursorPoint PixelLocation, HimetricLocation, PixelLocationRaw, HimetricLocationRaw;
            public uint Time, HistoryCount;
            public int InputData;
            public uint KeyStates;
            public ulong PerformanceCount;
            public int ButtonChangeType;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct PointerTouchInfo
        {
            public PointerInfo PointerInfo;
            public uint TouchFlags, TouchMask;
            public InputRect ContactArea, ContactAreaRaw;
            public uint Orientation, Pressure;
        }
        [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int Dx, Dy; public uint Data, Flags, Time; public nint Extra; }
        [StructLayout(LayoutKind.Explicit, Size = 40)] private struct MouseInputRecord { [FieldOffset(0)] public uint Type; [FieldOffset(8)] public MouseInput Mouse; }

        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, MouseInputRecord[] inputs, int size);
        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool InitializeTouchInjection(uint count, uint feedback);
        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool InjectTouchInput(uint count, PointerTouchInfo[] contacts);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(nint window, ref CursorPoint point);
        [DllImport("user32.dll")] private static extern nint WindowFromPoint(CursorPoint point);
    }
}
