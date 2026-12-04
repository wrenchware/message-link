using Microsoft.Extensions.DependencyInjection;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.App.Services;

namespace MessageLink.App;

public partial class App
{
    private void StartKeptHistory(ServiceProvider provider) => StartSearchSeeding(provider);

    // Search finds Instagram's and Voice's recent conversations after a restart from their saved thread copies, before each
    // is opened again (SavedSearchSeeding). The copies are read off the interface thread, after the launch's first seconds,
    // and looked at without being held.
    private static void StartSearchSeeding(ServiceProvider provider)
    {
        if (provider.GetService<LocalSearchCatalog>() is not { } catalog || provider.GetService<IThreadCopies>() is not { } copies) return;
        var seeding = new SavedSearchSeeding(catalog, chatId => copies.KeptAsync(chatId), AppLog.Write);
        catalog.HoldsSavedCopies = true;
        catalog.ChatsObserved += seeding.Offer;
    }
}
