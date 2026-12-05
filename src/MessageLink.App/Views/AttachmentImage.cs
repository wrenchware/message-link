using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

// A picture in a conversation, a collage, a video's still, a gallery or a link card. When it is asked for, waited for, called
// not yet or gone, or reported as failed is its MediaTile's to decide; this control tells the tile what WinUI says and draws
// what the tile says. Each realized image owns its tile, so recycled message rows cannot receive stale images.
public sealed class AttachmentImage : UserControl
{
    // Photos and link cards are realized again on thread switches. Reuse their decoded thumbnails without another
    // protected-cache read, decode or fade, with a fixed memory ceiling and independent ownership per media reader.
    private AttachmentPreviews PreviewCache => AttachmentPreviews.For(reader);
    private static readonly string DownloadGlyph = ((char)0xE896).ToString(), WarningGlyph = ((char)0xE7BA).ToString();
    // A struck-through picture: this one existed and is no longer held, which is not the same as one that failed.
    private static readonly string GoneGlyph = ((char)0xEB9F).ToString();
    private readonly Image image = new() { MaxWidth = 520, MaxHeight = 420, Stretch = Stretch.Uniform };
    // A spinner while the image (or the phone's full-size copy) loads; an icon when it can't be loaded.
    // The explanation is the tooltip and the accessible name rather than text over the photo.
    private readonly ProgressRing ring = new() { Width = 26, Height = 26, IsActive = false };
    private readonly FontIcon issue = new() { FontSize = 18, Visibility = Visibility.Collapsed };
    private readonly Border statusBackdrop = new() { CornerRadius = new CornerRadius(22), Padding = new Thickness(9) };
    private readonly Button open;
    private readonly Button retry = new() { Content = "Retry", Visibility = Visibility.Collapsed };
    // A shared reel or video: the picture stands for something that plays, and the badge says so. There is nothing to
    // play here — following it opens where it leads — so it sits quietly rather than pretending to be a player.
    private readonly Border playBadge = new()
    {
        Width = 48, Height = 48, CornerRadius = new CornerRadius(24), Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(170, 0, 0, 0)), IsHitTestVisible = false,
        Child = new FontIcon { Glyph = ((char)0xE768).ToString(), FontSize = 20, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
    };
    private readonly IMediaReader reader;
    private readonly bool alwaysPlayBadge;
    private readonly MediaTile<BitmapImage> tile;
    // Which picture this tile is showing, so a list that is rebuilt can recognise the tiles it already has instead of
    // replacing them and making every one of them download again.
    public MessageAttachment Attachment => tile.Attachment;
    // Our own send, now under its service identity (MediaTile.Confirm keeps its pixels).
    internal void ConfirmAttachment(MessageAttachment value)
    {
        if (tile.Picture is null) { UpdateAttachment(value); return; }
        ShowDetails(value);
        tile.Confirm(value);
    }
    internal bool OwnsPixels => tile.OwnsPixels;

