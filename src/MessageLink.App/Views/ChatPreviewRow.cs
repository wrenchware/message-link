using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.Services;
using Windows.Foundation;

namespace MessageLink.App.Views;

// A conversation row's second line: the preview, then the pills (Pinned, labels) at its right end. Children in that order — the
// preview first, pills after.
//
// A grid of auto columns would give every pill its whole width, so two long labels on a narrow list would leave the preview nothing.
// Here the preview gives way first down to PreviewFloor, and only then do the labels get narrower and ellipsize, or go
// when too narrow to read (LabelPills.Fit). A label given no width is arranged at none, so nothing of it shows.
public sealed class ChatPreviewRow : Panel
{
    // About a dozen characters of a message: enough to know what it says before the labels take any more.
    public const double PreviewFloor = 72;

    private UIElement Preview => Children[0];
    private IEnumerable<UIElement> Pills => Children.Skip(1);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count < 1) return new(0, 0);
        var unbounded = new Size(double.PositiveInfinity, availableSize.Height);
        foreach (var child in Children) child.Measure(unbounded);
        var pills = Pills.ToArray();
        var natural = Preview.DesiredSize.Width + pills.Sum(pill => pill.DesiredSize.Width);
        var width = double.IsInfinity(availableSize.Width) ? natural : availableSize.Width;
        // Pinned keeps its whole width (LabelPills.KeepsWidth).
        var kept = pills.TakeWhile(pill => pill is LabelPill { Chip: var chip } && LabelPills.KeepsWidth(chip)).Count();
        var (preview, fitted) = LabelPills.Fit(width, Preview.DesiredSize.Width,
            pills.Select(pill => pill.DesiredSize.Width).ToArray(), kept, PreviewFloor);
        for (var i = 0; i < pills.Length; i++)
            if (fitted[i] < pills[i].DesiredSize.Width) pills[i].Measure(new Size(fitted[i], availableSize.Height));
        Preview.Measure(new Size(preview, availableSize.Height));
        return new(width, Children.Max(child => child.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count < 1) return finalSize;
        // Right to left: the pills as measured; the preview has whatever is left at the start.
        var x = finalSize.Width;
        foreach (var pill in Pills.Reverse())
        {
            x -= pill.DesiredSize.Width;
            pill.Arrange(new Rect(Math.Max(0, x), 0, pill.DesiredSize.Width, finalSize.Height));
        }
        Preview.Arrange(new Rect(0, 0, Math.Max(0, x), finalSize.Height));
        return finalSize;
    }
}
