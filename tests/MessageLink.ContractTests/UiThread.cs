using System.Collections.Concurrent;
using MessageLink.Presentation.Services;

// One thread that runs everything posted to it in order, as the app's interface thread does: a pass handed over by a
// LocalAlarm, a check's own call (Run) and every continuation of either. Races checked here are then the ones the app
// can have, interleavings at awaits, rather than two threads touching one list at once.
internal sealed class UiThread : IUiDispatcher, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = new();

    public UiThread()
    {
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new Context(this));
            foreach (var (callback, state) in queue.GetConsumingEnumerable()) callback(state);
        }) { IsBackground = true, Name = "synthetic interface thread" };
        thread.Start();
    }

    public Task InvokeAsync(Func<Task> action) => Run(async () => { await action(); return true; });

    // Returns once everything already posted has run up to its first wait, the queue being in order.
    public Task Drain() => Run(() => Task.FromResult(true));

    public Task<T> Run<T>(Func<Task<T>> action)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(async _ =>
            {
                try { done.SetResult(await action()); }
                catch (Exception failure) { done.SetException(failure); }
            }, null))
            done.SetCanceled();
        return done.Task;
    }

    // After Dispose nothing runs: a continuation still arriving from a fake is dropped, as a closed window's would be.
    private bool Post(SendOrPostCallback callback, object? state)
    {
        try { queue.Add((callback, state)); return true; }
        catch (InvalidOperationException) { return false; }
    }

    public void Dispose() => queue.CompleteAdding();

    private sealed class Context(UiThread owner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => owner.Post(callback, state);
        public override SynchronizationContext CreateCopy() => this;
    }
}
