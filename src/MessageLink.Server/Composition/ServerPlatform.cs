using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// What a platform gives the <see cref="ServerComposition"/>: only what differs between the PC's server and the Linux
/// image. Everything else (the stores, the backends, the server and its backup, each account's restore step) is the
/// composition's own.
/// </summary>
/// <param name="Protector">What seals the stores: DPAPI on Windows, the key file's on Linux.</param>
/// <param name="Photos">Google Voice's photo re-encoder.</param>
/// <param name="GoogleBrowser">The browser Google's sign-in renewal runs in, or one that says it cannot.</param>
/// <param name="Keepers">Where Google's sign-in keepers run, and what runs beside them.</param>
/// <param name="HelperCells">What opens the cells Messenger's helper seals in its kept history.</param>
/// <param name="Admin">What the server says of itself on its page, and where Messenger's device goes when that account
/// is removed (<see cref="ServerAdmin"/>).</param>
/// <param name="Feeds">Which providers' feeds beyond Messenger's, Instagram's and Hermes' the server runs.</param>
/// <param name="Restores">The restore slots, from the start (a client's restore of a provider waits for the
/// server's).</param>
/// <param name="Snoozes">The files a server's snoozes were kept in before the shared state, taken in once.</param>
/// <param name="Logs">The server's own logs, by name, for the page.</param>
/// <param name="Version">The program's version, as clients and the page see it.</param>
/// <param name="BackupFolder">Where the server's backup goes, or null for none chosen: asked just before the backup is
/// made.</param>
/// <param name="Log">Where the composition's words go.</param>
internal sealed record ServerPlatform(IStateProtector Protector, IPhotoReencoder Photos, IGoogleBrowser GoogleBrowser, IServerKeepers Keepers, IHelperCellUnprotector HelperCells,
    ServerAdminHost Admin, ServerFeeds Feeds, RestoreOnce Restores, IChatSnoozeFiles Snoozes, IServerLogs Logs, string Version, Func<string?> BackupFolder,
    Action<string> Log)
{
    /// <summary>The still for a video that came without one; none (Linux) leaves its play button, as the backends
    /// allow.</summary>
    public IVideoFrameExtractor? VideoFrames { get; init; }

    // What only the Linux image has. Null on Windows.

    /// <summary>The ports served in place of the providers this host does not run
    /// (<see cref="ServerUnavailablePorts"/>).</summary>
    public Func<ServerBackends, ServerUnavailablePorts>? Unavailable { get; init; }
    /// <summary>Sign-in in the server's own browser, shown on its page.</summary>
    public Func<ServerBackends, RemoteSignIns>? RemoteSignIn { get; init; }
    /// <summary>Messenger's kept history in the helper's own store; null lets the server search its default
    /// one.</summary>
    public Func<ServerBackends, IKeptHistorySearch>? KeptHistory { get; init; }
    /// <summary>How old the server's own Chrome is (protocol 14).</summary>
    public Func<bool>? BrowserOutOfDate { get; init; }
}

/// <summary>
/// What a platform gives Google's sign-in keepers, which the composed server starts (the first account's with the
/// start's restore, each added one's as its account begins): the thread each keeper's decisions run on, as the window's
/// interface thread is the app's, and what the platform runs beside them. The PC's server runs every keeper on the
/// shell's STA thread, where the renewal's WebView2 lives, and nothing beside them; the Linux image runs the first
/// account's and the added accounts' each on a thread of its own, and its own Chrome beside them when it has one.
/// Disposed with the composed server.
/// </summary>
internal interface IServerKeepers : IDisposable
{
    /// <summary>Queues a decision of the first Google Messages account's keeper; false when its thread is
    /// closing.</summary>
    bool PostFirst(Action work);

    /// <summary>Queues a decision of an added account's keeper; false when its thread is closing.</summary>
    bool PostAdded(Action work);

    /// <summary>The first Google Messages account's keeper has started.</summary>
    void FirstStarted(GoogleMessagesBackend account, CancellationToken stop);

    /// <summary>An added Google Messages account's keeper is about to start.</summary>
    void AddedStarting(ProviderAccounts.Account account, CancellationToken stop);

    /// <summary>Closes what runs beside the keepers, before the providers close; bounded.</summary>
    Task StopAsync();
}

/// <summary>Which providers' feeds a server runs besides Messenger's, Instagram's and Hermes': Google Messages' (held
/// by its own gate) and Google Voice's.</summary>
internal sealed record ServerFeeds(bool Google, bool Voice)
{
    public static ServerFeeds All { get; } = new(true, true);
    public static ServerFeeds MetaOnly { get; } = new(false, false);

    /// <summary>Whether an account kind runs on this server: Messenger and Instagram always.</summary>
    public bool Runs(AccountKind kind) => kind.Service switch { RestoreOnce.Google => Google, RestoreOnce.Voice => Voice, _ => true };
}

/// <summary>The server's own browser sign-ins: Google Messages, Google Voice and Messenger or Instagram, all through
/// one window.</summary>
internal sealed record RemoteSignIns(IRemoteSignInHost? Messages, IRemoteSignInHost? Voice, IRemoteCookieSignInHost? Meta);

/// <summary>The composed backends, handed to the platform's parts that need them (its administration and the Linux
/// image's ports).</summary>
internal sealed class ServerBackends(ServiceProvider services, ServerPlatform platform)
{
    private GoogleMessagesAccountPort? googleAccount;
    private GoogleVoiceAccountsPort? voicePort;

    public ServiceProvider Services => services;
    public IStateProtector Protector => platform.Protector;
    public string Version => platform.Version;
    public GoogleMessagesBackend Google { get; } = services.GetRequiredService<GoogleMessagesBackend>();
    public MessengerBackend Messenger { get; } = services.GetRequiredService<MessengerBackend>();
    public InstagramBackend Instagram { get; } = services.GetRequiredService<InstagramBackend>();
    public GoogleVoiceAccounts Voice { get; } = services.GetRequiredService<GoogleVoiceAccounts>();
    public GoogleSignInKeeper Keeper { get; } = services.GetRequiredService<GoogleSignInKeeper>();
    public ProviderAccounts Accounts { get; } = services.GetRequiredService<ProviderAccounts>();
    /// <summary>Google Messages as an account port over the backend, one for the whole host.</summary>
    public GoogleMessagesAccountPort GoogleAccount => googleAccount ??= new(Google, services.GetRequiredService<GoogleMediaBackend>());
    /// <summary>Google Voice's accounts as a port, one for the whole host.</summary>
    public IGoogleVoiceAccounts VoicePort => voicePort ??= new(Voice);
    /// <summary>Each account's health by its scope, as the server's state says it (MessagingRouter).</summary>
    public Func<string, AccountHealth> Health => scope => services.GetRequiredService<MessagingRouter>().Health(scope);
    /// <summary>Each kind's first account's lifecycle lock (<see cref="ProviderAccounts.FirstLifecycle"/>).</summary>
    public Func<string, SemaphoreSlim> LoginGate => Accounts.FirstLifecycle;
    /// <summary>The ports in place of the providers this host does not run, once made; null where it runs them
    /// all.</summary>
    public ServerUnavailablePorts? Unavailable { get; internal set; }
}
