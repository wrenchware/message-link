using System.ComponentModel;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The phone link status without a window (PhoneLinkStatus): when the amber status under a Google Messages
// conversation's title is admitted (2 s offline, never inside the launch's 5 s quiet, held while a sign-in renewal
// settles), which of its five texts it says, when it hides, the service label's connected argument it feeds, and that
// Dispose leaves nothing behind. Run on the synthetic interface thread over the real composer, conversation and
// connection view models, a fake Google account and the shared manual clock; nothing is sent.
internal static class PhoneLinkStatusChecks
{
    private static readonly DateTimeOffset At = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private const string Google = "Google Messages", Messenger = "Messenger";
    private const string Line = "conversation offline notice shown after_launch_ms=";

    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(WaitsTwoSecondsAsync);
        await ui.InvokeAsync(LaunchQuietAsync);
        await ui.InvokeAsync(SettlingHoldsAdmissionAsync);
        await ui.InvokeAsync(SettlingLookAsync);
        await ui.InvokeAsync(TextsInOrderAsync);
        await ui.InvokeAsync(HidesAsync);
        await ui.InvokeAsync(RefreshAfterRouteAsync);
        await ui.InvokeAsync(LabelAsync);
        await ui.InvokeAsync(DisposeAsync);
    }

    private static async Task WaitsTwoSecondsAsync()
    {
        await using var f = await Fixture.OpenAsync(Google);
        f.Composer.IsLive = false;
        await Turn();
        Check(!f.Status.Visible && !f.Status.Admitted && f.Clock.Pending == 1, "a wait, nothing shown");
        f.Clock.Advance(TimeSpan.FromMilliseconds(1999));
        await Turn();
        Check(!f.Status.Visible && !f.Status.Admitted && f.Log.Count == 0, "nothing before 2 s");
        f.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await f.Until(() => f.Status.Visible);
        Check(f.Status.Admitted && f.Status.Text == "Phone unavailable" && f.Clock.Pending == 0);
        // Launched a minute before the fixture's clock starts, so the line says 62 s.
        Check(f.Log.SequenceEqual([Line + "62000"]), string.Join("|", f.Log));
        // Looking again once admitted waits for nothing and writes nothing more.
        f.Status.Refresh();
        Check(f.Clock.Pending == 0 && f.Log.Count == 1);
        // A brief reconnect never shows: offline again, live again inside the 2 s.
        f.Composer.IsLive = true;
        f.Composer.IsLive = false;
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        f.Composer.IsLive = true;
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await Turn();
        Check(!f.Status.Visible && !f.Status.Admitted && f.Log.Count == 1 && f.Clock.Pending == 0, "a brief reconnect showed");
        // A wait already run out whose continuation has not yet run when the composer goes live and offline again is
        // stale: admission waits for the new wait's own 2 s. The clock fires on a worker while this turn holds the
        // interface thread.
        f.Composer.IsLive = false;
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        Task.Run(() => f.Clock.Advance(TimeSpan.FromSeconds(1))).Wait();
        f.Composer.IsLive = true;
        f.Composer.IsLive = false;
        await Turn();
        Check(!f.Status.Admitted && f.Log.Count == 1 && f.Clock.Pending == 1, "a stale wait admitted");
        f.Clock.Advance(TimeSpan.FromMilliseconds(1999));
        await Turn();
        Check(!f.Status.Admitted, "admitted before the new wait's 2 s");
        f.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await f.Until(() => f.Status.Visible);
        Check(f.Log.Count == 2);
        Console.WriteLine("PASS Phone link status: admitted 2 s after the composer was last seen not live, once, with conversation offline notice shown after_launch_ms=; a shorter outage shows nothing");
    }

    private static async Task LaunchQuietAsync()
    {
        // One second after launch: the rest of the 5 s quiet (4 s) is longer than the 2 s wait.
        await using var f = await Fixture.OpenAsync(Google, launchedAgo: TimeSpan.FromSeconds(1));
        f.Composer.IsLive = false;
        f.Clock.Advance(TimeSpan.FromMilliseconds(3999));
        await Turn();
        Check(!f.Status.Visible && f.Log.Count == 0, "shown inside the launch quiet");
        f.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await f.Until(() => f.Status.Visible);
        Check(f.Log.SequenceEqual([Line + "5000"]), string.Join("|", f.Log));
        // Four seconds after launch the 2 s wait is the longer one.
        await using var late = await Fixture.OpenAsync(Google, launchedAgo: TimeSpan.FromSeconds(4));
        late.Composer.IsLive = false;
        late.Clock.Advance(TimeSpan.FromMilliseconds(1999));
        await Turn();
        Check(!late.Status.Visible);
        late.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await late.Until(() => late.Status.Visible);
        Check(late.Log.SequenceEqual([Line + "6000"]), string.Join("|", late.Log));
        Console.WriteLine("PASS Phone link status: never inside the launch's first 5 s; the wait is what remains of them when that is longer than 2 s");
    }

    // A renewal settling holds admission on a Google route, looking again each second while it lasts; on any other
    // route it holds nothing.
    private static async Task SettlingHoldsAdmissionAsync()
    {
        await using var f = await Fixture.OpenAsync(Google);
        f.Account.State = f.Account.State with { SignInSettling = true };
        f.Composer.IsLive = false;
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await Turn();
        Check(!f.Status.Admitted && f.Clock.Pending == 1, "admitted while settling");
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await Turn();
        Check(!f.Status.Admitted && f.Clock.Pending == 1, "a second settling second");
        // The renewal ends with no event: found by the look a whole second after the last, not sooner.
        f.Account.State = f.Account.State with { SignInSettling = false };
        f.Clock.Advance(TimeSpan.FromMilliseconds(999));
        await Turn();
        Check(!f.Status.Admitted, "the settling look came early");
        f.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await f.Until(() => f.Status.Visible);
        Check(f.Status.Text == "Phone unavailable" && f.Log.Count == 1);
        // The first settling look is a second after the 2 s, too.
        await using var first = await Fixture.OpenAsync(Google);
        first.Account.State = first.Account.State with { SignInSettling = true };
        first.Composer.IsLive = false;
        first.Clock.Advance(TimeSpan.FromSeconds(2));
        await Turn();
        first.Account.State = first.Account.State with { SignInSettling = false };
        first.Clock.Advance(TimeSpan.FromMilliseconds(999));
        await Turn();
        Check(!first.Status.Admitted, "the first settling look came early");
        first.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await first.Until(() => first.Status.Admitted);
        // Going live during the held wait ends it.
        await using var live = await Fixture.OpenAsync(Google);
        live.Account.State = live.Account.State with { SignInSettling = true };
        live.Composer.IsLive = false;
        live.Clock.Advance(TimeSpan.FromSeconds(2));
        await Turn();
        live.Composer.IsLive = true;
        Check(live.Clock.Pending == 0);
        live.Clock.Advance(TimeSpan.FromSeconds(5));
        await Turn();
        Check(!live.Status.Admitted && live.Log.Count == 0);
        await using var other = await Fixture.OpenAsync(Messenger);
        other.Account.State = other.Account.State with { SignInSettling = true };
        other.Composer.IsLive = false;
        other.Clock.Advance(TimeSpan.FromSeconds(2));
        await other.Until(() => other.Status.Admitted);
        Check(!other.Status.Visible && other.Log.Count == 1 && other.Clock.Pending == 0);
        Console.WriteLine("PASS Phone link status: a Google sign-in renewal settling holds admission, looked at again each second; another route's admission is not held");
    }

    // Once shown, a renewal settling is looked at again a second later, since it ends with time as well as with events.
    private static async Task SettlingLookAsync()
    {
        await using var f = await Fixture.Shown();
        f.Account.State = f.Account.State with { SignInSettling = true };
        f.Account.Raise();
        await f.Until(() => f.Status.Text == "Renewing Google sign-in…");
        Check(f.Status.Visible && f.Clock.Pending == 1, "one settling look");
        // Looking again meanwhile starts no second one.
        f.Status.Refresh();
        Check(f.Clock.Pending == 1);
        // The renewal ends with no event: the look finds it a whole second later, not sooner.
        f.Account.State = f.Account.State with { SignInSettling = false };
        f.Clock.Advance(TimeSpan.FromMilliseconds(999));
        await Turn();
        Check(f.Status.Text == "Renewing Google sign-in…", "the settling look came early");
        f.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await f.Until(() => f.Status.Text == "Phone unavailable");
        Check(f.Status.Visible && f.Clock.Pending == 0 && f.Log.Count == 1);
        // While it lasts, the look goes on each second.
        f.Account.State = f.Account.State with { SignInSettling = true };
        f.Account.Raise();
        await f.Until(() => f.Status.Text == "Renewing Google sign-in…");
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await Turn();
        Check(f.Clock.Pending == 1 && f.Status.Text == "Renewing Google sign-in…", "the look stopped while settling");
        Console.WriteLine("PASS Phone link status: shown while a renewal settles, it looks again each second until the renewal ends, one look at a time");
    }

    private static async Task TextsInOrderAsync()
    {
        await using var f = await Fixture.Shown();
        f.Account.State = f.Account.State with { PairingLost = true, SignInSettling = true, SignInExpired = true };
        f.Account.Raise();
        await f.Until(() => f.Status.Text == "Not paired");
        f.Account.State = f.Account.State with { PairingLost = false };
        f.Account.Raise();
        await f.Until(() => f.Status.Text == "Renewing Google sign-in…");
        f.Account.State = f.Account.State with { SignInSettling = false };
        f.Account.Raise();
        await f.Until(() => f.Status.Text == "Google sign-in needs renewing");
        // A refused sign-in that an invisible refresh may still bring back is renewing, not one to renew by hand.
        f.Account.State = f.Account.State with { SignInHeld = true };
        f.Account.Raise();
        await f.Until(() => f.Status.Text == "Renewing Google sign-in…");
        f.Account.State = f.Account.State with { SignInHeld = false };
        f.Account.Raise();
        await f.Until(() => f.Status.Text == "Google sign-in needs renewing");
        // Connected in the server's state while this composer is not live yet: reconnecting.
        f.Account.State = f.Account.State with { SignInExpired = false };
        f.Connected = true;
        f.Account.Raise();
        await f.Until(() => f.Status.Text == "Reconnecting to phone…");
        f.Connected = false;
        f.Account.Raise();
        await f.Until(() => f.Status.Text == "Phone unavailable" && f.Status.Visible);
        Console.WriteLine("PASS Phone link status: Not paired, then Renewing Google sign-in…, Google sign-in needs renewing, Reconnecting to phone… while connected, and Phone unavailable");
    }

    private static async Task HidesAsync()
    {
        await using var live = await Fixture.Shown();
        live.Composer.IsLive = true;
        Check(!live.Status.Visible && !live.Status.Admitted && live.Clock.Pending == 0, "live");
        // Offline again starts over from the 2 s.
        live.Composer.IsLive = false;
        Check(!live.Status.Visible && live.Clock.Pending == 1);

        await using var closed = await Fixture.Shown();
        await closed.Composer.SelectAsync(null);
        closed.Status.Refresh();
        Check(!closed.Status.Visible && !closed.Status.Admitted && closed.Clock.Pending == 0, "closed");

        // Another route hides it, but the offline state stays admitted: that composer is not live either.
        await using var route = await Fixture.Shown();
        await route.Route(route.Other);
        Check(!route.Status.Visible && route.Status.Admitted, "off Google");
        Console.WriteLine("PASS Phone link status: hidden as soon as the composer is live, the conversation is closed, or the route stops being Google Messages");
    }

    // The route's selection finishing is what Refresh stands for: nothing else the status listens to changes with it.
    private static async Task RefreshAfterRouteAsync()
    {
        await using var f = await Fixture.OpenAsync(Messenger, other: Google);
        f.Composer.IsLive = false;
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.Until(() => f.Status.Admitted);
        Check(!f.Status.Visible);
        await f.History.OpenAsync(f.Other);
        await f.Composer.SelectAsync(f.Other.Id);
        Check(!f.Status.Visible, "shown before Refresh");
        f.Status.Refresh();
        Check(f.Status.Visible && f.Status.Text == "Phone unavailable" && f.Log.Count == 1);
        Console.WriteLine("PASS Phone link status: Refresh after the send route moves to Google Messages shows it, an offline state already admitted showing at once");
    }

    // The service label reads as connected until the offline state is admitted, and is recomputed when Admitted
    // changes: the label each Admitted notification would draw, read inside it as the view's handler reads it.
    private static async Task LabelAsync()
    {
        await using var f = await Fixture.OpenAsync(Google);
        var drawn = new List<string>();
        string Label() => ComposeTransport.Label("RCS", false, f.Status.LabelConnected);
        f.Status.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PhoneLinkStatus.Admitted)) drawn.Add(Label()); };
        Check(Label() == "RCS");
        f.Composer.IsLive = false;
        Check(Label() == "RCS" && drawn.Count == 0, "the label changed before admission");
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.Until(() => f.Status.Admitted);
        Check(drawn.SequenceEqual([""]), "admitted");
        f.Composer.IsLive = true;
        Check(drawn.SequenceEqual(["", "RCS"]), "live again");
        // With no conversation the label has nothing to name, admitted or not.
        await f.Composer.SelectAsync(null);
        Check(Label() == "");
        Console.WriteLine("PASS Phone link status: the service label reads as connected until the offline state is admitted, and Admitted is raised for it each way");
    }

    private static async Task DisposeAsync()
    {
        // Shown, with the settling look waiting.
        await using var f = await Fixture.Shown();
        f.Account.State = f.Account.State with { SignInSettling = true };
        f.Account.Raise();
        await f.Until(() => f.Status.Text == "Renewing Google sign-in…");
        Check(f.Clock.Pending == 1 && f.Account.Listeners == 1);
        var raised = 0;
        f.Status.PropertyChanged += (_, _) => raised++;
        // A notification already on its way when the view closes does nothing when it arrives: here it would say Not
        // paired.
        f.Account.State = f.Account.State with { PairingLost = true };
        f.Account.Raise();
        f.Status.Dispose();
        Check(f.Clock.Pending == 0 && f.Account.Listeners == 0, "the settling look or the account's subscription left");
        await Turn();
        f.Account.Raise();
        f.Composer.IsLive = true;
        f.Composer.IsLive = false;
        f.Connected = true;
        f.Status.Refresh();
        f.Clock.Advance(TimeSpan.FromSeconds(10));
        await Turn();
        Check(raised == 0 && f.Status.Text == "Renewing Google sign-in…" && f.Clock.Pending == 0 && f.Log.Count == 1, "the disposed status moved");
        // Not yet admitted, with the admission wait running.
        await using var waiting = await Fixture.OpenAsync(Google);
        waiting.Composer.IsLive = false;
        Check(waiting.Clock.Pending == 1);
        waiting.Status.Dispose();
        Check(waiting.Clock.Pending == 0, "the admission wait left");
        waiting.Clock.Advance(TimeSpan.FromSeconds(10));
        await Turn();
        Check(!waiting.Status.Admitted && waiting.Log.Count == 0);
        // Disposed, with its wait cancelled, nothing the composer, connection or account still holds keeps it (and the
        // view listening to it) alive.
        var gone = DisposedStatus(waiting);
        await Turn();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(!gone.IsAlive && waiting.Clock.Pending == 0, "a disposed status is still held");
        Console.WriteLine("PASS Phone link status: Dispose cancels every wait and detaches from the account, composer and connection, which hold it no longer; a notification arriving after it does nothing");
    }

    // Made, waiting to admit and listened to, then disposed: only the weak reference leaves this method.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference DisposedStatus(Fixture f)
    {
        var status = new PhoneLinkStatus(f.Composer, f.History, f.Health, () => f.Account, f.Clock, At, _ => { });
        status.PropertyChanged += (_, _) => { };
        status.Refresh();
        Check(f.Clock.Pending == 1 && f.Account.Listeners == 1);
        status.Dispose();
        return new WeakReference(status);
    }

    // Lets the interface thread run what the clock or a notification posted to it: for checking that nothing happened.
    private static async Task Turn()
    {
        for (var i = 0; i < 3; i++) await Task.Yield();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required ChatSummary Chat, Other;
        public required ConversationViewModel History;
        public required ComposerViewModel Composer;
        // Whether Google Messages is connected in the server's state; the account's Raise says it changed.
        public bool Connected;
        public AccountHealth Health(string scopeOrChatId) => AccountHealth.OfGoogle(Account.State.Link(Connected));
        public required Outbox Outbox;
        public required PhoneLinkStatus Status;
        public readonly Account Account = new();
        public readonly ManualClock Clock = new(At);
        public readonly List<string> Log = [];

        public static async Task<Fixture> OpenAsync(string network, string? other = null, TimeSpan? launchedAgo = null)
        {
            var chat = ChatOf(network == Google ? "google-direct:link" : "messenger:link", network);
            var second = (other ?? Messenger) == Google ? ChatOf("google-direct:other", Google) : ChatOf("messenger:other", Messenger);
            var reader = new Reader(new() { [chat.Id] = chat, [second.Id] = second });
            var sender = new Sender();
            var outbox = new Outbox(sender, []);
            var composer = new ComposerViewModel(sender, outbox) { IsLive = true };
            var history = new ConversationViewModel(reader, new());
            await history.OpenAsync(chat);
            await composer.SelectAsync(chat.Id);
            Fixture? made = null;
            made = new Fixture { Chat = chat, Other = second, History = history, Composer = composer, Outbox = outbox, Status = null! };
            made.Status = new PhoneLinkStatus(composer, history, id => made.Health(id), () => made.Account, made.Clock, At - (launchedAgo ?? TimeSpan.FromMinutes(1)),
                made.Log.Add);
            Check(composer.HasConversation && history.SendChat?.Network == network);
            return made;
        }

        // Google Messages, shown: offline past the 2 s, "Phone unavailable".
        public static async Task<Fixture> Shown()
        {
            var f = await OpenAsync(Google);
            f.Composer.IsLive = false;
            f.Clock.Advance(TimeSpan.FromSeconds(2));
            await f.Until(() => f.Status.Visible);
            Check(f.Status.Text == "Phone unavailable" && f.Log.Count == 1);
            return f;
        }

        public async Task Route(ChatSummary to)
        {
            await History.OpenAsync(to);
            await Composer.SelectAsync(to.Id);
            Status.Refresh();
        }

        // The status's own state, awaited through its PropertyChanged with a deadline.
        public async Task Until(Func<bool> condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            if (condition()) return;
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object? sender, PropertyChangedEventArgs args) { if (condition()) reached.TrySetResult(); }
            Status.PropertyChanged += Changed;
            try { await reached.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { throw new Exception($"Phone link status never reached the state awaited at PhoneLinkStatusChecks.cs:{line}"); }
            finally { Status.PropertyChanged -= Changed; }
        }

        public ValueTask DisposeAsync()
        {
            Status.Dispose(); History.Dispose(); Composer.Dispose(); Outbox.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    // The account as it is now; Changed is raised when the check says, as the real one raises it from whichever thread
    // noticed.
    private sealed class Account : IGoogleMessagesAccount
    {
        private EventHandler? changed;
        public GoogleMessagesAccountState State { get; set; } = new(false, false, false, false, null, null, false);
        public int Listeners => changed?.GetInvocationList().Length ?? 0;
        public event EventHandler? Changed { add => changed += value; remove => changed -= value; }
        public void Raise() => changed?.Invoke(this, EventArgs.Empty);
        public event EventHandler? SimsChanged { add { } remove { } }
        public event EventHandler? DefaultSmsAppChanged { add { } remove { } }
        public event EventHandler<bool>? RenumberedChanged { add { } remove { } }
        public Task SignInAsync(IReadOnlyDictionary<string, string> cookies, IProgress<string> pairingEmoji, CancellationToken cancellationToken, bool asNewDevice = false) =>
            throw new NotSupportedException();
        public GoogleSimChip? SimFor(string? chatId) => null;
        public Task SetHistoryIndexingAsync(bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LoadRenumberedAsync() => Task.CompletedTask;
        public void WarmArchive() { }
        public IReadOnlyList<ChatSummary> KnownConversations => [];
        public Task<IReadOnlyList<GoogleKnownChat>> KnownChatsForResetAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> AvatarCacheKeysAsync(IReadOnlyList<string> nativeIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ForgetAvatarsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResetLocalAsync(string profile) => throw new NotSupportedException();
    }

    // The connection's Connect is never pressed here; IsConnected is set by the check.
    private sealed class NoBackend : IChatBackend
    {
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Reader(Dictionary<string, ChatSummary> chats) : IChatReader
    {
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chats[chatId]);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([.. chats.Values], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([MessageOf(chatId)], false, null, null));
    }

    private sealed class Sender : IMessageSender
    {
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new BackendException(BackendFailure.Unavailable, "Not loaded.");
    }

    private static ChatSummary ChatOf(string id, string network) => new(id, "account", "Generated", network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Generated person")], 1);

    private static ChatMessage MessageOf(string chatId) =>
        new("theirs", chatId, "person", "Person", At, "000001", "Theirs", "text", false, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Check(bool value, string what = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Phone link status assertion failed at PhoneLinkStatusChecks.cs:{line} {what}"); }
}
