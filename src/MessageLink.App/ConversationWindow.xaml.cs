using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.System;

namespace MessageLink.App;

// One conversation in its own window: the same conversation pane as the main window, without the chat list.
public sealed partial class ConversationWindow : Window
{
    public string ChatId { get; }
    public ConversationView View { get; }
    public ComposerViewModel Composer => View.Composer;
    public AttachmentTransfers Transfers => View.Transfers;
    private readonly NotificationPreferences preferences;
    private readonly AttachmentTransfers mainTransfers;
    private bool active, closeApproved, closing, closed;
    private MediaWindow? photoWindow;
    // Work that must finish before this window can close.
    public bool IsBusy => Transfers.IsBusy || View.IsDialogOpen || closing;
    // Whether focus here counts as reading (ConversationWindowAttention): at once for a window the user opened, and for
    // one reopened at launch only once the user has turned to it.
    private readonly ConversationWindowAttention attention;
    private readonly PointerEventHandler engagedByPointer, engagedByWheel;
    private readonly KeyEventHandler engagedByKey;

    // restored: reopened by itself at launch (ConversationWindows.RestoreAsync) rather than opened by the user.
    public ConversationWindow(string chatId, ConversationView view, NotificationPreferences preferences, AttachmentTransfers mainTransfers,
        bool restored = false)
    {
        ChatId = chatId; View = view; this.preferences = preferences; this.mainTransfers = mainTransfers;
        attention = new(restored);
        engagedByPointer = (_, _) => Engage("pointer");
        engagedByWheel = (_, _) => Engage("wheel");
        engagedByKey = (_, _) => Engage("key");
        InitializeComponent();
        // The surface's color rather than black for the moment before its first frame (WindowBackground).
        Services.WindowBackground.Install(this, () => Services.WindowBackground.Of(Root));
        (headerTitle, headerButtons) = view.MoveHeaderToTitleBar((Style)Root.Resources["TitleBarButton"], 14);
        headerTitle.HorizontalAlignment = HorizontalAlignment.Left; headerTitle.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(headerTitle, 0);
        headerButtons.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(headerButtons, 1);
        AppTitleBar.Children.Add(headerTitle);
        AppTitleBar.Children.Add(headerButtons);
        PlaceView();
        view.OuterEdgesChanged += OuterEdgesChanged;
        Host.Children.Add(view);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        // Tall window buttons, 48 px. No backdrop: the surface covers the whole window.
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        MatchCaptionButtons();
        TitleBarArea.ActualThemeChanged += (_, _) => DispatcherQueue.TryEnqueue(MatchCaptionButtons);
        AppTitleBar.SizeChanged += TitleBarPart_SizeChanged;
        headerTitle.SizeChanged += TitleBarPart_SizeChanged;
        headerButtons.SizeChanged += TitleBarPart_SizeChanged;
        Root.Loaded += (_, _) => { if (!closed) Root.XamlRoot.Changed += XamlRoot_Changed; };
        if (Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico") is var icon && File.Exists(icon)) AppWindow.SetIcon(icon);
        // 560 × 780 at the display's scale (Resize takes pixels), no larger than its work area; a restored window is then
        // put back at its saved bounds (PlaceForRestore).
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var scale = Services.WindowPlacement.ScaleOf(area);
        var (width, height) = Services.WindowFit.Clamp(Services.WindowFit.Physical(560, scale), Services.WindowFit.Physical(780, scale),
            Services.WindowFit.Physical(360, scale), Services.WindowFit.Physical(400, scale), Services.WindowPlacement.Of(area.WorkArea));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
        normal = new(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        Root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, args) => Views.MessageBubble.TrackPointer(args)), true);
        UpdateTitle();
        view.History.PropertyChanged += History_PropertyChanged;
        view.IsObscured = () => closed || photoWindow is not null;
        view.MenuRequested += (_, anchor) => App.Ports.Main?.ShowWindowChatMenu(this, anchor);
        App.Ports.Main?.ConnectDetails(view, this);
        view.GifKeyRequired += (_, _) => App.Ports.Main?.ShowGifKeySettings();
        var closeShortcut = new KeyboardAccelerator { Key = VirtualKey.W, Modifiers = VirtualKeyModifiers.Control };
        closeShortcut.Invoked += (accelerator, args) => { args.Handled = true; _ = CloseAsync(); };
        Root.KeyboardAccelerators.Add(closeShortcut);
        // The main window's Ctrl+F, Ctrl+Shift+M and Ctrl+Shift+P, for this window's conversation.
        void Add(VirtualKey key, VirtualKeyModifiers modifiers, Func<MainWindow, Task> action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (sender, args) =>
            {
                if (closed || App.Ports.MessageActions.Dialogs.IsHeld || photoWindow is not null ||
                    App.Ports.Main is not { } main) return;
                args.Handled = true;
                _ = action(main);
            };
            Root.KeyboardAccelerators.Add(accelerator);
        }
        Add(VirtualKey.F, VirtualKeyModifiers.Control, main => main.SearchInWindowAsync(this));
        Add(VirtualKey.M, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, main => ToggleSettingAsync(main, ChatSetting.Muted));
        Add(VirtualKey.P, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, main => ToggleSettingAsync(main, ChatSetting.Pinned));
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        // Ctrl+` opens the chat console from here too, read from the preview as the main window reads it (ConsoleShortcut).
        Root.PreviewKeyDown += (_, args) =>
        {
            static bool Down(VirtualKey key) =>
                (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
            if (closed || !ConsoleShortcut.Matches((int)args.Key, args.KeyStatus.ScanCode, Down(VirtualKey.Control), Down(VirtualKey.Menu)) ||
                App.Ports.MessageActions.Dialogs.IsHeld || photoWindow is not null ||
                App.Ports.Main is not { } main) return;
            args.Handled = true;
            _ = main.OpenChatConsole("shortcut");
        };
        Activated += (_, args) =>
        {
            MatchCaptionButtons();
            active = args.WindowActivationState != WindowActivationState.Deactivated;
            // Any focused Message Link window holds banners back, reading or not: the user is in the app.
            preferences.WindowFocused = active;
            var engaged = attention.Engaged;
            var reading = attention.Activated(args.WindowActivationState switch
            {
                WindowActivationState.Deactivated => WindowActivationKind.Deactivated,
                WindowActivationState.PointerActivated => WindowActivationKind.Pointer,
                _ => WindowActivationKind.Code,
            });
            // A reopened window clicked into.
            if (!engaged && attention.Engaged) Engaged("click");
            ApplyAttention(reading);
        };
        if (!attention.Engaged)
        {
            // Handled events too: a click on a message or a scroll of the history is as much turning to the window as a
            // click on its background.
            Root.AddHandler(UIElement.PointerPressedEvent, engagedByPointer, true);
            Root.AddHandler(UIElement.PointerWheelChangedEvent, engagedByWheel, true);
            Root.AddHandler(UIElement.KeyDownEvent, engagedByKey, true);
        }
        AppWindow.Closing += Window_Closing;
        AppWindow.Changed += AppWindow_Changed;
        MessageLink.App.Services.WindowPresence.Track(this);
        Closed += (_, _) =>
        {
            closed = true;
            // The AppWindow is not a XAML object: a handler left on it would keep this window, its view and history.
            AppWindow.Changed -= AppWindow_Changed;
            AppWindow.Closing -= Window_Closing;
            // The history outlives this window by a moment: it is disposed after Closed, and a closed window cannot take a title.
            View.History.PropertyChanged -= History_PropertyChanged;
            View.OuterEdgesChanged -= OuterEdgesChanged;
            if (Root.XamlRoot is { } xamlRoot) xamlRoot.Changed -= XamlRoot_Changed;
            DetachEngagement();
            photoWindow?.Close();
            // Another window takes focus next and sets this again; leaving it true would hold back notifications.
            if (active) preferences.WindowFocused = false;
        };
    }

