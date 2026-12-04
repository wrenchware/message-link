using System.Text.Json.Nodes;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Messaging;

// A Hermes session that can't continue (HermesBackend.Restart): a turn that ends in error with a provider status of
// 400, 413 or 422 moves the thread to a new session with a handoff and a "Conversation restarted" line, and is sent
// once more there only when it certainly ran no tool. Seen live: the provider refused a session with HTTP
// 400 {"detail":"Bad Request"} after a web_extract result, and every later message failed the same way. Each scenario
// runs over the fake Hermes on the turn-report rig (HermesTurnReportChecks.Rig). Nothing here reaches a network.
internal static partial class HermesTurnReportChecks
{

    // Hermes's record of a session (GET /api/sessions/{id}/messages), newest first as order=latest pages may come: the
    // turn's prompt and Hermes's failure text (after an older tool result), or the prompt, a tool call and its result.
    private const string NoToolRows = """{"object":"list","data":[{"id":8,"role":"assistant","content":"x"},{"id":7,"role":"user","content":"x"},{"id":6,"role":"tool","tool_call_id":"call_0"}]}""";
    private const string ToolRows = """{"object":"list","data":[{"id":9,"role":"tool","tool_call_id":"call_1"},{"id":8,"role":"assistant","tool_calls":[{"id":"call_1"}]},{"id":7,"role":"user"}]}""";

    // Hermes's run for a turn the provider refused, as the API server writes it (gateway/platforms/api_server_runs.py):
    // tool events when the turn ran tools, then run.failed with Hermes's one-line summary of what the provider
    // answered, and no output.
    private static IReadOnlyList<string> Refused(int status, bool tools = false, bool hold = false) =>
    [
        .. hold ? (string[])["HOLD"] : [],
        .. tools ? (string[])[HermesChecks.FakeHermes.Tool("web_extract", "example.com"), HermesChecks.FakeHermes.ToolDone("web_extract")] : [],
        HermesChecks.FakeHermes.Failed($"HTTP {status}: {{\"detail\":\"Bad Request\"}} BODYWORDS"),
    ];

    private static async Task RestartChecksAsync()
    {
        ReadsTheStatus();
        await RestartsAndRetriesAsync();
        await ToolsRanAsync();
        await ToolsWithoutProgressAsync();
        await RetryRefusedAsync();
        await RetryRanToolsAsync();
        await NotTheSessionAsync();
        await RefusalAnswersNothingAsync();
        await NewConversationMeanwhileAsync();
        await SettingsChangedMeanwhileAsync();
        await HandoffOnceAsync();
        await RetryCarriesFilesAsync();
    }

    // A file the person sent goes by link, and a turn sent again in a new session names it again, from the message as
    // saved.
    private static async Task RetryCarriesFilesAsync()
    {
        await using var rig = await Rig.StartAsync();
        string? bad = null;
        rig.Hermes.Script = seen => { bad ??= seen.Session; return seen.Session == bad ? Refused(400) : HermesChecks.FakeHermes.DefaultReply; };
        rig.Hermes.SessionMessages = session => session == bad ? NoToolRows : null;
        var pdf = new byte[] { 0x25, 0x50, 0x44, 0x46, 1, 2, 3 };
        var (turns, replies) = (rig.Hermes.Turns, rig.Replies);
        await rig.Backend.SendAsync(Chat, new MessageLink.Core.Services.AttachmentFile("notes.pdf", "application/pdf", pdf.Length, _ => Task.FromResult<Stream>(new MemoryStream(pdf))), caption: "read this SKUA");
        await Settled(rig, turns + 2, replies + 2);
        var id = rig.Backend.Threads.ListFiles().Single().Id;
        var expected = "read this SKUA\n\n" + HermesBackend.FilesLead + "\n" + $$"""[{"name":"notes.pdf","type":"application/pdf","bytes":7,"command":"ml-report --get {{id}}"}]""";
        var sent = Turns(rig)[^2..];
        Check(PromptOf(sent[0]) == expected, "the first try: the caption, then the file's line: " + PromptOf(sent[0]));
        Check(sent[1].Session != bad && PromptOf(sent[1]) == expected, "the retry in the new session names the file again: " + PromptOf(sent[1]));
        Console.WriteLine("PASS Hermes restart: a turn with a file the person sent, sent again in a new session, names the file again with its command");
    }

