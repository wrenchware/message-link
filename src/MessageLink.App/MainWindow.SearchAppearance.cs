using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private void TitleSearch_Loaded(object sender, RoutedEventArgs args)
    {
        TitleSearch.ApplyTemplate();
        if (FindSearchPart<TextBox>(TitleSearch, "TextBox") is not { } textBox) return;
        textBox.ApplyTemplate();
        if (FindSearchPart<Button>(textBox, "QueryButton") is not { } query || VisualTreeHelper.GetParent(query) is not Grid grid || grid.ColumnDefinitions.Count != 4) return;
        if (Grid.GetColumn(query) == 0) return;
        // Reorder the native template's columns; preserve query/clear and suggestion behavior.
        foreach (var child in grid.Children.OfType<FrameworkElement>())
        {
            if (Grid.GetRow(child) == 1 && Grid.GetColumnSpan(child) == 2)
            { Grid.SetColumn(child, 1); Grid.SetColumnSpan(child, 1); continue; }
            if (Grid.GetColumnSpan(child) != 1 || Grid.GetRow(child) != 1) continue;
            Grid.SetColumn(child, Grid.GetColumn(child) switch { 0 => 1, 1 => 2, 2 => 0, var column => column });
        }
        grid.ColumnDefinitions[0].Width = GridLength.Auto;
        grid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        grid.ColumnDefinitions[2].Width = GridLength.Auto;
    }

    // The title search keeps its own fill and outline (TitleSearch's resources in MainWindow.xaml), read from App.xaml's
    // theme colours as it loads. A background chosen while it is open (ThemeSurfaces) is painted into them here; once
    // painted they no longer follow the theme by themselves, so a theme change paints them again.
    private bool searchSurfacePainted;
    private void InitializeSearchSurface()
    {
        ThemeSurfaces.Changed += PaintSearchSurface;
        Closed += (_, _) => ThemeSurfaces.Changed -= PaintSearchSurface;
        Root.ActualThemeChanged += (_, _) => { if (searchSurfacePainted) PaintSearchSurface(); };
    }

    private void PaintSearchSurface()
    {
        searchSurfacePainted = true;
        var colours = ThemeResources.Theme(new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast ? ResourceTheme.HighContrast
            : Root.ActualTheme == ElementTheme.Dark ? ResourceTheme.Dark : ResourceTheme.Light);
        foreach (var (brushKey, colourKey) in new[] { ("TextControlBackground", "SearchSurfaceColor"), ("TextControlBackgroundPointerOver", "SearchSurfaceColor"), ("TextControlBorderBrush", "SearchOutlineColor") })
            if (TitleSearch.Resources.TryGetValue(brushKey, out var brush) && brush is SolidColorBrush own && colours.TryGetValue(colourKey, out var colour) && colour is Windows.UI.Color value)
                own.Color = value;
    }

    private static T? FindSearchPart<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T element && element.Name == name) return element;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindSearchPart<T>(VisualTreeHelper.GetChild(root, i), name) is { } result) return result;
        return null;
    }
}

