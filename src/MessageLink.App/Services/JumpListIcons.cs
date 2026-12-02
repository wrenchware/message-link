using System.Runtime.InteropServices;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

/// <summary>The round pictures beside conversations in the taskbar jump list (Settings → Startup and tray → "Photos in the taskbar menu").</summary>
/// <remarks>
/// <para>Windows takes a jump list entry's picture only as a file it reads itself, so a face this PC otherwise keeps encrypted
/// sits on disk as a readable .ico while its conversation is in the list. To
/// keep it to what the list shows: <see cref="Keep"/> removes every picture whose conversation has left the list, and
/// <see cref="Clear"/> removes all of them when the option is turned off, an account signs out or its data is reset; the
/// uninstaller removes the folder whatever is chosen for the rest of the data.</para>
/// <para>A conversation with no picture here gets the list's own placeholder: its first letter, white on the same colour,
/// or the person symbol. Only pictures this PC already keeps are used (NotificationPhotoSource); nothing is asked of a
/// service. Files are named by a one-way tag of the conversation and of the picture, so the folder names no one, and a new
/// picture gets a new name, which Windows' icon cache cannot mistake for the old one.</para>
/// </remarks>
internal sealed class JumpListIcons(string directory, INotificationPhotoSource photos)
{
    private static readonly int[] Sizes = [16, 20, 24, 32, 40, 48, 64];
    private const int Master = 256;
    private readonly Dictionary<string, (string Source, string Path)> drawn = new(StringComparer.Ordinal);

    // Raised after Clear, so the list can be drawn again with what is left (an account signed out, or its data reset).
    public event Action? Cleared;

    public string Directory => directory;

