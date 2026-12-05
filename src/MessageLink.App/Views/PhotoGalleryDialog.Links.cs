using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace MessageLink.App.Views;

// The Links tab. Every link is readable where it sits: its title when it has a real one, then the whole address, then
// when and where it was shared. The row opens the link; Copy, and a menu with Go to message, sit on the row itself.
internal sealed partial class PhotoGalleryDialog
{
    // A row narrower than this gives its text the room Copy's word would take.
    private const double NarrowRow = 480;
    // Which service each conversation is, by its id, named once per dialog. The merged conversations know every
    // conversation in the list and every member of a merged one, and which account each is on; the visible history
    // adds the conversation each of its rows came from.
    private readonly MergedConversations? merges;
    private readonly Dictionary<string, ChatSummary> sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> services = new(StringComparer.Ordinal);
    private IMediaReader? media;
    private IMediaReader Media => media ??= App.Ports.MediaReader;
    // The message Go to message chose. The dialog closes first, and whoever opened it takes the conversation there.
    private ChatMessage? goTo;

    // Parsed once. ThemeResource inside markup follows the dialog's own theme, including a change while it is open;
    // a brush looked up in code would keep the ink of whichever theme was current when the row was made.
    private static DataTemplate? linkTemplate;
    private static DataTemplate LinkTemplate => linkTemplate ??= (DataTemplate)XamlReader.Load(
        """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Grid>
            <Grid.ColumnDefinitions>
              <ColumnDefinition Width="Auto"/>
              <ColumnDefinition Width="*"/>
              <ColumnDefinition Width="Auto"/>
            </Grid.ColumnDefinitions>
            <Border x:Name="Thumbnail" Width="56" Height="56" CornerRadius="6" VerticalAlignment="Top" Margin="0,2,12,0"
                    Background="{ThemeResource SubtleFillColorSecondaryBrush}" Visibility="Collapsed">
              <Grid>
                <FontIcon x:Name="ThumbnailGlyph" Glyph="&#xE71B;" FontSize="20" Visibility="Collapsed"
                          Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
                <Image x:Name="ThumbnailImage" Width="56" Height="56" Stretch="UniformToFill"/>
              </Grid>
            </Border>
            <StackPanel Grid.Column="1" Spacing="2" VerticalAlignment="Center">
              <TextBlock x:Name="TitleText" FontSize="14" FontWeight="SemiBold" TextWrapping="NoWrap" TextTrimming="CharacterEllipsis"/>
              <TextBlock x:Name="AddressText" FontSize="13" TextWrapping="Wrap" MaxLines="3" TextTrimming="CharacterEllipsis"
                         IsTextSelectionEnabled="True"><Run FontWeight="SemiBold"/><Run Foreground="{ThemeResource TextFillColorSecondaryBrush}"/></TextBlock>
              <TextBlock x:Name="DetailText" FontSize="12" TextWrapping="Wrap" MaxLines="2" TextTrimming="CharacterEllipsis"
                         Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
            </StackPanel>
            <Button x:Name="CopyButton" Grid.Column="2" VerticalAlignment="Center" MinWidth="88" Padding="10,5,10,5" Margin="12,0,0,0" Opacity="0"
                    IsHitTestVisible="False">
              <StackPanel Orientation="Horizontal" Spacing="6">
                <FontIcon x:Name="CopyGlyph" Glyph="&#xE8C8;" FontSize="13"/>
                <TextBlock x:Name="CopyLabel" Text="Copy" FontSize="12"/>
              </StackPanel>
            </Button>
          </Grid>
        </DataTemplate>
        """);