    private Func<FrameworkElement, Task>? photoMessageActions;
    private MenuFlyoutItem? photoActionsItem;
    private MenuFlyoutItem? copyImageItem;
    internal void SetMessageActions(Func<FrameworkElement, Task>? value)
    {
        photoMessageActions = value;
        if (value is not null && photoActionsItem is null && open.ContextFlyout is MenuFlyout menu)
        {
            photoActionsItem = new MenuFlyoutItem { Text = "Message actions…", Icon = new SymbolIcon(Symbol.More) };
            photoActionsItem.Click += async (_, _) => { if (photoMessageActions is { } actions) await actions(open); };
            menu.Items.Add(photoActionsItem);
        }
        if (photoActionsItem is not null) photoActionsItem.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
    }
    public void UpdateAttachment(MessageAttachment value)
    {
        ShowDetails(value);
        // Our own send keeps its footprint with its pixels (MediaTile.Update puts them under the new identity).
        if (!tile.OwnsPixels) Reserve(value);
        tile.Update(value);
    }
    // What the tile says about its picture follows the attachment, not the one it was built with: a photo's details
    // (its preview, its media id, its name) can arrive after the row is first drawn.
    private void ShowDetails(MessageAttachment value)
    {
        playBadge.Visibility = ShowsPlay(value) ? Visibility.Visible : Visibility.Collapsed;
        if (copyImageItem is not null) copyImageItem.IsEnabled = App.Ports.Attachments.CanSave(value);
        AutomationProperties.SetName(image, value.Name ?? "Chat image");
    }
    // The footprint follows the photo's dimensions once they are known. A photo that arrives before the phone has them
    // is drawn at the fallback size; rebuilt at its real size when they come, its tile would lose the preview it was showing
    // and go back to an empty box with a spinner. One change of size, in place, keeps whatever the tile shows.
    private void Reserve(MessageAttachment value)
    {
        if (fixedTile || value.Link is not null || value.Width is not > 0 || value.Height is not > 0) return;
        var size = MessageLink.Presentation.Services.ConversationReading.MediaSize(value.Width, value.Height);
        if (Math.Abs(size.Width - image.Width) < 0.5 && Math.Abs(size.Height - image.Height) < 0.5) return;
        image.Width = panel.Width = size.Width; image.Height = panel.Height = size.Height;
        MessageLink.App.Services.AppLog.Write($"media resized in place provider={MessageLink.Presentation.Services.ProviderMedia.DiagnosticFor(value.Id)}");
    }
    // Where this picture's message is, for a tile outside a conversation's rows (the gallery). A tile in a row takes it
    // from the row it is drawn in.
    internal (string Chat, IReadOnlyList<string> Messages)? Origin { get; set; }
    private (string Chat, IReadOnlyList<string> Messages)? FindOrigin() => Origin ?? RowOrigin(DataContext);

    // The row's view model, inherited from the message a tile is drawn in. A set of photos sent together names each of its
    // messages: the tile's own is one of them.
    internal static (string Chat, IReadOnlyList<string> Messages)? RowOrigin(object? dataContext) =>
        dataContext is MessageItemViewModel row
            ? (row.Message.ChatId, row.PhotoGroupMessages.Count > 1 ? [.. row.PhotoGroupMessages.Select(message => message.Id)] : [row.Message.Id])
            : null;

    private Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? roundedClip;
    // The picture's reserved footprint, and what is drawn in it before the picture: a quiet fill, or for a moment the
    // picture being replaced (DrawPicture). A tile placed by its collage keeps the collage's size.
    private readonly Grid panel;
    private readonly Border backdrop;
    private readonly bool fixedTile;

