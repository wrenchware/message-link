using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Messenger;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Storage;

namespace MessageLink.App;

/// <summary>
/// What the windows and their views draw from: the parts of this run's container (<see cref="App.Ports"/>), and the window a view's element is in.
/// </summary>
/// <remarks>
/// <para>Each part is asked of the container when it is read, never kept, so a native probe that swaps the container (<see cref="App"/>'s synthetic services)
/// is read from at once. A required part throws as the container does where it is not registered; a nullable one is null in a run without it: the sample,
/// which has no server, and the probes' synthetic services, which register only what they exercise. After shutdown has disposed the container
/// (<see cref="ServicesEnded"/>) a required part throws, which is why the window handlers that still run as the windows close look first.</para>
/// <para>What the application itself does (its lifecycle, its own server, the Store's updates) stays on <see cref="App"/>.</para>
/// </remarks>
internal sealed class WindowPorts(Func<ServiceProvider?> container, Func<MainWindow?> main)
{
    private ServiceProvider? Container => container();
    private ServiceProvider Services => container()!;

    /// <summary>True once shutdown has disposed the container: window handlers that still run as the windows close, a Windows restart's especially, must not reach for a part.</summary>
    public bool ServicesEnded => Container is null;

    public MainWindow? Main => main();

    // ---- The window an element is in ----

    private ConversationWindows? OpenConversations => Container?.GetService<ConversationWindows>();

    // Media and saved files belong to the window the message was clicked in.
    public Task OpenMediaAsync(MessageAttachment attachment, XamlRoot? root, Views.PhotoOpenOrigin? openFrom = null) =>
        OpenConversations?.Find(root) is { } conversation ? conversation.OpenMediaAsync(attachment, openFrom)
            : Main?.OpenMediaAsync(attachment, openFrom) ?? Task.CompletedTask;

    // A photo picked in the shared-photos gallery, which stays open underneath the viewer.
    public Task OpenMediaFromGalleryAsync(Views.PhotoGallerySelection selection, XamlRoot? root, Views.PhotoOpenOrigin? openFrom) =>
        OpenConversations?.Find(root) is { } conversation ? conversation.OpenMediaFromGalleryAsync(selection, openFrom)
            : Main?.OpenMediaFromGalleryAsync(selection, openFrom) ?? Task.CompletedTask;

    // Photos staged in a composer, shown before they are sent, in the window whose composer holds them.
    public Task OpenStagedPhotosAsync(Views.PhotoGallerySelection selection, XamlRoot? root, Views.PhotoOpenOrigin? openFrom, Action returned) =>
        OpenConversations?.Find(root) is { } conversation ? conversation.OpenStagedPhotosAsync(selection, openFrom, returned)
            : Main?.OpenStagedPhotosAsync(selection, openFrom, returned) ?? Task.CompletedTask;

    public AttachmentTransfers AttachmentsFor(XamlRoot? root) => OpenConversations?.Find(root)?.Transfers ?? Attachments;

    public AttachmentTransfers CreateMediaTransfers(Window owner)
    {
        var provider = Services;
        var transfers = new AttachmentTransfers(AttachmentBackend, provider.GetRequiredService<IAccessTokenStore>(),
            provider.GetRequiredService<Outbox>(), provider.GetRequiredService<IMessageSender>(), provider.GetService<DraftOwners>());
        transfers.Initialize(owner);
        return transfers;
    }

    // ---- Conversations, messages and their media ----

