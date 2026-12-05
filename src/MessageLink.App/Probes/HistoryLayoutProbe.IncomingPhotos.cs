using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseIncomingPhotosAsync()
    {
        var root = ProbeRoot;
        var png = await InstagramCardLayoutProbeChecks.MakeImageAsync(1600, 800);
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            var photo = new MessageAttachment("Synthetic", "img", "image/png", png.Length, false, false, false,
                "synthetic-incoming", Width: 1600, Height: 800);
            var message = new ChatMessage("incoming", "synthetic", "peer", "Synthetic peer", DateTimeOffset.UtcNow, "1", "", "text",
                false, false, false, null, null, [photo], [], new(null, null, null, null, new Dictionary<string, bool?>()));
            var reader = new IncomingReader(png);
            using var rig = CreatePolishRig(root, new PolishBackend(), 620, theme, reader);
            var cache = AttachmentPreviews.For(reader);
            var peek = new IncomingPeek(message);
            var warmer = new IncomingPhotos(peek, async (attachment, token) => { await cache.LoadAsync(attachment, token); });
            using var lifetime = new CancellationTokenSource();
            warmer.Offer(new([new(RealtimeKind.MessageChanged, message.ChatId, [message.Id], true, DateTimeOffset.UtcNow)], false, new Dictionary<string, ChatSummary>()));
            var run = warmer.RunAsync(lifetime.Token);
            await reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Check(root.Children.Count == 0 || !cache.TryGet(photo, out _), "A blocked image was prematurely reported ready.");
            using var foreground = new CancellationTokenSource();
            var selectedWhileLoading = cache.LoadAsync(photo, foreground.Token);
            lifetime.Cancel(); await run;
            Check(reader.Reads == 1 && !reader.Cancelled, "Selecting a thread or stopping warming duplicated or cancelled its shared image read.");
            reader.Release.TrySetResult();
            await selectedWhileLoading.WaitAsync(TimeSpan.FromSeconds(3));
            Check(cache.TryGet(photo, out var bitmap) && bitmap.DecodePixelWidth == 840 && bitmap.DecodePixelHeight == 420,
                "Incoming photo did not finish decoding at the bounded preview resolution.");
            report.AppendLine($"PASS incoming photo begins loading without a selected thread; foreground joins one read and survives warming cancellation theme={theme}");

            foreach (var size in new (double? Width, double? Height)[] { (null, null), (220, 110), (160, 160) })
            {
                root.Children.Clear();
                var tile = new AttachmentImage(reader, photo, size.Width, size.Height);
                var realized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tile.Loaded += (_, _) => realized.TrySetResult();
                var frame = new Border { Width = 460, Padding = new Thickness(20), RequestedTheme = theme,
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 25, 25, 25) : Microsoft.UI.Colors.White), Child = tile };
                root.Children.Add(frame); root.UpdateLayout();
                // Observe the actual realization event, without waiting for a read/decode after that event.
                await realized.Task.WaitAsync(TimeSpan.FromSeconds(2)); root.UpdateLayout();
                var image = PixelImages(tile).Single();
                Check(ReferenceEquals(image.Source, bitmap) && reader.Reads == 1 && image.Opacity == 1,
                    $"A warmed tile was not ready on realization: loaded={tile.IsLoaded} decoded={image.Source is BitmapImage} same={ReferenceEquals(image.Source, bitmap)} reads={reader.Reads} opacity={image.Opacity} size={size.Width}x{size.Height}.");
                if (size.Width is null) await SaveRecoveryAsync(frame, $"incoming-photo-{theme.ToString().ToLowerInvariant()}.png");
            }
            report.AppendLine($"PASS first realization of incoming photo, stack and gallery uses the prepared bitmap immediately with no extra download or fade theme={theme}");

            // A reel shared while the app was closed, hours old, named by a provider's catch-up: its card draws the still
            // prepared for it the moment it is realized, rather than after its conversation opens.
            var portrait = await InstagramCardLayoutProbeChecks.MakeImageAsync(1080, 1920);
            var reel = new MessageAttachment("Synthetic reel", "img", "image/png", portrait.Length, false, false, false, "synthetic-reel",
                Width: 1080, Height: 1920, Link: "https://www.instagram.com/reel/synthetic/", Play: true);
            var reelMessage = message with { Id = "reel", Timestamp = DateTimeOffset.UtcNow.AddHours(-3), Attachments = [reel] };
            var reelReader = new IncomingReader(portrait);
            reelReader.Release.TrySetResult();
            var reelCache = AttachmentPreviews.For(reelReader);
            var reelWarmer = new IncomingPhotos(new IncomingPeek(reelMessage), async (attachment, token) => { await reelCache.LoadAsync(attachment, token); });
            using (var reelLifetime = new CancellationTokenSource())
            {
                var reelRun = reelWarmer.RunAsync(reelLifetime.Token);
                reelWarmer.OfferCaughtUp(reelMessage.ChatId, [reelMessage.Id]);
                var waited = System.Diagnostics.Stopwatch.StartNew();
                while (!reelCache.TryGet(reel, out _) && waited.ElapsedMilliseconds < 3000) await Task.Delay(20);
                reelLifetime.Cancel(); await reelRun;
            }
            Check(reelCache.TryGet(reel, out var still) && reelReader.Reads == 1, $"A reel named by a catch-up was not prepared ahead: reads={reelReader.Reads}.");
            root.Children.Clear();
            var reelCard = new AttachmentImage(reelReader, reel) { HorizontalAlignment = HorizontalAlignment.Left };
            var reelRealized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reelCard.Loaded += (_, _) => reelRealized.TrySetResult();
            var reelFrame = new Border { Width = 360, Padding = new Thickness(20), RequestedTheme = theme,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 25, 25, 25) : Microsoft.UI.Colors.White), Child = reelCard };
            root.Children.Add(reelFrame); root.UpdateLayout();
            await reelRealized.Task.WaitAsync(TimeSpan.FromSeconds(2)); root.UpdateLayout();
            var reelImage = PixelImages(reelCard).Single();
            Check(ReferenceEquals(reelImage.Source, still) && reelReader.Reads == 1 && reelImage.Opacity == 1 && reelCard.ProbePlayBadgeVisible,
                $"A prepared reel card was not ready on realization: same={ReferenceEquals(reelImage.Source, still)} reads={reelReader.Reads} opacity={reelImage.Opacity} badge={reelCard.ProbePlayBadgeVisible}.");
            await SaveRecoveryAsync(reelFrame, $"incoming-reel-{theme.ToString().ToLowerInvariant()}.png");
            report.AppendLine($"PASS a reel card a catch-up named draws its prepared still on first realization with no extra read or fade theme={theme}");
            root.Children.Clear();

            var profile = "synthetic-one";
            var epochs = new ProfileEpochs(_ => Task.FromResult<string?>(profile));
            cache.Scope(epochs.FollowAsync);
            await cache.CheckScopeAsync(default);
            Check(!cache.TryGet(photo, out _), "Changing profile reused an incoming photo from another account.");
            await cache.LoadAsync(photo, default);
            profile = "synthetic-two";
            await cache.CheckScopeAsync(default);
            Check(!cache.TryGet(photo, out _), "A second profile inherited the prepared preview.");
            // Another account read elsewhere and then this one again: the same profile, but the cache's epoch ended, so nothing read under it is kept.
            await cache.LoadAsync(photo, default);
            Check(cache.TryGet(photo, out _), "The incoming preview was not kept under its own profile.");
            profile = "synthetic-three";
            await epochs.FollowAsync();
            profile = "synthetic-two";
            await cache.CheckScopeAsync(default);
            Check(!cache.TryGet(photo, out _), "A preview read before the account changed and came back was kept.");
            report.AppendLine($"PASS incoming preview cache clears across profile changes theme={theme}");
            rig.Close(root);
        }

        // A photo a phone took upright is stored sideways with an EXIF turn. Its preview is decoded upright, not squeezed into
        // the stored shape, where a portrait photo would draw as a squashed landscape in its tall tile.
        var turned = await MakeTurnedJpegAsync(1600, 800);
        var upright = new MessageAttachment("Synthetic", "img", "image/jpeg", turned.Length, false, false, false, "synthetic-turned",
            Width: 800, Height: 1600);
        var turnedReader = new IncomingReader(turned);
        turnedReader.Release.TrySetResult();
        var turnedCache = AttachmentPreviews.For(turnedReader);
        await turnedCache.LoadAsync(upright, default);
        Check(turnedCache.TryGet(upright, out var uprightBitmap), "A photo stored turned was not decoded.");
        // Drawn at its decoded size, the picture shows the shape it was decoded in.
        var natural = new Image { Source = uprightBitmap, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Clear(); root.Children.Add(natural); root.UpdateLayout();
        var drawnAt = System.Diagnostics.Stopwatch.StartNew();
        while (natural.ActualWidth == 0 && drawnAt.ElapsedMilliseconds < 2000) { await Task.Delay(20); root.UpdateLayout(); }
        Check(natural.ActualWidth > 0 && Math.Abs(natural.ActualHeight / natural.ActualWidth - 2) < 0.05,
            $"A photo stored turned was squeezed into its stored shape: asked {uprightBitmap!.DecodePixelWidth}x{uprightBitmap.DecodePixelHeight}, " +
            $"drawn {natural.ActualWidth:0}x{natural.ActualHeight:0}.");
        root.Children.Clear();
        report.AppendLine("PASS a photo stored sideways with an EXIF turn is decoded upright for its preview");

        // A tiny preview being softened is turned and mirrored by its EXIF orientation as the full photo will be: MakeImageAsync's left edge is
        // cyan and its right edge green, so a mirror (2) puts green on the left, and a quarter turn (6) puts the cyan edge on top in a tall shape.
        static bool Cyan(byte[] pixels, int width, int x, int y) { var at = (y * width + x) * 4; return pixels[at] > 180 && pixels[at + 1] > 150 && pixels[at + 2] < 120; }
        static bool Green(byte[] pixels, int width, int x, int y) { var at = (y * width + x) * 4; return pixels[at] < 150 && pixels[at + 1] > 150 && pixels[at + 2] < 150; }
        foreach (var (orientation, shownWidth, shownHeight, first) in new[] { ((ushort)2, 64, 48, "green on the left"), ((ushort)6, 48, 64, "cyan on top") })
        {
            var tiny = await MakeTurnedJpegAsync(64, 48, orientation);
            using var tinyStream = new MemoryStream(tiny, writable: false).AsRandomAccessStream();
            var (w, h, pixels) = await AttachmentPreviews.SoftenedPixelsAsync(await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(tinyStream));
            var shown = orientation == 2 ? Green(pixels, w, 2, h / 2) && Cyan(pixels, w, w - 3, h / 2) : Cyan(pixels, w, w / 2, 2);
            Check(w == shownWidth && h == shownHeight && shown, $"A tiny preview tagged {orientation} was not softened as shown: {w}x{h}, {first} {shown}.");
        }
        report.AppendLine("PASS a tiny preview with a mirror or turn in its EXIF is softened the way it is shown");

        // A gallery tile that opens while the conversation's full preview of the same photo is still decoding waits for it, and decodes its own when that
        // preview is less sharp than the tile: a 1600 x 400 photo turned upright keeps 160 x 640 for its preview, where its 152-point square tile
        // covers 304 x 1216.
        var wide = await MakeTurnedJpegAsync(1600, 400);
        var wideAttachment = new MessageAttachment("Synthetic", "img", "image/jpeg", wide.Length, false, false, false, "synthetic-wide-turned", Width: 400, Height: 1600);
        var wideReader = new IncomingReader(wide);
        var wideCache = AttachmentPreviews.For(wideReader);
        var fullLoad = wideCache.LoadAsync(wideAttachment, default);
        var tileLoad = wideCache.Within(152, 152, cover: true).LoadAsync(wideAttachment, default);
        wideReader.Release.TrySetResult();
        var (wideFull, wideTile) = (await fullLoad, await tileLoad);
        Check(wideFull.DecodePixelWidth == 160 && wideFull.DecodePixelHeight == 640 && wideTile.DecodePixelWidth == 304 && wideTile.DecodePixelHeight == 1216,
            $"A tile opened during a less sharp full preview's decode drew it: full {wideFull.DecodePixelWidth}x{wideFull.DecodePixelHeight}, " +
            $"tile {wideTile.DecodePixelWidth}x{wideTile.DecodePixelHeight}.");
        report.AppendLine("PASS a gallery tile opened while a less sharp full preview decodes draws its own, sharper decode");

        var blocked = new IncomingReader(png);
        var prepared = AttachmentPreviews.For(blocked);
        var scope = "synthetic-before";
        var scopes = new ProfileEpochs(_ => Task.FromResult<string?>(scope));
        prepared.Scope(scopes.FollowAsync);
        var pendingPhoto = new MessageAttachment("Synthetic", "img", "image/png", png.Length, false, false, false, "synthetic-cancelled");
        var pending = prepared.LoadAsync(pendingPhoto, default);
        await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // Another account, read elsewhere while the image loads, and then the first again: the load began under an epoch that ended.
        scope = "synthetic-after";
        await scopes.FollowAsync();
        scope = "synthetic-before";
        await prepared.CheckScopeAsync(default);
        try { await pending; throw new InvalidOperationException("An old profile's image load was not cancelled."); }
        catch (OperationCanceledException) { }
        Check(blocked.Cancelled && !prepared.TryGet(pendingPhoto, out _), "An old profile committed its in-flight image into the new preview cache.");
        report.AppendLine("PASS a profile change, even back to the same profile, cancels an in-flight incoming image and prevents a stale cache commit");
    }

    // A Google photo arriving in an open conversation: first with nothing (the phone is downloading it), then a tiny
    // preview with its real size, then in full under a new id. One tile throughout: it grows once, softens the preview,
    // and fades the full picture in over it, never box, blocks, empty box again, then a fade from dark.
    private async Task ExtraCaseIncomingUpgradeAsync()
    {
        var root = ProbeRoot;
        var thumbnail = await InstagramCardLayoutProbeChecks.MakeImageAsync(48, 36);
        var full = await InstagramCardLayoutProbeChecks.MakeImageAsync(1600, 1200);
        var reader = new UpgradeReader(thumbnail, full);
        var waiting = new MessageAttachment("Synthetic", "img", "image/jpeg", null, false, false, false, "synthetic-upgrade-wait", Availability: "downloading");
        var preview = waiting with { Id = "synthetic-upgrade-preview", SourceUrl = "synthetic:preview", Width = 1600, Height = 1200, Availability = "preview" };
        var arrived = preview with { Id = "synthetic-upgrade-full", SourceUrl = null, Availability = null };
        root.Children.Clear();
        var tile = new AttachmentImage(reader, waiting);
        var realized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tile.Loaded += (_, _) => realized.TrySetResult();
        var frame = new Border { Width = 480, Padding = new Thickness(20), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Child = tile };
        root.Children.Add(frame); root.UpdateLayout();
        await realized.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitIncomingAsync(() => reader.Waiting is not null);
        root.UpdateLayout();
        var image = PixelImages(tile).Single();
        Check(Math.Abs(image.Width - 320) < 0.5 && Math.Abs(image.Height - 240) < 0.5 && tile.ProbeRingVisible && image.Source is null,
            $"A photo the phone is still downloading did not wait in the fallback footprint with a ring: {image.Width}x{image.Height} ring={tile.ProbeRingVisible}.");

        tile.UpdateAttachment(preview);
        await WaitIncomingAsync(() => image.Source is BitmapImage);
        root.UpdateLayout();
        var softened = (BitmapImage)image.Source!;
        Check(reader.WaitCancelled && Math.Abs(image.Width - 420) < 0.5 && Math.Abs(image.Height - 315) < 0.5 &&
            softened.DecodePixelWidth == 64 && softened.DecodePixelHeight == 48,
            $"The preview did not take the photo's footprint in place and soften: cancelled={reader.WaitCancelled} {image.Width}x{image.Height} decoded={softened.DecodePixelWidth}x{softened.DecodePixelHeight}.");
        report.AppendLine("PASS an arriving Google photo grows once in place to its real size and shows its tiny preview softened");

        tile.UpdateAttachment(arrived);
        await WaitIncomingAsync(() => image.Source is BitmapImage { DecodePixelWidth: 840 });
        Check(PixelImages(tile).Single() == image && tile.ProbeShowsReplaced == Motion.Enabled && !tile.ProbeRingVisible,
            $"The full photo did not fade in over its preview in the same tile: replaced={tile.ProbeShowsReplaced} motion={Motion.Enabled}.");
        await Task.Delay(400);
        Check(!tile.ProbeShowsReplaced && Math.Abs(image.Width - 420) < 0.5 && reader.FullReads == 1 && reader.ThumbnailReads == 1,
            $"The replaced preview stayed behind the full photo, or a picture was read twice: replaced={tile.ProbeShowsReplaced} full={reader.FullReads} preview={reader.ThumbnailReads}.");
        report.AppendLine("PASS the full photo fades in over the softened preview in the same tile, which then lets the preview go");
        root.Children.Clear();
        await ExtraCaseNotYetAsync();

        static async Task WaitIncomingAsync(Func<bool> ready)
        {
            var began = System.Diagnostics.Stopwatch.StartNew();
            while (!ready() && began.ElapsedMilliseconds < 4000) await Task.Delay(20);
            Check(ready(), "An arriving photo did not reach the expected state.");
        }
    }

    // A picture asked for before its provider had handed out its message: Instagram's reel card in the conversation opened
    // at launch can be told "unavailable" in 32 ms, which would lose its picture for the whole session. It waits quietly in
    // its footprint and loads once its conversation is read (MediaNews); only one asked for after that is gone.
    private async Task ExtraCaseNotYetAsync()
    {
        var root = ProbeRoot;
        var png = await InstagramCardLayoutProbeChecks.MakeImageAsync(800, 600);
        App.Ports.MediaNews.Forget();
        const string chat = "google-direct:synthetic-not-yet", message = "google-direct:synthetic-not-yet-message";
        var reader = new NotYetReader(png);
        var photo = new MessageAttachment("Synthetic", "img", "image/png", png.Length, false, false, false, "google-media:synthetic-not-yet",
            Width: 800, Height: 600);
        var gone = 0;
        var tile = new AttachmentImage(reader, photo) { Origin = (chat, [message]) };
        tile.MediaGone += (_, _) => gone++;
        Show(tile);
        await WaitNotYetAsync(() => reader.Refused >= 1 && tile.ProbeNotYet, "the first read was not refused");
        root.UpdateLayout();
        var image = PixelImages(tile).Single();
        var footprint = (image.ActualWidth, image.ActualHeight);
        Check(!tile.ProbeGone && !tile.ProbeStatusVisible && !tile.ProbeRetryVisible && gone == 0 && image.Source is null && footprint.ActualHeight > 100,
            $"A picture not handed out yet did not wait quietly in its footprint: gone={tile.ProbeGone} status={tile.ProbeStatusVisible} retry={tile.ProbeRetryVisible} raised={gone} height={footprint.ActualHeight}.");
        // Its conversation is read: the helper hands the message out and now knows the picture. Well inside the tile's own
        // first retry (3 s), so it is the reading that brought it.
        reader.Known = true;
        var read = System.Diagnostics.Stopwatch.StartNew();
        App.Ports.MediaNews.Read(chat, [message]);
        await WaitNotYetAsync(() => image.Source is BitmapImage, "the picture did not load after its conversation was read");
        root.UpdateLayout();
        Check(read.ElapsedMilliseconds < 2500 && !tile.ProbeNotYet && gone == 0 && !tile.ProbeStatusVisible &&
            Math.Abs(image.ActualHeight - footprint.ActualHeight) < 1 && Math.Abs(image.ActualWidth - footprint.ActualWidth) < 1,
            $"A waiting picture did not arrive in place when its message was handed out: ms={read.ElapsedMilliseconds} raised={gone} {image.ActualWidth}x{image.ActualHeight}.");
        report.AppendLine("PASS a picture asked for before its message was handed out waits quietly in its footprint and loads in place when its conversation is read");

        // Asked after its message was handed out, "unavailable" is final: gone, naming its own service, no Retry, and the
        // one event a gallery takes a tile out for.
        const string lostMessage = "google-direct:synthetic-gone-message";
        App.Ports.MediaNews.Read(chat, [lostMessage]);
        var lost = new NotYetReader(png);
        var lostTile = new AttachmentImage(lost, photo with { Id = "google-media:synthetic-gone" }) { Origin = (chat, [lostMessage]) };
        var lostRaised = 0;
        lostTile.MediaGone += (_, _) => lostRaised++;
        Show(lostTile);
        await WaitNotYetAsync(() => lostTile.ProbeGone, "a picture refused after its message was handed out was not gone");
        Check(lostRaised == 1 && lostTile.ProbeStatusVisible && !lostTile.ProbeRetryVisible &&
            lostTile.ProbeStatusText == "This photo is no longer stored by Google Messages.",
            $"A gone picture did not say so plainly: raised={lostRaised} status={lostTile.ProbeStatusVisible} retry={lostTile.ProbeRetryVisible} words={lostTile.ProbeStatusText}.");
        report.AppendLine("PASS a picture refused after its message was handed out is gone, names its own service and offers no Retry");

        // A reel card not handed out yet keeps its picture area open, so nothing moves when the picture comes.
        var portrait = await InstagramCardLayoutProbeChecks.MakeImageAsync(1080, 1920);
        const string cardChat = "instagram:synthetic-not-yet", cardMessage = "instagram:synthetic-not-yet-reel";
        var cardReader = new NotYetReader(portrait);
        var reel = new MessageAttachment("Synthetic reel", "img", "image/png", portrait.Length, false, false, false, "instagram-media:synthetic-not-yet-reel",
            Width: 1080, Height: 1920, Link: "https://www.instagram.com/reel/synthetic-not-yet/", Play: true);
        var card = new AttachmentImage(cardReader, reel) { Origin = (cardChat, [cardMessage]), HorizontalAlignment = HorizontalAlignment.Left };
        Show(card, 360);
        await WaitNotYetAsync(() => cardReader.Refused >= 1 && card.ProbeNotYet, "the reel card's first read was not refused");
        root.UpdateLayout();
        var waitingHeight = card.ActualHeight;
        Check(card.ProbeLinkPictureVisible && !card.ProbeStatusVisible && !card.ProbeRetryVisible && card.ProbePlayBadgeVisible,
            $"A reel card not handed out yet folded or flagged its picture: area={card.ProbeLinkPictureVisible} status={card.ProbeStatusVisible} retry={card.ProbeRetryVisible}.");
        cardReader.Known = true;
        App.Ports.MediaNews.Read(cardChat, [cardMessage]);
        var cardImage = PixelImages(card).Single();
        await WaitNotYetAsync(() => cardImage.Source is BitmapImage, "the reel card's picture did not load after its conversation was read");
        root.UpdateLayout();
        Check(Math.Abs(card.ActualHeight - waitingHeight) < 1 && card.ProbeLinkPictureVisible,
            $"The reel card moved when its picture came: {waitingHeight:0} then {card.ActualHeight:0}.");
        await SaveRecoveryAsync((FrameworkElement)root.Children[0], "not-yet-reel.png");
        report.AppendLine("PASS a reel card not handed out yet keeps its picture area and fills it in place when its conversation is read");
        App.Ports.MediaNews.Forget();
        root.Children.Clear();

        void Show(AttachmentImage shown, double width = 480)
        {
            root.Children.Clear();
            root.Children.Add(new Border { Width = width, Padding = new Thickness(20), HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top, Child = shown });
            root.UpdateLayout();
        }
        static async Task WaitNotYetAsync(Func<bool> ready, string failure)
        {
            var began = System.Diagnostics.Stopwatch.StartNew();
            while (!ready() && began.ElapsedMilliseconds < 4000) await Task.Delay(20);
            Check(ready(), $"Not-yet picture: {failure}.");
        }
    }

    // A JPEG stored [width] x [height] whose EXIF orientation (6 unless said) turns it a quarter, as a phone's camera writes a photo
    // held upright.
    private static async Task<byte[]> MakeTurnedJpegAsync(int width, int height, ushort orientation = 6)
    {
        var png = await InstagramCardLayoutProbeChecks.MakeImageAsync(width, height);
        using var source = new MemoryStream(png).AsRandomAccessStream();
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(source);
        var pixels = (await decoder.GetPixelDataAsync()).DetachPixelData();
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.JpegEncoderId, stream);
        encoder.SetPixelData(decoder.BitmapPixelFormat, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.BitmapProperties.SetPropertiesAsync(new Windows.Graphics.Imaging.BitmapPropertySet
        {
            ["System.Photo.Orientation"] = new Windows.Graphics.Imaging.BitmapTypedValue(orientation, Windows.Foundation.PropertyType.UInt16),
        });
        await encoder.FlushAsync();
        var bytes = new byte[stream.Size];
        stream.Seek(0);
        using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    // Refuses as a helper does for a message it has not handed out yet, until it has.
    private sealed class NotYetReader(byte[] bytes) : IMediaReader
    {
        public volatile bool Known;
        public int Refused;
        public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (!Known) { Refused++; throw new InvalidOperationException("media_unavailable"); }
            return bytes;
        }
    }

    private sealed class UpgradeReader(byte[] thumbnail, byte[] full) : IMediaReader
    {
        public int ThumbnailReads, FullReads;
        public TaskCompletionSource? Waiting;
        public bool WaitCancelled;
        public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            if (attachment.Availability == "downloading")
            {
                // The phone has nothing yet: the read waits, as Google's does, until the tile asks for something else.
                Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
                try { await Waiting.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { WaitCancelled = true; throw; }
            }
            if (attachment.Availability == "preview") { ThumbnailReads++; return thumbnail; }
            FullReads++; return full;
        }
    }

    private sealed class IncomingPeek(ChatMessage message) : IMessagePeek
    {
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ChatMessage?>(chatId == message.ChatId && messageId == message.Id ? message : null);
        }
    }
    private sealed class IncomingReader(byte[] bytes) : IMediaReader
    {
        public int Reads;
        public bool Cancelled;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            Reads++; Started.TrySetResult();
            try { await Release.Task.WaitAsync(cancellationToken); return bytes; }
            catch (OperationCanceledException) { Cancelled = true; throw; }
        }
    }
}
