using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;
using MessageLink.Storage;
using MessageLink.Presentation.Services;
using Part = MessageLink.Presentation.Services.ConversationExportText.Part;

// The server's whole history: a conversation filled from the service's newest page, read back from the copy, extended
// further back from the service, kept up from events written before they go on, synced by revision, caught up after a
// reconnect (joined, or started over past a gap), told of a message gone on the service, kept across a restart, and
// served only to clients of protocol 24.
internal static partial class WholeHistoryChecks
{
    private const string A = "svc:a", B = "svc:b";

    public static async Task IndexAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-index-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "history.db");
        var protector = new Protector();
        try
        {
            string epoch;
            using (var db = new HistoryDatabase(path, protector))
            {
                await db.OpenAsync();
                epoch = db.Epoch;
                await db.WriteAsync(new(A, [new("synthetic", 1, System.Text.Encoding.UTF8.GetBytes("{\"id\":\"synthetic\"}"))], []));
            }
            Verify();
            // Reproduce a version-2 file made before the additive index existed.
            using (var connection = Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DROP INDEX messages_seq";
                command.ExecuteNonQuery();
            }
            using (var db = new HistoryDatabase(path, protector))
            {
                await db.OpenAsync();
                Check(db.Epoch == epoch && await db.CountAsync(A) == 1, "existing history survives adding its feed index");
            }
            Verify();
            Console.WriteLine("PASS Whole history feed index exists on new and existing version-2 files, and serves feed range queries");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }

        SqliteConnection Open()
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            return connection;
        }
        void Verify()
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            Check(Convert.ToInt32(command.ExecuteScalar()) == 2, "the file remains readable by version-2 servers");
            foreach (var query in new[]
            {
                "SELECT seq, length(payload) FROM messages WHERE seq>0 ORDER BY seq LIMIT 100",
                "SELECT DISTINCT chat FROM messages WHERE seq>0 AND seq<=100",
                "SELECT id, chat, ord, seq, removed, payload FROM messages WHERE seq>0 AND seq<=100 ORDER BY seq",
                "SELECT EXISTS(SELECT 1 FROM messages WHERE seq>0)",
            })
            {
                command.CommandText = "EXPLAIN QUERY PLAN " + query;
                using var reader = command.ExecuteReader();
                var plan = new List<string>();
                while (reader.Read()) plan.Add(reader.GetString(3));
                Check(plan.Any(line => line.Contains("messages_seq", StringComparison.Ordinal)), "feed query uses the sequence index");
                Check(!plan.Any(line => line.Contains("SCAN messages", StringComparison.Ordinal)), "feed query does not scan the message table");
            }
        }
    }

    public static async Task RunAsync()
    {
        await WorkQueueMergeAsync();
        await WorkQueueBudgetAsync();
        await RetryRetiredByAReadAsync();
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-" + Guid.NewGuid().ToString("N"));
        var protector = new Protector();
        var service = new Service();
        service.Thread(A, 12);
        service.Thread(B, 3);
        var lines = new List<string>();
        try
        {
            var history = Make(folder, protector, service, lines, refuse: B);
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();

            // A first page fills the conversation from the service's newest page and hands out the copy's own cursor.
            var first = await history.GetMessagesAsync(A);
            Check(first.Items.Count == 5 && first.HasMore && first.OldestCursor?.StartsWith("h1|", StringComparison.Ordinal) == true, "first page from the fill");
            Check(service.PageReads == 1 && first.Items[^1].Id == "a12" && first.Items[0].Id == "a8", "newest five, oldest first");
            // Further back than the copy holds is read from the service (page after page, up to a page of the copy's
            // own) and kept.
            var older = await history.GetMessagesAsync(A, first.OldestCursor);
            Check(older.Items.Select(m => m.Id).SequenceEqual(["a1", "a2", "a3", "a4", "a5", "a6", "a7"]) && !older.HasMore && older.OldestCursor is null
                && service.PageReads == 3, "older pages extend the floor to the service's start");
            var reads = service.PageReads;
            var whole = await history.GetMessagesAsync(A);
            Check(whole.Items.Count == 12 && !whole.HasMore && service.PageReads == reads, "the whole conversation from the copy, no service read");
            var start = await history.SyncAsync(new(A));
            Check(start.Reset && start.Messages.Count == 12 && start.Complete && !start.MoreOlder, "a sync with nothing held is a reset");
            Console.WriteLine("PASS Whole history fills a conversation from its newest page, reads further back from the service once, and serves it all from the copy");

            // An arriving message goes on at once and is read into the copy beside it: the history change follows,
            // carrying it, and a resolve asked as the event arrives waits for that same read rather than read the
            // service again.
            using var feed = events.Subscribe();
            service.Add(A, "a13");
            service.HoldResolves();
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a13"], true));
            var after = await NextRealtimeAsync(feed);
            Check(after.Kind == RealtimeKind.MessageChanged, "the event goes on while its message is still being read");
            var asked = history.ResolveMessageAsync(A, "a13");
            service.ReleaseResolves();
            Check((await asked).Id == "a13" && service.Resolves == 1, "a resolve during the event's read waits for that read");
            var change = await NextHistoryAsync(feed);
            Check(change.ChatId == A && change.From == start.Revision && change.Messages.Single().Id == "a13" && !change.Reset, "a history change carries the message");
            Check((await history.ResolveMessageAsync(A, "a13")).Id == "a13" && service.Resolves == 1, "a resolve after the event is the copy's");
            var synced = await history.SyncAsync(new(A, start.Revision));
            Check(!synced.Reset && synced.Messages.Single().Id == "a13" && synced.Revision == change.To, "a sync from a revision is only what changed");

            // A reaction changes one message; a removal is announced by id.
            service.React(A, "a3", "❤");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a3"], false));
            await NextHistoryAsync(feed);
            service.Emit(new RealtimeEvent(RealtimeKind.MessageDeleted, A, ["a5"]));
            await NextHistoryAsync(feed);
            var patched = await history.SyncAsync(new(A, synced.Revision));
            Check(patched.Messages.Single().Id == "a3" && patched.Messages[0].Reactions.Count == 1 && patched.Removed.SequenceEqual(["a5"]), "reaction and removal since");
            Check((await history.GetMessagesAsync(A)).Items.All(m => m.Id != "a5"), "a removed message is gone from pages");
            // The same message read again unchanged takes no number.
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a3"], false));
            await NextRealtimeAsync(feed);
            await history.SettledAsync();
            Check((await history.SyncAsync(new(A, patched.Revision))).Messages.Count == 0, "an unchanged read is no change");
            Console.WriteLine("PASS Whole history reads an event's messages beside the feed, numbers each change, and syncs only what changed");

            // A reconnect, then one live message before the catch-up runs: the catch-up still reads back to what was
            // known whole, so nothing between is lost.
            service.Emit(new RealtimeEvent(RealtimeKind.Disconnected, Scope: "svc:"));
            // The service is still loading its older pages from here on: a read the gap sets going before the reconnect
            // (a sync's refresh of a conversation marked suspect) meets the same loading page as the catch-up and is
            // put off too. Turned on only at the reconnect, such a read could close the gap first under load, leaving
            // the catch-up nothing older to read, and the wait below timed out (4 of 6 full runs).
            service.RefreshingOlder = true;
            service.Add(A, Enumerable.Range(100, 12).Select(i => "m" + i).ToArray());
            service.Add(A, "m-live");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["m-live"], true));
            await NextRealtimeAsync(feed);
            await history.SettledAsync();
            var beforeReconnect = (await history.SyncAsync(new(A, patched.Revision))).Revision;
            // A page the service is still loading puts the catch-up off and changes nothing; the next one joins.
            service.Emit(new RealtimeEvent(RealtimeKind.Connected, Scope: "svc:"));
            await Within(service.RefreshingServed.Task, "the catch-up meeting a page still loading");
            Check(!(await history.SyncAsync(new(A, beforeReconnect))).Reset, "a page still loading never starts a conversation over");
            service.RefreshingOlder = false;
            service.Emit(new RealtimeEvent(RealtimeKind.ResyncRequired, Scope: "svc:"));
            await Until(async () => (await history.SyncAsync(new(A, beforeReconnect))).Messages.Count >= 12, "the missed messages after a reconnect");
            var caught = await history.SyncAsync(new(A, beforeReconnect));
            Check(!caught.Reset && Enumerable.Range(100, 12).All(i => caught.Messages.Any(m => m.Id == "m" + i)), "every missed message is in the copy, none skipped by the live one");
            Console.WriteLine("PASS Whole history reads back past a live message after a reconnect, and a page still loading changes nothing");
            patched = caught;

            // A reconnect after twenty messages nobody announced: read back until the pages meet what is held, and
            // joined.
            service.Add(A, Enumerable.Range(14, 20).Select(i => "a" + i).ToArray());
            var beforeGap = (await history.SyncAsync(new(A, patched.Revision))).Revision;
            service.Emit(new RealtimeEvent(RealtimeKind.Connected, Scope: "svc:"));
            await Until(async () => (await history.SyncAsync(new(A, beforeGap))).Messages.Count == 20, "joined after a reconnect");
            var joined = await history.SyncAsync(new(A, beforeGap));
            Check(!joined.Reset && joined.Messages.Select(m => m.Id).Order().SequenceEqual(Enumerable.Range(14, 20).Select(i => "a" + i).Order()), "the gap's messages, no reset");
            // A message gone on the service (unsent elsewhere) is gone from the copy when a page that spans it lacks
            // it.
            service.Remove(A, "a30");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, null));
            await Until(async () => (await history.SyncAsync(new(A, joined.Revision))).Removed.Contains("a30"), "absent from a spanning page");
            var absent = await history.SyncAsync(new(A, joined.Revision));
            // What a read found that no event announced is said as events too, marked as history, so a client that
            // keeps its own copy (the PC) hears of it: the twenty the reconnect joined, and the one that went.
            await UntilRealtimeAsync(feed, change => change is { Kind: RealtimeKind.MessageChanged, IsHistory: true, IsNewMessage: false } && change.ChatId == A
                && change.Ids!.Contains("a33"), "a found message said as a history-marked event");
            await UntilRealtimeAsync(feed, change => change is { Kind: RealtimeKind.MessageDeleted } && change.ChatId == A && change.Ids!.Contains("a30"),
                "a message found gone said as a deletion");
            // A page asked while an event's message is still being read waits for it, rather than hand out a copy that
            // a client then keeps as current.
            service.Add(A, "a-late");
            service.HoldResolves();
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a-late"], true));
            await UntilRealtimeAsync(feed, change => change.Ids?.Contains("a-late") == true, "the late message's event");
            var lateAsk = history.GetMessagesAsync(A);
            // Fixed: nothing signals that the page has reached the event's read and is waiting there.
            await Task.Delay(150);
            Check(!lateAsk.IsCompleted, "a page asked during an event's read waits for it");
            service.ReleaseResolves();
            Check((await lateAsk).Items.Any(m => m.Id == "a-late"), "and holds its message");
            Console.WriteLine("PASS Whole history says what a read found as history-marked events, and serves a page only after the events under way are written");
            // More than the catch-up reads back: the conversation starts over, and every copy of it is told to replace
            // itself.
            service.Add(A, Enumerable.Range(40, HistoryCopy.MaxCatchUpPages * 5 + 5).Select(i => "a" + i).ToArray());
            service.Emit(new RealtimeEvent(RealtimeKind.Connected, Scope: "svc:"));
            await Until(async () => (await history.SyncAsync(new(A, absent.Revision))).Reset, "a gap too long starts over");
            var restarted = await history.SyncAsync(new(A, absent.Revision));
            Check(restarted.Messages.Count == WholeHistoryLimits.DefaultPage && restarted.MoreOlder && !restarted.Complete, "the newest of the restarted conversation");
            Console.WriteLine("PASS Whole history joins a reconnect's missed messages, drops what went on the service, and starts over past a long gap");

            // A conversation the budget does not allow is not filled by an arrival, and nothing is read for it.
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, B, ["b3"], true));
            // Fixed: the walker re-queues work the budget refuses, so no state says the arrival was taken and put off.
            await Task.Delay(300);
            Check(service.ReadsOf(B) == 0 && history.Queued == 1, "a background fill waits for the budget");
            // Opening it is a read someone asked for.
            Check((await history.GetMessagesAsync(B)).Items.Count == 3 && service.ReadsOf(B) == 1, "an open reads it whatever the budget");

            // A conversation filled while the service had nothing of it (a Messenger encrypted one this device holds no
            // messages of) takes where it begins from the first read that brings messages, and reads further back from
            // there.
            const string C = "svc:c";
            service.Thread(C, 0);
            Check((await history.GetMessagesAsync(C)).Items.Count == 0, "an empty conversation fills empty");
            service.Add(C, Enumerable.Range(1, 8).Select(i => "c" + i).ToArray());
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, C, null));
            await Until(async () => (await history.GetMessagesAsync(C)).Items.Count == 5, "the empty conversation's first messages");
            var cFirst = await history.GetMessagesAsync(C);
            Check(cFirst.HasMore && cFirst.Items[0].Id == "c4", "an empty fill that gains messages knows there is more");
            Check((await history.GetMessagesAsync(C, cFirst.OldestCursor)).Items.Select(m => m.Id).SequenceEqual(["c1", "c2", "c3"]), "and reads further back from them");

            // Changes since a revision name the conversations that changed.
            var changes = await history.ChangesAsync(new(restarted.Revision));
            Check(!changes.Reset && changes.Chats.Select(c => c.ChatId).Order().SequenceEqual(new[] { B, "svc:c" }.Order()), "changed conversations since");
            Check((await history.ChangesAsync(new("another.1"))).Reset, "another epoch is a reset");
            Console.WriteLine("PASS Whole history waits for the budget before a background fill, reads an opened conversation at once, and names what changed");

            // Over the protocol: a client is served and fed history changes; one of 23 is refused at its greeting.
            var services = new ProtocolServices(Chats: history, Sender: history, WholeHistory: history, Events: events);
            using (var wire = ProtocolRig.Start(services, "0.0-test"))
            {
                await wire.Client.ConnectAsync();
                var heard = new List<HistoryChange>();
                wire.Client.HistoryChanged += (_, change) => { lock (heard) heard.Add(change); };
                await wire.Client.SubscribeEventsAsync(null, null);
                var remote = await wire.Client.CallAsync<HistorySyncParams, HistorySyncResult>(ProtocolMethods.HistorySync, new(B));
                Check(remote.Reset && remote.Messages.Count == 3, "history.sync over the wire");
                service.Add(B, "b4");
                service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, B, ["b4"], true));
                await Until(() => (heard.Any(h => h.ChatId == B && h.Messages.Any(m => m.Id == "b4"))), "a client of 24 hears the change");
                var olderRemote = await wire.Client.CallAsync<HistoryOlderParams, HistoryOlderResult>(ProtocolMethods.HistoryOlder,
                    new(A, restarted.Messages[0].Timestamp, restarted.Messages[0].SortKey, restarted.Messages[0].Id, 5));
                Check(olderRemote.Messages.Count == 5 && olderRemote.More, "history.older over the wire");
            }
            // A bare dispatcher: a server from before a protocol, which no composed server is.
            var (oldEnd, oldServer) = ProtocolRig.CreatePair();
            var oldDispatcher = new ProtocolDispatcher(oldServer, services, "0.0-test");
            var serving = oldDispatcher.Start();
            using (var old = new ProtocolClient(oldEnd, "0.0-test", protocol: ProtocolVersion.ConversationSync))
                Check(await ProtocolTransportChecks.Catch(() => old.ConnectAsync()) is MessageLink.Core.Backend.BackendException { Message: ProtocolClient.VersionSentence }, "a client of 23 was served");
            try { await serving.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            Console.WriteLine("PASS Whole history is served and fed over the protocol, and a client of 23 is refused at its greeting");

            // Kept across a restart: the same revisions mean the same thing.
            var kept = await history.SyncAsync(new(A));
            history.Dispose();
            var again = Make(folder, protector, service, lines, refuse: null);
            again.Start();
            await again.Opened;
            var reopened = await again.SyncAsync(new(A, kept.Revision));
            Check(!reopened.Reset && reopened.Messages.Count == 0 && reopened.Revision == kept.Revision, "a revision survives a restart");
            again.Dispose();
            // A store whose key no longer opens starts over under a new epoch.
            var lost = Make(folder, new Protector(), service, lines, refuse: null);
            lost.Start();
            await lost.Opened;
            Check((await lost.SyncAsync(new(A, kept.Revision))).Reset, "a new epoch resets every copy");
            lost.Dispose();
            Check(lines.Any(line => line.StartsWith("history fill ", StringComparison.Ordinal)) && lines.All(line => !line.Contains("a13", StringComparison.Ordinal)),
                "fixed-format lines with no ids");
            Console.WriteLine("PASS Whole history keeps its revisions across a restart and starts every copy over when its key is lost");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
        }
    }

    public static async Task TimestampsAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-ties-" + Guid.NewGuid().ToString("N"));
        var protector = new Protector();
        var service = new Service { PageSize = 1000 };
        var at = DateTimeOffset.UnixEpoch.AddDays(20000);
        // Sort keys tie too, and ids run against insertion order. A second group shares the millisecond but not the
        // full timestamp.
        var tied = Enumerable.Range(0, 800).Select(i => Message(A, $"tie-{799 - i:D4}", 0) with
        {
            Timestamp = i < 600 ? at : at.AddTicks(5000), SortKey = (i / 3).ToString("D4", System.Globalization.CultureInfo.InvariantCulture),
        });
        var expected = tied.Append(Message(A, "earlier", 0) with { Timestamp = at.AddMilliseconds(-1) })
            .Append(Message(A, "later", 0) with { Timestamp = at.AddMilliseconds(1) }).OrderBy(HistoryPosition.Of).ToArray();
        service.Thread(A, expected);
        try
        {
            for (var run = 0; run < 2; run++)
            {
                service.RejectReads = run > 0;
                using var history = Make(folder, protector, service, [], refuse: null);
                history.Start();
                await history.Opened;
                var found = new List<ChatMessage>();
                string? cursor = null;
                do
                {
                    var page = await history.GetMessagesAsync(A, cursor);
                    Check(page.Items.Count > 0 && page.Items.Count <= WholeHistoryLimits.DefaultPage, "tied page is nonempty and bounded");
                    found.AddRange(page.Items);
                    Check(page.HasMore == (page.OldestCursor is not null), "tied page has a cursor exactly while more remain");
                    Check(page.OldestCursor is null || page.OldestCursor != cursor, "tied page advances its full position");
                    cursor = page.OldestCursor;
                    Check(found.Count <= expected.Length, "tied pagination does not repeat messages");
                } while (cursor is not null);
                Check(found.Count == expected.Length && found.Select(m => m.Id).Distinct().Count() == expected.Length
                    && found.OrderBy(HistoryPosition.Of).Select(m => m.Id).SequenceEqual(expected.Select(m => m.Id)), "every tied message exactly once");
                var newest = await history.SyncAsync(new(A, null, 37));
                Check(newest.Messages.Select(m => m.Id).SequenceEqual(expected.TakeLast(37).Select(m => m.Id)) && newest.MoreOlder,
                    "newest chooses the true last messages within a millisecond");
                var held = await history.ReadHeldAsync(A, at, 19);
                Check(held is { Complete: false } && held.Messages.Select(m => m.Id).SequenceEqual(expected.TakeLast(19).Select(m => m.Id)),
                    "held newest respects submillisecond lower bound and reports more");
                var tail = await history.ReadHeldAsync(A, at.AddTicks(5000), 19);
                Check(tail is not null && tail.Complete == (run == 0) && tail.Messages.Single().Id == "later",
                    "held newest has the entire suffix, but a restarted offline service remains suspect");

                var forward = new List<ChatMessage>();
                var next = at;
                while (true)
                {
                    var window = await history.ReadWindowAsync(A, next, 0, 17);
                    forward.AddRange(window.Messages);
                    Check(window.Messages.Count > 0 && forward.Count < expected.Length, "forward time windows advance without duplicates");
                    if (!window.MoreNewer) break;
                    next = window.Messages[^1].Timestamp.AddTicks(1);
                }
                Check(forward.Select(m => m.Id).SequenceEqual(expected.Skip(1).Select(m => m.Id)), "time windows never split tied timestamps or drop their next group");
                var backward = new List<ChatMessage>();
                next = at.AddMilliseconds(2);
                while (true)
                {
                    var window = await history.ReadWindowAsync(A, next, 17, 0);
                    backward.InsertRange(0, window.Messages);
                    Check(window.Messages.Count > 0 && backward.Count <= expected.Length, "backward time windows advance without duplicates");
                    if (!window.MoreOlder) break;
                    next = window.Messages[0].Timestamp;
                }
                Check(backward.Select(m => m.Id).SequenceEqual(expected.Select(m => m.Id)), "backward time windows include every tied message");
                Check(service.PageReads == 1, "reopening and all tied reads use the stored copy");
                Console.WriteLine(run == 0
                    ? "PASS Whole history pages 800 messages in one millisecond exactly once; newest, held and time windows preserve ties and end flags"
                    : "PASS Whole history tied pagination and time windows remain complete after reopening the store with provider reads refused");
            }
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    /// <summary> The PC's copies of the server's whole history (ThreadCopies, behind MessagingProxy): every newest
    /// read asks only what changed, older pages, a message and the held rows come from a copy known current with no
    /// call, a change patches the copy but only a sync asked after its event settles it, reads at once share one sync,
    /// a full copy leaves older pages to the server, a resync or a service's reconnect makes it ask again, a stale
    /// conversation is read again behind a sync, and a server that keeps no whole history is read page by page.
    /// </summary>
    public static async Task ClientAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-client-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        service.Thread(A, 12);
        service.Thread(B, 120);
        var lines = new List<string>();
        var rigs = new List<IDisposable>();
        async Task<(LoopbackProtocol Wire, MessagingProxy Proxy)> RigAsync(Service source, string name, TimeSpan? openRefresh = null, bool subscribe = true)
        {
            var history = Make(Path.Combine(folder, name), new Protector(), source, lines, refuse: null, openRefresh);
            history.Start();
            await history.Opened;
            var events = new EventLog(history.Over(source));
            history.Attach(events);
            events.Start();
            var wire = ProtocolRig.Start(new ProtocolServices(Chats: history, Sender: history, Peek: history, History: history, WholeHistory: history, Events: events), "0.0-test");
            rigs.AddRange([wire, events, history]);
            await wire.Client.ConnectAsync();
            if (subscribe) await wire.Client.SubscribeEventsAsync(null, null);
            return (wire, new MessagingProxy(wire.Client, new ServerStateCache()));
        }
        try
        {
            var (wire, proxy) = await RigAsync(service, "main");
            proxy.Copies.MaxMessages = 60;
            int Served(string method) { wire.Served.Flush(); return wire.Served.Count(method); }
            static string[] Ids(Page<ChatMessage> page) => page.Items.Select(m => m.Id).ToArray();

            // Opening asks what changed every time; a message and older pages come from the copy.
            var first = await proxy.GetMessagesAsync(A);
            Check(first.Items.Count == 5 && first.HasMore && first.Items[^1].Id == "a12" && Served(ProtocolMethods.HistorySync) == 1
                && Served(ProtocolMethods.MessagesPage) == 0, "the first read is one sync");
            Check((await proxy.ResolveMessageAsync(A, "a10")).Id == "a10" && Served(ProtocolMethods.MessagesResolve) == 0, "a resolve from the copy");
            var older = await proxy.GetMessagesAsync(A, first.OldestCursor);
            Check(Ids(older).SequenceEqual(["a1", "a2", "a3", "a4", "a5", "a6", "a7"]) && !older.HasMore && Served(ProtocolMethods.HistoryOlder) == 1, "older from the server's copy");
            Check(Ids(await proxy.GetMessagesAsync(A, first.OldestCursor)).SequenceEqual(Ids(older)) && Served(ProtocolMethods.HistoryOlder) == 1, "older again from the copy, no call");
            var reopened = await proxy.GetMessagesAsync(A);
            Check(reopened.Items.Count == 12 && !reopened.HasMore && Served(ProtocolMethods.HistorySync) == 2 && Served(ProtocolMethods.MessagesPage) == 0,
                "reopening asks only what changed and draws the whole copy");

            // A message's change patches the copy, but leaves it unsettled: a reaction to the same message may still be
            // on its way.
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.Client.HistoryChanged += (_, change) => { if (change.ChatId == A && change.Messages.Any(m => m.Id == "a13")) changed.TrySetResult(); };
            service.Add(A, "a13");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a13"], true));
            await Within(changed.Task);
            Check(proxy.Copies.Find(A, "a13") is null && proxy.Copies.Find(A, "a10") is null, "a change does not settle the event before it");
            service.React(A, "a13", "x");
            service.HoldResolves();
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a13"], false));
            var resolving = proxy.ResolveMessageAsync(A, "a13");
            // Fixed: nothing signals that the resolve has reached the held read.
            await Task.Delay(100);
            service.ReleaseResolves();
            Check((await resolving).Reactions?.Count == 1 && Served(ProtocolMethods.MessagesResolve) == 1, "the second event's resolve asks the server, which waits for its read");
            var settled = await proxy.GetMessagesAsync(A);
            Check(settled.Items[^1].Id == "a13" && proxy.Copies.Find(A, "a13")?.Reactions?.Count == 1, "a sync after both events settles the copy with both");

            // Two reads at once (an open and an event's re-read) share one sync, and neither leaves the copy cut to
            // what changed. After the server has it: read straight after the event, under a full run's load, the read
            // could reach the server first and rightly find 13 (rows 13/13/13).
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.Client.HistoryChanged += (_, change) => { if (change.ChatId == A && change.Messages.Any(m => m.Id == "a14")) arrived.TrySetResult(); };
            service.Add(A, "a14");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a14"], true));
            await Within(arrived.Task);
            var syncs = Served(ProtocolMethods.HistorySync);
            var both = await Task.WhenAll(proxy.GetMessagesAsync(A), proxy.GetMessagesAsync(A), proxy.GetMessagesAsync(A));
            Check(both.All(page => page.Items.Count == 14 && page.Items[^1].Id == "a14" && !page.HasMore) && Served(ProtocolMethods.HistorySync) <= syncs + 2,
                $"reads at once take one copy, whole (rows {string.Join("/", both.Select(page => page.Items.Count))}, syncs {Served(ProtocolMethods.HistorySync) - syncs})");
            Check((await proxy.GetMessagesAsync(A)).Items.Count == 14 && proxy.Copies.Find(A, "a1") is not null, "and it stays whole");
            // Compared with the server's by fingerprint: a copy that followed the server is the same.
            Check(await proxy.Copies.CheckAsync() is { Same: 1, Differ: 0 }, "the PC's copy matches the server's");
            Check(proxy.Copies.Copy(A) is { Messages.Count: 14, MoreOlder: false, Fresh: true }, "and the conversation view draws it whole from it");
            Console.WriteLine("PASS The PC's copy asks what changed on every open, answers a message and older pages itself, and is settled only by a sync after an event");

            // Every message a copy holds removed on the service while older ones remain: it starts again from the
            // newest, rather than serve an empty page that says there is more with nowhere to read on from.
            service.Thread("svc:h", 12);
            var whole = await proxy.GetMessagesAsync("svc:h");
            Check(whole.Items.Count == 5 && whole.HasMore, "the newest five of twelve");
            var gone = whole.Items.Select(m => m.Id).ToArray();
            // The server reads further back for another device (not through this copy), so it holds more than this copy
            // does.
            var oldestHeld = HistoryPosition.Of(whole.Items[0]);
            await wire.Client.CallAsync<HistoryOlderParams, HistoryOlderResult>(ProtocolMethods.HistoryOlder,
                new("svc:h", new DateTimeOffset(oldestHeld.Ticks, TimeSpan.Zero), oldestHeld.SortKey, oldestHeld.Id, 50));
            var emptied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.Client.HistoryChanged += (_, change) => { if (change.ChatId == "svc:h" && change.Removed.Count > 0) emptied.TrySetResult(); };
            foreach (var id in gone) service.Remove("svc:h", id);
            service.Emit(new RealtimeEvent(RealtimeKind.MessageDeleted, "svc:h", gone));
            await Within(emptied.Task);
            var after = await proxy.GetMessagesAsync("svc:h");
            Check(after.Items.Select(m => m.Id).SequenceEqual(["h1", "h2", "h3", "h4", "h5", "h6", "h7"]) && !after.HasMore,
                "a copy emptied by removals read again from the newest: " + string.Join(",", after.Items.Select(m => m.Id)) + " more=" + after.HasMore);

            // A long conversation: older pages from the server's copy into this one until it is full, then from the
            // server as before; no gap, no repeat.
            var newest = await proxy.GetMessagesAsync(B);
            var pages = new List<Page<ChatMessage>> { newest };
            while (pages[^1].HasMore && pages.Count < 40) pages.Add(await proxy.GetMessagesAsync(B, pages[^1].OldestCursor));
            var all = Enumerable.Reverse(pages).SelectMany(p => p.Items).Select(m => m.Id).ToList();
            Check(all.SequenceEqual(Enumerable.Range(1, 120).Select(i => "b" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))) && !pages[^1].HasMore,
                "the whole of it, no gap and no repeat: " + string.Join(",", pages.Select(p => p.Items.Count)));
            var olders = Served(ProtocolMethods.HistoryOlder);
            var paged = Served(ProtocolMethods.MessagesPage);
            Check(olders > 0 && paged > 0, $"older pages into the copy until it was full, then the server's (older={olders} page={paged})");
            var reread = await proxy.GetMessagesAsync(B, newest.OldestCursor);
            var below = all.Take(all.IndexOf(newest.Items[0].Id)).ToList();
            Check(reread.Items.Count > 0 && Ids(reread).SequenceEqual(below.TakeLast(reread.Items.Count)) && Served(ProtocolMethods.HistoryOlder) == olders
                && Served(ProtocolMethods.MessagesPage) == paged, $"an older page the copy holds, read again with no call ({reread.Items.Count} {reread.Items.FirstOrDefault()?.Id}-{reread.Items.LastOrDefault()?.Id} older={Served(ProtocolMethods.HistoryOlder)}/{olders} page={Served(ProtocolMethods.MessagesPage)}/{paged} pages={string.Join(",", pages.Select(p => p.Items.Count))} settled={proxy.Copies.Find(B, "b120") is not null})");

            // A resync, and a service's own reconnect: every copy it may concern asks once more before answering.
            Check(proxy.Copies.Find(A, "a10") is not null, "settled before the resync");
            await wire.Client.SubscribeEventsAsync(999_999, "another");
            await Until(() => (proxy.Copies.Find(A, "a10") is null), "a resync unsettles every copy");
            await proxy.GetMessagesAsync(A);
            Check(proxy.Copies.Find(A, "a10") is not null, "a sync after it settles the copy again");
            service.Emit(new RealtimeEvent(RealtimeKind.Connected, Scope: "svc:"));
            await Until(() => (proxy.Copies.Find(A, "a10") is null), "a service's reconnect unsettles its copies");
            Console.WriteLine("PASS The PC's copy keeps older pages up to its size, and asks again after a resync or a service's reconnect");

            // A conversation the service changed with no event (as Google Voice can): a sync once it is stale reads
            // it again behind the answer, and what that finds reaches the copy as a change and the window as an event.
            var quiet = new Service();
            quiet.Thread(A, 6);
            var (stale, staleProxy) = await RigAsync(quiet, "stale", openRefresh: TimeSpan.FromMilliseconds(200));
            Check((await staleProxy.GetMessagesAsync(A)).Items[^1].Id == "a6", "the quiet conversation's first read");
            var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stale.Client.HistoryChanged += (_, change) => { if (change.Messages.Any(m => m.Id == "a7")) found.TrySetResult(); };
            stale.Client.RealtimeRead += (_, change) => { if (change.Kind == RealtimeKind.MessageChanged && change.Ids?.Contains("a7") == true) told.TrySetResult(); };
            quiet.Add(A, "a7");
            // Fixed: staleness here is real time since the last read.
            await Task.Delay(300);
            await staleProxy.GetMessagesAsync(A);
            await Within(Task.WhenAll(found.Task, told.Task));
            Check((await staleProxy.GetMessagesAsync(A)).Items[^1].Id == "a7", "the message the service had all along");
            Console.WriteLine("PASS A sync of a stale conversation reads it again, and what that finds reaches the copy and the window");

            // A phone catching up syncs every copy it keeps, and after a restart every conversation is stale
            // (measured: 1,700 syncs queued 500 reads of the services, five of them Instagram's): only a few a minute
            // are read again, and never an Instagram conversation.
            var many = new Service();
            string[] stales = ["svc:m", "svc:n", "svc:o", "svc:p", "svc:q", "instagram:z"];
            foreach (var id in stales) many.Thread(id, 3);
            var capped = Make(Path.Combine(folder, "capped"), new Protector(), many, lines, refuse: null, openRefresh: TimeSpan.FromMilliseconds(100), syncRefreshes: 2);
            rigs.Add(capped);
            capped.Start();
            await capped.Opened;
            foreach (var id in stales) await capped.SyncAsync(new(id));
            // Fixed: staleness here is real time since the last read.
            await Task.Delay(250);
            var filled = stales.ToDictionary(id => id, many.ReadsOf);
            foreach (var id in stales) await capped.SyncAsync(new(id));
            await Until(() => (stales.Sum(many.ReadsOf) >= filled.Values.Sum() + 2), "the first stale syncs read again");
            // Fixed: no signal says the syncs asked no more reads.
            await Task.Delay(400);
            Check(stales.Sum(many.ReadsOf) == filled.Values.Sum() + 2 && many.ReadsOf("instagram:z") == filled["instagram:z"],
                "a burst of syncs read every stale conversation again: " + string.Join(",", stales.Select(id => many.ReadsOf(id) - filled[id])));
            Console.WriteLine("PASS Syncs read stale conversations again only a few a minute, and never Instagram's");

            // A message sent through the server to Instagram, which announces only what arrives, is read back into the
            // copy (otherwise a reply sent from the PC is missing from the PC's thread); one to a service that
            // announces its own sends is not read back.
            var sending = new Service();
            sending.Thread("instagram:i", 3);
            sending.Thread("svc:s", 3);
            var sentRig = Make(Path.Combine(folder, "sent"), new Protector(), sending, lines, refuse: null, sentReadBack: TimeSpan.FromMilliseconds(50));
            rigs.Add(sentRig);
            sentRig.Start();
            await sentRig.Opened;
            await sentRig.SyncAsync(new("instagram:i"));
            await sentRig.SyncAsync(new("svc:s"));
            var sent = await sentRig.SendTextAsync("instagram:i", "synthetic");
            await Until(async () => (await sentRig.SyncAsync(new("instagram:i"))).Messages.Any(m => m.Id == sent.PendingMessageId), "the sent message in the copy");
            var otherReads = sending.ReadsOf("svc:s");
            await sentRig.SendTextAsync("svc:s", "synthetic");
            // Fixed: no signal says the send was not read back.
            await Task.Delay(300);
            Check(sending.ReadsOf("svc:s") == otherReads, "a service that announces its own sends is not read back");
            Console.WriteLine("PASS A message sent to Instagram through the host is read back into the copy");

            // With no event feed nothing would say what changed, so a copy answers nothing by itself; its newest reads
            // still sync.
            var (_, unfed) = await RigAsync(quiet, "unfed", subscribe: false);
            Check((await unfed.GetMessagesAsync(A)).Items[^1].Id == "a7" && unfed.Copies.Find(A, "a7") is null && (await unfed.ResolveMessageAsync(A, "a7")).Id == "a7",
                "a copy without a feed leaves a message to the server");

            // A server that keeps no whole history: the first read finds out, and every read after goes to
            // messages.page.
            using var old = ProtocolRig.Start(new ProtocolServices(Chats: service, Sender: service), "0.0-test");
            await old.Client.ConnectAsync();
            var plainProxy = new MessagingProxy(old.Client, new ServerStateCache());
            Check((await plainProxy.GetMessagesAsync(A)).Items.Count > 0 && (await plainProxy.GetMessagesAsync(A)).Items.Count > 0, "pages from a host without a whole history");
            old.Served.Flush();
            Check(old.Served.Count(ProtocolMethods.HistorySync) == 1 && old.Served.Count(ProtocolMethods.MessagesPage) == 2, "asked once, then left alone");
            Console.WriteLine("PASS The PC reads as before from a host that keeps no whole history");
        }
        finally
        {
            foreach (var rig in rigs) try { rig.Dispose(); } catch (Exception) { }
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
        }
    }

    // Two older pages from the same end of the PC's copy each ask the server. When the second's answer extends the copy
    // first and the first's then comes back empty (the server's own copy still reading, as a page it couldn't fill
    // says), the first serves what the copy now holds, not its own empty answer: an empty page that says there is
    // more, over messages already in the copy.
    public static async Task ClientOlderRaceAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-client-race-" + Guid.NewGuid().ToString("N"));
        const string chat = "svc:r";
        var service = new Service();
        service.Thread(chat, 20);
        var history = Make(folder, new Protector(), service, [], refuse: null);
        var rigs = new List<IDisposable>();
        var older = new FirstOlderHeld(history);
        try
        {
            history.Start();
            await history.Opened;
            var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            var wire = ProtocolRig.Start(new ProtocolServices(Chats: history, Sender: history, Peek: history, History: history, WholeHistory: older, Events: events), "0.0-test");
            rigs.AddRange([wire, events, history]);
            await wire.Client.ConnectAsync();
            await wire.Client.SubscribeEventsAsync(null, null);
            var proxy = new MessagingProxy(wire.Client, new ServerStateCache());
            var newest = await proxy.GetMessagesAsync(chat);
            Check(newest.Items.Count == 5 && newest.HasMore, $"the newest five of twenty: {newest.Items.Count}");
            older.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = proxy.GetMessagesAsync(chat, newest.OldestCursor);
            await Within(older.Holding.Task);
            var second = await Within(proxy.GetMessagesAsync(chat, newest.OldestCursor));
            string[] expected = [.. Enumerable.Range(1, 15).Select(i => "r" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))];
            Check(second.Items.Select(m => m.Id).SequenceEqual(expected) && !second.HasMore, $"the second page, from the server's copy into the PC's: {second.Items.Count}");
            older.Hold.SetResult();
            var page = await Within(first);
            Check(page.Items.Select(m => m.Id).SequenceEqual(expected) && !page.HasMore,
                $"the first page, answered empty after the copy was extended: {page.Items.Count} more={page.HasMore}");
        }
        finally
        {
            older.Hold?.TrySetResult();
            foreach (var rig in rigs) try { rig.Dispose(); } catch (Exception) { }
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
        }
        Console.WriteLine("PASS The PC's copy serves an older page whose answer came back empty after another page extended it from what it now holds");
    }

    // The server's whole history, whose first older page waits at Hold while it is set (Holding says it is waiting) and
    // then answers empty, as a page the server's own copy couldn't fill yet does.
    private sealed class FirstOlderHeld(IWholeHistory inner) : IWholeHistory
    {
        public TaskCompletionSource? Hold { get; set; }
        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<HistorySyncResult> SyncAsync(HistorySyncParams request, CancellationToken cancellationToken = default) => inner.SyncAsync(request, cancellationToken);
        public async Task<HistoryOlderResult> OlderAsync(HistoryOlderParams request, CancellationToken cancellationToken = default)
        {
            if (Hold is not { } hold || Interlocked.Exchange(ref held, 1) == 1) return await inner.OlderAsync(request, cancellationToken);
            Holding.TrySetResult();
            await hold.Task;
            return new([], true, false);
        }
        private int held;
        public Task<HistoryChangesResult> ChangesAsync(HistoryChangesParams request, CancellationToken cancellationToken = default) => inner.ChangesAsync(request, cancellationToken);
        public Task<HistoryFeedResult> FeedAsync(HistoryFeedParams request, CancellationToken cancellationToken = default) => inner.FeedAsync(request, cancellationToken);
        public Task<HistoryVerifyResult> VerifyAsync(HistoryVerifyParams request, CancellationToken cancellationToken = default) => inner.VerifyAsync(request, cancellationToken);
        public Task<HistoryMirrorResult> MirrorAsync(HistoryMirrorParams request, CancellationToken cancellationToken = default) => inner.MirrorAsync(request, cancellationToken);
    }

    /// <summary> The list row's last message from the copy (the service's line kept only for a reaction), one ordered
    /// feed of rows and messages with a start-over that pages, rows that leave the list, a client's copy checked by
    /// fingerprint, the mirror check finding a change no event announced, a first message's conversation filled at
    /// once, and the protocol-25 methods refused to a client of 24.
    /// </summary>
    // A walk reads the list's newest pages, paced, and the rest once a day, across restarts: every page of it each half
    // hour would be about 9,600 calls a day to a real Google Voice account. A read that stopped short is not the whole
    // list, so nothing leaves on the strength of it. A Hermes thread (protocol 31) copied whole from the real backend
    // over a fake Hermes: paged back by message id fifty at a time, its notes, repeats' prompts and pictures kept as
    // they are, a reply that fills in read again by its id until it is whole, a refused send's message never left in
    // the copy, and no mirror check, since the thread lives on this server and there is no service's copy to compare it
    // with.
    public static async Task HermesAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-hermes-" + Guid.NewGuid().ToString("N"));
        const string chat = "hermes:mltest";
        var protector = new Protector();
        var store = new MessageLink.App.Services.Hermes.HermesStore(Path.Combine(folder, "hermes"), new HermesChecks.Protector());
        var start = DateTimeOffset.UtcNow.AddDays(-2);
        var seeded = Enumerable.Range(1, 120).Select(n => new MessageLink.App.Services.Hermes.HermesStoredMessage($"{chat}:{n:x16}", start.AddMinutes(n), n % 2 == 1, $"words {n}",
            n % 40 == 0 ? "note" : n % 29 == 0 ? "scheduled" : "message", n % 2 == 1 ? MessageLink.App.Services.Hermes.HermesMessageState.Sent : MessageLink.App.Services.Hermes.HermesMessageState.Done,
            n == 51 ? [new("0123456789abcdef0123456789abcdef", "image/png", 10)] : null)).ToArray();
        await store.SaveSettingsAsync(new("http://hermes.test:8642/", [new("mltest", "key-one")]));
        await store.SaveThreadAsync(new("mltest", "20261101_070000_0a0b0c0d", seeded, ReadUpTo: seeded[^1].At));
        var fake = new HermesChecks.FakeHermes();
        var backend = new MessageLink.App.Services.Hermes.HermesBackend(new HermesChecks.Protector(), store, new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan }, log: _ => { })
        { AcceptWait = TimeSpan.FromSeconds(2), FillEvery = TimeSpan.Zero };
        var lines = new List<string>();
        var history = new ConversationHistory(new HistoryDatabase(Path.Combine(folder, "history.db"), protector), backend, backend, null, null, null, null, line => { lock (lines) lines.Add(line); }, new Facts(_ => true))
        {
            WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, RetryAfter = TimeSpan.FromMilliseconds(200),
        };
        try
        {
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(backend));
            history.Attach(events);
            events.Start();

            // Paged back to the start through the copy, which reads the backend's pages (cursors are message ids) and
            // keeps them.
            var ids = new List<string>();
            string? cursor = null;
            for (var pages = 0; pages < 10; pages++)
            {
                var page = await history.GetMessagesAsync(chat, cursor);
                ids.InsertRange(0, page.Items.Select(m => m.Id));
                if (!page.HasMore) break;
                cursor = page.OldestCursor;
            }
            Check(ids.SequenceEqual(seeded.Select(m => m.Id)), $"the whole thread once, in order: {ids.Count}");
            var whole = await history.SyncAsync(new(chat, Limit: WholeHistoryLimits.MaxPage));
            Check(whole.Reset && whole.Complete && whole.Messages.Count == 120, $"the copy holds it whole: reset={whole.Reset} complete={whole.Complete} count={whole.Messages.Count} older={whole.MoreOlder}");
            var types = whole.Messages.ToDictionary(m => m.Id, m => m.Type);
            Check(types[$"{chat}:{40:x16}"] == "system" && types[$"{chat}:{29:x16}"] == "scheduled" && types[$"{chat}:{51:x16}"] == "img"
                && whole.Messages.Single(m => m.Id == $"{chat}:{51:x16}").Attachments.Single().Id == "hermes-media:0123456789abcdef0123456789abcdef", "notes, prompts and pictures as they are");

            // What a connected client hears from here on (a thread must move to the top after a reply).
            var heard = new System.Collections.Concurrent.ConcurrentQueue<EventItem>();
            using var feed = events.Subscribe();
            using var listening = new CancellationTokenSource();
            var reading = Task.Run(async () =>
            {
                try { while (await feed.ReadAsync(listening.Token) is { } item) heard.Enqueue(item); }
                catch (OperationCanceledException) { }
            });
            ChatSummary? HeardRow(string id) => heard.LastOrDefault(item => item.Row?.ChatId == id)?.Row?.Row;

            // A reply fills in: the copy follows it by its id, first half done, then whole.
            fake.HoldBeforeEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sent = await backend.SendTextAsync(chat, "A new question");
            ChatMessage? reply = null;
            await Until(async () => (reply = (await history.SyncAsync(new(chat, whole.Revision))).Messages.LastOrDefault(m => !m.IsOutgoing)) is { Text: "Hello" }, "the reply half done in the copy");
            fake.HoldBeforeEnd.SetResult();
            await Until(async () => (await history.SyncAsync(new(chat))).Messages.SingleOrDefault(m => m.Id == reply!.Id) is { Text: "Hello there" }, "the reply whole in the copy");
            Check((await history.SyncAsync(new(chat))).Messages.Any(m => m.Id == sent.PendingMessageId && m.IsOutgoing && m.Text == "A new question"), "the question in the copy");
            // The row moves to the reply for a connected client (its row event; the apps also read the row again on the
            // realtime event) and for one that joins later.
            await Until(() => (HeardRow(chat) is { Preview.Text: "Hello there" } moved && moved.LastActivity == reply!.Timestamp), "the row heard with the whole reply");
            Check(heard.Any(item => item.Event is { Kind: RealtimeKind.ChatChanged } change && change.Ids?.Contains(chat) == true), "the row's change heard");
            Check((await history.GetChatAsync(chat)) is { Preview.Text: "Hello there" } read && read.LastActivity == reply!.Timestamp && read.LastActivity > seeded[^1].At,
                "a read of the row after the event says the reply");
            Check((await history.GetChatsAsync()).Items.Single(row => row.Id == chat) is { Preview.Text: "Hello there" } listedRow && listedRow.LastActivity == reply!.Timestamp,
                "a client joining later lists it at the reply");

            // A profile added now comes to the top: its first answer's line gives the row an activity, heard by every
            // client, once.
            await backend.ConfigureAsync("http://hermes.test:8642/", [new("mltest", null), new("default", "key-default")]);
            await Until(() => (HeardRow("hermes:default") is { LastActivity: not null, Preview.Text: MessageLink.App.Services.Hermes.HermesBackend.Greeting }),
                "the new profile's row heard with an activity");
            Check((await history.GetChatsAsync()).Items.Single(row => row.Id == "hermes:default").LastActivity is { } added && added > reply!.Timestamp,
                "a client joining later lists the new profile first");
            listening.Cancel();
            await reading;

            // Starting over is a line of ours; a refused send's message is taken out, and the thread says why.
            await backend.NewConversationAsync(chat);
            await Until(async () => (await history.SyncAsync(new(chat))).Messages.LastOrDefault() is { Type: "system", Text: "New conversation" }, "the new conversation's line");
            fake.Keys["mltest"] = "another-key";
            try { await backend.SendTextAsync(chat, "Refused one"); Check(false, "a refused key sent"); } catch (SendException) { }
            await Until(async () => (await history.SyncAsync(new(chat))).Messages.LastOrDefault() is { Type: "system" } note && note.Text!.Contains("rejected", StringComparison.Ordinal), "the refusal's line");
            var copy = (await history.SyncAsync(new(chat, Limit: WholeHistoryLimits.MaxPage))).Messages;
            var thread = new List<string>();
            cursor = null;
            for (var pages = 0; pages < 10; pages++)
            {
                var page = await backend.GetMessagesAsync(chat, cursor);
                thread.InsertRange(0, page.Items.Select(m => m.Id));
                if (!page.HasMore) break;
                cursor = page.OldestCursor;
            }
            // The 120, the question and its answer, the new conversation's line and the refusal's.
            Check(copy.All(m => m.Text != "Refused one") && copy.Count == 124 && copy.Select(m => m.Id).SequenceEqual(thread),
                $"the copy matches the thread, the refused message not in it: {copy.Count}");

            // Hermes has no service-side copy: a mirror check leaves it out rather than counting it.
            var mirror = await history.MirrorAsync(new(Start: true));
            Check(!mirror.Running && mirror.Reports.All(report => report.Service != "hermes"), "no mirror check of Hermes");
            Check(lines.All(line => !line.Contains("history mirror started", StringComparison.Ordinal) || !line.Contains("hermes", StringComparison.Ordinal)), "no mirror round for Hermes");
            Console.WriteLine("PASS Whole history copies a Hermes thread whole by its message-id pages, keeps its notes, prompts and pictures, follows a reply as it fills in, never keeps a refused send, and leaves it out of the mirror check");
        }
        finally
        {
            history.Dispose();
            await backend.CloseAsync();
            backend.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    // An older page asked while a whole read of the conversation holds it (any arrival starts one for a conversation
    // kept on this server) waits for it, then serves what it wrote. Answering from what it read before waiting would
    // give nothing older, and no more, so a client would take the thread to start fifty messages back. The whole read's
    // older page from Hermes is held here until the client's page is waiting behind it.
    public static async Task HermesOlderDuringWholeReadAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-hermes-older-" + Guid.NewGuid().ToString("N"));
        const string chat = "hermes:mltest";
        var hermes = Path.Combine(folder, "hermes");
        var store = new MessageLink.App.Services.Hermes.HermesStore(hermes, new HermesChecks.Protector());
        var start = DateTimeOffset.UtcNow.AddDays(-2);
        var seeded = Enumerable.Range(1, 120).Select(n => new MessageLink.App.Services.Hermes.HermesStoredMessage($"{chat}:{n:x16}", start.AddMinutes(n), n % 2 == 1, $"words {n}"))
            .ToArray();
        await store.SaveSettingsAsync(new("http://hermes.test:8642/", [new("mltest", "key-one")]));
        await store.SaveThreadAsync(new("mltest", "20261101_070000_0a0b0c0d", seeded, ReadUpTo: seeded[^1].At));
        var backend = new MessageLink.App.Services.Hermes.HermesBackend(new HermesChecks.Protector(), store, new HttpClient(new HermesChecks.FakeHermes()) { Timeout = Timeout.InfiniteTimeSpan },
            log: _ => { });
        var reader = new HeldReader(backend);
        var history = new ConversationHistory(new HistoryDatabase(Path.Combine(folder, "history.db"), new Protector()), reader, backend, null, null, null, null, _ => { }, new Facts(_ => true))
        {
            WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, SentReadBack = TimeSpan.Zero,
        };
        try
        {
            history.Start();
            await history.Opened;
            var newest = await history.GetMessagesAsync(chat);
            Check(newest.Items.Count == 50 && newest.HasMore && newest.OldestCursor is not null, "the newest page, from the copy filled on opening");
            reader.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // As a first message's read-back does: the conversation read again, whole, as it is kept on this server.
            history.Started(chat);
            await Within(reader.Holding.Task);
            var older = history.GetMessagesAsync(chat, newest.OldestCursor);
            // The page reads what is held (nothing older yet), then waits for the conversation behind the whole read.
            // Fixed: nothing signals that the page is waiting behind the whole read.
            await Task.Delay(100);
            Check(!older.IsCompleted, "the older page did not wait for the whole read");
            reader.Hold.SetResult();
            var page = await Within(older);
            Check(page.Items.Select(m => m.Id).SequenceEqual(seeded[20..70].Select(m => m.Id)) && page.HasMore, $"the older page after the whole read: {page.Items.Count} more={page.HasMore}");
        }
        finally
        {
            reader.Hold?.TrySetResult();
            history.Dispose();
            await backend.CloseAsync();
            backend.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Whole history serves an older page of a Hermes thread asked while a whole read holds it from what that read wrote, not from what it held before waiting");
    }

    /// <summary> A conversation its service keeps saying it doesn't have is forgotten once the refusal ledger's rule
    /// holds, exactly as one the service deleted: its row leaves the feed, the server's copy goes, and every client is
    /// told with the deletion event a service sends.
    /// </summary>
    public static async Task RefusedForgetAsync()
    {
        const string Refused = "svc:r", Deleted = "svc:d";
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-refused-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        service.Thread(Refused, 4);
        service.Thread(Deleted, 4);
        var clock = new DayClock();
        var lines = new List<string>();
        var db = new HistoryDatabase(Path.Combine(folder, "history.db"), new Protector());
        var history = new ConversationHistory(db, service, service, null, null, service, service, line => { lock (lines) lines.Add(line); }, new Facts(_ => true))
        {
            WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, Clock = clock,
        };
        try
        {
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            var start = (await history.FeedAsync(new())).Revision;
            await history.SyncAsync(new(Refused));
            await history.SyncAsync(new(Deleted));
            await Until(async () => (await history.FeedAsync(new(start))).Rows.Select(row => row.Id).Order().SequenceEqual([Deleted, Refused]), "both rows in the feed");
            using var feed = events.Subscribe();

            // The one the service deleted, for comparison.
            service.Emit(new RealtimeEvent(RealtimeKind.ChatDeleted, Deleted, [Deleted]));
            await Until(async () => (await history.FeedAsync(new(start))).RemovedRows.Contains(Deleted), "the deleted conversation's row leaves");

            // Refused on four days and then on the fifteenth: forgotten, and not before.
            service.Refused.Add(Refused);
            foreach (var day in new[] { 0, 1, 2, 3, 14 })
            {
                clock.Day = day;
                try { await history.GetChatAsync(Refused); throw new Exception("The refused conversation was answered."); }
                catch (NoSuchChatException) { }
                await Within(history.RefusalsCounted);
                if (day < 14) Check(await db.CountAsync(Refused) > 0, $"forgotten before the rule held, day {day}");
            }
            await Until(async () => (await history.FeedAsync(new(start))).RemovedRows.Contains(Refused), "the refused conversation's row leaves");
            await UntilRealtimeAsync(feed, change => change is { Kind: RealtimeKind.ChatDeleted, ChatId: Refused } && change.Ids?.SingleOrDefault() == Refused,
                "the deletion event for the refused conversation");
            foreach (var chat in new[] { Refused, Deleted })
            {
                Check(await db.CountAsync(chat) == 0, $"{chat}: the server's copy is deleted");
                BackendFailure? held = null;
                try { await history.SyncAsync(new(chat, HeldOnly: true)); }
                catch (BackendException failure) { held = failure.Failure; }
                Check(held == BackendFailure.NotReady, $"{chat}: a held sync finds no copy: {held}");
            }
            Check(lines.Count(line => line == $"history forget refused chat={ConversationHistory.Tag(Refused)} days=5 first=2026-12-02") == 1,
                "one fixed line: " + string.Join(" | ", lines.Where(line => line.Contains("refused", StringComparison.Ordinal))));
        }
        finally
        {
            history.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS A conversation its service keeps saying it doesn't have is forgotten as a deleted one is: row, copy and the deletion event");
    }

    /// <summary>
    /// A conversation whose page reads the service refuses (Google Messages looks the conversation up before each page)
    /// is forgotten through a reconnect's catch-up alone, which reads only pages.
    /// </summary>
    public static async Task RefusedCatchUpAsync()
    {
        const string Refused = "svc:r";
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-refused-catchup-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        service.Thread(Refused, 4);
        var clock = new DayClock();
        var lines = new List<string>();
        var db = new HistoryDatabase(Path.Combine(folder, "history.db"), new Protector());
        // Retries an hour on, so each day's refusal is that day's catch-up and nothing left from the day before.
        var history = new ConversationHistory(db, service, service, null, null, service, service, line => { lock (lines) lines.Add(line); }, new Facts(_ => true))
        {
            WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, RetryAfter = TimeSpan.FromHours(1), Clock = clock,
        };
        int Failed() { lock (lines) return lines.Count(line => line.StartsWith($"history work failed chat={ConversationHistory.Tag(Refused)} work=CatchUp ", StringComparison.Ordinal)); }
        try
        {
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            await history.SyncAsync(new(Refused));
            service.Refused.Add(Refused);
            foreach (var day in new[] { 0, 1, 2, 3, 14 })
            {
                clock.Day = day;
                var before = Failed();
                service.Emit(new RealtimeEvent(RealtimeKind.Connected, Scope: "svc:"));
                // The walker's line comes after the ledger saw the refusal.
                await Until(() => Failed() > before, $"the catch-up's refused read on day {day}");
                await Within(history.RefusalsCounted);
                if (day < 14) Check(await db.CountAsync(Refused) > 0, $"forgotten before the rule held, day {day}");
            }
            await Until(async () => await db.CountAsync(Refused) == 0, "the refused conversation's copy is deleted");
            Check(lines.Count(line => line == $"history forget refused chat={ConversationHistory.Tag(Refused)} days=5 first=2026-12-02") == 1,
                "one fixed line: " + string.Join(" | ", lines.Where(line => line.Contains("refused", StringComparison.Ordinal))));
        }
        finally
        {
            history.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS A conversation whose page reads its service refuses is forgotten through a reconnect's catch-up alone");
    }

    /// <summary>
    /// A deleted conversation's row read before the deletion and landing after it stays out of the server's store and
    /// is never announced, and the forget itself is announced: a row a client's read takes from the service while the
    /// deletion goes through, and one the row pass is reading for an event when the deletion comes.
    /// </summary>
    public static async Task RowReadBeforeDeletionAsync()
    {
        foreach (var path in new[] { "client", "pass" })
        {
            const string Chat = "svc:x";
            var folder = Path.Combine(Path.GetTempPath(), "messages-history-deleted-row-" + Guid.NewGuid().ToString("N"));
            var service = new Service();
            service.Thread(Chat, 4);
            var reader = new HeldRowReader(service);
            var db = new HistoryDatabase(Path.Combine(folder, "history.db"), new Protector());
            var history = new ConversationHistory(db, reader, service, null, null, service, service, _ => { }, new Facts(_ => true))
            {
                WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero,
            };
            try
            {
                history.Start();
                await history.Opened;
                using var events = new EventLog(history.Over(service));
                history.Attach(events);
                events.Start();
                var start = (await history.FeedAsync(new())).Revision;
                await history.SyncAsync(new(Chat));
                await Until(async () => (await history.FeedAsync(new(start))).Rows.Any(row => row.Id == Chat), $"{path}: the row in the feed");
                using var feed = events.Subscribe();

                reader.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Task? asked = null;
                if (path == "client") asked = history.GetChatAsync(Chat);
                else
                {
                    // A message deleted, so the row the pass reads differs from the one stored; the only row read it
                    // asks for is the pass's.
                    service.Remove(Chat, "x4");
                    service.Emit(new RealtimeEvent(RealtimeKind.MessageDeleted, Chat, ["x4"]));
                }
                await Within(reader.Holding.Task, $"{path}: the row read held");
                service.Emit(new RealtimeEvent(RealtimeKind.ChatDeleted, Chat, [Chat]));
                // The history drops the conversation as it takes the event, before the event goes on. Every item is kept:
                // the forget's own row event can come before the deletion event.
                var seen = new List<EventItem>();
                while (await Within(feed.ReadAsync(), $"{path}: the deletion event") is { } item)
                {
                    seen.Add(item);
                    if (item.Event?.Kind == RealtimeKind.ChatDeleted) break;
                }
                var deletedAt = seen.Count;
                // The client's read waits on nothing, so its deletion finishes first; the pass holds the rows' gate, so
                // the deletion's forget waits behind it.
                if (path == "client") await Until(async () => (await history.FeedAsync(new(start))).RemovedRows.Contains(Chat), "client: the deleted row leaves");
                reader.Hold.SetResult();
                if (asked is not null) await Within(asked);
                if (path == "pass") await Until(async () => (await history.FeedAsync(new(start))).RemovedRows.Contains(Chat), "pass: the deleted row leaves");
                // Fixed: nothing signals that no row pass will store the row late.
                await Task.Delay(400);
                var after = await history.FeedAsync(new(start));
                Check(!after.Rows.Any(row => row.Id == Chat) && after.RemovedRows.Contains(Chat), $"{path}: the store holds the deleted row: rows={after.Rows.Count}");
                using (var drained = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
                {
                    try { while (await feed.ReadAsync(drained.Token) is { } item) seen.Add(item); }
                    catch (OperationCanceledException) { }
                }
                var rows = seen.Select((item, at) => (item.Row, After: at >= deletedAt)).Where(item => item.Row?.ChatId == Chat).ToArray();
                Check(rows.Count(item => item.Row!.Row is null) == 1 && !rows.Any(item => item.After && item.Row!.Row is not null),
                    $"{path}: rows announced around the deletion: {string.Join(",", rows.Select(item => (item.After ? "after:" : "before:") + (item.Row!.Row is null ? "gone" : "row")))}");
            }
            finally
            {
                reader.Hold?.TrySetResult();
                history.Dispose();
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(folder, true); } catch (IOException) { }
            }
        }
        Console.WriteLine("PASS A deleted conversation's row read before the deletion and landing after it is neither kept nor announced, and the deletion is announced");
    }

    /// <summary>
    /// A row the pass has read, waiting while the pass reads another's, is not stored or announced once its
    /// conversation is deleted meanwhile.
    /// </summary>
    public static async Task RowWaitingInPassAsync()
    {
        string[] chats = ["svc:a", "svc:b"];
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-pass-row-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        foreach (var chat in chats) service.Thread(chat, 4);
        var reader = new HeldRowReader(service);
        var history = new ConversationHistory(new HistoryDatabase(Path.Combine(folder, "history.db"), new Protector()), reader, service, null, null, service, service, _ => { },
            new Facts(_ => true))
        {
            WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero,
        };
        try
        {
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            var start = (await history.FeedAsync(new())).Revision;
            foreach (var chat in chats) await history.SyncAsync(new(chat));
            await Until(async () => (await history.FeedAsync(new(start))).Rows.Count(row => chats.Contains(row.Id)) == 2, "both rows in the feed");
            using var feed = events.Subscribe();
            // One pass builds both rows again, each read from the service, each changed; the second read waits.
            reader.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            reader.HoldAfter = 1;
            foreach (var chat in chats)
            {
                var last = chat[^1] + "4";
                service.Remove(chat, last);
                service.Emit(new RealtimeEvent(RealtimeKind.MessageDeleted, chat, [last]));
            }
            await Within(reader.Holding.Task, "the second row read held");
            var deleted = reader.FirstRead!;
            service.Emit(new RealtimeEvent(RealtimeKind.ChatDeleted, deleted, [deleted]));
            var seen = new List<EventItem>();
            while (await Within(feed.ReadAsync(), "the deletion event") is { } item)
            {
                seen.Add(item);
                if (item.Event?.Kind == RealtimeKind.ChatDeleted) break;
            }
            var deletedAt = seen.Count;
            reader.Hold.SetResult();
            await Until(async () => (await history.FeedAsync(new(start))).RemovedRows.Contains(deleted), "the deleted row leaves");
            // Fixed: nothing signals that no row pass will store the row late.
            await Task.Delay(400);
            using (var drained = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
            {
                try { while (await feed.ReadAsync(drained.Token) is { } item) seen.Add(item); }
                catch (OperationCanceledException) { }
            }
            var rows = seen.Select((item, at) => (item.Row, After: at >= deletedAt)).Where(item => item.Row?.ChatId == deleted).ToArray();
            Check(rows.Count(item => item.Row!.Row is null) == 1 && !rows.Any(item => item.After && item.Row!.Row is not null),
                $"rows announced around the deletion: {string.Join(",", rows.Select(item => (item.After ? "after:" : "before:") + (item.Row!.Row is null ? "gone" : "row")))}");
            var after = await history.FeedAsync(new(start));
            Check(!after.Rows.Any(row => row.Id == deleted) && after.Rows.Any(row => row.Id != deleted && chats.Contains(row.Id)), "the deleted row is held, or the other is not");
        }
        finally
        {
            reader.Hold?.TrySetResult();
            history.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS A row a pass has read, waiting on another's read when its conversation is deleted, is neither kept nor announced");
    }

    // The service's reader, whose row reads wait at Hold while it is set (Holding says one is waiting), after the first
    // HoldAfter reads pass (FirstRead names the first).
    private sealed class HeldRowReader(IChatReader inner) : IChatReader
    {
        public TaskCompletionSource? Hold { get; set; }
        public int HoldAfter { get; set; }
        public string? FirstRead { get; private set; }
        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => inner.GetChatsAsync(olderThan, cancellationToken);
        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            if (Hold is not null && HoldAfter > 0)
            {
                HoldAfter--;
                FirstRead ??= chatId;
            }
            else if (Hold is { } hold)
            {
                Holding.TrySetResult();
                await hold.Task;
            }
            return await inner.GetChatAsync(chatId, cancellationToken);
        }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
    }

    // Noon UTC on 2026-12-02, plus whole days.
    private sealed class DayClock : TimeProvider
    {
        public int Day;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero).AddDays(Day);
    }

    // An older page waiting behind a read of its conversation while the conversation is forgotten (deleted on the
    // service, its account signed out) serves nothing held, and doesn't call it whole: not the rows it read before
    // waiting, which the forget has just deleted; and behind a whole read that finished the conversation, an export's
    // page must not say it is whole from the forgotten state, or the export takes what it has for all of it. The read
    // holding the conversation is a refresh of its newest page, held here: one page for a plain conversation, the whole
    // of one kept on this server.
    public static async Task OlderWhileForgottenAsync()
    {
        foreach (var chat in new[] { "svc:f", "hermes:f" })
        {
            var folder = Path.Combine(Path.GetTempPath(), "messages-history-forgotten-" + Guid.NewGuid().ToString("N"));
            var service = new Service { PageSize = 5 };
            service.Thread(chat, 30);
            var reader = new HeldReader(service) { Newest = true };
            var history = new ConversationHistory(new HistoryDatabase(Path.Combine(folder, "history.db"), new Protector()), reader, service, null, null, service, service, _ => { },
                new Facts(_ => true))
            {
                WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, SentReadBack = TimeSpan.Zero,
            };
            try
            {
                history.Start();
                await history.Opened;
                using var events = new EventLog(history.Over(service));
                history.Attach(events);
                events.Start();
                var newest = await history.GetMessagesAsync(chat);
                Check(newest.Items.Count == 5 && newest.HasMore, $"{chat}: the newest page, from the copy filled on opening: {newest.Items.Count}");
                reader.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
                history.Started(chat);
                await Within(reader.Holding.Task);
                using var feed = events.Subscribe();
                service.Emit(new RealtimeEvent(RealtimeKind.ChatDeleted, chat, [chat]));
                // The history takes the event before it goes on, starting its forget, which queues for the conversation
                // behind the refresh; the page reads the four messages held below the newest page's newest, and queues
                // behind both.
                while ((await NextRealtimeAsync(feed)).Kind != RealtimeKind.ChatDeleted) { }
                // Fixed: the forget starts on the history's own task, with no signal that it has queued.
                await Task.Delay(200);
                var at = HistoryPosition.Of(newest.Items[^1]);
                var older = history.OlderAsync(new(chat, new DateTimeOffset(at.Ticks, TimeSpan.Zero), at.SortKey, at.Id, 50));
                // Fixed: nothing signals that the page is waiting behind the conversation.
                await Task.Delay(100);
                Check(!older.IsCompleted, $"{chat}: the older page did not wait for the conversation");
                reader.Hold.SetResult();
                var page = await Within(older);
                Check(page.Messages.Count == 0 && !page.More && !page.Complete,
                    $"{chat}: a page of a conversation forgotten while it waited: {page.Messages.Count} more={page.More} complete={page.Complete}");
            }
            finally
            {
                reader.Hold?.TrySetResult();
                history.Dispose();
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(folder, true); } catch (IOException) { }
            }
        }
        Console.WriteLine("PASS Whole history serves nothing of a conversation forgotten while an older page of it waited, and doesn't call it whole");
    }

    // The service's reader, whose older pages (or, with Newest, newest pages) wait at Hold while it is set (Holding
    // says one is waiting).
    private sealed class HeldReader(IChatReader inner) : IChatReader
    {
        public TaskCompletionSource? Hold { get; set; }
        public bool Newest { get; init; }
        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => inner.GetChatsAsync(olderThan, cancellationToken);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => inner.GetChatAsync(chatId, cancellationToken);
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            if ((olderThan is null) == Newest && Hold is { } hold)
            {
                Holding.TrySetResult();
                await hold.Task;
            }
            return await inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
        }
    }

    // A Hermes change saved in its thread whose event never reached the history (the server stopped between the two) is
    // in the copy after the next start's walk, however far back its message is, with nobody opening the conversation:
    // one kept on this server is read whole while it is suspect, as every conversation is after a start.
    public static async Task HermesMissedChangeAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-hermes-missed-" + Guid.NewGuid().ToString("N"));
        const string chat = "hermes:mltest";
        var pictureMessage = $"{chat}:{3:x16}";
        // One key for the history across both runs, as a server's own.
        var protector = new Protector();
        var hermes = Path.Combine(folder, "hermes");
        var store = new MessageLink.App.Services.Hermes.HermesStore(hermes, new HermesChecks.Protector());
        var start = DateTimeOffset.UtcNow.AddDays(-2);
        var seeded = Enumerable.Range(1, 120).Select(n => new MessageLink.App.Services.Hermes.HermesStoredMessage($"{chat}:{n:x16}", start.AddMinutes(n), n % 2 == 1, $"words {n}",
            Files: n == 3 ? [new("0123456789abcdef0123456789abcdef", "image/png", 10, Name: "p.png")] : null)).ToArray();
        await store.SaveSettingsAsync(new("http://hermes.test:8642/", [new("mltest", "key-one")]));
        await store.SaveThreadAsync(new("mltest", "20261101_070000_0a0b0c0d", seeded, ReadUpTo: seeded[^1].At));
        // One run of the server over the same folder: its Hermes and its history.
        async Task Running(TimeSpan walkDelay, Func<ConversationHistory, Task> work)
        {
            var backend = new MessageLink.App.Services.Hermes.HermesBackend(new HermesChecks.Protector(), new MessageLink.App.Services.Hermes.HermesStore(hermes, new HermesChecks.Protector()),
                new HttpClient(new HermesChecks.FakeHermes()) { Timeout = Timeout.InfiniteTimeSpan }, log: _ => { });
            var history = new ConversationHistory(new HistoryDatabase(Path.Combine(folder, "history.db"), protector), backend, backend, null, null, null, null, _ => { }, new Facts(_ => true))
            {
                WalkDelay = walkDelay, Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, RetryAfter = TimeSpan.FromMilliseconds(200),
            };
            try
            {
                history.Start();
                await history.Opened;
                using var events = new EventLog(history.Over(backend));
                history.Attach(events);
                events.Start();
                await work(history);
            }
            finally
            {
                history.Dispose();
                await backend.CloseAsync();
                backend.Dispose();
                SqliteConnection.ClearAllPools();
            }
        }
        // A held sync reads nothing from the thread: what it answers is the copy alone.
        static async Task<ChatMessage?> Held(ConversationHistory history, string id) =>
            (await history.SyncAsync(new(chat, Limit: WholeHistoryLimits.MaxPage, HeldOnly: true))).Messages.FirstOrDefault(m => m.Id == id);
        try
        {
            await Running(TimeSpan.FromHours(1), async history =>
            {
                string? cursor = null;
                do
                {
                    var page = await history.GetMessagesAsync(chat, cursor);
                    cursor = page.HasMore ? page.OldestCursor : null;
                }
                while (cursor is not null);
                var whole = await history.SyncAsync(new(chat, Limit: WholeHistoryLimits.MaxPage));
                var picture = whole.Messages.FirstOrDefault(m => m.Id == pictureMessage)?.Attachments.SingleOrDefault();
                Check(whole is { Complete: true, Messages.Count: 120 } && picture is { Type: "img" } && picture.Availability != AttachmentAvailability.Deleted,
                    $"held whole, the picture in it: complete={whole.Complete} count={whole.Messages.Count}");
            });
            // Deleted on the server's page and saved in the thread; its event went with the server.
            var thread = (await store.ReadThreadAsync("mltest"))!;
            await store.SaveThreadAsync(thread with
            {
                Messages = [.. thread.Messages.Select(m => m.Id != pictureMessage ? m : m with { Files = [m.Files![0] with { Deleted = DateTimeOffset.UtcNow }] })],
            });
            await Running(TimeSpan.Zero, async history =>
                await Until(async () => (await Held(history, pictureMessage))?.Attachments.SingleOrDefault()?.Availability == AttachmentAvailability.Deleted,
                    "the deletion in the copy after the start's walk"));
            Console.WriteLine("PASS Whole history takes a Hermes change whose event was lost with the server at the next start's walk, however old its message");
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    public static async Task ListPacingAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-pacing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var service = new Service { ListPageSize = 1 };
            foreach (var chat in new[] { "svc:a", "svc:b", "svc:c", "svc:d", "svc:e" }) service.Thread(chat, 1);
            var lines = new List<string>();
            var protector = new Protector();
            ConversationHistory Walker() => new(new HistoryDatabase(Path.Combine(folder, "history.db"), protector), service, service, null, null, service, service, line => { lock (lines) lines.Add(line); }, new Facts(_ => true))
            {
                // As a real server starts: the list is read for the rows well before the first walk, whose wait is here
                // too.
                WalkDelay = TimeSpan.FromMilliseconds(600), WalkEvery = TimeSpan.FromMilliseconds(100), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero,
                ListPages = 2, DeepListPages = 4, DeepListEvery = TimeSpan.FromHours(24), ListPagePace = TimeSpan.Zero, MirrorPerService = 0,
            };
            string[] Rows() { lock (lines) return lines.Where(line => line.StartsWith("history rows listed=", StringComparison.Ordinal)).ToArray(); }
            using (var first = Walker())
            {
                // A service down for the first deep read: not noted as done, and read deep again rather than a day
                // later. Nor is a client's first read told a list is ready on it alone.
                service.ListUnavailable = true;
                first.Start();
                await Until(() => (Rows().Length >= 2), "two reads with the service down");
                Check(Rows().All(line => line.Contains(" deep=1", StringComparison.Ordinal)), "a read no service answered counted as the day's: " + string.Join("|", Rows()));
                lock (lines) lines.Clear();
                service.ListUnavailable = false;
                await Until(() => (Rows().Length >= 3), "three walks of the list");
                var said = Rows();
                Check(said[0].Contains(" pages=4 deep=1", StringComparison.Ordinal) && said[0].Contains("listed=4", StringComparison.Ordinal), "the first walk reads deep: " + said[0]);
                Check(said[1].Contains(" pages=2 deep=0", StringComparison.Ordinal) && said[2].Contains(" pages=2 deep=0", StringComparison.Ordinal), "a later walk reads only the newest: " + said[1]);
                Check(said.All(line => line.Contains(" whole=0", StringComparison.Ordinal) && line.Contains(" gone=0", StringComparison.Ordinal)), "a short read counted as the whole list: " + said[1]);
            }
            // A new server: the phone's first read finds every row the deep read could reach, as it is told of no more
            // later.
            var fresh = Path.Combine(folder, "fresh");
            Directory.CreateDirectory(fresh);
            using (var joined = new ConversationHistory(new HistoryDatabase(Path.Combine(fresh, "history.db"), protector), service, service, null, null, service, service, _ => { }, new Facts(_ => true))
            {
                WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, ListPages = 2, DeepListPages = 4, ListPagePace = TimeSpan.FromMilliseconds(50), MirrorPerService = 0,
            })
            {
                joined.Start();
                var start = await joined.FeedAsync(new());
                Check(start.Reset && start.Rows.Count == 4, $"a first read found {start.Rows.Count} rows of the 4 a deep read reaches");
            }
            lock (lines) lines.Clear();
            using (var again = Walker())
            {
                again.Start();
                await Until(() => (Rows().Length >= 1), "a walk after a restart");
                Check(Rows()[0].Contains(" pages=2 deep=0", StringComparison.Ordinal), "a restart read deep again: " + Rows()[0]);
            }
            Console.WriteLine("PASS A walk reads the list's newest pages, the rest once a day across restarts, and a read that stopped short drops nothing");
        }
        finally { try { Directory.Delete(folder, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { } }
    }

    // Voice and Instagram say nothing when a conversation is deleted elsewhere, so its row would stay on every device:
    // their lists are read newest first, and a row newer than the oldest a read returned of its list, missed by reads
    // far enough apart, leaves. One older than that, Messenger's (whose deletions come as events), and an Instagram
    // spam row while the read returned none of spam (its folder failed to load) stay; one the service lists again comes
    // back.
    public static async Task StaleRowsAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-stale-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        const string voice = "gvoice:0123456789abcdef:";
        string[] made = [voice + "v1", "messenger:m1", "instagram:i1", voice + "v2", voice + "v3", "instagram:s1", "instagram:i2", "messenger:m2", voice + "v4"];
        var service = new Service { ListPageSize = 2, NewestFirst = true };
        service.Spam.Add("instagram:s1");
        foreach (var chat in made) service.Thread(chat, 1);
        var lines = new List<(long At, string Line)>();
        (long At, string Line)[] Rows() { lock (lines) return [.. lines.Where(line => line.Line.StartsWith("history rows listed=", StringComparison.Ordinal))]; }
        try
        {
            using var history = new ConversationHistory(new HistoryDatabase(Path.Combine(folder, "history.db"), new Protector()), service, service, null, null, service, service,
                line => { lock (lines) lines.Add((Environment.TickCount64, line)); }, new Facts(_ => true))
            {
                WalkDelay = TimeSpan.FromMilliseconds(300), WalkEvery = TimeSpan.FromMilliseconds(100), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero,
                ListPages = 2, DeepListPages = 10, ListPagePace = TimeSpan.Zero, MirrorPerService = 0, StaleRowAfter = TimeSpan.FromMilliseconds(600),
            };
            history.Start();
            // The first walk reads deep, so every row is held; the routine reads after it take the newest four.
            await Until(() => (Rows().Any(line => line.Line.Contains(" deep=1", StringComparison.Ordinal))), "the first deep read");
            var start = await history.FeedAsync(new());
            Check(start.Rows.Select(row => row.Id).Order(StringComparer.Ordinal).SequenceEqual(made.Order(StringComparer.Ordinal)), "every row held: " + string.Join(",", start.Rows.Select(row => row.Id)));
            lock (lines) lines.Clear();
            // Gone elsewhere, no event: the newest of Voice's and of Instagram's inbox, the oldest of Voice's (below
            // the oldest a routine read now reaches), one of Messenger's, and the spam row (as a spam folder that
            // failed to load leaves it out).
            foreach (var chat in new[] { voice + "v4", "instagram:i2", voice + "v1", "messenger:m2", "instagram:s1" }) service.Drop(chat);
            async Task<string[]> Removed() => [.. (await history.FeedAsync(new(start.Revision))).RemovedRows.Order(StringComparer.Ordinal)];
            await Until(async () => (await Removed()).Length >= 2 && Rows().Any(line => !line.Line.Contains(" gone=0 ", StringComparison.Ordinal)), "the stale rows leaving");
            // Not at the second read that missed them, but once the wait ran out after the first.
            var said = Rows();
            var missed = Array.FindIndex(said, line => System.Text.RegularExpressions.Regex.IsMatch(line.Line, " gone=0 missing=[12] "));
            var left = Array.FindIndex(said, line => !line.Line.Contains(" gone=0 ", StringComparison.Ordinal));
            Check(missed >= 0 && left > missed && said[left].At - said[missed].At >= 550, "the rows left before the wait ran out: " + string.Join("|", said.Select(line => line.Line)));
            // Fixed: no signal says no more rows will leave.
            await Task.Delay(300);
            string[] expected = [.. new[] { voice + "v4", "instagram:i2" }.Order(StringComparer.Ordinal)];
            var removed = await Removed();
            Check(removed.SequenceEqual(expected), "the rows that left: " + string.Join(",", removed));
            // Listed again, it comes back.
            service.Thread(voice + "v4", 1);
            await Until(async () => (await history.FeedAsync(new(start.Revision))).Rows.Any(row => row.Id == voice + "v4"), "the row listed again coming back");
            Console.WriteLine("PASS A Voice or Instagram row newer than the oldest a read returned of its list, missed by reads a wait apart, leaves the list; an older one, Messenger's, an Instagram spam row with no spam read, and one listed again stay");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
    }

    public static async Task MirrorAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-mirror-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        service.Thread(A, 8);
        service.Thread(B, 3);
        service.Thread("svc:c", 4);
        var lines = new List<string>();
        try
        {
            var history = Make(folder, new Protector(), service, lines, refuse: null);
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            await history.SyncAsync(new(A));
            await history.SyncAsync(new(B));

            // The row's line is the copy's newest; a list line newer than anything held (a message the copy lacks) is
            // not shown, and the conversation is read so the two meet. A reaction's line, in the service's words,
            // stays.
            Check((await history.GetChatAsync(A)).Preview?.Id == "a8", "a row's last message is the copy's");
            service.Add(A, "a9");
            service.Previews[A] = Message(A, "svc:a:preview", 500, "words of a9");
            var behind = await history.GetChatAsync(A);
            Check(behind.Preview?.Id == "a8", "a list line the copy does not hold yet is not shown: " + behind.Preview?.Id);
            await Until(async () => (await history.GetChatAsync(A)).Preview?.Id == "a9", "the conversation read so the row and the thread meet");
            service.Previews[B] = Message(B, "svc:b:preview", 600, "❤ to \"b3\"");
            Check((await history.GetChatAsync(B)).Preview?.Id == "svc:b:preview", "a reaction's line in the service's words stays");
            Console.WriteLine("PASS The list row's last message is the copy's, a line the thread lacks is read for, and a reaction's line stays the service's");

            // The feed from nothing: every row, paged, with no messages; then only what changed, rows and messages
            // together in one order.
            await Until(() => (lines.Any(line => line.StartsWith("history rows listed=", StringComparison.Ordinal))), "the first whole read of the list");
            var start = await history.FeedAsync(new(Limit: 2));
            var rows = start.Rows.Select(row => row.Id).ToList();
            var next = start.Next;
            Check(start.Reset && start.Changes.Count == 0 && next is not null, "a start-over is rows alone, paged");
            var revision = start.Revision;
            while (next is not null)
            {
                var more = await history.FeedAsync(new(Page: next, Limit: 2));
                Check(!more.Reset, "a start-over's later pages carry on");
                rows.AddRange(more.Rows.Select(row => row.Id));
                (next, revision) = (more.Next, more.Revision);
            }
            Check(rows.Distinct().Order().SequenceEqual(new[] { A, B, "svc:c" }), "every row once: " + string.Join(",", rows));
            var copyOfA = await history.SyncAsync(new(A));
            service.Add(A, "a10");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a10"], true));
            await Until(async () => (await history.FeedAsync(new(revision))).Changes.Any(change => change.Messages.Any(m => m.Id == "a10")), "the arrival in the feed");
            await Until(async () => (await history.FeedAsync(new(revision))).Rows.Any(row => row.Id == A && row.Preview?.Id == "a10"), "the row with it in the feed");
            var feed = await history.FeedAsync(new(revision));
            var forA = feed.Changes.Single(change => change.ChatId == A);
            Check(!feed.Reset && !feed.More && Seq(forA.From) <= Seq(copyOfA.Revision) && Seq(forA.To) > Seq(copyOfA.Revision), "a copy at its revision takes the change");
            var paged = await history.FeedAsync(new(revision, Limit: 1));
            Check(paged.More && Seq(paged.Revision) > Seq(revision) && Seq(paged.Revision) < Seq(feed.Revision), "a feed that does not fit says there is more");
            Check((await history.FeedAsync(new(feed.Revision))) is { Rows.Count: 0, Changes.Count: 0, More: false }, "nothing since the newest");
            Console.WriteLine("PASS The feed starts a client over with rows alone, then hands rows and messages changed since in one order, paged");

            // A conversation the server first fills after a client's revision: a copy synced from that fill takes what
            // changes after it (not a start-over no copy can take), and its row, rebuilt by the server, is announced
            // live.
            using var live = events.Subscribe();
            var announced = new System.Collections.Concurrent.ConcurrentQueue<HistoryRowChange>();
            _ = Task.Run(async () =>
            {
                try { while (await live.ReadAsync() is { } item) if (item.Row is { } row) announced.Enqueue(row); }
                catch (Exception) { }
            });
            service.Thread("svc:late", 3);
            var before = (await history.FeedAsync(new(feed.Revision))).Revision;
            var lateCopy = await history.SyncAsync(new("svc:late"));
            await Until(() => (announced.Any(row => row.ChatId == "svc:late" && row.Row?.Preview?.Id == "e3")), "the late conversation's row announced");
            service.Add("svc:late", "e4");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, "svc:late", ["e4"], true));
            await Until(async () => (await history.FeedAsync(new(before))).Changes.Any(change => change.ChatId == "svc:late" && change.Messages.Any(m => m.Id == "e4")),
                "the late conversation's message in the feed");
            var late = (await history.FeedAsync(new(before))).Changes.Single(change => change.ChatId == "svc:late");
            Check(!late.Reset && Seq(late.From) <= Seq(lateCopy.Revision) && late.Messages.All(m => m.Id == "e4"),
                $"a copy from the fill takes what came after it: from={late.From} copy={lateCopy.Revision} messages={string.Join(",", late.Messages.Select(m => m.Id))}");
            Console.WriteLine("PASS A conversation filled after a client's revision follows on from its fill, and its rebuilt row is announced live");

            // Paged three at a time from before the fill, the feed never carries more than a page and a repeated number
            // (a fill's reset takes its last put's number), and ends where one read ends: a page whose last numbers
            // repeat does not run on to the store's number.
            var whole = await history.FeedAsync(new(before, Limit: 2000));
            var at = before;
            for (var pages = 0; ; pages++)
            {
                Check(pages < 200, "the paged feed ends");
                var page = await history.FeedAsync(new(at, Limit: 3));
                var items = page.Rows.Count + page.RemovedRows.Count + page.Changes.Sum(change => Math.Max(1, change.Messages.Count + change.Removed.Count));
                Check(items <= 6, $"a page of three carried {items}");
                at = page.Revision;
                if (!page.More) break;
            }
            Check(Seq(at) >= Seq(whole.Revision), $"paged to where one read ends: {at} {whole.Revision}");
            Console.WriteLine("PASS The feed paged small keeps to its pages and ends where one read ends");

            // A conversation that left the list leaves the feed.
            service.Emit(new RealtimeEvent(RealtimeKind.ChatDeleted, "svc:c", ["svc:c"]));
            await Until(async () => (await history.FeedAsync(new(feed.Revision))).RemovedRows.Contains("svc:c"), "a deleted conversation's row leaves");
            Console.WriteLine("PASS A conversation deleted on the service leaves the feed's list");

            // A client's copy compared by fingerprint: the same, one that differs, one behind.
            var copy = await history.SyncAsync(new(A, null, 200));
            HistoryCopyDigest Digest(IReadOnlyList<ChatMessage> messages, string at) =>
                new(A, at, messages[0].Timestamp, messages[0].SortKey, messages[0].Id, messages.Count, HistoryDigest.Of(messages));
            var same = await history.VerifyAsync(new([Digest(copy.Messages, copy.Revision)]));
            var drifted = await history.VerifyAsync(new([Digest([.. copy.Messages.Take(copy.Messages.Count - 1)], copy.Revision)]));
            var reacted = copy.Messages.Select((m, i) => i == 2 ? m with { Reactions = [new MessageReaction("x", "q")] } : m).ToArray();
            var differs = await history.VerifyAsync(new([Digest(reacted, copy.Revision)]));
            var behindCopy = await history.VerifyAsync(new([Digest(copy.Messages, "0.0")]));
            Check(same.Chats.Single().Outcome == HistoryCopyOutcomes.Same && drifted.Chats.Single().Outcome == HistoryCopyOutcomes.Differ
                && differs.Chats.Single().Outcome == HistoryCopyOutcomes.Differ, "same and different copies told apart");
            Check(behindCopy.Chats.Single().Outcome is HistoryCopyOutcomes.Behind or HistoryCopyOutcomes.Unknown, "a copy behind is not called different");
            // The phone computes the same fingerprint (HistoryDigest.kt): its WholeHistoryTest holds this vector and
            // value.
            static ChatMessage Vector(string id, long minute, string text, bool deleted = false, DateTimeOffset? edited = null, IReadOnlyList<MessageReaction>? reactions = null) =>
                new(id, "c", "", null, DateTimeOffset.FromUnixTimeSeconds(minute * 60), "", text, null, false, deleted, false, edited, null, [], reactions ?? [],
                    new(null, null, null, null, new Dictionary<string, bool?>()));
            var vector = HistoryDigest.Of([
                Vector("b", 2, "héllo 👋", edited: DateTimeOffset.FromUnixTimeMilliseconds(200_123), reactions: [new MessageReaction("👍", "p2"), new MessageReaction("❤", "p1")]),
                Vector("a", 1, "a", deleted: true),
            ]);
            Check(vector == DigestVector, "the fingerprint the phone holds: " + vector);
            Console.WriteLine("PASS A client's copy is compared by fingerprint, and one behind is not called different");

            // The mirror check: a reaction the service made with no event is found, counted and read into the copy.
            service.React(B, "b2", "y");
            var report = await history.MirrorAsync(new(Start: true));
            await Until(async () => (await history.MirrorAsync(new())).Reports.Any(r => r.Service == "svc" && r.Checked >= 2), "the check's report");
            var found = (await history.MirrorAsync(new())).Reports.Single(r => r.Service == "svc");
            Check(found.Differed >= 1 && found.Changed >= 1 && found.Skipped == 0, $"the change counted: differed={found.Differed} changed={found.Changed} skipped={found.Skipped}");
            Check((await history.SyncAsync(new(B))).Messages.Single(m => m.Id == "b2").Reactions.Count == 1, "and read into the copy");
            Check(lines.Any(line => line.StartsWith("history mirror service=svc ", StringComparison.Ordinal)), "one line per service");
            Console.WriteLine("PASS The mirror check compares the most recently active conversations with the service, counts what differed, and reads it in");

            // No provider event: a removal inside the returned page and a changed newest message must reach both the
            // copy and its list row.
            var beforeSilentChange = await history.SyncAsync(new(B));
            service.Previews.Remove(B); // The earlier reaction-shaped list line intentionally overrides the copy; this case uses an ordinary row.
            service.Remove(B, "b2");
            service.React(B, "b3", "silent");
            await history.MirrorAsync(new(Start: true));
            await Until(async () => (await history.SyncAsync(new(B, beforeSilentChange.Revision))).Removed.Contains("b2"), "the mirror's silent removal");
            await Until(async () => (await history.MirrorAsync(new())).Reports.Any(r => r.Service == "svc" && r.At > found.At), "the second mirror report");
            var silentReport = (await history.MirrorAsync(new())).Reports.Single(r => r.Service == "svc");
            Check(silentReport.Differed >= 1 && silentReport.Extra >= 1 && silentReport.Changed >= 1, "the mirror did not count the silent removal and reaction");
            var changedCopy = await history.SyncAsync(new(B));
            Check(changedCopy.Messages.Select(m => m.Id).SequenceEqual(["b1", "b3"])
                && changedCopy.Messages[^1].Reactions.Count == 1, "the mirror kept a removed message or lost the silent change");
            var changedRow = await history.GetChatAsync(B);
            Check(changedRow.Preview?.Id == "b3" && changedRow.Preview.Reactions.Count == 1, "the list and the mirrored conversation disagree");
            var afterSilentChange = await history.SyncAsync(new(B, beforeSilentChange.Revision));
            Check(!afterSilentChange.Reset && afterSilentChange.Removed.Contains("b2") && afterSilentChange.Messages.Any(m => m.Id == "b3"),
                "a client at the previous revision cannot apply the silent changes");
            Console.WriteLine("PASS Silent in-page deletion and reaction converge through the mirror into the revision delta and the list row without a provider event");

            // A conversation a first message made is filled at once.
            service.Thread("svc:new", 1);
            history.Started("svc:new");
            await Until(() => (service.ReadsOf("svc:new") > 0), "the new conversation read");

            // Over the wire: 25 is served the feed, 24 is refused at its greeting.
            var services = new ProtocolServices(Chats: history, Sender: history, WholeHistory: history, Events: events);
            using (var wire = ProtocolRig.Start(services, "0.0-test"))
            {
                await wire.Client.ConnectAsync();
                Check((await wire.Client.CallAsync<HistoryFeedParams, HistoryFeedResult>(ProtocolMethods.HistoryFeed, new())).Reset, "history.feed over the wire");
            }
            // A bare dispatcher: a server from before a protocol, which no composed server is.
            var (oldEnd, oldServer) = ProtocolRig.CreatePair();
            var serving = new ProtocolDispatcher(oldServer, services, "0.0-test").Start();
            using (var old = new ProtocolClient(oldEnd, "0.0-test", protocol: ProtocolVersion.WholeHistory))
                Check(await ProtocolTransportChecks.Catch(() => old.ConnectAsync()) is MessageLink.Core.Backend.BackendException { Message: ProtocolClient.VersionSentence }, "a client of 24 was served");
            try { await serving.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            Check(lines.All(line => !line.Contains("a10", StringComparison.Ordinal) && !line.Contains("words", StringComparison.Ordinal)), "lines with no ids or words");
            Console.WriteLine("PASS A first message's conversation is filled at once, and the feed is served to protocol 25 only");
            history.Dispose();
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
        }
    }

    private const string DigestVector = "329214b40657cc5174139257f6e5a2a9";

    private static long Seq(string revision) => long.Parse(revision[(revision.LastIndexOf('.') + 1)..], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary> Export conversation (protocol 33): what the server holds is read with no service read past the fill an
    /// open makes; further back is read only when asked, a bounded number of messages, and never Instagram's; a client
    /// of 32 is told the server cannot answer so; and the dialog's words follow what is held.
    /// </summary>
    public static async Task ExportAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-export-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        const string E = "svc:e", I = "instagram:e";
        service.Thread(E, 12);
        service.Thread(I, 9);
        var lines = new List<string>();
        try
        {
            using var history = Make(folder, new Protector(), service, lines, refuse: null);
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            using var wire = ProtocolRig.Start(new ProtocolServices(Chats: history, Sender: history, WholeHistory: history, Events: events), "0.0-test");
            await wire.Client.ConnectAsync();
            var reader = new ConversationExportReader(wire.Client) { OlderPause = TimeSpan.Zero };
            Check(reader.Available, "a client of 33 can read what the server holds");

            var held = await reader.ReadHeldAsync(E);
            Check(held.Messages.Select(m => m.Id).SequenceEqual(["e8", "e9", "e10", "e11", "e12"]) && !held.Complete && service.ReadsOf(E) == 1,
                $"the held read is the fill's page and nothing more (rows {held.Messages.Count}, reads {service.ReadsOf(E)})");
            Check((await reader.ReadHeldAsync(E)).Messages.Count == 5 && service.ReadsOf(E) == 1, "and asking again reads no service");

            var counts = new List<int>();
            var (older, complete) = await reader.ReadOlderAsync(E, held.Messages[0], new SyncProgress(counts), CancellationToken.None);
            Check(older.Select(m => m.Id).SequenceEqual(["e1", "e2", "e3", "e4", "e5", "e6", "e7"]) && complete && counts.LastOrDefault() == 7,
                $"further back reads to the beginning when asked ({older.Count}, complete {complete})");
            var reads = service.ReadsOf(E);
            var whole = await reader.ReadHeldAsync(E);
            Check(whole.Messages.Count == 12 && whole.Complete && service.ReadsOf(E) == reads, "what was read further back is held: the next export has it at once");

            var bounded = new ConversationExportReader(wire.Client) { OlderPause = TimeSpan.Zero, MaxOlderMessages = 3 };
            service.Thread("svc:f", 30);
            var f = await bounded.ReadHeldAsync("svc:f");
            var (few, fewComplete) = await bounded.ReadOlderAsync("svc:f", f.Messages[0], null, CancellationToken.None);
            Check(few.Count is > 0 and < 25 && !fewComplete, $"the read further back stops at its bound ({few.Count})");
            using (var stopped = new CancellationTokenSource())
            {
                stopped.Cancel();
                var (none, _) = await reader.ReadOlderAsync("svc:f", f.Messages[0], null, stopped.Token);
                Check(none.Count == 0, "a stopped read reads nothing more");
            }

            var instagram = await reader.ReadHeldAsync(I);
            var instagramReads = service.ReadsOf(I);
            var (instagramOlder, _) = await reader.ReadOlderAsync(I, instagram.Messages[0], null, CancellationToken.None);
            Check(instagramOlder.Count == 0 && service.ReadsOf(I) == instagramReads && !ConversationExportReader.MayReadOlder(I), "Instagram is never read further back");

            // A bare dispatcher: a server from before a protocol, which no composed server is.
            var (oldEnd, oldServer) = ProtocolRig.CreatePair();
            var serving = new ProtocolDispatcher(oldServer, new ProtocolServices(Chats: history, WholeHistory: history, Events: events), "0.0-test").Start();
            using (var old = new ProtocolClient(oldEnd, "0.0-test", protocol: ProtocolVersion.HermesApprovals))
            {
                await old.ConnectAsync();
                Check(!new ConversationExportReader(old).Available, "a server of 32 would read on from the service, so it is not asked");
            }
            try { await serving.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }

            Part[] mixed = [new("Google Voice", false, true), new("Google Messages", false, true), new("Instagram", false, false), new("Messenger", true, true)];
            Check(ConversationExportText.ReadOlderDetail(mixed)
                == "Also reads older messages from Google Messages and Google Voice. This can take several minutes. Older Instagram messages aren't included.",
                ConversationExportText.ReadOlderDetail(mixed));
            Check(ConversationExportText.ReadableServices([new("Instagram", false, false), new("Messenger", true, true)]).Count == 0
                && ConversationExportText.HeldOnlyNote([new("Instagram", false, false)]) == "Older Instagram messages aren't included."
                && ConversationExportText.HeldOnlyNote([new("Messenger", true, true)]) == "This is the whole conversation.", "nothing to read further: the note says why");
            Check(ConversationExportText.Services(["Google Voice", "Messenger", "Google Messages", "Google Voice"]) == "Google Messages, Messenger, Google Voice", "services in the app's order");
            var may = new DateTimeOffset(2023, 5, 26, 12, 0, 0, TimeSpan.Zero);
            var now = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
            Check(ConversationExportText.Contains(4212, may, now, whole: false, loadedOnly: false).StartsWith("Contains 4,212 messages, May 26, 2023 to November 19, 2026.", StringComparison.Ordinal)
                || System.Globalization.CultureInfo.CurrentCulture.Name != "en-US", "the file says what it holds");
            Console.WriteLine("PASS Export reads what the server holds with no service read, reads further back only when asked and bounded, never Instagram's, and says which");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
        }
    }

    /// <summary>A held sync (protocol 34): the phone keeping its newest conversations ahead of opening them asks no
    /// service anything.</summary>
    public static async Task HeldSyncAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-held-sync-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        const string E = "svc:e", N = "svc:n";
        service.Thread(E, 12);
        service.Thread(N, 4);
        var lines = new List<string>();
        try
        {
            // Stale at once, so an ordinary sync would read the service again behind its answer.
            using var history = Make(folder, new Protector(), service, lines, refuse: null, openRefresh: TimeSpan.Zero);
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            using var wire = ProtocolRig.Start(new ProtocolServices(Chats: history, Sender: history, WholeHistory: history, Events: events), "0.0-test");
            await wire.Client.ConnectAsync();

            BackendFailure? refused = null;
            try { await wire.Client.CallAsync<HistorySyncParams, HistorySyncResult>(ProtocolMethods.HistorySync, new(N, HeldOnly: true)); }
            catch (BackendException failure) { refused = failure.Failure; }
            Check(refused == BackendFailure.NotReady && service.ReadsOf(N) == 0, $"one the server has not filled is refused, and the service is not read ({refused}, reads {service.ReadsOf(N)})");
            // A held older read (protocol 33) keeps the same promise: one the server does not hold is refused, not
            // filled from the service first.
            refused = null;
            try
            {
                await wire.Client.CallAsync<HistoryOlderParams, HistoryOlderResult>(ProtocolMethods.HistoryOlder,
                    new(N, DateTimeOffset.UtcNow, "", "", HeldOnly: true));
            }
            catch (BackendException failure) { refused = failure.Failure; }
            // Fixed: the walker's queued work is not part of SettledAsync.
            await Task.Delay(150);
            await history.SettledAsync();
            Check(refused == BackendFailure.NotReady && service.ReadsOf(N) == 0, $"a held older read of one not held is refused, and the service is not read ({refused}, reads {service.ReadsOf(N)})");

            var opened = await wire.Client.CallAsync<HistorySyncParams, HistorySyncResult>(ProtocolMethods.HistorySync, new(E));
            // Fixed: the walker's queued work is not part of SettledAsync.
            await Task.Delay(150);
            await history.SettledAsync();
            var reads = service.ReadsOf(E);
            var held = await wire.Client.CallAsync<HistorySyncParams, HistorySyncResult>(ProtocolMethods.HistorySync, new(E, HeldOnly: true));
            // Fixed: the walker's queued work is not part of SettledAsync.
            await Task.Delay(150);
            await history.SettledAsync();
            Check(held.Reset && held.Messages.Select(m => m.Id).SequenceEqual(opened.Messages.Select(m => m.Id)) && service.ReadsOf(E) == reads,
                $"one it holds is answered from the copy, with no read behind it though stale (reads {reads} then {service.ReadsOf(E)})");
            var since = await wire.Client.CallAsync<HistorySyncParams, HistorySyncResult>(ProtocolMethods.HistorySync, new(E, held.Revision, HeldOnly: true));
            Check(!since.Reset && since.Messages.Count == 0, "and from its revision, nothing changed");
            var older = await wire.Client.CallAsync<HistoryOlderParams, HistoryOlderResult>(ProtocolMethods.HistoryOlder,
                new(E, opened.Messages[0].Timestamp, opened.Messages[0].SortKey, opened.Messages[0].Id, HeldOnly: true));
            Check(service.ReadsOf(E) == reads, $"and a held older read of one it holds reads nothing either (reads {reads} then {service.ReadsOf(E)}, {older.Messages.Count} held)");
            Console.WriteLine("PASS A held sync or older read answers only what the server holds and asks no service anything");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
        }
    }

    private sealed class SyncProgress(List<int> counts) : IProgress<int>
    {
        public void Report(int value) { lock (counts) counts.Add(value); }
    }

    private static ConversationHistory Make(string folder, IStateProtector protector, Service service, List<string> lines, string? refuse, TimeSpan? openRefresh = null, int syncRefreshes = 6, TimeSpan? sentReadBack = null, TimeSpan? retryAfter = null, Func<string, bool>? budget = null) =>
        new(new HistoryDatabase(Path.Combine(folder, "history.db"), protector), service, service, null, null, service, service, line => { lock (lines) lines.Add(line); },
            new Facts(budget ?? (chatId => chatId != refuse)))
        {
            WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, RetryAfter = retryAfter ?? TimeSpan.FromMilliseconds(200),
            OpenRefreshAfter = openRefresh ?? TimeSpan.FromMinutes(10), SyncRefreshesPerMinute = syncRefreshes, SentReadBack = sentReadBack ?? TimeSpan.FromSeconds(1.5),
        };

    private static async Task<HistoryChange> NextHistoryAsync(EventSubscription feed)
    {
        while (await Within(feed.ReadAsync()) is { } item)
            if (item.History is { } change) return change;
        throw new Exception("The feed ended before a history change.");
    }

    private static async Task UntilRealtimeAsync(EventSubscription feed, Func<RealtimeEvent, bool> wanted, string what)
    {
        while (await Within(feed.ReadAsync(), what) is { } item)
            if (item.Event is { } change && wanted(change)) return;
        throw new Exception("The feed ended before " + what);
    }

    private static async Task<RealtimeEvent> NextRealtimeAsync(EventSubscription feed, bool skipHistory = true)
    {
        while (await Within(feed.ReadAsync()) is { } item)
        {
            if (item.Event is { } change) return change;
            if (!skipHistory && item.History is not null) throw new Exception("An unchanged message made a history change.");
        }
        throw new Exception("The feed ended before a realtime event.");
    }

    // A backed-off retry of more urgent work merged into work due now must not take the retry's time and count, which
    // puts the due work off by minutes. Merged, the work is the more urgent, the time the sooner, and the tries that
    // side's.
    private static async Task WorkQueueMergeAsync()
    {
        var queue = new HistoryWorkQueue();
        queue.Add("chat", HistoryWork.Refresh);
        queue.Later("chat", HistoryWork.Arrival, TimeSpan.FromMinutes(8), tries: 3);
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        Check(await queue.TakeAsync(soon.Token) is { Work: HistoryWork.Arrival, Tries: 0 } taken && taken.NotBefore == 0,
            "work due now was put off by a retry merged into it");
        // The other way round, work due now merged into a retry is due now too; a retry later than what is queued
        // changes nothing.
        queue.Later("other", HistoryWork.Arrival, TimeSpan.FromMinutes(8), tries: 3);
        queue.Add("other", HistoryWork.Refresh);
        using var again = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        Check(await queue.TakeAsync(again.Token) is { Work: HistoryWork.Arrival, Tries: 0 }, "a retry kept work due now waiting");
        queue.Add("third", HistoryWork.Arrival);
        queue.Later("third", HistoryWork.Refresh, TimeSpan.FromMinutes(8), tries: 2);
        using var third = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        Check(await queue.TakeAsync(third.Token) is { Work: HistoryWork.Arrival, Tries: 0, NotBefore: 0 }, "less urgent later work changed what was queued");
        Console.WriteLine("PASS The history's queue merges work into the more urgent at the sooner time, with that side's tries, so a backed-off retry never puts off work that was due");

        // An open's later retry and the server's own read due now stay apart in either order, the one due now keeping
        // its class (and so the budget); an open due now does the server's read too. Merged, the read due now would
        // take the open's class and skip the budget.
        using var fourth = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        queue.Add("open1", HistoryWork.Refresh);
        queue.Later("open1", HistoryWork.Open, TimeSpan.FromMinutes(8), tries: 1);
        Check(await queue.TakeAsync(fourth.Token) is { ChatId: "open1", Work: HistoryWork.Refresh, Tries: 0 } && queue.Count == 1,
            "a read due now took a later open's class, or the open's retry was lost");
        queue.Later("open2", HistoryWork.Open, TimeSpan.FromMinutes(8), tries: 1);
        queue.Add("open2", HistoryWork.Refresh);
        Check(await queue.TakeAsync(fourth.Token) is { ChatId: "open2", Work: HistoryWork.Refresh, Tries: 0 } && queue.Count == 2,
            "a read due now took a waiting open's class, or the open's retry was lost");
        queue.Add("open3", HistoryWork.Open);
        queue.Later("open3", HistoryWork.Refresh, TimeSpan.FromMinutes(8), tries: 2);
        Check(await queue.TakeAsync(fourth.Token) is { ChatId: "open3", Work: HistoryWork.Open } && queue.Count == 2, "an open due now did not cover a later read");
        queue.Later("open4", HistoryWork.Refresh, TimeSpan.FromMinutes(8), tries: 2);
        queue.Add("open4", HistoryWork.Open);
        Check(await queue.TakeAsync(fourth.Token) is { ChatId: "open4", Work: HistoryWork.Open } && queue.Count == 2, "an open due now did not cover a waiting read");
        Console.WriteLine("PASS The history's queue keeps an open's later retry apart from the server's own read due now, which keeps its class, in either order");
    }

    // The same through the worker, with the conversation's budget spent: a background refresh merged with an open's
    // retry does not read at once as the open. Both orders: the refresh queued while the open's read is under way and
    // then fails, and queued after the open's retry.
    private static async Task WorkQueueBudgetAsync()
    {
        const string X = "svc:x";
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        service.Thread(X, 3);
        var lines = new List<string>();
        try
        {
            using var history = Make(folder, new Protector(), service, lines, refuse: X, openRefresh: TimeSpan.Zero, retryAfter: TimeSpan.FromSeconds(1));
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            await history.GetMessagesAsync(X);
            var reads = service.ReadsOf(X);
            Check(reads == 1, "the open fills the conversation");

            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Stale only once a millisecond has passed since the last read (OpenRefreshAfter is zero here).
            await Task.Delay(20);
            service.FailNextRead = hold;
            await history.GetMessagesAsync(X);
            Check(await service.ReadHeld.WaitAsync(Patience), "an open of a stale conversation reads it again");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, X, null));
            await Until(() => (history.Queued == 1), "the background refresh is queued while the open reads");
            hold.SetResult();
            // Fixed: the walker re-queues work the budget refuses, so no state says the refresh was put off.
            await Task.Delay(400);
            Check(service.ReadsOf(X) == reads, "a refresh queued during an open read past the spent budget as the open's retry");
            await Until(() => (service.ReadsOf(X) == reads + 1), "the open's retry reads at its own time");
            Console.WriteLine("PASS A refresh queued while an open's read fails waits for the budget; the open's retry reads at its own time");

            reads = service.ReadsOf(X);
            hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Stale only once a millisecond has passed since the last read (OpenRefreshAfter is zero here).
            await Task.Delay(20);
            service.FailNextRead = hold;
            await history.GetMessagesAsync(X);
            Check(await service.ReadHeld.WaitAsync(Patience), "the second open reads");
            hold.SetResult();
            await Until(() => (history.Queued == 1), "the open's retry is queued");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, X, null));
            // Fixed: the walker re-queues work the budget refuses, so no state says the refresh was put off.
            await Task.Delay(400);
            Check(service.ReadsOf(X) == reads, "a refresh queued after an open's retry read past the spent budget as the open");
            await Until(() => (service.ReadsOf(X) == reads + 1), "the open's retry reads at its own time");
            Console.WriteLine("PASS A refresh queued after an open's retry waits for the budget; the retry reads at its own time");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
        }
    }

    // A failed open's retry still waiting after a background refresh read the conversation would read again at its
    // time as an open, past a budget spent since. The read retires it; an open asked for anew afterwards still reads.
    private static async Task RetryRetiredByAReadAsync()
    {
        const string X = "svc:x";
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        service.Thread(X, 3);
        var lines = new List<string>();
        var budget = true;
        try
        {
            using var history = Make(folder, new Protector(), service, lines, refuse: null, openRefresh: TimeSpan.Zero, retryAfter: TimeSpan.FromSeconds(1), budget: _ => Volatile.Read(ref budget));
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            await history.GetMessagesAsync(X);
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Stale only once a millisecond has passed since the last read (OpenRefreshAfter is zero here).
            await Task.Delay(20);
            service.FailNextRead = hold;
            await history.GetMessagesAsync(X);
            Check(await service.ReadHeld.WaitAsync(Patience), "the open's read");
            hold.SetResult();
            await Until(() => (history.Queued == 1), "the open's retry is queued");
            var reads = service.ReadsOf(X);
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, X, null));
            await Until(() => (service.ReadsOf(X) == reads + 1), "the background refresh reads within the budget");
            Volatile.Write(ref budget, false);
            // Fixed: the walker re-queues work the budget refuses, so no state says the retry was put off.
            await Task.Delay(1400);
            Check(service.ReadsOf(X) == reads + 1 && history.Queued == 0, "an open's retry read again after a refresh had read the conversation, past the spent budget");
            await history.GetMessagesAsync(X);
            await Until(() => (service.ReadsOf(X) == reads + 2), "an open asked for anew");
            Console.WriteLine("PASS A background read retires a failed open's retry still waiting; an open asked for anew still reads");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
        }
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"WholeHistoryChecks.cs:{line}: {what}");
    }

    private static ChatMessage Message(string chat, string id, int minute, string? text = null) =>
        new(id, chat, "p", "Person", new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minute), id.PadLeft(8, '0'), text ?? "words " + id, "text",
            false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    // What the fake services say of themselves (HistoryFacts): an instagram: conversation as Instagram does, a hermes:
    // one as the server keeps it, every other as a plain service. The budget is each check's own, over every
    // conversation.
    private sealed class Facts(Func<string, bool> budget) : IHistoryFacts
    {
        private static readonly HistoryFacts Instagram = new(ReadsCostBudget: true, EchoesOwnSends: false, EventsNameEveryArrival: false);
        private static readonly HistoryFacts Hermes = new(KeptOnServer: true);
        public HistoryFacts FactsOf(string chatId) => ServiceTags.Instagram.Owns(chatId) ? Instagram : ServiceTags.Hermes.Owns(chatId) ? Hermes : HistoryFacts.Plain;
        public bool TryTakeUnaskedRead(string chatId) => budget(chatId);
    }

    // A service with a page of five, cursors that are positions in its own list, and an event feed driven by the
    // checks.
    private sealed class Service : IChatReader, IMessageSender, IRealtimeFeed, IMessageActions, IMessageMutations
    {
        private readonly Dictionary<string, List<ChatMessage>> threads = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> reads = new(StringComparer.Ordinal);
        private readonly Channel<RealtimeEvent> feed = Channel.CreateUnbounded<RealtimeEvent>();
        private int minute;
        public int PageReads, Resolves;
        public int PageSize = 5;
        /// <summary>How many rows a page of the list holds; 0 for all of them on one page.</summary>
        public int ListPageSize;
        /// <summary>The list answers as a service that is down does: a retry cursor, no rows.</summary>
        public bool ListUnavailable;
        /// <summary>The list newest first, as Google Voice's and Instagram's are; otherwise in the order the threads
        /// were made.</summary>
        public bool NewestFirst;
        /// <summary>Conversations the list says are in spam.</summary>
        public readonly HashSet<string> Spam = new(StringComparer.Ordinal);
        public bool RejectReads;
        public int ReadsOf(string chat) { lock (threads) return reads.GetValueOrDefault(chat); }

        public void Thread(string chat, IEnumerable<ChatMessage> messages)
        {
            lock (threads) threads[chat] = messages.ToList();
        }

        public void Thread(string chat, int count)
        {
            lock (threads) threads[chat] = [];
            Add(chat, Enumerable.Range(1, count).Select(i => chat[^1] + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray());
        }

        public void Add(string chat, params string[] ids)
        {
            lock (threads) foreach (var id in ids) threads[chat].Add(Message(chat, id, ++minute));
        }

        public void Remove(string chat, string id) { lock (threads) threads[chat].RemoveAll(m => m.Id == id); }
        /// <summary>The conversation gone from the service (deleted elsewhere), with no event.</summary>
        public void Drop(string chat) { lock (threads) threads.Remove(chat); }

        public void React(string chat, string id, string key)
        {
            lock (threads)
            {
                var list = threads[chat];
                var at = list.FindIndex(m => m.Id == id);
                list[at] = list[at] with { Reactions = [new MessageReaction(key, "q")] };
            }
        }

        public void Emit(RealtimeEvent change) => feed.Writer.TryWrite(change);

        /// <summary>The next page read waits until this is set, then fails; <see cref="ReadHeld"/> is released when it
        /// starts waiting.</summary>
        public TaskCompletionSource? FailNextRead;
        public readonly SemaphoreSlim ReadHeld = new(0);

        private async Task<Page<ChatMessage>> HeldThenFailedAsync(TaskCompletionSource hold, CancellationToken cancellationToken)
        {
            ReadHeld.Release();
            await hold.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            throw new IOException("Synthetic read failed.");
        }

        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref FailNextRead, null) is { } hold) return HeldThenFailedAsync(hold, cancellationToken);
            if (RejectReads) throw new IOException("Synthetic provider is offline.");
            lock (threads)
            {
                // Refused too, as Google Messages' page reads are: it looks the conversation up before each page.
                if (Refused.Contains(chatId)) throw new NoSuchChatException($"No such conversation.");
                Interlocked.Increment(ref PageReads);
                reads[chatId] = reads.GetValueOrDefault(chatId) + 1;
                var list = threads[chatId];
                var end = olderThan is null ? list.Count : list.FindIndex(m => m.Id == olderThan);
                if (end < 0) throw new InvalidOperationException("Unknown position.");
                var begin = Math.Max(0, end - PageSize);
                var items = list.GetRange(begin, end - begin);
                // An older page the service is still loading, as Messenger's are after its helper starts again.
                if (olderThan is not null && RefreshingOlder)
                {
                    RefreshingServed.TrySetResult();
                    return Task.FromResult(new Page<ChatMessage>([], true, olderThan, null, IsRefreshing: true));
                }
                return Task.FromResult(new Page<ChatMessage>(items, begin > 0, begin > 0 ? items[0].Id : null, null));
            }
        }

        public volatile bool RefreshingOlder;
        // Completed when a page still loading is first handed out.
        public TaskCompletionSource RefreshingServed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? held;

        public void HoldResolves() => held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseResolves() => held?.TrySetResult();

        public async Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            if (held is { } wait) await wait.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            lock (threads)
            {
                Interlocked.Increment(ref Resolves);
                return threads[chatId].First(m => m.Id == messageId);
            }
        }

        // The list's own line where a check sets one (a stand-in, as Google's and Meta's lists give), and the list's
        // time with it.
        public readonly Dictionary<string, ChatMessage> Previews = new(StringComparer.Ordinal);

        /// <summary>Conversations the service says it doesn't have, as a connected helper's unknown_chat.</summary>
        public readonly HashSet<string> Refused = new(StringComparer.Ordinal);

        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            lock (threads)
            {
                if (Refused.Contains(chatId)) throw new NoSuchChatException($"No such conversation.");
                var line = Previews.GetValueOrDefault(chatId);
                var newest = threads[chatId][^1].Timestamp;
                return Task.FromResult(new ChatSummary(chatId, "a", chatId, "Network", "single", line is { } l && l.Timestamp > newest ? l.Timestamp : newest, 0, false, false,
                    false, false, null, line, [], null, null, ChatCapabilities.Unknown, [], 0, IsSpam: Spam.Contains(chatId)));
            }
        }

        public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            string[] ids;
            lock (threads)
                ids = [.. (NewestFirst ? threads.OrderByDescending(thread => thread.Value[^1].Timestamp).Select(thread => thread.Key) : threads.Keys).Where(id => !Refused.Contains(id))];
            if (ListUnavailable) return new([], true, olderThan ?? "retry", null, UnavailableScopes: ["svc:"]);
            if (ListPageSize > 0)
            {
                var from = int.Parse(olderThan ?? "0", System.Globalization.CultureInfo.InvariantCulture);
                var part = new List<ChatSummary>();
                foreach (var id in ids.Skip(from).Take(ListPageSize)) part.Add(await GetChatAsync(id, cancellationToken));
                var next = from + ListPageSize;
                return new(part, next < ids.Length, next < ids.Length ? next.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, null);
            }
            var rows = new List<ChatSummary>();
            foreach (var id in ids) rows.Add(await GetChatAsync(id, cancellationToken));
            return new(rows, false, null, null);
        }

        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            await foreach (var change in feed.Reader.ReadAllAsync(cancellationToken)) await receive(change, cancellationToken);
        }

        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        // A send that, as Instagram's, announces nothing: the message is there to read, and no event says so.
        private int sends;
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            var id = "sent" + Interlocked.Increment(ref sends).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Add(chatId, id);
            return Task.FromResult(new SendReceipt(chatId, id));
        }
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Protector : IStateProtector
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public Task<byte[]> ProtectAsync(byte[] value)
        {
            var output = new byte[value.Length + 28]; RandomNumberGenerator.Fill(output.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16); aes.Encrypt(output.AsSpan(0, 12), value, output.AsSpan(28), output.AsSpan(12, 16)); return Task.FromResult(output);
        }
        public Task<byte[]> UnprotectAsync(byte[] value)
        {
            var output = new byte[value.Length - 28]; using var aes = new AesGcm(key, 16);
            aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), output); return Task.FromResult(output);
        }
    }
}
