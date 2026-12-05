using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using MessageLink.App.Services;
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
// heard, in every state a connection passes through, for a first launch and for a server that keeps no shared state,
// recorded in FixtureFiles. The knowledge is the server view (ServerView: read now or known, with the knowledge and
// version events), and every line holds for it, the moment included where a new connection the replica has not been
// told of yet already answers with its version (ServerView.RowsVersion).
//
// The callers, composed as the window composes them over one replica (ClientPortRegistrations.AddLocal):
// - whether a row is kept (Shares), for a row of each category that came at 2, 3 and 7;
// - the preference rows (ReplicaPreferenceSource: rows or files);
// - the shared private-reading follower (rows, files or unknown). The events: the replica's knowledge and version
// events, and what the callers that follow them raise or do (the scheduled-send link's RowsChanged, the snoozes'
// ChangedElsewhere, the follower's looks), counted from one recorded state to the next.
//
// Each scenario is a last run that settled the replica, then a launch that meets a server: cold (no connection, before
// any settle this run, the stored version read); connected and not yet told (asked inside the client's own Connected
// event, before the replica's turn); told and not settled (the first sync held at the server); settled; warm (the
// connection gone after a settle); and the same server again, untold and then settled.
//
// A replica last settled on a server older than every server a client meets now is opened with no server
// (SavedBeforeOldestAsync): it draws the preferences from where it drew them before.
internal static class ServerViewFixtureChecks
{
    private enum Serving { Store, None }

    private sealed record Scenario(string Name, int? From, int To, Serving Serving = Serving.Store);

    public static async Task RunAsync()
    {
        await PassAsync("server-view-first.txt", "a first launch, with no version heard before", [new("first", null, ProtocolVersion.Current)]);
        await PassAsync("server-view-keeps-none.txt", "a server that keeps no shared state, answering not supported",
            [new("not-supported", ProtocolVersion.Current, ProtocolVersion.Current, Serving.None)]);
        await SavedBeforeOldestAsync();
    }

