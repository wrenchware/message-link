using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;
using Frames = MessageLink.Protocol.Frames;

// Media over the serializing transport: a file goes up under a handle in chunks and the send names the handle, a
// picture or a saved file comes down in chunks by reference, and what describes a file is checked without its bytes.
// The fake media ports hold synthetic bytes and record exactly what they were handed; nothing here touches a provider,
// a store or the user's files.
internal static partial class ProtocolMediaChecks
{
    private static readonly string[] Methods =
    [
        ProtocolMethods.AttachmentsSend, ProtocolMethods.AttachmentsSendBatch, ProtocolMethods.AttachmentsFilePermission, ProtocolMethods.AttachmentsCaptionSupport,
        ProtocolMethods.MediaUploadBegin, ProtocolMethods.MediaUploadChunk, ProtocolMethods.MediaUploadEnd, ProtocolMethods.MediaUploadAbort, ProtocolMethods.MediaRead,
    ];

    /// <summary>Whether a catalogue method is one of these: the other protocol suites leave it to this one.</summary>
    public static bool Owns(string method) => Methods.Contains(method);

    private const int Chunk = UploadStore.MaxChunkBytes;
    // Nothing, one byte, exactly one chunk, one byte over it, and several.
    private static readonly int[] Sizes = [0, 1, Chunk, Chunk + 1, 5 * Chunk + 123];

    public static async Task RunAsync()
    {
        CatalogueRules();
        await DescriptionsAsync();
        await UploadAndSendAsync();
        await FileBackedUploadsAsync();
        await EncryptedSpillAsync();
        await BatchesAsync();
        await JournalAsync();
        await ClaimsAsync();
        await DoorAsync();
        await UploadRulesAsync();
        await ExpiryAndBoundsAsync();
        await AbortAsync();
        await FailureBeforeSendAsync();
        await InterruptedSendAsync();
        await SendErrorsAsync();
        await DownloadsAsync();
        await DownloadErrorsAsync();
        await DraftPicturesAsync();
        await PlayedClipsAsync();
        await ClientVideoStillsAsync();
        await ReadRulesAsync();
        await ReadCacheAsync();
        await ScriptedHostAsync();
        await HostTotalBoundsAsync();
        await LogLinesAsync();
    }

    // ---- The fake: media ports with synthetic bytes ----

    private sealed record Sent(string ChatId, string Name, string Mime, long Length, bool Voice, double? Duration, byte[] Bytes, string? Caption);

    private sealed class MediaFake : IMediaReader, IAttachmentBackend, IAttachmentBatchBackend
    {
        // Runs first in every call, with the wire name of the method: where a test blocks or throws.
        public Func<string, CancellationToken, Task> Enter = (_, _) => Task.CompletedTask;
        public readonly ConcurrentQueue<Sent> Sends = new();
        public readonly ConcurrentDictionary<string, int> Calls = new();
        public readonly ConcurrentDictionary<string, byte[]> Images = new();
        public readonly ConcurrentDictionary<string, byte[]> Files = new();
        // Whether the permission check opens the file, as a backend that needed its bytes would.
        public bool ReadsStream;
        public int CallsOf(string name) => Calls.GetValueOrDefault(name);
        private void Count(string name) => Calls.AddOrUpdate(name, 1, (_, n) => n + 1);

        private static async Task<byte[]> ReadAll(AttachmentFile file, CancellationToken ct)
        {
            await using var stream = await file.OpenRead(ct);
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory, ct);
            return memory.ToArray();
        }

