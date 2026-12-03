using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services;

internal sealed class NotificationAccountScope(IChatReader chats, Func<ChatSummary, Task<string?>> resolve) : INotificationAccountScope
{
    public async Task<string?> ForChatAsync(string chatId, CancellationToken cancellationToken = default)
    {
        try
        {
            var source = await chats.GetChatAsync(chatId, cancellationToken);
            if (source.Id != chatId) return null;
            return await ForSourceAsync(source, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }
    public async Task<string?> ForSourceAsync(ChatSummary source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scope = await resolve(source);
        cancellationToken.ThrowIfCancellationRequested();
        return scope;
    }
}