    private ListViewItem LinkRow(SharedContentItem item, Uri link)
    {
        var layout = (Grid)LinkTemplate.LoadContent();
        T Part<T>(string name) => (T)layout.FindName(name);
        var title = SharedLinkPresentation.Title(item.Title, link);
        var (host, rest) = SharedLinkPresentation.Address(link);
        var detail = SharedLinkPresentation.Detail(item.Message.Timestamp, ServiceOf(item.Message.ChatId));

        var heading = Part<TextBlock>("TitleText");
        heading.Text = title ?? "";
        heading.Visibility = title is null ? Visibility.Collapsed : Visibility.Visible;
        var address = Part<TextBlock>("AddressText");
        ((Run)address.Inlines[0]).Text = host;
        ((Run)address.Inlines[1]).Text = rest;
        // The address is text to read and select, so a right-click on it is the row's menu like anywhere else on the row.
        address.ContextFlyout = null;
        Part<TextBlock>("DetailText").Text = detail;
        if (item.Attachment is { } preview && Identity(preview) is not null) ShowThumbnail(layout, preview, item.Message);

        var row = new ListViewItem
        {
            Content = layout, Tag = item, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 8, 12, 8),
        };
        layout.Tag = item;
        AutomationProperties.SetName(row, string.Join(", ", new[] { title, host + rest, detail }.OfType<string>()));
        // The address as the link itself spells it, scheme and escapes included.
        ToolTipService.SetToolTip(row, link.AbsoluteUri);

