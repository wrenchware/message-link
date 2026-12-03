using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
namespace MessageLink.App;

// The pages of Settings, in the order the list shows them.
public enum SettingsPage { Accounts, Notifications, Conversations, Appearance, Windows, Data, Troubleshooting, About }

public sealed partial class SettingsView : UserControl
{
    // Below this width the list and the page take turns: the list alone, then the page alone with a way back, as Windows
    // Settings does. Above it they sit side by side.
    private const double SideBySideWidth = 720;
    private static readonly Dictionary<SettingsPage, string> Titles = new()
    {
        [SettingsPage.Accounts] = "Connections", [SettingsPage.Notifications] = "Notifications", [SettingsPage.Conversations] = "Messaging",
        [SettingsPage.Appearance] = "Appearance", [SettingsPage.Windows] = "Startup and tray", [SettingsPage.Data] = "Storage and backup",
        [SettingsPage.Troubleshooting] = "Troubleshooting", [SettingsPage.About] = "About",
    };
    public MainWindow Owner { get; }
    // The page shown (or shown next, once the list hands over on a narrow window), and whether a narrow window is on the
    // list rather than on that page.
    public SettingsPage Page { get; private set; } = SettingsPage.Accounts;
    private bool narrow, onList, measured, listWhenNarrow = true;
    private bool selecting;
    private readonly Dictionary<SettingsPage, SettingsSection> sections = [];
    private readonly Dictionary<string, FrameworkElement> namedControls = [];
    private readonly Frame sectionFrame = new();
    private SettingsSection? screen;
    private Action? screenLeft;

    // Detached sections no longer participate in the view's XAML name lookup. MainWindow still needs their original
    // controls to refresh account state, so retain the names before moving the panels into native navigation pages.
    public new object FindName(string name) => namedControls.TryGetValue(name, out var element) ? element : base.FindName(name);

    private void RetainNames(FrameworkElement element)
    {
        if (!string.IsNullOrEmpty(element.Name)) namedControls[element.Name] = element;
        if (element is Panel panel)
            foreach (var child in panel.Children.OfType<FrameworkElement>()) RetainNames(child);
        else if (element is Border { Child: FrameworkElement child }) RetainNames(child);
        else if (element is ContentControl { Content: FrameworkElement content }) RetainNames(content);
    }

    // Nothing is shown until Open: MainWindow finds these controls through this view only once the constructor returns.
    public SettingsView(MainWindow owner)
    {
        Owner = owner;
        InitializeComponent();
        DataContext = owner;
        // Keep the original control instances: MainWindow updates these controls even when their
        // section is not open. The Frame owns the native outgoing/incoming choreography instead of moving each row.
        foreach (var page in Enum.GetValues<SettingsPage>())
        {
            var panel = (StackPanel)FindName("Page" + page);
            RetainNames(panel);
            sections.Add(page, new SettingsSection(panel));
        }
        SettingsContent.Children.Clear();
        sectionFrame.ContentTransitions = new TransitionCollection
        {
            new NavigationThemeTransition { DefaultNavigationTransitionInfo = new EntranceNavigationTransitionInfo() }
        };
        SettingsContent.Children.Add(sectionFrame);
    }

    // Settings opening: on the list when the window is narrow, otherwise on the page asked for (Accounts by default). A
    // page asked for by name (the GIF key, a command) opens even on a narrow window.
    public void Open(SettingsPage? page = null)
    {
        listWhenNarrow = page is null;
        // Hidden, Settings is not measured: a window resized while it was closed is seen only as it shows again, and that
        // first measurement decides between the list and the page.
        measured = false;
        ShowPage(page ?? SettingsPage.Accounts, list: listWhenNarrow, opening: true);
    }

    public void Show(SettingsPage page, bool list = false) => ShowPage(page, list);

    private static NavigationTransitionInfo Entrance() => Views.Motion.Enabled ? new EntranceNavigationTransitionInfo() : new SuppressNavigationTransitionInfo();

