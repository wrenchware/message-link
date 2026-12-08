using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;
using MessageLink.Server;

// The PC's thread copies (ThreadCopies) through their own interface, against a real server's whole history: one saved
// with its revision draws at once after a restart and asks only what changed since; after a reconnect past the server's
// event ring it asks only what changed since; a change that comes during a read lands; a saved copy not held follows a
// change; the one rule for taking a change; and the window drawing what the copies hold, a merge's members each at its own
// revision. Every check ends with history.verify finding no drift.
internal static partial class WholeHistoryChecks
{
    public static async Task ThreadCopiesAsync()
    {
        RevisionRule();
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-thread-copies-" + Guid.NewGuid().ToString("N"));
        try
        {
            await RestartAsync(Path.Combine(folder, "restart"));
            await PastTheRingAsync(Path.Combine(folder, "ring"));
            await ChangeDuringReadAsync(Path.Combine(folder, "during"));
            await WindowDrawsCopiesAsync(Path.Combine(folder, "window"));
            await MergedFromMembersAsync(Path.Combine(folder, "merged"));
            await LateChangeAsync(Path.Combine(folder, "late"));
            await ReadAheadAsync(Path.Combine(folder, "ahead"));
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch (Exception) { } }
    }

    // What a copy at a revision does with a change (ThreadRevision.Take), as the phone's WholeHistory decides it.
    private static void RevisionRule()
    {
        static HistoryChange Change(string from, string to, bool reset = false, bool truncated = false) => new(A, from, to, [], [], reset, truncated);
        Check(ThreadRevision.Take("e.5", Change("e.5", "e.6")) == ChangeTake.Follows, "a copy at the change's start follows it");
        Check(ThreadRevision.Take("e.5", Change("e.3", "e.7")) == ChangeTake.Follows, "a copy inside the change's span follows it");
        Check(ThreadRevision.Take("e.7", Change("e.5", "e.7")) == ChangeTake.Holds && ThreadRevision.Take("e.9", Change("e.5", "e.7")) == ChangeTake.Holds,
            "a copy at or past the change's end already holds it");
        Check(ThreadRevision.Take("e.4", Change("e.5", "e.6")) == ChangeTake.Behind, "a copy short of the change's start is behind");
        Check(ThreadRevision.Take("old.5", Change("e.5", "e.6")) == ChangeTake.Behind && ThreadRevision.Take("old.9", Change("e.5", "e.6")) == ChangeTake.Behind,
            "a copy of another run of the server's store is behind, whatever its number");
        Check(ThreadRevision.Take("e.5", Change("e.5", "e.6", reset: true)) == ChangeTake.Behind && ThreadRevision.Take("e.5", Change("e.5", "e.6", truncated: true)) == ChangeTake.Behind,
            "a change that starts the conversation over, or was too large to carry, is read again");
        Check(ThreadRevision.Take(null, Change("e.5", "e.6")) == ChangeTake.Behind && ThreadRevision.Take("", Change("e.5", "e.6")) == ChangeTake.Behind,
            "a copy with no revision is behind");
        Check(ThreadRevision.After("e.9", Change("e.5", "e.7")) == "e.9" && ThreadRevision.After("e.5", Change("e.5", "e.7")) == "e.7", "a copy is at the later of the two after a change");
        Check(ThreadRevision.Ahead("e.8", "e.7") && !ThreadRevision.Ahead("e.7", "e.7") && !ThreadRevision.Ahead("x.8", "e.7"), "a copy past a sync's answer in the same run is ahead of it");
        Console.WriteLine("PASS A thread copy follows a change from its start up to its end, holds one it is past, and is behind across a gap, a run or a start-over");
    }

