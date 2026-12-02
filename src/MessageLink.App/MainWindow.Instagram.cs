using Microsoft.UI.Xaml;
using MessageLink.App.Services.Instagram;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Instagram direct messages. Conversations join the chat list, open, show their history and take text messages.
// Reacting, editing, attachments and accepting a message request are not implemented in the helper at all.
public sealed partial class MainWindow
{
    internal void UpdateInstagramSettings()
    {
        if (!SettingsLoaded) return;
        ShowServiceAccounts(InstagramAccountsPanel, ConnectionRows.Instagram(InstagramService.State, Connection.Accounts));
    }

    // A conversation re-checks whether it can send only when its provider connects. Nothing reconnecting any more is
    // the one change that has to reach it some other way, or it keeps saying "reconnecting" and holds a message typed there.
    private bool watchingInstagramReconnect;
    private void WatchInstagramReconnect()
    {
        if (watchingInstagramReconnect) return;
        watchingInstagramReconnect = true;
        void Abandoned(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            UpdateInstagramSettings();
            foreach (var composer in (IEnumerable<ComposerViewModel>)[Composer, .. conversationWindows.Composers])
                if (composer.ChatId is { } id && InstagramIdentity.OwnsAny(id)) _ = composer.RefreshPermissionAsync();
        });
        var instagram = InstagramService;
        instagram.ReconnectAbandoned += Abandoned;
        Closed += (_, _) => instagram.ReconnectAbandoned -= Abandoned;
    }

    // A name kept on this PC changes what the list calls a conversation, and the list reads it through the same
    // decorator the header does, so one refresh moves both.
    internal async Task RefreshAfterNamingAsync()
    {
        if (closed) return;
        try { await Chats.RefreshCommand.ExecuteAsync(null); }
        catch (Exception) { /* The header already shows the new name; the list catches up on its next read. */ }
    }
}
