using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// One row of the Services section: the options key, the network whose mark it shows, and its name as the Services
// dropdown gives it ("Google Voice · <number>" for each Voice account).
internal sealed record NotificationServiceRow(string Key, string Network, string Label);

// Settings → Notifications › Sounds and privacy: which services notify and with what sound, how much a notification shows,
// and the pause. Every choice applies as it is made and nothing here changes anything on a service.
internal sealed class NotificationOptionsView : UserControl
{
    internal const string Title = "Sounds and privacy";
    internal static readonly (NotificationSound Sound, string Label)[] Sounds =
    [
        (NotificationSound.Pulse, "Pulse"), (NotificationSound.Blip, "Blip"), (NotificationSound.Beacon, "Beacon"), (NotificationSound.Glow, "Glow"), (NotificationSound.Hum, "Hum"),
        (NotificationSound.Wake, "Wake"), (NotificationSound.Acknowledge, "Acknowledge"), (NotificationSound.Signal, "Signal"), (NotificationSound.Dock, "Dock"),
        (NotificationSound.Transmission, "Transmission"), (NotificationSound.Swell, "Swell"), (NotificationSound.Descent, "Descent"), (NotificationSound.Resonance, "Resonance"),
        (NotificationSound.TextMessage, "Text message"), (NotificationSound.Mail, "Mail"),
        (NotificationSound.Reminder, "Reminder"), (NotificationSound.WindowsDefault, "Windows default"),
        (NotificationSound.Balloon, "Balloon"), (NotificationSound.Chimes, "Chimes"), (NotificationSound.Chord, "Chord"), (NotificationSound.Ding, "Ding"), (NotificationSound.Notify, "Notify"),
        (NotificationSound.Nudge, "Nudge"), (NotificationSound.Proximity, "Proximity"), (NotificationSound.Ring, "Ring"), (NotificationSound.Tada, "Tada"),
        (NotificationSound.None, "No sound"),
    ];
    internal static readonly (NotificationDetail Detail, string Label)[] Details =
    [
        (NotificationDetail.SenderAndMessage, "Sender and message"), (NotificationDetail.SenderOnly, "Sender only"), (NotificationDetail.None, "No details"),
    ];

    // One entry of a Sound list: Custom's File is the person's own file.
    private sealed record SoundChoice(NotificationSound Sound, string? File);
    private static ComboBoxItem SoundItem(string label, SoundChoice? choice) => new() { Content = label, Tag = choice };
    private static string CustomLabel(string file) => Path.GetFileNameWithoutExtension(file);

    private readonly NotificationSettings settings;
    private readonly Microsoft.UI.WindowId owner;
    private readonly IReadOnlyList<string> keptSounds;
    private readonly List<Action<string>> offerSound = [];
    private readonly TextBlock soundError = new() { Text = "That file can't be used. Choose a WAV file under 2 MB.", TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
        Foreground = ThemeResources.Brush("SystemFillColorCriticalBrush") };
    private readonly StackPanel pause = new() { Spacing = 8 };
    private const double PlayWidth = 32, SoundWidth = 170, SwitchWidth = 44, ColumnSpacing = 12;

    // The services in the order they are named everywhere else.
    private static int ServiceOrder(string network) => MessageLink.Presentation.ViewModels.ConversationMember.ServiceOrder(network);

