using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Server.Network;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.SampleServer;

/// <summary>What a sample server is started with.</summary>
/// <param name="DataFolder">Its certificate, paired devices, journal and shared state. A scratch folder: nothing in it is anybody's.</param>
/// <param name="BindAddress">127.0.0.1 by default: the Android emulator reaches this PC's loopback as 10.0.2.2. 0.0.0.0 for a phone on the network.</param>
/// <param name="AutoApprove">Let every request to join in as soon as its code is known, saying the code and the finish code (<see cref="SampleHostOptions.Say"/>).</param>
/// <param name="Pace">How quickly the other side answers; the harness shortens it.</param>
/// <param name="Say">What a person running it reads: the address, the fingerprint, each request to join with its codes.</param>
/// <param name="Scale">More made-up conversations and one long history, to measure a client against; null for the sample alone.</param>
/// <param name="Page">The server's page drawn as one in use is (<see cref="SamplePage"/>).</param>
/// <param name="NoHermes">Leave out the made-up Hermes (<see cref="SampleHermes"/>) and its repeats, as a server from before protocol 31.</param>
internal sealed record SampleHostOptions(string DataFolder, string BindAddress = "127.0.0.1", int Port = SampleHostOptions.DefaultPort, bool AutoApprove = true,
    SampleProvider.Pace? Pace = null, Action<string>? Log = null, Action<string>? Say = null, SampleScale? Scale = null, bool SyncFails = false,
    int SyncTransfers = ConversationSync.MaxTransfers, bool ListPreviews = false, bool NoHistory = false, bool Page = false, bool MultipleAccounts = false, bool NoHermes = false)
{
    /// <summary>Beside the real server's 8787, so both can run on one PC.</summary>
    public const int DefaultPort = 8790;
}

/// <summary>
/// A Message Link Server over made-up people: the real network door (TLS with a pinned certificate, device tokens, asking to join with
/// its codes, the page), dispatcher, operation journal, event log, pushed state and shared state, with <see cref="SampleProvider"/> where the providers
/// would be. The shared state starts with the phone's sample merges, labels and draft (<see cref="SampleShared"/>).
/// </summary>
internal sealed class SampleHost : IAsyncDisposable
{
    /// <summary>The key the shared rows are filed under, as a server's paired identity gives one: made up, and the same every run.</summary>
    public const string LocalKey = "sample:local-key";

    /// <summary>The made-up Messenger account's one-way scope, as a server's identity names one (<see cref="AccountScope"/>).</summary>
    public const string MessengerScope = "messenger:sample-scope";

    /// <summary>The page's password (it needs twelve characters or more): only the sample's, written here because nothing behind it is anybody's.</summary>
    public const string PagePassword = "sample-server";

    /// <summary>The birthday message kept for Leo, as the phone's sample has it, and the operation it is made under (with its day).</summary>
    public const string SeedText = "Happy birthday Leo! 🎂", SeedOperation = "sample-seed-leo-";

    private readonly NetworkServer network;
    private readonly EventLog events;
    private readonly StatePublisher state;
    private readonly CancellationTokenSource stop = new();
    private readonly Action<string> say;
    private readonly ServerScheduledSends scheduled;
    private readonly MessageLink.Server.ConversationHistory? history;
    private readonly MessageLink.App.Services.Hermes.HermesBackend? hermes;
    private readonly ServerRepeats? repeats;
    private readonly CancellationTokenSource hermesTyping;

    private SampleHost(NetworkServer network, EventLog events, StatePublisher state, SampleWorld world, SampleProvider provider, SharedStateStore shared,
        ServerScheduledSends scheduled, Action<string> say, MessageLink.Server.ConversationHistory? history, MessageLink.App.Services.Hermes.HermesBackend? hermes,
        ServerRepeats? repeats, CancellationTokenSource hermesTyping)
    {
        this.network = network; this.events = events; this.state = state; World = world; Provider = provider; Shared = shared; this.scheduled = scheduled; this.say = say; this.history = history;
        this.hermes = hermes; this.repeats = repeats; this.hermesTyping = hermesTyping;
    }

