using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

public static class ClipboardPhotoEncoder
{
    // Small images (screenshots, graphics) stay lossless PNG. A pasted photo re-encoded as PNG runs to many megabytes
    // that the phone must download before it can send, so larger images go out as JPEG, at most 3,000 px long.
    private const int PngLimit = 1024 * 1024, EncodedLimit = 12 * 1024 * 1024, JpegLongEdge = 3000;

    public static async Task<(byte[] Bytes, string MimeType)> EncodeAsync(IRandomAccessStream source)
    {
        using var bitmap = await DecodeAsync(source);
        var png = await EncodeAsync(bitmap, jpeg: false);
        if (png.Length <= PngLimit) return (png, "image/png");
        using var opaque = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
        var jpeg = await EncodeAsync(opaque, jpeg: true);
        if (jpeg.Length < png.Length && jpeg.Length <= EncodedLimit) return (jpeg, "image/jpeg");
        if (png.Length > EncodedLimit) throw new InvalidOperationException("Clipboard photo exceeds 12 MB.");
        return (png, "image/png");
    }

    // Always PNG, whatever its size: a picture from the Share sheet is attached as the PNG it names (ShareSheet).
    public static async Task<byte[]> EncodePngAsync(IRandomAccessStream source)
    {
        using var bitmap = await DecodeAsync(source);
        return await EncodeAsync(bitmap, jpeg: false);
    }

    private static async Task<SoftwareBitmap> DecodeAsync(IRandomAccessStream source)
    {
        if (source.Size > 32 * 1024 * 1024) throw new InvalidOperationException("Clipboard source exceeds 32 MB.");
        var decoder = await BitmapDecoder.CreateAsync(source);
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 16_000_000)
            throw new InvalidOperationException("Clipboard photo exceeds 16 megapixels.");
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
    }

    private static async Task<byte[]> EncodeAsync(SoftwareBitmap bitmap, bool jpeg)
    {
        using var encoded = new InMemoryRandomAccessStream();
        var encoder = jpeg
            ? await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, encoded,
                [new KeyValuePair<string, BitmapTypedValue>("ImageQuality", new BitmapTypedValue(0.9f, PropertyType.Single))])
            : await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
        encoder.SetSoftwareBitmap(bitmap);
        var longEdge = Math.Max(bitmap.PixelWidth, bitmap.PixelHeight);
        if (jpeg && longEdge > JpegLongEdge)
        {
            var scale = (double)JpegLongEdge / longEdge;
            encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, Math.Round(bitmap.PixelWidth * scale));
            encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, Math.Round(bitmap.PixelHeight * scale));
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        await encoder.FlushAsync();
        var bytes = new byte[checked((int)encoded.Size)];
        using var reader = new DataReader(encoded.GetInputStreamAt(0));
        await reader.LoadAsync((uint)bytes.Length); reader.ReadBytes(bytes);
        return bytes;
    }
}
