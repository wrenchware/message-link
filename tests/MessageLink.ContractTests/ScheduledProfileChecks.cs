using System.Runtime.CompilerServices;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ScheduledRig;
using Rig = ScheduledRig;

// ScheduledSends follows the profile: the hash of this device's credential to its server, which changes when the
// device joins its server again. Through the interface the window uses, over the shared rig; the profile is switched
// by changing the rig's credential. Nothing here reaches a service or an account.
internal static class ScheduledProfileChecks
{
    private const string ChatA = "messenger:scheduled-profile-a", ChatB = "messenger:scheduled-profile-b";
    private const string KeyB = "synthetic-scheduled-token-b", KeyC = "synthetic-scheduled-token-c";
    private const string SignInSentence = "Sign in to a service before scheduling a message.";

    public static async Task RunAsync()
    {
        await CommandUnderEndedEpochAsync();
        await NoProfileDrawsNothingAsync();
        await AThenNoneThenBAsync();
        await PcListFollowsAsync();
        await ChangeBetweenReadsAsync();
        await UnreadablePcListWaitsAsync();
        await ChangeAsReloadEndsAsync(stop: false);
        await ChangeAsReloadEndsAsync(stop: true);
        await FailedPcLoadAsync();
        await UnannouncedChangeAsync();
        await ScheduleAcrossChangeAsync();
        await PassAcrossChangeAsync();
        await MoveAcrossChangeAsync();
        await PcScheduleAcrossChangeAsync();
    }

    // A row command under A's epoch, asked once B's is current, finds nothing: not B's row of the same id, and nothing
    // is asked of the server. And a client of a server is never made without the store its profile comes from.
    private static async Task CommandUnderEndedEpochAsync()
    {
        var clock = new ManualClock(Start);
        string? key = "synthetic-scheduled-token";
        var link = new FakeLink(clock, () => NotificationIdentity.ProfileOf(key));
        link.SetQuietly(Custody.Server);
        var epochs = new ProfileEpochs(_ => Task.FromResult(NotificationIdentity.ProfileOf(key)), (_, _) => { });
        using var hosted = new HostedScheduledSends(link, epochs, work => _ = work(), clock);
        var a = await epochs.FollowAsync();
        key = KeyB;
        var same = new ScheduledSend(ScheduledIds.Of("op-profile-same"), ChatB, "synthetic b words", Start.AddHours(1), Start);
        link.Put(same);
        link.Publish();
        await hosted.RefreshAsync();
        Check(!a.IsCurrent && hosted.Find(same.Id) is not null);
        Check(!await hosted.SendNowAsync(a, same.Id) && await hosted.TakeForEditAsync(a, same.Id) is null && !await hosted.CancelAsync(a, same.Id));
        Check(!link.Calls.Any(), string.Join(",", link.Calls));
        var refused = false;
        try { using var _ = new ScheduledSends(new Outbox(new FakeSender(), []), new FakeSender(), hostLink: link); }
        catch (ArgumentNullException) { refused = true; }
        Check(refused, "a client of a server was made with no profile to follow");
        Console.WriteLine("PASS Scheduled sends (profile): a row command under an epoch that ended finds nothing and asks the server nothing, even for the new profile's row of the same id");
    }

