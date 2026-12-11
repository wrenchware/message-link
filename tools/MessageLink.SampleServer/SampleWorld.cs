using MessageLink.Core.Messaging;

namespace MessageLink.SampleServer;

/// <summary>
/// The made-up people and their conversations (the phone's own sample inbox, android/.../sample/SampleInbox.kt, as provider conversations),
/// held in memory and changed by what a client does. Ids follow the real providers' shapes (<c>google-direct:</c>, <c>messenger:</c>,
/// <c>instagram:&lt;key&gt;:</c>, <c>gvoice:&lt;key&gt;:</c>), so whatever a client keys by a provider's scope works here as it does against a server.
/// A merged conversation is two or more provider conversations here, joined by the shared state's merges row (<see cref="SampleShared"/>), as on a server.
/// Times count back from when the world was made. Every member is safe to call from any thread.
/// </summary>
internal sealed class SampleWorld
{
    public const string GoogleAccount = "google-direct:paired";
    public const string MessengerAccount = "messenger:me";
    public const string InstagramKey = "sample";
    public const string InstagramAccount = "instagram:" + InstagramKey + ":account";
    public const string VoiceKey = "5a4d91e0c3b2f817";
    public static string VoiceAccount => GoogleVoiceIds.Account(VoiceKey);

    public const string GoogleNetwork = "Google Messages", MessengerNetwork = "Messenger", InstagramNetwork = "Instagram";

    /// <summary>A picture's attachment id: <c>sample-media:&lt;art&gt;:&lt;width&gt;x&lt;height&gt;</c>, which <see cref="SamplePictures"/> draws.</summary>
    public const string MediaPrefix = "sample-media:";
    /// <summary>A photo sent in a conversation, by name (SamplePictures.Photo).</summary>
    public const string PhotoPrefix = "sample-photo:";

    private readonly object gate = new();
    private readonly Dictionary<string, Chat> chats = new(StringComparer.Ordinal);
    // Google conversations the server keeps that its list no longer carries (KnownGoogle).
    private readonly List<Chat> savedGoogle = [];
    private readonly TimeProvider clock;
    private int next;

    internal sealed class Chat
    {
        public required string Id { get; init; }
        public required string AccountId { get; init; }
        public required string Network { get; init; }
        public required string Title { get; init; }
        public bool Group { get; init; }
        public required IReadOnlyList<ChatParticipant> People { get; init; }
        /// <summary>Google Messages' route ("RCS" or "SMS"); null elsewhere.</summary>
        public string? Transport { get; init; }
        public bool Encrypted { get; init; }
        public bool Archived { get; set; }
        public bool Pinned { get; set; }
        public bool Muted { get; set; }
        public bool MarkedUnread { get; set; }
        public bool Spam { get; set; }
        public int Unread { get; set; }
        public List<ChatMessage> Messages { get; } = [];
        public int Replies { get; set; }
    }

    /// <param name="clock">Where the world's times count back from.</param>
    /// <param name="scale">More made-up conversations and one long history beside the sample's own, to measure a client against (--scale, --history).</param>
    /// <param name="listPreviews">Messenger rows carry a preview message of their own, as the real backend's do (--list-previews).</param>
    public SampleWorld(TimeProvider? clock = null, SampleScale? scale = null, bool listPreviews = false, bool multipleAccounts = false)
    {
        this.clock = clock ?? TimeProvider.System;
        this.listPreviews = listPreviews;
        Fill(this.clock.GetUtcNow());
        if (multipleAccounts) AddAccounts();
        if (scale is not null) Grow(this.clock.GetUtcNow(), scale);
    }

    /// <summary>How many conversations there are once grown, at least: the sample's own and more made up after them.</summary>
    public IReadOnlyList<MessageLink.Core.Backend.ChatAccount> AddedAccounts { get; private set; } = [];
    private void AddAccounts()
    {
        var added = new List<MessageLink.Core.Backend.ChatAccount>();
        foreach (var network in new[] { GoogleNetwork, MessengerNetwork, InstagramNetwork })
        {
            var source = chats.Values.First(c => c.Network == network && !c.Group);
            var ids = new AccountNamespace(new string(network == GoogleNetwork ? 'a' : network == MessengerNetwork ? 'b' : 'c', 32));
            var copy = new Chat { Id = ids.Qualify(source.Id), AccountId = ids.Qualify(source.AccountId), Network = network,
                Title = source.Title + " (second account)", People = source.People, Transport = source.Transport, Encrypted = source.Encrypted };
            copy.Messages.AddRange(source.Messages.Select(ids.Map));
            chats.Add(copy.Id, copy);
            added.Add(new(copy.AccountId, network, "Second sample account", "Connected", "", "sample"));
        }
        AddedAccounts = added;
    }