    private static Grid ServiceColumns()
    {
        var row = new Grid { ColumnSpacing = ColumnSpacing };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(PlayWidth) });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(SoundWidth) });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(SwitchWidth) });
        return row;
    }

    private static TextBlock ColumnHeading(string text) => new() { Text = text, FontSize = 12, Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush") };

    private static Grid ColumnHeadings()
    {
        var row = ServiceColumns();
        var service = ColumnHeading("Service"); var sound = ColumnHeading("Sound"); var notify = ColumnHeading("Notify");
        Grid.SetColumn(service, 0); Grid.SetColumnSpan(service, 2); Grid.SetColumn(sound, 3); Grid.SetColumn(notify, 4);
        row.Children.Add(service); row.Children.Add(sound); row.Children.Add(notify);
        return row;
    }

    private static Grid LabelledRow(string text, FrameworkElement control)
    {
        var row = new Grid { ColumnSpacing = ColumnSpacing, MinHeight = 32 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        return row;
    }

    internal NotificationOptionsView(NotificationSettings settings, IReadOnlyList<NotificationServiceRow> services, Microsoft.UI.WindowId owner)
    {
        this.settings = settings;
        this.owner = owner;
        keptSounds = NotificationSoundPlayer.KeptFiles(settings.Options);
        AutomationProperties.SetLiveSetting(soundError, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        // One table: a service's sound and switch sit in the same two columns as the choices below them, so the right edge is one line.
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(ColumnHeadings());
        foreach (var service in services.OrderBy(row => ServiceOrder(row.Network))) content.Children.Add(ServiceRow(service));
        content.Children.Add(soundError);
        content.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6), Background = ThemeResources.Brush("DividerStrokeColorDefaultBrush") });

        var detail = new ComboBox { Width = SoundWidth + ColumnSpacing + SwitchWidth, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (_, label) in Details) detail.Items.Add(label);
        detail.SelectedIndex = Array.FindIndex(Details, entry => entry.Detail == settings.Options.Detail);
        AutomationProperties.SetName(detail, "Show in notifications");
        // Off unless turned on, and never with No details: Windows takes the picture only as a file, so a copy sits on this
        // PC while the notification does (NotificationPhotos). The why is in the tooltip rather than on the page.
        var photo = new ToggleSwitch { IsOn = settings.Options.SenderPhoto, OnContent = "", OffContent = "", MinWidth = 0, Width = SwitchWidth, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center, IsEnabled = settings.Options.Detail != NotificationDetail.None };
        AutomationProperties.SetName(photo, "Show the sender's photo");
        ToolTipService.SetToolTip(photo, "Windows shows a notification's picture only from a file, so a small copy of the photo stays on this PC until the notification is gone.");
        photo.Toggled += (_, _) => settings.SetOptions(settings.Options with { SenderPhoto = photo.IsOn });
        detail.SelectionChanged += (_, _) =>
        {
            if (detail.SelectedIndex < 0) return;
            settings.SetOptions(settings.Options with { Detail = Details[detail.SelectedIndex].Detail });
            photo.IsEnabled = settings.Options.Detail != NotificationDetail.None;
        };
        content.Children.Add(LabelledRow("Show in notifications", detail));
        content.Children.Add(LabelledRow("Show the sender's photo", photo));
        content.Children.Add(pause);
        ShowPause();
        // The tray and the end of a pause change it too while the screen is open.
        Loaded += (_, _) => settings.PauseChanged += Pause_Changed;
        Unloaded += (_, _) => settings.PauseChanged -= Pause_Changed;
        Content = content;
    }

    // What the options are as the screen closes: counts and the detail word, never a service's key.
    internal static void LogOptions(NotificationSettings settings)
    {
        var options = settings.Options;
        AppLog.Write($"notification options services_off={options.Off.Count} sounds_changed={options.Sounds.Count} detail={NotificationOptions.DetailWord(options.Detail)} sender_photo={options.SenderPhoto}");
    }

    private FrameworkElement ServiceRow(NotificationServiceRow service)
    {
        var row = ServiceColumns();
        var badge = new ServiceBadge { Network = service.Network, ShowAvatarHalo = false, Width = 20, Height = 20,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(badge, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        // A Voice account's number goes under its service's name, so a long one never crowds the sound beside it.
        var parts = service.Label.Split(" · ", 2);
        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock { Text = parts[0], TextTrimming = TextTrimming.CharacterEllipsis });
        if (parts.Length > 1) name.Children.Add(new TextBlock { Text = parts[1], FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush") });
        ToolTipService.SetToolTip(name, service.Label);
        var sound = new ComboBox { Width = SoundWidth, VerticalAlignment = VerticalAlignment.Center };
        // Windows' sounds, the person's own, then the way to add one and the way to have none.
        foreach (var (value, label) in Sounds.Where(entry => entry.Sound != NotificationSound.None)) sound.Items.Add(SoundItem(label, new(value, null)));
        foreach (var file in keptSounds) sound.Items.Add(SoundItem(CustomLabel(file), new(NotificationSound.Custom, file)));
        var chooser = SoundItem("Choose a file…", null);
        sound.Items.Add(chooser);
        sound.Items.Add(SoundItem("No sound", new(NotificationSound.None, null)));
        var current = new SoundChoice(settings.Options.SoundFor(service.Key), settings.Options.CustomSoundFor(service.Key));
        void Select(SoundChoice choice) => sound.SelectedItem = sound.Items.First(item => Equals(((ComboBoxItem)item).Tag, choice));
        Select(current);
        offerSound.Add(file =>
        {
            var offered = new SoundChoice(NotificationSound.Custom, file);
            if (!sound.Items.Any(item => Equals(((ComboBoxItem)item).Tag, offered))) sound.Items.Insert(sound.Items.IndexOf(chooser), SoundItem(CustomLabel(file), offered));
        });
        AutomationProperties.SetName(sound, "Sound for " + service.Label);
        var on = new ToggleSwitch { IsOn = settings.Options.IsOn(service.Key), OnContent = "", OffContent = "", MinWidth = 0, Width = SwitchWidth, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(on, "Notifications from " + service.Label);
        var play = new Button { Content = new FontIcon { Glyph = ((char)0xE768).ToString(), FontSize = 14 }, Width = PlayWidth, Height = PlayWidth, Padding = new Thickness(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(play, "Play sound");
        AutomationProperties.SetName(play, "Play sound for " + service.Label);
        // A service that does not notify has no sound to choose, and No sound has nothing to play.
        void Enable()
        {
            sound.IsEnabled = on.IsOn;
            play.IsEnabled = on.IsOn && current.Sound != NotificationSound.None;
        }
        Enable();
        play.Click += (_, _) => NotificationSoundPlayer.Preview(current.Sound, current.File);
        async Task ChooseFileAsync()
        {
            string? kept = null;
            try
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(owner);
                picker.FileTypeFilter.Add(".wav");
                if (await picker.PickSingleFileAsync() is not { } file) return;
                kept = NotificationSoundPlayer.Keep(file.Path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                AppLog.Write($"notification sound chosen outcome=failed error={e.GetType().Name}");
            }
            soundError.Visibility = kept is null ? Visibility.Visible : Visibility.Collapsed;
            if (kept is null) return;
            foreach (var offer in offerSound) offer(kept);
            Select(new(NotificationSound.Custom, kept));
        }
        sound.SelectionChanged += (_, _) =>
        {
            if (sound.SelectedItem is not ComboBoxItem item) return;
            // Choose a file isn't a sound: the list goes back to the current one, and a file picked moves it on.
            if (item.Tag is not SoundChoice choice)
            {
                DispatcherQueue.TryEnqueue(() => { Select(current); _ = ChooseFileAsync(); });
                return;
            }
            if (choice == current) return;
            current = choice;
            settings.SetOptions(choice.File is { } file ? settings.Options.WithCustomSound(service.Key, file) : settings.Options.WithSound(service.Key, choice.Sound));
            Enable();
            NotificationSoundPlayer.Preview(choice.Sound, choice.File);
        };
        on.Toggled += (_, _) =>
        {
            Enable();
            settings.SetOptions(settings.Options.WithService(service.Key, on.IsOn));
        };
        Grid.SetColumn(name, 1); Grid.SetColumn(play, 2); Grid.SetColumn(sound, 3); Grid.SetColumn(on, 4);
        row.Children.Add(badge); row.Children.Add(name); row.Children.Add(play); row.Children.Add(sound); row.Children.Add(on);
        return row;
    }

    private void Pause_Changed(object? sender, EventArgs args)
    {
        if (DispatcherQueue.HasThreadAccess) ShowPause();
        else DispatcherQueue.TryEnqueue(ShowPause);
    }

    // Paused: until when, and Resume. Otherwise the two choices the tray offers, worded as it words them.
    private void ShowPause()
    {
        pause.Children.Clear();
        if (settings.IsPaused)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var until = new TextBlock { Text = settings.PauseSummary, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(until, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            var resume = new Button { Content = "Resume", VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(resume, "Resume notifications");
            resume.Click += (_, _) => settings.Resume("options");
            Grid.SetColumn(resume, 1);
            row.Children.Add(until); row.Children.Add(resume);
            pause.Children.Add(row);
            return;
        }
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var hour = new MenuFlyoutItem { Text = "For 1 hour" };
        hour.Click += (_, _) => settings.PauseFor(TimeSpan.FromHours(1), "options");
        // Worded when the menu opens, so "tomorrow" is right whenever it is opened.
        var morning = new MenuFlyoutItem { Text = NotificationPause.MorningLabel(DateTimeOffset.Now) };
        morning.Click += (_, _) => settings.PauseUntilMorning("options");
        menu.Opening += (_, _) => morning.Text = NotificationPause.MorningLabel(DateTimeOffset.Now);
        menu.Items.Add(hour); menu.Items.Add(morning);
        var button = new DropDownButton { Content = "Pause", Flyout = menu, IsEnabled = settings.CanPause };
        AutomationProperties.SetName(button, "Pause notifications");
        pause.Children.Add(LabelledRow("Pause notifications", button));
    }
}
