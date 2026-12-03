using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// Large sets decode only three cards. Gallery navigation and Save still use all original attachments.
internal sealed class PhotoCollage : Grid
{
    private readonly IMediaReader reader;
    private MessageAttachment[] photos;
    private readonly List<AttachmentImage> previews = [];
    private readonly bool isOutgoing;
    private Func<MessageAttachment, FrameworkElement, Task>? messageActions;
    private readonly Grid art = new();
    // Saving the set lives in the message's hover toolbar beside Reply and React, so the set reserves no space for it.
    public PhotoCollage(IMediaReader reader, MessageAttachment[] photos, bool isOutgoing = false,
        Func<MessageAttachment, FrameworkElement, Task>? messageActions = null)
    {
        this.reader = reader; this.photos = photos; this.isOutgoing = isOutgoing; this.messageActions = messageActions;
        HorizontalAlignment = HorizontalAlignment.Left;
        Children.Add(new Viewbox { Child = art, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left });
        Build();
    }
    public void Update(MessageAttachment[] values)
    {
        if (photos.Length != values.Length) { photos = values; Build(); return; }
        photos = values;
        for (var i = 0; i < previews.Count; i++) previews[i].UpdateAttachment(photos[i]);
    }
    internal void ConfirmPhotos(MessageAttachment[] values, Func<MessageAttachment, FrameworkElement, Task>? actions = null)
    {
        if (photos.Length != values.Length) throw new InvalidOperationException("An outgoing photo handoff must keep its exact batch size.");
        photos = values;
        messageActions = actions;
        for (var i = 0; i < previews.Count; i++)
        {
            var index = i;
            previews[i].ConfirmAttachment(photos[i]);
            previews[i].SetMessageActions(actions is null ? null : anchor => messageActions!(photos[index], anchor));
        }
    }
    public void RetryFailed() { foreach (var preview in previews) preview.RetryIfFailed(); }
    // Every card still shows the pixels sent from this PC (ConfirmPhotos).
    internal bool OwnsAllPixels => previews.Count > 0 && previews.All(preview => preview.OwnsPixels);
    private AttachmentImage Preview(int index, double width, double height, bool crop)
    {
        var photo = photos[index];
        var preview = new AttachmentImage(reader, photo, width, height, isOutgoing,
            messageActions is null ? null : anchor => messageActions(photos[index], anchor), cropToFill: crop,
            quietUnavailable: true);
        previews.Add(preview); return preview;
    }
    private void Build()
    {
        art.Children.Clear(); previews.Clear();
        if (photos.Length <= 3)
        {
            art.Width = 266;
            art.Height = 0;
            var top = 0.0;
            for (var i = 0; i < photos.Length; i++)
            {
                var size = PhotoPresentation.StripTile(photos[i]);
                var preview = Preview(i, size.Width, size.Height, false);
                preview.HorizontalAlignment = HorizontalAlignment.Left; preview.VerticalAlignment = VerticalAlignment.Top;
                preview.Margin = new Thickness(i % 2 == 0 ? art.Width - size.Width : 0, top, 0, 0);
                art.Children.Add(preview); art.Height = Math.Max(art.Height, top + size.Height); top += size.Height * 0.6;
            }
        }
        else
        {
            art.Width = 254; art.Height = 270;
            // Compact card previews fill the stack; the gallery and Save retain full originals.
            for (var i = Math.Min(3, photos.Length) - 1; i >= 0; i--)
            {
                var preview = Preview(i, 220, 240, true);
                var card = new Border { Child = preview, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                    Background = ThemeResources.Brush("CardBackgroundFillColorDefaultBrush"),
                    BorderBrush = ThemeResources.Brush("CardStrokeColorDefaultBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, i == 0 ? 18 : 5 + i * 3, 0, 0), RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
                    RenderTransform = new RotateTransform { Angle = i == 0 ? 0 : i == 1 ? -4 : 4 } };
                art.Children.Add(card);
            }
            // Store controls in attachment order for metadata updates, independent of drawing order.
            previews.Reverse();
            var count = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 4, 8, 4),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(180, 32, 32, 32)),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(16, 0, 16, 14), IsHitTestVisible = false,
                Child = new TextBlock { Text = $"{photos.Length} photos", FontSize = 12, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) } };
            art.Children.Add(count);
        }
        MaxWidth = art.Width;
    }
}
