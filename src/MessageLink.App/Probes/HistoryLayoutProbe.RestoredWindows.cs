using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// A conversation window reopened after a restart, with a generated conversation and a counting read writer. The saved
// list goes through the layout store in this run's scratch data root; a conversation that is not listed is skipped. The
// window, placed from a saved position far off every monitor, must come back inside a work area, shown only once its
// history has loaded, without taking focus, and must mark nothing read while it is visible, nor when Windows gives it
// focus, until the user asks for it; then it reads. Closed, its view must be collected. Runs alone with
// MESSAGELINK_PROBE_FROM=restore.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseRestoredWindowsAsync()
    {
        var harness = window ?? throw new InvalidOperationException("The probe window is missing.");
        // The baseline: an ordinary popped-out window, closed as ConversationWindows closes one. Its view may not be collected
        // either (WinUI can keep a closed Window), so a reopened window is held to the same standard, not a stricter one:
        // kept only when an ordinary one is.
        var plain = await PlainWindowBaselineAsync();
        SetSyntheticServices(new ServiceCollection().BuildServiceProvider());
        await CollectAsync();
        var plainCollected = !plain.TryGetTarget(out _);
        var view = await CheckRestoredWindowAsync(harness);
        SetSyntheticServices(new ServiceCollection().BuildServiceProvider());
        await CollectAsync();
        var collected = !view.TryGetTarget(out _);
        Check(collected || !plainCollected, "A closed reopened conversation window kept its view alive, and an ordinary one did not.");
        report.AppendLine($"PASS a closed reopened conversation window is kept no longer than an ordinary one (reopened collected={collected}, ordinary collected={plainCollected})");
    }

    // Built, checked, closed and let go in its own frame, so nothing on this method's stack keeps the view.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task<WeakReference<object>> CheckRestoredWindowAsync(Window harness)
    {
        var backend = new ReadingBackend();
        var chat = backend.Add("synthetic:restored-window", "Messenger", 30);
        var tokens = new ColdTokens();
        var reads = new RestoreReads();
        var outbox = new Outbox(backend, []);
        var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var mainTransfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers).AddSingleton<IReadStateWriter>(reads)
            .AddSingleton<IMediaReader>(new PhotoSendMedia()).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        // Not kept as the scene's providers: the composer they hold holds the view, which the case checks is collected.
        SetSyntheticServices(provider);
        var connection = new ConnectionViewModel(backend);
        await connection.ConnectCommand.ExecuteAsync(null);
        Check(connection.IsConnected, "The synthetic connection did not connect, so no read could be told apart from none.");

        // What launch reads: the saved list, through the store, and which of it reopens.
        await ShellLayoutStore.SaveConversationWindowsAsync([new(chat.Id, -100000, -100000, 50000, 40000),
            new("synthetic:restored-gone", 0, 0, 560, 780)]);
        var list = new ConversationWindowList();
        list.Load(ShellLayoutStore.Load().ConversationWindows);
        var ready = list.TakeReady(id => id == chat.Id ? id : null, _ => false, final: true);
        Check(ready.Count == 1 && ready[0].ChatId == chat.Id && list.Skipped == 1,
            $"The saved list reopened {ready.Count} and skipped {list.Skipped}; expected 1 and 1.");
        report.AppendLine("PASS a saved conversation window that is listed reopens and one that is not is skipped (restored=1 skipped=1)");

        var displays = DisplayArea.FindAll();
        var areas = new List<ScreenArea>();
        for (var index = 0; index < displays.Count; index++)
            areas.Add(new(displays[index].WorkArea.X, displays[index].WorkArea.Y, displays[index].WorkArea.Width, displays[index].WorkArea.Height));
        var primaryArea = DisplayArea.Primary.WorkArea;
        var primary = new ScreenArea(primaryArea.X, primaryArea.Y, primaryArea.Width, primaryArea.Height);
        var bounds = ConversationWindowPlacement.Place(ready[0], areas, primary);

        var harnessHandle = WinRT.Interop.WindowNative.GetWindowHandle(harness);
        TakeSyntheticForeground(harness);
        await Task.Delay(150);
        var foreground = GetForegroundWindow();

        var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, connection, chats, tokens);
        var restored = new ConversationWindow(chat.Id, view, new NotificationPreferences(), mainTransfers, restored: true);
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(restored);
        var messagesAtShow = -1;
        bool drawnCloaked = false, coveredAtShow = false;
        var lastActivation = WindowActivationState.Deactivated;
        // Shown cloaked, it draws where nobody can see it (ConversationWindow.ShowRestoredAsync): it is shown to the user
        // when it is uncloaked, at the end of the restore.
        void Shown(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (!args.DidVisibilityChange || !sender.IsVisible || messagesAtShow >= 0) return;
            if (Cloaked(handle)) drawnCloaked = true;
            else { messagesAtShow = history.Messages.Count; coveredAtShow = view.ProbeHistoryHidden; }
        }
        void Activated(object sender, WindowActivatedEventArgs args) => lastActivation = args.WindowActivationState;
        // Held apart: a closed window's AppWindow is null, and the handler still has to come off in finally.
        var appWindow = restored.AppWindow;
        var harnessAppWindow = harness.AppWindow;
        var orderClock = System.Diagnostics.Stopwatch.StartNew();
        var orderTrace = new Queue<string>();
        var tracingOrder = true;
        string Front() { var now = GetForegroundWindow(); return now == handle ? "reopened" : now == harnessHandle ? "harness" : now == foreground ? "before" : "another program"; }
        void TraceOrder(string phase)
        {
            if (!tracingOrder) return;
            var guard = restored.ProbeRestoreOrder;
            if (orderTrace.Count == 24) orderTrace.Dequeue();
            orderTrace.Enqueue($"ms={orderClock.ElapsedMilliseconds} phase={phase} below={Below(handle, harnessHandle)} front={Front()} " +
                $"harness_visible={harnessAppWindow.IsVisible} harness_minimized={harnessAppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }} " +
                $"reopened_cloaked={Cloaked(handle)} harness_topmost={Topmost(harnessHandle)} reopened_topmost={Topmost(handle)} " +
                $"owner_harness={GetWindow(handle, 4) == harnessHandle} hold={guard.HoldingBelow} replacements={guard.Replacements} engaged={restored.ProbeEngaged} " +
                // Which of the known reasons a TRUE placement can leave it above (placed=True everywhere, below=False everywhere): not a sibling, kept above by an
                // owner, or reordered back. prev_is_harness and harness_next are the placement's own promise read straight back; above_by counts the windows from it down to the harness.
                $"owned={GetWindow(handle, 4) != 0} harness_owned={GetWindow(harnessHandle, 4) != 0} root_owner_self={GetAncestor(handle, 3) == handle} " +
                $"same_parent={GetAncestor(handle, 1) == GetAncestor(harnessHandle, 1)} prev_is_harness={GetWindow(handle, 3) == harnessHandle} harness_next_is_reopened={GetWindow(harnessHandle, 2) == handle} " +
                $"above_by={Steps(handle, harnessHandle)} same_thread={GetWindowThreadProcessId(handle, out _) == GetWindowThreadProcessId(harnessHandle, out _)} reopened_visible={IsWindowVisible(handle)}");
        }
        void OrderChanged(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidZOrderChange || args.DidVisibilityChange || args.DidPresenterChange)
                TraceOrder($"{(sender.Id.Value == harnessAppWindow.Id.Value ? "harness" : "reopened")}_changed_z={args.DidZOrderChange}_visible={args.DidVisibilityChange}_presenter={args.DidPresenterChange}");
        }
        void PlacedBelow(string phase, bool placed, int error) => TraceOrder($"{phase}_placed={placed}_error={error}");
        // Observe both windows: the relative order can change when the harness moves, with no event on the reopened one.
        harnessAppWindow.Changed += OrderChanged;
        appWindow.Changed += OrderChanged;
        restored.ProbePlacedBelow += PlacedBelow;
        appWindow.Changed += Shown;
        restored.Activated += Activated;
        var closed = false;
        try
        {
            restored.PlaceForRestore(bounds, maximized: false, minimized: false);
            Check(!restored.AppWindow.IsVisible, "Placing a reopened window showed it.");
            TraceOrder("before_restore");
            var outcome = await restored.ShowRestoredAsync(history.OpenAsync(chat), harnessHandle);
            TraceOrder("restore_returned");
            // Uncloaked as the restore returns, with nothing awaited in between.
            if (messagesAtShow < 0 && restored.AppWindow.IsVisible && !Cloaked(handle))
            { messagesAtShow = history.Messages.Count; coveredAtShow = view.ProbeHistoryHidden; }
            var at = new ScreenArea(restored.AppWindow.Position.X, restored.AppWindow.Position.Y, restored.AppWindow.Size.Width, restored.AppWindow.Size.Height);
            Check(restored.AppWindow.IsVisible && !Cloaked(handle) && outcome is "frames" or "limit",
                $"The reopened window was not shown by its restore (outcome={outcome} cloaked={Cloaked(handle)}).");
            Check(messagesAtShow == 30, $"The reopened window was shown with {messagesAtShow} of 30 messages drawn: it appeared before its history.");
            Check(at == bounds && areas.Any(area => area.Contains(at)),
                $"The reopened window is at ({at.X},{at.Y},{at.Width}x{at.Height}), not inside a work area as placed ({bounds.X},{bounds.Y},{bounds.Width}x{bounds.Height}).");
            report.AppendLine($"PASS a reopened window saved far off every monitor comes back inside a work area at {at.Width}x{at.Height}, shown only with its history drawn (outcome={outcome} drawn_cloaked={drawnCloaked} history_covered_at_show={coveredAtShow})");

            await Task.Delay(300);
            // Which window is in front when these fail: the reopened one is the bug; another program's means the user (the
            // probes run while the PC is in use) took the foreground, and says nothing about the restore.
            TraceOrder("check_after_300ms");
            Check(GetForegroundWindow() != handle && GetForegroundWindow() == foreground && !view.IsWindowActive,
                $"The reopened window took focus when it was shown (in front: {Front()}, active={view.IsWindowActive}).");
            Check(Below(handle, harnessHandle), $"The reopened window was shown above the window it was placed below (in front: {Front()}).");
            tracingOrder = false; // The later deliberate activations must not evict the automatic restore's evidence.
            // Scrolled to its end and visible for longer than the read delay (500 ms): still nothing read.
            await Task.Delay(1200);
            Check(reads.Calls == 0, $"The reopened window marked {reads.Calls} read while shown without focus.");
            report.AppendLine("PASS a reopened window is shown below, without focus, and marks nothing read while visible at the end of its history");

            // Focus Windows hands it, which the user did not ask for (as when the main window above it hides).
            restored.Activate();
            await WaitRestoreAsync(() => lastActivation != WindowActivationState.Deactivated, 2000);
            if (lastActivation == WindowActivationState.Deactivated)
                report.AppendLine("SKIP focus given to a reopened window: Windows declined to activate the probe's window");
            else
            {
                await Task.Delay(1200);
                Check(!restored.ProbeEngaged && !view.IsWindowActive && reads.Calls == 0,
                    $"A reopened window given focus by Windows counted as read (engaged={restored.ProbeEngaged} reads={reads.Calls}).");
                report.AppendLine("PASS a reopened window given focus without the user asking still marks nothing read");
            }

            // The user asks for it (the list's Show, a notification, Ctrl+Tab): from then on it reads as any window does.
            restored.BringToFront();
            await WaitRestoreAsync(() => reads.Calls > 0, 3000);
            if (lastActivation == WindowActivationState.Deactivated)
                report.AppendLine("SKIP a reopened window reading once asked for: Windows declined to activate the probe's window");
            else
            {
                Check(restored.ProbeEngaged && view.IsWindowActive && reads.Calls >= 1,
                    $"A reopened window the user asked for did not read (engaged={restored.ProbeEngaged} active={view.IsWindowActive} reads={reads.Calls}).");
                report.AppendLine("PASS a reopened window marks its conversation read once the user asks for it");
            }

            closed = await restored.CloseAsync();
            Check(closed, "The reopened window refused to close.");
        }
        finally
        {
            harnessAppWindow.Changed -= OrderChanged;
            appWindow.Changed -= OrderChanged;
            restored.ProbePlacedBelow -= PlacedBelow;
            foreach (var line in orderTrace) report.AppendLine("ZORDER " + line);
            appWindow.Changed -= Shown;
            restored.Activated -= Activated;
            if (!closed) restored.Close();
            // As ConversationWindows does when a window closes.
            view.Close();
            history.Dispose(); chats.Dispose(); composer.Dispose(); outbox.Dispose();
            await ShellLayoutStore.SaveConversationWindowsAsync([]);
            WindowActivation.BringToFront(harness);
            await Task.Delay(300);
        }
        return new(view);
    }

    private static async Task WaitRestoreAsync(Func<bool> ready, int timeout)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && elapsed.ElapsedMilliseconds < timeout) await Task.Delay(20);
    }

    // Whether window is somewhere below above in the z-order.
    private static bool Below(nint window, nint above)
    {
        for (var next = GetWindow(above, 2); next != 0; next = GetWindow(next, 2)) // GW_HWNDNEXT
            if (next == window) return true;
        return false;
    }

    // How many windows down from window the window above is, when window is above it; -1 when it is not found below (window is below, or elsewhere).
    private static int Steps(nint window, nint above)
    {
        var steps = 0;
        for (var next = GetWindow(window, 2); next != 0 && steps < 4096; next = GetWindow(next, 2)) // GW_HWNDNEXT
        {
            steps++;
            if (next == above) return steps;
        }
        return -1;
    }

    // DWMWA_CLOAKED: nonzero while a window is cloaked, for whatever reason.
    private static bool Cloaked(nint window) => DwmGetWindowAttribute(window, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static bool Topmost(nint window) => (GetWindowLongPtr(window, -20).ToInt64() & 0x00000008) != 0; // GWL_EXSTYLE / WS_EX_TOPMOST

    // As WindowActivationProbe: a probe started in the background lacks the foreground a real launch has, and the checks
    // that a reopened window takes no focus need something to hold it.
    private static void TakeSyntheticForeground(Window window)
    {
        var current = GetCurrentThreadId();
        var foreground = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var attached = foreground != 0 && foreground != current && AttachThreadInput(current, foreground, true);
        try { WindowActivation.BringToFront(window); }
        finally { if (attached) AttachThreadInput(current, foreground, false); }
    }

    private sealed class RestoreReads : IReadStateWriter
    {
        public int Calls;
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Calls++; return Task.CompletedTask; }
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachThreadInput(uint from, uint to, [MarshalAs(UnmanagedType.Bool)] bool attach);
    // GetForegroundWindow is declared with the Up-to-edit case (HistoryLayoutProbe.UpEdit).
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags); // GA_PARENT 1, GA_ROOTOWNER 3
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint window);
}

