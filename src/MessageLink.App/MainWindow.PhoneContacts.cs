using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;

namespace MessageLink.App;

// Settings › Connections › Contacts: whether this PC can add people to contacts, and through which phone (protocol 29). Only on a PC that uses a server; it follows
// the server's signal while Settings exists, as the Backup row follows the server's backup.
public sealed partial class MainWindow
{
    private bool followingPhoneContacts;
    private int phoneContactsReads;

    private async void UpdatePhoneContactsRow()
    {
        if (closed || settingsView?.FindName("PhoneContactsRow") is not FrameworkElement row || settingsView.FindName("PhoneContactsHeading") is not FrameworkElement heading
            || settingsView.FindName("PhoneContactsStatus") is not TextBlock line) return;
        PhoneContacts contacts;
        // Layout probes build only the services they exercise.
        try { contacts = App.Ports.PhoneContacts; }
        catch (InvalidOperationException) { return; }
        var shown = UsesRemoteServer && (contacts.HasServer || PreviewServerState is not null);
        row.Visibility = heading.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (!shown) return;
        if (!followingPhoneContacts)
        {
            followingPhoneContacts = true;
            contacts.Changed += (_, _) => DispatcherQueue.TryEnqueue(UpdatePhoneContactsRow);
        }
        var read = ++phoneContactsReads;
        string text;
        try
        {
            var status = PreviewServerState is not null ? null : await contacts.StatusAsync();
            text = status?.Phones.FirstOrDefault() is { } phone ? $"{phone.Name} saves new contacts to {phone.Account}."
                : contacts.TooOld && PreviewServerState is null ? "Your Message Link Server needs an update first."
                : "Turn on Save contacts from your PC in Message Link on your phone.";
        }
        catch (Exception) { return; }
        if (closed || read != phoneContactsReads) return;
        line.Text = text;
    }
}