    public IMediaReader MediaReader => Services.GetRequiredService<IMediaReader>();
    public LocalAvatarStore Avatars => Services.GetRequiredService<LocalAvatarStore>();
    public ProviderAvatarReader ProviderAvatars => Services.GetRequiredService<ProviderAvatarReader>();
    public IGifCatalog GifCatalog => Services.GetRequiredService<IGifCatalog>();
    public IAttachmentBackend AttachmentBackend => Services.GetRequiredService<IAttachmentBackend>();
    public AttachmentTransfers Attachments => Services.GetRequiredService<AttachmentTransfers>();
    public IReadStateWriter ReadStateWriter => Services.GetRequiredService<IReadStateWriter>();
    public Outbox Outbox => Services.GetRequiredService<Outbox>();
    public InterruptedSends InterruptedSends => Services.GetRequiredService<InterruptedSends>();
    public MessageActionsViewModel MessageActions => Services.GetRequiredService<MessageActionsViewModel>();
    public ITypingService Typing => Services.GetRequiredService<ITypingService>();
    public IChatReader ChatReader => Services.GetRequiredService<IChatReader>();
    public IChatBackend Backend => Services.GetRequiredService<IChatBackend>();
    // For a view that only adds to what it shows when a particular backend is present. The history probe's generated
    // services register none, and a required lookup there would throw from ConversationView's constructor.
    public IChatBackend? RegisteredBackend => Container?.GetService<IChatBackend>();
    public MergedConversations Merges => Services.GetRequiredService<MergedConversations>();
    public LabelStore Labels => Services.GetRequiredService<LabelStore>();
    public PrivateState State => Services.GetRequiredService<PrivateState>();
    // What Settings > Troubleshooting's Google reset clears (MainWindow.GoogleReset).
    public ConversationCache ConversationCache => Services.GetRequiredService<ConversationCache>();
    // The thread copies a server's client draws its conversations from; none for the sample conversations.
    public MessageLink.Core.Services.IThreadCopies? ThreadCopies => Services.GetService<MessageLink.Core.Services.IThreadCopies>();
    public SavedMessages SavedMessages => Services.GetRequiredService<SavedMessages>();
    // Saved messages' kept photos (SavedPhotos); absent in the native probes' synthetic services.
    public SavedPhotos? SavedPhotos => Container?.GetService<SavedPhotos>();
    public ISearchBackend SearchBackend => Services.GetRequiredService<ISearchBackend>();
    public ISearchScopeInfo? SearchScope => Container?.GetService<ISearchBackend>() as ISearchScopeInfo;
    public LocalSearchCatalog SearchCatalog => Services.GetRequiredService<LocalSearchCatalog>();
    // Absent in the native probes' synthetic services.
    public IKeptHistorySearch? KeptHistory => Container?.GetService<IKeptHistorySearch>();
    public IContactBackend ContactBackend => Services.GetRequiredService<IContactBackend>();
    public IGroupBackend GroupBackend => Services.GetRequiredService<IGroupBackend>();
    public IGroupManagement GroupManagement => Services.GetRequiredService<IGroupManagement>();
    public IChatSettingsBackend ChatSettingsBackend => Services.GetRequiredService<IChatSettingsBackend>();
    public IChatDeletion ChatDeletion => Services.GetRequiredService<IChatDeletion>();
    public ILocalChatPreferences LocalChatPreferences => Services.GetRequiredService<ILocalChatPreferences>();
    public IChatSnoozes ChatSnoozes => Services.GetRequiredService<IChatSnoozes>();
    public ILocalContactNames ContactNames => Services.GetRequiredService<ILocalContactNames>();
    // Add to contacts through the phone (protocol 29).
    public PhoneContacts PhoneContacts => Services.GetRequiredService<PhoneContacts>();

    // Search is about to be used: Messenger's kept history starts its first read, and Google's archive stops pacing its
    // warm-up so the whole of it is searchable in seconds rather than minutes.
    public void WarmSearchArchives()
    {
        KeptHistory?.Warm();
        Container?.GetService<IGoogleMessagesAccount>()?.WarmArchive();
    }

    // Which signed-in profile the local stores are keyed by. Null when nothing is signed in, in which case there is
    // nowhere to keep a name.
    public Task<string?> ProfileAsync(CancellationToken cancellationToken = default) =>
        NotificationIdentity.ProfileAsync(Services.GetRequiredService<IAccessTokenStore>(), cancellationToken);

    // Best effort, like the typing it paces: the sample and the native probes' synthetic services have no server and note nothing. The server
    // is told through the client port (throttled, never awaited), and the shared composer clock that this window's own synchronization reads
    // is noted here for every edit: its 0.9 s window is shorter than the port's throttle.
    public void NoteComposerActivity(string? chatId)
    {
        if (Container is not { } provider || provider.GetService<ProtocolSeams>() is not { } seams) return;
        provider.GetService<ComposerActivity>()?.Note(chatId);
        seams.ComposerActivity.NoteComposerActivity(chatId);
    }

    // ---- Notifications and reminders ----

