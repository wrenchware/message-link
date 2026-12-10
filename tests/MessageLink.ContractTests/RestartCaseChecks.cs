using System.Collections.Concurrent;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Helpers;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;

// Restart, recovery and health for the four services a helper serves, as a client sees them. Each check drives the real
// backend through its helper slot's launcher, with stand-in helpers and a saved session in a scratch folder; no
// process, account or service is reached. Where the services agree a rule is one table, with a column per service, and
// the cells record what each service answers today, differences included.
internal static class RestartCaseChecks
{
    public static async Task RunAsync()
    {
        var live = HelperConnection.LiveCount;
        await RefusalsAndHealthAsync();
        await InstagramRefusedSendAsync();
        await RestartIsTheLaunchResumeAsync();
        await MessengerHistoryStallAsync();
        await MessengerStallBesideSendAsync();
        await HelpersListedByScopeAsync();
        await MessengerNeverTurnsOnEncryptedAsync();
        await GoogleOutOfDateHelperAsync();
        await ServerRestarterRoutesAsync();
        await KeeperRenewalRefusesRestartAsync();
        await Until(() => HelperConnection.LiveCount == live, "the checks' helpers closing");
        Console.WriteLine("PASS The restart case checks leave no helper they started running");
    }

    // The states a restart can be asked in, each reached the way the product reaches it.
    internal enum State
    {
        // Connected from the saved session, as launch connects.
        Connected,
        // Nothing saved: never signed in here.
        NeverSignedIn,
        // Never signed in, then the host's shutdown.
        NeverSignedInShutDown,
        // Connected, then the host's shutdown (BackendShutdown's stop for that service).
        ShutDown,
        // Connected, then signed out.
        SignedOut,
        // A restart whose sign-in to the service has not answered yet.
        RestartUnderWay,
        // The same restart, and the host's shutdown meanwhile.
        ShutDownDuringRestart,
        // A restart whose saved sign-in the service refused.
        SignInRefused,
        // Connected, then the helper stopped by itself, and its recovery has not started anything yet.
        Recovering,
    }

    private static readonly string[] Services = ["google", "messenger", "instagram", "voice"];

    // Restart's refusal ("" when it may run), the account's health (state, then its reason) and a send's answer, as each
    // service answers. The send is "sends", "waits" (reconnecting, held until it connects) or "sign_in" (refused until the
    // person signs in), each in one wording per state; Google Messages keeps its phone and pairing sentences, so its
    // column is "-". Where the services still differ:
    // - Google's health has no gave-up state, and says its phone is out of reach whatever stopped it.
    // - A recovery under way refuses a Restart for Messenger, Instagram and Voice. Google has no recovery of its own to
    //   refuse for: its realtime loop reconnects.
    // - During a restart Voice says reconnecting where the others say busy, since its restart owns the account's
    //   recovery and takes no start lock.
    // - Voice answers not_started for a number no longer listed (shut down or signed out).
    private static readonly (State State, string[] Refusal, string[] Health, string[] Send)[] Table =
    [
        (State.Connected, ["", "", "", ""], ["Connected", "Connected", "Connected", "Connected"], ["-", "sends", "sends", "sends"]),
        (State.NeverSignedIn, ["not_signed_in", "not_signed_in", "not_signed_in", "not_started"], ["NotSetUp", "NotSetUp", "NotSetUp", "NotSetUp"],
            ["-", "sign_in", "sign_in", "sign_in"]),
        (State.NeverSignedInShutDown, ["not_signed_in", "not_signed_in", "not_signed_in", "not_started"], ["NotSetUp", "NotSetUp", "NotSetUp", "NotSetUp"],
            ["-", "sign_in", "sign_in", "sign_in"]),
        (State.ShutDown, ["closing", "closing", "closing", "not_started"], ["Reconnecting:phone_unavailable", "GaveUp", "GaveUp", "GaveUp"],
            ["-", "sign_in", "sign_in", "sign_in"]),
        (State.SignedOut, ["not_signed_in", "not_signed_in", "not_signed_in", "not_started"], ["NotSetUp", "NotSetUp", "NotSetUp", "NotSetUp"],
            ["-", "sign_in", "sign_in", "sign_in"]),
        (State.RestartUnderWay, ["busy", "busy", "busy", "reconnecting"], ["Reconnecting:phone_unavailable", "Reconnecting", "Reconnecting", "Reconnecting"],
            ["-", "waits", "waits", "waits"]),
        (State.ShutDownDuringRestart, ["closing", "closing", "closing", "not_started"], ["Reconnecting:phone_unavailable", "GaveUp", "GaveUp", "GaveUp"],
            ["-", "sign_in", "sign_in", "sign_in"]),
        (State.SignInRefused, ["needs_sign_in", "needs_sign_in", "needs_sign_in", "needs_sign_in"],
            ["WaitsOnSignIn:sign_in_expired", "WaitsOnSignIn:signed_out", "WaitsOnSignIn:signed_out", "WaitsOnSignIn:signed_out"], ["-", "sign_in", "sign_in", "sign_in"]),
        (State.Recovering, ["", "reconnecting", "reconnecting", "reconnecting"], ["Reconnecting:phone_unavailable", "Reconnecting", "Reconnecting", "Reconnecting"],
            ["-", "waits", "waits", "waits"]),
    ];

