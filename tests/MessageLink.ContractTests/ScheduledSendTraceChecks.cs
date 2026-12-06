using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Send later, characterized step by step: ScheduledSendEngine writes the same states in the same order, at the same
// moments, with the same log lines and the same change notices as these traces. Each scenario records one trace: every
// write of the scheduled list (each message's state as stored), every log line, every Changed, every call to the
// service with what the store held for that message at that moment, and the moment each happened. Time moves only
// when a check moves it, every send goes to a counting fake, and nothing reaches a service.
//
// The store takes one message's change at a time: a load that changes nothing writes nothing, a failed save is not
// followed by a write putting the message back, and a step on a message whose change is being saved waits for it (the
// held Send now and hold traces).
internal static class ScheduledSendTraceChecks
{
    private const string Chat = "messenger:trace-thread";
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 10, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await DueSendAsync();
        await LaunchAsync();
        await CrashAsync();
        await WaitsAsync();
        await ReadinessAsync();
        await SendingRefusesAsync();
        await RacesAsync();
        await HeldWritesAsync();
        await ClockJumpAsync();
        await BeginInterruptedAsync();
        await OutcomesAsync();
        await ProfileChangeAsync();
    }

    // Another account's profile on this PC keeps its own schedule: a pass that finds the profile changed reads that
    // one's instead, and the first one's messages wait, unsent, until it is back.
    private static async Task ProfileChangeAsync()
    {
        var trace = new Trace();
        using var rig = new Rig(trace);
        await rig.Scheduled.StartAsync();
        await rig.Scheduled.ScheduleAsync(Chat, "profile words", rig.Clock.GetUtcNow().AddMinutes(5));
        trace.Mark("other profile");
        rig.Tokens.Token = "synthetic-other-token";
        await rig.MoveAsync(TimeSpan.FromMinutes(5));
        Check(rig.Scheduled.All.Count == 0 && rig.Sender.Calls == 0);
        trace.Mark("first profile back");
        rig.Tokens.Token = "synthetic-trace-token";
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        trace.Expect("profile change",
            "00:00:00 changed *",
            "00:00:00 ask",
            "00:00:00 store m1:Waiting",
            "00:00:00 log scheduled m1 in_min=5",
            "00:00:00 changed c",
            "00:00:00 -- other profile",
            "00:05:00 changed *",
            "00:05:00 -- first profile back",
            "00:06:00 changed *",
            "00:06:00 ask",
            "00:06:00 store m1:Sending",
            "00:06:00 log due m1 late_s=60",
            "00:06:00 changed c",
            "00:06:00 send m1 stored=Sending",
            "00:06:00 log sent m1",
            "00:06:00 changed c",
            "00:06:00 store -");
        Console.WriteLine("PASS Send later trace: a pass that finds another profile reads that one's schedule, and the first one's messages wait until it is back");
    }

    // At its time: stored as sending, then the service is called, then the outbox's answer ends the schedule.
    private static async Task DueSendAsync()
    {
        var trace = new Trace();
        using var rig = new Rig(trace);
        await rig.Scheduled.StartAsync();
        await rig.Scheduled.ScheduleAsync(Chat, "plain words", rig.Clock.GetUtcNow().AddMinutes(30));
        await rig.Scheduled.ScheduleAsync(Chat, "reply words", rig.Clock.GetUtcNow().AddMinutes(45), "quoted-message", "Quoted preview");
        await rig.MoveAsync(TimeSpan.FromMinutes(29));
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        await rig.MoveAsync(TimeSpan.FromMinutes(15));
        await rig.MoveAsync(TimeSpan.FromMinutes(5));
        trace.Expect("due send",
            "00:00:00 changed *",
            "00:00:00 ask",
            "00:00:00 store m1:Waiting",
            "00:00:00 log scheduled m1 in_min=30",
            "00:00:00 changed c",
            "00:00:00 ask",
            "00:00:00 store m1:Waiting m2:Waiting",
            "00:00:00 log scheduled m2 in_min=45 reply=1",
            "00:00:00 changed c",
            "00:30:00 ask",
            "00:30:00 store m1:Sending m2:Waiting",
            "00:30:00 log due m1 late_s=0",
            "00:30:00 changed c",
            "00:30:00 send m1 stored=Sending",
            "00:30:00 log sent m1",
            "00:30:00 changed c",
            "00:30:00 store m2:Waiting",
            "00:45:00 ask",
            "00:45:00 store m2:Sending",
            "00:45:00 log due m2 late_s=0",
            "00:45:00 changed c",
            "00:45:00 reply m2 to=quoted-message stored=Sending",
            "00:45:00 log sent m2",
            "00:45:00 changed c",
            "00:45:00 store -");
        Console.WriteLine("PASS Send later trace: at its time a message is stored as sending before the service is called, once, and its schedule ends with the outbox's answer");
    }

    // A message long overdue at launch is held (closed); one within the window goes; Send now sends a held one.
    private static async Task LaunchAsync()
    {
        var trace = new Trace();
        var store = new TraceStore(trace);
        var clock = new ManualClock(Start);
        using (var first = new Rig(trace, store, clock))
        {
            await first.Scheduled.StartAsync();
            await first.Scheduled.ScheduleAsync(Chat, "missed words", clock.GetUtcNow().AddMinutes(10));
            await first.Scheduled.ScheduleAsync(Chat, "recent words", clock.GetUtcNow().AddMinutes(60));
            first.Scheduled.Stop();
        }
        clock.Advance(TimeSpan.FromMinutes(65));
        trace.Mark("launch");
        using var next = new Rig(trace, store, clock);
        await next.Scheduled.StartAsync();
        await next.MoveAsync(TimeSpan.Zero);
        await next.MoveAsync(TimeSpan.FromMinutes(1));
        trace.Mark("send now");
        var missed = next.Scheduled.All.Single();
        if (!await next.Scheduled.SendNowAsync(missed.Id)) throw new Exception("Send now was refused");
        await next.Scheduled.Idle;
        trace.Expect("launch",
            "00:00:00 changed *",
            "00:00:00 ask",
            "00:00:00 store m1:Waiting",
            "00:00:00 log scheduled m1 in_min=10",
            "00:00:00 changed c",
            "00:00:00 ask",
            "00:00:00 store m1:Waiting m2:Waiting",
            "00:00:00 log scheduled m2 in_min=60",
            "00:00:00 changed c",
            "01:05:00 -- launch",
            "01:05:00 log overdue_held m1 reason=closed",
            "01:05:00 store m1:NotSent/Closed m2:Waiting",
            "01:05:00 changed *",
            "01:05:00 ask",
            "01:05:00 store m1:NotSent/Closed m2:Sending",
            "01:05:00 log due m2 late_s=300",
            "01:05:00 changed c",
            "01:05:00 send m2 stored=Sending",
            "01:05:00 log sent m2",
            "01:05:00 changed c",
            "01:05:00 store m1:NotSent/Closed",
            "01:06:00 -- send now",
            "01:06:00 store m1:Waiting",
            "01:06:00 log send_now m1",
            "01:06:00 changed c",
            "01:06:00 ask",
            "01:06:00 store m1:Sending",
            "01:06:00 log due m1 late_s=0",
            "01:06:00 changed c",
            "01:06:00 send m1 stored=Sending",
            "01:06:00 log sent m1",
            "01:06:00 changed c",
            "01:06:00 store -");
        Console.WriteLine("PASS Send later trace: overdue past the window at launch it is held as closed, within it it goes, and Send now sends a held one once");
    }

    // A run that ends with the service's answer still out: the next run records an interrupted send and sends nothing.
    private static async Task CrashAsync()
    {
        var trace = new Trace();
        var store = new TraceStore(trace);
        var clock = new ManualClock(Start);
        var crashed = new Rig(trace, store, clock);
        crashed.Sender.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await crashed.Interrupted.LoadAsync();
        await crashed.Scheduled.StartAsync();
        await crashed.Scheduled.ScheduleAsync(Chat, "crash words", clock.GetUtcNow().AddMinutes(1));
        await crashed.MoveAsync(TimeSpan.FromMinutes(1));
        trace.Mark("next run");
        using (var next = new Rig(trace, store, clock))
        {
            await next.Interrupted.LoadAsync();
            await next.Scheduled.StartAsync();
            for (var pass = 0; pass < 3; pass++) await next.MoveAsync(TimeSpan.FromMinutes(5));
            if (next.Interrupted.ForChat(Chat).Count != 1) throw new Exception("No interrupted send was recorded");
        }
        trace.Expect("crash",
            "00:00:00 changed *",
            "00:00:00 ask",
            "00:00:00 store m1:Waiting",
            "00:00:00 log scheduled m1 in_min=1",
            "00:00:00 changed c",
            "00:01:00 ask",
            "00:01:00 store m1:Sending",
            "00:01:00 log due m1 late_s=0",
            "00:01:00 changed c",
            "00:01:00 send m1 stored=Sending",
            "00:01:00 -- next run",
            "00:01:00 log interrupted m1",
            "00:01:00 store -",
            "00:01:00 changed *");
        crashed.Dispose();
        Console.WriteLine("PASS Send later trace: a run that ends mid-send leaves an interrupted send at the next load and no second call");
    }

    // A service still connecting is looked at again every 15 seconds; past the window the message is held as offline.
    private static async Task WaitsAsync()
    {
        var trace = new Trace();
        using var rig = new Rig(trace);
        rig.Sender.Connected = false; rig.Sender.TraceConnected = true;
        await rig.Scheduled.StartAsync();
        await rig.Scheduled.ScheduleAsync(Chat, "waiting words", rig.Clock.GetUtcNow().AddMinutes(1));
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        await rig.MoveAsync(TimeSpan.FromSeconds(14));
        await rig.MoveAsync(TimeSpan.FromSeconds(1));
        await rig.MoveAsync(TimeSpan.FromSeconds(15));
        // Exactly ten minutes past its time is still within the window; the next look, 15 seconds on, is past it.
        await rig.MoveAsync(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(30));
        await rig.MoveAsync(TimeSpan.FromSeconds(14));
        await rig.MoveAsync(TimeSpan.FromSeconds(1));
        await rig.MoveAsync(TimeSpan.FromMinutes(5));
        trace.Expect("waits",
            "00:00:00 changed *",
            "00:00:00 connected? no",
            "00:00:00 store m1:Waiting",
            "00:00:00 log scheduled m1 in_min=1",
            "00:00:00 changed c",
            "00:01:00 connected? no",
            "00:01:00 log waiting m1",
            "00:01:15 connected? no",
            "00:01:30 connected? no",
            "00:11:00 connected? no",
            "00:11:15 store m1:NotSent/Offline",
            "00:11:15 log overdue_held m1 reason=offline",
            "00:11:15 changed c");

        // Connected inside the window, it goes at the next look.
        var second = new Trace();
        using var back = new Rig(second);
        back.Sender.Connected = false;
        await back.Scheduled.StartAsync();
        await back.Scheduled.ScheduleAsync(Chat, "waiting words", back.Clock.GetUtcNow().AddMinutes(1));
        await back.MoveAsync(TimeSpan.FromMinutes(1));
        back.Sender.Connected = true;
        await back.MoveAsync(TimeSpan.FromSeconds(10));
        await back.MoveAsync(TimeSpan.FromSeconds(5));
        second.Expect("waits then connects",
            "00:00:00 changed *",
            "00:00:00 store m1:Waiting",
            "00:00:00 log scheduled m1 in_min=1",
            "00:00:00 changed c",
            "00:01:00 log waiting m1",
            "00:01:15 ask",
            "00:01:15 store m1:Sending",
            "00:01:15 log due m1 late_s=15",
            "00:01:15 changed c",
            "00:01:15 send m1 stored=Sending",
            "00:01:15 log sent m1",
            "00:01:15 changed c",
            "00:01:15 store -");
        Console.WriteLine("PASS Send later trace: a service still connecting is looked at every 15 seconds, goes once it connects, and is held as offline past the window");
    }

    // The send check's answers, the text limit and the account a message was scheduled from.
    private static async Task ReadinessAsync()
    {
        async Task<string[]> RunAsync(Action<Rig> arrange, string text = "ready words", Action<Rig>? after = null)
        {
            var trace = new Trace();
            using var rig = new Rig(trace);
            rig.Scope = "messenger:account-a";
            await rig.Scheduled.StartAsync();
            await rig.Scheduled.ScheduleAsync(Chat, text, rig.Clock.GetUtcNow().AddMinutes(1));
            arrange(rig);
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            if (after is not null) { after(rig); await rig.MoveAsync(TimeSpan.FromSeconds(15)); }
            return trace.Lines(skip: 5);
        }
        Trace.ExpectLines("refused", await RunAsync(rig => rig.Sender.Permission = new(false, $"Synthetic refusal")),
            "00:01:00 ask",
            "00:01:00 store m1:NotSent/Refused",
            "00:01:00 log overdue_held m1 reason=refused",
            "00:01:00 changed c");
        Trace.ExpectLines("pending", await RunAsync(rig => rig.Sender.Permission = new(false, $"Synthetic connecting", Pending: true),
                after: rig => rig.Sender.Permission = new(true, $"")),
            "00:01:00 ask",
            "00:01:00 log waiting m1",
            "00:01:15 ask",
            "00:01:15 store m1:Sending",
            "00:01:15 log due m1 late_s=15",
            "00:01:15 changed c",
            "00:01:15 send m1 stored=Sending",
            "00:01:15 log sent m1",
            "00:01:15 changed c",
            "00:01:15 store -");
        Trace.ExpectLines("check fails", await RunAsync(rig => rig.Sender.PermissionFailure = new BackendException(BackendFailure.NotReady, $"Synthetic"),
                after: rig => rig.Sender.PermissionFailure = new InvalidOperationException("Synthetic")),
            "00:01:00 ask",
            "00:01:00 log waiting m1",
            "00:01:15 ask");
        Trace.ExpectLines("too long", await RunAsync(rig => rig.Sender.Permission = new(true, $"", MaxTextLength: 5)),
            "00:01:00 ask",
            "00:01:00 store m1:NotSent/Refused",
            "00:01:00 log overdue_held m1 reason=refused",
            "00:01:00 changed c");
        Trace.ExpectLines("other account", await RunAsync(rig => rig.Scope = "messenger:account-b"),
            "00:01:00 store m1:NotSent/Account",
            "00:01:00 log overdue_held m1 reason=account",
            "00:01:00 changed c");
        Trace.ExpectLines("account not known yet", await RunAsync(rig => rig.Scope = null, after: rig => rig.Scope = "messenger:account-a"),
            "00:01:00 log waiting m1",
            "00:01:15 ask",
            "00:01:15 store m1:Sending",
            "00:01:15 log due m1 late_s=15",
            "00:01:15 changed c",
            "00:01:15 send m1 stored=Sending",
            "00:01:15 log sent m1",
            "00:01:15 changed c",
            "00:01:15 store -");
        Console.WriteLine("PASS Send later trace: refused, too long or from another account it is held; still connecting, a failed check or an account not listed yet waits");
    }

    // Once sending, it cannot be cancelled, edited, sent again or forgotten by a reset.
    private static async Task SendingRefusesAsync()
    {
        var trace = new Trace();
        using var rig = new Rig(trace);
        rig.Sender.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Scheduled.StartAsync();
        var item = await rig.Scheduled.ScheduleAsync(Chat, "sending words", rig.Clock.GetUtcNow().AddMinutes(1));
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        trace.Mark("refusals");
        Check(!await rig.Scheduled.CancelAsync(item.Id) && await rig.Scheduled.TakeForEditAsync(item.Id) is null && !await rig.Scheduled.SendNowAsync(item.Id));
        Check(await rig.Scheduled.ForgetAsync(_ => true) == 0 && rig.Scheduled.IsSendingIn(id => id == Chat));
        await rig.MoveAsync(TimeSpan.FromMinutes(5));
        Check(rig.Sender.Calls == 1 && rig.Scheduled.Find(item.Id)?.State == ScheduledSendState.Sending);
        rig.Sender.Block.SetResult(new SendReceipt(Chat, "pending-blocked"));
        // The row leaves the list before the sent log, its change and the store's delete are traced, so wait for the
        // delete, the trace's last line, before comparing: under a full run's load they land a moment later.
        await Until(() => rig.Scheduled.Find(item.Id) is null && trace.Last("store") == "store -");
        trace.Expect("sending refuses",
            "00:00:00 changed *",
            "00:00:00 ask",
            "00:00:00 store m1:Waiting",
            "00:00:00 log scheduled m1 in_min=1",
            "00:00:00 changed c",
            "00:01:00 ask",
            "00:01:00 store m1:Sending",
            "00:01:00 log due m1 late_s=0",
            "00:01:00 changed c",
            "00:01:00 send m1 stored=Sending",
            "00:01:00 -- refusals",
            "00:06:00 log sent m1",
            "00:06:00 changed c",
            "00:06:00 store -");
        Console.WriteLine("PASS Send later trace: a message already sending refuses Cancel, Edit, Send now and a reset, and is called once");
    }

    // The alarm, Send now and a connection coming back can all act on one message at once: it is sent once. Each runs
    // on one interface thread (UiThread), as in the app, so they meet only where one of them waits. Drain lets
    // everything already posted to that thread run first; Settle polls only where something arrives from another thread
    // (the alarm's timer hops through the thread pool before its pass is posted).
    private static async Task RacesAsync()
    {
        {
            // Waiting for its service; then it connects, Send now is pressed twice and the alarm's retry comes,
            // together.
            var trace = new Trace();
            using var ui = new UiThread();
            using var rig = new Rig(trace, ui: ui);
            rig.Sender.Connected = false;
            await ui.InvokeAsync(rig.Scheduled.StartAsync);
            var item = await ui.Run(() => rig.Scheduled.ScheduleAsync(Chat, "raced words", rig.Clock.GetUtcNow().AddMinutes(1)));
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            rig.Sender.Connected = true;
            var now = ui.Run(() => rig.Scheduled.SendNowAsync(item.Id));
            var again = ui.Run(() => rig.Scheduled.SendNowAsync(item.Id));
            rig.Clock.Advance(TimeSpan.FromSeconds(15));
            await Task.WhenAll(now, again);
            await rig.Scheduled.Idle;
            Check(rig.Sender.Calls == 1 && rig.Scheduled.All.Count == 0 && trace.Count("log due") == 1 && trace.Count("log sent") == 1);
            Check(trace.Count("store m1:Sending") == 1 && trace.Last("store") == "store -");
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Sender.Calls == 1);
        }
        {
            // Send now pressed while the alarm's pass is asking the service, and the service connects meanwhile.
            var trace = new Trace();
            using var ui = new UiThread();
            using var rig = new Rig(trace, ui: ui);
            await ui.InvokeAsync(rig.Scheduled.StartAsync);
            var item = await ui.Run(() => rig.Scheduled.ScheduleAsync(Chat, "asked words", rig.Clock.GetUtcNow().AddMinutes(1)));
            var asking = new TaskCompletionSource();
            rig.Sender.PermissionGate = asking.Task;
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            await Until(() => rig.Sender.Asked > 0);
            var pressed = ui.Run(() => rig.Scheduled.SendNowAsync(item.Id));
            await ui.Drain();
            Check(trace.Count("log send_now") == 1 && rig.Sender.Calls == 0);
            rig.Sender.Connected = false; rig.Sender.Connected = true;
            asking.SetResult();
            Check(await pressed);
            await rig.Scheduled.Idle;
            Check(rig.Sender.Calls == 1 && rig.Scheduled.All.Count == 0 && trace.Count("log due") == 1 && trace.Count("store m1:Sending") == 1);
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Sender.Calls == 1);
        }
        {
            // Send now as the alarm hands the message over, and again once its call is out: still one call.
            var trace = new Trace();
            using var ui = new UiThread();
            using var rig = new Rig(trace, ui: ui);
            rig.Sender.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await ui.InvokeAsync(rig.Scheduled.StartAsync);
            var item = await ui.Run(() => rig.Scheduled.ScheduleAsync(Chat, "once words", rig.Clock.GetUtcNow().AddMinutes(1)));
            var alarm = rig.MoveAsync(TimeSpan.FromMinutes(1));
            var pressed = ui.Run(() => rig.Scheduled.SendNowAsync(item.Id));
            await alarm; await pressed;
            Check(rig.Sender.Calls == 1 && trace.Count("store m1:Sending") == 1);
            await rig.MoveAsync(TimeSpan.FromSeconds(15));
            Check(!await ui.Run(() => rig.Scheduled.SendNowAsync(item.Id)));
            Check(rig.Sender.Calls == 1 && trace.Count("store m1:Sending") == 1);
            rig.Sender.Block.SetResult(new SendReceipt(Chat, "pending-once"));
            // Polled: the blocked call's answer runs its continuations on the thread pool first
            // (RunContinuationsAsynchronously), and only from there reaches the interface thread.
            await Until(() => rig.Scheduled.All.Count == 0);
            Check(rig.Sender.Calls == 1);
        }
        Console.WriteLine("PASS Send later trace: the alarm, Send now and a connection coming back together send a message once");
    }

    // The store is slow: a pass or a command waits at its write while the others act. Each check holds one write
    // (TraceStore.HoldNext) and, while it is pending, runs Send now, Cancel, Edit, another alarm and a reconnect; then
    // it lets the write finish.
    private static async Task HeldWritesAsync()
    {
        {
            // The pass is saving the message as sending: it is sending already, so nothing else may act on it.
            var trace = new Trace();
            using var ui = new UiThread();
            using var rig = new Rig(trace, ui: ui);
            await ui.InvokeAsync(rig.Scheduled.StartAsync);
            var item = await ui.Run(() => rig.Scheduled.ScheduleAsync(Chat, "held sending words", rig.Clock.GetUtcNow().AddMinutes(1)));
            var write = rig.Store.HoldNext();
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            // Polled: the alarm's pass reaches the interface thread through the thread pool.
            await Until(() => rig.Store.Held == 1);
            trace.Mark("sending held");
            Check(!await ui.Run(() => rig.Scheduled.SendNowAsync(item.Id)));
            Check(!await ui.Run(() => rig.Scheduled.CancelAsync(item.Id)));
            Check(await ui.Run(() => rig.Scheduled.TakeForEditAsync(item.Id)) is null);
            rig.Sender.Connected = false; rig.Sender.Connected = true;
            rig.Clock.Advance(TimeSpan.FromSeconds(15));
            Check(rig.Sender.Calls == 0);
            write.SetResult();
            await rig.Scheduled.Idle;
            Check(rig.Sender.Calls == 1 && rig.Scheduled.All.Count == 0);
            trace.Expect("held while saving sending",
                "00:00:00 changed *",
                "00:00:00 ask",
                "00:00:00 store m1:Waiting",
                "00:00:00 log scheduled m1 in_min=1",
                "00:00:00 changed c",
                "00:01:00 ask",
                "00:01:00 -- sending held",
                "00:01:15 store m1:Sending",
                "00:01:15 log due m1 late_s=15",
                "00:01:15 changed c",
                "00:01:15 send m1 stored=Sending",
                "00:01:15 log sent m1",
                "00:01:15 changed c",
                "00:01:15 store -");
        }
        {
            // Send now is saving a held message as waiting: a second Send now, the alarm's pass and a reconnect come
            // meanwhile. The pass leaves a message whose change is on its way to that change, so it asks nothing; the
            // second Send now waits for the first to be kept, then is made from it. (A save of the whole list would let
            // the pass ask the service and mark the message sending in memory while the first save waited, and a
            // Cancel then would be refused.)
            var trace = new Trace();
            using var ui = new UiThread();
            using var rig = new Rig(trace, ui: ui);
            rig.Sender.Permission = new(false, $"Synthetic refusal");
            await ui.InvokeAsync(rig.Scheduled.StartAsync);
            var item = await ui.Run(() => rig.Scheduled.ScheduleAsync(Chat, "held send now words", rig.Clock.GetUtcNow().AddMinutes(1)));
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Scheduled.Find(item.Id)?.Reason == ScheduledSendReason.Refused);
            rig.Sender.Permission = new(true, $"");
            var write = rig.Store.HoldNext();
            var first = ui.Run(() => rig.Scheduled.SendNowAsync(item.Id));
            await ui.Drain();
            Check(rig.Store.Held == 1);
            trace.Mark("send now held");
            var second = ui.Run(() => rig.Scheduled.SendNowAsync(item.Id));
            await ui.Drain();
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            await ui.Drain();
            Check(trace.Count("ask") == 2 && !second.IsCompleted);
            rig.Sender.Connected = false; rig.Sender.Connected = true;
            Check(rig.Sender.Calls == 0);
            write.SetResult();
            Check(await first && await second);
            await rig.Scheduled.Idle;
            Check(rig.Sender.Calls == 1 && rig.Scheduled.All.Count == 0);
            trace.Expect("held while Send now saves",
                "00:00:00 changed *",
                "00:00:00 ask",
                "00:00:00 store m1:Waiting",
                "00:00:00 log scheduled m1 in_min=1",
                "00:00:00 changed c",
                "00:01:00 ask",
                "00:01:00 store m1:NotSent/Refused",
                "00:01:00 log overdue_held m1 reason=refused",
                "00:01:00 changed c",
                "00:01:00 -- send now held",
                "00:02:00 store m1:Waiting",
                "00:02:00 log send_now m1",
                "00:02:00 changed c",
                "00:02:00 store m1:Waiting",
                "00:02:00 log send_now m1",
                "00:02:00 changed c",
                "00:02:00 ask",
                "00:02:00 store m1:Sending",
                "00:02:00 log due m1 late_s=0",
                "00:02:00 changed c",
                "00:02:00 send m1 stored=Sending",
                "00:02:00 log sent m1",
                "00:02:00 changed c",
                "00:02:00 store -");
        }
        {
            // The pass is saving a late message as not sent: Send now and a reconnect come meanwhile, then another
            // alarm. Send now waits for the hold to be kept and is made from it, at the time it is made.
            var trace = new Trace();
            using var ui = new UiThread();
            using var rig = new Rig(trace, ui: ui);
            await ui.InvokeAsync(rig.Scheduled.StartAsync);
            var item = await ui.Run(() => rig.Scheduled.ScheduleAsync(Chat, "held hold words", rig.Clock.GetUtcNow().AddMinutes(1)));
            var write = rig.Store.HoldNext();
            rig.Clock.Advance(TimeSpan.FromMinutes(20));
            // Polled: the alarm's pass reaches the interface thread through the thread pool.
            await Until(() => rig.Store.Held == 1);
            trace.Mark("hold held");
            var pressed = ui.Run(() => rig.Scheduled.SendNowAsync(item.Id));
            await ui.Drain();
            rig.Sender.Connected = false; rig.Sender.Connected = true;
            rig.Clock.Advance(TimeSpan.FromSeconds(15));
            Check(rig.Sender.Calls == 0);
            write.SetResult();
            Check(await pressed);
            await rig.Scheduled.Idle;
            Check(rig.Sender.Calls == 1 && rig.Scheduled.All.Count == 0);
            trace.Expect("held while holding",
                "00:00:00 changed *",
                "00:00:00 ask",
                "00:00:00 store m1:Waiting",
                "00:00:00 log scheduled m1 in_min=1",
                "00:00:00 changed c",
                "00:20:00 -- hold held",
                "00:20:15 store m1:NotSent/Late",
                "00:20:15 log overdue_held m1 reason=late",
                "00:20:15 changed c",
                "00:20:15 store m1:Waiting",
                "00:20:15 log send_now m1",
                "00:20:15 changed c",
                "00:20:15 ask",
                "00:20:15 store m1:Sending",
                "00:20:15 log due m1 late_s=0",
                "00:20:15 changed c",
                "00:20:15 send m1 stored=Sending",
                "00:20:15 log sent m1",
                "00:20:15 changed c",
                "00:20:15 store -");
        }
        {
            // The same, with Edit instead of Send now: the words go back to the composer and nothing is sent.
            var trace = new Trace();
            using var ui = new UiThread();
            using var rig = new Rig(trace, ui: ui);
            await ui.InvokeAsync(rig.Scheduled.StartAsync);
            var item = await ui.Run(() => rig.Scheduled.ScheduleAsync(Chat, "held edit words", rig.Clock.GetUtcNow().AddMinutes(1)));
            var write = rig.Store.HoldNext();
            rig.Clock.Advance(TimeSpan.FromMinutes(20));
            // Polled: the alarm's pass reaches the interface thread through the thread pool.
            await Until(() => rig.Store.Held == 1);
            trace.Mark("hold held");
            var edited = ui.Run(() => rig.Scheduled.TakeForEditAsync(item.Id));
            await ui.Drain();
            rig.Clock.Advance(TimeSpan.FromSeconds(15));
            write.SetResult();
            Check(await edited is { Text: "held edit words" });
            await rig.Scheduled.Idle;
            await rig.MoveAsync(TimeSpan.FromMinutes(5));
            Check(rig.Sender.Calls == 0 && rig.Scheduled.All.Count == 0);
            trace.Expect("edit while holding",
                "00:00:00 changed *",
                "00:00:00 ask",
                "00:00:00 store m1:Waiting",
                "00:00:00 log scheduled m1 in_min=1",
                "00:00:00 changed c",
                "00:20:00 -- hold held",
                "00:20:15 store m1:NotSent/Late",
                "00:20:15 log overdue_held m1 reason=late",
                "00:20:15 changed c",
                "00:20:15 store -",
                "00:20:15 log cancelled m1 by=edit",
                "00:20:15 changed c");
        }
        Console.WriteLine("PASS Send later trace: while a write is held, Send now, Cancel, Edit, another alarm and a reconnect still make one send");
    }

    // The PC sleeps or the clock jumps: the window is judged from the message's time, so a jump past it holds the
    // message.
    private static async Task ClockJumpAsync()
    {
        var trace = new Trace();
        using var rig = new Rig(trace);
        await rig.Scheduled.StartAsync();
        await rig.Scheduled.ScheduleAsync(Chat, "slept words", rig.Clock.GetUtcNow().AddHours(1));
        await rig.Scheduled.ScheduleAsync(Chat, "edge words", rig.Clock.GetUtcNow().AddHours(4));
        await rig.Scheduled.ScheduleAsync(Chat, "woke words", rig.Clock.GetUtcNow().AddHours(5));
        trace.Mark("asleep");
        await rig.MoveAsync(TimeSpan.FromHours(3));
        trace.Mark("asleep again");
        await rig.MoveAsync(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(10));
        trace.Mark("asleep once more");
        await rig.MoveAsync(TimeSpan.FromMinutes(59));
        trace.Expect("clock jump",
            "00:00:00 changed *",
            "00:00:00 ask",
            "00:00:00 store m1:Waiting",
            "00:00:00 log scheduled m1 in_min=60",
            "00:00:00 changed c",
            "00:00:00 ask",
            "00:00:00 store m1:Waiting m2:Waiting",
            "00:00:00 log scheduled m2 in_min=240",
            "00:00:00 changed c",
            "00:00:00 ask",
            "00:00:00 store m1:Waiting m2:Waiting m3:Waiting",
            "00:00:00 log scheduled m3 in_min=300",
            "00:00:00 changed c",
            "00:00:00 -- asleep",
            "03:00:00 store m1:NotSent/Late m2:Waiting m3:Waiting",
            "03:00:00 log overdue_held m1 reason=late",
            "03:00:00 changed c",
            "03:00:00 -- asleep again",
            "04:10:00 ask",
            "04:10:00 store m1:NotSent/Late m2:Sending m3:Waiting",
            "04:10:00 log due m2 late_s=600",
            "04:10:00 changed c",
            "04:10:00 send m2 stored=Sending",
            "04:10:00 log sent m2",
            "04:10:00 changed c",
            "04:10:00 store m1:NotSent/Late m3:Waiting",
            "04:10:00 -- asleep once more",
            "05:09:00 ask",
            "05:09:00 store m1:NotSent/Late m3:Sending",
            "05:09:00 log due m3 late_s=540",
            "05:09:00 changed c",
            "05:09:00 send m3 stored=Sending",
            "05:09:00 log sent m3",
            "05:09:00 changed c",
            "05:09:00 store m1:NotSent/Late");
        Console.WriteLine("PASS Send later trace: woken past the window a message is held as late; at exactly ten minutes, or within them, it goes once");
    }

    // Stored as sending, but quitting began or the store refused: it is waiting again (put back, or never changed in
    // the store) and nothing is called.
    private static async Task BeginInterruptedAsync()
    {
        {
            var trace = new Trace();
            using var rig = new Rig(trace);
            await rig.Scheduled.StartAsync();
            await rig.Scheduled.ScheduleAsync(Chat, "quit words", rig.Clock.GetUtcNow().AddMinutes(1));
            var gate = new TaskCompletionSource();
            rig.Store.Gate = gate.Task;
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            await Until(() => rig.Store.Waiting > 0);
            rig.Scheduled.Stop();
            rig.Store.Gate = null;
            gate.SetResult();
            await rig.Scheduled.Idle;
            Check(rig.Sender.Calls == 0);
            trace.Expect("quit while storing sending",
                "00:00:00 changed *",
                "00:00:00 ask",
                "00:00:00 store m1:Waiting",
                "00:00:00 log scheduled m1 in_min=1",
                "00:00:00 changed c",
                "00:01:00 ask",
                "00:01:00 store m1:Sending",
                "00:01:00 store m1:Waiting");
        }
        {
            var trace = new Trace();
            using var rig = new Rig(trace);
            await rig.Scheduled.StartAsync();
            await rig.Scheduled.ScheduleAsync(Chat, "unsaved words", rig.Clock.GetUtcNow().AddMinutes(1));
            rig.Store.FailWrites = true;
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            rig.Store.FailWrites = false;
            await rig.MoveAsync(TimeSpan.FromSeconds(30));
            await rig.MoveAsync(TimeSpan.FromSeconds(30));
            trace.Expect("store refuses sending",
                "00:00:00 changed *",
                "00:00:00 ask",
                "00:00:00 store m1:Waiting",
                "00:00:00 log scheduled m1 in_min=1",
                "00:00:00 changed c",
                "00:01:00 ask",
                "00:01:00 store! m1:Sending",
                "00:01:00 log waiting m1 reason=unsaved",
                "00:02:00 ask",
                "00:02:00 store m1:Sending",
                "00:02:00 log due m1 late_s=60",
                "00:02:00 changed c",
                "00:02:00 send m1 stored=Sending",
                "00:02:00 log sent m1",
                "00:02:00 changed c",
                "00:02:00 store -");
        }
        Console.WriteLine("PASS Send later trace: quitting or a refused store while a message is being marked sending puts it back as waiting and calls nothing");
    }

    // What the outbox decides ends the schedule: refused, uncertain, cleared by a sign-out, or refused before
    // submitting.
    private static async Task OutcomesAsync()
    {
        async Task<string[]> RunAsync(Action<Rig> arrange, Action<Rig>? during = null)
        {
            var trace = new Trace();
            using var rig = new Rig(trace);
            await rig.Scheduled.StartAsync();
            await rig.Scheduled.ScheduleAsync(Chat, "outcome words", rig.Clock.GetUtcNow().AddMinutes(1));
            arrange(rig);
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            if (during is not null) { during(rig); await Until(() => rig.Scheduled.All.Count == 0); }
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Sender.Calls <= 1);
            return trace.Lines(skip: 5);
        }
        Trace.ExpectLines("rejected", await RunAsync(rig => rig.Sender.Failure = new SendException(false, $"Synthetic rejection")),
            "00:01:00 ask",
            "00:01:00 store m1:Sending",
            "00:01:00 log due m1 late_s=0",
            "00:01:00 changed c",
            "00:01:00 send m1 stored=Sending",
            "00:01:00 log rejected m1",
            "00:01:00 changed c",
            "00:01:00 store -");
        Trace.ExpectLines("unknown", await RunAsync(rig => rig.Sender.Failure = new SendException(true, $"Synthetic unknown")),
            "00:01:00 ask",
            "00:01:00 store m1:Sending",
            "00:01:00 log due m1 late_s=0",
            "00:01:00 changed c",
            "00:01:00 send m1 stored=Sending",
            "00:01:00 log unknown m1",
            "00:01:00 changed c",
            "00:01:00 store -");
        Trace.ExpectLines("cleared", await RunAsync(rig => rig.Sender.Block = new(TaskCreationOptions.RunContinuationsAsynchronously), rig => rig.Outbox.Clear()),
            "00:01:00 ask",
            "00:01:00 store m1:Sending",
            "00:01:00 log due m1 late_s=0",
            "00:01:00 changed c",
            "00:01:00 send m1 stored=Sending",
            "00:01:00 log cleared m1",
            "00:01:00 changed c",
            "00:01:00 store -");
        Trace.ExpectLines("outbox full", await RunAsync(rig =>
            {
                rig.Outbox.Hold = TimeSpan.FromHours(1);
                for (var held = 0; held < 100; held++) _ = rig.Outbox.SendAsync(Chat, "held words", holdFor: rig);
            }),
            "00:01:00 ask",
            "00:01:00 store m1:Sending",
            "00:01:00 log due m1 late_s=0",
            "00:01:00 changed c",
            "00:01:00 store m1:NotSent/Refused",
            "00:01:00 log overdue_held m1 reason=refused",
            "00:01:00 changed c");
        Console.WriteLine("PASS Send later trace: rejected, uncertain or cleared by the outbox the schedule ends; refused before submitting it is held, never retried");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Scheduled send trace assertion failed at ScheduledSendTraceChecks.cs:{line}"); }

    // One ordered record per scenario, shared by every run of it, as the real runs share a disk and a clock. Messages
    // are named m1, m2… in the order the store first holds them, so a trace reads the same whatever their random ids.
    private sealed class Trace
    {
        private readonly List<string> lines = [];
        private readonly Dictionary<string, string> labels = new(StringComparer.Ordinal), tags = new(StringComparer.Ordinal);
        public ManualClock? Clock;

        public string Label(ScheduledSend item)
        {
            lock (lines)
            {
                if (labels.TryGetValue(item.Id, out var known)) return known;
                var label = "m" + (labels.Count + 1);
                labels[item.Id] = label; tags[ScheduledSends.Tag(item.Id)] = label;
                return label;
            }
        }
        public void Add(string line)
        {
            var at = Clock is null ? TimeSpan.Zero : Clock.GetUtcNow() - Start;
            lock (lines) lines.Add($"{(int)at.TotalHours:00}:{at.Minutes:00}:{at.Seconds:00} {line}");
        }
        public void Mark(string what) => Add("-- " + what);
        public void Log(string line)
        {
            // scheduled-send <step> id=<tag> chat=<tag>[ detail]
            var parts = line.Split(' ');
            if (parts[0] != "scheduled-send") return;
            string label;
            lock (lines) label = tags.GetValueOrDefault(parts[2]["id=".Length..], "?");
            var chat = parts[3] == "chat=" + ScheduledSends.Tag(Chat) ? "" : " " + parts[3];
            Add($"log {parts[1]} {label}{chat}{(parts.Length > 4 ? " " + string.Join(' ', parts[4..]) : "")}");
        }
        public string[] Lines(int skip = 0) { lock (lines) return [.. lines.Skip(skip)]; }
        public int Count(string part) { lock (lines) return lines.Count(line => line.Contains(part, StringComparison.Ordinal)); }
        public string? Last(string kind) { lock (lines) return lines.LastOrDefault(line => line[9..].StartsWith(kind, StringComparison.Ordinal))?[9..]; }

        public void Expect(string scenario, params string[] expected) => ExpectLines(scenario, Lines(), expected);
        public static void ExpectLines(string scenario, string[] actual, params string[] expected)
        {
            if (actual.SequenceEqual(expected)) return;
            Console.WriteLine($"TRACE {scenario} (expected {expected.Length} lines, got {actual.Length}):");
            foreach (var line in actual) Console.WriteLine("  " + line);
            throw new Exception($"Scheduled send trace differs: {scenario}");
        }
    }

    // One run of the app over a store and clock a later run can share: its own outbox, interrupted record and schedule.
    private sealed class Rig : IDisposable
    {
        public ManualClock Clock { get; }
        public TraceStore Store { get; }
        public Sender Sender { get; }
        public Outbox Outbox { get; }
        public PrivateState State { get; }
        private readonly SendLater sendLater;
        public InterruptedSends Interrupted => sendLater.Interrupted;
        public ScheduledSends Scheduled => sendLater.Scheduled;
        public string? Scope { get; set; }
        public Tokens Tokens { get; } = new();

        // ui: the interface thread passes run on, as the app gives its dispatcher; without one they run where the alarm
        // wakes.
        public Rig(Trace trace, TraceStore? store = null, ManualClock? clock = null, UiThread? ui = null)
        {
            Clock = clock ?? new ManualClock(Start); Store = store ?? new TraceStore(trace);
            trace.Clock = Clock;
            Sender = new Sender(trace, Store);
            Outbox = new Outbox(Sender, []);
            State = new PrivateState(Store, Tokens);
            // As the window's composed client builds it.
            sendLater = new SendLater(Outbox, Sender, Sender, State, ui, trace.Log, Clock, _ => Task.FromResult(Scope));
            Scheduled.Changed += (_, chat) => trace.Add("changed " + (chat == "" ? "*" : chat == Chat ? "c" : chat));
        }

        public async Task MoveAsync(TimeSpan by) { Clock.Advance(by); await Scheduled.Idle; }
        public void Dispose() { sendLater.Dispose(); Outbox.Dispose(); }
    }

    // The signed-in identity the profile is made from; a check changes it as another account signing in would.
    private sealed class Tokens : IAccessTokenStore
    {
        public volatile string Token = "synthetic-trace-token";
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(Token);
    }

    // Records each write of the scheduled list as the states it holds; "store!" is one that failed. Profiles are named
    // k1, k2… in the order they are written, and only one other than the first is named in the trace.
    private sealed class TraceStore(Trace trace) : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);
        private readonly List<string> keys = [];
        public volatile bool FailWrites;
        public volatile Task? Gate;
        public int Waiting;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.TryGetValue(key, out var value) ? value.ToArray() : null); }
        // The next write or delete of the list waits until the check releases it, as a slow disk holds one; whatever is
        // saved meanwhile queues behind it in the class under test, not here.
        private TaskCompletionSource? next;
        public int Held;
        public TaskCompletionSource HoldNext() { var write = new TaskCompletionSource(); next = write; return write; }
        private Task? TakeHeld()
        {
            if (Interlocked.Exchange(ref next, null) is not { } write) return null;
            Interlocked.Increment(ref Held);
            return write.Task;
        }
        public async Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            var scheduled = key.StartsWith("scheduled:", StringComparison.Ordinal);
            if (scheduled && TakeHeld() is { } held) await held;
            if (scheduled && Gate is { } gate) { Interlocked.Increment(ref Waiting); await gate; }
            if (scheduled) trace.Add((FailWrites ? "store!" : "store") + KeyLabel(key) + " " + Describe(value));
            if (FailWrites) throw new IOException("synthetic write failure");
            lock (values) values[key] = value.ToArray();
        }
        public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            var scheduled = key.StartsWith("scheduled:", StringComparison.Ordinal);
            if (scheduled && TakeHeld() is { } held) await held;
            if (scheduled) trace.Add("store" + KeyLabel(key) + " -");
            lock (values) values.Remove(key);
        }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]); }

        private string KeyLabel(string key)
        {
            lock (keys)
            {
                if (!keys.Contains(key)) keys.Add(key);
                var index = keys.IndexOf(key);
                return index == 0 ? "" : $"(k{index + 1})";
            }
        }

        private string Describe(byte[] value) => string.Join(' ', System.Text.Json.JsonSerializer.Deserialize<ScheduledSend[]>(value)!
            .Select(item => $"{trace.Label(item)}:{item.State}{(item.Reason == ScheduledSendReason.None ? "" : "/" + item.Reason)}"));

        // What the store holds for this text now, as the service sees the call.
        public string StoredStateOf(string text)
        {
            byte[][] all;
            lock (values) all = [.. values.Where(pair => pair.Key.StartsWith("scheduled:", StringComparison.Ordinal)).Select(pair => pair.Value)];
            var item = all.SelectMany(bytes => System.Text.Json.JsonSerializer.Deserialize<ScheduledSend[]>(bytes)!).FirstOrDefault(found => found.Text == text);
            return item is null ? "none" : $"{trace.Label(item)} stored={item.State}";
        }
    }

    // Counts every call to the service and records it with what the store held for that message at that moment.
    private sealed class Sender(Trace trace, TraceStore store) : IMessageSender, IMessageActions, IProviderConnectionState
    {
        public int Calls, Asked;
        public volatile bool Connected = true, TraceConnected;
        public SendPermission Permission = new(true, $"");
        public Exception? PermissionFailure, Failure;
        public Task? PermissionGate;
        public TaskCompletionSource<SendReceipt>? Block;
        public async Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default)
        {
            trace.Add("ask");
            Interlocked.Increment(ref Asked);
            if (PermissionGate is { } gate) await gate;
            if (PermissionFailure is { } failure) throw failure;
            return Permission;
        }
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            var count = Interlocked.Increment(ref Calls);
            trace.Add("send " + store.StoredStateOf(text));
            if (Failure is { } failure) return Task.FromException<SendReceipt>(failure);
            return Block?.Task ?? Task.FromResult(new SendReceipt(chatId, "pending-" + count));
        }
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default)
        {
            var count = Interlocked.Increment(ref Calls);
            var stored = store.StoredStateOf(text);
            trace.Add($"reply {stored.Split(' ')[0]} to={messageId} {stored.Split(' ')[1]}");
            return Task.FromResult(new SendReceipt(chatId, "reply-" + count));
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new BackendException(BackendFailure.NotReady, $"Synthetic send is not known yet.");
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MessageActionOptions(true, [], []));
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool AnyConnected => Connected;
        public bool IsConnected(string chatId)
        {
            if (TraceConnected) trace.Add("connected? " + (Connected ? "yes" : "no"));
            return Connected;
        }
        public bool IsScopeConnected(string scope) => Connected;
    }

    // Time moves only when a check advances it; a timer fires when its moment is passed.
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset now = start;
        private readonly List<Timer> timers = [];
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by)
        {
            Timer[] due;
            lock (gate)
            {
                now += by;
                due = [.. timers.Where(t => t.Due <= now)];
                foreach (var timer in due) timers.Remove(timer);
            }
            foreach (var timer in due) timer.Fire();
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }
        private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due { get; private set; }
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    clock.timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = clock.now + dueTime;
                    clock.timers.Add(this);
                }
                return true;
            }
            public void Dispose() { lock (clock.gate) clock.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
