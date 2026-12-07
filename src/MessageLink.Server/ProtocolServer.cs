using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// What a server is given: the backends it serves, the stores every server keeps, and the few things only its platform
/// can supply. What is Windows-only (the state protector, the photo re-encoder) is already inside the backends as a
/// port; <see cref="Snoozes"/> is the one store the server serves directly, and how it is protected is the platform's
/// business. Every server has each positional part, so a host that leaves one out does not build. The init-only parts
/// are what only some servers have; one left null serves none.
/// </summary>
/// <param name="ProviderFeed">Every provider's events as one feed, which the server runs once into its event
/// log.</param>
/// <param name="Snoozes">The store behind <c>snoozes.*</c>.</param>
/// <param name="Version">Offered in the handshake; a client refuses a server that is not its own version.</param>
/// <param name="Log">The server's log; every line any part of the server writes goes through it.</param>
/// <param name="Diagnostics">The server's helpers and cache sizes, served as <c>host.diagnostics</c>.</param>
/// <param name="ServerTokens">The store the backends read the Google profile through
/// (<c>BackendServices.ServerTokensKey</c>); the server puts the identities read through it (Google paired, the local
/// key, the saved-message scopes) in its state.</param>
/// <param name="JournalStore">Where the operation journal keeps itself across a restart.</param>
/// <param name="IncomingCards">What <c>media.requestCard</c> asks (it needs the Google archive, which the composition
/// root holds).</param>
/// <param name="ClientState">What the host knows of its clients (<c>client.state</c>); the same object the backends
/// read presence, busy, private reading and link previews through.</param>
/// <param name="UploadFolder">Where files on their way to a send spill, encrypted under a key that lives only in this
/// run (<see cref="UploadStore"/>).</param>
/// <param name="Restores">The server's own launch restore: a client's restore of a provider it covers answers the
/// server's.</param>
/// <param name="SharedState">The shared state behind <c>state.*</c>: <c>Server\shared.db</c>, filed under the key pinned
/// beside it in <c>Server\space.protected</c>, which the server then serves as its <c>LocalKey</c>.</param>
/// <param name="IncomingUnarchive">The server returns an archived conversation to the inbox when a message arrives in
/// it, once for all its clients (<see cref="ServerIncomingUnarchive"/>), with its watermarks in these rows.</param>
/// <param name="SavedPhotos">The originals of its clients' saved messages' photos, which the host keeps itself and
/// serves to whichever device opens one (<see cref="ServerSavedPhotos"/>).</param>
/// <param name="Scheduled">The server keeps its clients' scheduled sends and fires them itself, with every client
/// closed, and serves <c>scheduled.*</c> (<see cref="ServerScheduledSends"/>).</param>
/// <param name="AccountLocks">Each provider's lifecycle lock (<see cref="RestoreOnce.Messenger"/>,
/// <see cref="RestoreOnce.Instagram"/>), the one its start's restore and a removal on the page take: the Messenger and
/// Instagram ports and their helper restarts are served behind it (LockedAccounts).</param>
/// <param name="Logs">The server gives its own logs, by a name from a fixed list, to any paired device
/// (<c>host.logs</c>, protocol 18).</param>
/// <param name="Admin">The server serves its status, its accounts and their removal (<c>host.status</c>,
/// <c>host.accounts</c>, <c>host.removeAccount</c>, protocol 20).</param>
/// <param name="ConversationSyncStore">Where the conversation list's revisions are kept (protocol 23), so a phone's sync
/// after a restart is a delta.</param>
/// <param name="WholeHistory">The server keeps every conversation whole in this store
/// (<see cref="ConversationHistory"/>), answers its clients' history reads from it and serves <c>history.*</c>
/// (protocol 24).</param>
/// <param name="Backup">The server serves its own backup (<c>server.backup.*</c>, protocol 26).</param>
/// <param name="HelperCells">What opens the cells Messenger's helper seals in its kept history.</param>
/// <param name="Hermes">Hermes as the server's page sets it up; its repeats are the server's.</param>
/// <param name="Tailnet">The way out through the server's tailnet door, which the door opens for each of its
/// runs.</param>
internal sealed record ProtocolServerOptions(
    MessagingRouter Messaging, DirectoryRouter Directory, MediaRouter Media, TypingRouter Typing,
    GoogleMessagesBackend Google, GoogleMediaBackend GoogleMedia, MessengerBackend Messenger, InstagramBackend Instagram, GoogleVoiceAccounts VoiceAccounts,
    IRealtimeFeed ProviderFeed, IChatSnoozes Snoozes, string Version, Action<string> Log, IServerDiagnostics Diagnostics, GoogleSignInKeeper Keeper, ProviderAccounts Accounts,
    IAccessTokenStore ServerTokens, IOperationJournalStore JournalStore, IncomingCardRequester IncomingCards, ServerClientState ClientState, string UploadFolder,
    RestoreOnce Restores, SharedStateStore SharedState, ServerUnarchive IncomingUnarchive, SavedPhotos SavedPhotos, ServerScheduled Scheduled,
    Func<string, SemaphoreSlim> AccountLocks, IServerLogs Logs, IServerAdmin Admin, IPrivateStateStore ConversationSyncStore,
    MessageLink.Storage.HistoryDatabase WholeHistory, IServerBackup Backup, IHelperCellUnprotector HelperCells,
    MessageLink.App.Services.Hermes.HermesBackend Hermes, TailnetOutbound Tailnet)
{
    /// <summary>What the server serves in place of the providers it does not run (the Linux server). Null runs all
    /// four.</summary>
    public ServerUnavailablePorts? Unavailable { get; init; }
    /// <summary>The kept history behind <c>search.query</c>'s kept source and <c>search.warmKept</c>, in the helper's
    /// own store (the Linux server). Null searches the default one.</summary>
    public IKeptHistorySearch? KeptHistory { get; init; }
    /// <summary>Given (the Linux server run with Google Messages and a headed browser), the host signs Google Messages
    /// in in a browser of its own, shown on the server's page.</summary>
    public IRemoteSignInHost? RemoteSignIn { get; init; }
    /// <summary>Given (the Linux server run with its own Chrome), asked every time the state is built whether that
    /// Chrome has gone unrenewed past its age (protocol 14), whether or not the sign-in in it is offered. Null, and the
    /// sign-in port's own answer, say nothing.</summary>
    public Func<bool>? BrowserOutOfDate { get; init; }
    /// <summary>Given (the Linux server run with its own Chrome), the host signs Google Voice in in that Chrome on a
    /// profile of the account's own, shown on the server's page (<c>accounts.voice.remoteSignIn</c>, protocol 15), and
    /// says so in its state.</summary>
    public IRemoteSignInHost? VoiceRemoteSignIn { get; init; }
    /// <summary>Given (the Linux server run with its own Chrome), the host signs Messenger and Instagram in in that
    /// Chrome on a throwaway profile, shown on the server's page (<c>accounts.remoteSignIn</c>, protocol 27), and says
    /// which in its state.</summary>
    public IRemoteCookieSignInHost? MetaRemoteSignIn { get; init; }
}

