using System.IO.Compression;

namespace MessageLink.SampleServer;

/// <summary>
/// The sample's pictures: its people's faces (<see cref="Face"/>), and the photographs in its conversations, soft two-colour
/// gradients drawn as PNGs so a picture has real bytes to send down. Each <see cref="Art"/> number is one pair of colours, as the
/// phone's own sample draws them.
/// </summary>
internal static class SamplePictures
{
    // The sample people's faces and the photos they send: the phone's own (android/app/src/main/resources/sample-faces and
    // sample-photos, Unsplash License), embedded under those folders' names, so the two samples show the same. A person without a face
    // is drawn with initials.
    private static readonly System.Reflection.Assembly Here = typeof(SamplePictures).Assembly;

    /// <summary>The face of the sample person <paramref name="key"/>, or null for someone without one.</summary>
    public static byte[]? Face(string key) => Read("sample-faces/" + key + ".jpg");

    /// <summary>The photo <paramref name="name"/> sent in a sample conversation, or null.</summary>
    public static byte[]? Photo(string name) => Read("sample-photos/" + name + ".jpg");

    private static byte[]? Read(string resource)
    {
        using var stream = Here.GetManifestResourceStream(resource);
        if (stream is null) return null;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Whether the sample person <paramref name="key"/> has a face.</summary>
    public static bool HasFace(string key) => Here.GetManifestResourceInfo("sample-faces/" + key + ".jpg") is not null;

    // The phone's sample art (android SampleInbox, ui/conversation/Bubbles.kt): a few warm and cool pairs.
    private static readonly (uint From, uint To)[] Art =
    [
        (0xFF8EC5FC, 0xFFE0C3FC),
        (0xFF9BE15D, 0xFF00C9A7),
        (0xFFFAD961, 0xFFF76B1C),
        (0xFF4FACFE, 0xFF00F2FE),
        (0xFFF093FB, 0xFFF5576C),
        (0xFF43E97B, 0xFF38F9D7),
    ];

    /// <summary>A PNG of <paramref name="width"/> by <paramref name="height"/> in art <paramref name="art"/>'s colours, top left to bottom right.</summary>
    public static byte[] Png(int art, int width, int height)
    {
        var (from, to) = Art[((art % Art.Length) + Art.Length) % Art.Length];
        var raw = new byte[(width * 3 + 1) * height];
        var span = (double)Math.Max(1, width + height - 2);
        for (var y = 0; y < height; y++)
        {
            var row = y * (width * 3 + 1);
            raw[row] = 0;
            for (var x = 0; x < width; x++)
            {
                var t = (x + y) / span;
                raw[row + 1 + x * 3] = Mix(from >> 16, to >> 16, t);
                raw[row + 2 + x * 3] = Mix(from >> 8, to >> 8, t);
                raw[row + 3 + x * 3] = Mix(from, to, t);
            }
        }
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        WriteBigEndian(header, 0, (uint)width);
        WriteBigEndian(header, 4, (uint)height);
        header[8] = 8; // bit depth
        header[9] = 2; // truecolour
        Chunk(png, "IHDR", header);
        using (var packed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(raw);
            Chunk(png, "IDAT", packed.ToArray());
        }
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static byte Mix(uint from, uint to, double t) => (byte)Math.Round((from & 0xFF) + (((int)(to & 0xFF) - (int)(from & 0xFF)) * t));

    private static void Chunk(Stream png, string type, byte[] data)
    {
        var length = new byte[4];
        WriteBigEndian(length, 0, (uint)data.Length);
        png.Write(length);
        var typed = new byte[4 + data.Length];
        System.Text.Encoding.ASCII.GetBytes(type, typed);
        data.CopyTo(typed, 4);
        png.Write(typed);
        var crc = new byte[4];
        WriteBigEndian(crc, 0, Crc32(typed));
        png.Write(crc);
    }

    // PNG's CRC-32 (ISO 3309), here rather than a package for one checksum.
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(byte[] data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset), value);
}
