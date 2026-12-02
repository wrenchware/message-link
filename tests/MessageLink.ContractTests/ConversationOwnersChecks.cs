using System.Runtime.CompilerServices;
using MessageLink.App.Services;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

// The server's one lookup from an id to its service (ConversationOwners), through its own interface: every known prefix
// reaches its service, an id no service owns is refused and logged by its prefix alone, and each service refuses what
// it cannot do in its own words. The backends are real but never started (TestKit.IdleBackends): every answer here is
// the backend.s own before it has connected, which is what makes a refusal its service.s and not a fall-through.
internal static class ConversationOwnersChecks
{
    private const string Slot = "0123456789abcdef0123456789abcdef";
    private const string VoiceKey = "0123456789abcdef";
    private static readonly CancellationToken None = CancellationToken.None;

    public static async Task RunAsync()
    {
        Defaults();
        await OwnersAsync();
        await UnownedAsync();
        await MediaAsync();
        await HermesAsync();
        await InstagramAsync();
        await VoiceAsync();
        await MessengerAsync();
        await GoogleAsync();
        await OfferAskedAtTheChangeAsync();
        TextLengthsAreTheHelpers();
    }

    // An edit's offer says what the helper takes, counted as it counts: Messenger's helper takes 20,000 bytes, so an
    // offer of 65,536 UTF-16 units lets an edit of emoji pass every count only to be refused there.
    private static void TextLengthsAreTheHelpers()
    {
        var root = TestKit.AppSourceRoot();
        string Source(params string[] path) => System.IO.File.ReadAllText(Path.Combine([root, .. path])).Replace("\r\n", "\n");
        var mutate = Source("helpers", "Messenger", "helper", "mutate.go");
        var send = Source("helpers", "Instagram", "helper", "send.go");
        Check(mutate.Contains($"const editLimit = {MessengerBackend.EditLimit}\n", StringComparison.Ordinal)
            && mutate.Contains("len(p.Text) > editLimit", StringComparison.Ordinal), "Messenger's edit offer is not its helper's limit");
        Check(send.Contains($"const maxSendLength = {MessageLink.App.Services.Instagram.InstagramBackend.MaxTextLength}\n", StringComparison.Ordinal)
            && send.Contains("params.Text == \"\" || len(params.Text) > maxSendLength {\n\t\treturn nil, \"invalid_params\"\n\t}\n\tchat, code := a.writable(params.ChatID)", StringComparison.Ordinal),
            "Instagram's edit offer is not its helper's limit");
        Check(Source("src", "MessageLink.Backends", "Services", "Messenger", "MessengerBackend.cs").Contains("edit, !known.Encrypted, own, EditLimit, AnyReaction: true", StringComparison.Ordinal)
            && Source("src", "MessageLink.Backends", "Services", "Instagram", "InstagramBackend.cs").Contains("edit, false, own, MaxTextLength, AnyReaction: true", StringComparison.Ordinal),
            "an edit offer does not carry its helper's limit");
        // The router is what holds a client that checks nothing itself (Android's edit, an older window) to the offer.
        Check(Source("src", "MessageLink.Backends", "Services", "Messenger", "MessagingRouter.cs").Contains("if (offer is not null && !offer.EditFits(text))", StringComparison.Ordinal),
            "the router does not hold an edit to the offer's bytes");
        // Go's len is UTF-8 bytes, and so is the offer.
        var offer = new MessageActionOptions(true, [], [], CanEdit: true, MaxEditLength: MessengerBackend.EditLimit);
        Check(offer.EditFits(string.Concat(Enumerable.Repeat("😀", 5000))) && !offer.EditFits(string.Concat(Enumerable.Repeat("😀", 5001))));
        // A send's offer too: Instagram's send and reply, and Google Voice's text and caption.
        var voiceBackend = Source("src", "MessageLink.Backends", "Services", "GoogleVoice", "GoogleVoiceBackend.cs");
        Check(Source("helpers", "GoogleVoice", "helper", "send.go").Contains($"const maxTextBytes = {MessageLink.App.Services.GoogleVoice.GoogleVoiceBackend.MaxTextLength}\n", StringComparison.Ordinal)
            && Source("helpers", "GoogleVoice", "helper", "main.go").Contains("strings.TrimSpace(p.Text) == \"\" || len(p.Text) > maxTextBytes {", StringComparison.Ordinal)
            && Source("helpers", "GoogleVoice", "helper", "sendmedia.go").Contains("len(p.Text) > maxTextBytes", StringComparison.Ordinal),
            "Google Voice's send limit is not its helper's");
        Check(voiceBackend.Contains("_ => new SendPermission(true, \"\", MaxTextLength),", StringComparison.Ordinal)
            && Source("src", "MessageLink.Backends", "Services", "GoogleVoice", "GoogleVoiceBackend.Service.cs").Contains("new AttachmentCaptionSupport(true, MaxTextLength)", StringComparison.Ordinal),
            "Google Voice does not offer its helper's send limit");
        // What holds a client that checks nothing itself (Android's composer, an older window) to the offer.
        Check(voiceBackend.Contains("if (!TextLimit.Fits(text, MaxTextLength)) throw new SendException(false, \"That's longer than Google Voice allows.\");", StringComparison.Ordinal)
            && voiceBackend.Contains("if (caption is not null && !TextLimit.Fits(caption, MaxTextLength)) throw", StringComparison.Ordinal),
            "Google Voice's backend does not hold a text or a caption to its bytes");
        Check(Source("src", "MessageLink.Backends", "Services", "GoogleMessages", "GoogleMessagesBackend.Sending.cs").Contains("!TextLimit.Fits(text,TextLimit.Default)) throw", StringComparison.Ordinal)
            && Source("src", "MessageLink.Backends", "Services", "GoogleMessages", "GoogleMediaBackend.cs").Contains("caption is not null && !TextLimit.Fits(caption,TextLimit.Default)) throw", StringComparison.Ordinal),
            "Google Messages' backend does not hold a text or a caption to its offer's bytes");
        Check(send.Contains("params.ChatID == \"\" || params.Text == \"\" || len(params.Text) > maxSendLength {", StringComparison.Ordinal)
            && Source("src", "MessageLink.Backends", "Services", "Instagram", "InstagramBackend.cs").Contains("        return new(true, \"\", MaxTextLength);\n", StringComparison.Ordinal),
            "Instagram does not offer its helper's send limit");
        var permission = new SendPermission(true, "", MessageLink.App.Services.Instagram.InstagramBackend.MaxTextLength);
        Check(permission.TextFits(string.Concat(Enumerable.Repeat("😀", 2048))) && !permission.TextFits(string.Concat(Enumerable.Repeat("😀", 2049))),
            "a send is not held in UTF-8 bytes");
        Check(new SendPermission(true, "").TextFits(new string('x', TextLimit.Default)) && !new SendPermission(true, "").TextFits(new string('x', TextLimit.Default + 1))
            && !new SendPermission(true, "", int.MaxValue).TextFits(new string('x', TextLimit.Default + 1)), "an offer is not held to 65,536 bytes");
        Console.WriteLine("PASS A send's and an edit's offer are their helper's limit in UTF-8 bytes: Messenger edits 20,000, Instagram 8,192, Google Voice 10,000");
    }


