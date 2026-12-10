using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;
using Frames = MessageLink.Protocol.Frames;

// Pushed state and the proxy's cache: the host builds a ServerState from its ports and appends it to the event log
// whenever it changes; the client's cache answers the proxies' synchronous members from it, and the four account
// proxies read their snapshots from it. Everything runs on synthetic ports; no provider, store or account is touched.
internal static class ProtocolStateChecks
{
    public static async Task RunAsync()
    {
        Inventory();
        Classified();
        ScopeRules();
        await RouterParityAsync();
        Builder();
        Privacy();
        Conservative();
        CacheRules();
        await WireAsync();
        await EventLogAsync();
        await FlowAsync();
        await SignInWaitsAsync();
        await ResumeAndLossAsync();
        await LateSubscriberAsync();
        await SafetyNetAsync();
        LogLines();
        Switch();
        WindowsLibrary();
    }

    private const string VoiceKey = "0123456789abcdef", OtherVoiceKey = "fedcba9876543210";
    private static string VoiceScope => ProviderScopes.Voice(VoiceKey);

    private static MessageAttachment Att(string? id, string? source = null) =>
        new(null, "file", null, null, false, false, false, Id: id, SourceUrl: source);

    private static AttachmentFile File(string mime) => new("f", mime, 1, _ => Task.FromResult<Stream>(Stream.Null));

    // ---- The host's ports, with answers the test sets ----

    internal sealed class StateHost : IProviderConnectionState, IMessagePeek, IHistoryWindowReader, IAttachmentBackend, IAttachmentBatchBackend, IMessageActions,
        IFirstMessageStarter, IGroupManagement, ITypingService
    {
        private readonly ConcurrentDictionary<string, bool> connected = new(), configured = new();
        // A stop for a sign-in, as a backend keeps it beside its helper until it connects again: the reason, by scope.
        private readonly ConcurrentDictionary<string, string> stopped = new();
        public void Stop(string scope, string reason) => stopped[scope] = reason;
        private AccountHealth Cleared(string scope) { stopped.TryRemove(scope, out _); return AccountHealth.Connected; }
        public volatile bool SignInOnly;
        public volatile int MaxFirst = 1000;

        public void Connect(string scope, bool value) => connected[scope] = value;
        public void Configure(string scope, bool value) => configured[scope] = value;
        public bool Up(string scope) => connected.GetValueOrDefault(scope);

        public bool AnyConnected => connected.Values.Any(value => value);
        public bool IsConnected(string chatId) => ProviderScopes.OfChat(chatId) is { } scope && Up(scope);
        public bool IsScopeConnected(string scope) => Up(scope);
        public bool IsConfigured(string scope) => configured.GetValueOrDefault(scope);
        public AccountHealth Health(string scope) => Up(scope) ? Cleared(scope)
            : stopped.TryGetValue(scope, out var reason) ? AccountHealth.WaitsOnSignIn(reason)
            : scope == ProviderScopes.Google && SignInOnly ? AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignInExpired)
            : IsConfigured(scope) ? AccountHealth.Reconnecting : AccountHealth.NotSetUp;

        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool HoldsPartialCopies(string chatId) => chatId.StartsWith("instagram:", StringComparison.Ordinal);

