using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace MessageLink.App.Views;

// A conversation row's first line: the name, the indicator icons, then the time. Children in that order. The time and
// the icons always keep their width and the name gives way, ellipsizing. Label pills live on the preview line
// (ChatPreviewRow).
public sealed class ChatNameLine : Panel
{
    // The gaps either side of the icons.
    public double Spacing { get; set; } = 6;

    private UIElement Title => Children[0];
    private UIElement Icons => Children[1];
    private UIElement Time => Children[^1];

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count < 3) return new(0, 0);
        var unbounded = new Size(double.PositiveInfinity, availableSize.Height);
        foreach (var child in Children) child.Measure(unbounded);
        var trailing = Icons.DesiredSize.Width + Time.DesiredSize.Width + 2 * Spacing;
        var width = double.IsInfinity(availableSize.Width) ? Title.DesiredSize.Width + trailing : availableSize.Width;
        Title.Measure(new Size(Math.Max(0, width - trailing), availableSize.Height));
        return new(width, Children.Max(child => child.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count < 3) return finalSize;
        // Right to left: the time, the icons; the name has whatever is left at the start.
        var x = finalSize.Width;
        void Place(UIElement child)
        {
            x -= child.DesiredSize.Width;
            child.Arrange(new Rect(Math.Max(0, x), 0, child.DesiredSize.Width, finalSize.Height));
        }
        Place(Time);
        x -= Spacing; Place(Icons); x -= Spacing;
        Title.Arrange(new Rect(0, 0, Math.Max(0, x), finalSize.Height));
        return finalSize;
    }
}
