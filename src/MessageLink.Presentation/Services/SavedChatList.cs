using System.Security.Cryptography;
using System.Text.Json;
using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The conversation list as last seen, kept for the next launch to draw before any provider connects: conversations
/// grouped into 64 deterministic hash buckets (<c>bucket:00</c>..<c>bucket:3F</c>) beside an <c>index</c> row naming
/// them in list order and a <c>buckets</c> row naming the non-empty buckets, under <see cref="Category"/>. A list with
/// no server keeps what it showed; a client of a server keeps the server's rows with where they stand in its feed
/// (ListFollower), which it follows on from at its next start.
/// </summary>
/// <remarks>
/// <para>A save writes only the buckets that changed since the last one, with the index when the order or the set moved
/// and the bucket list when a bucket became non-empty or empty, all in one batch
/// (<see cref="PrivateState.WriteBatchAsync"/>), so a crash leaves the buckets and the index that names them agreeing.
/// It serializes and compares off the caller's thread: the whole list as one blob measures about a megabyte
/// (<c>save_kb=975</c>), too much to serialize on the interface thread after every change, while 64 buckets keep startup
/// recall to at most 64 decryption calls.</para>
/// <para>Older layouts (per-conversation <c>row:&lt;id&gt;</c> rows or the single <c>cache</c>/<c>chats</c> blob) are
/// read once and migrated into buckets in one batch.</para>
/// <para>Saves take turns, and the newest list a caller hands over is the one that lands; the list the buckets were
/// last saved from is held, by reference and by bucket digest, to know what changed.</para>
/// </remarks>
public sealed class SavedChatList(PrivateState state)
{
    /// <summary>The rows' category. Not under <c>cache</c>, whose rows the store trims to the newest 64 conversation copies; left out of backups.</summary>
    public const string Category = "chat-list";
    internal const int BucketCount = 64;
    internal const string IndexId = "index";
    internal const string BucketsId = "buckets";
    // Where a list followed from a server stands in its feed (ListFollower): written in the same batch as the rows it describes, so the two always agree.
    // A list saved by an earlier build has none, and is followed from the start again.
    internal const string PositionId = "position";
    internal static string RowId(string chatId) => "row:" + chatId;
    internal static int BucketIndex(string chatId)
    {
        uint hash = 2166136261u;
        for (var i = 0; i < chatId.Length; i++)
        {
            hash ^= chatId[i];
            hash *= 16777619u;
        }
        return (int)(hash & (BucketCount - 1));
    }
    internal static string BucketId(int index) => BucketIds[index];
    internal static string BucketIdOf(string chatId) => BucketIds[BucketIndex(chatId)];
    private static readonly string[] BucketIds = [.. Enumerable.Range(0, BucketCount).Select(i => $"bucket:{i:X2}")];
    private static readonly string[] MetaIds = [IndexId, BucketsId, PositionId];
    private static readonly string[] IndexAndBucketsIds = [IndexId, BucketsId];
    private const int ParallelDecodeThreshold = 4;
    private static readonly int MaxDecodeParallelism = Math.Min(Environment.ProcessorCount, 8);
    private const string BlobCategory = "cache", BlobId = "chats";

    private readonly SemaphoreSlim turn = new(1, 1);
    // What the buckets on disk hold for `profile`: each conversation's summary as last saved, each bucket's count,
    // digest and on-disk presence, the sorted active bucket list, and the index's order. A profile not read or saved
    // yet this run has none, so its first save writes every active bucket and removes stale buckets or legacy rows.
    private string? profile;
    private Dictionary<string, ChatSummary> savedById = new(StringComparer.Ordinal);
    private int[] savedBucketCounts = new int[BucketCount];
    private UInt128?[] savedBucketDigests = new UInt128?[BucketCount];
    private bool[] savedBucketActive = new bool[BucketCount];
    private int[]? savedBucketsList;
    private string[] order = [];
    private bool orderKnown;
    // Where the rows on disk stand in their server's feed, once known for this profile (read with them, or written).
    private string? positionProfile;
    private string? position;
    private bool positionKnown;

