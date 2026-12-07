using System.Diagnostics.CodeAnalysis;
using System.Text;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Messenger;
using MessageLink.Client;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;
using MessageLink.Storage;
using MessageLink.Terminal.Connection;

// A picture the window heard handed out before the server's Google helper restarted, asked for after: the new helper
// session has not handed its message out, so its "unavailable" means not yet. The helper runs on the server and the
// window keeps its own media news, so only the connection the server announces tells the window a new session began.
// Real: Google's backend and media backend over a scratch folder, the server's event log, state and dispatcher over the
// in-process wire, and the window's client composition, feed batcher, connection health, media news and a media tile.
// The helper is a stand-in (FakeHelper) the check stops as a crash would; nothing reaches an account or this PC's data.
internal static class HelperRestartPictureChecks
{
    private const string Chat = "google-direct:restart-chat", Message = "google-direct:restart-message";

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-restart-picture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await NotYetAfterRestartAsync(Path.Combine(root, "reconnected"));
            await NotYetWhileReconnectingAsync(Path.Combine(root, "reconnecting"));
            await NotYetAfterHeldRenewalAsync(Path.Combine(root, "renewed"));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private static async Task NotYetAfterRestartAsync(string root)
    {
        await using var server = await Server.StartAsync(root);
        await using var window = await Window.StartAsync(server, Path.Combine(root, "window"));
        await Until(() => server.Google.Helper.IsReady && window.Synced, "Google connected and the window following it");

        // The first helper hands the message out live, and the window hears it.
        server.Say(0, "chat", new { id = "restart-chat", title = "Someone", participants = Array.Empty<object>(), preview = "", at = DateTimeOffset.UtcNow, unread = true, group = false });
        server.Say(0, "message", new { id = "restart-message", chatId = "restart-chat", sender = "p", text = "", at = DateTimeOffset.UtcNow, status = "INCOMING_COMPLETE" });
        await Until(() => window.News.NamedBefore(Chat, [Message], window.News.Sequence), "the window hearing the message handed out");

        // The helper stops as a crash would; the backend starts another from the saved pairing, which has handed nothing out.
        var connected = window.Connections;
        server.Helpers.Started[0].Kill();
        await Until(() => server.Helpers.Started.Count == 2 && window.Connections > connected, "the window hearing Google connected again");

        // The picture is asked for: the new helper answers unavailable, which is not yet, not gone.
        var tile = window.Tile(new MessageAttachment("photo.jpg", "img", "image/jpeg", 10, false, false, false, Id: "google-media:restart-photo"));
        tile.Shown();
        await Until(() => tile.State.Kind is MediaTileKind.NotYet or MediaTileKind.Gone, "the picture's answer");
        Check(tile.State.Kind == MediaTileKind.NotYet && window.GoneRaised == 0,
            $"a picture asked after a helper restart was called {tile.State.Kind} on the last session's word");
        Check(server.Helpers.Started[1].Asked.Contains("ui.mediaRead"), "the new helper was never asked for the picture");
        Console.WriteLine("PASS After the server's Google helper restarts, a picture whose message only the last session handed out is not yet, not gone");

        // The new session hands the message out; asked again, unavailable now means gone.
        server.Say(1, "message", new { id = "restart-message", chatId = "restart-chat", sender = "p", text = "", at = DateTimeOffset.UtcNow, status = "INCOMING_COMPLETE" });
        await Until(() => tile.State.Kind == MediaTileKind.Gone, "the picture asked again once its message was handed out");
        Check(window.GoneRaised == 1, "gone was not raised once");
        Console.WriteLine("PASS Once the new helper session hands the message out, the same answer makes the picture gone");
    }

    // The picture asked between the helper stopping and the backend's own reconnect: the read starts the new helper
    // itself (GoogleMessagesBackend.MediaCallAsync), and its answer can reach the window before any connection does.
    private static async Task NotYetWhileReconnectingAsync(string root)
    {
        await using var server = await Server.StartAsync(root);
        await using var window = await Window.StartAsync(server, Path.Combine(root, "window"));
        await Until(() => server.Google.Helper.IsReady && window.Synced, "Google connected and the window following it");
        server.Say(0, "chat", new { id = "restart-chat", title = "Someone", participants = Array.Empty<object>(), preview = "", at = DateTimeOffset.UtcNow, unread = true, group = false });
        server.Say(0, "message", new { id = "restart-message", chatId = "restart-chat", sender = "p", text = "", at = DateTimeOffset.UtcNow, status = "INCOMING_COMPLETE" });
        await Until(() => window.News.NamedBefore(Chat, [Message], window.News.Sequence), "the window hearing the message handed out");

        // The backend's own reconnect waits well past the check; only the read starts the next helper.
        server.Google.ReconnectPause = TimeSpan.FromMinutes(5);
        var (connected, disconnected) = (window.Connections, window.Disconnections);
        server.Helpers.Started[0].Kill();
        await Until(() => window.Disconnections > disconnected, "the window hearing Google disconnected");

        var tile = window.Tile(new MessageAttachment("photo.jpg", "img", "image/jpeg", 10, false, false, false, Id: "google-media:restart-photo"));
        tile.Shown();
        await Until(() => tile.State.Kind is MediaTileKind.NotYet or MediaTileKind.Gone, "the picture's answer");
        Check(server.Helpers.Started.Count == 2 && server.Helpers.Started[1].Asked.Contains("ui.mediaRead") && window.Connections == connected,
            "the read did not reach a helper it started itself before the window heard a connection");
        Check(tile.State.Kind == MediaTileKind.NotYet && window.GoneRaised == 0,
            $"a picture asked while its helper was reconnecting was called {tile.State.Kind} on the last session's word");
        Console.WriteLine("PASS A picture asked while the server's Google helper reconnects, whose read starts the new helper, is not yet, not gone");
    }

