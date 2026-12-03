using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using MessageLink.Terminal;
using MessageLink.Terminal.Session;
using static MlinkSessionChecks;

// mlink's half of the client composition's safety nets, over the mlink session suite's server in this process, recorded
// as fixtures (FixtureFiles): the files its session opens (its own folder per server, the identity beside the replica,
// nothing carried over), /queue (one read for a change that touches the scheduled and the unsettled sends, both under
// one profile), its repeats, and what it writes to the server while another device changes the merges, the labels and
// the read-here marks. mlink's repeats come through the window's repeat rows, so they leave out the malformed rows the
// window does.
internal static class MlinkFixtureChecks
{
    private const string Other = "google-direct:another-device-profile";
    private static readonly string OtherProfile = NotificationIdentity.ProfileOf(Other)!;
    private const string Research = "hermes:research";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);
    // How long nothing more may happen once what was waited for is seen: a second read of /queue, or a write of the
    // terminal's own.
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    public static async Task RunAsync()
    {
        var (previous, retry) = (MlinkSession.ResyncDelay, MlinkSession.FeedRetryDelay);
        MlinkSession.ResyncDelay = MlinkSession.FeedRetryDelay = TimeSpan.FromMilliseconds(20);
        try { await Task.Run(() => TerminalLoop.Run(async () => { await SessionAsync(); return 0; })); }
        finally { (MlinkSession.ResyncDelay, MlinkSession.FeedRetryDelay) = (previous, retry); }
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at MlinkFixtureChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException(what + " never held");
            await Task.Delay(5);
        }
    }

    // What the terminal asks the server to write, counted where the server takes it.
    private sealed class Counting(ISharedState inner) : ISharedState
    {
        private int puts, writes;
        public int Puts => Volatile.Read(ref puts);
        public int Writes => Volatile.Read(ref writes);
        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            inner.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            inner.GetAsync(request, protocol, cancellationToken);
        public Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref puts);
            Interlocked.Add(ref writes, request.Writes.Count);
            return inner.PutAsync(request, protocol, cancellationToken);
        }
    }

    private static async Task SessionAsync()
    {
        Counting? counting = null;
        // A server that keeps repeats, so the terminal reads them.
        using var host = new Host(Host.State with { Limits = Host.State.Limits with { Repeats = true } }, store => counting = new Counting(store));
        var folder = Path.Combine(Path.GetTempPath(), "mlink-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var lines = new LogLines();
        var protector = new Scrambling();
        var context = new MlinkContext(folder, protector, lines.Add, "0.0.0-test", new StringWriter(), _ => null);
        try
        {
            // A send of unknown outcome in a state.db at the top of the terminal's folder, where the window would carry
            // one from: mlink carries nothing.
            var planted = SharedCategories.KeyOf(Profile, SharedCategories.Refused, "mlink-planted");
            await new MessageLink.Storage.SqlitePrivateStateStore(Path.Combine(folder, "state.db"), protector).WriteAsync(planted,
                JsonSerializer.SerializeToUtf8Bytes(new SharedUnsettledSend("mlink-planted", Alex, "planted", UnsettledStates.Unknown, DateTimeOffset.UnixEpoch)));
            SqliteConnection.ClearAllPools();
            var link = host.Link();
            var session = await MlinkSession.CreateAsync(link, context, _ => { }, CancellationToken.None);
            try
            {
                await Until(() => session.Conversations.Select(c => c.Id).Order().SequenceEqual([Alex, Bea]), "the conversations loading");
                await QueueAsync(session, host);
                await RepeatsAsync(session, host);
                await ElsewhereAsync(session, host, counting!);
            }
            finally { await session.DisposeAsync(); }
            await link.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Paths(folder, link.ServerId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ---- /queue ----

    private static byte[] Scheduled(string id, string text) =>
        JsonSerializer.SerializeToUtf8Bytes(new ScheduledSend(id, Alex, text, DateTimeOffset.UnixEpoch.AddDays(20_000), DateTimeOffset.UnixEpoch.AddDays(19_999)));

    private static byte[] Unsettled(string id, string text) =>
        JsonSerializer.SerializeToUtf8Bytes(new SharedUnsettledSend(id, Bea, text, UnsettledStates.Unknown, DateTimeOffset.UnixEpoch.AddDays(19_998)));

    private static async Task QueueAsync(MlinkSession session, Host host)
    {
        var before = session.QueueReads;
        // One commit of the server's own rows: a scheduled send and a send that may not have gone under this terminal's
        // profile, and one of each under another.
        await host.Store.WriteOwnBatchAsync(
        [
            (SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, "queue-scheduled"), Scheduled("queue-scheduled", "later")),
            (SharedCategories.KeyOf(Profile, SharedCategories.Refused, "queue-unsettled"), Unsettled("queue-unsettled", "maybe")),
            (SharedCategories.KeyOf(OtherProfile, SharedCategories.Scheduled, "other-scheduled"), Scheduled("other-scheduled", "theirs")),
            (SharedCategories.KeyOf(OtherProfile, SharedCategories.Refused, "other-unsettled"), Unsettled("other-unsettled", "theirs too")),
        ]);
        await Until(() => session.Host.Queue.Count(item => item.Text is "later" or "maybe") == 2, "both of the profile's sends in /queue");
        await Task.Delay(Quiet);
        var reads = session.QueueReads - before;
        var shown = session.Host.Queue.Select(item => $"queue {item.State.Word()} {item.ChatId} {item.Text} due={(item.Due is null ? "none" : "set")}").ToList();
        FixtureFiles.Same("mlink-queue.txt", [$"queue reads for one change={reads}", .. shown]);
        Console.WriteLine("PASS mlink fixture: /queue reads the server's scheduled and unsettled sends once for a change touching both, both under the one profile");
    }

    // ---- The repeats, as the window reads them ----

    private static byte[] Repeat(string id, string chatId, string? text, int days, int minute) =>
        JsonSerializer.SerializeToUtf8Bytes(new RepeatingSend(id, chatId, text!, days, minute, DateTimeOffset.UnixEpoch.AddDays(19_990), DateTimeOffset.UnixEpoch.AddDays(20_000)));

    private static async Task RepeatsAsync(MlinkSession session, Host host)
    {
        // Under this profile: a repeat as the window keeps it, and three it leaves out (a rule that is no rule, no words, and a conversation that is not Hermes);
        // and one of another profile's.
        await host.Store.WriteOwnBatchAsync(
        [
            (SharedCategories.KeyOf(Profile, SharedCategories.Repeat, "repeat-kept"), Repeat("repeat-kept", Research, "Morning brief", RepeatRule.Everyday, 7 * 60)),
            (SharedCategories.KeyOf(Profile, SharedCategories.Repeat, "repeat-no-days"), Repeat("repeat-no-days", Research, "No days", 0, 8 * 60)),
            (SharedCategories.KeyOf(Profile, SharedCategories.Repeat, "repeat-no-text"), Repeat("repeat-no-text", Research, null, RepeatRule.Everyday, 9 * 60)),
            (SharedCategories.KeyOf(Profile, SharedCategories.Repeat, "repeat-not-hermes"), Repeat("repeat-not-hermes", Alex, "Not Hermes", RepeatRule.Everyday, 10 * 60)),
            (SharedCategories.KeyOf(OtherProfile, SharedCategories.Repeat, "repeat-theirs"), Repeat("repeat-theirs", Research, "Theirs", RepeatRule.Everyday, 11 * 60)),
        ]);
        IReadOnlyList<RepeatingSend> research = [];
        var clock = Stopwatch.StartNew();
        // The rows came in one commit, so the one every reader keeps being there means they all are.
        while (!(research = await session.Host.RepeatsAsync(Research)).Any(r => r.Id == "repeat-kept"))
        {
            if (clock.Elapsed > Patience) throw new TimeoutException("the repeats reaching the terminal never held");
            await Task.Delay(5);
        }
        var alex = await session.Host.RepeatsAsync(Alex);
        FixtureFiles.Same("mlink-repeats.txt", [.. research.Select(r => $"repeats {Research} {r.Id}"), .. alex.Select(r => $"repeats {Alex} {r.Id}")]);
        Console.WriteLine($"PASS mlink fixture: mlink lists its repeats as the window reads them ({research.Count + alex.Count}), the malformed rows and another profile's left out");
    }

    // ---- Another device's merges, labels and read-here marks ----

    private static async Task ElsewhereAsync(MlinkSession session, Host host, Counting counting)
    {
        var (puts, writes, reads, settings) = (counting.Puts, counting.Writes, host.Provider.Reads, host.Provider.Settings.Count);
        var members = host.Provider.Chats.ToArray();
        var marks = new Dictionary<string, DateTimeOffset> { [Alex] = DateTimeOffset.UnixEpoch.AddDays(20_000) };
        // One commit of another device's: a merge of the two conversations, a label book with a new label, and its
        // read-here marks.
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
        [
            new SharedWrite(SharedCategories.KeyOf(Profile, SharedCategories.Merges, SharedCategories.MergesRow),
                JsonSerializer.SerializeToElement(new[] { new MergedConversation("merged:pair", "Pair", members) })),
            new SharedWrite(SharedCategories.ReadHereKey(Profile), JsonSerializer.SerializeToElement(marks)),
            new SharedWrite(PrivateState.KeyOf(Profile, LabelStore.Category, "book"),
                JsonSerializer.SerializeToElement(LabelBook.Of([new Label("label-elsewhere", "Elsewhere", LabelColors.Colors[1].Key)], []))),
        ]));
        await Until(() => session.Host.LabelNames.Contains("Elsewhere"), "the other device's label reaching the terminal");
        var position = (await host.Store.SyncAsync(new StateSyncParams())).Rev;
        // Longer than the read-here marks' write delay, the longest a shared row waits before it is written, so a
        // reaction that waits is seen too.
        await Task.Delay(ReadHereMarks.DefaultWriteDelay + Quiet);
        // What reaches the server's shared state by state.put, whether its store moved by any other way (snoozes.set
        // writes it too), and what the server would pass on to a service: a mark read, or a conversation setting.
        var moved = (await host.Store.SyncAsync(new StateSyncParams())).Rev - position;
        FixtureFiles.Same("mlink-elsewhere.txt", [$"mlink puts={counting.Puts - puts} writes={counting.Writes - writes} store moved={moved} service reads={host.Provider.Reads - reads} settings={host.Provider.Settings.Count - settings}"]);
        // And a write of the terminal's own is counted, so a count of none means none was made.
        var own = counting.Puts;
        await session.Console.SubmitAsync("/mute Bea");
        await Until(() => counting.Puts > own, "the terminal's own mute reaching the server");
        Console.WriteLine("PASS mlink fixture: while another device changes the merges, the labels and the read-here marks, mlink writes the server what it wrote before");
    }

    // ---- The files the session opened ----

    private static void Paths(string folder, string serverId)
    {
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/').Replace(serverId, "<server>", StringComparison.Ordinal))
            // The state.db planted at the top is this check's own; that none of it was carried shows in /queue
            // (mlink-queue.txt).
            .Where(path => !path.EndsWith("-wal", StringComparison.Ordinal) && !path.EndsWith("-shm", StringComparison.Ordinal) && path != "state.db")
            .Order(StringComparer.Ordinal).Select(path => "mlink has " + path).Append("mlink carried nothing from state.db").ToList();
        FixtureFiles.Same("paths-mlink.txt", files);
        Console.WriteLine("PASS mlink fixture: the session keeps its folder per server, the identity beside its replica, and carries nothing from a state.db");
    }
}
