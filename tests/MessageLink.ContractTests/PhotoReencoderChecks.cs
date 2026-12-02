using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Services;
using MessageLink.Server.Linux;
using SkiaSharp;

// The Linux server's Google Voice photo re-encoder, held to what the Windows one guarantees: upright by the EXIF
// orientation, sRGB, nothing of the original's metadata in the JPEG it writes (the location above all), never scaled
// up, measured from the header before any pixel is decoded, and an unreadable file refused with an exception
// GoogleVoicePhotos does not show as a refusal. Every image is made here.
internal static class PhotoReencoderChecks
{
    internal static readonly IPhotoReencoder Reencoder = new SkiaPhotoReencoder();
    internal const string Marker = "synthetic-location-marker";

    public static async Task RunAsync()
    {
        await OrientationAsync();
        await MetadataAsync();
        await AlphaAndColourAsync();
        await GifAsync();
        await SizesAsync();
        await FailuresAsync();
        await PrepareAsync();
    }

    // Red at the stored top-left, blue at the stored top-right, the rest grey; each EXIF orientation must put them
    // where a viewer shows them.
    private static async Task OrientationAsync()
    {
        var stored = Jpeg(60, 40, (x, y) => x < 20 && y < 20 ? SKColors.Red : x >= 40 && y < 20 ? SKColors.Blue : SKColors.Gray);
        string[] corners = ["", "TL TR", "TR TL", "BR BL", "BL BR", "TL BL", "TR BR", "BR TR", "BL TL"];
        for (var orientation = 1; orientation <= 8; orientation++)
        {
            var tagged = WithExif(stored, (ushort)orientation);
            using (var codec = SKCodec.Create(new MemoryStream(tagged))) Check(codec?.EncodedOrigin == (SKEncodedOrigin)orientation, $"orientation {orientation} was not written");
            using var photo = await Reencoder.DecodeAsync(tagged, 64_000_000, CancellationToken.None) ?? throw new Exception("decoded nothing");
            var turned = orientation >= 5;
            Check(photo.Width == (turned ? 40 : 60) && photo.Height == (turned ? 60 : 40), $"orientation {orientation}: {photo.Width}x{photo.Height}");
            using var upright = Decode(await photo.EncodeJpegAsync(10_000, 0.85f));
            Check(upright.Width == photo.Width && upright.Height == photo.Height);
            var expected = corners[orientation].Split(' ');
            Check(Near(Corner(upright, expected[0]), SKColors.Red) && Near(Corner(upright, expected[1]), SKColors.Blue), $"orientation {orientation} is not upright");
            Check(new[] { "TL", "TR", "BL", "BR" }.Except(expected).All(corner => Near(Corner(upright, corner), SKColors.Gray)), $"orientation {orientation} moved the grey");
        }
        Console.WriteLine("PASS Photo re-encoder applies each of the eight EXIF orientations, turning the size with it");
    }

