using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// Settings → Messaging › Private reading: one switch per service, each applied as it is flipped. What it does and what still
// tells the service are said here rather than in Settings, which keeps to one line per setting.
internal sealed class PrivateReadingView : UserControl
{
    internal const string Title = "Private reading";

    internal PrivateReadingView(PrivateReading reading)
    {
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(Note("Read without sending read receipts or typing indicators on the services you choose. " +
            "Message Link marks conversations read on this PC only; their read status stays unchanged on the service."));
        var switches = new Dictionary<ReadService, ToggleSwitch>();
        foreach (var service in PrivateReading.All) content.Children.Add(ServiceRow(reading, service, switches));
        content.Children.Add(Note("Choosing Mark read in a notification, Send read receipt in a conversation's menu or /read " +
            "in the chat console still marks the conversation read on the service."));
        Content = content;
        // The choice can change while this is open: another device's change arrives, or a refused one (while the server is not known yet, every service is
        // private) is put back. The switches follow it, without taking it for a change made here.
        void Follow(object? sender, EventArgs args)
        {
            void Show()
            {
                foreach (var (service, toggle) in switches)
                    if (toggle.IsOn != reading.IsOn(service)) toggle.IsOn = reading.IsOn(service);
            }
            if (DispatcherQueue is { } queue && !queue.HasThreadAccess) queue.TryEnqueue(Show);
            else Show();
        }
        reading.Changed += Follow;
        Unloaded += (_, _) => reading.Changed -= Follow;
    }

    private static FrameworkElement ServiceRow(PrivateReading reading, ReadService service, Dictionary<ReadService, ToggleSwitch> switches)
    {
        var name = PrivateReading.Name(service);
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var badge = new ServiceBadge { Network = name, ShowAvatarHalo = false, Width = 20, Height = 20,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(badge, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var on = new ToggleSwitch { IsOn = reading.IsOn(service), OnContent = "", OffContent = "", MinWidth = 0, Width = 44, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(on, "Private reading for " + name);
        // Set is a no-op when the choice already is what the switch shows, which is how a switch moved by the choice itself (above) does not change it back.
        on.Toggled += (_, _) => reading.Set(service, on.IsOn);
        switches[service] = on;
        Grid.SetColumn(label, 1); Grid.SetColumn(on, 2);
        row.Children.Add(badge); row.Children.Add(label); row.Children.Add(on);
        return row;
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap,
        Style = ThemeResources.Style("CaptionTextBlockStyle"),
        Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush"),
    };
}
