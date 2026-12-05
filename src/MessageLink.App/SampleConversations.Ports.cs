using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App;

// The sample's composition (HostingMode.Sample): the port set a client of a server fills from its ProtocolSeams, filled here instead and registered by
// the same routine (ClientPortRegistrations.AddPorts), and the client composed over it by the same routine as well (AddClient), over this run's state.db.
// No provider, router or helper is registered, so nothing in the sample can reach a service or start a helper. The invented
// conversations are the Fixture's; every other port says what a server with nothing signed in would: no account,
// nothing connected, nothing found, and an action refused. No WinUI types, so the contract harness builds this composition (SampleCompositionChecks).
internal static partial class SampleConversations
{
    // Said where an account would be signed in: Settings' sign-ins have nothing behind them here.
    public const string NoSignIn = "Sample conversations can't sign in to an account.";

    // The sample's port set: every member a server's proxies fill, so one left out fails to build. Configure adds the Fixture's own over the decorators.
    internal static ClientPorts Ports()
    {
        var messaging = new SampleMessaging(Backend);
        var media = new SampleMedia(Backend);
        var contacts = new PreviewContacts(Backend);
        return new ClientPorts
        {
            // The Fixture's own sends and reactions, as the shell navigation probe counts them; every other change to a conversation is refused.
            Sender = Backend, Actions = Backend,
            Mutations = messaging, ChatSettings = messaging, Deletion = messaging, Peek = messaging, Connections = messaging,
            // Below the decorators: the Fixture's rows, no history window, and no read or typing told to anyone.
            Reader = messaging, ReadState = messaging, HistoryWindows = messaging, Typing = messaging,
            Events = new SampleSeams.NoEvents(), ArchiveSearch = new SampleSeams.NoArchive(), KeptHistory = new SampleSeams.NoKeptHistory(),
            // For this run only: the sample's folder goes with it.
            Snoozes = new SampleSeams.HeldSnoozes(),
            Contacts = contacts, Groups = contacts, GroupManagement = contacts,
            MediaReader = media, Attachments = media, MediaPreparer = media, IncomingCards = media, CaughtUp = media,
            // The plain probe's backend has no accounts, as an unpaired Google Messages has none; the preview's are the Fixture's four.
            Accounts = Preview ? Backend : new NoAccounts(),
            MessengerAccount = new NoMessenger(), InstagramAccount = new NoInstagram(), GoogleAccount = new NoGoogleMessages(), VoiceAccounts = new NoGoogleVoice(),
            // Two made-up Hermes profiles in the development preview (PreviewHermes); offered and refused in the welcome's sample and the probe.
            HermesAccount = DevelopmentPreview ? new PreviewHermes() : new NoHermes(),
            // Refused, as a server that keeps no repeats refuses them. The window offers them only where a server's limits say it keeps them, and the sample has none.
            Repeats = new NoRepeats(),
            Diagnostics = new NoDiagnostics(),
            // The Fixture's profile keys, separate from an identity with nothing paired.
            Identity = new NoIdentity(), AccessTokens = Backend,
        };
    }

    // The ports, registered as a client of a server registers its own, and the client composed over them as a client of a server is, but over the sample's
    // own state.db, in its own folder, which goes with its run: no replica and no followers, and the preference and name files are the stores themselves.
    private static WindowClient AddPorts(IServiceCollection services)
    {
        var ports = Ports();
        ClientPortRegistrations.AddPorts(services, _ => ports);
        var client = ClientPortRegistrations.AddClient(services, replica: false, _ => (new ClientRows.StateFile(), ClientLayout.Sample(AppPaths.DataRoot)));
        services.AddSingleton<ProviderAvatarReader>();
        return client;
    }

    // What a refused action says: the welcome's sample in its own words, the development preview and the probe as for an unknown conversation.
    internal static BackendException Unavailable() =>
        new(BackendFailure.Unsupported, SampleMode.Active ? Sentence.Of(NothingSent) : Sentence.Of("This conversation isn't available."));

    private static Task Refuse() => Task.FromException(Unavailable());
    private static Task<T> Refuse<T>() => Task.FromException<T>(Unavailable());
    private static Task<T> RefuseSignIn<T>() => Task.FromException<T>(new BackendException(BackendFailure.Unsupported, Sentence.Of(NoSignIn)));

