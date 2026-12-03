using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Who New chat offers before anything is typed, who it finds without asking a provider, and the rules that keep the
// providers that answer over the network from being asked on every keystroke.
internal static class NewChatDirectoryChecks
{
    private static readonly DateTimeOffset Now = new(2026, 9, 21, 12, 0, 0, TimeSpan.Zero);

    private static ChatMessage Said(string chatId, bool outgoing, DateTimeOffset at) =>
        new(chatId + ":preview", chatId, outgoing ? "me" : "them", null, at, "", "hello", "text", outgoing,
            false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static ChatSummary Chat(string id, string account, string network, string person, string name,
        double daysAgo, bool outgoing = false, bool pinned = false, int unread = 0, string type = "single",
        bool archived = false, bool spam = false, string? mergedInto = null, string? phone = null) =>
        new(id, account, name, network, type, Now.AddDays(-daysAgo), unread, false, pinned, archived, false, null,
            Said(id, outgoing, Now.AddDays(-daysAgo)), [], null, mergedInto, ChatCapabilities.Unknown,
            [new("me", "The Account", null, true), new(person, name, null, false, phone)], 2, IsSpam: spam);

    public static Task RunAsync()
    {
        var count = 0;

        // Having written to somebody is the signal that makes Suggested different from the inbox. A conversation the
        // user answered three days ago outranks one somebody else opened today.
        var mine = Chat("a", "acct", "Google Messages", "p1", "I Replied", 3, outgoing: true);
        var theirs = Chat("b", "acct", "Google Messages", "p2", "They Wrote", 0);
        var suggested = NewChatDirectory.Suggested([theirs, mine], Now);
        Check(suggested[0].PersonId == "p1");
        Check(NewChatDirectory.Score(mine, Now) > NewChatDirectory.Score(theirs, Now));
        Pass("somebody written to outranks somebody who only wrote");

        // Pinning is the one place intent was stated outright, so it counts for something on its own.
        var oldPinned = Chat("c", "acct", "Google Messages", "p3", "Pinned Long Ago", 60, pinned: true);
        Check(NewChatDirectory.Score(oldPinned, Now) > NewChatDirectory.Score(Chat("d", "acct", "Google Messages", "p4", "Quiet", 60), Now));
        // But it does not outrank somebody written to this morning, which would make the section stale.
        Check(NewChatDirectory.Score(Chat("e", "acct", "Google Messages", "p5", "Today", 0, outgoing: true), Now) > NewChatDirectory.Score(oldPinned, Now));
        Pass("pinning lifts a conversation without freezing the section");

        // Recent is chronological and must not repeat what Suggested already offered.
        var chats = new[]
        {
            Chat("r1", "acct", "Google Messages", "p1", "Newest", 0),
            Chat("r2", "acct", "Google Messages", "p2", "Middle", 1, outgoing: true),
            Chat("r3", "acct", "Google Messages", "p3", "Oldest", 5),
        };
        var top = NewChatDirectory.Suggested(chats, Now, 1);
        var rest = NewChatDirectory.Recent(chats, 10, top);
        Check(top.Count == 1 && top[0].PersonId == "p2");
        Check(rest.Select(d => d.PersonId).SequenceEqual(["p1", "p3"]));
        Check(!rest.Any(row => top.Any(shown => shown.Key == row.Key)));
        Pass("Recent runs newest first and never repeats Suggested");

        // The same name on two services is two destinations. Nothing here merges people by what they are called.
        var twoServices = new[]
        {
            Chat("g", "google", "Google Messages", "+15551234567", "Dave", 1, phone: "+15551234567"),
            Chat("v", "voice", "Google Voice", "+15551234567", "Dave", 2, phone: "+15551234567"),
        };
        var both = NewChatDirectory.Recent(twoServices, 10);
        Check(both.Count == 2);
        Check(both[0].AccountId != both[1].AccountId);
        Check(both[0].Key != both[1].Key);
        Pass("one person on two services stays two places to write to");

        // Not somewhere to write to, or the same place counted twice.
        var excluded = new[]
        {
            Chat("grp", "acct", "Google Messages", "p9", "A Group", 0, type: "group"),
            Chat("arc", "acct", "Google Messages", "p8", "Archived", 0, archived: true),
            Chat("spm", "acct", "Google Messages", "p7", "Spam", 0, spam: true),
            Chat("mrg", "acct", "Google Messages", "p6", "Merged", 0, mergedInto: "other"),
        };
        Check(NewChatDirectory.Recent(excluded, 10).Count == 0);
        Check(NewChatDirectory.Suggested(excluded, Now).Count == 0);
        Pass("groups, archived, spam and merged conversations are not offered");

        // Typing matches what is already here, strongest first, without asking any provider.
        var people = new[]
        {
            Chat("m1", "acct", "Google Messages", "p1", "Lauren Quill", 1, phone: "+16035550178"),
            Chat("m2", "acct", "Google Messages", "p2", "Laurence Fox", 1),
            Chat("m3", "acct", "Google Messages", "p3", "Not Relevant", 1),
            Chat("m4", "acct", "Google Messages", "p4", "Kim Lauren", 1),
        };
        var exact = NewChatDirectory.MatchLocal(people, "Lauren Quill", Now);
        Check(exact[0].Rank == NewChatRank.ExactLocal && exact[0].Destination.PersonId == "p1");
        var prefix = NewChatDirectory.MatchLocal(people, "Laure", Now);
        Check(prefix.All(row => row.Rank == NewChatRank.PrefixLocal));
        // "Kim Lauren" belongs here too: any word of a name counts, so a first name finds somebody it is not the
        // first word of. Only the person matching nothing is left out.
        Check(prefix.Select(row => row.Destination.PersonId).Order().SequenceEqual(["p1", "p2", "p4"]));
        // A later word of a name is still a prefix match, so a surname finds the person.
        Check(NewChatDirectory.MatchLocal(people, "Quill", Now)[0].Destination.PersonId == "p1");
        Check(!NewChatDirectory.MatchLocal(people, "zzz", Now).Any());
        Check(!NewChatDirectory.MatchLocal(people, "  ", Now).Any());
        Pass("local matching ranks exact above prefix and finds a surname");

        // A number typed with punctuation is the same number.
        foreach (var typed in new[] { "+1 (603) 555-0178", "6035550178", "603.555.0178" })
            Check(NewChatDirectory.MatchLocal(people, typed, Now) is [{ Rank: NewChatRank.ExactLocal, Destination.PersonId: "p1" }, ..]);
        Pass("a phone number matches however it was punctuated");

        // Remote results always sort below local ones, so an answer arriving late lands underneath rather than
        // rearranging a list somebody is already reading.
        Check(NewChatRank.ExactLocal < NewChatRank.PrefixLocal);
        Check(NewChatRank.PrefixLocal < NewChatRank.ExistingConversation);
        Check(NewChatRank.ExistingConversation < NewChatRank.CachedRemote);
        Check(NewChatRank.CachedRemote < NewChatRank.FreshRemote);
        Pass("every remote rank sorts below every local one");

        // Instagram has no phone or email, so the row says what it does have rather than leaving a blank line.
        var handle = new ContactPerson("ig", "123", "Someone", "their_handle", null, null, false);
        var igRow = new ChatDestination("ig", "Instagram", "123", "Someone", null, null, null, handle);
        Check(igRow.Detail == "@their_handle");
        Check(igRow.Announcement == "Someone, @their_handle, Instagram");
        Check(new ChatDestination("a", "Google Messages", "p", "Dave", null, "+15551234567", null).Detail == "+15551234567");
        Pass("a row says how that service identifies the person");

        // The rules that keep Messenger and Instagram from being asked on every keystroke.
        Check(!RemoteSearchRules.Allows("ab") && RemoteSearchRules.Allows("abc") && !RemoteSearchRules.Allows("  a "));
        Check(RemoteSearchRules.Idle >= TimeSpan.FromMilliseconds(700));
        Pass("a remote search needs three characters and a pause");

        var cache = new RemoteContactCache(capacity: 2);
        IReadOnlyList<ContactPerson> answer = [new("ig", "1", "Someone", null, null, null, false)];
        cache.Remember("ig", "dave", answer, Now);
        Check(cache.Lookup("ig", "dave", Now) is { Count: 1 });
        // The same words however they were typed, but never a different query.
        Check(cache.Lookup("ig", "  DAVE ", Now) is { Count: 1 });
        Check(cache.Lookup("ig", "dav", Now) is null);
        // Another provider's answer is not this one's.
        Check(cache.Lookup("messenger", "dave", Now) is null);
        // Answers go stale rather than being trusted forever.
        Check(cache.Lookup("ig", "dave", Now.AddMinutes(6)) is null);
        Pass("a remote answer is reused for the same words, and only while it is fresh");

        cache.Remember("ig", "one", answer, Now);
        cache.Remember("ig", "two", answer, Now);
        cache.Remember("ig", "three", answer, Now);
        Check(cache.Lookup("ig", "one", Now) is null);
        Check(cache.Lookup("ig", "three", Now) is not null);
        Pass("the oldest remembered query is dropped first");

        // A provider is held to a minimum interval whatever the user is doing.
        var throttle = new RemoteContactCache();
        Check(throttle.MayCall("ig", Now));
        throttle.Called("ig", Now);
        Check(!throttle.MayCall("ig", Now.AddMilliseconds(100)));
        Check(throttle.MayCall("ig", Now + RemoteSearchRules.PerProvider));
        // One provider's turn does not spend another's.
        Check(throttle.MayCall("messenger", Now));
        Pass("each provider is throttled on its own");

        Console.WriteLine($"{count} New chat directory checks passed.");
        return Task.CompletedTask;

        void Check(bool condition)
        {
            if (!condition) throw new Exception("New chat directory check failed.");
        }
        void Pass(string what) { count++; Console.WriteLine("PASS New chat: " + what); }
    }
}
