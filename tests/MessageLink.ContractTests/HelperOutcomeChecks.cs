using MessageLink.App.Services.Helpers;

// What the helper transport says became of a call someone else would see, with no backend involved: never begun,
// refused, or written with its outcome unknown. Over a stand-in helper (FakeHelper); no process or account is involved.
internal static class HelperOutcomeChecks
{
    public static async Task RunAsync()
    {
        await AnsweredAsync();
        await TransportAsync();
        await ClosedWhileQueuedAsync();
        Reasons();
        Worded();
        Console.WriteLine("PASS A helper call someone would see is unwritten, refused or unknown, as the transport alone decides");
    }

    // The helper's answer: a listed refusal did nothing; a code the helper can answer after acting, or any it does not
    // list, may have happened; one that says the call never began did nothing.
    private static async Task AnsweredAsync()
    {
        var process = new FakeHelperProcess((_, parameters, _) => throw new InvalidOperationException(parameters.GetProperty("code").GetString()));
        await using var helper = HelperConnection.Over(process, "outcome-helper");
        Check(await OutcomeAsync(helper, "ui.sendText", "send_rejected") == HelperOutcome.Refused, "a listed refusal");
        Check(await OutcomeAsync(helper, "ui.sendText", "send_failed") == HelperOutcome.Unknown, "a failed send");
        Check(await OutcomeAsync(helper, "ui.react", "upstream prose") == HelperOutcome.Unknown, "text that is not a code");
        Check(await OutcomeAsync(helper, "ui.sendText", "request_cancelled") == HelperOutcome.Unwritten, "a call the helper never began");
        // The same code can mean nothing happened for one method and may have happened for another.
        Check(await OutcomeAsync(helper, "ui.sendText", "authentication_required") == HelperOutcome.Refused, "a sign-in refusal before a send");
        Check(await OutcomeAsync(helper, "ui.deleteMessage", "authentication_required") == HelperOutcome.Unknown, "a sign-in refusal after a delete");
    }