    // One table: each id, the service it belongs to. An added account's ids keep their service's prefix.
    private static async Task OwnersAsync()
    {
        await using var idle = new TestKit.IdleBackends();
        var owners = idle.Owners();
        Check(owners.Services.Select(service => service.Tag).SequenceEqual(ServiceTags.All), "one service for every tag, in the tags' order");
        (string Id, ServiceTag Tag)[] table =
        [
            ("google-direct:42", ServiceTags.GoogleMessages),
            ("google-direct:paired", ServiceTags.GoogleMessages),
            ($"google-direct:account:{Slot}:42", ServiceTags.GoogleMessages),
            ("messenger:123", ServiceTags.Messenger),
            ($"messenger:account:{Slot}:123", ServiceTags.Messenger),
            ($"gvoice:{VoiceKey}:t.+15550100", ServiceTags.GoogleVoice),
            ($"gvoice:{VoiceKey}", ServiceTags.GoogleVoice),
            ("instagram:someone:chat:x", ServiceTags.Instagram),
            ($"instagram:account:{Slot}:chat:x", ServiceTags.Instagram),
            ("hermes:mltest", ServiceTags.Hermes),
            ("hermes:", ServiceTags.Hermes),
        ];
        foreach (var (id, tag) in table)
        {
            Check(owners.ServiceOf(id).Tag == tag && (tag == ServiceTags.Hermes ? owners.Of(id) == owners.Unowned : owners.Of(id).Tag == tag), id);
            Check(ServiceTags.Of(id) == tag, "tag " + id);
            Check(MessageLink.Presentation.Services.ServiceScopes.Name(id) == tag.Name, "name " + id);
        }
        // What each service says of itself to the server's whole history: only Instagram's reads cost a budget, its own
        // sends go unannounced, and its events name only the newest of what arrived; Hermes's threads are kept on this
        // server. An id no service owns reads as a plain service.
        var router = new MessagingRouter(owners);
        var instagramFacts = new HistoryFacts(ReadsCostBudget: true, EchoesOwnSends: false, EventsNameEveryArrival: false);
        foreach (var (id, tag) in table)
            Check(router.FactsOf(id) == (tag == ServiceTags.Instagram ? instagramFacts : tag == ServiceTags.Hermes ? new HistoryFacts(KeptOnServer: true) : HistoryFacts.Plain), "facts " + id);
        Check(router.FactsOf("merged:x") == HistoryFacts.Plain && router.TryTakeUnaskedRead("merged:x") && router.TryTakeUnaskedRead("messenger:1"), "plain reads cost no budget");
        // The names a person reads, unchanged.
        Check(ServiceTags.All.Select(tag => tag.Name).SequenceEqual(["Google Messages", "Messenger", "Google Voice", "Instagram", "Hermes"]));
        Check(MessageLink.Presentation.Services.ServiceScopes.Scope($"gvoice:{VoiceKey}:t.1") == $"gvoice:{VoiceKey}:"
            && MessageLink.Presentation.Services.ServiceScopes.Scope("messenger:1") == "messenger:" && MessageLink.Presentation.Services.ServiceScopes.Scope("merged:x") is null);
        Console.WriteLine($"PASS Every known prefix reaches its own service through the one lookup, for {table.Length} ids, added accounts' included");
    }

