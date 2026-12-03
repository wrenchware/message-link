using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

internal sealed record PhotoGallerySelection(MessageAttachment Attachment, IReadOnlyList<MessageAttachment> Photos);

// One day's worth of the gallery, under its own heading. A collection rather than a wrapper around one, because that
// is the shape a grouped GridView binds to.
internal sealed class PhotoGalleryGroup(string heading) : ObservableCollection<AttachmentImage>
{
    public string Heading { get; } = heading;
    public string Summary => PhotoGalleryGrouping.Count(Count);
}

// The gallery reads history but never hosts a ConversationView, so opening it for a list row cannot emit a read marker.
internal sealed partial class PhotoGalleryDialog
{
    private readonly ChatSummary chat;
    private readonly IChatReader reader;
    private readonly ConversationViewModel? visibleHistory;
    private readonly Dictionary<string, ChatMessage> messages = [];
    private readonly ObservableCollection<PhotoGalleryGroup> groups = [];
    private readonly GridView photos = new()
    {
        SelectionMode = ListViewSelectionMode.None,
        IsItemClickEnabled = false,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Padding = new Thickness(0, 0, 0, 8),
    };
    private readonly TextBlock status = new()
    {
        Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush"),
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
        FontSize = 12,
    };
    private readonly ProgressRing progress = new() { Width = 16, Height = 16, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly CancellationTokenSource lifetime = new();
    private readonly string targetChatId;
    private string? cursor;
    // Pictures this conversation still lists and the provider no longer holds. A wall of pictures with a hole in it
    // says nothing useful, so the tile goes and the count says how many are gone. Kept by identity rather than by
    // position, because loading earlier photos renumbers everything after them.
    private readonly HashSet<string> lost = new(StringComparer.Ordinal);
    // Every tile ever made for this gallery, by the picture it draws. A tile is never rebuilt for a picture it has
    // already drawn: making a new one restarts its download, which would fill the grid with spinners each time earlier
    // photos arrive. Reusing by identity rather than by position also means reordering costs nothing.
    private readonly Dictionary<string, AttachmentImage> tiles = new(StringComparer.Ordinal);
    private readonly List<AttachmentImage> ordered = [];
    private static string? Identity(MessageAttachment attachment) =>
        !string.IsNullOrWhiteSpace(attachment.Id) ? attachment.Id
            : !string.IsNullOrWhiteSpace(attachment.SourceUrl) ? attachment.SourceUrl : null;
    // One tile and the space after it. The dialog's width is a whole number of these, so the grid fills the
    // panel instead of wrapping early and leaving a column of nothing down the right-hand side.
    private const double TileSize = 152, Gap = 6;
    private bool hasMore, busy, oldestFirst;
    // What the grid is showing. The filter is offered only when the conversation holds both kinds, because two
    // buttons that cannot change anything are furniture.
    private enum MediaKind { Everything, Photos, Videos }
    private MediaKind showing = MediaKind.Everything;
    private bool holdsVideo;
    private ContentDialog? dialog;

    private PhotoGalleryDialog(ChatSummary chat, IChatReader reader, ConversationViewModel? history, MergedConversations? merges)
    {
        this.chat = chat;
        this.reader = reader;
        this.merges = merges;
        var historyBelongsToChat = history?.ActiveChatId is { } active &&
            (active == chat.Id || chat.MemberChatIds.Contains(active));
        visibleHistory = historyBelongsToChat ? history : null;
        targetChatId = visibleHistory?.ActiveChatId ?? (MergedConversations.IsMerged(chat.Id) ? chat.Id : chat.DefaultMemberChatId ?? chat.Id);
        // Reaching the end of the grid asks for the earlier photos, which is what reaching the end of a grid of
        // pictures means everywhere else.
        photos.Loaded += (_, _) => WatchForTheEnd();
        photos.ItemsSource = new CollectionViewSource { Source = groups, IsSourceGrouped = true }.View;
        photos.GroupStyle.Add(new GroupStyle { HeaderTemplate = GroupHeaderTemplate(), HidesIfEmpty = true });
        // A cell is exactly its tile. The theme's GridViewItem brings padding and a minimum size of its own, which make
        // every cell wider than the tile it holds — so a width worked out for six columns would wrap at five and the
        // difference sit empty down the right-hand side of every row.
        var cell = new Style(typeof(GridViewItem));
        cell.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        cell.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0)));
        cell.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        cell.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0d));
        cell.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        cell.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Stretch));
        photos.ItemContainerStyle = cell;

        AutomationProperties.SetName(photos, $"Photos in {chat.Title}");
    }

    // A day's heading and how much is under it. Built from markup because a GridView's group header is a template and
    // there is no other way to give it one from code.
    private static DataTemplate GroupHeaderTemplate() => (DataTemplate)XamlReader.Load(
        """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <StackPanel Orientation="Horizontal" Spacing="8" Margin="0,16,0,6">
            <TextBlock Text="{Binding Heading}" FontSize="14" FontWeight="SemiBold" VerticalAlignment="Center"/>
            <TextBlock Text="{Binding Summary}" FontSize="12" Opacity="0.55" VerticalAlignment="Center"/>
          </StackPanel>
        </DataTemplate>
        """);

    // The message Go to message chose, once the dialog has closed; null for every other way of closing it.
    internal static async Task<ChatMessage?> ShowAsync(ChatSummary chat, XamlRoot root, IChatReader reader,
        ConversationViewModel? history, MergedConversations? merges, SharedContentKind section = SharedContentKind.Media)
    {
        var gallery = new PhotoGalleryDialog(chat, reader, history, merges) { section = section };
        try { return await gallery.ShowCoreAsync(root); }
        finally { gallery.lifetime.Cancel(); gallery.lifetime.Dispose(); }
    }

    // Title, who it is with, and the count, on three lines. ContentDialog's own Title takes any content, and a
    // gallery of someone's photographs deserves to say whose rather than crowd it into one line with a separator.
    private Grid BuildTitle()
    {
        var stack = new StackPanel { Spacing = 1 };
        stack.Children.Add(new TextBlock { Text = "Shared content", FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        stack.Children.Add(new TextBlock
        {
            Text = $"with {chat.Title}",
            FontSize = 14,
            Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        // A cross in the corner, where a window's is. A dialog whose whole content is a wall of pictures does not
        // need a bar under it holding one button, which would take a row of pictures' worth of height.
        var close = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 14 },
            Padding = new Thickness(8),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        AutomationProperties.SetName(close, "Close");
        ToolTipService.SetToolTip(close, "Close");
        close.Click += (_, _) => dialog?.Hide();
        var row = new Grid { Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = HorizontalAlignment.Stretch };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(stack, 0); Grid.SetColumn(close, 1);
        row.Children.Add(stack); row.Children.Add(close);
        return row;
    }

    // Newest or oldest first. Two radio items in one group, and the group is named before either is checked: a
    // RadioMenuFlyoutItem joins its group when it is checked, so one checked while its GroupName is still empty joins
    // the empty group instead and draws no mark.
    private Button BuildSort()
    {
        var label = new TextBlock { Text = "Newest first", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var menu = new MenuFlyout();
        foreach (var (text, oldest) in new[] { ("Newest first", false), ("Oldest first", true) })
        {
            var choice = new RadioMenuFlyoutItem { GroupName = "PhotoGalleryOrder", Text = text, IsChecked = oldest == oldestFirst };
            choice.Click += (_, _) =>
            {
                if (oldestFirst == oldest) return;
                oldestFirst = oldest;
                label.Text = text;
                Rebuild();
                scroller?.ChangeView(null, 0, null, true);
            };
            menu.Items.Add(choice);
        }
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(new FontIcon { Glyph = ((char)0xE8CB).ToString(), FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(label);
        content.Children.Add(new FontIcon { Glyph = ((char)0xE70D).ToString(), FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 });
        return new Button { Content = content, Flyout = menu, Padding = new Thickness(12, 6, 12, 6) };
    }

    // All, Photos, Videos. Built once and revealed only when the conversation actually holds both kinds, because a
    // filter that cannot change what is on screen is furniture. Radio items rather than buttons: they are one
    // choice, and the group is named before either is checked, which is what makes the mark draw.
    private readonly StackPanel kinds = new() { Orientation = Orientation.Horizontal, Spacing = 4, Visibility = Visibility.Collapsed };
    private Button BuildKinds()
    {
        var label = new TextBlock { Text = "All", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var menu = new MenuFlyout();
        foreach (var (text, kind) in new[] { ("All", MediaKind.Everything), ("Photos", MediaKind.Photos), ("Videos", MediaKind.Videos) })
        {
            var choice = new RadioMenuFlyoutItem { GroupName = "PhotoGalleryKind", Text = text, IsChecked = kind == showing };
            choice.Click += (_, _) =>
            {
                if (showing == kind) return;
                showing = kind;
                label.Text = text;
                Rebuild();
                scroller?.ChangeView(null, 0, null, true);
            };
            menu.Items.Add(choice);
        }
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(new FontIcon { Glyph = "\uE71C", FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(label);
        content.Children.Add(new FontIcon { Glyph = "\uE70D", FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 });
        var button = new Button { Content = content, Flyout = menu, Padding = new Thickness(12, 6, 12, 6) };
        AutomationProperties.SetName(button, "Show photos or videos");
        return button;
    }

    private async Task<ChatMessage?> ShowCoreAsync(XamlRoot root)
    {
        var sort = BuildSort();
        AutomationProperties.SetName(sort, "Sort photos");
        var controls = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var counts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        counts.Children.Add(progress); counts.Children.Add(status);
        kinds.Children.Add(BuildKinds());
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        right.Children.Add(kinds); right.Children.Add(sort);
        Grid.SetColumn(counts, 0); Grid.SetColumn(right, 1);
        controls.Children.Add(counts); controls.Children.Add(right);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(controls, 1); Grid.SetRow(photos, 2);
        content.Children.Add(controls); content.Children.Add(photos);
        AddSections(content);

        var title = BuildTitle();
        dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = content,
        };
        // Laid out again whenever the window changes, as Search and Saved Messages are. Sized once at opening, the
        // gallery would keep the width of a window since made smaller and run off its edge, or stay small in one made
        // larger. Again when the tab changes, too, because the list of links is not sized to tiles.
        relayout = () =>
        {
            var (width, height, columns) = ContentSize(root.Size, section);
            content.Width = title.Width = width;
            content.Height = height;
            if (laidOutColumns != 0 && columns != laidOutColumns)
                MessageLink.App.Services.AppLog.Write($"shared content relayout columns={columns}");
            laidOutColumns = columns;
        };
        relayout();
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => relayout?.Invoke();
        dialog.Opened += (_, _) => root.Changed += RootChanged;
        dialog.Closed += (_, _) => root.Changed -= RootChanged;
        // With no close button there is nothing for ContentDialog to map Escape onto, and a dialog that cannot be
        // dismissed from the keyboard is not finished.
        content.KeyDown += (_, key) => { if (key.Key == Windows.System.VirtualKey.Escape) { key.Handled = true; dialog?.Hide(); } };
        dialog.Resources["ContentDialogMaxWidth"] = 1040d;
        dialog.Closed += (_, _) => lifetime.Cancel();
        status.Text = "Loading shared content…";
        SetBusy(true);
#if DEBUG
        if (probeTheme is { } theme) dialog.RequestedTheme = theme;
#endif
        var shown = dialog.ShowAsync();
        string? failure = null;
        try { await InitializeAsync(); }
        catch (OperationCanceledException) { await shown; return goTo; }
        catch { failure = "Shared content could not be loaded. Try again."; }
        Rebuild(failure);
        SetBusy(false);
        // The grid's first fill runs while the first page is still loading (busy), and nothing after it changes the
        // grid's size: opened from a list row, a conversation whose recent messages hold no photos would stay empty
        // with nothing to scroll.
        if (failure is null) { photos.UpdateLayout(); _ = FillAsync(); }
#if DEBUG
        if (probe is not null)
        {
            try { await probe(this); }
            finally { dialog.Hide(); }
        }
#endif
        await shown;
        groups.Clear();
        ordered.Clear();
        tiles.Clear();
        dialog.Content = null;
        return goTo;
    }

    // Sized to a whole number of tiles. Wrapped to whatever width is going, the last column's worth of space would sit
    // empty down the right-hand side of every row — the grid wraps on whole tiles, so anything the panel has over
    // a multiple of one is space nothing can use.
    //
    // A column is the tile and the gap after it, the last one included: that gap is the tile's own margin and it
    // is still there whether or not anything follows. Counting the row as one gap narrower is what would make the
    // last column not fit the moment a scroll bar took its channel, which is the same wrap-one-short this is
    // meant to remove. The channel is added on top for the same reason, and where the scroll bar draws over the
    // content instead of beside it that leaves a few pixels rather than a column.
    //
    // The list of links has no tiles to fit, so it takes all the width there is, as Search does, up to the widest the
    // tiles ever make. Sized to tiles, a popped-out conversation's window would leave a link row too little room to say when
    // and where it was shared. Files and recordings keep the tiles' width.
    private int laidOutColumns;
    private Action? relayout;
    private static (double Width, double Height, int Columns) ContentSize(Windows.Foundation.Size window, SharedContentKind section)
    {
        const double ScrollChannel = 14, Widest = 1000;
        var available = Math.Clamp(window.Width - 96, 360, Widest) - ScrollChannel;
        var columns = Math.Clamp((int)Math.Floor(available / (TileSize + Gap)), 2, 7);
        var height = Math.Clamp(window.Height - 200, 320, 660);
        if (section != SharedContentKind.Links) return (columns * (TileSize + Gap) + ScrollChannel, height, columns);
        var widestTiles = Math.Floor((Widest - ScrollChannel) / (TileSize + Gap)) * (TileSize + Gap) + ScrollChannel;
        return (Math.Clamp(window.Width - 96, 280, widestTiles), height, columns);
    }

#if DEBUG
    // The offline layout probe: the real dialog over synthetic history and pictures, looked at once it has loaded.
    // Copying goes to the probe rather than to the clipboard of whoever runs it.
    private Func<PhotoGalleryDialog, Task>? probe;
    private ElementTheme? probeTheme;
    internal Func<string, bool>? ProbeClipboard { get; private set; }
    internal ListView ProbeEntries => entries;
    internal Grid? ProbeTitle => dialog?.Title as Grid;
    internal Grid? ProbeContent => dialog?.Content as Grid;
    internal ContentDialog? ProbeDialog => dialog;
    internal int ProbeColumns => laidOutColumns;
    internal static (double Width, double Height, int Columns) ProbeContentSize(Windows.Foundation.Size window, SharedContentKind section) =>
        ContentSize(window, section);
    internal static async Task<ChatMessage?> ProbeAsync(ChatSummary chat, XamlRoot root, IChatReader reader, IMediaReader media,
        MergedConversations merges, ElementTheme theme, SharedContentKind section, Func<string, bool> clipboard, Func<PhotoGalleryDialog, Task> inspect)
    {
        var gallery = new PhotoGalleryDialog(chat, reader, null, merges)
        {
            section = section, media = media, probe = inspect, probeTheme = theme, ProbeClipboard = clipboard,
        };
        try { return await gallery.ShowCoreAsync(root); }
        finally { gallery.lifetime.Cancel(); gallery.lifetime.Dispose(); }
    }
#endif

    private async Task InitializeAsync()
    {
        if (visibleHistory is not null)
        {
            CopyVisibleHistory();
            return;
        }
        await LoadPageAsync(null);
    }

    private void CopyVisibleHistory()
    {
        foreach (var row in visibleHistory!.Messages)
        {
            messages[MessageIdentity.Key(row.Message)] = row.Message;
            sources.TryAdd(row.Message.ChatId, row.SourceChat);
        }
        hasMore = visibleHistory.HasMore;
    }

    private ScrollViewer? scroller;
    private void WatchForTheEnd()
    {
        if (scroller is not null || FindScroller(photos) is not { } found) return;
        scroller = found;
        found.ViewChanged += async (_, _) =>
        {
            // Within a tile's height of the end. LoadEarlierAsync is already guarded against running twice and
            // against there being nothing more, so a burst of scroll events costs one load at most, and the next
            // page needs another scroll rather than chaining to the end of the conversation on its own.
            if (busy || !hasMore || found.ScrollableHeight <= 0) return;
            if (found.VerticalOffset < found.ScrollableHeight - 200) return;
            await LoadEarlierAsync();
        };
        found.SizeChanged += async (_, _) => await FillAsync();
        _ = FillAsync();
    }

    // Scrolling is the whole affordance, so a grid that cannot be scrolled has none: a conversation whose recent
    // messages hold no photos at all opens an empty gallery with earlier messages still to read, and nothing to do
    // about it. Pages are read until there is something to scroll. Bounded, because a long conversation with no
    // photos in it would otherwise be walked to its beginning on opening.
    private const int AutomaticFills = 5;
    private int fills;
    private async Task FillAsync()
    {
        while (section == SharedContentKind.Media && hasMore && !busy && fills < AutomaticFills && scroller is { ScrollableHeight: <= 0 } &&
            !lifetime.IsCancellationRequested)
        {
            fills++;
            var before = ordered.Count;
            await LoadEarlierAsync();
            // A page that added nothing and left nothing more to ask for is the end, whatever the count says.
            if (ordered.Count == before && !hasMore) return;
        }
    }

    // A GridView builds its own scroller inside its template, so it exists only once the control has loaded.
    private static ScrollViewer? FindScroller(DependencyObject from)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(from); index++)
        {
            var child = VisualTreeHelper.GetChild(from, index);
            if (child is ScrollViewer found) return found;
            if (FindScroller(child) is { } nested) return nested;
        }
        return null;
    }

    private async Task LoadEarlierAsync()
    {
        if (busy || !hasMore || lifetime.IsCancellationRequested) return;
        SetBusy(true);
        try
        {
            if (visibleHistory is not null)
            {
                await visibleHistory.LoadOlderCommand.ExecuteAsync(null);
                lifetime.Token.ThrowIfCancellationRequested();
                CopyVisibleHistory();
            }
            else await LoadPageAsync(cursor);
            Rebuild();
        }
        catch (OperationCanceledException) { }
        catch { status.Text = "Earlier content could not be loaded. Try again."; }
        finally { SetBusy(false); }
    }

    private async Task LoadPageAsync(string? olderThan)
    {
        var page = await reader.GetMessagesAsync(targetChatId, olderThan, lifetime.Token);
        // Read through the router, which says what its helper handed out (MediaNews) — for Google Messages and
        // Instagram only: Messenger's "unavailable" can be an expired address being fetched again, which a page read
        // proves nothing about, and naming it here as well would call such pictures gone and take them off the wall.
        foreach (var message in page.Items) messages[MessageIdentity.Key(message)] = message;
        var next = page.OldestCursor;
        hasMore = page.HasMore && next is not null && next != cursor;
        cursor = next;
    }

    private AttachmentImage TileFor(MessageAttachment attachment, string identity, bool isVideo, ChatMessage? message)
    {
        if (tiles.TryGetValue(identity, out var held)) return held;
        var tile = new AttachmentImage(App.Ports.MediaReader, attachment, TileSize, TileSize,
            cropToFill: true, openMedia: OpenOverGalleryAsync, alwaysPlayBadge: isVideo)
        {
            Margin = new Thickness(0, 0, Gap, Gap),
            // A gallery tile is not drawn in its message's row, so it is told which message it belongs to: that is how it
            // knows whether its provider has handed the picture out yet.
            Origin = message is null ? null : (message.ChatId, [message.Id]),
        };
        // A picture the provider has lost takes its tile with it rather than leaving a hole in the wall. It is still
        // counted, because "63 photos" when the conversation plainly had more is its own kind of wrong. Only one its
        // provider said was gone after handing its message out: a picture not handed out yet stays, a quiet tile that
        // fills in when it comes.
        tile.MediaGone += (_, _) => { if (lost.Add(identity)) Rebuild(); };
        tiles[identity] = tile;
        return tile;
    }

    // Opened over the gallery rather than instead of it. The dialog stays where it is, so the tile is still on
    // screen for the photo to grow out of and to shrink back onto, and closing the photo lands back on the wall of
    // pictures — which is where somebody looking through a gallery expects to be.
    private async Task OpenOverGalleryAsync(MessageAttachment selected, PhotoOpenOrigin? openFrom)
    {
        // A clip opens on its own. The viewer walks a set of photographs with the arrow keys, and stepping from a
        // picture into a video and back is not what those keys mean; the conversation opens a video the same way.
        var set = ThreadPhotos.IsVideo(selected) ? [selected] : CurrentAttachments();
        var picked = new PhotoGallerySelection(selected, set);
        await App.Ports.OpenMediaFromGalleryAsync(picked, photos.XamlRoot, openFrom);
    }

    private void Rebuild(string? failure = null)
    {
        if (section != SharedContentKind.Media)
        {
            RebuildEntries(failure);
            return;
        }
        // Newest first by default. A conversation's photos are read the way its messages are: the most recent matter
        // most.
        var byTime = messages.Values.OrderByDescending(message => message.Timestamp)
            .ThenByDescending(message => message.SortKey, StringComparer.Ordinal)
            .ThenByDescending(message => message.Id, StringComparer.Ordinal).ToArray();
        var all = ThreadPhotos.DatedMedia(byTime)
            .Where(item => Identity(item.Attachment) is { } id && !lost.Contains(id))
            .ToArray();
        // Which message each picture came in, for its tile (TileFor). The newest copy of a picture wins, as in the list.
        var origins = new Dictionary<string, ChatMessage>(StringComparer.Ordinal);
        foreach (var message in byTime)
            foreach (var item in message.Attachments)
                if (Identity(item) is { } id) origins.TryAdd(id, message);
        holdsVideo = all.Any(item => item.IsVideo);
        var dated = all.Where(item => showing switch
        {
            MediaKind.Photos => !item.IsVideo,
            MediaKind.Videos => item.IsVideo,
            _ => true,
        }).ToList();
        if (oldestFirst) dated.Reverse();

        var now = DateTimeOffset.Now;
        ordered.Clear();
        var wanted = new List<(string Heading, List<AttachmentImage> Tiles)>();
        foreach (var photo in dated)
        {
            var identity = Identity(photo.Attachment)!;
            var tile = TileFor(photo.Attachment, identity, photo.IsVideo, origins.GetValueOrDefault(identity));
            ordered.Add(tile);
            var heading = PhotoGalleryGrouping.Heading(photo.At, now);
            if (wanted.Count == 0 || wanted[^1].Heading != heading) wanted.Add((heading, []));
            wanted[^1].Tiles.Add(tile);
        }

        // Reconciled rather than rebuilt. A tile taken out of the tree and put back loses its picture and fetches it
        // again, so a group whose heading and leading tiles are unchanged keeps them and only takes the new ones —
        // which is every group but the last when earlier photos arrive.
        for (var index = 0; index < wanted.Count; index++)
        {
            var (heading, want) = wanted[index];
            if (index < groups.Count && groups[index].Heading != heading)
                while (groups.Count > index) groups.RemoveAt(groups.Count - 1);
            if (index == groups.Count) groups.Add(new PhotoGalleryGroup(heading));
            var group = groups[index];
            var keep = 0;
            while (keep < group.Count && keep < want.Count && ReferenceEquals(group[keep], want[keep])) keep++;
            while (group.Count > keep) group.RemoveAt(group.Count - 1);
            for (var at = keep; at < want.Count; at++) group.Add(want[at]);
        }
        while (groups.Count > wanted.Count) groups.RemoveAt(groups.Count - 1);

        kinds.Visibility = holdsVideo ? Visibility.Visible : Visibility.Collapsed;
        earlier.Visibility = hasMore ? Visibility.Visible : Visibility.Collapsed;
        WriteStatus(failure);
    }

    private void WriteStatus(string? failure = null)
    {
        // One place says it. A bar along the bottom repeating the count line would cost a strip of the height that
        // belongs to pictures, and say nothing the line above the grid has not already said.
        // Named for what is actually on screen: photographs, or items once a video is among them, or videos
        // while it is filtered to those.
        status.Text = failure ?? PhotoGalleryStatus.Describe(ordered.Count, lost.Count, hasMore,
            showing == MediaKind.Videos ? "video" : holdsVideo ? "item" : "photo");
    }

    // The list as it stands now, rather than as it stood when a tile was made. A tile kept across a rebuild would
    // otherwise hand the viewer the set of photos that existed before earlier ones were loaded.
    private MessageAttachment[] CurrentAttachments() =>
        [.. ordered.Select(tile => tile.Attachment).Where(a => !ThreadPhotos.IsVideo(a))];

    private void SetBusy(bool value)
    {
        busy = value;
        progress.IsActive = value;
        progress.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        earlier.IsEnabled = !value;
        if (value) status.Text = "Loading shared content…";
    }
}
