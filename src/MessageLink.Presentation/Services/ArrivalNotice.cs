using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>Why a new message's arrival is not announced, as far as the shared state says.</summary>
public enum ArrivalQuiet { Muted, Spam, Member, Snoozed }

/// <summary>
/// Whether a new message's arrival is announced, as far as the shared state says: the server's push to a phone and the
/// PC's own notification judge an arrival by this one rule, and each device's own settings (a service turned off, the
/// window in front) stay its own. An arrival returns an archived conversation to the inbox, which the server does for
/// every conversation and merge, so archive never quiets one; a mute (a timed one until its end), spam and a snooze do.
/// A merge's own mute, snooze and name stand in for its member's.
/// </summary>
public static class ArrivalNotice
{
    /// <summary>The conversation an arrival in <paramref name="chat"/> is announced as: under its merge's settings when
    /// <paramref name="group"/> (read from <paramref name="merges"/>) shows it, and in the inbox.</summary>
    public static ChatSummary Announced(ChatSummary chat, MergedConversations? merges, MergedConversation? group, DateTimeOffset now) =>
        (merges is null || group is null ? chat
            : chat with { IsMuted = merges.IsMuted(group.Id, now), MutedUntil = merges.MutedUntil(group.Id), Title = group.Title, SnoozedUntil = group.SnoozedUntil })
        with { IsArchived = false };

    /// <summary>Why an arrival in <paramref name="announced"/> (as <see cref="Announced"/> gives it) stays quiet, or
    /// null when it is announced.</summary>
    public static ArrivalQuiet? Quiet(ChatSummary announced, DateTimeOffset now) =>
        announced.IsMuted ? ArrivalQuiet.Muted
        : announced.IsSpam ? ArrivalQuiet.Spam
        : announced.MemberChatIds.Count != 0 ? ArrivalQuiet.Member
        : announced.SnoozedUntil > now ? ArrivalQuiet.Snoozed
        : null;
}