    private static void ReadsTheStatus()
    {
        Check(HermesClient.ProviderStatus("HTTP 400: {\"detail\":\"Bad Request\"}") == 400 && HermesClient.ProviderStatus("HTTP 413") == 413
            && HermesClient.ProviderStatus("HTTP 422: x") == 422, "the status at the start of the summary");
        Check(HermesClient.ProviderStatus(null) is null && HermesClient.ProviderStatus("HTTP 40") is null && HermesClient.ProviderStatus("HTTP 4000: x") is null
            && HermesClient.ProviderStatus("HTTP 600: x") is null && HermesClient.ProviderStatus("Hermes can't reach the model provider. HTTP 400") is null
            && HermesClient.ProviderStatus("http 400: x") is null, "nothing else reads as a status");
        Check(HermesTurn.SessionFault("error", 400) && HermesTurn.SessionFault("error", 413) && HermesTurn.SessionFault("error", 422)
            && !HermesTurn.SessionFault("error", 401) && !HermesTurn.SessionFault("error", 429) && !HermesTurn.SessionFault("error", 500)
            && !HermesTurn.SessionFault("error", null) && !HermesTurn.SessionFault("stop", 400), "only 400, 413 and 422 in an error end");
        Console.WriteLine("PASS Hermes restart: a failed turn's provider status is read from \"HTTP nnn\" alone, and only 400, 413 and 422 count against the session");
    }

    private static HermesChecks.Seen[] Turns(Rig rig) => rig.Hermes.Starts;
    private static string PromptOf(HermesChecks.Seen seen) => JsonNode.Parse(seen.Body)!["input"]!.GetValue<string>();

    /// <summary>The handoff read strictly: the lead, one JSON line of from, at and text, then what follows. Null when
    /// the prompt carries none.</summary>
    private static (IReadOnlyList<(string From, string Text)> Items, string After)? Handoff(string prompt)
    {
        if (!prompt.StartsWith(HermesBackend.HandoffLead + "\n", StringComparison.Ordinal)) return null;
        var rest = prompt[(HermesBackend.HandoffLead.Length + 1)..];
        var end = rest.IndexOf('\n');
        Check(end > 0, "the handoff's JSON line ends");
        var items = JsonNode.Parse(rest[..end])!.AsArray().Select(item =>
        {
            var o = item!.AsObject();
            Check(o.Count == 3 && o["at"]!.GetValue<string>().EndsWith('Z'), "each handoff item has from, at and text");
            return (o["from"]!.GetValue<string>(), o["text"]!.GetValue<string>());
        }).ToArray();
        return (items, rest[(end + 1)..]);
    }

    private static async Task Settled(Rig rig, int turns, int replies)
    {
        await Until(() => rig.Hermes.Turns == turns, $"{turns} turns");
        await Until(() => rig.Replies == replies, $"{replies} replies");
    }

    private static Task Line(Rig rig, string text) =>
        Until(async () => (await rig.MessagesAsync()).Any(m => m.Type == "system" && m.Text == text), "the line: " + text);

    /// <summary>The thread after the person's last message, as (type, text).</summary>
    private static async Task<(string? Type, string? Text)[]> After(Rig rig)
    {
        var messages = await rig.MessagesAsync();
        var mine = messages.Last(m => m.IsOutgoing);
        return [.. messages.SkipWhile(m => m.Id != mine.Id).Skip(1).Select(m => (m.Type, m.Text))];
    }