/// <summary>
/// The ports the server's own parts read and write conversations through: the whole history is made over them, the
/// incoming unarchive asks <see cref="Settings"/> and <see cref="Sender"/>, a scheduled send reads
/// <see cref="Chats"/>, files and a first message are read back into the history, and <see cref="Typing"/> feeds the
/// typing hub. The real server gives its routers; the sample server its made-up people.
/// </summary>
/// <param name="Peek">Null where nothing answers a peek: the history then reads whole pages.</param>
/// <param name="Windows">Null where nothing reads a window around a message: the history then reads pages.</param>
internal sealed record ServerConversations(IChatReader Chats, IMessageSender Sender, IMessagePeek? Peek, IHistoryWindowReader? Windows, IMessageActions Actions,
    IMessageMutations Mutations, IHistoryFacts Facts, IChatSettingsBackend Settings, IAttachmentBackend Attachments, IAttachmentBatchBackend Batches,
    IFirstMessageStarter FirstMessage, ITypingService Typing);

/// <summary>
/// What <see cref="ProtocolServer.Compose"/> assembles a server from. The real server (<see cref="ProtocolServer.Create"/>)
/// and the sample server both come through it, so the parts every server keeps are wired in one place.
/// </summary>
/// <param name="Ports">What the server serves besides its own parts: accounts, contacts, media, the host's
/// administration. The ports <see cref="ProtocolServer.Compose"/> fills are replaced.</param>
/// <param name="Identity">The accounts' identities; the shared state is filed under the space key pinned beside
/// them.</param>
/// <param name="State">The server's state, built from the parts the assembly made (<see cref="ServerParts"/>).</param>
/// <param name="Hermes">Null for a server without Hermes (the sample run as one before protocol 31): no account and no
/// repeats.</param>
internal sealed record ServerCoreOptions(ServerConversations Conversations, ProtocolServices Ports, IRealtimeFeed ProviderFeed, IServerIdentity Identity,
    SharedStateStore SharedState, MessageLink.Storage.HistoryDatabase WholeHistory, IOperationJournalStore JournalStore, ServerUnarchive IncomingUnarchive,
    ServerScheduled Scheduled, IPrivateStateStore ConversationSyncStore, string UploadFolder, SavedPhotos SavedPhotos,
    MessageLink.App.Services.Hermes.HermesBackend? Hermes, Func<ServerParts, Func<ServerState>> State, string Version, Action<string> Log)
{
    /// <summary>How long after starting the history's first walk begins; null keeps the history's own.</summary>
    public TimeSpan? HistoryWalkDelay { get; init; }
    /// <summary>How often the state is looked at again with nothing to announce a change; null keeps the publisher's
    /// own few seconds.</summary>
    public TimeSpan? StateInterval { get; init; }
    /// <summary>The clock the journal and the records of unsettled sends read; null is the system's. The harness's server
    /// gives its own, to move a schedule's time on.</summary>
    public TimeProvider? Clock { get; init; }
}

