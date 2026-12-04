namespace MessageLink.Presentation.Services;

/// <summary>
/// When to tell the other end this account stopped typing: once, after a pause in editing. Not a fixed time after the
/// start — that would send a stop five seconds into every burst of typing however long it went on, so the other person's
/// dots would vanish and come back every few seconds while the words were still being written.
/// </summary>
/// <remarks>
/// A stop is pending for a conversation from the start that went out until it is sent or superseded, and every edit in
/// the meantime pushes it back. Each pending stop belongs to the owner its start went through (a helper), and only that
/// owner's timer sends it or that owner's stop takes it: another owner cannot send it, so a start through another owner
/// replaces it with a stop of its own. Starts stay throttled (<see cref="OutgoingTypingThrottle"/>), and a stop goes
/// out at most once per pause. Not thread-safe: the caller locks.
/// </remarks>
public sealed class OutgoingTyping<TOwner>(TimeSpan idle) where TOwner : class
{
    private readonly Dictionary<string, (DateTimeOffset Due, TOwner Owner)> stops = new(StringComparer.Ordinal);

    public TimeSpan Idle => idle;

    /// <summary>A start went out through <paramref name="owner"/>. True when no stop owed on it was pending, so the
    /// caller has no timer running for it yet.</summary>
    public bool Started(string chat, TOwner owner, DateTimeOffset now)
    {
        var fresh = Owed(chat, owner) is null;
        stops[chat] = (now + idle, owner);
        return fresh;
    }

    /// <summary>
    /// The composer was edited. Only a conversation with a stop already pending moves: an edit is not typing that was
    /// sent, and an edit the app made itself arrives with no conversation at all.
    /// </summary>
    public void Activity(string? chat, DateTimeOffset now)
    {
        if (chat is not null && stops.TryGetValue(chat, out var pending)) stops[chat] = (now + idle, pending.Owner);
    }

    /// <summary>How long until the stop owed on <paramref name="owner"/> is due, or null when none is pending.</summary>
    public TimeSpan? Remaining(string chat, TOwner owner, DateTimeOffset now) => Owed(chat, owner) is { } due ? due - now : null;

    /// <summary>Takes the stop owed on <paramref name="owner"/> if it is due now; only one caller ever gets it.</summary>
    public bool TakeDue(string chat, TOwner owner, DateTimeOffset now)
    {
        if (Owed(chat, owner) is not { } due || due > now) return false;
        stops.Remove(chat);
        return true;
    }

    /// <summary>Takes the stop owed on <paramref name="owner"/> whenever it was due, because it is being sent now or can
    /// no longer be: a message went, typing ended, or the owner went.</summary>
    public bool Take(string chat, TOwner owner) => Owed(chat, owner) is not null && stops.Remove(chat);

    private DateTimeOffset? Owed(string chat, TOwner owner) =>
        stops.TryGetValue(chat, out var pending) && ReferenceEquals(pending.Owner, owner) ? pending.Due : null;
}
