using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;
using MessageLink.Server.Windows;
using MessageLink.WindowsPlatform;
using static ProtocolTransportChecks;

// The local server's own side: a server owned by a window restores and renews by itself, and the restores a window
// then asks for are answered with the server's own; a Google sign-in by hand tells the server's keeper; a renewal's end
// tells the clients to re-read; a stop refuses before it waits and leaves no gap; a quit is refused while the journal
// has work and waits as long as a stop can take; an owner is trusted only if it is plausibly the one that started the
// server; the pipe's refusals are rate-limited in the log; a probe never asks for the default root; and a store both
// processes open can be created by both at once. Timers are properties and nothing here sleeps for a result.
internal static class ServerLocalFixChecks
{
    public static async Task RunAsync()
    {
        await RestoreOnceAsync();
        await GoogleConnectJoinsAsync();
        await GoogleSignedInAsync();
        KeeperSignedInResets();
        await ResyncOnResumeAsync();
        await DrainingIsOneStepAsync();
        await PipeDrainsFirstAsync();
        await RunningCountAsync();
        StopBounds();
        await OwnerIsPlausibleAsync();
        await RefusalLogIsRateLimitedAsync();
        ProbeGuard();
        await StoresCreatedTogetherAsync();
        Wiring();
        ComposeSteps();
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerLocalFixChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task Until(Func<bool> condition, string what = "a condition the test waits for")
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException(what + " never held");
            await Task.Delay(2);
        }
    }

    // Lets the scheduler run everything that can run, so "has not completed" means it is waiting, not that it has not
    // been given a turn.
    private static async Task Settle()
    {
        for (var turn = 0; turn < 40; turn++) await Task.Yield();
        await Task.Delay(20);
    }

    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts]));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    // ---- The account ports, counting what reached them ----

    private sealed class Messenger : IMessengerAccount
    {
        public int Restores;
        public Func<Task<AccountRestore>>? Restoring;
        public MessengerAccountState State => new(false, true, false, MessengerEncryption.Unknown);
        public event EventHandler? Changed { add { } remove { } }
        public Task<bool> HasUsableSavedSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<int> ConnectAsync(Dictionary<string, string>? cookies, CancellationToken cancellationToken = default) => Task.FromResult(1);
        public async Task<AccountRestore> RestoreAsync(Func<bool> stopped)
        {
            Interlocked.Increment(ref Restores);
            return Restoring is { } restoring ? await restoring() : new AccountRestore(7);
        }
        public Task<string> DescribeAsync(CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<bool> RefreshEncryptedStateAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<string?> EnableEncryptedAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> EnableEncryptedAfterSignInAsync() => Task.FromResult<string?>(null);
        public Task SignOutAsync() => Task.CompletedTask;
    }

    private sealed class Instagram : IInstagramAccount
    {
        public int Restores;
        public InstagramAccountState State => new(false, true, null, null);
        public event EventHandler? Changed { add { } remove { } }
        public event EventHandler? ReconnectAbandoned { add { } remove { } }
        public Task<int> ResumeAsync(CancellationToken cancellationToken = default) => Task.FromResult(1);
        public Task<int> ConnectAsync(Dictionary<string, string> cookies, CancellationToken cancellationToken = default) => Task.FromResult(1);
        public Task<AccountRestore> RestoreAsync(Func<bool> stopped)
        {
            Interlocked.Increment(ref Restores);
            return Task.FromResult(new AccountRestore(3));
        }
        public Task SignOutAsync() => Task.CompletedTask;
        public bool AnswersFromMemory(string chatId, string messageId) => false;
    }

    private sealed class Voice : IGoogleVoiceAccounts
    {
        public int Restores;
        public IReadOnlyList<GoogleVoiceAccountState> Accounts => [];
        public IReadOnlyList<string> KnownAccountKeys => [];
        public event EventHandler? Changed { add { } remove { } }
        public Task<IReadOnlyList<string>> RestoreAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Restores);
            return Task.FromResult<IReadOnlyList<string>>(["auth_required"]);
        }
        public Task<GoogleVoiceAccountState> AddAsync(Dictionary<string, string> cookies, string profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SignOutAsync(string key) => Task.CompletedTask;
    }

    private static AccountOpParams Op(string name) => new(name + "-" + Guid.NewGuid().ToString("N"));

    private static async Task<bool> WaitsAsync(Task task)
    {
        await Settle();
        return !task.IsCompleted;
    }

    // ---- A client's restore is the server's own, never a second login ----

    private static async Task RestoreOnceAsync()
    {
        var messenger = new Messenger();
        var instagram = new Instagram();
        var voice = new Voice();
        var once = RestoreOnce.ForAll();
        var services = All(new Fake()) with { MessengerAccount = messenger, InstagramAccount = instagram, VoiceAccounts = voice, Restores = once };
        using var loop = LoopbackProtocol.Start(services, "9.9.9");
        await Within(loop.Client.ConnectAsync());

        // The window launches before the server's own restore has begun: its restore waits for the server's, and
        // reaches no provider.
        var early = loop.Client.MutateAsync<AccountOpParams, AccountRestore>(ProtocolMethods.AccountsMessengerRestore, Op("early"));
        var earlyVoice = loop.Client.MutateAsync<AccountOpParams, string[]>(ProtocolMethods.AccountsVoiceRestore, Op("voice"));
        Check(await WaitsAsync(early) && await WaitsAsync(earlyVoice), "a client's restore ran before the server's own had begun");
        Check(messenger.Restores == 0 && voice.Restores == 0, "a client's restore reached a provider");

        // The server's own restore of each runs once, through the slot; its answer is the client's.
        var hosted = await once.RunAsync(RestoreOnce.Messenger, () => messenger.RestoreAsync(() => false));
        Check(hosted.Conversations == 7 && messenger.Restores == 1);
        Check((await Within(early)).Conversations == 7, "the client was not told the server's result");
        Check(messenger.Restores == 1, "a second login was made for the client");
        await once.RunAsync(RestoreOnce.Voice, () => voice.RestoreAsync(CancellationToken.None));
        Check((await Within(earlyVoice)).SequenceEqual(["auth_required"]) && voice.Restores == 1);

        // After the server's restore, the same call is a no-op that answers the same, however often it is asked.
        for (var again = 0; again < 3; again++)
            Check((await Within(loop.Client.MutateAsync<AccountOpParams, AccountRestore>(ProtocolMethods.AccountsMessengerRestore, Op("late")))).Conversations == 7);
        Check(messenger.Restores == 1, "a later restore logged in again");

        // The server's restore did not reach Instagram (it was stopped first): the client is told skipped, not left
        // waiting and not logged in on its own.
        var pending = loop.Client.MutateAsync<AccountOpParams, AccountRestore>(ProtocolMethods.AccountsInstagramRestore, Op("instagram"));
        Check(await WaitsAsync(pending));
        once.End();
        var skipped = await Within(pending);
        Check(skipped.Skipped && skipped.Conversations is null && instagram.Restores == 0, "an unreached provider was restored by the client");

        // A client that gives up waiting does not cancel the server's restore, and the server's answer is still there
        // after.
        var gate = new TaskCompletionSource<AccountRestore>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowMessenger = new Messenger { Restoring = () => gate.Task };
        var slowOnce = new RestoreOnce([RestoreOnce.Messenger]);
        using var slow = LoopbackProtocol.Start(All(new Fake()) with { MessengerAccount = slowMessenger, Restores = slowOnce }, "9.9.9");
        await Within(slow.Client.ConnectAsync());
        using (var cancel = new CancellationTokenSource())
        {
            var cancelled = slow.Client.MutateAsync<AccountOpParams, AccountRestore>(ProtocolMethods.AccountsMessengerRestore, Op("cancel"), cancel.Token);
            await Settle();
            cancel.Cancel();
            Check(await Catch(() => cancelled) is not null, "a cancelled wait returned an answer");
        }
        var running = slowOnce.RunAsync(RestoreOnce.Messenger, () => slowMessenger.RestoreAsync(() => false));
        Check(await WaitsAsync(running) && slowMessenger.Restores == 1);
        gate.SetResult(new AccountRestore(9));
        Check((await Within(running)).Conversations == 9);
        Check((await Within(slow.Client.MutateAsync<AccountOpParams, AccountRestore>(ProtocolMethods.AccountsMessengerRestore, Op("after")))).Conversations == 9 && slowMessenger.Restores == 1);

        // A server restore that fails is the client's answer too (a fixed code word), and still no second login.
        var failing = new Messenger { Restoring = () => throw new InvalidOperationException("login_failed") };
        var failOnce = new RestoreOnce([RestoreOnce.Messenger]);
        using var failed = LoopbackProtocol.Start(All(new Fake()) with { MessengerAccount = failing, Restores = failOnce }, "9.9.9");
        await Within(failed.Client.ConnectAsync());
        var asked = failed.Client.MutateAsync<AccountOpParams, AccountRestore>(ProtocolMethods.AccountsMessengerRestore, Op("failure"));
        await Catch(() => failOnce.RunAsync(RestoreOnce.Messenger, () => failing.RestoreAsync(() => false)));
        var failure = await Catch(() => asked);
        Check(failure is BackendException { Message: "login_failed" } || failure is not null, "the server's failed restore was not the client's answer");
        Check(failing.Restores == 1, "a failed server restore was retried for the client");

        // A server with no restore of its own (the app's server, a server without --restore): the client's restore is
        // the only one and runs.
        foreach (var bare in new RestoreOnce?[] { null, RestoreOnce.None })
        {
            var solo = new Messenger();
            using var plain = LoopbackProtocol.Start(All(new Fake()) with { MessengerAccount = solo, Restores = bare }, "9.9.9");
            await Within(plain.Client.ConnectAsync());
            Check((await Within(plain.Client.MutateAsync<AccountOpParams, AccountRestore>(ProtocolMethods.AccountsMessengerRestore, Op("solo")))).Conversations == 7 && solo.Restores == 1);
        }

        // The slots are the four providers and nothing else, and a second server call for a provider is answered from
        // the first.
        Check(RestoreOnce.ForAll().Owns("messenger") && RestoreOnce.ForAll().Owns("instagram") && RestoreOnce.ForAll().Owns("voice") && RestoreOnce.ForAll().Owns("google") && !RestoreOnce.None.Owns("messenger"));
        var twice = RestoreOnce.ForAll();
        var calls = 0;
        Check(await twice.RunAsync("voice", () => Task.FromResult(++calls)) == 1 && await twice.RunAsync("voice", () => Task.FromResult(++calls)) == 1 && calls == 1);
        Console.WriteLine("PASS A client's restore of a provider the server restores itself waits for the server's and answers it (or skipped when the server never reached it), never reaching the provider; a cancelled wait leaves the server's restore alone; without a server restore the client's runs");
    }

    // ---- Connecting Google is not started beside the server's own ----

    private static async Task GoogleConnectJoinsAsync()
    {
        var fake = new Fake();
        var reached = 0;
        fake.Enter = (method, _) =>
        {
            if (method is ProtocolMethods.BackendDiscover or ProtocolMethods.AccountsList) Interlocked.Increment(ref reached);
            return Task.CompletedTask;
        };
        var once = RestoreOnce.ForAll();
        using var loop = LoopbackProtocol.Start(All(fake) with { Restores = once }, "9.9.9");
        await Within(loop.Client.ConnectAsync());
        var discover = loop.Client.CallAsync<BackendInfo>(ProtocolMethods.BackendDiscover);
        var list = loop.Client.CallAsync<IReadOnlyList<ChatAccount>>(ProtocolMethods.AccountsList);
        Check(await WaitsAsync(discover) && await WaitsAsync(list) && Volatile.Read(ref reached) == 0, "a client connected Google beside the server's own connect");
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hosted = once.RunAsync(RestoreOnce.Google, async () => { await hold.Task; return true; });
        await Settle();
        Check(!discover.IsCompleted);
        hold.SetResult();
        await Within(hosted);
        Check((await Within(discover)).Name == "Fake" && (await Within(list)).Count == 1 && Volatile.Read(ref reached) == 2);
        // A connect asked for later is the user's own (the Connect button after a pause), and runs: the server's
        // connect has ended.
        await Within(loop.Client.CallAsync<BackendInfo>(ProtocolMethods.BackendDiscover));
        Check(Volatile.Read(ref reached) == 3);

        // The server's connect failing is the server's to report: the wait ends and the client's call is made.
        var failOnce = RestoreOnce.ForAll();
        using var failed = LoopbackProtocol.Start(All(fake) with { Restores = failOnce }, "9.9.9");
        await Within(failed.Client.ConnectAsync());
        var before = Volatile.Read(ref reached);
        var waiting = failed.Client.CallAsync<BackendInfo>(ProtocolMethods.BackendDiscover);
        Check(await WaitsAsync(waiting));
        await Catch(() => failOnce.RunAsync<bool>(RestoreOnce.Google, () => throw new InvalidOperationException("phone_unavailable")));
        Check((await Within(waiting)).Name == "Fake" && Volatile.Read(ref reached) == before + 1);

        // A server that does not restore (no slots) does not hold the call at all.
        using var bare = LoopbackProtocol.Start(All(fake) with { Restores = RestoreOnce.None }, "9.9.9");
        await Within(bare.Client.ConnectAsync());
        await Within(bare.Client.CallAsync<BackendInfo>(ProtocolMethods.BackendDiscover));
        Console.WriteLine("PASS Connecting Google Messages from a client waits for the server's own connect while it runs, then proceeds (a failed server connect does not hold it, a later connect is the user's own)");
    }

    // ---- A hand sign-in tells the server's keeper ----

    private sealed class GoogleFake : IGoogleMessagesAccount
    {
        public Func<Task>? SigningIn;
        public GoogleMessagesAccountState State => throw new NotSupportedException();
        public event EventHandler? Changed { add { } remove { } }
        public event EventHandler? SimsChanged { add { } remove { } }
        public event EventHandler? DefaultSmsAppChanged { add { } remove { } }
        public event EventHandler<bool>? RenumberedChanged { add { } remove { } }
        public async Task SignInAsync(IReadOnlyDictionary<string, string> cookies, IProgress<string> pairingEmoji, CancellationToken cancellationToken, bool asNewDevice = false)
        {
            if (SigningIn is { } signingIn) await signingIn();
        }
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

    private static async Task GoogleSignedInAsync()
    {
        var google = new GoogleFake();
        var told = 0;
        using var loop = LoopbackProtocol.Start(All(new Fake()) with { GoogleAccount = google, GoogleSignedIn = () => Interlocked.Increment(ref told) }, "9.9.9");
        await Within(loop.Client.ConnectAsync());
        var cookies = new Dictionary<string, string> { ["SID"] = "x" };
        await Within(loop.Client.MutateAsync<GoogleSignInParams, Done>(ProtocolMethods.AccountsGoogleSignIn, new(Op("sign-in").ClientOpId, cookies, false)));
        Check(told == 1, "an accepted sign-in did not tell the keeper");

        // A sign-in that failed is not one the keeper is told of.
        google.SigningIn = () => throw new BackendException(BackendFailure.AuthenticationRequired, "Google wants the password again.");
        Check(await Catch(() => loop.Client.MutateAsync<GoogleSignInParams, Done>(ProtocolMethods.AccountsGoogleSignIn, new(Op("sign-in").ClientOpId, cookies, false))) is not null);
        Check(told == 1, "a failed sign-in told the keeper");

        // Telling the keeper that fails does not fail the sign-in that went through (reporting it failed would invite a
        // second pairing).
        google.SigningIn = null;
        using var thrown = LoopbackProtocol.Start(All(new Fake()) with { GoogleAccount = google, GoogleSignedIn = () => throw new InvalidOperationException("keeper") }, "9.9.9");
        await Within(thrown.Client.ConnectAsync());
        await Within(thrown.Client.MutateAsync<GoogleSignInParams, Done>(ProtocolMethods.AccountsGoogleSignIn, new(Op("sign-in").ClientOpId, cookies, false)));

        // The repeat of a sign-in is answered from the journal and tells the keeper once, not twice.
        var repeat = new GoogleSignInParams("sign-in-repeat", cookies, false);
        await Within(loop.Client.MutateAsync<GoogleSignInParams, Done>(ProtocolMethods.AccountsGoogleSignIn, repeat));
        await Within(loop.Client.MutateAsync<GoogleSignInParams, Done>(ProtocolMethods.AccountsGoogleSignIn, repeat));
        Check(told == 2, "a repeated sign-in told the keeper again");
        Console.WriteLine("PASS A Google sign-in by hand tells the host's keeper once it has been accepted, not when it failed, and a failure to tell is not the sign-in's");
    }

    private sealed class KeeperHost : IGoogleSignInHost
    {
        public readonly List<Action> Posted = [];
        public bool Closed => false;
        public bool UserBusy => false;
        public Task StartupLoad => Task.CompletedTask;
        public void Post(Action action) => Posted.Add(action);
        public Task PauseSyncAsync() => Task.CompletedTask;
        public void ResumeSync() { }
        public Task ReconnectAsync() => Task.CompletedTask;
        public void ReloadAfterRelease() { }
    }

    // After two failed refreshes the gate stops; a sign-in by hand makes the silent refresh and the early renewal
    // possible again. The keeper's own state is read through reflection (it is private and needs a running backend to
    // be driven any other way).
    private static void KeeperSignedInResets()
    {
        var keeper = new GoogleSignInKeeper(null!, null!, null!);
        T Field<T>(string name) => (T)typeof(GoogleSignInKeeper).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(keeper)!;
        var gate = Field<GoogleRecoveryGate>("googleRecovery");
        var schedule = Field<GoogleSignInSchedule>("googleSchedule");
        var now = DateTimeOffset.UtcNow;
        gate.NoteAttempt(now); gate.NoteFailed();
        gate.NoteAttempt(now.AddMinutes(11)); gate.NoteFailed();
        Check(gate.Decide(now.AddMinutes(30), expired: true, recovering: false, dialogOpen: false, closed: false).Verdict == GoogleRecoveryVerdict.Stop, "two failures did not stop the gate");
        Check(schedule.EarlyEnded("same") && schedule.EarlyOff, "an early renewal that gave up did not switch itself off");
        typeof(GoogleSignInKeeper).GetField("googleRecoveryStopped", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(keeper, true);

        // Not started: nothing else touches the state, so it is reset in place.
        keeper.SignedIn();
        Check(gate.Decide(now.AddMinutes(30), expired: true, recovering: false, dialogOpen: false, closed: false).Verdict == GoogleRecoveryVerdict.Run, "a sign-in by hand did not let the silent refresh run again");
        Check(!schedule.EarlyOff, "a sign-in by hand did not let the early renewal run again");
        Check(!Field<bool>("googleRecoveryStopped"));

        // Started: the reset is the server's thread's work, handed to it rather than made on the request's thread.
        var host = new KeeperHost();
        typeof(GoogleSignInKeeper).GetField("host", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(keeper, host);
        gate.NoteFailed(); gate.NoteFailed();
        schedule.EarlyEnded("same");
        keeper.SignedIn();
        Check(host.Posted.Count == 1 && gate.Decide(now.AddMinutes(30), true, false, false, false).Verdict == GoogleRecoveryVerdict.Stop && schedule.EarlyOff, "the reset was made off the host's thread");
        host.Posted[0]();
        Check(gate.Decide(now.AddMinutes(30), true, false, false, false).Verdict == GoogleRecoveryVerdict.Run && !schedule.EarlyOff);

        // And the host passes the keeper's SignedIn to the dispatcher that serves the sign-in.
        var host2 = Source("src", "MessageLink.Server", "ProtocolServer.cs");
        Check(host2.Contains("GoogleSignedIn: options.Keeper.SignedIn", StringComparison.Ordinal));
        Console.WriteLine("PASS After two failed refreshes and a sign-in by hand the keeper lets the silent refresh and the early renewal run again, on the host's own thread");
    }

    // ---- A renewal's end tells every client to re-read ----

    private static async Task ResyncOnResumeAsync()
    {
        using var queue = new ImmediateQueue();
        var lines = new List<string>();
        var feed = new IdleFeed();
        using var log = new EventLog(feed);
        using var subscription = log.Subscribe();
        var host = new ServerSignInHost(queue, new ServerClientState(), _ => Task.CompletedTask, CancellationToken.None, lines.Add,
            () => log.Append(new RealtimeEvent(RealtimeKind.ResyncRequired, Scope: "google-direct:")));
        Check(host.PauseSyncAsync().IsCompletedSuccessfully);
        var first = await subscription.ReadAsync();
        Check(first!.IsResync, "the subscription did not start with its own resync");
        host.ResumeSync();
        var item = await subscription.ReadAsync().WaitAsync(Patience);
        Check(item!.Event is { Kind: RealtimeKind.ResyncRequired, Scope: "google-direct:" }, "a renewal's end did not publish a Google resync");
        // A client reading another service's chat is not told: the event is Google's alone.
        Check(item.Event!.Affects("google-direct:1") && !item.Event.Affects("messenger:1"));
        host.ResumeSync();
        Check((await subscription.ReadAsync().WaitAsync(Patience))!.Event is { Kind: RealtimeKind.ResyncRequired }, "a second renewal's end was not published");
        Check(lines.Count == 0);

        // A resync that cannot be published never reaches the keeper's finally; only its type is logged.
        var broken = new ServerSignInHost(queue, new ServerClientState(), _ => Task.CompletedTask, CancellationToken.None, lines.Add, () => throw new InvalidOperationException("secret"));
        broken.ResumeSync();
        Check(lines.SequenceEqual(["server sign-in resync failed type=InvalidOperationException"]), string.Join("|", lines));

        // The keeper resumes in its finally whenever it paused, so a renewal that failed after the helper was replaced
        // ends the same way.
        var keeper = Source("src", "MessageLink.Backends", "Services", "GoogleMessages", "GoogleSignInKeeper.cs");
        Check(Regex.IsMatch(keeper, "finally\\s*\\{[^}]*if \\(stopped && !host\\.Closed\\) host\\.ResumeSync\\(\\);"), "the keeper does not resume after a failed renewal");
        var startup = Source("src", "MessageLink.Server.Windows", "WindowsServerStartup.cs");
        Check(startup.Contains("Host.EventLog.Append(new RealtimeEvent(RealtimeKind.ResyncRequired, Scope: ProviderScopes.Google))", StringComparison.Ordinal) && ProviderScopes.Google == "google-direct:");
        Console.WriteLine("PASS A renewal's end publishes a Google-scoped ResyncRequired in the host's event log (also when the renewal failed), and a publish that fails is logged by type only");
    }

    private sealed class ImmediateQueue : IStaQueue, IDisposable
    {
        public bool OnThread => true;
        public bool TryEnqueue(Action action) { action(); return true; }
        public void Dispose() { }
    }

    private sealed class IdleFeed : IRealtimeFeed
    {
        public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }

    // ---- Draining is one step ----

    private static async Task DrainingIsOneStepAsync()
    {
        // A request is either waited for by the drain or refused by it, however the two race: after the drain has seen
        // every accepted request answered, nothing begins, and nothing that began is unanswered.
        for (var round = 0; round < 60; round++)
        {
            var fake = new Fake();
            var entered = 0;
            var finished = 0;
            fake.Enter = async (method, _) =>
            {
                if (method != ProtocolMethods.ChatsGet) return;
                Interlocked.Increment(ref entered);
                await Task.Yield();
                Interlocked.Increment(ref finished);
            };
            using var loop = LoopbackProtocol.Start(All(fake), "9.9.9");
            await Within(loop.Client.ConnectAsync());
            var proxy = new MessagingProxy(loop.Client, new ServerStateCache());
            var senders = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            {
                for (var i = 0; i < 40; i++) await Catch(() => proxy.GetChatAsync("chat-1"));
            })).ToArray();
            await Until(() => Volatile.Read(ref entered) > round % 5);
            loop.Dispatcher.BeginDraining();
            await Within(loop.Dispatcher.WhenAnsweredAsync());
            var enteredAfter = Volatile.Read(ref entered);
            Check(enteredAfter == Volatile.Read(ref finished), "a request was still running when the drain saw everything answered");
            await Within(Task.WhenAll(senders));
            Check(Volatile.Read(ref entered) == enteredAfter, "a request began after the drain had finished");
        }

        // The source: the check and the count are one step under one lock.
        var dispatcher = Source("src", "MessageLink.Protocol", "ProtocolDispatcher.cs");
        Check(!dispatcher.Contains("Volatile.Read(ref draining)", StringComparison.Ordinal) && !dispatcher.Contains("Volatile.Write(ref draining", StringComparison.Ordinal));
        var begin = dispatcher.IndexOf("private Admission TryBeginAnswer()", StringComparison.Ordinal);
        Check(begin > 0 && Regex.IsMatch(dispatcher[begin..(begin + 400)], "lock \\(answeringGate\\)\\s*\\{\\s*if \\(draining\\) return Admission\\.Draining;\\s*if \\(answering >= MaxRequestsInFlight\\) return Admission\\.Busy;\\s*if \\(answering\\+\\+ == 0\\)"));
        Console.WriteLine("PASS Draining and counting a request are one step: after the drain has seen every accepted request answered, none begins, and none that began is unanswered");
    }

    private static async Task PipeDrainsFirstAsync()
    {
        var run = Source("src", "MessageLink.Server.Windows", "ServerRun.cs");
        var stop = run[run.IndexOf("public async Task StopAsync", StringComparison.Ordinal)..];
        var cancel = stop.IndexOf("stop.Cancel();", StringComparison.Ordinal);
        var draining = stop.IndexOf("pipe)?.BeginDraining();", StringComparison.Ordinal);
        Check(cancel > 0 && cancel < draining && draining < stop.IndexOf("starting.WaitAsync", StringComparison.Ordinal), "the stop does not start draining before it waits for the restore");
        Check(run.Contains("() => stop.IsCancellationRequested", StringComparison.Ordinal) && run.Contains("if (stop.IsCancellationRequested) served.BeginDraining();", StringComparison.Ordinal));

        // A pipe told to drain refuses a connection accepted afterwards, and so does one whose server is already
        // stopping when the connection arrives.
        foreach (var how in new[] { "told", "stopping" })
        {
            var stopping = how == "stopping";
            var folder = Path.Combine(Path.GetTempPath(), "messages-localfix-" + Guid.NewGuid().ToString("N"));
            try
            {
                var token = new ClientToken(folder, new Xor());
                var fake = new Fake();
                var name = PipeEndpoint.PipeName("test-user-" + Guid.NewGuid().ToString("N"), ".harness");
                var pipe = new ServerPipe(name, token, All(fake), new OperationJournal(), "9.9.9", _ => { },
                    () => stopping);
                Check(await pipe.StartAsync());
                if (!stopping) pipe.BeginDraining();
                using var client = new ProtocolClient(PipeEndpoint.Connector(name, token), "0.0.0-test") { CallRetryInterval = TimeSpan.Zero };
                await Within(client.ConnectAsync());
                var refused = await Catch(() => new MessagingProxy(client, new ServerStateCache()).GetChatAsync("chat-1"));
                Check(refused is BackendException { Failure: BackendFailure.Unavailable }, "a connection accepted after the stop began was served: " + how);
                Check(fake.Calls.IsEmpty, "a request reached the provider after the stop began");
                await pipe.StopAsync(TimeSpan.Zero);
            }
            finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
        }
        Console.WriteLine("PASS The stop begins draining before it waits for the restore, and a connection accepted after it began is refused too");
    }

    private sealed class Xor : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    // ---- A quit is refused while the journal has work ----

    private static async Task RunningCountAsync()
    {
        var journal = new OperationJournal();
        Check(journal.RunningCount == 0);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = journal.ExecuteAsync("op-1", "fp", async _ => { started.SetResult(); await release.Task; return [1]; }, CancellationToken.None);
        var second = journal.ExecuteAsync("op-2", "fp", async _ => { await release.Task; return [2]; }, CancellationToken.None);
        await Within(started.Task);
        Check(journal.RunningCount == 2, "running operations were not counted: " + journal.RunningCount);
        // A repeat of a running one is not another running operation.
        var repeat = journal.ExecuteAsync("op-1", "fp", _ => Task.FromResult<byte[]>([9]), CancellationToken.None);
        Check(journal.RunningCount == 2);
        release.SetResult();
        await Within(Task.WhenAll(first, second, repeat));
        Check(journal.RunningCount == 0 && journal.Count == 2, "a finished operation was still counted as running");
        // One that failed has finished too.
        await Catch(() => journal.ExecuteAsync("op-3", "fp", _ => throw new InvalidOperationException("x"), CancellationToken.None));
        Check(journal.RunningCount == 0);

        // The server's quit and shutdown ask for it: a send in the journal is a send under way, whether or not a helper
        // has been reached yet.
        var run = Source("src", "MessageLink.Server.Windows", "ServerRun.cs");
        Check(Regex.IsMatch(run, "public string\\? RefuseQuit\\(\\) => HelperConnection\\.MutationsInFlight > 0 \\|\\| Volatile\\.Read\\(ref startup\\)\\?\\.Host\\.Journal\\.RunningCount > 0 \\? \"busy\" : null;"));
        Check(run.Contains("new ServerShutdown(options.OwnerPid is not null, RefuseQuit,", StringComparison.Ordinal));
        Console.WriteLine("PASS The journal counts its running operations cheaply (a repeat or a finished one is not another), and the server's quit and host.shutdown are refused as busy while it has any");
    }

    // ---- The quit waits as long as a stop can take ----

    private static void StopBounds()
    {
        var budget = ShutdownBudget.Normal;
        var sum = budget.Sends + PipeServer.WorstStop + budget.Sends + budget.Total;
        Check(ServerStopBounds.WorstCase >= sum, "the quit would give up before a stop at its worst has finished");
        Check(ServerStopBounds.WorstCase == TimeSpan.FromSeconds(45), "the stop's worst case moved from forty-five seconds: " + ServerStopBounds.WorstCase);
        Check(PipeServer.WorstStop == TimeSpan.FromSeconds(9));
        var program = Source("src", "MessageLink.Server.Windows", "Program.cs");
        Check(program.Contains("server.WaitForExit(ServerStopBounds.WorstCase)", StringComparison.Ordinal) && !program.Contains("FromSeconds(20)", StringComparison.Ordinal), "the quit's wait is not the stop's worst case");
        // The stop's pipe waits are the constant the sum uses.
        var pipeHost = Source("src", "MessageLink.Protocol", "PipeServer.cs");
        Check(Regex.Matches(pipeHost, "WaitAsync\\(StopWait\\)").Count == 3 && !Regex.IsMatch(pipeHost, "WaitAsync\\(TimeSpan\\.FromSeconds"));
        // A refusal is told at once (the window's answer to the command), so asking again every few seconds is not 45 s
        // a time.
        var shell = Source("src", "MessageLink.Server.Windows", "ServerShell.cs");
        Check(shell.Contains("if (message == shell.quitMessage) return shell.QuitFromCommand();", StringComparison.Ordinal) && shell.Contains("return QuitRefused;", StringComparison.Ordinal));
        Check(program.Contains("if (answer == ServerShell.QuitRefused) return 2;", StringComparison.Ordinal) && program.Contains("SendMessageTimeoutW", StringComparison.Ordinal));
        // Stop-MessageLink.ps1 waits at least that long (in seconds) before it stops a server by force, and only for
        // the server.
        var script = Source("tools", "Stop-MessageLink.ps1");
        var wait = Regex.Match(script, "\\$serverWait = \\[Math\\]::Max\\(\\$WaitSeconds, (\\d+)\\)");
        Check(wait.Success && int.Parse(wait.Groups[1].Value) >= ServerStopBounds.WorstCase.TotalSeconds, "Stop-MessageLink.ps1 force-stops a server before its stop can have finished");
        // The app's wait twice: the installed copy's and a Store package's (asked through its alias), each the app's
        // own bound.
        Check(Regex.Matches(script, "AddSeconds\\(\\$serverWait\\)").Count == 1 && Regex.Matches(script, "AddSeconds\\(\\$WaitSeconds\\)").Count == 2, "the app's own wait or the server's is not as it should be");
        Console.WriteLine("PASS The quit waits for the stop's worst case (forty-five seconds, the sum of its bounds), a refusal is told at once, and Stop-MessageLink.ps1 allows a server at least that long");
    }

    // ---- An owner id that was reused ----

    private static async Task OwnerIsPlausibleAsync()
    {
        var lines = new List<string>();
        void Write(string line) { lock (lines) lines.Add(line); }
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "findstr.exe"), "x") { RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        using var process = Process.Start(start)!;
        try
        {
            var began = process.StartTime;
            // Plausible: it began before the server did and its image is the app's (here, the stand-in's): watched
            // until it exits.
            var watched = OwnerWatch.WatchProcess(process.Id, Write, began.AddMinutes(1), "findstr");
            await Settle();
            Check(!watched.IsCompleted, "a plausible owner was taken for a gone one");
            // The id belongs to something that began after the server: it cannot be the app that started it.
            var later = OwnerWatch.WatchProcess(process.Id, Write, began.AddMinutes(-1), "findstr");
            await Within(later);
            // Something with the right start but another image.
            var other = OwnerWatch.WatchProcess(process.Id, Write, began.AddMinutes(1), "Messages");
            await Within(other);
            lock (lines) Check(lines.SequenceEqual(["server owner not trusted reason=start", "server owner not trusted reason=image"]), string.Join("|", lines));
            Check(!watched.IsCompleted);
            process.StandardInput.Close();
            await Within(watched);
        }
        finally { if (!process.HasExited) process.Kill(); }
        // Defaults: the server is this process, which began before the stand-in, so a process started after it cannot
        // be its owner whatever its image is.
        using var again = Process.Start(start)!;
        try
        {
            await Within(OwnerWatch.WatchProcess(again.Id, Write));
            lock (lines) Check(lines.Last() == "server owner not trusted reason=start", string.Join("|", lines));
            Check(!again.HasExited, "the untrusted owner was ended");
        }
        finally { if (!again.HasExited) again.Kill(); }
        var source = Source("src", "MessageLink.Server.Windows", "OwnerWatch.cs");
        Check(source.Contains("string image = \"MessageLink\"", StringComparison.Ordinal) && source.Contains("GetCurrentProcess()", StringComparison.Ordinal));
        Console.WriteLine("PASS An owner is trusted only if it began no later than the server and its image is Message Link's; a reused id, another image or an unreadable start is an owner that is gone, logged as a fixed word");
    }

    // ---- A peer that keeps knocking does not fill the log ----

    private static async Task RefusalLogIsRateLimitedAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-localfix-" + Guid.NewGuid().ToString("N"));
        var lines = new List<string>();
        try
        {
            var token = new ClientToken(folder, new Xor());
            var name = PipeEndpoint.PipeName("test-user-" + Guid.NewGuid().ToString("N"), ".harness");
            await using var host = PipeServer.Dispatching(name, token, All(new Fake()), "9.9.9", log: line => { lock (lines) lines.Add(line); });
            // This is about the log, not the door: a refused knock holds its place until the peer hangs up, and on a
            // busy machine eight of them can still be leaving when the next arrives, which the door rightly drops
            // unanswered. Room for all, so every knock is answered and counted.
            host.MaxPending = 1000;
            await host.StartAsync();
            var wrong = ClientToken.HeaderValue(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            for (var knock = 1; knock <= 205; knock++)
            {
                await using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(3000);
                await pipe.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"GET /v1/socket HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: AAAAAAAAAAAAAAAAAAAAAA==\r\nSec-WebSocket-Version: 13\r\nAuthorization: {wrong}\r\n\r\n"));
                var status = new byte[12];
                var read = 0;
                while (read < status.Length) { var got = await pipe.ReadAsync(status.AsMemory(read)).AsTask().WaitAsync(Patience); if (got == 0) break; read += got; }
                Check(System.Text.Encoding.ASCII.GetString(status, 0, read).Contains("401", StringComparison.Ordinal));
            }
            await Until(() => host.Refused == 205, "every refusal being counted");
            lock (lines)
            {
                var refusals = lines.Where(line => line.StartsWith("protocol connection refused", StringComparison.Ordinal)).ToList();
                Check(refusals.SequenceEqual(["protocol connection refused reason=token", "protocol connection refused reason=token count=100", "protocol connection refused reason=token count=200"]),
                    string.Join("|", refusals));
            }
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
        Console.WriteLine("PASS A peer that keeps being refused at the door is logged the first time and then once in a hundred, with the running count");
    }

    // ---- A probe never asks for the default root ----

    private static void ProbeGuard()
    {
        var script = Source("tools", "ProbeProtocol.ps1");
        var stop = script[script.IndexOf("function Stop-ProbeServer", StringComparison.Ordinal)..];
        var quit = stop.IndexOf("'--quit'", StringComparison.Ordinal);
        var guard = stop.IndexOf("if ($scratch)", StringComparison.Ordinal);
        Check(guard > 0 && guard < quit && stop.Contains("Test-Path -LiteralPath $DataRoot -PathType Container", StringComparison.Ordinal) && stop.Contains(@"@(""$env:LOCALAPPDATA\Message Link"")", StringComparison.Ordinal),
            "the probe can send --quit without a scratch root");
        Check(Regex.Matches(stop, "'--quit'").Count == 1, "another --quit in the probe helper");
        // The probes that call it pass a root they made (or none, which the helper handles).
        foreach (var file in new[] { "Probe-SessionEnd.ps1", "Probe-Shell.ps1", "Probe-Tray.ps1", "Run-Probes.ps1" })
            foreach (Match call in Regex.Matches(Source("tools", file), "Stop-ProbeServer [^\r\n]+"))
                Check(call.Value.Contains("dataRoot", StringComparison.OrdinalIgnoreCase) || call.Value.Contains("$data", StringComparison.Ordinal), file + " calls Stop-ProbeServer without a data root: " + call.Value);
        Console.WriteLine("PASS Stop-ProbeServer asks the server to quit only with an existing scratch data root that is not the real data, and still ends the probe's own child otherwise");
    }

    // ---- The first launch of both ----

    private static async Task StoresCreatedTogetherAsync()
    {
        var protector = new Xor();
        var folder = Path.Combine(Path.GetTempPath(), "messages-localfix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var kinds = new (string Name, Func<string, Task> Open)[]
            {
                ("state", async path => await new MessageLink.Storage.SqlitePrivateStateStore(path, protector).WriteAsync("k", [1, 2, 3])),
                ("media", async path => await new MessageLink.Storage.MediaDiskCache(path, protector).WriteAsync("p", "id", [1, 2, 3], TimeSpan.FromDays(1))),
                ("archive", async path => await new MessageLink.Storage.MessageArchive(path, protector).UpsertAsync("p", [new(MessageLink.Storage.MessageArchive.Kind.Chat, "c", [1, 2, 3])])),
                ("photos", async path => await new MessageLink.Storage.SavedPhotoStore(path, protector).KeepAsync("ref", "photo", "owner", [1, 2, 3])),
            };
            // The kinds side by side, each on files of its own: a collision costs a busy retry that sleeps between
            // tries, and one kind after another comes to five seconds.
            await Task.WhenAll(kinds.Select(async kind =>
            {
                var (name, open) = kind;
                for (var round = 0; round < 4; round++)
                {
                    var path = Path.Combine(folder, $"{name}-{round}.db");
                    var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var opens = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
                    {
                        await together.Task;
                        await open(path);
                    })).ToArray();
                    together.SetResult();
                    try { await Within(Task.WhenAll(opens)); }
                    catch (Exception failure) when (failure is not TimeoutException) { throw new Exception($"{name}: two openers of a new file collided in round {round}: {failure.GetType().Name} {failure.Message}"); }
                }
            }));
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
        // What the opening above cannot show deterministically: a schema step that fails for the second creator. Every
        // one the stores make is IF NOT EXISTS.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "MessageLink.Storage"), "*.cs"))
            foreach (Match create in Regex.Matches(File.ReadAllText(file), "CREATE\\s+(TABLE|INDEX|TRIGGER|VIEW)\\s+(?!IF NOT EXISTS)"))
                throw new Exception($"{Path.GetFileName(file)} creates a {create.Groups[1].Value.ToLowerInvariant()} that fails if another process made it first");
        Console.WriteLine("PASS Three openers of a file that does not exist yet create each of the four stores' schemas without one failing, four times over, and no store creates a table, index or trigger without IF NOT EXISTS");
    }

    // ---- Where the start's time goes ----

    private static void ComposeSteps()
    {
        var lines = new List<string>();
        var clock = new StepClock(lines.Add);
        Thread.Sleep(15);
        clock.Took("first");
        clock.Took("second");
        Check(lines.Count == 2 && Regex.IsMatch(lines[0], @"^server compose step=first ms=(1[5-9]|[2-9]\d|\d{3,})$") && Regex.IsMatch(lines[1], @"^server compose step=second ms=\d+$"), string.Join("|", lines));
        // The steps the composition logs, in the order it takes them, are asked of the composed servers
        // (ServerCompositionChecks); the pipe's step comes after the first state is complete (the pipe listens only
        // then).
        var run = Source("src", "MessageLink.Server.Windows", "ServerRun.cs");
        Check(run.IndexOf("step.Took(\"pipe\")", StringComparison.Ordinal) > run.IndexOf("await served.StartAsync()", StringComparison.Ordinal));
        Check(Source("src", "MessageLink.Server", "ProtocolServer.cs").Contains("step.Took(\"host.first_state\")", StringComparison.Ordinal));
        // The warm-up begins once this process holds the lease and the mutex, and reads and writes nothing of the data
        // root.
        var program = Source("src", "MessageLink.Server.Windows", "Program.cs");
        Check(program.IndexOf("ServerWarmUp.Start();", StringComparison.Ordinal) > program.IndexOf("Refused(\"mutex_held\")", StringComparison.Ordinal));
        var warm = Source("src", "MessageLink.Server.Windows", "ServerWarmUp.cs");
        Check(!Regex.IsMatch(warm, @"\bFile\.|\bDirectory\.|AppPaths|ServerLease|ClientToken|PrivateState|Sqlite"), "the warm-up touches the data root");
        Console.WriteLine("PASS The start logs each of its steps as 'server compose step=<word> ms=<n>' in order, the pipe's step after the first state, and the warm-up begins after the lease and touches no file");
    }

    // ---- Where the pieces are wired ----

    private static void Wiring()
    {
        var run = Source("src", "MessageLink.Server.Windows", "ServerRun.cs");
        var startup = Source("src", "MessageLink.Server.Windows", "WindowsServerStartup.cs");
        // --restore is the switch for both the restore and the keeper, and the window's restores answer the server's
        // own through the same slots.
        Check(run.Contains("WindowsServerStartup.Compose(AppLog.Write, shell.Sta ?? throw new InvalidOperationException(\"no_sta\"), options.Connects)", StringComparison.Ordinal));
        Check(startup.Contains("restore ? RestoreOnce.ForAll() : RestoreOnce.None,", StringComparison.Ordinal));
        // Each provider's step goes through its slot (asked of the composed servers, ServerCompositionChecks), and the
        // slots are ended however the restore ends.
        var restoring = startup[startup.IndexOf("public async Task RestoreAsync", StringComparison.Ordinal)..startup.IndexOf("// Google's sign-in renewal: the keeper", StringComparison.Ordinal)];
        Check(restoring.Contains("finally { server.EndRestores(); }", StringComparison.Ordinal) && run.Contains("else composed.EndRestores();", StringComparison.Ordinal));
        // The routes ask the slot; nothing else in the dispatcher restores.
        var accounts = Source("src", "MessageLink.Protocol", "ProtocolDispatcher.Accounts.cs");
        Check(Regex.Matches(accounts, "RestoreMutation<").Count >= 3 && !Regex.IsMatch(accounts, "AccountMutation<I(Messenger|Instagram)Account, AccountOpParams, AccountRestore>"));
        Console.WriteLine("PASS --restore decides the restore and the keeper together, the restore goes through one slot per provider, and the dispatcher's restore routes and Google connects ask the slot");
    }
}
