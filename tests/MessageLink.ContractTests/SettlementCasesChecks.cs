using System.Text.Json;
using MessageLink.Core.Services;
using MessageLink.Protocol;

// How the server's journal (ops.status) settles an operation whose answer was lost, case by case: OperationSettlement gives
// every verdict here, and the cases are written to Fixtures/settlement-cases.json, which the phone's SettlementCasesTest
// reads and answers with its own (Journal.kt). A change to either side's rule fails until both agree. Nothing is sent.
internal static class SettlementCasesChecks
{
    public static async Task RunAsync()
    {
        Cases();
        Reasons();
        await ScheduleAsync();
        Console.WriteLine("PASS Settlement cases: the journal's every state and error code settles as the shared table says, the server's words come only with a service's refusal, and a running operation is asked again until the last wait");
    }

    // state: the journal's (done, failed, running, unknown: no entry). error: a failed one's. result: a done one kept its answer.
    // verdict: done, failed, unknown, or waits (asked again on the caller's schedule).
    private sealed record ErrorRow(string Code, bool Done = false, bool OutcomeUnknown = false);
    private sealed record Case(string Name, string State, string Verdict, ErrorRow? Error = null, bool Result = false);

    private static readonly Case[] Table =
    [
        new("done, with the answer it kept", "done", "done", Result: true),
        new("done, with no answer kept", "done", "done"),
        new("still running", "running", "waits"),
        new("never heard of, or forgotten", "unknown", "unknown"),
        new("failed with no error", "failed", "unknown"),
        new("the service refused it", "failed", "failed", new(ProtocolErrorCodes.SendFailed)),
        new("the service is limiting changes", "failed", "failed", new("rate_limited")),
        new("the service couldn't be reached", "failed", "failed", new("unavailable")),
        new("the server stopped before it asked the service", "failed", "failed", new(ProtocolErrorCodes.Cancelled)),
        new("the request was not valid", "failed", "failed", new(ProtocolErrorCodes.InvalidRequest)),
        new("the account refused it", "failed", "failed", new(ProtocolErrorCodes.AccountFailed)),
        new("the service can't do it", "failed", "failed", new(ProtocolErrorCodes.NotSupported)),
        new("a first message is needed", "failed", "failed", new(ProtocolErrorCodes.FirstMessageRequired)),
        new("the server says it may have happened", "failed", "unknown", new(ProtocolErrorCodes.OutcomeUnknown)),
        new("a refusal that says it may have happened", "failed", "unknown", new(ProtocolErrorCodes.SendFailed, OutcomeUnknown: true)),
        new("the server's own failure", "failed", "unknown", new(ProtocolErrorCodes.Internal)),
        new("a code this build doesn't know", "failed", "unknown", new("some_new_code")),
        new("sent, and only what followed failed", "failed", "done", new(ProtocolErrorCodes.SendFailed, Done: true)),
        new("done, though the server's own failure followed", "failed", "done", new(ProtocolErrorCodes.Internal, Done: true)),
        new("done, though a service failure followed", "failed", "done", new("rate_limited", Done: true)),
        new("done, whatever the code", "failed", "done", new("some_new_code", Done: true)),
        new("done, though it says it may have happened", "failed", "done", new(ProtocolErrorCodes.OutcomeUnknown, Done: true)),
    ];

    private static OpStatus Status(Case item) => new(
        item.State switch { "done" => OpState.Done, "failed" => OpState.Failed, "running" => OpState.Running, _ => OpState.Unknown },
        item.Result ? ProtocolJson.ToElement(new SendReceipt("google-direct:cases", "m1")) : null,
        item.Error is { } error ? new ProtocolError(error.Code, $"Synthetic refusal", OutcomeUnknown: error.OutcomeUnknown, Done: error.Done) : null);

    private static string Verdict(Settlement said) => said.Word == JournalWord.Running ? "waits" : said.Verdict.ToString().ToLowerInvariant();

