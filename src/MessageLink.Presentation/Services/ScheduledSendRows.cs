using System.Globalization;
using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>How a scheduled message is drawn in its conversation: an outgoing row after everything else, marked with its time.</summary>
/// <remarks>
/// Its row has the scheduled message's own id, which is also the id the outbox gives it when it starts sending, so the
/// row on screen stays the same row from scheduled to sent. Scheduled rows are not messages yet: they never take the
/// receipt, the lock or Up's edit from the newest real message, and an export leaves them out.
/// </remarks>
public static class ScheduledSendRows
{
    public const string Scheduled = "LOCAL_SCHEDULED", NotSentPrefix = "LOCAL_NOT_SENT_";
    /// <summary>A message a client has asked its server to keep and has no answer for yet.</summary>
    public const string Scheduling = "LOCAL_SCHEDULING";
    /// <summary>A scheduled message on its way: the outbox has it, or a server's schedule is sending it.</summary>
    public const string Sending = "LOCAL_SENDING";

    /// <summary>Whether the message is a scheduled row drawn in its conversation: waiting, being scheduled or not sent (one on its way is drawn as a send).</summary>
    public static bool Is(ChatMessage message) => Is(message.Delivery.SendState);
    public static bool Is(string? sendState) => StatusOf(sendState) is { State: not ScheduledSendState.Sending };
    public static bool IsNotSent(string? sendState) => StatusOf(sendState) is { State: ScheduledSendState.NotSent };

    public static string SendState(ScheduledSend item) => item.State switch
    {
        ScheduledSendState.NotSent => NotSentPrefix + item.Reason.ToString().ToUpperInvariant(),
        // Between being marked as sending and the outbox taking it, which is one save. On a server's schedule it is the whole time the message is on its way.
        ScheduledSendState.Sending => Sending,
        ScheduledSendState.Waiting when item.Reason == ScheduledSendReason.Scheduling => Scheduling,
        _ => Scheduled,
    };

    /// <summary>The status a row's send state says (<see cref="SendState"/>), or null when it is no scheduled message's.</summary>
    public static ScheduledStatus? StatusOf(string? sendState) => sendState switch
    {
        Scheduled => new(ScheduledSendState.Waiting, ScheduledSendReason.None),
        Scheduling => new(ScheduledSendState.Waiting, ScheduledSendReason.Scheduling),
        Sending => new(ScheduledSendState.Sending, ScheduledSendReason.None),
        not null when sendState.StartsWith(NotSentPrefix, StringComparison.Ordinal)
            && Enum.TryParse<ScheduledSendReason>(sendState[NotSentPrefix.Length..], ignoreCase: true, out var reason)
            && !int.TryParse(sendState[NotSentPrefix.Length..], out _) => new(ScheduledSendState.NotSent, reason),
        _ => null,
    };

    // Drawn with what is still to go (protocol 37): its photos and files, read from the server by id as any attachment, and the words unless they went. A row of words alone is
    // drawn as a plain outgoing row.
    public static ChatMessage Row(ScheduledSend item, string? bubbleFamily = null)
    {
        var files = item.Attachments;
        var words = item.TextLeft;
        return new(item.Id, item.ChatId, "local:self", "You", item.Due, item.Id, files.Count > 0 && words.Length == 0 ? null : words, files.Count > 0 ? "media" : "text",
            true, false, false, null, item.ReplyToId, files, [], new(SendState(item), null, null, null, new Dictionary<string, bool?>()), bubbleFamily);
    }

    /// <summary>The words beside the row's clock or alert: "Scheduled for 8:00 PM" or "Not sent. Your Message Link Server wasn't running at 8:00 PM".</summary>
    public static string Describe(ScheduledStatus status, DateTimeOffset due, DateTimeOffset now) => Describe(status, When(due, now));

    /// <summary>As the other <see cref="Describe(ScheduledStatus, DateTimeOffset, DateTimeOffset)"/>, with the time already worded. The phone words each status the same
    /// (scheduledWords), which AndroidSharedRowsChecks holds it to.</summary>
    public static string Describe(ScheduledStatus status, string at) => status.State switch
    {
        ScheduledSendState.Waiting => status.Reason == ScheduledSendReason.Scheduling ? "Scheduling…" : "Scheduled for " + at,
        // On its way: drawn as a send, with a send's words.
        ScheduledSendState.Sending => "",
        _ => status.Reason switch
        {
            ScheduledSendReason.Closed => "Not sent. Your Message Link Server wasn't running at " + at,
            ScheduledSendReason.Offline => "Not sent. The service wasn't connected at " + at,
            ScheduledSendReason.Refused => "Not sent. The service couldn't take it at " + at,
            ScheduledSendReason.Late => "Not sent. Message Link Server couldn't send it at " + at,
            ScheduledSendReason.Account => "Not sent. A different account is signed in now",
            ScheduledSendReason.Moved => "Not sent. Scheduled for " + at + " on this PC, before Message Link moved to its server",
            ScheduledSendReason.Unconfirmed => "Not sent. The server never confirmed it was scheduled for " + at,
            // Held by a restore before its time (ServerScheduledSends.HeldByRestore). The only way to not sent without a reason.
            ScheduledSendReason.None => "Not sent. Held after a restore. It was scheduled for " + at,
            // A client's own, for a message drawn while its server answers: never not sent.
            ScheduledSendReason.Scheduling => "",
            _ => "",
        },
    };

    // "8:00 PM" today, "tomorrow 8:00 AM", otherwise the day: "Tue 29 Sep 8:00 AM" in the reader's own format.
    public static string When(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var time = local.ToString("t", CultureInfo.CurrentCulture);
        var days = (local.Date - today).Days;
        return days switch
        {
            0 => time,
            1 => "tomorrow " + time,
            -1 => "yesterday " + time,
            _ => local.ToString("ddd d MMM", CultureInfo.CurrentCulture) + " " + time,
        };
    }
}
