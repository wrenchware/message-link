using MessageLink.Core.Backend;
using MessageLink.Protocol;

namespace MessageLink.App.Services.Move;

/// <summary>What Settings → Backup shows for a PC that uses a Message Link Server: the server's backup, or why it cannot be read.</summary>
internal enum ServerBackupPage { Ready, TooOld, NotReached, NotPaired, Restored, WrongCertificate, Failed }

internal sealed record ServerBackupView(ServerBackupPage Page, ServerBackupStatus? Status = null)
{
    public static ServerBackupView Of(ServerBackupPage page) => new(page);
}

/// <summary>
/// The server's own backup as a PC that uses the server sees it (protocol 26): its status for any device, and Back up now and its password for
/// the server's page, which does the rest. Each reading opens a connection of its own with this PC's kept key and the pinned certificate, and the
/// actions after it use that one. Each action is asked once. Nothing is logged but fixed words: never the password.
/// </summary>
internal sealed class ServerBackupSession : IDisposable
{
    private readonly Func<CancellationToken, Task<IFrameChannel>> connector;
    private readonly string appVersion;
    private readonly Action<string> log;
    private readonly int protocol;
    private readonly int? minProtocol;
    private readonly TimeSpan bound;
    private int refused, restored, certificate;
    private ProtocolClient? client;
    private bool disposed;

    internal ServerBackupSession(Func<CancellationToken, Task<IFrameChannel>> connector, string appVersion, Action<string> log, int protocol = ProtocolVersion.Current,
        int? minProtocol = null, TimeSpan? limit = null)
    {
        this.connector = connector; this.appVersion = appVersion; this.log = log; this.protocol = protocol; this.minProtocol = minProtocol;
        bound = limit ?? TimeSpan.FromSeconds(20);
    }

    /// <summary>A session over the server Settings saved, with this PC's kept key.</summary>
    public static ServerBackupSession ForSavedServer(RemoteSettings settings, ClientToken token, ServerBinding binding, string appVersion, string deviceName, Action<string> log,
        Func<MessageLink.Protocol.ServerDialer?>? dialer = null) =>
        new(RemoteServer.Connector(settings with { PairingCode = null }, token, binding, appVersion, deviceName, log, dialer: dialer), appVersion, log);

    private async Task<IFrameChannel> WatchedAsync(CancellationToken cancellationToken)
    {
        try { return await connector(cancellationToken).ConfigureAwait(false); }
        catch (ServerRestoredException) { Volatile.Write(ref restored, 1); throw; }
        catch (Exception refusal) when (refusal is UnauthorizedAccessException or DeviceNotPairedException) { Volatile.Write(ref refused, 1); throw; }
        catch (CertificateMismatchException) { Volatile.Write(ref certificate, 1); throw; }
    }

    /// <summary>Reads the server's backup, on a connection of its own. Never throws for what a server can answer.</summary>
    public async Task<ServerBackupView> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (disposed) return ServerBackupView.Of(ServerBackupPage.NotReached);
        client?.Dispose();
        Volatile.Write(ref refused, 0); Volatile.Write(ref restored, 0); Volatile.Write(ref certificate, 0);
        var opened = client = new ProtocolClient(WatchedAsync, appVersion, "windows", log: log, protocol: protocol, minProtocol: minProtocol);
        using var cap = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cap.CancelAfter(bound);
        try
        {
            await opened.ConnectAsync(cap.Token).ConfigureAwait(false);
            if (opened.Version is not { } version || version < ProtocolVersion.ServerBackup) return Done(ServerBackupPage.TooOld);
            var status = await new ServerBackupProxy(opened).StatusAsync(cap.Token).ConfigureAwait(false);
            log($"server backup read state={status.State}");
            return new(ServerBackupPage.Ready, status);
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Done(Volatile.Read(ref restored) != 0 ? ServerBackupPage.Restored : Volatile.Read(ref refused) != 0 ? ServerBackupPage.NotPaired
                : Volatile.Read(ref certificate) != 0 ? ServerBackupPage.WrongCertificate
                : failure is BackendException { Failure: not BackendFailure.Unavailable } or ProtocolException ? ServerBackupPage.Failed : ServerBackupPage.NotReached);
        }

