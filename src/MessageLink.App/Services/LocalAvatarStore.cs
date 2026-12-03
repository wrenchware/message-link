using MessageLink.Presentation.Services;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

// Custom photos are local preferences, encrypted with the rest of the user's private state. The rows and the events are LocalAvatarRows' (no Windows API in
// them, so the harness checks them); this adds the one thing that needs one, reading a chosen file as the 256 px picture kept.
public sealed class LocalAvatarStore(PrivateState state)
{
    private readonly LocalAvatarRows rows = new(state);
    public event EventHandler<string>? Changed { add => rows.Changed += value; remove => rows.Changed -= value; }
    public Task<byte[]?> ReadAsync(string? overrideId, string? legacyChatId = null) => rows.ReadAsync(overrideId, legacyChatId);
    public Task<(int Chosen, int Legacy)> ForgetAsync(string profile, IReadOnlyCollection<string> chatIds) => rows.ForgetAsync(profile, chatIds);
    public async Task SetAsync(ProfileEpoch at, string overrideId, string legacyChatId, string? path)
    {
        byte[]? bytes = null;
        if (path is not null)
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var source = await file.OpenReadAsync();
            bytes = await PictureAsync(source);
        }
        await rows.StoreAsync(at, overrideId, legacyChatId, bytes);
    }

    // A picture another conversation shows, kept as a chosen file is: a merged conversation's photo picked from its own
    // conversations' (MainWindow.MergedPhoto). A copy, so it stays as it is when that conversation's picture changes.
    public async Task SetCopyAsync(ProfileEpoch at, string overrideId, string legacyChatId, byte[] picture)
    {
        using var source = new InMemoryRandomAccessStream();
        await source.WriteAsync(picture.AsBuffer());
        source.Seek(0);
        await rows.StoreAsync(at, overrideId, legacyChatId, await PictureAsync(source));
    }

    // The whole picture, upright, its longer side at most 256 px, as PNG.
    private static async Task<byte[]> PictureAsync(IRandomAccessStream source)
    {
        if (source.Size > 32 * 1024 * 1024) throw new InvalidOperationException("Choose a photo smaller than 32 MB.");
        var decoder = await BitmapDecoder.CreateAsync(source);
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 80_000_000)
            throw new InvalidOperationException("Choose a photo smaller than 80 megapixels.");
        var scale = Math.Min(1, 256.0 / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            // Fant, an area average: the default (linear) skips pixels on a large reduction and leaves a photo rough.
            new BitmapTransform { ScaledWidth = Math.Max(1u, (uint)(decoder.PixelWidth * scale)), ScaledHeight = Math.Max(1u, (uint)(decoder.PixelHeight * scale)),
                InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        using var encoded = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
        encoder.SetSoftwareBitmap(bitmap); await encoder.FlushAsync();
        var bytes = new byte[checked((int)encoded.Size)];
        using var reader = new DataReader(encoded.GetInputStreamAt(0));
        await reader.LoadAsync((uint)bytes.Length); reader.ReadBytes(bytes);
        return bytes;
    }
}
