using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.Presentation.Services;

/// <summary>
/// What a conversation row's second line says, and the time beside it: someone typing, else a draft, else the newest message. The Android app keeps
/// the same rule (<c>live/RowSummary.kt</c>), held to the same table of cases (<c>Fixtures/row-summary-cases.json</c>).
/// </summary>
public static partial class RowSummary
{
    public enum Kind { Typing, Draft, Message }

    /// <summary>The line's kind, its words, and the time the row shows: the server's <see cref="ChatSummary.LastActivity"/>, which orders the row.</summary>
    public sealed record Line(Kind Kind, string Words, DateTimeOffset? Time);

    /// <param name="typing">Who is typing, as <see cref="ListTyping"/> words it; null or empty when nobody is.</param>
    /// <param name="draft">The unsent words while no composer has them open; null or empty when there are none.</param>
    public static Line Of(ChatSummary chat, string? typing = null, string? draft = null) =>
        typing is { Length: > 0 } ? new(Kind.Typing, typing, chat.LastActivity)
        : draft is { Length: > 0 } ? new(Kind.Draft, draft, chat.LastActivity)
        : new(Kind.Message, chat.Preview is { IsHidden: false } message ? Words(message, chat) : "", chat.LastActivity);

    /// <summary>
    /// The newest of a page of history that a line can show, by time, whatever order the page holds them in; of two at the same instant, the later
    /// in the page, which is oldest first. For a row whose service sent no line of its own.
    /// </summary>
    public static ChatMessage? Newest(IEnumerable<ChatMessage> messages) =>
        messages.Where(m => !m.IsHidden && !m.IsDeleted && (!string.IsNullOrWhiteSpace(m.Text) || m.Attachments.Count > 0))
            .Aggregate((ChatMessage?)null, (best, m) => best is null || m.Timestamp >= best.Timestamp ? m : best);

    // In a group, who wrote it: the service's name for them, else the member with that id.
    private static string Words(ChatMessage message, ChatSummary chat) => Format(message.IsOutgoing, MessageRow.PreviewText(message),
        chat.Type == "group" && !message.IsOutgoing
            ? Sender(message.SenderName ?? chat.Participants.FirstOrDefault(p => p.Id == message.SenderId && message.SenderId.Length > 0)?.DisplayName,
                chat.Participants.Select(p => p.DisplayName))
            : null);

    // Google's reaction previews look like: 😂 to " Unfortunate looking ".
    [GeneratedRegex("^(?<emoji>\\S{1,16}) to [\"“]\\s*(?<text>.*?)\\s*[\"”]$")]
    private static partial Regex Reaction();

    /// <summary>A message's words after who wrote it ("You: ", "Sam: "), a reaction reworded ("Sam reacted 👍 to “ok”").</summary>
    /// <param name="sender">Who wrote an incoming group message, as the row names them (<see cref="Sender"/>), or null to name nobody.</param>
    public static string Format(bool outgoing, string text, string? sender = null)
    {
        var match = Reaction().Match(text);
        if (match.Success && !match.Groups["emoji"].Value.Any(char.IsLetterOrDigit))
            return (outgoing ? "You reacted " : sender is { Length: > 0 } ? sender + " reacted " : "Reacted ") + match.Groups["emoji"].Value + " to “" + match.Groups["text"].Value + "”";
        return (outgoing ? "You: " : sender is { Length: > 0 } ? sender + ": " : "") + text;
    }

    /// <summary>
    /// The name a group row puts before its last message: the sender's first name, or their whole name when another
    /// member shares that first name or the name is a number rather than a word.
    /// </summary>
    private static string? Sender(string? name, IEnumerable<string?> members)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        if (!name.Any(char.IsLetter)) return name;
        var first = ListTyping.FirstName(name);
        var shared = members.Count(m => m is { Length: > 0 } && !string.Equals(m.Trim(), name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(ListTyping.FirstName(m), first, StringComparison.OrdinalIgnoreCase));
        return shared > 0 ? name : first;
    }
}