    // The transport's own failures: a helper already closed never sees the call; one that stops after the call was
    // written leaves it unknown.
    private static async Task TransportAsync()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new FakeHelperProcess(async (_, _, token) => { asked.TrySetResult(); await Task.Delay(Timeout.Infinite, token); return null; });
        var helper = HelperConnection.Over(process, "outcome-helper");
        var written = helper.CallAsync("ui.sendText", new { code = "" }, CancellationToken.None);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        process.Kill();
        Check(await FailureAsync(written) is HelperTransportException { Outcome: HelperOutcome.Unknown } failure && HelperFailure.MayHaveHappened(failure),
            "a helper that stopped after the call was written");
        await helper.DisposeAsync();
        Check(await FailureAsync(helper.CallAsync("ui.sendText", new { code = "" }, CancellationToken.None)) is HelperTransportException { Outcome: HelperOutcome.Unwritten },
            "a call on a helper already closed");
    }

    // A call still waiting for its turn to write when its helper is closed was never made, and says so rather than
    // reading as a cancellation nobody asked for; the one whose frame had begun is unknown.
    private static async Task ClosedWhileQueuedAsync()
    {
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new HelperRequests(async (_, token) => { writing.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }, () => { });
        var first = requests.CallAsync("ui.sendText", null, CancellationToken.None);
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = requests.CallAsync("ui.sendText", null, CancellationToken.None);
        Check(!queued.IsCompleted, "the second call waits for the first one's write");
        requests.Close();
        Check(await FailureAsync(queued) is HelperTransportException { Outcome: HelperOutcome.Unwritten }, "a call queued behind a closed helper");
        Check(HelperFailure.MayHaveHappened(await FailureAsync(first) ?? new Exception()), "a call whose frame had begun");
        // The caller's own cancellation is still a cancellation.
        using var given = new CancellationTokenSource();
        given.Cancel();
        Check(await FailureAsync(new HelperRequests((_, _) => Task.CompletedTask, () => { }).CallAsync("ui.sendText", null, given.Token)) is OperationCanceledException,
            "a call its caller gave up before it began");
    }

    // The one word a failure is logged and read by, for every helper service: a fixed code as it is, anything else as a
    // fixed word naming its kind, never its text.
    private static void Reasons()
    {
        Check(HelperFailure.Reason(HelperConnection.Answered("ui.sendText", "pair_refused_3_32")) == "pair_refused_3_32", "a code with digits");
        Check(HelperFailure.Reason(new InvalidOperationException("session_gone")) == "session_gone", "the app's own code");
        Check(HelperFailure.Reason(HelperConnection.Answered("ui.sendText", HelperErrorCodes.Sanitize("Instagram said: no"))) == nameof(HelperErrorException),
            "a helper answer that was not a code");
        Check(HelperFailure.Reason(new InvalidOperationException("The requested operation requires an element of type 'Number'.")) == nameof(InvalidOperationException),
            "prose in an InvalidOperationException");
        Check(HelperFailure.Reason(new InvalidOperationException(new string('a', 41))) == nameof(InvalidOperationException), "a word past the length cap");
        Check(HelperFailure.Reason(new InvalidOperationException("")) == nameof(InvalidOperationException), "an empty message");
        Check(HelperFailure.Reason(new IOException("session_expired")) == nameof(IOException), "a code-shaped message of another kind");
        Check(HelperFailure.Reason(new OperationCanceledException()) == "cancelled", "a cancellation");
        Check(HelperFailure.Reason(new System.ComponentModel.Win32Exception(2, @"C:\private\path")) == "win32_2", "a start Windows refused");
        Check(HelperFailure.Reason(new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unavailable, $"Synthetic.")) == "backend_unavailable",
            "a backend failure");
    }

    // The one step from what became of a call to what a person is told: never begun is not sent in its own words, a
    // refusal is not sent in the code's words, anything else may have happened.
    private static void Worded()
    {
        static MessageLink.Core.Services.Sentence Words(string code) => code switch
        {
            "send_rejected" => MessageLink.Core.Services.Sentence.Of("code send_rejected"),
            "send_failed" => MessageLink.Core.Services.Sentence.Of("code send_failed"),
            "request_cancelled" => MessageLink.Core.Services.Sentence.Of("code request_cancelled"),
            "" => MessageLink.Core.Services.Sentence.Of("code "),
            _ => MessageLink.Core.Services.Sentence.Of("other"),
        };
        var notStarted = MessageLink.Core.Services.Sentence.Of("not started");
        var refused = HelperFailure.Failed(HelperConnection.Answered("ui.sendText", "send_rejected"), Words, notStarted: notStarted);
        Check(!refused.OutcomeUnknown && refused.Message == "code send_rejected", "a refusal");
        var unknown = HelperFailure.Failed(HelperConnection.Answered("ui.sendText", "send_failed"), Words, _ => MessageLink.Core.Services.Sentence.Of("unknown"), notStarted);
        Check(unknown.OutcomeUnknown && unknown.Message == "unknown", "an unknown outcome in its own words");
        Check(HelperFailure.Failed(HelperConnection.Answered("ui.sendText", "send_failed"), Words) is { OutcomeUnknown: true, Message: "code send_failed" },
            "an unknown outcome in the code's words");
        Check(HelperFailure.Failed(HelperTransportException.Unwritten(), Words, notStarted: notStarted) is { OutcomeUnknown: false, Message: "not started" },
            "a call that never began");
        Check(HelperFailure.Failed(HelperConnection.Answered("ui.sendText", "request_cancelled"), Words) is { OutcomeUnknown: false, Message: "code request_cancelled" },
            "a call the helper never began, worded by its code");
        // Only the helper's own answer has a code to word; the app's own InvalidOperationException is worded as none.
        Check(HelperFailure.Failed(new InvalidOperationException("send_rejected"), Words) is { OutcomeUnknown: true, Message: "code " }, "a failure that is not the helper's");
    }

    private static async Task<HelperOutcome?> OutcomeAsync(HelperConnection helper, string method, string code) =>
        await FailureAsync(helper.CallAsync(method, new { code }, CancellationToken.None)) is { } failure ? HelperFailure.Outcome(failure) : null;

    private static async Task<Exception?> FailureAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); return null; }
        catch (TimeoutException) { throw new Exception("Helper outcome: a call never finished"); }
        catch (Exception failure) { return failure; }
    }

    private static void Check(bool condition, string what) { if (!condition) throw new Exception("Helper outcome regression: " + what); }
}
