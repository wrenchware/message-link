using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;
using Windows.System;
using Windows.UI.Core;

namespace MessageLink.App;

// Photos waiting in the composer. A click (or Enter or Space) opens one in the photo viewer, as a photo in the
// conversation opens; looking copies, fetches and sends nothing. Dragging one along the strip, Alt+Left and Alt+Right,
// or Move left and Move right in its menu put them in another order, and that order is the order they are sent in.
//
// The tiles never move. Each shows whichever photo is in its place, so a new order moves pictures between tiles that
// stay laid out where they are: nothing is rebuilt, nothing is measured again, and the composer does not change size.
// While a photo is dragged it follows the pointer and the photos it passes step aside on composition offsets, which
// layout never sees; when it is dropped the pictures change tiles and those offsets go back to nothing in the same
// frame, so every picture stays where it was drawn and only the dropped one glides the last few pixels into its place.
public sealed partial class ConversationView
{
    private const double StagedTileSize = 64, StagedDragThreshold = 6, StagedScrollEdge = 24, StagedScrollStep = 16;
    private const double StagedSlideMilliseconds = 160;
    private readonly List<StagedTile> stagedTiles = [];
    private StagedTile? draggedTile;
    private readonly StagedPhotoDrag stagedDrag = new(StagedDragThreshold);
    private StagedTile? pressedTile;
    private int dragFrom, dragTo;
    private double dragOffset;
    private bool stagedFocusOnReturn;

    private sealed class StagedTile(Grid root, Button open, Image picture, Button remove, ToolTip tip)
    {
        public Grid Root { get; } = root;
        public Button Open { get; } = open;
        public Image Picture { get; } = picture;
        public Button Remove { get; } = remove;
        public ToolTip Tip { get; } = tip;
        public AttachmentTransfers.DraftPreview? Preview { get; set; }
        // The offset this tile was last sent to, so a drag passing over it starts its step aside once, not per move.
        public double Shift { get; set; }
    }

    private double StagedPitch => StagedTileSize + StagedPhotoStrip.Spacing;

