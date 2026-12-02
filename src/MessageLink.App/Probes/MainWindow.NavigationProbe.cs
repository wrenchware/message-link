using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private async Task RunShellPreviewAsync()
    {
        // The welcome's sample conversations load the same inbox (MainWindow.Sample); the preview then adds its pictures and checks.
        // With the Store screenshots' people, three people's conversations are merged there and Maya Chen's is opened.
        var opening = await LoadSampleInboxAsync();
        await OpenChatByIdAsync(opening, "preview"); await selectedConversationOpen;
        await Task.Delay(800); Root.UpdateLayout();
        // The plain preview's second Voice number adds three rows (texts, a missed call, a voicemail; its answered and outgoing calls
        // have none) and two filters: the number, and Google Voice for both. Its merged Casey Sample adds one row of five. A made-up Hermes
        // profile adds one row, and its two profiles (SampleConversations.PreviewHermes) one filter: Hermes, which lists both (ChatListViewModel).
        // The Store screenshots' Hermes thread adds one row and the Hermes filter.
        var (conversations, filters) = ShellNavigationProbe.StoreShots ? (14, 6) : (18, 8);
        if (Chats.Chats.Count != conversations || Chats.Filters.Count != filters || Labels.Count != 3 || LabelChoices(Root.XamlRoot).Count == 0 || ConnectionNotice.IsOpen ||
            Title != "Message Link" || !string.IsNullOrEmpty(AppTitleBar.Subtitle))
        {
            // The log keeps no exception's words, so the counts go beside it.
            File.WriteAllText(Path.Combine(Services.AppPaths.DataRoot, "preview-ready.txt"),
                $"FAIL conversations={Chats.Chats.Count} filters={Chats.Filters.Count} labels={Labels.Count} choices={LabelChoices(Root.XamlRoot).Count} connection-warning={ConnectionNotice.IsOpen} title={Title == "Message Link"} subtitle={!string.IsNullOrEmpty(AppTitleBar.Subtitle)}\n");
            throw new InvalidOperationException("The sample conversations, services and labels did not load.");
        }
        await SaveShellPreviewAsync("shell-interactive-preview.png");
        if (!ShellNavigationProbe.StoreShots)
        {
            // The made-up Hermes thread too (protocol 31): its "Scheduled:" line, the New conversation line and its replies, drawn by the app itself.
            await OpenChatByIdAsync("hermes:research", "preview"); await selectedConversationOpen;
            await Task.Delay(800); Root.UpdateLayout();
            await SaveShellPreviewAsync("shell-hermes-preview.png");
            await OpenChatByIdAsync(opening, "preview"); await selectedConversationOpen;
        }
        File.WriteAllText(Path.Combine(Services.AppPaths.DataRoot, "preview-ready.txt"), $"conversations={conversations} filters={filters} labels=3 connection-warning=false\n");
    }

    // Stock photos of faces for the Store screenshots' people (tools\StorePackage\Get-StorePictures.ps1), each set as the row's own
    // chosen photo, the local store that never asks a service. A merged row is a conversation of its own, with its own chosen photo.
    // The sample's loader sets them after merging and before anything is listed: a merged row's face set once the list is drawn, even
    // seconds later, leaves its initials on one or two of the three merged rows, a different one each run.
    private async Task SetStoreFacesAsync(IEnumerable<(string Name, string OverrideId, string ChatId)> faces)
    {
        if (SampleConversations.StorePictures is not { } folder || await Presentation.Services.ProfileEpochs.ReadAsync(accessTokens) is not { Profile: not null } at) return;
        foreach (var (name, overrideId, chatId) in faces)
            if (Path.Combine(folder, name + ".jpg") is var face && File.Exists(face))
                await App.Ports.Avatars.SetAsync(at, overrideId, chatId, face);
    }

    private async Task RunShellNavigationProbeAsync()
    {
        var report = new StringBuilder();
        var result = Path.Combine(AppContext.BaseDirectory, "shell-navigation-probe-result.txt");
        void Check(bool condition, string text)
        { if (!condition) throw new InvalidOperationException(text); report.AppendLine("PASS " + text); File.WriteAllText(result, report + "RUNNING shell navigation"); }
        T? Find<T>(DependencyObject parent, string? name = null) where T : FrameworkElement
        {
            if (parent is T match && (name is null || match.Name == name)) return match;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (Find<T>(VisualTreeHelper.GetChild(parent, i), name) is { } child) return child;
            return null;
        }
        Microsoft.UI.Xaml.UnhandledExceptionEventHandler failed = (_, error) =>
        { File.WriteAllText(result, report + "FAIL " + error.Exception); error.Handled = true; Environment.Exit(1); };
        App.Current.UnhandledException += failed;
        try
        {
            ShowSettings(false);
            await Chats.RefreshChosenAsync();
            await Task.Delay(400);
            Check(Chats.Chats.Count == 16 && Title == "Message Link" && string.IsNullOrEmpty(AppTitleBar.Subtitle),
                "synthetic conversations load without account startup or a development title badge");
            Chats.SetAccounts([new("fixture", "Messenger", "Synthetic Messenger", "connected", "fixture", "local"),
                new("fixture-google", "Google Messages", "Synthetic Google", "connected", "fixture", "local")]);
            var probeLabels = new[] { Labels.Create("Sample one", "blue", "synthetic:0"),
                Labels.Create("Sample two", "green", "synthetic:1"), Labels.Create("Sample three", "teal", "synthetic:2") };
            Chats.ApplyLabels(); UpdateScopePills();
            ToggleMenuFlyoutItem[] LabelTicks(MenuFlyout menu) => menu.Items.OfType<ToggleMenuFlyoutItem>().ToArray();
            Check(ViewPillText.Text == "Messages" && SourcePillText.Text == "Services (All)" &&
                ViewPillScope.Visibility == Visibility.Collapsed && ViewPillDots.Visibility == Visibility.Collapsed && CompactLabelDot.Visibility == Visibility.Collapsed,
                "default filter captions say Messages and Services (All), with no label dots");
            Check(SourceSelectionCount.Visibility == Visibility.Collapsed && ToolTipService.GetToolTip(SourcePill).ToString()!.Contains("Services") &&
                FilterSegments.ColumnDefinitions.Count == 3,
                "unfiltered word menus omit counts and retain full names in tooltips; labels have no menu of their own");
            var viewMenu = BuildViewMenu();
            Check(LabelTicks(viewMenu).Select(item => item.Text).SequenceEqual(["All labels", "Sample one", "Sample two", "Sample three"]) &&
                LabelTicks(viewMenu)[0].IsChecked && viewMenu.Items.OfType<MenuFlyoutItem>().Any(item => item.Text == "Manage labels…") &&
                viewMenu.Items.IndexOf(LabelTicks(viewMenu)[0]) > viewMenu.Items.IndexOf(viewMenu.Items.OfType<RadioMenuFlyoutItem>().Last()),
                "the Messages menu lists All labels, each label and Manage labels after its views");
            Chats.SetLabelFilters([probeLabels[0].Id]);
            Check(ViewPillText.Text == "Sample one" && ViewPillScope.Visibility == Visibility.Collapsed && ViewPillDots.Children.Count == 1 &&
                ViewPill.Style == (Style)Root.Resources["HeaderDropdownActive"] && CompactLabelDot.Visibility == Visibility.Visible &&
                ToolTipService.GetToolTip(ViewPill).ToString()!.Contains("labeled Sample one"),
                "one label takes the place of Messages after its colour dot, and marks the rail's options button");
            Chats.Scope = InboxScope.Unread;
            Check(ViewPillScope.Text == "Unread ·" && ViewPillScope.Visibility == Visibility.Visible && ViewPillText.Text == "Sample one",
                "a label follows another view's name");
            Chats.Scope = InboxScope.Inbox;
            Chats.SetServiceFilters(Chats.Filters.Where(filter => filter.Network is not null));
            Chats.SetLabelFilters(probeLabels.Select(label => label.Id));
            Check(SourcePillText.Text == "Services (2)" && ViewPillText.Text == "3 labels" && ViewPillDots.Children.Count == 3 && Chats.Chats.Count == 3,
                "two services and three labels update the captions and narrow the list together");
            Check(SourceSelectionCount.Text == "(2)" && SourceSelectionCount.Visibility == Visibility.Visible,
                "a filtered service menu shows its count in parentheses");
            Check(BuildServiceMenu().Items.OfType<ToggleMenuFlyoutItem>().Count(item => item.IsChecked) == 3 &&
                LabelTicks(BuildViewMenu()).Count(item => item.IsChecked) == 3,
                "menus retain every checked service/label alongside the existing badge toggle");
            await Task.Delay(200); Root.UpdateLayout();
            await SaveShellPreviewAsync("shell-navigation-label-filter.png");
            double Left(FrameworkElement element) => element.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point()).X;
            Check(Left(ViewPillText) > Left(ViewPillDots) + ViewPillDots.ActualWidth && Left(ViewPillChevron) > Left(ViewPillText),
                "label dots come before the label caption and the chevron after it");
            Chats.SetLabelFilters([]);
            await Task.Delay(100); Root.UpdateLayout();
            Check(ViewPillText.Visibility == Visibility.Visible && SourcePillCaption.Text == "Services" &&
                FilterGroupBorder.BorderThickness.Left == 0 && FilterSegments.Children.OfType<Border>().Count() == 0,
                "word menus have no outline or visible dividers");
            byte SurfaceAlpha(Button button) => ((SolidColorBrush)((Border)VisualTreeHelper.GetChild(VisualTreeHelper.GetChild(button, 0), 0)).Background).Color.A;
            Check(Left(SourcePillCaption) > Left(ViewPillChevron) && Left(ViewPillChevron) > Left(ViewPillText) &&
                Math.Abs(Left(SourcePillChevron) - Left(SourceSelectionCount) - SourceSelectionCount.ActualWidth - 2) <= 1,
                "filtered words keep parenthesized counts and chevrons before the next menu");
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                Root.RequestedTheme = theme; await Task.Delay(100); Root.UpdateLayout();
                Check(SurfaceAlpha(SourcePill) == 0 && SurfaceAlpha(ViewPill) == 0 &&
                    ((SolidColorBrush)SourcePill.Foreground).Color != ((SolidColorBrush)ViewPill.Foreground).Color &&
                    ((SolidColorBrush)ViewPill.Foreground).Color == ((SolidColorBrush)((FontIcon)NewChatButton.Content).Foreground).Color,
                    $"{theme}: default words match the compose icon; active filters use color and transparent resting surfaces (text={((SolidColorBrush)ViewPill.Foreground).Color} icon={((SolidColorBrush)((FontIcon)NewChatButton.Content).Foreground).Color})");
                VisualStateManager.GoToState(SourcePill, "PointerOver", false);
                Check(SurfaceAlpha(SourcePill) > 0, $"{theme}: only hover paints the filter background");
                await SaveShellPreviewAsync($"shell-navigation-filter-hover-{theme}.png");
                VisualStateManager.GoToState(SourcePill, "Pressed", false);
                Check(SurfaceAlpha(SourcePill) == 0, $"{theme}: pressing a filter adds no background");
                VisualStateManager.GoToState(SourcePill, "Normal", false);
                await SaveShellPreviewAsync($"shell-navigation-counted-filters-{theme}.png");
                MatchCaptionButtons();
                VisualStateManager.GoToState(AppTitleBar, "LeftHeaderDeactivated", false);
                VisualStateManager.GoToState(AppTitleBar, "ContentDeactivated", false);
                Check(Find<FrameworkElement>(AppTitleBar, "PART_LeftHeaderPresenter")?.Opacity == 1 &&
                    Find<FrameworkElement>(AppTitleBar, "PART_ContentPresenterGrid")?.Opacity == 1 &&
                    AppWindow.TitleBar.ButtonInactiveForegroundColor == AppWindow.TitleBar.ButtonForegroundColor,
                    $"{theme}: inactive title controls and caption buttons retain their active brightness");
                await SaveShellPreviewAsync($"shell-navigation-{theme}-inactive.png");
                VisualStateManager.GoToState(AppTitleBar, "LeftHeaderVisible", false);
                VisualStateManager.GoToState(AppTitleBar, "ContentVisible", false);
            }
            await SaveShellPreviewAsync("shell-navigation-counted-filters.png");
            Chats.ClearFilters(InboxScope.Inbox);
            Root.UpdateLayout();
            Check(new[] { (ViewPillText, ViewPillChevron), (SourcePillCaption, SourcePillChevron) }
                .All(pair => Math.Abs(Left(pair.Item2) - Left(pair.Item1) - pair.Item1.ActualWidth - 4) <= 1),
                "unfiltered chevrons sit four DIP from their words without an empty count slot");
            Check(Chats.Chats.Count == 16 && SourcePillText.Text == "Services (All)" && ViewPillText.Text == "Messages",
                "clearing multiple selections restores All captions and every conversation");
            foreach (var (filterMenu, anchor) in new[] { (BuildViewMenu(), ViewPill), (BuildServiceMenu(), SourcePill) })
            {
                filterMenu.ShowAt(anchor); await Task.Delay(100); Root.UpdateLayout();
                var presenter = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot).Select(popup => Find<MenuFlyoutPresenter>(popup.Child)).OfType<MenuFlyoutPresenter>().First();
                var bounds = presenter.TransformToVisual(anchor).TransformBounds(new Windows.Foundation.Rect(0, 0, presenter.ActualWidth, presenter.ActualHeight));
                Check(filterMenu.Placement == FlyoutPlacementMode.BottomEdgeAlignedLeft && bounds.Top >= anchor.ActualHeight - 1,
                    $"{anchor.Name}: filter menu opens below its button when room is available");
                if (anchor == ViewPill)
                {
                    var labelChoices = LabelTicks(filterMenu);
                    var captionLefts = labelChoices.Select(item => Left(Find<TextBlock>(item, "TextBlock")!)).ToArray();
                    Check(labelChoices[0].Icon is FontIcon { Glyph: var glyph } && glyph == LabelGlyph &&
                        captionLefts.All(left => Math.Abs(left - captionLefts[0]) < 0.1),
                        "All labels uses a neutral icon and the same caption alignment as the colored label choices");
                    await SaveShellPreviewAsync("shell-navigation-label-menu.png", presenter);
                }
                filterMenu.Hide(); await Task.Delay(80);
            }
            var firstContainer = (ListViewItem)ChatList.ContainerFromItem(Chats.Chats[0]);
            var threadRow = Find<Grid>(firstContainer, "ThreadRow")!;
            var avatar = Find<Views.ChatAvatar>(threadRow, "ThreadAvatar")!;
            var timestamp = Find<Grid>(threadRow, "ThreadTimestamp")!;
            var summary = Find<StackPanel>(threadRow, "ThreadSummary")!;
            var timeBefore = Left(timestamp);
            var summaryWidthBefore = summary.ActualWidth;
            VisualStateManager.GoToState(firstContainer, "PointerOver", false); Root.UpdateLayout();
            Check(Math.Abs(Left(avatar) - 24) < 0.1 && Math.Abs(Left(ViewPillText) - Left(avatar)) < 0.1 &&
                Math.Abs(Left(threadRow) - 18) < 0.1 && Math.Abs(threadRow.ActualWidth - ChatColumn.ActualWidth + 36) < 0.1 &&
                Math.Abs(ChatColumn.ActualWidth - Left(summary) - summary.ActualWidth - 28) < 0.1 &&
                Math.Abs(ChatColumn.ActualWidth - Left(timestamp) - timestamp.ActualWidth - 28) < 0.1,
                "approved list inset: avatars align with the view menu text, row text uses all space inside its padding");
            var rowMenu = BuildChatMenu(Chats.Chats[0].Chat, Root.XamlRoot);
            rowMenu.ShowAt(threadRow); await Task.Delay(100);
            Check(Find<Button>(threadRow) is null && Math.Abs(Left(timestamp) - timeBefore) < 0.1 &&
                Math.Abs(summary.ActualWidth - summaryWidthBefore) < 0.1 &&
                VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot).Any(popup => Find<MenuFlyoutPresenter>(popup.Child) is not null),
                "row hover reserves no action space or moves text; conversation actions still open as a context menu");
            rowMenu.Hide(); await Task.Delay(80);
            await SaveShellPreviewAsync("shell-navigation-row-hover.png");
            VisualStateManager.GoToState(firstContainer, "Normal", false);
            Check(BuildViewMenu().Items.OfType<MenuFlyoutItem>().Any(item => item.Text == "Archive") &&
                BuildViewMenu().Items.OfType<MenuFlyoutItem>().Any(item => item.Text == "Saved"), "view menu uses Archive and Saved captions");
            foreach (var id in new[] { "synthetic:0", "synthetic:1", "synthetic:2" })
            { await OpenChatByIdAsync(id, "probe"); await selectedConversationOpen; }
            Check(navigation.Visits.SequenceEqual(["synthetic:0", "synthetic:1", "synthetic:2"]) && NavigationBack.IsEnabled && !NavigationForward.IsEnabled, "opened conversations tracked and unavailable direction disabled");
            await NavigateConversationAsync(-1);
            Check(History.ActiveChatId == "synthetic:1" && NavigationForward.IsEnabled, "Back opens the previous conversation and enables Forward");
            await NavigateConversationAsync(1);
            Check(History.ActiveChatId == "synthetic:2" && !NavigationForward.IsEnabled, "Forward opens the next conversation");
            await NavigateConversationAsync(-1);
            await OpenChatByIdAsync("synthetic:3", "probe"); await selectedConversationOpen;
            Check(!NavigationForward.IsEnabled && navigation.Visits[^1] == "synthetic:3", "opening another conversation clears the forward trail");
            var selected = ChatList.SelectedItem;
            Composer.Text = "Synthetic saved draft";
            var width = threadListWidth;
            var order = Chats.Chats.Select(row => row.Chat.Id).ToArray();
            await ToggleThreadPaneAsync();
            await Task.Delay(200);
            Check(ChatColumn.ActualWidth == 90 && CompactHeaderMore.Visibility == Visibility.Visible && ExpandedChatHeader.Visibility == Visibility.Collapsed &&
                ChatList.SelectedItem == selected && order.SequenceEqual(Chats.Chats.Select(row => row.Chat.Id)) && Composer.Text == "Synthetic saved draft", "collapse keeps selection, draft and row order in an avatar-only 90 DIP rail");
            var menu = BuildCompactHeaderMenu();
            var names = menu.Items.OfType<MenuFlyoutItem>().Select(item => item.Text).ToArray();
            var views = menu.Items.OfType<MenuFlyoutSubItem>().First();
            Check(new[] { "New chat", "Commands", "Keyboard shortcuts", "Settings" }.All(names.Contains) &&
                views.Items.OfType<MenuFlyoutItem>().Any(item => item.Text == "Saved") && menu.Items.OfType<MenuFlyoutSubItem>().Count() >= 2,
                "compact overflow includes create, all views, saved messages, service filters and header commands");
            Chats.Scope = InboxScope.Unread;
            // The name is the only text the pill shows for a view: no count beside it, no label scope or dots. The name sits
            // in its own grid, so the pill's text is looked for there, not among the outer grid's children).
            var pillTexts = ((Grid)ViewPill.Content).Children.OfType<Grid>().SelectMany(inner => inner.Children.OfType<TextBlock>())
                .Where(text => text.Visibility == Visibility.Visible).ToArray();
            Check(ViewPillText.Text == "Unread" && pillTexts.Length == 1 && pillTexts[0] == ViewPillText && ViewPillDots.Visibility == Visibility.Collapsed,
                "a narrowed message view changes its name without a redundant count");
            var filtered = Chats.Chats.Select(row => row.Chat.Id).ToArray();
            await ToggleThreadPaneAsync();
            Check(Chats.Scope == InboxScope.Unread && filtered.SequenceEqual(Chats.Chats.Select(row => row.Chat.Id)) && threadListWidth == width,
                "expanding preserves filters and the saved full list width");
            Chats.Scope = InboxScope.Inbox;
            Composer.Text = "";
            Chats.Scope = InboxScope.Unread;
            await NavigateConversationAsync(-1);
            Check(History.ActiveChatId == "synthetic:1" && Chats.Scope == InboxScope.Inbox, "Back reveals a conversation hidden by filters through the existing open path");
            ShowActionNotice("Synthetic connection warning");
            await ToggleThreadPaneAsync();
            Check(CompactNotice.Visibility == Visibility.Visible && ChatNotices.Visibility == Visibility.Collapsed, "warnings remain accessible in compact mode");
            ActionNotice.IsOpen = false;
            await NavigateConversationAsync(1); // Render the end of the trail: Forward is disabled, Back is available.
            Chats.SetLabelFilters([probeLabels[0].Id]); // The previews show a label in the Messages button and the rail's dot.
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                Root.RequestedTheme = theme;
                foreach (var size in new[] { 1240, 760 })
                {
                    AppWindow.Resize(new Windows.Graphics.SizeInt32(size, 840));
                    foreach (var compact in new[] { false, true })
                    {
                        threadListCollapsed = compact; showingConversation = false; UpdateLayoutMode();
                        await Task.Delay(200); Root.UpdateLayout();
                        if (!compact)
                        {
                            var labelEnd = SourcePill.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(SourcePill.ActualWidth, 0)).X;
                            var actionsStart = ChatHeaderActions.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point()).X;
                            Check(Grid.GetRow(ChatHeaderActions) == 1 || labelEnd <= actionsStart, $"{theme} width={size}: outlined word menus fit before or above header actions end={labelEnd:0.0} actions={actionsStart:0.0}");
                        }
                        var x = ((PathIcon)ThreadPaneToggle.Content).TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point()).X;
                        var back = NavigationBack.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point()).X;
                        var toggleRight = ThreadPaneToggle.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(ThreadPaneToggle.ActualWidth, 0)).X;
                        Check(Math.Abs(x - (compact ? Math.Min(CompactToggleIconLeft, back - 32) : ExpandedToggleIconLeft)) < 1 && toggleRight <= back - 3.5 && (compact ? ChatColumn.ActualWidth == 90 : true),
                            $"{theme} width={size} compact={compact}: toggle lines up with the filter text, or centres over the rail's avatars without crowding Back, and rail fits icon={x:0.0} back={back:0.0} toggle={ThreadPaneToggle.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point()).X:0.00} margin={ThreadPaneToggle.Margin.Left:0.00} parent={((UIElement)VisualTreeHelper.GetParent(ThreadPaneToggle)).TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point()).X:0.00} parentWidth={((FrameworkElement)VisualTreeHelper.GetParent(ThreadPaneToggle)).ActualWidth:0.00} iconInToggle={((PathIcon)ThreadPaneToggle.Content).TransformToVisual(ThreadPaneToggle).TransformPoint(new Windows.Foundation.Point()).X:0.00} toggleWidth={ThreadPaneToggle.ActualWidth:0.00} scale={Root.XamlRoot.RasterizationScale:0.00}");
                        var search = TitleSearch.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(TitleSearch.ActualWidth / 2, 0)).X;
                        Check(Math.Abs(search - Root.ActualWidth / 2) < 1, $"{theme} width={size} compact={compact}: search remains centered with navigation to its left");
                        await SaveShellPreviewAsync($"shell-navigation-{theme}-{size}-{(compact ? "compact" : "expanded")}.png");
                    }
                }
                VisualStateManager.GoToState(NavigationBack, "PointerOver", false);
                await Task.Delay(100);
                await SaveShellPreviewAsync($"shell-navigation-{theme}-hover.png");
                VisualStateManager.GoToState(NavigationBack, "Normal", false);
            }
            threadListCollapsed = false; threadListWidth = 240; Chats.SetLabelFilters([]);
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1240, 840)); UpdateLayoutMode();
            await Task.Delay(200); Root.UpdateLayout();
            await SaveShellPreviewAsync("shell-navigation-minimum-width.png");
            double Right(FrameworkElement element) => element.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(element.ActualWidth, 0)).X;
            Check(Right(FilterGroupBorder) <= Right(ChatPane) + 0.1 && (Grid.GetRow(ChatHeaderActions) == 1 || Right(ChatHeaderActions) <= Right(ChatPane) + 0.1),
                $"minimum sidebar width keeps the word menus and the actions within the pane: group={FilterGroupBorder.ActualWidth:0.0} pane={ChatPane.ActualWidth:0.0}");
            Check(new[] { ViewPill, SourcePill }.All(button => button.ActualWidth >= 32 && button.ActualHeight >= 28) &&
                Math.Abs(FilterGroupBorder.ActualHeight - 28) < 0.1,
                "borderless word filters retain usable click targets");
            Check(Math.Abs(ViewPillText.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point()).X - 24) < 0.1,
                "the first letter of Messages shares the avatars' left guide");
            await SaveShellPreviewAsync("shell-navigation-minimum-width.png");
            await CheckSettingsPagesAsync(Check);
            await CheckHelpAndTourAsync(Check);
            Check(ShellNavigationProbe.Backend.Sends == 0 && ShellNavigationProbe.Backend.Reads == 0 && ShellNavigationProbe.Backend.Typing == 0,
                "probe sent nothing, typed nothing and marked nothing read");
            File.WriteAllText(result, report.ToString()); Environment.Exit(0);
        }
        catch (Exception error) { File.WriteAllText(result, report + "FAIL " + error); Environment.Exit(1); }
    }
    // Settings in pages: wide, the list beside each page in turn; narrow, the list alone, then a page alone
    // with a way back; and a page asked for by name opening on that page at any width. A picture of each for review.
    private async Task CheckSettingsPagesAsync(Action<bool, string> check)
    {
        // The native page entrance includes 150 ms outgoing plus 300 ms incoming. Capture settled layouts.
        const int settle = 500;
        Root.RequestedTheme = ElementTheme.Light;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1240, 840));
        ShowSettings(true);
        await Task.Delay(settle); Root.UpdateLayout();
        var state = settingsView!.ProbeState();
        check(state is { List: true, Page: true, Back: false, Selected: 0, Title: "Connections" } && state.Shown.SequenceEqual(["Accounts"]),
            $"wide Settings opens on Accounts beside its list: list={state.List} page={state.Page} back={state.Back} selected={state.Selected} shown={string.Join(",", state.Shown)}");
        var retainedAppearanceControl = settingsView.FindName("LinkPreviewToggle");
        foreach (var page in Enum.GetValues<SettingsPage>())
        {
            settingsView.Show(page);
            await Task.Delay(settle); Root.UpdateLayout();
            state = settingsView.ProbeState();
            check(state.Shown.SequenceEqual([page.ToString()]) && state.Selected == (int)page && state.List && state.Page,
                $"wide Settings shows {page} alone, selected in the list");
            check(settingsView.ProbeOptionLayout().Fits, $"wide Settings actions fit without overlapping labels on {page}");
            await SaveShellPreviewAsync($"settings-{page.ToString().ToLowerInvariant()}.png");
        }
        settingsView.Show(SettingsPage.Appearance);
        settingsView.Show(SettingsPage.Notifications);
        settingsView.Show(SettingsPage.Appearance);
        await Task.Delay(settle); Root.UpdateLayout();
        state = settingsView.ProbeState();
        check(state.Shown.SequenceEqual(["Appearance"]) && state.Selected == (int)SettingsPage.Appearance,
            "rapid section changes settle on the last section, including a return during the outgoing transition");
        check(retainedAppearanceControl is ToggleSwitch && ReferenceEquals(retainedAppearanceControl, settingsView.FindName("LinkPreviewToggle")),
            "section navigation retains the original named settings controls");
        check(settingsView.ProbeSectionHistoryCount == 0, "section visits retain no frame navigation history");
        settingsView.Show(SettingsPage.About);
        Root.RequestedTheme = ElementTheme.Dark;
        await Task.Delay(settle); Root.UpdateLayout();
        await SaveShellPreviewAsync("settings-about-dark.png");
        settingsView.Show(SettingsPage.Notifications);
        await Task.Delay(settle); Root.UpdateLayout();
        await SaveShellPreviewAsync("settings-notifications-dark.png");
        settingsView.Show(SettingsPage.Appearance);
        await Task.Delay(settle); Root.UpdateLayout();
        await SaveShellPreviewAsync("settings-appearance-dark.png");
        Root.RequestedTheme = ElementTheme.Light;

        // At the smallest width with both panes, long option controls must move below their labels.
        AppWindow.Resize(new Windows.Graphics.SizeInt32(760, 840));
        settingsView.Show(SettingsPage.Windows);
        await Task.Delay(settle); Root.UpdateLayout();
        var layout = settingsView.ProbeOptionLayout();
        check(layout.Fits && layout.Stacked > 0, $"compact Settings actions wrap below labels and fit: stacked={layout.Stacked}");
        await SaveShellPreviewAsync("settings-compact-windows.png");

        AppWindow.Resize(new Windows.Graphics.SizeInt32(620, 840));
        ShowSettings(false); ShowSettings(true);
        await Task.Delay(settle); Root.UpdateLayout();
        state = settingsView.ProbeState();
        check(state is { List: true, Page: false, Selected: -1 }, $"narrow Settings opens on its list alone: list={state.List} page={state.Page} selected={state.Selected}");
        await SaveShellPreviewAsync("settings-narrow-list.png");
        settingsView.Show(SettingsPage.Notifications);
        await Task.Delay(settle); Root.UpdateLayout();
        state = settingsView.ProbeState();
        check(state is { List: false, Page: true, Back: true, Title: "Notifications" }, "narrow Settings shows a chosen page alone, with a way back");
        await SaveShellPreviewAsync("settings-narrow-page.png");
        foreach (var page in Enum.GetValues<SettingsPage>())
        {
            settingsView.Show(page);
            await Task.Delay(settle); Root.UpdateLayout();
            check(settingsView.ProbeOptionLayout().Fits, $"narrow Settings actions fit without overlapping labels on {page}");
            await SaveShellPreviewAsync($"settings-narrow-{page.ToString().ToLowerInvariant()}.png");
        }
        settingsView.ProbeBack();
        await Task.Delay(settle); Root.UpdateLayout();
        state = settingsView.ProbeState();
        check(state is { List: true, Page: false }, "Back on a narrow page returns to the list");
        ShowSettings(true, SettingsPage.About);
        await Task.Delay(settle); Root.UpdateLayout();
        state = settingsView.ProbeState();
        check(state is { Page: true, Title: "About" } && state.Shown.SequenceEqual(["About"]), "a page asked for by name opens on that page even when narrow");
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1240, 840));
        await Task.Delay(settle); Root.UpdateLayout();
        state = settingsView.ProbeState();
        check(state is { List: true, Page: true, Back: false, Title: "About" }, "widening shows the list beside the page that was open");
        ShowSettings(false);
        ShowSettings(true, SettingsPage.Appearance);
        await Task.Delay(settle); Root.UpdateLayout();
        state = settingsView.ProbeState();
        check(state is { Page: true, Title: "Appearance" } && state.Shown.SequenceEqual(["Appearance"]) && Messenger.Visibility == Visibility.Collapsed,
            "reopening Settings during its return transition shows the requested section without leaving the inbox over it");
        ShowSettings(false);
        await Task.Delay(settle); Root.UpdateLayout();
        check(SettingsHost.Visibility == Visibility.Collapsed && Messenger.Visibility == Visibility.Visible,
            "Back from Settings returns to the retained inbox after its page transition");
        await SaveShellPreviewAsync("settings-return-main.png");
    }

    private async Task SaveShellPreviewAsync(string name, FrameworkElement? element = null)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(element ?? Root);
        var pixels = await bitmap.GetPixelsAsync();
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels.ToArray());
        await encoder.FlushAsync();
        stream.Seek(0); using var reader = new DataReader(stream.GetInputStreamAt(0)); await reader.LoadAsync((uint)stream.Size);
        var bytes = new byte[(int)stream.Size]; reader.ReadBytes(bytes); await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, name), bytes);
    }
}
