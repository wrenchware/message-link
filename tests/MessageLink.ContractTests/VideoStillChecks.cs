using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// A video its network sent no still for gets one made from the video: only when the provider has none, from a download
// the provider keeps for playing it, once, shared by whoever asks at the same time, and without a trace of the clip in
// the log. The Windows extractor itself needs a real player and is exercised outside this harness.
internal static class VideoStillChecks
{
    private static void Check(bool condition, string what) { if (!condition) throw new InvalidOperationException("Video still assertion failed: " + what); }

    private static readonly byte[] Frame = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
    private static readonly Regex Line = new(@"^media video still provider=(google|voice) source=(provider|frame|none) ms=\d+ video_kb=\d+$");
    private static readonly MessageAttachment Google = new("private-name.mp4", "video", "video/mp4", 4096, false, false, false, "google-media:SECRET-VIDEO-ID");
    private static readonly MessageAttachment GoogleWithStill = Google with { SourceUrl = "google-preview:SECRET-VIDEO-ID" };

    public static async Task RunAsync()
    {
        Who();
        await MadeOnceAsync();
        await ProviderStillAsync();
        await TransientAsync();
        await SharedAsync();
        await FailuresAsync();
        await LeavingAsync();
    }

    private static void Who()
    {
        MessageAttachment With(string id, string type = "video", string? mime = "video/mp4", string? still = null, bool gif = false) =>
            new("clip", type, mime, 10, false, gif, false, id, still);
        // Google with no thumbnail and Voice, whose videos never have one, make their own; the others name theirs.
        Check(ProviderMedia.DerivesVideoStill(Google) && ProviderMedia.DerivesVideoStill(With("gvoice-media:a|b")), "google and voice without a still");
        Check(!ProviderMedia.DerivesVideoStill(GoogleWithStill), "a provider's thumbnail is used, nothing is downloaded for it");
        Check(!ProviderMedia.DerivesVideoStill(With("messenger-media:x")) && !ProviderMedia.DerivesVideoStill(With("instagram-media:x")), "messenger and instagram are untouched");
        Check(ProviderMedia.DerivesVideoStill(With("google-media:x", type: "file", mime: "video/3gpp")), "a video by its type");
        Check(!ProviderMedia.DerivesVideoStill(With("google-media:x", type: "img", mime: "image/jpeg")) &&
            !ProviderMedia.DerivesVideoStill(With("google-media:x", gif: true)) && !ProviderMedia.DerivesVideoStill(With("other:x")), "photos, clips that loop and strangers");
        Console.WriteLine("PASS Only a Google Messages or Google Voice video with no still of its own is given one made from the clip");
    }

    private static async Task MadeOnceAsync()
    {
        using var world = new World();
        var video = new byte[] { 9, 9, 9, 9 };
        var first = await world.Stills.ReadAsync(Google, world.Read(video), CancellationToken.None);
        Check(first.SequenceEqual(Frame) && world.Reads == 1 && world.Extractions == 1, "downloaded and extracted once");
        Check(world.LastVideo!.SequenceEqual(video) && world.LastMime == "video/mp4" && world.LastEdge == VideoStills.LongEdge, "extractor gets the downloaded bytes");
        Check(await world.Disk.HoldsAsync(world.Profile, VideoStills.FrameKey(Google)), "the frame is kept in the protected cache");
        Check(VideoStills.FrameKey(Google) != Google.Id && VideoStills.FrameKey(Google) != Google.Id + ":thumbnail" &&
            !await world.Disk.HoldsAsync(world.Profile, Google.Id!), "the frame has its own key, apart from the video's and the thumbnail's");
        var second = await world.Stills.ReadAsync(Google, world.Read(video), CancellationToken.None);
        Check(second.SequenceEqual(Frame) && world.Reads == 1 && world.Extractions == 1, "the second request is the cache's: no download, no extraction");
        // A new session finds the frame on disk too.
        var later = new World(world.Disk);
        var third = await later.Stills.ReadAsync(Google, later.Read(video), CancellationToken.None);
        Check(third.SequenceEqual(Frame) && later.Reads == 0 && later.Extractions == 0, "a later session does not make it again");
        Check(world.Log.Count(l => l.Contains("source=frame")) == 1 && later.Log.Count(l => l.Contains("source=frame ms=0 video_kb=0")) == 1, "one line each");
        Check(world.Log.All(l => Line.IsMatch(l)) && later.Log.All(l => Line.IsMatch(l)), "fixed format");
        Console.WriteLine("PASS A video with no thumbnail is downloaded and framed once, the frame kept under its own key and found again without either");
    }

