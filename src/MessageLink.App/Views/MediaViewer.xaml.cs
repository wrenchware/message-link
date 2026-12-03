using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Storage.Streams;

namespace MessageLink.App.Views;

public sealed partial class MediaViewer : UserControl
{
    private CancellationTokenSource? loading;
    // True only while a photo's bytes are still arriving. Decoding waits for the growth to land, so `loading` is still
    // set at landing even for a photo already on disk, and the notice would flash for the decode's length on slower PCs.
    private bool photoDownloading;
    private IRandomAccessStream? videoStream;
    private MediaSource? videoSource;
    private MessageAttachment? current;
    private IReadOnlyList<MessageAttachment> gallery = [];
    private int photoIndex;
    private bool syncingZoom, fetchingEarlier;
    private uint? panPointerId;
    private Windows.Foundation.Point panOrigin;
    private double panHorizontalOffset, panVerticalOffset;
    private bool fullScreen;
    private Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? surfaceClip;
    internal event Action<uint, uint>? ImageDimensionsChanged;
    internal void SetFullScreen(bool value) { EndOpen(fade: false); fullScreen = value; UpdateClip(); }
    private void UpdateClip()
    {
        if (Visibility == Visibility.Collapsed) return;
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Surface);
        if (surfaceClip is null)
        {
            surfaceClip = visual.Compositor.CreateRoundedRectangleGeometry();
            visual.Clip = visual.Compositor.CreateGeometricClip(surfaceClip);
        }
        surfaceClip.CornerRadius = new System.Numerics.Vector2(fullScreen ? 0 : 8);
        surfaceClip.Size = new System.Numerics.Vector2((float)ActualWidth, (float)ActualHeight);
    }
    internal MessageLink.App.Services.AttachmentTransfers? TransferOwner { get; set; }
    internal Func<Task<(MessageAttachment[] Photos, bool HasMore)>>? EarlierPhotos { get; set; }
    internal bool HasEarlierPhotos { get; set; }
    public event EventHandler? Dismissed;
    internal FrameworkElement TitleRegion => DragHandle;
    public event EventHandler? FullScreenRequested;
    internal void RestoreInputFocus() => CloseButton.Focus(FocusState.Programmatic);
    public MediaViewer()
    {
        InitializeComponent();
        InitializeIdleControls();
        Photo.DoubleTapped += (_, args) => { args.Handled = true; FullScreenRequested?.Invoke(this, EventArgs.Empty); };
        PhotoScroll.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(PhotoScroll_PointerWheelChanged), true);
        PhotoScroll.ViewChanged += (_, _) =>
        {
            syncingZoom = true; ZoomSlider.Value = PhotoScroll.ZoomFactor; syncingZoom = false;
        };
        SizeChanged += (_, _) =>
        {
            ZoomSlider.Width = Math.Clamp(ActualWidth - 240, 60, 140);
            PhotoCounter.Visibility = ActualWidth < 380 ? Visibility.Collapsed : Visibility.Visible;
            DragHandle.Width = ActualWidth < 360 ? 20 : 68;
            UpdateClip();
        };
        KeyDown += async (_, args) =>
        {
            if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is Slider) return;
            if (args.Key is Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right)
            { args.Handled = true; await NavigateAsync(args.Key == Windows.System.VirtualKey.Left ? -1 : 1); }
        };
        var menu = new MenuFlyout();
        var copy = new MenuFlyoutItem { Text = "Copy image", Icon = new SymbolIcon(Symbol.Copy) };
        copy.Click += async (_, _) =>
        {
            if (current is not { } photo || !MessageLink.Presentation.Services.PhotoPresentation.IsPhoto(photo)) return;
            var transfers = TransferOwner ?? App.Ports.AttachmentsFor(XamlRoot);
            await transfers.CopyImageAsync(photo);
            if (current == photo && !transfers.StatusIsAdvisory)
            { SaveStatus.Text = transfers.Status; SaveStatus.Visibility = Visibility.Visible; }
        };
        menu.Items.Add(copy); Photo.ContextFlyout = menu;
        Unloaded += (_, _) => { EndOpen(fade: false); Release(); };
    }
    public async Task ShowAsync(MessageAttachment attachment, IReadOnlyList<MessageAttachment>? photos = null, int? selectedIndex = null,
        PhotoOpenOrigin? openFrom = null, MessageLink.Presentation.Services.PhotoOpenPlan? openPlan = null)
    {
        var needsFocus = current is null;
        // Stepping through the gallery abandons an open still in flight: the growing stand-in belongs to the photo
        // being left behind, not to the one arriving.
        if (!needsFocus) { EndOpen(fade: false); PlanClose = null; }
        gallery = photos ?? [attachment];
        photoIndex = selectedIndex ?? Math.Max(0, MessageLink.Presentation.Services.ThreadPhotos.IndexOf(gallery, attachment));
        Release(); current = attachment;
        RevealControls();
        UpdateNavigation();
        Visibility = Visibility.Visible;
        Photo.Visibility = Visibility.Collapsed; Video.Visibility = Visibility.Collapsed;
        var isVideo = attachment.Type == "video" || attachment.MimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
        // Only the first photo of a viewer session grows out of a thumbnail, and only when the window could work out
        // exactly where that thumbnail was. Everything else opens without the growth.
        var opening = needsFocus && !isVideo && openFrom is { } from && openPlan is { } growth && BeginOpen(from, growth);
        if (opening) HoldControlsForOpen();
        else TransitionHidden?.Invoke(false);
        // The thumbnail already stands for the photo while the full-size copy decodes, so a loading notice over it
        // would be exactly the flash the transition exists to avoid.
        Status.Text = opening ? "" : "Loading media…";
        Status.Visibility = opening ? Visibility.Collapsed : Visibility.Visible;
        SaveStatus.Text = ""; SaveStatus.Visibility = Visibility.Collapsed;
        Focus(FocusState.Programmatic);
        if (needsFocus) DispatcherQueue.TryEnqueue(() => { if (current == attachment && Visibility == Visibility.Visible) CloseButton.Focus(FocusState.Programmatic); });
        SaveButton.IsEnabled = App.Ports.Attachments.CanSave(attachment);
        PhotoScroll.Visibility = ZoomControls.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;
        PreviousButton.Visibility = NextButton.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;
        PhotoScroll.ChangeView(0, 0, 1, true);
        FitPhoto();
        using var operation = new CancellationTokenSource(); loading = operation; photoDownloading = false;
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        long received = 0; var tries = 0;
        // A read the provider answers "not yet" (MediaAnswers.ViewerRetryDelay) asks again a few times, as the tile does, before
        // the viewer gives up; any other failure, and a cancel, end it at once.
        async Task<T> Retrying<T>(Func<Task<T>> read)
        {
            while (true)
            {
                try { return await read(); }
                catch (Exception failure) when (failure is not OperationCanceledException && !operation.IsCancellationRequested
                    && MessageLink.Presentation.Services.MediaAnswers.ViewerRetryDelay(failure, attachment.Id, tries) is { } delay)
                {
                    tries++;
                    await Task.Delay(delay, operation.Token);
                }
            }
        }
        try
        {
            if (isVideo)
            {
                // Authenticated, bounded download stays in memory; no plaintext temporary media file.
                videoStream = await Retrying(async () =>
                {
                    var stream = new InMemoryRandomAccessStream();
                    try
                    {
                        using (var output = stream.AsStreamForWrite())
                        {
                            try
                            {
                                await App.Ports.AttachmentBackend.CopyToAsync(attachment, output, operation.Token);
                                await output.FlushAsync(operation.Token);
                                operation.Token.ThrowIfCancellationRequested();
                                // Clone retains the underlying bytes after the managed adapter is disposed.
                                return stream.CloneStream();
                            }
                            // How far it got, read while the adapter is open and never in place of the failure: read
                            // after it has closed the stream, the size itself throws, and the log would name
                            // ObjectDisposedException for what is the copy's own failure.
                            catch { try { received = output.Position; } catch (Exception) { } throw; }
                        }
                    }
                    finally { stream.Dispose(); }
                });
                videoStream.Seek(0);
                videoSource = MediaSource.CreateFromStream(videoStream, attachment.MimeType ?? "video/mp4");
                Video.Source = videoSource; Video.Visibility = Visibility.Visible;
                // A GIF clip read whole saves from the host's copy from here on (MediaProxy), whatever its account's scope said at opening.
                SaveButton.IsEnabled = App.Ports.Attachments.CanSave(attachment);
                Video.MediaPlayer.MediaFailed += VideoFailed;
            }
            else
            {
                photoDownloading = true;
                byte[] bytes;
                try { bytes = await Retrying(() => App.Ports.MediaReader.ReadImageAsync(attachment, operation.Token)); }
                finally { if (ReferenceEquals(loading, operation)) photoDownloading = false; }
                received = bytes.LongLength;
                operation.Token.ThrowIfCancellationRequested();
                using var stream = new InMemoryRandomAccessStream();
                await Task.Run(async () =>
                {
                    operation.Token.ThrowIfCancellationRequested();
                    using var writer = new DataWriter(stream.GetOutputStreamAt(0));
                    writer.WriteBytes(bytes); await writer.StoreAsync();
                }, operation.Token);
                await WaitForGrowthAsync(operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 80_000_000)
                    throw new InvalidOperationException("Image too large.");
                // As shown, after its EXIF turn: BitmapImage turns the picture before scaling it to these (AttachmentPreviews).
                var (width, height) = (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
                var scale = Math.Min(1, Math.Min(3840.0 / width, 3840.0 / height));
                var bitmap = new BitmapImage { DecodePixelWidth = Math.Max(1, (int)(width * scale)), DecodePixelHeight = Math.Max(1, (int)(height * scale)) };
                stream.Seek(0); await bitmap.SetSourceAsync(stream);
                operation.Token.ThrowIfCancellationRequested();
                Photo.Source = bitmap;
                // A growth in flight is smaller than the photo, so showing the photo now would put it at full size
                // around a small copy of itself. It waits behind the stand-in and is revealed as that lands.
                if (HoldsPhotoBack) OpenPhotoReady();
                else Photo.Visibility = Visibility.Visible;
                ImageDimensionsChanged?.Invoke(width, height);
            }
            operation.Token.ThrowIfCancellationRequested();
            Status.Text = "";
            Status.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch (Exception failure)
        {
            if (operation.IsCancellationRequested) return;
            // Why a photo or video would not open: the line gives the provider, the kind of failure and how far it got.
            MessageLink.App.Services.AppLog.Write(MessageLink.App.Services.MediaViewerFailure.Line(isVideo, attachment.Id, failure, received, attachment.Size,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds, tries));
            // There is no full-size copy to land on, so the stand-in goes rather than sitting under an explanation
            // of why the photo it is standing in for never arrived.
            EndOpen(fade: false);
            Status.Text = "This media could not be opened. It may be unavailable, too large, or use an unsupported format. You can try saving it.";
            Status.Visibility = Visibility.Visible;
        }
        finally { if (ReferenceEquals(loading, operation)) loading = null; }
    }
    private void Release()
    {
        EndPan();
        idleTimer.Stop();
        loading?.Cancel(); loading = null;
        if (Video.MediaPlayer is { } player) { player.MediaFailed -= VideoFailed; player.Pause(); }
        Video.Source = null; videoSource?.Dispose(); videoSource = null;
        videoStream?.Dispose(); videoStream = null; Photo.Source = null;
        current = null;
    }
    // Leaving as the user asked: the photo shrinks back to its thumbnail where that is still possible, and the
    // window closes when it gets there. Otherwise it closes at once.
    public void Dismiss()
    {
        if (BeginClose()) return;
        Close();
    }
    public void Close()
    {
        EndOpen(fade: false);
        Release(); current = null; gallery = []; EarlierPhotos = null; HasEarlierPhotos = false;
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Surface).Clip = null;
        surfaceClip?.Dispose(); surfaceClip = null; ImageDimensionsChanged = null;
        TransferOwner = null; Visibility = Visibility.Collapsed; Dismissed?.Invoke(this, EventArgs.Empty);
    }
    private void VideoFailed(Windows.Media.Playback.MediaPlayer sender, Windows.Media.Playback.MediaPlayerFailedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, Video.MediaPlayer) && Visibility == Visibility.Visible)
            { Status.Text = "Windows could not play this video format. Try saving it and opening it in another player."; Status.Visibility = Visibility.Visible; }
        });
    }
    private void Close_Click(object sender, RoutedEventArgs args) => Dismiss();
    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; Dismiss(); }
    private async void Save_Click(object sender, RoutedEventArgs args)
    {
        if (current is not { } attachment) return;
        var transfers = TransferOwner ?? App.Ports.AttachmentsFor(XamlRoot);
        if (transfers.IsBusy) return;
        SaveButton.IsEnabled = false;
        SaveStatus.Text = ""; SaveStatus.Visibility = Visibility.Collapsed;
        try
        {
            await transfers.SaveAsync(attachment);
            if (current == attachment && !transfers.StatusIsAdvisory)
            { SaveStatus.Text = transfers.Status; SaveStatus.Visibility = Visibility.Visible; }
        }
        finally { if (current == attachment) SaveButton.IsEnabled = transfers.CanSave(attachment); }
    }
    private void FitPhoto()
    {
        PhotoFrame.Width = Math.Max(1, PhotoScroll.ActualWidth);
        PhotoFrame.Height = Math.Max(1, PhotoScroll.ActualHeight);
    }
    private void PhotoScroll_SizeChanged(object sender, SizeChangedEventArgs args)
    { FitPhoto(); PhotoScroll.ChangeView(0, 0, 1, true); }
    private void ZoomSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
    { if (!syncingZoom && PhotoScroll is not null) Zoom((float)args.NewValue / PhotoScroll.ZoomFactor, true); }
    private void Zoom(float factor, bool instant = false)
    {
        var next = Math.Clamp(PhotoScroll.ZoomFactor * factor, 1, 8);
        var ratio = next / PhotoScroll.ZoomFactor;
        PhotoScroll.ChangeView((PhotoScroll.HorizontalOffset + PhotoScroll.ViewportWidth / 2) * ratio - PhotoScroll.ViewportWidth / 2,
            (PhotoScroll.VerticalOffset + PhotoScroll.ViewportHeight / 2) * ratio - PhotoScroll.ViewportHeight / 2, next, instant);
    }
    private void PhotoScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        args.Handled = true;
        Zoom(args.GetCurrentPoint(PhotoScroll).Properties.MouseWheelDelta > 0 ? 1.25f : 0.8f);
    }
    private void PhotoScroll_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(PhotoScroll);
        if (panPointerId is not null || args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
            !point.Properties.IsLeftButtonPressed || PhotoScroll.ZoomFactor <= 1.001f) return;
        panPointerId = args.Pointer.PointerId;
        panOrigin = point.Position;
        panHorizontalOffset = PhotoScroll.HorizontalOffset;
        panVerticalOffset = PhotoScroll.VerticalOffset;
        PhotoScroll.CapturePointer(args.Pointer);
        args.Handled = true;
    }
    private void PhotoScroll_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (panPointerId != args.Pointer.PointerId) return;
        var point = args.GetCurrentPoint(PhotoScroll);
        if (!point.Properties.IsLeftButtonPressed) { EndPan(args.Pointer); return; }
        PhotoScroll.ChangeView(panHorizontalOffset - (point.Position.X - panOrigin.X),
            panVerticalOffset - (point.Position.Y - panOrigin.Y), null, true);
        args.Handled = true;
    }
    private void PhotoScroll_PointerReleased(object sender, PointerRoutedEventArgs args)
    { if (panPointerId == args.Pointer.PointerId) { EndPan(args.Pointer); args.Handled = true; } }
    private void PhotoScroll_PointerCanceled(object sender, PointerRoutedEventArgs args)
    { if (panPointerId == args.Pointer.PointerId) EndPan(args.Pointer); }
    private void PhotoScroll_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    { if (panPointerId == args.Pointer.PointerId) panPointerId = null; }
    private void EndPan(Microsoft.UI.Xaml.Input.Pointer? pointer)
    {
        if (pointer is not null) PhotoScroll.ReleasePointerCapture(pointer);
        panPointerId = null;
    }
    private void EndPan()
    {
        if (panPointerId is null) return;
        PhotoScroll.ReleasePointerCaptures();
        panPointerId = null;
    }
    private void UpdateNavigation()
    {
        PreviousButton.IsEnabled = !fetchingEarlier && (photoIndex > 0 || HasEarlierPhotos);
        NextButton.IsEnabled = photoIndex + 1 < gallery.Count;
        PhotoCounter.Text = gallery.Count > 0 ? $"{photoIndex + 1} / {gallery.Count}" : "";
    }
    private async Task NavigateAsync(int direction)
    {
        if (fetchingEarlier || current is not { } selected) return;
        if (direction < 0 && photoIndex == 0 && HasEarlierPhotos && EarlierPhotos is { } fetch)
        {
            fetchingEarlier = true; UpdateNavigation();
            try
            {
                var earlier = await fetch();
                if (current != selected || Visibility != Visibility.Visible) return;
                HasEarlierPhotos = earlier.HasMore;
                gallery = earlier.Photos;
                photoIndex = MessageLink.Presentation.Services.ThreadPhotos.IndexOf(gallery, selected);
                if (photoIndex < 0) { gallery = [selected]; photoIndex = 0; HasEarlierPhotos = false; }
                if (photoIndex == 0) { Status.Text = HasEarlierPhotos ? "No photos in this page. Check earlier messages with the left arrow." : "No earlier photos are available."; Status.Visibility = Visibility.Visible; }
            }
            catch (Exception) { if (current == selected) { Status.Text = "Earlier photos could not be loaded. Try again."; Status.Visibility = Visibility.Visible; } }
            finally { fetchingEarlier = false; UpdateNavigation(); }
        }
        if (current != selected) return;
        var next = photoIndex + direction;
        if (next >= 0 && next < gallery.Count) await ShowAsync(gallery[next], gallery, next);
    }
    private async void Previous_Click(object sender, RoutedEventArgs args) => await NavigateAsync(-1);
    private async void Next_Click(object sender, RoutedEventArgs args) => await NavigateAsync(1);
    private void FullScreen_Click(object sender, RoutedEventArgs args) => FullScreenRequested?.Invoke(this, EventArgs.Empty);
    private void FullScreen_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    { args.Handled = true; FullScreenRequested?.Invoke(this, EventArgs.Empty); }
}