    private void InitializeStagedPhotos()
    {
        void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (closed) return;
            if (e.PropertyName == nameof(AttachmentTransfers.PhotoPreviews)) SyncStagedPhotos();
            else if (e.PropertyName == nameof(AttachmentTransfers.CanArrangePhotos))
            {
                // A send or a paste beginning mid-drag ends the drag where it started; the draft keeps its order.
                if (!Transfers.CanArrangePhotos) CancelStagedDrag();
                LabelStagedPhotos();
            }
        }
        Transfers.PropertyChanged += Changed;
        // Photos staged in a Messenger conversation belong to the account that staged them: the strip follows the account.
        void AccountChanged(object? sender, EventArgs e) { if (!closed) Transfers.AccountChanged(); }
        Composer.AccountChanged += AccountChanged;
        OnClose(() => { Transfers.PropertyChanged -= Changed; Composer.AccountChanged -= AccountChanged; draggedTile = null; pressedTile = null; stagedDrag.Reset(); });
        SyncStagedPhotos();
    }

    // One tile per staged photo, each showing the photo in its place. Tiles are added and taken away only at the end.
    private void SyncStagedPhotos()
    {
        // Anything else changing the photos (a paste finishing, a send, another conversation) ends a drag in progress
        // where it started. A drop has already let go of its tile by the time its own move arrives here.
        CancelStagedDrag();
        var previews = Transfers.PhotoPreviews;
        while (stagedTiles.Count > previews.Count)
        {
            var last = stagedTiles[^1];
            stagedTiles.RemoveAt(stagedTiles.Count - 1);
            StagedPhotoStrip.Children.Remove(last.Root);
        }
        while (stagedTiles.Count < previews.Count)
        {
            var tile = CreateStagedTile();
            stagedTiles.Add(tile);
            StagedPhotoStrip.Children.Add(tile.Root);
        }
        for (var i = 0; i < previews.Count; i++)
        {
            var tile = stagedTiles[i];
            tile.Preview = previews[i];
            // Set here rather than bound, so the picture changes tiles in this call, in step with the offsets a drop
            // clears straight after it.
            if (!ReferenceEquals(tile.Picture.Source, previews[i].Preview)) tile.Picture.Source = previews[i].Preview;
            if (tile.Tip.Content is StackPanel { Children: [TextBlock name, TextBlock detail] })
            { name.Text = previews[i].Name; detail.Text = previews[i].Detail; }
        }
        LabelStagedPhotos();
    }

    private void LabelStagedPhotos()
    {
        var movable = Transfers.CanArrangePhotos;
        for (var i = 0; i < stagedTiles.Count; i++)
        {
            if (stagedTiles[i].Preview is not { } preview) continue;
            var open = stagedTiles[i].Open;
            AutomationProperties.SetName(open, StagedPhotoOrder.TileName(preview.Name, i, stagedTiles.Count));
            AutomationProperties.SetHelpText(open, StagedPhotoOrder.TileHelp(preview.Viewable, movable));
            AutomationProperties.SetPositionInSet(open, i + 1);
            AutomationProperties.SetSizeOfSet(open, stagedTiles.Count);
        }
    }

    private StagedTile CreateStagedTile()
    {
        var root = (Grid)((DataTemplate)Resources["StagedPhotoTile"]).LoadContent();
        var open = (Button)root.Children[0];
        var tile = new StagedTile(root, open, (Image)open.Content, (Button)root.Children[1], (ToolTip)ToolTipService.GetToolTip(root));
        ElementCompositionPreview.SetIsTranslationEnabled(root, true);
        open.Click += (_, _) => { if (tile.Preview is { } preview) _ = OpenStagedAsync(preview.Id); };
        open.PreviewKeyDown += (_, e) => StagedPreviewKeyDown(tile, e);
        open.KeyDown += (_, e) => StagedKeyDown(tile, e);
        tile.Remove.Click += (_, _) => { if (draggedTile is null && tile.Preview is { } preview) Transfers.RemovePhoto(preview.Id); };
        root.ContextRequested += (_, e) => StagedContextRequested(tile, e);
        // Handled-too: the picture's button takes the press for its click, and the drag has to see it as well.
        root.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) => StagedPressed(tile, e)), true);
        root.AddHandler(PointerMovedEvent, new PointerEventHandler((_, e) => StagedMoved(e)), true);
        root.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, e) => StagedReleased(e)), true);
        root.AddHandler(PointerCanceledEvent, new PointerEventHandler((_, e) => StagedLost(e, byTile: true)), true);
        // Only the tile's own loss counts: the picture's button letting go of the pointer bubbles up to here as well.
        root.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, e) => StagedLost(e, ReferenceEquals(e.OriginalSource, root))), true);
        return tile;
    }

    private int IndexOfStaged(string id) => stagedTiles.FindIndex(tile => tile.Preview?.Id == id);

    // Opens the photo viewer on the staged photos, starting at this one. It grows out of its tile only when the tile's
    // thumbnail has the photo's own shape; otherwise it opens the way any photo does without a thumbnail to grow from.
    private async Task OpenStagedAsync(string id)
    {
        if (closed || draggedTile is not null || Transfers.IsBusy || Transfers.StagedForViewing(id) is not { } set) return;
        PhotoOpenOrigin? origin = null;
        if (IndexOfStaged(id) is var index and >= 0 && stagedTiles[index].Picture is { Source: BitmapImage bitmap } picture &&
            StagedPhotoOrder.MatchesAspect(bitmap.PixelWidth, bitmap.PixelHeight, set.Selected.Width, set.Selected.Height))
            origin = PhotoOpenOrigin.Capture(picture);
        await App.Ports.OpenStagedPhotosAsync(new PhotoGallerySelection(set.Selected, set.Photos), XamlRoot, origin, StagedViewerClosed);
    }

    // The viewer has closed. The window that owns it is activated again after this, and activation puts focus back on
    // whatever last had it, so the composer is focused once the window says it is active (IsWindowActive) as well as now.
    private void StagedViewerClosed()
    {
        if (closed) return;
        stagedFocusOnReturn = true;
        ComposeBox.Focus(FocusState.Programmatic);
    }
    private void FocusComposerAfterViewer()
    {
        if (!stagedFocusOnReturn) return;
        stagedFocusOnReturn = false;
        DispatcherQueue.TryEnqueue(() => { if (!closed) ComposeBox.Focus(FocusState.Programmatic); });
    }

    // Alt+Left and Alt+Right are read on the way down, before any keyboard accelerator is asked. The main window has its
    // own Alt+Left and Alt+Right (back and forward through opened conversations), and read in KeyDown the keys could reach
    // those first, going back a conversation instead of moving the photo. On a photo they are the photo's, also at either
    // end of the strip where it cannot go further.
    private void StagedPreviewKeyDown(StagedTile tile, KeyRoutedEventArgs e)
    {
        if (closed || tile.Preview is not { } preview || e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
        if ((InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & CoreVirtualKeyStates.Down) == 0) return;
        e.Handled = true;
        MoveStaged(preview.Id, e.Key == VirtualKey.Left ? -1 : 1, FocusState.Keyboard);
    }

    private void StagedKeyDown(StagedTile tile, KeyRoutedEventArgs e)
    {
        if (closed || tile.Preview is not { } preview) return;
        var index = stagedTiles.IndexOf(tile);
        switch (e.Key)
        {
            case VirtualKey.Escape when draggedTile is not null:
                e.Handled = true;
                CancelStagedDrag();
                break;
            // Tab reaches the strip once; the arrows go from picture to picture within it.
            case VirtualKey.Left or VirtualKey.Right:
                e.Handled = true;
                FocusStaged(index + (e.Key == VirtualKey.Left ? -1 : 1));
                break;
            case VirtualKey.Home or VirtualKey.End:
                e.Handled = true;
                FocusStaged(e.Key == VirtualKey.Home ? 0 : stagedTiles.Count - 1);
                break;
            case VirtualKey.Delete or VirtualKey.Back:
                e.Handled = true;
                RemoveStaged(preview.Id, FocusState.Keyboard);
                break;
        }
    }

    private void FocusStaged(int index)
    {
        if (index >= 0 && index < stagedTiles.Count) stagedTiles[index].Open.Focus(FocusState.Keyboard);
    }

    // One place along. The two photos trade tiles and slide past each other, focus goes with the one that moved, and a
    // screen reader hears where it now is.
    private bool MoveStaged(string id, int delta, FocusState focus)
    {
        var from = IndexOfStaged(id);
        var to = from + delta;
        if (closed || draggedTile is not null || from < 0 || to < 0 || to >= stagedTiles.Count || !Transfers.MovePhoto(id, to)) return false;
        var pitch = StagedPitch;
        var landed = stagedTiles[to];
        SetStagedShift(stagedTiles[from], (to - from) * pitch, animate: false);
        SetStagedShift(stagedTiles[from], 0, animate: true);
        SetStagedShift(landed, (from - to) * pitch, animate: false);
        SetStagedShift(landed, 0, animate: true);
        if (focus != FocusState.Unfocused) landed.Open.Focus(focus);
        AnnounceStaged(landed, to);
        return true;
    }

    // Removing from the keyboard keeps focus in the strip, on the photo that took this one's place, or goes to the
    // composer once none are left.
    private void RemoveStaged(string id, FocusState focus)
    {
        var index = IndexOfStaged(id);
        if (closed || draggedTile is not null || index < 0) return;
        Transfers.RemovePhoto(id);
        if (focus == FocusState.Unfocused || IndexOfStaged(id) >= 0) return;
        if (stagedTiles.Count > 0) stagedTiles[Math.Min(index, stagedTiles.Count - 1)].Open.Focus(focus);
        else ComposeBox.Focus(focus);
    }

    private void AnnounceStaged(StagedTile tile, int index)
    {
        var peer = FrameworkElementAutomationPeer.FromElement(tile.Open) ?? FrameworkElementAutomationPeer.CreatePeerForElement(tile.Open);
        peer?.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.ImportantMostRecent,
            StagedPhotoOrder.MovedAnnouncement(index, stagedTiles.Count), "StagedPhotoMoved");
    }

    // The same actions as the keys, for the mouse and for touch, which pans the strip rather than dragging a photo.
    private void StagedContextRequested(StagedTile tile, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        if (closed || draggedTile is not null || tile.Preview is not { } preview) return;
        var id = preview.Id;
        var index = stagedTiles.IndexOf(tile);
        var movable = Transfers.CanArrangePhotos;
        var menu = new MenuFlyout();
        void Add(string text, int glyph, string keys, bool enabled, Action run)
        {
            var item = new MenuFlyoutItem
            {
                Text = text, Icon = new FontIcon { Glyph = ((char)glyph).ToString() }, IsEnabled = enabled, KeyboardAcceleratorTextOverride = keys,
            };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        Add("View", 0xE7B3, "Enter", preview.Viewable && !Transfers.IsBusy, () => _ = OpenStagedAsync(id));
        Add("Move left", 0xE72B, "Alt+Left", movable && index > 0, () => MoveStaged(id, -1, FocusState.Programmatic));
        Add("Move right", 0xE72A, "Alt+Right", movable && index < stagedTiles.Count - 1, () => MoveStaged(id, 1, FocusState.Programmatic));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Remove", 0xE711, "Delete", !Transfers.IsBusy, () => RemoveStaged(id, FocusState.Unfocused));
        if (e.TryGetPosition(tile.Root, out var at)) menu.ShowAt(tile.Root, new FlyoutShowOptions { Position = at });
        else menu.ShowAt(tile.Root);
    }

    // A press on a picture becomes a drag once it has moved a few pixels along the strip; until then it is the click
    // that opens the photo. Mouse and pen only: a finger on the strip scrolls it.
    private void StagedPressed(StagedTile tile, PointerRoutedEventArgs e)
    {
        pressedTile = null; stagedDrag.Reset();
        if (closed || draggedTile is not null || !Transfers.CanArrangePhotos || e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        var point = e.GetCurrentPoint(StagedPhotoStrip);
        if (!point.Properties.IsLeftButtonPressed || IsWithin(e.OriginalSource as DependencyObject, tile.Remove, tile.Root)) return;
        pressedTile = tile;
        stagedDrag.Press(e.Pointer.PointerId, point.Position.X);
    }

    private static bool IsWithin(DependencyObject? element, DependencyObject ancestor, DependencyObject stop)
    {
        for (var at = element; at is not null && !ReferenceEquals(at, stop); at = VisualTreeHelper.GetParent(at))
            if (ReferenceEquals(at, ancestor)) return true;
        return false;
    }

    private void StagedMoved(PointerRoutedEventArgs e)
    {
        if (pressedTile is not { } tile) return;
        var point = e.GetCurrentPoint(StagedPhotoStrip);
        switch (stagedDrag.Move(e.Pointer.PointerId, point.Position.X, point.Properties.IsLeftButtonPressed))
        {
            case StagedDragStep.Begin:
                if (!BeginStagedDrag(tile)) { pressedTile = null; stagedDrag.Reset(); return; }
                // The picture's button took the pointer on the press. It gives it up here, so the release is not its
                // click, and the tile takes it, so the drag follows the pointer anywhere until the release. A tile that
                // cannot have it puts the photo straight back rather than leave a drag that no release would end.
                tile.Open.ReleasePointerCapture(e.Pointer);
                if (!tile.Root.CapturePointer(e.Pointer)) { CancelStagedDrag(); return; }
                stagedDrag.Began();
                break;
            case StagedDragStep.Drag:
                break;
            default:
                if (!stagedDrag.IsPressed) pressedTile = null;
                return;
        }
        e.Handled = true;
        DragStaged(stagedDrag.Offset(point.Position.X));
        ScrollStagedAtEdge(e);
    }

    private void StagedReleased(PointerRoutedEventArgs e)
    {
        if (pressedTile is not { } tile) return;
        var step = stagedDrag.Release(e.Pointer.PointerId);
        if (stagedDrag.IsPressed) return;
        pressedTile = null;
        if (step != StagedDragStep.Drop) return;
        e.Handled = true;
        EndStagedDrag(commit: true);
        tile.Root.ReleasePointerCapture(e.Pointer);
    }

    // The tile losing the pointer (another window, the system) puts the photo back. The picture's button letting go of
    // it is not that (StagedPhotoDrag.Lost): read as it, it would cancel every drop just before the release arrives.
    private void StagedLost(PointerRoutedEventArgs e, bool byTile)
    {
        if (pressedTile is null) return;
        var step = stagedDrag.Lost(e.Pointer.PointerId, byTile);
        if (stagedDrag.IsPressed) return;
        pressedTile = null;
        if (step == StagedDragStep.Cancel) EndStagedDrag(commit: false);
    }

    // Escape, or the photos changing under a drag: the photo goes back, and the rest of that press is not a drag.
    private void CancelStagedDrag()
    {
        var pressed = pressedTile;
        pressedTile = null; stagedDrag.Reset();
        EndStagedDrag(commit: false);
        pressed?.Root.ReleasePointerCaptures();
    }

    // With more photos than the strip shows, holding one near either end scrolls the strip under it.
    private void ScrollStagedAtEdge(PointerRoutedEventArgs e)
    {
        if (AttachmentPreview.ScrollableWidth <= 0) return;
        var x = e.GetCurrentPoint(AttachmentPreview).Position.X;
        var offset = AttachmentPreview.HorizontalOffset;
        if (x < StagedScrollEdge && offset > 0)
            AttachmentPreview.ChangeView(Math.Max(0, offset - StagedScrollStep), null, null, true);
        else if (x > AttachmentPreview.ViewportWidth - StagedScrollEdge && offset < AttachmentPreview.ScrollableWidth)
            AttachmentPreview.ChangeView(Math.Min(AttachmentPreview.ScrollableWidth, offset + StagedScrollStep), null, null, true);
    }

    private bool BeginStagedDrag(StagedTile tile)
    {
        var from = stagedTiles.IndexOf(tile);
        if (closed || draggedTile is not null || from < 0 || tile.Preview is null || !Transfers.CanArrangePhotos) return false;
        draggedTile = tile; dragFrom = dragTo = from; dragOffset = 0;
        foreach (var other in stagedTiles) Canvas.SetZIndex(other.Root, ReferenceEquals(other, tile) ? 1 : 0);
        // The name-and-size tooltip is set aside while the tile is carried: the pointer rests on it throughout, and a pause
        // mid-drag would open it over the strip.
        ToolTipService.SetToolTip(tile.Root, null);
        return true;
    }

    private void DragStaged(double dx)
    {
        if (draggedTile is not { } tile) return;
        var pitch = StagedPitch;
        dragOffset = StagedPhotoOrder.Clamp(dragFrom, dx, pitch, stagedTiles.Count);
        SetStagedShift(tile, dragOffset, animate: false);
        dragTo = StagedPhotoOrder.DropIndex(dragFrom, dragOffset, pitch, stagedTiles.Count);
        for (var i = 0; i < stagedTiles.Count; i++)
            if (i != dragFrom) SetStagedShift(stagedTiles[i], StagedPhotoOrder.Shift(i, dragFrom, dragTo, pitch), animate: true);
    }

    // Commit drops the photo where the drag says; otherwise, and when the draft could not take the move, every photo
    // glides back to its own tile and the order is as it was.
    private void EndStagedDrag(bool commit)
    {
        if (draggedTile is not { } tile) return;
        draggedTile = null;
        ToolTipService.SetToolTip(tile.Root, tile.Tip);
        var (from, to, offset, pitch) = (dragFrom, dragTo, dragOffset, StagedPitch);
        var moved = commit && to != from && tile.Preview is { } preview && Transfers.MovePhoto(preview.Id, to);
        if (!moved)
        {
            foreach (var each in stagedTiles) SetStagedShift(each, 0, animate: true);
            return;
        }
        // MovePhoto has already moved the pictures between tiles (SyncStagedPhotos). Each tile now shows the picture that
        // was drawn over it, so its offset simply goes; the dropped picture, now in the tile at `to`, starts where the
        // pointer let it go and settles into that tile.
        for (var i = 0; i < stagedTiles.Count; i++)
            if (i != to) SetStagedShift(stagedTiles[i], 0, animate: false);
        var landed = stagedTiles[to];
        Canvas.SetZIndex(tile.Root, 0); Canvas.SetZIndex(landed.Root, 1);
        SetStagedShift(landed, from * pitch + offset - to * pitch, animate: false);
        SetStagedShift(landed, 0, animate: true);
        AnnounceStaged(landed, to);
    }

    // Offsets are composition translation: drawn, never laid out, so the strip and the composer keep their size.
    // Animated from wherever the tile is drawn now, so a photo stepping aside and back again never jumps.
    private static void SetStagedShift(StagedTile tile, double x, bool animate)
    {
        var visual = ElementCompositionPreview.GetElementVisual(tile.Root);
        var target = new Vector3((float)x, 0, 0);
        if (!animate || !Motion.Enabled)
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", target);
            tile.Shift = x;
            return;
        }
        if (tile.Shift == x) return;
        tile.Shift = x;
        var compositor = visual.Compositor;
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.InsertExpressionKeyFrame(0f, "this.StartingValue");
        // The conversation's glide curve (Motion.Glide): a decelerate curve covers most of the distance in the first
        // frames, which reads as a jump.
        slide.InsertKeyFrame(1f, target, compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f)));
        slide.Duration = TimeSpan.FromMilliseconds(StagedSlideMilliseconds);
        visual.StartAnimation("Translation", slide);
    }

