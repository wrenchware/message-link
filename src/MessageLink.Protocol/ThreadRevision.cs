namespace MessageLink.Protocol;

/// <summary>What a thread copy at a revision does with one change of the server's whole history.</summary>
public enum ChangeTake
{
    /// <summary>The copy is at or past the change's start and short of its end: it takes the change and is then at its
    /// end.</summary>
    Follows,
    /// <summary>The copy already holds everything the change says (at or past its end, in the same run): nothing to
    /// do.</summary>
    Holds,
    /// <summary>The copy cannot take it from where it is (no revision, another run, a gap before the change, or a change
    /// that starts the conversation over or was too large to carry): it asks what it missed at its next read.</summary>
    Behind,
}

/// <summary>
/// The one rule for a thread copy following the server's whole history (protocol 24). A revision is
/// <c>&lt;epoch&gt;.&lt;number&gt;</c>; the epoch is new whenever the server's store starts over. Every change of a
/// conversation since a copy's revision is still numbered after it, or is in the change the copy takes (a message keeps
/// only its newest number), so a copy that takes every change after its revision is whole by construction. The phone
/// follows the same rule (android WholeHistory.kt).
/// </summary>
public static class ThreadRevision
{
    /// <summary>What a copy at <paramref name="revision"/> does with <paramref name="change"/>.</summary>
    public static ChangeTake Take(string? revision, HistoryChange change)
    {
        if (Position(revision) is not { } at || Position(change.To) is not { } to) return ChangeTake.Behind;
        // At or past the end, in the same run: taking it would put back an older edit, reaction or removed message.
        if (at.Epoch == to.Epoch && at.Number >= to.Number) return ChangeTake.Holds;
        if (change.Reset || change.Truncated || Position(change.From) is not { } from) return ChangeTake.Behind;
        return at.Epoch == from.Epoch && at.Epoch == to.Epoch && at.Number >= from.Number ? ChangeTake.Follows : ChangeTake.Behind;
    }

    /// <summary>The revision a copy at <paramref name="revision"/> is at once it took <paramref name="change"/>: the
    /// later of the two.</summary>
    public static string After(string? revision, HistoryChange change) =>
        Position(revision) is { } at && Position(change.To) is { } to && at.Epoch == to.Epoch && at.Number > to.Number ? revision! : change.To;

    /// <summary>Whether a copy at <paramref name="revision"/> is already past <paramref name="answer"/> in the same run:
    /// a sync's answer read before a change the copy took since is older than the copy.</summary>
    public static bool Ahead(string? revision, string answer) =>
        Position(revision) is { } at && Position(answer) is { } other && at.Epoch == other.Epoch && at.Number > other.Number;

    private static (string Epoch, long Number)? Position(string? revision)
    {
        if (string.IsNullOrEmpty(revision)) return null;
        var dot = revision.LastIndexOf('.');
        return dot > 0 && long.TryParse(revision.AsSpan(dot + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? (revision[..dot], number) : null;
    }
}

/// <summary>A thread copy as the one rule takes changes into it (<see cref="ThreadCopies.Taking"/>): its messages oldest
/// first, the revision they reach, and whether more lie before them.</summary>
public sealed record ThreadState(List<MessageLink.Core.Messaging.ChatMessage> Messages, string Revision, bool MoreOlder);