    private sealed class NoAccounts : IChatBackend
    {
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BackendInfo("Sample conversations", "", false));
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatAccount>>([]);
    }

    private sealed class NoMessenger : IMessengerAccount
    {
        public MessengerAccountState State { get; } = new(false, false, false, MessengerEncryption.Unknown);
        public event EventHandler? Changed { add { } remove { } }
        public Task<bool> HasUsableSavedSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<int> ConnectAsync(Dictionary<string, string>? cookies, CancellationToken cancellationToken = default) => RefuseSignIn<int>();
        public Task<AccountRestore> RestoreAsync(Func<bool> stopped) => Task.FromResult(new AccountRestore(null, Skipped: true));
        public Task<string> DescribeAsync(CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<bool> RefreshEncryptedStateAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<string?> EnableEncryptedAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(NoSignIn);
        public Task<string?> EnableEncryptedAfterSignInAsync() => Task.FromResult<string?>(NoSignIn);
        public Task SignOutAsync() => Task.CompletedTask;
    }

    private sealed class NoInstagram : IInstagramAccount
    {
        public InstagramAccountState State { get; } = new(false, false, null, null);
        public event EventHandler? Changed { add { } remove { } }
        public event EventHandler? ReconnectAbandoned { add { } remove { } }
        public Task<int> ResumeAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> ConnectAsync(Dictionary<string, string> cookies, CancellationToken cancellationToken = default) => RefuseSignIn<int>();
        public Task<AccountRestore> RestoreAsync(Func<bool> stopped) => Task.FromResult(new AccountRestore(null, Skipped: true));
        public Task SignOutAsync() => Task.CompletedTask;
        public bool AnswersFromMemory(string chatId, string messageId) => false;
    }

    private sealed class NoGoogleMessages : IGoogleMessagesAccount
    {
        public GoogleMessagesAccountState State { get; } = new(false, false, false, false, null, null, false);
        public event EventHandler? Changed { add { } remove { } }
        public event EventHandler? SimsChanged { add { } remove { } }
        public event EventHandler? DefaultSmsAppChanged { add { } remove { } }
        public event EventHandler<bool>? RenumberedChanged { add { } remove { } }
        public Task SignInAsync(IReadOnlyDictionary<string, string> cookies, IProgress<string> pairingEmoji, CancellationToken cancellationToken, bool asNewDevice = false) =>
            RefuseSignIn<bool>();
        public GoogleSimChip? SimFor(string? chatId) => null;
        public Task SetHistoryIndexingAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LoadRenumberedAsync() => Task.CompletedTask;
        public void WarmArchive() { }
        public IReadOnlyList<ChatSummary> KnownConversations => [];
        public Task<IReadOnlyList<GoogleKnownChat>> KnownChatsForResetAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GoogleKnownChat>>([]);
        public Task<IReadOnlyList<string>> AvatarCacheKeysAsync(IReadOnlyList<string> nativeIds, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task ForgetAvatarsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetLocalAsync(string profile) => Task.CompletedTask;
    }

    private sealed class NoGoogleVoice : IGoogleVoiceAccounts
    {
        public IReadOnlyList<GoogleVoiceAccountState> Accounts => [];
        public IReadOnlyList<string> KnownAccountKeys => [];
        public event EventHandler? Changed { add { } remove { } }
        public Task<IReadOnlyList<string>> RestoreAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<GoogleVoiceAccountState> AddAsync(Dictionary<string, string> cookies, string profileId, CancellationToken cancellationToken = default) =>
            RefuseSignIn<GoogleVoiceAccountState>();
        public Task SignOutAsync(string key) => Task.CompletedTask;
    }

    // Hermes as Settings shows it with no profile: offered, and refused here (PreviewHermes has the development preview's two).
    private sealed class NoHermes : IHermesAccount
    {
        public HermesAccountState State { get; } = new(null, [], CanConfigure: true);
        public event EventHandler? Changed { add { } remove { } }
        public Task ConfigureAsync(string? address, IReadOnlyList<HermesProfileInput> profiles, CancellationToken cancellationToken = default) => RefuseSignIn<bool>();
        public Task NewConversationAsync(string chatId, CancellationToken cancellationToken = default) => Refuse();
        public Task<string> AnswerApprovalAsync(string chatId, string messageId, bool approve, CancellationToken cancellationToken = default) => Refuse<string>();
    }

    // Faults as a server that keeps no repeats does: its not-supported answer reaches a client as NotSupportedException (ProtocolError.ToException).
    private sealed class NoRepeats : MessageLink.Protocol.IRepeatCommands
    {
        public Task<MessageLink.Protocol.RepeatAnswer> CreateAsync(MessageLink.Protocol.RepeatCreateParams request, CancellationToken cancellationToken = default) =>
            Task.FromException<MessageLink.Protocol.RepeatAnswer>(new NotSupportedException(Unavailable().Message));
        public Task<MessageLink.Protocol.RepeatAnswer> CancelAsync(MessageLink.Protocol.RepeatCancelParams request, CancellationToken cancellationToken = default) =>
            Task.FromException<MessageLink.Protocol.RepeatAnswer>(new NotSupportedException(Unavailable().Message));
    }

    private sealed class NoIdentity : IServerIdentity
    {
        public bool GooglePaired => false;
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(ServerIdentity.Unknown);
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public event EventHandler? Changed { add { } remove { } }
    }

    private sealed class NoDiagnostics : IServerDiagnostics
    {
        public Task<ServerDiagnostics> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ServerDiagnostics([], []));
    }
}

