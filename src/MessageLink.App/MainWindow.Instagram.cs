using MessageLink.Core.Services;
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
        ShowServiceAccounts(InstagramAccountsPanel, ConnectionRows.Instagram(HealthOf("instagram:"), InstagramService.State, Connection.Accounts, HealthOf));
    }

    // A conversation re-checks whether it can send only when its provider connects. An Instagram account no longer reconnecting (it gave up, or waits on a
    // sign-in) is the one change that has to reach it some other way, or it keeps saying "reconnecting" and holds a message typed there. Said by each
    // Instagram account's health in the server's state (an added one's too), which FollowAccountHealth hands here: first as it subscribes, then on each change.
    private Dictionary<string, AccountHealthState>? instagramHealths;
    private void InstagramHealthChanged()
    {
        if (App.Ports.ProviderConnectionsIfAny is not { } connections) return;
        var now = connections.Scopes.Where(scope => scope.StartsWith("instagram:", StringComparison.Ordinal)).ToDictionary(scope => scope, scope => connections.Health(scope).State);
        var was = instagramHealths;
        instagramHealths = now;
        if (was is null) return;
        var stopped = now.Where(pair => pair.Value is AccountHealthState.GaveUp or AccountHealthState.WaitsOnSignIn && was.GetValueOrDefault(pair.Key) != pair.Value)
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        if (stopped.Count == 0) return;
        foreach (var composer in (IEnumerable<ComposerViewModel>)[Composer, .. conversationWindows.Composers])
            if (composer.ChatId is { } id && MessageLink.Protocol.ProviderScopes.OfChat(id) is { } scope && stopped.Contains(scope)) _ = composer.RefreshPermissionAsync();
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