    // B's PC list cannot be read: B's stand-ins are read and drawn all the same, A's PC rows stay hidden, and the load
    // is tried again at the next read of the profile.
    private static async Task FailedPcLoadAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        var link = rig.Link!;
        var keyA = rig.Tokens.Key;
        var now = rig.Clock.GetUtcNow();
        var rowA = new ScheduledSend("local:scheduled:profile-a", ChatA, "synthetic a local words", now.AddHours(1), now.AddHours(-1));
        var rowB = new ScheduledSend("local:scheduled:profile-b", ChatB, "synthetic b local words", now.AddHours(2), now.AddHours(-1));
        await SeedAsync(rig, rowA);
        rig.Tokens.Key = KeyB;
        await SeedAsync(rig, rowB);
        var standB = new StandInRecord(new ScheduledSend(ScheduledIds.Of("op-profile-b"), ChatB, "synthetic b stand-in words", now.AddHours(5), now.AddHours(-1)), "op-profile-b");
        await link.KeepStandInAsync(await rig.State.ProfileAsync(), standB);
        rig.Tokens.Key = keyA;
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Single().Id == rowA.Id);
        rig.Store.ReadGate = Task.FromException(new IOException("synthetic read failure"));
        rig.Tokens.Key = KeyB;
        link.RaiseRowsChanged();
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Single().Id == standB.Item.Id, string.Join(",", rig.Scheduled.All.Select(item => item.Id)));
        rig.Store.ReadGate = null;
        Check(!await rig.Scheduled.CancelAsync(rowA.Id));
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Select(item => item.Id).Order(StringComparer.Ordinal).SequenceEqual([standB.Item.Id, rowB.Id]) && rig.Scheduled.Find(rowB.Id) is { Reason: ScheduledSendReason.Moved },
            string.Join(",", rig.Scheduled.All.Select(item => item.Id)));
        Console.WriteLine("PASS Scheduled sends (profile): when the new profile's PC list cannot be read, its stand-ins are still read and drawn, the earlier list stays hidden, and the load is tried again");
    }

    // The credential changes with nothing to announce it while a read of the replica is held: the read's answer, the
    // earlier profile's, is not drawn. And the earlier profile's bridged answer ends its five seconds without redrawing
    // its conversation.
    private static async Task UnannouncedChangeAsync()
    {
        {
            using var rig = Rig.Linked(Custody.Server, autoPublish: false);
            var link = rig.Link!;
            var now = rig.Clock.GetUtcNow();
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            var read = link.HoldNext(Verb.Read);
            link.Put(new ScheduledSend(ScheduledIds.Of("op-profile-a-other"), ChatA, "synthetic a other device words", now.AddHours(1), now));
            link.Publish();
            await read.Reached;
            rig.Tokens.Key = KeyB;
            var mark = rig.ChangeCount;
            read.Release();
            await rig.SettleAsync();
            Check(rig.Scheduled.All.Count == 0 && !rig.ChangesSince(mark).Contains(ChatA), string.Join(",", rig.ChangesSince(mark)));
        }
        {
            using var rig = Rig.Linked(Custody.Server, autoPublish: false);
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            var made = await rig.Scheduled.ScheduleAsync(ChatA, "synthetic a bridged words", rig.Clock.GetUtcNow().AddHours(1));
            Check(rig.Scheduled.Find(made.Id) is not null);
            rig.Tokens.Key = KeyB;
            rig.Link!.RaiseServerChanged();
            await rig.SettleAsync();
            var mark = rig.ChangeCount;
            await rig.MoveAsync(TimeSpan.FromSeconds(5));
            Check(rig.Scheduled.All.Count == 0 && !rig.ChangesSince(mark).Contains(ChatA));
        }
        Console.WriteLine("PASS Scheduled sends (profile): a read answered for a profile that changed unannounced is not drawn, and the earlier profile's deadlines redraw nothing");
    }

    // A Schedule whose first read of the replica spans a change of profile asks nothing of the server: refused in
    // words, with nothing made.
    private static async Task ScheduleAcrossChangeAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        var link = rig.Link!;
        var read = link.HoldNext(Verb.Read);
        var start = rig.Scheduled.StartAsync();
        await read.Reached;
        var scheduling = rig.Scheduled.ScheduleAsync(ChatA, "synthetic a words", rig.Clock.GetUtcNow().AddHours(1));
        rig.Tokens.Key = KeyB;
        Check(!await rig.Scheduled.CancelAsync("host:scheduled:nothing"));
        read.Release();
        var refused = await ThrowsAsync<InvalidOperationException>(() => scheduling);
        Check(refused.Message == "Message Link isn't connected to its server yet. Try again in a moment.", refused.Message);
        await start;
        await rig.SettleAsync();
        Check(!link.Calls.Contains("create") && link.Rows.Count == 0 && rig.Scheduled.All.Count == 0);
        Console.WriteLine("PASS Scheduled sends (profile): a Schedule that spans a change of profile is refused in words and nothing is made on the server");
    }

    // A's moved send is pressed and its fence held at the disk while the profile changes to B: the fence is A's, and
    // nothing of the move is asked of the server under B. Back on A, the message is drawn as the moved send it is,
    // fenced, for the person to press again.
    private static async Task MoveAcrossChangeAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        var link = rig.Link!;
        var keyA = rig.Tokens.Key;
        var now = rig.Clock.GetUtcNow();
        var rowA = new ScheduledSend("local:scheduled:profile-a-moved", ChatA, "synthetic a moved words", now.AddHours(1), now.AddHours(-1));
        await SeedAsync(rig, rowA);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        Check(rig.Scheduled.Find(rowA.Id) is { Reason: ScheduledSendReason.Moved });
        var disk = new TaskCompletionSource();
        rig.Store.GateReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.GateOnly = "scheduled:";
        rig.Store.Gate = disk.Task;
        var moving = rig.Scheduled.SendNowAsync(rowA.Id);
        await rig.Store.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        rig.Store.Gate = null;
        rig.Tokens.Key = KeyB;
        link.RaiseServerChanged();
        disk.SetResult();
        Check(!await moving.WaitAsync(TimeSpan.FromSeconds(2)), "a moved send of A's went on under B");
        await rig.SettleAsync();
        Check(!link.Calls.Contains("create") && !link.Calls.Contains("sendNow") && link.Rows.Count == 0 && link.Fired.Count == 0, string.Join(",", link.Calls));
        rig.Tokens.Key = keyA;
        link.RaiseServerChanged();
        await rig.SettleAsync();
        Check(rig.Scheduled.Find(rowA.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved }
            && (await rig.SavedAsync()).Single() is { Reason: ScheduledSendReason.Moved, Text: "synthetic a moved words" });
        Console.WriteLine("PASS Scheduled sends (profile): a moved send whose fence spans a change of profile asks nothing of the server under the new one, and stays fenced for the earlier");
    }

    // Under the PC's custody a Schedule under A waits on its account lookup while B's list is loaded: it is refused in
    // words, and neither list keeps it.
    private static async Task PcScheduleAcrossChangeAsync()
    {
        using var rig = Rig.Linked(Custody.Pc);
        var link = rig.Link!;
        var keyA = rig.Tokens.Key;
        rig.Scope = "synthetic-scheduled-scope";
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var lookup = new TaskCompletionSource();
        rig.ScopeGate = lookup.Task;
        var scheduling = rig.Scheduled.ScheduleAsync(ChatA, "synthetic a pc words", rig.Clock.GetUtcNow().AddHours(1));
        await rig.ScopeReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        rig.ScopeGate = null;
        rig.Tokens.Key = KeyB;
        link.RaiseServerChanged();
        await rig.SettleAsync();
        lookup.SetResult();
        var refused = await ThrowsAsync<InvalidOperationException>(() => scheduling);
        Check(refused.Message == "Message Link isn't connected to its server yet. Try again in a moment.", refused.Message);
        await rig.SettleAsync();
        Check((await rig.SavedAsync()).Length == 0 && rig.Scheduled.All.Count == 0, "A's message was kept in B's list");
        rig.Tokens.Key = keyA;
        link.RaiseServerChanged();
        await rig.SettleAsync();
        Check((await rig.SavedAsync()).Length == 0 && rig.Scheduled.All.Count == 0, "a refused message was kept in A's list");
        Console.WriteLine("PASS Scheduled sends (profile): a PC Schedule whose account lookup spans a change of profile is refused in words and kept in neither list");
    }

    // Under the PC's custody, a pass saving A's due message as sending is held at the disk while the profile changes to
    // B: once the change is noticed the engine no longer holds custody of A's list, so the message is not handed to the
    // outbox. B's list is then loaded and fired as usual.
    private static async Task PassAcrossChangeAsync()
    {
        using var rig = Rig.Linked(Custody.Pc);
        var keyA = rig.Tokens.Key;
        var now = rig.Clock.GetUtcNow();
        var rowA = new ScheduledSend("local:scheduled:profile-a", ChatA, "synthetic a due words", now.AddMinutes(1), now.AddHours(-1));
        var rowB = new ScheduledSend("local:scheduled:profile-b", ChatB, "synthetic b due words", now.AddMinutes(2), now.AddHours(-1));
        await SeedAsync(rig, rowA);
        rig.Tokens.Key = KeyB;
        await SeedAsync(rig, rowB);
        rig.Tokens.Key = keyA;
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var disk = new TaskCompletionSource();
        rig.Store.GateReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.GateOnly = "scheduled:";
        rig.Store.Gate = disk.Task;
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await rig.Store.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        rig.Store.Gate = null;
        // B's list is slow to come, so the PC's list is the earlier one's while A's save finishes.
        var list = new TaskCompletionSource();
        rig.Store.ReadGate = list.Task;
        rig.Tokens.Key = KeyB;
        Check(!await rig.Scheduled.CancelAsync(rowA.Id));
        // A's save finishes and the pass goes on to ask custody, which redraws A's conversation either way (not handed
        // over, or due): waited for before B's list comes, or the engine's own swap to B's list would stop the pass
        // instead.
        var redrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scheduled.Changed += (_, chatId) => { if (chatId == ChatA) redrawn.TrySetResult(); };
        disk.SetResult();
        await redrawn.Task.WaitAsync(TimeSpan.FromSeconds(2));
        rig.Store.ReadGate = null;
        list.SetResult();
        await rig.SettleAsync();
        Check(rig.Sender.Sends == 0 && rig.Scheduled.All.Single().Id == rowB.Id);
        await rig.MoveAsync(TimeSpan.FromMinutes(1));
        Check(rig.Sender.Sends == 1 && rig.Sender.Texts.Single() == "synthetic b due words", $"sends={rig.Sender.Sends}");
        rig.Store.GateOnly = null;
        Console.WriteLine("PASS Scheduled sends (profile): a pass of the earlier profile's list held mid-save across a change of profile hands nothing to the outbox, and the new profile's list fires");
    }

    // With no profile (the credential gone), nothing of the earlier one is drawn and every command refuses.
    private static async Task NoProfileDrawsNothingAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        var link = rig.Link!;
        var now = rig.Clock.GetUtcNow();
        var local = new ScheduledSend("local:scheduled:profile-a", ChatA, "synthetic local words", now.AddHours(1), now.AddHours(-1));
        await SeedAsync(rig, local);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var kept = await rig.Scheduled.ScheduleAsync(ChatA, "synthetic kept words", now.AddHours(2));
        link.Plan(Verb.Create, Answer.LostUnreached);
        var stand = await rig.Scheduled.ScheduleAsync(ChatA, "synthetic stand-in words", now.AddHours(3));
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Count == 3);
        rig.Tokens.Key = null;
        link.RaiseRowsChanged();
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Count == 0 && rig.Scheduled.ForChat(ChatA).Count == 0 && rig.Scheduled.Find(kept.Id) is null, $"drawn={rig.Scheduled.All.Count}");
        var calls = link.Calls.Count;
        var refused = await ThrowsAsync<InvalidOperationException>(() => rig.Scheduled.ScheduleAsync(ChatA, "synthetic none words", now.AddHours(4)));
        Check(refused.Message == SignInSentence, refused.Message);
        Check(!await rig.Scheduled.CancelAsync(kept.Id) && await rig.Scheduled.TakeForEditAsync(stand.Id) is null && !await rig.Scheduled.SendNowAsync(local.Id));
        Check(await rig.Scheduled.ForgetAsync(_ => true) == 0 && link.Calls.Count == calls && link.Row(kept.Id) is not null);
        // Under the PC's custody too.
        link.Custody = Custody.Pc;
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Count == 0);
        refused = await ThrowsAsync<InvalidOperationException>(() => rig.Scheduled.ScheduleAsync(ChatA, "synthetic none words", now.AddHours(4)));
        Check(refused.Message == SignInSentence && !await rig.Scheduled.SendNowAsync(local.Id) && rig.Sender.Sends == 0, refused.Message);
        Console.WriteLine("PASS Scheduled sends (profile): with no profile nothing is drawn, a message is refused in words and Cancel, Edit, Send now and a reset do nothing");
    }

    // Profile A, then none, then B, with a create, a lost create, an edit and a read of the replica held across both
    // changes: nothing of A is drawn or kept under B, no stand-in of A's words is kept under B, A's answers redraw
    // nothing, and B's own stand-ins (kept by an earlier run under B) are read and drawn.
    private static async Task AThenNoneThenBAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        var link = rig.Link!;
        var keyA = rig.Tokens.Key;
        var now = rig.Clock.GetUtcNow();
        // An earlier run under B kept a stand-in for a create whose answer was lost.
        rig.Tokens.Key = KeyB;
        var standB = new StandInRecord(new ScheduledSend(ScheduledIds.Of("op-profile-b"), ChatB, "synthetic b stand-in words", now.AddHours(5), now.AddHours(-1)), "op-profile-b");
        await link.KeepStandInAsync(await rig.State.ProfileAsync(), standB);
        rig.Tokens.Key = keyA;
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var edited = await rig.Scheduled.ScheduleAsync(ChatA, "synthetic a edited words", now.AddHours(1));
        await rig.SettleAsync();
        Check(rig.Scheduled.Find(standB.Item.Id) is null && rig.Scheduled.Find(edited.Id) is not null);
        // Held at the server's door: a create, a create whose answer will be lost, an edit, and a read of the replica.
        var createHold = link.HoldNext(Verb.Create);
        var create = rig.Scheduled.ScheduleAsync(ChatA, "synthetic a created words", now.AddHours(2));
        await createHold.Reached;
        link.Plan(Verb.Create, Answer.LostUnreached);
        var lostHold = link.HoldNext(Verb.Create);
        var lost = rig.Scheduled.ScheduleAsync(ChatA, "synthetic a lost words", now.AddHours(3));
        await lostHold.Reached;
        var editHold = link.HoldNext(Verb.Edit);
        var edit = rig.Scheduled.TakeForEditAsync(edited.Id);
        await editHold.Reached;
        var readHold = link.HoldNext(Verb.Read);
        link.Put(new ScheduledSend(ScheduledIds.Of("op-profile-a-other"), ChatA, "synthetic a other device words", now.AddHours(4), now));
        link.Publish();
        await readHold.Reached;
        Check(rig.Scheduled.ForChat(ChatA).Count == 3, $"drawn={rig.Scheduled.ForChat(ChatA).Count}");
        // None: noticed by the next command, which refuses.
        rig.Tokens.Key = null;
        Check(!await rig.Scheduled.CancelAsync(edited.Id) && rig.Scheduled.All.Count == 0);
        // B: noticed by the next settle.
        rig.Tokens.Key = KeyB;
        link.RaiseServerChanged();
        var mark = rig.ChangeCount;
        createHold.Release(); lostHold.Release(); editHold.Release(); readHold.Release();
        var made = await create;
        var notKept = await ThrowsAsync<InvalidOperationException>(() => lost);
        Check(notKept.Message == HostedScheduledSends.StandInNotKeptSentence, notKept.Message);
        Check(await edit is { Text: "synthetic a edited words" });
        await rig.SettleAsync();
        // Under B: B's stand-in, read and drawn; nothing of A's.
        Check(rig.Scheduled.All.Single() is { Text: "synthetic b stand-in words", State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Unconfirmed } drawn
            && drawn.Id == standB.Item.Id, string.Join(",", rig.Scheduled.All.Select(item => item.Text)));
        Check(rig.Scheduled.ForChat(ChatA).Count == 0 && rig.Scheduled.Find(made.Id) is null && !rig.ChangesSince(mark).Contains(ChatA));
        Check(link.StandIns.Single().Item.Id == standB.Item.Id && link.StandIns.All(record => !record.Item.Text.StartsWith("synthetic a", StringComparison.Ordinal)));
        // A's are the server's still, filed under A: back under A, the rows are drawn again, and no stand-in of A's
        // lost words was kept under A either.
        Check(link.Row(made.Id) is { Item.Text: "synthetic a created words" } && link.Row(edited.Id) is null);
        rig.Tokens.Key = keyA;
        link.RaiseRowsChanged();
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Select(item => item.Text).Order().SequenceEqual(["synthetic a created words", "synthetic a other device words"]) && link.StandIns.Count == 0,
            string.Join(",", rig.Scheduled.All.Select(item => item.Text)));
        Check(rig.Sender.Sends == 0 && link.Fired.Count == 0);
        Console.WriteLine("PASS Scheduled sends (profile): from A to none to B with a create, an edit and a read held across, nothing of A is drawn or kept under B, and B's stand-ins are read and drawn");
    }

    // The PC's list follows the profile: A's rows are no longer drawn, as moved sends or as they are, once B's list is
    // loaded, which is drawn instead.
    private static async Task PcListFollowsAsync()
    {
        foreach (var custody in new[] { Custody.Server, Custody.Pc })
        {
            using var rig = Rig.Linked(custody);
            var keyA = rig.Tokens.Key;
            var now = rig.Clock.GetUtcNow();
            var rowA = new ScheduledSend("local:scheduled:profile-a", ChatA, "synthetic a local words", now.AddHours(1), now.AddHours(-1));
            var rowB = new ScheduledSend("local:scheduled:profile-b", ChatB, "synthetic b local words", now.AddHours(2), now.AddHours(-1));
            await SeedAsync(rig, rowA);
            rig.Tokens.Key = KeyB;
            await SeedAsync(rig, rowB);
            rig.Tokens.Key = keyA;
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            var moved = custody == Custody.Server;
            Check(rig.Scheduled.All.Single() is { Id: "local:scheduled:profile-a" } a && a.Reason == (moved ? ScheduledSendReason.Moved : ScheduledSendReason.None));
            var mark = rig.ChangeCount;
            // The disk is slow to give B's list: until it has, A's is neither drawn nor commanded.
            var disk = new TaskCompletionSource();
            // A listener told of the change and waiting on Idle then waits for the load.
            Task? idle = null;
            rig.Scheduled.Changed += (_, chatId) => { if (chatId == "") idle ??= rig.Scheduled.Idle; };
            rig.Store.ReadGate = disk.Task;
            rig.Tokens.Key = KeyB;
            Check(!await rig.Scheduled.CancelAsync(rowA.Id) && rig.Scheduled.All.Count == 0, string.Join(",", rig.Scheduled.All.Select(item => item.Id)));
            Check(idle is { IsCompleted: false });
            rig.Store.ReadGate = null;
            disk.SetResult();
            await rig.SettleAsync();
            await idle!.WaitAsync(TimeSpan.FromSeconds(2));
            Check(rig.Scheduled.All.Single() is { Id: "local:scheduled:profile-b" } b && b.Reason == (moved ? ScheduledSendReason.Moved : ScheduledSendReason.None),
                string.Join(",", rig.Scheduled.All.Select(item => item.Id)));
            Check(rig.Scheduled.Find(rowA.Id) is null && !await rig.Scheduled.CancelAsync(rowA.Id) && rig.ChangesSince(mark).Contains(""));
            // B's own is B's to command.
            if (!moved) Check(await rig.Scheduled.CancelAsync(rowB.Id) && rig.Scheduled.All.Count == 0 && (await rig.SavedAsync()).Length == 0);
            rig.Tokens.Key = keyA;
            Check((await rig.SavedAsync()).Single() == rowA);
        }
        Console.WriteLine("PASS Scheduled sends (profile): the PC's list follows the profile, under the server's custody (moved sends) and the PC's: the earlier profile's rows go, the new one's are drawn");
    }

    // The credential changes right after start's read of the profile, before the PC's list is loaded: the newer
    // profile's rows are never drawn as the earlier one's list, before the change is noticed. They are drawn once they
    // are labeled with it.
    private static async Task ChangeBetweenReadsAsync()
    {
        foreach (var custody in new[] { Custody.Server, Custody.Pc })
        {
            using var rig = Rig.Linked(custody);
            var keyA = rig.Tokens.Key;
            var now = rig.Clock.GetUtcNow();
            var rowA = new ScheduledSend("local:scheduled:profile-a", ChatA, "synthetic a local words", now.AddHours(1), now.AddHours(-1));
            var rowB = new ScheduledSend("local:scheduled:profile-b", ChatB, "synthetic b local words", now.AddHours(2), now.AddHours(-1));
            await SeedAsync(rig, rowA);
            rig.Tokens.Key = KeyB;
            await SeedAsync(rig, rowB);
            rig.Tokens.Key = keyA;
            var early = false;
            rig.Scheduled.Changed += (_, _) =>
            {
                if (rig.Scheduled.Find(rowB.Id) is not null && rig.Logged("scheduled-send profile changed") == 0) early = true;
            };
            rig.Tokens.Taken = () => { rig.Tokens.Taken = null; rig.Tokens.Key = KeyB; };
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            Check(!early, $"the new profile's rows were drawn under the earlier one ({custody})");
            Check(rig.Scheduled.All.SingleOrDefault()?.Id == rowB.Id, string.Join(",", rig.Scheduled.All.Select(item => item.Id)));
        }
        Console.WriteLine("PASS Scheduled sends (profile): a credential changed between start's read of the profile and the PC's load never draws the new list as the earlier one's");
    }

    // Under the PC's custody with a list that can't be read: the engine's own reads of the profile start no load of
    // their own, so the failed loads don't start one another without end; the engine's passes and the next read from
    // outside try again.
    private static async Task UnreadablePcListWaitsAsync()
    {
        using var rig = Rig.Linked(Custody.Pc);
        rig.Store.ReadGate = Task.FromException(new IOException("synthetic read failure"));
        try { await rig.Scheduled.StartAsync(); } catch (IOException) { }
        await rig.SettleAsync();
        var failed = rig.Logged("scheduled-send work failed");
        await Task.Delay(200);
        Check(rig.Logged("scheduled-send work failed") == failed, $"the failed loads went on starting one another ({failed} then {rig.Logged("scheduled-send work failed")})");
        rig.Store.ReadGate = null;
        await rig.Scheduled.ScheduleAsync(ChatA, "synthetic a words", rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Count == 1, string.Join(",", rig.Scheduled.All.Select(item => item.Id)));
        Console.WriteLine("PASS Scheduled sends (profile): a PC list that can't be read is tried again by the next read, not by loads that start one another");
    }

    // A change of profile read just after the PC's list was marked current for the one before it, while that load is
    // still finishing: here from a listener told the list is drawn. The newer profile's list is loaded and drawn
    // without any further read of the profile. Stopped first (Quit), nothing more is read of the server.
    private static async Task ChangeAsReloadEndsAsync(bool stop)
    {
        using var rig = Rig.Linked(Custody.Server, autoPublish: false);
        var keyA = rig.Tokens.Key;
        var now = rig.Clock.GetUtcNow();
        var rowA = new ScheduledSend("local:scheduled:profile-a", ChatA, "synthetic a local words", now.AddHours(1), now.AddHours(-1));
        var rowB = new ScheduledSend("local:scheduled:profile-b", ChatB, "synthetic b local words", now.AddHours(2), now.AddHours(-1));
        var rowC = new ScheduledSend("local:scheduled:profile-c", ChatB, "synthetic c local words", now.AddHours(3), now.AddHours(-1));
        await SeedAsync(rig, rowA);
        rig.Tokens.Key = KeyB;
        await SeedAsync(rig, rowB);
        rig.Tokens.Key = KeyC;
        await SeedAsync(rig, rowC);
        rig.Tokens.Key = keyA;
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Single().Id == rowA.Id);
        // Set once the listener has done its part: Stop ends Idle at once, so a settle can return while the listener is
        // still running.
        var told = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Hold? serverRead = null;
        rig.Scheduled.Changed += (_, _) =>
        {
            if (told.Task.IsCompleted || rig.Scheduled.Find(rowB.Id) is null) return;
            rig.Tokens.Key = KeyC;
            if (stop) { rig.Scheduled.Stop(); serverRead = rig.Link!.HoldNext(Verb.Read); }
            told.TrySetResult(rig.Scheduled.CancelAsync("local:scheduled:none"));
        };
        rig.Tokens.Key = KeyB;
        Check(!await rig.Scheduled.CancelAsync(rowA.Id));
        await rig.SettleAsync();
        var read = await told.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!await read);
        if (stop)
        {
            // Without the guard the reload C's read starts reaches the server within moments; nothing else reads it
            // here.
            var reached = await Task.WhenAny(serverRead!.Reached, Task.Delay(300)) == serverRead.Reached;
            serverRead.Release();
            Check(!reached, "the server's rows were read again after Stop");
            return;
        }
        await rig.SettleAsync();
        Check(rig.Scheduled.All.SingleOrDefault()?.Id == rowC.Id, string.Join(",", rig.Scheduled.All.Select(item => item.Id)));
        Console.WriteLine("PASS Scheduled sends (profile): a change of profile read as the PC's list is marked current for the one before is loaded and drawn without another read");
    }

    // Rows this PC kept under the profile there is now, as an earlier run saved them.
    private static async Task SeedAsync(Rig rig, params ScheduledSend[] items) =>
        await rig.State.WriteAsync((await rig.State.ProfileAsync())!, "scheduled", "all", items);

    private static async Task<TException> ThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try { await action(); }
        catch (TException expected) { return expected; }
        catch (Exception other) { throw new Exception($"Expected {typeof(TException).Name} but got {other.GetType().Name}: {other.Message}"); }
        throw new Exception($"Expected {typeof(TException).Name} but nothing was thrown");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ScheduledProfileChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
