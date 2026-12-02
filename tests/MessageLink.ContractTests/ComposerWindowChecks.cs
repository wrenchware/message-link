using System.Runtime.CompilerServices;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using static ScheduledRig;
using Rig = ScheduledRig;

// A conversation's two composers: one in a window of its own, and the main window's, which still shows the
// conversation's history. What one of them starts and the other finishes, or what finishes after one has let the
// conversation go, played through the composers and the schedule the windows use, over the scheduled rig.
internal static class ComposerWindowChecks
{
    private const string Chat = "messenger:composer-window", Other = "messenger:composer-window-other";
    private const string Words = "synthetic window words";

    public static async Task RunAsync()
    {
        await OneEditOfARowAsync();
        await NoFilesSentWhileLettingGoAsync();
        await UncertainEditWarnsWhereTheWordsLandAsync();
        await MergedHandOffLetsTheOpenOneGoFirstAsync();
        await EditReturningWhileTheWindowClosesAsync();
        await EditWithFilesReadsThemInsideTheEditAsync();
        await WarningOutlastsTheSendCheckAsync();
    }

    // A merged conversation's window lets each member go in turn. With the open member (B) after another (A), the
    // composer would stay ready for B while A's draft is saved, and a photo sent to B then would be kept from the
    // hand-off. The open one goes first, so files stop before any wait.
    private static async Task MergedHandOffLetsTheOpenOneGoFirstAsync()
    {
        using var rig = await Rig.CreateAsync();
        using var composer = Composer(rig, new ComposerDrafts());
        await composer.SelectAsync(Other);
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.GateOnly = "draft:";
        rig.Store.GateReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.Gate = save.Task;
        // The other member's words are being saved (put back by a send that did not go), so its turn waits.
        composer.RestoreSubmittedText(Chat, "member words");
        await rig.Store.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var letting = composer.ReleaseAsync([Chat, Other]);
        Check(!composer.CanSendFiles, "files could be sent to the open member while another member's draft was saved");
        rig.Store.Gate = null;
        save.SetResult();
        Check(await letting && !composer.CanSendFiles && !composer.HasConversation, "the merged conversation was not let go");
        Console.WriteLine("PASS Composer windows: a merged conversation's window lets its open member go first, so no file is sent while the others are saved");
    }

