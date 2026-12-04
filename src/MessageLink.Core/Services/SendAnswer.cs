namespace MessageLink.Core.Services;

/// <summary>What a submission's answer says became of a send.</summary>
public enum SendAnswerKind
{
    /// <summary>Accepted, with a receipt that names its copy: lookups can confirm it.</summary>
    Receipt,
    /// <summary>Accepted, with no receipt to look it up by: one that could not be read, or a send that went and only what
    /// followed failed (<see cref="SendException.Done"/>). A text is then known by its copy's words; an album or a file
    /// never is, and ends not confirmed.</summary>
    Accepted,
    /// <summary>Certainly not sent: the service or the server said no.</summary>
    Refused,
    /// <summary>May or may not have gone. Never sent again.</summary>
    Unknown,
}

/// <summary>
/// The one reading of a submission's answer: the Windows outbox's sends, the server's scheduled outlet and a client's
/// replay of the server's journal go by it, and Android's Sends.kt reads the same cases the same way. An answer that
/// leaves the outcome in doubt is never read as refused, since a refused send can be sent again.
/// </summary>
public sealed record SendAnswer(SendAnswerKind Kind, SendReceipt? Receipt = null, string? Explanation = null, string? OperationId = null)
{
    /// <summary>
    /// A receipt for a send to <paramref name="chatId"/>. It names the copy when it is for that conversation and gives an
    /// id, and any ids it lists for the parts are distinct, given, and include that id; <paramref name="single"/>: the send
    /// is one message, so a list of more than one is not its receipt. Anything else was accepted all the same.
    /// </summary>
    public static SendAnswer Of(string chatId, SendReceipt? receipt, bool single = false) =>
        receipt is { } given && given.ChatId == chatId && !string.IsNullOrWhiteSpace(given.PendingMessageId) && given.PendingMessageIds switch
        {
            null or { Count: 0 } => true,
            { Count: > 1 } when single => false,
            var ids => !ids.Any(string.IsNullOrWhiteSpace) && ids.Distinct(StringComparer.Ordinal).Count() == ids.Count && ids.Contains(given.PendingMessageId),
        }
            ? new(SendAnswerKind.Receipt, given)
            : new(SendAnswerKind.Accepted);

    /// <summary>A submission that threw: refused only when it says plainly that nothing was sent.</summary>
    public static SendAnswer Of(Exception failure) => failure switch
    {
        SendException { Done: true } => new(SendAnswerKind.Accepted),
        SendException { OutcomeUnknown: true } send => new(SendAnswerKind.Unknown, Explanation: send.Message, OperationId: send.OperationId),
        OperationCanceledException => new(SendAnswerKind.Unknown),
        SendException send => new(SendAnswerKind.Refused, Explanation: send.Message),
        _ => new(SendAnswerKind.Refused),
    };

    /// <summary>What a server's journal said became of a send to <paramref name="chatId"/> whose answer was lost.</summary>
    public static SendAnswer Of(string chatId, OperationOutcome outcome) => outcome.Verdict switch
    {
        OperationVerdict.Done => Of(chatId, outcome.Receipt),
        OperationVerdict.Failed => new(SendAnswerKind.Refused, Explanation: outcome.Explanation),
        _ => new(SendAnswerKind.Unknown),
    };
}
