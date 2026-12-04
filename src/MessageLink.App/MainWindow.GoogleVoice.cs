using Microsoft.UI.Xaml;
using MessageLink.Core.Services;

namespace MessageLink.App;

// Google Voice accounts in Settings: a row per number with its connection state. They are added and signed out on the server's page.
public sealed partial class MainWindow
{
    private IGoogleVoiceAccounts VoiceService => App.Ports.VoiceAccounts;

    private void InitializeGoogleVoice()
    {
        var voice = VoiceService;
        voice.Changed += GoogleVoice_Changed;
        Closed += (_, _) => voice.Changed -= GoogleVoice_Changed;
        // Who is paired comes from the host, and a pairing finished, or a first state that differs from the one this window started from,
        // arrives after Settings was drawn.
        App.Ports.IdentityChanged += IdentityChanged;
        Closed += (_, _) => App.Ports.IdentityChanged -= IdentityChanged;
        UpdateGoogleVoiceSettings();
    }

    private void IdentityChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (closed) return;
        UpdateSettingsStatus();
        UpdateGoogleResetCard();
    });

    // Account state changes arrive from each helper's own thread. When the set of connected accounts changes, the service
    // filter and the chat list follow, so a Voice account's conversations appear once it connects and leave on sign-out.
    private string connectedVoiceAccounts = "";
    private void GoogleVoice_Changed(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(async () =>
    {
        if (closed) return;
        UpdateGoogleVoiceSettings();
        var connected = string.Join(",", VoiceService.Accounts.Where(account => account.Connected)
            .Select(account => account.Key).Order(StringComparer.Ordinal));
        if (connected == connectedVoiceAccounts) return;
        connectedVoiceAccounts = connected;
        // Local state for a Voice-only setup is keyed by a fixed identity that exists once an account is saved.
        await App.Ports.RefreshIdentityAsync();
        UpdateAccountFilters();
        if (!Chats.IsBusy) await Chats.RefreshCommand.ExecuteAsync(null);
    });

    private void UpdateGoogleVoiceSettings()
    {
        if (!SettingsLoaded) return;
        ShowServiceAccounts(GoogleVoiceAccountsPanel, MessageLink.Presentation.Services.ConnectionRows.GoogleVoice(VoiceService.Accounts, HealthOf));
        ShowVoiceServerAbsence();
    }
}
