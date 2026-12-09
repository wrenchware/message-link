using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using Windows.Foundation;

namespace MessageLink.App.Views;

/// <summary>
/// Something the person asked for that happened ("Saved to your contacts.", "Muted"), said in passing: a pill floated at the bottom of the window, centred
/// just above the composer when one shows, that fades out after two seconds. Nothing under it moves and clicks pass through it, so a confirmation never
/// takes the room of a warning. A problem is not said here: it stays in a closable bar until it has been read.
/// </summary>
public sealed partial class FloatingConfirmation : UserControl
{
    private static readonly TimeSpan Shown = TimeSpan.FromSeconds(2);
    private readonly Grid host;
    private readonly Func<Rect?> composer;
    private readonly DispatcherQueueTimer timer;

    private FloatingConfirmation(Grid host, Func<Rect?> composer)
    {
        InitializeComponent();
        this.host = host;
        this.composer = composer;
        timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = Shown;
        timer.IsRepeating = false;
        timer.Tick += Hide;
    }

    /// <summary>
    /// Gives <paramref name="host"/>'s window its confirmation, over all of the host. The host is the window's content or a panel directly inside it.
    /// <paramref name="composer"/>: where the composer's box is in the host, or null while none shows; the pill centres on it and sits just above it, so
    /// it never covers what is being typed.
    /// </summary>
    public static void Attach(Grid host, Func<Rect?> composer)
    {
        var pill = new FloatingConfirmation(host, composer);
        Canvas.SetZIndex(pill, 40);
        Grid.SetRowSpan(pill, Math.Max(1, host.RowDefinitions.Count));
        Grid.SetColumnSpan(pill, Math.Max(1, host.ColumnDefinitions.Count));
        host.Children.Add(pill);
        host.Loaded += (_, _) => { pill.timer.Tick -= pill.Hide; pill.timer.Tick += pill.Hide; };
        // Detached as well as stopped: a timer holds its Tick handler, and so the window, until the handler goes.
        host.Unloaded += (_, _) => { pill.timer.Stop(); pill.timer.Tick -= pill.Hide; };
    }

    /// <summary>Says <paramref name="message"/> in the window whose content <paramref name="root"/> is. A later one replaces it and starts its time again.</summary>
    public static void Show(XamlRoot? root, string message)
    {
        // Found among the window's own panels rather than kept in a table by XamlRoot: a XamlRoot's .NET wrapper is not one lasting object, so a
        // table keyed on it lost the pill.
        if (Find(root?.Content, levels: 2) is not { } pill) { AppLog.Write("confirmation shown=false why=no_pill"); return; }
        pill.Words.Text = message;
        pill.Margin = pill.composer() is { } box && box.Width > 0
            ? new Thickness(Math.Max(0, box.Left), 0, Math.Max(0, pill.host.ActualWidth - box.Right), Math.Max(0, pill.host.ActualHeight - box.Top) + 8)
            : new Thickness(16, 0, 16, 24);
        pill.Opacity = 1;
        pill.timer.Stop(); pill.timer.Start();
        AppLog.Write($"confirmation shown=true above_composer={pill.Margin.Bottom > 24}");
        // Read out as it appears: the pill itself stays out of the accessibility tree, since it is gone two seconds later.
        (FrameworkElementAutomationPeer.FromElement(pill.Words) ?? FrameworkElementAutomationPeer.CreatePeerForElement(pill.Words))?
            .RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.ImportantMostRecent, message, "MessageLink.Confirmation");
    }

    private static FloatingConfirmation? Find(UIElement? element, int levels)
    {
        if (element is FloatingConfirmation pill) return pill;
        if (levels == 0 || element is not Panel panel) return null;
        foreach (var child in panel.Children)
            if (Find(child, levels - 1) is { } found) return found;
        return null;
    }

    private void Hide(DispatcherQueueTimer sender, object args) => Opacity = 0;
}
