using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Messaging;

// Which text conversation a Voice call row routes to. The decision is pure and lives in Core so the
// window and the console work it out over what the client already holds, in this process or against a host in another;
// the server only has to answer for the conversation when it is asked for it.
internal static class VoiceTextRouteChecks
{
    private const string Key = "0123456789abcdef";
    private const string Other = "fedcba9876543210";

    public static Task RunAsync()
    {
        var call = Call(Key, "c.one", [Person(Key, "+15550100100", "Synthetic")]);
        var route = GoogleVoiceIds.TextRouteForCall(call)!;
        Check(route.Id == GoogleVoiceIds.Qualify(Key, "t.+15550100100") && route.AccountId == call.AccountId && route.Title == "Synthetic");
        Check(route is { Network: GoogleVoiceIds.Network, Type: "single", UnreadCount: 0, IsCallHistory: false, Preview: null, LastActivity: null } && route.Participants.Count == 1);
        Check(route.Capabilities == GoogleVoiceIds.Capabilities && route.Capabilities.ReadReceipts == false);
        // The same destination as New chat starts, however the number was written.
        Check(GoogleVoiceIds.TextRouteForCall(Call(Key, "c.two", [Person(Key, "(555) 010-0100", "Synthetic")]))!.Id == route.Id);
        Check(GoogleVoiceIds.TextRouteForCall(Call(Key, "c.two", [Person(Key, "5550100100", "Synthetic")]))!.Id == GoogleVoiceIds.Qualify(Key, "t.+15550100100"));
        Check(GoogleVoiceIds.TextRouteForCall(Call(Key, "c.two", [Person(Key, "+15550100100", "Synthetic")]))!.Id == route.Id);

        // The account's own entry among the participants is left out; anyone else besides one person is no route.
        var self = new ChatParticipant(GoogleVoiceIds.Qualify(Key, "person:+15550100999"), "Me", null, true);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Participants = [self, call.Participants[0]] })?.Id == route.Id);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Participants = [Person(Key, "+15550100100", "A"), Person(Key, "+15550100200", "B")] }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Participants = [] }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Participants = [self] }) is null);

        // What is not a call row of a live Voice account has no route.
        Check(GoogleVoiceIds.TextRouteForCall(call with { IsSpam = true }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Type = "group" }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Network = "Messenger" }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { AccountId = GoogleVoiceIds.Account(Other) }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { AccountId = "gvoice:short" }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Id = "google-direct:c.one" }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Id = GoogleVoiceIds.Qualify(Other, "c.one") }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Id = GoogleVoiceIds.Qualify(Key, "t.+15550100100") }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Participants = [Person(Other, "+15550100100", "Synthetic")] }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Participants = [new("invalid-person", "Synthetic")] }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Participants = [new(GoogleVoiceIds.Qualify(Key, "t.+15550100100"), "Synthetic")] }) is null);
        Check(GoogleVoiceIds.TextRouteForCall(call with { Participants = [Person(Key, "12345", "Short code")] }) is null);
        Console.WriteLine("PASS A Voice call routes to its same-account text destination in Core, and nothing else routes");

        // The backend keeps one decision: its own forwarders are the Core functions, so the server and the client
        // cannot disagree.
        foreach (var sample in new[] { call, call with { IsSpam = true }, call with { Participants = [] }, call with { Network = "Messenger" } })
            Check(GoogleVoiceModels.TextRouteForCall(sample)?.Id == GoogleVoiceIds.TextRouteForCall(sample)?.Id);
        foreach (var text in new[] { "+15550100100", "5550100100", "15550100100", "12345", "(555) 010-0100", "+44 20 7946 0958", "", "abc" })
            Check(GoogleVoiceModels.Number(text) == GoogleVoiceIds.Number(text));
        Check(GoogleVoiceModels.Parse(call.Id) == GoogleVoiceIds.Parse(call.Id) && GoogleVoiceModels.AccountKey(call.AccountId) == Key);
        Check(GoogleVoiceModels.ParseMedia(GoogleVoiceModels.QualifyMedia(Key, "avatar:x")) is { Key: Key, Id: "avatar:x" } && GoogleVoiceModels.Parse(GoogleVoiceModels.QualifyMedia(Key, "x")) is null);

        // A thread the server has not listed is still answered for when the client asks for it by id: the server works
        // the route out from a call it holds.
        var backend = Source("src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceBackend.cs");
        Check(backend.Contains("chats.Values.Select(GoogleVoiceModels.TextRouteForCall).FirstOrDefault(text => text?.Id == chatId) is { } route", StringComparison.Ordinal));
        // The merges every client composes (the window, mlink and the checks: the client composition) route a call to
        // its text thread by that one decision.
        Check(!Source("src/MessageLink.Terminal/Session/MlinkSession.cs").Contains("GoogleVoiceBackend", StringComparison.Ordinal)
            && Source("src/MessageLink.Client/ComposedClient.cs").Contains("new MergedConversations(privateState.Value, GoogleVoiceIds.TextRouteForCall", StringComparison.Ordinal)
            && !Source("src/MessageLink.App/App.xaml.cs").Contains("ResolveTextRouteForCall", StringComparison.Ordinal)
            && !Source("src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceBackend.Directory.cs").Contains("ResolveTextRouteForCall", StringComparison.Ordinal));
        Console.WriteLine("PASS The Voice route has one decision, the callers do not ask the concrete backend, and the host still answers for a route's thread");
        return Task.CompletedTask;
    }

    private static ChatParticipant Person(string key, string number, string name) => new(GoogleVoiceIds.Qualify(key, "person:" + number), name, null, false, number);

    private static ChatSummary Call(string key, string id, ChatParticipant[] people) => new(GoogleVoiceIds.Qualify(key, id), GoogleVoiceIds.Account(key), "Synthetic",
        GoogleVoiceIds.Network, "single", null, 0, false, false, false, false, null, null, [], null, null, GoogleVoiceIds.Capabilities, people, people.Length, IsCallHistory: true);

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Voice text route assertion failed at line {line}");
    }
}