/// <summary>What a server's state is built from, once the assembly has made it: the identity with its space attached,
/// Hermes's account as clients see it, and whether repeats are kept.</summary>
internal sealed record ServerParts(IServerIdentity Identity, IHermesAccount? Hermes, bool Repeats);

/// <summary>
/// The ports a server serves in place of the providers it does not run (the Linux server: Google Messages, Google Voice
/// and Instagram). The server's state, the account routes, the Google connect (<c>backend.discover</c>,
/// <c>accounts.list</c>) and helper restarts use these instead of the backends. Each one left null is the backend's
/// own. <paramref name="GoogleRuns"/> marks a <paramref name="Google"/> that is a working account served in the
/// backend's place (the Linux server with Google Messages on), not a refusal, so the state does not call Google absent.
/// <paramref name="VoiceRuns"/> is the same for Google Voice (the Linux server with its own Chrome): its
/// <paramref name="Voice"/> is the real accounts behind a port that refuses the cookie hand-over.
/// </summary>
internal sealed record ServerUnavailablePorts(IGoogleMessagesAccount? Google = null, IInstagramAccount? Instagram = null, IGoogleVoiceAccounts? Voice = null,
    MessageLink.Core.Backend.IChatBackend? Backend = null, IHelperRestarter? HelperRestarts = null, bool GoogleRuns = false, bool VoiceRuns = false)
{
    public bool GoogleAbsent => Google is not null && !GoogleRuns;
    public bool VoiceAbsent => Voice is not null && !VoiceRuns;
}

/// <summary>
/// The server side of the protocol: the real routers and stores behind a <see cref="ProtocolServices"/>, the event log
/// that serves the providers' feed, the server's pushed state, the journal that makes a send happen at most once, and
/// the upload store. A transport starts a dispatcher over <see cref="Services"/> and <see cref="Journal"/>.
/// </summary>
internal sealed class ProtocolServer : IDisposable
{
    private readonly UploadStore uploads;
    private readonly TypingHub typingHub;
    private readonly ServerSavedPhotos savedPhotos;
    private readonly ConversationHistory history;
    // The providers' catch-ups, which only the real server announces.
    private BackendCaughtUp? caughtUp;

    /// <summary>Hermes as the server's page sets it up: the backend itself, since the protocol has no way to.
    /// Null where Hermes does not run.</summary>
    internal MessageLink.App.Services.Hermes.HermesBackend? HermesSetup { get; }
    /// <summary>The way out through the server's tailnet door, which the door opens for each of its runs (TailnetDoor).
    /// Null where no server composed it.</summary>
    internal TailnetOutbound? Tailnet { get; private set; }

