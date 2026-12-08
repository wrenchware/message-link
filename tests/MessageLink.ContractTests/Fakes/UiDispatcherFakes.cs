using MessageLink.Presentation.Services;

// The interface threads the suites share. One that holds a turn for a check stays in its suite; a real thread with a
// synchronization context is UiThread.

/// <summary>Runs each action at once, on the caller's thread.</summary>
internal sealed class AtOnceDispatcher : IUiDispatcher
{
    public Task InvokeAsync(Func<Task> action) => action();
}

/// <summary>Runs one action at a time, in the order they come, as the interface thread does. An action that waited
/// for its turn may continue on another thread.</summary>
internal sealed class OneAtATimeDispatcher : IUiDispatcher
{
    private readonly SemaphoreSlim turn = new(1, 1);

    public async Task InvokeAsync(Func<Task> action)
    {
        await turn.WaitAsync();
        try { await action(); }
        finally { turn.Release(); }
    }

    /// <summary>Reads <paramref name="read"/> in a turn of its own, as a view reads its state.</summary>
    public async Task<T> ReadAsync<T>(Func<T> read)
    {
        T value = default!;
        await InvokeAsync(() => { value = read(); return Task.CompletedTask; });
        return value;
    }
}
