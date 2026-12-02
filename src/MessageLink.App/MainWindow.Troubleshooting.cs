using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App;

// Settings pages that read something when they are shown: the diagnostics switch, the drafts kept on this PC and the
// Google reset card. Counting drafts reads every one, so it waits for its page rather than running when Settings opens.
public sealed partial class MainWindow
{
    private bool clearingDrafts;

    private bool settingToggles;

    internal void SettingsPageShown(SettingsPage page)
    {
        if (!SettingsLoaded || closed) return;
        switch (page)
        {
            case SettingsPage.Troubleshooting:
                settingToggles = true;
                // "Record typing smoothness" (measuring typing frame timing) is in the log viewer (MainWindow.DiagnosticLogs).
                try { RecordDiagnosticsToggle.IsOn = Services.AppPreferences.RecordDiagnostics; }
                finally { settingToggles = false; }
                UpdateGoogleResetCard();
                break;
            case SettingsPage.Notifications:
                TestNotificationButton.IsEnabled = Notifications.Enabled && Notifications.IsReady;
                break;
            case SettingsPage.Data:
                _ = UpdateSavedDraftsAsync();
                break;
        }
    }

    internal void RecordDiagnostics_Toggled(object sender, RoutedEventArgs e)
    {
        if (settingToggles) return;
        Services.AppPreferences.RecordDiagnostics = RecordDiagnosticsToggle.IsOn;
    }

    // Counting reads every saved draft, so it runs when the screen opens and after a change, never on a timer.
    private async Task UpdateSavedDraftsAsync()
    {
        if (closed) return;
        SavedDraftsStatus.Text = "Counting saved drafts…";
        ClearSavedDraftsButton.IsEnabled = false;
        var saved = await Composer.TidySavedDraftsAsync();
        if (closed) return;
        SavedDraftsStatus.Text = saved switch
        {
            0 => "No saved drafts. Unsent text is saved automatically.",
            1 => "One conversation has unsent text saved.",
            _ => $"{saved} conversations have unsent text saved."
        };
        ClearSavedDraftsButton.IsEnabled = !clearingDrafts && saved > 0;
    }

    internal async void ClearSavedDrafts_Click(object sender, RoutedEventArgs e)
    {
        if (clearingDrafts || closed || dialogOpen) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        ContentDialogResult answer;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "Clear saved drafts?",
                Content = (MessageLink.App.Services.ProtocolMode.IsLocal ? "Unsent text is removed for every conversation, on every device that uses your Message Link Server." : "Unsent text is removed from this PC for every conversation.") + " Anything you are writing right now is kept. This cannot be undone.",
                PrimaryButtonText = "Clear drafts",
                CloseButtonText = "Keep them",
                DefaultButton = ContentDialogButton.Close,
            };
            answer = await dialog.ShowAsync();
        }
        catch (Exception) { return; }
        finally { lease.Dispose(); }
        if (answer != ContentDialogResult.Primary || closed) return;
        clearingDrafts = true;
        ClearSavedDraftsButton.IsEnabled = false;
        SavedDraftsStatus.Text = "Clearing saved drafts…";
        var cleared = await Composer.ClearSavedDraftsAsync();
        // Conversations open in their own windows keep their own copies; clearing has to reach those too.
        if (cleared) cleared = await conversationWindows.ClearSavedDraftsAsync();
        clearingDrafts = false;
        if (closed) return;
        if (!cleared) { SavedDraftsStatus.Text = "Couldn't clear the saved drafts. Try again."; ClearSavedDraftsButton.IsEnabled = true; return; }
        await UpdateSavedDraftsAsync();
    }
}
