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
        await UnannouncedChangeAsync();
        await ScheduleAcrossChangeAsync();
    }

    // A row command under A's epoch, asked once B's is current, finds nothing: not B's row of the same id, and nothing
    // is asked of the server. And a client of a server is never made without the store its profile comes from.
    private static async Task CommandUnderEndedEpochAsync()
    {
        var clock = new ManualClock(Start);
        string? key = "synthetic-scheduled-token";
        var link = new FakeLink(clock, () => NotificationIdentity.ProfileOf(key));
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

    // The credential changes with nothing to announce it while a read of the replica is held: the read's answer, the
    // earlier profile's, is not drawn. And the earlier profile's bridged answer ends its five seconds without redrawing
    // its conversation.
    private static async Task UnannouncedChangeAsync()
    {
        {
            using var rig = Rig.Linked(autoPublish: false);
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
            using var rig = Rig.Linked(autoPublish: false);
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            var made = await rig.Scheduled.ScheduleAsync(ChatA, "synthetic a bridged words", rig.Clock.GetUtcNow().AddHours(1));
            Check(rig.Scheduled.Find(made.Id) is not null);
            rig.Tokens.Key = KeyB;
            rig.Link!.RaiseRowsChanged();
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
        using var rig = Rig.Linked();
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

    // With no profile (the credential gone), nothing of the earlier one is drawn and every command refuses.
    private static async Task NoProfileDrawsNothingAsync()
    {
        using var rig = Rig.Linked();
        var link = rig.Link!;
        var now = rig.Clock.GetUtcNow();
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var kept = await rig.Scheduled.ScheduleAsync(ChatA, "synthetic kept words", now.AddHours(2));
        link.Plan(Verb.Create, Answer.LostUnreached);
        var stand = await rig.Scheduled.ScheduleAsync(ChatA, "synthetic stand-in words", now.AddHours(3));
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Count == 2);
        rig.Tokens.Key = null;
        link.RaiseRowsChanged();
        await rig.SettleAsync();
        Check(rig.Scheduled.All.Count == 0 && rig.Scheduled.ForChat(ChatA).Count == 0 && rig.Scheduled.Find(kept.Id) is null, $"drawn={rig.Scheduled.All.Count}");
        var calls = link.Calls.Count;
        var refused = await ThrowsAsync<InvalidOperationException>(() => rig.Scheduled.ScheduleAsync(ChatA, "synthetic none words", now.AddHours(4)));
        Check(refused.Message == SignInSentence, refused.Message);
        Check(!await rig.Scheduled.CancelAsync(kept.Id) && await rig.Scheduled.TakeForEditAsync(stand.Id) is null && !await rig.Scheduled.SendNowAsync(kept.Id));
        Check(await rig.Scheduled.ForgetAsync(_ => true) == 0 && link.Calls.Count == calls && link.Row(kept.Id) is not null);
        Console.WriteLine("PASS Scheduled sends (profile): with no profile nothing is drawn, a message is refused in words and Cancel, Edit, Send now and a reset do nothing");
    }

    // Profile A, then none, then B, with a create, a lost create, an edit and a read of the replica held across both
    // changes: nothing of A is drawn or kept under B, no stand-in of A's words is kept under B, A's answers redraw
    // nothing, and B's own stand-ins (kept by an earlier run under B) are read and drawn.
    private static async Task AThenNoneThenBAsync()
    {
        using var rig = Rig.Linked();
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
        link.RaiseRowsChanged();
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
