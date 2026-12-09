using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using MessageLink.Client;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;
using MessageLink.Terminal;
using MessageLink.Terminal.Connection;
using MessageLink.Terminal.Session;
using static MlinkSessionChecks;

// The conversation list as a client of a server follows it (ListFollower): the window's list, composed as the window composes it, and mlink's own
// session, side by side on one made-up server (MlinkSessionChecks.Host) whose list is longer than the first page a service hands out. Rows reach both
// from the server's row events and its feed, never from a read per event; a reconnect after changes no event carried brings every row up to date, the
// ones past the first page included; both lists say the same; and a restart follows on from the position saved with the rows. Nothing touches a
// provider, an account or the person's data.
internal static class ProtocolListFollowChecks
{
    private const int Rows = 300, FirstPage = 50;

    public static async Task RunAsync()
    {
        var (previous, retry) = (MlinkSession.ResyncDelay, MlinkSession.FeedRetryDelay);
        MlinkSession.ResyncDelay = MlinkSession.FeedRetryDelay = TimeSpan.FromMilliseconds(20);
        // mlink's session is made and runs on a terminal loop, as the program runs it.
        try
        {
            await Task.Run(() => TerminalLoop.Run(async () => { await FollowAsync(); return 0; }));
            await UnchangedCatchUpAsync();
        }
        finally { (MlinkSession.ResyncDelay, MlinkSession.FeedRetryDelay) = (previous, retry); }
    }

