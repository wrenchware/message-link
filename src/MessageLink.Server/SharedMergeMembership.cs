using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// The clients' merges as a server reads them, and the one change it makes to them: the one <c>merges:</c> row of its
/// shared state, under the profile its space key gives, read through the window's own <see cref="MergedConversations"/>
/// so a Google Voice person's other conversations and a call's text route count as they count there. The server changes
/// only what an arrival changes: it lifts a merge's archive and ends a manual sending choice a newer text ends
/// (<see cref="ServerIncomingUnarchive"/>); everything else in the row is each client's to change.
/// </summary>
/// <remarks>The row is read again for each question: one SQLite read and a few KB of JSON, asked once for each new
/// message.</remarks>
internal sealed class SharedMergeMembership
{
    // A change by compare-and-set gives way to a client's write that got there first, and is tried again over it this many
    // times.
    private const int ChangeTries = 3;
    private readonly SharedSpaceView<MergedConversation[]> view;
    private readonly MergedConversations merges;
    // The unarchiver and the Marketplace labels ask from their own workers, and a reload empties the merges before it
    // reads the row again: unserialized, the other's DisplayId could find none and unarchive a merged member at its
    // service, or file a label under the member's id.
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <param name="store">The server's shared state, read under the profile it files the server's rows under (its
    /// space key's once pinned), as asked.</param>
    public SharedMergeMembership(SharedStateStore store)
    {
        view = store.View<MergedConversation[]>(SharedCategories.Merges);
        merges = new MergedConversations(view.ReadOnlyState(), GoogleVoiceIds.TextRouteForCall);
    }

    /// <summary>The id the list shows <paramref name="chat"/> under: its merge's, or its own. Throws when the row
    /// cannot be read.</summary>
    public async Task<string> DisplayIdAsync(ChatSummary chat, CancellationToken cancellationToken) =>
        await ReadAsync(chat, () => merges.DisplayId(chat.Id), cancellationToken).ConfigureAwait(false);

    /// <summary>The merge that shows <paramref name="chat"/>, or null. Throws when the row cannot be read. A group is in
    /// no merge (every way in takes one-to-one conversations only), so its arrivals never read the row.</summary>
    public Task<MergedConversation?> MergeOfAsync(ChatSummary chat, CancellationToken cancellationToken) =>
        !MergedConversations.IsMerged(chat.Id) && chat.Type == "group" ? Task.FromResult<MergedConversation?>(null)
            : ReadAsync(chat, () => merges.Find(merges.DisplayId(chat.Id)), cancellationToken);

    private async Task<T> ReadAsync<T>(ChatSummary chat, Func<T> answer, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await merges.ReloadAsync().ConfigureAwait(false);
            merges.Observe([chat]);
            return answer();
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// A new message <paramref name="newest"/> arrived in <paramref name="chat"/>: the merge that shows it in the row as
    /// it is now returns to the inbox when <paramref name="lift"/> and it is archived, and a manual sending choice the
    /// message ends goes (<see cref="MergedConversations.Ends"/>). Written held to the row's rev, read with the
    /// membership it is judged by, so a client's change meanwhile is never written over and a member another device took
    /// out meanwhile changes nothing. False when nothing changed or the row kept moving.
    /// </summary>
    public async Task<bool> ArrivedAsync(ChatSummary chat, ChatMessage newest, bool lift, CancellationToken cancellationToken)
    {
        for (var tries = 0; tries < ChangeTries; tries++)
        {
            if (await view.FiledAsync(cancellationToken).ConfigureAwait(false) is not { } filed) return false;
            // The rev first: a write after it moves the rev, and the write below is then refused and read again.
            if (await filed.ReadAsync(SharedCategories.MergesRow, cancellationToken).ConfigureAwait(false) is not { } row) return false;
            var (group, ends) = await ReadAsync(chat, () => merges.Find(merges.DisplayId(chat.Id)) is { } found ? (found, merges.Ends(found, [newest])) : ((MergedConversation?)null, false),
                cancellationToken).ConfigureAwait(false);
            if (group is null) return false;
            var lifts = lift && group.Archived;
            if (!lifts && !ends) return false;
            var changed = row.Value.Select(held => held.Id != group.Id ? held
                : held with { Archived = !lifts && held.Archived, SendingRoute = ends ? null : held.SendingRoute }).ToArray();
            if (await filed.WriteIfAsync(SharedCategories.MergesRow, changed, row.Rev, cancellationToken).ConfigureAwait(false)) return true;
        }
        return false;
    }
}
