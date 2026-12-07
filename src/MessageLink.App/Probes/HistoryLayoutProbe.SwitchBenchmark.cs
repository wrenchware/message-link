using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// How long switching conversations takes, the way the main window switches: merged conversations shaped like a real one,
// five members with Google Voice twice (its texts and its calls), with reactions, read receipts, replies, photo sets and
// link previews, one holding a few dozen rows and two whose thread copies hold 1,000 messages per text member (what a
// copy keeps after scrolling back), and single conversations of 50 rows, each copy current, each open's read answered
// after a server's round trip. Every switch is timed from the click to the reveal, with the renders, settling passes,
// render time (UiActivity's history_ms), the slowest render's steps and the interface stalls it caused. The numbers go in
// the report; the checks are only that every switch reveals at its newest message. Run with Run-Probes.ps1 -CpuShare to
// hold the app to part of one core, which stands in for a slower PC.
internal sealed partial class HistoryLayoutProbe
{
    private const int SwitchRounds = 4, SwitchReadDelayMs = 150;

    private async Task ExtraCaseSwitchBenchmarkAsync()
    {
        var root = ProbeRoot;
        var backend = new SwitchBackend();
        var tokens = new ColdTokens();
        var outbox = new Outbox(backend);
        using var composer = new ComposerViewModel(backend, outbox, backend);
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton<IMediaReader>(new SwitchMedia(await SwitchPhotoAsync())).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        var merges = new MergedConversations(new PrivateState(new ColdMemoryState(), tokens));
        await backend.MergeAsync(merges);
        using var history = new ConversationViewModel(backend, new ConversationCache(), merges: merges, copies: backend.Copies) { LinkPreviewsEnabled = true };
        // The slowest render of each switch, as its "history render" line names its steps (renders under 50 ms write none).
        (long Ms, string Line)? slowest = null;
        void Timed(object? sender, string line)
        {
            if (!line.StartsWith("history render ms=", StringComparison.Ordinal)) return;
            var ms = long.Parse(line.AsSpan("history render ms=".Length, line.IndexOf(' ', "history render ms=".Length) - "history render ms=".Length));
            if (slowest is not { } worst || ms > worst.Ms) slowest = (ms, line);
        }
        history.Timed += Timed;
        using var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens);
        root.Children.Clear(); root.Children.Add(view);
        var renders = 0;
        void Rendered(object? sender, bool keep) => renders++;
        history.HistoryChanged += Rendered;
        // The interface thread's own stalls, as MainWindow.Responsiveness counts them: a 25 ms timer late by 60 ms or more.
        var stallTimer = view.DispatcherQueue.CreateTimer();
        stallTimer.Interval = TimeSpan.FromMilliseconds(25); stallTimer.IsRepeating = true;
        long lastTick = Stopwatch.GetTimestamp(), worstGap = 0, stalledMs = 0; var stalls = 0;
        stallTimer.Tick += (_, _) =>
        {
            var now = Stopwatch.GetTimestamp();
            var gap = (long)Stopwatch.GetElapsedTime(lastTick, now).TotalMilliseconds;
            lastTick = now;
            if (gap < 60) return;
            stalls++; stalledMs += gap - 25; worstGap = Math.Max(worstGap, gap);
        };
        var results = new List<(bool Merged, long RevealMs, int Renders, int Settles, long HistoryMs, int Stalls, long StalledMs, long WorstStall, int Drawn, long CpuMs, long WallMs, (long Ms, string Line)? Slowest)>();
        try
        {
            await Task.Delay(200);
            var order = new[] { backend.Merged[0], backend.Singles[0], backend.Merged[1], backend.Singles[1], backend.Merged[2], backend.Singles[2] };
            for (var round = 0; round < SwitchRounds; round++)
                foreach (var chat in order)
                {
                    renders = 0; view.ProbeSettles = 0; stalls = 0; stalledMs = 0; worstGap = 0; slowest = null;
                    UiActivity.Take();
                    var revealedBefore = view.ProbeRevealedAt;
                    lastTick = Stopwatch.GetTimestamp(); stallTimer.Start();
                    var started = Stopwatch.GetTimestamp();
                    var cpu = Environment.CpuUsage.TotalTime;
                    // As MainWindow.OpenSelectedAsync switches.
                    Microsoft.UI.Xaml.Media.ImageSource? picture = null;
                    var open = history.OpenAsync(chat, async () =>
                    {
                        picture = await view.PictureConversationAsync();
                        return true;
                    }, () => view.BeginConversationSwitch(picture));
                    var clock = Stopwatch.StartNew();
                    while ((view.ProbeRevealedAt == revealedBefore || view.ProbeHistoryHidden) && clock.ElapsedMilliseconds < 5000) await Task.Delay(5);
                    var revealMs = view.ProbeRevealedAt == revealedBefore ? -1 : (long)Stopwatch.GetElapsedTime(started, view.ProbeRevealedAt).TotalMilliseconds;
                    await open;
                    // What the open goes on to do after its reveal (the read's render, its settling) belongs to it too.
                    var quiet = renders;
                    for (var waited = 0; waited < 40; waited++)
                    {
                        await Task.Delay(50);
                        if (waited >= 8 && renders == quiet && !history.IsBusy) break;
                        quiet = renders;
                    }
                    stallTimer.Stop();
                    var viewer = ConversationView.FindScrollViewer(view.FindName("MessageList") as ListView ?? throw new InvalidOperationException("No history list."));
                    var newest = backend.Newest(chat.Id);
                    Check(revealMs >= 0, $"Switch to {chat.Title} was never revealed.");
                    Check(history.Messages.LastOrDefault()?.Message.Id == newest.Id && viewer is not null && viewer.ScrollableHeight - viewer.VerticalOffset < 1,
                        $"Switch to {chat.Title} did not settle at its newest message (rows {history.Messages.Count}, gap {viewer?.ScrollableHeight - viewer?.VerticalOffset:0.#}).");
                    results.Add((MergedConversations.IsMerged(chat.Id), revealMs, renders, view.ProbeSettles, UiActivity.Take().HistoryMs, stalls, stalledMs, worstGap, history.Messages.Count,
                        (long)(Environment.CpuUsage.TotalTime - cpu).TotalMilliseconds, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, slowest));
                }
            var share = Environment.GetEnvironmentVariable("MESSAGELINK_PROBE_CPU_SHARE");
            report.AppendLine($"SWITCH {results.Count} switches, read delay {SwitchReadDelayMs} ms, CPU {(string.IsNullOrEmpty(share) ? "uncapped" : share + "% of one core")}, " +
                $"animations {(Views.Motion.Enabled ? "on" : "off")}, view {view.ActualWidth:0}x{view.ActualHeight:0}");
            foreach (var merged in new[] { true, false })
            {
                var kind = results.Where(result => result.Merged == merged).ToArray();
                report.AppendLine($"SWITCH {(merged ? "merged (5 members, Voice twice)" : "single (50 held)")}: {kind.Length} opens, " +
                    $"reveal_ms median {Median(kind.Select(r => r.RevealMs))} worst {kind.Max(r => r.RevealMs)}, " +
                    $"renders median {Median(kind.Select(r => (long)r.Renders))} worst {kind.Max(r => r.Renders)}, " +
                    $"settles median {Median(kind.Select(r => (long)r.Settles))}, " +
                    $"history_ms median {Median(kind.Select(r => r.HistoryMs))} worst {kind.Max(r => r.HistoryMs)}, " +
                    $"stalls {kind.Sum(r => r.Stalls)} ({kind.Sum(r => r.StalledMs)} ms, worst {kind.Max(r => r.WorstStall)} ms), " +
                    $"cpu_ms median {Median(kind.Select(r => r.CpuMs))} of {Median(kind.Select(r => r.WallMs))} ms, drawn {kind.Max(r => r.Drawn)} rows");
                report.AppendLine($"SWITCH {(merged ? "merged" : "single")} slowest render: " +
                    (kind.Select(r => r.Slowest).OfType<(long Ms, string Line)>().OrderByDescending(r => r.Ms).FirstOrDefault().Line ?? "none over 50 ms"));
            }
            report.AppendLine("SWITCH each: " + string.Join(" ", results.Select(r => $"{(r.Merged ? "m" : "s")}{r.RevealMs}/{r.Renders}/{r.HistoryMs}")));
            report.AppendLine($"PASS {results.Count} conversation switches (merged of five members and single 50, current copies, reads after {SwitchReadDelayMs} ms) each revealed at the newest message");
        }
        finally
        {
            stallTimer.Stop();
            history.HistoryChanged -= Rendered;
            history.Timed -= Timed;
            view.Close(); root.Children.Clear();
        }
        static long Median(IEnumerable<long> values)
        {
            var sorted = values.Order().ToArray();
            return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
        }
    }

    // The photo every synthetic photo set shows; anything else is refused.
    private sealed class SwitchMedia(byte[] photo) : IMediaReader
    {
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false) =>
            attachment.Id?.StartsWith(SwitchBackend.PhotoPrefix, StringComparison.Ordinal) == true ? Task.FromResult(photo)
                : throw new InvalidOperationException("The switch benchmark draws only its own photos.");
    }

    private static async Task<byte[]> SwitchPhotoAsync()
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        var pixels = new byte[160 * 120 * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 90; pixels[i + 1] = 140; pixels[i + 2] = 60; pixels[i + 3] = 255; }
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, 160, 120, 96, 96, pixels);
        await encoder.FlushAsync(); stream.Seek(0);
        using var input = new DataReader(stream.GetInputStreamAt(0));
        await input.LoadAsync((uint)stream.Size);
        var png = new byte[stream.Size]; input.ReadBytes(png);
        return png;
    }

    // Three merges of a Google Messages, a Messenger, a Google Voice texts, a Google Voice calls and an Instagram
    // conversation, and three single Messenger conversations, all generated. Their thread copies are held current; a read
    // answers after SwitchReadDelayMs with the newest page the copies already hold, so it changes nothing. Link previews
    // are asked for and never come.
    private sealed class SwitchBackend : IChatReader, IMessageSender, IMessageActions, IAttachmentBackend, ITypingService, IChatBackend, ILinkPreviewLoader
    {
        public const string PhotoPrefix = "synthetic-switch-photo-";
        private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        private static readonly string[] Lines =
        [
            "Sounds good.", "On my way, ten minutes out.", "Did you see the game last night? That ending was something else.",
            "Can you pick up bread on the way home?", "Ha", "I'll call you after work, probably around six if the meeting ends on time.",
            "Sure", "The package came today, thanks again for sending it so quickly.", "Let me check and get back to you.",
            "We should plan the trip soon. Flights go up in a couple of weeks and I'd rather not pay double for the same seats.",
        ];
        public HeldCopies Copies { get; } = new();
        public List<ChatSummary> Merged { get; } = [];
        public List<ChatSummary> Singles { get; } = [];
        private readonly List<(string Title, ChatSummary[] Members)> pending = [];
        private readonly Dictionary<string, ChatSummary> chats = new(StringComparer.Ordinal);
        private MergedConversations? merges;

        public SwitchBackend()
        {
            // A holds about what the laptop's slow merge held (88 rows); B and C what scrolling back keeps.
            foreach (var (letter, texts) in new[] { ("A", 20), ("B", 1000), ("C", 1000) })
            {
                var members = new[] { ("Google Messages", "gm", false), ("Messenger", "fb", false), ("Google Voice", "gv", false), ("Google Voice", "gvc", true),
                    ("Instagram", "ig", false) }.Select((service, index) =>
                {
                    var chat = Chat($"synthetic:switch-{service.Item2}-{letter}", "Synthetic person " + letter, service.Item1, service.Item3);
                    Copies.Hold(chat.Id, Messages(chat, service.Item3 ? Math.Max(8, texts / 10) : texts, index, 5), moreOlder: true, full: true);
                    return chat;
                }).ToArray();
                pending.Add(("Synthetic merged " + letter, members));
                // Voice lists each call as a conversation of its own, and a merge takes in every one with its Voice member's
                // person: the laptop's slowest merge had 227 members. Each is drawn from its call line, older than the texts.
                if (letter == "A")
                {
                    var voice = members.Single(member => member.Network == "Google Voice" && !member.IsCallHistory);
                    known.AddRange(Enumerable.Range(0, VoiceCallRecords).Select(k =>
                    {
                        var id = $"synthetic:switch-gvcall-{letter}-{k:D3}";
                        var at = Now.AddDays(-30).AddHours(-k);
                        return Chat(id, voice.Title, "Google Voice", calls: true) with
                        {
                            Participants = voice.Participants,
                            Preview = new ChatMessage(id + "-call", id, voice.Participants[0].Id, voice.Title, at, "0000", null, "system", false, false,
                                false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()), CallKind: k % 2 == 0 ? "missed" : "incoming"),
                        };
                    }));
                }
            }
            // The other conversations the PC knows, from two accounts per service, which a merge's labels count accounts among.
            var services = new[] { "Google Messages", "Messenger", "Google Voice", "Instagram" };
            known.AddRange(Enumerable.Range(0, KnownConversations).Select(k =>
                Chat($"synthetic:switch-known-{k:D4}", $"Synthetic known {k}", services[k % services.Length]) with { AccountId = k % 8 < 4 ? "synthetic" : "synthetic-2" }));
            foreach (var number in new[] { 1, 2, 3 })
            {
                var chat = Chat($"synthetic:switch-single-{number}", "Synthetic single " + number, "Messenger");
                Copies.Hold(chat.Id, Messages(chat, 50, 0, 1), moreOlder: true, full: false);
                Singles.Add(chat);
            }
        }

        private const int VoiceCallRecords = 220, KnownConversations = 3000;
        private readonly List<ChatSummary> known = [];

        public async Task MergeAsync(MergedConversations merged)
        {
            merges = merged;
            foreach (var (title, members) in pending) Merged.Add(merged.Summary(await merged.MergeAsync(title, members)));
            merged.Observe(known);
        }

        public ChatMessage Newest(string chatId) => MergedConversations.IsMerged(chatId)
            ? merges!.Members(chatId).Select(member => Copies.Copy(member.Id)?.Messages[^1]).OfType<ChatMessage>().MaxBy(message => message.Timestamp)!
            : Copies.Copy(chatId)!.Messages[^1];

        private ChatSummary Chat(string id, string title, string network, bool calls = false)
        {
            // Google's services carry the person's number, as they do.
            var phone = network is "Google Messages" or "Google Voice" ? "+15555550123" : null;
            var chat = new ChatSummary(id, "synthetic", title, network, "single", Now, 0, false, false, false, false, null, null, [], null, null,
                ChatCapabilities.Unknown, [new("synthetic-other-" + id, title, IsSelf: false, Phone: phone), new("synthetic-self", "You", IsSelf: true)], 2,
                IsCallHistory: calls);
            chats[id] = chat;
            return chat;
        }

        // count messages, every spread'th minute from offset, so a merge's members interleave. Every fourth carries a
        // reaction, every sixth replies to the one before, every eighth a link and every ninth a set of three photos; the
        // other side has read what was sent to it. A calls member holds call lines.
        private static ChatMessage[] Messages(ChatSummary chat, int count, int offset, int spread)
        {
            var other = "synthetic-other-" + chat.Id;
            var lastSent = Enumerable.Range(0, count).Last(i => Outgoing(i, offset));
            return [.. Enumerable.Range(0, count).Select(i =>
            {
                var id = $"{chat.Id}-{i:D4}";
                var outgoing = Outgoing(i, offset);
                var at = Now.AddMinutes((i - count) * spread + offset);
                if (chat.IsCallHistory)
                    return new ChatMessage(id, chat.Id, outgoing ? "synthetic-self" : other, outgoing ? null : chat.Title, at, i.ToString("D4"),
                        null, "system", outgoing, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()),
                        CallKind: i % 3 == 0 ? "missed" : i % 3 == 1 ? "incoming" : "voicemail");
                var text = i % 8 == 2 ? $"Have a look at https://example.com/synthetic/{i} when you can." : Lines[(i * 3 + offset) % Lines.Length];
                IReadOnlyList<MessageAttachment> photos = i % 9 == 4
                    ? [.. Enumerable.Range(0, 3).Select(k => new MessageAttachment($"photo{k}.jpg", "image", "image/jpeg", 40_000, false, false, false,
                        $"{PhotoPrefix}{id}-{k}", Width: 1600, Height: 1200))]
                    : [];
                IReadOnlyList<MessageReaction> reactions = i % 4 == 1 ? [new("❤️", outgoing ? other : "synthetic-self")] : [];
                var delivery = outgoing
                    ? new MessageDelivery("delivered", 1, true, at.AddMinutes(1), new Dictionary<string, bool?> { [other] = true }, i == lastSent ? [other] : null)
                    : new MessageDelivery(null, null, null, null, new Dictionary<string, bool?>());
                return new ChatMessage(id, chat.Id, outgoing ? "synthetic-self" : other, outgoing ? null : chat.Title, at, i.ToString("D4"),
                    photos.Count > 0 ? null : text, "text", outgoing, false, false, null, i % 6 == 5 ? $"{chat.Id}-{i - 1:D4}" : null, photos, reactions, delivery);
            })];
        }
        private static bool Outgoing(int i, int offset) => (i * 7 + offset) % 3 == 0;

        public Task LoadLinkPreviewsAsync(string chatId, IReadOnlyList<string> messageIds, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([.. Singles, .. pending.SelectMany(merge => merge.Members)], false, null, null));
        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            await Task.Delay(SwitchReadDelayMs, cancellationToken);
            return MergedConversations.IsMerged(chatId) ? merges!.Summary(chatId) : chats[chatId];
        }
        // The newest page as the copies hold it: the read brings nothing new.
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(SwitchReadDelayMs, cancellationToken);
            var ids = MergedConversations.IsMerged(chatId) ? merges!.Members(chatId).Select(member => member.Id) : [chatId];
            var rows = ids.SelectMany(id => Copies.Copy(id)?.Messages.TakeLast(50) ?? []).OrderBy(m => m.Timestamp).ToArray();
            return new Page<ChatMessage>(rows, true, null, null);
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, $"Synthetic read-only history"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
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

    // Thread copies held in memory, current, read from no server.
    private sealed class HeldCopies : IThreadCopies
    {
        private readonly Dictionary<string, ThreadCopyView> held = new(StringComparer.Ordinal);
        public void Hold(string chatId, ChatMessage[] messages, bool moreOlder, bool full) => held[chatId] = new(messages, moreOlder, full, true, "probe.1");
        public ThreadCopyView? Copy(string chatId) => held.GetValueOrDefault(chatId);
        public Task<ThreadCopyView?> RecallAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Copy(chatId));
        public Task<IReadOnlyList<ChatMessage>?> KeptAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Copy(chatId)?.Messages);
        public Task<ThreadCopyView?> OlderAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Copy(chatId));
        // No server to read ahead from.
        public Task<ReadAhead> ReadAheadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(ReadAhead.NotSupported);
        public void Forget(string chatId) => held.Remove(chatId);
#pragma warning disable CS0067 // Nothing changes a copy here once it is held.
        public event Action<string>? Changed;
#pragma warning restore CS0067
        public Task FlushAsync() => Task.CompletedTask;
    }
}