    // The view's name and number, and its filter and ⋯, which this window's title bar holds (ConversationView.TitleBar.cs).
    private readonly FrameworkElement headerTitle, headerButtons;

    // The name's box, placed so its letters start 20 px below the window's top and 20 px in from its left at 100%, in
    // either layout: the window buttons beside it keep their height however narrow the window is.
    private const double NameLeft = 20, NameTop = 15;
    // Between the name and the filter, so a long name ends before the buttons.
    private const double NameGap = 8;

    // The view carries a gutter on its right and bottom that lies outside the main window's surface (12 px, 4 in its compact
    // layout); here it lies outside the window, so the composer and the history keep the distances from the window's edges
    // that they have from that surface's (20 px for the composer, 10 when compact). The history sits as far below the
    // number as it does below the view's own header.
    private void PlaceView()
    {
        var edges = View.OuterEdges;
        View.Margin = new Thickness(0, 0, -edges.Gutter, -edges.Gutter);
        headerTitle.Margin = new Thickness(NameLeft, NameTop, NameGap, edges.Header.Bottom);
    }
    private void OuterEdgesChanged(object? sender, EventArgs args) { if (!closed) PlaceView(); }

    private void TitleBarPart_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateTitleBarRegions();
    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateTitleBarRegions();

    // The whole bar is the window's caption (SetTitleBar): it drags the window, and right-clicking it opens the window's
    // menu. The name and the buttons are cut out of it so they take clicks. The buttons end where the window buttons begin,
    // whose width Windows gives.
    private void UpdateTitleBarRegions()
    {
        if (closed || Root.XamlRoot is not { } xamlRoot) return;
        var scale = xamlRoot.RasterizationScale;
        var captionWidth = AppWindow.TitleBar.RightInset / scale;
        if (captionWidth > 0 && Math.Abs(CaptionButtonsColumn.Width.Value - captionWidth) > .5)
        {
            CaptionButtonsColumn.Width = new GridLength(captionWidth);
            // The buttons move without changing size: looked at again once they have.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateTitleBarRegions);
            return;
        }
        Windows.Graphics.RectInt32 Physical(FrameworkElement element)
        {
            var box = element.TransformToVisual(Root).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
            return new((int)Math.Round(box.X * scale), (int)Math.Round(box.Y * scale), (int)Math.Round(box.Width * scale), (int)Math.Round(box.Height * scale));
        }
        Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
            .SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, [Physical(headerTitle), Physical(headerButtons)]);
    }

    // The window buttons in the conversation's icon color, as the filter and ⋯ beside them, and the same behind another
    // window as in front (CaptionButtons): faded when inactive, they nearly vanished on the light surface. The title bar
    // carries ChromeIconBrush for them.
    private void MatchCaptionButtons()
    {
        if (!closed) Services.CaptionButtons.Match(AppWindow, TitleBarArea.Foreground, Root.Background);
    }

    // Only a window that counts as read marks its messages read (ConversationView.IsWindowActive).
    private void ApplyAttention(bool reading)
    {
        if (closed) return;
        View.IsWindowActive = reading;
        // Looked at here, so it is the latest conversation for Ctrl+Tab in the main window.
        if (reading) App.Ports.Main?.Recent.Visit(ChatId);
    }

    // The user turned to a reopened window. how: pointer | wheel | key | unminimized | shown (Message Link asked to show it).
    private void Engage(string how)
    {
        if (closed || attention.Engaged) return;
        var reading = attention.Engage();
        Engaged(how);
        if (reading) ApplyAttention(true);
    }

    private void Engaged(string how)
    {
        // Taken up at the size it came back at: a saved maximize is kept only for a show Message Link is asked for.
        if (how != "shown") pendingMaximize = false;
        keepBelow = 0;
        DetachEngagement();
        AppLog.Write($"conversation window restored engaged by={how} active={active}");
    }

    private void DetachEngagement()
    {
        Root.RemoveHandler(UIElement.PointerPressedEvent, engagedByPointer);
        Root.RemoveHandler(UIElement.PointerWheelChangedEvent, engagedByWheel);
        Root.RemoveHandler(UIElement.KeyDownEvent, engagedByKey);
    }

