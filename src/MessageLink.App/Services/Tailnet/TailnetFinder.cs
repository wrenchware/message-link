using System.Diagnostics;
using MessageLink.Protocol;

namespace MessageLink.App.Services.Tailnet;

/// <summary>
/// Finds the saved server on Tailscale when this PC does not know where it answers there yet (a server joined by its home address, or one
/// whose Tailscale was reset): the devices that are online, those named like a server first, then this account's own, then the rest, at most
/// <see cref="MostCandidates"/>; on each, the ports the server may use. Each is asked only for a TLS handshake through the door (<see cref="ServerDialer.ProbeAsync(ServerRoute, string, byte[], CancellationToken)"/>),
/// <see cref="AtOnce"/> at a time, and nothing is written to whatever answers; the first that shows the pinned certificate is the server.
/// Logged: <c>tailnet find outcome=found|none tried=&lt;n&gt; ms=&lt;n&gt;</c>, never a name.
/// </summary>
internal static class TailnetFinder
{
    public const int MostCandidates = 24, AtOnce = 4;

    /// <summary>How long one device may take to show its certificate through the door, which itself gives up on a device after 8 s.</summary>
    internal static TimeSpan ProbeWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The devices worth asking, in the order they are asked.</summary>
    public static IReadOnlyList<TailnetPeer> Candidates(IEnumerable<TailnetPeer> peers) =>
        [.. peers.Where(peer => peer.Online && peer.Name.Length > 0 && TailnetDial.NodeId(peer.Id) && Usable(peer.Name))
            .Select((peer, index) => (peer, index))
            .OrderBy(item => item.peer.Name.Contains("server", StringComparison.OrdinalIgnoreCase) ? 0 : item.peer.Mine ? 1 : 2)
            .ThenBy(item => item.index)
            .Select(item => item.peer)
            .Take(MostCandidates)];

    /// <summary>The ports to try on each: the one saved for Tailscale, the home address's, and the server's default, each once.</summary>
    public static IReadOnlyList<int> Ports(int? saved, int home) =>
        [.. new[] { saved ?? 0, home, NetworkEndpoint.DefaultPort }.Where(port => port is > 0 and < 65536).Distinct()];

    private static bool Usable(string name)
    {
        try { _ = TailnetDial.Target(name, null, NetworkEndpoint.DefaultPort); return true; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>
    /// Asks each candidate on each port, through <paramref name="through"/> (the door's connection to a target), whether it is the server with <paramref name="pin"/>.
    /// The route found, or null; and how many were asked.
    /// </summary>
    /// <param name="host">The name TLS is opened with: the saved address's host, as on every other connection (the server shows one certificate whatever it is).</param>
    public static async Task<(TailnetRoute? Route, int Tried)> FindAsync(IReadOnlyList<TailnetPeer> peers, IReadOnlyList<int> ports, string host, byte[] pin,
        Func<string, CancellationToken, Task<Stream>> through, Action<string> log, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var tries = Candidates(peers).SelectMany(peer => ports.Select(port => (Peer: peer, Port: port))).ToList();
        using var done = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var gate = new SemaphoreSlim(AtOnce);
        var tried = 0;
        TailnetRoute? found = null;
        var foundAt = int.MaxValue;
        var lockObject = new object();
        async Task TryAsync(int index)
        {
            var (peer, port) = tries[index];
            try { await gate.WaitAsync(done.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try
            {
                if (done.IsCancellationRequested) return;
                Interlocked.Increment(ref tried);
                var target = TailnetDial.Target(peer.Name, peer.Id, port);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(done.Token);
                limit.CancelAfter(ProbeWait);
                bool matched;
                try { matched = await ServerDialer.ProbeAsync(new ServerRoute("tailnet", ct => through(target, ct)), host, pin, limit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { matched = false; }
                if (!matched) return;
                lock (lockObject)
                {
                    // Among those that answered before the rest were stopped, the one asked first.
                    if (index < foundAt) { foundAt = index; found = new TailnetRoute(peer.Name, peer.Id, port); }
                }
                done.Cancel();
            }
            finally { gate.Release(); }
        }
        await Task.WhenAll(Enumerable.Range(0, tries.Count).Select(TryAsync)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        log($"tailnet find outcome={(found is null ? "none" : "found")} tried={tried} ms={clock.ElapsedMilliseconds}");
        return (found, tried);
    }
}
