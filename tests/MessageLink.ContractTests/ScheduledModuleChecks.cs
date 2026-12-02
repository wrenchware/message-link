using System.Runtime.CompilerServices;
using MessageLink.Client;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ScheduledRig;
using Rig = ScheduledRig;

// ScheduledSends through the interface the window uses, over the shared rig: a fake link that models the server, the
// PC's store, a real outbox over a counting sender and a manual clock. The steady states are pinned here: under the
// PC's custody, under the server's and with none known yet. Nothing here reaches a service, an account or a real
// conversation.
internal static class ScheduledModuleChecks
{
    private const string Chat = "messenger:scheduled-module", Other = "messenger:scheduled-module-other";
    private const string Words = "synthetic module words";

    public static async Task RunAsync()
    {
        await SendLaterStartsNoScheduleAsync();
        await PcCustodyAsync();
        await UnknownCustodyRefusesAsync();
        await ServerScheduleAndBridgeAsync();
        await ServerCommandsAsync();
        await ServerStandInAsync();
        await ServerLostEditKeepsACopyAsync();
        await HeldNoticesOnceAsync();
        await CancelOfStandInReachesServerAsync();
        await StandInSurvivesARestartAsync();
        await StandInWithFilesAsync();
        await UnknownEditIsUnresolvedAsync();
        await FailedStandInSaveKeepsTheWordsAsync();
        await UnknownThenServerAtStartAsync();
        await PcThenServerAsync();
        await ServerThenPcAsync();
        await StaleSettleAsync();
        await ScheduleWhileCustodyFlipsAsync();
        await RevZeroIsNotCommandedAsync();
        await DeadlinesRedrawAsync();
        await MovedSendDrawnOnceAsync();
        await MovedSendFenceUnsavedAsync();
        await MovedSendRemovalFailsAsync();
        await MovedSendFenceRacesCustodyAsync();
        await MovedSendRevUnreadAsync();
        await StartReadFailsUnderServerAsync();
        await StartReadFailsUnderPcAsync();
        await StuckSendingBecomesInterruptedAsync();
        await StuckSendingInTheOutboxIsLeftAsync();
        await StuckSendingRecordUnsavedAsync();
    }

