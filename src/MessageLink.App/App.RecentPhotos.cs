using Microsoft.Extensions.DependencyInjection;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;

namespace MessageLink.App;

// Warm photos in existing conversations (RecentPhotos): once the start has settled, the newest pictures of the
// conversations at the top of the list go into the media cache, so the first of them opened draws at once. Only rows this
// PC already holds; never Instagram.
public partial class App
{
    // After the start-up quiet period, and long enough after it that the services have connected and their catch-ups,
    // which IncomingPhotos already prepares from, have been read: this is the lowest priority there is.
    private static readonly TimeSpan RecentPhotosSettle = TimeSpan.FromSeconds(30);

    private void StartRecentPhotos(ServiceProvider provider)
    {
        if (provider.GetService<IMediaPreparer>() is not { } preparer || provider.GetService<IUiDispatcher>() is not { } ui ||
            provider.GetService<ChatListViewModel>() is not { } list || provider.GetService<ConversationCache>() is not { } cache) return;
        var warmer = new RecentPhotos(
            listed: async token =>
            {
                IReadOnlyList<ChatSummary> chats = [];
                await ui.InvokeAsync(() => { chats = list.AllLoadedChats; return Task.CompletedTask; });
                return chats;
            },
            rows: (chat, token) => HeldRowsAsync(ui, cache, chat),
            prepare: preparer.PrepareImageAsync,
            log: AppLog.Write,
            skipChat: chat => InstagramIdentity.OwnsAny(chat.Id),
            skipPhoto: InstagramIdentity.OwnsMedia,
            hasStill: attachment => ProviderMedia.IsVideoStill(attachment.SourceUrl));
        var settle = ProgressIndicator.QuietRemaining(ProgressIndicator.StartupQuiet) + RecentPhotosSettle;
        _ = Task.Run(() => warmer.RunAsync(settle, snoozeLifetime.Token));
    }

    // A conversation's rows as this PC holds them, without a request: the copy kept in memory (looked at, not used, so it
    // keeps its place), else the copy saved on disk, else the one its merged conversation keeps; and the list's last
    // message, which is all a fresh install has.
    private static async Task<IReadOnlyList<ChatMessage>> HeldRowsAsync(IUiDispatcher ui, ConversationCache cache, ChatSummary chat)
    {
        HistorySnapshot? copy = null;
        await ui.InvokeAsync(() =>
        {
            copy = cache.Peek(chat.Id) ?? (chat.MergedIntoChatId is { } merged ? cache.Peek(merged) : null);
            return Task.CompletedTask;
        });
        copy ??= await cache.ReadSavedAsync(chat.Id);
        var rows = copy?.Messages.Where(message => message.ChatId == chat.Id).ToList() ?? [];
        if (chat.Preview is { } last && last.ChatId == chat.Id && !rows.Any(message => message.Id == last.Id)) rows.Add(last);
        return rows;
    }
}
