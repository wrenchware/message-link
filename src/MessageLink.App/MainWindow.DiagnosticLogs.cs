using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.Windows.Storage.Pickers;

namespace MessageLink.App;

// Settings > Troubleshooting > Diagnostic logs. The logs are already written sanitized; this shows them as they are,
// from a named source, and lets the user take a copy. Nothing is uploaded anywhere: copying and saving are the only
// ways out, both driven by the user.
//
// A window rather than a dialog, because the point of watching a log is doing something in the app and seeing what it
// wrote. A dialog holds the window it belongs to and cannot be moved aside, which makes it useless for exactly that.
public sealed partial class MainWindow
{
    private Window? logWindow;

    // The Settings pane keeps its text styles in its own resource scope, which another window is not inside. Reaching
    // for one through the application's resources throws, and an async void handler throwing takes the window with it.
    // These are the two settings that style applies, set directly so there is no lookup to get wrong.
    private static Style SecondaryText
    {
        get
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.FontSizeProperty, 12.0));
            // Looked up rather than indexed: a missing key throws, and nothing here is worth an exception over.
            if (ThemeResources.Find("TextFillColorSecondaryBrush") is { } secondary)
                style.Setters.Add(new Setter(TextBlock.ForegroundProperty, secondary));
            return style;
        }
    }

    internal void DiagnosticLogs_Click(object sender, RoutedEventArgs e)
    {
        // Nothing here is worth losing the window over: reading a log can only report that it could not be read.
        try
        {
            if (logWindow is not null) { logWindow.Activate(); return; }
            logWindow = BuildLogWindow();
            logWindow.Closed += (_, _) => logWindow = null;
            logWindow.Activate();
        }
        catch (Exception) { logWindow = null; }
    }

    // Settings > Troubleshooting's "Export logs…": the same file the log viewer exports, without opening the viewer.
    internal async void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        var button = ExportLogsButton;
        var status = ExportLogsStatus;
        void Show(string text)
        {
            if (status is null) return;
            status.Text = text;
            status.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (button is not null) button.IsEnabled = false;
        try
        {
            Show("");
            var outcome = await SaveAllLogsAsync(AppWindow.Id, () => Show("Exporting…"));
            if (outcome == "saved") Show("Logs exported.");
            else if (outcome == "failed") Show("The logs couldn't be saved to that location.");
            else if (outcome == "busy") Show("The logs are already being exported.");
            else Show("");
        }
        finally { if (button is not null) button.IsEnabled = true; }
    }

    // One export at a time across its three buttons: each disables only itself, and two writes to the same chosen file
    // would collide or replace each other. Touched only on the UI thread.
    private static bool exportingLogs;

    // Every log, each under its own heading, into one file the user picks: "Export logs…" in Settings and the log viewer,
    // and the crash notice's "Save logs" (MainWindow.FirstRun). saved | cancelled | failed | busy.
    private static async Task<string> SaveAllLogsAsync(Microsoft.UI.WindowId owner, Action? saving = null)
    {
        if (exportingLogs) return "busy";
        exportingLogs = true;
        try
        {
            var picker = new FileSavePicker(owner) { SuggestedFileName = DiagnosticLogs.ExportFileName };
            picker.FileTypeChoices.Add("Text", [".txt"]);
            if (await picker.PickSaveFileAsync() is not { } chosen) return "cancelled";
            saving?.Invoke();
            // Collected and written off the UI thread, so a slow disk or network folder never stalls the window; written
            // beside the target and moved over it, so a failed write never truncates a report already there.
            await Task.Run(async () => WriteReplacing(chosen.Path, await DiagnosticLogs.ExportAsync(), new System.Text.UTF8Encoding(true)));
            return "saved";
        }
        catch (Exception) { return "failed"; }
        finally { exportingLogs = false; }
    }

    private Window BuildLogWindow()
    {
        var window = new Window { Title = "Diagnostic logs" };
        // 920 x 680 of layout at the main window's display's scale, no larger than its work area, centred over it.
        WindowPlacement.CenterOver(window.AppWindow, AppWindow, 920, 680, "logs");
        if (Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico") is var icon && File.Exists(icon)) window.AppWindow.SetIcon(icon);

        var remote = ProtocolMode.Current.Remote;
        var sources = new ComboBox { MinWidth = 220, VerticalAlignment = VerticalAlignment.Center };
        // Taken once: a log that appears while the window is open (a server copy, a helper's first line) is listed the
        // next time it opens.
        var listed = DiagnosticLogs.Views(remote);
        foreach (var view in listed) sources.Items.Add(view.Name);
        // Items first: selecting index 0 of an empty ComboBox is out of range.
        sources.SelectedIndex = 0;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(sources, "Log source");

        // The run before this one, beside the log it belongs to rather than as a second entry for every log in the list.
        var thisRun = new RadioButton { Content = "This run", IsChecked = true, GroupName = "logs-run", MinWidth = 0 };
        var previousRun = new RadioButton { Content = "Previous run", GroupName = "logs-run", MinWidth = 0 };
        var runs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, VerticalAlignment = VerticalAlignment.Center };
        runs.Children.Add(thisRun); runs.Children.Add(previousRun);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(runs, "Which run");

        var live = new ToggleSwitch { OnContent = "Following", OffContent = "Paused", IsOn = true, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(live, "Follow the log as it is written");

        var description = new TextBlock { Style = SecondaryText, TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { Style = SecondaryText, TextWrapping = TextWrapping.Wrap };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        // Selectable text in a scroller of its own, rather than a TextBox, so following the end can tell whether the
        // reader is already there: yanking someone back to the bottom while they are reading is worse than not.
        var body = new TextBlock
        {
            IsTextSelectionEnabled = true, TextWrapping = TextWrapping.NoWrap,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas, Courier New"), FontSize = 12,
        };
        var scroller = new ScrollViewer
        {
            Content = new Border { Child = body, Padding = new Thickness(12, 10, 12, 10) },
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
        };
        if (ThemeResources.FindBrush("CardStrokeColorDefaultBrush") is { } stroke) scroller.BorderBrush = stroke;
        if (ThemeResources.FindBrush("CardBackgroundFillColorDefaultBrush") is { } fill) scroller.Background = fill;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(scroller, "Log contents");

        var copy = new Button { Content = "Copy" };
        var save = new Button { Content = "Export logs…" };
        // Only while paused: following already reads every change as it is written.
        var refresh = new Button { Content = "Refresh", Visibility = Visibility.Collapsed };

        DiagnosticLogView Selected() => listed[Math.Max(0, sources.SelectedIndex)];
        DiagnosticLogSource Current() => previousRun.IsChecked == true && Selected().Previous is { } previous ? previous : Selected().Current;
        long shownLength = -1;

        void ScrollToEndAfterLayout()
        {
            // Text assignment invalidates measure. Waiting for a low-priority dispatcher turn and forcing layout makes
            // ScrollableHeight describe the new text, not the text that was on screen one tick ago.
            window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                scroller.UpdateLayout();
                scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
            });
        }

        async Task LoadAsync(bool followEnd)
        {
            var source = Current();
            description.Text = source.Description;
            var text = await DiagnosticLogs.ReadAsync(source);
            if (text != body.Text) body.Text = text;
            copy.IsEnabled = source.Path is not null;
            // The switch is authoritative: Following means the newest line stays visible. Pause is the explicit way
            // to hold the view in place while reading older lines.
            if (followEnd) ScrollToEndAfterLayout();
        }

        // Polled rather than watched: a file watcher reports a write, not how much, and the read is bounded and cheap
        // enough that asking once a second costs less than keeping a handle open waiting to be told.
        var follow = window.DispatcherQueue.CreateTimer();
        follow.Interval = TimeSpan.FromSeconds(1);
        async void Follow(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            if (!live.IsOn || Current().Path is not { } path) return;
            try
            {
                var length = new FileInfo(path) is { Exists: true } file ? file.Length : -1;
                if (length == shownLength) return;
                shownLength = length;
                await LoadAsync(followEnd: true);
            }
            catch (Exception) { /* A log being rewritten under us is read again on the next tick. */ }
        }
        follow.Tick += Follow;

        async void Reload()
        {
            shownLength = -1;
            try { await LoadAsync(followEnd: true); }
            catch (Exception) { status.Text = "That log couldn't be read."; }
        }
        // A log that keeps no previous run, or has none yet, offers only this one.
        void OfferRuns()
        {
            var previous = Selected().Previous;
            previousRun.IsEnabled = previous?.Path is { } path && File.Exists(path);
            if (!previousRun.IsEnabled) thisRun.IsChecked = true;
        }
        sources.SelectionChanged += (_, _) => { OfferRuns(); Reload(); };
        thisRun.Checked += (_, _) => Reload();
        previousRun.Checked += (_, _) => Reload();
        refresh.Click += (_, _) => Reload();
        live.Toggled += (_, _) =>
        {
            status.Text = live.IsOn ? "" : "Paused. The log keeps being written; this view is not updating.";
            refresh.Visibility = live.IsOn ? Visibility.Collapsed : Visibility.Visible;
            if (live.IsOn) Reload();
        };

        copy.Click += (_, _) =>
        {
            try
            {
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                package.SetText(body.Text);
                Clipboard.SetContent(package);
                status.Text = previousRun.IsChecked == true ? $"{Selected().Name} log from the previous run copied." : $"{Selected().Name} log copied.";
            }
            catch (Exception) { status.Text = "The clipboard couldn't accept the log."; }
        };
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            try
            {
                var outcome = await SaveAllLogsAsync(window.AppWindow.Id, () => status.Text = "Exporting…");
                if (outcome == "saved") status.Text = "Logs exported.";
                else if (outcome == "failed") status.Text = "The logs couldn't be saved to that location.";
                else if (outcome == "busy") status.Text = "The logs are already being exported.";
            }
            finally { save.IsEnabled = true; }
        };

        // Here rather than in Settings > Troubleshooting: an instrument for someone measuring, beside the logs it writes to,
        // rather than a setting everybody scrolls past. The preference is read by every composer as it gains focus
        // (ConversationView.PaintWatch).
        var frames = new ToggleSwitch { Header = "Record typing smoothness", OnContent = "On", OffContent = "Off", IsOn = AppPreferences.MeasureFrames };
        frames.Toggled += (_, _) =>
        {
            if (frames.IsOn == AppPreferences.MeasureFrames) return;
            AppPreferences.MeasureFrames = frames.IsOn;
            AppLog.Write($"frame timing measure={(frames.IsOn ? "on" : "off")} from=logs");
        };
        var framesNote = new TextBlock
        {
            Style = SecondaryText, TextWrapping = TextWrapping.Wrap,
            Text = "Writes how long each keystroke takes to appear on screen to the Message Link log while you type. It uses a little more power, so leave it off unless you're looking into slow typing.",
        };
        var framesPanel = new StackPanel { Spacing = 2 };
        framesPanel.Children.Add(frames); framesPanel.Children.Add(framesNote);

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(sources);
        header.Children.Add(runs);
        header.Children.Add(live);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(copy); buttons.Children.Add(save); buttons.Children.Add(refresh);

        var footer = new TextBlock { Style = SecondaryText, TextWrapping = TextWrapping.Wrap, Text = remote ? DiagnosticLogs.RemoteRetentionSummary : DiagnosticLogs.RetentionSummary };

        var layout = new Grid { Padding = new Thickness(20), RowSpacing = 10 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var (child, row) in new (FrameworkElement, int)[] { (header, 0), (description, 1), (scroller, 2), (buttons, 3), (status, 4), (framesPanel, 5), (footer, 6) })
        { Grid.SetRow(child, row); layout.Children.Add(child); }

        if (ThemeResources.FindBrush("ApplicationPageBackgroundThemeBrush") is { } background)
            layout.Background = background;
        window.Content = layout;
        // Detached as well as stopped: a timer holds its Tick handler, and so this window, until the handler goes.
        window.Closed += (_, _) => { follow.Stop(); follow.Tick -= Follow; };
        layout.Loaded += (_, _) => { OfferRuns(); Reload(); follow.Start(); };
        return window;
    }
}
