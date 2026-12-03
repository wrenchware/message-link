using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App;

// Every account is connected, signed in again and removed on the server's page, never here: Settings shows how each stands, and its card
// goes to that service on the page. A service the server this window is a client of does not run at all (a Linux server runs Messenger only)
// says so instead and goes nowhere. Read from the server's state; before that state arrives nothing is absent.
public sealed partial class MainWindow
{
    private const string NotOnServer = "Not available on this server yet.";

    private static MessageLink.Protocol.ServerLimits? ServerLimits => App.Ports.ServerLimits;

    // Runs after the cards were drawn as usual (UpdateSettingsStatus), so it only takes away and rewords.
    private void ShowServerAbsences()
    {
        if (!SettingsLoaded) return;
        var limits = ServerLimits;
        var googleAbsent = limits?.GoogleAbsent == true;
        // A service the server doesn't run has no account to list; its card says so instead.
        GoogleAccountsPanel.Visibility = googleAbsent ? Visibility.Collapsed : Visibility.Visible;
        if (settingsView?.FindName("GoogleCardText") is TextBlock text)
        {
            text.Text = googleAbsent ? NotOnServer : "";
            text.Visibility = googleAbsent ? Visibility.Visible : Visibility.Collapsed;
        }
        if (googleAbsent && settingsView?.FindName("GoogleStatusLine") is TextBlock status) status.Visibility = Visibility.Collapsed;
        var instagramAbsent = limits?.InstagramAbsent == true;
        InstagramAccountsPanel.Visibility = instagramAbsent ? Visibility.Collapsed : Visibility.Visible;
        if (instagramAbsent) InstagramActionStatus = NotOnServer;
        else if (InstagramActionStatus == NotOnServer) InstagramActionStatus = "";
        ShowVoiceServerAbsence();
        foreach (var panel in new[] { GoogleAccountsPanel, MessengerAccountsPanel, InstagramAccountsPanel }) ShowAccountCardLink(panel);
    }

    private void ShowVoiceServerAbsence()
    {
        if (!SettingsLoaded) return;
        var voiceAbsent = ServerLimits?.VoiceAbsent == true;
        GoogleVoiceAccountsPanel.Visibility = voiceAbsent ? Visibility.Collapsed : Visibility.Visible;
        if (voiceAbsent) GoogleVoiceActionStatus = NotOnServer;
        else if (GoogleVoiceActionStatus == NotOnServer) GoogleVoiceActionStatus = "";
        ShowAccountCardLink(GoogleVoiceAccountsPanel);
    }
}
