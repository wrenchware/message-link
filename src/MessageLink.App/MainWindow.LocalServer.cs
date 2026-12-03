using MessageLink.App.Services;
using MessageLink.Core.Services;

namespace MessageLink.App;

// The launch's connect. The providers run in MessageLinkServer.exe, which is started with --restore, so it reconnects Messenger, Instagram, every Voice account
// and Google Messages by itself and renews Google's sign-in; this window restores none of them. At launch it waits for what the server pushes and draws it.
public sealed partial class MainWindow
{
    // The longest the launch waits for the server to have Google connected, when it has it paired and is still getting there. Past it the launch goes on, and
    // its Google connect joins the server's own attempt (the backend serializes connects) instead of starting one beside it.
    private static readonly TimeSpan HostGoogleWait = TimeSpan.FromSeconds(20);

    // ConnectAndLoadAsync once the server has Google up (or will never): Google's connect, which is also how the connection view model learns the accounts,
    // is then a lookup.
    private async Task ConnectServedLaunchAsync()
    {
        // The composer needs this watch; nothing else starts it.
        WatchInstagramReconnect();
        await WaitForServerGoogleAsync();
        NoteServerConnected();
        try { await ConnectAndLoadAsync(); }
        finally { launchConnectDone = true; }
        _ = ConnectWhenServerGoogleIsUpAsync();
    }

    // The follow-up below asks only after the launch's own connect: one started during the launch's wait for the server (the server's identity saying
    // Google is paired) would take the launch's place, and the launch would then never start its sync loop.
    private bool launchConnectDone;

    // The launch's connect is the connection view model's only answer, and a server renewing Google's sign-in counts as settled above: a launch in that
    // window would stay "renewing" and not connected for the whole session though the server connected Google seconds later, holding every plain
    // Google conversation's read marker and Settings' Google line until Message Link restarted. So a launch that ended not connected asks once more
    // as soon as the server says Google is up (bounded; the state is this PC's copy of the server's, no call).
    // One wait at a time: Google stopping while the launch's wait still runs would otherwise start a second one beside it.
    // A stop that arrives while the running wait's Connect is under way is not dropped: that Connect can end not connected
    // because of it, and the wait then goes round once more instead of leaving Google not connected until a restart.
    private bool waitingForServerGoogle, waitForServerGoogleAgain, connectingAndLoading;
    private async Task ConnectWhenServerGoogleIsUpAsync()
    {
        if (closed || Connection.IsConnected) return;
        if (waitingForServerGoogle) { waitForServerGoogleAgain = true; return; }
        waitingForServerGoogle = true;
        try
        {
            var connections = App.Ports.ProviderConnections;
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!closed && !Connection.IsConnected && waited.Elapsed < TimeSpan.FromMinutes(10))
            {
                // Not beside a Connect of the window's own (the launch's), which may still be stopping the sync before it shows busy.
                if (launchConnectDone && connections.IsScopeConnected("google-direct:") && !Connection.IsBusy && !connectingAndLoading)
                {
                    waitForServerGoogleAgain = false;
                    await Connection.ConnectCommand.ExecuteAsync(null);
                    AppLog.Write($"launch google connected_after_host ms={waited.ElapsedMilliseconds} connected={(Connection.IsConnected ? "yes" : "no")} again={(waitForServerGoogleAgain ? "yes" : "no")}");
                    if (!closed) UpdateSettingsStatus();
                    if (Connection.IsConnected || !waitForServerGoogleAgain) return;
                }
                await Task.Delay(2000);
            }
        }
        finally { waitingForServerGoogle = waitForServerGoogleAgain = false; }
    }

    // Waits for the server's first state (bounded, and a no-op once it is there), then for Google to be connected there, not paired, or lost: the three answers
    // after which the window's own connect starts nothing on the server that its own restore is not already doing.
    private async Task WaitForServerGoogleAsync()
    {
        await App.Ports.ServerReadyAsync();
        // What the server already has connected is settled now, not after the wait for Google below (up to 28 s).
        NoteServerConnected();
        var connections = App.Ports.ProviderConnections;
        var account = App.Ports.GoogleAccount;
        bool Settled() => connections.IsScopeConnected("google-direct:") || !connections.IsConfigured("google-direct:")
            || account?.State is { PairingLost: true } or { SignInExpired: true } or { SignInHeld: true };
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!closed && !Settled() && waited.Elapsed < HostGoogleWait) await Task.Delay(100);
        if (waited.ElapsedMilliseconds > 0) AppLog.Write($"launch step=host_google ms={waited.ElapsedMilliseconds} outcome={(Settled() ? "settled" : "timeout")}");
    }
}
