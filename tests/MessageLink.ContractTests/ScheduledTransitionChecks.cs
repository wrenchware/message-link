using System.Diagnostics;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ScheduledRig;
using Rig = ScheduledRig;

// The randomized transition check: ScheduledSends driven through the interface the window uses, over the shared rig,
// by seeded random steps (custody among all three values, stale settles, the five commands with held, lost,
// refused, conflicting or unsupported answers, another device's changes, the server firing, the clock past due times
// and the send window, a failed PC save, a change of profile, a restart). After each step the module settles and what
// it draws is judged against what the fake server and the PC's store hold, counted by message: every message has words
// of its own, so a PC row and the server row its move made are one message. Seeds default to 3;
// MESSAGELINK_SCHEDULED_SEEDS and MESSAGELINK_SCHEDULED_FIRST run many, and MESSAGELINK_SCHEDULED_TRACE=1 prints each
// step to follow a failing seed. Nothing here reaches a service or an account.
internal static class ScheduledTransitionChecks
{
    private const string ChatA = "messenger:scheduled-walk-a", ChatB = "messenger:scheduled-walk-b";
    private const string KeyA = "synthetic-walk-token-a", KeyB = "synthetic-walk-token-b";
    private const int Steps = 60;
    // How long one step's own call may take before the walk fails rather than hangs.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);
    // Seeds that found a bug, run every time whatever the seed range. A change to the walk moves every seed's path, so
    // each bug also has a check of its own below. 156: a Google reset whose PC save fails must not drop the messages
    // from view while the store keeps them for the next run to send (ResetUnsavedAsync).
    private static readonly int[] Regressions = [156];

    public static async Task RunAsync()
    {
        await ResetUnsavedAsync();
        var count = Number("MESSAGELINK_SCHEDULED_SEEDS", 3);
        var first = Number("MESSAGELINK_SCHEDULED_FIRST", 1);
        var failed = new List<int>();
        (int Seed, TimeSpan Took) slowest = (0, TimeSpan.Zero);
        foreach (var seed in Regressions.Concat(Enumerable.Range(first, count)).Distinct())
        {
            var watch = Stopwatch.StartNew();
            try { await new Walk(seed).RunAsync(); }
            catch (Exception failure)
            {
                failed.Add(seed);
                Console.WriteLine($"FAIL Scheduled sends (transitions): seed {seed}: {failure.Message}");
                continue;
            }
            if (watch.Elapsed > slowest.Took) slowest = (seed, watch.Elapsed);
            Console.WriteLine($"PASS Scheduled sends (transitions): seed {seed}, {Steps} random steps: no message drawn twice or missing, sent twice, still drawn as being scheduled once answered, or drawn under another profile ({watch.ElapsedMilliseconds} ms)");
        }
        Console.WriteLine($"Scheduled sends (transitions): {count} seeds from {first} and regression seeds {string.Join(",", Regressions)}; slowest seed {slowest.Seed} took {slowest.Took.TotalMilliseconds:0} ms");
        if (failed.Count > 0) throw new Exception("Scheduled transition seeds failed: " + string.Join(",", failed));
    }

