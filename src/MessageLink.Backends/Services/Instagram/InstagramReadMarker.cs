using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Instagram;

/// <summary>
/// One account's rule for telling Instagram it has read a conversation: whether a read may be sent, at which item and
/// time, whether a read that failed a moment ago holds the next one back, and whether a read Instagram took has held.
/// Memory only: it reads nothing of Instagram, and the backend sends what <see cref="Plan"/> answers and tells it how
/// that went.
/// </summary>
/// <remarks>
/// "Newest message" comes in three ids here: a list row names it by Instagram's id, a list row's preview by a made-up
/// <c>:preview</c> id naming the message the row was drawn with, and a page the session holds by the app's id. Each is
/// turned into the next only in this class.
/// </remarks>
internal sealed class InstagramReadMarker(InstagramSessionKnowledge knowledge)
{
    /// <summary>
    /// How long a read for a conversation waits after the last one Instagram did not take: a read that failed is tried
    /// again only on the next look at the conversation, and a refusing or throttled Instagram is never asked faster.
    /// </summary>
    public static TimeSpan RetryAfterFailure { get; } = TimeSpan.FromMinutes(2);

    // More hidden items than this after the message read leave the read where it was asked for.
    private const int NoticesPassed = 20;

    private readonly object gate = new();
    // By Instagram's thread id, as the helper names it: when the last read there failed, and the last read Instagram
    // took. Not the app's id, which carries the account and slot it was made under: one thread is one timer however the
    // app named it, across a sign-out and a sign-in too. One entry per conversation, so bounded by the list.
    private readonly Dictionary<string, DateTimeOffset> failedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Taken> taken = new(StringComparer.Ordinal);
    // The order reads were taken and list reads began in.
    private long stamps;

    private readonly record struct Taken(long Stamp, string MessageId, long ReachedAt, InstagramChat? After, long AfterStamp);

    /// <summary>Whether a read of the conversation is offered at all: the account's own, and in the inbox.</summary>
    public bool Offered(InstagramIdentity identity, IReadOnlyList<InstagramChat> listed, string chatId) =>
        identity.Owns(chatId) && Inbox(Row(listed, identity.NativeChat(chatId)));

    /// <summary>
    /// What a read of <paramref name="chatId"/> asked at <paramref name="messageId"/> (the app's id, a list row's preview
    /// included) comes to: the Instagram item and time to send, or why nothing is sent.
    /// </summary>
    public InstagramReadPlan Plan(object connection, InstagramIdentity identity, IReadOnlyList<InstagramChat> listed, string chatId, string messageId,
        DateTimeOffset now)
    {
        var thread = identity.NativeChat(chatId);
        var row = Row(listed, thread);
        // A conversation can become a request after it was offered. The read is still not made, and said so.
        if (!Inbox(row)) return new InstagramReadPlan.Refusal(thread, InstagramReadRefusal.Request, row!.Folder);
        var (item, at, source, lifted) = Point(connection, identity, chatId, row, messageId);
        if (at <= 0) return new InstagramReadPlan.Refusal(thread, InstagramReadRefusal.NothingToReadAt);
        if (HoldsBack(thread, now)) return new InstagramReadPlan.Refusal(thread, InstagramReadRefusal.HeldBack);
        return new InstagramReadPlan.Send(messageId, thread, item, at, source, lifted);
    }

    /// <summary>Instagram took the read: the conversation is no longer held back, and the read is judged by the sweeps
    /// begun after it (<see cref="Kept"/>).</summary>
    public void Took(InstagramReadPlan.Send read)
    {
        lock (gate)
        {
            failedAt.Remove(read.Thread);
            taken[read.Thread] = new(++stamps, read.MessageId, read.At, null, 0);
        }
    }

    /// <summary>Instagram did not take the read: the conversation's next read waits <see cref="RetryAfterFailure"/>.</summary>
    public void Failed(InstagramReadPlan.Send read, DateTimeOffset now)
    {
        lock (gate)
        {
            if (failedAt.Count > 500) failedAt.Clear();
            failedAt[read.Thread] = now;
        }
    }

    /// <summary>A list read of this kind is beginning; its place in the order, for <see cref="Listed"/>.</summary>
    public InstagramListRead BeginList(InstagramPollRead kind)
    {
        lock (gate) return new(++stamps, kind == InstagramPollRead.Sweep);
    }

