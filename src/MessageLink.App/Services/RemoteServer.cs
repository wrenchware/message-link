using System.Net;
using System.Net.Sockets;
using MessageLink.App.Services.Tailnet;
using MessageLink.Client;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// The settings of a Message Link Server: its address (<c>wss://host:port</c>), the SHA-256 fingerprint of its certificate as its log printed it,
/// and, for the first run only, the pairing code it printed. They come from the environment (<c>MESSAGELINK_SERVER_*</c>, which wins when set) or from the server
/// saved in Settings (<see cref="SavedServerStore"/>; the pairing code is never saved), with where the saved server answers on Tailscale (<see cref="Tailnet"/>),
/// which only Settings knows. None of them is ever logged.
/// </summary>
internal sealed record RemoteSettings(Uri? Socket, byte[]? Fingerprint, string? PairingCode, TailnetRoute? Tailnet = null)
{
    public const string UrlVariable = "MESSAGELINK_SERVER_URL";
    public const string FingerprintVariable = "MESSAGELINK_SERVER_FINGERPRINT";
    public const string PairingCodeVariable = "MESSAGELINK_SERVER_PAIRING_CODE";

    public static RemoteSettings Read(Func<string, string?> variable) =>
        new(NetworkEndpoint.SocketUri(variable(UrlVariable)), NetworkEndpoint.ParseFingerprint(variable(FingerprintVariable)),
            variable(PairingCodeVariable) is { } code && !string.IsNullOrWhiteSpace(code) ? code.Trim() : null);

    /// <summary>
    /// Whether the environment names the server (the address or the fingerprint is set, whatever it says). It is then the whole setting: the two halves of a server
    /// are never taken from different places, so an address from one and a pin from the other can never make a mixed server.
    /// </summary>
    public static bool NamedByEnvironment(Func<string, string?> variable) =>
        !string.IsNullOrWhiteSpace(variable(UrlVariable)) || !string.IsNullOrWhiteSpace(variable(FingerprintVariable));

    /// <summary>
    /// The settings of this run: the environment's when it names a server (developer copies, the test copy), otherwise the server saved from Settings
    /// (<see cref="SavedServerStore"/>), read only then. The pairing code is the environment's alone; a saved server has none, because its device is already paired.
    /// </summary>
    public static RemoteSettings Resolve(Func<string, string?> variable, Func<SavedServer?> saved)
    {
        var environment = Read(variable);
        if (NamedByEnvironment(variable) || saved() is not { } server) return environment;
        return new(server.Socket, server.Fingerprint, environment.PairingCode, server.Tailnet);
    }

    /// <summary>The pinned server as the replica folder and the move marker spell it, or null when no usable fingerprint is set.</summary>
    public string? ServerId => Fingerprint is { } pin ? ReplicatedStateStore.ServerIdOf(pin) : null;

    /// <summary>One word for what makes these unusable (<c>url</c>: missing, or not <c>wss</c>; <c>fingerprint</c>: not 64 hex digits), or null.</summary>
    public string? Problem => Socket is null ? "url" : Fingerprint is null ? "fingerprint" : null;
}

/// <summary>
/// The window's link to a Message Link Server on the network (<c>remote</c>): <see cref="LocalLink"/> with the network connector and nothing to start. The device token
/// is kept protected (DPAPI, through the app's protector) at <c>&lt;data root&gt;\Server\remote.token</c>, and beside it, protected the same way, the server it
/// belongs to (<c>remote.server</c>: the pinned fingerprint and the address's host). A token is presented only to that server: settings that name another pin
/// or server do not get it (<c>protocol token refused reason=server_changed</c>), and the device pairs again with a code for the new server, so one server can
/// never collect a token another server issued. A token kept by a build from before the binding is bound to the server it is next presented to
/// (<c>protocol token bound reason=legacy</c>), which the pin has already proven.
/// <para>
/// A run that has no usable token and has a pairing code claims one with it on its first connection and goes straight on to open the protocol connection
/// with it (one attempt, no pause between), keeps it, and logs <c>protocol paired outcome=ok ms=</c> (the claim's time) or <c>outcome=refused</c>; a refused
/// code is not tried again in that run. Settings pairs once, itself (<see cref="Move.ServerSetup"/>), so a saved server never needs a code.
/// </para>
/// </summary>
internal static class RemoteServer
{
    public const string TokenFile = "remote.token";
    public const string ServerFile = "remote.server";