    // An id no service owns is refused, not handed to Google Messages, and the log names its prefix and never the id.
    private static async Task UnownedAsync()
    {
        var log = new List<string>();
        await using var idle = new TestKit.IdleBackends();
        var owners = idle.Owners(log: log.Add);
        foreach (var id in new[] { "merged:abc", "synthetic:secret-person", "+15550100", "12345", "", "madeup:!room", "Google-Direct:1" })
        {
            Check(owners.Of(id) == owners.Unowned, "unowned " + id);
            Check(await RefusedAsync(() => owners.Of(id).SendTextAsync(id, "t", None)) == UnownedConversations.ConversationWords, "refused " + id);
        }
        Check(log.Count == 7 && log.All(line => line.StartsWith("conversation refused owner=none prefix=", StringComparison.Ordinal) && line.EndsWith(" action=send", StringComparison.Ordinal)));
        Check(log[0].Contains("prefix=merged:") && log[1].Contains("prefix=synthetic:") && !log[1].Contains("secret") && log[2].Contains("prefix=none")
            && log[3].Contains("prefix=none") && log[4].Contains("prefix=empty") && !log.Any(line => line.Contains("15550100")), string.Join(" | ", log));

        // Through the routers: questions are answered no, actions are refused, typing goes nowhere.
        var router = new MessagingRouter(owners);
        Check(!router.IsConnected("synthetic:x") && !router.IsScopeConnected("synthetic:") && !router.IsConfigured("synthetic:") && !router.CanReadWindow("synthetic:x")
            && !router.HoldsPartialCopies("synthetic:x") && await router.PeekAsync("synthetic:x", "m") is null && await router.ReadHeldAsync("synthetic:x", DateTimeOffset.UnixEpoch, 1) is null);
        Check(await RefusedAsync(() => router.GetChatAsync("synthetic:x")) == UnownedConversations.ConversationWords
            && await RefusedAsync(() => router.DeleteChatAsync("synthetic:x")) == UnownedConversations.ConversationWords
            && await RefusedAsync(() => router.SetAsync("synthetic:x", ChatSetting.Archived, true)) == UnownedConversations.ConversationWords);
        var directory = new DirectoryRouter(owners);
        Check(await RefusedAsync(() => directory.FindContactsAsync("synthetic:account", "a")) == UnownedConversations.AccountWords
            && await directory.GetFrequentContactsAsync("synthetic:account") is null && directory.FindDirectChat(Person("synthetic:account")) is null);
        var typing = new TypingRouter(owners, new MessageLink.Presentation.Services.ComposerActivity());
        await typing.SetTypingAsync("synthetic:x", true);
        Console.WriteLine("PASS An id no service owns is refused as unavailable and logged by its prefix alone, never handed to Google Messages");
    }

