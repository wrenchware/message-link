using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Who shows each conversation (MergedConversations.DisplayId) is asked on the interface thread for every loaded
// conversation (Back and Forward), every recorded send and open (the jump list) and every list rebuild. Working out
// every merge's members for each id, a Voice member's by testing every known conversation, measured 60-150 ms stalls
// allocating 156-178 MB each. The answers must be the ones that way gives.
internal static class MergedMembershipChecks
{
    private const string Key = "0123456789abcdef";
    private static readonly DateTimeOffset At = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        var merges = new MergedConversations(new PrivateState(new Store(), new Tokens()), GoogleVoiceIds.TextRouteForCall);
        await merges.EnsureLoadedAsync();
        var known = new Dictionary<string, ChatSummary>(StringComparer.Ordinal);
        var chats = new List<ChatSummary>();
        // 150 Voice conversations of one account: texts and call records, three of each person's, so a Voice member
        // takes in its person's others. 50 of another Voice account, and 200 of other services.
        for (var n = 0; n < 50; n++)
        {
            chats.Add(Voice(Key, $"t.+1555000{n:D4}", n));
            chats.Add(Voice(Key, $"call-a{n}", n, call: true));
            chats.Add(Voice(Key, $"call-b{n}", n, call: true));
        }
        for (var n = 0; n < 50; n++) chats.Add(Voice("fedcba9876543210", $"t.+1555000{n:D4}", n));
        for (var n = 0; n < 200; n++) chats.Add(Plain(n % 3 == 0 ? "google-direct:" : n % 3 == 1 ? "messenger:" : "instagram:", n));
        Observe(chats);
        // Six merges: one through a Voice text conversation, one through a Voice call record (whose text route joins
        // it), and four of other services.
        var groups = new List<string>
        {
            await merges.MergeAsync("Voice text", [chats[0], chats[300]]),
            await merges.MergeAsync("Voice call", [chats[3 * 7 + 1], chats[301]])
        };
        for (var n = 0; n < 4; n++) groups.Add(await merges.MergeAsync("Plain " + n, [chats[302 + 2 * n], chats[303 + 2 * n]]));
        // Each Voice merge holds its two chosen conversations and the person's two others: texts, call records, text
        // route.
        Check(merges.Members(groups[0]).Count == 4 && merges.Members(groups[1]).Count == 4);

        // 300 ids: every member, a spread of everything else, and ids nothing knows.
        var ids = groups.SelectMany(g => merges.Members(g)).Select(m => m.Id)
            .Concat(chats.Where((_, n) => n % 2 == 1).Select(c => c.Id)).Concat(Enumerable.Range(0, 300).Select(n => "unknown:" + n))
            .Distinct().Take(300).ToArray();
        Check(ids.Length == 300);
        var old = ids.ToDictionary(id => id, id => OldDisplayId(merges, known, id));
        Check(old.Values.Count(id => MergedConversations.IsMerged(id)) >= 16);
        // As a list rebuild leaves it: every row observed again, as new copies.
        Observe(chats.Select(c => c with { Title = c.Title }).ToArray());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var answers = ids.Select(merges.DisplayId).ToArray();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var oldBefore = GC.GetAllocatedBytesForCurrentThread();
        var oldAnswers = ids.Select(id => OldDisplayId(merges, known, id)).ToArray();
        var oldAllocated = GC.GetAllocatedBytesForCurrentThread() - oldBefore;
        Check(answers.SequenceEqual(oldAnswers) && answers.SequenceEqual(ids.Select(id => old[id])));
        Check(allocated < 1_000_000);
        // The other answers worked out with it: members, which merges hold what, and the summary a member is known by.
        foreach (var group in groups)
            Check(merges.Members(group).Select(m => m.Id).ToHashSet().SetEquals(OldMembers(merges.Find(group)!, known).Select(m => m.Id)));
        Check(merges.MemberIds().SetEquals(merges.GroupIds.SelectMany(g => OldMembers(merges.Find(g)!, known)).Select(m => m.Id)));
        foreach (var id in ids) Check(ReferenceEquals(merges.Source(id), known.GetValueOrDefault(id) ?? OldSource(merges, known, id)));
        Console.WriteLine($"PASS Who shows each conversation answers as before, worked out once ({allocated / 1024} KB for 300 ids; it was {oldAllocated / 1024 / 1024} MB)");

