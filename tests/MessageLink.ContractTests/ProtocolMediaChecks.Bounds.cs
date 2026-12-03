using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;
using Frames = MessageLink.Protocol.Frames;

// What a server says an item's size is does not decide what this client holds: a total above what a server itself reads
// through (ProtocolDispatcher.MaxCopyBytes) is refused as unreadable before anything is kept, a picture's buffer grows
// with the bytes that came rather than being sized from the claim, and a saved copy never writes past the limit. The
// host here is scripted over a loopback pair.
internal static partial class ProtocolMediaChecks
{
    private static async Task HostTotalBoundsAsync()
    {
        const int Mebibyte = 1024 * 1024;
        var piece = Bytes(1024, 77);

        // A picture whose server claims more than the limit, two sizes: refused, and what the client allocated stays
        // small. Without the bound, 300 MB is allocated at once, and two billion bytes would be.
        foreach (var claimed in new[] { 300L * Mebibyte, 2_000_000_000L })
        {
            var least = long.MaxValue;
            for (var attempt = 0; attempt < 3 && least >= Mebibyte; attempt++)
            {
                var (client, pump) = ScriptedMedia(p => new MediaChunk(Convert.ToBase64String(piece), claimed));
                var proxy = new MediaProxy(client, new ServerStateCache());
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var error = await Catch(() => proxy.ReadImageAsync(AttachmentOf("big")));
                var grown = GC.GetTotalAllocatedBytes(precise: true) - before;
                client.Dispose();
                await Within(pump);
                Check(error is BackendException { Failure: BackendFailure.InvalidResponse, Message: ProtocolClient.UnreadableSentence }, claimed + ": " + error);
                least = Math.Min(least, grown);
            }
            Check(least < Mebibyte, $"a claim of {claimed} bytes allocated {least}");
        }

        // A saved copy from a server that claims a terabyte and sends a mebibyte at a time: it stops before the limit
        // is passed. Without the bound, the copy writes on until the script gives up past the limit.
        {
            var asked = 0;
            var stopAfter = (int)(ProtocolDispatcher.MaxCopyBytes / Mebibyte) + 8;
            var chunk = Convert.ToBase64String(Bytes(Mebibyte, 78));
            var (client, pump) = ScriptedMedia(p =>
            {
                // A script that would run for ever otherwise ends by changing the total, which any client refuses.
                var n = Interlocked.Increment(ref asked);
                return new MediaChunk(chunk, n > stopAfter ? 1L : 1L << 40);
            });
            var proxy = new MediaProxy(client, new ServerStateCache());
            var sink = new CountingSink();
            var error = await Catch(() => proxy.CopyToAsync(AttachmentOf("huge"), sink));
            client.Dispose();
            await Within(pump);
            Check(error is BackendException { Failure: BackendFailure.InvalidResponse, Message: ProtocolClient.UnreadableSentence }, "a terabyte copy: " + error);
            Check(sink.Written <= ProtocolDispatcher.MaxCopyBytes, "a copy wrote past the limit: " + sink.Written);
            Check(Volatile.Read(ref asked) <= ProtocolDispatcher.MaxCopyBytes / Mebibyte + 1, "chunks asked for past the limit: " + asked);
        }

        // Still whole: an item at the limit's scale is not what this is about, but one of several chunks, and one
        // exactly a chunk, arrive intact.
        foreach (var size in new[] { 3 * Mebibyte + 5, Mebibyte, 1 })
        {
            var data = Bytes(size, 79);
            var (client, pump) = ScriptedMedia(p => new MediaChunk(Convert.ToBase64String(data, (int)p.Offset, (int)Math.Min(p.Count, data.Length - p.Offset)), data.Length));
            var proxy = new MediaProxy(client, new ServerStateCache());
            var image = await Within(proxy.ReadImageAsync(AttachmentOf("whole")));
            client.Dispose();
            await Within(pump);
            Check(image.Length == data.Length && image.AsSpan().SequenceEqual(data), "an item of " + size + " bytes came back changed");
        }
        Console.WriteLine("PASS A client refuses a media total above what a host reads through before keeping anything, grows a picture with what came, and stops a saved copy before the limit");
    }

    // A server that answers every media.read with the script's chunk.
    private static (ProtocolClient Client, Task Pump) ScriptedMedia(Func<MediaReadParams, MediaChunk> script)
    {
        var (clientEnd, hostEnd) = LoopbackChannel.CreatePair();
        var pump = Task.Run(async () =>
        {
            await foreach (var text in hostEnd.Incoming.ReadAllAsync())
            {
                Frames.TryParse(text, out var frame, out _);
                if (frame is HelloFrame) await hostEnd.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "9.9.9", Server: HelloFrame.ServerName)));
                else if (frame is RequestFrame request) await hostEnd.SendAsync(Frames.Serialize(ResponseFrame.Success(request.Id, script(request.ParamsAs<MediaReadParams>()!))));
            }
        });
        return (new ProtocolClient(clientEnd, "0.0.0-test"), pump);
    }

    // Counts what is written and keeps none of it.
    private sealed class CountingSink : Stream
    {
        public long Written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Written;
        public override long Position { get => Written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Written += count;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Written += buffer.Length;
            return ValueTask.CompletedTask;
        }
    }
}
