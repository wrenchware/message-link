using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleMessages;

/// <summary>
/// The words for a send the helper refused. The helper says why in a sentence of its own (send.go), but only words
/// written here may reach a person, so each sentence it writes is matched to the same words, and one it doesn't know
/// gets the general line. A helper sentence that changes without this list falls back to that line rather than going
/// through as it is.
/// </summary>
internal static class GoogleSendRefusal
{
    public static Sentence Of(string? said) => Known(said) ?? Sentence.Of("Google Messages rejected the message. Check the conversation before trying again.");

    public static Sentence? Known(string? said) => said switch
    {
        "This conversation is read-only." => Sentence.Of("This conversation is read-only."),
        "Waiting for the conversation's SIM information. Reconnect or select this chat again." =>
            Sentence.Of("Waiting for the conversation's SIM information. Reconnect or select this chat again."),
        "Enter a message within the text limit." => Sentence.Of("Enter a message within the text limit."),
        "This conversation isn't in your list any more. Open the one you want from the list." =>
            Sentence.Of("This conversation isn't in your list any more. Open the one you want from the list."),
        "Not sent. It took too long to get ready. Send it again." => Sentence.Of("Not sent. It took too long to get ready. Send it again."),
        "Not sent. The attachment took too long to upload. Send it again." => Sentence.Of("Not sent. The attachment took too long to upload. Send it again."),
        "Not sent. Couldn't find the message you're replying to. Send it again." =>
            Sentence.Of("Not sent. Couldn't find the message you're replying to. Send it again."),
        "Not sent. Couldn't find the message you're replying to among this conversation's recent messages. Send it without the reply." =>
            Sentence.Of("Not sent. Couldn't find the message you're replying to among this conversation's recent messages. Send it without the reply."),
        "Not sent. Google Messages isn't the default SMS app on your phone, so it can't send SMS, MMS or RCS. Make it the default SMS app on your phone, then send again." =>
            Sentence.Of("Not sent. Google Messages isn't the default SMS app on your phone, so it can't send SMS, MMS or RCS. Make it the default SMS app on your phone, then send again."),
        _ => null,
    };
}
