namespace MessageLink.Presentation.Services;

/// <summary>
/// What another device's merges left out of this one's (a client of a Message Link server only): how many of this device's changes no longer held over them,
/// and the merges among those that were never made, by the id they would have had, each with the conversations it would have taken.
/// </summary>
public sealed record MergesDropped(int Changes, IReadOnlyDictionary<string, string[]> Unmade);

// The merges are one SharedRow: over a client's replica of a Message Link server, each change is kept until the server has taken it and made again over another
// device's merges when its write lost to them; one that no longer holds there (the conversation is in another merge now) throws as it would have, is left
// out, and is said to be (ChangedElsewhere). The in-process app and the loopback just write.
public sealed partial class MergedConversations
{
    // What a change is, for what the window is told if it is left out: a new merge's id and its members.
    private sealed record Note(string? Makes, string[] Members);

    /// <summary>
    /// Changes of this device's were left out because another device's merges no longer allow them, or because the replica could not bring these merges to
    /// the server's (a client of a server only). Raised off the interface thread.
    /// </summary>
    public event EventHandler<MergesDropped>? ChangedElsewhere;

    /// <summary>Completes once this device's own merge changes are done with (<see cref="SharedRow{T, TNote}.Settled"/>).</summary>
    public Task Settled => row.Settled;

    private void OnDropped(IReadOnlyList<Note> notes)
    {
        ChangedElsewhere?.Invoke(this, new(notes.Count, notes.Where(note => note.Makes is not null)
            .ToDictionary(note => note.Makes!, note => note.Members, StringComparer.Ordinal)));
    }
}
