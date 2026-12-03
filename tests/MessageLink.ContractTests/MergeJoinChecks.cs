using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// A plain conversation's Merge dialog joining a merged conversation that already exists (MergeJoins): which merged
// conversations are offered, which are suggested, what a choice means, and that a join is the merged row's own Add (one
// merge, its name, preferences, sending choice and pin kept, saved in one write). All local.
internal static class MergeJoinChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await TargetsAsync();
        await SuggestAsync();
        Choose();
        await JoinKeepsMergeAsync();
    }

    // Offered: every merged conversation the starting one could be added to, none it could not. A conversation already
    // in a merge is never a candidate of its own; the merged conversation holding it is offered instead, and found by
    // its name.
    private static async Task TargetsAsync()
    {
        var f = new Fixture();
        var anchor = Chat("google-direct:ta", "Google Messages", "Alex Morgan");
        var b = Chat("messenger:tb", "Messenger", "Alex M"); var c = Chat("instagram:tc", "Instagram", "alex.morgan");
        var other = Chat("messenger:td", "Messenger", "Jordan Lee"); var otherToo = Chat("instagram:te", "Instagram", "Jordan");
        var alex = await f.Merges.MergeAsync("Alex", [b, c]);
        var jordan = await f.Merges.MergeAsync("Jordan", [other, otherToo]);
        f.Merges.Observe([anchor, b, c, other, otherToo]);
        var targets = MergeJoins.Targets(f.Merges, [anchor]);
        Check(targets.Select(t => t.Row.Id).SequenceEqual([alex, jordan]) && targets.All(t => t.Room == MergedConversations.MaxMembers - 2));
        Check(targets[0].Row is { Network: "Merged", Title: "Alex" } && targets[0].Members.Select(m => m.Id).SequenceEqual([b.Id, c.Id]));
        Check(MergeJoins.Detail(targets[0]) == "Merged · Messenger, Instagram");
        Check(MergeJoins.SearchText(targets[0]).Contains("Alex M", StringComparison.Ordinal) && MergeJoins.SearchText(targets[0]).Contains("Instagram", StringComparison.Ordinal));
        // The merged member is not a candidate of its own.
        var candidates = MergeSuggestions.Candidates([anchor], [anchor, b, c, other], f.Merges.MemberIds());
        Check(candidates.Count == 0);
        Console.WriteLine("PASS A plain conversation's Merge offers each merged conversation it could join, by name, its members never on their own");

        // A full merge, and a merge holding the anchor's own Voice person, are not offered; nor is anything to a
        // conversation that is itself merged already.
        var full = Enumerable.Range(0, MergedConversations.MaxMembers).Select(n => Chat($"messenger:full{n}", "Messenger", "Sam")).ToArray();
        var fullId = await f.Merges.MergeAsync("Sam", full);
        Check(!MergeJoins.Targets(f.Merges, [anchor]).Any(t => t.Row.Id == fullId) && !f.Merges.CanAdd(fullId, [anchor]));
        var call = Chat("gvoice:0123456789abcdef:c.1", "Google Voice", "Riley") with
        {
            AccountId = "gvoice:0123456789abcdef", IsCallHistory = true, Participants = [new("gvoice:0123456789abcdef:person:+15550101234", "Riley")]
        };
        var riley = await f.Merges.MergeAsync("Riley", [call, Chat("messenger:riley", "Messenger", "Riley")]);
        var sameVoicePerson = call with { Id = "gvoice:0123456789abcdef:c.2" };
        Check(MergeJoins.Targets(f.Merges, [sameVoicePerson]).Count == 0 && !f.Merges.CanAdd(alex, [sameVoicePerson]));
        Check(MergeJoins.Targets(f.Merges, [b]).Count == 0 && !f.Merges.CanAdd(jordan, [b]));
        Check(MergeJoins.Targets(f.Merges, [anchor]).Any(t => t.Row.Id == riley));
        Console.WriteLine("PASS A full merge, one holding the same Voice person, and a conversation already merged are never offered to join");
    }

    // The merged conversation whose member looks like the starting one is suggested, with that member's reason; one
    // with nobody like it is offered but not suggested.
    private static async Task SuggestAsync()
    {
        var f = new Fixture();
        var anchor = Chat("google-direct:sa", "Google Messages", "Alex Morgan") with { Participants = [new("p", "Alex Morgan", Phone: "+1 555 010 1234")] };
        var phone = Chat("gvoice:0123456789abcdef:t.1", "Google Voice", "Someone") with
        {
            AccountId = "gvoice:0123456789abcdef", Participants = [new("gvoice:0123456789abcdef:person:+15550101234", "Someone", Phone: "+15550101234")]
        };
        var named = Chat("messenger:sn", "Messenger", "Jim Smith"); var namedToo = Chat("instagram:sn", "Instagram", "Alex Morgan");
        var unrelated = Chat("messenger:su", "Messenger", "Jordan Lee"); var unrelatedToo = Chat("instagram:su", "Instagram", "Jordan Lee");
        var byPhone = await f.Merges.MergeAsync("Phone", [phone, Chat("messenger:sp", "Messenger", "Someone")]);
        var byName = await f.Merges.MergeAsync("Name", [named, namedToo]);
        await f.Merges.MergeAsync("Jordan", [unrelated, unrelatedToo]);
        var targets = MergeJoins.Targets(f.Merges, [anchor]);
        var suggested = MergeJoins.Suggest([anchor], targets);
        Check(targets.Count == 3 && suggested.Count == 2);
        Check(suggested[0] is { Kind: MergeMatchKind.SamePhone } first && first.Chat.Id == byPhone);
        Check(suggested[1] is { Kind: MergeMatchKind.SameName } second && second.Chat.Id == byName);
        Console.WriteLine("PASS A merged conversation is suggested by its likeliest member's reason, and one with nobody alike is only offered");
    }

    private static void Choose()
    {
        var anchor = Chat("google-direct:ca", "Google Messages", "A");
        var plain = Chat("messenger:cp", "Messenger", "A"); var plainToo = Chat("instagram:cp", "Instagram", "A");
        var merged = Chat("merged:one", "Merged", "A"); var mergedToo = Chat("merged:two", "Merged", "A");
        var rooms = new Dictionary<string, int> { [merged.Id] = 2, [mergedToo.Id] = 6 };
        Check(MergeJoins.Choose([anchor], [], rooms, 7) is null);
        Check(MergeJoins.Choose([anchor], [plain, plainToo], rooms, 7) is { JoinId: null } created &&
            created.Additions.Select(c => c.Id).SequenceEqual([anchor.Id, plain.Id, plainToo.Id]));
        Check(MergeJoins.Choose([anchor], [plain, plainToo], rooms, 1) is null);
        Check(MergeJoins.Choose([anchor], [merged], rooms, 7) is { JoinId: "merged:one" } joined && joined.Additions.Select(c => c.Id).SequenceEqual([anchor.Id]));
        Check(MergeJoins.Choose([anchor], [plain, merged], rooms, 7) is { JoinId: "merged:one" } withPlain &&
            withPlain.Additions.Select(c => c.Id).SequenceEqual([anchor.Id, plain.Id]));
        // Room for two: the starting conversation and two more are three.
        Check(MergeJoins.Choose([anchor], [plain, plainToo, merged], rooms, 7) is null);
        Check(MergeJoins.Choose([anchor], [plain, plainToo, mergedToo], rooms, 7) is { JoinId: "merged:two" });
        Check(MergeJoins.Choose([anchor], [merged, mergedToo], rooms, 7) is null);
        Check(MergeJoins.Choose([anchor], [Chat("merged:unknown", "Merged", "A")], rooms, 7) is null);
        Console.WriteLine("PASS A Merge choice is a new merge, or a join of the one merged conversation chosen with room for all, never two merges");
    }

    // Joining is the merged row's Add: the same merge, nothing made beside it, its name, pin, mute, archive, sending
    // choice and pinned route kept, in one write that survives a reload. Projected, the joined conversation is the
    // merge's row.
    private static async Task JoinKeepsMergeAsync()
    {
        var f = new Fixture();
        var anchor = Chat("google-direct:ja", "Google Messages", "Alex Morgan");
        var b = Chat("messenger:jb", "Messenger", "Alex"); var c = Chat("instagram:jc", "Instagram", "Alex");
        var id = await f.Merges.MergeAsync("Alex", [b, c]);
        await f.Merges.SetAsync(id, g => g with { Pinned = true, Archived = true, Muted = true });
        await f.Merges.RememberSendingRouteAsync(id, b.Id);
        await f.Merges.PinSendingRouteAsync(id, b.Id);
        f.Merges.Observe([anchor, b, c]);
        var target = MergeJoins.Targets(f.Merges, [anchor]).Single();
        var choice = MergeJoins.Choose([anchor], [target.Row], new Dictionary<string, int> { [target.Row.Id] = target.Room }, 7)!;
        var writes = f.Store.Writes;
        await f.Merges.AddMembersAsync(choice.JoinId!, choice.Additions);
        Check(f.Store.Writes == writes + 1 && f.Merges.GroupIds.SequenceEqual([id]));
        var reloaded = new MergedConversations(f.State);
        await reloaded.EnsureLoadedAsync();
        foreach (var merges in new[] { f.Merges, reloaded })
            Check(merges.Find(id) is { Title: "Alex", Pinned: true, Archived: true, Muted: true } group &&
                group.Members.Select(m => m.Id).SequenceEqual([b.Id, c.Id, anchor.Id]) && group.SendingRoute?.ChatId == b.Id && group.PinnedRoute?.ChatId == b.Id);
        var rows = f.Merges.Project([anchor, b, c]);
        Check(rows.Single(r => r.Id == anchor.Id).MergedIntoChatId == id && rows.Count(r => MergedConversations.IsMerged(r.Id)) == 1 && f.Merges.DisplayId(anchor.Id) == id);
        // Joined, it is offered nowhere again, and a second join of it is refused rather than making it a member twice.
        Check(MergeJoins.Targets(f.Merges, [anchor]).Count == 0);
        try { await f.Merges.AddMembersAsync(id, [anchor]); Check(false); }
        catch (InvalidOperationException) { }
        Check(f.Merges.Find(id)!.Members.Length == 3);
        Console.WriteLine("PASS Joining from a plain conversation's Merge keeps the one merge, its name, preferences, sending choice and pin, in one write");
    }

    private static ChatSummary Chat(string id, string network, string title) => new(id, network, title, network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", title)], 1);
    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Merge join assertion failed at MergeJoinChecks.cs:{line}"); }

    private sealed class Fixture
    {
        public Tokens Tokens = new(); public Store Store = new(); public Clock Clock = new();
        public PrivateState State; public MergedConversations Merges;
        public Fixture() { State = new(Store, Tokens); Merges = new(State, GoogleVoiceModels.TextRouteForCall, Clock); }
    }
    private sealed class Tokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile"); }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => At.AddMinutes(10); }
    private sealed class Store : IPrivateStateStore
    {
        public Dictionary<string, byte[]> Values = [];
        public int Writes;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { Writes++; Values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }
}