    /// <summary>The link for this run, from the environment or saved server. Nothing is connected until <see cref="LocalLink.Begin"/>.</summary>
    public static LocalLink CreateLink(IStateProtector protector, string appVersion, Action<string> log, Func<TimeSpan> sinceLaunch, RemoteSettings? resolved = null)
    {
        var token = new ClientToken(AppPaths.Combine("Server"), protector, TokenFile);
        var settings = resolved ?? CurrentSettings(protector);
        // This PC's own Tailscale node, when it has one to start (PcTailnet): the connection below reaches the server through it away from home.
        PcTailnet.StartAtLaunch(settings, protector, log);
        var connector = Connector(settings, token, new ServerBinding(AppPaths.Combine("Server", ServerFile), protector), appVersion,
            DeviceName(), log, dialer: Dialing(settings, log));
        return new LocalLink(async cancellationToken =>
        {
            var channel = await connector(cancellationToken).ConfigureAwait(false);
            ConnectedRoute = (channel as WebSocketFrameChannel)?.Route;
            return channel;
        }, appVersion, log, startServer: null, sinceLaunch);
    }

    /// <summary>The route the window's own connection was last opened on (<c>home</c> or <c>tailnet</c>), or null when it was opened without a choice of routes.</summary>
    public static string? ConnectedRoute { get; private set; }

    /// <summary>How long a connection with a choice of routes may take: Tailscale may first have to wake (about a second) and find the device.</summary>
    internal static readonly TimeSpan RoutedConnectWait = TimeSpan.FromSeconds(10);

    /// <summary>How long the home route may take to connect before it counts as not answering (the transport's own 5 s).</summary>
    internal static TimeSpan HomeWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The routes to the server at <paramref name="socket"/>, or null when there is only its address to try (a plain connection): its home
    /// address, and through <paramref name="node"/>'s door either <paramref name="route"/> (while the node is enabled) or the address itself when that is a Tailscale
    /// name or address. A node that is not running makes that route fail at once (the door is off). The URI's host stays the name TLS and the token's binding use.
    /// </summary>
    public static ServerDialer? DialerFor(Uri socket, TailnetRoute? route, ITailnetDoor? node, Action<string>? log)
    {
        var target = TargetFor(socket, route, node);
        return target is null ? null : new ServerDialer([Home(socket), ThroughTailnet(node, target)], log);
    }

    /// <summary>
    /// The direct route's name: <see cref="RouteHome"/>, or <see cref="RouteTailscaleApp"/> when the address is itself a Tailscale name or address, which only a
    /// Tailscale app on this PC answers, from anywhere: such a connection is never "at home". <see cref="RouteTailnet"/> goes through this PC's own node.
    /// </summary>
    public const string RouteHome = "home", RouteTailscaleApp = "tailscale_app", RouteTailnet = "tailnet";

    // What the door is asked for, or null for no Tailscale route.
    private static string? TargetFor(Uri socket, TailnetRoute? route, ITailnetDoor? node)
    {
        if (node is { Enabled: true } && route is not null) return route.Target;
        if (!MessageLink.Core.Services.TailnetAddresses.IsTailnetHost(socket.Host)) return null;
        try { return TailnetDial.Target(socket.Host, null, socket.Port); }
        catch (ArgumentException) { return null; }
    }

