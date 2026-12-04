using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server.Backup;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// What every server is built from (docs/GLOSSARY.md, "Server composition"): its stores where <see cref="ServerLayout"/>
/// puts them, the backends and the routers over them, the protocol server and its backup, and each account's restore
/// step. The app's <c>OnLaunched</c> without anything that draws: no window, no notifications, no decorators (merges,
/// labels, local preferences, the search catalogue and the conversation cache stay in the client). A platform adds only
/// what differs (<see cref="ServerPlatform"/>). Building it connects nothing: the providers start only when the
/// platform's restore runs the steps of <see cref="ComposedServer"/>.
/// </summary>
internal static class ServerComposition
{
    public static ComposedServer Compose(ServerLayout layout, ServerPlatform platform)
    {
        var log = platform.Log;
        var step = new StepClock(log);
        var collection = new ServiceCollection();
        // What only the platform can do.
        collection.AddSingleton(platform.Protector);
        collection.AddSingleton(platform.Photos);
        if (platform.VideoFrames is { } frames) collection.AddSingleton(frames);
        collection.AddSingleton(platform.GoogleBrowser);
        // The stores the backends keep their state in, at the same paths as the app's: one server per data root, so
        // only one of them is open.
        collection.AddSingleton<IPrivateStateStore>(sp => new MessageLink.Storage.SqlitePrivateStateStore(layout.State, sp.GetRequiredService<IStateProtector>()));
        collection.AddSingleton<PrivateState>();
        collection.AddSingleton(sp => new MessageLink.Storage.MediaDiskCache(layout.Media, sp.GetRequiredService<IStateProtector>()));
        collection.AddSingleton(sp => new MessageLink.Storage.MessageArchive(layout.Archive, sp.GetRequiredService<IStateProtector>()));
        collection.AddSingleton<ISavedPhotoStore>(sp => new MessageLink.Storage.SavedPhotoStore(layout.SavedPhotos, sp.GetRequiredService<IStateProtector>()));
        collection.AddSingleton(sp => new SavedPhotos(sp.GetRequiredService<ISavedPhotoStore>(), () => sp.GetService<IMediaReader>(), AppLog.Write));
        collection.AddSingleton<ComposerActivity>();
        // The providers and the routers over them. Hermes on another computer is reached through the server's own
        // tailnet door when it runs (TailnetOutbound).
        var tailnet = new TailnetOutbound();
        collection.AddBackends(tailnet.ConnectAsync);
        // What the server knows of its clients (client.state): Instagram's poll, the Google keeper's busy check and the
        // routers' private-reading net read it. With no client connected it says nobody is looking, so a headless
        // server never polls at the "present" pace.
        collection.AddSingleton(sp => new ServerClientState(layout.ClientState, sp.GetRequiredService<IStateProtector>(), AppLog.Write));
        collection.AddSingleton<IClientBusy>(sp => sp.GetRequiredService<ServerClientState>());
        collection.AddSingleton<IAppPresence>(sp => sp.GetRequiredService<ServerClientState>());
        collection.Replace(ServiceDescriptor.Singleton(sp => new MessagingRouter(sp.GetRequiredService<ConversationOwners>(), sp.GetRequiredService<ServerClientState>().Reading)));
        collection.Replace(ServiceDescriptor.Singleton(sp => new TypingRouter(sp.GetRequiredService<ConversationOwners>(), sp.GetRequiredService<ComposerActivity>(),
            sp.GetRequiredService<ServerClientState>().Reading)));
        // The avatar reader AddBackends registers reads chats through the port the window decorates; here nothing
        // decorates it.
        collection.AddSingleton<IChatReader>(sp => sp.GetRequiredService<MessagingRouter>());
        step.Took("registrations");
        var services = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        step.Took("container");

        var protector = platform.Protector;
        // What the administration asks of the server itself (Google's connection) exists only once the server does.
        ProtocolServer? built = null;
        var backends = new ServerBackends(services, platform,
            () => built?.StatePublisher.Latest?.State.Scopes.Any(scope => scope.Scope == ProviderScopes.Google && scope.Connected) == true);
        var google = backends.Google;
        var messenger = backends.Messenger;
        var instagram = backends.Instagram;
        var voice = backends.Voice;
        var hermes = services.GetRequiredService<MessageLink.App.Services.Hermes.HermesBackend>();
        step.Took("backends");
        var (gate, feed, scopes) = Feed(platform.Feeds, backends.Accounts, google, services.GetRequiredService<GoogleVoiceBackend>(), hermes);
        backends.Unavailable = platform.Unavailable?.Invoke(backends);
        var remoteSignIn = platform.RemoteSignIn?.Invoke(backends) ?? new RemoteSignIns(null, null, null);
        step.Took("feed");
        // Made on first use, never by the app's in-process server. The server's snoozes are rows of it, and its
        // ChatSnoozes-v1 files (the in-process app's too, on a root they share) are taken in once, at that first use,
        // and left as they are.
        var shared = new SharedStateStore(layout.Shared, protector, log);
        // A space nobody has chosen private reading in reads it off, as the guide says, and not private for every
        // service (no row is private to a client).
        shared.GiveReadingDefaults();
        // Its status, its accounts and their removal, for its page and the server's owner (protocol 20).
        var admin = platform.Admin(backends);
        var kept = platform.KeptHistory?.Invoke(backends);
        // The server's own backup: its data and identity, never a sign-in, into the folder chosen for it.
        var backup = new ServerBackupService(layout.BackupPaths, protector, platform.BackupFolder(), new BackendBackupMessenger(messenger, backends.Accounts), platform.Version, log);
        var options = new ProtocolServerOptions(services.GetRequiredService<MessagingRouter>(), services.GetRequiredService<DirectoryRouter>(),
            services.GetRequiredService<MediaRouter>(), services.GetRequiredService<TypingRouter>(), google, services.GetRequiredService<GoogleMediaBackend>(),
            messenger, instagram, voice, feed, SharedChatSnoozes.Over(shared, platform.Snoozes),
            platform.Version, log, services.GetRequiredService<ServerDiagnosticsSource>(),
            backends.Keeper, backends.Accounts, services.GetRequiredKeyedService<IAccessTokenStore>(BackendServices.ServerTokensKey),
            JournalStore: new ProtectedFileJournalStore(layout.Journal, protector),
            KeptHistory: kept,
            IncomingCards: services.GetRequiredService<IncomingCardRequester>(),
            ClientState: services.GetRequiredService<ServerClientState>(),
            UploadFolder: layout.Uploads, Restores: platform.Restores, Unavailable: backends.Unavailable,
            // The incoming unarchive is the server's, once for all its clients. Its watermarks are the server's own
            // state.db rows, the same ones the in-process app keeps on this root: a run of either after the other then
            // never asks again for an arrival the other asked for.
            IncomingUnarchive: new ServerUnarchive(services.GetRequiredKeyedService<PrivateState>(BackendServices.ServerTokensKey)),
            // The originals of the clients' saved photos are the server's to keep: its own store, read through its own
            // media router.
            SavedPhotos: services.GetRequiredService<SavedPhotos>(), SharedState: shared,
            // The scheduled sends are the server's too: kept as rows of the shared state, fired by this server with
            // every client closed.
            Scheduled: new ServerScheduled(Files: new MessageLink.Storage.ScheduledFileStore(layout.ScheduledFiles, protector)),
            // Each provider's lifecycle lock in front of the ports the page and the clients sign in through, shared
            // with the start's restore and a removal.
            AccountLocks: backends.LoginGate,
            RemoteSignIn: remoteSignIn.Messages, VoiceRemoteSignIn: remoteSignIn.Voice, MetaRemoteSignIn: remoteSignIn.Meta,
            BrowserOutOfDate: platform.BrowserOutOfDate,
            // The server's own logs, by name, for the server's owner's copies (protocol 18): never a path from a
            // client, and nothing but the fixed-format logs.
            Logs: platform.Logs, Admin: admin,
            // The conversation list's revisions (protocol 23) in its own protected state.db, so a phone's sync after a
            // restart is a delta, not the whole list again.
            ConversationSyncStore: services.GetRequiredService<IPrivateStateStore>(),
            // Every conversation kept whole (protocol 24), sealed under the state key like the other stores; the app's
            // in-process server keeps none.
            WholeHistory: new MessageLink.Storage.HistoryDatabase(layout.History, protector),
            // Its status to every device, Back up now and its password to the server's owner (protocol 26).
            Backup: backup, HelperCells: platform.HelperCells, Hermes: hermes, Tailnet: tailnet);
        var host = ProtocolServer.Create(options);
        built = host;
        // Each change in how the backup stands is a signal in the server's sequence, so a client of 26 reads the status
        // again.
        backup.Changed += status => host.Services.Events?.AppendSignal(new AccountSignal(AccountSignals.Backup, !status.Stale));
        // A PC backup's choices wait for the key the shared state is filed under, then go in once
        // (SharedStateStore.ImportBundleAsync).
        backup.CurrentKey = shared.Space.CurrentKeyAsync;
        backup.ImportBundle = async (bundle, ct) =>
        {
            var imported = await shared.ImportBundleAsync(bundle, resume: true, ct).ConfigureAwait(false);
            return (imported.Status, imported.Added, imported.Skipped, imported.Refused);
        };
        // An account removed on the server's own page takes what the server kept of it, as a client's sign-out does
        // (the whole history's copies).
        admin.Ended = host.Services.AccountEnded;
        step.Took("host");
        var restores = new AccountRestores(backends.Accounts, platform.Restores, services.GetRequiredService<IMessengerAccount>(),
            services.GetRequiredService<IInstagramAccount>(), log);
        return new ComposedServer(layout, services, host, gate, scopes, backup, shared, admin, options, platform.Restores, restores);
    }