    // The last version heard and the highest one a replica was on, as a replica saved them before every server a
    // client meets was ProtocolVersion.OldestServer or later (null: a replica made before the highest was kept). Opened
    // with no server, it shows the preferences it drew before: the files below 3, where the server kept none of them,
    // the rows from 3. A server that keeps no shared state then makes every service private only for a device that had
    // shared the private reading choice, which came at 7.
    private static async Task SavedBeforeOldestAsync()
    {
        const string Chat = "messenger:saved-before";
        (int Heard, int? Peak, bool Rows, bool Shared)[] cases =
        [
            (1, 1, false, false), (1, 24, false, true), (2, 2, false, false), (3, 3, true, false), (6, null, true, false), (6, 24, true, true),
            (7, null, true, true), (9, 9, true, true), (24, 24, true, true), (ProtocolVersion.OldestServer, ProtocolVersion.OldestServer, true, true),
        ];
        foreach (var (heard, peak, rows, shared) in cases)
        {
            var name = $"heard {heard}, highest {peak?.ToString() ?? "unkept"}";
            using var server = new ViewServer();
            var path = Path.Combine(server.Folder.Path, "client", ReplicatedStateStore.FolderName, ReplicatedStateStore.LocalServer, ReplicatedStateStore.FileName);
            var tokens = new Tokens(LocalKey);
            var protector = new ClientProtector();
            // The files say muted and the rows say pinned, so what is shown tells which it came from.
            var files = new LocalChatPreferenceStore(Path.Combine(server.Folder.Path, "preferences"));
            await files.SetAsync(Profile, Chat, ChatSetting.Muted, true);
            using (var earlier = Client(server))
            using (var last = new ReplicatedStateStore(path, protector, earlier.View, new SharedStateProxy(earlier), tokens))
            {
                await earlier.ConnectAsync();
                await SettledAsync(earlier, last, "the last run settling");
                using var kept = new ReplicaChatPreferences(new ReplicaPreferenceSource(last), files);
                await kept.SetAsync(Profile, Chat, ChatSetting.Pinned, true);
                server.Sever();
            }
            SqliteConnection.ClearAllPools();
            using (var file = new SqliteConnection($"Data Source={path}"))
            {
                file.Open();
                using var command = file.CreateCommand();
                command.CommandText = "UPDATE meta SET host_protocol = $heard, peak_protocol = $peak";
                command.Parameters.AddWithValue("$heard", heard);
                command.Parameters.AddWithValue("$peak", (object?)peak ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            server.Allowed = false;
            server.Serving = Serving.None;
            using var client = Client(server);
            using var replica = new ReplicatedStateStore(path, protector, client.View, new SharedStateProxy(client), tokens);
            using var preferences = new ReplicaChatPreferences(new ReplicaPreferenceSource(replica), files);
            var shown = await preferences.GetAsync(Profile, Chat);
            Check(rows ? shown.Pinned && !shown.Muted : shown.Muted && !shown.Pinned, $"{name}: shown from the {(rows ? "files" : "rows")}");
            // A draft, which came at 6, counts as shared only where the last server heard kept drafts: a composer then
            // writes one made before that, which the first snapshot would otherwise drop.
            Check(replica.Shares(SharedCategories.KeyOf(Profile, SharedCategories.Draft, Chat), Profile) == heard >= 6, $"{name}: a draft read as shared or not");

            IReadOnlyList<ReadService> saved = [];
            using var reading = new SharedPrivateReading(replica, new PrivateReading(PrivateReading.All), tokens, () => saved, services => saved = services);
            server.Allowed = true;
            await client.ConnectAsync();
            await SettledAsync(client, replica, "the server that keeps no shared state settling");
            await Until(() => reading.SourceWord == "files", "the private reading choice read from the files");
            Check(saved.Count == (shared ? PrivateReading.All.Count : 0), $"{name}: {saved.Count} services made private");
            server.Sever();
        }
        Console.WriteLine($"PASS Server view: a replica saved from a server older than {ProtocolVersion.OldestServer} shows the preferences it showed, and resets the private reading choice only where it was shared");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerViewFixtureChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task PassAsync(string fixture, string what, Scenario[] scenarios)
    {
        var lines = new List<string>();
        foreach (var scenario in scenarios) lines.AddRange(await RunAsync(scenario));
        FixtureFiles.Same(fixture, lines);
        Console.WriteLine($"PASS Server view: every caller answers and reacts as recorded in each state of {what}");
    }

    // ---- A server whose version, shared state and connections the check decides ----

    private sealed class Idle : IRealtimeFeed
    {
        public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private sealed class ViewServer : ISharedState, IDisposable
    {
        private readonly List<IFrameChannel> open = [];
        private TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Folder Folder { get; } = new();
        public EventLog Log { get; } = new(new Idle());
        public SharedStateStore Store { get; }
        public volatile int Highest = ProtocolVersion.Current;
        public volatile Serving Serving = Serving.Store;
        public volatile bool Allowed = true;
        // The next sync waits until Release; Holding is set once it is waiting.
        public volatile bool Hold;
        public TaskCompletionSource Holding { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ViewServer()
        {
            Store = new SharedStateStore(Path.Combine(Folder.Path, SharedStateStore.FileName), new ClientProtector());
            Store.Attach(change => Log.AppendShared(change), _ => Task.FromResult<string?>(Profile));
        }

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

        public Task<IFrameChannel> Connect(CancellationToken cancellationToken)
        {
            if (!Allowed) return Task.FromException<IFrameChannel>(new IOException("Nothing is listening."));
            var (client, server) = LoopbackChannel.CreatePair();
            _ = new ProtocolDispatcher(server, new ProtocolServices(Events: Log, SharedState: Serving == Serving.Store ? this : null), "0.0.0-test", null, _ => { })
                { HighestProtocol = Highest }.Start();
            lock (open) open.Add(client);
            return Task.FromResult(client);
        }

        public void Sever()
        {
            lock (open)
            {
                foreach (var channel in open) channel.Close();
                open.Clear();
            }
        }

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
            Sever();
            Log.Dispose();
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

    private static async Task<List<string>> RunAsync(Scenario scenario)
    {
        using var server = new ViewServer();
        var path = Path.Combine(server.Folder.Path, "client", ReplicatedStateStore.FolderName, ReplicatedStateStore.LocalServer, ReplicatedStateStore.FileName);
        var tokens = new Tokens(LocalKey);
        var protector = new ClientProtector();
        if (scenario.From is { } from)
        {
            // The last run: its replica settled on `from`, which it keeps as the last version heard.
            server.Highest = from;
            using var earlier = Client(server);
            using var last = new ReplicatedStateStore(path, protector, earlier.View, new SharedStateProxy(earlier), tokens);
            await earlier.ConnectAsync();
            await SettledAsync(earlier, last, "the last run settling");
            server.Sever();
        }
        SqliteConnection.ClearAllPools();
        server.Highest = scenario.To;
        server.Serving = scenario.Serving;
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
        var source = new ReplicaPreferenceSource(replica);
        using var snoozes = new ReplicaChatSnoozes(source, new SnoozeProxy(client));
        using var scheduled = new ScheduledServerLink(replica, client, new Commands(), tokens);
        IReadOnlyList<ReadService> saved = [];
        using var shared = new SharedPrivateReading(replica, new PrivateReading(PrivateReading.All), tokens, () => saved, services => saved = services);
        int knowledge = 0, version = 0, link = 0, snoozed = 0;
        replica.ServerKnowledgeChanged += (_, _) => Interlocked.Increment(ref knowledge);
        replica.ServerVersionChanged += (_, _) => Interlocked.Increment(ref version);
        scheduled.RowsChanged += (_, _) => Interlocked.Increment(ref link);
        snoozes.ChangedElsewhere += (_, _) => Interlocked.Increment(ref snoozed);
        var counted = (Knowledge: 0, Version: 0, Link: 0, Snoozes: 0, Looks: 0);

        string Counts() => $"{Volatile.Read(ref knowledge)}/{Volatile.Read(ref version)}/{Volatile.Read(ref link)}/{Volatile.Read(ref snoozed)}/{shared.Refreshes}/{shared.SourceWord}";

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
            var now = (Volatile.Read(ref knowledge), Volatile.Read(ref version), Volatile.Read(ref link), Volatile.Read(ref snoozed), shared.Refreshes);
            var heard = $"heard knowledge+{now.Item1 - counted.Knowledge} version+{now.Item2 - counted.Version} link+{now.Item3 - counted.Link} snoozes+{now.Item4 - counted.Snoozes} reading-looks+{now.Item5 - counted.Looks}";
            counted = now;
            return heard;
        }

        // The callers' answers. The awaited ones first, so the stored version has been read before Shares, which
        // answers from memory, is asked.
        async Task<string> AnswersAsync()
        {
            var rows = await source.RowsAsync() ? "rows" : "files";
            var kept = $"kept@2={Word(replica.Shares(SharedCategories.KeyOf(Profile, SharedCategories.Preferences, "quick-replies"), Profile))}"
                + $" kept@3={Word(replica.Shares(SharedCategories.KeyOf(Profile, SharedCategories.Preferences, "pinned-order"), Profile))}"
                + $" kept@7={Word(replica.Shares(SharedCategories.ReadHereKey(Profile), Profile))}";
            return $"{kept} preferences={rows} reading={shared.SourceWord}";
        }

        // A settle sets the follower looking: its look counts as it starts and decides once its reads are done, so it
        // is waited for before the quiet.
        async Task RecordAsync(string phase, bool look = false)
        {
            if (look) await Until(() => shared.SourceWord != "unknown", "the follower deciding after the settle");
            await QuietAsync();
            lines.Add($"{scenario.Name} {phase}: {await AnswersAsync()} | {Heard()}");
        }

        await RecordAsync("cold");

        // A connection: asked before the replica has heard of it, then (where the server keeps shared state) told and
        // held before its first sync settles it.
        var hold = scenario.Serving == Serving.Store;
        if (hold) server.HoldNextSync();
        probe = () => AnswersAsync().GetAwaiter().GetResult();
        server.Allowed = true;
        await client.ConnectAsync();
        lines.Add($"{scenario.Name} untold: {await Within(untold.Task)}");
        if (hold)
        {
            await Within(server.Holding.Task);
            await RecordAsync("told");
            server.Release();
        }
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
        lines.Add($"{scenario.Name} again untold: {await Within(untold.Task)}");
        await SettledAsync(client, replica, "the next connection settling");
        await RecordAsync("again settled", look: true);
        server.Sever();
        return lines;
    }

    private static string Word(bool value) => value ? "yes" : "no";
}