        var copy = Part<Button>("CopyButton");
        var copyLabel = Part<TextBlock>("CopyLabel");
        var copyGlyph = Part<FontIcon>("CopyGlyph");
        AutomationProperties.SetName(copy, "Copy link");
        ToolTipService.SetToolTip(copy, "Copy link (Ctrl+C)");
        // In a narrow row Copy keeps only its symbol, so the address and the line under it keep the room. It is as wide
        // saying Copied as saying Copy, so nothing beside it moves when it changes.
        layout.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < NarrowRow;
            copyLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            copy.MinWidth = narrow ? 0 : 88;
            copy.Margin = new Thickness(narrow ? 8 : 12, 0, 0, 0);
        };
        // Copy shows while the pointer is on the row, while focus is anywhere in it, and while it says Copied. Hidden, it
        // takes no clicks or taps: those belong to the row, which opens the link. It stays focusable and in the
        // accessibility tree, and focus reaching it is what shows it.
        var pointerOver = false;
        var copying = 0;
        void Reveal()
        {
            DependencyObject? focused = row.XamlRoot is { } xamlRoot ? FocusManager.GetFocusedElement(xamlRoot) as UIElement : null;
            while (focused is not null && !ReferenceEquals(focused, row)) focused = VisualTreeHelper.GetParent(focused);
            var shown = pointerOver || focused is not null || copying > 0;
            copy.Opacity = shown ? 1 : 0;
            copy.IsHitTestVisible = shown;
        }
        // Only a hovering pointer reveals it. A finger, or a pen already touching, arrives in the same moment as its tap,
        // and revealing Copy then would put the button under a tap meant to open the link.
        row.PointerEntered += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse && e.Pointer.IsInContact) return;
            pointerOver = true; Reveal();
        };
        row.PointerExited += (_, _) => { pointerOver = false; Reveal(); };
        row.PointerCanceled += (_, _) => { pointerOver = false; Reveal(); };
        row.GotFocus += (_, _) => Reveal();
        row.LostFocus += (_, _) => Reveal();

        async Task CopyAsync(string via)
        {
            if (!CopyText(link.AbsoluteUri)) { status.Text = "Could not copy this link. Try again."; return; }
            MessageLink.App.Services.AppLog.Write($"shared link copied via={via}");
            copying++;
            copyLabel.Text = "Copied";
            copyGlyph.Glyph = ((char)0xE73E).ToString();
            Reveal();
            try { await Task.Delay(1500); }
            finally
            {
                if (--copying == 0)
                {
                    copyLabel.Text = "Copy";
                    copyGlyph.Glyph = ((char)0xE8C8).ToString();
                }
                Reveal();
            }
        }
        copy.Click += async (_, _) => await CopyAsync("button");
        // Ctrl+C on the row itself. Text selected in the address copies itself: it has focus then, not the row.
        row.KeyDown += async (_, key) =>
        {
            if (key.Key != VirtualKey.C || !ReferenceEquals(key.OriginalSource, row) ||
                (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) == 0) return;
            key.Handled = true;
            await CopyAsync("keys");
        };

        var menu = new MenuFlyout();
        var open = new MenuFlyoutItem { Text = SharedLinkPresentation.OpenLabel(link), Icon = new FontIcon { Glyph = ((char)0xE8A7).ToString() } };
        open.Click += async (_, _) => await OpenLinkAsync(link);
        var copyItem = new MenuFlyoutItem { Text = "Copy link", Icon = new FontIcon { Glyph = ((char)0xE8C8).ToString() }, KeyboardAcceleratorTextOverride = "Ctrl+C" };
        copyItem.Click += async (_, _) => await CopyAsync("menu");
        var message = new MenuFlyoutItem { Text = "Go to message", Icon = new FontIcon { Glyph = ((char)0xE8BD).ToString() } };
        message.Click += (_, _) =>
        {
            goTo = item.Message;
            dialog?.Hide();
        };
        menu.Items.Add(open); menu.Items.Add(copyItem); menu.Items.Add(message);
        row.ContextFlyout = menu;
        return row;
    }

    private static Task OpenLinkAsync(Uri link) => Windows.System.Launcher.LaunchUriAsync(link).AsTask();

    private bool CopyText(string text)
    {
#if DEBUG
        if (ProbeClipboard is { } capture) return capture(text);
#endif
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            return true;
        }
        catch (Exception) { return false; }
    }

    // A fixed square, cropped to fill, over the preview's media tile (MediaTile): when to ask, wait and ask again is the
    // tile's, as for every other picture, and the pixels are the app's shared cache, so a picture the conversation already
    // decoded is here at once and one found gone folds the conversation's card too. The square is part of the row from the
    // start so nothing moves when the picture arrives; what it shows meanwhile is SharedLinkPresentation.Thumbnail's.
    private void ShowThumbnail(Grid layout, MessageAttachment preview, ChatMessage message)
    {
        var frame = (Border)layout.FindName("Thumbnail");
        var image = (Image)layout.FindName("ThumbnailImage");
        var glyph = (FontIcon)layout.FindName("ThumbnailGlyph");
        frame.Visibility = Visibility.Visible;
        AutomationProperties.SetAccessibilityView(frame, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var tile = new MediaTile<BitmapImage>(preview, () => (message.ChatId, [message.Id]), App.Ports.MediaNews, false, AttachmentPreviews.For(Media),
            TimeProvider.System, ProgressIndicator.Launched, MessageLink.App.Services.AppLog.Write);
        void Draw()
        {
            var shows = SharedLinkPresentation.Thumbnail(tile.State.Kind);
            image.Source = shows == LinkThumbnail.Picture ? tile.Picture : null;
            glyph.Visibility = shows == LinkThumbnail.LinkSymbol ? Visibility.Visible : Visibility.Collapsed;
        }
        tile.Changed += (_, _) => Draw();
        tile.PictureChanged += (_, _) => Draw();
        Draw();
        // Only rows that are actually realized ask for their picture, and again when realized again. WinUI raises Unloaded
        // while re-parenting a row that stays on screen; only a real one hides the tile (as AttachmentImage does).
        frame.Loaded += (_, _) => tile.Shown();
        frame.Unloaded += (_, _) => { if (!frame.IsLoaded) tile.Hidden(); };
    }

    // The service a message came through, from its own conversation rather than its id wherever that can be found.
    private string? ServiceOf(string chatId)
    {
        if (!services.TryGetValue(chatId, out var name))
            services[chatId] = name = SharedLinkPresentation.ServiceFor(chatId, sources.GetValueOrDefault(chatId) ?? chat, merges);
        return name;
    }
}
