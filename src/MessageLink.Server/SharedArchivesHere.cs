using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// Message Link's own archive of a conversation whose service cannot archive from here (Instagram), as the server reads
/// and lifts it: the clients' <c>chatpref:</c> archive row in its shared state, under the profile the store files rows
/// under, read as a client reads it (<see cref="LocalChatPreferenceStore.Decode"/>). The server changes it only as an
/// arrival does (<see cref="ServerIncomingUnarchive"/>): it removes the row while the archive is older than the message,
/// held to the row's rev, so an archive the person makes after the message, or meanwhile, is never undone.
/// </summary>
/// <remarks>Each client also lifts this archive when its list shows a newer message from someone else
/// (<see cref="LocalPreferenceChatReader"/>): a message that arrived while the server was down is never announced (a
/// new Instagram connection counts what it can already see as seen), so only that preview can lift it.</remarks>
internal sealed class SharedArchivesHere(SharedStateStore store)
{
    private const string Setting = nameof(ChatSetting.Archived);

    /// <summary>When the conversation was archived here, or null when it is not (or is no conversation whose archive is
    /// kept here). Throws when the store cannot be read.</summary>
    public async Task<DateTimeOffset?> ArchivedAtAsync(ChatSummary chat, CancellationToken cancellationToken) =>
        LocalPreferenceChatReader.ArchivesHere(chat.Id) && await store.ProfileAsync(cancellationToken).ConfigureAwait(false) is { } profile
            ? At((await store.LiveRowAsync(SharedCategories.ChatPreferenceKey(profile, chat.Id, Setting), cancellationToken).ConfigureAwait(false)).Value)
            : null;

    /// <summary>
    /// <paramref name="newest"/> arrived in <paramref name="chat"/>: its archive here goes if it is older than the message,
    /// removed only while the row is as read. False when there is none, it is as new as the message or newer, or the row
    /// moved meanwhile (a client wrote it, so it is the person's to keep).
    /// </summary>
    public async Task<bool> ArrivedAsync(ChatSummary chat, ChatMessage newest, CancellationToken cancellationToken)
    {
        if (await store.ProfileAsync(cancellationToken).ConfigureAwait(false) is not { } profile) return false;
        var key = SharedCategories.ChatPreferenceKey(profile, chat.Id, Setting);
        var (value, rev) = await store.LiveRowAsync(key, cancellationToken).ConfigureAwait(false);
        // As LocalPreferenceChatReader judges it: archived while nothing from someone else is newer than the archive.
        if (At(value) is not { } at || newest.Timestamp <= at) return false;
        try
        {
            // Removed as a client's own lift removes it (LocalChatPreferenceStore takes an archive off by removing it).
            await store.WriteOwnBatchAsync([(key, null)], cancellationToken: cancellationToken, ifRevs: [rev], asClient: true).ConfigureAwait(false);
            return true;
        }
        catch (SharedRowMovedException) { return false; }
    }

    // The moment a row's archive was made, or null when it holds none this version reads. A row has no moment of writing,
    // so an archive saved without its own counts as none, as a client reads it.
    private static DateTimeOffset? At(byte[]? value)
    {
        if (value is null) return null;
        try { return LocalChatPreferenceStore.Decode(JsonSerializer.Deserialize<LocalChatPreferenceStore.Entry>(value), written: null) is { On: true, At: { } at } ? at : null; }
        catch (Exception failure) when (failure is JsonException or InvalidDataException or NotSupportedException) { return null; }
    }
}
