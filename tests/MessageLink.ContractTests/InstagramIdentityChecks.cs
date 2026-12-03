using MessageLink.App.Services.Instagram;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// How Instagram's identifiers become the app's. The projection was verified against the live account; these hold the
// implementation to it, including the parts that only matter when a value is unusual.
internal static class InstagramIdentityChecks
{
    private const string AccountA = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private const string AccountB = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";

    public static Task RunAsync()
    {
        var count = 0;
        var identity = new InstagramIdentity(AccountA);

        // A thread id is an opaque provider string. Encoding it is what stops one containing a colon from silently
        // repartitioning the identity into a different account or kind.
        foreach (var native in new[] { "17851234567890123", "with:colon", "with spaces", "slash/plus+equals=", "", "héllo" })
        {
            Check(identity.NativeChat(identity.Chat(native)) == native);
            Check(identity.NativeMessage(identity.Message(native)) == native);
        }
        Check(!identity.Chat("a:b").EndsWith(":b", StringComparison.Ordinal));
        Pass("a conversation id survives every shape Instagram can give it, colons included");

        // Identities are account-scoped, which is what lets a second account exist later without every stored id
        // quietly meaning something else.
        var other = new InstagramIdentity(AccountB);
        Check(identity.Chat("t") != other.Chat("t"));
        Check(identity.Owns(identity.Chat("t")) && !identity.Owns(other.Chat("t")));
        Check(!identity.Owns("messenger:123") && !identity.Owns("gv:123"));
        Pass("conversation ids are scoped to the account that owns them");

        // New chat routes on the account id alone, before any account is signed in, so this predicate is what sends
        // a compose request to Instagram rather than to Google Messages. It has to claim an Instagram account of any
        // vintage and nobody else's.
        Check(InstagramIdentity.OwnsAny(identity.Account) && InstagramIdentity.OwnsAny(other.Account));
        Check(InstagramIdentity.OwnsAny(identity.Chat("t")) && InstagramIdentity.OwnsAny(identity.Person("456")));
        foreach (var foreign in new[] { "messenger:account", "gvoice:1:account", "google-direct:test", "", "Instagram:account" })
            Check(!InstagramIdentity.OwnsAny(foreign));
        // The account id is the one the picker offers, so it must round-trip to the same account it names.
        Check(identity.Account != other.Account && identity.Owns(identity.Account) && !identity.Owns(other.Account));
        Pass("an Instagram account id is recognized as Instagram's before any account is signed in");

        // A conversation id is not a message id and neither is a person's. Asking for the wrong one is refused
        // rather than quietly decoded into something that looks plausible.
        Check(Throws(() => identity.NativeChat(identity.Message("m"))));
        Check(Throws(() => identity.NativeMessage(identity.Chat("c"))));
        Check(Throws(() => identity.NativeChat("messenger:1")));
        Pass("one kind of identity is never read as another");

        var chat = new InstagramChat("thread-1", "A Person", [
            new("1234", "The Account", true), new("456", "A Person", Username: "a.person")
        ], "the last thing said", 1_700_000_000_000, Unread: true, Group: false, Muted: true, Pinned: false, Folder: "inbox");
        var mapped = identity.Map(chat);
        Check(mapped.Id == identity.Chat("thread-1") && mapped.AccountId == identity.Account);
        Check(mapped.Network == "Instagram" && mapped.Type == "single");
        Check(mapped.UnreadCount == 1 && mapped.IsMuted && !mapped.IsPinned && !mapped.IsSpam);
        Check(mapped.LastActivity == DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000));
        Check(mapped.Participants.Count == 2 && mapped.ParticipantCount == 2);
        Check(mapped.Participants[0].Id == identity.Person("1234") && mapped.Participants[0].IsSelf == true);
        Check(mapped.Participants[1].Username == "a.person");
        Check(mapped.Preview is { Text: "the last thing said" });
        Pass("a conversation maps to the list's own shape, participants and preview included");

        // Unknown is never "no". Instagram's encryption is not something this build knows, so it says nothing rather
        // than drawing an unlocked conversation.
        Check(mapped.IsEncrypted is null);
        Pass("encryption stays unknown rather than drawn as absent");

