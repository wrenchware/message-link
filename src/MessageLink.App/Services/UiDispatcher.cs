using Microsoft.UI.Dispatching;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

public sealed class UiDispatcher : IUiDispatcher
{
    private readonly DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
    public Task InvokeAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(async () =>
        {
            try { await action(); completion.TrySetResult(); }
            catch (Exception ex) { completion.TrySetException(ex); }
        })) completion.TrySetCanceled();
        return completion.Task;
    }
}
