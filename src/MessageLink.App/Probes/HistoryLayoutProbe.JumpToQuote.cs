using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Clicking a quote goes to the message it quotes: the production conversation view, generated conversations only, a reader
// that counts every call and can send nothing. The original ends in the middle of the view and is lit up without any row
// changing size; an original that is not loaded is looked for in at most three older pages, and on Instagram in none.
internal sealed partial class HistoryLayoutProbe
{
    private async Task CheckJumpToQuoteAsync(Grid root, System.Text.StringBuilder report)
    {
        // 300 Messenger rows in one page; the newest quotes the one 200 rows up, held below the drawn rows.
        {
            var backend = new PolishBackend();
            var chat = backend.Add("synthetic:quote-loaded", "Messenger", PolishRows("synthetic:quote-loaded", 300, quote: (299, "row-99")));
            using var rig = CreatePolishRig(root, backend, 620, ElementTheme.Default);
            try
            {
                await rig.OpenAsync(chat);
                var quoting = rig.Row("row-299");
                Check(rig.Bubble(quoting)?.QuoteAnchor is FrameworkElement, "The newest row's quote was not drawn as a clickable surface.");
                var reads = backend.Reads;
                await rig.View.JumpToQuoteAsync(quoting);
                var target = rig.Row("row-99");
                var before = RowShapes(rig.List);
                var container = rig.View.RealizedRowFor(target) as FrameworkElement
                    ?? throw new InvalidOperationException("The quoted row was not realized after the jump.");
                var y = container.TransformToVisual(rig.Viewer).TransformPoint(default).Y;
                var middle = y + container.ActualHeight / 2;
                var viewport = rig.Viewer.ViewportHeight;
                Check(middle >= viewport / 3 && middle <= viewport * 2 / 3,
                    $"The quoted row's middle is at {middle:0} px of a {viewport:0} px view, outside its middle third.");
                Check(rig.View.ProbeQuoteResult == "held" && backend.Reads == reads, "A jump to a held original read history or reported otherwise.");
                Check(rig.Bubble(target)?.ProbeSpotlit == true, $"The quoted row was not highlighted (at the jump: {rig.View.ProbeSpotlightFound}; now bubble={(rig.Bubble(target) is null ? "none" : "found")}).");
                var offset = rig.Viewer.VerticalOffset;
                // The highlight fades over 1.2 s: across it and after it, nothing moves and nothing changes size.
                var watch = Stopwatch.StartNew();
                for (var sample = 0; sample < 80; sample++)
                {
                    await Task.Delay(20); rig.View.UpdateLayout();
                    var nowShapes = RowShapes(rig.List);
                    var worst = before.Where(pair => nowShapes.ContainsKey(pair.Key)).Select(pair => Math.Max(Math.Abs(nowShapes[pair.Key].Top - pair.Value.Top), Math.Abs(nowShapes[pair.Key].Height - pair.Value.Height))).DefaultIfEmpty(-1).Max();
                    Check(SameShapes(before, nowShapes),
                        $"A row moved or changed size while the quoted message was highlighted (sample {sample}: worst {worst:0.#} px, offset {offset:0.#}->{rig.Viewer.VerticalOffset:0.#}, extent {rig.Viewer.ExtentHeight:0}, at {watch.ElapsedMilliseconds} ms, jump {rig.View.ProbeSpotlightFound}; moved {string.Join(",", before.Where(pair => nowShapes.ContainsKey(pair.Key) && Math.Abs(nowShapes[pair.Key].Top - pair.Value.Top) > .5).Take(4).Select(pair => rig.History.Messages.IndexOf((MessageItemViewModel)pair.Key) + ":" + (nowShapes[pair.Key].Top - pair.Value.Top).ToString("0") + "/" + (nowShapes[pair.Key].Height - pair.Value.Height).ToString("0")))}; trace {string.Join(" ", rig.View.ProbeJumpTrace)}).");
                }
                Check(rig.Bubble(target)?.ProbeSpotlit != true, "The highlight was still on after 1.6 s.");
                Check(((FrameworkElement)rig.View.FindName("JumpToLatest")).Visibility == Visibility.Visible, "Jump to latest did not appear after the jump.");
                Check(backend.Reads == reads, "Something read history after a jump to a held original.");
                CheckUnexplained(rig, report, "jump to a loaded quote");
                report.AppendLine($"PASS a quote 200 rows up is centred ({middle:0} of {viewport:0} px) and highlighted with no row moving or resizing and no read");
            }
            finally { rig.Close(root); }
        }

        // 120 rows in pages of 40: the original is two older pages away.
        {
            var backend = new PolishBackend();
            var chat = backend.Add("synthetic:quote-paged", "Messenger", PolishRows("synthetic:quote-paged", 120, quote: (119, "row-30")), pageSize: 40);
            using var rig = CreatePolishRig(root, backend, 620, ElementTheme.Default);
            try
            {
                await rig.OpenAsync(chat);
                Check(backend.Reads == 1 && rig.History.Messages.Count == 40, "The paged synthetic history did not open on its newest page.");
                await rig.View.JumpToQuoteAsync(rig.Row("row-119"));
                await Task.Delay(600); rig.View.UpdateLayout();
                var target = rig.Row("row-30");
                var container = rig.View.RealizedRowFor(target) as FrameworkElement
                    ?? throw new InvalidOperationException($"The paged original was not realized after the jump (index {rig.History.Messages.IndexOf(target)} of {rig.History.Messages.Count}, visible {((rig.List.ItemsPanelRoot as ItemsStackPanel)?.FirstVisibleIndex ?? -1)}..{((rig.List.ItemsPanelRoot as ItemsStackPanel)?.LastVisibleIndex ?? -1)}, offset {rig.Viewer.VerticalOffset:0}/{rig.Viewer.ScrollableHeight:0}, jump {rig.View.ProbeSpotlightFound}, result {rig.View.ProbeQuoteResult}; trace {string.Join(" ", rig.View.ProbeJumpTrace)}).");
                var middle = container.TransformToVisual(rig.Viewer).TransformPoint(default).Y + container.ActualHeight / 2;
                Check(middle >= rig.Viewer.ViewportHeight / 3 && middle <= rig.Viewer.ViewportHeight * 2 / 3, "The paged original was not centred.");
                Check(rig.View.ProbeQuoteResult == "paged" && backend.Reads == 3, $"Finding an original two pages up made {backend.Reads - 1} older reads.");
                // Near the top now, but the history does not go on loading by itself until the reader scrolls.
                await Task.Delay(800);
                Check(backend.Reads == 3, "Older history went on loading by itself after the jump.");
                report.AppendLine("PASS a quote whose original is two older pages up reads exactly those two pages and centres it");
            }
            finally { rig.Close(root); }
        }

        // 400 rows in pages of 40: the original is further up than three pages reach.
        {
            var backend = new PolishBackend();
            var chat = backend.Add("synthetic:quote-far", "Messenger", PolishRows("synthetic:quote-far", 400, quote: (399, "row-5")), pageSize: 40);
            using var rig = CreatePolishRig(root, backend, 620, ElementTheme.Default);
            try
            {
                await rig.OpenAsync(chat);
                await rig.View.JumpToQuoteAsync(rig.Row("row-399"));
                await Task.Delay(300);
                Check(rig.View.ProbeQuoteResult == "not_loaded" && backend.Reads == 4, $"A distant original made {backend.Reads - 1} older reads, not 3.");
                Check(rig.View.ProbeQuoteNoteOpen, "No note said the original is not loaded.");
                // The jump moved nothing, so the reader who clicked at the end still follows the newest message.
                rig.View.UpdateLayout();
                Check(rig.View.ProbeFollowingLatest && rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset < 1,
                    "A jump that found nothing left the history no longer following the newest message.");
                rig.View.ProbeCloseQuoteNote();
                await Task.Delay(800);
                Check(backend.Reads == 4, "Older history went on loading after the jump gave up.");
                report.AppendLine("PASS a quote whose original is beyond three pages reads three, stops, says it isn't loaded and still follows the newest message");
            }
            finally { rig.Close(root); }
        }

        // A jump that lands near the top of a history with more to read: nothing loads by itself until the reader scrolls.
        // Messenger after two pages, and Instagram with its original already loaded. Each view is nudged by the app, as a
        // layout correction would, so the automatic load near the top gets its chance to run.
        foreach (var (id, network, rows, size, quoted, expectReads, expectResult) in new[]
        {
            ("synthetic:quote-top", "Messenger", 200, 40, "row-85", 3, "paged"),
            ("instagram:synthetic-quote-top", "Instagram", 80, 60, "row-22", 1, "held"),
        })
        {
            var backend = new PolishBackend();
            var chat = backend.Add(id, network, PolishRows(id, rows, quote: (rows - 1, quoted)), pageSize: size);
            using var rig = CreatePolishRig(root, backend, 620, ElementTheme.Default);
            try
            {
                await rig.OpenAsync(chat);
                await rig.View.JumpToQuoteAsync(rig.Row($"row-{rows - 1}"));
                await Task.Delay(300); rig.View.UpdateLayout();
                Check(rig.View.ProbeQuoteResult == expectResult && backend.Reads == expectReads,
                    $"The {network} jump near the top reported {rig.View.ProbeQuoteResult} after {backend.Reads} reads.");
                Check(rig.History.HasMore && rig.Viewer.VerticalOffset < 600 && rig.View.ProbeQuoteJumpHold,
                    $"The {network} jump did not land near the top of a history with more to read ({rig.Viewer.VerticalOffset:0} px).");
                rig.Viewer.ChangeView(null, rig.Viewer.VerticalOffset + 1, null, true);
                await Task.Delay(1000);
                Check(backend.Reads == expectReads && backend.Resolves == 0, $"Older {network} history loaded by itself after the jump.");
                report.AppendLine($"PASS {(network == "Instagram" ? "an" : "a")} {network} jump that lands near the top reads nothing more by itself");
            }
            finally { rig.Close(root); }
        }

        // Instagram: more history exists, and none of it is asked for.
        {
            var backend = new PolishBackend();
            var id = "instagram:synthetic-quote";
            var chat = backend.Add(id, "Instagram", PolishRows(id, 80, quote: (79, "row-older")), pageSize: 60);
            using var rig = CreatePolishRig(root, backend, 620, ElementTheme.Default);
            try
            {
                await rig.OpenAsync(chat);
                Check(rig.History.HasMore && backend.Reads == 1, "The synthetic Instagram history did not open with more to read.");
                var quoting = rig.Row("row-79");
                var shapes = RowShapes(rig.List);
                await rig.View.JumpToQuoteAsync(quoting);
                await Task.Delay(300); rig.View.UpdateLayout();
                Check(rig.View.ProbeQuoteResult == "instagram_not_loaded", "An Instagram quote did not report its original as not loaded.");
                Check(rig.View.ProbeQuoteNoteOpen, "No note said the Instagram original is not loaded.");
                Check(SameShapes(shapes, RowShapes(rig.List)), "The note resized or moved the history.");
                rig.View.ProbeCloseQuoteNote();
                await Task.Delay(800);
                Check(backend.Reads == 1 && backend.Resolves == 0, $"An Instagram quote made {backend.Reads - 1 + backend.Resolves} reader calls.");
                report.AppendLine("PASS an Instagram quote whose original is not loaded shows the note and makes no reader call");
            }
            finally { rig.Close(root); }
        }
    }