    // Attachments are claimed by their media names; one nothing claims stays Google's.
    private static async Task MediaAsync()
    {
        await using var idle = new TestKit.IdleBackends();
        var owners = idle.Owners();
        static MessageAttachment Named(string? id, string? source = null) => new(null, "image", null, null, false, false, false, Id: id, SourceUrl: source);
        Check(owners.MediaOwner(Named("hermes-media:" + new string('a', 32))).Tag == ServiceTags.Hermes);
        Check(owners.MediaOwner(Named($"gvoice-media:{VoiceKey}:x")).Tag == ServiceTags.GoogleVoice);
        Check(owners.MediaOwner(Named("instagram-media:1")).Tag == ServiceTags.Instagram && owners.MediaOwner(Named(null, "instagram-media:1")).Tag == ServiceTags.Instagram);
        Check(owners.MediaOwner(Named("messenger-media:1")).Tag == ServiceTags.Messenger);
        Check(owners.MediaOwner(Named("google-media:1")).Tag == ServiceTags.GoogleMessages && owners.MediaOwner(Named(null, "google-preview:1")).Tag == ServiceTags.GoogleMessages);
        Check(owners.MediaOwner(Named("something-else:1")).Tag == ServiceTags.GoogleMessages, "an attachment nothing claims is Google's");
        // Instagram is asked before Messenger, as the router asks: an attachment naming both is Instagram's.
        Check(owners.MediaOwner(Named("instagram-media:1", "messenger-media:1")).Tag == ServiceTags.Instagram);
        // The disk keys a kept picture or clip is found under ask no account: one kept for an added account since
        // removed (whose lookup refuses) still draws and plays from the cache. With no backend at all, every key still
        // answers.
        var none = new ConversationOwners(null!, null!, null!, null!, null!, null, _ => { });
        var clip = new MessageAttachment(null, "video", null, null, false, true, false, Id: $"messenger-media:account:{Slot}:clip");
        Check(none.MediaOwner(clip).ClipKey(clip) == MessageLink.App.Services.Messenger.MessengerBackend.ClipCacheKey(clip)
            && none.MediaOwner(clip).ImageKey(clip, true) == MessageLink.App.Services.Messenger.MessengerBackend.ImageCacheKey(clip, true)
            && none.MediaOwner(Named("instagram-media:1")).ClipKey(Named("instagram-media:1")) is { Length: > 0 }
            && none.MediaOwner(Named($"gvoice-media:{VoiceKey}:x")).ImageKey(Named($"gvoice-media:{VoiceKey}:x"), false) == $"gvoice-media:{VoiceKey}:x"
            && none.MediaOwner(Named("google-media:1")).WarmKey(Named("google-media:1")) == "google-media:1");
        Console.WriteLine("PASS An attachment goes to the service its media name says, and one nothing claims to Google Messages; its disk keys ask no account");
    }

