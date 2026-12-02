using System.Runtime.CompilerServices;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// Warm photos in existing conversations (RecentPhotos): which conversations and pictures are chosen, from held rows
// only, within the conversation, per-conversation and byte bounds; each picture tried once a launch; and later passes
// only while rows were missing. Synthetic list, rows and downloads; nothing here asks anything of a service.
internal static class RecentPhotoChecks
{
    private static readonly DateTimeOffset Now = new(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        Selection();
        await BoundsAsync();
        await BudgetAsync();
        await OnceAndFreshInstallAsync();
    }

    // The most recently active conversations, leaving out archived, spam, merged rows and what the caller skips (Instagram);
    // in each, the newest pictures first, whole ones only, at most the limit, never one twice.
    private static void Selection()
    {
        var chats = Enumerable.Range(0, 12).Select(index => Chat("c" + index, Now.AddMinutes(-index))).ToList();
        chats[0] = chats[0] with { IsArchived = true };
        chats[1] = chats[1] with { IsSpam = true };
        chats[2] = chats[2] with { Id = "instagram:skip" };
        chats.Add(Chat("merged:x", Now.AddMinutes(5)));
        var chosen = RecentPhotos.Choose(chats, 8, chat => chat.Id.StartsWith("instagram:", StringComparison.Ordinal));
        Check(chosen.Select(chat => chat.Id).SequenceEqual(Enumerable.Range(3, 8).Select(index => "c" + index)));
        Check(RecentPhotos.Choose(chats, 0).Count == 0 && RecentPhotos.Choose([], 8).Count == 0);

        var messages = new List<ChatMessage>
        {
            Message("old", Now.AddHours(-3), Photo("old-1")),
            Message("newest", Now, Photo("n-1"), Photo("n-gif") with { IsGif = true }, Photo("n-preview") with { Availability = "preview" }),
            Message("deleted", Now.AddMinutes(-1), Photo("d-1")) with { IsDeleted = true },
            Message("middle", Now.AddMinutes(-2), Photo("m-1"), Photo("m-big") with { Size = 9L * 1024 * 1024 }, Photo("n-1"),
                Photo("m-insta"), Photo("m-2"), Photo("m-3")),
            Message("text", Now.AddMinutes(-1)),
        };
        var newest = RecentPhotos.Newest(messages, 3, 8L * 1024 * 1024, skip: photo => photo.Id == "m-insta");
        Check(newest.Select(photo => photo.Id).SequenceEqual(["n-1", "m-1", "m-2"]));
        Check(RecentPhotos.Newest(messages, 10, 8L * 1024 * 1024).Select(photo => photo.Id)
            .SequenceEqual(["n-1", "m-1", "m-insta", "m-2", "m-3", "old-1"]));
        Check(RecentPhotos.Newest([], 3, 1).Count == 0);
        Console.WriteLine("PASS Recent photos: the newest whole pictures of the most recently active conversations are chosen, never Instagram's");
    }

    // Twelve conversations of five photos each: eight conversations and three photos each are prepared, one at a time,
    // with what was already held, refused or failed counted apart and none of them charged to the budget.
    private static async Task BoundsAsync()
    {
        var chats = Enumerable.Range(0, 12).Select(index => Chat("c" + index, Now.AddMinutes(-index))).ToList();
        var asked = new List<string>();
        var rowsRead = new List<string>();
        var logs = new List<string>();
        var concurrent = 0;
        var most = 0;
        var warmer = new RecentPhotos(
            _ => Task.FromResult<IReadOnlyList<ChatSummary>>(chats),
            (chat, _) =>
            {
                rowsRead.Add(chat.Id);
                return Task.FromResult<IReadOnlyList<ChatMessage>>(
                    Enumerable.Range(0, 5).Select(index => Message(chat.Id + "-m" + index, Now.AddMinutes(-index), Photo(chat.Id + "-p" + index))).ToArray());
            },
            async (photo, token) =>
            {
                most = Math.Max(most, Interlocked.Increment(ref concurrent));
                await Task.Yield();
                asked.Add(photo.Id!);
                Interlocked.Decrement(ref concurrent);
                return photo.Id switch
                {
                    "c0-p0" => 0,                                  // already in the cache
                    "c0-p1" => null,                               // not warmed here
                    "c0-p2" => throw new IOException("synthetic"), // failed
                    _ => 1024,
                };
            },
            logs.Add, limits: new(PaceSeconds: 0));
        var pass = await warmer.RunPassAsync(CancellationToken.None);
        Check(rowsRead.SequenceEqual(Enumerable.Range(0, 8).Select(index => "c" + index)));
        Check(asked.Count == 24 && most == 1);
        Check(asked.Where(id => id.StartsWith("c1-", StringComparison.Ordinal)).SequenceEqual(["c1-p0", "c1-p1", "c1-p2"]));
        Check(pass is { Number: 1, Conversations: 8, WithRows: 8, Photos: 24, Held: 1, Skipped: 1, Failed: 1, Fetched: 21, BudgetSpent: false });
        Check(pass.Bytes == 21 * 1024 && warmer.Spent == 21 * 1024);
        Check(logs.Single().StartsWith("media warmed recent pass=1 conversations=8 with_rows=8 photos=24 held=1 fetched=21 failed=1 skipped=1 spent_kb=21 budget=left ms=", StringComparison.Ordinal));
        Check(!warmer.WantsAnother(pass));
        Console.WriteLine("PASS Recent photos: at most eight conversations and three pictures each, one download at a time, counted in fixed words");
    }