    private static async Task ProviderStillAsync()
    {
        using var world = new World();
        world.Stills.NoteProvider(GoogleWithStill);
        world.Stills.NoteProvider(GoogleWithStill);
        Check(world.Log.Count == 1 && world.Log[0].StartsWith("media video still provider=google source=provider ") && Line.IsMatch(world.Log[0]), "said once, in the fixed format");
        Check(world.Reads == 0 && world.Extractions == 0, "nothing downloaded for a thumbnail the provider sent");
        await Task.CompletedTask;
        Console.WriteLine("PASS A thumbnail the provider sent is noted once and costs no download or extraction");
    }

    private static async Task TransientAsync()
    {
        using var world = new World();
        foreach (Exception failure in new Exception[] { new BackendException(BackendFailure.NotReady, $"not connected"), new IOException("network"), new TimeoutException() })
        {
            try { await world.Stills.ReadAsync(Google, _ => throw failure, CancellationToken.None); throw new InvalidOperationException("expected a failure"); }
            catch (Exception caught) when (caught == failure) { }
        }
        Check(world.Extractions == 0 && world.Log.Count == 0, "a failure for a moment makes no frame and says nothing");
        // And is not remembered: the next ask makes the frame.
        var frame = await world.Stills.ReadAsync(Google, world.Read([1]), CancellationToken.None);
        Check(frame.SequenceEqual(Frame) && world.Extractions == 1, "asked again, it works");
        Console.WriteLine("PASS A transient failure falls back to nothing, is not logged as no still and is tried again next time");
    }

    private static async Task SharedAsync()
    {
        using var world = new World();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var held = world.Read([7, 7], async () => { started.TrySetResult(); await release.Task; });
        var asks = Enumerable.Range(0, 6).Select(_ => world.Stills.ReadAsync(Google, held, CancellationToken.None)).ToArray();
        await started.Task;
        // Fixed: the other asks joining the held download give no signal; they must be waiting before it is released.
        await Task.Delay(100);
        release.SetResult();
        var results = await Task.WhenAll(asks);
        Check(results.All(r => r.SequenceEqual(Frame)) && world.Reads == 1 && world.Extractions == 1, "six tiles, one download, one extraction");
        // Different videos are not merged.
        var other = Google with { Id = "google-media:OTHER" };
        await Task.WhenAll(world.Stills.ReadAsync(Google with { Id = "google-media:A" }, world.Read([1]), CancellationToken.None),
            world.Stills.ReadAsync(other, world.Read([2]), CancellationToken.None));
        Check(world.Reads == 3 && world.Extractions == 3, "each video its own");
        Console.WriteLine("PASS Concurrent requests for one video share a single download and a single extraction");
    }

