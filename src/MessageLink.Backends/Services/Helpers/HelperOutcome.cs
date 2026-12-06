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

    /// <summary>The helper's fixed code when it answered one, else empty.</summary>
    public static string Code(Exception failure) => failure is HelperErrorException reply ? reply.Code : "";
}
