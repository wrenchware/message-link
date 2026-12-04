using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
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
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    public static async Task RunAsync()
    {
        Categories();
        await TwoClientsGroupAsync();
        await TwoClientsOneToOneAsync();
        await DifferentHistoriesAsync();
        await HostWithoutMergesAsync();
        await HostAndClientBothTakeAsync();
        await DifferentResolutionsAsync();
        await UnnamedArrivalAsync();
        await MergesStayWithClientsAsync();
        await HostTakesOneToOneAsync();
        await SharedMergeStaysWithClientsAsync();
        await OlderClientKeepsOneToOneAsync();
        await NotificationAsync();
        await NewClientOldHostAsync();
        await OldClientNewHostAsync();
        await NeverHoldsFeedAsync();
        await RestartBeforeSubmitAsync();
        await JournalAnswersRepeatAsync();
        Composition();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerUnarchiveChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException("Waited too long for " + what);
            await Task.Delay(5);
        }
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
    private sealed class Provider : IChatSettingsBackend, IMessageSender, IChatReader
    {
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
            return new ChatSettings(Chats[chatId], true);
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

        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            FailOnce.TryRemove(messageId, out _) ? Task.FromException<ChatMessage>(new InvalidOperationException("unavailable"))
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
        public ConnectionRoster Roster { get; } = new();
        public EventLog Log { get; }
        public MemoryState State { get; }
        private readonly int highest;

        /// <param name="unarchives">A server of protocol 4; false is one from before it, which runs no unarchive and
        /// speaks <paramref name="highest"/>.</param>
        /// <param name="merges">The server's shared state, whose merges row it reads, as ProtocolServer.Create gives a
        /// server's; without one it takes groups alone, as at protocol 4.</param>
        public Host(Provider provider, MemoryState? state = null, bool unarchives = true, int highest = ProtocolVersion.Current, SharedStateStore? merges = null)
        {
            Provider = provider;
            State = state ?? new MemoryState();
            this.highest = highest;
            Journal = new OperationJournal(log: Add);
            // As ProtocolServer.Create composes a server's: the incoming unarchive in the log's source, asking through
            // the server's one journal.
            var options = new ServerUnarchive(new PrivateState(State, new Tokens()),
                Merges: merges is null ? null : new SharedMergeMembership(merges));
            Log = new EventLog(unarchives ? ServerIncomingUnarchive.Over(Feed, provider, provider, Journal, Roster, options, Add) : Feed);
            // The state a client reads before any event, saying what ProtocolServer.Create's would: the server takes
            // one-to-one conversations when it reads merges.
            Log.AppendState(new ServerState([], new(false, false, false, MessengerEncryption.Unknown), new(false, false, null, null),
                new(false, false, false, false, null, null, false), [], [], new ServerLimits(UnarchivesChats: unarchives && options.Merges is not null),
                new TypingState(), new AccountRevisions()));
        }

        public void Add(string line) { lock (Lines) Lines.Add(line); }
        public int Count(string pattern) { lock (Lines) return Lines.Count(line => Regex.IsMatch(line, pattern)); }

        public Task<IFrameChannel> Connect(CancellationToken cancellationToken)
        {
            var (client, server) = LoopbackChannel.CreateInProcessPair();
            var services = new ProtocolServices(Events: Log, Settings: Provider, Sender: Provider, Chats: Provider, Connections: Roster);
            _ = new ProtocolDispatcher(server, services, "0.0.0-test", null, Add, Journal) { HighestProtocol = highest }.Start();
            return Task.FromResult(client);
        }

        public void Dispose() => Log.Dispose();
    }

    // A client of a server as App.Protocol.cs composes one (or, with protocol 3, as the app before protocol 4, which
    // did everything itself with a new id).
    private sealed class Client : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task running;
        private readonly List<RealtimeEvent> heard = [];
        public ProtocolClient Protocol { get; }
        public MergedConversations Merges { get; }
        public Presenter Presenter { get; } = new();

        /// <param name="takes">In place of the app's rule, for a moment the rule cannot be made to show here (an
        /// unmerge on its way, which ServerMayHold gives the client while the server may already have it).</param>
        public Client(Host host, int protocol = ProtocolVersion.Current, bool notifies = false, Func<ChatSummary, bool>? takes = null)
        {
            // The host stands in for older servers too (highest), for the split the server's own rule replaces.
            Protocol = new ProtocolClient(host.Connect, "0.0.0-test", protocol: protocol, minProtocol: ProtocolVersion.Minimum)
            { ReconnectDelay = TimeSpan.FromMilliseconds(5), CallRetryInterval = TimeSpan.FromMilliseconds(5) };
            var cache = new ServerStateCache();
            var proxy = new MessagingProxy(Protocol, cache);
            var tokens = new Tokens();
            var state = new PrivateState(new MemoryState(), tokens);
            Merges = new MergedConversations(state);
            var unarchiver = protocol < ProtocolVersion.ServerUnarchives
                ? new IncomingMessageUnarchiver(proxy, proxy, state, merges: Merges)
                : new IncomingMessageUnarchiver(proxy, proxy, state, merges: Merges)
                {
                    Takes = takes ?? (chat => Protocol.Version is var version
                        && (IncomingUnarchiveSplit.ClientTakes(ProtocolVersion.ServerUnarchivesAt(version), ProtocolVersion.ServerUnarchivesChatsFor(version, cache.Limits), chat)
                            || Merges.ServerMayHold(chat.Id))),
                    Submit = (chatId, attempt, cancellationToken) => proxy.UnarchiveAsync(attempt, chatId, cancellationToken),
                };
            var observer = notifies ? new NotificationObserver(proxy, proxy, new Reads(), tokens, new NotificationStore(), Presenter,
                new NotificationPreferences { Enabled = true, WindowFocused = false, RequireUnreadSnapshot = false }, Merges) : null;
            running = new NotificationRealtimeFeed(new RealtimeFeedProxy(Protocol, cache) { RetryDelay = TimeSpan.FromMilliseconds(20) }, observer, unarchiver)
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
        await host.Feed.Started.Task.WaitAsync(Patience);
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
        // Only a type that says group is outside every merge; a one-to-one, a missing or an unknown type might be in
        // one.
        var provider = new Provider();
        Check(MergedConversations.NeverMember(provider.Add("messenger:g", "group", false)));
        foreach (var type in new[] { "single", "", "channel", null })
            Check(!MergedConversations.NeverMember(provider.Add("messenger:x", type!, false)), "type " + (type ?? "null"));
        // The split: the server takes groups, and from version 5 the one-to-one conversations no shared merge holds; a
        // client takes the rest (its merges always, which never reach this test), one-to-one conversations too from a
        // server of version 4, and all of it from an older one.
        var group = provider.Add("messenger:g", "group", false);
        var one = provider.Add("messenger:o", "single", false);
        Check(IncomingUnarchiveSplit.ServerTakes(group) && !IncomingUnarchiveSplit.ServerTakes(one));
        Check(IncomingUnarchiveSplit.ServerTakes(group, takesChats: true, inMerge: true) && IncomingUnarchiveSplit.ServerTakes(one, takesChats: true, inMerge: false)
            && !IncomingUnarchiveSplit.ServerTakes(one, takesChats: true, inMerge: true) && !IncomingUnarchiveSplit.ServerTakes(one, takesChats: false, inMerge: false));
        Check(!IncomingUnarchiveSplit.ClientTakes(true, true, group) && !IncomingUnarchiveSplit.ClientTakes(true, true, one));
        Check(!IncomingUnarchiveSplit.ClientTakes(true, false, group) && IncomingUnarchiveSplit.ClientTakes(true, false, one));
        Check(IncomingUnarchiveSplit.ClientTakes(false, false, group) && IncomingUnarchiveSplit.ClientTakes(false, false, one));
        Check(ProtocolVersion.ServerUnarchivesAt(4) && ProtocolVersion.ServerUnarchivesAt(null) && !ProtocolVersion.ServerUnarchivesAt(3) && !ProtocolVersion.ServerUnarchivesAt(1));
        Check(ProtocolVersion.ServerUnarchivesChatsAt(5) && ProtocolVersion.ServerUnarchivesChatsAt(null) && !ProtocolVersion.ServerUnarchivesChatsAt(4)
            && !ProtocolVersion.ServerUnarchivesChatsAt(3));
        // One-to-one conversations go by what the server says it does, not by its version alone; a server that says
        // nothing (older, or no merges) takes none.
        var says = new ServerLimits(UnarchivesChats: true);
        Check(ProtocolVersion.ServerUnarchivesChatsFor(ProtocolVersion.Current, says) && ProtocolVersion.ServerUnarchivesChatsFor(null, says)
            && !ProtocolVersion.ServerUnarchivesChatsFor(ProtocolVersion.Current, new ServerLimits()) && !ProtocolVersion.ServerUnarchivesChatsFor(4, says));
        Check(System.Text.Json.JsonSerializer.Deserialize<ServerLimits>("{\"batchItemLimit\":10}", ProtocolJson.Options) is { UnarchivesChats: false },
            "a host from before the flag reads as one that takes one-to-one conversations");
        Console.WriteLine("PASS Host unarchive: the watermarks are no shared category, only a group type is outside every merge, groups split by the connection's version and one-to-one conversations by the host's own word");
    }

    private static async Task TwoClientsGroupAsync()
    {
        var provider = new Provider();
        provider.Add("messenger:group", "group", archived: true);
        using var host = new Host(provider);
        using var a = new Client(host);
        using var b = new Client(host);
        await StartAsync(host, a, b);
        await ArriveAsync(host, "messenger:group", readers: 3);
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
        // At protocol 4 the server leaves a one-to-one conversation (it cannot see merges) and each client takes it;
        // their asks carry the same id, so the server's journal makes them one.
        var provider = new Provider();
        provider.Add("messenger:one", "single", archived: true);
        using var host = new Host(provider);
        using var a = new Client(host, protocol: 4);
        using var b = new Client(host, protocol: 4);
        await StartAsync(host, a, b);
        await ArriveAsync(host, "messenger:one", readers: 3);
        await Until(() => a.Heard(RealtimeKind.ChatChanged, "messenger:one") && b.Heard(RealtimeKind.ChatChanged, "messenger:one"), "both clients to return it");
        Check(provider.Mutations == 1 && !provider.Chats["messenger:one"].IsArchived, $"{provider.Mutations} unarchives reached the provider");
        Check(host.Count("^incoming unarchive via=host outcome=") == 0 && host.State.Count("incoming-unarchive:") == 0, "the host took a one-to-one conversation");
        Check(host.Count("^protocol journal repeat") == 1, "the second client's ask was not answered from the journal");
        // Seen once, the conversation is not read by the server again.
        var reads = provider.SettingsReads["messenger:one"];
        await host.Feed.Emit(Arrival("messenger:one", "m2"));
        await BarrierAsync(host.Feed, provider, 3);
        Check(provider.SettingsReads["messenger:one"] == reads + 2, "the host read a known one-to-one conversation again");
        Console.WriteLine("PASS Host unarchive: at protocol 4 an archived one-to-one conversation is returned by its clients, and two clients' asks for one arrival reach the provider once");
    }

    private static async Task DifferentHistoriesAsync()
    {
        // At protocol 4, where clients take one-to-one conversations: client A heard an earlier message at the same
        // moment (and returned the conversation for it), B was not connected then. A later arrival
        // at that moment leaves A with a watermark of both ids and B with one; the asks for it still carry one id, so
        // one reaches the provider.
        var provider = new Provider();
        provider.Add("messenger:one", "single", archived: true);
        using var host = new Host(provider);
        using var a = new Client(host, protocol: 4);
        await StartAsync(host, a);
        await ArriveAsync(host, "messenger:one", readers: 2);
        await Until(() => a.Heard(RealtimeKind.ChatChanged, "messenger:one"), "A to return it for the first message");
        Check(provider.Mutations == 1);
        provider.Chats["messenger:one"] = provider.Chats["messenger:one"] with { IsArchived = true };
        // The first ask is held until both clients have read the conversation as archived (two reads so far, the
        // server's and A's, and one each now), so both ask rather than one finding it already returned.
        provider.DuringMutation = token => Until(() => provider.SettingsReads["messenger:one"] >= 4, "both clients to read it archived").WaitAsync(token);

        using var b = new Client(host, protocol: 4);
        await Until(() => host.Log.SubscriberCount == 2, "B to subscribe");
        // The provider's connection as both now know it, older than the shared moment, so neither takes the next
        // arrival for backfill.
        await host.Feed.Emit(Connected(provider.At));
        await host.Feed.Emit(Arrival("messenger:one", "m2"));
        await BarrierAsync(host.Feed, provider, 3);
        await Until(() => b.Heard(RealtimeKind.ChatChanged, "messenger:one"), "B to return it");
        // One ask for the second arrival (the first was a different arrival and stayed its own), answered once and
        // repeated once from the journal.
        Check(provider.Mutations == 2, $"{provider.Mutations} unarchives reached the provider");
        Check(host.Count("^protocol journal repeat") == 1, "the two clients' asks for one arrival carried different ids");
        Console.WriteLine("PASS Host unarchive: two clients that heard different earlier messages ask for one arrival under one id, so it reaches the provider once");
    }

    private static async Task HostWithoutMergesAsync()
    {
        // A server of this version that cannot read the merges (no shared state, or no identity) takes groups alone,
        // and says so in its state: its clients take the one-to-one conversations, so an archived one is returned
        // rather than left to a server that never will.
        var provider = new Provider();
        provider.Add("messenger:one", "single", archived: true);
        using var host = new Host(provider);
        using var client = new Client(host);
        await StartAsync(host, client);
        await Until(() => client.Protocol.Version == ProtocolVersion.Current, "the client to connect");
        await ArriveAsync(host, "messenger:one", readers: 2);
        await Until(() => client.Heard(RealtimeKind.ChatChanged, "messenger:one"), "the client to return it");
        Check(provider.Mutations == 1 && !provider.Chats["messenger:one"].IsArchived && host.Count("^incoming unarchive via=host outcome=") == 0, $"{provider.Mutations} unarchives");
        Console.WriteLine("PASS Host unarchive: a host that cannot read the merges leaves one-to-one conversations to its clients, whatever its version, and they return them");
    }

    private static async Task HostAndClientBothTakeAsync()
    {
        // A window where a client still takes a conversation whose unmerge it made (ServerMayHold) while the
        // server, which already holds the unmerge, takes it too. Both ask for the one arrival under the same id, so the
        // server's journal makes the two asks one.
        var provider = new Provider();
        provider.Add("messenger:one", "single", archived: true);
        // Held until both have read it archived, so both ask rather than one finding it returned.
        provider.DuringMutation = token => Until(() => provider.SettingsReads["messenger:one"] >= 2, "both to read it archived").WaitAsync(token);
        using var shared = new SharedMerges();
        using var host = new Host(provider, merges: shared.Store);
        using var client = new Client(host, takes: _ => true);
        await StartAsync(host, client);
        await ArriveAsync(host, "messenger:one", readers: 2);
        await Until(() => client.Heard(RealtimeKind.ChatChanged, "messenger:one"), "the client to return it");
        Check(provider.Mutations == 1, $"{provider.Mutations} unarchives reached the provider");
        Check(host.Count("^protocol journal repeat") == 1, "the host's and the client's asks for one arrival carried different ids");
        Console.WriteLine("PASS Host unarchive: a host and a client that both take one arrival ask under one id, so it reaches the provider once");
    }

    private static async Task DifferentResolutionsAsync()
    {
        // One event names two messages, and one client cannot resolve the newer one. The id comes from the event as
        // delivered, not from what a client resolved, so the two clients' asks still meet. A protocol 4 server, which
        // leaves one-to-one conversations to its clients.
        var provider = new Provider();
        provider.Add("messenger:one", "single", archived: true);
        provider.DuringMutation = token => Until(() => provider.SettingsReads["messenger:one"] >= 3, "the host and both clients to read it archived").WaitAsync(token);
        using var host = new Host(provider, highest: ProtocolVersion.ServerUnarchives);
        using var a = new Client(host);
        using var b = new Client(host);
        await StartAsync(host, a, b);
        provider.FailOnce["m2"] = 0;
        await host.Feed.Emit(Connected(provider.At));
        await host.Feed.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, "messenger:one", ["m1", "m2"], IsNewMessage: true));
        await BarrierAsync(host.Feed, provider, 3);
        await Until(() => a.Heard(RealtimeKind.ChatChanged, "messenger:one") && b.Heard(RealtimeKind.ChatChanged, "messenger:one"), "both clients to return it");
        Check(provider.FailOnce.IsEmpty && provider.Mutations == 1, $"{provider.Mutations} unarchives reached the provider");
        Check(host.Count("^protocol journal repeat") == 1);
        Console.WriteLine("PASS Host unarchive: two clients that resolved different messages of one event ask under one id, so it reaches the provider once");
    }

    private static async Task UnnamedArrivalAsync()
    {
        // An event whose ids cannot name the arrival is not asked for: it is left (to the server, or the next arrival),
        // and counted.
        var provider = new Provider();
        provider.Add("messenger:one", "single", archived: true);
        var lines = new List<string>();
        var asked = 0;
        var unarchiver = new IncomingMessageUnarchiver(provider, provider, new PrivateState(new MemoryState(), new Tokens()))
        {
            Submit = (_, _, _) => { asked++; return Task.FromResult(provider.Chats["messenger:one"]); },
            Log = line => lines.Add(line),
        };
        await unarchiver.DecideAsync(Connected(provider.At), default);
        Check(!await unarchiver.ObserveAsync(new RealtimeEvent(RealtimeKind.MessageChanged, "messenger:one", ["", " "], IsNewMessage: true), default));
        Check(!await unarchiver.ObserveAsync(new RealtimeEvent(RealtimeKind.MessageChanged, "messenger:one", [new string('x', 1000)], IsNewMessage: true), default));
        Check(asked == 0 && provider.Mutations == 0 && lines.SequenceEqual(["incoming unarchive unnamed n=1", "incoming unarchive unnamed n=2"]), string.Join(" | ", lines));
        Check(await unarchiver.ObserveAsync(Arrival("messenger:one"), default) is false && asked == 1, "a named arrival was not asked for");
        Console.WriteLine("PASS Host unarchive: an arrival whose event names no usable message is not asked for, and is counted");
    }

    private static async Task MergesStayWithClientsAsync()
    {
        // At protocol 4 a client that merged the conversation returns its merge itself, asking nothing of the provider;
        // one that did not returns the conversation.
        var provider = new Provider();
        var one = provider.Add("messenger:one", "single", archived: true);
        var other = provider.Add("messenger:other", "single", archived: false);
        using var host = new Host(provider);
        using var a = new Client(host, protocol: 4);
        using var b = new Client(host, protocol: 4);
        await StartAsync(host, a, b);
        var merged = await a.Merges.MergeAsync("Person", [one, other]);
        await a.Merges.SetAsync(merged, group => group with { Archived = true });
        await ArriveAsync(host, "messenger:one", readers: 3);
        await Until(() => a.Merges.Find(merged)?.Archived == false && a.Heard(RealtimeKind.ChatChanged, "messenger:one"), "the client to return its merge");
        await Until(() => b.Heard(RealtimeKind.ChatChanged, "messenger:one"), "the other client to return the conversation");
        Check(provider.Mutations == 1 && host.Count("^incoming unarchive via=host outcome=") == 0);
        Console.WriteLine("PASS Host unarchive: a client returns its own merge without asking the provider, another returns the one-to-one conversation, and the host takes neither");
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
        public Task MergeAsync(params ChatSummary[] members) => Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
            [new SharedWrite(SharedCategories.KeyOf(Profile, SharedCategories.Merges, SharedCategories.MergesRow),
                System.Text.Json.JsonSerializer.SerializeToElement(new[] { new MergedConversation("merged:shared", "Person", members) }))]));

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    private static async Task HostTakesOneToOneAsync()
    {
        // Protocol 5: the server reads the merges, and an archived one-to-one conversation no merge holds is its to
        // return, once for both clients.
        var provider = new Provider();
        provider.Add("messenger:one", "single", archived: true);
        using var shared = new SharedMerges();
        using var host = new Host(provider, merges: shared.Store);
        using var a = new Client(host);
        using var b = new Client(host);
        await StartAsync(host, a, b);
        await ArriveAsync(host, "messenger:one", readers: 3);
        await Until(() => a.Heard(RealtimeKind.ChatChanged, "messenger:one") && b.Heard(RealtimeKind.ChatChanged, "messenger:one"), "both clients to hear the host's change");
        Check(a.Protocol.Version == ProtocolVersion.Current && provider.Mutations == 1 && !provider.Chats["messenger:one"].IsArchived, $"{provider.Mutations} unarchives reached the provider");
        // The server's, through its journal; neither client asked (nothing for the journal to answer twice).
        Check(host.Count("^incoming unarchive via=host outcome=done archived=false$") == 1 && host.Count("^protocol journal repeat") == 0
            && host.State.Count("incoming-unarchive:") == 1);
        // Read every time while the server takes them: a second arrival is read again.
        var reads = provider.SettingsReads["messenger:one"];
        provider.Chats["messenger:one"] = provider.Chats["messenger:one"] with { IsArchived = true };
        await host.Feed.Emit(Arrival("messenger:one", "m2"));
        await BarrierAsync(host.Feed, provider, 3);
        Check(provider.SettingsReads["messenger:one"] == reads + 3 && provider.Mutations == 2, $"{provider.Mutations} unarchives");
        Console.WriteLine("PASS Host unarchive: at protocol 5 an archived one-to-one conversation outside every merge is returned by the host, once for two clients, who ask nothing");
    }

    private static async Task SharedMergeStaysWithClientsAsync()
    {
        // Protocol 5: the shared merges hold the conversation, so the server leaves it, and each client returns its
        // merge, asking nothing of the provider.
        var provider = new Provider();
        var one = provider.Add("messenger:one", "single", archived: true);
        var other = provider.Add("messenger:other", "single", archived: false);
        using var shared = new SharedMerges();
        await shared.MergeAsync(one, other);
        using var host = new Host(provider, merges: shared.Store);
        using var a = new Client(host);
        using var b = new Client(host);
        await StartAsync(host, a, b);
        var merges = new[] { (a, await a.Merges.MergeAsync("Person", [one, other])), (b, await b.Merges.MergeAsync("Person", [one, other])) };
        foreach (var (client, id) in merges) await client.Merges.SetAsync(id, group => group with { Archived = true });
        await ArriveAsync(host, "messenger:one", readers: 3);
        await Until(() => merges.All(merge => merge.Item1.Merges.Find(merge.Item2)?.Archived == false), "each client to return its merge");
        Check(provider.Mutations == 0 && provider.Chats["messenger:one"].IsArchived && host.Count("^incoming unarchive via=host outcome=") == 0, $"{provider.Mutations} unarchives");
        Console.WriteLine("PASS Host unarchive: at protocol 5 a conversation the shared merges hold is left to the clients, which return their merges and ask the provider nothing");
    }

    private static async Task OlderClientKeepsOneToOneAsync()
    {
        // A client of protocol 4 still returns one-to-one conversations itself: while it is connected the server leaves
        // them to it (one ask, not two), and a client of 5 beside it leaves them too. Once it is gone, the server takes
        // them.
        var provider = new Provider();
        provider.Add("messenger:one", "single", archived: true);
        using var shared = new SharedMerges();
        using var host = new Host(provider, merges: shared.Store);
        var old = new Client(host, protocol: 4);
        using var current = new Client(host);
        await StartAsync(host, old, current);
        Check(host.Roster.Below(ProtocolVersion.ServerUnarchivesChats) == 1 && host.Roster.Below(ProtocolVersion.ServerUnarchives) == 0);
        await ArriveAsync(host, "messenger:one", readers: 3);
        await Until(() => old.Heard(RealtimeKind.ChatChanged, "messenger:one"), "the older client to return it");
        Check(provider.Mutations == 1 && host.Count("^incoming unarchive via=host outcome=") == 0 && host.Count("^incoming unarchive via=host chats older_clients=1$") == 1,
            $"{provider.Mutations} unarchives");

        old.Dispose();
        await Until(() => host.Roster.Below(ProtocolVersion.ServerUnarchivesChats) == 0, "the older connection to end");
        provider.Chats["messenger:one"] = provider.Chats["messenger:one"] with { IsArchived = true };
        await host.Feed.Emit(Arrival("messenger:one", "m2"));
        await BarrierAsync(host.Feed, provider, 2);
        Check(provider.Mutations == 2 && host.Count("^incoming unarchive via=host outcome=done") == 1 && host.Count("^incoming unarchive via=host chats older_clients=0$") == 1,
            $"{provider.Mutations} unarchives");
        Console.WriteLine("PASS Host unarchive: a protocol 4 client's connection makes the host leave one-to-one conversations to it (one ask), and the host takes them once it is gone");
    }

    private static async Task NotificationAsync()
    {
        // The server is still asking the provider (held here) when the client decides the arrival's notification: the
        // conversation is archived on the service at that moment, and the arrival is notified anyway, since the server
        // is returning it to the inbox.
        var provider = new Provider { At = DateTimeOffset.UtcNow.AddSeconds(5) };
        provider.Add("messenger:group", "group", archived: true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.DuringMutation = token => release.Task.WaitAsync(token);
        using var host = new Host(provider);
        using var client = new Client(host, notifies: true);
        await StartAsync(host, client);
        await host.Feed.Emit(Connected(provider.At));
        await host.Feed.Emit(Arrival("messenger:group"));
        await Until(() => Volatile.Read(ref client.Presenter.Shown) == 1, "the notification");
        Check(provider.Chats["messenger:group"].IsArchived, "the host had already unarchived it");
        release.TrySetResult();
        await Until(() => !provider.Chats["messenger:group"].IsArchived && client.Heard(RealtimeKind.ChatChanged, "messenger:group"), "the host's unarchive");
        Check(provider.Mutations == 1 && client.Presenter.Shown == 1);

        // A one-to-one conversation the client returns itself (protocol 4) is notified after its own unarchive.
        var own = new Provider { At = DateTimeOffset.UtcNow.AddSeconds(5) };
        own.Add("messenger:one", "single", archived: true);
        using var second = new Host(own);
        using var reader = new Client(second, protocol: 4, notifies: true);
        await StartAsync(second, reader);
        await second.Feed.Emit(Connected(own.At));
        await second.Feed.Emit(Arrival("messenger:one"));
        await Until(() => Volatile.Read(ref reader.Presenter.Shown) == 1, "the notification");
        Check(own.Mutations == 1 && !own.Chats["messenger:one"].IsArchived);
        Console.WriteLine("PASS Host unarchive: an arrival in an archived group the host is still returning to the inbox is notified, and a one-to-one one after the client's own unarchive");
    }

    private static async Task NewClientOldHostAsync()
    {
        // A server of protocol 3 (no unarchive of its own): a client of protocol 4 does everything itself, groups
        // included, so nothing is left archived; two of them still make one ask, by their shared id.
        var provider = new Provider();
        provider.Add("messenger:group", "group", archived: true);
        using var host = new Host(provider, unarchives: false, highest: 3);
        using var a = new Client(host);
        using var b = new Client(host);
        await StartAsync(host, a, b);
        await ArriveAsync(host, "messenger:group", readers: 2);
        await Until(() => a.Heard(RealtimeKind.ChatChanged, "messenger:group") && b.Heard(RealtimeKind.ChatChanged, "messenger:group"), "both clients to return it");
        Check(a.Protocol.Version == 3 && provider.Mutations == 1 && !provider.Chats["messenger:group"].IsArchived, $"{provider.Mutations} unarchives");
        Console.WriteLine("PASS Host unarchive: clients of a host from before protocol 4 return a group themselves, and two of them ask once");
    }

    private static async Task OldClientNewHostAsync()
    {
        // A client of protocol 3 still returns groups itself, with a new id each time. While it is connected the server
        // leaves groups to it, so one ask reaches the provider; a client of protocol 4 beside it leaves the group to
        // the server as usual. Once the older client is gone, the server takes groups again.
        var provider = new Provider();
        provider.Add("messenger:group", "group", archived: true);
        using var host = new Host(provider);
        var old = new Client(host, protocol: 3);
        using var current = new Client(host);
        await StartAsync(host, old, current);
        Check(host.Roster.Below(ProtocolVersion.ServerUnarchives) == 1);
        await ArriveAsync(host, "messenger:group", readers: 2);
        await Until(() => old.Heard(RealtimeKind.ChatChanged, "messenger:group"), "the older client to return it");
        Check(provider.Mutations == 1 && host.Count("^incoming unarchive via=host outcome=") == 0 && host.Count("^incoming unarchive via=host older_clients=1$") == 1,
            $"{provider.Mutations} unarchives");

        old.Dispose();
        await Until(() => host.Roster.Below(ProtocolVersion.ServerUnarchives) == 0, "the older connection to end");
        provider.Chats["messenger:group"] = provider.Chats["messenger:group"] with { IsArchived = true };
        await host.Feed.Emit(Arrival("messenger:group", "m2"));
        await BarrierAsync(host.Feed, provider, 2);
        Check(provider.Mutations == 2 && host.Count("^incoming unarchive via=host outcome=done") == 1 && host.Count("^incoming unarchive via=host older_clients=0$") == 1,
            $"{provider.Mutations} unarchives");
        Console.WriteLine("PASS Host unarchive: an older client's connection makes the host leave groups to it (one ask, not two), and the host takes them again once it is gone");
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
        var running = ServerIncomingUnarchive.Over(feed, provider, provider, new OperationJournal(), new ConnectionRoster(),
                new ServerUnarchive(new PrivateState(new MemoryState(), new Tokens())), line => { lock (lines) lines.Add(line); })
            .RunAsync((_, _) => { Interlocked.Increment(ref passed); return Task.CompletedTask; }, stop.Token);
        await feed.Started.Task.WaitAsync(Patience);
        await feed.Emit(Connected(provider.At));
        var emitting = Task.Run(async () => { for (var i = 0; i < 300; i++) await feed.Emit(Arrival("messenger:one", "m" + i)); });
        await emitting.WaitAsync(Patience);
        Check(passed == 301, $"{passed} events went on");
        provider.BeforeSettings = null;
        hang.TrySetResult();
        // Room again: the next event that fits reports the drops.
        await Until(() => { lock (lines) return lines.Any(line => Regex.IsMatch(line, "^incoming unarchive via=host skipped=\\d+$")); },
            "the drop count", () => feed.Emit(Arrival("messenger:other-" + Guid.NewGuid().ToString("N"))));
        // Seen once, a one-to-one conversation is not read again, before the read.
        provider.Add("messenger:two", "single", archived: true);
        await feed.Emit(Arrival("messenger:two"));
        await feed.Emit(Arrival("messenger:two", "m-again"));
        await BarrierAsync(feed, provider, 1);
        Check(provider.SettingsReads["messenger:two"] == 1 && provider.Mutations == 0);
        stop.Cancel();
        try { await running.WaitAsync(Patience); } catch (OperationCanceledException) { }
        Console.WriteLine("PASS Host unarchive: a hung provider read never holds the providers' feed (the unarchive's queue drops and counts), and a known one-to-one conversation is not read again");
    }

    // Until, prodding between looks (an event that lets the feed report).
    private static async Task Until(Func<bool> condition, string what, Func<Task> prod)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException("Waited too long for " + what);
            await prod();
            await Task.Delay(5);
        }
    }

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
            var running = ServerIncomingUnarchive.Over(feed, provider, provider, new OperationJournal(), new ConnectionRoster(),
                    new ServerUnarchive(new PrivateState(state, new Tokens())), _ => { })
                .RunAsync((_, _) => Task.CompletedTask, stop.Token);
            await feed.Started.Task.WaitAsync(Patience);
            await feed.Emit(Connected(provider.At));
            await feed.Emit(Arrival("messenger:group"));
            try { await running.WaitAsync(Patience); } catch (OperationCanceledException) { }
        }
        state.OnWrite = null;
        Check(provider.Mutations == 0 && state.Count("incoming-unarchive:") == 1, "the first run asked, or wrote no watermark");

        using var host = new Host(provider, state);
        using var client = new Client(host);
        await StartAsync(host, client);
        await ArriveAsync(host, "messenger:group", readers: 2);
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
            var running = ServerIncomingUnarchive.Over(feed, provider, provider, new OperationJournal(store: store), new ConnectionRoster(),
                    new ServerUnarchive(new PrivateState(state, new Tokens())), _ => { })
                .RunAsync((_, _) => Task.CompletedTask, stop.Token);
            await feed.Started.Task.WaitAsync(Patience);
            await feed.Emit(Connected(provider.At));
            await feed.Emit(Arrival("messenger:group"));
            await provider.MutationStarted.Task.WaitAsync(Patience);
            // What the disk held at the moment of the crash.
            died.Blob = store.Blob;
            stop.Cancel();
            try { await running.WaitAsync(Patience); } catch (OperationCanceledException) { }
        }
        Check(provider.Mutations == 1 && died.Blob is not null);
        provider.DuringMutation = null;

        state.Clear("incoming-unarchive:");
        var lines = new List<string>();
        using (var stop = new CancellationTokenSource())
        {
            var feed = new Feed();
            var running = ServerIncomingUnarchive.Over(feed, provider, provider, new OperationJournal(store: died), new ConnectionRoster(),
                    new ServerUnarchive(new PrivateState(state, new Tokens())), line => { lock (lines) lines.Add(line); })
                .RunAsync((_, _) => Task.CompletedTask, stop.Token);
            await feed.Started.Task.WaitAsync(Patience);
            await feed.Emit(Connected(provider.At));
            await feed.Emit(Arrival("messenger:group"));
            await Until(() => { lock (lines) return lines.Count > 0; }, "the replay's outcome");
            stop.Cancel();
            try { await running.WaitAsync(Patience); } catch (OperationCanceledException) { }
        }
        Check(provider.Mutations == 1, $"{provider.Mutations} unarchives reached the provider");
        Check(lines.SequenceEqual(["incoming unarchive via=host outcome=failed code=outcome_unknown"]), string.Join(" | ", lines));
        Console.WriteLine("PASS Host unarchive: an ask the host died during is outcome_unknown after the restart, and a replay is answered from the journal, never asked again");
    }

    private static void Composition()
    {
        string Clean(string path) => Regex.Replace(File.ReadAllText(Path.Combine(RepositoryRoot(), path)), "//[^\\r\\n]*", "");
        // The window's unarchiver: plain in the sample, where nothing arrives; split by the connection's version, with
        // ids from its watermark, for a client of a server.
        var app = Clean("src/MessageLink.App/App.xaml.cs");
        Check(app.Contains("collection.AddSingleton(sp => IncomingUnarchiver(sp));", StringComparison.Ordinal) && !app.Contains("new IncomingMessageUnarchiver(", StringComparison.Ordinal));
        var protocol = Clean("src/MessageLink.App/App.Protocol.cs");
        Check(protocol.Contains("if (provider.GetService<ProtocolSeams>() is not { } seams) return new IncomingMessageUnarchiver(settings, messages, state, merges: merges);", StringComparison.Ordinal));
        Check(Regex.IsMatch(protocol, @"Takes = chat => seams\.Client\.Version is var version\s+&& \(IncomingUnarchiveSplit\.ClientTakes\(ProtocolVersion\.ServerUnarchivesAt\(version\), ProtocolVersion\.ServerUnarchivesChatsFor\(version, seams\.State\.Limits\), chat\)\s+\|\| merges\.ServerMayHold\(chat\.Id\)\),")
            // The server states it takes one-to-one conversations exactly when it was given the merges to read them by.
            && Regex.Replace(File.ReadAllText(Path.Combine(RepositoryRoot(), "src/MessageLink.Server/ProtocolServer.cs")), "//[^\\r\\n]*", "") is var host
            && host.Contains("unarchivesChats = unarchive.Merges is not null;", StringComparison.Ordinal) && host.Contains("UnarchivesChats: unarchivesChats,", StringComparison.Ordinal)
            && protocol.Contains("Submit = (chatId, attempt, cancellationToken) => seams.Messaging.UnarchiveAsync(attempt, chatId, cancellationToken),", StringComparison.Ordinal));
        // A server given a shared state and an identity reads the merges for its unarchive; the two servers give both.
        Check(Clean("src/MessageLink.Server/ProtocolServer.cs").Contains("Merges = new SharedMergeMembership(rows),", StringComparison.Ordinal));
        // Only the two servers give their host one; the app hosts nothing.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(RepositoryRoot(), file).Replace('\\', '/');
            if (Clean(name).Contains("new ServerUnarchive(", StringComparison.Ordinal))
                Check(name is "src/MessageLink.Server/Composition/ServerComposition.cs", name + " gives a host the incoming unarchive");
        }
        // Both servers' servers are given it, over the server's own state.db rows: asked of the composed servers
        // (ServerCompositionChecks). Every server tells its roster each connection's version.
        Check(Clean("src/MessageLink.Server/ProtocolServer.cs").Contains("Connections: roster", StringComparison.Ordinal));
        // Left alone, the unarchiver is the plain one: no rule for what it takes, skips or submits.
        var plain = new IncomingMessageUnarchiver(new Provider(), new Provider(), new PrivateState(new MemoryState(), new Tokens()));
        Check(plain.Takes is null && plain.Skips is null && plain.Submit is null);
        Console.WriteLine("PASS Host unarchive: only the servers run it on the host, a client of a server splits it by its connection's version, and the sample's is the plain unarchiver");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
