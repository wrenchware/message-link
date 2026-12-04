using MessageLink.Core.Services;

namespace MessageLink.App;

// Each account's health as the server's state says it, which Settings draws and redraws as the state changes, so a row says what the account is now
// rather than what the window last asked. Waits on the server's Google follow the same changes instead of polling.
public sealed partial class MainWindow
{
    private const string GoogleScope = "google-direct:";

    // No account where the window has no server (the welcome's samples, the previews).
    internal static AccountHealth HealthOf(string scope) => App.Ports.ProviderConnectionsIfAny?.Health(scope) ?? AccountHealth.NotSetUp;

    private void FollowAccountHealth()
    {
        if (App.Ports.Seams?.State is not { } state) return;
        void Changed(object? sender, MessageLink.Protocol.ServerState args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            UpdateSettingsStatus();
            UpdateGoogleVoiceSettings();
            stateChanges++;
            ConnectOnceServerGoogleIsUp();
            InstagramHealthChanged();
        });
        state.StateChanged += Changed;
        Closed += (_, _) => state.StateChanged -= Changed;
        InstagramHealthChanged();
    }

    // Completes once the condition holds, looked at again each time the server's state changes, or when the limit runs out (then whether it holds). No
    // state to follow (the samples): whether it holds now.
    internal static async Task<bool> UntilStateAsync(Func<bool> condition, TimeSpan limit)
    {
        if (condition() || App.Ports.Seams?.State is not { } state) return condition();
        var met = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, MessageLink.Protocol.ServerState args) { if (condition()) met.TrySetResult(); }
        state.StateChanged += Changed;
        try
        {
            if (condition()) return true;
            await met.Task.WaitAsync(limit);
            return true;
        }
        catch (TimeoutException) { return condition(); }
        finally { state.StateChanged -= Changed; }
    }

    // Until the window's own Connect, which the launch runs, has finished (bounded).
    private async Task UntilConnectIdleAsync(TimeSpan limit)
    {
        if (!Connection.IsBusy) return;
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args) { if (!Connection.IsBusy) idle.TrySetResult(); }
        Connection.PropertyChanged += Changed;
        try
        {
            if (!Connection.IsBusy) return;
            await idle.Task.WaitAsync(limit);
        }
        catch (TimeoutException) { }
        finally { Connection.PropertyChanged -= Changed; }
    }
}
