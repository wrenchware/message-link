using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services;

internal sealed class NotificationAccountScope(IChatReader chats, Func<ChatSummary, Task<string?>> resolve, Func<string, ChatSummary?>? localChat = null) : INotificationAccountScope
{
    public async Task<string?> ForChatAsync(string chatId, CancellationToken cancellationToken = default)
    {
        try
        {
            // Check already-loaded conversation metadata against current server identity before issuing a chats.get
            // round trip. Falls back to chats.get if missing or if the local row no longer matches the current account.
            if (localChat?.Invoke(chatId) is { } local && local.Id == chatId &&
                await ForSourceAsync(local, cancellationToken).ConfigureAwait(false) is { } current)
                return current;
            var source = await chats.GetChatAsync(chatId, cancellationToken).ConfigureAwait(false);
            if (source.Id != chatId) return null;
            return await ForSourceAsync(source, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }
    public async Task<string?> ForSourceAsync(ChatSummary source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scope = await resolve(source).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return scope;
    }
}
