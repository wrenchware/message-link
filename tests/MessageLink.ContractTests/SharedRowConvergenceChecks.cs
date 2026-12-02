using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolSharedPreferenceChecks;
using static SharedRig;
using Peer = ProtocolSharedMergeChecks.Peer;

// The followed shared rows (the labels, the merges, the read-here marks) under random work on three devices of one
// server, some of them cut off while they change things. Each seed plans the same work again; the timing between the
// devices is the run's own, so a seed that fails is rerun with many more (MESSAGELINK_CONVERGENCE_SEEDS, from
// MESSAGELINK_CONVERGENCE_FIRST) rather than expected to fail the same way twice. After every round, with every device
// mended, its own work settled and the server's latest position taken, it holds that: the server's three rows are what
// every device shows, labels with what each conversation wears, merges with their members and settings, and the
// read-here marks; a label a device made under a name only it uses is there unless someone deleted it; a merge a device
// made is there unless someone unmerged it, or its maker was told it was left out; and each conversation's read-here
// mark is the latest any device made. These are what the shared rows promise, written against what a person sees rather
// than how a store keeps its changes, so they hold across rewriting them. One timed check per seed.
internal static class SharedRowConvergenceChecks
{
    private const int Devices = 3;
    private const int Rounds = 4;
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] LabelChats = ["messenger:l1", "messenger:l2", "messenger:l3", "messenger:l4"];
    private static readonly string[] People = ["messenger:m1", "messenger:m2", "messenger:m3", "messenger:m4", "messenger:m5", "messenger:m6"];
    private static readonly string[] ReadChats = ["messenger:r1", "messenger:r2", "messenger:r3", "messenger:r4", "messenger:r5"];
    private static readonly string LabelsKey = PrivateState.KeyOf(Profile, LabelStore.Category, "book");
    private static readonly string MergesKey = PrivateState.KeyOf(Profile, "merges", "groups");
    private static readonly string ReadsKey = PrivateState.KeyOf(Profile, "preferences", "read-here");

    public static async Task RunAsync()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("MESSAGELINK_CONVERGENCE_SEEDS"), out var many) && many > 0 ? many : 3;
        var first = int.TryParse(Environment.GetEnvironmentVariable("MESSAGELINK_CONVERGENCE_FIRST"), out var from) ? from : 1;
        var slowest = (Seed: first, Took: TimeSpan.Zero);
        for (var seed = first; seed < first + seeds; seed++)
        {
            var took = await SeedAsync(seed);
            if (took > slowest.Took) slowest = (seed, took);
        }
        Console.WriteLine($"Shared-row convergence: {seeds} seeds from {first}, slowest seed {slowest.Seed} in {slowest.Took.TotalSeconds:0.00} s");
    }

    private static void Check(bool value, int seed, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SharedRowConvergenceChecks.cs:{line} seed={seed}: {what}");
    }

    private static ChatSummary Person(string id) => Chat(id, "Messenger", person: "person-" + id);

    // What one device did that the rows must still show, or account for.
    private sealed class Ledger
    {
        public readonly List<string> OwnLabels = [];
        public readonly List<string> ContestedLabels = [];
        public readonly List<string> Merges = [];
    }

    // What any device took away: a label or merge gone for one of these reasons is not missing.
    private sealed class Removed
    {
        public readonly HashSet<string> Labels = new(StringComparer.Ordinal);
        public readonly HashSet<string> Merges = new(StringComparer.Ordinal);
    }

    private sealed class Device(Peer peer, ReadHereMarks reads, int index, int seed)
    {
        public Peer Peer { get; } = peer;
        public ReadHereMarks Reads { get; } = reads;
        public Ledger Did { get; } = new();
        public Random Random { get; } = new(seed * 101 + index);
        public int Index { get; } = index;
        public int Made;
    }

    private static async Task<TimeSpan> SeedAsync(int seed)
    {
        var clock = Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        var devices = new List<Device>();
        try
        {
            for (var i = 0; i < Devices; i++)
            {
                // Its list draws the read-here marks, which it writes at most once in 3 ms.
                var peer = new Peer(host, root.Sub("d" + i), drawsReadHere: true, readHereDelay: TimeSpan.FromMilliseconds(3));
                // A write that keeps losing to the other two waits before going again; the wait is the app's timer, set
                // short here.
                peer.Replica.ParkFirst = TimeSpan.FromMilliseconds(50);
                devices.Add(new Device(peer, peer.Marks, i, seed));
            }
            foreach (var device in devices)
            {
                await device.Peer.ReadyAsync();
                await device.Reads.EnsureLoadedAsync();
            }
            var removed = new Removed();
            var marks = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var plan = new Random(seed);
            for (var round = 0; round < Rounds; round++)
            {
                // Some devices are cut off for the round: their changes are made over the rows they held, and meet the
                // others' when mended.
                var cut = devices.Where(_ => plan.Next(3) == 0).ToList();
                foreach (var device in cut) device.Peer.Cut();
                var steps = devices.Select(device => (device, count: 3 + plan.Next(5))).ToList();
                await Task.WhenAll(steps.Select(step => Task.Run(() => WorkAsync(step.device, step.count, removed, marks)))).WaitAsync(StepLimit);
                foreach (var device in cut) device.Peer.Mend();
                await ConvergedAsync(devices, host, seed, round, removed, marks);
            }
            var took = clock.Elapsed;
            Console.WriteLine($"PASS Shared rows converge under random work on three devices, some cut off (seed {seed}, {took.TotalSeconds:0.00} s): the server's labels, merges and read-here marks are every device's, nothing a device made lost without being told");
            return took;
        }
        finally
        {
            foreach (var device in devices) device.Peer.Dispose();
        }
    }

    private static async Task WorkAsync(Device device, int count, Removed removed, Dictionary<string, DateTimeOffset> marks)
    {
        var random = device.Random;
        for (var step = 0; step < count; step++)
        {
            await Task.Delay(random.Next(3));
            switch (random.Next(11))
            {
                case 0:
                case 1:
                {
                    // A name no other device uses: it can never be refused over another device's book.
                    var name = $"D{device.Index}-{device.Made++}";
                    try { lock (device.Did) device.Did.OwnLabels.Add(device.Peer.Labels.Create(name, "blue", applyTo: Pick(random, LabelChats)).Id); }
                    catch (ArgumentException) { }
                    break;
                }
                case 2:
                {
                    // A name every device may take at once: one of them wins, the others are told.
                    try { lock (device.Did) device.Did.ContestedLabels.Add(device.Peer.Labels.Create("Shared-" + random.Next(2), "red").Id); }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    break;
                }
                case 3:
                {
                    if (PickLabel(device, random) is { } label) device.Peer.Labels.Rename(label, $"D{device.Index}-{device.Made++}");
                    break;
                }
                case 4:
                {
                    if (PickLabel(device, random) is { } label)
                    {
                        lock (removed) removed.Labels.Add(label);
                        device.Peer.Labels.Delete(label);
                    }
                    break;
                }
                case 5:
                {
                    if (PickLabel(device, random) is { } label) device.Peer.Labels.Set(Pick(random, LabelChats), label, random.Next(2) == 0);
                    break;
                }
                case 6:
                {
                    var free = People.Where(id => !device.Peer.Merges.MemberIds().Contains(id)).OrderBy(_ => random.Next()).Take(2).ToArray();
                    if (free.Length < 2) break;
                    try
                    {
                        var id = await device.Peer.Merges.MergeAsync("Merged", [Person(free[0]), Person(free[1])]);
                        lock (device.Did) device.Did.Merges.Add(id);
                    }
                    catch (InvalidOperationException) { }
                    break;
                }
                case 7:
                {
                    if (PickMerge(device, random) is not { } id) break;
                    lock (removed) removed.Merges.Add(id);
                    try { await device.Peer.Merges.UnmergeAsync(id); }
                    catch (InvalidOperationException) { }
                    break;
                }
                case 8:
                {
                    // A merge's settings: muted until turned off, or not; and its title. Made again over another
                    // device's merges, a setting on a merge gone there does nothing.
                    if (PickMerge(device, random) is not { } id) break;
                    try
                    {
                        if (random.Next(2) == 0) await device.Peer.Merges.SetMutedAsync(id, device.Peer.Merges.Find(id)?.Muted != true, null);
                        else
                        {
                            var title = $"T{device.Index}-{device.Made++}";
                            await device.Peer.Merges.SetAsync(id, group => group with { Title = title });
                        }
                    }
                    catch (InvalidOperationException) { }
                    break;
                }
                default:
                {
                    var chat = Pick(random, ReadChats);
                    var at = Epoch.AddSeconds(random.Next(10_000));
                    lock (marks) marks[chat] = marks.TryGetValue(chat, out var was) && was > at ? was : at;
                    device.Reads.Mark(chat, at);
                    break;
                }
            }
        }
    }

    private static string Pick(Random random, string[] from) => from[random.Next(from.Length)];

    private static string? PickLabel(Device device, Random random)
    {
        var labels = device.Peer.Labels.Labels;
        return labels.Count == 0 ? null : labels[random.Next(labels.Count)].Id;
    }

    private static string? PickMerge(Device device, Random random)
    {
        var groups = device.Peer.Merges.GroupIds;
        return groups.Count == 0 ? null : groups[random.Next(groups.Count)];
    }

    // ---- The rows as a person sees them, the same shape from a device's stores and from the server's rows ----

    // The labels in the order they were made, and each conversation's labels in the order it shows them.
    private static string LabelShape(IEnumerable<Label> labels, IEnumerable<string> chats, Func<string, IEnumerable<string>> wears) =>
        string.Join(",", labels.Select(label => label.Id + "=" + label.Name + "/" + label.Color)) + "|"
        + string.Join(",", chats.Select(chat => (chat, labels: wears(chat).ToList())).Where(chat => chat.labels.Count > 0)
            .OrderBy(chat => chat.chat, StringComparer.Ordinal).Select(chat => chat.chat + ":" + string.Join("+", chat.labels)));

    // Each merge whole, by id: its members as saved, in the row's order, and every setting it keeps (title, archived,
    // pinned, muted and until when, marked unread, snoozed, the sending choices).
    private static string MergeShape(IEnumerable<MergedConversation> groups) =>
        string.Join(",", groups.OrderBy(group => group.Id, StringComparer.Ordinal).Select(group => JsonSerializer.Serialize(group)));

    private static string ReadShape(int count, Func<string, DateTimeOffset?> through) =>
        $"{count}:" + string.Join(",", ReadChats.Select(chat => chat + "=" + through(chat)?.UtcTicks));

    private readonly record struct Shapes(string Labels, string Merges, string Reads)
    {
        public override string ToString() => $"labels {Labels} merges {Merges} reads {Reads}";
    }

    private static Shapes ShapesOf(Device device)
    {
        var labels = device.Peer.Labels;
        var merges = device.Peer.Merges;
        return new(LabelShape(labels.Labels, labels.AssignedChatIds, chat => labels.For(chat).Select(label => label.Id)),
            MergeShape(merges.GroupIds.Select(merges.Find).OfType<MergedConversation>()),
            ReadShape(device.Reads.Count, device.Reads.Through));
    }

    // What the server holds, at the position it stands at.
    private sealed record ServerView(string Epoch, long Rev, Shapes Shapes, LabelBook Book, MergedConversation[] Merges);

    private static async Task<ServerView> ServerAsync(TestServer host)
    {
        var sync = await host.Store.SyncAsync(new StateSyncParams());
        if (sync.More) throw new InvalidOperationException("The server's rows came in more than one page.");
        string? Raw(string key) => sync.Rows.FirstOrDefault(row => row.Key == key && !row.Deleted) is { } row
            ? row.Value?.GetRawText() ?? throw new InvalidOperationException("The server gave a row by its size only.") : null;
        var book = Raw(LabelsKey) is { } labels ? JsonSerializer.Deserialize<LabelBook>(labels) ?? LabelBook.Of([]) : LabelBook.Of([]);
        var merges = Raw(MergesKey) is { } groups ? JsonSerializer.Deserialize<MergedConversation[]>(groups) ?? [] : [];
        var reads = Raw(ReadsKey) is { } marks ? JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(marks) ?? [] : [];
        var shapes = new Shapes(LabelShape(book.Labels, book.ChatIds, chat => book.Labels.Where(label => book.Has(chat, label.Id)).Select(label => label.Id)),
            MergeShape(merges), ReadShape(reads.Count, chat => reads.TryGetValue(chat, out var at) ? at : null));
        return new(sync.Epoch, sync.Rev, shapes, book, merges);
    }

    private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(4);

    // A device's own work is settled when its labels, merges and read-here marks say so (the shared row's settled
    // signal: nothing unconfirmed, nothing being written or waiting out a write delay). Bounded, so work that never
    // ends fails the round rather than holding it.
    private static Task OwnWorkSettledAsync(Device device) =>
        Task.WhenAll(device.Peer.Labels.Settled, device.Peer.Merges.Settled, device.Reads.Settled).WaitAsync(StepLimit);

    // Every device has settled its own work and its replica holds the server's latest position, still settled after
    // that was seen, and the server did not move meanwhile. A replica records the position before its stores have
    // caught up with the rows it brought, so this alone does not say they show them: ConvergedAsync compares what they
    // show with the server's rows as well, and waits until they do.
    private static async Task<ServerView?> CaughtUpAsync(List<Device> devices, TestServer host)
    {
        foreach (var device in devices)
            await OwnWorkSettledAsync(device);
        var server = await ServerAsync(host);
        foreach (var device in devices)
        {
            var (epoch, rev) = await device.Peer.Replica.PositionAsync();
            if (epoch != server.Epoch || rev != server.Rev) return null;
        }
        foreach (var device in devices)
            await OwnWorkSettledAsync(device);
        return (await host.Store.SyncAsync(new StateSyncParams())).Rev == server.Rev ? server : null;
    }

    private static async Task ConvergedAsync(List<Device> devices, TestServer host, int seed, int round, Removed removed, Dictionary<string, DateTimeOffset> marks)
    {
        string expectedReads;
        lock (marks) expectedReads = ReadShape(marks.Count, chat => marks.TryGetValue(chat, out var at) ? at : null);
        ServerView? server = null;
        try
        {
            await UntilAsync(async () =>
            {
                server = await CaughtUpAsync(devices, host);
                return server is not null && devices.All(device => ShapesOf(device) == server.Shapes);
            }, $"seed {seed} round {round}: every device at the server's position, showing its rows");
        }
        catch (TimeoutException)
        {
            var positions = new List<string>();
            foreach (var device in devices)
                positions.Add($"device {device.Index} at {(await device.Peer.Replica.PositionAsync()).Rev} with {await device.Peer.Replica.PendingCountAsync()} waiting: {ShapesOf(device)}");
            var now = await ServerAsync(host);
            throw new Exception($"seed {seed} round {round}: the devices never caught up with the server at {now.Rev} ({now.Shapes}): {string.Join(" / ", positions)}");
        }
        var view = server!;

        // Each conversation's read-here mark is the latest any device made.
        Check(view.Shapes.Reads == expectedReads, seed, $"round {round}: the server's read-here marks {view.Shapes.Reads}, the latest made {expectedReads}");

        // Two labels never read the same; no conversation is in two merges.
        var names = view.Book.Labels.Select(label => label.Name).ToList();
        Check(names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Count, seed, $"round {round}: two labels with one name: {string.Join(",", names)}");
        var members = view.Merges.SelectMany(group => group.Members.Select(member => member.Id)).ToList();
        Check(members.Distinct(StringComparer.Ordinal).Count() == members.Count, seed, $"round {round}: a conversation in two merges");

        HashSet<string> goneLabels, goneMerges;
        lock (removed) { goneLabels = [.. removed.Labels]; goneMerges = [.. removed.Merges]; }
        foreach (var device in devices)
        {
            List<string> own;
            lock (device.Did) own = [.. device.Did.OwnLabels];
            // A label under a name only this device used is never refused: gone only if someone deleted it.
            foreach (var id in own) Check(view.Book.Find(id) is not null || goneLabels.Contains(id), seed, $"round {round}: device {device.Index}'s label {id} was lost");
        }

        // What a device is told comes after the rows it shows: the replica lets a losing write go, the catch-up puts
        // the server's row in place, and only then says what it left out. So what was told is waited for, not read at
        // once.
        string? untold = null;
        try
        {
            await UntilAsync(() => Task.FromResult((untold = Untold(devices, view, goneLabels, goneMerges)) is null),
                $"seed {seed} round {round}: every device told of what it lost");
        }
        catch (TimeoutException)
        {
            Check(false, seed, $"round {round}: {untold}");
        }
    }

    // The first thing a device lost without being told, or still keeps; null when there is none.
    private static string? Untold(List<Device> devices, ServerView view, HashSet<string> goneLabels, HashSet<string> goneMerges)
    {
        foreach (var device in devices)
        {
            List<string> contested, made;
            lock (device.Did) { contested = [.. device.Did.ContestedLabels]; made = [.. device.Did.Merges]; }
            // A contested label that lost is said to be: the device was told its own creation was left out.
            HashSet<string> uncreated;
            lock (device.Peer.DroppedLabelChanges)
                uncreated = [.. device.Peer.DroppedLabelChanges.Where(change => change.Kind == LabelChangeKind.Create).Select(change => change.LabelId!)];
            if (contested.FirstOrDefault(id => view.Book.Find(id) is null && !goneLabels.Contains(id) && !uncreated.Contains(id)) is { } lostLabel)
                return $"device {device.Index}'s label {lostLabel} was lost untold";
            // A merge is gone only if someone unmerged it, or its maker was told it was left out.
            HashSet<string> unmade;
            lock (device.Peer.DroppedMerges) unmade = [.. device.Peer.DroppedMerges.SelectMany(dropped => dropped.Unmade.Keys)];
            if (made.FirstOrDefault(id => !view.Merges.Any(group => group.Id == id) && !goneMerges.Contains(id) && !unmade.Contains(id)) is { } lost)
                return $"device {device.Index}'s merge {lost} was lost untold";
            if (device.Reads.Unconfirmed != 0) return $"device {device.Index} still keeps read-here changes";
        }
        return null;
    }
}
