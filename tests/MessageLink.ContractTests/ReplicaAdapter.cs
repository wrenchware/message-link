using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The replica as the shared rows see it (the store under PrivateState, and its ISharedRows seam), wrapping the real
// one, with the faults a check asks for by key. A local write that fails: the next write of the key throws, as a disk
// problem would, and nothing of it reaches the replica. A read that pauses: the next follow of the key reads the row
// and registers its follower in the replica as usual, then waits before the reader has its answer until the
// check lets it go, which is the moment a server row taken then reaches the follower while its load is still on its
// way. A catch-up that fails: the next server row the replica hands the key's follower throws before the follower sees
// it, as a row a newer build wrote would, so the replica abandons the follower. And what happens at once after an
// abandon: the check's step runs as soon as the follower has let its work go, before the replica cleans up after it,
// which is where a reload's write meets that cleanup. Everything else is the replica's.
internal sealed class ReplicaAdapter(ReplicatedStateStore inner) : IPrivateStateStore, IConditionalSharedRows
{
    private readonly object sync = new();
    // A write of the key to fail, once the task given (none: at once) has ended.
    private readonly Dictionary<string, (Task? Until, TaskCompletionSource Reached)> failing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<byte[]>> landed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Task Until, TaskCompletionSource Reached)> holding = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> failed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Pause> pausing = new(StringComparer.Ordinal);
    private readonly HashSet<string> failingCatchUps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<Task>> afterAbandon = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> failedCatchUps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> stepsRun = new(StringComparer.Ordinal);

    /// <summary>The next catch-up of <paramref name="key"/>'s follower fails with an <see cref="InvalidDataException"/>
    /// before the follower is given the row.</summary>
    public void FailNextCatchUp(string key) { lock (sync) failingCatchUps.Add(key); }

    /// <summary> The next abandon of <paramref name="key"/>'s follower runs <paramref name="step"/> once the follower
    /// has let its work go, before the replica cleans up after it (a reload at once, a change made then).
    /// </summary>
    public void AfterNextAbandon(string key, Func<Task> step) { lock (sync) afterAbandon[key] = step; }

    /// <summary>How many catch-ups of <paramref name="key"/>'s follower failed as asked.</summary>
    public int FailedCatchUps(string key) { lock (sync) return failedCatchUps.GetValueOrDefault(key); }

    /// <summary>How many steps asked for after an abandon of <paramref name="key"/>'s follower ran to their end before
    /// the replica cleaned up.</summary>
    public int StepsAfterAbandon(string key) { lock (sync) return stepsRun.GetValueOrDefault(key); }

    /// <summary> The next local write of <paramref name="key"/> (tagged or not, in place, an add, or conditional) fails
    /// with an <see cref="IOException"/>: at once, or (<paramref name="until"/>) once that task has ended, the write
    /// held on its way meanwhile. Returns what completes when that write has come.
    /// </summary>
    public Task FailNextWrite(string key, Task? until = null)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync) failing[key] = (until, reached);
        return reached.Task;
    }

    /// <summary>The next local write of <paramref name="key"/> waits until <paramref name="until"/> has ended, then
    /// goes on. Returns what completes when that write has come.</summary>
    public Task HoldNextWrite(string key, Task until)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync) holding[key] = (until, reached);
        return reached.Task;
    }

    /// <summary>The values of <paramref name="key"/> that reached the replica through a tagged write, in the order they
    /// did.</summary>
    public IReadOnlyList<byte[]> Landed(string key) { lock (sync) return [.. landed.GetValueOrDefault(key) ?? []]; }

    /// <summary>How many writes of <paramref name="key"/> failed as asked.</summary>
    public int FailedWrites(string key) { lock (sync) return failed.GetValueOrDefault(key); }

    /// <summary>The next follow of <paramref name="key"/> waits, once the replica has read the row and registered the
    /// follower, until <see cref="Pause.Release"/>.</summary>
    public Pause PauseNextFollow(string key)
    {
        var pause = new Pause();
        lock (sync)
            if (!pausing.TryAdd(key, pause)) throw new InvalidOperationException("The next follow of this key is already paused.");
        return pause;
    }

    public sealed class Pause
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the replica has read the row and the follower is registered: the reader is
        /// waiting.</summary>
        public Task Reached => reached.Task;

        public void Release() => released.TrySetResult();

        internal Task HoldAsync()
        {
            reached.TrySetResult();
            return released.Task;
        }

        // A read that failed reaches whatever waits for the pause, rather than leaving it to time out.
        internal void Failed(Exception error) => reached.TrySetException(error);
    }

    public async Task<FollowedRow> FollowAsync(string key, ISharedRowFollower follower, CancellationToken cancellationToken = default)
    {
        Pause? pause;
        lock (sync) pausing.Remove(key, out pause);
        FollowedRow value;
        try { value = await inner.FollowAsync(key, new FaultingFollower(this, key, follower), cancellationToken); }
        catch (Exception error)
        {
            pause?.Failed(error);
            throw;
        }
        if (pause is not null) await pause.HoldAsync();
        return value;
    }

    // The follower as the replica holds it: the store's own, with the catch-up and abandon faults in front.
    private sealed class FaultingFollower(ReplicaAdapter adapter, string key, ISharedRowFollower follower) : ISharedRowFollower
    {
        public Task<SharedRowCaughtUp> CatchUpAsync(byte[]? current, CancellationToken cancellationToken)
        {
            lock (adapter.sync)
                if (adapter.failingCatchUps.Remove(key))
                {
                    adapter.failedCatchUps[key] = adapter.failedCatchUps.GetValueOrDefault(key) + 1;
                    throw new InvalidDataException("The catch-up failed, as the check asked.");
                }
            return follower.CatchUpAsync(current, cancellationToken);
        }

        public void Confirmed(long tag, bool last) => follower.Confirmed(tag, last);

        public void Refused(long after, long through) => follower.Refused(after, through);

        public async Task<long> AbandonAsync()
        {
            var through = await follower.AbandonAsync();
            Func<Task>? step;
            lock (adapter.sync) adapter.afterAbandon.Remove(key, out step);
            if (step is not null)
            {
                await step();
                lock (adapter.sync) adapter.stepsRun[key] = adapter.stepsRun.GetValueOrDefault(key) + 1;
            }
            return through;
        }
    }

    public async Task WriteAsync(string key, byte[] value, long tag, CancellationToken cancellationToken = default)
    {
        await MayFailAsync(key);
        await inner.WriteAsync(key, value, tag, cancellationToken);
        lock (sync)
        {
            if (!landed.TryGetValue(key, out var values)) landed[key] = values = [];
            values.Add(value);
        }
    }

    public async Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
    {
        await MayFailAsync(key);
        await inner.WriteAsync(key, value, cancellationToken);
    }

    public async Task WriteInPlaceAsync(string key, byte[] value, CancellationToken cancellationToken = default)
    {
        await MayFailAsync(key);
        await inner.WriteInPlaceAsync(key, value, cancellationToken);
    }

    private async Task MayFailAsync(string key)
    {
        (Task Until, TaskCompletionSource Reached) hold;
        lock (sync)
            if (!holding.Remove(key, out hold)) hold = (Task.CompletedTask, new());
        hold.Reached.TrySetResult();
        await hold.Until;
        (Task? Until, TaskCompletionSource Reached) fault;
        lock (sync)
            if (!failing.Remove(key, out fault)) return;
        fault.Reached.TrySetResult();
        if (fault.Until is not null) await fault.Until;
        lock (sync) failed[key] = failed.GetValueOrDefault(key) + 1;
        throw new IOException("The local write failed, as the check asked.");
    }

    public bool Shares(string key, string profile) => inner.Shares(key, profile);
    bool ISharedRows.Shares(string key) => ((ISharedRows)inner).Shares(key);
    public int SharedValueLimit => inner.SharedValueLimit;
    public event EventHandler<IReadOnlyList<string>>? ServerChanged
    {
        add => inner.ServerChanged += value;
        remove => inner.ServerChanged -= value;
    }
    public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => inner.ReadAsync(key, cancellationToken);
    public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => inner.DeleteAsync(key, cancellationToken);
    public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => inner.KeysAsync(prefix, cancellationToken);
    public async Task<bool> AddAsync(string key, byte[] value, CancellationToken cancellationToken = default)
    {
        await MayFailAsync(key);
        return await inner.AddAsync(key, value, cancellationToken);
    }

    // The conditional writes the replica offers (the saved messages' create-only), so a store that looks for them finds
    // them as it would in the app; their local write fails and holds as the others do.
    public Task<(byte[]? Value, long Rev, string? Epoch)> ReadWithRevAsync(string key, CancellationToken cancellationToken = default) => inner.ReadWithRevAsync(key, cancellationToken);

    public async Task WriteIfAsync(string key, byte[] value, long ifRev, string? epoch, CancellationToken cancellationToken = default)
    {
        await MayFailAsync(key);
        await inner.WriteIfAsync(key, value, ifRev, epoch, cancellationToken);
    }

    public async Task WriteAfterPendingAsync(string key, byte[] value, CancellationToken cancellationToken = default)
    {
        await MayFailAsync(key);
        await inner.WriteAfterPendingAsync(key, value, cancellationToken);
    }
}
