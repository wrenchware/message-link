using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    // A merged conversation's header: the link mark and how many conversations it links, opening Details. It
    // names no services, which would only repeat Details' accounts.
    // One service has no badge; its name is the number's tooltip.
    private void InitializeMergeBadge()
    {
        History.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(History.SubtitleService) or nameof(History.SubtitleDetail) or nameof(History.LinkedCount)) UpdateMergeBadge();
        };
        // The badge sits inside the title, whose tap toggles Details too; a click on it is the badge's alone.
        MergeBadge.Tapped += (_, e) => e.Handled = true;
        // Brightens under the pointer, as Windows' quiet links do; RailButton itself only changes its fill.
        void Hover(bool on) { MergeBadgeHover.Opacity = on ? 1 : 0; MergeBadgeRest.Opacity = on ? 0 : 1; }
        MergeBadge.PointerEntered += (_, _) => Hover(true);
        MergeBadge.PointerExited += (_, _) => Hover(false);
        MergeBadge.PointerCanceled += (_, _) => Hover(false);
        MergeBadge.PointerCaptureLost += (_, _) => Hover(false);
        UpdateMergeBadge();
    }

    private void UpdateMergeBadge()
    {
        if (closed) return;
        ToolTipService.SetToolTip(ConversationSubtitle, History.SubtitleDetail ?? History.SubtitleService);
        var count = History.LinkedCount;
        var shown = count > 1;
        MergeBadge.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        MergeCount.Text = MergeCountHover.Text = shown ? count.ToString(System.Globalization.CultureInfo.CurrentCulture) : "";
        ToolTipService.SetToolTip(MergeBadge, shown ? History.SubtitleDetail : null);
        AutomationProperties.SetName(MergeBadge, shown ? $"{count} linked conversations. Show details" : "");
    }

    private void MergeBadge_Click(object sender, RoutedEventArgs e) => ToggleDetails();
}
