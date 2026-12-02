using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

// Every notification shown while the window is away, and every snooze reminder, leaves a record and a lock file, and
// without this sweep only the Google reset removes them, so the folder only grows. The records exist to stop one message being
// announced twice and to carry a toast's buttons: a toast expires after a day, repeats give up after a day, and a new
// connection only announces messages from its own start, so a record untouched for two weeks can never be asked for
// again. A toast clicked after its record is gone takes the existing "That notification has expired" path.
//
// Decided from file times alone: nothing is decrypted. A record goes through the store's own delete, which takes its
// lock first. A lock with no record goes only while this holds it exclusively, so a lock another process is using, and
// the record it is about to write, are left alone. Separate from the store so the harness, which cannot load the
// store's Windows data protection, runs the real sweep.
internal static class NotificationRecordSweep
{
    public static readonly TimeSpan Age = TimeSpan.FromDays(14);

    public readonly record struct Result(int Removed, int Kept, int Locks);

    public static async Task<Result> RunAsync(string directory, DateTime cutoffUtc, Func<string, CancellationToken, Task<bool>> deleteRecord,
        CancellationToken token)
    {
        if (!Directory.Exists(directory)) return default;
        int removed = 0, kept = 0, locks = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.protected").ToArray())
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(path);
            if (!NotificationIdentity.IsValidId(id)) continue;
            try
            {
                if (File.GetLastWriteTimeUtc(path) >= cutoffUtc) { kept++; continue; }
                if (await deleteRecord(id, token)) removed++;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            // Held elsewhere past the store's deadline, or not removable: the next launch tries again.
            catch (Exception) { kept++; }
        }
        foreach (var path in Directory.EnumerateFiles(directory, "*.lock").ToArray())
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(path);
            if (!NotificationIdentity.IsValidId(id)) continue;
            var record = Path.Combine(directory, id + ".protected");
            try
            {
                if (File.Exists(record) || File.GetLastWriteTimeUtc(path) >= cutoffUtc) continue;
                // Opened the way the store locks, so this fails while anyone holds it. Sharing delete lets the file go
                // while it is still held: nobody can take the lock between the check below and the removal.
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete))
                {
                    if (File.Exists(record)) continue;
                    File.Delete(path);
                }
                locks++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* In use, or already gone. */ }
        }
        return new(removed, kept, locks);
    }
}