    // An uncertain Edit returns while its window saves the draft to close. Put into the closing window's box, the words
    // would be emptied by the release after it saved what the box held before, and lost with their warning. From the
    // start of the release the words are the drafts', so they and the warning reach the main window.
    private static async Task EditReturningWhileTheWindowClosesAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        var popout = Composer(rig, drafts);
        await main.SelectAsync(Other);
        await popout.SelectAsync(Chat);
        popout.Text = "typed here";
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.GateOnly = "draft:";
        rig.Store.GateReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.Gate = save.Task;
        var letting = popout.ReleaseAsync(Chat);
        await rig.Store.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        link.Plan(Verb.Edit, Answer.LostUnreached);
        Check(await popout.EditScheduledAsync(item.Id) == 0, "the uncertain Edit gave no words back");
        rig.Store.Gate = null;
        save.SetResult();
        Check(await letting, "the window could not let the conversation go");
        popout.Dispose();
        await main.SelectAsync(Chat);
        Check(main.Text == "typed here" + Environment.NewLine + Words, $"the words that came back while the window closed were lost: '{main.Text}'");
        Check(main.Status == HostedScheduledSends.EditUnresolvedSentence, $"the warning was lost: {main.Status}");
        Console.WriteLine("PASS Composer windows: words and warning an Edit brings back while its window saves the draft to close reach the main window");
    }

    // Edit of a row with files: the window reads them before the take. Read outside the one Edit of the row, a second
    // Edit could read meanwhile, and after the first comes back uncertain (the stand-in still there) take it again and
    // bring the words back a second time. The read is inside the Edit: a second Edit asks nothing.
    private static async Task EditWithFilesReadsThemInsideTheEditAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        link.Plan(Verb.Create, Answer.LostUnreached);
        var stand = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        using var popout = Composer(rig, drafts);
        await main.SelectAsync(Other);
        await popout.SelectAsync(Chat);
        link.Plan(Verb.Discard, Answer.LostUnreached, Answer.LostUnreached);
        var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = main.EditScheduledAsync(stand.Id, () => { read.TrySetResult(); return reading.Task; });
        await read.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var asked = false;
        var fast = await popout.EditScheduledAsync(stand.Id, () => { asked = true; return Task.FromResult(true); });
        Check(fast is null && !asked, "a second Edit was asked while the first read its files");
        reading.SetResult(true);
        Check(await slow == 0, "the first Edit gave no words back");
        Check(popout.Text == Words, $"the words came back other than once: '{popout.Text}'");
        Console.WriteLine("PASS Composer windows: Edit reads a row's files inside the one Edit of the row, so another Edit meanwhile asks nothing");
    }

    // The warning reaches the main window's composer while its send check for the conversation is under way, whose hint
    // would replace it at once. It is said once the check ends.
    private static async Task WarningOutlastsTheSendCheckAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        var popout = Composer(rig, drafts);
        await main.SelectAsync(Other);
        await popout.SelectAsync(Chat);
        link.Plan(Verb.Edit, Answer.LostUnreached);
        var edit = link.HoldNext(Verb.Edit);
        var editing = popout.EditScheduledAsync(item.Id);
        await edit.Reached.WaitAsync(TimeSpan.FromSeconds(2));
        Check(await popout.ReleaseAsync(Chat), "the window could not let the conversation go");
        popout.Dispose();
        var check = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sender.PermissionGate = check.Task;
        var opening = main.SelectAsync(Chat);
        await rig.Sender.PermissionReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        edit.Release();
        Check(await editing == 0, "the uncertain Edit gave no words back");
        rig.Sender.PermissionGate = null;
        check.SetResult();
        await opening;
        Check(main.Text == Words && main.Status == HostedScheduledSends.EditUnresolvedSentence, $"the send check's hint replaced the warning: {main.Status}");
        Console.WriteLine("PASS Composer windows: an uncertain Edit's warning that arrives during the send check is said when the check ends");
    }

    private static ComposerViewModel Composer(Rig rig, ComposerDrafts drafts) =>
        new(rig.Sender, rig.Outbox, rig.Sender, rig.State, rig.Interrupted, drafts, rig.Scheduled) { IsLive = true };

    // Edit pressed on one scheduled row in the conversation's own window and in the main window before either returns.
    // A stand-in's discard is one journaled operation, so both would get its success and the words would come back
    // twice (into the one box holding the conversation). One Edit of a row at a time, whichever window asks.
    private static async Task OneEditOfARowAsync()
    {
        using var rig = Rig.Linked(Custody.Server);
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        link.Plan(Verb.Create, Answer.LostUnreached);
        var stand = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        using var popout = Composer(rig, drafts);
        await main.SelectAsync(Other);
        await popout.SelectAsync(Chat);
        var discard = link.HoldNext(Verb.Discard);
        var first = popout.EditScheduledAsync(stand.Id);
        await discard.Reached.WaitAsync(TimeSpan.FromSeconds(2));
        var second = main.EditScheduledAsync(stand.Id);
        discard.Release();
        var answers = await Task.WhenAll(first, second);
        Check(answers.Count(answer => answer is not null) == 1, $"both Edits took the row back ({string.Join(",", answers.Select(answer => answer?.ToString() ?? "null"))})");
        Check(popout.Text == Words && main.Text == "", "the words came back other than once, in the box holding the conversation");
        Check(rig.Scheduled.Find(stand.Id) is null && link.Calls.Count(call => call == "discard-edit") == 1, $"calls: {string.Join(",", link.Calls)}");
        Console.WriteLine("PASS Composer windows: Edit pressed on one scheduled row in both windows before either returns brings the words back once");
    }

    // A conversation's own window closes. It saves the draft before it hands the staged photos back to the main window,
    // and a send started by Send pressed with a photo in that wait would keep the photo with the window, which closes
    // anyway, and a send refused before it went would leave the photo in a closed composer. Files go only from a
    // composer that holds its conversation, as words do: not while it lets the conversation go, nor after; again once a
    // draft that could not be saved keeps it.
    private static async Task NoFilesSentWhileLettingGoAsync()
    {
        using var rig = await Rig.CreateAsync();
        using var composer = Composer(rig, new ComposerDrafts());
        await composer.SelectAsync(Chat);
        composer.Text = "caption";
        Check(composer.CanSendFiles, "files could not be sent from an open conversation");
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.GateOnly = "draft:";
        rig.Store.GateReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.Gate = save.Task;
        var letting = composer.ReleaseAsync(Chat);
        await rig.Store.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!composer.CanSendFiles, "files could be sent while the window saved its draft to close");
        rig.Store.FailOnce = true;
        save.SetResult();
        Check(!await letting && composer.CanSendFiles, "a window whose draft could not be saved stays open, and could not send its files");
        rig.Store.Gate = null;
        Check(await composer.ReleaseAsync(Chat) && !composer.CanSendFiles, "files could be sent after the window let the conversation go");
        Console.WriteLine("PASS Composer windows: no photo or file is sent from a window while it lets its conversation go, or after; a window kept open by its draft sends again");
    }

    // An Edit whose outcome could not be told hands the words back as a copy, with the warning that the original may
    // still send. When its window closes before it returns, the words go to the main window's composer through the
    // shared drafts, and the warning must not go to nobody. The warning goes where the words go: to the composer
    // holding the conversation when the Edit returns, or to the one that opens it next.
    private static async Task UncertainEditWarnsWhereTheWordsLandAsync()
    {
        foreach (var openedFirst in new[] { true, false })
        {
            using var rig = Rig.Linked(Custody.Server);
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            var link = rig.Link!;
            var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
            await rig.SettleAsync();
            var drafts = new ComposerDrafts();
            using var main = Composer(rig, drafts);
            var popout = Composer(rig, drafts);
            await main.SelectAsync(Other);
            await popout.SelectAsync(Chat);
            link.Plan(Verb.Edit, Answer.LostUnreached);
            var edit = link.HoldNext(Verb.Edit);
            var editing = popout.EditScheduledAsync(item.Id);
            await edit.Reached.WaitAsync(TimeSpan.FromSeconds(2));
            // The window closes as ConversationWindow does: its composer lets the conversation go and is disposed. The
            // main window writes it again, before or after the Edit returns.
            Check(await popout.ReleaseAsync(Chat), "the window could not let the conversation go");
            popout.Dispose();
            if (openedFirst) await main.SelectAsync(Chat);
            edit.Release();
            Check(await editing == 0, "the uncertain Edit gave no words back");
            if (!openedFirst) await main.SelectAsync(Chat);
            Check(main.Text == Words, $"the words did not reach the main window (opened first: {openedFirst})");
            Check(main.Status == HostedScheduledSends.EditUnresolvedSentence, $"the main window did not say the original may still send (opened first: {openedFirst}): {main.Status}");
            // Said once: the conversation opened again later is an ordinary one.
            await main.SelectAsync(Other);
            await main.SelectAsync(Chat);
            Check(main.Status != HostedScheduledSends.EditUnresolvedSentence, "the warning came back with every opening");
        }
        Console.WriteLine("PASS Composer windows: an uncertain Edit's warning goes with its words to the composer holding the conversation, after its own window closed");
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Composer window assertion failed at ComposerWindowChecks.cs:{line} {what}");
    }
}
