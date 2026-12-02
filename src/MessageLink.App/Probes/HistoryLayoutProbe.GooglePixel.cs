using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App;

internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseGooglePixelAsync()
    {
        var root = ProbeRoot;
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            var backend = new PolishBackend();
            var google = new GoogleChat("synthetic-pixel-" + theme, "Synthetic photo", [new("peer", "Synthetic peer", false, "peer")],
                "", DateTimeOffset.UtcNow, false, false, Transport: "RCS");
            var before = new GoogleMessage("before", google.Id, "peer", "Before the photo", google.At.AddMinutes(-1), "INCOMING_COMPLETE", Transport: "RCS");
            var pixel = new GoogleMessage("pixel", google.Id, "peer", "", google.At, "INCOMING_COMPLETE",
                Media: [new("synthetic-pixel", "Synthetic.png", "image/png", 112, 1, 1, Thumbnail: true)], Transport: "RCS");
            var photo = pixel with { Id = "photo", At = google.At.AddSeconds(12),
                Media = [new("synthetic-real-photo", "Synthetic.png", "image/png", 104456, 600, 286, Thumbnail: true)] };
            var id = GoogleModels.Qualify(google.Id);
            var media = new PixelMedia(await InstagramCardLayoutProbeChecks.MakeImageAsync(600, 286));
            var chat = backend.Add(id, "Google Messages", [GoogleModels.Map(before, google)]);
            using var rig = CreatePolishRig(root, backend, 620, theme, media);
            try
            {
                await rig.OpenAsync(chat);
                backend.Add(id, "Google Messages", [GoogleModels.Map(before, google), GoogleModels.Map(pixel, google)]);
                await rig.History.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, id, [GoogleModels.Qualify(pixel.Id)])], false, default);
                await Task.Delay(100); root.UpdateLayout();
                Check(rig.History.Messages.Count == 1 && media.Reads == 0,
                    "The provider's single-pixel placeholder appeared as a second photo or started a media download.");
                report.AppendLine($"PASS Google single-pixel placeholder arrival creates no row or download theme={theme}");

                backend.Add(id, "Google Messages", [GoogleModels.Map(before, google), GoogleModels.Map(pixel, google), GoogleModels.Map(photo, google)]);
                await rig.History.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, id, [GoogleModels.Qualify(photo.Id)])], false, default);
                await Task.Delay(500); root.UpdateLayout();
                Check(rig.History.Messages.Count == 2 && rig.History.Messages.All(row => row.PhotoGroupMessages.Count == 0),
                    "A real Google photo was grouped with the invisible placeholder.");
                var row = rig.History.Messages.Single(item => item.Message.Id == GoogleModels.Qualify(photo.Id));
                var bubble = rig.Bubble(row) ?? throw new InvalidOperationException("Synthetic Google photo did not realize.");
                var images = (StackPanel)bubble.FindName("Images");
                Check(images.Children.Count == 1 && images.Children[0] is AttachmentImage, "The real photo became a two-photo collage.");
                var tile = (AttachmentImage)images.Children[0];
                var image = PixelImages(tile).Single();
                // Its own footprint, scaled down only as far as the row's room asks (the tile's Viewbox): beside the hover
                // time's room this 620 px rig leaves the photo 416 px of its 420.
                var footprint = MessageLink.Presentation.Services.ConversationReading.MediaSize(600, 286);
                var fits = Math.Min(footprint.Width, images.ActualWidth);
                Check(image.Source is BitmapImage && fits >= 400 && Math.Abs(tile.ActualWidth - fits) < 1 && Math.Abs(tile.ActualHeight - fits * 286 / 600) < 1 && media.Reads == 1,
                    $"The real photo did not decode once in its original wide footprint (source={image.Source?.GetType().Name ?? "none"} tile={tile.ActualWidth:0.#}x{tile.ActualHeight:0.#} reads={media.Reads} theme={theme} list={rig.List.ActualWidth:0.#} bubble={bubble.ActualWidth:0.#} images={images.ActualWidth:0.#} image={image.ActualWidth:0.#}x{image.ActualHeight:0.#} pixels={(image.Source as BitmapImage)?.PixelWidth}x{(image.Source as BitmapImage)?.PixelHeight} decode={(image.Source as BitmapImage)?.DecodePixelWidth}).");
                await rig.OpenAsync(chat);
                Check(rig.History.Messages.Count == 2 && media.Reads == 1 && rig.History.Messages.All(item => item.PhotoGroupMessages.Count == 0),
                    "Revisiting the photo restored a phantom tile or redownloaded it.");
                report.AppendLine($"PASS real Google photo stays one wide decoded tile after arrival and revisit theme={theme}");
                // Render the production tile in an opaque themed frame. RenderTargetBitmap does not capture the
                // conversation's composition reveal animations, and a transparent light view renders against black.
                var sample = new Border { Width = 460, Padding = new Thickness(20), RequestedTheme = theme,
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 25, 25, 25) : Microsoft.UI.Colors.White),
                    Child = new AttachmentImage(media, GoogleModels.Map(photo, google).Attachments.Single()) };
                root.Children.Add(sample); await Task.Delay(100); root.UpdateLayout();
                Check(media.Reads == 1, "Rendering the cached real photo fetched another image.");
                await SaveRecoveryAsync(sample, $"google-pixel-{theme.ToString().ToLowerInvariant()}.png");
            }
            finally { rig.Close(root); }
        }
    }

    private sealed class PixelMedia(byte[] png) : IMediaReader
    {
        public int Reads;
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attachment.Id != "google-media:synthetic-real-photo") throw new InvalidOperationException("The placeholder must never be downloaded.");
            Reads++; return Task.FromResult(png);
        }
    }

    private static IEnumerable<Image> PixelImages(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Image image) yield return image;
            foreach (var descendant in PixelImages(child)) yield return descendant;
        }
    }
}
