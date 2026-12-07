using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// A first run on a clean PC (Windows Sandbox, nothing saved), possibly by somebody with an iPhone: Messenger or
// Instagram alone keeps local state; a Google Messages never paired neither tries to connect nor says a service needs
// authorization; the empty list offers no Clear filters or Load more over nothing; Settings offers no Connect that can
// only fail; and New chat does something.
internal static class FirstRunChecks
{
    public static async Task RunAsync()
    {
        LocalProfile();
        await GoogleLeftOutAsync();
        await SyncIgnoresWhatIsNotSetUpAsync();
        EmptyList();
        SettingsAndNewChat();
        Console.WriteLine("7 first-run checks passed.");
    }

    // Messenger or Instagram alone gives local state a name, as Voice does; nothing signed in anywhere still gives
    // none; and a first pairing of Google Messages keeps what was filed before it, while every paired PC's name stays
    // exactly as it was.
    private static void LocalProfile()
    {
        Check(GoogleLocalProfile.WithoutPairing(otherServiceSaved: false) is null);
        Check(GoogleLocalProfile.WithoutPairing(otherServiceSaved: true) == "local:unpaired");
        var setup = Source("src/MessageLink.Backends/Services/ServiceSetup.cs");
        Check(setup.Contains("GoogleVoiceAccounts.HasSavedSessions", StringComparison.Ordinal) &&
            setup.Contains("MessengerBackend.HasSavedSession", StringComparison.Ordinal) && setup.Contains("InstagramBackend.AnySavedSession", StringComparison.Ordinal));
        var profile = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleSessionProfile.cs");
        Check(profile.Contains("internal const string UnpairedProfile = GoogleLocalProfile.Unpaired;", StringComparison.Ordinal));
        Check(profile.Contains("var unpaired = GoogleLocalProfile.WithoutPairing(Slot.Key is null && ServiceSetup.OtherThanGoogle);", StringComparison.Ordinal));
        // "Nobody signed in" is not kept, so the first sign-in of any service names local state without saying so.
        Check(profile.Contains("if (profile is null && !SessionSaved && (Slot.Key is not null || !ServiceSetup.OtherThanGoogle)) return null;", StringComparison.Ordinal));
        Console.WriteLine("PASS First run: Messenger or Instagram alone now names local state (pins, drafts, read progress); nothing signed in still names none");

        const string device = "\"device-one\"", second = "\"device-two\"", other = "\"device-other\"";
        string Before(string value) => "google-direct:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        // A paired PC with no record and no unpaired state: the device's own name, unchanged.
        Check(GoogleLocalProfile.Paired(device, "account-a", null, unpairedUsed: false) == (Before(device), false));
        Check(GoogleLocalProfile.DeviceProfile(device) == Before(device));
        // A re-paired PC whose state stayed under its first device keeps that, whatever else is on disk.
        Check(GoogleLocalProfile.Paired(second, "account-a", (device, "account-a"), unpairedUsed: true) == (Before(device), false));
        // An unknown account cannot be recorded, so nothing is adopted for it.
        Check(GoogleLocalProfile.Paired(device, null, null, unpairedUsed: true) == (Before(device), false));
        // The first pairing on a PC that kept state unpaired keeps it there, and says to record that.
        Check(GoogleLocalProfile.Paired(device, "account-a", null, unpairedUsed: true) == ("local:unpaired", true));
        // Recorded: the same account's next pairing, as a new device too, stays there; another account starts afresh.
        Check(GoogleLocalProfile.Paired(device, "account-a", ("local:unpaired", "account-a"), unpairedUsed: false) == ("local:unpaired", false));
        Check(GoogleLocalProfile.Paired(second, "account-a", ("local:unpaired", "account-a"), unpairedUsed: true) == ("local:unpaired", false));
        Check(GoogleLocalProfile.Paired(other, "account-b", ("local:unpaired", "account-a"), unpairedUsed: true) == (Before(other), false));
        Check(GooglePairingIdentity.KeepsOldDevice(device, "account-a", second, "account-a") && !GooglePairingIdentity.KeepsOldDevice(device, "account-a", other, "account-b"));
        // The record is written through KeepAsync, which leaves an existing record for the same account alone; the
        // marker is left only when unpaired state is filed, and nothing else reads it.
        Check(profile.Contains("var (chosen, adopt) = GoogleLocalProfile.Paired(device, account, await ReadKeptAsync(protector), File.Exists(UnpairedUsedPath));", StringComparison.Ordinal) &&
            profile.Contains("var kept = await KeepAccountAsync(protector, UnpairedProfile, account, CancellationToken.None);", StringComparison.Ordinal) &&
            profile.Contains("if (unpaired is not null) NoteUnpairedUsed();", StringComparison.Ordinal) &&
            profile.Contains("if (await ReadKeptAsync(protector) is { } existing && existing.Account == account) return true;", StringComparison.Ordinal));
        Console.WriteLine("PASS First run: pairing Google Messages later keeps the pins, drafts and labels filed before it; a paired PC's local profile is unchanged");
    }

