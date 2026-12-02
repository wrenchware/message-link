using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace MessageLink.SampleServer;

/// <summary>
/// A slow network in front of the sample server (--latency): it listens where the server would and relays every connection to it, holding each piece of
/// data back for half the round trip in each direction, as a phone on a slow tailnet path sees a server. Data keeps its order and its pace; only its arrival
/// is late. For timing how the phone feels when every answer takes a while.
/// </summary>
internal sealed class SampleLatency : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly IPEndPoint target;
    private readonly TimeSpan oneWay;
    private readonly CancellationTokenSource stop = new();
    private readonly Task accepting;
    private readonly ConcurrentDictionary<long, Task> connections = new();
    private long nextConnection;

    private SampleLatency(IPEndPoint listen, IPEndPoint target, TimeSpan roundTrip)
    {
        this.target = target;
        oneWay = roundTrip / 2;
        listener = new TcpListener(listen);
        listener.Start();
        accepting = AcceptAsync();
    }

    public static SampleLatency Start(IPEndPoint listen, IPEndPoint target, TimeSpan roundTrip) => new(listen, target, roundTrip);

    /// <summary>Where it listens: the port asked for, or the one it was given for 0.</summary>
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) when (stop.IsCancellationRequested) { return; }
            catch (SocketException) { continue; }
            var id = Interlocked.Increment(ref nextConnection);
            var relay = RelayAsync(client);
            connections[id] = relay;
            _ = ForgetAsync(id, relay);
        }
    }

    private async Task ForgetAsync(long id, Task relay)
    {
        try { await relay.ConfigureAwait(false); }
        finally { connections.TryRemove(id, out _); }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using (client)
        using (var server = new TcpClient())
        {
            try
            {
                client.NoDelay = true;
                server.NoDelay = true;
                await server.ConnectAsync(target, stop.Token).ConfigureAwait(false);
                using var done = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var up = PumpAsync(client.GetStream(), server.GetStream(), done.Token);
                var down = PumpAsync(server.GetStream(), client.GetStream(), done.Token);
                try
                {
                    var first = await Task.WhenAny(up, down).ConfigureAwait(false);
                    await first.ConfigureAwait(false);
                    // An orderly half-close still owes the other side its queued bytes and its answer.
                    (first == up ? server : client).Client.Shutdown(SocketShutdown.Send);
                    await (first == up ? down : up).ConfigureAwait(false);
                }
                finally
                {
                    await done.CancelAsync().ConfigureAwait(false);
                    // Both pumps must be finished before their streams (and stop) are disposed.
                    try { await Task.WhenAll(up, down).ConfigureAwait(false); }
                    catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    // What is read now is written one way's delay from now, in order: reading goes on meanwhile, so a fast stream stays fast and only arrives late.
    private async Task PumpAsync(NetworkStream from, NetworkStream to, CancellationToken cancellationToken)
    {
        using var failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = failed.Token;
        // A peer which stops reading must not let the relay retain an unbounded upload in memory.
        var held = Channel.CreateBounded<(long Due, byte[] Data)>(128);
        var writing = WriteAsync();
        var reading = ReadAsync();
        try
        {
            var first = await Task.WhenAny(reading, writing).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            await Task.WhenAll(reading, writing).ConfigureAwait(false);
        }
        catch
        {
            await failed.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(reading, writing).ConfigureAwait(false); } catch { }
            throw;
        }

        async Task WriteAsync()
        {
            await foreach (var (due, data) in held.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, token).ConfigureAwait(false);
                await to.WriteAsync(data, token).ConfigureAwait(false);
            }
        }

        async Task ReadAsync()
        {
            var buffer = new byte[64 * 1024];
            try
            {
                int count;
                while ((count = await from.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    await held.Writer.WriteAsync((Stopwatch.GetTimestamp() + (long)(oneWay.TotalSeconds * Stopwatch.Frequency), buffer[..count]), token).ConfigureAwait(false);
            }
            finally { held.Writer.TryComplete(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        listener.Stop();
        try { await accepting.ConfigureAwait(false); } catch (OperationCanceledException) { }
        await Task.WhenAll(connections.Values).ConfigureAwait(false);
        stop.Dispose();
    }
}
