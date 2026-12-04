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
// heard, in every state a connection passes through and across every version that changes what a server keeps,
// recorded in FixtureFiles. The knowledge is the server view (ServerView: read now or known, with the knowledge and
// version events), and every line holds for it, the moment included where a new connection the replica has not been
// told of yet already answers with its version (ServerView.RowsVersion).
//
// The callers, composed as the window composes them over one replica (ClientPortRegistrations.AddLocal):
// - whether a row is kept (Shares), for a row of each category that came at 2, 3 and 7;
// - the preference rows (ReplicaPreferenceSource: rows or files);
// - the scheduled-send link's firing gate (ServerFiresAsync) and its discard gate (DiscardUnseenAsync: asked of the server, or refused here);
// - the shared private-reading follower (rows, files or unknown). The events: the replica's knowledge and version
// events, and what the callers that follow them raise or do (the link's ServerChanged, the snoozes' ChangedElsewhere,
// the follower's looks), counted from one recorded state to the next.
//
// Each scenario is a last run that settled the replica on one version, then a launch that meets a server of another:
// cold (no connection, before any settle this run, the stored version read); connected and not yet told (asked inside
// the client's own Connected event, before the replica's turn); told and not settled (the first sync held at the
// server); settled; warm (the connection gone after a settle); and the same server again, untold and then settled.
internal static class ServerViewFixtureChecks
{
    private enum Serving { Store, None }

    private sealed record Scenario(string Name, int? From, int To, Serving Serving = Serving.Store);

    public static async Task RunAsync()
    {
        await PassAsync("server-view-first.txt", "a first launch, with no version heard before", [new("first", null, ProtocolVersion.Current)]);
        foreach (var (threshold, what) in new[] { (ProtocolVersion.SharedState, "shared state"), (ProtocolVersion.SharedPreferences, "shared preferences"),
            (ProtocolVersion.SharedReading, "shared reading"), (ProtocolVersion.ServerScheduled, "the server's firing"), (ProtocolVersion.ScheduledDiscard, "the discard") })
            await PassAsync($"server-view-across-{threshold}.txt", $"an upgrade and a downgrade across {what} ({threshold})",
                [new($"up-{threshold}", threshold - 1, threshold), new($"down-{threshold}", threshold, threshold - 1)]);
        await PassAsync("server-view-keeps-none.txt", "a server that keeps no shared state, and one that answers not supported",
            [new("keeps-none", ProtocolVersion.Current, ProtocolVersion.Original), new("not-supported", ProtocolVersion.Current, ProtocolVersion.Current, Serving.None)]);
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
            var (client, server) = LoopbackChannel.CreateInProcessPair();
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

    // The scheduled commands the discard gate lets through, answered here: only whether one was asked matters.
    private sealed class Commands : IScheduledCommands
    {
        private int asked;
        public int Asked => Volatile.Read(ref asked);
        private Task<ScheduledAnswer> Done() { Interlocked.Increment(ref asked); return Task.FromResult(new ScheduledAnswer(ScheduledStatuses.Done)); }
        public Task<ScheduledAnswer> CreateAsync(ScheduledCreateParams request, CancellationToken cancellationToken = default) => Done();
        public Task<ScheduledAnswer> EditAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => Done();
        public Task<ScheduledAnswer> CancelAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => Done();
        public Task<ScheduledAnswer> SendNowAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => Done();
        public Task<Done> DismissAsync(RefusedDismissParams request, CancellationToken cancellationToken = default) => Task.FromResult(new Done());
    }

    // The fixture's server stands in for older ones too (Highest); a client's own floor is ProtocolTransportChecks'.
    private static ProtocolClient Client(ViewServer server) => new(server.Connect, "0.0.0-test", minProtocol: ProtocolVersion.Original)
    {
        ReconnectDelay = TimeSpan.FromMilliseconds(5), MaxReconnectDelay = TimeSpan.FromMilliseconds(40), CallRetryInterval = TimeSpan.FromMilliseconds(5),
    };

    private static async Task SettledAsync(ProtocolClient client, ReplicatedStateStore replica, string what) =>
        await UntilAsync(async () => client.IsConnected && !(await replica.ServerKnownAsync()).Settling, what);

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
            using var last = new ReplicatedStateStore(path, protector, earlier, tokens);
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
        using var replica = new ReplicatedStateStore(path, protector, client, tokens);
        var source = new ReplicaPreferenceSource(replica);
        using var snoozes = new ReplicaChatSnoozes(source, new SnoozeProxy(client));
        var commands = new Commands();
        using var scheduled = new ScheduledServerLink(replica, client, commands, tokens);
        IReadOnlyList<ReadService> saved = [];
        using var shared = new SharedPrivateReading(replica, new PrivateReading(PrivateReading.All), tokens, () => saved, services => saved = services);
        int knowledge = 0, version = 0, link = 0, snoozed = 0;
        replica.ServerKnowledgeChanged += (_, _) => Interlocked.Increment(ref knowledge);
        replica.ServerVersionChanged += (_, _) => Interlocked.Increment(ref version);
        scheduled.ServerChanged += (_, _) => Interlocked.Increment(ref link);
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
            var fires = await scheduled.ServerFiresAsync() switch { true => "yes", false => "no", null => "unknown" };
            var before = commands.Asked;
            string discard;
            try { await scheduled.DiscardUnseenAsync("view-discard", edit: false, ProtocolClient.NewOperationId()); discard = commands.Asked > before ? "asked" : "neither"; }
            catch (InvalidOperationException refused) when (refused.Message == ScheduledServerLink.DiscardUnsupportedSentence) { discard = "refused"; }
            var kept = $"kept@2={Word(replica.Shares(SharedCategories.KeyOf(Profile, SharedCategories.Preferences, "quick-replies"), Profile))}"
                + $" kept@3={Word(replica.Shares(SharedCategories.KeyOf(Profile, SharedCategories.Preferences, "pinned-order"), Profile))}"
                + $" kept@7={Word(replica.Shares(SharedCategories.ReadHereKey(Profile), Profile))}";
            return $"{kept} preferences={rows} fires={fires} discard={discard} reading={shared.SourceWord}";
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
        var hold = scenario.To >= ProtocolVersion.SharedState && scenario.Serving == Serving.Store;
        if (hold) server.HoldNextSync();
        probe = () => AnswersAsync().GetAwaiter().GetResult();
        server.Allowed = true;
        await client.ConnectAsync();
        lines.Add($"{scenario.Name} untold: {await untold.Task.WaitAsync(TimeSpan.FromSeconds(3))}");
        if (hold)
        {
            await server.Holding.Task.WaitAsync(TimeSpan.FromSeconds(3));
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
        lines.Add($"{scenario.Name} again untold: {await untold.Task.WaitAsync(TimeSpan.FromSeconds(3))}");
        await SettledAsync(client, replica, "the next connection settling");
        await RecordAsync("again settled", look: true);
        server.Sever();
        return lines;
    }

    private static string Word(bool value) => value ? "yes" : "no";
}