    /// <summary>
    /// What a list read said of its conversations. Only a sweep is Instagram's own answer for every conversation from
    /// after it began: a first-page read gives the rest from the helper's copy, which may be from before a read landed.
    /// </summary>
    public void Listed(InstagramListRead read, IEnumerable<InstagramChat> rows)
    {
        if (!read.Sweep) return;
        lock (gate)
            foreach (var row in rows)
                if (taken.TryGetValue(row.Id, out var last) && last.Stamp < read.Began && last.AfterStamp <= read.Began)
                    taken[row.Id] = last with { After = row, AfterStamp = read.Began };
    }

    /// <summary>
    /// Whether the read Instagram took of the conversation at the message held, for ReadDrift (InstagramReadKept): one
    /// already under way when the read landed can say unread for a read that worked, and sending it again is one more
    /// change on the account. Null for a conversation not <paramref name="identity"/>'s, until a sweep begun after the
    /// read has answered, or when the last read taken was asked at another message (another device's, taken
    /// meanwhile). Then whether it held: the conversation read, or unread with the list naming an item newer than the
    /// read reached, which keeps it unread rightly.
    /// </summary>
    public bool? Kept(InstagramIdentity identity, string chatId, string messageId)
    {
        if (!identity.Owns(chatId)) return null;
        var thread = identity.NativeChat(chatId);
        lock (gate)
        {
            if (!taken.TryGetValue(thread, out var read) || read.MessageId != messageId || read.After is not { } after) return null;
            return !after.Unread || after.Last is { } newest && newest.At > read.ReachedAt;
        }
    }

    /// <summary>Signed out: no read taken is judged any more. A conversation held back stays held back.</summary>
    public void SignedOut()
    {
        lock (gate) taken.Clear();
    }

    private bool HoldsBack(string thread, DateTimeOffset now)
    {
        lock (gate) return failedAt.TryGetValue(thread, out var at) && now - at < RetryAfterFailure;
    }

    private static InstagramChat? Row(IReadOnlyList<InstagramChat> listed, string thread) => listed.FirstOrDefault(row => row.Id == thread);

    /// <summary>
    /// Only the inbox. Instagram's spam folder is its hidden message requests, whose senders its own apps do not tell
    /// they were seen until one is accepted. A conversation not in the list is left to the helper, which knows its
    /// folder.
    /// </summary>
    private static bool Inbox(InstagramChat? row) => row is null || row.Folder == "inbox";

    /// <summary>
    /// Where a read of <paramref name="messageId"/> is sent: Instagram's id for a message and that message's own time,
    /// as upstream sends them. Where the message is not remembered, its id with the conversation's latest activity. A
    /// zero time is nothing to read at.
    /// </summary>
    /// <remarks>
    /// A list row's preview (a merged read marks a member with nothing on its page by it) is read at the message it
    /// names, which was the list's newest when the row was drawn. Not remembered, it takes the conversation's latest
    /// activity only while the list still names it newest: once a newer message has reached the list, that time is the
    /// newer one's, which the person never saw. A preview naming no message has nothing to read at. A preview's cutoff is
    /// the newest message the person could see, so the lift below still applies to it: it crosses only hidden items.
    ///
    /// A message of another conversation, by that conversation's preview or by its remembered copy, has nothing to read
    /// at: the thread would be sent with another thread's item and time.
    ///
    /// Instagram counts a conversation unread while this account's watermark is short of its newest item, and a
    /// reaction's notice is one: the app hides it, since the reaction shows on its message, so a read at the newest
    /// message shown left the conversation unread (seen on 0.1.513: 456 s short, 34 reads in a day). The read goes on
    /// to the item the list names newest when everything after the message is hidden, and only when
    /// <paramref name="connection"/>'s held page holds all of it, that item included. A message the person could see,
    /// even one at the same millisecond, or one the page doesn't hold, keeps the read where it was asked for.
    /// </remarks>
    private (string Item, long At, string Source, long LiftedMs) Point(object connection, InstagramIdentity identity, string chatId, InstagramChat? row,
        string messageId)
    {
        var preview = identity.Previewed(messageId);
        var asked = preview is { } named ? named.Message : messageId;
        var known = asked is null ? null : knowledge.Find(asked);
        if (asked is null || (preview is { } of && of.Chat != chatId) || (known is { } copy && copy.ChatId != chatId)) return ("", 0, "list", 0);
        if (known is not { } message || message.Timestamp.ToUnixTimeMilliseconds() <= 0)
        {
            var item = identity.NativeMessage(asked);
            return (item, preview is not null && row?.Last?.Id != item ? 0 : row?.At ?? 0, "list", 0);
        }
        var through = message;
        // From a millisecond before the message, so another item at the same time as it counts as after it. The read goes
        // only as far as the item the list names newest: a page that merely reaches that time may not hold it.
        if (row?.Last is { } last
            && knowledge.HeldHistory(connection, identity, row, message.Timestamp.AddMilliseconds(-1), NoticesPassed)
                is { Complete: true, Messages: [.., var newest] } after
            && newest.Id == identity.Message(last.Id)
            && after.Messages.All(item => item.Id == message.Id || item.IsHidden))
            through = newest;
        var reached = through.Timestamp.ToUnixTimeMilliseconds();
        return (identity.NativeMessage(through.Id), reached, "message", reached - message.Timestamp.ToUnixTimeMilliseconds());
    }
}

