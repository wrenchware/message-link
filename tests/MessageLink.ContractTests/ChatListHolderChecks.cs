using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MessageLink.App.Services;

// The conversation list Instagram and Messenger hold whole. The list saved last time stands in until a helper reads
// one, and a helper's list is never replaced by the saved one: not when it arrives during the saved list's read, not
// during its parse, not after. Each case holds the saved list's read at the moment under test.
internal static class ChatListHolderChecks
{
    public static async Task RunAsync()
    {
        await SeedsWhenNothingArrived();
        await TakenDuringTheRead();
        await TakenDuringTheParse();
        await NoSeedAfterATake();
        await CallersShareOneRead();
        await ForgottenDuringTheRead();
        await SavesKeepTheNewest();
        Freshness();
    }

    private sealed record Row(string Id);

    private static byte[] Saved(params string[] ids) => JsonSerializer.SerializeToUtf8Bytes(ids.Select(id => new Row(id)).ToArray());

    private static string[] Ids(ChatListHolder<Row> holder) => [.. holder.Chats.Select(row => row.Id)];

    private static async Task SeedsWhenNothingArrived()
    {
        var told = 0;
        var holder = new ChatListHolder<Row>(() => Task.FromResult<byte[]?>(Saved("saved")), _ => Task.CompletedTask, new(), seeded: _ => told++);
        await Within(holder.SeedAsync());
        await Within(holder.SeedAsync());
        Check(Ids(holder).SequenceEqual(["saved"]) && told == 1);
        // A saved list that can't be read, or none at all, leaves the list as it was.
        var broken = new ChatListHolder<Row>(() => Task.FromResult<byte[]?>(Encoding.UTF8.GetBytes("not json")), _ => Task.CompletedTask, new());
        await Within(broken.SeedAsync());
        var failing = new ChatListHolder<Row>(() => throw new IOException("synthetic"), _ => Task.CompletedTask, new());
        await Within(failing.SeedAsync());
        var none = new ChatListHolder<Row>(() => Task.FromResult<byte[]?>(null), _ => Task.CompletedTask, new());
        await Within(none.SeedAsync());
        Check(broken.Chats.Length == 0 && failing.Chats.Length == 0 && none.Chats.Length == 0);
        Console.WriteLine("PASS The conversation list takes the saved one, once, when no helper has read one");
    }