        // Pictures are named by an id the helper issued. An Instagram address must never reach the app, because the
        // helper holds the session they are fetched with and the app never contacts Instagram itself.
        var withPictures = identity.Map(chat with { Avatar = "thread-pic", Participants = [new("456", "A Person", Avatar: "person-pic")] });
        Check(withPictures.AvatarUrl == "instagram-media:thread-pic");
        Check(withPictures.Participants[0].AvatarUrl == "instagram-media:person-pic");
        // A conversation with no picture has none, rather than an id standing for nothing.
        Check(identity.Map(chat).AvatarUrl == "" || identity.Map(chat).AvatarUrl is null);
        Pass("pictures are named by an id the helper issued, never by an Instagram address");

        var photo = new InstagramMessage("m3", "thread-1", "456", "A Person", null, 1_700_000_000_000, false,
            Kind: "photo", Media: [new("pic-1", "pic-small", false, 640, 480)]);
        var drawn = identity.Map(photo);
        Check(drawn.Attachments.Count == 1);
        Check(drawn.Attachments[0].Id == "instagram-media:pic-1");
        // The smaller copy is what the conversation draws; opening the picture asks for the full one.
        Check(drawn.Attachments[0].SourceUrl == "instagram-media:pic-small");
        Check(drawn.Attachments[0] is { Type: "img", Width: 640, Height: 480, Play: false });
        // The helper marks a real video as both: it is a clip, and it stands for something that plays.
        var clip = identity.Map(photo with { Kind = "video", Media = [new("vid-1", null, Video: true, Play: true)] });
        Check(clip.Attachments[0] is { Type: "video", Play: true, SourceUrl: null, Width: null, Height: null });
        Pass("a picture carries its id, its smaller copy and its shape");

        // A picture that draws needs no caption naming it: the app prints the body beneath the attachment, so
        // describing a photograph as "Photo" would be labelling what is already visible.
        Check(drawn.Text is null);
        Check(identity.Map(photo with { Snippet = "A Person sent an attachment." }).Text is null);
        // A real caption still shows.
        Check(identity.Map(photo with { Text = "look" }).Text == "look");
        // A share with a picture becomes a card instead: the card carries the title, the host and the link, so
        // repeating them as words underneath would say everything twice.
        // The helper reports every share's still as standing for something that plays, and only a reel is known to: a
        // post may be a photograph and a profile is neither, so those and any other address carry no badge.
        var card = identity.Map(photo with { Kind = "share", Title = "A reel", Link = "https://www.instagram.com/reel/synthetic/",
            Media = [new("reel-pic", null, Video: false, Play: true)] });
        Check(card.Text is null);
        Check(card.Attachments[0] is { Name: "A reel", Link: "https://www.instagram.com/reel/synthetic/", Play: true });
        foreach (var link in new[] { "https://www.instagram.com/p/synthetic/", "https://www.instagram.com/synthetic_profile/",
            "https://www.instagram.com/stories/synthetic/1/", "https://example.test/r" })
            Check(identity.Map(photo with { Kind = "share", Title = "A share", Link = link,
                Media = [new("share-pic", null, Video: false, Play: true)] }).Attachments[0] is { Play: false, Link: not null });
        // A share without a thumbnail is still a native card, with no invented media id or attempted image fetch.
        var wordsOnly = identity.Map(photo with { Kind = "share", Title = "A reel", Link = "https://example.test/r", Media = null });
        Check(wordsOnly.Text is null);
        Check(wordsOnly.Attachments.Single() is { Name: "A reel", Link: "https://example.test/r", Id: null, SourceUrl: null });
        var reelWithoutPreview = identity.Map(photo with { Kind = "share", Title = null,
            Link = "https://www.instagram.com/reel/synthetic/", Media = null, Snippet = "Someone sent an attachment." });
        Check(reelWithoutPreview.Text is null && reelWithoutPreview.Attachments.Single().Name == "Reel");
        Check(reelWithoutPreview.Attachments.Single().Description is null); // Provider notification text is not a caption.
        var captioned = identity.Map(photo with { Kind = "share", Title = "Provider supplied title", Text = "A real message caption",
            Link = "https://www.instagram.com/p/synthetic/", Media = null });
        Check(captioned.Text == "A real message caption" && captioned.Attachments.Single().Name == "Provider supplied title");
        Pass("shares without thumbnails retain native cards and only provider-supplied text");
        foreach (var (path, kind) in new[] { ("reel/abc", "Reel"), ("p/abc", "Post"), ("stories/abc", "Story"), ("audio/abc", "Music") })
        {
            var destination = SharedLinkPresentation.Destination("https://www.instagram.com/" + path);
            Check(SharedLinkPresentation.InstagramKind(destination) == kind);
            Check(SharedLinkPresentation.OpenLabel(destination) == "Open in Instagram");
        }
        foreach (var link in new[] { "https://instagram.com.attacker.test/reel/a", "https://notinstagram.com/p/a", "http://instagram.com/reel/a", "https://instagram.com:444/p/a" })
            Check(SharedLinkPresentation.OpenLabel(SharedLinkPresentation.Destination(link)) == "Open link");
        foreach (var link in new[] { "javascript:alert(1)", "file:///C:/private", "ms-settings:", "https://user@instagram.com/reel/a" })
            Check(SharedLinkPresentation.Destination(link) is null);
        var unsafeShare = identity.Map(photo with { Kind = "share", Link = "file:///C:/private", Media = null });
        Check(unsafeShare.Attachments.Count == 0);
        Pass("Instagram actions identify the actual destination and refuse arbitrary system schemes");
        var portraitReel = SharedLinkPresentation.Destination("https://www.instagram.com/reel/synthetic/");
        Check(Math.Abs(SharedLinkPresentation.PreviewHeight(portraitReel, 1080, 1920) - 300d * 16 / 9) < .001);
        Check(SharedLinkPresentation.PreviewHeight(portraitReel, 1080, 1080) == 300);
        Check(SharedLinkPresentation.PreviewHeight(portraitReel, 1920, 1080) == 168.75);
        Check(SharedLinkPresentation.PreviewHeight(portraitReel, 4000, 100) == 140);
        Check(SharedLinkPresentation.PreviewHeight(portraitReel, null, null) == 300d * 16 / 9);
        foreach (var invalid in new[] { 0d, -1d, double.NaN, double.PositiveInfinity })
            Check(SharedLinkPresentation.PreviewHeight(portraitReel, invalid, 1920) == 300d * 16 / 9);
        Check(SharedLinkPresentation.PreviewHeight(portraitReel, 100, 4000) == 300d * 16 / 9);
        Check(SharedLinkPresentation.PreviewHeight(SharedLinkPresentation.Destination("https://www.instagram.com/p/synthetic/"), 1080, 1920) == 400);
        var ordinaryLink = SharedLinkPresentation.Destination("https://example.test/page");
        Check(SharedLinkPresentation.PreviewHeight(ordinaryLink, 1080, 1920) == 220);
        Check(SharedLinkPresentation.PreviewHeight(ordinaryLink, null, null) == 180);
        Check(SharedLinkPresentation.PreviewHeight(SharedLinkPresentation.Destination("https://www.instagram.com/p/synthetic/"), null, null) == 180);
        Pass("Instagram portrait and square previews reserve more height while ordinary links remain compact and missing sizes stay stable");
        // A photograph is just a photograph: it gets no name and follows no link.
        Check(drawn.Attachments[0] is { Name: null, Link: null });
        // With no picture, the noun is still better than an empty bubble.
        Check(identity.Map(photo with { Media = null }).Text == "Photo");
        Pass("a picture is not captioned with what it plainly is, but a share still says where it leads");

