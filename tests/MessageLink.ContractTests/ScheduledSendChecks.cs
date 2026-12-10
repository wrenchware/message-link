using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using static ScheduledRig;
using Rig = ScheduledRig;

// Send later and "Remind me about this message". Time moves only when a check moves it (a manual clock), every send
// goes to a counting fake and every notification to a fake presenter: nothing here reaches a service or Windows.
internal static class ScheduledSendChecks
{
    private const string Chat = "messenger:scheduled-thread", Other = "messenger:scheduled-other";
    private const string Words = "synthetic scheduled words";
    private static readonly DateTimeOffset Start = ScheduledRig.Start;

    public static async Task RunAsync()
    {
        await ScheduleEditCancelAsync();
        await ScheduleInFlightAsync();
        await DueSendsOnceAsync();
        await OverdueAtLaunchAsync();
        await QuitLeavesWaitingAsync();
        await CrashMidSendAsync();
        await WaitsForServiceAsync();
        await AccountScopeAsync();
        await UnsavedNeverQueuedAsync();
        await CancelNotKeptAsync();
        await WindowJudgedAtSendAsync();
        StatusWords();
        await RowsAsync();
        await ConversationRowsAsync();
        Presets();
        RowSentences();
        await RemindersAsync();
        await ReminderShapeAsync();
    }

    private static async Task ScheduleEditCancelAsync()
    {
        using var rig = await Rig.CreateAsync();
        using var composer = new ComposerViewModel(rig.Sender, rig.Outbox, rig.Sender, rig.State, rig.Interrupted, null, rig.Scheduled) { IsLive = true };
        await composer.SelectAsync(Chat);
        composer.Text = Words;
        Check(composer.SelectReply(Chat, "quoted-message", "Quoted preview") && composer.CanSchedule);
        var due = rig.Clock.GetUtcNow().AddHours(1);
        Check(await composer.ScheduleAsync(due));
        var item = rig.Scheduled.ForChat(Chat).Single();
        Check(composer.Text == "" && !composer.HasReply && item.Text == Words && item.ReplyToId == "quoted-message" &&
            item.ReplyPreview == "Quoted preview" && item.Due == due && item.State == ScheduledSendState.Waiting);
        Check(rig.Sender.Sends == 0 && rig.Sender.Replies == 0 && !rig.Outbox.HasUnsettled);
        // Kept in the protected local store: the next run reads back the same message, reply and time.
        using (var reread = await Rig.CreateAsync(rig.Store, rig.Clock))
        {
            await reread.Scheduled.StartAsync();
            Check(reread.Scheduled.Find(item.Id) == item && reread.Scheduled.All.Count == 1);
            reread.Scheduled.Stop();
        }
        Console.WriteLine("PASS Send later: scheduling takes the words and the reply out of the composer, keeps them for their time (read back by the next run) and sends nothing");

        // Edit puts the words after anything typed since, with the reply, and the message is no longer scheduled.
        composer.Text = "typed meanwhile";
        Check(await composer.EditScheduledAsync(item.Id) == 0);
        Check(composer.Text == "typed meanwhile" + Environment.NewLine + Words && composer.HasReply && composer.ReplyPreview == "Quoted preview");
        Check(rig.Scheduled.ForChat(Chat).Count == 0 && await composer.EditScheduledAsync(item.Id) is null);
        composer.CancelReplyCommand.Execute(null);
        composer.Text = "cancel me";
        Check(await composer.ScheduleAsync(due));
        var cancelled = rig.Scheduled.ForChat(Chat).Single();
        Check(await rig.Scheduled.CancelAsync(cancelled.Id) && rig.Scheduled.All.Count == 0 && !await rig.Scheduled.CancelAsync(cancelled.Id));
        // A time already gone is refused, and the words stay where they were.
        composer.Text = "too late";
        Check(!await composer.ScheduleAsync(rig.Clock.GetUtcNow().AddMinutes(-1)) && composer.Text == "too late" && rig.Scheduled.All.Count == 0);
        await rig.MoveAsync(TimeSpan.FromHours(2));
        Check(rig.Sender.Sends == 0 && rig.Sender.Replies == 0);
        Check(rig.Logged("scheduled-send scheduled") == 2 && rig.Logged("cancelled", "by=edit") == 1 && rig.Logged("cancelled", "by=user") == 1);
        CheckLogPrivate(rig, Words, "cancel me", "typed meanwhile");
        Console.WriteLine("PASS Send later: Edit returns the words and reply to the composer and Cancel removes it; neither sends, and the log names neither");
    }

    private static async Task ScheduleInFlightAsync()
    {
        using var rig = await Rig.CreateAsync();
        using var composer = new ComposerViewModel(rig.Sender, rig.Outbox, rig.Sender, rig.State, rig.Interrupted, null, rig.Scheduled) { IsLive = true };
        await composer.SelectAsync(Chat);
        composer.Text = Words;
        var due = rig.Clock.GetUtcNow().AddHours(1);
        // The words stay in the box while the schedule is kept, as on a slow link to a server; they are not offered
        // again meanwhile.
        var slow = new TaskCompletionSource();
        rig.Store.Gate = slow.Task;
        var first = composer.ScheduleAsync(due);
        Check(!first.IsCompleted && composer.Text == Words && !composer.CanSchedule && !composer.CanSendOrQueue);
        Check(!await composer.ScheduleAsync(due.AddMinutes(5)));
        rig.Store.Gate = null; slow.SetResult();
        Check(await first);
        Check(rig.Scheduled.ForChat(Chat).Count == 1 && composer.Text == "" && rig.Sender.Sends == 0);
        composer.Text = "next words";
        Check(composer.CanSchedule && composer.CanSendOrQueue);
        Console.WriteLine("PASS Send later: while a schedule is being kept, its words can be neither scheduled again nor sent, so one pick makes one message");

        // Two conversations, each with a schedule still being kept: each stays held until its own is kept, whichever
        // ends first.
        composer.Text = Words;
        var firstKept = new TaskCompletionSource(); var secondKept = new TaskCompletionSource();
        rig.Store.GateOnly = "scheduled:"; rig.Store.Gate = firstKept.Task;
        var inFirst = composer.ScheduleAsync(due);
        await composer.SelectAsync(Other);
        composer.Text = "other words";
        Check(!inFirst.IsCompleted && composer.CanSchedule && composer.CanSendOrQueue);
        // The second waits for the first's write before its own, which then waits here.
        rig.Store.Gate = secondKept.Task;
        var inSecond = composer.ScheduleAsync(due);
        Check(!inSecond.IsCompleted && !composer.CanSchedule && !composer.CanSendOrQueue);
        await composer.SelectAsync(Chat);
        Check(composer.Text == Words && !composer.CanSchedule && !composer.CanSendOrQueue);
        await composer.SelectAsync(Other);
        firstKept.SetResult();
        Check(await inFirst && !inSecond.IsCompleted);
        Check(composer.Text == "other words" && !composer.CanSchedule && !composer.CanSendOrQueue);
        rig.Store.Gate = null; rig.Store.GateOnly = null; secondKept.SetResult();
        Check(await inSecond && composer.Text == "");
        await composer.SelectAsync(Chat);
        Check(composer.Text == "" && rig.Scheduled.ForChat(Chat).Count == 2 && rig.Scheduled.ForChat(Other).Count == 1 && rig.Sender.Sends == 0);
        Console.WriteLine("PASS Send later: a schedule being kept in one conversation stays held while another is scheduled, and each is released only by its own");
    }

