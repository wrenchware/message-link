using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

internal static class PhotoCollageLayoutProbeChecks
{
    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        foreach (var kind in new[] { "wide", "mixed" })
        {
            var shapes = kind == "wide" ? new[] { (400, 100), (360, 108) } : new[] { (400, 100), (160, 400), (360, 108) };
            var bytes = new Dictionary<string, byte[]>();
            var photos = new List<MessageAttachment>();
            for (var i = 0; i < shapes.Length; i++)
            {
                var (width, height) = shapes[i];
                var id = "synthetic-collage-" + i;
                bytes[id] = await InstagramCardLayoutProbeChecks.MakeImageAsync(width, height);
                photos.Add(new("Synthetic photo", "img", "image/png", null, false, false, false,
                    id, Width: width, Height: height));
            }
            var media = new CollageMedia(bytes);
            var collage = new PhotoCollage(media, photos.ToArray());
            var surface = new Border { Width = 310, Padding = new Thickness(20), Child = collage, RequestedTheme = theme,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 25, 25, 25) : Microsoft.UI.Colors.White) };
            root.Children.Clear(); root.Children.Add(surface);
            await Task.Delay(80); root.UpdateLayout();
            var reservedHeight = collage.ActualHeight;
            var tiles = Descendants<AttachmentImage>(collage).ToArray();
            Check(tiles.Length == photos.Count, "The small collage lost a photograph.");
            foreach (var tile in tiles)
            {
                var expected = PhotoPresentation.StripTile(tile.Attachment);
                var image = Descendants<Image>(tile).Single();
                Check(Math.Abs(image.ActualWidth - expected.Width) < 1 && Math.Abs(image.ActualHeight - expected.Height) < 1,
                    "Collage image did not reserve its metadata dimensions.");
                Check(Math.Abs(image.ActualWidth / image.ActualHeight - tile.Attachment.Width!.Value / tile.Attachment.Height!.Value) < .01,
                    "A fitted collage photo retained a gray letterbox around its content.");
                Check(image.Stretch == Stretch.Uniform && image.Source is null, "Collage must fit the whole photo before bytes arrive.");
                var bounds = tile.TransformToVisual(collage).TransformBounds(new(0, 0, tile.ActualWidth, tile.ActualHeight));
                Check(bounds.Bottom <= collage.ActualHeight + 1, "A short trailing tile clipped an earlier tall photo.");
            }
            media.Release();
            for (var attempt = 0; attempt < 80 && tiles.Any(tile => !Decoded(tile)); attempt++)
            { await Task.Delay(25); root.UpdateLayout(); }
            Check(tiles.All(Decoded) && Math.Abs(collage.ActualHeight - reservedHeight) < 1,
                "Collage decoding changed its reserved height or did not finish.");
            await Task.Delay(250); // Let the ordinary first-photo fade finish for the visual inspection.
            await InstagramCardLayoutProbeChecks.SaveAsync(surface, $"photo-collage-{kind}-{theme.ToString().ToLowerInvariant()}.png");
            var reads = media.Reads;
            surface.Child = null; await Task.Delay(30);
            var revisit = new PhotoCollage(media, photos.ToArray()); surface.Child = revisit;
            await Task.Delay(70); root.UpdateLayout();
            Check(Descendants<AttachmentImage>(revisit).All(Decoded) && media.Reads == reads &&
                Math.Abs(revisit.ActualHeight - reservedHeight) < 1, "A collage revisit lost cached pictures or changed its footprint.");
            report.AppendLine($"PASS {kind} photo collage fits full image bounds before decode and on cached revisit theme={theme}");
        }
        root.Children.Clear();
    }

    private static bool Decoded(DependencyObject item) => Descendants<Image>(item).Any(image => image.Source is BitmapImage);
    private static IEnumerable<T> Descendants<T>(DependencyObject item) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
        {
            var child = VisualTreeHelper.GetChild(item, i);
            if (child is T found) yield return found;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class CollageMedia(Dictionary<string, byte[]> images) : IMediaReader
    {
        private readonly TaskCompletionSource<bool> released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Reads;
        internal void Release() => released.TrySetResult(true);
        public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            Reads++; await released.Task.WaitAsync(cancellationToken);
            return images[attachment.Id ?? throw new InvalidOperationException("Unknown synthetic collage image")];
        }
    }
}
