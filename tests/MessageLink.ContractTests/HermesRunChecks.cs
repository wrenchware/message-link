using System.Runtime.CompilerServices;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using static HermesChecks;

// Hermes turns over the runs API: a reply outlives a broken connection and a restart of the server. The run's id,
// cursor and reply id are saved with the message before anything else; a cut stream resumes from the cursor; when
// Hermes no longer keeps the events the run's status is asked until it ends, and its whole output replaces what showed;
// a server start follows every run still open; a run Hermes lost in a crash is resolved; one Hermes no longer has, or
// that outlasts the follow, is uncertain. Stop on the server's page asks Hermes to stop exactly the run it showed.
internal static class HermesRunChecks
{
    public static async Task RunAsync()
    {
        await ResumedAsync();
        await NarrationAsync();
        await GoneAsync();
        await TruncatedAsync();
        await ServerRestartAsync();
        await UnknownAsync();
        await LostAsync();
        await StartLostAsync();
        await StopAsync();
        Console.WriteLine("PASS Hermes runs: a cut stream resumes from its cursor; narration before a tool goes when it starts; dropped events are polled and the whole output replaces what showed; a server restart follows the run again; an unknown run is resolved; a lost or outlasted run is uncertain; a start the server never heard back from is uncertain at the next start; Stop asks exactly the run shown");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesRunChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task<ChatMessage[]> Replies(Rig rig) => [.. (await rig.MessagesAsync()).Where(m => !m.IsOutgoing && m.Type is null)];
    private static HermesChecks.Seen[] Reads(Rig rig) => [.. rig.Hermes.Requests.Where(r => r.Method == "GET" && r.Path.EndsWith("/events", StringComparison.Ordinal))];

    // The connection reading the events breaks mid-reply: read again from the last event, the reply goes on in the same
    // bubble, and nothing is sent again.
    private static async Task ResumedAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => [FakeHermes.Delta("Hel"), "SEEN", "CUT", "HOLD", FakeHermes.Delta("lo there"), FakeHermes.Completed()];
        await rig.Backend.SendTextAsync("hermes:mltest", "hi");
        ChatMessage? half = null;
        await Until(async () => (half = (await Replies(rig)).SingleOrDefault()) is { Text: "Hel" }, "the reply half shown");
        await Until(() => Reads(rig).Length == 2, "read again once the connection broke");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await Replies(rig)).SingleOrDefault() is { Text: "Hello there" }, "the whole reply");
        Check((await Replies(rig)).Single().Id == half!.Id, "one bubble, filled in");
        Check(rig.Hermes.Turns == 1 && Reads(rig) is [{ Resume: null }, { Resume: "0" }, ..], "sent once; read again after the first event: " + string.Join(",", Reads(rig).Select(r => r.Resume ?? "-")));
        await Until(() => rig.Log.Any(l => l.StartsWith("hermes reply outcome=stop kind=message", StringComparison.Ordinal)), "ended as a whole reply");
        await Until(async () => (await rig.Backend.RepliesAsync()).Count == 0, "no run open after it");
    }

    // Hermes narrates before a tool ("Let me check."): the narration shows, goes when the tool starts, and the answer
    // after it streams into a bubble of its own that the end's output leaves as it is.
    private static async Task NarrationAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => [FakeHermes.Delta("Let me check."), "HOLD", FakeHermes.Tool("terminal", "ping"), FakeHermes.ToolDone("terminal"),
            FakeHermes.Delta("All "), FakeHermes.Delta("fine."), FakeHermes.Completed("All fine.")];
        await rig.Backend.SendTextAsync("hermes:mltest", "status?");
        ChatMessage? narration = null;
        await Until(async () => (narration = (await Replies(rig)).SingleOrDefault()) is { Text: "Let me check." }, "the narration shown");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await Replies(rig)).SingleOrDefault() is { Text: "All fine." }, "the answer");
        Check((await Replies(rig)).Single().Id != narration!.Id, "the answer is a message of its own");
        Check(rig.Events.Any(e => e.Kind == RealtimeKind.MessageDeleted && e.Ids?.Contains(narration.Id) == true), "the narration's removal told");
        await Until(() => rig.Log.Any(l => l.StartsWith("hermes reply outcome=stop", StringComparison.Ordinal) && l.Contains(" narration_chars=13", StringComparison.Ordinal)),
            "the dropped words logged as a count");
    }

    // Hermes dropped the events (300 s after the run began with nobody reading, or a restart of Hermes): the status is
    // asked until the run ends, and its output replaces what showed.
    private static async Task GoneAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => [FakeHermes.Delta("Partly"), "HOLD", "GONE", FakeHermes.Delta(" seen"), FakeHermes.Completed("Partly seen, whole")];
        await rig.Backend.SendTextAsync("hermes:mltest", "hi");
        await Until(async () => (await Replies(rig)).SingleOrDefault() is { Text: "Partly" }, "the reply half shown");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await Replies(rig)).SingleOrDefault() is { Text: "Partly seen, whole" }, "the whole output");
        Check(rig.Hermes.Requests.Any(r => r.Method == "GET" && r.Path == $"/p/mltest/v1/runs/{rig.Hermes.Runs.Last!.Id}"), "asked the run's status");
        Check((await rig.MessagesAsync()).All(m => m.Type != "system"), "nothing said: it ended whole");

        // Each way a polled run ends.
        foreach (var (end, note) in new[] { (FakeHermes.Cancelled(), "Hermes stopped this reply."), (FakeHermes.Failed("trouble"), "Hermes couldn't finish its reply.") })
        {
            rig.Hermes.Script = _ => [FakeHermes.Delta("x"), "GONE", end];
            await rig.Backend.SendTextAsync("hermes:mltest", "again");
            await Until(async () => (await rig.MessagesAsync()).LastOrDefault()?.Text == note, "polled: " + note);
        }
    }

    // A gap in the events (replay.truncated): the words stop where they showed, and the end's whole output fills the
    // reply in.
    private static async Task TruncatedAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => [FakeHermes.Delta("One"), "HOLD", FakeHermes.Delta(" two"), "TRUNCATE", FakeHermes.Delta(" three"), FakeHermes.Completed()];
        await rig.Backend.SendTextAsync("hermes:mltest", "count");
        await Until(async () => (await Replies(rig)).SingleOrDefault() is { Text: "One" }, "the first words");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await Replies(rig)).SingleOrDefault() is { Text: "One two three" }, "whole from the output");
    }

    // The server restarts mid-reply: the run is followed again from its cursor with nothing sent, the typing line says
    // Hermes is working, and the reply goes on from what showed to the whole output.
    private static async Task ServerRestartAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => [FakeHermes.Delta("Before"), "HOLD", FakeHermes.Delta(" and after"), FakeHermes.Completed()];
        var receipt = await rig.Backend.SendTextAsync("hermes:mltest", "long one");
        await Until(async () => (await Replies(rig)).SingleOrDefault() is { Text: "Before" }, "the reply half shown");
        var saved = (await rig.SavedAsync())!.Messages.Single(m => m.Id == receipt.PendingMessageId);
        Check(saved.Run is { Id: { } id } && id == rig.Hermes.Runs.Last!.Id, "the run saved with the message");
        rig.Typing.Clear();
        await rig.RestartAsync();
        await Until(() => rig.Log.Any(l => l.StartsWith("hermes run resumed kind=message", StringComparison.Ordinal)), "followed again");
        Check((await Replies(rig)).SingleOrDefault() is { Text: "Before" }, "what showed stays while it works");
        await Until(() => rig.Typing.Any(t => t.Participants.SingleOrDefault() is { Status: null }), "the typing line: Hermes is working");
        Check((await rig.Backend.RepliesAsync()).Single() is { Profile: "mltest", Stopping: false } open && open.RunId == saved.Run!.Id, "the open run, for the server's page");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await Replies(rig)).SingleOrDefault() is { Text: "Before and after" }, "the whole reply in the same bubble");
        Check(rig.Hermes.Turns == 1, "nothing sent again");
        await Until(() => rig.Log.Any(l => l.StartsWith("hermes reply outcome=stop kind=message", StringComparison.Ordinal) && l.Contains(" resumed=1", StringComparison.Ordinal)), "logged as resumed");
        Check((await rig.SavedAsync())!.Messages.Single(m => m.Id == receipt.PendingMessageId).Run is null, "settled: no run left");
        Check(await rig.Backend.GetChatAsync("hermes:mltest") is { UnreadCount: 1 }, "unread once whole");
    }

    // Hermes crashed under the run: left unknown, which would hold every later turn. Resolved with exactly what its
    // status names; the thread says Hermes restarted, and the next message goes through.
    private static async Task UnknownAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.Script = _ => [FakeHermes.Delta("Working"), "SEEN", "CRASH"];
        await rig.Backend.SendTextAsync("hermes:mltest", "doomed");
        await Until(async () => (await rig.MessagesAsync()).LastOrDefault()?.Text == HermesTurn.Restarted, "the note");
        var run = rig.Hermes.Runs.Last!;
        var resolve = rig.Hermes.Requests.Single(r => r.Path.EndsWith("/resolve-unknown", StringComparison.Ordinal));
        Check(resolve.Path == $"/p/mltest/v1/runs/{run.Id}/resolve-unknown" && resolve.Body == $"{{\"admission_id\":\"{run.AdmissionId}\",\"execution_generation\":1}}",
            "exactly the admission and generation");
        Check(rig.Log.Any(l => l.StartsWith("hermes run unknown_resolved", StringComparison.Ordinal)), "logged");
        Check((await rig.MessagesAsync()).Last(m => m.IsOutgoing).Delivery.SendState == "SUCCESS" && (await Replies(rig)).Single().Text == "Working", "the message stays sent, what came stays");
        rig.Hermes.Script = null;
        await rig.Backend.SendTextAsync("hermes:mltest", "next");
        await Until(async () => (await Replies(rig)).LastOrDefault()?.Text == "Hello there", "the next turn answered");
    }

    // Hermes no longer has the run, or it outlasts the follow: Message Link couldn't get the answer, and the message is
    // uncertain.
    private static async Task LostAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.Script = _ => [FakeHermes.Delta("Half"), "SEEN", "FORGET"];
        await rig.Backend.SendTextAsync("hermes:mltest", "gone");
        await Until(async () => (await rig.MessagesAsync()).LastOrDefault()?.Text == HermesTurn.Lost, "the note");
        var messages = await rig.MessagesAsync();
        Check(messages.Last(m => m.IsOutgoing).Delivery.SendState is null && messages.Any(m => m.Text == "Half"), "uncertain, what came kept");

        await rig.Backend.CloseAsync();
        rig.FollowFor = TimeSpan.FromMilliseconds(300);
        rig.Boot();
        rig.Hermes.Script = _ => [FakeHermes.Delta("Slow"), "GONE", "STALL"];
        await rig.Backend.SendTextAsync("hermes:mltest", "slow");
        await Until(async () => (await rig.MessagesAsync()).LastOrDefault()?.Text == HermesTurn.Lost && (await rig.MessagesAsync()).Count(m => m.Text == HermesTurn.Lost) == 2,
            "given up after the follow's time");
        Check(rig.Log.Any(l => l.StartsWith("hermes reply outcome=lost", StringComparison.Ordinal)), "logged as lost");
    }

    // The server stopped after saving the message and before Hermes answered its start: at the next start it may or may
    // not have reached Hermes.
    private static async Task StartLostAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldTurn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = rig.Backend.SendTextAsync("hermes:mltest", "in flight");
        await Until(() => rig.Hermes.Turns == 1, "the start out");
        await rig.Backend.CloseAsync();
        try { await sending; } catch (Exception) { }
        Check((await new HermesStore(rig.Root, rig.Sealer).ReadThreadAsync("mltest"))!.Messages.Single(m => m.Outgoing).Run is { Id: null }, "saved as asked, unanswered");
        rig.Hermes.HoldTurn.SetResult();
        rig.Hermes.HoldTurn = null;
        rig.Events.Clear();
        rig.Boot();
        await Until(async () => (await rig.MessagesAsync()).LastOrDefault()?.Text == HermesTurn.SentenceOf(HermesFailure.Unknown), "said as uncertain");
        Check((await rig.MessagesAsync()).Single(m => m.IsOutgoing).Delivery.SendState is null, "neither sent nor failed");
        await Until(() => rig.Events.Any(e => e.Kind == RealtimeKind.ChatChanged), "the history told");
        // Fixed: a resend that should not happen has no event to wait for, only time for it to go out.
        await Task.Delay(100);
        Check(rig.Hermes.Turns == 1, "never sent again");
    }

    // Stop on the server's page: exactly the run shown, nothing for one that ended; Stopping until Hermes says it
    // stopped, then the thread says the person did.
    private static async Task StopAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => [FakeHermes.Delta("Working on it"), "HOLD", FakeHermes.Completed()];
        rig.Hermes.Runs.HoldStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = await rig.Backend.SendTextAsync("hermes:mltest", "long task");
        await Until(async () => (await Replies(rig)).Any(), "the reply begun");
        var open = (await rig.Backend.RepliesAsync()).Single();
        Check(open is { Profile: "mltest", Stopping: false } && open.Since == (await rig.MessagesAsync()).Single(m => m.Id == receipt.PendingMessageId).Timestamp, "working since the message");
        Check(!await rig.Backend.StopReplyAsync("mltest", "run_" + new string('0', 32)) && !await rig.Backend.StopReplyAsync("other", open.RunId)
            && rig.Hermes.Runs.Last!.StopsAsked == 0, "a run not shown, or another profile's, stops nothing");
        Check(await rig.Backend.StopReplyAsync("mltest", open.RunId) && rig.Hermes.Requests.Single(r => r.Path.EndsWith("/stop", StringComparison.Ordinal)).Path == $"/p/mltest/v1/runs/{open.RunId}/stop",
            "asked Hermes to stop that run");
        Check((await rig.Backend.RepliesAsync()).Single().Stopping, "stopping until Hermes says so");
        rig.Hermes.Runs.HoldStop.SetResult();
        await Until(async () => (await rig.MessagesAsync()).LastOrDefault()?.Text == HermesTurn.StoppedByYou, "the thread says the person stopped it");
        Check((await Replies(rig)).Single() is { Text: "Working on it" } && (await rig.Backend.RepliesAsync()).Count == 0, "what came stays; nothing open");
        Check(!await rig.Backend.StopReplyAsync("mltest", open.RunId) && rig.Hermes.Runs.Last!.StopsAsked == 1, "an ended run stops nothing");
        rig.Hermes.HoldBeforeEnd.SetResult();

        // Hermes can't be asked: said, and the run goes on as it was.
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Backend.SendTextAsync("hermes:mltest", "another");
        await Until(async () => (await rig.Backend.RepliesAsync()).Count == 1, "the second run open");
        var second = (await rig.Backend.RepliesAsync()).Single();
        rig.Hermes.DownHosts["hermes.test"] = true;
        try { await rig.Backend.StopReplyAsync("mltest", second.RunId); Check(false, "a stop that couldn't be asked was taken"); }
        catch (ArgumentException refused) { Check(refused.Message == "Hermes isn't reachable. Try again.", "in words"); }
        Check((await rig.Backend.RepliesAsync()).Single() is { Stopping: false }, "not stopping");
        rig.Hermes.DownHosts.Clear();
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await rig.Backend.RepliesAsync()).Count == 0, "the second run ended");
    }
}