    // Generated rows, oldest first, a minute apart; one of them may reply to another (or to one that is never loaded).
    private static IEnumerable<ChatMessage> PolishRows(string chatId, int count, (int Row, string To)? quote = null, Func<int, DateTimeOffset>? at = null)
    {
        var start = DateTimeOffset.Now.AddMinutes(-count - 5);
        for (var i = 0; i < count; i++)
            yield return new($"row-{i}", chatId, i % 3 == 0 ? "synthetic:me" : "synthetic:person", i % 3 == 0 ? "You" : "Generated person",
                at?.Invoke(i) ?? start.AddMinutes(i), i.ToString("D5"),
                string.Join(" ", Enumerable.Repeat("Generated history row.", 1 + i % 5)), "text", i % 3 == 0, false, false, null,
                quote is { } reply && reply.Row == i ? reply.To : null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    }

    // Every realized row: where it sits in the list and how tall it is.
    private static Dictionary<object, (double Top, double Height)> RowShapes(ListView list)
    {
        var shapes = new Dictionary<object, (double Top, double Height)>(ReferenceEqualityComparer.Instance);
        if (list.ItemsPanelRoot is not ItemsStackPanel panel) return shapes;
        // The rows on screen: rows kept ready above and below it are still being measured in the background on a busy
        // machine, and their settling is neither visible nor anything an overlay or a brush could have caused.
        // Where each row is on screen, not in the panel: the list corrects estimated heights above the view by moving its
        // offset and its rows together, which leaves every row where the reader sees it.
        foreach (var child in panel.Children)
            if (child is Microsoft.UI.Xaml.Controls.Primitives.SelectorItem { Content: { } item } row && row.ActualHeight > 0)
            {
                var top = row.TransformToVisual(list).TransformPoint(default).Y;
                if (top + row.ActualHeight > 0 && top < list.ActualHeight) shapes[item] = (top, row.ActualHeight);
            }
        return shapes;
    }
    private static bool SameShapes(Dictionary<object, (double Top, double Height)> before, Dictionary<object, (double Top, double Height)> after)
    {
        var shared = 0;
        foreach (var (item, shape) in before)
        {
            if (!after.TryGetValue(item, out var now)) continue;
            shared++;
            if (Math.Abs(now.Top - shape.Top) > .5 || Math.Abs(now.Height - shape.Height) > .5) return false;
        }
        return shared > 0;
    }

    // The layout watch's own verdict on what moved without a cause, from the summary it writes to app.log when it ends.
    // Only a summary written by this End counts: the log is read from where it stood just before, so an earlier case's
    // summary can never stand in for a watch that had already finished.
    private static void CheckUnexplained(PolishRig rig, System.Text.StringBuilder report, string what)
    {
        AppLog.Flush();
        if (!Diagnostics.Recording) { rig.View.ProbeEndLayoutWatch(); report.AppendLine($"SKIP layout watch unexplained_px after {what}: diagnostics are off"); return; }
        long start;
        try { start = new FileInfo(AppLog.FilePath).Length; }
        catch (IOException) { start = 0; }
        rig.View.ProbeEndLayoutWatch();
        AppLog.Flush();
        string? summary = null;
        try
        {
            using var stream = new FileStream(AppLog.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // A log rotated in between starts again from nothing.
            stream.Seek(stream.Length >= start ? start : 0, SeekOrigin.Begin);
            using var text = new StreamReader(stream);
            while (text.ReadLine() is { } line) if (line.Contains("layout watch end=", StringComparison.Ordinal)) summary = line;
        }
        catch (IOException) { }
        var match = summary is null ? null : System.Text.RegularExpressions.Regex.Match(summary, @"unexplained_px=(\d+)");
        Check(match is { Success: true }, $"The layout watch wrote no summary after {what}.");
        Check(match!.Groups[1].Value == "0", $"The layout watch counted unexplained_px={match.Groups[1].Value} after {what}.");
    }

    private sealed class PolishRig(ConversationView view, ConversationViewModel history, IDisposable[] owned) : IDisposable
    {
        public ConversationView View => view;
        public ConversationViewModel History => history;
        public ListView List => (ListView)view.FindName("MessageList");
        public ScrollViewer Viewer => ConversationView.FindScrollViewer(List) ?? throw new InvalidOperationException("Missing polish-probe scroller.");
        public MessageItemViewModel Row(string id) => history.Messages.Single(row => row.Message.Id == id);
        public MessageBubble? Bubble(MessageItemViewModel row) => View.BubbleFor(row);
        // Opens and waits for the conversation to be revealed at its end, as a reader first sees it.
        public async Task OpenAsync(ChatSummary chat)
        {
            await history.OpenAsync(chat);
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 4000)
            {
                await Task.Delay(25); view.UpdateLayout();
                if (!view.ProbeHistoryHidden && history.Messages.Count > 0 && Viewer.ScrollableHeight - Viewer.VerticalOffset < 1) break;
            }
            Check(!view.ProbeHistoryHidden && Viewer.ScrollableHeight - Viewer.VerticalOffset < 1, "The synthetic conversation did not settle at its end.");
            await Task.Delay(400); view.UpdateLayout();
        }
        public void Close(Grid root) { view.Close(); root.Children.Clear(); }
        public void Dispose() { foreach (var item in owned) item.Dispose(); }
    }

    private PolishRig CreatePolishRig(Grid root, PolishBackend backend, double width, ElementTheme theme, IMediaReader? mediaReader = null)
    {
        var tokens = new ColdTokens();
        var outbox = new Outbox(backend, []);
        var composer = new ComposerViewModel(backend, outbox, backend);
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        // A group conversation draws its senders' faces, and ChatAvatar asks the app for the avatar store and reader.
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton<IMediaReader>(mediaReader ?? new PhotoSendMedia()).AddSingleton<ITypingService>(backend)
            .AddSingleton(new MessageLink.App.Services.LocalAvatarStore(new PrivateState(new ColdMemoryState(), tokens)))
            .AddSingleton(new MessageLink.App.Services.ProviderAvatarReader(backend, new PhotoSendMedia(), tokens, new MessageLink.Storage.MediaDiskCache(
                System.IO.Path.Combine(AppContext.BaseDirectory, "synthetic-history-media.db"), new MessageLink.WindowsPlatform.WindowsStateProtector())))
            .BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        var chats = new ChatListViewModel(new InboxState(backend));
        // Window-active stays false: nothing here marks anything read, and no fake could.
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
            { Width = width, Height = 580, RequestedTheme = theme };
        root.Children.Clear(); root.Children.Add(view);
        return new(view, history, [chats, history, composer, outbox]);
    }

    // Generated conversations read in pages from their newest end. Counts every history read and every single-message
    // lookup; refuses every send, reaction and typing notice.
    private sealed class PolishBackend : IChatReader, IMessageSender, IMessageActions, IAttachmentBackend, ITypingService, IChatBackend
    {
        private readonly Dictionary<string, ChatSummary> chats = [];
        private readonly Dictionary<string, (ChatMessage[] Rows, int PageSize)> histories = [];
        public int Reads, Resolves;
        public ChatSummary Add(string id, string network, IEnumerable<ChatMessage> rows, int pageSize = int.MaxValue)
        {
            var messages = rows.ToArray();
            var chat = new ChatSummary(id, "synthetic", "Generated conversation " + chats.Count, network, "single", messages.LastOrDefault()?.Timestamp,
                0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown,
                [new("synthetic:person", "Generated person"), new("synthetic:me", "You", IsSelf: true)], 2);
            chats[id] = chat; histories[id] = (messages, pageSize);
            return chat;
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(chats.Values.ToArray(), false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chats[chatId]);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Reads++;
            var (rows, size) = histories[chatId];
            var end = olderThan is null ? rows.Length : int.Parse(olderThan, System.Globalization.CultureInfo.InvariantCulture);
            var start = Math.Max(0, end - Math.Min(size, rows.Length));
            // An Instagram-like history that claims more than it holds still answers with nothing rather than failing.
            var more = start > 0 || chatId.StartsWith("instagram:", StringComparison.Ordinal);
            return Task.FromResult(new Page<ChatMessage>(rows[start..end], more, more ? start.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, null));
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            Resolves++;
            return histories.TryGetValue(chatId, out var history) && history.Rows.FirstOrDefault(row => row.Id == messageId) is { } found
                ? Task.FromResult(found) : throw new BackendException(BackendFailure.NotReady, $"Synthetic row is not known.");
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, $"Synthetic read-only history"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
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
