using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Presentation.Help;

namespace MessageLink.App;

// Help: the guide window (F1) and the tour. The tour is a run of teaching tips over the main window's own furniture —
// words and an arrow, nothing opened, read or sent — offered once on a new install's first launch and on request
// afterwards (More options, the command palette, Settings → About, the guide, the console's /tour).
public sealed partial class MainWindow
{
    private HelpWindow? helpWindow;
    private TourOverlay? tourView;
    private IReadOnlyList<TourStep> tourSteps = [];
    private int tourIndex;
    private DispatcherQueueTimer? tourWait;
    private int tourQuiet;

    internal bool TourActive => tourView is not null;
    internal int TourStepIndex => tourIndex;
    internal IReadOnlyList<TourStep> TourStepsShown => tourSteps;
    internal TourOverlay? TourView => tourView;

    // ---- The guide ----

    /// <summary>The guide window at a topic (a guide id, a title or words), brought forward if it is already open.</summary>
    internal void OpenHelp(string? topic, string via)
    {
        if (closed) return;
        AppLog.Write($"help opened via={via} topic={(string.IsNullOrWhiteSpace(topic) ? "none" : "given")}");
        if (helpWindow is { IsClosed: false } open) { open.Open(topic); return; }
        HelpGuide guide;
        try { guide = HelpGuide.Load(); }
        catch (Exception failure) { AppLog.Write($"help failed error={failure.GetType().Name}"); return; }
        var window = new HelpWindow(guide, AppLog.Write, () => { BringToFrontForTour(); StartTour("help"); }, topic);
        helpWindow = window;
        window.Closed += (_, _) => { if (ReferenceEquals(helpWindow, window)) helpWindow = null; };
        window.Activate();
        window.Open(topic);
    }

    private void BringToFrontForTour()
    {
        if (closed) return;
        WindowActivation.BringToFront(this);
    }

    // ---- The tour ----

    // From the constructor: a new install's first launch waits until the window is shown and quiet (no dialog, no sign-in
    // under way, no crash notice) for a moment, then offers the tour. Never in a probe, whose windows check focus.
    private void InitializeTour()
    {
        Closed += (_, _) => { StopTourWait(); EndTour("closed"); helpWindow?.Close(); };
        if (!AppPreferences.TourDue || ProbeRun.Active) return;
        AppLog.Write("tour due");
        tourWait = DispatcherQueue.CreateTimer();
        tourWait.Interval = TimeSpan.FromSeconds(1);
        tourWait.IsRepeating = true;
        tourWait.Tick += TourWait_Tick;
        tourWait.Start();
    }

    private void TourWait_Tick(DispatcherQueueTimer sender, object args)
    {
        if (closed || !AppPreferences.TourDue) { StopTourWait(); return; }
        var shown = AppWindow.IsVisible && !HeldForLaunch && Root.XamlRoot is not null &&
            AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
        var dialog = dialogOpen || ContentDialogShowing() || CrashNotice is { IsOpen: true };
        var signingIn = Connection.IsBusy || startingChat;
        // It points at the list, so it waits for the list: after the first account, once the welcome, the setup pages and Settings have
        // made way, or over the sample's invented inbox.
        var setup = SetupWaiting;
        if (setup) CheckFirstConnection();
        tourQuiet = FirstUse.OfferBlocker(shown, dialog, signingIn) is null && FirstUse.TourBlocker(WelcomeShown, SettingsShown, setup) is null ? tourQuiet + 1 : 0;
        if (tourQuiet < 2) return;
        StopTourWait();
        StartTour("first_run");
    }

    private void StopTourWait()
    {
        if (tourWait is null) return;
        tourWait.Stop();
        tourWait.Tick -= TourWait_Tick;
        tourWait = null;
    }