    private static async Task TakenDuringTheRead()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var told = 0;
        var holder = new ChatListHolder<Row>(async () => { reading.SetResult(); await release.Task; return Saved("saved"); },
            _ => Task.CompletedTask, new(), seeded: _ => told++);
        var seed = holder.SeedAsync();
        await Within(reading.Task);
        holder.Take([new("fresh")]);
        release.SetResult();
        await Within(seed);
        Check(Ids(holder).SequenceEqual(["fresh"]) && told == 0);
        Console.WriteLine("PASS A helper's list taken while the saved list is read is the one kept");
    }

    // The parse itself sets the list, through a converter that runs as the saved rows are read: the narrowest window,
    // after the saved bytes are in hand and before they are a list.
    private static async Task TakenDuringTheParse()
    {
        ChatListHolder<Row>? holder = null;
        var json = new JsonSerializerOptions();
        json.Converters.Add(new Interrupting(() => holder!.Take([new("fresh")])));
        holder = new(() => Task.FromResult<byte[]?>(Saved("saved")), _ => Task.CompletedTask, json);
        await Within(holder.SeedAsync());
        Check(Ids(holder).SequenceEqual(["fresh"]));
        Console.WriteLine("PASS A helper's list taken while the saved list is parsed is the one kept");
    }

    private static async Task NoSeedAfterATake()
    {
        var reads = 0;
        var holder = new ChatListHolder<Row>(() => { reads++; return Task.FromResult<byte[]?>(Saved("saved")); }, _ => Task.CompletedTask, new());
        holder.Take([new("fresh")]);
        await Within(holder.SeedAsync());
        // A change to one conversation counts as newer too.
        var changed = new ChatListHolder<Row>(() => { reads++; return Task.FromResult<byte[]?>(Saved("saved")); }, _ => Task.CompletedTask, new());
        changed.Update(held => [.. held, new("created")]);
        await Within(changed.SeedAsync());
        Check(reads == 0 && Ids(holder).SequenceEqual(["fresh"]) && Ids(changed).SequenceEqual(["created"]));
        Console.WriteLine("PASS Once a helper has read the list, the saved one is not read again");
    }

    // A second reader arriving while the saved list is read waits for that read rather than mapping the list empty.
    private static async Task CallersShareOneRead()
    {
        var reads = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new ChatListHolder<Row>(async () => { Interlocked.Increment(ref reads); await release.Task; return Saved("saved"); },
            _ => Task.CompletedTask, new());
        var first = holder.SeedAsync();
        var second = holder.SeedAsync();
        Check(!second.IsCompleted);
        release.SetResult();
        await Within(Task.WhenAll(first, second));
        Check(reads == 1 && Ids(holder).SequenceEqual(["saved"]));
        Console.WriteLine("PASS Every reader waits for the one read of the saved list");
    }

    // Signed out while the saved list is read: the old account's list is not taken. Nor is any saved list after it in
    // this run: a save still writing as the sign-out deleted the file can put the old account's list back, and the next
    // account's sign-in saves its session before its helper reads a list.
    private static async Task ForgottenDuringTheRead()
    {
        var reads = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new ChatListHolder<Row>(async () =>
        {
            if (Interlocked.Increment(ref reads) == 1) { await release.Task; return Saved("old"); }
            return Saved("left behind");
        }, _ => Task.CompletedTask, new());
        var seed = holder.SeedAsync();
        holder.Forget();
        release.SetResult();
        await Within(seed);
        Check(holder.Chats.Length == 0);
        await Within(holder.SeedAsync());
        Check(reads == 1 && holder.Chats.Length == 0);
        // The same after a sign-out that came once the saved list was taken.
        var taken = new ChatListHolder<Row>(() => Task.FromResult<byte[]?>(Saved("old")), _ => Task.CompletedTask, new());
        await Within(taken.SeedAsync());
        taken.Forget();
        await Within(taken.SeedAsync());
        Check(taken.Chats.Length == 0);
        Console.WriteLine("PASS After a sign-out no saved list stands in for the rest of the run");
    }

    // Saves run one at a time, each writing the list as it stands when its turn comes, as stored.
    private static async Task SavesKeepTheNewest()
    {
        var written = new List<string>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new ChatListHolder<Row>(() => Task.FromResult<byte[]?>(null), async plain =>
        {
            lock (written) written.Add(Encoding.UTF8.GetString(plain));
            first.TrySetResult();
            await release.Task;
        }, new(), list => [.. list.Select(row => row with { Id = row.Id + "-stored" })]);
        holder.Take([new("one")]);
        var saving = holder.SaveAsync();
        await Within(first.Task);
        holder.Take([new("two")]);
        var next = holder.SaveAsync();
        Check(written.Count == 1);
        release.SetResult();
        await Within(Task.WhenAll(saving, next));
        Check(written.Count == 2 && written[^1].Contains("two-stored", StringComparison.Ordinal) && Ids(holder).SequenceEqual(["two"]));
        // A save that fails leaves the list working from memory.
        var failing = new ChatListHolder<Row>(() => Task.FromResult<byte[]?>(null), _ => throw new IOException("synthetic"), new());
        failing.Take([new("kept")]);
        await Within(failing.SaveAsync());
        Check(Ids(failing).SequenceEqual(["kept"]));
        Console.WriteLine("PASS Saves of the conversation list run one at a time and leave the newest list");
    }

    private static void Freshness()
    {
        var holder = new ChatListHolder<Row>(() => Task.FromResult<byte[]?>(null), _ => Task.CompletedTask, new());
        Check(!holder.ReadWithin(TimeSpan.FromMinutes(1)));
        holder.Take([new("fresh")]);
        Check(holder.ReadWithin(TimeSpan.FromMinutes(1)));
        holder.MarkStale();
        Check(!holder.ReadWithin(TimeSpan.FromMinutes(1)));
        // A change to one conversation is not a read of the whole list.
        holder.Update(held => [.. held, new("created")]);
        Check(!holder.ReadWithin(TimeSpan.FromMinutes(1)) && !holder.ChatReadWithin("created", TimeSpan.FromMinutes(1)));
        // A single-chat read marks only that conversation fresh without marking the whole list fresh.
        var stamp = holder.FreshnessStamp;
        holder.Update(held => held, readChatId: "created", readStamp: stamp);
        Check(!holder.ReadWithin(TimeSpan.FromMinutes(1)));
        Check(holder.ChatReadWithin("created", TimeSpan.FromMinutes(1)) && !holder.ChatReadWithin("other", TimeSpan.FromMinutes(1)));
        Check(!holder.ChatReadWithin("created", TimeSpan.Zero));
        // MarkStale clears per-chat freshness and prevents an earlier in-flight read from re-stamping it fresh.
        holder.MarkStale();
        Check(!holder.ChatReadWithin("created", TimeSpan.FromMinutes(1)));
        holder.Update(held => held, readChatId: "created", readStamp: stamp);
        Check(!holder.ChatReadWithin("created", TimeSpan.FromMinutes(1)));
        // A fresh stamp works again, and Forget clears it.
        holder.Update(held => held, readChatId: "created", readStamp: holder.FreshnessStamp);
        Check(holder.ChatReadWithin("created", TimeSpan.FromMinutes(1)));
        holder.Forget();
        Check(!holder.ChatReadWithin("created", TimeSpan.FromMinutes(1)));
        // A whole-list read covers every chat and replaces earlier per-chat stamps.
        holder.Take([new("fresh")]);
        Check(holder.ChatReadWithin("fresh", TimeSpan.FromMinutes(1)) && holder.ChatReadWithin("other", TimeSpan.FromMinutes(1)));
        Console.WriteLine("PASS The conversation list counts as fresh only after a helper's whole read, and per-chat freshness covers only the read chat until cleared");
    }

    // Reads a row as the default would, after running `during` once.
    private sealed class Interrupting(Action during) : JsonConverter<Row>
    {
        private Action? pending = during;
        public override Row Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            Interlocked.Exchange(ref pending, null)?.Invoke();
            string? id = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("Id") && reader.Read()) id = reader.GetString();
            return new(id ?? "");
        }
        public override void Write(Utf8JsonWriter writer, Row value, JsonSerializerOptions options) => throw new NotSupportedException();
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string expression = "")
    {
        if (!value) throw new Exception("Chat list holder assertion failed: " + expression);
    }
}
