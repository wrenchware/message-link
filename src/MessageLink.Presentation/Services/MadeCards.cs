using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// A link card a helper made for the address in a message's words (Google Messages', and Messenger's, generated
/// previews: ids under "link-preview:"). Google's helper keeps the cards it made in memory only, so after a restart a
/// fresh copy of the message comes without the card the earlier copy had: the card would go, the row shrink, and grow
/// again seconds later when the helper fetched the page once more. The same message with the same words keeps the card
/// it had until the helper supplies its own (the same id, made from the message and the address), and never across an
/// edit to the words or for a message taken back.
/// </summary>
public static class MadeCards
{
    public static bool IsMadeCard(MessageAttachment attachment, string? text) =>
        attachment.Link is { Length: > 0 } link && attachment.Id?.Contains("link-preview:", StringComparison.Ordinal) == true &&
        text?.Contains(link, StringComparison.Ordinal) == true;

    public static ChatMessage KeepCard(ChatMessage? before, ChatMessage after)
    {
        if (before is null || ReferenceEquals(before, after) || after.IsDeleted || after.IsHidden || before.IsDeleted || before.Attachments.Count == 0 ||
            !string.Equals(before.Text, after.Text, StringComparison.Ordinal) || before.ChatId != after.ChatId || before.Id != after.Id) return after;
        List<MessageAttachment>? cards = null;
        foreach (var card in before.Attachments)
            if (IsMadeCard(card, before.Text) && !after.Attachments.Any(item => item.Link == card.Link)) (cards ??= []).Add(card);
        return cards is null ? after : after with { Attachments = [.. after.Attachments, .. cards] };
    }

    // The same for a whole fresh read set over what was drawn: each fresh row keeps the card its earlier copy had. The
    // fresh snapshot itself when nothing needed one; kept counts the rows that did.
    public static HistorySnapshot KeepCards(HistorySnapshot? before, HistorySnapshot fresh) => KeepCards(before, fresh, out _);
    public static HistorySnapshot KeepCards(HistorySnapshot? before, HistorySnapshot fresh, out int kept)
    {
        kept = 0;
        if (before is null || before.Messages.Count == 0 || fresh.Messages.Count == 0) return fresh;
        Dictionary<string, ChatMessage>? carded = null;
        foreach (var message in before.Messages)
            if (!message.IsDeleted && message.Attachments.Count > 0 && message.Attachments.Any(item => IsMadeCard(item, message.Text)))
                (carded ??= new(StringComparer.Ordinal))[MessageIdentity.Key(message)] = message;
        if (carded is null) return fresh;
        ChatMessage[]? rows = null;
        for (var index = 0; index < fresh.Messages.Count; index++)
        {
            var message = fresh.Messages[index];
            if (!carded.TryGetValue(MessageIdentity.Key(message), out var earlier)) continue;
            var withCard = KeepCard(earlier, message);
            if (ReferenceEquals(withCard, message)) continue;
            rows ??= [.. fresh.Messages];
            rows[index] = withCard;
            kept++;
        }
        return rows is null ? fresh : fresh with { Messages = rows };
    }
}