    // The byte budget stops the pass once spent, and a picture whose known size would pass it is left alone.
    private static async Task BudgetAsync()
    {
        var chats = Enumerable.Range(0, 8).Select(index => Chat("c" + index, Now.AddMinutes(-index))).ToList();
        var asked = new List<string>();
        var warmer = new RecentPhotos(
            _ => Task.FromResult<IReadOnlyList<ChatSummary>>(chats),
            (chat, _) => Task.FromResult<IReadOnlyList<ChatMessage>>(
                [Message(chat.Id + "-m", Now, Photo(chat.Id + "-a"), Photo(chat.Id + "-b") with { Size = chat.Id == "c0" ? 900 : null })]),
            (photo, _) => { asked.Add(photo.Id!); return Task.FromResult<long?>(400); },
            limits: new(Budget: 1000, PaceSeconds: 0));
        var pass = await warmer.RunPassAsync(CancellationToken.None);
        // c0-a (400), c0-b skipped (900 > 600 left), c1-a (400), c1-b (400) spends it.
        Check(asked.SequenceEqual(["c0-a", "c1-a", "c1-b"]) && pass.Skipped == 1 && pass.BudgetSpent && warmer.Spent == 1200);
        Check(!warmer.WantsAnother(pass));
        var after = await warmer.RunPassAsync(CancellationToken.None);
        Check(asked.Count == 3 && after.Fetched == 0 && after.BudgetSpent);
        Check(new RecentPhotos.Limits() is { Conversations: 8, PerConversation: 3, Budget: 40L * 1024 * 1024 });
        Console.WriteLine("PASS Recent photos: the 40 MB launch budget stops downloads once spent");
    }

    // Nothing is tried twice in a launch, failed or not. On a fresh install the first pass finds few rows and another
    // is wanted; once a later pass finds rows, what is new in them is prepared.
    private static async Task OnceAndFreshInstallAsync()
    {
        var chats = new List<ChatSummary>();
        var held = new Dictionary<string, ChatMessage[]>();
        var asked = new List<string>();
        var warmer = new RecentPhotos(
            _ => Task.FromResult<IReadOnlyList<ChatSummary>>(chats.ToArray()),
            (chat, _) => Task.FromResult<IReadOnlyList<ChatMessage>>(held.GetValueOrDefault(chat.Id) ?? []),
            (photo, _) => { asked.Add(photo.Id!); return photo.Id == "a-fail" ? throw new IOException("synthetic") : Task.FromResult<long?>(10); },
            limits: new(PaceSeconds: 0));
        var empty = await warmer.RunPassAsync(CancellationToken.None);
        Check(empty is { Conversations: 0, WithRows: 0, Photos: 0 } && warmer.WantsAnother(empty));

        chats.Add(Chat("a", Now) with { Preview = Message("a-last", Now, Photo("a-fail"), Photo("a-ok")) });
        held["a"] = [Message("a-last", Now, Photo("a-fail"), Photo("a-ok"))];
        var first = await warmer.RunPassAsync(CancellationToken.None);
        Check(first is { WithRows: 1, Fetched: 1, Failed: 1 } && warmer.WantsAnother(first));
        held["a"] = [.. held["a"], Message("a-new", Now.AddMinutes(1), Photo("a-new"))];
        var second = await warmer.RunPassAsync(CancellationToken.None);
        Check(asked.SequenceEqual(["a-fail", "a-ok", "a-new"]) && second is { Number: 3, Photos: 1, Fetched: 1 });
        Check(RecentPhotos.PassDelays.Length == 3 && RecentPhotos.PassDelays[0] == TimeSpan.Zero);
        Console.WriteLine("PASS Recent photos: each picture is tried once a launch, and a fresh install's later passes prepare rows as they arrive");
    }

    private static ChatSummary Chat(string id, DateTimeOffset at) => new(id, "account", "Synthetic", "Network", "single", at, 0,
        false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1);

    private static MessageAttachment Photo(string id) => new(id + ".jpg", "img", "image/jpeg", 100, false, false, false, Id: id);

    private static ChatMessage Message(string id, DateTimeOffset at, params MessageAttachment[] attachments) =>
        new(id, "chat", "sender", "Sender", at, at.ToUnixTimeMilliseconds().ToString(), null, "text", false, false, false, null, null,
            attachments, [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Check(bool value, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Recent photo assertion failed at RecentPhotoChecks.cs:{line}");
    }
}
