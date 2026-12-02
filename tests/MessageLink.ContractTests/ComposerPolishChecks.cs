using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.App.Services;

internal static class ComposerPolishChecks
{
    public static async Task RunAsync()
    {
        Check(EmoticonReplacement.TryAtCaret("hello :)", 8, out var smile, out var smileCaret) && smile == "hello 🙂" && smileCaret == 8);
        Check(!EmoticonReplacement.TryAtCaret(":D", 2, out _, out _));
        Check(EmoticonReplacement.TryAtCaret(":D then", 3, out var grin, out var grinCaret) && grin == "😃 then" && grinCaret == 3);
        Check(EmoticonReplacement.TryAtCaret("(<3", 3, out var heart, out _) && heart == "(❤️");
        const string urlSmile = "https://example.test/:)";
        Check(!EmoticonReplacement.TryAtCaret(urlSmile, urlSmile.Length, out _, out _));
        Check(!EmoticonReplacement.TryAtCaret("word:)", 6, out _, out _));
        Console.WriteLine("PASS Typed emoticons become Unicode emoji only at message boundaries");
        var calmAvatar = AvatarText.Color(null, "contact-without-photo");
        Check(calmAvatar is (0x3B, 0x5F, 0x8A) or (0x52, 0x67, 0x7A) or (0x3F, 0x64, 0x70) or (0x59, 0x6B, 0x5B)
            or (0x55, 0x5F, 0x7D) or (0x6B, 0x5D, 0x73) or (0x46, 0x68, 0x72) or (0x5F, 0x6A, 0x72));
        Check(calmAvatar == AvatarText.Color(null, "contact-without-photo"));
        Console.WriteLine("PASS Initials-only avatars use the stable restrained palette");
        foreach (var text in new[] { "😀", "❤️ 👍🏽", "👨‍👩‍👧‍👦 🇺🇸 1️⃣", "😂😂😂" }) Check(EmojiText.IsShortEmojiOnly(text));
        foreach (var text in new[] { "", " ", "123", "Hello 😀", "😀😀😀😀", "🏽", "A\uFE0F", "😀\u200Dabc" }) Check(!EmojiText.IsShortEmojiOnly(text));
        Console.WriteLine("PASS Short emoji-only detection handles joined emoji, flags, keycaps and plain text boundaries");
        var original = new MessageAttachment("old.png", "img", "image/png", null, false, false, false, "mxc://server/id", "file:///old");
        Check(AttachmentIdentity.SameMedia(original, original with { Name = "new.png", Size = 123, SourceUrl = "file:///cached" }));
        Check(!AttachmentIdentity.SameMedia(original, original with { Id = "mxc://server/replacement" }));
        Check(!AttachmentIdentity.SameMedia(original, original with { Type = "video", MimeType = "video/mp4" }));
        Console.WriteLine("PASS Image identity survives metadata enrichment but detects replacement media");
        // A Google photo that arrived as a preview returns under its full-size id; the reverse, or a changed link, does
        // not.
        var preview = original with { Id = "google-media:preview-hash", Availability = "preview" };
        var full = original with { Id = "google-media:full-hash", Availability = null };
        Check(!AttachmentIdentity.SameMedia(preview, full) && AttachmentIdentity.SameMediaOrUpgrade(preview, full));
        Check(!AttachmentIdentity.SameMediaOrUpgrade(full, preview));
        Check(!AttachmentIdentity.SameMediaOrUpgrade(preview, full with { Link = "https://example.invalid/" }));
        Check(!AttachmentIdentity.SameMediaOrUpgrade(preview, full with { Type = "video", MimeType = "video/mp4" }));
        Console.WriteLine("PASS A photo arriving as a preview keeps its tile when it returns under its full-size identity");
        var backend = new SearchBackend();
        var model = new UnifiedSearchViewModel(backend, backend);
        var rows = await model.SearchAsync("hello", [new ChatAccount("a", "Network", "Account", "online", "bridge", "provider")], default);
        Check(rows.Any(r => r.Contact is not null) && rows.Any(r => r.Hit?.Message is not null) && rows.Any(r => r.Hit is { Message: null }));
        Check(rows.Where(r => r.Title is "Contacts" or "Messages" or "Conversations").All(r => !r.IsSelectable));
        Console.WriteLine("PASS Unified search groups real contacts, conversations and messages in one result set");
        backend.FailContacts = true;
        rows = await model.SearchAsync("hello", [new ChatAccount("a", "Network", "Account", "online", "bridge", "provider")], default);
        Check(rows.Any(r => r.Hit?.Message is not null) && rows.Any(r => r.Title.Contains("could not")));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { await model.SearchAsync("hello", [], cancelled.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS Unified search retains successful categories after account failure and honors cancellation");
        backend.FailContacts = false;
        backend.ContactGate = new TaskCompletionSource();
        var updates = new List<IReadOnlyList<UnifiedSearchRow>>();
        var incremental = model.SearchAsync("hello", [new ChatAccount("a", "Network", "Account", "online", "bridge", "provider")], default,
            update => { updates.Add(update.ToArray()); return Task.CompletedTask; });
        Check(!incremental.IsCompleted && updates.Count > 0 && updates[0][0].Title == "Conversations" && updates[0].Any(r => r.Hit?.Message is not null));
        Check(updates[0][^1].Title == "Looking up contacts…");
        Check(updates.All(update => update.All(r => r.Contact is null)));
        backend.ContactGate.SetResult();
        var complete = await incremental;
        Check(complete[0].Title == "Conversations" && complete.Any(r => r.Contact is not null));
        Check(complete.ToList().FindIndex(r => r.Title == "Messages") < complete.ToList().FindIndex(r => r.Title == "Contacts"));
        Check(complete.Take(updates[0].Count - 1).SequenceEqual(updates[0].Take(updates[0].Count - 1)));
        Check(complete.All(r => r.Title != "Looking up contacts…"));
        Console.WriteLine("PASS Conversation and message results publish before a blocked contact lookup and keep their place as contacts arrive");

        // Messenger and Instagram search over the network: the header keeps New chat's rules through a cache it holds
        // across keystrokes, each of which builds a new model.
        backend.ContactGate = null; backend.Remote = true; backend.ContactCalls = 0;
        ChatAccount[] remoteAccount = [new("a", "Instagram", "Account", "online", "bridge", "provider")];
        var remoteCache = new RemoteContactCache();
        await new UnifiedSearchViewModel(backend, backend, remoteCache).SearchAsync("he", remoteAccount, default);
        Check(backend.ContactCalls == 0);
        using (var typing = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            try { await new UnifiedSearchViewModel(backend, backend, remoteCache).SearchAsync("hell", remoteAccount, typing.Token); throw new Exception("Typing did not cancel the quiet wait"); }
            catch (OperationCanceledException) { }
        }
        Check(backend.ContactCalls == 0);
        rows = await new UnifiedSearchViewModel(backend, backend, remoteCache).SearchAsync("hello", remoteAccount, default);
        Check(backend.ContactCalls == 1 && rows.Any(r => r.Contact is not null));
        rows = await new UnifiedSearchViewModel(backend, backend, remoteCache).SearchAsync(" HELLO ", remoteAccount, default);
        Check(backend.ContactCalls == 1 && rows.Any(r => r.Contact is not null));
        // Asked again sooner than the provider's interval allows: not asked. Its last call is set ahead of now, so a
        // slow run cannot let the interval pass during the quiet wait.
        remoteCache.Called("a", DateTimeOffset.UtcNow.AddSeconds(30));
        await new UnifiedSearchViewModel(backend, backend, remoteCache).SearchAsync("hello there", remoteAccount, default);
        Check(backend.ContactCalls == 1);
        // A model given no cache never asks a network-search provider at all.
        await new UnifiedSearchViewModel(backend, backend).SearchAsync("something new", remoteAccount, default);
        Check(backend.ContactCalls == 1);
        backend.Remote = false;
        Console.WriteLine("PASS Header search asks Messenger and Instagram only for three or more characters after typing stops, once per words, never faster than their interval");
        await IncrementalSearchAsync();
    }

    private static async Task IncrementalSearchAsync()
    {
        var backend = new SearchBackend();
        var model = new UnifiedSearchViewModel(backend, backend) { ConversationRevealDelay = TimeSpan.FromMilliseconds(20) };
        var updates = new List<IReadOnlyList<UnifiedSearchRow>>();
        Task Publish(IReadOnlyList<UnifiedSearchRow> rows) { updates.Add(rows); return Task.CompletedTask; }
        await model.SearchAsync("fast", [], default, Publish);
        Check(updates.Count == 1 && updates[0].Any(row => row.Kind == UnifiedSearchRowKind.Message));
        Console.WriteLine("PASS Header search publishes fast conversations and messages together");

        updates.Clear();
        backend.MessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var revealed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = model.SearchAsync("slow", [], default, rows => { updates.Add(rows); revealed.TrySetResult(); return Task.CompletedTask; });
        await revealed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!slow.IsCompleted && updates.Count == 1 && updates[0].Any(row => row.Kind == UnifiedSearchRowKind.Conversation)
            && updates[0].All(row => row.Kind != UnifiedSearchRowKind.Message) && updates[0][^1].Title == "Searching…");
        backend.MessageGate.SetResult();
        await slow;
        Check(updates.Count == 2 && updates[1].Take(updates[0].Count - 1).SequenceEqual(updates[0].Take(updates[0].Count - 1))
            && updates[1].All(row => row.Title != "Searching…"));
        Console.WriteLine("PASS Header search reveals conversations during a slow message search and appends messages below unchanged rows");

        updates.Clear();
        backend.MessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldGate = backend.MessageGate;
        using var cancel = new CancellationTokenSource();
        revealed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = model.SearchAsync("old", [], cancel.Token, rows => { updates.Add(rows); revealed.TrySetResult(); return Task.CompletedTask; });
        await revealed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancel.Cancel();
        backend.MessageGate = null;
        var newest = await model.SearchAsync("new", [], default, Publish);
        var count = updates.Count;
        oldGate.SetResult(); // This backend deliberately ignores cancellation while its messages are held.
        try { await old; throw new Exception("Cancelled header search completed"); }
        catch (OperationCanceledException) { }
        Check(updates.Count == count && ReferenceEquals(updates[^1], newest));
        Console.WriteLine("PASS A cancelled slow header search cannot publish over newer results even when its backend finishes late");
    }
    private static void Check(bool value) { if (!value) throw new Exception("Composer polish assertion failed"); }
    private sealed class SearchBackend : ISearchBackend, IContactBackend
    {
        public bool FailContacts, Remote;
        public int ContactCalls;
        public TaskCompletionSource? ContactGate, MessageGate;
        public async Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Kind == SearchKind.Messages && MessageGate is { } gate) await gate.Task;
            var chat = new ChatSummary("c", "a", "Chat", "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
            var message = new ChatMessage("m", "c", "p", "Person", DateTimeOffset.UtcNow, "1", "hello", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
            return new Page<SearchHit>([new(chat, request.Kind == SearchKind.Messages ? message : null)], false, null, null);
        }
        public async Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default)
        {
            if (ContactGate is not null) await ContactGate.Task.WaitAsync(cancellationToken);
            return new ContactOptions(true, true, "", RemoteSearch: Remote);
        }
        public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref ContactCalls);
            if (FailContacts) throw new HttpRequestException();
            return Task.FromResult<IReadOnlyList<ContactPerson>>([new("a", "p", "Person", null, null, null, false)]);
        }
        public Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default) => throw new Exception("Search must not create chats");
    }
}