    /// <summary>
    /// A screen within the open page (Connections › Server), where a dialog would otherwise be: it replaces the page, with the page's name in the heading as the
    /// way back, and takes the same entrance. <paramref name="left"/> runs when the person leaves it, however they do.
    /// </summary>
    public void ShowScreen(string title, StackPanel content, Action? left = null)
    {
        LeaveScreen();
        screen = new SettingsSection(content);
        screenLeft = left;
        onList = false;
        sectionFrame.Navigate(typeof(SettingsSectionPage), screen, Entrance());
        sectionFrame.BackStack.Clear();
        SettingsPageParentTitle.Text = Titles[Page];
        SettingsPageParent.Visibility = SettingsPageCrumb.Visibility = Visibility.Visible;
        SettingsPageTitle.Text = title;
        SettingsScroll.ChangeView(null, 0, null, true);
        Arrange();
    }

    /// <summary>Something on the screen has to be seen through (a restore): the ways back within Settings wait, and the way out of Settings does not.</summary>
    public void HoldScreen(bool held) => SettingsNav.IsEnabled = SettingsPageParent.IsEnabled = SettingsPageBack.IsEnabled = !held;

    /// <summary>Settings is leaving a screen for its page, another page, or the conversations.</summary>
    public void LeaveScreen()
    {
        if (screen is null) return;
        screen = null;
        var left = screenLeft;
        screenLeft = null;
        SettingsPageParent.Visibility = SettingsPageCrumb.Visibility = Visibility.Collapsed;
        HoldScreen(false);
        left?.Invoke();
    }

    private void SettingsPageParent_Click(object sender, RoutedEventArgs args) => Show(Page);

    // Escape and Alt+Left step back from a screen, and mean nothing on a page.
    private void ScreenBack_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        if (screen is null || !SettingsPageParent.IsEnabled) return;
        args.Handled = true;
        Show(Page);
    }

    private void ShowPage(SettingsPage page, bool list, bool opening = false)
    {
        var changed = Page != page || onList != (list && narrow) || screen is not null;
        LeaveScreen();
        Page = page;
        onList = list && narrow;
        if (changed || opening || sectionFrame.Content is null)
        {
            sectionFrame.Navigate(typeof(SettingsSectionPage), sections[page], Entrance());
            // Settings has its own narrow-window Back button. Keeping navigation entries would retain every visit.
            sectionFrame.BackStack.Clear();
        }
        SettingsPageTitle.Text = Titles[page];
        selecting = true;
        try { SettingsNav.SelectedIndex = onList ? -1 : (int)page; }
        finally { selecting = false; }
        SettingsScroll.ChangeView(null, 0, null, true);
        Arrange();
        if (!onList) Owner.SettingsPageShown(page);
    }

    private void Arrange()
    {
        SettingsNavColumn.Width = narrow ? (onList ? new GridLength(1, GridUnitType.Star) : new GridLength(0)) : new GridLength(260);
        SettingsPageColumn.Width = narrow && onList ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        SettingsNavPane.Visibility = !narrow || onList ? Visibility.Visible : Visibility.Collapsed;
        SettingsPagePane.Visibility = narrow && onList ? Visibility.Collapsed : Visibility.Visible;
        SettingsPageBack.Visibility = narrow && !onList ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SettingsPane_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var now = args.NewSize.Width < SideBySideWidth;
        // The first measurement settles how Settings opened: before it the width was not known.
        if (measured && now == narrow) return;
        var first = !measured;
        measured = true;
        narrow = now;
        // Widening shows the page that was on its way; narrowing keeps the page in front rather than jumping to the list.
        if (!narrow) onList = false;
        else if (first) onList = listWhenNarrow;
        selecting = true;
        try { SettingsNav.SelectedIndex = onList ? -1 : (int)Page; }
        finally { selecting = false; }
        Arrange();
    }

    private void SettingsNav_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (selecting || SettingsNav.SelectedItem is not ListViewItem { Tag: string tag } || !Enum.TryParse<SettingsPage>(tag, out var page)) return;
        Show(page);
    }

    // On a narrow window the list is shown with nothing selected, so choosing the page that was last open still opens it.
    private void SettingsNav_ItemClick(object sender, ItemClickEventArgs args)
    {
        // So does the page a screen was opened from, on any window.
        if (args.ClickedItem is ListViewItem { Tag: string tag } && Enum.TryParse<SettingsPage>(tag, out var page) && (onList || screen is not null)) Show(page);
    }

    private void SettingsPageBack_Click(object sender, RoutedEventArgs args) => Show(Page, list: screen is null);

    // Give the label room to wrap in a small window or at a larger Windows text size. The action moves below it,
    // still aligned with the text, instead of taking most of the row's width. Service headers keep their own layout.
    private void SettingsRow_SizeChanged(object sender, SizeChangedEventArgs args) => ArrangeRow(sender, args.NewSize.Width);

    // Also the setup pages' rows (SetupView), so a row stacks at the same width in both.
    internal static void ArrangeRow(object sender, double width)
    {
        if (sender is not Grid row || row.ColumnDefinitions.Count != 3) return;
        var action = row.Children.OfType<FrameworkElement>().FirstOrDefault(child => Grid.GetColumn(child) > 0 &&
            child is Button or HyperlinkButton or ToggleSwitch or ComboBox or StackPanel { Tag: "SettingsActions" });
        if (action is null) return;
        if (row.RowDefinitions.Count == 0)
        {
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        }
        var below = width - 52 - action.ActualWidth < 240;
        Grid.SetRow(action, below ? 1 : 0);
        Grid.SetColumn(action, below ? 1 : 2);
        Grid.SetColumnSpan(action, below ? 2 : 1);
        action.HorizontalAlignment = below ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        action.Margin = below ? new Thickness(0, 10, 0, 0) : new Thickness(0);
    }

