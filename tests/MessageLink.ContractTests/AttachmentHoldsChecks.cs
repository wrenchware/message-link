using System.Runtime.CompilerServices;
using MessageLink.Presentation.Services;

// A composer's attachment holds and which composer holds a conversation: the window's AttachmentTransfers runs on
// these, and the WinUI app cannot be built here, so the races are played through the module the window asks.
internal static class AttachmentHoldsChecks
{
    public static async Task RunAsync()
    {
        PasteDuringSend();
        HoldsKeepTheDraft();
        TakeBackAfterClose();
        await DropHeldUntilStaged();
        await DropEndsReleaseTheHold();
        await PasteHeldUntilStaged();
        await PasteEndsReleaseTheHold();
    }

    // A paste begins, a send begins while the paste waits for the clipboard, and the paste ends first. The send still
    // holds its conversation, so pop-out and MoveDraft still keep its draft here; the composer is busy until the last
    // operation ends, and an end said twice ends nothing more.
    private static void PasteDuringSend()
    {
        var holds = new AttachmentHolds();
        var changes = 0;
        holds.Changed += (_, _) => changes++;
        var paste = holds.Begin();
        var send = holds.Begin(AttachmentWork.Sending, "messenger:alex");
        paste.Dispose();
        Check(holds.IsBusy && holds.IsHolding("messenger:alex") && holds.IsSendingTo("messenger:alex"), "the paste ending ended the send's hold");
        paste.Dispose();
        Check(holds.IsBusy && holds.IsHolding("messenger:alex"), "a second end of the paste ended the send's hold");
        send.Dispose();
        Check(!holds.IsBusy && !holds.IsHolding("messenger:alex") && !holds.IsSendingTo("messenger:alex") && changes == 4, $"the holds did not all end ({changes} changes)");
        Console.WriteLine("PASS A paste that ends during a send never ends the send's hold: each attachment operation holds until its own end");
    }

    // Send and Send later hold their own conversation's draft (pop-out and leaving read IsHolding); preparing a file
    // holds none, and another conversation is free.
    private static void HoldsKeepTheDraft()
    {
        var holds = new AttachmentHolds();
        using (holds.Begin(AttachmentWork.Scheduling, "hermes:research"))
        using (holds.Begin())
        {
            Check(holds.IsHolding("hermes:research") && !holds.IsSendingTo("hermes:research") && !holds.IsHolding("messenger:alex"), "Send later's hold");
        }
        using (holds.Begin(AttachmentWork.Sending, "messenger:alex")) Check(holds.IsHolding("messenger:alex") && holds.IsSendingTo("messenger:alex"), "a send's hold");
        using (holds.Begin()) Check(holds.IsBusy && !holds.IsHolding("messenger:alex"), "preparing a file held a conversation");
        Check(!holds.IsBusy && !holds.IsSendingTo(null), "holds left over");
        var refused = false;
        try { holds.Begin(AttachmentWork.Sending); }
        catch (ArgumentException) { refused = true; }
        Check(refused && !holds.IsBusy, "a send held no conversation");
        Console.WriteLine("PASS Send and Send later hold their conversation's draft to their composer; preparing a file holds only the composer");
    }

    // Edit on a scheduled message in a conversation's own window reads its files, then waits for the server; the window
    // closes meanwhile and hands the conversation back to the main window. The files the server no longer keeps join
    // the main window's composer, not the closed one's; and after the conversation opens in a new window, they go
    // there, from whichever composer asks.
    private static void TakeBackAfterClose()
    {
        var main = new ComposerHandoffs<string>("main");
        var popout = new ComposerHandoffs<string>("popout");
        const string Chat = "messenger:alex", Other = "instagram:sam";
        Check(main.Holder(Chat) == "main", "a conversation not handed on");
        main.HandTo(Chat, popout);
        Check(main.Holder(Chat) == "popout" && popout.Holder(Chat) == "popout" && main.Holder(Other) == "main", "the window of its own");
        popout.HandTo(Chat, main);
        Check(popout.Holder(Chat) == "main" && main.Holder(Chat) == "main", "the closed window kept the conversation");
        var again = new ComposerHandoffs<string>("popout-again");
        main.HandTo(Chat, again);
        Check(popout.Holder(Chat) == "popout-again" && main.Holder(Chat) == "popout-again" && again.Holder(Chat) == "popout-again" && popout.Holder(Other) == "popout",
            "a conversation opened again in a new window");
        again.HandTo(Chat, main);
        Check(new[] { main, popout, again }.All(composer => composer.Holder(Chat) == "main"), "every composer finds the main window again");
        main.HandTo(Chat, main);
        Check(main.Holder(Chat) == "main", "a hand-off to itself");
        Console.WriteLine("PASS Files an Edit takes back after its window closed join the composer holding the conversation now, never the closed one");
    }

