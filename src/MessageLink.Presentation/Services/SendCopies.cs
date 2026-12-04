using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// When a service's message with no receipt to say so is a text send's own copy: the account's own message in the same
/// conversation with the same words, timed from <see cref="Before"/> before the send to <see cref="After"/> after it. The
/// one rule the PC's rows (<see cref="PendingRows"/>) and the server's records of uncertain sends (ServerUnsettledSends)
/// go by, and Android's outbox (Outbox.kt) follows. Albums and files are never matched this way: a guess by count, kind,
/// size or time would take another device's for a send that may never have gone.
/// </summary>
public static class SendCopies
{
    public static readonly TimeSpan Before = TimeSpan.FromSeconds(5), After = TimeSpan.FromMinutes(2);

    public static bool Resembles(string chatId, string text, DateTimeOffset sentAt, ChatMessage copy) =>
        copy.ChatId == chatId && copy.IsOutgoing && copy.Text == text && copy.Timestamp >= sentAt - Before && copy.Timestamp <= sentAt + After;
}
