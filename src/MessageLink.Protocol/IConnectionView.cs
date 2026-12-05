namespace MessageLink.Protocol;

/// <summary>
/// What a replica of the server's shared state sees of its connection (<see cref="ProtocolClient.View"/>): whether it
/// is up, which connection it is, the version it chose, and the three events the replica follows. Nothing here asks the
/// server anything, so a replica given this and an <see cref="ISharedState"/> has no way to reach a provider's mutation.
/// </summary>
public interface IConnectionView
{
    /// <inheritdoc cref="ProtocolClient.IsConnected"/>
    bool IsConnected { get; }

    /// <inheritdoc cref="ProtocolClient.ConnectionNumber"/>
    int ConnectionNumber { get; }

    /// <inheritdoc cref="ProtocolClient.Version"/>
    int? Version { get; }

    /// <inheritdoc cref="ProtocolClient.Connected"/>
    event EventHandler? Connected;

    /// <inheritdoc cref="ProtocolClient.SharedChanged"/>
    event EventHandler<SharedChange>? SharedChanged;

    /// <inheritdoc cref="ProtocolClient.FeedResynced"/>
    event EventHandler? FeedResynced;
}

/// <summary>
/// A client's <see cref="IConnectionView"/>: an object of its own, so whoever holds the view can't cast it back to the
/// client, and each event it raises names the view as its sender. A handler is added to the client's event when it is
/// added here, so handlers still run in the order they were added.
/// </summary>
internal sealed class ConnectionView(ProtocolClient client) : IConnectionView
{
    // Each handler added here, by the event it was added to, with the wrapper the client holds for it.
    private readonly List<(string Event, Delegate Handler, Delegate Wrapper)> forwarded = [];

    public bool IsConnected => client.IsConnected;
    public int ConnectionNumber => client.ConnectionNumber;
    public int? Version => client.Version;

    public event EventHandler? Connected
    {
        add { if (value is not null) client.Connected += Wrap(nameof(Connected), value, (EventHandler)((_, e) => value(this, e))); }
        remove { if (Unwrap<EventHandler>(nameof(Connected), value) is { } wrapper) client.Connected -= wrapper; }
    }

    public event EventHandler<SharedChange>? SharedChanged
    {
        add { if (value is not null) client.SharedChanged += Wrap(nameof(SharedChanged), value, (EventHandler<SharedChange>)((_, change) => value(this, change))); }
        remove { if (Unwrap<EventHandler<SharedChange>>(nameof(SharedChanged), value) is { } wrapper) client.SharedChanged -= wrapper; }
    }

    public event EventHandler? FeedResynced
    {
        add { if (value is not null) client.FeedResynced += Wrap(nameof(FeedResynced), value, (EventHandler)((_, e) => value(this, e))); }
        remove { if (Unwrap<EventHandler>(nameof(FeedResynced), value) is { } wrapper) client.FeedResynced -= wrapper; }
    }

    private T Wrap<T>(string name, Delegate handler, T wrapper) where T : Delegate
    {
        lock (forwarded) forwarded.Add((name, handler, wrapper));
        return wrapper;
    }

    private T? Unwrap<T>(string name, Delegate? handler) where T : Delegate
    {
        lock (forwarded)
        {
            var at = forwarded.FindLastIndex(entry => entry.Event == name && Equals(entry.Handler, handler));
            if (at < 0) return null;
            var wrapper = (T)forwarded[at].Wrapper;
            forwarded.RemoveAt(at);
            return wrapper;
        }
    }
}
