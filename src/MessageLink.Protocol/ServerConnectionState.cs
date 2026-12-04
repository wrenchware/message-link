namespace MessageLink.Protocol;

/// <summary>Where a client's connection to its server stands (<see cref="ServerConnectionState"/>).</summary>
public enum ServerConnectionPhase
{
    /// <summary>The first attempt is under way; none has ended yet.</summary>
    Connecting,
    Connected,
    /// <summary>A connection was up and ended, or an attempt failed in a way the next may not: tries again by itself.</summary>
    WaitingToRetry,
    /// <summary>The server turned this client away; only a person changes that (<see cref="ServerRefusal"/> says
    /// what).</summary>
    Refused,
}

/// <summary>Why a server turned this client away.</summary>
public enum ServerRefusal
{
    /// <summary>The server is older than this client can talk to (or another install's, for a PC's own server): the server
    /// needs an update. Nothing is tried again.</summary>
    ServerOutdated,
    /// <summary>The server no longer talks to a client this old: Message Link on this device needs an update. Nothing is
    /// tried again.</summary>
    AppOutdated,
    /// <summary>The server refused this device's token (revoked, or a server restored from an earlier backup), or there is
    /// no token to present: pairing again brings it back. Tried again now and then, in case it was the server's
    /// mistake.</summary>
    DeviceToken,
    /// <summary>The server's certificate is not the one this device trusts (a server set up again at the same address):
    /// pairing again can't help, since it trusts only the old one; forgetting the server and joining it again does.</summary>
    Certificate,
}

/// <summary>
/// One client's connection to its server, the one notion every place that shows it reads (ProtocolClient.Connection):
/// connecting, connected at the version the two agreed, waiting to try again after a loss, or turned away and why.
/// </summary>
public sealed record ServerConnectionState(ServerConnectionPhase Phase, int? Version = null, ServerRefusal? Refusal = null)
{
    public static ServerConnectionState Connecting { get; } = new(ServerConnectionPhase.Connecting);
    public static ServerConnectionState WaitingToRetry { get; } = new(ServerConnectionPhase.WaitingToRetry);
    public static ServerConnectionState ConnectedAt(int version) => new(ServerConnectionPhase.Connected, version);
    public static ServerConnectionState RefusedFor(ServerRefusal refusal) => new(ServerConnectionPhase.Refused, Refusal: refusal);

    public bool IsConnected => Phase == ServerConnectionPhase.Connected;

    /// <summary>
    /// The state after one attempt the server or the network ended (<paramref name="failure"/>): versions the two can't
    /// share (<paramref name="version"/> says which side is behind), a token or certificate turned away or no token to
    /// present, or anything else, which is a wait for the next try.
    /// </summary>
    public static ServerConnectionState AfterFailure(Exception failure, ServerRefusal? version) =>
        version is { } outdated ? RefusedFor(outdated)
        : failure is CertificateMismatchException ? RefusedFor(ServerRefusal.Certificate)
        : failure is UnauthorizedAccessException or DeviceNotPairedException ? RefusedFor(ServerRefusal.DeviceToken)
        : WaitingToRetry;
}
