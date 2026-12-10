using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The app's own waits, shortened for the offline checks where what a check asserts does not depend on their length. A
// coordinator's full resync waits a second after every connection in the app, and every sync check connects at least
// once; a busy conversation is offered its held events every half second, and the checks that watch one see more of
// those passes, not fewer, at this spacing.
internal static class Quick
{
    public static readonly TimeSpan Resync = TimeSpan.FromMilliseconds(50);
    public static readonly TimeSpan HistoryRetry = TimeSpan.FromMilliseconds(50);
    // The outbox's quick lookups after a receipt (2 s, 4 s, 6 s in the app): a send the fake never confirms sits
    // through all twelve seconds of them, once per send.
    public static readonly TimeSpan Lookup = TimeSpan.FromMilliseconds(10);
    // For code that takes a TimeProvider: its timers (and so its Task.Delay) run at a tenth of their length, while the
    // clock it reads is the real one, so an age compared against the time still reads true. Not ManualClock: time here
    // runs on its own, only faster for timers.
    public static readonly TimeProvider Timers = new ScaledTimers(0.1);

    // The feed a SyncViewModel runs, made as the client composition makes the window's (ComposedClient.Feed): its own lines go to log.
    public static FeedBatcher Feed(IRealtimeFeed feed, IMessageSender sender, InboxState chats, Outbox outbox, Action<string>? log = null) =>
        new(feed, chats, outbox, new AtOnceDispatcher(), sender as IProviderConnectionState, log ?? (_ => { }));

    private sealed class ScaledTimers(double factor) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, Scale(dueTime), Scale(period));
        private TimeSpan Scale(TimeSpan span) => span <= TimeSpan.Zero || span == Timeout.InfiniteTimeSpan ? span : span * factor;
    }
}