    /// <summary>The list as last saved for <paramref name="profile"/>, in list order; null when nothing was. Moves older layouts into buckets once.</summary>
    public async Task<ChatSummary[]?> ReadAsync(string profile)
    {
        await turn.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                var meta = await state.ReadManyAsync(profile, Category, MetaIds).ConfigureAwait(false);
                var indexBytes = meta[0];
                if (indexBytes is null)
                {
                    var blob = await state.ReadAsync<ChatSummary[]>(profile, BlobCategory, BlobId).ConfigureAwait(false);
                    if (blob is null) return null;
                    // Drawn whether or not it could be moved (the disk full, a row that would not seal): the move is tried again at the next save.
                    try { await SaveRowsAsync(profile, blob, migrating: true, dropBlobOverride: true).ConfigureAwait(false); }
                    catch (Exception) { Forget(); }
                    return blob;
                }
                var index = JsonSerializer.Deserialize<string[]>(indexBytes, PrivateStateJson.Options);
                if (index is null) return null;
                var readPosition = meta[2] is { } posBytes ? JsonSerializer.Deserialize<string>(posBytes, PrivateStateJson.Options) : null;

                if (meta[1] is { } bucketsBytes)
                {
                    var rawBuckets = JsonSerializer.Deserialize<int[]>(bucketsBytes, PrivateStateJson.Options) ?? [];
                    var activeBuckets = NormalizeBuckets(rawBuckets);
                    var bucketIds = new string[activeBuckets.Length];
                    for (var i = 0; i < activeBuckets.Length; i++) bucketIds[i] = BucketIds[activeBuckets[i]];
                    var values = activeBuckets.Length == 0
                        ? Array.Empty<byte[]?>()
                        : await state.ReadManyAsync(profile, Category, bucketIds).ConfigureAwait(false);

                    var decoded = new (ChatSummary[]? Chats, UInt128? Digest)[activeBuckets.Length];
                    void DecodeBucket(int i)
                    {
                        if (values[i] is not { } json) return;
                        ChatSummary[]? bucketChats;
                        try { bucketChats = JsonSerializer.Deserialize<ChatSummary[]>(json, PrivateStateJson.Options); }
                        catch (JsonException) { return; }
                        if (bucketChats is null) return;
                        var b = activeBuckets[i];
                        var inOrder = true;
                        string? prevId = null;
                        for (var j = 0; j < bucketChats.Length; j++)
                        {
                            var chat = bucketChats[j];
                            if (chat is null || chat.Id is null || BucketIndex(chat.Id) != b)
                            {
                                inOrder = false;
                                continue;
                            }
                            if (prevId is not null && string.CompareOrdinal(prevId, chat.Id) >= 0) inOrder = false;
                            prevId = chat.Id;
                        }
                        decoded[i] = (bucketChats, inOrder ? Digest(json) : null);
                    }
                    if (activeBuckets.Length > ParallelDecodeThreshold)
                        Parallel.For(0, activeBuckets.Length, new ParallelOptions { MaxDegreeOfParallelism = MaxDecodeParallelism }, DecodeBucket);
                    else
                        for (var i = 0; i < activeBuckets.Length; i++) DecodeBucket(i);

                    var byId = new Dictionary<string, ChatSummary>(index.Length, StringComparer.Ordinal);
                    var bucketActive = new bool[BucketCount];
                    var bucketDigests = new UInt128?[BucketCount];
                    var bucketRawCounts = new int[BucketCount];
                    var bucketInOrder = new bool[BucketCount];
                    for (var i = 0; i < activeBuckets.Length; i++)
                    {
                        var b = activeBuckets[i];
                        if (values[i] is null) continue;
                        bucketActive[b] = true;
                        var (bucketChats, digest) = decoded[i];
                        if (bucketChats is null) continue;
                        var inOrder = digest is not null;
                        foreach (var chat in bucketChats)
                        {
                            if (chat is null || chat.Id is null || BucketIndex(chat.Id) != b || !byId.TryAdd(chat.Id, chat))
                            {
                                inOrder = false;
                                continue;
                            }
                        }
                        bucketRawCounts[b] = bucketChats.Length;
                        bucketInOrder[b] = inOrder;
                        if (inOrder) bucketDigests[b] = digest;
                    }

                    var chats = new List<ChatSummary>(index.Length);
                    var known = new Dictionary<string, ChatSummary>(index.Length, StringComparer.Ordinal);
                    var bucketCounts = new int[BucketCount];
                    for (var i = 0; i < index.Length; i++)
                    {
                        var id = index[i];
                        if (!byId.TryGetValue(id, out var chat) || !known.TryAdd(id, chat)) continue;
                        chats.Add(chat);
                        bucketCounts[BucketIndex(id)]++;
                    }
                    for (var b = 0; b < BucketCount; b++)
                        if (!bucketInOrder[b] || bucketCounts[b] != bucketRawCounts[b]) bucketDigests[b] = null;

                    Know(profile, known, bucketCounts, bucketDigests, bucketActive, activeBuckets, index, orderKnown: true);
                    (positionProfile, position, positionKnown) = (profile, readPosition, true);
                    return chats.ToArray();
                }

                // Legacy per-row format (`index` exists, no `buckets`): read `row:<id>` and migrate into buckets once.
                var legacyValues = index.Length == 0
                    ? Array.Empty<byte[]?>()
                    : await state.ReadManyAsync(profile, Category, index.Select(RowId).ToArray()).ConfigureAwait(false);
                var legacyChats = new List<ChatSummary>(index.Length);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < index.Length; i++)
                {
                    if (legacyValues[i] is not { } json) continue;
                    ChatSummary? chat;
                    try { chat = JsonSerializer.Deserialize<ChatSummary>(json, PrivateStateJson.Options); }
                    catch (JsonException) { continue; }
                    if (chat is null || chat.Id != index[i] || !seen.Add(chat.Id)) continue;
                    legacyChats.Add(chat);
                }
                var result = legacyChats.ToArray();
                try
                {
                    await SaveRowsAsync(profile, result, migrating: true, followed: null, legacyRowsToDrop: index, existingIndex: index).ConfigureAwait(false);
                    (positionProfile, position, positionKnown) = (profile, readPosition, true);
                }
                catch (Exception)
                {
                    // Drawn whether or not migration succeeded; keep the position for this launch and retry migration on the next save.
                    Forget();
                    (positionProfile, position, positionKnown) = (profile, readPosition, false);
                }
                return result;
            }).ConfigureAwait(false);
        }
        catch (Exception) { Forget(); throw; }
        finally { turn.Release(); }
    }

    /// <summary>Where the list <see cref="ReadAsync"/> last read for <paramref name="profile"/> stands in its server's feed; null when it was saved with none.</summary>
    public string? PositionOf(string profile) => positionProfile == profile ? position : null;

    /// <summary>
    /// Saves <paramref name="chats"/> (the caller's own copy, not changed after) as the list for <paramref name="profile"/>, with
    /// <paramref name="followed"/>, where that list stands in its server's feed, in the same batch.
    /// </summary>
    public async Task SaveAsync(string profile, IReadOnlyList<ChatSummary> chats, string? followed = null)
    {
        await turn.WaitAsync().ConfigureAwait(false);
        try { await Task.Run(() => SaveRowsAsync(profile, chats, migrating: false, followed)).ConfigureAwait(false); }
        catch (Exception) { Forget(); throw; }
        finally { turn.Release(); }
    }

    private async Task SaveRowsAsync(string profile, IReadOnlyList<ChatSummary> chats, bool migrating, string? followed = null,
        bool dropBlobOverride = false, string[]? legacyRowsToDrop = null, string[]? existingIndex = null)
    {
        var dropBlob = dropBlobOverride;
        if (migrating)
        {
            Know(profile, new(StringComparer.Ordinal), new int[BucketCount], new UInt128?[BucketCount], new bool[BucketCount], null,
                existingIndex ?? [], orderKnown: existingIndex is not null);
            positionKnown = false;
        }
        else if (this.profile != profile)
        {
            // What this profile's index and bucket list name, so stale buckets or legacy rows are removed without reading their contents.
            // With no index (or none readable) the older build's blob goes in the same batch, whether or not it was read.
            string[]? named = null;
            int[]? oldBuckets = null;
            try
            {
                var meta = await state.ReadManyAsync(profile, Category, IndexAndBucketsIds).ConfigureAwait(false);
                if (meta[0] is { } indexBytes)
                {
                    try { named = JsonSerializer.Deserialize<string[]>(indexBytes, PrivateStateJson.Options); }
                    catch (JsonException) { named = null; }
                }
                if (meta[1] is { } bucketsBytes)
                {
                    try { oldBuckets = NormalizeBuckets(JsonSerializer.Deserialize<int[]>(bucketsBytes, PrivateStateJson.Options) ?? []); }
                    catch (JsonException) { oldBuckets = null; }
                }
            }
            catch (Exception) { named = null; oldBuckets = null; }
            dropBlob = named is null;
            var priorActive = new bool[BucketCount];
            if (oldBuckets is not null)
                foreach (var b in oldBuckets) priorActive[b] = true;
            else if (named is not null)
                legacyRowsToDrop = named;
            Know(profile, new(StringComparer.Ordinal), new int[BucketCount], new UInt128?[BucketCount], priorActive, oldBuckets,
                named ?? [], orderKnown: named is not null);
            positionKnown = false;
        }

        var nextById = new Dictionary<string, ChatSummary>(chats.Count, StringComparer.Ordinal);
        var ids = new List<string>(chats.Count);
        var nextBuckets = new List<ChatSummary>?[BucketCount];
        for (var i = 0; i < chats.Count; i++)
        {
            var chat = chats[i];
            if (!nextById.TryAdd(chat.Id, chat)) continue;
            ids.Add(chat.Id);
            var b = BucketIndex(chat.Id);
            (nextBuckets[b] ??= []).Add(chat);
        }

        var changes = new List<(string Category, string Id, byte[]? Json)>();
        var nextBucketCounts = new int[BucketCount];
        var nextBucketDigests = new UInt128?[BucketCount];
        var nextBucketActive = new bool[BucketCount];
        var activeList = new List<int>(BucketCount);

        for (var b = 0; b < BucketCount; b++)
        {
            var list = nextBuckets[b];
            if (list is null || list.Count == 0)
            {
                if (savedBucketActive[b]) changes.Add((Category, BucketIds[b], null));
                continue;
            }
            nextBucketActive[b] = true;
            nextBucketCounts[b] = list.Count;
            activeList.Add(b);
            if (savedBucketActive[b] && savedBucketDigests[b] is { } priorDigest && list.Count == savedBucketCounts[b] && AllSameReference(list, savedById))
            {
                nextBucketDigests[b] = priorDigest;
                continue;
            }
            list.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
            var json = JsonSerializer.SerializeToUtf8Bytes(list, PrivateStateJson.Options);
            var digest = Digest(json);
            nextBucketDigests[b] = digest;
            if (!savedBucketActive[b] || savedBucketDigests[b] != digest)
                changes.Add((Category, BucketIds[b], json));
        }

        if (legacyRowsToDrop is { Length: > 0 })
        {
            var dropped = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in legacyRowsToDrop)
                if (dropped.Add(id)) changes.Add((Category, RowId(id), null));
        }

        var nextBucketsList = activeList.ToArray();
        if (savedBucketsList is null || !nextBucketsList.SequenceEqual(savedBucketsList))
            changes.Add((Category, BucketsId, JsonSerializer.SerializeToUtf8Bytes(nextBucketsList, PrivateStateJson.Options)));
        if (!orderKnown || !ids.SequenceEqual(order, StringComparer.Ordinal))
            changes.Add((Category, IndexId, JsonSerializer.SerializeToUtf8Bytes(ids, PrivateStateJson.Options)));
        if (dropBlob) changes.Add((BlobCategory, BlobId, null));
        // Whenever any bucket or index row changes alongside a followed feed position, rewrite the position in the
        // same batch so a concurrent process cannot leave a newer disk position paired with this snapshot's older rows.
        if (followed is not null && (changes.Count > 0 || !positionKnown || positionProfile != profile || followed != position))
            changes.Add((Category, PositionId, JsonSerializer.SerializeToUtf8Bytes(followed, PrivateStateJson.Options)));
        if (changes.Count > 0) await state.WriteBatchAsync(profile, changes).ConfigureAwait(false);
        Know(profile, nextById, nextBucketCounts, nextBucketDigests, nextBucketActive, nextBucketsList, ids, orderKnown: true);
        if (followed is not null) (positionProfile, position, positionKnown) = (profile, followed, true);
    }

    private static bool AllSameReference(List<ChatSummary> list, Dictionary<string, ChatSummary> savedById)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var chat = list[i];
            if (!savedById.TryGetValue(chat.Id, out var before) || !ReferenceEquals(before, chat)) return false;
        }
        return true;
    }

    private static int[] NormalizeBuckets(int[] buckets)
    {
        if (buckets.Length == 0) return [];
        var present = new bool[BucketCount];
        var count = 0;
        for (var i = 0; i < buckets.Length; i++)
        {
            var b = buckets[i];
            if ((uint)b < BucketCount && !present[b]) { present[b] = true; count++; }
        }
        var result = new int[count];
        var pos = 0;
        for (var b = 0; b < BucketCount; b++)
            if (present[b]) result[pos++] = b;
        return result;
    }

    private void Know(string profile, Dictionary<string, ChatSummary> rows, int[] bucketCounts, UInt128?[] bucketDigests,
        bool[] bucketActive, int[]? bucketsList, IReadOnlyList<string> index, bool orderKnown)
    {
        this.profile = profile;
        savedById = rows;
        savedBucketCounts = bucketCounts;
        savedBucketDigests = bucketDigests;
        savedBucketActive = bucketActive;
        savedBucketsList = bucketsList;
        order = [.. index];
        this.orderKnown = orderKnown;
    }

    // A save or read that failed may have left the buckets anywhere: the next save starts over from the index and bucket list.
    private void Forget()
    {
        profile = null;
        positionProfile = null;
        position = null;
        positionKnown = false;
    }

    private static UInt128 Digest(ReadOnlySpan<byte> json)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(json, hash);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(hash);
    }
}
