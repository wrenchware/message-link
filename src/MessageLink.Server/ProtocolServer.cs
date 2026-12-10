using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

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
/// What <see cref="ProtocolServer.Compose"/> assembles a server from. The real servers (<see cref="ServerComposition"/>)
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
    /// <summary>The providers' catch-ups, put in the log in the order they happen, ahead of the events that follow them;
    /// the server owns it from then on. Only the real servers announce them.</summary>
    public BackendCaughtUp? CaughtUp { get; init; }
    /// <summary>The way out through the server's tailnet door (<see cref="ProtocolServer.Tailnet"/>). Null where no door
    /// can open one.</summary>
    public TailnetOutbound? Tailnet { get; init; }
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
    private readonly BackendCaughtUp? caughtUp;

    /// <summary>Hermes as the server's page sets it up: the backend itself, since the protocol has no way to.
    /// Null where Hermes does not run.</summary>
    internal MessageLink.App.Services.Hermes.HermesBackend? HermesSetup { get; }
    /// <summary>The way out through the server's tailnet door, which the door opens for each of its runs (TailnetDoor).
    /// Null where no server composed it.</summary>
    internal TailnetOutbound? Tailnet { get; }

    private ProtocolServer(ProtocolServices services, string version, EventLog eventLog, StatePublisher statePublisher, OperationJournal journal, UploadStore uploads,
        TypingHub typingHub, IServerIdentity identity, ServerScheduledSends scheduled, ServerUnsettledSends unsettled, ServerRepeats? repeats, ServerSavedPhotos savedPhotos, ConversationHistory history,
        MessageLink.App.Services.Hermes.HermesBackend? hermes, BackendCaughtUp? caughtUp, TailnetOutbound? tailnet, SavedContactNames savedContactNames)
    {
        Services = services; Version = version; EventLog = eventLog; StatePublisher = statePublisher; Journal = journal; this.uploads = uploads; this.typingHub = typingHub;
        Identity = identity; Scheduled = scheduled; Unsettled = unsettled; Repeats = repeats; this.savedPhotos = savedPhotos; this.history = history; HermesSetup = hermes;
        this.caughtUp = caughtUp; Tailnet = tailnet; SavedContactNames = savedContactNames;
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
    /// <summary>Names the person's phone just saved, shown until the service shows its own: the network door's contacts
    /// queue tells it each one.</summary>
    internal SavedContactNames SavedContactNames { get; }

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
        // A name just saved through the phone goes on the rows as they leave the providers, so every part of the server
        // and every client reads the same row.
        var savedNames = new SavedContactNames(core.Conversations.Chats, core.Clock ?? TimeProvider.System, log);
        var conversations = core.Conversations with { Chats = savedNames };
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
        var source = history.Over(savedNames.Over(core.ProviderFeed));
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
        server = new ProtocolServer(services, core.Version, eventLog, statePublisher, journal, uploads, typingHub, identity, scheduled, unsettled, repeats, savedPhotos, history, core.Hermes,
            core.CaughtUp, core.Tailnet, savedNames);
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
        if (core.CaughtUp is { } caughtUp) caughtUp.CaughtUp += notice => eventLog.AppendCaughtUp(notice);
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
