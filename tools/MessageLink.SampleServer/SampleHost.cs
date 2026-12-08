using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Server.Network;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.SampleServer;

/// <summary>What a sample server is started with.</summary>
/// <param name="DataFolder">Its certificate, paired devices, shared state, history and schedule. A scratch folder: nothing in it is anybody's.</param>
/// <param name="BindAddress">127.0.0.1 by default: the Android emulator reaches this PC's loopback as 10.0.2.2. 0.0.0.0 for a phone on the network.</param>
/// <param name="AutoApprove">Let every request to join in as soon as its code is known, saying the code and the finish code (<see cref="SampleHostOptions.Say"/>).</param>
/// <param name="Pace">How quickly the other side answers; the harness shortens it.</param>
/// <param name="Say">What a person running it reads: the address, the fingerprint, each request to join with its codes.</param>
/// <param name="Scale">More made-up conversations and one long history, to measure a client against; null for the sample alone.</param>
/// <param name="Page">The server's page drawn as one in use is (<see cref="SamplePage"/>).</param>
/// <param name="NoHermes">Leave out the made-up Hermes (<see cref="SampleHermes"/>) and its repeats, as a server from before protocol 31.</param>
internal sealed record SampleHostOptions(string DataFolder, string BindAddress = "127.0.0.1", int Port = SampleHostOptions.DefaultPort, bool AutoApprove = true,
    SampleProvider.Pace? Pace = null, Action<string>? Log = null, Action<string>? Say = null, SampleScale? Scale = null, bool SyncFails = false,
    int SyncTransfers = ConversationSync.MaxTransfers, bool ListPreviews = false, bool Page = false, bool MultipleAccounts = false, bool NoHermes = false)
{
    /// <summary>Beside the real server's 8787, so both can run on one PC.</summary>
    public const int DefaultPort = 8790;
}

/// <summary>
/// A Message Link Server over made-up people: the real server's parts, assembled by the real server's own step (<see cref="ProtocolServer.Compose"/>), with
/// <see cref="SampleProvider"/> where the providers would be, behind the real network door (TLS with a pinned certificate, device tokens, asking to join
/// with its codes, the page). The shared state starts with the phone's sample merges, labels and draft (<see cref="SampleShared"/>).
/// </summary>
internal sealed class SampleHost : IAsyncDisposable
{
    /// <summary>The key the shared rows are filed under, as a server's paired identity gives one: made up, and the same every run.</summary>
    public const string LocalKey = "sample:local-key";

    /// <summary>The made-up Messenger account's one-way scope, as a server's identity names one (<see cref="AccountScope"/>).</summary>
    public const string MessengerScope = "messenger:sample-scope";

    /// <summary>The page's password (it needs twelve characters or more): only the sample's, written here because nothing behind it is anybody's.</summary>
    public const string PagePassword = "sample-server";

    /// <summary>The birthday message kept for Tommy, as the phone's sample has it, and the operation it is made under (with its day).</summary>
    public const string SeedText = "Happy birthday Tommy! 🎂", SeedOperation = "sample-seed-tommy-";

    /// <summary>The sample's version, as a client and the page see it.</summary>
    private const string Version = "0.0.0-sample";

    private readonly NetworkServer network;
    private readonly ProtocolServer server;
    private readonly CancellationTokenSource stop = new();
    private readonly Action<string> say;
    private readonly MessageLink.App.Services.Hermes.HermesBackend? hermes;
    private readonly CancellationTokenSource hermesTyping;

    private SampleHost(NetworkServer network, ProtocolServer server, SampleWorld world, SampleProvider provider, SharedStateStore shared, Action<string> say,
        MessageLink.App.Services.Hermes.HermesBackend? hermes, CancellationTokenSource hermesTyping)
    {
        this.network = network; this.server = server; World = world; Provider = provider; Shared = shared; this.say = say; this.hermes = hermes; this.hermesTyping = hermesTyping;
    }

    public SampleWorld World { get; }
    public SampleProvider Provider { get; }
    public SharedStateStore Shared { get; }
    public int Port => network.Port;
    public string Fingerprint => network.Fingerprint;
    internal NetworkServer Network => network;
    internal ProtocolServer Server => server;