    private static void Cases()
    {
        foreach (var item in Table)
        {
            var said = OperationSettlement.Read(Status(item));
            Check(Verdict(said) == item.Verdict, $"\"{item.Name}\" settles {Verdict(said)}, the table says {item.Verdict}");
            if (item.Result) Check(said.ResultAs<SendReceipt>() is { PendingMessageId: "m1" }, $"\"{item.Name}\" lost the answer it kept");
        }
        var text = JsonSerializer.Serialize(new
        {
            about = "How the server's journal (ops.status) settles an operation whose answer was lost: the window's OperationSettlement and the phone's " +
                "Journal.kt give these verdicts, written by the harness's SettlementCasesChecks and read by the phone's SettlementCasesTest. state: the " +
                "journal's (unknown: it has no entry). verdict: done (it happened), failed (it certainly did not; never made again by itself), unknown " +
                "(it may have; never made again) or waits (asked again on the caller's schedule, unknown after the last).",
            cases = Table.Select(item => new
            {
                name = item.Name, state = item.State, verdict = item.Verdict,
                error = item.Error is { } error ? new { code = error.Code, done = error.Done, outcomeUnknown = error.OutcomeUnknown } : null,
                result = item.Result,
            }),
        }, FixtureFiles.Json);
        FixtureFiles.Written("settlement-cases.json", text, "MESSAGES_SETTLEMENT_CASES_FIXTURE_WRITE", "the shared settlement cases");
    }

    // The server's words come with a failure only where they were written to be shown: a send's or the service's own refusal.
    private static void Reasons()
    {
        static string? Reason(string code) => OperationSettlement.Read(new OpStatus(OpState.Failed, Error: new ProtocolError(code, $"Their words."))).Reason;
        foreach (var code in new[] { ProtocolErrorCodes.SendFailed, "rate_limited", "unavailable", "forbidden" })
            Check(Reason(code) == "Their words.", $"a {code} refusal lost the server's words");
        foreach (var code in new[] { ProtocolErrorCodes.Cancelled, ProtocolErrorCodes.InvalidRequest, ProtocolErrorCodes.AccountFailed, ProtocolErrorCodes.NotSupported })
            Check(Reason(code) is null, $"a {code} failure showed the server's words");
        Check(OperationSettlement.Read(new OpStatus(OpState.Failed, Error: new ProtocolError(ProtocolErrorCodes.SendFailed, $"Their words.", Done: true))).Reason is null,
            "a failure marked done had a reason");
    }

    // The caller's schedule: running and a journal that can't be reached are asked again; anything else is final.
    private static async Task ScheduleAsync()
    {
        TimeSpan[] waits = [TimeSpan.Zero, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)];
        var ok = new OpStatus(OpState.Done);
        async Task<(Settlement? Said, int Asked)> Settle(params OpStatus?[] answers)
        {
            var asked = 0;
            var said = await OperationSettlement.SettleAsync("op", (_, _) =>
            {
                var answer = asked < answers.Length ? answers[asked] : new OpStatus(OpState.Unknown);
                asked++;
                return answer is null ? Task.FromException<OpStatus>(new IOException("lost")) : Task.FromResult(answer);
            }, waits);
            return (said, asked);
        }

        var settled = await Settle(new OpStatus(OpState.Running), ok);
        Check(settled is { Said.Verdict: OperationVerdict.Done, Asked: 2 }, "a running operation was not asked again until it ended");
        settled = await Settle(null, ok);
        Check(settled is { Said.Verdict: OperationVerdict.Done, Asked: 2 }, "a journal that could not be reached was not asked again");
        settled = await Settle(new OpStatus(OpState.Running), new OpStatus(OpState.Running), new OpStatus(OpState.Running));
        Check(settled is { Said: { Word: JournalWord.Running, Verdict: OperationVerdict.Unknown }, Asked: 3 }, "still running after the last wait was not unknown");
        settled = await Settle(null, null, null);
        Check(settled is { Said: null, Asked: 3 }, "a journal never reached said something");
        settled = await Settle(new OpStatus(OpState.Unknown), ok);
        Check(settled is { Said.Word: JournalWord.NotHeardOf, Asked: 1 }, "an operation the journal never heard of was asked again");
        settled = await Settle(new OpStatus(OpState.Failed, Error: new ProtocolError(ProtocolErrorCodes.SendFailed, $"No.")), ok);
        Check(settled is { Said.Verdict: OperationVerdict.Failed, Asked: 1 }, "a failure was asked again");
    }

    private static void Check(bool value, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Settlement cases assertion failed at SettlementCasesChecks.cs:{line} {what}"); }
}
