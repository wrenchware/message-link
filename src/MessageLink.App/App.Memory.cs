using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Where the memory goes. The installed app can reach about 1.4 GB of working set over a day of use (785 MB after 50
// minutes), and without this nothing in the log says whether that is managed objects, native XAML and composition
// surfaces, or decoded pictures. One line a minute after launch and every five minutes after: the process, the managed
// heap by generation, handles, and the sizes of the app's own long-lived caches. Counts and sizes only.
public partial class App
{
    private static readonly TimeSpan MemoryLogFirst = TimeSpan.FromMinutes(1), MemoryLogInterval = TimeSpan.FromMinutes(5);

    partial void StartMemoryLog(ServiceProvider provider)
    {
        var token = snoozeLifetime.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(MemoryLogFirst, token);
                Services.AppLog.Write(MemoryLine(provider, await ServerHoldingsAsync(provider), await ViewHoldingsAsync(provider)));
                using var timer = new PeriodicTimer(MemoryLogInterval);
                while (await timer.WaitForNextTickAsync(token)) Services.AppLog.Write(MemoryLine(provider, await ServerHoldingsAsync(provider), await ViewHoldingsAsync(provider)));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception failure) { Services.AppLog.Write($"memory log ended error={failure.GetType().Name}"); }
        });
    }

    // This process's memory is read here, by every process for itself (the server's own memory line is its process's business); what the server's
    // backends hold comes from the server (IServerDiagnostics), and what this client holds is read here.
    private static string MemoryLine(ServiceProvider provider, IReadOnlyList<ServerHolding> held, string views)
    {
        using var process = Process.GetCurrentProcess();
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        var sizes = new long[info.GenerationInfo.Length];
        for (var n = 0; n < sizes.Length; n++) sizes[n] = info.GenerationInfo[n].SizeAfterBytes;
        static long Mb(long bytes) => bytes / (1024 * 1024);
        string Gen(int n) => n < sizes.Length ? Mb(sizes[n]).ToString() : "?";
        var handle = process.Handle;
        return $"memory ws_mb={Mb(process.WorkingSet64)} private_mb={Mb(process.PrivateMemorySize64)} " +
            $"managed_mb={Mb(GC.GetTotalMemory(false))} heap_mb={Mb(info.HeapSizeBytes)} committed_mb={Mb(info.TotalCommittedBytes)} " +
            $"frag_mb={Mb(info.FragmentedBytes)} gen0/1/2/loh/poh_mb={Gen(0)}/{Gen(1)}/{Gen(2)}/{Gen(3)}/{Gen(4)} " +
            $"gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} handles={process.HandleCount} " +
            $"gdi={GetGuiResources(handle, 0)} user={GetGuiResources(handle, 1)} threads={process.Threads.Count} " +
            $"uptime_min={(long)(DateTime.Now - process.StartTime).TotalMinutes}{CacheSizes(CacheCounts(provider, held))}{views}";
    }

    // The same numbers as MemoryLine, as data for the chat console's /top and /perf, which ask once a second while open:
    // nothing here waits on the interface thread, so the view holdings (ViewHoldingsAsync) are left out. <paramref name="held"/> is the
    // host's holdings, which the console reads through ServerDiagnosticsReader.
    internal static ConsolePerf Perf(ServiceProvider? provider, IReadOnlyList<ServerHolding> held)
    {
        using var process = Process.GetCurrentProcess();
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        var sizes = new long[info.GenerationInfo.Length];
        for (var n = 0; n < sizes.Length; n++) sizes[n] = info.GenerationInfo[n].SizeAfterBytes;
        var handle = process.Handle;
        return new ConsolePerf(DateTimeOffset.Now, DateTime.Now - process.StartTime, process.TotalProcessorTime, Environment.ProcessorCount,
            process.WorkingSet64, process.PrivateMemorySize64, GC.GetTotalMemory(false), info.HeapSizeBytes, info.TotalCommittedBytes,
            info.FragmentedBytes, sizes, [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)], process.HandleCount,
            (int)GetGuiResources(handle, 0), (int)GetGuiResources(handle, 1), process.Threads.Count,
            provider is null ? [] : CacheCounts(provider, held));
    }

    // The long-lived holdings, each as a count (and bytes where the holder knows them): the server's (Google's in-memory messages and archive
    // index, Messenger's kept-history snapshot, loaded on the first search and kept, and the largest bounded one), then this client's own.
    // A holder missing from a synthetic provider is left out.
    internal static IReadOnlyList<ConsoleCount> CacheCounts(ServiceProvider provider, IReadOnlyList<ServerHolding> held)
    {
        var counts = new List<ConsoleCount>([.. held.Select(holding => new ConsoleCount(holding.Name, holding.Count, holding.Bytes))]);
        if (provider.GetService<LocalSearchCatalog>() is { } catalog) counts.Add(new("search_catalog", catalog.MessageCount));
        if (provider.GetService<ConversationCache>() is { } cache) counts.Add(new("history_snapshots", cache.SnapshotCount));
        if (provider.GetService<MessageLink.App.Services.ProtocolSeams>() is { } seams) counts.Add(new("thread_copies", seams.Messaging.Copies.HeldCount));
        return counts;
    }

    private static string CacheSizes(IReadOnlyList<ConsoleCount> counts) =>
        " " + string.Join(" ", counts.Select(count =>
            count.Bytes is { } bytes ? $"{count.Name}={count.Count}/{bytes / (1024 * 1024)}mb" : $"{count.Name}={count.Count}"));

    // What the server holds, asked of the server (a read that fails leaves it out; the line is still written).
    private static async Task<IReadOnlyList<ServerHolding>> ServerHoldingsAsync(ServiceProvider provider)
    {
        if (provider.GetService<ServerDiagnosticsReader>() is not { } reader) return [];
        try { return (await reader.ReadAsync().ConfigureAwait(false)).Holdings; }
        catch (Exception) { return []; }
    }

    // Decoded previews and avatars are WinUI types, whose static set-up has to run on the interface thread (read off it,
    // they throw a TypeInitializationException), so their counts are read there.
    private static async Task<string> ViewHoldingsAsync(ServiceProvider provider)
    {
        if (provider.GetService<Presentation.Services.IUiDispatcher>() is not { } ui) return "";
        var line = "";
        await ui.InvokeAsync(() =>
        {
            var (previews, bytes) = Views.AttachmentPreviews.Held();
            line = $" decoded_previews={previews}/{bytes / (1024 * 1024)}mb avatars={Views.ChatAvatar.HeldPhotos} gif_players={Views.AnimatedAttachment.LivePlayers}";
            return Task.CompletedTask;
        });
        return line;
    }

    [DllImport("user32.dll")] internal static extern uint GetGuiResources(nint process, uint flags);
}
