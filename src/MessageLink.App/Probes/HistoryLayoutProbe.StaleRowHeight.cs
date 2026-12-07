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
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// A row that keeps the height it was measured at while it held a photo. In a Messenger group a short message under a
// photo can draw 341 px of empty space until the pointer crosses it (Ctrl+Shift+L). These scenes put short text
// rows into the containers photo rows were drawn in, switching between conversations the way the main window does, and
// take a photo away from a drawn row; then every drawn row's slack (MessageBubble.LayoutSlack) is read. Nothing here
// calls UpdateLayout between a change and its reading: the app does not either, and a forced pass could hide the fault.
internal sealed partial class HistoryLayoutProbe
{
    private sealed record StaleRun(List<(string Scene, double Slack, int Index, int Rows)> Readings, int Caught, double LargestCaught,
        int StillStale, double Lowest, List<double> ResolveMs);

    // How long a row the list left too tall takes to be put right by the list itself, polled every 10 ms for up to a second.
    private static async Task TimeResolutionAsync(MessageBubble bubble, List<double> times)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 1000 && bubble.IsLoaded && bubble.IsBoundRow() && Math.Abs(bubble.LayoutSlack()) > 1.5) await Task.Delay(10);
        // A row recycled meanwhile draws no message any more; it is not the list putting one right.
        if (bubble.IsLoaded && bubble.IsBoundRow()) times.Add(clock.ElapsedMilliseconds);
    }

    // Once with the row check off, to see what the list does by itself, and once as it ships. A row the check would have
    // corrected is "caught"; one still too tall at the scene's reading, 900 ms later, is the fault itself.
    private async Task ExtraCaseStaleRowHeightAsync()
    {
        var alone = await RunStaleScenesAsync(checkEnabled: false);
        var shipped = await RunStaleScenesAsync(checkEnabled: true);
        foreach (var (label, run) in new[] { ("check off", alone), ("check on", shipped) })
        {
            report.AppendLine($"  stale rows, {label}: {run.Caught} caught right after a layout pass (largest {run.LargestCaught:0} px), " +
                $"{run.StillStale} still wrong 900 ms later; lowest slack read {run.Lowest:0.#} px");
            if (run.ResolveMs.Count > 0)
                report.AppendLine($"  stale rows, {label}: put right by the list itself: {run.ResolveMs.Count(ms => ms <= 120)} within 120 ms, {run.ResolveMs.Count(ms => ms > 120 && ms < 1000)} within a second, {run.ResolveMs.Count(ms => ms >= 1000)} not within a second; slowest {run.ResolveMs.DefaultIfEmpty(0).Max():0} ms");
            foreach (var (scene, slack, index, rows) in run.Readings.Where(reading => Math.Abs(reading.Slack) > 2))
                report.AppendLine($"    {label}: after '{scene}' row {index} of {rows} drawn is {slack:+0;-0} px off its parts");
        }
        Check(shipped.StillStale == 0 && shipped.Readings.All(reading => Math.Abs(reading.Slack) <= 2),
            $"with the row check on, {shipped.StillStale} rows were still taller or shorter than their parts 900 ms after a change.");
        report.AppendLine($"PASS rows re-measure after their content changes: with the check on, none of {shipped.Readings.Count} readings " +
            $"(photo and text conversations switched twice, a row losing its photo, a photo moving and back, three arrivals) left a row taller or shorter than its parts");
    }

    private async Task<StaleRun> RunStaleScenesAsync(bool checkEnabled)
    {
        var root = ProbeRoot;
        var backend = new StaleRowBackend();
        var tokens = new ColdTokens();
        var outbox = new Outbox(backend);
        using var composer = new ComposerViewModel(backend, outbox, backend);
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton<IMediaReader>(await StaleMedia.CreateAsync()).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        using var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        using var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens) { Width = 580, Height = 540 };
        var caught = new List<MessageBubble>();
        var largest = 0.0;
        var caughtTotal = 0;
        var resolveMs = new List<double>();
        void Caught(MessageBubble bubble, double slack)
        {
            caught.Add(bubble); caughtTotal++; largest = Math.Max(largest, Math.Abs(slack));
            if (!checkEnabled) _ = TimeResolutionAsync(bubble, resolveMs);
        }
        var remeasured = new List<MessageBubble>();
        void Remeasured(MessageBubble bubble, double slack) => remeasured.Add(bubble);
        MessageBubble.ProbeCheckDisabled = !checkEnabled;
        MessageBubble.ProbeCaught += Caught;
        MessageBubble.ProbeRemeasured += Remeasured;
        root.Children.Clear(); root.Children.Add(view);
        try
        {
            await Task.Delay(120);
            var list = (ListView)view.FindName("MessageList");
            var readings = new List<(string Scene, double Slack, int Index, int Rows)>();
            var lowest = 0.0;
            var stillStale = 0;
            var frames = 0;
            void Framed(object? sender, object args) => frames++;
            async Task Read(string scene)
            {
                // Long enough for every reveal, settle and image decode to finish, with nothing forcing a pass.
                frames = 0;
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Framed;
                await Task.Delay(900);
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Framed;
                var (slack, index, rows, least) = Slack(list);
                lowest = Math.Min(lowest, least);
                readings.Add((scene, slack, index, rows));
                var still = caught.Distinct().Where(bubble => bubble.IsLoaded && bubble.IsBoundRow() && Math.Abs(bubble.LayoutSlack()) > 2).ToArray();
                stillStale += still.Length;
                if (still.Length > 0 || Math.Abs(slack) > 2)
                    report.AppendLine($"    {(checkEnabled ? "check on" : "check off")}: '{scene}' {frames} frames in 900 ms, {still.Length} caught rows still wrong " +
                        $"({string.Join(",", still.Select(bubble => $"{bubble.LayoutSlack():+0;-0}"))}), {remeasured.Count(row => still.Contains(row))} of them re-measured");
                foreach (var bubble in still) report.AppendLine("    parts " + bubble.ProbeSlackParts);
                caught.Clear(); remeasured.Clear();
            }
            foreach (var round in new[] { 1, 2 })
            {
                await OpenStaleAsync(view, history, backend.Photos); await Read($"photos {round}");
                await OpenStaleAsync(view, history, backend.Texts); await Read($"texts after photos {round}");
            }
            await OpenStaleAsync(view, history, backend.Photos); await Read("photos 3");
            var photoRow = history.Messages.Single(row => row.Message.Id == StaleRowBackend.CombinedRow.ToString());
            var photoBubble = (list.ContainerFromItem(photoRow) as ListViewItem)?.ContentTemplateRoot as MessageBubble
                ?? throw new InvalidOperationException("The synthetic captioned photo row was not realized.");
            photoBubble.ProbeShowToolbar(true);
            await Task.Delay(40);
            Check(photoBubble.ProbeToolbarTop > 100, "The toolbar-reuse fixture did not position actions beside a tall photograph.");
            photoBubble.ProbeShowToolbar(false);
            backend.DropPhoto(StaleRowBackend.CombinedRow);
            await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, backend.Photos.Id, [StaleRowBackend.CombinedRow.ToString()])], false, default);
            await Read("a drawn row loses its photo");
            Check(photoBubble.ActualHeight < 150, "A hidden toolbar retained a photo's height after its row became short text.");
            report.AppendLine($"PASS hidden photo actions reserve no stale height after the row becomes short text, without another hover (row check {(checkEnabled ? "on" : "off")})");
            // A changed message is read again and re-sorted: here a photo moves below the short message after it and back,
            // so the render moves rows while they are on screen, as a Messenger group's receipts and edits do.
            foreach (var (label, minutes) in new[] { ("a photo row moves below its reply", 2.5), ("the photo row moves back", 0.0) })
            {
                backend.Retime(StaleRowBackend.MovingPhoto, minutes);
                await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, backend.Photos.Id, [StaleRowBackend.MovingPhoto.ToString()])], false, default);
                await Read(label);
            }
            foreach (var arrival in new[] { 1, 2, 3 })
            {
                var id = backend.Append(arrival);
                await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, backend.Photos.Id, [id], IsNewMessage: true)], false, default);
                await Read($"live arrival {arrival}");
            }
            return new(readings, caughtTotal, largest, stillStale, lowest, resolveMs);
        }
        finally
        {
            MessageBubble.ProbeCaught -= Caught;
            MessageBubble.ProbeRemeasured -= Remeasured;
            MessageBubble.ProbeCheckDisabled = false;
            view.Close(); root.Children.Clear();
        }
    }

    private static async Task OpenStaleAsync(ConversationView view, ConversationViewModel history, ChatSummary chat)
    {
        // As MainWindow switches: a picture of the old history, the cover, then the open.
        view.BeginConversationSwitch(await view.PictureConversationAsync());
        await history.OpenAsync(chat);
    }

    // The slack furthest from 0 among realized rows (too tall or too short), which row, how many rows were read, and the lowest.
    private static (double Slack, int Index, int Rows, double Least) Slack(ListView list)
    {
        if (list.ItemsPanelRoot is not ItemsStackPanel panel) return (0, -1, 0, 0);
        double worst = 0, least = 0; var at = -1; var rows = 0;
        for (var index = Math.Max(0, panel.FirstCacheIndex); index <= panel.LastCacheIndex; index++)
        {
            if (list.ContainerFromIndex(index) is not ListViewItem { ContentTemplateRoot: MessageBubble bubble }) continue;
            rows++;
            var slack = bubble.LayoutSlack();
            least = Math.Min(least, slack);
            if (Math.Abs(slack) > Math.Abs(worst)) { worst = slack; at = index; }
        }
        return (worst, at, rows, least);
    }

    private sealed class StaleMedia(byte[] photo) : IMediaReader
    {
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false) =>
            attachment.Id is { } id && id.StartsWith("synthetic-stale-", StringComparison.Ordinal)
                ? Task.FromResult(photo) : throw new InvalidOperationException("Synthetic media reader refuses non-fixture media");
        public static async Task<StaleMedia> CreateAsync()
        {
            const uint width = 90, height = 120;
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            var pixels = new byte[width * height * 4];
            for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 70; pixels[i + 1] = 120; pixels[i + 2] = 160; pixels[i + 3] = 255; }
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, width, height, 96, 96, pixels);
            await encoder.FlushAsync(); stream.Seek(0);
            using var input = new DataReader(stream.GetInputStreamAt(0));
            await input.LoadAsync((uint)stream.Size);
            var png = new byte[stream.Size]; input.ReadBytes(png);
            return new(png);
        }
    }

    // Two generated Messenger groups: one where tall portrait photos are each followed by a short message from the same
    // person, and one of short text rows only.
    private sealed class StaleRowBackend : IChatReader, IMessageSender, IMessageActions, IAttachmentBackend, ITypingService, IChatBackend
    {
        public const int CombinedRow = 57;
        public ChatSummary Photos { get; } = Group("synthetic:stale-photos", "Synthetic photo group");
        public ChatSummary Texts { get; } = Group("synthetic:stale-texts", "Synthetic text group");
        private readonly Dictionary<string, ChatMessage[]> histories = [];

        public StaleRowBackend()
        {
            histories[Photos.Id] = Enumerable.Range(0, 60).Select(i =>
            {
                var sender = i % 3 == 0 ? i % 2 : (i - i % 3) % 2;
                var message = Message(Photos, i, sender, i % 3 == 2 ? "Short reply" : "A generated line of conversation.");
                // Every third row is a tall portrait photo with no words; the row after it is a short message from the same person.
                if (i % 3 == 1) message = message with { Text = null, Attachments = [Portrait(i)] };
                return message;
            }).ToArray();
            // One message holds words and a photo together, so a later change can take the photo away from a drawn row.
            var combined = histories[Photos.Id][CombinedRow];
            histories[Photos.Id][CombinedRow] = combined with { Text = "Words that came with a photo", Attachments = [Portrait(CombinedRow)] };
            histories[Texts.Id] = Enumerable.Range(0, 60).Select(i => Message(Texts, i, i % 3, "Short line")).ToArray();
        }

        public const int MovingPhoto = 58;
        public void DropPhoto(int index) => histories[Photos.Id][index] = histories[Photos.Id][index] with { Attachments = [] };
        // Moves a message in time by the given minutes from where it was generated; 0 puts it back.
        public void Retime(int index, double minutes) => histories[Photos.Id][index] = histories[Photos.Id][index] with
            { Timestamp = Photos.LastActivity!.Value.AddMinutes(index - 60 + minutes) };
        // A new message after the last: alternately a photo and a short text, as a group's arrivals come.
        public string Append(int number)
        {
            var i = 59 + number;
            var message = Message(Photos, i, number % 2, "Arrived short line");
            if (number % 2 == 1) message = message with { Text = null, Attachments = [Portrait(i)] };
            histories[Photos.Id] = [.. histories[Photos.Id], message];
            return message.Id;
        }

        private static ChatSummary Group(string id, string title) => new(id, "synthetic", title, "Messenger", "group",
            new DateTimeOffset(2026, 9, 25, 12, 0, 0, TimeSpan.Zero), 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [], 3);
        private static ChatMessage Message(ChatSummary chat, int i, int sender, string text) => new(i.ToString(), chat.Id,
            "synthetic-person-" + sender, "Synthetic participant " + sender, chat.LastActivity!.Value.AddMinutes(i - 60), i.ToString("D4"),
            text, "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        private static MessageAttachment Portrait(int i) => new("Synthetic photograph", "img", "image/png", null,
            false, false, false, "synthetic-stale-photo-" + i, "synthetic:stale-photo-" + i, 900, 1200);

        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([Photos, Texts], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chatId == Photos.Id ? Photos : Texts);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(histories[chatId].ToArray(), false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, $"Synthetic read-only history"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(histories[chatId].Single(message => message.Id == messageId));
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
