using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// Someone's first message in an SMS group can open a conversation of its own while it downloads and move to the group a
// second later. The events below are the server log's own sequences, replayed through the backend: that placeholder
// never reaches a client; a picture from someone new, which finished where it began, reaches them in order once it is
// whole; one that never settles is let out at the limit; and a placeholder already shown is taken back when its message
// moves.
internal static class GooglePlaceholderChecks
{
    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at GooglePlaceholderChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // The helpers that make each backend connected, closed once every check has run.
    private static readonly List<HelperConnection> StandIns = [];

    public static async Task RunAsync()
    {
        try { await RunChecksAsync(); }
        finally { foreach (var standIn in StandIns) await standIn.DisposeAsync(); StandIns.Clear(); }
    }

    private static async Task RunChecksAsync()
    {
        var folder = Path.Combine(HarnessIsolation.DataRoot, "google-placeholder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using var backend = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(folder, "archive.db"), new Protector())),
            new NoTokens(), new PrivateState(new MemoryStore(), new NoTokens()), new Protector());
        backend.ArrivalHoldLimit = TimeSpan.FromMilliseconds(100);
        var now = DateTimeOffset.UtcNow;

        // The group's placeholder: downloading, the marker, then the same message whole in the group. Only the group
        // hears of it.
        Message(backend, "a1", "stop", "INCOMING_AUTO_DOWNLOADING", now);
        Message(backend, "m1", "stop", "TOMBSTONE_ONE_ON_ONE_SMS_CREATED", now);
        var early = Drain(backend);
        Check(early.Count == 0, "the placeholder was published while it downloaded: " + string.Join(",", early.Select(e => e.Kind + " " + e.ChatId)));
        Message(backend, "a1", "group", "INCOMING_COMPLETE", now, update: true);
        var events = Drain(backend);
        Check(events.Count == 1 && events[0] is { Kind: RealtimeKind.MessageChanged, ChatId: "google-direct:group" }, "only the group hears of the moved message");
        // Fixed: the placeholder's hold limit is real time, and it has to pass before anything may come out.
        await Task.Delay(300);
        Check(Drain(backend).Count == 0, "the discarded placeholder came out at the limit");
        CheckDropped(backend, "stop");

        // A picture from someone new: held while it downloads, then everything in order once it is whole.
        Message(backend, "b1", "new", "INCOMING_AUTO_DOWNLOADING", now);
        Message(backend, "m2", "new", "TOMBSTONE_ONE_ON_ONE_SMS_CREATED", now);
        Chat(backend, "new", now);
        Check(Drain(backend).Count == 0, "the new conversation was published before its picture was whole");
        Message(backend, "b1", "new", "INCOMING_COMPLETE", now, update: true);
        events = Drain(backend);
        Check(events.Count == 4 && events.All(e => e.ChatId == "google-direct:new") &&
            events.Select(e => e.Kind).SequenceEqual([RealtimeKind.MessageChanged, RealtimeKind.MessageChanged, RealtimeKind.ChatChanged, RealtimeKind.MessageChanged]),
            "the held conversation was not released whole and in order");
        Check(events[0].IsNewMessage == true, "the released first message lost its new-message mark, so it would not notify");

        // One that never settles is let out at the limit; a plain text from someone new is never held.
        Message(backend, "c1", "slow", "INCOMING_AUTO_DOWNLOADING", now);
        Check(Drain(backend).Count == 0);
        // Fixed: the placeholder's hold limit is real time, and it has to run out.
        await Task.Delay(300);
        Check(Drain(backend).Count == 1, "an unsettled conversation was never let out");
        Message(backend, "d1", "text", "INCOMING_COMPLETE", now);
        Check(Drain(backend).Count == 1, "a whole first message was held");

        // A placeholder the clients already saw (the hold had run out) is taken back when its message moves.
        Message(backend, "e1", "late", "INCOMING_AUTO_DOWNLOADING", now);
        // Fixed: the placeholder's hold limit is real time, and it has to run out.
        await Task.Delay(300);
        Check(Drain(backend).Count == 1);
        Message(backend, "e1", "group", "INCOMING_COMPLETE", now, update: true);
        events = Drain(backend);
        Check(events.Any(e => e is { Kind: RealtimeKind.ChatDeleted, ChatId: "google-direct:late" }), "a placeholder already shown was not taken back");
        Console.WriteLine("PASS A Google group message's first stop in a conversation of its own never reaches a client; a new conversation is held until its first message is whole, at most a limit");
        await NothingSentToOneGoneAsync(folder);
        await ConsoleHistoryLeavesGoneOutAsync(folder);
    }