    public NotificationObserver NotificationObserver => Services.GetRequiredService<NotificationObserver>();
    public NotificationActionRouter NotificationActions => Services.GetRequiredService<NotificationActionRouter>();
    public NotificationSnoozeService SnoozeService => Services.GetRequiredService<NotificationSnoozeService>();
    public ProtectedNotificationStore NotificationRecords => Services.GetRequiredService<ProtectedNotificationStore>();
    public WindowsNotifications Toasts => Services.GetRequiredService<WindowsNotifications>();
    public JumpListIcons? JumpListIcons => Container?.GetService<JumpListIcons>();
    public ScheduledSends? ScheduledSends => Container?.GetService<ScheduledSends>();
    public MessageReminders? MessageReminders => Container?.GetService<MessageReminders>();
    public ScheduledHeldNotices? ScheduledHeldNotices => Container?.GetService<ScheduledHeldNotices>();

    // ---- Private reading ----

    // Null in a server without it (the native probes' synthetic services), where every read is sent as before.
    public PrivateReading? PrivateReading => Container?.GetService<PrivateReading>();

    // The writer for a read the user asks for by name (the conversation menu's Send read receipt): it tells the service
    // whatever private reading says. The plain writer where there is no gate.
    public IReadStateWriter ExplicitReadStateWriter => Container?.GetService<PrivateReadingGate>()?.Explicit ?? ReadStateWriter;

    // ---- The accounts ----

    // The Google Messages account: sign-in state, pairing, SIMs, default SMS app, reset. Null in the
    // native probes' synthetic services, where no Google backend is registered.
    public IGoogleMessagesAccount? GoogleAccount => Container?.GetService<IGoogleMessagesAccount>();
    public IReadOnlyList<ChatSummary> KnownGoogleConversations => Services.GetRequiredService<IGoogleMessagesAccount>().KnownConversations;
    public IGoogleVoiceAccounts VoiceAccounts => Services.GetRequiredService<IGoogleVoiceAccounts>();
    public IMessengerAccount MessengerAccount => Services.GetRequiredService<IMessengerAccount>();
    public IInstagramAccount InstagramLifecycle => Services.GetRequiredService<IInstagramAccount>();
    // Hermes (protocol 31): its account, and whether the server runs it at all: a server says so by sending its state, and the sample always shows it.
    public IHermesAccount Hermes => Services.GetRequiredService<IHermesAccount>();
    public bool HermesRuns => Container?.GetService<ProtocolSeams>() is not { } seams || seams.State.Current?.Hermes is not null;
    public IProviderConnectionState ProviderConnections => Services.GetRequiredService<ClientPorts>().Connections;
    // The connection state for a view that may run on a probe's services, which register no port set; null there.
    public IProviderConnectionState? ProviderConnectionsIfAny => Container?.GetService<ClientPorts>()?.Connections;
    // Where the startup indicator and Connection health hear each network connect and fail (ConnectionHealthFeed); the one instance for the run.
    public ConnectionHealth ConnectionHealth { get; } = new();
    // What the server's helpers have handed out as this window heard it, which every picture tile reads; the one instance for the run (App.IncomingPhotos).
    public MediaNews MediaNews { get; } = new();

    // Whether Google Messages is paired, from the server's identity (its pushed state). The sample's says no; a synthetic probe, which has none, is not paired.
    public bool GooglePaired => ServerIdentity is { } identity && identity.GooglePaired;
    public IServerIdentity? ServerIdentity => Container?.GetService<IServerIdentity>();

    // A Google sign-in finished or a Voice account came or went: the server's identity is read again now.
    public async Task RefreshIdentityAsync()
    {
        if (ServerIdentity is { } identity) await identity.RefreshAsync();
    }

    // Heard when the identity this window draws with changed (a pairing, a sign-in, a first state that differs from the memory it started
    // from), from any thread. The window's own in-process port raises nothing: it refreshes itself.
    public event EventHandler? IdentityChanged
    {
        add { if (ServerIdentity is { } identity) identity.Changed += value; }
        remove { if (ServerIdentity is { } identity) identity.Changed -= value; }
    }

    // Provider aliases are not account identities: Messenger and Google both reuse their alias after sign-out. The server resolves
    // the current owner of each (ServerIdentityPort) before any saved content from that alias is exposed.
    public async Task<IReadOnlyDictionary<string, string>> SavedMessageAccountsAsync()
    {
        var scopes = new Dictionary<string, string>(StringComparer.Ordinal);
        // Synthetic layout probes register only the services they exercise.
        if (Container?.GetService<SavedMessages>() is null || ServerIdentity is not { } identity) return scopes;
        foreach (var scope in (await identity.ReadAsync()).SavedScopes) scopes[scope.AccountId] = scope.Scope;
        return scopes;
    }

