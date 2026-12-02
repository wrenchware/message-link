using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// One batch as SyncViewModel applies it: the copies of conversations open nowhere marked, every window's open
// conversation brought up to date, then those copies kept current once (KeptCopies). For checks of conversation view
// models with no feed.
internal sealed class SyncBatch
{
    public readonly List<string> Lines = [];
    public readonly KeptCopies Kept;

    public SyncBatch(ConversationCache cache, IMessagePeek? peek = null, MergedConversations? merges = null, Func<bool>? linkPreviews = null) =>
        Kept = new(cache, merges, peek, linkPreviews, line => { lock (Lines) Lines.Add(line); });

    public async Task ApplyAsync(IMessageSender lookup, IReadOnlyList<RealtimeEvent> events, bool full, params ConversationViewModel[] windows)
    {
        Kept.Invalidate(events, full);
        await Kept.BeforeWindowsAsync(lookup, events, full, default);
        foreach (var window in windows) await window.ApplyEventsAsync(lookup, events, full, default);
        await Kept.AfterWindowsAsync(lookup, events, full, default);
    }
}