    /// <summary>Starts the tour from its first stop; from anywhere it is offered. A tour already running starts over.</summary>
    internal void StartTour(string via)
    {
        if (closed || Root.XamlRoot is null) return;
        // Never over the welcome, which has none of what the tour points at: it says what comes first, and the tour stays due.
        if (welcomeDue)
        {
            AppLog.Write($"tour refused via={via} reason=welcome");
            ShowWelcome("tour");
            ShowActionNotice(FirstUse.NeedsAccount("tour"));
            return;
        }
        // Recorded as it starts, so a quit or a crash part-way does not offer it again at the next launch.
        AppPreferences.MarkTourShown();
        StopTourWait();
        EndTour("restarted", quiet: true);
        tourSteps = TourSteps.For(AnyServiceConnected() || AnySavedAccount());
        tourIndex = 0;
        var overlay = new TourOverlay();
        // Over everything in the window: every row and column of the root, and above the rest of its children.
        Grid.SetRowSpan(overlay, Math.Max(1, Root.RowDefinitions.Count));
        Grid.SetColumnSpan(overlay, Math.Max(1, Root.ColumnDefinitions.Count));
        Canvas.SetZIndex(overlay, 1000);
        overlay.NextRequested += NextTourStep;
        overlay.BackRequested += PreviousTourStep;
        overlay.SkipRequested += () => EndTour(tourIndex == 0 ? "not_now" : "skipped");
        overlay.ReadMoreRequested += topic => OpenHelp(topic, "tour");
        Root.Children.Add(overlay);
        tourView = overlay;
        AppLog.Write($"tour started via={via} steps={tourSteps.Count}");
        // Once the overlay has a size, so the first stop is placed against the real window.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ShowTourStep);
    }

    private void NextTourStep()
    {
        if (tourView is null) return;
        if (tourIndex >= tourSteps.Count - 1)
        {
            // The last stop's button opens the guide.
            EndTour("done");
            OpenHelp(null, "tour");
            return;
        }
        tourIndex++;
        ShowTourStep();
    }

    private void PreviousTourStep()
    {
        if (tourView is null || tourIndex == 0) return;
        tourIndex--;
        ShowTourStep();
    }

    private void ShowTourStep()
    {
        if (tourView is not { } overlay || tourIndex >= tourSteps.Count) return;
        var step = tourSteps[tourIndex];
        var name = step.Target;
        // Looked up again at every placement, so a window resized mid-tour still points at the right place.
        overlay.Show(step, tourIndex, tourSteps.Count, () => TargetRect(name, overlay));
        AppLog.Write($"tour step number={tourIndex + 1} id={step.Id} anchored={(overlay.TargetRect is null ? "no" : "yes")} side={overlay.Side}");
    }

    // Where a stop's control is within the overlay, cut to what is on screen; null when it is not shown.
    private Windows.Foundation.Rect? TargetRect(string? name, FrameworkElement overlay)
    {
        if (OnScreen(name) is not { } element) return null;
        var origin = element.TransformToVisual(overlay).TransformPoint(new Windows.Foundation.Point(0, 0));
        var left = Math.Max(0, origin.X);
        var top = Math.Max(0, origin.Y);
        var right = Math.Min(overlay.ActualWidth, origin.X + element.ActualWidth);
        var bottom = Math.Min(overlay.ActualHeight, origin.Y + element.ActualHeight);
        return right - left < 4 || bottom - top < 4 ? null : new Windows.Foundation.Rect(left, top, right - left, bottom - top);
    }

    // The element a stop points at, when it is in the window and drawn; otherwise none, and the card sits in the middle.
    private FrameworkElement? OnScreen(string? name)
    {
        if (name is null || Root.FindName(name) is not FrameworkElement element || !element.IsLoaded || element.ActualWidth < 4 || element.ActualHeight < 4) return null;
        for (DependencyObject? at = element; at is not null; at = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(at))
            if (at is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: < .05 }) return null;
        var origin = element.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(0, 0));
        return origin.X >= 0 && origin.Y >= 0 && origin.X < Root.ActualWidth && origin.Y < Root.ActualHeight ? element : null;
    }

    private void EndTour(string outcome, bool quiet = false)
    {
        if (tourView is not { } overlay) return;
        tourView = null;
        overlay.Stop();
        Root.Children.Remove(overlay);
        if (!quiet) AppLog.Write($"tour ended outcome={outcome} step={tourIndex + 1}");
    }
}

// Whether this run is one of the DEBUG layout probes, whose windows must not be covered by first-run notes.
internal static class ProbeRun
{
    public static bool Active { get; } = Environment.GetCommandLineArgs().Any(arg => arg.EndsWith("-probe", StringComparison.OrdinalIgnoreCase) || arg == "--shell-preview");
}
