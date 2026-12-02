using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace MessageLink.App.Views;

public sealed partial class MediaViewer
{
    private readonly DispatcherTimer idleTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool controlsHidden, pointerOnControls;
    private FrameworkElement[] Overlays => [CounterOverlay, ToolbarOverlay, PreviousButton, NextButton];

    private void InitializeIdleControls()
    {
        Loaded += (_, _) => { idleTimer.Tick += IdleControls_Tick; if (current is not null) RevealControls(); };
        Unloaded += (_, _) => { idleTimer.Stop(); idleTimer.Tick -= IdleControls_Tick; pointerOnControls = false; };
        AddHandler(PointerMovedEvent, new PointerEventHandler((_, args) =>
        {
            var point = args.GetCurrentPoint(Surface).Position;
            pointerOnControls = Overlays.Any(element => element.Visibility == Visibility.Visible &&
                element.TransformToVisual(Surface).TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight)).Contains(point));
            RevealControls();
        }), true);
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => RevealControls()), true);
        AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => RevealControls()), true);
        AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => RevealControls()), true);
        PointerExited += (_, args) =>
        {
            var point = args.GetCurrentPoint(Surface).Position;
            if (point.X < 0 || point.Y < 0 || point.X > ActualWidth || point.Y > ActualHeight) pointerOnControls = false;
        };
        GotFocus += (_, _) => RevealControls();
    }

    // While a photo grows out of its thumbnail there is no chrome yet; it arrives once the photo lands, behind the
    // picture rather than over the growth. Held overlays stay out of the pointer's way too, so nothing can be
    // clicked before it is visible. controlsHidden stays false, so a pointer moving across the growth does not
    // start a fade of its own.
    private bool controlsHeld;

    private void HoldControlsForOpen()
    {
        controlsHidden = false; pointerOnControls = false; controlsHeld = true;
        idleTimer.Stop();
        foreach (var overlay in Overlays) { Motion.SetOpacity(overlay, 0); overlay.IsHitTestVisible = false; }
    }

    // Released as soon as the picture lands, whether or not the full-size copy has arrived: chrome the user cannot see
    // or click is no way to leave a photo that is still downloading.
    private void ReleaseControlsAfterOpen()
    {
        if (!controlsHeld) return;
        controlsHeld = false;
        foreach (var overlay in Overlays)
        {
            overlay.IsHitTestVisible = true;
            // The static value first, so the overlays are visible even when animations are off.
            Motion.SetOpacity(overlay, 1);
            Motion.FadeIn(overlay, 200);
        }
        RevealControls();
    }

    // The photo is about to shrink back to its thumbnail; the chrome goes first and quickly, so it is not caught
    // shrinking with the picture.
    private void HideControlsForClose()
    {
        idleTimer.Stop();
        controlsHidden = true; controlsHeld = false; pointerOnControls = false;
        foreach (var overlay in Overlays)
        {
            overlay.IsHitTestVisible = false;
            Motion.FadeTo(overlay, 0, 90);
        }
    }

    private void RevealControls()
    {
        SetControlsHidden(false);
        idleTimer.Stop();
        if (current is not null && IsLoaded) idleTimer.Start();
    }

    private void IdleControls_Tick(object? sender, object args)
    {
        if (current is null) { idleTimer.Stop(); return; }
        // Programmatic focus on Close should not pin the toolbar open; keyboard use should.
        var keyboardFocus = FocusManager.GetFocusedElement(XamlRoot) as Control;
        if (pointerOnControls || keyboardFocus?.FocusState == FocusState.Keyboard ||
            TransferOwner?.IsBusy == true || Status.Visibility == Visibility.Visible ||
            Photo.Visibility != Visibility.Visible) return;
        idleTimer.Stop();
        SetControlsHidden(true);
    }

    private void SetControlsHidden(bool hidden)
    {
        if (controlsHidden == hidden) return;
        controlsHidden = hidden;
        foreach (var overlay in Overlays)
        {
            overlay.IsHitTestVisible = !hidden;
            Motion.FadeTo(overlay, hidden ? 0 : 1, hidden ? 220 : 100);
        }
    }
}