    // A Google Messages never paired here is left out of synchronization and the list altogether, and its backend
    // neither tries, retries nor announces anything; one paired and signed out is still pumped and heard.
    private static async Task GoogleLeftOutAsync()
    {
        var google = new RefusingFeed(); var messenger = new Feed();
        var received = new ConcurrentQueue<RealtimeEvent>();
        using (var lifetime = new CancellationTokenSource())
        {
            var composite = new CompositeRealtimeFeed(() => false, ("google-direct:", google), ("messenger:", messenger));
            var pump = composite.RunAsync((change, _) => { received.Enqueue(change); return Task.CompletedTask; }, lifetime.Token);
            messenger.Emit(new(RealtimeKind.ChatChanged, "messenger:one"));
            await Until(() => received.Any(change => change.ChatId == "messenger:one"));
            // Fixed: a Google feed that should not run has no event to wait for, only time for it to start.
            await Task.Delay(200);
            Check(google.Runs == 0 && received.All(change => change.Scope != "google-direct:"));
            lifetime.Cancel();
            try { await pump; } catch (OperationCanceledException) { }
        }
        var paired = new RefusingFeed(); var heard = new ConcurrentQueue<RealtimeEvent>();
        using (var lifetime = new CancellationTokenSource())
        {
            var composite = new CompositeRealtimeFeed(() => true, ("google-direct:", paired), ("messenger:", new Feed()));
            var pump = composite.RunAsync((change, _) => { heard.Enqueue(change); return Task.CompletedTask; }, lifetime.Token);
            await Until(() => heard.Any(change => change.Kind == RealtimeKind.AuthenticationRequired && change.Scope == "google-direct:"));
            lifetime.Cancel();
            try { await pump; } catch (OperationCanceledException) { }
        }
        Check(paired.Runs >= 1);

        // Expected means paired, and nothing else: with no pairing saved here the list never reads Google Messages, and
        // with one it does, connected or not.
        var legacy = GoogleSessionProfile.SessionPath;
        var before = File.Exists(legacy) ? await File.ReadAllBytesAsync(legacy) : null;
        try
        {
            if (before is not null) File.Delete(legacy);
            await using var idle = new TestKit.IdleBackends();
            var router = new MessagingRouter(idle.Owners());
            var unpaired = await router.GetChatsAsync();
            Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
            await File.WriteAllBytesAsync(legacy, [1]);
            var pairedList = await router.GetChatsAsync();
            Check(unpaired.UnavailableScopes?.Contains(ServiceTags.GoogleMessages.Prefix) != true && pairedList.UnavailableScopes?.Contains(ServiceTags.GoogleMessages.Prefix) == true,
                "the list read Google Messages without a pairing, or skipped it with one");
        }
        finally
        {
            if (before is null) File.Delete(legacy); else await File.WriteAllBytesAsync(legacy, before);
        }
        // The servers' Google feed runs only when it is expected (asked of the composed servers,
        // ServerCompositionChecks); the app composes no provider feed of its own.
        Check(!Source("src/MessageLink.App/App.Protocol.cs").Contains("GoogleMessagesExpected", StringComparison.Ordinal));
        // Not set up: nothing is attempted or started, it is not an authorization failure, and nothing is held against
        // the pairing that follows.
        await using (var rig = new GoogleAccountRig())
        {
            for (var asked = 0; asked < 2; asked++)
                Check(await GoogleAccountRig.FailureOf(rig.Google.GetAccountsAsync()) is BackendException { Failure: BackendFailure.Unavailable } failure
                    && failure.Message.Contains("isn't set up", StringComparison.Ordinal), "a connect with nothing paired");
            Check(rig.Helpers.Started.Count == 0);
            // While the first pairing runs, a connect waits for it rather than calling the account not set up.
            var (finishing, finish) = rig.Hold("pair.finish");
            var pairing = rig.Google.SignInAsync(new Dictionary<string, string> { ["__Secure-1PSIDTS"] = "synthetic" }, new Progress<string>(), CancellationToken.None);
            await Within(finishing, "the first pairing");
            Check(await GoogleAccountRig.FailureOf(rig.Google.GetAccountsAsync()) is BackendException { Failure: BackendFailure.NotReady }, "a connect during the first pairing");
            finish.SetResult();
            await Within(pairing, "the first pairing's end");
            await Within(rig.Google.GetAccountsAsync(), "the connect once paired");
        }
        // Its realtime loop, should it run, starts nothing and says nothing.
        await using (var rig = new GoogleAccountRig())
        {
            rig.Listen();
            // Fixed: a loop that should stay quiet has no event to wait for, only time to say something.
            await Task.Delay(200);
            Check(rig.Helpers.Started.Count == 0 && rig.Heard(RealtimeKind.Disconnected).Count == 0 && rig.Heard(RealtimeKind.AuthenticationRequired).Count == 0,
                "the realtime loop of a Google Messages never paired tried or said something");
        }
        Console.WriteLine("PASS First run: a Google Messages never paired is not set up: never connected, retried, announced or read for the list; a paired one is still heard");
    }