    private ProtocolServer(ProtocolServices services, string version, EventLog eventLog, StatePublisher statePublisher, OperationJournal journal, UploadStore uploads,
        TypingHub typingHub, IServerIdentity identity, ServerScheduledSends scheduled, ServerUnsettledSends unsettled, ServerRepeats? repeats, ServerSavedPhotos savedPhotos, ConversationHistory history,
        MessageLink.App.Services.Hermes.HermesBackend? hermes)
    {
        Services = services; Version = version; EventLog = eventLog; StatePublisher = statePublisher; Journal = journal; this.uploads = uploads; this.typingHub = typingHub;
        Identity = identity; Scheduled = scheduled; Unsettled = unsettled; Repeats = repeats; this.savedPhotos = savedPhotos; this.history = history; HermesSetup = hermes;
    }

    public ProtocolServices Services { get; private set; }
    internal Func<string, string?, CancellationToken, Task<NativeAuthenticationTarget>>? NativeAuthentication { get; set; }

    internal void ConfigureAccountSignIn(Func<string, string, CancellationToken, Task<ProtocolServices>> select) => Services = Services with { AccountSignIn = select };
    public string Version { get; }
    public EventLog EventLog { get; }
    public StatePublisher StatePublisher { get; }
    /// <summary>The journal belongs to the host, not to a connection: it is what makes a send, and a sign-in, happen at
    /// most once.</summary>
    public OperationJournal Journal { get; }
    /// <summary>The accounts' identities, with the shared state's space attached: the key its rows are filed
    /// under.</summary>
    internal IServerIdentity Identity { get; }
    /// <summary>The clients' scheduled sends, which this server keeps and fires.</summary>
    internal ServerScheduledSends Scheduled { get; }
    /// <summary>The records of sends that may not have gone, ordinary and scheduled: their one writer.</summary>
    internal ServerUnsettledSends Unsettled { get; }
    /// <summary>Hermes's repeats; null where Hermes does not run.</summary>
    internal ServerRepeats? Repeats { get; }

    // The first Messenger and Instagram accounts' restarts wait for their provider's lock; each added one's takes its own
    // only when it is free (LockedHelperRestarter).
    internal static IHelperRestarter LockRestarts(IHelperRestarter restarter, Func<string, SemaphoreSlim> locks, ProviderAccounts accounts) =>
        new LockedHelperRestarter(restarter, scope => scope == ProviderScopes.Messenger ? (locks(RestoreOnce.Messenger), true) : scope == ProviderScopes.Instagram ? (locks(RestoreOnce.Instagram), true)
            : ConnectionScope.Parse(scope) is { Account: not null } added && accounts.Of(added) is { } account && (account.Messenger ?? (object?)account.Instagram) is not null ? (account.Lifecycle, false) : null);