    // Custody moves to the PC while the fence is being saved, with the message's time come: no pass reads it back as
    // waiting and fires it beside the move, which the server then sends once.
    private static async Task MovedSendFenceRacesCustodyAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        var link = rig.Link!;
        var now = rig.Clock.GetUtcNow();
        var local = new ScheduledSend("local:scheduled:raced", Chat, Words, now.AddMinutes(1), now.AddHours(-1));
        await SeedAsync(rig, local);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        // Only the first save waits, as a slow disk does; the fence is that save.
        var disk = new TaskCompletionSource();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        rig.Store.GateOnly = "scheduled:";
        rig.Store.Gate = disk.Task;
        rig.Store.Writing = key =>
        {
            if (!key.StartsWith("scheduled:", StringComparison.Ordinal)) return;
            if (Interlocked.Increment(ref writes) == 1) { writing.TrySetResult(); return; }
            rig.Store.Gate = null;
            second.TrySetResult();
        };
        var create = link.HoldNext(Verb.Create);
        var moving = rig.Scheduled.SendNowAsync(local.Id);
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(2));
        link.Custody = Custody.Pc;
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Clock.Advance(LocalAlarm.Longest);
        // A pass that took custody now would read the list, the fence not yet in it, and save what it read: given the
        // moment to, before the fence's save ends. With the fence between passes no pass can, and this waits out its
        // bound.
        await Task.WhenAny(second.Task, Task.Delay(TimeSpan.FromMilliseconds(400)));
        disk.SetResult();
        await create.Reached.WaitAsync(TimeSpan.FromSeconds(2));
        await rig.SettleAsync();
        await rig.MoveAsync(LocalAlarm.Longest);
        Check(rig.Sender.Sends == 0, "the PC fired a message whose move had begun");
        link.Custody = Custody.Server;
        await rig.SettleAsync();
        create.Release();
        Check(await moving);
        await rig.MoveAsync(TimeSpan.FromSeconds(5));
        Check(rig.Sender.Sends == 0 && link.Fired.Single().Text == Words && (await rig.SavedAsync()).Length == 0, "a moved send went twice, or its PC copy stayed");
        Console.WriteLine("PASS Scheduled sends (module): custody moving to the PC while a moved send's fence is saved fires nothing from the PC, and the server sends it once");
    }

    // ---- A PC row stuck sending----

    // The PC's custody, a message due, and custody moving to the server just as its engine saves it as sending: the
    // outlet is never called. Once the server holds custody it becomes an interrupted send, is taken out of the PC's
    // list, and is never sent.
    private static async Task<(Rig Rig, ScheduledSend Item)> SendingAsCustodyMovesAsync()
    {
        var rig = Rig.Linked(Custody.Pc);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(1));
        var flipped = 0;
        rig.Store.Writing = key =>
        {
            if (key.StartsWith("scheduled:", StringComparison.Ordinal) && Interlocked.Exchange(ref flipped, 1) == 0) rig.Link!.Custody = Custody.Server;
        };
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        rig.Store.Writing = null;
        Check(flipped == 1 && rig.Sender.Sends == 0, "the message was handed to the outbox as custody moved");
        return (rig, item);
    }

    private static async Task StuckSendingBecomesInterruptedAsync()
    {
        var (rig, item) = await SendingAsCustodyMovesAsync();
        using var _ = rig;
        Check(rig.Interrupted.ForChat(Chat).Single().LocalId == item.Id, "a PC row left sending under the server's custody was not recorded as an interrupted send");
        // Nothing closed: it reads as a scheduled message that may not have gone.
        Check(MessageLink.Presentation.ViewModels.ComposerViewModel.InterruptedSendTextOf(rig.Interrupted.ForChat(Chat)) is var said && said.StartsWith("A scheduled message sent ", StringComparison.Ordinal)
            && said.EndsWith("may not have gone through. Check the conversation before sending it again.", StringComparison.Ordinal), "the stuck send was worded as cut off by Message Link closing");
        Check((await rig.SavedAsync()).Length == 0 && rig.Scheduled.All.Count == 0 && !rig.Scheduled.IsSendingIn(_ => true));
        // Nobody sends it, whatever custody does next.
        rig.Link!.Custody = Custody.Pc;
        await rig.SettleAsync();
        await rig.MoveAsync(LocalAlarm.Longest);
        await rig.MoveAsync(TimeSpan.FromMinutes(5));
        Check(rig.Sender.Sends == 0 && rig.Link.Fired.Count == 0 && rig.Scheduled.All.Count == 0 && rig.Interrupted.ForChat(Chat).Count == 1);
        // The outbox's own record of a scheduled message, carried from before a stop under the same id, takes the scheduled wording when the schedule carries it;
        // and a conversation holding it beside an ordinary send of this PC does not say Message Link closed either.
        await rig.Interrupted.CarryAsync(new InterruptedSend("local:outbox-first", Chat, rig.Clock.GetUtcNow(), "pending-1", null));
        await rig.Interrupted.CarryAsync(new InterruptedSend("local:outbox-first", Chat, rig.Clock.GetUtcNow(), null, null, Scheduled: true));
        Check(rig.Interrupted.ForChat(Chat).Single(send => send.LocalId == "local:outbox-first") is { Scheduled: true, PendingId: "pending-1" }, "the outbox's record of a scheduled send kept the ordinary wording");
        // The wording not saved: put back and thrown, so the schedule keeps its row and carries it again rather than
        // take an unsaved record for kept.
        await rig.Interrupted.CarryAsync(new InterruptedSend("local:unsaved", Chat, rig.Clock.GetUtcNow(), null, null));
        rig.Store.FailOnly = "refused:";
        rig.Store.FailWrites = true;
        var threw = false;
        try { await rig.Interrupted.CarryAsync(new InterruptedSend("local:unsaved", Chat, rig.Clock.GetUtcNow(), null, null, Scheduled: true)); }
        catch (IOException) { threw = true; }
        rig.Store.FailWrites = false;
        Check(threw && rig.Interrupted.ForChat(Chat).Single(send => send.LocalId == "local:unsaved") is { Scheduled: false }, "an unsaved scheduled wording was taken for kept");
        await rig.Interrupted.CarryAsync(new InterruptedSend("local:unsaved", Chat, rig.Clock.GetUtcNow(), null, null, Scheduled: true));
        Check(rig.Interrupted.ForChat(Chat).Single(send => send.LocalId == "local:unsaved") is { Scheduled: true });
        await rig.Interrupted.CarryAsync(new InterruptedSend("local:ordinary", Chat, rig.Clock.GetUtcNow(), null, null));
        Check(MessageLink.Presentation.ViewModels.ComposerViewModel.InterruptedSendTextOf(rig.Interrupted.ForChat(Chat)) == "4 messages may not have gone through. Check the conversation before sending them again.",
            "a scheduled send beside an ordinary one was worded as cut off by Message Link closing");
        Console.WriteLine("PASS Scheduled sends (module): a PC row saved as sending as custody moved to the server becomes an interrupted send, leaves the PC's list, is never sent, and reads as a scheduled message that may not have gone");
    }

    // One the outbox holds is the outbox's to settle: left as it is, and taken out when the outbox has its answer.
    private static async Task StuckSendingInTheOutboxIsLeftAsync()
    {
        using var rig = Rig.Linked(Custody.Pc);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var answer = new TaskCompletionSource<SendReceipt>();
        rig.Sender.Block = answer;
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(1));
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        Check(rig.Sender.Sends == 1 && rig.Outbox.Find(item.Id) is not null);
        rig.Link!.Custody = Custody.Server;
        await rig.SettleAsync();
        Check(rig.Interrupted.ForChat(Chat).Count == 0 && (await rig.SavedAsync()).Single() is { State: ScheduledSendState.Sending } && rig.Scheduled.IsSendingIn(chat => chat == Chat));
        answer.SetResult(new SendReceipt(Chat, "pending-synthetic"));
        await rig.SettleAsync();
        Check((await rig.SavedAsync()).Length == 0 && rig.Interrupted.ForChat(Chat).Count == 0 && rig.Sender.Sends == 1);
        Console.WriteLine("PASS Scheduled sends (module): a PC row sending that the outbox holds is left to the outbox when custody moves to the server");
    }

    // The interrupted record cannot be saved: the row stays as it is, and is recorded at the next settle.
    private static async Task StuckSendingRecordUnsavedAsync()
    {
        var rig = Rig.Linked(Custody.Pc);
        using var _ = rig;
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(1));
        // Read already, as the app's launch reads it: what fails is the save of the new record itself.
        await rig.Interrupted.LoadAsync();
        var flipped = 0;
        rig.Store.Writing = key =>
        {
            if (!key.StartsWith("scheduled:", StringComparison.Ordinal) || Interlocked.Exchange(ref flipped, 1) != 0) return;
            // The record's store fails from here on.
            rig.Store.FailOnly = "refused:";
            rig.Store.FailWrites = true;
            rig.Link!.Custody = Custody.Server;
        };
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        rig.Store.Writing = null;
        Check(flipped == 1 && rig.Interrupted.ForChat(Chat).Count == 0, "an interrupted record that was not saved is shown");
        Check((await rig.SavedAsync()).Single() is { State: ScheduledSendState.Sending } still && still.Id == item.Id, "a PC row whose record was not saved was taken out");
        rig.Store.FailWrites = false;
        rig.Link!.RaiseServerChanged();
        await rig.SettleAsync();
        Check(rig.Interrupted.ForChat(Chat).Single().LocalId == item.Id && (await rig.SavedAsync()).Length == 0 && rig.Sender.Sends == 0);
        Console.WriteLine("PASS Scheduled sends (module): a PC row stuck sending whose interrupted record cannot be saved stays, and is recorded at the next settle");
    }

    // The fence cannot be saved: the move stops there. Nothing is made on the server, and the PC's row is as it was.
    private static async Task MovedSendFenceUnsavedAsync()
    {
        var (rig, local) = await SeededMovedSendAsync();
        using var _ = rig;
        var link = rig.Link!;
        rig.Store.FailOnly = "scheduled:";
        rig.Store.FailWrites = true;
        Check(!await rig.Scheduled.SendNowAsync(local.Id));
        rig.Store.FailWrites = false;
        await rig.SettleAsync();
        Check(link.Calls.Count == 0 && link.Rows.Count == 0 && link.Fired.Count == 0, "a move whose fence was not saved reached the server");
        Check((await rig.SavedAsync()).Single() == local && rig.Scheduled.Find(local.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved, Text: Words });
        // Saved, it goes as any move does (drawn from the server's answer for its five seconds).
        Check(await rig.Scheduled.SendNowAsync(local.Id));
        await rig.MoveAsync(TimeSpan.FromSeconds(5));
        Check(link.Fired.Single().Text == Words && (await rig.SavedAsync()).Length == 0 && rig.Scheduled.All.Count == 0);
        Console.WriteLine("PASS Scheduled sends (module): a moved send whose fence cannot be saved on the PC makes nothing on the server and leaves the row as it was");
    }

    // The server keeps the moved message and cannot read its rev back, so its answer says 0: the Send now names the rev
    // the replica gives it, never 0, and it goes.
    private static async Task MovedSendRevUnreadAsync()
    {
        var (rig, local) = await SeededMovedSendAsync();
        using var _ = rig;
        var link = rig.Link!;
        link.CreateRevUnread = true;
        link.PublishesBeforeAnswering = true;
        Check(await rig.Scheduled.SendNowAsync(local.Id), "a moved send whose create answered rev 0 was not sent");
        await rig.MoveAsync(TimeSpan.FromSeconds(5));
        Check(link.Fired.Single().Text == Words && (await rig.SavedAsync()).Length == 0 && rig.Scheduled.All.Count == 0, string.Join(",", link.Calls));
        Console.WriteLine("PASS Scheduled sends (module): a moved send whose create answers rev 0 is sent at the rev the replica gives it");
    }

    // The PC's list cannot be read at start under the server's custody: it is read again at the next refresh, and its
    // rows are drawn as moved sends from then on.
    private static async Task StartReadFailsUnderServerAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        var now = rig.Clock.GetUtcNow();
        var local = new ScheduledSend("local:scheduled:unread-at-start", Chat, Words, now.AddHours(1), now.AddHours(-1));
        await SeedAsync(rig, local);
        rig.Store.GateOnly = "scheduled:";
        rig.Store.ReadGate = Task.FromException(new IOException("synthetic read failure"));
        await ThrowsAsync<IOException>(rig.Scheduled.StartAsync);
        await rig.SettleAsync();
        rig.Store.ReadGate = null;
        rig.Store.GateOnly = null;
        rig.Link!.RaiseRowsChanged();
        await rig.SettleAsync();
        Check(rig.Scheduled.Find(local.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved }, string.Join(",", rig.Scheduled.All.Select(item => item.Id)));
        Console.WriteLine("PASS Scheduled sends (module): a PC list unreadable at start under the server's custody is read again at the next refresh and drawn as moved sends");
    }

    // Under the PC's custody a list unreadable at start withholds nothing: once the disk answers, the engine's own pass
    // reads it, with no event from the server, and the message goes at its time.
    private static async Task StartReadFailsUnderPcAsync()
    {
        using var rig = Rig.Linked(Custody.Pc);
        var now = rig.Clock.GetUtcNow();
        var local = new ScheduledSend("local:scheduled:unread-pc", Chat, Words, now.AddMinutes(30), now.AddHours(-1));
        await SeedAsync(rig, local);
        rig.Store.GateOnly = "scheduled:";
        rig.Store.ReadGate = Task.FromException(new IOException("synthetic read failure"));
        await ThrowsAsync<IOException>(rig.Scheduled.StartAsync);
        await rig.SettleAsync();
        rig.Store.ReadGate = null;
        rig.Store.GateOnly = null;
        // The alarm's next wake, with nothing from the server: read and drawn, waiting, and not sent before its time.
        await rig.MoveAsync(LocalAlarm.Longest);
        Check(rig.Scheduled.Find(local.Id) is { State: ScheduledSendState.Waiting } && rig.Sender.Sends == 0,
            $"sends={rig.Sender.Sends} {string.Join(",", rig.Scheduled.All.Select(item => item.Id + " " + item.State))}");
        // At its time, once; and no second send after.
        await rig.MoveAsync(local.Due - rig.Clock.GetUtcNow());
        Check(rig.Sender.Sends == 1 && rig.Sender.Texts.Single() == Words, $"sends={rig.Sender.Sends}");
        await rig.MoveAsync(LocalAlarm.Longest);
        Check(rig.Sender.Sends == 1, $"sends={rig.Sender.Sends}");
        Console.WriteLine("PASS Scheduled sends (module): under the PC's custody a list unreadable at start is read by the engine's own pass once the disk answers, and sent at its time");
    }

    // The PC's copy cannot be removed once the server has the message: the move carries on, the server sends it once,
    // and the copy goes at the next settle. Its copy left after the server has sent it is drawn again as a moved send;
    // a second Send now makes no second message; and custody back on the PC fires nothing by itself.
    private static async Task MovedSendRemovalFailsAsync()
    {
        {
            var (rig, local) = await SeededMovedSendAsync();
            using var _ = rig;
            var link = rig.Link!;
            link.FiresOnSendNow = false;
            var hold = link.HoldNext(Verb.Create);
            var moving = rig.Scheduled.SendNowAsync(local.Id);
            await hold.Reached;
            rig.Store.FailOnly = "scheduled:";
            rig.Store.FailWrites = rig.Store.FailDeletes = true;
            hold.Release();
            Check(await moving, "a removal that failed stopped the move's Send now");
            await rig.SettleAsync();
            var movedId = HostedScheduledSends.MovedId(local);
            Check((await rig.SavedAsync()).Single() is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved } && link.Row(movedId) is not null);
            Check(rig.Scheduled.All.Count(item => item.Text == Words) == 1 && rig.Scheduled.Find(local.Id) is null);
            // The store works again: the next settle takes the PC's copy away, while the server still holds the
            // message.
            rig.Store.FailWrites = rig.Store.FailDeletes = false;
            link.RaiseServerChanged();
            await rig.SettleAsync();
            Check((await rig.SavedAsync()).Length == 0, "the PC's copy of a moved send stayed after the server held it");
            Check(link.FireDue() == 1 && link.Fired.Single().Text == Words && link.Calls.Count(call => call == "create") == 1 && rig.Sender.Sends == 0);
        }
        {
            var (rig, local) = await SeededMovedSendAsync();
            using var _ = rig;
            var link = rig.Link!;
            var hold = link.HoldNext(Verb.Create);
            var moving = rig.Scheduled.SendNowAsync(local.Id);
            await hold.Reached;
            rig.Store.FailOnly = "scheduled:";
            rig.Store.FailWrites = rig.Store.FailDeletes = true;
            hold.Release();
            Check(await moving);
            // The server fired it at once and let go of it; once its answer's five seconds pass the PC's copy is drawn
            // again, as a moved send.
            await rig.MoveAsync(TimeSpan.FromSeconds(5));
            Check(link.Fired.Count == 1 && link.Rows.Count == 0 && rig.Scheduled.Find(local.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved });
            rig.Store.FailWrites = rig.Store.FailDeletes = false;
            // Send now again: the create is asked again under the same operation id, the server's journal makes nothing
            // new, and the PC's copy goes.
            Check(!await rig.Scheduled.SendNowAsync(local.Id));
            await rig.MoveAsync(TimeSpan.FromSeconds(5));
            Check(link.Fired.Count == 1 && link.Rows.Count == 0 && link.Calls.Count(call => call == "create") == 2, "a second Send now of a moved send made a second message");
            Check((await rig.SavedAsync()).Length == 0 && rig.Scheduled.All.Count == 0);
        }
        {
            var (rig, local) = await SeededMovedSendAsync();
            using var _ = rig;
            var link = rig.Link!;
            var hold = link.HoldNext(Verb.Create);
            var moving = rig.Scheduled.SendNowAsync(local.Id);
            await hold.Reached;
            rig.Store.FailOnly = "scheduled:";
            rig.Store.FailWrites = rig.Store.FailDeletes = true;
            hold.Release();
            Check(await moving);
            rig.Store.FailWrites = rig.Store.FailDeletes = false;
            await rig.MoveAsync(TimeSpan.FromSeconds(5));
            // Custody back on the PC (a server read as older) with the fenced copy still here: nobody fires it, past
            // its time and the window after it.
            link.Custody = Custody.Pc;
            await rig.SettleAsync();
            await rig.MoveAsync(TimeSpan.FromHours(1));
            await rig.MoveAsync(LocalAlarm.Longest);
            await rig.MoveAsync(TimeSpan.FromHours(1));
            Check(rig.Sender.Sends == 0 && link.Fired.Count == 1, "the engine fired a fenced moved send by itself");
            Check(rig.Scheduled.Find(local.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved } && (await rig.SavedAsync()).Single().Reason == ScheduledSendReason.Moved);
        }
        Console.WriteLine("PASS Scheduled sends (module): a moved send whose PC copy cannot be removed is still sent once by the server, the copy goes at the next settle, a second Send now makes nothing, and custody back on the PC fires nothing");
    }

    // ---- Moved sends----

    // A PC row the server now holds custody of, after an earlier run of the app saved it for an older server: the start
    // of every moved-send check.
    private static async Task<(Rig Rig, ScheduledSend Local)> SeededMovedSendAsync(string text = Words)
    {
        var rig = Rig.Linked(Custody.Server);
        var now = rig.Clock.GetUtcNow();
        var local = new ScheduledSend("local:scheduled:moved-" + Guid.NewGuid().ToString("N")[..8], Chat, text, now.AddHours(1), now.AddHours(-1));
        await SeedAsync(rig, local);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        Check(rig.Scheduled.Find(local.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved });
        return (rig, local);
    }

    // Drawn once from the press to the end, and while the move runs its Edit, Cancel and Send now (by either id) are
    // refused, never handing back words being sent.
    private static async Task MovedSendDrawnOnceAsync()
    {
        var (rig, local) = await SeededMovedSendAsync();
        using var _ = rig;
        var link = rig.Link!;
        link.FiresOnSendNow = false;
        // Counted at every redraw and at each step: never twice, and never gone while it may still send.
        int most = 0, least = int.MaxValue;
        void Count() { var drawn = rig.Scheduled.All.Count(item => item.Text == Words); most = Math.Max(most, drawn); least = Math.Min(least, drawn); }
        rig.Scheduled.Changed += (_, _) => Count();
        var hold = link.HoldNext(Verb.Create);
        var sending = link.HoldNext(Verb.SendNow);
        var moving = rig.Scheduled.SendNowAsync(local.Id);
        await hold.Reached;
        Count();
        var movedId = HostedScheduledSends.MovedId(local);
        // Before the server has it: refused by the PC's id.
        Check(await rig.Scheduled.TakeForEditAsync(local.Id) is null, "an edit took the words of a message being moved");
        Check(!await rig.Scheduled.CancelAsync(local.Id) && !await rig.Scheduled.SendNowAsync(local.Id));
        // The fence is saved before the server is asked: the PC's own list holds it as not sent (moved).
        Check((await rig.SavedAsync()).Single() is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved });
        hold.Release();
        await sending.Reached;
        Count();
        // The server has it, drawn under its moved id, and the Send now is on its way: refused by either id.
        Check(rig.Scheduled.Find(movedId) is not null && rig.Scheduled.Find(local.Id) is null);
        Check(await rig.Scheduled.TakeForEditAsync(movedId) is null && await rig.Scheduled.TakeForEditAsync(local.Id) is null, "an edit took back a moved send whose Send now was under way");
        Check(!await rig.Scheduled.CancelAsync(movedId) && !await rig.Scheduled.SendNowAsync(movedId) && link.Row(movedId) is not null);
        Check(link.Calls.Count(call => call == "edit" || call == "cancel") == 0 && link.Calls.Count(call => call == "sendNow") == 1);
        sending.Release();
        Check(await moving);
        Count();
        await rig.SettleAsync();
        Count();
        Check(most == 1 && least == 1 && rig.Scheduled.All.Count(item => item.Text == Words) == 1 && rig.Scheduled.Find(movedId) is not null && rig.Scheduled.Find(local.Id) is null);
        Check((await rig.SavedAsync()).Length == 0 && link.Calls.Count(call => call == "create") == 1 && link.Calls.Contains("sendNow"));
        Check(link.FireDue() == 1 && link.Fired.Single().Text == Words && rig.Sender.Sends == 0);
        Console.WriteLine("PASS Scheduled sends (module): a moved send is fenced on the PC before it is made on the server, drawn once throughout, and its Edit, Cancel and Send now are refused while it moves");
    }

    // ---- Custody moving----

    // No server heard at start, with rows the PC kept for an older server: drawn as they are, then, once the server
    // holds custody, as moved sends that nobody fires.
    private static async Task UnknownThenServerAtStartAsync()
    {
        using var rig = Rig.Linked(Custody.Unknown);
        var now = rig.Clock.GetUtcNow();
        var soon = new ScheduledSend("local:scheduled:soon", Chat, "synthetic soon words", now.AddMinutes(2), now.AddHours(-1));
        var later = new ScheduledSend("local:scheduled:later", Other, "synthetic later words", now.AddHours(1), now.AddHours(-1));
        await SeedAsync(rig, soon, later);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        Check(rig.Scheduled.All.SequenceEqual([soon, later]) && rig.Scheduled.ForChat(Chat).Single() == soon);
        var mark = rig.ChangeCount;
        rig.Link!.Custody = Custody.Server;
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Count == 2 && rig.Scheduled.All.All(item => item is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved }));
        Check(rig.Scheduled.Find(soon.Id) is { Text: "synthetic soon words" } && rig.ChangesSince(mark).Contains(""));
        // Their times pass, and the window after them: nobody fires them, and the PC's copy is as it was.
        await rig.MoveAsync(TimeSpan.FromMinutes(2));
        await rig.MoveAsync(LocalAlarm.Longest);
        await rig.MoveAsync(TimeSpan.FromHours(2));
        Check(rig.Sender.Sends == 0 && rig.Link.Fired.Count == 0 && rig.Link.Calls.Count == 0);
        Check((await rig.SavedAsync()).SequenceEqual([soon, later]));
        Console.WriteLine("PASS Scheduled sends (module): rows the PC kept are drawn as they are while no server is heard, then as moved sends once the server holds custody, and nobody fires them");
    }

    // The PC's custody (an older server), then the server's (updated): a waiting PC row becomes a moved send and is
    // never fired.
    private static async Task PcThenServerAsync()
    {
        using var rig = Rig.Linked(Custody.Pc);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(5));
        Check(rig.Scheduled.Find(item.Id) is { State: ScheduledSendState.Waiting, Reason: ScheduledSendReason.None });
        var mark = rig.ChangeCount;
        rig.Link!.Custody = Custody.Server;
        await rig.SettleAsync();
        Check(rig.Scheduled.Find(item.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved } && rig.ChangesSince(mark).Contains(""));
        await rig.MoveAsync(TimeSpan.FromMinutes(5));
        await rig.MoveAsync(LocalAlarm.Longest);
        Check(rig.Sender.Sends == 0 && rig.Link.Fired.Count == 0 && (await rig.SavedAsync()).Single() == item);
        // A new message now goes to the server.
        var made = await rig.Scheduled.ScheduleAsync(Chat, "synthetic server words", rig.Clock.GetUtcNow().AddHours(1));
        Check(made.Id.StartsWith(ScheduledIds.Prefix, StringComparison.Ordinal) && rig.Link.Row(made.Id) is not null && (await rig.SavedAsync()).Length == 1);
        Console.WriteLine("PASS Scheduled sends (module): when an older server is updated, a message the PC kept for it becomes a moved send and is never fired, and new ones go to the server");
    }

    // The server's custody, then the PC's (a server read as older): what the server keeps for this device stays drawn
    // and is commanded on the server.
    private static async Task ServerThenPcAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        var kept = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        link.Plan(Verb.Create, Answer.LostUnreached);
        var stand = await rig.Scheduled.ScheduleAsync(Chat, "synthetic stand-in words", rig.Clock.GetUtcNow().AddHours(2));
        // A third is still being scheduled: its create is held at the server's door.
        var hold = link.HoldNext(Verb.Create);
        var scheduling = rig.Scheduled.ScheduleAsync(Other, "synthetic held words", rig.Clock.GetUtcNow().AddHours(3));
        await hold.Reached;
        await rig.SettleAsync();
        var mark = rig.ChangeCount;
        link.Custody = Custody.Pc;
        await rig.SettleAsync();
        Check(rig.ChangesSince(mark).Contains(""));
        Check(rig.Scheduled.Find(kept.Id) is { State: ScheduledSendState.Waiting, Reason: ScheduledSendReason.None } && rig.Scheduled.Find(stand.Id) is { Text: "synthetic stand-in words" });
        Check(rig.Scheduled.ForChat(Other).Single() is { Reason: ScheduledSendReason.Scheduling, Text: "synthetic held words" });
        // Cancel of the stand-in reaches the server's discard, never the PC's engine.
        Check(await rig.Scheduled.CancelAsync(stand.Id) && link.Calls[^1] == "discard-cancel" && link.IsRetired(stand.Id) && rig.Scheduled.Find(stand.Id) is null);
        // The held create answers: kept on the server, drawn once, under its server id.
        hold.Release();
        var made = await scheduling;
        await rig.SettleAsync();
        Check(link.Row(made.Id) is not null && rig.Scheduled.ForChat(Other).Single().Id == made.Id);
        // The server's row is still the server's to cancel.
        Check(await rig.Scheduled.CancelAsync(kept.Id) && link.Calls[^1] == "cancel" && link.Row(kept.Id) is null);
        Check((await rig.SavedAsync()).Length == 0 && rig.Sender.Sends == 0);
        Console.WriteLine("PASS Scheduled sends (module): when custody moves to the PC, the server's rows, a message being scheduled and a stand-in stay drawn, and their commands go to the server");
    }

    // A settle's answer held until a newer one has been asked for: released, it neither publishes nor lets the engine
    // fire.
    private static async Task StaleSettleAsync()
    {
        using var rig = Rig.Linked(Custody.Unknown);
        var now = rig.Clock.GetUtcNow();
        var due = new ScheduledSend("local:scheduled:due", Chat, "synthetic due words", now.AddMinutes(1), now.AddHours(-1));
        await SeedAsync(rig, due);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        var hold = link.HoldCustody();
        // Read as the PC's, the answer held; then the server's, asked for behind it.
        link.Custody = Custody.Pc;
        await hold.Reached;
        link.Custody = Custody.Server;
        // Its time comes while the answers are on their way: the engine fires nothing.
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Clock.Advance(LocalAlarm.Longest);
        Check(rig.Sender.Sends == 0);
        var refused = await ThrowsAsync<InvalidOperationException>(() => rig.Scheduled.ScheduleAsync(Chat, Words, now.AddHours(1)));
        Check(refused.Message == "Message Link isn't connected to its server yet. Try again in a moment.");
        var mark = rig.ChangeCount;
        hold.Release();
        await rig.SettleAsync();
        // Only the newer answer was published: drawn as a moved send, never fired.
        Check(rig.Scheduled.Find(due.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved } && rig.ChangesSince(mark).Count(chat => chat == "") == 1);
        await rig.MoveAsync(LocalAlarm.Longest);
        await rig.MoveAsync(TimeSpan.FromMinutes(5));
        Check(rig.Sender.Sends == 0 && (await rig.SavedAsync()).Single() == due);
        Console.WriteLine("PASS Scheduled sends (module): a custody answer made stale by a newer change is not published and fires nothing, and nothing is scheduled while custody is revoked");
    }

    private static async Task ScheduleWhileCustodyFlipsAsync()
    {
        // The server's custody at the start of a Schedule whose create is held while custody flips to the PC: kept on
        // the server, drawn once, nothing on the PC.
        {
            using var rig = Rig.Linked(Custody.Server);
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            var link = rig.Link!;
            // The replica's event overtakes the create's answer: drawn once throughout, never as the message being
            // scheduled beside the message itself.
            link.PublishesBeforeAnswering = true;
            var most = 0;
            rig.Scheduled.Changed += (_, _) => most = Math.Max(most, rig.Scheduled.All.Count(item => item.Text == Words));
            var hold = link.HoldNext(Verb.Create);
            var scheduling = rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
            await hold.Reached;
            link.Custody = Custody.Pc;
            await rig.SettleAsync();
            Check(rig.Scheduled.ForChat(Chat).Single() is { Reason: ScheduledSendReason.Scheduling });
            hold.Release();
            var made = await scheduling;
            await rig.SettleAsync();
            Check(made.Id.StartsWith(ScheduledIds.Prefix, StringComparison.Ordinal) && link.Row(made.Id) is not null);
            Check(rig.Scheduled.All.Count(item => item.Text == Words) == 1 && most == 1 && rig.Scheduled.Find(made.Id) is not null && (await rig.SavedAsync()).Length == 0);
        }
        // The PC's custody at the start of a Schedule whose save is held while custody moves to the server: kept by the
        // PC, drawn at once as a moved send, never fired.
        {
            using var rig = Rig.Linked(Custody.Pc);
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            var link = rig.Link!;
            var disk = new TaskCompletionSource();
            rig.Store.Gate = disk.Task;
            var scheduling = rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(2));
            link.Custody = Custody.Server;
            await rig.SettleAsync();
            var mark = rig.ChangeCount;
            rig.Store.Gate = null;
            disk.SetResult();
            var item = await scheduling;
            Check(item.Id.StartsWith("local:scheduled:", StringComparison.Ordinal) && rig.ChangesSince(mark).Contains(Chat));
            Check(rig.Scheduled.ForChat(Chat).Single() is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved } drawn && drawn.Id == item.Id);
            await rig.MoveAsync(TimeSpan.FromMinutes(2));
            await rig.MoveAsync(LocalAlarm.Longest);
            Check(rig.Sender.Sends == 0 && link.Calls.Count == 0 && (await rig.SavedAsync()).Single() is { State: ScheduledSendState.Waiting });
        }
        Console.WriteLine("PASS Scheduled sends (module): a Schedule is kept by the schedule custody named at its start: a held create on the server, drawn once; a held save on the PC, drawn as a moved send and never fired");
    }

    // A row the replica holds at rev 0 (cached, not read back from a server): drawn, never commanded, and the replica
    // read again.
    private static async Task RevZeroIsNotCommandedAsync()
    {
        using var rig = Rig.Linked(Custody.Server, autoPublish: false);
        var link = rig.Link!;
        var now = rig.Clock.GetUtcNow();
        var cached = new ScheduledSend(ScheduledIds.Of("op-cached"), Chat, Words, now.AddHours(1), now.AddHours(-1));
        link.PlantReplica(cached, 0);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        Check(rig.Scheduled.Find(cached.Id) == cached);
        // Refused, and the replica read again.
        var read = link.HoldNext(Verb.Read);
        Check(!await rig.Scheduled.CancelAsync(cached.Id));
        await read.Reached.WaitAsync(TimeSpan.FromSeconds(2));
        read.Release();
        Check(await rig.Scheduled.TakeForEditAsync(cached.Id) is null);
        Check(!await rig.Scheduled.SendNowAsync(cached.Id));
        await rig.SettleAsync();
        Check(link.Calls.Count == 0 && rig.Scheduled.Find(cached.Id) == cached && link.Fired.Count == 0 && !link.IsRetired(cached.Id));
        Console.WriteLine("PASS Scheduled sends (module): a server row drawn at rev 0 is not cancelled, edited or sent now, and no command reaches the server");
    }

    // The overlay's deadlines redraw their conversation themselves: a stand-in's fifteen seconds, and a bridged
    // answer's five.
    private static async Task DeadlinesRedrawAsync()
    {
        using var rig = Rig.Linked(Custody.Server, autoPublish: false);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        link.Plan(Verb.Create, Answer.LostUnreached);
        var stand = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        var mark = rig.ChangeCount;
        await rig.MoveAsync(TimeSpan.FromSeconds(14));
        Check(!rig.ChangesSince(mark).Contains(Chat) && rig.Scheduled.Find(stand.Id) is { Reason: ScheduledSendReason.Scheduling });
        await rig.MoveAsync(TimeSpan.FromSeconds(1));
        Check(rig.ChangesSince(mark).Contains(Chat) && rig.Scheduled.Find(stand.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Unconfirmed });
        var made = await rig.Scheduled.ScheduleAsync(Other, "synthetic bridged words", rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        mark = rig.ChangeCount;
        await rig.MoveAsync(TimeSpan.FromSeconds(4));
        Check(!rig.ChangesSince(mark).Contains(Other) && rig.Scheduled.Find(made.Id) is not null);
        await rig.MoveAsync(TimeSpan.FromSeconds(1));
        Check(rig.ChangesSince(mark).Contains(Other) && rig.Scheduled.Find(made.Id) is null);
        Console.WriteLine("PASS Scheduled sends (module): a stand-in's fifteen seconds and a bridged answer's five end with Changed for their conversation, with nothing else redrawing");
    }

    // Rows this PC kept, as an earlier run of the app saved them.
    private static async Task SeedAsync(Rig rig, params ScheduledSend[] items) =>
        await rig.State.WriteAsync((await rig.State.ProfileAsync())!, "scheduled", "all", items);

    // ---- The PC's custody: a server below protocol 9 ----

    private static async Task PcCustodyAsync()
    {
        using var rig = Rig.Linked(Custody.Pc);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        var mark = rig.ChangeCount;
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1), "quoted-message", "Quoted preview");
        // Kept by the PC's own engine, in its protected store, and drawn at once.
        Check(item.Id.StartsWith("local:scheduled:", StringComparison.Ordinal) && item is { State: ScheduledSendState.Waiting, Text: Words, ReplyToId: "quoted-message" });
        Check(rig.Scheduled.ForChat(Chat).Single() == item && rig.Scheduled.Find(item.Id) == item && rig.Scheduled.All.Count == 1 && rig.ChangesSince(mark).Contains(Chat));
        Check((await rig.SavedAsync()).Single() == item);
        // Edit hands the words back and the message is no longer scheduled; Cancel removes one.
        mark = rig.ChangeCount;
        Check(await rig.Scheduled.TakeForEditAsync(item.Id) is { Text: Words, ReplyToId: "quoted-message" } && rig.Scheduled.All.Count == 0 && rig.ChangesSince(mark).Contains(Chat));
        Check(await rig.Scheduled.TakeForEditAsync(item.Id) is null);
        var cancelled = await rig.Scheduled.ScheduleAsync(Chat, "synthetic cancelled words", rig.Clock.GetUtcNow().AddHours(1));
        mark = rig.ChangeCount;
        Check(await rig.Scheduled.CancelAsync(cancelled.Id) && rig.Scheduled.All.Count == 0 && rig.ChangesSince(mark).Contains(Chat) && !await rig.Scheduled.CancelAsync(cancelled.Id));
        Check((await rig.SavedAsync()).Length == 0);
        // At its time the PC's engine sends it, once, through the outbox.
        var due = await rig.Scheduled.ScheduleAsync(Chat, "synthetic due words", rig.Clock.GetUtcNow().AddMinutes(1));
        mark = rig.ChangeCount;
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        Check(rig.Sender.Sends == 1 && rig.Sender.Texts.Single() == "synthetic due words" && rig.Scheduled.Find(due.Id) is null && rig.ChangesSince(mark).Contains(Chat));
        // Held as not sent when the service stayed away through the window; Send now sends it once.
        rig.Sender.Connected = false;
        var held = await rig.Scheduled.ScheduleAsync(Chat, "synthetic held words", rig.Clock.GetUtcNow().AddMinutes(1));
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        await rig.MoveAsync(TimeSpan.FromMinutes(6));
        await rig.MoveAsync(TimeSpan.FromMinutes(6));
        Check(rig.Scheduled.Find(held.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Offline } && rig.Sender.Sends == 1);
        rig.Sender.Connected = true;
        mark = rig.ChangeCount;
        Check(await rig.Scheduled.SendNowAsync(held.Id) && rig.Sender.Sends == 2 && rig.Scheduled.Find(held.Id) is null && rig.ChangesSince(mark).Contains(Chat));
        // A Google reset forgets one conversation's and leaves the rest, and redraws every conversation.
        var mine = await rig.Scheduled.ScheduleAsync(Chat, "synthetic mine", rig.Clock.GetUtcNow().AddHours(1));
        var other = await rig.Scheduled.ScheduleAsync(Other, "synthetic other", rig.Clock.GetUtcNow().AddHours(1));
        mark = rig.ChangeCount;
        Check(await rig.Scheduled.ForgetAsync(chat => chat == Chat) == 1 && rig.Scheduled.All.Single().Id == other.Id && rig.Scheduled.Find(mine.Id) is null && rig.ChangesSince(mark).Contains(""));
        Check(!rig.Scheduled.IsSendingIn(_ => true));
        // The server was asked for nothing and fired nothing.
        Check(link.Calls.Count == 0 && link.Fired.Count == 0 && link.Rows.Count == 0);
        Console.WriteLine("PASS Scheduled sends (module): under the PC's custody a message is kept on the PC, drawn at once, fired once by its engine, and edited, cancelled, sent now and forgotten there");
    }

    // ---- No server heard yet ----

    private static async Task UnknownCustodyRefusesAsync()
    {
        using var rig = Rig.Linked(Custody.Unknown);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var refused = await ThrowsAsync<InvalidOperationException>(() => rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1)));
        Check(refused.Message == "Message Link isn't connected to its server yet. Try again in a moment.", refused.Message);
        Check(rig.Scheduled.All.Count == 0 && (await rig.SavedAsync()).Length == 0 && !rig.Link!.Calls.Contains("create"));
        Console.WriteLine("PASS Scheduled sends (module): with no server heard yet a message is refused in words, and kept nowhere");
    }

    // ---- The server's custody ----

    private static async Task ServerScheduleAndBridgeAsync()
    {
        using var rig = Rig.Linked(Custody.Server, autoPublish: false);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        var due = rig.Clock.GetUtcNow().AddHours(1);
        var hold = link.HoldNext(Verb.Create);
        var mark = rig.ChangeCount;
        var scheduling = rig.Scheduled.ScheduleAsync(Chat, Words, due, "quoted-message", "Quoted preview");
        await hold.Reached;
        // Drawn at once, as being scheduled, while the server has not answered.
        Check(rig.Scheduled.ForChat(Chat).Single() is { State: ScheduledSendState.Waiting, Reason: ScheduledSendReason.Scheduling, Text: Words, ReplyToId: "quoted-message" } drawn
            && drawn.Id.StartsWith("scheduling:", StringComparison.Ordinal) && !scheduling.IsCompleted && rig.ChangesSince(mark).Contains(Chat));
        mark = rig.ChangeCount;
        hold.Release();
        var made = await scheduling;
        // The answer redraws the conversation, now under the server's id.
        Check(made.Id.StartsWith(ScheduledIds.Prefix, StringComparison.Ordinal) && link.Row(made.Id) is { Item.Text: Words } && rig.ChangesSince(mark).Contains(Chat));
        // The answer is drawn while the replica is behind it, for five seconds.
        Check(rig.Scheduled.ForChat(Chat).Single() is { Reason: ScheduledSendReason.None, State: ScheduledSendState.Waiting } kept && kept.Id == made.Id);
        await rig.MoveAsync(TimeSpan.FromSeconds(4));
        Check(rig.Scheduled.Find(made.Id) is not null);
        await rig.MoveAsync(TimeSpan.FromSeconds(1));
        Check(rig.Scheduled.Find(made.Id) is null, "an answer was drawn past its five seconds");
        // The replica catches up: drawn from it, once.
        mark = rig.ChangeCount;
        link.Publish();
        await rig.SettleAsync();
        Check(rig.Scheduled.ForChat(Chat).Single() is { Reason: ScheduledSendReason.None } replicated && replicated.Id == made.Id && rig.ChangesSince(mark).Contains(Chat));
        // Refused by the server: in its words, and nothing drawn for it.
        link.Plan(Verb.Create, Answer.Refused);
        var refusal = await ThrowsAsync<InvalidOperationException>(() => rig.Scheduled.ScheduleAsync(Chat, "synthetic refused words", due));
        Check(refusal.Message == FakeLink.RefusedSentence && rig.Scheduled.ForChat(Chat).Count == 1);
        // Nothing of it is kept or sent by the PC.
        Check((await rig.SavedAsync()).Length == 0 && rig.Sender.Sends == 0 && link.Fired.Count == 0);
        Console.WriteLine("PASS Scheduled sends (module): under the server's custody a message is drawn as being scheduled at once, then from the server's answer for five seconds, then from the replica; a refusal is the server's words");
    }

    private static async Task ServerCommandsAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1), "quoted-message", "Quoted preview");
        await rig.SettleAsync();
        Check(rig.Scheduled.Find(item.Id) is { State: ScheduledSendState.Waiting, Reason: ScheduledSendReason.None } && link.Row(item.Id) is { Rev: > 0 });
        // Edit takes it back from the server with its words.
        var mark = rig.ChangeCount;
        Check(await rig.Scheduled.TakeForEditAsync(item.Id) is { Text: Words, ReplyToId: "quoted-message" } && link.Row(item.Id) is null && rig.Scheduled.Find(item.Id) is null);
        Check(rig.ChangesSince(mark).Contains(Chat) && link.Calls[^1] == "edit");
        // Cancel removes one there.
        var cancelled = await rig.Scheduled.ScheduleAsync(Chat, "synthetic cancelled words", rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        mark = rig.ChangeCount;
        Check(await rig.Scheduled.CancelAsync(cancelled.Id) && link.Row(cancelled.Id) is null && rig.Scheduled.Find(cancelled.Id) is null && rig.ChangesSince(mark).Contains(Chat));
        Check(!await rig.Scheduled.CancelAsync(cancelled.Id));
        // Send now asks the server, which sends it once.
        var now = await rig.Scheduled.ScheduleAsync(Chat, "synthetic send now words", rig.Clock.GetUtcNow().AddHours(2));
        await rig.SettleAsync();
        mark = rig.ChangeCount;
        Check(await rig.Scheduled.SendNowAsync(now.Id));
        await rig.SettleAsync();
        Check(link.Fired.Single().Text == "synthetic send now words" && rig.Scheduled.Find(now.Id) is null && rig.ChangesSince(mark).Contains(Chat));
        Check(!await rig.Scheduled.SendNowAsync(now.Id) && link.Fired.Count == 1);
        // Another device changed it first: no failure, nothing done, and it is drawn as the replica has it.
        var raced = await rig.Scheduled.ScheduleAsync(Chat, "synthetic raced words", rig.Clock.GetUtcNow().AddHours(3));
        await rig.SettleAsync();
        link.Plan(Verb.Cancel, Answer.Conflict);
        Check(!await rig.Scheduled.CancelAsync(raced.Id) && rig.Scheduled.Find(raced.Id) is not null && link.Row(raced.Id) is not null);
        // Already on its way: refused the same way.
        link.Plan(Verb.Edit, Answer.AlreadySending);
        Check(await rig.Scheduled.TakeForEditAsync(raced.Id) is null && rig.Scheduled.Find(raced.Id) is not null);
        // A Google reset forgets one conversation's, each through the server.
        var other = await rig.Scheduled.ScheduleAsync(Other, "synthetic other words", rig.Clock.GetUtcNow().AddHours(3));
        await rig.SettleAsync();
        mark = rig.ChangeCount;
        Check(await rig.Scheduled.ForgetAsync(chat => chat == Chat) == 1 && rig.Scheduled.Find(raced.Id) is null && link.Row(raced.Id) is null && rig.Scheduled.Find(other.Id) is not null);
        Check(rig.ChangesSince(mark).Contains(Chat));
        // One the server is sending says so, for its conversation only.
        link.Put(link.Row(other.Id)!.Item with { State = ScheduledSendState.Sending });
        await rig.SettleAsync();
        Check(rig.Scheduled.IsSendingIn(chat => chat == Other) && !rig.Scheduled.IsSendingIn(chat => chat == Chat));
        Check(rig.Sender.Sends == 0 && (await rig.SavedAsync()).Length == 0 && link.Fired.Count == 1);
        Console.WriteLine("PASS Scheduled sends (module): under the server's custody Edit, Cancel, Send now and a reset are the server's commands; a conflict or a send under way does nothing and is no failure");
    }

    private static async Task ServerStandInAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        // The create was handed over and its answer lost, with nothing in the journal: a stand-in under the id the
        // server would give it keeps the words.
        link.Plan(Verb.Create, Answer.LostUnreached);
        var hold = link.HoldNext(Verb.Create);
        var scheduling = rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        await hold.Reached;
        // Once drawn as being scheduled; the lost answer redraws it as the stand-in.
        var mark = rig.ChangeCount;
        hold.Release();
        var stand = await scheduling;
        await rig.SettleAsync();
        Check(stand.Id.StartsWith(ScheduledIds.Prefix, StringComparison.Ordinal) && rig.Scheduled.Find(stand.Id) is { State: ScheduledSendState.Waiting, Reason: ScheduledSendReason.Scheduling, Text: Words });
        Check(link.StandIns.Single().Item.Id == stand.Id && link.Rows.Count == 0 && rig.ChangesSince(mark).Contains(Chat));
        // Its fifteen seconds end: not sent (unconfirmed), the words still there.
        await rig.MoveAsync(TimeSpan.FromSeconds(14));
        Check(rig.Scheduled.Find(stand.Id) is { Reason: ScheduledSendReason.Scheduling });
        await rig.MoveAsync(TimeSpan.FromSeconds(1));
        Check(rig.Scheduled.Find(stand.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Unconfirmed, Text: Words });
        // Cancel asks the server to discard the id, never to make it.
        mark = rig.ChangeCount;
        Check(await rig.Scheduled.CancelAsync(stand.Id) && link.Calls[^1] == "discard-cancel" && link.IsRetired(stand.Id) && link.Rows.Count == 0);
        Check(rig.Scheduled.Find(stand.Id) is null && link.StandIns.Count == 0 && rig.ChangesSince(mark).Contains(Chat) && link.Calls.Count(call => call == "create") == 1);
        // Edit of another hands the words back the same way.
        link.Plan(Verb.Create, Answer.LostUnreached);
        var second = await rig.Scheduled.ScheduleAsync(Chat, "synthetic second words", rig.Clock.GetUtcNow().AddHours(1));
        mark = rig.ChangeCount;
        Check(await rig.Scheduled.TakeForEditAsync(second.Id) is { Text: "synthetic second words" } && link.Calls[^1] == "discard-edit" && link.IsRetired(second.Id));
        Check(rig.Scheduled.Find(second.Id) is null && link.StandIns.Count == 0 && link.Calls.Count(call => call == "create") == 2 && rig.ChangesSince(mark).Contains(Chat));
        // The server did make it after all: once the replica shows it, it is drawn once, from the replica, and the
        // stand-in goes.
        link.Plan(Verb.Create, Answer.Lost);
        var made = await rig.Scheduled.ScheduleAsync(Chat, "synthetic made words", rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        Check(rig.Scheduled.ForChat(Chat).Count(row => row.Id == made.Id) == 1 && rig.Scheduled.Find(made.Id) is { Reason: ScheduledSendReason.None } && link.StandIns.Count == 0);
        Check(rig.Sender.Sends == 0 && link.Fired.Count == 0);
        Console.WriteLine("PASS Scheduled sends (module): a create of unknown outcome is a stand-in, drawn as scheduling then as not sent (unconfirmed); Cancel and Edit discard its id on the server, and the replica settles one the server made");
    }

    private static async Task ServerLostEditKeepsACopyAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1), "quoted-message", "Quoted preview");
        await rig.SettleAsync();
        // The edit's answer is lost before it reached the server: the words come back as a copy, said to be one, and
        // the original stays drawn and scheduled.
        link.Plan(Verb.Edit, Answer.LostUnreached);
        var unresolved = await ThrowsAsync<ScheduledEditUnresolvedException>(() => rig.Scheduled.TakeForEditAsync(item.Id));
        Check(unresolved.Copy is { Text: Words, ReplyToId: "quoted-message", State: ScheduledSendState.Waiting, Reason: ScheduledSendReason.None }
            && unresolved.Message == HostedScheduledSends.EditUnresolvedSentence);
        Check(rig.Scheduled.Find(item.Id) is not null && link.Row(item.Id) is not null);
        Console.WriteLine("PASS Scheduled sends (module): an edit whose answer is lost hands back a copy of the words, says the original may still send, and keeps drawing it");
    }

    // ---- Held notices ----

    private static async Task HeldNoticesOnceAsync()
    {
        {
            using var rig = Rig.Linked(Custody.Pc);
            rig.Sender.Summary = Summary(Chat);
            var fixture = new NotificationFixture();
            _ = new ScheduledHeldNotices(rig.Scheduled, fixture.Observer, rig.Sender, rig.Clock);
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            rig.Sender.Connected = false;
            var held = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(1));
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            await rig.MoveAsync(TimeSpan.FromMinutes(6));
            await rig.MoveAsync(TimeSpan.FromMinutes(6));
            Check(rig.Scheduled.Find(held.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Offline });
            Check(fixture.Presenter.Shown.Count == 1 && fixture.Presenter.Shown[0].Record.MessageId == held.Id);
            // Told once: later changes of the schedule tell nothing more of it.
            await rig.Scheduled.ScheduleAsync(Chat, "synthetic later words", rig.Clock.GetUtcNow().AddHours(2));
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(fixture.Presenter.Shown.Count == 1);
        }
        {
            using var rig = Rig.Linked(Custody.Server);
            rig.Sender.Summary = Summary(Chat);
            var fixture = new NotificationFixture();
            _ = new ScheduledHeldNotices(rig.Scheduled, fixture.Observer, rig.Sender, rig.Clock);
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            var link = rig.Link!;
            var now = rig.Clock.GetUtcNow();
            // The server held one as not sent (its service was away): told once, whichever device's list shows it.
            var first = link.Put(new ScheduledSend(ScheduledIds.Of("op-held-1"), Chat, Words, now.AddMinutes(-20), now.AddHours(-1),
                State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Offline));
            await rig.SettleAsync();
            Check(rig.Scheduled.Find(first.Item.Id) is { State: ScheduledSendState.NotSent } && fixture.Presenter.Shown.Count == 1 && fixture.Presenter.Shown[0].Record.MessageId == first.Item.Id);
            link.RaiseRowsChanged();
            await rig.Scheduled.ScheduleAsync(Chat, "synthetic later words", now.AddHours(2));
            await rig.SettleAsync();
            Check(fixture.Presenter.Shown.Count == 1);
            var second = link.Put(first.Item with { Id = ScheduledIds.Of("op-held-2") });
            await rig.SettleAsync();
            Check(fixture.Presenter.Shown.Count == 2 && fixture.Presenter.Shown[1].Record.MessageId == second.Item.Id);
        }
        Console.WriteLine("PASS Scheduled sends (module): a message held as not sent is told once, under the PC's custody and under the server's");
    }

    // ---- Lost answers and stand-ins ----

    private static async Task CancelOfStandInReachesServerAsync()
    {
        // The server made the message, the answer was lost, and its row has not reached the replica: cancelling the
        // stand-in must cancel the message there.
        {
            using var rig = Rig.Linked(autoPublish: false);
            await rig.Scheduled.StartAsync();
            var link = rig.Link!;
            link.Plan(Verb.Create, Answer.Lost);
            var stand = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
            Check(link.Rows.Count == 1 && rig.Scheduled.Find(stand.Id) is not null);
            Check(await rig.Scheduled.CancelAsync(stand.Id));
            Check(link.Rows.Count == 0, "the message the server made went on being scheduled after the cancel");
            Check(rig.Scheduled.Find(stand.Id) is null);
        }
        // Not connected: refused in words, and the stand-in stays.
        {
            using var rig = Rig.Linked(autoPublish: false);
            await rig.Scheduled.StartAsync();
            var link = rig.Link!;
            link.Plan(Verb.Create, Answer.Lost);
            var stand = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
            link.Offline = true;
            var refused = await ThrowsAsync<InvalidOperationException>(() => rig.Scheduled.CancelAsync(stand.Id));
            Check(refused.Message.Contains("not connected", StringComparison.Ordinal) && rig.Scheduled.Find(stand.Id) is not null && link.Rows.Count == 1, refused.Message);
            var edit = await ThrowsAsync<InvalidOperationException>(() => rig.Scheduled.TakeForEditAsync(stand.Id));
            Check(edit.Message.Contains("not connected", StringComparison.Ordinal) && rig.Scheduled.Find(stand.Id) is not null && link.Rows.Count == 1);
            // Back: the edit takes the message from the server and hands the words back.
            link.Offline = false;
            var words = await rig.Scheduled.TakeForEditAsync(stand.Id);
            Check(words is { Text: Words } && link.Rows.Count == 0 && rig.Scheduled.Find(stand.Id) is null, "the edit of a stand-in did not take the message from the server");
        }
        Console.WriteLine("PASS Scheduled sends: cancelling or editing a stand-in goes to the server under its operation id, and with no connection it is refused and kept");
    }

    // A create with photos or files whose answer was lost is never asked again: without its files a server that never
    // saw it would keep the words alone, and with new uploads one that did would refuse the repeat. Send now says to
    // edit it instead; Edit closes its id and brings back the words and the files this run staged, as the server may
    // have none to read. After a restart the PC holds none.
    private static async Task StandInWithFilesAsync()
    {
        var rig = Rig.Linked(autoPublish: false);
        await rig.Scheduled.StartAsync();
        var link = rig.Link!;
        link.Plan(Verb.Create, Answer.LostUnreached, Answer.LostUnreached);
        ScheduledAttachment Photo(string name) => new(new AttachmentFile(name, "image/jpeg", 3, _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3], false))), 40, 30);
        var photo = Photo("edited.jpg");
        var edited = await rig.Scheduled.ScheduleAsync(Chat, "", rig.Clock.GetUtcNow().AddHours(1), files: [photo]);
        var kept = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1), files: [Photo("kept.jpg")]);
        Check(edited.Files is [{ Name: "edited.jpg", Width: 40, Height: 30 }] && link.Rows.Count == 0 && link.StandIns.Count == 2, "a stand-in with files was not kept");
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        var refused = await ThrowsAsync<InvalidOperationException>(() => rig.Scheduled.SendNowAsync(edited.Id));
        Check(refused.Message == HostedScheduledSends.FilesAskAgainSentence && link.Calls.Count(call => call == "create") == 2, refused.Message);
        Check(rig.Scheduled.HeldFilesOf(edited.Id) is [var held] && ReferenceEquals(held, photo), "the stand-in did not hold its staged files for Edit");
        var taken = await rig.Scheduled.TakeForEditAsync(edited.Id);
        Check(taken is { Files: [{ Name: "edited.jpg" }] } && link.Calls.Contains("discard-edit") && rig.Scheduled.Find(edited.Id) is null, "Edit did not take the stand-in back with its files");
        var restarted = rig.Again();
        await restarted.Scheduled.StartAsync();
        await restarted.MoveAsync(TimeSpan.FromMinutes(1));
        Check(restarted.Scheduled.Find(kept.Id) is { Files.Count: 1, Reason: ScheduledSendReason.Unconfirmed } && restarted.Scheduled.HeldFilesOf(kept.Id) is null,
            "the stand-in with files was lost with the restart, or claims bytes it no longer has");
        var gone = await ThrowsAsync<InvalidOperationException>(() => restarted.Scheduled.SendNowAsync(kept.Id));
        Check(gone.Message == HostedScheduledSends.FilesGoneSentence && link.Calls.Count(call => call == "create") == 2, gone.Message);
        Console.WriteLine("PASS Scheduled sends: a stand-in with files is never asked again; Send now says to edit it, and Edit brings back its words and the files this run staged");
    }

    private static async Task StandInSurvivesARestartAsync()
    {
        // The create's answer was lost and the server has no copy: the words are in the stand-in only, and a restart of
        // the client must not lose them.
        var rig = Rig.Linked(autoPublish: false);
        await rig.Scheduled.StartAsync();
        var link = rig.Link!;
        link.Plan(Verb.Create, Answer.LostUnreached);
        var stand = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        Check(link.Rows.Count == 0 && link.StandIns.Count == 1);
        var restarted = rig.Again();
        await restarted.Scheduled.StartAsync();
        await restarted.MoveAsync(TimeSpan.FromMinutes(1));
        Check(restarted.Scheduled.Find(stand.Id) is { State: ScheduledSendState.NotSent, Text: Words } found && found.Reason == ScheduledSendReason.Unconfirmed, "the stand-in was lost with the restart");
        // Send now asks again under the same operation id: the server makes the message once, and it is sent. (The
        // server holds the message after the Send now here, as the replica must show it next; its own firing would take
        // it away first.)
        link.FiresOnSendNow = false;
        Check(await restarted.Scheduled.SendNowAsync(stand.Id) && link.Rows.Count == 1 && link.Calls.Count(call => call == "create") == 2 && link.Calls.Contains("sendNow"));
        Check(restarted.Scheduled.Find(stand.Id) is not null);
        // Once the replica shows the message the stand-in is forgotten for good: a third start draws the server's row
        // once, and no stand-in.
        link.Publish();
        await restarted.SettleAsync();
        using var third = restarted.Again();
        await third.Scheduled.StartAsync();
        await third.MoveAsync(TimeSpan.FromMinutes(1));
        Check(third.Scheduled.All.Count(item => item.Reason == ScheduledSendReason.Unconfirmed) == 0 && link.StandIns.Count == 0, "a settled stand-in came back");
        Check(third.Scheduled.All.Count(item => item.Id == stand.Id) == 1 && link.Fired.Count == 0);
        Console.WriteLine("PASS Scheduled sends: a stand-in for a create of unknown outcome is kept on this device until the replica settles it, and after a restart it is a message not sent whose Send now asks again under the same operation id");
    }

    private static async Task UnknownEditIsUnresolvedAsync()
    {
        using var rig = Rig.Linked(autoPublish: false);
        await rig.Scheduled.StartAsync();
        var link = rig.Link!;
        var made = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        link.Publish();
        await rig.SettleAsync();
        // An edit of unknown outcome is not a successful edit: the words come as a copy, and it says so.
        link.Plan(Verb.Edit, Answer.Lost);
        var unresolved = await ThrowsAsync<IOException>(() => rig.Scheduled.TakeForEditAsync(made.Id));
        Check(unresolved is ScheduledEditUnresolvedException { Copy.Text: Words });
        Check(rig.Scheduled.Find(made.Id) is not null, "the original stopped being drawn");
        Console.WriteLine("PASS Scheduled sends: an edit of unknown outcome is an explicit unresolved outcome carrying a copy of the words, not a successful edit");
    }

    // The stand-in row is the only copy of the words of a create whose outcome is unknown. When it cannot be kept,
    // scheduling has not succeeded: the composer must keep its words.
    private static async Task FailedStandInSaveKeepsTheWordsAsync()
    {
        {
            using var rig = Rig.Linked(autoPublish: false);
            await rig.Scheduled.StartAsync();
            var link = rig.Link!;
            link.Plan(Verb.Create, Answer.Lost);
            link.FailKeep = true;
            var failure = await ThrowsAsync<InvalidOperationException>(() => rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1)));
            Check(failure.Message.Length > 0 && !failure.Message.Contains(Words, StringComparison.Ordinal));
            // Nothing durable holds the words and the person was told so; a stand-in is still drawn in this run, for
            // the server may have the message.
            Check(link.StandIns.Count == 0 && rig.Scheduled.All.Count(item => item.Text == Words) == 1);
        }
        // The save that works keeps working as it did.
        {
            using var rig = Rig.Linked(autoPublish: false);
            await rig.Scheduled.StartAsync();
            var link = rig.Link!;
            link.Plan(Verb.Create, Answer.Lost);
            var kept = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
            Check(link.StandIns.Any(record => record.Item.Id == kept.Id));
        }
        Console.WriteLine("PASS Scheduled sends: a stand-in that could not be kept on the device is a failure the composer shows, with its words kept");
    }

    private static ChatSummary Summary(string id) => new(id, "messenger:me", "Synthetic scheduled person", "Messenger",
        "single", Rig.Start, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new("synthetic-contact", "Synthetic person")], 1);

    private static async Task<TException> ThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try { await action(); }
        catch (TException expected) { return expected; }
        catch (Exception other) { throw new Exception($"Expected {typeof(TException).Name} but got {other.GetType().Name}: {other.Message}"); }
        throw new Exception($"Expected {typeof(TException).Name} but nothing was thrown");
    }

    // Send later made as the window's start makes it, for the reconcile, starts no schedule: under the PC's custody a
    // due message waits until the scheduled sends are asked for and started, as the window's StartScheduling does, and
    // only then goes.
    private static async Task SendLaterStartsNoScheduleAsync()
    {
        var clock = new ManualClock(Start);
        var tokens = new Credential();
        var link = new FakeLink(clock, () => NotificationIdentity.ProfileOf(tokens.Key));
        var sender = new FakeSender();
        using var outbox = new Outbox(sender, []);
        var state = new PrivateState(new MemoryStore(), tokens);
        var now = clock.GetUtcNow();
        await state.WriteAsync((await state.ProfileAsync())!, "scheduled", "all", new[] { new ScheduledSend("local:scheduled:module-due", Chat, Words, now.AddMinutes(1), now.AddHours(-1)) });
        using var sendLater = new SendLater(outbox, sender, sender, state, clock: clock, server: link);
        _ = sendLater.Interrupted;
        link.Custody = Custody.Pc;
        clock.Advance(TimeSpan.FromMinutes(2));
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (sender.Sends == 0 && waited.Elapsed < TimeSpan.FromMilliseconds(600)) await Task.Delay(20);
        Check(sender.Sends == 0, "a schedule nobody asked for fired");
        await sendLater.Scheduled.StartAsync();
        await sendLater.Scheduled.Idle.WaitAsync(TimeSpan.FromSeconds(4));
        Check(sender.Sends == 1, $"sends={sender.Sends}");
        Console.WriteLine("PASS Scheduled sends (module): Send later made for the reconcile starts no schedule; the due message goes once the scheduled sends are started");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ScheduledModuleChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
