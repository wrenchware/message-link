using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Server;
using MessageLink.Server.Network;
using MessageLink.Protocol;
using static StateImportChecks;
using static TestKit;

// A Message Link Server on a scratch folder behind the network transport (TCP, TLS, a pinned certificate, a paired
// device), as a PC reaches one on another machine, and a client of it built the way the app builds one. Nothing here
// leaves this machine, and nothing touches a provider, an account or the person's data.
internal static class NetworkRig
{
    private static readonly DateTimeOffset At = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = At;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // The shared state with its space, uploads, the import, and a network server in front, stopped and started again on
    // the same folder.
    internal sealed class Server : IAsyncDisposable
    {
        private readonly Func<IStateImport, IStateImport>? wrap;
        private readonly Clock clock = new();
        private NetworkServer? host;
        private UploadStore? uploads;
        private readonly OperationJournal journal;
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-rig-" + Guid.NewGuid().ToString("N"));
        public Lines Lines { get; } = new();
        public Live Identity { get; } = new(OwnKey);
        public SharedStateStore Store { get; private set; } = null!;

        private readonly Func<ProtocolServices, ProtocolServices>? extend;
        public UploadStore Uploads => uploads ?? throw new InvalidOperationException("The server is stopped.");

        private readonly Func<NetworkServerOptions, NetworkServerOptions>? configure;

        /// <param name="configure">The server's options beyond the rig's own (a check's pushes, a page's
        /// password).</param>
        /// <param name="journal">The server's journal, when a check looks at what it wrote.</param>
        public Server(Func<IStateImport, IStateImport>? wrap = null, Func<ProtocolServices, ProtocolServices>? extend = null, Func<NetworkServerOptions, NetworkServerOptions>? configure = null,
            OperationJournal? journal = null)
        {
            this.wrap = wrap; this.extend = extend; this.configure = configure; this.journal = journal ?? new();
            Directory.CreateDirectory(Root);
        }

        public Uri Socket => new($"wss://127.0.0.1:{host!.Port}{NetworkEndpoint.Target}");
        public byte[] Pin => Convert.FromHexString(host!.Fingerprint);
        public NetworkServer Host => host ?? throw new InvalidOperationException("The server is stopped.");
        public string ServerId => ReplicatedStateStore.ServerIdOf(Pin);
        public Clock Time => clock;

        /// <summary>Moves the server's clock past any wait a code or a password try left.</summary>
        public void Pace() => clock.Now += PairingCodes.LongestWait;

        public async Task StartAsync()
        {
            uploads = new UploadStore();
            Store = new SharedStateStore(Path.Combine(Root, "Server", SharedStateStore.FileName), new Protector(), Lines.Add);
            Store.AttachSpace(null, Identity);
            IStateImport import = new ServerStateImport(Store, uploads, () => Task.CompletedTask, Lines.Add);
            var services = new ProtocolServices(SharedState: Store, Uploads: uploads, Imports: wrap?.Invoke(import) ?? import);
            if (extend is not null) services = extend(services);
            var options = new NetworkServerOptions(Root, new Protector(), Lines.Add) { BindAddress = "127.0.0.1", Port = 0, MaxPending = 8, MaxPendingPerAddress = 8, Time = clock };
            host = await NetworkServer.StartAsync(services, journal, "9.9.9", configure?.Invoke(options) ?? options);
        }

        public async Task StopAsync()
        {
            if (host is not null) await host.DisposeAsync();
            host = null;
            uploads?.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }

        /// <summary>The code the server printed, for a PC that has not paired yet.</summary>
        public string Code()
        {
            Pace();
            if (!host!.Pairing.Open) host.IssuePairingCode();
            return Lines.All.Select(line => Regex.Match(line, "^server pairing code=(\\S+) expires_s=600$")).Last(match => match.Success).Groups[1].Value;
        }

        public async Task<IReadOnlyList<SharedRow>> RowsAsync() => (await Store.SyncAsync(new StateSyncParams())).Rows;

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            try { Directory.Delete(Root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // What the app builds from its settings: the remote settings, the token kept in the PC's Server folder, and a
    // client of the server.
    internal static ProtocolClient ClientOf(Pc pc, Server server, Lines log)
    {
        var settings = new RemoteSettings(server.Socket, server.Pin, server.Code());
        var token = new ClientToken(Path.Combine(pc.Root, "Server"), new XorProtector(), RemoteServer.TokenFile);
        var binding = new ServerBinding(Path.Combine(pc.Root, "Server", RemoteServer.ServerFile), new XorProtector());
        return new ProtocolClient(RemoteServer.Connector(settings, token, binding, "0.0.0-test", "Test PC", log.Add), "0.0.0-test", log: log.Add);
    }

    /// <summary>The password of a server's page.</summary>
    internal const string ServerPassword = "the server's own password";

    /// <summary>A server whose page has <see cref="ServerPassword"/>.</summary>
    internal static NetworkServerOptions WithPassword(NetworkServerOptions options) => options with { PagePassword = ServerPassword };
}
