using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// ScheduledSendEngine on its own ports: a manual clock, a store and an outlet standing in for the outbox, all fakes.
// What a server firing for its clients relies on: Sending is kept before the outlet is called, a message found sending
// at load is carried as interrupted and never handed over again, and one message goes once however the alarm, Send now
// and a reconnect meet.
internal static class ScheduledSendEngineChecks
{
    private const string Chat = "messenger:engine-thread";
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 10, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await KeptBeforeCallAsync();
        await InterruptedAtLoadAsync();
        await RacesAsync();
        await ClockJumpAsync();
        await RetiredRefusalIsOnlyForTheMessageItNamesAsync();
        await ProgressNotKeptStaysUnkeptAsync();
        await ResetKeepsToItsProfileAsync();
        await HeldAfterSendingStaysActionableAsync();
        await FailedSendNowKeepsCancelGraceAsync();
        await CheckedAfterTheAskAsync();
        await ReplayedCreateOverAnOwedRemovalAsync();
    }

    // A message the outlet sent whose removal the store did not keep is still stored as sending. A create of its id
    // replayed meanwhile (the journal had forgotten it) is refused as gone: made, it would be written over that row as
    // waiting and go a second time. This store, unlike a server's, makes it over any row.
    private static async Task ReplayedCreateOverAnOwedRemovalAsync()
    {
        using var rig = new Rig();
        await rig.Engine.StartAsync();
        const string Id = "synthetic:replayed";
        await rig.Engine.ScheduleAsync(Chat, "replayed words", Start.AddMinutes(1), id: Id);
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        Check(rig.Outlet.Calls.Count == 1);
        rig.Store.FailWhen = changes => changes.Any(change => change.After is null);
        rig.Outlet.Answer(Id, OutgoingState.Pending);
        await rig.Engine.Idle;
        Check(rig.Store.Saved is [{ Id: Id, State: ScheduledSendState.Sending }] && rig.Engine.Find(Id) is null);
        var replayed = await Record(rig.Engine.ScheduleAsync(Chat, "replayed words", Start.AddMinutes(5), id: Id));
        Check(replayed is ScheduledIdRetiredException);
        await rig.MoveAsync(TimeSpan.FromMinutes(10));
        Check(rig.Outlet.Calls.Count == 1 && rig.Store.Saved.Length == 0);
        Console.WriteLine("PASS Send later engine: a create replayed while a sent message's removal is still owed to the store is refused as gone, never made again over its row");
    }

    // Scheduling asks the service how long a message may be before the checks that must hold when the message is added:
    // a time that passes while it answers is refused, as a profile that changes or a count that fills meanwhile is.
    private static async Task CheckedAfterTheAskAsync()
    {
        using var rig = new Rig();
        await rig.Engine.StartAsync();
        rig.Conditions.During = () => rig.Clock.Skip(TimeSpan.FromMinutes(2));
        var refused = await Record(rig.Engine.ScheduleAsync(Chat, "asked words", Start.AddMinutes(1)));
        Check(refused is ArgumentException { Message: "Choose a time that hasn't passed yet." } && rig.Engine.All.Count == 0);
        Console.WriteLine("PASS Send later engine: a time that passes while the service is asked about the words is refused");
    }

    // A store refuses to make a message whose id it has retired, while another message is being made. The one that
    // named it is refused as retired; the other, made while the refused one's write was held, is its own change: kept,
    // and never told that it was retired (a caller would take its id as gone for good). A save of the whole list would
    // carry the refused message in the other's save and fail it too.
    private static async Task RetiredRefusalIsOnlyForTheMessageItNamesAsync()
    {
        // The app and server serialize engine continuations on one thread. Worker-thread rollbacks race List.Remove
        // instead of exercising the save interleaving, and can leave a refused item in this fixture's list.
        using var ui = new UiThread();
        using var rig = new Rig(ui);
        await ui.InvokeAsync(async () =>
        {
            await rig.Engine.StartAsync();
            rig.Store.Retires = list => list.FirstOrDefault(item => item.Text == "retired words") is { } gone ? [gone.Id] : null;
            var hold = rig.Store.HoldNext();
            var first = rig.Engine.ScheduleAsync(Chat, "retired words", Start.AddHours(1), id: "host:scheduled:retired");
            await Settle(() => rig.Store.Held == 1);
            // Both calls reach their pending write before returning: the first is drawn while it is in flight.
            var second = rig.Engine.ScheduleAsync(Chat, "other words", Start.AddHours(2), id: "host:scheduled:other");
            Check(rig.Engine.Find("host:scheduled:retired") is not null);
            hold.SetResult();
            var refused = await Record(first);
            var other = await Record(second);
            if (refused is not ScheduledIdRetiredException) throw new Exception("the message that was retired was not refused as retired");
            if (other is not null) throw new Exception("another message made meanwhile was not kept");
            Check(rig.Engine.All.Select(item => item.Id).SequenceEqual(["host:scheduled:other"]) && rig.Store.Saved.Select(item => item.Id).SequenceEqual(["host:scheduled:other"]));
        });
        Console.WriteLine("PASS Send later engine: a retired id refuses only the message that names it; another made meanwhile is kept");
    }

    // A piece's progress save that fails while other saves wait behind a slow one: the outlet is told it was not kept,
    // so the piece is not asked, and no other message's save writes it anyway. A save of the whole list asked for after
    // the progress was set in memory would carry it, so the store would count a piece never asked as gone, and a
    // restart would drop it.
    private static async Task ProgressNotKeptStaysUnkeptAsync()
    {
        using var ui = new UiThread();
        using var rig = new Rig(ui);
        await ui.InvokeAsync(async () =>
        {
            await rig.Engine.StartAsync();
            var piece = await rig.Engine.ScheduleAsync(Chat, "pieces words", Start.AddMinutes(1));
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Engine.Find(piece.Id) is { State: ScheduledSendState.Sending, TextSent: false });
            var hold = rig.Store.HoldNext();
            var slow = rig.Engine.ScheduleAsync(Chat, "slow words", Start.AddHours(1));
            await Settle(() => rig.Store.Held == 1);
            rig.Store.FailWhen = changes => changes.Any(change => change.Id == piece.Id);
            var progress = rig.Engine.SaveProgressAsync(piece with { TextSent = true });
            var after = rig.Engine.ScheduleAsync(Chat, "after words", Start.AddHours(2));
            hold.SetResult();
            await slow;
            Check(!await progress);
            await after;
            Check(rig.Engine.Find(piece.Id) is { State: ScheduledSendState.Sending, TextSent: false });
            Check(rig.Store.Saved.Single(saved => saved.Id == piece.Id) is { State: ScheduledSendState.Sending, TextSent: false } && rig.Store.Saved.Length == 3);
        });
        Console.WriteLine("PASS Send later engine: a progress save the store refused is not written by another message's save");
    }

    // A reset that waits for a change of its conversation's message while another profile is loaded empties nothing of
    // that profile.
    private static async Task ResetKeepsToItsProfileAsync()
    {
        using var ui = new UiThread();
        using var rig = new Rig(ui);
        await ui.InvokeAsync(async () =>
        {
            await rig.Engine.StartAsync();
            var hold = rig.Store.HoldNext();
            var making = rig.Engine.ScheduleAsync(Chat, "first profile words", Start.AddHours(1));
            await Settle(() => rig.Store.Held == 1);
            var reset = rig.Engine.ForgetAsync(chat => chat == Chat);
            var other = new ScheduledSend("local:scheduled:elsewhere", Chat, "other profile words", Start.AddHours(2), Start);
            rig.Store.Elsewhere = [other];
            rig.Store.Profile = "synthetic-other-profile";
            var loading = rig.Engine.LoadAsync();
            hold.SetResult();
            await Record(making);
            await loading;
            Check(await reset == 0 && rig.Store.Elsewhere.Single().Id == other.Id && rig.Engine.Find(other.Id) is not null);
        });
        Console.WriteLine("PASS Send later engine: a reset that waited while another profile was loaded empties nothing of that profile");
    }

    // Its window closes while Sending is saved, and the hold that follows is not kept: it was certainly not handed
    // over, so it is drawn held (Send now, Edit, Cancel) and the hold is written at the next pass, never left drawn as
    // sending for the rest of the run.
    private static async Task HeldAfterSendingStaysActionableAsync()
    {
        using var ui = new UiThread();
        using var rig = new Rig(ui);
        await ui.InvokeAsync(rig.Engine.StartAsync);
        var item = await ui.Run(() => rig.Engine.ScheduleAsync(Chat, "window words", Start.AddMinutes(1)));
        var write = rig.Store.HoldNext();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await Settle(() => rig.Store.Held == 1);
        rig.Clock.Skip(TimeSpan.FromMinutes(11));
        rig.Store.FailWhen = changes => changes.Any(change => change.Id == item.Id && change.After?.State == ScheduledSendState.NotSent);
        write.SetResult();
        await rig.Engine.Idle;
        await ui.Drain();
        Check(rig.Outlet.Calls.Count == 0 && rig.Engine.Find(item.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Late });
        Check(rig.Store.Saved.Single().State == ScheduledSendState.Sending);
        await rig.MoveAsync(LocalAlarm.Longest);
        Check(rig.Store.Saved.Single() is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Late } && rig.Outlet.Calls.Count == 0);
        Check(await ui.Run(() => rig.Engine.SendNowAsync(item.Id)));
        await rig.Engine.Idle;
        Check(rig.Outlet.Calls.Count == 1);
        Console.WriteLine("PASS Send later engine: a hold not kept after Sending was saved is drawn as held and written at the next pass");
    }

    // A cancel the store refused holds the message a minute past its time; a Send now the store refused after it leaves
    // that hold as it was.
    private static async Task FailedSendNowKeepsCancelGraceAsync()
    {
        using var rig = new Rig();
        await rig.Engine.StartAsync();
        var item = await rig.Engine.ScheduleAsync(Chat, "grace words", Start.AddMinutes(5));
        rig.Store.FailWhen = changes => changes.Any(change => change.Id == item.Id);
        Check(await Record(rig.Engine.CancelAsync(item.Id)) is IOException);
        rig.Store.FailWhen = changes => changes.Any(change => change.Id == item.Id);
        Check(await Record(rig.Engine.SendNowAsync(item.Id)) is IOException);
        await rig.MoveAsync(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        Check(rig.Outlet.Calls.Count == 0);
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        Check(rig.Outlet.Calls.Count == 1);
        Console.WriteLine("PASS Send later engine: a Send now the store refused keeps a refused cancel's minute of grace");
    }

    private static async Task<Exception?> Record(Task task)
    {
        try { await task; return null; }
        catch (Exception failure) { return failure; }
    }

    private static async Task KeptBeforeCallAsync()
    {
        using var rig = new Rig();
        await rig.Engine.StartAsync();
        var item = await rig.Engine.ScheduleAsync(Chat, "engine words", Start.AddMinutes(5));
        await rig.MoveAsync(TimeSpan.FromMinutes(5));
        // The outlet saw the store already holding it as sending, and was called once.
        Check(rig.Outlet.Calls.Single() == (item.Id, ScheduledSendState.Sending));
        rig.Outlet.Answer(item.Id, OutgoingState.Pending);
        Check(rig.Engine.All.Count == 0 && rig.Store.Saved.Length == 0);
        for (var pass = 0; pass < 3; pass++) await rig.MoveAsync(TimeSpan.FromMinutes(5));
        Check(rig.Outlet.Calls.Count == 1);
        Console.WriteLine("PASS Send later engine: on its own ports a due message is kept as sending before the outlet is called, once");
    }

    private static async Task InterruptedAtLoadAsync()
    {
        using var rig = new Rig();
        var left = new ScheduledSend("local:scheduled:left", Chat, "left words", Start.AddMinutes(-2), Start.AddHours(-1),
            State: ScheduledSendState.Sending, SendingAt: Start.AddMinutes(-2));
        var waiting = new ScheduledSend("local:scheduled:waiting", Chat, "waiting words", Start.AddMinutes(30), Start.AddHours(-1));
        rig.Store.Saved = [left, waiting];
        await rig.Engine.StartAsync();
        for (var pass = 0; pass < 3; pass++) await rig.MoveAsync(TimeSpan.FromMinutes(5));
        Check(rig.Outlet.Carried.Single() is { LocalId: "local:scheduled:left", CreatedAt: var at } && at == left.SendingAt);
        Check(rig.Outlet.Calls.Count == 0 && rig.Store.Saved.Select(item => item.Id).SequenceEqual([waiting.Id]));
        Console.WriteLine("PASS Send later engine: a message found sending at load is carried as interrupted and never handed over again");
    }

    // The alarm's retry, Send now (twice) and the service connecting, together, and again with Send now pressed while
    // the pass is still asking the service: one hand-over each time. On one interface thread, as in the app.
    private static async Task RacesAsync()
    {
        {
            using var ui = new UiThread();
            using var rig = new Rig(ui);
            rig.Conditions.Connected = false;
            await ui.InvokeAsync(rig.Engine.StartAsync);
            var item = await ui.Run(() => rig.Engine.ScheduleAsync(Chat, "raced words", Start.AddMinutes(1)));
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            rig.Conditions.Connected = true;
            var first = ui.Run(() => rig.Engine.SendNowAsync(item.Id));
            var second = ui.Run(() => rig.Engine.SendNowAsync(item.Id));
            rig.Clock.Advance(ScheduledSendEngine.RetryInterval);
            await Task.WhenAll(first, second);
            await rig.Engine.Idle;
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Outlet.Calls.Count == 1 && !await ui.Run(() => rig.Engine.SendNowAsync(item.Id)));
            await ui.InvokeAsync(() => { rig.Outlet.Answer(item.Id, OutgoingState.Pending); return Task.CompletedTask; });
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Outlet.Calls.Count == 1 && rig.Engine.All.Count == 0);
        }
        {
            using var ui = new UiThread();
            using var rig = new Rig(ui);
            await ui.InvokeAsync(rig.Engine.StartAsync);
            var item = await ui.Run(() => rig.Engine.ScheduleAsync(Chat, "asked words", Start.AddMinutes(1)));
            var asking = new TaskCompletionSource();
            rig.Conditions.Gate = asking.Task;
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            await Settle(() => rig.Conditions.Asked > 1);
            var pressed = ui.Run(() => rig.Engine.SendNowAsync(item.Id));
            await Settle(() => rig.Log.Count(line => line.Contains(" send_now ", StringComparison.Ordinal)) == 1);
            rig.Conditions.Connected = false; rig.Conditions.Connected = true;
            rig.Clock.Advance(ScheduledSendEngine.RetryInterval);
            asking.SetResult();
            Check(await pressed);
            await rig.Engine.Idle;
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Outlet.Calls.Count == 1);
        }
        Console.WriteLine("PASS Send later engine: the alarm, Send now and a reconnect meeting on one message hand it over once");
    }

    // The PC slept through the window: woken, the message is held as late, never sent; Send now then sends it once.
    private static async Task ClockJumpAsync()
    {
        using var rig = new Rig();
        await rig.Engine.StartAsync();
        var item = await rig.Engine.ScheduleAsync(Chat, "slept words", Start.AddMinutes(30));
        await rig.MoveAsync(TimeSpan.FromHours(8));
        Check(rig.Outlet.Calls.Count == 0 && rig.Engine.Find(item.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Late });
        Check(rig.Store.Saved.Single().State == ScheduledSendState.NotSent);
        Check(await rig.Engine.SendNowAsync(item.Id) && rig.Outlet.Calls.Count == 1);
        Console.WriteLine("PASS Send later engine: a clock that jumps past the window holds the message as late, and Send now sends it once");
    }

    private static async Task Settle(Func<bool> done)
    {
        for (var wait = 0; wait < 400 && !done(); wait++) await Task.Delay(5);
        Check(done());
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Scheduled send engine assertion failed at ScheduledSendEngineChecks.cs:{line}"); }

    private sealed class Rig : IDisposable
    {
        public readonly ManualClock Clock = new(Start);
        public readonly Store Store = new();
        public readonly Outlet Outlet;
        public readonly Conditions Conditions = new();
        public readonly List<string> Log = [];
        public readonly ScheduledSendEngine Engine;
        public Rig(UiThread? ui = null)
        {
            Outlet = new Outlet(Store);
            Engine = new ScheduledSendEngine(Store, Outlet, Conditions, Clock, ui, line => { lock (Log) Log.Add(line); });
        }
        public async Task MoveAsync(TimeSpan by) { Clock.Advance(by); await Engine.Idle; }
        public void Dispose() => Engine.Dispose();
    }

    private sealed class Store : IScheduledSendStore
    {
        public volatile ScheduledSend[] Saved = [];
        public int Writes, Held;
        // The next write waits until the check releases it, as a slow disk holds one; it lands when released.
        private TaskCompletionSource? next;
        public TaskCompletionSource HoldNext() { var write = new TaskCompletionSource(); next = write; return write; }
        // A store that never makes a message it has retired (a server's): the ids among the messages a change makes
        // that it refuses, or none.
        public Func<IReadOnlyList<ScheduledSend>, string[]?>? Retires;
        // The profile the store files under now; every profile but the first keeps Elsewhere.
        public const string First = "synthetic-engine-profile";
        public volatile string Profile = First;
        public volatile ScheduledSend[] Elsewhere = [];
        public Task<string?> ProfileAsync() => Task.FromResult<string?>(Profile);
        public Task<ScheduledSend[]?> ReadAsync(string profile) => Task.FromResult<ScheduledSend[]?>(profile == First ? Saved : Elsewhere);
        // The next change this names fails, once, as a full disk refuses one write.
        public volatile Func<IReadOnlyList<ScheduledRowChange>, bool>? FailWhen;
        public async Task ApplyAsync(string profile, IReadOnlyList<ScheduledRowChange> changes)
        {
            if (Interlocked.Exchange(ref next, null) is { } held) { Interlocked.Increment(ref Held); await held.Task; }
            if (FailWhen is { } failing && failing(changes)) { FailWhen = null; throw new IOException("synthetic write failure"); }
            if (Retires?.Invoke([.. changes.Where(change => change.Makes).Select(change => change.After!)]) is { } gone) throw new ScheduledIdRetiredException("retired", gone);
            Interlocked.Increment(ref Writes);
            if (profile == First) Saved = [.. ScheduledRowChange.Apply(Saved, changes)];
            else Elsewhere = [.. ScheduledRowChange.Apply(Elsewhere, changes)];
        }
    }

    // Stands in for the outbox: records each hand-over with the state the store held for it then, and answers when a
    // check says so.
    private sealed class Outlet(Store store) : IScheduledSendOutlet
    {
        public readonly List<(string Id, ScheduledSendState Stored)> Calls = [];
        public readonly List<InterruptedSend> Carried = [];
        private readonly Dictionary<string, OutgoingState> states = new(StringComparer.Ordinal);
        public event EventHandler<string>? Changed;
        public Task SendAsync(ScheduledSend item)
        {
            lock (Calls) Calls.Add((item.Id, store.Saved.Single(saved => saved.Id == item.Id).State));
            lock (states) states[item.Id] = OutgoingState.Sending;
            Changed?.Invoke(this, item.Id);
            return Task.CompletedTask;
        }
        public OutgoingState? StateOf(string id) { lock (states) return states.TryGetValue(id, out var state) ? state : null; }
        public void Answer(string id, OutgoingState state) { lock (states) states[id] = state; Changed?.Invoke(this, id); }
        public Task CarryInterruptedAsync(InterruptedSend send) { lock (Carried) Carried.Add(send); return Task.CompletedTask; }
    }

    private sealed class Conditions : IScheduledSendConditions
    {
        public volatile bool Connected = true;
        public int Asked;
        public Task? Gate;
        public Action? During;
        public bool TracksAccounts => false;
        public Task<string?> AccountOfAsync(string chatId) => throw new InvalidOperationException("No account is tracked here.");
        public bool IsConnected(string chatId) => Connected;
        public async Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Asked);
            During?.Invoke();
            if (Gate is { } gate) await gate;
            return new(true, "");
        }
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
        // Time passing inside a step (a slow check), with no timer firing until the next Advance.
        public void Skip(TimeSpan by) { lock (gate) now += by; }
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