    // Google refuses the sign-in while the window can renew it invisibly, so the refusal is held and nothing is said;
    // the renewal then replaces the helper. A picture asked after the renewal and before anything reconnects reaches the
    // helper its read starts itself, which has handed nothing out. Nothing on the way may say "disconnected".
    private static async Task NotYetAfterHeldRenewalAsync(string root)
    {
        await using var server = await Server.StartAsync(root);
        await using var window = await Window.StartAsync(server, Path.Combine(root, "window"));
        await Until(() => server.Google.Helper.IsReady && window.Synced, "Google connected and the window following it");
        server.Say(0, "chat", new { id = "restart-chat", title = "Someone", participants = Array.Empty<object>(), preview = "", at = DateTimeOffset.UtcNow, unread = true, group = false });
        server.Say(0, "message", new { id = "restart-message", chatId = "restart-chat", sender = "p", text = "", at = DateTimeOffset.UtcNow, status = "INCOMING_COMPLETE" });
        await Until(() => window.News.NamedBefore(Chat, [Message], window.News.Sequence), "the window hearing the message handed out");

        // The keeper listens for refusals, so the notice is held while it renews (GoogleSignInKeeper). Nothing reconnects
        // by itself meanwhile: only the read does.
        server.Google.SignInRefused += (_, _) => { };
        server.Google.ReconnectPause = TimeSpan.FromMinutes(5);
        var (connected, disconnected, refused, told) = (window.Connections, window.Disconnections, window.Refusals, window.GoogleResyncs);
        server.Say(0, "connection", new { state = "signed_out", reason = "ping" });
        await Until(() => server.Google.SignInHeld, "the refusal held for the renewal");

        // The renewal the keeper runs: the saved pairing kept, only the sign-in new.
        await server.Google.SignInAsync(new Dictionary<string, string>(), new Progress<string>(), CancellationToken.None, renewOnly: true);
        Check(!server.Google.SignInExpired && server.Helpers.Started.Count == 2 && server.Helpers.Started[1].Asked.Contains("reauthenticate"),
            "the held sign-in was not renewed");
        // The window hears the swap before it reads. The server's events and its answers travel apart, and only the
        // first is this backend's to order: the read must start a helper, connect it and ask the phone before it answers.
        await Until(() => window.GoogleResyncs > told, "the window hearing Google's helper replaced");

        var tile = window.Tile(new MessageAttachment("photo.jpg", "img", "image/jpeg", 10, false, false, false, Id: "google-media:restart-photo"));
        tile.Shown();
        await Until(() => tile.State.Kind is MediaTileKind.NotYet or MediaTileKind.Gone, "the picture's answer");
        Check(server.Helpers.Started.Count == 3 && server.Helpers.Started[2].Asked.Contains("ui.mediaRead") && window.Connections == connected,
            "the read did not reach a helper it started itself before the window heard a connection");
        Check(tile.State.Kind == MediaTileKind.NotYet && window.GoneRaised == 0,
            $"a picture asked after a held sign-in renewal was called {tile.State.Kind} on the last session's word");
        Check(window.Disconnections == disconnected && window.Refusals == refused, "the window was told Google disconnected during a held renewal");
        Console.WriteLine("PASS A picture asked after a held Google sign-in renewal, whose read starts the new helper, is not yet, not gone, and nothing says disconnected");
    }

    private static void Check(bool value, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HelperRestartPictureChecks.cs:{line} {what}");
    }

    // The server: Google's backend with stand-in helpers, its feed into the event log under Google's scope as the server
    // composition runs it, its media through the media backend, and a state that says Google is connected.
    private sealed class Server : IAsyncDisposable
    {
        private readonly List<IFrameChannel> open = [];
        private readonly ProtocolServices services;
        private readonly StatePublisher publisher;
        public FakeHelper Helpers { get; }
        public EventLog Log { get; }
        public GoogleMessagesBackend Google { get; }