    // The session fails at its first model call and Hermes's record shows no tool: a new session, the restarted line,
    // the handoff since the last New conversation, and the same message sent once more there with its reports.
    private static async Task RestartsAndRetriesAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.TurnAsync("before the reset GANNET");
        await rig.Backend.NewConversationAsync(Chat);
        Check(await rig.TurnAsync("earlier question KESTREL") == "earlier question KESTREL", "a first turn that worked");
        string? bad = null;
        rig.Hermes.Script = seen => { bad ??= seen.Session; return seen.Session == bad ? Refused(400) : HermesChecks.FakeHermes.DefaultReply; };
        rig.Hermes.SessionMessages = session => session == bad ? NoToolRows : null;
        await rig.DeliverAsync("report while away PLOVER");
        var turns = rig.Hermes.Turns;
        var replies = rig.Replies;
        await rig.Backend.SendTextAsync(Chat, "the stuck one OSPREY");
        await Settled(rig, turns + 2, replies + 2);
        var sent = Turns(rig)[^2..];
        Check(sent[0].Session == bad && sent[1].Session is { Length: > 0 } fresh && fresh != bad, "the retry went to a new session");
        Check(PromptOf(sent[0]).EndsWith("the stuck one OSPREY", StringComparison.Ordinal) && Handoff(PromptOf(sent[0])) is null, "the first try carried no handoff");
        var handoff = Handoff(PromptOf(sent[1]))!.Value;
        Check(handoff.Items.SequenceEqual([("owner", "earlier question KESTREL"), ("hermes", "Hello there")]),
            "the handoff holds the exchange since New conversation, oldest first, and not the message being sent again: " + string.Join(" | ", handoff.Items));
        var reports = Read(handoff.After);
        Check(reports is { } r && r.Reports.Single().Text == "report while away PLOVER" && r.Owner == "the stuck one OSPREY",
            "the report the failed try carried goes again, after the handoff, then the person's text");
        var messages = await rig.MessagesAsync();
        Check(messages.Last(m => m.IsOutgoing) is { Text: "the stuck one OSPREY", Delivery.SendState: "SUCCESS" }, "the message once, sent");
        var tail = await After(rig);
        Check(tail.SequenceEqual([("system", HermesBackend.ConversationRestarted), ((string?)null, "Hello there")]), "the restarted line, then the reply: " + string.Join(" | ", tail));
        Check(!messages.Any(m => m.Text?.Contains("FAILCOPY") == true) && !messages.Any(m => m.Text == "Hermes couldn't finish its reply."), "Hermes's failure text never shows");
        var log = rig.AllLogs();
        Check(log.Contains($"hermes session_restarted profile={HermesBackend.Tag("mltest")} status=400 retry=yes") && log.Contains("status=400"), "the restart in the log");
        Check(!log.Contains("OSPREY") && !log.Contains("KESTREL") && !log.Contains("PLOVER") && !log.Contains("BODYWORDS") && !log.Contains("FAILCOPY"), "no text in the log");
        Check(await rig.TurnAsync("after it") == "after it", "once Hermes took the retry, the handoff and the report are answered");
        Check(Turns(rig)[^1].Session == sent[1].Session, "and the thread stays in the new session");
        Console.WriteLine("PASS Hermes restart: a session refused with HTTP 400 before any tool moves to a new one with the restarted line and a handoff of the exchange since New conversation, and the message goes once more there with its reports; Hermes's failure text never shows");
    }

    // The stream showed a tool: a new session and the restarted line, but the message is not sent again; the person
    // is asked to.
    private static async Task ToolsRanAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.TurnAsync("first SANDERLING");
        rig.Hermes.Script = _ => Refused(400, tools: true);
        var turns = rig.Hermes.Turns;
        await rig.Backend.SendTextAsync(Chat, "look this up TURNSTONE");
        await Line(rig, HermesBackend.SendAgain);
        Check(rig.Hermes.Turns == turns + 1, "not sent again: the turn ran a tool");
        Check((await rig.MessagesAsync()).Last(m => m.IsOutgoing) is { Text: "look this up TURNSTONE", Delivery.SendState: "SUCCESS" }, "the message stays, sent: Hermes took it");
        var tail = await After(rig);
        Check(tail.SequenceEqual([("system", HermesBackend.ConversationRestarted), ("system", HermesBackend.SendAgain)]), "the restarted line, then the ask: " + string.Join(" | ", tail));
        Check(rig.AllLogs().Contains("status=400 retry=no"), "the restart in the log, without a retry");
        var bad = Turns(rig)[^1].Session;
        rig.Hermes.Script = null;
        var prompt = await rig.TurnAsync("look this up TURNSTONE");
        Check(Turns(rig)[^1].Session != bad, "the person's next message goes to the new session");
        var handoff = Handoff(prompt)!.Value;
        Check(handoff.Items.SequenceEqual([("owner", "first SANDERLING"), ("hermes", "Hello there")]) && handoff.After == HermesBackend.ReportsTail + "\nlook this up TURNSTONE",
            "with the handoff (the failed message left out), the tail and the person's text");
        Check(await rig.TurnAsync("then") == "then", "answered once Hermes took it");
        Console.WriteLine("PASS Hermes restart: a refusal after a tool ran moves to a new session but never sends the message again; it asks the person to, and the next message carries the handoff");
    }

    // No tool progress on the stream (a Hermes can turn it off), and Hermes's record shows a tool call, or can't be
    // read: never sent again.
    private static async Task ToolsWithoutProgressAsync()
    {
        foreach (var record in new[] { ToolRows, null, """{"object":"list","data":[{"role":"user"}]}""" })
        {
            await using var rig = await Rig.StartAsync();
            await rig.TurnAsync("before");
            rig.Hermes.Script = _ => Refused(400);
            rig.Hermes.SessionMessages = _ => record;
            var turns = rig.Hermes.Turns;
            await rig.Backend.SendTextAsync(Chat, "quiet tools");
            await Line(rig, HermesBackend.SendAgain);
            Check(rig.Hermes.Turns == turns + 1 && rig.Hermes.Requests.Any(r => r.Path.EndsWith("/messages", StringComparison.Ordinal)),
                $"asked Hermes's record and sent nothing again ({(record is null ? "no record" : record == ToolRows ? "a tool call" : "unnumbered rows")})");
            Check((await After(rig)).SequenceEqual([("system", HermesBackend.ConversationRestarted), ("system", HermesBackend.SendAgain)]), "restarted, and the ask");
        }
        Console.WriteLine("PASS Hermes restart: without tool progress, a turn is sent again only when Hermes's own record shows no tool call; a tool call, no record or rows it didn't number mean no retry");
    }

    // The retry is refused the same way before any tool: the message is what Hermes can't take. It stops there, marked
    // not sent, and the thread moves off that session too, without a second line.
    private static async Task RetryRefusedAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.TurnAsync("before");
        rig.Hermes.Script = _ => Refused(400);
        rig.Hermes.SessionMessages = _ => NoToolRows;
        var turns = rig.Hermes.Turns;
        var replies = rig.Replies;
        await rig.Backend.SendTextAsync(Chat, "unanswerable");
        await Settled(rig, turns + 2, replies + 2);
        await Line(rig, HermesBackend.NotAnswered);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(rig.Hermes.Turns == turns + 2, "sent once more, never twice");
        var messages = await rig.MessagesAsync();
        Check(messages.Last(m => m.IsOutgoing) is { Text: "unanswerable", Delivery.SendState: "FAILED" }, "marked not sent");
        Check(messages.Count(m => m.Text == HermesBackend.ConversationRestarted) == 1 && !messages.Any(m => m.Text?.Contains("FAILCOPY") == true), "one restarted line, no failure text");
        var sessions = Turns(rig)[^2..].Select(t => t.Session).ToArray();
        rig.Hermes.Script = null;
        var prompt = await rig.TurnAsync("next");
        Check(!sessions.Contains(Turns(rig)[^1].Session) && Handoff(prompt)?.Items.SequenceEqual([("owner", "before"), ("hermes", "Hello there")]) == true,
            "the next message goes to a third session, with the handoff and without the refused message");
        Console.WriteLine("PASS Hermes restart: a retry refused the same way stops there, the message marked not sent, and the next message starts clean with the handoff");
    }

    // The first try failed before any tool, the retry ran one and was then refused: Hermes took it, so it stays sent
    // and the person is asked.
    private static async Task RetryRanToolsAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.TurnAsync("before");
        string? bad = null;
        rig.Hermes.Script = seen => { bad ??= seen.Session; return seen.Session == bad ? Refused(400) : Refused(400, tools: true); };
        rig.Hermes.SessionMessages = _ => NoToolRows;
        var turns = rig.Hermes.Turns;
        await rig.Backend.SendTextAsync(Chat, "half done");
        await Line(rig, HermesBackend.SendAgain);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(rig.Hermes.Turns == turns + 2, "the retry, and nothing after it");
        var messages = await rig.MessagesAsync();
        Check(messages.Last(m => m.IsOutgoing) is { Text: "half done", Delivery.SendState: "SUCCESS" }, "stays sent: the retry was taken");
        Check((await After(rig)).SequenceEqual([("system", HermesBackend.ConversationRestarted), ("system", HermesBackend.SendAgain)]), "one restarted line, then the ask");
        var sessions = Turns(rig)[^2..].Select(t => t.Session).ToArray();
        rig.Hermes.Script = null;
        await rig.TurnAsync("next");
        Check(!sessions.Contains(Turns(rig)[^1].Session), "the next message leaves the retry's session too");
        Console.WriteLine("PASS Hermes restart: a retry that ran a tool and was refused stays sent, asks the person, and the next message starts in a new session");
    }

    // Statuses that aren't the session's fault (a limit, a key, an outage) leave the session alone: the
    // couldn't-finish line.
    private static async Task NotTheSessionAsync()
    {
        foreach (var status in new[] { 429, 401, 500 })
        {
            await using var rig = await Rig.StartAsync();
            await rig.TurnAsync("before");
            var session = Turns(rig)[^1].Session;
            rig.Hermes.Script = _ => Refused(status);
            rig.Hermes.SessionMessages = _ => NoToolRows;
            await rig.TurnAsync("try " + status);
            await Line(rig, "Hermes couldn't finish its reply.");
            var messages = await rig.MessagesAsync();
            Check(!messages.Any(m => m.Text == HermesBackend.ConversationRestarted), $"{status}: no restart");
            rig.Hermes.Script = null;
            await rig.TurnAsync("next");
            Check(Turns(rig)[^1].Session == session && !rig.AllLogs().Contains("session_restarted"), $"{status}: the same session goes on");
        }
        Console.WriteLine("PASS Hermes restart: HTTP 429, 401 and 500 leave the session alone and say Hermes couldn't finish, as before");
    }

    // A refused run answers nothing: the retry carries the report again, and when both tries fail, the handoff and the
    // report wait for the next message.
    private static async Task RefusalAnswersNothingAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.TurnAsync("before");
        string? bad = null;
        rig.Hermes.Script = seen => { bad ??= seen.Session; return seen.Session == bad ? Refused(400) : HermesChecks.FakeHermes.DefaultReply; };
        rig.Hermes.SessionMessages = _ => NoToolRows;
        await rig.DeliverAsync("kept report DUNLIN");
        var turns = rig.Hermes.Turns;
        var replies = rig.Replies;
        await rig.Backend.SendTextAsync(Chat, "plain");
        await Settled(rig, turns + 2, replies + 2);
        var messages = await rig.MessagesAsync();
        Check(!messages.Any(m => m.Text == "Hermes couldn't finish its reply."), "nothing said of the failed try");
        Check(messages.TakeLast(2).Select(m => (m.Type, m.Text)).SequenceEqual([("system", HermesBackend.ConversationRestarted), ((string?)null, "Hello there")]),
            "the restarted line and the retry's reply");
        Check(Read(Handoff(PromptOf(Turns(rig)[^1]))!.Value.After)?.Reports.Single().Text == "kept report DUNLIN", "the failed try answered nothing: the retry carries the report");

        // Both tries fail: the handoff and the report wait for the next message.
        await using var both = await Rig.StartAsync();
        await both.TurnAsync("before");
        both.Hermes.Script = _ => Refused(400);
        both.Hermes.SessionMessages = _ => NoToolRows;
        await both.DeliverAsync("waiting report CURLEW");
        await both.Backend.SendTextAsync(Chat, "twice");
        await Line(both, HermesBackend.NotAnswered);
        both.Hermes.Script = null;
        var next = Handoff(await both.TurnAsync("then"));
        Check(next is { } n && n.Items.SequenceEqual([("owner", "before"), ("hermes", "Hello there")]) && Read(n.After)?.Reports.Single().Text == "waiting report CURLEW",
            "the next message carries the handoff and the report");
        Console.WriteLine("PASS Hermes restart: a refused run answers neither the handoff nor a report, so the retry or the next message carries them");
    }

    // New conversation while the turn was out: the refusal belongs to the old conversation. Nothing moves and nothing
    // is sent again.
    private static async Task NewConversationMeanwhileAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.TurnAsync("before");
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.HoldBeforeEnd = hold;
        rig.Hermes.Script = _ => Refused(400, hold: true);
        rig.Hermes.SessionMessages = _ => NoToolRows;
        var turns = rig.Hermes.Turns;
        var replies = rig.Replies;
        await rig.Backend.SendTextAsync(Chat, "old conversation");
        await Until(() => rig.Hermes.Turns == turns + 1, "the turn out");
        await rig.Backend.NewConversationAsync(Chat);
        hold.SetResult();
        await Until(() => rig.Replies == replies + 1, "the refusal");
        await Line(rig, "Hermes couldn't finish its reply.");
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(rig.Hermes.Turns == turns + 1 && !rig.AllLogs().Contains("session_restarted"), "not sent into the new conversation, no restart");
        Check(!(await rig.MessagesAsync()).Any(m => m.Text == HermesBackend.ConversationRestarted), "no restarted line");
        rig.Hermes.HoldBeforeEnd = null;
        rig.Hermes.Script = null;
        Check(await rig.TurnAsync("fresh") == "fresh", "the new conversation's first message carries no handoff");
        Console.WriteLine("PASS Hermes restart: a refusal that arrives after New conversation leaves the new conversation alone and sends nothing again");
    }

    // The settings changed while the turn was out (another key, another Hermes): the turn no longer speaks for the
    // thread. Nothing moves.
    private static async Task SettingsChangedMeanwhileAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.TurnAsync("before");
        var session = Turns(rig)[^1].Session;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.HoldBeforeEnd = hold;
        rig.Hermes.Script = _ => Refused(400, hold: true);
        rig.Hermes.SessionMessages = _ => NoToolRows;
        var turns = rig.Hermes.Turns;
        var replies = rig.Replies;
        await rig.Backend.SendTextAsync(Chat, "under the old settings");
        await Until(() => rig.Hermes.Turns == turns + 1, "the turn out");
        rig.Hermes.Keys["mltest"] = "key-two";
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-two")]);
        hold.SetResult();
        await Until(() => rig.Replies == replies + 1, "the refusal");
        await Line(rig, "Hermes couldn't finish its reply.");
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(rig.Hermes.Turns == turns + 1 && !rig.AllLogs().Contains("session_restarted"), "nothing sent again with the old settings, no restart");
        rig.Hermes.HoldBeforeEnd = null;
        rig.Hermes.Script = null;
        await rig.TurnAsync("next");
        Check(Turns(rig)[^1].Session == session, "the session stays");
        Console.WriteLine("PASS Hermes restart: a refusal that arrives after the settings changed moves nothing and sends nothing again");
    }

    // Two messages sent at once after a restart: only one carries the handoff.
    private static async Task HandoffOnceAsync()
    {
        await using var rig = await Rig.StartAsync(TimeSpan.FromMilliseconds(100));
        await rig.TurnAsync("before");
        rig.Hermes.Script = _ => Refused(400, tools: true);
        await rig.Backend.SendTextAsync(Chat, "ran a tool");
        await Line(rig, HermesBackend.SendAgain);
        rig.Hermes.Script = null;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.HoldTurn = hold;
        var turns = rig.Hermes.Turns;
        var replies = rig.Replies;
        await rig.Backend.SendTextAsync(Chat, "one");
        await rig.Backend.SendTextAsync(Chat, "two");
        await Until(() => rig.Hermes.Turns == turns + 2, "both out");
        hold.SetResult();
        rig.Hermes.HoldTurn = null;
        await Until(() => rig.Replies == replies + 2, "both replies");
        var prompts = Turns(rig)[^2..].Select(PromptOf).ToArray();
        Check(prompts.Count(p => Handoff(p) is not null) == 1 && prompts.Count(p => p is "one" or "two") == 1, "exactly one carries the handoff");
        Check(await rig.TurnAsync("three") == "three", "and once taken it is answered");
        Console.WriteLine("PASS Hermes restart: of two messages sent at once after a restart, only one carries the handoff");
    }
}
