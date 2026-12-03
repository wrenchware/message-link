using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace MessageLink.App.Views;

// WinUI's ToolTipService uses the system's hover timing. These menu hints deliberately
// wait longer so they do not cover nearby choices as the pointer moves through the list.
internal sealed class DelayedToolTip
{
    private readonly FrameworkElement owner;
    private readonly ToolTip tip;
    private readonly DispatcherQueueTimer timer;
    private bool hovering;

    private DelayedToolTip(FrameworkElement owner, string text)
    {
        this.owner = owner;
        tip = new ToolTip { Content = text, Placement = Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Top };
        timer = owner.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1); timer.IsRepeating = false;
        owner.PointerEntered += (_, _) => Begin();
        owner.PointerExited += (_, e) =>
        {
            var point = e.GetCurrentPoint(owner).Position;
            if (point.X < 0 || point.Y < 0 || point.X >= owner.ActualWidth || point.Y >= owner.ActualHeight) Cancel("pointer_left");
        };
        owner.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Cancel("pressed")), true);
        owner.Unloaded += (_, _) => Cancel("unloaded");
        AutomationProperties.SetHelpText(owner, text);
    }

    internal static DelayedToolTip Attach(FrameworkElement owner, string text) => new(owner, text);
    // Tick is attached only while waiting: an attached handler keeps this hint and its owner alive for good
    // (ConversationView.OwnTimer).
    internal void Begin() { if (hovering) return; hovering = true; timer.Tick += Elapsed; timer.Start(); }
    internal void Cancel(string why = "caller")
    {
#if DEBUG
        ProbeLastCancel = why;
#endif
        hovering = false; Detach(); tip.IsOpen = false; ToolTipService.SetToolTip(owner, null);
    }
    private void Detach() { timer.Stop(); timer.Tick -= Elapsed; }
    private void Elapsed(DispatcherQueueTimer sender, object args)
    {
        Detach();
        if (!hovering || !owner.IsLoaded || owner.XamlRoot is null) return;
        // Associate it only after the delay. WinUI must own the tooltip's popup;
        // opening an unattached ToolTip can fail inside the native popup manager.
        ToolTipService.SetToolTip(owner, tip); tip.IsOpen = true;
    }
#if DEBUG
    internal bool IsOpen => tip.IsOpen;
    // Why the hint was last cancelled, for the merged probe's failure: the user's pointer, a press, or its menu closing.
    internal string ProbeLastCancel { get; private set; } = "none";
#endif
}