        // Worked out again when anything it depends on changes: a call record the list pages in, one it forgets, an
        // unmerge.
        var later = Voice(Key, "call-c7", 7, call: true);
        Check(merges.DisplayId(later.Id) == later.Id);
        Observe([later]);
        Check(merges.DisplayId(later.Id) == groups[1] && merges.Members(groups[1]).Any(m => m.Id == later.Id));
        merges.Forget(later.Id); known.Remove(later.Id);
        Check(merges.DisplayId(later.Id) == later.Id && !merges.MemberIds().Contains(later.Id));
        var leaving = merges.Members(groups[5]).Select(m => m.Id).ToArray();
        await merges.UnmergeAsync(groups[5]);
        Check(leaving.All(id => merges.DisplayId(id) == id) && merges.Members(groups[5]).Count == 0 && !leaving.Any(merges.MemberIds().Contains));
        Check(ids.Where(id => !leaving.Contains(id)).All(id => merges.DisplayId(id) == OldDisplayId(merges, known, id)));
        Console.WriteLine("PASS Who shows each conversation follows a paged-in call record, a forgotten one and an unmerge");

        // Observing a non-merged chat whose account and Voice identity did not change updates `known` without rebuilding Membership.
        _ = merges.DisplayId(chats[0].Id);
        var buildsBefore = merges.MembershipBuilds;
        var plainUnmerged = chats.Last(c => !MergedConversations.IsMerged(merges.DisplayId(c.Id)) && c.Network != GoogleVoiceIds.Network);
        Observe([plainUnmerged with { IsMuted = true }]);
        Check(merges.DisplayId(plainUnmerged.Id) == plainUnmerged.Id && merges.MembershipBuilds == buildsBefore);
        Check(merges.Source(plainUnmerged.Id)?.IsMuted == true);
        // Same for a non-merged Voice chat whose account, spam flag and participants did not change.
        var voiceUnmerged = chats.Last(c => !MergedConversations.IsMerged(merges.DisplayId(c.Id)) && c.Network == GoogleVoiceIds.Network);
        Observe([voiceUnmerged with { IsMuted = true }]);
        Check(merges.DisplayId(voiceUnmerged.Id) == voiceUnmerged.Id && merges.MembershipBuilds == buildsBefore);
        Check(merges.Source(voiceUnmerged.Id)?.IsMuted == true);
        // A chat on a new account DOES rebuild Membership so ServiceRouteLabel sees the second account.
        var newAccountChat = plainUnmerged with { Id = "messenger:new-acct-chat", AccountId = "account-2" };
        Observe([newAccountChat]);
        Check(merges.ServiceRouteLabel(newAccountChat).Contains("Account ", StringComparison.Ordinal) && merges.MembershipBuilds > buildsBefore);
        // A Voice chat flipping from spam to non-spam DOES rebuild Membership and joins its person's merge.
        var spamCall = Voice(Key, "call-spam7", 7, call: true) with { IsSpam = true };
        Observe([spamCall]);
        Check(merges.DisplayId(spamCall.Id) == spamCall.Id);
        var beforeUnspam = merges.MembershipBuilds;
        Observe([spamCall with { IsSpam = false }]);
        Check(merges.DisplayId(spamCall.Id) == groups[1] && merges.MembershipBuilds > beforeUnspam);
        merges.Forget(spamCall.Id); known.Remove(spamCall.Id);
        Console.WriteLine("PASS Observing an unrelated non-merged chat keeps Membership warm while tracking new accounts and Voice call changes");