    // Hermes answers only for its own threads, for privacy: everything else is refused by name.
    private static async Task HermesAsync()
    {
        await using var idle = new TestKit.IdleBackends();
        using var backend = new MessageLink.App.Services.Hermes.HermesBackend(new TestKit.XorProtector(),
            new MessageLink.App.Services.Hermes.HermesStore(Path.Combine(idle.Root, "Hermes"), new TestKit.XorProtector()));
        var owners = idle.Owners(backend);
        const string id = "hermes:mltest";
        var hermes = owners.Of(id);
        Check(await RefusedAsync(() => hermes.EditAsync(id, "m", null, "t", None)) == "Hermes in Message Link cannot edit a message."
            && await RefusedAsync(() => hermes.DeleteAsync(id, "m", true, None)) == "Hermes in Message Link cannot remove a message."
            && await RefusedAsync(() => hermes.ReplyAsync(id, "m", "t", None)) == "Hermes in Message Link cannot reply to a message."
            && await RefusedAsync(() => hermes.ReactAsync(id, "m", "👍", false, None)) == "Hermes in Message Link cannot react to a message."
            && await RefusedAsync(() => hermes.SetAsync(id, ChatSetting.Archived, true, None)) == "Hermes in Message Link cannot change what a conversation is."
            && await RefusedAsync(() => hermes.DeleteChatAsync(id, None)) == "Hermes in Message Link cannot delete a conversation.");
        Check(await SentRefusalAsync(() => hermes.GetContactOptionsAsync(id, None)) == "Hermes conversations come from its profiles in Settings."
            && await SentRefusalAsync(() => hermes.StartDirectAsync(Person(id), false, None)) == "Hermes conversations come from its profiles in Settings."
            && await SentRefusalAsync(() => hermes.CreateGroupAsync(id, [], "t", None)) == "Hermes conversations come from its profiles in Settings."
            && (await hermes.FindContactsAsync(id, "a", None)).Count == 0 && (await hermes.GetGroupOptionsAsync(id, None)) is { Allowed: false, Reason: "Hermes conversations come from its profiles in Settings." });
        Check(!owners.ServiceOf(id).TellsReads && !owners.ServiceOf(id).SendsTyping && !hermes.CanReadWindow(id)
            && owners.ServiceOf(id).WarmKey(new(null, "image", null, null, false, false, false)) is null
            && (await hermes.GetOptionsAsync(id, "m", None)) is { CanReply: false, AddReactions.Count: 0 });
        // With no Hermes on this server, its threads are nobody's: refused as unavailable rather than anyone else's.
        var without = idle.Owners().Of(id);
        Check(without is UnownedConversations && await RefusedAsync(() => without.GetChatAsync(id, None)) == UnownedConversations.ConversationWords
            && !without.IsConnected(id) && !without.IsConfigured(id));
        Console.WriteLine("PASS Hermes refuses every action but its own thread's in its own words, and its threads are no other service's");
    }

    private static async Task InstagramAsync()
    {
        await using var idle = new TestKit.IdleBackends();
        var owners = idle.Owners();
        const string id = "instagram:someone:chat:x";
        var instagram = owners.Of(id);
        Check(await RefusedAsync(() => instagram.SetAsync(id, ChatSetting.Archived, true, None)) == "Instagram in Message Link cannot change what a conversation is."
            && await RefusedAsync(() => instagram.DeleteChatAsync(id, None)) == "Instagram in Message Link cannot delete a conversation.");
        Check(await SentRefusalAsync(() => instagram.RenameGroupAsync(id, "t", None)) == MessengerGroupChanges.OtherService);
        Check(await NotSupportedAsync(() => instagram.ReadWindowAsync(id, DateTimeOffset.UnixEpoch, 1, 1, None)) == "This conversation can't open at that message."
            && await NotSupportedAsync(() => owners.MediaOf(id).SendBatchAsync(id, [], None)) == "This service can't send photos as one set.");
        Check(owners.ServiceOf(id).HoldsPartialCopies && !instagram.CanReadWindow(id) && owners.ServiceOf(id).SendsTyping
            && owners.ServiceOf(id).WarmKey(new(null, "image", null, null, false, false, false, Id: "instagram-media:1")) is null
            && await instagram.GetFrequentContactsAsync(id, None) is null);
        Console.WriteLine("PASS Instagram refuses archive, delete and group changes in its own words, and keeps its partial copies and unwarmed pictures");
    }