internal sealed partial class HistoryLayoutProbe
{
    // An ordinary popped-out window, closed the way ConversationWindows closes one: the restored case's baseline.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task<WeakReference<object>> PlainWindowBaselineAsync()
    {
        var backend = new ReadingBackend();
        var chat = backend.Add("synthetic:plain-window", "Messenger", 30);
        var tokens = new ColdTokens();
        var outbox = new Outbox(backend, []);
        var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var mainTransfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        SetSyntheticServices(new ServiceCollection().AddSingleton(actions).AddSingleton(transfers).AddSingleton<IReadStateWriter>(new RestoreReads())
            .AddSingleton<IMediaReader>(new PhotoSendMedia()).AddSingleton<ITypingService>(backend).BuildServiceProvider());
        var connection = new ConnectionViewModel(backend);
        await connection.ConnectCommand.ExecuteAsync(null);
        var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, connection, chats, tokens);
        var plain = new ConversationWindow(chat.Id, view, new NotificationPreferences(), mainTransfers);
        plain.Closed += (_, _) => { view.Close(); history.Dispose(); composer.Dispose(); };
        plain.Activate();
        await history.OpenAsync(chat);
        await Task.Delay(1000);
        await CheckWindowTitleBarAsync(plain, view);
        await plain.CloseAsync();
        chats.Dispose(); outbox.Dispose();
        await Task.Delay(300);
        return new(view);
    }

    // A conversation window's title bar is the conversation's header: the name's letters 20 px from the window's top and
    // left, the filter and ⋯ the window buttons' size at the top edge and flush left of minimize, the name and the buttons
    // taking clicks while the rest drags, and the phone's status in the number's place without the bar changing height.
    private async Task CheckWindowTitleBarAsync(ConversationWindow window, ConversationView view)
    {
        var (title, number, status, filter, options) = view.ProbeHeaderParts;
        var name = (FrameworkElement)title.Children[0];
        // A merged conversation's filter, shown here for its place; the plain conversation has none.
        filter.Visibility = Visibility.Visible;
        try
        {
            await Task.Delay(300);
            var (root, bar, captionLeft, passthrough) = window.ProbeTitleBar();
            Windows.Foundation.Rect Box(FrameworkElement element) =>
                element.TransformToVisual(root).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
            var ink = await InkAsync(name, Box(name));
            Check(Math.Abs(ink.X - 20) <= 1 && Math.Abs(ink.Y - 20) <= 1,
                $"the name's letters start at {ink.X:0.##}, {ink.Y:0.##} px from the window's left and top, not 20, 20");
            var (shownFilter, shownOptions) = (Box(filter), Box(options));
            static bool Near(double a, double b) => Math.Abs(a - b) <= .5;
            Check(Near(shownFilter.Width, 46) && Near(shownFilter.Height, 48) && Near(shownOptions.Width, 46) && Near(shownOptions.Height, 48)
                && Near(shownFilter.Y, 0) && Near(shownOptions.Y, 0) && Near(shownFilter.Right, shownOptions.X) && Near(shownOptions.Right, captionLeft),
                $"the filter sat at {shownFilter} and ⋯ at {shownOptions}; the window buttons begin at {captionLeft:0.#}");
            static bool In(Windows.Foundation.Rect[] rects, Windows.Foundation.Point point) => rects.Any(rect => rect.Contains(point));
            static Windows.Foundation.Point Center(Windows.Foundation.Rect rect) => new(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
            var titleBox = Box(title);
            var between = new Windows.Foundation.Point((titleBox.Right + shownFilter.X) / 2, 24);
            Check(In(passthrough, Center(Box(name))) && In(passthrough, Center(Box(number))) && In(passthrough, Center(shownFilter))
                && In(passthrough, Center(shownOptions)) && between.X > titleBox.Right && !In(passthrough, between),
                $"the title bar's click regions were {string.Join(", ", passthrough)}; the name sat at {titleBox}, the filter at {shownFilter}");
            var height = bar.ActualHeight;
            var (numberTop, numberHeight) = (Box(number).Y, number.ActualHeight);
            view.ProbeShowPhoneStatus(true, "Phone not connected");
            await Task.Delay(300);
            var statusBox = Box(status);
            Check(Near(bar.ActualHeight, height) && Near(statusBox.Y, numberTop) && Near(statusBox.Height, numberHeight)
                && number.Visibility == Visibility.Collapsed,
                $"with the phone's status shown the bar was {bar.ActualHeight:0.#} px tall (was {height:0.#}) and the status sat at {statusBox}; the number line was at {numberTop:0.#}");
            view.ProbeShowPhoneStatus(false, "");
            // Larger number text, as a larger Windows text size draws it: the status still takes the number's height.
            var digits = (Microsoft.UI.Xaml.Controls.TextBlock)((Microsoft.UI.Xaml.Controls.Panel)number).Children[0];
            digits.FontSize = 18;
            await Task.Delay(300);
            var (largeHeight, largeBar) = (number.ActualHeight, bar.ActualHeight);
            view.ProbeShowPhoneStatus(true, "Phone not connected");
            await Task.Delay(300);
            var (largeStatus, largeShownBar) = (status.ActualHeight, bar.ActualHeight);
            view.ProbeShowPhoneStatus(false, "");
            digits.FontSize = 12;
            Check(largeHeight > numberHeight + 2 && Near(largeStatus, largeHeight) && Near(largeShownBar, largeBar),
                $"with larger number text ({largeHeight:0.#} px) the status was {largeStatus:0.#} px and the bar {largeShownBar:0.#} px (was {largeBar:0.#})");
            // Narrow enough for the conversation's compact layout: the name stays where it was.
            var size = window.AppWindow.Size;
            window.AppWindow.Resize(new(size.Width * 480 / Math.Max(1, (int)Math.Round(root.ActualWidth)), size.Height));
            await Task.Delay(300);
            var (narrow, narrowWidth) = (await InkAsync(name, Box(name)), root.ActualWidth);
            window.AppWindow.Resize(size);
            Check(narrowWidth < 520 && Math.Abs(narrow.X - 20) <= 1 && Math.Abs(narrow.Y - 20) <= 1,
                $"in a {narrowWidth:0} px window the name's letters start at {narrow.X:0.##}, {narrow.Y:0.##} px from its left and top, not 20, 20");
            report.AppendLine($"PASS a conversation window's title bar holds the header: name ink at {ink.X:0.#}, {ink.Y:0.#} (and {narrow.X:0.#}, {narrow.Y:0.#} when narrow); filter and ⋯ 46 x 48 left of the window buttons; bar {height:0.#} px with the phone's status in the number's place");
        }
        finally
        {
            view.ProbeShowPhoneStatus(false, "");
            filter.Visibility = Visibility.Collapsed;
        }
    }

    // Where an element's ink begins, in view pixels: its first column and row with a pixel more than a quarter opaque,
    // rendered on its own (transparent around the letters).
    private static async Task<Windows.Foundation.Point> InkAsync(FrameworkElement element, Windows.Foundation.Rect box)
    {
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        var buffer = await bitmap.GetPixelsAsync();
        using var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer);
        var pixels = new byte[buffer.Length]; reader.ReadBytes(pixels);
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight, left = width, top = height;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                if (pixels[(y * width + x) * 4 + 3] > 64) { left = Math.Min(left, x); top = Math.Min(top, y); }
        var scale = width / Math.Max(1, element.ActualWidth);
        return new(box.X + left / scale, box.Y + top / scale);
    }
}
