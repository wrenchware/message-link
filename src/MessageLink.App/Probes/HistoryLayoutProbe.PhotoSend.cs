using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace MessageLink.App;

internal sealed partial class HistoryLayoutProbe
{
    private async Task CheckPhotoSendAsync(Grid root, System.Text.StringBuilder report)
    {
        var pixels = await InstagramCardLayoutProbeChecks.MakeImageAsync(96, 160);
        var backend = new PhotoSendBackend();
        var tokens = new ColdTokens();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var media = new PhotoSendMedia();
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton<IMediaReader>(media).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        using var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        using var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
            { Width = 620, Height = 580 };
        // It deliberately never becomes window-active: no read marker service exists.
        root.Children.Clear(); root.Children.Add(view);
        try
        {
            await history.OpenAsync(backend.Chat);
            await transfers.SelectAsync(backend.Chat.Id); transfers.SetLive(true);
            await Task.Delay(600); root.UpdateLayout();
            // The photos sit inside the composer, starting where its text does.
            var composeSurface = (FrameworkElement)view.FindName("ComposeSurface");
            var composeBox = (TextBox)view.FindName("ComposeBox");
            var attached = (FrameworkElement)view.FindName("AttachmentPreview");
            var composerBefore = composeSurface.ActualHeight;
            await PasteGeneratedPhotoAsync(transfers, pixels);
            await Task.Delay(300); root.UpdateLayout();
            var thumbnailsAt = attached.TransformToVisual(composeSurface).TransformPoint(new Windows.Foundation.Point(0, 0));
            var textAt = composeBox.TransformToVisual(composeSurface).TransformPoint(new Windows.Foundation.Point(composeBox.Padding.Left, 0));
            Check(Math.Abs(thumbnailsAt.X - textAt.X) < 1 && thumbnailsAt.Y < textAt.Y,
                $"Attached photos did not line up with the composer text: photos at {thumbnailsAt.X:0.#},{thumbnailsAt.Y:0.#}, text at {textAt.X:0.#},{textAt.Y:0.#}.");
            Check(Math.Abs(composeSurface.ActualHeight - composerBefore - 70) < 1,
                $"The composer grew by {composeSurface.ActualHeight - composerBefore:0.#}, not by one 64-pixel thumbnail row and its 6 pixels of spacing.");
            report.AppendLine($"Composer with one photo: +{composeSurface.ActualHeight - composerBefore:0} px, photos at x {thumbnailsAt.X:0.#}, text at x {textAt.X:0.#}");
            await SaveRecoveryAsync(view, "composer-photo-one.png");
            for (var i = 1; i < 6; i++) await PasteGeneratedPhotoAsync(transfers, pixels);
            Check(transfers.PhotoPreviews.Count == 6, "Synthetic photo batch did not stage all six generated images.");
            await Task.Delay(300); root.UpdateLayout();
            await SaveRecoveryAsync(view, "composer-photo-six.png");
            var previews = transfers.PhotoPreviews;
            backend.HoldPreflight = true;
            var sending = transfers.SendPhotoAsync("");
            await Task.Delay(60);
            Check(transfers.ShowPhotoPreview && ReferenceEquals(previews, transfers.PhotoPreviews) && !backend.SubmissionStarted,
                "Photo preflight rebuilt or prematurely removed the staged previews.");
            backend.ReleasePreflight();
            await WaitPhotoSendAsync(() => backend.SubmissionStarted && history.Messages.LastOrDefault()?.Message.Attachments.Count == 6);
            Check(!transfers.ShowPhotoPreview && transfers.HasPhotoDrafts && outbox.ForChat(backend.Chat.Id).Count == 1,
                "Optimistic history insertion did not take over the composer previews while preserving draft bytes.");
            await Task.Delay(500); root.UpdateLayout();
            var list = (ListView)view.FindName("MessageList");
            var pending = history.Messages.Last();
            var pendingContainer = (FrameworkElement)list.ContainerFromItem(pending);
            var collage = ColdChildren<PhotoCollage>(pendingContainer).Single();
            var tiles = ColdChildren<AttachmentImage>(collage).ToArray();
            await WaitPhotoSendAsync(() => tiles.All(ColdDecoded));
            var decoded = tiles.Select(tile => ColdChildren<Image>(tile).Single().Source).ToArray();
            var height = collage.ActualHeight;
            var viewport = list.ActualHeight;
            report.AppendLine("PASS actual six-photo send hands composer previews to one decoded optimistic collage in the submission turn and preserves unchanged preflight previews");

            backend.Available = 1;
            backend.AcceptReceipt(); await sending;
            await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, backend.Chat.Id, [backend.Ids[0]])], false, default);
            await outbox.ReconcileAsync(backend.Chat.Id);
            await Task.Delay(260); root.UpdateLayout();
            CheckPhotoSetStable();
            Check(!transfers.HasPhotoDrafts && Math.Abs(list.ActualHeight - viewport) < 1,
                "Accepting the photo receipt resized the composer a second time.");
            backend.Available = 3;
            await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, backend.Chat.Id, backend.Ids.Take(3).ToArray())], false, default);
            await outbox.ReconcileAsync(backend.Chat.Id);
            await Task.Delay(160); root.UpdateLayout(); CheckPhotoSetStable();
            Check(outbox.ForChat(backend.Chat.Id).Count == 1, "Partial provider confirmation retired the six-photo pending batch.");
            report.AppendLine("PASS native six-photo send retains its decoded collage and composer height through one-photo and three-photo provider confirmation");

            backend.Available = 6;
            await outbox.ReconcileAsync(backend.Chat.Id);
            await Task.Delay(260); root.UpdateLayout(); CheckPhotoSetStable();
            Check(outbox.ForChat(backend.Chat.Id).Count == 0 && pending.PhotoGroupMessages.Count == 6 &&
                tiles.All(tile => tile.Attachment.Id?.StartsWith("synthetic-confirmed-photo-", StringComparison.Ordinal) == true),
                "Full batch confirmation failed to transfer exact server identities into the retained collage.");
            Check(media.ServerReads == 0, "Confirming our own photo batch downloaded replacement thumbnails.");
            report.AppendLine("PASS native exact six-ID confirmation reuses the pending row, collage and decoded pixels while adopting all canonical photo identities");

            void CheckPhotoSetStable()
            {
                Check(ReferenceEquals(history.Messages.Last(), pending), "Photo confirmation replaced the optimistic row object.");
                Check(ColdChildren<PhotoCollage>(pendingContainer).SingleOrDefault() == collage && Math.Abs(collage.ActualHeight - height) < 1,
                    "Photo confirmation replaced or resized the six-photo collage.");
                Check(tiles.Select(tile => ColdChildren<Image>(tile).Single().Source).Zip(decoded).All(pair => ReferenceEquals(pair.First, pair.Second)),
                    "Photo confirmation replaced already-decoded local previews.");
            }
        }
        finally { view.Close(); root.Children.Clear(); }

        await CheckSingleMessagePhotoHandoffAsync(root, pixels, report, count: 1);
        await CheckSingleMessagePhotoHandoffAsync(root, pixels, report, count: 2);
        await CheckOneByOneSetAsync(root, pixels, report);

        foreach (var uncertain in new[] { false, true })
        {
            var failure = new PhotoSendBackend();
            using var failedOutbox = new Outbox(failure, []);
            var failedTransfer = new AttachmentTransfers(failure, tokens, failedOutbox, failure);
            await failedTransfer.SelectAsync(failure.Chat.Id); failedTransfer.SetLive(true);
            await PasteGeneratedPhotoAsync(failedTransfer, pixels);
            var sending = failedTransfer.SendPhotoAsync("");
            await WaitPhotoSendAsync(() => failure.SubmissionStarted);
            Check(!failedTransfer.ShowPhotoPreview && failedTransfer.HasPhotoDrafts, "Submitted photo did not keep recoverable bytes privately.");
            failure.FailReceipt(uncertain); await sending;
            // Either way the photo leaves the draft; a refused one stays on its own row with Retry.
            Check(!failedTransfer.ShowPhotoPreview && !failedTransfer.HasPhotoDrafts && failure.Submissions == 1 &&
                failedOutbox.ForChat(failure.Chat.Id).Single() is { } failedRow && failedOutbox.CanRetry(failedRow.LocalId) == !uncertain,
                "A failed photo send went back to the draft, lost its row or its Retry, or retried the mutation.");
            report.AppendLine(uncertain ? "PASS uncertain synthetic photo send keeps its outbox warning without restoring a retryable draft or resending" :
                "PASS definitely rejected synthetic photo send stays on its row with Retry, out of the draft, without resending");
        }

        await CheckCaptionedSendsAsync(root, pixels, report);
        await CheckStagedPhotoOrderAsync(root, report);
    }

    private async Task CheckSingleMessagePhotoHandoffAsync(Grid root, byte[] pixels, System.Text.StringBuilder report, int count)
    {
        var backend = new PhotoSendBackend { AlbumCount = count };
        var tokens = new ColdTokens();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var media = new PhotoSendMedia(pixels);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton<IMediaReader>(media).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        using var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        using var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
            { Width = 620, Height = 580 };
        root.Children.Add(view);
        try
        {
            await history.OpenAsync(backend.Chat);
            await transfers.SelectAsync(backend.Chat.Id); transfers.SetLive(true);
            await Task.Delay(450);
            for (var i = 0; i < count; i++) await PasteGeneratedPhotoAsync(transfers, pixels);
            var sending = transfers.SendPhotoAsync("");
            await WaitPhotoSendAsync(() => backend.SubmissionStarted);
            await Task.Delay(450); root.UpdateLayout();
            var list = (ListView)view.FindName("MessageList");
            var pending = history.Messages.Last();
            var container = (FrameworkElement)list.ContainerFromItem(pending);
            var before = ColdChildren<AttachmentImage>(container).ToArray();
            await WaitPhotoSendAsync(() => before.Length == count && before.All(ColdDecoded));
            var decoded = before.Select(tile => ColdChildren<Image>(tile).Single().Source).ToArray();
            var height = before[0].ActualHeight;
            backend.Available = count;
            backend.AcceptReceipt(); await sending;
            await WaitPhotoSendAsync(() => outbox.ForChat(backend.Chat.Id).Count == 0);
            await Task.Delay(180); root.UpdateLayout();
            var after = ColdChildren<AttachmentImage>(container).ToArray();
            Check(ReferenceEquals(history.Messages.Last(), pending), "Single-message photo confirmation replaced its exact pending row.");
            if (count == 1)
            {
                Check(after.SequenceEqual(before) && ReferenceEquals(ColdChildren<Image>(after[0]).Single().Source, decoded[0]) &&
                    Math.Abs(after[0].ActualHeight - height) < 1 && media.ServerReads == 0 &&
                    after[0].Attachment.Id == "synthetic-confirmed-photo-0",
                    "Exact single-photo confirmation replaced local pixels, dimensions or canonical metadata.");
                report.AppendLine("PASS native single-photo confirmation retains the decoded optimistic tile and adopts its exact server identity");
            }
            else
            {
                await WaitPhotoSendAsync(() => after.Length == count && after.All(ColdDecoded));
                Check(!after.Intersect(before).Any() && media.ServerReads == count &&
                    after.Select(tile => tile.Attachment.Id).SequenceEqual(new[] { "synthetic-confirmed-photo-1", "synthetic-confirmed-photo-0" }),
                    "An unordered single-message album retained local pixels under reordered canonical attachments.");
                report.AppendLine("PASS native single-message album with reordered server attachments rebuilds its previews instead of guessing photo identity");
            }
        }
        finally { view.Close(); root.Children.Clear(); }
    }

    // Google Messages sends photos one at a time, each confirmed by a transaction id its copy carries, and draws each as its
    // own message. Every photo and the words written with them are drawn when Send is pressed, and nothing on screen may
    // change as each photo goes, arrives and is confirmed, or as the words follow them.
    private async Task CheckOneByOneSetAsync(Grid root, byte[] pixels, System.Text.StringBuilder report)
    {
        const int count = 3;
        const string words = "Generated words";
        var backend = new PhotoSendBackend { OneByOne = true };
        var tokens = new ColdTokens();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var media = new PhotoSendMedia();
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton<IMediaReader>(media).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        using var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        using var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
            { Width = 620, Height = 580 };
        root.Children.Add(view);
        try
        {
            await history.OpenAsync(backend.Chat);
            await transfers.SelectAsync(backend.Chat.Id); transfers.SetLive(true);
            await Task.Delay(450);
            for (var i = 0; i < count; i++) await PasteGeneratedPhotoAsync(transfers, pixels);
            var before = history.Messages.Count;
            var left = 0; var returned = 0;
            var sending = transfers.SendPhotoAsync(words, () => left++, () => returned++);
            await WaitPhotoSendAsync(() => backend.Each.Count == 1 && history.Messages.Count == before + count + 1);
            var rows = history.Messages.Skip(before).ToArray();
            Check(!transfers.ShowPhotoPreview && outbox.ForChat(backend.Chat.Id).Count == count + 1 && backend.Submissions == 1 &&
                backend.TextSubmissions == 0 && left == 1 && rows.Take(count).All(row => row.Message.Attachments.Count == 1) && rows[^1].Message.Text == words,
                "Photos sent one at a time were not all drawn, with the words under them, before the first photo was answered.");
            await Task.Delay(450); root.UpdateLayout();
            var list = (ListView)view.FindName("MessageList");
            var containers = rows.Select(row => (FrameworkElement)list.ContainerFromItem(row)).ToArray();
            var tiles = containers.Take(count).Select(container => ColdChildren<AttachmentImage>(container).Single()).ToArray();
            await WaitPhotoSendAsync(() => tiles.All(ColdDecoded));
            var decoded = tiles.Select(tile => ColdChildren<Image>(tile).Single().Source).ToArray();
            var heights = containers.Select(container => container.ActualHeight).ToArray();
            Check(containers.All(container => !ColdChildren<PhotoCollage>(container).Any()), "Google photos were drawn as a collage.");
            report.AppendLine("PASS photos sent one at a time are drawn together, each in its own row, with the words under them, in the turn Send is pressed");
            for (var i = 0; i < count; i++)
            {
                // Each photo is answered, then its copy arrives under its own id carrying the transaction id — in that
                // order, as Google's do (250-450 ms after the answer).
                backend.Each[i].TrySetResult(new(backend.Chat.Id, PhotoSendBackend.Transaction(i)));
                var answered = i;
                await WaitPhotoSendAsync(() => outbox.Find(rows[answered].Message.Id) is null or { State: OutgoingState.Pending });
                backend.Available = i + 1;
                await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, backend.Chat.Id, [backend.Ids[i]])], false, default);
                await outbox.ReconcileAsync(backend.Chat.Id);
                await Task.Delay(160); root.UpdateLayout();
                Stable($"after photo {i + 1} of {count}");
                Check(i == count - 1 || backend.TextSubmissions == 0, "The words were sent before every photo had been accepted.");
            }
            Check(await sending && returned == 0, "The send did not report its words as handled.");
            await WaitPhotoSendAsync(() => outbox.ForChat(backend.Chat.Id).Count == 0);
            await Task.Delay(260); root.UpdateLayout();
            Stable("after everything was confirmed");
            Check(backend.TextSubmissions == 1 && backend.SentText == words && media.ServerReads == 0 &&
                history.Messages.Skip(before).Select(row => row.Message.Id).SequenceEqual(backend.Ids.Take(count).Append(PhotoSendBackend.TextId)),
                "The photos and the words did not settle in order under their own identities without downloading the photos.");
            report.AppendLine("PASS each photo keeps its row, picture and height as it is sent, arrives and is confirmed, and the words stay last, sent after them");

            void Stable(string when)
            {
                var shown = history.Messages.Skip(before).ToArray();
                Check(shown.Length == rows.Length && shown.Zip(rows).All(pair => ReferenceEquals(pair.First, pair.Second)),
                    $"A row was added, replaced or moved {when}.");
                Check(rows.Select(row => list.ContainerFromItem(row)).Zip(containers).All(pair => ReferenceEquals(pair.First, pair.Second)) &&
                    containers.Zip(heights).All(pair => Math.Abs(pair.First.ActualHeight - pair.Second) < 1),
                    $"A row was rebuilt or changed height {when}: {string.Join(",", containers.Select(c => c.ActualHeight.ToString("0.#")))} from {string.Join(",", heights.Select(h => h.ToString("0.#")))}.");
                Check(containers.Take(count).Select(container => ColdChildren<AttachmentImage>(container).SingleOrDefault()).Zip(tiles).All(pair => ReferenceEquals(pair.First, pair.Second)) &&
                    tiles.Select(tile => ColdChildren<Image>(tile).Single().Source).Zip(decoded).All(pair => ReferenceEquals(pair.First, pair.Second)),
                    $"A photo's tile or decoded picture was replaced {when}.");
            }
        }
        finally { view.Close(); root.Children.Clear(); }
    }

    private static async Task PasteGeneratedPhotoAsync(AttachmentTransfers transfers, byte[] pixels)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0))) { writer.WriteBytes(pixels); await writer.StoreAsync(); }
        stream.Seek(0);
        var package = new DataPackage(); package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
        // A private DataPackage exercises the real paste preparation without touching the system clipboard.
        await transfers.PastePhotoAsync(package.GetView());
    }
    private static async Task WaitPhotoSendAsync(Func<bool> ready)
    {
        var began = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && began.ElapsedMilliseconds < 4000) await Task.Delay(20);
        Check(ready(), "Synthetic photo send did not reach the expected state.");
    }
    private sealed class PhotoSendMedia(byte[]? serverPixels = null) : IMediaReader
    {
        public int ServerReads;
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            if (DraftMediaStore.TryRead(attachment.SourceUrl, out var pixels)) return Task.FromResult(pixels);
            ServerReads++;
            return serverPixels is null ? throw new InvalidOperationException("A confirmed synthetic send must retain its local pixels.") : Task.FromResult(serverPixels);
        }
    }
    private sealed class PhotoSendBackend(bool stayInDay = false, int historyRows = 25, int historyDays = 0, int extraGapMinutes = 0) : IChatReader, IMessageSender, IAttachmentBackend, IAttachmentBatchBackend, IMessageActions, IChatBackend, ITypingService
    {
        private readonly TaskCompletionSource<bool> preflight = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<SendReceipt> receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
        private readonly ChatSummary chat = new("synthetic:photo-send", "synthetic", "Generated photo send", "Messenger", "single",
            DateTimeOffset.UtcNow, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1);
        // A Google conversation when sending Google's way, so its photos are drawn as Google draws them.
        public ChatSummary Chat => OneByOne ? chat with { Network = "Google Messages" } : chat;
        public string[] Ids { get; } = Enumerable.Range(0, 6).Select(i => "synthetic-photo-message-" + i).ToArray();
        public bool HoldPreflight, SubmissionStarted, CaptionSupported;
        // Sequential takes the one-by-one path (no photo-set operation), each photo given its own receipt at once. Handed
        // is every file given to the backend, in the order it was given, on either path.
        public bool Sequential;
        // OneByOne is Google's way: no photo-set operation, but every photo is drawn at once (DrawsPhotosAtOnce). Each photo's
        // answer waits in Each until the probe gives it, and names the photo by a transaction id its copy carries.
        public bool OneByOne;
        public readonly List<TaskCompletionSource<SendReceipt>> Each = [];
        public static string Transaction(int index) => "synthetic-transaction-" + index;
        public bool DrawsPhotosAtOnce(string chatId, IReadOnlyList<AttachmentFile> files) => OneByOne;
        public readonly List<AttachmentFile> Handed = [];
        public int Available, Submissions, AlbumCount, TextSubmissions;
        // What a captioned send carried and what a separate text said. The confirmed photo carries its caption as the
        // message's text, as Messenger and Google Voice return it.
        public string? SentCaption, SentText;
        public const string TextId = "synthetic-text-0";
        public void ReleasePreflight() => preflight.TrySetResult(true);
        public void AcceptReceipt() => receipt.TrySetResult(new(Chat.Id, Ids[0], AlbumCount > 0 ? null : Ids));
        public void AcceptBatch(int count) => receipt.TrySetResult(new(Chat.Id, Ids[0], Ids.Take(count).ToArray()));
        public void FailReceipt(bool uncertain) => receipt.TrySetException(new SendException(uncertain, $"Synthetic send outcome"));
        private ChatMessage Photo(int i) => new(Ids[i], Chat.Id, "synthetic:self", "Generated sender", now.AddSeconds(i * 3), "photo-" + i,
            SentCaption, "media", true, false, false, null, null, [new("Generated photo", "img", "image/png", null, false, false, false,
                "synthetic-confirmed-photo-" + i, "synthetic:confirmed-photo-" + i, 96, 160)], [],
            new("SUCCESS", null, null, null, new Dictionary<string, bool?>()), PendingId: OneByOne ? Transaction(i) : null);
        // Keep the recent-history scene within the send's day, even just after midnight. Older-history scenes retain
        // their date. Never put generated history in the future: it would reorder the outbox row while it resolves.
        private DateTimeOffset PriorAt(int i) => stayInDay && historyDays == 0 && now.AddMinutes(i - 26 - extraGapMinutes).LocalDateTime.Date != now.LocalDateTime.Date
            ? new DateTimeOffset(now.LocalDateTime.Date).AddTicks(i) : now.AddDays(historyDays).AddMinutes(i - 26 - extraGapMinutes);
        private DateTimeOffset SentAt => stayInDay && now.AddSeconds(30).LocalDateTime.Date != now.LocalDateTime.Date
            ? new DateTimeOffset(now.LocalDateTime.Date.AddDays(1)).AddTicks(-1) : now.AddSeconds(30);
        private ChatMessage Text(int i) => new("synthetic-prior-" + i, Chat.Id, "synthetic:person", "Generated participant", PriorAt(i),
            i.ToString("D2"), "Generated preceding history row.", "text", false, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>()));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([Chat], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(Enumerable.Range(0, historyRows).Select(Text).Concat(Enumerable.Range(0, Available).Select(Photo))
                .Concat(SentText is null ? Array.Empty<ChatMessage>() : new[] { Sent() }).ToArray(), false, null, null));
        private ChatMessage Sent() => new(TextId, Chat.Id, "synthetic:self", "Generated sender", SentAt, "text-0", SentText, "text", true,
            false, false, null, null, [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            if (chatId == Chat.Id && messageId == TextId && SentText is not null) return Task.FromResult(Sent());
            var index = OneByOne && messageId.StartsWith("synthetic-transaction-", StringComparison.Ordinal)
                ? int.Parse(messageId["synthetic-transaction-".Length..], System.Globalization.CultureInfo.InvariantCulture) : Array.IndexOf(Ids, messageId);
            if (chatId != Chat.Id || index < 0 || index >= Available) throw new BackendException(BackendFailure.NotReady, $"Synthetic photo is still arriving.");
            return Task.FromResult(AlbumCount > 0 ? Photo(0) with { Attachments = Enumerable.Range(0, AlbumCount).Reverse().Select(i => Photo(i).Attachments[0]).ToArray() } : Photo(index));
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $"Synthetic send only"));
        public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => GetSendPermissionAsync(chatId, cancellationToken);
        public async Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default)
        { if (HoldPreflight) await preflight.Task.WaitAsync(cancellationToken); return new(true, $"Synthetic send only"); }
        public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => Task.FromResult(new AttachmentCaptionSupport(CaptionSupported, null));
        public bool CanSendBatch(string chatId, IReadOnlyList<AttachmentFile> files) => !Sequential && !OneByOne;
        public Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken cancellationToken = default)
        { SubmissionStarted = true; Submissions++; Handed.AddRange(files); return receipt.Task.WaitAsync(cancellationToken); }
        public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null)
        {
            SentCaption = caption;
            if (OneByOne)
            {
                SubmissionStarted = true; Submissions++; Handed.Add(file);
                var answer = new TaskCompletionSource<SendReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
                Each.Add(answer);
                return answer.Task.WaitAsync(cancellationToken);
            }
            if (!Sequential) return SendBatchAsync(chatId, [file], cancellationToken);
            SubmissionStarted = true; Submissions++; Handed.Add(file);
            return Task.FromResult(new SendReceipt(Chat.Id, "synthetic-sequential-" + Submissions));
        }
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { SentText = text; TextSubmissions++; return Task.FromResult(new SendReceipt(Chat.Id, TextId)); }
        public bool CanSave(MessageAttachment attachment) => false;
        public Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(new MessageActionOptions(false, [], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BackendInfo("Synthetic", "1", false));
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatAccount>>([]);
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
