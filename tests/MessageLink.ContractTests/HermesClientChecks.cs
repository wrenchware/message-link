using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;

// Hermes on the clients (protocol 31): where a Hermes thread sits among the services, what it is never part of (for
// privacy: no forward or share into it, no merge, no New chat), how its repeat prompts, typing status and repeats
// read, and the window's wiring that the harness can only read as text.
internal static class HermesClientChecks
{
    private const string Profile = "google-direct:synthetic-device";

    public static void Run()
    {
        Services();
        Privacy();
        Rendering();
        Repeats();
        Wiring();
        Console.WriteLine("PASS Hermes client: its own name, scope, colour and order; never a forward, share, merge or New chat; scheduled prompts as labels; dots and typing… with no tool status; repeats read and described; the window's ports and screens");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesClientChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static ChatSummary Chat(string id, string network, params ChatParticipant[] people) =>
        new(id, id + ":account", "Synthetic", network, "single", DateTimeOffset.UnixEpoch, 0, false, false, false, false,
            null, null, [], null, null, ChatCapabilities.Unknown, people, people.Length);

    private static ChatSummary HermesChat(string profile = "default") =>
        Chat(HermesIds.Chat(profile), HermesIds.Network, new(HermesIds.Chat(profile) + ":agent", "Hermes", IsSelf: false), new(HermesIds.Chat(profile) + ":me", "You", IsSelf: true));

    private static ChatSummary GoogleChat(string id = "google-direct:conversation-1") =>
        Chat(id, "Google Messages", new("google-direct:person-1", "Synthetic Person", IsSelf: false, Phone: "+12025550147"), new("google-direct:me", "You", IsSelf: true));

    private static ChatMessage Message(string id, string chatId, string? type, bool outgoing, string text = "Morning brief") =>
        new(id, chatId, outgoing ? chatId + ":me" : chatId + ":agent", null, DateTimeOffset.UnixEpoch.AddMinutes(1), id, text, type, outgoing, false, false,
            null, null, [], [], new(outgoing ? "sent" : null, null, null, null, new Dictionary<string, bool?>()));

    private static void Services()
    {
        Check(ServiceScopes.Name("hermes:default") == "Hermes" && ServiceScopes.Name("hermes:") == "Hermes" && ServiceScopes.Name("unknown:x") is null, "service name");
        Check(ServiceScopes.Scope("hermes:work:0123456789abcdef") == "hermes:" && ServiceScopes.Scope("instagram:x") == "instagram:", "scope");
        Check(ConversationMember.ServiceOrder("Instagram") < ConversationMember.ServiceOrder("Hermes") &&
            ConversationMember.ServiceOrder("Hermes") < ConversationMember.ServiceOrder("Something else"), "Hermes after Instagram");
        Check(ConversationTargets.ServiceOf("hermes") == "Hermes" && ConversationTargets.ServiceOf("@Hermes") == "Hermes", "service word");
        Check(NotificationOptions.IsValidKey("Hermes") && NotificationOptions.ServiceKey(HermesChat()) == "Hermes", "notification key");
        Check(StartupProgress.Describe([new(StartupPhase.Connecting, ServiceScopes.Name("hermes:")!)]).Single() == "Connecting · Hermes", "startup words");

        // Its own colour family: a default no other family has, readable in both themes, kept when chosen.
        var family = BubbleColours.Resolve("Hermes", null, linked: false, serviceColoursWhenLinked: true);
        Check(family is { Family: BubbleFamily.Hermes, Reason: BubbleReason.Service } && BubbleColours.Families.Contains(BubbleFamily.Hermes), "colour family");
        var others = BubbleColours.Families.Where(f => f != BubbleFamily.Hermes).Select(BubbleColours.DefaultSwatch).ToHashSet();
        Check(!others.Contains(BubbleColours.DefaultSwatch(BubbleFamily.Hermes)), "Hermes's default colour is its own");
        Check(BubbleColours.Reads(BubbleColours.Fill(BubbleFamily.Hermes, null, false)) && BubbleColours.Reads(BubbleColours.Fill(BubbleFamily.Hermes, null, true)), "readable");
        Check(BubbleColours.Clean(new Dictionary<string, string> { ["Hermes"] = "purple" })?["Hermes"] == "purple", "a chosen colour is kept");

        // Hermes reads stay on its server: Google's private reading never gates a Hermes thread.
        var reading = new PrivateReading([ReadService.GoogleMessages]);
        Check(reading.IsOn("google-direct:conversation-1") && !reading.IsOn("hermes:default") && !reading.IsOn("hermes:default:0123456789abcdef"), "private reading");

        Check(HermesThreads.StatusWord("connected") == "Ready" && HermesThreads.StatusWord("unreachable") == "Can't reach Hermes" &&
            HermesThreads.StatusWord("key_rejected") == "Wrong API key" && HermesThreads.StatusWord("no_profile") == "Not found in Hermes" &&
            HermesThreads.StatusWord("unchecked") == "Checking" && HermesThreads.StatusWord(null) == "Checking", "status words");
        // An assistant goes by its profile's name: "Research", "Hermes" for the default, never "Hermes Agent - research".
        Check(HermesThreads.Title(new("default", null, "unchecked")) == "Hermes" && HermesThreads.Title(new("research", null, "unchecked")) == "Research" &&
            HermesThreads.Title(new("research-bot", null, "unchecked")) == "Research bot" && HermesThreads.Title(new("my_2nd", null, "unchecked")) == "My 2nd" &&
            HermesThreads.Title(new("2fa", null, "unchecked")) == "2fa" && HermesThreads.Title(new("work", "Helper-ish", "connected")) == "Helper-ish" &&
            MessageLink.App.Services.Hermes.HermesBackend.DefaultTitle("research") == HermesThreads.DefaultTitle("research"), "titles");
        // Hermes is shown only once a profile is set up on the server's page; a server that runs Hermes with none shows
        // no card and no filter.
        Check(!HermesThreads.Shown(null) && !HermesThreads.Shown(HermesAccountState.None) && !HermesThreads.Shown(new("http://hermes:8642", [], CanConfigure: true)) &&
            HermesThreads.Shown(new(null, [new("default", null, "connected")])), "shown only with a profile");
        Check(!MessageLink.Presentation.Help.TourSteps.All[0].Body.Contains("Hermes", StringComparison.Ordinal), "the tour does not name Hermes");
    }

    private static void Privacy()
    {
        var hermes = HermesChat();
        var google = GoogleChat();
        Check(!ForwardContent.IsTarget(hermes) && ForwardContent.IsTarget(google), "never a forward or share target");
        Check(!MergedConversations.CanMerge(hermes) && MergedConversations.CanMerge(google), "never merged");
        Check(!MergeSuggestions.Candidates([google], [google, hermes, GoogleChat("google-direct:conversation-2")], new HashSet<string>()).Any(HermesThreads.Is), "never suggested");
        Check(MergeSuggestions.Candidates([hermes], [google], new HashSet<string>()).All(chat => chat.Id == google.Id), "a Hermes anchor joins nothing new");
        var now = DateTimeOffset.UnixEpoch.AddDays(1);
        Check(!NewChatDirectory.Recent([hermes, google]).Any(d => HermesThreads.Is(d.AccountId)) &&
            !NewChatDirectory.Suggested([hermes, google], now).Any(d => HermesThreads.Is(d.AccountId)) &&
            NewChatDirectory.MatchLocal([hermes], "Hermes", now).Count == 0, "never in New chat");
        // Not editable: Up in an empty composer edits nothing of Hermes's.
        var sent = Message("hermes:default:0123456789abcdef", hermes.Id, null, true);
        var rows = new List<MessageItemViewModel> { new(sent, null, hermes, new Dictionary<string, ChatMessage> { [sent.Id] = sent }) };
        Check(EditTarget.Choose(rows, hermes.Id, _ => true).Message is null, "never an edit target");
    }

    private static void Rendering()
    {
        var hermes = HermesChat();
        var loaded = new Dictionary<string, ChatMessage>();
        var prompt = Message("hermes:default:00000000000000aa", hermes.Id, "scheduled", true, "Morning brief\nwith the weather");
        var row = new MessageItemViewModel(prompt, null, hermes, loaded);
        Check(row.IsScheduledPrompt && row.IsSystem && row.SystemBody == "Scheduled: Morning brief with the weather", "a repeat's prompt is a small label");
        var note = new MessageItemViewModel(Message("hermes:default:00000000000000bb", hermes.Id, "system", false, "Hermes isn't reachable."), null, hermes, loaded);
        Check(note.IsSystem && !note.IsScheduledPrompt && note.SystemBody == "Hermes isn't reachable.", "a note line");
        var elsewhere = new MessageItemViewModel(Message("google-direct:m1", "google-direct:conversation-1", "scheduled", true), null, GoogleChat(), loaded);
        Check(!elsewhere.IsScheduledPrompt && !elsewhere.IsSystem, "only in Hermes threads");

        var until = DateTimeOffset.UtcNow.AddSeconds(30);
        TypingParticipant Agent(string? status) => new("hermes:default:agent", "Hermes", until, status);
        // The apps show dots, never the tool Hermes is using; mlink still says it (ChatConsoleHermesChecks).
        Check(HermesThreads.TypingText([Agent("Using terminal: date -u")], hermes: true) == "Hermes is working…", "a tool status said in the app");
        Check(HermesThreads.TypingText([Agent(null)], hermes: true) == "Hermes is working…", "working with no status");
        Check(HermesThreads.TypingText([new("p", "Sam", until)], hermes: false) == "Sam is typing…" && HermesThreads.TypingText([], false) == "", "plain typing");
        var list = new ListTyping();
        var changed = list.Apply(new(hermes.Id, [Agent("Using browser")]), DateTimeOffset.UtcNow);
        Check(changed == hermes.Id && list.Text(hermes.Id) == "typing…", "the list row says typing…, not the status: " + list.Text(hermes.Id));
    }

    private static byte[] Row(RepeatingSend repeat) => JsonSerializer.SerializeToUtf8Bytes(repeat);

    private static void Repeats()
    {
        var created = DateTimeOffset.UnixEpoch;
        var brief = new RepeatingSend("r1", "hermes:default", "Morning brief", RepeatRule.Weekdays, 7 * 60, created, created.AddDays(1));
        var evening = new RepeatingSend("r0", "hermes:work", "Evening wrap-up", RepeatRule.Everyday, 21 * 60 + 30, created, created.AddDays(1), created, "skipped");
        string Key(string id) => SharedCategories.KeyOf(Profile, SharedCategories.Repeat, id);
        // The server writes the default (PascalCase) shape.
        Check(JsonDocument.Parse(Row(brief)).RootElement.TryGetProperty("NextDue", out _), "the row's shape");
        var rows = new List<(string, byte[])>
        {
            (Key("r0"), Row(evening)),
            (Key("r1"), Row(brief)),
            (SharedCategories.KeyOf("another-profile", SharedCategories.Repeat, "r2"), Row(brief with { Id = "r2" })),
            (Key("r3"), Row(brief with { Id = "r3", ChatId = "google-direct:conversation-1" })),
            (Key("r4"), Row(brief with { Id = "r4", Days = 0 })),
            (Key("r5"), "not json"u8.ToArray()),
            (Key("r6"), Row(brief with { Id = "r7" })),
        };
        var read = HermesThreads.InTimeOrder(MessageLink.Client.RepeatServerLink.Repeats.Take(rows.Select(row => (row.Item1, row.Item2, 0L)), Profile).Select(row => row.Value));
        Check(read.Select(r => r.Id).SequenceEqual(["r1", "r0"]), "only this profile's Hermes repeats under their own keys, in time order");

        var invariant = CultureInfo.InvariantCulture;
        Check(HermesThreads.Describe(brief, invariant) == "Weekdays at 07:00 · Morning brief", HermesThreads.Describe(brief, invariant));
        Check(HermesThreads.Describe(evening, invariant) == "Every day at 21:30 · Evening wrap-up", "every day");
        Check(HermesThreads.LastText(evening) == "Skipped last time" && HermesThreads.LastText(brief) is null &&
            HermesThreads.LastText(brief with { LastOutcome = "failed" }) == "Didn't send last time", "last outcome");
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = invariant;
            var chosen = brief with { Days = HermesThreads.Days([DayOfWeek.Wednesday, DayOfWeek.Monday]), Text = new string('a', 80) };
            Check(HermesThreads.Describe(chosen, invariant) == "Mon, Wed at 07:00 · " + new string('a', 59) + "…", HermesThreads.Describe(chosen, invariant));
        }
        finally { CultureInfo.CurrentCulture = before; }
        Check(HermesThreads.Days([DayOfWeek.Saturday, DayOfWeek.Sunday]) == RepeatRule.Weekends, "day mask");

        Check(HermesThreads.Problem("  ", RepeatRule.Everyday, 0) == "Write the prompt to send.", "empty prompt");
        Check(HermesThreads.Problem(new string('a', 2001), RepeatRule.Everyday, 0)?.StartsWith("A prompt can be up to 2", StringComparison.Ordinal) == true, "too long");
        Check(HermesThreads.Problem("Brief", 0, 0) == "Choose at least one day.", "no day");
        Check(HermesThreads.Problem("Brief", RepeatRule.Weekdays, 20) == "You can have up to 20 repeats. Cancel one first.", "too many");
        Check(HermesThreads.Problem("Brief", RepeatRule.Weekdays, 19) is null && HermesThreads.Problem(new string('a', 2000), RepeatRule.Everyday, 0) is null, "allowed");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    // The window cannot be built here, so its Hermes wiring is read as text: the ports, the server page's section, the
    // picker, the menus.
    private static void Wiring()
    {
        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
        var protocol = AppSource.Protocol(root);
        Check(protocol.Contains("ServiceDescriptor.Singleton<IHermesAccount>(sp => Ports(sp).HermesAccount)", StringComparison.Ordinal) &&
            protocol.Contains("collection.AddSingleton(sp => Of(sp).Repeats!);", StringComparison.Ordinal), "the ports");
        var seams = AppSource.Seams(root);
        Check(seams.Contains("HermesAccount = new HermesAccountProxy(client, state),", StringComparison.Ordinal) && seams.Contains("Repeats = new RepeatsProxy(client),", StringComparison.Ordinal), "the proxies");
        Check(Read("src/MessageLink.App/ConversationView.Repeats.cs").Contains("RepeatServerLink.Offers(id, App.Ports.ServerLimits)", StringComparison.Ordinal), "repeats only where the server keeps them");
        Check(Read("src/MessageLink.App/MainWindow.ServiceAccounts.cs").Contains("\"HermesAccountsPanel\" => \"hermes\"", StringComparison.Ordinal), "the server page's Hermes section");
        // Hermes takes any file the server allows: the composer keeps no Hermes rule of its own, and the server's file
        // permission says what goes.
        Check(Read("src/MessageLink.App/MainWindow.Forward.cs").Contains("ForwardContent.IsTarget(chat)", StringComparison.Ordinal), "Forward and Share leave Hermes out");
        var menu = Read("src/MessageLink.App/MainWindow.ChatMenu.cs");
        // Archive, delete and spam offer nothing for Hermes: ConversationActionsChecks.
        Check(menu.Contains("Item(\"New conversation\"", StringComparison.Ordinal), "the conversation menu");
        Check(Read("src/MessageLink.App/MainWindow.CommandPalette.cs").Contains("new(\"New conversation\", () => NewHermesConversationAsync(current.Id))", StringComparison.Ordinal), "the command palette");
        Check(Read("src/MessageLink.App/MainWindow.Messenger.cs").Contains("accounts.AddRange(HermesFilterAccounts());", StringComparison.Ordinal) &&
            !Read("src/MessageLink.App/MainWindow.Messenger.cs")[Read("src/MessageLink.App/MainWindow.Messenger.cs").IndexOf("MessagingAccounts()", StringComparison.Ordinal)..].Contains("Hermes", StringComparison.Ordinal), "a filter, never New chat");
        Check(Read("src/MessageLink.App/Views/ServiceBadge.cs").Contains("[\"Hermes\"] =", StringComparison.Ordinal) && Read("src/MessageLink.App/SettingsView.xaml").Contains("x:Name=\"HermesAccountsPanel\"", StringComparison.Ordinal), "the badge and the card");
        // Hermes Agent's own icon is a thread's picture everywhere, under one set by hand, and the wing is the mark on
        // both apps.
        Check(Read("src/MessageLink.App/Views/ChatAvatar.cs").Contains("if (!hasPhoto && MessageLink.Core.Services.HermesIds.Owns(ChatId))", StringComparison.Ordinal) &&
            Read("src/MessageLink.App/MessageLink.App.csproj").Contains("Assets\\AvatarHermes.png", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(root, "src/MessageLink.App/Assets/AvatarHermes.png")) &&
            Read("src/MessageLink.App/Services/NotificationPhotoSource.cs").Contains("\"AvatarHermes.png\"", StringComparison.Ordinal), "the PC's picture");
        Check(Read("android/app/src/main/kotlin/com/wrenchware/messages/ui/common/Avatar.kt").Contains("PersonAvatar(chat.people.first(), size, hermes = chat.hermes)", StringComparison.Ordinal) &&
            Read("android/app/src/main/kotlin/com/wrenchware/messages/push/Notifications.kt").Contains("hermesPicture(context)", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(root, "android/app/src/main/res/drawable-nodpi/hermes_picture.png")), "the phone's picture");
        const string wing = "M17.94,2 C13,4.5 8.6,8 6.6,11.5";
        Check(Read("src/MessageLink.App/Views/ServiceBadge.cs").Contains(wing, StringComparison.Ordinal) &&
            Read("android/app/src/main/kotlin/com/wrenchware/messages/ui/common/ServiceGlyphs.kt").Contains(wing, StringComparison.Ordinal), "one mark on both apps");
        Check(Read("src/MessageLink.Server.Network/ServerPage.cs").Contains(".ic.hm{background-position:0 -120px}", StringComparison.Ordinal) &&
            Read("THIRD_PARTY_NOTICES.md").Contains("# Hermes Agent icon", StringComparison.Ordinal), "the server page's picture, credited");
    }
}
