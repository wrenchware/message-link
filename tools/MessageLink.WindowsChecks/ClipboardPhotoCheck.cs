using MessageLink.App.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

internal static class ClipboardPhotoCheck
{
    public static async Task<int> RunAsync()
    {
        // Synthetic pixels only. Never accesses or overwrites the Windows clipboard.
        foreach (var format in new[] { BitmapEncoder.PngEncoderId, BitmapEncoder.JpegEncoderId })
        {
            using var input = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(format, input);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, 2, 1, 96, 96, [0, 0, 255, 255, 0, 255, 0, 255]);
            await encoder.FlushAsync(); input.Seek(0);
            // A tiny image stays PNG; only images over 1 MB as PNG switch to JPEG.
            var (result, mimeType) = await ClipboardPhotoEncoder.EncodeAsync(input);
            if (mimeType != "image/png" || !result.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) throw new Exception("Not PNG");
            using var output = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(output.GetOutputStreamAt(0))) { writer.WriteBytes(result); await writer.StoreAsync(); }
            output.Seek(0); var decoder = await BitmapDecoder.CreateAsync(output);
            if (decoder.PixelWidth != 2 || decoder.PixelHeight != 1) throw new Exception("Dimensions changed");
            Console.WriteLine("PASS Synthetic image becomes actual PNG with correct dimensions");
        }
        return 0;
    }
}