    // The coordinator hears nothing from a service that is not set up, so no "needs authorization" or "Disconnected" for it;
    // a configured service, and the stream's own failure, are still reported.
    private static async Task SyncIgnoresWhatIsNotSetUpAsync()
    {
        var feed = new Feed(); var backend = new Backend();
        using var chats = new ChatListViewModel(new InboxState(backend));
        using var history = new ConversationViewModel(backend, new());
        using var outbox = new Outbox(backend);
        using var composer = new ComposerViewModel(backend, outbox);
        using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats.Inbox, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
        var applied = 0; var lines = new ConcurrentQueue<string>();
        sync.BatchApplied += (_, _) => Interlocked.Increment(ref applied);
        sync.Allocated += (_, line) => lines.Enqueue(line);
        sync.Start();
        feed.Emit(new(RealtimeKind.AuthenticationRequired, Scope: "google-direct:"));
        await Until(() => Volatile.Read(ref applied) == 1);
        Check(sync.ConnectionState == SyncState.Connecting && sync.Warning is null && !sync.NeedsSignIn("google-direct:"));
        Check(lines.Contains("sync ignored reason=not_set_up events=1 auth=1"));
        feed.Emit(new(RealtimeKind.Disconnected, Scope: "google-direct:"));
        await Until(() => Volatile.Read(ref applied) == 2);
        Check(sync.Warning is null && lines.Count(line => line.StartsWith("sync ignored", StringComparison.Ordinal)) == 1);
        Console.WriteLine("PASS First run: a service never set up raises no connection notice, \"needs authorization\" included, and is logged once");

        backend.Connections["messenger:"] = false;
        feed.Emit(new(RealtimeKind.Disconnected, Scope: "messenger:"));
        await Until(() => sync.ConnectionState == SyncState.Disconnected);
        Check(sync.Warning == "Disconnected. Settings → Connections shows which service.");
        feed.Emit(new(RealtimeKind.AuthenticationRequired, Scope: "google-direct:"));
        await Until(() => Volatile.Read(ref applied) == 4);
        Check(sync.ConnectionState == SyncState.Disconnected && sync.Warning == "Disconnected. Settings → Connections shows which service.");
        backend.Waiting["messenger:"] = true;
        feed.Emit(new(RealtimeKind.AuthenticationRequired, Scope: "messenger:"));
        await Until(() => sync.Warning == "A service needs you to sign in again: Settings → Connections.");
        Check(sync.NeedsSignIn("messenger:") && sync.Warning == "A service needs you to sign in again: Settings → Connections.");
        // The stream's own failure names no service, and always counts.
        feed.Emit(new(RealtimeKind.Disconnected));
        await Until(() => sync.ConnectionState == SyncState.Disconnected);
        await sync.StopAsync();
        Console.WriteLine("PASS First run: a service that is set up still reports its disconnection and its sign-in");
    }