        private Server(string root)
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new GoogleSessionProfile(protector, slot);
            Google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            // Each helper says hello and connects; it has handed nothing out, so a picture is unavailable, and the page a
            // re-learn would read does not carry it.
            Helpers = new FakeHelper((method, _, _) => method switch
            {
                "hello" => Task.FromResult<object?>(new { protocol = 7 }),
                "ui.mediaRead" => throw new InvalidOperationException("media_unavailable"),
                "ui.mediaRelearn" => Task.FromResult<object?>(new { outcome = "missing" }),
                "ui.chatList" => Task.FromResult<object?>(Array.Empty<object>()),
                // A renewal Google accepts hands back the same pairing.
                "reauthenticate" => Task.FromResult<object?>(new { mobile = new { userID = "synthetic-device", sourceID = "synthetic-account" } }),
                _ => Task.FromResult<object?>(new { }),
            });
            Google.Helper.Launcher = Helpers;
            Log = new EventLog(new Scoped(Google));
            var state = MlinkSessionChecks.Host.State with { Scopes = [new ScopeState(ProviderScopes.Google, true, true)] };
            publisher = new StatePublisher(Log, () => state, TimeSpan.FromHours(1));
            services = new ProtocolServices(Chats: Google, Events: Log, State: publisher,
                Media: new GoogleMediaBackend(Google, tokens, new MediaDiskCache(Path.Combine(root, "media.db"), protector)));
        }

        public static async Task<Server> StartAsync(string root)
        {
            Directory.CreateDirectory(root);
            var server = new Server(root);
            var session = server.Google.Files.SessionFile;
            Directory.CreateDirectory(Path.GetDirectoryName(session)!);
            await File.WriteAllBytesAsync(session, await new StateImportChecks.Protector().ProtectAsync(Encoding.UTF8.GetBytes("{\"mobile\":{\"userID\":\"synthetic-device\",\"sourceID\":\"synthetic-account\"}}")));
            server.publisher.Start();
            server.Log.Start();
            return server;
        }

        // An event the nth helper sends of its own accord.
        public void Say(int helper, string kind, object data) => Helpers.Started[helper].Emit(kind, data);

        public Task<IFrameChannel> Connect(CancellationToken cancellationToken)
        {
            // A bare dispatcher over the window's ports: what is checked is the picture a restart draws.
            var (client, server) = LoopbackChannel.CreatePair();
            _ = new ProtocolDispatcher(server, services, "0.0.0-test", null, _ => { }).Start();
            lock (open) open.Add(client);
            return Task.FromResult(client);
        }

        public async ValueTask DisposeAsync()
        {
            lock (open) foreach (var channel in open) channel.Close();
            await Google.StopAsync();
            publisher.Dispose();
            Log.Dispose();
            Google.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }

