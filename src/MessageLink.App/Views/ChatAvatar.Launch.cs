using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// What a launch asks of avatars beyond drawing the rows on screen: asking again once a service that was asked too early
// has connected, and decoding the first rows' kept pictures ahead so that scrolling down finds them ready.
public sealed partial class ChatAvatar
{
    // What one refresh's requests found: the service any of them could not ask because it had not connected yet.
    private sealed class RefreshPass
    {
        public string? WaitingFor { get; private set; }
        public BitmapImage? Took(Fetched fetched)
        {
            WaitingFor ??= fetched.WaitingFor;
            return fetched.Bitmap;
        }
    }

    private static readonly AvatarConnectWaits<ChatAvatar> Waiting = new();
    // After a connect, the list and the open conversation read again first; the pictures follow rather than race them.
    // Then one avatar at a time, a little apart: each is at most one request of its service, Instagram's a fetch from its
    // servers, so a whole list asking at the same moment is exactly what this keeps from happening.
    private static readonly TimeSpan RetryStart = TimeSpan.FromSeconds(1), RetryPace = TimeSpan.FromMilliseconds(120);

    // Waits for the service to connect, or asks again in a moment when it already has since this refresh began.
    private void WaitForConnect(string service, long asked)
    {
        if (!Waiting.Wait(this, service, asked, revision)) return;
        var expectedRevision = revision;
        _ = AgainAsync();
        async Task AgainAsync()
        {
            await Task.Delay(RetryStart);
            if (expectedRevision == revision && (!hasPhoto || incomplete)) QueueRefresh(retry: true);
        }
    }

    // Asked once per connect: 1 asked now, 2 asked when its row is next shown, 0 nothing to ask (shows another
    // conversation now, or has its picture).
    private int RetryAfterConnect(int token)
    {
        if (token != revision || hasPhoto && !incomplete) return 0;
        if (!IsLoaded) { retryOnShow = true; return 2; }
        QueueRefresh(retry: true);
        return 1;
    }

    private static async Task RetryWaitingAsync(string scope)
    {
        var due = Waiting.Connected(scope);
        if (due.Count == 0) return;
        var service = AvatarConnectRetry.ServiceOf(scope);
        await Task.Delay(RetryStart);
        int asked = 0, onShow = 0;
        foreach (var (avatar, token) in due)
        {
            switch (avatar.RetryAfterConnect(token))
            {
                case 1: asked++; await Task.Delay(RetryPace); break;
                case 2: onShow++; break;
            }
        }
        AppLog.Write($"avatar retried provider={AvatarConnectRetry.Diagnostic(service)} after=connected count={asked} " +
            $"on_show={onShow} settled={due.Count - asked - onShow} still_waiting={Waiting.Waiting(service)}");
    }

    // Rows scrolled into view after a launch drew initials and swapped to their photo a few frames later: their pictures
    // were on this PC but not decoded, and only a row on screen decoded its own. So once the launch's avatars show, the
    // kept pictures of the list's first rows are decoded ahead, one at a time behind everything else the interface thread
    // has to do, and a row scrolled to draws its picture in its first frame (TryDrawCached). Kept pictures only: nothing
    // here asks a service, and each picture's check against its service still waits for its row to show it (Shown).
    private const int WarmRows = 150;
    // Room left in the decoded cache, so decoding ahead never pushes out a picture already on screen.
    private const int WarmHeadroom = 64;
    private static bool warmScheduled, warmStarted;

    // When this launch's avatars are shown (AvatarGate.Opened), or, where nothing held them back, a moment after the first
    // row does: a launch into the tray shows its list later, when the window is first opened.
    private static void WarmUpSoon()
    {
        if (warmScheduled) return;
        warmScheduled = true;
        if (AvatarGate.IsClosed) { AvatarGate.Opened += WarmUp; return; }
        var queue = DispatcherQueue.GetForCurrentThread();
        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => queue?.TryEnqueue(DispatcherQueuePriority.Low, WarmUp), TaskScheduler.Default);
    }

    private static void WarmUp()
    {
        if (warmStarted) return;
        // Never while the launch's own avatars are held back: its reads would be counted among theirs and keep them blank.
        if (AvatarGate.IsClosed) { AvatarGate.Opened -= WarmUp; AvatarGate.Opened += WarmUp; return; }
        warmStarted = true;
        _ = WarmUpAsync();
    }

    private static async Task WarmUpAsync()
    {
        var queue = DispatcherQueue.GetForCurrentThread();
        if (queue is null || App.Ports.Main?.Chats.Chats is not { } list) return;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var rows = list.Take(WarmRows).Select(row => (Chat: row.AvatarChatId, Override: row.AvatarOverrideId, Source: row.Chat.AvatarUrl,
            row.Chat.Participants, row.IsGroup)).ToArray();
        int decoded = 0, faces = 0, held = 0, none = 0;
        // At the size a list row draws them (MainWindow.xaml's 42 px row avatar).
        const double rowWidth = 42;
        var pixels = Pixels(rowWidth, null);
        var stopped = "end";
        try
        {
            foreach (var entry in rows)
            {
                if (PhotoCache.Count >= PhotoCacheLimit - WarmHeadroom) { stopped = "full"; break; }
                await IdleAsync(queue);
                if (PhotoCache.ContainsKey(Sized(PhotoKey(entry.Chat, entry.Override, entry.Source), pixels))) { held++; continue; }
                if (await ReadKeptPhotoAsync(entry.Chat, entry.Override, entry.Source, pixels, CancellationToken.None, ahead: true) is not null) { decoded++; continue; }
                // A group with no picture of its own kept draws its members' faces, which are decoded ahead the same way.
                var any = false;
                var people = AvatarComposite.Members(entry.Participants, entry.IsGroup);
                var facePixels = FacePixels(people.Count, rowWidth, null);
                foreach (var person in people)
                {
                    if (string.IsNullOrEmpty(person.AvatarUrl) || PhotoCache.ContainsKey(Sized(PhotoKey(null, null, person.AvatarUrl), facePixels))) continue;
                    if (PhotoCache.Count >= PhotoCacheLimit - WarmHeadroom) break;
                    await IdleAsync(queue);
                    if (await ReadKeptPhotoAsync(null, null, person.AvatarUrl, facePixels, CancellationToken.None, MemberKey(person.Id), ahead: true) is not null) { faces++; any = true; }
                }
                if (!any) none++;
            }
        }
        catch (Exception failure) { stopped = failure.GetType().Name; }
        AppLog.Write($"avatar warmup rows={rows.Length} decoded={decoded} faces={faces} held={held} not_kept={none} " +
            $"cache={PhotoCache.Count} ms={clock.ElapsedMilliseconds} stopped={stopped}");
    }

    // Lets everything else the interface thread has queued go first: input, layout, the rows on screen.
    private static Task IdleAsync(DispatcherQueue queue)
    {
        var turn = new TaskCompletionSource();
        if (!queue.TryEnqueue(DispatcherQueuePriority.Low, () => turn.TrySetResult())) turn.TrySetResult();
        return turn.Task;
    }
}
