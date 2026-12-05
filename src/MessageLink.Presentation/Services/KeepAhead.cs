using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Keeps the conversations at the top of the list ready before they are opened: each one's thread copy held and brought up
/// to date from what the server already holds (<see cref="IThreadCopies.ReadAheadAsync"/>), so opening one draws a current
/// copy at once, as a revisit does, rather than this PC's saved copy under "checking for updates".
/// </summary>
/// <remarks>
/// <para>When: once start-up has settled; again after each reconnect, which leaves every copy not current; and whenever a
/// conversation moves into the top of the list. The caller says when (<see cref="Wake"/>); a burst of wakes makes one
/// pass.</para>
/// <para>Which: the first <see cref="Limits.Conversations"/> rows of the list as it is shown, pins included, a merge as the
/// conversations its history reads. A copy already current is not asked again, and one the server refused (it does not
/// hold the conversation yet) is not asked again until the next reconnect, or until it leaves the top and comes back.</para>
/// <para>How: one at a time, with a pause after each. Nothing opens a conversation or marks one read, and a held read reaches
/// only the server, never Google Messages, Messenger, Google Voice or Instagram. A server too old to read ahead is asked
/// nothing. Logs counts only, never ids.</para>
/// </remarks>
public sealed class KeepAhead(
    Func<CancellationToken, Task<IReadOnlyList<ChatSummary>>> listed, IThreadCopies copies,
    Func<ChatSummary, IEnumerable<string>>? members = null, Action<string>? log = null, TimeProvider? clock = null, KeepAhead.Limits? limits = null)
{
    /// <summary>How many rows at the top of the list are kept ready.</summary>
    public const int Top = 10;

    public sealed record Limits(int Conversations = Top, double PaceSeconds = 0.5, double QuietSeconds = 2)
    {
        /// <summary>The pause after each request.</summary>
        public TimeSpan Pace => TimeSpan.FromSeconds(PaceSeconds);
        /// <summary>How long after a wake the pass runs, so a list filling or a reconnect's catch-up makes one pass.</summary>
        public TimeSpan Quiet => TimeSpan.FromSeconds(QuietSeconds);
    }

    /// <summary>What one pass did: conversations asked, kept current, and refused. The line app.log gets.</summary>
    public readonly record struct Pass(int Wanted, int Kept, int Refused)
    {
        public string LogLine(long ms) => $"history ahead wanted={Wanted} kept={Kept} refused={Refused} ms={ms}";
    }

    private readonly Limits bounds = limits ?? new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim woken = new(0, 1);
    private readonly HashSet<string> refused = new(StringComparer.Ordinal);
    private int reconnected;

    /// <summary>
    /// Asks for a pass soon: the top of the list changed, or (<paramref name="reconnect"/>) a connection was made again,
    /// after which no copy is current and the server may hold what it refused before. Cheap; any thread.
    /// </summary>
    public void Wake(bool reconnect = false)
    {
        if (reconnect) Volatile.Write(ref reconnected, 1);
        try { woken.Release(); }
        catch (SemaphoreFullException) { } // A pass is already owed.
    }

    /// <summary>The first pass once <paramref name="settle"/> has passed, then one after each wake, until cancelled.</summary>
    public async Task RunAsync(TimeSpan settle, CancellationToken token)
    {
        try
        {
            if (settle > TimeSpan.Zero) await Task.Delay(settle, time, token);
            while (true)
            {
                await RunPassAsync(token);
                await woken.WaitAsync(token);
                await Task.Delay(bounds.Quiet, time, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>One pass: the top of the list now, each conversation in it not current asked once, one at a time.</summary>
    public async Task<Pass> RunPassAsync(CancellationToken token)
    {
        // Every wake so far is answered by this pass, which reads the list after it; a wake during it owes another.
        while (woken.Wait(0)) { }
        if (Interlocked.Exchange(ref reconnected, 0) == 1) refused.Clear();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var top = (await listed(token)).Take(Math.Max(0, bounds.Conversations))
            .SelectMany(chat => members?.Invoke(chat) ?? [chat.Id]).Distinct(StringComparer.Ordinal).ToArray();
        // A refusal holds only while its conversation stays at the top: one that comes back is a newcomer, which the
        // server may hold by then.
        refused.IntersectWith(top);
        int wanted = 0, kept = 0, refusedNow = 0;
        foreach (var chatId in top)
        {
            if (copies.Copy(chatId) is { Fresh: true } || refused.Contains(chatId)) continue;
            wanted++;
            ReadAhead outcome;
            try { outcome = await copies.ReadAheadAsync(chatId, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { outcome = ReadAhead.Refused; }
            // A server too old to read ahead: nothing was sent, and nothing is said.
            if (outcome == ReadAhead.NotSupported) return default;
            if (outcome == ReadAhead.Kept) kept++;
            else
            {
                refusedNow++;
                refused.Add(chatId);
            }
            // One at a time, so the conversation being opened now never waits behind a run of these.
            await Task.Delay(bounds.Pace, time, token);
        }
        var pass = new Pass(wanted, kept, refusedNow);
        if (wanted > 0) log?.Invoke(pass.LogLine(watch.ElapsedMilliseconds));
        return pass;
    }
}
