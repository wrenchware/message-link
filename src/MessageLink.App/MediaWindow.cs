using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.Graphics;

namespace MessageLink.App;

// A media-only window; it never constructs a conversation, connects an account or marks anything read.
internal sealed partial class MediaWindow : Window
{
    private readonly MediaViewer viewer = new();
    private bool closing;
    private readonly OverlappedPresenter floating;
    private readonly RectInt32 workArea;
    private double? deferredRatio, currentAspect;
    public MediaWindow(Window owner)
    {
        Title = "Photo"; Content = viewer;
        // The frame subclass supplies the drag region; a XAML title bar reinstates native frame chrome.
        floating = (OverlappedPresenter)AppWindow.Presenter;
        floating.SetBorderAndTitleBar(false, false);
        floating.PreferredMinimumWidth = 380; floating.PreferredMinimumHeight = 220;
        InstallImageFrame();
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated && !closing)
                DispatcherQueue.TryEnqueue(() => { if (!closing) viewer.RestoreInputFocus(); });
        };
        if (owner.Content is FrameworkElement ownerRoot)
        {
            void FollowTheme(FrameworkElement sender, object args) => viewer.RequestedTheme = sender.ActualTheme;
            viewer.RequestedTheme = ownerRoot.ActualTheme;
            ownerRoot.ActualThemeChanged += FollowTheme;
            Closed += (_, _) => ownerRoot.ActualThemeChanged -= FollowTheme;
        }
        viewer.TransferOwner = App.Ports.CreateMediaTransfers(this);
        viewer.Dismissed += (_, _) => { if (!closing) Close(); };
        viewer.FullScreenRequested += (_, _) =>
        {
            monitorFullScreen = AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen;
            if (!monitorFullScreen) AppWindow.SetPresenter(floating);
            else AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            viewer.SetFullScreen(monitorFullScreen); RefreshImageFrame();
        };
        viewer.TransitionHidden += HideForTransition;
        viewer.CreateTransition = (source, sourceRect, plan) =>
        {
            var position = AppWindow.Position; var size = AppWindow.Size;
            return new CompositionPhotoTransition(frameHandle, source, sourceRect,
                new RectInt32(position.X, position.Y, size.Width, size.Height), plan, GetDpiForWindow(frameHandle) / 96f);
        };
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidPositionChange || args.DidSizeChange) viewer.CancelTransitionForPlacementChange();
        };
        viewer.ImageDimensionsChanged += (width, height) =>
        {
            if (closing) return;
            currentAspect = width / (double)height;
            // The decoded size can differ from what the provider reported, and the window follows it. Moving the
            // window while the photo is still growing into it would pull the landing out from under the animation,
            // so that resize waits for the transition to end.
            if (viewer.IsOpening) { deferredRatio = currentAspect; return; }
            if (AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen) SizeToImage(currentAspect.Value);
        };
        viewer.OpeningEnded += () =>
        {
            if (deferredRatio is not { } ratio) return;
            deferredRatio = null;
            if (!closing && AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen) SizeToImage(ratio);
        };
        Closed += (_, _) => { closing = true; RemoveImageFrame(); viewer.Close(); Content = null; };
        var area = workArea = DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.MoveAndResize(new RectInt32(area.X + area.Width / 8, area.Y + area.Height / 10, area.Width * 3 / 4, area.Height * 4 / 5));
        _ = new Services.OwnedWindowActivation(owner, this);
    }
    public async Task ShowAsync(MessageAttachment attachment, ConversationViewModel history, PhotoOpenOrigin? openFrom = null)
    {
        var aspect = PhotoOpenTransition.Aspect(attachment.Width, attachment.Height);
        SizeToImage(aspect);
        var chatId = history.ActiveChatId;
        viewer.HasEarlierPhotos = history.HasMore;
        viewer.EarlierPhotos = async () =>
        {
            if (history.ActiveChatId != chatId) return ([], false);
            await history.LoadOlderCommand.ExecuteAsync(null);
            if (history.ActiveChatId != chatId) return ([], false);
            return (ThreadPhotos.Collect(history.Messages.Select(m => m.Message)), history.HasMore);
        };
        currentAspect = aspect;
        // Worked out while the window is already at its final placement, so the growth lands on the photo rather
        // than on where the window used to be.
        var plan = PlanOpen(openFrom?.OnScreen, openFrom?.CropsToFill == true);
        if (plan is not null)
        {
            // Clipped away before the window is ever shown. A window's first frames are its bare surface, and a
            // black square the size of the thumbnail sitting on the thumbnail reads as the thumbnail blinking, so
            // the window contributes nothing until the viewer says the picture has been drawn.
            HideForTransition(true);
            // Closing re-measures the thumbnail: the conversation may have scrolled or the window moved since.
            viewer.PlanClose = () => openFrom!.Locate() is { } now ? PlanOpen(now, openFrom.CropsToFill) : null;
        }
        Activate();
        var photos = PhotoPresentation.IsPhoto(attachment) ? ThreadPhotos.Collect(history.Messages.Select(m => m.Message)) : [attachment];
        if (ThreadPhotos.IndexOf(photos, attachment) < 0 || attachment.IsSticker || !PhotoPresentation.IsPhoto(attachment))
        { photos = [attachment]; viewer.EarlierPhotos = null; viewer.HasEarlierPhotos = false; }
        await viewer.ShowAsync(attachment, photos, openFrom: plan is null ? null : openFrom, openPlan: plan);
    }
    // A photo picked in the gallery. The gallery stays open underneath, so its tile is still on screen to grow out
    // of and to shrink back onto — the same movement a photo opened from a conversation gets, and the reason closing
    // the photo lands back on the wall of pictures rather than on the conversation behind it.
    public async Task ShowAsync(PhotoGallerySelection selection, PhotoOpenOrigin? openFrom)
    {
        var attachment = selection.Attachment;
        var aspect = PhotoOpenTransition.Aspect(attachment.Width, attachment.Height);
        SizeToImage(aspect);
        currentAspect = aspect;
        viewer.HasEarlierPhotos = false;
        viewer.EarlierPhotos = null;
        var plan = PlanOpen(openFrom?.OnScreen, openFrom?.CropsToFill == true);
        if (plan is not null)
        {
            HideForTransition(true);
            // Re-measured on the way back: the gallery may have been scrolled while the photo was open.
            viewer.PlanClose = () => openFrom!.Locate() is { } now ? PlanOpen(now, openFrom.CropsToFill) : null;
        }
        Activate();
        await viewer.ShowAsync(attachment, selection.Photos, openFrom: plan is null ? null : openFrom, openPlan: plan);
    }

    // The window occupies its whole frame (the subclass gives WM_NCCALCSIZE no room), so its position and size are
    // also the surface the viewer lays the photo out in. Used for both directions: opening plans from the thumbnail
    // captured on click, closing from wherever that thumbnail is by then.
    private PhotoOpenPlan? PlanOpen(PhotoRect? thumbnail, bool cropsToFill)
    {
        if (thumbnail is not { } tile || closing || currentAspect is not { } aspect) return null;
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen) return null;
        var position = AppWindow.Position; var size = AppWindow.Size;
        return PhotoOpenTransition.Plan(tile, new PhotoRect(position.X, position.Y, size.Width, size.Height),
            GetDpiForWindow(frameHandle) / 96.0, aspect, cropsToFill);
    }
    private void SizeToImage(double ratio)
    {
        var height = workArea.Height * 4 / 5;
        var width = (int)(height * ratio);
        if (width > workArea.Width * 4 / 5) { width = workArea.Width * 4 / 5; height = (int)(width / ratio); }
        // Very narrow panoramas need enough room for desktop controls; keep those letterboxed.
        width = Math.Max(380, width); height = Math.Max(220, height);
        var target = new RectInt32(workArea.X + (workArea.Width - width) / 2, workArea.Y + (workArea.Height - height) / 2, width, height);
        var position = AppWindow.Position;
        var size = AppWindow.Size;
        if (position.X != target.X || position.Y != target.Y || size.Width != width || size.Height != height)
            AppWindow.MoveAndResize(target);
    }
}