/// <summary>A list read's place in the order reads were taken and list reads began in, and whether it was a
/// sweep.</summary>
internal readonly record struct InstagramListRead(long Began, bool Sweep);

/// <summary>What a read asked of an Instagram conversation comes to.</summary>
internal abstract record InstagramReadPlan
{
    private InstagramReadPlan() { }

    /// <summary>
    /// Send it. <paramref name="MessageId"/> is the app's, as asked, a preview included;
    /// <paramref name="Thread"/> and <paramref name="Item"/> Instagram's, as sent. <paramref name="Source"/> says
    /// whether <paramref name="At"/> is the item's own time ("message") or the list's activity ("list"), and
    /// <paramref name="LiftedMs"/> how far past the message asked for the read was carried.
    /// </summary>
    public sealed record Send(string MessageId, string Thread, string Item, long At, string Source, long LiftedMs) : InstagramReadPlan;

    /// <summary>Not sent, and why, in the words the person is told and the line the Instagram log gets.</summary>
    public sealed record Refusal(string Thread, InstagramReadRefusal Reason, string? Folder = null) : InstagramReadPlan
    {
        public Sentence Sentence => Reason switch
        {
            InstagramReadRefusal.Request => Sentence.Of("Instagram doesn't mark message requests as read."),
            InstagramReadRefusal.HeldBack => Sentence.Of("Instagram refused this read a moment ago."),
            _ => Sentence.Of("Instagram can't mark this as read yet."),
        };

        public string? Line => Reason switch
        {
            InstagramReadRefusal.Request => InstagramLog.MarkReadSkipped(Thread, Folder),
            InstagramReadRefusal.HeldBack => InstagramLog.MarkReadFailed(Thread, "held_back"),
            _ => null,
        };
    }
}

internal enum InstagramReadRefusal
{
    /// <summary>Not in the inbox: a message request or spam, whose sender is never told it was seen.</summary>
    Request,
    /// <summary>No item and time to read at: a preview naming no message, a preview's message not remembered once the
    /// list names a newer one, another conversation's message, or a message neither remembered nor listed.</summary>
    NothingToReadAt,
    /// <summary>The conversation's last read failed less than <see cref="InstagramReadMarker.RetryAfterFailure"/>
    /// ago.</summary>
    HeldBack,
}

/// <summary>
/// ReadDrift's way of asking Instagram whether a read held: never Instagram itself (that is a request), and never the
/// copy passing through the router, which can come from a list read begun before the read landed. The account's own
/// <see cref="InstagramReadMarker.Kept"/>, from memory, asked again each grace until it answers or the patience runs
/// out.
/// </summary>
internal sealed class InstagramReadKept(Func<string, string, bool?> kept, TimeSpan? patience = null) : IReadKept
{
    public bool CopiesTell => false;
    // Past the poll's ten-minute sweep, the only list read a read is judged by.
    public TimeSpan Patience { get; } = patience ?? TimeSpan.FromMinutes(15);
    public Task<bool?> AskAsync(string chatId, string messageId, CancellationToken cancellationToken) => Task.FromResult(kept(chatId, messageId));
}