    /// <summary>The server's repeats over the made-up Hermes; null with <see cref="SampleHostOptions.NoHermes"/>.</summary>
    internal ServerRepeats? Repeats => repeats;

    public SampleWorld World { get; }
    public SampleProvider Provider { get; }
    public SharedStateStore Shared { get; }
    public int Port => network.Port;
    public string Fingerprint => network.Fingerprint;
    internal NetworkServer Network => network;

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
        // The real server's whole history over the sample's people, unless asked to serve as a server before it did (--no-history).
        var history = options.NoHistory ? null : new MessageLink.Server.ConversationHistory(new MessageLink.Storage.HistoryDatabase(Path.Combine(options.DataFolder, "history.db"), protector),
            provider, provider, null, null, provider, provider, log, provider) { WalkDelay = TimeSpan.FromSeconds(2) };
        var shared = new SharedStateStore(Path.Combine(options.DataFolder, "Server", SharedStateStore.FileName), protector, log);
        // The real server's incoming unarchive over the sample's people, as ProtocolServer.Create puts it in a server's log: an arrival
        // returns an archived conversation or merge to the inbox with every client closed, asking through the server's one journal.
        var journal = new OperationJournal(log: log);
        var watermarks = new PrivateState(new MessageLink.Storage.SqlitePrivateStateStore(Path.Combine(options.DataFolder, "Server", "state.db"), protector),
            () => shared.ProfileAsync());
        var source = ServerIncomingUnarchive.Over(history is null ? provider : history.Over(provider), provider, provider, journal,
            new ServerUnarchive(watermarks, Merges: new SharedMergeMembership(shared), ArchivesHere: new SharedArchivesHere(shared)), log);
        var events = new EventLog(source, history is null ? EventLog.DefaultCapacity : EventLog.DefaultCapacity * 2, log: log);
        history?.Attach(events);
        // As ProtocolServer.Create attaches a server's: rows filed under the pinned space key, and each commit put in the event log for every connection.
        var identity = shared.AttachSpace(change => events.AppendShared(change), new FixedIdentity(LocalKey, world));
        var served = await identity.ReadAsync().ConfigureAwait(false);
        // The server's repeats, in Hermes's threads only; one seeded on a new folder, weekdays at seven.
        var repeats = hermes is null ? null : new ServerRepeats(shared, hermes, log: log);
        var state = new StatePublisher(events, () =>
        {
            var built = SampleState(served, hermes, repeats is not null);
            return built with { Scopes = built.Scopes.Concat(world.AddedAccounts.Select(a => new ScopeState(ProviderScopes.OfChat(a.Id)!, true, true, CanSave: true))).ToArray() };
        }, write: log);
        state.Start();
        if (hermes is not null) hermes.Changed += (_, _) => state.Refresh();
        await SampleShared.SeedAsync(shared, served.LocalKey ?? LocalKey, world).ConfigureAwait(false);
        if (repeats is not null)
        {
            if ((await repeats.AllAsync().ConfigureAwait(false)).Count == 0)
                await repeats.CreateAsync(new RepeatCreateParams("sample-repeat-seed", SampleHermes.DefaultChat, SampleHermes.RepeatText, MessageLink.Core.Messaging.RepeatRule.Weekdays, 7 * 60)).ConfigureAwait(false);
            repeats.Start();
        }
        // The real server's schedule (ServerScheduledSends), over the sample's people: it keeps and fires Send later with every client closed, as a server does.
        // And its record of every send refused or of unknown outcome (refused: rows) for every device, as ProtocolServer.Create keeps a server's.
        var unsettled = new ServerUnsettledSends(shared, log: log);
        unsettled.Serve(journal);
        // Its files too (protocol 37), in the sample's own folder, so Send later with photos runs on a dev copy as on a server.
        var uploads = new UploadStore();
        var scheduledFiles = new MessageLink.Storage.ScheduledFileStore(Path.Combine(options.DataFolder, "scheduled-files.db"), protector);
        var scheduled = new ServerScheduledSends(shared, provider, provider, provider, identity, journal, unsettled, new ServerScheduled(Files: scheduledFiles), log,
            new ScheduledFilePorts(scheduledFiles, uploads, provider, provider));
        var services = new ProtocolServices(Backend: provider, Chats: history is null ? provider : history, WholeHistory: history,
            Peek: history, History: history,
            ConversationSync: new ConversationSync(options.SyncFails ? new Unfinished(provider) : provider, new MessageLink.Storage.SqlitePrivateStateStore(Path.Combine(options.DataFolder, "sync.db"), protector), log, options.SyncTransfers),
            Sender: history is null ? provider : history, Actions: history is null ? provider : history, ReadState: provider, Settings: provider,
            Mutations: history is null ? provider : history, Deletion: provider,
            Media: provider, Attachments: provider, AttachmentBatches: provider, Events: events, State: state, SharedState: shared, Uploads: uploads, Scheduled: scheduled,
            Contacts: provider, FrequentContacts: provider, Groups: provider, FirstMessage: provider, Typing: provider, TypingFeed: new TypingHub(provider, log),
            HermesAccount: hermes is null ? null : new ServerHermesAccount(hermes, canConfigure: false), Repeats: repeats) { RequiredProtocol = () => options.MultipleAccounts ? ProtocolVersion.MultipleAccounts : ProtocolVersion.Minimum };
        await scheduled.StartAsync().ConfigureAwait(false);
        if (history is not null)
        {
            history.Start();
            events.Start();
        }
        // The phone's own sample keeps a birthday message for Leo at eight; so does this one, made once a day (the same operation answers the same row, and one
        // sent or cancelled is never made again under it).
        var now = DateTimeOffset.Now;
        var eight = new DateTimeOffset(now.Date.AddHours(20), now.Offset);
        if (eight <= now) eight = eight.AddDays(1);
        await scheduled.CreateAsync(new ScheduledCreateParams(SeedOperation + eight.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture),
            SampleWorld.Messenger("leo"), SeedText, eight)).ConfigureAwait(false);
        var pageBackups = options.Page ? SamplePage.Backups(options.DataFolder, protector, log) : null;
        var network = await NetworkServer.StartAsync(options.Page ? SamplePage.With(services, options.DataFolder) : services, journal, "0.0.0-sample",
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
        var host = new SampleHost(network, events, state, world, provider, shared, scheduled, say, history, hermes, repeats, hermesTyping);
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
        new GoogleMessagesAccountState(false, false, false, false, null, null, false),
        [new GoogleVoiceAccountState(SampleWorld.VoiceKey, "+15550100100", "connected", 4, true)],
        [SampleWorld.VoiceKey],
        new ServerLimits(MaxFirstMessageLength: 1000, GroupNameMaximum: 100, BatchItemLimit: 10, FiresScheduled: true, Repeats: repeats),
        new TypingState(true, true),
        new AccountRevisions(),
        identity,
        hermes is null ? null : hermes.State with { CanConfigure = false });

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await network.DisposeAsync().ConfigureAwait(false);
        scheduled.Dispose();
        repeats?.Dispose();
        await hermesTyping.CancelAsync().ConfigureAwait(false);
        if (hermes is not null)
        {
            await hermes.CloseAsync().ConfigureAwait(false);
            hermes.Dispose();
        }
        hermesTyping.Dispose();
        state.Dispose();
        events.Dispose();
        history?.Dispose();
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

    // --sync-fails: each page says there is more and gives nowhere to go on from, so the conversation sync refuses ("Incomplete conversation list"),
    // as a server's whose provider list cannot be read whole; chats.list reads the provider itself and answers.
    private sealed class Unfinished(IChatReader inner) : IChatReader
    {
        public async Task<MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
            => (await inner.GetChatsAsync(olderThan, cancellationToken).ConfigureAwait(false)) with { HasMore = true, OldestCursor = null };
        public Task<MessageLink.Core.Messaging.ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => inner.GetChatAsync(chatId, cancellationToken);
        public Task<MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
            => inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
    }
}
