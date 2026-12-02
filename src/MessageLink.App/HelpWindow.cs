using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Presentation.Help;
using Windows.System;

namespace MessageLink.App;

// The Message Link guide in a window of its own: the contents and a search box on the left, one chapter at a time on the
// right, drawn natively from the guide shipped inside the app (HelpGuide). Opened with F1, from More options, the
// command palette, Settings → About, the tour and the console's /guide. One at a time: opening it again brings the same
// window forward at the asked-for topic. It reads nothing but the guide and changes nothing.
internal sealed partial class HelpWindow : Window
{
    private const double WideWidth = 760;
    private readonly HelpGuide guide;
    private readonly Action<string> log;
    private readonly Action? startTour;
    private readonly Grid root = new();
    private readonly SplitView split = new() { PaneBackground = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly TextBox search = new() { PlaceholderText = "Search the guide", Margin = new Thickness(12, 8, 12, 8) };
    private readonly ListView contents = new() { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = false };
    private readonly ScrollViewer scroller = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly StackPanel page = new() { Spacing = 10, MaxWidth = 780, Padding = new Thickness(36, 20, 36, 48), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button contentsToggle;
    private readonly TitleBar titleBar = new() { Title = "Message Link Help", Height = 40 };
    private readonly Stack<(HelpChapter Chapter, string? Section)> back = new();
    private HelpRenderer renderer;
    private HelpChapter? shown;
    private string? shownSection;
    private bool closed, filling;

    internal bool IsClosed => closed;
    internal HelpChapter? Shown => shown;
    internal string PageText => string.Join("\n", page.Children.OfType<FrameworkElement>().Select(TextOf));
    internal int ResultCount => contents.Items.Count;

    internal HelpWindow(HelpGuide guide, Action<string> log, Action? startTour, string? topic = null)
    {
        this.guide = guide; this.log = log; this.startTour = startTour;
        renderer = new HelpRenderer(Navigate);
        Title = "Message Link Help";
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
        if (Path.Combine(assets, "AppIcon.ico") is var icon && File.Exists(icon)) AppWindow.SetIcon(icon);
        if (Path.Combine(assets, "AppIcon.png") is var picture && File.Exists(picture))
            titleBar.IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(picture)) };

        contentsToggle = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 14 }, Width = 36, Height = 32, Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed, Margin = new Thickness(8, 0, 0, 0),
        };
        ToolTipService.SetToolTip(contentsToggle, "Contents");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(contentsToggle, "Contents");
        contentsToggle.Click += (_, _) => split.IsPaneOpen = !split.IsPaneOpen;
        titleBar.LeftHeader = contentsToggle;

        var pane = new Grid();
        pane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        pane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        pane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, "Search the guide");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(contents, "Contents");
        pane.Children.Add(search);
        Grid.SetRow(contents, 1);
        pane.Children.Add(contents);
        var tour = new HyperlinkButton { Content = "Take a tour", Margin = new Thickness(12, 4, 12, 12), Visibility = startTour is null ? Visibility.Collapsed : Visibility.Visible };
        tour.Click += (_, _) => { log("help tour from=help"); startTour?.Invoke(); };
        Grid.SetRow(tour, 2);
        pane.Children.Add(tour);
        split.Pane = pane;
        split.OpenPaneLength = 300;
        split.DisplayMode = SplitViewDisplayMode.Inline;
        split.IsPaneOpen = true;
        scroller.Content = page;
        split.Content = new Border { Child = scroller, BorderBrush = HelpRenderer.Divider, BorderThickness = new Thickness(1, 0, 0, 0) };

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(titleBar);
        Grid.SetRow(split, 1);
        root.Children.Add(split);
        Content = root;
        SetTitleBar(titleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;

        search.TextChanged += (_, _) => FillContents();
        search.KeyDown += Search_KeyDown;
        contents.SelectionChanged += Contents_SelectionChanged;
        root.SizeChanged += (_, args) => Fit(args.NewSize.Width);
        void Key(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) => { args.Handled = true; action(); };
            root.KeyboardAccelerators.Add(accelerator);
        }
        Key(VirtualKey.F, VirtualKeyModifiers.Control, FocusSearch);
        Key(VirtualKey.E, VirtualKeyModifiers.Control, FocusSearch);
        Key(VirtualKey.W, VirtualKeyModifiers.Control, Close);
        Key(VirtualKey.Left, VirtualKeyModifiers.Menu, GoBack);
        Key(VirtualKey.F1, VirtualKeyModifiers.None, FocusSearch);
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        root.Loaded += (_, _) => MatchCaptionButtons();
        root.ActualThemeChanged += (_, _) => DispatcherQueue.TryEnqueue(MatchCaptionButtons);
        ThemeSurfaces.Changed += MatchCaptionButtons;
        Closed += (_, _) => { closed = true; ThemeSurfaces.Changed -= MatchCaptionButtons; };
        Place();
        FillContents();
        // Opened at a topic, it starts on that topic's chapter, so the chapter comes with the window instead of rising in
        // it over a first chapter never seen; Open then goes on to the section.
        Show(guide.Resolve(topic)?.Chapter ?? guide.Chapters[0], null, remember: false);
    }

    /// <summary>For the probe: the search box filled in, as if typed.</summary>
    internal void SearchFor(string words) { search.Text = words; FillContents(); }

    // ---- Opening ----

    // About two thirds of the work area, centred on the screen the main window is on.
    private void Place()
    {
        // The display's scale, not XamlRoot's: the window isn't shown yet, so it has no XamlRoot and the size would come out at 100%.
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var scale = WindowPlacement.ScaleOf(area);
        var work = WindowPlacement.Of(area.WorkArea);
        var (width, height) = WindowFit.Clamp(WindowFit.Physical(1060, scale), WindowFit.Physical(760, scale), (int)(380 * scale), (int)(320 * scale), work);
        var rect = WindowFit.Center(work, width, height);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(rect.X, rect.Y, rect.Width, rect.Height));
    }

    /// <summary>Brings the window forward at a topic (an id, a title or words to search); the start when null.</summary>
    internal void Open(string? topic)
    {
        if (closed) return;
        if (!string.IsNullOrWhiteSpace(topic))
        {
            if (guide.Resolve(topic) is { } found) Show(found.Chapter, found.SectionId);
            else { search.Text = topic; FillContents(); }
        }
        WindowActivation.BringToFront(this);
        if (string.IsNullOrWhiteSpace(topic)) FocusSearch();
    }

    private void Fit(double width)
    {
        var wide = width >= WideWidth;
        split.DisplayMode = wide ? SplitViewDisplayMode.Inline : SplitViewDisplayMode.Overlay;
        split.IsPaneOpen = wide;
        contentsToggle.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
        page.Padding = wide ? new Thickness(36, 20, 36, 48) : new Thickness(18, 12, 18, 40);
    }

    private void FocusSearch()
    {
        if (split.DisplayMode == SplitViewDisplayMode.Overlay) split.IsPaneOpen = true;
        search.Focus(FocusState.Keyboard);
        search.SelectAll();
    }

    // The window buttons in the title bar's icon color, as the main and conversation windows have them (CaptionButtons):
    // left to Windows, they draw dark on the dark theme's surface. High contrast keeps Windows' own colors.
    private void MatchCaptionButtons()
    {
        if (closed || new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return;
        var theme = ThemeResources.Theme(dark: root.ActualTheme != ElementTheme.Light);
        CaptionButtons.Match(AppWindow, theme["ChromeIconBrush"] as Brush, theme["ShellSurfaceBrush"] as Brush);
    }

    // ---- Contents and search ----

    private sealed record Entry(HelpChapter Chapter, string? Section, string Title, string? Detail, int Level);

    private void FillContents()
    {
        filling = true;
        contents.Items.Clear();
        var query = search.Text.Trim();
        if (query.Length == 0)
        {
            foreach (var chapter in guide.Chapters)
            {
                contents.Items.Add(Item(new Entry(chapter, null, $"{chapter.Number}. {chapter.Title}", null, 0)));
                // A chapter's sections are listed under it while it is the one shown.
                if (ReferenceEquals(chapter, shown))
                    foreach (var (id, title) in chapter.Sections) contents.Items.Add(Item(new Entry(chapter, id, title, null, 1)));
            }
            var at = contents.Items.OfType<ListViewItem>().ToList().FindIndex(item => item.Tag is Entry e && ReferenceEquals(e.Chapter, shown) && e.Section == shownSection);
            if (at < 0) at = contents.Items.OfType<ListViewItem>().ToList().FindIndex(item => item.Tag is Entry { Level: 0 } e && ReferenceEquals(e.Chapter, shown));
            if (at >= 0) contents.SelectedIndex = at;
        }
        else
        {
            var results = guide.Search(query);
            if (results.Count == 0)
                contents.Items.Add(new ListViewItem { Content = new TextBlock { Text = $"Nothing in the guide matches “{query}”.", TextWrapping = TextWrapping.Wrap, Opacity = .68 }, IsEnabled = false });
            foreach (var result in results)
                contents.Items.Add(Item(new Entry(result.Chapter, result.SectionId, result.Title, result.Chapter.Title + " · " + result.Snippet, 0)));
            log($"help search words={query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length} results={results.Count}");
        }
        filling = false;
    }

    private static ListViewItem Item(Entry entry)
    {
        var stack = new StackPanel { Spacing = 2, Padding = new Thickness(entry.Level == 1 ? 18 : 0, 3, 0, 3) };
        stack.Children.Add(new TextBlock
        {
            Text = entry.Title, TextWrapping = TextWrapping.Wrap, FontSize = entry.Level == 1 ? 13 : 14,
            FontWeight = entry.Level == 0 && entry.Detail is null ? FontWeights.SemiBold : FontWeights.Normal,
            Opacity = entry.Level == 1 ? .72 : 1,
        });
        if (entry.Detail is { } detail)
            stack.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, Opacity = .68 });
        stack.Tag = entry;
        var item = new ListViewItem { Content = stack, Tag = entry };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, entry.Title);
        return item;
    }

    // Choosing an entry (a click, or the arrow keys) shows it. The list holds its own ListViewItems, so a click's
    // ItemClick would hand back the item's content rather than the item: selection is what is read instead.
    private void Contents_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (filling || contents.SelectedItem is not ListViewItem { Tag: Entry entry }) return;
        Show(entry.Chapter, entry.Section);
        if (split.DisplayMode == SplitViewDisplayMode.Overlay && search.Text.Length == 0) split.IsPaneOpen = false;
    }

    // For the probe: choose the contents entry at this index, as a click does.
    internal void ChooseEntry(int index) => contents.SelectedIndex = index;
    internal int EntryIndex(string title) => contents.Items.OfType<ListViewItem>().ToList().FindIndex(i => i.Tag is Entry e && e.Title.EndsWith(title, StringComparison.Ordinal));
    internal double ScrollOffset => scroller.VerticalOffset;

    private void Search_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape && search.Text.Length > 0) { args.Handled = true; search.Text = ""; return; }
        if (args.Key == VirtualKey.Escape) { args.Handled = true; Close(); return; }
        if (args.Key == VirtualKey.Enter && contents.Items.OfType<ListViewItem>().FirstOrDefault(i => i.Tag is Entry) is { Tag: Entry first })
        {
            args.Handled = true;
            Show(first.Chapter, first.Section);
        }
        if (args.Key == VirtualKey.Down && contents.Items.Count > 0) { args.Handled = true; contents.Focus(FocusState.Keyboard); }
    }

    // ---- Pages ----

    private void Navigate(string target)
    {
        if (guide.ChapterOf(target) is { } chapter) Show(chapter, chapter.Id.Equals(target, StringComparison.OrdinalIgnoreCase) ? null : target);
    }

    private void GoBack()
    {
        if (back.Count > 0 && back.Pop() is var (chapter, section)) Show(chapter, section, remember: false);
    }

    internal void Show(HelpChapter chapter, string? section, bool remember = true)
    {
        if (closed) return;
        shownSection = section;
        if (remember && shown is not null && !ReferenceEquals(shown, chapter)) back.Push((shown, null));
        if (!ReferenceEquals(shown, chapter))
        {
            var turning = shown is not null;
            shown = chapter;
            renderer = new HelpRenderer(Navigate);
            page.Children.Clear();
            page.Children.Add(new TextBlock { Text = $"Chapter {chapter.Number}", Opacity = .68, FontSize = 13 });
            var title = new TextBlock { Text = chapter.Title, FontSize = 30, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -6, 0, 6) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
            page.Children.Add(title);
            if (chapter.Number == 1)
                foreach (var block in renderer.Blocks(guide.Intro)) page.Children.Add(block);
            foreach (var block in renderer.Blocks(chapter.Blocks)) page.Children.Add(block);
            page.Children.Add(Footer(chapter));
            // Another chapter rises into place as a Settings page does; the first one comes with the window.
            if (turning) Motion.Arrive(page, new System.Numerics.Vector2(0, 140));
            // After the choice that led here has finished: rebuilding the list inside its own selection change is not safe.
            if (search.Text.Length == 0) DispatcherQueue.TryEnqueue(() => { if (!closed && search.Text.Length == 0) FillContents(); });
            log($"help chapter number={chapter.Number}");
        }
        // To the section once it is laid out; to the top for the chapter itself.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (closed) return;
            page.UpdateLayout();
            var y = section is not null && renderer.Anchors.TryGetValue(section, out var anchor)
                ? anchor.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y - 8 : 0;
            scroller.ChangeView(null, Math.Max(0, y), null, true);
        });
    }

    // Previous and next chapter, as a book's last page offers them.
    private UIElement Footer(HelpChapter chapter)
    {
        var row = new Grid { Margin = new Thickness(0, 28, 0, 0), ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        HelpChapter? previous = chapter.Number > 1 ? guide.Chapters[chapter.Number - 2] : null;
        HelpChapter? next = chapter.Number < guide.Chapters.Count ? guide.Chapters[chapter.Number] : null;
        Button Link(HelpChapter target, string label, HorizontalAlignment align)
        {
            var content = new StackPanel { Spacing = 2 };
            content.Children.Add(new TextBlock { Text = label, FontSize = 12, Opacity = .68, HorizontalAlignment = align });
            content.Children.Add(new TextBlock { Text = target.Title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, HorizontalTextAlignment = align == HorizontalAlignment.Right ? TextAlignment.Right : TextAlignment.Left });
            var button = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = align, Padding = new Thickness(14, 10, 14, 10) };
            button.Click += (_, _) => Show(target, null);
            return button;
        }
        if (previous is not null) row.Children.Add(Link(previous, "Previous", HorizontalAlignment.Left));
        if (next is not null) { var button = Link(next, "Next", HorizontalAlignment.Right); Grid.SetColumn(button, 1); row.Children.Add(button); }
        return row;
    }

    private static string TextOf(FrameworkElement element) => element switch
    {
        TextBlock text => text.Text,
        RichTextBlock rich => string.Concat(rich.Blocks.OfType<Microsoft.UI.Xaml.Documents.Paragraph>().SelectMany(p => p.Inlines).Select(InlineText)),
        Panel panel => string.Join("\n", panel.Children.OfType<FrameworkElement>().Select(TextOf)),
        Border border when border.Child is FrameworkElement child => TextOf(child),
        _ => "",
    };

    private static string InlineText(Microsoft.UI.Xaml.Documents.Inline inline) => inline switch
    {
        Microsoft.UI.Xaml.Documents.Run run => run.Text,
        Microsoft.UI.Xaml.Documents.Span span => string.Concat(span.Inlines.Select(InlineText)),
        Microsoft.UI.Xaml.Documents.InlineUIContainer { Child: FrameworkElement child } => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(child) is { Length: > 0 } name ? name : TextOf(child),
        _ => "",
    };
}