    // A drop holds its composer from the drop until its files are staged. A conversation window refuses to close while
    // its composer is busy (ConversationWindow.CloseAsync), so a close asked while what was dropped is still being read
    // is refused, and the files reach the composer of the window still showing them rather than one closed meanwhile.
    private static async Task DropHeldUntilStaged()
    {
        var holds = new AttachmentHolds();
        var reading = new TaskCompletionSource<IReadOnlyList<string?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staging = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staged = new List<string>();
        var drop = AttachmentDrop.StageAsync(() => holds.Begin(), () => reading.Task, () => true, async files =>
        {
            staging.SetResult(files);
            await preparing.Task;
            staged.AddRange(files);
        });
        Check(holds.IsBusy, "the composer was free while the drop was read, so its window could close");
        reading.SetResult(["first.jpg", "second.jpg"]);
        await staging.Task;
        Check(holds.IsBusy, "the composer was free while the dropped files were prepared, so its window could close");
        preparing.SetResult();
        var said = await drop;
        Check(said is null && staged.SequenceEqual(["first.jpg", "second.jpg"]) && !holds.IsBusy, $"the drop did not stage and end ({said})");
        Console.WriteLine("PASS A drop holds its composer from the drop until its files are staged, so its window cannot close while they are read");
    }

    // However a drop ends, its hold ends with it: the read fails, a folder or nothing was dropped, the conversation
    // left meanwhile, staging fails or refuses.
    private static async Task DropEndsReleaseTheHold()
    {
        static async Task Ends(string what, Func<Task<IReadOnlyList<string?>>> read, string? expected, bool shown = true,
            Func<IReadOnlyList<string>, Task>? stage = null, bool stages = false)
        {
            var holds = new AttachmentHolds();
            var staged = false;
            var said = await AttachmentDrop.StageAsync(() => holds.Begin(), read, () => shown, files => { staged = true; return stage?.Invoke(files) ?? Task.CompletedTask; });
            Check(said == expected && staged == stages && !holds.IsBusy, $"{what}: said {said ?? "nothing"}, staged {staged}, busy {holds.IsBusy}");
        }
        static Task<IReadOnlyList<string?>> Dropped(params string?[] items) => Task.FromResult<IReadOnlyList<string?>>(items);
        await Ends("the read failed", () => Task.FromException<IReadOnlyList<string?>>(new IOException()), AttachmentDrop.Unreadable);
        await Ends("the read threw before it began", () => throw new InvalidOperationException(), AttachmentDrop.Unreadable);
        await Ends("a folder", () => Dropped("photo.jpg", null), AttachmentDrop.NotFiles);
        await Ends("nothing", () => Dropped(), AttachmentDrop.NotFiles);
        await Ends("the conversation left", () => Dropped("photo.jpg"), null, shown: false);
        await Ends("staging failed", () => Dropped("photo.jpg"), AttachmentDrop.Unprepared, stage: _ => throw new IOException(), stages: true);
        // Too many files, or past a size limit: staging says its own refusal and returns.
        await Ends("staging refused", () => Dropped("photo.jpg"), null, stages: true);
        Console.WriteLine("PASS A drop's hold ends however the drop ends: a failed read, a folder, a conversation left, a failed or refused staging");
    }