    private static async Task RefusalsAndHealthAsync()
    {
        Check(Table.Select(row => row.State).SequenceEqual(Enum.GetValues<State>()));
        var wrong = new List<string>();
        foreach (var (state, refusals, healths, sends) in Table)
            for (var column = 0; column < Services.Length; column++)
            {
                await using var rig = await ServiceRig.CreateAsync(Services[column]);
                await rig.ReachAsync(state);
                var refusal = rig.Target.Refusal() ?? "";
                var health = Describe(rig.Health);
                var send = Describe(await rig.SendPermissionAsync(), rig.Service);
                // A conversation's read, asked while the account can't take it, answers as its send does.
                var read = send is "waits" or "sign_in" ? Describe(await ReadFailureAsync(rig.ReadAsync()), rig.Service) : send;
                // A restart asked through Connection health is refused with exactly that code, and nothing is stopped.
                var asked = await Within(new HelperRestarts(TimeProvider.System, _ => { }).RunAsync(rig.Scope, rig.Target, settle: true, force: false, token: null));
                var answered = asked.Outcome == "refused" ? asked.Code ?? "" : "";
                if (refusal != refusals[column] || health != healths[column] || send != sends[column] || read != send || answered != refusal)
                    wrong.Add($"{state} {Services[column]}: refusal={refusal} health={health} send={send} read={read} asked={asked.Outcome}/{asked.Code}");
            }
        Check(wrong.Count == 0, string.Join("; ", wrong));
        Console.WriteLine("PASS Each service's restart refusal, account health and send answer in each state is the one the case table records");
    }

    // A send's answer as the table records it, checked against the one wording each state has.
    private static string Describe(SendPermission? permission, ServiceTag? service)
    {
        if (permission is null || service is null) return "-";
        if (permission.Allowed) return "sends";
        var text = permission.Reason.Text;
        return permission.Pending && text == $"{service.Name} is reconnecting." ? "waits"
            : !permission.Pending && text == $"{service.Name} is not connected. Sign in to {service.Name} in Settings." ? "sign_in"
            : $"other({permission.Pending}:{text})";
    }

    // A read's failure as the table records a send's answer: "waits" (NotReady, reconnecting) or "sign_in"
    // (AuthenticationRequired, sign in), in the same wording.
    private static string Describe(Exception? failure, ServiceTag? service)
    {
        if (service is null) return "-";
        if (failure is not MessageLink.Core.Backend.BackendException { } said) return $"other({failure?.GetType().Name})";
        var text = said.Message;
        return said.Failure == MessageLink.Core.Backend.BackendFailure.NotReady && text == $"{service.Name} is reconnecting." ? "waits"
            : said.Failure == MessageLink.Core.Backend.BackendFailure.AuthenticationRequired
                && text == $"{service.Name} is not connected. Sign in to {service.Name} in Settings." ? "sign_in"
            : $"other({said.Failure}:{text})";
    }

    private static async Task<Exception?> ReadFailureAsync(Task read)
    {
        try { await read.WaitAsync(TimeSpan.FromSeconds(5)); return null; }
        catch (Exception failure) { return failure; }
    }

    // A Restart from a connected account starts exactly one new helper, asks it exactly what launch asked the first
    // (the saved-session resume, with one sign-in), closes the old one, and never pairs, renews or opens a browser.
    private static async Task RestartIsTheLaunchResumeAsync()
    {
        string[] never = ["pair.start", "pair.finish", "reauthenticate", "cookies.replace", "ui.encrypted"];
        foreach (var service in Services)
        {
            await using var rig = await ServiceRig.CreateAsync(service);
            await rig.ReachAsync(State.Connected);
            var launch = rig.Asked(0);
            var refreshes = rig.BrowserRefreshes;
            Check(await Within(rig.Target.RestartAsync(force: false)) is null, service);
            Check(rig.Started == 2 && rig.Exited(0) && !rig.Exited(1), service);
            var restart = rig.Asked(1);
            Check(restart.SequenceEqual(launch), $"{service}: launch=[{string.Join(",", launch)}] restart=[{string.Join(",", restart)}]");
            Check(restart.Count(method => method == rig.SignInMethod) == 1 && !restart.Intersect(never).Any() && rig.BrowserRefreshes == refreshes, service);
            Check(Describe(rig.Health) == "Connected" && rig.Target.Refusal() is null, service);
        }
        Console.WriteLine("PASS Every service's restart asks one new helper what launch asked, signs in once, and never pairs, renews or opens a browser");
    }

