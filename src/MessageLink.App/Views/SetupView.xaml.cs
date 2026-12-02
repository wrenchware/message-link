using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.App.Services;
using MessageLink.App.Services.Move;
using MessageLink.App.Services.Tailnet;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace MessageLink.App.Views;

// The setup pages' content (MainWindow.Setup lays it over the window). Look and Notifications write each choice through ISetupWrites as it
// is made, as Settings does, and are drawn from what is actually set (Refresh); the startup switch is only a selection until Done.
public sealed partial class SetupView : UserControl
{
    private static readonly string[] Titles = ["Choose how it looks", "Set up notifications", ServerWords.AnywhereTitle, "Start with Windows", "Support Message Link"];
    // Settings' Sound list without a file of the person's own, which needs its file picker and stays there.
    private static readonly (NotificationSound Sound, string Label)[] Sounds =
        [.. NotificationOptionsView.Sounds.Where(entry => entry.Sound != NotificationSound.Custom)];
    // The sample notification's made-up sender, as the sample inbox has her.
    private const string SampleSender = "Maya Chen";
    // One line, as "New message" is, so the sample keeps its height whatever is chosen.
    private const string SampleMessage = "Running 10 minutes late!";

    private readonly ISetupWrites writes;
    private readonly Func<SetupChoices> read;
    private readonly string themeAtStart;
    private readonly StackPanel[] pages;
    private bool refreshing;

    /// <summary>A theme was picked: the window shows it while the pages are open.</summary>
    internal event Action<string>? ThemePicked;
    /// <summary>"done" from the last step's Done, "skipped" from Skip or Esc.</summary>
    internal event Action<string>? Finished;
    /// <summary>The support step's Support on Ko-fi: the window opens the page, as Settings' About does.</summary>
    internal event Action? SupportPressed;

    internal int Page { get; private set; }
    internal int PageCount => pages.Length;
    internal string Title => Titles[Array.IndexOf(AllPages, pages[Page])];
    private StackPanel[] AllPages => [LookPage, NotificationsPage, AnywherePage, StartupPage, SupportPage];
    // Each step's picture, in AllPages' order.
    private FrameworkElement[] Pictures => [LookPicture, NotificationsPicture, AnywherePicture, StartupPicture, SupportPicture];
    internal bool HasStartupStep => pages.Contains(StartupPage);
    /// <summary>The startup switch as left: on unless it was turned off.</summary>
    internal bool StartChosen => StartToggle.IsOn;

    /// <summary>The Tailscale step's state and actions, when it has one (<see cref="TailnetCard.SetupStepOffered"/>).</summary>
    private readonly TailnetScreenActions? tailnet;
    internal bool HasAnywhereStep => tailnet is not null;

