using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Views;

// A video whose network sent no still, in a conversation. It is the plain play button until a frame made from the video
// itself is ready, then the picture with the play mark over it, in the footprint the button already holds: the button is
// sized like the picture's tile, so the row does not move when the frame arrives. A frame that cannot be made, or a read
// that fails for a moment, leaves the button as it was and says nothing; the tile asks again the next time it is drawn.
//
// Only a tile that is on screen asks (Loaded to Unloaded), so scrolling past videos neither downloads nor decodes them
// beyond the ones drawn, and a tile that scrolls away stops waiting.
internal sealed class VideoStillTile : Grid
{
    private readonly IMediaReader reader;
    private readonly Button play;
    private MessageAttachment video;
    private CancellationTokenSource? loading;
    private bool shown;

    public VideoStillTile(IMediaReader reader, MessageAttachment video, Button play)
    {
        this.reader = reader; this.video = video; this.play = play;
        var size = MessageLink.Presentation.Services.ConversationReading.MediaSize(video.Width, video.Height);
        play.Width = size.Width; play.Height = size.Height;
        Children.Add(play);
        // A row drawn again (the list rebuilt it) finds the frame already decoded and shows it from the first frame,
        // as a photo does, rather than the play button for a moment first.
        var previews = AttachmentPreviews.For(reader);
        if (previews.ScopeRecentlyChecked && previews.TryGet(video, out _)) ShowPicture();
        Loaded += (_, _) => Begin();
        Unloaded += (_, _) => Stop();
    }

    // The same video refreshed in a reused row: the button opens it, and a picture already shown follows it.
    public void UpdateAttachment(MessageAttachment updated)
    {
        video = updated;
        play.Tag = updated;
        foreach (var still in Children.OfType<Grid>().SelectMany(tile => tile.Children.OfType<AttachmentImage>())) still.UpdateAttachment(updated);
        // A frame that couldn't be made from the earlier copy (not downloadable yet) is tried again from this one.
        if (!shown && loading is null && IsLoaded) Begin();
    }

    private void Begin()
    {
        if (shown || loading is not null) return;
        loading = new CancellationTokenSource();
        _ = LoadAsync(loading.Token);
    }

    private void Stop()
    {
        loading?.Cancel();
        loading?.Dispose();
        loading = null;
    }

    private async Task LoadAsync(CancellationToken token)
    {
        try
        {
            // Decoded into the tile cache first, so the picture below is drawn from it in the frame it is added in.
            await AttachmentPreviews.For(reader).LoadAsync(video, token);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception)
        {
            // Cancelled, or no frame: the play button stays. With no frame, a refreshed copy (UpdateAttachment) or the next load tries again.
            if (!token.IsCancellationRequested) Stop();
            return;
        }
        ShowPicture();
    }

    private void ShowPicture()
    {
        if (shown) return;
        var tile = new Grid();
        tile.Children.Add(new AttachmentImage(reader, video));
        tile.Children.Add(new SymbolIcon(Symbol.Play) { IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        shown = true;
        Children.Clear();
        Children.Add(tile);
    }
}
