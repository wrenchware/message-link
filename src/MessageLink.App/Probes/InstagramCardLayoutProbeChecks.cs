using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// Generated edge-marked pictures make clipping visible without opening accounts or downloading media.
// Facebook reels are drawn as Instagram's are, so the same checks run over both. Their shares can arrive without the
// provider's play flag (encrypted connections, /share/r/ addresses), so one is generated with Play off: its card keeps
// the label and action but shows no play badge.
internal static class InstagramCardLayoutProbeChecks
{
    public static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var (service, link, label, action, play) in new[]
        {
            ("instagram-card", "https://www.instagram.com/reel/synthetic/", "Instagram · Reel", "Open in Instagram", true),
            ("facebook-card", "https://www.facebook.com/reel/synthetic/", "Facebook · Reel", "Open in Facebook", true),
            ("facebook-share-card", "https://www.facebook.com/share/r/synthetic/", "Facebook · Reel", "Open in Facebook", false),
        })
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        foreach (var (shape, width, height) in new[] { ("portrait", 180, 320), ("square", 240, 240), ("wide", 320, 180) })
        {
            var bytes = await MakeImageAsync(width, height);
            var reader = new DelayedReader();
            var attachment = new MessageAttachment("Synthetic " + shape + " reel", "img", "image/png", bytes.Length, false, false, false,
                "synthetic:" + service + ":" + shape, Width: width, Height: height,
                Link: link, Play: play,
                Description: "The caption stays below the complete portrait reel frame.");
            var card = new AttachmentImage(reader, attachment) { HorizontalAlignment = HorizontalAlignment.Left };
            var surface = new Border { Width = 340, Padding = new Thickness(20), Child = card, RequestedTheme = theme,
                Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 25, 25, 25) : Windows.UI.Color.FromArgb(255, 250, 250, 250)),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            root.Children.Clear(); root.Children.Add(surface);
            await Task.Delay(50); root.UpdateLayout();
            var reservedHeight = card.ActualHeight;
            var image = FindImage(card) ?? throw new InvalidOperationException("Missing Instagram preview image.");
            var expectedHeight = SharedLinkPresentation.PreviewHeight(SharedLinkPresentation.Destination(attachment.Link), width, height);
            if (Math.Abs(image.ActualHeight - expectedHeight) > 1 || image.Stretch != Stretch.UniformToFill)
                throw new InvalidOperationException($"The {service} preview did not reserve its edge-to-edge aspect-aware slot.");
            var words = Texts(card).ToArray();
            if (!words.Contains(label) || !words.Contains(action) || card.ProbePlayBadgeVisible != play)
                throw new InvalidOperationException($"The {service} footer does not say what the reel is and where it opens, or its play badge does not follow the provider's flag (play={play}).");
            if (shape == "portrait" && Math.Abs(image.ActualHeight / image.ActualWidth - height / (double)width) > .01)
                throw new InvalidOperationException("The portrait reel slot crops the top or bottom of its 9:16 preview.");
            reader.Complete(bytes);
            for (var attempt = 0; attempt < 80 && image.Source is not BitmapImage; attempt++)
            { await Task.Delay(25); root.UpdateLayout(); }
            if (image.Source is not BitmapImage || reader.Reads != 1 || Math.Abs(card.ActualHeight - reservedHeight) > 1)
                throw new InvalidOperationException("Instagram preview decoding changed its footprint or did not finish.");
            await SaveAsync(surface, $"{service}-{shape}-{theme.ToString().ToLowerInvariant()}.png");

            // Re-realization during a thread switch uses the decoded picture at exactly the same size.
            surface.Child = null;
            await Task.Delay(30);
            var revisited = new AttachmentImage(reader, attachment) { HorizontalAlignment = HorizontalAlignment.Left };
            surface.Child = revisited;
            await Task.Delay(50); root.UpdateLayout();
            if (FindImage(revisited)?.Source is not BitmapImage || reader.Reads != 1 || Math.Abs(revisited.ActualHeight - reservedHeight) > 1)
                throw new InvalidOperationException("Returning to an Instagram card lost its decoded preview or changed its size.");
            // Confirming or upgrading the attachment in place decides the badge again, from the same rule.
            revisited.UpdateAttachment(attachment); revisited.ConfirmAttachment(attachment);
            if (revisited.ProbePlayBadgeVisible != play || reader.Reads != 1)
                throw new InvalidOperationException($"Updating the {service} attachment in place changed its play badge or read it again.");
            report.AppendLine($"PASS edge-to-edge {service} {shape} preview, '{label}' and '{action}', play badge={play}, stable decode and cached revisit theme={theme}");
        }
        root.Children.Clear();
    }

    private static IEnumerable<string> Texts(DependencyObject item)
    {
        if (item is TextBlock { Text: { Length: > 0 } text }) yield return text;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            foreach (var found in Texts(VisualTreeHelper.GetChild(item, i))) yield return found;
    }

    private static Image? FindImage(DependencyObject item)
    {
        if (item is Image image) return image;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            if (FindImage(VisualTreeHelper.GetChild(item, i)) is { } found) return found;
        return null;
    }

    internal static async Task<byte[]> MakeImageAsync(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            (byte R, byte G, byte B) color = (43, 77, 94);
            if (x % 30 < 2 || y % 30 < 2) color = (85, 111, 125);
            if (x < 9) color = (31, 205, 235);
            else if (x >= width - 9) color = (85, 220, 93);
            if (y < 9) color = (247, 162, 38);
            else if (y >= height - 9) color = (198, 89, 224);
            var at = (y * width + x) * 4;
            pixels[at] = color.B; pixels[at + 1] = color.G; pixels[at + 2] = color.R; pixels[at + 3] = 255;
        }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync(); stream.Seek(0);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        var bytes = new byte[stream.Size]; reader.ReadBytes(bytes);
        return bytes;
    }

    internal static async Task SaveAsync(FrameworkElement sample, string name)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(sample);
        var pixels = await bitmap.GetPixelsAsync(); using var reader = DataReader.FromBuffer(pixels);
        var bytes = new byte[pixels.Length]; reader.ReadBytes(bytes);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
        await encoder.FlushAsync(); output.Seek(0);
        using var result = new DataReader(output.GetInputStreamAt(0)); await result.LoadAsync((uint)output.Size);
        var png = new byte[output.Size]; result.ReadBytes(png);
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, name), png);
    }

    private sealed class DelayedReader : IMediaReader
    {
        private readonly TaskCompletionSource<byte[]> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads;
        public void Complete(byte[] bytes) => result.TrySetResult(bytes);
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        { Reads++; return result.Task.WaitAsync(cancellationToken); }
    }
}