        // The same Voice person, compared by counting where it sorted copies of both lists.
        var random = new Random(409);
        string[] pool = ["a", "b", "c", "A", "a "];
        IReadOnlyList<ChatParticipant> People() => Enumerable.Range(0, random.Next(0, 4))
            .Select(_ => new ChatParticipant(pool[random.Next(pool.Length)], "Synthetic", IsSelf: random.Next(4) switch { 0 => true, 1 => false, _ => null })).ToArray();
        var voice = Voice(Key, "t.+15550009999", 9999);
        for (var n = 0; n < 4000; n++)
        {
            var (member, candidate) = (voice with { Participants = People() }, voice with { Participants = People() });
            Check(MergedConversations.SameVoicePerson(member, candidate) == OldSameVoicePerson(member, candidate));
        }
        var single = voice with { Participants = [new("x", "Synthetic"), new("me", "Me", IsSelf: true)] };
        var same = single with { Id = "gvoice:" + Key + ":other", Participants = [new("me", "Me", IsSelf: true), new("x", "Synthetic")] };
        Check(MergedConversations.SameVoicePerson(single, same) && !MergedConversations.SameVoicePerson(single, same with { IsSpam = true }) &&
            !MergedConversations.SameVoicePerson(single, same with { AccountId = "gvoice:fedcba9876543210" }));
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var n = 0; n < 1000; n++) MergedConversations.SameVoicePerson(single, same);
        Check(GC.GetAllocatedBytesForCurrentThread() - before == 0);
        Console.WriteLine("PASS The same Voice person is judged as before, without allocating");

        void Observe(IReadOnlyList<ChatSummary> rows)
        {
            merges.Observe(rows);
            foreach (var row in rows) known[row.Id] = row;
        }
    }

    // The answer worked out per id, every time, kept here to compare with.
    private static string OldDisplayId(MergedConversations merges, IReadOnlyDictionary<string, ChatSummary> known, string id) =>
        merges.GroupIds.Select(g => merges.Find(g)!).FirstOrDefault(g => OldMembers(g, known).Any(m => m.Id == id))?.Id ?? id;
    private static ChatSummary? OldSource(MergedConversations merges, IReadOnlyDictionary<string, ChatSummary> known, string id) =>
        merges.GroupIds.SelectMany(g => OldMembers(merges.Find(g)!, known)).FirstOrDefault(m => m.Id == id);
    private static IReadOnlyList<ChatSummary> OldMembers(MergedConversation group, IReadOnlyDictionary<string, ChatSummary> known)
    {
        var direct = group.Members.Select(m => known.GetValueOrDefault(m.Id) ?? m).ToArray();
        var textRoutes = direct.Where(MergedConversations.IsCall)
            .Select(call => GoogleVoiceIds.TextRouteForCall(call) is { } text ? known.GetValueOrDefault(text.Id) ?? text : null).OfType<ChatSummary>();
        var voice = direct.Where(m => m.Network == "Google Voice").ToArray();
        var same = known.Values.Where(candidate => voice.Any(member => OldSameVoicePerson(member, candidate)));
        return direct.Concat(voice.Length == 0 ? [] : same).Concat(textRoutes).DistinctBy(c => c.Id).ToArray();
    }
    private static bool OldSameVoicePerson(ChatSummary member, ChatSummary candidate) =>
        member.Network == "Google Voice" && candidate.Network == "Google Voice" && member.AccountId == candidate.AccountId &&
        member.Type == "single" && candidate.Type == "single" && !candidate.IsSpam &&
        member.Participants.Any(p => p.IsSelf != true) &&
        member.Participants.Where(p => p.IsSelf != true).Select(p => p.Id).Order(StringComparer.Ordinal)
            .SequenceEqual(candidate.Participants.Where(p => p.IsSelf != true).Select(p => p.Id).Order(StringComparer.Ordinal), StringComparer.Ordinal);

    // A Voice conversation with one person; a call record carries its call as its preview, as Voice lists them.
    private static ChatSummary Voice(string key, string id, int person, bool call = false)
    {
        var chatId = GoogleVoiceIds.Qualify(key, id);
        var who = new ChatParticipant(GoogleVoiceIds.Qualify(key, $"person:+1555000{person:D4}"), "Synthetic " + person);
        return new(chatId, GoogleVoiceIds.Account(key), "Synthetic " + person, GoogleVoiceIds.Network, "single", At.AddMinutes(person), 0, false, false, false,
            false, null, call ? new ChatMessage(id, chatId, who.Id, "Synthetic", At, id, "", "system", false, false, false, null, null, [], [],
                new(null, null, null, null, new Dictionary<string, bool?>())) { CallKind = "missed" } : null,
            [], null, null, ChatCapabilities.Unknown, [who, new("self", "Me", IsSelf: true)], 2, IsCallHistory: call);
    }
    private static ChatSummary Plain(string prefix, int n) => new(prefix + "plain" + n, "account", "Synthetic plain " + n, prefix.TrimEnd(':'), "single",
        At.AddMinutes(n), 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new(prefix + "person" + n, "Synthetic")], 1);

    private static void Check(bool condition) { if (!condition) throw new Exception("Merged membership assertion failed"); }
    private sealed class Tokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile"); }
    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }
}
