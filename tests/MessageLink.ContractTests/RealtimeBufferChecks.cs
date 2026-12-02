using MessageLink.App.Services;
using MessageLink.Core.Services;

// A provider's realtime backlog: Messenger, Instagram and Google Voice drop their oldest events when nobody reads fast
// enough, and a silent drop means the list never hears of those changes. The reader's next event after a drop is a
// ResyncRequired, once however many were dropped, and the newest events follow it.
internal static class RealtimeBufferChecks
{
    public static async Task RunAsync()
    {
        await OverflowResyncsAsync();
        await OneResyncPerOverflowAsync();
        await QuietBufferAsync();
        await EveryWriterPathAsync();
        await ConcurrentWritersAsync();
        BackendsUseIt();
    }

    private static RealtimeEvent Change(int number) => new(RealtimeKind.ChatChanged, "chat-" + number);

    // Reads until `count` events arrived (or the buffer produces nothing more within the patience), then stops the
    // drain.
    private static async Task<List<RealtimeEvent>> Collect(RealtimeBuffer buffer, int count)
    {
        var received = new List<RealtimeEvent>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await buffer.DrainAsync((change, _) =>
            {
                received.Add(change);
                if (received.Count >= count) stop.Cancel();
                return Task.CompletedTask;
            }, stop.Token);
        }
        catch (OperationCanceledException) { }
        return received;
    }

    private static async Task OverflowResyncsAsync()
    {
        var lines = new List<string>();
        var buffer = new RealtimeBuffer(4, lines.Add);
        for (var number = 0; number < 10; number++) Check(buffer.TryWrite(Change(number)), "a drop-oldest buffer always accepts a write");
        var received = await Collect(buffer, 5);
        Check(received.Count == 5, "a resync and the four newest events");
        Check(received[0].Kind == RealtimeKind.ResyncRequired, "the resync comes first");
        Check(received.Skip(1).Select(change => change.ChatId).SequenceEqual(["chat-6", "chat-7", "chat-8", "chat-9"]), "the newest events follow, in order");
        Check(lines.SequenceEqual(["realtime overflow dropped=6 action=resync"]), "one fixed line for the overflow: " + string.Join("|", lines));
        Console.WriteLine("PASS A buffer filled past its capacity hands its reader a resync first, then the newest events in order, and logs one fixed line with the count");
    }

    private static async Task OneResyncPerOverflowAsync()
    {
        var lines = new List<string>();
        var buffer = new RealtimeBuffer(3, lines.Add);
        // Three waves of writes with nobody reading: sixteen events dropped in all, one resync.
        for (var number = 0; number < 19; number++) buffer.TryWrite(Change(number));
        var first = await Collect(buffer, 4);
        Check(first.Count(change => change.Kind == RealtimeKind.ResyncRequired) == 1 && first[0].Kind == RealtimeKind.ResyncRequired, "one resync for sixteen dropped events");
        Check(first.Skip(1).Select(change => change.ChatId).SequenceEqual(["chat-16", "chat-17", "chat-18"]));
        Check(lines.Count == 1 && lines[0] == "realtime overflow dropped=16 action=resync", string.Join("|", lines));
        // Read to the end, then overflow again: that is a second overflow and a second resync.
        for (var number = 20; number < 30; number++) buffer.TryWrite(Change(number));
        var second = await Collect(buffer, 4);
        Check(second[0].Kind == RealtimeKind.ResyncRequired && second.Skip(1).Select(change => change.ChatId).SequenceEqual(["chat-27", "chat-28", "chat-29"]));
        Check(lines.Count == 2 && lines[1] == "realtime overflow dropped=7 action=resync", string.Join("|", lines));
        Console.WriteLine("PASS However many events one overflow drops it costs the reader a single resync, and a later overflow costs another");
    }

    private static async Task QuietBufferAsync()
    {
        var lines = new List<string>();
        var buffer = new RealtimeBuffer(4, lines.Add);
        for (var number = 0; number < 4; number++) buffer.TryWrite(Change(number));
        var received = await Collect(buffer, 4);
        Check(received.Select(change => change.ChatId).SequenceEqual(["chat-0", "chat-1", "chat-2", "chat-3"]), "a buffer that is exactly full drops nothing");
        Check(received.All(change => change.Kind != RealtimeKind.ResyncRequired) && lines.Count == 0, "no resync and no line without a drop");
        // An event written while the reader waits is delivered as it comes.
        var later = Collect(buffer, 1);
        buffer.TryWrite(Change(9));
        Check((await later).Single().ChatId == "chat-9");
        Console.WriteLine("PASS A buffer that never overflows delivers every event in order with no resync and no log line");
    }

    // Google Voice hands the channel's writer to its change publishers; a drop through it counts the same.
    private static async Task EveryWriterPathAsync()
    {
        var lines = new List<string>();
        var buffer = new RealtimeBuffer(2, lines.Add);
        for (var number = 0; number < 5; number++) Check(buffer.Writer.TryWrite(Change(number)));
        var received = await Collect(buffer, 3);
        Check(received[0].Kind == RealtimeKind.ResyncRequired && received.Skip(1).Select(change => change.ChatId).SequenceEqual(["chat-3", "chat-4"]));
        Check(lines.Count == 1 && lines[0] == "realtime overflow dropped=3 action=resync");
        // A logger that throws must not stop the feed.
        var broken = new RealtimeBuffer(1, _ => throw new InvalidOperationException("log"));
        broken.TryWrite(Change(1));
        broken.TryWrite(Change(2));
        var survived = await Collect(broken, 2);
        Check(survived[0].Kind == RealtimeKind.ResyncRequired && survived[1].ChatId == "chat-2");
        Console.WriteLine("PASS A drop through the channel's own writer is counted too, and a logger that fails does not stop the feed");
    }

    // Whatever the writers and the reader interleave, the events stay in order, the newest one always arrives, and a
    // reader that saw a gap in them also saw a resync. (The count of dropped events is raised just after the drop, so a
    // resync may follow the first survivor by an instant; it is never missing.)
    private static async Task ConcurrentWritersAsync()
    {
        const int total = 20000;
        var buffer = new RealtimeBuffer(16);
        var writer = Task.Run(() =>
        {
            for (var number = 1; number <= total; number++) buffer.TryWrite(Change(number));
        });
        var last = 0;
        var gaps = 0;
        var resyncs = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await buffer.DrainAsync(async (change, _) =>
            {
                if (change.Kind == RealtimeKind.ResyncRequired) { resyncs++; return; }
                var number = int.Parse(change.ChatId!["chat-".Length..]);
                Check(number > last, "events arrived out of order");
                if (number != last + 1) gaps++;
                last = number;
                if (number % 64 == 0) await Task.Yield();
                if (number == total) stop.Cancel();
            }, stop.Token);
        }
        catch (OperationCanceledException) { }
        await writer;
        Check(last == total, "the newest event was never delivered");
        Check(gaps == 0 || resyncs > 0, "a gap in the events with no resync at all");
        Console.WriteLine("PASS Under concurrent writers the events stay in order, the newest always arrives, and any gap in them comes with a resync");
    }

    // The three backends keep their own capacities and route every read through the buffer; none keeps its own
    // drop-oldest channel.
    private static void BackendsUseIt()
    {
        var root = RepositoryRoot();
        string Source(string path) => File.ReadAllText(Path.Combine(root, path));
        foreach (var (path, capacity) in new[]
        {
            ("src/MessageLink.Backends/Services/Messenger/MessengerBackend.cs", 512),
            ("src/MessageLink.Backends/Services/Instagram/InstagramBackend.cs", 256),
            ("src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceBackend.cs", 512),
        })
        {
            var source = Source(path);
            Check(source.Contains($"RealtimeBuffer realtime = new({capacity}, ", StringComparison.Ordinal), path + " lost its capacity or its buffer");
            Check(source.Contains("realtime.DrainAsync(receive, cancellationToken)", StringComparison.Ordinal), path + " reads its events around the buffer");
            Check(!source.Contains("BoundedChannelFullMode.DropOldest", StringComparison.Ordinal) && !source.Contains("realtime.Reader", StringComparison.Ordinal),
                path + " still drops without saying so");
        }
        Console.WriteLine("PASS Messenger (512), Instagram (256) and Google Voice (512) keep their capacities and read their events through the resyncing buffer");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at RealtimeBufferChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
