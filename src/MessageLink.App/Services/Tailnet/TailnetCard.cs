using System.Globalization;
using System.Net;
using MessageLink.App.Services.Move;
using MessageLink.Protocol;

namespace MessageLink.App.Services.Tailnet;

/// <summary>
/// What the Server screen's Tailscale card shows, read from this run's node and the finder: no window in it, so a check can read every state. Shown, never logged.
/// </summary>
/// <param name="ServerSaved">A server is saved, so finding it on Tailscale means something.</param>
/// <param name="Connection">The "Connection to your server" value (<see cref="ConnectionWords"/>).</param>
internal sealed record TailnetCard(TailnetPhase Phase, TailnetStatus? Status, bool ServerSaved, TailnetFind Find, string? FoundName, string? ServerAccount, string Connection,
    bool Unreadable)
{
    /// <summary>The card for a run with no node (never signed in here, or one that may not have one).</summary>
    public static TailnetCard Off(bool serverSaved) => new(TailnetPhase.Off, null, serverSaved, TailnetFind.Idle, null, null, ServerWords.TailscaleNotConnected, false);

    /// <summary>The line that says this PC is signed in to another Tailscale account than the one the server's link named, or null.</summary>
    public string? OtherAccount => Status is { User: { } pc } && ServerAccount is { } server && !string.Equals(pc, server, StringComparison.OrdinalIgnoreCase)
        ? ServerWords.TailscaleOtherAccount(pc, server) : null;

    /// <summary>"Stay signed in": key expiry off, the day Tailscale signs this PC out, or null while that is not known.</summary>
    public string? StaySignedIn(CultureInfo culture) => Status?.KeyExpiry switch
    {
        "off" => ServerWords.TailscaleExpiryOff,
        { } when ExpiryDate is { } date => ServerWords.TailscaleExpires(date.ToLocalTime().ToString("D", culture)),
        _ => null,
    };

    public DateTimeOffset? ExpiryDate => Status?.KeyExpiry is { } text && text != "off"
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;

    /// <summary>This PC in Tailscale's admin console, where its key expiry is turned off; null without a Tailscale address.</summary>
    public Uri? MachinePage => Status?.Address is { } address && IPAddress.TryParse(address, out var parsed)
        ? new Uri(ServerWords.TailscaleAdminConsole + "/" + parsed) : null;

    /// <summary>What the setup pages' Tailscale step shows: sign in, what the sign-in waits for, keeping this PC signed in, or done.</summary>
    public AnywhereStep SetupStep => Phase switch
    {
        TailnetPhase.Off => AnywhereStep.SignIn,
        TailnetPhase.CouldNotStart => AnywhereStep.CouldNotStart,
        TailnetPhase.Starting => AnywhereStep.Starting,
        TailnetPhase.NeedsLogin => Status?.SignInPage is null ? AnywhereStep.SignIn : AnywhereStep.FinishSignIn,
        TailnetPhase.NeedsApproval => AnywhereStep.Approve,
        TailnetPhase.Locked => AnywhereStep.Lock,
        _ when Status?.KeyExpiry == "off" => AnywhereStep.Done,
        _ when ExpiryDate is not null && MachinePage is not null => AnywhereStep.KeepSignedIn,
        _ => AnywhereStep.SignedIn,
    };

    /// <summary>
    /// Whether the setup pages have a Tailscale step: on a PC that uses a server elsewhere, where Tailscale is allowed and no Tailscale app reaches the server already,
    /// and not when this PC is signed in with key expiry off, which leaves nothing to do. Signing in and turning key expiry off are the two things that are hard
    /// to come back to later.
    /// </summary>
    public static bool SetupStepOffered(bool usesServer, bool allowed, string? route, TailnetPhase? phase, string? keyExpiry) =>
        usesServer && allowed && route != RemoteServer.RouteTailscaleApp && !(phase == TailnetPhase.Running && keyExpiry == "off");

    /// <summary>The Tailnet Lock command, when this PC waits to be signed.</summary>
    public string? LockCommand => Phase == TailnetPhase.Locked && Status?.NodeKey is { Length: > 0 } key ? ServerWords.TailscaleLockCommand(key) : null;

    /// <summary>
    /// "Connection to your server": not connected; at home only when the home address won a choice of routes; through Tailscale, direct or by its relay as this
    /// PC's node says the path is (<c>direct</c>, <c>relayed</c>; anything else is not known yet), or by a Tailscale app on this PC, whose path the node can't tell;
    /// otherwise just connected (a plain connection, where nothing says which network carried it).
    /// </summary>
    public static string ConnectionWords(bool connected, string? route, string? path) =>
        !connected ? ServerWords.TailscaleNotConnected
        : route == RemoteServer.RouteHome ? ServerWords.TailscaleAtHome
        : route == RemoteServer.RouteTailscaleApp ? ServerWords.ConnectedThroughTailscale
        : route != RemoteServer.RouteTailnet ? ServerWords.StateConnected
        : path == "direct" ? ServerWords.TailscaleDirect
        : path == "relayed" ? ServerWords.TailscaleRelayed
        : ServerWords.ConnectedThroughTailscale;

    /// <summary>The Address card's state: through Tailscale (this PC's node or a Tailscale app), at home when the home address won a choice, or just connected;
    /// not connected, why (<see cref="ServerWords.NotConnected"/>).</summary>
    public static string StateWords(ServerConnectionState state, string? route) => state.Phase switch
    {
        ServerConnectionPhase.Connected => route is RemoteServer.RouteTailnet or RemoteServer.RouteTailscaleApp ? ServerWords.ConnectedThroughTailscale
            : route == RemoteServer.RouteHome ? ServerWords.ConnectedAtHome
            : ServerWords.StateConnected,
        _ => ServerWords.NotConnected(state).State,
    };

    /// <summary>
    /// The Connections card's state line. Connected, it names the network: Tailscale through this PC's node (its relay named, since that is the slow case; direct
    /// is the normal one) or a Tailscale app; otherwise the local network, which a plain connection to a name that isn't Tailscale's is taken to be. Waiting to
    /// try again, it names what this PC's node waits for, when it has one; otherwise why it isn't connected (<see cref="ServerWords.NotConnected"/>).
    /// </summary>
    public static string RowWords(ServerConnectionState state, string? route, string? path, TailnetPhase phase, TailnetFind find) => state.Phase switch
    {
        ServerConnectionPhase.Connected => route == RemoteServer.RouteTailnet ? path == "relayed" ? ServerWords.RowTailscaleRelay : ServerWords.RowTailscale
            : route == RemoteServer.RouteTailscaleApp ? ServerWords.RowTailscale
            : ServerWords.RowLocalNetwork,
        ServerConnectionPhase.WaitingToRetry when phase is TailnetPhase.NeedsLogin => ServerWords.RowSignInAgain,
        ServerConnectionPhase.WaitingToRetry when phase is TailnetPhase.NeedsApproval => ServerWords.RowApprove,
        ServerConnectionPhase.WaitingToRetry when phase is TailnetPhase.Locked => ServerWords.RowSignForLock,
        ServerConnectionPhase.WaitingToRetry when phase is TailnetPhase.Running && find == TailnetFind.NotFound => ServerWords.RowServerNotOnTailscale,
        _ => ServerWords.NotConnected(state).Row,
    };

    /// <summary>
    /// Whether Connections offers "Reach your server from anywhere": not hidden, Tailscale allowed for this server, and nothing reaching it from anywhere yet. A
    /// node that is running or waiting on something has been set up (its own words then say what it waits for), and so has a Tailscale identity kept on this PC
    /// whose node hasn't started yet; a server addressed by a Tailscale name is reached through a Tailscale app already.
    /// </summary>
    public static bool AnywhereOffered(bool hidden, bool allowed, TailnetPhase? phase, bool hasIdentity, string? route) =>
        !hidden && allowed && route != RemoteServer.RouteTailscaleApp && (phase is { } now ? now == TailnetPhase.Off : !hasIdentity);
}

/// <summary>The setup pages' Tailscale step, by what this PC's Tailscale waits for (<see cref="TailnetCard.SetupStep"/>).</summary>
internal enum AnywhereStep { SignIn, Starting, FinishSignIn, Approve, Lock, CouldNotStart, KeepSignedIn, SignedIn, Done }