    // A Messenger helper that says its history stalled is restarted from the saved session once: the new helper is
    // connected before Connected and the conversations it lists are announced, a second stall inside the recovery budget
    // restarts nothing.
    private static async Task MessengerHistoryStallAsync()
    {
        await using var rig = new MessengerRig { Chats = ["synthetic-chat"] };
        Directory.CreateDirectory(rig.Root);
        await rig.BuildAsync();
        await rig.ReachAsync(State.Connected);
        var heard = new ConcurrentQueue<(RealtimeKind Kind, string[] Asked, string[]? Chats)>();
        using var stop = new CancellationTokenSource();
        var feed = rig.Messenger.RunAsync((change, _) =>
        {
            heard.Enqueue((change.Kind, rig.Started > 1 ? [.. rig.Asked(1)] : [], change.Ids is { } ids ? [.. ids] : null));
            return Task.CompletedTask;
        }, stop.Token);
        // What the launch connect announced comes first.
        await Until(() => heard.Any(change => change.Kind == RealtimeKind.ChatChanged), "the launch's conversations");
        heard.Clear();
        var (connecting, connect) = rig.Hold("connect");
        rig.Emit(0, "history_stalled");
        // Nothing says Connected while the new helper's connect is unanswered.
        await Within(connecting, "the new helper's connect");
        await Task.Delay(100);
        Check(!heard.Any(change => change.Kind == RealtimeKind.Connected) && rig.Started == 2);
        connect.SetResult();
        await Until(() => heard.Any(change => change.Kind == RealtimeKind.ChatChanged), "the recovered helper's conversations");
        Check(rig.Started == 2 && rig.Asked(1).SequenceEqual(rig.Asked(0)), $"started={rig.Started}");
        await Until(() => rig.Exited(0), "the stalled helper closing");
        var connected = heard.Last(change => change.Kind == RealtimeKind.Connected);
        Check(connected.Asked.Contains("connect") && connected.Asked.Contains("ui.chats"), string.Join(",", connected.Asked));
        Check(heard.Last(change => change.Kind == RealtimeKind.ChatChanged).Chats is [var chat] && chat.EndsWith("synthetic-chat", StringComparison.Ordinal));
        var order = heard.Select(change => change.Kind).ToList();
        Check(order.LastIndexOf(RealtimeKind.Connected) < order.LastIndexOf(RealtimeKind.ChatChanged));
        // The next stall, inside the interval the recovery budget asks between two. The first recovery lets go of its
        // turn just after it announces; a stall before that would be turned away as already recovering, which proves
        // nothing about the budget, so the check waits that moment out.
        await Task.Delay(200);
        rig.Emit(1, "history_stalled");
        await Task.Delay(300);
        Check(rig.Started == 2 && !rig.Exited(1) && rig.Messenger.IsConnected);
        stop.Cancel();
        try { await feed; } catch (OperationCanceledException) { }
        Console.WriteLine("PASS Messenger restarts a helper whose history stalled once, connects it before saying so, and announces its conversations again");
    }

    // A stall while a send is unanswered on that helper restarts nothing until the send settles, and the recovery
    // belongs to the helper that stalled: once a connect has put another in place, it stops nothing.
    private static async Task MessengerStallBesideSendAsync()
    {
        await using var rig = new MessengerRig();
        Directory.CreateDirectory(rig.Root);
        await rig.BuildAsync();
        await rig.ReachAsync(State.Connected);
        var (sending, answer) = rig.Hold("ui.sendText");
        var send = rig.Messenger.Helper.Current!.CallAsync("ui.sendText", new { chatId = "synthetic", text = "synthetic" }, CancellationToken.None);
        await Within(sending, "the send");
        Check(rig.Target.MutationsInFlight == 1);
        rig.Emit(0, "history_stalled");
        // The recovery looks again each second while the send is in flight.
        await Task.Delay(TimeSpan.FromSeconds(1.3));
        Check(rig.Started == 1 && !rig.Exited(0), $"started={rig.Started}");
        // A connect replaces the stalled helper (its send is lost with it, as any connect's close loses one).
        await Within(rig.Messenger.ConnectAsync(new(), adoptLegacy: true));
        answer.TrySetResult();
        try { await send.WaitAsync(Waits.Patience); } catch (Exception) { }
        Check(rig.Started == 2 && rig.Exited(0));
        await Task.Delay(TimeSpan.FromSeconds(1.3));
        Check(rig.Started == 2 && !rig.Exited(1) && rig.Messenger.IsConnected, $"started={rig.Started}");
        Console.WriteLine("PASS Messenger's history recovery waits for a send on the stalled helper and stops nothing a connect put in place since");
    }

    // Connection health lists each service's helper under the scope it serves, from its start; a Voice number refused
    // at its restore is listed as stopped. A Google renewal's own helper is nobody's and is not listed.
    private static async Task HelpersListedByScopeAsync()
    {
        foreach (var service in Services)
        {
            await using var rig = await ServiceRig.CreateAsync(service);
            await rig.ReachAsync(State.Connected);
            Check(HelperConnection.Snapshot().Any(status => status.Scope == rig.Scope && status.Running), $"{service}: {string.Join(",", HelperConnection.Snapshot().Select(status => status.Scope + (status.Running ? "+" : "-")))}");
        }
        {
            await using var rig = (VoiceRig)await ServiceRig.CreateAsync("voice");
            await rig.SaveAsync();
            rig.Refuse();
            // The number's line is kept from the rig above, so it must count this restore's start.
            var starts = HelperConnection.Snapshot().FirstOrDefault(status => status.Scope == rig.Scope)?.Starts ?? 0;
            Check((await Within(rig.Voice.Accounts.RestoreAsync())).Contains("auth_required"));
            Check(HelperConnection.Snapshot().Any(status => status.Scope == rig.Scope && !status.Running && status.Starts == starts + 1));
        }
        {
            await using var rig = (GoogleRig)await ServiceRig.CreateAsync("google");
            await rig.ReachAsync(State.Connected);
            var scopes = HelperConnection.Snapshot().Select(status => (status.Scope, status.Starts)).ToHashSet();
            await rig.RenewAsync(during: () =>
                Check(HelperConnection.Snapshot().Select(status => (status.Scope, status.Starts)).ToHashSet().SetEquals(scopes) && rig.Started == 2));
        }
        Console.WriteLine("PASS Google Messages, Messenger, Instagram and each Voice account list their helper by its scope; a renewal helper is not listed");
    }

