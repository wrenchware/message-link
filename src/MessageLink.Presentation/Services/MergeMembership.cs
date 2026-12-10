using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.Presentation.Services;

/// <summary>Why a change to a merged conversation's membership was not made. Nothing changed; the window says which.</summary>
public enum MembershipRefusal
{
    /// <summary>The merged conversation has a window of its own, whose history is paged under the old membership.</summary>
    MergedInOwnWindow,
    /// <summary>A conversation chosen to join (or to leave) has a window of its own.</summary>
    ChosenInOwnWindow,
    /// <summary>A draft could not be saved, and a draft follows its conversation in and out of a merge.</summary>
    DraftNotSaved,
}

/// <summary>
/// What a membership change did. <see cref="Refused"/> set: nothing changed. <see cref="Open"/>: the conversation the window opens next (a
/// merge made, or joined from Merge, or one added to while one of its additions was open; after an unmerge, the row the open merged
/// conversation is read on). <see cref="Left"/>: every conversation that left, derived ones included.
/// </summary>
public sealed record MembershipEdit(MembershipRefusal? Refused = null, string? Open = null, IReadOnlyList<string>? Left = null,
    int MembersBefore = 0, int MembersAfter = 0, bool RouteCleared = false, bool WasOpen = false, bool LabelsMoved = false)
{
    internal static MembershipEdit Refusal(MembershipRefusal why) => new(why);
}

