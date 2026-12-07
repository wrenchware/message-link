using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Markup;
using MessageLink.App.Views;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Backend;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.Foundation;

namespace MessageLink.App;

internal sealed partial class HistoryLayoutProbe
{
    private async Task CheckDetailsPaneAsync(Grid root, System.Text.StringBuilder report)
    {
        window!.AppWindow.Resize(new Windows.Graphics.SizeInt32(1080, 820));
        var backend = new PhotoSendBackend();
        var tokens = new ColdTokens();
        using var outbox = new Outbox(backend);
        using var composer = new ComposerViewModel(backend, outbox, backend);
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var state = new PrivateState(new ColdMemoryState(), tokens);
        var media = new StartupRecoveryMedia();
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton(new LocalAvatarStore(state))
            .AddSingleton(new ProviderAvatarReader(backend, media, tokens, new MessageLink.Storage.MediaDiskCache(
                System.IO.Path.Combine(AppContext.BaseDirectory, "synthetic-details-media.db"), new MessageLink.WindowsPlatform.WindowsStateProtector())))
            .AddSingleton<IMediaReader>(media).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        var identities = new DetailsIdentityReader(backend);
        var merges = new MergedConversations(state);
        var reader = new MergedChatReader(identities, merges);
        using var history = new ConversationViewModel(reader, new ConversationCache(), merges: merges) { LinkPreviewsEnabled = false };
        using var chats = new ChatListViewModel(new InboxState(reader));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens);
        var host = (Grid)XamlReader.Load("""
            <Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                  HorizontalAlignment="Left" VerticalAlignment="Top" Background="{ThemeResource ShellSurfaceBrush}">
              <Border Margin="0,0,12,12" CornerRadius="8" Background="{ThemeResource HistorySurfaceBrush}"/>
            </Grid>
            """);
        host.Children.Add(view); root.Children.Clear(); root.Children.Add(host);
        try
        {
            await history.OpenAsync(backend.Chat);
            var split = (SplitView)view.Content;
            var original = (FrameworkElement)split.Content;
            foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
            foreach (var size in new[] { (Width: 960d, Height: 700d), (Width: 620d, Height: 700d), (Width: 620d, Height: 420d) })
            {
                host.RequestedTheme = theme; host.Width = size.Width; host.Height = size.Height;
                await Task.Delay(100); root.UpdateLayout();
                var closedWidth = original.ActualWidth;
                view.ToggleDetails(); await Task.Delay(550); root.UpdateLayout();
                var pane = (ConversationDetailsPane)split.Pane;
                var surface = (Border)pane.FindName("Surface");
                var bounds = surface.TransformToVisual(host).TransformBounds(new Rect(0, 0, surface.ActualWidth, surface.ActualHeight));
                // The pane slides in; on a loaded machine its animation can still be running at 550 ms, up to
                // 51 px short of its place. Wait for it to settle, up to two seconds, then judge.
                for (var settle = 0; settle < 30 && Math.Abs(bounds.Right - (size.Width - 12)) >= 1; settle++)
                {
                    await Task.Delay(50); root.UpdateLayout();
                    bounds = surface.TransformToVisual(host).TransformBounds(new Rect(0, 0, surface.ActualWidth, surface.ActualHeight));
                }
                await SaveRecoveryAsync(host, $"details-{theme.ToString().ToLowerInvariant()}-{size.Width:0}-{size.Height:0}.png");
                Check(Math.Abs(bounds.Right - (size.Width - 12)) < 1 && Math.Abs(bounds.Bottom - (size.Height - 12)) < 1 && Math.Abs(bounds.Top) < 1,
                    $"Details did not preserve the conversation surface's right/bottom inset: {RecoveryCoordinates(bounds)} host={host.ActualWidth}x{host.ActualHeight} pane={pane.ActualWidth}x{pane.ActualHeight}.");
                Check(surface.CornerRadius.TopRight == 8 && surface.CornerRadius.BottomRight == 8, "Details lost its outer rounded corners.");
                var inline = size.Width >= 820;
                Check(split.DisplayMode == (inline ? SplitViewDisplayMode.Inline : SplitViewDisplayMode.Overlay), "Details used the wrong width mode.");
                Check(Math.Abs(original.ActualWidth - (closedWidth - (inline ? 300 : 0))) < 1, "Details resized the conversation incorrectly.");
                var rows = (StackPanel)pane.FindName("ContentRows");
                var first = (Button)rows.Children[0];
                var called = "";
                void Chosen(object? sender, string action) => called = action;
                view.DetailsActionRequested += Chosen;
                ((IInvokeProvider)new ButtonAutomationPeer(first).GetPattern(PatternInterface.Invoke)).Invoke();
                view.DetailsActionRequested -= Chosen;
                Check(called == "Media", "Details did not preserve the shared-content action route.");
                pane.Update(backend.Chat with { Title = "Alex Morgan", MemberChatIds = ["synthetic:one", "synthetic:two"] },
                    ConversationAccounts.Collect([backend.Chat with { Network = "Messenger", Participants = [new("fb:generated", "Alex on Facebook")] },
                        backend.Chat with { Network = "Instagram", Participants = [new("ig:generated", "Alex Morgan", Username: "alex.morgan")] }]),
                    history.Messages.Select(row => row.Message).ToArray());
                Check(ReferenceEquals(rows.Children[0], first), "Details refresh replaced its buttons and would discard keyboard focus.");
                Check(((TextBlock)pane.FindName("Services")).Text == "Messenger · Instagram", "Details did not summarize services.");
                await SaveRecoveryAsync(host, $"details-{theme.ToString().ToLowerInvariant()}-{size.Width:0}-{size.Height:0}.png");
                if (size.Height < 500)
                {
                    var scroller = (ScrollViewer)surface.Child;
                    scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
                    await Task.Delay(100); root.UpdateLayout();
                    var lastAction = ((StackPanel)pane.FindName("ActionRows")).Children.Last() as Button;
                    var actionBounds = lastAction!.TransformToVisual(surface).TransformBounds(new Rect(0, 0, lastAction.ActualWidth, lastAction.ActualHeight));
                    Check(actionBounds.Top >= 0 && actionBounds.Bottom <= surface.ActualHeight, "Short Details pane could not scroll to its last action.");
                    await SaveRecoveryAsync(host, $"details-{theme.ToString().ToLowerInvariant()}-scrolled.png");
                    scroller.ChangeView(null, 0, null, true);
                }
                var close = (Button)pane.FindName("CloseButton");
                ((IInvokeProvider)new ButtonAutomationPeer(close).GetPattern(PatternInterface.Invoke)).Invoke();
                await Task.Delay(550); root.UpdateLayout();
                Check(!split.IsPaneOpen && Math.Abs(original.ActualWidth - closedWidth) < 1, "Closing Details did not restore the conversation width.");
                report.AppendLine($"PASS native Details edges, resize, close, actions and stable controls theme={theme} width={size.Width} height={size.Height}");
            }
            host.Width = 960; host.Height = 700;
            var a = backend.Chat with { Id = "synthetic:identity-phone", Network = "Google Messages", Title = "Local contact name",
                ExpectedTransport = "RCS", Participants = [new("+15550100101", "Alex on mobile", Phone: "+15550100101"),
                    new("+15550100999", "+15550100999", IsSelf: false), new("self", "Own account", IsSelf: true, Phone: "+15550100999")] };
            var b = backend.Chat with { Id = "synthetic:identity-social", Network = "Instagram", Title = "Alex's social chat",
                Participants = [new("ig:generated", "Alex on Instagram", Username: "alex.morgan")] };
            var c = backend.Chat with { Id = "synthetic:identity-voice", Network = "Google Voice", Title = "Voice chat",
                Participants = [new("voice:generated", "Alex on Voice", Phone: "+15550100202")] };
            identities.Chats.AddRange([a, b, c]);
            await history.OpenAsync(a); view.ToggleDetails();
            await Task.Delay(400); root.UpdateLayout();
            var accountsPane = (ConversationDetailsPane)split.Pane;
            CheckAccounts(["Google Messages"], 1);
            var title = (FrameworkElement)view.FindName("ConversationTitle");
            var headerMenu = (MenuFlyout)title.ContextFlyout;
            var menuClosed = false;
            headerMenu.Closed += (_, _) => menuClosed = true;
            headerMenu.ShowAt(host);
            await Task.Delay(100);
            // The copy items, then the custom name's: a conversation not named here offers to set one, and nothing to remove.
            Check(headerMenu.Items is [MenuFlyoutItem { Text: "Copy name" }, MenuFlyoutItem { Text: "Copy number" }, MenuFlyoutSeparator,
                    MenuFlyoutItem { Text: ConversationMenu.SetName }, MenuFlyoutItem { Text: ConversationMenu.RemoveName, Visibility: Visibility.Collapsed }],
                "The regular RCS header menu contained extra actions.");
            await history.OpenAsync(b);
            await Task.Delay(100);
            Check(menuClosed, "Switching away from RCS left its old header menu open.");
            CheckAccounts(["Instagram"], 0);
            var id = await merges.MergeAsync("Alex Morgan", [a, b]);
            await history.OpenAsync(a);
            CheckAccounts(["Google Messages", "Instagram"], 1);
            var accountRows = (StackPanel)accountsPane.FindName("AccountRows");
            var stable = accountRows.Children[0];
            accountsPane.UpdateIdentity(history.CurrentChat!, history.Accounts);
            Check(ReferenceEquals(stable, accountRows.Children[0]), "Unchanged account data replaced focusable controls.");
            var copy = ColdChildren<Button>(stable).First();
            copy.Focus(FocusState.Keyboard); await Task.Delay(30);
            Check(copy.Opacity == 1, "Account copy button did not appear on keyboard focus.");
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                host.RequestedTheme = theme; root.UpdateLayout();
                await SaveRecoveryAsync(host, $"accounts-{theme.ToString().ToLowerInvariant()}.png");
            }
            await merges.AddMembersAsync(id, [c]); await history.ReloadMembershipAsync();
            CheckAccounts(["Google Messages", "Instagram", "Google Voice"], 2);
            b = b with { Participants = [new("ig:generated", "Updated social name", Username: "updated.handle")] };
            identities.Chats[identities.Chats.FindIndex(chat => chat.Id == b.Id)] = b;
            await history.ReloadMembershipAsync();
            Check(((ConversationAccount)((Grid)accountRows.Children[1]).Tag).Username == "@updated.handle", "Metadata-only refresh left a stale account row.");
            await merges.UnmergeAsync(id); await history.OpenAsync(c);
            CheckAccounts(["Google Voice"], 1);
            await history.OpenAsync(b); CheckAccounts(["Instagram"], 0);
            Check(history.Accounts is [{ Username: "@updated.handle" }], "Warm history restored stale identity metadata after switching.");
            var empty = b with { Participants = [new("ig:generated", " ")] };
            identities.Chats[identities.Chats.FindIndex(chat => chat.Id == b.Id)] = empty;
            await history.RefreshCommand.ExecuteAsync(null);
            Check(view.HeaderCopyItems() is [MenuFlyoutItem { Text: "Copy name" }], "Missing identity data left copy actions visible.");
            history.Deselect();
            Check(!split.IsPaneOpen && view.HeaderCopyItems().Count == 0, "Deselection left stale details or copy actions.");
            report.AppendLine("PASS native Accounts/menu switching, merging, adding, metadata refresh, unmerging, missing values and deselection; copy focus and stable controls");