    internal SetupView(ISetupWrites writes, Func<SetupChoices> read, bool startupStep, string themeAtStart, TailnetScreenActions? tailnet = null)
    {
        this.writes = writes;
        this.read = read;
        this.themeAtStart = themeAtStart;
        this.tailnet = tailnet;
        InitializeComponent();
        // The Tailscale step before the startup one, which only Done writes; the support step always last, asking
        // nothing and changing nothing.
        pages = [LookPage, NotificationsPage, .. tailnet is null ? Array.Empty<StackPanel>() : [AnywherePage], .. startupStep ? [StartupPage] : Array.Empty<StackPanel>(), SupportPage];
        ShowTailnet();
        foreach (var (_, label) in Sounds) SoundBox.Items.Add(label);
        LightPicture.Child = ThemePicture(dark: false);
        DarkPicture.Child = ThemePicture(dark: true);
        SystemPicture.Child = SplitPicture();
        // One picture for every made-up photo: a brush on a step hidden as the pages open never loads its own.
        LookPhotoBrush.ImageSource = SamplePhotoBrush.ImageSource = StartupPhotoBrush.ImageSource =
            new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/SetupSamplePhoto.jpg")) { DecodePixelWidth = 144 };
        // Opens on, as recommended; written only by Done.
        StartToggle.IsOn = SetupChoices.RecommendedStart(read().StartWithWindows) ?? true;
        // The pictures are decoration: nothing in them reaches a screen reader, which hears the choices instead.
        HideFromAutomation(Picture);
        // Keyboard focus stays on the pages, as it would in a dialog; Esc is Skip. Past the startup step it is Done instead: the
        // switch there was seen and passed with Next, and Esc on Support Message Link, waving the donation away, must not drop it.
        TabFocusNavigation = KeyboardNavigationMode.Cycle;
        KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Escape) { args.Handled = true; Finished?.Invoke(PastStartupStep ? "done" : "skipped"); } };
        Refresh();
        ShowPage(0);
        // Placed once it is in the window, outside a layout pass, where Arrange can lay the steps out to measure them.
        Loaded += (_, _) => { loaded = true; Arrange(); };
    }

    private bool loaded;
    private bool arrangeQueued;

    internal void FocusFirst() => NextButton.Focus(FocusState.Programmatic);

    // Said to a screen reader as Next or Back changes the page, with how many there are.
    internal void AnnouncePage()
    {
        var peer = FrameworkElementAutomationPeer.FromElement(this) ?? FrameworkElementAutomationPeer.CreatePeerForElement(this);
        peer?.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent,
            $"{Title}, step {Page + 1} of {PageCount}", "SetupPage");
    }

    internal void ShowPage(int page)
    {
        Page = Math.Clamp(page, 0, pages.Length - 1);
        var all = AllPages;
        var pictures = Pictures;
        for (var i = 0; i < all.Length; i++)
        {
            all[i].Visibility = all[i] == pages[Page] ? Visibility.Visible : Visibility.Collapsed;
            pictures[i].Visibility = all[i].Visibility;
        }
        TitleText.Text = Title;
        StepText.Text = $"Step {Page + 1} of {PageCount}";
        BackButton.Visibility = Page == 0 ? Visibility.Collapsed : Visibility.Visible;
        NextButton.Content = Last ? "Done" : "Next";
        // No Skip setup from the startup step on: its switch shows on, and skipping would leave it off. Esc still leaves without saving it.
        SkipButton.Visibility = Last || pages[Page] == StartupPage ? Visibility.Collapsed : Visibility.Visible;
        ShowRestartNote();
        Scroller.ChangeView(null, 0, null, true);
        Arrange();
    }

    // Every control from what is set now.
    internal void Refresh()
    {
        var choices = read();
        refreshing = true;
        try
        {
            LightCard.IsChecked = choices.Theme == "light";
            DarkCard.IsChecked = choices.Theme == "dark";
            SystemCard.IsChecked = choices.Theme is not ("light" or "dark");
            ServiceIconsToggle.IsOn = choices.ServiceIcons;
            ShowBadges(choices.ServiceIcons);
            NotificationsToggle.IsOn = choices.Notifications;
            detail = choices.Detail;
            photoOn = choices.SenderPhoto;
            wantContent = detail != NotificationDetail.SenderOnly;
            SoundBox.SelectedIndex = choices.Sound is { } sound ? Array.FindIndex(Sounds, entry => entry.Sound == sound) : -1;
            Enable();
        }
        finally { refreshing = false; }
    }

    // What notifications show, as set: Settings' detail (name and message, name only, nothing) and the sender's photo. The three
    // checkboxes are drawn from these; the message box remembers its choice while the name is off.
    private NotificationDetail detail = NotificationDetail.SenderAndMessage;
    private bool photoOn;
    private bool wantContent = true;

    // As in Settings: with notifications off, nothing about them can be chosen; the message and the photo only with the name (there is no
    // message without a sender, and Windows shows no photo without one); No sound has nothing to play. The sample follows every choice.
    private void Enable()
    {
        var on = NotificationsToggle.IsOn;
        var name = detail != NotificationDetail.None;
        NameCheck.IsChecked = name;
        ContentCheck.IsChecked = detail == NotificationDetail.SenderAndMessage;
        PhotoCheck.IsChecked = name && photoOn;
        NameCheck.IsEnabled = SoundBox.IsEnabled = on;
        ContentCheck.IsEnabled = PhotoCheck.IsEnabled = on && name;
        // A row's words fade with its control, as Settings' do.
        SoundLabel.Opacity = on ? 1 : 0.45;
        PlayButton.IsEnabled = on && SoundBox.SelectedIndex >= 0 && Sounds[SoundBox.SelectedIndex].Sound != NotificationSound.None;
        var (title, text) = NotificationOptions.Shape(SampleSender, SampleMessage, detail);
        SampleTitle.Text = title;
        SampleText.Text = text;
        var photo = photoOn && name;
        SamplePhoto.Visibility = photo ? Visibility.Visible : Visibility.Collapsed;
        SampleLogo.Visibility = photo ? Visibility.Collapsed : Visibility.Visible;
        Sample.Opacity = on ? 1 : 0.4;
    }

    private void ThemeCard_Checked(object sender, RoutedEventArgs args)
    {
        if (refreshing || sender is not RadioButton { Tag: string theme }) return;
        writes.Theme(theme);
        ThemePicked?.Invoke(theme);
        ShowRestartNote();
    }

    private bool Last => Page == pages.Length - 1;
    private bool PastStartupStep => HasStartupStep && Page > Array.IndexOf(pages, StartupPage);

    // ---- Reach your server from anywhere: this PC's Tailscale, as the Server screen's card reads it ----

    private AnywhereStep? shownStep;

    /// <summary>The Tailscale step drawn from where this PC's Tailscale stands now; MainWindow calls it again as that changes.</summary>
    internal void ShowTailnet()
    {
        if (tailnet is null) return;
        var card = tailnet.Read();
        var step = card.SetupStep;
        // A status that changed nothing the step shows (the path, the finder) leaves it alone, so focus and the button pressed stay put.
        if (step == shownStep && step is not (AnywhereStep.KeepSignedIn or AnywhereStep.Lock)) return;
        shownStep = step;
        var page = AnywherePage;
        page.Children.Clear();
        switch (step)
        {
            case AnywhereStep.SignIn:
                page.Children.Add(Paragraph(ServerWords.AnywhereIntro));
                page.Children.Add(Paragraph(ServerWords.AnywhereSignInNote));
                page.Children.Add(StepButton(ServerWords.TailscaleSignIn, tailnet.SignIn, browser: true));
                break;
            case AnywhereStep.Starting:
                var waiting = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                waiting.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16 });
                waiting.Children.Add(Paragraph(ServerWords.TailscaleStarting));
                page.Children.Add(waiting);
                break;
            case AnywhereStep.FinishSignIn when card.Status?.SignInPage is { } signIn:
                page.Children.Add(Paragraph(ServerWords.TailscaleFinishSignIn));
                page.Children.Add(Link(ServerWords.TailscaleOpenSignIn, () => tailnet.Open(signIn)));
                break;
            case AnywhereStep.Approve:
                page.Children.Add(Paragraph(ServerWords.TailscaleApprove));
                page.Children.Add(Link(ServerWords.TailscaleOpenAdmin, () => tailnet.Open(new Uri(ServerWords.TailscaleAdminConsole))));
                break;
            case AnywhereStep.Lock:
                page.Children.Add(Paragraph(ServerWords.TailscaleLock));
                if (card.LockCommand is { } command)
                {
                    page.Children.Add(new TextBlock { Text = command, FontFamily = new FontFamily("Consolas"), IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap });
                    var copy = new Button { Content = ServerWords.TailscaleCopy };
                    copy.Click += (_, _) => { if (tailnet.Copy(command)) copy.Content = ServerWords.TailscaleCopied; };
                    page.Children.Add(copy);
                }
                break;
            case AnywhereStep.CouldNotStart:
                page.Children.Add(Paragraph(ServerWords.TailscaleCouldNotStart));
                break;
            case AnywhereStep.KeepSignedIn when card.MachinePage is { } machine:
                page.Children.Add(new TextBlock { Text = ServerWords.AnywhereKeepSignedIn, Style = ThemeResources.Style("BodyStrongTextBlockStyle") });
                page.Children.Add(Paragraph(card.StaySignedIn(System.Globalization.CultureInfo.CurrentCulture) ?? ""));
                // Where to click is the picture beside it, so the words name the console's own menu items and nothing here looks like them.
                page.Children.Add(Paragraph(ServerWords.TailscaleExpiryHint));
                page.Children.Add(StepButton(ServerWords.TailscaleOpenMachine, () => tailnet.Open(machine), browser: true));
                break;
            default:
                var done = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                done.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 16, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = ThemeResources.Brush("SystemFillColorSuccessBrush") });
                var words = Paragraph(step == AnywhereStep.Done ? ServerWords.AnywhereDone : ServerWords.AnywhereSignedIn);
                words.VerticalAlignment = VerticalAlignment.Center;
                done.Children.Add(words);
                page.Children.Add(done);
                break;
        }
        // The console's menu once there is a machine page to open; before that, what Tailscale connects.
        var console = step is AnywhereStep.KeepSignedIn or AnywhereStep.SignedIn or AnywhereStep.Done;
        ExpiryPicture.Visibility = console ? Visibility.Visible : Visibility.Collapsed;
        AnywhereMap.Visibility = console ? Visibility.Collapsed : Visibility.Visible;
        if (loaded) Arrange();
    }

    private TextBlock Paragraph(string text) => new() { Text = text, Style = (Style)Resources["SetupParagraph"] };

    // One that opens a page in the browser wears the icon Windows Settings puts on its own links out.
    private static Button StepButton(string text, Action act, bool browser = false)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left };
        if (browser)
        {
            var both = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            both.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            both.Children.Add(new FontIcon { Glyph = "\uE8A7", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            button.Content = both;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        }
        button.Click += (_, _) => act();
        return button;
    }

    private static HyperlinkButton Link(string text, Action act)
    {
        var link = new HyperlinkButton { Content = text, Padding = new Thickness(0) };
        link.Click += (_, _) => act();
        return link;
    }

    // Beside Done, when the theme picked is not the one this run started with: Done then starts Message Link again
    // (SetupChoices.RestartsForTheme), which should not come as a surprise.
    private void ShowRestartNote() =>
        RestartNote.Visibility = Last && SetupChoices.RestartsForTheme(read().Theme, themeAtStart) ? Visibility.Visible : Visibility.Collapsed;

    private void ServiceIconsToggle_Toggled(object sender, RoutedEventArgs args)
    {
        ShowBadges(ServiceIconsToggle.IsOn);
        if (!refreshing) writes.ServiceIcons(ServiceIconsToggle.IsOn);
    }

    private void ShowBadges(bool on)
    {
        foreach (var badge in new[] { BadgeGoogleMessages, BadgeMessenger, BadgeGoogleVoice, BadgeInstagram })
            badge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    // The picture follows the switch: Message Link in the tray and a message arriving with it on, neither with it off.
    private void StartToggle_Toggled(object sender, RoutedEventArgs args) =>
        StartupTrayIcon.Visibility = StartupToast.Visibility = StartToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

    private void NotificationsToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (refreshing) return;
        writes.Notifications(NotificationsToggle.IsOn);
        Enable();
    }

    // Click, not Checked: only the person's own clicks write, never Enable drawing the boxes.
    private void NameCheck_Click(object sender, RoutedEventArgs args) =>
        SetDetail(NameCheck.IsChecked == true ? wantContent ? NotificationDetail.SenderAndMessage : NotificationDetail.SenderOnly : NotificationDetail.None);

    private void ContentCheck_Click(object sender, RoutedEventArgs args)
    {
        wantContent = ContentCheck.IsChecked == true;
        SetDetail(wantContent ? NotificationDetail.SenderAndMessage : NotificationDetail.SenderOnly);
    }

    private void SetDetail(NotificationDetail chosen)
    {
        detail = chosen;
        writes.Detail(chosen);
        Enable();
    }

    private void PhotoCheck_Click(object sender, RoutedEventArgs args)
    {
        photoOn = PhotoCheck.IsChecked == true;
        writes.SenderPhoto(photoOn);
        Enable();
    }

    // A sound plays as it is chosen, as in Settings.
    private void SoundBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (refreshing || SoundBox.SelectedIndex < 0) return;
        var sound = Sounds[SoundBox.SelectedIndex].Sound;
        writes.Sound(sound);
        Enable();
        NotificationSoundPlayer.Preview(sound, null);
    }

    private void PlayButton_Click(object sender, RoutedEventArgs args)
    {
        if (SoundBox.SelectedIndex >= 0) NotificationSoundPlayer.Preview(Sounds[SoundBox.SelectedIndex].Sound, null);
    }

    private Windows.Foundation.Size viewport;

    private void Scroller_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        viewport = args.NewSize;
        // Raised inside a layout pass, where the layout Arrange asks for would not run: just after it instead.
        if (!loaded || arrangeQueued) return;
        arrangeQueued = true;
        DispatcherQueue.TryEnqueue(() => { arrangeQueued = false; Arrange(); });
    }

    // The block: at most BlockWidth wide, the picture beside the choices from Wide up and on top of them, shorter, below it. Its steps are
    // as tall as the tallest so the buttons stay put, and it is centered in the window (half the title bar's height higher, so it sits in
    // the middle of the whole window). Taller than the window, it starts at the top and scrolls.
    private const double BlockWidth = 960, Wide = 780, NarrowPicture = 200;

    private void Arrange()
    {
        if (!loaded) return;
        if (viewport.Width <= 0) viewport = new Windows.Foundation.Size(Scroller.ActualWidth, Scroller.ActualHeight);
        if (viewport.Width <= 0) return;
        var wide = viewport.Width >= Wide;
        Block.Width = Math.Min(BlockWidth, viewport.Width);
        PictureColumn.Width = new GridLength(wide ? 5 : 1, GridUnitType.Star);
        ChoicesColumn.Width = wide ? new GridLength(6, GridUnitType.Star) : new GridLength(0);
        Block.ColumnSpacing = wide ? 32 : 0;
        Block.RowSpacing = wide ? 0 : 20;
        Grid.SetRowSpan(Picture, wide ? 2 : 1);
        Picture.Height = wide ? double.NaN : NarrowPicture;
        Picture.MinHeight = wide ? 400 : 0;
        Grid.SetColumn(Choices, wide ? 1 : 0);
        Grid.SetRow(Choices, wide ? 0 : 1);
        Grid.SetRowSpan(Choices, wide ? 2 : 1);
        // Every step laid out for a moment, in one pass before anything is drawn: a step measured while hidden has no templates yet, and
        // comes out shorter than it is.
        var shown = pages.Select(page => page.Visibility).ToArray();
        PagesHost.MinHeight = 0;
        foreach (var page in pages) page.Visibility = Visibility.Visible;
        Block.UpdateLayout();
        PagesHost.MinHeight = pages.Max(page => page.ActualHeight);
        for (var i = 0; i < pages.Length; i++) pages[i].Visibility = shown[i];
        Block.UpdateLayout();
        var top = Math.Max(0, (viewport.Height - Block.ActualHeight) / 2 - 24);
        Block.Margin = new Thickness(Math.Max(0, (viewport.Width - Block.Width) / 2), top, 0, 0);
    }

    private void Back_Click(object sender, RoutedEventArgs args) => Move(Page - 1);

    private void Next_Click(object sender, RoutedEventArgs args)
    {
        if (Page == pages.Length - 1) Finished?.Invoke("done");
        else Move(Page + 1);
    }

    private void Skip_Click(object sender, RoutedEventArgs args) => Finished?.Invoke("skipped");

    private void SupportButton_Click(object sender, RoutedEventArgs args) => SupportPressed?.Invoke();

    private void Move(int page)
    {
        ShowPage(page);
        // Focus stays on the button pressed, or moves to Next when Back went away, so nothing else would tell a screen reader.
        if (Page == 0) NextButton.Focus(FocusState.Programmatic);
        AnnouncePage();
    }

    // Arrows move between a group's picture cards and choose, as they do between Windows' own radio buttons.
    private void CardGroup_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        var step = args.Key switch
        {
            Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Up => -1,
            Windows.System.VirtualKey.Right or Windows.System.VirtualKey.Down => 1,
            _ => 0,
        };
        if (step == 0 || sender is not Panel group) return;
        var cards = group.Children.OfType<RadioButton>().ToList();
        var at = cards.FindIndex(card => card.FocusState != FocusState.Unfocused);
        if (at < 0) return;
        var next = Math.Clamp(at + step, 0, cards.Count - 1);
        args.Handled = true;
        if (next == at) return;
        cards[next].IsChecked = true;
        cards[next].Focus(FocusState.Keyboard);
    }

    // Every element of a picture out of the accessibility tree: Raw on the picture alone still leaves its words to a screen reader.
    private static void HideFromAutomation(DependencyObject element)
    {
        if (element is UIElement each) Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(each, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        IEnumerable<DependencyObject> children = element switch
        {
            Panel panel => panel.Children,
            Border { Child: { } child } => [child],
            Viewbox { Child: { } child } => [child],
            _ => [],
        };
        foreach (var child in children) HideFromAutomation(child);
    }

    // ---- The theme cards' pictures: a small Message Link window in each theme's own surfaces ----

    private static FrameworkElement ThemePicture(bool dark) => new Viewbox { Child = MiniWindow(dark), Stretch = Stretch.Uniform };

    // Same as Windows: light on the left, dark on the right, as Windows Settings draws its own.
    private static FrameworkElement SplitPicture()
    {
        var both = new Grid { Width = 120, Height = 76 };
        both.Children.Add(MiniWindow(dark: false));
        var right = MiniWindow(dark: true);
        right.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(60, 0, 60, 76) };
        both.Children.Add(right);
        return new Viewbox { Child = both, Stretch = Stretch.Uniform };
    }

    private static Grid MiniWindow(bool dark)
    {
        var accent = new UISettings().GetColorValue(UIColorType.Accent);
        Color shell, history, incoming, line;
        if (dark)
        {
            var set = ThemeSurfaces.Current;
            shell = Color.FromArgb(255, set.Shell.R, set.Shell.G, set.Shell.B);
            history = Color.FromArgb(255, set.History.R, set.History.G, set.History.B);
            incoming = Color.FromArgb(255, set.Incoming.R, set.Incoming.G, set.Incoming.B);
            line = Color.FromArgb(255, 0x5A, 0x5A, 0x5A);
        }
        else
        {
            shell = Color.FromArgb(255, 0xF5, 0xF5, 0xF5);
            history = Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
            incoming = Color.FromArgb(255, 0xEC, 0xEC, 0xEC);
            line = Color.FromArgb(255, 0xC8, 0xC8, 0xC8);
        }
        var window = new Grid
        {
            Width = 120, Height = 76, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(shell),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)), BorderThickness = new Thickness(1),
        };
        var canvas = new Canvas();
        // The conversation list: three rows, each a photo and a name.
        for (var row = 0; row < 3; row++)
        {
            canvas.Children.Add(Place(new Ellipse(), 6, 10 + row * 18, 9, 9, line));
            canvas.Children.Add(Place(new Rectangle { RadiusX = 1.5, RadiusY = 1.5 }, 18, 13 + row * 18, 16, 3, line));
        }
        // The conversation: its panel, two incoming bubbles and one sent in the accent color, and the composer.
        canvas.Children.Add(Place(new Rectangle { RadiusX = 4, RadiusY = 4 }, 40, 4, 76, 66, history));
        canvas.Children.Add(Place(new Rectangle { RadiusX = 4, RadiusY = 4 }, 46, 12, 34, 9, incoming));
        canvas.Children.Add(Place(new Rectangle { RadiusX = 4, RadiusY = 4 }, 72, 26, 38, 9, accent));
        canvas.Children.Add(Place(new Rectangle { RadiusX = 4, RadiusY = 4 }, 46, 40, 26, 9, incoming));
        canvas.Children.Add(Place(new Rectangle { RadiusX = 3.5, RadiusY = 3.5, StrokeThickness = 1, Stroke = new SolidColorBrush(line) }, 46, 56, 64, 8, history));
        window.Children.Add(canvas);
        return window;
    }

    private static Shape Place(Shape shape, double left, double top, double width, double height, Color fill)
    {
        shape.Width = width;
        shape.Height = height;
        shape.Fill = new SolidColorBrush(fill);
        Canvas.SetLeft(shape, left);
        Canvas.SetTop(shape, top);
        return shape;
    }
}
