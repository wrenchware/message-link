using System.Text.Json;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Where a server's client saves its thread copies (IThreadCopyStore): one protected row per conversation and profile,
/// among the expendable copies the store keeps to its newest 64 (<c>cache:</c>).
/// </summary>
/// <remarks>
/// Earlier builds saved each conversation's drawn history under <c>history:</c>, with no revision. Such a copy can only be
/// joined to a fresh read by guessing where the two meet, which is what this store replaces, so none is read: the first
/// save of a conversation in a run removes its old row, and the store's own trim takes the rest as new copies are
/// written. A conversation with no copy here is read from the server's newest, as it would be on a new device.
/// </remarks>
public sealed class SavedThreadCopies(PrivateState state) : IThreadCopyStore
{
    private const string Category = "cache", Prefix = "thread:", Earlier = "history:";
    // Conversations whose row from an earlier build was removed this run.
    private readonly HashSet<string> cleared = new(StringComparer.Ordinal);

    // Parsed off the caller's thread: a copy of a thousand messages takes a while, and a caller may be the window's.
    public Task<SavedThreadCopy?> ReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        if (await state.ProfileAsync() is not { } profile) return null;
        var saved = await state.ReadAsync<SavedThreadCopy>(profile, Category, Prefix + chatId);
        return saved is { Revision.Length: > 0 } ? saved : null;
    }, cancellationToken);

    public async Task WriteAsync(string chatId, SavedThreadCopy copy, bool keepPlace = false, CancellationToken cancellationToken = default)
    {
        if (await state.ProfileAsync() is not { } profile) return;
        var json = await Task.Run(() => JsonSerializer.SerializeToUtf8Bytes(copy, PrivateStateJson.Options), cancellationToken).ConfigureAwait(false);
        if (keepPlace)
        {
            await state.WriteJsonAsync(profile, Category, Prefix + chatId, json, inPlace: true).ConfigureAwait(false);
            return;
        }
        bool first;
        lock (cleared) first = cleared.Add(chatId);
        if (first) await state.WriteBatchAsync(profile, [(Category, Prefix + chatId, json), (Category, Earlier + chatId, null)]).ConfigureAwait(false);
        else await state.WriteJsonAsync(profile, Category, Prefix + chatId, json).ConfigureAwait(false);
    }

    public async Task RemoveAsync(string chatId, CancellationToken cancellationToken = default)
    {
        if (await state.ProfileAsync() is not { } profile) return;
        await state.WriteBatchAsync(profile, [(Category, Prefix + chatId, null), (Category, Earlier + chatId, null)]).ConfigureAwait(false);
    }
}
