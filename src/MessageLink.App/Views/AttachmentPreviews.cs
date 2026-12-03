using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App.Views;

// UI-thread ownership. Incoming warming and visible tiles share one decode and one bounded cache per reader.
// A picture is decoded at twice the size it is drawn, so it stays sharp at 200 %: the full preview (840 x 640) for a photo
// of its own (at most 420 x 320), a collage's or gallery's tile at twice its tile (Within). A tile reuses a full preview
// already decoded rather than decoding a smaller one.
internal sealed class AttachmentPreviews(IMediaReader reader) : IPictureSource<BitmapImage>
{
    // Cover: the tile crops the picture to fill it, so the decode covers the box rather than fitting inside it.
    private readonly record struct Box(int Width, int Height, bool Cover = false);
    private static readonly Box Full = new(840, 640);
    private readonly record struct Key(string? Id, string? Source, string? Availability, double? Width, double? Height, Box Box);
    private sealed class Flight
    {
        public readonly CancellationTokenSource Cancellation = new();
        public Task<BitmapImage> Task = null!;
        public int Users;
    }
    private static readonly ConditionalWeakTable<IMediaReader, AttachmentPreviews> caches = new();
    private static readonly SemaphoreSlim reads = new(4);
    internal static AttachmentPreviews For(IMediaReader reader) => caches.GetValue(reader, static media => new(media));
    // Decoded pixels kept for tiles to draw again without a read, a decode or a fade. 48 entries and 24 MiB would hold
    // about eleven full-size previews (840 x 640 x 4 bytes each), fewer than the rows a conversation keeps realised
    // above and below the screen, so scrolling back would decode again pictures that had just been drawn: a grey box, a
    // ring at 300 ms and a 220 ms fade. Bounded by bytes first, which is what the memory line reports
    // (decoded_previews=); the entry count only stops a run of tiny stickers from crowding out the photos.
    private const long DecodedBytes = 64L * 1024 * 1024;
    private const int DecodedEntries = 160;
    private DecodedImageCache<Key, BitmapImage> images = new(DecodedBytes, DecodedEntries);
    // For the memory line: every reader's decoded previews together (plain counter reads, off the interface thread).
    internal static (int Count, long Bytes) Held()
    {
        int count = 0; long bytes = 0;
        foreach (var pair in caches) { count += pair.Value.images.Count; bytes += pair.Value.images.Bytes; }
        return (count, bytes);
    }
    private readonly Dictionary<Key, Flight> loading = [];
    private Func<CancellationToken, Task<ProfileEpoch>>? profileSource;
    private ProfileEpoch? profile;
    private int generation;
    private long checkedAt;
    internal void Scope(Func<CancellationToken, Task<ProfileEpoch>> source) => profileSource = source;
    // Which account's pictures the cache holds; it changes when the cache is emptied for another one.
    public int Generation => generation;
    // Whether the account was confirmed a moment ago, so a decoded picture can be drawn in the frame its tile appears in
    // and the account checked again just after (MediaTile.Shown). Every load checks it, so while pictures are being drawn
    // it is never more than a few seconds old.
    public bool ScopeRecentlyChecked => profileSource is null ||
        checkedAt != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(checkedAt) < TimeSpan.FromSeconds(10);
    public async Task CheckScopeAsync(CancellationToken token)
    {
        if (profileSource is null) return; // Synthetic readers have no accounts.
        var current = await profileSource(token);
        checkedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        // An epoch that ended before its read got here (a later read changed the profile again, even back to this one) is no account to draw for: the cache is
        // emptied as for a change, so no picture of it stays drawn, a load checking under it fails, and the next check takes the epoch there is now.
        var ended = !current.IsCurrent;
        if (!ended && current == profile) return;
        // A later check got here first and the cache already holds the epoch there is now: only the load checking under the ended one fails.
        if (ended && profile is { IsCurrent: true }) throw new OperationCanceledException("Media account changed.");
        profile = ended ? null : current; generation++;
        images = new(DecodedBytes, DecodedEntries);
        foreach (var flight in loading.Values) flight.Cancellation.Cancel();
        loading.Clear();
        if (ended) throw new OperationCanceledException("Media account changed.");
    }
    private static Key Identity(MessageAttachment a, Box box) => new(a.Id, a.SourceUrl, a.Availability, a.Width, a.Height, box);
    private static bool Identified(MessageAttachment attachment) => attachment.Id is not null || attachment.SourceUrl is not null;
    public bool TryGet(MessageAttachment attachment, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out BitmapImage bitmap) =>
        TryGet(attachment, Full, out bitmap);
    public void Put(MessageAttachment attachment, BitmapImage bitmap) => Put(attachment, Full, bitmap);
    public Task<BitmapImage> LoadAsync(MessageAttachment attachment, CancellationToken token) => LoadAsync(attachment, Full, token);

