using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Which view lists a conversation: Inbox, Unread, Archived, Spam and Drafts, each narrowed to the chosen labels. The Android app keeps the same rule
/// (<c>live/InboxViews.kt</c>), held to the same table of cases (<c>Fixtures/inbox-view-cases.json</c>); its views the PC lacks stay its own.
/// </summary>
public static class InboxViews
{
    /// <param name="hasDraft">Whether a draft is saved for it, open or not.</param>
    /// <param name="labelled">Whether it carries one of the labels the list is narrowed to; true when none is chosen.</param>
    /// <param name="promoted">The conversation New chat opened (<see cref="Promotion"/>), listed in Inbox even while archived or spam.</param>
    /// <param name="held">The conversation opened from Unread or Drafts, kept there while it stays open, so reading it or sending its draft does not
    /// pull its row away.</param>
    /// <param name="searching">Whether a search is running, which finds archived conversations in Inbox too. The window's list has no search of its own;
    /// the phone's has.</param>
    public static bool Lists(ChatSummary chat, InboxScope scope, bool hasDraft, bool labelled = true, string? promoted = null, string? held = null,
        bool searching = false) => labelled && scope switch
        {
            InboxScope.Inbox => chat.Id == promoted || !chat.IsSpam && (!chat.IsArchived || searching),
            InboxScope.Unread => !chat.IsArchived && !chat.IsSpam && (chat.UnreadCount > 0 || chat.Id == held),
            InboxScope.Archived => chat.IsArchived && !chat.IsSpam,
            InboxScope.Spam => chat.IsSpam,
            InboxScope.Drafts => !chat.IsSpam && (hasDraft || chat.Id == held),
            _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
        };

    /// <summary>
    /// The conversation New chat opened: first in Inbox below the pinned ones, even while archived, until another is opened. Archiving it or marking it
    /// spam after the list read it, here or on another device, lets go of it, so it leaves Inbox as any other conversation does.
    /// </summary>
    public sealed record Promotion(string Id)
    {
        private (bool Archived, bool Spam)? seen;

        /// <summary>This promotion after the list read its conversation again; null once it was archived or marked spam since.</summary>
        public Promotion? After(bool archived, bool spam)
        {
            if (seen is { } was && (archived && !was.Archived || spam && !was.Spam)) return null;
            return seen == (archived, spam) ? this : this with { seen = (archived, spam) };
        }
    }
}
