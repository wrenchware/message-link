using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Shared content on its Links tab, in the real dialog, over synthetic history: titles only where they are real, whole
// addresses, fixed thumbnails, Copy, the row menu, Go to message and relayout when the window changes size, in both
// themes. Pictures are generated, copying goes to the probe instead of the clipboard, and no link is ever opened.
internal static class SharedLinksLayoutProbeChecks
{
    internal static async Task RunAsync(Grid root, Window window, System.Text.StringBuilder report)
    {
        root.Children.Clear();
        var picture = await InstagramCardLayoutProbeChecks.MakeImageAsync(160, 120);
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 900));
            await Task.Delay(150);
            var history = new SyntheticHistory();
            var media = new SyntheticPictures(picture);
            // Two Messenger accounts, so the conversation's own account is named beside its service.
            var merges = new MergedConversations(new PrivateState(new NoState(), new NoTokens()));
            merges.SetAccounts([new("home", "Messenger", "Home", "connected", "synthetic", "local"),
                new("work", "Messenger", "Work", "connected", "synthetic", "local")]);
            merges.Observe([history.Chat, history.Chat with { Id = "synthetic:elsewhere", AccountId = "home" }]);
            var copied = new List<string>();
            var expected = SharedContent.Collect(history.Messages, SharedContentKind.Links);
            ChatMessage? chosen = null;
            var returned = await PhotoGalleryDialog.ProbeAsync(history.Chat, root.XamlRoot, history, media, merges, theme, SharedContentKind.Links,
                text => { copied.Add(text); return true; }, async gallery =>
                {
                    await Task.Delay(250);
                    var dialog = gallery.ProbeDialog!;
                    var content = gallery.ProbeContent!;
                    var entries = gallery.ProbeEntries;
                    content.UpdateLayout();
                    var surface = Descendants(dialog).OfType<Border>().FirstOrDefault(b => b.Name == "BackgroundElement")
                        ?? throw new InvalidOperationException("Shared content did not show its native dialog surface.");
                    var rows = entries.Items.OfType<ListViewItem>().ToArray();
                    Check(rows.Length == expected.Count && entries.IsItemClickEnabled, "The Links tab did not draw one clickable row per link.");
                    Check(rows.Select(row => ((SharedContentItem)row.Tag).Message.Id).SequenceEqual(expected.Select(item => item.Message.Id)),
                        "The Links tab changed the newest-first order.");

                    foreach (var row in rows)
                    {
                        entries.ScrollIntoView(row);
                        await Task.Delay(40); content.UpdateLayout();
                        var item = (SharedContentItem)row.Tag;
                        var layout = (Grid)row.Content;
                        var title = (TextBlock)layout.FindName("TitleText");
                        var address = (TextBlock)layout.FindName("AddressText");
                        var detail = (TextBlock)layout.FindName("DetailText");
                        var wanted = SharedLinkPresentation.Title(item.Title, item.Link!);
                        Check((title.Visibility == Visibility.Visible) == (wanted is not null) && (wanted is null || title.Text == wanted),
                            "A link row showed a title that only repeats its address, or hid a real one.");
                        Check(wanted is null || title.ActualHeight < 26, "A link title took more than one line.");
                        var (host, path) = SharedLinkPresentation.Address(item.Link!);
                        Check(address.Inlines.Count == 2 && address.Inlines[0] is Run { Text: var shownHost } hostRun && shownHost == host &&
                            hostRun.FontWeight.Weight == FontWeights.SemiBold.Weight && address.Inlines[1] is Run { Text: var shownPath } && shownPath == path,
                            "A link row did not show its whole address with the host in semibold.");
                        Check(address.IsTextSelectionEnabled && address.MaxLines == 3 && address.TextTrimming == TextTrimming.CharacterEllipsis,
                            "The address is not selectable, or not held to three lines.");
                        Check(address.ActualHeight < 3.6 * 18, $"An address ran past three lines: {address.ActualHeight:0}px.");
                        foreach (var ink in new[] { (address.Inlines[1] as Run)?.Foreground, detail.Foreground })
                        {
                            var color = (ink as SolidColorBrush)?.Color;
                            Check(color is { A: > 0 } c && (theme == ElementTheme.Light ? c.R + c.G + c.B < 384 : c.R + c.G + c.B > 384),
                                "Secondary link text used ink from the wrong dialog theme.");
                        }
                        // The synthetic conversation's id has no known prefix, which would read Google Messages; its own
                        // conversation says Messenger, on the second of two Messenger accounts.
                        Check(detail.Text == SharedLinkPresentation.Detail(item.Message.Timestamp, "Messenger · Work"),
                            "A link row did not name the service and account from its own conversation.");
                        var frame = (Border)layout.FindName("Thumbnail");
                        var preview = item.Attachment is { } attachment && (attachment.Id ?? attachment.SourceUrl) is not null;
                        Check((frame.Visibility == Visibility.Visible) == preview, "A thumbnail slot appeared without a preview, or not with one.");
                        if (!preview) continue;
                        var image = (Image)layout.FindName("ThumbnailImage");
                        var glyph = (FontIcon)layout.FindName("ThumbnailGlyph");
                        for (var attempt = 0; attempt < 80 && image.Source is null && glyph.Visibility != Visibility.Visible; attempt++)
                        { await Task.Delay(25); content.UpdateLayout(); }
                        Check(Math.Abs(frame.ActualWidth - 56) < 1 && Math.Abs(frame.ActualHeight - 56) < 1, "A thumbnail was not its fixed square.");
                        Check(item.Attachment!.Id == SyntheticPictures.Broken
                            ? image.Source is null && glyph.Visibility == Visibility.Visible
                            : image.Source is BitmapImage && glyph.Visibility == Visibility.Collapsed,
                            "A thumbnail did not show its picture, or a preview that cannot be read did not show the link symbol.");
                    }
                    Check(media.Reads == media.Distinct, "A preview was read more than once.");
                    Check(rows.Any(row => ((TextBlock)((Grid)row.Content).FindName("AddressText")).IsTextTrimmed),
                        "The longest synthetic address was not ellipsized at three lines.");
                    Check(rows.Any(row => ((TextBlock)((Grid)row.Content).FindName("TitleText")).IsTextTrimmed),
                        "The longest synthetic title was not ellipsized.");
                    entries.ScrollIntoView(rows[0]);
                    await Task.Delay(80); content.UpdateLayout();
                    await InstagramCardLayoutProbeChecks.SaveAsync(surface, $"shared-links-{theme.ToString().ToLowerInvariant()}.png");

                    // Copy: hidden at rest and taking no clicks, shown with focus in the row, and the button and the menu
                    // both copy the link.
                    static Button CopyOf(ListViewItem row) => (Button)((Grid)row.Content).FindName("CopyButton");
                    // Any row but the one the pointer may happen to rest on, and with focus elsewhere.
                    Check(rows.Count(row => CopyOf(row) is { Opacity: 0, IsHitTestVisible: false }) >= rows.Length - 2,
                        "Copy showed, or took clicks, on rows with neither the pointer nor focus.");
                    // A row whose Copy is hidden before it takes focus, so the pointer resting on a row cannot pass for focus.
                    var first = rows.First(row => CopyOf(row).Opacity == 0);
                    var firstLink = ((SharedContentItem)first.Tag).Link!;
                    var firstLayout = (Grid)first.Content;
                    var copy = CopyOf(first);
                    var label = (TextBlock)firstLayout.FindName("CopyLabel");
                    entries.ScrollIntoView(first);
                    await Task.Delay(60); content.UpdateLayout();
                    Check(copy.Opacity == 0 && !copy.IsHitTestVisible, "Copy showed before its row took focus.");
                    first.Focus(FocusState.Keyboard);
                    await Task.Delay(60);
                    Check(copy.Opacity == 1 && copy.IsHitTestVisible, "Copy did not show when its row took keyboard focus.");
                    Invoke(new ButtonAutomationPeer(copy));
                    await Task.Delay(60);
                    Check(copied.SequenceEqual([firstLink.AbsoluteUri]) && label.Text == "Copied", "The Copy button did not copy the link and say so.");
                    var menu = first.ContextFlyout as MenuFlyout ?? throw new InvalidOperationException("A link row has no menu.");
                    var actions = menu.Items.OfType<MenuFlyoutItem>().ToArray();
                    Check(actions.Select(action => action.Text).SequenceEqual([SharedLinkPresentation.OpenLabel(firstLink), "Copy link", "Go to message"]),
                        "The link menu does not offer Open link, Copy link and Go to message.");
                    Check(rows.Any(row => (row.ContextFlyout as MenuFlyout)?.Items.OfType<MenuFlyoutItem>().First().Text == "Open in Instagram"),
                        "An Instagram link's menu did not say where it opens.");
                    menu.ShowAt(first);
                    await Task.Delay(80);
                    Invoke(new MenuFlyoutItemAutomationPeer(actions[1]));
                    menu.Hide();
                    await Task.Delay(60);
                    Check(copied.Count == 2 && copied[1] == firstLink.AbsoluteUri, "Copy link in the menu did not copy the link.");

                    // Relayout: a smaller window takes a narrower gallery, and the original size brings it back.
                    var wide = content.Width;
                    window.AppWindow.Resize(new Windows.Graphics.SizeInt32(700, 640));
                    await Task.Delay(350); content.UpdateLayout();
                    var narrow = PhotoGalleryDialog.ProbeContentSize(root.XamlRoot.Size, SharedContentKind.Links);
                    Check(content.Width < wide && Math.Abs(content.Width - narrow.Width) < 1 && Math.Abs(content.Height - narrow.Height) < 1 &&
                        gallery.ProbeTitle?.Width == content.Width && gallery.ProbeColumns == narrow.Columns,
                        "Shared content did not lay out again when the window was made smaller.");
                    var bounds = content.TransformToVisual(surface).TransformBounds(new(0, 0, content.ActualWidth, content.ActualHeight));
                    Check(bounds.X >= -1 && bounds.Y >= -1 && bounds.Right <= surface.ActualWidth + 1 && bounds.Bottom <= surface.ActualHeight + 1,
                        "Shared content was clipped by its dialog after the window was made smaller.");
                    await InstagramCardLayoutProbeChecks.SaveAsync(surface, $"shared-links-{theme.ToString().ToLowerInvariant()}-narrow.png");

                    // A popped-out conversation's window, which opens at 560 by 780: the list takes its whole width rather
                    // than whole photo tiles, Copy keeps only its symbol, and every row still says when and where.
                    window.AppWindow.Resize(new Windows.Graphics.SizeInt32(560, 780));
                    await Task.Delay(350); content.UpdateLayout();
                    var popped = PhotoGalleryDialog.ProbeContentSize(root.XamlRoot.Size, SharedContentKind.Links);
                    Check(Math.Abs(content.Width - popped.Width) < 1 && Math.Abs(popped.Width - Math.Max(280, root.XamlRoot.Size.Width - 96)) < 1,
                        "Links did not take the whole width of a popped-out conversation's window.");
                    foreach (var row in rows)
                    {
                        entries.ScrollIntoView(row);
                        await Task.Delay(40); content.UpdateLayout();
                        var layout = (Grid)row.Content;
                        Check(!((TextBlock)layout.FindName("DetailText")).IsTextTrimmed,
                            "A link row cut short when and where it was shared in a popped-out conversation's window.");
                        Check(((TextBlock)layout.FindName("CopyLabel")).Visibility == Visibility.Collapsed && CopyOf(row).MinWidth == 0,
                            "Copy kept its word in a popped-out conversation's window.");
                        Check(((TextBlock)layout.FindName("AddressText")).ActualHeight < 3.6 * 18, "An address ran past three lines in a narrow row.");
                    }
                    entries.ScrollIntoView(rows[0]);
                    await Task.Delay(80); content.UpdateLayout();
                    bounds = content.TransformToVisual(surface).TransformBounds(new(0, 0, content.ActualWidth, content.ActualHeight));
                    Check(bounds.X >= -1 && bounds.Right <= surface.ActualWidth + 1, "Links ran off the side of a popped-out conversation's window.");
                    await InstagramCardLayoutProbeChecks.SaveAsync(surface, $"shared-links-{theme.ToString().ToLowerInvariant()}-popout.png");
                    window.AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 900));
                    await Task.Delay(350); content.UpdateLayout();
                    Check(Math.Abs(content.Width - wide) < 1, "Shared content did not return to its width when the window was made larger again.");
                    await Task.Delay(60);
                    Check(rows.All(row => ((TextBlock)((Grid)row.Content).FindName("CopyLabel")).Visibility == Visibility.Visible || !row.IsLoaded),
                        "Copy did not take its word back when the window was made larger again.");

                    // Go to message closes the dialog and hands back the row's message; nothing opens here.
                    var target = rows[^1];
                    entries.ScrollIntoView(target);
                    await Task.Delay(80); content.UpdateLayout();
                    chosen = ((SharedContentItem)target.Tag).Message;
                    var targetMenu = (MenuFlyout)target.ContextFlyout;
                    targetMenu.ShowAt(target);
                    await Task.Delay(80);
                    Invoke(new MenuFlyoutItemAutomationPeer(targetMenu.Items.OfType<MenuFlyoutItem>().Last()));
                    await Task.Delay(120);
                });
            Check(returned is not null && chosen is not null && returned.Id == chosen.Id && returned.ChatId == chosen.ChatId,
                "Go to message did not close Shared content with the row's message.");
            report.AppendLine($"PASS native Shared content links: titles, full addresses, thumbnails, Copy, menu, Go to message and relayout theme={theme}");
        }
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 900));
        root.Children.Clear();
    }

    private static void Invoke(AutomationPeer peer) => ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    private static IEnumerable<DependencyObject> Descendants(DependencyObject item)
    {
        yield return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            foreach (var descendant in Descendants(VisualTreeHelper.GetChild(item, i))) yield return descendant;
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class SyntheticHistory : IChatReader
    {
        public ChatSummary Chat { get; } = new("synthetic:links", "work", "Alex Morgan", "Messenger", "single", null, 0, false, false,
            false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1);
        public IReadOnlyList<ChatMessage> Messages { get; }

        public SyntheticHistory()
        {
            var at = new DateTimeOffset(2026, 9, 21, 16, 0, 0, TimeSpan.Zero);
            var longPath = string.Join("/", Enumerable.Range(1, 14).Select(i => "a-rather-long-path-segment-" + i));
            MessageAttachment Preview(string? name, string id, string link) =>
                new(name, "img", "image/png", null, false, false, false, id, Link: link);
            Messages =
            [
                Message("links-1", at, $"Read this https://www.example.com/{longPath}?utm_source=chat&utm_medium=message#section-three", []),
                Message("links-2", at.AddMinutes(-5), null, [Preview(
                    "A real page title that is long enough to be trimmed at the end of its single line, because it keeps going and going well past any width",
                    "preview-titled", "https://news.example.org/story/42")]),
                Message("links-3", at.AddMinutes(-10), null, [Preview(SharedLinkPresentation.UntitledPreview, "preview-untitled", "https://example.net/p/9")]),
                Message("links-4", at.AddMinutes(-15), null, [Preview("A synthetic garden reel", SyntheticPictures.Broken, "https://www.instagram.com/reel/synthetic/")]),
                Message("links-5", at.AddMinutes(-20), "https://example.com/ and http://example.com:8080/caf%C3%A9?q=1", []),
            ];
        }

        private ChatMessage Message(string id, DateTimeOffset at, string? text, IReadOnlyList<MessageAttachment> attachments) =>
            new(id, Chat.Id, "person", "Alex", at, id, text, "text", false, false, false, null, null, attachments, [],
                new(null, null, null, null, new Dictionary<string, bool?>()));

        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([Chat], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(chatId == Chat.Id && olderThan is null ? Messages : [], false, null, null));
    }

    // Naming a conversation's account reads nothing stored; anything that tried would find nothing here.
    private sealed class NoTokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(null); }
    private sealed class NoState : IPrivateStateStore
    {
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("The shared links probe must not store anything."));
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class SyntheticPictures(byte[] picture) : IMediaReader
    {
        public const string Broken = "preview-broken";
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        public int Reads;
        public int Distinct => seen.Count;
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            Reads++; seen.Add(attachment.Id ?? "");
            return attachment.Id == Broken ? Task.FromException<byte[]>(new InvalidOperationException("A synthetic preview that cannot be read."))
                : Task.FromResult(picture);
        }
    }
}
