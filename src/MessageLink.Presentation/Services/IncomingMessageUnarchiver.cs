using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Returns an archived conversation, or the archived merge that shows it, to the inbox when a new message arrives in it. The server runs it, once for
/// every client and whether or not any is running, since every message reaches the server first and the merges are its rows (ServerIncomingUnarchive).
/// A changed message is not necessarily a new arrival: providers also report edits, receipts and backfill.
/// </summary>
public sealed class IncomingMessageUnarchiver(IChatSettingsBackend settings, IMessageSender messages, PrivateState state, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<string, DateTimeOffset> connections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SeenMessages> seen = new(StringComparer.Ordinal);
    private const string Category = "incoming-unarchive";
    private int unnamed;
    private sealed record Attempt(DateTimeOffset Timestamp, HashSet<string> Ids);
    private sealed record SeenMessages(DateTimeOffset Timestamp, HashSet<string> Ids);

    /// <summary>
    /// The merge that shows a conversation, whose archive is the merge's own rather than its member's at the service, or null. Throws when the merges
    /// cannot be read, and the arrival is then left alone. Null: no merges.
    /// </summary>
    public Func<ChatSummary, CancellationToken, Task<MergedConversation?>>? MergeOf { get; init; }

    /// <summary>
    /// A new message arrived in a conversation a merge shows (<see cref="MergeOf"/>): its archive goes when the bool says (the arrival passed the
    /// watermark), and a manual sending choice the message ends goes whatever its archive. True when the merge returned to the inbox.
    /// </summary>
    public Func<ChatSummary, ChatMessage, bool, CancellationToken, Task<bool>>? MergeArrived { get; init; }

    /// <summary>
    /// For a conversation its service cannot archive from here and no merge shows: when Message Link's own archive of it
    /// was made (<see cref="LocalPreferenceChatReader"/>'s archive here), or null when it has none. Null: no such archives.
    /// </summary>
    public Func<ChatSummary, CancellationToken, Task<DateTimeOffset?>>? ArchivedHereAt { get; init; }

    /// <summary>
    /// A new message arrived in a conversation archived here (<see cref="ArchivedHereAt"/>) and passed the watermark: the archive goes only if
    /// it is still older than the message, so one the person made after it stays. True when the conversation returned to the inbox.
    /// </summary>
    public Func<ChatSummary, ChatMessage, CancellationToken, Task<bool>>? HereArrived { get; init; }

    /// <summary>
    /// How the provider's unarchive is asked for, given the conversation and the arrival's id (<see cref="ArrivalId"/>, the same for every reader of the event
    /// and for a replay of it). Null asks the settings port; the host passes it through its operation journal under that id, and a client of a server sends
    /// it with that id, so its server's journal makes every ask for one arrival, the clients' and its own, one.
    /// </summary>
    public Func<string, string, CancellationToken, Task<ChatSummary>>? Submit { get; init; }

    /// <summary>Where counts and fixed words go (an arrival left unasked because its event names no usable message).</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Whether this event returned a conversation or a merge to the inbox.</summary>
    public async Task<bool> ObserveAsync(RealtimeEvent change, CancellationToken token)
    {
        if (change.Kind is RealtimeKind.Connected or RealtimeKind.Disconnected or RealtimeKind.AuthenticationRequired or RealtimeKind.ResyncRequired)
        {
            var scope = change.Scope ?? "";
            // Reset this provider/account only. An account scope takes precedence over its provider scope.
            foreach (var key in connections.Keys.Where(key => key.StartsWith(scope, StringComparison.Ordinal)).ToArray()) connections.Remove(key);
            connections[scope] = change.Kind is RealtimeKind.Disconnected or RealtimeKind.AuthenticationRequired
                ? DateTimeOffset.MaxValue : change.ReceivedAt ?? time.GetUtcNow();
            return default;
        }
        if (change.Kind != RealtimeKind.MessageChanged || change.IsNewMessage != true || change.ChatId is not { } chatId || change.Ids is not { Count: > 0 }) return default;
        var since = connections.Where(pair => chatId.StartsWith(pair.Key, StringComparison.Ordinal))
            .OrderByDescending(pair => pair.Key.Length).Select(pair => pair.Value).FirstOrDefault(DateTimeOffset.MaxValue);
        if (since == DateTimeOffset.MaxValue) return default;
        var chatSettings = await settings.GetSettingsAsync(chatId, token);
        var group = MergeOf is null ? null : await MergeOf(chatSettings.Chat, token);
        if (chatSettings.Chat.IsSpam || chatSettings.Chat.MemberChatIds.Count != 0) return default;
        // A service that cannot archive from here has only Message Link's own archive to lift, which is read before any message is: an arrival in a
        // conversation it does not hold resolves nothing (Instagram's resolution is budgeted).
        var here = group is null && !chatSettings.CanArchive && ArchivedHereAt is not null ? await ArchivedHereAt(chatSettings.Chat, token) : null;
        if (group is null && !chatSettings.CanArchive && here is null) return default;
        // A merge an arrival changes nothing in reads no message: resolving one can be a service read (Instagram's is budgeted).
        if (group is { Archived: false, SendingRoute: null }) return default;

        ChatMessage? newest = null;
        foreach (var id in change.Ids.Distinct(StringComparer.Ordinal))
        {
            ChatMessage message;
            // An archive kept here is lifted from memory alone: the arrival's time is all it needs, and resolving can read the conversation
            // (Instagram's, past its budget for whole arrivals, when the conversation was opened before). One memory does not hold is left to
            // the clients, whose list preview lifts it too.
            try
            {
                message = here is not null && messages is IMessagePeek peek
                    ? await peek.PeekAsync(chatId, id, token) ?? throw new KeyNotFoundException()
                    : await messages.ResolveMessageAsync(chatId, id, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { continue; } // A removed/unavailable message must not hide another arrival in the batch.
            if (message.ChatId != chatId || message.Id != id || message.IsOutgoing || message.IsHidden || message.IsDeleted ||
                message.Type == "system" || message.EditedAt is not null || message.Timestamp < since || message.Timestamp > time.GetUtcNow().AddMinutes(1)) continue;
            if (seen.TryGetValue(chatId, out var previous))
            {
                if (message.Timestamp < previous.Timestamp || (message.Timestamp == previous.Timestamp && previous.Ids.Contains(id))) continue;
                if (message.Timestamp == previous.Timestamp) previous.Ids.Add(id);
                else seen[chatId] = new(message.Timestamp, [id]);
            }
            else seen[chatId] = new(message.Timestamp, [id]);
            if (newest is null || message.Timestamp > newest.Timestamp) newest = message;
        }
        if (newest is null) return default;
        // A newer text ends a merge's manual sending choice, in the inbox or not.
        if (group is { Archived: false }) { await MergeArrived!(chatSettings.Chat, newest, false, token); return default; }
        // Remember arrivals even in the inbox, so a later reaction cannot undo a deliberate archive.
        if (!(group?.Archived ?? (here is not null || chatSettings.Chat.IsArchived))) return default;
        var at = await state.EpochAsync();
        var profile = at.Profile;
        if (profile is null) return default;
        var attempt = await state.ReadAsync<Attempt>(profile, Category, chatId);
        var ids = new HashSet<string>(seen[chatId].Ids, StringComparer.Ordinal);
        if (attempt is not null)
        {
            if (newest.Timestamp < attempt.Timestamp || (newest.Timestamp == attempt.Timestamp && ids.IsSubsetOf(attempt.Ids))) return default;
            if (newest.Timestamp == attempt.Timestamp) ids.UnionWith(attempt.Ids);
        }
        // An ask under an id (a client of a server, or a server) needs the event to name the arrival; one that cannot is not asked for, and its
        // watermark is not written: the server, or the next arrival, returns the conversation.
        string? arrival = null;
        if (group is null && here is null && Submit is not null && (arrival = ArrivalId(chatId, change.Ids)) is null)
        {
            var count = Interlocked.Increment(ref unnamed);
            try { Log?.Invoke($"incoming unarchive unnamed n={count}"); } catch (Exception) { /* a logger that fails must not fail the feed */ }
            return default;
        }
        // Persist before submitting. A duplicate or cold-start replay cannot retry an uncertain mutation.
        // One watermark per conversation keeps this bounded by conversations, not message history.
        await state.WriteAsync(profile, Category, chatId, new Attempt(newest.Timestamp, ids));
        token.ThrowIfCancellationRequested();
        if (!await at.StillAsync()) return default;
        if (group is not null) return await MergeArrived!(chatSettings.Chat, newest, true, token);
        if (here is not null) return await HereArrived!(chatSettings.Chat, newest, token);
        var updated = Submit is null ? await settings.SetAsync(chatId, ChatSetting.Archived, false, token)
            : await Submit(chatId, arrival!, token);
        return !updated.IsArchived;
    }

    // The longest message id that names an arrival; a longer one is not a provider's id.
    private const int MaxArrivalId = 512;

    /// <summary>
    /// The arrival as one digest, from the event exactly as delivered: the conversation and the message ids it names (sorted, so their order does not matter),
    /// or null when it names none usable. Nothing this unarchiver resolved, remembered or wrote goes in, and nothing that differs between the server and its
    /// clients (not the profile, which a server keeps under its own key): every reader of one event, a client or the server, names it the same, so their asks
    /// are one operation in the server's journal. A later event names other messages, and so another arrival. The digest names no conversation.
    /// </summary>
    internal static string? ArrivalId(string chatId, IEnumerable<string> ids)
    {
        var named = ids.Where(id => !string.IsNullOrWhiteSpace(id) && id.Length <= MaxArrivalId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return named.Length == 0 ? null : NotificationIdentity.Hash("incoming-unarchive\n" + chatId + "\n" + string.Join("\n", named));
    }
}
