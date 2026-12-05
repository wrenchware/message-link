using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// An open's read that brings the messages already drawn, and the line a slow render writes.
internal static partial class MergedConversationChecks
{
    // A read that hands back the drawn copy's messages, with each member's details read anew but saying the same, renders
    // nothing again: no HistoryChanged, and none of what a render raises on every pass (Accounts). One that changed, added
    // or removed a message renders as before, and so does one whose member details changed (the route's transport).
    private static async Task SameReadAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:same-a", "Google Messages") with { ExpectedTransport = "SMS" };
        var b = Chat("messenger:same-b", "Messenger");
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = [.. Enumerable.Range(0, 10).Select(n => Message(a.Id, "a" + n, 2 * n + 1))];
        f.Backend.Rows[b.Id] = [.. Enumerable.Range(0, 10).Select(n => Message(b.Id, "b" + n, 2 * n))];
        await f.Merges.MergeAsync("Same", [a, b]);
        var held = new HeldCopies();
        // A copy of a member's details as a read brings them: new lists, saying the same.
        static ChatSummary Read(ChatSummary chat) => chat with { Participants = [.. chat.Participants], MemberChatIds = [.. chat.MemberChatIds] };
        var cases = new (string Name, Func<List<ChatMessage>, List<ChatMessage>>? Rows, Func<ChatSummary, ChatSummary>? Details)[]
        {
            ("same", null, null),
            ("changed", rows => [.. rows.Take(rows.Count - 1), rows[^1] with { Text = "Edited" }], null),
            ("added", rows => [.. rows, Message(a.Id, "a-new", 40)], null),
            ("removed", rows => [.. rows.Skip(1)], null),
            ("details", null, chat => chat with { ExpectedTransport = "RCS" }),
        };
        foreach (var (name, rows, details) in cases)
        {
            f.Backend.Chats = [a, b];
            f.Merges.Observe([a, b]);
            foreach (var chat in new[] { a, b }) held.Hold(chat.Id, f.Backend.Rows[chat.Id], fresh: true);
            using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held);
            int renders = 0, accounts = 0;
            string? opened = null;
            history.HistoryChanged += (_, _) => renders++;
            history.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ConversationViewModel.Accounts)) accounts++; };
            history.Timed += (_, line) => { if (line.StartsWith("history open ", StringComparison.Ordinal)) opened = line; };
            f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Backend.DetailWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var opening = history.OpenAsync(a);
            await Until(() => history.Messages.Count == 20 && history.IsShowingSavedHistory, "the current copy drawn while the read is out");
            Expect(history.SendChatId == a.Id && history.ExpectedTransport == "SMS", $"The route was not the newest writer's ({history.SendChatId}, {history.ExpectedTransport}).");
            var drawnAccounts = accounts;
            // What the server holds by the time it answers.
            if (rows is not null) held.Hold(a.Id, rows(f.Backend.Rows[a.Id]), fresh: true);
            f.Backend.Chats = [Read(details?.Invoke(a) ?? a), Read(b)];
            f.Backend.DetailWait.SetResult();
            f.Backend.HistoryWait.SetResult();
            await opening;
            f.Backend.DetailWait = null;
            if (rows is null && details is null)
                Expect(renders == 1 && accounts == drawnAccounts && opened?.Contains(" same=1") == true && !history.IsShowingSavedHistory,
                    $"A read of the drawn messages rendered again (renders {renders}, accounts {accounts - drawnAccounts}, line {opened}).");
            else if (details is not null)
                Expect(accounts > drawnAccounts && opened?.Contains(" same=0") == true && history.ExpectedTransport == "RCS",
                    $"A read with new member details did not render (transport {history.ExpectedTransport}, line {opened}).");
            else
                Expect(renders == 2 && accounts > drawnAccounts && opened?.Contains(" same=0") == true,
                    $"A read with a message {name} did not render (renders {renders}, line {opened}).");
        }
        Console.WriteLine("PASS An open's read that brings the drawn messages renders nothing again; one with a message changed, added or removed, or with new member details, renders");
    }

    // A render that takes SlowRenderMs or more writes one "history render" line naming each step's time, with counts only.
    private static async Task SlowRenderLineAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:slow-a", "Google Messages"); var b = Chat("messenger:slow-b", "Messenger");
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = [.. Enumerable.Range(0, 5).Select(n => Message(a.Id, "a" + n, 2 * n))];
        f.Backend.Rows[b.Id] = [.. Enumerable.Range(0, 5).Select(n => Message(b.Id, "b" + n, 2 * n + 1))];
        await f.Merges.MergeAsync("Slow", [a, b]);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        var lines = new List<string>();
        history.Timed += (_, line) => { if (line.StartsWith("history render ", StringComparison.Ordinal)) lines.Add(line); };
        // HistoryChanged is raised inside the draw step, before the rows change.
        history.HistoryChanged += (_, _) => Thread.Sleep(ConversationViewModel.SlowRenderMs + 10);
        await history.OpenAsync(a);
        var line = lines.LastOrDefault();
        var draw = line is null ? null : Regex.Match(line, @" draw=(\d+) ");
        Expect(draw is { Success: true } && int.Parse(draw.Groups[1].Value) >= ConversationViewModel.SlowRenderMs &&
            line!.Contains(" derived=10 drawn=10 members=2") && !line.Contains("Synthetic"),
            $"A slow draw step was not named: {line ?? "no line"}.");
        Console.WriteLine("PASS A slow render writes a history render line that names its slow step, with counts only");
    }

    private static void Expect(bool condition, string failure) { if (!condition) throw new Exception(failure); }
}