    // Every account's feed, the first of each service and each added one (ProviderAccounts.Over), and Hermes' always.
    // Each Google Messages account's, when Google runs here, is held by Google's gate and runs once its own pairing is
    // saved, since let go it connects that pairing by itself; that gate sits within the others' own, so a skipped or held
    // restore can let the others go (GatedRealtimeFeed.OpenPassive). Google Voice's joins them where it runs: left out,
    // no Voice arrival reaches a client, a push or the whole history as it happens. The scopes are the services', in the
    // order the server has always named them.
    private static (GatedRealtimeFeed Gate, IRealtimeFeed Feed, IReadOnlyList<string> Scopes) Feed(ServerFeeds feeds, ProviderAccounts accounts,
        GoogleMessagesBackend google, GoogleVoiceBackend voice, MessageLink.App.Services.Hermes.HermesBackend hermes)
    {
        var connecting = feeds.Google ? new GatedRealtimeFeed(google, runs: () => MessagingRouter.GoogleMessagesExpected) : null;
        var list = new List<(string Scope, IRealtimeFeed Feed)>();
        if (feeds.Voice) list.Add((ProviderScopes.VoicePrefix, voice));
        list.Add((ProviderScopes.Hermes, hermes));
        var gate = new GatedRealtimeFeed(new CompositeRealtimeFeed(() => true, [.. list]), connecting);
        string[] scopes = [.. connecting is null ? [] : new[] { ProviderScopes.Google }, ProviderScopes.Messenger,
            .. feeds.Voice ? new[] { ProviderScopes.VoicePrefix } : [], ProviderScopes.Instagram, ProviderScopes.Hermes];
        return (gate, accounts.Over(gate, (account, own) => Hold(accounts, gate, connecting, google, account, own)), scopes);
    }

