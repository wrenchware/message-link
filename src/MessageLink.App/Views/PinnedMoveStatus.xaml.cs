using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App.Views;

public sealed partial class PinnedMoveStatus : UserControl
{
    public PinnedMoveStatus() => InitializeComponent();

    public string Text => DropStatus.Text;

    public void Announce(string description)
    {
        if (DropStatus.Text == description) return;
        DropStatus.Text = description;
        var peer = FrameworkElementAutomationPeer.FromElement(DropStatus) ?? new TextBlockAutomationPeer(DropStatus);
        peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    public void Clear() => DropStatus.Text = string.Empty;
}
