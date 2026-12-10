using System.Threading.Channels;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Messaging;

namespace MessageLink.App.Services.GoogleMessages;

// Bounded, deduplicated background cache warmer for live full-size Google Messages images. Runs one download at a time
// so foreground media slots stay open, binds each warm to the helper that reported the arrival (never reconnecting,
// reading through a replacement helper, or running media_relearn), never blocks Receive, and stops with the backend.
internal sealed partial class GoogleMediaBackend
{
    private const int LiveWarmCapacity = 32, LiveWarmDedupLimit = 256;
    private readonly Channel<(HelperConnection Helper, MessageAttachment Attachment)> liveWarmQueue =
        Channel.CreateBounded<(HelperConnection Helper, MessageAttachment Attachment)>(
            new BoundedChannelOptions(LiveWarmCapacity) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly object liveWarmGate = new();
    private readonly HashSet<string> liveWarmSeen = new(StringComparer.Ordinal);
    private readonly Queue<string> liveWarmOrder = new();
    private int liveWarmStarted;

    internal TimeSpan LiveWarmTimeout { get; set; } = TimeSpan.FromSeconds(15);

    private void EnqueueLiveWarm(HelperConnection reporter, MessageAttachment attachment)
    {
        if (backend.LiveWarmToken.IsCancellationRequested || string.IsNullOrEmpty(attachment.Id)) return;
        lock (liveWarmGate)
        {
            if (!liveWarmSeen.Add(attachment.Id)) return;
            liveWarmOrder.Enqueue(attachment.Id);
            while (liveWarmOrder.Count > LiveWarmDedupLimit) liveWarmSeen.Remove(liveWarmOrder.Dequeue());
        }
        liveWarmQueue.Writer.TryWrite((reporter, attachment));
        if (Interlocked.CompareExchange(ref liveWarmStarted, 1, 0) == 0)
            _ = Task.Run(() => RunLiveWarmAsync(backend.LiveWarmToken));
    }

    private async Task RunLiveWarmAsync(CancellationToken stop)
    {
        try
        {
            await foreach (var (reporter, attachment) in liveWarmQueue.Reader.ReadAllAsync(stop))
            {
                if (!backend.IsCurrentReady(reporter)) continue;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
                attempt.CancelAfter(LiveWarmTimeout);
                try { await WarmImageAsync(reporter, attachment, attempt.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception) { } // Best-effort cache warm; foreground reads keep their normal path.
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task WarmImageAsync(HelperConnection expected, MessageAttachment attachment, CancellationToken cancellationToken)
    {
        if (!backend.IsCurrentReady(expected) || !CanSave(attachment)) return;
        var at = await MessageLink.Presentation.Services.ProfileEpochs.ReadAsync(tokens, cancellationToken);
        if (at.Profile is not { } profile) return;
        var id = attachment.Id!;
        var key = profile + "\n" + id;
        lock (imageLock) if (images.TryGetValue(key, out var hit) && hit.Length > 0) return;
        if (await disk.ReadAsync(profile, id, cancellationToken, renewFor: TimeSpan.FromDays(30)) is { Length: > 0 }) return;
        await downloadSlots.WaitAsync(cancellationToken);
        try
        {
            if (!backend.IsCurrentReady(expected)) return;
            lock (imageLock) if (images.TryGetValue(key, out var cached) && cached.Length > 0) return;
            using var data = new MemoryStream();
            var native = attachment with
            {
                Id = backend.Slot.Ids.Native(id),
                SourceUrl = backend.Slot.Ids.NativeMediaValue(attachment.SourceUrl),
            };
            await DownloadAsync(native, data, (parameters, t) => backend.WarmMediaCallAsync(expected, parameters, t),
                static _ => Task.FromResult(false), cancellationToken, thumbnail: false);
            var bytes = data.ToArray();
            if (!backend.IsCurrentReady(expected) || !await at.StillAsync(cancellationToken)) return;
            RememberImage(key, bytes);
            await SaveCacheAsync(profile, id, bytes, TimeSpan.FromDays(30), cancellationToken);
        }
        finally { downloadSlots.Release(); }
    }
}