    public async Task<string?> PrepareAsync(ChatSummary chat, CancellationToken token = default)
    {
        try
        {
            var picture = await photos.ReadAsync(chat, null, token);
            // The same picture (or the same placeholder) as last time is the same file: nothing is drawn or encoded again.
            var source = picture is { Length: > 0 } ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(picture)) : "placeholder\n" + AvatarText.Initials(chat.Title);
            lock (drawn) if (drawn.TryGetValue(chat.Id, out var known) && known.Source == source && File.Exists(known.Path)) return known.Path;
            var pixels = picture is { Length: > 0 } ? await PhotoAsync(picture) : null;
            pixels ??= Placeholder(chat);
            var icon = IconFile.FromPngs(await EncodeAsync(pixels));
            System.IO.Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, FileName(chat.Id, icon));
            lock (drawn) drawn[chat.Id] = (source, path);
            if (File.Exists(path)) return path;
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, icon, token);
                File.Move(temporary, path, true);
            }
            finally { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
            return path;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            AppLog.Write($"jump list icon failed error={e.GetType().Name}");
            return null;
        }
    }

    /// <summary>Removes every picture but these, the ones the list now shows.</summary>
    public int Keep(IEnumerable<string> paths)
    {
        var kept = paths.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Remove(path => !kept.Contains(Path.GetFileName(path)), null);
    }

    /// <summary>Every picture, at once. Never throws: the change that asked for it has already happened.</summary>
    public int Clear(string reason)
    {
        lock (drawn) drawn.Clear();
        // Before the files go: a list Windows still holds keeps none of them from here (TaskbarJumpList).
        TaskbarJumpList.PicturesCleared();
        var removed = Remove(_ => true, reason);
        try { Cleared?.Invoke(); } catch (Exception e) { AppLog.Write($"jump list icons cleared handler failed error={e.GetType().Name}"); }
        return removed;
    }

    private int Remove(Func<string, bool> which, string? reason)
    {
        var removed = 0;
        try
        {
            if (!System.IO.Directory.Exists(directory)) return 0;
            foreach (var path in System.IO.Directory.EnumerateFiles(directory).Where(which).ToArray())
                try { File.Delete(path); removed++; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* In use by the shell; the next pass. */ }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            AppLog.Write($"jump list icons clear failed error={e.GetType().Name}");
        }
        if (removed > 0 && reason is not null) AppLog.Write($"jump list icons cleared removed={removed} reason={reason}");
        return removed;
    }

    private static string FileName(string chatId, byte[] icon) =>
        NotificationIdentity.Hash("jump-list-icon\n" + chatId)[..24].ToLowerInvariant() + "-" +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(icon))[..12].ToLowerInvariant() + ".ico";

    // The picture as a circle, Master pixels square, premultiplied BGRA.
    private static async Task<byte[]?> PhotoAsync(byte[] picture)
    {
        try
        {
            using var source = new MemoryStream(picture, writable: false).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(source);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;
            // Scaled as it is decoded so the shorter side is Master, then the middle square: what a round crop shows.
            var crop = PictureSizing.MiddleSquare(decoder.PixelWidth, decoder.PixelHeight, decoder.OrientedPixelWidth != decoder.PixelWidth,
                (double)Master / Math.Min(decoder.PixelWidth, decoder.PixelHeight));
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform
                {
                    ScaledWidth = crop.ScaledWidth, ScaledHeight = crop.ScaledHeight, InterpolationMode = BitmapInterpolationMode.Fant,
                    Bounds = new BitmapBounds { X = crop.X, Y = crop.Y, Width = Master, Height = Master },
                },
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            var pixels = data.DetachPixelData();
            if (pixels.Length != Master * Master * 4) return null;
            ApplyCircle(pixels);
            return pixels;
        }
        catch (Exception) { return null; }
    }

    // The list's placeholder (ChatAvatar): the first letter in white on the conversation's palette colour, or the person
    // symbol for a name with no letters.
    private static byte[] Placeholder(ChatSummary chat)
    {
        var (r, g, b) = AvatarText.Color(null, chat.Id);
        var letter = AvatarText.Initials(chat.Title);
        // Larger than the list draws it (0.38 of the circle), so the letter still reads at the 16 px Windows shows.
        var ink = letter.Length > 0 ? GlyphCoverage(letter, "Segoe UI Semibold", 0.5, 400) : GlyphCoverage(((char)0xE77B).ToString(), "Segoe Fluent Icons", 0.5, 400);
        var pixels = new byte[Master * Master * 4];
        for (var i = 0; i < Master * Master; i++)
        {
            var t = ink[i] / 255.0;
            pixels[i * 4] = (byte)Math.Round(b + (255 - b) * t);
            pixels[i * 4 + 1] = (byte)Math.Round(g + (255 - g) * t);
            pixels[i * 4 + 2] = (byte)Math.Round(r + (255 - r) * t);
            pixels[i * 4 + 3] = 255;
        }
        ApplyCircle(pixels);
        return pixels;
    }

    // Anti-aliased round crop on premultiplied pixels: every channel scaled by how much of the pixel the circle covers.
    private static void ApplyCircle(byte[] pixels)
    {
        const double centre = Master / 2.0, radius = Master / 2.0;
        for (var y = 0; y < Master; y++)
            for (var x = 0; x < Master; x++)
            {
                var dx = x + 0.5 - centre; var dy = y + 0.5 - centre;
                var coverage = Math.Clamp(radius - Math.Sqrt(dx * dx + dy * dy) + 0.5, 0, 1);
                if (coverage >= 1) continue;
                var i = (y * Master + x) * 4;
                for (var c = 0; c < 4; c++) pixels[i + c] = (byte)Math.Round(pixels[i + c] * coverage);
            }
    }

    private static async Task<IReadOnlyList<(int Size, byte[] Png)>> EncodeAsync(byte[] pixels)
    {
        var images = new List<(int, byte[])>(Sizes.Length);
        foreach (var size in Sizes)
        {
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, Master, Master, 96, 96, pixels);
            encoder.BitmapTransform.ScaledWidth = (uint)size;
            encoder.BitmapTransform.ScaledHeight = (uint)size;
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
            await encoder.FlushAsync();
            var png = new byte[checked((int)stream.Size)];
            using var reader = new DataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync((uint)png.Length);
            reader.ReadBytes(png);
            images.Add((size, png));
        }
        return images;
    }

    // How much of each pixel the text covers, 0–255, centred in the square: drawn by GDI in white on black with grayscale
    // anti-aliasing, so any channel is the coverage.
    private static byte[] GlyphCoverage(string text, string face, double share, int weight)
    {
        var coverage = new byte[Master * Master];
        var dc = CreateCompatibleDC(IntPtr.Zero);
        var info = new BitmapInfo { Size = 40, Width = Master, Height = -Master, Planes = 1, BitCount = 32 };
        var bitmap = CreateDIBSection(dc, ref info, 0, out var bits, IntPtr.Zero, 0);
        var font = CreateFontW(-(int)Math.Round(Master * share), 0, 0, 0, weight, 0, 0, 0, 1 /* DEFAULT_CHARSET */, 0, 0, 4 /* ANTIALIASED_QUALITY */, 0, face);
        try
        {
            if (dc == IntPtr.Zero || bitmap == IntPtr.Zero || bits == IntPtr.Zero) return coverage;
            var oldBitmap = SelectObject(dc, bitmap);
            var oldFont = SelectObject(dc, font);
            SetBkMode(dc, 1 /* TRANSPARENT */);
            SetTextColor(dc, 0x00FFFFFF);
            var rect = new Rect { Right = Master, Bottom = Master };
            DrawTextW(dc, text, text.Length, ref rect, 0x1 | 0x4 | 0x20 | 0x800 /* CENTER | VCENTER | SINGLELINE | NOPREFIX */);
            GdiFlush();
            var raw = new byte[Master * Master * 4];
            Marshal.Copy(bits, raw, 0, raw.Length);
            for (var i = 0; i < coverage.Length; i++) coverage[i] = Math.Max(raw[i * 4], Math.Max(raw[i * 4 + 1], raw[i * 4 + 2]));
            SelectObject(dc, oldFont);
            SelectObject(dc, oldBitmap);
            return coverage;
        }
        finally
        {
            if (font != IntPtr.Zero) DeleteObject(font);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (dc != IntPtr.Zero) DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        public int Colors;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline,
        uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string face);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr item);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr dc, uint colour);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawTextW(IntPtr dc, string text, int count, ref Rect rect, uint format);
}
