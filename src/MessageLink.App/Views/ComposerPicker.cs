using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// One picker above the composer, with an Emoji tab, a GIF tab and a Replies tab. The emoji tab stands in for the
// Windows panel, whose own GIF tab offers results this app cannot attach. A GIF is a thing you pick, not a form you
// fill in, so choosing one stages it and the picker closes, the same shape as choosing an emoji.
//
// The picker is built once per conversation view and reused, so both tabs keep their search, their results and their
// decoded previews between openings. Nothing here talks to a provider: the emoji tab hands glyphs to the composer and
// the GIF tab hands a chosen GIF back to the view, which owns the transfer. The Replies tab puts a quick reply into the
// composer, the same way an emoji goes in; it never sends. Quick replies are read from this PC's protected store each
// time the picker opens, so one saved in another window, or restored from a backup, is there the next time.
internal sealed class ComposerPicker
{
    internal const int Columns = 8, Tile = 40, PanelWidth = Columns * Tile + 24;

    private readonly Func<string, bool> insertText;
    private readonly Func<CatalogGif, Task<string?>> chooseGif;
    private readonly Func<string?> gifKey;
    private readonly Action gifKeyMissing;
    private readonly IGifCatalog catalog;
    private readonly PrivateState? state;

    private readonly Flyout flyout;
    private readonly SelectorBar bar;
    private readonly SelectorBarItem emojiTab, gifTab, repliesTab;
    // What the last opening of any picker showed of the GIF tab, so the log says when it changes rather than every time.
    private static bool? gifTabLogged;
    private readonly Grid emojiPanel, gifPanel, repliesPanel;

    // Emoji tab.
    private readonly TextBox emojiSearch;
    private readonly Button toneButton;
    private readonly GridView emojiGrid;
    private readonly TextBlock emojiStatus;
    private readonly StackPanel categories;
    private Grid? emojiHost;
    private GridView? warmer;
    private readonly List<ToggleButton> categoryTabs = [];
    private string[] recents = [];
    private int tone, category, warmedItems;
    // Categories still to be drawn ahead, nearest need first, and when the picker was last touched.
    private readonly List<int> warmQueue = [];
    private long lastPickerUse;
    private bool pickerOpen, waitingForFrame;
    private const int PickerQuietMs = 150;
    // Small enough that drawing this many emoji for the first time still fits inside a frame.
    private const int WarmSliceSize = 6;
    private string? profile;
    private bool loaded, settingCategory;

    // GIF tab.
    private readonly TextBox gifSearch;
    private readonly GridView gifGrid;
    private readonly TextBlock gifStatus;
    private readonly Button moreGifs;
    private CancellationTokenSource? gifLifetime, gifRequest;
    private string gifQuery = "";
    private int gifOffset;
    private bool gifLoaded, staging, gifHasMore;
    private StackPanel gifSearchPanel = null!, gifSetupPanel = null!;
    private Button gifSetup = null!;
    // About the emoji tab's height, so moving between the tabs without a key doesn't make the picker jump.
    private const double GifSetupHeight = 320;

    // Replies tab.
    private readonly QuickReplyBook? quickReplies;
    private readonly Action manageQuickReplies;
    private readonly ListView repliesList;
    private readonly TextBlock repliesEmpty, repliesStatus;
    private readonly HyperlinkButton manageReplies;
    private int repliesVersion;

    internal ComposerPicker(Func<string, bool> insertText, Func<CatalogGif, Task<string?>> chooseGif,
        Func<string?> gifKey, Action gifKeyMissing, IGifCatalog catalog, PrivateState? state,
        QuickReplyBook? quickReplies, Action manageQuickReplies)
    {
        this.insertText = insertText; this.chooseGif = chooseGif; this.gifKey = gifKey;
        this.gifKeyMissing = gifKeyMissing; this.catalog = catalog; this.state = state;
        this.quickReplies = quickReplies; this.manageQuickReplies = manageQuickReplies;

        emojiSearch = SearchBox("Search emoji");
        toneButton = new Button { Width = 36, Height = 32, Padding = new Thickness(0), FontSize = 18 };
        ToolTipService.SetToolTip(toneButton, "Skin tone");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toneButton, "Skin tone");
        emojiGrid = Tiles(240, """
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <TextBlock Text="{Binding Glyph}" FontSize="22" Width="32" Height="32"
                         TextAlignment="Center" VerticalAlignment="Center"
                         AutomationProperties.Name="{Binding Name}" ToolTipService.ToolTip="{Binding Name}"/>
            </DataTemplate>
            """);
        emojiGrid.ItemClick += (_, args) => { if (args.ClickedItem is EmojiChoice choice) Insert(choice.Glyph); };
        emojiStatus = Status();
        categories = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        emojiPanel = BuildEmojiPanel();