#if DEBUG
    // For the history probe: the tiles as laid out, the picture each shows, the offset each was last sent to, and the
    // drag and key paths the pointer and keyboard use.
    internal IReadOnlyList<FrameworkElement> ProbeStagedTiles => stagedTiles.Select(tile => (FrameworkElement)tile.Root).ToArray();
    internal IReadOnlyList<ImageSource?> ProbeStagedPictures => stagedTiles.Select(tile => tile.Picture.Source).ToArray();
    internal IReadOnlyList<double> ProbeStagedShifts => stagedTiles.Select(tile => tile.Shift).ToArray();
    internal FrameworkElement? ProbeStagedButton(int index) => index >= 0 && index < stagedTiles.Count ? stagedTiles[index].Open : null;
    internal bool ProbeBeginStagedDrag(int index, double dx)
    {
        if (index < 0 || index >= stagedTiles.Count || !BeginStagedDrag(stagedTiles[index])) return false;
        DragStaged(dx);
        return true;
    }
    internal int ProbeStagedDropIndex => draggedTile is null ? -1 : dragTo;
    internal void ProbeEndStagedDrag(bool commit) => EndStagedDrag(commit);
    internal bool ProbeMoveStaged(int index, int delta) =>
        index >= 0 && index < stagedTiles.Count && stagedTiles[index].Preview is { } preview && MoveStaged(preview.Id, delta, FocusState.Keyboard);
#endif
}
