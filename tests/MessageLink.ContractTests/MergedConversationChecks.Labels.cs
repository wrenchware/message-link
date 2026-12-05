using System.Diagnostics;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// A merge's service labels, which its header gives every member on every render.
internal static partial class MergedConversationChecks
{
    // A Voice person's call records each join the merge, so one merge can hold hundreds of members, and a PC can know tens
    // of thousands of conversations. Labelling every member reads each service's accounts once per change to what is
    // known, not once per member: walked per member, 227 labels over 20,000 known conversations took 200 ms a render.
    // A label still numbers the accounts of its service among those known, its own account included.
    private static async Task ManyMemberLabelsAsync()
    {
        var f = new Fixture();
        var self = new ChatParticipant("self", "Me", IsSelf: true);
        var person = new ChatParticipant("voice-person", "Synthetic person", Phone: "+12025550147");
        var voice = Chat("gvoice:labels-text", "Google Voice") with { AccountId = "voice-a", Participants = [person, self] };
        var members = new[] { Chat("google-direct:labels", "Google Messages"), Chat("messenger:labels", "Messenger"), voice };
        var calls = Enumerable.Range(0, 224).Select(k =>
            Chat($"gvoice:labels-call-{k}", "Google Voice") with { AccountId = "voice-a", Participants = [person, self], IsCallHistory = true });
        var services = new[] { "Google Messages", "Messenger", "Google Voice", "Instagram" };
        var known = Enumerable.Range(0, 20_000).Select(k => Chat($"known:labels-{k}", services[k % services.Length]) with
            { AccountId = k % 8 < 4 ? "voice-a" : "voice-b", Participants = [new($"known-person-{k}", "Synthetic known"), self] });
        var id = await f.Merges.MergeAsync("Labels", members);
        f.Merges.Observe([.. members, .. calls, .. known]);
        var all = f.Merges.Members(id);
        Expect(all.Count == 227, $"The merge did not take in the person's call records ({all.Count} members).");
        f.Merges.ServiceRouteLabel(voice);
        var started = Stopwatch.GetTimestamp();
        var labels = all.Select(f.Merges.ServiceRouteLabel).ToArray();
        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Expect(ms < 50, $"Labelling 227 members over 20,000 known conversations took {ms:0} ms.");
        Expect(labels.Count(label => label == "Google Voice · Account 1") == 225 &&
            f.Merges.ServiceRouteLabel(voice with { AccountId = "voice-b" }) == "Google Voice · Account 2" &&
            f.Merges.ServiceRouteLabel(voice with { AccountId = "voice-0" }) == "Google Voice · Account 1",
            $"Account labels changed: {string.Join(", ", labels.Distinct())}.");
        Console.WriteLine("PASS A merge of hundreds of members labels them all without reading every known conversation for each, and its accounts number as before");
    }
}