        gifSearch = SearchBox("Search GIFs");
        gifGrid = Tiles(300, """
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Grid Width="154" Height="116" CornerRadius="4">
                <Image Source="{Binding Preview}" Stretch="UniformToFill"
                       AutomationProperties.Name="{Binding Title}" ToolTipService.ToolTip="{Binding Title}"/>
              </Grid>
            </DataTemplate>
            """);
        gifGrid.ItemClick += async (_, args) => { if (args.ClickedItem is CatalogGif gif) await StageAsync(gif); };
        gifStatus = Status();
        moreGifs = new Button { Content = "More GIFs", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left };
        moreGifs.Click += async (_, _) => { if (!staging) await LoadGifsAsync(next: true); };
        gifPanel = BuildGifPanel();

        repliesList = new ListView
        {
            Height = RepliesHeight, Width = PanelWidth, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None, Visibility = Visibility.Collapsed,
            ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                  <StackPanel Padding="0,6,0,6" Spacing="2" AutomationProperties.Name="{Binding Name}">
                    <TextBlock Text="{Binding Name}" TextTrimming="CharacterEllipsis" TextWrapping="NoWrap"/>
                    <TextBlock Text="{Binding Preview}" FontSize="12" MaxLines="1" TextTrimming="CharacterEllipsis" TextWrapping="NoWrap"
                               Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
                  </StackPanel>
                </DataTemplate>
                """),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(repliesList, "Quick replies");
        repliesList.ItemClick += (_, args) => { if (args.ClickedItem is QuickReply reply) InsertReply(reply); };
        repliesEmpty = new TextBlock { Text = "No quick replies yet.", Visibility = Visibility.Collapsed, Margin = new Thickness(2, 4, 2, 4), Opacity = .78,
            VerticalAlignment = VerticalAlignment.Top };
        repliesStatus = Status();
        manageReplies = new HyperlinkButton { Content = "Manage quick replies…", HorizontalAlignment = HorizontalAlignment.Left };
        repliesPanel = BuildRepliesPanel();

        emojiTab = new SelectorBarItem { Text = "Emoji" };
        gifTab = new SelectorBarItem { Text = "GIF" };
        repliesTab = new SelectorBarItem { Text = "Replies" };
        bar = new SelectorBar();
        bar.Items.Add(emojiTab); bar.Items.Add(gifTab); bar.Items.Add(repliesTab);
        bar.SelectedItem = emojiTab;
        bar.SelectionChanged += async (_, _) => await TabChangedAsync(ReferenceEquals(bar.SelectedItem, gifTab) ? Tab.Gif
            : ReferenceEquals(bar.SelectedItem, repliesTab) ? Tab.Replies : Tab.Emoji);

        var content = new Grid { Width = PanelWidth, RowSpacing = 8 };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(emojiPanel, 1); Grid.SetRow(gifPanel, 1); Grid.SetRow(repliesPanel, 1);
        content.Children.Add(bar); content.Children.Add(emojiPanel); content.Children.Add(gifPanel); content.Children.Add(repliesPanel);

        flyout = new Flyout
        {
            Content = content, Placement = FlyoutPlacementMode.TopEdgeAlignedRight,
            // A narrow conversation pane would otherwise squash the picker to fit inside the window.
            ShouldConstrainToRootBounds = false,
        };
        flyout.Opened += async (_, _) => { pickerOpen = true; await OpenedAsync(); };
        // A search still in flight belongs to the picker that was open; the next opening starts its own.
        flyout.Closed += (_, _) =>
        {
            // Warming is for the picker. Once it is put away the person is usually typing, and drawing emoji they cannot
            // see costs them 200-380 ms of frozen window at a time while they do.
            pickerOpen = false;
            StopWaitingForFrame();
            gifRequest?.Cancel(); gifRequest?.Dispose(); gifRequest = null;
            gifLifetime?.Cancel(); gifLifetime?.Dispose(); gifLifetime = null;
            // The next opening reads the book again. Until that read answers, the Replies tab shows nothing rather than
            // this opening's list, or its empty line, standing in for replies added or deleted meanwhile.
            HideReplies();
        };
        // The dialog opens once the picker is out of the way: only one of them can be up.
        manageReplies.Click += (_, _) => { flyout.Hide(); manageQuickReplies(); };
        BuildCategories();
        UpdateToneButton();
    }

    // The GIF tab is always there. Without a GIPHY key it holds a short setup note that opens Settings,
    // so the feature can be found, instead of disappearing. Settled before the picker is drawn, so neither half appears
    // and then goes; a key saved or forgotten in Settings shows at the next opening.
    internal void Show(FrameworkElement anchor)
    {
        var gifs = Services.GiphyKeyStore.IsSaved;
        gifSearchPanel.Visibility = gifs ? Visibility.Visible : Visibility.Collapsed;
        gifSetupPanel.Visibility = gifs ? Visibility.Collapsed : Visibility.Visible;
        if (gifTabLogged != gifs) { gifTabLogged = gifs; Services.AppLog.Write($"gif tab search={gifs}"); }
        flyout.ShowAt(anchor);
    }

    private bool GifsReady => gifSearchPanel.Visibility == Visibility.Visible;

    internal static TextBox SearchBox(string placeholder)
    {
        var box = new TextBox { PlaceholderText = placeholder };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, placeholder);
        return box;
    }

    internal static TextBlock Status()
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, FontSize = 12, Margin = new Thickness(2, 0, 2, 0) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(text, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        return text;
    }

    internal static GridView Tiles(double height, string template)
    {
        var grid = new GridView
        {
            Height = height, Width = PanelWidth, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None,
            Padding = new Thickness(0), ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(template),
        };
        // Tight tiles: a grid view item's own padding and minimum size would space these out like list rows. Worth
        // having, not worth failing the picker for, so a style this runtime will not parse is simply skipped.
        try
        {
            grid.ItemContainerStyle = (Style)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
                <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="GridViewItem">
                  <Setter Property="Padding" Value="0"/>
                  <Setter Property="MinWidth" Value="0"/>
                  <Setter Property="MinHeight" Value="0"/>
                  <Setter Property="Margin" Value="1"/>
                </Style>
                """);
        }
        catch (Exception) { }
        return grid;
    }

    private Grid BuildEmojiPanel()
    {
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(toneButton, 1);
        header.Children.Add(emojiSearch); header.Children.Add(toneButton);
        emojiSearch.TextChanged += (_, _) => { lastPickerUse = Environment.TickCount64; RefreshEmoji(); };
        // Enter takes the first match, which is how a picker driven from the keyboard should behave.
        emojiSearch.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter) return;
            args.Handled = true;
            if (emojiGrid.ItemsSource is IReadOnlyList<EmojiChoice> { Count: > 0 } choices) Insert(choices[0].Glyph);
        };
        var categoryScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled, Content = categories,
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(header); panel.Children.Add(categoryScroll); panel.Children.Add(emojiGrid); panel.Children.Add(emojiStatus);
        // Windows rasterizes a colour emoji the first time it is drawn at a size, so each category would cost a visible
        // moment the first time it is opened and nothing afterwards. This second grid, laid out exactly like the real
        // one and all but invisible over it, is given each category in turn on idle turns, so the drawing happens
        // before the category is asked for. It has to be a real grid at its real size: an element arranged smaller than
        // it wants is layout-clipped, and clipped glyphs are not the ones that get drawn.
        warmer = Tiles(emojiGrid.Height, """
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <TextBlock Text="{Binding Glyph}" FontSize="22" Width="32" Height="32"
                         TextAlignment="Center" VerticalAlignment="Center"/>
            </DataTemplate>
            """);
        warmer.IsItemClickEnabled = false;
        warmer.IsHitTestVisible = false;
        warmer.Opacity = 0.004;
        warmer.VerticalAlignment = VerticalAlignment.Bottom;
        emojiHost = new Grid();
        emojiHost.Children.Add(panel); emojiHost.Children.Add(warmer);
        return emojiHost;
    }

    private Grid BuildGifPanel()
    {
        gifSearch.KeyDown += async (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter) return;
            args.Handled = true;
            if (!staging) await LoadGifsAsync(next: false);
        };
        var attribution = new Image
        {
            Source = new BitmapImage(new Uri("ms-appx:///Assets/PoweredByGiphy.png")),
            Width = 130, HorizontalAlignment = HorizontalAlignment.Left,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(attribution, "Powered By GIPHY");
        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(moreGifs, 1);
        footer.Children.Add(new Border
        {
            Child = attribution, Padding = new Thickness(6), CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Black), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        });
        footer.Children.Add(moreGifs);
        gifSearchPanel = new StackPanel { Spacing = 8 };
        gifSearchPanel.Children.Add(gifSearch); gifSearchPanel.Children.Add(gifGrid); gifSearchPanel.Children.Add(gifStatus); gifSearchPanel.Children.Add(footer);
        // Without a key: what GIF search needs and a way to Settings. The opening of Settings waits for the picker to close.
        gifSetupPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed, Height = GifSetupHeight, Padding = new Thickness(2, 4, 2, 0) };
        gifSetupPanel.Children.Add(new TextBlock { Text = "Set up GIF search", Style = ThemeResources.Style("BodyStrongTextBlockStyle") });
        gifSetupPanel.Children.Add(new TextBlock
        {
            Text = "Search and send GIFs from GIPHY. It needs a free key, which is kept on this PC.",
            TextWrapping = TextWrapping.Wrap, Opacity = .78,
        });
        gifSetup = new Button { Content = "Set up", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0),
            Style = ThemeResources.Style("AccentButtonStyle") };
        gifSetup.Click += (_, _) => { flyout.Hide(); gifKeyMissing(); };
        gifSetupPanel.Children.Add(gifSetup);
        // Collapsed until the GIF tab is chosen; the emoji tab is what the picker opens on.
        var host = new Grid { Visibility = Visibility.Collapsed };
        host.Children.Add(gifSearchPanel); host.Children.Add(gifSetupPanel);
        return host;
    }

    private void BuildCategories()
    {
        void Add(string glyph, string name, int index)
        {
            var tab = new ToggleButton { Content = new TextBlock { Text = glyph, FontSize = 16 }, Width = 34, Height = 32, Padding = new Thickness(0) };
            ToolTipService.SetToolTip(tab, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tab, name);
            tab.Click += (_, _) =>
            {
                if (settingCategory) return;
                // A category is a choice of what to show, not a switch that can be turned off.
                if (tab.IsChecked != true) { settingCategory = true; tab.IsChecked = true; settingCategory = false; return; }
                category = index;
                WarmSoonest(index - 1);
                emojiSearch.Text = "";
                RefreshEmoji();
            };
            categoryTabs.Add(tab); categories.Children.Add(tab);
        }
        Add("\U0001F551", "Recent", 0);
        for (var index = 0; index < EmojiCatalog.Groups.Count; index++) Add(EmojiCatalog.Groups[index].Glyph, EmojiCatalog.Groups[index].Name, index + 1);
    }

    private async Task OpenedAsync()
    {
        if (!loaded)
        {
            loaded = true;
            await LoadPreferencesAsync();
            // Nothing sent yet: Smileys is a better first view than an empty Recent.
            if (recents.Length == 0 && category == 0) category = 1;
            QueueWarming();
        }
        // Opened again with categories still to draw: warming picks up where it left off.
        WarmNextCategory();
        emojiSearch.Text = "";
        RefreshEmoji();
        var replies = LoadRepliesAsync();
        if (gifPanel.Visibility == Visibility.Visible) { FocusGifs(); if (GifsReady && !gifLoaded) await LoadGifsAsync(next: false); }
        else if (repliesPanel.Visibility == Visibility.Visible) { await replies; FocusReplies(); }
        else emojiSearch.Focus(FocusState.Programmatic);
        await replies;
    }

    // A few emoji drawn ahead per frame, so the cost of a category is paid before it is asked for instead of landing
    // on the first open in one lump. Nothing is drawn while the GIF tab is up, or while the picker is closed: warming
    // exists for the picker, and a person who has put it away is usually typing.
    //
    // What costs is the drawing, not the layout: measure and arrange finish in about 8 ms while the window goes on to
    // lose 200-380 ms drawing what was just arranged, because a colour emoji is rasterized the first time it appears
    // and that happens in the frame, after the turn has returned. A slice adapted from the layout's time makes every
    // frame worse. So a slice is small and fixed, and the next one waits for the frame that draws this one: one slice
    // per frame keeps the cost inside a frame.
    private void QueueWarming()
    {
        warmQueue.Clear();
        warmedItems = 0;
        var showing = Math.Clamp(category - 1, 0, EmojiCatalog.Groups.Count - 1);
        warmQueue.Add(showing);
        for (var index = 0; index < EmojiCatalog.Groups.Count; index++) if (index != showing) warmQueue.Add(index);
    }

    // The person opened a category: warm that one next if it is still waiting, and leave the warmer alone meanwhile.
    private void WarmSoonest(int chosen)
    {
        lastPickerUse = Environment.TickCount64;
        if (warmer is null || chosen < 0 || chosen >= EmojiCatalog.Groups.Count) return;
        var waiting = warmQueue.IndexOf(chosen);
        if (waiting <= 0) return;
        warmQueue.RemoveAt(waiting);
        warmQueue.Insert(0, chosen);
        warmedItems = 0;
    }

    private void WarmNextCategory()
    {
        if (warmer is null || !pickerOpen || warmer.DispatcherQueue is not { } queue) return;
        if (emojiPanel.Visibility != Visibility.Visible) return;
        queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, WarmOneSlice);
    }

    private void WarmOneSlice()
    {
        if (warmer is null) return;
        if (!pickerOpen) { StopWaitingForFrame(); return; }
        if (warmQueue.Count == 0)
        {
            // Every category has been drawn once; the warmer has done its job and stops costing anything.
            StopWaitingForFrame();
            warmer.ItemsSource = null;
            emojiHost?.Children.Remove(warmer);
            warmer = null;
            return;
        }
        // Just used: let the frame go to whatever they did, and try again on the next one.
        if (Environment.TickCount64 - lastPickerUse < PickerQuietMs) { WaitForFrame(); return; }
        var emoji = EmojiCatalog.Groups[warmQueue[0]].Emoji;
        var slice = emoji.Skip(warmedItems).Take(WarmSliceSize).Select(Present).ToList();
        var drawing = MessageLink.Presentation.Services.UiActivity.Start();
        warmer.ItemsSource = slice;
        MessageLink.Presentation.Services.UiActivity.EmojiWarm(drawing);
        warmedItems += slice.Count;
        if (slice.Count == 0 || warmedItems >= emoji.Count) { warmQueue.RemoveAt(0); warmedItems = 0; }
        WaitForFrame();
    }

    // Warming is paced by the compositor rather than by idle turns: several idle turns can fall inside one frame, and
    // the drawing they queue then lands together. Watching frames asks for them, which is what warming wants and why
    // it is given up as soon as warming is done.
    private void WaitForFrame()
    {
        if (waitingForFrame || warmer is null) return;
        waitingForFrame = true;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += WarmAfterFrame;
    }

    private void StopWaitingForFrame()
    {
        if (!waitingForFrame) return;
        waitingForFrame = false;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= WarmAfterFrame;
    }

    private void WarmAfterFrame(object? sender, object args)
    {
        StopWaitingForFrame();
        WarmNextCategory();
    }

    private async Task LoadPreferencesAsync()
    {
        if (state is null) return;
        try
        {
            profile = await state.ProfileAsync();
            if (profile is null) return;
            recents = EmojiRecents.Clean(await state.ReadAsync<string[]>(profile, "preferences", "emoji-recents"));
            tone = Math.Clamp(await state.ReadAsync<int>(profile, "preferences", "emoji-tone"), 0, EmojiCatalog.ToneCount - 1);
            UpdateToneButton();
        }
        catch (Exception) { recents = []; tone = 0; }
    }

    private void UpdateToneButton()
    {
        toneButton.Content = new TextBlock { Text = EmojiCatalog.ToneSample(tone), FontSize = 18 };
        var menu = new MenuFlyout();
        for (var index = 0; index < EmojiCatalog.ToneCount; index++)
        {
            var choice = index;
            var item = new MenuFlyoutItem { Text = EmojiCatalog.ToneSample(index) + (index == 0 ? "   Default" : "") };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, index == 0 ? "Default skin tone" : $"Skin tone {index}");
            item.Click += async (_, _) => { tone = choice; UpdateToneButton(); RefreshEmoji(); await SaveToneAsync(); };
            menu.Items.Add(item);
        }
        toneButton.Flyout = menu;
    }

    private void RefreshEmoji()
    {
        var term = emojiSearch.Text ?? "";
        List<EmojiChoice> choices = [];
        if (term.Trim().Length > 0)
        {
            foreach (var emoji in EmojiCatalog.Search(term)) choices.Add(Present(emoji));
            Show(emojiStatus, choices.Count == 0 ? $"No emoji match “{term.Trim()}”." : "");
        }
        else if (category == 0)
        {
            foreach (var glyph in recents) choices.Add(new EmojiChoice(glyph, EmojiCatalog.Find(glyph)?.Name ?? "Recent emoji"));
            Show(emojiStatus, choices.Count == 0 ? "Emoji you use will show up here." : "");
        }
        else
        {
            foreach (var emoji in EmojiCatalog.Groups[category - 1].Emoji) choices.Add(Present(emoji));
            Show(emojiStatus, "");
        }
        emojiGrid.ItemsSource = choices;
        settingCategory = true;
        for (var index = 0; index < categoryTabs.Count; index++) categoryTabs[index].IsChecked = term.Trim().Length == 0 && index == category;
        settingCategory = false;
    }

    private static void Show(TextBlock status, string text)
    {
        status.Text = text;
        status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private EmojiChoice Present(CatalogEmoji emoji) => new(EmojiCatalog.WithTone(emoji, tone), emoji.Name);

    private void Insert(string glyph)
    {
        insertText(glyph);
        recents = EmojiRecents.Add(recents, glyph);
        if (category == 0 && (emojiSearch.Text ?? "").Trim().Length == 0) RefreshEmoji();
        _ = SaveRecentsAsync();
    }

    private async Task SaveRecentsAsync()
    {
        if (state is null || profile is null) return;
        try { await state.WriteAsync(profile, "preferences", "emoji-recents", recents); } catch { }
    }

    private async Task SaveToneAsync()
    {
        if (state is null || profile is null) return;
        try { await state.WriteAsync(profile, "preferences", "emoji-tone", tone); } catch { }
    }

    private enum Tab { Emoji, Gif, Replies }
    private Tab shownTab = Tab.Emoji;
    private async Task TabChangedAsync(Tab tab)
    {
        emojiPanel.Visibility = tab == Tab.Emoji ? Visibility.Visible : Visibility.Collapsed;
        gifPanel.Visibility = tab == Tab.Gif ? Visibility.Visible : Visibility.Collapsed;
        repliesPanel.Visibility = tab == Tab.Replies ? Visibility.Visible : Visibility.Collapsed;
        // A tab chosen in the open picker comes in from its side of the one it replaces.
        if (pickerOpen && tab != shownTab)
            Motion.Arrive(tab switch { Tab.Gif => gifPanel, Tab.Replies => repliesPanel, _ => emojiPanel }, new System.Numerics.Vector2(tab > shownTab ? 200 : -200, 0));
        shownTab = tab;
        if (tab == Tab.Emoji) { emojiSearch.Focus(FocusState.Programmatic); WarmNextCategory(); return; }
        if (tab == Tab.Replies) { Show(repliesStatus, ""); FocusReplies(); return; }
        FocusGifs();
        // Trending results on the first visit; after that whatever was last shown is still there.
        if (GifsReady && !gifLoaded) await LoadGifsAsync(next: false);
    }

    private void FocusGifs()
    {
        if (GifsReady) gifSearch.Focus(FocusState.Programmatic);
        else gifSetup.Focus(FocusState.Programmatic);
    }

    private async Task LoadGifsAsync(bool next)
    {
        if (string.IsNullOrEmpty(gifKey())) { flyout.Hide(); gifKeyMissing(); return; }
        gifLifetime ??= new CancellationTokenSource();
        gifRequest?.Cancel(); gifRequest?.Dispose();
        gifRequest = CancellationTokenSource.CreateLinkedTokenSource(gifLifetime.Token);
        var token = gifRequest.Token;
        if (!next) { gifQuery = (gifSearch.Text ?? "").Trim(); gifOffset = 0; }
        if (gifQuery.Length > 50) { Show(gifStatus, "Use 50 characters or fewer to search GIFs."); return; }
        gifLoaded = true;
        moreGifs.IsEnabled = false;
        if (!next) gifGrid.ItemsSource = null;
        Show(gifStatus, "Loading GIFs…");
        try
        {
            var page = await catalog.SearchAsync(gifKey()!, gifQuery, gifOffset, token);
            token.ThrowIfCancellationRequested();
            gifGrid.ItemsSource = page.Items;
            gifOffset = page.NextOffset;
            gifHasMore = page.HasMore; moreGifs.IsEnabled = gifHasMore;
            Show(gifStatus, page.Items.Count == 0 ? "No GIFs found." : "");
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the picker closing (a newer request would have taken gifRequest's place): what it was loading is not on its way, so the tab is
            // left as it was before, and the next opening on it loads again rather than staying on "Loading GIFs…".
            if (gifRequest is null)
            {
                if (!next) gifLoaded = false;
                moreGifs.IsEnabled = next && gifHasMore;
                Show(gifStatus, "");
            }
        }
        catch (InvalidOperationException ex) { if (!token.IsCancellationRequested) Show(gifStatus, ex.Message); }
        catch { if (!token.IsCancellationRequested) Show(gifStatus, "Could not load GIFs. Check your connection and try again."); }
    }

    private Grid BuildRepliesPanel()
    {
        // The list and the empty line share one fixed-height area, so nothing below them moves when the read answers.
        var answer = new Grid { Height = RepliesHeight, Width = PanelWidth };
        answer.Children.Add(repliesList); answer.Children.Add(repliesEmpty);
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(answer); panel.Children.Add(repliesStatus); panel.Children.Add(manageReplies);
        var host = new Grid { Visibility = Visibility.Collapsed };
        host.Children.Add(panel);
        return host;
    }

    private const double RepliesHeight = 300;

    private void HideReplies()
    {
        repliesVersion++;
        repliesList.Visibility = Visibility.Collapsed;
        repliesEmpty.Visibility = Visibility.Collapsed;
        Show(repliesStatus, "");
    }

    // Read each time the picker opens. The list and the empty line are shown only once the read has answered, and both
    // are put away when the picker closes, so neither the empty line nor an earlier opening's list ever stands in for
    // the replies about to appear.
    private async Task LoadRepliesAsync()
    {
        var version = ++repliesVersion;
        IReadOnlyList<QuickReply> replies = [];
        if (quickReplies is not null)
        {
            try { if (await quickReplies.ProfileAsync() is { } owner) replies = await quickReplies.LoadAsync(owner); }
            catch (Exception) { replies = []; }
        }
        if (version != repliesVersion) return;
        repliesList.ItemsSource = replies;
        repliesList.Visibility = replies.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        repliesEmpty.Visibility = replies.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FocusReplies()
    {
        if (repliesList.Visibility == Visibility.Visible && repliesList.Items.Count > 0) repliesList.Focus(FocusState.Programmatic);
        else manageReplies.Focus(FocusState.Programmatic);
    }

    // A quick reply goes in at the caret like an emoji, and the picker closes: one is chosen, not several.
    private void InsertReply(QuickReply reply)
    {
        if (!insertText(reply.Text)) { Show(repliesStatus, "That's too long to add here."); return; }
        MessageLink.App.Services.AppLog.Write("quick reply inserted from=picker");
        Show(repliesStatus, "");
        flyout.Hide();
    }

    // Choosing a GIF is the whole gesture: it is staged as a draft and the picker closes, with no second button to
    // press. A failure keeps the picker open and says why, so another can be picked.
    private async Task StageAsync(CatalogGif gif)
    {
        if (staging) return;
        staging = true;
        gifGrid.IsEnabled = false; gifSearch.IsEnabled = false; moreGifs.IsEnabled = false;
        Show(gifStatus, "Preparing GIF…");
        try
        {
            var failure = await chooseGif(gif);
            if (failure is null) { Show(gifStatus, ""); flyout.Hide(); return; }
            Show(gifStatus, failure);
        }
        catch (OperationCanceledException) { Show(gifStatus, ""); }
        catch { Show(gifStatus, "Could not attach this GIF. It may be unavailable or larger than 20 MB."); }
        finally
        {
            staging = false;
            gifGrid.IsEnabled = true; gifSearch.IsEnabled = true; moreGifs.IsEnabled = gifHasMore;
        }
    }
}