    public int Count
    {
        get { lock (gate) return chats.Count; }
    }

    /// <summary>
    /// Made-up conversations until there are <see cref="SampleScale.Conversations"/>, spread over the four accounts and the last months, a few
    /// messages each, every seventh unread; and, with <see cref="SampleScale.History"/>, one more conversation ("Long thread") holding that many
    /// messages. Names and words are numbered, never anybody's. The same every run.
    /// </summary>
    private void Grow(DateTimeOffset now, SampleScale scale)
    {
        string[] words = ["See you there", "Sounds good", "Running late", "Did you see this?", "Thanks!", "Call me later", "On it", "Ha, true",
            "What time works?", "Back home now"];
        for (var i = 0; chats.Count < scale.Conversations; i++)
        {
            var number = (i + 1).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
            var (id, account, network, transport, personId) = (i % 4) switch
            {
                0 => (Google("scale" + number), GoogleAccount, GoogleNetwork, i % 8 == 0 ? "SMS" : "RCS", Google("person:scale" + number)),
                1 => (Messenger("scale" + number), MessengerAccount, MessengerNetwork, (string?)null, Messenger("person:scale" + number)),
                2 => (Instagram("scale" + number), InstagramAccount, InstagramNetwork, null, "instagram:" + InstagramKey + ":user:scale" + number),
                _ => (Voice("t.+1555" + number), VoiceAccount, GoogleVoiceIds.Network, null, Voice("person:scale" + number)),
            };
            var chat = new Chat
            {
                Id = id, AccountId = account, Network = network, Title = "Person " + number, Transport = transport,
                People = [new ChatParticipant(personId, "Person " + number)],
            };
            // Newest first in the order made, a little further back each, so the list's order is fixed.
            var newest = now.AddMinutes(-(120 + i * 37));
            for (var m = 2; m >= 0; m--) AddScaled(chat, newest.AddMinutes(-m * 11), outgoing: m == 1, words[(i + m) % words.Length]);
            if (i % 7 == 0) chat.Unread = 1;
            chats[id] = chat;
        }
        if (scale.History <= 0) return;
        var thread = new Chat
        {
            Id = Messenger("long-thread"), AccountId = MessengerAccount, Network = MessengerNetwork, Title = "Long thread",
            People = [new ChatParticipant(Messenger("person:long-thread"), "Long thread")],
        };
        // Oldest first, a minute apart, ending an hour ago.
        var first = now.AddHours(-1).AddMinutes(-scale.History);
        for (var m = 0; m < scale.History; m++) AddScaled(thread, first.AddMinutes(m), outgoing: m % 3 == 0, $"Message {m + 1} of {scale.History}: {words[m % words.Length]}");
        chats[thread.Id] = thread;
    }

    private void AddScaled(Chat chat, DateTimeOffset at, bool outgoing, string text)
    {
        var sender = outgoing ? (chat.Id.StartsWith("gvoice:", StringComparison.Ordinal) ? Voice("self") : chat.AccountId) : chat.People[0].Id;
        var delivery = outgoing ? new MessageDelivery("SUCCESS", 1, null, null, new Dictionary<string, bool?>()) : new MessageDelivery(null, null, null, null, new Dictionary<string, bool?>());
        chat.Messages.Add(new ChatMessage(chat.Id + ":g" + next++, chat.Id, sender, outgoing ? "You" : chat.People[0].DisplayName, at, SortKey(at), text, "text", outgoing,
            false, false, null, null, [], [], delivery, chat.Transport));
    }

    public DateTimeOffset Now => clock.GetUtcNow();

    public IReadOnlyList<ChatSummary> Summaries()
    {
        lock (gate) return chats.Values.Select(Summary).OrderByDescending(chat => chat.LastActivity).ToArray();
    }

    /// <summary>
    /// Google Messages' conversations as the server keeps them (accounts.google.knownConversations): those listed, and Danielle's
    /// from years ago, which a real server's archive holds past its list.
    /// </summary>
    public IReadOnlyList<ChatSummary> KnownGoogle()
    {
        lock (gate) return chats.Values.Where(chat => chat.Network == GoogleNetwork).Concat(savedGoogle).Select(Summary).ToArray();
    }

    public ChatSummary? Summary(string chatId)
    {
        lock (gate) return chats.TryGetValue(chatId, out var chat) ? Summary(chat) : null;
    }

