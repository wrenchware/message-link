using Microsoft.Extensions.DependencyInjection;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// The activity stream: every service's recent events in one bounded, in-memory list, for the chat console to show.
// The Windows app shows it nowhere; it runs so its counts line in app.log shows how often a message is found in memory.
public partial class App
{
    private static readonly TimeSpan ActivitySummaryInterval = TimeSpan.FromMinutes(30);

    partial void AddActivityServices(ServiceCollection collection)
    {
        // Its peek is the port set's (ClientPortRegistrations.AddPorts).
        collection.AddSingleton(sp => new ActivityStream(sp.GetRequiredService<IMessagePeek>(), sp.GetRequiredService<IAccessTokenStore>(),
            sp.GetRequiredService<MergedConversations>(), cached: id => sp.GetService<IThreadCopies>()?.Copy(id)?.Messages ?? sp.GetRequiredService<ConversationCache>().Peek(id)?.Messages));
    }

    partial void StartActivityServices(ServiceProvider provider)
    {
        StartIncomingPhotos(provider);
        StartKeptHistory(provider);
        if (provider.GetService<ActivityStream>() is not { } stream || provider.GetService<IUiDispatcher>() is not { } ui) return;
        var token = snoozeLifetime.Token;
        // The tap is raised on the interface thread, which is where Offer reads the conversation cache.
        if (provider.GetService<SyncViewModel>() is { } sync) sync.BatchApplied += (_, batch) => stream.Offer(batch);
        if (provider.GetService<Outbox>() is { } outbox)
        {
            outbox.Resolved += (_, message) => stream.ObserveSent(message);
            outbox.BatchResolved += (_, batch) => stream.ObserveSent(batch.Messages[^1]);
        }
        _ = Task.Run(() => stream.RunAsync(action => ui.InvokeAsync(() => { action(); return Task.CompletedTask; }), token));
        // One more watcher costs nothing: every backend's typing watch is a local timer over state it already holds.
        if (provider.GetService<ITypingService>() is { } typing) _ = Task.Run(() => WatchTypingAsync(typing, stream, token));
        activityStream = stream;
        activityWritten = stream.Summary() + PrivateReadingSummary();
        // A profile change zeroes the counts; what they came to is written first.
        stream.Clearing += (_, summary) => WriteActivitySummary(summary + PrivateReadingSummary());
        _ = Task.Run(() => SummarizeActivityAsync(stream, token));
    }

    partial void StartDeferredActivityServices(ServiceProvider provider)
    {
        StartRecentPhotos(provider);
        StartKeepAhead(provider);
    }

    private static async Task WatchTypingAsync(ITypingService typing, ActivityStream stream, CancellationToken token)
    {
        try { await foreach (var update in typing.WatchAsync(token)) stream.ObserveTyping(update); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception failure) { Services.AppLog.Write($"activity typing watch ended error={failure.GetType().Name}"); }
    }

    // Counts only (private reading's at the end, once it has been used), every half hour, and once more at shutdown
    // (RunShutdownAsync), so a run shorter than that has its line too; each only when one of them moved.
    private async Task SummarizeActivityAsync(ActivityStream stream, CancellationToken token)
    {
        using var timer = new PeriodicTimer(ActivitySummaryInterval);
        try { while (await timer.WaitForNextTickAsync(token)) WriteActivitySummary(stream.Summary() + PrivateReadingSummary()); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void WriteActivitySummaryAtExit() { if (activityStream is { } stream) WriteActivitySummary(stream.Summary() + PrivateReadingSummary()); }

    private readonly object activityLog = new();
    private ActivityStream? activityStream;
    private string? activityWritten;

    private void WriteActivitySummary(string summary)
    {
        lock (activityLog)
        {
            if (summary == activityWritten) return;
            activityWritten = summary;
        }
        Services.AppLog.Write(summary);
    }
}
