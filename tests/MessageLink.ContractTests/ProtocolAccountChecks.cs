using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;
using Frames = MessageLink.Protocol.Frames;

// The account actions on the wire: every action the four account ports expose is a protocol method, the ones that
// change an account or a session are journaled mutations, credentials cross only as their parameters, a sign-in's
// progress reaches only the connection that made the call, an answer follows the state it caused, and the facts no
// state shows arrive as account signals. The four account fakes record what reached them; nothing here touches a
// provider, a store or an account.
internal static class ProtocolAccountChecks
{
    public static async Task RunAsync()
    {
        Catalogue();
        await ConformanceAsync();
        await WireMethodsAsync();
        await JournalAsync();
        await InterruptedAsync();
        await CancelAsync();
        await RestoreStopsAsync();
        await ErrorWordsAsync();
        await CredentialsAsync();
        await ProfileCookiesAsync();
        await ProgressAsync();
        await ScriptedPeerAsync();
        await AnswersFollowStateAsync();
        await SignalsAsync();
        await RememberedAsync();
        await ProxiesAsync();
        MembershipRule();
        SourceRules();
    }

    // ---- What this suite owns ----

    private static readonly string[] Extras = [ProtocolMethods.HistoryCanReadWindow, ProtocolMethods.ContactsFindDirect, ProtocolMethods.AttachmentsCanSendBatch, ProtocolMethods.SearchScopeDescription];

    // Every accounts.* method but accounts.list (the backend's list of accounts), and the four answers the proxies
    // could not get over the wire.
    private static readonly string[] Methods =
    [
        .. typeof(ProtocolMethods).GetFields().Where(field => field.IsLiteral && field.Name.StartsWith("Accounts", StringComparison.Ordinal) && field.Name != nameof(ProtocolMethods.AccountsList)
            && !HermesChecks.Owns((string)field.GetRawConstantValue()!))
            .Select(field => (string)field.GetRawConstantValue()!),
        .. Extras,
    ];

    /// <summary>Whether a catalogue method is one of these: the other protocol suites leave it to this one.</summary>
    public static bool Owns(string method) => Methods.Contains(method);

    private static readonly string[] Mutations =
    [
        ProtocolMethods.AccountsMessengerConnect, ProtocolMethods.AccountsMessengerRestore, ProtocolMethods.AccountsMessengerEnableEncrypted,
        ProtocolMethods.AccountsMessengerEnableEncryptedAfterSignIn, ProtocolMethods.AccountsMessengerSignOut,
        ProtocolMethods.AccountsInstagramResume, ProtocolMethods.AccountsInstagramConnect, ProtocolMethods.AccountsInstagramRestore, ProtocolMethods.AccountsInstagramSignOut,
        ProtocolMethods.AccountsGoogleSignIn, ProtocolMethods.AccountsGoogleSetHistoryIndexing, ProtocolMethods.AccountsGoogleReset, ProtocolMethods.AccountsGoogleForgetAvatars,
        ProtocolMethods.AccountsVoiceRestore, ProtocolMethods.AccountsVoiceAdd, ProtocolMethods.AccountsVoiceSignOut,
    ];

    private const string Marker = "CKVALUE-7f3a9";

    private static Dictionary<string, string> Cookies(string tag = "a") => new() { ["cookie-" + tag] = "value-" + tag, ["tag"] = tag };