    /// <summary>Up to <paramref name="count"/> messages older than <paramref name="olderThan"/> (a sort key), oldest first, and whether older ones remain.</summary>
    public (IReadOnlyList<ChatMessage> Items, bool HasMore)? Messages(string chatId, string? olderThan, int count)
    {
        lock (gate)
        {
            if (!chats.TryGetValue(chatId, out var chat)) return null;
            var before = chat.Messages.Where(m => olderThan is null || string.CompareOrdinal(m.SortKey, olderThan) < 0).ToArray();
            var page = before.TakeLast(count).ToArray();
            return (page, before.Length > page.Length);
        }
    }

    public ChatMessage? Message(string chatId, string messageId)
    {
        lock (gate) return chats.TryGetValue(chatId, out var chat) ? chat.Messages.FirstOrDefault(m => m.Id == messageId) : null;
    }

    public Chat? Find(string chatId)
    {
        lock (gate) return chats.GetValueOrDefault(chatId);
    }

    /// <summary>Changes one conversation under the world's lock; false when there is none.</summary>
    public bool Change(string chatId, Action<Chat> change)
    {
        lock (gate)
        {
            if (!chats.TryGetValue(chatId, out var chat)) return false;
            change(chat);
            return true;
        }
    }

    /// <summary>Replaces one message under the world's lock; the replaced copy, or null when there is none.</summary>
    public ChatMessage? ChangeMessage(string chatId, string messageId, Func<ChatMessage, ChatMessage> change)
    {
        lock (gate)
        {
            if (!chats.TryGetValue(chatId, out var chat)) return null;
            var index = chat.Messages.FindIndex(m => m.Id == messageId);
            if (index < 0) return null;
            return chat.Messages[index] = change(chat.Messages[index]);
        }
    }

    /// <summary>Makes a conversation with nothing in it yet (New chat), or returns the one already under <paramref name="id"/>.</summary>
    public Chat Create(string id, string account, string network, string title, IReadOnlyList<ChatParticipant> people, bool group = false, string? transport = null)
    {
        lock (gate)
        {
            if (chats.TryGetValue(id, out var existing)) return existing;
            return chats[id] = new Chat { Id = id, AccountId = account, Network = network, Title = title, People = people, Group = group, Transport = transport };
        }
    }

    /// <summary>Takes a conversation out of the world (Delete…); false when there is none.</summary>
    public bool Remove(string chatId)
    {
        lock (gate) return chats.Remove(chatId);
    }

    /// <summary>Every conversation, under the lock: what New chat searches and matches people against.</summary>
    public IReadOnlyList<Chat> All()
    {
        lock (gate) return [.. chats.Values];
    }

    /// <summary>Adds a message at the end of a conversation, now. Incoming ones count as unread.</summary>
    public ChatMessage? Add(string chatId, Func<string, DateTimeOffset, ChatMessage> make)
    {
        lock (gate)
        {
            if (!chats.TryGetValue(chatId, out var chat)) return null;
            var at = Now;
            // Two messages in one tick still sort in the order they were made.
            if (chat.Messages.Count > 0 && at <= chat.Messages[^1].Timestamp) at = chat.Messages[^1].Timestamp.AddTicks(1);
            var message = make(chat.Id + ":m" + Interlocked.Increment(ref next), at);
            chat.Messages.Add(message);
            if (!message.IsOutgoing) chat.Unread++;
            else chat.Unread = 0;
            return message;
        }
    }

    public static string SortKey(DateTimeOffset at) => at.UtcTicks.ToString("D19");

    /// <summary>The bytes of the sample photo <paramref name="id"/> names, or null for any other id.</summary>
    public static byte[]? Photo(string? id) =>
        id is not null && id.StartsWith(PhotoPrefix, StringComparison.Ordinal) ? SamplePictures.Photo(id[PhotoPrefix.Length..]) : null;

    public static (int Art, int Width, int Height)? Picture(string? id)
    {
        if (id is null || !id.StartsWith(MediaPrefix, StringComparison.Ordinal)) return null;
        var parts = id[MediaPrefix.Length..].Split(':', 'x');
        return parts.Length == 3 && int.TryParse(parts[0], out var art) && int.TryParse(parts[1], out var width) && int.TryParse(parts[2], out var height)
            && width is > 0 and <= 2048 && height is > 0 and <= 2048 ? (art, width, height) : null;
    }

    private readonly bool listPreviews;

