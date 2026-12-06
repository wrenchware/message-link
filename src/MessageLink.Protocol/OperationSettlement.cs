using System.Text.Json;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.Protocol;

/// <summary>What the server's journal (<c>ops.status</c>) says of one operation, read once.</summary>
public enum JournalWord
{
    /// <summary>It happened: the journal kept its answer, or a failure the server marks done.</summary>
    Done,
    /// <summary>Certainly not done: the server or the service said no, or the server never asked the service.</summary>
    Failed,
    /// <summary>It may or may not have happened: a failure the server can't be sure of, its own failure, or one this
    /// build can't read.</summary>
    Uncertain,
    /// <summary>Still running: asked again on the caller's schedule.</summary>
    Running,
    /// <summary>No entry: never started, or forgotten (a restart, an entry over a day old).</summary>
    NotHeardOf,
}

/// <summary>
/// The journal's word on one operation. <see cref="Verdict"/> is what a caller acts on: done, failed (never made
/// again by itself: Retry is the person's), or unknown (never made again).
/// </summary>
public sealed record Settlement(JournalWord Word, JsonElement? Result = null, ProtocolError? Error = null)
{
    public OperationVerdict Verdict => Word switch
    {
        JournalWord.Done => OperationVerdict.Done,
        JournalWord.Failed => OperationVerdict.Failed,
        _ => OperationVerdict.Unknown,
    };

    /// <summary>The server's words for a failure, where they are written to be shown: a send's or the service's own
    /// refusal. Null for any other failure, which the caller says in its own words.</summary>
    public string? Reason => Word == JournalWord.Failed && Error is { } error && ProtocolErrors.ToException(error) is SendException or BackendException
        ? error.Message : null;

    /// <summary>The kept answer as <typeparamref name="T"/>; null when there is none or this build can't read it.</summary>
    public T? ResultAs<T>() where T : class
    {
        try { return Result?.Deserialize<T>(ProtocolJson.Options); }
        catch (Exception failure) when (failure is JsonException or NotSupportedException) { return null; }
    }
}

/// <summary>
/// The one reading of the server's journal for an operation whose answer was lost, for every caller: the client's
/// reconcile pass, Send later's link and the server's scheduled outlet. Android's Journal.kt reads the same cases the
/// same way (<c>Fixtures/settlement-cases.json</c>). It only reads; nothing is made or sent again.
/// </summary>
public static class OperationSettlement
{
    /// <summary>
    /// One answer of the journal. A failure reads as a mutation's own answer does (<see cref="ProtocolErrors.OfMutation"/>):
    /// marked done, it happened, whatever its code; a code this build doesn't know, the server's own failure or one that
    /// says the outcome is unknown may have. Unlike an answer, <c>cancelled</c> here is the journal's "never made": the
    /// server stopped before it asked the service.
    /// </summary>
    public static Settlement Read(OpStatus status) => status switch
    {
        { State: OpState.Done } => new(JournalWord.Done, status.Result),
        { State: OpState.Running } => new(JournalWord.Running),
        { State: OpState.Failed, Error: { } error } => ProtocolErrors.OfMutation(error) switch
        {
            SendException { Done: true } => new(JournalWord.Done, Error: error),
            SendException { OutcomeUnknown: true } => new(JournalWord.Uncertain, Error: error),
            _ => new(JournalWord.Failed, Error: error),
        },
        { State: OpState.Failed } => new(JournalWord.Uncertain),
        _ => new(JournalWord.NotHeardOf),
    };

    /// <summary>
    /// Asks the journal after each of <paramref name="waits"/> until it says anything but running: a journal that can't
    /// be reached is asked again at the next wait. Running at the last wait, it is that. Null when the journal could
    /// never be reached. Not heard of is final: a request the journal has not started by the time its connection has
    /// gone and another has asked, it never will.
    /// </summary>
    public static async Task<Settlement?> SettleAsync(string operationId, Func<string, CancellationToken, Task<OpStatus>> ask, IReadOnlyList<TimeSpan> waits,
        CancellationToken cancellationToken = default)
    {
        Settlement? said = null;
        foreach (var wait in waits)
        {
            if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            OpStatus status;
            try { status = await ask(operationId, cancellationToken).ConfigureAwait(false); }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { continue; }
            said = Read(status);
            if (said.Word != JournalWord.Running) return said;
        }
        return said;
    }
}