    // A photo carrying EXIF with GPS, XMP and a comment comes out as a JPEG with none of them: only JFIF, tables and
    // frame segments before the scan.
    private static async Task MetadataAsync()
    {
        var source = WithSegment(WithSegment(WithExif(Jpeg(64, 48, (x, y) => new SKColor((byte)(x * 4), (byte)(y * 5), 90)), 6, gps: true),
            0xE1, [.. Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0"), .. Encoding.ASCII.GetBytes($"<x:xmpmeta>{Marker}</x:xmpmeta>")]),
            0xFE, Encoding.ASCII.GetBytes(Marker));
        Check(Contains(source, "GPS-" + Marker) && Contains(source, "<x:xmpmeta>"), "the source lacks its metadata");
        using var photo = await Reencoder.DecodeAsync(source, 64_000_000, CancellationToken.None) ?? throw new Exception("decoded nothing");
        foreach (var edge in new[] { 64, 32 })
        {
            var jpeg = await photo.EncodeJpegAsync(edge, 0.85f);
            Check(jpeg[0] == 0xFF && jpeg[1] == 0xD8 && jpeg[^2] == 0xFF && jpeg[^1] == 0xD9, "not a JPEG");
            var segments = Segments(jpeg);
            Check(segments.All(marker => marker is 0xE0 or 0xDB or 0xC4 or 0xDD || marker is >= 0xC0 and <= 0xC2), "segments: " + string.Join(",", segments.Select(marker => marker.ToString("X2"))));
            Check(!Contains(jpeg, Marker) && !Contains(jpeg, "Exif") && !Contains(jpeg, "xmpmeta") && !Contains(jpeg, "ICC_PROFILE"), "metadata leaked");
            using var codec = SKCodec.Create(new MemoryStream(jpeg));
            Check(codec!.EncodedOrigin == SKEncodedOrigin.TopLeft && codec.Info.Width == edge * 3 / 4 && codec.Info.Height == edge);
        }
        Console.WriteLine("PASS Photo re-encoder writes no EXIF, GPS, XMP, comment or ICC profile, and the orientation it applied is not applied twice");
    }

    // A JPEG has no alpha: transparent pixels become white, even where an editor left a colour under them, and a colour
    // profile is converted to sRGB.
    private static async Task AlphaAndColourAsync()
    {
        var png = Png(40, 20, (x, y) => x < 20 ? (0, 160, 0, 255) : y < 10 ? (255, 0, 0, 0) : (0, 0, 255, 128), Marker);
        Check(Contains(png, Marker));
        using (var photo = await Reencoder.DecodeAsync(png, 64_000_000, CancellationToken.None) ?? throw new Exception("decoded nothing"))
        {
            var jpeg = await photo.EncodeJpegAsync(40, 0.85f);
            Check(!Contains(jpeg, Marker));
            using var bitmap = Decode(jpeg);
            Check(Near(bitmap.GetPixel(5, 5), new SKColor(0, 160, 0)), "the opaque half changed");
            Check(Near(bitmap.GetPixel(32, 4), SKColors.White), "a transparent pixel's hidden colour showed: " + bitmap.GetPixel(32, 4));
            Check(Near(bitmap.GetPixel(32, 16), new SKColor(127, 127, 255)), "half-transparent blue is not blended on white: " + bitmap.GetPixel(32, 16));
        }

        // Display P3 encoded with its profile: what comes out is the colour converted to sRGB, not the raw numbers.
        var p3 = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        var raw = new SKColor(40, 170, 60);
        using var source = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Rgba8888, SKAlphaType.Opaque, p3));
        // The numbers written as they are, in P3 (Erase might convert them from sRGB first).
        var p3Pixels = Enumerable.Repeat(new byte[] { raw.Red, raw.Green, raw.Blue, 255 }, 16 * 16).SelectMany(pixel => pixel).ToArray();
        Marshal.Copy(p3Pixels, 0, source.GetPixels(), p3Pixels.Length);
        var profiled = SKImage.FromBitmap(source).Encode(SKEncodedImageFormat.Jpeg, 100).ToArray();
        Check(Contains(profiled, "ICC_PROFILE"), "the source carries no profile");
        using var srgb = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Rgba8888, SKAlphaType.Opaque, SKColorSpace.CreateSrgb()));
        using (var canvas = new SKCanvas(srgb)) canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        var expected = srgb.GetPixel(8, 8);
        Check(Math.Abs(expected.Green - raw.Green) + Math.Abs(expected.Red - raw.Red) >= 20, "the test colour is not one P3 and sRGB disagree on");
        using (var photo = await Reencoder.DecodeAsync(profiled, 64_000_000, CancellationToken.None) ?? throw new Exception("decoded nothing"))
        {
            var jpeg = await photo.EncodeJpegAsync(16, 0.95f);
            Check(!Contains(jpeg, "ICC_PROFILE"), "a profile was written");
            using var bitmap = Decode(jpeg);
            Check(Near(bitmap.GetPixel(8, 8), expected, 8), $"not converted to sRGB: {bitmap.GetPixel(8, 8)} for {expected}");
        }
        Console.WriteLine("PASS Photo re-encoder puts transparency on white (hiding colour left under erased pixels) and converts a colour profile to sRGB");
    }

    // An animated GIF becomes its first frame, as Windows' decoder gives it. (GoogleVoicePhotos refuses one over the
    // limit before this.)
    private static async Task GifAsync()
    {
        var gif = AnimatedGif(24, 16, [0, 1]);
        using (var codec = SKCodec.Create(new MemoryStream(gif))) Check(codec?.FrameCount == 2, "the GIF is not animated");
        using var photo = await Reencoder.DecodeAsync(gif, 64_000_000, CancellationToken.None) ?? throw new Exception("decoded nothing");
        Check(photo.Width == 24 && photo.Height == 16);
        using var bitmap = Decode(await photo.EncodeJpegAsync(24, 0.85f));
        Check(Near(bitmap.GetPixel(12, 8), SKColors.Red), "not the first frame: " + bitmap.GetPixel(12, 8));
        Console.WriteLine("PASS Photo re-encoder turns an animated GIF into a JPEG of its first frame");
    }

    private static async Task SizesAsync()
    {
        var jpeg = Jpeg(60, 40, (x, y) => new SKColor((byte)(x * 4), (byte)(y * 6), (byte)((x * y) % 256)));
        Check(await Reencoder.DecodeAsync(jpeg, 2399, CancellationToken.None) is null, "over the pixel limit was decoded");
        using (var photo = await Reencoder.DecodeAsync(jpeg, 2400, CancellationToken.None) ?? throw new Exception("at the pixel limit was refused"))
        {
            foreach (var (edge, width, height) in new[] { (60, 60, 40), (500, 60, 40), (45, 45, 30), (31, 31, 21), (1, 1, 1) })
            {
                using var codec = SKCodec.Create(new MemoryStream(await photo.EncodeJpegAsync(edge, 0.85f)));
                Check(codec!.Info.Width == width && codec.Info.Height == height, $"long edge {edge}: {codec.Info.Width}x{codec.Info.Height}");
            }
            var small = await photo.EncodeJpegAsync(60, 0.3f);
            var large = await photo.EncodeJpegAsync(60, 1f);
            Check(small.Length < large.Length, "quality is ignored");
        }
        // Only the header is read: a PNG claiming 30000 x 30000 with one pixel of data behind it is too large, not
        // unreadable (decoding it would fail).
        var claimed = Png(1, 1, (_, _) => (0, 0, 0, 255));
        BinaryPrimitives.WriteInt32BigEndian(claimed.AsSpan(16), 30_000);
        BinaryPrimitives.WriteInt32BigEndian(claimed.AsSpan(20), 30_000);
        BinaryPrimitives.WriteUInt32BigEndian(claimed.AsSpan(29), Crc(claimed.AsSpan(12, 17)));
        Check(await Reencoder.DecodeAsync(claimed, 64_000_000, CancellationToken.None) is null, "a header-only giant was not refused as too large");
        Console.WriteLine("PASS Photo re-encoder refuses over the pixel limit from the header alone, scales the long edge down with rounding, never up, and follows the quality");
    }

    private static async Task FailuresAsync()
    {
        var jpeg = Jpeg(600, 400, (x, y) => y < 200 ? SKColors.Red : new SKColor((byte)(x % 256), (byte)(y % 256), 128));
        var random = new byte[4096];
        new Random(7).NextBytes(random);
        // A header that breaks its own checksum, which libpng refuses for a critical chunk.
        var badPng = Png(8, 8, (_, _) => (1, 2, 3, 255));
        badPng[17] ^= 0x55;
        // TIFF and HEIC are read on Windows but not by Skia; they fail to prepare rather than send.
        byte[] tiff = [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] heic = [0, 0, 0, 24, .. "ftypheic"u8, 0, 0, 0, 0, .. "mif1heic"u8];
        foreach (var (name, bytes) in new[] { ("empty", Array.Empty<byte>()), ("random", random), ("JPEG start-of-image only", jpeg[..2]),
            ("corrupt PNG header", badPng), ("TIFF", tiff), ("HEIC", heic) })
        {
            Exception? thrown = null;
            try { using var _ = await Reencoder.DecodeAsync(bytes, 64_000_000, CancellationToken.None); }
            catch (Exception failure) { thrown = failure; }
            // Not InvalidOperationException: GoogleVoicePhotos would show its message to the person as the refusal.
            Check(thrown is InvalidDataException, $"{name}: {thrown?.GetType().Name ?? "no failure"}");
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await Reencoder.DecodeAsync(jpeg, 64_000_000, cancelled.Token); Check(false, "a cancelled decode ran"); }
        catch (OperationCanceledException) { }
        // A file that ends early is kept with what it has, as Windows keeps it: one without its end marker (as some
        // cameras write them), and one cut in half, whose top rows are still there.
        foreach (var cut in new[] { jpeg[..^2], jpeg[..(jpeg.Length / 2)] })
        {
            using var photo = await Reencoder.DecodeAsync(cut, 64_000_000, CancellationToken.None);
            Check(photo is { Width: 600, Height: 400 }, $"a JPEG of {cut.Length} of {jpeg.Length} bytes was refused");
            using var bitmap = Decode(await photo!.EncodeJpegAsync(600, 0.85f));
            Check(Near(bitmap.GetPixel(300, 20), SKColors.Red), "a cut JPEG lost its top");
        }
        Console.WriteLine("PASS Photo re-encoder fails cleanly on empty, random, header-only, corrupt, TIFF and HEIC input and on cancellation, and keeps a JPEG that ends early as Windows does");
    }

    // The whole of Google Voice's preparation on this re-encoder: a 2400 x 1600 photo of noise, far over 2 MB, comes
    // out a JPEG under the limit with its shape kept, and an unreadable one over the limit is the generic failure.
    private static async Task PrepareAsync()
    {
        var random = new Random(4);
        var noise = WithExif(Jpeg(2400, 1600, (_, _) => new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)), 100), 1, gps: true);
        Check(noise.Length > GoogleVoicePhotos.Limit, "the noise photo is under the limit");
        var (bytes, mime) = await GoogleVoicePhotos.PrepareAsync(Attachment("noise.jpg", "image/jpeg", noise), Reencoder, CancellationToken.None);
        using (var codec = SKCodec.Create(new MemoryStream(bytes)))
        {
            Check(mime == "image/jpeg" && bytes.Length <= GoogleVoicePhotos.Limit && codec is not null, "not a JPEG under the limit");
            var (width, height) = (codec!.Info.Width, codec.Info.Height);
            Check(new[] { 2400, 2048, 1600, 1280, 1024, 800 }.Contains(width) && Math.Abs(height - width * 2 / 3.0) <= 1, $"{width}x{height}");
            Check(!Segments(bytes).Contains((byte)0xE1) && !Contains(bytes, Marker), "the location went with it");
        }
        var corrupt = new byte[3 * 1024 * 1024];
        new Random(5).NextBytes(corrupt);
        Exception? thrown = null;
        try { await GoogleVoicePhotos.PrepareAsync(Attachment("broken.jpg", "image/jpeg", corrupt), Reencoder, CancellationToken.None); }
        catch (Exception failure) { thrown = failure; }
        Check(thrown is InvalidDataException, "a corrupt photo: " + thrown?.GetType().Name);
        Console.WriteLine("PASS Google Voice's photo preparation on the Linux re-encoder brings a 2400 x 1600 photo under 2 MB with its shape and without its location, and fails an unreadable one generically");
    }

    internal static AttachmentFile Attachment(string name, string mime, byte[] bytes) =>
        new(name, mime, bytes.Length, _ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false)));

    // ---- Images made here
    // ----------------------------------------------------------------------------------------------

    internal static byte[] Jpeg(int width, int height, Func<int, int, SKColor> pixel, int quality = 95)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var colour = pixel(x, y);
                var at = (y * width + x) * 4;
                (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = (colour.Red, colour.Green, colour.Blue, 255);
            }
        Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Jpeg, quality).ToArray();
    }

    // A big-endian EXIF block: IFD0 with the orientation and, when asked, a GPS IFD (latitude and a processing method
    // holding the marker).
    internal static byte[] WithExif(byte[] jpeg, ushort orientation, bool gps = false) => WithSegment(jpeg, 0xE1, [.. "Exif\0\0"u8, .. ExifTiff(orientation, gps)]);

    // The same block as it sits in a PNG eXIf chunk or a WebP EXIF chunk: the TIFF structure without the "Exif" header.
    internal static byte[] ExifTiff(ushort orientation, bool gps = false)
    {
        var tiff = new byte[gps ? 160 : 38];
        "MM\0*"u8.CopyTo(tiff);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(8), (ushort)(gps ? 2 : 1));
        Entry(tiff, 10, 0x0112, 3, 1, (uint)orientation << 16);
        if (gps)
        {
            Entry(tiff, 22, 0x8825, 4, 1, 38);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(38), 3);
            Entry(tiff, 40, 0x0001, 2, 2, (uint)'N' << 24);
            Entry(tiff, 52, 0x0002, 5, 3, 80);
            var method = Encoding.ASCII.GetBytes("ASCII\0\0\0GPS-" + Marker);
            Entry(tiff, 64, 0x001B, 7, (uint)method.Length, 104);
            foreach (var (index, value) in new[] { (0, 48u), (1, 1u), (2, 51u), (3, 1u), (4, 2999u), (5, 100u) })
                BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(80 + index * 4), value);
            method.CopyTo(tiff, 104);
        }
        return tiff;

        static void Entry(byte[] tiff, int at, ushort tag, ushort type, uint count, uint value)
        {
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(at), tag);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(at + 2), type);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(at + 4), count);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(at + 8), value);
        }
    }

    // A segment inserted straight after the start-of-image marker.
    internal static byte[] WithSegment(byte[] jpeg, byte marker, byte[] body)
    {
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)(body.Length + 2)));
        return [.. jpeg[..2], 0xFF, marker, .. length, .. body, .. jpeg[2..]];
    }

    // Straight (not premultiplied) RGBA, so a transparent pixel can carry a colour, with a tEXt comment.
    internal static byte[] Png(int width, int height, Func<int, int, (int R, int G, int B, int A)> pixel, string? comment = null)
    {
        var raw = new MemoryStream();
        for (var y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (var x = 0; x < width; x++) { var (r, g, b, a) = pixel(x, y); raw.Write([(byte)r, (byte)g, (byte)b, (byte)a]); }
        }
        var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(raw.ToArray());
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 6);
        var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        Chunk(png, "IHDR", header);
        if (comment is not null) Chunk(png, "tEXt", [.. "Comment\0"u8, .. Encoding.ASCII.GetBytes(comment)]);
        Chunk(png, "IDAT", compressed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();

        static void Chunk(Stream stream, string type, byte[] data)
        {
            var typed = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            var number = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            stream.Write(number);
            stream.Write(typed);
            BinaryPrimitives.WriteUInt32BigEndian(number, Crc(typed));
            stream.Write(number);
        }
    }

    internal static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    // An animated GIF of solid frames: palette index 0 red, 1 blue. Each LZW code is one byte (minimum code size 7) and
    // a clear code comes before the table could grow to nine bits, so no compressor is needed.
    internal static byte[] AnimatedGif(int width, int height, byte[] frames)
    {
        var gif = new MemoryStream();
        gif.Write("GIF89a"u8);
        Short(gif, width); Short(gif, height);
        gif.Write([0xF6, 0, 0]);
        var palette = new byte[128 * 3];
        (palette[0], palette[5]) = (255, 255);
        gif.Write(palette);
        gif.Write([0x21, 0xFF, 11, .. "NETSCAPE2.0"u8, 3, 1, 0, 0, 0]);
        foreach (var index in frames)
        {
            gif.Write([0x21, 0xF9, 4, 0, 10, 0, 0, 0]);
            gif.WriteByte(0x2C);
            Short(gif, 0); Short(gif, 0); Short(gif, width); Short(gif, height);
            gif.Write([0, 7]);
            var codes = new List<byte>();
            for (var count = 0; count < width * height; count++)
            {
                if (count % 100 == 0) codes.Add(128);
                codes.Add(index);
            }
            codes.Add(129);
            foreach (var block in codes.Chunk(255)) { gif.WriteByte((byte)block.Length); gif.Write(block); }
            gif.WriteByte(0);
        }
        gif.WriteByte(0x3B);
        return gif.ToArray();

        static void Short(Stream stream, int value) { stream.WriteByte((byte)value); stream.WriteByte((byte)(value >> 8)); }
    }

    // ---- Reading what came out
    // -----------------------------------------------------------------------------------------

    internal static SKBitmap Decode(byte[] jpeg) => SKBitmap.Decode(jpeg) ?? throw new Exception("output does not decode");

    // The markers of every segment before the scan.
    internal static List<byte> Segments(byte[] jpeg)
    {
        var markers = new List<byte>();
        for (var at = 2; at + 4 <= jpeg.Length && jpeg[at] == 0xFF && jpeg[at + 1] != 0xDA; at += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 2)))
            markers.Add(jpeg[at + 1]);
        return markers;
    }

    internal static SKColor Corner(SKBitmap bitmap, string corner) => bitmap.GetPixel(corner[1] == 'L' ? 5 : bitmap.Width - 6, corner[0] == 'T' ? 5 : bitmap.Height - 6);

    internal static bool Near(SKColor actual, SKColor expected, int tolerance = 40) =>
        Math.Abs(actual.Red - expected.Red) <= tolerance && Math.Abs(actual.Green - expected.Green) <= tolerance && Math.Abs(actual.Blue - expected.Blue) <= tolerance;

    internal static bool Contains(byte[] bytes, string text) => bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text)) >= 0;

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at PhotoReencoderChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
