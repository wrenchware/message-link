using Microsoft.UI.Xaml;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Settings → Notifications → "Sounds and privacy": the Notification options dialog.
public sealed partial class MainWindow
{
    // Nothing to set up at construction: the options are loaded with NotificationSettings, which the observer reads on
    // every message, and the dialog is built each time it opens, from the accounts connected then.
    partial void InitializeNotificationOptions() { }

    internal void NotificationOptions_Click(object sender, RoutedEventArgs args)
    {
        if (closed || settingsView is null) return;
        try { settingsView.ShowScreen(NotificationOptionsView.Title, ScreenCard(new NotificationOptionsView(Notifications, NotificationServiceRows(), AppWindow.Id)), () =>
            {
                NotificationOptionsView.LogOptions(Notifications);
                Services.NotificationSoundPlayer.Sweep(Notifications.Options);
            }); }
        catch (Exception e) { Services.AppLog.Write($"notification options failed error={e.GetType().Name}"); }
    }

    // One row per connected account, from the same sources as the Services dropdown (UpdateAccountFilters), in its order:
    // by service name. Google Messages, Messenger and Instagram are one row each, since their options are kept by
    // service; each Google Voice account is its own row, named as the dropdown names it. With nothing connected yet
    // (a first run), the three services are still offered, so they can be set up before signing in.
    private List<NotificationServiceRow> NotificationServiceRows()
    {
        var rows = new List<NotificationServiceRow>();
        void Add(string network) { if (!rows.Any(row => row.Key == network)) rows.Add(new(network, network, network)); }
        foreach (var account in Connection.Accounts.Where(account => account.Network != GoogleVoiceModels.Network)) Add(account.Network);
        if (MessengerService.State.Connected || MessengerService.State.Saved) Add("Messenger");
        if (InstagramService.State.Connected || InstagramService.State.Saved) Add(Services.Instagram.InstagramIdentity.Network);
        if (HermesFilterAccounts().Count > 0) Add(MessageLink.Core.Services.HermesIds.Network);
        foreach (var voice in VoiceService.Accounts.Where(account => account.Number is not null))
        {
            var key = NotificationOptions.VoiceKey(GoogleVoiceModels.Account(voice.Key));
            if (!rows.Any(row => row.Key == key)) rows.Add(new(key, GoogleVoiceModels.Network, $"{GoogleVoiceModels.Network} · {voice.Number}"));
        }
        if (rows.Count == 0) foreach (var network in new[] { "Google Messages", "Instagram", "Messenger" }) Add(network);
        return [.. rows.OrderBy(row => row.Network, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Label, StringComparer.OrdinalIgnoreCase)];
    }
}