    // The app closed with a copy saved; a message arrives meanwhile; the next run draws the saved copy at once, stale, and
    // asks only for what changed since its revision. And with the app running, a saved copy not held takes a change it
    // follows, so opening it draws it at once.
    private static async Task RestartAsync(string folder)
    {
        var service = new Service();
        service.Thread(A, 12);
        service.Thread(B, 6);
        using var rig = new CopyRig(folder, service);
        await rig.Opened;
        var rows = new MemoryRows();
        string revision, otherRevision;
        var (first, before, _) = rig.Client(rows);
        await SubscribedAsync(first);
        foreach (var chat in new[] { A, B })
        {
            await before.GetMessagesAsync(chat);
            while (await before.Copies.OlderAsync(chat) is { MoreOlder: true }) { }
        }
        Check(before.Copies.Copy(A) is { Messages.Count: 12, MoreOlder: false, Fresh: true } && before.Copies.Copy(B) is { Messages.Count: 6 }, "both read whole");
        // Closed, and everything it owed written: what is on this device is what the next run starts from.
        first.Dispose();
        await before.Copies.FlushAsync();
        revision = (await rows.Copies.ReadAsync(A))!.Revision;
        otherRevision = (await rows.Copies.ReadAsync(B))!.Revision;

        // While the app is closed.
        service.Add(A, "a13");
        service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a13"], true));
        await Until(async () => (await rig.History.SyncAsync(new(A, revision))).Messages.Any(m => m.Id == "a13"), "the server takes the message");

        var (second, after, _) = rig.Client(rows);
        var asked = rig.Whole.Count(A);
        var held = await after.Copies.RecallAsync(A);
        Check(held is { Fresh: false, Messages.Count: 12 } && held.Revision == revision && rig.Whole.Count(A) == asked,
            "after a restart the saved copy is held at once, stale, at its revision, with nothing asked");
        await SubscribedAsync(second);
        await after.GetMessagesAsync(A);
        var (since, answer) = rig.Whole.Last(A);
        // Only what changed since the revision the copy reached (the arrival may come to it from the feed first), never the
        // whole conversation again.
        Check(since.Since is not null && !answer.Reset && answer.Messages.Count < 12,
            $"and asks only for what changed since its revision ({since.Since} of {revision}, reset={answer.Reset}: {string.Join(",", answer.Messages.Select(m => m.Id))})");
        Check(after.Copies.Copy(A) is { Fresh: true, MoreOlder: false } copy && copy.Messages.Select(m => m.Id).SequenceEqual(Ids("a", 13)), "the copy is whole with it");
        Console.WriteLine("PASS After a restart a conversation's saved copy is held at once at its revision, and its read asks only what changed since");

        // Not held, with the app running: B's saved copy takes the change.
        var took = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.HistoryChanged += (_, change) => { if (change.ChatId == B && change.Messages.Any(m => m.Id == "b7")) took.TrySetResult(); };
        service.Add(B, "b7");
        service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, B, ["b7"], true));
        await Within(took.Task);
        await Until(async () => { await after.Copies.FlushAsync(); return (await rows.Copies.ReadAsync(B))?.Messages.Any(m => m.Id == "b7") == true; }, "the saved copy takes the change");
        Check(after.Copies.Copy(B) is null && (await after.Copies.KeptAsync(B))?.Count == 7, "it is not held for it");
        Check((await rows.Copies.ReadAsync(B))!.Revision != otherRevision, "its revision moves with it");
        var kept = (await after.Copies.KeptAsync(B))!.Select(m => m.Id).ToArray();
        var keptRevision = (await rows.Copies.ReadAsync(B))!.Revision;
        await after.GetMessagesAsync(B);
        Check(rig.Whole.Last(B) is { Answer.Reset: false } last && last.Asked.Since == keptRevision && after.Copies.Copy(B)!.Messages.Select(m => m.Id).SequenceEqual(kept),
            "opening it reads from its saved copy's revision and finds nothing it lacked");
        Check(await after.Copies.CheckAsync() is { Same: 2, Differ: 0 }, "history.verify finds no drift");
        Console.WriteLine("PASS A saved copy not held takes the change it follows, so opening it asks for nothing; history.verify finds no drift");
    }

    // Offline past the server's event ring: the feed comes back with a resync, the held copy is stale at its revision, and
    // its next read asks only what changed since, not the whole conversation.
    private static async Task PastTheRingAsync(string folder)
    {
        var service = new Service();
        service.Thread(A, 12);
        using var rig = new CopyRig(folder, service, ring: 4);
        await rig.Opened;
        var (client, proxy, door) = rig.Client(new MemoryRows());
        var feed = await SubscribedAsync(client);
        await proxy.GetMessagesAsync(A);
        while (await proxy.Copies.OlderAsync(A) is { MoreOlder: true }) { }
        var revision = proxy.Copies.Copy(A)!.Revision;
        door.Cut();
        await Until(() => !client.IsConnected, "the connection is lost");
        var added = Enumerable.Range(13, 10).Select(n => "a" + n.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        foreach (var id in added)
        {
            service.Add(A, id);
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, [id], true));
        }
        await Until(async () => (await rig.History.SyncAsync(new(A, revision))).Messages.Any(m => m.Id == "a22"), "the server takes every message");
        door.Mend();
        await Until(async () =>
        {
            try { await client.ConnectAsync(); } catch (Exception) { }
            return client.IsConnected;
        }, "the connection is made again");
        var resumed = await SubscribedAsync(client, feed.Head, feed.Epoch);
        Check(resumed.Resync, "the server's ring no longer holds what was missed");
        Check(proxy.Copies.Copy(A) is { Fresh: false } stale && stale.Revision == revision, "the copy is stale at its revision");
        await proxy.GetMessagesAsync(A);
        var (since, answer) = rig.Whole.Last(A);
        Check(since.Since == revision && !answer.Reset && answer.Messages.Count < 22, "its read asks only what changed since its revision");
        Check(proxy.Copies.Copy(A) is { Fresh: true, MoreOlder: false } copy && copy.Messages.Select(m => m.Id).SequenceEqual(Ids("a", 22)), "and the copy is whole");
        Check(await proxy.Copies.CheckAsync() is { Same: 1, Differ: 0 }, "history.verify finds no drift");
        Console.WriteLine("PASS After a reconnect past the server's event ring a copy asks only what changed since its revision; history.verify finds no drift");
    }

    // A change made while a read is out: held for the sync's answer and taken after it, and noted for an older page under
    // way, so the page is kept as the change left it. Neither needs another read.
    private static async Task ChangeDuringReadAsync(string folder)
    {
        var service = new Service();
        service.Thread(A, 6);
        service.Thread(B, 12);
        using var rig = new CopyRig(folder, service);
        await rig.Opened;
        var (client, proxy, _) = rig.Client(null);
        await SubscribedAsync(client);
        await proxy.GetMessagesAsync(A);
        while (await proxy.Copies.OlderAsync(A) is { MoreOlder: true }) { }

        rig.Whole.HoldSync = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = proxy.GetMessagesAsync(A);
        await Within(rig.Whole.SyncHeld.Task);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HistoryChanged += (_, change) => { if (change.ChatId == A && change.Messages.Any(m => m.Id == "a7")) arrived.TrySetResult(); };
        service.Add(A, "a7");
        service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a7"], true));
        await Within(arrived.Task);
        var syncs = rig.Whole.Count(A);
        rig.Whole.ReleaseSync();
        await reading;
        Check(rig.Whole.Count(A) == syncs + 1 && proxy.Copies.Copy(A)!.Messages.Select(m => m.Id).SequenceEqual(Ids("a", 7)),
            "a change that came while the sync was out is in the copy once its answer is");
        var settled = proxy.Copies.Copy(A)!.Messages.Select(m => m.Id).ToArray();
        await proxy.GetMessagesAsync(A);
        Check(rig.Whole.Last(A) is { Answer.Reset: false } && proxy.Copies.Copy(A)!.Messages.Select(m => m.Id).SequenceEqual(settled), "and the next read finds nothing the copy missed");

        await proxy.GetMessagesAsync(B);
        rig.Whole.HoldOlder = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = proxy.Copies.OlderAsync(B);
        await Within(rig.Whole.OlderHeld.Task);
        var reacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HistoryChanged += (_, change) => { if (change.ChatId == B && change.Messages.Any(m => m.Id == "b3" && m.Reactions?.Count == 1)) reacted.TrySetResult(); };
        service.React(B, "b3", "x");
        service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, B, ["b3"], false));
        await Within(reacted.Task);
        rig.Whole.ReleaseOlder();
        var view = await older;
        Check(view is not null && view.Messages.Single(m => m.Id == "b3").Reactions?.Count == 1,
            "an older page read while a message in it changed is kept as the change left it");
        await proxy.GetMessagesAsync(A);
        await proxy.GetMessagesAsync(B);
        Check(await proxy.Copies.CheckAsync() is { Same: 2, Differ: 0 }, "history.verify finds no drift");
        Console.WriteLine("PASS A change during a sync or an older read lands in the copy with no read of its own; history.verify finds no drift");
    }

    // The window draws what the copies hold: a saved copy at once while the read is out, then the copy it became, never
    // a join of the two; a copy of another run of the server's store is replaced, not joined; and a batch reads only what
    // changed.
    private static async Task WindowDrawsCopiesAsync(string folder)
    {
        var service = new Service();
        service.Thread(A, 12);
        using var rig = new CopyRig(folder, service);
        await rig.Opened;
        var rows = new MemoryRows();
        var (first, before, _) = rig.Client(rows);
        await SubscribedAsync(first);
        await before.GetMessagesAsync(A);
        while (await before.Copies.OlderAsync(A) is { MoreOlder: true }) { }
        await before.Copies.FlushAsync();
        first.Dispose();
        service.Add(A, "a13");
        service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a13"], true));
        var revision = (await rows.Copies.ReadAsync(A))!.Revision;
        await Until(async () => (await rig.History.SyncAsync(new(A, revision))).Messages.Any(m => m.Id == "a13"), "the server takes the message");

        var chat = await rig.History.GetChatAsync(A);
        var (client, proxy, _) = rig.Client(rows);
        await SubscribedAsync(client);
        var lines = new List<string>();
        using var history = new ConversationViewModel(proxy, new ConversationCache(), copies: proxy.Copies);
        history.Timed += (_, line) => lines.Add(line);
        rig.Whole.HoldSync = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = history.OpenAsync(chat);
        await Until(() => history.Messages.Count == 12 && history.IsShowingSavedHistory, "the saved copy drawn while the read is out");
        Check(!opening.IsCompleted && history.Status == "Cached history · checking for updates…", "said to be checking");
        rig.Whole.ReleaseSync();
        await opening;
        Check(history.Messages.Select(row => row.Message.Id).SequenceEqual(Ids("a", 13)) && !history.HasMore,
            "then the copy it became, whole: " + string.Join(",", history.Messages.Select(row => row.Message.Id)));
        Check(lines.Any(line => line.StartsWith("history open", StringComparison.Ordinal) && line.Contains(" first=saved held=12 ", StringComparison.Ordinal)), "the open line says so");

        // A batch: one sync, the message drawn from the copy.
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HistoryChanged += (_, change) => { if (change.Messages.Any(m => m.Id == "a14")) arrived.TrySetResult(); };
        service.Add(A, "a14");
        var arrival = new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a14"], true);
        service.Emit(arrival);
        await Within(arrived.Task);
        var syncs = rig.Whole.Count(A);
        await history.ApplyEventsAsync(proxy, [arrival], false, default);
        Check(history.Messages[^1].Message.Id == "a14" && history.Messages.Count == 14 && rig.Whole.Count(A) == syncs + 1, "a batch asks once what changed and draws the copy");
        Console.WriteLine("PASS The window draws a saved copy while its read is out, then the copy it became, and a batch from the copy after one sync");

        // A copy saved in another run of the server's store, holding a message the server has never had below rows it
        // has: the server starts it over, and the window draws the server's newest alone. A join by time would have kept
        // the stranger above them.
        // The window's client closes first, so nothing it still owes lands over the copy put here.
        client.Dispose();
        await proxy.Copies.FlushAsync();
        var stranger = Message(A, "stranger", -5);
        await rows.Copies.WriteAsync(A, new([stranger, .. (await rig.History.SyncAsync(new(A))).Messages], "another-run.3", false));
        var (fresh, reopened, _) = rig.Client(rows);
        await SubscribedAsync(fresh);
        using var other = new ConversationViewModel(reopened, new ConversationCache(), copies: reopened.Copies);
        await other.OpenAsync(chat);
        Check(rig.Whole.Any(item => item.Asked.ChatId == A && item.Asked.Since == "another-run.3" && item.Answer.Reset) && !other.Messages.Any(row => row.Message.Id == "stranger") && other.Messages.Select(row => row.Message.Id).SequenceEqual(Ids("a", 14)) &&
            reopened.Copies.Copy(A) is { } copy && copy.Revision != "another-run.3",
            $"a copy of another run is replaced by the server's newest, not joined: {string.Join(",", other.Messages.Select(row => row.Message.Id))}");
        Check(await reopened.Copies.CheckAsync() is { Same: 1, Differ: 0 }, "history.verify finds no drift");
        Console.WriteLine("PASS A saved copy of another run of the server's store is started over, never joined; history.verify finds no drift");
    }

    // A merge drawn from its members' copies, each at its own revision: down to where every member with older pages
    // still reaches (below it one of them has rows not read yet, and rows drawn there would sit over a gap), then further
    // as the member holding the rest back reads its older pages, every row once, in order.
    private static async Task MergedFromMembersAsync(string folder)
    {
        var service = new Service();
        service.Thread(A, 0);
        service.Thread(B, 0);
        var order = new List<string>();
        for (var n = 1; n <= 60; n++)
            foreach (var chat in new[] { A, B })
            {
                var message = chat[^1] + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                service.Add(chat, message);
                order.Add(message);
            }
        using var rig = new CopyRig(folder, service);
        await rig.Opened;
        var (client, proxy, _) = rig.Client(null);
        await SubscribedAsync(client);
        var merges = new MergedConversations(new PrivateState(new MemoryRows(), () => Task.FromResult<string?>("profile")));
        ChatSummary Person(ChatSummary chat) => chat with { Participants = [new(chat.Id + ":person", "Person")] };
        var id = await merges.MergeAsync("Both", [Person(await rig.History.GetChatAsync(A)), Person(await rig.History.GetChatAsync(B))]);
        using var history = new ConversationViewModel(new MergedChatReader(proxy, merges), new ConversationCache(merges), merges: merges, copies: proxy.Copies);
        await history.OpenAsync(merges.Summary(id));
        string[] Drawn() => [.. history.Messages.Select(row => row.Message.Id)];
        // What the copies hold now, down to the newest oldest message among the members with more to read.
        string[] Composed()
        {
            var copies = new[] { proxy.Copies.Copy(A)!, proxy.Copies.Copy(B)! };
            var edge = copies.Where(copy => copy.MoreOlder).Select(copy => copy.Messages[0].Timestamp).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            return [.. copies.SelectMany(copy => copy.Messages).Where(m => m.Timestamp >= edge).OrderBy(m => m.Timestamp).Select(m => m.Id)];
        }
        // The open draws the newest DrawnRows of that; Load earlier draws more of what is held before it reads.
        bool NewestHeld() => Composed() is var held && Drawn().SequenceEqual(held.TakeLast(Drawn().Length));
        Check(Drawn().Length == Math.Min(ConversationViewModel.DrawnRows, Composed().Length) && NewestHeld() && history.HasMore,
            $"the merge drawn from its members' copies down to where both reach: {Drawn().Length} rows, {string.Join(",", Drawn().Take(4))}");
        Check(Drawn().SequenceEqual(order.TakeLast(Drawn().Length)), "with no gap in either member");
        Check(proxy.Copies.Copy(A)!.Revision != proxy.Copies.Copy(B)!.Revision, "each member at its own revision");
        for (var loads = 0; loads < 30 && history.HasMore && !history.OlderLoadFailed; loads++)
        {
            await history.LoadOlderCommand.ExecuteAsync(null);
            Check(NewestHeld() && Drawn().SequenceEqual(order.TakeLast(Drawn().Length)), "every page back drawn from the copies, with no gap");
        }
        Check(Drawn().SequenceEqual(order) && !history.HasMore && !history.OlderLoadFailed,
            $"reading back the member holding the rest back draws every row once, in order: {Drawn().Length}");
        Check(await proxy.Copies.CheckAsync() is { Same: 2, Differ: 0 }, "history.verify finds no drift");
        Console.WriteLine("PASS A merge is drawn from its members' copies at their own revisions, down to where all reach, and reads back the one holding it");
    }

    // A subscription with its opening resync read, so the copies it unsettles are unsettled before the check reads.
    private static async Task<ClientEvents> SubscribedAsync(ProtocolClient client, long? since = null, string? epoch = null)
    {
        var events = await client.SubscribeEventsAsync(since, epoch);
        if (events.Resync) while (await Within(events.ReadAsync()) is { IsResync: false }) { }
        return events;
    }

    // A change the copy takes after its view's last read (the server answered that read before its own read of the service
    // was done) is drawn with no batch; and an older page the server could not fill yet is a failure to try again, asked
    // once, not a page that brought nothing.
    private static async Task LateChangeAsync(string folder)
    {
        var service = new Service();
        service.Thread(A, 6);
        service.Thread(B, 12);
        using var rig = new CopyRig(folder, service);
        await rig.Opened;
        var (client, proxy, _) = rig.Client(null);
        await SubscribedAsync(client);
        var drawing = new Posted();
        var was = SynchronizationContext.Current;
        ConversationViewModel history;
        SynchronizationContext.SetSynchronizationContext(drawing);
        try { history = new ConversationViewModel(proxy, new ConversationCache(), copies: proxy.Copies); }
        finally { SynchronizationContext.SetSynchronizationContext(was); }
        using (history)
        {
            await history.OpenAsync(await rig.History.GetChatAsync(A));
            Check(history.Messages[^1].Message.Id == "a6", "opened");
            var drawnBefore = history.Messages.Count;
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.HistoryChanged += (_, change) => { if (change.Messages.Any(m => m.Id == "a7")) arrived.TrySetResult(); };
            service.Add(A, "a7");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a7"], true));
            await Within(arrived.Task);
            await Until(() => drawing.Waiting > 0, "a drawing is asked for");
            drawing.Pump();
            Check(history.Messages[^1].Message.Id == "a7" && history.Messages.Count == drawnBefore + 1, $"a change the copy took after the view's read is drawn with no batch: drawn {string.Join(",", history.Messages.Select(row => row.Message.Id))} copy {string.Join(",", proxy.Copies.Copy(A)!.Messages.Select(m => m.Id))} busy={history.IsBusy}");

            await history.OpenAsync(await rig.History.GetChatAsync(B));
            Check(history.HasMore && history.Messages.Count == 5, "the newest five of twelve");
            var olders = rig.Whole.Olders;
            rig.Whole.EmptyOlder = 1;
            await history.LoadOlderCommand.ExecuteAsync(null);
            Check(history.OlderLoadFailed && history.HasMore && history.Messages.Count == 5 && rig.Whole.Olders == olders + 1, "a page the server could not fill yet is a failure, asked once");
            await history.LoadOlderCommand.ExecuteAsync(null);
            Check(!history.OlderLoadFailed && history.Messages.Count > 5, "and asking again reads it");
        }
        Console.WriteLine("PASS A change a copy takes after its view's read is drawn with no batch; an older page not filled yet is a failure, asked once");
    }

    // The drawing thread of a window, as a queue a check runs when it chooses.
    private sealed class Posted : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> queue = new();
        public int Waiting => queue.Count;
        public override void Post(SendOrPostCallback callback, object? state) => queue.Enqueue((callback, state));
        public void Pump() { while (queue.TryDequeue(out var item)) item.Callback(item.State); }
    }

    private static string[] Ids(string prefix, int count) => [.. Enumerable.Range(1, count).Select(n => prefix + n.ToString(System.Globalization.CultureInfo.InvariantCulture))];

    // A server's whole history over a service, its syncs and older reads recorded and held when a check asks, served to
    // clients that each reach it through a door a check can cut and mend.
    private sealed class CopyRig : IDisposable
    {
        public readonly ConversationHistory History;
        public readonly Recorded Whole;
        private readonly EventLog events;
        private readonly ProtocolServices services;
        private readonly List<IDisposable> clients = [];

        public CopyRig(string folder, Service service, int ring = EventLog.DefaultCapacity)
        {
            History = Make(folder, new AesProtector(), service, [], refuse: null);
            History.Start();
            events = new EventLog(History.Over(service), capacity: ring);
            History.Attach(events);
            events.Start();
            Whole = new Recorded(History);
            services = new ProtocolServices(Chats: History, Sender: History, Peek: History, History: History, WholeHistory: Whole, Events: events);
        }

        public Task Opened => History.Opened;

        public (ProtocolClient Client, MessagingProxy Proxy, SharedRig.Door Door) Client(MemoryRows? rows, int protocol = ProtocolVersion.Current)
        {
            var door = new SharedRig.Door(token =>
            {
                // A bare dispatcher over the history checked here, as its own server.
                var (clientEnd, serverEnd) = ProtocolRig.CreatePair();
                _ = new ProtocolDispatcher(serverEnd, services, "0.0-test", new ProtocolCallStats("protocol served", null)).Start();
                return Task.FromResult<IFrameChannel>(clientEnd);
            });
            var client = new ProtocolClient(door.ConnectAsync, "0.0-test", protocol: protocol)
            {
                ReconnectDelay = TimeSpan.FromMilliseconds(5), MaxReconnectDelay = TimeSpan.FromMilliseconds(40), CallRetryInterval = TimeSpan.FromMilliseconds(5),
            };
            var proxy = new MessagingProxy(client, new ServerStateCache());
            proxy.Copies.SaveDelay = TimeSpan.FromMilliseconds(20);
            if (rows is not null) proxy.Copies.KeepSaved(rows.Copies);
            lock (clients) clients.Add(client);
            return (client, proxy, door);
        }

        public void Dispose()
        {
            lock (clients) foreach (var client in clients) try { client.Dispose(); } catch (Exception) { }
            events.Dispose();
            History.Dispose();
        }
    }

    // The server's whole history, each sync's question and answer kept, and a sync or an older read held, once its
    // answer is made, while a check sets Hold.
    private sealed class Recorded(IWholeHistory inner) : IWholeHistory
    {
        private readonly List<(HistorySyncParams Asked, HistorySyncResult Answer)> answered = [];
        public TaskCompletionSource? HoldSync, HoldOlder;
        public readonly TaskCompletionSource SyncHeld = new(TaskCreationOptions.RunContinuationsAsynchronously), OlderHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? heldSync, heldOlder;

        public bool Any(Func<(HistorySyncParams Asked, HistorySyncResult Answer), bool> test) { lock (answered) return answered.Any(test); }
        public int Count(string chatId) { lock (answered) return answered.Count(item => item.Asked.ChatId == chatId); }
        public (HistorySyncParams Asked, HistorySyncResult Answer) Last(string chatId) { lock (answered) return answered.Last(item => item.Asked.ChatId == chatId); }
        public void ReleaseSync() => heldSync?.TrySetResult();
        public void ReleaseOlder() => heldOlder?.TrySetResult();
        // Every sync asked, answered or refused, in order.
        private readonly List<HistorySyncParams> asked = [];
        public HistorySyncParams[] Asked(string chatId) { lock (asked) return [.. asked.Where(item => item.ChatId == chatId)]; }

        public async Task<HistorySyncResult> SyncAsync(HistorySyncParams request, CancellationToken cancellationToken = default)
        {
            lock (asked) asked.Add(request);
            var answer = await inner.SyncAsync(request, cancellationToken);
            if (Interlocked.Exchange(ref HoldSync, null) is { } hold)
            {
                heldSync = hold;
                SyncHeld.TrySetResult();
                await hold.Task;
            }
            lock (answered) answered.Add((request, answer));
            return answer;
        }

        // Older reads asked, and how many of the next ones answer empty while saying there is more (the server still
        // reading its service).
        public int Olders, EmptyOlder;

        public async Task<HistoryOlderResult> OlderAsync(HistoryOlderParams request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Olders);
            if (Interlocked.Decrement(ref EmptyOlder) >= 0) return new([], true, false);
            Interlocked.Exchange(ref EmptyOlder, 0);
            var answer = await inner.OlderAsync(request, cancellationToken);
            if (Interlocked.Exchange(ref HoldOlder, null) is { } hold)
            {
                heldOlder = hold;
                OlderHeld.TrySetResult();
                await hold.Task;
            }
            return answer;
        }

        public Task<HistoryChangesResult> ChangesAsync(HistoryChangesParams request, CancellationToken cancellationToken = default) => inner.ChangesAsync(request, cancellationToken);
        public Task<HistoryFeedResult> FeedAsync(HistoryFeedParams request, CancellationToken cancellationToken = default) => inner.FeedAsync(request, cancellationToken);
        public Task<HistoryVerifyResult> VerifyAsync(HistoryVerifyParams request, CancellationToken cancellationToken = default) => inner.VerifyAsync(request, cancellationToken);
        public Task<HistoryMirrorResult> MirrorAsync(HistoryMirrorParams request, CancellationToken cancellationToken = default) => inner.MirrorAsync(request, cancellationToken);
    }

    // A device's protected rows in memory, and the saved thread copies over them (SavedThreadCopies), as the window keeps
    // them.
    private sealed class MemoryRows : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);
        public MemoryRows() => Copies = new SavedThreadCopies(new PrivateState(this, () => Task.FromResult<string?>("profile")));
        public SavedThreadCopies Copies { get; }
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.GetValueOrDefault(key)); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (values) values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (values) values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]); }
    }
}
