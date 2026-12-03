using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// File cards as a conversation draws them: a tile per kind of file, and a shared contact card read from a synthetic
// vCard. The contact card must not change size when its contents arrive, since that would move the history under it.
internal static class AttachmentCardProbeChecks
{
    private const string ContactId = "synthetic-contact-card";
    private static readonly (string Name, string? Mime, long Size)[] Samples =
    [
        ("Lease agreement.pdf", "application/pdf", 482_113), ("Notes.docx", null, 18_204), ("Budget.xlsx", null, 9_812),
        ("Pitch.pptx", null, 2_310_000), ("Photos.zip", null, 12_500_000), ("Voice memo.m4a", null, 301_000),
        ("Clip.mov", null, 8_400_000), ("Scan.heic", null, 1_200_000), ("readme.txt", null, 2_100), ("config.json", null, 640),
        ("Party.ics", null, 1_024), ("Installer.apk", null, 24_000_000), ("data.bin", null, 4_096),
    ];

    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            var cached = theme == ElementTheme.Light;
            var column = new StackPanel { Spacing = 8, Width = 420, Padding = new Thickness(16), RequestedTheme = theme,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 245, 245, 245)) };
            var contact = new AttachmentCard(new MessageAttachment("Alex Morgan.vcf", "file", "text/x-vcard", 214, false, false, false, Id: ContactId), contact: true);
            column.Children.Add(contact);
            foreach (var (name, mime, size) in Samples) column.Children.Add(new AttachmentCard(new MessageAttachment(name, "file", mime, size, false, false, false)));
            root.Children.Clear(); root.Children.Add(column);
            await Task.Delay(60); column.UpdateLayout();
            var before = contact.ActualHeight;
            // The first theme reads the card (the synthetic read takes 250 ms); the second finds it already read.
            if (!cached) Check(!Texts(contact).Contains("+1 555 010 0147"), "The contact card was drawn before it was read.");
            await Task.Delay(450); column.UpdateLayout();
            Check(Math.Abs(contact.ActualHeight - before) < .5, "The contact card changed height when its contents arrived.");
            var texts = Texts(contact);
            Check(texts.Contains("Alex Morgan") && texts.Contains("+1 555 010 0147") && texts.Contains("Contact card · 2 more"),
                "The contact card did not show the name, number and what else it holds.");
            Check(Descendants(contact).OfType<PersonPicture>().Single().DisplayName == "Alex Morgan", "The contact's initials were not drawn from its name.");
            var copy = Descendants(contact).OfType<Button>().Single(button => Texts(button).Contains("Copy number"));
            Check(copy.IsEnabled, "Copy number stayed off with a number to copy.");

            var tiles = column.Children.Skip(1).Select(card => Descendants(card).OfType<Border>().First(border => border.Width == 40)).ToArray();
            var fills = tiles.Select(tile => ((SolidColorBrush)tile.Background).Color).ToArray();
            Check(fills[0] == Windows.UI.Color.FromArgb(255, 0xD1, 0x34, 0x38) && Texts(tiles[0]).Contains("PDF"), "A PDF was not a red PDF tile.");
            Check(Texts(tiles[1]).Contains("DOCX") && Texts(tiles[2]).Contains("XLSX") && Texts(tiles[3]).Contains("PPTX"), "An Office document lost its letters.");
            Check(fills.Distinct().Count() >= 12, "Different kinds of file shared one colour.");
            await SaveAsync(column, $"attachment-cards-{theme.ToString().ToLowerInvariant()}.png");
            report.AppendLine($"PASS native file tiles by kind and a {(cached ? "remembered" : "freshly read")} contact card at a fixed size theme={theme}");
        }
        await CheckLateDetailsAsync(root, report);
    }

    // A photo drawn before its details: Copy image and the name a screen reader reads follow them when they arrive.
    private static async Task CheckLateDetailsAsync(Grid root, System.Text.StringBuilder report)
    {
        var pending = new MessageAttachment(null, "img", "image/png", null, false, false, false, Id: UnsavedPhotoId);
        var photo = new AttachmentImage(new PendingReader(), pending) { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Clear(); root.Children.Add(photo);
        await Task.Delay(30); root.UpdateLayout();
        Check(photo.ProbeCopyImageEnabled == false && photo.ProbeImageName == "Chat image", "A photo without details offered Copy image or had a name.");
        photo.UpdateAttachment(pending with { Name = "Harbor at dusk.png", Id = "synthetic-photo" });
        Check(photo.ProbeCopyImageEnabled == true && photo.ProbeImageName == "Harbor at dusk.png",
            "A photo's details arrived, but Copy image or its accessible name kept the old ones.");
        root.Children.Clear();
        report.AppendLine("PASS a photo's Copy image and accessible name follow details that arrive after it is drawn");
    }

    private const string UnsavedPhotoId = "synthetic-unsaved-photo";
    private sealed class PendingReader : IMediaReader
    {
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false) =>
            new TaskCompletionSource<byte[]>().Task.WaitAsync(cancellationToken);
    }

    // Serves the one synthetic contact card, slowly enough that the card is on screen before it arrives. The one
    // photo without its details yet is the only thing it cannot save.
    internal sealed class Files : IAttachmentBackend
    {
        public bool CanSave(MessageAttachment attachment) => attachment.Id != UnsavedPhotoId;
        public async Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default)
        {
            if (attachment.Id != ContactId) throw new InvalidOperationException("Only the synthetic contact card is read.");
            await Task.Delay(250, cancellationToken);
            await destination.WriteAsync(System.Text.Encoding.UTF8.GetBytes("BEGIN:VCARD\r\nVERSION:3.0\r\nN:Morgan;Alex;;;\r\nFN:Alex Morgan\r\n" +
                "TEL;TYPE=CELL:+1 555 010 0147\r\nTEL;TYPE=HOME:+1 555 010 0199\r\nEMAIL:alex@example.com\r\nEND:VCARD\r\n"), cancellationToken);
        }
        public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null) => throw new NotSupportedException();
    }

    private static string[] Texts(DependencyObject item) => Descendants(item).OfType<TextBlock>().Select(text => text.Text).ToArray();
    private static IEnumerable<DependencyObject> Descendants(DependencyObject item)
    {
        yield return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            foreach (var descendant in Descendants(VisualTreeHelper.GetChild(item, i))) yield return descendant;
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task SaveAsync(FrameworkElement sample, string name)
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
}
