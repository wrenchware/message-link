using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

internal static class MessageDetailsView
{
    public static FrameworkElement Create(MessageDetails details, double height = 480)
    {
        var content = new StackPanel { Spacing = 16, MaxWidth = 440 };
        content.Children.Add(Fields(details.Fields));
        content.Children.Add(new Expander { Header = "Technical details", Content = Fields(details.Technical),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        return new ScrollViewer { Content = content, MaxHeight = Math.Max(180, height),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) };
    }

    private static Grid Fields(IReadOnlyList<MessageDetail> fields)
    {
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 12 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(100) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var field in fields)
        {
            var index = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var name = new TextBlock { Text = field.Name, FontSize = 13, TextWrapping = TextWrapping.Wrap, Opacity = .7 };
            var value = new TextBlock { Text = field.Value, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(name, index); Grid.SetRow(value, index); Grid.SetColumn(value, 1);
            grid.Children.Add(name); grid.Children.Add(value);
        }
        return grid;
    }
}
