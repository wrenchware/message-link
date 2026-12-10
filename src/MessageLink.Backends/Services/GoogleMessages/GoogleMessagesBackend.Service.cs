using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleMessages;

// Google Messages' answers to the routers, on this account's paired phone (IConversationService); its media are
// GoogleMediaBackend's. Google can remove a message but has no way to edit one, and changes no existing group.
internal sealed partial class GoogleMessagesBackend : IConversationService
{
    public ServiceTag Tag => ServiceTags.GoogleMessages;
    bool IConversationService.AnyConnected => CanReceive;
    bool IConversationService.IsConnected(string chatId) => CanReceive;
    bool IConversationService.IsScopeConnected(string scope) => scope == ServiceTags.GoogleMessages.Prefix && CanReceive;
    bool IConversationService.IsConfigured(string scope) => Files.SessionSaved;
    // The link to the phone (GoogleLinks), as the account port says it. Not the slot's health (HelperSlot.Health): Google's
    // recovery waits for the next read (HelperRecoveryTries.OnNextRead) and never expects a reconnect, and what the
    // account shows is the pairing's state (the phone reachable, the pairing lost, a sign-in held), which no helper run
    // knows.
    AccountHealth IConversationService.Health(string scopeOrChatId) => !Files.SessionSaved && !CanReceive ? AccountHealth.NotSetUp
        : AccountHealth.OfGoogle(new GoogleMessagesAccountState(PairingLost, SignInExpired, SignInHeld, SignInSettling, null, null, false).Link(CanReceive));

    // A window around a moment is read from Google's archive, for a conversation it has crawled to the beginning.
    Task<HistoryWindow> IConversationService.ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken)
        => CanReadWindow(chatId) ? ReadWindowAsync(chatId, at, older, newer, cancellationToken)
            : Task.FromException<HistoryWindow>(new NotSupportedException(RoutedWords.CantOpenAtMessage));

    ValueTask<ChatMessage?> IConversationService.PeekAsync(string chatId, string messageId, CancellationToken cancellationToken) => ValueTask.FromResult(PeekMessage(chatId, messageId));
}