    private static async Task VoiceAsync()
    {
        await using var idle = new TestKit.IdleBackends();
        var owners = idle.Owners();
        var id = $"gvoice:{VoiceKey}:t.+15550100";
        var voice = owners.Of(id);
        Check(await SentRefusalAsync(() => voice.EditAsync(id, "m", null, "t", None)) == "Google Voice can't edit a sent message."
            && await SentRefusalAsync(() => voice.DeleteAsync(id, "m", true, None)) == "Google Voice can't remove a sent message."
            && await SentRefusalAsync(() => voice.ReplyAsync(id, "m", "t", None)) == "Google Voice doesn't support replies."
            && await SentRefusalAsync(() => voice.ReactAsync(id, "m", "👍", false, None)) == "Google Voice doesn't support reactions.");
        // The setting switch: archive and leaving spam go to Voice; marking spam and the PC's own settings are refused.
        Check(await SentRefusalAsync(() => voice.SetAsync(id, ChatSetting.Spam, true, None)) == "Message Link can remove a Google Voice conversation from spam, but cannot mark one as spam."
            && await SentRefusalAsync(() => voice.SetAsync(id, ChatSetting.Pinned, true, None)) == "That setting is kept on this PC only, not on Google Voice."
            && await SentRefusalAsync(() => voice.SetAsync(id, ChatSetting.Muted, true, None)) == "That setting is kept on this PC only, not on Google Voice.");
        var account = $"gvoice:{VoiceKey}";
        Check((await voice.GetGroupOptionsAsync(account, None)) is { Allowed: false, Reason: "Google Voice group texts can't be started from New chat." }
            && await SentRefusalAsync(() => voice.CreateGroupAsync(account, [], "t", None)) == "Google Voice group texts can't be started from New chat."
            && await SentRefusalAsync(() => voice.StartDirectWithMessageAsync(Person(account), "t", None)) == "That service opens a conversation without sending anything; start it and type in the composer.");
        Check(!owners.ServiceOf(id).SendsTyping && !voice.CanReadWindow(id) && (await voice.GetOptionsAsync(id, "m", None)) is { CanReply: false, AddReactions.Count: 0 }
            && (await owners.MediaOf(id).GetCaptionSupportAsync(id, File("a.jpg", "image/jpeg"), None)).Supported);
        Console.WriteLine("PASS Google Voice refuses edit, remove, reply, react, marking spam and the PC's own settings in its own words");
    }

    private static async Task MessengerAsync()
    {
        await using var idle = new TestKit.IdleBackends();
        var owners = idle.Owners();
        var messenger = owners.Of("messenger:1");
        Check(await SentRefusalAsync(() => messenger.StartDirectWithMessageAsync(Person("messenger:1"), "t", None)) == "That service opens a conversation without sending anything; start it and type in the composer.");
        Check(messenger.CanReadWindow("messenger:1") && !owners.MediaOf("messenger:1").DrawsPhotosAtOnce("messenger:1", [File("a.jpg", "image/jpeg"), File("b.jpg", "image/jpeg")])
            && await messenger.GetFrequentContactsAsync("messenger:1", None) is null && owners.ServiceOf("messenger:1").SendsTyping && owners.ServiceOf("messenger:1").TellsReads);
        Console.WriteLine("PASS Messenger reads a window from its own history, and opens a conversation without sending anything");
    }

    private static async Task GoogleAsync()
    {
        await using var idle = new TestKit.IdleBackends();
        var owners = idle.Owners();
        var google = owners.Of("google-direct:1");
        var media = owners.MediaOf("google-direct:1");
        Check(await SentRefusalAsync(() => google.RemoveGroupMemberAsync("google-direct:1", "p", None)) == MessengerGroupChanges.OtherService
            && await SentRefusalAsync(() => google.StartDirectWithMessageAsync(Person("google-direct:paired"), "t", None)) == "That service opens a conversation without sending anything; start it and type in the composer.");
        Check(await NotSupportedAsync(() => media.SendBatchAsync("google-direct:1", [], None)) == "This service can't send photos as one set.");
        Check(media.DrawsPhotosAtOnce("google-direct:1", [File("a.jpg", "image/jpeg"), File("b.png", "image/png")])
            && !media.DrawsPhotosAtOnce("google-direct:1", [File("a.jpg", "image/jpeg"), File("b.gif", "image/gif")])
            && !media.DrawsPhotosAtOnce("google-direct:1", [File("a.jpg", "image/jpeg")]));
        Console.WriteLine("PASS Google Messages refuses group changes and photo sets in its own words, and alone draws its photos at Send");
    }