    public static async Task<SampleHost> StartAsync(SampleHostOptions options)
    {
        var say = options.Say ?? (_ => { });
        Directory.CreateDirectory(options.DataFolder);
        var log = options.Log ?? (_ => { });
        if (options.Page) log = SamplePage.Logging(options.DataFolder, log);
        var protector = new OpenProtector();
        var world = new SampleWorld(scale: options.Scale, listPreviews: options.ListPreviews, multipleAccounts: options.MultipleAccounts);
        var provider = new SampleProvider(world, options.Pace);
        // Hermes's two made-up profiles, answered in this process (protocol 31).
        var hermesTyping = new CancellationTokenSource();
        var hermes = options.NoHermes ? null : await SampleHermes.StartAsync(options.DataFolder, protector, options.Pace ?? SampleProvider.Pace.Human, log).ConfigureAwait(false);
        if (hermes is not null) provider.Attach(hermes, hermesTyping.Token);
        string Data(params string[] path) => Path.Combine([options.DataFolder, .. path]);
        var shared = new SharedStateStore(Data("Server", SharedStateStore.FileName), protector, log);
        var syncStore = new MessageLink.Storage.SqlitePrivateStateStore(Data("sync.db"), protector);
        // The real server's parts over the sample's people: its whole history, incoming unarchive, shared state under a pinned space key, schedule, repeats,
        // saved photos and the rest, each in this folder. The journal lives as long as the run.
        ServerIdentity? served = null;
        var server = ProtocolServer.Compose(new ServerCoreOptions(
            new ServerConversations(provider, provider, Peek: null, Windows: null, provider, provider, provider, provider, provider, provider, provider, provider),
            new ProtocolServices(Backend: provider, Contacts: provider, FrequentContacts: provider, Groups: provider, ReadState: provider, Settings: provider,
                Deletion: provider, Media: provider, Typing: provider, GoogleAccount: new SampleGoogleAccount(world, GoogleState))
            { RequiredProtocol = () => options.MultipleAccounts ? ProtocolVersion.MultipleAccounts : ProtocolVersion.Minimum },
            provider, new FixedIdentity(LocalKey, world), shared, new MessageLink.Storage.HistoryDatabase(Data("history.db"), protector), new RunJournal(),
            new ServerUnarchive(new PrivateState(new MessageLink.Storage.SqlitePrivateStateStore(Data("Server", "state.db"), protector), () => shared.ProfileAsync())),
            new ServerScheduled(Files: new MessageLink.Storage.ScheduledFileStore(Data("scheduled-files.db"), protector)), syncStore, Data("Server", "uploads"),
            new SavedPhotos(new MessageLink.Storage.SavedPhotoStore(Data("saved-photos.db"), protector), () => provider, log), hermes,
            parts => () =>
            {
                served ??= Task.Run(() => parts.Identity.ReadAsync()).GetAwaiter().GetResult();
                var built = SampleState(served, hermes, parts.Repeats);
                return built with { Scopes = built.Scopes.Concat(world.AddedAccounts.Select(a => new ScopeState(ProviderScopes.OfChat(a.Id)!, true, true, CanSave: true))).ToArray() };
            },
            Version, log)
        // The first walk soon, so a client sees the history filled while it is looked at.
        { HistoryWalkDelay = TimeSpan.FromSeconds(2) });
        var services = server.Services;
        // --sync-fails and --sync-transfers: the same sync over the same history, refusing every list or holding fewer pages.
        if (options.SyncFails || options.SyncTransfers != ConversationSync.MaxTransfers)
            services = services with { ConversationSync = new ConversationSync(options.SyncFails ? new Unfinished(services.Chats!) : services.Chats!, syncStore, log, options.SyncTransfers) };
        var identity = await server.Identity.ReadAsync().ConfigureAwait(false);
        await SampleShared.SeedAsync(shared, identity.LocalKey ?? LocalKey, world).ConfigureAwait(false);
        // The server's repeats, in Hermes's threads only; one seeded on a new folder, weekdays at seven.
        if (server.Repeats is { } repeats && (await repeats.AllAsync().ConfigureAwait(false)).Count == 0)
            await repeats.CreateAsync(new RepeatCreateParams("sample-repeat-seed", SampleHermes.DefaultChat, SampleHermes.RepeatText, MessageLink.Core.Messaging.RepeatRule.Weekdays, 7 * 60)).ConfigureAwait(false);
        // The phone's own sample keeps a birthday message for Tommy at eight; so does this one, made once a day (the same operation answers the same row, and one
        // sent or cancelled is never made again under it).
        var now = DateTimeOffset.Now;
        var eight = new DateTimeOffset(now.Date.AddHours(20), now.Offset);
        if (eight <= now) eight = eight.AddDays(1);
        await server.Scheduled.CreateAsync(new ScheduledCreateParams(SeedOperation + eight.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture),
            SampleWorld.Messenger("tommy"), SeedText, eight)).ConfigureAwait(false);
        var pageBackups = options.Page ? SamplePage.Backups(options.DataFolder, protector, log) : null;
        var network = await NetworkServer.StartAsync(options.Page ? SamplePage.With(services, options.DataFolder) : services, server.Journal, Version,
            new NetworkServerOptions(options.DataFolder, protector, log)
            {
                BindAddress = options.BindAddress, Port = options.Port,
                // The page makes the server one a request to join can be approved on with nobody paired yet; its password is only the sample's.
                PagePassword = PagePassword,
                Push = new PushSetup(SamplePushes.Offer, new SamplePushes(options.DataFolder, say)),
                ShowCode = say,
                Tailnet = options.Page ? SamplePage.Tailnet(options.Port) : null,
                Backups = pageBackups,
                PushFolder = options.Page ? Path.Combine(options.DataFolder, "push") : null,
                Hermes = hermes,
                // The page draws Hermes as one in use is, with reports, Add an assistant and Connect Hermes.
                Reports = options.Page ? hermes : null,
            }).ConfigureAwait(false);
        if (pageBackups is not null) await SamplePage.SeedAsync(network, pageBackups).ConfigureAwait(false);
        var host = new SampleHost(network, server, world, provider, shared, say, hermes, hermesTyping);
        if (options.AutoApprove) network.Joins.Changed += () => _ = host.ApproveWaitingAsync();
        return host;
    }

    // Each request with a code is let in, and both codes are said: the matching code the phone shows, and the finish code its person types.
    private async Task ApproveWaitingAsync()
    {
        foreach (var request in network.Joins.Waiting())
        {
            var approved = await network.Joins.ApproveAsync(request.Id, "sample").ConfigureAwait(false);
            if (approved.Approved) say($"Request to join from \"{request.DeviceName}\": its code is {request.Code}. Type the finish code {approved.FinishCode} on it.");
        }
    }

    private static readonly GoogleMessagesAccountState GoogleState = new(false, false, false, false, null, null, false);

    // What the four accounts look like to a client: all connected, nothing to sign in, and the identity its shared rows are filed under. Hermes, when the
    // sample runs it, as a server shows it: its scope, its profiles (never a key, and set up on the page rather than from a client) and repeats kept here.
    private static ServerState SampleState(ServerIdentity identity, MessageLink.App.Services.Hermes.HermesBackend? hermes, bool repeats) => new(
        [
            new ScopeState(ProviderScopes.Google, true, true, WindowReads: WindowReads.Never, CanSave: true),
            new ScopeState(ProviderScopes.Messenger, true, true, CanSave: true),
            new ScopeState(ProviderScopes.Instagram, true, true, CanSave: true),
            new ScopeState(ProviderScopes.Voice(SampleWorld.VoiceKey), true, true, CanSave: true),
            .. hermes is null ? Array.Empty<ScopeState>() : [new ScopeState(ProviderScopes.Hermes, hermes.AnyConnected, hermes.Configured)],
        ],
        new MessengerAccountState(true, true, true, MessengerEncryption.Ready),
        new InstagramAccountState(true, true, SampleWorld.InstagramAccount, "sample.person"),
        GoogleState,
        [new GoogleVoiceAccountState(SampleWorld.VoiceKey, "+15550100100", "connected", 4, true)],
        [SampleWorld.VoiceKey],
        new ServerLimits(MaxFirstMessageLength: 1000, GroupNameMaximum: 100, BatchItemLimit: 10, FiresScheduled: true, Repeats: repeats),
        new TypingState(true, true),
        new AccountRevisions(),
        identity,
        hermes?.State);

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await network.DisposeAsync().ConfigureAwait(false);
        await hermesTyping.CancelAsync().ConfigureAwait(false);
        server.Dispose();
        if (hermes is not null)
        {
            await hermes.CloseAsync().ConfigureAwait(false);
            hermes.Dispose();
        }
        hermesTyping.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        stop.Dispose();
    }

    private sealed class FixedIdentity(string key, SampleWorld world) : IServerIdentity
    {
        public bool GooglePaired => true;
        // Each account's one-way scope, which its saved messages are filed under and a Messenger draft too (DraftOwners), made up like the rest; sorted
        // by account id, as a server's identity lists them.
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ServerIdentity(true, key, Scopes.Concat(world.AddedAccounts.Select(a => new AccountScope(a.Id, a.Id))).ToArray()));

        private static readonly AccountScope[] Scopes = [.. new[]
        {
            new AccountScope(DraftOwners.MessengerAccount, MessengerScope),
            new AccountScope(SampleWorld.GoogleAccount, "google:sample-scope"),
            new AccountScope(SampleWorld.InstagramAccount, "instagram:sample-scope"),
            new AccountScope(SampleWorld.VoiceAccount, "gvoice:sample-scope"),
        }.OrderBy(scope => scope.AccountId, StringComparer.Ordinal)];
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public event EventHandler? Changed { add { } remove { } }
    }

    // The sample's folder holds made-up people and a certificate nothing else trusts: sealing it would protect nothing.
    private sealed class OpenProtector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }

    // The journal kept for this run alone, as the sample always kept it: a relaunch on the same folder answers no operation an earlier run took.
    private sealed class RunJournal : IOperationJournalStore
    {
        private byte[]? blob;
        public Task<byte[]?> ReadAsync() => Task.FromResult(Volatile.Read(ref blob));
        public Task WriteAsync(byte[] value)
        {
            Volatile.Write(ref blob, value);
            return Task.CompletedTask;
        }
    }

    // --sync-fails: each page says there is more and gives nowhere to go on from, so the conversation sync refuses ("Incomplete conversation list"),
    // as a server's whose provider list cannot be read whole; chats.list reads the history itself and answers.
    private sealed class Unfinished(IChatReader inner) : IChatReader
    {
        public async Task<MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
            => (await inner.GetChatsAsync(olderThan, cancellationToken).ConfigureAwait(false)) with { HasMore = true, OldestCursor = null };
        public Task<MessageLink.Core.Messaging.ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => inner.GetChatAsync(chatId, cancellationToken);
        public Task<MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
            => inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
    }
}
