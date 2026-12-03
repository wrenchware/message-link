using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

internal sealed partial class HistoryLayoutProbe
{
    // Exercise the production view and loading/reveal timers, not a second copy of the scrolling algorithm.
    // Neither fake has a provider, disk store, read marker or usable send implementation.
    private async Task CheckColdConversationAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var delay in new[] { 900, 620 })
        {
            ProbeStep($"cold {delay}ms setup");
            var backend = new ColdConversationBackend();
            var tokens = new ColdTokens();
            var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox, backend);
            var actions = new MessageActionsViewModel(backend, tokens, composer);
            var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
            var media = await ColdMedia.CreateAsync();
            var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
                .AddSingleton<IMediaReader>(media).AddSingleton<ITypingService>(backend).BuildServiceProvider();
            syntheticProviders.Add(provider);
            SetSyntheticServices(provider);
            var cache = new ConversationCache(new PrivateState(new ColdMemoryState(), tokens));
            if (delay > 700)
                await cache.SaveAsync(new HistorySnapshot(backend.Chat, [], null, false, new HashSet<string>()));
            using var history = new ConversationViewModel(backend, cache) { LinkPreviewsEnabled = false };
            using var chats = new ChatListViewModel(backend);
            var view = new ConversationView(history, composer, transfers,
                new ConnectionViewModel(backend), chats, tokens) { Width = 580, Height = 540 };
            // Window-active deliberately stays false, independently of every fake's inability to write a read marker.
            root.Children.Add(view);
            await Task.Delay(80); root.UpdateLayout();
            var list = (ListView)view.FindName("MessageList");
            var unprotectedFirstRow = false;
            var hiddenEntrance = false;
            list.ContainerContentChanging += (_, args) =>
            {
                if (view.ProbeHistoryHidden && args.Item is MessageItemViewModel { AnimateEntrance: true }) hiddenEntrance = true;
            };
            history.Messages.CollectionChanged += (_, args) =>
            {
                // A whole history is drawn as one Reset (FillableCollection); a lone row may still arrive as an Add.
                if (args.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Add && history.Messages.Count == 1 ||
                    args.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Reset && history.Messages.Count > 0)
                    unprotectedFirstRow |= !view.ProbeHistoryHidden;
            };
            try
            {
                ProbeStep($"cold {delay}ms initial reveal");
                view.BeginConversationSwitch();
                var opening = history.OpenAsync(backend.Chat);
                var title = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual((UIElement)view.FindName("ConversationTitle"));
                Check(title.Opacity > .99, "a first open hid its already-known title behind the history reveal");
                await Task.Delay(delay);
                if (delay > 700) Check(!view.ProbeHistoryHidden, "cold load did not reveal its empty loading state");
                var arrival = Stopwatch.StartNew();
                backend.Release();
                await opening;
                Check(!unprotectedFirstRow, "cold history inserted its first row into an uncovered pane");
                while (view.ProbeHistoryHidden && arrival.ElapsedMilliseconds < 3000) await Task.Delay(10);
                Check(!view.ProbeHistoryHidden, "cold history stayed hidden past its bounded layout pass");
                // Whether the reveal came from the settling and not the 700 ms deadline is what the samples below hold: at the end
                // and unmoved from the first frame shown, not a minimum time after arrival.
                report.AppendLine($"PASS first open shows its already-known title while the history settles (response {delay}ms)");
                Check(!hiddenEntrance, "saved-page arrivals replayed individual entrances beneath the conversation reveal");
                var viewer = ConversationView.FindScrollViewer(list) ?? throw new InvalidOperationException("No conversation scroller");
                var offset = viewer.VerticalOffset;
                var photo = ColdTile(list, history, "398", "synthetic-cold-photo-398")
                    ?? throw new InvalidOperationException("The current photo row did not realize its thumbnail");
                var link = ColdTile(list, history, "399", "synthetic-cold-link-399")
                    ?? throw new InvalidOperationException("The current link row did not realize its preview");
                var photoHeight = photo.ActualHeight;
                var linkHeight = link.ActualHeight;
                Check(photoHeight > 0 && linkHeight > photoHeight && !ColdDecoded(photo) && !ColdDecoded(link),
                    "cold group did not reserve both its photograph and ordinary link card before image bytes arrived");
                for (var sample = 0; sample < 12; sample++)
                {
                    await Task.Delay(25); root.UpdateLayout();
                    Check(viewer.ScrollableHeight - viewer.VerticalOffset < 1, "cold conversation revealed before reaching its final row");
                    Check(Math.Abs(viewer.VerticalOffset - offset) < 1, $"revealed cold conversation moved during its first frames (sample {sample}: {offset:0.#}->{viewer.VerticalOffset:0.#} of {viewer.ScrollableHeight:0.#})");
                }
                Check(history.Messages.Count == 400, "cold synthetic history lost messages");
                report.AppendLine($"PASS actual conversation settles 400 mixed text/photo/link group rows before reveal (response {delay}ms)");

                // Media bytes intentionally arrive after the list is visible, through the production image decoder.
                ProbeStep($"cold {delay}ms delayed photo/link decode");
                media.Release();
                var decoding = Stopwatch.StartNew();
                while ((!ColdDecoded(photo) || !ColdDecoded(link)) && decoding.ElapsedMilliseconds < 3000)
                {
                    await Task.Delay(25); root.UpdateLayout();
                    Check(viewer.ScrollableHeight - viewer.VerticalOffset < 1 && Math.Abs(viewer.VerticalOffset - offset) < 1,
                        "delayed photo/link decode moved the visible cold history");
                }
                Check(ColdDecoded(photo) && ColdDecoded(link), "generated cold photo/link thumbnails did not decode");
                Check(Math.Abs(photo.ActualHeight - photoHeight) < 1 && Math.Abs(link.ActualHeight - linkHeight) < 1,
                    "delayed photo/link decode changed the reserved card footprint");
                report.AppendLine("PASS delayed photograph and ordinary link-preview image decode preserves card sizes and bottom position");

                // Metadata arrival is a different path: a plain link gains an entire native preview card.
                ProbeStep($"cold {delay}ms late preview at bottom");
                backend.AddPreview(397);
                await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, backend.Chat.Id, ["397"])], false, default);
                await WaitForBottomAsync();
                Check(ColdTile(list, history, "397", "synthetic-cold-link-397") is not null,
                    "late link metadata did not create a native card in the actual conversation");
                report.AppendLine("PASS late link metadata grows a text row into a native card while the actual conversation remains bottom-anchored");

                var photoReads = media.ReadCount("synthetic-cold-photo-398");
                var linkReads = media.ReadCount("synthetic-cold-link-399");
                ProbeStep($"cold {delay}ms warm revisit");
                view.BeginConversationSwitch();
                Check(Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual((UIElement)view.FindName("ConversationTitle")).Opacity > .99,
                    "a switch after a real history hid its title behind the history reveal");
                await history.OpenAsync(backend.Chat);
                var revisit = Stopwatch.StartNew();
                while (view.ProbeHistoryHidden && revisit.ElapsedMilliseconds < 3000) await Task.Delay(10);
                Check(!view.ProbeHistoryHidden && viewer.ScrollableHeight - viewer.VerticalOffset < 1 && backend.HistoryReads == 1,
                    "warm conversation revisit lost its cached end position");
                photo = ColdTile(list, history, "398", "synthetic-cold-photo-398")
                    ?? throw new InvalidOperationException("The revisited photo row did not realize its thumbnail");
                link = ColdTile(list, history, "399", "synthetic-cold-link-399")
                    ?? throw new InvalidOperationException("The revisited link row did not realize its preview");
                Check(ColdDecoded(photo) && ColdDecoded(link) && media.ReadCount("synthetic-cold-photo-398") == photoReads &&
                    media.ReadCount("synthetic-cold-link-399") == linkReads, "warm group revisit re-read its decoded photo/link thumbnails");
                Check(Math.Abs(photo.ActualHeight - photoHeight) < 1 && Math.Abs(link.ActualHeight - linkHeight) < 1,
                    "warm group revisit changed its photo/link footprints");
                report.AppendLine("PASS actual conversation warm revisit reuses decoded photo/link thumbnails and retains its end position");

                var hit = history.Messages.Single(row => row.Message.Id == "390").Message;
                ProbeStep($"cold {delay}ms search navigation to older row");
                Check(await view.OpenSearchHitAsync(new(backend.Chat, hit)), "synthetic older reading position could not be opened");
                var positioning = Stopwatch.StartNew();
                while (view.ProbeHistoryHidden && positioning.ElapsedMilliseconds < 3000) await Task.Delay(10);
                root.UpdateLayout();
                var readingRow = history.Messages.Single(row => row.Message.Id == "390");
                var readingContainer = (FrameworkElement)list.ContainerFromItem(readingRow);
                var readingY = readingContainer.TransformToVisual(list).TransformPoint(default).Y;
                Check(viewer.ScrollableHeight - viewer.VerticalOffset > 64, "synthetic older reading position was still at the end");
                ProbeStep($"cold {delay}ms late preview while reading older row");
                backend.AddPreview(391);
                await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, backend.Chat.Id, ["391"])], false, default);
                for (var sample = 0; sample < 12; sample++)
                {
                    await Task.Delay(25); root.UpdateLayout();
                    Check(viewer.ScrollableHeight - viewer.VerticalOffset > 64 &&
                        Math.Abs(readingContainer.TransformToVisual(list).TransformPoint(default).Y - readingY) < 1,
                        "late link metadata pulled the reader away from an older message");
                }
                Check(ColdTile(list, history, "391", "synthetic-cold-link-391") is not null,
                    "late link metadata did not realize a card beside the older reading position");
                report.AppendLine("PASS late native link-preview insertion preserves the actual conversation's older reading position");

                async Task WaitForBottomAsync()
                {
                    var settling = Stopwatch.StartNew();
                    while (settling.ElapsedMilliseconds < 3000)
                    {
                        await Task.Delay(25); root.UpdateLayout();
                        if (viewer.ScrollableHeight - viewer.VerticalOffset < 1 &&
                            ColdTile(list, history, "397", "synthetic-cold-link-397") is not null) return;
                    }
                    throw new InvalidOperationException("Late preview growth did not remain at the end");
                }
            }
            finally { ProbeStep($"cold {delay}ms teardown"); view.Close(); root.Children.Clear(); await Task.Delay(40); }
        }
    }

    // A newest row the view cannot show whole together with the list's 12 px bottom padding: an Instagram reel card
    // (676 px in a 679 px view) can hold a merged conversation covered for the full two-second reveal bound and then shake
    // it 9 px at a time, because ScrollIntoView pulls the row's top into view and the end scroll pushes it back each pass
    // (settled ms=2004 samples=0 bottom=False, moves=10 largest_px=12). Both sizes: a row that fits
    // the view but not with the padding, and one taller than the view.
    private async Task CheckTallNewestRowAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var (name, spare) in new[] { ("inside the padding", 6.0), ("taller than the view", -120.0) })
        {
            ProbeStep($"tall newest row {name} setup");
            var backend = new ColdConversationBackend { TallNewest = true };
            var tokens = new ColdTokens();
            var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox, backend);
            var actions = new MessageActionsViewModel(backend, tokens, composer);
            var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
            var media = await ColdMedia.CreateAsync();
            media.Release();
            var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
                .AddSingleton<IMediaReader>(media).AddSingleton<ITypingService>(backend).BuildServiceProvider();
            syntheticProviders.Add(provider);
            SetSyntheticServices(provider);
            var cache = new ConversationCache(new PrivateState(new ColdMemoryState(), tokens));
            using var history = new ConversationViewModel(backend, cache) { LinkPreviewsEnabled = false };
            using var chats = new ChatListViewModel(backend);
            var view = new ConversationView(history, composer, transfers,
                new ConnectionViewModel(backend), chats, tokens) { Width = 580, Height = 900 };
            root.Children.Add(view);
            await Task.Delay(80); root.UpdateLayout();
            var list = (ListView)view.FindName("MessageList");
            try
            {
                // Opened once in a view that holds the row easily, to learn its height; then sized around it and opened again
                // from the warm copy, which is the path a kept or saved conversation takes.
                view.BeginConversationSwitch();
                backend.Release();
                await history.OpenAsync(backend.Chat);
                var waiting = Stopwatch.StartNew();
                while (view.ProbeHistoryHidden && waiting.ElapsedMilliseconds < 3000) await Task.Delay(10);
                var viewer = ConversationView.FindScrollViewer(list) ?? throw new InvalidOperationException("No conversation scroller");
                var newest = history.Messages[^1];
                var row = list.ContainerFromItem(newest) as FrameworkElement
                    ?? throw new InvalidOperationException("The tall newest row did not realize");
                var rowHeight = row.ActualHeight;
                var padding = list.Padding.Bottom;
                Check(rowHeight > 200 && padding > spare, $"The tall fixture row is {rowHeight:0.#} px with {padding:0.#} px of bottom padding.");
                var target = rowHeight + spare;
                view.Height += target - viewer.ViewportHeight;
                await Task.Delay(60); root.UpdateLayout();
                Check(Math.Abs(viewer.ViewportHeight - target) < 1.5, $"The view could not be sized to {target:0.#} px (it is {viewer.ViewportHeight:0.#}).");

                ProbeStep($"tall newest row {name} reveal");
                view.BeginConversationSwitch();
                var reveal = Stopwatch.StartNew();
                await history.OpenAsync(backend.Chat);
                while (view.ProbeHistoryHidden && reveal.ElapsedMilliseconds < 3000) await Task.Delay(10);
                var revealMs = reveal.ElapsedMilliseconds;
                Check(!view.ProbeHistoryHidden && revealMs < 1000,
                    $"A newest row {rowHeight:0} px tall in a {viewer.ViewportHeight:0} px view kept the conversation covered for {revealMs} ms.");
                var offset = viewer.VerticalOffset;
                for (var sample = 0; sample < 12; sample++)
                {
                    await Task.Delay(25); root.UpdateLayout();
                    Check(viewer.ScrollableHeight - viewer.VerticalOffset < 1 && Math.Abs(viewer.VerticalOffset - offset) < 1,
                        $"With a newest row {rowHeight:0} px tall in a {viewer.ViewportHeight:0} px view, sample {sample} was at " +
                        $"{viewer.VerticalOffset:0.#} of {viewer.ScrollableHeight:0.#} (revealed at {offset:0.#}).");
                }
                report.AppendLine($"PASS a newest row {name} ({rowHeight:0} px in a {viewer.ViewportHeight:0} px view) is revealed at the end in {revealMs} ms and stays still");
            }
            finally { ProbeStep($"tall newest row {name} teardown"); view.Close(); root.Children.Clear(); await Task.Delay(40); }
        }
    }

    private static AttachmentImage? ColdTile(ListView list, ConversationViewModel history, string messageId, string mediaId)
    {
        var row = history.Messages.Single(item => item.Message.Id == messageId);
        if (list.ContainerFromItem(row) is not FrameworkElement { IsLoaded: true } container) return null;
        Check(ReferenceEquals(list.ItemFromContainer(container), row), "history returned a recycled container for the current message");
        // WinUI can retain old/recycled visuals in its tree during a revisit. Only the container and bubble
        // currently bound to this exact row are evidence of what the reader is seeing.
        return ColdChildren<MessageBubble>(container)
            .Where(bubble => bubble.IsLoaded && ReferenceEquals(bubble.DataContext, row))
            .SelectMany(bubble => ColdChildren<AttachmentImage>(bubble))
            .SingleOrDefault(tile => tile.IsLoaded && tile.Visibility == Visibility.Visible && tile.Attachment.Id == mediaId);
    }
    private static bool ColdDecoded(DependencyObject item) => ColdChildren<Image>(item).Any(image => image.Source is BitmapImage);
    private static IEnumerable<T> ColdChildren<T>(DependencyObject item) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
        {
            var child = VisualTreeHelper.GetChild(item, i);
            if (child is T match) yield return match;
            foreach (var descendant in ColdChildren<T>(child)) yield return descendant;
        }
    }

    private sealed class ColdMedia(byte[] photo, byte[] link) : IMediaReader
    {
        private readonly TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<string, int> reads = [];
        public int ReadCount(string id) => reads.GetValueOrDefault(id);
        public void Release() => release.TrySetResult(true);
        public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            if (attachment.Id is not { } id || !id.StartsWith("synthetic-cold-", StringComparison.Ordinal))
                throw new InvalidOperationException("Synthetic media reader refuses non-fixture media");
            reads[id] = ReadCount(id) + 1;
            await release.Task.WaitAsync(cancellationToken);
            return attachment.Link is null ? photo : link;
        }
        public static async Task<ColdMedia> CreateAsync() => new(await PngAsync(160, 90), await PngAsync(200, 100));
        private static async Task<byte[]> PngAsync(uint width, uint height)
        {
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            var pixels = new byte[width * height * 4];
            for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 140; pixels[i + 1] = 95; pixels[i + 2] = 55; pixels[i + 3] = 255; }
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, width, height, 96, 96, pixels);
            await encoder.FlushAsync(); stream.Seek(0);
            using var input = new DataReader(stream.GetInputStreamAt(0));
            await input.LoadAsync((uint)stream.Size);
            var png = new byte[stream.Size]; input.ReadBytes(png); return png;
        }
    }

    private sealed class ColdTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-cold-history");
    }

    private sealed class ColdMemoryState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> data = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(data.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        { data[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        { data.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(data.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }

    private sealed class ColdConversationBackend : IChatReader, IMessageSender, IMessageActions, IAttachmentBackend, ITypingService, IChatBackend
    {
        private readonly TaskCompletionSource<Page<ChatMessage>> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ChatSummary Chat { get; } = new("synthetic:cold-group", "synthetic", "Synthetic group", "Messenger", "group",
            new DateTimeOffset(2026, 9, 21, 12, 0, 0, TimeSpan.Zero), 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [], 4);
        public int HistoryReads;
        // The newest message as one long text row instead of a link card (CheckTallNewestRowAsync).
        public bool TallNewest { get; init; }
        private ChatMessage[] messages = [];
        private static MessageAttachment LinkPreview(int index) => new("Synthetic webpage", "img", "image/png", null,
            false, false, false, "synthetic-cold-link-" + index, "synthetic:link-" + index, 200, 100,
            Link: "https://example.invalid/page-" + index, Description: "A generated ordinary webpage preview.");
        public void Release()
        {
            messages = Enumerable.Range(0, 400).Select(i => new ChatMessage(i.ToString(), Chat.Id, "synthetic-person-" + i % 4,
                "Synthetic participant " + i % 4, Chat.LastActivity!.Value.AddMinutes(i - 400), i.ToString("D4"),
                string.Join(" ", Enumerable.Repeat("Generated group conversation row.", 1 + i % 7)), "text", i % 5 == 0,
                false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()))).ToArray();
            for (var i = 0; i < messages.Length; i++)
            {
                if (i == 398 || i % 40 == 16)
                    messages[i] = messages[i] with { Text = null, Attachments = [new("Synthetic photograph", "img", "image/png", null,
                        false, false, false, "synthetic-cold-photo-" + i, "synthetic:photo-" + i, 160, 90)] };
                else if (i == 399 || i % 40 == 17)
                    messages[i] = messages[i] with { Text = "https://example.invalid/page-" + i, Attachments = [LinkPreview(i)] };
                else if (i is 391 or 397) messages[i] = messages[i] with { Text = "https://example.invalid/page-" + i };
            }
            if (TallNewest)
                messages[^1] = messages[^1] with { Attachments = [],
                    Text = string.Join(" ", Enumerable.Repeat("Generated tall newest row that wraps over many lines.", 40)) };
            response.TrySetResult(new(messages, false, null, null));
        }
        public void AddPreview(int index) => messages[index] = messages[index] with { Attachments = [LinkPreview(index)] };
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([Chat], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        { HistoryReads++; return response.Task.WaitAsync(cancellationToken); }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, "Synthetic read-only history"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(messages.Single(message => message.ChatId == chatId && message.Id == messageId));
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(new MessageActionOptions(false, [], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => GetSendPermissionAsync(chatId, cancellationToken);
        public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => GetSendPermissionAsync(chatId, cancellationToken);
        public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => Task.FromResult(new AttachmentCaptionSupport(false, null));
        public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null) => throw new NotSupportedException();
        public bool CanSave(MessageAttachment attachment) => false;
        public Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BackendInfo("Synthetic", "1", false));
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatAccount>>([]);
    }
}
