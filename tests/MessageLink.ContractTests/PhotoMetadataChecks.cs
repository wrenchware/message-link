using System.Buffers.Binary;
using System.Text;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Services;
using SkiaSharp;
using static PhotoReencoderChecks;

// No Google Voice photo goes with its location. A small JPEG, PNG or GIF keeps its picture byte for byte and loses its
// metadata; a turned JPEG or PNG keeps an orientation block holding nothing else, so it still shows upright; WebP,
// TIFF, a file that is not what its type says and one this cannot read to the end go through the re-encoder, which
// writes none. Every image is made here.
internal static class PhotoMetadataChecks
{
    public static async Task RunAsync()
    {
        await JpegAsync();
        await PngAsync();
        await GifAsync();
        await ReencodedAsync();
        await ScansAsync();
        await TrailersAsync();
        await ProfilesAsync();
        await HiddenBytesAsync();
        await PaletteAsync();
        await OtherFormatsAsync();
        await BmpUnusedBytesAsync();
        Robustness();
    }

    // Hand-made JPEGs (one grey component, Huffman tables of a single one-bit code) for what Skia's encoder never
    // writes: a progressive JPEG with a table, a quantisation table and an XMP block between its scans, and restart
    // markers with fill bytes before them. Both keep their image data and pixels; only the XMP block and the fill bytes
    // go.
    private static async Task ScansAsync()
    {
        var progressive = Progressive(xmp: true);
        var reencoder = new Counting();
        var (bytes, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("progressive.jpg", "image/jpeg", progressive), reencoder, CancellationToken.None);
        Check(reencoder.Calls == 0 && bytes.AsSpan().SequenceEqual(Progressive(xmp: false)), "a progressive JPEG lost a table or kept its XMP");
        using (var decoded = Decode(bytes)) Check(SamePixels(bytes, progressive) && decoded.GetPixel(4, 4).Red > 128, "a progressive JPEG's pixels changed");

        var restarted = Restarted(fill: true);
        (bytes, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("restarted.jpg", "image/jpeg", restarted), reencoder, CancellationToken.None);
        Check(reencoder.Calls == 0, "fill bytes before a restart marker sent the photo to the re-encoder");
        Check(bytes.AsSpan().SequenceEqual(Restarted(fill: false)), "a restarted scan changed beyond its fill bytes");
        using (var decoded = Decode(bytes))
            Check(SamePixels(bytes, restarted) && decoded.GetPixel(2, 2) == decoded.GetPixel(13, 2), "the restart was not honoured");

        // A reserved marker, or a JPEG extension one, is not an ordinary photo; Adobe's block is cut to its 12 bytes.
        var stored = Jpeg(16, 16, (x, y) => new SKColor((byte)(x * 16), 90, (byte)(y * 16)));
        foreach (var marker in new byte[] { 0x02, 0xBF, 0xC8, 0xF0, 0xF7, 0xFD })
            Check(PhotoMetadata.Strip(WithSegment(stored, marker, [1, 2, 3]), "image/jpeg") is null, $"marker {marker:X2} was kept");
        var adobe = PhotoMetadata.Strip(WithSegment(stored, 0xEE, [.. "Adobe"u8, 0, 100, 0, 0, 0, 0, 1, .. Encoding.ASCII.GetBytes(Marker)]), "image/jpeg");
        Check(adobe is not null && !Contains(adobe.Bytes, Marker) && adobe.Bytes.AsSpan().IndexOf((byte[])[0xFF, 0xEE, 0, 14, .. "Adobe"u8, 0, 100, 0, 0, 0, 0, 1]) > 0,
            "Adobe's block was not cut to its 12 bytes");
        Console.WriteLine("PASS Google Voice keeps a progressive JPEG's tables between scans and a restarted scan without its fill bytes, losslessly, and refuses unknown markers");
    }