    // A paste holds its composer from the paste until what it copied is staged, as a drop does: a close asked while the
    // copied files are still being read is refused (ConversationWindow.CloseAsync), and a drop asked meanwhile finds
    // the composer busy.
    private static async Task PasteHeldUntilStaged()
    {
        var holds = new AttachmentHolds();
        var reading = new TaskCompletionSource<IReadOnlyList<string?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staged = new List<string>();
        var paste = AttachmentPaste.StageAsync(() => holds.Begin(), () => reading.Task, file => file.EndsWith(".gif"), async files =>
        {
            staging.SetResult();
            await preparing.Task;
            staged.AddRange(files);
        }, () => throw new InvalidOperationException("several copied files are staged as files"));
        Check(holds.IsBusy, "the composer was free while the copied files were read, so its window could close");
        reading.SetResult(["first.jpg", "second.jpg"]);
        await staging.Task;
        Check(holds.IsBusy, "the composer was free while the copied files were prepared, so its window could close");
        preparing.SetResult();
        var said = await paste;
        Check(said is null && staged.SequenceEqual(["first.jpg", "second.jpg"]) && !holds.IsBusy, $"the paste did not stage and end ({said})");
        Console.WriteLine("PASS A paste holds its composer from the paste until what it copied is staged, so its window cannot close while it is read");
    }

    // What a paste stages, and that its hold ends however it ends: several files or one GIF as they are, anything else
    // as the copied picture (a single photo, a folder alone, no files copied, a read that failed); a folder among
    // several refused; staging that fails said, by what was being prepared.
    private static async Task PasteEndsReleaseTheHold()
    {
        static async Task Ends(string what, Func<Task<IReadOnlyList<string?>>>? read, string? expected, string? stages,
            Func<Task>? failFiles = null, Func<Task>? failPicture = null)
        {
            var holds = new AttachmentHolds();
            string? staged = null;
            var said = await AttachmentPaste.StageAsync(() => holds.Begin(), read, file => file.EndsWith(".gif"),
                files => { staged = "files:" + string.Join(",", files); return failFiles?.Invoke() ?? Task.CompletedTask; },
                () => { staged = "picture"; return failPicture?.Invoke() ?? Task.CompletedTask; });
            Check(said == expected && staged == stages && !holds.IsBusy, $"{what}: said {said ?? "nothing"}, staged {staged ?? "nothing"}, busy {holds.IsBusy}");
        }
        static Func<Task<IReadOnlyList<string?>>> Copied(params string?[] items) => () => Task.FromResult<IReadOnlyList<string?>>(items);
        await Ends("several photos", Copied("a.jpg", "b.png"), null, "files:a.jpg,b.png");
        await Ends("one GIF", Copied("wave.gif"), null, "files:wave.gif");
        await Ends("one photo", Copied("a.jpg"), null, "picture");
        await Ends("a picture only", null, null, "picture");
        await Ends("a folder alone", Copied([null]), null, "picture");
        await Ends("a folder among photos", Copied("a.jpg", null), AttachmentPaste.NotFiles, null);
        await Ends("the read failed", () => Task.FromException<IReadOnlyList<string?>>(new IOException()), null, "picture");
        await Ends("the read threw before it began", () => throw new InvalidOperationException(), null, "picture");
        await Ends("photos failed", Copied("a.jpg", "b.jpg"), AttachmentPaste.PhotosUnprepared, "files:a.jpg,b.jpg", failFiles: () => throw new IOException());
        await Ends("a GIF failed", Copied("wave.gif"), AttachmentPaste.GifUnprepared, "files:wave.gif", failFiles: () => Task.FromException(new IOException()));
        await Ends("the picture failed", null, AttachmentPaste.PictureUnprepared, "picture", failPicture: () => throw new NotSupportedException());
        Console.WriteLine("PASS A paste stages several files or a GIF as they are and anything else as the copied picture, and its hold ends however it ends");
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Attachment holds assertion failed at AttachmentHoldsChecks.cs:{line} {what}");
    }
}
