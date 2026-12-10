using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;

// A service's helper slot (HelperSlot), checked once for every backend: a connect attempt, which starts a helper with its
// scope, adopts and greets it, signs in and marks it ready, refusing in the service's own words a hello that names another
// protocol, and holding the rules every backend shares (the account gate, closing, a stop before ready, a refused start,
// standing aside); its events heard only while it is current, its end always; one state at a time (down, ready,
// restarting) apart from the closing latch; and a restart's seal-then-replace, which seals only with no send in
// flight or past exactly the sends a mark names, rolls back when it may not, and closes a sealed helper a failed
// replacement left in place.
// Over a stand-in helper (FakeHelper): no process, session or account is involved, and the numbers and cookies are
// synthetic. Then the helper line reader under the connection.
internal static class HelperSlotChecks
{
    private static readonly CancellationToken None = CancellationToken.None;

    public static async Task RunAsync()
    {
        await GreetsAsync();
        await AttemptRulesAsync();
        await EventsWhileCurrentAsync();
        await StatesAsync();
        await AvailabilityAsync();
        await RestartHoldsTheLockAsync();
        await SealsAsync();
        await RollbackAsync();
        await ReplacesAsync();
        await VoiceAccountAsync();
        await StoppedHelperClosedAsync();
        await LineLimitsAsync();
        await FullReadReplyAsync();
        await CutOffErrorAsync();
        await LineCapacityAsync();
        await LineSplitsAsync();
    }

    private static Func<string, JsonElement, CancellationToken, Task<object?>> Hello(object? said) => (method, _, _) =>
        method == "hello" ? Task.FromResult(said) : Task.FromResult<object?>(new { });

    private static HelperSlot Messenger(FakeHelper helpers) =>
        helpers.Slot("messenger", "messenger-helper", 4, () => new InvalidOperationException("unsupported_protocol"));

    // One connect attempt through the slot, as a backend makes it: under the start lock, its sign-in steps the given
    // ones.
    private static async Task<HelperConnect<T>> Connect<T>(HelperSlot slot, Func<HelperConnection, CancellationToken, Task<T>> signIn,
        bool automatic = false, HelperRecoveryAttempt? recovery = null, string scope = "messenger:") =>
        await slot.ConnectAsync(automatic, recovery, () => slot.AttemptAsync(new HelperAttempt<T>(signIn) { Scope = scope, Automatic = automatic }, None), None);

    private static Task<HelperConnection> SignedIn(HelperConnection started, CancellationToken _) => Task.FromResult(started);

    private static async Task<Exception?> Fails(Task attempt)
    {
        try { await Within(attempt); return null; }
        catch (Exception failure) { return failure; }
    }