    // What phones put after the end marker: an MPF index with a second picture, and an Ultra HDR gain map (XMP naming
    // it, MPF, and the gain map JPEG with its own EXIF and GPS). None of it goes, and what is left is the picture as
    // Skia wrote it.
    private static async Task TrailersAsync()
    {
        var stored = Jpeg(32, 24, (x, y) => new SKColor((byte)(x * 8), (byte)(y * 10), 150));
        var mpf = WithSegment(stored, 0xE2, [.. "MPF\0"u8, .. "MM\0*"u8, 0, 0, 0, 8, .. Encoding.ASCII.GetBytes(Marker)]);
        var cases = new (string Name, byte[] Bytes)[]
        {
            ("MPF second picture", [.. mpf, .. WithExif(Jpeg(16, 12, (_, _) => SKColors.Blue), 1, gps: true)]),
            ("Ultra HDR gain map", [.. WithSegment(mpf, 0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. Encoding.ASCII.GetBytes($"<x:xmpmeta hdrgm:Version=\"1.0\">{Marker}</x:xmpmeta>")]),
                .. WithSegment(WithExif(Jpeg(16, 12, (_, _) => SKColors.Gray), 1, gps: true), 0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. "<x:xmpmeta hdrgm:Version=\"1.0\"/>"u8])]),
        };
        foreach (var (name, source) in cases)
        {
            var reencoder = new Counting();
            var (bytes, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("phone.jpg", "image/jpeg", source), reencoder, CancellationToken.None);
            Check(reencoder.Calls == 0 && bytes.AsSpan().SequenceEqual(stored), $"{name}: not the picture alone");
        }
        Console.WriteLine("PASS Google Voice sends a phone JPEG without its MPF second picture or Ultra HDR gain map, which carry their own location");
    }

    // A colour profile stays only when it is byte for byte a stock one. Kept (where Windows' own sRGB profile, a system
    // file and nobody's photo, is at hand): sRGB split across two APP2 segments, and sRGB under a PNG iCCP whose name
    // (free text) becomes "ICC Profile". Re-encoded: a profile that only looks stock (the right texts and tags), a
    // calibrated display's, a stock name with a calibration curve or a display's model, and the real sRGB profile with
    // private bytes hidden where no reader looks (after its last tag, and in its description's unused ScriptCode
    // bytes); a profile missing one of its parts; a calibrated profile in a PNG.
    private static async Task ProfilesAsync()
    {
        var stored = Jpeg(32, 24, (x, y) => new SKColor((byte)(x * 8), (byte)(y * 10), 120));
        var windows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "spool", "drivers", "color", "sRGB Color Space Profile.icm");
        var srgb = File.Exists(windows) ? File.ReadAllBytes(windows) : null;
        Check(!OperatingSystem.IsWindows() || srgb is not null && PhotoMetadata.IsStockProfile(srgb), "Windows' own sRGB profile is missing or not recognised as stock");
        var lookalike = Icc("sRGB IEC61966-2.1", "Copyright (c) 1998 Hewlett-Packard Company");
        var cases = new List<(string Name, byte[] Bytes)>
        {
            ("look-alike", WithIcc(stored, lookalike, 1)),
            ("calibrated", WithIcc(stored, Icc($"Jane's MacBook Pro {Marker}", "Copyright Apple Inc., 2017", v4: true, calibration: true), 1)),
            ("stock name with a calibration curve", WithIcc(stored, Icc("Display P3", "Copyright Apple Inc., 2017", v4: true, calibration: true), 1)),
            ("stock name with a display's model", WithIcc(stored, Icc("sRGB IEC61966-2.1", "Copyright (c) 1998 Hewlett-Packard Company", model: $"Jane's monitor {Marker}"), 1)),
        };
        if (srgb is not null)
        {
            var split = WithIcc(stored, srgb, 2);
            var (kept, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("srgb.jpg", "image/jpeg", WithExif(split, 1, gps: true)), new Counting(), CancellationToken.None);
            Check(kept.AsSpan().SequenceEqual(split) && SamePixels(kept, split), "a stock profile in two parts was not kept as it was");
            // After the last tag, with the profile's size grown to cover it: every tag still reads the same.
            byte[] appended = [.. srgb, .. Encoding.ASCII.GetBytes(Marker)];
            BinaryPrimitives.WriteInt32BigEndian(appended, appended.Length);
            // Inside the description tag, in the ScriptCode field's bytes past its count.
            var slack = srgb.ToArray();
            var description = slack.AsSpan().IndexOf("sRGB IEC61966-2.1\0\0\0\0\0\0\0\0\0\0\0\u0012sRGB IEC61966-2.1"u8);
            Check(description > 0, "the sRGB profile's description is not where it was");
            Encoding.ASCII.GetBytes("GPS").CopyTo(slack, description + 18 + 11 + 1 + 18);
            cases.Add(("bytes after the last tag", WithIcc(stored, appended, 1)));
            cases.Add(("bytes in a tag's slack", WithIcc(stored, slack, 1)));
            cases.Add(("missing part", Without(split, 2)));
        }
        foreach (var (name, source) in cases)
        {
            var reencoder = new Counting();
            var (bytes, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("profiled.jpg", "image/jpeg", source), reencoder, CancellationToken.None);
            Check(reencoder.Calls == 1 && !Contains(bytes, "ICC_PROFILE") && !Contains(bytes, Marker), $"{name}: not re-encoded without its profile");
        }

        var plain = Png(20, 10, (x, y) => (x * 12, y * 20, 70, 255));
        if (srgb is not null)
        {
            var (named, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("named.png", "image/png", Inserted(plain, ("iCCP", Iccp($"Jane's Display {Marker}", srgb)))), new Counting(), CancellationToken.None);
            var chunks = Normalised(named);
            Check(!Contains(named, Marker) && Chunks(named).All(chunk => chunk.CrcRight), "a named stock profile kept its name or broke its CRC");
            Check(chunks[1].Type == "iCCP" && chunks[1].Data.AsSpan().SequenceEqual([.. "ICC Profile\0\0"u8, .. srgb]) && SamePixels(named, plain), "the profile was not kept under a fixed name");
        }
        var counting = new Counting();
        var (bytes2, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("calibrated.png", "image/png", Inserted(plain, ("iCCP", Iccp("Display", lookalike)))), counting, CancellationToken.None);
        Check(counting.Calls == 1 && !Contains(bytes2, "ICC_PROFILE") && !Contains(bytes2, "iCCP"), "a PNG's look-alike profile was not re-encoded away");
        Console.WriteLine("PASS Google Voice keeps only a byte-identical stock colour profile (and renames a PNG's), and re-encodes a look-alike, calibrated, padded or incomplete one away");

        static byte[] Without(byte[] jpeg, byte sequence)
        {
            for (var at = 2; ;)
            {
                var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 2));
                if (jpeg[at + 1] == 0xE2 && jpeg[at + 4 + 12] == sequence) return [.. jpeg.AsSpan(0, at), .. jpeg.AsSpan(at + 2 + length)];
                at += 2 + length;
            }
        }
    }

    // Bytes no decoder reads: a PNG's IDAT with private bytes after its zlib
    // stream, and one whose stream inflates to more than its rows; an animated PNG's fdAT likewise; a GIF image with a
    // data sub-block after its end code; a JPEG table, frame or scan header longer than its contents; a BMP's row
    // padding. Each comes out without them and decoding the same, or is refused.
    private static async Task HiddenBytesAsync()
    {
        var plain = Png(10, 6, (x, y) => (x * 25, y * 40, 7, 255));
        var rows = Normalised(plain).Single(chunk => chunk.Type == "IDAT").Data;
        foreach (var (name, data) in new (string, byte[])[]
        {
            ("bytes after the zlib stream", [.. Compressed(rows), .. Encoding.ASCII.GetBytes(Marker)]),
            ("rows past the image", Compressed([.. rows, .. Encoding.ASCII.GetBytes(Marker)])),
        })
        {
            var source = Replaced(plain, "IDAT", data);
            Check(SamePixels(source, plain), $"{name}: the fixture does not decode as the PNG");
            var reencoder = new Counting();
            var (bytes, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("hidden.png", "image/png", source), reencoder, CancellationToken.None);
            var idat = Normalised(bytes).Single(chunk => chunk.Type == "IDAT").Data;
            Check(reencoder.Calls == 0 && !Contains(bytes, Marker) && idat.AsSpan().SequenceEqual(rows) && SamePixels(bytes, plain), $"{name}: kept, or the rows changed");
        }
        var animated = Apng(text: false);
        var fdat = Chunks(animated).Single(chunk => chunk.Type == "fdAT").Data;
        var (moving, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("moving.png", "image/png", Replaced(animated, "fdAT", [.. fdat, .. Encoding.ASCII.GetBytes(Marker)])), new Counting(), CancellationToken.None);
        Check(!Contains(moving, Marker) && SamePng(moving, animated), "an fdAT kept the bytes after its zlib stream");

        // A sub-block after the first image's end code, and a plain text block with the control block before it.
        var plainGif = AnimatedGif(8, 6, [0, 1]);
        var image = Array.IndexOf(plainGif, (byte)0x2C);
        var terminator = image + 10 + 1;
        while (plainGif[terminator] != 0) terminator += 1 + plainGif[terminator];
        var control = Array.LastIndexOf(plainGif, (byte)0x21, image);
        byte[] text = [0x21, 0xF9, 4, 0, 10, 0, 0, 0, 0x21, 0x01, 12, 0, 0, 0, 0, 8, 0, 6, 0, 8, 8, 1, 0, (byte)Marker.Length, .. Encoding.ASCII.GetBytes(Marker), 0];
        byte[] gif = [.. plainGif.AsSpan(0, control), .. text, .. plainGif.AsSpan(control, terminator - control), (byte)Marker.Length, .. Encoding.ASCII.GetBytes(Marker), .. plainGif.AsSpan(terminator)];
        using (var codec = SKCodec.Create(new MemoryStream(gif))) Check(codec?.FrameCount == 2, "the GIF fixture does not decode");
        var (cut, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("hidden.gif", "image/gif", gif), new Counting(), CancellationToken.None);
        Check(cut.AsSpan().SequenceEqual(plainGif), "a GIF kept data after its end code or a plain text block");

        // A table, frame or scan header carrying bytes past what it declares.
        var restarted = Restarted(fill: false);
        foreach (var marker in new byte[] { 0xDB, 0xC4, 0xC0, 0xDD, 0xDA })
            Check(PhotoMetadata.Strip(Padded(restarted, marker), "image/jpeg") is null, $"segment {marker:X2} longer than its contents was kept");

        // Three pixels a row leaves three bytes of padding, which carry part of the marker here.
        var padded = Bmp(width: 3, padding: (byte)'M');
        var (bmp, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("padded.bmp", "image/bmp", padded), new Counting(), CancellationToken.None);
        Check(bmp.AsSpan().SequenceEqual(Bmp(width: 3)) && SamePixels(bmp, padded), "a BMP kept its row padding");
        var rle = Bmp();
        BinaryPrimitives.WriteInt32LittleEndian(rle.AsSpan(30), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(rle.AsSpan(28), 8);
        Check(PhotoMetadata.Strip(rle, "image/bmp") is null, "a run-length BMP was sent as it is");
        Console.WriteLine("PASS Google Voice drops bytes no decoder reads: after a PNG's zlib stream or rows, after a GIF's end code, past a JPEG table, in a BMP's padding");

        static byte[] Padded(byte[] jpeg, byte marker)
        {
            for (var at = 2; ;)
            {
                var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 2));
                if (jpeg[at + 1] == marker)
                {
                    var grown = (ushort)(length + Marker.Length);
                    return [.. jpeg.AsSpan(0, at + 2), (byte)(grown >> 8), (byte)grown, .. jpeg.AsSpan(at + 4, length - 2), .. Encoding.ASCII.GetBytes(Marker), .. jpeg.AsSpan(at + 2 + length)];
                }
                at += 2 + length;
            }
        }
    }

    // A BMP palette entry is blue, green, red and a reserved byte no decoder draws: an 8-bit BMP
    // whose reserved bytes and unused entries spell out private text, and 4-bit and 1-bit ones using every entry with
    // text in the reserved bytes. Each comes out with every reserved byte and every unused entry zero, the used colours
    // as they were, and the same pixels. A 24-bit BMP's optional palette, which nothing draws, is zeroed whole.
    private static async Task PaletteAsync()
    {
        var text = $"Jane Doe, 12 Private Lane {Marker}";
        foreach (var (name, depth, width, height, colours, index, unused) in new (string, int, int, int, int, Func<int, int, int>, bool)[]
        {
            ("8-bit with unused entries", 8, 5, 3, 0, (x, y) => y * 5 + x, true),
            ("4-bit using every entry", 4, 4, 4, 0, (x, y) => y * 4 + x, false),
            ("1-bit using both entries", 1, 9, 2, 0, (x, y) => (x + y) % 2, false),
            ("8-bit with a short palette", 8, 3, 2, 6, (x, y) => y * 3 + x, false),
        })
        {
            var source = Paletted(depth, width, height, index, text, colours, unused ? text : null);
            var used = Enumerable.Range(0, height).SelectMany(y => Enumerable.Range(0, width).Select(x => index(x, y))).ToHashSet();
            var reencoder = new Counting();
            var (bytes, mime) = await GoogleVoicePhotos.PrepareAsync(Attachment("palette.bmp", "image/bmp", source), reencoder, CancellationToken.None);
            Check(reencoder.Calls == 0 && mime == "image/bmp" && SamePixels(bytes, source), $"{name}: re-encoded, or its pixels changed");
            Check(!Contains(bytes, "Jane") && !Contains(bytes, Marker), $"{name}: its text went with it");
            var entries = colours == 0 ? 1 << depth : colours;
            var before = source.AsSpan(54, entries * 4);
            var after = bytes.AsSpan(54, entries * 4);
            for (var entry = 0; entry < entries; entry++)
            {
                Check(after[entry * 4 + 3] == 0, $"{name}: entry {entry}'s reserved byte was kept");
                Check(used.Contains(entry) ? after.Slice(entry * 4, 3).SequenceEqual(before.Slice(entry * 4, 3)) : after.Slice(entry * 4, 3).SequenceEqual(new byte[3]),
                    $"{name}: entry {entry}'s colour changed, or an unused one kept its");
            }
        }
        var hinted = Bmp(gap: Encoding.ASCII.GetBytes("Jane Doe"));
        BinaryPrimitives.WriteInt32LittleEndian(hinted.AsSpan(46), 2);
        var (cleared, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("hinted.bmp", "image/bmp", hinted), new Counting(), CancellationToken.None);
        // Nothing draws a palette above 8 bits a pixel: it goes, and the count of its entries with it.
        Check(BinaryPrimitives.ReadUInt32LittleEndian(cleared.AsSpan(10)) == 54 && BinaryPrimitives.ReadInt32LittleEndian(cleared.AsSpan(46)) == 0 && !Contains(cleared, "Jane") && SamePixels(cleared, hinted),
            "a 24-bit BMP's palette hint was kept");
        Console.WriteLine("PASS Google Voice zeroes a BMP palette's reserved bytes and unused entries, at 8, 4 and 1 bits, and drops a 24-bit BMP's palette, with the same pixels");
    }

    // An animated PNG keeps its animation chunks; a BMP is rebuilt without what sits between its headers and pixels or
    // after them, and one whose V5 header links a profile by path is re-encoded; a GIF with a stray terminator between
    // blocks keeps its animation.
    private static async Task OtherFormatsAsync()
    {
        var reencoder = new Counting();
        var (bytes, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("moving.png", "image/png", Apng(text: true)), reencoder, CancellationToken.None);
        Check(reencoder.Calls == 0 && SamePng(bytes, Apng(text: false)), "an animated PNG lost its animation or kept its text");

        var bmp = Bmp(gap: Encoding.ASCII.GetBytes(Marker), trailer: Encoding.ASCII.GetBytes(Marker), reserved: true);
        (bytes, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("paint.bmp", "image/bmp", bmp), reencoder, CancellationToken.None);
        Check(reencoder.Calls == 0 && bytes.AsSpan().SequenceEqual(Bmp()) && SamePixels(bytes, bmp), "a BMP was not rebuilt to its headers and pixels");
        var linked = Bmp(gap: Encoding.ASCII.GetBytes($"C:\\Users\\Jane\\{Marker}.icm\0"), linkedProfile: true);
        (bytes, var mime) = await GoogleVoicePhotos.PrepareAsync(Attachment("linked.bmp", "image/bmp", linked), reencoder, CancellationToken.None);
        Check(reencoder.Calls == 1 && mime == "image/jpeg" && !Contains(bytes, Marker), "a BMP linking a profile was not re-encoded");

        var plainGif = AnimatedGif(8, 6, [0, 1]);
        const int header = 13 + 128 * 3;
        byte[] strays = [.. plainGif.AsSpan(0, header), 0, .. plainGif.AsSpan(header, plainGif.Length - header - 1), 0, 0, 0x3B];
        (bytes, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("strays.gif", "image/gif", strays), reencoder = new Counting(), CancellationToken.None);
        Check(reencoder.Calls == 0 && bytes.AsSpan().SequenceEqual(plainGif), "a GIF with stray terminators lost its animation");
        Console.WriteLine("PASS Google Voice keeps an animated PNG's animation, rebuilds a BMP from its parts (re-encoding one that links a profile), and steps over a GIF's stray terminators");
    }

    // A camera's photo: EXIF with GPS and orientation 6, XMP, a comment, and a second picture after the end marker as
    // MPF and Samsung's trailer put them. What comes out has the same scan bytes, the same pixels, one EXIF block
    // holding orientation 6 alone, and shows upright.
    private static async Task JpegAsync()
    {
        var stored = Jpeg(64, 48, (x, y) => x < 16 && y < 16 ? SKColors.Red : new SKColor((byte)(x * 4), (byte)(y * 5), 90));
        var source = WithSegment(WithSegment(WithExif(stored, 6, gps: true),
            0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. Encoding.ASCII.GetBytes($"<x:xmpmeta>{Marker}</x:xmpmeta>")]), 0xFE, Encoding.ASCII.GetBytes(Marker));
        source = [.. source, .. WithSegment(Jpeg(8, 8, (_, _) => SKColors.Blue), 0xFE, Encoding.ASCII.GetBytes(Marker))];
        var reencoder = new Counting();
        var (bytes, mime) = await GoogleVoicePhotos.PrepareAsync(Attachment("camera.jpg", "image/jpeg", source), reencoder, CancellationToken.None);
        Check(reencoder.Calls == 0 && mime == "image/jpeg", "a small JPEG was re-encoded");
        Check(!Contains(bytes, Marker) && !Contains(bytes, "GPS-") && !Contains(bytes, "xmpmeta"), "metadata went with it");
        byte[] orientationOnly = [0xFF, 0xE1, 0x00, 34, .. "Exif\0\0"u8, .. PhotoMetadata.MinimalExif(6)];
        Check(Segments(bytes).Count(marker => marker == 0xE1) == 1 && bytes.AsSpan().IndexOf(orientationOnly) > 0,
            "not one EXIF block holding orientation 6 alone");
        Check(Segments(bytes).All(marker => marker is 0xE0 or 0xE1 or 0xDB or 0xC4 or 0xDD || marker is >= 0xC0 and <= 0xC2), "segments: " + string.Join(",", Segments(bytes).Select(marker => marker.ToString("X2"))));
        Check(Scan(bytes).SequenceEqual(Scan(stored)), "the image data changed");
        Check(bytes[^2] == 0xFF && bytes[^1] == 0xD9 && bytes.Length < source.Length - 8 * 8, "what follows the end marker was kept");
        Check(SamePixels(bytes, stored), "the pixels changed");
        using (var codec = SKCodec.Create(new MemoryStream(bytes))) Check(codec?.EncodedOrigin == SKEncodedOrigin.RightTop, "the orientation was lost");
        // Shown upright: the stored top-left (red) is the top-right once turned, as orientation 6 means.
        using (var photo = await Reencoder.DecodeAsync(bytes, 64_000_000, CancellationToken.None) ?? throw new Exception("decoded nothing"))
        {
            Check(photo.Width == 48 && photo.Height == 64, $"not turned: {photo.Width}x{photo.Height}");
            using var upright = Decode(await photo.EncodeJpegAsync(64, 0.95f));
            Check(Near(Corner(upright, "TR"), SKColors.Red) && !Near(Corner(upright, "TL"), SKColors.Red), "not upright");
        }

        // Stored upright, with GPS in little-endian EXIF: no EXIF block at all comes out.
        var upright1 = WithSegment(stored, 0xE1, [.. "Exif\0\0"u8, .. LittleEndian(ExifTiff(1, gps: true))]);
        Check(Contains(upright1, "GPS-" + Marker), "the source lacks its location");
        (bytes, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("upright.jpg", "image/jpeg", upright1), reencoder, CancellationToken.None);
        Check(reencoder.Calls == 0 && !Segments(bytes).Contains((byte)0xE1) && !Contains(bytes, Marker) && SamePixels(bytes, stored), "an upright photo kept EXIF or changed");
        Check(bytes.AsSpan().SequenceEqual(stored), "an upright photo with its EXIF removed is not the photo without it");
        Console.WriteLine("PASS Google Voice sends a small JPEG with the same image data and no EXIF, GPS, XMP, comment or trailer, keeping orientation 6 alone so it shows upright");
    }

    // A PNG with eXIf (GPS, orientation 3), tEXt, zTXt, iTXt and tIME: the same pixels, an eXIf with orientation 3
    // alone, every CRC right.
    private static async Task PngAsync()
    {
        var plain = Png(30, 20, (x, y) => (x * 8, y * 12, 200, x < 10 ? 128 : 255));
        var source = Inserted(plain, ("eXIf", ExifTiff(3, gps: true)), ("tIME", [7, 234, 10, 9, 12, 0, 0]), ("zTXt", [.. "Comment\0\0"u8, .. Encoding.ASCII.GetBytes(Marker)]),
            ("iTXt", [.. "XML:com.adobe.xmp\0\0\0\0\0"u8, .. Encoding.ASCII.GetBytes(Marker)]), ("tEXt", [.. "Location\0"u8, .. Encoding.ASCII.GetBytes(Marker)]));
        source = [.. source, .. Encoding.ASCII.GetBytes(Marker)];
        var reencoder = new Counting();
        var (bytes, mime) = await GoogleVoicePhotos.PrepareAsync(Attachment("screen.png", "image/png", source), reencoder, CancellationToken.None);
        Check(reencoder.Calls == 0 && mime == "image/png", "a small PNG was re-encoded");
        var chunks = Chunks(bytes);
        Check(string.Join(",", chunks.Select(chunk => chunk.Type)) == "IHDR,eXIf,IDAT,IEND", "chunks: " + string.Join(",", chunks.Select(chunk => chunk.Type)));
        Check(chunks.All(chunk => chunk.CrcRight), "a chunk's CRC is wrong");
        Check(chunks[1].Data.SequenceEqual(PhotoMetadata.MinimalExif(3)), "eXIf does not hold orientation 3 alone");
        Check(!Contains(bytes, Marker) && !Contains(bytes, "GPS-"), "metadata went with it");
        Check(SamePixels(bytes, plain), "the pixels changed");
        // Upright and without its text, the PNG comes back exactly as it was made.
        (bytes, _) = await GoogleVoicePhotos.PrepareAsync(Attachment("plain.png", "image/png", Inserted(plain, ("eXIf", ExifTiff(1, gps: true)), ("tEXt", [.. "Comment\0"u8, .. Encoding.ASCII.GetBytes(Marker)]))),
            reencoder, CancellationToken.None);
        Check(reencoder.Calls == 0 && SamePng(bytes, plain), "an upright PNG without its metadata is not the PNG");
        Console.WriteLine("PASS Google Voice sends a small PNG with the same pixels and no eXIf location, text, time or trailer, keeping orientation 3 alone");
    }

    // An animated GIF with a comment and an XMP application block: both frames and the loop stay, the comment and XMP
    // go.
    private static async Task GifAsync()
    {
        var plain = AnimatedGif(24, 16, [0, 1]);
        const int header = 13 + 128 * 3;
        byte[] comment = [0x21, 0xFE, (byte)Marker.Length, .. Encoding.ASCII.GetBytes(Marker), 0];
        byte[] xmp = [0x21, 0xFF, 11, .. "XMP DataXMP"u8, (byte)Marker.Length, .. Encoding.ASCII.GetBytes(Marker), 0];
        byte[] source = [.. plain.AsSpan(0, header), .. comment, .. xmp, .. plain.AsSpan(header, plain.Length - header - 1), .. comment, 0x3B, .. Encoding.ASCII.GetBytes(Marker)];
        var reencoder = new Counting();
        var (bytes, mime) = await GoogleVoicePhotos.PrepareAsync(Attachment("loop.gif", "image/gif", source), reencoder, CancellationToken.None);
        Check(reencoder.Calls == 0 && mime == "image/gif", "a small GIF was re-encoded");
        Check(!Contains(bytes, Marker) && !Contains(bytes, "XMP DataXMP") && Contains(bytes, "NETSCAPE2.0"), "the GIF's blocks are wrong");
        Check(bytes.AsSpan().SequenceEqual(plain), "the GIF without its comment and XMP is not the GIF");
        using (var codec = SKCodec.Create(new MemoryStream(bytes))) Check(codec?.FrameCount == 2, "the animation was lost");
        Console.WriteLine("PASS Google Voice sends a small animated GIF with its frames and loop, without its comments or XMP");
    }

    // What is not sent as it is goes through the re-encoder and comes out with no metadata: a WebP with EXIF, a JPEG
    // whose EXIF cannot be read, a JPEG named a PNG, and a TIFF (which Skia cannot read, so it is refused with what to
    // do instead).
    private static async Task ReencodedAsync()
    {
        var stored = Jpeg(40, 30, (x, y) => new SKColor((byte)(x * 6), (byte)(y * 8), 60));
        var cases = new List<(string Name, string Mime, byte[] Bytes)> { ("WebP with EXIF", "image/webp", WebpWithExif(stored)) };
        var unreadable = ExifTiff(6, gps: true);
        (unreadable[0], unreadable[1]) = ((byte)'X', (byte)'X');
        cases.Add(("unreadable EXIF", "image/jpeg", WithSegment(stored, 0xE1, [.. "Exif\0\0"u8, .. unreadable])));
        cases.Add(("JPEG named a PNG", "image/png", WithExif(stored, 1, gps: true)));
        foreach (var (name, type, source) in cases)
        {
            Check(Contains(source, "GPS-" + Marker), $"{name}: the source lacks its location");
            var reencoder = new Counting();
            var (bytes, mime) = await GoogleVoicePhotos.PrepareAsync(Attachment("photo", type, source), reencoder, CancellationToken.None);
            Check(reencoder.Calls == 1 && mime == "image/jpeg", $"{name}: not re-encoded");
            Check(!Contains(bytes, Marker) && !Segments(bytes).Contains((byte)0xE1), $"{name}: metadata went with it");
            using var codec = SKCodec.Create(new MemoryStream(bytes));
            Check(codec?.Info.Width == 40 && codec.Info.Height == 30, $"{name}: {codec?.Info.Width}x{codec?.Info.Height}");
        }
        byte[] tiff = [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var tiffs = new Counting();
        Exception? thrown = null;
        try { await GoogleVoicePhotos.PrepareAsync(Attachment("scan.tif", "image/tiff", tiff), tiffs, CancellationToken.None); }
        catch (Exception failure) { thrown = failure; }
        Check(tiffs.Calls == 1 && thrown is SendException { OutcomeUnknown: false, Message: GoogleVoicePhotos.TiffUnreadable }, "a TIFF was sent, or its failure is not the TIFF refusal: " + thrown?.GetType().Name);
        Console.WriteLine("PASS Google Voice re-encodes a WebP, a JPEG with unreadable EXIF and a JPEG named a PNG without their location, and refuses a TIFF it cannot read saying what to do");
    }

    // Every prefix of each sample, and each with one byte changed, either strips or is refused (null): never an
    // exception, and never a location from a prefix (each sample's metadata comes before its image data).
    private static void Robustness()
    {
        var jpeg = WithSegment(WithExif(Jpeg(24, 16, (x, y) => new SKColor((byte)(x * 9), (byte)(y * 12), 30)), 6, gps: true), 0xFE, Encoding.ASCII.GetBytes(Marker));
        var png = Inserted(Png(12, 8, (x, y) => (x * 20, y * 30, 9, 255)), ("eXIf", ExifTiff(6, gps: true)), ("tEXt", [.. "Comment\0"u8, .. Encoding.ASCII.GetBytes(Marker)]));
        var plainGif = AnimatedGif(6, 4, [1, 0]);
        byte[] gif = [.. plainGif.AsSpan(0, 13 + 128 * 3), 0x21, 0xFE, (byte)Marker.Length, .. Encoding.ASCII.GetBytes(Marker), 0, .. plainGif.AsSpan(13 + 128 * 3)];
        var random = new Random(9);
        var stripped = 0;
        var bmp = Bmp(gap: Encoding.ASCII.GetBytes(Marker), trailer: Encoding.ASCII.GetBytes(Marker));
        foreach (var (mime, sample) in new[] { ("image/jpeg", jpeg), ("image/png", png), ("image/gif", gif), ("image/bmp", bmp), ("image/jpeg", Restarted(fill: true)) })
        {
            for (var length = 0; length <= sample.Length; length++)
            {
                var result = PhotoMetadata.Strip(sample[..length], mime);
                Check(result is null || !Contains(result.Bytes, Marker), $"{mime} cut to {length} kept its metadata");
                if (result is not null) stripped++;
            }
            for (var round = 0; round < 2000; round++)
            {
                var changed = sample.ToArray();
                changed[random.Next(changed.Length)] = (byte)random.Next(256);
                _ = PhotoMetadata.Strip(changed, mime);
            }
            Check(PhotoMetadata.Strip(sample, mime) is { } whole && !Contains(whole.Bytes, Marker), $"{mime} was not stripped");
        }
        Check(stripped > 0, "no prefix stripped");
        foreach (var mime in new[] { "image/jpeg", "image/png", "image/gif", "image/bmp", "image/tiff", "image/webp" })
            Check(PhotoMetadata.Strip([], mime) is null && PhotoMetadata.Strip([0xFF, 0xD8, 0xFF, 0xD9], mime) is null, $"{mime}: an empty image stripped");
        Check(PhotoMetadata.Strip([.. "BM"u8, .. new byte[60]], "image/bmp") is null, "a BMP with no bitmap header stripped");
        Console.WriteLine("PASS Photo metadata stripping never throws on a cut or changed JPEG, PNG, GIF or BMP, and a cut one never keeps its metadata");
    }

    // ---- Images and readings made here
    // ----------------------------------------------------------------------------------

    private sealed class Counting : IPhotoReencoder
    {
        public int Calls;
        public Task<IDecodedPhoto?> DecodeAsync(byte[] image, ulong maxPixels, CancellationToken cancellationToken)
        {
            Calls++;
            return Reencoder.DecodeAsync(image, maxPixels, cancellationToken);
        }
    }

    private static byte[] Segment(byte marker, params byte[] body) => [0xFF, marker, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2), .. body];
    private static byte[] Quantisation(byte table) => Segment(0xDB, [table, .. Enumerable.Repeat((byte)16, 64)]);
    private static byte[] Frame(byte kind, int width, int height) => Segment(kind, 8, 0, (byte)height, 0, (byte)width, 1, 1, 0x11, 0);
    private static byte[] ScanHeader(byte start, byte end) => Segment(0xDA, 1, 1, 0x00, start, end, 0);
    // Each table holds one code, the bit 0: category 2 for DC (two value bits follow), end of block for AC.
    private static byte[] DcTable => Segment(0xC4, [0x00, 1, .. new byte[15], 2]);
    private static byte[] AcTable => Segment(0xC4, [0x10, 1, .. new byte[15], 0x00]);

    // One 8 x 8 block of grey 134 (DC 3 x 16 / 8 over 128) in two scans, DC then AC, with tables (and, when asked, XMP)
    // between them. Each scan is its codes, 0 11 for the DC and 0 for the AC's end of block, padded with ones.
    private static byte[] Progressive(bool xmp) =>
        [0xFF, 0xD8, .. Quantisation(0), .. Frame(0xC2, 8, 8), .. DcTable, .. ScanHeader(0, 0), 0x7F,
            .. xmp ? Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. Encoding.ASCII.GetBytes(Marker)]) : [],
            .. Quantisation(1), .. AcTable, .. ScanHeader(1, 63), 0x7F, 0xFF, 0xD9];

    // Two 8 x 8 blocks with a restart between them (DRI 1), each 0 11 0: the restart resets the DC prediction, so both
    // are the same grey. Fill bytes (0xFF before a marker) sit before the restart and the end marker when asked.
    private static byte[] Restarted(bool fill) =>
        [0xFF, 0xD8, .. Quantisation(0), .. Frame(0xC0, 16, 8), .. DcTable, .. AcTable, .. Segment(0xDD, 0, 1), .. ScanHeader(0, 63),
            0x6F, .. fill ? (byte[])[0xFF] : [], 0xFF, 0xD0, 0x6F, .. fill ? (byte[])[0xFF, 0xFF] : [], 0xFF, 0xD9];

    // An RGB matrix display profile shaped like the stock ones (sRGB's primaries, gamma 2.2): v2 with 'desc' and
    // 'text', or v4 with 'mluc', and on request a device-model text and the calibration curve ('vcgt') a calibrated
    // display's profile carries.
    private static byte[] Icc(string description, string copyright, bool v4 = false, bool calibration = false, string? model = null)
    {
        var tags = new List<(string Signature, byte[] Data)>
        {
            ("desc", v4 ? Mluc(description) : Desc(description)),
            ("cprt", v4 ? Mluc(copyright) : [.. "text\0\0\0\0"u8, .. Encoding.ASCII.GetBytes(copyright), 0]),
            ("wtpt", Xyz(0.9642, 1.0, 0.8249)),
            ("rXYZ", Xyz(0.4361, 0.2225, 0.0139)),
            ("gXYZ", Xyz(0.3851, 0.7169, 0.0971)),
            ("bXYZ", Xyz(0.1431, 0.0606, 0.7141)),
            ("rTRC", [.. "curv\0\0\0\0"u8, 0, 0, 0, 1, 0x02, 0x33, 0, 0]),
            ("gTRC", [.. "curv\0\0\0\0"u8, 0, 0, 0, 1, 0x02, 0x33, 0, 0]),
            ("bTRC", [.. "curv\0\0\0\0"u8, 0, 0, 0, 1, 0x02, 0x33, 0, 0]),
        };
        if (model is not null) tags.Add(("dmdd", v4 ? Mluc(model) : Desc(model)));
        if (calibration) tags.Add(("vcgt", [.. "vcgt\0\0\0\0"u8, 0, 0, 0, 1, .. Enumerable.Range(0, 9).SelectMany(_ => (byte[])[0, 1, 0, 0])]));
        var header = new byte[128];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), v4 ? 0x04300000u : 0x02100000u);
        "mntrRGB XYZ "u8.CopyTo(header.AsSpan(12));
        foreach (var (index, value) in new[] { (0, 2017), (1, 7), (2, 7), (3, 13), (4, 22), (5, 32) }) BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(24 + index * 2), (ushort)value);
        "acsp"u8.CopyTo(header.AsSpan(36));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(68), 0x0000F6D6);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(72), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(76), 0x0000D32D);
        var table = new byte[4 + tags.Count * 12];
        BinaryPrimitives.WriteInt32BigEndian(table, tags.Count);
        var data = new MemoryStream();
        var start = 128 + table.Length;
        for (var index = 0; index < tags.Count; index++)
        {
            var (signature, bytes) = tags[index];
            Encoding.ASCII.GetBytes(signature).CopyTo(table, 4 + index * 12);
            BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(8 + index * 12), start + (int)data.Length);
            BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(12 + index * 12), bytes.Length);
            data.Write(bytes);
            while (data.Length % 4 != 0) data.WriteByte(0);
        }
        byte[] profile = [.. header, .. table, .. data.ToArray()];
        BinaryPrimitives.WriteInt32BigEndian(profile, profile.Length);
        return profile;

        // As the HP sRGB profile writes it: the ASCII text, no Unicode text, and the ScriptCode copy.
        static byte[] Desc(string text)
        {
            var ascii = Encoding.ASCII.GetBytes(text);
            var script = new byte[67];
            if (ascii.Length < 67) ascii.CopyTo(script, 0);
            byte[] count = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(count, ascii.Length + 1);
            return [.. "desc\0\0\0\0"u8, .. count, .. ascii, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(ascii.Length < 67 ? ascii.Length + 1 : 0), .. script];
        }
        static byte[] Mluc(string text)
        {
            var utf16 = Encoding.BigEndianUnicode.GetBytes(text);
            var fields = new byte[12];
            BinaryPrimitives.WriteInt32BigEndian(fields, 1);
            BinaryPrimitives.WriteInt32BigEndian(fields.AsSpan(4), 12);
            BinaryPrimitives.WriteInt32BigEndian(fields.AsSpan(8), 0x656E5553);
            var record = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(record, utf16.Length);
            BinaryPrimitives.WriteInt32BigEndian(record.AsSpan(4), 28);
            return [.. "mluc\0\0\0\0"u8, .. fields, .. record, .. utf16];
        }
        static byte[] Xyz(double x, double y, double z)
        {
            var bytes = new byte[20];
            "XYZ "u8.CopyTo(bytes);
            foreach (var (index, value) in new[] { (0, x), (1, y), (2, z) }) BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8 + index * 4), (int)Math.Round(value * 65536));
            return bytes;
        }
    }

    // The profile in APP2 segments of about equal size, numbered 1 to parts, straight after SOI.
    private static byte[] WithIcc(byte[] jpeg, byte[] profile, int parts)
    {
        var size = (profile.Length + parts - 1) / parts;
        for (var part = parts; part >= 1; part--)
            jpeg = WithSegment(jpeg, 0xE2, [.. "ICC_PROFILE\0"u8, (byte)part, (byte)parts, .. profile.AsSpan((part - 1) * size, Math.Min(size, profile.Length - (part - 1) * size))]);
        return jpeg;
    }

    // A PNG iCCP chunk's content: the profile's name, zlib's method and the compressed profile.
    private static byte[] Iccp(string name, byte[] profile)
    {
        var compressed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(profile);
        return [.. Encoding.Latin1.GetBytes(name), 0, 0, .. compressed.ToArray()];
    }

    // Two frames of the same picture, the first being the PNG's own image, with a tEXt between them when asked.
    private static byte[] Apng(bool text)
    {
        var plain = Png(6, 4, (x, y) => (x * 40, y * 60, 90, 255));
        var picture = Chunks(plain).Single(chunk => chunk.Type == "IDAT").Data;
        return [.. plain.AsSpan(0, 8 + 12 + 13), .. PngChunk("acTL", 0, 0, 0, 2, 0, 0, 0, 0), .. Control(0), .. PngChunk("IDAT", picture),
            .. text ? PngChunk("tEXt", [.. "Comment\0"u8, .. Encoding.ASCII.GetBytes(Marker)]) : [], .. Control(1), .. PngChunk("fdAT", [0, 0, 0, 2, .. picture]), .. PngChunk("IEND")];

        static byte[] Control(byte sequence) => PngChunk("fcTL", 0, 0, 0, sequence, 0, 0, 0, 6, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 10, 0, 0);
    }

    private static byte[] PngChunk(string type, params byte[] data)
    {
        byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
        var length = new byte[4];
        var crc = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc(typed));
        return [.. length, .. typed, .. crc];
    }

    // The PNG with its one chunk of this type holding other data.
    private static byte[] Replaced(byte[] png, string type, byte[] data)
    {
        var output = new MemoryStream();
        output.Write(png.AsSpan(0, 8));
        foreach (var (name, content, _) in Chunks(png)) output.Write(PngChunk(name, name == type ? data : content));
        return output.ToArray();
    }

    private static byte[] Compressed(byte[] bytes)
    {
        var compressed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(bytes);
        return compressed.ToArray();
    }

    private static byte[] Inflated(byte[] compressed)
    {
        using var zlib = new System.IO.Compression.ZLibStream(new MemoryStream(compressed), System.IO.Compression.CompressionMode.Decompress);
        var inflated = new MemoryStream();
        zlib.CopyTo(inflated);
        return inflated.ToArray();
    }

    // A PNG's chunks as a decoder reads them: a run of IDAT, or of a frame's fdAT (without their sequence numbers), as
    // one chunk of inflated rows, and iCCP with its profile inflated, so two PNGs compressed differently compare by
    // what they hold.
    private static List<(string Type, byte[] Data)> Normalised(byte[] png)
    {
        var normalised = new List<(string Type, byte[] Data)>();
        var chunks = Chunks(png);
        for (var index = 0; index < chunks.Count;)
        {
            var (type, data, _) = chunks[index];
            if (type is "IDAT" or "fdAT")
            {
                var run = new MemoryStream();
                for (; index < chunks.Count && chunks[index].Type == type; index++) run.Write(chunks[index].Data.AsSpan(type == "fdAT" ? 4 : 0));
                normalised.Add((type, Inflated(run.ToArray())));
                continue;
            }
            if (type == "iCCP")
            {
                var name = Array.IndexOf(data, (byte)0);
                data = [.. data.AsSpan(0, name + 2), .. Inflated(data[(name + 2)..])];
            }
            normalised.Add((type, data));
            index++;
        }
        return normalised;
    }

    private static bool SamePng(byte[] a, byte[] b)
    {
        var (first, second) = (Normalised(a), Normalised(b));
        return first.Count == second.Count && first.Zip(second).All(pair => pair.First.Type == pair.Second.Type && pair.First.Data.AsSpan().SequenceEqual(pair.Second.Data))
            && Chunks(a).All(chunk => chunk.CrcRight);
    }

    // A 1, 4 or 8-bit BMP with a 40-byte header and its palette (all 2^depth entries, or `colours`), each entry a
    // distinct colour with the next character of `reserved` in its reserved byte; with `unused`, the entries no pixel
    // uses carry that text in their colour bytes too.
    private static byte[] Paletted(int depth, int width, int height, Func<int, int, int> index, string reserved, int colours = 0, string? unused = null)
    {
        var entries = colours == 0 ? 1 << depth : colours;
        var stride = (width * depth + 31) / 32 * 4;
        var pixels = new byte[stride * height];
        var used = new HashSet<int>();
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var value = index(x, y);
                used.Add(value);
                var bit = x * depth;
                pixels[y * stride + bit / 8] |= (byte)(value << (8 - depth - bit % 8));
            }
        var palette = new byte[entries * 4];
        var text = Encoding.ASCII.GetBytes(reserved);
        var filler = unused is null ? null : Encoding.ASCII.GetBytes(unused);
        for (var entry = 0; entry < entries; entry++)
        {
            (palette[entry * 4], palette[entry * 4 + 1], palette[entry * 4 + 2]) = ((byte)(entry * 37 + 1), (byte)(entry * 91 + 2), (byte)(entry * 53 + 3));
            if (filler is not null && !used.Contains(entry))
                for (var at = 0; at < 3; at++) palette[entry * 4 + at] = filler[(entry * 3 + at) % filler.Length];
            palette[entry * 4 + 3] = text[entry % text.Length];
        }
        var bmp = new byte[14 + 40 + palette.Length + pixels.Length];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 14 + 40 + palette.Length);
        var header = bmp.AsSpan(14);
        BinaryPrimitives.WriteInt32LittleEndian(header, 40);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], height);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], (ushort)depth);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], pixels.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[32..], colours);
        palette.CopyTo(bmp, 54);
        pixels.CopyTo(bmp, 54 + palette.Length);
        return bmp;
    }

    // A width x 3 24-bit BMP (4 by default, whose rows need no padding), optionally with bytes between its headers and
    // pixels, after its pixels, in its file header's reserved words or its rows' padding, or a V5 header that links a
    // colour profile by the path in that gap.
    private static byte[] Bmp(byte[]? gap = null, byte[]? trailer = null, bool reserved = false, bool linkedProfile = false, int width = 4, byte padding = 0)
    {
        gap ??= [];
        trailer ??= [];
        var headerSize = linkedProfile ? 124 : 40;
        var stride = (width * 24 + 31) / 32 * 4;
        var pixels = new byte[stride * 3];
        for (var y = 0; y < 3; y++)
        {
            for (var x = 0; x < width; x++)
                (pixels[y * stride + x * 3], pixels[y * stride + x * 3 + 1], pixels[y * stride + x * 3 + 2]) = ((byte)(x * 60), (byte)(y * 80), 200);
            pixels.AsSpan(y * stride + width * 3, stride - width * 3).Fill(padding);
        }
        var bmp = new byte[14 + headerSize + gap.Length + pixels.Length + trailer.Length];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length - trailer.Length);
        if (reserved) "Ja!!"u8.CopyTo(bmp.AsSpan(6));
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 14 + headerSize + gap.Length);
        var header = bmp.AsSpan(14);
        BinaryPrimitives.WriteInt32LittleEndian(header, headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], 3);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], 24);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], pixels.Length);
        if (linkedProfile)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header[56..], 0x4C494E4B);
            BinaryPrimitives.WriteInt32LittleEndian(header[108..], 4);
            BinaryPrimitives.WriteInt32LittleEndian(header[112..], headerSize);
            BinaryPrimitives.WriteInt32LittleEndian(header[116..], gap.Length);
        }
        gap.CopyTo(bmp, 14 + headerSize);
        pixels.CopyTo(bmp, 14 + headerSize + gap.Length);
        trailer.CopyTo(bmp, 14 + headerSize + gap.Length + pixels.Length);
        return bmp;
    }

    // A 4 x 3 32-bit BMP (BI_RGB), whose pixels' high byte is whatever <paramref name="high"/> says, with the header
    // fields no decoder reads set as given: the image size (0 keeps the true one), the important-colours count, and,
    // for a V4 header, filler in the colour masks that BI_RGB ignores.
    private static byte[] Bmp32(Func<int, byte> high, int headerSize = 40, uint sizeImage = 0, uint important = 0, byte maskFill = 0, uint csType = 0x73524742, uint intent = 0, uint clrUsed = 0)
    {
        const int width = 4, height = 3;
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
            (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = ((byte)(i * 20), (byte)(i * 10 + 5), 200, high(i));
        var palette = new byte[clrUsed * 4];
        palette.AsSpan().Fill(0x4D);
        var bmp = new byte[14 + headerSize + palette.Length + pixels.Length];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 14 + headerSize + palette.Length);
        palette.CopyTo(bmp, 14 + headerSize);
        var header = bmp.AsSpan(14);
        BinaryPrimitives.WriteInt32LittleEndian(header, headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], height);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], sizeImage == 0 ? (uint)pixels.Length : sizeImage);
        BinaryPrimitives.WriteUInt32LittleEndian(header[36..], important);
        BinaryPrimitives.WriteUInt32LittleEndian(header[32..], clrUsed);
        if (headerSize >= 108)
        {
            header.Slice(40, 16).Fill(maskFill);
            BinaryPrimitives.WriteUInt32LittleEndian(header[56..], csType);
        }
        if (headerSize == 124) BinaryPrimitives.WriteUInt32LittleEndian(header[108..], intent);
        pixels.CopyTo(bmp, 14 + headerSize + palette.Length);
        return bmp;
    }

    // A 4 x 3 16-bit BMP with three masks after a 40-byte header (BI_BITFIELDS), whose masks carry <paramref
    // name="upper"/> in their upper 16 bits, which a 16-bit pixel cannot reach.
    private static byte[] Bmp16(uint upper)
    {
        var pixels = new byte[4 * 3 * 2];
        for (var i = 0; i < 12; i++) BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(i * 2), (ushort)(i * 1000 + 7));
        var bmp = new byte[14 + 40 + 12 + pixels.Length];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 14 + 40 + 12);
        var header = bmp.AsSpan(14);
        BinaryPrimitives.WriteInt32LittleEndian(header, 40);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], 4);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], 3);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], 16);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 3);
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], (uint)pixels.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], 0xF800 | upper);
        BinaryPrimitives.WriteUInt32LittleEndian(header[44..], 0x07E0 | upper);
        BinaryPrimitives.WriteUInt32LittleEndian(header[48..], 0x001F | upper);
        pixels.CopyTo(bmp, 14 + 40 + 12);
        return bmp;
    }

    // Header fields and bits of a BMP that no decoder reads carry text in files that still decode. A 32-bit BI_RGB
    // pixel's high byte is unused (or an alpha some decoders read), so a file whose high bytes are anything but one
    // opaque (or one empty) value is re-encoded rather than sent as it is or have its alpha guessed; the image size and
    // the important-colours count are rewritten to their canonical values, and the colour masks a V4 header holds are
    // zeroed when the compression ignores them.
    private static async Task BmpUnusedBytesAsync()
    {
        const string text = "Jane Doe, 12 Private Lane";
        var hidden = Bmp32(i => (byte)text[i % text.Length]);
        var stripped = PhotoMetadata.Strip(hidden, "image/bmp");
        Check(stripped is null || BmpHighBytes(stripped.Bytes).All(value => value == 0), "a 32-bit BMP kept text in its unused high bytes");
        var (reencoded, mime) = await GoogleVoicePhotos.PrepareAsync(Attachment("high.bmp", "image/bmp", hidden), new Counting(), CancellationToken.None);
        Check(mime == "image/jpeg" || mime == "image/png" || BmpHighBytes(reencoded).All(value => value == 0), "a 32-bit BMP with text in its high bytes was sent as it was");

        // One value in every pixel says nothing: kept as it was.
        foreach (var value in new byte[] { 0xFF, 0 })
        {
            var plain = Bmp32(_ => value);
            stripped = PhotoMetadata.Strip(plain, "image/bmp");
            Check(stripped is not null && stripped.Bytes.AsSpan().SequenceEqual(plain) && SamePixels(stripped.Bytes, plain), $"a 32-bit BMP whose high bytes are all {value:X2} was not kept as it was");
        }

        var sized = Bmp32(_ => 0xFF, sizeImage: 0x4D4D4D4D, important: 0x4D4D4D4D);
        stripped = PhotoMetadata.Strip(sized, "image/bmp");
        Check(stripped is not null && SamePixels(stripped.Bytes, sized), "a BMP with odd header counts lost its pixels");
        Check(BinaryPrimitives.ReadUInt32LittleEndian(stripped!.Bytes.AsSpan(34)) == 4 * 3 * 4 && BinaryPrimitives.ReadUInt32LittleEndian(stripped.Bytes.AsSpan(50)) == 0,
            "a BMP kept its image size or its important-colours count");

        var masks = Bmp32(_ => 0xFF, headerSize: 108, maskFill: 0x4D);
        stripped = PhotoMetadata.Strip(masks, "image/bmp");
        Check(stripped is not null && stripped.Bytes.AsSpan(14 + 40, 16).ToArray().All(value => value == 0) && SamePixels(stripped.Bytes, masks), "a V4 BMP kept the masks its compression ignores");

        // The colour space type of a V4/V5 header is one of the three a decoder knows (calibrated, sRGB, Windows');
        // anything else could say anything, and the file is re-encoded.
        var strange = Bmp32(_ => 0xFF, headerSize: 108, csType: 0x4D4D4D4D);
        Check(PhotoMetadata.Strip(strange, "image/bmp") is null, "a BMP with a colour space type no decoder knows was kept");
        // The rendering intent of a V5 header is one of four values (or none); another is re-encoded, and a real one is
        // kept.
        Check(PhotoMetadata.Strip(Bmp32(_ => 0xFF, headerSize: 124, intent: 0x4D4D4D4D), "image/bmp") is null, "a V5 BMP with a rendering intent that is no intent was kept");
        var intended = Bmp32(_ => 0xFF, headerSize: 124, intent: 4);
        stripped = PhotoMetadata.Strip(intended, "image/bmp");
        Check(stripped is not null && stripped.Bytes.AsSpan().SequenceEqual(intended) && SamePixels(stripped.Bytes, intended), "a V5 BMP with a real intent was changed");

        // A palette above 8 bits a pixel is never drawn: it goes with its count.
        var palette = Bmp32(_ => 0xFF, clrUsed: 5);
        stripped = PhotoMetadata.Strip(palette, "image/bmp");
        Check(stripped is not null && BinaryPrimitives.ReadUInt32LittleEndian(stripped.Bytes.AsSpan(46)) == 0 && stripped.Bytes.Length == 14 + 40 + 4 * 3 * 4 && !Contains(stripped.Bytes, "MMMM") && SamePixels(stripped.Bytes, palette),
            "a 32-bit BMP kept a palette and its count");

        // The upper 16 bits of a 16-bit pixel's masks cannot be reached by a pixel.
        var wide = Bmp16(upper: 0x4D4D0000);
        stripped = PhotoMetadata.Strip(wide, "image/bmp");
        Check(stripped is not null && BinaryPrimitives.ReadUInt32LittleEndian(stripped.Bytes.AsSpan(14 + 40)) == 0xF800 && BinaryPrimitives.ReadUInt32LittleEndian(stripped.Bytes.AsSpan(14 + 44)) == 0x07E0
            && BinaryPrimitives.ReadUInt32LittleEndian(stripped.Bytes.AsSpan(14 + 48)) == 0x001F && SamePixels(stripped.Bytes, wide), "a 16-bit BMP kept bits of its masks that no pixel reaches");
        Check(PhotoMetadata.Strip(Bmp16(0), "image/bmp") is { } plain16 && SamePixels(plain16.Bytes, Bmp16(0)));
        Console.WriteLine("PASS Google Voice does not send a BMP's unused pixel bytes, image size, important-colours count, ignored colour masks, odd colour space or intent, palette above 8 bits or unreachable mask bits");
    }

    private static IEnumerable<byte> BmpHighBytes(byte[] bmp)
    {
        var at = (int)BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(10));
        for (var i = at + 3; i < bmp.Length; i += 4) yield return bmp[i];
    }

    // The same TIFF block written little-endian, as most phones write it: only IFD0's orientation entry is read, so
    // only it needs turning around.
    private static byte[] LittleEndian(byte[] tiff)
    {
        var little = tiff.ToArray();
        (little[0], little[1]) = ((byte)'I', (byte)'I');
        BinaryPrimitives.WriteUInt16LittleEndian(little.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(little.AsSpan(4), 8);
        var count = BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(8));
        BinaryPrimitives.WriteUInt16LittleEndian(little.AsSpan(8), count);
        for (var index = 0; index < count; index++)
        {
            var at = 10 + index * 12;
            BinaryPrimitives.WriteUInt16LittleEndian(little.AsSpan(at), BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(at)));
            BinaryPrimitives.WriteUInt16LittleEndian(little.AsSpan(at + 2), BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(at + 2)));
            BinaryPrimitives.WriteUInt32LittleEndian(little.AsSpan(at + 4), BinaryPrimitives.ReadUInt32BigEndian(tiff.AsSpan(at + 4)));
            // A SHORT value sits in the field's first two bytes; the GPS pointer is a LONG.
            if (BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(at + 2)) == 3)
                BinaryPrimitives.WriteUInt32LittleEndian(little.AsSpan(at + 8), BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(at + 8)));
            else
                BinaryPrimitives.WriteUInt32LittleEndian(little.AsSpan(at + 8), BinaryPrimitives.ReadUInt32BigEndian(tiff.AsSpan(at + 8)));
        }
        return little;
    }

    // Chunks inserted straight after IHDR, in the order given.
    private static byte[] Inserted(byte[] png, params (string Type, byte[] Data)[] chunks)
    {
        var after = 8 + 12 + 13;
        var inserted = new MemoryStream();
        foreach (var (type, data) in chunks)
        {
            byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
            var number = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            inserted.Write(number);
            inserted.Write(typed);
            BinaryPrimitives.WriteUInt32BigEndian(number, Crc(typed));
            inserted.Write(number);
        }
        return [.. png.AsSpan(0, after), .. inserted.ToArray(), .. png.AsSpan(after)];
    }

    private static List<(string Type, byte[] Data, bool CrcRight)> Chunks(byte[] png)
    {
        var chunks = new List<(string, byte[], bool)>();
        for (var at = 8; at + 12 <= png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            var typed = png.AsSpan(at + 4, 4 + length);
            chunks.Add((Encoding.ASCII.GetString(typed[..4]), typed[4..].ToArray(), BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + length)) == Crc(typed)));
            at += 12 + length;
        }
        return chunks;
    }

    // A lossless WebP of the JPEG's pixels in the extended format, with an EXIF chunk holding GPS.
    private static byte[] WebpWithExif(byte[] jpeg)
    {
        using var bitmap = Decode(jpeg);
        var simple = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Webp, 100).ToArray();
        var exif = ExifTiff(1, gps: true);
        var body = new MemoryStream();
        body.Write("WEBP"u8);
        if (simple.AsSpan(12, 4).SequenceEqual("VP8X"u8))
        {
            // Already extended (Skia writes it so): flag the EXIF chunk that follows.
            var extended = simple[12..];
            extended[8] |= 0x08;
            body.Write(extended);
        }
        else
        {
            body.Write("VP8X"u8);
            body.Write([10, 0, 0, 0, 0x08, 0, 0, 0]);
            body.Write([(byte)(bitmap.Width - 1), (byte)((bitmap.Width - 1) >> 8), 0, (byte)(bitmap.Height - 1), (byte)((bitmap.Height - 1) >> 8), 0]);
            body.Write(simple.AsSpan(12));
        }
        body.Write("EXIF"u8);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, exif.Length);
        body.Write(length);
        body.Write(exif);
        if (exif.Length % 2 == 1) body.WriteByte(0);
        BinaryPrimitives.WriteInt32LittleEndian(length, (int)body.Length);
        return [.. "RIFF"u8, .. length, .. body.ToArray()];
    }

    // The bytes from the first scan to the end marker: the compressed picture itself.
    private static byte[] Scan(byte[] jpeg)
    {
        var at = 2;
        while (jpeg[at + 1] != 0xDA) at += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 2));
        var end = jpeg.AsSpan(at).IndexOf([(byte)0xFF, (byte)0xD9]);
        return jpeg[at..(at + end + 2)];
    }

    private static bool SamePixels(byte[] a, byte[] b)
    {
        using var first = Decode(a);
        using var second = Decode(b);
        return first.Width == second.Width && first.Height == second.Height && first.ColorType == second.ColorType && first.Bytes.AsSpan().SequenceEqual(second.Bytes);
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at PhotoMetadataChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
