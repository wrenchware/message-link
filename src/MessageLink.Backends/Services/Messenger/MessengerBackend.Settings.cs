using MessageLink.App.Services.Helpers;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using System.Text.Json;

namespace MessageLink.App.Services.Messenger;

internal sealed partial class MessengerBackend : IChatSettingsBackend
{
    public async Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default)
        => new(await GetChatAsync(chatId, cancellationToken), true);

    public async Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
    {
        if (setting != ChatSetting.Archived) throw new SendException(false, $"That setting is kept on this PC only, not on Messenger.");
        if (helper is not { } started) throw new SendException(false, $"Connect Messenger in Settings first.");
        try
        {
            var result = await started.CallAsync("ui.updateChat", new { chatId = Models.Native(chatId), archived = value }, cancellationToken);
            var updated = result.Deserialize<MessengerChat>(Json) ?? throw new InvalidOperationException("update_failed");
            MessengerLog.Write($"archive chat={MessengerLog.Tag(chatId)} archived={value} outcome=confirmed");
            list.Update(held => [.. held.Select(chat => chat.Id == updated.Id ? updated : chat)]);
            await list.SaveAsync();
            ChatsChanged?.Invoke(this, EventArgs.Empty);
            return Models.Map(updated);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception failure)
        {
            // Nothing here moves the conversation: the helper's copy is what Messenger last said, and the list keeps
            // it.
            MessengerLog.Write($"archive chat={MessengerLog.Tag(chatId)} archived={value} outcome={HelperFailure.Reason(failure)}");
            throw MessengerFailure.Failed(failure, MessengerFailure.ExplainUpdate, send: false);
        }
    }
}
