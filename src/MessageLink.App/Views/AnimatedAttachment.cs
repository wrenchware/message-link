using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace MessageLink.App.Views;

// A GIF that plays by itself and loops, with no controls and no sound. Facebook delivers GIFs as short clips rather
// than GIF bytes, so this is a muted player. The still sits underneath: if the clip cannot be fetched or played, the
// picture is what remains, never an empty space. When the clip is asked for, waited for, called not yet or gone is its
// MediaTile's to decide, as for every picture; the clip has no status of its own, so it draws only the player.
internal sealed class AnimatedAttachment : Grid
{
    // The clip's frames are copied into a plain image, not drawn by a MediaPlayerElement. Windows' video presenter lays
    // the whole window out twice on every loop of the repeating list below (the history probe's gif part: 92 passes in
    // 47 loops; a bare MediaPlayerPresenter the same), and in a conversation that stalls the interface thread about 60
    // ms a loop: a 2.56 s clip logs `ui stalled` at exact multiples of its length. IsLoopingEnabled lays nothing out
    // but keeps about seven handles a loop (below). Copied frames lay nothing out, keep the handles flat over 47 loops,
    // and cost the thread about 0.4 ms each.
    private readonly Image view = new() { Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform };
    // Made when the tile draws the clip and disposed when it takes it away (a real unload). A player kept for the
    // control's life holds its decoder's frame pool and its media-session window after its row scrolls away or its
    // conversation closes, until a finalizer runs: six of them were found alive in a running copy whose native memory
    // was mostly blocks of 4-33 MB.
    private MediaPlayer? player;
    private FrameCopy? copying;
    internal static int LivePlayers;
#if DEBUG
    internal static long ProbeFramesShown => Interlocked.Read(ref FrameCopy.FramesShown);
#endif
    private IRandomAccessStream? stream;
    private MediaSource? source;
    private readonly MediaTile<IRandomAccessStream>? tile;
    private readonly string? mimeType;

