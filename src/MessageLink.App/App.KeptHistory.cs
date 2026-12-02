using Microsoft.Extensions.DependencyInjection;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;

namespace MessageLink.App;

public partial class App
{
    private void StartKeptHistory(ServiceProvider provider)
    {
        StartSearchSeeding(provider);
        StartCaughtUpHistory(provider);
    }

    // What Instagram's catch-up read as a connection started — what came while the app was closed — written into the copy
    // kept of each conversation it read, merged or not, unless it is open (CaughtUpHistory). The catch-up's read is all it
    // uses: no request, and nothing announced, so nothing notifies.
    private void StartCaughtUpHistory(ServiceProvider provider)
    {
        if (provider.GetService<ICaughtUpFeed>() is not { } feed || provider.GetService<IHistoryWindowReader>() is not { } held ||
            provider.GetService<IUiDispatcher>() is not { } ui || provider.GetService<ConversationCache>() is not { } cache) return;
        // Open in any window (ConversationCache.IsShowing), it is that view's to keep current.
        var caughtUp = new CaughtUpHistory(cache, held, provider.GetService<MergedConversations>(), cache.IsShowing, AppLog.Write,
            linkPreviews: () => AppPreferences.LoadLinkPreviews);
        var token = snoozeLifetime.Token;
        // Raised on a background thread; the cache is the interface thread's. Only Instagram's: Messenger keeps its own history and Google's
        // catch-up is for pictures.
        feed.CaughtUp += notice =>
        {
            if (!InstagramIdentity.OwnsAny(notice.ChatId)) return;
            _ = ui.InvokeAsync(async () =>
            {
                try { await caughtUp.OfferAsync(notice.ChatId, notice.Ids.Count, token); }
                catch (OperationCanceledException) { }
                catch (Exception failure) { AppLog.Write($"history caught up outcome=failed error={failure.GetType().Name}"); }
            });
        };
    }

    // Search finds Instagram's and Voice's recent conversations after a restart from their saved copies, before each is
    // opened again (SavedSearchSeeding). The copies are read off the interface thread, after the launch's first seconds.
    private static void StartSearchSeeding(ServiceProvider provider)
    {
        if (provider.GetService<LocalSearchCatalog>() is not { } catalog || provider.GetService<ConversationCache>() is not { } cache) return;
        var seeding = new SavedSearchSeeding(catalog, cache.ReadSavedAsync, AppLog.Write);
        catalog.HoldsSavedCopies = true;
        catalog.ChatsObserved += seeding.Offer;
    }
}
