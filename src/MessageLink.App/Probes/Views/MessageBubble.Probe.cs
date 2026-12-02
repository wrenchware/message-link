using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace MessageLink.App.Views;

public sealed partial class MessageBubble
{
    internal double ProbeToolbarTop => HoverOffset.Y;
    internal void ProbeShowToolbar(bool show) { pointerOver = show; SetToolbarVisibility(); }
    internal string ProbeSlackParts => $"row={ActualHeight:0.#}/{DesiredSize.Height:0.#} root={MessageRoot.ActualHeight:0.#}/{MessageRoot.DesiredSize.Height:0.#} " +
        $"body={MessageBodyContent.ActualHeight:0.#}/{MessageBodyContent.DesiredSize.Height:0.#} grid=[{string.Join(",", MessageRoot.RowDefinitions.Select(row => row.ActualHeight.ToString("0.#")))}] " +
        $"children=[{string.Join(",", MessageRoot.Children.OfType<FrameworkElement>().Select(child => $"{Grid.GetRow(child)}:{child.Visibility}:{child.ActualHeight:0.#}/{child.DesiredSize.Height:0.#}"))}] " +
        $"parts=[{string.Join(",", MessageBodyContent.Children.OfType<FrameworkElement>().Select(child => $"{child.Name}:{child.Visibility}:{child.ActualWidth:0.#}x{child.ActualHeight:0.#}/{child.DesiredSize.Height:0.#}"))}] " +
        $"receipt={MessageReceipt.Visibility}:{MessageReceipt.ActualWidth:0.#}x{MessageReceipt.ActualHeight:0.#} metadata={MessageMetadata.Visibility}:{MessageMetadata.ActualHeight:0.#} " +
        $"carries={(DataContext as MessageLink.Presentation.ViewModels.MessageItemViewModel)?.ShowReceipt}";
    // What the bubble actually drew: its fill, the theme its text follows, each link's colour and underline, and the
    // selection highlight. The probe compares these with the palette rather than trusting UpdateAppearance ran.
    internal (Microsoft.UI.Xaml.Media.Brush? Fill, Windows.UI.Color? Words, ElementTheme Theme, Windows.UI.Color?[] Links, bool Underlined, Windows.UI.Color? Selection) ProbeColours()
    {
        var links = MessageBody.Inlines.OfType<Microsoft.UI.Xaml.Documents.Hyperlink>().ToArray();
        return (Bubble.Background, (MessageBody.Foreground as Microsoft.UI.Xaml.Media.SolidColorBrush)?.Color, Bubble.RequestedTheme,
            links.Select(link => (link.Foreground as Microsoft.UI.Xaml.Media.SolidColorBrush)?.Color).ToArray(),
            links.All(link => link.UnderlineStyle == Microsoft.UI.Xaml.Documents.UnderlineStyle.Single),
            MessageBody.ReadLocalValue(Microsoft.UI.Xaml.Controls.TextBlock.SelectionHighlightColorProperty) == DependencyProperty.UnsetValue
                ? null : MessageBody.SelectionHighlightColor?.Color);
    }

    // What a right-click on the words finds at their first and last few pixels, and whether the text's own Select All menu
    // is gone. The points are the text's edges, not measured characters, so they do not agree with LinkAt by construction.
    internal (Uri? Start, Uri? End, bool OwnMenuRemoved) ProbeLinkHits()
    {
        var removed = MessageBody.ContextFlyout is null && MediaCaption.ContextFlyout is null;
        if (MessageBody.Visibility != Visibility.Visible || MessageBody.ActualWidth < 12) return (null, null, removed);
        var middle = MessageBody.ActualHeight / 2;
        return (LinkAt(MessageBody, new Point(4, middle)), LinkAt(MessageBody, new Point(MessageBody.ActualWidth - 4, middle)), removed);
    }

    // The hover time's gap to the nearest button on the side away from the bubble, and how far its centre sits from
    // theirs. Negative when it overlaps them.
    internal (bool Shown, double Gap, double Off) ProbeHoverStamp()
    {
        Rect Bounds(FrameworkElement element) => element.TransformToVisual(HoverActions).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        var buttons = (HoverButtons?.Children.OfType<Button>() ?? []).Where(button => button.Visibility == Visibility.Visible).Select(Bounds).ToArray();
        if (HoverStamp.Visibility != Visibility.Visible || HoverTime.Visibility != Visibility.Visible || buttons.Length == 0) return (false, 0, 0);
        // The words themselves: the stamp is as wide as the widest time, and an outgoing one sits at its far end.
        var stamp = Bounds(HoverTime);
        var gap = DataContext is MessageLink.Presentation.ViewModels.MessageItemViewModel { IsOutgoing: true }
            ? buttons.Min(button => button.Left) - stamp.Right : stamp.Left - buttons.Max(button => button.Right);
        return (true, gap, (stamp.Top + stamp.Bottom) / 2 - (buttons[0].Top + buttons[0].Bottom) / 2);
    }
    // Whether the hover time is drawn whole inside the row, and whether its room is held at all (a very narrow row has none).
    internal (bool Held, bool Inside) ProbeHoverTimeFits()
    {
        if (HoverStamp.Visibility != Visibility.Visible) return (false, true);
        var time = HoverTime.TransformToVisual(MessageRoot).TransformBounds(new Rect(0, 0, HoverTime.ActualWidth, HoverTime.ActualHeight));
        return (true, time.Left >= MessageRoot.Padding.Left - .5 && time.Right <= MessageRoot.ActualWidth - MessageRoot.Padding.Right + .5);
    }

    internal async Task VerifyHoverReachabilityAsync()
    {
        var before = Bubble.TransformToVisual(MessageRoot).TransformBounds(new Rect(0, 0, Bubble.ActualWidth, Bubble.ActualHeight));
        pointerOver = true; SetToolbarVisibility(); UpdateLayout();
        await RefreshQuickActionsAsync();
        if (!QuickReply.IsEnabled || !QuickReact.IsEnabled)
            throw new InvalidOperationException("The synthetic message's supported reply and reaction controls are disabled.");
        await Task.Delay(40); // Let native button visual states settle before taking the snapshot.
        var after = Bubble.TransformToVisual(MessageRoot).TransformBounds(new Rect(0, 0, Bubble.ActualWidth, Bubble.ActualHeight));
        var toolbar = HoverActions.TransformToVisual(MessageRoot).TransformBounds(new Rect(0, 0, HoverActions.ActualWidth, HoverActions.ActualHeight));
        if (Math.Abs(before.X - after.X) > .5 || Math.Abs(before.Width - after.Width) > .5 || HoverActions.Opacity != 1 || !HoverActions.IsHitTestVisible)
            throw new InvalidOperationException("Hover moved the message or left its controls unreachable.");
        if (toolbar.Left < 0 || toolbar.Right > MessageRoot.ActualWidth + .5 || toolbar.Top < 0 || toolbar.Bottom > MessageRoot.ActualHeight + .5)
            throw new InvalidOperationException("The native action toolbar lies outside the row's continuous hover area.");
        if (MessageRoot.Background is null || toolbar.Width < 90)
            throw new InvalidOperationException("Missing hover bridge or original action controls.");
    }
}
