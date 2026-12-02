using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

/// <summary>One conversation in the Ctrl+Tab switcher: the conversation, the service it is named by, and whether the
/// chat list is showing service badges (Ctrl+Shift+I), which the switcher follows.</summary>
internal sealed record RecentSwitcherEntry(ChatSummary Chat, string Service, bool ShowBadge = true);

/// <summary>
/// The Ctrl+Tab switcher's card, laid out as Windows lays out Alt+Tab: the recent conversations left to right, newest
/// first, each a tile with a large round avatar (the chat list's own ChatAvatar, with its service badge) and the name
/// under it on one line, and the tile the next release of Ctrl opens framed the way a selected grid item is. As many tiles
/// as the window has room for show at once (RecentSwitcherStrip); the strip scrolls to keep the framed one in view. Built
/// in code so a probe can host it alone. It only lists: nothing here opens or reads anything, and a click only reports
/// which tile it was.
/// </summary>
internal sealed class RecentSwitcherView : UserControl
{
    // 64 px: the photo cache decodes avatars at 96 px, so a face is drawn from a full-size picture up to 150 % scaling.
    public const double AvatarSize = 64, BadgeSize = 24;

    // Tiles kept between uses, by conversation. A new ChatAvatar starts its own picture pass the moment it is given a
    // conversation, and for a conversation with no picture kept on this PC that pass asks its service (an Instagram group
    // with no picture of its own asks Instagram for the conversation, and again six seconds later). Building every tile
    // afresh on every Ctrl+Tab, quick taps included, would turn a keyboard shortcut into provider requests. A kept tile whose
    // conversation still looks the same is shown again as it is, and its avatar does not ask again.
    private const int KeptTileLimit = 24;
    private readonly Dictionary<string, Tile> kept = new(StringComparer.Ordinal);
    private readonly StackPanel strip = new() { Orientation = Orientation.Horizontal, Spacing = RecentSwitcherStrip.Spacing };
    private readonly ScrollViewer scroller;
    private readonly List<Tile> items = [];
    private int highlighted = -1, firstVisible, visible;

    internal sealed record Tile(Grid Element, Border Highlight, ChatAvatar Avatar, ServiceBadge Badge, TextBlock Title, TextBlock Service);

    /// <summary>A tile was clicked; the argument is its index.</summary>
    public event EventHandler<int>? RowInvoked;

