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
        await WaitForServerGoogleAsync();
        NoteServerConnected();
        try { await ConnectAndLoadAsync(); }
        finally { launchConnectDone = true; }
        ConnectOnceServerGoogleIsUp();
    }

    // The follow-up below asks only after the launch's own connect: one started during the launch's wait for the server (the server's identity saying
    // Google is paired) would take the launch's place, and the launch would then never start its sync loop.
    private bool launchConnectDone;

    // The launch's connect is the connection view model's only answer, and a server renewing Google's sign-in counts as settled above: a launch in that
    // window would stay not connected for the whole session though the server connected Google seconds later, holding every plain Google conversation's
    // read marker until Message Link restarted. So a window not connected asks once more when the server's state says Google is up (FollowAccountHealth
    // looks at each change; the state is this PC's copy of the server's, no call). Not beside a Connect of the window's own (the launch's, which may still
    // be stopping the sync before it shows busy), and not before the launch's own has run. A change that came while this Connect ran, which it skipped,
    // is not dropped: the Connect can end not connected because of it, so it is looked at again then.
    private bool connectingAndLoading;
    private int stateChanges;
    private async void ConnectOnceServerGoogleIsUp()
    {
        if (closed || !launchConnectDone || Connection.IsConnected || Connection.IsBusy || connectingAndLoading || !HealthOf(GoogleScope).IsConnected) return;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var changes = stateChanges;
        await Connection.ConnectCommand.ExecuteAsync(null);
        var again = stateChanges != changes;
        AppLog.Write($"launch google connected_after_host ms={waited.ElapsedMilliseconds} connected={(Connection.IsConnected ? "yes" : "no")} again={(again ? "yes" : "no")}");
        if (!closed) UpdateSettingsStatus();
        if (again) ConnectOnceServerGoogleIsUp();
    }

    // Waits for the server's first state (bounded, and a no-op once it is there), then for Google to be connected there, not paired, or lost: the three answers
    // after which the window's own connect starts nothing on the server that its own restore is not already doing. Each state change looks again.
    private async Task WaitForServerGoogleAsync()
    {
        await App.Ports.ServerReadyAsync();
        // What the server already has connected is settled now, not after the wait for Google below (up to 20 s).
        NoteServerConnected();
        bool Settled() => closed || HealthOf(GoogleScope) is { State: not (AccountHealthState.Reconnecting) } || App.Ports.GoogleAccount?.State is { SignInHeld: true };
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var settled = await UntilStateAsync(Settled, HostGoogleWait);
        if (waited.ElapsedMilliseconds > 0) AppLog.Write($"launch step=host_google ms={waited.ElapsedMilliseconds} outcome={(settled ? "settled" : "timeout")}");
    }
}
