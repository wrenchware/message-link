using MessageLink.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Messenger;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private bool updatingSettings;

    // One place decides what a service's state looks like, so five cards cannot drift into five looks. The words are ConnectionRows'; the
    // dot follows the state whatever the words say.
    internal void SetServiceState(Microsoft.UI.Xaml.Shapes.Ellipse dot, TextBlock label, ServiceState state, string word)
    {
        label.Text = word;
        dot.Fill = ThemeResources.Brush(state switch
        {
            ServiceState.Connected => "SystemFillColorSuccessBrush",
            ServiceState.Down => "SystemFillColorCautionBrush",
            _ => "TextFillColorTertiaryBrush"
        });
    }

    // A status line reports what the last action did, and an identity line names the signed-in account; both have
    // nothing to say much of the time. An empty TextBlock still takes its card's row spacing with it, which makes a
    // card that says nothing look like one with something missing. Registered once, so a line simply is not
    // there until there is something to put in it.
    private void InitializeServiceStatusLines()
    {
        foreach (var line in new[] { InstagramStatus, GoogleVoiceStatus, NotificationTestStatus, NotificationStatus, GoogleDefaultSmsLine })
        {
            void Follow(DependencyObject _, DependencyProperty __) =>
                line.Visibility = string.IsNullOrWhiteSpace(line.Text) ? Visibility.Collapsed : Visibility.Visible;
            line.RegisterPropertyChangedCallback(TextBlock.TextProperty, Follow);
            Follow(line, TextBlock.TextProperty);
        }
    }

    // Names the account a service is signed in as, from the conversations already loaded (InboxState.FirstAccountSelfOn, AccountIdentity). With none, its row says what kind of account it is.
    internal string? ServiceIdentity(string network, bool preferNumber = false) =>
        Chats.Inbox.FirstAccountSelfOn(network) is { } self ? MessageLink.Core.Messaging.AccountIdentity.Of([(self.Id, self.DisplayName)], preferNumber) : null;

    private void UpdateSettingsStatus()
    {
        if (closed || !SettingsLoaded || SettingsHost.Visibility != Visibility.Visible) return;
        var version = typeof(App).Assembly.GetName().Version;
        SettingsVersionText.Text = version is null ? "Version unavailable" : $"Version {version.Major}.{version.Minor}.{version.Build}";
        StoreUpdateChanged();
        // Connection.Status (the last connect's word) sits at the foot of the card.
        // Each row by its account's health in the server's state, which a state change redraws (FollowAccountHealth).
        var google = HealthOf("google-direct:");
        ShowServiceAccounts(GoogleAccountsPanel, ConnectionRows.GoogleMessages(google,
            () => ServiceIdentity("Google Messages", preferNumber: true), Connection.Accounts, HealthOf));
        if (settingsView?.FindName("GoogleStatusLine") is TextBlock googleStatus)
            googleStatus.Visibility = ConnectionRows.GoogleStatusLineShown(google, Connection.IsConnected) ? Visibility.Visible : Visibility.Collapsed;
        UpdateSettingsHeader();
        // Said once, here, while the phone says Google Messages is not its default SMS app; nothing when it is or unknown.
        // And, below it, the one sentence a server says when its Chrome has gone unrenewed too long (protocol 14); nothing from any other host.
        var chromeSentence = (App.Ports.GoogleAccount as MessageLink.Protocol.GoogleMessagesAccountProxy)?.ChromeOutOfDateSentence;
        GoogleDefaultSmsLine.Text = string.Join("\n", new[] { App.Ports.GoogleAccount?.State.DefaultSmsLine, chromeSentence }.Where(line => !string.IsNullOrEmpty(line)));
        UpdateInstagramSettings();
        UpdateHermesSettings();
        var messenger = MessengerService.State;
        drawnMessengerState = messenger;
        var encrypted = ConnectionRows.MessengerEncrypted(messenger, MessengerEncryptedStatus.Card);
        MessengerEncryptedPill.Visibility = encrypted.PillShown ? Visibility.Visible : Visibility.Collapsed;
        if (encrypted.PillShown)
        {
            MessengerEncryptedDot.Fill = ThemeResources.Brush(encrypted.Healthy switch
            {
                true => "SystemFillColorSuccessBrush",
                false => "SystemFillColorCautionBrush",
                null => "TextFillColorTertiaryBrush",
            });
            MessengerEncryptedLabel.Text = encrypted.Word;
        }
        var encryptionVisibility = encrypted.SectionShown ? Visibility.Visible : Visibility.Collapsed;
        if (settingsView?.FindName("MessengerEncryptedDivider") is FrameworkElement encryptedDivider) encryptedDivider.Visibility = encryptionVisibility;
        if (settingsView?.FindName("MessengerEncryptedSection") is FrameworkElement encryptedSection) encryptedSection.Visibility = encryptionVisibility;
        MessengerEncryptedDescription.Text = encrypted.Description;
        // Asked again while Settings shows the card, at most every ten seconds; a changed answer redraws it.
        if (encrypted.AskAgain) _ = RefreshMessengerEncryptedAsync();
        ShowServiceAccounts(MessengerAccountsPanel, ConnectionRows.Messenger(HealthOf("messenger:"), () => ServiceIdentity("Messenger"), Connection.Accounts, HealthOf));
        UpdateGiphyKeyState();
        UpdateBackupRow();
        UpdateServerStorageRow();
        UpdateServerRow();
        UpdatePhoneContactsRow();
        UpdatePrivateReadingRow();
        TestNotificationButton.IsEnabled = Notifications.Enabled && Notifications.IsReady;
        // What Snooze is currently holding. The reminder loop refreshes this as it passes, so an empty line here
        // while a conversation shows the clock means the loop is not running.
        SnoozeSummary.Text = App.Ports.SnoozeService.Summary;
        SnoozeSummary.Visibility = SnoozeSummary.Text == "No conversations are snoozed." ? Visibility.Collapsed : Visibility.Visible;
        EnsureTray();
        updatingSettings = true;
        KeepInTrayToggle.IsOn = AppPreferences.KeepRunningInTray;
        MinimizeToTrayToggle.IsOn = AppPreferences.MinimizeToTray;
        MinimizeToTrayToggle.IsEnabled = tray is not null;
        JumpListPhotosToggle.IsOn = AppPreferences.JumpListPhotos;
        ReceiptsAsTextToggle.IsOn = AppPreferences.ReceiptsAsText;
        UndoSendBox.SelectedIndex = AppPreferences.UndoSendSeconds switch { 5 => 1, 10 => 2, _ => 0 };
        ServiceBadgeToggle.IsOn = AppPreferences.ShowServiceBadges;
        FreezePinnedToggle.IsOn = AppPreferences.FreezePinned;
        LinkPreviewToggle.IsOn = AppPreferences.LoadLinkPreviews;
        FillDarkBackgrounds();
        FillTheme();
        FillTextingServices();
        updatingSettings = false;
        // The row follows the saved choice (registered at the next launch).
        ApplyShortcutState();
        RefreshStartupState();
        ShowServerAbsences();
    }

    // Settings opens by itself at a first run (ConnectAndLoadAsync); its subtitle then says what to do first. Asked whenever
    // the list changes too, since every sign-in refreshes it, so the line follows a sign-in on the server's page at once. Logged when it
    // changes, as the first-run state the user is looking at.
    private bool? settingsFirstRun;
    private void UpdateSettingsHeader()
    {
        if (closed || !SettingsLoaded || SettingsHost.Visibility != Visibility.Visible) return;
        if (settingsView?.FindName("SettingsSubtitle") is not TextBlock subtitle) return;
        var firstRun = NoServiceSetUp();
        subtitle.Text = firstRun ? "Connect an account to get started." : "";
        subtitle.Visibility = firstRun ? Visibility.Visible : Visibility.Collapsed;
        if (settingsFirstRun == firstRun) return;
        settingsFirstRun = firstRun;
        AppLog.Write($"settings header first_run={firstRun} google_paired={App.Ports.GooglePaired}");
    }

    // One line, as the rows around it have: On or Off. A problem says itself on the same line until the next change.
    private void UpdateGiphyKeyState(string? problem = null)
    {
        try
        {
            var saved = GiphyKeyStore.Exists();
            GiphyKeyStatus.Text = problem ?? (saved ? "On" : "Off");
        }
        catch
        {
            GiphyKeyStatus.Text = "Windows couldn't read the saved key.";
        }
    }

    // Only the services connected now are offered, and the row shows only when there are two to choose between. A choice
    // whose service is not connected is kept, and applies again once it is (TextingServices.Default).
    private void FillTextingServices()
    {
        var texting = MessageLink.Presentation.Services.TextingServices.Accounts(MessagingAccounts());
        TextingServiceRow.Visibility = texting.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        TextingServiceBox.Items.Clear();
        var current = MessageLink.Presentation.Services.TextingServices.Default(AppPreferences.TextingAccount, texting);
        foreach (var account in texting)
        {
            var item = new ComboBoxItem { Content = account.DisplayName, Tag = account.Id };
            TextingServiceBox.Items.Add(item);
            if (account.Id == current) TextingServiceBox.SelectedItem = item;
        }
    }

    internal void TextingServiceBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updatingSettings || TextingServiceBox.SelectedItem is not ComboBoxItem { Tag: string id }) return;
        AppPreferences.TextingAccount = id;
    }

    internal void UndoSendBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updatingSettings || UndoSendBox.SelectedIndex < 0) return;
        AppPreferences.UndoSendSeconds = UndoSendBox.SelectedIndex switch { 1 => 5, 2 => 10, _ => 0 };
    }
    internal void ReceiptsAsTextToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!updatingSettings) AppPreferences.ReceiptsAsText = ReceiptsAsTextToggle.IsOn;
    }

    internal void ServiceBadgeToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!updatingSettings) SetServiceBadges(ServiceBadgeToggle.IsOn);
    }

    internal void FreezePinnedToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (updatingSettings) return;
        AppPreferences.FreezePinned = FreezePinnedToggle.IsOn;
        Chats.FreezePinned = FreezePinnedToggle.IsOn;
    }

    // One setting with three ways to reach it: Settings, the service filter menu and Commands. Whichever is used, the
    // Settings switch follows, if Settings has been built yet.
    internal void SetServiceBadges(bool show)
    {
        AppPreferences.ShowServiceBadges = show;
        Chats.ShowServiceBadges = show;
        if (settingsView is null || ServiceBadgeToggle.IsOn == show) return;
        updatingSettings = true;
        try { ServiceBadgeToggle.IsOn = show; }
        finally { updatingSettings = false; }
    }

    private bool followingSettingsTheme;

    // The theme's choice with its Restart now, and Background, which only the dark theme has.
    private void FillTheme()
    {
        AppThemeBox.SelectedIndex = AppPreferences.AppTheme switch { "light" => 1, "dark" => 2, _ => 0 };
        ThemeRestartButton.Visibility = AppPreferences.AppTheme == App.ThemeAtStart ? Visibility.Collapsed : Visibility.Visible;
        ShowDarkBackgroundCard();
        if (followingSettingsTheme) return;
        followingSettingsTheme = true;
        settingsView!.ActualThemeChanged += (_, _) => ShowDarkBackgroundCard();
    }

    private void ShowDarkBackgroundCard() => DarkBackgroundCard.Visibility = settingsView!.ActualTheme == ElementTheme.Dark ? Visibility.Visible : Visibility.Collapsed;

    internal void AppThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updatingSettings || AppThemeBox.SelectedItem is not ComboBoxItem { Tag: string theme }) return;
        AppPreferences.AppTheme = theme;
        AppLog.Write($"theme chosen={theme}");
        ThemeRestartButton.Visibility = theme == App.ThemeAtStart ? Visibility.Collapsed : Visibility.Visible;
    }

    internal async void ThemeRestart_Click(object sender, RoutedEventArgs args) => await StartAgainAsync("", "theme restart");

    // Each choice shows its list, conversation and incoming-bubble colours beside its name. Applies at once (ThemeSurfaces).
    private void FillDarkBackgrounds()
    {
        if (DarkBackgroundBox.Items.Count == 0)
            foreach (var set in MessageLink.Presentation.Services.DarkBackgrounds.All)
            {
                var chips = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (var colour in new[] { set.Shell, set.History, set.Incoming })
                    chips.Children.Add(new Border { Width = 8, Height = 16, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, colour.R, colour.G, colour.B)) });
                var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                item.Children.Add(new Border { Child = chips, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
                    BorderBrush = ThemeResources.Brush("ControlStrokeColorDefaultBrush") });
                item.Children.Add(new TextBlock { Text = set.Name, VerticalAlignment = VerticalAlignment.Center });
                var entry = new ComboBoxItem { Content = item, Tag = set.Id };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(entry, set.Name);
                DarkBackgroundBox.Items.Add(entry);
            }
        DarkBackgroundBox.SelectedIndex = MessageLink.Presentation.Services.DarkBackgrounds.All.ToList()
            .FindIndex(set => set.Id == AppPreferences.DarkBackground);
    }

    internal void JumpListPhotosToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!updatingSettings) SetJumpListPhotos(JumpListPhotosToggle.IsOn);
    }

    // Off removes every picture at once (JumpListIcons.Clear), and the list is drawn again with the app's icon.
    private static void SetJumpListPhotos(bool on)
    {
        AppPreferences.JumpListPhotos = on;
        if (!on) App.Ports.JumpListIcons?.Clear("option_off");
    }

    internal void DarkBackgroundBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updatingSettings || DarkBackgroundBox.SelectedItem is not ComboBoxItem { Tag: string id }) return;
        AppPreferences.DarkBackground = id;
    }

    internal void LinkPreviewToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!updatingSettings) AppPreferences.LoadLinkPreviews = LinkPreviewToggle.IsOn;
    }

    // Choices apply as they are made.
    internal void BubbleColours_Click(object sender, RoutedEventArgs args)
    {
        if (!closed) settingsView?.ShowScreen(Views.BubbleColoursView.Title, ScreenCard(new Views.BubbleColoursView()));
    }

    internal void NotificationToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (TestNotificationButton is not null)
            TestNotificationButton.IsEnabled = Notifications.IsReady && NotificationToggle.IsOn;
    }

    internal void KeepInTrayToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!updatingSettings) AppPreferences.KeepRunningInTray = KeepInTrayToggle.IsOn;
    }

    internal void MinimizeToTrayToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!updatingSettings) AppPreferences.MinimizeToTray = MinimizeToTrayToggle.IsOn;
    }

    internal void ResumeNotifications_Click(object sender, RoutedEventArgs args) => Notifications.Resume("settings");

    // Writes queued in the order the switch was flipped, so a quick on-off-on cannot land out of order.
    private Task startupWrites = Task.CompletedTask;
    private int startupWriting;

    // The user's own switch, in Settings or on the setup pages. Never from a development copy.
    internal async void StartWithWindowsToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (updatingSettings) return;
        var on = StartWithWindowsToggle.IsOn;
        if (!StartupRegistration.CanRegister)
        {
            AppLog.Write("startup run value=refused_isolated approved=unknown");
            ApplyStartupState();
            return;
        }
        await SetStartWithWindowsAsync(on, null);
    }

    // The one place the startup task is changed. from names a switch other than Settings' own in the log line (setup). The state it
    // leaves, or null when a later flip is still being written.
    private async Task<StartupState?> SetStartWithWindowsAsync(bool on, string? from)
    {
        if (!StartupRegistration.CanRegister) return null;
        var source = from is null ? "" : " from=" + from;
        startupWriting++;
        var write = startupWrites.ContinueWith(_ =>
        {
            var outcome = StartupRegistration.Set(on, out var error);
            var approved = StartupRegistration.Approval();
            AppLog.Write($"startup run value={outcome}{(error is null ? "" : $" error={error}")} approved={approved}{source}");
            return ReadStartupState();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        startupWrites = write;
        StartupState state;
        try { state = await write; }
        catch (Exception e) { AppLog.Write($"startup run value=failed error={e.GetType().Name} approved=unknown{source}"); state = ReadStartupState(); }
        finally { startupWriting--; }
        // Only the last of several quick flips is shown, so the switch does not step back through the earlier ones.
        if (closed || startupWriting > 0) return null;
        startupState = state;
        if (SettingsLoaded) ApplyStartupState();
        return state;
    }

    internal async void OpenStartupApps_Click(object sender, RoutedEventArgs args)
    {
        try { await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:startupapps")); }
        catch (Exception e) { AppLog.Write($"startup apps open failed error={e.GetType().Name}"); }
    }

    // Applies at once: the old chord is released and the new one registered. The choice is saved even when another app
    // holds the chord, and tried again at the next launch.
    internal void ShowShortcutBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updatingSettings || ShowShortcutBox.SelectedIndex < 0) return;
        var choice = (HotkeyChoice)ShowShortcutBox.SelectedIndex;
        AppPreferences.ShowShortcut = GlobalHotkey.Store(choice);
        if (ShellMessages is not null) RegisterShowShortcut(choice);
        else if (choice != HotkeyChoice.Off) AppLog.Write("hotkey unavailable reason=window_messages");
        ApplyShortcutState();
    }

    // This version's published source (Core SourceCode): the tag Release.ps1 makes, or the repository for a development copy.
    internal async void SourceCode_Click(object sender, RoutedEventArgs args)
    {
        var version = typeof(App).Assembly.GetName().Version;
        var address = SourceCode.For(version is null ? null : $"{version.Major}.{version.Minor}.{version.Build}");
        bool opened;
        try { opened = await Windows.System.Launcher.LaunchUriAsync(new Uri(address)); }
        catch (Exception) { opened = false; }
        AppLog.Write($"source code opened={opened}");
        if (!opened) ShowActionNotice("Couldn't open the source code page in your browser.");
    }

    internal void Support_Click(object sender, RoutedEventArgs args) => _ = OpenSupportPageAsync("settings");

    // Settings' About and the setup pages' last step.
    private async Task OpenSupportPageAsync(string via)
    {
        bool opened;
        try { opened = await Windows.System.Launcher.LaunchUriAsync(new Uri("https://ko-fi.com/wrenchware")); }
        catch (Exception) { opened = false; }
        AppLog.Write($"support page opened={opened} via={via}");
        if (!opened) ShowActionNotice("Couldn't open the Ko-fi page in your browser.");
    }
}