        // Every provider's feed runs under its scope (ServerComposition), so its connection names Google.
        private sealed class Scoped(IRealtimeFeed feed) : IRealtimeFeed
        {
            public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) =>
                CompositeRealtimeFeed.KeepRunningAsync(ProviderScopes.Google, feed, receive, cancellationToken);
        }
    }

    // The window as a client of the server: the client composition over the server's proxies, the list and the feed
    // batcher its sync runs, its feed seen by connection health first, and its media news fed as the window feeds it
    // (App.IncomingPhotos).
    private sealed class Window : IAsyncDisposable
    {
        private readonly ServerLink link;
        private readonly ComposedClient composed;
        private readonly FeedBatcher batcher;
        private readonly StateIdentity identity;
        private readonly ChatListViewModel list;
        private readonly Loop loop = new();
        private readonly MediaProxy media;
        private int connections, disconnections, refusals, googleResyncs, resyncs;
        public MediaNews News { get; } = new();
        public ConnectionHealth Health { get; } = new();
        private readonly List<string> lines = [];
        public int GoneRaised;
        // Google's connections, disconnections, refused sign-ins and resyncs the window has heard, once its media news has.
        public int Connections => Volatile.Read(ref connections);
        public int Disconnections => Volatile.Read(ref disconnections);
        public int Refusals => Volatile.Read(ref refusals);
        public int GoogleResyncs => Volatile.Read(ref googleResyncs);

        private sealed class Counted(IRealtimeFeed inner, Window window) : IRealtimeFeed
        {
            public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) =>
                inner.RunAsync((change, token) =>
                {
                    if (change.Scope == ProviderScopes.Google && change.Kind == RealtimeKind.Connected) Interlocked.Increment(ref window.connections);
                    if (change.Scope == ProviderScopes.Google && change.Kind == RealtimeKind.Disconnected) Interlocked.Increment(ref window.disconnections);
                    if (change.Scope == ProviderScopes.Google && change.Kind == RealtimeKind.AuthenticationRequired) Interlocked.Increment(ref window.refusals);
                    if (change.Scope == ProviderScopes.Google && change.Kind == RealtimeKind.ResyncRequired) Interlocked.Increment(ref window.googleResyncs);
                    return receive(change, token);
                }, cancellationToken);
        }
        // The list has been read whole once: the window follows the server's feed.
        public bool Synced => Volatile.Read(ref resyncs) > 0;

        private Window(Server server, string folder)
        {
            Directory.CreateDirectory(folder);
            var cache = new ServerStateCache();
            var client = new ProtocolClient(server.Connect, "0.0.0-test", "window", cache: cache)
            {
                ReconnectDelay = TimeSpan.FromMilliseconds(5), MaxReconnectDelay = TimeSpan.FromMilliseconds(40), CallRetryInterval = TimeSpan.FromMilliseconds(5),
            };
            link = new ServerLink(client, cache, "restart-picture-server", "the test server", false);
            var messaging = new MessagingProxy(client, link.State);
            identity = new StateIdentity(link.State);
            media = new MediaProxy(client, link.State);
            var ports = ClientPorts.Over(client, link.State, messaging, media, identity);
            composed = ClientComposition.Compose(ports, new ClientRows.Replica(client, new ScheduledProxy(client)), ClientLayout.Window(folder, link.ServerId),
                new ClientHost
                {
                    Protector = new MlinkSessionChecks.Scrambling(),
                    Dispatcher = loop,
                    Log = Note,
                    Reading = () => new PrivateReading(PrivateReading.All),
                    List = new(ReadsAhead: false, ReadHere: ReadHereRole.Keeps),
                });
            // The list reads the server's conversations as they stand: this server keeps no whole history for a replica to follow.
            list = new ChatListViewModel(new InboxState(messaging, composed.PrivateState, composed.Merges, composed.Labels, composed.ComposerDrafts, composed.ReadHereMarks), merges: composed.Merges, labels: composed.Labels, drafts: composed.ComposerDrafts);
            // The window's feed passes its media news, then connection health (App's IRealtimeFeed); applied batches wake
            // the waiting pictures (App.IncomingPhotos).
            batcher = new FeedBatcher(new ConnectionHealthFeed(new Counted(News.Watching(ports.Events), this), Health), list.Inbox, composed.Outbox, loop, messaging, Note) { ResyncDelay = TimeSpan.FromMilliseconds(20) };
            batcher.BatchApplied += (_, batch) => News.Applied(batch);
            batcher.ListResynced += (_, _) => Interlocked.Increment(ref resyncs);
            link.State.StateChanged += (_, _) => batcher.ConnectionChanged();
        }

        public static async Task<Window> StartAsync(Server server, string folder)
        {
            var window = new Window(server, folder);
            await window.loop.InvokeAsync(() => window.list.RefreshChosenAsync());
            window.batcher.Start();
            return window;
        }

        public MediaTile<Pic> Tile(MessageAttachment attachment)
        {
            var tile = new MediaTile<Pic>(attachment, () => (Chat, [Message]), News, false, new Pictures(media), TimeProvider.System,
                DateTimeOffset.UtcNow.AddMinutes(-1), Note);
            tile.Gone += (_, _) => Interlocked.Increment(ref GoneRaised);
            return tile;
        }

        private void Note(string line) { lock (lines) lines.Add(line); }

        public async ValueTask DisposeAsync()
        {
            await batcher.StopAsync(TimeSpan.FromSeconds(2));
            batcher.Dispose();
            list.Dispose();
            composed.Dispose();
            identity.Dispose();
            await link.DisposeAsync();
        }
    }

    // The window's decoder stands aside: a picture is its bytes, read through the window's media proxy.
    private sealed class Pictures(IMediaReader reader) : IPictureSource<Pic>
    {
        public bool TryGet(MessageAttachment attachment, [MaybeNullWhen(false)] out Pic picture) { picture = null; return false; }
        public void Put(MessageAttachment attachment, Pic picture) { }
        public async Task<Pic> LoadAsync(MessageAttachment attachment, CancellationToken token) =>
            new(Convert.ToHexString(await reader.ReadImageAsync(attachment, token, inline: true)));
        public Task CheckScopeAsync(CancellationToken token) => Task.CompletedTask;
        public bool ScopeRecentlyChecked => true;
        public int Generation => 0;
    }

    // The window's interface thread: one action at a time.
    private sealed class Loop : IUiDispatcher
    {
        private readonly SemaphoreSlim turn = new(1, 1);
        public async Task InvokeAsync(Func<Task> action)
        {
            await turn.WaitAsync();
            try { await action(); }
            finally { turn.Release(); }
        }
    }
}