        public bool CanReadWindow(string chatId) => chatId.StartsWith("messenger:", StringComparison.Ordinal);
        public Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null) => throw new NotSupportedException();
        public bool CanSave(MessageAttachment attachment) => ProviderScopes.OfAttachment(attachment) is { } scope && (scope == ProviderScopes.Google || Up(scope));
        public Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public bool CanSendBatch(string chatId, IReadOnlyList<AttachmentFile> files) => false;
        public Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool DrawsPhotosAtOnce(string chatId, IReadOnlyList<AttachmentFile> files) => chatId.StartsWith("google-direct:", StringComparison.Ordinal) && files.Count >= 2;

        public bool HasLocalActionOptions => true;
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ChatSummary> StartDirectWithMessageAsync(ContactPerson contact, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public int MaxFirstMessageLength => MaxFirst;

        public int GroupNameMaximum => 100;
        public int AddMaximum => 20;
        public bool IsMember(ChatSummary chat, ContactPerson person) => false;
        public Task<ChatSummary> RenameGroupAsync(string chatId, string title, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatSummary> AddGroupMembersAsync(string chatId, IReadOnlyList<ContactPerson> people, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatSummary> RemoveGroupMemberAsync(string chatId, string personId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public bool CanReceive => AnyConnected;
        public bool CanSend => AnyConnected;
        public IAsyncEnumerable<TypingUpdate> WatchAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // ---- The four account ports: a snapshot the test sets, a Changed it raises, and a record of the actions that
    // reached it ----

    internal sealed class MessengerFake : IMessengerAccount
    {
        public MessengerAccountState State { get; set; } = new(false, false, false, MessengerEncryption.Unknown);
        public event EventHandler? Changed;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
        public readonly ConcurrentQueue<string> Actions = new();
        public Task<bool> HasUsableSavedSessionAsync(CancellationToken cancellationToken = default) { Actions.Enqueue("usable"); return Task.FromResult(true); }
        public Task<int> ConnectAsync(Dictionary<string, string>? cookies, CancellationToken cancellationToken = default)
        {
            Actions.Enqueue("connect");
            State = State with { Connected = true, Saved = true };
            return Task.FromResult(3);
        }
        public Task<AccountRestore> RestoreAsync(Func<bool> stopped) { Actions.Enqueue("restore"); return Task.FromResult(new AccountRestore(2)); }
        public Task<string> DescribeAsync(CancellationToken cancellationToken = default) { Actions.Enqueue("describe"); return Task.FromResult("described"); }
        public Task<bool> RefreshEncryptedStateAsync(CancellationToken cancellationToken = default) { Actions.Enqueue("refresh"); return Task.FromResult(true); }
        public Task<string?> EnableEncryptedAsync(CancellationToken cancellationToken = default) { Actions.Enqueue("enable"); return Task.FromResult<string?>(null); }
        public Task<string?> EnableEncryptedAfterSignInAsync() { Actions.Enqueue("enable-after"); return Task.FromResult<string?>(null); }
        public Task SignOutAsync() { Actions.Enqueue("signout"); State = State with { Connected = false, Saved = false }; return Task.CompletedTask; }
    }

    internal sealed class InstagramFake : IInstagramAccount
    {
        public InstagramAccountState State { get; set; } = new(false, false, null, null);
        public event EventHandler? Changed;
        public event EventHandler? ReconnectAbandoned;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
        public void Abandon() => ReconnectAbandoned?.Invoke(this, EventArgs.Empty);
        public readonly ConcurrentQueue<string> Actions = new();
        public Task<int> ResumeAsync(CancellationToken cancellationToken = default) { Actions.Enqueue("resume"); return Task.FromResult(1); }
        public Task<int> ConnectAsync(Dictionary<string, string> cookies, CancellationToken cancellationToken = default) { Actions.Enqueue("connect"); return Task.FromResult(1); }
        public Task<AccountRestore> RestoreAsync(Func<bool> stopped) { Actions.Enqueue("restore"); return Task.FromResult(new AccountRestore(1)); }
        public Task SignOutAsync() { Actions.Enqueue("signout"); return Task.CompletedTask; }
        public bool AnswersFromMemory(string chatId, string messageId) { Actions.Enqueue("memory"); return true; }
    }

    internal sealed class GoogleFake : IGoogleMessagesAccount
    {
        public GoogleMessagesAccountState State { get; set; } = new(false, false, false, false, null, null, false);
        public event EventHandler? Changed;
        public event EventHandler? SimsChanged;
        public event EventHandler? DefaultSmsAppChanged;
        public event EventHandler<bool>? RenumberedChanged;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
        public void RaiseSims() => SimsChanged?.Invoke(this, EventArgs.Empty);
        public void RaiseDefaultSms() => DefaultSmsAppChanged?.Invoke(this, EventArgs.Empty);
        public void RaiseRenumbered(bool value) => RenumberedChanged?.Invoke(this, value);
        public readonly ConcurrentQueue<string> Actions = new();
        public Task SignInAsync(IReadOnlyDictionary<string, string> cookies, IProgress<string> pairingEmoji, CancellationToken cancellationToken, bool asNewDevice = false)
        { Actions.Enqueue("signin"); return Task.CompletedTask; }
        public GoogleSimChip? SimFor(string? chatId) { Actions.Enqueue("sim"); return new("SIM 1", null); }
        public Task SetHistoryIndexingAsync(bool enabled, CancellationToken cancellationToken = default) { Actions.Enqueue("indexing:" + enabled); State = State with { HistoryIndexing = enabled }; return Task.CompletedTask; }
        public Task LoadRenumberedAsync() { Actions.Enqueue("renumbered"); return Task.CompletedTask; }
        public void WarmArchive() => Actions.Enqueue("warm");
        public IReadOnlyList<ChatSummary> KnownConversations { get { Actions.Enqueue("known"); return []; } }
        public Task<IReadOnlyList<GoogleKnownChat>> KnownChatsForResetAsync(CancellationToken cancellationToken = default) { Actions.Enqueue("reset-chats"); return Task.FromResult<IReadOnlyList<GoogleKnownChat>>([]); }
        public Task<IReadOnlyList<string>> AvatarCacheKeysAsync(IReadOnlyList<string> nativeIds, CancellationToken cancellationToken = default) { Actions.Enqueue("avatar-keys"); return Task.FromResult<IReadOnlyList<string>>([]); }
        public Task ForgetAvatarsAsync(CancellationToken cancellationToken = default) { Actions.Enqueue("forget"); return Task.CompletedTask; }
        public Task ResetLocalAsync(string profile) { Actions.Enqueue("reset"); return Task.CompletedTask; }
    }

    internal sealed class VoiceFake : IGoogleVoiceAccounts
    {
        public IReadOnlyList<GoogleVoiceAccountState> Accounts { get; set; } = [];
        public IReadOnlyList<string> KnownAccountKeys { get; set; } = [];
        public event EventHandler? Changed;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
        public readonly ConcurrentQueue<string> Actions = new();
        public Task<IReadOnlyList<string>> RestoreAsync(CancellationToken cancellationToken = default) { Actions.Enqueue("restore"); return Task.FromResult<IReadOnlyList<string>>([]); }
        public Task<GoogleVoiceAccountState> AddAsync(Dictionary<string, string> cookies, string profileId, CancellationToken cancellationToken = default)
        {
            Actions.Enqueue("add");
            var added = new GoogleVoiceAccountState(OtherVoiceKey, "+15550100", "Connected", 4, true);
            Accounts = [.. Accounts, added];
            KnownAccountKeys = [.. KnownAccountKeys, OtherVoiceKey];
            return Task.FromResult(added);
        }
        public Task SignOutAsync(string key) { Actions.Enqueue("signout:" + key); return Task.CompletedTask; }
    }

    // One host: its ports, on the harness's server, whose log and publisher carry the state built over them, a
    // connection to it and a cache on the far side.
    internal sealed class Rig : IDisposable
    {
        private readonly HarnessServerOptions options;
        private readonly HarnessServer server;

        public StateHost Host { get; } = new();
        public MessengerFake Messenger { get; } = new();
        public InstagramFake Instagram { get; } = new();
        public GoogleFake Google { get; } = new();
        public VoiceFake Voice { get; } = new();
        public Source Source { get; } = new();
        public EventLog Log => server.Log;
        public StatePublisher Publisher => server.Server.StatePublisher;
        public LoopbackProtocol Protocol { get; }
        public ServerStateCache Cache { get; } = new();
        public RealtimeFeedProxy Feed { get; }
        public List<string> Lines { get; } = [];

        /// <param name="interval">How often the server looks at its state unprompted; an hour away by default, so every
        /// state a check counts is one it caused.</param>
        /// <param name="identity">The accounts' identities, which the server attaches its space to. None: a builder with
        /// no identity port, which puts none in the state.</param>
        public Rig(TimeSpan? interval = null, IServerIdentity? identity = null)
        {
            // The state is built over the identity Compose attached, as the real server's is.
            options = new HarnessServerOptions
            {
                Feed = Source, Identity = identity, StateInterval = interval ?? TimeSpan.FromHours(1), Log = Write,
                State = parts => new ServerStateBuilder(new ServerStatePorts(Host, Host, Host, Host, Host, Host, Host, Host, Messenger, Instagram, Google, Voice, Host,
                    identity is null ? null : parts.Identity), AttachmentBatchRules.ItemLimit).Build,
            };
            server = new HarnessServer(options);
            // As the real server does once it is composed: each account's change counts in the state's revisions.
            Publisher.Attach(Messenger, Instagram, Google, Voice);
            Protocol = ProtocolRig.Start(server.Server.Services, "0.0.0-test", Write, server.Journal);
            Feed = new RealtimeFeedProxy(Protocol.Client, Cache) { RetryDelay = TimeSpan.FromMilliseconds(20) };
        }

        /// <summary>This server started again over the same accounts: a new process that has heard nothing from the
        /// providers yet.</summary>
        public HarnessServer Restarted() => new(options with { Feed = new Source() });

        private void Write(string line)
        {
            lock (Lines) Lines.Add(line);
        }

        public MessagingProxy Proxy() => new(Protocol.Client, Cache);

        public void Dispose()
        {
            Protocol.Dispose();
            server.Dispose();
        }
    }

    // A source the test drives.
    internal sealed class Source : IRealtimeFeed
    {
        private Func<RealtimeEvent, CancellationToken, Task>? receive;
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            this.receive = receive;
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public async Task Emit(RealtimeEvent change)
        {
            await Within(started.Task);
            await receive!(change, CancellationToken.None);
        }
    }

    internal sealed class Receiver
    {
        private readonly object gate = new();
        private readonly List<RealtimeEvent> received = [];
        public Action<RealtimeEvent>? Before;
        public IReadOnlyList<RealtimeEvent> Received { get { lock (gate) return [.. received]; } }
        public int Count { get { lock (gate) return received.Count; } }
        public Task Receive(RealtimeEvent change, CancellationToken cancellationToken)
        {
            Before?.Invoke(change);
            lock (gate) received.Add(change);
            return Task.CompletedTask;
        }
    }

    private static ServerState Sample(bool messenger = false, bool google = false) => new(
        [new ScopeState(ProviderScopes.Google, google, true, DrawsPhotosAtOnce: true, WindowReads: WindowReads.PerChat, CanSave: true),
         new ScopeState(ProviderScopes.Messenger, messenger, true, WindowReads: WindowReads.Always, CanSave: messenger),
         new ScopeState(ProviderScopes.Instagram, false, false, HoldsPartialCopies: true),
         new ScopeState(VoiceScope, true, true, CanSave: true)],
        new MessengerAccountState(messenger, messenger, false, MessengerEncryption.Off), new InstagramAccountState(false, false, null, null),
        new GoogleMessagesAccountState(false, false, false, false, null, null, false),
        [new GoogleVoiceAccountState(VoiceKey, "+15550100", "Connected", 2, true)], [VoiceKey],
        new ServerLimits(true, 1000, 100, 20, 10), new TypingState(true, true), new AccountRevisions());

    // ---- The inventory ----

    private static IEnumerable<string> SynchronousMembers(IEnumerable<Type> ports)
    {
        static bool Async(Type type) => type == typeof(Task) || type == typeof(ValueTask)
            || type.IsGenericType && type.GetGenericTypeDefinition() is var open && (open == typeof(Task<>) || open == typeof(ValueTask<>) || open == typeof(IAsyncEnumerable<>));
        foreach (var port in ports)
        {
            foreach (var property in port.GetProperties()) yield return port.Name + "." + property.Name;
            foreach (var method in port.GetMethods().Where(method => !method.IsSpecialName && !Async(method.ReturnType)))
                yield return port.Name + "." + method.Name;
        }
    }

    private static Type[] PortsOf(params Type[] implementations) => [.. implementations.SelectMany(type => type.IsInterface ? [type] : type.GetInterfaces())
        .Where(port => port.Namespace is "MessageLink.Core.Services" or "MessageLink.Core.Backend").Distinct()];

    private static void Inventory()
    {
        // Every port a proxy stands in for.
        var ports = PortsOf(typeof(MessagingProxy), typeof(DirectoryProxy), typeof(MediaProxy), typeof(SearchProxy), typeof(ChatBackendProxy), typeof(SnoozeProxy),
            typeof(MessengerAccountProxy), typeof(InstagramAccountProxy), typeof(GoogleMessagesAccountProxy), typeof(GoogleVoiceAccountsProxy), typeof(TypingProxy), typeof(KeptHistoryProxy));
        var found = SynchronousMembers(ports).ToHashSet(StringComparer.Ordinal);
        var classified = ProxyMembers.Synchronous.Keys.ToHashSet(StringComparer.Ordinal);
        Check(found.SetEquals(classified), "unclassified: [" + string.Join(", ", found.Except(classified)) + "] classified but not on a port: [" + string.Join(", ", classified.Except(found)) + "]");
        Check(ProxyMembers.Synchronous.Values.All(member => member.Reason.Length > 10), "a classification gives no reason");
        // Nothing is answered by an object in the server's process: every way of answering is one of these.
        Check(Enum.GetValues<SyncAnswer>().Select(answer => answer.ToString()).Order().SequenceEqual(["FireAndForget", "Local", "Prefetched", "Pushed", "PushedAndPrefetched"]), "a way of answering a synchronous member that asks an object in this process came back");
        // A prefetched member names the method its copy is of, and that method is in the catalogue.
        foreach (var (key, member) in ProxyMembers.Synchronous.Where(entry => entry.Value.Answer is SyncAnswer.Prefetched or SyncAnswer.PushedAndPrefetched or SyncAnswer.FireAndForget))
            Check(ProtocolMethods.All.Any(method => member.Reason.Contains(method, StringComparison.Ordinal)), key + " names no method its copy is of");
        string Count(SyncAnswer answer) => ProxyMembers.Synchronous.Count(entry => entry.Value.Answer == answer).ToString();
        Console.WriteLine($"PASS Every synchronous member of the {ports.Length} ports the proxies stand in for is classified with a reason ({found.Count} members: {Count(SyncAnswer.Pushed)} pushed, {Count(SyncAnswer.PushedAndPrefetched)} pushed and prefetched, {Count(SyncAnswer.Prefetched)} prefetched, {Count(SyncAnswer.Local)} local, {Count(SyncAnswer.FireAndForget)} fire-and-forget, none asks an object in the host's process)");
    }

    // For each classified member: the proxies are made from a client and a cache alone, a host with no ports at all
    // stands behind them, and each member still answers at once, from the state, a copy of an answer or a rule, without
    // waiting on that server (there is no object in the server's process to ask).
    private static void Classified()
    {
        using var protocol = ProtocolRig.Start(new ProtocolServices(), "0.0.0-test");
        var client = protocol.Client;
        var cache = new ServerStateCache();
        cache.Apply(Sample(messenger: true, google: true));
        var contact = ProtocolChecks.Person(true);
        var chat = ProtocolChecks.Chat(true);
        IReadOnlyList<AttachmentFile> files = [File("image/jpeg"), File("image/jpeg")];

        var calls = RouterCalls(chat, contact, files);
        var rows = ProxyMembers.Synchronous.Where(entry => !entry.Key.Contains("Account", StringComparison.Ordinal) && !entry.Key.StartsWith("ITypingService", StringComparison.Ordinal) && !entry.Key.StartsWith("IKeptHistorySearch", StringComparison.Ordinal)).ToArray();
        Check(rows.Select(entry => entry.Key).ToHashSet().SetEquals(calls.Keys), "the test has a call for every router member: " + string.Join(",", rows.Select(entry => entry.Key).Except(calls.Keys)));

        var withCache = (m: new MessagingProxy(client, cache), d: new DirectoryProxy(client, cache), a: new MediaProxy(client, cache), s: new SearchProxy(client));
        var clock = Stopwatch.StartNew();
        foreach (var (key, member) in rows)
        {
            calls[key](withCache.m, withCache.d, withCache.a, withCache.s);
            // For a Google conversation CanReadWindow is a copy of the server's answer; the others are constant for the
            // scope.
            if (member.Answer == SyncAnswer.PushedAndPrefetched)
                Check(withCache.m.CanReadWindow("messenger:1") && !withCache.m.CanReadWindow("instagram:1") && !withCache.m.CanReadWindow(VoiceScope + "t.1"),
                    "CanReadWindow for the scopes with a constant answer must come from the state");
        }
        Check(clock.Elapsed < TimeSpan.FromSeconds(2), "a synchronous member waited for the host");
        Console.WriteLine($"PASS All {rows.Length} synchronous members of the routers' ports answer at once from proxies made from a client and a cache alone ({rows.Count(entry => entry.Value.Answer == SyncAnswer.Pushed)} pushed, {rows.Count(entry => entry.Value.Answer is SyncAnswer.Prefetched or SyncAnswer.PushedAndPrefetched)} prefetched, {rows.Count(entry => entry.Value.Answer == SyncAnswer.Local)} local)");

        // And they answer what the state says.
        var m = withCache.m;
        Check(m.AnyConnected && m.IsConnected("messenger:9") && !m.IsConnected("instagram:9") && m.IsConnected("google-direct:2") && m.IsConnected(VoiceScope + "t.1") && !m.IsConnected("gvoice:bad:x"));
        Check(m.IsScopeConnected(ProviderScopes.Messenger) && !m.IsScopeConnected(ProviderScopes.Instagram) && !m.IsScopeConnected("nothing:"));
        Check(m.IsConfigured(ProviderScopes.Messenger) && !m.IsConfigured(ProviderScopes.Instagram) && m.IsConfigured(VoiceScope) && !m.IsConfigured(ProviderScopes.Voice(OtherVoiceKey)));
        Check(m.IsConfigured("anything-else:") == true, "any other scope string is Google's, which is configured in the sample");
        // A scope with a row of its own answers by it, not by Google's flags: answered by Google's, an added
        // Messenger account's events on a server without Google are dropped as not set up. An added account the server
        // never named is not set up.
        var owned = new ServerStateCache();
        var addedMessenger = new AccountNamespace(new string('a', 32)).Qualify(ProviderScopes.Messenger);
        var addedGoogle = new AccountNamespace(new string('b', 32)).Qualify(ProviderScopes.Google);
        var addedInstagram = new AccountNamespace(new string('d', 32)).Qualify(ProviderScopes.Instagram);
        owned.Apply(Sample() with { Scopes = [new ScopeState(ProviderScopes.Google, false, false), new ScopeState(ProviderScopes.Hermes, true, true),
            new ScopeState(addedInstagram, true, true),
            new ScopeState(addedMessenger, false, true, WaitsOnSignIn: true), new ScopeState(addedGoogle, false, true, NeedsSignInOnly: true, WaitsOnSignIn: true),
            new ScopeState(ProviderScopes.Messenger, true, true), new ScopeState(ProviderScopes.Voice(VoiceKey), false, true, WaitsOnSignIn: true)] });
        // A sign-in wait is read by the server's own scope: an added account's conversation by its account, not its
        // service's first, and a Voice number's by its key, a scope or a conversation id alike.
        bool Waits(string id) => owned.Health(id).WaitsOnUser;
        Check(Waits(addedMessenger) && Waits(addedMessenger + "42") && !Waits("messenger:42") && !Waits(ProviderScopes.Messenger)
            && Waits(ProviderScopes.Voice(VoiceKey)) && Waits(VoiceScope + "t.1") && !Waits(ProviderScopes.Voice(OtherVoiceKey) + "t.1")
            && owned.Health(addedGoogle + "1").Reason == AccountHealthReasons.SignInExpired && !new ServerStateCache().Health("messenger:1").WaitsOnUser, "a sign-in wait read by another scope's row");
        Check(owned.IsConfigured(ProviderScopes.Hermes) && owned.IsConfigured(addedMessenger) && owned.IsConfigured(addedGoogle) && !owned.IsConfigured("anything-else:")
            && !owned.IsConfigured(new AccountNamespace(new string('c', 32)).Qualify(ProviderScopes.Instagram)), "a scope answered by another's row");
        // Connection health's card for an added account reads its own row: connected or not apart from its service's first.
        Check(owned.IsConfigured(addedInstagram) && owned.IsScopeConnected(addedInstagram) && !owned.IsScopeConnected(ProviderScopes.Instagram)
            && !owned.IsScopeConnected(addedMessenger) && owned.IsScopeConnected(ProviderScopes.Messenger), "an added account's connection read by another scope's row");
        // A server from before health says it by its flags, which read as the same health.
        Check(owned.Health(addedGoogle) == AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignInExpired) && owned.Health(ProviderScopes.Google) == AccountHealth.NotSetUp
            && owned.Health(ProviderScopes.Hermes) == AccountHealth.Connected && owned.Health(addedMessenger) == AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut),
            "an added Google account's sign-in read from Google's row");
        // Such a server set NeedsSignInOnly alone while a refresh might still renew Google's sign-in, and a stop without it was the
        // phone removing the pairing.
        var older = new ServerStateCache();
        older.Apply(Sample() with { Scopes = [new ScopeState(ProviderScopes.Google, false, true, WaitsOnSignIn: true), new ScopeState(addedGoogle, false, true, NeedsSignInOnly: true)] });
        Check(older.Health(ProviderScopes.Google).Google == GoogleLink.NotPaired && older.Health(addedGoogle).Google == GoogleLink.Renewing, "an older server's Google flags misread");
        // A row with health words says them, reason and all; a word from a later server reads as the flags.
        owned.Apply(Sample() with { Scopes = [ScopeState.For(ProviderScopes.Messenger, AccountHealth.GaveUp), ScopeState.For(ProviderScopes.Instagram, AccountHealth.WaitsOnSignIn(AccountHealthReasons.AccountCheck)),
            new ScopeState(ProviderScopes.Google, false, true, Health: "a_later_word")] });
        Check(owned.Health(ProviderScopes.Messenger) == AccountHealth.GaveUp && owned.Health("instagram:5") == AccountHealth.WaitsOnSignIn(AccountHealthReasons.AccountCheck)
            && owned.Health(ProviderScopes.Google) == AccountHealth.Reconnecting && owned.Scopes.Count == 3, "a row's health words were not read");
        Check(m.HoldsPartialCopies("instagram:1") && !m.HoldsPartialCopies("messenger:1") && !m.HoldsPartialCopies("google-direct:1"));
        Check(withCache.d.MaxFirstMessageLength == 1000 && withCache.d.GroupNameMaximum == 100 && withCache.d.AddMaximum == 20 && m.HasLocalActionOptions);
        var media = withCache.a;
        Check(media.CanSave(Att("google-media:1")) && media.CanSave(Att("messenger-media:1")) && !media.CanSave(Att("instagram-media:1")) && media.CanSave(Att("gvoice-media:" + VoiceKey + ":1")) && !media.CanSave(Att("plain")));
        Check(media.DrawsPhotosAtOnce("google-direct:1", files) && !media.DrawsPhotosAtOnce("messenger:1", files) && !media.DrawsPhotosAtOnce("google-direct:1", [File("image/jpeg")])
            && !media.DrawsPhotosAtOnce("google-direct:1", [File("image/jpeg"), File("image/gif")]) && !media.DrawsPhotosAtOnce("google-direct:1", [File("image/jpeg"), File("video/mp4")])
            && !media.DrawsPhotosAtOnce("google-direct:1", Enumerable.Repeat(File("image/png"), 11).ToArray()) && media.DrawsPhotosAtOnce("google-direct:1", Enumerable.Repeat(File("IMAGE/PNG"), 10).ToArray()));
        // A picture the client itself drafted is the client's to say; it is asked first and the server after.
        var local = new MediaProxy(client, cache, attachment => attachment.SourceUrl == "draft:1");
        Check(local.CanSave(Att(null, "draft:1")) && !local.CanSave(Att(null, "draft:2")) && local.CanSave(Att("google-media:1")));
        Console.WriteLine("PASS The pushed members answer from the state: connection by scope and by conversation id, configured, partial copies, limits, what can be saved and when photos are drawn at once");
    }

    // One call per synchronous member of the routers' ports, written against the ports only, so the same line runs on
    // every proxy.
    private static Dictionary<string, Func<MessagingProxy, DirectoryProxy, MediaProxy, SearchProxy, object?>> RouterCalls(ChatSummary chat, ContactPerson contact,
        IReadOnlyList<AttachmentFile> files) => new()
    {
        ["IProviderConnectionState.AnyConnected"] = (m, _, _, _) => m.AnyConnected,
        ["IProviderConnectionState.IsConnected"] = (m, _, _, _) => m.IsConnected("messenger:1"),
        ["IProviderConnectionState.IsScopeConnected"] = (m, _, _, _) => m.IsScopeConnected(ProviderScopes.Messenger),
        ["IProviderConnectionState.IsConfigured"] = (m, _, _, _) => m.IsConfigured(ProviderScopes.Messenger),
        ["IProviderConnectionState.Health"] = (m, _, _, _) => m.Health("messenger:1"),
        ["IProviderConnectionState.Scopes"] = (m, _, _, _) => string.Join(",", m.Scopes),
        ["IMessagePeek.HoldsPartialCopies"] = (m, _, _, _) => m.HoldsPartialCopies("instagram:1"),
        ["IMessageActions.HasLocalActionOptions"] = (m, _, _, _) => m.HasLocalActionOptions,
        ["IHistoryWindowReader.CanReadWindow"] = (m, _, _, _) => m.CanReadWindow("google-direct:1"),
        ["IFirstMessageStarter.MaxFirstMessageLength"] = (_, d, _, _) => d.MaxFirstMessageLength,
        ["IGroupManagement.GroupNameMaximum"] = (_, d, _, _) => d.GroupNameMaximum,
        ["IGroupManagement.AddMaximum"] = (_, d, _, _) => d.AddMaximum,
        ["IGroupManagement.IsMember"] = (_, d, _, _) => d.IsMember(chat, contact),
        ["IDirectChatLookup.FindDirectChat"] = (_, d, _, _) => d.FindDirectChat(contact),
        ["IAttachmentBackend.CanSave"] = (_, _, a, _) => a.CanSave(Att("messenger-media:1")),
        ["IAttachmentBatchBackend.CanSendBatch"] = (_, _, a, _) => a.CanSendBatch("messenger:1", files),
        ["IAttachmentBatchBackend.DrawsPhotosAtOnce"] = (_, _, a, _) => a.DrawsPhotosAtOnce("google-direct:1", files),
        ["ISearchScopeInfo.SearchScopeDescription"] = (_, _, _, s) => s.SearchScopeDescription,
    };

    // ---- Which scope an id belongs to ----

    private static void ScopeRules()
    {
        string[] chats =
        [
            "google-direct:1", "google-direct:", "messenger:1", "messenger:", "instagram:1", "instagram:", "Instagram:1", "weird", "", "merged:abc", "gvoice:", "gvoice:" + VoiceKey,
            "gvoice:" + VoiceKey + ":", "gvoice:" + VoiceKey + ":t.1", "gvoice:0123456789ABCDEF:t.1", "gvoice:0123456789abcde:t.1", "gvoice:0123456789abcdefg:t.1", "gvoice:0123456789abcdef-t.1",
            GoogleModels.Qualify("42"), MessengerModels.Qualify("42"), GoogleVoiceModels.Qualify(OtherVoiceKey, "t.9"), new InstagramIdentity("acct").Chat("77"),
        ];
        foreach (var id in chats)
        {
            // What the routers decide: Instagram, then Voice (by a well-formed key), then Messenger, and everything
            // else is Google's.
            var truth = InstagramIdentity.OwnsAny(id) ? ProviderScopes.Instagram
                : GoogleVoiceModels.Owns(id) ? GoogleVoiceModels.Parse(id) is { } voice ? ProviderScopes.Voice(voice.Key) : null
                : MessengerModels.Owns(id) ? ProviderScopes.Messenger : ProviderScopes.Google;
            Check(ProviderScopes.OfChat(id) == truth, $"'{id}' is {ProviderScopes.OfChat(id) ?? "nothing"}, the routers say {truth ?? "nothing"}");
        }
        MessageAttachment[] attachments =
        [
            Att("google-media:1"), Att("google-media:"), Att("messenger-media:1"), Att(null, "messenger-media:1"), Att("instagram-media:1"), Att(null, "instagram-media:1"),
            Att("gvoice-media:" + VoiceKey + ":1"), Att("gvoice-media:" + VoiceKey), Att("gvoice-media:bad:1"), Att("gvoice-media:0123456789ABCDEF:1"), Att("plain"), Att(null), Att(null, "https://x/y"),
            Att("google-media:1", "instagram-media:2"), Att("plain", "messenger-media:3"), Att(GoogleVoiceModels.QualifyMedia(OtherVoiceKey, "photo")), Att(InstagramIdentity.QualifyMedia("9")),
            Att(MessengerModels.QualifyMedia("9")),
        ];
        foreach (var attachment in attachments)
        {
            var truth = GoogleVoiceModels.OwnsMedia(attachment) ? GoogleVoiceModels.ParseMedia(attachment.Id) is { } media ? ProviderScopes.Voice(media.Key) : null
                : InstagramIdentity.OwnsMedia(attachment) ? ProviderScopes.Instagram
                : MessengerModels.OwnsMedia(attachment) ? ProviderScopes.Messenger
                : attachment.Id?.StartsWith("google-media:", StringComparison.Ordinal) == true ? ProviderScopes.Google : null;
            Check(ProviderScopes.OfAttachment(attachment) == truth, $"attachment '{attachment.Id}' / '{attachment.SourceUrl}' is {ProviderScopes.OfAttachment(attachment) ?? "nothing"}, the routers say {truth ?? "nothing"}");
        }
        // The id the host asks its own port about, to learn whether a scope saves, belongs to that scope.
        foreach (var scope in new[] { ProviderScopes.Google, ProviderScopes.Messenger, ProviderScopes.Instagram, VoiceScope })
        {
            Check(ProviderScopes.OfAttachment(Att(ProviderScopes.ProbeAttachmentId(scope))) == scope, scope + " probe attachment");
            Check(ProviderScopes.OfChat(scope + "probe") == scope, scope + " probe chat");
        }
        Console.WriteLine($"PASS A conversation id and an attachment name the same scope as the providers' own ownership rules do, for {chats.Length} ids and {attachments.Length} attachments, malformed Voice ones included");
    }

    // The flags the server asks the real routers for, and what the cache then says for ids of every scope, against the
    // routers themselves.
    private static async Task RouterParityAsync()
    {
        var host = new StateHost();
        await using var idle = new TestKit.IdleBackends();
        var owners = idle.Owners();
        var messaging = new MessagingRouter(owners);
        var media = new MediaRouter(owners, null!, null!);
        host.Connect(VoiceScope, true);
        host.Configure(VoiceScope, true);
        var ports = new ServerStatePorts(host, messaging, messaging, host, media, host, host, host, new MessengerFake(), new InstagramFake(), new GoogleFake(), new VoiceFake { KnownAccountKeys = [VoiceKey] }, host);
        var state = new ServerStateBuilder(ports, AttachmentBatchRules.ItemLimit).Build();
        var cache = new ServerStateCache();
        cache.Apply(state);
        Check(state.Scopes.Select(scope => scope.Scope).SequenceEqual([ProviderScopes.Google, ProviderScopes.Messenger, ProviderScopes.Instagram, VoiceScope]));
        Check(state.Scopes.Single(scope => scope.Scope == ProviderScopes.Instagram).HoldsPartialCopies && state.Scopes.Count(scope => scope.HoldsPartialCopies) == 1, "only Instagram holds partial copies");
        Check(state.Scopes.Single(scope => scope.Scope == ProviderScopes.Messenger).WindowReads == WindowReads.Always && state.Scopes.Single(scope => scope.Scope == ProviderScopes.Google).WindowReads == WindowReads.PerChat
            && state.Scopes.Single(scope => scope.Scope == ProviderScopes.Instagram).WindowReads == WindowReads.Never && state.Scopes.Single(scope => scope.Scope == VoiceScope).WindowReads == WindowReads.Never);
        Check(state.Scopes.Single(scope => scope.Scope == ProviderScopes.Google).DrawsPhotosAtOnce && state.Scopes.Count(scope => scope.DrawsPhotosAtOnce) == 1, "only Google draws photos at once");
        string[] chats = ["google-direct:1", "messenger:1", "instagram:1", VoiceScope + "t.1", "gvoice:bad:t.1", "weird", "merged:x"];
        IReadOnlyList<AttachmentFile>[] sets =
        [
            [], [File("image/jpeg")], [File("image/jpeg"), File("image/png")], Enumerable.Repeat(File("image/jpeg"), AttachmentBatchRules.ItemLimit).ToArray(),
            Enumerable.Repeat(File("image/jpeg"), AttachmentBatchRules.ItemLimit + 1).ToArray(), [File("image/jpeg"), File("image/gif")], [File("image/jpeg"), File("video/mp4")],
            [File("IMAGE/JPEG"), File("Image/Png")], [File("image/GIF"), File("image/png")],
        ];
        foreach (var id in chats)
        {
            Check(cache.HoldsPartialCopies(id) == messaging.HoldsPartialCopies(id), id + " partial copies");
            if (ProviderScopes.OfChat(id) != ProviderScopes.Google)
                Check(cache.WindowReadsFor(id) switch { WindowReads.Always => true, WindowReads.Never => false, _ => throw new Exception("per chat") } == messaging.CanReadWindow(id), id + " window");
            foreach (var files in sets)
                Check(cache.DrawsPhotosAtOnce(id, files) == media.DrawsPhotosAtOnce(id, files), $"{id} draws {files.Count} photos at once");
        }
        Console.WriteLine($"PASS The flags the builder reads from the real routers, and what the cache then answers for {chats.Length} conversation ids and {sets.Length} sets of files, agree with the routers' own answers");
    }

    // ---- The state: what is in it, and what is not ----

    private static void Builder()
    {
        var host = new StateHost();
        host.Connect(ProviderScopes.Messenger, true);
        host.Configure(ProviderScopes.Messenger, true);
        host.Configure(ProviderScopes.Google, true);
        host.SignInOnly = true;
        var voice = new VoiceFake { KnownAccountKeys = [OtherVoiceKey, VoiceKey, VoiceKey], Accounts = [new(VoiceKey, "+15550100", "Connected", 3, true)] };
        var messenger = new MessengerFake { State = new(true, true, true, MessengerEncryption.Ready) };
        var google = new GoogleFake { State = new(false, true, false, false, "pairing_failed", "Not the default SMS app", true) };
        var instagram = new InstagramFake { State = new(true, true, "acct-1", "A Name") };
        host.Connect(VoiceScope, true);
        var state = new ServerStateBuilder(new ServerStatePorts(host, host, host, host, host, host, host, host, messenger, instagram, google, voice, host), 10).Build();

        Check(state.Scopes.Select(scope => scope.Scope).SequenceEqual([ProviderScopes.Google, ProviderScopes.Messenger, ProviderScopes.Instagram, ProviderScopes.Voice(VoiceKey), ProviderScopes.Voice(OtherVoiceKey)]),
            "scopes: Google, Messenger and Instagram, then one per known Voice account in key order, each once: " + string.Join(",", state.Scopes.Select(scope => scope.Scope)));
        Check(state.VoiceKnownKeys.SequenceEqual([VoiceKey, OtherVoiceKey]) && state.Voice.Count == 1 && state.Voice[0].Number == "+15550100");
        var messengerScope = state.Scopes.Single(scope => scope.Scope == ProviderScopes.Messenger);
        Check(messengerScope is { Connected: true, Configured: true, NeedsSignInOnly: false } && state.Scopes.Single(scope => scope.Scope == ProviderScopes.Google) is { Connected: false, Configured: true, NeedsSignInOnly: true });
        Check(state.Scopes.Single(scope => scope.Scope == VoiceScope).CanSave && !state.Scopes.Single(scope => scope.Scope == ProviderScopes.Voice(OtherVoiceKey)).CanSave, "a Voice account saves while it is connected");
        Check(state.Messenger == messenger.State && state.Instagram == instagram.State && state.Google == google.State);
        Check(state.Limits == new ServerLimits(true, 1000, 100, 20, 10) && state.Typing == new TypingState(true, true) && state.Revisions == new AccountRevisions());
        // And whether its own Chrome is out of date (protocol 14) is asked each time a state is built, not once: the
        // same ports answer differently as the age passes.
        var chromeOld = false;
        var liveBuilder = new ServerStateBuilder(new ServerStatePorts(host, host, host, host, host, host, host, host, messenger, instagram, google, voice, host, ChromeOutOfDate: () => chromeOld), 10);
        Check(!state.Limits.ChromeOutOfDate && !liveBuilder.Build().Limits.ChromeOutOfDate);
        chromeOld = true;
        Check(liveBuilder.Build().Limits.ChromeOutOfDate, "the Chrome flag was read once");
        host.Connect(ProviderScopes.Messenger, false);
        host.Connect(VoiceScope, false);
        Check(new ServerStateBuilder(new ServerStatePorts(host, host, host, host, host, host, host, host, messenger, instagram, google, voice, null), 10).Build().Typing == new TypingState(false, false), "no typing port is no typing");

        // The JSON of one state, with synthetic values: this is what travels.
        var json = JsonSerializer.Serialize(Sample(messenger: true), ProtocolJson.Options);
        Check(json.StartsWith("{\"scopes\":[{\"scope\":\"google-direct:\",\"connected\":false,\"configured\":true,\"needsSignInOnly\":false,\"holdsPartialCopies\":false,\"windowReads\":\"perChat\",\"canSave\":true,\"drawsPhotosAtOnce\":true,\"waitsOnSignIn\":false}", StringComparison.Ordinal), json[..200]);
        Check(json.Contains("\"limits\":{\"hasLocalActionOptions\":true,\"maxFirstMessageLength\":1000,\"groupNameMaximum\":100,\"addMaximum\":20,\"batchItemLimit\":10,\"googleAbsent\":false,\"voiceAbsent\":false,\"instagramAbsent\":false,\"unarchivesChats\":false,\"firesScheduled\":false,\"chromeOutOfDate\":false,\"repeats\":false}", StringComparison.Ordinal)
            && json.Contains("\"revisions\":{\"messenger\":0,\"instagram\":0,\"google\":0,\"voice\":0}", StringComparison.Ordinal) && json.Contains("\"typing\":{\"canReceive\":true,\"canSend\":true}", StringComparison.Ordinal));
        var back = JsonSerializer.Deserialize<ServerState>(json, ProtocolJson.Options)!;
        Check(JsonSerializer.Serialize(back, ProtocolJson.Options) == json && back.Scopes[0].WindowReads == WindowReads.PerChat && back.Voice[0].Number == "+15550100");
        Console.WriteLine("PASS The builder reads the state from the ports (scopes in a fixed order, Voice accounts by key, limits, typing, the four snapshots) and it survives its own JSON unchanged");
    }

    private static void Privacy()
    {
        // No property of the state can carry a credential: walk the type graph for the words.
        var seen = new HashSet<Type>();
        var names = new List<string>();
        void Walk(Type type)
        {
            if (!seen.Add(type) || type.Namespace is null || !type.Namespace.StartsWith("MessageLink", StringComparison.Ordinal)) return;
            foreach (var property in type.GetProperties())
            {
                names.Add(type.Name + "." + property.Name);
                var inner = property.PropertyType.IsGenericType ? property.PropertyType.GetGenericArguments()[0] : property.PropertyType;
                Walk(inner);
            }
        }
        Walk(typeof(ServerState));
        Check(names.Count > 40 && seen.Count >= 9, "the walk saw the whole state: " + names.Count);
        const string Forbidden = "cookie|token|secret|password|credential|session|profile|path|body|text|chatid|messageid";
        Check(!names.Any(name => Regex.IsMatch(name, Forbidden, RegexOptions.IgnoreCase)), "a property that could carry a secret or a conversation: " + string.Join(",", names.Where(name => Regex.IsMatch(name, Forbidden, RegexOptions.IgnoreCase))));

        // What the builder asks the ports about never reaches the state, and what an action was given never does
        // either.
        var host = new StateHost();
        var messenger = new MessengerFake();
        var state = new ServerStateBuilder(new ServerStatePorts(host, host, host, host, host, host, host, host, messenger, new InstagramFake(), new GoogleFake(), new VoiceFake { KnownAccountKeys = [VoiceKey] }, host), 10).Build();
        var text = JsonSerializer.Serialize(state, ProtocolJson.Options);
        Check(!text.Contains("probe", StringComparison.Ordinal), "the made-up ids the builder probes with are in the state");
        Check(!Regex.IsMatch(text, "google-direct:[^\"]|messenger:[^\"]|instagram:[^\"]"), "a conversation id is in the state");
        Console.WriteLine($"PASS No property of the state is a credential, cookie, session, path, message or conversation ({names.Count} properties over {seen.Count} records), and the ids the builder probes with never reach it");
    }

    // ---- Before the first state ----

    private static void Conservative()
    {
        var cache = new ServerStateCache();
        Check(!cache.HasState && cache.Current is null && !cache.IsLost);
        using var protocol = ProtocolRig.Start(new ProtocolServices(), "0.0.0-test");
        var client = protocol.Client;
        var m = new MessagingProxy(client, cache);
        var d = new DirectoryProxy(client, cache);
        var a = new MediaProxy(client, cache);
        IReadOnlyList<AttachmentFile> files = [File("image/jpeg"), File("image/jpeg")];
        Check(!m.AnyConnected && !m.IsConnected("google-direct:1") && !m.IsScopeConnected(ProviderScopes.Google) && !m.IsConfigured(ProviderScopes.Messenger) && !m.IsConfigured("x:") && m.Health(ProviderScopes.Google) == AccountHealth.NotSetUp && m.Scopes.Count == 0);
        Check(!m.HoldsPartialCopies("instagram:1") && !m.CanReadWindow("messenger:1") && !m.CanReadWindow("google-direct:1") && !m.HasLocalActionOptions);
        Check(d.MaxFirstMessageLength == 0 && d.GroupNameMaximum == 0 && d.AddMaximum == 0);
        Check(!a.CanSave(Att("google-media:1")) && !a.DrawsPhotosAtOnce("google-direct:1", files));
        // Unknown capability means unavailable: there is no other object to ask, so what the cache does not know is no.
        Check(!a.CanSendBatch("messenger:1", files) && !d.IsMember(ProtocolChecks.Chat(false), ProtocolChecks.Person(true)) && d.FindDirectChat(ProtocolChecks.Person(true)) is null);
        var messenger = new MessengerAccountProxy(client, cache);
        var instagram = new InstagramAccountProxy(client, cache);
        var google = new GoogleMessagesAccountProxy(client, cache);
        var voice = new GoogleVoiceAccountsProxy(client, cache);
        Check(messenger.State == new MessengerAccountState(false, false, false, MessengerEncryption.Unknown) && instagram.State == new InstagramAccountState(false, false, null, null)
            && google.State == new GoogleMessagesAccountState(false, false, false, false, null, null, false) && voice.Accounts.Count == 0 && voice.KnownAccountKeys.Count == 0);
        Check(cache.Typing == new TypingState(false, false) && cache.Limits == new ServerLimits());
        cache.Apply(Sample(messenger: true));
        Check(m.AnyConnected && cache.HasState);
        Console.WriteLine("PASS Before the first state every answer is the conservative one (nothing connected or configured, no capability, a limit of zero, empty accounts) and none falls back to the direct object; the first state replaces them");
    }

    private static void CacheRules()
    {
        // A state identical to the last changes nothing and raises nothing.
        var cache = new ServerStateCache();
        var changes = 0;
        var messengerChanges = 0;
        var voiceChanges = 0;
        cache.StateChanged += (_, _) => changes++;
        cache.MessengerChanged += (_, _) => messengerChanges++;
        cache.VoiceChanged += (_, _) => voiceChanges++;
        Check(cache.Apply(Sample()) && changes == 1 && messengerChanges == 1 && voiceChanges == 1, "the first state raises everything once");
        Check(!cache.Apply(Sample()) && changes == 1 && messengerChanges == 1, "an identical state raises nothing");
        Check(cache.Apply(Sample(messenger: true)) && changes == 2 && messengerChanges == 2 && voiceChanges == 1, "a changed Messenger raises Messenger's change and not Voice's");
        var bumped = Sample(messenger: true) with { Revisions = new AccountRevisions(Messenger: 1) };
        Check(cache.Apply(bumped) && messengerChanges == 3 && voiceChanges == 1, "a revision the snapshot does not show is still a change of that account");
        cache.Apply(bumped with { Voice = [] });
        Check(voiceChanges == 2 && cache.VoiceAccounts.Count == 0);

        // Order: a state older than the one held, from the same server run, is ignored; another run's always counts.
        var ordered = new ServerStateCache();
        Check(ordered.Apply(Sample(messenger: true), "run-1", 5));
        Check(!ordered.Apply(Sample(), "run-1", 3) && ordered.Messenger.Connected, "an older state undid a newer one");
        Check(ordered.Apply(Sample(messenger: true), "run-1", 5) is false && ordered.Apply(Sample(), "run-2", 1) && !ordered.Messenger.Connected, "another run of the host always counts, and the same position again changes nothing");
        Console.WriteLine("PASS The cache raises its change events only for a state that differs (per account, a revision counts), and ignores a state older than one it holds from the same run of the host");
    }

    // ---- The wire ----

    private static async Task WireAsync()
    {
        // A state event is an event frame of its own kind, whose payload is the state.
        var sample = Sample(messenger: true);
        var text = Frames.Serialize(new EventFrame(7, "epoch-1", EventKinds.State, ProtocolJson.ToElement(sample)));
        Check(Frames.TryParse(text, out var parsed, out _) && parsed is EventFrame { Seq: 7, Kind: "state", HasPayload: true } frame
            && frame.Payload.Deserialize<ServerState>(ProtocolJson.Options)!.Messenger.Connected && text.StartsWith("{\"t\":\"event\",\"seq\":7,\"epoch\":\"epoch-1\",\"kind\":\"state\",\"payload\":{\"scopes\":", StringComparison.Ordinal));

        // A server with no state publisher sends no state; one with it sends the state straight after the opening
        // resync.
        using (var rig = new Rig())
        {
            // A bare dispatcher over the rig's log: the pushed state's delivery is checked alone.
            var (clientEnd, serverEnd) = ProtocolRig.CreatePair();
            var dispatcher = new ProtocolDispatcher(serverEnd, new ProtocolServices(Events: rig.Log), "9.9.9");
            _ = dispatcher.Start();
            await clientEnd.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Minimum, "1.0.0")));
            await Within(clientEnd.Incoming.ReadAsync().AsTask());
            await clientEnd.SendAsync("{\"t\":\"req\",\"id\":\"s\",\"method\":\"events.subscribe\"}");
            await Within(clientEnd.Incoming.ReadAsync().AsTask());
            Frames.TryParse(await Within(clientEnd.Incoming.ReadAsync().AsTask()), out var first, out _);
            Frames.TryParse(await Within(clientEnd.Incoming.ReadAsync().AsTask()), out var second, out _);
            Check(first is EventFrame { Kind: EventKinds.Resync } resync && second is EventFrame { Kind: EventKinds.State, HasPayload: true } state && state.Seq == resync.Seq, "the opening resync is followed by the state at the same position");
            clientEnd.Close();
        }

        // A client given no cache still moves past a state, hears nothing of it, and keeps its place.
        using (var rig = new Rig())
        {
            var plain = new RealtimeFeedProxy(rig.Protocol.Client);
            var receiver = new Receiver();
            using var stop = new CancellationTokenSource();
            var running = plain.RunAsync(receiver.Receive, stop.Token);
            await Until(() => receiver.Count == 1, "the opening resync");
            rig.Host.Connect(ProviderScopes.Messenger, true);
            Check(rig.Publisher.Refresh());
            await rig.Source.Emit(new RealtimeEvent(RealtimeKind.ChatChanged, "messenger:1"));
            await Until(() => receiver.Count == 2 && plain.Position.Since == rig.Log.Head, "the event after the state");
            Check(receiver.Received.Select(change => change.Kind).SequenceEqual([RealtimeKind.ResyncRequired, RealtimeKind.ChatChanged]), "a state reached the application as an event");
            stop.Cancel();
            await Within(running);
        }

        // A state this build cannot read is skipped; the last good one stands, and what follows is still read. A newer
        // server's extra members are ignored.
        var (c, s) = ProtocolRig.CreatePair();
        using var client = new ProtocolClient(c, "test");
        var good = JsonSerializer.Serialize(sample, ProtocolJson.Options);
        var extra = good.Replace("\"typing\":{", "\"future\":{\"x\":1},\"typing\":{", StringComparison.Ordinal).Replace("\"canSave\":true", "\"canSave\":true,\"newFlag\":7", StringComparison.Ordinal);
        var unknownEnum = good.Replace("\"windowReads\":\"perChat\"", "\"windowReads\":\"sideways\"", StringComparison.Ordinal);
        Check(extra != good && unknownEnum != good);
        _ = Task.Run(async () =>
        {
            await foreach (var line in s.Incoming.ReadAllAsync())
            {
                Frames.TryParse(line, out var frameIn, out _);
                if (frameIn is HelloFrame) await s.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "9.9.9", Server: HelloFrame.ServerName)));
                if (frameIn is not RequestFrame request) continue;
                await s.SendAsync(Frames.Serialize(ResponseFrame.Success(request.Id, new EventsSubscribed("epoch-x", 10, false))));
                await s.SendAsync($"{{\"t\":\"event\",\"seq\":11,\"epoch\":\"epoch-x\",\"kind\":\"state\",\"payload\":{unknownEnum}}}");
                await s.SendAsync("{\"t\":\"event\",\"seq\":12,\"epoch\":\"epoch-x\",\"kind\":\"state\"}");
                await s.SendAsync("{\"t\":\"event\",\"seq\":13,\"epoch\":\"epoch-x\",\"kind\":\"state\",\"payload\":{\"scopes\":7}}");
                await s.SendAsync($"{{\"t\":\"event\",\"seq\":14,\"epoch\":\"epoch-x\",\"kind\":\"state\",\"payload\":{extra}}}");
                await s.SendAsync(Frames.Serialize(new EventFrame(15, "epoch-x", EventKinds.Realtime, ProtocolJson.ToElement(new RealtimeEvent(RealtimeKind.ChatChanged, "chat-15")))));
            }
        });
        var cache = new ServerStateCache();
        var feed = new RealtimeFeedProxy(client, cache);
        var heard = new Receiver();
        using var cancel = new CancellationTokenSource();
        var runner = feed.RunAsync(heard.Receive, cancel.Token);
        await Until(() => heard.Count == 1 && feed.Position.Since == 15, "the stream");
        Check(cache.Current is { } held && held.Messenger.Connected && held.Scopes[0].WindowReads == WindowReads.PerChat && heard.Received[0].ChatId == "chat-15", "the unreadable states and the extra members");
        cancel.Cancel();
        await Within(runner);
        Console.WriteLine("PASS A state is an event of its own kind that follows the opening resync at the same position; a client with no cache moves past it unheard; one that cannot read a state skips it, keeps the last, and ignores a newer host's extra members");
    }

    // ---- The log ----

    private static async Task EventLogAsync()
    {
        var source = new Source();
        using var log = new EventLog(source, subscriberQueue: 3);
        // No state yet: a resync stands alone.
        using (var alone = log.Subscribe())
        {
            var first = await Within(alone.ReadAsync());
            Check(first is { IsResync: true } && log.LatestState is null);
        }
        var one = Sample();
        var seq = log.AppendState(one);
        Check(log.LatestState == one && log.Head == seq);
        // A fresh subscriber: the resync, then the state, at the head.
        using (var fresh = log.Subscribe())
        {
            var items = new List<EventItem> { (await Within(fresh.ReadAsync()))!, (await Within(fresh.ReadAsync()))! };
            Check(items[0].IsResync && items[1].State == one && items[0].Seq == log.Head && items[1].Seq == log.Head, "a resync is followed by the current state");
        }
        // A resumed subscriber is replayed what it missed, a state included, and no resync.
        using (var resumed = log.Subscribe(seq - 1 + 0, log.Epoch))
        {
            var item = await Within(resumed.ReadAsync());
            Check(item is { State: not null } && !resumed.Resync && item.Seq == seq);
        }
        // A reader that falls behind loses its queue to a resync, and the newest state it was sent, dropped or not,
        // comes back after it.
        using var slow = log.Subscribe(log.Head, log.Epoch);
        var older = Sample(messenger: true);
        var newer = Sample(messenger: true, google: true);
        log.Append(new RealtimeEvent(RealtimeKind.ChatChanged, "a"));
        log.AppendState(older);
        log.Append(new RealtimeEvent(RealtimeKind.ChatChanged, "b"));
        log.AppendState(newer);
        log.Append(new RealtimeEvent(RealtimeKind.ChatChanged, "c"));
        log.Append(new RealtimeEvent(RealtimeKind.ChatChanged, "d"));
        Check(log.Overflows >= 1);
        var got = new List<EventItem>();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { while (true) got.Add((await slow.ReadAsync(cancel.Token))!); }
        catch (OperationCanceledException) { }
        var cut = got.FindIndex(item => item.IsResync);
        Check(cut >= 0 && got[cut + 1].State == newer, "the resync that replaced the queue was not followed by the newest state");
        Check(got.Select(item => item.Seq).SequenceEqual(got.Select(item => item.Seq).Order()), "items out of order after an overflow");
        // And after the queue has been replaced, what comes later is still delivered.
        log.Append(new RealtimeEvent(RealtimeKind.ChatChanged, "e"));
        Check((await Within(slow.ReadAsync()))!.Event?.ChatId == "e");

        // The hook sees a source event before it is recorded, and a hook that throws does not fail the feed.
        var order = new List<string>();
        EventLog? hooked = null;
        var hookSource = new Source();
        hooked = new EventLog(hookSource, log: null) { BeforeSourceEvent = change => { order.Add("before:" + change.ChatId + ":" + hooked!.Head); throw new InvalidOperationException("ignored"); } };
        using (hooked)
        {
            using var reader = hooked.Subscribe();
            await Within(reader.ReadAsync());
            await hookSource.Emit(new RealtimeEvent(RealtimeKind.ChatChanged, "x"));
            Check((await Within(reader.ReadAsync()))!.Event?.ChatId == "x" && order.SequenceEqual(["before:x:0"]), string.Join(",", order));
        }
        Console.WriteLine("PASS Every resync, the opening one or the one that replaces an overflowed queue, is followed by the newest state; a resumed subscriber is replayed the states it missed; a hook sees a source event before it is recorded");
    }

    // A service that stops for sign-in is said so in the server's state, from the account's own health beside its helper,
    // so a client that restarts or resumes, and is never told the stop again, still knows, and so does a server that
    // restarts while it waits: nothing remembers the event. A drop keeps the wait, being seen connected ends it, and a drop
    // after that is only a drop. Voice's recovery still says Disconnected and its failed renewal AuthenticationRequired.
    private static async Task SignInWaitsAsync()
    {
        using var rig = new Rig();
        rig.Voice.KnownAccountKeys = [VoiceKey];
        rig.Host.Configure(ProviderScopes.Messenger, true);
        rig.Host.Configure(VoiceScope, true);
        var m = rig.Proxy();
        using var stop = new CancellationTokenSource();
        var running = rig.Feed.RunAsync(new Receiver().Receive, stop.Token);
        await Until(() => rig.Cache.HasState, "the first state");
        bool Waits(string id) => m.Health(id).WaitsOnUser;

        rig.Host.Stop(ProviderScopes.Messenger, AccountHealthReasons.AccountCheck);
        await rig.Source.Emit(new RealtimeEvent(RealtimeKind.AuthenticationRequired, Scope: ProviderScopes.Messenger));
        await Until(() => Waits(ProviderScopes.Messenger), "the sign-in stop in the state");
        Check(Waits("messenger:9") && m.Health("messenger:9").Reason == AccountHealthReasons.AccountCheck && !Waits(VoiceScope) && !Waits(ProviderScopes.Instagram));
        var row = rig.Publisher.Latest!.Value.State.Scopes.Single(s => s.Scope == ProviderScopes.Messenger);
        Check(row is { Health: AccountHealthWords.WaitsOnSignIn, Reason: AccountHealthReasons.AccountCheck, WaitsOnSignIn: true, Configured: true, Connected: false },
            "the stop's words, and the flags an older client reads: " + row);
        // A fresh reader of the same server, as a restarted client is, is told it by the state alone.
        var restarted = new ServerStateCache();
        restarted.Apply(rig.Publisher.Latest!.Value.State);
        Check(restarted.Health("messenger:9").WaitsOnUser, "a client that was not told the stop");
        // A server restarted while it waits, which hears no stop again, says it from its first look, to a client of it.
        using (var again = rig.Restarted())
        using (var protocol = ProtocolRig.Start(again.Server.Services, "0.0.0-test", journal: again.Journal))
        {
            var events = await Within(protocol.Client.SubscribeEventsAsync(null, null));
            Check((await Within(events.ReadAsync()))!.IsResync);
            Check((await Within(events.ReadAsync()))!.State?.Scopes.Single(s => s.Scope == ProviderScopes.Messenger) is { WaitsOnSignIn: true, Health: AccountHealthWords.WaitsOnSignIn },
                "a restarted server forgot the wait");
        }
        // A reader resuming from a cursor it kept across its own restart, past the stop and the state that said it (the
        // phone), is given the state too.
        using (var resumed = rig.Log.Subscribe(rig.Log.Head, rig.Log.Epoch))
        {
            var first = await Within(resumed.ReadAsync());
            Check(!resumed.Resync && first?.State?.Scopes.Single(s => s.Scope == ProviderScopes.Messenger).WaitsOnSignIn == true, "a resumed reader was not given the state");
        }
        await rig.Source.Emit(new RealtimeEvent(RealtimeKind.Disconnected, Scope: ProviderScopes.Messenger));
        rig.Publisher.Refresh();
        Check(Waits(ProviderScopes.Messenger), "a drop ended the wait");
        // A Connected the ports do not agree with yet ends nothing; seen connected, it ends.
        await rig.Source.Emit(new RealtimeEvent(RealtimeKind.Connected, Scope: ProviderScopes.Messenger));
        Check(rig.Publisher.Latest!.Value.State.Scopes.Single(s => s.Scope == ProviderScopes.Messenger).WaitsOnSignIn, "a Connected the ports deny ended the wait");
        rig.Host.Connect(ProviderScopes.Messenger, true);
        await rig.Source.Emit(new RealtimeEvent(RealtimeKind.Connected, Scope: ProviderScopes.Messenger));
        await Until(() => m.IsScopeConnected(ProviderScopes.Messenger), "the reconnect in the state");
        Check(!Waits(ProviderScopes.Messenger), "a reconnect left the wait");
        rig.Host.Connect(ProviderScopes.Messenger, false);
        await rig.Source.Emit(new RealtimeEvent(RealtimeKind.Disconnected, Scope: ProviderScopes.Messenger));
        await Until(() => !m.IsScopeConnected(ProviderScopes.Messenger), "the drop in the state");
        Check(!Waits(ProviderScopes.Messenger) && m.Health(ProviderScopes.Messenger) == AccountHealth.Reconnecting, "a drop after the reconnect read as a sign-in stop");

        // Voice's backend still says its changes as events: connected, recovering (Disconnected), then the renewal failed.
        var voice = new Dictionary<string, RealtimeKind>(StringComparer.Ordinal);
        void Voice(bool connected, bool needsSignIn, params RealtimeKind[] expected)
        {
            var changes = GoogleVoiceBackend.ConnectionChanges(voice, [(VoiceKey, connected, needsSignIn)]);
            Check(changes.Select(change => change.Kind).SequenceEqual(expected) && changes.All(change => change.Scope == VoiceScope), string.Join(",", changes.Select(change => change.Kind)));
        }
        Voice(true, false, RealtimeKind.Connected);
        Voice(false, false, RealtimeKind.Disconnected);
        Voice(false, true, RealtimeKind.AuthenticationRequired);
        Voice(false, true);
        Check(GoogleVoiceBackend.ConnectionChanges(voice, []).Single() is { Kind: RealtimeKind.Disconnected } && voice.Count == 0, "a Voice account signed out");
        stop.Cancel();
        await Within(running);
        Console.WriteLine("PASS A service that stops for sign-in is said so in the server's state from its own health, also after the server restarts; a drop keeps it and a later drop is only a drop");
    }

    // ---- The flow ----

    private static async Task FlowAsync()
    {
        using var rig = new Rig();
        var m = rig.Proxy();
        var receiver = new Receiver();
        using var stop = new CancellationTokenSource();
        var running = rig.Feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => rig.Cache.HasState, "the first state");
        Check(!m.AnyConnected && !m.IsScopeConnected(ProviderScopes.Messenger) && m.HasLocalActionOptions);

        // A connection event: the state that says so is in the log before it, so the reader told "connected" already
        // holds it.
        var atEvent = new ConcurrentDictionary<RealtimeKind, bool>();
        receiver.Before = change =>
        {
            if (change.Kind is RealtimeKind.Connected or RealtimeKind.Disconnected) atEvent[change.Kind] = m.IsScopeConnected(change.Scope!);
        };
        rig.Host.Connect(ProviderScopes.Messenger, true);
        var head = rig.Log.Head;
        await rig.Source.Emit(new RealtimeEvent(RealtimeKind.Connected, Scope: ProviderScopes.Messenger));
        await Until(() => atEvent.ContainsKey(RealtimeKind.Connected), "the Connected event");
        Check(atEvent[RealtimeKind.Connected], "Connected was delivered before the state that says so");
        Check(rig.Log.Head == head + 2, "a state and an event were recorded: " + (rig.Log.Head - head));
        Check(m.AnyConnected && m.IsConnected("messenger:9") && !m.IsConnected("instagram:9"));
        rig.Host.Connect(ProviderScopes.Messenger, false);
        await rig.Source.Emit(new RealtimeEvent(RealtimeKind.Disconnected, Scope: ProviderScopes.Messenger));
        await Until(() => atEvent.ContainsKey(RealtimeKind.Disconnected), "the Disconnected event");
        Check(atEvent[RealtimeKind.Disconnected] == false && !m.AnyConnected, "Disconnected was delivered before the state that says so");
        rig.Host.Configure(ProviderScopes.Google, true);
        rig.Host.SignInOnly = true;
        await rig.Source.Emit(new RealtimeEvent(RealtimeKind.AuthenticationRequired, Scope: ProviderScopes.Google, SignInOnly: true));
        await Until(() => m.Health(ProviderScopes.Google).Google == GoogleLink.SignInNeedsRenewing, "the sign-in refusal in the state");
        Check(!m.IsScopeConnected(ProviderScopes.Google));

        // An event that is not about the connection looks at nothing, and an unchanged state appends nothing.
        var quiet = rig.Log.Head;
        await rig.Source.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, "google-direct:1", ["m"]));
        Check(rig.Log.Head == quiet + 1, "a message event recorded more than itself");
        var appended = rig.Publisher.Appended;
        for (var n = 0; n < 3; n++) Check(!rig.Publisher.Refresh());
        Check(rig.Publisher.Appended == appended && rig.Log.Head == quiet + 1, "an unchanged state was appended");

        // An account's Changed counts as a change even when the snapshot shows nothing: the state differs by its
        // revision.
        var messengerChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Cache.MessengerChanged += (_, _) => messengerChanged.TrySetResult();
        rig.Messenger.Raise();
        await Within(messengerChanged.Task);
        Check(rig.Cache.Current!.Revisions.Messenger == 1 && rig.Publisher.Appended == appended + 1);
        // A change in a snapshot: the account port's own Changed announces it, and the proxy's State is the new one.
        var voiceChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Cache.VoiceChanged += (_, _) => voiceChanged.TrySetResult();
        rig.Voice.Accounts = [new GoogleVoiceAccountState(VoiceKey, "+15550100", "Connected", 5, true)];
        rig.Voice.KnownAccountKeys = [VoiceKey];
        rig.Host.Connect(VoiceScope, true);
        rig.Host.Configure(VoiceScope, true);
        rig.Voice.Raise();
        await Within(voiceChanged.Task);
        var voice = new GoogleVoiceAccountsProxy(rig.Protocol.Client, rig.Cache);
        Check(voice.Accounts.Single().ConversationCount == 5 && voice.KnownAccountKeys.SequenceEqual([VoiceKey]) && m.IsScopeConnected(VoiceScope) && m.IsConfigured(VoiceScope));
        // The default SMS line is part of Google's snapshot but announced by its own event.
        rig.Google.State = rig.Google.State with { DefaultSmsLine = "Not the default SMS app" };
        rig.Google.RaiseDefaultSms();
        await Until(() => rig.Cache.Google.DefaultSmsLine == "Not the default SMS app", "the default SMS line");
        stop.Cancel();
        await Within(running);
        Console.WriteLine("PASS Host changes reach the proxy's synchronous answers through a state event: before the connection event that announced them, on an account's Changed, and on the default SMS app; an unchanged state appends nothing");
    }

    private static async Task ResumeAndLossAsync()
    {
        using var rig = new Rig();
        var m = rig.Proxy();
        var receiver = new Receiver();
        using var first = new CancellationTokenSource();
        var running = rig.Feed.RunAsync(receiver.Receive, first.Token);
        await Until(() => rig.Cache.HasState);
        first.Cancel();
        await Within(running);
        var position = rig.Feed.Position;

        // While the client is away the server's state changes; the resumed subscription replays the state it missed,
        // with no resync.
        rig.Host.Connect(ProviderScopes.Instagram, true);
        rig.Host.Configure(ProviderScopes.Instagram, true);
        Check(rig.Publisher.Refresh());
        Check(!m.IsScopeConnected(ProviderScopes.Instagram), "the cache moved with nobody reading");
        var before = receiver.Count;
        using var second = new CancellationTokenSource();
        running = rig.Feed.RunAsync(receiver.Receive, second.Token);
        await Until(() => m.IsScopeConnected(ProviderScopes.Instagram), "the replayed state");
        // Fixed: a resync that should not be delivered has no event to wait for, only time for it to arrive.
        await Task.Delay(100);
        Check(receiver.Count == before, "a resumed subscription delivered a resync or an event the application did not miss: " + (receiver.Count - before));
        Check(rig.Feed.Position.Epoch == position.Epoch && rig.Feed.Position.Since > position.Since);

        // Losing the connection: nothing counts as connected, configured things stay configured, and the cache says it
        // changed.
        rig.Host.Connect(ProviderScopes.Messenger, true);
        rig.Host.Configure(ProviderScopes.Messenger, true);
        rig.Publisher.Refresh();
        await Until(() => m.IsScopeConnected(ProviderScopes.Messenger));
        var changes = 0;
        rig.Cache.StateChanged += (_, _) => Interlocked.Increment(ref changes);
        rig.Protocol.Client.Close();
        // The cache marks itself lost under its lock and raises StateChanged after it, on the connection's thread:
        // waiting on the flag alone reads the count in between, about one run in four when other suites run before
        // this one.
        await Until(() => rig.Cache.IsLost && Volatile.Read(ref changes) >= 1, "the loss and its change");
        Check(!m.AnyConnected && !m.IsScopeConnected(ProviderScopes.Messenger) && !m.IsConnected("messenger:1") && m.IsConfigured(ProviderScopes.Messenger) && changes >= 1);
        Check(!rig.Cache.CanSave(Att("google-media:1")), "a lost host saves nothing");
        second.Cancel();
        // The run ends in its pause between subscriptions as often as in one, and a cancel there is the caller's own
        // cancellation.
        try { await Within(running); } catch (OperationCanceledException) { }

        // The cache's own rules for coming back: a resumed subscription means no state was missed; one that began with
        // a resync waits for its state.
        var cache = new ServerStateCache();
        cache.Apply(Sample(messenger: true));
        cache.MarkLost();
        Check(cache.IsLost && !cache.AnyConnected);
        cache.Resubscribed(resync: true);
        Check(cache.IsLost, "a resync does not end the loss by itself");
        cache.Apply(Sample(messenger: true));
        Check(!cache.IsLost && cache.AnyConnected, "the state that follows a resync ends it, even an identical one");
        cache.MarkLost();
        cache.Resubscribed(resync: false);
        Check(!cache.IsLost && cache.AnyConnected, "a resumed subscription ends it");
        Console.WriteLine("PASS A client that was away resumes and is replayed the state it missed with no resync; a lost connection means nothing is connected until a state or a resumed subscription says otherwise");
    }

    private static async Task LateSubscriberAsync()
    {
        using var rig = new Rig();
        rig.Host.Connect(ProviderScopes.Messenger, true);
        rig.Host.Configure(ProviderScopes.Messenger, true);
        rig.Publisher.Refresh();
        for (var n = 0; n < 50; n++) rig.Log.Append(new RealtimeEvent(RealtimeKind.ChatChanged, "chat-" + n));
        // A second connection that subscribes only now holds the current state as soon as it has been told to read
        // everything again.
        var late = ProtocolRig.Start(new ProtocolServices(Events: rig.Log), "0.0.0-test");
        var cache = new ServerStateCache();
        var feed = new RealtimeFeedProxy(late.Client, cache);
        var receiver = new Receiver();
        using var stop = new CancellationTokenSource();
        var running = feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => cache.HasState && receiver.Count >= 1, "a state for a late subscriber");
        Check(receiver.Received[0].Kind == RealtimeKind.ResyncRequired && JsonSerializer.Serialize(cache.Current, ProtocolJson.Options) == JsonSerializer.Serialize(rig.Publisher.Latest!.Value.State, ProtocolJson.Options)
            && cache.IsScopeConnected(ProviderScopes.Messenger));
        stop.Cancel();
        await Within(running);
        late.Dispose();
        Console.WriteLine("PASS A subscriber that arrives late is told to read everything again and holds the host's current state at once");
    }

    private static async Task SafetyNetAsync()
    {
        // Nothing announces this change; the timer finds it.
        using var rig = new Rig(interval: TimeSpan.FromMilliseconds(30));
        var m = rig.Proxy();
        var receiver = new Receiver();
        using var stop = new CancellationTokenSource();
        var running = rig.Feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => rig.Cache.HasState);
        rig.Host.Connect(ProviderScopes.Instagram, true);
        await Until(() => m.IsScopeConnected(ProviderScopes.Instagram), "the timer finding a change nothing announced");
        var appended = rig.Publisher.Appended;
        // Fixed: a state that should not be appended has no event to wait for, only time for the timer to append it.
        await Task.Delay(200);
        Check(rig.Publisher.Appended == appended, "the timer appended a state that had not changed");
        stop.Cancel();
        await Within(running);
        Console.WriteLine("PASS The timer finds a change no event announced, and appends only when the state differs");
    }

    // ---- Logs and the switch ----

    private static void LogLines()
    {
        var root = RepositoryRoot();
        var lines = new[] { "protocol state appended scopes=4 voice=1", "protocol state build failed" };
        Check(lines.All(line => Regex.IsMatch(line, "^protocol state (appended scopes=\\d+ voice=\\d+|build failed)$")));
        foreach (var path in new[] { "src/MessageLink.Protocol/StatePublisher.cs", "src/MessageLink.Protocol/ServerStateCache.cs", "src/MessageLink.Protocol/ServerStateBuilder.cs", "src/MessageLink.Protocol/AccountProxies.cs" })
            foreach (Match match in Regex.Matches(System.IO.File.ReadAllText(Path.Combine(root, path)), "Write\\(\\$?\"([^\"]*)\"\\)"))
                Check(!Regex.IsMatch(match.Groups[1].Value, "\\{(?!state\\.Scopes\\.Count\\}|state\\.Voice\\.Count\\})"), path + " logs " + match.Value);

        // A publisher's lines, as written.
        using var rig = new Rig();
        rig.Host.Connect(ProviderScopes.Messenger, true);
        rig.Publisher.Refresh();
        lock (rig.Lines) Check(rig.Lines.Where(line => line.StartsWith("protocol state", StringComparison.Ordinal)).All(line => Regex.IsMatch(line, "^protocol state appended scopes=\\d+ voice=\\d+$")) && rig.Lines.Any(line => line.StartsWith("protocol state appended", StringComparison.Ordinal)));
        var failing = new List<string>();
        using (var log = new EventLog(new Source()))
        using (var publisher = new StatePublisher(log, () => throw new InvalidOperationException("secret-detail"), TimeSpan.FromHours(1), failing.Add))
            Check(!publisher.Refresh() && failing.SequenceEqual(["protocol state build failed"]) && log.Head == 0, "a build that fails appends nothing and says only that");
        Console.WriteLine("PASS The state's log lines are fixed words and counts: no scope, account, number, name or exception text");
    }

    // A client of a server's account ports are the proxies over the cache its link keeps; the real adapters are the
    // servers' (AddBackends), and the sample has stand-ins.
    private static void Switch()
    {
        var root = RepositoryRoot();
        var protocol = AppSource.Protocol(root);
        var seams = AppSource.Seams(root);
        var host = System.IO.File.ReadAllText(Path.Combine(root, "src/MessageLink.Server/ProtocolServer.cs"));
        var backends = System.IO.File.ReadAllText(Path.Combine(root, "src/MessageLink.Backends/Services/BackendServices.cs"));
        Check(protocol.Contains("if (!LocalRequested) return;", StringComparison.Ordinal), "a run that is not a server's client registers the client's ports");
        foreach (var port in new[] { "IMessengerAccount", "IInstagramAccount", "IGoogleMessagesAccount", "IGoogleVoiceAccounts" })
        {
            Check(protocol.Contains($"ServiceDescriptor.Singleton<{port}>(sp => Ports(sp).", StringComparison.Ordinal), port + " is not its proxy for a client");
            Check(backends.Contains($"AddSingleton<{port},", StringComparison.Ordinal), port + " is no longer the real adapter on a server");
        }
        Check(System.IO.File.ReadAllText(Path.Combine(root, "src/MessageLink.App/Services/LocalLink.cs")).Contains("State = new ServerStateCache();", StringComparison.Ordinal)
            && host.Contains("BeforeSourceEvent = change => publisher?.Watch(change)", StringComparison.Ordinal) && host.Contains("statePublisher.Start()", StringComparison.Ordinal)
            && seams.Contains("new MessagingProxy(client, state,", StringComparison.Ordinal) && seams.Contains("new DirectoryProxy(client, state)", StringComparison.Ordinal)
            && seams.Contains("new MediaProxy(client, state,", StringComparison.Ordinal) && seams.Contains("new RealtimeFeedProxy(client, state)", StringComparison.Ordinal)
            && host.Contains("StatePublisher.Dispose()", StringComparison.Ordinal), "the host does not push its state to the proxies' cache");
        // The Host library is what a Linux host will run: it and every MessageLink assembly it reaches name no Windows
        // or WinUI assembly, and its project is plain net10.0.
        var project = System.IO.File.ReadAllText(Path.Combine(root, "src/MessageLink.Server/MessageLink.Server.csproj"));
        Check(Regex.IsMatch(project, "<TargetFramework>net10\\.0</TargetFramework>") && !project.Contains("WindowsAppSDK", StringComparison.OrdinalIgnoreCase), "the Host project is not plain net10.0");
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<AssemblyName>();
        pending.Enqueue(typeof(MessageLink.Server.ProtocolServer).Assembly.GetName());
        var windowsNames = new List<string>();
        while (pending.Count > 0)
        {
            var name = pending.Dequeue();
            if (!reached.Add(name.Name!)) continue;
            foreach (var reference in Assembly.Load(name).GetReferencedAssemblies())
            {
                var other = reference.Name!;
                if (other.StartsWith("MessageLink.", StringComparison.Ordinal)) pending.Enqueue(reference);
                else if (other.StartsWith("Microsoft.Windows", StringComparison.Ordinal) || other.StartsWith("Microsoft.UI", StringComparison.Ordinal) || other.StartsWith("WinRT", StringComparison.Ordinal)
                    || other.StartsWith("Windows.", StringComparison.Ordinal) || other.StartsWith("Microsoft.Web.WebView2", StringComparison.Ordinal) || other == "System.Windows.Forms" || other == "PresentationFramework")
                    windowsNames.Add(name.Name + " -> " + other);
            }
        }
        Check(reached.Contains("MessageLink.Server") && reached.Contains("MessageLink.Backends") && !reached.Contains("MessageLink"), "the Host library's reach is not what it should be: " + string.Join(", ", reached));
        Check(windowsNames.Count == 0, "the Host library reaches a Windows assembly: " + string.Join(", ", windowsNames));
        Console.WriteLine("PASS A client's proxies and account ports read the server's pushed state through its link's cache; the real adapters are the servers'");
    }

    // MessageLinkServer.exe carries no Windows App SDK, so the library it shares with the app may use only the Windows
    // SDK's own projection and WebView2 (the Google renewal's browser, ServerSignInChecks.BrowserLibrary): not the SDK
    // package, WinUI or XAML, in its project, its packages, its sources or the assembly it builds.
    private static void WindowsLibrary()
    {
        var root = RepositoryRoot();
        var folder = Path.Combine(root, "src", "MessageLink.Windows");
        var project = Regex.Replace(System.IO.File.ReadAllText(Path.Combine(folder, "MessageLink.Windows.csproj")), "<!--.*?-->", "", RegexOptions.Singleline);
        Check(Regex.IsMatch(project, "<TargetFramework>net10\\.0-windows10\\.0\\.\\d+\\.0</TargetFramework>"), "the Windows library is not a net10.0-windows project");
        foreach (var word in new[] { "WindowsAppSDK", "WinUI", "UseWPF", "UseWindowsForms", ".xaml" })
            Check(!project.Contains(word, StringComparison.OrdinalIgnoreCase), "the Windows library's project names " + word);
        foreach (var reference in Regex.Matches(project, "ProjectReference Include=\"([^\"]+)\"").Select(match => match.Groups[1].Value))
            Check(reference.Contains("MessageLink.Core", StringComparison.Ordinal) || reference.Contains("MessageLink.Presentation", StringComparison.Ordinal)
                || reference.Contains("MessageLink.Backends", StringComparison.Ordinal), "the Windows library references " + reference);
        var locks = System.IO.File.ReadAllText(Path.Combine(folder, "packages.lock.json"));
        Check(!Regex.IsMatch(locks, "\"(Microsoft\\.WindowsAppSDK|Microsoft\\.WinUI)[^\"]*\""), "the Windows library's packages include the App SDK or WinUI");
        foreach (var source in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
            Check(!Regex.IsMatch(System.IO.File.ReadAllText(source), "Microsoft\\.(UI|Windows\\.(AppLifecycle|AppNotifications|ApplicationModel|PushNotifications|Storage|Management|Security|System))|DispatcherQueue"),
                Path.GetFileName(source) + " names the App SDK or WinUI");

        var built = Directory.EnumerateFiles(Path.Combine(folder, "bin"), "MessageLink.Windows.dll", SearchOption.AllDirectories).OrderByDescending(System.IO.File.GetLastWriteTimeUtc).FirstOrDefault();
        Check(built is not null, "the Windows library is not built; build the solution before the harness");
        using var stream = System.IO.File.OpenRead(built!);
        using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
        var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
        var references = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToList();
        var allowed = new[] { "System.", "MessageLink.", "netstandard", "mscorlib", "WinRT.Runtime", "Microsoft.Windows.SDK.NET", "Microsoft.Web.WebView2.Core" };
        var foreign = references.Where(name => !allowed.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))).ToList();
        Check(foreign.Count == 0, "the Windows library's assembly references " + string.Join(", ", foreign));
        Console.WriteLine("PASS The Windows library names neither the Windows App SDK, WinUI nor XAML, in its project, packages, sources or built assembly");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolStateChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