    // Straight to the address, as a plain connection goes: a name looked up in this PC's own DNS, every address it gives tried.
    private static ServerRoute Home(Uri socket) => new(MessageLink.Core.Services.TailnetAddresses.IsTailnetHost(socket.Host) ? RouteTailscaleApp : RouteHome, async cancellationToken =>
    {
        var host = socket.Host.Trim('[', ']');
        EndPoint endpoint = IPAddress.TryParse(host, out var address) ? new IPEndPoint(address, socket.Port) : new DnsEndPoint(socket.IdnHost, socket.Port);
        var connection = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(HomeWait);
            try { await connection.ConnectAsync(endpoint, limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new TimeoutException("The address did not answer in time."); }
            return new NetworkStream(connection, ownsSocket: true);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    });

    private static ServerRoute ThroughTailnet(ITailnetDoor? node, string target) => new(RouteTailnet, cancellationToken =>
        node is { Enabled: true, Door: { } door }
            ? TailnetDial.OpenAsync(door.Port, door.Secret, target, cancellationToken)
            : Task.FromException<Stream>(new TailnetDoorException(TailnetAnswer.Off)));

    private static long networkMoves;

    /// <summary>
    /// Windows said the network changed: the route that won last is no longer tried first, so a laptop that went home is not kept on Tailscale by the head start it
    /// earned away (the door connects within the home route's head start on a LAN too).
    /// </summary>
    public static void NetworkMoved() => Interlocked.Increment(ref networkMoves);

    /// <summary>
    /// The routes for a saved server as they stand at each connection (<see cref="DialerFor"/> over this run's node, and where the server was last found on Tailscale):
    /// the same dialer while they stay the same, so the route that won last is tried first; a new one when the node starts or stops or the server is found anew.
    /// Every connection to a saved server is opened with this.
    /// </summary>
    public static Func<ServerDialer?> Dialing(RemoteSettings settings, Action<string> log)
    {
        if (settings.Socket is not { } socket) return () => null;
        var gate = new object();
        string? shownKey = null;
        ServerDialer? dialer = null;
        var moves = Interlocked.Read(ref networkMoves);
        return () =>
        {
            var node = PcTailnet.Current;
            var route = PcTailnet.Found(settings.Fingerprint) ?? settings.Tailnet;
            var key = TargetFor(socket, route, node) is { } target ? target + "|" + RuntimeHelpersHash(node) : null;
            lock (gate)
            {
                var now = Interlocked.Read(ref networkMoves);
                if (now != moves && dialer is not null) dialer.Preferred = null;
                moves = now;
                if (key == shownKey) return dialer;
                shownKey = key;
                return dialer = key is null ? null : DialerFor(socket, route, node, log);
            }
        };
    }

    private static int RuntimeHelpersHash(object? value) => value is null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);

    private sealed record CachedSettings(string Path, DateTime WriteUtc, long Length, string? Url, string? Fingerprint, string? PairingCode, RemoteSettings Value);
    private static CachedSettings? cachedSettings;

    /// <summary>The settings of this run: the environment's, else the server saved from Settings (<see cref="RemoteSettings.Resolve"/>).</summary>
    public static RemoteSettings CurrentSettings(IStateProtector protector)
    {
        if (protector.GetType().FullName == "MessageLink.WindowsPlatform.WindowsStateProtector")
        {
            var path = Path.Combine(AppPaths.Combine("Server"), SavedServerStore.FileName);
            var info = new FileInfo(path);
            var writeUtc = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;
            var length = info.Exists ? info.Length : -1L;
            var url = Environment.GetEnvironmentVariable(RemoteSettings.UrlVariable);
            var fp = Environment.GetEnvironmentVariable(RemoteSettings.FingerprintVariable);
            var code = Environment.GetEnvironmentVariable(RemoteSettings.PairingCodeVariable);
            if (cachedSettings is { } hit && hit.Path == path && hit.WriteUtc == writeUtc && hit.Length == length
                && hit.Url == url && hit.Fingerprint == fp && hit.PairingCode == code)
                return hit.Value;
            var resolved = RemoteSettings.Resolve(Environment.GetEnvironmentVariable, () => SavedStore(protector).Read());
            cachedSettings = new(path, writeUtc, length, url, fp, code, resolved);
            return resolved;
        }
        return RemoteSettings.Resolve(Environment.GetEnvironmentVariable, () => SavedStore(protector).Read());
    }

