using Microsoft.UI.Xaml;

namespace MessageLink.App;

// "New messages" drawn in the production view: one row, above the first message after the read watermark, in both
// themes, and nothing else moved by it. Pictures saved beside the exe to look at: unread-divider-light.png, -dark.png.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseUnreadDividerAsync()
    {
        var root = ProbeRoot;
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            var name = theme == ElementTheme.Dark ? "dark" : "light";
            var backend = new PolishBackend();
            var id = "synthetic:unread-divider-" + name;
            var rows = PolishRows(id, 30).ToArray();
            var chat = backend.Add(id, "Messenger", rows);
            using var rig = CreatePolishRig(root, backend, 620, theme);
            try
            {
                // Read up to row 24; row 25 is the first from the other person after it.
                await rig.OpenAsync(chat with { UnreadCount = 1, ReadUpTo = rows[24].Timestamp, LastActivity = rows[^1].Timestamp });
                var marked = rig.History.Messages.Where(row => row.ShowUnreadDivider).ToArray();
                Check(marked.Length == 1 && marked[0].Message.Id == "row-25",
                    $"New messages was on {string.Join(",", marked.Select(row => row.Message.Id))}, not on row-25 alone.");
                var line = rig.Bubble(marked[0])?.FindName("UnreadDivider") as FrameworkElement
                    ?? throw new InvalidOperationException("The marked row's bubble has no New messages line.");
                Check(line.Visibility == Visibility.Visible && line.ActualHeight is > 10 and < 40, $"The New messages line is {line.ActualHeight:0.#} px tall.");
                var above = rig.Bubble(rig.Row("row-24"))?.FindName("UnreadDivider") as FrameworkElement;
                Check(above is null || above.Visibility == Visibility.Collapsed, "The row above the first unread message drew the line too.");
                await SaveRecoveryAsync(rig.View, $"unread-divider-{name}.png");
            }
            finally { rig.Close(root); }
        }
        report.AppendLine("PASS New messages is drawn on the one row after the read watermark, in both themes (unread-divider-light.png, unread-divider-dark.png)");
    }
}
