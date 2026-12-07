using System.Diagnostics;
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
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

internal sealed partial class HistoryLayoutProbe
{
    private async Task CheckStartupRecoveryAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var persistent in new[] { false, true })
        {
            ProbeStep($"merged startup recovery persistent={persistent}");
            var tokens = new ColdTokens();
            var state = new PrivateState(new ColdMemoryState(), tokens);
            var source = new StartupRecoveryReader();
            var merges = new MergedConversations(state);
            var id = await merges.MergeAsync("Generated linked conversation", source.Chats);
            var summary = merges.Summary(id);
            var reader = new MergedChatReader(source, merges);
            var cache = new ConversationCache();
            // Each linked conversation's copy held from before, as a server's client holds it after a restart.
            var held = new HeldRecoveryCopies(() => source.Messages);

            // Reuse the account-free permission/action facade. This fixture never calls
            // a send method, starts typing, downloads media or makes its view active.
            var operations = new PhotoSendBackend();
            using var outbox = new Outbox(operations, []);
            using var composer = new ComposerViewModel(operations, outbox, operations) { IsLive = true };
            var actions = new MessageActionsViewModel(operations, tokens, composer);
            var transfers = new AttachmentTransfers(operations, tokens, outbox, operations);
            var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
                .AddSingleton<IMediaReader>(new StartupRecoveryMedia()).AddSingleton<ITypingService>(operations).BuildServiceProvider();
            syntheticProviders.Add(provider); SetSyntheticServices(provider);
            using var history = new ConversationViewModel(reader, cache, _ => TimeSpan.FromMilliseconds(120), merges, copies: held)
                { ProgressDelay = TimeSpan.FromMilliseconds(150), StartupQuiet = TimeSpan.Zero, CachedRecoveryGrace = TimeSpan.FromMilliseconds(persistent ? 750 : 5000),
                    LinkPreviewsEnabled = false };
            using var chats = new ChatListViewModel(new InboxState(reader));
            var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(operations), chats, tokens)
                { Width = 620, Height = 560, RequestedTheme = ElementTheme.Dark,
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 25, 25, 25)) };
            root.Children.Clear(); root.Children.Add(view);
            await Task.Delay(60); root.UpdateLayout();
            var notice = (InfoBar)view.FindName("ComposerNotice");
            var list = (ListView)view.FindName("MessageList");
            var area = (FrameworkElement)view.FindName("ComposerArea");
            var compose = (FrameworkElement)view.FindName("ComposeSurface");
            var pill = (Border)view.FindName("RecoveryIndicator");
            var openedNotices = 0;
            var noticeToken = notice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) =>
            { if (notice.IsOpen) openedNotices++; });
            try
            {
                view.BeginConversationSwitch();
                var opening = history.OpenAsync(summary);
                await WaitRecoveryAsync(() => history.Messages.Count == source.Messages.Length && !view.ProbeHistoryHidden);
                // ProbeHistoryHidden ends when ShowConversation starts its intentional
                // 340ms entrance slide. The provider remains blocked while that finishes;
                // the baseline measures subsequent recovery UI, not the entrance motion.
                await Task.Delay(400);
                root.UpdateLayout();
                var baseline = new[] { RecoveryBounds(list, view), RecoveryBounds(area, view), RecoveryBounds(compose, view) };
                var initialHeader = RecoveryBounds((FrameworkElement)view.FindName("ConversationHeader"), view);
                var initialRoute = history.SendChatId;
                Check(baseline[0].Height > 200 && baseline[2].Height >= 32 && !notice.IsOpen,
                    "Saved linked history did not establish a usable quiet composer.");
                source.ReleaseInitial(); await opening;
                Check(history.IsMerged && history.IsWaitingForInitialRecovery && !history.ShowRecoveryLoading,
                    "Partial linked history skipped its delayed recovery state.");
                AssertQuietBounds();
                await WaitRecoveryAsync(() => history.ShowRecoveryLoading);
                await Task.Delay(180); root.UpdateLayout();
                Check(pill.Opacity > .9, "The delayed native recovery pill did not become visible.");
                AssertQuietBounds();

                if (!persistent)
                {
                    // A second partial page must not replace one warning with another.
                    await history.ApplyEventsAsync(operations, [], true, default);
                    await Task.Delay(40); root.UpdateLayout(); AssertQuietBounds();
                    await SaveRecoveryAsync(view, "startup-recovery-updating.png");
                    source.Ready = true;
                    await history.ApplyEventsAsync(operations, [], true, default);
                    await WaitRecoveryAsync(() => !history.IsWaitingForInitialRecovery && !history.ShowRecoveryLoading);
                    await Task.Delay(180); root.UpdateLayout(); AssertQuietBounds();
                    Check(pill.Opacity < .1 && openedNotices == 0 && history.Messages.Count == source.Messages.Length,
                        "Normal linked-account restoration flashed a warning or lost the saved history.");
                    await SaveRecoveryAsync(view, "startup-recovery-complete.png");
                    report.AppendLine("PASS actual merged startup keeps ComposerNotice closed through partial history, retry and recovery");
                    report.AppendLine("PASS actual merged startup keeps composer and message viewport bounds unchanged as its delayed updating pill appears and disappears");
                    ProbeStep("merged arrival before blocked details");
                    var reads = source.HistoryReads;
                    var arrival = source.Messages[^1] with { Id = "startup-arrival", ChatId = source.Chats[0].Id,
                        Timestamp = source.Messages[^1].Timestamp.AddMinutes(1), Text = "Generated arriving message." };
                    source.Messages = [.. source.Messages, arrival];
                    source.DetailHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var motions = new List<(UIElement Element, float Rise)>();
                    void Moved(UIElement element, float rise, double milliseconds) => motions.Add((element, rise));
                    Motion.ProbeGlide += Moved;
                    var applying = history.ApplyEventsAsync(source,
                        [new(RealtimeKind.ChatChanged, arrival.ChatId), new(RealtimeKind.MessageChanged, arrival.ChatId, [arrival.Id], true)], false, default);
                    try
                    {
                        await Task.Delay(450); root.UpdateLayout();
                        var row = history.Messages.SingleOrDefault(row => row.Message.Id == arrival.Id);
                        var viewer = ConversationView.FindScrollViewer(list);
                        Check(!applying.IsCompleted && row is not null && list.ContainerFromItem(row) is ListViewItem { ActualHeight: > 0 } &&
                            !view.ProbeHistoryHidden && Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(list).Opacity > .99,
                            "A merged arrival waited for blocked details before realizing its visible bubble.");
                        // At most one read: the arriving member's own copy asking what changed. No other linked history is read.
                        Check(source.HistoryReads <= reads + 1 && viewer is not null && viewer.ScrollableHeight - viewer.VerticalOffset < 1,
                            "A merged arrival re-read linked history or lost its bottom anchor.");
                        if (Motion.Enabled)
                            Check(motions.Any(motion => motion.Element is MessageBubble && motion.Rise == 24) &&
                                motions.Any(motion => ReferenceEquals(motion.Element, list.ItemsPanelRoot) && motion.Rise > 1),
                                "A native-anchored merged arrival popped into place without its bubble rise and list glide.");
                        AssertBounds(baseline);
                        await SaveRecoveryAsync(view, "merged-arrival-before-details.png");
                        report.AppendLine("PASS a native merged arrival realizes and glides to its bubble while details remain blocked, with no linked-history reads or viewport resize");
                    }
                    finally { Motion.ProbeGlide -= Moved; source.DetailHold.TrySetResult(); }
                    await applying;
                    source.DetailHold = null;
                }
                else
                {
                    source.Failed = true;
                    await history.ApplyEventsAsync(operations, [], true, default);
                    root.UpdateLayout(); AssertQuietBounds();
                    await WaitRecoveryAsync(() => notice.IsOpen && !history.StatusIsAdvisory, 6000);
                    var failure = history.Status;
                    Check(!history.IsWaitingForInitialRecovery && !history.ShowRecoveryLoading &&
                        failure.Contains("refresh", StringComparison.OrdinalIgnoreCase),
                        "Persistent linked-history failure did not finish with an actionable notice.");
                    await Task.Delay(40); root.UpdateLayout();
                    var terminal = new[] { RecoveryBounds(list, view), RecoveryBounds(area, view), RecoveryBounds(compose, view) };
                    await history.ApplyEventsAsync(operations, [], true, default);
                    await Task.Delay(180); root.UpdateLayout();
                    Check(notice.IsOpen && !history.StatusIsAdvisory && !history.ShowRecoveryLoading && history.Status == failure,
                        "Another partial history read cleared or restarted a terminal recovery failure.");
                    AssertBounds(terminal);
                    await SaveRecoveryAsync(view, "startup-recovery-failed.png");
                    source.Ready = true;
                    await history.ApplyEventsAsync(operations, [], true, default);
                    await WaitRecoveryAsync(() => !notice.IsOpen && !history.IsWaitingForInitialRecovery);
                    await Task.Delay(180); root.UpdateLayout(); AssertBounds(baseline);
                    Check(history.StatusIsAdvisory && history.Messages.Count == source.Messages.Length,
                        "Actual recovery did not retire its terminal warning and restore the quiet composer.");
                    report.AppendLine("PASS native merged recovery exposes persistent failure, retains it across another partial read and clears it only after genuine recovery");
                }
                Check(!view.IsWindowActive && operations.Submissions == 0,
                    "Synthetic startup recovery activated a read surface or submitted a message.");

                void AssertQuietBounds()
                {
                    Check(!notice.IsOpen && openedNotices == 0, "A normal partial startup page opened the composer warning.");
                    AssertBounds(baseline);
                }
                void AssertBounds(Rect[] expected)
                {
                    root.UpdateLayout();
                    var actual = new[] { RecoveryBounds(list, view), RecoveryBounds(area, view), RecoveryBounds(compose, view) };
                    var names = new[] { "MessageList", "ComposerArea", "ComposeSurface" };
                    var coordinates = string.Join("; ", actual.Select((bounds, index) =>
                        $"{names[index]} expected={RecoveryCoordinates(expected[index])} actual={RecoveryCoordinates(bounds)}"));
                    Check(actual.Zip(expected).All(pair => Math.Abs(pair.First.X - pair.Second.X) < 1 &&
                        Math.Abs(pair.First.Y - pair.Second.Y) < 1 && Math.Abs(pair.First.Width - pair.Second.Width) < 1 &&
                        Math.Abs(pair.First.Height - pair.Second.Height) < 1),
                        "Startup recovery progress resized or moved the composer/history viewport. " + coordinates +
                        $"; header initial={RecoveryCoordinates(initialHeader)} current={RecoveryCoordinates(RecoveryBounds((FrameworkElement)view.FindName("ConversationHeader"), view))}" +
                        $"; routeChanged={initialRoute != history.SendChatId} members={history.HasMembers} composerReady={composer.IsReady}" +
                        $" waiting={history.IsWaitingForInitialRecovery} pill={history.ShowRecoveryLoading} notice={notice.IsOpen}");
                }
            }
            finally
            {
                notice.UnregisterPropertyChangedCallback(InfoBar.IsOpenProperty, noticeToken);
                view.Close(); root.Children.Clear(); await Task.Delay(40);
            }
        }
    }

    private static Rect RecoveryBounds(FrameworkElement element, FrameworkElement relative) =>
        element.TransformToVisual(relative).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    private static string RecoveryCoordinates(Rect bounds) => FormattableString.Invariant($"({bounds.X:F2},{bounds.Y:F2},{bounds.Width:F2},{bounds.Height:F2})");
    private static async Task WaitRecoveryAsync(Func<bool> condition, int timeout = 3000)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition() && elapsed.ElapsedMilliseconds < timeout) await Task.Delay(15);
        Check(condition(), "Synthetic linked startup recovery did not reach its expected state within the bounded test.");
    }
    private static async Task SaveRecoveryAsync(FrameworkElement sample, string name)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(sample);
        var pixels = await bitmap.GetPixelsAsync(); using var reader = DataReader.FromBuffer(pixels);
        var bytes = new byte[pixels.Length]; reader.ReadBytes(bytes);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
        await encoder.FlushAsync(); output.Seek(0);
        using var result = new DataReader(output.GetInputStreamAt(0)); await result.LoadAsync((uint)output.Size);
        var png = new byte[output.Size]; result.ReadBytes(png);
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, name), png);
    }

    private sealed class StartupRecoveryMedia : IMediaReader
    {
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false) =>
            throw new InvalidOperationException("The startup recovery fixture has no media to read.");
    }
    private sealed class StartupRecoveryReader : IChatReader, IMessageSender
    {
        private readonly TaskCompletionSource<bool> initial = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Ready, Failed;
        public ChatSummary[] Chats { get; }
        public ChatMessage[] Messages { get; set; }
        public int HistoryReads;
        public TaskCompletionSource? DetailHold;
        public StartupRecoveryReader()
        {
            var at = new DateTimeOffset(2026, 9, 23, 12, 0, 0, TimeSpan.Zero);
            Chats = [Chat("synthetic:startup-google", "Google Messages", at), Chat("synthetic:startup-messenger", "Messenger", at.AddMinutes(1))];
            Messages = Enumerable.Range(0, 40).Select(index => new ChatMessage("startup-" + index, Chats[index % 2].Id,
                "synthetic:person", "Generated participant", at.AddMinutes(index), index.ToString("D2"),
                "Generated saved linked conversation row.", "text", false, false, false, null, null, [], [],
                new(null, null, null, null, new Dictionary<string, bool?>()))).ToArray();
        }
        public void ReleaseInitial() => initial.TrySetResult(true);
        private static ChatSummary Chat(string id, string network, DateTimeOffset at) => new(id, "account:" + id, "Generated participant", network,
            "single", at, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown,
            [new("synthetic:person", "Generated participant", IsSelf: false)], 2);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            if (DetailHold is not null) await DetailHold.Task.WaitAsync(cancellationToken);
            return Chats.Single(chat => chat.Id == chatId);
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SendPermission(false, $"Synthetic read-only fixture."));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The synthetic arrival fixture cannot send.");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Messages.Single(message => message.ChatId == chatId && message.Id == messageId));
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            HistoryReads++;
            if (chatId == Chats[1].Id)
            {
                await initial.Task.WaitAsync(cancellationToken);
                if (!Ready) throw new BackendException(Failed ? BackendFailure.Unavailable : BackendFailure.NotReady,
                    Failed ? Sentence.Of("Generated linked source could not load its history.") : Sentence.Of("Generated linked source is still restoring."));
            }
            return new(Messages.Where(message => message.ChatId == chatId).ToArray(), false, null, null);
        }
    }

    // The linked conversations' thread copies as a client holds them from an earlier run: stale, whole, nothing older, and
    // following what the source has, as a copy follows the server's changes.
    private sealed class HeldRecoveryCopies(Func<IReadOnlyList<ChatMessage>> messages) : IThreadCopies
    {
        private ThreadCopyView? Of(string chatId) => messages().Where(message => message.ChatId == chatId).ToArray() is { Length: > 0 } rows
            ? new(rows, false, false, false, "probe.1") : null;
        public ThreadCopyView? Copy(string chatId) => Of(chatId);
        public Task<ThreadCopyView?> RecallAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Of(chatId));
        public Task<IReadOnlyList<ChatMessage>?> KeptAsync(string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Of(chatId)?.Messages);
        public Task<ThreadCopyView?> OlderAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Of(chatId));
        // No server to read ahead from.
        public Task<ReadAhead> ReadAheadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(ReadAhead.NotSupported);
        public void Forget(string chatId) { }
#pragma warning disable CS0067 // The probe draws again by its own events.
        public event Action<string>? Changed;
#pragma warning restore CS0067
        public Task FlushAsync() => Task.CompletedTask;
    }
}