    // The pictures drawn in a tile of this size: decoded at twice it, or the full preview when that is no larger.
    internal IPictureSource<BitmapImage> Within(double width, double height, bool cover)
    {
        var box = new Box((int)Math.Ceiling(width * 2), (int)Math.Ceiling(height * 2), cover);
        return box.Width >= Full.Width || box.Height >= Full.Height ? this : new Sized(this, box);
    }
    private sealed class Sized(AttachmentPreviews cache, Box box) : IPictureSource<BitmapImage>
    {
        public bool TryGet(MessageAttachment attachment, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out BitmapImage picture) =>
            cache.TryGet(attachment, box, out picture);
        public void Put(MessageAttachment attachment, BitmapImage picture) => cache.Put(attachment, box, picture);
        public Task<BitmapImage> LoadAsync(MessageAttachment attachment, CancellationToken token) => cache.LoadAsync(attachment, box, token);
        public Task CheckScopeAsync(CancellationToken token) => cache.CheckScopeAsync(token);
        public bool ScopeRecentlyChecked => cache.ScopeRecentlyChecked;
        public int Generation => cache.Generation;
    }

    private bool TryGet(MessageAttachment attachment, Box box, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out BitmapImage bitmap)
    {
        if (!Identified(attachment)) { bitmap = null!; return false; }
        if (images.TryGet(Identity(attachment, box), out bitmap)) return true;
        // A full preview serves a tile only when it is as sharp as the tile's own decode: a wide photo's full preview can
        // have fewer pixels across than its tall gallery tile covers.
        return box != Full && images.TryGet(Identity(attachment, Full), out bitmap) &&
            PictureSizing.FullServes(bitmap.DecodePixelWidth, bitmap.DecodePixelHeight, box.Width, box.Height, box.Cover, Full.Width, Full.Height);
    }
    private void Put(MessageAttachment attachment, Box box, BitmapImage bitmap)
    {
        if (Identified(attachment)) images.Put(Identity(attachment, box), bitmap, bitmap.DecodePixelWidth, bitmap.DecodePixelHeight);
    }

    private async Task<BitmapImage> LoadAsync(MessageAttachment attachment, Box box, CancellationToken token)
    {
        await CheckScopeAsync(token);
        token.ThrowIfCancellationRequested();
        if (TryGet(attachment, box, out var cached)) return cached;
        if (!Identified(attachment)) return await DecodeAsync(attachment, box, generation, token);
        // A tile joins a full preview already on its way (warming, or the same photo drawn on its own) rather than reading it
        // twice, and keeps it when it is as sharp as its own decode would be (TryGet's rule); otherwise it decodes its own.
        if (box != Full && loading.ContainsKey(Identity(attachment, Full)))
        {
            await JoinAsync(attachment, Full, token);
            if (TryGet(attachment, box, out cached)) return cached;
        }
        return await JoinAsync(attachment, box, token);
    }

    // The decode of this picture for this box, started here or already on its way; a decode nobody waits for any more is cancelled.
    private async Task<BitmapImage> JoinAsync(MessageAttachment attachment, Box box, CancellationToken token)
    {
        var key = Identity(attachment, box);
        if (!loading.TryGetValue(key, out var flight))
        {
            flight = new();
            loading[key] = flight;
            flight.Task = DecodeAsync(attachment, key.Box, generation, flight.Cancellation.Token);
        }
        flight.Users++;
        try { return await flight.Task.WaitAsync(token); }
        finally
        {
            if (--flight.Users == 0)
            {
                if (loading.GetValueOrDefault(key) == flight) loading.Remove(key);
                if (!flight.Task.IsCompleted) flight.Cancellation.Cancel();
                // Observe a decode that finishes after its final control or background worker has gone away.
                _ = RetireAsync(flight);
            }
        }
    }
    private static async Task RetireAsync(Flight flight)
    {
        try { await flight.Task; } catch { }
        finally { flight.Cancellation.Dispose(); }
    }
    private async Task<BitmapImage> DecodeAsync(MessageAttachment attachment, Box box, int version, CancellationToken token)
    {
        await reads.WaitAsync(token);
        try
        {
            var bytes = await reader.ReadImageAsync(attachment, token, inline: true);
            token.ThrowIfCancellationRequested();
            // Read where they are: copying them into a stream of the system's own would hold each picture twice, a second
            // large-object array or buffer per photo opened.
            using var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 80_000_000)
                throw new InvalidOperationException("Image dimensions exceed the preview limit.");
            // BitmapImage turns a picture by its EXIF orientation before scaling it to DecodePixelWidth x DecodePixelHeight,
            // so both are the picture as shown. A phone stores a photo held upright sideways with a turn; sized by its
            // stored pixels it would be squeezed into a landscape strip.
            var (width, height) = (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
            var scale = PictureSizing.DecodeScale(width, height, box.Width, box.Height, box.Cover, Full.Width, Full.Height);
            BitmapImage? bitmap = null;
            if (Softens(attachment, decoder))
            {
                try { bitmap = await SoftenAsync(attachment, decoder); }
                catch (Exception ex) when (ex is not OperationCanceledException) { } // Drawn as it came.
            }
            if (bitmap is null)
            {
                bitmap = new BitmapImage
                {
                    DecodePixelWidth = Math.Max(1, (int)(width * scale)),
                    DecodePixelHeight = Math.Max(1, (int)(height * scale))
                };
                stream.Seek(0); await bitmap.SetSourceAsync(stream);
            }
            await CheckScopeAsync(token);
            token.ThrowIfCancellationRequested();
            if (version != generation) throw new OperationCanceledException("Media account changed.");
            Put(attachment, box, bitmap);
            return bitmap;
        }
        finally { reads.Release(); }
    }

