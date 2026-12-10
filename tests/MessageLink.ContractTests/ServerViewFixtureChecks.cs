using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using static ProtocolSharedPreferenceChecks;
using static SharedRig;
using static ProtocolTransportChecks;

// The server view's safety net: what each caller of the replica's knowledge of its server answers, and which events it
// heard, in every state a connection passes through, for a first launch, recorded in FixtureFiles. The knowledge is the
// server view (ServerView: read now or known, with the knowledge and version events), and every line holds for it, the
// moment included where a new connection the replica has not been told of yet is up.
//
// The callers, composed as the window composes them over one replica (ClientPortRegistrations.AddLocal):
// - whether a row is kept (Shares), for a row of each category that came at 2, 3 and 7;
// - the shared private-reading follower (rows or unknown). The events: the replica's knowledge and version events, and
// what the callers that follow them raise or do (the scheduled-send link's RowsChanged, the follower's looks), counted
// from one recorded state to the next.
//
// The scenario is a launch that meets a server: cold (no connection, before any settle this run, the stored version
// read); connected and not yet told (asked inside the client's own Connected event, before the replica's turn); told
// and not settled (the first sync held at the server); settled; warm (the connection gone after a settle); and the
// same server again, untold and then settled.
internal static class ServerViewFixtureChecks
{
    public static async Task RunAsync()
    {
        FixtureFiles.Same("server-view-first.txt", await RunScenarioAsync("first"));
        Console.WriteLine("PASS Server view: every caller answers and reacts as recorded in each state of a first launch, with no version heard before");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerViewFixtureChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // ---- A server whose shared state and connections the check decides ----

    // The harness's server, whose shared state and connections the check decides: state.* is served through this,
    // which can hold a sync.
    private sealed class ViewServer : ISharedState, IDisposable
    {
        private readonly HarnessServer host = new();
        private TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Folder Folder { get; } = new();
        public SharedStateStore Store => host.Store;
        public bool Allowed { get => !host.Down; set => host.Down = !value; }
        // The next sync waits until Release; Holding is set once it is waiting.
        public volatile bool Hold;
        public TaskCompletionSource Holding { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ViewServer() => host.Serve = services => services with { SharedState = this };

        public void HoldNextSync()
        {
            release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Hold = true;
        }

        public void Release()
        {
            Hold = false;
            release.TrySetResult();
        }

        public Task<IFrameChannel> Connect(CancellationToken cancellationToken) => host.Connect(cancellationToken);

        public void Sever() => host.Sever();

        public async Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            if (Hold)
            {
                Holding.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
            return await Store.SyncAsync(request, protocol, cancellationToken);
        }

        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            Store.GetAsync(request, protocol, cancellationToken);

        public Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            Store.PutAsync(request, protocol, cancellationToken);

        public void Dispose()
        {
            Release();
            host.Dispose();
            SqliteConnection.ClearAllPools();
            Folder.Dispose();
        }
    }

    // The scheduled commands, never asked here: the link is composed for the event it raises when the server changes.
    private sealed class Commands : IScheduledCommands
    {
        private static Task<ScheduledAnswer> Done() => Task.FromResult(new ScheduledAnswer(ScheduledStatuses.Done));
        public Task<ScheduledAnswer> CreateAsync(ScheduledCreateParams request, CancellationToken cancellationToken = default) => Done();
        public Task<ScheduledAnswer> EditAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => Done();
        public Task<ScheduledAnswer> CancelAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => Done();
        public Task<ScheduledAnswer> SendNowAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => Done();
        public Task<Done> DismissAsync(RefusedDismissParams request, CancellationToken cancellationToken = default) => Task.FromResult(new Done());
    }

    private static ProtocolClient Client(ViewServer server) => new(server.Connect, "0.0.0-test")
    {
        ReconnectDelay = TimeSpan.FromMilliseconds(5), MaxReconnectDelay = TimeSpan.FromMilliseconds(40), CallRetryInterval = TimeSpan.FromMilliseconds(5),
    };

    private static async Task SettledAsync(ProtocolClient client, ReplicatedStateStore replica, string what) =>
        await Until(async () => client.IsConnected && !(await replica.ServerKnownAsync()).Settling, what);

    // ---- One launch ----

    private static async Task<List<string>> RunScenarioAsync(string name)
    {
        using var server = new ViewServer();
        var path = Path.Combine(server.Folder.Path, "client", ReplicatedStateStore.FolderName, ReplicatedStateStore.LocalServer, ReplicatedStateStore.FileName);
        var tokens = new FakeTokens(LocalKey);
        var protector = new CopyingProtector();
        server.Allowed = false;

        var lines = new List<string>();
        using var client = Client(server);
        // Asked first in the client's Connected event, before the replica (which subscribes as it is made) has been
        // told of the connection.
        var untold = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string>? probe = null;
        client.Connected += (_, _) =>
        {
            if (Interlocked.Exchange(ref probe, null) is { } ask) untold.TrySetResult(ask());
        };
        using var replica = new ReplicatedStateStore(path, protector, client.View, new SharedStateProxy(client), tokens);
        using var scheduled = new ScheduledServerLink(replica, client, new Commands(), tokens);
        using var shared = new SharedPrivateReading(replica, new PrivateReading(PrivateReading.All), tokens, _ => { });
        int knowledge = 0, version = 0, link = 0;
        replica.ServerKnowledgeChanged += (_, _) => Interlocked.Increment(ref knowledge);
        replica.ServerVersionChanged += (_, _) => Interlocked.Increment(ref version);
        scheduled.RowsChanged += (_, _) => Interlocked.Increment(ref link);
        var counted = (Knowledge: 0, Version: 0, Link: 0, Looks: 0);

        string Counts() => $"{Volatile.Read(ref knowledge)}/{Volatile.Read(ref version)}/{Volatile.Read(ref link)}/{shared.Refreshes}/{shared.SourceWord}";

        // Nothing more arriving for a while: the events are raised off the caller's thread, and the follower looks in
        // the background.
        async Task QuietAsync()
        {
            var clock = Stopwatch.StartNew();
            var (seen, since) = (Counts(), Stopwatch.StartNew());
            while (since.Elapsed < TimeSpan.FromMilliseconds(120))
            {
                Check(clock.Elapsed < TimeSpan.FromSeconds(3), "the events never went quiet");
                await Task.Delay(10);
                if (Counts() != seen) (seen, since) = (Counts(), Stopwatch.StartNew());
            }
        }

        string Heard()
        {
            var now = (Volatile.Read(ref knowledge), Volatile.Read(ref version), Volatile.Read(ref link), shared.Refreshes);
            var heard = $"heard knowledge+{now.Item1 - counted.Knowledge} version+{now.Item2 - counted.Version} link+{now.Item3 - counted.Link} reading-looks+{now.Item4 - counted.Looks}";
            counted = now;
            return heard;
        }

        // The callers' answers. The stored version is read first, so Shares, which answers from memory, has it.
        async Task<string> AnswersAsync()
        {
            await replica.ServerKnownAsync();
            var kept = $"kept@2={Word(replica.Shares(SharedCategories.KeyOf(Profile, SharedCategories.Preferences, "quick-replies"), Profile))}"
                + $" kept@3={Word(replica.Shares(SharedCategories.KeyOf(Profile, SharedCategories.Preferences, "pinned-order"), Profile))}"
                + $" kept@7={Word(replica.Shares(SharedCategories.ReadHere.KeyOf(Profile), Profile))}";
            return $"{kept} reading={shared.SourceWord}";
        }

        // A settle sets the follower looking: its look counts as it starts and decides once its reads are done, so it
        // is waited for before the quiet.
        async Task RecordAsync(string phase, bool look = false)
        {
            if (look) await Until(() => shared.SourceWord != "unknown", "the follower deciding after the settle");
            await QuietAsync();
            lines.Add($"{name} {phase}: {await AnswersAsync()} | {Heard()}");
        }

        await RecordAsync("cold");

        // A connection: asked before the replica has heard of it, then told and held before its first sync settles it.
        server.HoldNextSync();
        probe = () => AnswersAsync().GetAwaiter().GetResult();
        server.Allowed = true;
        await client.ConnectAsync();
        lines.Add($"{name} untold: {await Within(untold.Task)}");
        await Within(server.Holding.Task);
        await RecordAsync("told");
        server.Release();
        await SettledAsync(client, replica, "the connection settling");
        await RecordAsync("settled", look: true);

        // The connection goes, after a settle this run.
        server.Allowed = false;
        server.Sever();
        await Until(() => !client.IsConnected, "the connection ending");
        await RecordAsync("warm");

        // The same server again: untold for a moment, then settled.
        untold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        probe = () => AnswersAsync().GetAwaiter().GetResult();
        server.Allowed = true;
        lines.Add($"{name} again untold: {await Within(untold.Task)}");
        await SettledAsync(client, replica, "the next connection settling");
        await RecordAsync("again settled", look: true);
        server.Sever();
        return lines;
    }

    private static string Word(bool value) => value ? "yes" : "no";
}
