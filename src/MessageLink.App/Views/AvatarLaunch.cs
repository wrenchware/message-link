namespace MessageLink.App.Views;

// One line about the avatars of a launch: how many came from this PC and how many had to be asked of a service, and
// how long each kind took from being asked for to being read. Written once, ten seconds in. Counts and times only.
// not_ready: asks that found their service not connected yet. Neither fetched nor failed: each waits for its service to
// connect and asks again then (ChatAvatar.Launch), which "avatar retried" says.
internal static class AvatarLaunch
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);
    private static int kept, fetched, notReady;
    private static double keptTotal, keptWorst, fetchedTotal, fetchedWorst;
    private static bool scheduled, written;

    internal static void Note(bool kept, long began)
    {
        if (written || MessageLink.Presentation.Services.ProgressIndicator.SinceLaunch > Window) return;
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds;
        if (kept) { AvatarLaunch.kept++; keptTotal += ms; keptWorst = Math.Max(keptWorst, ms); }
        else { fetched++; fetchedTotal += ms; fetchedWorst = Math.Max(fetchedWorst, ms); }
        Schedule();
    }

    internal static void NotReady()
    {
        if (written || MessageLink.Presentation.Services.ProgressIndicator.SinceLaunch > Window) return;
        notReady++;
        Schedule();
    }

    private static void Schedule()
    {
        if (scheduled) return;
        scheduled = true;
        var remaining = Window - MessageLink.Presentation.Services.ProgressIndicator.SinceLaunch;
        _ = Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero).ContinueWith(_ =>
        {
            written = true;
            MessageLink.App.Services.AppLog.Write(
                $"avatar launch kept={AvatarLaunch.kept} kept_avg_ms={(AvatarLaunch.kept == 0 ? 0 : keptTotal / AvatarLaunch.kept):F0} kept_worst_ms={keptWorst:F0} " +
                $"fetched={fetched} fetched_avg_ms={(fetched == 0 ? 0 : fetchedTotal / fetched):F0} fetched_worst_ms={fetchedWorst:F0} not_ready={notReady}");
        }, TaskScheduler.Default);
    }
}
