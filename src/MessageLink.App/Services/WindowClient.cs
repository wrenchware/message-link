using MessageLink.Client;

namespace MessageLink.App.Services;

/// <summary>
/// The window's composed client (<see cref="ClientPortRegistrations.AddClient"/>): composed once, from the window's container, the first time one of its parts
/// is asked for, and disposed by the window as it ends, after the container (App.Lifecycle.cs). It is not itself in the container, which would dispose it
/// as well.
/// </summary>
internal sealed class WindowClient(Func<IServiceProvider, ComposedClient> compose) : IDisposable
{
    private readonly object gate = new();
    private ComposedClient? composed;
    private volatile bool disposed;

    public ComposedClient Of(IServiceProvider provider)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Volatile.Read(ref composed) is { } made) return made;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (composed is null) Volatile.Write(ref composed, compose(provider));
            return composed!;
        }
    }

    /// <summary>The composed client if anything asked for it; null before.</summary>
    public ComposedClient? Composed => Volatile.Read(ref composed);

    public void Dispose()
    {
        ComposedClient? made;
        lock (gate)
        {
            disposed = true;
            made = composed;
        }
        made?.Dispose();
    }
}
