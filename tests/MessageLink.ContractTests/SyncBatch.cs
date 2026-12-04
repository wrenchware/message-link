using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// One batch as SyncViewModel applies it: what the windows drew last of the conversations it names dropped
// (ConversationCache.Invalidate), then every window's open conversation brought up to date. For checks of conversation
// view models with no feed.
internal sealed class SyncBatch(ConversationCache cache)
{
    public async Task ApplyAsync(IMessageSender lookup, IReadOnlyList<RealtimeEvent> events, bool full, params ConversationViewModel[] windows)
    {
        cache.Invalidate(events, full);
        foreach (var window in windows) await window.ApplyEventsAsync(lookup, events, full, default);
    }
}