    // The console's history leaves out conversations search would not show before counting to its limit, or a deleted
    // conversation's newer messages would take the whole limit and the span would come back empty.
    private static async Task ConsoleHistoryLeavesGoneOutAsync(string folder)
    {
        var archive = new GoogleArchive(new MessageArchive(Path.Combine(folder, "console.db"), new Protector()));
        const string Account = "console-history";
        Check(await archive.LoadAsync(Account), "the archive did not load");
        using var backend = NewBackend(archive);
        var now = DateTimeOffset.UtcNow;
        archive.RememberChats(Account, [new GoogleChat("kept", "Someone", [], "", now, false, false)]);
        archive.RememberMessages(Account, [
            new("k1", "kept", "p", "older one", now.AddMinutes(-30), "INCOMING_COMPLETE"),
            new("k2", "kept", "p", "older two", now.AddMinutes(-20), "INCOMING_COMPLETE"),
            new("g1", "gone", "p", "newer one", now.AddMinutes(-10), "INCOMING_COMPLETE"),
            new("g2", "gone", "p", "newer two", now.AddMinutes(-5), "INCOMING_COMPLETE")]);
        var items = await backend.RecentAsync(now.AddHours(-1), now.AddMinutes(1), 2, CancellationToken.None);
        Check(items.Count == 2 && items.All(item => item.Chat.Id == "google-direct:kept"), $"the console's history counted a deleted conversation: {items.Count}");
        Check((await backend.RecentAsync(now.AddHours(-1), now.AddMinutes(1), 1, CancellationToken.None)).Count == 1, "the limit was not kept");
        await archive.FlushAsync();
        Console.WriteLine("PASS The console's Google history leaves deleted conversations out before it counts to its limit");
    }