    // Encrypted conversations are turned on only by a new sign-in: a launch, a restore, a recovery after the helper
    // stopped and a Restart connect from the saved session without asking for them or leaving them on.
    private static async Task MessengerNeverTurnsOnEncryptedAsync()
    {
        await using var rig = new MessengerRig();
        Directory.CreateDirectory(rig.Root);
        await rig.BuildAsync();
        await rig.ReachAsync(State.Connected);
        Check(await Within(rig.Target.RestartAsync(force: false)) is null);
        var clock = new ManualClock();
        rig.Messenger.Helper.Recovery.Clock = clock;
        rig.Kill(1);
        await Until(() => clock.Pending == 1, "the stop's recovery");
        clock.Advance(TimeSpan.FromSeconds(3));
        await Until(() => !rig.Messenger.Helper.Recovery.IsRunning, "the recovery's end");
        Check(rig.Started == 3 && rig.Messenger.IsConnected);
        await Within(rig.Messenger.ShutdownAsync());
        // As the next launch finds it: open, with nothing connected.
        rig.Messenger.Helper.Reopen();
        var restore = await Within(rig.Messenger.RestoreAsync(() => false));
        Check(restore.Refusal is null && rig.Started == 4);
        Check(Enumerable.Range(0, rig.Started).All(index => !rig.Asked(index).Contains("ui.encrypted")) && !rig.Messenger.EncryptionEnabled);
        Console.WriteLine("PASS Messenger's launch, restore, recovery and restart never turn encrypted conversations on");
    }

    // A Google Messages helper of another protocol is refused in the plain words for an out-of-date part, by a connect
    // and by a Restart.
    private static async Task GoogleOutOfDateHelperAsync()
    {
        await using var rig = new GoogleRig { Protocol = 6 };
        Directory.CreateDirectory(rig.Root);
        await rig.BuildAsync();
        await rig.SaveAsync();
        var failure = await Throws(rig.Google.DiscoverAsync());
        Check(failure is BackendException { Failure: BackendFailure.Unavailable or BackendFailure.Unsupported } && failure.Message == HelperStartFailure.OutOfDateSentence.Text,
            failure?.GetType().Name + " " + failure?.Message);
        Check(await Within(rig.Target.RestartAsync(force: false)) is { } code && code != "signing_in" && !GoogleMessagesBackend.Refusals.Read(code).WaitsOnSignIn);
        Console.WriteLine("PASS A Google Messages helper of another protocol is said to be out of date, by a connect and by a restart");
    }