    // Unchanged rows returned by a catch-up list read (> MostNamed) do not mark anything changed or trigger Whole=true,
    // while any real field difference (including nested participants, capabilities, service mute, attachments, reactions,
    // delivery or approval) is detected and reported.
    private static async Task UnchangedCatchUpAsync()
    {
        using var host = new Host();
        var root = Path.Combine(Path.GetTempPath(), "list-follow-same-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const int count = ListFollower.MostNamed + 50;
            var now = DateTimeOffset.UtcNow;
            host.Provider.Chats = [.. Enumerable.Range(0, count).Select(i => Row(i, now))];
            host.Provider.FirstPage = count;
            var made = host.Link();
            await using var link = new ServerLink(made.Client, made.State, "list-follow-same-server", made.Name, false);
            var messaging = new MessagingProxy(link.Client, link.State);
            using var identity = new StateIdentity(link.State);
            var ports = ClientPorts.Over(link.Client, link.State, messaging, new MediaProxy(link.Client, link.State), identity);
            using var composed = ClientComposition.Compose(ports, new ClientRows.Replica(link.Client, new ScheduledProxy(link.Client)),
                ClientLayout.Window(root, link.ServerId), new ClientHost
                {
                    Protector = new UnmarkedXorProtector(),
                    Dispatcher = new OneAtATimeDispatcher(),
                    Log = _ => { },
                    Reading = () => new PrivateReading(PrivateReading.All),
                    List = new(ReadsAhead: false, ReadHere: ReadHereRole.Keeps),
                });
            var follower = composed.ListFollower!;
            var initial = await follower.FollowAsync([], catchUp: true, CancellationToken.None);
            Check(initial.Whole, "initial catch-up did not load whole list");

            // Catch-up again with 250 identical rows (fresh instances serialized over protocol): 0 changed, Whole=false.
            var unchanged = await follower.FollowAsync([], catchUp: true, CancellationToken.None);
            Check(!unchanged.Whole && !unchanged.Any && unchanged.Changed.Count == 0 && unchanged.Removed.Count == 0,
                $"unchanged catch-up reported whole={unchanged.Whole} changed={unchanged.Changed.Count} removed={unchanged.Removed.Count}");

            // Mutating one row reports only that one row, not Whole=true.
            Change(host, Id(17), row => row with { UnreadCount = 2 });
            var one = await follower.FollowAsync([], catchUp: true, CancellationToken.None);
            Check(!one.Whole && one.Changed.Count == 1 && one.Changed.Single() == Id(17),
                $"single-row catch-up reported whole={one.Whole} changed={one.Changed.Count}");

            // SameSummary detects nested changes across Participants, MemberChatIds, Capabilities, ServiceMute, and Preview details.
            var baseline = Row(0, now) with
            {
                MemberChatIds = ["m1"],
                Capabilities = new ChatCapabilities(1, 1, 1, 1, true, true),
                ServiceMute = new ServiceMute(now.AddHours(1)),
                Preview = Line(Id(0), now) with
                {
                    Attachments = [new MessageAttachment("a.png", "image", "image/png", 12, false, false, false)],
                    Reactions = [new MessageReaction("+", "them")],
                    Delivery = new MessageDelivery("sent", 1, true, now, new Dictionary<string, bool?> { ["them"] = true }, ["them"]),
                    Approval = new AgentApproval("echo hi", "desc", AgentApprovalStates.Pending),
                },
            };
            var clone = baseline with
            {
                MemberChatIds = [.. baseline.MemberChatIds],
                Participants = [.. baseline.Participants.Select(p => p with { })],
                Capabilities = baseline.Capabilities with { },
                ServiceMute = baseline.ServiceMute with { },
                Preview = baseline.Preview! with
                {
                    Attachments = [.. baseline.Preview.Attachments.Select(a => a with { })],
                    Reactions = [.. baseline.Preview.Reactions.Select(r => r with { })],
                    Delivery = baseline.Preview.Delivery with
                    {
                        SeenBy = new Dictionary<string, bool?>(baseline.Preview.Delivery.SeenBy),
                        ReadMark = [.. baseline.Preview.Delivery.ReadMark!],
                    },
                    Approval = baseline.Preview.Approval! with { },
                },
            };
            Check(ListFollower.SameSummary(baseline, clone), "SameSummary rejected an identical deep copy");
            Check(!ListFollower.SameSummary(baseline, clone with { Participants = [new("me", "Me", IsSelf: true)] }), "SameSummary missed Participants change");
            Check(!ListFollower.SameSummary(baseline, clone with { MemberChatIds = ["m2"] }), "SameSummary missed MemberChatIds change");
            Check(!ListFollower.SameSummary(baseline, clone with { Capabilities = ChatCapabilities.Unknown }), "SameSummary missed Capabilities change");
            Check(!ListFollower.SameSummary(baseline, clone with { ServiceMute = null }), "SameSummary missed ServiceMute change");
            Check(!ListFollower.SameSummary(baseline, clone with { Preview = clone.Preview! with { Attachments = [] } }), "SameSummary missed Attachments change");
            Check(!ListFollower.SameSummary(baseline, clone with { Preview = clone.Preview! with { Reactions = [] } }), "SameSummary missed Reactions change");
            Check(!ListFollower.SameSummary(baseline, clone with { Preview = clone.Preview! with { Delivery = clone.Preview.Delivery with { SeenBy = new Dictionary<string, bool?> { ["them"] = false } } } }), "SameSummary missed Delivery.SeenBy change");
            Check(!ListFollower.SameSummary(baseline, clone with { Preview = clone.Preview! with { Approval = clone.Preview.Approval! with { State = AgentApprovalStates.Approved } } }), "SameSummary missed Approval change");
            CheckSameSummaryCoversEveryProperty(baseline, now);
            Console.WriteLine("PASS Unchanged catch-up rows do not mark changed or trigger Whole reload, and SameSummary covers every property");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void CheckSameSummaryCoversEveryProperty(ChatSummary baseline, DateTimeOffset now)
    {
        object? Mutate(Type type, object? current)
        {
            if (type == typeof(string)) return (current as string ?? "") + "!";
            if (type == typeof(int)) return (int)current! + 1;
            if (type == typeof(int?)) return current is int n ? n + 1 : 1;
            if (type == typeof(bool)) return !(bool)current!;
            if (type == typeof(bool?)) return current is true ? false : true;
            if (type == typeof(DateTimeOffset)) return ((DateTimeOffset)current!).AddSeconds(1);
            if (type == typeof(DateTimeOffset?)) return (current is DateTimeOffset dt ? dt : now).AddSeconds(1);
            if (type == typeof(ChatCapabilities)) return new ChatCapabilities(2, 2, 2, 2, false, false);
            if (type == typeof(SavedEncryptionSwitch)) return new SavedEncryptionSwitch(true, now);
            if (type == typeof(ServiceMute)) return new ServiceMute(now.AddHours(2));
            if (type == typeof(IReadOnlyList<string>)) return (IReadOnlyList<string>)["different"];
            if (type == typeof(IReadOnlyList<ChatParticipant>)) return (IReadOnlyList<ChatParticipant>)[new ChatParticipant("other", "Other")];
            if (type == typeof(IReadOnlyList<MessageAttachment>)) return (IReadOnlyList<MessageAttachment>)[new MessageAttachment("x", "file", "application/octet-stream", 1, false, false, false)];
            if (type == typeof(IReadOnlyList<MessageReaction>)) return (IReadOnlyList<MessageReaction>)[new MessageReaction("!", "other")];
            if (type == typeof(IReadOnlyDictionary<string, bool?>)) return (IReadOnlyDictionary<string, bool?>)new Dictionary<string, bool?> { ["other"] = false };
            if (type == typeof(ChatMessage)) return baseline.Preview! with { Text = "different" };
            if (type == typeof(MessageDelivery)) return baseline.Preview!.Delivery with { SendState = "different" };
            if (type == typeof(NoticeAction)) return new NoticeAction("Open", "https://example.invalid");
            if (type == typeof(AgentApproval)) return new AgentApproval("ls", "other", AgentApprovalStates.Approved);
            if (type == typeof(LocalSend)) return new LocalSend(LocalSendState.Sending);
            throw new InvalidOperationException($"Add a mutation rule for {type.Name} in CheckSameSummaryCoversEveryProperty");
        }

        foreach (var prop in typeof(ChatSummary).GetProperties().Where(p => p.CanWrite))
        {
            var mutated = baseline with { };
            prop.SetValue(mutated, Mutate(prop.PropertyType, prop.GetValue(mutated)));
            Check(!ListFollower.SameSummary(baseline, mutated), $"SameSummary missed ChatSummary.{prop.Name}");
        }
        foreach (var prop in typeof(ChatMessage).GetProperties().Where(p => p.CanWrite))
        {
            var preview = baseline.Preview! with { };
            prop.SetValue(preview, Mutate(prop.PropertyType, prop.GetValue(preview)));
            Check(!ListFollower.SameSummary(baseline, baseline with { Preview = preview }), $"SameSummary missed ChatMessage.{prop.Name}");
        }
        foreach (var prop in typeof(MessageDelivery).GetProperties().Where(p => p.CanWrite))
        {
            var delivery = baseline.Preview!.Delivery with { };
            prop.SetValue(delivery, Mutate(prop.PropertyType, prop.GetValue(delivery)));
            Check(!ListFollower.SameSummary(baseline, baseline with { Preview = baseline.Preview with { Delivery = delivery } }),
                $"SameSummary missed MessageDelivery.{prop.Name}");
        }
    }

    private static async Task FollowAsync()
    {
        var saveInterval = ListFollower.SaveInterval;
        ListFollower.SaveInterval = TimeSpan.FromMilliseconds(50);
        using var host = new Host();
        var root = Path.Combine(Path.GetTempPath(), "list-follow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var now = DateTimeOffset.UtcNow;
            host.Provider.Chats = [.. Enumerable.Range(0, Rows).Select(i => Row(i, now)), Instagram(now)];
            host.Provider.FirstPage = FirstPage;
            var mlinkLines = new LogLines();
            var context = new MlinkContext(Path.Combine(root, "mlink"), new UnmarkedXorProtector(), mlinkLines.Add, "0.0.0-test", new StringWriter(), _ => null);
            Directory.CreateDirectory(context.Folder);
            var window = await Window.StartAsync(host, Path.Combine(root, "window"));
            var link = host.Link();
            var session = await MlinkSession.CreateAsync(link, context, _ => { }, CancellationToken.None);
            try
            {
                await Until(() => window.Rows().Count == Rows + 1 && session.Conversations.Count == Rows + 1, "both lists holding every row");
                Check(Same(window, session), "mlink's list and the window's differ after the first catch-up");
                Console.WriteLine($"PASS The window's list and mlink's hold every row the server keeps ({Rows + 1}), past the first page of {FirstPage}, and say the same");

                // A message arrives far down the list: the server builds the row again and announces it, and that is all either list reads.
                var reads = host.Provider.ChatReads;
                Change(host, Id(250), row => row with { UnreadCount = 3, LastActivity = now.AddMinutes(1) });
                host.Log.Append(new RealtimeEvent(RealtimeKind.MessageChanged, Id(250), [Id(250) + "-m"], true, DateTimeOffset.UtcNow, Scope: ProviderScopes.Messenger));
                // A receipt somewhere else changes nothing either list shows, and neither asks about it.
                host.Log.Append(new RealtimeEvent(RealtimeKind.MessageChanged, Id(3), [Id(3) + "-m"], false, DateTimeOffset.UtcNow, Scope: ProviderScopes.Messenger, ReceiptOnly: true));
                host.Log.AppendRow(new HistoryRowChange(Id(250), host.Provider.Chats.Single(row => row.Id == Id(250))));
                await Until(() => Unread(window.Rows(), Id(250)) == 3 && Unread(session.Conversations, Id(250)) == 3, "the announced row in both lists");
                Check(host.Provider.ChatReads == reads, $"a list read a conversation for an event: {host.Provider.ChatReads - reads} reads");
                Check(Same(window, session), "mlink's list and the window's differ after a row event");
                Console.WriteLine("PASS A row event moves the row in both lists with no conversation read for its event or a receipt's");

                // Instagram's rows are not built again from its events on the server, so its changed conversation is read back once per list; a receipt is not.
                reads = host.Provider.ChatReads;
                Change(host, InstagramId, row => row with { UnreadCount = 2 });
                host.Log.Append(new RealtimeEvent(RealtimeKind.MessageChanged, InstagramId, [InstagramId + "-r"], false, DateTimeOffset.UtcNow, Scope: ProviderScopes.Instagram, ReceiptOnly: true));
                host.Log.Append(new RealtimeEvent(RealtimeKind.ChatChanged, InstagramId, [InstagramId], Scope: ProviderScopes.Instagram));
                await Until(() => Unread(window.Rows(), InstagramId) == 2 && Unread(session.Conversations, InstagramId) == 2, "Instagram's row read back");
                Check(host.Provider.ChatReads - reads == 2, $"Instagram's change was read {host.Provider.ChatReads - reads} times for two lists");
                Console.WriteLine("PASS An Instagram conversation an event names is read back once per list, and its receipt not at all");

                // Changes no event carries (a whole read of the list on the server announces nothing): a row past the first page, one on it, and one that
                // left. The connection drops and comes back; both lists catch up from where they stood.
                reads = host.Provider.ChatReads;
                Change(host, Id(200), row => row with { UnreadCount = 5 });
                Change(host, Id(10), row => row with { Title = "Renamed elsewhere" });
                host.Provider.Chats = [.. host.Provider.Chats.Where(row => row.Id != Id(299))];
                var feeds = window.Lines.Count("^list feed .* reset=0 ");
                host.Drop();
                await Until(() => Unread(window.Rows(), Id(200)) == 5 && window.Rows().All(row => row.Id != Id(299)) &&
                    window.Rows().Any(row => row.Id == Id(10) && row.Title == "Renamed elsewhere") &&
                    Unread(session.Conversations, Id(200)) == 5 && session.Conversations.All(row => row.Id != Id(299)), "the reconnect's catch-up in both lists");
                Check(window.Lines.Count("^list feed .* reset=0 ") > feeds, "the window's catch-up started over rather than following on");
                Check(host.Provider.ChatReads == reads, "a reconnect read conversations one by one");
                Check(Same(window, session), "mlink's list and the window's differ after the reconnect");
                Console.WriteLine("PASS A reconnect after changes no event carried brings every row and unread count up to date, past the first page too, in both lists alike");

                // The server deletes a conversation, then announces a row of it built just before: the row is not taken, in either list.
                host.Provider.Chats = [.. host.Provider.Chats.Where(row => row.Id != Id(30))];
                var before = Row(30, now);
                host.Log.Append(new RealtimeEvent(RealtimeKind.ChatDeleted, Id(30), [Id(30)], Scope: ProviderScopes.Messenger));
                host.Log.AppendRow(new HistoryRowChange(Id(30), before));
                await Until(() => window.Rows().All(row => row.Id != Id(30)) && session.Conversations.All(row => row.Id != Id(30)), "the deletion in both lists");
                // Fixed: a row passed over writes no line, so nothing says the row behind the deletion was taken and refused.
                await Task.Delay(200);
                Check(window.Rows().All(row => row.Id != Id(30)) && session.Conversations.All(row => row.Id != Id(30)), "a row built before its deletion brought the conversation back");
                Console.WriteLine("PASS A row the server built before deleting its conversation does not bring the conversation back");

                // A catch-up whose feed was read but whose newest page could not be: what the feed brought still reaches the list when it is tried again.
                host.Provider.FailLists = true;
                Change(host, Id(240), row => row with { UnreadCount = 4 });
                host.Log.Append(new RealtimeEvent(RealtimeKind.ResyncRequired, Scope: ProviderScopes.Messenger));
                await Until(() => window.Lines.Has("^sync failed stage=list"), "the window's catch-up failing at the newest page");
                host.Provider.FailLists = false;
                await Until(() => Unread(window.Rows(), Id(240)) == 4 && Unread(session.Conversations, Id(240)) == 4, "the failed catch-up's rows in both lists");
                Check(Same(window, session), "mlink's list and the window's differ after a failed catch-up");
                Console.WriteLine("PASS A catch-up that fails after its feed was read still hands the list what the feed brought when it is tried again");
            }
            finally
            {
                await session.DisposeAsync();
                await link.DisposeAsync();
            }

            // A restart: the window's rows and their position were saved; it draws them and follows on from that position, not from the start.
            var kept = window.Rows().Count;
            await Until(() => window.Saved(kept), "the window's rows saved");
            await window.DisposeAsync();
            // Restart: WarmSavedAsync + LoadSavedAsync populates the saved rows before any server refresh,
            // and the follow-up refresh catches up from the saved position without restarting the feed.
            Change(host, Id(20), row => row with { UnreadCount = 7 });
            var again = await Window.StartWarmedAsync(host, Path.Combine(root, "window"));
            try
            {
                Check(again.WarmedCount == kept, $"pre-warmed saved load drew {again.WarmedCount} rows instead of {kept}");
                Check(again.Lines.All.Count(line => line == $"list recalled rows={kept} position=1") == 1,
                    "the saved rows and position were not recalled exactly once: " + string.Join(" | ", again.Lines.All.Where(line => line.StartsWith("list ", StringComparison.Ordinal))));
                await Until(() => Unread(again.Rows(), Id(20)) == 7, "the restart's catch-up");
                Check(host.Provider.LastSince?.StartsWith("e1.", StringComparison.Ordinal) == true && again.Lines.Has("^list feed .* reset=0 "),
                    "the restart started the feed over instead of following on from the saved position");
                Check(again.Rows().Count == kept, "the restart's list lost or doubled rows");
            }
            finally { await again.DisposeAsync(); }
            Console.WriteLine("PASS A restart warms and draws the saved rows before server refresh, then follows on from the saved position");
        }
        finally
        {
            ListFollower.SaveInterval = saveInterval;
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private const string InstagramId = "instagram:t1";
    private static string Id(int i) => "messenger:" + i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture);

    private static ChatSummary Row(int i, DateTimeOffset now) =>
        new(Id(i), "messenger:me", "Person " + i, "Messenger", "single", now.AddMinutes(-i), 0, false, false, false, false, null,
            Line(Id(i), now.AddMinutes(-i)), [], null, null, ChatCapabilities.Unknown, [new("me", "Me", IsSelf: true), new("them", "Person " + i)], 2);

    private static ChatSummary Instagram(DateTimeOffset now) => Row(400, now) with { Id = InstagramId, AccountId = "instagram:me", Network = "Instagram", Preview = Line(InstagramId, now.AddMinutes(-400)) };

    private static ChatMessage Line(string chatId, DateTimeOffset at) => new(chatId + "-last", chatId, "them", null, at, chatId + "-last", "made-up line", "text", false,
        false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Change(Host host, string id, Func<ChatSummary, ChatSummary> change) =>
        host.Provider.Chats = [.. host.Provider.Chats.Select(row => row.Id == id ? change(row) : row)];

    private static int? Unread(IReadOnlyList<ChatSummary> rows, string id) => rows.FirstOrDefault(row => row.Id == id)?.UnreadCount;

    private static bool Same(Window window, MlinkSession session)
    {
        static string[] Shape(IEnumerable<ChatSummary> rows) =>
            [.. rows.Select(row => $"{row.Id}|{row.Title}|{row.UnreadCount}|{row.LastActivity:O}|{row.Preview?.Id}").Order(StringComparer.Ordinal)];
        return Shape(window.Rows()).SequenceEqual(Shape(session.Conversations));
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolListFollowChecks.cs:{line} {what}");
    }

    // The window as a client of a server: the client composition over a server's proxies, the list over the composition's reader with its follower,
    // and the feed batcher the window's sync runs (with no open conversation), taking a reconnect as the window does.
    private sealed class Window : IAsyncDisposable
    {
        private readonly ServerLink link;
        private readonly ComposedClient composed;
        private readonly FeedBatcher batcher;
        private readonly StateIdentity identity;
        private readonly OneAtATimeDispatcher loop = new();
        public LogLines Lines { get; } = new();
        public ChatListViewModel List { get; }

        private Window(Host host, string folder)
        {
            Directory.CreateDirectory(folder);
            // One server id for every run of this window, as a restart of the app keeps its server's folder.
            var made = host.Link();
            link = new ServerLink(made.Client, made.State, "list-follow-server", made.Name, false);
            var client = link.Client;
            var messaging = new MessagingProxy(client, link.State);
            identity = new StateIdentity(link.State);
            var ports = ClientPorts.Over(client, link.State, messaging, new MediaProxy(client, link.State), identity);
            composed = ClientComposition.Compose(ports, new ClientRows.Replica(client, new ScheduledProxy(client)), ClientLayout.Window(folder, link.ServerId),
                new ClientHost
                {
                    Protector = new UnmarkedXorProtector(),
                    Dispatcher = loop,
                    Log = Lines.Add,
                    Reading = () => new PrivateReading(PrivateReading.All),
                    List = new(ReadsAhead: false, ReadHere: ReadHereRole.Keeps),
                });
            List = new ChatListViewModel(new InboxState(composed.Reader, composed.PrivateState, composed.Merges, composed.Labels, composed.ComposerDrafts, composed.ReadHereMarks,
                composed.ListFollower), labels: composed.Labels);
            batcher = new FeedBatcher(ports.Events, List.Inbox, composed.Outbox, loop, messaging, Lines.Add) { ResyncDelay = TimeSpan.FromMilliseconds(20) };
            // No hook of its own for a reconnect, as the window has none: its follower catches up when the connection comes back.
            link.State.StateChanged += (_, _) => batcher.ConnectionChanged();
        }

        public int WarmedCount { get; private set; }

        public static async Task<Window> StartAsync(Host host, string folder)
        {
            var window = new Window(host, folder);
            await window.loop.InvokeAsync(() => window.List.RefreshChosenAsync());
            window.batcher.Start();
            return window;
        }

        public static async Task<Window> StartWarmedAsync(Host host, string folder)
        {
            var window = new Window(host, folder);
            await window.List.Inbox.WarmSavedAsync();
            await window.loop.InvokeAsync(async () =>
            {
                await window.List.Inbox.LoadSavedAsync();
                window.WarmedCount = window.Rows().Count;
                await window.List.RefreshChosenAsync();
            });
            window.batcher.Start();
            return window;
        }

        public IReadOnlyList<ChatSummary> Rows() => List.Inbox.AllLoadedChats;

        // The follower has saved since the last change, at most a save interval later.
        public bool Saved(int count) => !Lines.Has("^list save failed") && composed.PrivateState.ProfileAsync().Result is { } profile &&
            new SavedChatList(composed.PrivateState).ReadAsync(profile).Result?.Length == count;

        public async ValueTask DisposeAsync()
        {
            await batcher.StopAsync(TimeSpan.FromSeconds(2));
            batcher.Dispose();
            List.Dispose();
            composed.Dispose();
            identity.Dispose();
            await link.DisposeAsync();
        }
    }
}
