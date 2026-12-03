using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

// Header search rows: section labels, results (avatar, name, time, snippet) and quiet status lines.
public sealed class SearchRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? HeaderTemplate { get; set; }
    public DataTemplate? InfoTemplate { get; set; }
    public DataTemplate? ResultTemplate { get; set; }

    protected override DataTemplate SelectTemplateCore(object item) => (item is UnifiedSearchRow row
        ? row.Kind switch { UnifiedSearchRowKind.Header => HeaderTemplate, UnifiedSearchRowKind.Info => InfoTemplate, _ => ResultTemplate }
        : InfoTemplate)!;

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