/// <summary>
/// What the sample has below the window's decorators where a server has its proxies (<see cref="SampleConversations.Ports"/>). The conversations themselves
/// are read through the Fixture (SampleConversations.Configure); below them nothing arrives and nothing is found.
/// </summary>
internal static class SampleSeams
{
    internal sealed class NoEvents : IRealtimeFeed
    {
        public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }

    internal sealed class NoArchive : ISearchBackend
    {
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<SearchHit>([], false, null, null));
    }

    internal sealed class NoKeptHistory : IKeptHistorySearch
    {
        public string Covers => "Messenger";
        public Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SearchHit>>([]);
    }

    internal sealed class HeldSnoozes : IChatSnoozes
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Profile, string ChatId), DateTimeOffset> held = new();
        public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult<DateTimeOffset?>(held.TryGetValue((profile, chatId), out var until) ? until : null);
        public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default)
        {
            if (until is { } value) held[(profile, chatId)] = value; else held.TryRemove((profile, chatId), out _);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ChatSnooze>>([.. held.Select(pair => new ChatSnooze(pair.Key.Profile, pair.Key.ChatId, pair.Value))]);
    }
}

/// <summary>
/// The sample's messaging port below the decorators, in the place of a client's messaging proxy: the Fixture's rows, no connection, no history
/// window, no read or typing told to anyone, and every change to a conversation refused.
/// </summary>
internal sealed class SampleMessaging(SampleConversations.Fixture fixture) : IChatReader, IHistoryWindowReader, IReadStateWriter, IMessagePeek,
    IProviderConnectionState, ITypingService, IChatSettingsBackend, IChatDeletion, IMessageMutations
{
    public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => fixture.GetChatsAsync(olderThan, cancellationToken);
    public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => fixture.GetChatAsync(chatId, cancellationToken);
    public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
        fixture.GetMessagesAsync(chatId, olderThan, cancellationToken);

    public bool CanReadWindow(string chatId) => false;
    public Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default) =>
        Task.FromException<HistoryWindow>(SampleConversations.Unavailable());

    public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromException(SampleConversations.Unavailable());

    public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => ValueTask.FromResult<ChatMessage?>(null);

    // As no account signed in: nothing connected or set up, for the startup indicator and Connection health. The composer and the message
    // actions ask the Fixture, which is connected in the preview and the welcome's sample.
    public bool AnyConnected => false;
    public bool IsConnected(string chatId) => false;
    public bool IsScopeConnected(string scope) => false;
    public bool IsConfigured(string scope) => false;

    public bool CanReceive => false;
    public bool CanSend => false;
    public async IAsyncEnumerable<TypingUpdate> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    { await Task.CompletedTask; yield break; }
    public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromException<ChatSettings>(SampleConversations.Unavailable());
    public Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default) =>
        Task.FromException<ChatSummary>(SampleConversations.Unavailable());
    public Task DeleteChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromException(SampleConversations.Unavailable());
    public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default) =>
        Task.FromException(SampleConversations.Unavailable());
    public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default) => Task.FromException(SampleConversations.Unavailable());
}

/// <summary>
/// The sample's pictures and files: a photo drafted in a composer (as any client's media port answers first), else the Store screenshots' pictures
/// (SampleConversations.StorePictures), else nothing. Attachments are refused like any other send; nothing is warmed and no card is asked for.
/// </summary>
internal sealed class SampleMedia(SampleConversations.Fixture fixture) : IMediaReader, IAttachmentBackend, IMediaPreparer, IIncomingCards, ICaughtUpFeed
{
    public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false) =>
        MessageLink.Presentation.Services.DraftMediaStore.TryRead(attachment.SourceUrl, out var draft) ? Task.FromResult(draft) : fixture.ReadImageAsync(attachment, cancellationToken, inline);

    public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromException<SendPermission>(SampleConversations.Unavailable());
    public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) =>
        Task.FromException<SendPermission>(SampleConversations.Unavailable());
    public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) =>
        Task.FromException<AttachmentCaptionSupport>(SampleConversations.Unavailable());
    public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null)
    { fixture.Sends++; return Task.FromException<SendReceipt>(SampleConversations.Unavailable()); }
    public bool CanSave(MessageAttachment attachment) => MessageLink.Presentation.Services.DraftMediaStore.TryRead(attachment.SourceUrl, out _);
    public Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default) =>
        MessageLink.Presentation.Services.DraftMediaStore.TryRead(attachment.SourceUrl, out var draft) ? destination.WriteAsync(draft, cancellationToken).AsTask() : Task.FromException(SampleConversations.Unavailable());

    public Task<long?> PrepareImageAsync(MessageAttachment picture, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);
    public Task<bool> PrepareClipAsync(MessageAttachment clip, long limit, CancellationToken cancellationToken = default) => Task.FromResult(false);
    public Task RequestAsync(string chatId, string messageId, bool linkPreviews, bool? listedAsSpam, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public event Action<CaughtUpNotice>? CaughtUp { add { } remove { } }
}
