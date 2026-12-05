using System.Text.Json;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;

// Three ways Instagram's writes could reach the wrong place or twice, none of which may be tried against the real
// account: a file sent while another is being staged, a first message offered again after it was sent, and a reaction,
// edit or removal reported as refused when it may have gone. A fake helper with the real one's single staging buffer
// stands in for the process; nothing here starts a helper or contacts Instagram.
internal static class InstagramSendSafetyChecks
{
    private const string Account = "instagram:acct";

    public static async Task RunAsync()
    {
        await ConcurrentFilesAsync();
        await TurnIsGivenBackAsync();
        await EveryStagingCallerUsesTheTurnAsync();
        await FirstMessageIsNeverOfferedTwiceAsync();
        await GroupIsNeverCreatedTwiceAsync();
        DoneCrossesTheProtocol();
        ChangeClassification();
        await ChangesReachTheViewModelAsync();
    }

    // ---- 1. Files
    // ------------------------------------------------------------------------------------------------------

    // The helper's staging as sendmedia.go has it: one buffer, reset by a chunk at offset zero, consumed by the send.
    private sealed class FakeHelper
    {
        private readonly object gate = new();
        private byte[] upload = [];
        public List<(string Chat, byte[] Bytes)> Sent { get; } = [];
        public Func<string, Task>? Pause { get; set; }

