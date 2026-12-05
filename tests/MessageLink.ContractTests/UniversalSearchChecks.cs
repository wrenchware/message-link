using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class UniversalSearchChecks
{
    private static readonly DateTimeOffset At = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
    public static async Task RunAsync()
    {
        var count = 0;
        var chat = Chat("instagram:a", "Instagram", "Café Friend");
        var photo = Message(chat.Id, "photo", 0) with { Text = null, Attachments = [new("Birthday", "img", "image/jpeg", 1, false, false, false)] };
        Check(MessageSearch.Matches(chat, photo, new("birthday", SearchKind.Messages, Filters: new("cafe", "Instagram", Content: SearchContent.Photos))));
        Check(!MessageSearch.Matches(chat, photo, new("birthday", SearchKind.Messages, Filters: new(Service: "Messenger"))));
        var day = DateOnly.FromDateTime(photo.Timestamp.LocalDateTime);
        Check(MessageSearch.Matches(chat, photo, new("", SearchKind.Messages, Filters: new(From: day, Through: day))));
        Check(!MessageSearch.Matches(chat, photo, new("", SearchKind.Messages, Filters: new(Through: day.AddDays(-1)))));
        Pass("person, service and inclusive local dates combine with attachment-only text search");

        var share = photo with { Attachments = [photo.Attachments[0] with { Link = "https://www.instagram.com/reel/synthetic/", Play = true, Caption = "A birthday reel", Description = "A garden" }] };
        Check(MessageSearch.HasContent(share, SearchContent.Links) && MessageSearch.HasContent(share, SearchContent.Videos) && !MessageSearch.HasContent(share, SearchContent.Photos));
        Check(MessageSearch.WordsMatch(MessageSearch.SearchableText(share), "birth gard"));
        var link = Message(chat.Id, "link", 1) with { Text = "<a href='https://example.test/page'>A page</a>" };
        Check(MessageSearch.HasContent(link, SearchContent.Links));
        var voicemail = Message(chat.Id, "vm", 1) with { CallKind = "voicemail", Text = "About the truck", Attachments = [new("Voicemail", "audio", "audio/mpeg", null, true, false, false)] };
        Check(MessageSearch.HasContent(voicemail, SearchContent.Voicemail) && MessageSearch.HasContent(voicemail, SearchContent.Audio) && !MessageSearch.HasContent(voicemail, SearchContent.Calls));
        Check(MessageSearch.HasContent(voicemail with { CallKind = "missed", Attachments = [] }, SearchContent.Calls));
        Check(MessageSearch.HasContent(photo with { Attachments = [new("Manual", "file", "application/pdf", 1, false, false, false)] }, SearchContent.Files));
        // A file deleted from the server's store is no longer a file to find.
        Check(!MessageSearch.HasContent(photo with { Attachments = [new("Manual", "file", null, null, false, false, false, Availability: AttachmentAvailability.Deleted)] }, SearchContent.Files));
        Pass("photos, video shares, HTML links, files, audio, calls and voicemail classify without media downloads");

        var tokens = new Tokens();
        var catalog = new LocalSearchCatalog();
        var generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        catalog.Observe([chat], generation);
        catalog.Observe([photo, link, voicemail], generation);
        Check(catalog.Search(new("", SearchKind.Messages, Filters: new(Content: SearchContent.Photos)), default).Count == 1);
        catalog.Observe([photo with { IsDeleted = true }, link with { Text = "Replacement" }], generation);
        Check(catalog.Search(new("birthday", SearchKind.Messages), default).Count == 0 && catalog.Search(new("replacement", SearchKind.Messages), default).Count == 1);
        // A receipt leaves the words as they were, so the message stays findable; any other change hides it until
        // reread.
        catalog.Invalidate(new(RealtimeKind.MessageChanged, chat.Id, [link.Id], false, ReceiptOnly: true));
        Check(catalog.Search(new("replacement", SearchKind.Messages), default).Count == 1);
        catalog.Invalidate(new(RealtimeKind.MessageChanged, chat.Id, [link.Id]));
        Check(catalog.Search(new("replacement", SearchKind.Messages), default).Count == 0);
        catalog.Invalidate(new(RealtimeKind.ChatDeleted, chat.Id));
        Check(catalog.Search(new("truck", SearchKind.Messages), default).Count == 0);
        Pass("edits and removals cannot leave stale indexed message text, and receipts leave it findable");

        catalog.Observe([chat], generation); catalog.Observe([photo], generation);
        catalog.Invalidate(new(RealtimeKind.Connected, Scope: "instagram:"));
        catalog.Observe([chat], generation); catalog.Observe([photo], generation);
        Check(catalog.Search(new("birthday", SearchKind.Messages), default).Count == 0);
        generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        catalog.Observe([chat], generation); catalog.Observe([photo], generation);
        tokens.Value = "other"; catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        Check(catalog.Search(new("birthday", SearchKind.Messages), default).Count == 0);
        Pass("account reconnect rejects late old reads and profile changes discard the session index");

        tokens.Value = "test"; generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        var messenger = Chat("messenger:b", "Messenger", "Friend");
        catalog.Observe([messenger], generation);
        catalog.Observe(Enumerable.Range(0, 47).Select(i => Message(messenger.Id, "same-" + i, i * 2)), generation);
        var google = Chat("google-direct:a", "Google Messages", "Friend");
        var archived = Enumerable.Range(0, 47).Select(i => new SearchHit(google, Message(google.Id, "same-" + i, i * 2 + 1))).OrderByDescending(h => h.Message!.Timestamp).ToArray();
        var backend = new UniversalSearchBackend(new Archive(archived), catalog, tokens);
        var request = new SearchRequest("hello", SearchKind.Messages);
        var found = new List<SearchHit>(); string? cursor = null;
        do
        {
            var page = await backend.SearchAsync(request, cursor); found.AddRange(page.Items); cursor = page.OldestCursor;
            Check(page.Items.Count <= 30 && page.HasMore == (cursor is not null));
        } while (cursor is not null);
        Check(found.Count == 94 && found.Select(h => MessageIdentity.Key(h.Message!)).Distinct().Count() == 94);
        Check(found.Select(h => h.Message!.Timestamp).SequenceEqual(found.Select(h => h.Message!.Timestamp).OrderDescending()));
        Pass("uneven paged service results remain newest-first without duplicates or missing messages");

        var first = await backend.SearchAsync(request);
        try { await backend.SearchAsync(request with { Query = "changed" }, first.OldestCursor); throw new Exception("Changed search cursor accepted"); }
        catch (MessageLink.Core.Backend.BackendException) { }
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            try { await backend.SearchAsync(request, cancellationToken: cancellation.Token); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { }
        }
        Pass("search cursors bind to filters and cancelled requests stop");

        var calls = 0;
        using (var model = new SearchViewModel(new DelegateSearch((_, _, _) => { calls++; return Task.FromResult(new Page<SearchHit>([], false, null, null)); })))
        {
            await model.SearchAsync(new("", SearchKind.Messages, Filters: new(Content: SearchContent.Photos)));
            Check(calls == 1);
            await model.SearchAsync(new("", SearchKind.Messages, chat.Id));
            Check(calls == 2);
            await model.SearchAsync(new("", SearchKind.Messages, Filters: new(From: day, Through: day.AddDays(-1))));
            Check(calls == 2 && model.Status.StartsWith("Choose an end"));
        }
        Pass("blank words browse filters or a selected conversation and reversed dates stay local");

        var merges = new MergedConversations(new PrivateState(new Store(), tokens));
        var alias = messenger with { Title = "Different handle", Participants = [new("person-b", "Different handle", IsSelf: false)] };
        var merged = await merges.MergeAsync("Friendly name", [google, alias]);
        Check(merges.SearchMemberIds("friendly").Order().SequenceEqual(new[] { google.Id, alias.Id }.Order()));
        catalog.Observe([alias], generation);
        var linked = new UniversalSearchBackend(new Archive(archived), catalog, tokens, merges);
        var linkedPage = await linked.SearchAsync(new("hello", SearchKind.Messages, Filters: new(Person: "Friendly name", Service: "Messenger")));
        Check(linkedPage.Items.Count == 30 && linkedPage.Items.All(h => h.Chat.Id == alias.Id));
        Pass("person aliases expand only through explicit linked conversations and still respect service filters");

        var reader = new Reader(google, [photo with { ChatId = alias.Id }]);
        var mergedSearch = new MergedSearchBackend(backend, reader, merges);
        var mergedPage = await mergedSearch.SearchAsync(new("", SearchKind.Messages, merged, new(Content: SearchContent.Photos)));
        Check(mergedPage.Items.Count == 1 && mergedPage.Items[0].Chat.Id == alias.Id);
        Pass("merged conversation content filters preserve the source message and conversation");

        var linkCatalog = new LocalSearchCatalog();
        var linkGeneration = linkCatalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        linkCatalog.Observe([chat], linkGeneration); linkCatalog.Observe([photo], linkGeneration);
        // The PC's own link to its server dropped (RealtimeFeedProxy): the server and its accounts ran on.
        linkCatalog.Invalidate(new(RealtimeKind.Disconnected, ClientLink: true));
        Check(linkCatalog.Search(new("birthday", SearchKind.Messages), default).Count == 1);
        linkCatalog.Invalidate(new(RealtimeKind.Disconnected));
        Check(linkCatalog.Search(new("birthday", SearchKind.Messages), default).Count == 0);
        // The link drops and the server could not resume the feed (it restarted): what it missed is never replayed.
        linkCatalog.Observe([chat], linkGeneration + 1); linkCatalog.Observe([photo], linkGeneration + 1);
        Check(linkCatalog.Search(new("birthday", SearchKind.Messages), default).Count == 1);
        linkCatalog.Invalidate(new(RealtimeKind.Disconnected, ClientLink: true));
        linkCatalog.Invalidate(new(RealtimeKind.ResyncRequired));
        Check(linkCatalog.Search(new("birthday", SearchKind.Messages), default).Count == 0);
        Pass("the PC losing its link to its server keeps the index, and a service's own disconnect or a feed that could not resume clears it");

        var moving = new LocalSearchCatalog();
        var movingGeneration = moving.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        moving.Observe([messenger], movingGeneration);
        moving.Observe(Enumerable.Range(0, 47).Select(i => Message(messenger.Id, "same-" + i, i * 2)), movingGeneration);
        var movingSearch = new UniversalSearchBackend(new Archive([]), moving, tokens);
        var firstPage = await movingSearch.SearchAsync(request);
        // Between pages a newer match arrives and an older one not shown yet goes.
        moving.Observe([Message(messenger.Id, "arrived", 500)], movingGeneration);
        moving.Invalidate(new(RealtimeKind.MessageChanged, messenger.Id, ["same-0"]));
        var secondPage = await movingSearch.SearchAsync(request, firstPage.OldestCursor);
        var paged = firstPage.Items.Concat(secondPage.Items).Select(h => h.Message!.Id).ToArray();
        Check(firstPage.Items.Count == 30 && paged.Distinct().Count() == paged.Length && paged.Length == 46 && !paged.Contains("same-0") && secondPage.OldestCursor is null);
        Pass("a message arriving or going between pages neither repeats nor skips a local result");

        var index = new TextSearchIndex();
        for (var i = 0; i < 5000; i++) index.Set("replace", "word" + i);
        Check(index.Query("word4999").SequenceEqual(["replace"]) && index.Query("word100").Count == 0);
        Pass("repeated edits compact dead word postings without reviving old text");

        // Names split into words as the phone splits them (merge-suggestion-cases.json's tokens): a vowel sign stays inside
        // its word, styled letters and Roman numerals are words, and a capital Greek name matches it in lower case, a
        // prefix ending in Σ included.
        var names = new TextSearchIndex();
        foreach (var (id, name) in new[] { ("devanagari", "राहुल शर्मा"), ("other", "रमेश हलवाई"), ("styled", "𝐀𝐥𝐞𝐱 𝐌𝐨𝐫𝐠𝐚𝐧"), ("greek", "ΝΙΚΟΣ ΠΑΠΑΣ"), ("numeral", "Louis Ⅻ") })
            names.Set(id, name);
        Check(names.Query("राहुल").SequenceEqual(["devanagari"]) && names.Query("𝐀𝐥𝐞𝐱").SequenceEqual(["styled"]) &&
            names.Query("Νίκος Παπάς").SequenceEqual(["greek"]) && names.Query("ΠΑΠΑΣ").SequenceEqual(["greek"]) &&
            names.Query("ⅻ").SequenceEqual(["numeral"]));
        Check(MessageSearch.WordsMatch("ΝΙΚΟΣ ΠΑΠΑΣ", "παπάς") && MessageSearch.WordsMatch("Οστά", "ΟΣ") && MessageSearch.WordsMatch("𝐀𝐥𝐞𝐱 𝐌𝐨𝐫𝐠𝐚𝐧", "𝐌𝐨𝐫") &&
            MessageSearch.WordsMatch("Louis Ⅻ", "Ⅻ") && !MessageSearch.WordsMatch("रमेश हलवाई", "राहुल"));
        Pass("Devanagari, styled-letter, Greek and Roman-numeral names are found by their own words");
        Console.WriteLine($"{count} universal search checks passed.");
        void Pass(string text) { count++; Console.WriteLine("PASS Universal search: " + text); }
    }

    private static ChatSummary Chat(string id, string network, string title) => new(id, network + ":account", title, network, "single", At, 0,
        false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new("person", title, IsSelf: false)], 1);
    private static ChatMessage Message(string chat, string id, int minutes) => new(id, chat, "person", "Friend", At.AddMinutes(minutes), id,
        "Hello synthetic", "text", false, false, false, null, null, [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));
    private static void Check(bool condition) { if (!condition) throw new Exception("Universal search assertion failed."); }
    private sealed class Tokens : IAccessTokenStore
    {
        public string Value = "test";
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(Value);
    }
    private sealed class Archive(SearchHit[] rows) : ISearchBackend
    {
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default)
        {
            var filtered = rows.Where(h => MessageSearch.Matches(h.Chat, h.Message!, request)).ToArray();
            var offset = cursor is null ? 0 : int.Parse(cursor);
            var page = filtered.Skip(offset).Take(7).ToArray(); var more = filtered.Length > offset + page.Length;
            return Task.FromResult(new Page<SearchHit>(page, more, more ? (offset + page.Length).ToString() : null, null));
        }
    }
    private sealed class DelegateSearch(Func<SearchRequest, string?, CancellationToken, Task<Page<SearchHit>>> call) : ISearchBackend
    { public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) => call(request, cursor, cancellationToken); }
    private sealed class Reader(ChatSummary chat, ChatMessage[] messages) : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([chat], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chat);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>(messages, false, null, null));
    }
    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(k => k.StartsWith(prefix)).ToArray());
    }
}
