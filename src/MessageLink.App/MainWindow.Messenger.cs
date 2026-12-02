using Microsoft.UI.Xaml;
using MessageLink.App.Services.Messenger;

namespace MessageLink.App;

// Messenger's Settings card (its account and encrypted conversations, which are signed in and turned on on the server's page) and the
// account filters that Messenger, Google Voice and Instagram add to the chat list.
public sealed partial class MainWindow
{
    private MessageLink.Core.Services.IMessengerAccount MessengerService => App.Ports.MessengerAccount;

    // The encrypted connection's state for the Settings card (MessengerEncryptedStatus). Asked of the server,
    // throttled by its backend; the card is redrawn only when the answer changed, so this cannot loop.
    private async Task RefreshMessengerEncryptedAsync()
    {
        try
        {
            if (await MessengerService.RefreshEncryptedStateAsync() && !closed) UpdateSettingsStatus();
        }
        catch (Exception) { /* The card keeps what it last knew. */ }
    }
    // The card follows the account as it changes. The encrypted connection comes up a second or two after sign-in, and
    // once the helper's own event has told the account, the card's ask above finds nothing new, so without this the card
    // would keep saying Connecting until Settings was opened again. The account's Changed
    // also fires for every chat change, so only a state other than the one last drawn redraws.
    private MessageLink.Core.Services.MessengerAccountState? drawnMessengerState;
    private void InitializeMessengerSettings()
    {
        var messenger = MessengerService;
        messenger.Changed += MessengerAccount_Changed;
        Closed += (_, _) => messenger.Changed -= MessengerAccount_Changed;
    }

    private void MessengerAccount_Changed(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        var state = MessengerService.State;
        if (closed || state == drawnMessengerState) return;
        var shown = SettingsLoaded && SettingsHost.Visibility == Visibility.Visible;
        UpdateSettingsStatus();
        if (shown) MessageLink.App.Services.AppLog.Write($"settings messenger followed connected={state.Connected} encrypted={state.Encrypted}");
    });
    private MessageLink.Core.Services.IInstagramAccount InstagramService => App.Ports.InstagramLifecycle;

    // The service filter offers each connected account and each network. Messenger is not one of the Google backend's
    // accounts, so without this the pill never appears and one network cannot be shown on its own.
    internal void UpdateAccountFilters()
    {
        var accounts = Connection.Accounts.ToList();
        if (MessengerService.State.Connected || MessengerService.State.Saved)
            accounts.Add(new MessageLink.Core.Backend.ChatAccount(MessengerModels.Account, "Messenger",
                "Facebook Messenger", MessengerService.State.Connected ? "Connected" : "Signed in", "", "messenger"));
        // Each Google Voice account is its own filter, so one number can be shown on its own.
        foreach (var voice in VoiceService.Accounts.Where(account => account.Number is not null))
            accounts.Add(new MessageLink.Core.Backend.ChatAccount(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Account(voice.Key),
                MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Network, voice.Number!, voice.State, "", "gvoice"));
        // Instagram's own account id, so this row names the account it stands for. Identities here are account-scoped,
        // and the filter list is where a second account would first have to be told apart from the first: per-account
        // filters appear once a network has more than one, and a shared placeholder would give both the same name.
        //
        // The id is not known until the saved session has been read, which happens on the first conversation load
        // rather than here. Until then the row still appears — being signed in is what the pill reports — under a
        // placeholder that names no account. That is safe while it lasts, because one account needs no per-account
        // filter, and it is replaced by the real id the next time this runs.
        var instagramState = InstagramService.State;
        if (instagramState.Connected || instagramState.Saved)
            accounts.Add(new MessageLink.Core.Backend.ChatAccount(instagramState.AccountId ?? "instagram:pending",
                MessageLink.App.Services.Instagram.InstagramIdentity.Network,
                "Instagram", instagramState.Connected ? "Connected" : "Signed in", "", "instagram"));
        // Each Hermes profile is a filter of its own once there are two (protocol 31). Never in MessagingAccounts: New chat starts nothing on Hermes.
        accounts.AddRange(HermesFilterAccounts());
        Chats.SetAccounts(accounts);
        Merges.SetAccounts(accounts);
        if (refreshNewChatServices is { } refresh) _ = refresh();
        // A Messenger send left open by the last session can only be looked up once Messenger is connected.
        if (MessengerService.State.Connected) CheckInterruptedSends();
    }

    // Sends still open when the app last closed: loaded once, then each looked up (never resent) as providers connect.
    private async void CheckInterruptedSends()
    {
        try { await App.Ports.InterruptedSends.CheckAsync(); }
        catch { /* Best effort: a send that cannot be looked up stays explained until dismissed. */ }
    }

    private IReadOnlyList<MessageLink.Core.Backend.ChatAccount> MessagingAccounts()
    {
        var accounts = Connection.Accounts.ToList();
        if (MessengerService.State.Connected)
            accounts.Add(new(MessengerModels.Account, "Messenger", "Facebook Messenger", "Connected", "", "messenger"));
        // Each connected Google Voice account can start conversations of its own.
        foreach (var voice in VoiceService.Accounts.Where(account => account is { Connected: true, Number: not null }))
            accounts.Add(new(MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Account(voice.Key), MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Network,
                "Google Voice " + voice.Number, "Connected", "", "gvoice"));
        // Instagram searches and opens conversations through the live helper, so a saved session that has not
        // reconnected yet cannot start one; unlike the filter list, this offers the account only once connected. The
        // account's own id is used rather than a placeholder, because Instagram identities are account-scoped.
        if (InstagramService.State is { Connected: true, AccountId: { } instagram })
            accounts.Add(new(instagram, MessageLink.App.Services.Instagram.InstagramIdentity.Network,
                "Instagram", "Connected", "", "instagram"));
        return accounts;
    }
}
