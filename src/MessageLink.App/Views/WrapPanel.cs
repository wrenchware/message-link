using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace MessageLink.App.Views;

// Lays children out left to right and wraps to new lines, centering each line's items vertically.
// The last child stretches across the rest of its line (the New chat lookup box after the recipient pills).
public sealed class WrapPanel : Panel
{
    public double Spacing { get; set; } = 6;

    protected override Size MeasureOverride(Size availableSize)
    {
        double x = 0, lineHeight = 0, height = 0, width = 0;
        var first = true;
        foreach (var child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            if (child.Visibility == Visibility.Collapsed) continue;
            var size = child.DesiredSize;
            if (!first && x > 0 && x + size.Width > availableSize.Width) { height += lineHeight + Spacing; x = 0; lineHeight = 0; }
            x += size.Width + Spacing; lineHeight = Math.Max(lineHeight, size.Height); width = Math.Max(width, x - Spacing);
            first = false;
        }
        return new Size(double.IsInfinity(availableSize.Width) ? width : availableSize.Width, height + lineHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var visible = Children.Where(c => c.Visibility != Visibility.Collapsed).ToArray();
        double y = 0;
        for (var start = 0; start < visible.Length;)
        {
            double x = 0, lineHeight = 0;
            var end = start;
            for (; end < visible.Length; end++)
            {
                var size = visible[end].DesiredSize;
                if (end > start && x + size.Width > finalSize.Width) break;
                x += size.Width + Spacing; lineHeight = Math.Max(lineHeight, size.Height);
            }
            x = 0;
            for (var i = start; i < end; i++)
            {
                var size = visible[i].DesiredSize;
                var width = i == visible.Length - 1 ? Math.Max(size.Width, finalSize.Width - x) : size.Width;
                visible[i].Arrange(new Rect(x, y + (lineHeight - size.Height) / 2, width, size.Height));
                x += width + Spacing;
            }
            y += lineHeight + Spacing;
            start = end;
        }
        return finalSize;
    }
}
