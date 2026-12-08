using System.Runtime.CompilerServices;
using MessageLink.App.Services.Hermes;

// A Hermes turn's outcome (HermesTurn), at its own interface: run events in, the steps and the outcome out, with no
// backend, store or network. HermesChecks, HermesRunChecks and HermesTurnReportChecks (HermesRestartChecks) stay the
// end-to-end gate over a fake Hermes; this is the table of ways a turn ends.
internal static class HermesTurnChecks
{
    public static void Run()
    {
        Replies();
        CutOff();
        Narration();
        AdmissionConflict();
        ApprovalMidTurn();
        Restarts();
        Uncertain();
        StoredWords();
        Console.WriteLine("PASS Hermes turn: a reply streams and ends done, whole from the end's output; ended early, stopped, restarted, lost, failed and admission-conflict ends say so; what the turn carried is answered only on evidence; words before a tool are dropped when it starts; an approval closes the reply before it; a session fault restarts once and retries only a turn that certainly ran no tool; an uncertain send is never sent again; message states are saved with the same words as before");
    }

    // The words threads are saved with stay exactly those, "unknown" included, so no file needs a migration; any
    // other word is refused.
    private static void StoredWords()
    {
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        (HermesMessageState State, string Word)[] words =
        [
            (HermesMessageState.Sent, "sent"), (HermesMessageState.Failed, "failed"), (HermesMessageState.Unknown, "unknown"),
            (HermesMessageState.Streaming, "streaming"), (HermesMessageState.Done, "done"), (HermesMessageState.Interrupted, "interrupted"),
        ];
        foreach (var (state, word) in words)
        {
            var saved = System.Text.Json.JsonSerializer.Serialize(new HermesStoredMessage("m", DateTimeOffset.UnixEpoch, false, null, State: state), json);
            Check(saved.Contains($"\"state\":\"{word}\"", StringComparison.Ordinal), $"{state} saved as {word}");
            Check(System.Text.Json.JsonSerializer.Deserialize<HermesStoredMessage>(saved, json)!.State == state, $"{word} read back");
        }
        Check(System.Text.Json.JsonSerializer.Deserialize<HermesStoredMessage>("""{"id":"m","at":"2026-11-01T00:00:00Z","outgoing":true}""", json)!.State == HermesMessageState.Sent,
            "a message saved without a state is sent");
        var refused = false;
        try { System.Text.Json.JsonSerializer.Deserialize<HermesStoredMessage>("""{"id":"m","at":"2026-11-01T00:00:00Z","outgoing":true,"state":"Sent"}""", json); }
        catch (System.Text.Json.JsonException) { refused = true; }
        Check(refused, "a word never saved is refused");
        // A run's state and a held request's answer go with the message, and a file saved before either reads them as
        // none.
        var running = new HermesStoredMessage("m", DateTimeOffset.UnixEpoch, true, "hi", Run: new("run_1", "r", 4, 7, true, false, true),
            Hold: new("run_1", "prompt-1", 2));
        var back = System.Text.Json.JsonSerializer.Deserialize<HermesStoredMessage>(System.Text.Json.JsonSerializer.Serialize(running, json), json)!;
        Check(back.Run == running.Run && back.Hold == running.Hold, "a run and a hold read back as saved");
        Check(System.Text.Json.JsonSerializer.Deserialize<HermesStoredMessage>("""{"id":"m","at":"2026-11-01T00:00:00Z","outgoing":true}""", json) is { Run: null, Hold: null },
            "an older message has neither");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesTurnChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static HermesDelta D(string text) => new(text);
    private static HermesProgress P(string status = "") => new(status);
    private static HermesApprovalRequest A() => new("run", "req", null, "ls", null, TimeSpan.FromMinutes(5), false);
    private static HermesFinished End(string reason, string? error = null, int? status = null, string? output = null) => new(reason, error, status, output);

    // Folds the pieces; when the end blames the session, asks the record (`record`) and takes the restart as made
    // unless `moved` says it wasn't.
    private static (TurnStep[] Steps, TurnRestart? Plan, TurnOutcome Outcome, HermesTurn Turn) Fold(HermesStreamEvent[] pieces, bool carried = true,
        bool retrying = false, bool? record = false, bool moved = true, string? soFar = null, bool stopAsked = false)
    {
        var turn = new HermesTurn(carried, retrying, soFar);
        var steps = pieces.Select(turn.Take).ToArray();
        var plan = turn.Restart(turn.AsksRecord ? record : null);
        return (steps, plan, turn.End(restarted: plan is not null && moved, stopAsked), turn);
    }

    private static void Replies()
    {
        var (steps, plan, outcome, turn) = Fold([D("Hel"), D("lo "), D("there"), End("stop")]);
        Check(steps[0] is { Took: true, Action: TurnAction.ReplyStarted, Text: null }, "the first piece starts the reply and is evidence");
        Check(steps[1] is { Took: false, Action: TurnAction.ReplyGrew } && !steps[2].Took, "answered once");
        Check(plan is null && outcome is { Reply: { Text: "Hello there", State: HermesMessageState.Done }, Prompt: null, Note: null, Retry: false, Took: false },
            "a whole reply: done, nothing said");
        Check(turn.Finish == "stop" && turn.Chars == "Hello there".Length, "logged as it ended");
        var filling = new HermesTurn(false, false);
        filling.Take(D("  Hel"));
        Check(filling.ReplySoFar == "Hel", "the reply so far, without the leading space");
        filling.Take(D("lo"));
        Check(filling.ReplySoFar == "Hello", "grown");
        (_, _, outcome, _) = Fold([End("stop", output: "Hi")]);
        Check(outcome is { Took: true, Reply: { Text: "Hi", State: HermesMessageState.Done } }, "an end with its output and no pieces: the whole reply, answered");
        (_, _, outcome, _) = Fold([D("Hi"), End("stop")], carried: false);
        Check(!outcome.Took, "nothing carried, nothing answered");

        // Hermes's own copy of the reply replaces what streamed: a gap in the events left it short.
        var gapped = new HermesTurn(true, false);
        gapped.Take(D("Hel"));
        gapped.Quiet();
        Check(gapped.Take(D("lo")) is { Action: TurnAction.None } && gapped.ReplySoFar == "Hel", "quiet: the words stop where they showed");
        gapped.Take(End("stop", output: "Hello there"));
        Check(gapped.End(false) is { Reply: { Text: "Hello there", State: HermesMessageState.Done } }, "the end's output, whole");

        // Followed again after this side restarted: quiet from the start, going on from what showed.
        (steps, _, outcome, _) = Fold([D(" more"), End("stop", output: "Before and more")], soFar: "Before");
        Check(steps[0] is { Took: true, Action: TurnAction.None } && outcome.Reply is { Text: "Before and more", State: HermesMessageState.Done }, "resumed: whole at the end");
        (_, _, outcome, _) = Fold([End("cancelled")], soFar: "Before");
        Check(outcome is { Reply: { Text: "Before", State: HermesMessageState.Interrupted }, Note: "Hermes stopped this reply." }, "resumed and stopped: what showed stays");

        // Tool progress is evidence, and its line is shown; an empty one is no line.
        (steps, _, _, _) = Fold([P("searching"), P(), D("x"), End("stop")]);
        Check(steps[0] is { Took: true, Action: TurnAction.Progress, Text: "searching" } && steps[1] is { Took: false, Text: null }, "progress");

        // A hard failure keeps what streamed and says it couldn't finish; a 500 is not the session's fault.
        (_, plan, outcome, _) = Fold([D("Partly"), End("error", null, 500)], carried: false);
        Check(plan is null && outcome is { Reply: { Text: "Partly", State: HermesMessageState.Interrupted }, Note: "Hermes couldn't finish its reply.", Prompt: null },
            "what came stays, and the end says it couldn't finish");
        (_, _, outcome, _) = Fold([End("error", null, 500)]);
        Check(outcome is { Took: false, Reply: null }, "a failure before any evidence answers nothing");
    }

    private static void CutOff()
    {
        var (_, _, outcome, _) = Fold([D("Half"), D(" a"), End("partial")]);
        Check(outcome is { Reply: { Text: "Half a", State: HermesMessageState.Interrupted }, Note: "Hermes stopped before finishing its reply." }, "ended early");
        (_, _, outcome, _) = Fold([End("partial", output: "Half")]);
        Check(outcome.Took, "an early end was taken");
        (_, _, outcome, _) = Fold([D("x"), End("cancelled")]);
        Check(outcome.Note == "Hermes stopped this reply.", "stopped in Hermes");
        (_, _, outcome, _) = Fold([D("x"), End("cancelled")], stopAsked: true);
        Check(outcome.Note == "You stopped this reply.", "stopped from the server's page");
        (_, _, outcome, _) = Fold([D("x"), End("restarted")]);
        Check(outcome is { Note: "Hermes restarted before it finished this reply.", Prompt: null, Reply.Text: "x" }, "Hermes restarted under it");
        (_, _, outcome, _) = Fold([D("x"), End("lost")]);
        Check(outcome is { Note: "Message Link couldn't get Hermes's answer.", Prompt: HermesMessageState.Unknown, Reply.State: HermesMessageState.Interrupted }, "lost: uncertain");
        (_, _, outcome, _) = Fold([]);
        Check(outcome is { Reply: null, Note: "Message Link couldn't get Hermes's answer.", Prompt: HermesMessageState.Unknown, Took: false }, "no end at all is lost");
    }

    private static void AdmissionConflict()
    {
        var (_, plan, outcome, _) = Fold([End("error", "admission_conflict")]);
        Check(plan is null && outcome is { Prompt: HermesMessageState.Failed, Note: "Hermes was busy with another message in this conversation. Send it again.", Reply: null, Took: false },
            "not taken: the prompt is marked not sent, nothing answered");
    }

    // Hermes's words before a tool are narration ("Let me check"): its end's output leaves them out, so they go when the
    // tool starts, and only the answer after it streams and stays.
    private static void Narration()
    {
        var (steps, _, outcome, turn) = Fold([D("Pendants d"), D("own? Let me check."), P("terminal: ping"), P(), D("All "), D("fine."), End("stop", output: "All fine.")]);
        Check(steps[2] is { Action: TurnAction.Progress, Text: "terminal: ping", Dropped: true }, "the words before the tool are dropped when it starts");
        Check(steps[3] is { Action: TurnAction.Progress, Dropped: false }, "nothing more to drop");
        Check(steps[4] is { Action: TurnAction.ReplyStarted } && turn.ReplySoFar == "All fine.", "the answer starts a reply of its own");
        Check(outcome.Reply is { Text: "All fine.", State: HermesMessageState.Done }, "the answer, done");
        Check(turn.Chars == "All fine.".Length && turn.Dropped == "Pendants down? Let me check.".Length, "the dropped words counted apart");
        (steps, _, outcome, _) = Fold([D("Let me look."), P("terminal: ls"), End("cancelled")]);
        Check(steps[1].Dropped && outcome is { Reply: null, Note: "Hermes stopped this reply." }, "stopped during the tool: nothing of the narration stays");
        (steps, _, _, _) = Fold([D("Let me run it."), P("terminal: rm"), A(), End("stop")]);
        Check(steps[2] is { Action: TurnAction.Approval, Text: null }, "a request after a tool has no reply left to close");
        (steps, _, outcome, _) = Fold([P("terminal: ls"), End("stop", output: "Done.")], soFar: "Before");
        Check(!steps[0].Dropped && outcome.Reply?.Text == "Done.", "followed again: what showed stays until the end's output");
    }

    private static void ApprovalMidTurn()
    {
        var (steps, _, outcome, turn) = Fold([D("Let me "), D("check."), A(), D("Done."), End("stop", output: "Done.")]);
        Check(steps[2] is { Action: TurnAction.Approval, Text: "Let me check.", Took: false }, "the reply before the request is closed whole");
        Check(steps[3] is { Action: TurnAction.ReplyStarted }, "what follows starts a new reply");
        Check(outcome.Reply is { Text: "Done.", State: HermesMessageState.Done } && turn.Chars == "Let me check.".Length + "Done.".Length, "both parts counted");
        (steps, _, _, _) = Fold([A(), End("stop")]);
        Check(steps[0] is { Action: TurnAction.Approval, Text: null, Took: true }, "a request with no reply before it is evidence");
        // A request is a tool, so a session fault after one never asks the record and never retries.
        var turnWithApproval = new HermesTurn(true, false);
        turnWithApproval.Take(A());
        turnWithApproval.Take(End("error", null, 400));
        Check(!turnWithApproval.AsksRecord && turnWithApproval.Restart(false) is { Retry: false, Marked: true }, "an approval counts as a tool");
    }

    private static void Restarts()
    {
        const string failure = "The provider rejected the request";
        // No tool and no text: the turn is sent again in the new session.
        var (_, plan, outcome, _) = Fold([End("error", null, 400)]);
        Check(plan is { Marked: true, Retry: true }, "restart with the line, and retry");
        Check(outcome is { Reply: null, Retry: true, Note: null, Prompt: null, Took: false }, "nothing said; nothing answered");
        (_, plan, outcome, _) = Fold([End("error", null, 413)]);
        Check(plan is { Retry: true } && outcome is { Reply: null, Retry: true }, "413 too");

        // The record says a tool ran, or can't say: the turn may have changed something, so it is never sent again by
        // itself.
        foreach (var record in new bool?[] { true, null })
        {
            (_, plan, outcome, _) = Fold([End("error", null, 422)], record: record);
            Check(plan is { Marked: true, Retry: false } && outcome is { Retry: false, Note: HermesBackend.SendAgain, Prompt: null, Took: true },
                $"record {record?.ToString() ?? "unsaid"}: person asked to send again, and the turn taken");
        }

        // Tool progress in the run: never asks the record, never retries.
        var (_, plan2, outcome2, turn) = Fold([P("web_extract"), End("error", null, 400)], record: false);
        Check(!turn.AsksRecord && plan2 is { Retry: false } && outcome2.Note == HermesBackend.SendAgain && outcome2.Reply is null, "progress: the person sends again");

        // The retry refused the same way, before any tool: the message itself is what Hermes can't take.
        (_, plan, outcome, _) = Fold([End("error", null, 400)], retrying: true);
        Check(plan is { Marked: false, Retry: false } && outcome is { Prompt: HermesMessageState.Failed, Note: HermesBackend.NotAnswered, Retry: false },
            "retry refused: no second line, marked not sent");

        // The restart found the turn no longer speaks for the thread (settings or session moved on): an ordinary failed
        // end.
        (_, plan, outcome, _) = Fold([D(failure), End("error", null, 400)], moved: false);
        Check(plan is not null && outcome is { Retry: false, Reply.Text: failure, Note: "Hermes couldn't finish its reply." }, "nothing moved: said as a failure");

        // Keys, limits and outages are not the session's fault.
        Check(!HermesTurn.SessionFault("error", 401) && !HermesTurn.SessionFault("error", 429) && !HermesTurn.SessionFault("stop", 400), "not a session fault");
    }

    private static void Uncertain()
    {
        Check(HermesTurn.Uncertain is { Prompt: HermesMessageState.Unknown, Note: "Hermes stopped answering. Your message may not have reached it.", Retry: false, Took: false },
            "uncertain: kept, said as unknown, never retried");
        Check(HermesTurn.Refused(HermesFailure.Unknown, answered: false) == HermesTurn.Uncertain, "an unknown outcome before the send answered is still uncertain, never a refusal");
        Check(HermesTurn.Refused(HermesFailure.Busy, answered: false) is { Prompt: null, Note: "Hermes is busy. Try again in a moment.", Retry: false }, "refused before the send answered");
        Check(HermesTurn.Refused(HermesFailure.KeyRejected, answered: true) is { Prompt: HermesMessageState.Failed, Note: "Hermes rejected this profile's API key. Change it in Settings. Your message wasn't delivered." },
            "refused after: marked not sent");
        // A turn is folded once.
        var turn = new HermesTurn(false, false);
        turn.End(false);
        var threw = false;
        try { turn.Take(D("late")); } catch (InvalidOperationException) { threw = true; }
        Check(threw, "nothing is taken after the end");
    }
}
