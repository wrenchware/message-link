using System.Text.Json;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;

namespace MessageLink.App.Services;

// Versioned protected payloads, atomic replacement, and a per-record cross-process file lock.
public sealed class ProtectedNotificationStore : INotificationStore
{
    public static string DataDirectory => MessageLink.App.Services.AppPaths.Combine("Notifications-v1");
    private readonly string directory;
    public ProtectedNotificationStore() : this(DataDirectory) { }
    public ProtectedNotificationStore(string directory) => this.directory = directory;
    public async Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
    {
        if (!NotificationIdentity.IsValidId(id)) throw new ArgumentException("Invalid notification identity.");
        Directory.CreateDirectory(directory);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await using var lease = await LockAsync(Path.Combine(directory, id + ".lock"), deadline.Token).ConfigureAwait(false);
        var path = Path.Combine(directory, id + ".protected");
        NotificationRecord? previous = null;
        if (File.Exists(path))
        {
            if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("Invalid notification record.");
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            var decrypted = await new DataProtectionProvider().UnprotectAsync(CryptographicBuffer.CreateFromByteArray(bytes)).AsTask().ConfigureAwait(false);
            CryptographicBuffer.CopyToByteArray(decrypted, out var plain);
            try { previous = JsonSerializer.Deserialize<NotificationRecord>(plain) ?? throw new InvalidDataException("Invalid notification record."); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
            if (previous.Id != id || previous.Version != 1) throw new InvalidDataException("Unsupported notification record.");
        }
        var (next, result) = mutation(previous);
        if (next is not null && next != previous)
        {
            if (next.Id != id) throw new InvalidDataException("Mismatched notification identity.");
            var plain = JsonSerializer.SerializeToUtf8Bytes(next);
            byte[] encrypted;
            try
            {
                var buffer = await new DataProtectionProvider("LOCAL=user").ProtectAsync(CryptographicBuffer.CreateFromByteArray(plain)).AsTask().ConfigureAwait(false);
                CryptographicBuffer.CopyToByteArray(buffer, out encrypted);
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
            var temporary = path + ".tmp";
            await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough | FileOptions.Asynchronous))
            { await file.WriteAsync(encrypted, cancellationToken).ConfigureAwait(false); file.Flush(true); }
            File.Move(temporary, path, true);
            // A reminder Windows holds for later may be days away. The two-week sweep goes by file time, so its record's
            // time is its moment, and the sweep counts from when it is shown rather than from when it was set.
            if (next.ScheduledFor is { } due && due > DateTimeOffset.UtcNow)
                File.SetLastWriteTimeUtc(path, due.UtcDateTime);
        }
        return result;
    }
    // Every readable record of one profile, read under its own lock. One that cannot be read is skipped, not fatal.
    public async Task<IReadOnlyList<NotificationRecord>> ReadAllAsync(string profile, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directory)) return [];
        var records = new List<NotificationRecord>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.protected").ToArray())
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!NotificationIdentity.IsValidId(id)) continue;
            try { if (await UpdateAsync(id, prior => (prior, prior), cancellationToken) is { } record && record.Profile == profile) records.Add(record); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { /* Unreadable or locked elsewhere: left as it is. */ }
        }
        return records;
    }

    // Removes a record and then its lock file. The lock is held while the record goes, so no update is half-applied.
    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!NotificationIdentity.IsValidId(id)) return false;
        var lockPath = Path.Combine(directory, id + ".lock");
        var removed = false;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await using var lease = await LockAsync(lockPath, deadline.Token);
            var path = Path.Combine(directory, id + ".protected");
            if (File.Exists(path)) { File.Delete(path); removed = true; }
        }
        try { File.Delete(lockPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return removed;
    }

    // Once per launch of the main process, a minute after it settles and off the interface thread: removes records and
    // orphan locks untouched for two weeks (NotificationRecordSweep). Counts and a duration only.
    public async Task SweepAsync(Action<string> log, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), token);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = await Task.Run(() => NotificationRecordSweep.RunAsync(directory, DateTime.UtcNow - NotificationRecordSweep.Age, DeleteAsync, token), token);
            log($"notification records swept removed={result.Removed} kept={result.Kept} locks={result.Locks} " +
                $"ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { log($"notification records sweep failed error={ex.GetType().Name}"); }
    }

    private static async Task<FileStream> LockAsync(string path, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous); }
            catch (IOException) { await Task.Delay(50, token); }
        }
    }
}
