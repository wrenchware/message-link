using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Storage;
using static ProtocolTransportChecks;

// A client of a Message Link Server makes the still of a video whose network sent none: a Linux server has no frame
// extractor and decodes nothing, so the client reads the clip whole the way playing it does (media.read with save),
// makes the frame with its own extractor through VideoStills, and keeps it in a cache of its own, never this PC's
// media.db. The extractor here is a fake; the Windows one needs a player.
internal static partial class ProtocolMediaChecks
{
    private static readonly byte[] StillFrame = [0xFF, 0xD8, 0xFF, 0xE0, 4, 5, 6];

    private static MessageAttachment VideoOf(string id, string? still = null) => new("private-clip.mp4", "video", "video/mp4", 4096, false, false, false, id, still);

    private sealed class StillsWorld : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "MessageLink-client-stills-" + Guid.NewGuid().ToString("N"));
        public readonly List<string> Log = [];
        public int Extractions;
        public byte[]? LastVideo;
        public int LastEdge;
        public Func<byte[], byte[]?> Extracts = _ => StillFrame;
        public MediaDiskCache Cache { get; }
        public string CacheFile { get; }

        public StillsWorld()
        {
            Directory.CreateDirectory(folder);
            CacheFile = Path.Combine(folder, ClientVideoStills.FileName);
            Cache = new MediaDiskCache(CacheFile, new ClientProtector(), 8 * 1024 * 1024);
        }

        public ClientVideoStills Stills(string serverId = "server-a") => new(new Extractor(this), Cache, serverId, line => { lock (Log) Log.Add(line); });

        public void Dispose() { try { Directory.Delete(folder, true); } catch { } }

        private sealed class Extractor(StillsWorld world) : IVideoFrameExtractor
        {
            public Task<byte[]?> ExtractJpegAsync(byte[] video, string mimeType, int longEdge, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref world.Extractions);
                world.LastVideo = video; world.LastEdge = longEdge;
                return Task.FromResult(world.Extracts(video));
            }
        }
    }

    private static async Task ClientVideoStillsAsync()
    {
        await ClientStillMadeOnceAsync();
        await ClientStillUnchangedAsync();
        await ClientStillSharedAsync();
        await ClientStillGivesUpAsync();
        ClientStillWiring();
    }

    // A media proxy over the rig with the world's stills, as ProtocolSeams.Over builds a server's client's.
    private static MediaProxy StillsProxy(Rig rig, StillsWorld world, string serverId = "server-a") =>
        new(rig.Protocol.Client, new ServerStateCache(), stills: world.Stills(serverId).Answer);

    private static async Task ClientStillMadeOnceAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        var proxy = StillsProxy(rig, world);
        int Reads() => rig.Protocol.Calls.Count(ProtocolMethods.MediaRead);

        // Made once: the clip crosses once by the save path (two chunks), one frame is made from exactly its bytes, and
        // nothing asks the host for a picture.
        var video = VideoOf("google-media:CLIP-ONE");
        var clip = Bytes(Chunk + 5, 61);
        rig.Fake.Files[video.Id!] = clip;
        var first = await Within(proxy.ReadImageAsync(video, inline: true));
        Check(first.SequenceEqual(StillFrame), "the inline read of a derivable video is the client's frame");
        Check(rig.Fake.CallsOf("copy") == 1 && rig.Fake.CallsOf("read") == 0 && Reads() == 2, $"the clip is read once as a saved copy: copies={rig.Fake.CallsOf("copy")} reads={rig.Fake.CallsOf("read")} media.read={Reads()}");
        Check(world.Extractions == 1 && world.LastVideo!.SequenceEqual(clip) && world.LastEdge == VideoStills.LongEdge, "one extraction, of the whole clip, at VideoStills' size");
        Check(await world.Cache.HoldsAsync("server-a", VideoStills.FrameKey(video)), "the frame is kept in the client's cache under the server's id");
        // From the new cache: no media.read and no extraction, in this session or the next.
        var second = await Within(proxy.ReadImageAsync(video, inline: true));
        Check(second.SequenceEqual(StillFrame) && Reads() == 2 && rig.Fake.CallsOf("copy") == 1 && world.Extractions == 1, "a second read is the cache's: no media.read, no extraction");
        var later = StillsProxy(rig, world);
        Check((await Within(later.ReadImageAsync(video, inline: true))).SequenceEqual(StillFrame) && Reads() == 2 && world.Extractions == 1, "a later session finds it on disk");
        // Another server's frames are not this one's: the same cache file under another pin makes its own.
        var other = StillsProxy(rig, world, "server-b");
        Check((await Within(other.ReadImageAsync(video, inline: true))).SequenceEqual(StillFrame) && world.Extractions == 2, "kept per server");
        Check(world.Log.Count(line => line.StartsWith("media video still provider=google source=frame ", StringComparison.Ordinal)) >= 2
            && world.Log.All(line => Regex.IsMatch(line, @"^media video still provider=google source=(frame|none) ms=\d+ video_kb=\d+$")), "VideoStills' line, in its fixed format, with no id");
        Console.WriteLine("PASS A client's inline read of a video with no still copies the clip once by the save path, extracts once, and serves the next read from its own cache with no media.read");
    }

    private static async Task ClientStillUnchangedAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        var proxy = StillsProxy(rig, world);
        var video = VideoOf("google-media:CLIP-ONE");
        rig.Fake.Files[video.Id!] = Bytes(100, 61);

        // A video that has its own still, a photo, a video of a network that names its stills, and any read that is
        // not inline all go to the server.
        var withStill = VideoOf("google-media:CLIP-TWO", still: "google-preview:CLIP-TWO");
        rig.Fake.Images[withStill.Id + ":inline"] = Bytes(40, 62);
        Check((await Within(proxy.ReadImageAsync(withStill, inline: true))).SequenceEqual(rig.Fake.Images[withStill.Id + ":inline"]), "a provider's still is the host's");
        var photo = AttachmentOf("google-media:PHOTO");
        rig.Fake.Images[photo.Id + ":inline"] = Bytes(30, 63);
        Check((await Within(proxy.ReadImageAsync(photo, inline: true))).SequenceEqual(rig.Fake.Images[photo.Id + ":inline"]), "a photo is the host's");
        var messenger = VideoOf("messenger-media:CLIP");
        rig.Fake.Images[messenger.Id + ":inline"] = Bytes(20, 64);
        Check((await Within(proxy.ReadImageAsync(messenger, inline: true))).SequenceEqual(rig.Fake.Images[messenger.Id + ":inline"]), "a messenger video is the host's");
        rig.Fake.Images[video.Id!] = Bytes(50, 65);
        Check((await Within(proxy.ReadImageAsync(video))).SequenceEqual(rig.Fake.Images[video.Id!]), "a read that is not inline (opening the video) is the host's");
        Check(rig.Fake.CallsOf("copy") == 0 && world.Extractions == 0 && rig.Fake.CallsOf("read") == 4, "none of them copied or extracted anything");
        Console.WriteLine("PASS A video with its own still, a photo, another network's video and a read that is not inline are asked of the host as before");
    }

    private static async Task ClientStillSharedAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        var proxy = StillsProxy(rig, world);
        int Reads() => rig.Protocol.Calls.Count(ProtocolMethods.MediaRead);

        // Tiles that ask together share one transfer and one extraction.
        var shared = VideoOf("google-media:CLIP-THREE");
        rig.Fake.Files[shared.Id!] = Bytes(3 * Chunk, 66);
        var release = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        rig.Fake.Enter = async (_, _) => { entered.TrySetResult(); await release.Task; };
        var before = Reads();
        var asks = Enumerable.Range(0, 5).Select(_ => proxy.ReadImageAsync(shared, inline: true)).ToArray();
        await Within(entered.Task);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        release.SetResult();
        var results = await Within(Task.WhenAll(asks));
        rig.Fake.Enter = (_, _) => Task.CompletedTask;
        Check(results.All(result => result.SequenceEqual(StillFrame)) && Reads() == before + 3 && world.Extractions == 1,
            $"five tiles, one transfer of three chunks, one extraction: media.read={Reads() - before} extractions={world.Extractions}");
        Console.WriteLine("PASS Concurrent reads of one video share a single transfer and a single extraction");
    }

    private static async Task ClientStillGivesUpAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        var proxy = StillsProxy(rig, world);
        int Reads() => rig.Protocol.Calls.Count(ProtocolMethods.MediaRead);

        // A clip that gives no frame is not read and decoded again every time its tile is drawn: unavailable, said
        // once, nothing kept.
        world.Extracts = _ => null;
        var broken = VideoOf("google-media:CLIP-FOUR");
        rig.Fake.Files[broken.Id!] = Bytes(100, 67);
        var before = Reads();
        var failed = await Catch(() => proxy.ReadImageAsync(broken, inline: true));
        Check(failed is InvalidOperationException { Message: "media_unavailable" } && MediaAnswers.IsUnavailable(failed!), "no frame reads as an unavailable picture: " + failed);
        var again = await Catch(() => proxy.ReadImageAsync(broken, inline: true));
        Check(again is InvalidOperationException { Message: "media_unavailable" } && Reads() == before + 1 && world.Extractions == 1, "given up on for the period: no second transfer or extraction");
        Check(!await world.Cache.HoldsAsync("server-a", VideoStills.FrameKey(broken)) && world.Log.Count(line => line.Contains("source=none", StringComparison.Ordinal)) == 1, "nothing kept, one none line");
        Check(!string.Join("\n", world.Log).Contains("CLIP", StringComparison.Ordinal) && !string.Join("\n", world.Log).Contains("private", StringComparison.Ordinal), "no id or name in the log");
        Console.WriteLine("PASS A video whose frame fails is unavailable and left alone for the give-up period, with one none line and nothing kept");
    }

    private static void ClientStillWiring()
    {

        // The cache is a new file of the client's own beside the server's settings, never this PC's media.db, and the
        // remote client is built with it.
        var path = ClientVideoStills.CachePath();
        Check(Path.GetFileName(path) == ClientVideoStills.FileName && ClientVideoStills.FileName != "media.db"
            && string.Equals(Path.GetDirectoryName(path), MessageLink.App.Services.AppPaths.Combine("Server"), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(path, MessageLink.App.Services.AppPaths.Combine("media.db"), StringComparison.OrdinalIgnoreCase), "the client's frames are kept apart from media.db");
        Check(ClientVideoStills.Create(null, new ClientProtector(), "server-a") is null, "no extractor, no client stills: the play button stays");
        var root = MediaRepositoryRoot();
        string Code(params string[] parts) => Regex.Replace(File.ReadAllText(Path.Combine([root, .. parts])), "//[^\\r\\n]*", "");
        var kept = Code("src", "MessageLink.App", "Services", "ClientVideoStills.cs");
        Check(kept.Contains("new MessageLink.Storage.MediaDiskCache(CachePath(), protector, Capacity)", StringComparison.Ordinal) && !kept.Contains("media.db", StringComparison.Ordinal)
            && !Regex.IsMatch(kept, "IAccessTokenStore|NotificationIdentity"), "ClientVideoStills makes its own cache, keyed by the server and not the profile");
        var local = Code("src", "MessageLink.App", "Services", "ProtocolSeams.Local.cs");
        var createLocal = local[local.IndexOf("public static ProtocolSeams CreateLocal(", StringComparison.Ordinal)..];
        Check(createLocal.Contains("var stills = remote ? ClientVideoStills.Create(provider.GetService<IVideoFrameExtractor>(), protector, serverId, AppLog.Write) : null;", StringComparison.Ordinal)
            && createLocal.Contains("stills: stills);", StringComparison.Ordinal) && !createLocal.Contains("MediaDiskCache>", StringComparison.Ordinal),
            "a client of a server on the network is not built with its own stills, or one on this PC is");
        Check(Code("src", "MessageLink.App", "Services", "ProtocolSeams.cs").Contains("stills: stills is null ? null : stills.Answer", StringComparison.Ordinal), "ProtocolSeams.Over hands the stills to the media proxy");
        // The tile's path reaches it: VideoStillTile is given App.MediaReader, which with a server is the seams'
        // MediaProxy, and asks it inline.
        Check(Code("src", "MessageLink.App", "Views", "MessageBubble.xaml.cs").Contains("new VideoStillTile(App.Ports.MediaReader, attachment, play)", StringComparison.Ordinal)
            && Code("src", "MessageLink.App", "Views", "VideoStillTile.cs").Contains("AttachmentPreviews.For(reader).LoadAsync(video, token)", StringComparison.Ordinal)
            && Code("src", "MessageLink.App", "Views", "AttachmentPreviews.cs").Contains("reader.ReadImageAsync(attachment, token, inline: true)", StringComparison.Ordinal)
            && Code("src", "MessageLink.App", "Services", "ClientPortRegistrations.cs").Contains("ServiceDescriptor.Singleton<IMediaReader>(sp => Ports(sp).MediaReader)", StringComparison.Ordinal)
            // That reader is the media proxy ProtocolSeams.Over built with the stills, handed to the port set as it is.
            && Code("src", "MessageLink.App", "Services", "ProtocolSeams.cs").Contains("ClientPorts.Over(client, state, messaging, media, identity)", StringComparison.Ordinal)
            && Code("src", "MessageLink.Client", "ClientPorts.cs").Contains("MediaReader = media, Attachments = media,", StringComparison.Ordinal)
            && !Code("src", "MessageLink.Client", "ClientPorts.cs").Contains("new MediaProxy(", StringComparison.Ordinal),
            "the video tile no longer reaches the proxy's inline read");
        Console.WriteLine("PASS The client's frames live in Server\\video-stills.db, never media.db; CreateLocal builds them for a server's client, and the video tile reads through them");
    }

    private static string MediaRepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