    // An edit or delete is checked against the message's offer as it goes: a Messenger conversation the service no
    // longer offers a change in (here no helper, so nothing is offered, as for one that turned read-only) is refused in
    // the router's words, before the service is asked, which answers in its own. A service that changes no sent message
    // keeps its own words.
    private static async Task OfferAskedAtTheChangeAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-offer-" + Guid.NewGuid().ToString("N"));
        try
        {
            await OfferAskedAtTheChangeAsync(root);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static async Task OfferAskedAtTheChangeAsync(string root)
    {
        using var messenger = new MessengerBackend(new TestKit.XorProtector(), new ProviderAccountSlot(null, root));
        using var hermes = new MessageLink.App.Services.Hermes.HermesBackend(new TestKit.XorProtector(),
            new MessageLink.App.Services.Hermes.HermesStore(Path.Combine(root, "Hermes"), new TestKit.XorProtector()));
        var router = new MessagingRouter(new ConversationOwners(null!, null!, messenger, null!, null!, hermes, _ => { }));
        Check(await SentRefusalAsync(() => router.EditAsync("messenger:1", "messenger:m", null, "t", None)) == MessagingRouter.EditRefusal
            && await SentRefusalAsync(() => router.DeleteAsync("messenger:1", "messenger:m", false, None)) == MessagingRouter.RemoveRefusal
            && await SentRefusalAsync(() => router.DeleteAsync("messenger:1", "messenger:m", true, None)) == MessagingRouter.UnsendRefusal, "a change the offer no longer holds went to the service");
        Check(await SentRefusalAsync(() => messenger.EditAsync("messenger:1", "messenger:m", null, "t", None)) == "Connect Messenger in Settings to edit messages.");
        Check(await RefusedAsync(() => router.EditAsync("hermes:mltest", "m", null, "t", None)) == "Hermes in Message Link cannot edit a message.");
        Console.WriteLine("PASS An edit or delete the message's offer no longer holds is refused before its service is asked, and Hermes keeps its own words");
    }

    // A backend answers a member itself or leaves it to the interface's refusing default. A method meant to answer one
    // but named or typed differently, or left internal, would refuse instead without a word, so which members each
    // backend leaves to the defaults is pinned here: each is a refusal or a neutral answer that service gives on
    // purpose.
    private static void Defaults()
    {
        static string Defaulted(Type backend, Type port) => string.Join(" ", backend.GetInterfaceMap(port).TargetMethods
            .Where(method => method.DeclaringType == port).Select(method => method.Name).Order(StringComparer.Ordinal));
        const string Groups = "AddGroupMembersAsync RemoveGroupMemberAsync RenameGroupAsync";
        (Type Backend, Type Port, string Expected)[] table =
        [
            (typeof(MessageLink.App.Services.GoogleMessages.GoogleMessagesBackend), typeof(IConversationService),
                "AddGroupMembersAsync PeekWholeAsync RemoveGroupMemberAsync RenameGroupAsync StartDirectWithMessageAsync TryTakeUnaskedRead"),
            (typeof(MessageLink.App.Services.GoogleMessages.GoogleMediaBackend), typeof(IMediaService),
                "CanSendBatch CopyToAsync ReadVideoAsync SendBatchAsync"),
            (typeof(MessageLink.App.Services.Messenger.MessengerBackend), typeof(IConversationService),
                "GetFrequentContactsAsync NeedsSignInOnly PeekWholeAsync ReadHeldAsync StartDirectWithMessageAsync TryTakeUnaskedRead"),
            (typeof(MessageLink.App.Services.Messenger.MessengerBackend), typeof(IMediaService), "CopyToAsync DrawsPhotosAtOnce ReadImageAsync ReadVideoAsync"),
            (typeof(MessageLink.App.Services.GoogleVoice.GoogleVoiceBackend), typeof(IConversationService),
                "AddGroupMembersAsync CanReadWindow GetFrequentContactsAsync GetOptionsAsync LoadLinkPreviewsAsync NeedsSignInOnly NoteComposerActivity PeekWholeAsync "
                + "ReadHeldAsync ReadWindowAsync RemoveGroupMemberAsync RenameGroupAsync SetTypingAsync StartDirectWithMessageAsync TryTakeUnaskedRead"),
            (typeof(MessageLink.App.Services.GoogleVoice.GoogleVoiceBackend), typeof(IMediaService), "CanSendBatch DrawsPhotosAtOnce ReadImageAsync SendBatchAsync"),
            (typeof(MessageLink.App.Services.Instagram.InstagramBackend), typeof(IConversationService),
                "AddGroupMembersAsync CanReadWindow DeleteChatAsync GetFrequentContactsAsync GetSettingsAsync LoadLinkPreviewsAsync NeedsSignInOnly ReadWindowAsync "
                + "RemoveGroupMemberAsync RenameGroupAsync SetAsync"),
            (typeof(MessageLink.App.Services.Instagram.InstagramBackend), typeof(IMediaService),
                "CanSendBatch CopyToAsync DrawsPhotosAtOnce ReadImageAsync ReadVideoAsync SendBatchAsync"),
            (typeof(MessageLink.App.Services.Hermes.HermesBackend), typeof(IConversationService),
                "AddGroupMembersAsync CanReadWindow DeleteAsync DeleteChatAsync EditAsync GetFrequentContactsAsync GetOptionsAsync GetSettingsAsync LoadLinkPreviewsAsync "
                + "NeedsSignInOnly NoteComposerActivity PeekWholeAsync ReactAsync ReadHeldAsync ReadWindowAsync RemoveGroupMemberAsync RenameGroupAsync ReplyAsync SetAsync "
                + "StartDirectWithMessageAsync TryTakeUnaskedRead"),
            (typeof(MessageLink.App.Services.Hermes.HermesBackend), typeof(IMediaService),
                "CanSendBatch CopyToAsync DrawsPhotosAtOnce ReadImageAsync ReadVideoAsync SendBatchAsync"),
        ];
        foreach (var (backend, port, expected) in table)
            Check(Defaulted(backend, port) == expected, $"{backend.Name} leaves to {port.Name}'s defaults: {Defaulted(backend, port)}");
        // Only Messenger changes an existing group: every other backend refuses all three in the shared words.
        Check(table.Where(row => row.Port == typeof(IConversationService) && row.Backend != typeof(MessageLink.App.Services.Messenger.MessengerBackend))
            .All(row => Groups.Split(' ').All(row.Expected.Split(' ').Contains)));
        Console.WriteLine($"PASS Each backend answers the routers itself, leaving only its intended refusals to the shared defaults ({table.Length} interfaces)");
    }

    private static ContactPerson Person(string account) => new(account, account + ":p", "Person", null, null, null, false);
    private static AttachmentFile File(string name, string mime) => new(name, mime, 1, _ => Task.FromResult<Stream>(new MemoryStream()));

    // The words of a BackendException refusal (Unsupported); null when the call did not refuse that way.
    private static async Task<string?> RefusedAsync(Func<Task> act)
    {
        try { await act(); return null; }
        catch (BackendException refused) when (refused.Failure == BackendFailure.Unsupported) { return refused.Message; }
    }

    private static async Task<string?> SentRefusalAsync(Func<Task> act)
    {
        try { await act(); return null; }
        catch (SendException refused) when (!refused.OutcomeUnknown) { return refused.Message; }
    }

    private static async Task<string?> NotSupportedAsync(Func<Task> act)
    {
        try { await act(); return null; }
        catch (NotSupportedException refused) { return refused.Message; }
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ConversationOwnersChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
