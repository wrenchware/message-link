using Microsoft.UI.Xaml;
using MessageLink.App.Services;
using MessageLink.Core.Services;

namespace MessageLink.App;

// Clicking a message reminder: the conversation opens at the message and lights it up, as a jump to a quote does. The
// message is found from its saved copy, in the account that saved it; when it cannot be reached the conversation just
// opens, as any notification's does.
public sealed partial class MainWindow
{
    private async Task<bool> OpenReminderAsync(NotificationRecord record)
    {
        var tag = MessageLink.Presentation.Services.ScheduledSends.Tag(record.ChatId + "\n" + record.MessageId);
        try
        {
            if (record.SourceScope is not { } scope ||
                await App.Ports.SavedMessages.GetAsync(scope, record.ChatId, record.MessageId) is not { } saved ||
                !await App.Ports.IsSavedMessageAccountCurrentAsync(saved))
            { AppLog.Write($"message-reminder opened id={tag} result=conversation reason=unsaved"); return false; }
            var chat = Chats.Inbox.FindLoaded(saved.Chat.Id) ?? await chatReader.GetChatAsync(saved.Chat.Id);
            if (closed) return true;
            await OpenSearchHitAsync(new(chat, saved.Message));
            var displayId = Merges.DisplayId(chat.Id);
            var view = conversationWindows.ViewFor(displayId) ?? Conversation;
            var found = await view.SpotlightMessageAsync(saved.Message.ChatId, saved.Message.Id);
            if (!conversationWindows.IsOpen(displayId))
            {
                notificationPreferences.ActiveChatId = displayId;
                Conversation.ReleaseHeldReads();
            }
            AppLog.Write($"message-reminder opened id={tag} result={(found ? "message" : "conversation")}");
            return true;
        }
        catch (Exception failure)
        {
            AppLog.Write($"message-reminder opened id={tag} result=conversation reason={failure.GetType().Name}");
            return false;
        }
    }
}