/// <summary>
/// Changing a merged conversation's membership: merging, adding to one, taking one conversation out, unmerging. Each is local; no service
/// is told. Each carries every effect the change has here, in one order: refused while a conversation it changes has a window of its
/// own, or while a draft cannot be saved; the merges changed; the conversations involved kept in the inbox; labels following the
/// membership (<see cref="LabelStore.Follow"/>); the merged conversation's held copy dropped (a merge has none of its own, being drawn
/// from its members'); the inbox published; and the open conversation following its new membership. A pin on a conversation that left
/// ends with it (<see cref="MergedConversations.RemoveMemberAsync"/>), and the open conversation says so as it reloads. What the window
/// keeps is its dialogs, the words for each refusal and failure, and opening <see cref="MembershipEdit.Open"/>.
/// </summary>
/// <param name="inOwnWindow">Whether a conversation has a window of its own; a merged conversation's member answers as the merged one does.</param>
/// <param name="labelsFollowed">Told after labels followed a change, with its name for the log, or null when they could not be moved (the
/// change itself stands).</param>
public sealed class MergeMembership(MergedConversations merges, LabelStore labels, InboxState inbox, ConversationCache copies,
    ConversationViewModel open, ComposerViewModel drafts, Func<string, bool> inOwnWindow, Action<string?> labelsFollowed)
{
    /// <summary>Merges the chosen conversations into a new merged conversation, which is opened next. Throws as <see cref="MergedConversations.MergeAsync"/>.</summary>
    public async Task<MembershipEdit> MergeAsync(string title, IReadOnlyList<ChatSummary> chosen)
    {
        if (chosen.Any(c => inOwnWindow(c.Id))) return MembershipEdit.Refusal(MembershipRefusal.ChosenInOwnWindow);
        if (!await DraftsSavedAsync()) return MembershipEdit.Refusal(MembershipRefusal.DraftNotSaved);
        var id = await merges.MergeAsync(title, chosen);
        Include(chosen);
        Settle(id, MembershipMove.Joined, merges.Members(id).Select(member => member.Id), "merge");
        return new(Open: id, MembersAfter: merges.Find(id)?.Members.Length ?? 0);
    }

    /// <summary>
    /// Adds the chosen conversations to a merged conversation. The open one reloads its membership; otherwise it is opened next when
    /// <paramref name="openAfter"/> (a join from Merge, which ends as a merge does) or when one of the additions was the conversation open.
    /// Throws as <see cref="MergedConversations.AddMembersAsync"/>.
    /// </summary>
    public async Task<MembershipEdit> AddAsync(string id, IReadOnlyList<ChatSummary> chosen, bool openAfter = false)
    {
        if (inOwnWindow(id)) return MembershipEdit.Refusal(MembershipRefusal.MergedInOwnWindow);
        if (chosen.Any(c => inOwnWindow(c.Id))) return MembershipEdit.Refusal(MembershipRefusal.ChosenInOwnWindow);
        if (!await DraftsSavedAsync()) return MembershipEdit.Refusal(MembershipRefusal.DraftNotSaved);
        var before = merges.Find(id)?.Members.Length ?? 0;
        await merges.AddMembersAsync(id, chosen);
        Include(chosen);
        Settle(id, MembershipMove.Joined, merges.Members(id).Select(member => member.Id), "merge");
        var after = merges.Find(id)?.Members.Length ?? 0;
        var shown = open.ActiveChatId;
        if (shown == id)
        {
            await open.ReloadMembershipAsync();
            return new(MembersBefore: before, MembersAfter: after, WasOpen: true);
        }
        var opens = openAfter || shown is not null && chosen.Any(c => c.Id == shown);
        return new(Open: opens ? id : null, MembersBefore: before, MembersAfter: after);
    }

    /// <summary>
    /// Takes one conversation the user chose out of a merged conversation, with whatever leaves with it
    /// (<see cref="MergedConversations.RemoveMemberAsync"/>). What leaves keeps the merged row's labels, which the merged row keeps too.
    /// The open one drops what left in one render, then reloads. Throws as <see cref="MergedConversations.RemoveMemberAsync"/>.
    /// </summary>
    public async Task<MembershipEdit> RemoveAsync(string id, string memberId)
    {
        if (inOwnWindow(id)) return MembershipEdit.Refusal(MembershipRefusal.MergedInOwnWindow);
        if (!await DraftsSavedAsync()) return MembershipEdit.Refusal(MembershipRefusal.DraftNotSaved);
        var before = merges.Find(id);
        var removed = (await merges.RemoveMemberAsync(id, memberId)).ToHashSet(StringComparer.Ordinal);
        var after = merges.Find(id);
        var moved = Settle(id, MembershipMove.Left, removed, "merge-remove");
        var shown = open.ActiveChatId == id;
        if (shown)
        {
            open.DropMembers(removed);
            await open.ReloadMembershipAsync();
        }
        return new(Left: [.. removed], MembersBefore: before?.Members.Length ?? 0, MembersAfter: after?.Members.Length ?? 0,
            RouteCleared: before?.SendingRoute is not null && after?.SendingRoute is null, WasOpen: shown, LabelsMoved: moved);
    }

    /// <summary>
    /// Unmerges a merged conversation: its conversations are listed on their own again, each wearing its labels. When it was open it is
    /// left, and <see cref="MembershipEdit.Open"/> names the row to read it on: the one being sent to, otherwise the first member listed.
    /// Throws as <see cref="MergedConversations.UnmergeAsync"/>.
    /// </summary>
    public async Task<MembershipEdit> UnmergeAsync(string id)
    {
        if (inOwnWindow(id)) return MembershipEdit.Refusal(MembershipRefusal.MergedInOwnWindow);
        if (!await DraftsSavedAsync()) return MembershipEdit.Refusal(MembershipRefusal.DraftNotSaved);
        var members = merges.Members(id).Select(member => member.Id).ToArray();
        var originals = merges.Find(id)?.Members ?? [];
        var shown = open.ActiveChatId == id;
        // One of the rows the list shows again: a Voice text route made up for a call is not one, and opens nothing.
        var target = shown ? MergedConversations.UnmergeTarget(open.SendChatId, merges.Members(id),
            inbox.AllLoadedChats.Select(c => c.Id).ToHashSet(StringComparer.Ordinal)) : null;
        if (shown) open.Deselect();
        await merges.UnmergeAsync(id);
        Include(originals);
        Settle(id, MembershipMove.Ended, members, "unmerge");
        return new(Open: target, Left: members, MembersBefore: originals.Length, WasOpen: shown);
    }

    // A draft follows its conversation in and out of a merge, so each is saved first; one that cannot be is a refusal.
    private async Task<bool> DraftsSavedAsync()
    {
        await drafts.FlushDraftsAsync();
        return !drafts.HasDrafts || drafts.DraftsSaved;
    }

    // A saved directory choice may never have been in the inbox. It is kept there once chosen, so an unmerge restores its row
    // too and later additions use the same current summary.
    private void Include(IEnumerable<ChatSummary> chosen)
    {
        var loaded = inbox.AllLoadedChats.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var chat in chosen) if (loaded.Add(chat.Id)) inbox.Include(chat);
    }

    // What every change does once the merges hold it. The change has happened by the time labels follow, so a failure to move them is
    // told on its own, never as the change failing.
    private bool Settle(string id, MembershipMove move, IEnumerable<string> members, string change)
    {
        var moved = false;
        try
        {
            moved = labels.Follow(id, move, members);
            if (moved) labelsFollowed(change);
        }
        catch (Exception) { labelsFollowed(null); }
        copies.Remove(id);
        inbox.Publish();
        return moved;
    }
}