    /// <summary>
    /// The real server: its providers' account ports, each behind its lock, and every account's routes, assembled with
    /// the parts every server keeps (<see cref="Compose"/>).
    /// </summary>
    public static ProtocolServer Create(ProtocolServerOptions options)
    {
        var messaging = options.Messaging;
        var directory = options.Directory;
        var media = options.Media;
        var google = options.Google;
        var accounts = options.Accounts;
        accounts.LoadAsync().GetAwaiter().GetResult();
        messaging.Accounts = accounts; directory.Accounts = accounts; media.Accounts = accounts; options.Typing.Accounts = accounts;
        var log = options.Log;
        // The account ports as BackendServices registers them, made here rather than asked of the container; the adapters
        // hold no state of their own.
        var unavailable = options.Unavailable;
        var messengerAccount = new MessengerAccount(options.Messenger);
        IInstagramAccount instagramAccount = unavailable?.Instagram ?? new InstagramAccountLifecycle(options.Instagram);
        IGoogleMessagesAccount googleAccount = unavailable?.Google ?? new GoogleMessagesAccountPort(google, options.GoogleMedia);
        IGoogleVoiceAccounts voiceAccounts = unavailable?.Voice ?? new GoogleVoiceAccountsPort(options.VoiceAccounts);
        // Nothing tells the server of a sign-in, so it follows the files the key is read from itself.
        var tokens = options.ServerTokens;
        IServerIdentity identity = new MultipleAccountIdentity(ServerIdentityPort.Over(tokens, options.Messenger, options.Instagram, options.VoiceAccounts, followsFiles: true), accounts);
        var admin = new MultipleAccountAdmin(options.Admin, accounts, messaging.Health);
        options.IncomingCards.Accounts = accounts;
        var locks = options.AccountLocks;
        var ports = new ProtocolServices(Backend: new MultipleAccountBackend(unavailable?.Backend ?? google, accounts, log),
            Contacts: directory, FrequentContacts: directory, Groups: directory, Search: new ProviderAccountSearch(accounts, google), ReadState: new PrivateReadingServerReadState(messaging),
            Settings: messaging, Snoozes: options.Snoozes, Deletion: messaging, GroupManagement: directory, Media: media,
            MessengerAccount: new LockedMessengerAccount(messengerAccount, () => locks(RestoreOnce.Messenger)),
            InstagramAccount: new LockedInstagramAccount(instagramAccount, () => locks(RestoreOnce.Instagram)),
            GoogleAccount: googleAccount, VoiceAccounts: voiceAccounts, Typing: new PrivateReadingServerTyping(options.Typing), ComposerActivity: options.Typing,
            Diagnostics: options.Diagnostics,
            HelperRestarts: LockRestarts(unavailable?.HelperRestarts ?? new ServerHelperRestarter(accounts, options.VoiceAccounts, log), locks, accounts),
            KeptHistory: new ProviderAccountKeptHistory(accounts, options.KeptHistory ?? new MessengerKeptHistory(() => options.Messenger.SelfId is { } self ? MessengerKeptAccount.For(self) : null,
                options.Messenger.KnownChat, log, options.HelperCells), options.HelperCells, log),
            MediaPreparer: media, IncomingCards: options.IncomingCards, ClientState: options.ClientState, Restores: options.Restores,
            GoogleSignedIn: options.Keeper.SignedIn, Logs: options.Logs, Admin: admin, Backup: options.Backup,
            RemoteSignIn: options.RemoteSignIn, VoiceRemoteSignIn: options.VoiceRemoteSignIn, MetaRemoteSignIn: options.MetaRemoteSignIn)
        { RequiredProtocol = () => accounts.RequiresAccountProtocol ? ProtocolVersion.MultipleAccounts : ProtocolVersion.Minimum };
        var server = Compose(new ServerCoreOptions(
            new ServerConversations(messaging, messaging, messaging, messaging, messaging, messaging, messaging, messaging, media, media, directory, options.Typing),
            ports, options.ProviderFeed, identity, options.SharedState, options.WholeHistory, options.JournalStore, options.IncomingUnarchive, options.Scheduled,
            options.ConversationSyncStore, options.UploadFolder, options.SavedPhotos, options.Hermes,
            parts => new ServerStateBuilder(new ServerStatePorts(messaging, messaging, messaging, media, media, messaging, directory, directory, messengerAccount,
                instagramAccount, googleAccount, voiceAccounts, options.Typing, parts.Identity,
                GoogleAbsent: unavailable?.GoogleAbsent == true, VoiceAbsent: unavailable?.VoiceAbsent == true, InstagramAbsent: unavailable?.Instagram is not null,
                UnarchivesChats: true, FiresScheduled: true,
                ChromeOutOfDate: () => options.RemoteSignIn?.BrowserOutOfDate == true || options.BrowserOutOfDate?.Invoke() == true,
                AdditionalScopes: () => accounts.Added.Select(account => account.Scope.ToString()).ToArray(),
                Hermes: parts.Hermes, Repeats: parts.Repeats),
                AttachmentBatchRules.ItemLimit).Build,
            options.Version, log));
        var statePublisher = server.StatePublisher;
        accounts.Changed += () => statePublisher.Refresh();
        statePublisher.Attach(messengerAccount, instagramAccount, googleAccount, voiceAccounts);
        admin.Ended = server.Services.AccountEnded;
        // A Voice number's is forgotten by its own sign-out, which waits for it before the same number can be signed in
        // again and keeps what was scheduled after it began, so nobody tells AccountEnded of a number.
        options.VoiceAccounts.Forget = key =>
        {
            var began = server.Scheduled.Now;
            return () => server.ForgetAsync("voice", key, began);
        };
        // What the providers' catch-ups name goes into the log in the order they happen, ahead of the events that
        // follow them.
        var caughtUp = new BackendCaughtUp(accounts);
        caughtUp.CaughtUp += notice => server.EventLog.AppendCaughtUp(notice);
        server.caughtUp = caughtUp;
        server.Tailnet = options.Tailnet;
        return server;
    }

