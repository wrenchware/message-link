using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// A closed conversation view is collected once its own services are let go, as a popped-out window's are. A
// DispatcherQueueTimer holds its Tick handler through a strong handle, so a layout watch's timer left attached keeps its
// view, the view's history and every message in it alive for good, running or not, and each full collection pauses the
// interface for longer as views pile up (3.6 s at 28 views). Also runs alone
// with MESSAGELINK_PROBE_FROM=leak.
internal sealed partial class HistoryLayoutProbe
{
    private sealed class TimerHolder
    {
        private readonly DispatcherQueueTimer timer;
        public TimerHolder(DispatcherQueue queue, bool detach)
        {
            timer = queue.CreateTimer();
            timer.Tick += Ticked;
            timer.Start(); timer.Stop();
            if (detach) timer.Tick -= Ticked;
        }
        private void Ticked(DispatcherQueueTimer sender, object args) { }
    }

    private async Task ExtraCaseViewCollectedAsync() => await CheckLeaksAsync(report);

    private async Task CheckLeaksAsync(System.Text.StringBuilder report)
    {
        // The mechanism itself, so a change in WinUI or CsWinRT that ends it shows here: kept with its Tick attached,
        // collected once it is removed.
        var queue = DispatcherQueue.GetForCurrentThread();
        var attached = new WeakReference<object>(new TimerHolder(queue, detach: false));
        var detached = new WeakReference<object>(new TimerHolder(queue, detach: true));
        await CollectAsync();
        report.AppendLine($"  a timer's owner with its Tick attached is {(attached.TryGetTarget(out _) ? "kept" : "collected")}, " +
            $"with it removed {(detached.TryGetTarget(out _) ? "kept" : "collected")}");

        var root = ProbeRoot;
        var kept = new List<string>();
        foreach (var stage in new[] { "made", "shown", "opened", "photo sent" })
        {
            var (view, history) = await MakeViewAsync(root, stage);
            SetSyntheticServices(new ServiceCollection().BuildServiceProvider());
            await CollectAsync();
            if (view.TryGetTarget(out _) || history.TryGetTarget(out _))
                kept.Add($"{stage} (view {(view.TryGetTarget(out _) ? "kept" : "collected")}, history {(history.TryGetTarget(out _) ? "kept" : "collected")})");
        }
        Check(kept.Count == 0, "A closed conversation view outlived its services: " + string.Join("; ", kept) + ".");
        report.AppendLine("PASS a closed conversation view and its history are collected once their services go: made, shown, opened, and after a photo send");
    }

    private static async Task CollectAsync()
    {
        for (var i = 0; i < 4; i++) { await Task.Delay(100); GC.Collect(); GC.WaitForPendingFinalizers(); }
    }

    // Built, closed and let go in its own frame, so nothing on this method's stack keeps it.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task<(WeakReference<object> View, WeakReference<object> History)> MakeViewAsync(Microsoft.UI.Xaml.Controls.Grid root, string stage)
    {
        var backend = new PhotoSendBackend();
        var tokens = new ColdTokens();
        var outbox = new Outbox(backend, []);
        var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton<IMediaReader>(new PhotoSendMedia()).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        SetSyntheticServices(provider);
        var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
            { Width = 620, Height = 580 };
        if (stage != "made")
        {
            root.Children.Add(view);
            await Task.Delay(300);
            if (stage != "shown") { await history.OpenAsync(backend.Chat); await Task.Delay(900); }
            if (stage == "photo sent")
            {
                await transfers.SelectAsync(backend.Chat.Id); transfers.SetLive(true);
                await PasteGeneratedPhotoAsync(transfers, await InstagramCardLayoutProbeChecks.MakeImageAsync(96, 160));
                var sending = transfers.SendPhotoAsync("");
                await WaitPhotoSendAsync(() => backend.SubmissionStarted);
                backend.Available = 1; backend.AcceptReceipt(); await sending;
                await Task.Delay(900);
            }
        }
        // As ConversationWindows does when a popped-out window closes.
        view.Close();
        root.Children.Clear();
        history.Dispose(); chats.Dispose(); composer.Dispose(); outbox.Dispose();
        await Task.Delay(300);
        return (new(view), new(history));
    }
}