        ServerBackupView Done(ServerBackupPage page)
        {
            log($"server backup page={page.ToString().ToLowerInvariant()}");
            client?.Dispose();
            client = null;
            return ServerBackupView.Of(page);
        }
    }

    public void Dispose()
    {
        disposed = true;
        client?.Dispose();
        client = null;
    }
}

/// <summary>Every sentence Settings → Backup says about a server's backup, in plain words.</summary>
internal static class ServerBackupWords
{
    public const string Title = "Backups on your Message Link Server";
    public const string Reading = "Reading the server's backup…";

    /// <summary>
    /// Whether Settings should say anything about a server's backup: the page manages it, so the row is there only when it wants a look, by the
    /// rule the page's Needs attention uses too. A server that didn't answer just now says so elsewhere.
    /// </summary>
    public static bool WantsALook(ServerBackupView view) => view.Page switch
    {
        ServerBackupPage.Ready => view.Status is { } status && ServerBackupStanding.WantsALook(status),
        ServerBackupPage.Restored or ServerBackupPage.NotPaired or ServerBackupPage.WrongCertificate => true,
        _ => false,
    };

    /// <summary>The Settings row's one line for a server's backup.</summary>
    public static string Row(ServerBackupView view, DateTimeOffset now) => view.Page switch
    {
        ServerBackupPage.Ready when view.Status is { } status => Line(status, now),
        ServerBackupPage.TooOld => "Your Message Link Server is too old to back itself up. Update it.",
        ServerBackupPage.Restored => Restored,
        ServerBackupPage.NotPaired => "The server doesn't know this PC any more.",
        ServerBackupPage.WrongCertificate => "The server at the saved address isn't the one this PC paired with.",
        ServerBackupPage.Failed => "The server couldn't say how its backup stands.",
        _ => "Your Message Link Server keeps the backups. It didn't answer just now.",
    };

    public const string Restored = "This server was restored from an earlier backup. Connect to it again.";

    /// <summary>How the server's backup stands, in one line.</summary>
    public static string Line(ServerBackupStatus status, DateTimeOffset now)
    {
        var last = status.LastGood is { } good ? $"Last backup {MessageLink.App.Services.Backup.BackupSettings.When(good, now)} · {MessageLink.App.Services.Backup.BackupSettings.Size(status.Bytes)}" : null;
        return status.State switch
        {
            ServerBackupStates.NoFolder => "Your Message Link Server has no folder for backups yet. Its page says how to give it one.",
            ServerBackupStates.Off => "Your Message Link Server's backups are off.",
            ServerBackupStates.NoPassword => "Your Message Link Server's backups need a password to start.",
            ServerBackupStates.Running => "Your Message Link Server is backing up now.",
            ServerBackupStates.Restoring => "Your Message Link Server is restoring a backup.",
            ServerBackupStates.Failing => "The server's last backup failed. " + ServerBackupStanding.Failure(status.Failure) + (last is null ? "" : " " + last + "."),
            _ when status.Stale => "No backup has worked on your Message Link Server for two days." + (last is null ? "" : " " + last + "."),
            _ => last ?? "Your Message Link Server backs up daily. The first backup runs shortly.",
        };
    }

    /// <summary>Why Back up now did not start.</summary>
    public static string Refusal(string? code) => code switch
    {
        ServerBackupFailures.Busy => "A backup is already running.",
        ServerBackupFailures.NoFolder => "The server has no folder for backups yet. Its page says how to give it one.",
        ServerBackupFailures.NoPassword => "Set a password first.",
        _ => "The backup didn't start.",
    };
}