    // The notification of a first stop already shown, replied to after the message moved to its group, must not reach
    // the one person who wrote instead of the group. Each send is refused as certainly not sent, before the phone is
    // asked, and nothing is redirected.
    private static async Task NothingSentToOneGoneAsync(string folder)
    {
        var archive = new GoogleArchive(new MessageArchive(Path.Combine(folder, "gone.db"), new Protector()));
        Check(await archive.LoadAsync(NotificationIdentity.ProfileOf(Tokens.Key)!), "the archive did not load");
        using var backend = NewBackend(archive);
        var now = DateTimeOffset.UtcNow;
        const string Stop = "google-direct:first-stop", Other = "google-direct:someone-else";
        Writable(backend, "first-stop", now);
        Writable(backend, "someone-else", now);
        Message(backend, "f1", "first-stop", "INCOMING_AUTO_DOWNLOADING", now);
        Check((await backend.GetSendPermissionAsync(Stop)).Allowed, "a conversation in the list could not be sent to");
        Message(backend, "f1", "the-group", "INCOMING_COMPLETE", now, update: true);

        Check(await backend.GetSendPermissionAsync(Stop) is { Allowed: false, Reason.Text.Length: > 0 }, "a dropped placeholder could be sent to");
        await NotSent(backend.SendTextAsync(Stop, "words"), "a text");
        var quote = await Refused(backend.ReplyAsync(Stop, "google-direct:f1", "words"));
        Check(!quote.OutcomeUnknown, "a quoted reply's refusal was not certain");
        var file = new AttachmentFile("a.jpg", "image/jpeg", 3, _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3])));
        await NotSent(new GoogleMediaBackend(backend, new NoTokens(), new MediaDiskCache(Path.Combine(folder, "gone-media"), new Protector())).SendAsync(Stop, file), "a file");
        Check((await backend.GetSendPermissionAsync(Other)).Allowed, "another conversation stopped being sendable");

        // Google describing it again does not bring it back, where it would sit in the list refusing every send.
        Drain(backend);
        Writable(backend, "first-stop", now);
        Check(Drain(backend).Count == 0, "a dropped placeholder came back to the clients on its description");
        Check(await backend.GetSendPermissionAsync(Stop) is { Allowed: false }, "a description let the placeholder back in");

        // The server restarts each night, and the notification stays. Nothing is in memory, and the saved rows have not
        // been read: the first ask waits for them.
        await archive.FlushAsync();
        var fresh = new GoogleArchive(new MessageArchive(Path.Combine(folder, "gone.db"), new Protector()));
        using (var restarted = NewBackend(fresh, new Tokens()))
        {
            Check(fresh.Chat("first-stop") is null, "the fresh archive had read its rows already, so this proves nothing");
            await NotSent(restarted.SendTextAsync(Stop, "words"), "a text after a restart");
            Check(await restarted.GetSendPermissionAsync(Stop) is { Allowed: false }, "a restart forgot the conversation had left the list");
            Check((await restarted.GetSendPermissionAsync(Other)).Allowed, "a restart stopped another conversation being sendable");

            // Dropped with only its saved row here, which must say so for the next restart.
            Message(restarted, "o1", "someone-else", "INCOMING_AUTO_DOWNLOADING", now);
            Message(restarted, "o1", "the-group", "INCOMING_COMPLETE", now, update: true);
            Check(fresh.Chat("someone-else") is { Hidden: true }, "a placeholder with only a saved row left it saying it was still listed");
        }

        // The same person's next group message stops there too, and it stays refused while it downloads or retries.
        // Their own text there makes it real.
        foreach (var unfinished in new[] { "INCOMING_AUTO_DOWNLOADING", "INCOMING_RETRYING_AUTO_DOWNLOAD", "INCOMING_RETRYING_MANUAL_DOWNLOAD", "INCOMING_YET_TO_MANUAL_DOWNLOAD", "INCOMING_DOWNLOAD_FAILED", "OUTGOING_DRAFT", "TOMBSTONE_ONE_ON_ONE_SMS_CREATED" })
        {
            Message(backend, "f2" + unfinished, "first-stop", unfinished, now);
            Check(await backend.GetSendPermissionAsync(Stop) is { Allowed: false }, $"{unfinished} let the placeholder back in");
        }
        Message(backend, "f3", "first-stop", "INCOMING_COMPLETE", now);
        Check((await backend.GetSendPermissionAsync(Stop)).Allowed, "someone writing in their own conversation left it refused");
        Console.WriteLine("PASS A Google conversation that left the list takes no text, quoted reply or file, through a restart too, and never redirects; a real message there lets it back in");

        // Search older Google Messages: saved where the backend reads it at its next start. On a server, a choice saved
        // only on the PC that set it would let the download come back on.
        var port = new GoogleMessagesAccountPort(backend, new GoogleMediaBackend(backend, new NoTokens(), new MediaDiskCache(Path.Combine(folder, "port-media"), new Protector())));
        await port.SetHistoryIndexingAsync(false);
        Check(!SearchIndexPreference.Load(), "the choice was not saved where the backend reads it");
        await port.SetHistoryIndexingAsync(true);
        Check(SearchIndexPreference.Load());

        // A list asked for during a refresh behind it is answered from the held list, not after the phone's 6 s: the
        // launch's second caller, each time.
        var type = typeof(GoogleMessagesBackend);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var connection = (int)type.GetField("connectionNumber", flags)!.GetValue(backend)!;
        var limit = (int)type.GetField("chatLimit", flags)!.GetValue(backend)!;
        type.GetField("lastList", flags)!.SetValue(backend, Activator.CreateInstance(type.GetNestedType("ListHeld", BindingFlags.NonPublic)!,
            connection, limit, System.Diagnostics.Stopwatch.GetTimestamp(), new[] { "someone-else" }, new HashSet<string>(StringComparer.Ordinal) { "someone-else" }, null));
        var gate = (SemaphoreSlim)type.GetField("directoryGate", flags)!.GetValue(backend)!;
        await gate.WaitAsync();
        type.GetField("refreshingList", flags)!.SetValue(backend, 1);
        try
        {
            var answer = await Within(backend.GetChatsAsync());
            Check(answer.Items.Any(chat => chat.Id == Other), "the held list did not answer");
        }
        finally { gate.Release(); type.GetField("refreshingList", flags)!.SetValue(backend, 0); }
        Console.WriteLine("PASS A Google list asked for during a refresh behind it is answered at once from the held one; the search download's choice is saved where its backend reads it");

        // A reset empties the conversations, so the held list goes with them: answered over nothing, the read that
        // follows a reset would show no Google conversation at all until a later one.
        Check(type.GetField("lastList", flags)!.GetValue(backend) is not null
            && ((System.Collections.ICollection)type.GetField("chatWritten", flags)!.GetValue(backend)!).Count > 0, "nothing held before the reset");
        await backend.ResetLocalAsync("placeholder-profile");
        Check(type.GetField("lastList", flags)!.GetValue(backend) is null, "the reset kept the held list");
        Check(((System.Collections.ICollection)type.GetField("chatWritten", flags)!.GetValue(backend)!).Count == 0, "the reset kept the write times");
        Console.WriteLine("PASS A Google reset drops the held whole list, so the next list is read from the phone instead of answered empty");

        await IndexAfterFailedLoadAsync(folder);
    }

    // History indexing retries the archive: a load that fails does not end the run, or the crawl would stay off until
    // the next reconnect (on a server, days), even though the archive itself would load again. Nothing else asks for
    // the archive here, so only the run's own retry loads it.
    private static async Task IndexAfterFailedLoadAsync(string folder)
    {
        var flaky = new FlakyProtector(new Protector()) { Failing = true };
        var archive = new GoogleArchive(new MessageArchive(Path.Combine(folder, "index-retry.db"), flaky)) { LoadRetryAfter = TimeSpan.FromMilliseconds(50) };
        using var backend = NewBackend(archive, new Tokens());
        try
        {
            backend.HistoryIndexingEnabled = true;
            var running = typeof(GoogleMessagesBackend).GetProperty("IsIndexing", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await Until(() => flaky.Refused, "the first load being refused");
            Check(flaky.Refused && !archive.IsLoaded, "the first load did not fail");
            flaky.Failing = false;
            await Until(() => archive.IsLoaded, "the archive loading again");
            Check(archive.IsLoaded && (bool)running.GetValue(backend)!, "indexing gave up on the archive after one failed load");
        }
        finally { backend.HistoryIndexingEnabled = false; }
        Console.WriteLine("PASS Google history indexing asks for the archive again after a load that failed, instead of staying off until a reconnect");
    }

    // Refuses while Failing, as a key store that cannot be reached for a moment does.
    private sealed class FlakyProtector(IStateProtector inner) : IStateProtector
    {
        public volatile bool Failing;
        public volatile bool Refused;
        public Task<byte[]> ProtectAsync(byte[] value) => Failing ? Refuse() : inner.ProtectAsync(value);
        public Task<byte[]> UnprotectAsync(byte[] value) => Failing ? Refuse() : inner.UnprotectAsync(value);
        private Task<byte[]> Refuse() { Refused = true; throw new System.Security.Cryptography.CryptographicException("unavailable"); }
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public const string Key = "placeholder-check";
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(Key);
    }

    private static GoogleMessagesBackend NewBackend(GoogleArchive archive, IAccessTokenStore? tokens = null)
    {
        var backend = new GoogleMessagesBackend(archive, tokens ?? new NoTokens(), new PrivateState(new MemoryStore(), new NoTokens()), new Protector());
        // Connected as a connect leaves it: a current helper, marked ready. The stand-in refuses whatever it is asked,
        // so a send that went ahead fails as some other failure than the refusal these checks look for.
        var standIn = HelperConnection.Over(new FakeHelperProcess((_, _, _) => throw new InvalidOperationException("unexpected_response")), "gmessages-helper");
        StandIns.Add(standIn);
        backend.Helper.Adopt(standIn, default);
        Check(backend.Helper.MarkReady(standIn), "the stand-in did not connect the backend");
        return backend;
    }

    private static void Writable(GoogleMessagesBackend backend, string id, DateTimeOffset at) =>
        Receive(backend, "chat", JsonSerializer.Serialize(new { id, title = "Someone", participants = Array.Empty<object>(), preview = "", at, unread = false, group = false, readOnly = false, outgoingId = "me" }));

    private static async Task NotSent(Task<SendReceipt> send, string what)
    {
        var refused = await Refused(send);
        Check(!refused.OutcomeUnknown && refused.Message.Contains("isn't in your list", StringComparison.Ordinal), $"{what} was not refused as gone: {refused.Message}");
    }

    private static async Task<SendException> Refused(Task<SendReceipt> send)
    {
        try { await send; }
        catch (SendException refused) { return refused; }
        throw new Exception("Assertion failed at GooglePlaceholderChecks: a send to a conversation gone from the list went ahead");
    }

    // Asked for again (a client late to the event), a dropped placeholder is refused before the phone is asked.
    private static void CheckDropped(GoogleMessagesBackend backend, string chatId) =>
        Check((bool)typeof(GoogleMessagesBackend).GetMethod("IsPlaceholder", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(backend, ["google-direct:" + chatId])!, "a dropped placeholder could be asked for again");

    private static void Message(GoogleMessagesBackend backend, string id, string chatId, string status, DateTimeOffset at, bool update = false) =>
        Receive(backend, update ? "messageUpdate" : "message", JsonSerializer.Serialize(new { id, chatId, sender = "p", text = "", at, status }));

    private static void Chat(GoogleMessagesBackend backend, string id, DateTimeOffset at) =>
        Receive(backend, "chat", JsonSerializer.Serialize(new { id, title = "Someone", participants = Array.Empty<object>(), preview = "", at, unread = true, group = false }));

    private static void Receive(GoogleMessagesBackend backend, string kind, string json)
    {
        using var document = JsonDocument.Parse(json);
        typeof(GoogleMessagesBackend).GetMethod("Receive", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(backend, [backend.Helper.Current, kind, document.RootElement]);
    }

    private static List<RealtimeEvent> Drain(GoogleMessagesBackend backend)
    {
        var channel = (Channel<RealtimeEvent>)typeof(GoogleMessagesBackend).GetField("realtime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(backend)!;
        var list = new List<RealtimeEvent>();
        while (channel.Reader.TryRead(out var evt)) list.Add(evt);
        return list;
    }

    private sealed class Protector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(Encoding.UTF8.GetBytes("P:" + Convert.ToBase64String(value)));
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(Convert.FromBase64String(Encoding.UTF8.GetString(value)[2..]));
    }

    private sealed class NoTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(null);
    }

    private sealed class MemoryStore : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> rows = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(rows.TryGetValue(key, out var value) ? value : null);
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { rows[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { rows.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([.. rows.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }
}