    private static async Task DueSendsOnceAsync()
    {
        using var rig = await Rig.CreateAsync();
        await rig.Scheduled.StartAsync();
        var plain = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(30));
        var reply = await rig.Scheduled.ScheduleAsync(Chat, "synthetic reply words", rig.Clock.GetUtcNow().AddMinutes(45), "quoted-message", "Quoted preview");
        await rig.MoveAsync(TimeSpan.FromMinutes(29));
        Check(rig.Sender.Sends == 0 && rig.Scheduled.Find(plain.Id)?.State == ScheduledSendState.Waiting);
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        // Through the outbox under the scheduled message's own id, once; the schedule ends as the service accepts it.
        Check(rig.Sender.Sends == 1 && rig.Sender.Texts.Single() == Words && rig.Outbox.Find(plain.Id) is { State: OutgoingState.Pending });
        Check(rig.Scheduled.Find(plain.Id) is null && rig.Scheduled.Find(reply.Id)?.State == ScheduledSendState.Waiting);
        await rig.MoveAsync(TimeSpan.FromMinutes(15));
        Check(rig.Sender.Replies == 1 && rig.Sender.LastReplyTo == "quoted-message" && rig.Sender.Sends == 1 && rig.Scheduled.All.Count == 0);
        for (var pass = 0; pass < 5; pass++) await rig.MoveAsync(TimeSpan.FromMinutes(5));
        Check(rig.Sender.Sends == 1 && rig.Sender.Replies == 1);
        // The next run finds nothing left to send.
        using var next = await Rig.CreateAsync(rig.Store, rig.Clock);
        await next.Scheduled.StartAsync();
        await next.MoveAsync(TimeSpan.Zero);
        Check(next.Sender.Sends == 0 && next.Sender.Replies == 0 && next.Scheduled.All.Count == 0);
        Check(rig.Logged("scheduled-send due") == 2 && rig.Logged("scheduled-send sent") == 2);
        CheckLogPrivate(rig, Words, "synthetic reply words");
        Console.WriteLine("PASS Send later: at its time a message goes through the outbox exactly once, as a reply where it was one, and never again");
    }

    private static async Task OverdueAtLaunchAsync()
    {
        using var first = await Rig.CreateAsync();
        await first.Scheduled.StartAsync();
        var missed = await first.Scheduled.ScheduleAsync(Chat, "synthetic missed words", first.Clock.GetUtcNow().AddMinutes(10));
        var recent = await first.Scheduled.ScheduleAsync(Chat, "synthetic recent words", first.Clock.GetUtcNow().AddMinutes(60));
        first.Scheduled.Stop();
        // Closed for 65 minutes: the first is 55 minutes overdue, the second 5.
        first.Clock.Advance(TimeSpan.FromMinutes(65));
        using var next = await Rig.CreateAsync(first.Store, first.Clock);
        await next.Scheduled.StartAsync();
        Check(next.Scheduled.Find(missed.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Closed });
        await next.MoveAsync(TimeSpan.Zero);
        Check(next.Sender.Sends == 1 && next.Sender.Texts.Single() == "synthetic recent words" && next.Scheduled.Find(recent.Id) is null);
        for (var pass = 0; pass < 3; pass++) await next.MoveAsync(TimeSpan.FromMinutes(1));
        Check(next.Sender.Sends == 1);
        var row = ScheduledSendRows.Row(next.Scheduled.Find(missed.Id)!);
        Check(ScheduledSendRows.StatusOf(row.Delivery.SendState) == new ScheduledStatus(ScheduledSendState.NotSent, ScheduledSendReason.Closed));
        Check(next.Logged("overdue_held", "reason=closed") == 1);
        // Held across another restart until the user decides; Send now sends it once.
        using var third = await Rig.CreateAsync(first.Store, first.Clock);
        await third.Scheduled.StartAsync();
        await third.MoveAsync(TimeSpan.FromMinutes(1));
        Check(third.Sender.Sends == 0 && third.Scheduled.Find(missed.Id)?.State == ScheduledSendState.NotSent);
        Check(await third.Scheduled.SendNowAsync(missed.Id));
        Check(third.Sender.Sends == 1 && third.Sender.Texts.Single() == "synthetic missed words" && third.Scheduled.All.Count == 0);
        Console.WriteLine("PASS Send later: overdue by more than 10 minutes at launch it is held as not sent (Message Link was closed), within 10 it sends; Send now sends a held one once");
    }

    private static async Task QuitLeavesWaitingAsync()
    {
        using var rig = await Rig.CreateAsync();
        await rig.Scheduled.StartAsync();
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(5));
        rig.Outbox.Hold = TimeSpan.FromSeconds(10);
        // Signing out clears the outbox; a message only waiting is not in it, and is kept.
        rig.Outbox.Clear();
        Check(rig.Scheduled.Find(item.Id)?.State == ScheduledSendState.Waiting);
        // Quitting: Undo send takes back what it holds, and a scheduled message is not among them.
        rig.Scheduled.Stop();
        Check(rig.Outbox.TakeHeld().Count == 0);
        await rig.MoveAsync(TimeSpan.FromMinutes(6));
        Check(rig.Sender.Sends == 0);
        // It waits for the next run, and within its window it goes then.
        using var next = await Rig.CreateAsync(rig.Store, rig.Clock);
        Check((await next.State.ReadAsync<ScheduledSend[]>((await next.State.ProfileAsync())!, "scheduled", "all"))!.Single().State == ScheduledSendState.Waiting);
        await next.Scheduled.StartAsync();
        await next.MoveAsync(TimeSpan.Zero);
        Check(next.Sender.Sends == 1 && next.Scheduled.Find(item.Id) is null);
        Console.WriteLine("PASS Send later: quitting sends nothing that is only waiting; the next run sends it within its window");
    }

    private static async Task CrashMidSendAsync()
    {
        var blocked = new FakeSender { Block = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var crashed = await Rig.CreateAsync(sender: blocked);
        await crashed.Interrupted.LoadAsync();
        await crashed.Scheduled.StartAsync();
        var item = await crashed.Scheduled.ScheduleAsync(Chat, Words, crashed.Clock.GetUtcNow().AddMinutes(1));
        await crashed.MoveAsync(TimeSpan.FromMinutes(1));
        // Saved as sending before the service was called, and the call is still out when the run ends.
        var profile = (await crashed.State.ProfileAsync())!;
        Check(blocked.Sends == 1 && (await crashed.State.ReadAsync<ScheduledSend[]>(profile, "scheduled", "all"))!.Single().State == ScheduledSendState.Sending);
        // The run ends without a clean quit. The next one records an interrupted send and never sends it again.
        using var next = await Rig.CreateAsync(crashed.Store, crashed.Clock);
        await next.Interrupted.LoadAsync();
        await next.Scheduled.StartAsync();
        for (var pass = 0; pass < 3; pass++) await next.MoveAsync(TimeSpan.FromMinutes(10));
        Check(next.Sender.Sends == 0 && next.Scheduled.All.Count == 0);
        Check(next.Interrupted.ForChat(Chat) is [{ } carried] && carried.LocalId == item.Id);
        Check(next.Logged("scheduled-send interrupted") == 1);
        using var third = await Rig.CreateAsync(crashed.Store, crashed.Clock);
        await third.Interrupted.LoadAsync();
        await third.Scheduled.StartAsync();
        await third.MoveAsync(TimeSpan.FromMinutes(10));
        Check(third.Sender.Sends == 0 && third.Interrupted.ForChat(Chat).Count == 1);
        crashed.Dispose();
        Console.WriteLine("PASS Send later: a run that ends mid-send leaves an interrupted send (shown once, never retried), not a second send");
    }

    private static async Task WaitsForServiceAsync()
    {
        {
            using var rig = await Rig.CreateAsync();
            rig.Sender.Connected = false;
            await rig.Scheduled.StartAsync();
            var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(1));
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            await rig.MoveAsync(TimeSpan.FromMinutes(5));
            Check(rig.Sender.Sends == 0 && rig.Scheduled.Find(item.Id)?.State == ScheduledSendState.Waiting && rig.Logged("scheduled-send waiting") == 1);
            // Connected within the window: it goes.
            rig.Sender.Connected = true;
            await rig.MoveAsync(TimeSpan.FromSeconds(15));
            Check(rig.Sender.Sends == 1 && rig.Scheduled.All.Count == 0);
        }
        {
            using var rig = await Rig.CreateAsync();
            rig.Sender.Connected = false;
            await rig.Scheduled.StartAsync();
            var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(1));
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            await rig.MoveAsync(TimeSpan.FromMinutes(6));
            await rig.MoveAsync(TimeSpan.FromMinutes(6));
            // Never connected within 10 minutes: held, never sent late by itself.
            Check(rig.Sender.Sends == 0 && rig.Scheduled.Find(item.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Offline });
            rig.Sender.Connected = true;
            await rig.MoveAsync(TimeSpan.FromMinutes(5));
            Check(rig.Sender.Sends == 0);
            // Send now while it is connected again sends it once.
            Check(await rig.Scheduled.SendNowAsync(item.Id) && rig.Sender.Sends == 1);
        }
        {
            using var rig = await Rig.CreateAsync();
            rig.Sender.Permission = new(false, $"Synthetic refusal");
            await rig.Scheduled.StartAsync();
            var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(1));
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Sender.Sends == 0 && rig.Scheduled.Find(item.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Refused });
        }
        Console.WriteLine("PASS Send later: a service still connecting is waited for within the window; unreachable for 10 minutes or refusing, it is held, not sent");
    }

    // A Messenger conversation id names no account, so a message scheduled from one account is kept to it: after a
    // switch it is held as not sent rather than sent from the other account; while the conversation is not listed yet
    // it waits.
    private static async Task AccountScopeAsync()
    {
        {
            using var rig = await Rig.CreateAsync();
            rig.Scope = "messenger:account-a";
            await rig.Scheduled.StartAsync();
            var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(1));
            Check(item.Scope == "messenger:account-a");
            rig.Scope = "messenger:account-b";
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Sender.Sends == 0 && rig.Scheduled.Find(item.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Account });
            // Send now from the other account holds it again.
            await rig.Scheduled.SendNowAsync(item.Id);
            Check(rig.Sender.Sends == 0 && rig.Scheduled.Find(item.Id)?.Reason == ScheduledSendReason.Account);
        }
        {
            using var rig = await Rig.CreateAsync();
            rig.Scope = "messenger:account-a";
            await rig.Scheduled.StartAsync();
            var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(1));
            rig.Scope = null;
            await rig.MoveAsync(TimeSpan.FromMinutes(1));
            Check(rig.Sender.Sends == 0 && rig.Scheduled.Find(item.Id)?.State == ScheduledSendState.Waiting);
            rig.Scope = "messenger:account-a";
            await rig.MoveAsync(TimeSpan.FromSeconds(15));
            Check(rig.Sender.Sends == 1 && rig.Scheduled.All.Count == 0);
        }
        Console.WriteLine("PASS Send later: a message scheduled from one Messenger account is held, never sent, after switching to another");
    }

    // Every status a scheduled row can be drawn in, worded once: each reason a message is not sent has its own sentence, and the send state a row is drawn with
    // reads back as the status it was made from. The phone words the server's statuses the same (AndroidSharedRowsChecks).
    private static void StatusWords()
    {
        const string At = "8:00 PM";
        static ScheduledStatus NotSent(ScheduledSendReason reason) => new(ScheduledSendState.NotSent, reason);
        var words = new Dictionary<ScheduledStatus, string>
        {
            [new(ScheduledSendState.Waiting, ScheduledSendReason.None)] = "Scheduled for 8:00 PM",
            [new(ScheduledSendState.Waiting, ScheduledSendReason.Scheduling)] = "Scheduling…",
            [new(ScheduledSendState.Sending, ScheduledSendReason.None)] = "",
            [NotSent(ScheduledSendReason.None)] = "Not sent. Held after a restore. It was scheduled for 8:00 PM",
            [NotSent(ScheduledSendReason.Closed)] = "Not sent. Your Message Link Server wasn't running at 8:00 PM",
            [NotSent(ScheduledSendReason.Offline)] = "Not sent. The service wasn't connected at 8:00 PM",
            [NotSent(ScheduledSendReason.Refused)] = "Not sent. The service couldn't take it at 8:00 PM",
            [NotSent(ScheduledSendReason.Late)] = "Not sent. Message Link Server couldn't send it at 8:00 PM",
            [NotSent(ScheduledSendReason.Account)] = "Not sent. A different account is signed in now",
            [NotSent(ScheduledSendReason.Moved)] = "Not sent. Scheduled for 8:00 PM on this PC, before Message Link moved to its server",
            [NotSent(ScheduledSendReason.Unconfirmed)] = "Not sent. The server never confirmed it was scheduled for 8:00 PM",
        };
        // Scheduling is a client's own, for a message drawn while its server answers: never a reason a message was not sent.
        Check(Enum.GetValues<ScheduledSendReason>().Where(reason => reason != ScheduledSendReason.Scheduling).All(reason => words.ContainsKey(NotSent(reason))));
        foreach (var (status, sentence) in words)
        {
            Check(ScheduledSendRows.Describe(status, At) == sentence);
            var drawn = ScheduledSendRows.SendState(new ScheduledSend("local:scheduled:words", Chat, Words, Start, Start, State: status.State, Reason: status.Reason));
            Check(ScheduledSendRows.StatusOf(drawn) == status && ScheduledSendRows.Is(drawn) == (status.State != ScheduledSendState.Sending));
        }
        Check(ScheduledSendRows.StatusOf("SUCCESS") is null && ScheduledSendRows.StatusOf(ScheduledSendRows.NotSentPrefix + "4") is null && !ScheduledSendRows.Is((string?)null));
        Console.WriteLine($"PASS Send later words each of a row's {words.Count} statuses once, and a row's send state reads back as its status");
    }

    private static async Task RowsAsync()
    {
        var chat = Summary(Chat, "Messenger");
        var sent = Message("sent-1", Chat, Start.AddMinutes(-5), "Already sent", true) with { Delivery = new("SUCCESS", null, null, null, new Dictionary<string, bool?>()) };
        var waiting = new ScheduledSend("local:scheduled:a", Chat, Words, Start.AddHours(2), Start);
        var waitingRow = ScheduledSendRows.Row(waiting);
        var lookup = new Dictionary<string, ChatMessage> { [sent.Id] = sent, [waitingRow.Id] = waitingRow };
        var rows = new[] { new MessageItemViewModel(sent, null, chat, lookup, true, true), new MessageItemViewModel(waitingRow, sent, chat, lookup) };
        Check(rows[1].IsScheduled && rows[1].ReceiptStage == "sending" && rows[1].AttentionText.StartsWith("Scheduled for ", StringComparison.Ordinal));
        Check(!rows[1].IsHeld && rows[1].Status == rows[1].AttentionText);
        // Compare a schedule with a send of now, not one stamped with its due time. Empty/old threads also need the
        // same date and time headers before and after Send now, as does a same-day thread with a ten-minute gap.
        var current = new DateTimeOffset(2026, 11, 6, 12, 0, 0, TimeSpan.Zero).ToLocalTime();
        var recent = sent with { Timestamp = current.AddMinutes(-2) };
        foreach (var due in new[] { current.AddDays(-1), current.AddDays(1), current.AddDays(3) })
        {
            var future = ScheduledSendRows.Row(waiting with { Due = due });
            foreach (var previous in new ChatMessage?[] { null, recent, recent with { Timestamp = current.AddDays(-1) }, recent with { Timestamp = current.AddMinutes(-30) } })
            {
                var futureRow = new MessageItemViewModel(future, previous, chat, lookup, now: current);
                var missedRow = new MessageItemViewModel(future with { Delivery = future.Delivery with { SendState = ScheduledSendRows.NotSentPrefix + "OFFLINE" } }, previous, chat, lookup, now: current);
                var sentRow = new MessageItemViewModel(future with { Timestamp = current, Delivery = future.Delivery with { SendState = "SUCCESS" } }, previous, chat, lookup, now: current);
                foreach (var pendingRow in new[] { futureRow, missedRow })
                    Check(pendingRow.ShowDivider == sentRow.ShowDivider && pendingRow.DateLabel == sentRow.DateLabel
                        && pendingRow.ShowHeader == sentRow.ShowHeader && pendingRow.ShowTime == sentRow.ShowTime && pendingRow.HeaderTime == sentRow.HeaderTime);
                Check(missedRow.AttentionText.StartsWith("Not sent", StringComparison.Ordinal));
            }
        }
        var held = new MessageItemViewModel(ScheduledSendRows.Row(waiting with { State = ScheduledSendState.NotSent, Reason = ScheduledSendReason.Offline }), sent, chat, lookup);
        Check(held.IsScheduled && held.ReceiptStage == "failed"
            && held.AttentionText == ScheduledSendRows.Describe(new ScheduledStatus(ScheduledSendState.NotSent, ScheduledSendReason.Offline), held.Message.Timestamp, DateTimeOffset.Now));
        // With files (protocol 37): drawn with what is still to go, its photos and files read from the server by id,
        // and the words unless they went.
        var withFiles = waiting with
        {
            Id = "host:scheduled:files", Files = [new("a.jpg", "image/jpeg", 10, Width: 40, Height: 30), new("b.jpg", "image/jpeg", 20), new("c.jpg", "image/jpeg", 30)],
        };
        var whole = ScheduledSendRows.Row(withFiles);
        Check(whole is { Type: "media", Text: Words, Attachments: [{ Type: "image", Width: 40 }, _, _] } && whole.Attachments[2].Id == ScheduledFiles.IdOf(withFiles.Id, 2));
        var partly = ScheduledSendRows.Row(withFiles with { State = ScheduledSendState.NotSent, Reason = ScheduledSendReason.Refused, SentFiles = 2 });
        Check(partly is { Text: Words, Attachments: [{ Name: "c.jpg" }] } && partly.Attachments[0].Id == ScheduledFiles.IdOf(withFiles.Id, 2));
        Check(ScheduledSendRows.Row(withFiles with { Text = "" }).Text is null && ScheduledSendRows.Row(withFiles with { SentFiles = 2, TextSent = true }).Text is null);
        Check(new MessageItemViewModel(whole, sent, chat, lookup).IsScheduled);
        // A row of words alone carries none of the file fields, so a row saved without them reads the same.
        Check(System.Text.Json.JsonSerializer.Serialize(waiting) is var plain && !plain.Contains("Files", StringComparison.Ordinal) && !plain.Contains("SentFiles", StringComparison.Ordinal) && !plain.Contains("TextSent", StringComparison.Ordinal)
            && !plain.Contains("Attachments", StringComparison.Ordinal) && !plain.Contains("TextLeft", StringComparison.Ordinal));
        // Up's edit is still the newest sent message: a scheduled row is not sent yet.
        Check(EditTarget.Choose(rows, Chat, _ => true).Message?.Id == sent.Id);
        // The outbox takes one id once.
        using var outbox = new Outbox(new FakeSender(), []);
        var first = outbox.SendOperationAsync(Chat, Words, _ => Task.FromResult(new SendReceipt(Chat, "p1")), true, localId: "local:scheduled:dup");
        var second = outbox.SendOperationAsync(Chat, Words, _ => Task.FromResult(new SendReceipt(Chat, "p2")), true, localId: "local:scheduled:dup");
        Check(second.IsFaulted && second.Exception?.InnerException is InvalidOperationException && outbox.ForChat(Chat).Count == 1);
        Console.WriteLine("PASS Send later: a scheduled row says when (or why it was not sent), never takes Up's edit, and one id is sent at most once");
        await Task.CompletedTask;
    }

    private static async Task ConversationRowsAsync()
    {
        using var rig = await Rig.CreateAsync();
        var chat = Summary(Chat, "Messenger");
        rig.Sender.Summary = chat;
        rig.Sender.Page = [Message("sent-1", Chat, Start.AddMinutes(-5), "Already sent", true) with { Delivery = new("SUCCESS", null, null, null, new Dictionary<string, bool?>()) }];
        using var history = new ConversationViewModel(rig.Sender, new());
        history.AttachOutbox(rig.Outbox);
        history.AttachScheduled(rig.Scheduled);
        await history.OpenAsync(chat);
        await rig.Scheduled.StartAsync();
        var later = await rig.Scheduled.ScheduleAsync(Chat, "synthetic later", rig.Clock.GetUtcNow().AddMinutes(30));
        var sooner = await rig.Scheduled.ScheduleAsync(Chat, "synthetic sooner", rig.Clock.GetUtcNow().AddMinutes(10));
        // After everything sent, soonest first, and the receipt stays under the newest sent message.
        Check(history.Messages.Select(row => row.Message.Id).SequenceEqual(["sent-1", sooner.Id, later.Id]));
        Check(history.Messages[0].ShowReceipt && history.Messages[1].IsScheduled && history.Messages[2].IsScheduled);
        var row = history.Messages[1];
        await rig.MoveAsync(TimeSpan.FromMinutes(10));
        // Fixed: a second send that should not happen has no event to wait for, only time for it to go out.
        await Task.Delay(200);
        // The same row carries on as the send: same id, no longer scheduled.
        Check(rig.Sender.Sends == 1 && history.Messages.Count(item => item.Message.Id == sooner.Id) == 1);
        Check(history.Messages.Single(item => item.Message.Id == sooner.Id) is { IsScheduled: false } && ReferenceEquals(history.Messages.Single(item => item.Message.Id == sooner.Id), row));
        Check(history.Messages[^1].Message.Id == later.Id && history.Messages[^1].IsScheduled);
        await rig.Scheduled.CancelAsync(later.Id);
        Check(history.Messages.All(item => item.Message.Id != later.Id));
        Console.WriteLine("PASS Send later: scheduled rows follow the conversation, soonest first, and the row that starts sending stays the same row");
    }

    // What a scheduled row says when Send now, Edit or Cancel did nothing or threw: the module's own words where the
    // failure carries them, a fixed sentence for anything else, and one for each action that did nothing.
    private static void RowSentences()
    {
        var actions = new[] { ScheduledRowAction.SendNow, ScheduledRowAction.Edit, ScheduledRowAction.Cancel };
        foreach (var action in actions)
        {
            foreach (var words in new Exception[] { new InvalidOperationException(ScheduledSends.NotConnectedSentence), new ScheduledOfflineException("Offline words."),
                new ScheduledAnswerLostException("Lost words."), new ScheduledOutcomeUnknownException("Unknown words.", "op", "id"),
                new ScheduledStoreException($"Store words.") })
                Check(ScheduledSends.FailedSentence(action, words) == words.Message);
            // Words not written for a person: a store's path, a disposed object, an empty refusal.
            var fixedWords = ScheduledSends.FailedSentence(action, new IOException(@"C:\Users\someone\state.db is locked"));
            Check(fixedWords.StartsWith("Couldn't ", StringComparison.Ordinal) && fixedWords.EndsWith(" Try again.", StringComparison.Ordinal));
            Check(ScheduledSends.FailedSentence(action, new ObjectDisposedException("store")) == fixedWords && ScheduledSends.FailedSentence(action, new InvalidOperationException("")) == fixedWords);
            Check(ScheduledSends.NotDoneSentence(action).EndsWith(" It may already be sending, or it changed on another device.", StringComparison.Ordinal));
        }
        Check(actions.Select(ScheduledSends.NotDoneSentence).Distinct().Count() == 3 && actions.Select(action => ScheduledSends.FailedSentence(action, new IOException())).Distinct().Count() == 3);
        // The server answers a refusal with the engine's words alone (RefusedException, ScheduledStoreException): a
        // store's own exception (its path), a disposed object or a framework's own argument or state check crosses as no
        // words, whatever its type.
        Check(MessageLink.Server.ServerScheduledSends.Shown(new ScheduledStoreException($"Store words.")) == Sentence.Of("Store words.") &&
            MessageLink.Server.ServerScheduledSends.Shown(new RefusedException($"Too many.")) == Sentence.Of("Too many.") &&
            MessageLink.Server.ServerScheduledSends.Shown(new InvalidOperationException(@"C:\Users\someone\state.db")) is null && MessageLink.Server.ServerScheduledSends.Shown(new ArgumentException("+1 555 0100")) is null &&
            MessageLink.Server.ServerScheduledSends.Shown(new IOException(@"/data/scheduled.db is locked")) is null && MessageLink.Server.ServerScheduledSends.Shown(new ObjectDisposedException("rows")) is null &&
            MessageLink.Server.ServerScheduledSends.Shown(new ArgumentNullException("id")) is null);
        Console.WriteLine("PASS A scheduled row's Send now, Edit and Cancel say the module's own words when it has them, and say when they did nothing");
    }

    private static void Presets()
    {
        var zone = TimeZoneInfo.Utc;
        var morning = LaterTimes.Presets(new DateTimeOffset(2026, 9, 27, 10, 0, 0, TimeSpan.Zero), zone);
        Check(morning.Select(p => p.At.UtcDateTime).SequenceEqual([new DateTime(2026, 9, 27, 11, 0, 0), new DateTime(2026, 9, 27, 20, 0, 0), new DateTime(2026, 9, 28, 8, 0, 0)]));
        Check(morning[0].Label == "In 1 hour" && morning[1].Label.StartsWith("This evening", StringComparison.Ordinal) && morning[2].Label.StartsWith("Tomorrow morning", StringComparison.Ordinal));
        var evening = LaterTimes.Presets(new DateTimeOffset(2026, 9, 27, 19, 30, 0, TimeSpan.Zero), zone);
        Check(evening.Count == 2 && evening[1].At == new DateTimeOffset(2026, 9, 28, 8, 0, 0, TimeSpan.Zero));
        var night = LaterTimes.Presets(new DateTimeOffset(2026, 9, 27, 3, 0, 0, TimeSpan.Zero), zone);
        Check(night.Count == 3 && night[2].Label.StartsWith("This morning", StringComparison.Ordinal) && night[2].At == new DateTimeOffset(2026, 9, 27, 8, 0, 0, TimeSpan.Zero));
        var now = new DateTimeOffset(2026, 9, 27, 10, 0, 0, TimeSpan.Zero);
        Check(LaterTimes.Picked(new DateTime(2026, 9, 27), TimeSpan.FromHours(9), now, zone) is null);
        Check(LaterTimes.Picked(new DateTime(2026, 9, 27), TimeSpan.FromHours(15), now, zone) == new DateTimeOffset(2026, 9, 27, 15, 0, 0, TimeSpan.Zero));
        Console.WriteLine("PASS Send later and Remind me: the quick times are an hour, this evening while there is time and the next 8 AM; a picked time must be to come");
    }

    private static async Task RemindersAsync()
    {
        var clock = new ManualClock(Start);
        var store = new MemoryStore();
        var saved = new SavedMessages(store, clock);
        var chat = Summary(Chat, "Messenger");
        var message = Message("incoming-1", Chat, Start.AddMinutes(-3), "synthetic reminder words", false);
        var accounts = new Dictionary<string, string> { [chat.AccountId] = "scope-a" };
        var fixture = new NotificationFixture();
        var log = new List<string>();
        using (var reminders = new MessageReminders(saved, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(accounts)),
                   fixture.Observer, clock, log: line => { lock (log) log.Add(line); }))
        {
            var at = Start.AddHours(1);
            await saved.SetReminderAsync("scope-a", chat, message, at);
            // Kept in Saved Messages with its time.
            Check((await saved.ListAsync(["scope-a"])).Single() is { RemindAt: { } kept } && kept == at);
            reminders.Start(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromMinutes(30)); await reminders.Idle;
            Check(fixture.Presenter.Shown.Count == 0);
            clock.Advance(TimeSpan.FromMinutes(31)); await reminders.Idle;
            var shown = fixture.Presenter.Shown.Single();
            Check(shown.Title == "Reminder · " + chat.Title && shown.Preview == "synthetic reminder words" && shown.Attribution == "Reminder" && !shown.Silent);
            Check(shown.Record is { IsReminder: true, CanReply: false, CanRead: false } && shown.Record.MessageId == message.Id && shown.Record.ChatId == Chat);
            Check((await saved.GetAsync("scope-a", Chat, message.Id)) is { RemindAt: null, RemindedAt: { } done } && done == at);
            for (var pass = 0; pass < 3; pass++) { clock.Advance(TimeSpan.FromMinutes(5)); await reminders.Idle; }
            Check(fixture.Presenter.Shown.Count == 1);
            Console.WriteLine("PASS Remind me: kept in Saved Messages with its time, it raises one notification then, about that message, with no reply or read button");
        }

        // Due while Message Link was closed: delivered once at the next start, after the quiet period, and said to be
        // late.
        var lateAt = clock.GetUtcNow().AddMinutes(20);
        await saved.SetReminderAsync("scope-a", chat, message, lateAt);
        clock.Advance(TimeSpan.FromHours(3));
        using (var next = new MessageReminders(saved, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(accounts), fixture.Observer, clock,
                   log: line => { lock (log) log.Add(line); }))
        {
            next.Start(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromSeconds(5)); await next.Idle;
            Check(fixture.Presenter.Shown.Count == 1);
            clock.Advance(TimeSpan.FromSeconds(6)); await next.Idle;
            Check(fixture.Presenter.Shown.Count == 2 && fixture.Presenter.Shown[1].Attribution!.StartsWith("Reminder for ", StringComparison.Ordinal));
        }
        using (var third = new MessageReminders(saved, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(accounts), fixture.Observer, clock))
        {
            third.Start(TimeSpan.Zero);
            clock.Advance(TimeSpan.FromMinutes(2)); await third.Idle;
            Check(fixture.Presenter.Shown.Count == 2);
        }
        Console.WriteLine("PASS Remind me: a reminder due while Message Link was closed is delivered once at the next start, after the quiet period");

        // Raised once already (a run that ended before it could mark it): not raised again, only marked.
        var crashAt = clock.GetUtcNow().AddMinutes(-1);
        await saved.SetReminderAsync("scope-a", chat, message, crashAt);
        Check(await fixture.Observer.RemindAboutMessageAsync(chat, message, "scope-a", crashAt) == ReminderOutcome.Shown);
        using (var again = new MessageReminders(saved, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(accounts), fixture.Observer, clock,
                   log: line => { lock (log) log.Add(line); }))
        {
            again.Start(TimeSpan.Zero);
            clock.Advance(TimeSpan.FromSeconds(1)); await again.Idle;
            Check(fixture.Presenter.Shown.Count == 3 && (await saved.GetAsync("scope-a", Chat, message.Id))?.RemindAt is null);
            Check(log.Any(line => line.Contains("already=1", StringComparison.Ordinal)));
        }

        // Cancelled, unsaved, or saved by an account not signed in now: nothing, and the last is kept for that account.
        var other = Message("incoming-2", Chat, Start, "synthetic other words", false);
        await saved.SetReminderAsync("scope-a", chat, other, clock.GetUtcNow().AddMinutes(5));
        await saved.SetReminderAsync("scope-a", chat, other, null);
        Check(await saved.GetAsync("scope-a", Chat, other.Id) is { RemindAt: null });
        var third2 = Message("incoming-3", Chat, Start, "synthetic third words", false);
        await saved.SetReminderAsync("scope-a", chat, third2, clock.GetUtcNow().AddMinutes(5));
        await saved.RemoveAsync("scope-a", Chat, third2.Id);
        var away = Message("incoming-4", Chat, Start, "synthetic away words", false);
        await saved.SetReminderAsync("scope-a", chat, away, clock.GetUtcNow().AddMinutes(5));
        var signedIn = new Dictionary<string, string>();
        using (var check = new MessageReminders(saved, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(signedIn)),
                   fixture.Observer, clock))
        {
            check.Start(TimeSpan.Zero);
            clock.Advance(TimeSpan.FromMinutes(6)); await check.Idle;
            clock.Advance(TimeSpan.FromMinutes(1)); await check.Idle;
            Check(fixture.Presenter.Shown.Count == 3 && (await saved.GetAsync("scope-a", Chat, away.Id))?.RemindAt is not null);
            // The account signs in again: its reminder comes, once.
            signedIn[chat.AccountId] = "scope-a";
            clock.Advance(TimeSpan.FromMinutes(11)); await check.Idle;
            clock.Advance(TimeSpan.FromSeconds(1)); await check.Idle;
            Check(fixture.Presenter.Shown.Count == 4 && fixture.Presenter.Shown[3].Record.MessageId == away.Id);
        }
        lock (log)
            foreach (var line in log)
                Check(!line.Contains("synthetic", StringComparison.Ordinal) && !line.Contains(Chat, StringComparison.Ordinal) && !line.Contains(chat.Title, StringComparison.Ordinal));
        Console.WriteLine("PASS Remind me: raised at most once even across a crash; a cancelled or unsaved one never, one for a signed-out account when it is back; the log names nothing");
    }

    // What a reminder shows follows Notification options, and Pause sends it to Notification Center without a banner.
    // It was asked for by name, so it comes while the window has focus and while that service's notifications are off.
    private static async Task ReminderShapeAsync()
    {
        var chat = Summary(Chat, "Messenger");
        var message = Message("incoming-1", Chat, Start, "synthetic hidden words", false);
        async Task<NotificationContent?> RaiseAsync(Action<NotificationPreferences> set, DateTimeOffset at)
        {
            var fixture = new NotificationFixture();
            set(fixture.Preferences);
            await fixture.Observer.RemindAboutMessageAsync(chat, message, "scope-a", at);
            return fixture.Presenter.Shown.SingleOrDefault();
        }
        var at = DateTimeOffset.UtcNow;
        var senderOnly = await RaiseAsync(p => p.Options = NotificationOptions.Default with { Detail = NotificationDetail.SenderOnly }, at);
        Check(senderOnly is { } a && a.Title == "Reminder · " + chat.Title && !a.Preview.Contains("hidden", StringComparison.Ordinal));
        var none = await RaiseAsync(p => p.Options = NotificationOptions.Default with { Detail = NotificationDetail.None }, at);
        Check(none is { Title: "Message Link", Preview: "Reminder" });
        var paused = await RaiseAsync(p => p.AwayReason = () => "paused until 3:00 PM", at);
        Check(paused is { Silent: true } && paused.Preview == "synthetic hidden words");
        var focused = await RaiseAsync(p => { p.WindowFocused = true; p.Options = NotificationOptions.Default.WithService("Messenger", false); }, at);
        Check(focused is not null);
        var off = await RaiseAsync(p => p.Enabled = false, at);
        Check(off is null);
        Console.WriteLine("PASS Remind me: hide-text and No details are honoured, Pause makes it silent, and it is not lost to a focused window or a service turned off");
    }

    private static ChatSummary Summary(string id, string network) => new(id, "messenger:me", "Synthetic reminder person", network,
        "single", Start, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new("synthetic-contact", "Synthetic person")], 1);
    private static ChatMessage Message(string id, string chat, DateTimeOffset at, string text, bool outgoing) =>
        new(id, chat, outgoing ? "self" : "synthetic-contact", outgoing ? "You" : "Synthetic person", at, at.ToUnixTimeMilliseconds().ToString(), text, "text",
            outgoing, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Scheduled send assertion failed at ScheduledSendChecks.cs:{line}"); }

    private static void CheckLogPrivate(Rig rig, params string[] words) => Check(!rig.LogNames([.. words, Chat]));

    private static async Task UnsavedNeverQueuedAsync()
    {
        using var rig = await Rig.CreateAsync();
        await rig.Scheduled.StartAsync();
        using var composer = new ComposerViewModel(rig.Sender, rig.Outbox, rig.Sender, rig.State, rig.Interrupted, null, rig.Scheduled) { IsLive = true };
        await composer.SelectAsync(Chat);
        composer.Text = Words;
        // The store refuses: the composer says it could not schedule, keeps the words, and the alarm has nothing to
        // send.
        rig.Store.FailWrites = true;
        Check(!await composer.ScheduleAsync(rig.Clock.GetUtcNow().AddMinutes(5)) && composer.Text == Words && rig.Scheduled.All.Count == 0);
        await rig.MoveAsync(TimeSpan.FromMinutes(10));
        Check(rig.Sender.Sends == 0 && rig.Logged("scheduled-send scheduled") == 0);
        // Trying again once the store is back schedules one message, sent once.
        rig.Store.FailWrites = false;
        Check(await composer.ScheduleAsync(rig.Clock.GetUtcNow().AddMinutes(5)) && rig.Scheduled.All.Count == 1);
        await rig.MoveAsync(TimeSpan.FromMinutes(5));
        Check(rig.Sender.Sends == 1 && rig.Logged("scheduled-send scheduled") == 1);
        Console.WriteLine("PASS Send later: a message the store would not keep is not left queued, so it never sends after \"Could not schedule\" and a retry makes one");
    }

    private static async Task ThrowsIoAsync(Func<Task> action)
    {
        try { await action(); }
        catch (IOException) { return; }
        throw new Exception("Expected IOException");
    }

    // Cancel and Edit are only done once the store says so. A removal the store refused leaves the message scheduled
    // and cancellable (a restart would otherwise reload it from disk and send it), and while the store is still working
    // on the removal the alarm cannot send it.
    private static async Task CancelNotKeptAsync()
    {
        using var rig = await Rig.CreateAsync();
        await rig.Scheduled.StartAsync();
        var due = rig.Clock.GetUtcNow().AddMinutes(5);
        var first = await rig.Scheduled.ScheduleAsync(Chat, Words, due);
        var second = await rig.Scheduled.ScheduleAsync(Chat, "synthetic second words", due.AddMinutes(30));
        var changes = 0;
        rig.Scheduled.Changed += (_, _) => changes++;

        // Refused (the list is rewritten): thrown, the same message is still listed, in the same state, and it was
        // announced as neither gone nor changed.
        rig.Store.FailWrites = true;
        await ThrowsIoAsync(() => rig.Scheduled.CancelAsync(first.Id));
        Check(rig.Scheduled.Find(first.Id) == first && rig.Scheduled.All.Count == 2 && changes == 0);
        await ThrowsIoAsync(() => rig.Scheduled.TakeForEditAsync(first.Id));
        Check(rig.Scheduled.Find(first.Id) == first && rig.Logged("scheduled-send cancel_failed", "by=user") == 1 && rig.Logged("scheduled-send cancelled") == 0);
        // Still cancellable once the store is back, and gone from the next run as well.
        rig.Store.FailWrites = false;
        Check(await rig.Scheduled.CancelAsync(first.Id) && rig.Scheduled.Find(first.Id) is null && changes == 1);
        using (var reread = await Rig.CreateAsync(rig.Store, rig.Clock))
        {
            await reread.Scheduled.StartAsync();
            Check(reread.Scheduled.All.Select(item => item.Id).SequenceEqual([second.Id]));
            reread.Scheduled.Stop();
        }

        // The last message goes by deleting the list: a refused delete is the same.
        rig.Store.FailDeletes = true;
        await ThrowsIoAsync(() => rig.Scheduled.CancelAsync(second.Id));
        Check(rig.Scheduled.Find(second.Id) == second);
        rig.Store.FailDeletes = false;
        Check(await rig.Scheduled.CancelAsync(second.Id) && rig.Scheduled.All.Count == 0);

        // While the store is still working, the removed message is not sent when its time comes; refused after that, it
        // is back, and since the person is told it is still scheduled it is held for the grace past its time and then
        // goes, once.
        var pending = await rig.Scheduled.ScheduleAsync(Chat, "synthetic pending words", rig.Clock.GetUtcNow().AddMinutes(5));
        var gate = new TaskCompletionSource();
        rig.Store.Gate = gate.Task; rig.Store.FailWrites = true; rig.Store.FailDeletes = true;
        var cancelling = rig.Scheduled.CancelAsync(pending.Id);
        Check(!cancelling.IsCompleted && rig.Scheduled.Find(pending.Id) is null);
        await rig.MoveAsync(TimeSpan.FromMinutes(6));
        Check(rig.Sender.Sends == 0);
        gate.SetResult();
        await ThrowsIoAsync(() => cancelling);
        rig.Store.Gate = null; rig.Store.FailWrites = false; rig.Store.FailDeletes = false;
        Check(rig.Scheduled.Find(pending.Id) is { State: ScheduledSendState.Waiting });
        await rig.MoveAsync(TimeSpan.Zero);
        Check(rig.Sender.Sends == 0);
        await rig.MoveAsync(ScheduledSendEngine.CancelGrace - TimeSpan.FromSeconds(1));
        Check(rig.Sender.Sends == 0 && rig.Scheduled.Find(pending.Id) is { State: ScheduledSendState.Waiting });
        await rig.MoveAsync(TimeSpan.FromSeconds(1));
        Check(rig.Sender.Sends == 1 && rig.Sender.Texts.Single() == "synthetic pending words");
        // A save that succeeds while the cancel's is failing stores the list without the message. Put back, it is saved
        // again, so a restart still finds a message the person was told is scheduled.
        // (Another message stays scheduled throughout, so the cancel rewrites the list rather than deleting it.)
        var filler = await rig.Scheduled.ScheduleAsync(Chat, "synthetic filler words", rig.Clock.GetUtcNow().AddMinutes(90));
        var raced = await rig.Scheduled.ScheduleAsync(Chat, "synthetic raced words", rig.Clock.GetUtcNow().AddMinutes(5));
        var meanwhile = new TaskCompletionSource();
        rig.Store.Gate = meanwhile.Task; rig.Store.FailOnce = true;
        var racing = rig.Scheduled.CancelAsync(raced.Id);
        var other = rig.Scheduled.ScheduleAsync(Chat, "synthetic other words", rig.Clock.GetUtcNow().AddMinutes(30));
        meanwhile.SetResult();
        await ThrowsIoAsync(() => racing);
        var otherItem = await other;
        rig.Store.Gate = null;
        Check(rig.Scheduled.Find(raced.Id) is not null);
        using (var restarted = await Rig.CreateAsync(rig.Store, rig.Clock))
        {
            await restarted.Scheduled.StartAsync();
            Check(restarted.Scheduled.All.Select(item => item.Id).Order().SequenceEqual(new[] { filler.Id, raced.Id, otherItem.Id }.Order()));
            restarted.Scheduled.Stop();
        }
        Check(await rig.Scheduled.CancelAsync(raced.Id) && await rig.Scheduled.CancelAsync(otherItem.Id) && await rig.Scheduled.CancelAsync(filler.Id));
        // Kept this time: gone, and never sent.
        var kept =await rig.Scheduled.ScheduleAsync(Chat, "synthetic kept words", rig.Clock.GetUtcNow().AddMinutes(5));
        Check(await rig.Scheduled.CancelAsync(kept.Id));
        await rig.MoveAsync(TimeSpan.FromMinutes(6));
        Check(rig.Sender.Sends == 1);
        CheckLogPrivate(rig, Words, "synthetic second words", "synthetic pending words", "synthetic kept words", "synthetic filler words", "synthetic raced words", "synthetic other words");
        Console.WriteLine("PASS Send later: a cancel or edit the store did not keep puts the message back (saved again, held a minute past its time), still cancellable; one being kept cannot be sent meanwhile");
    }

    private static async Task WindowJudgedAtSendAsync()
    {
        using var rig = await Rig.CreateAsync();
        await rig.Scheduled.StartAsync();
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddMinutes(5));
        // The pass starts 9.5 minutes after its time, and the service takes a minute to answer the send check.
        rig.Sender.DuringPermission = () => rig.Clock.Now += TimeSpan.FromMinutes(1);
        await rig.MoveAsync(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(570));
        Check(rig.Sender.Sends == 0 && rig.Scheduled.Find(item.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Late });
        Check(rig.Logged("overdue_held", "reason=late") == 1 && rig.Logged("scheduled-send due") == 0);
        Console.WriteLine("PASS Send later: the ten-minute window is judged when the message would go, so a slow send check cannot carry it past");
    }
}