    private ChatSummary Summary(Chat chat)
    {
        var last = chat.Messages.LastOrDefault();
        // The real Messenger backend's row carries no message of its own but one made from the thread's snippet (MessengerModels.Map): its own id, at
        // the thread's last activity, which Facebook and the helper's markSent stamp a little after the message itself.
        if (listPreviews && last is not null && chat.Network == MessengerNetwork)
        {
            var at = last.Timestamp.AddMilliseconds(250);
            last = last with { Id = chat.Id + ":preview", Timestamp = at, SortKey = SortKey(at) };
        }
        var voice = chat.Network == GoogleVoiceIds.Network;
        var capabilities = voice ? GoogleVoiceIds.Capabilities
            : new ChatCapabilities(Reply: 1, Edit: chat.Network == MessengerNetwork ? 1 : null, Delete: 1, Reaction: 1,
                ReadReceipts: chat.Transport != "SMS", TypingNotifications: chat.Transport != "SMS", MaxTextLength: chat.Transport == "SMS" ? 1600 : 20000);
        return new ChatSummary(chat.Id, chat.AccountId, chat.Title, chat.Network, chat.Group ? "group" : "single", last?.Timestamp, chat.Unread, chat.Muted,
            chat.Pinned, chat.Archived, IsReadOnly: false, AvatarUrl: null, Preview: last, MemberChatIds: [], DefaultMemberChatId: null, MergedIntoChatId: null,
            capabilities, chat.People, chat.People.Count + 1, ExpectedTransport: chat.Transport, IsEncrypted: chat.Network == MessengerNetwork ? chat.Encrypted : null,
            IsMarkedUnread: chat.MarkedUnread, IsSpam: chat.Spam);
    }

    // ---- The inbox, as the phone's sample draws it. ----

    private sealed record Person(string Key, string Name);

    /// <summary>Where a sample face is read from (media.read with this as its source); SamplePictures has who has one.</summary>
    public const string FaceSource = "sample-face:";

    private static readonly Person Becca = new("becca", "Becca"), Dad = new("dad", "Dad"), Kyle = new("kyle", "Kyle Brennan"),
        Jess = new("jess", "Jess"), Danielle = new("danielle", "Danielle"), Tommy = new("tommy", "Tommy"), Greg = new("greg", "Greg Ostrowski"),
        GregWork = new("greg-work", "Greg Ostrowski"),
        Grandma = new("grandma", "Grandma"), Courtney = new("courtney", "Courtney McBride"), Shauna = new("shauna", "Shauna"), Pete = new("pete", "Pete"),
        Marco = new("marco", "Marco"), Deb = new("deb", "Deb"), Marisol = new("marisol", "Marisol"), Pharmacy = new("pharmacy", "Corner Pharmacy"),
        Landlord = new("landlord", "Old landlord"), Clinic = new("clinic", "Lakeside Dental");

    /// <summary>
    /// The conversations a merge joins (the phone's merged Becca and Greg), by their provider ids. Greg texts from two numbers on the one Voice account,
    /// so Send using has two Google Voice rows to tell apart.
    /// </summary>
    public static readonly IReadOnlyList<(string Title, string[] Members)> Merges =
    [
        ("Becca", [Google("becca"), Instagram("becca")]),
        ("Greg Ostrowski", [Messenger("greg"), Voice("t.+15550142"), Voice("t.+15550146")]),
    ];

    /// <summary>The labels and the conversations they hold, by provider id.</summary>
    public static readonly IReadOnlyList<(string Name, string Colour, string[] Chats)> Labels =
    [
        ("Family", "blue", [Google("becca"), Instagram("becca"), Google("dad"), Voice("t.+15550177")]),
        ("Friends", "green", [Messenger("tommy"), Google("book")]),
        ("Work", "orange", [Voice("t.+15550123"), Messenger("greg"), Voice("t.+15550142")]),
        ("Climbing", "teal", [Messenger("crew")]),
    ];

    /// <summary>The draft the phone's sample shows (Danielle), by provider id.</summary>
    public static readonly (string ChatId, string Text) Draft = (Messenger("danielle"), "Sounds good, I'll bring the");

    public static string Google(string id) => "google-direct:" + id;
    public static string Messenger(string id) => "messenger:" + id;
    public static string Instagram(string id) => "instagram:" + InstagramKey + ":chat:" + id;
    public static string Voice(string id) => GoogleVoiceIds.Qualify(VoiceKey, id);