    private static string Describe(IReadOnlyDictionary<string, string>? cookies) =>
        cookies is null ? "<saved>" : string.Join(",", cookies.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));

    // ---- The fakes: each action is counted by its wire name and keeps the arguments it was handed ----

    private sealed class Calls
    {
        private readonly ConcurrentDictionary<string, int> counts = new();
        private readonly ConcurrentDictionary<string, string> last = new();
        // Runs first in every call, with the wire name of the method: where a test blocks or throws.
        public Func<string, CancellationToken, Task> Enter = (_, _) => Task.CompletedTask;
        public Task Note(string method, string arguments, CancellationToken cancellationToken = default)
        {
            counts.AddOrUpdate(method, 1, (_, count) => count + 1);
            last[method] = arguments;
            return Enter(method, cancellationToken);
        }
        // For the synchronous members, whose hook may only delay.
        public void NoteSync(string method, string arguments) => Note(method, arguments).GetAwaiter().GetResult();
        public int CountOf(string method) => counts.GetValueOrDefault(method);
        public string? LastOf(string method) => last.GetValueOrDefault(method);
    }

    private sealed class MessengerFake : IMessengerAccount
    {
        public readonly Calls Log = new();
        public volatile bool WaitForStop, StopSeen;
        public MessengerAccountState State { get; set; } = new(false, false, false, MessengerEncryption.Unknown);
        public event EventHandler? Changed;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
        public async Task<bool> HasUsableSavedSessionAsync(CancellationToken cancellationToken = default) { await Log.Note(ProtocolMethods.AccountsMessengerHasSavedSession, "", cancellationToken); return true; }
        public async Task<int> ConnectAsync(Dictionary<string, string>? cookies, CancellationToken cancellationToken = default)
        {
            await Log.Note(ProtocolMethods.AccountsMessengerConnect, Describe(cookies), cancellationToken);
            State = State with { Connected = true, Saved = true };
            return 3;
        }
        public async Task<AccountRestore> RestoreAsync(Func<bool> stopped)
        {
            await Log.Note(ProtocolMethods.AccountsMessengerRestore, "");
            if (!WaitForStop) return new AccountRestore(2);
            while (!stopped()) await Task.Delay(5);
            StopSeen = true;
            return new AccountRestore(null, Skipped: true);
        }
        public async Task<string> DescribeAsync(CancellationToken cancellationToken = default) { await Log.Note(ProtocolMethods.AccountsMessengerDescribe, "", cancellationToken); return "Messenger has sent 12 messages."; }
        public async Task<bool> RefreshEncryptedStateAsync(CancellationToken cancellationToken = default)
        {
            await Log.Note(ProtocolMethods.AccountsMessengerRefreshEncrypted, "", cancellationToken);
            State = State with { Encrypted = MessengerEncryption.Ready };
            return true;
        }
        public async Task<string?> EnableEncryptedAsync(CancellationToken cancellationToken = default)
        {
            await Log.Note(ProtocolMethods.AccountsMessengerEnableEncrypted, "", cancellationToken);
            State = State with { EncryptedEnabled = true };
            return null;
        }
        public async Task<string?> EnableEncryptedAfterSignInAsync() { await Log.Note(ProtocolMethods.AccountsMessengerEnableEncryptedAfterSignIn, ""); return "e2ee_failed"; }
        public async Task SignOutAsync()
        {
            await Log.Note(ProtocolMethods.AccountsMessengerSignOut, "");
            State = State with { Connected = false, Saved = false };
        }
    }

    private sealed class InstagramFake : IInstagramAccount
    {
        public readonly Calls Log = new();
        public volatile bool Held;
        public InstagramAccountState State { get; set; } = new(false, false, null, null);
        public event EventHandler? Changed;
        public event EventHandler? ReconnectAbandoned;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
        public void Abandon() => ReconnectAbandoned?.Invoke(this, EventArgs.Empty);
        public async Task<int> ResumeAsync(CancellationToken cancellationToken = default) { await Log.Note(ProtocolMethods.AccountsInstagramResume, "", cancellationToken); State = State with { Connected = true, Saved = true }; return 1; }
        public async Task<int> ConnectAsync(Dictionary<string, string> cookies, CancellationToken cancellationToken = default)
        {
            await Log.Note(ProtocolMethods.AccountsInstagramConnect, Describe(cookies), cancellationToken);
            State = State with { Connected = true, Saved = true, AccountId = "acct-1" };
            return 2;
        }
        public async Task<AccountRestore> RestoreAsync(Func<bool> stopped)
        {
            await Log.Note(ProtocolMethods.AccountsInstagramRestore, "");
            if (!WaitToStop) return new AccountRestore(1);
            while (!stopped()) await Task.Delay(5);
            return new AccountRestore(null);
        }
        public volatile bool WaitToStop;
        public async Task SignOutAsync() { await Log.Note(ProtocolMethods.AccountsInstagramSignOut, ""); State = State with { Connected = false, Saved = false }; }
        public bool AnswersFromMemory(string chatId, string messageId) { Log.NoteSync(ProtocolMethods.AccountsInstagramAnswersFromMemory, chatId + "|" + messageId); return Held; }
    }

    private sealed class GoogleFake : IGoogleMessagesAccount
    {
        public readonly Calls Log = new();
        // What the phone asks to be matched, one report each; the tag in the cookies says whose they are.
        public int Reports = 3;
        public volatile bool FailAfterStateChange;
        public GoogleSimChip? Sim = new("SIM 2 · Carrier", "#112233");
        public GoogleMessagesAccountState State { get; set; } = new(false, false, false, false, null, null, false);
        public event EventHandler? Changed;
        public event EventHandler? SimsChanged;
        public event EventHandler? DefaultSmsAppChanged;
        public event EventHandler<bool>? RenumberedChanged;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
        public void RaiseSims() => SimsChanged?.Invoke(this, EventArgs.Empty);
        public void RaiseDefaultSms() => DefaultSmsAppChanged?.Invoke(this, EventArgs.Empty);
        public void RaiseRenumbered(bool value) => RenumberedChanged?.Invoke(this, value);

        public async Task SignInAsync(IReadOnlyDictionary<string, string> cookies, IProgress<string> pairingEmoji, CancellationToken cancellationToken, bool asNewDevice = false)
        {
            await Log.Note(ProtocolMethods.AccountsGoogleSignIn, Describe(cookies) + "|" + asNewDevice, cancellationToken);
            var tag = cookies.GetValueOrDefault("tag", "x");
            for (var i = 0; i < Reports; i++)
            {
                pairingEmoji.Report($"{tag}:{i}");
                await Task.Delay(15, cancellationToken);
            }
            if (FailAfterStateChange)
            {
                State = State with { LastSignInFailure = "pair_failed" };
                throw new BackendException(BackendFailure.AuthenticationRequired, $"Google did not accept this sign-in.");
            }
            State = State with { SignInExpired = false, PairingLost = false, LastSignInFailure = null };
        }
        // What the host's port was given beside the helper's cookies: the browser's other Google cookies, or null when
        // the client sent none.
        public volatile IReadOnlyList<GoogleProfileCookie>? ProfileCookiesSeen;
        public async Task SignInAsync(IReadOnlyDictionary<string, string> cookies, IProgress<string> pairingEmoji, CancellationToken cancellationToken, bool asNewDevice,
            IReadOnlyList<GoogleProfileCookie>? profileCookies)
        {
            ProfileCookiesSeen = profileCookies;
            await SignInAsync(cookies, pairingEmoji, cancellationToken, asNewDevice);
        }
        public GoogleSimChip? SimFor(string? chatId) { Log.NoteSync(ProtocolMethods.AccountsGoogleSimFor, chatId ?? "<null>"); return Sim; }
        public async Task SetHistoryIndexingAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            await Log.Note(ProtocolMethods.AccountsGoogleSetHistoryIndexing, enabled.ToString(), cancellationToken);
            State = State with { HistoryIndexing = enabled };
        }
        public async Task LoadRenumberedAsync() { await Log.Note(ProtocolMethods.AccountsGoogleLoadRenumbered, ""); }
        public void WarmArchive() => Log.NoteSync(ProtocolMethods.AccountsGoogleWarmArchive, "");
        public volatile int KnownCount = 1;
        public IReadOnlyList<ChatSummary> KnownConversations
        {
            get
            {
                Log.NoteSync(ProtocolMethods.AccountsGoogleKnownConversations, "");
                return [.. Enumerable.Range(0, KnownCount).Select(i => ProtocolChecks.Chat(true) with { Id = "known-" + i })];
            }
        }
        public async Task<IReadOnlyList<GoogleKnownChat>> KnownChatsForResetAsync(CancellationToken cancellationToken = default)
        {
            await Log.Note(ProtocolMethods.AccountsGoogleKnownChats, "", cancellationToken);
            return [new GoogleKnownChat("1", true, [new GoogleKnownPerson("p-1", "n-1", true), new GoogleKnownPerson("p-2", "n-2", false)])];
        }
        public async Task<IReadOnlyList<string>> AvatarCacheKeysAsync(IReadOnlyList<string> nativeIds, CancellationToken cancellationToken = default)
        {
            await Log.Note(ProtocolMethods.AccountsGoogleAvatarKeys, string.Join(",", nativeIds), cancellationToken);
            return [.. nativeIds.Select(id => "avatar:" + id)];
        }
        public async Task ForgetAvatarsAsync(CancellationToken cancellationToken = default) { await Log.Note(ProtocolMethods.AccountsGoogleForgetAvatars, "", cancellationToken); }
        public async Task ResetLocalAsync(string profile) { await Log.Note(ProtocolMethods.AccountsGoogleReset, profile); }
    }

    private sealed class VoiceFake : IGoogleVoiceAccounts
    {
        public readonly Calls Log = new();
        public IReadOnlyList<GoogleVoiceAccountState> Accounts { get; set; } = [];
        public IReadOnlyList<string> KnownAccountKeys { get; set; } = [];
        public event EventHandler? Changed;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
        public async Task<IReadOnlyList<string>> RestoreAsync(CancellationToken cancellationToken = default) { await Log.Note(ProtocolMethods.AccountsVoiceRestore, "", cancellationToken); return ["login_failed"]; }
        public async Task<GoogleVoiceAccountState> AddAsync(Dictionary<string, string> cookies, string profileId, CancellationToken cancellationToken = default)
        {
            await Log.Note(ProtocolMethods.AccountsVoiceAdd, Describe(cookies) + "|" + profileId, cancellationToken);
            var added = new GoogleVoiceAccountState("fedcba9876543210", "+15550100", "Connected", 4, true);
            Accounts = [.. Accounts.Where(account => account.Key != added.Key), added];
            KnownAccountKeys = [.. KnownAccountKeys.Where(key => key != added.Key), added.Key];
            return added;
        }
        public async Task SignOutAsync(string key) { await Log.Note(ProtocolMethods.AccountsVoiceSignOut, key); Accounts = []; KnownAccountKeys = []; }
    }

    // ---- A server with the four accounts, its state publisher and any number of connections ----

    // A client's end of a connection that remembers every frame it carried either way, and whether the other end is
    // still there.
    private sealed class Tap : IFrameChannel
    {
        private readonly IFrameChannel inner;
        private readonly Channel<string> incoming = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        private readonly List<string> received = [], sent = [];

        public Tap(IFrameChannel inner)
        {
            this.inner = inner;
            _ = Task.Run(PumpAsync);
        }

        private async Task PumpAsync()
        {
            try
            {
                while (await inner.Incoming.WaitToReadAsync())
                    while (inner.Incoming.TryRead(out var text))
                    {
                        lock (received) received.Add(text);
                        await incoming.Writer.WriteAsync(text);
                    }
            }
            catch (Exception) { }
            finally { incoming.Writer.TryComplete(); }
        }

        public ChannelReader<string> Incoming => incoming.Reader;
        public ValueTask SendAsync(string frame, CancellationToken cancellationToken = default)
        {
            lock (sent) sent.Add(frame);
            return inner.SendAsync(frame, cancellationToken);
        }
        public void Close() => inner.Close();
        public string[] Received { get { lock (received) return [.. received]; } }
        public string[] Sent { get { lock (sent) return [.. sent]; } }
    }

    private sealed class Connection : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private Task? running;

        public Connection(Rig rig, bool withCache, bool feed)
        {
            // A dispatcher over the server's services and journal, with the frames tapped and the calls counted here.
            var (clientEnd, serverEnd) = ProtocolRig.CreatePair();
            Tap = new Tap(clientEnd);
            Dispatcher = new ProtocolDispatcher(serverEnd, rig.Services, "0.0.0-test", rig.Served, rig.Write, rig.Journal);
            Serving = Dispatcher.Start();
            Cache = withCache ? new ServerStateCache() : null;
            Client = new ProtocolClient(Tap, "0.0.0-test", stats: new ProtocolCallStats("protocol calls", rig.Write), log: rig.Write, cache: Cache);
            if (feed) StartFeed();
        }

        public Tap Tap { get; }
        public ProtocolDispatcher Dispatcher { get; }
        public Task Serving { get; }
        public ServerStateCache? Cache { get; }
        public ProtocolClient Client { get; }
        public RealtimeFeedProxy? Feed { get; private set; }
        public List<RealtimeEvent> Events { get; } = [];

        public void StartFeed()
        {
            Feed = new RealtimeFeedProxy(Client, Cache) { RetryDelay = TimeSpan.FromMilliseconds(20) };
            running = Feed.RunAsync((change, _) => { lock (Events) Events.Add(change); return Task.CompletedTask; }, stop.Token);
        }

        public RealtimeEvent[] Received { get { lock (Events) return [.. Events]; } }

        public async Task<Connection> ReadyAsync()
        {
            await Until(() => Cache!.HasState, "the first state");
            return this;
        }

        public MessengerAccountProxy Messenger => new(Client, Cache!);
        public InstagramAccountProxy Instagram => new(Client, Cache!);
        public GoogleMessagesAccountProxy Google => new(Client, Cache!);
        public GoogleVoiceAccountsProxy Voice => new(Client, Cache!);

        /// <summary>The operation id the newest request of <paramref name="method"/> carried.</summary>
        public string OperationIdOf(string method)
        {
            foreach (var text in Tap.Sent.Reverse())
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (root.GetProperty("t").GetString() == "req" && root.GetProperty("method").GetString() == method && root.GetProperty("params").TryGetProperty("clientOpId", out var id))
                    return id.GetString()!;
            }
            throw new InvalidOperationException("no request of " + method);
        }

        public void Dispose()
        {
            stop.Cancel();
            Client.Close();
            try { running?.Wait(TimeSpan.FromSeconds(3)); } catch (Exception) { }
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly List<Connection> connections = [];

        public MessengerFake Messenger { get; } = new();
        public InstagramFake Instagram { get; } = new();
        public GoogleFake Google { get; } = new();
        public VoiceFake Voice { get; } = new();
        public ProtocolStateChecks.StateHost Host { get; } = new();
        public Fake Misc { get; } = new();
        public ProtocolStateChecks.Source EventSource { get; } = new();
        public List<string> Lines { get; } = [];
        public EventLog Log => server.Log;
        public StatePublisher Publisher => server.Server.StatePublisher;
        public OperationJournal Journal => server.Journal;
        public ProtocolCallStats Served { get; }
        public ProtocolServices Services => server.Server.Services;
        private readonly HarnessServer server;

        // The harness's server over the account fakes, with the Fake behind its conversations, contacts and search.
        public Rig()
        {
            var builder = new ServerStateBuilder(new ServerStatePorts(Host, Host, Host, Host, Host, Host, Host, Host, Messenger, Instagram, Google, Voice, Host), AttachmentBatchRules.ItemLimit);
            server = new HarnessServer(new HarnessServerOptions
            {
                Provider = Misc, Feed = EventSource, State = _ => builder.Build, StateInterval = TimeSpan.FromHours(1), Log = Write,
                Ports = new(Contacts: Misc, FrequentContacts: Misc, Search: Misc, MessengerAccount: Messenger, InstagramAccount: Instagram, GoogleAccount: Google, VoiceAccounts: Voice),
            });
            Publisher.Attach(Messenger, Instagram, Google, Voice);
            Served = new ProtocolCallStats("protocol served", Write);
        }

        public void Write(string line)
        {
            lock (Lines) Lines.Add(line);
        }

        public string[] AllLines { get { lock (Lines) return [.. Lines]; } }

        public Connection Connect(bool withCache = true, bool feed = true)
        {
            var connection = new Connection(this, withCache, feed);
            lock (connections) connections.Add(connection);
            return connection;
        }

        public Calls[] Logs => [Messenger.Log, Instagram.Log, Google.Log, Voice.Log];
        public int CountOf(string method) => Logs.Sum(log => log.CountOf(method));
        public string? LastOf(string method) => Logs.Select(log => log.LastOf(method)).FirstOrDefault(last => last is not null);

        public void Dispose()
        {
            Connection[] all;
            lock (connections) all = [.. connections];
            foreach (var connection in all) connection.Dispose();
            server.Dispose();
        }
    }

    // ---- The catalogue ----

    private static void Catalogue()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Count == Methods.Length && Methods.Distinct().Count() == Methods.Length, "every account method is in the catalogue once");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        Check(entries.Where(entry => entry.Mutation).Select(entry => entry.Name).Order(StringComparer.Ordinal).SequenceEqual(Mutations.Order(StringComparer.Ordinal)), "the journaled mutations are the ones that change an account or a session");
        Check(entries.Where(entry => entry.Mutation).All(entry => entry.Params!.IsAssignableTo(typeof(MutationParams))), "a mutation carries a clientOpId");
        Check(entries.Where(entry => !entry.Mutation).All(entry => entry.Params is null || !entry.Params.IsAssignableTo(typeof(MutationParams))), "a read carries none");
        Check(Methods.Where(name => name.StartsWith("accounts.", StringComparison.Ordinal)).All(name => Regex.IsMatch(name, "^accounts\\.(messenger|instagram|google|voice)\\.[a-z][A-Za-z]+$")), "accounts.<service>.<verb>");

        // Nothing an account port can do is left out: every member of the four is a method, a pushed snapshot or event,
        // or classified as a synchronous member.
        var covered = ProtocolMethods.Catalog.Select(entry => entry.Member).Concat(ProxyMembers.Synchronous.Keys).ToHashSet(StringComparer.Ordinal);
        var pushed = new[] { "State", "Accounts", "KnownAccountKeys" };
        foreach (var port in new[] { typeof(IMessengerAccount), typeof(IInstagramAccount), typeof(IGoogleMessagesAccount), typeof(IGoogleVoiceAccounts) })
        {
            var members = port.GetMethods().Where(method => !method.IsSpecialName).Select(method => method.Name).Concat(port.GetProperties().Select(property => property.Name));
            foreach (var member in members.Where(member => !pushed.Contains(member)))
                Check(covered.Contains(port.Name + "." + member), port.Name + "." + member + " is neither a method nor a classified synchronous member");
        }
        Console.WriteLine($"PASS The {Methods.Length} account methods are in the catalogue and the dispatcher's routes ({Mutations.Length} journaled mutations, the rest reads), and every member of the four account ports is carried or classified");
    }

    // ---- Conformance: direct against proxied, once each ----

    private sealed record Ports(IMessengerAccount Messenger, IInstagramAccount Instagram, IGoogleMessagesAccount Google, IGoogleVoiceAccounts Voice);

    // One call per member of the ports that crosses as it is, written against the ports only, so the same line runs on
    // the fake and on the proxy.
    private static readonly Dictionary<string, Func<Ports, Task<object?>>> Cases = new()
    {
        [ProtocolMethods.AccountsMessengerHasSavedSession] = async p => await p.Messenger.HasUsableSavedSessionAsync(),
        [ProtocolMethods.AccountsMessengerDescribe] = async p => await p.Messenger.DescribeAsync(),
        [ProtocolMethods.AccountsMessengerRefreshEncrypted] = async p => await p.Messenger.RefreshEncryptedStateAsync(),
        [ProtocolMethods.AccountsMessengerConnect] = async p => await p.Messenger.ConnectAsync(Cookies("m")),
        [ProtocolMethods.AccountsMessengerRestore] = async p => await p.Messenger.RestoreAsync(() => false),
        [ProtocolMethods.AccountsMessengerEnableEncrypted] = async p => (object?)await p.Messenger.EnableEncryptedAsync() ?? "none",
        [ProtocolMethods.AccountsMessengerEnableEncryptedAfterSignIn] = async p => (object?)await p.Messenger.EnableEncryptedAfterSignInAsync() ?? "none",
        [ProtocolMethods.AccountsMessengerSignOut] = async p => { await p.Messenger.SignOutAsync(); return "done"; },
        [ProtocolMethods.AccountsInstagramResume] = async p => await p.Instagram.ResumeAsync(),
        [ProtocolMethods.AccountsInstagramConnect] = async p => await p.Instagram.ConnectAsync(Cookies("i")),
        [ProtocolMethods.AccountsInstagramRestore] = async p => await p.Instagram.RestoreAsync(() => false),
        [ProtocolMethods.AccountsInstagramSignOut] = async p => { await p.Instagram.SignOutAsync(); return "done"; },
        [ProtocolMethods.AccountsGoogleSignIn] = async p => { await p.Google.SignInAsync(Cookies("g"), new Progress<string>(), CancellationToken.None, true); return "done"; },
        [ProtocolMethods.AccountsGoogleSetHistoryIndexing] = async p => { await p.Google.SetHistoryIndexingAsync(true); return "done"; },
        [ProtocolMethods.AccountsGoogleReset] = async p => { await p.Google.ResetLocalAsync("profile-é"); return "done"; },
        [ProtocolMethods.AccountsGoogleForgetAvatars] = async p => { await p.Google.ForgetAvatarsAsync(); return "done"; },
        [ProtocolMethods.AccountsGoogleLoadRenumbered] = async p => { await p.Google.LoadRenumberedAsync(); return "done"; },
        [ProtocolMethods.AccountsGoogleKnownChats] = async p => await p.Google.KnownChatsForResetAsync(),
        [ProtocolMethods.AccountsGoogleAvatarKeys] = async p => await p.Google.AvatarCacheKeysAsync(["native-1", "native-é"]),
        [ProtocolMethods.AccountsVoiceRestore] = async p => await p.Voice.RestoreAsync(),
        [ProtocolMethods.AccountsVoiceAdd] = async p => await p.Voice.AddAsync(Cookies("v"), "profile-v"),
        [ProtocolMethods.AccountsVoiceSignOut] = async p => { await p.Voice.SignOutAsync("0123456789abcdef"); return "done"; },
    };

    private static async Task ConformanceAsync()
    {
        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();
        var direct = new Ports(rig.Messenger, rig.Instagram, rig.Google, rig.Voice);
        var proxied = new Ports(connection.Messenger, connection.Instagram, connection.Google, connection.Voice);
        foreach (var (method, call) in Cases)
        {
            var before = rig.CountOf(method);
            var expected = Json(await Within(call(direct)));
            var directArguments = rig.LastOf(method);
            var served = rig.Served.Count(method);
            var actual = Json(await Within(call(proxied)));
            Check(expected == actual, method + " differs through the transport: " + expected + " / " + actual);
            Check(directArguments is not null && rig.LastOf(method) == directArguments, method + " handed the account other arguments through the transport: " + directArguments + " / " + rig.LastOf(method));
            Check(rig.CountOf(method) == before + 2, method + " did not reach the account exactly once per call");
            Check(rig.Served.Count(method) == served + 1, method + " did not cross the transport exactly once");
            Check(expected != "null" && expected.Length > 0, method + " produced no data to compare");
        }
        Console.WriteLine($"PASS All {Cases.Count} account methods that cross as the ports have them give the same JSON and the account the same arguments direct and through the proxies, and each reached the account once per call");

        // What Cases leaves out is the synchronous members and the four per-conversation answers, whose methods are
        // compared next.
        Check(Cases.Keys.Concat(WireOnly).OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(Methods.OrderBy(name => name, StringComparer.Ordinal)), "a method has no conformance case");
    }

    private static readonly string[] WireOnly =
    [
        ProtocolMethods.AccountsInstagramAnswersFromMemory, ProtocolMethods.AccountsGoogleSimFor, ProtocolMethods.AccountsGoogleWarmArchive, ProtocolMethods.AccountsGoogleKnownConversations,
        .. Extras,
    ];

    // The methods behind the synchronous members and the four per-conversation answers: asked on the wire, compared
    // with the object's own answer.
    private static async Task WireMethodsAsync()
    {
        using var rig = new Rig();
        var client = (await rig.Connect(feed: false).ReadyAsyncWithoutFeed()).Client;
        rig.Instagram.Held = true;

        async Task Same<TParams, TResult>(string method, TParams parameters, object? expected) where TParams : class where TResult : class
        {
            var served = rig.Served.Count(method);
            var actual = await Within(client.CallNullableAsync<TParams, TResult>(method, parameters));
            Check(Json(expected) == Json(actual), method + " differs through the transport: " + Json(expected) + " / " + Json(actual));
            Check(rig.Served.Count(method) == served + 1, method + " did not cross exactly once");
        }

        // Booleans are value types, so they go through the generic helper boxed.
        var held = await Within(client.CallAsync<MessageIdParams, bool>(ProtocolMethods.AccountsInstagramAnswersFromMemory, new("chat-1", "m-1")));
        Check(held == rig.Instagram.AnswersFromMemory("chat-1", "m-1") && rig.Instagram.Log.LastOf(ProtocolMethods.AccountsInstagramAnswersFromMemory) == "chat-1|m-1" && rig.Instagram.Log.CountOf(ProtocolMethods.AccountsInstagramAnswersFromMemory) == 2);
        await Same<SimForParams, GoogleSimChip>(ProtocolMethods.AccountsGoogleSimFor, new("google-direct:1"), rig.Google.SimFor("google-direct:1"));
        Check(rig.Google.Log.CountOf(ProtocolMethods.AccountsGoogleSimFor) == 2 && rig.Google.Log.LastOf(ProtocolMethods.AccountsGoogleSimFor) == "google-direct:1");
        // A conversation with no SIM comes back as nothing, and no chat at all as null.
        rig.Google.Sim = null;
        Check(await Within(client.CallNullableAsync<SimForParams, GoogleSimChip>(ProtocolMethods.AccountsGoogleSimFor, new())) is null && rig.Google.Log.LastOf(ProtocolMethods.AccountsGoogleSimFor) == "<null>");
        rig.Google.Sim = new("SIM 2 · Carrier", "#112233");
        await Within(client.CallAsync<Done>(ProtocolMethods.AccountsGoogleWarmArchive));
        Check(rig.Google.Log.CountOf(ProtocolMethods.AccountsGoogleWarmArchive) == 1);
        var known = await Within(client.CallAsync<IReadOnlyList<ChatSummary>>(ProtocolMethods.AccountsGoogleKnownConversations));
        Check(Json(known) == Json(rig.Google.KnownConversations) && rig.Google.Log.CountOf(ProtocolMethods.AccountsGoogleKnownConversations) == 2);

        // The four per-conversation answers, against the Fake's own.
        var misc = rig.Misc;
        Check(await Within(client.CallAsync<ChatIdParams, bool>(ProtocolMethods.HistoryCanReadWindow, new("chat-1"))) && !await Within(client.CallAsync<ChatIdParams, bool>(ProtocolMethods.HistoryCanReadWindow, new("no-window"))));
        var people = new[] { ProtocolChecks.Person(true) with { Id = "known" }, ProtocolChecks.Person(false) };
        var found = await Within(client.CallAsync<FindDirectParams, FindDirectResult>(ProtocolMethods.ContactsFindDirect, new(people)));
        Check(found.Chats.Count == 2 && Json(found.Chats[0]) == Json(misc.FindDirectChat(people[0])) && found.Chats[1] is null && misc.FindDirectChat(people[1]) is null, "findDirect lines up with the people it was asked about, a null for none");
        Check((await Within(client.CallAsync<FindDirectParams, FindDirectResult>(ProtocolMethods.ContactsFindDirect, new([])))).Chats.Count == 0);
        var meta = new[] { new AttachmentMeta("a.jpg", "image/jpeg", 10), new AttachmentMeta("b.jpg", "image/png", 20) };
        Check(await Within(client.CallAsync<CanSendBatchParams, bool>(ProtocolMethods.AttachmentsCanSendBatch, new("messenger:1", meta)))
            && !await Within(client.CallAsync<CanSendBatchParams, bool>(ProtocolMethods.AttachmentsCanSendBatch, new("messenger:1", meta[..1]))), "canSendBatch carries only what describes the files");
        Check(await Within(client.CallAsync<string>(ProtocolMethods.SearchScopeDescription)) == misc.SearchScopeDescription);

        // Refused at the door, never run.
        var tooMany = Enumerable.Range(0, ProtocolDispatcher.MaxLookups + 1).Select(i => ProtocolChecks.Person(false) with { Id = "p" + i }).ToArray();
        Check(await Catch(() => client.CallAsync<FindDirectParams, FindDirectResult>(ProtocolMethods.ContactsFindDirect, new(tooMany))) is BackendException { Failure: BackendFailure.InvalidResponse });
        Console.WriteLine("PASS The methods behind SimFor, AnswersFromMemory, KnownConversations, WarmArchive and the four per-conversation answers give the objects' own answers over the wire, once per call");
    }

    // ---- Journal rules for account mutations ----

    private static async Task JournalAsync()
    {
        using var rig = new Rig();
        var client = (await rig.Connect().ReadyAsync()).Client;

        // A repeat after the call finished is answered with the first answer: no second sign-in.
        var first = await Within(client.MutateAsync<InstagramConnectParams, int>(ProtocolMethods.AccountsInstagramConnect, new("op-instagram", Cookies("i"))));
        var again = await Within(client.MutateAsync<InstagramConnectParams, int>(ProtocolMethods.AccountsInstagramConnect, new("op-instagram", Cookies("i"))));
        Check(first == 2 && again == 2 && rig.Instagram.Log.CountOf(ProtocolMethods.AccountsInstagramConnect) == 1, "a repeat connected again");

        // The same id for other cookies is a different request, and is refused without being run.
        var other = await Catch(() => client.MutateAsync<InstagramConnectParams, int>(ProtocolMethods.AccountsInstagramConnect, new("op-instagram", Cookies("other"))));
        Check(other is BackendException { Failure: BackendFailure.InvalidResponse } && rig.Instagram.Log.CountOf(ProtocolMethods.AccountsInstagramConnect) == 1);
        // And for another method.
        Check(await Catch(() => client.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsInstagramSignOut, new("op-instagram"))) is BackendException { Failure: BackendFailure.InvalidResponse }
            && rig.Instagram.Log.CountOf(ProtocolMethods.AccountsInstagramSignOut) == 0);

        // A repeat while the call runs waits for that same call.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Messenger.Log.Enter = async (method, ct) => { if (method == ProtocolMethods.AccountsMessengerConnect) await gate.Task.WaitAsync(ct); };
        var one = client.MutateAsync<MessengerConnectParams, int>(ProtocolMethods.AccountsMessengerConnect, new("op-running", Cookies("m")));
        await Until(() => rig.Messenger.Log.CountOf(ProtocolMethods.AccountsMessengerConnect) == 1);
        var two = client.MutateAsync<MessengerConnectParams, int>(ProtocolMethods.AccountsMessengerConnect, new("op-running", Cookies("m")));
        // Fixed: the check is that a repeat does not start a second sign-in, and no signal says the server has seen and refused it.
        await Task.Delay(50);
        Check(!one.IsCompleted && !two.IsCompleted);
        gate.SetResult();
        Check(await Within(one) == 3 && await Within(two) == 3 && rig.Messenger.Log.CountOf(ProtocolMethods.AccountsMessengerConnect) == 1, "a concurrent repeat started a second sign-in");
        rig.Messenger.Log.Enter = (_, _) => Task.CompletedTask;

        // A failure is stored too: the repeat gets the same refusal and the account is not asked again.
        rig.Messenger.Log.Enter = (method, _) => method == ProtocolMethods.AccountsMessengerSignOut ? Task.FromException(new BackendException(BackendFailure.Unavailable, $"Offline.")) : Task.CompletedTask;
        var refused = await Catch(() => client.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsMessengerSignOut, new("op-failed")));
        var refusedAgain = await Catch(() => client.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsMessengerSignOut, new("op-failed")));
        Check(refused is BackendException { Failure: BackendFailure.Unavailable } && refusedAgain is BackendException { Failure: BackendFailure.Unavailable, Message: "Offline." } && rig.Messenger.Log.CountOf(ProtocolMethods.AccountsMessengerSignOut) == 1);
        rig.Messenger.Log.Enter = (_, _) => Task.CompletedTask;

        // Every account mutation repeats the same way: a second request with the same id runs nothing.
        var wire = new (string Method, Func<string, Task> Call)[]
        {
            (ProtocolMethods.AccountsMessengerConnect, id => client.MutateAsync<MessengerConnectParams, int>(ProtocolMethods.AccountsMessengerConnect, new(id, null))),
            (ProtocolMethods.AccountsMessengerRestore, id => client.MutateAsync<AccountOpParams, AccountRestore>(ProtocolMethods.AccountsMessengerRestore, new(id))),
            (ProtocolMethods.AccountsMessengerEnableEncrypted, id => client.MutateAsync<AccountOpParams, FailureCode>(ProtocolMethods.AccountsMessengerEnableEncrypted, new(id))),
            (ProtocolMethods.AccountsMessengerEnableEncryptedAfterSignIn, id => client.MutateAsync<AccountOpParams, FailureCode>(ProtocolMethods.AccountsMessengerEnableEncryptedAfterSignIn, new(id))),
            (ProtocolMethods.AccountsMessengerSignOut, id => client.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsMessengerSignOut, new(id))),
            (ProtocolMethods.AccountsInstagramResume, id => client.MutateAsync<AccountOpParams, int>(ProtocolMethods.AccountsInstagramResume, new(id))),
            (ProtocolMethods.AccountsInstagramConnect, id => client.MutateAsync<InstagramConnectParams, int>(ProtocolMethods.AccountsInstagramConnect, new(id, Cookies("i")))),
            (ProtocolMethods.AccountsInstagramRestore, id => client.MutateAsync<AccountOpParams, AccountRestore>(ProtocolMethods.AccountsInstagramRestore, new(id))),
            (ProtocolMethods.AccountsInstagramSignOut, id => client.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsInstagramSignOut, new(id))),
            (ProtocolMethods.AccountsGoogleSignIn, id => client.MutateAsync<GoogleSignInParams, Done>(ProtocolMethods.AccountsGoogleSignIn, new(id, Cookies("g"), false))),
            (ProtocolMethods.AccountsGoogleSetHistoryIndexing, id => client.MutateAsync<GoogleIndexingParams, Done>(ProtocolMethods.AccountsGoogleSetHistoryIndexing, new(id, true))),
            (ProtocolMethods.AccountsGoogleReset, id => client.MutateAsync<GoogleResetParams, Done>(ProtocolMethods.AccountsGoogleReset, new(id, "profile"))),
            (ProtocolMethods.AccountsGoogleForgetAvatars, id => client.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsGoogleForgetAvatars, new(id))),
            (ProtocolMethods.AccountsVoiceRestore, id => client.MutateAsync<AccountOpParams, IReadOnlyList<string>>(ProtocolMethods.AccountsVoiceRestore, new(id))),
            (ProtocolMethods.AccountsVoiceAdd, id => client.MutateAsync<VoiceAddParams, GoogleVoiceAccountState>(ProtocolMethods.AccountsVoiceAdd, new(id, Cookies("v"), "profile"))),
            (ProtocolMethods.AccountsVoiceSignOut, id => client.MutateAsync<VoiceSignOutParams, Done>(ProtocolMethods.AccountsVoiceSignOut, new(id, "0123456789abcdef"))),
        };
        Check(wire.Select(entry => entry.Method).Order(StringComparer.Ordinal).SequenceEqual(Mutations.Order(StringComparer.Ordinal)), "a mutation has no repeat case");
        foreach (var (method, call) in wire)
        {
            var before = rig.CountOf(method);
            await Within(call("op-all-" + method));
            await Within(call("op-all-" + method));
            Check(rig.CountOf(method) == before + 1, method + " ran twice for one operation id");
        }
        Console.WriteLine($"PASS All {Mutations.Length} account mutations run once per operation id: a repeat gets the stored answer, the same id for other parameters is refused, a concurrent repeat waits for the running call, and a failure is stored too");
    }

    // The call is interrupted after it started: the caller is told the outcome is unknown, the server carries on and
    // keeps the answer, and a reconnecting client finds it in the journal instead of asking the account again.
    private static async Task InterruptedAsync()
    {
        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Instagram.Log.Enter = async (method, _) => { if (method == ProtocolMethods.AccountsInstagramConnect) await gate.Task; };
        var call = connection.Instagram.ConnectAsync(Cookies("i"));
        await Until(() => rig.Instagram.Log.CountOf(ProtocolMethods.AccountsInstagramConnect) == 1);
        var operation = connection.OperationIdOf(ProtocolMethods.AccountsInstagramConnect);
        connection.Client.Close();
        var interrupted = await Catch(() => call);
        Check(interrupted is SendException { OutcomeUnknown: true }, "an interrupted sign-in is an unknown outcome, not a failure to try again");
        Check(interrupted!.Message.Contains("may or may not", StringComparison.Ordinal));
        gate.SetResult();
        await Until(() => rig.Journal.Lookup(operation).State == OpState.Done, "the journal finishing the operation");

        // A new connection asks what became of it, and a repeat of the same operation runs nothing.
        var later = await rig.Connect(feed: false).ReadyAsyncWithoutFeed();
        var status = await Within(later.Client.OperationStatusAsync(operation));
        Check(status.State == OpState.Done && status.Result?.GetInt32() == 2);
        var repeated = await Within(later.Client.MutateAsync<InstagramConnectParams, int>(ProtocolMethods.AccountsInstagramConnect, new(operation, Cookies("i"))));
        Check(repeated == 2 && rig.Instagram.Log.CountOf(ProtocolMethods.AccountsInstagramConnect) == 1, "the interrupted sign-in was made again");

        // The same, for a connection that ends before the server answers: the unknown outcome is the only thing that is
        // ever reported.
        var other = rig.Connect(feed: false);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Messenger.Log.Enter = async (method, _) => { if (method == ProtocolMethods.AccountsMessengerSignOut) await blocked.Task; };
        var signOut = other.Client.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsMessengerSignOut, new("op-signout"));
        await Until(() => rig.Messenger.Log.CountOf(ProtocolMethods.AccountsMessengerSignOut) == 1);
        other.Client.Close();
        Check(await Catch(() => signOut) is SendException { OutcomeUnknown: true });
        blocked.SetResult();
        // Fixed: the check is that nothing repeats the sign-out, and no signal says the client has stopped trying.
        await Task.Delay(50);
        Check(rig.Messenger.Log.CountOf(ProtocolMethods.AccountsMessengerSignOut) == 1, "sign-out was repeated after the connection ended");
        Console.WriteLine("PASS A sign-in or sign-out interrupted after it started is reported as an unknown outcome and never repeated; the journal keeps its answer for a client that reconnects");
    }

    private static async Task CancelAsync()
    {
        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();

        // Cancelled before anything is sent: nothing ran.
        using var early = new CancellationTokenSource();
        early.Cancel();
        Check(await Catch(() => connection.Messenger.ConnectAsync(Cookies("m"), early.Token)) is OperationCanceledException && rig.Messenger.Log.CountOf(ProtocolMethods.AccountsMessengerConnect) == 0);

        // Cancelled once the account was asked: the caller sees its own cancel, the journal records that the outcome is
        // unknown, and nothing is resent.
        rig.Messenger.Log.Enter = async (method, ct) => { if (method == ProtocolMethods.AccountsMessengerConnect) await Task.Delay(Timeout.Infinite, ct); };
        using var late = new CancellationTokenSource();
        var call = connection.Messenger.ConnectAsync(Cookies("m"), late.Token);
        await Until(() => rig.Messenger.Log.CountOf(ProtocolMethods.AccountsMessengerConnect) == 1);
        var operation = connection.OperationIdOf(ProtocolMethods.AccountsMessengerConnect);
        late.Cancel();
        Check(await Catch(() => call) is OperationCanceledException, "a sign-in the caller cancelled reports the cancel the caller asked for");
        await Until(() => rig.Journal.Lookup(operation).State == OpState.Failed);
        var status = rig.Journal.Lookup(operation);
        Check(status.Error is { Code: ProtocolErrorCodes.OutcomeUnknown, OutcomeUnknown: true } && rig.Messenger.Log.CountOf(ProtocolMethods.AccountsMessengerConnect) == 1);
        Console.WriteLine("PASS A sign-in cancelled before it started runs nothing; one cancelled after is the caller's own cancel and an unknown outcome in the journal");
    }

    // The caller's "stop" is a function, which cannot cross; the call is cancelled instead, and the server's own flag
    // is that cancel.
    private static async Task RestoreStopsAsync()
    {
        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();
        rig.Messenger.WaitForStop = true;
        rig.Instagram.WaitToStop = true;
        var stopMessenger = false;
        var stopInstagram = false;
        var messenger = connection.Messenger.RestoreAsync(() => Volatile.Read(ref stopMessenger));
        var instagram = connection.Instagram.RestoreAsync(() => Volatile.Read(ref stopInstagram));
        await Until(() => rig.Messenger.Log.CountOf(ProtocolMethods.AccountsMessengerRestore) == 1 && rig.Instagram.Log.CountOf(ProtocolMethods.AccountsInstagramRestore) == 1);
        // Fixed: the check is that a restore that was not stopped keeps running, and no signal says it would have ended.
        await Task.Delay(300);
        Check(!messenger.IsCompleted && !instagram.IsCompleted, "a restore that was not stopped ended");
        Volatile.Write(ref stopMessenger, true);
        Volatile.Write(ref stopInstagram, true);
        var stopped = await Within(messenger);
        Check(stopped.Skipped && stopped.Conversations is null, "a stopped Messenger restore says nothing could be read");
        var instagramStopped = await Within(instagram);
        Check(instagramStopped is { Conversations: null, Refusal: null, Skipped: false }, "a stopped Instagram restore says nothing at all");
        await Until(() => rig.Messenger.StopSeen, "the host seeing the stop");

        // Without a stop, the restore is what the server answers.
        rig.Messenger.WaitForStop = false;
        rig.Instagram.WaitToStop = false;
        Check(Json(await Within(connection.Messenger.RestoreAsync(() => false))) == Json(new AccountRestore(2)) && (await Within(connection.Instagram.RestoreAsync(() => false))).Conversations == 1);
        Console.WriteLine("PASS A restore stops when the caller's flag does: the flag becomes the call's cancel and the host's flag, and the caller is told nothing was restored");
    }

    // A connect or sign-in refused with a fixed code word keeps its word (the window explains it in its own sentence);
    // anything else is the generic error.
    private static async Task ErrorWordsAsync()
    {
        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();
        var proxy = connection.Messenger;
        foreach (var word in new[] { "missing_cookies", "login_failed", "win32_5", "checkpoint_required" })
        {
            rig.Messenger.Log.Enter = (_, _) => Task.FromException(new InvalidOperationException(word));
            var failure = await Catch(() => proxy.ConnectAsync(Cookies("m")));
            Check(failure is InvalidOperationException { Message: var message } && message == word, word + " did not survive the wire: " + failure);
        }
        // A sentence, a path, a value, an empty message and a long one are not code words, and nothing of them crosses.
        foreach (var text in new[] { "Session for user@example.test failed", @"C:\Users\someone\cookies.db", Marker, "Missing_Cookies", "", new string('a', 65), "login failed", "9_digits_first"})
        {
            rig.Messenger.Log.Enter = (_, _) => Task.FromException(new InvalidOperationException(text));
            var failure = await Catch(() => proxy.ConnectAsync(Cookies("m")));
            Check(failure is SendException { OutcomeUnknown: true } && !failure.Message.Contains(text.Length > 3 ? text : "\0", StringComparison.Ordinal), "'" + text + "' crossed as " + failure);
        }
        Check(ProtocolDispatcher.IsCodeWord("login_failed") && ProtocolDispatcher.IsCodeWord("a") && !ProtocolDispatcher.IsCodeWord(null) && !ProtocolDispatcher.IsCodeWord("A") && !ProtocolDispatcher.IsCodeWord("a-b")
            && ProtocolDispatcher.IsCodeWord("win32_12345") && !ProtocolDispatcher.IsCodeWord("customer_5550100"), "a phone number crossed as a code word");
        // A peer that sends the code with something else in it is not believed.
        Check(ProtocolErrors.ToException(new ProtocolError(ProtocolErrorCodes.AccountFailed, $"login_failed")) is InvalidOperationException { Message: "login_failed" }
            && ProtocolErrors.ToException(new ProtocolError(ProtocolErrorCodes.AccountFailed, $"Not a word.")) is ProtocolException && ProtocolErrors.IsKnown(ProtocolErrorCodes.AccountFailed));
        // The window's other failures come through unchanged.
        rig.Messenger.Log.Enter = (_, _) => Task.FromException(new BackendException(BackendFailure.AuthenticationRequired, $"Facebook did not accept this sign-in."));
        Check(await Catch(() => proxy.ConnectAsync(Cookies("m"))) is BackendException { Failure: BackendFailure.AuthenticationRequired, Message: "Facebook did not accept this sign-in." });
        Console.WriteLine("PASS A connect refused with a fixed code word keeps its word across the wire; every other exception is the generic error with no text of its own");
    }

    // ---- Credentials ----

    private static async Task CredentialsAsync()
    {
        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();
        var cookies = new Dictionary<string, string> { ["c_user"] = Marker + "-user", ["xs"] = Marker + "-session", ["tag"] = "cred" };

        await Within(connection.Messenger.ConnectAsync(cookies));
        await Within(connection.Instagram.ConnectAsync(cookies));
        // The Google sign-in of a client of a server also hands over the browser's other Google cookies: values are
        // credentials too.
        IReadOnlyList<GoogleProfileCookie> jar = [new("LSID", Marker + "-lsid", "accounts.google.com", true, "/", true, true, "Lax", 1_900_000_000), new("SID", Marker + "-sid", "google.com", false, "/", true, false)];
        await Within(connection.Google.SignInAsync(cookies, new Progress<string>(), CancellationToken.None, true, jar));
        Check(rig.Google.ProfileCookiesSeen is { Count: 2 } seen && seen[0].Value.Contains(Marker, StringComparison.Ordinal), "the host's account did not get the profile cookies");
        Check(connection.Tap.Sent.Any(frame => frame.Contains(Marker + "-lsid", StringComparison.Ordinal)), "the request did not carry the profile cookies");
        Check(!jar[0].ToString().Contains(Marker, StringComparison.Ordinal) && jar[0].ToString().Contains("LSID", StringComparison.Ordinal), "a profile cookie shows its value when printed");
        await Within(connection.Voice.AddAsync(cookies, "profile-" + Marker.ToLowerInvariant()));
        // A refusal that quotes what it was given, and one that says it in the app's own words.
        rig.Messenger.Log.Enter = (_, _) => Task.FromException(new InvalidOperationException("bad cookie " + Marker));
        Check(await Catch(() => connection.Messenger.ConnectAsync(cookies)) is SendException);
        rig.Messenger.Log.Enter = (_, _) => Task.FromException(new InvalidOperationException(Marker));
        Check(await Catch(() => connection.Messenger.ConnectAsync(cookies)) is SendException);
        rig.Messenger.Log.Enter = (_, _) => Task.FromException(new BackendException(BackendFailure.AuthenticationRequired, $"Facebook did not accept this sign-in."));
        Check(await Catch(() => connection.Messenger.ConnectAsync(cookies)) is BackendException);
        rig.Messenger.Log.Enter = (_, _) => Task.CompletedTask;
        rig.Google.FailAfterStateChange = true;
        Check(await Catch(() => connection.Google.SignInAsync(cookies, new Progress<string>(), CancellationToken.None)) is BackendException);

        // The cookies did reach the accounts and were in the requests: the search below could find them.
        Check(rig.Messenger.Log.LastOf(ProtocolMethods.AccountsMessengerConnect)!.Contains(Marker, StringComparison.Ordinal) && rig.Instagram.Log.LastOf(ProtocolMethods.AccountsInstagramConnect)!.Contains(Marker, StringComparison.Ordinal)
            && rig.Google.Log.LastOf(ProtocolMethods.AccountsGoogleSignIn)!.Contains(Marker, StringComparison.Ordinal) && rig.Voice.Log.LastOf(ProtocolMethods.AccountsVoiceAdd)!.Contains(Marker, StringComparison.Ordinal), "the accounts did not get the cookies");
        Check(connection.Tap.Sent.Count(frame => frame.Contains(Marker, StringComparison.Ordinal)) >= 8, "the requests did not carry the cookies");

        // Everything else that is written anywhere: logs, every frame the client received, the journal's answers and
        // entries, the state.
        await Within(connection.Messenger.RefreshEncryptedStateAsync());
        connection.Client.Dispose();
        rig.Served.Flush();
        var searched = new List<(string Where, string Text)>();
        // One copy of the log for both searches below: the server's history may write a line between two reads.
        var logged = rig.AllLines;
        foreach (var line in logged) searched.Add(("log", line));
        foreach (var frame in connection.Tap.Received) searched.Add(("received frame", frame));
        searched.Add(("latest state", Json(rig.Log.LatestState)));
        searched.Add(("client's state", Json(connection.Cache!.Current)));
        var operations = connection.Tap.Sent.Select(frame => JsonDocument.Parse(frame).RootElement).Where(root => root.GetProperty("t").GetString() == "req" && root.TryGetProperty("params", out var p) && p.TryGetProperty("clientOpId", out _))
            .Select(root => root.GetProperty("params").GetProperty("clientOpId").GetString()!).Distinct().ToArray();
        Check(operations.Length >= 8);
        foreach (var operation in operations) searched.Add(("ops.status", Json(rig.Journal.Lookup(operation))));
        // The journal's own entries, by reflection: nothing but the id, a hash, the stored answer and the stored error.
        var entries = (System.Collections.IDictionary)typeof(OperationJournal).GetField("entries", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rig.Journal)!;
        Check(entries.Count >= operations.Length);
        foreach (System.Collections.DictionaryEntry pair in entries)
        {
            var entry = pair.Value!;
            foreach (var field in entry.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                var value = field.GetValue(entry);
                if (field.Name.Contains("Fingerprint", StringComparison.Ordinal)) Check(value is string { Length: 64 } print && Regex.IsMatch(print, "^[0-9A-F]{64}$"), "the journal keeps a hash");
                searched.Add(("journal " + field.Name, value switch { byte[] bytes => Encoding.UTF8.GetString(bytes), ProtocolError error => Json(error), null => "", var other => other.ToString() ?? "" }));
            }
        }
        foreach (var (where, text) in searched)
            Check(!text.Contains(Marker, StringComparison.OrdinalIgnoreCase), "a cookie value is in the " + where + ": " + text[..Math.Min(80, text.Length)]);
        // The protocol's lines are the shared vocabulary: fixed words, versions and counts. The server's own lines, which
        // its history writes as its reads finish, were searched with the rest above.
        const string Vocabulary = "^protocol (state appended scopes=\\d+ voice=\\d+|journal (repeat state=(ended|running)|outcome=(unknown|cancelled-before-start)|refused reason=different-request)|hello version=\\d+ app=[0-9A-Za-z.+-]+|connected version=\\d+|events subscribed resync=(true|false)|settle gave up|typing source (started|ended)|(calls|served) method=[A-Za-z.]+ n=\\d+ avg_ms=[0-9.]+ worst_ms=[0-9.]+)$";
        var outside = logged.Where(line => line.StartsWith("protocol ", StringComparison.Ordinal) && !Regex.IsMatch(line, Vocabulary)).ToArray();
        Check(outside.Length == 0, "a log line is outside the fixed vocabulary: " + outside.FirstOrDefault());
        Console.WriteLine($"PASS After sign-ins over the wire for all four services (and their refusals) no cookie value is in any log line, frame the client received, ops.status answer, journal entry or pushed state ({searched.Count} places searched, the request frames did carry them)");
    }

    // ---- The browser's Google cookies on the sign-in ----

    private sealed record OlderSignInParams(string ClientOpId, Dictionary<string, string> Cookies, bool AsNewDevice);

    private static async Task ProfileCookiesAsync()
    {
        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();
        IReadOnlyList<GoogleProfileCookie> jar =
        [
            new("LSID", "lsid-synthetic", "accounts.google.com", true, "/", true, true, "Lax", 1_900_000_000),
            new("__Host-GAPS", "gaps-synthetic", "accounts.google.com", true, "/", true, true),
            new("SID", "sid-synthetic", "google.com", false, "/", true, false, "None"),
        ];
        JsonElement[] SignIns() => [.. connection.Tap.Sent.Select(frame => JsonDocument.Parse(frame).RootElement).Where(root => root.GetProperty("t").GetString() == "req"
            && root.GetProperty("method").GetString() == ProtocolMethods.AccountsGoogleSignIn).Select(root => root.GetProperty("params").Clone())];

        // Round trip: the host's account is given the same cookies, flag for flag, whichever way they were written.
        await Within(connection.Google.SignInAsync(Cookies("w"), new Progress<string>(), CancellationToken.None, false, jar));
        Check(rig.Google.ProfileCookiesSeen is { } seen && seen.SequenceEqual(jar), "the profile cookies did not arrive as they were sent");
        // On the wire as the member the protocol names, camel-cased, a null left out.
        var written = SignIns().Single().GetProperty("profileCookies");
        Check(written.GetArrayLength() == 3 && written[0].EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(["domain", "expires", "hostOnly", "httpOnly", "name", "path", "sameSite", "secure", "value"]), "the member is not written as the protocol says");
        Check(written[0].GetProperty("hostOnly").GetBoolean() && !written[2].GetProperty("hostOnly").GetBoolean() && !written[1].TryGetProperty("sameSite", out _) && !written[1].TryGetProperty("expires", out _));

        // None to send: the request is the one an older client wrote, member for member, and the server's account is
        // given none.
        await Within(connection.Google.SignInAsync(Cookies("n"), new Progress<string>(), CancellationToken.None, false));
        await Within(connection.Google.SignInAsync(Cookies("e"), new Progress<string>(), CancellationToken.None, false, []));
        var plain = SignIns().Skip(1).ToArray();
        Check(plain.Length == 2 && plain.All(request => request.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal).SequenceEqual(["asNewDevice", "clientOpId", "cookies"])), "a sign-in without profile cookies is not the older request");
        Check(rig.Google.ProfileCookiesSeen is null);

        // An older server ignores the member (it reads the request it knows), and an older client's request reaches
        // this server with none.
        var older = JsonSerializer.Deserialize<OlderSignInParams>(SignIns()[0].GetRawText(), ProtocolJson.Options);
        Check(older is { AsNewDevice: false } && older.Cookies.ContainsKey("tag"), "an older host does not read the new request");
        var fromOlder = JsonSerializer.Deserialize<GoogleSignInParams>(JsonSerializer.Serialize(new OlderSignInParams("op-older", Cookies("o"), false), ProtocolJson.Options), ProtocolJson.Options);
        Check(fromOlder is { ProfileCookies: null } && ParamsShape.IsComplete(fromOlder), "an older client's request is not read as having none");
        var newer = JsonSerializer.Deserialize<GoogleSignInParams>(SignIns()[0].GetRawText(), ProtocolJson.Options);
        Check(newer is { ProfileCookies.Count: 3 } && ParamsShape.IsComplete(newer));
        Console.WriteLine("PASS A client's Google sign-in carries the browser's other Google cookies as the optional profileCookies member (camel-cased, nulls left out), the host's account is given them flag for flag, a sign-in without any is the request an older client wrote, and an older host or client reads the member as absent");
    }

    // ---- Progress ----

    private sealed class Sink : IProgress<string>
    {
        private readonly object gate = new();
        private readonly List<string> reports = [];
        public void Report(string value) { lock (gate) reports.Add(value); }
        public string[] Reports { get { lock (gate) return [.. reports]; } }
    }

    private static async Task ProgressAsync()
    {
        using var rig = new Rig();
        var a = await rig.Connect().ReadyAsync();
        var b = await rig.Connect().ReadyAsync();
        var bystander = await rig.Connect().ReadyAsync();
        var sinkA = new Sink();
        var sinkB = new Sink();
        // Two sign-ins at once, on two connections, each reporting under its own tag.
        var first = a.Google.SignInAsync(Cookies("A"), sinkA, CancellationToken.None);
        var second = b.Google.SignInAsync(Cookies("B"), sinkB, CancellationToken.None);
        await Within(first);
        // The reports are all in by the time the call returns: they come before its answer on the connection.
        Check(sinkA.Reports.SequenceEqual(["A:0", "A:1", "A:2"]), "A got " + string.Join(",", sinkA.Reports));
        await Within(second);
        Check(sinkB.Reports.SequenceEqual(["B:0", "B:1", "B:2"]), "B got " + string.Join(",", sinkB.Reports));

        string[] ProgressFrames(Connection c) => [.. c.Tap.Received.Where(frame => frame.Contains("\"kind\":\"progress\"", StringComparison.Ordinal))];
        Check(ProgressFrames(a).Length == 3 && ProgressFrames(b).Length == 3 && ProgressFrames(bystander).Length == 0, "progress went to a connection that did not make the call");
        Check(ProgressFrames(a).All(frame => frame.Contains("\"seq\":0", StringComparison.Ordinal) && frame.Contains(a.OperationIdOf(ProtocolMethods.AccountsGoogleSignIn), StringComparison.Ordinal) && !frame.Contains(b.OperationIdOf(ProtocolMethods.AccountsGoogleSignIn), StringComparison.Ordinal)));
        // Not in the sequence: nothing a client resumes from, and the feed's position did not move for it.
        Check(a.Tap.Received.Where(frame => frame.Contains("\"kind\":\"progress\"", StringComparison.Ordinal)).All(frame => !frame.Contains("\"seq\":1", StringComparison.Ordinal)));
        // The pairing emoji are not in the server's lines or its journal either.
        Check(!rig.AllLines.Any(line => line.Contains("A:0", StringComparison.Ordinal) || line.Contains("😀", StringComparison.Ordinal)) && !Json(rig.Journal.Lookup(a.OperationIdOf(ProtocolMethods.AccountsGoogleSignIn))).Contains("A:0", StringComparison.Ordinal));

        // A call with no sink, and one with a sink that throws: the answer still comes.
        await Within(a.Client.MutateAsync<GoogleSignInParams, Done>(ProtocolMethods.AccountsGoogleSignIn, new("op-no-sink", Cookies("N"), false)));
        await Within(a.Google.SignInAsync(Cookies("T"), new ThrowingSink(), CancellationToken.None));
        // A repeat of a finished sign-in reports nothing again.
        var before = ProgressFrames(a).Length;
        await Within(a.Client.MutateAsync<GoogleSignInParams, Done>(ProtocolMethods.AccountsGoogleSignIn, new("op-no-sink", Cookies("N"), false), CancellationToken.None, sinkA));
        Check(ProgressFrames(a).Length == before && rig.Google.Log.CountOf(ProtocolMethods.AccountsGoogleSignIn) == 4, "the repeat signed in or reported again");
        Console.WriteLine("PASS A sign-in's progress reaches the caller's sink in order before its answer, only on the connection that made the call, outside the event sequence and out of every log and journal entry");
    }

    private sealed class ThrowingSink : IProgress<string>
    {
        public void Report(string value) => throw new InvalidOperationException("a sink that fails");
    }

    // A server written by hand, to send what a real server never would: progress for an operation nobody is waiting
    // for, an account signal that is not one, and a kind this build has not heard of.
    private static async Task ScriptedPeerAsync()
    {
        var (clientEnd, serverEnd) = ProtocolRig.CreatePair();
        var epoch = "scripted";
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            while (await serverEnd.Incoming.WaitToReadAsync())
                while (serverEnd.Incoming.TryRead(out var text))
                {
                    Check(Frames.TryParse(text, out var frame, out _));
                    switch (frame)
                    {
                        case HelloFrame:
                            await serverEnd.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "0.0.0-test", Server: HelloFrame.ServerName)));
                            break;
                        case RequestFrame { Method: ProtocolMethods.EventsSubscribe } subscribe:
                            await serverEnd.SendAsync(Frames.Serialize(ResponseFrame.Success(subscribe.Id, new EventsSubscribed(epoch, 0, true))));
                            // Progress for nobody, a malformed one, a signal that is not one, a kind from the future,
                            // then the one real event.
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(0, epoch, EventKinds.Progress, ProtocolJson.ToElement(new ProgressPayload("nobody", "😀")))));
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(0, epoch, EventKinds.Progress, JsonDocument.Parse("\"text\"").RootElement.Clone())));
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(1, epoch, EventKinds.Account, JsonDocument.Parse("\"text\"").RootElement.Clone())));
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(1, epoch, EventKinds.Account)));
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(2, epoch, "future", JsonDocument.Parse("{\"anything\":true}").RootElement.Clone())));
                            await serverEnd.SendAsync(Frames.Serialize(new EventFrame(3, epoch, EventKinds.Realtime, ProtocolJson.ToElement(new RealtimeEvent(RealtimeKind.MessageChanged, "chat-1", ["m-1"])))));
                            subscribed.TrySetResult();
                            break;
                    }
                }
        });
        using var client = new ProtocolClient(clientEnd, "0.0.0-test");
        var events = await Within(client.SubscribeEventsAsync(null, null));
        var item = await Within(events.ReadAsync());
        Check(item is { Event.Kind: RealtimeKind.MessageChanged, Seq: 3 }, "the feed delivered something it should have ignored: " + item);
        client.Close();
        await Within(server);
        Console.WriteLine("PASS A progress report nobody waits for, a malformed one, a signal that is not one and an event kind from the future are ignored, and the feed goes on");
    }

    // ---- An answer follows the state it caused ----

    private static async Task AnswersFollowStateAsync()
    {
        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();
        var messenger = connection.Messenger;
        var voice = connection.Voice;
        var google = connection.Google;
        var instagram = connection.Instagram;

        // Straight after the call returns, nothing waited for: the state it caused. Many times over, so a race would
        // show.
        for (var i = 0; i < 40; i++)
        {
            await messenger.ConnectAsync(null);
            Check(messenger.State.Connected && messenger.State.Saved, "the first read after connecting saw the state from before it");
            await messenger.SignOutAsync();
            Check(!messenger.State.Connected && !messenger.State.Saved, "the first read after signing out saw the state from before it");
            await google.SetHistoryIndexingAsync(i % 2 == 0);
            Check(google.State.HistoryIndexing == (i % 2 == 0), "the toggle did not show when its call returned");
        }
        await messenger.EnableEncryptedAsync();
        Check(messenger.State.EncryptedEnabled);
        // A read that moves the state follows it too.
        rig.Messenger.State = rig.Messenger.State with { Encrypted = MessengerEncryption.Down };
        Check(await Within(messenger.RefreshEncryptedStateAsync()) && messenger.State.Encrypted == MessengerEncryption.Ready);
        await voice.AddAsync(Cookies("v"), "profile");
        Check(voice.Accounts.Single().Key == "fedcba9876543210" && voice.KnownAccountKeys.SequenceEqual(["fedcba9876543210"]));
        await voice.SignOutAsync("fedcba9876543210");
        Check(voice.Accounts.Count == 0);
        await instagram.ConnectAsync(Cookies("i"));
        Check(instagram.State is { Connected: true, AccountId: "acct-1" });

        // After a refusal too: what the action did before it failed is the state the caller reads.
        rig.Google.FailAfterStateChange = true;
        Check(await Catch(() => google.SignInAsync(Cookies("g"), new Progress<string>(), CancellationToken.None)) is BackendException);
        Check(google.State.LastSignInFailure == "pair_failed", "a failed sign-in's reason was not in the state when the failure was raised");

        // Nothing settles by itself: there is no in-process settle-after-action shortcut, and the account proxies hold
        // no object of the server's.
        Check(typeof(StatePublisher).GetMethod("SettleInto") is null && typeof(StatePublisher).Assembly.GetTypes().All(type => type.Name != "SettledActions"), "the settle-after-action shortcut is still there");
        foreach (var proxy in new[] { typeof(MessengerAccountProxy), typeof(InstagramAccountProxy), typeof(GoogleMessagesAccountProxy), typeof(GoogleVoiceAccountsProxy) })
        {
            var accountPorts = new[] { typeof(IMessengerAccount), typeof(IInstagramAccount), typeof(IGoogleMessagesAccount), typeof(IGoogleVoiceAccounts) };
            Check(proxy.GetConstructors().All(constructor => constructor.GetParameters().All(parameter => !accountPorts.Contains(parameter.ParameterType) && !typeof(Delegate).IsAssignableFrom(parameter.ParameterType))),
                proxy.Name + " takes an object of the host's or a settle callback");
            Check(proxy.GetFields(BindingFlags.NonPublic | BindingFlags.Instance).All(field => !accountPorts.Contains(field.FieldType)), proxy.Name + " holds an account port");
        }

        // The state is applied when its frame is read, before the answer that follows it: with no feed on the
        // connection there is nothing to wait for, and the answer does not wait for one.
        var quiet = rig.Connect(withCache: true, feed: false);
        var clock = Stopwatch.StartNew();
        await Within(quiet.Messenger.SignOutAsync());
        Check(clock.ElapsedMilliseconds < 2000, "an answer waited for a feed that was not there");
        Console.WriteLine("PASS After an account action the caller's very next read of State shows what it caused (40 rounds each of connect, sign out and toggle), also after a refusal and for a read that moves the state; no settle callback or host object remains");
    }

    // ---- Account signals ----

    private static async Task SignalsAsync()
    {
        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();
        var google = connection.Google;
        var instagram = connection.Instagram;
        var seen = new List<string>();
        google.SimsChanged += (_, _) => { lock (seen) seen.Add("sims"); };
        google.DefaultSmsAppChanged += (_, _) => { lock (seen) seen.Add("sms"); };
        google.RenumberedChanged += (_, value) => { lock (seen) seen.Add("renumbered:" + value); };
        instagram.ReconnectAbandoned += (_, _) => { lock (seen) seen.Add("abandoned"); };
        string[] Seen() { lock (seen) return [.. seen]; }

        // A client that resumes from here is given what it misses.
        var watcher = rig.Connect(withCache: false, feed: false);
        var events = await Within(watcher.Client.SubscribeEventsAsync(null, null));
        var head = rig.Log.Head;

        rig.Google.RaiseSims();
        rig.Google.RaiseDefaultSms();
        rig.Google.RaiseRenumbered(true);
        rig.Google.RaiseRenumbered(false);
        rig.Instagram.Abandon();
        await Until(() => Seen().Length == 5, "five signals");
        Check(Seen().SequenceEqual(["sims", "sms", "renumbered:True", "renumbered:False", "abandoned"]), string.Join(",", Seen()));

        string[] Kinds(Connection c) => [.. c.Tap.Received.Where(frame => frame.Contains("\"kind\":\"account\"", StringComparison.Ordinal))];
        Check(Kinds(connection).Length == 5 && Kinds(connection)[2].Contains("\"name\":\"renumbered\"", StringComparison.Ordinal) && Kinds(connection)[2].Contains("\"value\":true", StringComparison.Ordinal)
            && Kinds(connection)[3].Contains("\"value\":false", StringComparison.Ordinal) && !Kinds(connection)[0].Contains("value", StringComparison.Ordinal));

        // The default SMS app's line is in the state before the signal that announces it.
        rig.Google.State = rig.Google.State with { DefaultSmsLine = "Messages is not your default SMS app." };
        rig.Google.RaiseDefaultSms();
        await Until(() => Seen().Length == 6);
        Check(google.State.DefaultSmsLine == "Messages is not your default SMS app.", "the signal arrived before the state it announces");

        // A second client resuming at `head` replays them in order, with no resync.
        var resumed = rig.Connect(withCache: false, feed: false);
        var again = await Within(resumed.Client.SubscribeEventsAsync(head, events.Epoch));
        Check(!again.Resync);
        var replay = new List<EventItem>();
        while (replay.Count(item => item.Signal is not null) < 6) replay.Add((await Within(again.ReadAsync()))!);
        // The state the default SMS line changed in came before the signal that announced it, in the same sequence.
        Check(replay.Count(item => item.State is not null) == 1 && replay.FindIndex(item => item.State is not null) == 5, "the state did not sit between the signals it explains: " + string.Join(",", replay.Select(item => item.Signal?.Name ?? (item.State is not null ? "state" : "?"))));
        Check(replay.Where(item => item.Signal is not null).Select(item => item.Signal!.Name + ":" + item.Signal.Value).SequenceEqual(
            [$"{AccountSignals.Sims}:", $"{AccountSignals.DefaultSmsApp}:", $"{AccountSignals.Renumbered}:True", $"{AccountSignals.Renumbered}:False", $"{AccountSignals.ReconnectAbandoned}:", $"{AccountSignals.DefaultSmsApp}:"]),
            "the resumed feed did not replay the signals in order");
        Check(replay.Select(item => item.Seq).SequenceEqual(replay.Select(item => item.Seq).Order()) && replay.All(item => !item.IsResync));

        // A client that does not know the kinds (no cache) is not disturbed: it sees its realtime event, in its place
        // in the sequence.
        var old = rig.Connect(withCache: false, feed: true);
        // Fixed: no signal says the connection without a cache has finished starting.
        await Task.Delay(100);
        await rig.EventSource.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, "chat-1", ["m-1"]));
        await Until(() => old.Received.Any(change => change.Kind == RealtimeKind.MessageChanged));
        rig.Google.RaiseSims();
        await rig.EventSource.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, "chat-2", ["m-2"]));
        await Until(() => old.Received.Count(change => change.Kind == RealtimeKind.MessageChanged) == 2);
        Check(old.Received.Where(change => change.Kind == RealtimeKind.MessageChanged).Select(change => change.ChatId).SequenceEqual(["chat-1", "chat-2"]), "a client with no cache lost or reordered events");

        // A name this build does not know, and a renumbering with no value, raise nothing.
        var before = Seen().Length;
        connection.Cache!.Signal(new AccountSignal("future"));
        connection.Cache.Signal(new AccountSignal(AccountSignals.Renumbered));
        Check(Seen().Length == before);
        Console.WriteLine("PASS SimsChanged, DefaultSmsAppChanged, RenumberedChanged(bool) and ReconnectAbandoned reach the proxies as account signals in the order raised, after the state they go with, replay to a client that resumes, and leave a client that does not know them alone");
    }

    // ---- Copies of the server's answers (the synchronous members) ----

    private static async Task RememberedAsync()
    {
        // A refresh in flight brings an answer from before a Put or a MarkStale: it neither puts back the older answer
        // over the Put nor clears the MarkStale, so the next read asks again.
        var answers = new Queue<TaskCompletionSource<string>>();
        var asked = 0;
        var remembered = new Remembered<string, string>(_ =>
        {
            Interlocked.Increment(ref asked);
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (answers) answers.Enqueue(answer);
            return answer.Task;
        }, "unknown", TimeSpan.FromHours(1));
        TaskCompletionSource<string> Next() { lock (answers) return answers.Dequeue(); }
        Check(remembered.Get("chat") == "unknown");
        await Until(() => Volatile.Read(ref asked) == 1, "the first question");
        remembered.Put("chat", "put");
        Next().SetResult("old");
        // Fixed: nothing signals that the older answer was ignored.
        await Task.Delay(50);
        Check(remembered.Get("chat") == "put" && Volatile.Read(ref asked) == 1, "a refresh asked before a Put put its older answer back");
        remembered.MarkStale();
        await Until(() => remembered.Get("chat") == "put" && Volatile.Read(ref asked) == 2, "the stale entry asked again");
        remembered.MarkStale();
        Next().SetResult("before the stale mark");
        // Fixed: nothing signals that the answer from before the stale mark was ignored.
        await Task.Delay(50);
        Check(remembered.Get("chat") == "put", "an answer from before the stale mark was kept");
        await Until(() => Volatile.Read(ref asked) == 3, "a read after the stale mark asked again");
        Next().SetResult("after");
        await Until(() => remembered.Get("chat") == "after", "the answer asked after the stale mark");

        // The SIM chip's case: a read starts a question, the host marks the answers stale and the view reads at once
        // (old answer, nothing started, a question being out), then the question lands. Dropped with nothing asking
        // again, the chip would keep the old SIM until something read; it is asked again at once, and the change is
        // told.
        var told = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var asks = 0;
        var chip = new Remembered<string, string>(_ =>
        {
            Interlocked.Increment(ref asks);
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (answers) answers.Enqueue(answer);
            return answer.Task;
        }, "unknown", TimeSpan.FromHours(1), (_, _, after) => told.Enqueue(after));
        chip.Put("chat", "sim-1");
        chip.MarkStale();
        Check(chip.Get("chat") == "sim-1");
        await Until(() => Volatile.Read(ref asks) == 1, "the read's question");
        chip.MarkStale();
        Check(chip.Get("chat") == "sim-1" && Volatile.Read(ref asks) == 1, "a read while a question is out asked twice");
        Next().SetResult("sim-1");
        await Until(() => Volatile.Read(ref asks) == 2, "a question asked after the stale mark, with nothing reading");
        Next().SetResult("sim-2");
        await Until(() => told.Contains("sim-2"), "the change the second question found");
        Check(chip.Get("chat") == "sim-2");

        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();
        var lifetime = TimeSpan.FromMilliseconds(60);
        var google = new GoogleMessagesAccountProxy(connection.Client, connection.Cache!, lifetime);
        var instagram = new InstagramAccountProxy(connection.Client, connection.Cache!, lifetime);
        var changes = 0;
        google.SimsChanged += (_, _) => Interlocked.Increment(ref changes);

        // SimFor: no SIM at first, the server's answer once it has been asked, and a different answer is a change of
        // SIMs.
        Check(google.SimFor("google-direct:1") is null, "the first read was not the conservative answer");
        await Until(() => google.SimFor("google-direct:1") is { Label: "SIM 2 · Carrier" }, "the host's SIM");
        // The copy keeps the answer, then tells its listeners: a reader can see the SIM a moment before they hear.
        await Until(() => Volatile.Read(ref changes) >= 1, "learning a SIM telling the listeners");
        // The phone moved the conversation: the server announces it, the old answer is served until the new one is
        // here, and it is a change.
        var before = Volatile.Read(ref changes);
        rig.Google.Sim = new("SIM 1 · Other", null);
        rig.Google.RaiseSims();
        await Until(() => google.SimFor("google-direct:1")?.Label == "SIM 1 · Other", "the new SIM");
        Check(Volatile.Read(ref changes) > before);
        // Without an announcement, a read after the lifetime asks again (a changed summary renders again).
        rig.Google.Sim = new("SIM 2 · Carrier", "#112233");
        // Fixed: lets the cached summary's lifetime pass.
        await Task.Delay(120);
        await Until(() => google.SimFor("google-direct:1")?.Label == "SIM 2 · Carrier", "the SIM after a changed summary");

        // Never waits for the server: a server that takes 300 ms is answered in well under that.
        rig.Google.Log.Enter = async (method, ct) => { if (method == ProtocolMethods.AccountsGoogleSimFor) await Task.Delay(300, ct); };
        var clock = Stopwatch.StartNew();
        _ = google.SimFor("google-direct:slow");
        _ = google.SimFor("google-direct:slower");
        Check(clock.ElapsedMilliseconds < 150, "a synchronous member waited for the host: " + clock.ElapsedMilliseconds + " ms");
        rig.Google.Log.Enter = (_, _) => Task.CompletedTask;
        rig.Google.Sim = null;
        Check(google.SimFor(null) is null);

        // AnswersFromMemory: not in memory until the server says so (so Up never reads a thread on a key press), and
        // the server's changes follow.
        Check(!instagram.AnswersFromMemory("instagram:1", "m-1"));
        rig.Instagram.Held = true;
        await Until(() => instagram.AnswersFromMemory("instagram:1", "m-1"), "the host saying it holds the message");
        rig.Instagram.Held = false;
        // Fixed: lets the cached answer's lifetime pass.
        await Task.Delay(100);
        _ = instagram.AnswersFromMemory("instagram:1", "m-1");
        await Until(() => !instagram.AnswersFromMemory("instagram:1", "m-1"), "the host saying it no longer holds the message");

        // KnownConversations: nothing at first, then the server's list.
        Check(google.KnownConversations.Count == 0);
        await Until(() => google.KnownConversations.Count == 1, "the known conversations");
        rig.Google.KnownCount = 3;
        // Fixed: lets the cached list's lifetime pass.
        await Task.Delay(250);
        _ = google.KnownConversations;
        await Until(() => google.KnownConversations.Count == 3, "the refreshed list");
        Check(google.KnownConversations.All(chat => chat.Id.StartsWith("known-", StringComparison.Ordinal)));

        // WarmArchive is sent without waiting.
        google.WarmArchive();
        await Until(() => rig.Google.Log.CountOf(ProtocolMethods.AccountsGoogleWarmArchive) == 1, "the warm-up reaching the host");
        Console.WriteLine("PASS SimFor, AnswersFromMemory and KnownConversations answer from a copy of the host's answer: conservative at first, never waiting for the host, refreshed after their lifetime, and a SIM that changes raises SimsChanged");
    }

    // ---- The per-conversation answers in the other proxies ----

    private static async Task ProxiesAsync()
    {
        using var rig = new Rig();
        var connection = await rig.Connect().ReadyAsync();
        var client = connection.Client;
        var cache = connection.Cache!;

        // CanReadWindow for a Google conversation: not readable until the server says, asked for when the conversation
        // is opened.
        var messaging = new MessagingProxy(client, cache, TimeSpan.FromMilliseconds(500));
        Check(!messaging.CanReadWindow("google-direct:5"));
        await Within(messaging.GetChatAsync("google-direct:5"));
        await Until(() => messaging.CanReadWindow("google-direct:5"), "the archive's answer");
        var served = rig.Served.Count(ProtocolMethods.HistoryCanReadWindow);
        for (var i = 0; i < 10; i++) _ = messaging.CanReadWindow("google-direct:5");
        Check(rig.Served.Count(ProtocolMethods.HistoryCanReadWindow) == served, "a fresh answer was asked for again");
        Check(messaging.CanReadWindow("messenger:1") && !messaging.CanReadWindow("instagram:1"));

        // FindDirectChat: the people a listing returns are looked up before the listing is handed on.
        var directory = new DirectoryProxy(client, cache, TimeSpan.FromMilliseconds(500));
        var listed = await Within(directory.FindContactsAsync("account-1", "Ann"));
        var lookups = rig.Served.Count(ProtocolMethods.ContactsFindDirect);
        Check(lookups == 1 && listed.All(person => directory.FindDirectChat(person) is null) && rig.Served.Count(ProtocolMethods.ContactsFindDirect) == 1, "a listed person was not looked up in the listing's own call");
        // A person nobody listed: no conversation at first, the server's answer when it has been asked.
        var known = ProtocolChecks.Person(true) with { Id = "known" };
        Check(directory.FindDirectChat(known) is null);
        await Until(() => directory.FindDirectChat(known) is { Id: "direct" }, "the existing conversation");
        // A conversation just started is the person's conversation.
        var started = await Within(directory.StartDirectAsync(listed[0], false));
        Check(directory.FindDirectChat(listed[0])?.Id == started.Id);
        var frequent = await Within(directory.GetFrequentContactsAsync("account-9"));
        Check(frequent is { Count: 1 } && rig.Served.Count(ProtocolMethods.ContactsFindDirect) >= 3);

        // IsMember is Core's rule, applied here.
        var group = ProtocolChecks.Chat(true) with { Id = "messenger:77", Participants = [ProtocolChecks.Chat(true).Participants[0] with { Id = "fb:200" }] };
        Check(directory.IsMember(group, ProtocolChecks.Person(true) with { Id = "200" }) && !directory.IsMember(group, ProtocolChecks.Person(true) with { Id = "300" })
            && !directory.IsMember(group with { Id = "instagram:77" }, ProtocolChecks.Person(true) with { Id = "200" }));

        // CanSendBatch asked as a question that waits: the shape of the files crosses, never their bytes.
        var media = new MediaProxy(client, cache);
        IReadOnlyList<AttachmentFile> two = [new("a.jpg", "image/jpeg", 10, _ => throw new InvalidOperationException("bytes were read")), new("b.png", "image/png", 20, _ => throw new InvalidOperationException("bytes were read"))];
        Check(await Within(media.CanSendBatchAsync("messenger:1", two)) && !await Within(media.CanSendBatchAsync("messenger:1", two.Take(1).ToArray())));

        // The search scope's words: the generic words until the server's arrive, then the server's.
        var search = new SearchProxy(client, TimeSpan.FromMilliseconds(80));
        Check(search.SearchScopeDescription == "Searches each service's messages.");
        await Until(() => search.SearchScopeDescription == "fake scope", "the host's words");
        Console.WriteLine("PASS CanReadWindow, FindDirectChat, CanSendBatch and the search scope's words cross as methods (copies for the synchronous ones) and IsMember is Core's rule applied on the client");
    }

    // ---- The membership rule in Core is the one Messenger applies ----

    private static void MembershipRule()
    {
        string[] chatIds = ["messenger:1", "messenger:", "instagram:1", "google-direct:1", "gvoice:0123456789abcdef:t.1", "weird", ""];
        string[] people = ["", "200", "fb:200", "300"];
        string[][] memberSets = [["fb:200"], ["200"], [""], []];
        var chat = ProtocolChecks.Chat(true);
        foreach (var id in chatIds)
            foreach (var participants in memberSets)
            {
                var summary = chat with { Id = id, Participants = [.. participants.Select(member => chat.Participants[0] with { Id = member })] };
                foreach (var person in people)
                {
                    var contact = ProtocolChecks.Person(true) with { Id = person };
                    var truth = MessengerModels.Owns(id) && MessengerGroupChanges.IsMember(summary, contact);
                    Check(MessengerGroupMembership.IsMember(summary, contact) == truth, $"'{id}' [{string.Join(",", participants)}] '{person}'");
                }
            }
        Check(chatIds.All(id => MessengerGroupMembership.Owns(id) == MessengerModels.Owns(id)));
        Console.WriteLine("PASS Core's group-membership rule gives Messenger's answer for every conversation id, member and person tried, empty ids included");
    }

    // ---- The source: what the window and the logs say ----

    private static void SourceRules()
    {
        var root = RepositoryRoot();
        string Read(string path) => System.IO.File.ReadAllText(Path.Combine(root, path));
        // The window reaches the account only through its port, and waits for what needs the host.
        Check(Read("src/MessageLink.App/MainWindow.GoogleReset.cs").Contains("await google.KnownChatsForResetAsync()", StringComparison.Ordinal) && Read("src/MessageLink.App/MainWindow.GoogleReset.cs").Contains("await google.AvatarCacheKeysAsync(", StringComparison.Ordinal));
        var seams = AppSource.Seams(root);
        // The servers serve their state and keep their journal in its store: asked of the composed servers
        // (ServerCompositionChecks).
        Check(seams.Contains("new MessengerAccountProxy(client, state)", StringComparison.Ordinal) && seams.Contains("new SearchProxy(client)", StringComparison.Ordinal)
            // Reject a `settled` variable (the settle-after-action shortcut), not the unrelated shared-outbox names
            // such as UnsettledSendRecorder.
            && !Regex.IsMatch(seams, @"\bsettled\b"), "the client does not ask the account methods");
        // Log lines of the account code are fixed words: no interpolation in any line it writes.
        foreach (var path in new[] { "src/MessageLink.Protocol/ProtocolDispatcher.Accounts.cs", "src/MessageLink.Protocol/AccountProxies.cs", "src/MessageLink.Protocol/Remembered.cs" })
            Check(!Regex.IsMatch(Read(path), "(log\\?\\.Invoke|Write)\\(\\$\""), path + " writes an interpolated line");
        Check(Regex.Matches(Read("src/MessageLink.Protocol/ProtocolDispatcher.Accounts.cs"), "log\\?\\.Invoke\\(\"([^\"]*)\"\\)").Select(match => match.Groups[1].Value).SequenceEqual(["protocol settle gave up"]));
        Console.WriteLine("PASS The window waits for the account calls that need the host, the client asks the account methods through its proxies, and the new code writes only fixed words to the log");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (System.IO.File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolAccountChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task<Connection> ReadyAsyncWithoutFeed(this Connection connection)
    {
        // A connection with no feed has no state to wait for: it is ready once the greeting is done.
        await Within(connection.Client.ConnectAsync());
        return connection;
    }
}