    // The server's Restart finds each scope's own helper. A sign-in the caller says it is running refuses Messenger's,
    // Instagram's and a Voice number's restart; Google Messages' is refused only by its own keeper's renewal, so the
    // caller's word does not stop it. A host that doesn't run its first Google account has none to restart.
    private static async Task ServerRestarterRoutesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-restart-routes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new GoogleSessionProfile(protector, slot);
            var state = new MessageLink.Storage.SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector);
            var disk = new MessageLink.Storage.MediaDiskCache(Path.Combine(root, "media.db"), protector);
            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageLink.Storage.MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new MessageLink.Presentation.Services.PrivateState(state, tokens), protector, slot);
            await using var messenger = new MessengerBackend(protector, slot);
            await using var instagram = new InstagramBackend(protector, new Present(), accountSlot: slot);
            var browser = new VoiceAccountsRig.VoiceBrowser();
            using var keeper = new GoogleSignInKeeper(google, browser, tokens);
            await using var pool = new ProviderAccounts(protector, new Present(), browser, state, disk, google, new(google, tokens, disk), keeper, messenger, instagram, root);
            await pool.LoadAsync();
            await using var voice = new GoogleVoiceAccounts(browser, protector);
            var server = new ServerHelperRestarter(pool, voice, _ => { });
            var withoutGoogle = new ServerHelperRestarter(pool, voice, _ => { }, firstGoogle: false);
            var voiceScope = GoogleVoiceModels.Qualify(GoogleVoiceAccounts.KeyFor("+15550181"), "");
            // Two Messenger accounts, the first signed in and an added one not: each scope is answered by its own. The first
            // waits on the launch restore this pool never runs, so it is reconnecting by itself.
            Directory.CreateDirectory(Path.GetDirectoryName(messenger.SessionFile)!);
            await File.WriteAllBytesAsync(messenger.SessionFile, await protector.ProtectAsync("{\"cookies\":{\"c_user\":\"1\"}}"u8.ToArray()));
            var added = (await pool.AddAsync("messenger")).Scope.ToString();
            // An added account's scope this host has no account for (signed out or removed since the card was drawn) is not
            // running here, not an unknown scope; a malformed one stays unknown.
            var elsewhere = new string('e', 32);
            foreach (var (host, scope, signingIn, code) in new (ServerHelperRestarter, string, bool, string?)[]
            {
                (server, $"messenger:account:{elsewhere}:", false, "not_started"), (server, $"instagram:account:{elsewhere}:", false, "not_started"),
                (server, $"messenger:account:{elsewhere}", false, "unknown_scope"), (server, "messenger:account:short:", false, "unknown_scope"),
                (server, "google-direct:", true, "not_signed_in"), (server, "google-direct:", false, "not_signed_in"),
                (server, "messenger:", true, "signing_in"), (server, "messenger:", false, "reconnecting"),
                (server, added, true, "signing_in"), (server, added, false, "not_signed_in"),
                (server, "instagram:", true, "signing_in"), (server, "instagram:", false, "not_signed_in"),
                (server, voiceScope, true, "signing_in"), (server, voiceScope, false, "not_started"),
                (withoutGoogle, "google-direct:", true, "not_started"), (withoutGoogle, "messenger:", true, "signing_in"),
            })
            {
                var answer = await Within(host.RestartAsync(scope, signingIn, force: false, settle: true));
                // Null: not refused, so the settle call that stops nothing answers settled.
                Check(code is null ? answer is { Outcome: "settled" } : answer is { Outcome: "refused" } && answer.Code == code, $"{scope} signing_in={signingIn}: {answer.Outcome}/{answer.Code}");
            }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS The server's restart reaches each scope's own helper, with the caller's sign-in refusing every service's but Google's, and an added account this host lacks is not running here");
    }

    // Connection health's Restart for Google Messages waits for the account keeper's own renewal, which the backend has
    // no word of: the early one, ten minutes before the two hours, while nothing has been refused. The caller is not
    // signing in. Once the renewal ends the restart may run.
    private static async Task KeeperRenewalRefusesRestartAsync()
    {
        await using var rig = new GoogleAccountRig();
        await rig.SaveSessionAsync();
        await rig.KeepProfileAsync();
        await Within(rig.Google.DiscoverAsync());
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await rig.Google.Files.Clock.RecordAsync(clock.GetUtcNow() - TimeSpan.FromMinutes(111));
        var (refreshing, answer) = rig.Browser.Hold();
        var keeper = rig.StartKeeper(clock);
        var root = Path.Combine(rig.Root, "pool");
        Directory.CreateDirectory(root);
        var protector = new StateImportChecks.Protector();
        var slot = new ProviderAccountSlot(null, root);
        var state = new MessageLink.Storage.SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector);
        var disk = new MessageLink.Storage.MediaDiskCache(Path.Combine(root, "media.db"), protector);
        await using var messenger = new MessengerBackend(protector, slot);
        await using var instagram = new InstagramBackend(protector, new Present(), accountSlot: slot);
        var browser = new VoiceAccountsRig.VoiceBrowser();
        await using var pool = new ProviderAccounts(protector, new Present(), browser, state, disk, rig.Google, new(rig.Google, rig.Google.Files, disk), keeper, messenger, instagram, root);
        await pool.LoadAsync();
        await using var voice = new GoogleVoiceAccounts(browser, protector);
        var server = new ServerHelperRestarter(pool, voice, _ => { });

        clock.Advance(TimeSpan.FromSeconds(15));
        await Within(refreshing, "the early renewal");
        Check(keeper.Recovering && rig.Google.Helper.RestartRefusal() is null, "the backend already refuses a restart during the early renewal");
        var during = await Within(server.RestartAsync("google-direct:", signingIn: false, force: false, settle: true));
        Check(during is { Outcome: "refused", Code: "signing_in" }, $"during the keeper's renewal: {during.Outcome}/{during.Code}");
        answer.SetResult(GoogleAccountRig.StandInBrowser.Renewed("saved"));
        await Until(() => !keeper.Recovering, "the early renewal's end");
        var after = await Within(server.RestartAsync("google-direct:", signingIn: false, force: false, settle: true));
        Check(after is { Outcome: "settled" }, $"after the keeper's renewal: {after.Outcome}/{after.Code}");
        Console.WriteLine("PASS Google's restart is refused while the account keeper renews, though the caller is not signing in, and runs once it ends");
    }

    // A start Instagram refused, while the launch's restore is still expected, and the refusal kept into the next launch:
    // a message typed there is refused until the person signs in rather than held as reconnecting, and a read says the
    // same.
    private static async Task InstagramRefusedSendAsync()
    {
        await using var rig = (InstagramRig)await ServiceRig.CreateAsync("instagram");
        await rig.SaveAsync();
        await rig.RebuildAsync();
        Check(rig.Instagram.Helper.Recovery.ReconnectExpected, "the launch's restore expected");
        rig.Refuse();
        Check(await Throws(rig.Instagram.ResumeAsync()) is not null && rig.Instagram.Helper.Recovery.ReconnectExpected, "the start refused");
        foreach (var moment in new[] { "after a start refusal", "after a refusal kept across runs" })
        {
            var send = Describe(await rig.SendPermissionAsync(), ServiceTags.Instagram);
            var read = await Throws(rig.Instagram.GetMessagesAsync(rig.Chat));
            Check(send == "sign_in" && Describe(rig.Health) == "WaitsOnSignIn:signed_out"
                && read is BackendException { Failure: BackendFailure.AuthenticationRequired }, $"{moment}: send={send} read={read?.Message}");
            await rig.RebuildAsync();
            Check(rig.Instagram.HeldCode == "session_expired", "the refusal kept");
        }
        Console.WriteLine("PASS After a start Instagram refused, and after a refusal kept across runs, a send is refused until the person signs in, not held as reconnecting");
    }

    private static async Task<Exception?> Throws(Task task)
    {
        try { await task.WaitAsync(Waits.Patience); return null; }
        catch (Exception failure) { return failure; }
    }

    private static string Describe(AccountHealth health) => health.Reason is { } reason ? $"{health.State}:{reason}" : health.State.ToString();

    // One service's backend over stand-in helpers, a saved session it may be given, and the steps that bring it to each
    // state.
    private abstract class ServiceRig : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-restart-cases-" + Guid.NewGuid().ToString("N"));
        private readonly ConcurrentDictionary<string, string> refusals = new();
        private readonly ConcurrentDictionary<string, (TaskCompletionSource Held, TaskCompletionSource Release)> holds = new();
        private TaskCompletionSource? release;
        private Task<string?>? pending;

        public static async Task<ServiceRig> CreateAsync(string service)
        {
            ServiceRig rig = service switch
            {
                "google" => new GoogleRig(),
                "messenger" => new MessengerRig(),
                "instagram" => new InstagramRig(),
                _ => new VoiceRig(),
            };
            Directory.CreateDirectory(rig.Root);
            await rig.BuildAsync();
            return rig;
        }

        public abstract IHelperRestartTarget Target { get; }
        public abstract string Scope { get; }
        public abstract AccountHealth Health { get; }
        // The helper method that signs in from the saved session, and the code with which the service refuses it.
        public abstract string SignInMethod { get; }
        protected abstract string RefusedCode { get; }
        protected abstract FakeHelper Helpers { get; }
        public virtual int BrowserRefreshes => 0;
        // The service a send's answer names, and that answer for a conversation of this account; none for a service
        // whose answers are its own (Google Messages).
        public virtual ServiceTag? Service => null;
        public virtual Task<SendPermission?> SendPermissionAsync() => Task.FromResult<SendPermission?>(null);
        // A read of the same conversation.
        public virtual Task ReadAsync() => Task.CompletedTask;
        public abstract Task BuildAsync();
        public abstract Task SaveAsync();
        protected abstract Task ConnectAsync();
        protected abstract Task ShutDownAsync();
        protected abstract Task SignOutAsync();
        // Stops the current helper as one that ends by itself, and returns once the backend has heard it and its
        // recovery, which starts nothing while the check looks, is under way.
        protected abstract Task StopHelperAsync();
        protected abstract Task CloseAsync();

        public int Started => Helpers.Started.Count;
        public IReadOnlyList<string> Asked(int helper) => Helpers.Started[helper].Asked;
        public bool Exited(int helper) => Helpers.Started[helper].HasExited;
        public void Kill(int helper) => Helpers.Started[helper].Kill();
        public void Emit(int helper, string kind) => Helpers.Started[helper].Emit(kind, new { });
        public void Refuse() => refusals[SignInMethod] = RefusedCode;

        // The next call of this method waits until released; the task ends once it is waiting.
        public (Task Held, TaskCompletionSource Release) Hold(string method)
        {
            var hold = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            holds[method] = hold;
            return (hold.Item1.Task, hold.Item2);
        }

        // Every stand-in helper's answer: a held call waits, and a refused one is refused.
        protected async Task<object?> AnswerAsync(string method, CancellationToken token, Func<string, object?> answer)
        {
            if (holds.TryRemove(method, out var hold))
            {
                hold.Held.TrySetResult();
                await hold.Release.Task.WaitAsync(token);
            }
            if (refusals.TryGetValue(method, out var code)) throw new InvalidOperationException(code);
            return answer(method);
        }

        public async Task ReachAsync(State state)
        {
            if (state == State.NeverSignedIn) return;
            if (state == State.NeverSignedInShutDown) { await ShutDownAsync(); return; }
            await SaveAsync();
            await ConnectAsync();
            switch (state)
            {
                case State.ShutDown: await ShutDownAsync(); break;
                case State.SignedOut: await SignOutAsync(); break;
                case State.RestartUnderWay or State.ShutDownDuringRestart:
                    var (held, released) = Hold(SignInMethod);
                    release = released;
                    pending = Target.RestartAsync(force: false);
                    await Within(held, "the restart's sign-in");
                    if (state == State.ShutDownDuringRestart) await ShutDownAsync();
                    break;
                case State.SignInRefused:
                    Refuse();
                    Check(await Within(Target.RestartAsync(force: false)) is not null);
                    break;
                case State.Recovering: await StopHelperAsync(); break;
            }
        }

        public async ValueTask DisposeAsync()
        {
            release?.TrySetResult();
            await CloseAsync();
            if (pending is { } restart) try { await restart.WaitAsync(Waits.Patience); } catch (Exception) { }
            foreach (var started in Helpers.Started) started.Kill();
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private sealed class GoogleRig : ServiceRig
    {
        private readonly StateImportChecks.Protector protector = new();
        private FakeHelper helpers = null!;
        private TaskCompletionSource? renewing;
        public GoogleMessagesBackend Google { get; private set; } = null!;
        public int Protocol { get; init; } = 7;
        public override IHelperRestartTarget Target => Google.Helper;
        // An added account's scope, which names its slot.
        public override string Scope => ServiceTags.GoogleMessages.Prefix + "account:" + new string('d', 32) + ":";
        public override AccountHealth Health => ((IConversationService)Google).Health(Scope);
        public override string SignInMethod => "connect";
        protected override string RefusedCode => "authentication_required";
        protected override FakeHelper Helpers => helpers;

        public override Task BuildAsync()
        {
            var slot = new ProviderAccountSlot(new string('d', 32), Root);
            var tokens = new GoogleSessionProfile(protector, slot);
            var state = new MessageLink.Storage.SqlitePrivateStateStore(Path.Combine(Root, "state.db"), protector);
            Google = new GoogleMessagesBackend(new GoogleArchive(new MessageLink.Storage.MessageArchive(Path.Combine(Root, "archive.db"), protector)), tokens,
                new MessageLink.Presentation.Services.PrivateState(state, tokens), protector, slot);
            helpers = new FakeHelper(async (method, _, token) =>
            {
                // A renewal waits until the check has looked at it.
                if (method == "reauthenticate" && renewing is { } look) { await look.Task.WaitAsync(token); return new { }; }
                return await AnswerAsync(method, token, name => name == "hello" ? new { protocol = Protocol } : new { });
            });
            Google.Helper.Launcher = helpers;
            return Task.CompletedTask;
        }

        public override async Task SaveAsync()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Google.Files.SessionFile)!);
            await File.WriteAllBytesAsync(Google.Files.SessionFile, await protector.ProtectAsync("{}"u8.ToArray()));
        }

        // An invisible renewal of the saved sign-in, as the account's keeper runs it; the check looks while its helper
        // runs.
        public async Task RenewAsync(Action during)
        {
            renewing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var renewal = Google.SignInAsync(new Dictionary<string, string>(), new Progress<string>(), CancellationToken.None, renewOnly: true);
            await Until(() => Started == 2 && Asked(1).Contains("reauthenticate"), "the renewal's helper");
            during();
            renewing.SetResult();
            await Within(renewal);
        }

        protected override async Task ConnectAsync() => await Within(Google.DiscoverAsync());
        protected override Task ShutDownAsync() => Within(Google.StopAsync());
        protected override async Task SignOutAsync() => await Within(Google.RemoveAsync());
        // Google Messages keeps no recovery of its own here: its realtime loop, which these checks don't run, connects
        // again.
        protected override async Task StopHelperAsync()
        {
            Kill(Started - 1);
            await Until(() => !Google.CanReceive, "the helper's stop");
        }
        protected override async Task CloseAsync()
        {
            await Google.StopAsync();
            if (Google.Helper.Current is { } left) await left.DisposeAsync();
            Google.Dispose();
        }
    }

    private sealed class MessengerRig : ServiceRig
    {
        private readonly XorProtector protector = new();
        private FakeHelper helpers = null!;
        public MessengerBackend Messenger { get; private set; } = null!;
        // The conversations each helper lists.
        public string[] Chats { get; init; } = [];
        public override IHelperRestartTarget Target => Messenger.Helper;
        public override string Scope => ServiceTags.Messenger.Prefix;
        public override AccountHealth Health => Messenger.Health;
        public override ServiceTag? Service => ServiceTags.Messenger;
        public override async Task<SendPermission?> SendPermissionAsync() => await Messenger.GetSendPermissionAsync(Scope + "synthetic");
        public override Task ReadAsync() => Messenger.GetMessagesAsync(Scope + "synthetic");
        public override string SignInMethod => "login";
        protected override string RefusedCode => "session_expired";
        protected override FakeHelper Helpers => helpers;

        public override Task BuildAsync()
        {
            helpers = new FakeHelper((method, _, token) => AnswerAsync(method, token, name => name switch
            {
                "hello" => new { protocol = 4 },
                "session" => new { cookies = new { c_user = "1" } },
                "ui.chats" => Chats.Select(id => new { id, title = "Synthetic", participants = Array.Empty<object>(), preview = "", at = DateTimeOffset.UnixEpoch }).ToArray(),
                _ => new { },
            }));
            Messenger = new MessengerBackend(protector, new ProviderAccountSlot(null, Root)) { Helper = { Launcher = helpers } };
            return Task.CompletedTask;
        }

        public override async Task SaveAsync()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Messenger.SessionFile)!);
            await File.WriteAllBytesAsync(Messenger.SessionFile, await protector.ProtectAsync("{\"cookies\":{\"c_user\":\"1\"}}"u8.ToArray()));
        }

        protected override async Task ConnectAsync() => await Within(Messenger.ConnectAsync(new(), adoptLegacy: true));
        protected override Task ShutDownAsync() => Within(Messenger.ShutdownAsync());
        protected override Task SignOutAsync() => Within(Messenger.SignOutAsync());
        // Its first attempt waits on a clock that never moves, so the check looks before it starts anything; once shut
        // down it starts nothing.
        protected override async Task StopHelperAsync()
        {
            var clock = new ManualClock();
            Messenger.Helper.Recovery.Clock = clock;
            Kill(Started - 1);
            await Until(() => clock.Pending == 1, "the stop's recovery");
        }
        protected override async Task CloseAsync()
        {
            await Messenger.ShutdownAsync();
            await Messenger.DisposeAsync();
        }
    }

    private sealed class InstagramRig : ServiceRig
    {
        private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        private readonly XorProtector protector = new();
        // Recovery's pauses, which only the check moves: a stopped helper's recovery waits until the rig is closed.
        private readonly ManualClock clock = new();
        private MessageLink.Storage.InstagramSessionStore store = null!;
        private FakeHelper helpers = null!;
        private InstagramBackend instagram = null!;
        public override IHelperRestartTarget Target => instagram.Helper;
        public override string Scope => ServiceTags.Instagram.Prefix;
        public override AccountHealth Health => instagram.Health;
        public override ServiceTag? Service => ServiceTags.Instagram;
        public override async Task<SendPermission?> SendPermissionAsync() => await instagram.GetSendPermissionAsync(Chat);
        public override Task ReadAsync() => instagram.GetMessagesAsync(Chat);
        public string Chat => new InstagramIdentity(Account).Chat("synthetic");
        public override string SignInMethod => "login";
        protected override string RefusedCode => "session_expired";
        protected override FakeHelper Helpers => helpers;

        public override Task BuildAsync()
        {
            store = new MessageLink.Storage.InstagramSessionStore(Root, protector);
            helpers = new FakeHelper((method, _, token) => AnswerAsync(method, token, name => name switch
            {
                "hello" => new { protocol = 2 },
                "session" => new { accountKey = Account, seqID = 1 },
                "ui.chats" => Array.Empty<object>(),
                _ => new { },
            }));
            instagram = new InstagramBackend(protector, new Present(), store);
            instagram.Helper.Launcher = helpers;
            instagram.Helper.Recovery.Clock = clock;
            return Task.CompletedTask;
        }

        public override Task SaveAsync() => store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{Account}\",\"seqID\":1}}"));
        public InstagramBackend Instagram => instagram;

        // The next launch's backend over the same saved session and kept refusals.
        public async Task RebuildAsync()
        {
            await instagram.GuardWrittenAsync();
            await instagram.CloseAsync();
            await instagram.DisposeAsync();
            instagram = new InstagramBackend(protector, new Present(), store);
            instagram.Helper.Launcher = helpers;
            instagram.Helper.Recovery.Clock = clock;
        }
        protected override async Task ConnectAsync() => Check(await Within(instagram.ResumeAsync(automatic: true)) == 0);
        protected override Task ShutDownAsync() => Within(instagram.CloseAsync());
        protected override Task SignOutAsync() => Within(instagram.SignOutAsync());
        protected override async Task StopHelperAsync()
        {
            Kill(Started - 1);
            await Until(() => clock.Pending == 1, "the stop's recovery");
        }
        protected override async Task CloseAsync()
        {
            await instagram.CloseAsync();
            await instagram.DisposeAsync();
            await Until(() => !instagram.Helper.Recovery.IsRunning, "the recovery's end");
        }
    }

    private sealed class VoiceRig : ServiceRig
    {
        private const string Number = "+15550180";
        private string key = GoogleVoiceAccounts.KeyFor(Number);
        public VoiceAccountsRig Voice { get; private set; } = null!;
        public override IHelperRestartTarget Target => Voice.Accounts.RestartTarget(key);
        public override string Scope => GoogleVoiceModels.Qualify(key, "");
        public override AccountHealth Health => new GoogleVoiceBackend(Voice.Accounts, null!).Health(Scope);
        public override ServiceTag? Service => ServiceTags.GoogleVoice;
        public override async Task<SendPermission?> SendPermissionAsync() =>
            await new GoogleVoiceBackend(Voice.Accounts, null!).GetSendPermissionAsync(GoogleVoiceModels.Qualify(key, "t.+15550199"));
        public override Task ReadAsync() =>
            new GoogleVoiceBackend(Voice.Accounts, null!).GetMessagesAsync(GoogleVoiceModels.Qualify(key, "t.+15550199"), null, CancellationToken.None);
        public override string SignInMethod => "login";
        protected override string RefusedCode => "auth_required";
        protected override FakeHelper Helpers => Voice.Helpers;
        public override int BrowserRefreshes => Voice.Browser.Refreshes;

        public override Task BuildAsync()
        {
            // The rig's helpers answer a login with the number its SID names, once this rig's sign-in steps let it.
            Voice = new VoiceAccountsRig(async sid =>
            {
                await AnswerAsync("login", CancellationToken.None, _ => null);
                return sid;
            });
            return Task.CompletedTask;
        }

        public override async Task SaveAsync() => key = await Voice.SaveAsync(Number, Voice.Profile(), madeAt: DateTimeOffset.UtcNow);
        protected override async Task ConnectAsync() => Check((await Within(Voice.Accounts.RestoreAsync())).Count == 0);
        protected override async Task ShutDownAsync()
        {
            await Within(Task.WhenAll(Voice.Accounts.Accounts.Select(account => account.DisposeAsync().AsTask())));
            await Within(Voice.Accounts.DisposeAsync().AsTask());
        }
        protected override Task SignOutAsync() => Within(Voice.Accounts.SignOutAsync(key));
        // Its paced restart waits fifteen seconds before the first attempt, which the check is well inside. The stop is
        // heard once the accounts say they changed.
        protected override async Task StopHelperAsync()
        {
            var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Voice.Accounts.Changed += (_, _) => heard.TrySetResult();
            Kill(Started - 1);
            await Within(heard.Task, "the stop's recovery");
        }
        protected override async Task CloseAsync() => await Voice.DisposeAsync();
    }

    private sealed class Present : IAppPresence
    {
        bool IAppPresence.Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }

    private static void Check(bool condition, string? detail = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Restart case regression at line {line}" + (detail is null ? "" : $": {detail}")); }
}
