using System.Text.Json;
using Microsoft.Data.Sqlite;
using MessageLink.Core.Services;

namespace MessageLink.Storage;

/// <summary>Reads of a key-and-payload table (state.db's, a replica's) by many keys at once.</summary>
public static class SqliteKeys
{
    private const int ParallelUnprotectThreshold = 4;
    private static readonly int MaxUnprotectParallelism = Math.Min(Environment.ProcessorCount, 8);

    /// <summary>
    /// The payload of each of <paramref name="keys"/> that <paramref name="table"/> holds, in one statement: the keys
    /// go over as one JSON array rather than a parameter each, so a list of two thousand conversations is one read.
    /// <paramref name="where"/> narrows the rows further (a condition and <c>AND</c>, or empty).
    /// </summary>
    public static Dictionary<string, byte[]> Payloads(SqliteConnection connection, string table, string where, IReadOnlyList<string> keys)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT key, payload FROM {table} WHERE {where} key IN (SELECT value FROM json_each($keys))";
        command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(keys));
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        while (reader.Read()) found[reader.GetString(0)] = (byte[])reader[1];
        return found;
    }

    /// <summary>
    /// Unseals the payloads found for <paramref name="keys"/> into an array aligned with <paramref name="keys"/>.
    /// Small batches stay sequential; larger batches unseal in parallel so per-row DPAPI calls overlap.
    /// </summary>
    public static async Task<IReadOnlyList<byte[]?>> UnprotectManyAsync(
        IStateProtector protector, IReadOnlyList<string> keys, Dictionary<string, byte[]> found, CancellationToken cancellationToken = default)
    {
        var values = new byte[]?[keys.Count];
        if (found.Count == 0) return values;
        if (found.Count <= ParallelUnprotectThreshold)
        {
            for (var i = 0; i < keys.Count; i++)
                if (found.TryGetValue(keys[i], out var sealedValue))
                    values[i] = await protector.UnprotectAsync(sealedValue).ConfigureAwait(false);
            return values;
        }
        var entries = new KeyValuePair<string, byte[]>[found.Count];
        var pos = 0;
        foreach (var pair in found) entries[pos++] = pair;
        var plain = new byte[entries.Length][];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, entries.Length),
            new ParallelOptions { MaxDegreeOfParallelism = MaxUnprotectParallelism, CancellationToken = cancellationToken },
            async (index, _) => plain[index] = await protector.UnprotectAsync(entries[index].Value).ConfigureAwait(false)
        ).ConfigureAwait(false);
        var map = new Dictionary<string, byte[]>(entries.Length, StringComparer.Ordinal);
        for (var i = 0; i < entries.Length; i++) map[entries[i].Key] = plain[i];
        for (var i = 0; i < keys.Count; i++)
            if (map.TryGetValue(keys[i], out var value)) values[i] = value;
        return values;
    }
}