        public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken ct = default, bool inline = false)
        {
            Count("read");
            await Enter(ProtocolMethods.MediaRead, ct);
            return Images.TryGetValue(attachment.Id + (inline ? ":inline" : ""), out var bytes) ? bytes : throw new BackendException(BackendFailure.Unavailable, "No such picture.");
        }

        public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken ct = default) => Task.FromResult(new SendPermission(true, "files:" + chatId));

        public async Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken ct = default)
        {
            Count("permission");
            await Enter(ProtocolMethods.AttachmentsFilePermission, ct);
            if (ReadsStream) await using (await file.OpenRead(ct)) { }
            return new(file.Length < 10_000_000, $"{chatId}|{file.Name}|{file.MimeType}|{file.Length}|{file.IsVoiceNote}|{file.DurationSeconds?.ToString("0.0#") ?? "<null>"}");
        }

        public async Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken ct = default)
        {
            Count("caption");
            await Enter(ProtocolMethods.AttachmentsCaptionSupport, ct);
            return new(file.IsVoiceNote, file.Name.Length + (int)(file.Length % 1000) + chatId.Length);
        }

        public async Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken ct = default, string? caption = null)
        {
            Count("send");
            await Enter(ProtocolMethods.AttachmentsSend, ct);
            Sends.Enqueue(new(chatId, file.Name, file.MimeType, file.Length, file.IsVoiceNote, file.DurationSeconds, await ReadAll(file, ct), caption));
            return new SendReceipt(chatId, "sent:" + file.Length, ["p-" + file.Length]);
        }

        public bool CanSave(MessageAttachment attachment) => attachment.Id == "att-1";

        public async Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken ct = default)
        {
            Count("copy");
            await Enter(ProtocolMethods.MediaRead, ct);
            var bytes = Files.TryGetValue(attachment.Id!, out var found) ? found : throw new BackendException(BackendFailure.Unavailable, "No such file.");
            // In pieces of an awkward size, as a stream from a provider arrives.
            for (var at = 0; at < bytes.Length; at += 300_001) await destination.WriteAsync(bytes.AsMemory(at, Math.Min(300_001, bytes.Length - at)), ct);
        }

        public bool CanSendBatch(string chatId, IReadOnlyList<AttachmentFile> files) => files.Count > 1;
        public bool DrawsPhotosAtOnce(string chatId, IReadOnlyList<AttachmentFile> files) => true;

        public async Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken ct = default)
        {
            Count("batch");
            await Enter(ProtocolMethods.AttachmentsSendBatch, ct);
            foreach (var file in files)
                Sends.Enqueue(new(chatId, file.Name, file.MimeType, file.Length, file.IsVoiceNote, file.DurationSeconds, await ReadAll(file, ct), null));
            return new SendReceipt(chatId, "batch:" + files.Count, [.. files.Select(file => "p-" + file.Name)]);
        }
    }

    // ---- Wiring ----

    private sealed class Rig : IDisposable
    {
        public MediaFake Fake { get; } = new();
        public UploadStore Uploads { get; }
        public LoopbackProtocol Protocol { get; }
        public MediaProxy Proxy { get; }
        public List<string> Log { get; } = [];

        public Rig(UploadStore? uploads = null, OperationJournal? journal = null, bool hostHasUploads = true)
        {
            void Write(string line) { lock (Log) Log.Add(line); }
            Uploads = uploads ?? new UploadStore(log: Write);
            Protocol = LoopbackProtocol.Start(new ProtocolServices(Attachments: Fake, Media: Fake, AttachmentBatches: Fake, Uploads: hostHasUploads ? Uploads : null),
                "0.0.0-test", Write, journal);
            Proxy = new MediaProxy(Protocol.Client, new ServerStateCache());
        }

        public void Dispose()
        {
            Protocol.Dispose();
            Uploads.Dispose();
        }
    }

    // A server spoken to in raw requests, for the rules the proxy never breaks.
    private sealed class RawHost : IDisposable
    {
        private readonly IFrameChannel wire;
        private int next;
        public ProtocolDispatcher Dispatcher { get; }

        public Task Ended { get; }

        public RawHost(ProtocolServices services, OperationJournal? journal = null, Action<string>? log = null, MediaReadCache? cache = null)
        {
            var (client, server) = LoopbackChannel.CreatePair();
            wire = client;
            // A finished read is kept for a minute here, not two seconds, so a test that starves for a while does not
            // fetch twice.
            Dispatcher = new ProtocolDispatcher(server, services, "9.9.9", log: log, journal: journal, mediaCache: cache ?? new MediaReadCache { FinishedLifetime = TimeSpan.FromMinutes(1) });
            Ended = Dispatcher.Start();
        }

        public async Task HelloAsync()
        {
            await wire.SendAsync(Frames.Serialize(new HelloFrame(ProtocolVersion.Minimum, "1.0.0")));
            Check(await NextFrameAsync() is HelloFrame { Error: null });
        }

        public async Task<Frame> NextFrameAsync()
        {
            var text = await Within(wire.Incoming.ReadAsync().AsTask());
            Check(Frames.TryParse(text, out var frame, out _), "the host wrote a frame it cannot read back");
            return frame!;
        }

        public Task<string> SendRequestAsync<T>(string method, T parameters) => SendTextAsync(method, JsonSerializer.Serialize(parameters, ProtocolJson.Options));

        public async Task<string> SendTextAsync(string method, string? json)
        {
            var id = "q" + Interlocked.Increment(ref next);
            await wire.SendAsync(json is null ? $"{{\"t\":\"req\",\"id\":\"{id}\",\"method\":\"{method}\"}}" : $"{{\"t\":\"req\",\"id\":\"{id}\",\"method\":\"{method}\",\"params\":{json}}}");
            return id;
        }

        public async Task<ResponseFrame> NextResponseAsync() => await NextFrameAsync() as ResponseFrame ?? throw new Exception("expected a response");

        public async Task<ResponseFrame> AskAsync<T>(string method, T parameters)
        {
            var id = await SendRequestAsync(method, parameters);
            var response = await NextResponseAsync();
            Check(response.Id == id, "answers arrive in the order asked");
            return response;
        }

        public async Task<ResponseFrame> AskTextAsync(string method, string? json)
        {
            var id = await SendTextAsync(method, json);
            var response = await NextResponseAsync();
            Check(response.Id == id);
            return response;
        }

        // A whole file up, by raw requests: begin, chunks, end.
        public async Task<UploadRef> UploadAsync(byte[] data, string mime = "image/jpeg", string name = "file.jpg", int chunk = Chunk, bool end = true)
        {
            var begun = await AskAsync(ProtocolMethods.MediaUploadBegin, new UploadBeginParams(mime, data.Length, name));
            Check(begun.Error is null, "begin failed: " + begun.Error?.Code);
            var id = begun.ResultAs<UploadBegun>()!.UploadId;
            for (var at = 0; at < data.Length; at += chunk)
            {
                var count = Math.Min(chunk, data.Length - at);
                var received = await AskAsync(ProtocolMethods.MediaUploadChunk, new UploadChunkParams(id, at, Convert.ToBase64String(data, at, count)));
                Check(received.Error is null && received.ResultAs<UploadReceived>()!.Received == at + count, "chunk failed: " + received.Error?.Code);
            }
            if (end)
            {
                var ended = await AskAsync(ProtocolMethods.MediaUploadEnd, new UploadIdParams(id));
                Check(ended.Error is null && ended.ResultAs<UploadEnded>() == new UploadEnded(id, data.Length), "end failed: " + ended.Error?.Code);
            }
            return new UploadRef(id, name, mime, data.Length);
        }

        public void Dispose() => wire.Close();
    }

    private static ProtocolServices HostOf(MediaFake fake, UploadStore? store) => new(Attachments: fake, Media: fake, AttachmentBatches: fake, Uploads: store);

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan span) => Now += span;
    }

    // Answers in small pieces, as a stream from a decoder or a socket does.
    private sealed class TrickleStream(byte[] bytes, int piece) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var n = Math.Min(Math.Min(buffer.Length, piece), bytes.Length - position);
            bytes.AsSpan(position, n).CopyTo(buffer);
            position += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Serves its first read, then fails (or waits to be cancelled) on the next.
    private sealed class BrokenStream(byte[] first, Func<CancellationToken, Task> then) : Stream
    {
        private bool served;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (served) { await then(cancellationToken); return 0; }
            served = true;
            first.AsSpan(0, Math.Min(first.Length, buffer.Length)).CopyTo(buffer.Span);
            return Math.Min(first.Length, buffer.Length);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] Bytes(int length, int seed = 7)
    {
        var bytes = new byte[length];
        new Random(seed + length).NextBytes(bytes);
        return bytes;
    }

    private static AttachmentFile FileOf(byte[] bytes, string name = "photo.jpg", string mime = "image/jpeg", bool voice = false, double? duration = null, int? trickle = null) =>
        new(name, mime, bytes.Length, _ => Task.FromResult<Stream>(trickle is { } piece ? new TrickleStream(bytes, piece) : new MemoryStream(bytes)), voice, duration);

    private static MessageAttachment AttachmentOf(string id, string type = "img", string mime = "image/jpeg") =>
        new(id + ".x", type, mime, 10, false, false, false, Id: id);

    private static async Task WaitUntil(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("a condition the test waits for never held");
            await Task.Delay(5);
        }
    }

    private static string TempFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "protocol-media-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    // ---- The catalogue ----

    private static void CatalogueRules()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Count == Methods.Length && Methods.Distinct().Count() == Methods.Length, "every media method is in the catalogue once");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        Check(entries.Where(entry => entry.Mutation).Select(entry => entry.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(new[] { ProtocolMethods.AttachmentsSend, ProtocolMethods.AttachmentsSendBatch }.Order(StringComparer.Ordinal)), "only the two sends are mutations");
        Check(entries.Where(entry => entry.Mutation).All(entry => entry.Params!.IsAssignableTo(typeof(MutationParams))), "a send carries a clientOpId");
        Check(entries.Where(entry => !entry.Mutation).All(entry => entry.Params is not null && !entry.Params.IsAssignableTo(typeof(MutationParams))), "an upload or a read carries none");
        Check(UploadStore.MaxChunkText == 1_398_104, "the longest chunk text is the base64 of one chunk");
        Console.WriteLine($"PASS The {Methods.Length} media methods are in the catalogue and the dispatcher's routes, the two sends are journaled mutations and the uploads and reads are not");
    }

    // ---- What describes a file ----

    private static async Task DescriptionsAsync()
    {
        using var rig = new Rig();
        var files = new[]
        {
            FileOf(Bytes(10), "a é 😀.jpg"),
            FileOf(Bytes(3000), "note.m4a", "audio/mp4", voice: true, duration: 2.5),
            FileOf([], "", "application/octet-stream"),
            FileOf(Bytes(1), "big.bin", "application/octet-stream") with { Length = 123_456_789 },
        };
        foreach (var file in files)
        {
            var directPermission = Json(await Within(rig.Fake.GetFilePermissionAsync("chat-1", file)));
            var served = rig.Protocol.Served.Count(ProtocolMethods.AttachmentsFilePermission);
            var proxied = await Within(rig.Proxy.GetFilePermissionAsync("chat-1", file));
            var proxiedPermission = Json(proxied);
            Check(directPermission == proxiedPermission && proxied.Reason.StartsWith($"chat-1|{file.Name}|{file.MimeType}|{file.Length}|{file.IsVoiceNote}|", StringComparison.Ordinal),
                "permission differs through the transport: " + proxiedPermission);
            Check(rig.Protocol.Served.Count(ProtocolMethods.AttachmentsFilePermission) == served + 1, "the permission did not cross the wire exactly once");

            var directCaption = Json(await Within(rig.Fake.GetCaptionSupportAsync("chat-2", file)));
            var proxiedCaption = Json(await Within(rig.Proxy.GetCaptionSupportAsync("chat-2", file)));
            Check(directCaption == proxiedCaption && directCaption.Length > 2, "caption support differs through the transport");
        }
        Check(rig.Fake.CallsOf("permission") == files.Length * 2 && rig.Fake.CallsOf("caption") == files.Length * 2, "each question reached the backend once per call");
        Check(rig.Protocol.Served.Count(ProtocolMethods.MediaUploadBegin) == 0 && rig.Uploads.Count == 0 && rig.Fake.Sends.IsEmpty, "a description moves no bytes and sends nothing");
        Console.WriteLine($"PASS A file's permission and caption support are answered through the transport exactly as directly for {files.Length} files (name, type, length, voice note and duration cross, the bytes do not)");

        // A backend that opened the file to answer would get NotSupported: only what describes it is on the server.
        rig.Fake.ReadsStream = true;
        await Within(rig.Fake.GetFilePermissionAsync("chat-1", files[0]));
        Check(await Catch(() => rig.Proxy.GetFilePermissionAsync("chat-1", files[0])) is NotSupportedException, "a check that needs the bytes is not supported over the wire");
        Console.WriteLine("PASS A permission check that opens the file would be refused not_supported (no backend does; they read the length and the type)");
    }

    // ---- Uploading and sending ----

    private static async Task UploadAndSendAsync()
    {
        using var rig = new Rig();
        var expectedChunks = 0;
        foreach (var size in Sizes)
        {
            var data = Bytes(size);
            var caption = size % 2 == 1 ? "Caption é 😀" : null;
            var served = rig.Protocol.Served.Count(ProtocolMethods.AttachmentsSend);
            var receipt = await Within(rig.Proxy.SendAsync("chat-send", FileOf(data, "photo é.jpg", "image/jpeg", voice: size == 1, duration: size == 1 ? 1.5 : null), default, caption));
            Check(receipt.ChatId == "chat-send" && receipt.PendingMessageId == "sent:" + size && receipt.PendingMessageIds!.SequenceEqual(["p-" + size]), "the receipt differs");
            Check(rig.Fake.Sends.TryDequeue(out var sent), "the backend was not asked to send " + size);
            Check(sent!.ChatId == "chat-send" && sent.Name == "photo é.jpg" && sent.Mime == "image/jpeg" && sent.Length == size && sent.Caption == caption, "the backend was handed other metadata for " + size);
            Check(sent.Voice == (size == 1) && sent.Duration == (size == 1 ? 1.5 : null), "voice note and duration did not cross");
            Check(sent.Bytes.AsSpan().SequenceEqual(data), "the bytes differ for " + size);
            Check(rig.Protocol.Served.Count(ProtocolMethods.AttachmentsSend) == served + 1, "the send did not cross the wire exactly once");
            expectedChunks += (size + Chunk - 1) / Chunk;
            Check(rig.Protocol.Served.Count(ProtocolMethods.MediaUploadChunk) == expectedChunks, $"{size} bytes should be {(size + Chunk - 1) / Chunk} chunks");
            Check(rig.Uploads.Count == 0 && rig.Uploads.ReservedBytes == 0, "a consumed upload is deleted");
        }
        Check(rig.Fake.CallsOf("send") == Sizes.Length && rig.Protocol.Served.Count(ProtocolMethods.MediaUploadBegin) == Sizes.Length && rig.Protocol.Served.Count(ProtocolMethods.MediaUploadEnd) == Sizes.Length);
        Console.WriteLine($"PASS Files of {string.Join(", ", Sizes)} bytes go up in chunks of at most 1 MiB and the backend reads exactly those bytes, with name, type, voice note, duration and caption, once per send; the upload is gone afterwards");

        // A stream that answers in pieces still fills each chunk.
        var served2 = rig.Protocol.Served.Count(ProtocolMethods.MediaUploadChunk);
        var trickled = Bytes(Chunk + 5000, 3);
        await Within(rig.Proxy.SendAsync("chat-send", FileOf(trickled, trickle: 7001)));
        Check(rig.Fake.Sends.TryDequeue(out var piece) && piece.Bytes.AsSpan().SequenceEqual(trickled) && rig.Protocol.Served.Count(ProtocolMethods.MediaUploadChunk) == served2 + 2, "a stream that answers in small pieces is two chunks");
        Console.WriteLine("PASS A stream that answers in small pieces is still sent as full chunks");
    }

    private static async Task FileBackedUploadsAsync()
    {
        var folder = TempFolder();
        try
        {
            // Everything above zero bytes goes to a file under the server's folder.
            using var store = new UploadStore(folder) { MemoryThreshold = 0 };
            using var rig = new Rig(store);
            foreach (var size in new[] { 1, Chunk + 1, 5 * Chunk + 123 })
            {
                var data = Bytes(size, 11);
                await Within(rig.Proxy.SendAsync("chat-file", FileOf(data)));
                Check(rig.Fake.Sends.TryDequeue(out var sent) && sent.Bytes.AsSpan().SequenceEqual(data), "the bytes differ through a file for " + size);
                Check(Directory.GetFiles(folder).Length == 0 && store.Count == 0, "the file is deleted once the send has run");
            }

            // While it waits for a send, a finished upload is a file in the server's folder, and nowhere else.
            using var raw = new RawHost(HostOf(new MediaFake(), store));
            await raw.HelloAsync();
            var upload = await raw.UploadAsync(Bytes(Chunk + 10, 5));
            Check(Directory.GetFiles(folder).Length == 1 && Directory.GetFiles(folder)[0].EndsWith(".upload", StringComparison.Ordinal), "one file waits in the folder");
            Check(!Directory.GetFiles(folder)[0].Contains("file.jpg", StringComparison.OrdinalIgnoreCase), "the file is named by a random id, not by what it holds");
            Check((await raw.AskAsync(ProtocolMethods.MediaUploadAbort, new UploadIdParams(upload.UploadId))).Error is null);
            Check(Directory.GetFiles(folder).Length == 0 && store.Count == 0, "an aborted upload leaves no file");

            // Small files stay in memory even with a folder.
            using var small = new UploadStore(folder);
            var id = small.Begin("image/jpeg", 1000);
            await small.AppendAsync(id, 0, Bytes(1000));
            Check(Directory.GetFiles(folder).Length == 0, "an upload under the threshold never touches the disk");

            // Disposing the store deletes what it holds.
            using (var holding = new UploadStore(folder) { MemoryThreshold = 0 })
            {
                var big = holding.Begin("image/jpeg", 10);
                await holding.AppendAsync(big, 0, Bytes(10));
                Check(Directory.GetFiles(folder, "*.upload").Length == 1);
            }
            Check(Directory.GetFiles(folder, "*.upload").Length == 0, "a disposed store leaves nothing of its own");
        }
        finally { Directory.Delete(folder, recursive: true); }
        Console.WriteLine("PASS Uploads over the memory threshold are files named by a random id in the host's folder, deleted when the send has run, when aborted and when the store ends");
    }

    // ---- The encrypted spill ----

    private static async Task<UploadRef> PutAsync(UploadStore store, byte[] data)
    {
        var id = store.Begin("image/jpeg", data.Length);
        for (var offset = 0; offset < data.Length; offset += Chunk)
            await store.AppendAsync(id, offset, data.AsMemory(offset, Math.Min(Chunk, data.Length - offset)));
        await store.EndAsync(id);
        return new UploadRef(id, "f.jpg", "image/jpeg", data.Length);
    }

    private static async Task<byte[]> ReadAllAsync(UploadStore.UploadClaim claim)
    {
        await using var stream = await claim.FileAt(0).OpenRead(default);
        using var all = new MemoryStream();
        await stream.CopyToAsync(all);
        return all.ToArray();
    }

    // What reading a damaged file does: nothing but InvalidDataException comes out, and not one byte of the damaged
    // chunk.
    private static async Task<(bool Corrupt, int Got)> ReadDamagedAsync(UploadStore.UploadClaim claim)
    {
        var got = 0;
        try
        {
            await using var stream = await claim.FileAt(0).OpenRead(default);
            var buffer = new byte[70_000];
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0) got += read;
            return (false, got);
        }
        catch (InvalidDataException) { return (true, got); }
    }

    private static async Task EncryptedSpillAsync()
    {
        var folder = TempFolder();
        var elsewhere = TempFolder();
        try
        {
            // A marker is laid through the upload, once inside a chunk and once across the 1 MiB boundary.
            var marker = "MARKER-7f3a9c-plain-text-secret"u8.ToArray();
            var data = Bytes(3 * Chunk + 777, 21);
            marker.CopyTo(data, 5000);
            marker.CopyTo(data, Chunk - 10);
            marker.CopyTo(data, data.Length - marker.Length);
            var log = new List<string>();
            using var store = new UploadStore(folder, log: log.Add) { MemoryThreshold = 0 };
            var first = await PutAsync(store, data);
            var empty = store.Begin("image/jpeg", 0);
            await store.EndAsync(empty);
            Check(Directory.GetFiles(folder).Length == 1, "the empty upload needs no file");
            var file = Directory.GetFiles(folder)[0];
            Check(new FileInfo(file).Length == 16 + data.Length + 16 * 4, "a file is a header, the ciphertext and one tag per 1 MiB chunk");
            var onDisk = await File.ReadAllBytesAsync(file);
            Check(onDisk.AsSpan().IndexOf(marker) < 0 && !data.AsSpan(0, 4096).SequenceEqual(onDisk.AsSpan(16, 4096)), "the marker, or any plaintext, is on disk");
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                Check((await File.ReadAllBytesAsync(path)).AsSpan().IndexOf(marker) < 0, "a marker appears in a file of the folder");
            Check(log.All(line => !line.Contains(Path.GetFileName(file), StringComparison.Ordinal) && !line.Contains("MARKER", StringComparison.Ordinal)), "a log line carried a name or a byte");

            // It reads back byte for byte, whole and from the middle of a chunk (backends may seek), and two readers do
            // not disturb each other.
            using (var claim = store.Claim([first]))
            {
                Check((await ReadAllAsync(claim)).AsSpan().SequenceEqual(data), "a spilled upload differs after the round trip");
                await using var one = await claim.FileAt(0).OpenRead(default);
                await using var two = await claim.FileAt(0).OpenRead(default);
                Check(one.CanSeek && one.Length == data.Length, "a spilled upload is a seekable stream of its length");
                one.Position = Chunk + 123;
                var a = new byte[50_000];
                await one.ReadExactlyAsync(a);
                var b = new byte[100];
                await two.ReadExactlyAsync(b);
                Check(a.AsSpan().SequenceEqual(data.AsSpan(Chunk + 123, a.Length)) && b.AsSpan().SequenceEqual(data.AsSpan(0, 100)), "a seeked or parallel read differs");
                one.Seek(-5, SeekOrigin.End);
                Check(one.Read(a, 0, 100) == 5 && a.AsSpan(0, 5).SequenceEqual(data.AsSpan(data.Length - 5)) && one.Read(a, 0, 1) == 0, "the end of a spilled upload differs");
            }
            Check(Directory.GetFiles(folder).Length == 0, "a consumed spill file is deleted");

            // A flipped byte (in the third chunk, or in the header) and a short, long or cut-at-a-boundary file are
            // corrupt, never bad bytes.
            foreach (var (name, damage) in new (string, Action<string>)[]
            {
                ("a flipped ciphertext byte", path => { var bytes = File.ReadAllBytes(path); bytes[16 + 2 * (Chunk + 16) + 99] ^= 1; File.WriteAllBytes(path, bytes); }),
                ("a flipped tag byte", path => { var bytes = File.ReadAllBytes(path); bytes[16 + (Chunk + 16) - 1] ^= 0x80; File.WriteAllBytes(path, bytes); }),
                ("a flipped header byte", path => { var bytes = File.ReadAllBytes(path); bytes[10] ^= 1; File.WriteAllBytes(path, bytes); }),
                ("a file cut by a byte", path => { using var stream = new FileStream(path, FileMode.Open); stream.SetLength(stream.Length - 1); }),
                ("a file cut at a chunk boundary", path => { using var stream = new FileStream(path, FileMode.Open); stream.SetLength(16 + 3 * (Chunk + 16)); }),
                ("a file with bytes added", path => { using var stream = new FileStream(path, FileMode.Append); stream.WriteByte(0); }),
                ("two chunks swapped", path =>
                {
                    var bytes = File.ReadAllBytes(path);
                    var size = Chunk + 16;
                    var swap = bytes.AsSpan(16, size).ToArray();
                    bytes.AsSpan(16 + size, size).CopyTo(bytes.AsSpan(16));
                    swap.CopyTo(bytes.AsSpan(16 + size));
                    File.WriteAllBytes(path, bytes);
                }),
            })
            {
                var upload = await PutAsync(store, data);
                damage(Directory.GetFiles(folder)[0]);
                using var claim = store.Claim([upload]);
                var (corrupt, got) = await ReadDamagedAsync(claim);
                Check(corrupt, name + " was not reported as corrupt");
                Check(got <= 2 * Chunk, name + " returned bytes of a chunk that did not verify");
            }

            // Another instance's key does not open this one's file: the same length, the file copied across.
            using (var rival = new UploadStore(elsewhere) { MemoryThreshold = 0 })
            {
                var mine = await PutAsync(store, data);
                var theirs = await PutAsync(rival, data);
                File.Copy(Directory.GetFiles(folder)[0], Directory.GetFiles(elsewhere)[0], overwrite: true);
                using var claim = rival.Claim([theirs]);
                Check((await ReadDamagedAsync(claim)).Corrupt, "a store read a file another store's key sealed");
                store.Abort(mine.UploadId);
            }

            // A store that crashed leaves its files behind; the next one deletes every one of them and says how many,
            // and nothing else.
            var survivor = Path.Combine(folder, "keep.txt");
            await File.WriteAllBytesAsync(survivor, [1]);
            var crashed = new UploadStore(folder, log: log.Add) { MemoryThreshold = 0 };
            await PutAsync(crashed, data);
            await PutAsync(crashed, Bytes(10));
            await File.WriteAllBytesAsync(Path.Combine(folder, "stray.upload"), [1, 2, 3]);
            Check(Directory.GetFiles(folder, "*.upload").Length == 3);
            log.Clear();
            using (var next = new UploadStore(folder, log: log.Add))
            {
                Check(Directory.GetFiles(folder, "*.upload").Length == 0 && File.Exists(survivor), "an earlier run's spill files, only, are swept");
                Check(log.SequenceEqual(["uploads swept files=3"]), "the sweep says how many it deleted");
            }
            log.Clear();
            using (new UploadStore(folder, log: log.Add)) { }
            Check(log.Count == 0, "a sweep that finds nothing says nothing");
            crashed.Dispose();

            // Memory only: no folder, so nothing is written anywhere, even for a store that would spill at once.
            var strays = Directory.GetFiles(Path.GetTempPath(), "*.upload").Length;
            using (var memory = new UploadStore { MemoryThreshold = 0 })
            {
                var held = await PutAsync(memory, data);
                using var claim = memory.Claim([held]);
                Check((await ReadAllAsync(claim)).AsSpan().SequenceEqual(data), "a memory-only upload differs");
            }
            Check(Directory.GetFiles(Path.GetTempPath(), "*.upload").Length == strays, "a store with no folder wrote a file");
            var absent = Path.Combine(elsewhere, "not-made-yet");
            using (var lazy = new UploadStore(absent)) { await PutAsync(lazy, Bytes(100)); }
            Check(!Directory.Exists(absent), "a folder is made only when something spills");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(elsewhere, recursive: true);
        }
        Console.WriteLine("PASS Spilled uploads are AES-GCM ciphertext in 1 MiB chunks under a key kept in memory: they round-trip and seek, a marker never reaches the disk, any damage is reported corrupt, another store's key cannot open them, an earlier run's files are swept and counted, and a store with no folder writes nothing");
    }

    private static async Task BatchesAsync()
    {
        using var rig = new Rig();
        var sets = new[]
        {
            new[] { 0, 1 },
            new[] { Chunk, Chunk + 1, 5 * Chunk + 123 },
            new[] { 100, 200, 300, 400, 500, 600, 700, 800, 900, 1000 },
        };
        foreach (var set in sets)
        {
            var datas = set.Select((size, index) => Bytes(size, index + 1)).ToList();
            var files = datas.Select((data, index) => FileOf(data, $"p{index}.jpg", trickle: index == 1 ? 40_000 : null)).ToList();
            var receipt = await Within(rig.Proxy.SendBatchAsync("chat-batch", files));
            Check(receipt.PendingMessageId == "batch:" + set.Length && receipt.PendingMessageIds!.SequenceEqual(files.Select(file => "p-" + file.Name)), "the batch receipt differs");
            var sent = rig.Fake.Sends.ToArray();
            while (rig.Fake.Sends.TryDequeue(out _)) { }
            Check(sent.Length == set.Length, "every file reached the backend");
            for (var i = 0; i < set.Length; i++)
                Check(sent[i].ChatId == "chat-batch" && sent[i].Name == $"p{i}.jpg" && sent[i].Length == set[i] && sent[i].Bytes.AsSpan().SequenceEqual(datas[i]), $"file {i} of the batch differs");
            Check(rig.Uploads.Count == 0 && rig.Uploads.ReservedBytes == 0, "a consumed batch is deleted");
        }
        Check(rig.Fake.CallsOf("batch") == sets.Length && rig.Protocol.Served.Count(ProtocolMethods.AttachmentsSendBatch) == sets.Length && rig.Fake.CallsOf("send") == 0);
        Console.WriteLine($"PASS Batches of {string.Join(", ", sets.Select(set => set.Length))} files arrive in order with identical bytes, as one batch send each, and every upload is gone afterwards");
    }

    // ---- The journal ----

    private static async Task JournalAsync()
    {
        var fake = new MediaFake();
        var store = new UploadStore();
        using var raw = new RawHost(HostOf(fake, store));
        await raw.HelloAsync();

        var upload = await raw.UploadAsync(Bytes(2000));
        var parameters = new AttachmentSendParams("op-media-1", "chat-1", upload, "cap");
        var first = await raw.AskAsync(ProtocolMethods.AttachmentsSend, parameters);
        var again = await raw.AskAsync(ProtocolMethods.AttachmentsSend, parameters);
        Check(first.Error is null && again.Error is null && first.Result.GetRawText() == again.Result.GetRawText(), "a repeat is answered with the first answer");
        Check(fake.CallsOf("send") == 1 && fake.Sends.Count == 1, "the same clientOpId reached the backend " + fake.CallsOf("send") + " times");
        Check(store.Count == 0, "the upload the first send used is gone, and the repeat did not need it");
        var other = await raw.AskAsync(ProtocolMethods.AttachmentsSend, parameters with { Caption = "other" });
        Check(other.Error is { Code: ProtocolErrorCodes.InvalidRequest } && fake.CallsOf("send") == 1, "the same id for another request is refused");
        var status = (await raw.AskAsync(ProtocolMethods.OpsStatus, new OpStatusParams("op-media-1"))).ResultAs<OpStatus>()!;
        Check(status.State == OpState.Done);

        // The same for a batch.
        var set = new[] { await raw.UploadAsync(Bytes(10, 1), name: "a.jpg"), await raw.UploadAsync(Bytes(20, 2), name: "b.jpg") };
        var batch = new AttachmentBatchParams("op-media-2", "chat-1", set);
        var one = await raw.AskAsync(ProtocolMethods.AttachmentsSendBatch, batch);
        var two = await raw.AskAsync(ProtocolMethods.AttachmentsSendBatch, batch);
        Check(one.Error is null && two.Error is null && one.Result.GetRawText() == two.Result.GetRawText() && fake.CallsOf("batch") == 1 && store.Count == 0);
        Console.WriteLine("PASS The same clientOpId sent twice is sent once and answered the same, for a file and for a batch, even though the upload it used is gone; another request under it is refused");

        // While the first is still inside the backend, a repeat waits for it.
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        fake.Enter = async (method, _) => { if (method == ProtocolMethods.AttachmentsSend) { entered.TrySetResult(); await gate.Task; } };
        var held = new AttachmentSendParams("op-media-3", "chat-1", await raw.UploadAsync(Bytes(30, 3)), null);
        var id1 = await raw.SendRequestAsync(ProtocolMethods.AttachmentsSend, held);
        await Within(entered.Task);
        var id2 = await raw.SendRequestAsync(ProtocolMethods.AttachmentsSend, held);
        await Task.Delay(100);
        Check(fake.CallsOf("send") == 2, "the repeat started another send");
        gate.SetResult();
        var a = await raw.NextResponseAsync();
        var b = await raw.NextResponseAsync();
        Check(a.Error is null && b.Error is null && a.Result.GetRawText() == b.Result.GetRawText() && new[] { a.Id, b.Id }.Order().SequenceEqual(new[] { id1, id2 }.Order()), "both asks are answered with one answer");
        Check(fake.CallsOf("send") == 2 && store.Count == 0);
        Console.WriteLine("PASS A repeat of a send that is still running waits for it and the backend is called once");
    }

    private static async Task ClaimsAsync()
    {
        var fake = new MediaFake();
        var store = new UploadStore();
        using var raw = new RawHost(HostOf(fake, store));
        await raw.HelloAsync();

        // An upload nobody made: the send fails before a provider is asked, and a repeat gets the same error.
        var ghost = new AttachmentSendParams("op-ghost", "chat-1", new UploadRef("0000", "x.jpg", "image/jpeg", 5), null);
        var refused = await raw.AskAsync(ProtocolMethods.AttachmentsSend, ghost);
        Check(refused.Error is { Code: ProtocolErrorCodes.InvalidRequest } && fake.Calls.IsEmpty);
        Check((await raw.AskAsync(ProtocolMethods.AttachmentsSend, ghost)).Error == refused.Error && fake.Calls.IsEmpty, "a repeat gets the same refusal");
        Check(!refused.Error!.Message.Contains("0000") && !refused.Error.Message.Contains("x.jpg"), "the refusal echoes nothing of the request");

        // An upload that is begun and not ended cannot be sent.
        var open = await raw.UploadAsync(Bytes(100), end: false);
        Check((await raw.AskAsync(ProtocolMethods.AttachmentsSend, new AttachmentSendParams("op-open", "chat-1", open, null))).Error?.Code == ProtocolErrorCodes.InvalidRequest && fake.Calls.IsEmpty);
        Check((await raw.AskAsync(ProtocolMethods.MediaUploadEnd, new UploadIdParams(open.UploadId))).Error is null, "and it can still be finished");

        // One upload, two sends: the first has it, the second finds it gone.
        Check((await raw.AskAsync(ProtocolMethods.AttachmentsSend, new AttachmentSendParams("op-first", "chat-1", open, null))).Error is null && fake.CallsOf("send") == 1);
        Check((await raw.AskAsync(ProtocolMethods.AttachmentsSend, new AttachmentSendParams("op-second", "chat-1", open, null))).Error?.Code == ProtocolErrorCodes.InvalidRequest && fake.CallsOf("send") == 1, "a consumed upload cannot be sent twice");

        // A description that does not match what was uploaded is refused, and the upload is untouched.
        var good = await raw.UploadAsync(Bytes(64, 9), name: "g.jpg");
        foreach (var wrong in new[] { good with { Length = 63 }, good with { MimeType = "video/mp4" } })
            Check((await raw.AskAsync(ProtocolMethods.AttachmentsSend, new AttachmentSendParams("op-wrong-" + wrong.Length + wrong.MimeType, "chat-1", wrong, null))).Error?.Code == ProtocolErrorCodes.InvalidRequest);
        Check(store.Count == 1 && fake.CallsOf("send") == 1, "a mismatch consumed nothing");

        // A batch claims all or none, and the same upload twice in one batch is refused.
        var second = await raw.UploadAsync(Bytes(32, 8), name: "h.jpg");
        var batchBad = new AttachmentBatchParams("op-batch-bad", "chat-1", [good, second with { Length = 1 }]);
        Check((await raw.AskAsync(ProtocolMethods.AttachmentsSendBatch, batchBad)).Error?.Code == ProtocolErrorCodes.InvalidRequest && store.Count == 2 && fake.CallsOf("batch") == 0, "a batch with one bad upload takes none");
        var batchTwice = new AttachmentBatchParams("op-batch-twice", "chat-1", [good, good]);
        Check((await raw.AskAsync(ProtocolMethods.AttachmentsSendBatch, batchTwice)).Error?.Code == ProtocolErrorCodes.InvalidRequest && store.Count == 2);
        Check((await raw.AskAsync(ProtocolMethods.AttachmentsSendBatch, new AttachmentBatchParams("op-batch-ok", "chat-1", [good, second]))).Error is null && store.Count == 0 && fake.CallsOf("batch") == 1);
        Console.WriteLine("PASS A send of an upload that is unknown, unfinished, consumed or described wrongly fails invalid_request before any provider is asked, a batch takes all its uploads or none, and an unfinished upload can still be finished");
    }

    private static async Task DoorAsync()
    {
        var fake = new MediaFake();
        var store = new UploadStore();
        var journal = new OperationJournal();
        using var raw = new RawHost(HostOf(fake, store), journal);
        await raw.HelloAsync();
        var upload = await raw.UploadAsync(Bytes(10));
        var uploadJson = JsonSerializer.Serialize(upload, ProtocolJson.Options);
        foreach (var (method, text) in new (string, string)[]
        {
            (ProtocolMethods.AttachmentsSend, "{\"chatId\":\"c\",\"upload\":" + uploadJson + "}"), // no operation id
            (ProtocolMethods.AttachmentsSend, "{\"clientOpId\":\"\",\"chatId\":\"c\",\"upload\":" + uploadJson + "}"),
            (ProtocolMethods.AttachmentsSend, "{\"clientOpId\":\"op\",\"upload\":" + uploadJson + "}"), // no chat
            (ProtocolMethods.AttachmentsSend, "{\"clientOpId\":\"op\",\"chatId\":\"c\"}"), // no upload
            (ProtocolMethods.AttachmentsSend, "{\"clientOpId\":\"op\",\"chatId\":\"c\",\"upload\":{\"uploadId\":\"u\"}}"), // an upload with no description
            (ProtocolMethods.AttachmentsSendBatch, "{\"clientOpId\":\"op\",\"chatId\":\"c\",\"uploads\":[]}"),
            (ProtocolMethods.AttachmentsSendBatch, "{\"clientOpId\":\"op\",\"chatId\":\"c\"}"),
            (ProtocolMethods.AttachmentsSendBatch, "{\"clientOpId\":\"op\",\"chatId\":\"c\",\"uploads\":[" + string.Join(",", Enumerable.Repeat(uploadJson, ProtocolDispatcher.MaxBatchFiles + 1)) + "]}"),
            (ProtocolMethods.AttachmentsSendBatch, "{\"clientOpId\":\"op\",\"chatId\":\"c\",\"uploads\":[null]}"),
            (ProtocolMethods.AttachmentsFilePermission, "{\"chatId\":\"c\"}"),
            (ProtocolMethods.AttachmentsFilePermission, "{\"chatId\":\"c\",\"file\":{\"mimeType\":\"image/jpeg\",\"length\":1}}"),
            (ProtocolMethods.AttachmentsCaptionSupport, "{\"file\":{\"fileName\":\"f\",\"mimeType\":\"image/jpeg\",\"length\":1}}"),
        })
        {
            var response = await raw.AskTextAsync(method, text);
            Check(response.Error?.Code == ProtocolErrorCodes.InvalidRequest, method + " " + text[..Math.Min(80, text.Length)]);
        }
        Check(fake.Calls.IsEmpty && journal.Count == 0 && store.Count == 1, "a request refused at the door asked nothing of the backend, took up no operation id and consumed no upload");
        Console.WriteLine("PASS A send or description with a missing operation id, chat, upload or file, or a batch that is empty, too long or holds a null, is refused invalid_request before anything is recorded");

        // A host with no upload store, or no attachment port, says so.
        using var bare = new RawHost(new ProtocolServices(Attachments: fake, AttachmentBatches: fake));
        await bare.HelloAsync();
        Check((await bare.AskAsync(ProtocolMethods.MediaUploadBegin, new UploadBeginParams("image/jpeg", 1, "f"))).Error?.Code == ProtocolErrorCodes.NotSupported);
        Check((await bare.AskAsync(ProtocolMethods.AttachmentsSend, new AttachmentSendParams("op", "c", upload, null))).Error?.Code == ProtocolErrorCodes.NotSupported);
        Check((await bare.AskAsync(ProtocolMethods.MediaRead, new MediaReadParams(AttachmentOf("a"), 0, 10))).Error?.Code == ProtocolErrorCodes.NotSupported);
        using var noPort = new RawHost(new ProtocolServices(Uploads: store));
        await noPort.HelloAsync();
        Check((await noPort.AskAsync(ProtocolMethods.AttachmentsSendBatch, new AttachmentBatchParams("op", "c", [upload]))).Error?.Code == ProtocolErrorCodes.NotSupported);
        Check((await noPort.AskAsync(ProtocolMethods.MediaRead, new MediaReadParams(AttachmentOf("a"), 0, 10, Save: true))).Error?.Code == ProtocolErrorCodes.NotSupported);
        using var proxied = new Rig(hostHasUploads: false);
        Check(await Catch(() => proxied.Proxy.SendAsync("c", FileOf(Bytes(5)))) is SendException { OutcomeUnknown: false }, "a host that cannot hold uploads fails a send before anything is sent");
        Check(proxied.Fake.Calls.IsEmpty);
        Console.WriteLine("PASS A host without uploads or without the port answers not_supported, and a send to it fails as not sent");
    }

    // ---- The rules of an upload ----

    private static async Task UploadRulesAsync()
    {
        var fake = new MediaFake();
        var store = new UploadStore { MaxUploadBytes = 3 * Chunk };
        using var raw = new RawHost(HostOf(fake, store));
        await raw.HelloAsync();

        async Task<string> Begin(int length)
        {
            var response = await raw.AskAsync(ProtocolMethods.MediaUploadBegin, new UploadBeginParams("image/jpeg", length, "f.jpg"));
            Check(response.Error is null, "begin: " + response.Error?.Code);
            return response.ResultAs<UploadBegun>()!.UploadId;
        }
        async Task<ProtocolError?> Chunk_(string id, long offset, byte[] data) => (await raw.AskAsync(ProtocolMethods.MediaUploadChunk, new UploadChunkParams(id, offset, Convert.ToBase64String(data)))).Error;

        // Begin.
        foreach (var bad in new[] { "{\"mimeType\":\"a/b\",\"length\":-1,\"fileName\":\"f\"}", "{\"mimeType\":\"a/b\",\"fileName\":\"f\"}", "{\"length\":5,\"fileName\":\"f\"}",
            "{\"mimeType\":\"a/b\",\"length\":\"5\",\"fileName\":\"f\"}", "{\"mimeType\":\"a/b\",\"length\":" + (3L * Chunk + 1) + ",\"fileName\":\"f\"}", "{}" })
            Check((await raw.AskTextAsync(ProtocolMethods.MediaUploadBegin, bad)).Error?.Code == ProtocolErrorCodes.InvalidRequest, bad);
        Check(store.Count == 0, "a refused begin holds nothing");

        // Chunks.
        var id = await Begin(100);
        Check(await Chunk_(id, 0, Bytes(40)) is null);
        foreach (var offset in new long[] { 0, 39, 41, 100, -1 })
            Check((await Chunk_(id, offset, Bytes(10)))?.Code == ProtocolErrorCodes.InvalidRequest, "an offset of " + offset + " does not continue the upload");
        Check((await Chunk_(id, 40, Bytes(61)))?.Code == ProtocolErrorCodes.InvalidRequest, "a chunk past the declared length");
        Check((await Chunk_("no-such-upload", 0, Bytes(1)))?.Code == ProtocolErrorCodes.InvalidRequest, "an unknown upload");
        Check((await raw.AskTextAsync(ProtocolMethods.MediaUploadChunk, $"{{\"uploadId\":\"{id}\",\"data\":\"AAEC\"}}")).Error?.Code == ProtocolErrorCodes.InvalidRequest, "no offset reads as an error, not as zero");
        Check((await raw.AskTextAsync(ProtocolMethods.MediaUploadChunk, $"{{\"uploadId\":\"{id}\",\"offset\":40}}")).Error?.Code == ProtocolErrorCodes.InvalidRequest, "no data");
        Check((await raw.AskTextAsync(ProtocolMethods.MediaUploadChunk, $"{{\"uploadId\":\"{id}\",\"offset\":40,\"data\":\"not base64!\"}}")).Error?.Code == ProtocolErrorCodes.InvalidRequest, "text that is not base64");
        Check((await raw.AskTextAsync(ProtocolMethods.MediaUploadChunk, $"{{\"uploadId\":\"{id}\",\"offset\":40,\"data\":\"AAEC\",\"extra\":1}}")).Error is null, "and an unknown member is ignored");
        // The refused chunks changed nothing: the upload is at 43 bytes and goes on.
        Check(await Chunk_(id, 43, Bytes(57)) is null);

        // A chunk of one byte over the limit, by its decoded size and by its text, on an upload large enough to take
        // it.
        var large = await Begin(3 * Chunk);
        Check((await Chunk_(large, 0, Bytes(Chunk + 1)))?.Code == ProtocolErrorCodes.InvalidRequest, "a chunk one byte over 1 MiB");
        Check((await raw.AskTextAsync(ProtocolMethods.MediaUploadChunk, $"{{\"uploadId\":\"{large}\",\"offset\":0,\"data\":\"{new string('A', UploadStore.MaxChunkText + 4)}\"}}")).Error?.Code == ProtocolErrorCodes.InvalidRequest, "text longer than a chunk's");
        Check(await Chunk_(large, 0, Bytes(Chunk)) is null, "a chunk of exactly 1 MiB is taken");

        // End.
        Check((await raw.AskAsync(ProtocolMethods.MediaUploadEnd, new UploadIdParams(large))).Error?.Code == ProtocolErrorCodes.InvalidRequest, "an upload that holds less than it declared cannot end");
        Check(await Chunk_(large, Chunk, Bytes(Chunk)) is null && await Chunk_(large, 2 * Chunk, Bytes(Chunk)) is null, "and it can still be filled");
        var ended = await raw.AskAsync(ProtocolMethods.MediaUploadEnd, new UploadIdParams(large));
        Check(ended.Error is null && ended.ResultAs<UploadEnded>() == new UploadEnded(large, 3 * Chunk));
        Check((await raw.AskAsync(ProtocolMethods.MediaUploadEnd, new UploadIdParams(large))).ResultAs<UploadEnded>()!.Length == 3 * Chunk, "ending twice answers the length again");
        Check((await Chunk_(large, 3 * Chunk, Bytes(1)))?.Code == ProtocolErrorCodes.InvalidRequest, "nothing is added to an ended upload");
        Check((await raw.AskAsync(ProtocolMethods.MediaUploadEnd, new UploadIdParams("no-such-upload"))).Error?.Code == ProtocolErrorCodes.InvalidRequest);
        Check((await raw.AskTextAsync(ProtocolMethods.MediaUploadEnd, "{}")).Error?.Code == ProtocolErrorCodes.InvalidRequest);
        // A zero-length upload needs no chunk at all.
        var empty = await Begin(0);
        Check((await raw.AskAsync(ProtocolMethods.MediaUploadEnd, new UploadIdParams(empty))).ResultAs<UploadEnded>()!.Length == 0);
        Check(fake.Calls.IsEmpty);
        Console.WriteLine("PASS Upload rules: a negative, missing or oversize length, an offset that does not continue, a chunk past the length or over 1 MiB, text that is not base64, an unknown id and an early end are all invalid_request that change nothing");

        // Chunks of one upload that race: one wins at each offset.
        var racing = await Begin(Chunk);
        var text = Convert.ToBase64String(Bytes(1000, 21));
        for (var i = 0; i < 8; i++) await raw.SendRequestAsync(ProtocolMethods.MediaUploadChunk, new UploadChunkParams(racing, 0, text));
        var results = new List<ResponseFrame>();
        for (var i = 0; i < 8; i++) results.Add(await raw.NextResponseAsync());
        Check(results.Count(response => response.Error is null) == 1 && results.Count(response => response.Error?.Code == ProtocolErrorCodes.InvalidRequest) == 7, "of several chunks at one offset exactly one is taken");
        Console.WriteLine("PASS Of eight chunks arriving at the same offset together, exactly one is taken");
    }

    private static async Task ExpiryAndBoundsAsync()
    {
        var clock = new ManualClock();
        var log = new List<string>();
        using var store = new UploadStore(time: clock, log: log.Add) { IdleLifetime = TimeSpan.FromHours(1) };

        // Expiry counts from the last time anything touched the upload.
        var a = store.Begin("image/jpeg", 100);
        clock.Advance(TimeSpan.FromMinutes(59));
        Check(store.Sweep() == 0 && store.Count == 1);
        await store.AppendAsync(a, 0, Bytes(10));
        clock.Advance(TimeSpan.FromMinutes(59));
        Check(store.Sweep() == 0 && store.Count == 1, "a touch keeps it");
        clock.Advance(TimeSpan.FromMinutes(2));
        Check(store.Sweep() == 1 && store.Count == 0 && store.ReservedBytes == 0, "an hour untouched and it is deleted");
        var gone = await Catch(() => store.AppendAsync(a, 10, Bytes(10)));
        Check(gone is ProtocolException { Error.Code: ProtocolErrorCodes.InvalidRequest }, "an expired upload is unknown");

        // Every operation sweeps, so nobody has to call Sweep.
        var b = store.Begin("image/jpeg", 10);
        clock.Advance(TimeSpan.FromHours(2));
        store.Begin("image/jpeg", 10);
        Check(store.Count == 1 && (await Catch(() => store.EndAsync(b))) is ProtocolException, "a later begin sweeps the expired");

        // An upload a send holds does not expire.
        var c = store.Begin("image/png", 4);
        await store.AppendAsync(c, 0, Bytes(4));
        await store.EndAsync(c);
        var claim = store.Claim([new UploadRef(c, "c.png", "image/png", 4)]);
        clock.Advance(TimeSpan.FromHours(5));
        Check(store.Sweep() == 1 && store.Count == 1 && store.ReservedBytes == 4, "the claimed upload is not swept, the idle one beside it is");
        await using (var stream = await claim.FileAt(0).OpenRead(CancellationToken.None))
            Check(stream.Length == 4);
        claim.Dispose();
        claim.Dispose();
        Check(store.Count == 0 && store.ReservedBytes == 0, "disposing a claim deletes its uploads, once");
        Check(log.Any(line => line.StartsWith("protocol upload expired n=", StringComparison.Ordinal)));
        Console.WriteLine("PASS An upload untouched for an hour is deleted by the next operation, a touch keeps it, and one a send holds never expires");

        // The bounds.
        using var tight = new UploadStore { MaxTotalBytes = 100, MaxUploads = 3 };
        var first = tight.Begin("a/b", 60);
        var refusedTotal = Assert.Throws<BackendException>(() => tight.Begin("a/b", 41));
        Check(refusedTotal.Failure == BackendFailure.RateLimited && tight.Count == 1 && tight.ReservedBytes == 60, "the total is declared lengths");
        var fits = tight.Begin("a/b", 40);
        Check(tight.ReservedBytes == 100, "up to the total is taken");
        Check(Assert.Throws<BackendException>(() => tight.Begin("a/b", 1)).Failure == BackendFailure.RateLimited, "and not a byte more");
        Check(tight.Abort(first) && tight.ReservedBytes == 40, "room comes back when an upload goes");
        tight.Begin("a/b", 0);
        tight.Begin("a/b", 0);
        Check(Assert.Throws<BackendException>(() => tight.Begin("a/b", 0)).Failure == BackendFailure.RateLimited && tight.Count == 3, "the number of uploads is bounded too");
        Check(Assert.Throws<ProtocolException>(() => tight.Begin("a/b", -1)).Error.Code == ProtocolErrorCodes.InvalidRequest);
        using var small = new UploadStore { MaxUploadBytes = 10 };
        Check(Assert.Throws<ProtocolException>(() => small.Begin("a/b", 11)).Error.Code == ProtocolErrorCodes.InvalidRequest && small.Begin("a/b", 10).Length > 0);
        // The default holds the largest file any conversation takes: Hermes's 100 MB. Only lengths are reserved here;
        // nothing is filled.
        using (var standard = new UploadStore())
        {
            var hermesFile = standard.Begin("application/pdf", 60L * 1024 * 1024);
            Check(standard.Abort(hermesFile), "a 60 MB file for Hermes is taken");
            Check(standard.Begin("application/pdf", AgentReportRules.MaxFileBytes).Length > 0, "and one of 100 MB");
            Check(Assert.Throws<ProtocolException>(() => standard.Begin("application/pdf", AgentReportRules.MaxFileBytes + 1)).Error.Code == ProtocolErrorCodes.InvalidRequest,
                "one over 100 MB is not");
        }
        Console.WriteLine("PASS The store bounds one upload, the total declared and the number held (all settable), refuses beyond them and gives room back when an upload goes");

        // Over the wire, with a server whose clock the test moves.
        var wireClock = new ManualClock();
        using var wireStore = new UploadStore(time: wireClock);
        using var raw = new RawHost(HostOf(new MediaFake(), wireStore));
        await raw.HelloAsync();
        var id = (await raw.AskAsync(ProtocolMethods.MediaUploadBegin, new UploadBeginParams("image/jpeg", 10, "f"))).ResultAs<UploadBegun>()!.UploadId;
        wireClock.Advance(TimeSpan.FromMinutes(61));
        Check((await raw.AskAsync(ProtocolMethods.MediaUploadChunk, new UploadChunkParams(id, 0, Convert.ToBase64String(Bytes(10))))).Error?.Code == ProtocolErrorCodes.InvalidRequest, "a chunk for an expired upload is refused");
        var full = new UploadStore { MaxTotalBytes = 5 };
        using var fullRaw = new RawHost(HostOf(new MediaFake(), full));
        await fullRaw.HelloAsync();
        Check((await fullRaw.AskAsync(ProtocolMethods.MediaUploadBegin, new UploadBeginParams("image/jpeg", 6, "f"))).Error?.Code == ProtocolErrorCodes.RateLimited, "a full host answers rate_limited");
        Console.WriteLine("PASS Over the wire an expired upload is invalid_request and a full host is rate_limited");
    }

    private static async Task AbortAsync()
    {
        var fake = new MediaFake();
        var store = new UploadStore();
        using var raw = new RawHost(HostOf(fake, store));
        await raw.HelloAsync();
        var upload = await raw.UploadAsync(Bytes(50));
        var open = await raw.UploadAsync(Bytes(50), end: false);
        Check((await raw.AskAsync(ProtocolMethods.MediaUploadAbort, new UploadIdParams(open.UploadId))).Error is null && store.Count == 1, "an unfinished upload can be dropped");
        Check((await raw.AskAsync(ProtocolMethods.MediaUploadAbort, new UploadIdParams("never-was"))).Error is null, "and aborting what is not there is not an error");

        // A send that holds an upload cannot have it taken from under it.
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        fake.Enter = async (method, _) => { if (method == ProtocolMethods.AttachmentsSend) { entered.TrySetResult(); await gate.Task; } };
        await raw.SendRequestAsync(ProtocolMethods.AttachmentsSend, new AttachmentSendParams("op-abort", "chat-1", upload, null));
        await Within(entered.Task);
        Check((await raw.AskAsync(ProtocolMethods.MediaUploadAbort, new UploadIdParams(upload.UploadId))).Error is null && store.Count == 1, "an upload a running send holds is not dropped");
        gate.SetResult();
        Check((await raw.NextResponseAsync()).Error is null && fake.Sends.TryDequeue(out var sent) && sent.Length == 50, "the send went through with its bytes");
        Check(store.Count == 0);
        Console.WriteLine("PASS Abort drops an upload nothing holds, ignores one a running send holds, and is quiet about one that is not there");
    }

    // ---- Failures ----

    private static async Task FailureBeforeSendAsync()
    {
        // The file's own stream fails after the first chunk went up.
        using (var rig = new Rig())
        {
            var broken = new AttachmentFile("f.jpg", "image/jpeg", 10 * Chunk, _ => Task.FromResult<Stream>(new BrokenStream(Bytes(Chunk), _ => throw new IOException("secret-disk-error"))));
            var caught = await Catch(() => rig.Proxy.SendAsync("chat-1", broken));
            Check(caught is SendException { OutcomeUnknown: false } send && send.Message == MediaTransfer_UploadFailed() && !send.Message.Contains("secret"), "a stream that fails is a plain failure: " + caught);
            Check(rig.Fake.Calls.IsEmpty && rig.Protocol.Served.Count(ProtocolMethods.AttachmentsSend) == 0, "the backend was never asked");
            Check(rig.Uploads.Count == 0, "and what had gone up was dropped");
            Check(rig.Protocol.Served.Count(ProtocolMethods.MediaUploadAbort) == 1, "by an abort");

            // A file that is not the length it said, either way.
            foreach (var (declared, actual) in new[] { (10, 5), (5, 10) })
            {
                var lying = new AttachmentFile("f.jpg", "image/jpeg", declared, _ => Task.FromResult<Stream>(new MemoryStream(Bytes(actual))));
                Check(await Catch(() => rig.Proxy.SendAsync("chat-1", lying)) is SendException { OutcomeUnknown: false }, $"a file of {actual} bytes that said {declared}");
            }
            // A file that cannot be opened at all.
            var unopenable = new AttachmentFile("f.jpg", "image/jpeg", 5, _ => Task.FromException<Stream>(new UnauthorizedAccessException("secret-path")));
            Check(await Catch(() => rig.Proxy.SendAsync("chat-1", unopenable)) is SendException { OutcomeUnknown: false });
            Check(await Catch(() => rig.Proxy.SendBatchAsync("chat-1", [FileOf(Bytes(5)), unopenable])) is SendException { OutcomeUnknown: false }, "a batch whose second file fails");
            Check(rig.Fake.Calls.IsEmpty && rig.Uploads.Count == 0 && rig.Uploads.ReservedBytes == 0, "nothing was sent and nothing is left, not even the first file of the batch");
        }

        // The server refuses the upload: too large, or full.
        using (var rig = new Rig(new UploadStore { MaxUploadBytes = 100 }))
        {
            Check(await Catch(() => rig.Proxy.SendAsync("chat-1", FileOf(Bytes(101)))) is SendException { OutcomeUnknown: false });
            Check(rig.Fake.Calls.IsEmpty);
        }
        using (var rig = new Rig(new UploadStore { MaxTotalBytes = 100 }))
        {
            var caught = await Catch(() => rig.Proxy.SendAsync("chat-1", FileOf(Bytes(200))));
            Check(caught is SendException { OutcomeUnknown: false } full && full.Message.Contains("too many uploads", StringComparison.Ordinal) && full.Message.EndsWith("The file wasn't sent.", StringComparison.Ordinal), "the host's own words about being full: " + caught?.Message);
        }

        // The connection is gone before anything is asked.
        using (var rig = new Rig())
        {
            rig.Protocol.Client.Close();
            await Within(rig.Protocol.Serving);
            var caught = await Catch(() => rig.Proxy.SendAsync("chat-1", FileOf(Bytes(5))));
            Check(caught is SendException { OutcomeUnknown: false } lost && lost.Message.Contains(ProtocolClient.LostSentence, StringComparison.Ordinal), "a connection that is gone: " + caught);
            Check(await Catch(() => rig.Proxy.SendBatchAsync("chat-1", [FileOf(Bytes(5))])) is SendException { OutcomeUnknown: false });
        }

        // A cancel while the file goes up is a cancel, as a direct backend's would be, and the server keeps nothing.
        using (var rig = new Rig())
        {
            var reading = new TaskCompletionSource();
            var stuck = new AttachmentFile("f.jpg", "image/jpeg", 10 * Chunk, _ => Task.FromResult<Stream>(new BrokenStream(Bytes(Chunk), async ct => { reading.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); })));
            using var source = new CancellationTokenSource();
            var sending = rig.Proxy.SendAsync("chat-1", stuck, source.Token);
            await Within(reading.Task);
            source.Cancel();
            Check(await Catch(async () => await sending) is OperationCanceledException, "a cancel during the upload");
            await WaitUntil(() => rig.Uploads.Count == 0);
            Check(rig.Fake.Calls.IsEmpty, "and nothing was sent");
        }
        Console.WriteLine("PASS A failure while the file goes up (its stream, its length, the host refusing, a lost connection) is a plain not-sent failure that never reaches the backend and leaves nothing on the host; a cancel is a cancel");
    }

    private static string MediaTransfer_UploadFailed() => "The file could not be handed to the server. It wasn't sent.";

    private static async Task InterruptedSendAsync()
    {
        // The server lets a send under way outlive its connection (ProtocolDispatcher.OutlivingGrace); a short grace
        // ends these sends that never return.
        var grace = ProtocolDispatcher.OutlivingGrace;
        ProtocolDispatcher.OutlivingGrace = TimeSpan.FromMilliseconds(200);
        try { await InterruptedSendCoreAsync(); }
        finally { ProtocolDispatcher.OutlivingGrace = grace; }
    }

    private static async Task InterruptedSendCoreAsync()
    {
        using var rig = new Rig();
        var entered = new TaskCompletionSource();
        rig.Fake.Enter = async (method, ct) =>
        {
            if (method != ProtocolMethods.AttachmentsSend) return;
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        var sending = rig.Proxy.SendAsync("chat-1", FileOf(Bytes(Chunk + 3)));
        await Within(entered.Task);
        // The send request has reached the backend; the connection ends before the answer.
        rig.Protocol.Client.Close();
        var caught = await Catch(async () => await sending);
        Check(caught is SendException { OutcomeUnknown: true }, "a connection that closes after the send request is an unknown outcome: " + caught);
        await WaitUntil(() => rig.Uploads.Count == 0);
        Check(rig.Fake.CallsOf("send") == 1 && rig.Fake.Sends.IsEmpty, "nothing was retried and nothing finished");
        Console.WriteLine("PASS A connection lost after the send request went out is SendException(outcomeUnknown), never a plain failure, and the host drops the upload when its send ends");

        // The same for a batch.
        using var batchRig = new Rig();
        var batchEntered = new TaskCompletionSource();
        batchRig.Fake.Enter = async (method, ct) =>
        {
            if (method != ProtocolMethods.AttachmentsSendBatch) return;
            batchEntered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        var batch = batchRig.Proxy.SendBatchAsync("chat-1", [FileOf(Bytes(10)), FileOf(Bytes(20))]);
        await Within(batchEntered.Task);
        batchRig.Protocol.Client.Close();
        Check(await Catch(async () => await batch) is SendException { OutcomeUnknown: true });
        await WaitUntil(() => batchRig.Uploads.Count == 0);
        Check(batchRig.Fake.CallsOf("batch") == 1);
        Console.WriteLine("PASS A batch whose connection is lost after the request is an unknown outcome too");

        // A pipe's own exception once the request is out.
        var (clientEnd, hostEnd) = LoopbackChannel.CreatePair();
        var failing = new FailAfterUploadChannel(clientEnd);
        using var store = new UploadStore();
        var fake = new MediaFake();
        _ = new ProtocolDispatcher(hostEnd, HostOf(fake, store), "9.9.9").Start();
        using var client = new ProtocolClient(failing, "0.0.0-test");
        var proxy = new MediaProxy(client, new ServerStateCache());
        Check(await Catch(() => proxy.SendAsync("chat-1", FileOf(Bytes(10)))) is SendException { OutcomeUnknown: true }, "an IOException from the transport when the send request is written");
        Check(fake.CallsOf("send") == 0, "and the host never saw it");
        Console.WriteLine("PASS A transport exception when the send request is written is also an unknown outcome");
    }

    // Passes everything until the first attachments.send request, then fails as a broken pipe would.
    private sealed class FailAfterUploadChannel(IFrameChannel inner) : IFrameChannel
    {
        public System.Threading.Channels.ChannelReader<string> Incoming => inner.Incoming;
        public ValueTask SendAsync(string frame, CancellationToken cancellationToken = default) =>
            frame.Contains("\"method\":\"" + ProtocolMethods.AttachmentsSend + "\"", StringComparison.Ordinal) ? throw new IOException("The pipe is broken.") : inner.SendAsync(frame, cancellationToken);
        public void Close() => inner.Close();
    }

    private static async Task SendErrorsAsync()
    {
        var thrown = new Exception[]
        {
            new BackendException(BackendFailure.Forbidden, "Not allowed here."),
            new BackendException(BackendFailure.Unavailable, "Down.") { Transient = true },
            new SendException(false, "Not sent."),
            new SendException(true, "May have been sent."),
            new NotSupportedException("secret-not-supported"),
            new InvalidOperationException("secret-detail C:\\Users\\someone\\photo.jpg"),
            new OperationCanceledException("secret-cancel"),
        };
        using var rig = new Rig();
        foreach (var exception in thrown)
        {
            rig.Fake.Enter = (method, _) => method is ProtocolMethods.AttachmentsSend or ProtocolMethods.AttachmentsSendBatch ? Task.FromException(exception) : Task.CompletedTask;
            foreach (var batch in new[] { false, true })
            {
                var before = rig.Fake.CallsOf(batch ? "batch" : "send");
                var caught = await Catch(() => batch ? rig.Proxy.SendBatchAsync("chat-1", [FileOf(Bytes(9)), FileOf(Bytes(8))]) : rig.Proxy.SendAsync("chat-1", FileOf(Bytes(9))));
                switch (exception)
                {
                    case BackendException backend:
                        Check(caught is BackendException b && b.Failure == backend.Failure && b.Transient == backend.Transient && b.Message == backend.Message, "BackendException: " + caught);
                        break;
                    case SendException send:
                        Check(caught is SendException s && s.OutcomeUnknown == send.OutcomeUnknown && s.Message == send.Message, "SendException: " + caught);
                        break;
                    case NotSupportedException:
                        Check(caught is NotSupportedException ns && !ns.Message.Contains("secret"), "NotSupported: " + caught);
                        break;
                    default:
                        // Whatever the server cannot describe, or a cancel once the send started, may have gone
                        // through.
                        Check(caught is SendException { OutcomeUnknown: true } u && !u.Message.Contains("secret"), exception.GetType().Name + " after the send started is an unknown outcome: " + caught);
                        break;
                }
                Check(rig.Fake.CallsOf(batch ? "batch" : "send") == before + 1, "the backend was called once, never retried");
                Check(rig.Uploads.Count == 0 && rig.Uploads.ReservedBytes == 0, "the send has run, so its uploads are gone: " + exception.GetType().Name);
            }
        }
        Console.WriteLine($"PASS A send that fails on the host re-throws what a direct call would for {thrown.Length} kinds of failure, an unreadable one is an unknown outcome, the backend is called once and the uploads are deleted whatever happened");
    }

    // ---- Downloads ----

    private static async Task DownloadsAsync()
    {
        using var rig = new Rig();
        foreach (var size in Sizes)
        {
            var id = "pic-" + size;
            rig.Fake.Images[id] = Bytes(size, 31);
            rig.Fake.Images[id + ":inline"] = Bytes(size / 2, 32);
            rig.Fake.Files[id] = Bytes(size, 33);
            var attachment = AttachmentOf(id);
            var reads = rig.Fake.CallsOf("read");
            var served = rig.Protocol.Served.Count(ProtocolMethods.MediaRead);

            var image = await Within(rig.Proxy.ReadImageAsync(attachment));
            Check(image.AsSpan().SequenceEqual(rig.Fake.Images[id]), "ReadImageAsync differs for " + size);
            Check(rig.Fake.CallsOf("read") == reads + 1, "one fetch for all the chunks of " + size);
            Check(rig.Protocol.Served.Count(ProtocolMethods.MediaRead) == served + Math.Max(1, (size + Chunk - 1) / Chunk), "chunks of at most 1 MiB for " + size);

            var inline = await Within(rig.Proxy.ReadImageAsync(attachment, default, inline: true));
            Check(inline.AsSpan().SequenceEqual(rig.Fake.Images[id + ":inline"]), "the inline copy is asked for, not the full one: " + size);

            using var saved = new MemoryStream();
            var copies = rig.Fake.CallsOf("copy");
            await Within(rig.Proxy.CopyToAsync(attachment, saved));
            Check(saved.ToArray().AsSpan().SequenceEqual(rig.Fake.Files[id]), "CopyToAsync differs for " + size);
            Check(rig.Fake.CallsOf("copy") == copies + 1, "one copy for all the chunks of " + size);
            // The same size read and copied directly, for comparison.
            using var direct = new MemoryStream();
            await Within(rig.Fake.CopyToAsync(attachment, direct));
            Check(direct.ToArray().AsSpan().SequenceEqual(saved.ToArray()) && (await Within(rig.Fake.ReadImageAsync(attachment))).AsSpan().SequenceEqual(image), "direct and proxied agree");
        }
        Console.WriteLine($"PASS ReadImageAsync (full and inline) and CopyToAsync return byte-identical data through chunks of at most 1 MiB for {string.Join(", ", Sizes)} bytes, with one fetch from the backend per item");

        // The chunks of a copy reach the destination as they arrive, not after the last.
        rig.Fake.Files["big"] = Bytes(5 * Chunk, 34);
        var writes = new List<int>();
        var sink = new RecordingStream(writes);
        await Within(rig.Proxy.CopyToAsync(AttachmentOf("big"), sink));
        Check(writes.Count == 5 && writes.All(w => w == Chunk), "a copy is written chunk by chunk: " + string.Join(",", writes));
        Console.WriteLine("PASS A copy is written to the destination one chunk at a time");

        // A copy does not need an image, nor an image a copy: the two are asked for under their own port.
        rig.Fake.Images["only-image"] = Bytes(10, 35);
        Check(await Catch(() => rig.Proxy.CopyToAsync(AttachmentOf("only-image"), new MemoryStream())) is BackendException { Failure: BackendFailure.Unavailable });
        rig.Fake.Files["only-file"] = Bytes(10, 36);
        Check(await Catch(() => rig.Proxy.ReadImageAsync(AttachmentOf("only-file"))) is BackendException { Failure: BackendFailure.Unavailable });
        Console.WriteLine("PASS A read and a copy of the same attachment are different questions to the host");
    }

    private sealed class RecordingStream(List<int> writes) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => writes.Add(count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { writes.Add(buffer.Length); return ValueTask.CompletedTask; }
    }

    private static async Task DownloadErrorsAsync()
    {
        using var rig = new Rig();
        rig.Fake.Images["a"] = Bytes(10);
        rig.Fake.Files["a"] = Bytes(10);
        var thrown = new Exception[]
        {
            new BackendException(BackendFailure.Forbidden, "Not allowed here."),
            new BackendException(BackendFailure.RateLimited, "Slow down.") { Transient = true },
            new BackendException(BackendFailure.AuthenticationRequired, "Sign in again."),
            new NotSupportedException("secret-not-supported"),
            new OperationCanceledException("secret-cancel"),
            new InvalidOperationException("secret-detail C:\\Users\\someone\\photo.jpg"),
            // The one word the tile and the viewer decide on (MediaAnswers.IsUnavailable) crosses as itself.
            new InvalidOperationException("media_unavailable"),
            new IOException("secret-io"),
        };
        var seen = 0;
        foreach (var exception in thrown)
        {
            rig.Fake.Enter = (_, _) => Task.FromException(exception);
            foreach (var call in new Func<Task>[]
            {
                () => rig.Proxy.ReadImageAsync(AttachmentOf("a")),
                () => rig.Proxy.CopyToAsync(AttachmentOf("a"), new MemoryStream()),
            })
            {
                var caught = await Catch(call);
                switch (exception)
                {
                    case BackendException backend:
                        Check(caught is BackendException b && b.Failure == backend.Failure && b.Transient == backend.Transient && b.Message == backend.Message, "BackendException: " + caught);
                        break;
                    case NotSupportedException:
                        Check(caught is NotSupportedException ns && !ns.Message.Contains("secret"));
                        break;
                    case OperationCanceledException:
                        Check(caught is OperationCanceledException oc && !oc.Message.Contains("secret"));
                        break;
                    case InvalidOperationException { Message: "media_unavailable" }:
                        Check(caught is InvalidOperationException { Message: "media_unavailable" } && MessageLink.Presentation.Services.MediaAnswers.IsUnavailable(caught!), "a code word crosses as itself: " + caught);
                        break;
                    default:
                        Check(caught is BackendException { Failure: BackendFailure.InvalidResponse, Message: ProtocolClient.FailedSentence }, exception.GetType().Name + " becomes the fixed sentence: " + caught);
                        break;
                }
                seen++;
            }
        }
        rig.Fake.Enter = (_, _) => Task.CompletedTask;

        // A cancel from the caller reaches the server and ends the read.
        var entered = new TaskCompletionSource();
        var hostSawCancel = new TaskCompletionSource();
        rig.Fake.Enter = async (_, ct) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { hostSawCancel.TrySetResult(); throw; }
        };
        using var source = new CancellationTokenSource();
        var reading = rig.Proxy.ReadImageAsync(AttachmentOf("a"), source.Token);
        await Within(entered.Task);
        source.Cancel();
        await Within(hostSawCancel.Task);
        Check(await Catch(async () => await reading) is OperationCanceledException);
        Check(await Catch(() => rig.Proxy.ReadImageAsync(AttachmentOf("a"), source.Token)) is OperationCanceledException, "and a token already cancelled never reaches the host");

        // A connection that goes while a copy is under way.
        using var closing = new Rig();
        closing.Fake.Files["big"] = Bytes(3 * Chunk);
        var firstChunk = new TaskCompletionSource();
        var copying = closing.Proxy.CopyToAsync(AttachmentOf("big"), new BreakingStream(() => { firstChunk.TrySetResult(); closing.Protocol.Client.Close(); }));
        await Within(firstChunk.Task);
        Check(await Catch(async () => await copying) is BackendException { Failure: BackendFailure.Unavailable }, "a copy cut off by a lost connection fails as unavailable");
        Console.WriteLine($"PASS {seen} (read or copy x exception) pairs re-throw what a direct call would, a cancel ends the read on the host, and a lost connection mid-copy is unavailable");
    }

    // The pending bubble of a photo being sent draws from bytes held in this process (DraftMediaStore), which the
    // server cannot see: they are answered before the host is asked, so no media.read crosses and the host never logs a
    // failed read for them.
    private static async Task DraftPicturesAsync()
    {
        using var rig = new Rig();
        var draft = Bytes(Chunk + 17, 5);
        var drafts = new Dictionary<string, byte[]> { ["draft-media:one"] = draft };
        var proxy = new MediaProxy(rig.Protocol.Client, new ServerStateCache(), draftBytes: attachment => attachment.SourceUrl is { } source && drafts.TryGetValue(source, out var bytes) ? bytes : null);
        var pending = AttachmentOf("pending") with { SourceUrl = "draft-media:one" };

        Check((await proxy.ReadImageAsync(pending)).SequenceEqual(draft), "a draft reads from the client's own store");
        Check((await proxy.ReadImageAsync(pending, inline: true)).SequenceEqual(draft), "inline too");
        using var saved = new MemoryStream();
        await proxy.CopyToAsync(pending, saved);
        Check(saved.ToArray().SequenceEqual(draft), "and a draft saves from it");
        Check(rig.Protocol.Served.Count(ProtocolMethods.MediaRead) == 0 && rig.Fake.CallsOf("read") == 0 && rig.Fake.CallsOf("copy") == 0, "no media.read crossed for a draft");

        // Anything else still goes to the server.
        rig.Fake.Images["a"] = Bytes(10);
        Check((await proxy.ReadImageAsync(AttachmentOf("a"))).Length == 10 && rig.Protocol.Served.Count(ProtocolMethods.MediaRead) == 1, "a picture that is not a draft is read from the host");
        Console.WriteLine("PASS a draft picture is read and saved from the client's own store with no media.read, and any other picture still crosses");
    }

    // A GIF clip of an account the state names no scope for (an added account since removed) played from the host's
    // copy, which asks no account: Save follows what played. Before it played, a failed read, a video that is no clip,
    // and a lost host save nothing.
    private static async Task PlayedClipsAsync()
    {
        using var rig = new Rig();
        var state = new ServerStateCache();
        var proxy = new MediaProxy(rig.Protocol.Client, state);
        var clipId = "messenger-media:account:" + new string('a', 32) + ":clip";
        var clip = AttachmentOf(clipId, "video", "video/mp4") with { IsGif = true };
        var video = AttachmentOf("messenger-media:video", "video", "video/mp4");
        var missing = AttachmentOf("messenger-media:missing", "video", "video/mp4") with { IsGif = true };
        rig.Fake.Files[clipId] = Bytes(40);
        rig.Fake.Files[video.Id!] = Bytes(40);
        Check(!proxy.CanSave(clip) && !proxy.CanSave(video), "nothing saves before it plays");
        foreach (var each in new[] { clip, video }) { using var played = new MemoryStream(); await proxy.CopyToAsync(each, played); }
        Check(await Catch(async () => { using var none = new MemoryStream(); await proxy.CopyToAsync(missing, none); }) is not null, "a clip the host does not hold fails");
        Check(proxy.CanSave(clip), "a clip that played saves");
        Check(!proxy.CanSave(video) && !proxy.CanSave(missing), "a video that is no clip, or a clip that did not play, does not");
        state.MarkLost();
        Check(!proxy.CanSave(clip), "a lost host saves nothing");
        // A save whose own file fails (a full disk) says nothing of the host's copy; the host answering it cannot give
        // the clip does.
        var other = new MediaProxy(rig.Protocol.Client, new ServerStateCache());
        using (var again = new MemoryStream()) await other.CopyToAsync(clip, again);
        Check(other.CanSave(clip), "a clip played again saves");
        Check(await Catch(() => other.CopyToAsync(clip, new BreakingStream(() => throw new IOException("Synthetic full disk")))) is IOException && other.CanSave(clip),
            "a destination that fails leaves Save on");
        rig.Fake.Files.TryRemove(clipId, out _);
        // Another copy of the same clip (its cached read is keyed by the whole attachment), so the host is asked again.
        Check(await Catch(async () => { using var none = new MemoryStream(); await other.CopyToAsync(clip with { Name = "clip-again.x" }, none); }) is not null && !other.CanSave(clip),
            "a clip the host no longer gives saves no longer");
        Console.WriteLine("PASS A GIF clip that played saves, though its account has no scope: the host serves it from its own copy");
    }

    private sealed class BreakingStream(Action onWrite) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => onWrite();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { onWrite(); return ValueTask.CompletedTask; }
    }

    private static async Task ReadRulesAsync()
    {
        var fake = new MediaFake();
        fake.Images["a"] = Bytes(100, 41);
        fake.Files["a"] = Bytes(100, 42);
        using var raw = new RawHost(HostOf(fake, new UploadStore()));
        await raw.HelloAsync();
        var attachment = JsonSerializer.Serialize(AttachmentOf("a"), ProtocolJson.Options);

        var whole = await raw.AskTextAsync(ProtocolMethods.MediaRead, $"{{\"attachment\":{attachment},\"offset\":0,\"count\":1000}}");
        var chunk = whole.ResultAs<MediaChunk>()!;
        Check(whole.Error is null && chunk.Total == 100 && Convert.FromBase64String(chunk.Data).AsSpan().SequenceEqual(fake.Images["a"]), "a count above the size answers what there is");
        var tail = (await raw.AskTextAsync(ProtocolMethods.MediaRead, $"{{\"attachment\":{attachment},\"offset\":60,\"count\":1000}}")).ResultAs<MediaChunk>()!;
        Check(Convert.FromBase64String(tail.Data).AsSpan().SequenceEqual(fake.Images["a"].AsSpan(60)) && tail.Total == 100);
        var end = (await raw.AskTextAsync(ProtocolMethods.MediaRead, $"{{\"attachment\":{attachment},\"offset\":100,\"count\":10}}")).ResultAs<MediaChunk>()!;
        Check(end.Data == "" && end.Total == 100, "at the end there is nothing more");
        var saved = (await raw.AskTextAsync(ProtocolMethods.MediaRead, $"{{\"attachment\":{attachment},\"offset\":0,\"count\":10,\"save\":true}}")).ResultAs<MediaChunk>()!;
        Check(Convert.FromBase64String(saved.Data).AsSpan().SequenceEqual(fake.Files["a"].AsSpan(0, 10)), "save asks for the file");
        var middle = (await raw.AskTextAsync(ProtocolMethods.MediaRead, $"{{\"attachment\":{attachment},\"offset\":10,\"count\":5,\"inline\":false,\"save\":false}}")).ResultAs<MediaChunk>()!;
        Check(Convert.FromBase64String(middle.Data).AsSpan().SequenceEqual(fake.Images["a"].AsSpan(10, 5)));
        Check(fake.CallsOf("read") == 1 && fake.CallsOf("copy") == 1, "five chunks of an image were one fetch");

        foreach (var bad in new[]
        {
            $"{{\"attachment\":{attachment},\"offset\":0,\"count\":0}}",
            $"{{\"attachment\":{attachment},\"offset\":0,\"count\":-5}}",
            $"{{\"attachment\":{attachment},\"offset\":0,\"count\":{Chunk + 1}}}",
            $"{{\"attachment\":{attachment},\"offset\":-1,\"count\":10}}",
            $"{{\"attachment\":{attachment},\"offset\":101,\"count\":10}}",
            $"{{\"attachment\":{attachment},\"offset\":0}}",
            $"{{\"attachment\":{attachment},\"count\":10}}",
            "{\"offset\":0,\"count\":10}",
            "{\"attachment\":{\"name\":\"x\"},\"offset\":0,\"count\":10}",
            $"{{\"attachment\":{attachment},\"offset\":\"0\",\"count\":10}}",
        })
            Check((await raw.AskTextAsync(ProtocolMethods.MediaRead, bad)).Error?.Code == ProtocolErrorCodes.InvalidRequest, bad);
        Check((await raw.AskTextAsync(ProtocolMethods.MediaRead, $"{{\"attachment\":{attachment},\"offset\":0,\"count\":{Chunk}}}")).Error is null, "and a count of exactly 1 MiB is taken");
        Console.WriteLine("PASS media.read cuts a chunk from the one fetch, answers short at the end and empty past it, tells a read from a saved copy, and refuses a count that is not 1 to 1 MiB, a negative or missing offset and an attachment that is not one");
    }

    private static async Task ReadCacheAsync()
    {
        var clock = new ManualClock();
        var cache = new MediaReadCache(clock) { Lifetime = TimeSpan.FromSeconds(30), FinishedLifetime = TimeSpan.FromSeconds(2), MaxEntries = 2, MaxBytes = 100 };
        var fetched = new ConcurrentDictionary<string, int>();
        Func<CancellationToken, Task<byte[]>> Fetch(string key, int size = 10) => _ =>
        {
            fetched.AddOrUpdate(key, 1, (_, n) => n + 1);
            return Task.FromResult(new byte[size]);
        };

        await cache.GetAsync("a", Fetch("a"), default);
        await cache.GetAsync("a", Fetch("a"), default);
        Check(fetched["a"] == 1 && cache.Count == 1 && cache.HeldBytes == 10, "a second ask is the same bytes");
        clock.Advance(TimeSpan.FromSeconds(29));
        await cache.GetAsync("a", Fetch("a"), default);
        clock.Advance(TimeSpan.FromSeconds(29));
        await cache.GetAsync("a", Fetch("a"), default);
        Check(fetched["a"] == 1, "each ask renews the item's life");
        clock.Advance(TimeSpan.FromSeconds(31));
        await cache.GetAsync("a", Fetch("a"), default);
        Check(fetched["a"] == 2, "after thirty seconds unasked it is fetched again");

        cache.Finish("a");
        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.GetAsync("a", Fetch("a"), default);
        Check(fetched["a"] == 2, "a finished item is kept a moment");
        cache.Finish("a");
        clock.Advance(TimeSpan.FromSeconds(3));
        await cache.GetAsync("a", Fetch("a"), default);
        Check(fetched["a"] == 3 && cache.HeldBytes == 10, "and then released, long before thirty seconds");

        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.GetAsync("b", Fetch("b"), default);
        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.GetAsync("c", Fetch("c"), default);
        Check(cache.Count == 2 && cache.HeldBytes == 20, "at most MaxEntries are held");
        await cache.GetAsync("b", Fetch("b"), default);
        await cache.GetAsync("c", Fetch("c"), default);
        Check(fetched["b"] == 1 && fetched["c"] == 1, "the newest are kept");
        await cache.GetAsync("a", Fetch("a"), default);
        Check(fetched["a"] == 4 && cache.Count == 2, "and the one asked for longest ago went");

        var bytesBound = new MediaReadCache(clock) { MaxBytes = 25, MaxEntries = 10 };
        await bytesBound.GetAsync("x", Fetch("x", 10), default);
        await bytesBound.GetAsync("y", Fetch("y", 10), default);
        await bytesBound.GetAsync("z", Fetch("z", 10), default);
        Check(bytesBound.HeldBytes <= 25 && bytesBound.Count == 2, "and so are the bytes");
        var returned = await bytesBound.GetAsync("huge", Fetch("huge", 26), default);
        Check(returned.Length == 26 && bytesBound.Count == 2 && bytesBound.HeldBytes <= 25, "an item larger than the bound is handed over and not kept");
        await bytesBound.GetAsync("huge", Fetch("huge", 26), default);
        Check(fetched["huge"] == 2);

        // A fetch that fails is not kept, and the caller sees the failure.
        var failures = 0;
        for (var i = 0; i < 2; i++)
        {
            var caught = await Catch(() => cache.GetAsync("bad", _ => { failures++; return Task.FromException<byte[]>(new IOException("secret-io")); }, default));
            Check(caught is IOException);
        }
        Check(failures == 2 && await cache.GetAsync("bad", Fetch("bad"), default) is { Length: 10 }, "a failed read is asked again");

        // Bytes go when their time is up, with no further read on the connection, rather than staying until the
        // next read or the close.
        var timed = new MediaReadCache { Lifetime = TimeSpan.FromMilliseconds(100) };
        await timed.GetAsync("v", Fetch("v", 10), default);
        for (var waited = 0; timed.Count > 0; waited += 20)
        {
            Check(waited < 3000, "an expired read's bytes were held with nothing asking for them");
            await Task.Delay(20);
        }
        Check(timed.HeldBytes == 0);

        // A connection that closes lets go of the bytes it was reading at once, and keeps nothing fetched after: its
        // cache's wake would otherwise hold them for up to 30 s, and every reconnect would make another.
        var media = new MediaFake();
        media.Images["held"] = Bytes(3000, 41);
        var connectionCache = new MediaReadCache();
        var reader = new RawHost(HostOf(media, null), cache: connectionCache);
        await reader.HelloAsync();
        Check((await reader.AskAsync(ProtocolMethods.MediaRead, new MediaReadParams(AttachmentOf("held"), 0, 10))).Error is null && connectionCache.Count == 1, "the first chunk's read was not kept");
        reader.Dispose();
        await Within(reader.Ended);
        Check(connectionCache.Count == 0 && connectionCache.HeldBytes == 0, "a closed connection's media bytes were still held");
        Check(await connectionCache.GetAsync("late", Fetch("late", 10), default) is { Length: 10 } && connectionCache.Count == 0, "a read after the close was kept");

        // Two callers at once share one fetch.
        var gate = new TaskCompletionSource();
        var starts = 0;
        Func<CancellationToken, Task<byte[]>> slow = async _ => { Interlocked.Increment(ref starts); await gate.Task; return [1, 2, 3]; };
        var one = cache.GetAsync("shared", slow, default);
        var two = cache.GetAsync("shared", slow, default);
        await Task.Delay(50);
        gate.SetResult();
        Check((await Within(one)).AsSpan().SequenceEqual(new byte[] { 1, 2, 3 }) && (await Within(two)).AsSpan().SequenceEqual(new byte[] { 1, 2, 3 }) && starts == 1, "callers that ask together share one fetch");

        // The caller whose fetch it was gives up; the other, who did not, still gets its bytes.
        var attempts = 0;
        var entered = new TaskCompletionSource();
        Func<CancellationToken, Task<byte[]>> fetchOnce = async ct =>
        {
            if (Interlocked.Increment(ref attempts) == 1) { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }
            return [9];
        };
        using var cancelFirst = new CancellationTokenSource();
        var owner = cache.GetAsync("handover", fetchOnce, cancelFirst.Token);
        await Within(entered.Task);
        var waiter = cache.GetAsync("handover", fetchOnce, default);
        cancelFirst.Cancel();
        Check(await Catch(async () => await owner) is OperationCanceledException);
        Check((await Within(waiter)).AsSpan().SequenceEqual(new byte[] { 9 }) && attempts == 2, "a caller who did not cancel asks again");
        Console.WriteLine("PASS The read cache keeps an item thirty seconds from its last ask and two after its last chunk, holds at most its entries and bytes (oldest ask first), hands over what is too big, forgets a failed read, shares one fetch between callers and survives the first caller cancelling");
    }

    // ---- A server that answers as it likes ----

    private static async Task ScriptedHostAsync()
    {
        var data = Bytes(10, 51);
        async Task<(Exception? Error, byte[]? Image, byte[]? Copy)> Read(Func<MediaReadParams, MediaChunk> script)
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
            using var client = new ProtocolClient(clientEnd, "0.0.0-test");
            var proxy = new MediaProxy(client, new ServerStateCache());
            byte[]? image = null, copy = null;
            var error = await Catch(async () => image = await proxy.ReadImageAsync(AttachmentOf("a")));
            var copyError = await Catch(async () =>
            {
                using var sink = new MemoryStream();
                await proxy.CopyToAsync(AttachmentOf("a"), sink);
                copy = sink.ToArray();
            });
            Check((error is null) == (copyError is null), "a read and a copy judge the same host alike");
            client.Dispose();
            await Within(pump);
            return (error ?? copyError, image, copy);
        }

        // A server that sends less than asked, in small pieces: reassembled.
        var small = await Read(p => new MediaChunk(Convert.ToBase64String(data, (int)p.Offset, (int)Math.Min(3, data.Length - p.Offset)), data.Length));
        Check(small.Error is null && small.Image!.AsSpan().SequenceEqual(data) && small.Copy!.AsSpan().SequenceEqual(data), "pieces of three bytes");
        // Lies and nonsense: all an InvalidResponse, none a hang.
        var cases = new (string What, Func<MediaReadParams, MediaChunk> Script)[]
        {
            ("the total changes", p => new MediaChunk(Convert.ToBase64String(data, (int)p.Offset, (int)Math.Min(3, data.Length - p.Offset)), data.Length + (p.Offset > 0 ? 1 : 0))),
            ("an empty chunk before the end", p => new MediaChunk("", data.Length)),
            ("a chunk longer than the total", p => new MediaChunk(Convert.ToBase64String(data), 5)),
            ("a negative total", p => new MediaChunk("", -1)),
            ("text that is not base64", p => new MediaChunk("not base64!", data.Length)),
            ("a total too large for an array", p => new MediaChunk("", long.MaxValue)),
        };
        foreach (var (what, script) in cases)
        {
            var result = await Read(script);
            Check(result.Error is BackendException { Failure: BackendFailure.InvalidResponse, Message: ProtocolClient.UnreadableSentence }, what + ": " + result.Error);
        }
        // An empty item.
        var nothing = await Read(p => new MediaChunk("", 0));
        Check(nothing.Error is null && nothing.Image!.Length == 0 && nothing.Copy!.Length == 0);
        Console.WriteLine("PASS A client reassembles chunks of any size the host chooses and fails InvalidResponse, without hanging, on a changing or impossible total, an empty chunk before the end, a chunk past the total or text that is not base64");
    }

    // ---- What reaches the log ----

    private static async Task LogLinesAsync()
    {
        var folder = TempFolder();
        try
        {
            var log = new List<string>();
            void Write(string line) { lock (log) log.Add(line); }
            var store = new UploadStore(folder, log: Write) { MemoryThreshold = 100 };
            using var rig = new Rig(store);
            var marker = "SECRETBYTES"u8.ToArray();
            byte[] Secret(int size) => [.. marker, .. Bytes(size, 61)];
            var name = "secret-name-xyz é.jpg";

            await Within(rig.Proxy.SendAsync("secret-chat-id", FileOf(Secret(50), name)));
            await Within(rig.Proxy.SendAsync("secret-chat-id", FileOf(Secret(5000), name), default, "secret caption"));
            await Within(rig.Proxy.SendBatchAsync("secret-chat-id", [FileOf(Secret(10), name), FileOf(Secret(300), name)]));
            await Within(rig.Proxy.GetFilePermissionAsync("secret-chat-id", FileOf(Secret(10), name)));
            rig.Fake.Images["secret-attachment-id"] = Secret(3000);
            rig.Fake.Files["secret-attachment-id"] = Secret(3000);
            await Within(rig.Proxy.ReadImageAsync(AttachmentOf("secret-attachment-id")));
            await Within(rig.Proxy.CopyToAsync(AttachmentOf("secret-attachment-id"), new MemoryStream()));
            // Refusals, failures and an abort.
            await Catch(() => rig.Proxy.SendAsync("secret-chat-id", FileOf(Secret(50), name) with { Length = 7 }));
            rig.Fake.Enter = (_, _) => Task.FromException(new InvalidOperationException("secret-detail " + name));
            await Catch(() => rig.Proxy.SendAsync("secret-chat-id", FileOf(Secret(50), name)));
            await Catch(() => rig.Proxy.ReadImageAsync(AttachmentOf("secret-attachment-id")));
            rig.Fake.Enter = (_, _) => Task.CompletedTask;
            using var raw = new RawHost(HostOf(rig.Fake, store), log: Write);
            await raw.HelloAsync();
            await raw.UploadAsync(Secret(40), name: name, end: false);
            await raw.AskTextAsync(ProtocolMethods.MediaUploadChunk, "{\"uploadId\":\"secret-id\",\"offset\":0,\"data\":\"U0VDUkVU\"}");
            await raw.AskTextAsync(ProtocolMethods.MediaUploadBegin, "{\"mimeType\":\"secret/type\",\"length\":-5,\"fileName\":\"" + name + "\"}");
            var clock = new ManualClock();
            var expiring = new UploadStore(time: clock, log: Write);
            expiring.Begin("secret/type", 10);
            clock.Advance(TimeSpan.FromHours(2));
            expiring.Sweep();

            List<string> lines;
            lock (log) lines = [.. log];
            lock (rig.Log) lines.AddRange(rig.Log);
            var base64 = Convert.ToBase64String(marker.AsSpan(0, 9).ToArray());
            Check(lines.Count > 15, "the run wrote log lines to look at: " + lines.Count);
            foreach (var line in lines)
            {
                Check(!line.Contains("secret", StringComparison.OrdinalIgnoreCase) && !line.Contains("SECRETBYTES", StringComparison.Ordinal) && !line.Contains(base64, StringComparison.Ordinal)
                    && !line.Contains("xyz", StringComparison.Ordinal) && !line.Contains(".jpg", StringComparison.Ordinal) && !line.Contains("image/jpeg", StringComparison.Ordinal), "a log line carries content: " + line);
                Check(Regex.IsMatch(line, @"^protocol (upload (begin bytes=\d+ open=\d+|end bytes=\d+|consumed bytes=\d+ files=\d+|aborted|expired n=\d+|refused reason=[a-z]+)|journal [a-z=\- ]+|connected version=\d+|hello version=\d+ app=[\w.\-]+)$"), "an unexpected log line: " + line);
            }
            Check(lines.Any(line => line.StartsWith("protocol upload begin bytes=", StringComparison.Ordinal)) && lines.Any(line => line.StartsWith("protocol upload consumed bytes=", StringComparison.Ordinal))
                && lines.Any(line => line.StartsWith("protocol upload refused reason=", StringComparison.Ordinal)) && lines.Any(line => line.StartsWith("protocol upload expired n=", StringComparison.Ordinal)), "the lines that should be there are");
            // Neither does a failure reach the caller with the file's name in it.
            var caught = await Catch(() => rig.Proxy.SendAsync("c", FileOf(Secret(50), name) with { Length = 7 }));
            Check(caught is SendException send && !send.Message.Contains("secret") && !send.Message.Contains(name), "the failure the caller sees names no file");
            expiring.Dispose();
        }
        finally { Directory.Delete(folder, recursive: true); }
        Console.WriteLine("PASS Uploads, sends, reads, refusals and expiry write only fixed words and sizes to the log: no file name, type, chat, caption or byte, and no line outside the known formats");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolMediaChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static class Assert
    {
        public static T Throws<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T expected) { return expected; }
            throw new Exception($"expected {typeof(T).Name}");
        }
    }
}
