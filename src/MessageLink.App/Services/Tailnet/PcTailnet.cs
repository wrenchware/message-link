using System.Net.NetworkInformation;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services.Tailnet;

/// <summary>Where looking for the saved server on Tailscale stands (<see cref="TailnetFinder"/>).</summary>
internal enum TailnetFind { Idle, Looking, Found, NotFound }

/// <summary>
/// This app run's one Tailscale node (<see cref="TailnetNode"/>) and what goes with it: when it runs, and finding the saved server on it.
/// <para>
/// It runs in a client of a server on the network from launch when this PC already has a Tailscale identity or knows where the server answers on Tailscale; and
/// whenever the person signs in from the Server screen. Never for a server the environment names (a development copy), in sample data, or by itself in any other
/// mode: the PC's own server has its own door, and a PC that holds its own accounts has no server to reach. It stops on sign-out and with the app.
/// </para>
/// </summary>
internal static class PcTailnet
{
    private static readonly object Gate = new();
    private static TailnetNode? node;
    private static IStateProtector? protector;
    private static Action<string> log = _ => { };
    private static CancellationTokenSource? finding;
    private static bool lookedThisRun;
    private static long lastNetworkChange;
    // Where the saved server was found this run, by its pin: the running connection uses it before it next reads the saved file.
    private static (string Pin, TailnetRoute Route)? found;

    public static string StateFolder => AppPaths.Combine(TailnetNode.StateFolderName);

    public static string ExecutablePath => Path.Combine(AppContext.BaseDirectory, TailnetNode.Executable + ".exe");

    /// <summary>The node, once anything has asked for it this run.</summary>
    public static TailnetNode? Current { get { lock (Gate) return node; } }

    /// <summary>The node, the finder or the sign-in changed: the Server screen draws again. Raised on whatever thread saw it.</summary>
    public static event Action? Changed;

    public static TailnetFind Finding { get; private set; }

    /// <summary>The device the saved server was found as, while <see cref="Finding"/> is <see cref="TailnetFind.Found"/>. Shown, never logged.</summary>
    public static string? FoundName { get; private set; }

    /// <summary>The Tailscale account a pasted join link said the server belongs to (<c>u</c>): kept in memory, for the line that says this PC uses another.</summary>
    public static string? ServerAccount { get; set; }

    /// <summary>The person asked to sign in from this screen: the sign-in page opens by itself once Tailscale gives one.</summary>
    public static bool SignInAsked { get; set; }

    /// <summary>Whether this run may have a node at all: never in sample data, nor for a server the environment names.</summary>
    public static bool Allowed => !SampleMode.Active && !RemoteSettings.NamedByEnvironment(Environment.GetEnvironmentVariable);

    /// <summary>Whether a client of a server starts the node at launch: this PC has a Tailscale identity, or knows where the server answers on Tailscale.</summary>
    public static bool WantedAtLaunch(RemoteSettings settings, string stateFolder) => settings.Tailnet is not null || TailnetNode.HasIdentity(stateFolder);

    /// <summary>The launch of a client of a server on the network (<see cref="RemoteServer.CreateLink"/>).</summary>
    public static void StartAtLaunch(RemoteSettings settings, IStateProtector stateProtector, Action<string> write)
    {
        if (!Allowed || !WantedAtLaunch(settings, StateFolder)) return;
        Ensure(stateProtector, write).Start();
    }

    /// <summary>The node, made now if there is none yet (not started).</summary>
    public static TailnetNode Ensure(IStateProtector stateProtector, Action<string> write)
    {
        lock (Gate)
        {
            protector ??= stateProtector;
            log = write;
            if (node is not null) return node;
            node = new TailnetNode(ExecutablePath, StateFolder, write);
            node.Changed += OnNodeChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            return node;
        }
    }

    /// <summary>"Sign in to Tailscale": the node starts (or, signed out while it ran, asks for a sign-in page), and the page opens once there is one.</summary>
    public static void SignIn(IStateProtector stateProtector, Action<string> write)
    {
        if (!Allowed) return;
        SignInAsked = true;
        var current = Ensure(stateProtector, write);
        if (current.Phase == TailnetPhase.NeedsLogin && current.Status?.SignInPage is null) _ = AskForPageAsync(current);
        current.Start();
    }

    private static async Task AskForPageAsync(TailnetNode current)
    {
        try { await current.LoginAsync().ConfigureAwait(false); }
        catch (Exception failure) when (failure is TailnetCallException or OperationCanceledException) { }
    }

