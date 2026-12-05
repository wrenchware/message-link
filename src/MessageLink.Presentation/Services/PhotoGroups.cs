using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.Presentation.Services;

// Presentation only: original rows/messages remain available to history, receipts, search and per-photo actions.
public static class PhotoGroups
{
    private static bool Eligible(MessageRow row) =>
        !row.Message.IsDeleted && !row.Message.IsHidden && !row.IsSystem && !row.IsEdited &&
        // Reactions and read positions do not split a set: the set row shows them together.
        string.IsNullOrWhiteSpace(row.Message.Text) && !row.HasReply &&
        row.Message.Delivery.SendState is null or "SUCCESS" && row.Message.Delivery.Local is null &&
        row.Message.Attachments.Count == 1 && row.Message.Attachments.All(a =>
            PhotoPresentation.IsPhoto(a) && !a.IsSticker && !a.IsGif && !a.Play && a.Link is null && string.IsNullOrWhiteSpace(a.Caption));

    // Google Messages draws each photo as its own message, on the phone and on the web, and sends a set one photo at a time.
    // A stack of them here is not what the other person sees, and a set sent from here could only fold into it once every
    // photo is confirmed. Its photos stay separate.
    private static bool Stacks(string? network) => !string.Equals(network, "Google Messages", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether two neighbouring messages could be drawn in one set, by what Apply needs of every pair in a set: a cut
    /// between two that cannot never falls inside a set, however the rows on either side group. A looser test than Apply's,
    /// so it answers yes for some pairs that end up apart.
    /// </summary>
    public static bool MayJoin(ChatMessage older, ChatMessage newer, IReadOnlyDictionary<string, string>? exactBatches = null) =>
        SinglePhoto(older) && SinglePhoto(newer) && older.ChatId == newer.ChatId && older.SenderId == newer.SenderId &&
        older.IsOutgoing == newer.IsOutgoing && (newer.Timestamp - older.Timestamp <= TimeSpan.FromMinutes(5) ||
            exactBatches?.GetValueOrDefault(MessageIdentity.Key(older)) is { } batch && exactBatches.GetValueOrDefault(MessageIdentity.Key(newer)) == batch);
    private static bool SinglePhoto(ChatMessage message) => !message.IsDeleted && !message.IsHidden && string.IsNullOrWhiteSpace(message.Text) &&
        message.Attachments.Count == 1 && PhotoPresentation.IsPhoto(message.Attachments[0]);

    /// <summary>Folds runs of single photos into sets, replacing their rows in place: the set's last row draws it, the others are hidden members.</summary>
    public static void Apply(IList<MessageRow> rows, string? network = null,
        IReadOnlyDictionary<string, string>? exactBatches = null)
    {
        for (var start = 0; start < rows.Count;)
        {
            var end = start;
            var batch = exactBatches?.GetValueOrDefault(rows[start].Key);
            if (Eligible(rows[start]) && Stacks(network ?? rows[start].SourceNetwork))
                while (end + 1 < rows.Count && end - start < (batch is null ? 5 : AttachmentBatchRules.ItemLimit - 1) && Eligible(rows[end + 1]) &&
                    rows[end + 1].Message.ChatId == rows[start].Message.ChatId &&
                    rows[end + 1].Message.SenderId == rows[start].Message.SenderId &&
                    rows[end + 1].IsOutgoing == rows[start].IsOutgoing &&
                    // Exact accepted-batch membership keeps a slow upload/send sequence
                    // together without widening the heuristic for unrelated photos.
                    exactBatches?.GetValueOrDefault(rows[end + 1].Key) == batch &&
                    (batch is not null || !rows[end + 1].ShowDate &&
                    // Messenger's native encrypted multi-select is a rapid sequence of individual image messages.
                    // Keep the window tight so ordinary photos sent separately remain separate.
                    (!string.Equals(network ?? rows[start].SourceNetwork, "Messenger", StringComparison.OrdinalIgnoreCase) ||
                        rows[end + 1].Message.Timestamp - rows[start].Message.Timestamp <= TimeSpan.FromSeconds(2)) &&
                    rows[end + 1].Message.Timestamp - rows[start].Message.Timestamp <= TimeSpan.FromMinutes(5))) end++;
            if (end > start)
            {
                var first = rows[start];
                var members = Enumerable.Range(start, end - start + 1).Select(index => rows[index]).ToArray();
                var messages = members.Select(row => row.Message).ToArray();
                for (var index = start; index < end; index++) rows[index] = rows[index].InPhotoGroup([], true, first);
                rows[end] = rows[end].InPhotoGroup(messages, false, first, members);
            }
            start = end + 1;
        }
    }
}
