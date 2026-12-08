using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

// What one shown row stands for. A merged conversation's row stands for its members, which are never rows of their own (InboxSnapshot.ShownThroughParent),
// so the window's list asks these once per row and holds no merge rule of its own.
public sealed partial class InboxState
{
    /// <summary>The saved drafts behind each row's draft line (<see cref="DraftLine"/>); null when this inbox shows none.</summary>
    public ComposerDrafts? Drafts => drafts;

    /// <summary>
    /// Whether a service or kind filter matches a row: any conversation it stands for passes <paramref name="test"/>, a merged conversation's members as
    /// the merges hold them (<see cref="MergedConversations.Sources"/>), any other row itself.
    /// </summary>
    public bool Matches(ChatSummary row, Func<ChatSummary, bool> test)
    {
        if (merges is null || !MergedConversations.IsMerged(row.Id)) return test(row);
        foreach (var member in merges.Sources(row)) if (test(member)) return true;
        return false;
    }

    /// <summary>The row a conversation is shown through: the merged conversation holding it, otherwise itself.</summary>
    public string ShownAs(string chatId) => merges?.DisplayId(chatId) ?? chatId;

    /// <summary>Whether an event naming <paramref name="chatId"/> is about this row: the row itself, or a member of the merged conversation it is.</summary>
    public static bool StandsFor(ChatSummary row, string chatId) => row.Id == chatId || row.MemberChatIds.Contains(chatId);

    /// <summary>
    /// What a row's draft line shows: nothing while it, or any member of a merged one, is open in a composer, whose words belong to whoever is writing
    /// them; otherwise the first member's saved draft, then the row's own.
    /// </summary>
    public string? DraftLine(ChatSummary row)
    {
        if (drafts is null || drafts.IsOpen(row.Id)) return null;
        string? found = null;
        foreach (var member in row.MemberChatIds)
        {
            if (drafts.IsOpen(member)) return null;
            found ??= drafts.For(member);
        }
        return found ?? drafts.For(row.Id);
    }

    /// <summary>Whether the Drafts view lists a row: it, or a member of a merged one, has a saved draft, open or not.</summary>
    public bool HasDraft(ChatSummary row) =>
        drafts is not null && (drafts.For(row.Id) is not null || row.MemberChatIds.Any(member => drafts.For(member) is not null));
}