    // An empty list with nothing set up says so and offers to add an account, nothing else; otherwise the usual empty
    // list, with Clear filters only while a filter is on.
    private static void EmptyList()
    {
        var first = ChatListViewModel.EmptyState(noServiceSetUp: true, hasMore: true, filtered: true);
        Check(first == new EmptyListState("No accounts connected yet.", EmptyListReason.NoService, OffersAddAccount: true, OffersClearFilters: false));
        Check(ChatListViewModel.EmptyState(false, hasMore: true, filtered: false) ==
            new EmptyListState("No matches in loaded chats.", EmptyListReason.LoadedOnly, false, false));
        Check(ChatListViewModel.EmptyState(false, hasMore: false, filtered: true) ==
            new EmptyListState("No conversations in this view.", EmptyListReason.Filtered, false, true));
        Check(ChatListViewModel.EmptyState(false, false, false) == new EmptyListState("No conversations in this view.", EmptyListReason.Empty, false, false));

        using var model = new ChatListViewModel(new InboxState(new Backend()));
        Check(!model.HasActiveFilters);
        model.Kind = ChatKind.Calls; Check(model.HasActiveFilters);
        model.ClearFilters(InboxScope.Inbox); Check(!model.HasActiveFilters);
        model.Scope = InboxScope.Archived; Check(model.HasActiveFilters);
        model.Scope = InboxScope.Unread; Check(model.HasActiveFilters);
        model.ClearFilters(InboxScope.Inbox); Check(!model.HasActiveFilters);

        var xaml = Source("src/MessageLink.App/MainWindow.xaml");
        Check(xaml.Contains("<HyperlinkButton x:Name=\"EmptyClearFilters\" Content=\"Clear filters\" Click=\"ClearAllFilters_Click\" HorizontalAlignment=\"Center\" Visibility=\"Collapsed\"/>", StringComparison.Ordinal) &&
            xaml.Contains("<Button x:Name=\"EmptyAddAccount\" Content=\"Add an account\"", StringComparison.Ordinal) && xaml.Contains("Click=\"AddAccount_Click\"", StringComparison.Ordinal));
        var notices = Source("src/MessageLink.App/MainWindow.Notices.cs");
        Check(notices.Contains("ChatListViewModel.EmptyState(NoServiceSetUp(), Chats.HasMore, Chats.HasActiveFilters);", StringComparison.Ordinal) &&
            notices.Contains("Services.AppLog.Write($\"list empty reason={reason} more={Chats.HasMore}\");", StringComparison.Ordinal) &&
            System.Text.RegularExpressions.Regex.IsMatch(notices, @"private void AddAccount_Click\([^)]*\)\s*\{[^}]*ShowSettings\(true\);"));
        Console.WriteLine("PASS First run: the empty list says no account is connected and offers Add an account; Clear filters shows only while a filter is on");
    }