        // A message with a picture is not an empty message, so it needs no words invented for it.
        Check(InstagramIdentity.OwnsMedia(drawn.Attachments[0]));
        Check(InstagramIdentity.NativeMedia(drawn.Attachments[0]) == "pic-1");
        Check(!InstagramIdentity.OwnsMedia(new MessageAttachment(null, "img", null, null, false, false, false, "messenger-media:1")));
        Check(Throws(() => InstagramIdentity.NativeMedia(new MessageAttachment(null, "img", null, null, false, false, false, "messenger-media:1"))));
        Pass("one provider's media is never read as another's");

        Check(identity.Map(chat with { Folder = "spam" }).IsSpam);
        Check(identity.Map(chat with { Group = true }).Type == "group");
        Check(identity.Map(chat with { Preview = "  " }).Preview is null);
        Pass("spam, groups and an empty preview are each carried across");

        // A message request is read by the helper and deliberately not shown: putting one in the inbox would say it
        // is an ordinary conversation.
        Check(InstagramIdentity.IsShown(chat) && InstagramIdentity.IsShown(chat with { Folder = "spam" }));
        Check(!InstagramIdentity.IsShown(chat with { Folder = "pending" }));
        Pass("a message request is not shown as an ordinary conversation");

        var message = new InstagramMessage("m1", "thread-1", "456", "A Person", "hello", 1_700_000_000_000, false,
            ReplyTo: "m0", Reactions: [new("❤", "1234")], EditedAt: 1_700_000_050_000);
        var text = identity.Map(message);
        Check(text.Id == identity.Message("m1") && text.ChatId == identity.Chat("thread-1"));
        Check(text.SenderId == identity.Person("456") && !text.IsOutgoing);
        Check(text.ReplyToId == identity.Message("m0"));
        Check(text.Reactions.Count == 1 && text.Reactions[0].ParticipantId == identity.Person("1234"));
        Check(text.EditedAt == DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_050_000));
        Check(identity.Map(message with { EditedAt = 0 }).EditedAt is null);
        Check(identity.Map(message with { ReplyTo = null }).ReplyToId is null);
        Pass("a message keeps its sender, its reply, its reactions and when it was changed");

        // Most Instagram messages are not text. Taking the body alone would leave a shared reel as an empty text
        // message, drawn as the literal placeholder "[text]".
        var reel = new InstagramMessage("m2", "thread-1", "456", "A Person", null, 1_700_000_000_000, false,
            Kind: "share", Title: "A reel", Link: "https://www.instagram.com/reel/abc/", Snippet: "A Person sent an attachment.");
        var shared = identity.Map(reel);
        Check(shared.Type == "share");
        // A link-only card keeps its title and destination without fabricating a preview to download.
        Check(shared.Text is null && shared.Attachments.Single() is { Name: "A reel", Link: "https://www.instagram.com/reel/abc/", Id: null });
        Pass("a shared reel with no picture keeps its title and a link that can be opened");

        // Real text always wins, and Instagram's own wording beats a noun this app chose.
        Check(identity.Map(reel with { Text = "look at this" }).Text == "look at this");
        Check(identity.Map(reel with { Title = null, Link = null }).Text == "A Person sent an attachment.");
        Check(identity.Map(reel with { Title = null, Link = null, Snippet = null, Kind = "voice" }).Text == "Voice message");
        Pass("a message falls back through its own text, its share, Instagram's wording, then what it is");

        // A kind this build does not know is not described as though it were understood, and the app's own
        // placeholder then reads as the real kind rather than as "[text]".
        var strange = identity.Map(reel with { Title = null, Link = null, Snippet = null, Kind = "unknown" });
        Check(strange.Text is null && strange.Type == "unknown");
        Check(identity.Map(reel with { Kind = null }).Type == "text");
        Pass("an unrecognized kind is never described as though it were understood");

        // An admin notice is a line across the conversation in Instagram's words, never a bubble saying "[admin]".
        var notice = reel with { Kind = "admin", Title = null, Link = null, Snippet = null, Text = "A Person changed the theme." };
        var line = identity.Map(notice);
        Check(line is { Type: "system", Text: "A Person changed the theme.", IsHidden: false });
        // One that only records a reaction is left out (the reaction is on its message), and so is one with no words.
        Check(identity.Map(notice with { ReactionLog = true }) is { Type: "system", IsHidden: true });
        Check(identity.Map(notice with { Text = null }) is { Type: "system", IsHidden: true });
        Check(identity.Map(notice with { Text = null, Snippet = "A Person missed a call." }) is { Text: "A Person missed a call.", IsHidden: false });
        // Nothing else is hidden by it.
        Check(!identity.Map(reel with { ReactionLog = true }).IsHidden && !strange.IsHidden);
        Pass("an admin notice is a system line in Instagram's words, and a reaction's or a wordless one is left out");

        // The list sorts by this key as a string, so it has to sort the same way the times do.
        var older = identity.Map(message with { At = 1_600_000_000_000 });
        Check(string.CompareOrdinal(older.SortKey, text.SortKey) < 0);
        Check(text.SortKey.Length == 19);
        Pass("the sort key orders messages the way their times do");

        // An outgoing message Instagram has a row for has been sent; who has read it is not answered, and an empty
        // answer is honest where a fabricated one would not be.
        Check(identity.Map(message with { Outgoing = true }).Delivery.SendState == "SUCCESS");
        Check(text.Delivery.SendState is null && text.Delivery.SeenBy.Count == 0 && text.Delivery.Seen is null);
        Pass("delivery says only what Instagram actually said");

        Console.WriteLine($"{count} Instagram identity checks passed.");
        void Pass(string message) { count++; Console.WriteLine("PASS Instagram identity: " + message); }
        return Task.CompletedTask;
    }

    private static bool Throws(Func<object> action)
    {
        try { action(); return false; }
        catch (ArgumentException) { return true; }
        catch (FormatException) { return true; }
    }

    private static void Check(bool value) { if (!value) throw new Exception("Instagram identity assertion failed"); }
}