    // Found by the walk (seed 156): a Google reset whose save on the PC fails leaves its messages as they were, drawn,
    // cancellable and still in the store, instead of dropping them from view while the store keeps them for the next
    // run to send. The failure reaches the reset as it came.
    private static async Task ResetUnsavedAsync()
    {
        using var rig = Rig.Linked(Custody.Pc);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var now = rig.Clock.GetUtcNow();
        var first = await rig.Scheduled.ScheduleAsync(ChatA, "synthetic reset words one", now.AddMinutes(5));
        var second = await rig.Scheduled.ScheduleAsync(ChatA, "synthetic reset words two", now.AddMinutes(6));
        var other = await rig.Scheduled.ScheduleAsync(ChatB, "synthetic reset words other", now.AddMinutes(7));
        var failing = true;
        rig.Store.FailWhen = key => failing && key.StartsWith("scheduled:", StringComparison.Ordinal);
        Exception? thrown = null;
        try { await rig.Scheduled.ForgetAsync(chat => chat == ChatA); }
        catch (IOException failure) { thrown = failure; }
        failing = false;
        await rig.SettleAsync();
        Check(thrown is not null, "the reset said nothing of the failed save");
        Check(rig.Scheduled.All.Select(item => item.Id).SequenceEqual([first.Id, second.Id, other.Id]), "the messages the reset could not remove are not drawn");
        Check((await rig.SavedAsync()).Select(item => item.Id).SequenceEqual([first.Id, second.Id, other.Id]));
        // Tried again with the store working: removed, here and in the store, and never sent.
        Check(await rig.Scheduled.ForgetAsync(chat => chat == ChatA) == 2);
        Check(rig.Scheduled.All.Single().Id == other.Id && (await rig.SavedAsync()).Single().Id == other.Id);
        await rig.MoveAsync(TimeSpan.FromMinutes(7));
        Check(rig.Sender.Texts.SequenceEqual(["synthetic reset words other"]), string.Join(",", rig.Sender.Texts));
        Console.WriteLine("PASS Scheduled sends (transitions): a Google reset whose save on the PC fails leaves its messages drawn and kept, and removes them when tried again");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ScheduledTransitionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static int Number(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value > 0 ? value : fallback;

    private sealed class Walk(int seed)
    {
        private readonly Random random = new(seed);
        private Rig rig = null!;
        private FakeLink Link => rig.Link!;
        // Every message there has been, by its words: the credential it belongs to and its time (now, once a Send now
        // of it was taken).
        private readonly Dictionary<string, Message> messages = new(StringComparer.Ordinal);
        private sealed class Message(string? key, DateTimeOffset due, bool neverSent = false)
        {
            public string? Key { get; } = key;
            public DateTimeOffset Due { get; set; } = due;
            // The accepted residual risk: a moved send whose server copy has already gone, pressed again once custody
            // is back on the PC, which then sends it too.
            public bool Residual { get; set; }
            // Saved as sending by an earlier run: it may have gone, so it must never go again.
            public bool NeverSent { get; } = neverSent;
        }
        // What earlier runs' outboxes were handed, and the words already judged as sent.
        private readonly List<string> sentBefore = [];
        private readonly HashSet<string> judged = new(StringComparer.Ordinal);
        // Commands stopped at the server's door, and the words of each create among them.
        private readonly List<Pending> pending = [];
        private sealed record Pending(string What, Task Task, Hold Hold, string? Scheduling);
        // Stand-ins this run made, by id, and when their create's answer was lost: drawn as scheduling for fifteen
        // seconds from then, never after.
        private readonly Dictionary<string, DateTimeOffset> standIns = new(StringComparer.Ordinal);
        private readonly List<string> ids = [];
        private readonly List<string> trail = [];
        private int made;

        public async Task RunAsync()
        {
            rig = Rig.Linked(Pick(Custody.Unknown, Custody.Pc, Custody.Server, Custody.Server));
            Watch();
            try
            {
                Link.PublishesBeforeAnswering = random.Next(2) == 0;
                await SeedAsync();
                await rig.Scheduled.StartAsync().WaitAsync(Patience);
                await rig.SettleAsync();
                if (Tracing) await TraceAsync(0, "start");
                await VerifyAsync("start");
                for (var step = 1; step <= Steps; step++)
                {
                    // The server fires a message a Send now asked for at once, or (as it may) only at its next look,
                    // keeping the row meanwhile.
                    Link.FiresOnSendNow = random.Next(2) == 0;
                    var what = await StepAsync();
                    trail.Add($"{step}: {what}");
                    await rig.SettleAsync();
                    rig.Store.FailWhen = null;
                    Link.ClearPlans();
                    if (Tracing) await TraceAsync(step, what);
                    await VerifyAsync(what);
                }
                while (pending.Count > 0) await ReleaseAsync(0);
                await rig.SettleAsync();
                await VerifyAsync("all released");
                // The service connected and time moved on, so whatever was waiting to go goes, and is counted.
                rig.Sender.Connected = true;
                await rig.MoveAsync(ScheduledSendEngine.RetryInterval);
                Link.FireDue();
                await rig.SettleAsync();
                await VerifyAsync("drained");
            }
            catch (Exception failure)
            {
                throw new Exception($"{failure.Message} after: {string.Join(" | ", trail.TakeLast(12))}", failure);
            }
            finally
            {
                foreach (var held in pending) held.Hold.Release();
                rig.Dispose();
            }
        }

        // What an earlier run left: the PC's own rows for an older server (one perhaps saved as sending as that run
        // ended), another profile's, another device's rows on the server and a stand-in this device kept.
        private async Task SeedAsync()
        {
            var now = rig.Clock.GetUtcNow();
            rig.Tokens.Key = KeyB;
            await WriteAsync(Enumerable.Range(0, random.Next(3)).Select(_ => Local(KeyB, now)).ToArray());
            if (random.Next(2) == 0) Put(KeyB, now);
            rig.Tokens.Key = KeyA;
            var rows = Enumerable.Range(0, 2 + random.Next(4)).Select(_ => Local(KeyA, now)).ToList();
            if (random.Next(4) == 0)
            {
                var words = Words(KeyA, now.AddMinutes(-3), neverSent: true);
                rows.Add(new ScheduledSend("local:scheduled:walk-" + Guid.NewGuid().ToString("N")[..10], ChatA, words, now.AddMinutes(-3), now.AddHours(-1),
                    State: ScheduledSendState.Sending, SendingAt: now.AddMinutes(-2)));
            }
            await WriteAsync([.. rows]);
            for (var i = random.Next(3); i > 0; i--) Put(KeyA, now);
            if (random.Next(3) == 0)
            {
                var due = now.AddMinutes(30 + random.Next(120));
                var op = "walk-standin-" + seed;
                await Link.KeepStandInAsync(await rig.State.ProfileAsync(), new StandInRecord(new ScheduledSend(ScheduledIds.Of(op), Chat(), Words(KeyA, due), due, now.AddHours(-1)), op));
            }
        }

        private async Task WriteAsync(ScheduledSend[] rows)
        {
            if (rows.Length > 0) await rig.State.WriteAsync((await rig.State.ProfileAsync())!, "scheduled", "all", rows);
        }

        private ScheduledSend Local(string key, DateTimeOffset now)
        {
            var due = now.AddMinutes(1 + random.Next(180));
            return new ScheduledSend("local:scheduled:walk-" + Guid.NewGuid().ToString("N")[..10], Chat(), Words(key, due), due, now.AddHours(-1));
        }

        // Another device's message on the server, under the profile of this credential.
        private void Put(string? key, DateTimeOffset now)
        {
            var due = now.AddMinutes(1 + random.Next(180));
            var saved = rig.Tokens.Key;
            rig.Tokens.Key = key;
            Link.Put(new ScheduledSend(ScheduledIds.Of("walk-other-" + Guid.NewGuid().ToString("N")), Chat(), Words(key, due), due, now));
            rig.Tokens.Key = saved;
        }

        private string Words(string? key, DateTimeOffset due, bool neverSent = false)
        {
            var words = $"synthetic walk {seed}-{++made}";
            messages[words] = new Message(key, due, neverSent);
            return words;
        }

        // ---- The steps ----

        private async Task<string> StepAsync()
        {
            (int Weight, Func<Task<string>> Step)[] steps =
            [
                (14, ScheduleAsync),
                // Moved sends are the likeliest to hide a bug: pressed more often while there are some.
                (rig.Scheduled.All.Any(item => item.Reason == ScheduledSendReason.Moved) ? 30 : 18, SendNowAsync),
                (7, () => CommandOnAsync("cancel", id => rig.Scheduled.CancelAsync(id), Verb.Cancel, Verb.Discard)),
                (7, () => CommandOnAsync("edit", id => rig.Scheduled.TakeForEditAsync(id), Verb.Edit, Verb.Discard)),
                (2, () => CommandAsync("forget", () => rig.Scheduled.ForgetAsync(chat => chat == ChatA), null, Verb.Cancel, Verb.Discard)),
                (9, () => Task.FromResult(FlipCustody())),
                (3, StaleSettleAsync),
                (5, () => Task.FromResult(AnotherDevice())),
                (4, () => Task.FromResult($"server fired {Link.FireDue()}")),
                (10, () => Task.FromResult(MoveClock())),
                (3, ChangeProfileAsync),
                // Only while a command is at the door, and a restart only while none is.
                (pending.Count > 0 ? 10 : 0, () => ReleaseAsync(random.Next(pending.Count))),
                (pending.Count > 0 ? 0 : 2, RestartAsync),
                (2, () => { rig.Sender.Connected = !rig.Sender.Connected; return Task.FromResult($"connected={rig.Sender.Connected}"); }),
                (3, HeldReadAsync),
            ];
            var roll = random.Next(steps.Sum(step => step.Weight));
            foreach (var (weight, step) in steps)
            {
                if (roll < weight) return await step();
                roll -= weight;
            }
            throw new InvalidOperationException("No step was chosen.");
        }

        private async Task<string> ScheduleAsync()
        {
            var now = rig.Clock.GetUtcNow();
            // Now and then a time already gone, which is refused.
            var due = random.Next(12) == 0 ? now.AddMinutes(-1) : now.AddMinutes(1 + random.Next(150));
            var words = Words(rig.Tokens.Key, due);
            var chat = Chat();
            return await CommandAsync("schedule", async () =>
            {
                Scheduled(await rig.Scheduled.ScheduleAsync(chat, words, due));
            }, words, Verb.Create);
        }

        // A create's answer was lost: a stand-in, drawn as scheduling for fifteen seconds from now.
        private void Scheduled(ScheduledSend item)
        {
            if (item.Reason == ScheduledSendReason.Scheduling) standIns[item.Id] = rig.Clock.GetUtcNow();
        }

        // A moved send is the likeliest to hide a bug, so one is chosen when there is one, with its second save (the PC
        // copy's removal, after the fence) failing often.
        private async Task<string> SendNowAsync()
        {
            var moved = rig.Scheduled.All.Where(item => item.Reason == ScheduledSendReason.Moved).ToArray();
            if (moved.Length > 0 && random.Next(4) != 0)
            {
                var item = moved[random.Next(moved.Length)];
                if (random.Next(3) != 0) FailSave("scheduled:", skip: 1);
                return await CommandAsync("send now (moved)", SendNowOf(item.Id), null, Verb.Create, Verb.SendNow);
            }
            return await CommandOnAsync("send now", id => SendNowOf(id)(), Verb.SendNow, Verb.Create);
        }

        // A Send now, as the window presses it. Taken, the message's time is now, for the send window. One taken on a
        // moved send under the PC's custody whose server copy has gone already is the accepted residual risk,
        // which the PC's engine sends a second time. Refused, it changes nothing; failed, it may have been taken.
        private Func<Task> SendNowOf(string id)
        {
            var item = rig.Scheduled.Find(id);
            var residual = item is { Reason: ScheduledSendReason.Moved } && Link.Custody == Custody.Pc && Link.Fired.Any(fired => fired.Text == item.Text);
            return async () =>
            {
                var taken = false;
                var failed = false;
                // One that failed may have been taken all the same (the engine moves the time before it saves), and the
                // window shows nothing of it. Or not: the store still holds its own time, which a load of the list
                // brings back (seed 5772), so either time is the message's and the later one judges it.
                try { taken = await rig.Scheduled.SendNowAsync(id); }
                catch (Exception) { failed = true; throw; }
                finally
                {
                    if ((taken || failed) && item is not null && messages.TryGetValue(item.Text, out var message))
                    {
                        var now = rig.Clock.GetUtcNow();
                        message.Due = (taken || now > message.Due) ? now : message.Due;
                        if (residual) message.Residual = true;
                    }
                }
            };
        }

        // Every redraw is looked at too, as the window draws it: a message drawn twice for a moment, then once by the
        // time the step settles, is still drawn twice. Read on whatever thread raised it; a read torn by a change on
        // another thread is not judged.
        private string? seenTwice;
        private void Watch()
        {
            var scheduled = rig.Scheduled;
            scheduled.Changed += (_, chatId) =>
            {
                if (seenTwice is not null) return;
                try
                {
                    var drawn = chatId.Length == 0 ? scheduled.All : scheduled.ForChat(chatId);
                    if (drawn.GroupBy(item => item.Text).FirstOrDefault(group => group.Count() > 1) is { } twice) seenTwice = $"'{twice.Key}' was drawn {twice.Count()} times at a redraw";
                }
                catch (Exception) { /* torn by a change elsewhere */ }
            };
        }

        // A command on a row drawn now, or now and then on one that has gone.
        private async Task<string> CommandOnAsync(string name, Func<string, Task> command, params Verb[] verbs)
        {
            var drawn = rig.Scheduled.All;
            foreach (var item in drawn) if (!ids.Contains(item.Id)) ids.Add(item.Id);
            if (drawn.Count == 0 && ids.Count == 0) return name + " (nothing drawn)";
            var id = drawn.Count > 0 && random.Next(8) != 0 ? drawn[random.Next(drawn.Count)].Id : ids[random.Next(ids.Count)];
            return await CommandAsync(name, () => command(id), null, verbs);
        }

        // Runs a command as the window would, with now and then a failed PC save, an answer planned for one of its
        // calls, or one of its calls held at the server's door (then it is pending, released by a later step). What it
        // throws is what the window is shown; anything else fails the walk.
        private async Task<string> CommandAsync(string name, Func<Task> command, string? scheduling, params Verb[] verbs)
        {
            var detail = name;
            if (random.Next(6) == 0) detail += " " + FailSave(random.Next(5) == 0 ? "refused:" : "scheduled:", random.Next(3));
            if (random.Next(3) == 0)
            {
                var verb = verbs[random.Next(verbs.Length)];
                var answer = Pick(Answer.Lost, Answer.LostUnreached, Answer.Refused, Answer.Conflict, Answer.AlreadySending, Answer.Unsupported, Answer.Offline);
                Link.Plan(verb, answer);
                detail += $" {verb}={answer}";
            }
            Hold? hold = null;
            var held = verbs[random.Next(verbs.Length)];
            if (random.Next(4) == 0) hold = Link.HoldNext(held);
            var task = TolerateAsync(command);
            if (hold is not null)
            {
                await Task.WhenAny(task, hold.Reached).WaitAsync(Patience);
                if (!task.IsCompleted)
                {
                    pending.Add(new Pending(detail, task, hold, scheduling));
                    return detail + $" (held at {held})";
                }
                Link.Disarm(held);
            }
            await task.WaitAsync(Patience);
            return detail;
        }

        private static async Task TolerateAsync(Func<Task> command)
        {
            // What the window is shown: the module's own sentences, the offline and unresolved-edit exceptions and the
            // PC's IOException. Anything else (a collection changed while read, an object used once disposed, a missing
            // value) is a fault of the module's, never an answer, and fails the walk.
            try { await command(); }
            catch (Exception failure) when (IsAnswer(failure)) { }
        }

        // Every sentence the module and the link throw as InvalidOperationException or ArgumentException; the link's
        // lost-answer words reach Schedule that way too.
        private static readonly HashSet<string> Sentences = new(StringComparer.Ordinal)
        {
            ScheduledSends.NotConnectedSentence, "Sign in to a service before scheduling a message.", "Too many messages are scheduled. Send or cancel some first.",
            "Message Link can't tell which account this conversation belongs to yet. Try again in a moment.", "The server could not keep this message. Try again.",
            HostedScheduledSends.StandInNotKeptSentence, HostedScheduledSends.GoneSentence, FakeLink.RefusedSentence, ScheduledServerLink.UnsupportedSentence,
            ScheduledServerLink.DiscardUnsupportedSentence, ScheduledServerLink.UnknownSentence, "There is nothing to schedule.", "Choose a time that hasn't passed yet.",
        };

        private static bool IsAnswer(Exception failure) => failure is IOException or ScheduledOfflineException
            || (failure.GetType() == typeof(InvalidOperationException) || failure.GetType() == typeof(ArgumentException)) && Sentences.Contains(failure.Message);

        private async Task<string> ReleaseAsync(int at)
        {
            var held = pending[at];
            pending.RemoveAt(at);
            held.Hold.Release();
            await held.Task.WaitAsync(Patience);
            return "released " + held.What;
        }

        private string FailSave(string kind, int skip)
        {
            var left = skip;
            rig.Store.FailWhen = key => key.StartsWith(kind, StringComparison.Ordinal) && Interlocked.Decrement(ref left) == -1;
            return $"(save {skip + 1} of {kind} fails)";
        }

        private string FlipCustody()
        {
            // Unknown is the shortest-lived in the app (an answer on its way), so it is the least often chosen.
            var to = Pick(Custody.Unknown, Custody.Pc, Custody.Pc, Custody.Server, Custody.Server);
            Link.Custody = to;
            return "custody " + to;
        }

        // A custody answer held while a newer change is asked for behind it, with time passing and a command pressed
        // meanwhile; then both answer.
        private async Task<string> StaleSettleAsync()
        {
            var hold = Link.HoldCustody();
            var first = Pick(Custody.Unknown, Custody.Pc, Custody.Server);
            Link.Custody = first;
            await hold.Reached.WaitAsync(Patience);
            var then = Pick(Custody.Unknown, Custody.Pc, Custody.Server);
            Link.Custody = then;
            var detail = $"stale settle {first} then {then}";
            if (random.Next(2) == 0) { rig.Clock.Advance(TimeSpan.FromMinutes(1 + random.Next(12))); detail += ", time passed"; }
            if (random.Next(2) == 0) detail += ", " + await ScheduleAsync();
            hold.Release();
            return detail;
        }

        // Another device, or the server itself: a new message, a change of one (a new time), or one cancelled from
        // there.
        private string AnotherDevice()
        {
            var now = rig.Clock.GetUtcNow();
            var profile = Profile(rig.Tokens.Key);
            var mine = Link.Rows.Where(row => row.Profile == profile).ToArray();
            var roll = random.Next(3);
            if (roll == 0 || mine.Length == 0) { Put(rig.Tokens.Key, now); return "another device scheduled"; }
            var row = mine[random.Next(mine.Length)];
            if (roll == 1 && row.Item.State != ScheduledSendState.Sending)
            {
                var due = now.AddMinutes(1 + random.Next(60));
                messages[row.Item.Text].Due = due;
                Link.Put(row.Item with { Due = due, State = ScheduledSendState.Waiting, Reason = ScheduledSendReason.None });
                return "another device moved one";
            }
            Link.Remove(row.Item.Id);
            return "another device cancelled one";
        }

        private string MoveClock()
        {
            var by = Pick(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(16), LocalAlarm.Longest, TimeSpan.FromMinutes(2), ScheduledSendEngine.RetryInterval,
                ScheduledSendEngine.CancelGrace, ScheduledSendEngine.SendWindow + TimeSpan.FromMinutes(1), TimeSpan.FromHours(2));
            rig.Clock.Advance(by);
            // The server's engine fires within moments of a message's time.
            var fired = random.Next(10) < 7 ? Link.FireDue() : 0;
            return $"clock +{by}, server fired {fired}";
        }

        // The device joins its server again (a new credential), or its credential goes: the reconnect that follows, or
        // only the replica's next event, tells the module.
        private Task<string> ChangeProfileAsync()
        {
            var to = Pick<string?>(KeyA, KeyB, null);
            if (to == rig.Tokens.Key) to = to == KeyA ? KeyB : KeyA;
            rig.Tokens.Key = to;
            var announced = random.Next(3) != 0;
            if (announced) Link.RaiseServerChanged(); else Link.RaiseRowsChanged();
            return Task.FromResult($"profile {(to is null ? "none" : to == KeyA ? "A" : "B")} ({(announced ? "reconnect" : "rows event")})");
        }

        // A read of the replica held while the profile changes or a message is scheduled, then let through. The
        // Schedule is awaited only after the read is let through: one that must read the replica first waits behind it,
        // as it would in the app.
        private async Task<string> HeldReadAsync()
        {
            var read = Link.HoldNext(Verb.Read);
            Link.RaiseRowsChanged();
            await read.Reached.WaitAsync(Patience);
            if (random.Next(2) == 0)
            {
                var changed = await ChangeProfileAsync();
                read.Release();
                return "held read, " + changed;
            }
            var now = rig.Clock.GetUtcNow();
            var due = now.AddMinutes(1 + random.Next(150));
            var words = Words(rig.Tokens.Key, due);
            var scheduling = TolerateAsync(async () =>
            {
                Scheduled(await rig.Scheduled.ScheduleAsync(Chat(), words, due));
            });
            read.Release();
            await scheduling.WaitAsync(Patience);
            return "held read, schedule";
        }

        // The app closes and opens again: a new module, outbox and sender over the same store, server and clock. Only
        // with nothing pending, as a command still at the door belongs to the run that ends.
        private async Task<string> RestartAsync()
        {
            lock (rig.Sender.Texts) sentBefore.AddRange(rig.Sender.Texts);
            rig = rig.Again();
            Watch();
            logged = 0;
            try { await rig.Scheduled.StartAsync().WaitAsync(Patience); }
            catch (IOException) { /* The PC's list could not be read; the module draws the server's rows all the same. */ }
            return "restart";
        }

        // ---- The judge ----

        private async Task VerifyAsync(string step)
        {
            var key = rig.Tokens.Key;
            var profile = Profile(key);
            var now = rig.Clock.GetUtcNow();
            var drawn = rig.Scheduled.All;
            string Name(string words) => $"'{words}'";
            // Drawn once, by message and by id.
            if (seenTwice is { } twiceSeen) Fail(twiceSeen);
            foreach (var chat in new[] { ChatA, ChatB })
                if (!rig.Scheduled.ForChat(chat).Select(item => item.Id).Order(StringComparer.Ordinal).SequenceEqual(drawn.Where(item => item.ChatId == chat).Select(item => item.Id).Order(StringComparer.Ordinal)))
                    Fail($"the conversation draws other rows than the list for {chat}");
            foreach (var twice in drawn.GroupBy(item => item.Text).Where(group => group.Count() > 1))
                Fail($"{Name(twice.Key)} is drawn {twice.Count()} times ({string.Join(", ", twice.Select(item => item.Id + " " + item.State + "/" + item.Reason))})");
            foreach (var twice in drawn.GroupBy(item => item.Id).Where(group => group.Count() > 1)) Fail($"id {twice.Key} is drawn twice");
            // Nothing of another profile, and nothing at all with none.
            if (key is null && drawn.Count > 0) Fail($"{drawn.Count} messages are drawn with no profile");
            foreach (var item in drawn)
            {
                if (!messages.TryGetValue(item.Text, out var message)) Fail($"{Name(item.Text)} is drawn and was never made");
                else if (message.Key != key) Fail($"{Name(item.Text)} of {Who(message.Key)} is drawn under {Who(key)}");
            }
            // Every message the server or this PC's store holds for this profile, which may still send, is drawn; and
            // every stand-in this device keeps.
            if (profile is not null)
                foreach (var row in Link.Rows.Where(row => row.Profile == profile))
                    if (drawn.All(item => item.Text != row.Item.Text)) Fail($"{Name(row.Item.Text)}, which the server holds ({row.Item.State}), is not drawn");
            foreach (var item in await rig.SavedAsync())
                if (item.State != ScheduledSendState.Sending && drawn.All(found => found.Text != item.Text)) Fail($"{Name(item.Text)}, which the PC's store holds ({item.State}/{item.Reason}), is not drawn");
            foreach (var stand in Link.StandIns)
                if (drawn.All(item => item.Id != stand.Item.Id)) Fail($"the stand-in {Name(stand.Item.Text)} is not drawn");
            // Handed to a send path at most once, the server's firing and this PC's outboxes together; never one an
            // earlier run may have sent; never late by itself.
            List<string> local;
            lock (rig.Sender.Texts) local = [.. sentBefore, .. rig.Sender.Texts];
            var fired = Link.Fired.Select(item => item.Text).ToList();
            // The server fires a message only under the profile it was made for: one made under another is a send
            // through the wrong profile, even if it is never drawn there.
            foreach (var row in Link.FiredRows)
                // Filed as the fake files it: "" for none.
                if (messages.TryGetValue(row.Item.Text, out var made) && (Profile(made.Key) ?? "") != row.Profile)
                    Fail($"{Name(row.Item.Text)} of {Who(made.Key)} was made and fired on the server under another profile");
            // The residual risk allows its one second send: once by the server, once by this PC, never twice by either.
            foreach (var twice in local.Concat(fired).GroupBy(words => words, StringComparer.Ordinal).Where(group => group.Count() > 1))
                if (!messages[twice.Key].Residual || local.Count(words => words == twice.Key) > 1 || fired.Count(words => words == twice.Key) > 1)
                    Fail($"{Name(twice.Key)} was sent {twice.Count()} times");
            foreach (var words in local.Where(judged.Add))
            {
                var message = messages[words];
                if (message.NeverSent) Fail($"{Name(words)}, saved as sending by an earlier run, was sent again");
                if (now - message.Due > ScheduledSendEngine.SendWindow) Fail($"{Name(words)} was sent by itself {now - message.Due} after its time");
            }
            foreach (var words in fired) if (messages[words].NeverSent) Fail($"{Name(words)}, saved as sending by an earlier run, was made and fired");
            // A message being scheduled is drawn so only while its create is at the door; a stand-in for its fifteen
            // seconds.
            foreach (var item in drawn.Where(item => item.Reason == ScheduledSendReason.Scheduling))
            {
                if (item.Id.StartsWith("scheduling:", StringComparison.Ordinal))
                {
                    if (pending.All(entry => entry.Scheduling != item.Text)) Fail($"{Name(item.Text)} is still drawn as being scheduled after its answer came");
                }
                else if (!standIns.TryGetValue(item.Id, out var lost) || now >= lost + TimeSpan.FromSeconds(15)) Fail($"the stand-in {Name(item.Text)} is still drawn as scheduling");
            }

            void Fail(string what) => throw new Exception($"seed {seed} at '{step}': {what}");
        }

        // MESSAGELINK_SCHEDULED_TRACE=1 prints, after each step, what is drawn, what the server and the PC's store
        // hold, what was sent and the module's new log lines, to follow a failing seed. The words and ids are the
        // walk's own, invented here.
        private static readonly bool Tracing = Environment.GetEnvironmentVariable("MESSAGELINK_SCHEDULED_TRACE") == "1";
        private int logged;

        private async Task TraceAsync(int step, string what)
        {
            static string Row(ScheduledSend item) => $"{item.Text[(item.Text.LastIndexOf(' ') + 1)..]}[{item.Id[..Math.Min(item.Id.Length, 22)]}..{ScheduledSends.Tag(item.Id)} {item.State}/{item.Reason}]";
            Console.WriteLine($"  {seed}.{step} {what} | custody={Link.Custody} key={Who(rig.Tokens.Key)} now=+{rig.Clock.GetUtcNow() - Rig.Start}");
            Console.WriteLine("    drawn:  " + string.Join(" ", rig.Scheduled.All.Select(Row)));
            Console.WriteLine("    server: " + string.Join(" ", Link.Rows.Select(row => Row(row.Item) + (row.Profile == Profile(KeyA) ? "A" : row.Profile == Profile(KeyB) ? "B" : "-"))));
            Console.WriteLine("    store:  " + string.Join(" ", (await rig.SavedAsync()).Select(Row)));
            lock (rig.Sender.Texts) Console.WriteLine("    sent:   " + string.Join(" ", sentBefore.Concat(rig.Sender.Texts).Select(words => "pc:" + words[(words.LastIndexOf(' ') + 1)..]).Concat(Link.Fired.Select(item => "server:" + item.Text[(item.Text.LastIndexOf(' ') + 1)..]))));
            var lines = rig.Lines;
            if (lines.Count < logged) logged = 0;
            foreach (var line in lines.Skip(logged)) Console.WriteLine("    log:    " + line);
            logged = lines.Count;
        }

        private static string? Profile(string? key) => NotificationIdentity.ProfileOf(key);
        private static string Who(string? key) => key is null ? "no profile" : key == KeyA ? "profile A" : "profile B";

        private string Chat() => random.Next(2) == 0 ? ChatA : ChatB;
        private T Pick<T>(params T[] values) => values[random.Next(values.Length)];
    }
}
