using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App.Views;

// The cards a list places now. Its ItemsPanelRoot.Children also holds recycled cards, parked out of view with the row
// they last showed, which would otherwise count as drawn rows and as extra pins in a drag.
// RealizedRowsChecks keeps every read of a list's cards on this one.
internal static class RealizedRows
{
    public static IEnumerable<ListViewItem> Of(ListViewBase list) =>
        list.ItemsPanelRoot is not Panel panel ? []
        : panel.Children.OfType<ListViewItem>().Where(card => list.IndexFromContainer(card) >= 0);
}
