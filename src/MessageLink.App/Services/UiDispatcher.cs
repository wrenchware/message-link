using Microsoft.UI.Dispatching;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

public sealed class UiDispatcher : IUiDispatcher
{
    private readonly DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
    public Task InvokeAsync(Func<Task> action) => InvokeAsync(DispatcherQueuePriority.Normal, action);
    public Task InvokeHighAsync(Func<Task> action) => InvokeAsync(DispatcherQueuePriority.High, action);
    private Task InvokeAsync(DispatcherQueuePriority priority, Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(priority, async () =>
        {
            try { await action(); completion.TrySetResult(); }
            catch (Exception ex) { completion.TrySetException(ex); }
        })) completion.TrySetCanceled();
        return completion.Task;
    }
}
