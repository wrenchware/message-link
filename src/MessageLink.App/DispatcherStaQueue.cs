using Microsoft.UI.Dispatching;
using MessageLink.WindowsPlatform;

namespace MessageLink.App;

// The window's interface thread as the Google browser sees it (IStaQueue, MessageLink.Windows): its DispatcherQueue, with
// the window's thread check and a default-priority TryEnqueue, so a renewal runs on the interface thread at ordinary
// priority. The queue is the one of the thread this is made on.
internal sealed class DispatcherStaQueue(DispatcherQueue queue) : IStaQueue
{
    public DispatcherStaQueue() : this(DispatcherQueue.GetForCurrentThread()) { }

    public bool OnThread => queue.HasThreadAccess;

    public bool TryEnqueue(Action work) => queue.TryEnqueue(() => work());
}