        public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            // Every call yields, so two unserialised transfers would interleave here as they would across the pipe.
            await Task.Delay(1, token);
            if (Pause is { } pause) await pause(method);
            var json = JsonSerializer.SerializeToElement(parameters);
            lock (gate)
            {
                if (method == "ui.mediaStage")
                {
                    var offset = json.GetProperty("offset").GetInt32();
                    if (offset == 0) upload = [];
                    if (offset != upload.Length) throw new InvalidOperationException("invalid_params");
                    upload = [.. upload, .. json.GetProperty("data").GetBytesFromBase64()];
                    return JsonSerializer.SerializeToElement(new { next = upload.Length });
                }
                var file = upload;
                upload = [];
                if (file.Length == 0) throw new InvalidOperationException("no_media_staged");
                Sent.Add((json.GetProperty("chatId").GetString()!, file));
                return JsonSerializer.SerializeToElement(new { id = "m" + Sent.Count });
            }
        }
    }

    private static byte[] Bytes(byte fill, int length) => Enumerable.Repeat(fill, length).ToArray();

    private static Task<JsonElement> Transfer(SemaphoreSlim turn, FakeHelper helper, string chat, byte[] bytes, CancellationToken token = default) =>
        InstagramMediaTransfer.RunAsync(turn, helper.CallAsync, new MemoryStream(bytes), 1000, new { chatId = chat, name = "f", mime = "image/png", voice = false }, token);

    private static async Task ConcurrentFilesAsync()
    {
        // Without a shared turn the fake does what the real helper would: one file is sent holding the other's bytes.
        // If this control passed with the turn in place the check below would prove nothing.
        var unguarded = new FakeHelper();
        var sizes = new[] { 5000, 3000, 7000, 2500 };
        var tasks = sizes.Select((size, index) => Transfer(new SemaphoreSlim(1, 1), unguarded, "chat" + index, Bytes((byte)(index + 1), size)));
        var mixed = false;
        try { await Task.WhenAll(tasks.ToArray()); } catch (InvalidOperationException) { mixed = true; }
        mixed |= unguarded.Sent.Any(sent => { var index = int.Parse(sent.Chat[4..]); return sent.Bytes.Length != sizes[index] || sent.Bytes.Any(value => value != index + 1); });
        Check(mixed);

        var turn = new SemaphoreSlim(1, 1);
        var helper = new FakeHelper();
        await Task.WhenAll(sizes.Select((size, index) => Transfer(turn, helper, "chat" + index, Bytes((byte)(index + 1), size))));
        Check(helper.Sent.Count == sizes.Length);
        for (var index = 0; index < sizes.Length; index++)
        {
            var sent = helper.Sent.Single(item => item.Chat == "chat" + index);
            Check(sent.Bytes.Length == sizes[index] && sent.Bytes.All(value => value == index + 1));
        }
        Console.WriteLine("PASS Concurrent Instagram file sends each deliver their own bytes to their own conversation (and the same fake mixes them up without the turn)");
    }

    private static async Task TurnIsGivenBackAsync()
    {
        var turn = new SemaphoreSlim(1, 1);
        var helper = new FakeHelper();

        // A failure while staging or sending gives the turn back, so the next file is not stuck behind it.
        var fail = true;
        helper.Pause = method => fail && method == "ui.sendMedia" ? throw new InvalidOperationException("upload_failed") : Task.CompletedTask;
        try { await Transfer(turn, helper, "a", Bytes(1, 10)); throw new Exception("expected a failure"); } catch (InvalidOperationException) { }
        Check(turn.CurrentCount == 1);
        fail = false;
        await Transfer(turn, helper, "b", Bytes(2, 10));
        Check(helper.Sent.Single() is { Chat: "b" } only && only.Bytes.All(value => value == 2));

        // An empty file is refused before anything is sent, and also gives the turn back.
        try { await Transfer(turn, helper, "c", []); throw new Exception("expected a refusal"); } catch (MessageLink.Core.Backend.BackendException) { }
        Check(turn.CurrentCount == 1 && helper.Sent.Count == 1);

        // A transfer cancelled while it waits never starts and never takes the turn.
        var gate = new TaskCompletionSource();
        helper.Pause = method => method == "ui.mediaStage" ? gate.Task : Task.CompletedTask;
        var holder = Transfer(turn, helper, "d", Bytes(4, 10));
        while (turn.CurrentCount != 0) await Task.Yield();
        using var cancel = new CancellationTokenSource();
        var waiting = Transfer(turn, helper, "e", Bytes(5, 10), cancel.Token);
        cancel.Cancel();
        try { await waiting; throw new Exception("expected a cancellation"); } catch (OperationCanceledException) { }
        gate.SetResult();
        await holder;
        Check(turn.CurrentCount == 1 && helper.Sent.Select(item => item.Chat).SequenceEqual(["b", "d"]));
        Console.WriteLine("PASS A failed, refused or cancelled file transfer gives the turn back and a waiting one that is cancelled never starts");
    }

    private static Task EveryStagingCallerUsesTheTurnAsync()
    {
        // The app stages in exactly one place, and the backend reaches it only through the turn. A second caller of
        // ui.mediaStage or ui.sendMedia would be a path the lock does not cover.
        var folder = Path.Combine(RepositoryRoot(), "src", "MessageLink.Backends", "Services", "Instagram");
        var callers = Directory.EnumerateFiles(folder, "*.cs")
            .Where(path => File.ReadAllText(path).Contains("\"ui.mediaStage\"", StringComparison.Ordinal) || File.ReadAllText(path).Contains("\"ui.sendMedia\"", StringComparison.Ordinal))
            .Select(Path.GetFileName).ToArray();
        Check(callers.SequenceEqual(["InstagramMediaTransfer.cs"]));
        var backend = File.ReadAllText(Path.Combine(folder, "InstagramBackend.cs"));
        Check(backend.Contains("InstagramMediaTransfer.RunAsync(mediaTurn", StringComparison.Ordinal));
        // Voice notes and every other attachment arrive through SendAsync(AttachmentFile); Instagram has no batch send.
        Check(!File.ReadAllText(Path.Combine(folder, "InstagramBackend.cs")).Contains("IAttachmentBatchBackend", StringComparison.Ordinal));
        Console.WriteLine("PASS Instagram stages and sends a file in one place, and the backend reaches it only through the shared turn");
        return Task.CompletedTask;
    }

    // ---- 2. First message and group
    // -------------------------------------------------------------------------------------

    private const string SentSentence = "Your message was sent. Instagram has not described the new conversation yet — refresh Instagram and it will appear.";
    private const string CreatedSentence = "The group was created. Instagram has not described it yet — refresh Instagram and it will appear.";

    private sealed class Starter(SendException afterSending) : IContactBackend, IFirstMessageStarter, IGroupBackend
    {
        public int Sends, Creates, Opens;
        public List<ContactPerson> People { get; } = [];
        public int MaxFirstMessageLength => 100;
        public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ContactOptions(true, true, "Search."));
        public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ContactPerson>>([.. People]);
        public Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default)
        { Opens++; throw new FirstMessageRequiredException($"You have no conversation yet. Write the first message."); }
        public Task<ChatSummary> StartDirectWithMessageAsync(ContactPerson contact, string text, CancellationToken cancellationToken = default)
        { Sends++; throw afterSending; }
        public Task<GroupOptions> GetGroupOptionsAsync(string accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GroupOptions(true, $"Add people.", Maximum: 10, NameAllowed: true));
        public Task<ChatSummary> CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken cancellationToken = default)
        { Creates++; throw afterSending; }
    }

    private sealed class NoTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(null);
    }

    private static ContactPerson Person(string id, string name) => new(Account, id, name, null, null, null, false);

    private static async Task<NewChatViewModel> PaneAsync(Starter backend)
    {
        var model = new NewChatViewModel(backend, new NoTokens(), backend, () => []);
        model.SetAvailableAccounts([new(Account, "Instagram", "Instagram", "Connected", "", "instagram")]);
        await model.SelectAllServicesAsync();
        await model.SearchLocalAsync("ann");
        return model;
    }

    private static async Task FirstMessageIsNeverOfferedTwiceAsync()
    {
        foreach (var done in new[] { true, false })
        {
            var backend = new Starter(new SendException(false, Sentence.Of(SentSentence)) { Done = done });
            var ann = Person("1", "Ann");
            backend.People.Add(ann);
            var model = await PaneAsync(backend);
            Check(model.AddRecipient(ann));
            await model.StartAsync(ann, false);
            Check(model.NeedsFirstMessage == ann && model.CanSendFirstMessage(ann, "hello"));
            // In UTF-8 bytes: 26 emoji are 104 bytes in 52 UTF-16 units, over the starter's 100; 25 are 100.
            Check(!model.CanSendFirstMessage(ann, string.Concat(Enumerable.Repeat("😀", 26))) && model.CanSendFirstMessage(ann, string.Concat(Enumerable.Repeat("😀", 25))));
            // Trimmed, as it is sent; and too long says so, since the box's own cap counts UTF-16 units.
            Check(model.CanSendFirstMessage(ann, string.Concat(Enumerable.Repeat("😀", 25)) + "  \n") && model.FirstMessageTooLong(ann, string.Concat(Enumerable.Repeat("😀", 25)) + " ") is null);
            Check(model.FirstMessageTooLong(ann, string.Concat(Enumerable.Repeat("😀", 26))) is { } tooLong && tooLong.StartsWith("That message is longer than ", StringComparison.Ordinal) && tooLong.EndsWith(" allows.", StringComparison.Ordinal));

            Check(await model.SendFirstMessageAsync(ann, "hello") is null);
            Check(backend.Sends == 1 && model.Status == SentSentence);
            if (done)
            {
                // Sent, and only the conversation could not be shown: nothing may submit again, whatever is pressed.
                Check(model.Sent && !model.OutcomeUnknown);
                Check(!model.CanSendFirstMessage(ann, "hello") && !model.CanStart(ann));
                Check(await model.SendFirstMessageAsync(ann, "hello") is null && await model.StartAsync(ann, false) is null);
                Check(backend.Sends == 1 && backend.Opens == 1 && model.Status == SentSentence);
            }
            else
            {
                // The control: the same refusal without the flag offers the send again.
                Check(!model.Sent && model.CanSendFirstMessage(ann, "hello"));
            }
        }

        // The other way a send is never offered again: an outcome that is unknown.
        var unknown = new Starter(new SendException(true, $"Instagram did not confirm the message. Check Instagram before sending it again."));
        var bo = Person("2", "Bo");
        unknown.People.Add(bo);
        var held = await PaneAsync(unknown);
        Check(held.AddRecipient(bo));
        await held.StartAsync(bo, false);
        await held.SendFirstMessageAsync(bo, "hello");
        Check(held.OutcomeUnknown && !held.Sent && !held.CanSendFirstMessage(bo, "hello") && unknown.Sends == 1);
        Console.WriteLine("PASS After a first message was sent but its conversation could not be opened, New chat cannot submit again and no second send is made");
    }

    private static async Task GroupIsNeverCreatedTwiceAsync()
    {
        var backend = new Starter(new SendException(false, Sentence.Of(CreatedSentence)) { Done = true });
        var ann = Person("1", "Ann");
        var bo = Person("2", "Bo");
        backend.People.AddRange([ann, bo]);
        var model = await PaneAsync(backend);
        Check(model.AddRecipient(ann) && model.AddRecipient(bo) && model.CanCreateGroup("Friends"));
        Check(await model.CreateGroupAsync("Friends") is null);
        Check(backend.Creates == 1 && model.Status == CreatedSentence && model.Sent);
        Check(!model.CanCreateGroup("Friends") && await model.CreateGroupAsync("Friends") is null && backend.Creates == 1);
        Console.WriteLine("PASS After a group was created but could not be described, New chat cannot create it again");
    }

    private static void DoneCrossesTheProtocol()
    {
        var error = ProtocolErrors.From(new SendException(false, Sentence.Of(SentSentence)) { Done = true });
        Check(error is { Code: ProtocolErrorCodes.SendFailed, Done: true, OutcomeUnknown: false });
        var back = Check<SendException>(ProtocolErrors.ToException(JsonSerializer.Deserialize<ProtocolError>(JsonSerializer.Serialize(error))!));
        Check(back is { Done: true, OutcomeUnknown: false } && back.Message == SentSentence);
        // Nothing else grows a field: an ordinary refusal does not write one.
        Check(!JsonSerializer.Serialize(ProtocolErrors.From(new SendException(false, $"Nope."))).Contains("Done", StringComparison.Ordinal));
        Console.WriteLine("PASS A sent-but-not-shown refusal keeps its Done flag across the protocol and ordinary refusals do not write it");
    }

    // ---- 3. Changes
    // -----------------------------------------------------------------------------------------------------

    private static readonly InstagramRefusal.MessageChange[] Kinds = [InstagramRefusal.MessageChange.Reaction, InstagramRefusal.MessageChange.Edit, InstagramRefusal.MessageChange.Unsend];

    private static void ChangeClassification()
    {
        // Answered by the helper before it touches Instagram: a plain refusal that can be tried again.
        string[] before = ["invalid_params", "chat_unknown", "chat_not_writable", "read_only", "login_required", "unsupported", "unknown_method"];
        // Anything else may have reached the conversation: the helper's own uncertain code, every network code, a
        // dropped pipe.
        string[] after = ["send_uncertain", "connection_failed", "request_timeout", "failed", "internal_error", "rate_limited"];
        foreach (var kind in Kinds)
        {
            foreach (var code in before)
                Check(!InstagramRefusal.Change(new InvalidOperationException(code), kind).OutcomeUnknown);
            foreach (var code in after)
                Check(InstagramRefusal.Change(new InvalidOperationException(code), kind).OutcomeUnknown);
            Check(InstagramRefusal.Change(new IOException("pipe closed"), kind).OutcomeUnknown);
            Check(InstagramRefusal.Change(new TimeoutException(), kind).OutcomeUnknown);
            Check(InstagramRefusal.Change(new InvalidOperationException("Helper request failed."), kind).OutcomeUnknown);
            // The sentence for an unknown outcome never claims it was refused, and names what to check.
            var sentence = InstagramRefusal.Change(new InvalidOperationException("connection_failed"), kind).Message;
            Check(sentence.StartsWith("Instagram did not confirm the ", StringComparison.Ordinal) && sentence.Contains("Check", StringComparison.Ordinal));
            // A conversation that cannot be written to refuses each kind in its own words, none of them about replies.
            var refusal = InstagramRefusal.Change(new InvalidOperationException("chat_not_writable"), kind).Message;
            Check(!refusal.Contains("repl", StringComparison.OrdinalIgnoreCase) && refusal.StartsWith("Instagram does not allow ", StringComparison.Ordinal) &&
                refusal.Contains(kind switch { InstagramRefusal.MessageChange.Reaction => "reactions", InstagramRefusal.MessageChange.Edit => "editing", _ => "removing" }, StringComparison.Ordinal));
        }
        // The backend's mutation path goes through it, not through a plain refusal.
        var backend = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Backends", "Services", "Instagram", "InstagramBackend.cs"));
        var start = backend.IndexOf("private async Task MutateAsync(", StringComparison.Ordinal);
        var body = backend[start..backend.IndexOf("/// <summary>", start, StringComparison.Ordinal)];
        Check(body.Contains("InstagramRefusal.Change(failure, kind)", StringComparison.Ordinal) && !body.Contains("Refused(InstagramRefusal.SendSentence", StringComparison.Ordinal));
        Console.WriteLine("PASS An Instagram reaction, edit or removal that failed after the request may have gone is outcome-unknown; only a helper refusal before acting is plain");
    }

    private sealed class Changes(Func<SendException> failure) : IMessageActions, IMessageSender, IMessageMutations
    {
        public int Reacts, Edits, Deletes;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MessageActionOptions(true, ["👍"], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) { Reacts++; throw failure(); }
        public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default) { Edits++; throw failure(); }
        public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default) { Deletes++; throw failure(); }
    }

    private sealed class ProfileTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("token");
    }

    private static async Task ChangesReachTheViewModelAsync()
    {
        var message = new ChatMessage("m", "c", "me", "Me", DateTimeOffset.UtcNow, "1", "original", "text",
            true, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        foreach (var unknown in new[] { true, false })
        {
            var code = unknown ? "connection_failed" : "chat_not_writable";
            var backend = new Changes(() => InstagramRefusal.Change(new InvalidOperationException(code), InstagramRefusal.MessageChange.Edit));
            using var outbox = new Outbox(backend, []);
            using var composer = new ComposerViewModel(backend, outbox, backend);
            var actions = new MessageActionsViewModel(backend, new ProfileTokens(), composer, backend);
            actions.SetLive(true);
            var (_, profile) = await actions.GetMenuAsync(message);
            var expected = unknown ? MessageMutationOutcome.Unknown : MessageMutationOutcome.Rejected;

            Check(await actions.ReactAsync(message, "👍", false, profile) == expected);
            Check(await actions.EditAsync(message, "changed", profile) == expected);
            Check(await actions.DeleteAsync(message, true, profile) == expected);
            // An unknown outcome is never submitted again; a refusal the helper gave before acting may be.
            // An unknown reaction asked for again says why it is not sent, and its option is still on the menu.
            Check(await actions.ReactAsync(message, "👍", false, profile) == expected);
            if (unknown) Check(actions.Status == MessageActionsViewModel.UnknownChangeStatus);
            await actions.EditAsync(message, "changed", profile);
            await actions.DeleteAsync(message, true, profile);
            var calls = unknown ? 1 : 2;
            Check(backend.Reacts == calls && backend.Edits == calls && backend.Deletes == calls);
        }
        Console.WriteLine("PASS An unknown reaction, edit or removal is reported as unknown and not submitted again; a refusal before acting still can be");
    }

    // ---- helpers
    // --------------------------------------------------------------------------------------------------------

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static T Check<T>(object value) => value is T typed ? typed : throw new Exception("Instagram send-safety assertion failed: wrong type " + value.GetType().Name);
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Instagram send-safety assertion failed at InstagramSendSafetyChecks.cs:{line}");
    }
}
