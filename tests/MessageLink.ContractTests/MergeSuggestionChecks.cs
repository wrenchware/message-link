using System.Diagnostics;
using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The merge picker's suggestions: who might be the same person, from names and numbers already on this PC. A hint only.
internal static class MergeSuggestionChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
    public static async Task RunAsync()
    {
        Check(Offered(Chat("google-direct:f1", "Google Messages", "José Álvarez"), Chat("messenger:f2", "Messenger", "jose alvarez")) == MergeMatchKind.SameName);
        Check(Offered(Chat("google-direct:f3", "Google Messages", "Sean O'Brien"), Chat("instagram:f4", "Instagram", "Sean OBrien")) == MergeMatchKind.SameName);
        Check(MergeSuggestions.Tokens("jim.smith_92").SequenceEqual(["jim", "smith"]) && MergeSuggestions.Tokens("Dr. Alex Morgan (work)").SequenceEqual(["alex", "morgan"]));
        Check(MergeSuggestions.Tokens("+1 (555) 010-0100").Length == 0);
        Console.WriteLine("PASS Merge suggestions fold accents, apostrophes, punctuation, honorifics and bracketed notes out of names");

        var jim = Chat("google-direct:n1", "Google Messages", "Jim Smith");
        Check(Offered(jim, Chat("messenger:n2", "Messenger", "James Smith")) == MergeMatchKind.SimilarName);
        Check(Offered(jim, Chat("instagram:n3", "Instagram", "Jimmy Smith")) == MergeMatchKind.SimilarName);
        Check(Offered(jim, Chat("messenger:n4", "Messenger", "Jim Smyth")) == MergeMatchKind.SimilarName);
        Check(Offered(jim, Chat("messenger:n5", "Messenger", "Tim Smith")) is null && Offered(jim, Chat("messenger:n6", "Messenger", "Jimmy Page")) is null &&
            Offered(jim, Chat("messenger:n7", "Messenger", "Jim Smithers")) is null);
        Check(Offered(Chat("google-direct:n8", "Google Messages", "Chris Evans"), Chat("messenger:n9", "Messenger", "Christine Evans")) == MergeMatchKind.SimilarName);
        Check(Offered(Chat("google-direct:n10", "Google Messages", "Christopher Evans"), Chat("messenger:n11", "Messenger", "Christine Evans")) is null);
        // A first name alone is the weakest hint, and two letters are none.
        Check(Find(Chat("google-direct:n12", "Google Messages", "Jim"), Chat("messenger:n13", "Messenger", "James Smith")).Single().Score == 55);
        Check(Offered(Chat("google-direct:n14", "Google Messages", "Al"), Chat("messenger:n15", "Messenger", "Al Green")) is null &&
            Offered(Chat("google-direct:n16", "Google Messages", "Al"), Chat("messenger:n17", "Messenger", "Al")) is null);
        Console.WriteLine("PASS Merge suggestions match nicknames and near surnames without matching another first name, surname or a lone short name");

        var google = Chat("google-direct:ph1", "Google Messages", "+1 (555) 010-0100") with { Participants = [new("person", "+1 (555) 010-0100", Phone: "+1 (555) 010-0100")] };
        var voice = Chat("gvoice:account:t.ph2", "Google Voice", "Someone") with { Participants = [new("voice", "Someone", Phone: "+15550100100")] };
        Check(Find(google, voice).Single() is { Kind: MergeMatchKind.SamePhone, Score: 100 });
        // The same number on the same service and account is Google listing one person twice; a phone still matches it.
        Check(Offered(google, google with { Id = "google-direct:ph3", Participants = [new("other", "x", Phone: "5550100100")] }) == MergeMatchKind.SamePhone);
        Check(Offered(google with { Participants = [new("p", "x", Phone: "55501")] }, voice with { Participants = [new("v", "y", Phone: "55501")] }) is null);
        Check(Offered(Chat("messenger:15550100100", "Messenger", "Unknown") with { Participants = [new("15550100100", "Unknown")] }, voice) is null);
        Console.WriteLine("PASS Merge suggestions match a number by its last ten digits, never a short code or a numeric service id");

        var hiddenSelf = Chat("google-direct:hidden", "Google Messages", "Pat Lee") with
        {
            Participants = [new("viewer-hidden", "Taylor Viewer", IsSelf: false),
                new("pat", "Pat Lee", IsSelf: false, Phone: "+15550100200"), new("viewer", "Taylor Viewer", IsSelf: true)]
        };
        var ownChat = Chat("messenger:viewer", "Messenger", "Taylor Viewer");
        Check(Find(hiddenSelf, ownChat).Count == 0 && Find(ownChat, hiddenSelf).Count == 0);
        Check(Offered(hiddenSelf, Chat("messenger:pat", "Messenger", "Pat Lee")) == MergeMatchKind.SameName);
        Check(Offered(hiddenSelf with { Title = "Work" }, Chat("instagram:pat", "Instagram", "Pat Lee")) == MergeMatchKind.SameName);
        Check(Offered(hiddenSelf, hiddenSelf with { Id = "google-direct:unrelated", Title = "Jordan Lee",
            Participants = [new("viewer-hidden", "Taylor Viewer"), new("jordan", "Jordan Lee", Phone: "+15550100300")] }) is null);
        Console.WriteLine("PASS Merge suggestions exclude the viewer's unmarked hidden Google RCS name in either matching direction, retaining counterpart names");

        var old = Chat("google-direct:old", "Google Messages", "James Sample") with { LastActivity = At.AddYears(-10), IsArchived = true };
        var latest = old with { Title = "Jim Sample", LastActivity = At };
        var eligible = MergeSuggestions.Candidates([hiddenSelf], [latest, ownChat], new HashSet<string>(["messenger:held"]),
            [old, old with { Id = "google-direct:older", Title = "Older Sample" }, hiddenSelf,
                ownChat with { Id = "messenger:held" }, ownChat with { Id = "messenger:spam", IsSpam = true }, ownChat with { Id = "messenger:group", Type = "group" }]);
        Check(eligible.Count == 3 && eligible.Single(c => c.Id == old.Id) == latest && eligible.Any(c => c.Id == "google-direct:older"));
        Check(MergeSuggestions.Candidates([hiddenSelf], [ownChat], new HashSet<string>(), [old]).Contains(old));
        Console.WriteLine("PASS Merge candidates include old archived saved conversations, prefer current loaded identities and exclude anchors, held merges, spam and groups");

        var anchor = Chat("google-direct:x1", "Google Messages", "Alex Morgan");
        var twin = Chat("messenger:x2", "Messenger", "Alex Morgan");
        Check(Find(anchor, twin with { Type = "group" }).Count == 0 && Find(anchor, twin with { IsSpam = true }).Count == 0 && Find(anchor, anchor).Count == 0);
        Check(MergeSuggestions.Find([anchor], [twin], new HashSet<string>([twin.Id])).Count == 0);
        Check(Find(anchor, anchor with { Id = "google-direct:x3" }).Count == 0 && Find(anchor, anchor with { Id = "google-direct:x4", AccountId = "other" }).Count == 1);
        var voiceText = Chat("gvoice:account:t.x5", "Google Voice", "Alex Morgan") with { AccountId = "voice", Participants = [new("vp", "Alex Morgan")] };
        var voiceCall = voiceText with { Id = "gvoice:account:x6", Preview = Message("gvoice:account:x6", "call") with { CallKind = "missed", Type = "system" } };
        Check(MergeSuggestions.Find([anchor, voiceText], [voiceCall, twin]).Select(s => s.Chat.Id).SequenceEqual([twin.Id]));
        Console.WriteLine("PASS Merge suggestions leave out groups, spam, merged conversations, the anchor, a namesake on its own service and its Voice calls");

        var many = Enumerable.Range(0, 7).Select(n => Chat($"instagram:o{n}", "Instagram", n < 2 ? "Alex Morgan" : "Alex Morgans") with { LastActivity = At.AddMinutes(n) }).ToArray();
        var order = MergeSuggestions.Find([anchor], many.Reverse());
        Check(order.Count == MergeSuggestions.MaxShown && order.Select(s => s.Chat.Id).SequenceEqual(["instagram:o1", "instagram:o0", "instagram:o6", "instagram:o5", "instagram:o4"]));
        Check(order.Select(s => s.Chat.Id).SequenceEqual(MergeSuggestions.Find([anchor], many).Select(s => s.Chat.Id)));
        // Extending a merge: any of its members can be the one a candidate resembles.
        Check(MergeSuggestions.Find([Chat("google-direct:m1", "Google Messages", "A M"), Chat("messenger:m2", "Messenger", "Alex Morgan")],
            [Chat("instagram:m3", "Instagram", "Alexander Morgan")]).Single().Kind == MergeMatchKind.SimilarName);
        Console.WriteLine("PASS Merge suggestions are ordered by strength then recency, capped at five, and work from every member of a merge");

        var store = new Store();
        var merges = new MergedConversations(new PrivateState(store, new Tokens()));
        await merges.EnsureLoadedAsync();
        await merges.MergeAsync("Existing", [Chat("google-direct:s1", "Google Messages", "Pat Lee"), Chat("messenger:s2", "Messenger", "Pat Lee")]);
        var writes = store.Writes; var groups = merges.GroupIds.ToArray();
        var population = Enumerable.Range(0, 2000).Select(n => Chat($"messenger:pop{n}", n % 2 == 0 ? "Messenger" : "Instagram",
            n % 50 == 0 ? "Alex Morgan" : $"Person {n} Surname{n % 97}") with { Participants = [new($"p{n}", "Person", Phone: n % 3 == 0 ? $"+1555{n:0000000}" : null)] }).ToArray();
        MergeSuggestions.Find([anchor], population, merges.MemberIds());
        var watch = Stopwatch.StartNew();
        var offered = MergeSuggestions.Find([anchor], population, merges.MemberIds());
        watch.Stop();
        Check(store.Writes == writes && merges.GroupIds.SequenceEqual(groups) && offered.Count == MergeSuggestions.MaxShown && watch.ElapsedMilliseconds < 50);
        var line = MergeSuggestions.LogLine(population.Length, offered);
        Check(Regex.IsMatch(line, @"^merge suggestions candidates=\d+ offered=\d+ phone=\d+ name=\d+ similar=\d+$") && line == "merge suggestions candidates=2000 offered=5 phone=0 name=5 similar=0");
        Check(!line.Contains("alex", StringComparison.OrdinalIgnoreCase) && !line.Contains("morgan", StringComparison.OrdinalIgnoreCase) && !line.Contains("555"));
        Console.WriteLine($"PASS Merge suggestions change nothing, log counts only and search 2,000 conversations in {watch.ElapsedMilliseconds} ms");
    }

    private static IReadOnlyList<MergeSuggestion> Find(ChatSummary anchor, ChatSummary candidate) => MergeSuggestions.Find([anchor], [candidate]);
    private static MergeMatchKind? Offered(ChatSummary anchor, ChatSummary candidate) => Find(anchor, candidate) is [var only] ? only.Kind : null;
    private static void Check(bool condition) { if (!condition) throw new Exception("Merge suggestion assertion failed"); }
    private static ChatSummary Chat(string id, string network, string name) => new(id, network, name, network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", name)], 1);
    private static ChatMessage Message(string chat, string id) => new(id, chat, "sender", "Synthetic", At, id, null, "text", false, false, false, null, null, [], [],
        new(null, null, null, null, new Dictionary<string, bool?>()));
    private sealed class Tokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile"); }
    private sealed class Store : IPrivateStateStore
    {
        public int Writes;
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { Writes++; values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }
}