    public AttachmentImage(IMediaReader reader, MessageAttachment attachment, double? tileWidth = null, double? tileHeight = null,
        bool isOutgoing = false, Func<FrameworkElement, Task>? messageActions = null, bool cropToFill = true,
        Func<MessageAttachment, PhotoOpenOrigin?, Task>? openMedia = null, bool quietUnavailable = false,
        // A grid of shared media draws the badge over a clip's still itself. A conversation lays its own over the
        // top instead, so this stays off there and the badge is never drawn twice.
        bool alwaysPlayBadge = false)
    {
        this.reader = reader;
        this.alwaysPlayBadge = alwaysPlayBadge;
        // A collage's tile is decoded for its own size, not the full preview's (AttachmentPreviews.Within).
        tile = new MediaTile<BitmapImage>(attachment, FindOrigin, App.Ports.MediaNews, quietUnavailable,
            tileWidth is { } drawnWidth && tileHeight is { } drawnHeight ? PreviewCache.Within(drawnWidth, drawnHeight, cropToFill) : PreviewCache, TimeProvider.System,
            ProgressIndicator.Launched, MessageLink.App.Services.AppLog.Write);
        var reserved = MessageLink.Presentation.Services.ConversationReading.MediaSize(attachment.Width, attachment.Height);
        if (tileWidth is { } width && tileHeight is { } height) { reserved = (width, height); fixedTile = true; }
        image.Width = reserved.Width; image.Height = reserved.Height;
        if (tileWidth is not null && cropToFill) image.Stretch = Stretch.UniformToFill;
        image.SizeChanged += (_, _) =>
        {
            // Inside a link card the card's own corners clip the picture.
            if (card is not null) return;
            var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(image);
            if (roundedClip is null)
            {
                roundedClip = visual.Compositor.CreateRoundedRectangleGeometry();
                roundedClip.CornerRadius = new System.Numerics.Vector2(8);
                visual.Clip = visual.Compositor.CreateGeometricClip(roundedClip);
            }
            roundedClip.Size = new System.Numerics.Vector2((float)image.ActualWidth, (float)image.ActualHeight);
        };
        panel = new Grid { Width = reserved.Width, Height = reserved.Height };
        backdrop = new Border
        {
            CornerRadius = new CornerRadius(8), IsHitTestVisible = false,
            Background = ThemeResources.Brush("SubtleFillColorSecondaryBrush"),
        };
        panel.Children.Add(backdrop);
        var indicator = new Grid();
        indicator.Children.Add(ring); indicator.Children.Add(issue);
        statusBackdrop.Child = indicator;
        statusBackdrop.HorizontalAlignment = HorizontalAlignment.Center; statusBackdrop.VerticalAlignment = VerticalAlignment.Center;
        statusBackdrop.IsHitTestVisible = false;
        AutomationProperties.SetLiveSetting(statusBackdrop, AutomationLiveSetting.Polite);
        retry.HorizontalAlignment = HorizontalAlignment.Center; retry.VerticalAlignment = VerticalAlignment.Bottom;
        retry.Margin = new Thickness(8);
        open = new Button { Content = image, Padding = new Thickness(0), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Stretch,
            // A button's own background shows as a grey panel wider than the picture sitting in it.
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        open.UseSystemFocusVisuals = false;
        open.GotFocus += (_, _) => open.BorderThickness = new Thickness(open.FocusState == FocusState.Keyboard ? 2 : 0);
        open.LostFocus += (_, _) => open.BorderThickness = new Thickness(0);
        // A button lights up under the pointer from its own theme brushes, which show as a grey panel around the
        // picture on hover. The picture is the button here, so none of those states should paint anything.
        foreach (var state in new[] { "ButtonBackground", "ButtonBackgroundPointerOver", "ButtonBackgroundPressed", "ButtonBackgroundDisabled",
            "ButtonBorderBrush", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed", "ButtonBorderBrushDisabled" })
            open.Resources[state] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        // A shared reel or post is a picture of somewhere else. There is nothing to open in the app, so opening it
        // means following it — in the browser the user is already signed in to, rather than a window of ours that
        // would need the account's session handed to it to show anything at all.
        var destination = Destination(attachment);
        AutomationProperties.SetName(open, destination is null ? "Open image" : SharedLinkPresentation.OpenLabel(destination));
        open.Click += async (_, _) =>
        {
            if (Destination(Attachment) is { } target)
            {
                await Windows.System.Launcher.LaunchUriAsync(target);
                return;
            }
            // The caller gets the same origin the viewer would have captured for itself, because it is only
            // capturable here: the thumbnail is private, and it has to be measured while it is still on screen.
            if (openMedia is not null) await openMedia(Attachment, PhotoOpenOrigin.Capture(image));
            // Captured before the viewer window exists, while this tile is still where the user clicked it, so the
            // photo can grow out of it rather than appearing over it.
            else await App.Ports.OpenMediaAsync(Attachment, XamlRoot, PhotoOpenOrigin.Capture(image));
        };
        if (attachment.Link is not null) { Content = BuildLinkCard(panel); }
        else
        {
            panel.Children.Add(open); panel.Children.Add(playBadge); panel.Children.Add(statusBackdrop); panel.Children.Add(retry);
            // Saving lives in the message's hover toolbar beside Reply and React, so a photo reserves no space for it.
            if (MessageLink.Presentation.Services.PhotoPresentation.IsPhoto(attachment))
            {
                var menu = new MenuFlyout();
                var copy = copyImageItem = new MenuFlyoutItem { Text = "Copy image", Icon = new SymbolIcon(Symbol.Copy) };
                copy.Click += async (_, _) => await App.Ports.AttachmentsFor(XamlRoot).CopyImageAsync(Attachment);
                menu.Items.Add(copy); open.ContextFlyout = menu;
                SetMessageActions(messageActions);
            }
            Content = new Viewbox { Child = panel, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left };
        }
        ShowDetails(attachment);
        tile.PictureChanged += DrawPicture;
        tile.Changed += (_, _) => Draw();
        tile.Gone += (_, _) => MediaGone?.Invoke(this, EventArgs.Empty);
        // The card just got shorter after its row was laid out; the row checks it was measured again (MessageBubble).
        tile.LinkFolded += (_, _) =>
        {
            for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
                if (parent is MessageBubble row) { row.CheckSlackAfterLayout(); break; }
        };
        Draw();
        Loaded += (_, _) => tile.Shown();
        // WinUI raises Unloaded while re-parenting a container that is still on screen. A load cancelled there would
        // leave the tile empty for good, because the cancelled path deliberately draws nothing (a cancelled load
        // normally means the control is going away); the first tile of a grid, realised during the pass that builds the
        // panel around it, is the one this hits. A control that is still loaded has not gone anywhere, so it keeps what
        // it has and keeps loading.
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            tile.Hidden();
        };
        // And if one is missed anyway, an empty tile asks again the next time it is laid out rather than staying
        // empty (MediaTile.LaidOutEmpty decides whether there is anything left to wait for).
        EffectiveViewportChanged += (_, _) => { if (ActualWidth > 0) tile.LaidOutEmpty(); };
        retry.Click += (_, _) => tile.RetryClicked();
    }

    // A link preview as one card: the picture filling the card's width, then the page's title and the site it is on,
    // inside a single rounded shape. The message's own bubble sits directly on top of it as the card's header, so the
    // address, the picture and the description read as one thing rather than a bubble and a loose picture.
    public const double LinkCardWidth = 300;
    public bool IsLinkCard => Attachment.Link is not null;
    private Grid? card;

    private UIElement BuildLinkCard(Grid panel)
    {
        var attachment = Attachment;
        var destination = Destination(attachment);
        var height = SharedLinkPresentation.PreviewHeight(destination, attachment.Width, attachment.Height);
        open.Content = null;
        image.MaxWidth = double.PositiveInfinity; image.MaxHeight = double.PositiveInfinity;
        image.Width = LinkCardWidth; image.Height = height;
        // Keep the taller Instagram footprint, but fill it edge to edge. Cropping
        // avoids the side bars that fitting a portrait into the bounded card leaves.
        image.Stretch = Stretch.UniformToFill;
        image.HorizontalAlignment = HorizontalAlignment.Center;
        image.VerticalAlignment = VerticalAlignment.Center;
        panel.Width = LinkCardWidth; panel.Height = height;
        panel.Children.Add(image); panel.Children.Add(playBadge); panel.Children.Add(statusBackdrop); panel.Children.Add(retry);
        var host = destination?.Host ?? "";
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        var footer = new StackPanel { Padding = new Thickness(12, 8, 12, 10), Spacing = 2 };
        if (!string.IsNullOrWhiteSpace(attachment.Name) && attachment.Name != "Shared link")
            footer.Children.Add(new TextBlock { Text = attachment.Name, FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrWhiteSpace(attachment.Description))
            footer.Children.Add(new TextBlock { Text = attachment.Description, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis, Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush") });
        footer.Children.Add(new TextBlock { Text = SharedLinkPresentation.ShareLabel(destination) ?? host, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush") });
        NoteLinkForm(attachment.Link);
        // A Facebook reel is drawn as an Instagram one is:
        // its whole portrait frame, what it is, and where it opens. Other Facebook links stay ordinary link cards.
        if (SharedLinkPresentation.IsInstagram(destination) || SharedLinkPresentation.FacebookKind(destination) == "Reel")
        {
            var action = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
            action.Children.Add(new TextBlock { Text = SharedLinkPresentation.OpenLabel(destination), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            action.Children.Add(new FontIcon { Glyph = "", FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            footer.Children.Add(action);
        }
        // The service's own button, as its app draws it. The whole card follows the link, so this is only drawn.
        else if (!string.IsNullOrWhiteSpace(attachment.ActionTitle))
            footer.Children.Add(new Border
            {
                Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(12, 7, 12, 7), CornerRadius = new CornerRadius(8),
                Background = ThemeResources.Brush("ControlFillColorSecondaryBrush"),
                Child = new TextBlock { Text = attachment.ActionTitle, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 },
            });
        var body = new StackPanel { Width = LinkCardWidth };
        // A card whose picture is known gone is built with the area folded (MediaTile); Draw applies it.
        if (tile.HasLinkArea) { body.Children.Add(panel); linkPicture = panel; }
        body.Children.Add(footer);
        // The whole card follows the link, not just the picture.
        open.Content = body;
        open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        open.CornerRadius = new CornerRadius(0);
        card = new Grid
        {
            Width = LinkCardWidth, CornerRadius = new CornerRadius(12),
            Background = ThemeResources.Brush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ThemeResources.Brush("CardStrokeColorDefaultBrush"), BorderThickness = new Thickness(1),
        };
        card.Children.Add(open);
        return card;
    }

    // Whether the message's bubble sits on top of the card as its header; the corners that meet it are then square.
    public void AttachToBubble(bool attached)
    {
        if (card is not null) card.CornerRadius = attached ? new CornerRadius(0, 0, 12, 12) : new CornerRadius(12);
    }

    // Raised once, when a load establishes that the provider no longer holds this picture. A conversation keeps the
    // quiet placeholder — the message did have a photo in it, and saying nothing there would rewrite the history —
    // but a gallery is a wall of pictures, where a tile with no picture in it is only a hole. The gallery listens and
    // takes the tile out, counting it instead. Only for a picture its provider had handed out before it was asked, or one
    // from a provider whose "unavailable" is final: one it simply had not seen yet stays a quiet tile (MediaTile).
    public event EventHandler? MediaGone;

    // The picture area of a link card, collapsed when the provider no longer holds its picture.
    private FrameworkElement? linkPicture;

    // What the tile says, drawn. Only what changed is set again: a tile is drawn on every change of its state.
    private MediaTileState? drawn;
    private void Draw()
    {
        var state = tile.State;
        var was = drawn;
        drawn = state;
        statusBackdrop.Visibility = state.StatusVisible ? Visibility.Visible : Visibility.Collapsed;
        ring.IsActive = state.RingTurns;
        ring.Visibility = state.Ring ? Visibility.Visible : Visibility.Collapsed;
        issue.Visibility = state.Ring ? Visibility.Collapsed : Visibility.Visible;
        if (!state.Ring)
        {
            issue.Glyph = state.Glyph switch { MediaTileGlyph.Gone => GoneGlyph, MediaTileGlyph.Download => DownloadGlyph, _ => WarningGlyph };
            issue.Opacity = state.Faint ? 0.55 : 1;
        }
        // Over an image (for example a low-resolution preview) the indicator gets a dark backdrop to stay visible.
        if (was?.Backdrop != state.Backdrop && state.Backdrop != MediaTileBackdrop.None)
        {
            var overImage = state.Backdrop == MediaTileBackdrop.OverPicture;
            statusBackdrop.Background = new SolidColorBrush(overImage ? Windows.UI.Color.FromArgb(150, 0, 0, 0) : Windows.UI.Color.FromArgb(36, 128, 128, 128));
            if (overImage)
            {
                ring.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                issue.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
            }
            else { ring.ClearValue(Control.ForegroundProperty); issue.ClearValue(IconElement.ForegroundProperty); }
        }
        if (was is null || was.StatusText != state.StatusText) AutomationProperties.SetName(statusBackdrop, state.StatusText ?? "");
        if (was is null || was.Tooltip != state.Tooltip) ToolTipService.SetToolTip(open, state.Tooltip);
        retry.Visibility = state.RetryVisible ? Visibility.Visible : Visibility.Collapsed;
        if (linkPicture is not null) linkPicture.Visibility = state.LinkAreaOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    // The tile set or took away its picture. A link card is part of the conversation-switch surface: fading its cached
    // thumbnail independently is the blink the surrounding transition is intended to hide; ordinary media keeps its gentle
    // first-load fade. A picture already decoded is not arriving, so it does not fade in: it is simply there, as a revisited
    // row's is.
    private void DrawPicture(BitmapImage? bitmap, bool alreadyDecoded)
    {
        if (bitmap is null) { image.Source = null; ClearReplaced(); return; }
        // Preserve the reserved footprint; unknown dimensions use a letterboxed fallback.
        var first = image.Source is null;
        var fadeIn = first && !IsLinkCard && Motion.Enabled && !alreadyDecoded;
        // A preview giving way to the full photo: the preview stays underneath while the photo fades in over it,
        // instead of being swapped for it in one frame.
        var replacing = !first && !IsLinkCard && Motion.Enabled && !ReferenceEquals(image.Source, bitmap) ? image.Source : null;
        if (replacing is not null)
        {
            backdrop.Background = new ImageBrush { ImageSource = replacing, Stretch = image.Stretch };
            Motion.SetOpacity(image, 0);
        }
        else if (fadeIn) Motion.SetOpacity(image, 0);
        else Motion.ResetOpacity(image);
        image.Source = bitmap;
        if (fadeIn) Motion.FadeIn(image, 220);
        if (replacing is not null) Motion.FadeIn(image, ReplaceFadeMs);
        // The fill underneath stays until a fade has covered it, then goes (ClearReplaced).
        if (replacing is not null || fadeIn) _ = ClearReplacedAsync(bitmap);
        else ClearReplaced();
    }

    // The provider reports that it has recovered (MediaTile.ProviderRecovered).
    public void RetryIfFailed() => tile.ProviderRecovered();

    private const int ReplaceFadeMs = 200;
    // The replaced picture goes once the new one has covered it, so a photo with transparent parts never shows the old
    // one through them. A newer load that has started its own fade meanwhile owns the backdrop and clears it itself.
    // The grey fill is only for a tile with nothing in it yet. Behind a picture it would show through every transparent part
    // — a sticker or a cut-out PNG would sit in a grey box instead of on the conversation.
    private BitmapImage? covering;
    private async Task ClearReplacedAsync(BitmapImage bitmap)
    {
        covering = bitmap;
        await Task.Delay(ReplaceFadeMs + 60);
        if (ReferenceEquals(covering, bitmap)) ClearReplaced();
    }
    private void ClearReplaced()
    {
        covering = null;
        backdrop.Background = image.Source is null ? ThemeResources.Brush("SubtleFillColorSecondaryBrush") : null;
    }

    // Where a shared reel or post leads, when the attachment is one and the destination is somewhere a browser can
    // safely be sent. Anything that is not plain http or https is not followed: a link in a message is not a reason
    // to hand an arbitrary scheme to the system.
    private static Uri? Destination(MessageLink.Core.Messaging.MessageAttachment attachment) =>
        SharedLinkPresentation.Destination(attachment.Link);

    // The badge follows the provider's word that the share plays, and the address where the provider leaves it unset:
    // a Facebook reel shared over an encrypted connection, or by its /share/r/ address, arrives without it. Decided in
    // one place so a confirmed or upgraded attachment keeps the badge its first drawing had.
    private bool ShowsPlay(MessageAttachment value) =>
        value.Play || alwaysPlayBadge || SharedLinkPresentation.FacebookKind(Destination(value)) == "Reel";

    // Which form of address link cards arrive with, so normal use can show whether Facebook reels come as the https
    // addresses the reel card recognises. Fixed words only — never the host or path itself — and a line only the first
    // time a form is seen and at each tenfold after it.
    private static readonly Dictionary<string, int> LinkForms = [];
    private static void NoteLinkForm(string? link)
    {
        var uri = Uri.TryCreate(link, UriKind.Absolute, out var parsed) ? parsed : null;
        var scheme = uri?.Scheme switch { null => "none", "https" => "https", "http" => "http", _ => "other" };
        var host = uri is null || !uri.IsAbsoluteUri ? "none" : uri.Host.ToLowerInvariant() switch
        {
            "fb.watch" => "fb_watch",
            "l.facebook.com" or "lm.facebook.com" => "facebook_redirect",
            "facebook.com" or "www.facebook.com" or "m.facebook.com" or "web.facebook.com" => "facebook",
            var other when other.EndsWith(".facebook.com", StringComparison.Ordinal) => "facebook_other",
            "instagram.com" or "www.instagram.com" => "instagram",
            _ => "other"
        };
        // Other hosts' paths say nothing about how reels arrive, and are the user's business.
        var first = host is "other" or "none" ? "-" : uri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) switch
        {
            [] => "root",
            ["share", var segment, ..] when segment.Length == 1 => "share_" + (segment.ToLowerInvariant() is "r" or "v" or "p" ? segment.ToLowerInvariant() : "other"),
            [var part, ..] => part.ToLowerInvariant() is "reel" or "reels" or "watch" or "videos" or "l.php" or "p" or "share" ? part.ToLowerInvariant() : "other",
        };
        var kind = SharedLinkPresentation.FacebookKind(SharedLinkPresentation.Destination(link)) ?? SharedLinkPresentation.InstagramKind(SharedLinkPresentation.Destination(link)) ?? "none";
        var form = $"scheme={scheme} host={host} path={first} kind={kind.Replace(' ', '_').ToLowerInvariant()}";
        var seen = LinkForms[form] = LinkForms.GetValueOrDefault(form) + 1;
        if (seen is 1 or 10 or 100 or 1000) MessageLink.App.Services.AppLog.Write($"link card form {form} seen={seen}");
    }
#if DEBUG
    internal bool ProbePlayBadgeVisible => playBadge.Visibility == Visibility.Visible;
    internal bool? ProbeCopyImageEnabled => copyImageItem?.IsEnabled;
    internal string ProbeImageName => AutomationProperties.GetName(image);
    internal bool ProbeShowsReplaced => backdrop.Background is ImageBrush;
    internal bool ProbeRingVisible => statusBackdrop.Visibility == Visibility.Visible && ring.IsActive;
    internal bool ProbeStatusVisible => statusBackdrop.Visibility == Visibility.Visible;
    internal bool ProbeRetryVisible => retry.Visibility == Visibility.Visible;
    internal string ProbeStatusText => AutomationProperties.GetName(statusBackdrop);
    internal bool ProbeNotYet => tile.NotYet;
    internal bool ProbeGone => tile.IsGone;
    internal bool ProbeLinkPictureVisible => linkPicture?.Visibility == Visibility.Visible;
#endif
}