    /// <summary>Where the server saved from Settings is kept for this run's data folder.</summary>
    public static SavedServerStore SavedStore(IStateProtector protector) => new(AppPaths.Combine("Server"), protector);

    /// <summary>What the server lists this device as: the computer's name.</summary>
    public static string DeviceName()
    {
        try { return Environment.MachineName; }
        catch (InvalidOperationException) { return "Windows"; }
    }

    /// <summary>
    /// The connector for <see cref="ProtocolClient"/>: the device token kept (or claimed now with the pairing code), presented to the pinned server. Settings that
    /// cannot be used give a connector that never connects, said once as <c>protocol remote settings invalid reason=</c>.
    /// </summary>
    /// <param name="claim">How the code is traded for a token; <see cref="NetworkEndpoint.ClaimAsync"/> unless a test gives its own.</param>
    /// <param name="dialer">The server's routes at each connection (<see cref="Dialing"/>); a plain connection to the address when it gives none.</param>
    public static Func<CancellationToken, Task<IFrameChannel>> Connector(RemoteSettings settings, ClientToken token, ServerBinding binding, string appVersion, string deviceName,
        Action<string> log, Func<string, CancellationToken, Task<byte[]>>? claim = null, Func<ServerDialer?>? dialer = null)
    {
        if (settings.Problem is { } problem)
        {
            log($"protocol remote settings invalid reason={problem}");
            return _ => Task.FromException<IFrameChannel>(new IOException("The server's address or fingerprint is missing or not valid."));
        }
        var socket = settings.Socket!;
        var fingerprint = settings.Fingerprint!;
        claim ??= async (code, cancellationToken) =>
        {
            var routes = dialer?.Invoke();
            return (await NetworkEndpoint.ClaimAsync(socket, fingerprint, code, deviceName, appVersion, cancellationToken, routes is null ? null : RoutedConnectWait, routes)
                .ConfigureAwait(false)).Token;
        };
        var kept = new KeptToken(token, binding, fingerprint, socket.Host, log);
        var pairing = new Pairing(settings.PairingCode, kept, claim, log);
        Func<CancellationToken, Task<byte[]?>> present = async cancellationToken =>
            await kept.ReadAsync().ConfigureAwait(false) ?? await pairing.TokenAsync(cancellationToken).ConfigureAwait(false);
        var plain = NetworkEndpoint.Connector(socket, fingerprint, present, log);
        if (dialer is null) return plain;
        // One connector per dialer, so the transport's refusals stay counted (one in a hundred logged) while the routes stay the same.
        var gate = new object();
        ServerDialer? last = null;
        Func<CancellationToken, Task<IFrameChannel>>? routed = null;
        return cancellationToken =>
        {
            var routes = dialer();
            if (routes is null) return plain(cancellationToken);
            Func<CancellationToken, Task<IFrameChannel>> open;
            lock (gate)
            {
                if (!ReferenceEquals(routes, last) || routed is null)
                {
                    last = routes;
                    routed = NetworkEndpoint.Connector(socket, fingerprint, present, log, RoutedConnectWait, routes);
                }
                open = routed;
            }
            return open(cancellationToken);
        };
    }

    // The token kept for this run's server: read only when it was issued by the server these settings name, stored together with that server.
    private sealed class KeptToken(ClientToken token, ServerBinding binding, byte[] fingerprint, string host, Action<string> log)
    {
        private int refusals;

