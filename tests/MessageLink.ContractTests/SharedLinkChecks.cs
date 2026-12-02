using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The Links tab's rows: a title only when it is a real one, the whole address readable, and the service named from the
// message's own conversation before the id's prefix is guessed from. Collection itself — one row per link per
// message, newest first — is untouched by any of it.
internal static class SharedLinkChecks
{
    public static async Task RunAsync()
    {
        var link = new Uri("https://www.example.com/articles/one?ref=chat#top");
        Check(SharedLinkPresentation.Title(null, link) is null && SharedLinkPresentation.Title("   ", link) is null);
        Check(SharedLinkPresentation.Title(SharedLinkPresentation.UntitledPreview, link) is null);
        foreach (var repeat in new[] { "www.example.com", "example.com", "EXAMPLE.com/", "https://www.example.com/articles/one?ref=chat#top",
                     "example.com/articles/one?ref=chat#top" })
            Check(SharedLinkPresentation.Title(repeat, link) is null);
        Check(SharedLinkPresentation.Title("  Garden  notes\n for\tspring ", link) == "Garden notes for spring");
        Check(SharedLinkPresentation.Title("Example", link) == "Example");
        Console.WriteLine("PASS Shared links drop titles that only repeat the host, the address or the untitled placeholder");

        Check(SharedLinkPresentation.Address(link) == ("www.example.com", "/articles/one?ref=chat#top"));
        Check(SharedLinkPresentation.Address(new Uri("https://example.com/")) == ("example.com", ""));
        Check(SharedLinkPresentation.Address(new Uri("http://example.com:8080/x")) == ("example.com:8080", "/x"));
        Check(SharedLinkPresentation.Address(new Uri("https://example.com/caf%C3%A9")).Path == "/caf" + (char)0xE9);
        Check(SharedLinkPresentation.Address(new Uri("https://example.com/a%20b")).Path == "/a%20b");
        Check(SharedLinkPresentation.Address(new Uri("https://example.com/a%2Fb")).Path == "/a%2Fb");
        // A right-to-left override would draw the end of the address backwards; it is never drawn as itself.
        var reversed = SharedLinkPresentation.Address(new Uri("https://example.com/x%E2%80%AEfdp.exe")).Path;
        Check(!reversed.Contains((char)0x202E) && reversed.EndsWith("fdp.exe", StringComparison.Ordinal));
        var zeroWidth = SharedLinkPresentation.Address(new Uri("https://example.com/pay%E2%80%8Bpal")).Path;
        Check(!zeroWidth.Contains((char)0x200B) && zeroWidth.EndsWith("pal", StringComparison.Ordinal));
        // Ignorable characters outside the format category draw nothing too: a variation selector, a Hangul filler, the
        // braille blank, the combining grapheme joiner. A combining accent is a letter's own and still reads as itself.
        foreach (var blank in new[] { "pay%EF%B8%8Fpal", "a%E3%85%A4b", "a%E2%A0%80b", "a%CD%8Fb" })
            Check(SharedLinkPresentation.Address(new Uri("https://example.com/" + blank)).Path == "/" + blank);
        Check(SharedLinkPresentation.Address(new Uri("https://example.com/cafe%CC%81")).Path == "/cafe" + (char)0x301);
        Console.WriteLine("PASS Shared links show the whole address without its scheme and keep invisible characters escaped");

        // Right-to-left letters would draw the slashes and digits after them in their own order, "example.com/1/2/" and
        // then the letter; they stay escaped, and a host written in such a script shows its ASCII form.
        Check(SharedLinkPresentation.Address(new Uri("https://example.com/%D7%A4/1/2")).Path == "/%D7%A4/1/2");
        Check(SharedLinkPresentation.Address(new Uri("https://example.com/" + (char)0x05E4 + "/1/2")).Path == "/%D7%A4/1/2");
        Check(SharedLinkPresentation.Address(new Uri("https://example.com/%D9%85%D8%AB/3")).Path == "/%D9%85%D8%AB/3");
        var rtlHost = new Uri("https://" + new string([(char)0x05DE, (char)0x05D1, (char)0x05D7, (char)0x05DF, '.', (char)0x05E7, (char)0x05D5, (char)0x05DD]) + "/1/2");
        Check(SharedLinkPresentation.Address(rtlHost) == (rtlHost.IdnHost, "/1/2") && rtlHost.IdnHost.StartsWith("xn--", StringComparison.Ordinal) &&
            rtlHost.IdnHost.All(char.IsAscii));
        Check(SharedLinkPresentation.Address(new Uri("https://b" + (char)0xFC + "cher.example/x")).Host == "b" + (char)0xFC + "cher.example");
        Console.WriteLine("PASS Shared links draw an address in the order it is written, with right-to-left letters escaped");

        // A reel card stands for its address, so a body that is only that address is left to the card; anything more
        // keeps the whole body, and an ordinary link preview keeps its address.
        MessageAttachment Card(string url) => new("A reel", "img", null, null, false, false, false, Link: url);
        MessageAttachment[] instagramReel = [Card("https://www.instagram.com/reel/ABC123/")], facebookReel = [Card("https://www.facebook.com/reel/987654/")];
        Check(SharedLinkPresentation.CardReplacesText("https://www.instagram.com/reel/ABC123/", instagramReel));
        Check(SharedLinkPresentation.CardReplacesText("  https://www.instagram.com/reel/ABC123/?igsh=share \n", instagramReel));
        Check(SharedLinkPresentation.CardReplacesText("https://www.facebook.com/share/r/1AbCd/", facebookReel) &&
            SharedLinkPresentation.CardReplacesText("https://www.facebook.com/reel/987654", facebookReel));
        Check(!SharedLinkPresentation.CardReplacesText("look at this https://www.instagram.com/reel/ABC123/", instagramReel) &&
            !SharedLinkPresentation.CardReplacesText("https://www.instagram.com/reel/ABC123/ ha", instagramReel));
        Check(!SharedLinkPresentation.CardReplacesText(null, instagramReel) && !SharedLinkPresentation.CardReplacesText("", instagramReel));
        // Not a reel card: an ordinary preview, an Instagram post, a Facebook video, or no card at all.
        Check(!SharedLinkPresentation.CardReplacesText("https://www.example.com/a", [Card("https://www.example.com/a")]));
        Check(!SharedLinkPresentation.CardReplacesText("https://www.instagram.com/p/ABC123/", [Card("https://www.instagram.com/p/ABC123/")]));
        Check(!SharedLinkPresentation.CardReplacesText("https://www.facebook.com/watch/?v=1", [Card("https://www.facebook.com/watch/?v=1")]));
        Check(!SharedLinkPresentation.CardReplacesText("https://www.instagram.com/reel/ABC123/", []));
        Check(!SharedLinkPresentation.CardReplacesText("https://www.instagram.com/reel/ABC123/",
            [new("reel.mp4", "file", "video/mp4", null, false, false, false, Link: "https://www.instagram.com/reel/ABC123/")]));
        // The address and the card must be the same service, and one reel card only: with two, which one it is is
        // unknown.
        Check(!SharedLinkPresentation.CardReplacesText("https://www.instagram.com/reel/ABC123/", facebookReel) &&
            !SharedLinkPresentation.CardReplacesText("https://www.facebook.com/reel/987654/", instagramReel));
        Check(!SharedLinkPresentation.CardReplacesText("https://www.instagram.com/reel/ABC123/", [.. instagramReel, Card("https://www.instagram.com/reel/XYZ/")]));
        // A look-alike server or plain http is not Instagram, so it is not a reel and keeps its words.
        Check(!SharedLinkPresentation.CardReplacesText("https://instagram.com.example/reel/ABC123/", instagramReel) &&
            !SharedLinkPresentation.CardReplacesText("http://www.instagram.com/reel/ABC123/", instagramReel));
        Console.WriteLine("PASS Shared links: a reel card hides a body that is only its address, and nothing else");

        var messenger = Chat("messenger:thread", "Messenger");
        Check(SharedLinkPresentation.SourceService("messenger:thread", messenger) == "Messenger");
        Check(SharedLinkPresentation.SourceService("gvoice:two:thread", Chat("merged:person", "Merged")) is null);
        Check(SharedLinkPresentation.SourceService("messenger:other", messenger) is null);
        Check(SharedLinkPresentation.SourceService("messenger:thread", Chat("messenger:thread", " ")) is null);
        Check(SharedLinkPresentation.Service("google-direct:thread", "Google Voice") == "Google Voice");
        Check(SharedLinkPresentation.Service("instagram:thread", null) == "Instagram" &&
            SharedLinkPresentation.Service("messenger:thread", "") == "Messenger" &&
            SharedLinkPresentation.Service("gvoice:one:thread", null) == "Google Voice" &&
            SharedLinkPresentation.Service("google-direct:thread", null) == "Google Messages" &&
            SharedLinkPresentation.Service("madeup:thread", null) is null);
        var at = new DateTimeOffset(2026, 9, 1, 14, 30, 0, TimeSpan.Zero);
        Check(SharedLinkPresentation.Detail(at, "Messenger") == $"{at.ToLocalTime():g} · Messenger" && SharedLinkPresentation.Detail(at, null) == $"{at.ToLocalTime():g}");
        Console.WriteLine("PASS Shared links name the service from the source conversation before guessing from its id");

        // Two Voice accounts with a conversation on each, and a merged conversation holding the second one's thread and
        // a Messenger thread. Every way of reaching a message's own conversation names its account when that is
        // ambiguous.
        var merges = new MergedConversations(new PrivateState(new Store(), new Tokens()));
        await merges.EnsureLoadedAsync();
        var home = Person("gvoice:home:alex", "Google Voice", "home");
        var work = Person("gvoice:work:alex", "Google Voice", "work");
        var chatter = Person("messenger:alex", "Messenger", "fb");
        Check(SharedLinkPresentation.ServiceFor(work.Id, work, merges) == "Google Voice");
        merges.SetAccounts([new("home", "Google Voice", "Home", "connected", "gvoice", "local"),
            new("work", "Google Voice", "Work", "connected", "gvoice", "local"), new("fb", "Messenger", "Facebook", "connected", "meta", "local")]);
        merges.Observe([home, work, chatter]);
        Check(SharedLinkPresentation.ServiceFor(work.Id, work, merges) == "Google Voice · Work" &&
            SharedLinkPresentation.ServiceFor(home.Id, home, merges) == "Google Voice · Home");
        Check(SharedLinkPresentation.ServiceFor(work.Id, work, null) == "Google Voice");
        Check(SharedLinkPresentation.ServiceFor(chatter.Id, chatter, merges) == "Messenger");
        // Opened with no history on screen, the gallery holds only the merged stand-in; each member is found by its id.
        var merged = merges.Summary(await merges.MergeAsync("Alex", [work, chatter]));
        Check(SharedLinkPresentation.ServiceFor(work.Id, merged, merges) == "Google Voice · Work" &&
            SharedLinkPresentation.ServiceFor(chatter.Id, merged, merges) == "Messenger");
        // A member the conversation list no longer holds is named from the merged conversation's own record of it.
        merges.Forget(work.Id);
        Check(SharedLinkPresentation.ServiceFor(work.Id, merged, merges) == "Google Voice · Work");
        // An id nothing knows reads its prefix, never the conversation at hand or the merged stand-in's "Merged".
        Check(SharedLinkPresentation.ServiceFor("google-direct:unknown", merged, merges) == "Google Messages" &&
            SharedLinkPresentation.ServiceFor("gvoice:work:unknown", work, merges) == "Google Voice");
        Console.WriteLine("PASS Shared links name the account of the message's own conversation, merged or not, before the id's prefix");

        var untitled = new MessageAttachment(SharedLinkPresentation.UntitledPreview, "img", null, null, false, false, false, "preview-id",
            Link: "https://example.com/story");
        var older = Message("older", at, "See https://example.com/story and https://example.com/story", [untitled]);
        var newer = Message("newer", at.AddHours(1), "Again: https://example.com/story", []);
        var items = SharedContent.Collect([older, newer, older], SharedContentKind.Links);
        Check(items.Select(item => item.Message.Id).SequenceEqual(["newer", "older"]));
        Check(items[1].Attachment == untitled && items[1].Title == SharedLinkPresentation.UntitledPreview &&
            SharedLinkPresentation.Title(items[1].Title, items[1].Link!) is null);
        Check(items[0].Attachment is null && items[0].Title == "example.com" && SharedLinkPresentation.Title(items[0].Title, items[0].Link!) is null);
        Console.WriteLine("PASS Shared links keep one row per link per message, newest first, with repeated titles left off");
    }

    private static ChatSummary Chat(string id, string network) => new(id, "account", "Alex", network, "single", null, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1);
    private static ChatMessage Message(string id, DateTimeOffset at, string text, IReadOnlyList<MessageAttachment> attachments) =>
        new(id, "messenger:thread", "person", "Alex", at, id, text, "text", false, false, false, null, null, attachments, [],
            new(null, null, null, null, new Dictionary<string, bool?>()));
    // A one-to-one conversation that can be merged.
    private static ChatSummary Person(string id, string network, string account) => new(id, account, "Alex", network, "single", null, 0, false,
        false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Alex")], 1);
    private static void Check(bool value) { if (!value) throw new InvalidOperationException("Shared link contract failed."); }
    private sealed class Tokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile"); }
    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }
}
