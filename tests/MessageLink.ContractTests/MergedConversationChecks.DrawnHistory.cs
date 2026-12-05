using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Opening from thread copies, and how much of what they hold is drawn.
internal static partial class MergedConversationChecks
{
    // A current copy, single or merged, is drawn while the read is out and shown as soon as it is in place (no wait for
    // the read); a read that changes nothing leaves the drawn rows alone and draws nothing again. A stale copy is shown
    // only after its grace, a missing one waits for the read, a changed read is drawn, and a switch gives up the open.
    private static async Task CurrentCopiesAsync()
    {
        var f = new Fixture();
        var single = Chat("google-direct:cur", "Google Messages");
        var a = Chat("google-direct:cma", "Google Messages"); var b = Chat("messenger:cmb", "Messenger");
        var other = Chat("messenger:other", "Messenger");
        f.Backend.Chats = [single, a, b, other];
        f.Backend.Rows[single.Id] = [.. Enumerable.Range(0, 15).Select(n => Message(single.Id, "s" + n, n))];
        f.Backend.Rows[a.Id] = [.. Enumerable.Range(0, 10).Select(n => Message(a.Id, "a" + n, 2 * n))];
        f.Backend.Rows[b.Id] = [.. Enumerable.Range(0, 10).Select(n => Message(b.Id, "b" + n, 2 * n + 1))];
        f.Backend.Rows[other.Id] = [Message(other.Id, "o0", 0)];
        await f.Merges.MergeAsync("Current", [a, b]);
        var held = new HeldCopies();
        foreach (var chat in new[] { single, a, b }) held.Hold(chat.Id, f.Backend.Rows[chat.Id], fresh: true);

        foreach (var (opened, rows) in new[] { (single, 15), (a, 20) })
        {
            using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held);
            var renders = 0;
            history.HistoryChanged += (_, _) => renders++;
            f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var opening = history.OpenAsync(opened);
            await Until(() => history.Messages.Count == rows && history.IsShowingSavedHistory, "the current copy drawn while the read is out");
            Check(!history.IsShowingStaleHistory && !opening.IsCompleted && renders == 1);
            var drawn = history.Messages.ToArray();
            f.Backend.HistoryWait.SetResult();
            await opening;
            Check(renders == 1 && !history.IsShowingSavedHistory && history.Messages.Count == rows && history.Messages.Zip(drawn).All(p => ReferenceEquals(p.First, p.Second)));
        }
        Console.WriteLine("PASS A current copy, single or merged, is drawn and shown while the read is out; a read that changes nothing draws nothing again");

        // Stale: drawn while the read is out, held back by the grace.
        held.Hold(single.Id, f.Backend.Rows[single.Id]);
        using (var stale = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var opening = stale.OpenAsync(single);
            await Until(() => stale.Messages.Count == 15 && stale.IsShowingSavedHistory, "the stale copy drawn while the read is out");
            Check(stale.IsShowingStaleHistory);
            f.Backend.HistoryWait.SetResult();
            await opening;
            Check(!stale.IsShowingStaleHistory && !stale.IsShowingSavedHistory && stale.Messages.Count == 15);
        }
        // Missing: nothing drawn until the read answers.
        held.Forget(single.Id);
        f.Backend.PageReads.Clear();
        using (var cold = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var opening = cold.OpenAsync(single);
            await Until(() => f.Backend.PageReads.Any(r => r.Chat == single.Id && r.Cursor is null), "the read asked");
            Check(cold.Messages.Count == 0 && !cold.IsShowingSavedHistory && !cold.IsShowingStaleHistory);
            f.Backend.HistoryWait.SetResult();
            await opening;
            Check(cold.Messages.Count == 15);
        }
        // Changed: the read finds a message the copy lacked, which the server has put in the copy by the time it answers.
        held.Hold(single.Id, f.Backend.Rows[single.Id], fresh: true);
        f.Backend.Rows[single.Id].Add(Message(single.Id, "new", 20));
        using (var changed = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            var renders = 0;
            changed.HistoryChanged += (_, _) => renders++;
            f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var opening = changed.OpenAsync(single);
            await Until(() => changed.Messages.Count == 15, "the copy drawn");
            held.Hold(single.Id, f.Backend.Rows[single.Id], fresh: true);
            f.Backend.HistoryWait.SetResult();
            await opening;
            Check(renders == 2 && changed.Messages[^1].Message.Id == "new");
        }
        Console.WriteLine("PASS A stale copy waits out its grace, a missing one waits for the read, and a read that changed something is drawn");

