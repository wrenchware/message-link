using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MessageLink.App;

// A Messenger GIF clip looping in an open conversation. A 2.56 s clip looped through a repeating playback list stalls the
// window's thread about 60 ms on every loop for as long as it is on screen (`ui stalled ms=60-69` at exact multiples of
// 2.56 s with every counter at zero, gone once the clip closes): Windows' video presenter lays the window out twice a loop, and in a conversation every pass runs the list's own
// layout work. This counts the message list's layout passes while a generated clip of that length plays at the end of a
// generated conversation.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseGifLoopAsync()
    {
        var root = ProbeRoot;
        var clip = await MakeClipAsync();
        var backend = new GifBackend(clip);
        var chat = backend.Add(40);
        var tokens = new ColdTokens();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers).AddSingleton<IAttachmentBackend>(backend)
            .AddSingleton<IMediaReader>(new GifStill(await StillAsync())).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        using var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        using var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens) { Width = 620, Height = 640 };
        root.Children.Clear(); root.Children.Add(view);
        var playersBefore = AnimatedAttachment.LivePlayers;
        try
        {
            await history.OpenAsync(chat);
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (AnimatedAttachment.LivePlayers <= playersBefore && started.ElapsedMilliseconds < 10000) await Task.Delay(100);
            Check(AnimatedAttachment.LivePlayers > playersBefore, "The generated GIF clip never started playing in the conversation.");
            // The first open lays the row out; what is measured is the loops after it.
            await Task.Delay(2000);
            var list = (ListView)view.FindName("MessageList");
            // The clip is drawn, not only played: its colours change every 320 ms, and none of them is the still's.
            var gif = FindDescendant<AnimatedAttachment>(list) ?? throw new InvalidOperationException("The GIF row has no player on screen.");
            async Task<Windows.UI.Color> MiddleAsync()
            {
                var capture = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await capture.RenderAsync(gif);
                Windows.Security.Cryptography.CryptographicBuffer.CopyToByteArray(await capture.GetPixelsAsync(), out var pixels);
                var at = ((capture.PixelHeight / 2) * capture.PixelWidth + capture.PixelWidth / 2) * 4;
                return Windows.UI.Color.FromArgb(pixels[at + 3], pixels[at + 2], pixels[at + 1], pixels[at]);
            }
            var first = await MiddleAsync();
            await Task.Delay(400);
            var second = await MiddleAsync();
            static bool Still(Windows.UI.Color colour) => Math.Abs(colour.R - 200) < 12 && Math.Abs(colour.G - 120) < 12 && Math.Abs(colour.B - 60) < 12;
            Check(!first.Equals(second) && !Still(first) && !Still(second) && first.A > 0 && second.A > 0,
                $"The GIF clip's frames are not drawn: the middle of the row read {first} and then {second}.");
            report.AppendLine($"PASS a GIF clip in a conversation draws its frames (the middle went {first} to {second} in 400 ms)");
            var layouts = 0;
            void Counted(object? sender, object args) => layouts++;
            var ticks = 0; var stalls = 0; long worst = 0;
            var timer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(25);
            var last = System.Diagnostics.Stopwatch.GetTimestamp();
            timer.Tick += (_, _) =>
            {
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(last, now).TotalMilliseconds;
                last = now; ticks++;
                if (elapsed >= 60) stalls++;
                if (elapsed > worst) worst = elapsed;
            };
            // Eight loops of the clip; MESSAGELINK_GIF_SCENE_LOOPS asks for more, to read the handles over longer.
            var seconds = 2.56 * (int.TryParse(Environment.GetEnvironmentVariable("MESSAGELINK_GIF_SCENE_LOOPS"), out var asked) && asked > 0 ? asked : 8);
            var process = System.Diagnostics.Process.GetCurrentProcess();
            var handlesBefore = process.HandleCount; var fullBefore = GC.CollectionCount(2);
            list.LayoutUpdated += Counted;
            timer.Start();
            try { await Task.Delay(TimeSpan.FromSeconds(seconds)); }
            finally { timer.Stop(); list.LayoutUpdated -= Counted; }
            var loops = seconds / 2.56;
            process.Refresh();
            var handles = process.HandleCount - handlesBefore; var full = GC.CollectionCount(2) - fullBefore;
            report.AppendLine($"  gif loop: {layouts} layout passes over {loops:0} loops, {stalls} ticks of 60 ms or more, worst {worst} ms of {ticks}, " +
                $"{full} full collections, handles {handles:+0;-0;0}");
            // A bitmap made for every frame collects the whole heap about seven times a second (173 in 25 s); one picture reused, 9.
            Check(full <= 30, $"A looping GIF clip made the runtime collect its whole heap {full} times in {seconds:0} s.");
            // Nothing else changes in the conversation meanwhile, so a pass a loop is the clip's doing. A few are allowed for
            // the timer and the caret; two a loop, as a repeating list makes, is not.
            Check(layouts <= loops / 2, $"A looping GIF clip laid the conversation out {layouts} times in {loops:0} loops.");
            report.AppendLine($"PASS a GIF clip looping in an open conversation lays it out {layouts} times in {loops:0} loops, not once or more a loop");

            // Hidden to the tray, the clip copies no frames (each costs this thread), and it goes on once the window is back.
            async Task<long> FramesOverAsync() { var from = AnimatedAttachment.ProbeFramesShown; await Task.Delay(1000); return AnimatedAttachment.ProbeFramesShown - from; }
            var probeWindow = window ?? throw new InvalidOperationException("The probe has no window to hide.");
            probeWindow.AppWindow.Hide();
            long hidden;
            try { await Task.Delay(600); hidden = await FramesOverAsync(); }
            finally { probeWindow.AppWindow.Show(false); }
            await Task.Delay(600);
            var shownAgain = await FramesOverAsync();
            Check(hidden == 0 && shownAgain > 5, $"A GIF clip copied {hidden} frames in a second with its window hidden, and {shownAgain} once it was shown again.");
            report.AppendLine($"PASS a GIF clip copies no frames while its window is hidden and {shownAgain} a second once it is shown again");
        }
        finally { view.Close(); root.Children.Clear(); }
        // The clip stops with its conversation: a player left running would keep handing frames to this thread for the scenes after.
        var closing = System.Diagnostics.Stopwatch.StartNew();
        while (AnimatedAttachment.LivePlayers > playersBefore && closing.ElapsedMilliseconds < 3000) await Task.Delay(50);
        Check(AnimatedAttachment.LivePlayers == playersBefore, $"{AnimatedAttachment.LivePlayers - playersBefore} GIF players kept playing after their conversation closed.");
        report.AppendLine("PASS a GIF clip stops when its conversation closes");
    }

    private static T? FindDescendant<T>(Microsoft.UI.Xaml.DependencyObject root) where T : Microsoft.UI.Xaml.DependencyObject
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T found || FindDescendant<T>(child) is { } deeper && (found = deeper) is not null) return found;
        }
        return null;
    }

    // Eight 320 ms colours: 2.56 s, the length of the clip that stalled.
    private static async Task<byte[]> MakeClipAsync()
    {
        var composition = new MediaComposition();
        foreach (var colour in new[] { Microsoft.UI.Colors.Red, Microsoft.UI.Colors.Orange, Microsoft.UI.Colors.Gold, Microsoft.UI.Colors.Green,
                     Microsoft.UI.Colors.Teal, Microsoft.UI.Colors.Blue, Microsoft.UI.Colors.Indigo, Microsoft.UI.Colors.Magenta })
            composition.Clips.Add(MediaClip.CreateFromColor(colour, TimeSpan.FromMilliseconds(320)));
        var folder = await StorageFolder.GetFolderFromPathAsync(System.IO.Path.GetTempPath());
        var file = await folder.CreateFileAsync("messages-gif-probe.mp4", CreationCollisionOption.ReplaceExisting);
        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Vga);
        // Silent, as a GIF clip is: an AAC track makes the player's clock wait on the audio output, so the clip
        // stays on its first frame (Playing at 0 ms) on a PC whose WinRT audio playback is stuck.
        profile.Audio = null;
        var result = await composition.RenderToFileAsync(file, MediaTrimmingPreference.Precise, profile);
        if (result != Windows.Media.Transcoding.TranscodeFailureReason.None) throw new InvalidOperationException("render " + result);
        var bytes = await System.IO.File.ReadAllBytesAsync(file.Path);
        try { await file.DeleteAsync(); } catch (Exception) { }
        return bytes;
    }

    private static async Task<byte[]> StillAsync()
    {
        const uint width = 64, height = 48;
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 60; pixels[i + 1] = 120; pixels[i + 2] = 200; pixels[i + 3] = 255; }
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, width, height, 96, 96, pixels);
        await encoder.FlushAsync();
        using var input = new DataReader(stream.GetInputStreamAt(0));
        await input.LoadAsync((uint)stream.Size);
        var png = new byte[stream.Size]; input.ReadBytes(png); return png;
    }

    private sealed class GifStill(byte[] png) : IMediaReader
    {
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false) =>
            attachment.Id == GifBackend.ClipId ? Task.FromResult(png) : throw new InvalidOperationException("Synthetic media reader refuses non-fixture media");
    }

    private sealed class GifBackend(byte[] clip) : IChatReader, IMessageSender, IMessageActions, IAttachmentBackend, ITypingService, IChatBackend
    {
        public const string ClipId = "synthetic-gif-clip";
        private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
        private readonly List<ChatMessage> rows = [];
        private ChatSummary? chat;
        public ChatSummary Add(int count)
        {
            const string id = "synthetic:gif-loop";
            chat = new ChatSummary(id, "synthetic", "Generated GIF loop", "Messenger", "single", now, 0, false, false, false,
                false, null, null, [], null, null, ChatCapabilities.Unknown, [new("synthetic:gif-person", "Generated person")], 1);
            for (var i = 0; i < count; i++)
            {
                // The clip three rows from the end, so it is on screen with the conversation at its end.
                IReadOnlyList<MessageAttachment> attachments = i == count - 3
                    ? [new("clip.mp4", "video", "video/mp4", clip.Length, false, true, false, ClipId, null, 640, 480)] : [];
                rows.Add(new($"{id}:row-{i}", id, "synthetic:gif-person", "Generated person", now.AddMinutes(i - 60), i.ToString("D4"),
                    attachments.Count > 0 ? null : "Generated incoming row " + i, attachments.Count > 0 ? "video" : "text", false, false, false, null, null,
                    attachments, [], new(null, null, null, null, new Dictionary<string, bool?>())));
            }
            return chat;
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(chat is null ? [] : [chat], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chat!);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(rows.ToArray(), false, null, null));
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            rows.FirstOrDefault(message => message.Id == messageId) is { } found ? Task.FromResult(found)
                : throw new BackendException(BackendFailure.NotReady, $"Synthetic row is not known.");
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $"Synthetic GIF loop only"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(new MessageActionOptions(false, [], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => GetSendPermissionAsync(chatId, cancellationToken);
        public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => GetSendPermissionAsync(chatId, cancellationToken);
        public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => Task.FromResult(new AttachmentCaptionSupport(false, null));
        public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null) => throw new NotSupportedException();
        public bool CanSave(MessageAttachment attachment) => false;
        public async Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default)
        {
            if (attachment.Id != ClipId) throw new InvalidOperationException("Synthetic attachment backend refuses non-fixture media");
            await destination.WriteAsync(clip, cancellationToken);
        }
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BackendInfo("Synthetic", "1", false));
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatAccount>>([]);
    }
}