    public async Task<string?> SavedMessageScopeAsync(ChatSummary source)
    {
        var accounts = await SavedMessageAccountsAsync();
        if (!accounts.TryGetValue(source.AccountId, out var scope)) return null;
        // A visible row can outlive an account switch. Messenger source rows name their own
        // signed-in participant; do not assign a stale row to the newly signed-in account.
        if (source.AccountId == MessengerModels.Account &&
            source.Participants.FirstOrDefault(p => p.IsSelf == true) is { } self &&
            scope != "messenger:" + NotificationIdentity.Hash(self.Id)) return null;
        return scope;
    }

    public async Task<bool> IsSavedMessageAccountCurrentAsync(SavedMessage saved) =>
        (await SavedMessageAccountsAsync()).TryGetValue(saved.Chat.AccountId, out var scope) && scope == saved.Scope;

    // ---- The server ----

    /// <summary>The connection to the server and what it says; null in the sample and the native probes' synthetic services.</summary>
    public ProtocolSeams? Seams => Container?.GetService<ProtocolSeams>();
    /// <summary>This run's state protector.</summary>
    public IStateProtector? Protector => Container?.GetService<IStateProtector>();
    // The server's fixed limits when this window is its client; null in the sample (MainWindow.ServerServices).
    public MessageLink.Protocol.ServerLimits? ServerLimits => Seams?.State.Limits;
    public MessageLink.Protocol.ConversationExportReader? ExportReader => Seams is { } seams ? new(seams.Client) : null;
    // The server's repeats, which only a client of a server has (ClientPortRegistrations.AddClient); offered where its limits say it keeps them
    // (RepeatServerLink.Offers).
    public RepeatServerLink? RepeatRows => Container?.GetService<RepeatServerLink>();
    // Another device's changes to the shared rows, for the window's list to follow: a client of a server only (ClientPortRegistrations.AddClient), null for the
    // sample conversations.
    public SharedListChanges? SharedListChanges => Container?.GetService<SharedListChanges>();
    // Connection health's Restart, asked of the server. Null in the sample and in the native probes' synthetic services, which have no helpers.
    public IHelperRestarter? HelperRestarter => Seams?.HelperRestarter;
    // The server's half of /top, /diag, the memory line and Connection health. Absent in the native probes' synthetic services.
    public ServerDiagnosticsReader? DiagnosticsReader => Container?.GetService<ServerDiagnosticsReader>();
    // A reaction, an edit or an unsend still waiting for its answer, whose answer goes with the connection (MainWindow.ReadLeaveFacts).
    public bool MutationsInFlight => (Seams?.Client.MutationsInFlight ?? 0) > 0;

    // What a launch that decides from the ports waits for before it does: the first state from the server, which tells it what is signed in and saved. Bounded, and
    // never for the sample, which has no server. The window has drawn by now; nothing here is the reveal.
    public async Task ServerReadyAsync()
    {
        if (Seams?.Link is not { } link || link.Ready.IsCompleted) return;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var ready = true;
        try { await link.Ready.WaitAsync(TimeSpan.FromSeconds(8)); }
        catch (TimeoutException) { ready = false; }
        AppLog.Write($"launch step=host_ready ms={clock.ElapsedMilliseconds} outcome={(link.Failure is { } failure ? "failed reason=" + failure.Word() : ready ? "ready" : "timeout")}");
    }

    // ---- Storage ----

    // What Settings > Troubleshooting > Storage compacts beside the media cache: the same instance everything else writes through, so a compact runs
    // inside the store's own gate and a write made meanwhile waits for it. Null in a probe server that did not build it, which then compacts nothing. The
    // protected state is the replica of the server's shared state (ReplicatedStateStore), or the sample's own state.db; either compacts.
    public ICompactableStore? LocalStateStore => Container?.GetService<IPrivateStateStore>() as ICompactableStore;
    public MediaDiskCache MediaCache => Services.GetRequiredService<MediaDiskCache>();
    // The video stills a client of a server made (Server\video-stills.db), which Clear pictures empties with the media cache: this run's own cache when it makes them,
    // else a file left by a run that did, or none.
    public MediaDiskCache? VideoStillsCache => Seams?.StillsCache
        ?? ClientVideoStills.LeftForClearing(Services.GetRequiredService<IStateProtector>());
}
