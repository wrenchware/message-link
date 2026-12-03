using System.Text;
using MessageLink.Client;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// Where the server answers on its Tailscale network, through this PC's own node (<see cref="Tailnet.TailnetNode"/>): the device's name there, its stable
/// node id when known (so another device that takes the name is never connected to), and the server's port on it. Never logged.
/// </summary>
internal sealed record TailnetRoute(string Name, string? NodeId, int Port)
{
    /// <summary>A route the door can be asked for (<see cref="TailnetDial.Target"/>), or null.</summary>
    public static TailnetRoute? Of(string? name, string? nodeId, int port)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        nodeId = string.IsNullOrWhiteSpace(nodeId) ? null : nodeId.Trim();
        try
        {
            _ = TailnetDial.Target(name.Trim(), nodeId, port);
            return new(name.Trim(), nodeId, port);
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>What the door is asked for: <c>name:port</c>, or <c>name/id:port</c> for that one device.</summary>
    public string Target => TailnetDial.Target(Name, NodeId, Port);
}

/// <summary>
/// The Message Link Server this PC was pointed at from Settings: its address (<c>wss://host:port</c>), the pinned SHA-256 fingerprint of its certificate, and where it
/// answers on its Tailscale network when that is known. The pairing code is never part of it: it is used once to claim the device token and dropped.
/// </summary>
internal sealed record SavedServer(Uri Socket, byte[] Fingerprint, TailnetRoute? Tailnet = null)
{
    /// <summary>The server as a person reads it: <c>host:port</c>.</summary>
    public string Display => $"{Socket.Host}:{Socket.Port}";

    /// <summary>The pin as the replica folder and the move marker spell it (lower-case hex).</summary>
    public string ServerId => ReplicatedStateStore.ServerIdOf(Fingerprint);

    /// <summary>Whether these are the server a move marker names.</summary>
    public bool IsServer(string? markerServer) => string.Equals(ServerId, markerServer, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The saved server at <c>&lt;data root&gt;\Server\remote.settings</c>, protected with the app's protector like <c>remote.server</c> and <c>remote.token</c>
/// (an address says where someone's home server is). Never logged. Forgetting the server removes the device token and its binding with it: a token is good for
/// that server only, and without the address it would only linger.
/// <para>
/// <c>v2</c> adds the Tailscale route as three more lines, the name, the node id and the port, blank when there is none:
/// <c>v2\n{socket}\n{pin}\n{name}\n{nodeId}\n{port}</c>. A <c>v1</c> file (<c>v1\n{socket}\n{pin}</c>) is still read; every write is <c>v2</c>.
/// </para>
/// </summary>
internal sealed class SavedServerStore(string folder, IStateProtector protector)
{
    public const string FileName = "remote.settings";
    private const string First = "v1", Version = "v2";

    public string Path { get; } = System.IO.Path.Combine(folder, FileName);

    /// <summary>The saved server, or null when none is saved or the file cannot be read back (another user's, another PC's, damaged).</summary>
    public async Task<SavedServer?> ReadAsync()
    {
        try
        {
            if (!File.Exists(Path)) return null;
            var text = Encoding.UTF8.GetString(await protector.UnprotectAsync(await File.ReadAllBytesAsync(Path).ConfigureAwait(false)).ConfigureAwait(false));
            return Parse(text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>The file's text, read back; null for anything that is not a whole <c>v1</c> or <c>v2</c> server. A route that cannot be used is dropped, not the server.</summary>
    internal static SavedServer? Parse(string text)
    {
        var parts = text.Split('\n');
        var known = (parts.Length == 3 && parts[0] == First) || (parts.Length == 6 && parts[0] == Version);
        if (!known || NetworkEndpoint.SocketUri(parts[1]) is not { } socket || NetworkEndpoint.ParseFingerprint(parts[2]) is not { } pin) return null;
        TailnetRoute? route = null;
        if (parts.Length == 6 && parts[3].Length > 0
            && int.TryParse(parts[5], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port))
            route = TailnetRoute.Of(parts[3], parts[4], port);
        return new SavedServer(socket, pin, route);
    }

    /// <summary>What <see cref="StoreAsync"/> writes, before it is protected.</summary>
    internal static string Format(SavedServer server)
    {
        var route = server.Tailnet;
        var port = route is null ? "" : route.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"{Version}\n{server.Socket.AbsoluteUri}\n{Convert.ToHexStringLower(server.Fingerprint)}\n{route?.Name}\n{route?.NodeId}\n{port}";
    }

    /// <summary><see cref="ReadAsync"/> for code that cannot await (the launch, a service factory): off the calling thread, so a UI thread is never waited on.</summary>
    public SavedServer? Read() => Task.Run(ReadAsync).GetAwaiter().GetResult();

    public async Task StoreAsync(SavedServer server)
    {
        Directory.CreateDirectory(folder);
        var temporary = Path + ".tmp";
        await File.WriteAllBytesAsync(temporary, await protector.ProtectAsync(Encoding.UTF8.GetBytes(Format(server))).ConfigureAwait(false)).ConfigureAwait(false);
        File.Move(temporary, Path, true);
    }

    /// <summary>
    /// Keeps <paramref name="route"/> as where the saved server answers on Tailscale, only while the saved server is still the one with <paramref name="fingerprint"/>.
    /// False when another server (or none) is saved now.
    /// </summary>
    public async Task<bool> StoreRouteAsync(byte[] fingerprint, TailnetRoute route)
    {
        if (await ReadAsync().ConfigureAwait(false) is not { } saved || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(saved.Fingerprint, fingerprint)) return false;
        await StoreAsync(saved with { Tailnet = route }).ConfigureAwait(false);
        return true;
    }

    /// <summary>Removes the saved server, the device token and the server that token is bound to. Nothing else of the data folder is touched.</summary>
    public void Forget()
    {
        foreach (var file in new[] { FileName, RemoteServer.TokenFile, RemoteServer.ServerFile })
        {
            var path = System.IO.Path.Combine(folder, file);
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