    public AnimatedAttachment(MessageAttachment attachment)
    {
        MaxWidth = 320;
        CornerRadius = new CornerRadius(8);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, attachment.Name is { Length: > 0 } name ? name : "GIF");
        // Real gif bytes animate by themselves as an image; a clip needs its still underneath, so that something is
        // visible while it loads and if it never plays.
        var plays = attachment.MimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
        // The same still the incoming-photo warmer prepares (IncomingPhotos.ClipStill), so a prepared one is drawn at once.
        var still = plays && IncomingPhotos.ClipStill(attachment) is { } preview ? preview : attachment with { Type = "img" };
        Children.Add(new AttachmentImage(App.Ports.MediaReader, still));
        if (!plays) return;
        mimeType = attachment.MimeType;
        Children.Add(view);
        tile = new MediaTile<IRandomAccessStream>(attachment, () => AttachmentImage.RowOrigin(DataContext), App.Ports.MediaNews, false,
            new ClipDownloads(App.Ports.AttachmentBackend), TimeProvider.System, ProgressIndicator.Launched,
            MessageLink.App.Services.AppLog.Write);
        tile.PictureChanged += (clip, _) => { if (clip is null) StopPlayer(); else Play(clip); };
        // A Loaded that finds the clip still playing (Unloaded and Loaded around a hidden and shown window, IsLoaded true
        // throughout) follows the root it is in now: the player kept watching the one it started in, paused, for good.
        Loaded += (_, _) => { tile.Shown(); FollowHost(); };
        // WinUI raises Unloaded while re-parenting a row that stays on screen; only a real one takes the clip away (as
        // AttachmentImage does), which disposes the player.
        Unloaded += (_, _) => { if (!IsLoaded) tile.Hidden(); };
    }

    // The provider reports that it has recovered (MediaTile.ProviderRecovered): a clip still waiting for it asks again.
    public void RetryIfFailed() => tile?.ProviderRecovered();

    // The tile's picture source for a clip: the clip downloaded into memory, authenticated and bounded at two minutes, with
    // no plaintext temporary media file. Nothing is held: a clip is a few MB of video, and the decoded-picture cache is
    // bitmaps bounded by bytes, so each drawing of the row downloads it again. No account scope either:
    // the download asks the backend, which answers for the account it is signed in to.
    private sealed class ClipDownloads(IAttachmentBackend backend) : IPictureSource<IRandomAccessStream>
    {
        public bool TryGet(MessageAttachment attachment, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out IRandomAccessStream picture)
        {
            picture = null;
            return false;
        }
        public void Put(MessageAttachment attachment, IRandomAccessStream picture) { }
        public Task CheckScopeAsync(CancellationToken token) => Task.CompletedTask;
        public bool ScopeRecentlyChecked => true;
        public int Generation => 0;

        public async Task<IRandomAccessStream> LoadAsync(MessageAttachment attachment, CancellationToken token)
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
            request.CancelAfter(TimeSpan.FromMinutes(2));
            var memory = new InMemoryRandomAccessStream();
            try
            {
                // Cloned before the writing wrapper goes: disposing it disposes the memory stream under it.
                using var output = memory.AsStreamForWrite();
                await backend.CopyToAsync(attachment, output, request.Token);
                await output.FlushAsync(request.Token);
                request.Token.ThrowIfCancellationRequested();
                var clip = memory.CloneStream();
                clip.Seek(0);
                return clip;
            }
            finally { memory.Dispose(); }
        }
    }

    private void Play(IRandomAccessStream clip)
    {
        StopPlayer();
        stream = clip;
        MediaPlayer playing;
        try
        {
            source = MediaSource.CreateFromStream(clip, mimeType ?? "video/mp4");
            // Looped by a one-item list that repeats, not IsLoopingEnabled: drawing into an element, every
            // IsLoopingEnabled loop keeps about seven handles for good (two GIFs left open took the app from 2,000
            // handles to 10,900 in an hour, and a console player drawing to a composition surface lost 6.5 a loop that
            // no collection gave back). The repeating list holds flat.
            playing = new MediaPlayer { IsMuted = true, AutoPlay = false, IsVideoFrameServerEnabled = true };
            var looping = new MediaPlaybackList { AutoRepeatEnabled = true };
            looping.Items.Add(new MediaPlaybackItem(source));
            // Copied at the size the bubble is drawn at on this display: 320 px wide at 100 %, 800 at 250 %.
            var frames = new FrameCopy(DispatcherQueue, new SoftwareBitmapSource(), (int)Math.Ceiling(MaxWidth * (XamlRoot?.RasterizationScale ?? 1)));
            // A clip that cannot be played, or whose frames cannot be copied, leaves its still and stops.
            void Failed() => DispatcherQueue.TryEnqueue(() => { if (ReferenceEquals(player, playing)) StopPlayer(); });
            playing.MediaFailed += (_, _) => Failed();
            looping.ItemFailed += (_, _) => Failed();
            frames.Failed += Failed;
            playing.VideoFrameAvailable += frames.Available;
            player = playing;
            copying = frames;
            LivePlayers++;
            // Shown again for this clip: a failure before folds the player away, and nothing else unfolds it, so the
            // clip would play where nobody can see it and only the still would show.
            view.Visibility = Visibility.Visible;
            view.Source = frames.Shown;
            playing.Source = looping;
        }
        catch (Exception)
        {
            // The still underneath stays on screen.
            StopPlayer();
            return;
        }
        FollowHost();
    }

    // Hidden to the tray, the clip waits: each frame costs this thread a copy that nobody sees.
    private void FollowHost()
    {
        if (player is not { } playing) return;
        if (!ReferenceEquals(watchedRoot, XamlRoot))
        {
            if (watchedRoot is { } old) old.Changed -= HostChanged;
            watchedRoot = XamlRoot;
            if (watchedRoot is { } root) root.Changed += HostChanged;
        }
        if (watchedRoot?.IsHostVisible != false) playing.Play(); else playing.Pause();
    }

    private XamlRoot? watchedRoot;
    private void HostChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (player is not { } playing) return;
        if (sender.IsHostVisible) playing.Play(); else playing.Pause();
    }

    // Ends the player, its source and the clip's bytes; the still underneath is what shows.
    private void StopPlayer()
    {
        view.Visibility = Visibility.Collapsed;
        if (player is { } stopped)
        {
            player = null;
            LivePlayers--;
            if (watchedRoot is { } root) root.Changed -= HostChanged;
            watchedRoot = null;
            view.Source = null;
            if (copying is { } frames) { stopped.VideoFrameAvailable -= frames.Available; frames.Dispose(); }
            copying = null;
            stopped.Pause();
            stopped.Source = null;
            stopped.Dispose();
        }
        source?.Dispose(); source = null;
        stream?.Dispose(); stream = null;
    }

    // Each frame the player has ready is copied into a surface of its own, read back, and handed to the image on the interface
    // thread. One frame at a time: a frame that comes while the one before is still on its way is skipped, so a busy thread
    // shows a slower clip rather than a queue of old frames.
    private sealed class FrameCopy(Microsoft.UI.Dispatching.DispatcherQueue dispatcher, SoftwareBitmapSource shown, int widest) : IDisposable
    {
        private readonly object gate = new();
        // The copy is read back into one picture kept for the clip's life: a new bitmap every frame made the runtime collect
        // its whole heap about seven times a second (the history probe's gif part: 173 full collections in 25 s).
        private VideoFrame? target, picture;
        private bool busy, disposed;
        // Copies that failed in a row. One is let go: a reset graphics device (a driver update, docking, a remote session
        // reconnecting) fails the surfaces made before it, and new ones work. A second in a row stops the clip.
        private int failures;
#if DEBUG
        internal static long FramesShown;
#endif
        public SoftwareBitmapSource Shown => shown;
        public event Action? Failed;

        public async void Available(MediaPlayer sender, object args)
        {
            lock (gate)
            {
                if (busy || disposed) return;
                busy = true;
            }
            try
            {
                var session = sender.PlaybackSession;
                int width = (int)session.NaturalVideoWidth, height = (int)session.NaturalVideoHeight;
                if (width <= 0 || height <= 0) { Done(); return; }
                // A clip wider than the bubble is drawn is scaled down as it is copied.
                if (width > widest) { height = Math.Max(1, height * widest / width); width = widest; }
                target ??= VideoFrame.CreateAsDirect3D11SurfaceBacked(DirectXPixelFormat.B8G8R8A8UIntNormalized, width, height);
                var size = target.Direct3DSurface.Description;
                picture ??= new VideoFrame(BitmapPixelFormat.Bgra8, size.Width, size.Height, BitmapAlphaMode.Premultiplied);
                sender.CopyFrameToVideoSurface(target.Direct3DSurface, new Windows.Foundation.Rect(0, 0, size.Width, size.Height));
                await target.CopyToAsync(picture);
                failures = 0;
                var handed = picture;
                if (!dispatcher.TryEnqueue(async () =>
                {
                    try { if (!IsDisposed) await shown.SetBitmapAsync(handed.SoftwareBitmap); }
                    catch (Exception) { }
                    finally
                    {
#if DEBUG
                        Interlocked.Increment(ref FramesShown);
#endif
                        Done();
                    }
                })) Done();
            }
            catch (Exception failure)
            {
                if (IsDisposed) { Done(); return; }
                // Made again on the next frame, on whatever device the player has now.
                target?.Dispose(); target = null; picture?.Dispose(); picture = null;
                var stop = ++failures >= 2;
                if (stop) MessageLink.App.Services.AppLog.Write($"gif frames failed type={failure.GetType().Name} hresult=0x{failure.HResult:X8}");
                Done();
                if (stop) Failed?.Invoke();
            }
        }

        private bool IsDisposed { get { lock (gate) return disposed; } }

        // The surface goes once nothing is copying into it: now, or when the frame in flight finishes.
        private void Done()
        {
            lock (gate)
            {
                busy = false;
                if (disposed) { target?.Dispose(); target = null; picture?.Dispose(); picture = null; }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                if (!busy) { target?.Dispose(); target = null; picture?.Dispose(); picture = null; }
            }
            shown.Dispose();
        }
    }
}