#if DEBUG
    // For the history probe's restored-window case.
    internal bool ProbeEngaged => attention.Engaged;
    internal (bool HoldingBelow, int Replacements) ProbeRestoreOrder => (keepBelow != 0, placedBelowAgain);
    internal event Action<string, bool, int>? ProbePlacedBelow;
    // For its plain-window case: the title bar, its height, where the window buttons begin and the regions that take
    // clicks, in view pixels.
    internal (FrameworkElement Root, FrameworkElement Bar, double CaptionLeft, Windows.Foundation.Rect[] Passthrough) ProbeTitleBar()
    {
        var scale = Root.XamlRoot.RasterizationScale;
        var regions = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
            .GetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough)?
            .Select(rect => new Windows.Foundation.Rect(rect.X / scale, rect.Y / scale, rect.Width / scale, rect.Height / scale)).ToArray() ?? [];
        return (Root, AppTitleBar, Root.ActualWidth - AppWindow.TitleBar.RightInset / scale, regions);
    }
#endif

    // ---- Where it is, for the saved list (ConversationWindows) ----

    // Its restored bounds, the ones it returns to from maximized or minimized, in physical pixels.
    private Windows.Graphics.RectInt32 normal;
    // Saved maximized, reopened at its restored size because Windows has no maximized show that leaves focus alone.
    // Applied when Message Link is first asked to show it, which activates it anyway.
    private bool pendingMaximize, restoreMinimized, wasMinimized;
    internal event EventHandler? PlacementChanged;

    internal ConversationWindowLayout Placement
    {
        get
        {
            var state = (AppWindow.Presenter as OverlappedPresenter)?.State;
            return new(ChatId, normal.X, normal.Y, normal.Width, normal.Height,
                state == OverlappedPresenterState.Maximized || pendingMaximize && state != OverlappedPresenterState.Minimized,
                state == OverlappedPresenterState.Minimized);
        }
    }

    // The window a reopened one stays under until the user turns to it, it is the foreground, or 2 s have passed.
    private nint keepBelow;
    private long keepBelowUntil;
    private int placedBelowAgain;
    private bool placingBelow;

    // Raised over that window after it was placed there, however it happened (the history probe: about 1 run in 5 "shown
    // above the window it was placed below", no focus taken, after every fixed re-placement): put back as it happens rather
    // than at set times, at most five times, each written down with whether a popup of its own (a tooltip) was showing.
    private void HoldBelow(nint handle)
    {
        if (closed || attention.Engaged || GetForegroundWindow() == handle || Environment.TickCount64 > keepBelowUntil || placedBelowAgain >= 5)
        { keepBelow = 0; return; }
        if (IsBelow(handle, keepBelow)) return;
        placedBelowAgain++;
        AppLog.Write($"conversation window restored raised popup={GetWindow(handle, EnabledPopup) != 0 && GetWindow(handle, EnabledPopup) != handle}; placed below again");
        placingBelow = true;
        try { PlaceBelow(handle, keepBelow, "zorder"); }
        finally { placingBelow = false; }
    }

    // Whether handle comes after other in the z-order, walking down from other.
    private static bool IsBelow(nint handle, nint other)
    {
        // Bounded: windows reordered during the walk can make it run on (GetWindow's documentation); a few thousand is more top-level windows than a desktop holds.
        var steps = 0;
        for (var next = GetWindow(other, NextWindow); next != 0 && steps++ < 4096; next = GetWindow(next, NextWindow))
            if (next == handle) return true;
        return false;
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidZOrderChange && keepBelow != 0 && !placingBelow) HoldBelow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (closed || !(args.DidSizeChange || args.DidPositionChange || args.DidPresenterChange || args.DidVisibilityChange)) return;
        // Reopened minimized and then restored from the taskbar: nothing but the user un-minimizes it.
        var minimized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (wasMinimized && !minimized && AppWindow.IsVisible) Engage("unminimized");
        wasMinimized = minimized;
        // Hidden, it is still being placed for its restore, and a minimized or maximized window's bounds are not the ones
        // it goes back to.
        if (AppWindow.IsVisible && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            // Moved or resized by the user after coming back: it is used at this size now.
            if (args.DidSizeChange || args.DidPositionChange) pendingMaximize = false;
            normal = new(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        }
        PlacementChanged?.Invoke(this, EventArgs.Empty);
    }

    // Before the window is first shown, so it never appears anywhere else first.
    internal void PlaceForRestore(ScreenArea bounds, bool maximized, bool minimized)
    {
        var target = new Windows.Graphics.RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        AppWindow.MoveAndResize(target);
        // Moved onto a monitor with another scale, Windows can resize it for that scale on the way: once there, the second
        // move is within one monitor and keeps the size asked for.
        if (AppWindow.Size.Width != bounds.Width || AppWindow.Size.Height != bounds.Height) AppWindow.MoveAndResize(target);
        normal = new(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        pendingMaximize = maximized && !minimized;
        restoreMinimized = minimized;
    }

    private static readonly TimeSpan RestoreHold = TimeSpan.FromMilliseconds(1200);

    // A reopened window is shown once, finished and without focus: drawn with its conversation (never past RestoreHold, so a
    // slow one is shown loading rather than never), uncovered after a frame with it in has been presented, below the window
    // given so it does not cover what the user is looking at, and never activated. Minimized, it goes straight to the
    // taskbar. Returns how it went, for the log.
    //
    // It draws shown but cloaked. Held hidden it would not draw: WinUI does not realize a list in a window that has never
    // been shown, so its history would not settle, no two frames would come within the wait, and it would be shown with
    // its history still to draw. So its first show, and the open zoom Windows plays only then (a show after a hide
    // gets none), happens under the cloak, and it appears at once, drawn. Should the cloak be refused, it
    // waits hidden and is shown afterwards.
    internal async Task<string> ShowRestoredAsync(Task ready, nint below)
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var cloaked = holding = !restoreMinimized && SetCloaked(handle, true);
        if (cloaked) ShowBelow(handle, below);
        var limited = false;
        if (!ready.IsCompleted)
            limited = await Task.WhenAny(ready, Task.Delay(RestoreHold)) != ready;
        if (closed) return "closed";
        // A cloaked window waits unseen, and its first layout builds the whole conversation view, which can take longer than a
        // frame budget on a loaded PC (250 ms called a drawn window unrendered every time).
        var rendered = await WaitForFramesAsync(2, TimeSpan.FromMilliseconds(cloaked ? 800 : 250));
        if (closed) return "closed";
        // Brought forward on the user's request meanwhile (BringToFront), which showed and uncloaked it.
        if (cloaked ? !holding : AppWindow.IsVisible) return "requested";
        if (restoreMinimized) ShowWindow(handle, ShowMinimizedNoActivate);
        else if (cloaked)
        {
            // Below again: what the user is looking at may have changed during the hold.
            PlaceBelow(handle, below, "before_uncloak");
            holding = false;
            if (below != 0) { keepBelow = below; keepBelowUntil = Environment.TickCount64 + 2000; placedBelowAgain = 0; }
            SetCloaked(handle, false);
            // Something after the uncloak can still raise it over that window (the probe saw it above the window in front,
            // without focus, in 1 run of 4): placed below once more when the thread is next idle and a moment later, unless
            // the user has brought it forward meanwhile.
            void KeepBelow(string phase)
            {
                if (closed || below == 0 || attention.Engaged || GetForegroundWindow() == handle) return;
                PlaceBelow(handle, below, phase);
            }
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => KeepBelow("idle"));
            var again = DispatcherQueue.CreateTimer();
            again.Interval = TimeSpan.FromMilliseconds(250); again.IsRepeating = false;
            again.Tick += (timer, _) => { timer.Stop(); KeepBelow("timer"); };
            again.Start();
        }
        else
        {
            ShowBelow(handle, below);
            if (below != 0) { keepBelow = below; keepBelowUntil = Environment.TickCount64 + 2000; placedBelowAgain = 0; }
        }
        return limited ? "limit" : rendered ? "frames" : "unrendered";
    }

    // Cloaked and shown for its restore, until ShowRestoredAsync or the user's request (BringToFront) uncovers it.
    private bool holding;

    private void ShowBelow(nint handle, nint below)
    {
        // Placed below before the show as well as after it, so there is no frame in which it is on top.
        PlaceBelow(handle, below, "before_show");
        AppWindow.Show(false);
        PlaceBelow(handle, below, "after_show");
        WindowBackground.PaintNow(this);
    }

    private void PlaceBelow(nint handle, nint below, string phase)
    {
        if (below == 0) return;
        var placed = SetWindowPos(handle, below, 0, 0, 0, 0, NoSize | NoMove | NoActivate);
        var error = placed ? 0 : System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        // Read back: Windows has answered success and left the order as it was (ConversationWindowOrder). The window in front is then raised over this one.
        var raised = false;
        if (!attention.Engaged && ConversationWindowOrder.RaiseAnchor(IsBelow(handle, below), GetForegroundWindow() == below))
        {
            raised = SetWindowPos(below, HwndTop, 0, 0, 0, 0, NoSize | NoMove | NoActivate);
            AppLog.Write($"conversation window restored below_ignored phase={phase} placed={placed} anchor_raised={raised} below_now={IsBelow(handle, below)}");
        }
#if DEBUG
        // Each placement is reported, not only the final order, so a refused placement and an anchor moved afterwards differ.
        ProbePlacedBelow?.Invoke(raised ? phase + "_anchor_raised" : phase, placed, error);
#else
        _ = error;
#endif
    }

    // True once count frames have been rendered, false if limit passed first. The limit is a timer on this window's own
    // queue, as MainWindow's is: a thread-pool delay can run out while this thread is still in the window's first layout,
    // and call it unrendered with its frames still to come.
    private Task<bool> WaitForFramesAsync(int count, TimeSpan limit)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = 0;
        var timer = DispatcherQueue.CreateTimer();
        // A static event and a timer holding its handler: both let go however the wait ends, or they would hold this
        // window for the rest of the run.
        void Finish(bool rendered)
        {
            CompositionTarget.Rendering -= Rendered;
            timer.Stop();
            timer.Tick -= Ticked;
            done.TrySetResult(rendered);
        }
        void Rendered(object? sender, object args) { if (++frames >= count) Finish(true); }
        void Ticked(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => Finish(false);
        timer.IsRepeating = false;
        timer.Interval = limit;
        timer.Tick += Ticked;
        CompositionTarget.Rendering += Rendered;
        timer.Start();
        return done.Task;
    }

    private static bool SetCloaked(nint handle, bool value)
    {
        var flag = value ? 1 : 0;
        try { return DwmSetWindowAttribute(handle, DwmwaCloak, ref flag, sizeof(int)) == 0; }
        catch (Exception) { return false; }
    }

    private const int DwmwaCloak = 13;
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    private const int ShowMinimizedNoActivate = 7;
    private const uint NoSize = 0x0001, NoMove = 0x0002, NoActivate = 0x0010;
    private static readonly nint HwndTop = 0;
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    private const uint NextWindow = 2, EnabledPopup = 6;
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    // Ctrl+Shift+M or P here: the change is saved through the main window and confirmed in this one, where it was asked.
    private async Task ToggleSettingAsync(MainWindow main, ChatSetting setting)
    {
        if (await main.ToggleWindowChatSettingAsync(this, setting) is { } word && !closed) ShowConfirmation(word);
    }

    // A short informational bar over the top of the conversation, closed by itself after a few seconds.
    private InfoBar? confirmation;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? confirmationTimer;
    private void ShowConfirmation(string message)
    {
        if (confirmation is null)
        {
            confirmation = new InfoBar { Severity = InfoBarSeverity.Informational, IsClosable = true, VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(24, 8, 24, 0) };
            Canvas.SetZIndex(confirmation, 10);
            Host.Children.Add(confirmation);
            confirmationTimer = DispatcherQueue.CreateTimer();
            confirmationTimer.Interval = TimeSpan.FromSeconds(4);
            confirmationTimer.IsRepeating = false;
            confirmationTimer.Tick += ConfirmationTimer_Tick;
            // Detached as well as stopped: a timer holds its Tick handler, and so this window, until the handler goes.
            Closed += (_, _) => { confirmationTimer.Stop(); confirmationTimer.Tick -= ConfirmationTimer_Tick; };
        }
        confirmation.Message = message;
        confirmation.IsOpen = true;
        confirmationTimer!.Stop(); confirmationTimer.Start();
    }
    private void ConfirmationTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    { if (!closed && confirmation is not null) confirmation.IsOpen = false; }

    private void History_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    { if (e.PropertyName is nameof(ConversationViewModel.Title) or nameof(ConversationViewModel.HasConversation)) UpdateTitle(); }

    private void UpdateTitle() => Title = View.History.HasConversation ? View.History.Title : "Message Link";

    // Every caller is the user asking for this conversation (the list's Show, a notification, Ctrl+Tab, a search hit), so
    // a reopened window counts as turned to from here.
    public void BringToFront()
    {
        if (closed) return;
        var maximize = pendingMaximize;
        Engage("shown");
        pendingMaximize = false;
        // Asked for while still drawing for its restore: shown as it is now.
        if (holding) { holding = false; SetCloaked(WinRT.Interop.WindowNative.GetWindowHandle(this), false); }
        WindowActivation.BringToFront(this);
        if (maximize && AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Maximized } presenter) presenter.Maximize();
    }

    public async Task OpenMediaAsync(MessageAttachment attachment, Views.PhotoOpenOrigin? openFrom = null)
    {
        if (closed || App.Ports.MessageActions.Dialogs.IsHeld || photoWindow is not null) return;
        await ShowPhotoWindowAsync(photos => photos.ShowAsync(attachment, View.History, openFrom));
    }

    // Opened from the gallery, which stays open underneath it, so its tile is still there to grow out of.
    internal async Task OpenMediaFromGalleryAsync(Views.PhotoGallerySelection selection, Views.PhotoOpenOrigin? openFrom)
    {
        if (closed || App.Ports.MessageActions.Dialogs is { IsHeld: true } dialogs && !dialogs.IsHeldBy(MainWindow.GalleryDialog) || photoWindow is not null) return;
        await ShowPhotoWindowAsync(photos => photos.ShowAsync(selection, openFrom));
    }

    // Photos waiting in the composer, before they are sent; returned hands focus back to the composer once it closes.
    internal async Task OpenStagedPhotosAsync(Views.PhotoGallerySelection selection, Views.PhotoOpenOrigin? openFrom, Action returned)
    {
        if (closed || App.Ports.MessageActions.Dialogs.IsHeld || photoWindow is not null) return;
        await ShowPhotoWindowAsync(photos => photos.ShowAsync(selection, openFrom), returned);
    }

    // The conversation and the title bar wait while the photo window is open, as the main window's do.
    private Task ShowPhotoWindowAsync(Func<MediaWindow, Task> show, Action? returned = null)
    {
        View.IsEnabled = false; TitleBarArea.IsEnabled = false;
        photoWindow = new MediaWindow(this);
        photoWindow.Closed += (_, _) => { photoWindow = null; View.IsEnabled = true; TitleBarArea.IsEnabled = true; View.Uncovered(); returned?.Invoke(); };
        return show(photoWindow);
    }


    // Saves the draft, hands any staged attachment back to the main window, then closes. False when the window stayed
    // open — a dialog, a transfer or a draft that could not be saved — so quitting the app can stop rather than lose it.
    public async Task<bool> CloseAsync()
    {
        if (closed) return true;
        if (closing || View.IsDialogOpen || Transfers.IsBusy) return false;
        closing = true;
        try
        {
            var targets = MessageLink.Presentation.Services.MergedConversations.IsMerged(ChatId)
                ? View.History.CurrentChat?.MemberChatIds ?? [] : new[] { ChatId };
            var released = await Composer.ReleaseAsync(targets);
            if (!released)
            {
                Composer.Status = "The draft could not be saved, so this window stayed open.";
                return false;
            }
            foreach (var target in targets) Transfers.MoveDraft(target, mainTransfers);
        }
        finally { closing = false; }
        if (closed) return true;
        closeApproved = true;
        Close();
        return true;
    }

    private void Window_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closeApproved) return;
        args.Cancel = true;
        _ = CloseAsync();
    }
}
