namespace MessageLink.Protocol;

/// <summary>
/// What a replica of the server's shared state sees of its connection (<see cref="ProtocolClient"/>): whether it is up,
/// which connection it is, the version it chose, and the three events the replica follows. Nothing here asks the server
/// anything, so a replica given this and an <see cref="ISharedState"/> has no way to reach a provider's mutation.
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
