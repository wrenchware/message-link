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
/// what differs (<see cref="ServerPlatform"/>). Building it connects nothing: the providers start only when the run's
/// restore does (<see cref="ComposedServer.StartRunAsync"/>).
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
        var backends = new ServerBackends(services, platform);
        var google = backends.Google;
        var messenger = backends.Messenger;
        var instagram = backends.Instagram;
        var voice = backends.Voice;
        var hermes = services.GetRequiredService<MessageLink.App.Services.Hermes.HermesBackend>();
        step.Took("backends");
        // Each account's step of the start's restore, and whether it has ended, which an Instagram account's feed waits
        // for.
        var restores = new AccountRestores(backends.Accounts, platform.Restores, services.GetRequiredService<IChatBackend>, log);
        var (gate, feed, scopes) = Feed(platform.Feeds, backends.Accounts, restores, services.GetRequiredService<GoogleVoiceBackend>(), hermes);
        backends.Unavailable = platform.Unavailable?.Invoke(backends);
        var remoteSignIn = platform.RemoteSignIn?.Invoke(backends) ?? new RemoteSignIns(null, null, null);
        step.Took("feed");
        // Made on first use. The server's snoozes are rows of it, and its ChatSnoozes-v1 files (an older version's app
        // kept them on the same root) are taken in once, at that first use, and left as they are.
        var shared = new SharedStateStore(layout.Shared, protector, log);
        // A space nobody has chosen private reading in reads it off, as the guide says, and not private for every
        // service (no row is private to a client).
        shared.GiveReadingDefaults();
        // Its status, its accounts and their removal, for its page and the server's owner (protocol 20).
        var admin = ServerAdmin.Over(backends, platform.Admin, platform.Feeds, log);
        var kept = platform.KeptHistory?.Invoke(backends);
        // The server's own backup: its data and identity, never a sign-in, into the folder chosen for it.
        var backup = new ServerBackupService(layout.BackupPaths, protector, platform.BackupFolder(), new BackendBackupMessenger(messenger, backends.Accounts), platform.Version, log);
        var messaging = services.GetRequiredService<MessagingRouter>();
        var directory = services.GetRequiredService<DirectoryRouter>();
        var media = services.GetRequiredService<MediaRouter>();
        var typing = services.GetRequiredService<TypingRouter>();
        var incomingCards = services.GetRequiredService<IncomingCardRequester>();
        // Every account's routes: the first of each service and each added one.
        var accounts = backends.Accounts;
        accounts.LoadAsync().GetAwaiter().GetResult();
        messaging.Accounts = accounts; directory.Accounts = accounts; media.Accounts = accounts; typing.Accounts = accounts; incomingCards.Accounts = accounts;
        // The account ports as BackendServices registers them, made here rather than asked of the container; the adapters
        // hold no state of their own.
        var unavailable = backends.Unavailable;
        var messengerAccount = new MessengerAccount(messenger);
        IInstagramAccount instagramAccount = unavailable?.Instagram ?? new InstagramAccountLifecycle(instagram);
        IGoogleMessagesAccount googleAccount = unavailable?.Google ?? new GoogleMessagesAccountPort(google, services.GetRequiredService<GoogleMediaBackend>());
        IGoogleVoiceAccounts voiceAccounts = unavailable?.Voice ?? new GoogleVoiceAccountsPort(voice);
        // Nothing tells the server of a sign-in, so it follows the files the key is read from itself.
        var tokens = services.GetRequiredKeyedService<IAccessTokenStore>(BackendServices.ServerTokensKey);
        IServerIdentity identity = new MultipleAccountIdentity(ServerIdentityPort.Over(tokens, messenger, instagram, voice, followsFiles: true), accounts);
        var accountAdmin = new MultipleAccountAdmin(admin, accounts, messaging.Health);
        // Each provider's lifecycle lock in front of the ports the page and the clients sign in through, shared with the
        // start's restore and a removal (LockedAccounts).
        var locks = backends.LoginGate;
        var ports = new ProtocolServices(Backend: new MultipleAccountBackend(unavailable?.Backend ?? google, accounts, log),
            Contacts: directory, FrequentContacts: directory, Groups: directory, Search: new ProviderAccountSearch(accounts, google), ReadState: new PrivateReadingServerReadState(messaging),
            Settings: messaging, Snoozes: SharedChatSnoozes.Over(shared, platform.Snoozes), Deletion: messaging, GroupManagement: directory, Media: media,
            MessengerAccount: new LockedMessengerAccount(messengerAccount, () => locks(RestoreOnce.Messenger)),
            InstagramAccount: new LockedInstagramAccount(instagramAccount, () => locks(RestoreOnce.Instagram)),
            GoogleAccount: googleAccount, VoiceAccounts: voiceAccounts, Typing: new PrivateReadingServerTyping(typing), ComposerActivity: typing,
            Diagnostics: services.GetRequiredService<ServerDiagnosticsSource>(),
            HelperRestarts: LockRestarts(unavailable?.HelperRestarts ?? new ServerHelperRestarter(accounts, voice, log), locks, accounts),
            KeptHistory: new ProviderAccountKeptHistory(accounts, kept ?? new MessengerKeptHistory(() => messenger.SelfId is { } self ? MessengerKeptAccount.For(self) : null,
                messenger.KnownChat, log, platform.HelperCells), platform.HelperCells, log),
            MediaPreparer: media, IncomingCards: incomingCards, ClientState: services.GetRequiredService<ServerClientState>(),
            // A client's restore of a provider the server's own launch restore covers answers the server's.
            Restores: platform.Restores,
            GoogleSignedIn: backends.Keeper.SignedIn,
            // The server's own logs, by name, for the server's owner's copies (protocol 18): never a path from a client,
            // and nothing but the fixed-format logs.
            Logs: platform.Logs, Admin: accountAdmin,
            // Its status to every device, Back up now and its password to the server's owner (protocol 26).
            Backup: backup,
            RemoteSignIn: remoteSignIn.Messages, VoiceRemoteSignIn: remoteSignIn.Voice, MetaRemoteSignIn: remoteSignIn.Meta)
        { RequiredProtocol = () => accounts.RequiresAccountProtocol ? ProtocolVersion.MultipleAccounts : ProtocolVersion.Minimum };
        var core = new ServerCoreOptions(
            new ServerConversations(messaging, messaging, messaging, messaging, messaging, messaging, messaging, messaging, media, media, directory, typing),
            ports, feed, identity, shared,
            // Every conversation kept whole (protocol 24), sealed under the state key like the other stores.
            new MessageLink.Storage.HistoryDatabase(layout.History, protector),
            new ProtectedFileJournalStore(layout.Journal, protector),
            // The incoming unarchive is the server's, once for all its clients. Its watermarks are the server's own
            // state.db rows, which an older version's app kept on this root too: a run of either after the other then
            // never asks again for an arrival the other asked for.
            new ServerUnarchive(services.GetRequiredKeyedService<PrivateState>(BackendServices.ServerTokensKey)),
            // The scheduled sends are the server's too: kept as rows of the shared state, fired by this server with every
            // client closed.
            new ServerScheduled(Files: new MessageLink.Storage.ScheduledFileStore(layout.ScheduledFiles, protector)),
            // The conversation list's revisions (protocol 23) in its own protected state.db, so a phone's sync after a
            // restart is a delta, not the whole list again.
            services.GetRequiredService<IPrivateStateStore>(),
            layout.Uploads,
            // The originals of the clients' saved photos are the server's to keep: its own store, read through its own
            // media router.
            services.GetRequiredService<SavedPhotos>(),
            hermes,
            parts => new ServerStateBuilder(new ServerStatePorts(messaging, messaging, messaging, media, media, messaging, directory, directory, messengerAccount,
                instagramAccount, googleAccount, voiceAccounts, typing, parts.Identity,
                GoogleAbsent: unavailable?.GoogleAbsent == true, VoiceAbsent: unavailable?.VoiceAbsent == true, InstagramAbsent: unavailable?.Instagram is not null,
                UnarchivesChats: true, FiresScheduled: true,
                // Asked each time the state is built, of the Chrome itself, whether or not the sign-in in it is offered.
                ChromeOutOfDate: () => remoteSignIn.Messages?.BrowserOutOfDate == true || platform.BrowserOutOfDate?.Invoke() == true,
                AdditionalScopes: () => accounts.Added.Select(account => account.Scope.ToString()).ToArray(),
                Hermes: parts.Hermes, Repeats: parts.Repeats),
                AttachmentBatchRules.ItemLimit).Build,
            platform.Version, log)
        { CaughtUp = new BackendCaughtUp(accounts), Tailnet = tailnet };
        var host = ProtocolServer.Compose(core);
        var statePublisher = host.StatePublisher;
        accounts.Changed += () => statePublisher.Refresh();
        statePublisher.Attach(messengerAccount, instagramAccount, googleAccount, voiceAccounts);
        accountAdmin.Ended = host.Services.AccountEnded;
        // A Voice number's is forgotten by its own sign-out, which waits for it before the same number can be signed in
        // again and keeps what was scheduled after it began, so nobody tells AccountEnded of a number.
        voice.Forget = key =>
        {
            var began = host.Scheduled.Now;
            return () => host.ForgetAsync("voice", key, began);
        };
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
        var server = new ComposedServer(layout, services, host, gate, scopes, backup, shared, admin, core, platform, restores);
        // Each added Google Messages account's keeper starts as its account begins: in the start's restore, or as it is
        // added.
        backends.Accounts.StartGoogleKeeper = server.StartKeeper;
        step.Took("host");
        return server;
    }

    // The first Messenger and Instagram accounts' restarts wait for their provider's lock; each added one's takes its own
    // only when it is free (LockedHelperRestarter).
    internal static IHelperRestarter LockRestarts(IHelperRestarter restarter, Func<string, SemaphoreSlim> locks, ProviderAccounts accounts) =>
        new LockedHelperRestarter(restarter, scope => scope == ProviderScopes.Messenger ? (locks(RestoreOnce.Messenger), true) : scope == ProviderScopes.Instagram ? (locks(RestoreOnce.Instagram), true)
            : ConnectionScope.Parse(scope) is { Account: not null } added && accounts.Of(added) is { } account && (account.Messenger ?? (object?)account.Instagram) is not null ? (account.Lifecycle, false) : null);

    // Every account's feed, the first of each service and each added one (ProviderAccounts.Over), and Hermes' always.
    // Each Google Messages account's, when Google runs here, is held by Google's gate and runs once its own pairing is
    // saved, since let go it connects that pairing by itself; that gate sits within the others' own, so a skipped or held
    // restore can let the others go (GatedRealtimeFeed.OpenPassive). Google Voice's joins them where it runs: left out,
    // no Voice arrival reaches a client, a push or the whole history as it happens. The scopes are the services', in the
    // order the server has always named them.
    private static (GatedRealtimeFeed Gate, IRealtimeFeed Feed, IReadOnlyList<string> Scopes) Feed(ServerFeeds feeds, ProviderAccounts accounts,
        AccountRestores restores, GoogleVoiceBackend voice, MessageLink.App.Services.Hermes.HermesBackend hermes)
    {
        var connecting = feeds.Google ? GatedRealtimeFeed.Shut() : null;
        var list = new List<(string Scope, IRealtimeFeed Feed)>();
        if (feeds.Voice) list.Add((ProviderScopes.VoicePrefix, voice));
        list.Add((ProviderScopes.Hermes, hermes));
        var gate = new GatedRealtimeFeed(new CompositeRealtimeFeed(() => true, [.. list]), connecting);
        string[] scopes = [.. connecting is null ? [] : new[] { ProviderScopes.Google }, ProviderScopes.Messenger,
            .. feeds.Voice ? new[] { ProviderScopes.VoicePrefix } : [], ProviderScopes.Instagram, ProviderScopes.Hermes];
        return (gate, accounts.Over(gate, (account, own) => Hold(restores, gate, connecting, account, own)), scopes);
    }

    /// <summary>
    /// How the server holds one account's feed (ProviderAccounts.Over), whichever slot it is in: Messenger's by the
    /// providers' <paramref name="gate"/>; Instagram's by it too, and then until the start's restore has no step left for
    /// the account (<see cref="AccountRestores.Settled"/>), since its feed starts the inbox poll, which reads Instagram;
    /// Google Messages' by Google's own gate (<paramref name="connecting"/>, null where Google doesn't run here, and then
    /// not at all), once the account's own pairing is saved.
    /// </summary>
    internal static IRealtimeFeed? Hold(AccountRestores restores, GatedRealtimeFeed gate, GatedRealtimeFeed? connecting, ProviderAccounts.Account account,
        IRealtimeFeed own) => account switch
    {
        { Google: { } google } => connecting?.Holding(own, () => google.Files.SessionSaved),
        { Instagram: not null } => gate.Holding(own, () => restores.Settled(account)),
        _ => gate.Holding(own),
    };
}


