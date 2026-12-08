using System.Security.Cryptography;
using MessageLink.Core.Services;

// A state.db stand-in in memory, for every suite that needs one. It keeps copies, as a file does, lists keys in ordinal
// order, and counts what it was asked to write. A check may make a key unreadable (as a row sealed by another user) or
// make writes to a key fail (as a full disk). A store that holds, records the order of, or scripts its operations for
// one suite stays in that suite.
internal sealed class MemoryState : IPrivateStateStore
{
    /// <summary>What is held now, by key. A check reads and changes it directly, outside any operation.</summary>
    public SortedDictionary<string, byte[]> Values { get; } = new(StringComparer.Ordinal);
    private int writes, deletes;
    /// <summary>The writes made, failed ones left out.</summary>
    public int Writes => Volatile.Read(ref writes);
    /// <summary>The deletes made, failed ones left out.</summary>
    public int Deletes => Volatile.Read(ref deletes);
    /// <summary>Keys whose read is refused as a row sealed elsewhere is.</summary>
    public HashSet<string> Unreadable { get; } = [];
    /// <summary>Keys whose write and delete fail as a full disk does.</summary>
    public HashSet<string> FailWrites { get; } = [];

    public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
    {
        lock (Values)
        {
            if (Unreadable.Contains(key)) throw new CryptographicException("Not sealed here.");
            return Task.FromResult(Values.TryGetValue(key, out var value) ? value.ToArray() : null);
        }
    }

    public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
    {
        lock (Values)
        {
            if (FailWrites.Contains(key)) throw new IOException("synthetic");
            Values[key] = value.ToArray();
            writes++;
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        lock (Values)
        {
            if (FailWrites.Contains(key)) throw new IOException("synthetic");
            Values.Remove(key);
            deletes++;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
    {
        lock (Values) return Task.FromResult<IReadOnlyList<string>>([.. Values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }
}