    public RecentSwitcherView()
    {
        scroller = new ScrollViewer
        {
            Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled, IsTabStop = false,
            Height = RecentSwitcherStrip.TileHeight,
        };
        // The theme brushes are named in markup so they follow the theme the card is drawn in, high contrast included.
        // The card fill is translucent by design, so an opaque base sits beneath it and nothing behind shows through.
        var card = Load<Border>("""<Border Background="{ThemeResource CardBackgroundFillColorDefaultBrush}" BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}" BorderThickness="1" CornerRadius="8" Padding="12"/>""");
        card.Child = scroller;
        var surface = Load<Border>("""<Border Background="{ThemeResource SolidBackgroundFillColorBaseBrush}" CornerRadius="8"/>""");
        surface.Child = card;
        // Lifted off the window as Alt+Tab's panel is: the depth a flyout casts from.
        surface.Shadow = new ThemeShadow();
        surface.Translation = new System.Numerics.Vector3(0, 0, 32);
        Content = surface;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, "Recent conversations");
    }

    public IReadOnlyList<Tile> Rows => items;
    public int Highlighted => highlighted;
    /// <summary>How many tiles show at once, and the first of them.</summary>
    public int VisibleCount => visible;
    public int FirstVisible => firstVisible;
    /// <summary>The card's size for its tiles: fixed while the highlight moves.</summary>
    public double PanelWidth => RecentSwitcherStrip.Width(visible);
    public double PanelHeight => RecentSwitcherStrip.Height;

    /// <summary>How many of the tiles the last <see cref="SetEntries"/> listed had to be built rather than kept.</summary>
    public int LastBuilt { get; private set; }

    /// <param name="availableWidth">The room the card may take across; tiles past it are reached by scrolling.</param>
    public void SetEntries(IReadOnlyList<RecentSwitcherEntry> entries, int highlight, double availableWidth = double.PositiveInfinity)
    {
        foreach (var tile in items) tile.Highlight.Visibility = Visibility.Collapsed;
        strip.Children.Clear(); items.Clear(); highlighted = -1;
        LastBuilt = 0;
        foreach (var entry in entries)
        {
            if (kept.TryGetValue(entry.Chat.Id, out var tile)) Update(tile, entry);
            else
            {
                tile = Build(entry);
                var element = tile.Element;
                // The index is looked up when clicked: a kept tile can sit at a different place in the next use.
                element.Tapped += (_, args) =>
                {
                    args.Handled = true;
                    var at = items.FindIndex(item => ReferenceEquals(item.Element, element));
                    if (at >= 0) RowInvoked?.Invoke(this, at);
                };
                kept[entry.Chat.Id] = tile;
                LastBuilt++;
            }
            items.Add(tile);
            strip.Children.Add(tile.Element);
        }
        // Conversations that have left the recent list are let go once the kept tiles outnumber any one list's worth.
        if (kept.Count > KeptTileLimit)
        {
            var listed = entries.Select(entry => entry.Chat.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in kept.Keys.Where(id => !listed.Contains(id)).ToArray()) kept.Remove(id);
        }
        visible = RecentSwitcherStrip.Visible(items.Count, availableWidth);
        scroller.Width = Math.Max(0, PanelWidth - 2 * (RecentSwitcherStrip.Inset + RecentSwitcherStrip.Stroke));
        Width = PanelWidth;
        Height = PanelHeight;
        // The previous use may have left the strip scrolled along.
        firstVisible = 0;
        scroller.ChangeView(0, null, null, true);
        Highlight(highlight);
    }

    /// <summary>Moves the frame to one tile, scrolling the strip just far enough to show it when not every tile fits.</summary>
    public void Highlight(int index)
    {
        if (index == highlighted || index >= items.Count) return;
        if (highlighted >= 0 && highlighted < items.Count) items[highlighted].Highlight.Visibility = Visibility.Collapsed;
        highlighted = index;
        if (index < 0) return;
        items[index].Highlight.Visibility = Visibility.Visible;
        var first = RecentSwitcherStrip.FirstVisible(index, firstVisible, visible, items.Count);
        if (first != firstVisible) { firstVisible = first; scroller.ChangeView(RecentSwitcherStrip.Offset(first), null, null, true); }
    }

    // A kept tile brought up to date. A dependency property set to the value it already holds changes nothing, and an
    // avatar whose conversation, source, members and override are unchanged returns without asking for its picture
    // again; one whose picture really changed asks once, as the list's own row does.
    private static void Update(Tile tile, RecentSwitcherEntry entry)
    {
        var chat = entry.Chat;
        var avatar = tile.Avatar;
        avatar.OverrideId = AvatarOverrideIdentity.ForChat(chat);
        avatar.DisplayName = chat.Title;
        avatar.SourceUrl = chat.AvatarUrl;
        avatar.AvatarColor = chat.AvatarColor;
        avatar.Members = chat.Participants;
        avatar.IsGroup = chat.Type == "group";
        tile.Badge.Network = entry.Service;
        tile.Title.Text = chat.Title;
        tile.Service.Text = entry.Service;
        ShowService(tile, entry.ShowBadge);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tile.Element, $"{chat.Title}, {entry.Service}");
    }

    // The badge on the face, as the chat list draws it, when the list shows badges; the service's name under the
    // conversation's when it does not, so which service a tile is never depends on the badge alone.
    private static void ShowService(Tile tile, bool badge)
    {
        tile.Badge.Visibility = badge ? Visibility.Visible : Visibility.Collapsed;
        tile.Service.Visibility = badge ? Visibility.Collapsed : Visibility.Visible;
    }

    private static Tile Build(RecentSwitcherEntry entry)
    {
        var chat = entry.Chat;
        var element = new Grid { Width = RecentSwitcherStrip.TileWidth, Height = RecentSwitcherStrip.TileHeight, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        // A selected grid item's look: a subtle fill inside a 2 px accent frame on an 8 px rounded tile.
        var highlight = Load<Border>("""<Border CornerRadius="8" BorderThickness="2" Background="{ThemeResource SubtleFillColorSecondaryBrush}" BorderBrush="{ThemeResource AccentFillColorDefaultBrush}" Visibility="Collapsed"/>""");
        element.Children.Add(highlight);
        var content = new StackPanel { Padding = new Thickness(8), Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        var face = new Grid { Width = AvatarSize, Height = AvatarSize, HorizontalAlignment = HorizontalAlignment.Center };
        var avatar = new ChatAvatar
        {
            Width = AvatarSize, Height = AvatarSize,
            ChatId = chat.Id, OverrideId = AvatarOverrideIdentity.ForChat(chat), DisplayName = chat.Title, SourceUrl = chat.AvatarUrl,
            AvatarColor = chat.AvatarColor, Members = chat.Participants, IsGroup = chat.Type == "group",
        };
        face.Children.Add(avatar);
        // The list's badge (18 px on a 42 px face, overhanging by 3), scaled with the face.
        var badge = new ServiceBadge { Network = entry.Service, Width = BadgeSize, Height = BadgeSize, Margin = new Thickness(0, 0, -4, -4),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        face.Children.Add(badge);
        content.Children.Add(face);
        var text = new StackPanel { Spacing = 0 };
        var title = new TextBlock { Text = chat.Title, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, MaxLines = 1 };
        var service = Load<TextBlock>("""<TextBlock FontSize="12" TextAlignment="Center" Foreground="{ThemeResource TextFillColorSecondaryBrush}" TextTrimming="CharacterEllipsis" TextWrapping="NoWrap" MaxLines="1"/>""");
        service.Text = entry.Service;
        text.Children.Add(title); text.Children.Add(service);
        content.Children.Add(text);
        element.Children.Add(content);
        ToolTipService.SetToolTip(element, chat.Title);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(element, $"{chat.Title}, {entry.Service}");
        var tile = new Tile(element, highlight, avatar, badge, title, service);
        ShowService(tile, entry.ShowBadge);
        return tile;
    }

    private static T Load<T>(string element) =>
        (T)XamlReader.Load(element.Insert(element.IndexOf(' '), " xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\""));
}