#if DEBUG
    internal int ProbeSectionHistoryCount => sectionFrame.BackStack.Count;

    // What the navigation probe reads back: which panes are drawn, the list's selection, the title and the pages shown.
    internal (bool List, bool Page, bool Back, int Selected, string Title, string[] Shown) ProbeState() =>
        (SettingsNavPane.Visibility == Visibility.Visible && SettingsNavPane.ActualWidth > 0,
         SettingsPagePane.Visibility == Visibility.Visible && SettingsPagePane.ActualWidth > 0,
         SettingsPageBack.Visibility == Visibility.Visible, SettingsNav.SelectedIndex, SettingsPageTitle.Text,
         sections.Where(pair => sectionFrame.Content is SettingsSectionPage host && ReferenceEquals(host.Content, pair.Value.Panel))
             .Select(pair => pair.Key.ToString()).ToArray());
    internal void ProbeBack() => SettingsPageBack_Click(this, new RoutedEventArgs());

    internal (bool Fits, int Stacked) ProbeOptionLayout()
    {
        var fits = true;
        var stacked = 0;
        void Visit(DependencyObject parent)
        {
            if (parent is Grid { Tag: "SettingsRow", ActualWidth: > 0 } row)
            {
                var action = row.Children.OfType<FrameworkElement>().FirstOrDefault(child => child is Button or HyperlinkButton or ToggleSwitch or ComboBox or StackPanel { Tag: "SettingsActions" });
                var label = row.Children.OfType<FrameworkElement>().FirstOrDefault(child => Grid.GetColumn(child) == 1 && child != action);
                if (action is not null && label is not null)
                {
                    var at = action.TransformToVisual(row).TransformPoint(new Windows.Foundation.Point());
                    var text = label.TransformToVisual(row).TransformPoint(new Windows.Foundation.Point());
                    var below = at.Y >= text.Y + label.ActualHeight;
                    if (below) stacked++;
                    fits &= at.X >= 0 && at.Y >= 0 && at.X + action.ActualWidth <= row.ActualWidth + .5 &&
                        at.Y + action.ActualHeight <= row.ActualHeight + .5 &&
                        (below || text.X + label.ActualWidth <= at.X);
                }
            }
            for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
                Visit(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i));
        }
        // Only the visible page: collapsed pages keep their last layout until they are measured again.
        if (FindName("Page" + Page) is DependencyObject panel) Visit(panel);
        return (fits, stacked);
    }