    /// <summary>"Sign out" (and, with <paramref name="again"/>, "Use another account"): this PC leaves the network and forgets its identity there.</summary>
    public static async Task SignOutAsync(bool again)
    {
        if (Current is not { } current) return;
        CancelFind();
        lock (Gate) { lookedThisRun = false; found = null; Finding = TailnetFind.Idle; FoundName = null; }
        SignInAsked = again;
        try { await current.SignOutAsync(again).ConfigureAwait(false); }
        catch (Exception failure) when (failure is TailnetCallException or OperationCanceledException or IOException) { }
        // Signed out for good: the saved server's Tailscale route goes too, or the next launch would start the node on it and ask Tailscale for a new sign-in.
        // The finder stores it again after the next sign-in. "Use another account" keeps it, since the node starts again at once.
        IStateProtector? keys;
        lock (Gate) keys = protector;
        if (!again && keys is not null) await ForgetRouteAsync(RemoteServer.SavedStore(keys), log).ConfigureAwait(false);
        Raise();
    }

    /// <summary>Removes the saved server's Tailscale route, if it has one (a sign-out); a server the environment names is left alone.</summary>
    internal static async Task ForgetRouteAsync(SavedServerStore store, Action<string> write)
    {
        if (RemoteSettings.NamedByEnvironment(Environment.GetEnvironmentVariable)) return;
        try
        {
            if (await store.ReadAsync().ConfigureAwait(false) is { Tailnet: not null } saved) await store.StoreAsync(saved with { Tailnet = null }).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            write($"tailnet route forget failed type={failure.GetType().Name}");
        }
    }

    /// <summary>The app is closing: the node ends with it (before a relaunch starts another on the same state).</summary>
    public static async Task StopAsync()
    {
        TailnetNode? current;
        lock (Gate) current = node;
        CancelFind();
        if (current is not null) await current.StopAsync().ConfigureAwait(false);
    }

    /// <summary>Where the saved server with <paramref name="pin"/> was found on Tailscale in this run, if it was.</summary>
    public static TailnetRoute? Found(byte[]? pin)
    {
        if (pin is null) return null;
        lock (Gate) return found is { } known && known.Pin == Convert.ToHexStringLower(pin) ? known.Route : null;
    }

    /// <summary>"Look again" and "Find the server again": looks for the saved server on Tailscale now.</summary>
    public static void FindAgain()
    {
        lock (Gate) lookedThisRun = true;
        _ = FindAsync();
    }

    private static void OnNodeChanged()
    {
        Raise();
        // Running, and the saved server's place on Tailscale is not known: looked for once a run, by itself.
        if (Current is not { Phase: TailnetPhase.Running }) return;
        lock (Gate)
        {
            if (lookedThisRun) return;
            lookedThisRun = true;
        }
        _ = FindAsync(onlyWhenUnknown: true);
    }

    private static void OnNetworkChanged(object? sender, EventArgs args)
    {
        // Windows raises this once per adapter; one nudge a second is enough.
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastNetworkChange) < 1000) return;
        Interlocked.Exchange(ref lastNetworkChange, now);
        RemoteServer.NetworkMoved();
        Current?.NetworkChanged();
    }

    private static void CancelFind()
    {
        lock (Gate)
        {
            finding?.Cancel();
            finding = null;
        }
    }

    private static async Task FindAsync(bool onlyWhenUnknown = false)
    {
        IStateProtector? keys;
        TailnetNode? current;
        CancellationTokenSource stop;
        lock (Gate)
        {
            keys = protector;
            current = node;
            finding?.Cancel();
            stop = finding = new CancellationTokenSource();
        }
        if (keys is null || current is null || RemoteSettings.NamedByEnvironment(Environment.GetEnvironmentVariable)) return;
        var store = RemoteServer.SavedStore(keys);
        try
        {
            if (await store.ReadAsync().ConfigureAwait(false) is not { } saved) return;
            if (onlyWhenUnknown && saved.Tailnet is not null) return;
            Finding = TailnetFind.Looking;
            FoundName = null;
            Raise();
            var peers = await current.PeersAsync(stop.Token).ConfigureAwait(false);
            var (route, _) = await TailnetFinder.FindAsync(peers, TailnetFinder.Ports(saved.Tailnet?.Port, saved.Socket.Port), saved.Socket.Host, saved.Fingerprint,
                (target, ct) => current.Door is { } door ? TailnetDial.OpenAsync(door.Port, door.Secret, target, ct) : Task.FromException<Stream>(new TailnetDoorException(TailnetAnswer.Off)),
                log, stop.Token).ConfigureAwait(false);
            if (route is null)
            {
                Finding = TailnetFind.NotFound;
                return;
            }
            lock (Gate) found = (Convert.ToHexStringLower(saved.Fingerprint), route);
            try { await store.StoreRouteAsync(saved.Fingerprint, route).ConfigureAwait(false); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                log($"tailnet find kept=no type={failure.GetType().Name}");
            }
            FoundName = route.Name;
            Finding = TailnetFind.Found;
            // The running connection may be waiting out a failed attempt: it tries the new route now.
            ProtocolClient.RetryRefused();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (Exception failure)
        {
            log($"tailnet find failed type={failure.GetType().Name}");
            Finding = TailnetFind.NotFound;
        }
        finally { Raise(); }
    }

    private static void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception failure) { log($"tailnet changed handler error={failure.GetType().Name}"); }
    }
}