    // A connect attempt starts its helper with its scope, puts it in place, greets it, runs the backend's sign-in steps
    // on it and only then marks it ready. A hello naming another protocol, or none, is refused in the service's words
    // before anything else is asked of it, and that helper is closed.
    private static async Task GreetsAsync()
    {
        var helpers = new FakeHelper(Hello(new { protocol = 4 }));
        var slot = Messenger(helpers);
        var changed = 0;
        slot.Changed += _ => changed++;
        string[]? askedAtSignIn = null;
        var readyAtSignIn = true;
        var started = (await Connect(slot, (helper, _) =>
        {
            askedAtSignIn = [.. helpers.Started.Single().Asked];
            readyAtSignIn = slot.IsReady;
            return Task.FromResult(helper);
        })).Value!;
        await using (started)
        {
            Check(started.Scope == "messenger:" && slot.Installed && slot.IsCurrent(started) && changed == 1 && slot.IsReady);
            Check(askedAtSignIn!.SequenceEqual(["hello"]) && !readyAtSignIn);
        }
        // A renewal's helper is nobody's in Connection health: it has no scope, and it is not the slot's.
        await using (var renewal = await slot.LaunchAsync(null, null, None)) Check(renewal.Scope is null && !slot.IsCurrent(renewal));
        helpers.IsInstalled = false;
        Check(!slot.Installed);

        foreach (var said in new object?[] { new { protocol = 3 }, new { version = 4 }, new { protocol = "4" }, 4, null })
        {
            var other = new FakeHelper(Hello(said));
            var refusing = other.Slot("instagram", "instagram-helper", 2, () => new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unsupported, $"out of date"), "--app");
            var signedIn = false;
            var refused = await Fails(Connect(refusing, (helper, _) => { signedIn = true; return Task.FromResult(helper); }, scope: "instagram:"));
            Check(refused is MessageLink.Core.Backend.BackendException { Message: "out of date" }, "a hello naming another protocol was accepted: " + JsonSerializer.Serialize(said));
            Check(!signedIn && other.Started.Single().Asked.SequenceEqual(["hello"]) && refusing.Current is null && other.Started.Single().HasExited);
        }
        Console.WriteLine("PASS A connect attempt starts its helper with its scope, greets it and signs in before it is ready; one whose hello names another protocol is refused in its service's words and closed");
    }

    // The attempt's rules, held once for every service. The account gate asked again once the helper has started; a close
    // that comes during the sign-in; a helper that stops before it is ready, one the slot lets go and one it holds; a
    // start the system refused, said in the service's words; a helper missing from the install, refused before the
    // current one is touched; a closing service reopened only by a start somebody asked for; and an automatic start that
    // stands aside for another start's helper, or for a close.
    private static async Task AttemptRulesAsync()
    {
        // The gate turns while the helper starts: refused before its hello, and the helper closed.
        {
            var helpers = new FakeHelper(Hello(new { protocol = 4 }));
            var slot = Messenger(helpers);
            var open = true;
            slot.MayStart = () => open;
            helpers.Starting = () => { open = false; return Task.CompletedTask; };
            var refused = await Fails(Connect(slot, SignedIn));
            Check(refused is InvalidOperationException { Message: "account_moved_away" } && helpers.Started.Single().Asked.Count == 0);
            Check(helpers.Started.Single().HasExited && slot.Current is null && !slot.IsReady);
            // Removed before the start lock was taken: nothing starts.
            Check(await Fails(Connect(slot, SignedIn)) is InvalidOperationException { Message: "account_moved_away" } && helpers.Started.Count == 1);
        }
        // The service is put down during login: the attempt fails, nothing is ready, and its helper is closed.
        {
            var helpers = new FakeHelper(Hello(new { protocol = 4 }));
            var slot = Messenger(helpers);
            var refused = await Fails(Connect(slot, async (helper, token) =>
            {
                await helper.CallAsync("login", null, token);
                slot.BeginClosing();
                return helper;
            }));
            Check(refused is OperationCanceledException && !slot.IsReady && slot.Current is null && helpers.Started.Single().HasExited);
            // A start somebody asked for opens it again; an automatic one stands aside, with nothing started.
            Check((await Connect(slot, SignedIn, automatic: true)).Entry == HelperEntry.Closing && helpers.Started.Count == 1);
            await using var reopened = (await Connect(slot, SignedIn)).Value!;
            Check(!slot.IsClosing && slot.IsReady && slot.IsCurrent(reopened));
            // Closed for good, nothing opens it.
            slot.CloseForGood();
            Check(await Fails(Connect(slot, SignedIn)) is OperationCanceledException && helpers.Started.Count == 2);
        }
        // The helper stops after its last answer and before it is ready: no connection, whether the slot lets a stopped
        // helper go (Messenger) or holds it (Google Messages).
        foreach (var policy in new[] { HelperRecoveryPolicy.Messenger, HelperRecoveryPolicy.GoogleMessages })
        {
            var helpers = new FakeHelper(Hello(new { protocol = 4 }));
            var slot = Messenger(helpers);
            slot.Recovery.Serve(policy, new HelperRecoveryChecks.Recorded());
            var refused = await Fails(Connect(slot, async (helper, _) =>
            {
                var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                helper.Disconnected += () => ended.TrySetResult();
                helpers.Started.Single().Kill();
                await Within(ended.Task);
                return helper;
            }));
            Check(refused is IOException && !slot.IsReady && slot.Current is null, policy.Tries.ToString());
        }
        // Windows refuses the start: said in the service's words from the system's number, with the current helper let go.
        {
            var helpers = new FakeHelper(Hello(new { protocol = 4 }));
            var said = new List<string>();
            var slot = new HelperSlot("messenger", "messenger-helper", 4, () => new InvalidOperationException("unsupported_protocol"),
                (code, fields) => { said.Add(fields); return new InvalidOperationException(code); }) { Launcher = helpers };
            var before = (await Connect(slot, SignedIn)).Value!;
            helpers.Starting = () => throw new System.ComponentModel.Win32Exception(193);
            var refused = await Fails(Connect(slot, SignedIn));
            Check(refused is InvalidOperationException { Message: HelperStartFailure.Failed } && said.SequenceEqual([$"reason={HelperStartFailure.Failed} win32=193"]));
            Check(slot.Current is null && helpers.Started[0].HasExited && !slot.IsReady);
            // Missing from the install: refused in the same words before anything changes.
            helpers.Starting = null;
            var kept = (await Connect(slot, SignedIn)).Value!;
            helpers.IsInstalled = false;
            refused = await Fails(Connect(slot, SignedIn));
            Check(refused is InvalidOperationException { Message: HelperStartFailure.Missing } && said[^1] == $"reason={HelperStartFailure.Missing} win32=none");
            Check(slot.IsCurrent(kept) && slot.IsReady && helpers.Started.Count == 2);
            await kept.DisposeAsync();
        }
        // An automatic start stands aside under the start lock: the launch restore for any helper in place, and a
        // recovery for one put in place since the stop it recovers. Nothing is started, closed or asked.
        {
            var helpers = new FakeHelper(Hello(new { protocol = 4 }));
            var slot = Messenger(helpers);
            await using var inPlace = (await Connect(slot, SignedIn)).Value!;
            Check((await Connect(slot, SignedIn, automatic: true)).Entry == HelperEntry.StoodAside);
            var superseded = new HelperRecoveryAttempt(1, () => true, None);
            Check((await Connect(slot, SignedIn, automatic: true, recovery: superseded)).Entry == HelperEntry.StoodAside);
            Check(slot.IsCurrent(inPlace) && slot.IsReady && helpers.Started.Count == 1 && helpers.Started.Single().Asked.SequenceEqual(["hello"]));
            // A recovery whose stop nothing has replaced since goes ahead, as one somebody asked for does.
            var own = new HelperRecoveryAttempt(1, () => false, None);
            await using var replaced = (await Connect(slot, SignedIn, automatic: true, recovery: own)).Value!;
            Check(slot.IsCurrent(replaced) && helpers.Started[0].HasExited && helpers.Started.Count == 2);
        }
        Console.WriteLine("PASS A connect attempt asks the gate again once started, refuses a close or a stop before ready, says a refused or missing start in its service's words, and stands aside when automatic");
    }

    // A helper's events reach the backend only while it is the current one, and so does its end: the recovery takes the
    // stop of the current helper alone, so a replaced helper's end leaves the slot as it is.
    private static async Task EventsWhileCurrentAsync()
    {
        var helpers = new FakeHelper(Hello(new { protocol = 4 }));
        var slot = Messenger(helpers);
        var heard = new List<string>();
        HelperConnection? second = null;
        HelperEvents Events() => new(Received: (from, kind, _) => { lock (heard) heard.Add(kind + (slot.IsCurrent(from) ? "" : "-stale")); },
            Typing: (from, _) => { lock (heard) heard.Add(ReferenceEquals(from, second) ? "typed" : "typed-by-another"); });
        var recorded = new HelperRecoveryChecks.Recorded();
        slot.Recovery.Serve(HelperRecoveryPolicy.Messenger, recorded);
        var first = await slot.StandInAsync("messenger:", Events(), None);
        second = await slot.StandInAsync("messenger:", Events(), None);
        Check(slot.IsCurrent(second) && !slot.IsCurrent(first));
        helpers.Started[0].Emit("changed", new { });
        helpers.Started[0].Emit("typing", new { });
        helpers.Started[1].Emit("changed", new { });
        helpers.Started[1].Emit("typing", new { });
        await Until(() => heard.Count >= 3);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        // A typing frame is heard twice from the current helper, as typing (with that helper) and as an event; never
        // from the other.
        lock (heard) Check(heard.SequenceEqual(["changed", "typed", "typing"]), string.Join(",", heard));
        // The replaced helper's end is not taken; the current one's is, and lets it go.
        await first.DisposeAsync();
        slot.BeginClosing();
        await second.DisposeAsync();
        // Said last, once the stop is taken and decided.
        var declined = await Until(() => recorded.Of<HelperRecoveryNote.NotBegun>(), notes => notes.Length > 0);
        Check(declined.Single().Word == HelperSlot.Closing && recorded.Of<HelperRecoveryNote.Stopped>().Single().Helper == second && slot.Current is null);
        Console.WriteLine("PASS A helper's events and its end reach its backend only while it is the current one");
    }

    // One state at a time: down until the backend marks the current helper ready, down again when it is let go or goes
    // quiet (each a change of the slot's), and never ready for a helper that is not the current one. Closing is a latch beside it: a closing service
    // still answers on its ready helper until its close lets the helper go, a start somebody asked for opens it again,
    // and for good is for good.
    private static async Task StatesAsync()
    {
        var helpers = new FakeHelper(Hello(new { protocol = 4 }));
        var slot = Messenger(helpers);
        var changed = 0;
        slot.Changed += _ => changed++;
        var started = await slot.StandInAsync("messenger:", default, None);
        var other = await helpers.StartAsync("messenger-helper", null, null, None);
        Check(!slot.MarkReady(other) && slot.State == HelperState.Down);
        Check(slot.MarkReady(started) && slot.IsReady);
        // Gone quiet and kept: it stops taking calls, which is a change of it; another helper is never marked down for it.
        slot.MarkDown();
        Check(slot.State == HelperState.Down && changed == 2 && !slot.MarkDown(other) && changed == 2 && slot.MarkReady(started));
        slot.BeginClosing();
        Check(slot.IsClosing && !slot.IsClosed && slot.IsReady, "closing put a ready helper down before its close");
        Check(slot.Reopen() && !slot.IsClosing);
        Check(slot.Release() == started && slot.State == HelperState.Down && slot.Current is null && changed == 3);
        Check(slot.Release() is null && changed == 3);
        // With no helper, nothing went.
        slot.MarkDown();
        Check(changed == 3);
        Check(slot.CloseForGood() && !slot.CloseForGood() && slot.IsClosed && slot.IsClosing && !slot.Reopen() && slot.IsClosed);
        await started.DisposeAsync();
        await other.DisposeAsync();

        // The lock a connect holds while it replaces the helper.
        var locked = Messenger(helpers);
        Check(!locked.Entered && locked.TryEnter() && locked.Entered && !locked.TryEnter());
        locked.Leave();
        Check(!locked.Entered);
        Console.WriteLine("PASS A helper slot is down until its current helper is marked ready, down again once it is let go, never ready for another helper, and closing is a latch beside that state");
    }

    // An account's availability, the one verdict its health, a send and a read are answered from: connected, not set up,
    // needing the person for a refusal the service reads as waiting on a sign-in (whatever is still running), waiting
    // while a helper runs or a reconnect is expected (unless closing), or gave up; a service whose next read reconnects it
    // never gives up. Each answer reads the same way for every service the slot serves, by the service's name.
    private static async Task AvailabilityAsync()
    {
        var slot = Messenger(new FakeHelper(Hello(new { protocol = 4 })));
        var facts = new HelperAccountFacts(Saved: true);
        slot.Recovery.Serve(HelperRecoveryPolicy.Messenger, new HelperRecoveryChecks.Recorded { FactsOf = () => facts });
        slot.Refusals = MessageLink.App.Services.Messenger.MessengerFailure.Refusals;
        var refused = slot.Refusals.Read("session_expired");
        Check(refused.WaitsOnSignIn && refused.Sentence is null, "a refused sign-in the check relies on");
        var service = ServiceTags.Messenger;
        void Says(string what, AccountHealth health, string? send, bool pending, BackendFailure? read)
        {
            var availability = slot.Availability;
            Check(availability.Health == health, $"{what}: health {availability.Health}");
            if (send is null) return;
            var permission = availability.Unsendable(service);
            var failure = availability.NotConnected(service);
            Check(!permission.Allowed && permission.Reason.Text == send && permission.Pending == pending, $"{what}: send {permission.Reason.Text}");
            Check(failure.Failure == read && failure.Message == send, $"{what}: read {failure.Failure} {failure.Message}");
        }
        const string waits = "Messenger is reconnecting.", signIn = "Messenger is not connected. Sign in to Messenger in Settings.";
        Says("nothing running or expected", AccountHealth.GaveUp, signIn, false, BackendFailure.AuthenticationRequired);
        var expected = slot.Recovery.Expect();
        Says("expected", AccountHealth.Reconnecting, waits, true, BackendFailure.NotReady);
        facts = facts with { Refused = "session_expired" };
        Says("refused while expected", AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut), signIn, false, BackendFailure.AuthenticationRequired);
        // A code another try may pass is no refusal.
        facts = facts with { Refused = "login_failed" };
        Says("a refusal another try may pass", AccountHealth.Reconnecting, waits, true, BackendFailure.NotReady);
        facts = facts with { Refused = null, Saved = false };
        Says("nothing saved", AccountHealth.NotSetUp, signIn, false, BackendFailure.AuthenticationRequired);
        facts = new(Saved: true);
        slot.Recovery.Unexpect(expected);
        Says("no longer expected", AccountHealth.GaveUp, null, false, null);
        var started = await slot.StandInAsync("messenger:", default, CancellationToken.None);
        Says("a helper running", AccountHealth.Reconnecting, waits, true, BackendFailure.NotReady);
        Check(slot.MarkReady(started));
        Says("connected", AccountHealth.Connected, null, false, null);
        facts = facts with { Refused = "session_expired" };
        Says("refused while still ready", AccountHealth.Connected, null, false, null);
        facts = new(Saved: true);
        Check(slot.MarkDown(started));
        slot.BeginClosing();
        Says("a helper running while closing", AccountHealth.Reconnecting, null, false, null);
        Check(slot.Release(started));
        slot.Recovery.Expect();
        Says("expected while closing", AccountHealth.GaveUp, null, false, null);
        await started.DisposeAsync();

        var google = Messenger(new FakeHelper(Hello(new { protocol = 4 })));
        google.Recovery.Serve(HelperRecoveryPolicy.GoogleMessages, new HelperRecoveryChecks.Recorded());
        Check(google.Availability.State == AccountAvailability.Waiting, "a service whose next read reconnects it");
        Check(HelperAvailability.GaveUp.Unsendable(ServiceTags.GoogleVoice).Reason.Text == "Google Voice is not connected. Sign in to Google Voice in Settings."
            && HelperAvailability.Waiting.Unsendable(ServiceTags.Instagram).Reason.Text == "Instagram is reconnecting.", "each service by its name");
        Console.WriteLine("PASS An account is connected, not set up, needing the person for a refusal whatever still runs, waiting while a helper runs or a reconnect is expected, or gave up, and its send and read answers say that in one wording per state");
    }

    // A restart holds the start lock from before anything is sealed until it is done, so a start already holding it
    // can't put in a helper the restart then closes; busy while a start holds it beyond the patience given.
    private static async Task RestartHoldsTheLockAsync()
    {
        var slot = Messenger(new FakeHelper(Hello(new { protocol = 4 })));
        var ran = 0;
        Task<string?> Run(HelperSlot.StartLease _) { ran++; Check(slot.Entered); return Task.FromResult<string?>(null); }
        Check(await slot.RestartHoldingAsync(Run) is null && ran == 1 && !slot.Entered);
        Check(slot.TryEnter());
        Check(await slot.RestartHoldingAsync(Run) == HelperSlot.Busy && ran == 1);
        var waiting = slot.RestartHoldingAsync(Run, TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        Check(!waiting.IsCompleted && ran == 1);
        slot.Leave();
        Check(await waiting is null && ran == 2 && !slot.Entered);
        // A restart whose connect takes the lock its own way lets it go early, and only once.
        Check(await slot.RestartHoldingAsync(async lease =>
        {
            lease.Leave();
            lease.Leave();
            Check(!slot.Entered);
            await slot.EnterAsync();
            slot.Leave();
            return "connected_its_own_way";
        }) == "connected_its_own_way" && !slot.Entered);
        // A restart that throws lets it go too.
        try
        {
            await slot.RestartHoldingAsync(_ => throw new InvalidOperationException("synthetic"));
            Check(false, "the failure was swallowed");
        }
        catch (InvalidOperationException) { }
        Check(!slot.Entered && slot.TryEnter() && !slot.TryEnter());
        slot.Leave();
        Console.WriteLine("PASS A restart takes the start lock before it starts, holds it until it ends or lets it go itself, and is busy behind a start");
    }

    private static async Task SealsAsync()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var helpers = new FakeHelper(async (method, _, token) =>
        {
            if (method == "ui.sendText") await gate.Task.WaitAsync(token);
            return method == "hello" ? new { protocol = 4 } : new { };
        });
        var slot = Messenger(helpers);
        IHelperRestartTarget target = slot;
        // No helper, no sends and no mark.
        Check(target.MutationsInFlight == 0 && target.Mark is null);
        var helper = await slot.StandInAsync("messenger:", default, None);
        slot.MarkReady(helper);
        Check(target.MutationsInFlight == 0 && target.Mark is not null);
        var replaced = 0;
        var refused = 0;
        Task<string?> Replace(HelperConnection? _) { replaced++; return Task.FromResult<string?>(null); }
        var went = new List<HelperConnection?>();
        slot.Changed += gone => { lock (went) went.Add(gone); };

        var first = helper.CallAsync("ui.sendText", new { text = "synthetic" }, None);
        await Until(() => target.MutationsInFlight != 0);
        var mark = target.Mark;
        Check(target.MutationsInFlight == 1 && mark is not null);
        // Unforced, never under a send; everything goes back as it was: still ready, still taking calls, and what the
        // caller took for the restart is handed back.
        Check(await slot.ReplaceAsync(false, null, Replace, refused: () => refused++) == HelperSlot.Busy && replaced == 0 && refused == 1);
        Check(slot.IsReady && slot.IsCurrent(helper), "a refused seal did not roll back");
        await helper.CallAsync("ui.chats", null, None);
        // A yes covers the sends it was asked about, not one that began after.
        var second = helper.CallAsync("ui.sendText", new { text = "synthetic" }, None);
        await Until(() => target.MutationsInFlight >= 2);
        Check(target.Mark != mark && await slot.ReplaceAsync(true, mark, Replace, refused: () => refused++) == HelperSlot.Busy && replaced == 0 && refused == 2 && slot.IsReady);
        lock (went) Check(went.Count == 0, "a refused seal said the helper went");
        // Under the mark of exactly the sends in flight: sealed, and replaced.
        var asked = 0;
        Check(await slot.ReplaceAsync(true, target.Mark, sealedHelper =>
        {
            asked = helpers.Started.Single().Asked.Count;
            // Closed off while it is replaced: not ready, and refusing a call before it is written.
            Check(slot.State == HelperState.Restarting && !slot.IsReady && sealedHelper == helper);
            // Sealed, it stops taking calls: a change, though it is still current (who it said was typing goes).
            lock (went) Check(went.SequenceEqual([helper]), "the seal raised no change");
            return Replace(sealedHelper);
        }) is null && replaced == 1);
        try { await helper.CallAsync("ui.chats", null, None); Check(false, "a sealed helper took a call"); }
        catch (Exception) { }
        Check(helpers.Started.Single().Asked.Count == asked);
        // A replacement that made nothing ready leaves the slot down.
        Check(slot.State == HelperState.Down);
        gate.SetResult();
        foreach (var send in new[] { first, second }) try { await send; } catch (Exception) { }
        await helper.DisposeAsync();
        Console.WriteLine("PASS A restart seals a helper only with no send in flight, or past exactly the sends its mark names, and otherwise rolls back with nothing changed");
    }

    // A refused seal puts back only what the restart changed. A helper let go, or gone quiet, between the refusal and
    // the putting back keeps the state that change gave it: never ready with no helper behind it. A restart prepared
    // for one helper seals and closes nothing when another is current by then, and hands back what it took.
    private static async Task RollbackAsync()
    {
        var helpers = new FakeHelper(async (method, _, token) =>
        {
            if (method == "ui.sendText") await Task.Delay(Timeout.Infinite, token);
            return method == "hello" ? new { protocol = 4 } : new { };
        });
        var slot = Messenger(helpers);
        var helper = await slot.StandInAsync("messenger:", default, None);
        var send = helper.CallAsync("ui.sendText", new { text = "synthetic" }, None);
        await Until(() => slot.MutationsInFlight != 0);
        var replaced = 0;
        Task<string?> Replace(HelperConnection? _) { replaced++; return Task.FromResult<string?>(null); }

        // Gone quiet meanwhile: down, still current.
        Check(slot.MarkReady(helper));
        Check(await slot.ReplaceAsync(false, null, Replace, refused: slot.MarkDown) == HelperSlot.Busy);
        Check(slot.State == HelperState.Down && slot.IsCurrent(helper), "a helper that went quiet during a refused seal was put back ready");
        // Let go meanwhile: down, and no helper.
        Check(slot.MarkReady(helper));
        Check(await slot.ReplaceAsync(false, null, Replace, refused: () => slot.Release()) == HelperSlot.Busy);
        Check(slot.State == HelperState.Down && slot.Current is null && !slot.IsReady, "a helper let go during a refused seal left the slot ready");

        // Asked under the slot's lock with the current helper before anything is sealed: an answer ends it with nothing
        // sealed, closed, replaced or handed back.
        var other = await slot.StandInAsync("messenger:", default, None);
        Check(slot.MarkReady(other));
        var handedBack = 0;
        var asked = new List<HelperConnection?>();
        Check(await slot.ReplaceAsync(false, null, Replace, _ => { Check(false, "a helper this restart never sealed was closed"); return Task.CompletedTask; },
            () => handedBack++, current => { asked.Add(current); return "budget_spent"; }) == "budget_spent");
        Check(replaced == 0 && handedBack == 0 && asked.SequenceEqual([other]) && slot.IsReady && slot.IsCurrent(other));
        await other.CallAsync("ui.chats", null, None);
        // With no answer, the same restart goes ahead.
        Check(await slot.ReplaceAsync(false, null, Replace, ready: current => { asked.Add(current); return null; }) is null && replaced == 1 && asked.Count == 2);
        await helper.DisposeAsync();
        await other.DisposeAsync();
        try { await send; } catch (Exception) { }
        Console.WriteLine("PASS A refused seal puts back only what the restart changed, and one answered before the seal seals and closes nothing");
    }

    // The replacement: a new helper made ready ends the restart; one that failed with the sealed helper still current
    // has it closed by the service's own close, one put in place meanwhile is left alone, and a service without a close
    // keeps it for its next connect. The slot answers Connection health's Restart with the backend's own refusal and
    // restart.
    private static async Task ReplacesAsync()
    {
        var helpers = new FakeHelper(Hello(new { protocol = 4 }));
        var slot = Messenger(helpers);
        var old = await slot.StandInAsync("messenger:", default, None);
        slot.MarkReady(old);
        HelperConnection? fresh = null;
        Check(await slot.ReplaceAsync(false, null, async sealedHelper =>
        {
            Check(slot.Release() == sealedHelper && slot.State == HelperState.Restarting, "letting the sealed helper go ended the restart");
            await sealedHelper!.DisposeAsync();
            fresh = await slot.StandInAsync("messenger:", default, None);
            Check(slot.State == HelperState.Restarting);
            slot.MarkReady(fresh);
            return null;
        }) is null && slot.IsReady && slot.IsCurrent(fresh!));

        // Failed with the sealed helper still current: closed by the service's close.
        var closed = new List<HelperConnection>();
        Task Close(HelperConnection sealedHelper) { closed.Add(sealedHelper); slot.Release(sealedHelper); return sealedHelper.DisposeAsync().AsTask(); }
        var current = fresh!;
        Check(await slot.ReplaceAsync(false, null, _ => Task.FromResult<string?>("saved_session_unreadable"), Close) == "saved_session_unreadable");
        Check(closed.SequenceEqual([current]) && slot.Current is null && slot.State == HelperState.Down);
        // Failed with another put in place meanwhile: that one is left alone.
        var sealedOne = await slot.StandInAsync("messenger:", default, None);
        HelperConnection? meanwhile = null;
        Check(await slot.ReplaceAsync(false, null, async _ => { meanwhile = await slot.StandInAsync("messenger:", default, None); return "account_moved_away"; }, Close) == "account_moved_away");
        Check(closed.Count == 1 && slot.IsCurrent(meanwhile!));
        // Failed with no close of the service's own: kept, sealed, for the next connect to replace.
        Check(await slot.ReplaceAsync(false, null, _ => Task.FromResult<string?>("not_connected")) == "not_connected" && slot.IsCurrent(meanwhile!) && slot.State == HelperState.Down);
        await sealedOne.DisposeAsync();
        await meanwhile!.DisposeAsync();

        // A slot no service serves restarts nothing.
        IHelperRestartTarget target = Messenger(helpers);
        Check(target.Name == "messenger" && target.Refusal() == "not_started" && await target.RestartAsync(false) == "not_started");
        Console.WriteLine("PASS A restart's replacement ends it once a new helper is ready; a failure closes the sealed helper only while it is still current and the restart closes it, and an unserved slot restarts nothing");
    }

    // A whole Voice account start through its slot, as a restore makes it: the account's scope before login, the hello
    // checked, then login and connect; a helper that speaks another protocol is never handed the cookies. A restart
    // lets its helper go only once it is sealed.
    private static async Task VoiceAccountAsync()
    {
        const string key = "0123456789abcdef";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var helpers = new FakeHelper(async (method, _, token) =>
        {
            if (method == "ui.sendText") await gate.Task.WaitAsync(token);
            return method switch
            {
                "hello" => new { protocol = 1 },
                "login" => new { number = "+15550100", attempt = "saved" },
                "ui.chats" => Array.Empty<object>(),
                _ => new { },
            };
        });
        var protector = new XorProtector();
        await using (var owner = new GoogleVoiceAccounts(null!, protector) { Launcher = helpers })
        {
            await using var account = new GoogleVoiceAccount(owner, null);
            await account.StartAsync(new() { ["SID"] = "synthetic" }, key, None);
            var helper = helpers.Started.Single();
            Check(account.IsConnected && helper.Asked.SequenceEqual(["hello", "login", "connect", "ui.chats"]) && account.ConversationCount == 0, string.Join(",", helper.Asked));
            Check(HelperConnection.Snapshot().Any(status => status.Scope == $"gvoice:{key}:" && status.Name == "gvoice-helper"));
            // Connection health's Restart: not while a send is in flight on it, and then the helper is let go.
            Task<string?> LetGo(HelperConnection? sealedHelper) => account.LetGoForRestartAsync(sealedHelper!).ContinueWith(_ => (string?)null);
            var send = account.CallAsync("ui.sendText", new { text = "synthetic" }, None);
            await Until(() => account.Helper.MutationsInFlight != 0);
            Check(await account.Helper.ReplaceAsync(false, null, LetGo) == HelperSlot.Busy && account.IsConnected);
            gate.SetResult();
            try { await send; } catch (Exception) { }
            // The answer reaches the caller before the count of sends in flight is taken down, on its own continuation.
            await Until(() => account.Helper.MutationsInFlight <= 0);
            Check(await account.Helper.ReplaceAsync(false, null, LetGo) is null && !account.IsConnected && account.Helper.Current is null && account.HelperStopped && helper.HasExited);
        }

        var other = new FakeHelper(Hello(new { protocol = 2 }));
        await using (var owner = new GoogleVoiceAccounts(null!, protector) { Launcher = other })
        {
            await using var account = new GoogleVoiceAccount(owner, null);
            try { await account.StartAsync(new() { ["SID"] = "synthetic" }, key, None); Check(false, "a helper of another protocol was signed in"); }
            catch (InvalidOperationException refused) { Check(refused.Message == "unsupported_protocol"); }
            Check(other.Started.Single().Asked.SequenceEqual(["hello"]) && !account.IsConnected);
        }
        Console.WriteLine("PASS A Voice account starts through its slot with its scope before login, a helper of another protocol is never handed its cookies, and a restart lets its helper go only once it is sealed");
    }

    // A helper whose process stops by itself, heard through its backend's own stop: Instagram and Messenger let it go,
    // and it is closed then, so the live helpers are back where they were. So is one whose backend lets it go and then
    // throws while hearing the stop. One its backend keeps until a connect replaces it, as Google Messages and Voice do,
    // stays open until it is let go. Instagram's helper never connected, so nothing recovers it; Messenger's recovery is
    // refused at its gate, before it starts anything. Every helper the check starts is closed at its end, whatever
    // failed.
    private static async Task StoppedHelperClosedAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-slot-stopped-" + Guid.NewGuid().ToString("N"));
        var protector = new XorProtector();
        var helpers = new FakeHelper(Hello(new { protocol = 4 }));
        var opened = new List<HelperConnection>();
        async Task LiveAgainAsync(int live, string service)
        {
            await Until(() => HelperConnection.LiveCount == live);
            Check(HelperConnection.LiveCount == live, $"{service}'s stopped helper still counted live");
        }
        try
        {
            await using (var instagram = new MessageLink.App.Services.Instagram.InstagramBackend(protector, new Present(),
                new MessageLink.Storage.InstagramSessionStore(Path.Combine(root, "instagram"), protector)))
            {
                instagram.Helper.Launcher = helpers;
                var live = HelperConnection.LiveCount;
                var started = await instagram.Helper.LaunchAsync("instagram:", null, None);
                opened.Add(started);
                instagram.Adopt(started);
                Check(HelperConnection.LiveCount == live + 1);
                helpers.Started[^1].Kill();
                await Until(() => instagram.Helper.Current is null);
                Check(instagram.Helper.Current is null);
                await LiveAgainAsync(live, "Instagram");
            }

            using (var messenger = new MessageLink.App.Services.Messenger.MessengerBackend(protector, new ProviderAccountSlot(null, Path.Combine(root, "messenger")))
                { Helper = { MayStart = () => false, Launcher = helpers } })
            {
                var clock = new ManualClock();
                messenger.Helper.Recovery.Clock = clock;
                // Saved, so its stop has a session to recover from: an account with nothing saved is not recovered.
                Directory.CreateDirectory(Path.GetDirectoryName(messenger.SessionFile)!);
                await File.WriteAllBytesAsync(messenger.SessionFile, await protector.ProtectAsync("{\"cookies\":{\"c_user\":\"1\"}}"u8.ToArray()));
                var live = HelperConnection.LiveCount;
                var started = await messenger.Helper.LaunchAsync("messenger:", null, None);
                opened.Add(started);
                messenger.Adopt(started);
                Check(HelperConnection.LiveCount == live + 1);
                var adoptions = messenger.Helper.Adoptions;
                helpers.Started[^1].Kill();
                await Until(() => messenger.Helper.Current is null && clock.Pending == 1);
                // Its recovery goes no further than the account check, and puts nothing in place.
                clock.Advance(TimeSpan.FromSeconds(3));
                await Until(() => !messenger.Helper.Recovery.IsRunning);
                Check(messenger.Helper.Current is null && messenger.Helper.Adoptions == adoptions);
                await LiveAgainAsync(live, "Messenger");
            }

            // Let go, and then the backend's listener throws.
            var throwing = Messenger(helpers);
            var live2 = HelperConnection.LiveCount;
            var thrown = await throwing.LaunchAsync("messenger:", null, None);
            opened.Add(thrown);
            throwing.Recovery.Serve(HelperRecoveryPolicy.Messenger,
                new HelperRecoveryChecks.Recorded { OnNote = note => { if (note is HelperRecoveryNote.Stopped) throw new InvalidOperationException("listener"); } });
            throwing.Adopt(thrown, default);
            helpers.Started[^1].Kill();
            await LiveAgainAsync(live2, "A throwing listener");

            // Held, as Google Messages and Voice hold a helper that stopped: open until it is let go, closed by whoever
            // lets it go.
            var slot = Messenger(helpers);
            var recorded = new HelperRecoveryChecks.Recorded();
            slot.Recovery.Serve(HelperRecoveryPolicy.GoogleMessages, recorded);
            var before = HelperConnection.LiveCount;
            var held = await slot.StandInAsync("messenger:", default, None);
            opened.Add(held);
            helpers.Started[^1].Kill();
            await Until(() => recorded.Of<HelperRecoveryNote.NotBegun>().Length == 1);
            // Fixed: nothing signals that the code under test decided to do nothing.
            await Task.Delay(50);
            Check(slot.IsCurrent(held) && HelperConnection.LiveCount == before + 1, "a held helper was closed");
            await slot.Release()!.DisposeAsync();
            Check(HelperConnection.LiveCount == before);
        }
        finally
        {
            foreach (var connection in opened) try { await connection.DisposeAsync(); } catch (Exception) { }
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS A helper that stops by itself is closed once its backend lets it go, for Instagram and Messenger and when the backend throws while hearing it, and one its backend holds stays open until it is let go");
    }

    private sealed class Present : MessageLink.Core.Services.IAppPresence
    {
        bool MessageLink.Core.Services.IAppPresence.Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }

    // A complete reply whose bytes fill whole reads but decode to fewer characters (é is two bytes) arrives while the
    // helper, its output still open, waits for the next request.
    private static async Task FullReadReplyAsync()
    {
        foreach (var size in new[] { 4096, 8192 })
        {
            string? text = null;
            var process = new AnsweringProcess(id =>
            {
                var head = $"{{\"id\":{id},\"result\":\"";
                const string tail = "\"}\n";
                var room = size - head.Length - tail.Length;
                text = (room % 2 == 1 ? "a" : "") + new string('é', room / 2);
                var bytes = Encoding.UTF8.GetBytes(head + text + tail);
                Check(bytes.Length == size, $"a reply of {bytes.Length} bytes, not {size}");
                return bytes;
            });
            await using var connection = HelperConnection.Over(process, "reply-helper");
            var reply = connection.CallAsync("ui.chats", null, None);
            await Within(reply, $"a {size}-byte reply while the helper waited");
            Check((await reply).GetString() == text, "the reply's text came back changed");
        }
        Console.WriteLine("PASS A helper's reply that fills whole reads with multi-byte characters arrives while its output stays open");
    }

    // A last stderr line cut off inside a character keeps the replacement character, as StreamReader.ReadLineAsync gave
    // it.
    private static async Task CutOffErrorAsync()
    {
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var said = new LineProcess(new SyntheticStream(0, 0, [], open.Task), new SyntheticStream(0, 0, [.. "boom "u8, 0xC3], open.Task));
        await using var connection = HelperConnection.Over(said, "line-helper");
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Disconnected += () => gone.TrySetResult();
        open.SetResult();
        await Within(gone.Task);
        Check(connection.LastError == "the helper closed its output: boom �", "the cut-off character's replacement was lost: " + connection.LastError?.Replace('�', '?'));
        Console.WriteLine("PASS A helper's last stderr line cut off inside a character ends in a replacement character");
    }

    // After one valid line of nearly 8 MB the reader keeps nothing of its size: what it holds goes with the line.
    private static async Task LineCapacityAsync()
    {
        const int Line = 8 * 1024 * 1024 - 1;
        var lines = new HelperLineReader(new SyntheticStream(Line, (byte)'a', "\n"u8.ToArray(), Task.CompletedTask), 8 * 1024 * 1024, skipRest: false);
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var length = await LengthOfNextAsync(lines);
        var kept = GC.GetTotalMemory(forceFullCollection: true) - before;
        GC.KeepAlive(lines);
        Check(length == Line && kept < 4L << 20, $"kept {kept} bytes after a line of {length} characters");
        Console.WriteLine("PASS A helper line reader keeps nothing of a long line's size once the line is read");
    }

    private static async Task<int> LengthOfNextAsync(HelperLineReader lines) => (await lines.ReadLineAsync(None))!.Length;

    // Lines end as StreamReader.ReadLineAsync ends them, wherever the pipe's reads fall: \n, \r, or \r\n split across
    // two reads; an empty line; a character split across reads; a last line with no end, then nothing.
    private static async Task LineSplitsAsync()
    {
        var pipe = new FakePipe();
        // é is C3 A9 in UTF-8.
        foreach (var chunk in new[] { "a\r"u8.ToArray(), "\nb\rc\n\nx"u8.ToArray(),[0xC3], [0xA9], "y\r\nlast"u8.ToArray() }) pipe.Send(chunk);
        pipe.End();
        var lines = new HelperLineReader(pipe, 100, skipRest: false);
        var read = new List<string?>();
        for (var i = 0; i < 7; i++) read.Add(await lines.ReadLineAsync(None));
        Check(read.SequenceEqual(["a", "b", "c", "", "xéy", "last", null]), string.Join(" / ", read));
        Console.WriteLine("PASS A helper's lines end at \\n, \\r and \\r\\n wherever its reads fall, and a character split across reads stays whole");
    }

    // A helper whose output is a pipe that stays open: each request is answered on it by reply(id), and it ends only
    // when the connection closes the helper's input.
    private sealed class AnsweringProcess : IHelperProcess
    {
        private readonly FakePipe output = new();
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<long, byte[]> reply;

        public AnsweringProcess(Func<long, byte[]> reply)
        {
            this.reply = reply;
            Input = new Requests(this);
        }

        public TextWriter Input { get; }
        public Stream Output => output;
        public Stream Errors => Stream.Null;
        public bool HasExited => ended.Task.IsCompleted;
        public int Id => 0;
        public DateTime ExitTime => DateTime.Now;
        public int ExitCode => 0;
        public void Kill() => End();
        public Task WaitForExitAsync(CancellationToken cancellationToken) => ended.Task.WaitAsync(cancellationToken);
        public void Dispose() => End();

        private void End()
        {
            output.End();
            ended.TrySetResult();
        }

        private sealed class Requests(AnsweringProcess process) : TextWriter
        {
            public override Encoding Encoding => Encoding.UTF8;
            public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
            {
                using var request = JsonDocument.Parse(buffer.ToString());
                process.output.Send(process.reply(request.RootElement.GetProperty("id").GetInt64()));
                return Task.CompletedTask;
            }
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            protected override void Dispose(bool disposing) { if (disposing) process.End(); base.Dispose(disposing); }
        }
    }

    // A helper's line is bounded as it is read, not after: a 64 MB stdout line with no end fails the connection having
    // read little past the 8 MB limit, and a 64 MB stderr line keeps its first 200 characters without holding the rest.
    private static async Task LineLimitsAsync()
    {
        const long Huge = 64L << 20;
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new SyntheticStream(Huge, (byte)'a', [], open.Task);
        var failed = new LineProcess(output, Stream.Null);
        await using (var connection = HelperConnection.Over(failed, "line-helper"))
        {
            var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Disconnected += () => gone.TrySetResult();
            open.SetResult();
            await Within(gone.Task);
            Check(connection.LastError == "the connection to the helper failed (IOException)", connection.LastError);
            // One byte a character: the limit is 8 M characters, so more than 8 MB is read, and not much more.
            Check(output.Given > 8L << 20 && output.Given < 12L << 20, $"read {output.Given} bytes of a line past the 8 MB limit");
        }

        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new SyntheticStream(Huge, (byte)'b', "\nwhy it stopped\n"u8.ToArray(), opened.Task);
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var said = new LineProcess(Stream.Null, errors);
        await using (var connection = HelperConnection.Over(said, "line-helper"))
        {
            var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Disconnected += () => gone.TrySetResult();
            opened.SetResult();
            await Within(gone.Task);
            Check(connection.LastError == "the helper closed its output: " + new string('b', 200) + " | why it stopped", "stderr's lines were not kept as the first 200 characters of each");
        }
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        Check(errors.Given == Huge + 16 && allocated < 16L << 20, $"allocated {allocated} bytes reading a 64 MB stderr line");
        Console.WriteLine("PASS A helper's stdout line past 8 MB fails the connection without reading the rest, and a long stderr line keeps its first 200 characters without being held whole");
    }

    // A helper whose two streams are given and which has already stopped: nothing is waited for on close.
    private sealed class LineProcess(Stream output, Stream errors) : IHelperProcess
    {
        public TextWriter Input { get; } = TextWriter.Null;
        public Stream Output => output;
        public Stream Errors => errors;
        public bool HasExited => true;
        public int Id => 0;
        public DateTime ExitTime => DateTime.Now;
        public int ExitCode => 0;
        public void Kill() { }
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }

    // <paramref name="length"/> bytes of <paramref name="fill"/>, then <paramref name="tail"/>, made as they are read
    // and counted, so a 64 MB line costs nothing until someone holds it.
    private sealed class SyntheticStream(long length, byte fill, byte[] tail, Task open) : Stream
    {
        public long Given { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await open.WaitAsync(cancellationToken);
            return Read(buffer.Span);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var n = 0;
            if (Given < length)
            {
                n = (int)Math.Min(buffer.Length, length - Given);
                buffer[..n].Fill(fill);
            }
            else if (Given - length < tail.Length)
            {
                n = (int)Math.Min(buffer.Length, tail.Length - (Given - length));
                tail.AsSpan((int)(Given - length), n).CopyTo(buffer);
            }
            Given += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Given; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HelperSlotChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