#endif

    // The server's backups and Google's reset are refused in the welcome's sample (MainWindow.Sample), which has no server.
    private void Backup_Click(object sender, RoutedEventArgs args) { if (!Owner.RefusedInSample("backup")) Owner.Backup_Click(sender, args); }
    private void BubbleColours_Click(object sender, RoutedEventArgs args) => Owner.BubbleColours_Click(sender,args);
    private void ClearSavedDrafts_Click(object sender, RoutedEventArgs e) => Owner.ClearSavedDrafts_Click(sender,e);
    private void CloseSettings_Click(object sender, RoutedEventArgs e) => Owner.CloseSettings_Click(sender,e);
    private void DiagnosticLogs_Click(object sender, RoutedEventArgs e) => Owner.DiagnosticLogs_Click(sender,e);
    private void ExportLogs_Click(object sender, RoutedEventArgs e) => Owner.ExportLogs_Click(sender,e);
    private void ConnectionHealth_Click(object sender, RoutedEventArgs e) => Owner.ConnectionHealth_Click(sender,e);
    private void KeepInTrayToggle_Toggled(object sender, RoutedEventArgs args) => Owner.KeepInTrayToggle_Toggled(sender,args);
    private void LinkPreviewToggle_Toggled(object sender, RoutedEventArgs args) => Owner.LinkPreviewToggle_Toggled(sender,args);
    private void MinimizeToTrayToggle_Toggled(object sender, RoutedEventArgs args) => Owner.MinimizeToTrayToggle_Toggled(sender,args);
    private void NotificationToggle_Toggled(object sender, RoutedEventArgs args) => Owner.NotificationToggle_Toggled(sender,args);
    private void ReceiptsAsTextToggle_Toggled(object sender, RoutedEventArgs args) => Owner.ReceiptsAsTextToggle_Toggled(sender,args);
    private void UndoSendBox_SelectionChanged(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs args) => Owner.UndoSendBox_SelectionChanged(sender,args);
    private void TextingServiceBox_SelectionChanged(object sender, SelectionChangedEventArgs args) => Owner.TextingServiceBox_SelectionChanged(sender, args);
    private void ResetGoogleData_Click(object sender, RoutedEventArgs e) { if (!Owner.RefusedInSample("reset_google")) Owner.ResetGoogleData_Click(sender,e); }
    private void RecordDiagnostics_Toggled(object sender, RoutedEventArgs e) => Owner.RecordDiagnostics_Toggled(sender,e);
    private void GiphyKey_Click(object sender, RoutedEventArgs args) => Owner.GiphyKey_Click(sender,args);
    private void ServiceBadgeToggle_Toggled(object sender, RoutedEventArgs args) => Owner.ServiceBadgeToggle_Toggled(sender,args);
    private void FreezePinnedToggle_Toggled(object sender, RoutedEventArgs args) => Owner.FreezePinnedToggle_Toggled(sender,args);
    private void DarkBackgroundBox_SelectionChanged(object sender, SelectionChangedEventArgs args) => Owner.DarkBackgroundBox_SelectionChanged(sender, args);
    private void AppThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs args) => Owner.AppThemeBox_SelectionChanged(sender, args);
    private void ThemeRestart_Click(object sender, RoutedEventArgs args) => Owner.ThemeRestart_Click(sender, args);
    private void JumpListPhotosToggle_Toggled(object sender, RoutedEventArgs args) => Owner.JumpListPhotosToggle_Toggled(sender, args);
    private void Storage_Click(object sender, RoutedEventArgs e) => Owner.Storage_Click(sender, e);
    private void ServerStorage_Click(object sender, RoutedEventArgs e) => Owner.ServerStorage_Click(sender, e);
    private void TestNotification_Click(object sender, RoutedEventArgs e) => Owner.TestNotification_Click(sender,e);
    private void ResumeNotifications_Click(object sender, RoutedEventArgs e) => Owner.ResumeNotifications_Click(sender, e);
    private void NotificationOptions_Click(object sender, RoutedEventArgs e) => Owner.NotificationOptions_Click(sender, e);
    private void PrivateReading_Click(object sender, RoutedEventArgs e) => Owner.PrivateReading_Click(sender, e);
    private void StartWithWindowsToggle_Toggled(object sender, RoutedEventArgs e) => Owner.StartWithWindowsToggle_Toggled(sender, e);
    private void OpenStartupApps_Click(object sender, RoutedEventArgs e) => Owner.OpenStartupApps_Click(sender, e);
    private void ShowShortcutBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => Owner.ShowShortcutBox_SelectionChanged(sender, e);
    private void HelpGuide_Click(object sender, RoutedEventArgs e) => Owner.OpenHelp(null, "settings");
    private void SourceCode_Click(object sender, RoutedEventArgs e) => Owner.SourceCode_Click(sender, e);
    private void Support_Click(object sender, RoutedEventArgs e) => Owner.Support_Click(sender, e);
    private void RestartToUpdate_Click(object sender, RoutedEventArgs e) => Owner.RestartToUpdate_Click(sender, e);
    private void TakeTour_Click(object sender, RoutedEventArgs e) { Owner.ShowSettings(false); Owner.StartTour("settings"); }
}
