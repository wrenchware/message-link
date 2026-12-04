using System.Runtime.CompilerServices;
using MessageLink.Client;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ScheduledRig;
using Rig = ScheduledRig;

// ScheduledSends through the interface the window uses, over the shared rig: a fake link that models the server, the
// PC's store, a real outbox over a counting sender and a manual clock: the server keeps and fires the schedule, and
// the PC's own old list is dropped. Nothing here reaches a service, an account or a real
// conversation.
internal static class ScheduledModuleChecks
{
    private const string Chat = "messenger:scheduled-module", Other = "messenger:scheduled-module-other";
    private const string Words = "synthetic module words";

    public static async Task RunAsync()
    {
        await OldPcListDroppedAsync();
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
        await RevZeroIsNotCommandedAsync();
        await DeadlinesRedrawAsync();
    }

    // A row the replica holds at rev 0 (cached, not read back from a server): drawn, never commanded, and the replica
    // read again.
    private static async Task RevZeroIsNotCommandedAsync()
    {
        using var rig = Rig.Linked(autoPublish: false);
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
        using var rig = Rig.Linked(autoPublish: false);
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

    // ---- No server heard yet ----

    // ---- The server's custody ----

    private static async Task ServerScheduleAndBridgeAsync()
    {
        using var rig = Rig.Linked(autoPublish: false);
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
        using var rig = Rig.Linked();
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
        using var rig = Rig.Linked();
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
        using var rig = Rig.Linked();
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
            using var rig = await Rig.CreateAsync();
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
            using var rig = Rig.Linked();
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
        Console.WriteLine("PASS Scheduled sends (module): a message held as not sent is told once, on a PC with no server and under the server's");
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
        // A first read of the kept stand-ins that fails is tried again at the next change of the rows, not left out for the session.
        link.FailStandInRead = true;
        using (var unread = rig.Again())
        {
            await unread.Scheduled.StartAsync();
            await unread.MoveAsync(TimeSpan.FromMinutes(1));
            Check(unread.Scheduled.Find(stand.Id) is null);
            link.FailStandInRead = false;
            link.RaiseRowsChanged();
            await unread.SettleAsync();
            Check(unread.Scheduled.Find(stand.Id) is { Text: Words }, "a stand-in whose first read failed stayed hidden");
        }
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

    // The list a client of a server kept on the PC for a server older than protocol 9 (moved sends, and one an old run left
    // sending): nothing of it is drawn or sent, however its time comes; it is removed as the profile is first read, with one
    // line that counts it; a profile with none writes no line; and a later run finds nothing to drop.
    private static async Task OldPcListDroppedAsync()
    {
        using var rig = Rig.Linked();
        var now = rig.Clock.GetUtcNow();
        var profile = (await rig.State.ProfileAsync())!;
        await rig.State.WriteAsync(profile, "scheduled", "all", new[]
        {
            new ScheduledSend("local:scheduled:module-moved", Chat, Words, now.AddMinutes(1), now.AddHours(-1), State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved),
            new ScheduledSend("local:scheduled:module-waiting", Chat, "synthetic waiting words", now.AddMinutes(2), now.AddHours(-1)),
            new ScheduledSend("local:scheduled:module-sending", Other, "synthetic sending words", now.AddMinutes(-3), now.AddHours(-1), State: ScheduledSendState.Sending, SendingAt: now.AddMinutes(-2)),
        });
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        await rig.MoveAsync(TimeSpan.FromMinutes(5));
        Check(rig.Logged("scheduled moved dropped n=3") == 1, string.Join(" | ", rig.Lines));
        Check((await rig.SavedAsync()).Length == 0 && rig.Scheduled.All.Count == 0 && rig.Sender.Sends == 0 && rig.Link!.Calls.Count == 0);
        Check(rig.Interrupted.ForChat(Other).Count == 0, "a row of the old list was carried as interrupted");
        using var again = rig.Again();
        await again.Scheduled.StartAsync();
        await again.SettleAsync();
        Check(again.Logged("scheduled moved dropped") == 0 && again.Sender.Sends == 0);
        Console.WriteLine("PASS Scheduled sends (module): the PC's old list is never drawn or sent, and is dropped once with a count of what it held");
    }

    private static async Task<TException> ThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try { await action(); }
        catch (TException expected) { return expected; }
        catch (Exception other) { throw new Exception($"Expected {typeof(TException).Name} but got {other.GetType().Name}: {other.Message}"); }
        throw new Exception($"Expected {typeof(TException).Name} but nothing was thrown");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ScheduledModuleChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
