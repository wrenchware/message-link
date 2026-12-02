using MessageLink.Core.Services;
using MessageLink.App.Services.GoogleMessages;

namespace MessageLink.App;

// The window's half of the Google Messages sign-in: the server renews it, and this window draws what the sign-in state says.
public sealed partial class MainWindow
{
    // The launch had only Google Messages to show and is waiting on the server's renewal before opening Settings.
    private bool googleSettingsHeld;

    private void InitializeGoogleRecovery()
    {
        if (App.Ports.GoogleAccount is not { } account) return;
        void StateChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() => ShowGoogleSignInState(account));
        account.Changed += StateChanged;
        Closed += (_, _) => account.Changed -= StateChanged;
        // Otherwise a first pairing made on the server's page after the launch's wait has ended (ten minutes) reaches Settings as "Paired" and nothing
        // more: the card keeps the launch's "isn't set up" line, the welcome never ends, and Back from Settings goes to it (the first Connect on a PC's
        // own server). The server's identity says when it is paired; the window then asks for Google again once the server has it up, as after a renewal.
        if (App.Ports.ServerIdentity is { } identity)
        {
            void IdentityChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || Connection.IsConnected || !identity.GooglePaired) return;
                UpdateSettingsStatus();
                _ = ConnectWhenServerGoogleIsUpAsync();
            });
            identity.Changed += IdentityChanged;
            Closed += (_, _) => identity.Changed -= IdentityChanged;
        }
    }

    // What the sign-in state now says, drawn wherever it shows outside the conversation: the Google card's row, and its line,
    // which the launch's connect left saying "renewing" and which nothing else rewrites. Nothing is said while a renewal is under
    // way. A launch with only Google Messages saved opens Settings once renewing cannot help, having waited for the refresh.
    private void ShowGoogleSignInState(IGoogleMessagesAccount account)
    {
        if (closed) return;
        UpdateSettingsStatus();
        if (account.State is { SignInHeld: true } or { SignInExpired: false, PairingLost: false }) return;
        _ = ReportGoogleStoppedAsync(account);
        if (googleSettingsHeld && !Connection.IsConnected) { googleSettingsHeld = false; ShowSettings(true); }
    }

    // A Connect still running (the launch's own) writes its answer when it ends; this one is written after it.
    private async Task ReportGoogleStoppedAsync(IGoogleMessagesAccount account)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (Connection.IsBusy && waited.Elapsed < TimeSpan.FromSeconds(30) && !closed) await Task.Delay(200);
        if (closed || account.State.SignInHeld) return;
        if (account.State.PairingLost) Connection.ReportStopped(GoogleReadFailure.Map("pairing_lost").Message);
        else if (account.State.SignInExpired) Connection.ReportStopped(GoogleReadFailure.Map("authentication_required").Message);
        // A renewal on the server never comes back through this window's Connect: ask again once the server has Google up.
        if (!Connection.IsConnected) _ = ConnectWhenServerGoogleIsUpAsync();
    }
}