    /// <summary>
    /// How the server holds one account's feed (ProviderAccounts.Over): Messenger's and Instagram's by the providers'
    /// <paramref name="gate"/>, an added Instagram account's also until the start's restore has run through the added
    /// accounts (its feed starts the inbox poll, which reads Instagram, and a skipped or held restore lets the gate go
    /// early); each Google Messages account's by Google's own (<paramref name="connecting"/>, null where Google doesn't
    /// run here, and then not at all), the first's being that gate's own feed and each added one's run beside it once
    /// its own pairing is saved.
    /// </summary>
    internal static IRealtimeFeed? Hold(ProviderAccounts accounts, GatedRealtimeFeed gate, GatedRealtimeFeed? connecting, GoogleMessagesBackend firstGoogle,
        ProviderAccounts.Account account, IRealtimeFeed own) => account.Google switch
    {
        null when account.Instagram is not null && account.Slot.Key is not null => gate.Holding(own, () => accounts.AddedRestored),
        null => gate.Holding(own),
        _ when connecting is null => null,
        var first when ReferenceEquals(first, firstGoogle) => connecting,
        var added => connecting.Holding(own, () => added.Files.SessionSaved),
    };
}

/// <summary>
/// A composed server: its container, host, feed and backup, and the steps a platform's restore is made of. Each step
/// goes through the host's one slot for its account (<see cref="RestoreOnce"/>), so the restore a client asks for is
/// answered with the server's result or waits for it, and never logs in a second time. Outcomes are logged as words and
/// counts, never a name (<see cref="AccountRestores"/>).
/// </summary>
internal sealed class ComposedServer(ServerLayout layout, ServiceProvider services, ProtocolServer host, GatedRealtimeFeed feed, IReadOnlyList<string> feedScopes,
    ServerBackupService backup, SharedStateStore shared, IComposedServerAdmin admin, ProtocolServerOptions options, RestoreOnce restores, AccountRestores accounts) : IDisposable
{
    public ServerLayout Layout => layout;
    public ServiceProvider Services => services;
    public ProtocolServer Host => host;
    /// <summary>The server's own backup, whose schedule the run starts beside the host.</summary>
    public ServerBackupService Backup => backup;
    public SharedStateStore Shared => shared;
    public IComposedServerAdmin Admin => admin;
    /// <summary>What the server was made from, for the harness.</summary>
    internal ProtocolServerOptions Options => options;
    /// <summary>The providers' feeds, by scope.</summary>
    public IReadOnlyList<string> FeedScopes => feedScopes;
    public RestoreOnce Restores => restores;
    /// <summary>The restore's step for each account, for the harness.</summary>
    internal AccountRestores AccountRestores => accounts;

    /// <summary>The first account's lifecycle lock for a provider word (<see cref="ProviderAccounts.FirstLifecycle"/>).</summary>
    public SemaphoreSlim LoginGate(string provider) => services.GetRequiredService<ProviderAccounts>().FirstLifecycle(provider);

    /// <summary>Lets every feed go, Google's too: done by the restore once the others have started.</summary>
    public void OpenFeed() => feed.Open();

    /// <summary>The start's restore is skipped or held: every feed but Google's own goes now, so Hermes and an account
    /// connected meanwhile are heard.</summary>
    public void OpenPassiveFeed() => feed.OpenPassive();

    /// <summary>The server's restore will not run, or has ended: a client waiting on it is answered skipped rather than
    /// left waiting.</summary>
    public void EndRestores() => restores.End();

    /// <summary>
    /// Whether the start's restore would log a Messenger or Instagram account in: one is saved here. The restore ledger
    /// counts only those (<see cref="RestoreLedger.StartAsync"/>); a start that restores only Google, or nothing, does
    /// not spend the hour.
    /// </summary>
    public bool RestoresAccounts => services.GetRequiredService<ProviderAccounts>().Added.Any(a => a.Messenger?.SessionSaved == true || a.Instagram?.HasSavedSession == true)
        || services.GetRequiredService<IMessengerAccount>().State.Saved || services.GetRequiredService<IInstagramAccount>().State.Saved;

    /// <summary>One provider's step of the restore, logged by the word <paramref name="provider"/>: nothing is started
    /// once the stop has begun.</summary>
    public Task RestoreStepAsync(string provider, CancellationToken stop, Func<Task<string>> restore) => accounts.StepAsync(provider, stop, restore);

    /// <summary>Each added account's saved session, one after another, by the same step as the first account's
    /// (<see cref="AccountRestores.RestoreAddedAsync"/>). The platforms run it first, ahead of the first accounts.</summary>
    public Task RestoreAddedAccountsAsync(CancellationToken stop) => accounts.RestoreAddedAsync(stop);

    /// <summary>The first Messenger and Instagram accounts' saved sessions, side by side, each under its lifecycle lock.
    /// Instagram's is its own restore, unchanged: at most three tries, none after an answer only the user can
    /// change.</summary>
    public Task RestoreMessengerAndInstagramAsync(CancellationToken stop) => accounts.RestoreFirstAsync(stop);

    /// <summary>The word Google Voice's restore is logged with.</summary>
    public const string VoiceProvider = "gvoice";

    /// <summary>Google Voice's saved accounts, each through its own helper, a stale sign-in first renewed from its own
    /// browser profile.</summary>
    public Task RestoreVoiceAsync(CancellationToken stop) =>
        RestoreStepAsync(VoiceProvider, stop, async () => $"failed={(await restores.RunAsync(RestoreOnce.Voice, () => services.GetRequiredService<GoogleVoiceAccounts>().RestoreAsync(stop)).ConfigureAwait(false)).Count}");

    /// <summary>
    /// Google Messages' saved pairing, found and its accounts listed, as the window's Connect command does.
    /// <paramref name="beginConnect"/> is held for the connect, so a sign-in renewal that ends meanwhile does not
    /// connect again beside it.
    /// </summary>
    public Task RestoreGoogleAsync(CancellationToken stop, Func<IDisposable?> beginConnect) =>
        RestoreStepAsync(RestoreOnce.Google, stop, () => restores.RunAsync(RestoreOnce.Google, async () =>
        {
            if (!MessagingRouter.GoogleMessagesExpected) return "not_saved";
            using var connecting = beginConnect();
            var backend = services.GetRequiredService<IChatBackend>();
            await backend.DiscoverAsync(stop).ConfigureAwait(false);
            return $"accounts={(await backend.GetAccountsAsync(stop).ConfigureAwait(false)).Count}";
        }));

    public void Dispose()
    {
        host.Dispose();
        services.Dispose();
    }
}
