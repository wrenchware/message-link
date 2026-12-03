using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

internal sealed partial class PhotoGalleryDialog
{
    private SharedContentKind section;
    private readonly ListView entries = new() { SelectionMode = ListViewSelectionMode.None, Visibility = Visibility.Collapsed };
    private readonly Button earlier = new() { Content = "Load earlier", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };

    private void AddSections(Grid content)
    {
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 12) };
        foreach (var kind in Enum.GetValues<SharedContentKind>())
        {
            var button = new ToggleButton { Content = kind.ToString(), IsChecked = section == kind, Padding = new Thickness(12, 5, 12, 5) };
            AutomationProperties.SetName(button, "Show " + kind.ToString().ToLowerInvariant());
            button.Click += (_, _) =>
            {
                section = kind;
                foreach (var item in tabs.Children.OfType<ToggleButton>()) item.IsChecked = ReferenceEquals(item, button);
                photos.Visibility = section == SharedContentKind.Media ? Visibility.Visible : Visibility.Collapsed;
                entries.Visibility = section == SharedContentKind.Media ? Visibility.Collapsed : Visibility.Visible;
                Rebuild();
                relayout?.Invoke();
            };
            tabs.Children.Add(button);
        }
        earlier.Click += async (_, _) => await LoadEarlierAsync();
        // A link row opens its link, by click, tap, Enter or Space. Only link rows are clickable: a file or recording
        // row holds its own buttons.
        entries.ItemClick += async (_, args) =>
        {
            if ((args.ClickedItem as FrameworkElement)?.Tag is SharedContentItem { Link: { } link }) await OpenLinkAsync(link);
        };
        Grid.SetRow(entries, 2); Grid.SetRow(earlier, 3);
        content.Children.Add(tabs); content.Children.Add(entries); content.Children.Add(earlier);
        photos.Visibility = section == SharedContentKind.Media ? Visibility.Visible : Visibility.Collapsed;
        entries.Visibility = section == SharedContentKind.Media ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(entries, "Shared links, files and audio");
    }

    private void RebuildEntries(string? failure)
    {
        var items = SharedContent.Collect(messages.Values, section);
        if (oldestFirst) items = items.Reverse().ToArray();
        entries.Items.Clear();
        entries.IsItemClickEnabled = section == SharedContentKind.Links;
        foreach (var item in items)
        {
            if (item.Link is { } link)
            {
                entries.Items.Add(LinkRow(item, link));
                continue;
            }
            var row = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 10), HorizontalAlignment = HorizontalAlignment.Stretch };
            if (item.Attachment is { } attachment)
                row.Children.Add(section == SharedContentKind.Audio ? new AudioAttachment(attachment) : new AttachmentCard(attachment));
            var source = MessageLink.Presentation.Services.ServiceScopes.Name(item.Message.ChatId);
            row.Children.Add(new TextBlock { Text = MessageLink.Presentation.Services.SharedLinkPresentation.Detail(item.Message.Timestamp, source), FontSize = 11, Opacity = .65 });
            entries.Items.Add(row);
        }
        kinds.Visibility = Visibility.Collapsed;
        earlier.Visibility = hasMore ? Visibility.Visible : Visibility.Collapsed;
        status.Text = failure ?? $"{items.Count} {section.ToString().ToLowerInvariant()} in available history" + (hasMore ? " · Earlier history available" : "");
    }
}
