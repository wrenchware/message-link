using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media;

namespace MessageLink.App;

// A launch does not show the main window until it has drawn. Shown at once it appears as a black rectangle at the
// default size, then an empty gray one at the saved size, and only then the inbox. WinUI lays out and renders a
// window that has never been shown, so it draws hidden, with the cached inbox — a quarter of a second after the
// window at launch, never past MaximumHold — and is shown once, finished.
//
// That one first show is also what Windows plays its open animation for, the zoom Chrome and Explorer open with, and it
// plays it only on a window's first show: a second show after a hide appears at once, and so does one after a first
// show made while cloaked (with transitions off or on). Showing the window cloaked while it draws would spend that
// animation where nobody can see it. The cloak stays, so anything that shows the window early still shows nothing
// unfinished.
public sealed partial class MainWindow
{
    private readonly System.Diagnostics.Stopwatch revealClock = new();
    private bool cloaked, revealQueued, showRequested, maximizeOnShow, launchShown;
    private List<Action>? afterShown;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? revealLimit, revealHard;
    private readonly TaskCompletionSource shown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Completes when the window is first on screen (immediately if it was never held). Launch work that the first
    // frame need not wait for waits on this instead.
    internal Task Shown => shown.Task;

    // Runs once the window is on screen (or immediately if it was already shown or never held). Keeps shell IPCs
    // (tray icon, global hotkey, jump-list activity) off the critical path to the first painted frame.
    internal void RunAfterShown(Action action)
    {
        if (closed) return;
        if (launchShown) { action(); return; }
        (afterShown ??= []).Add(action);
    }

    private void FlushAfterShown()
    {
        if (launchShown) return;
        launchShown = true;
        if (afterShown is not { Count: > 0 } queued) return;
        afterShown = null;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            if (closed) return;
            foreach (var step in queued)
            {
                if (closed) return;
                step();
            }
        });
    }

    private void InitializeStartupReveal()
    {
        revealClock.Start();
        // When the chat list first has rows, on the clock the other steps use: what shows a helper start in front of it.
        void ListFilled(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
        {
            if (Chats.Chats.Count == 0) return;
            Chats.Chats.CollectionChanged -= ListFilled;
            Services.AppLog.Write($"launch step=list ms={revealClock.ElapsedMilliseconds}");
        }
        if (Chats.Chats.Count > 0) Services.AppLog.Write($"launch step=list ms={revealClock.ElapsedMilliseconds}");
        else Chats.Chats.CollectionChanged += ListFilled;
        Services.WindowBackground.Install(this, () => Services.WindowBackground.Of(Root));
        cloaked = SetCloaked(true);
        if (!cloaked) { shown.TrySetResult(); FlushAfterShown(); return; }
        Views.AvatarGate.CloseForLaunch(DispatcherQueue);
        // Both timers are held in fields: a DispatcherQueueTimer only a local holds can be collected by the first garbage
        // collection and then never ticks. A launch whose server answers within the hold (the PC's own server) allocates
        // enough to collect it, and the window would never be revealed.
        revealLimit = DispatcherQueue.CreateTimer();
        revealLimit.IsRepeating = false;
        revealLimit.Interval = Presentation.Services.FirstShowPlan.MaximumHold;
        revealLimit.Tick += (timer, _) =>
        {
            timer.Stop();
            RevealAfterNextFrame("limit");
            // A window that never reports a rendered frame is shown anyway rather than never.
            revealHard = DispatcherQueue.CreateTimer();
            revealHard.IsRepeating = false;
            revealHard.Interval = TimeSpan.FromMilliseconds(600);
            revealHard.Tick += (last, _) => { last.Stop(); if (cloaked) Uncloak("unrendered"); };
            revealHard.Start();
        };
        revealLimit.Start();
        Root.Loaded += (_, _) =>
        {
            Services.AppLog.Write($"launch step=loaded ms={revealClock.ElapsedMilliseconds}");
            if (Chats.Chats.Count > 0) RevealAfterNextFrame("loaded");
            else Chats.Chats.CollectionChanged += FirstRows;
        };
        // Closing while still held must not leave a cloaked window behind.
        Closed += (_, _) => { if (cloaked) SetCloaked(false); shown.TrySetResult(); Views.AvatarGate.MarkShown(); };
    }

    private void FirstRows(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        Chats.Chats.CollectionChanged -= FirstRows;
        // High priority so background feed continuations do not delay the reveal once the list has been filled in one batch.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () => RevealAfterNextFrame("rows"));
    }

    // Shown after a frame has been rendered with the content in it, so what appears is that frame.
    private void RevealAfterNextFrame(string reason)
    {
        if (!cloaked || revealQueued || closed) return;
        revealQueued = true;
        var frames = 0;
        void Rendered(object? sender, object args)
        {
            // The second callback follows a frame that has been presented; the first can precede it.
            if (++frames < 2) return;
            CompositionTarget.Rendering -= Rendered;
            Uncloak(reason);
        }
        CompositionTarget.Rendering += Rendered;
    }

    // Drawing for its launch, not yet shown. BringToFront only notes that it was asked for meanwhile, and startup may
    // open the first conversation in it; reading waits for the activation that comes with the show.
    internal bool HeldForLaunch => cloaked;
    internal void RequestShowAfterLaunch() => showRequested = true;
    // A saved maximized window is maximized as it is first shown: maximizing a hidden window shows it, which would
    // spend the open animation on an unfinished one. A window that has never been shown defers it too, held or not: a
    // background launch must not be shown by its own layout, even where the cloak was refused.
    internal bool DeferMaximize() => (cloaked || !AppWindow.IsVisible) && (maximizeOnShow = true);

    private void Uncloak(string reason)
    {
        if (!cloaked) return;
        cloaked = false;
        SetCloaked(false);
        var wasVisible = AppWindow.IsVisible;
        // Activated only now, so a launch never spends its right to the foreground on a window nobody can see. Its surface
        // is painted at once, so the moment before WinUI's first frame is the app's gray rather than black.
        if (showRequested) { BringToFront(); Services.WindowBackground.PaintNow(this); }
        else if (showInactiveAfterLaunch) ShowWithoutActivating("after_launch");
        shown.TrySetResult();
        FlushAfterShown();
        Views.AvatarGate.MarkShown();
        var foreground = GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(this);
        Services.AppLog.Write($"launch step=reveal ms={revealClock.ElapsedMilliseconds} reason={reason} " +
            $"since_process_ms={(long)MessageLink.Presentation.Services.ProgressIndicator.SinceLaunch.TotalMilliseconds} " +
            $"first_show={showRequested && !wasVisible} foreground={foreground}");
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private bool SetCloaked(bool value)
    {
        var flag = value ? 1 : 0;
        try { return DwmSetWindowAttribute(WinRT.Interop.WindowNative.GetWindowHandle(this), DwmwaCloak, ref flag, sizeof(int)) == 0; }
        catch (Exception) { return false; }
    }

    private const int DwmwaCloak = 13;
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