    private void Fill(DateTimeOffset now)
    {
        DateTimeOffset Ago(int minutes = 0, int hours = 0, int days = 0) => now.AddDays(-days).AddHours(-hours).AddMinutes(-minutes);

        Chat Make(string id, string account, string network, string title, Person[] people, Func<string, string> personId, string? transport = null,
            bool group = false, bool encrypted = false)
        {
            var chat = new Chat
            {
                Id = id, AccountId = account, Network = network, Title = title, Group = group, Transport = transport, Encrypted = encrypted,
                // A face for the people who have one (sample-face:), so the phone draws photos as well as initials.
                People = [.. people.Select(p => new ChatParticipant(personId(p.Key), p.Name, AvatarUrl: SamplePictures.HasFace(p.Key) ? FaceSource + p.Key : null,
                    Phone: network is GoogleNetwork or GoogleVoiceIds.Network ? FictionalNumber(p.Key) : null))],
            };
            chats[id] = chat;
            return chat;
        }

        // A number in the range kept for fiction (555-0100 to 555-0199), the same for a person every run.
        static string FictionalNumber(string key)
        {
            var hash = key.Aggregate(0, (sum, c) => unchecked(sum * 31 + c));
            return $"+131255501{(hash % 100 + 100) % 100:00}";
        }

        void Say(Chat chat, Person? from, DateTimeOffset at, string? text, MessageAttachment[]? attachments = null, string[]? reactions = null,
            string? replyTo = null, string? id = null, string state = "read", string type = "text", string? callKind = null)
        {
            var outgoing = from is null;
            var self = chat.Id.StartsWith("gvoice:", StringComparison.Ordinal) ? Voice("self") : chat.AccountId;
            var sender = outgoing ? self : chat.People.First(p => p.DisplayName == from!.Name).Id;
            var delivery = !outgoing ? new MessageDelivery(null, null, null, null, new Dictionary<string, bool?>())
                : new MessageDelivery("SUCCESS", state is "delivered" or "read" ? 1 : null, state == "read" && chat.Transport != "SMS" && chat.Network != GoogleVoiceIds.Network ? true : null, null,
                    new Dictionary<string, bool?>());
            // Numbered within the conversation, so a message added to one sample conversation leaves every other one's ids as a joined phone
            // or the data folder already has them.
            chat.Messages.Add(new ChatMessage(id ?? chat.Id + ":s" + chat.Messages.Count, chat.Id, sender, outgoing ? "You" : from!.Name, at, SortKey(at), text, type, outgoing,
                false, false, null, replyTo, attachments ?? [], [.. (reactions ?? []).Select((key, i) => new MessageReaction(key, chat.People[i % chat.People.Count].Id))],
                delivery, chat.Transport, CallKind: callKind));
        }

        MessageAttachment Photo(string name, double width, double height, string? caption = null) =>
            new(null, "img", "image/jpeg", null, false, false, false, PhotoPrefix + name, Width: width, Height: height, Caption: caption);

        // A shared link's card: its title, the page's words about itself, its picture in its own shape (null size: the page gave none, as many do) and
        // whether it plays. The kinds people share most, so the phone's card is reviewed against each.
        MessageAttachment Link(string title, string site, int art, string? url = null, string? description = null, (int Width, int Height)? picture = null,
            bool play = false, string? action = null)
        {
            var (width, height) = picture ?? (1200, 630);
            return new(title, "img", "image/png", null, false, false, false, $"{MediaPrefix}{art}:{width}x{height}",
                Width: picture is null && url is not null ? null : width, Height: picture is null && url is not null ? null : height,
                Link: url ?? "https://" + site + "/p/sample", Play: play, Description: description ?? site, ActionTitle: action);
        }

        MessageAttachment VoiceNote(int seconds) => new("Voice message.wav", "audio", "audio/wav", null, true, false, false, $"{SampleAudio.Prefix}{seconds}", DurationSeconds: seconds);

        MessageAttachment Voicemail(string caller, int seconds) =>
            new($"{caller} voicemail.wav", "audio", "audio/wav", null, true, false, false, $"{SampleAudio.Prefix}{seconds}", DurationSeconds: seconds);

        var becca = Make(Google("becca"), GoogleAccount, GoogleNetwork, Becca.Name, [Becca], k => Google("person:" + k), "RCS");
        Say(becca, Becca, Ago(hours: 14, days: 1), "Are you still coming Saturday?");
        Say(becca, Becca, Ago(hours: 14, minutes: -1, days: 1), "RCS chat with Becca", type: "system");
        Say(becca, null, Ago(hours: 14, minutes: -2, days: 1), "Wouldn't miss it");
        Say(becca, null, Ago(hours: 14, minutes: -2, days: 1).AddSeconds(5), "Should I bring anything?");
        Say(becca, Becca, Ago(minutes: 97), "Mom's garden is going wild", [Photo("garden", 800, 600, "Mom's garden is going wild")]);
        Say(becca, Becca, Ago(minutes: 97).AddSeconds(6), null, [Photo("garden-beds", 800, 533)]);
        Say(becca, Becca, Ago(minutes: 97).AddSeconds(12), null, [Photo("garden-sunflower", 800, 533)]);
        Say(becca, Becca, Ago(minutes: 96).AddSeconds(-20), null, [Photo("garden-tomatoes", 540, 811)]);
        Say(becca, Becca, Ago(minutes: 96), "She wants you to take the tomatoes home", reactions: ["😂"]);
        Say(becca, Becca, Ago(minutes: 95), "And the zucchini. So much zucchini", [Photo("garden-zucchini", 800, 669, "And the zucchini. So much zucchini")]);
        Say(becca, Becca, Ago(minutes: 3), "You're the best");
        Say(becca, Becca, Ago(minutes: 2), "Can you pick up Grandma on the way?");
        becca.Unread = 2;
        becca.Pinned = true;

        var beccaInstagram = Make(Instagram("becca"), InstagramAccount, InstagramNetwork, Becca.Name, [Becca], k => "instagram:" + InstagramKey + ":user:" + k);
        Say(beccaInstagram, Becca, Ago(hours: 13, minutes: 52, days: 1), "Look at this place 😍", [Link("The Lantern Room", "instagram.com", 2)], id: Instagram("becca") + ":link");
        Say(beccaInstagram, null, Ago(minutes: 24), "Booked it for 7", replyTo: Instagram("becca") + ":link", reactions: ["❤️"]);
        beccaInstagram.Pinned = true;

        var crew = Make(Messenger("crew"), MessengerAccount, MessengerNetwork, "Climbing crew", [Shauna, Pete, Marco], k => Messenger("person:" + k), group: true, encrypted: true);
        // Photos sent together, as a phone sends a set: one message each, seconds apart, which the phone draws as one block with "+2" on its last tile.
        var crag = Ago(hours: 20, days: 1);
        (int Width, int Height)[] cragShots = [(800, 600), (540, 720), (600, 600), (720, 540), (540, 675), (800, 450)];
        for (var i = 0; i < cragShots.Length; i++)
            Say(crew, Marco, crag.AddSeconds(i * 3), null, [Photo($"crag-{i + 1}", cragShots[i].Width, cragShots[i].Height)], reactions: i switch { 1 => ["🔥"], 3 => ["😮", "🔥"], _ => null });
        Say(crew, Shauna, crag.AddMinutes(4), "That last pitch!!");
        Say(crew, Shauna, Ago(minutes: 41), "Gym at 6 or the crag Saturday?");
        Say(crew, Marco, Ago(minutes: 39), "Crag!! Weather looks perfect");
        Say(crew, Marco, Ago(minutes: 38), "I can bring the rope");
        Say(crew, null, Ago(minutes: 35), "Crag. I'll drive, 3 seats", reactions: ["👍", "🔥"], state: "delivered");
        Say(crew, Pete, Ago(minutes: 12), "New shoes, who dis", [Photo("shoes", 540, 540, "New shoes, who dis")]);
        crew.Muted = true;

        var dad = Make(Google("dad"), GoogleAccount, GoogleNetwork, Dad.Name, [Dad], k => Google("person:" + k), "SMS");
        Say(dad, Dad, Ago(minutes: 54), "Call me when you're out of the meeting");
        Say(dad, null, Ago(minutes: 51), "Will do, around 10", state: "delivered");

        var pharmacy = Make(Google("pharmacy"), GoogleAccount, GoogleNetwork, Pharmacy.Name, [Pharmacy], k => Google("person:" + k), "SMS");
        Say(pharmacy, Pharmacy, Ago(minutes: 58), "Your sign-in code is 482913. It expires in 10 minutes.");

        var jess = Make(Instagram("jess"), InstagramAccount, InstagramNetwork, Jess.Name, [Jess], k => "instagram:" + InstagramKey + ":user:" + k);
        Say(jess, null, Ago(hours: 3, days: 1), "ok you have to see my new desk");
        Say(jess, null, Ago(hours: 3, days: 1).AddSeconds(20), null, [Photo("desk-1", 540, 675)]);
        Say(jess, null, Ago(hours: 3, days: 1).AddSeconds(24), null, [Photo("desk-2", 540, 675)]);
        Say(jess, Jess, Ago(hours: 2, days: 1), null, [Link("Reel by @sample.studio", "instagram.com", 3, "https://www.instagram.com/reel/SampleReel1/",
            "desk tour part 2 ✨", (1080, 1920), play: true)]);
        Say(jess, Jess, Ago(minutes: 104), "this is so you", [Link("Minimal desk setups", "instagram.com", 4)]);

        var kyle = Make(Voice("t.+15550123"), VoiceAccount, GoogleVoiceIds.Network, Kyle.Name, [Kyle], k => Voice("person:" + k));
        Say(kyle, Kyle, Ago(hours: 17, days: 1), "Missed call", type: "system", callKind: "missed");
        Say(kyle, Kyle, Ago(hours: 16, minutes: 59, days: 1), "Hey, it's Kyle. The contractor can come Thursday at nine, call me back when you can.",
            [Voicemail(Kyle.Name, 42)], id: Voice("vm-kyle"), callKind: "voicemail");
        Say(kyle, null, Ago(hours: 16, minutes: 35, days: 1), "Thursday at 9 works. Thanks!");

        var danielle = Make(Messenger("danielle"), MessengerAccount, MessengerNetwork, Danielle.Name, [Danielle], k => Messenger("person:" + k));
        Say(danielle, Danielle, Ago(hours: 4, days: 2), "lol this is us", [Link("Sample Games on X: \"Nobody: … Me explaining the rules for 40 minutes\"", "x.com", 4,
            "https://x.com/samplegames/status/1800000000000000000", "Nobody: … Me explaining the rules for 40 minutes", (1200, 675))]);
        Say(danielle, null, Ago(hours: 3, minutes: 50, days: 2), "https://www.reddit.com/r/boardgames/comments/sample/what_game_finally_got_your_family_playing/",
            [Link("What game finally got your family playing? : r/boardgames", "reddit.com", 0,
                "https://www.reddit.com/r/boardgames/comments/sample/what_game_finally_got_your_family_playing/", "142 votes, 96 comments.")]);
        Say(danielle, Danielle, Ago(hours: 3, minutes: 40, days: 2), null, [Link("Reel by Sample Kitchen", "facebook.com", 5, "https://www.facebook.com/reel/1000000000000000",
            "Game night snack board in 3 minutes", (720, 1280), play: true)]);
        Say(danielle, Danielle, Ago(hours: 3, minutes: 30, days: 2), null, [Link("Oak game table, seats eight", "facebook.com", 2, "https://www.facebook.com/marketplace/item/1000000000000000/",
            "", (1200, 900), action: "View listing")]);
        Say(danielle, Danielle, Ago(hours: 12, days: 1), "Board games at mine Friday?");

        var tommy = Make(Messenger("tommy"), MessengerAccount, MessengerNetwork, Tommy.Name, [Tommy], k => Messenger("person:" + k));
        Say(tommy, Tommy, Ago(hours: 22, days: 1), "Are you around tonight? Thinking dinner at 8");
        Say(tommy, null, Ago(hours: 21, days: 1), "Can't tonight, tomorrow?");
        Say(tommy, Tommy, Ago(hours: 21, minutes: -3, days: 1), "Deal 🍜");

        var book = Make(Google("book"), GoogleAccount, GoogleNetwork, "Book club", [Deb, Marisol, Becca], k => Google("person:" + k), "RCS", group: true);
        // Links as people share them, older than the book talk: a bare address is the card alone, words with one keep their bubble.
        const string reel = "https://www.facebook.com/share/r/1SampleReel/";
        Say(book, Deb, Ago(hours: 6, days: 4), reel, [Link("1.2M views · 48K reactions | Five-minute focaccia you can make tonight 🍞 #baking #focaccia | Sample Kitchen",
            "facebook.com", 3, reel, "Five-minute focaccia you can make tonight 🍞 #baking #focaccia")]);
        Say(book, Marisol, Ago(hours: 5, minutes: 50, days: 4), "The author interview is worth it", [Link("A conversation about memory and quiet lives | Sample Books",
            "youtube.com", 1, "https://www.youtube.com/watch?v=sample", "The author on writing a butler who never says what he means.", (1280, 720))]);
        Say(book, Becca, Ago(hours: 5, minutes: 30, days: 4), "https://www.samplenews.example/culture/2026/10/why-book-clubs-are-back",
            [Link("Why book clubs are back, and what keeps them going", "samplenews.example", 5, "https://www.samplenews.example/culture/2026/10/why-book-clubs-are-back",
                "Membership is up for the third year running. Organisers say the snacks matter more than the books.", (1200, 630))]);
        Say(book, Deb, Ago(hours: 5, minutes: 10, days: 4), "https://www.tiktok.com/@samplereads/video/7400000000000000000",
            [Link("Sample Reads on TikTok", "tiktok.com", 2, "https://www.tiktok.com/@samplereads/video/7400000000000000000",
                "Books that made me cry on the train 📚 #booktok", (720, 1280))]);
        Say(book, Deb, Ago(hours: 4, days: 3), "Next pick: The Remains of the Day?");
        Say(book, Marisol, Ago(hours: 3, minutes: 56, days: 3), "Yes please", reactions: ["👍"]);

        var greg = Make(Messenger("greg"), MessengerAccount, MessengerNetwork, Greg.Name, [Greg], k => Messenger("person:" + k));
        Say(greg, Greg, Ago(hours: 5, minutes: 58, days: 3), "No rush, grabbing a table");
        Say(greg, Greg, Ago(hours: 4, days: 3), null, [VoiceNote(23)]);
        var gregVoice = Make(Voice("t.+15550142"), VoiceAccount, GoogleVoiceIds.Network, Greg.Name, [Greg], k => Voice("person:" + k));
        Say(gregVoice, null, Ago(hours: 6, days: 3), "Running 5 min late");
        // Her work number: another person to Voice, with a number of its own.
        var gregWork = Make(Voice("t.+15550146"), VoiceAccount, GoogleVoiceIds.Network, Greg.Name, [GregWork], k => Voice("person:" + k));
        Say(gregWork, GregWork, Ago(hours: 2, days: 5), "This is my work number, text me here during the day");

        var grandma = Make(Voice("t.+15550177"), VoiceAccount, GoogleVoiceIds.Network, Grandma.Name, [Grandma], k => Voice("person:" + k));
        Say(grandma, Grandma, Ago(hours: 2, days: 4), "Thank you for the flowers dear, they are beautiful");
        Say(grandma, null, Ago(hours: 1, days: 4), "Love you Grandma ❤️");
        Say(grandma, Grandma, Ago(hours: 5), "Hi sweetheart, it's Grandma. Nothing important, I just wanted to hear your voice. Call me when you can, love you.",
            [Voicemail(Grandma.Name, 18)], callKind: "voicemail");
        grandma.Unread = 1;

        var clinic = Make(Voice("t.+15550188"), VoiceAccount, GoogleVoiceIds.Network, Clinic.Name, [Clinic], k => Voice("person:" + k));
        Say(clinic, Clinic, Ago(hours: 3, days: 1), "Missed call", type: "system", callKind: "missed");
        Say(clinic, Clinic, Ago(hours: 3, minutes: -1, days: 1),
            "Hello, this is Lakeside Dental calling to confirm your appointment on Friday at ten thirty. If you need to reschedule, please call us back before Thursday. Thank you.",
            [Voicemail(Clinic.Name, 31)], callKind: "voicemail");

        var courtney = Make(Instagram("courtney"), InstagramAccount, InstagramNetwork, Courtney.Name, [Courtney], k => "instagram:" + InstagramKey + ":user:" + k);
        Say(courtney, Courtney, Ago(days: 8), "did you finish the show");
        Say(courtney, null, Ago(days: 8, minutes: -20), "haha same");
        // Three sent together and read, the newest thing in the conversation: the block carries the receipt in its corner.
        var trip = Ago(hours: 2, days: 2);
        Say(courtney, null, trip, null, [Photo("trip-1", 720, 540)]);
        Say(courtney, null, trip.AddSeconds(4), null, [Photo("trip-2", 540, 720)]);
        Say(courtney, null, trip.AddSeconds(8), null, [Photo("trip-3", 600, 600)]);

        var landlord = Make(Google("landlord"), GoogleAccount, GoogleNetwork, Landlord.Name, [Landlord], k => Google("person:" + k), "SMS");
        Say(landlord, Landlord, Ago(days: 40), "Deposit is on its way back to you.");
        landlord.Archived = true;

        // Danielle texted from a phone number years ago: archived and past the list, kept only among the server's saved Google
        // conversations. It has no messages, so every message made after it keeps its id.
        var oldSam = Make(Google("danielle-old"), GoogleAccount, GoogleNetwork, Danielle.Name, [Danielle], k => Google("person:" + k + "-old"), "SMS");
        oldSam.Archived = true;
        chats.Remove(oldSam.Id);
        savedGoogle.Add(oldSam);

        // Older history for one conversation, so paging back has something to read.
        var older = Ago(days: 30);
        for (var i = 0; i < 120; i++) Say(tommy, i % 3 == 0 ? null : Tommy, older.AddMinutes(i * 37), $"Older message {i + 1} of 120");
        tommy.Messages.Sort((a, b) => string.CompareOrdinal(a.SortKey, b.SortKey));
    }
}

/// <summary>
/// A sample grown to measure a client against (--scale, --history): <paramref name="Conversations"/> in all, and one conversation of
/// <paramref name="History"/> messages (0: none). A developer's measure only, as the whole sample server is.
/// </summary>
internal sealed record SampleScale(int Conversations, int History);
