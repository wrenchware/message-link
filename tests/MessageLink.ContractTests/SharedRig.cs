using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using static ProtocolTransportChecks;

// The shared-state suites' one test server and the clients composed over it. The server is a real dispatcher over
// loopback pairs, one per connection, sharing an event log and a store that outlive any connection, as a server process
// does; a client is composed by the client composition, as the window and mlink compose theirs, over a ProtocolClient
// that reconnects, with its event feed held as the window holds it. Each client reaches the server through a door of
// its own, which a check can cut and mend. Nothing touches a provider, an account or the person's data.
internal static class SharedRig
{
    internal const string LocalKey = "google-direct:synthetic-device";
    internal static readonly string Profile = NotificationIdentity.ProfileOf(LocalKey)!;

    internal sealed class Folder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-shared-" + Guid.NewGuid().ToString("N"));
        public Folder() => Directory.CreateDirectory(Path);
        public string Sub(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(Path, true); } catch (IOException) { }
        }
    }

    internal sealed class Idle : IRealtimeFeed
    {
        public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }

    internal sealed class Lines
    {
        private readonly List<string> lines = [];
        public void Add(string line) { lock (lines) lines.Add(line); }
        public bool Has(string pattern) { lock (lines) return lines.Any(line => Regex.IsMatch(line, pattern)); }
        public int Count(string pattern) { lock (lines) return lines.Count(line => Regex.IsMatch(line, pattern)); }
        public IReadOnlyList<string> All { get { lock (lines) return [.. lines]; } }
    }

    internal sealed class Tokens(string? key) : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(key);
    }

    internal sealed class Chats(IReadOnlyList<ChatSummary> chats) : IChatReader
    {
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chats.Single(chat => chat.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(chats, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    // The conversations the port set's reader gives: whatever the check puts there, read at each call, so a check can
    // give them after the client is composed.
    internal sealed class Provided : IChatReader
    {
        public volatile IChatReader Inner = new Chats([]);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Inner.GetChatAsync(chatId, cancellationToken);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Inner.GetChatsAsync(olderThan, cancellationToken);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
    }

    // The interface thread as far as the composition asks for one (the outbox applies a lost answer's outcome there):
    // at once, on the caller's thread.
    internal sealed class AtOnce : IUiDispatcher
    {
        public Task InvokeAsync(Func<Task> action) => action();
    }

    // The store's clock: the system's, unless a check sets the moment.
    internal sealed class StoreClock : TimeProvider
    {
        private long ticks = -1;
        public DateTimeOffset Now
        {
            get => Interlocked.Read(ref ticks) is var held and >= 0 ? new DateTimeOffset(held, TimeSpan.Zero) : TimeProvider.System.GetUtcNow();
            set => Interlocked.Exchange(ref ticks, value.UtcTicks);
        }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ---- The server ----

    // A server that outlives its connections: its shared store and the snoozes over it (or, standing in for a server
    // from before protocol 3, a snooze file store), served by a dispatcher per connection that speaks at most
    // `Highest`.
    internal sealed class TestServer : IDisposable
    {
        private readonly List<IFrameChannel> open = [];
        private int stores;
        private string profile = Profile;
        public Folder Folder { get; } = new();
        public EventLog Log { get; private set; } = new(new Idle());
        public Lines Lines { get; } = new();
        public ProtocolCallStats Served { get; }
        public StoreClock Clock { get; } = new();
        public SharedStateStore Store { get; private set; }
        /// <summary>The file of the store now served.</summary>
        public string StorePath { get; private set; } = "";
        public IChatSnoozes Snoozes { get; }
        public int Highest { get; set; } = ProtocolVersion.Current;
        /// <summary>What a connection's dispatcher serves state.* with; the store unless a test stands
        /// between.</summary>
        public ISharedState? Serving { get; set; }
        /// <summary>A connection made from now on is served by a server without the store, which answers state.* not
        /// supported and has no shared change to send: turned on, the event log starts again.</summary>
        public bool KeepsNone
        {
            get => keepsNone;
            set
            {
                if (value && !keepsNone) RestartLog();
                keepsNone = value;
            }
        }
        private volatile bool keepsNone;
        /// <summary>What a connection's dispatcher serves media.read with (the saved photos); none unless a check gives
        /// one.</summary>
        public IMediaReader? Media { get; set; }
        /// <summary>The Voice accounts port and the host's word of an account ended that a connection's dispatcher
        /// serves; none unless a check gives them.</summary>
        public IGoogleVoiceAccounts? VoiceAccounts { get; set; }
        public Action<string, string?>? AccountEnded { get; set; }
        public volatile bool Down;

        /// <param name="snoozes">What serves snoozes.*: by default the store's rows (a server of this version), or a
        /// file store (one from before protocol 3).</param>
        public TestServer(Func<TestServer, IChatSnoozes>? snoozes = null)
        {
            Served = new ProtocolCallStats("protocol served", Lines.Add);
            Store = Replace();
            Snoozes = snoozes?.Invoke(this) ?? SharedChatSnoozes.Over(Store, new NoSnoozes());
        }

        /// <summary>A store in a file of its own: a new epoch, as a server whose shared.db was made anew (its snoozes
        /// stay over the first).</summary>
        public SharedStateStore Replace()
        {
            StorePath = Path.Combine(Folder.Path, "store-" + Interlocked.Increment(ref stores), SharedStateStore.FileName);
            Store = new SharedStateStore(StorePath, new ClientProtector(), Lines.Add, Clock);
            UseProfile(profile);
            return Store;
        }

        /// <summary>The profile the server files keys under from now on (another Google pairing).</summary>
        public void UseProfile(string filedUnder)
        {
            profile = filedUnder;
            Store.Attach(change =>
            {
                Log.AppendShared(change);
                Interlocked.Exchange(ref committed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            }, _ => Task.FromResult<string?>(filedUnder));
        }

        // Completed by the store's next commit (its continuations run outside the store's gate).
        private TaskCompletionSource committed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The host's rows once <paramref name="holds"/> says they hold what a check waits for: read now, then
        /// again after each commit the store makes.</summary>
        public async Task<IReadOnlyList<SharedRow>> RowsWhenAsync(Func<IReadOnlyList<SharedRow>, bool> holds, string what)
        {
            while (true)
            {
                // Taken before the read, so a commit made during it is not missed.
                var next = Volatile.Read(ref committed).Task;
                var rows = await RowsAsync();
                if (holds(rows)) return rows;
                await Within(next, what);
            }
        }

        /// <summary>The server started again: another event log, so a client's feed cannot resume and is handed a
        /// resync. The store is the same file.</summary>
        public void RestartLog()
        {
            Log.Dispose();
            Log = new EventLog(new Idle());
        }

        public Task<IFrameChannel> Connect(CancellationToken cancellationToken)
        {
            if (Down) return Task.FromException<IFrameChannel>(new IOException("Nothing is listening."));
            var (client, server) = LoopbackChannel.CreatePair();
            var services = new ProtocolServices(Events: Log, SharedState: KeepsNone ? null : Serving ?? Store, Snoozes: Snoozes, Media: Media, VoiceAccounts: VoiceAccounts, AccountEnded: AccountEnded);
            _ = new ProtocolDispatcher(server, services, "0.0.0-test", Served, Lines.Add) { HighestProtocol = Highest }.Start();
            lock (open)
            {
                // Taken down while this one was being made (Down, then Sever): it ends with the rest, rather than
                // outliving the Sever that missed it.
                if (Down)
                {
                    client.Close();
                    return Task.FromException<IFrameChannel>(new IOException("Nothing is listening."));
                }
                open.Add(client);
            }
            return Task.FromResult(client);
        }

        /// <summary>Every connection ends under its client, as a server that stopped or a network that
        /// dropped.</summary>
        public void Sever()
        {
            lock (open)
            {
                foreach (var channel in open) channel.Close();
                open.Clear();
            }
        }

        public async Task<IReadOnlyList<SharedRow>> RowsAsync() => (await Store.SyncAsync(new StateSyncParams())).Rows;

        public void Dispose()
        {
            Sever();
            Log.Dispose();
            Folder.Dispose();
        }

        private sealed class NoSnoozes : IChatSnoozes, IChatSnoozeFiles
        {
            public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
            public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatSnooze>>([]);
            public Task<ChatSnoozeFiles> ReadAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ChatSnoozeFiles([], 0));
        }
    }

    // One client's way to a server, which a check can cut (its connections close and it reaches nothing) and mend:
    // changes made while cut are made from the rows it held before.
    internal sealed class Door(Func<CancellationToken, Task<IFrameChannel>> connect, bool cut = false)
    {
        private readonly List<IFrameChannel> channels = [];
        private volatile bool cut = cut;

        public async Task<IFrameChannel> ConnectAsync(CancellationToken cancellationToken)
        {
            if (cut) throw new IOException("Cut off.");
            var channel = await connect(cancellationToken);
            lock (channels)
            {
                // Cut while this one was being made: it closes too, rather than outliving the Cut that missed it.
                if (cut)
                {
                    channel.Close();
                    throw new IOException("Cut off.");
                }
                channels.Add(channel);
            }
            return channel;
        }

        public void Cut()
        {
            cut = true;
            lock (channels)
            {
                foreach (var channel in channels) channel.Close();
                channels.Clear();
            }
        }

        public void Mend() => cut = false;
    }

    // ---- A client ----

    // A client of the server as the client composition composes one (ClientComposition.Compose, as the window and mlink
    // call it): its replica, every store over it with its files beside it, and the conversation list's reader over the
    // port set's conversations, which the check gives (Conversations). Each part is made when the check first asks for
    // it, as in the window. Its event feed is held as the window holds it, and Calls counts what it asked of the
    // server, as the app's `protocol calls` lines do.
    internal class TestClient : IDisposable
    {
        private readonly CancellationTokenSource feedStop = new();
        private readonly Task feed;
        private readonly IDisposable[] lifetimes;
        private readonly Door door;
        public Lines Lines { get; } = new();
        public ProtocolCallStats Calls { get; }
        public ProtocolClient Client { get; }
        public ComposedClient Composed { get; }
        public IAccessTokenStore Tokens { get; }
        /// <summary>The conversations the port set's reader gives: none until the check puts its own there.</summary>
        public Provided Conversations { get; } = new();
        /// <summary>The folder beside the replica that its fallback files are in.</summary>
        public string FilesFolder { get; }
        /// <summary>What the stores read the replica through, when the client was composed with a wrapper of it (the
        /// checks' own, at the shared-rows seam).</summary>
        public IPrivateStateStore? Wrapped { get; private set; }
        /// <summary>The shared-rows adapter, when the client was composed over it.</summary>
        public ReplicaAdapter Adapter => (ReplicaAdapter)(Wrapped ?? throw new InvalidOperationException("This client was composed with no adapter."));

        /// <summary>A client of <paramref name="server"/> behind a door of its own (<paramref name="startCut"/>: cut
        /// from the start, so its stores load and change before any connection, and Mend lets the first one
        /// come).</summary>
        public TestClient(TestServer server, string folder, bool startCut = false, string localKey = LocalKey, ClientLayout? layout = null,
            IMessageSender? sender = null, IServerIdentity? identity = null, IChatReader? chats = null, TimeProvider? clock = null, SavedPhotos? photos = null,
            PrivateReading? reading = null, bool drawsReadHere = false, TimeSpan? readHereDelay = null, bool adapter = false,
            Func<ReplicatedStateStore, IPrivateStateStore>? wrap = null, IStateProtector? protector = null)
            : this(new Door(server.Connect, startCut), folder, localKey, layout, sender, identity, chats, clock, photos, reading, drawsReadHere, readHereDelay,
                adapter ? Adapted : wrap, protector: protector) { }

        private static IPrivateStateStore Adapted(ReplicatedStateStore replica) => new ReplicaAdapter(replica);

        /// <summary>A client of a server of the check's own, reached through <paramref name="connect"/>, speaking at
        /// most <paramref name="protocol"/>, with its scheduled commands as <paramref name="commands"/> makes them over
        /// the protocol's own.</summary>
        public TestClient(Func<CancellationToken, Task<IFrameChannel>> connect, string folder, int protocol = ProtocolVersion.Current,
            Func<IScheduledCommands, IScheduledCommands>? commands = null, IMessageSender? sender = null, TimeProvider? clock = null, bool drawsReadHere = false,
            TimeSpan? readHereDelay = null)
            : this(new Door(connect), folder, LocalKey, null, sender, null, null, clock, null, null, drawsReadHere, readHereDelay, null, protocol, commands) { }

        private TestClient(Door door, string folder, string localKey, ClientLayout? layout, IMessageSender? sender, IServerIdentity? identity, IChatReader? chats,
            TimeProvider? clock, SavedPhotos? photos, PrivateReading? reading, bool drawsReadHere, TimeSpan? readHereDelay, Func<ReplicatedStateStore, IPrivateStateStore>? wrap,
            int protocol = ProtocolVersion.Current, Func<IScheduledCommands, IScheduledCommands>? commands = null, IStateProtector? protector = null)
        {
            this.door = door;
            FilesFolder = folder;
            Tokens = new Tokens(localKey);
            if (chats is not null) Conversations.Inner = chats;
            Calls = new ProtocolCallStats("protocol calls", Lines.Add);
            // The rig's server stands in for older ones (TestServer.Highest) to keep the paths other issues still own covered;
            // a client's own floor (ProtocolVersion.OldestServer) is ProtocolTransportChecks'.
            Client = new ProtocolClient(door.ConnectAsync, "0.0.0-test", stats: Calls, log: Lines.Add, protocol: protocol, minProtocol: ProtocolVersion.Original)
            {
                ReconnectDelay = TimeSpan.FromMilliseconds(5), MaxReconnectDelay = TimeSpan.FromMilliseconds(40), CallRetryInterval = TimeSpan.FromMilliseconds(5),
            };
            // The port set as a server's proxies fill it (ClientPorts.Over), with the check's own conversations, sender
            // and identity, and its profile key: the test server serves the shared state and the snoozes, nothing
            // pushes a state, and the proxies call nothing until asked.
            var state = new ServerStateCache();
            var messaging = new MessagingProxy(Client, state);
            // One identity over the pushed state, the port set's unless the check gives its own; the rig lets go of it
            // and the caught-up feed, as mlink does.
            var ownIdentity = new StateIdentity(state);
            var ports = ClientPorts.Over(Client, state, messaging, new MediaProxy(Client, state), ownIdentity) with
            {
                Reader = Conversations,
                // Its feed waits as the checks need before it subscribes again, as mlink's does.
                Events = new RealtimeFeedProxy(Client, state) { RetryDelay = TimeSpan.FromMilliseconds(20) },
                Sender = sender ?? messaging,
                Identity = identity ?? ownIdentity,
                AccessTokens = Tokens,
            };
            var scheduled = new ScheduledProxy(Client);
            var host = new ClientHost
            {
                Protector = protector ?? new ClientProtector(),
                Dispatcher = new AtOnce(),
                Log = Lines.Add,
                Clock = clock ?? TimeProvider.System,
                Reading = () => reading ?? new PrivateReading(PrivateReading.All),
                SavedPhotos = () => photos,
                // The list draws what the window's does, without the read-ahead, so a check counts only the reads it
                // makes.
                List = new(ReadsAhead: false, ReadHere: drawsReadHere ? ReadHereRole.Keeps : ReadHereRole.None),
                ReadHereWriteDelay = readHereDelay,
            };
            Composed = ClientComposition.Compose(ports, new ClientRows.Replica(Client, commands?.Invoke(scheduled) ?? scheduled),
                layout ?? ClientLayout.Window(folder, ReplicatedStateStore.LocalServer) with { CarryFrom = null }, host,
                wrap is null ? null : replica => Wrapped = wrap(replica));
            // Made at once, as every client of a server makes it at its start.
            _ = Composed.Replica;
            // The port set's feed, held as the window holds it: the subscription that brings another device's commits.
            feed = Composed.Ports.Events.RunAsync((_, _) => Task.CompletedTask, feedStop.Token);
            lifetimes = ports.CaughtUp is IDisposable caughtUp ? [ownIdentity, caughtUp] : [ownIdentity];
        }

        public ReplicatedStateStore Replica => Composed.Replica!;
        public PrivateState State => Composed.PrivateState;
        public ReplicaPreferenceSource Source => Composed.PreferenceSource!;
        public ReplicaChatPreferences Preferences => Composed.ReplicaChatPreferences!;
        public ReplicaContactNames Names => Composed.ReplicaContactNames!;
        public ReplicaChatSnoozes Snoozes => Composed.ReplicaChatSnoozes!;
        public MergedConversations Merges => Composed.Merges;
        public LabelStore Labels => Composed.Labels;
        public ReadHereMarks Marks => Composed.ReadHereMarks ?? throw new InvalidOperationException("This client's list draws no read-here marks.");
        public SavedMessages Saved => Composed.SavedMessages;
        public SharedListChanges Followers => Composed.Followers!;
        public ScheduledServerLink Link => Composed.Scheduled!;
        public Outbox Outbox => Composed.Outbox;
        /// <summary>The conversation list's reader, which also wires what follows another device's changes.</summary>
        public IChatReader Reader => Composed.Reader;

        public void Cut() => door.Cut();
        public void Mend() => door.Mend();

        public Task SyncedAsync(int times = 1) => Until(() => Lines.Count("^shared sync reset=") >= times, "a sync");

        /// <summary> A connection after the one numbered <paramref name="after"/> has settled: its first sync is
        /// applied, and the stores read the server's rows. The view must show that connection up: its number moves
        /// before it is, and in between the view is the one with none, settled by the connection before.
        /// </summary>
        public Task ConnectedAsync(int after) => Until(async () => Client.ConnectionNumber > after
            && (await Replica.ServerKnownAsync()) is { Connected: not null, Settling: false }, "a connection to settle");

        /// <summary>Nothing of this device's waits for the server.</summary>
        public Task SettledAsync(string what) => Until(async () => await Replica.PendingCountAsync() == 0, what);

        public virtual void Dispose()
        {
            feedStop.Cancel();
            try { feed.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            Composed.Dispose();
            foreach (var lifetime in lifetimes) lifetime.Dispose();
            Client.Dispose();
        }
    }
}