            void CheckAccounts(string[] networks, int phoneCount)
            {
                var rows = ((StackPanel)accountsPane.FindName("AccountRows")).Children.Cast<Grid>().ToArray();
                Check(rows.Select(row => ((ConversationAccount)row.Tag).Network).SequenceEqual(networks), "Accounts pane retained identities from another conversation.");
                // The service is named under the title; rows carry its badge only where they are on different ones.
                var mixed = networks.Distinct().Count() > 1;
                Check(rows.All(row => row.Children[0] is ServiceBadge == mixed), "Account rows showed the service badge where the service was already named, or lost it where services differ.");
                var items = view.HeaderCopyItems();
                Check(items[0] is MenuFlyoutItem { Text: "Copy name" } name && (string)name.Tag == history.CurrentChat!.Title, "Copy name did not use the current title.");
                var phone = items.FirstOrDefault(item => item is MenuFlyoutItem { Text: "Copy number" } or MenuFlyoutSubItem { Text: "Copy number" });
                Check(phoneCount switch { 0 => phone is null, 1 => phone is MenuFlyoutItem, _ => phone is MenuFlyoutSubItem sub && sub.Items.Count == phoneCount }, "Phone copy menu did not follow the number of distinct values.");
                var values = ConversationAccounts.Phones(history.Accounts).Select(value => value.Value);
                Check(phone switch { MenuFlyoutItem single => values.SequenceEqual([(string)single.Tag]),
                    MenuFlyoutSubItem sub => values.SequenceEqual(sub.Items.Cast<MenuFlyoutItem>().Select(item => (string)item.Tag)), _ => !values.Any() }, "Menu phone values diverged from the pane's projection.");
                var accountNames = items.OfType<MenuFlyoutSubItem>().FirstOrDefault(item => item.Text == "Copy account name");
                var simplePhone = history.CurrentChat is { Network: "Google Messages", Type: "single", MemberChatIds.Count: 0 };
                Check(simplePhone ? accountNames is null && items.Count == 2 : accountNames is not null &&
                    accountNames.Items.Cast<MenuFlyoutItem>().Select(item => (string)item.Tag)
                    .SequenceEqual(ConversationAccounts.Names(history.Accounts).Select(value => value.Value)), "Account name menu diverged from the pane's projection or duplicated RCS actions.");
            }
        }
        finally { view.Close(); root.Children.Clear(); window.AppWindow.Resize(new Windows.Graphics.SizeInt32(840, 680)); }
    }

    private sealed class DetailsIdentityReader(PhotoSendBackend inner) : IChatReader
    {
        public List<ChatSummary> Chats { get; } = [inner.Chat];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(chat => chat.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            chatId == inner.Chat.Id ? inner.GetMessagesAsync(chatId, olderThan, cancellationToken) : Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
}