        public async Task<byte[]?> ReadAsync()
        {
            if (await token.ReadAsync().ConfigureAwait(false) is not { } kept) return null;
            switch (await binding.MatchesAsync(fingerprint, host).ConfigureAwait(false))
            {
                case true:
                    return kept;
                case null:
                    // A token kept with no binding. It goes only to a server that proves this pin in the handshake, so binding it to this pin binds it to the
                    // one server it could reach anyway; after that a change of pin or host keeps it back.
                    await binding.StoreAsync(fingerprint, host).ConfigureAwait(false);
                    log("protocol token bound reason=legacy");
                    return kept;
                default:
                    var count = Interlocked.Increment(ref refusals);
                    if (count == 1 || count % 100 == 0) log($"protocol token refused reason=server_changed{(count == 1 ? "" : $" count={count}")}");
                    return null;
            }
        }

        // The server first, then the token: a stop between them leaves a binding with the old token, which the server it names refuses at worst.
        public async Task StoreAsync(byte[] claimed)
        {
            await binding.StoreAsync(fingerprint, host).ConfigureAwait(false);
            await token.StoreAsync(claimed).ConfigureAwait(false);
        }
    }

    // The first run's pairing: at most one claim at a time, none after a definite refusal, and a failed connection (which spent nothing) tried again with the
    // client's next attempt.
    private sealed class Pairing(string? code, KeptToken token, Func<string, CancellationToken, Task<byte[]>> claim, Action<string> log)
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private bool refused;
        private int failures;

        public async Task<byte[]?> TokenAsync(CancellationToken cancellationToken)
        {
            if (code is null) return null;
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Another attempt paired while this one waited.
                if (await token.ReadAsync().ConfigureAwait(false) is { } kept) return kept;
                if (refused) return null;
                byte[] claimed;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try { claimed = await claim(code, cancellationToken).ConfigureAwait(false); }
                catch (PairingRefusedException)
                {
                    refused = true;
                    log("protocol paired outcome=refused");
                    return null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    var count = ++failures;
                    var reason = ex switch { CertificateMismatchException => "fingerprint", PairingPacedException => "paced", _ => "connection" };
                    if (count == 1 || count % 100 == 0)
                        log($"protocol paired outcome=failed reason={reason}{(count == 1 ? "" : $" count={count}")}");
                    throw;
                }
                await token.StoreAsync(claimed).ConfigureAwait(false);
                // The protocol connection is opened with this token by the caller at once, in this same attempt: no reconnect pause comes between.
                log($"protocol paired outcome=ok ms={clock.ElapsedMilliseconds}");
                return claimed;
            }
            finally { gate.Release(); }
        }
    }
}

/// <summary>
/// The server a kept device token belongs to: the SHA-256 pin and the host of its address, protected like the token. Never logged.
/// </summary>
internal sealed class ServerBinding(string path, IStateProtector protector)
{
    private const string Version = "v1";

    public string Path { get; } = path;

    /// <summary>True when the kept server is this one, false when it is another (or cannot be read), null when none is kept.</summary>
    public async Task<bool?> MatchesAsync(byte[] fingerprint, string host)
    {
        if (!File.Exists(Path)) return null;
        try
        {
            var text = System.Text.Encoding.UTF8.GetString(await protector.UnprotectAsync(await File.ReadAllBytesAsync(Path).ConfigureAwait(false)).ConfigureAwait(false));
            var parts = text.Split('\n');
            if (parts.Length != 3 || parts[0] != Version || NetworkEndpoint.ParseFingerprint(parts[1]) is not { } pinned) return false;
            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(pinned, fingerprint) && string.Equals(parts[2], Normalize(host), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    public async Task StoreAsync(byte[] fingerprint, string host)
    {
        var folder = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(folder);
        var temporary = Path + ".tmp";
        var text = $"{Version}\n{Convert.ToHexStringLower(fingerprint)}\n{Normalize(host)}";
        await File.WriteAllBytesAsync(temporary, await protector.ProtectAsync(System.Text.Encoding.UTF8.GetBytes(text)).ConfigureAwait(false)).ConfigureAwait(false);
        File.Move(temporary, Path, true);
    }

    private static string Normalize(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();
}
