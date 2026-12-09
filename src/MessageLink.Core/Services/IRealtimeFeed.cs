namespace MessageLink.Core.Services;

public enum RealtimeKind { Connected, Disconnected, AuthenticationRequired, ResyncRequired, ChatChanged, ChatDeleted, MessageChanged, MessageDeleted }
// ReceivedAt: when the backend received the event. A server's event log gives every event one (EventLog.Append), and a client
// judges what a resumed feed replays by it: notification delay, and whether a message is still news (NotificationObserver).
public sealed record RealtimeEvent(RealtimeKind Kind, string? ChatId = null, IReadOnlyList<string>? Ids = null, bool? IsNewMessage = null, DateTimeOffset? ReceivedAt = null,
    // Conversation-id prefix owned by the connection. Voice uses its account prefix; an unscoped event is global.
    string? Scope = null,
    // Only who has received or read the named messages moved, not what they say. Set by a provider that can tell the
    // two apart; a change without it may be anything.
    bool ReceiptOnly = false,
    // On AuthenticationRequired: only the sign-in was refused and the pairing stands, so renewing it is enough (Google
    // Messages). Decides what the chat console says when the event arrives.
    bool SignInOnly = false,
    // A fetched history snapshot, including its reactions and receipts, rather than a live change. It refreshes the
    // local baseline without announcing old state as new activity. Providers set this only when origin is known.
    bool IsHistory = false,
    // On Disconnected: the client lost its connection to the server that serves its feed (RealtimeFeedProxy), not a
    // provider its connection to its service. The server and its providers may have run all the while, and a resumed
    // feed replays what the client missed, so a reader that treats a provider's disconnect as "what follows may be
    // backfill" (NotificationObserver) must not treat this one so. Set only by the proxy, never by a server, so it is
    // not on the wire.
    bool? ClientLink = null)
{
    // The client lost its server (ClientLink), not a provider its service: the server and its helpers ran on, and readers
    // that act on a provider's disconnect leave this one alone. A method, so it is never serialized.
    public bool LostServer() => Kind == RealtimeKind.Disconnected && Scope is null && ClientLink == true;
    public bool Affects(string chatId) => ChatId == chatId ||
        Kind is RealtimeKind.ChatChanged or RealtimeKind.ChatDeleted && Ids?.Contains(chatId) == true ||
        Kind is RealtimeKind.Connected or RealtimeKind.Disconnected or RealtimeKind.AuthenticationRequired or RealtimeKind.ResyncRequired &&
        (Scope is null || chatId.StartsWith(Scope, StringComparison.Ordinal));
}

// Availability is authoritative per conversation; one provider's outage must not gate another provider's composer.
public interface IProviderConnectionState
{
    bool AnyConnected { get; }
    bool IsConnected(string chatId);
    // Exact provider/account prefix from a realtime event, not a conversation id.
    bool IsScopeConnected(string scope);
    bool IsConfigured(string scope) => true;
    // Every scope the state knows an account for, set up or not; none where it cannot list them.
    IReadOnlyList<string> Scopes => [];
    // One account's health (AccountHealth): connected, reconnecting, waiting on the person to sign in or pair again and
    // why, gave up, or not set up. Takes a scope, or a conversation id read by its server's scope (an added account's
    // own). The server says it in its state, from each backend's own account state; a client answers from that, so a
    // restart of either forgets nothing.
    AccountHealth Health(string scopeOrChatId) =>
        AccountHealth.Of(IsScopeConnected(scopeOrChatId) || IsConnected(scopeOrChatId), IsConfigured(scopeOrChatId));
}
public interface IRealtimeFeed
{
    Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken);
}
