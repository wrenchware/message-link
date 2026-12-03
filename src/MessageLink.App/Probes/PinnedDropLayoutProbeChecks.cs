using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// A dragged pin's slide (MainWindow.PinnedDrag): the cards between the old and new slot move by a composition offset,
// which leaves layout alone, and go home at once when the move lands; the spoken status takes no room and no clicks.
internal static class PinnedDropLayoutProbeChecks
{
    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        foreach (var width in new[] { 260d, 420d })
        {
            var surface = new Grid { Width = width, Height = 270, RequestedTheme = theme,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 40, 40, 40) : Windows.UI.Color.FromArgb(255, 248, 248, 248)) };
            var rows = new StackPanel();
            for (var i = 0; i < 4; i++)
            {
                var text = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock { Text = i < 3 ? $"Pinned conversation {i + 1}" : "Other conversation" });
                text.Children.Add(new TextBlock { Text = "Synthetic message preview", FontSize = 12, Opacity = .7 });
                rows.Children.Add(new Border { Height = 60, Padding = new Thickness(12, 0, 12, 0), Child = text });
            }
            surface.Children.Add(rows);
            var status = new PinnedMoveStatus();
            surface.Children.Add(status);
            root.Children.Clear(); root.Children.Add(surface);
            await Task.Delay(50); root.UpdateLayout();
            var cards = rows.Children.OfType<FrameworkElement>().ToArray();
            double[] Tops() => cards.Select(card => Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(card).Y).ToArray();
            var before = Tops();
            PinnedDropRow[] geometry = [new("one", 0, 60), new("two", 60, 120), new("three", 120, 180)];
            var slide = PinnedSlide.Find(geometry, "one", 179, 270)!.Value;
            if (slide is not { From: 0, To: 2, TargetId: "three", After: true }) throw new InvalidOperationException("The dragged pin missed the last slot.");
            for (var i = 0; i < geometry.Length; i++) Motion.ShiftTo(cards[i], (float)slide.Offset(i, 60), 120);
            status.Announce("Move after Pinned conversation 3");
            await Task.Delay(220); root.UpdateLayout();
            if (!before.SequenceEqual(Tops()) || status.IsHitTestVisible || status.ActualHeight > 1 || status.ActualWidth > 1 ||
                status.Text != "Move after Pinned conversation 3")
                throw new InvalidOperationException("The pin slide moved layout, or the move status took room or clicks.");
            foreach (var card in cards.Take(3)) Motion.ClearShift(card);
            status.Clear();
            var home = cards.Take(3).All(card =>
                ElementCompositionPreview.GetElementVisual(card).Properties.TryGetVector3("Translation", out var offset) ==
                    Microsoft.UI.Composition.CompositionGetValueStatus.Succeeded && offset == System.Numerics.Vector3.Zero);
            if (!home || status.Text.Length != 0) throw new InvalidOperationException("Pins kept a slide offset or the status after the move landed.");
            report.AppendLine($"PASS native pin slide keeps layout, lands with no offset and a spoken status that takes no room theme={theme} width={width:0}");
        }
        root.Children.Clear();
    }
}
