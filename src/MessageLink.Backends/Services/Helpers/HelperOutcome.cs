using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Helpers;

/// <summary>
/// What became of a helper call that answered no result. The transport decides it, because only the transport knows
/// whether the call's frame was written; a backend only words it. An unknown outcome is never tried again by itself.
/// </summary>
internal enum HelperOutcome
{
    /// <summary>The call never began, so nothing was done: its frame never reached the helper, or the helper answered
    /// that it never started it (<see cref="HelperErrorCodes"/>).</summary>
    Unwritten,
    /// <summary>The helper answered a code <see cref="HelperErrorCodes"/> lists as a definite refusal: nothing was
    /// done.</summary>
    Refused,
    /// <summary>The frame was written and the call may have happened: the transport failed after the write, the reply
    /// never came, or the helper answered a code not listed as a definite refusal.</summary>
    Unknown,
}

/// <summary>The helper answered a call with one of this app's own fixed error codes (or "Helper request failed." for
/// any other text), which is the message, as it always was for every caller that reads it.</summary>
internal sealed class HelperErrorException(string code, HelperOutcome outcome) : InvalidOperationException(code)
{
    public string Code => Message;
    public HelperOutcome Outcome { get; } = outcome;
}

/// <summary>The call failed in the transport: before its frame was written, or after, when what it did is unknown.</summary>
internal sealed class HelperTransportException(string message, HelperOutcome outcome) : IOException(message)
{
    public HelperOutcome Outcome { get; } = outcome;
    internal static HelperTransportException Unwritten() => new("Helper disconnected.", HelperOutcome.Unwritten);
}

/// <summary>A file that never reached the helper whole, so its send never began: nothing was sent, whatever failed
/// (<see cref="HelperFailure.Outcome"/>). A definite refusal while staging is passed on as the helper gave it.</summary>
internal sealed class HelperStageException(Exception cause) : IOException("The file was not staged.", cause);

internal static class HelperFailure
{
    /// <summary>What became of a helper call that failed with <paramref name="failure"/>. A failure that did not come
    /// from the transport counts as unknown: nothing says the call was not made.</summary>
    public static HelperOutcome Outcome(Exception failure) => failure switch
    {
        HelperErrorException reply => reply.Outcome,
        HelperTransportException transport => transport.Outcome,
        HelperStageException => HelperOutcome.Unwritten,
        _ => HelperOutcome.Unknown,
    };

    /// <summary>Whether the call may have happened, so it must never be offered again as if it had not.</summary>
    public static bool MayHaveHappened(Exception failure) => Outcome(failure) == HelperOutcome.Unknown;

    /// <summary>The helper's fixed code when it answered one, else empty. What a service words a failed call by.</summary>
    public static string Code(Exception failure) => failure is HelperErrorException reply ? reply.Code : "";

    /// <summary>
    /// A call someone else would see that failed, as what the person is told. Whether it may have happened is the
    /// transport's (<see cref="Outcome"/>); the service supplies only its words. <paramref name="refused"/> words a
    /// helper's code ("" when it answered none); <paramref name="unknown"/> words an outcome that may have happened, and
    /// <paramref name="notStarted"/> a call that never began, each by the refusal's words when not given.
    /// </summary>
    public static SendException Failed(Exception failure, Func<string, Sentence> refused, Func<string, Sentence>? unknown = null, Sentence? notStarted = null) =>
        Outcome(failure) switch
        {
            HelperOutcome.Unwritten => new(false, notStarted ?? refused(Code(failure))),
            HelperOutcome.Refused => new(false, refused(Code(failure))),
            _ => new(true, (unknown ?? refused)(Code(failure))),
        };

    // Longer than any code a helper or this app answers; a pairing code's shape is capped the same (HelperErrorCodes).
    private const int LongestCode = 40;

    /// <summary>
    /// A failure as the one word a log, or a service's table of refusals, may read. A fixed code, the helper's or this
    /// app's own, is itself: lowercase letters, digits and _, at most 40. The helper's codes reach here already
    /// allowlisted (<see cref="HelperErrorCodes.Sanitize"/>), and this app's are literals. Anything else is a fixed word
    /// for its kind, never its text: an exception's message may be upstream prose, account detail or a path.
    /// </summary>
    public static string Reason(Exception failure) => failure switch
    {
        OperationCanceledException => "cancelled",
        // A helper Windows refused to start is said by its Win32 number (HelperStartFailure): its type alone does not
        // tell a blocked helper from a missing one, and its message names the path.
        System.ComponentModel.Win32Exception refused => "win32_" + refused.NativeErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
        InvalidOperationException { Message: { Length: > 0 and <= LongestCode } code } when code.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') => code,
        BackendException backend => Reason(backend.Failure),
        _ => failure.GetType().Name,
    };

    /// <summary>How a backend failure of this kind is logged.</summary>
    public static string Reason(BackendFailure failure) => "backend_" + failure.ToString().ToLowerInvariant();
}
