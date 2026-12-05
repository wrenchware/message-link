using Microsoft.Extensions.DependencyInjection;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.App.Services;

namespace MessageLink.App;

// The conversations at the top of the list kept ready before they are opened (KeepAhead): once the start has settled,
// again after each reconnect, and when one moves into the top of the list, so the first opening of each draws a current
// copy at once. Only the server is asked, and only for what it already holds.
public partial class App
{
    // After the start-up quiet period: soon, since the first conversation opened is the one this is for.
    private static readonly TimeSpan KeepAheadSettle = TimeSpan.FromSeconds(5);

    private void StartKeepAhead(ServiceProvider provider)
    {
        if (provider.GetService<IUiDispatcher>() is not { } ui || provider.GetService<ChatListViewModel>() is not { } list ||
            provider.GetService<IThreadCopies>() is not { } copies || provider.GetService<ProtocolSeams>() is not { } seams) return;
        var merges = provider.GetService<MergedConversations>();
        var ahead = new KeepAhead(
            listed: async token =>
            {
                IReadOnlyList<ChatSummary> top = [];
                await ui.InvokeAsync(() => { top = [.. list.Chats.Where(row => row.IsRealChat).Take(KeepAhead.Top).Select(row => row.Chat)]; return Task.CompletedTask; });
                return top;
            },
            copies,
            members: chat => merges?.HistoryMembers(chat.Id) ?? [chat.Id],
            log: AppLog.Write);
        // A reconnect (waking the PC, a server restart) leaves no copy current.
        seams.Client.Connected += (_, _) => ahead.Wake(reconnect: true);
        seams.Client.FeedResynced += (_, _) => ahead.Wake(reconnect: true);
        // A conversation moving into the top of the list.
        list.Chats.CollectionChanged += (_, _) => ahead.Wake();
        var settle = ProgressIndicator.QuietRemaining(ProgressIndicator.StartupQuiet) + KeepAheadSettle;
        _ = Task.Run(() => ahead.RunAsync(settle, snoozeLifetime.Token));
    }
}
