using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// The window's connection to its server: the connection itself and the server's pushed state as this client holds it, the port set filled from them
/// (<see cref="ClientPorts.Over"/>), and what only a server has besides (its scheduled sends, its quit, its restart, the composer's edits). There is no server
/// in this process: the other half is a <see cref="LocalLink"/> to this PC's own <c>MessageLinkServer.exe</c>, or a server on the network (ProtocolSeams.Local.cs).
/// </summary>
internal sealed partial class ProtocolSeams : IDisposable
{
    private readonly ClientStateWiring clientState;
    private readonly StateIdentity identity;

    private ProtocolSeams(ProtocolClient client, LocalLink? link, ServerStateCache state, MessagingProxy messaging, ClientPorts ports, StateIdentity identity,
        ClientStateWiring clientState)
    {
        Client = client; Link = link; State = state;
        Messaging = messaging; Ports = ports;
        this.identity = identity; this.clientState = clientState;
        ComposerActivity = new ComposerActivityProxy(client);
        HelperRestarter = new HelperRestartProxy(client);
        ServerShutdown = new ServerShutdownProxy(client);
        Scheduled = new ScheduledProxy(client);
    }

    /// <summary>The connection every proxy calls through. It is also what reports the outcome of a send whose answer was lost (<see cref="IOperationOutcomes"/>).</summary>
    public ProtocolClient Client { get; }
    /// <summary>The link to the server this client attaches to or starts, with <c>local</c>; null with the loopback, whose host is in this process.</summary>
    public LocalLink? Link { get; }
    /// <summary>The server's pushed state as the client holds it: what the proxies' synchronous members and the account proxies answer from.</summary>
    public ServerStateCache State { get; }
    /// <summary>Every port the window asks of the server, as the proxies over <see cref="Client"/> and <see cref="State"/>.</summary>
    public ClientPorts Ports { get; }
    /// <summary>The messaging proxy the port set holds, for what only a server is asked: returning an archived conversation to the inbox as a message arrives.</summary>
    public MessagingProxy Messaging { get; }
    /// <summary>A conversation this PC follows from the server as its copy holds it (ConversationCache.ServerCopy): the conversation view draws it from this one copy.</summary>
    public ServerHistoryCopy? ServerCopy(string chatId) =>
        Messaging.Copies.Snapshot(chatId) is { } held ? new ServerHistoryCopy(held.Messages, held.MoreOlder, held.Cursor) : null;
    /// <summary>The composer's edits, throttled and sent without waiting.</summary>
    public ComposerActivityProxy ComposerActivity { get; }
    /// <summary>Connection health's Restart, asked of the server.</summary>
    public HelperRestartProxy HelperRestarter { get; }
    /// <summary>Asks a server this window started to stop, from Quit (<see cref="LocalQuit"/>).</summary>
    public IServerShutdown ServerShutdown { get; }
    /// <summary>The server's scheduled sends (<c>scheduled.*</c>): what <see cref="ScheduledServerLink"/> commands them through.</summary>
    public ScheduledProxy Scheduled { get; }
    /// <summary>
    /// Which server this client's replica of the shared state belongs to (<see cref="ReplicatedStateStore.ServerIdOf"/>): <c>local</c>, or the pinned fingerprint of a
    /// server on the network. The replica's folder is named after it.
    /// </summary>
    public string ServerId { get; private init; } = ReplicatedStateStore.LocalServer;

    /// <summary>The cache of the video stills this client makes (<see cref="ClientVideoStills"/>), for Clear pictures; null when it makes none.</summary>
    public MessageLink.Storage.MediaDiskCache? StillsCache { get; private init; }

    /// <summary>
    /// The client half over any connection. <paramref name="refreshServer"/> asks a server in this process to read the identity again at once; a client of
    /// another process gives none and relies on the host following its own files and refreshing itself when a sign-in ends.
    /// </summary>
    public static ProtocolSeams Over(ProtocolClient client, ServerStateCache state, IStateProtector protector, PrivateReading reading,
        Func<CancellationToken, Task<ServerIdentity?>>? refreshServer, LocalLink? link = null, string? serverId = null,
        ClientVideoStills? stills = null)
    {
        var messaging = new MessagingProxy(client, state, log: AppLog.Write);
        // A picture the window itself drafted is the client's own (DraftMediaStore), so it answers for that before the server is asked. So is a
        // still made from a video, given a client that makes them (a server's: CreateLocal).
        var media = new MediaProxy(client, state, attachment => DraftMediaStore.TryRead(attachment.SourceUrl, out _),
            draftBytes: attachment => DraftMediaStore.TryRead(attachment.SourceUrl, out var bytes) ? bytes : null, stills: stills is null ? null : stills.Answer);
        // The first frame draws from this PC's memory of the last identity, never from the server's first state.
        var identity = new StateIdentity(state, new LastKnownIdentity(ClientLayout.WindowIdentity(AppPaths.DataRoot), protector), AppLog.Write,
            // A sign-in the window just saw finish reaches a host in this process through its own port, not by waiting for the host's next look.
            refreshServer);
        return new ProtocolSeams(client, link, state, messaging, ClientPorts.Over(client, state, messaging, media, identity), identity,
            // What the server acts on and only this client knows, stated to it (client.state): once now, and whenever one of the four changes.
            new ClientStateWiring(client, reading)) { ServerId = serverId ?? ReplicatedStateStore.LocalServer, StillsCache = stills?.Cache };
    }

    public void Dispose()
    {
        clientState.Dispose();
        identity.Dispose();
        // The one other port the port set made with a lifetime: its handler on the pushed state.
        (Ports.CaughtUp as IDisposable)?.Dispose();
        Link?.Dispose();
    }
}