        // A switch while the read is out gives up that open: its read is cancelled and nothing of it is drawn.
        using (var switching = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = switching.OpenAsync(single);
            await Until(() => switching.Messages.Count == 16, "the first copy drawn");
            var wait = f.Backend.HistoryWait;
            f.Backend.HistoryWait = null;
            await switching.OpenAsync(other);
            await first;
            wait.SetResult();
            Check(switching.ActiveChatId == other.Id && switching.Messages.Count == 1 && switching.Messages[0].Message.Id == "o0");
        }
        Console.WriteLine("PASS Switching away while an open's read is out cancels that open and draws only the new conversation");
    }

    // An open draws the newest DrawnRows of what is held, down to the first unread message and never through a photo set;
    // Load earlier draws the rest a page at a time with nothing read, and reads only once every held row is drawn. A quote,
    // a reminder and a search result reach a held row at once.
    private static async Task DrawnFloorAsync()
    {
        var f = new Fixture();
        var chat = Chat("google-direct:floor", "Google Messages");
        f.Backend.Chats = [chat];
        f.Backend.Rows[chat.Id] = [.. Enumerable.Range(0, 100).Select(n => Message(chat.Id, "f" + n, 10 * n))];
        var held = new HeldCopies();
        held.Hold(chat.Id, f.Backend.Rows[chat.Id], moreOlder: true, fresh: true);
        held.Older(chat.Id, [Message(chat.Id, "older", -10)], false);
        var drawn = ConversationViewModel.DrawnRows;
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            var lines = new List<string>();
            history.Timed += (_, line) => lines.Add(line);
            await history.OpenAsync(chat);
            Check(history.Messages.Count == drawn && history.Messages[0].Message.Id == "f60" && history.HasMore);
            Check(lines.Any(l => l.StartsWith("history open", StringComparison.Ordinal) && l.Contains($" drawn={drawn} ", StringComparison.Ordinal)));
            var reads = f.Backend.PageReads.Count;
            await history.LoadOlderCommand.ExecuteAsync(null);
            Check(history.Messages.Count == 2 * drawn && history.Messages[0].Message.Id == "f20" && held.OlderReads == 0 && f.Backend.PageReads.Count == reads);
            await history.LoadOlderCommand.ExecuteAsync(null);
            Check(history.Messages.Count == 100 && held.OlderReads == 0 && history.HasMore);
            // Every held row drawn: the next Load earlier reads.
            await history.LoadOlderCommand.ExecuteAsync(null);
            Check(held.OlderReads > 0 && history.Messages[0].Message.Id == "older" && history.Messages.Count == 101);
        }
        Console.WriteLine("PASS An open draws its newest rows; Load earlier draws the held rest with nothing read, then reads");

        // Reached at once, with a page of what led up to it: the same for a quote, a reminder and a search result.
        held.Hold(chat.Id, f.Backend.Rows[chat.Id], moreOlder: true, fresh: true);
        held.OlderReads = 0;
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            await history.OpenAsync(chat);
            var reads = f.Backend.PageReads.Count;
            Check(history.IsHeld(chat.Id, "f50") && !history.IsHeld(chat.Id, "f70") && !history.Reach(chat.Id, "f70"));
            Check(history.Reach(chat.Id, "f50") && history.Messages[0].Message.Id == "f10" && history.Messages.Any(m => m.Message.Id == "f50") && f.Backend.PageReads.Count == reads);
            var lines = new List<string>();
            history.Timed += (_, line) => lines.Add(line);
            Check(await history.OpenSearchResultAsync(new(chat, f.Backend.Rows[chat.Id][5])) && history.Messages.Any(m => m.Message.Id == "f5"));
            Check(lines.Any(l => l.StartsWith("history search_open result=held ", StringComparison.Ordinal)) && held.OlderReads == 0);
        }
        Console.WriteLine("PASS A quote, a reminder or a search result below the drawn rows is drawn from what is held, with nothing read");

        // Unread down to the 40th message: the first unread is drawn, and every row after it.
        var unread = chat with { UnreadCount = 60, ReadUpTo = At.AddMinutes(10 * 39), LastActivity = At.AddMinutes(10 * 99) };
        f.Backend.Chats = [unread];
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            await history.OpenAsync(unread);
            Check(history.Messages.Count == 60 && history.Messages[0].Message.Id == "f40");
        }
        f.Backend.Chats = [chat];
        // A photo set across the cut is drawn whole.
        var photo = new MessageAttachment("photo.jpg", "img", "image/jpeg", 1, false, false, false);
        var photos = f.Backend.Rows[chat.Id].Select((m, n) => n is >= 55 and < 65 ? m with { Text = null, Attachments = [photo], Timestamp = At.AddMinutes(550 + n) } : m).ToList();
        held.Hold(chat.Id, photos, moreOlder: true, fresh: true);
        f.Backend.Rows[chat.Id] = photos;
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            await history.OpenAsync(chat);
            Check(history.Messages.Count == 45 && history.Messages[0].Message.Id == "f55");
        }
        // A stale copy that lacked the first unread message: the read brings it, and it is drawn.
        var gapped = Chat("google-direct:gap", "Google Messages") with { UnreadCount = 79, ReadUpTo = At.AddMinutes(10 * 20), LastActivity = At.AddMinutes(10 * 99) };
        f.Backend.Chats = [gapped];
        f.Backend.Rows[gapped.Id] = [.. Enumerable.Range(0, 100).Select(n => Message(gapped.Id, "g" + n, 10 * n))];
        held.Hold(gapped.Id, [.. f.Backend.Rows[gapped.Id].Where((_, n) => n is < 10 or >= 50)]);
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var opening = history.OpenAsync(gapped);
            await Until(() => history.Messages.Count > 0 && history.IsShowingStaleHistory, "the stale copy drawn");
            Check(history.Messages[0].Message.Id == "g50");
            held.Hold(gapped.Id, f.Backend.Rows[gapped.Id], fresh: true);
            f.Backend.HistoryWait.SetResult();
            await opening;
            Check(history.Messages[0].Message.Id == "g21" && history.Messages.Count == 79);
        }
        Console.WriteLine("PASS An open's drawn rows reach down to the first unread message and never split a photo set");

        // A quote's search draws every held row before it may read a page, with nothing read.
        f.Backend.Chats = [chat];
        f.Backend.Rows[chat.Id] = [.. Enumerable.Range(0, 100).Select(n => Message(chat.Id, "f" + n, 10 * n))];
        held.Hold(chat.Id, f.Backend.Rows[chat.Id], moreOlder: true, fresh: true);
        held.OlderReads = 0;
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            await history.OpenAsync(chat);
            var reads = f.Backend.PageReads.Count;
            Check(history.DrawEveryHeldRow() && history.Messages.Count == 100 && history.HasMore && !history.DrawEveryHeldRow());
            Check(held.OlderReads == 0 && f.Backend.PageReads.Count == reads);
        }
        Console.WriteLine("PASS A quote's search draws every held row before it reads a page");

        // A copy holding few rows when first drawn, then filled by the read: the newest DrawnRows are drawn, not all of it.
        held.Hold(chat.Id, f.Backend.Rows[chat.Id][^30..], fresh: true);
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var opening = history.OpenAsync(chat);
            await Until(() => history.Messages.Count == 30, "the short copy drawn");
            held.Hold(chat.Id, f.Backend.Rows[chat.Id], moreOlder: true, fresh: true);
            f.Backend.HistoryWait.SetResult();
            await opening;
            Check(history.Messages.Count == drawn && history.Messages[0].Message.Id == "f60" && history.HasMore);
        }
        Console.WriteLine("PASS A copy that held few rows when first drawn draws only its newest rows once the read fills it");

        // A send whose outcome is unknown, older than the drawn rows, keeps its row: Load earlier could not bring it back.
        var later = Chat("google-direct:later", "Google Messages");
        f.Backend.Chats = [later];
        var tomorrow = DateTimeOffset.UtcNow.AddDays(1);
        f.Backend.Rows[later.Id] = [.. Enumerable.Range(0, 100).Select(n => Message(later.Id, "l" + n, 0) with { Timestamp = tomorrow.AddMinutes(n) })];
        held.Hold(later.Id, f.Backend.Rows[later.Id], fresh: true);
        f.Backend.UncertainSend = true;
        using (var outbox = new Outbox(f.Backend, []))
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            history.AttachOutbox(outbox);
            await outbox.SendAsync(later.Id, "Synthetic unknown send");
            Check(outbox.ForChat(later.Id).Single().State == OutgoingState.Unknown);
            await history.OpenAsync(later);
            Check(history.Messages.Count == drawn + 1 && history.Messages[0].Message.Text == "Synthetic unknown send" && history.Messages[1].Message.Id == "l60");
        }
        f.Backend.UncertainSend = false;
        Console.WriteLine("PASS A send of this device's older than the drawn rows keeps its row");

        // One service shown on its own draws its own newest rows, and never splits its photo set over the other's rows.
        var a = Chat("google-direct:fa", "Google Messages"); var b = Chat("messenger:fb", "Messenger");
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = [.. Enumerable.Range(0, 50).Select(n => Message(a.Id, "a" + n, 2 * n))];
        f.Backend.Rows[b.Id] = [.. Enumerable.Range(0, 50).Select(n => n is >= 8 and <= 12
            ? Message(b.Id, "b" + n, 2 * n + 1) with { Text = null, Attachments = [photo] } : Message(b.Id, "b" + n, 2 * n + 1))];
        await f.Merges.MergeAsync("Filtered", [a, b]);
        foreach (var member in new[] { a, b }) held.Hold(member.Id, f.Backend.Rows[member.Id], fresh: true);
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            await history.OpenAsync(a);
            Check(history.Messages.Count == drawn && history.SetSourceFilter(ConversationViewModel.SourceKey(b)));
            Check(history.Messages[0].Message.Id == "b8" && history.Messages.Count == 42);
        }
        Console.WriteLine("PASS One service shown on its own draws its newest rows and never splits its photo set");
    }
}
