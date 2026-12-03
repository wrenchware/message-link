using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;

internal static class SearchChecks
{
    public static async Task RunAsync()
    {
        var passed = 0;
        var chat = new ChatSummary("c", "a", "Test", "Unknown network", "unknown", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        var hit = new SearchHit(chat, new ChatMessage("m", "c", "", null, DateTimeOffset.Parse("2026-09-09T12:00:00Z"), "1", "<b>Hello</b>", null,
            false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>())));
        Check(new SearchResultViewModel(hit).Text == "Hello"); Pass("Native plain text preview");
        var calls = 0;
        using (var vm = new SearchViewModel(new Fake((_, _, _) => { calls++; return Task.FromResult(new Page<SearchHit>([hit], true, "same", null)); })))
        {
            await vm.SearchAsync(new("Hello", SearchKind.Messages));
            await vm.LoadMoreCommand.ExecuteAsync(null);
            Check(vm.Results.Count == 1 && !vm.HasMore && calls == 2 && vm.Status.Contains("Couldn't load more results"));
            Pass("Duplicate pages and stalled cursor");
        }
        var late = new TaskCompletionSource<Page<SearchHit>>();
        using (var vm = new SearchViewModel(new Fake((r, _, _) => r.Query == "old" ? late.Task : Task.FromResult(new Page<SearchHit>([], false, null, null)))))
        {
            var first = vm.SearchAsync(new("old", SearchKind.Messages));
            await vm.SearchAsync(new("new", SearchKind.Messages));
            late.SetResult(new([hit], false, null, null)); await first;
            Check(vm.Results.Count == 0 && !vm.IsBusy); Pass("Late result cannot replace newer query");
        }
        var cleared = new TaskCompletionSource<Page<SearchHit>>();
        using (var vm = new SearchViewModel(new Fake((_, _, _) => cleared.Task)))
        {
            var work = vm.SearchAsync(new("Hello", SearchKind.Messages)); vm.Clear();
            cleared.SetResult(new([hit], false, null, null)); await work;
            Check(vm.Results.Count == 0 && !vm.IsBusy); Pass("Closed search rejects in-flight result");
        }
        using (var vm = new SearchViewModel(new Fake((_, _, _) => throw new Exception("Must not call backend"))))
        {
            await vm.SearchAsync(new(" ", SearchKind.Messages)); Check(vm.Status.StartsWith("Enter"));
            await vm.SearchAsync(new(new string('a', 1001), SearchKind.Messages)); Check(vm.Status.StartsWith("Keep"));
            Pass("Empty and oversized queries stay local");
        }
        using (var vm = new SearchViewModel(new Fake((_, _, _) => Task.FromResult(new Page<SearchHit>([hit], true, "next", null)))))
        {
            Check(vm.StatusLead == "" && vm.StatusRest == vm.Status);
            var hitQuery = "";
            await vm.SearchAsync(new(" Hello ", SearchKind.Messages));
            hitQuery = vm.Results.Single().Query;
            Check(vm.StatusLead == "1 result" && vm.StatusRest == " · More available" && hitQuery == "Hello");
            Pass("Status leads with the count, and each result keeps the words that found it");
        }
        Console.WriteLine($"{passed} search checks passed.");
        await UniversalSearchChecks.RunAsync();
        void Pass(string name) { passed++; Console.WriteLine("PASS Search: " + name); }
    }
    private static void Check(bool condition) { if (!condition) throw new Exception("Search assertion failed"); }
    private sealed class Fake(Func<SearchRequest, string?, CancellationToken, Task<Page<SearchHit>>> action) : ISearchBackend
    { public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) => action(request, cursor, cancellationToken); }
}
