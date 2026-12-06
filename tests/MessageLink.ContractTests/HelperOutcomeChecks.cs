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
