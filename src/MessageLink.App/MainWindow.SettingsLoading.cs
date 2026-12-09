using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private SettingsView? settingsView;
    public bool SettingsLoaded => settingsView is not null;
    private string instagramActionStatus = "", googleVoiceActionStatus = "";
    private string InstagramActionStatus
    {
        get => instagramActionStatus;
        set { instagramActionStatus = value; if (InstagramStatus is not null) InstagramStatus.Text = value; }
    }
    private string GoogleVoiceActionStatus
    {
        get => googleVoiceActionStatus;
        set { googleVoiceActionStatus = value; if (GoogleVoiceStatus is not null) GoogleVoiceStatus.Text = value; }
    }

    private Microsoft.UI.Xaml.Controls.Grid SettingsPane => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Grid)settingsView.FindName("SettingsPane");
    private Microsoft.UI.Xaml.Controls.ScrollViewer SettingsScroll => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ScrollViewer)settingsView.FindName("SettingsScroll");
    private Microsoft.UI.Xaml.Controls.Grid SettingsContent => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Grid)settingsView.FindName("SettingsContent");
    private Microsoft.UI.Xaml.Controls.TextBlock GoogleDefaultSmsLine => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("GoogleDefaultSmsLine");
    private Microsoft.UI.Xaml.Controls.StackPanel GoogleAccountsPanel => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.StackPanel)settingsView.FindName("GoogleAccountsPanel");
    private Microsoft.UI.Xaml.Controls.StackPanel MessengerAccountsPanel => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.StackPanel)settingsView.FindName("MessengerAccountsPanel");
    private Microsoft.UI.Xaml.Controls.Border MessengerEncryptedPill => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Border)settingsView.FindName("MessengerEncryptedPill");
    private Microsoft.UI.Xaml.Shapes.Ellipse MessengerEncryptedDot => settingsView is null ? null! : (Microsoft.UI.Xaml.Shapes.Ellipse)settingsView.FindName("MessengerEncryptedDot");
    private Microsoft.UI.Xaml.Controls.TextBlock MessengerEncryptedLabel => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("MessengerEncryptedLabel");
    private Microsoft.UI.Xaml.Controls.TextBlock MessengerEncryptedDescription => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("MessengerEncryptedDescription");
    private Microsoft.UI.Xaml.Controls.StackPanel InstagramAccountsPanel => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.StackPanel)settingsView.FindName("InstagramAccountsPanel");
    private Microsoft.UI.Xaml.Controls.TextBlock InstagramStatus => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("InstagramStatus");
    private Microsoft.UI.Xaml.Controls.StackPanel GoogleVoiceAccountsPanel => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.StackPanel)settingsView.FindName("GoogleVoiceAccountsPanel");
    private Microsoft.UI.Xaml.Controls.TextBlock GoogleVoiceStatus => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("GoogleVoiceStatus");
    private Microsoft.UI.Xaml.Controls.TextBlock GiphyKeyStatus => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("GiphyKeyStatus");
    private Microsoft.UI.Xaml.Controls.ToggleSwitch NotificationToggle => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ToggleSwitch)settingsView.FindName("NotificationToggle");
    private Microsoft.UI.Xaml.Controls.TextBlock NotificationStatus => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("NotificationStatus");
    private Microsoft.UI.Xaml.Controls.TextBlock SnoozeSummary => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("SnoozeSummary");
    private Microsoft.UI.Xaml.Controls.ToggleSwitch KeepInTrayToggle => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ToggleSwitch)settingsView.FindName("KeepInTrayToggle");
    private Microsoft.UI.Xaml.Controls.ToggleSwitch MinimizeToTrayToggle => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ToggleSwitch)settingsView.FindName("MinimizeToTrayToggle");
    private Microsoft.UI.Xaml.Controls.Grid StartWithWindowsRow => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Grid)settingsView.FindName("StartWithWindowsRow");
    private Microsoft.UI.Xaml.Controls.ToggleSwitch StartWithWindowsToggle => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ToggleSwitch)settingsView.FindName("StartWithWindowsToggle");
    private Microsoft.UI.Xaml.Controls.Grid StartupDisabledRow => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Grid)settingsView.FindName("StartupDisabledRow");
    private Microsoft.UI.Xaml.Controls.ComboBox ShowShortcutBox => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ComboBox)settingsView.FindName("ShowShortcutBox");
    private Microsoft.UI.Xaml.Controls.Grid ShowShortcutConflictRow => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Grid)settingsView.FindName("ShowShortcutConflictRow");
    private Microsoft.UI.Xaml.Controls.TextBlock ShowShortcutConflict => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("ShowShortcutConflict");
    private Microsoft.UI.Xaml.Controls.ComboBox UndoSendBox => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ComboBox)settingsView.FindName("UndoSendBox");
    private Microsoft.UI.Xaml.Controls.ComboBox TextingServiceBox => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ComboBox)settingsView.FindName("TextingServiceBox");
    private Microsoft.UI.Xaml.Controls.Border TextingServiceRow => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Border)settingsView.FindName("TextingServiceRow");
    private Microsoft.UI.Xaml.Controls.ComboBox AppThemeBox => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ComboBox)settingsView.FindName("AppThemeBox");
    private Microsoft.UI.Xaml.Controls.Button ThemeRestartButton => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Button)settingsView.FindName("ThemeRestartButton");
    private Microsoft.UI.Xaml.FrameworkElement DarkBackgroundCard => settingsView is null ? null! : (Microsoft.UI.Xaml.FrameworkElement)settingsView.FindName("DarkBackgroundCard");
    private Microsoft.UI.Xaml.Controls.ComboBox DarkBackgroundBox => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ComboBox)settingsView.FindName("DarkBackgroundBox");
    private Microsoft.UI.Xaml.Controls.ToggleSwitch JumpListPhotosToggle => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ToggleSwitch)settingsView.FindName("JumpListPhotosToggle");
    private Microsoft.UI.Xaml.Controls.ToggleSwitch ReceiptsAsTextToggle => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ToggleSwitch)settingsView.FindName("ReceiptsAsTextToggle");
    private Microsoft.UI.Xaml.Controls.ToggleSwitch ServiceBadgeToggle => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ToggleSwitch)settingsView.FindName("ServiceBadgeToggle");
    private Microsoft.UI.Xaml.Controls.ToggleSwitch FreezePinnedToggle => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ToggleSwitch)settingsView.FindName("FreezePinnedToggle");
    private Microsoft.UI.Xaml.Controls.ToggleSwitch LinkPreviewToggle => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ToggleSwitch)settingsView.FindName("LinkPreviewToggle");
    private Microsoft.UI.Xaml.Controls.TextBlock SettingsVersionText => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("SettingsVersionText");
    private Microsoft.UI.Xaml.Controls.Button TestNotificationButton => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Button)settingsView.FindName("TestNotificationButton");
    private Microsoft.UI.Xaml.Controls.TextBlock NotificationTestStatus => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("NotificationTestStatus");
    private Microsoft.UI.Xaml.Controls.Button DiagnosticLogsButton => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Button)settingsView.FindName("DiagnosticLogsButton");
    private Microsoft.UI.Xaml.Controls.Button ExportLogsButton => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Button)settingsView.FindName("ExportLogsButton");
    private Microsoft.UI.Xaml.Controls.TextBlock ExportLogsStatus => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("ExportLogsStatus");
    private Microsoft.UI.Xaml.Controls.ToggleSwitch RecordDiagnosticsToggle => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.ToggleSwitch)settingsView.FindName("RecordDiagnosticsToggle");
    private Microsoft.UI.Xaml.Controls.TextBlock SavedDraftsStatus => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("SavedDraftsStatus");
    private Microsoft.UI.Xaml.Controls.Button ClearSavedDraftsButton => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Button)settingsView.FindName("ClearSavedDraftsButton");
    private Microsoft.UI.Xaml.Controls.TextBlock GoogleResetStatus => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("GoogleResetStatus");
    private Microsoft.UI.Xaml.Controls.Button GoogleResetButton => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Button)settingsView.FindName("GoogleResetButton");

    private void EnsureSettings()
    {
        if (SettingsLoaded) return;
        updatingSettings = settingToggles = true;
        try
        {
            // A separate control owns its name scope and compiled bindings. Its state is retained after first use.
            settingsView = new SettingsView(this);
            SettingsHost.Content = settingsView;
            InstagramStatus.Text = instagramActionStatus;
            GoogleVoiceStatus.Text = googleVoiceActionStatus;
            InitializeServiceStatusLines();
            InitializeStartupRows();
            UpdateGoogleVoiceSettings();
        }
        finally { updatingSettings = settingToggles = false; }
    }

    // Start with Windows and the shortcut, set before the card is first drawn so neither flips in front of the user.
    private void InitializeStartupRows()
    {
        if (!StartupRegistration.CanRegister)
        {
            // Only the Store package has a startup task: nothing Windows starts at sign-in could carry a development copy's data folder, so the switch is
            // shown but cannot be used. A disabled switch shows no tooltip of its own, so the row carries it too.
            StartWithWindowsToggle.IsEnabled = false;
            ToolTipService.SetToolTip(StartWithWindowsToggle, "Not available in a development copy");
            ToolTipService.SetToolTip(StartWithWindowsRow, "Not available in a development copy");
        }
        ApplyStartupState();
        ApplyShortcutState();
    }

    // The startup task's state. It was read off the interface thread at launch (ReadStartup) and is read again, off it,
    // whenever Settings is shown. Only a Settings opened before that first read finished reads it here, rather than a
    // switch drawn off and then flipped on.
    private StartupState CurrentStartupState()
    {
        if (startupState is { } known) return known;
        if (startupRead is { IsCompletedSuccessfully: true } read) { startupState = read.Result; return read.Result; }
        var state = ReadStartupState();
        startupState = state;
        return state;
    }

    private static StartupState ReadStartupState()
    {
        try { return StartupRegistration.Read(); }
        catch (Exception) { return StartupState.Off; }
    }

    private DateTimeOffset startupRefreshedAt = DateTimeOffset.MinValue;

    // Windows' Startup apps page, or another copy, may have changed the value since it was last read. A change found here
    // is a real one, so the switch following it is not a correction of something shown wrongly.
    private async void RefreshStartupState()
    {
        if (startupWriting > 0 || DateTimeOffset.UtcNow - startupRefreshedAt < TimeSpan.FromSeconds(2)) return;
        startupRefreshedAt = DateTimeOffset.UtcNow;
        var state = await Task.Run(ReadStartupState);
        if (closed || !SettingsLoaded || startupWriting > 0 || state == startupState) return;
        startupState = state;
        ApplyStartupState();
    }

    private void ApplyStartupState()
    {
        var state = CurrentStartupState();
        var was = updatingSettings;
        updatingSettings = true;
        try { StartWithWindowsToggle.IsOn = state is StartupState.On or StartupState.DisabledByWindows; }
        finally { updatingSettings = was; }
        StartupDisabledRow.Visibility = state == StartupState.DisabledByWindows ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyShortcutState()
    {
        EnsureStartupHotkey();
        var was = updatingSettings;
        updatingSettings = true;
        // Never chosen, the row shows the default that took (Ctrl+Alt+M where another app holds Ctrl+Alt+Shift+M).
        var shown = AppPreferences.ShowShortcut is null && hotkeyRegistered != HotkeyChoice.Off ? hotkeyRegistered
            : GlobalHotkey.Effective(AppPreferences.ShowShortcut, AppPaths.IsIsolated);
        try { ShowShortcutBox.SelectedIndex = (int)shown; }
        finally { updatingSettings = was; }
        ShowShortcutConflict.Text = hotkeyConflict == HotkeyChoice.Off ? "" : $"Another app is using {GlobalHotkey.Label(hotkeyConflict)}.";
        ShowShortcutConflictRow.Visibility = hotkeyConflict == HotkeyChoice.Off ? Visibility.Collapsed : Visibility.Visible;
    }
}
