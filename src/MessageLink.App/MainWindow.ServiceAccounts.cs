using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Settings → Connections: every service's card lists its accounts the same way, whether it has one or many. Which rows a card has and how each reads are
// ConnectionRows' (Presentation); what a row looks like is decided here. A new service is a card with an accounts panel and a list.
public sealed partial class MainWindow
{
    private sealed record AccountRowParts(Ellipse Dot, TextBlock Label, string Identity);

    // Rows are rebuilt only when the accounts themselves change (one added or removed, a new name). A change of state is written into the
    // row that is there, so a screen reader's live region hears it and focus stays where it was.
    internal void ShowServiceAccounts(StackPanel panel, IReadOnlyList<ConnectionRow> rows)
    {
        var shape = string.Join('\n', rows.Select(row => $"{row.Key}|{row.Identity}"));
        if (panel.Tag as string != shape || panel.Children.Count != rows.Count)
        {
            panel.Children.Clear();
            panel.Tag = shape;
            foreach (var row in rows) panel.Children.Add(BuildAccountRow(row));
        }
        for (var i = 0; i < rows.Count; i++)
        {
            var parts = (AccountRowParts)((FrameworkElement)panel.Children[i]).Tag;
            SetServiceState(parts.Dot, parts.Label, rows[i].State, rows[i].Word);
            var wrong = rows[i].NeedsAttention;
            parts.Dot.Visibility = wrong ? Visibility.Visible : Visibility.Collapsed;
            if (wrong)
            {
                var caution = ThemeResources.Brush("SystemFillColorCautionBrush");
                parts.Dot.Fill = caution;
                parts.Label.Foreground = caution;
            }
            else parts.Label.ClearValue(TextBlock.ForegroundProperty);
        }
        ShowAccountCardLink(panel);
    }

    // A service's card goes to that service on the server's page, in the browser, which its mark says (Views.SettingsCards). It follows the accounts panel, which a service
    // the server doesn't run has hidden: that card has nowhere to go. Found by name: Parent is still null while the page isn't on screen, which is when the cards are first
    // drawn. The sample has no server: its cards say so, as its other refused actions do, and open nothing.
    private void ShowAccountCardLink(StackPanel panel)
    {
        if (settingsView?.FindName(panel.Name.Replace("Panel", "Header", StringComparison.Ordinal)) is not Grid header) return;
        var provider = panel.Name switch
        {
            "GoogleAccountsPanel" => MessageLink.Protocol.ServerAccountProviders.GoogleMessages,
            "MessengerAccountsPanel" => MessageLink.Protocol.ServerAccountProviders.Messenger,
            "GoogleVoiceAccountsPanel" => MessageLink.Protocol.ServerAccountProviders.GoogleVoice,
            // The server page's own section for Hermes (?section=hermes); it is not one of the page's sign-in providers.
            "HermesAccountsPanel" => "hermes",
            _ => MessageLink.Protocol.ServerAccountProviders.Instagram,
        };
        var link = Views.SettingsCards.LinkOver(header, SettingsPane.Resources, Views.SettingsCards.ToBrowser, (_, _) =>
        {
            if (RefusedInSample("server_page") || !Services.ProtocolMode.IsLocal) return;
            _ = App.Current.OpenServerPageAsync(provider);
        });
        link.Visibility = panel.Visibility;
        panel.Margin = new Thickness(0, 0, 24, 0);
        var accounts = panel.Children.Select(row => (AccountRowParts)((FrameworkElement)row).Tag).Select(parts => $"{parts.Identity}, {parts.Label.Text}");
        AutomationProperties.SetName(link, $"{header.Children.OfType<TextBlock>().First().Text}: {string.Join("; ", accounts)}. Opens your Message Link Server's page.");
    }

    private FrameworkElement BuildAccountRow(ConnectionRow row)
    {
        var styles = SettingsPane.Resources;
        // At the panel's right edge: the panel is as wide as its widest row, and a narrower row left at the panel's left would put a second profile's name and state
        // short of the edge the first one keeps (Hermes with two profiles).
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Right };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // At the card's right, beside its icon and name: who, and how it stands under that.
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        text.Children.Add(new TextBlock { Text = row.Identity, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right, HorizontalAlignment = HorizontalAlignment.Right });
        var dot = new Ellipse { Style = (Style)styles["ServiceStateDot"], Visibility = Visibility.Collapsed };
        var label = new TextBlock { Style = (Style)styles["SettingsDescription"] };
        AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
        var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        state.Children.Add(dot);
        state.Children.Add(label);
        state.HorizontalAlignment = HorizontalAlignment.Right;
        text.Children.Add(state);
        grid.Children.Add(text);
        grid.Tag = new AccountRowParts(dot, label, row.Identity);
        return grid;
    }
}