/// <summary>
/// A composed server and its run cycle, the same on both servers: the start's restore paced by the ledger, the daily
/// backup beside it, Google's sign-in keepers and the stop's order after the doors. Its host supplies only what differs:
/// its doors (the PC's pipe, network door and tray, or the image's network and tailnet doors), its log and how long its
/// stop waits for a backup. Each restore step goes through the host's one slot for its account
/// (<see cref="RestoreOnce"/>), so the restore a client asks for is answered with the server's result or waits for it,
/// and never logs in a second time. Outcomes are logged as words and counts, never a name
/// (<see cref="AccountRestores"/>).
/// </summary>
internal sealed class ComposedServer(ServerLayout layout, ServiceProvider services, ProtocolServer host, GatedRealtimeFeed feed, IReadOnlyList<string> feedScopes,
    ServerBackupService backup, SharedStateStore shared, ServerAdmin admin, ServerCoreOptions core, ServerPlatform platform, AccountRestores accounts) : IDisposable
{
    private readonly Action<string> log = platform.Log;
    private Task backingUp = Task.CompletedTask;

    public ServerLayout Layout => layout;
    public ServiceProvider Services => services;
    public ProtocolServer Host => host;
    /// <summary>The server's own backup, whose schedule the run starts beside the host.</summary>
    public ServerBackupService Backup => backup;
    public SharedStateStore Shared => shared;
    public ServerAdmin Admin => admin;
    /// <summary>What the server was made from, for the harness.</summary>
    internal ServerCoreOptions Core => core;
    /// <summary>The providers' feeds, by scope.</summary>
    public IReadOnlyList<string> FeedScopes => feedScopes;
    public RestoreOnce Restores => platform.Restores;

    /// <summary>The first account's lifecycle lock for a provider word (<see cref="ProviderAccounts.FirstLifecycle"/>).</summary>
    public SemaphoreSlim LoginGate(string provider) => services.GetRequiredService<ProviderAccounts>().FirstLifecycle(provider);

    /// <summary>
    /// The ports an account signs in through on the server's page or a PC's sign-in window: its own Messenger or
    /// Instagram port, with its lifecycle lock held across the connect and the encryption after it
    /// (<see cref="RemoteSignInFinish"/>), as the start's restore, a helper restart and a removal hold it, so none of
    /// them runs in the middle of the sign-in. Any other account signs in on the host's own ports.
    /// </summary>
    public ProtocolServices SignInPorts(ProviderAccounts.Account account) => account switch
    {
        { Messenger: { } messenger } => host.Services with { MessengerAccount = new MessengerAccount(messenger), SignInLock = account.Lifecycle },
        { Instagram: { } instagram } => host.Services with { InstagramAccount = new InstagramAccountLifecycle(instagram), SignInLock = account.Lifecycle },
        _ => host.Services,
    };

    /// <summary>
    /// Begins the run beside the doors, once they are open, so a client sees the state change as the restore goes: the
    /// daily backup when <paramref name="backups"/> (its first look minutes after the start, at below-normal priority),
    /// and the start's restore when <paramref name="restore"/>, paced by this root's ledger
    /// (<see cref="PacedRestoreAsync"/>). Nothing begins once the stop has, and a restore that will not run answers a
    /// client waiting on it. Ends when the restore does; the host's stop waits for it within its bound.
    /// </summary>
    /// <param name="previousExit">The run marker's word for how the last run ended (<c>clean</c>, <c>unclean</c>,
    /// ...).</param>
    public Task StartRunAsync(bool restore, bool backups, string previousExit, CancellationToken stop)
    {
        if (stop.IsCancellationRequested) restore = backups = false;
        if (backups) backingUp = Task.Run(() => backup.RunScheduleAsync(stop));
        if (!restore)
        {
            EndRestores();
            return Task.CompletedTask;
        }
        // This root's own (<root>/Server/restores.protected), sealed like the server's other files.
        return PacedRestoreAsync(RestoreLedger.For(layout.Root, platform.Protector, TimeProvider.System, log), previousExit, stop);
    }

    /// <summary>
    /// The start's restore, held as long as <paramref name="ledger"/> says: each restore logs Messenger and Instagram in
    /// again, and a server that keeps crashing (Docker restarts a container within seconds) or a PC that signs in and out
    /// must never log them in faster than that. While it is held, a client asking for the restore is answered skipped
    /// rather than left waiting or let past the pacing, and every feed but Google's goes, so Hermes and an account a
    /// client connects are heard; the restore follows when the wait is over, if the server is still running. Only a
    /// restore that would log Messenger or Instagram in is counted against the hour; any start still pays the unclean
    /// back-off. A ledger that cannot be read or written means no restore this run: not knowing is not permission.
    /// </summary>
    internal async Task PacedRestoreAsync(IRestoreLedger ledger, string previousExit, CancellationToken stop)
    {
        var counted = RestoresAccounts;
        RestoreLedger.Decision decision;
        try { decision = await ledger.StartAsync(previousExit, counted).ConfigureAwait(false); }
        catch (Exception failure)
        {
            log($"server restore skipped reason=paced error={failure.GetType().Name}");
            Pass();
            return;
        }
        // A count that cannot be written (a full disk, a read-only folder) is no limit at all: the next start would find
        // the cap and the back-off gone. The server still serves, and a person can sign in or reconnect from a client.
        if (!decision.Saved)
        {
            log("server restore skipped reason=ledger_not_saved");
            Pass();
            return;
        }
        if (decision.Wait > TimeSpan.Zero)
        {
            log($"server restore held reason=paced wait_s={(long)Math.Ceiling(decision.Wait.TotalSeconds)} unclean={decision.Unclean} recent={decision.Recent}");
            Pass(held: true);
            try { await Task.Delay(decision.Wait, stop).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                LogStopped();
                return;
            }
        }
        if (!counted) log("server restore counted=no reason=no_meta_account");
        else if (!await ledger.RecordAsync().ConfigureAwait(false))
        {
            log("server restore skipped reason=ledger_not_saved");
            Pass();
            return;
        }
        try { await RestoreAsync(stop, platform.Feeds.Google ? () => StartKeeper(stop) : null, platform.Feeds.Voice).ConfigureAwait(false); }
        // A stop is not a failed start: logged as the restore's outcome.
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { LogStopped(); }
    }

    // No restore now (skipped, or held for the ledger's wait): a client waiting on it is answered skipped, and every feed
    // but Google's own goes. The restore lets Google's go after a wait. Skipped, nothing will reconnect a saved account,
    // which then says it stopped; held, it still says reconnecting, since the restore follows.
    private void Pass(bool held = false)
    {
        EndRestores(held);
        feed.OpenPassive();
    }

    private void LogStopped()
    {
        foreach (var provider in Restoring) log($"server restore provider={provider} outcome=stopped");
    }

    /// <summary>The providers the start's restore reaches, by the words its log names them with: Messenger and
    /// Instagram, and Google Messages and Google Voice where they run here.</summary>
    public IReadOnlyList<string> Restoring =>
        [RestoreOnce.Messenger, RestoreOnce.Instagram, .. platform.Feeds.Google ? new[] { RestoreOnce.Google } : [], .. platform.Feeds.Voice ? new[] { VoiceProvider } : []];

    /// <summary>The server's restore will not run, or has ended: a client waiting on it is answered skipped rather than
    /// left waiting, no account's feed waits on a step of it, and a saved account it would have reconnected says it
    /// stopped.</summary>
    public void EndRestores() => EndRestores(held: false);

    // Held for the ledger's wait, the restore still runs, so the accounts it reconnects still expect it.
    private void EndRestores(bool held)
    {
        platform.Restores.End();
        accounts.End(held);
    }

    /// <summary>
    /// Whether the start's restore would log a Messenger or Instagram account in: one is saved here. The restore ledger
    /// counts only those (<see cref="RestoreLedger.StartAsync"/>); a start that restores only Google, or nothing, does
    /// not spend the hour.
    /// </summary>
    public bool RestoresAccounts => services.GetRequiredService<ProviderAccounts>().Live.Any(a => a.Messenger?.SessionSaved == true || a.Instagram?.HasSavedSession == true);

    /// <summary>
    /// The start's restore, the same on both servers (<see cref="AccountRestores.RestoreAsync(CancellationToken, Func{IStartupSignIn}?, Func{Task}, Action)"/>):
    /// every account's saved session, added ones first, then Google's sign-in keeper (<paramref name="startKeeper"/>,
    /// null where Google Messages doesn't run here), then the first accounts with Google Voice's beside them where
    /// <paramref name="voice"/>, then the feed. Instagram's is its own restore, unchanged: at most three tries, none after
    /// an answer only the user can change. However it ends, a client waiting on it is answered.
    /// </summary>
    public async Task RestoreAsync(CancellationToken stop, Func<IStartupSignIn>? startKeeper, bool voice)
    {
        try { await accounts.RestoreAsync(stop, startKeeper, voice ? () => RestoreVoiceAsync(stop) : () => Task.CompletedTask, feed.Open).ConfigureAwait(false); }
        finally { EndRestores(); }
    }

    /// <summary>The word Google Voice's restore is logged with.</summary>
    public const string VoiceProvider = "gvoice";

    // Google Voice's saved accounts, each through its own helper, a stale sign-in first renewed from its own browser
    // profile.
    private Task RestoreVoiceAsync(CancellationToken stop) =>
        accounts.StepAsync(VoiceProvider, stop, async () => $"failed={(await platform.Restores.RunAsync(RestoreOnce.Voice, () => services.GetRequiredService<GoogleVoiceAccounts>().RestoreAsync(stop)).ConfigureAwait(false)).Count}");

    // Google's sign-in renewal for the first account: the keeper (age timer, early renewal, the checks after two hours,
    // the refusal-driven refresh) with the server as its host. Started once, by the start's restore, so a server that
    // doesn't restore opens no browser and makes no request. A renewal's end tells every client to re-read Google
    // Messages, in the host's own event order (ServerSignInHost.ResumeSync).
    private IStartupSignIn StartKeeper(CancellationToken stop)
    {
        var signIn = new ServerSignInHost(platform.Keepers.PostFirst, services.GetRequiredService<ServerClientState>(), ConnectGoogleAsync, stop, log,
            () => host.EventLog.Append(new RealtimeEvent(RealtimeKind.ResyncRequired, Scope: ProviderScopes.Google)));
        services.GetRequiredService<GoogleSignInKeeper>().Start(signIn);
        log("server sign-in keeper started");
        platform.Keepers.FirstStarted(services.GetRequiredService<GoogleMessagesBackend>(), stop);
        return signIn;
    }

    // What the window's Connect command does for Google Messages: find the saved pairing and list its accounts. On the
    // keeper's thread, as the window's is on its own.
    private async Task ConnectGoogleAsync(CancellationToken stop)
    {
        var backend = services.GetRequiredService<IChatBackend>();
        await backend.DiscoverAsync(stop);
        await backend.GetAccountsAsync(stop);
    }

    /// <summary>
    /// An added Google Messages account's keeper, started as its account begins (ProviderAccounts.BeginAccount): its
    /// renewal reconnects that account alone, and its end tells every client to re-read that account.
    /// </summary>
    internal void StartKeeper(ProviderAccounts.Account account, CancellationToken stop)
    {
        var signIn = new ServerSignInHost(platform.Keepers.PostAdded, services.GetRequiredService<ServerClientState>(),
            async ct => { await account.Google!.DiscoverAsync(ct); }, stop, log,
            () => host.EventLog.Append(new RealtimeEvent(RealtimeKind.ResyncRequired, Scope: account.Scope.ToString())));
        platform.Keepers.AddedStarting(account, stop);
        account.Keeper!.Start(signIn);
        signIn.EndStartupLoad();
    }

    /// <summary>
    /// The end of a run, after the host has stopped its restore and closed its doors, in one order on both servers: a
    /// backup being written stops and leaves no file behind (its temporary is removed): the run waits up to
    /// <paramref name="scheduleWait"/> for the schedule to end, then up to <paramref name="slotWait"/> for a backup
    /// still holding the slot (one started by hand: Back up now, Check latest); then what runs beside the keepers
    /// closes (the image's Chrome, gently, so its cookies are on disk); then the providers close within
    /// <paramref name="budget"/> (BackendShutdown: a send already on the wire gets its own bound, and is never resent),
    /// and the server is disposed. False when a backup was still running when the wait ended: a restore or a reset
    /// applied after this run must not run beside it.
    /// </summary>
    public async Task<bool> StopAsync(ShutdownBudget budget, TimeSpan scheduleWait, TimeSpan slotWait)
    {
        backup.Stop();
        try { await backingUp.WaitAsync(scheduleWait).ConfigureAwait(false); }
        catch (Exception) { }
        var idle = await backup.IdleAsync(slotWait).ConfigureAwait(false);
        if (!idle) log("server stop backup_still_running");
        await platform.Keepers.StopAsync().ConfigureAwait(false);
        try
        {
            host.StopPublishing();
            await BackendShutdown.StopAsync(services, budget).ConfigureAwait(false);
        }
        catch (Exception failure) { log($"server stop error={failure.GetType().Name}"); }
        try { Dispose(); } catch (Exception) { }
        return idle;
    }

    public void Dispose()
    {
        host.Dispose();
        services.Dispose();
        platform.Keepers.Dispose();
    }
}