    /// <summary>
    /// Assembles a server from its parts: the journal, the whole history over the providers' feed, the incoming
    /// unarchive and the Marketplace label behind it, the event log, the shared state under its space key, the records
    /// of unsettled sends, the uploads, the schedule, Hermes's repeats, the state, the typing hub and the saved photos'
    /// originals, then starts them. It fills the ports those parts serve, over <see cref="ServerCoreOptions.Ports"/>:
    /// chats, sync, sends, peeks, actions, history windows, the whole history, attachments and batches, mutations, a
    /// first message, events, uploads, state, the typing feed, the shared state, the schedule, Hermes's account,
    /// repeats, imports and an account's end.
    /// </summary>
    internal static ProtocolServer Compose(ServerCoreOptions core)
    {
        var log = core.Log;
        var conversations = core.Conversations;
        var shared = core.SharedState;
        // The server's state, appended to the log whenever it changes, and put in the log ahead of the connection event
        // that announced it. The publisher and the log refer to each other, so the hook is set through a local.
        StatePublisher? publisher = null;
        // Made ahead of the log: the incoming unarchive asks through it, as a client's chats.set would.
        var journal = new OperationJournal(core.Clock, log, core.JournalStore);
        // The whole history sees each event first, nearest the providers: the messages it names are in the copy before
        // anything else reads them.
        var history = new ConversationHistory(core.WholeHistory, conversations.Chats, conversations.Sender, conversations.Peek, conversations.Windows,
            conversations.Actions, conversations.Mutations, log, conversations.Facts) { WalkDelay = core.HistoryWalkDelay ?? HistoryTimings.DefaultWalkDelay };
        var source = history.Over(core.ProviderFeed);
        // The incoming unarchive runs in the log's source, so it sees every provider event once however many clients
        // read the log. The merges are a row of the shared state, read under the profile the store files the rows under
        // once the identity below is attached to it; before that nothing can be told of the merges, and the unarchive
        // then leaves the conversation (it throws).
        var unarchive = core.IncomingUnarchive with { Merges = new SharedMergeMembership(shared), ArchivesHere = new SharedArchivesHere(shared) };
        source = ServerIncomingUnarchive.Over(source, conversations.Settings, conversations.Sender, journal, unarchive, log);
        log("incoming unarchive via=host");
        // The Marketplace label: one labeller and one memory for every device, writing the shared book as a client would.
        // Its lookups go through the history's, so a conversation the service says it doesn't have counts toward
        // forgetting it there too.
        source = ServerMarketplaceLabels.Over(source, history.Lookups, shared, unarchive.State, unarchive.Merges, log);
        log("marketplace label via=host");
        // Each message event has its history change beside it: twice the ring, so a phone that resumes reaches back as far
        // as it would without them.
        var eventLog = new EventLog(source, EventLog.DefaultCapacity * 2, EventLog.DefaultSubscriberQueue * 2, log: log) { BeforeSourceEvent = change => publisher?.Watch(change) };
        history.Attach(eventLog);
        // The shared state is filed under its space key (Server\space.protected), pinned at the first write, and that key
        // is what the server serves as LocalKey from then on, so a later Google pairing cannot orphan the rows. Each commit
        // goes into the log in rev order.
        var identity = shared.AttachSpace(change => eventLog.AppendShared(change), core.Identity);
        // The records of sends that may not have gone, ordinary and scheduled, have this one writer.
        var unsettled = new ServerUnsettledSends(shared, core.Clock, log);
        unsettled.Watch(eventLog, history);
        unsettled.Serve(journal);
        // Files on their way to a send spill under a per-run key (UploadCipher).
        var uploads = new UploadStore(folder: core.UploadFolder, log: log);
        // The reads the history can answer (pages, held messages, resolves, peeks, windows) and the changes it reads back
        // go through it. Files and a first message go around the history's own ports, so they are read back into it.
        var readBack = new HistoryReadBack(conversations.Attachments, conversations.Batches, conversations.FirstMessage, history);
        // The server keeps and fires its clients' scheduled sends: the rows are its shared state's, filed under the key it
        // serves, and a send goes through its one journal and the whole history, so it is read back into the copy as one
        // sent now is. Started below, once the services stand.
        var scheduled = new ServerScheduledSends(shared, history, history, conversations.Chats, identity, journal, unsettled, core.Scheduled, log,
            core.Scheduled.Files is { } scheduledFiles ? new ScheduledFilePorts(scheduledFiles, uploads, readBack, readBack) : null);
        log("scheduled sends via=host");
        // Hermes (protocol 31): its account as clients see it, which has no way to set the address and keys. The server
        // takes those on its own page, as it does every account. Its repeats are rows of the shared state.
        IHermesAccount? hermesAccount = core.Hermes;
        var repeats = core.Hermes is { } prompts ? new ServerRepeats(shared, prompts, log: log) : null;
        var statePublisher = new StatePublisher(eventLog, core.State(new ServerParts(identity, hermesAccount, repeats is not null)), core.StateInterval, log);
        publisher = statePublisher;
        if (hermesAccount is not null) hermesAccount.Changed += (_, _) => statePublisher.Refresh();
        var step = new StepClock(log);
        statePublisher.Start();
        step.Took("host.first_state");
        // A read marker and a typing start arrive with the client's private-reading admission as an argument, since the
        // gate's AsyncLocal cannot cross; the server applies it around the router, which still refuses what is
        // unadmitted.
        var typingHub = new TypingHub(conversations.Typing, log);
        // The originals of its clients' saved photos, from the rows they write.
        var savedPhotos = new ServerSavedPhotos(shared, core.SavedPhotos, log);
        ProtocolServer? server = null;
        // chats.sync lists the rows as the history builds them, their last message from its copy, as chats.list does.
        var services = core.Ports with
        {
            Chats = history, ConversationSync = new ConversationSync(history, core.ConversationSyncStore, log), Sender = history, Peek = history, Actions = history,
            History = history, WholeHistory = history, Attachments = readBack, Mutations = history, FirstMessage = readBack, Events = eventLog,
            AttachmentBatches = readBack, Uploads = uploads, State = statePublisher, TypingFeed = typingHub, SharedState = shared, Scheduled = scheduled,
            HermesAccount = hermesAccount, Repeats = repeats, AccountEnded = (account, key) => _ = server!.ForgetAsync(account, key),
            // A PC's choices taken into the shared state once, and a key it adopts put in the server's state.
            Imports = new ServerStateImport(shared, uploads, () => Task.Run(() => statePublisher.Refresh()), log),
        };
        server = new ProtocolServer(services, core.Version, eventLog, statePublisher, journal, uploads, typingHub, identity, scheduled, unsettled, repeats, savedPhotos, history, core.Hermes);
        step.Took("host.rest");
        // Loaded and started off this thread: a message found sending is carried as interrupted, one whose window
        // passed while the server was down is held, and the rest wait for their time. A start that fails is tried again
        // (ServerScheduledSends.StartWithRetryAsync); nothing is sent by a schedule that has not loaded.
        _ = scheduled.StartWithRetryAsync();
        repeats?.Start();
        // The whole history is kept whether or not a client is connected: its store opens, and the providers' feed runs
        // from now on.
        history.Start();
        eventLog.Start();
        return server;
    }

    /// <summary>What the server kept of an account that ended: of scheduled sends, those made before
    /// <paramref name="createdBefore"/> when given.</summary>
    internal Task ForgetAsync(string account, string? key, DateTimeOffset? createdBefore = null)
    {
        savedPhotos.Ended(account, key);
        return Task.WhenAll(history.Ended(account, key), Scheduled.Ended(account, key, createdBefore));
    }

    /// <summary>Stops publishing state. A transport calls it before it closes its clients, and <see cref="Dispose"/>
    /// repeats it harmlessly.</summary>
    public void StopPublishing() => StatePublisher.Dispose();

    public void Dispose()
    {
        // First: nothing starts sending once the server is closing. A message only waiting stays for the next start
        // (the engine's own Stop).
        Scheduled.Dispose();
        Repeats?.Dispose();
        savedPhotos.Dispose();
        caughtUp?.Dispose();
        StatePublisher.Dispose();
        typingHub.Dispose();
        EventLog.Dispose();
        history.Dispose();
        uploads.Dispose();
        Journal.Dispose();
    }
}
