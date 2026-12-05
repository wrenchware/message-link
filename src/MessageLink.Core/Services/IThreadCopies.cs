using MessageLink.Core.Messaging;

namespace MessageLink.Core.Services;

/// <summary>
/// The thread copies a server's client keeps (docs/GLOSSARY.md: thread copy, cached copy): each conversation's messages
/// from its newest down, with the server revision they reach, held in memory while in use and saved on this device
/// between runs. A conversation view draws what this says. Reading a conversation's newest messages through the client's
/// <see cref="IChatReader"/> brings its copy up to date with the server, asking only for what changed since its revision.
/// </summary>
public interface IThreadCopies
{
    /// <summary>The copy held in memory as it is now; null when none is held.</summary>
    ThreadCopyView? Copy(string chatId);

    /// <summary>
    /// The copy held in memory, else the one saved on this device, which is then held, stale until it is read. Asks the
    /// server nothing.
    /// </summary>
    Task<ThreadCopyView?> RecallAsync(string chatId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The messages this device keeps of a conversation, held or saved, without holding it: a look that takes no place
    /// among the copies held. Null when it keeps none.
    /// </summary>
    Task<IReadOnlyList<ChatMessage>?> KeptAsync(string chatId, CancellationToken cancellationToken = default);

    /// <summary>
    /// One page older than the held copy's oldest message, read from the server's whole copy and kept in this one; the
    /// copy after it. Null when nothing is held to read on from, or the page could not be read.
    /// </summary>
    Task<ThreadCopyView?> OlderAsync(string chatId, CancellationToken cancellationToken = default);

    /// <summary>
    /// A conversation read ahead of its opening: its saved copy held, then brought up to date from what the server already
    /// holds (<c>history.sync</c> held only, protocol 34), which reads no service and queues no read behind it. A copy it
    /// answers is current, as after an opening. One the server does not hold yet is refused and left as it was. A server
    /// below 34 is asked nothing.
    /// </summary>
    Task<ReadAhead> ReadAheadAsync(string chatId, CancellationToken cancellationToken = default);

    /// <summary>The copy goes from memory and from this device: its conversation was deleted, or its account reset.</summary>
    void Forget(string chatId);

    /// <summary>
    /// A held copy took a change from the server, raised off the caller's thread: a view drawing that conversation draws it
    /// again, since the change can come after the read its own batch made.
    /// </summary>
    event Action<string>? Changed;

    /// <summary>Waits until every copy owed to this device is saved: a client closing.</summary>
    Task FlushAsync();
}

/// <summary>
/// A thread copy as its owner says it is: its messages oldest first; whether more lie before them; whether it holds as
/// many as it keeps (the rest are read from the server, not kept); whether it was read from the server since the
/// connection began or since it was filled from its saved copy (fresh, as against stale); and the revision it reaches.
/// </summary>
public sealed record ThreadCopyView(IReadOnlyList<ChatMessage> Messages, bool MoreOlder, bool Full, bool Fresh, string Revision);

/// <summary>What a read ahead came to (<see cref="IThreadCopies.ReadAheadAsync"/>): the copy is current; the server did not
/// hold the conversation, or did not answer; or the server is too old to be asked, and nothing was sent.</summary>
public enum ReadAhead { Kept, Refused, NotSupported }

/// <summary>Where a client saves its thread copies between runs, one per conversation.</summary>
public interface IThreadCopyStore
{
    Task<SavedThreadCopy?> ReadAsync(string chatId, CancellationToken cancellationToken = default);
    /// <summary>Saves a copy. <paramref name="keepPlace"/>: one brought up to date while nobody had it open, which keeps its
    /// place among the copies a store trims oldest first, since it was not used.</summary>
    Task WriteAsync(string chatId, SavedThreadCopy copy, bool keepPlace = false, CancellationToken cancellationToken = default);
    Task RemoveAsync(string chatId, CancellationToken cancellationToken = default);
}

/// <summary>A saved thread copy: at most the newest 1,000 messages, oldest first, and the server revision they reach.</summary>
public sealed record SavedThreadCopy(ChatMessage[] Messages, string Revision, bool MoreOlder);
