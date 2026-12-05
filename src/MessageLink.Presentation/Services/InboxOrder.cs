using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Where each conversation sits in the conversation list and the pinned list: pinned first, in the order the person gave them, then the conversation New
/// chat opened, then the newest activity first with none last, and equal times by id compared as plain characters, so a list read twice never comes out
/// in a different order. The Android app keeps the same rule (<c>live/InboxOrder.kt</c>), held to the same table of cases
/// (<c>Fixtures/inbox-order-cases.json</c>).
/// </summary>
public static class InboxOrder
{
    /// <param name="pinnedRank">A pinned conversation's place among the pinned, lower first; <see cref="int.MaxValue"/> when none was saved.</param>
    /// <param name="promoted">The conversation New chat opened, while it stays first; null for none.</param>
    public static IOrderedEnumerable<ChatSummary> Of(IEnumerable<ChatSummary> chats, Func<string, int> pinnedRank, string? promoted = null) =>
        chats.OrderByDescending(c => c.IsPinned).ThenBy(c => c.IsPinned ? pinnedRank(c.Id) : int.MaxValue)
            .ThenByDescending(c => c.Id == promoted).ThenByDescending(c => c.LastActivity).ThenBy(c => c.Id, StringComparer.Ordinal);
}
