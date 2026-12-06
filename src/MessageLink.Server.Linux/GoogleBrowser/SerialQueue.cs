using System.Collections.Concurrent;

namespace MessageLink.Server.Linux;

/// <summary>
/// One thread that runs the work it is given in order, and whose awaits come back to it: what the keeper's decisions
/// run on (its state is a single thread's, as the window's interface thread and the Windows server's STA thread give
/// it). Plain .NET: on Linux there is no browser thread to borrow, since each renewal's Chromium is its own process.
/// </summary>
internal sealed class SerialQueue : IDisposable
{
    private readonly BlockingCollection<Action> work = new();
    private readonly Thread thread;
    private readonly Action<string> log;

    public SerialQueue(string name, Action<string> log)
    {
        this.log = log;
        thread = new Thread(Run) { IsBackground = true, Name = name };
        thread.Start();
    }

    public bool OnThread => Thread.CurrentThread == thread;

    /// <summary>False once the queue is closing, and the work is dropped, as a dispatcher queue that is shutting down
    /// drops it.</summary>
    public bool TryEnqueue(Action action)
    {
        try { work.Add(action); return true; }
        // Adding after the queue was closed (ObjectDisposedException is one of these).
        catch (InvalidOperationException) { return false; }
    }

    private void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new Context(this));
        foreach (var action in work.GetConsumingEnumerable())
        {
            try { action(); }
            // One piece of work failing does not end the others. The type only.
            catch (Exception failure) { log($"server sign-in queue failed type={failure.GetType().Name}"); }
        }
    }

    public void Dispose() => work.CompleteAdding();

    private sealed class Context(SerialQueue queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queue.TryEnqueue(() => d(state));

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (queue.OnThread) d(state);
            else throw new NotSupportedException("send_from_other_thread");
        }

        public override SynchronizationContext CreateCopy() => this;
    }
}
