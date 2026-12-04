using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// In the client modes a server returns an archived group conversation to the inbox when a message arrives, once for all
// its clients, and each client returns the rest (its merges, and one-to-one conversations through chats.set). The
// server is a real event log, roster and journal over a fake provider, with real dispatchers and ProtocolClients for
// its clients, each composed as App.Protocol.cs composes a client of a server (or, for an older client, as the app
// before protocol 4). Nothing touches a provider, an account or the person's data.
internal static class ServerUnarchiveChecks
{
    private const string LocalKey = "google-direct:synthetic-device";

    public static async Task RunAsync()
    {
        Categories();
        await WatermarksSweptAsync();
        await TwoClientsGroupAsync();
        await TwoClientsOneToOneAsync();
        await UnnamedArrivalAsync();
        await ArchivedMergeWithNoClientAsync();
        await ArchivedHereWithNoClientAsync();
        await MergeArrivalsAsync();
        await NotificationAsync();
        await ArrivalNoticeAsync();
        await NeverHoldsFeedAsync();
        await RestartBeforeSubmitAsync();
        await JournalAnswersRepeatAsync();
        Composition();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerUnarchiveChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // ---- Fakes ----

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(LocalKey);
    }

    private sealed class MemoryState : IPrivateStateStore
    {
        private readonly ConcurrentDictionary<string, byte[]> values = new(StringComparer.Ordinal);
        public Action<string>? OnWrite;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.TryGetValue(key, out var value) ? value : null);
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; OnWrite?.Invoke(key); return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.TryRemove(key, out _); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
        public int Count(string prefix) => values.Keys.Count(key => key.StartsWith(prefix, StringComparison.Ordinal));
        public void Clear(string prefix) { foreach (var key in values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) values.TryRemove(key, out _); }
    }

    private sealed class MemoryJournal : IOperationJournalStore
    {
        public byte[]? Blob;
        public Task<byte[]?> ReadAsync() => Task.FromResult(Blob is null ? null : (byte[]?)Blob.Clone());
        public Task WriteAsync(byte[] value) { Blob = (byte[])value.Clone(); return Task.CompletedTask; }
    }

    // The provider behind the server: what it says of each conversation, and every change asked of it (the frames that
    // reach it).
    private sealed class Provider : IChatSettingsBackend, IMessageSender, IChatReader, IMessagePeek
    {
        // What memory alone answers, as the router's peek: every message, and each conversation asked about.
        public readonly ConcurrentQueue<string> Peeked = new();
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            Peeked.Enqueue(chatId);
            return ValueTask.FromResult<ChatMessage?>(new ChatMessage(messageId, chatId, "sender", "Person", At, "1", null, "text", false, false, false, null, null, [], [],
                new(null, null, null, null, new Dictionary<string, bool?>())));
        }

        public readonly ConcurrentDictionary<string, ChatSummary> Chats = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, int> SettingsReads = new(StringComparer.Ordinal);
        public DateTimeOffset At = DateTimeOffset.UtcNow;
        public int Mutations;
        public Func<CancellationToken, Task>? DuringMutation, BeforeSettings;
        public readonly TaskCompletionSource MutationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ChatSummary Add(string id, string type, bool archived)
        {
            var chat = new ChatSummary(id, "account", "Synthetic", "Messenger", type, At, 1, false, false, archived, false, null, null, [], null, null,
                ChatCapabilities.Unknown, [new ChatParticipant("person-" + id, "Person")], 2);
            Chats[id] = chat;
            return chat;
        }

        public async Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default)
        {
            SettingsReads.AddOrUpdate(chatId, 1, (_, count) => count + 1);
            if (BeforeSettings is { } before) await before(cancellationToken);
            // Instagram cannot archive from here: its archive is the one Message Link keeps (chatpref: rows).
            return new ChatSettings(Chats[chatId], !chatId.StartsWith("instagram:", StringComparison.Ordinal));
        }

        public async Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
        {
            Check(setting == ChatSetting.Archived && !value, "only an unarchive is asked");
            Interlocked.Increment(ref Mutations);
            MutationStarted.TrySetResult();
            if (DuringMutation is { } during) await during(cancellationToken);
            return Chats.AddOrUpdate(chatId, _ => throw new InvalidOperationException(), (_, chat) => chat with { IsArchived = false });
        }

        // Messages whose next resolution fails, once each: one client resolves them, another does not.
        public readonly ConcurrentDictionary<string, byte> FailOnce = new(StringComparer.Ordinal);

        public readonly ConcurrentQueue<string> Resolved = new();
        private bool Note(string chatId) { Resolved.Enqueue(chatId); return true; }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Note(chatId) && FailOnce.TryRemove(messageId, out _) ? Task.FromException<ChatMessage>(new InvalidOperationException("unavailable"))
            : Task.FromResult(new ChatMessage(messageId, chatId, "sender", "Person", At, "1", null, "text", false, false, false, null, null, [], [],
                new(null, null, null, null, new Dictionary<string, bool?>())));

        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, "test"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats[chatId]);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([.. Chats.Values], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    // The providers' composite feed, driven by the test.
    private sealed class Feed : IRealtimeFeed
    {
        private Func<RealtimeEvent, CancellationToken, Task>? receive;
        private CancellationToken token;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            this.receive = receive; token = cancellationToken;
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        public Task Emit(RealtimeEvent change) => receive!(change, token);
    }

    private sealed class Reads : IReadStateWriter
    {
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Presenter : INotificationPresenter
    {
        public int Shown;
        public Task ShowMessageAsync(NotificationContent content) { Interlocked.Increment(ref Shown); return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }

    private sealed class NotificationStore : INotificationStore
    {
        private readonly object gate = new();
        private readonly Dictionary<string, NotificationRecord?> records = [];
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                var result = mutation(records.GetValueOrDefault(id));
                records[id] = result.Record;
                return Task.FromResult(result.Result);
            }
        }
    }

    private static RealtimeEvent Connected(DateTimeOffset at) => new(RealtimeKind.Connected, Scope: "messenger:", ReceivedAt: at.AddMinutes(-1));
    private static RealtimeEvent Arrival(string chatId, string id = "m1") => new(RealtimeKind.MessageChanged, chatId, [id], IsNewMessage: true);

    // ---- A server and its clients ----

    private sealed class Host : IDisposable
    {
        public Provider Provider { get; }
        public Feed Feed { get; } = new();
        public List<string> Lines { get; } = [];
        public OperationJournal Journal { get; }
        public EventLog Log { get; }
        public MemoryState State { get; }
        /// <param name="merges">The server's shared state, whose merges row it reads and returns an archived merge in, as
        /// ProtocolServer.Create gives a server's; without one there are no merges.</param>
        public Host(Provider provider, MemoryState? state = null, SharedStateStore? merges = null)
        {
            Provider = provider;
            State = state ?? new MemoryState();
            Journal = new OperationJournal(log: Add);
            // As ProtocolServer.Create composes a server's: the incoming unarchive in the log's source, asking through
            // the server's one journal.
            var options = new ServerUnarchive(new PrivateState(State, new Tokens()),
                Merges: merges is null ? null : new SharedMergeMembership(merges), ArchivesHere: merges is null ? null : new SharedArchivesHere(merges));
            Log = new EventLog(ServerIncomingUnarchive.Over(Feed, provider, provider, Journal, options, Add));
            // The state a client reads before any event, saying what ProtocolServer.Create's would.
            Log.AppendState(new ServerState([], new(false, false, false, MessengerEncryption.Unknown), new(false, false, null, null),
                new(false, false, false, false, null, null, false), [], [], new ServerLimits(UnarchivesChats: true),
                new TypingState(), new AccountRevisions()));
        }

        public void Add(string line) { lock (Lines) Lines.Add(line); }
        public int Count(string pattern) { lock (Lines) return Lines.Count(line => Regex.IsMatch(line, pattern)); }

        public Task<IFrameChannel> Connect(CancellationToken cancellationToken)
        {
            var (client, server) = LoopbackChannel.CreateInProcessPair();
            var services = new ProtocolServices(Events: Log, Settings: Provider, Sender: Provider, Chats: Provider);
            _ = new ProtocolDispatcher(server, services, "0.0.0-test", null, Add, Journal) .Start();
            return Task.FromResult(client);
        }

        public void Dispose() => Log.Dispose();
    }

    // A client of a server as App.xaml.cs composes one: it hears the server's events and judges their notifications, and
    // returns nothing to the inbox itself.
    private sealed class Client : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task running;
        private readonly List<RealtimeEvent> heard = [];
        public ProtocolClient Protocol { get; }
        public MergedConversations Merges { get; }
        public Presenter Presenter { get; } = new();

        public Client(Host host, bool notifies = false)
        {
            Protocol = new ProtocolClient(host.Connect, "0.0.0-test")
            { ReconnectDelay = TimeSpan.FromMilliseconds(5), CallRetryInterval = TimeSpan.FromMilliseconds(5) };
            var cache = new ServerStateCache();
            var proxy = new MessagingProxy(Protocol, cache);
            var tokens = new Tokens();
            var state = new PrivateState(new MemoryState(), tokens);
            Merges = new MergedConversations(state);
            var observer = notifies ? new NotificationObserver(proxy, proxy, new Reads(), tokens, new NotificationStore(), Presenter,
                new NotificationPreferences { Enabled = true, WindowFocused = false, RequireUnreadSnapshot = false }, Merges) : null;
            running = new NotificationRealtimeFeed(new RealtimeFeedProxy(Protocol, cache) { RetryDelay = TimeSpan.FromMilliseconds(20) }, observer)
                .RunAsync((change, _) => { lock (heard) heard.Add(change); return Task.CompletedTask; }, stop.Token);
        }

        public bool Heard(RealtimeKind kind, string chatId) { lock (heard) return heard.Any(change => change.Kind == kind && change.ChatId == chatId); }

        public void Dispose()
        {
            stop.Cancel();
            try { running.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            Protocol.Dispose();
        }
    }

    // An arrival, then a second one in another conversation that every unarchiver (the server's and each client's)
    // reads only once it is done with the first: the barrier after which nothing more can reach the provider for the
    // first.
    private static async Task ArriveAsync(Host host, string chatId, int readers)
    {
        await host.Feed.Emit(Connected(host.Provider.At));
        await host.Feed.Emit(Arrival(chatId));
        await BarrierAsync(host.Feed, host.Provider, readers);
    }

    private static async Task BarrierAsync(Feed feed, Provider provider, int readers)
    {
        var barrier = "messenger:barrier-" + Guid.NewGuid().ToString("N");
        provider.Add(barrier, "group", archived: false);
        await feed.Emit(Arrival(barrier));
        await Until(() => provider.SettingsReads.GetValueOrDefault(barrier) >= readers, "every unarchiver to read the barrier");
    }

    private static async Task<Host> StartAsync(Host host, params Client[] clients)
    {
        await Within(host.Feed.Started.Task);
        await Until(() => host.Log.SubscriberCount == clients.Length, "every client to subscribe");
        return host;
    }

    // ---- The checks ----

    private static void Categories()
    {
        // The watermarks are the server's own rows: no shared category takes them, so a client's replica never holds or
        // sends one.
        var profile = NotificationIdentity.ProfileOf(LocalKey)!;
        var key = PrivateState.KeyOf(profile, "incoming-unarchive", "messenger:chat");
        Check(!SharedCategories.MayBeShared(key) && SharedCategories.Match(key, profile) is null, "incoming-unarchive is a shared category");
        Console.WriteLine("PASS Host unarchive: the watermarks are the server's own rows, no shared category");
    }

    private static async Task WatermarksSweptAsync()
    {
        // The watermarks a PC kept while it returned conversations itself go at its next launch, every profile's, and
        // nothing else in its store does.
        var store = new MemoryState();
        var state = new PrivateState(store, new Tokens());
        var profile = NotificationIdentity.ProfileOf(LocalKey)!;
        await state.WriteAsync(profile, "incoming-unarchive", "messenger:one", new { Timestamp = DateTimeOffset.UtcNow });
        await state.WriteAsync("another-profile", "incoming-unarchive", "messenger:two", new { Timestamp = DateTimeOffset.UtcNow });
        await state.WriteAsync(profile, "draft", "messenger:one", "kept");
        Check(await state.ForgetCategoryAsync("incoming-unarchive") == 2 && store.Count("incoming-unarchive:") == 0 && store.Count("draft:") == 1);
        Check(await state.ForgetCategoryAsync("incoming-unarchive") == 0);
        var app = File.ReadAllText(Path.Combine(RepositoryRoot(), "src/MessageLink.App/App.xaml.cs"));
        Check(app.Contains("ForgetCategoryAsync(\"incoming-unarchive\")", StringComparison.Ordinal), "the app does not sweep the watermarks at launch");
        Console.WriteLine("PASS A PC's own incoming-unarchive watermarks are swept at launch, every profile's, and nothing else");
    }

    private static async Task TwoClientsGroupAsync()
    {
        var provider = new Provider();
        provider.Add("messenger:group", "group", archived: true);
        using var host = new Host(provider);
        using var a = new Client(host);
        using var b = new Client(host);
        await StartAsync(host, a, b);
        await ArriveAsync(host, "messenger:group", readers: 1);
        await Until(() => a.Heard(RealtimeKind.ChatChanged, "messenger:group") && b.Heard(RealtimeKind.ChatChanged, "messenger:group"), "both clients to hear the change");
        Check(provider.Mutations == 1, $"{provider.Mutations} unarchives reached the provider");
        Check(!provider.Chats["messenger:group"].IsArchived);
        // The one that reached it was the server's, through its journal; neither client asked, and the server logged
        // fixed words only.
        Check(host.Count("^incoming unarchive via=host outcome=done archived=false$") == 1 && host.Count("protocol journal repeat") == 0);
        Check(host.State.Count("incoming-unarchive:") == 1);
        lock (host.Lines)
            foreach (var line in host.Lines.Where(line => line.StartsWith("incoming unarchive", StringComparison.Ordinal)))
                Check(Regex.IsMatch(line, "^incoming unarchive via=host( outcome=(done archived=(true|false)|failed code=[a-z_]+)| skipped=\\d+| (chats )?older_clients=\\d+| merges=unreadable error=[A-Za-z]+)?$"), line);
        Console.WriteLine("PASS Host unarchive: two clients on one host and one arrival in an archived group give one unarchive at the provider, the host's, and both clients hear it");
    }

    private static async Task TwoClientsOneToOneAsync()
    {
        // An archived one-to-one conversation is the server's to return as a group is, once for both clients, which ask
        // nothing themselves; a server with no merges to read takes it too, since none can hold it.
        foreach (var withMerges in new[] { true, false })
        {
            var provider = new Provider();
            provider.Add("messenger:one", "single", archived: true);
            using var shared = new SharedMerges();
            using var host = new Host(provider, merges: withMerges ? shared.Store : null);
            using var a = new Client(host);
            using var b = new Client(host);
            await StartAsync(host, a, b);
            await ArriveAsync(host, "messenger:one", readers: 1);
            await Until(() => a.Heard(RealtimeKind.ChatChanged, "messenger:one") && b.Heard(RealtimeKind.ChatChanged, "messenger:one"), "both clients to hear it returned");
            Check(provider.Mutations == 1 && !provider.Chats["messenger:one"].IsArchived, $"{provider.Mutations} unarchives reached the provider");
            Check(host.Count("^incoming unarchive via=host outcome=done archived=false$") == 1 && host.State.Count("incoming-unarchive:") == 1, "the host did not take it");
        }
        Console.WriteLine("PASS Host unarchive: an archived one-to-one conversation is returned once by the host, with or without merges to read, and both clients hear it");
    }

    private static async Task UnnamedArrivalAsync()
    {
        // An event whose ids cannot name the arrival is not asked for: it is left to the next
        // arrival, and counted.
        var provider = new Provider();
        provider.Add("messenger:one", "single", archived: true);
        var lines = new List<string>();
        var asked = 0;
        var unarchiver = new IncomingMessageUnarchiver(provider, provider, new PrivateState(new MemoryState(), new Tokens()))
        {
            Submit = (_, _, _) => { asked++; return Task.FromResult(provider.Chats["messenger:one"]); },
            Log = line => lines.Add(line),
        };
        await unarchiver.ObserveAsync(Connected(provider.At), default);
        Check(!await unarchiver.ObserveAsync(new RealtimeEvent(RealtimeKind.MessageChanged, "messenger:one", ["", " "], IsNewMessage: true), default));
        Check(!await unarchiver.ObserveAsync(new RealtimeEvent(RealtimeKind.MessageChanged, "messenger:one", [new string('x', 1000)], IsNewMessage: true), default));
        Check(asked == 0 && provider.Mutations == 0 && lines.SequenceEqual(["incoming unarchive unnamed n=1", "incoming unarchive unnamed n=2"]), string.Join(" | ", lines));
        Check(await unarchiver.ObserveAsync(Arrival("messenger:one"), default) is false && asked == 1, "a named arrival was not asked for");
        Console.WriteLine("PASS Host unarchive: an arrival whose event names no usable message is not asked for, and is counted");
    }

    // A server's shared state holding the clients' merges, in a folder of its own.
    private sealed class SharedMerges : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "messages-unarchive-" + Guid.NewGuid().ToString("N"));
        private static readonly string Profile = NotificationIdentity.ProfileOf(LocalKey)!;
        public SharedStateStore Store { get; }

        public SharedMerges()
        {
            Directory.CreateDirectory(folder);
            Store = new SharedStateStore(Path.Combine(folder, SharedStateStore.FileName), new ProtocolTransportChecks.ClientProtector());
            Store.Attach(null, _ => Task.FromResult<string?>(Profile));
        }

        // The row a client's MergedConversations writes, as it writes it.
        public Task MergeAsync(params ChatSummary[] members) => MergeAsync(false, members);
        public Task MergeAsync(bool archived, params ChatSummary[] members) => Write(new MergedConversation("merged:shared", "Person", members, Archived: archived));
        public Task Write(object row) => Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
            [new SharedWrite(SharedCategories.KeyOf(Profile, SharedCategories.Merges, SharedCategories.MergesRow),
                System.Text.Json.JsonSerializer.SerializeToElement(row is MergedConversation one ? new[] { one } : row))]));

        // The merge as the row holds it now.
        public async Task<MergedConversation?> MergeNowAsync() =>
            (await Store.GetAsync(new StateGetParams([SharedCategories.KeyOf(Profile, SharedCategories.Merges, SharedCategories.MergesRow)]))).Rows.SingleOrDefault()?.Value is { } value
                ? System.Text.Json.JsonSerializer.Deserialize<MergedConversation[]>(value.GetRawText())?.SingleOrDefault() : null;

        // A chat preference row as a client's replica writes it (LocalChatPreferenceStore's entry), and whether it is there now.
        public string PreferenceKey(string chatId, string setting) => SharedRows.ChatPreferenceKey(Profile, chatId, setting);
        public Task PreferAsync(string chatId, string setting, DateTimeOffset? at = null) => Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
            [new SharedWrite(PreferenceKey(chatId, setting), System.Text.Json.JsonSerializer.SerializeToElement(
                new LocalChatPreferenceStore.Entry(1, true, At: at?.ToUnixTimeMilliseconds()), LocalChatPreferenceStore.Writing))]));
        public async Task<bool> PreferredAsync(string chatId, string setting) =>
            (await Store.GetAsync(new StateGetParams([PreferenceKey(chatId, setting)]))).Rows.SingleOrDefault() is { Deleted: false, Value: not null };

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    private static async Task ArchivedMergeWithNoClientAsync()
    {
        // Every message reaches the server first, and the merges are its rows: a message to an archived merge returns
        // the merge to the inbox with no client running, as a group or a one-to-one conversation is returned. Its
        // members stay as they are on their services, so the provider is asked nothing.
        var provider = new Provider();
        var one = provider.Add("messenger:one", "single", archived: false);
        var other = provider.Add("messenger:other", "single", archived: false);
        using var shared = new SharedMerges();
        await shared.MergeAsync(archived: true, one, other);
        using var host = new Host(provider, merges: shared.Store);
        // As a server runs its log, with nobody connected.
        host.Log.Start();
        await Within(host.Feed.Started.Task);
        await ArriveAsync(host, "messenger:one", readers: 1);
        await Until(() => shared.MergeNowAsync().Result is { Archived: false }, "the server to return the merge");
        Check(provider.Mutations == 0 && (await shared.MergeNowAsync())!.Members.Length == 2, $"{provider.Mutations} unarchives");
        // Once: the same arrival again leaves the merge as a person left it since.
        await shared.MergeAsync(archived: true, one, other);
        await host.Feed.Emit(Arrival("messenger:one"));
        await BarrierAsync(host.Feed, host.Provider, 1);
        Check((await shared.MergeNowAsync())!.Archived, "a replayed arrival returned the merge again");
        Console.WriteLine("PASS Host unarchive: a message to an archived merge returns the merge to the inbox with no client connected, once, asking the provider nothing");
    }

    private static async Task ArchivedHereWithNoClientAsync()
    {
        // Instagram cannot archive from here, so Message Link keeps its archive as a shared row. The server lifts it when a
        // message arrives, with no client running, held to the arrival's time: a reply in Instagram before any client reads
        // the conversation leaves it in the inbox, and a later archive by the person is never undone.
        var provider = new Provider();
        var chat = provider.Add("instagram:account:one", "single", archived: false);
        using var shared = new SharedMerges();
        await shared.PreferAsync(chat.Id, "Archived", provider.At.AddMinutes(-5));
        await shared.PreferAsync(chat.Id, "Pinned");
        using (var host = new Host(provider, merges: shared.Store))
        {
            host.Log.Start();
            await Within(host.Feed.Started.Task);
            await host.Feed.Emit(Connected(provider.At) with { Scope = "instagram:" });
            await ArriveAsync(host, chat.Id, readers: 1);
            await Until(() => !shared.PreferredAsync(chat.Id, "Archived").Result, "the server to lift the archive kept here");
            Check(provider.Mutations == 0, $"{provider.Mutations} unarchives asked of the service");
            // Judged from memory: resolving could read the conversation from the service.
            Check(provider.Peeked.Contains(chat.Id) && !provider.Resolved.Contains(chat.Id), "the arrival was resolved rather than found in memory");
            Check(await shared.PreferredAsync(chat.Id, "Pinned"), "the pin went with the archive");
            Check(host.Count("incoming unarchive via=host here=lifted") == 1, "no line for the lift");
            // The person archives it again: the same arrival again changes nothing.
            await shared.PreferAsync(chat.Id, "Archived", provider.At.AddMinutes(1));
            await host.Feed.Emit(Arrival(chat.Id));
            await BarrierAsync(host.Feed, host.Provider, 1);
            Check(await shared.PreferredAsync(chat.Id, "Archived"), "a replayed arrival lifted the archive again");
        }
        // Nor after a restart that forgot the watermark: the arrival is older than the archive, so the archive stays.
        using (var host = new Host(provider, merges: shared.Store))
        {
            host.Log.Start();
            await Within(host.Feed.Started.Task);
            await host.Feed.Emit(Connected(provider.At) with { Scope = "instagram:" });
            await ArriveAsync(host, chat.Id, readers: 1);
            Check(await shared.PreferredAsync(chat.Id, "Archived"), "a replay after a restart undid a later archive");
            Check(host.Count("incoming unarchive via=host here=unchanged") == 1, "no line for the archive left alone");
        }
        // A conversation not archived here resolves no message, so its service is asked nothing for it.
        var open = provider.Add("instagram:account:two", "single", archived: false);
        using (var host = new Host(provider, merges: shared.Store))
        {
            host.Log.Start();
            await Within(host.Feed.Started.Task);
            await host.Feed.Emit(Connected(provider.At) with { Scope = "instagram:" });
            await ArriveAsync(host, open.Id, readers: 1);
            Check(!provider.Resolved.Contains(open.Id) && !provider.Peeked.Contains(open.Id), "a message looked up in a conversation not archived here");
        }
        Console.WriteLine("PASS Host unarchive: a message to an Instagram conversation archived here lifts that archive with no client connected, once, never over a later archive");
    }

    private static async Task MergeArrivalsAsync()
    {
        // A merge in the inbox with no manual sending choice: an arrival changes nothing in it, so no message is resolved
        // (for Instagram that would be a budgeted read).
        var provider = new Provider();
        var one = provider.Add("messenger:one", "single", archived: false);
        var other = provider.Add("messenger:other", "single", archived: false);
        using (var shared = new SharedMerges())
        {
            await shared.MergeAsync(archived: false, one, other);
            using var host = new Host(provider, merges: shared.Store);
            host.Log.Start();
            await Within(host.Feed.Started.Task);
            await ArriveAsync(host, "messenger:one", readers: 1);
            Check(!provider.Resolved.Contains("messenger:one") && provider.Mutations == 0, "a message was resolved for a merge with nothing to change");
            // A manual Send using choice on one service ends when a newer text arrives on another, archived or not: the
            // server sees every arrival, so the choice goes with every app closed too.
            await shared.Write(new MergedConversation("merged:shared", "Person", [one, other], SendingRoute: new(one.Id, provider.At.AddMinutes(-1))));
            await host.Feed.Emit(Arrival("messenger:other", "m-newer"));
            await Until(() => shared.MergeNowAsync().Result is { SendingRoute: null }, "the server to end the choice");
            Check((await shared.MergeNowAsync()) is { Archived: false } && provider.Mutations == 0);
        }
        // Merges that cannot be read leave a one-to-one arrival alone, and never hold back a group, which no merge holds.
        var groups = new Provider();
        groups.Add("messenger:group", "group", archived: true);
        groups.Add("messenger:alone", "single", archived: true);
        using (var shared = new SharedMerges())
        {
            await shared.Write("not merges");
            using var host = new Host(groups, merges: shared.Store);
            host.Log.Start();
            await Within(host.Feed.Started.Task);
            await ArriveAsync(host, "messenger:group", readers: 1);
            await host.Feed.Emit(Arrival("messenger:alone"));
            await BarrierAsync(host.Feed, groups, 1);
            Check(!groups.Chats["messenger:group"].IsArchived && groups.Chats["messenger:alone"].IsArchived && groups.Mutations == 1, $"{groups.Mutations} unarchives");
        }
        Console.WriteLine("PASS Host unarchive: a merge an arrival changes nothing in resolves no message, a newer text ends a merge's Send using choice on the server, and unreadable merges hold back no group");
    }

    private static async Task ArrivalNoticeAsync()
    {
        // The push to a phone and the PC's own notification judge an arrival by one rule (ArrivalNotice): archived
        // never quiets it, since the server returns it to the inbox; muted, spam and snoozed do; a merge's settings
        // stand in for its member's, a timed mute only until its end.
        var now = DateTimeOffset.UtcNow;
        var provider = new Provider();
        var plain = provider.Add("messenger:plain", "single", false);
        var merges = new MergedConversations(new PrivateState(new MemoryState(), new Tokens()));
        await merges.EnsureLoadedAsync();
        var member = provider.Add("messenger:member", "single", false);
        var id = await merges.MergeAsync("Person", [member, provider.Add("messenger:other", "single", false)]);
        ArrivalQuiet? Judged(ChatSummary chat, MergedConversation? group) => ArrivalNotice.Quiet(ArrivalNotice.Announced(chat, merges, group, now), now);
        Check(Judged(plain, null) is null && Judged(plain with { IsArchived = true }, null) is null);
        Check(Judged(plain with { IsMuted = true }, null) == ArrivalQuiet.Muted && Judged(plain with { IsSpam = true }, null) == ArrivalQuiet.Spam);
        Check(Judged(plain with { SnoozedUntil = now.AddHours(1) }, null) == ArrivalQuiet.Snoozed && Judged(plain with { SnoozedUntil = now.AddHours(-1) }, null) is null);
        Check(Judged(plain with { MemberChatIds = ["messenger:x"] }, null) == ArrivalQuiet.Member);
        foreach (var (change, expected) in new (Func<MergedConversation, MergedConversation>, ArrivalQuiet?)[]
        {
            (group => group with { Archived = true }, null),
            (group => group with { Archived = false, Muted = true, MutedUntil = null }, ArrivalQuiet.Muted),
            (group => group with { Muted = true, MutedUntil = now.AddHours(1) }, ArrivalQuiet.Muted),
            (group => group with { Muted = true, MutedUntil = now.AddHours(-1) }, null),
            (group => group with { Muted = false, MutedUntil = null, SnoozedUntil = now.AddHours(1) }, ArrivalQuiet.Snoozed),
        })
        {
            await merges.SetAsync(id, change);
            Check(Judged(member with { IsMuted = true }, merges.Find(id)) == expected, $"a merge judged {Judged(member, merges.Find(id))}, not {expected}");
        }
        // Both judges ask it, and neither keeps a word of its own on the shared state.
        string Read(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));
        var push = Read("src/MessageLink.Server.Network/PushNotifier.cs");
        var pc = Read("src/MessageLink.Presentation/Services/NotificationObserver.cs");
        Check(push.Contains("ArrivalNotice.Announced(", StringComparison.Ordinal) && push.Contains("ArrivalNotice.Quiet(", StringComparison.Ordinal)
            && pc.Contains("ArrivalNotice.Announced(", StringComparison.Ordinal) && pc.Contains("ArrivalNotice.Quiet(", StringComparison.Ordinal)
            && !pc.Contains("ShownUnread.Of(chat).Silenced", StringComparison.Ordinal) && !push.Contains("chat.IsMuted || chat.IsArchived", StringComparison.Ordinal),
            "a judge decides the shared state by a rule of its own");
        Console.WriteLine("PASS The push and the PC judge an arrival by one rule: archived is announced, muted, spam and snoozed are not, and a merge's mute and snooze stand in for its member's");
    }

    private static async Task NotificationAsync()
    {
        // The server is still asking the provider (held here) when the client decides the arrival's notification: the
        // conversation is archived on the service at that moment, and the arrival is notified anyway, since the server
        // is returning it to the inbox. A group and a one-to-one conversation alike.
        foreach (var (id, type) in new[] { ("messenger:group", "group"), ("messenger:one", "single") })
        {
            var provider = new Provider { At = DateTimeOffset.UtcNow.AddSeconds(5) };
            provider.Add(id, type, archived: true);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.DuringMutation = token => release.Task.WaitAsync(token);
            using var host = new Host(provider);
            using var client = new Client(host, notifies: true);
            await StartAsync(host, client);
            await host.Feed.Emit(Connected(provider.At));
            await host.Feed.Emit(Arrival(id));
            await Until(() => Volatile.Read(ref client.Presenter.Shown) == 1, "the notification");
            Check(provider.Chats[id].IsArchived, "the host had already unarchived it");
            release.TrySetResult();
            await Until(() => !provider.Chats[id].IsArchived && client.Heard(RealtimeKind.ChatChanged, id), "the host's unarchive");
            Check(provider.Mutations == 1 && client.Presenter.Shown == 1, type);
        }
        // An archived merge: notified as the inbox will show it once the server returns it.
        var merged = new Provider { At = DateTimeOffset.UtcNow.AddSeconds(5) };
        var one = merged.Add("messenger:one", "single", archived: false);
        var other = merged.Add("messenger:other", "single", archived: false);
        using var third = new Host(merged);
        using var reader = new Client(third, notifies: true);
        await StartAsync(third, reader);
        var merge = await reader.Merges.MergeAsync("Person", [one, other]);
        await reader.Merges.SetAsync(merge, group => group with { Archived = true });
        await third.Feed.Emit(Connected(merged.At));
        await third.Feed.Emit(Arrival("messenger:one"));
        await Until(() => Volatile.Read(ref reader.Presenter.Shown) == 1, "the merge's notification");
        Console.WriteLine("PASS Host unarchive: an arrival in an archived group, one-to-one conversation or merge the host is returning to the inbox is notified");
    }

    private static async Task NeverHoldsFeedAsync()
    {
        // The provider's settings read hangs. The providers' events still all go on at once; the unarchive's queue
        // drops what does not fit and says how many.
        var provider = new Provider();
        provider.Add("messenger:one", "single", archived: true);
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.BeforeSettings = token => hang.Task.WaitAsync(token);
        var lines = new List<string>();
        var passed = 0;
        using var stop = new CancellationTokenSource();
        var feed = new Feed();
        var running = ServerIncomingUnarchive.Over(feed, provider, provider, new OperationJournal(),
                new ServerUnarchive(new PrivateState(new MemoryState(), new Tokens())), line => { lock (lines) lines.Add(line); })
            .RunAsync((_, _) => { Interlocked.Increment(ref passed); return Task.CompletedTask; }, stop.Token);
        await Within(feed.Started.Task);
        await feed.Emit(Connected(provider.At));
        var emitting = Task.Run(async () => { for (var i = 0; i < 300; i++) await feed.Emit(Arrival("messenger:one", "m" + i)); });
        await Within(emitting);
        Check(passed == 301, $"{passed} events went on");
        provider.BeforeSettings = null;
        hang.TrySetResult();
        // Room again: the next event that fits reports the drops.
        await UntilProdded(() => { lock (lines) return lines.Any(line => Regex.IsMatch(line, "^incoming unarchive via=host skipped=\\d+$")); },
            "the drop count", () => feed.Emit(Arrival("messenger:other-" + Guid.NewGuid().ToString("N"))));
        stop.Cancel();
        try { await Within(running); } catch (OperationCanceledException) { }
        Console.WriteLine("PASS Host unarchive: a hung provider read never holds the providers' feed (the unarchive's queue drops and counts)");
    }

    // Until, prodding between looks (an event that lets the feed report).
    private static Task UntilProdded(Func<bool> condition, string what, Func<Task> prod) =>
        Until(async () =>
        {
            if (condition()) return true;
            await prod();
            return false;
        }, what);

    private static async Task RestartBeforeSubmitAsync()
    {
        // The server stops after its watermark is written and before it asks: started again, the same arrival is not
        // asked for.
        var provider = new Provider();
        provider.Add("messenger:group", "group", archived: true);
        var state = new MemoryState();
        using (var stop = new CancellationTokenSource())
        {
            state.OnWrite = key => { if (key.StartsWith("incoming-unarchive:", StringComparison.Ordinal)) stop.Cancel(); };
            var feed = new Feed();
            var running = ServerIncomingUnarchive.Over(feed, provider, provider, new OperationJournal(),
                    new ServerUnarchive(new PrivateState(state, new Tokens())), _ => { })
                .RunAsync((_, _) => Task.CompletedTask, stop.Token);
            await Within(feed.Started.Task);
            await feed.Emit(Connected(provider.At));
            await feed.Emit(Arrival("messenger:group"));
            try { await Within(running); } catch (OperationCanceledException) { }
        }
        state.OnWrite = null;
        Check(provider.Mutations == 0 && state.Count("incoming-unarchive:") == 1, "the first run asked, or wrote no watermark");

        using var host = new Host(provider, state);
        using var client = new Client(host);
        await StartAsync(host, client);
        await ArriveAsync(host, "messenger:group", readers: 1);
        Check(provider.Mutations == 0 && provider.Chats["messenger:group"].IsArchived, "the restarted host asked again");
        Console.WriteLine("PASS Host unarchive: a host stopped between its watermark and its ask does not ask after a restart");
    }

    private static async Task JournalAnswersRepeatAsync()
    {
        // The server dies while the provider is being asked. Its journal had recorded the ask as started; reopened, it
        // says outcome_unknown. Even with the watermark gone (the second guard alone), the same arrival is answered
        // from the journal and never asked again.
        var provider = new Provider { DuringMutation = token => Task.Delay(Timeout.Infinite, token) };
        provider.Add("messenger:group", "group", archived: true);
        var state = new MemoryState();
        var store = new MemoryJournal();
        var died = new MemoryJournal();
        using (var stop = new CancellationTokenSource())
        {
            var feed = new Feed();
            var running = ServerIncomingUnarchive.Over(feed, provider, provider, new OperationJournal(store: store),
                    new ServerUnarchive(new PrivateState(state, new Tokens())), _ => { })
                .RunAsync((_, _) => Task.CompletedTask, stop.Token);
            await Within(feed.Started.Task);
            await feed.Emit(Connected(provider.At));
            await feed.Emit(Arrival("messenger:group"));
            await Within(provider.MutationStarted.Task);
            // What the disk held at the moment of the crash.
            died.Blob = store.Blob;
            stop.Cancel();
            try { await Within(running); } catch (OperationCanceledException) { }
        }
        Check(provider.Mutations == 1 && died.Blob is not null);
        provider.DuringMutation = null;

        state.Clear("incoming-unarchive:");
        var lines = new List<string>();
        using (var stop = new CancellationTokenSource())
        {
            var feed = new Feed();
            var running = ServerIncomingUnarchive.Over(feed, provider, provider, new OperationJournal(store: died),
                    new ServerUnarchive(new PrivateState(state, new Tokens())), line => { lock (lines) lines.Add(line); })
                .RunAsync((_, _) => Task.CompletedTask, stop.Token);
            await Within(feed.Started.Task);
            await feed.Emit(Connected(provider.At));
            await feed.Emit(Arrival("messenger:group"));
            await Until(() => { lock (lines) return lines.Count > 0; }, "the replay's outcome");
            stop.Cancel();
            try { await Within(running); } catch (OperationCanceledException) { }
        }
        Check(provider.Mutations == 1, $"{provider.Mutations} unarchives reached the provider");
        Check(lines.SequenceEqual(["incoming unarchive via=host outcome=failed code=outcome_unknown"]), string.Join(" | ", lines));
        Console.WriteLine("PASS Host unarchive: an ask the host died during is outcome_unknown after the restart, and a replay is answered from the journal, never asked again");
    }

    private static void Composition()
    {
        string Clean(string path) => Regex.Replace(File.ReadAllText(Path.Combine(RepositoryRoot(), path)), "//[^\\r\\n]*", "");
        // The window runs no unarchiver: every message reaches the server first, which returns every archived
        // conversation and merge (ServerIncomingUnarchive). It hears the events and judges their notifications alone.
        var app = Clean("src/MessageLink.App/App.xaml.cs") + Clean("src/MessageLink.App/App.Protocol.cs");
        Check(!app.Contains("IncomingMessageUnarchiver", StringComparison.Ordinal) && app.Contains("new NotificationRealtimeFeed(", StringComparison.Ordinal),
            "the window returns conversations to the inbox itself");
        // The server says it does, for apps installed from before, whenever it runs it.
        Check(Clean("src/MessageLink.Server/ProtocolServer.cs") is var host && host.Contains("unarchivesChats = true;", StringComparison.Ordinal)
            && host.Contains("UnarchivesChats: unarchivesChats,", StringComparison.Ordinal));
        // A server given a shared state and an identity reads the merges for its unarchive; the two servers give both.
        Check(host.Contains("Merges = new SharedMergeMembership(rows),", StringComparison.Ordinal));
        // Only the two servers give their host one; the app hosts nothing.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(RepositoryRoot(), file).Replace('\\', '/');
            if (Clean(name).Contains("new ServerUnarchive(", StringComparison.Ordinal))
                Check(name is "src/MessageLink.Server/Composition/ServerComposition.cs", name + " gives a host the incoming unarchive");
        }
        // Both servers' servers are given it, over the server's own state.db rows: asked of the composed servers
        // (ServerCompositionChecks).
        // Left alone, the unarchiver has no merges and asks the settings port itself.
        var plain = new IncomingMessageUnarchiver(new Provider(), new Provider(), new PrivateState(new MemoryState(), new Tokens()));
        Check(plain.MergeOf is null && plain.MergeArrived is null && plain.Submit is null);
        Console.WriteLine("PASS Host unarchive: only the servers run it, the window runs none, and the plain unarchiver has no merges");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