    // Settings with Google Messages never paired has no connection to report on, so its status line is hidden; its
    // header says what to do first; and New chat with no account says where to go rather than doing nothing.
    private static void SettingsAndNewChat()
    {
        var settings = Source("src/MessageLink.App/MainWindow.Settings.cs");
        Check(settings.Contains("googleStatus.Visibility = ConnectionRows.GoogleStatusLineShown(google, Connection.IsConnected) ? Visibility.Visible : Visibility.Collapsed;", StringComparison.Ordinal) &&
            settings.Contains("subtitle.Text = firstRun ? \"Connect an account to get started.\" : \"\";", StringComparison.Ordinal) &&
            settings.Contains("AppLog.Write($\"settings header first_run={firstRun}", StringComparison.Ordinal));
        var view = Source("src/MessageLink.App/SettingsView.xaml");
        Check(view.Contains("x:Name=\"SettingsSubtitle\" Visibility=\"Collapsed\"", StringComparison.Ordinal) &&
            view.Contains("x:Name=\"GoogleCardText\"", StringComparison.Ordinal) && view.Contains("x:Name=\"GoogleStatusLine\"", StringComparison.Ordinal));
        var pane = Source("src/MessageLink.App/MainWindow.NewChatPane.cs");
        var opening = pane.IndexOf("private async Task ShowNewChatPaneAsync(", StringComparison.Ordinal);
        var refusal = pane.IndexOf("ShowActionNotice(NoAccountForNewChat, needsAccount: true);", opening, StringComparison.Ordinal);
        Check(refusal > opening && refusal < pane.IndexOf("new NewChatViewModel(", opening, StringComparison.Ordinal) &&
            pane.Contains("NoAccountForNewChat = Services.FirstUse.NeedsAccount(\"new_chat\");", StringComparison.Ordinal) &&
            MessageLink.App.Services.FirstUse.NeedsAccount("new_chat") == "Connect an account to start a chat." &&
            pane.Contains("Services.AppLog.Write($\"new chat refused reason=no_account", StringComparison.Ordinal) &&
            !pane.Contains("MessagingAccounts().Count == 0 || startingChat) return;", StringComparison.Ordinal));
        Console.WriteLine("PASS First run: Settings reports no connection for a Google Messages never paired; New chat with no account points to Settings");
    }
    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));
    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
    private static void Check(bool condition, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"First-run regression at FirstRunChecks.cs:{line}{(what is null ? "" : " " + what)}"); }

    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }
    private sealed class Feed : IRealtimeFeed
    {
        private readonly Channel<RealtimeEvent> events = Channel.CreateUnbounded<RealtimeEvent>();
        public void Emit(RealtimeEvent change) => events.Writer.TryWrite(change);
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken token)
        { await foreach (var change in events.Reader.ReadAllAsync(token)) await receive(change, token); }
    }
    // A Google Messages feed that behaves as an unpaired backend: refused at once, every time it is run.
    private sealed class RefusingFeed : IRealtimeFeed
    {
        private int runs;
        public int Runs => Volatile.Read(ref runs);
        public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken token)
        {
            Interlocked.Increment(ref runs);
            return Task.FromException(new BackendException(BackendFailure.AuthenticationRequired, $"Pair your Google Messages account to connect."));
        }
    }
    private sealed class Backend : IChatReader, IMessageSender, IProviderConnectionState
    {
        public ConcurrentDictionary<string, bool> Connections { get; } = new();
        public bool AnyConnected => Connections.Values.Any(value => value);
        public bool IsConfigured(string scope) => Connections.ContainsKey(scope);
        public bool IsScopeConnected(string scope) => Connections.GetValueOrDefault(scope);
        public bool IsConnected(string chatId) => Connections.Any(pair => pair.Value && chatId.StartsWith(pair.Key, StringComparison.Ordinal));
        // What the server's state says waits on a sign-in (the account's health), set by the check as it tells of the stop.
        public ConcurrentDictionary<string, bool> Waiting { get; } = new();
        public AccountHealth Health(string scopeOrChatId) => Waiting.GetValueOrDefault(scopeOrChatId) ? AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut)
            : IsScopeConnected(scopeOrChatId) ? AccountHealth.Connected : IsConfigured(scopeOrChatId) ? AccountHealth.Reconnecting : AccountHealth.NotSetUp;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new Exception("No conversation is opened");
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new Exception("No conversation is opened");
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new Exception("No composer is selected");
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Sending is forbidden");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("No pending messages");
    }
}
