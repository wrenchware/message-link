using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

// What this client tells its server about itself (client.state): whether a window is showing, whether a dialog is open, which
// services are read privately and whether link previews are on. It follows the four where they live (AppPresence, AppBusy, PrivateReading,
// AppPreferences) and sends the newest whenever one moves, and once at the start. No WinUI types. Whether someone is at the PC to see a banner
// (UserPresence.BannersHere) has no event: it is looked at every ActiveEvery, and sent when it changes.
internal sealed class ClientStateWiring : IDisposable
{
    private readonly ClientStateReporter reporter;
    private readonly PrivateReading reading;
    private readonly Action<bool> presence, busy;
    private readonly EventHandler privateReading;
    private readonly Action preferences;
    private readonly Timer activity;
    private volatile bool active;

    // Often enough that a phone is quiet within half a minute of someone sitting down, and loud again within as long of them walking away (after
    // the 3 minutes without input that count as away for a phone, UserPresence.PhoneQuietMilliseconds).
    public static readonly TimeSpan ActiveEvery = TimeSpan.FromSeconds(30);

    public ClientStateWiring(ProtocolClient client, PrivateReading reading)
    {
        this.reading = reading;
        active = BannersHere();
        reporter = new ClientStateReporter(client, () => ClientStateReport.Of(AppPresence.Shared.Present, AppBusy.Shared.Busy, reading, AppPreferences.LoadLinkPreviews, active), AppLog.Write);
        presence = _ => reporter.Changed();
        busy = _ => reporter.Changed();
        privateReading = (_, _) => reporter.Changed();
        preferences = reporter.Changed;
        AppPresence.Shared.Changed += presence;
        AppBusy.Shared.Changed += busy;
        reading.Changed += privateReading;
        AppPreferences.Changed += preferences;
        reporter.Start();
        activity = new Timer(_ =>
        {
            var now = BannersHere();
            if (now == active) return;
            active = now;
            reporter.Changed();
        }, null, ActiveEvery, ActiveEvery);
    }

    // A Windows call that fails reads as nobody there: the phone keeps its sound.
    private static bool BannersHere()
    {
        try { return UserPresence.BannersHere(); }
        catch (Exception) { return false; }
    }

    public void Dispose()
    {
        activity.Dispose();
        AppPresence.Shared.Changed -= presence;
        AppBusy.Shared.Changed -= busy;
        reading.Changed -= privateReading;
        AppPreferences.Changed -= preferences;
        reporter.Dispose();
    }
}
