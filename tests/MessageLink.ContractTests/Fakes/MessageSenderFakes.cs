using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

// The message sender the suites share. A sender that counts, holds or scripts its sends for one suite stays in that
// suite.

/// <summary>A sender for a check that never sends: every call is refused.</summary>
internal sealed class NoSender : IMessageSender
{
    public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
