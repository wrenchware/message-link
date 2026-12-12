using System.Reflection;
using System.Security.Cryptography;
using MessageLink.Core.Services;
using MessageLink.Server.Backup;
using MessageLink.Server.Network;
using MessageLink.Protocol;

namespace MessageLink.SampleServer;

/// <summary>
/// What --page adds, so the server's page draws as one in use does while it is designed: four accounts, two devices, a running tailnet door, backups, and Connect buttons.
/// Nothing behind them is real: a sign-in opens no browser, and removing an account changes nothing.
/// </summary>
internal static class SamplePage
{
    public static ProtocolServices With(ProtocolServices services, string data) => services with
    {
        Admin = new Admin(),
        Logs = new ServerLogFiles(new Dictionary<string, string> { [ServerLogNames.Server] = LogFile(data) }),
        RemoteSignIn = new NoBrowser(), VoiceRemoteSignIn = new NoBrowser(), MetaRemoteSignIn = new NoBrowser(),
        MessengerAccount = DispatchProxy.Create<IMessengerAccount, NoAccount>(), InstagramAccount = DispatchProxy.Create<IInstagramAccount, NoAccount>(),
    };

    private static readonly object LogGate = new();

    private static string LogFile(string data) => Path.Combine(data, "server.log");

    /// <summary>Writes the sample's own lines to a file as a server's are, as well as where they went.</summary>
    public static Action<string> Logging(string data, Action<string> inner) => line =>
    {
        inner(line);
        lock (LogGate)
            try { File.AppendAllText(LogFile(data), $"{DateTimeOffset.Now:HH:mm:ss.fff} {line}\n"); }
            catch (IOException) { }
    };

    public static TailnetBoard Tailnet(int port)
    {
        var board = new TailnetBoard(true, port);
        board.Set(new TailnetView("Running", Name: "messages-server", DnsName: "messages-server.tail0000.ts.net", Address: "100.64.0.1", Owner: "sample@example.com",
            Expiry: "off", Lock: "off", Rules: "yours", Phones: [new TailnetPhone("messages-galaxy", "100.64.0.2", "off")], Users: 1));
        return board;
    }

    public static ServerPageBackups Backups(string data, IStateProtector protector, Action<string> log)
    {
        var folder = Path.Combine(data, "backups");
        Directory.CreateDirectory(folder);
        return new ServerPageBackups(new ServerBackupService(new ServerBackupPaths(data, data), protector, folder, null, Version, log),
            _ => Task.FromResult(4), _ => Task.FromResult((0, 0, false)), _ => false);
    }

    /// <summary>On a new data folder: a phone signed up for notifications and a PC, both connected, and one good backup.</summary>
    public static async Task SeedAsync(NetworkServer network, ServerPageBackups backups)
    {
        var devices = network.Devices;
        if (devices.List(null).Count > 0) return;
        var phone = await devices.AddAsync("Galaxy S25").ConfigureAwait(false);
        if (await devices.AddAsync("Office PC").ConfigureAwait(false) is { } pc)
        {
            devices.Seen(pc.Id);
            devices.Describe(pc.Id, new DeviceSystem("windows", Version, "Windows 11 Pro", "25H2, build 26300.1000", "Dell XPS 13", "192.168.1.20", false));
        }
        if (phone is { } added)
        {
            devices.Seen(added.Id);
            devices.Describe(added.Id, new DeviceSystem("android", Version, "Android 17", "Security update 2026-10-01", "Samsung SM-S931U", null, true));
            using var keys = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            if (network.PushRegistrations is { } registry)
                await registry.SetAsync(new PushRegistry.Registration(added.Id, "sample-token", "com.natvlabs.messagelink", MessageLink.Server.WebPushEncryption.Point(keys), RandomNumberGenerator.GetBytes(16), DateTimeOffset.UtcNow, true)).ConfigureAwait(false);
        }
        await backups.Service.SetPasswordAsync("sample-backup").ConfigureAwait(false);
        await backups.Service.RunAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private const string Version = "0.1.433";

    private sealed class Admin : IServerAdmin
    {
        private static readonly DateTimeOffset Started = DateTimeOffset.UtcNow.AddDays(-3);

        public Task<ServerStatus> StatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ServerStatus(Version, ProtocolVersion.Current, ProtocolVersion.Supported, Started, ChromeSandboxWords.Active, "ghcr:google", "0123456789ab"));

        public Task<IReadOnlyList<ServerAccount>> AccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ServerAccount>>(
        [
            ServerAccount.Of(ServerAccountProviders.GoogleMessages, MessageLink.Core.Services.AccountHealth.Connected, false, name: "+15550100123"),
            new(ServerAccountProviders.Messenger, ServerAccountStates.Connected, true, null, "Sam Sample"),
            new(ServerAccountProviders.GoogleVoice, ServerAccountStates.Connected, true, SampleWorld.VoiceKey, "(555) 010-0100"),
            new(ServerAccountProviders.Instagram, ServerAccountStates.Saved, true, null, "sample.person"),
        ]);

        public Task<AccountRemoved> RemoveAccountAsync(string provider, string? key, CancellationToken cancellationToken = default) => Task.FromResult(new AccountRemoved(false));
    }

    private sealed class NoBrowser : IRemoteSignInHost, IRemoteCookieSignInHost
    {
        public Task SignInAsync(RemoteSignInRequest request, IRemoteSignInOutput output, IProgress<string> pairingEmoji, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("sign_in_browser");

        public bool Offers(string service) => true;

        public Task<Dictionary<string, string>> SignInAsync(string service, RemoteSignInRequest request, IRemoteSignInOutput output, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("sign_in_browser");

        public Task InputAsync(object owner, IReadOnlyList<RemoteSignInInput> events, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

/// <summary>An account port nothing is expected to call: the page asks only whether there is one. Its events can be listened to and never fire.</summary>
public class NoAccount : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod?.Name is { } name && (name.StartsWith("add_", StringComparison.Ordinal) || name.StartsWith("remove_", StringComparison.Ordinal))
            ? null
            : throw new NotSupportedException();
}