    // What Google shows of a photo the phone has not finished fetching is a thumbnail a few dozen pixels across, so
    // heavily compressed that each 8-pixel block is close to one colour. Stretched over the photo's tile it drew a grid of
    // hard-edged squares. Softened, it reads as the photo coming into focus, and the full picture
    // fades in over it. Only while the full size is known to be on its way: a small picture someone sent stays sharp.
    private const int SoftenedSide = 64;
    private static bool Softens(MessageAttachment attachment, BitmapDecoder decoder) =>
        attachment.Availability is "preview" or "downloading" && Math.Max(decoder.PixelWidth, decoder.PixelHeight) <= 160;

    private static async Task<BitmapImage> SoftenAsync(MessageAttachment attachment, BitmapDecoder decoder)
    {
        var (w, h, pixels) = await SoftenedPixelsAsync(decoder);
        // Three box passes approximate a Gaussian; a radius of about one source block hides the block edges.
        BoxBlur(pixels, w, h, Math.Max(2, SoftenedSide / 16), passes: 3);
        using var encoded = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)w, (uint)h, 96, 96, pixels);
        await encoder.FlushAsync();
        encoded.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = w, DecodePixelHeight = h };
        await bitmap.SetSourceAsync(encoded);
        MessageLink.App.Services.AppLog.Write($"media preview softened provider={MessageLink.Presentation.Services.ProviderMedia.DiagnosticFor(attachment.Id)} " +
            $"source={decoder.PixelWidth}x{decoder.PixelHeight}");
        return bitmap;
    }

    // The thumbnail at SoftenedSide on its longer side, as it is shown: Windows scales in its stored pixels, then turns
    // and mirrors it by its EXIF orientation, so the pixels come out in the shown shape (ignoring the orientation
    // would draw a mirrored thumbnail the wrong way round).
    internal static async Task<(int Width, int Height, byte[] Pixels)> SoftenedPixelsAsync(BitmapDecoder decoder)
    {
        var scale = (double)SoftenedSide / Math.Max(decoder.PixelWidth, decoder.PixelHeight);
        int w = (int)Math.Max(1, Math.Round(decoder.PixelWidth * scale)), h = (int)Math.Max(1, Math.Round(decoder.PixelHeight * scale));
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform { ScaledWidth = (uint)w, ScaledHeight = (uint)h, InterpolationMode = scale >= 1 ? BitmapInterpolationMode.Linear : BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        if (decoder.OrientedPixelWidth != decoder.PixelWidth) (w, h) = (h, w);
        var pixels = data.DetachPixelData();
        if (pixels.Length != w * h * 4) throw new InvalidOperationException("Unexpected preview pixel layout.");
        return (w, h, pixels);
    }

    private static void BoxBlur(byte[] pixels, int width, int height, int radius, int passes)
    {
        var scratch = new byte[pixels.Length];
        for (var pass = 0; pass < passes; pass++)
        {
            BoxPass(pixels, scratch, width, height, radius, horizontal: true);
            BoxPass(scratch, pixels, width, height, radius, horizontal: false);
        }
    }

    // One running-sum pass along rows or columns, with the edge pixels repeated beyond the picture.
    private static void BoxPass(byte[] source, byte[] target, int width, int height, int radius, bool horizontal)
    {
        int lines = horizontal ? height : width, length = horizontal ? width : height, span = radius * 2 + 1;
        int Index(int line, int at) => (horizontal ? line * width + at : at * width + line) * 4;
        for (var line = 0; line < lines; line++)
            for (var channel = 0; channel < 4; channel++)
            {
                var sum = 0;
                for (var at = -radius; at <= radius; at++) sum += source[Index(line, Math.Clamp(at, 0, length - 1)) + channel];
                for (var at = 0; at < length; at++)
                {
                    target[Index(line, at) + channel] = (byte)(sum / span);
                    sum += source[Index(line, Math.Min(at + radius + 1, length - 1)) + channel] - source[Index(line, Math.Max(at - radius, 0)) + channel];
                }
            }
    }
}
