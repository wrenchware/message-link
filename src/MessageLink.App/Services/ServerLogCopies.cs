using MessageLink.Core.Backend;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// This PC's copies of a Message Link Server's logs (<c>host.logs</c>, protocol 18), kept under the data root's <see cref="FolderName"/> and refreshed about once a
/// minute while this PC is the server's client, so they can be read here (the log viewer lists them) without a shell on the server. Each pass asks every
/// log from where the last one stopped and appends what came; a log the server started again (shorter than the copy, or a different first line) starts its
/// copy over, and a copy past <see cref="Cap"/> keeps one older part beside it. A server that refuses this device (not its owner), does not give logs, or
/// is older than 18 ends the loop for this run, in one line. Plain C# so the harness runs it against a server.
/// </summary>
internal sealed class ServerLogCopies(IServerLogs server, Func<int?> version, string folder, Action<string> log)
{
    public const string FolderName = "ServerLogs";
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    /// <summary>The most a copy holds before its older part is set aside (one kept), so each log takes at most twice this here.</summary>
    public long Cap { get; init; } = 2 * 1024 * 1024;
    /// <summary>The most chunks one log is read in one pass; the rest comes next pass.</summary>
    public int ChunksPerPass { get; init; } = 16;

    private sealed class Copy
    {
        public long Offset;
        public string? Head;
        public long HeadLength;
        // The first HeadBytes bytes this run copied (all of them while the copy is shorter): what a log that was short when copied is checked against.
        public byte[] Prefix = [];
    }

    // Only what this run has copied: a new run starts every copy over, so nothing needs to survive a restart.
    private readonly Dictionary<string, Copy> copies = new(StringComparer.Ordinal);

    /// <summary>The copy of a log, by its name from <see cref="ServerLogNames"/> (a fixed word of safe characters, never anything the server says).</summary>
    public static string PathOf(string folder, string name) => Path.Combine(folder, name + ".log");
    public static string OlderPathOf(string folder, string name) => PathOf(folder, name) + ".old";

    /// <summary>One pass over every log: null to go on, or the word the loop ends on (<c>server_old</c>, <c>not_supported</c>, <c>not_owner</c>).</summary>
    public async Task<string?> PassAsync(CancellationToken cancellationToken)
    {
        // Not connected yet: nothing to ask, and nothing decided.
        if (version() is not { } negotiated) return null;
        if (negotiated < ProtocolVersion.ServerLogs) return "server_old";
        int files = 0;
        long bytes = 0;
        foreach (var name in ServerLogNames.All)
        {
            try
            {
                var (changed, added) = await PullAsync(name, cancellationToken).ConfigureAwait(false);
                if (changed) files++;
                bytes += added;
            }
            catch (NotSupportedException) { return "not_supported"; }
            catch (BackendException refused) when (refused.Failure == BackendFailure.Forbidden) { return "not_owner"; }
            // A copy this PC could not write (the viewer has it, a full disk) is left as it is and asked from the start next pass.
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { copies.Remove(name); }
        }
        if (files > 0) log($"server logs pulled files={files} kb={(bytes + 1023) / 1024}");
        return null;
    }

    /// <summary>Passes every <paramref name="interval"/> once <paramref name="ready"/> completes, until one ends the loop or the run does.</summary>
    public async Task RunAsync(Task ready, TimeSpan interval, CancellationToken cancellationToken)
    {
        await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? failed = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            string? stop = null;
            try
            {
                // Bounded, so a connection that went quiet mid-pass costs one pass and not the loop.
                using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                bound.CancelAfter(TimeSpan.FromSeconds(45));
                stop = await PassAsync(bound.Token).ConfigureAwait(false);
                failed = null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception failure)
            {
                // The connection comes and goes; said once until a pass goes through again.
                if (failed != failure.GetType().Name) log($"server logs pass failed error={failure.GetType().Name}");
                failed = failure.GetType().Name;
            }
            if (stop is not null)
            {
                log($"server logs stopped reason={stop}");
                return;
            }
            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(bool Changed, long Added)> PullAsync(string name, CancellationToken cancellationToken)
    {
        var path = PathOf(folder, name);
        var changed = false;
        long added = 0;
        for (var chunks = 0; chunks < ChunksPerPass; chunks++)
        {
            copies.TryGetValue(name, out var copy);
            var asked = copy?.Offset ?? 0;
            var chunk = await server.ReadAsync(name, asked, cancellationToken).ConfigureAwait(false);
            if (!chunk.Exists)
            {
                // The server has no such log (yet, or any more): neither has the copy.
                copies.Remove(name);
                return (Forget(name) || changed, added);
            }
            // The first look this run, or a log that started again: a file shorter than what was copied, or whose first bytes changed under a copy that had them all.
            // A short log rewritten at the same length is caught by its digest, which then covers the same bytes as the copy's: neither length rule sees it, and a
            // `.previous` log, never written again, would keep the stale copy for good.
            if (copy is null || chunk.Length < copy.Offset || (copy.HeadLength >= ServerLogChunk.HeadBytes && chunk.Head != copy.Head)
                || (copy.HeadLength < ServerLogChunk.HeadBytes && chunk.Length == copy.HeadLength && copy.Offset > 0 && chunk.Head != copy.Head)
                || (copy.HeadLength < ServerLogChunk.HeadBytes && chunk.Length > copy.HeadLength && copy.Offset > 0 && !await SameStartAsync(name, copy, cancellationToken).ConfigureAwait(false)))
            {
                changed |= Forget(name);
                copies[name] = copy = new Copy();
                if (asked != 0) continue;
            }
            copy.Head = chunk.Head;
            copy.HeadLength = Math.Min(chunk.Length, ServerLogChunk.HeadBytes);
            if (chunk.Next <= asked) break;
            if (copy.Prefix.Length < ServerLogChunk.HeadBytes)
                copy.Prefix = [.. copy.Prefix.Concat(System.Text.Encoding.UTF8.GetBytes(chunk.Text)).Take(ServerLogChunk.HeadBytes)];
            Append(path, name, chunk.Text);
            copy.Offset = chunk.Next;
            added += chunk.Next - asked;
            changed = true;
            if (chunk.Next >= chunk.Length) break;
        }
        return (changed, added);
    }

    // Whether a log copied while shorter than the head the server digests still starts with what was copied. Its digest then
    // covered fewer bytes than the server's now does, so the two cannot be compared, and a restarted log already longer than the copy would be appended at the
    // old offset (the old run's start, then the new run's tail). The start is read again and compared instead: one more read, once, for a log that short.
    private async Task<bool> SameStartAsync(string name, Copy copy, CancellationToken cancellationToken)
    {
        var start = await server.ReadAsync(name, 0, cancellationToken).ConfigureAwait(false);
        if (!start.Exists) return false;
        var bytes = System.Text.Encoding.UTF8.GetBytes(start.Text);
        return bytes.Length >= copy.Prefix.Length && bytes.AsSpan(0, copy.Prefix.Length).SequenceEqual(copy.Prefix);
    }

    private void Append(string path, string name, string text)
    {
        Directory.CreateDirectory(folder);
        var length = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (length > 0 && length + System.Text.Encoding.UTF8.GetByteCount(text) > Cap) File.Move(path, OlderPathOf(folder, name), true);
        File.AppendAllText(path, text);
    }

    // Whether there was a copy to remove.
    private bool Forget(string name)
    {
        var gone = false;
        foreach (var path in new[] { PathOf(folder, name), OlderPathOf(folder, name) })
        {
            if (!File.Exists(path)) continue;
            File.Delete(path);
            gone = true;
        }
        return gone;
    }
}