    private static async Task FailuresAsync()
    {
        // The extractor finds no frame (a codec Windows cannot play): no still, one "none" line, the clip not tried
        // again at once.
        using (var world = new World { Extracts = _ => null })
        {
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, world.Read([1, 2, 3]), CancellationToken.None));
            Check(world.Log.Count == 1 && world.Log[0].Contains("source=none") && Line.IsMatch(world.Log[0]), "logged as none");
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, world.Read([1, 2, 3]), CancellationToken.None));
            Check(world.Reads == 1 && world.Extractions == 1 && world.Log.Count == 1, "not downloaded and decoded again every time its tile is drawn");
            Check(!await world.Disk.HoldsAsync(world.Profile, VideoStills.FrameKey(Google)), "nothing kept");
        }
        // The extractor throws.
        using (var world = new World { Extracts = _ => throw new InvalidOperationException("codec") })
        {
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, world.Read([1]), CancellationToken.None));
            Check(world.Log.Single().Contains("source=none"), "an extractor failure is none too");
        }
        // The provider has no such video: no extraction, none once, and asked again later because it may only not be
        // handed out yet.
        using (var world = new World())
        {
            Task<byte[]> Missing(CancellationToken _) => throw new InvalidOperationException("media_unavailable");
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, Missing, CancellationToken.None));
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, Missing, CancellationToken.None));
            Check(world.Extractions == 0 && world.Log.Count == 1 && world.Log[0].Contains("source=none"), "none once");
            var frame = await world.Stills.ReadAsync(Google, world.Read([1]), CancellationToken.None);
            Check(frame.SequenceEqual(Frame), "and made when the video is there");
        }
        // Over the provider's size limit is permanent too.
        using (var world = new World())
        {
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, _ => throw new BackendException(BackendFailure.Unsupported, $"too big"), CancellationToken.None));
            Check(world.Extractions == 0 && world.Log.Single().Contains("source=none"), "unsupported size is none");
        }
        // A voice video's lines say so, and never the clip.
        using (var world = new World())
        {
            var voice = new MessageAttachment("another-private-name.3gp", "video", "video/3gpp", null, false, false, false, "gvoice-media:SECRET-ACCOUNT|SECRET-ID");
            await world.Stills.ReadAsync(voice, world.Read([1]), CancellationToken.None);
            Check(world.Log.Single().StartsWith("media video still provider=voice source=frame ") && Line.IsMatch(world.Log.Single()), "voice");
            Check(world.LastMime == "video/3gpp", "the clip's own type goes to the player");
        }
        // Whatever happened, nothing identifying reached the log.
        using (var world = new World { Extracts = _ => null })
        {
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, world.Read([1]), CancellationToken.None));
            world.Stills.NoteProvider(GoogleWithStill with { Id = "google-media:OTHER-SECRET" });
            var text = string.Join("\n", world.Log);
            Check(!text.Contains("SECRET") && !text.Contains("private") && !text.Contains(".mp4") && !text.Contains("google-media") && world.Log.All(l => Line.IsMatch(l)), "log has no ids or names");
        }
        Console.WriteLine("PASS A video that gives no frame has no still, is logged as none in the fixed format without ids or names, and is not retried every draw");
    }

    private static async Task LeavingAsync()
    {
        using var world = new World();
        CancellationToken seen = default;
        var started = new TaskCompletionSource();
        Task<byte[]> Slow(CancellationToken token) { seen = token; started.TrySetResult(); return Task.Delay(Timeout.Infinite, token).ContinueWith<byte[]>(_ => [], token); }
        using var gone = new CancellationTokenSource();
        var ask = world.Stills.ReadAsync(Google, Slow, gone.Token);
        await started.Task;
        gone.Cancel();
        try { await ask; throw new InvalidOperationException("expected cancellation"); } catch (OperationCanceledException) { }
        await Task.Delay(50);
        Check(seen.IsCancellationRequested && world.Extractions == 0 && world.Log.Count == 0, "a tile that scrolled away stops the download it alone was waiting for");
        Console.WriteLine("PASS The last tile to stop waiting cancels the download, and nothing is logged or made");
    }

    private static async Task ExpectUnavailableAsync(Func<Task<byte[]>> ask)
    {
        try { await ask(); throw new InvalidOperationException("Video still assertion failed: expected no still"); }
        catch (InvalidOperationException ex) when (ex.Message == "media_unavailable") { }
    }

    private sealed class World : IDisposable
    {
        private readonly string directory;
        public MediaDiskCache Disk { get; }
        public string Profile { get; }
        public VideoStills Stills { get; }
        public List<string> Log { get; } = [];
        public int Reads, Extractions;
        public byte[]? LastVideo;
        public string? LastMime;
        public int LastEdge;
        public Func<byte[], byte[]?> Extracts { get; init; } = _ => Frame;
        private readonly bool owns;

        public World(MediaDiskCache? shared = null)
        {
            owns = shared is null;
            directory = Path.Combine(Path.GetTempPath(), "MessageLink-video-still-" + Guid.NewGuid().ToString("N"));
            if (owns) Directory.CreateDirectory(directory);
            Disk = shared ?? new MediaDiskCache(Path.Combine(directory, "media.db"), new Protector(), 8 * 1024 * 1024);
            Profile = MessageLink.Presentation.Services.NotificationIdentity.ProfileAsync(new Tokens()).GetAwaiter().GetResult()!;
            Stills = new VideoStills(new Extractor(this), Disk, new Tokens(), Log.Add);
        }

        public Func<CancellationToken, Task<byte[]>> Read(byte[] video, Func<Task>? wait = null) => async _ =>
        {
            Interlocked.Increment(ref Reads);
            if (wait is not null) await wait();
            return video;
        };

        public void Dispose() { if (owns) try { Directory.Delete(directory, true); } catch { } }

        private sealed class Extractor(World world) : IVideoFrameExtractor
        {
            public Task<byte[]?> ExtractJpegAsync(byte[] video, string mimeType, int longEdge, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref world.Extractions);
                world.LastVideo = video; world.LastMime = mimeType; world.LastEdge = longEdge;
                return Task.FromResult(world.Extracts(video));
            }
        }
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-account");
    }
    private sealed class Protector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }
}
