using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The merge picker's suggestions: who might be the same person, from names and numbers already on this PC. A hint only.
// The rule's cases are the table in Fixtures/merge-suggestion-cases.json, which the phone's MergeSuggestionsTest holds its
// own rule to; the checks after it are the PC's own.
internal static class MergeSuggestionChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
    public static async Task RunAsync()
    {
        TheTable();
        await ThePcsOwnAsync();
    }

    private static void TheTable()
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "merge-suggestion-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var root = file.RootElement;
        var cases = root.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 30, "the table is there");
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString()!;
            var anchor = Chats(item, "anchor");
            var merged = item.TryGetProperty("merged", out var held) ? held.EnumerateArray().Select(id => id.GetString()!).ToHashSet(StringComparer.Ordinal) : [];
            // The picker's own steps (MainWindow.MergeCandidates, then Find).
            var candidates = MergeSuggestions.Candidates(anchor, Chats(item, "loaded"), merged);
            var expect = item.GetProperty("expect");
            var ids = expect.GetProperty("candidates").EnumerateArray().Select(id => id.GetString()!).Order(StringComparer.Ordinal);
            Check(candidates.Select(c => c.Id).Order(StringComparer.Ordinal).SequenceEqual(ids), $"\"{name}\" offered {string.Join(", ", candidates.Select(c => c.Id))}");
            var found = MergeSuggestions.Find(anchor, candidates).Select(s => $"{s.Chat.Id} {s.Kind} {s.Score}");
            var wanted = expect.GetProperty("suggestions").EnumerateArray()
                .Select(s => $"{s.GetProperty("id").GetString()} {s.GetProperty("kind").GetString()} {s.GetProperty("score").GetInt32()}");
            Check(found.SequenceEqual(wanted), $"\"{name}\" suggested {string.Join(", ", found)}");
        }
        Console.WriteLine($"PASS Merge suggestions: {cases.Length} cases of names, numbers, candidates and order (the phone holds the same table)");

        var tokens = root.GetProperty("tokens").EnumerateArray().ToArray();
        foreach (var item in tokens)
        {
            var name = item.GetProperty("name").GetString()!;
            var words = MergeSuggestions.Tokens(name);
            Check(words.SequenceEqual(item.GetProperty("expect").EnumerateArray().Select(w => w.GetString()!)), $"\"{name}\" gave {string.Join(" ", words)}");
        }
        var differ = root.GetProperty("phonesDiffer").EnumerateArray().ToArray();
        foreach (var item in differ)
            Check(MergeSuggestions.PhonesDiffer(Chats(item, "chats")) == item.GetProperty("expect").GetBoolean(), $"\"{item.GetProperty("name").GetString()}\" numbers");
        var families = root.GetProperty("givenNames").EnumerateArray().Select(f => f.EnumerateArray().Select(n => n.GetString()!).ToArray()).ToArray();
        Check(families.Length == MergeSuggestions.Families.Length && families.Zip(MergeSuggestions.Families).All(pair => pair.First.SequenceEqual(pair.Second)),
            "the nicknames are the table's");
        Console.WriteLine($"PASS Merge suggestions: {tokens.Length} names as words, {differ.Length} cautions about different numbers and {families.Length} nickname families as in the table");
    }

    private static async Task ThePcsOwnAsync()
    {
        // Find on its own, as Details' "Also on" and joining a merge ask it, leaves out what Candidates would.
        var anchor = Chat("google-direct:x1", "Google Messages", "Alex Morgan");
        var twin = Chat("messenger:x2", "Messenger", "Alex Morgan");
        Check(Find(anchor, twin with { Type = "group" }).Count == 0 && Find(anchor, twin with { IsSpam = true }).Count == 0 && Find(anchor, anchor).Count == 0);
        Check(MergeSuggestions.Find([anchor], [twin], new HashSet<string>([twin.Id])).Count == 0);
        var voiceText = Chat("gvoice:account:t.x5", "Google Voice", "Alex Morgan") with { AccountId = "voice", Participants = [new("vp", "Alex Morgan")] };
        var voiceCall = voiceText with { Id = "gvoice:account:x6", Preview = Message("gvoice:account:x6", "call") with { CallKind = "missed", Type = "system" } };
        Check(MergeSuggestions.Find([anchor, voiceText], [voiceCall, twin]).Select(s => s.Chat.Id).SequenceEqual([twin.Id]));
        Console.WriteLine("PASS Merge suggestions asked directly leave out groups, spam, merged conversations, the anchor and its Voice calls");

        // The PC also offers Google's saved conversations beyond the loaded list (KnownGoogleConversations); the phone has
        // none, so the table leaves them out. A loaded row is the current copy of one also saved.
        var sample = Chat("messenger:sample", "Messenger", "Jim Sample");
        var old = Chat("google-direct:old", "Google Messages", "James Sample") with { LastActivity = At.AddYears(-10), IsArchived = true };
        var latest = old with { Title = "Jim Sample", LastActivity = At, IsArchived = false };
        var older = old with { Id = "google-direct:older", Title = "Older Sample" };
        var eligible = MergeSuggestions.Candidates([sample], [latest], new HashSet<string>(), [old, older]);
        Check(eligible.Count == 2 && eligible.Single(c => c.Id == old.Id) == latest && eligible.Contains(older), "a loaded copy wins over a saved one");
        var savedOnly = MergeSuggestions.Candidates([sample], [], new HashSet<string>(), [old]);
        Check(savedOnly.SequenceEqual([old]) && MergeSuggestions.Find([sample], savedOnly).Single() is { Kind: MergeMatchKind.SimilarName, Score: 80 }, "a saved row alone");
        Console.WriteLine("PASS Merge candidates include Google's saved conversations, old and archived ones too, and prefer the loaded copy");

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

    // A row of the table: its counterpart is one person named by its title unless it lists people.
    private static ChatSummary[] Chats(JsonElement item, string property) =>
        item.TryGetProperty(property, out var rows) ? [.. rows.EnumerateArray().Select(Row)] : [];
    private static ChatSummary Row(JsonElement row)
    {
        var id = row.GetProperty("id").GetString()!;
        var title = row.GetProperty("title").GetString()!;
        var network = Text(row, "network") ?? "Messenger";
        var callKind = Text(row, "callKind");
        ChatParticipant[] people = row.TryGetProperty("people", out var listed)
            ? [.. listed.EnumerateArray().Select(p => new ChatParticipant(p.GetProperty("id").GetString()!, p.GetProperty("name").GetString()!,
                IsSelf: p.TryGetProperty("self", out var self) ? self.GetBoolean() : null, Phone: Text(p, "phone")))]
            : [new("person:" + id, title)];
        var activity = row.TryGetProperty("minutes", out var minutes) ? At.AddMinutes(minutes.GetInt32()) : (DateTimeOffset?)null;
        return new(id, Text(row, "account") ?? "account", title, network, Text(row, "type") ?? "single", activity, 0, false, false, Flag(row, "archived"), false, null,
            callKind is null ? null : Message(id, "call") with { CallKind = callKind, Type = "system" }, [], null, null, ChatCapabilities.Unknown, people, people.Length,
            IsSpam: Flag(row, "spam"), IsCallHistory: Flag(row, "callHistory"));
    }
    private static string? Text(JsonElement item, string name) => item.TryGetProperty(name, out var value) ? value.GetString() : null;
    private static bool Flag(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.GetBoolean();

    private static IReadOnlyList<MergeSuggestion> Find(ChatSummary anchor, ChatSummary candidate) => MergeSuggestions.Find([anchor], [candidate]);
    private static void Check(bool condition, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new Exception($"Merge suggestion assertion failed at MergeSuggestionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
    private static ChatSummary Chat(string id, string network, string name) => new(id, network, name, network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", name)], 1);
    private static ChatMessage Message(string chat, string id) => new(id, chat, "sender", "Synthetic", At, id, null, "text", false, false, false, null, null, [], [],
        new(null, null, null, null, new Dictionary<string, bool?>()));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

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
